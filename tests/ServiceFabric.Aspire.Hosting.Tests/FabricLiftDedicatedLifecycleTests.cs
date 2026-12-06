using System.Text.Json;
using Aspire.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
public sealed class FabricLiftDedicatedLifecycleTests
{
    [TestMethod]
    [TestCategory("Portable")]
    public void OverwriteRequiresDedicatedModeAndReturnsSameBuilder()
    {
        static IDistributedApplicationBuilder CreateBuilder() =>
            DistributedApplication.CreateBuilder(
                new DistributedApplicationOptions { DisableDashboard = true }
            );

        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var observed = CreateBuilder().AddServiceFabricCluster("observed");
        var existing = CreateBuilder()
            .AddServiceFabricCluster("existing")
            .UseExistingCluster(new string('a', 64));
        var bundle = CreateBuilder()
            .AddServiceFabricCluster("bundle")
            .GenerateConfigurationBundle(
                Path.Combine(root, "work"),
                Path.Combine(root, "data"),
                Path.Combine(root, "log")
            );
        var dedicated = CreateBuilder()
            .AddServiceFabricCluster("dedicated")
            .UseDedicatedCluster(
                @"C:\FabricLift\work",
                @"C:\FabricLift\data",
                @"C:\FabricLift\log"
            );

        Assert.AreEqual(
            "Call UseDedicatedCluster before Overwrite.",
            Assert.ThrowsExactly<InvalidOperationException>(() => observed.Overwrite()).Message
        );
        Assert.ThrowsExactly<InvalidOperationException>(() => existing.Overwrite(force: true));
        Assert.ThrowsExactly<InvalidOperationException>(() => bundle.Overwrite());
        Assert.AreSame(dedicated, dedicated.Overwrite());
        Assert.AreSame(dedicated, dedicated.Overwrite(force: true));
    }

    [TestMethod]
    public void FreshRejectsForeignRegistrationsEvenWithoutNativeConfiguration()
    {
        RunLifecycle(
            """
            $script:runtime = [pscustomobject]@{ FabricDataRoot = $request.dataRoot }
            [void][IO.Directory]::CreateDirectory($request.dataRoot)
            Assert-Rejected 'Host has pre-existing native root registrations.'
            Assert-Calls ''
            """
        );
    }

    [TestMethod]
    public void ForceRejectsUnownedApplicationsAndOrphanTypeRegistrationsBeforeStop()
    {
        RunLifecycle(
            """
            $null = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            function Get-ServiceFabricApplicationType {
                param([switch]$UsePaging, $TimeoutSec, $ErrorAction)
                [pscustomobject]@{ ApplicationTypeName = 'Unowned'; ApplicationTypeVersion = '1'; Status = 'Available' }
            }
            Assert-Rejected 'Native application inventory does not match protected deployment receipts.'
            function Get-ServiceFabricApplication {
                param($TimeoutSec, $ErrorAction)
                [pscustomobject]@{ ApplicationName = 'fabric:/Unowned' }
            }
            Assert-Rejected 'Native application inventory does not match protected deployment receipts.'
            Assert-Calls 'configure,start'
            """
        );
    }

    [TestMethod]
    public void ConfigurationDriftRequiresOptInAndDoesNotUseDesiredTopologyAsOldProof()
    {
        RunLifecycle(
            """
            $old = Invoke-FabricLiftRequest $request
            $request.nodeTypes = @([pscustomobject]@{ name = 'NewPrimary'; count = 2 })
            Assert-Rejected 'Dedicated cluster configuration differs; no changes were made.'
            Assert-Calls 'configure,start'
            if (-not (Test-Path -LiteralPath (Join-Path $request.dataRoot "$($old.generationId)\clusterManifest.xml"))) { throw 'Unrequested retirement' }

            $request.overwrite = 'configuration'
            $new = Invoke-FabricLiftRequest $request
            Assert-Calls 'configure,start,stop,remove,configure,start'
            Assert-Retired $old
            if ($new.generationId -ceq $old.generationId -or $new.manifestSha256 -ceq $old.manifestSha256 -or
                $new.nodes.Count -ne 2 -or $new.nodes[0].nodeType -cne 'NewPrimary') {
                throw 'Replacement did not isolate and serve the requested generation'
            }
            """
        );
    }

