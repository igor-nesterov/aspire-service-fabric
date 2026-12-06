# FabricLift

See your local Windows Service Fabric cluster and node health in the Aspire
dashboard without redeploying your apps or changing the cluster. FabricLift is
a local development tool; Service Fabric still runs and places your services.

**Lifecycle candidate:** [`ServiceFabric.Aspire.Hosting` `0.1.0-alpha.3`](src/ServiceFabric.Aspire.Hosting/ServiceFabric.Aspire.Hosting.csproj)
for [.NET 10](global.json) and [Aspire 17.0.1](Directory.Packages.props).
The earlier public `0.1.0-alpha.2` package does not support overwrite. The
live lifecycle checks below used a locally packed `0.1.0-alpha.3` candidate,
not a published package. Run the sample from source or pack a local candidate
as shown below.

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
Service Fabric. Declaring `guest` in this mode does not deploy it.

**No cluster?** [Generate a bundle offline](samples/README.md) with the pinned
runtime and SDK installed, or pack the library without starting a cluster:

```powershell
dotnet pack .\src\ServiceFabric.Aspire.Hosting\ServiceFabric.Aspire.Hosting.csproj -c Release -o .\artifacts\lifecycle-candidate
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

The resource list and Relationships card show `fabric-node-1 | Stateful`,
`fabric-node-2 | StatelessApi`, `fabric-node-3 | StatelessApi`, and
`fabric-node-4 | StatelessWorker`. Sidebar icons follow declaration order:
`Server` for Stateful, `Database` for both StatelessApi nodes, and `Cloud` for
StatelessWorker in this example. Native names (`_Node_0`, `_Node_1`, ...) do not
change; neither does Aspire's assignment of graph-dot colors by resource name.

## Choose what FabricLift may do

| `FabricLift__Mode` | [AppHost API](src/ServiceFabric.Aspire.Hosting/ServiceFabricHostingExtensions.cs) | Effect |
| --- | --- | --- |
| `observe` (default) | `AddServiceFabricCluster(name, params ServiceFabricNodeType[] nodeTypes)` with no mode opt-in | Read health and topology only. |
| `bundle` | `GenerateConfigurationBundle(workRoot, dataRoot, logRoot)` | Generate and validate configuration; show bundle path and manifest pin in Aspire. No cluster start or deployment. |
| `fresh` | `UseDedicatedCluster(workRoot, dataRoot, logRoot)` | Provision on a clean, disposable, dedicated Windows host as administrator; deploy only after readiness. |
| `existing` | `UseExistingCluster(manifestSha256)` | Allow deployment only to a running FabricLift cluster with matching topology and a known 64-hex manifest SHA-256 pin. Don't provision or adopt. |

Use distinct, nonoverlapping short absolute local paths for the three roots.
See [sample settings](samples/README.md) for environment variable names. Default
observation is read-only. Use a disposable dedicated host for provisioning or
reset; if you lack one, stay in `observe`.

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

### Dedicated reset is explicit and destructive

`UseDedicatedCluster(...)` is required for
[`.Overwrite(bool force = false)`](src/ServiceFabric.Aspire.Hosting/ServiceFabricDedicatedExtensions.cs).
Start AppHost as administrator on a clean, disposable Windows host with the
pinned runtime and SDK. Use a protected NTFS parent; native data and logs go
under `<dataRoot>\<generationId>` and `<logRoot>\<generationId>`, not directly in
the bases. See [operator setup, path limits, and recovery notes](samples/README.md#prepare-a-dedicated-host).
Manual clusters and previous `0.1.0-alpha.2` clusters are not adopted or migrated.

| Dedicated cluster policy | Matching effective configuration | Different effective configuration |
|---|---|---|
| No `Overwrite()` | Reuse and deploy | Stop with a mismatch; leave cluster untouched |
| `.Overwrite()` | Reuse and deploy | Recreate the owned cluster and deploy |
| `.Overwrite(force: true)` | Recreate and deploy | Recreate and deploy |

All three can provision on a clean, unconfigured host. Pass `force: true`
explicitly for one run to recreate an identical topology; don't leave it in
AppHost. Health changes, observation, and application-only changes or collisions
never trigger reset. Even force requires a healthy, proven dedicated generation;
foreign applications or unowned registrations block reset instead of being removed.

**Reset can permanently delete the old native data root and deployed app data**
even without `-DeleteLog`. Logs stay at their original paths if native removal
leaves them. FabricLift does not back up or archive anything. Keep required
data off the host. A failure after stop or native reconfiguration can leave
partial state; don't retry or bypass ownership checks.

Cluster, node, and application dashboard rows are synthetic Aspire labels for
external Service Fabric observations, not native Aspire processes. Their icons
identify those synthetic resource views only; they do not grant lifecycle
control, ownership, or reset authority.

## What has run

- **Rendered dashboard:** On a live five-node cluster (1 Stateful, 2 StatelessApi,
  2 StatelessWorker), all five sidebar labels showed the native type. Same-type
  nodes shared an icon, the three types had distinct icons, and each node link
  in the cluster's Relationships card opened the corresponding detail page.
- **Live observation:** A locally packed NuGet consumer ran an authenticated
  Aspire dashboard. Aspire reported the cluster and all four nodes `Running`;
  native checks found all four `Up`/`Ok`, including both `StatelessApi` nodes,
  with cluster and UOS health `Ok`. App and type inventories were unchanged.
- **Live dedicated lifecycle:** One AppHost launch from a locally packed
  `0.1.0-alpha.3` candidate provisioned a clean native 1/2/1 cluster and deployed
  two apps without manual bootstrap. All nodes were `Up`/`Ok`; cluster and UOS
  health were `Ok`. The committed Counter kept its GUID and native partition
  while its value advanced across restarts, matching `.Overwrite()`, and adding
  a third distinct app. A wrong worker count without overwrite was refused and
  left the cluster intact.
- **Live resets:** Explicit force recreated the same 1/2/1 topology with a new
  Counter GUID and native partition and all three apps ready. Conditional
  `.Overwrite()` then changed the topology to 1/2/2 (five nodes), with a new
  manifest, a new persisted Counter generation, and all three apps ready.
- **Release gate:** These live results preceded the final check of the formatted,
  stricter release artifact. PR CI runs [portable tests only](.github/workflows/ci.yml);
  it does not run native provisioning. These checks did not publish a package.
- **SDK validation only:** A 24-node configuration and the staged guest package
  with the API placement override passed offline validation. No guest was
  activated in that check; live 24-node operation was not tested.

## Release and license

Use the [integration guide](tests/FabricLift.Integration.AppHost/README.md) to
check a packed candidate. Before manually dispatching [Publish to NuGet](.github/workflows/release.yml),
protect `main` and `v*` tags (tags must match the package version), require
review on the `nuget` environment, and set `NUGET_USER` to the policy creator.
The package owner must configure NuGet Trusted Publishing for this workflow
and environment, allowing the first package publish. Use OIDC, not a stored API key.

Licensed under [MIT](LICENSE).
