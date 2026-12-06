using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
public sealed class FabricLiftBundleNotificationTests
{
    [TestMethod]
    [TestCategory("NativeOnly")]
    public async Task BundleModePublishesFinishedClusterWithPinAndLeavesApplicationNotStarted()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var (work, data, log) = harness.CreateIsolatedRoots("bundle-notify-ok");
        var packageDir = harness.CreateDirectoryPackage("guest-pkg", MinimalManifestXml);
        var builder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions { DisableDashboard = true }
        );
        var cluster = builder
            .AddServiceFabricCluster(
                "fabric",
                new ServiceFabricNodeType("Primary", 1),
                new ServiceFabricNodeType("Worker", 1)
            )
            .GenerateConfigurationBundle(work, data, log);
        cluster.AddServiceFabricApplication("guest", "fabric:/Guest", packageDir);

        var states = await RunOfflineWorkerOnlyAsync(
            builder,
            "fabric",
            [KnownResourceStates.Finished, KnownResourceStates.FailedToStart]
        );

        Assert.IsNotNull(states.Cluster);
        Assert.AreEqual(KnownResourceStates.Finished, states.Cluster.Snapshot.State?.Text);
        Assert.AreEqual(KnownResourceStateStyles.Success, states.Cluster.Snapshot.State?.Style);
        Assert.IsNull(states.FirstNode);
        Assert.IsNull(states.Application);
        var bundlePath = GetPropertyText(states.Cluster.Snapshot, "Bundle");
        var reportedPin = GetPropertyText(states.Cluster.Snapshot, "Manifest SHA-256");
        using var pinJson = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(bundlePath, "OperatorPin.json"))
        );
        Assert.AreEqual(pinJson.RootElement.GetProperty("manifestSha256").GetString(), reportedPin);
    }

    [TestMethod]
    public async Task BundleModePropagatesFailedToStartAcrossClusterNodesAndApplicationsWhenRootIsFile()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var (work, data, log) = harness.CreateIsolatedRoots("bundle-notify-fail");
        Directory.CreateDirectory(Path.GetDirectoryName(work)!);
        await File.WriteAllTextAsync(work, "not-a-directory");
        var builder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions { DisableDashboard = true }
        );
        var cluster = builder
            .AddServiceFabricCluster("fabric", new ServiceFabricNodeType("Worker", 1))
            .GenerateConfigurationBundle(work, data, log);
        cluster.AddServiceFabricApplication(
            "guest",
            "fabric:/Guest",
            Path.Combine(harness.RootDirectory, "unused-pkg")
        );

        var states = await RunOfflineWorkerOnlyAsync(
            builder,
            "fabric",
            [KnownResourceStates.Finished, KnownResourceStates.FailedToStart]
        );

        Assert.IsNotNull(states.Cluster);
        Assert.IsNotNull(states.FirstNode);
        Assert.IsNotNull(states.Application);
        Assert.AreEqual(KnownResourceStates.FailedToStart, states.Cluster.Snapshot.State?.Text);
        Assert.AreEqual(KnownResourceStateStyles.Error, states.Cluster.Snapshot.State?.Style);
        Assert.AreEqual(KnownResourceStates.FailedToStart, states.FirstNode.Snapshot.State?.Text);
        Assert.AreEqual(KnownResourceStates.FailedToStart, states.Application.Snapshot.State?.Text);
        StringAssert.Contains(GetPropertyText(states.Cluster.Snapshot, "Reason"), "FabricLift");
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public async Task BundleModeSupportsSingleNodeTypeWithTwoNodes()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var (work, data, log) = harness.CreateIsolatedRoots("bundle-single-type-two-nodes");
        var builder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions { DisableDashboard = true }
        );
        builder
            .AddServiceFabricCluster("fabric", new ServiceFabricNodeType("Worker", 2))
            .GenerateConfigurationBundle(work, data, log);

        var states = await RunOfflineWorkerOnlyAsync(
            builder,
            "fabric",
            [KnownResourceStates.Finished, KnownResourceStates.FailedToStart]
        );

        Assert.IsNotNull(states.Cluster);
        Assert.AreEqual(
            KnownResourceStates.Finished,
            states.Cluster.Snapshot.State?.Text,
            GetPropertyText(states.Cluster.Snapshot, "Reason")
        );
    }

    private static async Task<(
        ResourceEvent? Cluster,
        ResourceEvent? FirstNode,
        ResourceEvent? Application
    )> RunOfflineWorkerOnlyAsync(
        IDistributedApplicationBuilder builder,
        string clusterName,
        string[] terminalStates
    )
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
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
            await notifications.WaitForResourceAsync(clusterName, terminalStates, cts.Token);
            notifications.TryGetCurrentState(clusterName, out var clusterEvent);
            var firstNodeName = model
                .Resources.OfType<ServiceFabricNodeResource>()
                .Select(resource => resource.Name)
                .First();
            notifications.TryGetCurrentState(firstNodeName, out var nodeEvent);
            notifications.TryGetCurrentState("guest", out var appEvent);
            return (clusterEvent, nodeEvent, appEvent);
        }
        finally
        {
            await worker.StopAsync(cts.Token);
        }
    }

    private static string GetPropertyText(CustomResourceSnapshot snapshot, string name) =>
        snapshot
            .Properties.FirstOrDefault(property =>
                string.Equals(property.Name, name, StringComparison.Ordinal)
            )
            ?.Value?.ToString()
        ?? string.Empty;

    private const string MinimalManifestXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <ApplicationManifest ApplicationTypeName="GuestType" ApplicationTypeVersion="1.0.0"
                             xmlns="http://schemas.microsoft.com/2011/01/fabric"
                             xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
          <Parameters>
            <Parameter Name="GuestPlacement" DefaultValue="" />
          </Parameters>
        </ApplicationManifest>
        """;
}
