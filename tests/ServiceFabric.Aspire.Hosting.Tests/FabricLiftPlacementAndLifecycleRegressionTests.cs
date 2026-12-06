using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
public sealed class FabricLiftPlacementAndLifecycleRegressionTests
{
    [TestMethod]
    [TestCategory("Portable")]
    public void ObserveUnconstrainedEveryNodeStatelessServiceUsesNativePlacementPoliciesProperty()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string script = """
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            Add-Type -TypeDefinition @'
            using System;
            using System.Collections.Generic;

            namespace FabricLiftNativeStatelessShapes
            {
                public sealed class SingletonSchemeShape
                {
                    public SingletonSchemeShape()
                    {
                        Scheme = "Singleton";
                    }

                    public string Scheme { get; set; }
                }

                public sealed class StatelessServiceDescriptionShape
                {
                    public StatelessServiceDescriptionShape()
                    {
                        Kind = "Stateless";
                        PlacementConstraints = string.Empty;
                        PlacementPolicies = new List<object>();
                        PartitionSchemeDescription = new SingletonSchemeShape();
                    }

                    public string Kind { get; set; }
                    public int InstanceCount { get; set; }
                    public string PlacementConstraints { get; set; }
                    public IList<object> PlacementPolicies { get; private set; }
                    public SingletonSchemeShape PartitionSchemeDescription { get; set; }
                }

                public sealed class PartitionInfoShape
                {
                    public Guid Id { get; set; }
                }

                public sealed class StatelessPartitionShape
                {
                    public StatelessPartitionShape()
                    {
                        PartitionStatus = "Ready";
                        ServiceKind = "Stateless";
                    }

                    public PartitionInfoShape PartitionInformation { get; set; }
                    public string PartitionStatus { get; set; }
                    public string ServiceKind { get; set; }
                    public long InstanceCount { get; set; }
                }
            }
            '@

            $partitionId = [guid]'aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb'
            $script:PartitionInstanceCount = [int64] -1

            function Import-FabricLiftServiceFabricModule { }
            function Connect-ServiceFabricCluster { param($ConnectionEndpoint, $ConnectionInitializationTimeoutInSec, $TimeoutSec) }
            function Get-ItemProperty { param($LiteralPath) [pscustomobject]@{} }
            function Get-ServiceFabricClusterHealth { param($TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricServiceHealth { param($ServiceName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricNode {
                param($TimeoutSec)
                @(
                    [pscustomobject]@{ NodeName = 'Node-1'; NodeType = 'Worker-Role'; NodeStatus = 'Up'; IpAddressOrFQDN = '127.0.0.1' },
                    [pscustomobject]@{ NodeName = 'Node-2'; NodeType = 'Worker-Role'; NodeStatus = 'Up'; IpAddressOrFQDN = '127.0.0.2' }
                )
            }
            function Get-ServiceFabricNodeHealth { param($NodeName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricApplication {
                param($TimeoutSec)
                @([pscustomobject]@{ ApplicationName = [uri]'fabric:/EveryNodeApp'; ApplicationStatus = 'Ready' })
            }
            function Get-ServiceFabricApplicationHealth { param($ApplicationName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricService {
                param($ApplicationName, $TimeoutSec)
                @([pscustomobject]@{ ServiceName = [uri]'fabric:/EveryNodeApp/Gateway' })
            }
            function Get-ServiceFabricServiceDescription {
                param($ServiceName, $TimeoutSec)
                $desc = New-Object FabricLiftNativeStatelessShapes.StatelessServiceDescriptionShape
                $desc.InstanceCount = -1
                $desc.PlacementConstraints = ''
                return $desc
            }
            function Get-ServiceFabricPartition {
                param($ServiceName, $TimeoutSec)
                $info = New-Object FabricLiftNativeStatelessShapes.PartitionInfoShape
                $info.Id = $partitionId
                $part = New-Object FabricLiftNativeStatelessShapes.StatelessPartitionShape
                $part.PartitionInformation = $info
                $part.InstanceCount = $script:PartitionInstanceCount
                return @($part)
            }
            function Get-ServiceFabricDeployedReplica {
                param($NodeName, $ApplicationName, $TimeoutSec)
                $instanceId = if ($NodeName -eq 'Node-1') { [int64] 101 } else { [int64] 102 }
                return @(
                    [pscustomobject]@{
                        ServiceName = [uri]'fabric:/EveryNodeApp/Gateway'
                        ReplicaStatus = 'Ready'
                        Partitionid = $partitionId
                        InstanceId = $instanceId
                    }
                )
            }

            $minusOneObs = Invoke-FabricLiftRequest ([pscustomobject]@{
                operation = 'observe'
                endpoint = '127.0.0.1:19000'
            })
            $script:PartitionInstanceCount = [int64] 2
            $currentCountObs = Invoke-FabricLiftRequest ([pscustomobject]@{
                operation = 'observe'
                endpoint = '127.0.0.1:19000'
            })

            [Console]::Out.Write((ConvertTo-Json @{
                minusOnePartitionReady = [bool] $minusOneObs.applications[0].ready
                currentCountPartitionReady = [bool] $currentCountObs.applications[0].ready
            } -Compress))
            """;

