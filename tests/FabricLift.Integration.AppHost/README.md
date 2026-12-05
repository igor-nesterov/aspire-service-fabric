# FabricLift native integration

Run from repository root in PowerShell 7.4+ on Windows. Install .NET 10, the
Aspire 17 CLI bundle (`$HOME/.aspire/bundle`), and matching native Service Fabric
runtime/SDK (11.3.365.1 / 8.3.365.1). The runner needs access to nuget.org for
dependencies; no developer cache or profile setup is needed. It restores the
candidate from a private local feed into a new packages directory per run,
without reading or modifying the global packages cache.

```powershell
dotnet build src/ServiceFabric.Aspire.Hosting/ServiceFabric.Aspire.Hosting.csproj -c Release
dotnet pack src/ServiceFabric.Aspire.Hosting/ServiceFabric.Aspire.Hosting.csproj -c Release --no-build -o artifacts/packages
```

By default the runner tests
`artifacts/packages/ServiceFabric.Aspire.Hosting.0.1.0-alpha.2.nupkg`.
Use `-PackagePath` for another copy of that package and optionally
`-PackageSha256` with an independently recorded digest to pin an exact build.
Without a pin, the runner reports the staged candidate's SHA-256 but does not
establish provenance. In either case it checks NuGet's SHA-512 against the
candidate and verifies the restored and runtime DLLs against the archive.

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
local root whose parent exists. Do not run against any existing cluster,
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
and deployment digests, app/partition identity, and node inventory. Each run
checks Aspire placement against native placement on an eligible API node;
the instance may move between eligible nodes on restart.

The runner retains build artifacts under `artifacts/fabriclift-integration/`
and never removes cluster state. Fresh retains its dedicated cluster and app
even on failure. Do not upload local bootstrap or manifest files.
