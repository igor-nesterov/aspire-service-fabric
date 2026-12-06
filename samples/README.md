# FabricLift guest sample

On Windows with .NET 10, Aspire 17, a trusted ASP.NET Core development certificate, Windows
PowerShell 5.1 with policy permitting local scripts, and a local Service Fabric installation:

```powershell
dotnet build .\FabricLift.slnx
dotnet run --project .\samples\FabricLift.AppHost
```

Default mode observes `127.0.0.1:19000`. It neither provisions nor deploys.
AppHost's build stages `GuestPackage` in its output directory. Service Fabric,
not Aspire, launches `FabricLift.Guest.exe` as a stateless guest executable.
The package requests one instance with `GuestPlacement=NodeTypeName == Worker`.
The guest needs the .NET 10 runtime on its Service Fabric machine.

Set `FabricLift__Mode` explicitly for operator actions:

| Mode | Other required settings | Behavior |
| --- | --- | --- |
| `bundle` | `FabricLift__WorkRoot`, `FabricLift__DataRoot`, `FabricLift__LogRoot` | Generate cluster configuration without provisioning or deploying. |
| `existing` | `FabricLift__ManifestSha256` | Observe the expected cluster; deploy only against the supplied SHA-256 manifest pin. |
| `fresh` | `FabricLift__WorkRoot`, `FabricLift__DataRoot`, `FabricLift__LogRoot` | On a dedicated machine, provision; deploy only after readiness using the returned pin. |

Existing mode reads the active data and log roots from the local installation and stores
deployment markers under `%LOCALAPPDATA%\FabricLift\<manifest-pin>`. It requires a pinned
FabricLift cluster with its local file image store. Interrupted deployments fail closed;
FabricLift does not adopt existing registrations or remove image store content.

Use distinct absolute directories dedicated to this cluster. Never select
`fresh` on a machine with a cluster or data you need to keep. Stopping AppHost
stops observation; it does not remove the cluster or deployed application.

For a proven dedicated generation, add `.Overwrite()` after
`UseDedicatedCluster(...)` in AppHost to permit a machine-wide reset only when
effective cluster configuration changes. A match reuses the cluster.
`.Overwrite(force: true)` also recreates matching configuration whenever
explicitly passed; remove it after the intended run. Manual clusters,
clusters without proven FabricLift ownership, and foreign registrations are not
adopted. Foreign apps block reset rather than being removed.

Native uninstall can permanently delete the old data root and app data even
without `-DeleteLog`. Logs stay at their original paths if native uninstall
leaves them. No backup, archive, or recoverability guarantee. Keep needed
data off the disposable host.

Without overwrite, a match reuses the cluster and drift fails unchanged.
Application-only changes, application or type collisions, and health changes
never trigger reset. See [live results](../README.md#what-has-run) and the
[separate reset checks](../tests/FabricLift.Integration.AppHost/README.md#separate-live-lifecycle-checks).

## Prepare a dedicated host

Use an **elevated 64-bit Windows PowerShell 5.1** on a clean, isolated host.
Create a new protected parent on fixed local NTFS before selecting `fresh`.
Example from the repository root for a standard Windows `C:\` ACL (do not
reuse an existing parent). Keep the checkout and app packages outside this parent:

```powershell
$parent = 'C:\FL'
if (Test-Path -LiteralPath $parent) { throw 'Choose a new protected parent.' }
$acl = [Security.AccessControl.DirectorySecurity]::new()
$acl.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)')
[void][IO.Directory]::CreateDirectory($parent, $acl)
icacls.exe $parent
$env:FabricLift__Mode = 'fresh'
$env:FabricLift__WorkRoot = Join-Path $parent 'Work'
$env:FabricLift__DataRoot = Join-Path $parent 'Data'
$env:FabricLift__LogRoot = Join-Path $parent 'Log'
dotnet run --project .\samples\FabricLift.AppHost\FabricLift.AppHost.csproj
```

Parent and children must be real, canonical drive paths,
not 8.3/SUBST aliases, UNC paths, reparse points, or names with trailing dots
or spaces. The pinned Service Fabric generator accepts interior spaces;
short, plain names are recommended. Count the drive and all separators: `Data` and `Log` bases
must each be at most **47 characters**. The `\` plus 32-character ID gives
physical roots of up to **80 characters**. SF 11.3.365.1 `ValidateModel`
enforces 80 for `FabricDataRoot`; FabricLift uses the same budget for logs.
Keep `Work` and package paths short too: work adds up to 170 characters for
receipt commits, before considering package-specific paths in staging.

Example grants inheritable full control only to `BUILTIN\Administrators` and
`SYSTEM` and makes Administrators the owner. FabricLift also accepts
TrustedInstaller as a trusted principal. Ordinary users must not be able to
write managed directories or delete, replace, or change ACLs on any ancestor.
Permission to create an unrelated sibling at the volume root is not permission
to replace a protected parent. Avoid profile or temporary directories; do not
change system-wide ACLs just to pass preflight.
Do not grant `LOCAL SERVICE` or `NETWORK SERVICE` write access on the parent,
bases, work directory, or machine ownership records. Physical data and log
generation directories can retain Service Fabric's inherited service-account
ACLs for native runtime work; the parent, bases, and work and machine ownership
records remain protected. Before uninstall, FabricLift rejects foreign active
handles on node state being removed. Service Fabric's own local configuration
query may retain its read-only directory watcher.

Leave the three values unchanged between runs. Each attempt uses a separate
32-character generation ID. With the example bases above, the layout is:

```text
C:\FL\Data\<generationId>\                                            Native FabricDataRoot
C:\FL\Data\<generationId>\ImageStoreShare                             Native file image store
C:\FL\Log\<generationId>\                                             Native FabricLogRoot
C:\FL\Work\FabricLiftGenerations\<generationId>\Bundle\ClusterManifest.xml
C:\FL\Work\FabricLiftGenerations\<generationId>\Deployments\<application-name-sha256>.json
```

The deployment receipt must match its native registration and application
instance; a dedicated deploy or owned observation cannot omit the generation ID.
To locate the active native paths and query the pinned endpoint from the CLI:

```powershell
Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Service Fabric' |
    Select-Object FabricDataRoot, FabricLogRoot
Import-Module ServiceFabric
Connect-ServiceFabricCluster -ConnectionEndpoint '127.0.0.1:19000'
Get-ServiceFabricNode
```

On successful replacement, raw `fresh` JSON reports the new `generationId`
and a `retirement` object with the old `generationId`, `dataPath`, `logPath`,
and `nativeRemovalConfirmed: true`. Old paths may no longer exist. Initial
provisioning and reuse return `retirement: null`. The stored
`retirementEligibleAtCompletion` flag describes the filesystem check at
completion, not current ownership, port clearance, inventory, or quiescence.

Preflight can stage unused generation directories without changing the active
cluster. Failure after stopping the host or changing native configuration can
leave partial state; FabricLift does not retry automatically. Inspect the
reported phase and native state or replace the disposable host. Do not edit
ownership records to bypass recovery.

Aspire's cluster, node, and application labels and icons are synthetic views of
external Service Fabric state. They do not represent a process Aspire owns, nor
authorize FabricLift provisioning or reset operations.
