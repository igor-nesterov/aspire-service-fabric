using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
public sealed class FabricLiftMockedOperationsTests
{
    [TestMethod]
    public void MockedObserveFiltersSystemAppHandlesUosFailureAndValidatesLoopbackBounds()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string script = """
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            $fakeData = Join-Path $PWD 'mock-data'
            New-Item -ItemType Directory -Force -Path $fakeData | Out-Null
            Set-Content -LiteralPath (Join-Path $fakeData 'clusterManifest.xml') -Value '<ClusterManifest />' -Encoding UTF8

            function Import-FabricLiftServiceFabricModule { }
            function Connect-ServiceFabricCluster { param($ConnectionEndpoint, $ConnectionInitializationTimeoutInSec, $TimeoutSec) }
            function Get-ServiceFabricClusterHealth { param($TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricNode { param($TimeoutSec) @([pscustomobject]@{ NodeName = '_Node_0'; NodeType = 'Worker'; NodeStatus = 'Up'; HealthState = 'Ok'; IpAddressOrFQDN = '127.0.0.1' }) }
            function Get-ServiceFabricNodeHealth { param($NodeName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricApplication {
                param($TimeoutSec)
                @(
                    [pscustomobject]@{ ApplicationName = 'fabric:/System'; ApplicationTypeName = 'SystemType'; ApplicationTypeVersion = '1.0'; HealthState = 'Ok' },
                    [pscustomobject]@{ ApplicationName = 'fabric:/Guest'; ApplicationTypeName = 'GuestType'; ApplicationTypeVersion = '1.0.0'; HealthState = 'Ok' }
                )
            }
            function Get-ServiceFabricApplicationHealth { param($ApplicationName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricDeployedReplica {
                param($NodeName, $ApplicationName, $TimeoutSec)
                @([pscustomobject]@{ ServiceName = 'fabric:/Guest/Api'; Partitionid = [guid]::Empty; ReplicaOrInstanceId = 1; ReplicaStatus = 'Ready'; NodeName = $NodeName })
            }
            function Get-ServiceFabricServiceHealth { param($ServiceName, $TimeoutSec) throw 'UOS not enabled' }
            function Get-ItemProperty { param($LiteralPath, $ErrorAction) [pscustomobject]@{ FabricDataRoot = $fakeData } }

            $nonLoopbackRejected = $false
            try {
                [void](Invoke-FabricLiftRequest ([pscustomobject]@{ operation = 'observe'; endpoint = '10.0.0.5:19000' }))
            }
            catch [System.InvalidOperationException] {
                $nonLoopbackRejected = $true
            }
            if (-not $nonLoopbackRejected) { throw 'Expected non-loopback endpoint rejection.' }

            $obs = Invoke-FabricLiftRequest ([pscustomobject]@{ operation = 'observe'; endpoint = '127.0.0.1:19000' })
            [Console]::Out.Write((ConvertTo-Json $obs -Depth 8 -Compress))
            """;

        var result = harness.RunIsolatedScript(script);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        Assert.AreEqual("Ok", doc.RootElement.GetProperty("health").GetString());
        Assert.AreEqual("Unknown", doc.RootElement.GetProperty("uosHealth").GetString());
        var apps = doc.RootElement.GetProperty("applications").EnumerateArray().ToArray();
        Assert.AreEqual(1, apps.Length);
        Assert.AreEqual("fabric:/Guest", apps[0].GetProperty("name").GetString());
        Assert.AreEqual(64, doc.RootElement.GetProperty("manifestSha256").GetString()!.Length);
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public void ObservePreservesNodeNameOnNativeDeployedStatelessServiceInstance()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string script = """
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            $sfCode = (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Service Fabric').FabricCodePath
            $sfAsm = [Reflection.Assembly]::LoadFrom((Join-Path $sfCode 'System.Fabric.dll'))
            $psModuleDir = Split-Path (Get-Module -ListAvailable ServiceFabric | Select-Object -First 1).Path -Parent
            $psAsm = [Reflection.Assembly]::LoadFrom((Join-Path $psModuleDir 'Microsoft.ServiceFabric.Powershell.dll'))
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            $fakeData = Join-Path $PWD 'mock-native-replica-data'
            New-Item -ItemType Directory -Force -Path $fakeData | Out-Null
            Set-Content -LiteralPath (Join-Path $fakeData 'clusterManifest.xml') -Value '<ClusterManifest />' -Encoding UTF8

            $cmdletType = $psAsm.GetType('Microsoft.ServiceFabric.Powershell.GetDeployedReplica')
            $cmdletInstance = [System.Runtime.Serialization.FormatterServices]::GetUninitializedObject($cmdletType)
            $formatMethod = $cmdletType.GetMethod('FormatOutput', [Reflection.BindingFlags]'Instance,NonPublic,Public')
            $replicaType = $sfAsm.GetType('System.Fabric.Query.DeployedStatelessServiceInstance')
            $nativeReplica = [Activator]::CreateInstance($replicaType)
            $replicaType.GetProperty('ServiceName').SetValue($nativeReplica, [uri]'fabric:/Guest/GuestExe')
            $replicaType.GetProperty('ServiceTypeName').SetValue($nativeReplica, 'GuestExeType')
            $replicaType.GetProperty('Partitionid').SetValue($nativeReplica, [guid]::Empty)
            $replicaType.GetProperty('InstanceId').SetValue($nativeReplica, [int64]1001)
            $statusEnum = $replicaType.GetProperty('ReplicaStatus').PropertyType
            $replicaType.GetProperty('ReplicaStatus').SetValue($nativeReplica, [Enum]::Parse($statusEnum, 'Ready'))
            $formattedCmdletOutput = $formatMethod.Invoke($cmdletInstance, @(, $nativeReplica))

            function Import-FabricLiftServiceFabricModule { }
            function Connect-ServiceFabricCluster { param($ConnectionEndpoint, $ConnectionInitializationTimeoutInSec, $TimeoutSec) }
            function Get-ServiceFabricClusterHealth { param($TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricNode { param($TimeoutSec) @([pscustomobject]@{ NodeName = '_Node_0'; NodeType = 'Worker'; NodeStatus = 'Up'; HealthState = 'Ok'; IpAddressOrFQDN = '127.0.0.1' }) }
            function Get-ServiceFabricNodeHealth { param($NodeName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricApplication {
                param($TimeoutSec)
                @([pscustomobject]@{ ApplicationName = 'fabric:/Guest'; ApplicationTypeName = 'GuestType'; ApplicationTypeVersion = '1.0.0'; HealthState = 'Ok' })
            }
            function Get-ServiceFabricApplicationHealth { param($ApplicationName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricDeployedReplica { param($NodeName, $ApplicationName, $TimeoutSec) @($formattedCmdletOutput) }
            function Get-ServiceFabricServiceHealth { param($ServiceName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ItemProperty { param($LiteralPath, $ErrorAction) [pscustomobject]@{ FabricDataRoot = $fakeData } }

            $obs = Get-FabricLiftObservation '127.0.0.1:19000'
            [Console]::Out.Write((ConvertTo-Json $obs -Depth 8 -Compress))
            """;

