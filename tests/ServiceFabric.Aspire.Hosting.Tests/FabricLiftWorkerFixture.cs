using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace ServiceFabric.Aspire.Hosting.Tests;

internal static class FabricLiftWorkerFixture
{
    internal static BackgroundService Create(
        ServiceFabricClusterResource cluster,
        ResourceNotificationService notifications,
        Func<bool> hasAdministratorRights
    )
    {
        var worker = typeof(ServiceFabricClusterResource).Assembly.GetType(
            "ServiceFabric.Aspire.Hosting.FabricLiftWorker",
            throwOnError: true
        )!;
        return (BackgroundService)
            Activator.CreateInstance(
                worker,
                cluster,
                Task.CompletedTask,
                notifications,
                NullLogger.Instance,
                hasAdministratorRights
            )!;
    }
}
