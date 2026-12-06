using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
public sealed class FabricLiftDashboardRecoveryTests
{
    [TestMethod]
    [TestCategory("Portable")]
    public async Task DashboardNotificationsRecoverClusterNodesAndApplicationFromRuntimeUnhealthyToRunning()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var packageDir = harness.CreateDirectoryPackage("Guest-AppPkg", MinimalManifestXml);
        var stageFile = Path.Combine(harness.RootDirectory, "cluster-stage.txt");
        WriteStageAtomically(stageFile, "stage1");

        var modulesRoot = Path.Combine(harness.RootDirectory, "Modules");
        var fakeSfModuleDir = Path.Combine(modulesRoot, "ServiceFabric");
        Directory.CreateDirectory(fakeSfModuleDir);
        await File.WriteAllTextAsync(
                Path.Combine(fakeSfModuleDir, "ServiceFabric.psm1"),
                BuildFakeServiceFabricModule(stageFile),
                new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            )
            .ConfigureAwait(false);

        var localAppData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData
        );
        var beforeScratchDirs = Directory.Exists(localAppData)
            ? Directory
                .GetDirectories(localAppData, "FabricLift-*")
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var originalPsModulePath = Environment.GetEnvironmentVariable("PSModulePath");

        ServiceProvider? provider = null;
        IHostedService? worker = null;

        try
        {
            var effectiveModulePath = string.IsNullOrWhiteSpace(originalPsModulePath)
                ? modulesRoot
                : $"{modulesRoot}{Path.PathSeparator}{originalPsModulePath}";
            Environment.SetEnvironmentVariable("PSModulePath", effectiveModulePath);

            var builder = DistributedApplication.CreateBuilder(
                new DistributedApplicationOptions { DisableDashboard = true }
            );
            var cluster = builder.AddServiceFabricCluster(
                "fabric-dash",
                new ServiceFabricNodeType("Worker-Role", 2)
            );
            cluster.AddServiceFabricApplication("guest-app", "fabric:/Guest-App", packageDir);

            provider = builder.Services.BuildServiceProvider();
            var notifications = provider.GetRequiredService<ResourceNotificationService>();
            var model =
                provider.GetService<DistributedApplicationModel>()
                ?? new DistributedApplicationModel(builder.Resources);
            var workerDescriptor = builder.Services.Single(descriptor =>
                descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationFactory?.Method.DeclaringType?.Assembly
                    == typeof(ServiceFabricClusterResource).Assembly
            );
            worker = (IHostedService)workerDescriptor.ImplementationFactory!(provider);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var latestByResource = new Dictionary<string, CustomResourceSnapshot>(
                StringComparer.Ordinal
            );

            await builder
                .Eventing.PublishAsync(new AfterResourcesCreatedEvent(provider, model), cts.Token)
                .ConfigureAwait(false);
            await worker.StartAsync(cts.Token).ConfigureAwait(false);

            var stage = 1;
            await foreach (
                var resourceEvent in notifications.WatchAsync(cts.Token).ConfigureAwait(false)
            )
            {
                latestByResource[resourceEvent.Resource.Name] = resourceEvent.Snapshot;

                if (stage == 1 && IsStageOneObserved(latestByResource))
                {
                    AssertSnapshotState(
                        latestByResource["fabric-dash"],
                        KnownResourceStates.RuntimeUnhealthy,
                        KnownResourceStateStyles.Warn
                    );
                    AssertSnapshotState(
                        latestByResource["fabric-dash-node-1 | Worker-Role"],
                        KnownResourceStates.Running,
                        KnownResourceStateStyles.Success
                    );
                    AssertSnapshotState(
                        latestByResource["fabric-dash-node-2 | Worker-Role"],
                        KnownResourceStates.RuntimeUnhealthy,
                        KnownResourceStateStyles.Warn
                    );
                    AssertSnapshotState(
                        latestByResource["guest-app"],
                        KnownResourceStates.RuntimeUnhealthy,
                        KnownResourceStateStyles.Warn
                    );
                    Assert.AreEqual("Ok", ReadProperty(latestByResource["guest-app"], "Health"));
                    Assert.AreEqual(
                        "2",
                        ReadProperty(latestByResource["guest-app"], "Ready replicas")
                    );

                    WriteStageAtomically(stageFile, "stage2");
                    stage = 2;
                    continue;
                }

                if (stage == 2 && IsStageTwoObserved(latestByResource))
                {
                    AssertSnapshotState(
                        latestByResource["fabric-dash"],
                        KnownResourceStates.Running,
                        KnownResourceStateStyles.Success
                    );
                    AssertSnapshotState(
                        latestByResource["fabric-dash-node-1 | Worker-Role"],
                        KnownResourceStates.Running,
                        KnownResourceStateStyles.Success
                    );
                    AssertSnapshotState(
                        latestByResource["fabric-dash-node-2 | Worker-Role"],
                        KnownResourceStates.Running,
                        KnownResourceStateStyles.Success
                    );
                    AssertSnapshotState(
                        latestByResource["guest-app"],
                        KnownResourceStates.RuntimeUnhealthy,
                        KnownResourceStateStyles.Warn
                    );
                    Assert.AreEqual("Ok", ReadProperty(latestByResource["guest-app"], "Health"));
                    Assert.AreEqual(
                        "3",
                        ReadProperty(latestByResource["guest-app"], "Ready replicas")
                    );

                    WriteStageAtomically(stageFile, "stage3");
                    stage = 3;
                    continue;
                }

                if (stage == 3 && IsStageThreeObserved(latestByResource))
                {
                    break;
                }
            }

            Assert.AreEqual(3, stage, "Worker did not advance through all three recovery stages.");

            var clusterResource = model
                .Resources.OfType<ServiceFabricClusterResource>()
                .Single(resource => resource.Name == "fabric-dash");
            var nodeOneResource = model
                .Resources.OfType<ServiceFabricNodeResource>()
                .Single(resource => resource.Name == "fabric-dash-node-1 | Worker-Role");
            var nodeTwoResource = model
                .Resources.OfType<ServiceFabricNodeResource>()
                .Single(resource => resource.Name == "fabric-dash-node-2 | Worker-Role");
            var appResource = model
                .Resources.OfType<ServiceFabricApplicationResource>()
                .Single(resource => resource.Name == "guest-app");

            Assert.IsTrue(
                notifications.TryGetCurrentState(clusterResource.Name, out var clusterEvt)
            );
            AssertSnapshotState(
                clusterEvt!.Snapshot,
                KnownResourceStates.Running,
                KnownResourceStateStyles.Success
            );
            Assert.AreEqual("Ok", ReadProperty(clusterEvt.Snapshot, "Cluster health"));
            Assert.AreEqual("Ok", ReadProperty(clusterEvt.Snapshot, "UOS health"));

            Assert.IsTrue(
                notifications.TryGetCurrentState(nodeOneResource.Name, out var nodeOneEvt)
            );
            AssertSnapshotState(
                nodeOneEvt!.Snapshot,
                KnownResourceStates.Running,
                KnownResourceStateStyles.Success
            );
            Assert.AreEqual("Node-1", ReadProperty(nodeOneEvt.Snapshot, "Observed node"));
            var nodeOneInitial = nodeOneResource
                .Annotations.OfType<ResourceSnapshotAnnotation>()
                .Single()
                .InitialSnapshot;
            Assert.IsNotNull(nodeOneInitial.IconName);
            Assert.AreEqual(nodeOneInitial.IconName, nodeOneEvt.Snapshot.IconName);
            Assert.AreEqual(nodeOneInitial.IconVariant, nodeOneEvt.Snapshot.IconVariant);

            Assert.IsTrue(
                notifications.TryGetCurrentState(nodeTwoResource.Name, out var nodeTwoEvt)
            );
            AssertSnapshotState(
                nodeTwoEvt!.Snapshot,
                KnownResourceStates.Running,
                KnownResourceStateStyles.Success
            );
            Assert.AreEqual("Node-2", ReadProperty(nodeTwoEvt.Snapshot, "Observed node"));
            Assert.AreEqual("Ok", ReadProperty(nodeTwoEvt.Snapshot, "Health"));
            Assert.AreEqual(nodeOneEvt.Snapshot.IconName, nodeTwoEvt.Snapshot.IconName);
            Assert.AreEqual(nodeOneEvt.Snapshot.IconVariant, nodeTwoEvt.Snapshot.IconVariant);

            Assert.IsTrue(notifications.TryGetCurrentState(appResource.Name, out var appEvt));
            AssertSnapshotState(
                appEvt!.Snapshot,
                KnownResourceStates.Running,
                KnownResourceStateStyles.Success
            );
            Assert.AreEqual("4", ReadProperty(appEvt.Snapshot, "Placed replicas"));
            Assert.AreEqual("4", ReadProperty(appEvt.Snapshot, "Ready replicas"));
            var placement = ReadProperty(appEvt.Snapshot, "Placement");
            StringAssert.Contains(placement, "fabric:/Guest-App/Guest-Service @ Node-1");
            StringAssert.Contains(placement, "fabric:/Guest-App/Guest-Service @ Node-2");
        }
        finally
        {
            if (worker is not null)
            {
                await worker.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (provider is not null)
            {
                await provider.DisposeAsync().ConfigureAwait(false);
            }

            Environment.SetEnvironmentVariable("PSModulePath", originalPsModulePath);
        }

        Assert.AreEqual(originalPsModulePath, Environment.GetEnvironmentVariable("PSModulePath"));

        if (Directory.Exists(localAppData))
        {
            var leakedScratchDirs = Directory
                .GetDirectories(localAppData, "FabricLift-*")
                .Where(dir => !beforeScratchDirs.Contains(dir))
                .ToArray();
            CollectionAssert.AreEqual(
                Array.Empty<string>(),
                leakedScratchDirs,
                $"Leaked FabricLift scratch directories: {string.Join(", ", leakedScratchDirs)}"
            );
        }
    }

    private static bool IsStageOneObserved(
        IReadOnlyDictionary<string, CustomResourceSnapshot> snapshots
    )
    {
        return snapshots.TryGetValue("fabric-dash", out var cluster)
            && cluster.State?.Text == KnownResourceStates.RuntimeUnhealthy
            && ReadProperty(cluster, "Cluster health") == "Warning"
            && snapshots.TryGetValue("fabric-dash-node-1 | Worker-Role", out var node1)
            && node1.State?.Text == KnownResourceStates.Running
            && ReadProperty(node1, "Observed node") == "Node-1"
            && snapshots.TryGetValue("fabric-dash-node-2 | Worker-Role", out var node2)
            && node2.State?.Text == KnownResourceStates.RuntimeUnhealthy
            && ReadProperty(node2, "Observed node") == "Node-2"
            && snapshots.TryGetValue("guest-app", out var app)
            && app.State?.Text == KnownResourceStates.RuntimeUnhealthy
            && ReadProperty(app, "Ready replicas") == "2";
    }

    private static bool IsStageTwoObserved(
        IReadOnlyDictionary<string, CustomResourceSnapshot> snapshots
    )
    {
        return snapshots.TryGetValue("fabric-dash", out var cluster)
            && cluster.State?.Text == KnownResourceStates.Running
            && ReadProperty(cluster, "Cluster health") == "Ok"
            && snapshots.TryGetValue("fabric-dash-node-1 | Worker-Role", out var node1)
            && node1.State?.Text == KnownResourceStates.Running
            && snapshots.TryGetValue("fabric-dash-node-2 | Worker-Role", out var node2)
            && node2.State?.Text == KnownResourceStates.Running
            && ReadProperty(node2, "Health") == "Ok"
            && snapshots.TryGetValue("guest-app", out var app)
            && app.State?.Text == KnownResourceStates.RuntimeUnhealthy
            && ReadProperty(app, "Ready replicas") == "3";
    }

    private static bool IsStageThreeObserved(
        IReadOnlyDictionary<string, CustomResourceSnapshot> snapshots
    )
    {
        return snapshots.TryGetValue("fabric-dash", out var cluster)
            && cluster.State?.Text == KnownResourceStates.Running
            && snapshots.TryGetValue("fabric-dash-node-1 | Worker-Role", out var node1)
            && node1.State?.Text == KnownResourceStates.Running
            && snapshots.TryGetValue("fabric-dash-node-2 | Worker-Role", out var node2)
            && node2.State?.Text == KnownResourceStates.Running
            && snapshots.TryGetValue("guest-app", out var app)
            && app.State?.Text == KnownResourceStates.Running
            && ReadProperty(app, "Ready replicas") == "4"
            && ReadProperty(app, "Placed replicas") == "4";
    }

    private static void AssertSnapshotState(
        CustomResourceSnapshot snapshot,
        string expectedText,
        string expectedStyle
    )
    {
        Assert.IsNotNull(snapshot.State);
        Assert.AreEqual(expectedText, snapshot.State.Text);
        Assert.AreEqual(expectedStyle, snapshot.State.Style);
    }

    private static string? ReadProperty(CustomResourceSnapshot snapshot, string name)
    {
        return snapshot
            .Properties.FirstOrDefault(property =>
                string.Equals(property.Name, name, StringComparison.Ordinal)
            )
            ?.Value?.ToString();
    }

    private static void WriteStageAtomically(string stageFile, string stageValue)
    {
        var tempFile = $"{stageFile}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(
            tempFile,
            stageValue,
            new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
        );
        if (File.Exists(stageFile))
        {
            File.Replace(tempFile, stageFile, destinationBackupFileName: null);
        }
        else
        {
            File.Move(tempFile, stageFile);
        }
    }

    private static string BuildFakeServiceFabricModule(string stageFile)
    {
        var escapedStageFile = stageFile.Replace("'", "''", StringComparison.Ordinal);
        return $$"""
            $script:StagePath = '{{escapedStageFile}}'
            $script:FirstPartitionId = [guid]'11111111-1111-1111-1111-111111111111'
            $script:SecondPartitionId = [guid]'22222222-2222-2222-2222-222222222222'

            function Get-CurrentFabricStage {
                for ($attempt = 0; $attempt -lt 10; $attempt++) {
                    try {
                        return ([IO.File]::ReadAllText($script:StagePath)).Trim()
                    } catch {
                        Start-Sleep -Milliseconds 20
                    }
                }
                return ([IO.File]::ReadAllText($script:StagePath)).Trim()
            }

            function Get-ItemProperty {
                param([string] $LiteralPath)
                if ($LiteralPath -eq 'HKLM:\SOFTWARE\Microsoft\Service Fabric') {
                    return [pscustomobject]@{}
                }
                return Microsoft.PowerShell.Management\Get-ItemProperty @PSBoundParameters
            }

            function Connect-ServiceFabricCluster {
                param($ConnectionEndpoint, $ConnectionInitializationTimeoutInSec, $TimeoutSec)
            }

            function Get-ServiceFabricClusterHealth {
                $stage = Get-CurrentFabricStage
                $health = if ($stage -eq 'stage1') { 'Warning' } else { 'Ok' }
                return [pscustomobject]@{ AggregatedHealthState = $health }
            }

            function Get-ServiceFabricServiceHealth {
                param([uri] $ServiceName)
                return [pscustomobject]@{ AggregatedHealthState = 'Ok' }
            }

            function Get-ServiceFabricNode {
                $stage = Get-CurrentFabricStage
                $nodeTwoStatus = if ($stage -eq 'stage1') { 'Down' } else { 'Up' }
                return @(
                    [pscustomobject]@{
                        NodeName = 'Node-1'
                        NodeType = 'Worker-Role'
                        NodeStatus = 'Up'
                        IpAddressOrFQDN = '127.0.0.1'
                    },
                    [pscustomobject]@{
                        NodeName = 'Node-2'
                        NodeType = 'Worker-Role'
                        NodeStatus = $nodeTwoStatus
                        IpAddressOrFQDN = '127.0.0.2'
                    }
                )
            }

            function Get-ServiceFabricNodeHealth {
                param([string] $NodeName)
                $stage = Get-CurrentFabricStage
                $health = if ($stage -eq 'stage1' -and $NodeName -eq 'Node-2') { 'Warning' } else { 'Ok' }
                return [pscustomobject]@{ AggregatedHealthState = $health }
            }

            function Get-ServiceFabricApplication {
                return @(
                    [pscustomobject]@{
                        ApplicationName = [uri]'fabric:/Guest-App'
                        ApplicationStatus = 'Ready'
                    }
                )
            }

            function Get-ServiceFabricApplicationHealth {
                param([uri] $ApplicationName)
                return [pscustomobject]@{ AggregatedHealthState = 'Ok' }
            }

            function Get-ServiceFabricService {
                param([uri] $ApplicationName)
                return @(
                    [pscustomobject]@{
                        ServiceName = [uri]'fabric:/Guest-App/Guest-Service'
                    }
                )
            }

            function Get-ServiceFabricServiceDescription {
                param([uri] $ServiceName)
                return [pscustomobject]@{
                    Kind = 'Stateless'
                    InstanceCount = 2
                    PartitionSchemeDescription = [pscustomobject]@{
                        Scheme = 'Named'
                        PartitionNames = @('p-1', 'p-2')
                    }
                }
            }

            function Get-ServiceFabricPartition {
                param([uri] $ServiceName)
                return @(
                    [pscustomobject]@{
                        PartitionInformation = [pscustomobject]@{ Id = $script:FirstPartitionId }
                        PartitionStatus = 'Ready'
                        ServiceKind = 'Stateless'
                        InstanceCount = 2
                    },
                    [pscustomobject]@{
                        PartitionInformation = [pscustomobject]@{ Id = $script:SecondPartitionId }
                        PartitionStatus = 'Ready'
                        ServiceKind = 'Stateless'
                        InstanceCount = 2
                    }
                )
            }

            function Get-ServiceFabricDeployedReplica {
                param([string] $NodeName, [uri] $ApplicationName)
                $stage = Get-CurrentFabricStage
                if ($NodeName -eq 'Node-1') {
                    return @(
                        [pscustomobject]@{
                            ServiceName = [uri]'fabric:/Guest-App/Guest-Service'
                            ReplicaStatus = 'Ready'
                            Partitionid = $script:FirstPartitionId
                            InstanceId = [int64] 11
                        },
                        [pscustomobject]@{
                            ServiceName = [uri]'fabric:/Guest-App/Guest-Service'
                            ReplicaStatus = 'Ready'
                            Partitionid = $script:SecondPartitionId
                            InstanceId = [int64] 21
                        }
                    )
                }

                if ($stage -eq 'stage1') {
                    return @()
                }

                if ($stage -eq 'stage2') {
                    return @(
                        [pscustomobject]@{
                            ServiceName = [uri]'fabric:/Guest-App/Guest-Service'
                            ReplicaStatus = 'Ready'
                            Partitionid = $script:FirstPartitionId
                            InstanceId = [int64] 12
                        }
                    )
                }

                return @(
                    [pscustomobject]@{
                        ServiceName = [uri]'fabric:/Guest-App/Guest-Service'
                        ReplicaStatus = 'Ready'
                        Partitionid = $script:FirstPartitionId
                        InstanceId = [int64] 12
                    },
                    [pscustomobject]@{
                        ServiceName = [uri]'fabric:/Guest-App/Guest-Service'
                        ReplicaStatus = 'Ready'
                        Partitionid = $script:SecondPartitionId
                        InstanceId = [int64] 22
                    }
                )
            }

            Export-ModuleMember -Function @(
                'Get-ItemProperty',
                'Connect-ServiceFabricCluster',
                'Get-ServiceFabricClusterHealth',
                'Get-ServiceFabricServiceHealth',
                'Get-ServiceFabricNode',
                'Get-ServiceFabricNodeHealth',
                'Get-ServiceFabricApplication',
                'Get-ServiceFabricApplicationHealth',
                'Get-ServiceFabricService',
                'Get-ServiceFabricServiceDescription',
                'Get-ServiceFabricPartition',
                'Get-ServiceFabricDeployedReplica'
            )
            """;
    }

    private const string MinimalManifestXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <ApplicationManifest ApplicationTypeName="GuestAppType" ApplicationTypeVersion="1.0.0"
                             xmlns="http://schemas.microsoft.com/2011/01/fabric"
                             xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
        </ApplicationManifest>
        """;
}
