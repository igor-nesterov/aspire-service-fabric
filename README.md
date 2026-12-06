# FabricLift

**Provision real local Service Fabric clusters and deploy your existing apps from Aspire.**

Define your Windows cluster topology in AppHost and see where Service Fabric
places your replicas. Observation is read-only by default; cluster creation
and app deployment are explicit opt-ins.

## What works

- Define 1-8 native node types with 1-3 nodes per type.
- Generate an offline configuration bundle without starting a cluster.
- Create a native cluster on a dedicated host or reuse a matching FabricLift-owned cluster.
- Build and deploy multiple `.sfproj` apps from one AppHost, or deploy prebuilt
  package directories and `.sfpkg` archives. Service Fabric places each app
  according to its manifest and parameter overrides.
- See native health and actual app placement in Aspire, with node-type labels and icons.
- Recreate on config drift with `.Overwrite()`, or reset a match with `.Overwrite(force: true)`.

## Observe your cluster from AppHost

On Windows, start with an existing .NET 10 / Aspire 17 AppHost and a running
local Service Fabric cluster at `127.0.0.1:19000`. You'll need the Service
Fabric management cmdlets and Windows PowerShell 5.1 with local scripts allowed.
FabricLift `17.0.1-preview.2` targets Aspire `17.0.1`. The `preview.2` suffix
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

## Create a cluster and deploy two apps