        var result = harness.RunIsolatedScript(script);
        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        Assert.IsTrue(
            doc.RootElement.GetProperty("minusOnePartitionReady").GetBoolean(),
            "Unconstrained InstanceCount = -1 stateless service placed on all Up nodes failed readiness because Test-FabricLiftApplicationPlacement references non-existent ServicePlacementPolicies instead of PlacementPolicies."
        );
        Assert.IsTrue(
            doc.RootElement.GetProperty("currentCountPartitionReady").GetBoolean(),
            "Unconstrained InstanceCount = -1 stateless service placed on all Up nodes must report ready when StatelessServicePartition.InstanceCount reports current instance count."
        );
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void ObserveEveryNodeStatelessServiceFailsClosedWhenTargetIsUncertainOrPartiallyPlaced()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string script = """
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            Add-Type -TypeDefinition @'
            using System;
            using System.Collections.Generic;

            namespace FabricLiftEveryNodeFailClosedShapes
            {
                public sealed class SingletonSchemeShape
                {
                    public SingletonSchemeShape()
                    {
                        Scheme = "Singleton";
                    }

                    public string Scheme { get; set; }
                }

                public sealed class StatelessServiceDescriptionShape
                {
                    public StatelessServiceDescriptionShape()
                    {
                        Kind = "Stateless";
                        InstanceCount = -1;
                        PlacementConstraints = string.Empty;
                        PlacementPolicies = new List<object>();
                        PartitionSchemeDescription = new SingletonSchemeShape();
                    }

                    public string Kind { get; set; }
                    public int InstanceCount { get; set; }
                    public string PlacementConstraints { get; set; }
                    public IList<object> PlacementPolicies { get; private set; }
                    public SingletonSchemeShape PartitionSchemeDescription { get; set; }
                }

                public sealed class PartitionInfoShape
                {
                    public Guid Id { get; set; }
                }

                public sealed class StatelessPartitionShape
                {
                    public StatelessPartitionShape()
                    {
                        PartitionStatus = "Ready";
                        ServiceKind = "Stateless";
                    }

                    public PartitionInfoShape PartitionInformation { get; set; }
                    public string PartitionStatus { get; set; }
                    public string ServiceKind { get; set; }
                    public long InstanceCount { get; set; }
                }
            }
            '@

            $partitionId = [guid]'cccccccc-1111-2222-3333-dddddddddddd'
            $script:Scenario = 'unconstrained-partial'

            function Import-FabricLiftServiceFabricModule { }
            function Connect-ServiceFabricCluster { param($ConnectionEndpoint, $ConnectionInitializationTimeoutInSec, $TimeoutSec) }
            function Get-ItemProperty { param($LiteralPath) [pscustomobject]@{} }
            function Get-ServiceFabricClusterHealth { param($TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricServiceHealth { param($ServiceName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricNode {
                param($TimeoutSec)
                @(
                    [pscustomobject]@{ NodeName = 'Node-1'; NodeType = 'Worker-Role'; NodeStatus = 'Up'; IpAddressOrFQDN = '127.0.0.1' },
                    [pscustomobject]@{ NodeName = 'Node-2'; NodeType = 'Worker-Role'; NodeStatus = 'Up'; IpAddressOrFQDN = '127.0.0.2' }
                )
            }
            function Get-ServiceFabricNodeHealth { param($NodeName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricApplication {
                param($TimeoutSec)
                @([pscustomobject]@{ ApplicationName = [uri]'fabric:/EveryNodeApp'; ApplicationStatus = 'Ready' })
            }
            function Get-ServiceFabricApplicationHealth { param($ApplicationName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricService {
                param($ApplicationName, $TimeoutSec)
                @([pscustomobject]@{ ServiceName = [uri]'fabric:/EveryNodeApp/Gateway' })
            }
            function Get-ServiceFabricServiceDescription {
                param($ServiceName, $TimeoutSec)
                $desc = New-Object FabricLiftEveryNodeFailClosedShapes.StatelessServiceDescriptionShape
                if ($script:Scenario -eq 'policy-current' -or $script:Scenario -eq 'policy-minus-one') {
                    [void] $desc.PlacementPolicies.Add([pscustomobject]@{ DomainName = 'fd:/az1' })
                }
                if ($script:Scenario -eq 'constraint-current') {
                    $desc.PlacementConstraints = 'NodeTypeName == Worker-Role'
                }
                return $desc
            }
            function Get-ServiceFabricPartition {
                param($ServiceName, $TimeoutSec)
                $info = New-Object FabricLiftEveryNodeFailClosedShapes.PartitionInfoShape
                $info.Id = $partitionId
                $part = New-Object FabricLiftEveryNodeFailClosedShapes.StatelessPartitionShape
                $part.PartitionInformation = $info
                $part.InstanceCount = if ($script:Scenario -eq 'policy-minus-one') { [int64] -1 } else { [int64] 1 }
                return @($part)
            }
            function Get-ServiceFabricDeployedReplica {
                param($NodeName, $ApplicationName, $TimeoutSec)
                if ($NodeName -eq 'Node-1') {
                    return @(
                        [pscustomobject]@{
                            ServiceName = [uri]'fabric:/EveryNodeApp/Gateway'
                            ReplicaStatus = 'Ready'
                            Partitionid = $partitionId
                            InstanceId = [int64] 11
                        }
                    )
                }
                if ($script:Scenario -eq 'policy-minus-one' -and $NodeName -eq 'Node-2') {
                    return @(
                        [pscustomobject]@{
                            ServiceName = [uri]'fabric:/EveryNodeApp/Gateway'
                            ReplicaStatus = 'Ready'
                            Partitionid = $partitionId
                            InstanceId = [int64] 12
                        }
                    )
                }
                return @()
            }

            $results = @{}
            foreach ($name in @('unconstrained-partial', 'policy-current', 'policy-minus-one', 'constraint-current')) {
                $script:Scenario = $name
                $obs = Invoke-FabricLiftRequest ([pscustomobject]@{
                    operation = 'observe'
                    endpoint = '127.0.0.1:19000'
                })
                $results[$name] = [bool] $obs.applications[0].ready
            }

            [Console]::Out.Write((ConvertTo-Json $results -Compress))
            """;