        var result = harness.RunIsolatedScript(script);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        var replicaNodeName = doc
            .RootElement.GetProperty("applications")[0]
            .GetProperty("replicas")[0]
            .GetProperty("nodeName")
            .GetString();
        Assert.AreEqual("_Node_0", replicaNodeName);
    }

    [TestMethod]
    public void ObserveSucceedsOnUnconfiguredHostWithoutFabricDataRootRegistryValue()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string script = """
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            function Import-FabricLiftServiceFabricModule { }
            function Connect-ServiceFabricCluster { param($ConnectionEndpoint, $ConnectionInitializationTimeoutInSec, $TimeoutSec) }
            function Get-ServiceFabricClusterHealth { param($TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricNode { param($TimeoutSec) @([pscustomobject]@{ NodeName = '_Node_0'; NodeType = 'Worker'; NodeStatus = 'Up'; HealthState = 'Ok'; IpAddressOrFQDN = '127.0.0.1' }) }
            function Get-ServiceFabricNodeHealth { param($NodeName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricApplication { param($TimeoutSec) @() }
            function Get-ServiceFabricServiceHealth { param($ServiceName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ItemProperty { param($LiteralPath, $ErrorAction) [pscustomobject]@{ FabricVersion = '11.3.365.1' } }

            $obs = Invoke-FabricLiftRequest ([pscustomobject]@{ operation = 'observe'; endpoint = '127.0.0.1:19000' })
            [Console]::Out.Write((ConvertTo-Json $obs -Depth 6 -Compress))
            """;

        var result = harness.RunIsolatedScript(script);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
    }

    [TestMethod]
    public void ObserveRecoversAppReadinessOnlyAfterEachPartitionReachesPlacementTarget()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string script = """
            $ErrorActionPreference = 'Stop'
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            $script:converged = $false
            $first = [guid]'00000000-0000-0000-0000-000000000001'
            $second = [guid]'00000000-0000-0000-0000-000000000002'
            $guestService = 'fabric:/Guest-App/Guest-Service'
            function Import-FabricLiftServiceFabricModule { }
            function Connect-ServiceFabricCluster { param($ConnectionEndpoint, $ConnectionInitializationTimeoutInSec, $TimeoutSec) }
            function Get-ItemProperty { param($LiteralPath) [pscustomobject]@{} }
            function Get-ServiceFabricClusterHealth { param($TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricNode {
                param($TimeoutSec)
                foreach ($node in 1..3) {
                    [pscustomobject]@{ NodeName = "Node-$node"; NodeType = 'Worker-Role'; NodeStatus = 'Up'; IpAddressOrFQDN = "127.0.0.$node" }
                }
            }
            function Get-ServiceFabricNodeHealth { param($NodeName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricApplication {
                param($TimeoutSec)
                [pscustomobject]@{ ApplicationName = [uri]'fabric:/Guest-App'; ApplicationStatus = 'Ready' }
            }
            function Get-ServiceFabricApplicationHealth { param($ApplicationName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricServiceHealth { param($ServiceName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricService {
                param($ApplicationName, $TimeoutSec)
                [pscustomobject]@{ ServiceName = [uri]$guestService }
            }
            function Get-ServiceFabricServiceDescription {
                param($ServiceName, $TimeoutSec)
                [pscustomobject]@{
                    Kind = 'Stateless'; InstanceCount = 2
                    PartitionSchemeDescription = [pscustomobject]@{ Scheme = 'Named'; PartitionNames = @('first', 'second') }
                }
            }
            function Get-ServiceFabricPartition {
                param($ServiceName, $TimeoutSec)
                foreach ($id in $first, $second) {
                    [pscustomobject]@{
                        PartitionInformation = [pscustomobject]@{ Id = $id }; PartitionStatus = 'Ready'; ServiceKind = 'Stateless'
                    }
                }
            }
            function Get-ServiceFabricDeployedReplica {
                param($NodeName, $ApplicationName, $TimeoutSec)
                $number = [int]$NodeName.Split('-')[1]
                if ($number -ne 3 -or -not $script:converged) {
                    [pscustomobject]@{ ServiceName = $guestService; Partitionid = $first; InstanceId = $number; ReplicaStatus = 'Ready' }
                }
                if ($number -eq 1 -or ($number -eq 3 -and $script:converged)) {
                    [pscustomobject]@{ ServiceName = $guestService; Partitionid = $second; InstanceId = $number + 10; ReplicaStatus = 'Ready' }
                }
            }

            $request = [pscustomobject]@{ operation = 'observe'; endpoint = '127.0.0.1:19000' }
            $unhealthy = (Invoke-FabricLiftRequest $request).applications[0]
            $script:converged = $true
            $recovered = (Invoke-FabricLiftRequest $request).applications[0]
            [Console]::Out.Write((ConvertTo-Json @($unhealthy, $recovered) -Depth 6 -Compress))
            """;

        var result = harness.RunIsolatedScript(script);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        var before = doc.RootElement[0];
        var after = doc.RootElement[1];
        Assert.AreEqual(4, before.GetProperty("replicas").GetArrayLength());
        Assert.AreEqual(4, after.GetProperty("replicas").GetArrayLength());
        Assert.AreEqual("Ok", before.GetProperty("health").GetString());
        Assert.AreEqual("Ok", after.GetProperty("health").GetString());
        Assert.IsFalse(before.GetProperty("ready").GetBoolean());
        Assert.IsTrue(after.GetProperty("ready").GetBoolean());
    }

    [TestMethod]
    public void MockedFreshProvisioningFailsClosedBeforeMutatingWorkRootWhenNotAdministrator()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var (work, data, log) = harness.CreateIsolatedRoots("fresh-nonadmin");
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            function New-FabricLiftBundle {
                param($Request, $NodeTypes, $WorkRoot, $DataRoot, $LogRoot)
                $bundleDir = Join-Path $WorkRoot 'FabricLiftBundles\premature-write'
                New-Item -ItemType Directory -Force -Path $bundleDir | Out-Null
                [pscustomobject]@{ BundlePath = $bundleDir; Pin = [pscustomobject]@{ manifestSha256 = ('A' * 64) } }
            }
            function Assert-FabricLiftAdministrator { throw [System.UnauthorizedAccessException]::new('Fresh provisioning requires an elevated Administrator session.') }

            $failed = $false
            try {
                [void](Invoke-FabricLiftFresh ([pscustomobject]@{
                    operation = 'fresh'
                    endpoint = '127.0.0.1:19000'
                    workRoot = '{{work}}'
                    dataRoot = '{{data}}'
                    logRoot = '{{log}}'
                    nodeTypes = @(
                        [pscustomobject]@{ name = 'Primary'; count = 1 },
                        [pscustomobject]@{ name = 'Worker'; count = 1 }
                    )
                }))
            }
            catch [System.UnauthorizedAccessException] {
                $failed = $true
            }
            if (-not $failed) { throw 'Expected non-admin failure.' }
            """;

        var result = harness.RunIsolatedScript(script);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.IsFalse(
            Directory.Exists(Path.Combine(work, "FabricLiftBundles")),
            "Non-elevated fresh request wrote bundle files into WorkRoot before Administrator check and host mutex."
        );
    }

    [TestMethod]
    public void MockedFreshProvisioningFailsClosedOnNonEmptyHostConditions()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var (work, data, log) = harness.CreateIsolatedRoots("fresh-guardrails");
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            $script:mutations = 0
            $emptyExistingData = Join-Path $PWD 'existing-data'
            $emptyExistingLog = Join-Path $PWD 'existing-log'
            New-Item -ItemType Directory -Force -Path $emptyExistingData, $emptyExistingLog | Out-Null

            function New-FabricLiftBundle { $script:mutations++; throw 'Must not write bundle' }
            function Assert-FabricLiftAdministrator { }
            function Open-FabricLiftHostMutex { $null }
            function Close-FabricLiftHostMutex { param($Mutex) }
            function Import-FabricLiftServiceFabricModule { }
            function Get-FabricLiftDedicatedState { }
            function Set-FabricLiftDedicatedState { throw 'Must not write machine state' }
            function New-ServiceFabricNodeConfiguration { $script:mutations++; throw 'Must not mutate' }
            function Start-Service { $script:mutations++; throw 'Must not start service' }

            $mode = 'runningService'
            function Get-Service {
                param($Name, $ErrorAction)
                if ($mode -eq 'runningService') { return [pscustomobject]@{ Status = 'Running' } }
                return [pscustomobject]@{ Status = 'Stopped' }
            }
            function Get-Process {
                param($Name, $ErrorAction)
                if ($mode -eq 'runningProcess') { [pscustomobject]@{ ProcessName = 'FabricHost' } }
            }
            function Get-ItemProperty {
                param($LiteralPath, $ErrorAction)
                if ($mode -in @('emptyRegisteredRoots', 'nonEmptyData')) {
                    return [pscustomobject]@{ FabricVersion = '11.3.365.1'; FabricDataRoot = $emptyExistingData; FabricLogRoot = $emptyExistingLog }
                }
                [pscustomobject]@{ FabricVersion = '11.3.365.1' }
            }
            function Get-ServiceFabricNodeConfiguration {
                param($TimeoutSec)
                if ($mode -eq 'configuredNode') { '<ClusterManifest />' }
            }
            function Test-FabricLiftClientListener { param($Endpoint) $mode -eq 'reachablePort' }
            function Get-NetTCPConnection {
                param($ErrorAction)
                if ($mode -eq 'boundTcp') { [pscustomobject]@{ LocalAddress = '0.0.0.0'; LocalPort = 19000; State = 'Bound' } }
            }
            function Get-NetUDPEndpoint {
                param($ErrorAction)
                if ($mode -eq 'boundUdp') { [pscustomobject]@{ LocalAddress = '::'; LocalPort = 19000 } }
            }
            function Get-FabricLiftHostPortRanges {
                if ($mode -eq 'reservedPort') { [pscustomobject]@{ Start = 18999; End = 19000 } }
            }

            $req = [pscustomobject]@{
                operation = 'fresh'
                endpoint = '127.0.0.1:19000'
                workRoot = '{{work}}'
                dataRoot = '{{data}}'
                logRoot = '{{log}}'
                nodeTypes = @(
                    [pscustomobject]@{ name = 'Primary'; count = 1 },
                    [pscustomobject]@{ name = 'Worker'; count = 1 }
                )
            }

            $expected = @{
                runningService = 'Host is not empty because the Service Fabric host is not stopped.'
                runningProcess = 'Host is not empty because Service Fabric processes remain.'
                configuredNode = 'Configured host has no completed fresh ownership marker.'
                reachablePort = 'Host is not empty because the cluster client port is occupied.'
                boundTcp = 'Fresh allocation conflicts with host-bound port 19000.'
                boundUdp = 'Fresh allocation conflicts with host-bound port 19000.'
                reservedPort = 'Fresh allocation conflicts with reserved host port 19000.'
                emptyRegisteredRoots = 'Host has pre-existing native root registrations.'
                nonEmptyData = 'Host has pre-existing native root registrations.'
            }
            foreach ($scenario in $expected.Keys) {
                $mode = $scenario
                if ($scenario -eq 'nonEmptyData') {
                    Set-Content -LiteralPath (Join-Path $emptyExistingData 'foreign.txt') -Value 'occupied' -Encoding UTF8
                }
                $rejected = $false
                try {
                    [void](Invoke-FabricLiftFresh $req)
                }
                catch [System.InvalidOperationException] {
                    if ($_.Exception.Message -cne $expected[$scenario]) { throw }
                    $rejected = $true
                } finally {
                    if ($scenario -eq 'nonEmptyData') {
                        Remove-Item -LiteralPath (Join-Path $emptyExistingData 'foreign.txt')
                    }
                }
                if (-not $rejected) { throw "Scenario '$scenario' did not fail closed." }
            }

            [Console]::Out.Write("MUTATIONS=$($script:mutations)")
            """;

        var result = harness.RunIsolatedScript(script, mockDedicatedHost: true);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("MUTATIONS=0", result.Stdout);
        Assert.IsFalse(Directory.Exists(work));
    }

    [TestMethod]
    public void MockedFreshProvisioningReturnsSingleProtocolObjectRatherThanPipelineArray()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var result = RunMockedFreshProvisioning(harness);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        Assert.AreEqual(
            JsonValueKind.Object,
            doc.RootElement.ValueKind,
            $"Expected JSON object protocol payload, got: {result.Stdout}"
        );
    }

    [TestMethod]
    public void MockedFreshProvisioningSucceedsWhenRegistryHasNoPriorFabricDataRootProperty()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var result = RunMockedFreshProvisioning(harness);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        Assert.AreEqual("Ok", doc.RootElement.GetProperty("health").GetString());
    }

    private static FabricLiftScriptResult RunMockedFreshProvisioning(
        FabricLiftOfflineScriptHarness harness
    )
    {
        var (work, data, log) = harness.CreateIsolatedRoots("fresh");
        Directory.CreateDirectory(Path.GetDirectoryName(work)!);
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            Add-Type -AssemblyName System.ServiceProcess
            $script:serviceStatus = [System.ServiceProcess.ServiceControllerStatus]::Stopped
            $script:configured = $false
            $mockPin = Get-FabricLiftTextHash '<ClusterManifest />'

            function New-FabricLiftBundle {
                param($Request, $NodeTypes, $WorkRoot, $DataRoot, $LogRoot, $Generation, $ConfigJson)
                $bundleDir = Join-Path (Get-FabricLiftGenerationPath $WorkRoot $Generation) 'Bundle'
                New-Item -ItemType Directory -Force -Path $bundleDir | Out-Null
                $mPath = Join-Path $bundleDir 'ClusterManifest.xml'
                $cPath = Join-Path $bundleDir 'ClusterConfig.json'
                $mdPath = Join-Path $bundleDir 'ClusterConfigMetadata.json'
                Write-FabricLiftUtf8File $mPath '<ClusterManifest />'
                Write-FabricLiftUtf8File $cPath $ConfigJson
                Write-FabricLiftUtf8File $mdPath '{}'
                Write-FabricLiftUtf8File (Join-Path $bundleDir 'OperatorPin.json') '{}'
                [pscustomobject]@{
                    BundlePath = $bundleDir
                    Pin = [pscustomobject]@{
                        manifestSha256 = $mockPin
                        configSha256 = (Get-FabricLiftHash $cPath)
                        metadataSha256 = (Get-FabricLiftHash $mdPath)
                    }
                }
            }
            function Assert-FabricLiftAdministrator { }
            function Get-FabricLiftDedicatedSecurityDescriptor {
                [Security.AccessControl.RawSecurityDescriptor]::new('O:BAG:BAD:(A;;FA;;;SY)(A;;FA;;;BA)')
            }
            function Open-FabricLiftHostMutex { $null }
            function Close-FabricLiftHostMutex { param($Mutex) }
            function Import-FabricLiftServiceFabricModule { }
            function Get-FabricLiftDedicatedState { }
            function Set-FabricLiftDedicatedState { param($Record) }
            function Resolve-FabricLiftSdkInstall { [pscustomobject]@{ CodePath = $PWD.Path } }
            function New-FabricLiftConfigObject { param($Install, $NodeTypes, $DataRoot, $LogRoot) [pscustomobject]@{} }
            function Get-Service {
                param($Name, $ErrorAction)
                $svc = [pscustomobject]@{ Status = $script:serviceStatus }
                $svc | Add-Member -MemberType ScriptMethod -Name WaitForStatus -Value {
                    param([System.ServiceProcess.ServiceControllerStatus]$Status, [TimeSpan]$Timeout)
                    if ($Status -ne $this.Status) { throw 'Service did not reach expected status' }
                }
                return $svc
            }
            function Get-Process { param($Name, $ErrorAction) @() }
            function Get-ItemProperty {
                param($LiteralPath, $ErrorAction)
                if ($script:configured) {
                    return [pscustomobject]@{ FabricVersion = '11.3.365.1'; FabricDataRoot = $script:regDataRoot; FabricLogRoot = $script:regLogRoot }
                }
                [pscustomobject]@{ FabricVersion = '11.3.365.1' }
            }
            function Get-ServiceFabricNodeConfiguration {
                param($TimeoutSec, $ErrorAction)
                if ($script:configured) {
                    [IO.File]::ReadAllText((Join-Path $script:regDataRoot 'clusterManifest.xml'))
                }
            }
            function Test-FabricLiftClientListener { param($Endpoint) $false }
            function Get-NetTCPConnection { param($ErrorAction) }
            function Get-NetUDPEndpoint { param($ErrorAction) }
            function Get-FabricLiftHostPortRanges { }
            function New-ServiceFabricNodeConfiguration {
                param($ClusterManifestPath, $FabricDataRoot, $FabricLogRoot, [switch]$RunFabricHostServiceAsManual, $ErrorAction)
                if (-not $RunFabricHostServiceAsManual) { throw 'Native configure must not start FabricHostSvc' }
                $script:configured = $true
                $script:regDataRoot = $FabricDataRoot
                $script:regLogRoot = $FabricLogRoot
                New-Item -ItemType Directory -Force -Path $FabricDataRoot, $FabricLogRoot | Out-Null
                Copy-Item -LiteralPath $ClusterManifestPath -Destination (Join-Path $FabricDataRoot 'clusterManifest.xml') -Force
                'Node configuration succeeded'
            }
            function Assert-FabricLiftActiveManifest {
                param($Endpoint, $ExpectedManifestSha256, $NodeTypes, $DataRoot, $LogRoot, $WorkRoot,
                    [switch]$SkipConnect, [switch]$AllowMissingBootstrap, [switch]$SkipSdkValidation)
                Join-Path $DataRoot 'clusterManifest.xml'
            }
            function Start-Service {
                param($Name, $ErrorAction)
                if ($Name -cne 'FabricHostSvc') { throw 'Unexpected service' }
                foreach ($name in @('ClusterConfig.json', 'ClusterConfigMetadata.json')) {
                    if (-not (Test-Path -LiteralPath (Join-Path $script:regDataRoot $name) -PathType Leaf)) {
                        throw 'Host started before both UOS bootstrap files were copied'
                    }
                }
                $script:serviceStatus = [System.ServiceProcess.ServiceControllerStatus]::Running
            }
            function Wait-FabricLiftObservationReady {
                param($Endpoint, $ExpectedManifestSha256, $TimeoutSeconds, $ConsecutiveReady, [switch]$ClusterOnly)
                if ($ConsecutiveReady -ne 2 -or -not $ClusterOnly) { throw 'Expected sustained cluster readiness' }
                [pscustomobject]@{
                    health = 'Ok'
                    uosHealth = 'Ok'
                    nodes = @(
                        [pscustomobject]@{ name = '_Node_0'; nodeType = 'Primary'; status = 'Up'; health = 'Ok'; ipOrFqdn = '127.0.0.1' },
                        [pscustomobject]@{ name = '_Node_1'; nodeType = 'Worker'; status = 'Up'; health = 'Ok'; ipOrFqdn = '127.0.0.2' }
                    )
                    applications = @()
                    manifestSha256 = $mockPin
                    bundlePath = ''
                }
            }

            $rawResult = Invoke-FabricLiftRequest ([pscustomobject]@{
                operation = 'fresh'
                endpoint = '127.0.0.1:19000'
                workRoot = '{{work}}'
                dataRoot = '{{data}}'
                logRoot = '{{log}}'
                nodeTypes = @(
                    [pscustomobject]@{ name = 'Primary'; count = 1 },
                    [pscustomobject]@{ name = 'Worker'; count = 1 }
                )
            })
            [Console]::Out.Write((ConvertTo-Json -InputObject $rawResult -Depth 10 -Compress))
            """;

        return harness.RunIsolatedScript(script, mockDedicatedHost: true);
    }

    [TestMethod]
    public void MockedFreshProvisioningRejectsExistingIntentWithoutStartingConfiguringOrWriting()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var (work, data, log) = harness.CreateIsolatedRoots("fresh-interrupted");
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            $request = [pscustomobject]@{
                operation = 'fresh'
                endpoint = '127.0.0.1:19000'
                workRoot = '{{work}}'
                dataRoot = '{{data}}'
                logRoot = '{{log}}'
                nodeTypes = @([pscustomobject]@{ name = 'Worker-Role'; count = 1 })
            }
            $bundleDir = Get-FabricLiftBundlePath $request.nodeTypes $request.workRoot $request.dataRoot $request.logRoot
            $bundle = [pscustomobject]@{ Pin = [pscustomobject]@{
                manifestSha256 = ('A' * 64); configSha256 = ('B' * 64); metadataSha256 = ('C' * 64)
            } }
            $intent = New-FabricLiftFreshOwnership $bundle $request.nodeTypes $request.endpoint $request.dataRoot $request.logRoot
            Write-FabricLiftUtf8File (Join-Path $bundleDir 'FreshProvisionIntent.json') (ConvertTo-FabricLiftJson $intent)

            function Assert-FabricLiftAdministrator { }
            function Open-FabricLiftHostMutex { $null }
            function Close-FabricLiftHostMutex { param($Mutex) }
            function Import-FabricLiftServiceFabricModule { }
            function Get-FabricLiftDedicatedState { }
            function Set-FabricLiftDedicatedState { throw 'Must not write machine state' }
            $script:nativeConfigured = $false
            function Get-ServiceFabricNodeConfiguration {
                param($TimeoutSec, $ErrorAction)
                if ($script:nativeConfigured) {
                    [IO.File]::ReadAllText((Join-Path $request.dataRoot 'clusterManifest.xml'))
                }
            }
            function Get-Service { throw 'Must not query live services' }
            function Connect-ServiceFabricCluster { throw 'Must not connect' }
            function New-FabricLiftBundle { throw 'Must not generate or adopt a bundle' }
            function Start-Service { throw 'Must not start FabricHostSvc' }
            function New-ServiceFabricNodeConfiguration { throw 'Must not configure Service Fabric' }
            function Write-FabricLiftUtf8File { throw 'Must not write provisioning artifacts' }
            function Get-ItemProperty {
                param($LiteralPath, $ErrorAction)
                [pscustomobject]@{}
            }

            function Assert-NoRecovery([string]$Expected) {
                $root = Split-Path -Parent $request.workRoot
                $before = @(Get-ChildItem -LiteralPath $root -Force -Recurse | ForEach-Object FullName)
                $hash = Get-FabricLiftDirectoryHash $root
                $rejected = $false
                try { [void](Invoke-FabricLiftRequest $request) } catch [InvalidOperationException] {
                    if ($_.Exception.Message -cne $Expected) { throw }
                    $rejected = $true
                }
                if (-not $rejected -or $hash -cne (Get-FabricLiftDirectoryHash $root) -or
                    (Compare-Object $before @(Get-ChildItem -LiteralPath $root -Force -Recurse | ForEach-Object FullName))) {
                    throw 'Interrupted fresh request must reject without changing workspace'
                }
            }

            Assert-NoRecovery 'Interrupted fresh provisioning is not recoverable.'
            [void][IO.Directory]::CreateDirectory($request.dataRoot)
            [IO.File]::WriteAllText((Join-Path $request.dataRoot 'clusterManifest.xml'), '<ClusterManifest />')
            $script:nativeConfigured = $true
            Assert-NoRecovery 'Configured host has no completed fresh ownership marker.'
            [Console]::Out.Write('Rejected both intents')
            """;

        var result = harness.RunIsolatedScript(script, mockDedicatedHost: true);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("Rejected both intents", result.Stdout);
    }

    [TestMethod]
    public void ExistingClusterDeployRequestFromHostingContractSucceedsAgainstPinnedCluster()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var packageDir = harness.CreateDirectoryPackage(
            "existing-mode-pkg",
            DeclaredParameterManifestXml
        );
        var pin = new string('B', 64);
        var script = $$"""
            {{MockedDeploySetup}}
            $script:fixturePin = '{{pin}}'
            $env:LOCALAPPDATA = Join-Path $PWD 'mock-local-app-data'

            $existingModeDeployPayload = ConvertFrom-Json '{{JsonSerializer.Serialize(new
        {
            operation = "deploy",
            endpoint = "127.0.0.1:19000",
            manifestSha256 = pin,
            nodeTypes = new[] { new { name = "Primary", count = 1 }, new { name = "Worker", count = 1 } },
            applicationName = "fabric:/Guest",
            packagePath = packageDir,
            parameters = new Dictionary<string, string> { ["GuestPlacement"] = "NodeTypeName == Worker" }
        })}}'

            $res = Invoke-FabricLiftRequest $existingModeDeployPayload
            if (-not (Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'FabricLift\{{pin}}\FabricLiftDeployments') -PathType Container)) {
                throw 'Expected existing mode to use its isolated pin-scoped work root'
            }
            [Console]::Out.Write($res.health)
            """;

        var result = harness.RunIsolatedScript(script, mockDedicatedHost: true);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("Ok", result.Stdout);
    }

    [TestMethod]
    public void MockedDeployEnforcesIsolatedOwnershipPinContentVersionParameterAndSfpkgChecks()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var (work, data, log) = harness.CreateIsolatedRoots("deploy-isolated-checks");
        var validSfpkg = harness.CreateSfpkgArchive(
            "guest-valid.sfpkg",
            new Dictionary<string, string>
            {
                ["ApplicationManifest.xml"] = DeclaredParameterManifestXml,
            }
        );
        var traversalSfpkg = harness.CreateSfpkgArchive(
            "guest-zipslip.sfpkg",
            new Dictionary<string, string> { ["../evil.xml"] = DeclaredParameterManifestXml }
        );
        var pin = new string('C', 64);
        var script = $$"""
            {{MockedDeploySetup}}
            $script:fixturePin = '{{pin}}'

            function Assert-DeployFails([pscustomobject]$req, [string]$expected) {
                try { [void](Invoke-FabricLiftDeploy $req) } catch [InvalidOperationException] {
                    if ($_.Exception.Message -cne $expected) { throw }
                    return
                }
                throw "Expected deployment rejection: $expected"
            }

            $baseJson = '{{JsonSerializer.Serialize(new
        {
            operation = "deploy",
            endpoint = "127.0.0.1:19000",
            workRoot = work,
            dataRoot = data,
            logRoot = log,
            manifestSha256 = pin,
            nodeTypes = new[] { new { name = "Primary", count = 1 }, new { name = "Worker", count = 1 } },
            applicationName = "fabric:/Guest",
            packagePath = validSfpkg,
            parameters = new Dictionary<string, string> { ["GuestPlacement"] = "NodeTypeName == Worker" }
        })}}'

            $zipSlipReq = ConvertFrom-Json $baseJson
            $zipSlipReq.packagePath = '{{traversalSfpkg}}'
            Assert-DeployFails $zipSlipReq 'Application archive contains an unsafe entry.'

            $badParamReq = ConvertFrom-Json $baseJson
            $badParamReq.parameters = [pscustomobject]@{ Undeclared = 'x' }
            Assert-DeployFails $badParamReq 'An application parameter is not declared by the package.'

            $script:fixtureApps = @([pscustomobject]@{
                ApplicationName = 'fabric:/Guest'
                ApplicationTypeName = 'GuestType'
                ApplicationTypeVersion = '1.0.0'
                ApplicationParameters = @{ GuestPlacement = 'NodeTypeName == Worker' }
            })
            $unowned = 'An application or type registration already exists without ownership proof.'
            Assert-DeployFails (ConvertFrom-Json $baseJson) $unowned
            $script:fixtureApps = @()
            $script:fixtureTypes = @([pscustomobject]@{ ApplicationTypeName = 'GuestType'; ApplicationTypeVersion = '1.0.0' })
            Assert-DeployFails (ConvertFrom-Json $baseJson) $unowned
            $script:fixtureTypes = @()

            $script:fixturePin = ('D' * 64)
            Assert-DeployFails (ConvertFrom-Json $baseJson) 'Active cluster manifest pin mismatch.'
            $script:fixturePin = '{{pin}}'
            if ($mutatingCalls.Count -ne 0) { throw "Unexpected mutations before clean deploy: $($mutatingCalls -join ',')" }

            [void](Invoke-FabricLiftDeploy (ConvertFrom-Json $baseJson))
            [void](Invoke-FabricLiftDeploy (ConvertFrom-Json $baseJson))

            $script:fixtureTypes[0].ApplicationTypeVersion = '2.0.0'
            Assert-DeployFails (ConvertFrom-Json $baseJson) 'The owned application or registration is missing or mismatched.'
            $script:fixtureTypes[0].ApplicationTypeVersion = '1.0.0'

            $script:fixtureApps[0].ApplicationParameters = @{ GuestPlacement = 'NodeTypeName == Primary' }
            Assert-DeployFails (ConvertFrom-Json $baseJson) 'Existing application parameters differ from the deployment marker.'
            $script:fixtureApps[0].ApplicationParameters = @{}

            $markerPath = Get-FabricLiftDeploymentMarkerPath '{{work}}' 'fabric:/Guest'
            $marker = Read-FabricLiftJsonObject $markerPath 'Deployment marker'
            $marker.completed = $false
            Write-FabricLiftUtf8File $markerPath (ConvertTo-FabricLiftJson $marker)
            Assert-DeployFails (ConvertFrom-Json $baseJson) 'Interrupted or unverifiable deployment. No registration will be adopted.'
            $marker.completed = $true
            Write-FabricLiftUtf8File $markerPath (ConvertTo-FabricLiftJson $marker)

            $packagePinPath = Join-Path $script:fixtureStore $script:fixtureImage
            Set-Content -LiteralPath (Join-Path $packagePinPath 'extra.txt') -Value 'changed'
            Assert-DeployFails (ConvertFrom-Json $baseJson) 'Image store package content differs from the deployment marker.'

            [Console]::Out.Write((ConvertTo-Json @($mutatingCalls) -Compress))
            """;

        var result = harness.RunIsolatedScript(script, mockDedicatedHost: true);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        CollectionAssert.AreEqual(
            new[] { "CopyPackage", "RegisterType:Manual", "NewApp:fabric:/Guest" },
            doc.RootElement.EnumerateArray().Select(item => item.GetString()).ToArray()
        );
    }

    [TestMethod]
    public void MockedDeploySupportsParameterlessApplicationManifest()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var packageDir = harness.CreateDirectoryPackage(
            "parameterless-pkg",
            ParameterlessManifestXml
        );
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')

            $identity = Get-FabricLiftApplicationManifestIdentity '{{packageDir}}'
            [Console]::Out.Write("$($identity.TypeName):$($identity.TypeVersion):$($identity.Defaults.Count)")
            """;

        var result = harness.RunIsolatedScript(script);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("ParameterlessGuestType:1.0.0:0", result.Stdout);
    }

    [TestMethod]
    public void MockedDeployIdempotentRerunAcceptsManifestDefaultParametersWithoutExplicitOverrides()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var (work, data, log) = harness.CreateIsolatedRoots("deploy-default-params");
        var packageDir = harness.CreateDirectoryPackage(
            "default-param-pkg",
            DeclaredParameterManifestXml
        );
        var pin = new string('E', 64);
        var script = $$"""
            {{MockedDeploySetup}}
            $script:fixturePin = '{{pin}}'

            $req = ConvertFrom-Json '{{JsonSerializer.Serialize(new
        {
            operation = "deploy",
            endpoint = "127.0.0.1:19000",
            workRoot = work,
            dataRoot = data,
            logRoot = log,
            manifestSha256 = pin,
            nodeTypes = new[] { new { name = "Primary", count = 1 }, new { name = "Worker", count = 1 } },
            applicationName = "fabric:/Guest",
            packagePath = packageDir,
            parameters = new Dictionary<string, string>()
        })}}'

            $first = Invoke-FabricLiftDeploy $req
            $script:fixtureApps[0].ApplicationParameters = @()
            $rerun = Invoke-FabricLiftDeploy $req
            if ($mutatingCalls.Count -ne 3 -or $rerun.applications[0].deploymentId -cne $first.applications[0].deploymentId) {
                throw 'Rerun must retain ownership without registering or creating again'
            }
            [Console]::Out.Write($rerun.health)
            """;

        var result = harness.RunIsolatedScript(script, mockDedicatedHost: true);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("Ok", result.Stdout);
    }

    private const string MockedDeploySetup = """
        $ErrorActionPreference = 'Stop'
        Set-StrictMode -Version 2.0
        . (Join-Path $PWD 'FabricLift.Common.ps1')
        . (Join-Path $PWD 'FabricLift.Bundle.ps1')
        . (Join-Path $PWD 'FabricLift.Operations.ps1')

        $mutatingCalls = [System.Collections.Generic.List[string]]::new()
        $script:fixtureApps = @()
        $script:fixtureTypes = @()
        $script:fixtureStore = Join-Path $PWD 'mock-image-store'
        $script:fixtureCodePath = Join-Path $PWD 'mock-sf-code'
        [void](New-Item -ItemType Directory -Path $script:fixtureStore)

        # No dedicated generation exists on the simulated host.
        function Get-FabricLiftDedicatedState { }
        function Set-FabricLiftDedicatedState { throw 'Must not write machine state' }
        function Resolve-FabricLiftSdkInstall { [pscustomobject]@{ CodePath = $script:fixtureCodePath } }
        # Substitute only ImageBuilder's manifest projection; keep package, image store and ownership I/O real.
        function Get-FabricLiftProvisionedManifestHash {
            param([xml]$Manifest, [string]$TypeName, [string]$CodePath)
            if ($CodePath -cne $script:fixtureCodePath -or $TypeName -cne 'ApplicationManifestType') { throw 'Unexpected SDK manifest projection' }
            Get-FabricLiftXmlHash $Manifest
        }
        function Open-FabricLiftHostMutex { $null }
        function Close-FabricLiftHostMutex { param($Mutex) }
        function Connect-FabricLiftCluster { param($Endpoint, $Deadline) }
        function Test-ServiceFabricApplicationPackage { param([string]$ApplicationPackagePath, [hashtable]$ApplicationParameter) $true }
        function Assert-FabricLiftActiveManifest {
            param($Endpoint, $ExpectedManifestSha256, $NodeTypes, $DataRoot, $LogRoot, $WorkRoot, $Deadline,
                [switch]$SkipSdkValidation, [scriptblock]$ImageStoreAction)
            if ($ExpectedManifestSha256 -cne $script:fixturePin) {
                throw (New-FabricLiftSafeException 'Active cluster manifest pin mismatch.')
            }
            if ($ImageStoreAction) { & $ImageStoreAction $script:fixtureStore }
            Join-Path $script:fixtureStore 'clusterManifest.xml'
        }
        function Wait-FabricLiftObservationReady {
            param($Endpoint, $ApplicationName, $ExpectedManifestSha256, $Deadline, [switch]$RequireApplication, $WorkRoot, $OwnedDeployments)
            $applications = @(if ($RequireApplication) {
                [pscustomobject]@{ name = $ApplicationName; deploymentId = $OwnedDeployments[$ApplicationName] }
            })
            [pscustomobject]@{
                health = 'Ok'
                uosHealth = 'Ok'
                nodes = @(
                    [pscustomobject]@{ name = '_Node_0'; nodeType = 'Primary'; status = 'Up'; health = 'Ok'; ipOrFqdn = '127.0.0.1' },
                    [pscustomobject]@{ name = '_Node_1'; nodeType = 'Worker'; status = 'Up'; health = 'Ok'; ipOrFqdn = '127.0.0.2' }
                )
                applications = $applications
                manifestSha256 = $script:fixturePin
                bundlePath = ''
            }
        }
        function Get-ServiceFabricApplication { param([uri]$ApplicationName, [int]$TimeoutSec) $script:fixtureApps }
        function Get-ServiceFabricApplicationType {
            param([string]$ApplicationTypeName, [string]$ApplicationTypeVersion, [int]$TimeoutSec)
            $script:fixtureTypes
        }
        function Copy-ServiceFabricApplicationPackage {
            [CmdletBinding()]
            param([string]$ApplicationPackagePath, [string]$ImageStoreConnectionString,
                [string]$ApplicationPackagePathInImageStore, [int]$TimeoutSec)
            $mutatingCalls.Add('CopyPackage')
            $stageRoot = $ImageStoreConnectionString.Substring('file:'.Length)
            Copy-Item -LiteralPath $ApplicationPackagePath -Destination (Join-Path $stageRoot $ApplicationPackagePathInImageStore) -Recurse
            'Upload succeeded'
        }
        function Register-ServiceFabricApplicationType {
            [CmdletBinding()]
            param([string]$ApplicationPathInImageStore,
                [ValidateSet('Invalid', 'Default', 'Automatic', 'Manual')][string]$ApplicationPackageCleanupPolicy,
                [int]$TimeoutSec)
            $mutatingCalls.Add("RegisterType:$ApplicationPackageCleanupPolicy")
            if ($ApplicationPathInImageStore -cnotmatch '^FabricLift/[a-f0-9]{32}$' -or $TimeoutSec -le 0) { throw 'Invalid registration input' }
            $script:fixtureImage = $ApplicationPathInImageStore
            $identity = Get-FabricLiftApplicationManifestIdentity (Join-Path $script:fixtureStore $script:fixtureImage)
            $script:fixtureTypes = @([pscustomobject]@{ ApplicationTypeName = $identity.TypeName; ApplicationTypeVersion = $identity.TypeVersion })
            'Register application type succeeded'
        }
        function Get-ServiceFabricApplicationManifest {
            param([string]$ApplicationTypeName, [string]$ApplicationTypeVersion, [int]$TimeoutSec)
            Get-Content -LiteralPath (Join-Path $script:fixtureStore "$script:fixtureImage/ApplicationManifest.xml") -Raw
        }
        function New-ServiceFabricApplication {
            [CmdletBinding()]
            param([uri]$ApplicationName, [string]$ApplicationTypeName, [string]$ApplicationTypeVersion,
                [hashtable]$ApplicationParameter, [int]$TimeoutSec)
            $mutatingCalls.Add("NewApp:$ApplicationName")
            $script:fixtureApps = @([pscustomobject]@{
                ApplicationName = $ApplicationName
                ApplicationTypeName = $ApplicationTypeName
                ApplicationTypeVersion = $ApplicationTypeVersion
                ApplicationParameters = $ApplicationParameter
            })
            $id = "$ApplicationTypeName`_App1"
            $instancePath = Join-Path $script:fixtureStore "Store\$ApplicationTypeName\apps\$id\ApplicationInstance.1.xml"
            Write-FabricLiftUtf8File $instancePath "<ApplicationInstance Version='1' ApplicationId='$id' ApplicationTypeName='$ApplicationTypeName' ApplicationTypeVersion='$ApplicationTypeVersion' NameUri='$ApplicationName' />"
            $script:fixtureApps[0]
        }
        """;

    private const string DeclaredParameterManifestXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <ApplicationManifest ApplicationTypeName="GuestType" ApplicationTypeVersion="1.0.0"
                             xmlns="http://schemas.microsoft.com/2011/01/fabric"
                             xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
          <Parameters>
            <Parameter Name="GuestPlacement" DefaultValue="NodeTypeName == Worker" />
          </Parameters>
        </ApplicationManifest>
        """;

    private const string ParameterlessManifestXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <ApplicationManifest ApplicationTypeName="ParameterlessGuestType" ApplicationTypeVersion="1.0.0"
                             xmlns="http://schemas.microsoft.com/2011/01/fabric"
                             xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" />
        """;
}
