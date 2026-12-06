# FabricLift

**Provision real local Service Fabric clusters and deploy your existing apps from Aspire.**

Define your Windows cluster topology in AppHost and see where Service Fabric
places your replicas. Observation is read-only by default; cluster creation
and app deployment are explicit opt-ins.

## What works

- Define 1-8 native node types with 1-3 nodes per type.
- Generate an offline configuration bundle without starting a cluster.
- Create a native cluster on a dedicated host or reuse a matching FabricLift-owned cluster.
- Deploy a package directory or `.sfpkg` against a manifest pin, with declared app parameters.
  Service Fabric applies the package's placement constraints.
- See native health and actual app placement in Aspire, with node-type labels and icons.
- Recreate on config drift with `.Overwrite()`, or reset a match with `.Overwrite(force: true)`.

## Observe your cluster from AppHost

On Windows, start with an existing .NET 10 / Aspire 17 AppHost and a running
local Service Fabric cluster at `127.0.0.1:19000`. You'll need the Service
Fabric management cmdlets and Windows PowerShell 5.1 with local scripts allowed.
FabricLift `17.0.1-preview.1` targets Aspire `17.0.1`. The `preview.1` suffix
identifies the FabricLift preview, not a prerelease dependency on Aspire.

From your AppHost directory, install
[`ServiceFabric.Aspire.Hosting` from NuGet](https://www.nuget.org/packages/ServiceFabric.Aspire.Hosting):

```powershell
dotnet add package ServiceFabric.Aspire.Hosting --prerelease
```

In `Program.cs`, keep your other resources and match node types and counts to your running cluster.

```csharp
using Aspire.Hosting;
using ServiceFabric.Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

var cluster = builder.AddServiceFabricCluster("fabric",
    new ServiceFabricNodeType("Stateful", 1),
    new ServiceFabricNodeType("StatelessApi", 2),
    new ServiceFabricNodeType("StatelessWorker", 2));

builder.Build().Run();
```

Run `dotnet run` and open the printed dashboard URL. Select `fabric` or a node row for health.
Register an already deployed app by URI and package as in the [sample AppHost](samples/FabricLift.AppHost/Program.cs).
Open its **Placement** property, not the Relationships card. Observe mode never changes the cluster or deploys apps.

![Aspire dashboard showing a healthy Service Fabric cluster, five running nodes, and three running apps](docs/images/aspire-dashboard.png)

*From a live run with repository code: Counter, Extra, and Heartbeat on one
Stateful, two StatelessApi, and two StatelessWorker nodes.*

<a name="what-has-run"></a>

## Did my replicas land on the right nodes?

Native Service Fabric queries confirmed one Heartbeat instance on each `StatelessApi`
node and Counter's primary on `Stateful`. Restarting AppHost with the same topology kept
Counter's partition and its stored value kept increasing. See the [integration guide](tests/FabricLift.Integration.AppHost/README.md).

## Create a cluster and deploy an app

Use repository source to try these features if your installed package lacks them.
On a disposable, dedicated Windows development host, install Service Fabric
runtime **11.3.365.1** and SDK **8.3.365.1**. Use elevated 64-bit Windows
PowerShell 5.1 and prepare `C:\FL` per the [dedicated host guide](samples/README.md#prepare-a-dedicated-host).

From the checkout root, run `dotnet build .\samples\FabricLift.AppHost` to
stage the [sample package](samples/README.md). Copy the whole `GuestPackage`
directory from `samples/FabricLift.AppHost/bin/Debug/net10.0/` next to your
AppHost DLL after building it. Keep app packages outside `C:\FL`.

Insert this opt-in before `builder.Build().Run()` in the quickstart above:

```csharp
var workRoot = @"C:\FL\Work";
var dataRoot = @"C:\FL\Data";
var logRoot = @"C:\FL\Log";

cluster.UseDedicatedCluster(workRoot, dataRoot, logRoot).Overwrite();
cluster.AddServiceFabricApplication("guest", "fabric:/FabricLiftGuest",
    System.IO.Path.Combine(System.AppContext.BaseDirectory, "GuestPackage"),
    new System.Collections.Generic.Dictionary<string, string> {
        ["GuestPlacement"] = "NodeTypeName == StatelessApi"
    });
```

Run AppHost elevated. Once the cluster is ready, FabricLift deploys against
its manifest pin. Open **Placement** on `guest` to see its instance on an API node.

| Dedicated policy | No cluster | Owned config matches | Owned config differs |
| --- | --- | --- | --- |
| No overwrite | Create | Reuse | Refuse, no changes |
| `.Overwrite()` | Create | Reuse | Recreate |
| `.Overwrite(force: true)` | Create | Recreate | Recreate |

**Recreation can permanently erase app state.** Only verified FabricLift-owned
clusters qualify; no automatic adoption, and foreign apps block reset. Health
or app-only changes never trigger reset. Force requests recreation on every
invocation; remove it after the intended run. Stopping AppHost leaves the cluster
and apps in place.

Questions or bugs? [Open an issue](https://github.com/igor-nesterov/aspire-service-fabric/issues).
Licensed under [MIT](LICENSE).