        var result = harness.RunIsolatedScript(script);
        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        Assert.IsFalse(
            doc.RootElement.GetProperty("unconstrained-partial").GetBoolean(),
            "Unconstrained InstanceCount = -1 service placed on only 1 of 2 Up nodes failed open because StatelessServicePartition.InstanceCount reports current instance count 1."
        );
        Assert.IsFalse(
            doc.RootElement.GetProperty("policy-current").GetBoolean(),
            "Policy-bound InstanceCount = -1 service with uncertain placement target failed open when StatelessServicePartition.InstanceCount reported current instance count 1."
        );
        Assert.IsFalse(
            doc.RootElement.GetProperty("policy-minus-one").GetBoolean(),
            "Policy-bound InstanceCount = -1 service with non-empty PlacementPolicies must fail closed when placement target is uncertain."
        );
        Assert.IsFalse(
            doc.RootElement.GetProperty("constraint-current").GetBoolean(),
            "Constraint-bound InstanceCount = -1 service with uncertain placement target failed open when StatelessServicePartition.InstanceCount reported current instance count 1."
        );
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void ObserveNativeShapedStatefulPartitionsAcceptNoneAuxiliaryCountAndRequireAllPartitionsAtTarget()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string script = """
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            Add-Type -TypeDefinition @'
            using System;

            namespace FabricLiftNativeStatefulShapes
            {
                public sealed class UniformInt64SchemeShape
                {
                    public UniformInt64SchemeShape()
                    {
                        Scheme = "UniformInt64Range";
                        PartitionCount = 2;
                    }

                    public string Scheme { get; set; }
                    public int PartitionCount { get; set; }
                }

                public sealed class StatefulServiceDescriptionShape
                {
                    public StatefulServiceDescriptionShape()
                    {
                        Kind = "Stateful";
                        TargetReplicaSetSize = 2;
                        MinReplicaSetSize = 2;
                        AuxiliaryReplicaCount = null;
                        PartitionSchemeDescription = new UniformInt64SchemeShape();
                    }

                    public string Kind { get; set; }
                    public int TargetReplicaSetSize { get; set; }
                    public int MinReplicaSetSize { get; set; }
                    public Nullable<int> AuxiliaryReplicaCount { get; set; }
                    public UniformInt64SchemeShape PartitionSchemeDescription { get; set; }
                }

                public sealed class PartitionInfoShape
                {
                    public Guid Id { get; set; }
                }

                public sealed class StatefulPartitionShape
                {
                    public StatefulPartitionShape()
                    {
                        PartitionStatus = "Ready";
                        ServiceKind = "Stateful";
                        TargetReplicaSetSize = 2;
                        MinReplicaSetSize = 2;
                        AuxiliaryReplicaCount = 0;
                    }

                    public PartitionInfoShape PartitionInformation { get; set; }
                    public string PartitionStatus { get; set; }
                    public string ServiceKind { get; set; }
                    public long TargetReplicaSetSize { get; set; }
                    public long MinReplicaSetSize { get; set; }
                    public Nullable<long> AuxiliaryReplicaCount { get; set; }
                }
            }
            '@

            $firstId = [guid]'12121212-1111-2222-3333-121212121212'
            $secondId = [guid]'34343434-1111-2222-3333-343434343434'
            $script:SecondSecondaryStatus = 'InBuild'

            function New-FormattedStatefulPartition([guid] $Id) {
                $info = New-Object FabricLiftNativeStatefulShapes.PartitionInfoShape
                $info.Id = $Id
                $raw = New-Object FabricLiftNativeStatefulShapes.StatefulPartitionShape
                $raw.PartitionInformation = $info
                $psObj = [psobject]::AsPSObject($raw)
                $psObj | Add-Member -MemberType NoteProperty -Name AuxiliaryReplicaCount -Value 'None' -Force
                return $psObj
            }

            function Import-FabricLiftServiceFabricModule { }
            function Connect-ServiceFabricCluster { param($ConnectionEndpoint, $ConnectionInitializationTimeoutInSec, $TimeoutSec) }
            function Get-ItemProperty { param($LiteralPath) [pscustomobject]@{} }
            function Get-ServiceFabricClusterHealth { param($TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricServiceHealth { param($ServiceName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricNode {
                param($TimeoutSec)
                @(
                    [pscustomobject]@{ NodeName = 'Node-1'; NodeType = 'Worker-Role'; NodeStatus = 'Up'; IpAddressOrFQDN = '127.0.0.1' },
                    [pscustomobject]@{ NodeName = 'Node-2'; NodeType = 'Worker-Role'; NodeStatus = 'Up'; IpAddressOrFQDN = '127.0.0.2' }
                )
            }
            function Get-ServiceFabricNodeHealth { param($NodeName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricApplication {
                param($TimeoutSec)
                @([pscustomobject]@{ ApplicationName = [uri]'fabric:/StatefulGuest'; ApplicationStatus = 'Ready' })
            }
            function Get-ServiceFabricApplicationHealth { param($ApplicationName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
            function Get-ServiceFabricService {
                param($ApplicationName, $TimeoutSec)
                @([pscustomobject]@{ ServiceName = [uri]'fabric:/StatefulGuest/Store' })
            }
            function Get-ServiceFabricServiceDescription {
                param($ServiceName, $TimeoutSec)
                return (New-Object FabricLiftNativeStatefulShapes.StatefulServiceDescriptionShape)
            }
            function Get-ServiceFabricPartition {
                param($ServiceName, $TimeoutSec)
                return @(
                    (New-FormattedStatefulPartition $firstId),
                    (New-FormattedStatefulPartition $secondId)
                )
            }
            function Get-ServiceFabricDeployedReplica {
                param($NodeName, $ApplicationName, $TimeoutSec)
                if ($NodeName -eq 'Node-1') {
                    return @(
                        [pscustomobject]@{
                            ServiceName = [uri]'fabric:/StatefulGuest/Store'
                            ReplicaStatus = 'Ready'
                            ReplicaRole = 'Primary'
                            Partitionid = $firstId
                            ReplicaId = [int64] 1001
                        },
                        [pscustomobject]@{
                            ServiceName = [uri]'fabric:/StatefulGuest/Store'
                            ReplicaStatus = 'Ready'
                            ReplicaRole = 'Primary'
                            Partitionid = $secondId
                            ReplicaId = [int64] 2001
                        }
                    )
                }

                return @(
                    [pscustomobject]@{
                        ServiceName = [uri]'fabric:/StatefulGuest/Store'
                        ReplicaStatus = 'Ready'
                        ReplicaRole = 'ActiveSecondary'
                        Partitionid = $firstId
                        ReplicaId = [int64] 1002
                    },
                    [pscustomobject]@{
                        ServiceName = [uri]'fabric:/StatefulGuest/Store'
                        ReplicaStatus = $script:SecondSecondaryStatus
                        ReplicaRole = 'ActiveSecondary'
                        Partitionid = $secondId
                        ReplicaId = [int64] 2002
                    }
                )
            }

            $before = Invoke-FabricLiftRequest ([pscustomobject]@{
                operation = 'observe'
                endpoint = '127.0.0.1:19000'
            })
            $script:SecondSecondaryStatus = 'Ready'
            $after = Invoke-FabricLiftRequest ([pscustomobject]@{
                operation = 'observe'
                endpoint = '127.0.0.1:19000'
            })

            [Console]::Out.Write((ConvertTo-Json @{
                beforeReady = [bool] $before.applications[0].ready
                afterReady = [bool] $after.applications[0].ready
            } -Compress))
            """;

