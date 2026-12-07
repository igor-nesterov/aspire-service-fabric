# Standalone AppHost elevation smoke fixture

Build only during offline verification. Not part of the solution or an automated
test run. From the repository root:

```powershell
dotnet build .\tests\FabricLift.ElevationSmoke.AppHost\FabricLift.ElevationSmoke.AppHost.csproj -c Release
```

Only for a separately approved live check on a disposable Windows desktop:
use a clean, non-elevated Windows PowerShell (`powershell.exe -NoProfile`),
with UAC enabled and a split administrator account. Keep the project and
unbundled outputs on local fixed NTFS, with no reparse points or download
marks in their paths. From the built output directory run only
`.\FabricLift.ElevationSmoke.AppHost.exe --fabriclift-standalone=true`.

- Decline consent: the original reports Windows cancellation and exits `1`.
- Approve in a separate run: the original reports a replacement was created
  and exits `1`. Verify `Administrator=True` in the replacement console,
  then press a key there to exit `0`. The parent cannot prove elevation.

The medium-token fixture runs only the production pre-start gate; it never
builds or starts the Aspire host. The elevated fixture prints its effective
token status and exits without initializing Aspire. Neither touches Service
Fabric or needs an installation.
