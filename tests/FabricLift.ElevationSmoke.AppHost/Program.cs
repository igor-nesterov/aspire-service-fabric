using System.Runtime.CompilerServices;
using System.Security.Principal;
using Aspire.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ServiceFabric.Aspire.Hosting;

namespace FabricLift.ElevationSmoke.AppHost;

internal static class Program
{
    private static Task<int> Main()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("The fixture requires Windows.");
            return Task.FromResult(2);
        }

        using var identity = WindowsIdentity.GetCurrent();
        var administrator = new WindowsPrincipal(identity).IsInRole(
            WindowsBuiltInRole.Administrator
        );
        Console.WriteLine($"Effective Windows token: Administrator={administrator}");
        if (administrator)
        {
            Console.WriteLine("Elevated smoke process: no Aspire initialization or cluster work.");
            if (
                Environment.UserInteractive
                && !Console.IsInputRedirected
                && !Console.IsOutputRedirected
            )
            {
                Console.WriteLine("Press any key to exit.");
                _ = Console.ReadKey(intercept: true);
            }

            return Task.FromResult(0);
        }

        return CheckStartupGateAsync();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<int> CheckStartupGateAsync()
    {
        var builder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions
            {
                Args = [],
                DisableDashboard = true,
                AssemblyName = typeof(Program).Assembly.FullName,
            }
        );
        var root = Path.Combine(Path.GetPathRoot(AppContext.BaseDirectory)!, "FLSmoke");
        builder
            .AddServiceFabricCluster("elevation-smoke")
            .UseDedicatedCluster(
                Path.Combine(root, "work"),
                Path.Combine(root, "data"),
                Path.Combine(root, "log")
            )
            .WithElevation(ServiceFabricElevationMode.PromptForAppHost);

        // Resolve only the production gate and its settings. Never build the Aspire host or resolve its worker.
        var assembly = typeof(ServiceFabricClusterResource).Assembly;
        var gate = assembly.GetType(
            "ServiceFabric.Aspire.Hosting.FabricLiftElevationStartup",
            throwOnError: true
        )!;
        var settings = gate.GetNestedType("Settings", System.Reflection.BindingFlags.NonPublic)!;
        IServiceCollection services = new ServiceCollection();
        services.Add(builder.Services.Single(registration => registration.ServiceType == settings));
        services.Add(
            builder.Services.Single(registration =>
                registration.ServiceType == typeof(IHostedService)
                && registration.ImplementationType == gate
            )
        );
        using var provider = services.BuildServiceProvider();
        var lifecycle = (IHostedLifecycleService)provider.GetRequiredService<IHostedService>();
        try
        {
            await lifecycle.StartingAsync(CancellationToken.None);
        }
        catch (InvalidOperationException error)
        {
            Console.WriteLine(error.Message);
            Console.WriteLine("Smoke fixture: no workloads or cluster operations were started.");
            return 1;
        }

        Console.Error.WriteLine(
            "Unexpected: the unelevated gate returned normally. No host was started."
        );
        return 2;
    }
}
