using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
[TestCategory("Portable")]
public sealed class ServiceFabricElevationTests
{
    [TestMethod]
    public void DedicatedElevationIsExplicitAndFluent()
    {
        var cluster = ConfigureDedicated(DistributedApplication.CreateBuilder());

        Assert.AreEqual(
            ServiceFabricElevationMode.RequireElevatedAppHost,
            cluster.Resource.ElevationMode
        );
        CollectionAssert.AreEqual(
            new[] { 0, 2 },
            Enum.GetValues<ServiceFabricElevationMode>().Select(value => (int)value).ToArray()
        );
        Assert.AreSame(cluster, cluster.WithElevation(ServiceFabricElevationMode.PromptForAppHost));
        Assert.AreEqual(
            ServiceFabricElevationMode.PromptForAppHost,
            cluster.Resource.ElevationMode
        );
        Assert.AreSame(
            cluster,
            cluster.WithElevation(ServiceFabricElevationMode.RequireElevatedAppHost)
        );
        Assert.AreEqual(
            ServiceFabricElevationMode.RequireElevatedAppHost,
            cluster.Resource.ElevationMode
        );
    }

    [TestMethod]
    public void ElevationCannotBeSelectedBeforeDedicatedMode()
    {
        var cluster = DistributedApplication.CreateBuilder().AddServiceFabricCluster("fabric");

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() =>
            cluster.WithElevation(ServiceFabricElevationMode.PromptForAppHost)
        );

        Assert.AreEqual("Call UseDedicatedCluster before WithElevation.", failure.Message);
    }

    [TestMethod]
    public void ExistingAndBundleModesRejectElevationSelection()
    {
        var existing = DistributedApplication
            .CreateBuilder()
            .AddServiceFabricCluster("fabric")
            .UseExistingCluster(new string('a', 64));
        var bundle = DistributedApplication
            .CreateBuilder()
            .AddServiceFabricCluster("fabric")
            .GenerateConfigurationBundle(
                Path.Combine(TestRoot, "Work"),
                Path.Combine(TestRoot, "Data"),
                Path.Combine(TestRoot, "Log")
            );

        var existingFailure = Assert.ThrowsExactly<InvalidOperationException>(() =>
            existing.WithElevation(ServiceFabricElevationMode.PromptForAppHost)
        );
        var bundleFailure = Assert.ThrowsExactly<InvalidOperationException>(() =>
            bundle.WithElevation(ServiceFabricElevationMode.RequireElevatedAppHost)
        );

        Assert.AreEqual("Call UseDedicatedCluster before WithElevation.", existingFailure.Message);
        Assert.AreEqual("Call UseDedicatedCluster before WithElevation.", bundleFailure.Message);
        Assert.AreEqual(ServiceFabricClusterMode.Existing, existing.Resource.Mode);
        Assert.AreEqual(ServiceFabricClusterMode.Bundle, bundle.Resource.Mode);
        Assert.AreEqual(
            ServiceFabricElevationMode.RequireElevatedAppHost,
            existing.Resource.ElevationMode
        );
        Assert.AreEqual(
            ServiceFabricElevationMode.RequireElevatedAppHost,
            bundle.Resource.ElevationMode
        );
    }

    [TestMethod]
    public void WithElevationRejectsNullClusterBuilder()
    {
        IResourceBuilder<ServiceFabricClusterResource> cluster = null!;

        var failure = Assert.ThrowsExactly<ArgumentNullException>(() =>
            cluster.WithElevation(ServiceFabricElevationMode.RequireElevatedAppHost)
        );

        Assert.AreEqual("cluster", failure.ParamName);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(-1)]
    [DataRow(int.MaxValue)]
    public void DedicatedModeRejectsUndefinedElevation(int value)
    {
        var cluster = ConfigureDedicated(DistributedApplication.CreateBuilder());

        var failure = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            cluster.WithElevation((ServiceFabricElevationMode)value)
        );

        Assert.AreEqual("mode", failure.ParamName);
        Assert.AreEqual(
            ServiceFabricElevationMode.RequireElevatedAppHost,
            cluster.Resource.ElevationMode
        );
    }

    [TestMethod]
    public void InvalidElevationModePreservesPreviouslySelectedPromptPolicy()
    {
        var cluster = ConfigureDedicated(DistributedApplication.CreateBuilder())
            .WithElevation(ServiceFabricElevationMode.PromptForAppHost);

        var failure = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            cluster.WithElevation((ServiceFabricElevationMode)1)
        );

        Assert.AreEqual("mode", failure.ParamName);
        Assert.AreEqual(
            ServiceFabricElevationMode.PromptForAppHost,
            cluster.Resource.ElevationMode
        );
    }

    [TestMethod]
    public void ManifestModeDoesNotRegisterAnElevationGateEvenWhenOptedIn()
    {
        var builder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions
            {
                Args = ["--publisher", "manifest"],
                DisableDashboard = true,
            }
        );
        ConfigureDedicated(builder).WithElevation(ServiceFabricElevationMode.PromptForAppHost);

        var hostingAssembly = typeof(ServiceFabricClusterResource).Assembly;
        Assert.IsFalse(
            builder.Services.Any(descriptor =>
                descriptor.ServiceType == typeof(IHostedService)
                && (
                    descriptor.ImplementationType?.Assembly == hostingAssembly
                    || descriptor.ImplementationFactory?.Method.DeclaringType?.Assembly
                        == hostingAssembly
                )
            )
        );
    }

    [TestMethod]
    public void StandaloneAndHandoffArgumentsStayInRunModeAndResolveStartupGate()
    {
        AssertRunModeResolvesStartupGate("--fabriclift-standalone=true");
        AssertRunModeResolvesStartupGate("--fabriclift-elevated-handoff=true");
    }

    internal static string TestRoot { get; } =
        Path.Combine(Path.GetPathRoot(AppContext.BaseDirectory)!, "FLTest");

    internal static IResourceBuilder<ServiceFabricClusterResource> ConfigureDedicated(
        IDistributedApplicationBuilder builder
    ) =>
        builder
            .AddServiceFabricCluster("fabric")
            .UseDedicatedCluster(
                Path.Combine(TestRoot, "Work"),
                Path.Combine(TestRoot, "Data"),
                Path.Combine(TestRoot, "Log")
            );

    private static void AssertRunModeResolvesStartupGate(string argument)
    {
        var builder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions { Args = [argument], DisableDashboard = true }
        );
        ConfigureDedicated(builder).WithElevation(ServiceFabricElevationMode.PromptForAppHost);

        Assert.IsTrue(builder.ExecutionContext.IsRunMode);
        var hostingAssembly = typeof(ServiceFabricClusterResource).Assembly;
        IServiceCollection services = new ServiceCollection();
        foreach (
            var descriptor in builder.Services.Where(descriptor =>
                descriptor.ServiceType.Assembly == hostingAssembly
                || descriptor.ImplementationType?.Assembly == hostingAssembly
            )
        )
        {
            services.Add(descriptor);
        }

        using var provider = services.BuildServiceProvider();
        Assert.IsInstanceOfType<IHostedLifecycleService>(
            provider.GetRequiredService<IHostedService>()
        );
    }
}
