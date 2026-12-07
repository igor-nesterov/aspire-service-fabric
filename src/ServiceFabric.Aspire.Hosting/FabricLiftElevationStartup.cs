using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Extensions.Hosting;

namespace ServiceFabric.Aspire.Hosting;

internal sealed class FabricLiftElevationStartup(
    ServiceFabricClusterResource cluster,
    Func<bool> isWindows,
    Func<bool> isAdministrator,
    Func<string> validateExecutable,
    Func<ProcessStartInfo, bool> launch
) : IHostedLifecycleService
{
    private const int WindowsCanceled = 1223;
    private int _attempted;

    internal sealed record Settings(
        ServiceFabricClusterResource Cluster,
        Assembly? AppHostAssembly
    );

    public FabricLiftElevationStartup(Settings settings)
        : this(
            settings.Cluster,
            OperatingSystem.IsWindows,
            static () => OperatingSystem.IsWindows() && HasEffectiveAdministratorRights(),
            () => FabricLiftAppHostLaunch.Validate(settings.AppHostAssembly),
            static request =>
            {
                using var child = Process.Start(request);
                return child is not null;
            }
        ) { }

    [SupportedOSPlatform("windows")]
    internal static bool HasEffectiveAdministratorRights()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    // Generic Host completes StartingAsync before invoking any hosted service's StartAsync.
    public Task StartingAsync(CancellationToken cancellationToken)
    {
        if (
            cluster
            is not {
                Mode: ServiceFabricClusterMode.Fresh,
                ElevationMode: ServiceFabricElevationMode.PromptForAppHost
            }
        )
        {
            return Task.CompletedTask;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!isWindows())
        {
            throw FabricLiftAppHostLaunch.Refuse("PromptForAppHost requires Windows.");
        }

        if (isAdministrator())
        {
            return Task.CompletedTask;
        }

        if (Interlocked.Exchange(ref _attempted, 1) != 0)
        {
            throw new InvalidOperationException(
                "FabricLift will not retry an elevation handoff in this AppHost. Check for a new AppHost first."
            );
        }

        var executable = validateExecutable();
        var request = new ProcessStartInfo(executable)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory =
                Path.GetDirectoryName(executable)
                ?? throw FabricLiftAppHostLaunch.Refuse(
                    "The AppHost output directory was not resolved."
                ),
        };
        request.ArgumentList.Add(FabricLiftAppHostLaunch.HandoffArgument);
        cancellationToken.ThrowIfCancellationRequested();

        bool started;
        try
        {
            // ShellExecute cannot be canceled once invoked. A late cancellation cannot undo a handoff.
            started = launch(request);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == WindowsCanceled)
        {
            throw new InvalidOperationException(
                "FabricLift: Windows canceled the elevation request. No cluster changes occurred."
            );
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            var detail = error is Win32Exception native
                ? $" (Windows error {native.NativeErrorCode})"
                : "";
            throw new InvalidOperationException(
                $"FabricLift: the elevation handoff failed{detail}. This AppHost did not start workloads. "
                    + "Check for a new AppHost before retrying."
            );
        }

        if (!started)
        {
            throw new InvalidOperationException(
                "FabricLift: Windows did not return a process for the elevation handoff. "
                    + "This AppHost did not start workloads. Check for a new AppHost before retrying."
            );
        }

        // Abort explicitly: requesting graceful shutdown alone can still let hosted services start.
        throw new InvalidOperationException(
            "FabricLift: Windows started a replacement AppHost. This AppHost stopped before workloads started. "
                + "The replacement may already be changing the cluster; check its output for readiness or failures."
        );
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