        var result = harness.RunIsolatedScript(script);
        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        Assert.IsFalse(doc.RootElement.GetProperty("beforeReady").GetBoolean());
        Assert.IsTrue(
            doc.RootElement.GetProperty("afterReady").GetBoolean(),
            "Native-shaped stateful partitions formatted by Get-ServiceFabricPartition with AuxiliaryReplicaCount = 'None' failed readiness even after all partitions converged."
        );
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void MockedFreshCompletedOwnershipSupportsIdempotentRerunPortsAndReparseGuards()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var (work, data, log) = harness.CreateIsolatedRoots("fresh-idempotent");
        Directory.CreateDirectory(Path.GetDirectoryName(work)!);
        var junctionTarget = Path.Combine(harness.RootDirectory, "reparse-target");
        var junctionData = harness.CreateDirectoryJunction("junction-data", junctionTarget);
        var junctionLog = harness.CreateDirectoryJunction("junction-log", junctionTarget);
        try
        {
            var script = $$"""
                $ErrorActionPreference = 'Stop'
                Set-StrictMode -Version 2.0
                . (Join-Path $PWD 'FabricLift.Common.ps1')
                . (Join-Path $PWD 'FabricLift.Bundle.ps1')
                . (Join-Path $PWD 'FabricLift.Operations.ps1')

                $fakeWin = Join-Path $PWD 'fake-windows'
                $fakeSys32 = Join-Path $fakeWin 'System32'
                [void] [IO.Directory]::CreateDirectory($fakeSys32)
                $fakeNetsh = Join-Path $fakeSys32 'netsh.exe'

                Add-Type -OutputAssembly $fakeNetsh -OutputType ConsoleApplication -TypeDefinition @'
                using System;

                public static class FakeNetshProgram
                {
                    public static int Main(string[] args)
                    {
                        var joined = string.Join(" ", args ?? Array.Empty<string>()).ToLowerInvariant();
                        var mode = Environment.GetEnvironmentVariable("FABRICLIFT_FAKE_NETSH_MODE") ?? "clean";
                        if (joined.Contains("show dynamicport"))
                        {
                            if (mode == "second-nodetype-ephemeral" && joined.Contains("ipv6") && joined.Contains("udp"))
                            {
                                Console.WriteLine("Start Port      : 31500");
                                Console.WriteLine("Number of Ports : 500");
                                return 0;
                            }

                            Console.WriteLine("Start Port      : 60000");
                            Console.WriteLine("Number of Ports : 4000");
                            return 0;
                        }

                        if (joined.Contains("show excludedportrange"))
                        {
                            Console.WriteLine("Start Port    End Port");
                            Console.WriteLine("----------    --------");
                            if (mode == "excluded-app-port" && joined.Contains("ipv4") && joined.Contains("tcp"))
                            {
                                Console.WriteLine("     30995       31005");
                            }
                            else
                            {
                                Console.WriteLine("     29900       29950");
                            }
                        }

                        return 0;
                    }
                }
                '@

                $script:MockUdpPorts = @()
                function Get-NetTCPConnection { param($ErrorAction) @() }
                function Get-NetUDPEndpoint {
                    param($ErrorAction)
                    $script:MockUdpPorts | ForEach-Object { [pscustomobject]@{ LocalAddress = '0.0.0.0'; LocalPort = $_ } }
                }

                $readRanges = ${function:Get-FabricLiftHostPortRanges}
                function Get-FabricLiftHostPortRanges {
                    # Redirect only the executable lookup; the hosted CLR still needs its real SystemRoot.
                    function Join-Path([string] $Path, [string] $ChildPath) {
                        if ($Path -cne $env:SystemRoot -or $ChildPath -cne 'System32\netsh.exe') {
                            return Microsoft.PowerShell.Management\Join-Path -Path $Path -ChildPath $ChildPath
                        }
                        return $fakeNetsh
                    }
                    & $readRanges
                }
                try {
                    $env:FABRICLIFT_FAKE_NETSH_MODE = 'clean'
                    Assert-FabricLiftFreshPorts @([pscustomobject]@{ name = 'NodeType0'; count = 1 })

                    $env:FABRICLIFT_FAKE_NETSH_MODE = 'excluded-app-port'
                    $excludedError = ''
                    try {
                        Assert-FabricLiftFreshPorts @([pscustomobject]@{ name = 'NodeType0'; count = 1 })
                    } catch {
                        $excludedError = $_.Exception.Message
                    }

                    $env:FABRICLIFT_FAKE_NETSH_MODE = 'second-nodetype-ephemeral'
                    Assert-FabricLiftFreshPorts @([pscustomobject]@{ name = 'NodeType0'; count = 1 })
                    $ephemeralError = ''
                    try {
                        Assert-FabricLiftFreshPorts @(
                            [pscustomobject]@{ name = 'NodeType0'; count = 1 },
                            [pscustomobject]@{ name = 'NodeType1'; count = 1 }
                        )
                    } catch {
                        $ephemeralError = $_.Exception.Message
                    }

                    $env:FABRICLIFT_FAKE_NETSH_MODE = 'clean'
                    $script:MockUdpPorts = @(19001)
                    $udpLeaseError = ''
                    try {
                        Assert-FabricLiftFreshPorts @([pscustomobject]@{ name = 'NodeType0'; count = 1 })
                    } catch {
                        $udpLeaseError = $_.Exception.Message
                    }
                    $script:MockUdpPorts = @()
                } finally {
                    Remove-Item Env:\FABRICLIFT_FAKE_NETSH_MODE -ErrorAction SilentlyContinue
                }

                Add-Type -AssemblyName System.ServiceProcess
                $script:serviceStatus = [System.ServiceProcess.ServiceControllerStatus]::Stopped
                $script:regDataRoot = ''
                $script:regLogRoot = ''
                $script:ConfigureCount = 0
                $script:StartCount = 0
                $script:UosHealth = 'Ok'
                $mockPin = Get-FabricLiftTextHash '<ClusterManifest />'
                $script:state = $null

                function Assert-FabricLiftAdministrator { }
                function Get-FabricLiftDedicatedSecurityDescriptor {
                    [Security.AccessControl.RawSecurityDescriptor]::new('O:BAG:BAD:(A;;FA;;;SY)(A;;FA;;;BA)')
                }
                function Open-FabricLiftHostMutex { $null }
                function Close-FabricLiftHostMutex { param($Mutex) }
                function Import-FabricLiftServiceFabricModule { }
                function Get-FabricLiftDedicatedState {
                    if ($script:state) { ConvertFrom-Json -InputObject $script:state }
                }
                function Set-FabricLiftDedicatedState {
                    param($Record)
                    $script:state = ConvertTo-FabricLiftJson $Record
                }
                function Resolve-FabricLiftSdkInstall { [pscustomobject]@{ CodePath = $PWD.Path } }
                function New-FabricLiftConfigObject {
                    param($Install, $NodeTypes, $DataRoot, $LogRoot)
                    [pscustomobject]@{ nodes = 1 }
                }
                function Get-FabricLiftHostPortRanges { }
                function Test-FabricLiftClientListener { param($Endpoint) $false }
                function Get-Process { param($Name, $ErrorAction) @() }
                function Get-ServiceFabricNodeConfiguration {
                    param($TimeoutSec, $ErrorAction)
                    if ($script:regDataRoot -cne '') {
                        [IO.File]::ReadAllText((Join-Path $script:regDataRoot 'clusterManifest.xml'))
                    }
                }
                function Get-Service {
                    param($Name, $ErrorAction)
                    $svc = [pscustomobject]@{ Status = $script:serviceStatus }
                    $svc | Add-Member -MemberType ScriptMethod -Name WaitForStatus -Value {
                        param([System.ServiceProcess.ServiceControllerStatus]$Status, [TimeSpan]$Timeout)
                    }
                    return $svc
                }
                function Get-ItemProperty {
                    param($LiteralPath, $ErrorAction)
                    if ($script:regDataRoot -cne '') {
                        return [pscustomobject]@{ FabricVersion = '11.3.365.1'; FabricDataRoot = $script:regDataRoot; FabricLogRoot = $script:regLogRoot }
                    }
                    [pscustomobject]@{ FabricVersion = '11.3.365.1' }
                }
                function New-FabricLiftBundle {
                    param($Request, $NodeTypes, $WorkRoot, $DataRoot, $LogRoot, $Generation, $ConfigJson)
                    $bundleDir = Join-Path (Get-FabricLiftGenerationPath $WorkRoot $Generation) 'Bundle'
                    $mPath = Join-Path $bundleDir 'ClusterManifest.xml'
                    $cPath = Join-Path $bundleDir 'ClusterConfig.json'
                    $mdPath = Join-Path $bundleDir 'ClusterConfigMetadata.json'
                    New-Item -ItemType Directory -Force -Path $bundleDir | Out-Null
                    Write-FabricLiftUtf8File $mPath '<ClusterManifest />'
                    Write-FabricLiftUtf8File $cPath $ConfigJson
                    Write-FabricLiftUtf8File $mdPath '{"meta":1}'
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
                function New-ServiceFabricNodeConfiguration {
                    param($ClusterManifestPath, $FabricDataRoot, $FabricLogRoot, [switch]$RunFabricHostServiceAsManual, $ErrorAction)
                    $script:ConfigureCount++
                    $script:regDataRoot = $FabricDataRoot
                    $script:regLogRoot = $FabricLogRoot
                    New-Item -ItemType Directory -Force -Path $FabricDataRoot, $FabricLogRoot | Out-Null
                    Copy-Item -LiteralPath $ClusterManifestPath -Destination (Join-Path $FabricDataRoot 'clusterManifest.xml') -Force
                    'Configured'
                }
                function Assert-FabricLiftActiveManifest {
                    param($Endpoint, $ExpectedManifestSha256, $NodeTypes, $DataRoot, $LogRoot, $WorkRoot,
                        [switch]$SkipConnect, [switch]$AllowMissingBootstrap, [switch]$SkipSdkValidation)
                    Join-Path $DataRoot 'clusterManifest.xml'
                }
                function Start-Service {
                    param($Name, $ErrorAction)
                    $script:StartCount++
                    $script:serviceStatus = [System.ServiceProcess.ServiceControllerStatus]::Running
                }
                function Build-FreshObservation {
                    [pscustomobject]@{
                        health = 'Ok'
                        uosHealth = $script:UosHealth
                        nodes = @(
                            [pscustomobject]@{ name = '_Node_0'; nodeType = 'NodeType0'; status = 'Up'; health = 'Ok'; ipOrFqdn = '127.0.0.1' }
                        )
                        applications = @()
                        manifestSha256 = $mockPin
                        bundlePath = ''
                    }
                }
                function Wait-FabricLiftObservationReady {
                    param($Endpoint, $ExpectedManifestSha256, $TimeoutSeconds)
                    Build-FreshObservation
                }
                function Get-FabricLiftObservation {
                    param($Endpoint, $ExpectedManifestSha256)
                    Build-FreshObservation
                }

                $reparseDataError = ''
                try {
                    [void] (Invoke-FabricLiftRequest ([pscustomobject]@{
                        operation = 'fresh'
                        endpoint = '127.0.0.1:19000'
                        workRoot = (Join-Path $PWD 'work-reparse-1')
                        dataRoot = '{{junctionData}}'
                        logRoot = (Join-Path $PWD 'log-reparse-1')
                        nodeTypes = @([pscustomobject]@{ name = 'NodeType0'; count = 1 })
                    }))
                } catch {
                    $reparseDataError = $_.Exception.Message
                }

                $reparseLogError = ''
                try {
                    [void] (Invoke-FabricLiftRequest ([pscustomobject]@{
                        operation = 'fresh'
                        endpoint = '127.0.0.1:19000'
                        workRoot = (Join-Path $PWD 'work-reparse-2')
                        dataRoot = (Join-Path $PWD 'data-reparse-2')
                        logRoot = '{{junctionLog}}'
                        nodeTypes = @([pscustomobject]@{ name = 'NodeType0'; count = 1 })
                    }))
                } catch {
                    $reparseLogError = $_.Exception.Message
                }

                $req = [pscustomobject]@{
                    operation = 'fresh'
                    endpoint = '127.0.0.1:19000'
                    workRoot = '{{work}}'
                    dataRoot = '{{data}}'
                    logRoot = '{{log}}'
                    nodeTypes = @([pscustomobject]@{ name = 'NodeType0'; count = 1 })
                }

                $firstRun = Invoke-FabricLiftRequest $req
                $secondRun = Invoke-FabricLiftRequest $req
                $countAfterIdempotent = $script:ConfigureCount
                $startAfterIdempotent = $script:StartCount

                $script:UosHealth = 'Warning'
                $unhealthyOwnedError = ''
                try {
                    [void] (Invoke-FabricLiftRequest $req)
                } catch {
                    $unhealthyOwnedError = $_.Exception.Message
                }
                $script:UosHealth = 'Ok'

                $configPath = Join-Path $script:regDataRoot 'ClusterConfig.json'
                $origConfig = [IO.File]::ReadAllText($configPath)
                [IO.File]::WriteAllText($configPath, '{"nodes":99}')
                $tamperedBootstrapError = ''
                try {
                    [void] (Invoke-FabricLiftRequest $req)
                } catch {
                    $tamperedBootstrapError = $_.Exception.Message
                }
                [IO.File]::WriteAllText($configPath, $origConfig)

                $ownershipPath = Join-Path $script:regDataRoot 'FabricLiftFreshOwnership.json'
                $ownedObj = Read-FabricLiftJsonObject $ownershipPath 'Fresh ownership'
                $ownedObj.configSha256 = ('F' * 64)
                Write-FabricLiftUtf8File $ownershipPath (ConvertTo-FabricLiftJson $ownedObj)
                $tamperedOwnershipError = ''
                try {
                    [void] (Invoke-FabricLiftRequest $req)
                } catch {
                    $tamperedOwnershipError = $_.Exception.Message
                }

                [Console]::Out.Write((ConvertTo-Json @{
                    excludedError = $excludedError
                    ephemeralError = $ephemeralError
                    udpLeaseError = $udpLeaseError
                    reparseDataError = $reparseDataError
                    reparseLogError = $reparseLogError
                    samePin = ($firstRun.manifestSha256 -ceq $secondRun.manifestSha256)
                    sameBundle = ($firstRun.bundlePath -ceq $secondRun.bundlePath)
                    configureCount = $countAfterIdempotent
                    startCount = $startAfterIdempotent
                    unhealthyOwnedError = $unhealthyOwnedError
                    tamperedBootstrapError = $tamperedBootstrapError
                    tamperedOwnershipError = $tamperedOwnershipError
                } -Compress))
                """;

            var result = harness.RunIsolatedScript(script, mockDedicatedHost: true);
            Assert.AreEqual(0, result.ExitCode, result.Stderr);
            using var doc = JsonDocument.Parse(result.Stdout);
            Assert.AreEqual(
                "Fresh allocation conflicts with reserved host port 30995.",
                doc.RootElement.GetProperty("excludedError").GetString()
            );
            Assert.AreEqual(
                "Fresh allocation conflicts with reserved host port 31500.",
                doc.RootElement.GetProperty("ephemeralError").GetString()
            );
            Assert.AreEqual(
                "Fresh allocation conflicts with host-bound port 19001.",
                doc.RootElement.GetProperty("udpLeaseError").GetString()
            );
            Assert.AreEqual(
                "dataRoot cannot contain reparse points.",
                doc.RootElement.GetProperty("reparseDataError").GetString()
            );
            Assert.AreEqual(
                "logRoot cannot contain reparse points.",
                doc.RootElement.GetProperty("reparseLogError").GetString()
            );
            Assert.IsTrue(doc.RootElement.GetProperty("samePin").GetBoolean());
            Assert.IsTrue(doc.RootElement.GetProperty("sameBundle").GetBoolean());
            Assert.AreEqual(1, doc.RootElement.GetProperty("configureCount").GetInt32());
            Assert.AreEqual(1, doc.RootElement.GetProperty("startCount").GetInt32());
            Assert.AreEqual(
                "Owned fresh cluster is not healthy; recovery is not supported.",
                doc.RootElement.GetProperty("unhealthyOwnedError").GetString()
            );
            Assert.AreEqual(
                "Active bootstrap does not match fresh ownership.",
                doc.RootElement.GetProperty("tamperedBootstrapError").GetString()
            );
            Assert.AreEqual(
                "Fresh ownership marker does not match the operator pin.",
                doc.RootElement.GetProperty("tamperedOwnershipError").GetString()
            );
        }
        finally
        {
            RemoveJunctionIfExists(junctionData);
            RemoveJunctionIfExists(junctionLog);
        }
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void MockedDeployTimedOutReadinessPreservesOwnershipAndRecoversViaPinnedObservedDeployment()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var (work, data, log) = harness.CreateIsolatedRoots("deploy-timeout-recover");
        const string manifestWithDefaultServices = """
            <?xml version="1.0" encoding="utf-8"?>
            <ApplicationManifest xmlns:xsd="http://www.w3.org/2001/XMLSchema"
                                 xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                                 ApplicationTypeName="GuestTimedOutType"
                                 ApplicationTypeVersion="1.0.0"
                                 xmlns="http://schemas.microsoft.com/2011/01/fabric">
              <DefaultServices>
                <Service Name="Guest-Service">
                  <StatelessService ServiceTypeName="SvcType" InstanceCount="2">
                    <UniformInt64Partition PartitionCount="2" LowKey="0" HighKey="1" />
                  </StatelessService>
                </Service>
              </DefaultServices>
            </ApplicationManifest>
            """;
        var basePkgDir = harness.CreateDirectoryPackage(
            "TimedOutGuestPkg",
            manifestWithDefaultServices
        );
        var sfpkgPath = harness.CreateSfpkgArchive(
            "TimedOutGuest.sfpkg",
            new Dictionary<string, string>
            {
                ["ApplicationManifest.xml"] = manifestWithDefaultServices,
            }
        );
        var reparsePkgDir = harness.CreateDirectoryPackage(
            "ReparseGuestPkg",
            manifestWithDefaultServices
        );
        var packageJunction = harness.CreateDirectoryJunction(
            Path.Combine("ReparseGuestPkg", "LinkedLeaf"),
            Path.Combine(harness.RootDirectory, "leaf-target")
        );
        try
        {
            var script = $$"""
                $ErrorActionPreference = 'Stop'
                Set-StrictMode -Version 2.0
                . (Join-Path $PWD 'FabricLift.Common.ps1')
                . (Join-Path $PWD 'FabricLift.Bundle.ps1')
                . (Join-Path $PWD 'FabricLift.Operations.ps1')

                $workSfpkg = Join-Path $PWD 'work-sfpkg'
                New-Item -ItemType Directory -Force -Path $workSfpkg | Out-Null
                $expandedSfpkg = Expand-FabricLiftApplicationPackage '{{sfpkgPath}}' $workSfpkg
                [IO.File]::AppendAllText((Join-Path $expandedSfpkg.Path 'ApplicationManifest.xml'), ' ')
                $sfpkgTamperError = ''
                try {
                    [void] (Expand-FabricLiftApplicationPackage '{{sfpkgPath}}' $workSfpkg)
                } catch {
                    $sfpkgTamperError = $_.Exception.Message
                }

                $script:fixtureApps = @()
                $script:fixtureTypes = @()
                $script:fixtureStore = Join-Path '{{data}}' 'ImageStoreShare'
                $script:fixtureCodePath = Join-Path $PWD 'mock-sf-code'
                [void] (New-Item -ItemType Directory -Force -Path $script:fixtureStore, '{{work}}', '{{data}}', '{{log}}')
                $localManifestPath = Join-Path '{{data}}' 'clusterManifest.xml'
                Write-FabricLiftUtf8File $localManifestPath '<ClusterManifest />'
                $script:fixturePin = Get-FabricLiftHash $localManifestPath

                $firstPartitionId = [guid]'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
                $secondPartitionId = [guid]'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'
                $script:SecondPartitionConverged = $false

                # No dedicated generation exists on the simulated host.
                function Get-FabricLiftDedicatedState { }
                function Set-FabricLiftDedicatedState { throw 'Must not write machine state' }
                function Resolve-FabricLiftSdkInstall { [pscustomobject]@{ CodePath = $script:fixtureCodePath } }
                function Get-FabricLiftProvisionedManifestHash {
                    param([xml]$Manifest, [string]$TypeName, [string]$CodePath)
                    Get-FabricLiftXmlHash $Manifest
                }
                function Open-FabricLiftHostMutex { $null }
                function Close-FabricLiftHostMutex { param($Mutex) }
                function Import-FabricLiftServiceFabricModule { }
                function Connect-FabricLiftCluster { param($Endpoint, $Deadline) }
                function Connect-ServiceFabricCluster { param($ConnectionEndpoint, $ConnectionInitializationTimeoutInSec, $TimeoutSec) }
                function Assert-FabricLiftEndpointManifest { param($Native, $Deadline) }
                function Get-FabricLiftPinnedImageStore { param($Native, $DataRoot) $script:fixtureStore }
                function Get-ItemProperty {
                    param($LiteralPath, $ErrorAction)
                    [pscustomobject]@{ FabricDataRoot = '{{data}}'; FabricLogRoot = '{{log}}' }
                }
                function Test-ServiceFabricApplicationPackage { param([string]$ApplicationPackagePath, [hashtable]$ApplicationParameter) $true }
                function Assert-FabricLiftActiveManifest {
                    param($Endpoint, $ExpectedManifestSha256, $NodeTypes, $DataRoot, $LogRoot, $WorkRoot, $Deadline,
                        [switch]$SkipSdkValidation, [switch]$SkipConnect, [scriptblock]$ImageStoreAction)
                    if ($ExpectedManifestSha256 -cne $script:fixturePin) {
                        throw (New-FabricLiftSafeException 'Active cluster manifest pin mismatch.')
                    }
                    if ($ImageStoreAction) { & $ImageStoreAction $script:fixtureStore }
                    $localManifestPath
                }
                function Copy-ServiceFabricApplicationPackage {
                    [CmdletBinding()]
                    param([string]$ApplicationPackagePath, [string]$ImageStoreConnectionString,
                        [string]$ApplicationPackagePathInImageStore, [int]$TimeoutSec)
                    $stageRoot = $ImageStoreConnectionString.Substring('file:'.Length)
                    Copy-Item -LiteralPath $ApplicationPackagePath -Destination (Join-Path $stageRoot $ApplicationPackagePathInImageStore) -Recurse
                    'Upload succeeded'
                }
                function Register-ServiceFabricApplicationType {
                    [CmdletBinding()]
                    param([string]$ApplicationPathInImageStore,
                        [ValidateSet('Invalid', 'Default', 'Automatic', 'Manual')][string]$ApplicationPackageCleanupPolicy,
                        [int]$TimeoutSec)
                    $script:fixtureImage = $ApplicationPathInImageStore
                    $identity = Get-FabricLiftApplicationManifestIdentity (Join-Path $script:fixtureStore $script:fixtureImage)
                    $script:fixtureTypes = @([pscustomobject]@{ ApplicationTypeName = $identity.TypeName; ApplicationTypeVersion = $identity.TypeVersion })
                    'Registered'
                }
                function Get-ServiceFabricApplicationManifest {
                    param([string]$ApplicationTypeName, [string]$ApplicationTypeVersion, [int]$TimeoutSec)
                    Get-Content -LiteralPath (Join-Path $script:fixtureStore "$script:fixtureImage/ApplicationManifest.xml") -Raw
                }
                function New-ServiceFabricApplication {
                    [CmdletBinding()]
                    param([uri]$ApplicationName, [string]$ApplicationTypeName, [string]$ApplicationTypeVersion,
                        [hashtable]$ApplicationParameter, [int]$TimeoutSec)
                    $script:fixtureApps = @([pscustomobject]@{
                        ApplicationName = $ApplicationName
                        ApplicationTypeName = $ApplicationTypeName
                        ApplicationTypeVersion = $ApplicationTypeVersion
                        ApplicationStatus = 'Ready'
                        ApplicationParameters = $ApplicationParameter
                    })
                    $id = "$ApplicationTypeName`_App1"
                    $instancePath = Join-Path $script:fixtureStore "Store\$ApplicationTypeName\apps\$id\ApplicationInstance.1.xml"
                    Write-FabricLiftUtf8File $instancePath "<ApplicationInstance Version='1' ApplicationId='$id' ApplicationTypeName='$ApplicationTypeName' ApplicationTypeVersion='$ApplicationTypeVersion' NameUri='$ApplicationName' />"
                    $script:fixtureApps[0]
                }
                function Get-ServiceFabricApplication {
                    param([uri]$ApplicationName, [int]$TimeoutSec)
                    $script:fixtureApps
                }
                function Get-ServiceFabricApplicationType {
                    param([string]$ApplicationTypeName, [string]$ApplicationTypeVersion, [int]$TimeoutSec)
                    $script:fixtureTypes
                }
                function Get-ServiceFabricClusterHealth { param($TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
                function Get-ServiceFabricServiceHealth { param($ServiceName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
                function Get-ServiceFabricNode {
                    param($TimeoutSec)
                    @(
                        [pscustomobject]@{ NodeName = '_Node_0'; NodeType = 'Worker-Role'; NodeStatus = 'Up'; IpAddressOrFQDN = '127.0.0.1' },
                        [pscustomobject]@{ NodeName = '_Node_1'; NodeType = 'Worker-Role'; NodeStatus = 'Up'; IpAddressOrFQDN = '127.0.0.2' }
                    )
                }
                function Get-ServiceFabricNodeHealth { param($NodeName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
                function Get-ServiceFabricApplicationHealth { param($ApplicationName, $TimeoutSec) [pscustomobject]@{ AggregatedHealthState = 'Ok' } }
                function Get-ServiceFabricService {
                    param($ApplicationName, $TimeoutSec)
                    if ($script:fixtureApps.Count -eq 0) { return @() }
                    @([pscustomobject]@{ ServiceName = [uri]'fabric:/Guest-App/Guest-Service' })
                }
                function Get-ServiceFabricServiceDescription {
                    param($ServiceName, $TimeoutSec)
                    [pscustomobject]@{
                        Kind = 'Stateless'
                        InstanceCount = 2
                        PartitionSchemeDescription = [pscustomobject]@{
                            Scheme = 'UniformInt64Range'
                            PartitionCount = 2
                        }
                    }
                }
                function Get-ServiceFabricPartition {
                    param($ServiceName, $TimeoutSec)
                    @(
                        [pscustomobject]@{
                            PartitionInformation = [pscustomobject]@{ Id = $firstPartitionId }
                            PartitionStatus = 'Ready'
                            ServiceKind = 'Stateless'
                            InstanceCount = 2
                        },
                        [pscustomobject]@{
                            PartitionInformation = [pscustomobject]@{ Id = $secondPartitionId }
                            PartitionStatus = 'Ready'
                            ServiceKind = 'Stateless'
                            InstanceCount = 2
                        }
                    )
                }
                function Get-ServiceFabricDeployedReplica {
                    param($NodeName, $ApplicationName, $TimeoutSec)
                    if ($script:fixtureApps.Count -eq 0) { return @() }
                    if ($NodeName -eq '_Node_0') {
                        return @(
                            [pscustomobject]@{ ServiceName = [uri]'fabric:/Guest-App/Guest-Service'; ReplicaStatus = 'Ready'; Partitionid = $firstPartitionId; InstanceId = [int64] 11 },
                            [pscustomobject]@{ ServiceName = [uri]'fabric:/Guest-App/Guest-Service'; ReplicaStatus = 'Ready'; Partitionid = $secondPartitionId; InstanceId = [int64] 21 }
                        )
                    }
                    if (-not $script:SecondPartitionConverged) {
                        return @(
                            [pscustomobject]@{ ServiceName = [uri]'fabric:/Guest-App/Guest-Service'; ReplicaStatus = 'Ready'; Partitionid = $firstPartitionId; InstanceId = [int64] 12 }
                        )
                    }
                    return @(
                        [pscustomobject]@{ ServiceName = [uri]'fabric:/Guest-App/Guest-Service'; ReplicaStatus = 'Ready'; Partitionid = $firstPartitionId; InstanceId = [int64] 12 },
                        [pscustomobject]@{ ServiceName = [uri]'fabric:/Guest-App/Guest-Service'; ReplicaStatus = 'Ready'; Partitionid = $secondPartitionId; InstanceId = [int64] 22 }
                    )
                }
                function Wait-FabricLiftObservationReady {
                    param($Endpoint, $ApplicationName, $ExpectedManifestSha256, $Deadline, [switch]$RequireApplication, $WorkRoot, $OwnedDeployments)
                    if ($RequireApplication) {
                        return $null
                    }
                    [pscustomobject]@{
                        health = 'Ok'
                        uosHealth = 'Ok'
                        nodes = @(
                            [pscustomobject]@{ name = '_Node_0'; nodeType = 'Worker-Role'; status = 'Up'; health = 'Ok'; ipOrFqdn = '127.0.0.1' },
                            [pscustomobject]@{ name = '_Node_1'; nodeType = 'Worker-Role'; status = 'Up'; health = 'Ok'; ipOrFqdn = '127.0.0.2' }
                        )
                        applications = @()
                        manifestSha256 = $script:fixturePin
                        bundlePath = ''
                    }
                }

                $reparsePkgError = ''
                try {
                    [void] (Invoke-FabricLiftRequest ([pscustomobject]@{
                        operation = 'deploy'
                        endpoint = '127.0.0.1:19000'
                        workRoot = '{{work}}'
                        dataRoot = '{{data}}'
                        logRoot = '{{log}}'
                        manifestSha256 = $script:fixturePin
                        nodeTypes = @([pscustomobject]@{ name = 'Worker-Role'; count = 2 })
                        applicationName = 'fabric:/Guest-App'
                        packagePath = '{{reparsePkgDir}}'
                    }))
                } catch {
                    $reparsePkgError = $_.Exception.Message
                }

                $deployResult = Invoke-FabricLiftRequest ([pscustomobject]@{
                    operation = 'deploy'
                    endpoint = '127.0.0.1:19000'
                    workRoot = '{{work}}'
                    dataRoot = '{{data}}'
                    logRoot = '{{log}}'
                    manifestSha256 = $script:fixturePin
                    nodeTypes = @([pscustomobject]@{ name = 'Worker-Role'; count = 2 })
                    applicationName = 'fabric:/Guest-App'
                    packagePath = '{{basePkgDir}}'
                })
                $deployedApp = $deployResult.applications[0]

                $observeUnderPlaced = Invoke-FabricLiftRequest ([pscustomobject]@{
                    operation = 'observe'
                    endpoint = '127.0.0.1:19000'
                    workRoot = '{{work}}'
                    dataRoot = '{{data}}'
                    logRoot = '{{log}}'
                    manifestSha256 = $script:fixturePin
                    ownedDeployments = [pscustomobject]@{ 'fabric:/Guest-App' = $deployedApp.deploymentId }
                })

                $observeWrongId = Invoke-FabricLiftRequest ([pscustomobject]@{
                    operation = 'observe'
                    endpoint = '127.0.0.1:19000'
                    workRoot = '{{work}}'
                    dataRoot = '{{data}}'
                    logRoot = '{{log}}'
                    manifestSha256 = $script:fixturePin
                    ownedDeployments = [pscustomobject]@{ 'fabric:/Guest-App' = ('0' * 32) }
                })

                $script:SecondPartitionConverged = $true
                $observeRecovered = Invoke-FabricLiftRequest ([pscustomobject]@{
                    operation = 'observe'
                    endpoint = '127.0.0.1:19000'
                    workRoot = '{{work}}'
                    dataRoot = '{{data}}'
                    logRoot = '{{log}}'
                    manifestSha256 = $script:fixturePin
                    ownedDeployments = [pscustomobject]@{ 'fabric:/Guest-App' = $deployedApp.deploymentId }
                })

                [Console]::Out.Write((ConvertTo-Json @{
                    sfpkgTamperError = $sfpkgTamperError
                    reparsePkgError = $reparsePkgError
                    deployInitialReady = [bool] $deployedApp.ready
                    deploymentId = [string] $deployedApp.deploymentId
                    underPlacedReady = [bool] $observeUnderPlaced.applications[0].ready
                    underPlacedDeploymentId = [string] $observeUnderPlaced.applications[0].deploymentId
                    wrongIdReady = [bool] $observeWrongId.applications[0].ready
                    wrongIdDeploymentId = [string] $observeWrongId.applications[0].deploymentId
                    recoveredReady = [bool] $observeRecovered.applications[0].ready
                    recoveredDeploymentId = [string] $observeRecovered.applications[0].deploymentId
                } -Compress))
                """;

            var result = harness.RunIsolatedScript(script, mockDedicatedHost: true);
            Assert.AreEqual(0, result.ExitCode, result.Stderr);
            using var doc = JsonDocument.Parse(result.Stdout);
            Assert.AreEqual(
                "Existing application extraction differs from its source pin.",
                doc.RootElement.GetProperty("sfpkgTamperError").GetString()
            );
            Assert.AreEqual(
                "Application package contains a reparse point.",
                doc.RootElement.GetProperty("reparsePkgError").GetString()
            );
            Assert.IsFalse(doc.RootElement.GetProperty("deployInitialReady").GetBoolean());
            var deploymentId = doc.RootElement.GetProperty("deploymentId").GetString();
            Assert.IsNotNull(deploymentId);
            Assert.AreEqual(32, deploymentId.Length);

            Assert.IsFalse(doc.RootElement.GetProperty("underPlacedReady").GetBoolean());
            Assert.AreEqual(
                deploymentId,
                doc.RootElement.GetProperty("underPlacedDeploymentId").GetString()
            );

            Assert.IsFalse(doc.RootElement.GetProperty("wrongIdReady").GetBoolean());
            Assert.AreEqual("", doc.RootElement.GetProperty("wrongIdDeploymentId").GetString());

            Assert.IsTrue(doc.RootElement.GetProperty("recoveredReady").GetBoolean());
            Assert.AreEqual(
                deploymentId,
                doc.RootElement.GetProperty("recoveredDeploymentId").GetString()
            );
        }
        finally
        {
            RemoveJunctionIfExists(packageJunction);
        }
    }

    private static void RemoveJunctionIfExists(string junctionPath)
    {
        if (Directory.Exists(junctionPath))
        {
            Directory.Delete(junctionPath, recursive: false);
        }
    }
}