    [TestMethod]
    public void ApplicationOnlyDriftReusesClusterAndForceAlwaysCreatesNewGeneration()
    {
        RunLifecycle(
            """
            $first = Invoke-FabricLiftRequest $request
            $request.overwrite = 'configuration'
            $request | Add-Member -NotePropertyName applicationName -NotePropertyValue 'fabric:/Different'
            $request | Add-Member -NotePropertyName parameters -NotePropertyValue ([pscustomobject]@{ Value = 'next' })
            $reuse = Invoke-FabricLiftRequest $request
            if ($reuse.generationId -cne $first.generationId) { throw 'Application drift replaced the cluster' }
            Assert-Calls 'configure,start'

            $request.overwrite = 'force'
            $second = Invoke-FabricLiftRequest $request
            $third = Invoke-FabricLiftRequest $request
            Assert-Calls 'configure,start,stop,remove,configure,start,stop,remove,configure,start'
            Assert-Retired $first
            Assert-Retired $second
            if ($third.generationId -in @($first.generationId, $second.generationId)) { throw 'Force reused a generation' }
            $request | Add-Member -NotePropertyName generationId -NotePropertyValue $first.generationId
            $roots = Resolve-FabricLiftOperationRoots $request
            $stale = $false
            try { $null = Get-FabricLiftDeploymentGenerationRoot $request $roots $first.manifestSha256 }
            catch [InvalidOperationException] { $stale = $true }
            if (-not $stale) { throw 'Retired deployment generation was accepted' }
            $request.generationId = $third.generationId
            $currentRoot = Get-FabricLiftDeploymentGenerationRoot $request $roots $third.manifestSha256
            $oldMarker = Get-FabricLiftDeploymentMarkerPath $roots.WorkRoot 'fabric:/Guest' $first.generationId
            $newMarker = Get-FabricLiftDeploymentMarkerPath $roots.WorkRoot 'fabric:/Guest' $third.generationId
            if ($oldMarker -ceq $newMarker -or $currentRoot -ceq $request.workRoot -or
                $currentRoot -ceq (Split-Path -Parent $first.bundlePath)) {
                throw 'Dedicated deployment marker scope was reused'
            }
            """
        );
    }

    [TestMethod]
    public void ForceRejectsMissingAnchorBadHealthAndTamperedPreviousBundle()
    {
        RunLifecycle(
            """
            $old = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $saved = $script:state
            $script:state = $null
            Assert-Rejected 'Host has pre-existing native root registrations.'
            $script:state = $saved
            $script:emptyNativeState = $true
            Assert-Rejected 'Completed dedicated generation has no native node configuration.'
            $script:emptyNativeState = $false
            $script:health = 'Error'
            Assert-Rejected 'Owned fresh cluster is not healthy; recovery is not supported.'
            $script:health = 'Ok'
            Add-Content -LiteralPath (Join-Path $old.bundlePath 'OperatorPin.json') -Value 'tampered'
            Assert-Rejected 'Previous dedicated bundle does not match machine ownership.'
            Assert-Calls 'configure,start'
            """
        );
    }

    [TestMethod]
    public void ForceRejectsRootChangesUnexpectedTreesAndBundlePreflightFailure()
    {
        RunLifecycle(
            """
            $old = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $data = $request.dataRoot
            $request.dataRoot = "$data-other"
            Assert-Rejected 'Dedicated generation roots or endpoint changed; overwrite cannot relocate them.'
            $request.dataRoot = $data
            $script:runtime.FabricLogRoot = "$($request.logRoot)-foreign"
            Assert-Rejected 'Registered Service Fabric roots do not match the dedicated generation.'
            $script:runtime.FabricLogRoot = Join-Path $request.logRoot $old.generationId
            $unexpected = Join-Path $script:runtime.FabricDataRoot 'UserFiles'
            [void][IO.Directory]::CreateDirectory($unexpected)
            $script:untrustedPath = $unexpected
            Assert-Rejected 'Dedicated native tree has an unproven link or protection.'
            [IO.Directory]::Delete($unexpected)
            $script:bundleFails = $true
            Assert-Rejected 'Desired bundle infeasible.'
            Assert-Calls 'configure,start'
            """
        );
    }

