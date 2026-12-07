<h1 align="center">FabricLift</h1>

<p align="center"><strong>Your Service Fabric cluster, in the Aspire dashboard.</strong></p>

<p align="center">
  <a href="https://www.nuget.org/packages/ServiceFabric.Aspire.Hosting/17.0.1-preview.2">NuGet package</a> &middot;
  <a href="#quickstart">Quickstart</a> &middot;
  <a href="#deploy-your-projects">Deploy your projects</a> &middot;
  <a href="./samples/README.md">Sample AppHost</a>
</p>

Developing against a local Windows Service Fabric cluster? FabricLift shows its
nodes, application health, and replica placement alongside the other resources in
your Aspire AppHost. Service Fabric still runs your services and decides where
they go. Start by observing the cluster you already have, or let AppHost build
your `.sfproj` projects and deploy them to a dedicated development cluster.

![Aspire dashboard showing five Service Fabric nodes and three healthy applications: Counter, Extra, and Heartbeat](./docs/images/aspire-dashboard.png)

*A five-node local cluster. Select a registered application and open **Placement**
to see which nodes host its replicas.*

## Quickstart

Start with a **.NET 10 AppHost using Aspire 17.0.1**, a running local cluster
at `127.0.0.1:19000`, and the Service Fabric management cmdlets available in
Windows PowerShell 5.1. From the AppHost directory, install the preview:

```powershell
dotnet add package ServiceFabric.Aspire.Hosting --version 17.0.1-preview.2
```

In `Program.cs`, describe your **existing** node types and counts. For example,
this cluster has one `Worker` node:

```csharp
using Aspire.Hosting;
using ServiceFabric.Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);
var cluster = builder.AddServiceFabricCluster("fabric", new ServiceFabricNodeType("Worker", 1));

builder.Build().Run();
```

Run `dotnet run`, open the dashboard URL it prints, and select `fabric` or a node
to inspect its health. **This is read-only:** starting the AppHost does not
create a cluster, build application projects, or deploy anything.

## What you can do

| Goal | How FabricLift helps |
| --- | --- |
| Inspect a running cluster | See native cluster and node health, distinguish node types by label and icon, and inspect placement for registered applications. |
| Design a local topology | Define 1-8 node types with 1-3 nodes each. Use `GenerateConfigurationBundle(...)` to generate the configuration offline. |
| Deploy your existing applications | Register one or more `.sfproj` projects, or pass a prebuilt package directory or `.sfpkg` to `AddServiceFabricApplication`. |
| Target a known cluster | `UseExistingCluster(manifestSha256)` deploys to a compatible existing FabricLift cluster only when its manifest matches the supplied pin. |
| Create a dedicated dev cluster | `UseDedicatedCluster(...)` creates the cluster or reuses a matching one. You choose whether configuration changes may trigger recreation. |

## Deploy your projects

On a **disposable Windows development host**, follow the [dedicated host setup](./samples/README.md#prepare-a-dedicated-host)
first. It covers the supported Service Fabric runtime (**11.3.365.1**), SDK
(**8.3.365.1**), and how to prepare a folder for the cluster. The guide uses
`C:\FL`; you can choose another short, new folder on a fixed local NTFS drive.
Reserve it for this cluster, keep your source code and existing data elsewhere,
and use the same three paths on later runs. Observe mode needs none of them.

Start AppHost as Administrator (no automatic prompt by default). Add this
**before** `builder.Build().Run()`:

```csharp
cluster.UseDedicatedCluster(
    workRoot: @"C:\FL\Work", // FabricLift's generated configuration and deployment records
    dataRoot: @"C:\FL\Data", // Service Fabric's cluster and application state
    logRoot:  @"C:\FL\Log"); // Service Fabric's diagnostic logs

cluster.AddServiceFabricProject(
    "guest", "fabric:/FabricLiftGuest",
    "../FabricLift.GuestApp/FabricLift.GuestApp.sfproj");

cluster.AddServiceFabricProject(
    "second", "fabric:/FabricLiftSecond",
    "../FabricLift.SecondApp/FabricLift.SecondApp.sfproj");
```

These are the two projects in the [working sample](./samples/FabricLift.AppHost/Program.cs).
Their manifests request a `Worker` node by default; pass a dictionary of
application parameters to override placement. Project paths resolve from the
AppHost directory, not the shell's working directory.

FabricLift runs Microsoft's `Package` target in `Release` by default, writing to
private output rather than overwriting your project's package folder. If either
project fails to build or either package fails native validation, **the cluster
is left unchanged**. Use trusted projects: MSBuild runs their targets with the
AppHost user's permissions.

### Dedicated AppHost elevation

`UseDedicatedCluster(...)` requires an elevated AppHost even for reuse. An
unelevated default run reports failed resources in the dashboard without
building packages or changing the cluster. The default policy is
`RequireElevatedAppHost`; no extra call is needed. To opt into a Windows
UAC prompt instead, add this after `UseDedicatedCluster(...)`:

```csharp
cluster.WithElevation(ServiceFabricElevationMode.PromptForAppHost);
```

For opt-in prompting, use a clean, interactive Windows terminal with no
custom environment or redirection. From the build output directory on fixed
local NTFS (use the same path casing), launch the unbundled AppHost EXE directly, passing only
`--fabriclift-standalone=true`. Keep the sibling DLL, `.deps.json`,
`.runtimeconfig.json` and original project in place. Use installed `cmd.exe`,
Windows PowerShell or PowerShell 7. Network, redirected, symlink/junction and
download-marked build paths are not supported.

UAC approval starts a **new, entirely elevated AppHost**; the original stops
before hosted services enter `StartAsync` and can exit with a nonzero code
even after a successful handoff. AppHost setup, Aspire pre-start hooks and
other `StartingAsync` callbacks can run in both processes. Trust the AppHost,
its dependencies, projects, and local configuration. Approval does not prove
readiness: check the new process output. There is no debugger handoff. For F5, `dotnet run`, `dotnet
watch`, or `aspire run`, use the manual policy and launch from an elevated
terminal or debugger. Observe, existing, bundle, and manifest modes never prompt.

### Reuse or recreate?

If no cluster exists, dedicated mode creates one. If a FabricLift-owned cluster
already exists, the policy applies to the **cluster configuration**, not application changes:

| Dedicated mode | Configuration matches | Configuration changed |
| --- | --- | --- |
| `UseDedicatedCluster(...)` | Reuse | Refuse; leave the cluster unchanged |
| Add `.Overwrite()` | Reuse | Recreate |
| Add `.Overwrite(force: true)` | Recreate | Recreate |

> **Recreation can permanently erase application state.** FabricLift will not
> adopt an unowned cluster; foreign applications block a reset. Remove `force: true`
> after the intended run. Stopping AppHost leaves the cluster and its apps in place.

## What has run

The dashboard image is from a live run: Counter, Extra, and Heartbeat on one
stateful node, two API nodes, and two worker nodes. Separately, an independent
AppHost restored a local build of `17.0.1-preview.2`, built both sample `.sfproj` files,
and validated both packages with the native SDK. That check did **not** deploy
the two sample apps. See the [integration guide](./tests/FabricLift.Integration.AppHost/README.md)
for the distinction between package validation and live deployment.

[Sample and host setup](./samples/README.md) &middot;
[Report an issue](https://github.com/igor-nesterov/aspire-service-fabric/issues) &middot;
[MIT license](./LICENSE)
