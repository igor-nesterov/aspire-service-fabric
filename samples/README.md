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