Use repository source to try these features if your installed package lacks them.
On a disposable, dedicated Windows development host, install Service Fabric
runtime **11.3.365.1** and SDK **8.3.365.1**. Use elevated 64-bit Windows
PowerShell 5.1 and prepare `C:\FL` per the [dedicated host guide](samples/README.md#prepare-a-dedicated-host).

Restore normal NuGet project dependencies and build the SDK-style sample:

```powershell
dotnet restore .\FabricLift.slnx
dotnet build .\FabricLift.slnx -c Release
```

The sample's two genuine Service Fabric application projects use the official
`Microsoft.VisualStudio.Azure.Fabric.MSBuild` `1.7.9` package. They contain
`ApplicationPackageRoot` trees and reference one SDK-style guest project whose
`PackageRoot` contains the Service Manifest. The NuGet-backed `.sfproj` producer
uses the Windows `dotnet` host's `msbuild` command. The application projects use
`Microsoft.NET.Sdk`, target `net10.0`, and explicitly import the official 1.7.9
application props and targets. This avoids requesting .NET Framework 4.7.2
reference assemblies for the `.sfproj` itself. A project that relies on
IDE-local **Service Fabric Tools** imports or uses a sibling `packages.config`
needs x64 Visual Studio/Build Tools MSBuild instead.

Keep application sources and generated packages outside `C:\FL`.

Register each application project before `builder.Build().Run()`. This example
uses the quickstart's node types: one app requests an API node, the other a worker.
Paths are relative to the AppHost directory.

```csharp
var workRoot = @"C:\FL\Work";
var dataRoot = @"C:\FL\Data";
var logRoot = @"C:\FL\Log";

cluster.UseDedicatedCluster(workRoot, dataRoot, logRoot).Overwrite();
cluster.AddServiceFabricProject(
    "guest",
    "fabric:/FabricLiftGuest",
    "../FabricLift.GuestApp/FabricLift.GuestApp.sfproj",
    new System.Collections.Generic.Dictionary<string, string> {
        ["GuestPlacement"] = "NodeTypeName == StatelessApi"
    }
);
cluster.AddServiceFabricProject(
    "second",
    "fabric:/FabricLiftSecond",
    "../FabricLift.SecondApp/FabricLift.SecondApp.sfproj",
    new System.Collections.Generic.Dictionary<string, string> {
        ["GuestPlacement"] = "NodeTypeName == StatelessWorker"
    }
);
```

`AddServiceFabricProject` packages once per unique project/configuration pair
using the official `Package` target and `Release` by default. FabricLift supplies
a fresh private `PackageLocation`; it neither reuses nor overwrites package
output selected by your project. Both sample `.sfproj` files use the official
1.7.9 NuGet props and targets with no custom copy, publish, or packaging target.

Registration trusts the project, manifests, package references, referenced
service projects, and all MSBuild custom tasks with the AppHost user's identity.
FabricLift does not sandbox them and cannot contain a custom tool that detaches
from MSBuild. The producer uses `dotnet.exe` in Program Files for the
NuGet-backed sample and the Visual Studio Installer's `vswhere.exe` for
desktop MSBuild. It picks the newest discovered x64 MSBuild that can resolve
the directly named Service Fabric Tools imports. A literal `v17.0` import
needs that exact path; `v18.0` tools do not substitute for it. A sibling
`packages.config` opts into desktop MSBuild and packages.config restore.
Discovery checks literal local paths, standard MSBuild extension/project
directories, and the installation's default `$(VisualStudioVersion)`.
It does not evaluate conditions, project-defined properties, overrides, or
indirect imports, and does not retry with a different runtime after a build fails.
If discovery cannot resolve your imports, use direct local imports, install
the matching tools, or build externally and use the prebuilt API.

Use `AddServiceFabricApplication` for a prebuilt package directory or `.sfpkg`.
It never runs project production. In a prebuilt-only run, native package
validation occurs at deployment, not before dedicated cluster preflight.
Native validation and explicit deployment use manifest defaults with the
AppHost's overrides applied. The `GuestPlacement` value must be supported by
native node-type properties. Application registration alone does not deploy.
In dedicated mode a prebuilt input may be under an ordinary work subdirectory,
but it must not overlap the data or log roots or contain or sit inside generated
work state (`FabricLiftBundles`, `FabricLiftGenerations`, `FabricLiftPackages`,
or `FabricLiftDeployments`). Do not use the work root itself as a package.

Project paths can be absolute or resolved from the AppHost directory. Passing a
`.sfproj` is permission to run its build and referenced publish targets with
that AppHost's identity. Inspect project and service manifests, package
references, referenced service projects, and their build files before use.
The Windows producer rejects unsafe command characters, trailing-dot/space
segments, partially rooted paths, and reparse components in the project or
owned output path. Keep `.sfproj` inputs outside dedicated work, data, and log
roots; FabricLift rejects project inputs there before any build.

Observe and bundle modes do not run the producer. In existing and fresh runs
that include a project, every build and offline native validation must pass
before cluster changes. Mixed prebuilt inputs are copied to private snapshots;
deployment verifies the archive or directory digest and the expanded tree
digest, then verifies the staged upload against that tree. Each run produces a
fresh project package; use distinct application type names for independent apps.
Offline tests exercise the sample's official NuGet-backed package targets and
pinned SDK validation. Legacy host selection is covered by discovery fixtures,
not by building against an installed legacy workload.

Run AppHost elevated. Once the cluster is ready, FabricLift deploys against
its manifest pin. Open **Placement** on `guest` and `second` to see which nodes
Service Fabric selected.

| Dedicated policy | No cluster | Owned config matches | Owned config differs |
| --- | --- | --- | --- |
| No overwrite | Create | Reuse | Refuse, no changes |
| `.Overwrite()` | Create | Reuse | Recreate |
| `.Overwrite(force: true)` | Create | Recreate | Recreate |

**Recreation can permanently erase app state.** Only verified FabricLift-owned
clusters qualify; no automatic adoption, and foreign apps block reset. Health
or app-only changes never trigger reset. Force requests recreation on every
invocation; remove it after the intended run. Stopping AppHost leaves the cluster
and apps in place. A project producer does not change the existing limits: FabricLift
does not adopt foreign clusters, migrate state, roll back app data, or package
applications on read-only observation paths.

Questions or bugs? [Open an issue](https://github.com/igor-nesterov/aspire-service-fabric/issues).
Licensed under [MIT](LICENSE).
