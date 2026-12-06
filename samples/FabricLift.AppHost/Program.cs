using Aspire.Hosting;
using ServiceFabric.Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);
var config = builder.Configuration.GetSection("FabricLift");
var cluster = builder.AddServiceFabricCluster("fabric", new ServiceFabricNodeType("Worker"));

switch (config["Mode"])
{
    case null or "observe":
        break;
    case "existing":
        cluster.UseExistingCluster(Required("ManifestSha256"));
        break;
    case "bundle":
        cluster.GenerateConfigurationBundle(
            Required("WorkRoot"),
            Required("DataRoot"),
            Required("LogRoot")
        );
        break;
    case "fresh":
        cluster.UseDedicatedCluster(
            Required("WorkRoot"),
            Required("DataRoot"),
            Required("LogRoot")
        );
        break;
    default:
        throw new InvalidOperationException(
            "FabricLift:Mode must be observe, existing, bundle or fresh."
        );
}

cluster.AddServiceFabricProject(
    "guest",
    "fabric:/FabricLiftGuest",
    "../FabricLift.GuestApp/FabricLift.GuestApp.sfproj",
    new Dictionary<string, string> { ["GuestPlacement"] = "NodeTypeName == Worker" }
);

cluster.AddServiceFabricProject(
    "second",
    "fabric:/FabricLiftSecond",
    "../FabricLift.SecondApp/FabricLift.SecondApp.sfproj",
    new Dictionary<string, string> { ["GuestPlacement"] = "NodeTypeName == Worker" }
);

builder.Build().Run();

string Required(string key) =>
    config[key]
    ?? throw new InvalidOperationException($"Set FabricLift:{key} for the selected mode.");