    [TestMethod]
    public void ForceLeavesPreexistingBaseContentOutsideNativeDeletion()
    {
        RunLifecycle(
            """
            [void][IO.Directory]::CreateDirectory($request.dataRoot)
            $sentinel = Join-Path $request.dataRoot 'operator.txt'
            [IO.File]::WriteAllText($sentinel, 'operator')
            $old = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $new = Invoke-FabricLiftRequest $request
            Assert-Calls 'configure,start,stop,remove,configure,start'
            if ([IO.File]::ReadAllText($sentinel) -cne 'operator' -or
                -not $new.retirement.nativeRemovalConfirmed -or
                $new.retirement.dataPath -cne (Join-Path $request.dataRoot $old.generationId)) {
                throw 'Native destruction crossed the generation boundary or receipt was inaccurate.'
            }
            Assert-Retired $old
            """
        );
    }

    [TestMethod]
    public void FreshRefusesUnprotectedNativeManifestBeforeStartingHost()
    {
        RunLifecycle(
            """
            $script:unprotectNativeManifest = $true
            Assert-Rejected 'Dedicated file is not administrator-protected.'
            Assert-Calls 'configure'
            if ((Get-FabricLiftDedicatedState).phase -cne 'provisioning-native') { throw 'Missing partial configuration trace' }
            Assert-Rejected 'Interrupted or missing dedicated generation; no operation will be retried.'
            Assert-Calls 'configure'
            """
        );
    }

    [TestMethod]
    public void ForceRejectsForeignCurrentSetupManifestEvenWhenTargetIsOwned()
    {
        RunLifecycle(
            """
            $null = Invoke-FabricLiftRequest $request
            $data = $script:runtime.FabricDataRoot
            $active = Join-Path $data 'clusterManifest.xml'
            $outside = Join-Path $request.dataRoot 'clusterManifest.xml'
            [IO.File]::Copy($active, $outside)
            $target = [Security.SecurityElement]::Escape($active)
            $current = [Security.SecurityElement]::Escape($outside)
            $setup = "<TargetInformation><CurrentInstallation ClusterManifestLocation='$current' /><TargetInstallation ClusterManifestLocation='$target' /></TargetInformation>"
            Write-FabricLiftUtf8File (Join-Path $data 'TargetInformation.xml') $setup -CreateNew
            $request.overwrite = 'force'
            Assert-Rejected 'Native node configuration points outside the dedicated generation.'
            Assert-Calls 'configure,start'
            """
        );
    }

    [TestMethod]
    public void ForceBlocksHardLinkedFileWithoutStoppingOrDeletingOutsideData()
    {
        RunLifecycle(
            """
            $null = Invoke-FabricLiftRequest $request
            $outside = Join-Path $request.dataRoot 'operator.txt'
            [IO.File]::WriteAllText($outside, 'preserve')
            $path = Join-Path $script:runtime.FabricDataRoot 'native.log'
            $null = New-Item -ItemType HardLink -Path $path -Value $outside -ErrorAction Stop
            $request.overwrite = 'force'
            Assert-Rejected 'Dedicated native tree has an unproven link or protection.'
            Assert-Calls 'configure,start'
            if ([IO.File]::ReadAllText($outside) -cne 'preserve') { throw 'Outside data changed' }
            """
        );
    }

    [TestMethod]
    public void ForceRejectsUnprovenKernelAndReservedPortsBeforeStopping()
    {
        RunLifecycle(
            """
            $null = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $script:socketMode = 'kernel'
            Assert-Rejected 'Fresh allocation conflicts with host-bound port 19001.'
            $script:socketMode = 'reserved'
            Assert-Rejected 'Fresh allocation conflicts with reserved host port 19000.'
            Assert-Calls 'configure,start'
            """
        );
    }

    [TestMethod]
    public void ForceAllowsOnlyThePreviouslyPinnedKernelLeaseBeforeRemoval()
    {
        RunLifecycle(
            """
            $script:socketMode = 'pinnedLease'
            $old = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $new = Invoke-FabricLiftRequest $request
            Assert-Calls 'configure,start,stop,remove,configure,start'
            Assert-Retired $old
            if ($new.generationId -ceq $old.generationId) { throw 'New generation required' }
            """
        );
    }

    [TestMethod]
    public void ForceReplacesWithOwnedEventStoreRegistrationAndNativeGateway()
    {
        RunLifecycle(
            """
            $old = Invoke-FabricLiftRequest $request
            $script:socketMode = 'eventStore'
            $request.overwrite = 'force'
            $new = Invoke-FabricLiftRequest $request
            Assert-Calls 'configure,start,stop,remove,configure,start'
            Assert-Retired $old
            if ($new.generationId -ceq $old.generationId) { throw 'New generation required' }
            """
        );
    }

