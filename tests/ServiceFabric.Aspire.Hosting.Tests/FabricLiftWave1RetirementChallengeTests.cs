using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
[TestCategory("Portable")]
public sealed class FabricLiftWave1RetirementChallengeTests
{
    [TestMethod]
    public void DedicatedRetirementRefusesReusedHttpSysEventStoreProcessIdWithoutWaiting()
    {
        var result = RunChallengeLifecycle(
            """
            $codeEs = Join-Path $nativeCode '__FabricSystem_App4294967295\ES.Code.Current\EventStore.Service.exe'
            Write-FabricLiftUtf8File $codeEs 'REAL_ES_BINARY_BYTES' -CreateNew
            $script:createAppNodeEventStore = $true
            $getCim = ${function:Get-CimInstance}
            function Get-CimInstance {
                param($ClassName, $Filter, $OperationTimeoutSec, $ErrorAction)
                $item = & $getCim $ClassName $Filter $OperationTimeoutSec $ErrorAction
                if ($ClassName -ceq 'Win32_Process' -and $Filter -ceq 'ProcessId = 103' -and $script:status -ceq 'Stopped') {
                    return [pscustomobject]@{
                        ProcessId = [uint32]103
                        ParentProcessId = [uint32]4
                        ExecutablePath = Join-Path $PWD 'ForeignHttpOwner.exe'
                        CreationDate = $secondFloor.AddSeconds(5)
                    }
                }
                return $item
            }
            function Get-ServiceFabricDeployedReplica {
                param($NodeName, $ApplicationName, $TimeoutSec, $ErrorAction)
                [pscustomobject]@{
                    ServiceName = 'fabric:/System/EventStoreService'
                    ServiceTypeName = 'EventStoreServiceType'
                    ServiceManifestName = 'ES'
                    CodePackageName = 'Code'
                    ReplicaStatus = 'Ready'
                    HostProcessId = 103
                    Address = '{"Endpoints":{"RestEndpoint":"http://127.0.0.1:30001/"}}'
                }
            }
            function Get-FabricLiftHttpRegistrations {
                if ($script:status -ceq 'Running' -or ($script:calls -contains 'stop')) {
                    [pscustomobject]@{
                        Scheme = 'http'; Host = '+'; Port = 30001; Binding = $null; Path = '/'
                        Owners = @(103); Active = $true
                    }
                }
            }
            function Get-NetTCPConnection {
                param($ErrorAction)
                if ($script:status -ceq 'Running' -or ($script:calls -contains 'stop')) {
                    [pscustomobject]@{
                        LocalAddress = '::'; LocalPort = [uint16]30001; OwningProcess = [uint32]4
                        State = 'Listen'; CreationTime = $secondFloor
                    }
                }
            }
            function Start-Sleep { throw 'Unexpected wait on a reused HTTP.sys owner process ID.' }

            $null = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            Assert-Rejected 'Fresh allocation conflicts with host-bound port 30001.'
            Assert-Calls 'configure,start,stop'
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("CHALLENGE_OK", result.Stdout);
    }

    [TestMethod]
    public void DedicatedRetirementWaitsForPinnedEventStoreDataWriterDuringSeal()
    {
        var result = RunChallengeLifecycle(
            """
            Initialize-NativeAclFixture
            $codeEs = Join-Path $nativeCode '__FabricSystem_App4294967295\ES.Code.Current\EventStore.Service.exe'
            Write-FabricLiftUtf8File $codeEs 'REAL_ES_BINARY_BYTES' -CreateNew
            $script:createAppNodeEventStoreOnStart = $true
            $getProcess = ${function:Get-FabricLiftSocketProcess}
            function Get-FabricLiftSocketProcess {
                param($Id, $Cache)
                if ($Id -eq $PID) {
                    return [pscustomobject]@{
                        ProcessId = $PID
                        ParentProcessId = 100
                        ExecutablePath = Join-Path $script:runtime.FabricDataRoot '_App\_Node_0\__FabricSystem_App4294967295\ES.Code.Current\EventStore.Service.exe'
                        CreationDate = $secondFloor.AddMilliseconds(700)
                    }
                }
                return & $getProcess $Id $Cache
            }
            function Get-ServiceFabricDeployedReplica {
                param($NodeName, $ApplicationName, $TimeoutSec, $ErrorAction)
                [pscustomobject]@{
                    ServiceName = 'fabric:/System/EventStoreService'
                    ServiceTypeName = 'EventStoreServiceType'
                    ServiceManifestName = 'ES'
                    CodePackageName = 'Code'
                    ReplicaStatus = 'Ready'
                    HostProcessId = $PID
                    Address = '{"Endpoints":{"RestEndpoint":"http://127.0.0.1:30001/"}}'
                }
            }
            function Get-FabricLiftHttpRegistrations {
                if ($script:status -ceq 'Running') {
                    [pscustomobject]@{
                        Scheme = 'http'; Host = '+'; Port = 30001; Binding = $null; Path = '/'
                        Owners = @($PID); Active = $true
                    }
                }
            }
            function Get-NetTCPConnection {
                param($ErrorAction)
                if ($script:status -ceq 'Running') {
                    [pscustomobject]@{
                        LocalAddress = '::'; LocalPort = [uint16]30001; OwningProcess = [uint32]4
                        State = 'Listen'; CreationTime = $secondFloor
                    }
                }
            }

            $first = Invoke-FabricLiftRequest $request
            if (-not $first.retirementEligibleAtCompletion) {
                throw 'Expected EventStore fixture tree to be retirement-eligible at completion.'
            }
            $esDataFile = Join-Path $script:runtime.FabricDataRoot '_App\_Node_0\__FabricSystem_App4294967295\ES.Code.Current\active.edb'
            $esWriter = [IO.File]::Open($esDataFile, 'CreateNew', 'Write', 'ReadWrite, Delete')
            $script:sleeps = 0
            function Start-Sleep {
                param($Milliseconds)
                if (($script:calls -join ',') -cne 'configure,start,stop' -or -not $script:lockHeld) {
                    throw 'Wait must precede native removal and hold the host mutex.'
                }
                $script:sleeps++
                $esWriter.Dispose()
            }
            try {
                $request.overwrite = 'force'
                $second = Invoke-FabricLiftRequest $request
                Assert-Calls 'configure,start,stop,remove,configure,start'
                if ($script:sleeps -ne 1 -or $second.generationId -ceq $first.generationId) {
                    throw 'Expected retirement seal to wait once for the pinned EventStore writer.'
                }
            } finally {
                $esWriter.Dispose()
            }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("CHALLENGE_OK", result.Stdout);
    }

    [TestMethod]
    public void DedicatedRetirementToleratesPinnedProcessExitingBetweenSnapshotAndCimLookup()
    {
        var result = RunChallengeLifecycle(
            """
            $script:postStopEnumerations = 0
            function Get-Process {
                param($ErrorAction)
                if ($script:status -ceq 'Running') {
                    [pscustomobject]@{ Id = 101; ProcessName = 'Fabric' }
                } elseif ($script:calls -contains 'stop' -and $script:postStopEnumerations -eq 0) {
                    $script:postStopEnumerations++
                    [pscustomobject]@{ Id = 101; ProcessName = 'Fabric' }
                }
            }
            $getCim = ${function:Get-CimInstance}
            function Get-CimInstance {
                param($ClassName, $Filter, $OperationTimeoutSec, $ErrorAction)
                if ($ClassName -ceq 'Win32_Process' -and $Filter -ceq 'ProcessId = 101' -and $script:status -ceq 'Stopped') {
                    return $null
                }
                return & $getCim $ClassName $Filter $OperationTimeoutSec $ErrorAction
            }
            function Start-Sleep { param($Milliseconds) }

            $first = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $second = Invoke-FabricLiftRequest $request
            Assert-Calls 'configure,start,stop,remove,configure,start'
            if ($second.generationId -ceq $first.generationId) {
                throw 'Expected retirement to succeed when a pinned Fabric process exits mid-lookup.'
            }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("CHALLENGE_OK", result.Stdout);
    }

    [TestMethod]
    public void PostRemovalResidualTargetInformationEnforcesServiceFabricRuntimeGroupAcls()
    {
        var result = RunChallengeLifecycle(
            """
            $sfAdmins = 'S-1-5-21-11-22-33-1003'
            $sfAllowed = 'S-1-5-21-11-22-33-1004'
            function Get-FabricLiftRuntimeGroups {
                @{
                    Administrators = $sfAdmins
                    Members = @('S-1-5-20')
                    AllowedUsers = $sfAllowed
                }
            }
            $baseAcl = ${function:Get-FabricLiftDedicatedSecurityDescriptor}
            $script:residualTargetSddl = ''
            function Get-FabricLiftDedicatedSecurityDescriptor {
                param([string]$Path)
                if ($script:residualTargetSddl -and [IO.Path]::GetFileName($Path) -ieq 'TargetInformation.xml') {
                    return [Security.AccessControl.RawSecurityDescriptor]::new($script:residualTargetSddl)
                }
                return & $baseAcl $Path
            }

            $script:targetInfoOnRemove = '<TargetInformation><CurrentInstallation UndoUpgradeEntryPointExe="FabricSetup.exe" UndoUpgradeEntryPointExeParameters="/operation:Uninstall " /></TargetInformation>'

            $first = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $script:residualTargetSddl = "O:BAG:BAD:PAI(A;;FA;;;BA)(A;;FA;;;SY)(A;;FA;;;$sfAdmins)(A;OICIIO;GXGR;;;$sfAllowed)"
            $second = Invoke-FabricLiftRequest $request
            Assert-Calls 'configure,start,stop,remove,configure,start'
            if ($second.generationId -ceq $first.generationId) {
                throw 'Expected native ServiceFabricAdministrators ACL on residual TargetInformation.xml to pass.'
            }

            $script:residualTargetSddl = "O:BAG:BAD:PAI(A;;FA;;;BA)(A;;FA;;;SY)(A;OICIIO;GA;;;$sfAllowed)"
            Assert-Rejected 'Dedicated file is not administrator-protected.'
            Assert-Calls 'configure,start,stop,remove,configure,start,stop,remove'
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("CHALLENGE_OK", result.Stdout);
    }

    [TestMethod]
    public async Task DedicatedFreshWorkerPublishesSanitizedFailureAcrossResourcesWithoutLeakingPaths()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string secretMarker = "private-root-token-9841";
        var (realWork, _, _) = harness.CreateIsolatedRoots(secretMarker);
        var junctionWork = harness.CreateDirectoryJunction($"{secretMarker}-link", realWork);
        var packageDir = harness.CreateDirectoryPackage(
            "guest-pkg",
            """
            <?xml version="1.0" encoding="utf-8"?>
            <ApplicationManifest ApplicationTypeName="GuestType" ApplicationTypeVersion="1.0.0"
                                 xmlns="http://schemas.microsoft.com/2011/01/fabric" />
            """
        );
        var builder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions { DisableDashboard = true }
        );
        var cluster = builder
            .AddServiceFabricCluster("fabric", new ServiceFabricNodeType("Worker", 1))
            .UseDedicatedCluster(junctionWork, @"C:\FLSdetOffline\Data", @"C:\FLSdetOffline\Logs")
            .Overwrite(force: true);
        cluster.AddServiceFabricApplication("guest", "fabric:/Guest", packageDir);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var provider = builder.Services.BuildServiceProvider();
        var notifications = provider.GetRequiredService<ResourceNotificationService>();
        var model =
            provider.GetService<DistributedApplicationModel>()
            ?? new DistributedApplicationModel(builder.Resources);
        var workerDescriptor = builder.Services.Single(descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationFactory?.Method.DeclaringType?.Assembly
                == typeof(ServiceFabricClusterResource).Assembly
        );
        var worker = (IHostedService)workerDescriptor.ImplementationFactory!(provider);

        await builder.Eventing.PublishAsync(
            new AfterResourcesCreatedEvent(provider, model),
            cts.Token
        );
        await worker.StartAsync(cts.Token);
        try
        {
            await notifications.WaitForResourceAsync(
                "fabric",
                [KnownResourceStates.Finished, KnownResourceStates.FailedToStart],
                cts.Token
            );
            Assert.IsTrue(notifications.TryGetCurrentState("fabric", out var clusterState));
            var nodeName = model.Resources.OfType<ServiceFabricNodeResource>().Single().Name;
            Assert.IsTrue(notifications.TryGetCurrentState(nodeName, out var nodeState));
            Assert.IsTrue(notifications.TryGetCurrentState("guest", out var appState));

            Assert.AreEqual(KnownResourceStates.FailedToStart, clusterState.Snapshot.State?.Text);
            Assert.AreEqual(KnownResourceStateStyles.Error, clusterState.Snapshot.State?.Style);
            Assert.AreEqual(KnownResourceStates.FailedToStart, nodeState.Snapshot.State?.Text);
            Assert.AreEqual(KnownResourceStates.FailedToStart, appState.Snapshot.State?.Text);

            var reason = GetPropertyText(clusterState.Snapshot, "Reason");
            StringAssert.StartsWith(
                reason,
                "FabricLift Fresh failed (preflight; proof-refused; FabricLift.Common.ps1:",
                StringComparison.Ordinal
            );
            StringAssert.EndsWith(
                reason,
                "). Host state may be partial; no automatic retry.",
                StringComparison.Ordinal
            );
            Assert.IsFalse(reason.Contains(secretMarker, StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(reason.Contains("FLSdetOffline", StringComparison.OrdinalIgnoreCase));
            Assert.AreEqual(reason, GetPropertyText(nodeState.Snapshot, "Reason"));
            Assert.AreEqual(reason, GetPropertyText(appState.Snapshot, "Reason"));
        }
        finally
        {
            await worker.StopAsync(cts.Token);
        }
    }

    [TestMethod]
    public void FreshDiagnosticsClassifyFailureCategoriesAndSuppressRecordOnRefusalExits()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var categoryScript = harness.RunIsolatedScript(
            """
            $ErrorActionPreference = 'Stop'
            . (Join-Path $PWD 'FabricLift.Common.ps1')

            $ioSharing = [IO.IOException]::new('private-io-share', -2147024864)
            $ioMissing = [IO.IOException]::new('private-io-missing', -2147024894)
            $ioGeneric = [IO.IOException]::new('private-io-generic', -2146232800)
            $svcBusy = [InvalidOperationException]::new('wrapper', [ComponentModel.Win32Exception]::new(1051, 'private-svc'))
            $timeout = [TimeoutException]::new('private-timeout')
            $safe = New-FabricLiftSafeException 'private-safe'
            $unexpected = [InvalidOperationException]::new('private-unexpected')

            $results = @(
                (Get-FabricLiftFreshFailureCategory $ioSharing),
                (Get-FabricLiftFreshFailureCategory $ioMissing),
                (Get-FabricLiftFreshFailureCategory $ioGeneric),
                (Get-FabricLiftFreshFailureCategory $svcBusy),
                (Get-FabricLiftFreshFailureCategory $timeout),
                (Get-FabricLiftFreshFailureCategory $safe),
                (Get-FabricLiftFreshFailureCategory $unexpected)
            ) -join ','
            [Console]::Out.Write($results)
            """,
            mockDedicatedHost: true
        );
        Assert.AreEqual(0, categoryScript.ExitCode, categoryScript.Stderr);
        Assert.AreEqual(
            "in-use,not-found,io,service-control,timeout,proof-refused,unexpected",
            categoryScript.Stdout
        );

        File.WriteAllText(
            Path.Combine(harness.ScriptDirectory, "FabricLift.Operations.ps1"),
            """
            function Invoke-FabricLiftRequest {
                param($Request)
                $script:FabricLiftFreshStage = Get-FabricLiftProperty $Request 'stage'
                $refusal = Get-FabricLiftProperty $Request 'refusal'
                if ($refusal) {
                    throw (New-FabricLiftSafeException $Request.secret -Refusal $refusal)
                }
                throw [TimeoutException]::new($Request.secret)
            }
            """
        );

        var unknownStage = harness.RunEntryPoint(
            """{"operation":"fresh","stage":"unlisted-stage","secret":"secret-value-771"}"""
        );
        var unowned = harness.RunEntryPoint(
            """{"operation":"fresh","stage":"preflight","refusal":"Unowned","secret":"secret-value-772"}"""
        );
        var mismatch = harness.RunEntryPoint(
            """{"operation":"fresh","stage":"preflight","refusal":"ConfigurationMismatch","secret":"secret-value-773"}"""
        );

        Assert.AreEqual(1, unknownStage.ExitCode);
        StringAssert.Contains(
            unknownStage.Stderr,
            "FABRICLIFT-FRESH preflight timeout FabricLift.Operations.ps1:",
            StringComparison.Ordinal
        );
        Assert.IsFalse(unknownStage.Stderr.Contains("unlisted-stage", StringComparison.Ordinal));
        Assert.IsFalse(unknownStage.Stderr.Contains("secret-value-771", StringComparison.Ordinal));

        Assert.AreEqual(20, unowned.ExitCode);
        Assert.AreEqual(string.Empty, unowned.Stdout);
        Assert.AreEqual(string.Empty, unowned.Stderr);

        Assert.AreEqual(21, mismatch.ExitCode);
        Assert.AreEqual(string.Empty, mismatch.Stdout);
        Assert.AreEqual(string.Empty, mismatch.Stderr);
    }

    [TestMethod]
    public void DedicatedRetirementRejectsLatePostSealBlockerAndPartialPostRemovalRegistryMismatch()
    {
        var lateBlocker = RunChallengeLifecycle(
            """
            $null = Invoke-FabricLiftRequest $request
            $script:postSealSocketConflict = $false
            $baseConfigCheck = ${function:Assert-FabricLiftNativeGenerationConfiguration}
            function Assert-FabricLiftNativeGenerationConfiguration {
                param($Record, $Runtime)
                & $baseConfigCheck $Record $Runtime
                if ($script:calls -contains 'stop') {
                    $script:postSealSocketConflict = $true
                }
            }
            function Get-NetTCPConnection {
                param($ErrorAction)
                if ($script:postSealSocketConflict) {
                    [pscustomobject]@{
                        LocalAddress = '127.0.0.1'; LocalPort = [uint16]19002
                        OwningProcess = [uint32]777; State = 'Listen'; CreationTime = $secondFloor
                    }
                }
            }

            $request.overwrite = 'force'
            Assert-Rejected 'Fresh allocation conflicts with host-bound port 19002.'
            Assert-Calls 'configure,start,stop'
            """
        );
        Assert.AreEqual(0, lateBlocker.ExitCode, lateBlocker.Stderr);
        Assert.AreEqual("CHALLENGE_OK", lateBlocker.Stdout);

        var partialRegistry = RunChallengeLifecycle(
            """
            $null = Invoke-FabricLiftRequest $request
            $script:dropDataAndRedirectLogOnRemove = $true
            $request.overwrite = 'force'
            Assert-Rejected 'Registered Service Fabric roots do not match the dedicated generation.'
            Assert-Calls 'configure,start,stop,remove'
            if ((Get-FabricLiftDedicatedState).phase -cne 'retiring-remove') {
                throw 'Expected partial post-removal registry mismatch to leave phase at retiring-remove.'
            }
            """
        );
        Assert.AreEqual(0, partialRegistry.ExitCode, partialRegistry.Stderr);
        Assert.AreEqual("CHALLENGE_OK", partialRegistry.Stdout);
    }

    private static string GetPropertyText(CustomResourceSnapshot snapshot, string name) =>
        snapshot
            .Properties.FirstOrDefault(property =>
                string.Equals(property.Name, name, StringComparison.Ordinal)
            )
            ?.Value?.ToString()
        ?? string.Empty;

    private static FabricLiftScriptResult RunChallengeLifecycle(string scenario)
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var (work, data, log) = harness.CreateIsolatedRoots("challenge");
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
            {{ChallengeFixture}}
            $request = ConvertFrom-Json -InputObject '{{json.Replace(
                "'",
                "''",
                StringComparison.Ordinal
            )}}'
            {{scenario}}
            [Console]::Out.Write('CHALLENGE_OK')
            """;

        return harness.RunIsolatedScript(script, mockDedicatedHost: true);
    }

    private const string ChallengeFixture = """
        $ErrorActionPreference = 'Stop'
        Set-StrictMode -Version 2.0
        . (Join-Path $PWD 'FabricLift.Common.ps1')
        . (Join-Path $PWD 'FabricLift.Bundle.ps1')
        . (Join-Path $PWD 'FabricLift.Operations.ps1')

        $script:state = $null
        $script:calls = @()
        $script:runtime = [pscustomobject]@{}
        $script:configured = $false
        $script:status = 'Stopped'
        $script:lockHeld = $false
        $script:topology = $null
        $script:dedicatedParent = ''
        $script:targetInfoOnRemove = ''
        $script:dropDataAndRedirectLogOnRemove = $false
        $script:createAppNodeEventStore = $false
        $script:createAppNodeEventStoreOnStart = $false
        $secondFloor = [DateTime]::new(2026, 12, 5, 16, 0, 10, [DateTimeKind]::Utc)
        $nativeCode = Join-Path $PWD 'Fabric\Fabric.Code'
        [void][IO.Directory]::CreateDirectory($nativeCode)

        function Initialize-NativeAclFixture {
            $script:dedicatedParent = [IO.Path]::GetDirectoryName($request.workRoot)
            $acl = [Security.AccessControl.DirectorySecurity]::new()
            $acl.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)')
            [IO.Directory]::SetAccessControl($script:dedicatedParent, $acl)
        }
        $script:readNativeAcl = ${function:Get-FabricLiftDedicatedSecurityDescriptor}
        function Get-FabricLiftDedicatedSecurityDescriptor {
            param([string]$Path)
            if ($script:dedicatedParent) {
                if ($Path -ceq [IO.Path]::GetPathRoot($Path)) {
                    return [Security.AccessControl.RawSecurityDescriptor]::new(
                        'O:S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464D:PAI(A;;0x4;;;AU)(A;OICIIO;0xe0010000;;;AU)(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)'
                    )
                }
                if (Test-FabricLiftPathContains $script:dedicatedParent $Path) {
                    return & $script:readNativeAcl $Path
                }
            }
            return [Security.AccessControl.RawSecurityDescriptor]::new('O:BAG:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)')
        }

        function Assert-FabricLiftAdministrator { }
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
            if ($script:configured) {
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
                [pscustomobject]@{ ProcessId = [uint32]100; State = 'Running' }
            } elseif ($ClassName -ceq 'Win32_Process') {
                switch ($Filter) {
                    'ProcessId = 100' {
                        [pscustomobject]@{
                            ProcessId = [uint32]100; ParentProcessId = [uint32]20
                            ExecutablePath = Join-Path $PWD 'FabricHost.exe'
                            CreationDate = $secondFloor.AddSeconds(-5)
                        }
                    }
                    'ProcessId = 101' {
                        [pscustomobject]@{
                            ProcessId = [uint32]101; ParentProcessId = [uint32]100
                            ExecutablePath = Join-Path $nativeCode 'Fabric.exe'
                            CreationDate = $secondFloor.AddMilliseconds(250)
                        }
                    }
                    'ProcessId = 103' {
                        [pscustomobject]@{
                            ProcessId = [uint32]103; ParentProcessId = [uint32]100
                            ExecutablePath = Join-Path $script:runtime.FabricDataRoot '_App\_Node_0\__FabricSystem_App4294967295\ES.Code.Current\EventStore.Service.exe'
                            CreationDate = $secondFloor.AddMilliseconds(700)
                        }
                    }
                }
            } else {
                throw 'Unexpected CIM class'
            }
        }
        function Get-FabricLiftHttpRegistrations { }
        function Test-FabricLiftClientListener { param($Endpoint) $script:status -ceq 'Running' }
        function Get-NetTCPConnection { param($ErrorAction) }
        function Get-NetUDPEndpoint { param($ErrorAction) }
        function Get-FabricLiftHostPortRanges { }
        function Resolve-FabricLiftSdkInstall { [pscustomobject]@{ CodePath = $nativeCode } }
        function New-FabricLiftConfigObject {
            param($Install, $NodeTypes, $DataRoot, $LogRoot)
            [pscustomobject]@{ topology = Get-FabricLiftTopologyHash $NodeTypes $DataRoot $LogRoot }
        }
        function New-FabricLiftBundle {
            param($Request, $NodeTypes, $WorkRoot, $DataRoot, $LogRoot, $Generation, $ConfigJson)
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
            $script:calls += 'configure'
            $script:configured = $true
            $script:runtime = [pscustomobject]@{ FabricDataRoot = $FabricDataRoot; FabricLogRoot = $FabricLogRoot }
            [void][IO.Directory]::CreateDirectory($FabricDataRoot)
            [void][IO.Directory]::CreateDirectory($FabricLogRoot)
            Write-FabricLiftUtf8File (Join-Path $FabricLogRoot 'native.log') 'native' -CreateNew
            [IO.File]::Copy($ClusterManifestPath, (Join-Path $FabricDataRoot 'clusterManifest.xml'))
            if ($script:dedicatedParent) {
                $acl = [Security.AccessControl.DirectorySecurity]::new()
                $acl.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;0x1301bf;;;LS)(A;OICI;0x1301bf;;;NS)(A;OICI;FA;;;BA)')
                [IO.Directory]::SetAccessControl($FabricDataRoot, $acl)
                [IO.Directory]::SetAccessControl($FabricLogRoot, $acl)
            }
            if ($script:createAppNodeEventStore) {
                $appEs = Join-Path $FabricDataRoot '_App\_Node_0\__FabricSystem_App4294967295\ES.Code.Current\EventStore.Service.exe'
                Write-FabricLiftUtf8File $appEs 'REAL_ES_BINARY_BYTES' -CreateNew
            }
            $script:topology = New-FabricLiftExpectedTopology $request.nodeTypes
        }
        function Start-Service {
            param($Name, $ErrorAction)
            $script:calls += 'start'
            $script:status = 'Running'
            if ($script:dedicatedParent) {
                foreach ($sub in '_App', 'IB') {
                    $dir = Join-Path $script:runtime.FabricDataRoot $sub
                    [void][IO.Directory]::CreateDirectory($dir)
                    & "$env:SystemRoot\System32\icacls.exe" $dir /setowner '*S-1-5-20' | Out-Null
                    if ($LASTEXITCODE -ne 0) { throw 'Could not apply the native NETWORK SERVICE test owner.' }
                }
            }
            if ($script:createAppNodeEventStoreOnStart) {
                $appEs = Join-Path $script:runtime.FabricDataRoot '_App\_Node_0\__FabricSystem_App4294967295\ES.Code.Current\EventStore.Service.exe'
                Write-FabricLiftUtf8File $appEs 'REAL_ES_BINARY_BYTES' -CreateNew
            }
        }
        function Remove-ServiceFabricNodeConfiguration {
            param([switch]$Force, [switch]$Confirm, [switch]$DeleteLog, $ErrorAction)
            if (-not $Force -or $Confirm -or $DeleteLog -or $script:status -cne 'Stopped') { throw 'Unexpected removal' }
            $script:calls += 'remove'
            if ($script:targetInfoOnRemove) {
                Write-FabricLiftUtf8File (Join-Path $script:runtime.FabricDataRoot 'TargetInformation.xml') $script:targetInfoOnRemove -CreateNew
            }
            [IO.File]::Delete((Join-Path $script:runtime.FabricDataRoot 'clusterManifest.xml'))
            if ($script:dropDataAndRedirectLogOnRemove) {
                $script:runtime = [pscustomobject]@{ FabricLogRoot = 'C:\Foreign\Logs' }
            }
            $script:configured = $false
        }
        function Assert-FabricLiftActiveManifest {
            param($Endpoint, $ExpectedManifestSha256, $NodeTypes, $DataRoot, $LogRoot, $WorkRoot, $Deadline,
                [switch]$SkipConnect, [switch]$SkipSdkValidation, [switch]$AllowMissingBootstrap, [scriptblock]$ImageStoreAction)
            $effectiveData = if ($DataRoot) { $DataRoot } else { $script:runtime.FabricDataRoot }
            $path = Join-Path $effectiveData 'clusterManifest.xml'
            $null = Read-FabricLiftXmlFile $path $ExpectedManifestSha256
            if ($ImageStoreAction) { & $ImageStoreAction (Join-Path $effectiveData 'ImageStoreShare') }
            $path
        }
        function Connect-ServiceFabricCluster { param($ConnectionEndpoint, $ConnectionInitializationTimeoutInSec, $TimeoutSec, $ErrorAction) }
        function Get-ServiceFabricClusterManifest {
            param($TimeoutSec, $ErrorAction)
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
        function Get-ServiceFabricServiceHealth { param($ServiceName, $TimeoutSec) 'Ok' }
        function Get-ServiceFabricApplication { param($ApplicationName, $TimeoutSec, $ErrorAction) }
        function Get-ServiceFabricApplicationType {
            param([switch]$UsePaging, $TimeoutSec, $ErrorAction)
            if (-not $UsePaging) { throw 'Retirement must query all registrations' }
        }
        function Get-FabricLiftPinnedImageStore { param($Manifest, $RuntimeData) Join-Path $RuntimeData 'ImageStoreShare' }
        function Wait-FabricLiftObservationReady {
            param($Endpoint, $OnlyApplicationName, $ExpectedManifestSha256, $TimeoutSeconds, $Deadline,
                $WorkRoot, $OwnedDeployments, $ConsecutiveReady, [switch]$RequireApplication, [switch]$ClusterOnly, $Generation)
            Get-FabricLiftObservation $Endpoint $OnlyApplicationName $ExpectedManifestSha256 `
                -WorkRoot $WorkRoot -OwnedDeployments $OwnedDeployments -ClusterOnly:$ClusterOnly -Generation $Generation
        }
        function Assert-Calls([string]$Expected) {
            $actual = $script:calls -join ','
            if ($actual -cne $Expected) { throw "Calls '$actual' != '$Expected'" }
        }
        function Assert-Rejected([string]$Fragment) {
            try {
                $null = Invoke-FabricLiftRequest $request
            } catch [InvalidOperationException] {
                if ($_.Exception.Message -clike "*$Fragment*") { return }
                throw
            }
            throw "Expected rejection containing '$Fragment'"
        }
        """;
}
