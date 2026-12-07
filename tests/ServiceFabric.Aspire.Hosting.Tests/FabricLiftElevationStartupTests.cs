using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
[TestCategory("Portable")]
public sealed class FabricLiftElevationStartupTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void StandaloneLaunchRequiresTheSameOutputDirectoryForConfigurationAndManagedCode()
    {
        var root = Path.GetPathRoot(AppContext.BaseDirectory)!;
        var output = Path.Combine(root, "SampleApp", "bin");
        var other = Path.Combine(root, "sampleapp", "bin");
        var executable = Path.Combine(output, "Sample.exe");
        var matches = typeof(ServiceFabricClusterResource)
            .Assembly.GetType(
                "ServiceFabric.Aspire.Hosting.FabricLiftAppHostLaunch",
                throwOnError: true
            )!
            .GetMethod("MatchesBuildLayout", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<string, string, string, string, bool>>();

        Assert.IsTrue(matches(executable, Path.Combine(output, "Sample.dll"), "Sample", output));
        Assert.IsFalse(matches(executable, Path.Combine(output, "Sample.dll"), "Sample", other));
        Assert.IsFalse(matches(executable, Path.Combine(other, "Sample.dll"), "Sample", output));
    }

    [TestMethod]
    public async Task HandoffStopsBeforeHostedServicesStartEvenAfterLateCancellation()
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "Trusted.AppHost.exe");
        var requests = new List<ProcessStartInfo>();
        var workload = new Workload();
        using var stop = new CancellationTokenSource();
        var gate = CreateGate(
            CreateDedicatedCluster().WithElevation(ServiceFabricElevationMode.PromptForAppHost),
            () => false,
            () => executable,
            request =>
            {
                requests.Add(request);
                stop.Cancel();
                return true;
            }
        );
        using var host = new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton<IHostedService>(workload);
                services.AddSingleton<IHostedService>(gate);
            })
            .Build();

        var handoff = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            host.StartAsync(stop.Token)
        );
        var repeat = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            gate.StartingAsync(CancellationToken.None)
        );

        StringAssert.Contains(handoff.Message, "may already be changing the cluster");
        StringAssert.Contains(repeat.Message, "will not retry");
        Assert.AreEqual(0, workload.Starts);
        var request = requests.Single();
        Assert.AreEqual(executable, request.FileName);
        Assert.AreEqual(Path.GetDirectoryName(executable), request.WorkingDirectory);
        Assert.IsTrue(request.UseShellExecute);
        Assert.AreEqual("runas", request.Verb);
        CollectionAssert.AreEqual(
            new[] { "--fabriclift-elevated-handoff=true" },
            request.ArgumentList.ToArray()
        );
    }

    [TestMethod]
    public async Task WindowsConsentCancellationDoesNotClaimHandoff()
    {
        var gate = CreateGate(
            CreateDedicatedCluster().WithElevation(ServiceFabricElevationMode.PromptForAppHost),
            () => false,
            () => Path.Combine(AppContext.BaseDirectory, "Trusted.AppHost.exe"),
            _ => throw new Win32Exception(1223)
        );

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            gate.StartingAsync(CancellationToken.None)
        );

        Assert.AreEqual(
            "FabricLift: Windows canceled the elevation request. No cluster changes occurred.",
            failure.Message
        );
    }

    [TestMethod]
    public async Task ConsentDenialStopsBeforeWorkloadsAndDoesNotRetry()
    {
        var validations = 0;
        var launches = 0;
        var workload = new Workload();
        var gate = CreateGate(
            CreateDedicatedCluster().WithElevation(ServiceFabricElevationMode.PromptForAppHost),
            () => false,
            () =>
            {
                validations++;
                return Path.Combine(AppContext.BaseDirectory, "Trusted.AppHost.exe");
            },
            _ =>
            {
                launches++;
                throw new Win32Exception(1223);
            }
        );
        using var host = BuildHost(workload, gate);

        var denied = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            host.StartAsync(CancellationToken.None)
        );
        var repeat = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            gate.StartingAsync(CancellationToken.None)
        );

        Assert.AreEqual(
            "FabricLift: Windows canceled the elevation request. No cluster changes occurred.",
            denied.Message
        );
        StringAssert.Contains(repeat.Message, "will not retry");
        Assert.AreEqual(1, validations);
        Assert.AreEqual(1, launches);
        Assert.AreEqual(0, workload.Starts);
    }

    [TestMethod]
    public async Task NativeLaunchFailureReportsErrorCodeWithoutLeakingMessageOrRetrying()
    {
        var workload = new Workload();
        var gate = CreateGate(
            CreateDedicatedCluster().WithElevation(ServiceFabricElevationMode.PromptForAppHost),
            () => false,
            () => Path.Combine(AppContext.BaseDirectory, "Trusted.AppHost.exe"),
            _ => throw new Win32Exception(5, @"C:\private\apphost\secret-marker")
        );
        using var host = BuildHost(workload, gate);

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            host.StartAsync(CancellationToken.None)
        );
        var repeat = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            gate.StartingAsync(CancellationToken.None)
        );

        Assert.AreEqual(
            "FabricLift: the elevation handoff failed (Windows error 5). This AppHost did not start workloads. Check for a new AppHost before retrying.",
            failure.Message
        );
        Assert.IsNull(failure.InnerException);
        Assert.IsFalse(
            failure.Message.Contains("secret-marker", StringComparison.OrdinalIgnoreCase)
        );
        StringAssert.Contains(repeat.Message, "will not retry");
        Assert.AreEqual(0, workload.Starts);
    }

    [TestMethod]
    public async Task NullProcessReturnStopsBeforeWorkloadsAndDoesNotRetry()
    {
        var workload = new Workload();
        var gate = CreateGate(
            CreateDedicatedCluster().WithElevation(ServiceFabricElevationMode.PromptForAppHost),
            () => false,
            () => Path.Combine(AppContext.BaseDirectory, "Trusted.AppHost.exe"),
            _ => false
        );
        using var host = BuildHost(workload, gate);

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            host.StartAsync(CancellationToken.None)
        );
        var repeat = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            gate.StartingAsync(CancellationToken.None)
        );

        Assert.AreEqual(
            "FabricLift: Windows did not return a process for the elevation handoff. This AppHost did not start workloads. Check for a new AppHost before retrying.",
            failure.Message
        );
        StringAssert.Contains(repeat.Message, "will not retry");
        Assert.AreEqual(0, workload.Starts);
    }

    [TestMethod]
    public async Task CancellationBeforeShellExecutePreventsHandoff()
    {
        using var stop = new CancellationTokenSource();
        var gate = CreateGate(
            CreateDedicatedCluster().WithElevation(ServiceFabricElevationMode.PromptForAppHost),
            () => false,
            () =>
            {
                stop.Cancel();
                return Path.Combine(AppContext.BaseDirectory, "Trusted.AppHost.exe");
            },
            _ => throw new AssertFailedException("Canceled request reached the launcher.")
        );

        var failure = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            gate.StartingAsync(stop.Token)
        );

        Assert.AreEqual(stop.Token, failure.CancellationToken);
    }

    [TestMethod]
    public async Task AlreadyElevatedOptInDoesNotInspectLaunchContext()
    {
        var gate = CreateGate(
            CreateDedicatedCluster().WithElevation(ServiceFabricElevationMode.PromptForAppHost),
            () => true,
            () => throw new AssertFailedException("Unexpected launch validation."),
            _ => throw new AssertFailedException("Unexpected launch.")
        );

        await gate.StartingAsync(CancellationToken.None);
    }

    [TestMethod]
    public async Task AlreadyElevatedOptInAllowsHostedServicesToStart()
    {
        var workload = new Workload();
        var gate = CreateGate(
            CreateDedicatedCluster().WithElevation(ServiceFabricElevationMode.PromptForAppHost),
            () => true,
            () => throw new AssertFailedException("Unexpected launch validation."),
            _ => throw new AssertFailedException("Unexpected launch.")
        );
        using var host = BuildHost(workload, gate);

        await host.StartAsync(CancellationToken.None);
        await gate.StartingAsync(CancellationToken.None);
        await host.StopAsync(CancellationToken.None);

        Assert.AreEqual(1, workload.Starts);
    }

    [TestMethod]
    public async Task RequireElevatedAppHostStartsHostedServicesWithoutProbingOrPrompting()
    {
        var workload = new Workload();
        var gate = CreateGate(
            CreateDedicatedCluster()
                .WithElevation(ServiceFabricElevationMode.RequireElevatedAppHost),
            () => throw new AssertFailedException("Unexpected privilege probe."),
            () => throw new AssertFailedException("Unexpected launch validation."),
            _ => throw new AssertFailedException("Unexpected launch."),
            () => throw new AssertFailedException("Unexpected platform probe.")
        );
        using var host = BuildHost(workload, gate);

        await host.StartAsync(CancellationToken.None);
        await host.StopAsync(CancellationToken.None);

        Assert.AreEqual(1, workload.Starts);
    }

    [TestMethod]
    public async Task ObserveModeDoesNotProbeWindowsOrPrivilege()
    {
        var cluster = DistributedApplication.CreateBuilder().AddServiceFabricCluster("fabric");
        var gate = CreateGate(
            cluster,
            () => throw new AssertFailedException("Unexpected privilege probe."),
            () => throw new AssertFailedException("Unexpected launch validation."),
            _ => throw new AssertFailedException("Unexpected launch."),
            () => throw new AssertFailedException("Unexpected platform probe.")
        );

        await gate.StartingAsync(CancellationToken.None);
    }

    [TestMethod]
    public async Task ExistingAndBundleModesDoNotProbeWindowsOrPrivilege()
    {
        var existing = DistributedApplication
            .CreateBuilder()
            .AddServiceFabricCluster("fabric")
            .UseExistingCluster(new string('a', 64));
        var bundle = DistributedApplication
            .CreateBuilder()
            .AddServiceFabricCluster("fabric")
            .GenerateConfigurationBundle(
                Path.Combine(ServiceFabricElevationTests.TestRoot, "Work"),
                Path.Combine(ServiceFabricElevationTests.TestRoot, "Data"),
                Path.Combine(ServiceFabricElevationTests.TestRoot, "Log")
            );
        var existingGate = CreateGate(
            existing,
            () => throw new AssertFailedException("Unexpected privilege probe."),
            () => throw new AssertFailedException("Unexpected launch validation."),
            _ => throw new AssertFailedException("Unexpected launch."),
            () => throw new AssertFailedException("Unexpected platform probe.")
        );
        var bundleGate = CreateGate(
            bundle,
            () => throw new AssertFailedException("Unexpected privilege probe."),
            () => throw new AssertFailedException("Unexpected launch validation."),
            _ => throw new AssertFailedException("Unexpected launch."),
            () => throw new AssertFailedException("Unexpected platform probe.")
        );

        await existingGate.StartingAsync(CancellationToken.None);
        await bundleGate.StartingAsync(CancellationToken.None);
    }

    [TestMethod]
    public async Task NonWindowsPromptModeRefusesBeforePrivilegeCheckOrWorkloads()
    {
        var workload = new Workload();
        var gate = CreateGate(
            CreateDedicatedCluster().WithElevation(ServiceFabricElevationMode.PromptForAppHost),
            () => throw new AssertFailedException("Unexpected privilege probe."),
            () => throw new AssertFailedException("Unexpected launch validation."),
            _ => throw new AssertFailedException("Unexpected launch."),
            () => false
        );
        using var host = BuildHost(workload, gate);

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            host.StartAsync(CancellationToken.None)
        );

        Assert.AreEqual(
            "FabricLift did not request elevation. PromptForAppHost requires Windows. No cluster changes occurred. For other launch scenarios select RequireElevatedAppHost and start as Administrator.",
            failure.Message
        );
        Assert.AreEqual(0, workload.Starts);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public async Task IneligibleProcessRefusesOptInBeforeLauncherOrWorkloadsAndDoesNotRetry()
    {
        var validations = 0;
        var workload = new Workload();
        var cluster = CreateDedicatedCluster()
            .WithElevation(ServiceFabricElevationMode.PromptForAppHost);
        var gate = CreateGate(
            cluster,
            () => false,
            () =>
            {
                validations++;
                return ValidateLaunch(cluster.ApplicationBuilder.AppHostAssembly);
            },
            _ => throw new AssertFailedException("Unexpected launch.")
        );
        using var host = BuildHost(workload, gate);

        var refusal = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            host.StartAsync(CancellationToken.None)
        );
        var repeat = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            gate.StartingAsync(CancellationToken.None)
        );

        StringAssert.StartsWith(
            refusal.Message,
            "FabricLift did not request elevation.",
            StringComparison.Ordinal
        );
        StringAssert.Contains(refusal.Message, "No cluster changes occurred.");
        StringAssert.Contains(refusal.Message, "RequireElevatedAppHost");
        StringAssert.Contains(repeat.Message, "will not retry");
        Assert.AreEqual(1, validations);
        Assert.AreEqual(0, workload.Starts);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public async Task ManualDedicatedWorkerRefusesBeforePackageWorkAndPublishesReason()
    {
        var cluster = CreateDedicatedCluster();
        // Even on a regression, preparation refuses this input before invoking any native operation.
        cluster.AddServiceFabricProject(
            "guest",
            "fabric:/Guest",
            Path.Combine(ServiceFabricElevationTests.TestRoot, "Work", "Guest.sfproj")
        );
        await using var provider = cluster.ApplicationBuilder.Services.BuildServiceProvider();
        var notifications = provider.GetRequiredService<ResourceNotificationService>();
        using var worker = FabricLiftWorkerFixture.Create(
            cluster.Resource,
            notifications,
            () => false
        );

        await worker.StartAsync(CancellationToken.None);
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(15));

        foreach (var resource in cluster.ApplicationBuilder.Resources)
        {
            Assert.IsTrue(notifications.TryGetCurrentState(resource.Name, out var state));
            Assert.AreEqual(KnownResourceStates.FailedToStart, state.Snapshot.State?.Text);
            var reason = state
                .Snapshot.Properties.Single(property => property.Name == "Reason")
                .Value?.ToString();
            StringAssert.Contains(reason, "including when reusing a cluster");
            StringAssert.Contains(reason, "Administrator terminal");
            StringAssert.Contains(reason, "No package work or cluster changes occurred.");
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public async Task OptInDedicatedWorkerStillRefusesUnelevatedExecutionBeforePackageWork()
    {
        var cluster = CreateDedicatedCluster()
            .WithElevation(ServiceFabricElevationMode.PromptForAppHost);
        cluster.AddServiceFabricProject(
            "guest",
            "fabric:/Guest",
            Path.Combine(ServiceFabricElevationTests.TestRoot, "Work", "Guest.sfproj")
        );
        await using var provider = cluster.ApplicationBuilder.Services.BuildServiceProvider();
        var notifications = provider.GetRequiredService<ResourceNotificationService>();
        using var worker = FabricLiftWorkerFixture.Create(
            cluster.Resource,
            notifications,
            () => false
        );

        await worker.StartAsync(CancellationToken.None);
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.IsTrue(notifications.TryGetCurrentState("fabric", out var clusterState));
        Assert.IsTrue(notifications.TryGetCurrentState("guest", out var appState));
        Assert.AreEqual(KnownResourceStates.FailedToStart, clusterState.Snapshot.State?.Text);
        Assert.AreEqual(KnownResourceStates.FailedToStart, appState.Snapshot.State?.Text);
    }

    private static IResourceBuilder<ServiceFabricClusterResource> CreateDedicatedCluster() =>
        ServiceFabricElevationTests.ConfigureDedicated(DistributedApplication.CreateBuilder());

    private static IHost BuildHost(Workload workload, IHostedLifecycleService gate) =>
        new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton<IHostedService>(workload);
                services.AddSingleton<IHostedService>(gate);
            })
            .Build();

    private static string ValidateLaunch(Assembly? appHostAssembly) =>
        typeof(ServiceFabricClusterResource)
            .Assembly.GetType(
                "ServiceFabric.Aspire.Hosting.FabricLiftAppHostLaunch",
                throwOnError: true
            )!
            .GetMethod("Validate", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<Assembly?, string>>()(appHostAssembly);

    private static IHostedLifecycleService CreateGate(
        IResourceBuilder<ServiceFabricClusterResource> cluster,
        Func<bool> isAdministrator,
        Func<string> validate,
        Func<ProcessStartInfo, bool> launch,
        Func<bool>? isWindows = null
    )
    {
        var gate = cluster.ApplicationBuilder.Services.Single(descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType?.Assembly
                == typeof(ServiceFabricClusterResource).Assembly
        );
        return (IHostedLifecycleService)
            Activator.CreateInstance(
                gate.ImplementationType!,
                cluster.Resource,
                isWindows ?? (() => true),
                isAdministrator,
                validate,
                launch
            )!;
    }

    private sealed class Workload : IHostedService
    {
        public int Starts { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Starts++;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
