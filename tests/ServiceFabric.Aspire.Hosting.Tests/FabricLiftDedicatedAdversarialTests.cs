using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
public sealed class FabricLiftDedicatedAdversarialTests
{
    [TestMethod]
    [TestCategory("NativeOnly")]
    public void PostRetireConfiguredCheckTreatsNativeUnconfiguredNullOutputAsUnconfigured()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string script = """
            $ErrorActionPreference = 'Stop'
            $WarningPreference = 'SilentlyContinue'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            $postRemoveData = Join-Path $PWD 'post-remove-data'
            $postRemoveLog = Join-Path $PWD 'post-remove-log'
            [void][IO.Directory]::CreateDirectory($postRemoveData)
            [void][IO.Directory]::CreateDirectory($postRemoveLog)
            Write-FabricLiftUtf8File (Join-Path $postRemoveData 'FabricLiftFreshOwnership.json') '{}' -CreateNew
            $env:FabricDataRoot = $postRemoveData
            $env:FabricLogRoot = $postRemoveLog

            $runtime = [pscustomobject]@{
                FabricDataRoot = $postRemoveData
                FabricLogRoot = $postRemoveLog
            }
            $nativeOnlyConfigured = [bool](Test-FabricLiftConfigured $runtime -NativeOnly)
            $withoutManifestConfigured = [bool](Test-FabricLiftConfigured $runtime)
            [Console]::Out.Write((ConvertTo-Json @{
                nativeOnlyConfigured = $nativeOnlyConfigured
                withoutManifestConfigured = $withoutManifestConfigured
            } -Compress))
            """;

        var result = harness.RunIsolatedScript(script, mockDedicatedHost: false);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        Assert.IsFalse(
            doc.RootElement.GetProperty("nativeOnlyConfigured").GetBoolean(),
            "Real Get-ServiceFabricNodeConfiguration emits null via WriteObject(null) when unconfigured; Test-FabricLiftConfigured -NativeOnly treated @(null).Count == 1 as configured."
        );
        Assert.IsFalse(
            doc.RootElement.GetProperty("withoutManifestConfigured").GetBoolean(),
            "Real Get-ServiceFabricNodeConfiguration emits null when registered FabricDataRoot has no manifest; Test-FabricLiftConfigured falsely reported configured."
        );
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedAnchorAclCheckAcceptsStandardWindowsSoftwareKeyInWindowsPowerShell()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string script = """
            $ErrorActionPreference = 'Stop'
            $WarningPreference = 'SilentlyContinue'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Dedicated.ps1')

            $inheritedAccepted = $false
            $inheritedError = ''
            try {
                Assert-FabricLiftAnchorAcl 'HKLM:\SOFTWARE'
                $inheritedAccepted = $true
            } catch {
                $inheritedError = "$($_.Exception.GetType().FullName): $($_.Exception.Message)"
            }

            $env:PSModulePath = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\Modules'
            $cleanAccepted = $false
            $cleanError = ''
            try {
                Assert-FabricLiftAnchorAcl 'HKLM:\SOFTWARE'
                $cleanAccepted = $true
            } catch {
                $cleanError = "$($_.Exception.GetType().FullName): $($_.Exception.Message)"
            }

            [Console]::Out.Write((ConvertTo-Json @{
                inheritedAccepted = $inheritedAccepted
                inheritedError = $inheritedError
                cleanAccepted = $cleanAccepted
                cleanError = $cleanError
            } -Compress))
            """;

        var result = harness.RunIsolatedScript(script, mockDedicatedHost: true);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        Assert.IsTrue(
            doc.RootElement.GetProperty("cleanAccepted").GetBoolean(),
            $"Assert-FabricLiftAnchorAcl rejected standard Windows HKLM:\\SOFTWARE under Windows PowerShell 5.1 module path: {doc.RootElement.GetProperty("cleanError").GetString()}"
        );
        Assert.IsTrue(
            doc.RootElement.GetProperty("inheritedAccepted").GetBoolean(),
            $"Assert-FabricLiftAnchorAcl failed when AppHost inherits PowerShell 7 PSModulePath: {doc.RootElement.GetProperty("inheritedError").GetString()}"
        );
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void HttpSysRegistrationParserHandlesRealVerboseNetshOutputAndIpBoundPrefixes()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string script = """
            $ErrorActionPreference = 'Stop'
            $WarningPreference = 'SilentlyContinue'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Dedicated.ps1')

            function Get-FabricLiftHttpRequestQueues {
                @(
                    ''
                    'Snapshot of HTTP service state (Request Queue View): '
                    '----------------------------------------------------- '
                    ''
                    'Request queue name: Request queue is unnamed.'
                    '    Version: 2.0'
                    '    State: Active'
                    '    Request queue 503 verbosity level: Basic'
                    '    Max requests: 1000'
                    '    Number of active processes attached: 1'
                    '    Processes:'
                    '        ID: 5364, image: C:\Program Files\Vendor\LocalAgent.exe'
                    '        Services: LocalAgent'
                    '        Tagged Service: LocalAgent'
                    '    URL groups:'
                    '    URL group ID: FE00000620000001'
                    '        State: Active'
                    '        Request queue name: Request queue is unnamed.'
                    '        Properties:'
                    '            Max bandwidth: inherited'
                    '            Number of registered URLs: 1'
                    '            Registered URLs:'
                    '                HTTP://127.0.0.1:28390:127.0.0.1/'
                    '        Server session ID: FF00000610000001'
                    '            Version: 2.0'
                    '            State: Active'
                    '            Properties:'
                    '                Max bandwidth: 4294967295'
                    '                Timeouts:'
                    '                    Entity body timeout (secs): 120'
                    'Request queue name: Request queue is unnamed.'
                    '    Version: 2.0'
                    '    State: Active'
                    '    Request queue 503 verbosity level: Basic'
                    '    Number of active processes attached: 1'
                    '    Processes:'
                    '        ID: 103, image: C:\Dedicated\data\_App\_Node_0\__FabricSystem_App4294967295\ES.Code.Current\EventStore.Service.exe'
                    '    URL groups:'
                    '    URL group ID: FF0000002000002F'
                    '        State: Active'
                    '        Request queue name: Request queue is unnamed.'
                    '        Properties:'
                    '            Max bandwidth: inherited'
                    '            Number of registered URLs: 1'
                    '            Registered URLs:'
                    '                HTTP://+:30001/'
                    '        Server session ID: FE00000010000017'
                    '            Version: 2.0'
                    '            State: Active'
                    '            Properties:'
                    '                Max bandwidth: 4294967295'
                    '                Timeouts:'
                    '                    Entity body timeout (secs): 120'
                )
            }

            $parsed = @(Get-FabricLiftHttpRegistrations)
            $es = @($parsed | Where-Object Port -EQ 30001)
            [Console]::Out.Write((ConvertTo-Json @{
                totalCount = $parsed.Count
                esCount = $es.Count
                esHost = if ($es.Count -eq 1) { [string]$es[0].Host } else { '' }
                esPath = if ($es.Count -eq 1) { [string]$es[0].Path } else { '' }
                esActive = if ($es.Count -eq 1) { [bool]$es[0].Active } else { $false }
                esOwner = if ($es.Count -eq 1 -and $es[0].Owners.Count -eq 1) { [int]$es[0].Owners[0] } else { 0 }
            } -Compress))
            """;

