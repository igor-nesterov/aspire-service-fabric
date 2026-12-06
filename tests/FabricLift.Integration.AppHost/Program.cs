using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ServiceFabric.Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder();
var cluster = builder.AddServiceFabricCluster(
    "fabric",
    new("Stateful"),
    new("StatelessApi", 2),
    new("StatelessWorker")
);
switch (args)
{
    case ["--fresh", var root, var freshSamples]:
        cluster.UseDedicatedCluster(
            Path.Combine(root, "work"),
            Path.Combine(root, "data"),
            Path.Combine(root, "log")
        );
        RegisterProjects(cluster, freshSamples);
        break;
    case []:
        break;
    default:
        throw new ArgumentException("Unexpected integration AppHost arguments.");
}

using var app = builder.Build();
using var stop = new CancellationTokenSource();
await app.StartAsync(stop.Token);
var stream = ReportAsync(
    app.Services.GetRequiredService<ResourceNotificationService>(),
    stop.Token
);
try
{
    await app.WaitForShutdownAsync();
}
finally
{
    await stop.CancelAsync();
    try
    {
        await stream;
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
}

static void RegisterProjects(IResourceBuilder<ServiceFabricClusterResource> cluster, string samples)
{
    cluster.AddServiceFabricProject(
        "guest",
        "fabric:/FabricLiftGuest",
        Path.Combine(samples, "FabricLift.GuestApp", "FabricLift.GuestApp.sfproj"),
        new Dictionary<string, string> { ["GuestPlacement"] = "NodeTypeName == StatelessApi" }
    );
    cluster.AddServiceFabricProject(
        "second",
        "fabric:/FabricLiftSecond",
        Path.Combine(samples, "FabricLift.SecondApp", "FabricLift.SecondApp.sfproj"),
        new Dictionary<string, string> { ["GuestPlacement"] = "NodeTypeName == StatelessWorker" }
    );
}

static async Task ReportAsync(ResourceNotificationService notifications, CancellationToken token)
{
    // Same supported Aspire notifications used by dashboard. Never emit raw snapshot or logs.
    var allowed = new HashSet<string>(StringComparer.Ordinal)
    {
        "Cluster health",
        "UOS health",
        "Expected nodes",
        "Observed nodes",
        "Node type",
        "Observed node",
        "Health",
        "Application",
        "Ready replicas",
        "Placed replicas",
        "Placement",
    };
    await foreach (var e in notifications.WatchAsync(token))
    {
        if (
            e.Resource
            is not (
                ServiceFabricClusterResource
                or ServiceFabricNodeResource
                or ServiceFabricApplicationResource
            )
        )
            continue;
        var evidence = new
        {
            name = e.Resource.Name,
            state = e.Snapshot.State?.Text,
            kind = e.Snapshot.ResourceType,
            properties = e
                .Snapshot.Properties.Where(p => allowed.Contains(p.Name))
                .ToDictionary(p => p.Name, p => p.Value?.ToString()),
        };
        Console.WriteLine("FL_SNAPSHOT " + JsonSerializer.Serialize(evidence));
    }
}
