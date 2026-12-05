# FabricLift

See your local Windows Service Fabric cluster and node health in the Aspire
dashboard without redeploying your apps or changing the cluster. FabricLift is
a local development tool; Service Fabric still runs and places your services.

**First source alpha:** [`ServiceFabric.Aspire.Hosting` `0.1.0-alpha.2`](src/ServiceFabric.Aspire.Hosting/ServiceFabric.Aspire.Hosting.csproj)
for [.NET 10](global.json) and [Aspire 17.0.1](Directory.Packages.props).
Unpublished on NuGet.org; run the sample from source or pack it locally.

## First run: observe your existing cluster

Use Windows with the .NET 10 SDK, a trusted ASP.NET Core development certificate,
and Windows PowerShell 5.1 with policy permitting local scripts. Observation
needs a running local Service Fabric cluster and its management cmdlets.
For native bundle generation, provisioning, and deployment, install Service
Fabric runtime **11.3.365.1** and SDK **8.3.365.1**.

From the repository root in Windows PowerShell:

```powershell
dotnet dev-certs https --trust
$env:FabricLift__Mode = 'observe'
dotnet run --project .\samples\FabricLift.AppHost
```

Open the dashboard URL printed by AppHost. Look for `fabric`, its node rows,
and cluster and Upgrade Orchestration Service (UOS) health. The sample expects
**one `Worker` node** at `127.0.0.1:19000`; for a different topology, change the
type names and counts in [the sample's cluster declaration](samples/FabricLift.AppHost/Program.cs)
to match your cluster. A mismatch is reported in Aspire, not fixed by changing
Service Fabric. The `guest` row stays `Waiting`: nothing is provisioned or deployed.

**No cluster?** [Generate a bundle offline](samples/README.md) with the pinned
runtime and SDK installed, or pack the library without starting a cluster:

```powershell
dotnet pack .\src\ServiceFabric.Aspire.Hosting\ServiceFabric.Aspire.Hosting.csproj -c Release -o .\artifacts\packages
```

## Describe your topology in AppHost

With `using ServiceFabric.Aspire.Hosting;`, use this in place of the sample's
cluster and guest declarations. Keep its mode switch for the opt-in modes below.

```csharp
var cluster = builder.AddServiceFabricCluster("fabric",
    new ServiceFabricNodeType("Stateful", 1),
    new ServiceFabricNodeType("StatelessApi", 2),
    new ServiceFabricNodeType("StatelessWorker", 1));

cluster.AddServiceFabricApplication("guest", "fabric:/FabricLiftGuest",
    Path.Combine(AppContext.BaseDirectory, "GuestPackage"),
    new Dictionary<string, string> { ["GuestPlacement"] = "NodeTypeName == StatelessApi" });
```

This declaration only observes unless you opt in. If deployed, the
[sample guest manifest](samples/FabricLift.AppHost/GuestPackage/ApplicationManifest.xml)
requests **one instance total** on either eligible `StatelessApi` node, not two
instances. One AppHost supports one cluster with 1-8 native node types (unique
ignoring case) and 1-3 logical nodes per type. They share one host: no HA.

## Choose what FabricLift may do

| `FabricLift__Mode` | [AppHost API](src/ServiceFabric.Aspire.Hosting/ServiceFabricHostingExtensions.cs) | Effect |
| --- | --- | --- |
| `observe` (default) | `AddServiceFabricCluster(name, params ServiceFabricNodeType[] nodeTypes)` with no mode opt-in | Read health and topology only. |
| `bundle` | `GenerateConfigurationBundle(workRoot, dataRoot, logRoot)` | Generate and validate configuration; show bundle path and manifest pin in Aspire. No cluster start or deployment. |
| `fresh` | `UseDedicatedCluster(workRoot, dataRoot, logRoot)` | Provision on a clean, disposable, dedicated Windows host as administrator; deploy only after readiness. |
| `existing` | `UseExistingCluster(manifestSha256)` | Allow deployment only to a running FabricLift cluster with matching topology and a known 64-hex manifest SHA-256 pin. Don't provision or adopt. |

Use distinct, nonoverlapping absolute local directories for the three roots.
See [sample settings](samples/README.md) for environment variable names and
deployment record locations. If you lack a dedicated host, leave your cluster
unchanged in `observe`.

The generated cluster uses unsecured loopback addresses; loopback is not proof
of listener isolation. Use an isolated machine. The HTTP gateway and reverse
proxy are off, so use Aspire or native Service Fabric PowerShell over TCP at
`127.0.0.1:19000`, not Service Fabric Explorer.

Stopping AppHost leaves Service Fabric, deployments, image-store content, and
data in place. Fresh reuse requires matching completed ownership and a healthy
cluster. Deployment reuse verifies completed records against the live app,
package, and parameters. A cluster pin alone does not prove app ownership.
Mismatches, interrupted operations, and unowned registrations fail closed:
no adoption, destructive upgrades, automatic repair, or teardown.

## What has run

- **Live observation:** A locally packed NuGet consumer ran an authenticated
  Aspire dashboard. Aspire reported the cluster and all four nodes `Running`;
  native checks found all four `Up`/`Ok`, including both `StatelessApi` nodes,
  with cluster and UOS health `Ok`. App and type inventories were unchanged.
- **SDK validation only:** A 24-node configuration and the staged guest package
  with the API placement override passed offline validation. No guest was
  activated. Clean-host provisioning, live guest activation and placement,
  rerun reuse, and live 24-node operation remain unverified.

## Release and license

Use the [integration guide](tests/FabricLift.Integration.AppHost/README.md) to
check a packed candidate. Before manually dispatching [Publish to NuGet](.github/workflows/release.yml),
protect `main` and `v*` tags (tags must match the package version), require
review on the `nuget` environment, and set `NUGET_USER` to the policy creator.
The package owner must configure NuGet Trusted Publishing for this workflow
and environment, allowing the first package publish. Use OIDC, not a stored API key.

Licensed under [MIT](LICENSE).
