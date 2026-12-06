# FabricLift native integration

Run from repository root in PowerShell 7.4+ on Windows. Install .NET 10 and
matching native Service Fabric runtime/SDK (11.3.365.1 / 8.3.365.1). Observe
and Fresh also require the Aspire 17 CLI bundle (`$HOME/.aspire/bundle`).
The runner needs access to nuget.org for dependencies; no developer cache or profile setup is needed. It
restores the candidate from a private local feed into a new packages directory
per run, without reading or modifying the global packages cache. The sample
`.sfproj` restore independently resolves
`Microsoft.VisualStudio.Azure.Fabric.MSBuild` `1.7.9` through normal NuGet
project restore.

```powershell
dotnet build src/ServiceFabric.Aspire.Hosting/ServiceFabric.Aspire.Hosting.csproj -c Release
dotnet pack src/ServiceFabric.Aspire.Hosting/ServiceFabric.Aspire.Hosting.csproj -c Release --no-build -o artifacts/lifecycle-candidate
```

By default the runner tests
`artifacts/lifecycle-candidate/ServiceFabric.Aspire.Hosting.17.0.1-preview.2.nupkg`.
Use `-PackagePath` for another copy of that package and optionally
`-PackageSha256` with an independently recorded digest to pin an exact build.
Without a pin, the runner reports the staged candidate's SHA-256 but does not
establish provenance. In either case it checks NuGet's SHA-512 against the
candidate and verifies the restored and runtime DLLs against the archive.
This runner consumes the supplied locally built `17.0.1-preview.2` package.
It does not validate the published NuGet copy, if one exists.

```powershell
# Read-only: existing local native cluster must have exactly the 1/2/1 topology.
pwsh -NoProfile -File tests/Invoke-FabricLiftIntegration.ps1

# No AppHost or cluster operations: build consumer, run official Package targets,
# and validate both packages with the installed SDK.
pwsh -NoProfile -File tests/Invoke-FabricLiftIntegration.ps1 -Mode BuildOnly
```

Observe checks the Aspire notification stream against native node queries and
checks unchanged native application/type inventory. Dashboard binds only to
loopback and keeps authentication enabled. Runner discards raw AppHost logs,
does not follow dashboard login redirects, and stops its process tree.

**Only on an independently verified, disposable, unconfigured Windows machine**,
from an elevated PowerShell. Confirm target hostname and choose a new absolute
local NTFS root (at most 42 characters) whose parent exists. The runner creates
the root with an Administrators/SYSTEM ACL. Do not run against any existing cluster,
including one created by a previous invocation:

```powershell
pwsh -NoProfile -File tests/Invoke-FabricLiftIntegration.ps1 -Mode Fresh `
    -DedicatedComputerName 'DISPOSABLE-SF-VM' `
    -DedicatedRoot 'C:\FabricLift-Integration'
```

Fresh lets the package provision 1 Stateful, 2 StatelessApi, and 1 StatelessWorker
nodes. The native integration consumer registers the two genuine `.sfproj`
applications through `AddServiceFabricProject`, overrides `GuestPlacement` for
the guest to `NodeTypeName == StatelessApi` and for the second app to
`NodeTypeName == StatelessWorker`, and checks both native registered types,
apps, exact `Guest` service names and `GuestType` service types, and Ready/Ok
instances on eligible nodes. The NuGet-backed producer uses
`dotnet msbuild` to call the official `Package` target with `-restore` and default
`configuration=Release`, and supplies a host-owned `PackageLocation`. The
SDK-hosted `.sfproj` targets `net10.0` and depends on the official NuGet package;
the referenced service remains a publishable modern SDK project with a real
`PackageRoot`. Native packaging is verified with a fresh `PackageLocation` that
contains spaces. Offline package validation runs
`Test-ServiceFabricApplicationPackage` in 64-bit Windows PowerShell 5.1 with each
`GuestPlacement` override; it does not require or connect to a cluster.

It restarts only the AppHost with the same fresh roots, not with `existing`
mode. It compares manifest/ownership and deployment digests, physical roots and
generation ID, app/partition identity, and node inventory. Each run checks
Aspire placement against native placement: the guest on an eligible API node,
the second app on the worker node. The guest instance may move between
eligible API nodes on restart. Each explicit app
deployment rerun repackages from source into newly owned output. Partial
producer output and old image-store content are not trusted for reuse.

Prebuilt-package integration is a separate contract:
`AddServiceFabricApplication` accepts an already produced and validated package
and performs no project/publish execution. `AddServiceFabricProject` is the
source-producer form and therefore trusts the `.sfproj`, referenced service,
manifests, package reference, and all build/publish hooks.

The runner retains build artifacts under `artifacts/fabriclift-integration/`
and never removes cluster state. Fresh retains its dedicated cluster and app
even on failure. Do not upload local bootstrap or manifest files.

## Separate live lifecycle checks

The Fresh runner deploys both sfproj applications and checks reuse. It does not exercise
overwrite or the multi-app Counter scenario. Observe checks notifications,
not browser rendering. [PR CI](../../.github/workflows/ci.yml) runs portable
tests only, not this native runner.

See [measured live results](../../README.md#what-has-run) for the separate
packed-candidate lifecycle pass. To repeat reset checks, use a protected,
disposable dedicated host and record the native manifest, Counter GUID and
partition, and app readiness before and after each step:

1. Launch once on a clean host with 1/2/1 and two apps. Check all nodes and
   UOS health and commit a Counter value.
2. Restart, use matching `.Overwrite()`, and add a third distinct app. Check
   that the Counter advances without changing GUID or partition.
3. Request a different worker count without overwrite. Verify refusal and
   unchanged cluster and app state.
4. Pass `.Overwrite(force: true)` once with the original topology. Verify a
   new Counter GUID and partition and all three apps ready.
5. Change to 1/2/2 with `.Overwrite()` and no force. Verify five nodes, a new
   manifest and persisted Counter generation, and all three apps ready.

Do not rehearse migration with this test. Unprotected or older generations
and foreign registrations are not adopted; health and app-only changes do not
trigger reset. Read the [dedicated operator notes](../../samples/README.md#prepare-a-dedicated-host)
before requesting either reset.