    [TestMethod]
    public void ForceRejectsUnrelatedAndMixedHttpSysRegistrationsOnEventStorePort()
    {
        RunLifecycle(
            """
            $null = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            foreach ($mode in @('unrelatedHttp', 'mixedHttp', 'extraUrl', 'extraProcess', 'wrongEventStoreImage', 'wrongEventStoreNode', 'truncatedHttp')) {
                $script:socketMode = $mode
                Assert-Rejected 'Fresh allocation conflicts with host-bound port 30001.'
                Assert-Calls 'configure,start'
            }

            """
        );
    }

    [TestMethod]
    public void FreshRejectsNativeRootOverridesInMockedProcess()
    {
        RunLifecycle(
            """
            $env:FabricDataRoot = $request.dataRoot
            Assert-Rejected 'Native root environment override blocks dedicated provisioning.'
            Assert-Calls ''
            """
        );
    }

    [TestMethod]
    public void ForceRejectsNativeImageWithoutHostLineageAndUnassignedPorts()
    {
        RunLifecycle(
            """
            $null = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $script:socketMode = 'foreignGateway'
            Assert-Rejected 'Fresh allocation conflicts with host-bound port 19000.'
            $script:socketMode = 'unassignedGatewayPort'
            Assert-Rejected 'Fresh allocation conflicts with host-bound port 30002.'
            Assert-Calls 'configure,start'
            """
        );
    }

    [TestMethod]
    public void ForceRejectsEndpointServingDifferentManifestDespiteMatchingLocalFiles()
    {
        RunLifecycle(
            """
            $null = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $script:foreignEndpoint = $true
            Assert-Rejected 'The connected endpoint does not serve the pinned manifest.'
            Assert-Calls 'configure,start'
            """
        );
    }

    [TestMethod]
    public void PartialNativeRemovalLeavesDurableStageAndDoesNotRetry()
    {
        RunLifecycle(
            """
            $null = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $script:removeFails = $true
            Assert-Rejected 'Native removal failed.'
            if ((Get-FabricLiftDedicatedState).phase -cne 'retiring-remove') { throw 'Missing partial removal trace' }
            Assert-Rejected 'Interrupted or missing dedicated generation; no operation will be retried.'
            Assert-Calls 'configure,start,stop,remove'
            """
        );
    }

    [TestMethod]
    public void NativeRemovalSuccessWithoutAbsenceProofNeverReconfiguresOrClearsRegistry()
    {
        RunLifecycle(
            """
            $null = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $script:removeNoOp = $true
            Assert-Rejected 'Native removal did not confirm an unconfigured node.'
            Assert-Rejected 'Interrupted or missing dedicated generation; no operation will be retried.'
            Assert-Calls 'configure,start,stop,remove'
            """
        );
    }

    [TestMethod]
    public void PostRetirePortConflictPreventsNewConfigurationAndDoesNotRetry()
    {
        RunLifecycle(
            """
            $old = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $script:socketMode = 'postRetire'
            Assert-Rejected 'Fresh allocation conflicts with host-bound port 19000.'
            Assert-Retired $old
            if ((Get-FabricLiftDedicatedState).phase -cne 'retired') { throw 'Missing post-retirement trace' }
            Assert-Rejected 'Interrupted or missing dedicated generation; no operation will be retried.'
            Assert-Calls 'configure,start,stop,remove'
            """
        );
    }

    private static void RunLifecycle(string scenario)
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var (work, data, log) = harness.CreateIsolatedRoots("dedicated");
        Directory.CreateDirectory(Path.GetDirectoryName(work)!);
        var json = JsonSerializer.Serialize(
            new
            {
                operation = "fresh",
                endpoint = "127.0.0.1:19000",
                workRoot = work,
                dataRoot = data,
                logRoot = log,
                overwrite = (string?)null,
                nodeTypes = new[] { new { name = "OldPrimary", count = 1 } },
            }
        );
        var script = $$"""
            {{Fixture}}
            $request = ConvertFrom-Json -InputObject '{{json.Replace(
                "'",
                "''",
                StringComparison.Ordinal
            )}}'
            {{scenario}}
            [Console]::Out.Write('LIFECYCLE_OK')
            """;

