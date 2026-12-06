# FabricLift

**Bring your Service Fabric apps into Aspire without rewriting them.**

FabricLift connects a local Windows Service Fabric cluster to your Aspire
AppHost. See which nodes are healthy and where your replicas landed, right
next to the other services you're developing. Keep your application packages
and placement rules; Service Fabric still runs the workloads.

Start by observing a cluster you already have. On a dedicated development
machine, you can also have AppHost create the topology and deploy your packages.

## Observe your cluster from AppHost

On Windows, start with an existing .NET 10 / Aspire 17 AppHost and a running
local Service Fabric cluster at `127.0.0.1:19000`. You'll need the Service
Fabric management cmdlets and Windows PowerShell 5.1 with local scripts allowed.

From your AppHost directory, install
[`ServiceFabric.Aspire.Hosting` from NuGet](https://www.nuget.org/packages/ServiceFabric.Aspire.Hosting):

```powershell
dotnet add package ServiceFabric.Aspire.Hosting --prerelease
```

In `Program.cs`, add the import and register the cluster before building the
AppHost. Keep your other resource registrations and match the node type names
and counts to your running cluster.

```csharp
using Aspire.Hosting;
using ServiceFabric.Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

builder.AddServiceFabricCluster("fabric",
    new ServiceFabricNodeType("Stateful", 1),
    new ServiceFabricNodeType("StatelessApi", 2),
    new ServiceFabricNodeType("StatelessWorker", 2));

builder.Build().Run();
```

Run `dotnet run` from the AppHost directory and open the dashboard URL printed
in the terminal. Select `fabric` for cluster health or a node row for its type
and health. Observe mode is read-only: it adds dashboard resources, not nodes
or deployments.

![Aspire dashboard showing a healthy Service Fabric cluster, five running nodes, and three running apps](docs/images/aspire-dashboard.png)

*From a live run with repository code: Counter, Extra, and Heartbeat on one
Stateful, two StatelessApi, and two StatelessWorker nodes.*

The Relationships card connects resources registered in AppHost; it isn't a map
of deployed replicas. To see actual replica locations, register an already
deployed app with its existing URI and package, as shown in the
[sample AppHost](samples/FabricLift.AppHost/Program.cs), then open the app's
**Placement** property. Registration in observe mode doesn't deploy the package
or change its placement rules.

<a name="what-has-run"></a>

## Did my replicas land on the right nodes?

In the run above, Heartbeat requested two instances on `StatelessApi`. Its
placement view showed one on each API node, while Counter's primary ran on
`Stateful`. Native Service Fabric queries confirmed both placements. Restarting
AppHost with the same topology kept Counter's partition and its stored value
continued increasing. The [integration guide](tests/FabricLift.Integration.AppHost/README.md)
shows how to check placement independently.

The [source sample](samples/README.md) expects a running local cluster with one
`Worker` node in observe mode. Use repository source for the latest features;
the NuGet package may lag behind it.

## Before provisioning

FabricLift is for local Windows development, not production or high availability.
Provisioning and overwrite require explicit opt-in on a disposable, dedicated
machine with Service Fabric runtime **11.3.365.1** and SDK **8.3.365.1**.
Overwrite can permanently erase app state. Generated clusters don't include
Service Fabric Explorer, and stopping AppHost doesn't tear down the cluster.
Read the [operator guide](samples/README.md#prepare-a-dedicated-host) before opting in.

Questions or bugs? [Open an issue](https://github.com/igor-nesterov/aspire-service-fabric/issues).
Licensed under [MIT](LICENSE).