        var result = harness.RunIsolatedScript(script, mockDedicatedHost: true);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        Assert.AreEqual(2, doc.RootElement.GetProperty("totalCount").GetInt32());
        Assert.AreEqual(1, doc.RootElement.GetProperty("esCount").GetInt32());
        Assert.AreEqual("+", doc.RootElement.GetProperty("esHost").GetString());
        Assert.AreEqual("/", doc.RootElement.GetProperty("esPath").GetString());
        Assert.IsTrue(doc.RootElement.GetProperty("esActive").GetBoolean());
        Assert.AreEqual(103, doc.RootElement.GetProperty("esOwner").GetInt32());
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedResetAttributesEventStoreUnderAppNodeFolderAndDynamicHttpExclusionOnly()
    {
        var result = RunAdversarialLifecycle(
            """
            $fakeWin = Join-Path $PWD 'fake-win-es'
            $fakeSys32 = Join-Path $fakeWin 'System32'
            [void][IO.Directory]::CreateDirectory($fakeSys32)
            $fakeNetsh = Join-Path $fakeSys32 'netsh.exe'
            Add-Type -OutputAssembly $fakeNetsh -OutputType ConsoleApplication -TypeDefinition @'
            using System;
            public static class FakeEventStoreNetsh
            {
                public static int Main(string[] args)
                {
                    var joined = string.Join(" ", args ?? Array.Empty<string>()).ToLowerInvariant();
                    var mode = Environment.GetEnvironmentVariable("FL_ES_EXCL_MODE") ?? "none";
                    if (joined.Contains("show dynamicport"))
                    {
                        Console.WriteLine("Start Port      : 49152");
                        Console.WriteLine("Number of Ports : 16384");
                        return 0;
                    }
                    if (joined.Contains("show excludedportrange"))
                    {
                        Console.WriteLine("Start Port    End Port");
                        Console.WriteLine("----------    --------");
                        if (mode == "administered" && joined.Contains("tcp"))
                            Console.WriteLine("     30001       30001     *");
                        else if (mode == "dynamic-active" && joined.Contains("tcp"))
                            Console.WriteLine("     30001       30001");
                        return 0;
                    }
                    return 1;
                }
            }
            '@

            $codeEs = Join-Path $nativeCode '__FabricSystem_App4294967295\ES.Code.Current\EventStore.Service.exe'
            Write-FabricLiftUtf8File $codeEs 'REAL_ES_BINARY_BYTES' -CreateNew
            $script:createAppNodeEventStore = $true
            $script:includeEmptySystemReplicaAddress = $true
            $script:fakeNetshRoot = $fakeWin
            $script:useRealPortRanges = $true
            try {
                $env:FL_ES_EXCL_MODE = 'none'
                $old = Invoke-FabricLiftRequest $request

                $script:socketMode = 'appFolderEventStore'
                $request.overwrite = 'force'
                $env:FL_ES_EXCL_MODE = 'administered'
                Assert-Rejected 'Fresh allocation conflicts with reserved host port 30001.'
                Assert-Calls 'configure,start'

                $env:FL_ES_EXCL_MODE = 'dynamic-active'
                $new = Invoke-FabricLiftRequest $request
                Assert-Calls 'configure,start,stop,remove,configure,start'
                Assert-Residuals $old
                if ($new.generationId -ceq $old.generationId) { throw 'Expected new generation after EventStore attribution' }
            } finally {
                Remove-Item Env:\FL_ES_EXCL_MODE -ErrorAction SilentlyContinue
            }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("ADVERSARIAL_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedResetAttributesSameSecondNativeSocketsAndEstablishedClusterConnections()
    {
        var result = RunAdversarialLifecycle(
            """
            $request.nodeTypes = @([pscustomobject]@{ name = 'OldPrimary'; count = 2 })
            $script:socketMode = 'sameSecondAndEstablished'
            $old = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'

            $script:predateSocket = $true
            Assert-Rejected 'Fresh allocation conflicts with host-bound port 19000.'
            Assert-Calls 'configure,start'

            $script:predateSocket = $false
            $script:omitLeasePeer = $true
            Assert-Rejected 'Fresh allocation conflicts with host-bound port 19001.'
            Assert-Calls 'configure,start'

            $script:omitLeasePeer = $false
            $new = Invoke-FabricLiftRequest $request
            Assert-Calls 'configure,start,stop,remove,configure,start'
            Assert-Residuals $old
            if ($new.generationId -ceq $old.generationId) { throw 'Expected new generation after socket attribution' }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("ADVERSARIAL_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void ConfinedNativeJunctionsAllowRetirementButExternalTargetsDoNotGrantAuthority()
    {
        var result = RunAdversarialLifecycle(
            """
            $script:nativeLinkMode = 'internal'
            $first = Invoke-FabricLiftRequest $request
            if (-not $first.retirementEligibleAtCompletion) { throw 'Confined native link blocked retirement' }
            $request.overwrite = 'force'
            $script:nativeLinkMode = 'external'
            $second = Invoke-FabricLiftRequest $request
            if ($second.retirementEligibleAtCompletion) { throw 'External link granted retirement authority' }
            $path = Join-Path $request.dataRoot "$($second.generationId)\_Node_0\Fabric.Code"
            [IO.Directory]::Delete($path)
            Assert-Rejected 'Dedicated native tree was not proven at completion.'
            Assert-Calls 'configure,start,stop,remove,configure,start'
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("ADVERSARIAL_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedResetAllowsNativePostReadyRuntimeAndImageBuilderEntriesWhileRejectingForeignEntries()
    {
        var result = RunAdversarialLifecycle(
            """
            $old = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $data = Join-Path $request.dataRoot $old.generationId
            $log = Join-Path $request.logRoot $old.generationId

            # Native stand-in creates these after readiness. FabricLift must not
            # require a file inventory taken before the runtime creates them.
            foreach ($folder in 'IB', 'ImageBuilderProxy', 'ReplicatorLog') {
                $path = Join-Path $data $folder
                if ([IO.Directory]::Exists($path)) { throw 'Expected an entry created after readiness' }
                [void][IO.Directory]::CreateDirectory($path)
            }
            $sharedLog = [byte[]]@(0xFE, 0xFF, 0xEB, 0x00)
            [IO.File]::WriteAllBytes((Join-Path $data 'ReplicatorLog\ReplicatorShared.log'), $sharedLog)
            $checkpoint = @"
            Version: 1
            0
            "@
            Write-FabricLiftUtf8File (Join-Path $log 'fabric_DCALastEtlRead.dat') $checkpoint -CreateNew
            Write-FabricLiftUtf8File (Join-Path $log 'operational_DCALastEtlRead.dat') $checkpoint -CreateNew
            $script:targetInfoOnRemove = $uninstallTargetInfo

            $foreign = Join-Path $data 'ForeignUserFolder'
            [void][IO.Directory]::CreateDirectory($foreign)
            $script:untrustedPath = $foreign
            Assert-Rejected 'Dedicated native tree has an unproven link or protection.'
            Assert-Calls 'configure,start'
            [IO.Directory]::Delete($foreign)

            $script:untrustedPath = Join-Path $data 'ReplicatorLog\ReplicatorShared.log'
            Assert-Rejected 'Dedicated native tree has an unproven link or protection.'
            Assert-Calls 'configure,start'
            $script:untrustedPath = ''

            $new = Invoke-FabricLiftRequest $request
            Assert-Calls 'configure,start,stop,remove,configure,start'
            Assert-Residuals $old
            if ($new.generationId -ceq $old.generationId) { throw 'Expected new generation' }
            foreach ($entry in 'IB', 'ImageBuilderProxy', 'ReplicatorLog', 'TargetInformation.xml') {
                if (-not (Test-Path -LiteralPath (Join-Path $data $entry))) {
                    throw "Native removal survivor not left in place: $entry"
                }
            }
            $residualLog = [IO.File]::ReadAllBytes((Join-Path $data 'ReplicatorLog\ReplicatorShared.log'))
            if ([Convert]::ToBase64String($residualLog) -cne [Convert]::ToBase64String($sharedLog)) {
                throw 'Native removal survivor changed'
            }
            foreach ($name in 'fabric_DCALastEtlRead.dat', 'operational_DCALastEtlRead.dat') {
                if ([IO.File]::ReadAllText((Join-Path $log $name)) -cne $checkpoint) {
                    throw "Native removal survivor changed: $name"
                }
            }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("ADVERSARIAL_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedResetDoesNotConsumeResidualUninstallMetadataAndRejectsForeignPostRemovalRegistration()
    {
        var result = RunAdversarialLifecycle(
            """
            $old = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $script:targetInfoOnRemove = $uninstallTargetInfo.Replace('FabricSetup.exe', '..\Other\FabricSetup.exe')
            $script:redirectRootOnRemove = $true

            Assert-Rejected 'Registered Service Fabric roots do not match the dedicated generation.'
            Assert-Calls 'configure,start,stop,remove'
            if ((Get-FabricLiftDedicatedState).phase -cne 'retiring-remove' -or
                [IO.File]::ReadAllText((Join-Path $request.dataRoot "$($old.generationId)\TargetInformation.xml")) -cne
                    $script:targetInfoOnRemove) {
                throw 'Partial removal lost evidence or touched residual metadata'
            }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("ADVERSARIAL_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedResetRejectsSubstitutedAncestorWithUnchangedRootAndImmediateParent()
    {
        var result = RunAdversarialLifecycle(
            """
            $outer = Join-Path ([IO.Path]::GetDirectoryName($request.dataRoot)) 'outer'
            $parent = Join-Path $outer 'parent'
            [void][IO.Directory]::CreateDirectory($parent)
            $request.dataRoot = Join-Path $parent 'data'
            $null = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $parentId = Get-FabricLiftDirectoryId $parent
            $rootId = Get-FabricLiftDirectoryId $request.dataRoot

            [IO.Directory]::Move($outer, "$outer-old")
            [void][IO.Directory]::CreateDirectory($outer)
            [IO.Directory]::Move((Join-Path "$outer-old" 'parent'), $parent)
            if ((Get-FabricLiftDirectoryId $parent) -cne $parentId -or
                (Get-FabricLiftDirectoryId $request.dataRoot) -cne $rootId) {
                throw 'Fixture changed an immediate directory pin instead of an ancestor'
            }

            Assert-Rejected 'Dedicated protected directory identity changed.'
            Assert-Calls 'configure,start'
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void FreshRejectsWritableParentBeforeCreatingAnyDedicatedRoot()
    {
        var result = RunAdversarialLifecycle(
            """
            $script:untrustedPath = [IO.Path]::GetDirectoryName($request.workRoot)
            Assert-Rejected 'Dedicated path is not administrator-protected.'
            Assert-Calls ''
            foreach ($root in @($request.workRoot, $request.dataRoot, $request.logRoot)) {
                if ([IO.Directory]::Exists($root)) { throw 'Created child before protecting parent' }
            }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("ADVERSARIAL_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void ClientListenerHelperDetectsActiveLoopbackServerAndRejectsInvalidEndpoints()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var activeEndpoint = listener.LocalEndpoint.ToString();
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            $active = [bool](Test-FabricLiftClientListener '{{activeEndpoint}}')
            $nonLoopbackRejected = $false
            try {
                [void](Test-FabricLiftClientListener '10.0.0.1:19000')
            } catch [InvalidOperationException] {
                $nonLoopbackRejected = ($_.Exception.Message -ceq 'Endpoint must be a numeric IPv4 loopback address and port.')
            }
            $zeroPortRejected = $false
            try {
                [void](Test-FabricLiftClientListener '127.0.0.1:0')
            } catch [InvalidOperationException] {
                $zeroPortRejected = ($_.Exception.Message -ceq 'Endpoint is outside the local loopback range.')
            }
            [Console]::Out.Write((ConvertTo-Json @{
                active = $active
                nonLoopbackRejected = $nonLoopbackRejected
                zeroPortRejected = $zeroPortRejected
            } -Compress))
            """;

        var result = harness.RunIsolatedScript(script, mockDedicatedHost: true);
        listener.Stop();

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        Assert.IsTrue(doc.RootElement.GetProperty("active").GetBoolean());
        Assert.IsTrue(doc.RootElement.GetProperty("nonLoopbackRejected").GetBoolean());
        Assert.IsTrue(doc.RootElement.GetProperty("zeroPortRejected").GetBoolean());
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void PackagedAssemblyEmbedsExactRuntimeScriptsAndExcludesOfflineTestRunner()
    {
        var assembly = typeof(ServiceFabricClusterResource).Assembly;

        var scriptResources = assembly
            .GetManifestResourceNames()
            .Where(name => name.StartsWith("FabricLift.Scripts.", StringComparison.Ordinal))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        CollectionAssert.AreEqual(
            new[]
            {
                "FabricLift.Scripts.FabricLift.Bundle.ps1",
                "FabricLift.Scripts.FabricLift.Common.ps1",
                "FabricLift.Scripts.FabricLift.Dedicated.ps1",
                "FabricLift.Scripts.FabricLift.NativeFileSystem.ps1",
                "FabricLift.Scripts.FabricLift.Operations.ps1",
                "FabricLift.Scripts.FabricLift.ps1",
            },
            scriptResources
        );
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DashboardNodeIconsFollowExactDeclaredNodeTypeOrderAndPersistInInitialSnapshots()
    {
        var builder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions { DisableDashboard = true }
        );
        var types = Enumerable
            .Range(1, 8)
            .Select(index => new ServiceFabricNodeType($"Role{index}", 1))
            .ToArray();

        builder.AddServiceFabricCluster("fabric", types);

        var nodes = builder.Resources.OfType<ServiceFabricNodeResource>().ToArray();
        var annotationIcons = nodes
            .Select(node => node.Annotations.OfType<ResourceIconAnnotation>().Single().IconName)
            .ToArray();
        var snapshotIcons = nodes
            .Select(node =>
                node.Annotations.OfType<ResourceSnapshotAnnotation>()
                    .Single()
                    .InitialSnapshot.IconName
            )
            .ToArray();
        var expectedIcons = new[]
        {
            "Server",
            "Database",
            "Cloud",
            "Desktop",
            "Laptop",
            "Globe",
            "Cube",
            "Home",
        };
        CollectionAssert.AreEqual(expectedIcons, annotationIcons);
        CollectionAssert.AreEqual(expectedIcons, snapshotIcons);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void RetirementMatchesCompletedDeploymentsAndRejectsReplacementRegistrationIdentity()
    {
        var result = RunAdversarialLifecycle(
            """
            $old = Invoke-FabricLiftRequest $request
            $name = 'fabric:/Guest'
            $package = Join-Path $PWD 'guest-pkg'
            $appManifest = '<ApplicationManifest ApplicationTypeName="GuestType" ApplicationTypeVersion="1.0" />'
            Write-FabricLiftUtf8File (Join-Path $package 'ApplicationManifest.xml') $appManifest -CreateNew
            $typeStore = Join-Path $script:runtime.FabricDataRoot 'ImageStoreShare\Store\GuestType'
            $script:registrationPath = Join-Path $typeStore 'ApplicationManifest.1.0.xml'
            $script:registered = $false
            $script:deployed = $false
            function Test-ServiceFabricApplicationPackage { param($ApplicationPackagePath, $ApplicationParameter) $true }
            function Get-FabricLiftProvisionedManifestHash { param($Manifest, $TypeName, $CodePath) Get-FabricLiftXmlHash $Manifest }
            function Get-ServiceFabricApplication {
                param($ApplicationName, $TimeoutSec, $ErrorAction)
                if ($script:deployed -and (-not $ApplicationName -or $ApplicationName -ceq $name)) {
                    [pscustomobject]@{ ApplicationName = $name; ApplicationTypeName = 'GuestType'; ApplicationTypeVersion = '1.0'
                        ApplicationStatus = 'Ready'; ApplicationParameters = @{} }
                }
            }
            function Get-ServiceFabricApplicationType {
                param($ApplicationTypeName, $ApplicationTypeVersion, [switch]$UsePaging, $TimeoutSec, $ErrorAction)
                if ($script:registered) {
                    if (-not $ApplicationTypeName -and -not $UsePaging) { throw 'Unpaged retirement query' }
                    [pscustomobject]@{ ApplicationTypeName = 'GuestType'; ApplicationTypeVersion = '1.0'; Status = 'Available' }
                }
            }
            function Copy-ServiceFabricApplicationPackage {
                param($ApplicationPackagePath, $ImageStoreConnectionString, $ApplicationPackagePathInImageStore, $TimeoutSec, $ErrorAction)
                Copy-Item -LiteralPath $ApplicationPackagePath `
                    -Destination (Join-Path $ImageStoreConnectionString.Substring(5) $ApplicationPackagePathInImageStore) -Recurse
            }
            function Register-ServiceFabricApplicationType {
                param($ApplicationPathInImageStore, $ApplicationPackageCleanupPolicy, $TimeoutSec, $ErrorAction)
                Write-FabricLiftUtf8File $script:registrationPath $appManifest -CreateNew
                $script:registered = $true
            }
            function Get-ServiceFabricApplicationManifest {
                param($ApplicationTypeName, $ApplicationTypeVersion, $TimeoutSec, $ErrorAction)
                [IO.File]::ReadAllText($script:registrationPath)
            }
            function New-ServiceFabricApplication {
                param($ApplicationName, $ApplicationTypeName, $ApplicationTypeVersion, $ApplicationParameter, $TimeoutSec, $ErrorAction)
                Write-FabricLiftUtf8File (Join-Path $typeStore 'apps\GuestType_App1\ApplicationInstance.1.xml') `
                    '<ApplicationInstance NameUri="fabric:/Guest" ApplicationTypeName="GuestType" ApplicationTypeVersion="1.0" ApplicationId="GuestType_App1" Version="1" />' -CreateNew
                $script:deployed = $true
            }
            $null = Invoke-FabricLiftRequest ([pscustomobject]@{
                operation = 'deploy'; endpoint = $request.endpoint; nodeTypes = $request.nodeTypes
                workRoot = $request.workRoot; dataRoot = $request.dataRoot; logRoot = $request.logRoot
                manifestSha256 = $old.manifestSha256; generationId = $old.generationId
                applicationName = $name; packagePath = $package
            })
            if ((Get-FabricLiftDedicatedState).deploymentReceipts.Count -ne 1) { throw 'No protected deployment receipt' }
            $request.overwrite = 'force'
            $instance = Join-Path $typeStore 'apps\GuestType_App1\ApplicationInstance.1.xml'
            $upgrade = Join-Path (Split-Path -Parent $instance) 'ApplicationInstance.2.xml'
            [IO.File]::Copy($instance, $upgrade)
            Assert-Rejected 'Dedicated application instance version changed.'
            [IO.File]::Delete($upgrade)
            [IO.File]::Move($script:registrationPath, "$script:registrationPath.saved")
            Write-FabricLiftUtf8File $script:registrationPath $appManifest -CreateNew
            Assert-Rejected 'Native application inventory does not match protected deployment receipts.'
            Assert-Calls 'configure,start'
            [IO.File]::Delete($script:registrationPath)
            [IO.File]::Move("$script:registrationPath.saved", $script:registrationPath)
            $new = Invoke-FabricLiftRequest $request
            if ($new.retirement.generationId -cne $old.generationId) { throw 'Retirement did not use old deployment proofs' }
            Assert-Calls 'configure,start,stop,remove,configure,start'
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("ADVERSARIAL_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedResetNeverTrustsStaleRetiredOrPreplantedApplicationDeploymentMarkers()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var packageDir = harness.CreateDirectoryPackage(
            "marker-trust-pkg",
            """
            <?xml version="1.0" encoding="utf-8"?>
            <ApplicationManifest ApplicationTypeName="GuestType" ApplicationTypeVersion="1.0.0"
                                 xmlns="http://schemas.microsoft.com/2011/01/fabric"
                                 xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" />
            """
        );
        var result = RunAdversarialLifecycle(
            $$"""
            $first = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $second = Invoke-FabricLiftRequest $request

            $pkgPath = '{{packageDir.Replace("'", "''", StringComparison.Ordinal)}}'
            $appName = 'fabric:/Guest'
            $mutatingDeployCalls = [System.Collections.Generic.List[string]]::new()
            $script:liveApps = @()
            $script:liveTypes = @()
            function Test-ServiceFabricApplicationPackage { param($ApplicationPackagePath, $ApplicationParameter) $true }
            function Get-FabricLiftProvisionedManifestHash { param([xml]$Manifest, [string]$TypeName, [string]$CodePath) Get-FabricLiftXmlHash $Manifest }
            function Get-ServiceFabricApplication { param($ApplicationName, $TimeoutSec) $script:liveApps }
            function Get-ServiceFabricApplicationType { param($ApplicationTypeName, $ApplicationTypeVersion, $TimeoutSec) $script:liveTypes }
            function Copy-ServiceFabricApplicationPackage { $mutatingDeployCalls.Add('Copy'); throw 'Unexpected Copy' }
            function Register-ServiceFabricApplicationType { $mutatingDeployCalls.Add('Register'); throw 'Unexpected Register' }
            function New-ServiceFabricApplication { $mutatingDeployCalls.Add('NewApp'); throw 'Unexpected NewApp' }

            $manifestXml = Read-FabricLiftXmlFile (Join-Path $pkgPath 'ApplicationManifest.xml')
            $treeHash = Get-FabricLiftDirectoryHash $pkgPath
            $paramHash = Get-FabricLiftParameterHash @{}
            $appManifestHash = Get-FabricLiftXmlHash $manifestXml
            $fakeId = 'a' * 32
            $forgedMarker = [pscustomobject][ordered]@{
                schemaVersion = 3
                manifestSha256 = $second.manifestSha256
                packageSha256 = $treeHash
                treeSha256 = $treeHash
                applicationName = $appName
                applicationType = 'GuestType'
                applicationTypeVersion = '1.0.0'
                applicationManifestSha256 = $appManifestHash
                nativeApplicationId = 'GuestType_App1'
                parametersSha256 = $paramHash
                imagePath = "FabricLift/$fakeId"
                completed = $true
            }
            $unscopedPath = Get-FabricLiftDeploymentMarkerPath $request.workRoot $appName $null
            $retiredPath = Get-FabricLiftDeploymentMarkerPath $request.workRoot $appName $first.generationId
            $preplantedPath = Get-FabricLiftDeploymentMarkerPath $request.workRoot $appName $second.generationId
            Write-FabricLiftUtf8File $unscopedPath (ConvertTo-FabricLiftJson $forgedMarker) -CreateNew
            Write-FabricLiftUtf8File $retiredPath (ConvertTo-FabricLiftJson $forgedMarker) -CreateNew
            Write-FabricLiftUtf8File $preplantedPath (ConvertTo-FabricLiftJson $forgedMarker) -CreateNew

            $staleObserveRejected = $false
            try {
                [void](Invoke-FabricLiftRequest ([pscustomobject]@{
                    operation = 'observe'
                    endpoint = '127.0.0.1:19000'
                    workRoot = $request.workRoot
                    dataRoot = $request.dataRoot
                    logRoot = $request.logRoot
                    manifestSha256 = $first.manifestSha256
                    generationId = $first.generationId
                    ownedDeployments = [pscustomobject]@{ 'fabric:/Guest' = $fakeId }
                }))
            } catch [InvalidOperationException] {
                $staleObserveRejected = ($_.Exception.Message -ceq 'Dedicated deployment does not match the completed generation.')
            }
            if (-not $staleObserveRejected) { throw 'Retired generation observe was not rejected.' }

            $deployReq = [pscustomobject]@{
                operation = 'deploy'
                endpoint = '127.0.0.1:19000'
                workRoot = $request.workRoot
                dataRoot = $request.dataRoot
                logRoot = $request.logRoot
                manifestSha256 = $second.manifestSha256
                generationId = $second.generationId
                nodeTypes = $request.nodeTypes
                applicationName = $appName
                packagePath = $pkgPath
                parameters = [pscustomobject]@{}
            }
            $preplantedEmptyClusterRejected = $false
            try {
                [void](Invoke-FabricLiftRequest $deployReq)
            } catch [InvalidOperationException] {
                $preplantedEmptyClusterRejected = ($_.Exception.Message -ceq 'Dedicated deployment has no protected completion receipt.')
            }
            if (-not $preplantedEmptyClusterRejected) { throw 'Preplanted marker on empty new generation was trusted.' }

            Remove-Item -LiteralPath $preplantedPath -Force
            $script:liveApps = @([pscustomobject]@{
                ApplicationName = $appName
                ApplicationTypeName = 'GuestType'
                ApplicationTypeVersion = '1.0.0'
                ApplicationParameters = @{}
            })
            $script:liveTypes = @([pscustomobject]@{
                ApplicationTypeName = 'GuestType'
                ApplicationTypeVersion = '1.0.0'
            })
            $unscopedOrRetiredTrusted = $true
            try {
                [void](Invoke-FabricLiftRequest $deployReq)
            } catch [InvalidOperationException] {
                if ($_.Exception.Message -ceq 'An application or type registration already exists without ownership proof.') {
                    $unscopedOrRetiredTrusted = $false
                } else {
                    throw
                }
            }
            if ($unscopedOrRetiredTrusted -or $mutatingDeployCalls.Count -ne 0) {
                throw 'Unscoped or retired app marker was trusted in new generation.'
            }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("ADVERSARIAL_OK", result.Stdout);
    }

    private static FabricLiftScriptResult RunAdversarialLifecycle(string scenario)
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var (work, data, log) = harness.CreateIsolatedRoots("adversarial");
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
            {{AdversarialFixture}}
            $request = ConvertFrom-Json -InputObject '{{json.Replace(
                "'",
                "''",
                StringComparison.Ordinal
            )}}'
            {{scenario}}
            [Console]::Out.Write('ADVERSARIAL_OK')
            """;

        return harness.RunIsolatedScript(script, mockDedicatedHost: true);
    }

    private const string AdversarialFixture = """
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
        $script:pin = ''
        $script:topology = $null
        $script:socketMode = ''
        $script:createAppNodeEventStore = $false
        $script:includeEmptySystemReplicaAddress = $false
        $script:useRealPortRanges = $false
        $script:predateSocket = $false
        $script:omitLeasePeer = $false
        $script:untrustedPath = ''
        $script:redirectRootOnRemove = $false
        $script:nativeLinkMode = ''
        $script:targetInfoOnRemove = ''
        $uninstallTargetInfo = '<TargetInformation xmlns="http://schemas.microsoft.com/2011/01/fabric"><CurrentInstallation UndoUpgradeEntryPointExe="FabricSetup.exe" UndoUpgradeEntryPointExeParameters="/operation:Uninstall " /></TargetInformation>'
        $secondFloor = [DateTime]::new(2026, 12, 5, 16, 0, 10, [DateTimeKind]::Utc)
        $nativeCode = Join-Path $PWD 'Fabric\Fabric.Code'
        [void][IO.Directory]::CreateDirectory($nativeCode)

        function Get-FabricLiftDedicatedSecurityDescriptor {
            param([string]$Path, [bool]$Directory, [switch]$Link)
            if ($Path -ine $script:untrustedPath) {
                return [Security.AccessControl.RawSecurityDescriptor]::new('O:BAG:BAD:(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;BU)')
            }
            return [Security.AccessControl.RawSecurityDescriptor]::new('O:BAG:BAD:(A;;FA;;;SY)(A;;FA;;;BU)')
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
                if ($script:status -ne $Expected -or $Duration.TotalSeconds -le 0 -or
                    $Duration.TotalSeconds -gt 120) { throw 'Expected bounded service wait' }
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
                            ProcessId = [uint32]100
                            ParentProcessId = [uint32]20
                            ExecutablePath = Join-Path $PWD 'FabricHost.exe'
                            CreationDate = $secondFloor.AddSeconds(-5)
                        }
                    }
                    'ProcessId = 101' {
                        [pscustomobject]@{
                            ProcessId = [uint32]101
                            ParentProcessId = [uint32]100
                            ExecutablePath = Join-Path $nativeCode 'Fabric.exe'
                            CreationDate = $secondFloor.AddMilliseconds(250)
                        }
                    }
                    'ProcessId = 102' {
                        [pscustomobject]@{
                            ProcessId = [uint32]102
                            ParentProcessId = [uint32]100
                            ExecutablePath = Join-Path $nativeCode 'FabricGateway.exe'
                            CreationDate = $secondFloor.AddMilliseconds(540)
                        }
                    }
                    'ProcessId = 103' {
                        [pscustomobject]@{
                            ProcessId = [uint32]103
                            ParentProcessId = [uint32]100
                            ExecutablePath = Join-Path $script:runtime.FabricDataRoot '_App\_Node_0\__FabricSystem_App4294967295\ES.Code.Current\EventStore.Service.exe'
                            CreationDate = $secondFloor.AddMilliseconds(700)
                        }
                    }
                }
            } else { throw 'Unexpected host query' }
        }
        function Get-FabricLiftHttpRegistrations {
            if ($script:status -ceq 'Running' -and $script:socketMode -ceq 'appFolderEventStore') {
                [pscustomobject]@{
                    Scheme = 'http'
                    Host = '+'
                    Port = 30001
                    Path = '/'
                    Owners = @(103)
                    Active = $true
                }
            }
        }
        function Test-FabricLiftClientListener { param($Endpoint) $script:status -ceq 'Running' }
        function Get-NetTCPConnection {
            param($ErrorAction)
            if ($script:status -cne 'Running') { return }
            if ($script:socketMode -ceq 'appFolderEventStore') {
                [pscustomobject]@{ LocalAddress = '::'; LocalPort = [uint16]30001; OwningProcess = [uint32]4; State = 'Listen'; CreationTime = $secondFloor }
                [pscustomobject]@{ LocalAddress = '0.0.0.0'; LocalPort = [uint16]30001; OwningProcess = [uint32]4; State = 'Listen'; CreationTime = $secondFloor }
            } elseif ($script:socketMode -ceq 'sameSecondAndEstablished') {
                $gwTime = if ($script:predateSocket) { $secondFloor.AddSeconds(-2) } else { $secondFloor }
                [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = [uint16]19000; OwningProcess = [uint32]102; State = 'Listen'; CreationTime = $gwTime }
                [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = [uint16]19000; RemoteAddress = '127.0.0.1'; RemotePort = [uint16]49162; OwningProcess = [uint32]102; State = 'Established'; CreationTime = $secondFloor.AddSeconds(1) }
                [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = [uint16]19002; OwningProcess = [uint32]101; State = 'Listen'; CreationTime = $secondFloor }
                [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = [uint16]19002; RemoteAddress = '127.0.0.2'; RemotePort = [uint16]49163; OwningProcess = [uint32]101; State = 'Established'; CreationTime = $secondFloor.AddSeconds(1) }
                [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = [uint16]19001; OwningProcess = [uint32]4; State = 'Listen'; CreationTime = $secondFloor }
                [pscustomobject]@{ LocalAddress = '127.0.0.2'; LocalPort = [uint16]19001; OwningProcess = [uint32]4; State = 'Listen'; CreationTime = $secondFloor }
                foreach ($pair in @(
                    @{ Local = '127.0.0.1'; Peer = '127.0.0.2'; PeerPort = [uint16]49160 }
                    @{ Local = '127.0.0.2'; Peer = '127.0.0.1'; PeerPort = [uint16]49161 }
                )) {
                    $incoming = @{ LocalAddress = $pair.Local; LocalPort = [uint16]19001; OwningProcess = [uint32]4
                        State = 'Established'; CreationTime = $secondFloor.AddSeconds(1) }
                    if (-not $script:omitLeasePeer) {
                        $incoming.RemoteAddress = $pair.Peer
                        $incoming.RemotePort = $pair.PeerPort
                        [pscustomobject]@{ LocalAddress = $pair.Peer; LocalPort = $pair.PeerPort; RemoteAddress = $pair.Local
                            RemotePort = [uint16]19001; OwningProcess = [uint32]4; State = 'Established'; CreationTime = $incoming.CreationTime }
                    }
                    [pscustomobject]$incoming
                }
            }
        }
        function Get-NetUDPEndpoint { param($ErrorAction) }
        $script:fakeNetshRoot = ''
        $realGetPortRanges = ${function:Get-FabricLiftHostPortRanges}
        function Get-FabricLiftHostPortRanges {
            if ($script:useRealPortRanges -and $script:status -ceq 'Running') {
                $savedRoot = $env:SystemRoot
                try {
                    if ($script:fakeNetshRoot) { $env:SystemRoot = $script:fakeNetshRoot }
                    & $realGetPortRanges
                } finally {
                    $env:SystemRoot = $savedRoot
                }
            }
        }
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
            if ($script:nativeLinkMode) {
                $nodeRoot = Join-Path $FabricDataRoot '_Node_0'
                $target = if ($script:nativeLinkMode -ceq 'internal') { Join-Path $nodeRoot 'Fabric.11.3.365.1' }
                    else { Join-Path $request.dataRoot 'outside' }
                [void][IO.Directory]::CreateDirectory($nodeRoot)
                [void][IO.Directory]::CreateDirectory($target)
                $null = New-Item -ItemType Junction -Path (Join-Path $nodeRoot 'Fabric.Code') -Target $target
            }
            if ($script:createAppNodeEventStore) {
                $appEs = Join-Path $FabricDataRoot '_App\_Node_0\__FabricSystem_App4294967295\ES.Code.Current\EventStore.Service.exe'
                Write-FabricLiftUtf8File $appEs 'REAL_ES_BINARY_BYTES' -CreateNew
            }
            $script:pin = Get-FabricLiftHash $ClusterManifestPath
            $script:topology = New-FabricLiftExpectedTopology $request.nodeTypes
        }
        function Start-Service {
            param($Name, $ErrorAction)
            $script:calls += 'start'
            $script:status = 'Running'
        }
        function Remove-ServiceFabricNodeConfiguration {
            param([switch]$Force, [switch]$Confirm, [switch]$DeleteLog, $ErrorAction)
            if (-not $Force -or $Confirm -or $DeleteLog -or $script:status -cne 'Stopped') { throw 'Unexpected removal' }
            $script:calls += 'remove'
            if ($script:targetInfoOnRemove) {
                Write-FabricLiftUtf8File (Join-Path $script:runtime.FabricDataRoot 'TargetInformation.xml') $script:targetInfoOnRemove -CreateNew
            }
            [IO.File]::Delete((Join-Path $script:runtime.FabricDataRoot 'clusterManifest.xml'))
            if ($script:redirectRootOnRemove) { $script:runtime.FabricDataRoot = Join-Path $request.dataRoot 'foreign' }
            $script:configured = $false
        }
        function Assert-FabricLiftActiveManifest {
            param($Endpoint, $ExpectedManifestSha256, $NodeTypes, $DataRoot, $LogRoot, $WorkRoot, $Deadline,
                [switch]$SkipConnect, [switch]$SkipSdkValidation, [switch]$AllowMissingBootstrap, [scriptblock]$ImageStoreAction)
            $path = Join-Path $DataRoot 'clusterManifest.xml'
            $null = Read-FabricLiftXmlFile $path $ExpectedManifestSha256
            if ($ImageStoreAction) { & $ImageStoreAction (Join-Path $DataRoot 'ImageStoreShare') }
            $path
        }
        function Connect-ServiceFabricCluster {
            param($ConnectionEndpoint, $ConnectionInitializationTimeoutInSec, $TimeoutSec, $ErrorAction)
        }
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
        function Get-FabricLiftPinnedImageStore {
            param($Manifest, $RuntimeData)
            Join-Path $RuntimeData 'ImageStoreShare'
        }
        function Get-ServiceFabricDeployedReplica {
            param($NodeName, $ApplicationName, $TimeoutSec, $ErrorAction)
            if ($NodeName -ceq '_Node_0' -and $ApplicationName -ceq 'fabric:/System') {
                if ($script:includeEmptySystemReplicaAddress) {
                    [pscustomobject]@{
                        ServiceName = [uri]'fabric:/System/EventStoreService'
                        ServiceTypeName = 'EventStoreServiceType'
                        ServiceManifestName = 'ES'
                        CodePackageName = 'Code'
                        HostProcessId = [int64]103
                        ReplicaStatus = 'Ready'
                        Address = '{}'
                    }
                }
                [pscustomobject]@{
                    ServiceName = [uri]'fabric:/System/EventStoreService'
                    ServiceTypeName = 'EventStoreServiceType'
                    ServiceManifestName = 'ES'
                    CodePackageName = 'Code'
                    HostProcessId = [int64]103
                    ReplicaStatus = 'Ready'
                    Address = '{"Endpoints":{"RestEndpoint":"http://127.0.0.1:30001/"}}'
                }
            }
        }
        function Wait-FabricLiftObservationReady {
            param($Endpoint, $OnlyApplicationName, $ExpectedManifestSha256, $TimeoutSeconds, $Deadline,
                $WorkRoot, $OwnedDeployments, $ConsecutiveReady, [switch]$RequireApplication, [switch]$ClusterOnly, $Generation)
            Get-FabricLiftObservation $Endpoint $OnlyApplicationName $ExpectedManifestSha256 `
                -WorkRoot $WorkRoot -OwnedDeployments $OwnedDeployments -ClusterOnly:$ClusterOnly -Generation $Generation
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
        function Assert-Residuals($Response) {
            if (-not (Test-Path -LiteralPath (Join-Path $request.dataRoot "$($Response.generationId)\FabricLiftFreshOwnership.json")) -or
                -not (Test-Path -LiteralPath (Join-Path $request.logRoot "$($Response.generationId)\native.log")) -or
                -not (Test-Path -LiteralPath $Response.bundlePath)) { throw 'Native removal survivors were moved or removed' }
        }
        """;
}
