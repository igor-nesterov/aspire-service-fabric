# FabricLift native integration

Run from repository root in PowerShell 7.4+ on Windows. Install .NET 10, the
Aspire 17 CLI bundle (`$HOME/.aspire/bundle`), and matching native Service Fabric
runtime/SDK (11.3.365.1 / 8.3.365.1). The runner needs access to nuget.org for
dependencies; no developer cache or profile setup is needed. It restores the
candidate from a private local feed into a new packages directory per run,
without reading or modifying the global packages cache.

```powershell
dotnet build src/ServiceFabric.Aspire.Hosting/ServiceFabric.Aspire.Hosting.csproj -c Release
dotnet pack src/ServiceFabric.Aspire.Hosting/ServiceFabric.Aspire.Hosting.csproj -c Release --no-build -o artifacts/lifecycle-candidate
```

By default the runner tests
`artifacts/lifecycle-candidate/ServiceFabric.Aspire.Hosting.0.1.0-alpha.3.nupkg`.
Use `-PackagePath` for another copy of that package and optionally
`-PackageSha256` with an independently recorded digest to pin an exact build.
Without a pin, the runner reports the staged candidate's SHA-256 but does not
establish provenance. In either case it checks NuGet's SHA-512 against the
candidate and verifies the restored and runtime DLLs against the archive.
This runner uses the supplied local `0.1.0-alpha.3` package, not a published
copy. The earlier public `0.1.0-alpha.2` package does not support overwrite.

```powershell
# Read-only: existing local native cluster must have exactly the 1/2/1 topology.
pwsh -NoProfile -File tests/Invoke-FabricLiftIntegration.ps1

# No AppHost or cluster operations: build consumer and SDK-validate guest package.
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
nodes. It stages the sample guest, overrides `GuestPlacement` to
`NodeTypeName == StatelessApi`, and checks actual registered type, app, service,
and a Ready/Ok instance on one eligible node. It restarts only the AppHost with
the same fresh roots, not with `existing` mode. It compares manifest/ownership
and deployment digests, physical roots and generation ID, app/partition
identity, and node inventory. Each run
checks Aspire placement against native placement on an eligible API node;
the instance may move between eligible nodes on restart.

The runner retains build artifacts under `artifacts/fabriclift-integration/`
and never removes cluster state. Fresh retains its dedicated cluster and app
even on failure. Do not upload local bootstrap or manifest files.

## Separate live lifecycle checks

The Fresh runner deploys one guest and checks reuse. It does not exercise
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