        var result = harness.RunIsolatedScript(script, mockDedicatedHost: true);
        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("LIFECYCLE_OK", result.Stdout);
    }

    private const string Fixture = """
        $ErrorActionPreference = 'Stop'
        . (Join-Path $PWD 'FabricLift.Common.ps1')
        . (Join-Path $PWD 'FabricLift.Bundle.ps1')
        . (Join-Path $PWD 'FabricLift.Operations.ps1')
        $script:state = $null
        $script:calls = @()
        $script:runtime = [pscustomobject]@{}
        $script:configured = $false
        $script:status = 'Stopped'
        $script:lockHeld = $false
        $script:health = 'Ok'
        $script:pin = ''
        $script:topology = $null
        $script:socketMode = ''
        $script:bundleFails = $false
        $script:removeFails = $false
        $script:removeNoOp = $false
        $script:foreignEndpoint = $false
        $script:emptyNativeState = $false
        $script:untrustedPath = ''
        $script:unprotectNativeManifest = $false
        $created = [DateTime]::UtcNow
        $nativeCode = Join-Path $PWD 'Fabric\Fabric.Code'
        $eventImage = Join-Path $nativeCode '__FabricSystem_App4294967295\ES.Code.Current\EventStore.Service.exe'

        function Assert-FabricLiftAdministrator { }
        function Get-FabricLiftDedicatedSecurityDescriptor {
            param($Path, $Directory)
            $acl = if ($Path -ieq $script:untrustedPath) { 'O:BAG:BAD:(A;;FA;;;BU)' }
                else { 'O:BAG:BAD:(A;;FA;;;SY)(A;;FA;;;BA)' }
            [Security.AccessControl.RawSecurityDescriptor]::new($acl)
        }
        function Open-FabricLiftHostMutex {
            if ($script:lockHeld) { throw 'Mutex is already held' }
            $script:lockHeld = $true
            'mutex'
        }
        function Close-FabricLiftHostMutex {
            param($Mutex)
            if ($Mutex -cne 'mutex' -or -not $script:lockHeld) { throw 'Mutex released illegally' }
            $script:lockHeld = $false
        }
        function Get-FabricLiftDedicatedState {
            if ($script:state) { ConvertFrom-Json -InputObject $script:state }
        }
        function Set-FabricLiftDedicatedState {
            param($Record)
            if (-not $script:lockHeld) { throw 'State write without mutex' }
            $script:state = ConvertTo-FabricLiftJson $Record
        }
        function Get-ItemProperty { param($LiteralPath, $ErrorAction) $script:runtime }
        function Import-FabricLiftServiceFabricModule { }
        function Get-ServiceFabricNodeConfiguration {
            param($TimeoutSec, $ErrorAction)
            if ($script:configured -and -not $script:emptyNativeState) {
                [IO.File]::ReadAllText((Join-Path $script:runtime.FabricDataRoot 'clusterManifest.xml'))
            }
        }
        function Get-Service {
            param($Name, $ErrorAction)
            $svc = [pscustomobject]@{ Status = $script:status; DependentServices = @() }
            $svc | Add-Member -MemberType ScriptMethod -Name Dispose -Value { }
            $svc | Add-Member -MemberType ScriptMethod -Name WaitForStatus -Value {
                param($Expected, $Duration)
                if ($script:status -ne $Expected -or $Duration.TotalSeconds -le 0 -or $Duration.TotalSeconds -gt 120) {
                    throw 'Expected bounded service wait'
                }
            }
            $svc
        }
        function Request-FabricLiftHostStop {
            param($Service)
            if ($Service.Status -cne 'Running' -or -not $script:lockHeld -or
                (Get-FabricLiftDedicatedState).phase -cne 'retiring-stop') {
                throw 'Unexpected service stop'
            }
            $script:calls += 'stop'
            $script:status = 'Stopped'
        }
        function Get-Process { param($Name, $Id, $ErrorAction) }
        function Get-CimInstance {
            param($ClassName, $Filter, $OperationTimeoutSec, $ErrorAction)
            if ($ClassName -ceq 'Win32_Service' -and $Filter -ceq "Name = 'FabricHostSvc'") {
                [pscustomobject]@{ ProcessId = 100; State = 'Running' }
            } elseif ($ClassName -ceq 'Win32_Process') {
                switch ($Filter) {
                    'ProcessId = 100' {
                        [pscustomobject]@{ ProcessId = 100; ParentProcessId = 20; ExecutablePath = Join-Path $PWD 'FabricHost.exe'; CreationDate = $created.AddSeconds(-3) }
                    }
                    'ProcessId = 101' {
                        [pscustomobject]@{ ProcessId = 101; ParentProcessId = 100; ExecutablePath = Join-Path $nativeCode 'Fabric.exe'; CreationDate = $created.AddSeconds(-2) }
                    }
                    'ProcessId = 102' {
                        [pscustomobject]@{ ProcessId = 102; ParentProcessId = if ($script:socketMode -ceq 'foreignGateway') { 500 } else { 101 };
                            ExecutablePath = Join-Path $nativeCode 'FabricGateway.exe'; CreationDate = $created.AddSeconds(-1) }
                    }
                    'ProcessId = 103' {
                        [pscustomobject]@{ ProcessId = 103; ParentProcessId = 101; CreationDate = $created.AddSeconds(-1);
                            ExecutablePath = if ($script:socketMode -ceq 'wrongEventStoreImage') { Join-Path $PWD 'Other\EventStore.Service.exe' } else { $eventImage } }
                    }
                }
            } else { throw 'Unexpected host query' }
        }
        function Get-FabricLiftHttpRequestQueues {
            'Snapshot of HTTP service state (Request Queue View):'
            '-----------------------------------------------------'
            ''
            if ($script:socketMode -in @('kernel', 'pinnedLease')) { return 'No active request queues.' }
            if ($script:socketMode -cne 'unrelatedHttp') {
                Write-Queue 103 'HTTP://+:30001/'
            }
            if ($script:socketMode -in @('unrelatedHttp', 'mixedHttp')) {
                Write-Queue 507 'HTTP://LOCALHOST:30001/UNRELATED/'
            }
        }
        function Write-Queue([int]$Owner, [string]$Url) {
            $processCount = if ($script:socketMode -ceq 'extraProcess') { 2 } else { 1 }
            $urlCount = if ($script:socketMode -in @('extraUrl', 'truncatedHttp')) { 2 } else { 1 }
            @(
                'Request queue name: Request queue is unnamed.'
                '    Version: 2.0'
                '    State: Active'
                "    Number of active processes attached: $processCount"
                '    Process IDs:'
                "        ID: $Owner, image: C:\native\Server.exe"
                if ($processCount -eq 2) { '        ID: 507, image: C:\other\Server.exe' }
                '    URL groups:'
                ('    URL group ID: FF000003{0:X8}' -f $Owner)
                '        State: Active'
                "        Number of registered URLs: $urlCount"
                '        Registered URLs:'
                "            $Url"
                if ($script:socketMode -ceq 'extraUrl') { '            HTTP://+:30001/UNRELATED/' }
                ''
            )
        }
        function Test-FabricLiftClientListener { param($Endpoint) $script:status -ceq 'Running' }
        function Get-NetTCPConnection {
            param($ErrorAction)
            if ($script:status -ceq 'Running' -and $script:socketMode -in @('kernel', 'pinnedLease')) {
                [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 19001; OwningProcess = 4;
                    State = 'Listen'; CreationTime = $created }
            } elseif ($script:status -ceq 'Running') {
                if ($script:socketMode -in @('eventStore', 'foreignGateway', 'unassignedGatewayPort')) {
                    $port = if ($script:socketMode -ceq 'unassignedGatewayPort') { 30002 } else { 19000 }
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = $port; OwningProcess = 102;
                        State = 'Listen'; CreationTime = $created }
                }
                if ($script:socketMode -ceq 'eventStore') {
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 19002; OwningProcess = 101;
                        State = 'Listen'; CreationTime = $created }
                }
                if ($script:socketMode -in @('eventStore', 'unrelatedHttp', 'mixedHttp', 'extraUrl', 'extraProcess',
                    'wrongEventStoreImage', 'wrongEventStoreNode', 'truncatedHttp')) {
                    foreach ($address in '::', '0.0.0.0') {
                        [pscustomobject]@{ LocalAddress = $address; LocalPort = 30001; OwningProcess = 4;
                            State = 'Listen'; CreationTime = $created }
                    }
                }
            } elseif ($script:socketMode -ceq 'postRetire' -and $script:calls -contains 'remove') {
                [pscustomobject]@{ LocalAddress = '0.0.0.0'; LocalPort = 19000; OwningProcess = 42; State = 'Bound' }
            }
        }
        function Get-NetUDPEndpoint { param($ErrorAction) }
        function Get-FabricLiftHostPortRanges {
            if ($script:socketMode -ceq 'reserved') { [pscustomobject]@{ Start = 19000; End = 19000 } }
        }
        function Resolve-FabricLiftSdkInstall { [pscustomobject]@{ CodePath = $nativeCode } }
        function New-FabricLiftConfigObject {
            param($Install, $NodeTypes, $DataRoot, $LogRoot)
            [pscustomobject]@{ topology = Get-FabricLiftTopologyHash $NodeTypes $DataRoot $LogRoot }
        }
        function New-FabricLiftBundle {
            param($Request, $NodeTypes, $WorkRoot, $DataRoot, $LogRoot, $Generation, $ConfigJson)
            if ($script:bundleFails) { throw [InvalidOperationException]::new('Desired bundle infeasible.') }
            $path = Join-Path (Get-FabricLiftGenerationPath $WorkRoot $Generation) 'Bundle'
            $manifest = "<ClusterManifest Name='$Generation' />"
            Write-FabricLiftUtf8File (Join-Path $path 'ClusterManifest.xml') $manifest -CreateNew
            Write-FabricLiftUtf8File (Join-Path $path 'ClusterConfig.json') $ConfigJson -CreateNew
            Write-FabricLiftUtf8File (Join-Path $path 'ClusterConfigMetadata.json') '{}' -CreateNew
            Write-FabricLiftUtf8File (Join-Path $path 'OperatorPin.json') '{}' -CreateNew
            [pscustomobject]@{ BundlePath = $path; Pin = [pscustomobject]@{
                manifestSha256 = Get-FabricLiftTextHash $manifest
                configSha256 = Get-FabricLiftTextHash $ConfigJson
                metadataSha256 = Get-FabricLiftTextHash '{}'
            } }
        }
        function New-ServiceFabricNodeConfiguration {
            param($ClusterManifestPath, $FabricDataRoot, $FabricLogRoot, [switch]$RunFabricHostServiceAsManual, $ErrorAction)
            if (-not $script:lockHeld -or -not $RunFabricHostServiceAsManual -or $script:configured) {
                throw 'Unexpected native configuration'
            }
            $script:calls += 'configure'
            $script:configured = $true
            $script:runtime = [pscustomobject]@{ FabricDataRoot = $FabricDataRoot; FabricLogRoot = $FabricLogRoot }
            [void][IO.Directory]::CreateDirectory($FabricDataRoot)
            [void][IO.Directory]::CreateDirectory($FabricLogRoot)
            Write-FabricLiftUtf8File (Join-Path $FabricLogRoot 'native.log') 'native' -CreateNew
            [IO.File]::Copy($ClusterManifestPath, (Join-Path $FabricDataRoot 'clusterManifest.xml'))
            if ($script:unprotectNativeManifest) {
                $script:untrustedPath = Join-Path $FabricDataRoot 'clusterManifest.xml'
            }
            $script:pin = Get-FabricLiftHash $ClusterManifestPath
            $script:topology = New-FabricLiftExpectedTopology $request.nodeTypes
        }
        function Start-Service {
            param($Name, $ErrorAction)
            if (-not $script:lockHeld -or $Name -cne 'FabricHostSvc') { throw 'Unexpected service start' }
            foreach ($file in @('ClusterConfig.json', 'ClusterConfigMetadata.json')) {
                if (-not (Test-Path -LiteralPath (Join-Path $script:runtime.FabricDataRoot $file) -PathType Leaf)) {
                    throw 'Service started before baseline was saved'
                }
            }
            $script:calls += 'start'
            $script:status = 'Running'
        }
        function Remove-ServiceFabricNodeConfiguration {
            param([switch]$Force, [switch]$Confirm, [switch]$DeleteLog, $ErrorAction)
            if (-not $script:lockHeld -or -not $Force -or $Confirm -or $DeleteLog -or $script:status -cne 'Stopped' -or
                (Get-FabricLiftDedicatedState).phase -cne 'retiring-remove') { throw 'Unexpected native removal' }
            $script:calls += 'remove'
            if ($script:removeFails) { throw [InvalidOperationException]::new('Native removal failed.') }
            if (-not $script:removeNoOp) {
                $script:configured = $false
                [IO.Directory]::Delete($script:runtime.FabricDataRoot, $true)
            }
        }
        function Assert-FabricLiftActiveManifest {
            param($Endpoint, $ExpectedManifestSha256, $NodeTypes, $DataRoot, $LogRoot, $WorkRoot,
                [switch]$SkipConnect, [switch]$SkipSdkValidation, [switch]$AllowMissingBootstrap)
            if ($ExpectedManifestSha256 -cne $script:pin -or
                (Get-FabricLiftTopologyHash $NodeTypes $DataRoot $LogRoot) -cne
                (Get-FabricLiftTopologyHash @($script:topology.Types) $DataRoot $LogRoot)) {
                throw 'Old proof incorrectly used desired topology'
            }
            $path = Join-Path $DataRoot 'clusterManifest.xml'
            $null = Read-FabricLiftXmlFile $path $ExpectedManifestSha256
            $path
        }
        function Connect-ServiceFabricCluster {
            param($ConnectionEndpoint, $ConnectionInitializationTimeoutInSec, $TimeoutSec, $ErrorAction)
            if ($ConnectionEndpoint -cne $request.endpoint -or $script:status -cne 'Running') {
                throw 'Unexpected native connection'
            }
        }
        function Get-ServiceFabricClusterManifest {
            param($TimeoutSec, $ErrorAction)
            if ($script:foreignEndpoint) { return '<ClusterManifest Name="other" />' }
            [IO.File]::ReadAllText((Join-Path $script:runtime.FabricDataRoot 'clusterManifest.xml'))
        }
        function Get-ServiceFabricClusterHealth { param($TimeoutSec) 'Ok' }
        function Get-ServiceFabricNode {
            param($TimeoutSec)
            foreach ($node in $script:topology.Nodes) {
                [pscustomobject]@{ NodeName = $node.name; NodeType = $node.type; IpAddressOrFQDN = $node.ip; NodeStatus = 'Up' }
            }
        }
        function Get-ServiceFabricNodeHealth { param($NodeName, $TimeoutSec) 'Ok' }
        function Get-ServiceFabricServiceHealth { param($ServiceName, $TimeoutSec) $script:health }
        function Get-ServiceFabricApplication { param($TimeoutSec, $ErrorAction) }
        function Get-ServiceFabricApplicationType {
            param([switch]$UsePaging, $TimeoutSec, $ErrorAction)
            if (-not $UsePaging) { throw 'Retirement must query all registrations' }
        }
        function Get-FabricLiftPinnedImageStore {
            param($Manifest, $RuntimeData)
            Join-Path $RuntimeData 'ImageStoreShare'
        }
        function Get-ServiceFabricDeployedReplica {
            param($NodeName, $ApplicationName, $TimeoutSec, $ErrorAction)
            if ($NodeName -ceq '_Node_0' -and $ApplicationName -ceq 'fabric:/System' -and
                $script:socketMode -cne 'wrongEventStoreNode') {
                [pscustomobject]@{
                    ServiceName = [uri]'fabric:/System/EventStoreService'; ServiceTypeName = 'EventStoreServiceType'
                    ServiceManifestName = 'ES'; CodePackageName = 'Code'; HostProcessId = 103; ReplicaStatus = 'Ready'
                    Address = '{"Endpoints":{"RestEndpoint":"http://127.0.0.1:30001/"}}'
                }
            }
        }
        function Wait-FabricLiftObservationReady {
            param($Endpoint, $ExpectedManifestSha256, $TimeoutSeconds, $ConsecutiveReady, [switch]$ClusterOnly)
            if ($ConsecutiveReady -ne 2) { throw 'Missing sustained readiness' }
            Get-FabricLiftObservation $Endpoint $ExpectedManifestSha256 -ClusterOnly:$ClusterOnly
        }
        function Assert-Rejected([string]$Message) {
            try { $null = Invoke-FabricLiftRequest $request } catch [InvalidOperationException] {
                if ($_.Exception.Message -ceq $Message) { return }
                throw
            }
            throw "Expected lifecycle rejection: $Message"
        }
        function Assert-Calls([string]$Expected) {
            if (($script:calls -join ',') -cne $Expected -or $script:lockHeld) {
                throw "Wrong native lifecycle sequence: $($script:calls -join ',')"
            }
        }
        function Assert-Retired($Response) {
            if ((Test-Path -LiteralPath (Join-Path $request.dataRoot $Response.generationId)) -or
                -not (Test-Path -LiteralPath (Join-Path $request.logRoot "$($Response.generationId)\native.log")) -or
                -not (Test-Path -LiteralPath $Response.bundlePath)) { throw 'Wrong native retirement scope' }
        }
        """;
}
