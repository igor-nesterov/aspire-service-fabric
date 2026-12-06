#requires -Version 7.4
[CmdletBinding()]
param(
    [ValidateSet('Observe', 'Fresh', 'BuildOnly')] [string] $Mode = 'Observe',
    [string] $DedicatedComputerName,
    [string] $DedicatedRoot,
    [string] $PackagePath,
    [ValidatePattern('^[0-9A-Fa-f]{64}$')]
    [string] $PackageSha256,
    [ValidateRange(30, 2400)] [int] $TimeoutSeconds = 90
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Set-StrictMode -Version Latest
$repo = Split-Path $PSScriptRoot
$packageName = 'ServiceFabric.Aspire.Hosting.17.0.1-preview.1.nupkg'
if (-not $PackagePath) {
    $PackagePath = Join-Path $repo "artifacts/lifecycle-candidate/$packageName"
}
$appName = 'fabric:/FabricLiftGuest'
$serviceName = "$appName/Guest"
$registryKey = 'HKLM:/SOFTWARE/Microsoft/Service Fabric'
$module = Join-Path $env:ProgramFiles 'Microsoft Service Fabric/bin/Fabric/Fabric.Code/ServiceFabric.psd1'
$types = @('Stateful', 'StatelessApi', 'StatelessApi', 'StatelessWorker')

function Assert-FreshGuard {
    if (-not $DedicatedComputerName -or $DedicatedComputerName -ine [Environment]::MachineName) {
        throw 'Fresh requires explicit confirmation of this dedicated computer by name.'
    }
    if ($DedicatedRoot -notmatch '^[a-zA-Z]:\\') { throw 'Fresh requires a new absolute local root.' }
    $root = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($DedicatedRoot))
    if ($root -ine $DedicatedRoot -or $root -match '(?:[. ]|~[0-9]+)(?:\\|$)' -or $root.Length -gt 42) {
        throw 'Fresh requires an exact dedicated root of at most 42 characters (room for \data and the generation).'
    }
    if ($root -eq [IO.Path]::GetPathRoot($root) -or (Test-Path -LiteralPath $root)) {
        throw 'Fresh root must not exist; no prior test state is adopted.'
    }
    $ancestor = Split-Path $root
    if (-not (Test-Path -LiteralPath $ancestor -PathType Container)) {
        throw 'Fresh root parent must exist.'
    }
    while ($ancestor) {
        if ((Get-Item -LiteralPath $ancestor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Fresh root cannot traverse a reparse point.'
        }
        $ancestor = Split-Path $ancestor
    }
    $runtime = Get-ItemProperty -LiteralPath $registryKey
    foreach ($key in 'FabricDataRoot', 'FabricLogRoot') {
        if ($runtime.PSObject.Properties[$key]) {
            throw 'Fresh refused: Service Fabric runtime has registered cluster roots.'
        }
    }
    if ((Get-Service FabricHostSvc).Status -ne 'Stopped' -or
        (Get-Process -Name FabricHost,Fabric -ErrorAction SilentlyContinue)) {
        throw 'Fresh refused: Service Fabric service or node processes are active.'
    }
    if (Get-NetTCPConnection -State Listen | Where-Object LocalPort -EQ 19000) {
        throw 'Fresh refused: the native gateway port is occupied.'
    }
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Fresh requires an elevated operator.'
    }
    return $root
}

function Get-NativeInventory {
    $null = Connect-ServiceFabricCluster -ConnectionEndpoint 127.0.0.1:19000 -TimeoutSec 10
    [pscustomobject][ordered]@{
        apps = @(Get-ServiceFabricApplication -TimeoutSec 10 | Sort-Object ApplicationName | ForEach-Object {
            "$($_.ApplicationName)|$($_.ApplicationTypeName)|$($_.ApplicationTypeVersion)"
        })
        types = @(Get-ServiceFabricApplicationType -TimeoutSec 10 |
            Sort-Object ApplicationTypeName,ApplicationTypeVersion | ForEach-Object {
                "$($_.ApplicationTypeName)|$($_.ApplicationTypeVersion)"
            })
    }
}

function Get-NativeTopology {
    $nodes = @(Get-ServiceFabricNode -TimeoutSec 10 | Sort-Object NodeName)
    $clusterHealth = (Get-ServiceFabricClusterHealth -TimeoutSec 10).AggregatedHealthState.ToString()
    $uosHealth = (Get-ServiceFabricServiceHealth `
        -ServiceName fabric:/System/UpgradeOrchestrationService -TimeoutSec 10).AggregatedHealthState.ToString()
    if ($clusterHealth -ne 'Ok' -or $uosHealth -ne 'Ok' -or $nodes.Count -ne 4) {
        throw 'Native cluster/UOS or node count does not match expectations.'
    }
    foreach ($type in $types | Select-Object -Unique) {
        if (@($nodes | Where-Object NodeType -CEQ $type).Count -ne @($types -ceq $type).Count) {
            throw "Native node type count mismatch: $type."
        }
    }
    foreach ($node in $nodes) {
        if ($node.NodeStatus -ne 'Up' -or $node.HealthState -ne 'Ok') { throw 'Native node is not Up/Ok.' }
        [pscustomobject]@{ name = $node.NodeName; type = $node.NodeType; status = 'Up'; health = 'Ok' }
    }
}

function Invoke-LocalBuild([string[]] $Arguments) {
    $PSNativeCommandUseErrorActionPreference = $false
    & dotnet @Arguments 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) failed ($LASTEXITCODE)." }
}

function Get-PackageDllHash([string] $Path) {
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $entry = $archive.GetEntry('lib/net10.0/ServiceFabric.Aspire.Hosting.dll')
        if ($null -eq $entry) { throw 'Candidate package is missing its net10.0 assembly.' }
        $assembly = $entry.Open()
        try { return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($assembly)) }
        finally { $assembly.Dispose() }
    } finally { $archive.Dispose() }
}

function Get-LoopbackPorts {
    $listeners = @()
    try {
        foreach ($i in 1..3) {
            $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
            $listeners += $listener
            $listener.Start()
            $listener.LocalEndpoint.Port
        }
    } finally {
        $listeners | ForEach-Object { $_.Stop() }
    }
}

function Assert-Snapshots($Latest, $Nodes, [bool] $Fresh) {
    $cluster = $Latest['fabric']
    if ($cluster.kind -cne 'Service Fabric cluster' -or $cluster.properties['Cluster health'] -cne 'Ok' -or
        $cluster.properties['UOS health'] -cne 'Ok' -or $cluster.properties['Expected nodes'] -cne '4' -or
        $cluster.properties['Observed nodes'] -cne '4') { throw 'Aspire cluster properties mismatch.' }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    for ($i = 0; $i -lt 4; $i++) {
        $snapshot = $Latest["fabric-node-$($i + 1) | $($types[$i])"]
        $nodeName = [string] $snapshot.properties['Observed node']
        $match = @($Nodes | Where-Object { $_.name -ceq $nodeName -and $_.type -ceq $types[$i] })
        if ($snapshot.kind -cne 'Service Fabric node' -or $snapshot.properties['Health'] -cne 'Ok' -or
            $snapshot.properties['Node type'] -cne $types[$i] -or $match.Count -ne 1 -or -not $seen.Add($nodeName)) {
            throw 'Aspire node snapshot does not map uniquely to expected native node/type.'
        }
    }
    if ($Fresh) {
        $guest = $Latest['guest']
        if ($guest.kind -cne 'Service Fabric application' -or $guest.properties['Application'] -cne $appName -or
            $guest.properties['Health'] -cne 'Ok' -or $guest.properties['Ready replicas'] -cne '1' -or
            $guest.properties['Placed replicas'] -cne '1') { throw 'Aspire guest snapshot mismatch.' }
    }
}

function Get-FreshIdentity($Nodes, $Latest) {
    $inventory = Get-NativeInventory
    if ($inventory.apps.Count -ne 1 -or $inventory.apps[0] -cne "$appName|FabricLiftGuestType|1.0.0" -or
        $inventory.types.Count -ne 1 -or $inventory.types[0] -cne 'FabricLiftGuestType|1.0.0') {
        throw 'Native guest app/type inventory mismatch.'
    }
    if ((Get-ServiceFabricApplicationHealth -ApplicationName $appName -TimeoutSec 10).AggregatedHealthState -ne 'Ok') {
        throw 'Native guest application is not healthy.'
    }
    $services = @(Get-ServiceFabricService -ApplicationName $appName -TimeoutSec 10)
    if ($services.Count -ne 1 -or [string] $services[0].ServiceName -cne $serviceName -or
        $services[0].ServiceTypeName -cne 'GuestType' -or $services[0].HealthState -ne 'Ok') {
        throw 'Native guest service identity or health mismatch.'
    }
    $desc = Get-ServiceFabricServiceDescription -ServiceName $serviceName -TimeoutSec 10
    if ($desc.PlacementConstraints -cne 'NodeTypeName == StatelessApi' -or $desc.InstanceCount -ne 1) {
        throw 'Guest placement parameter was not applied.'
    }
    $partitions = @(Get-ServiceFabricPartition -ServiceName $serviceName -TimeoutSec 10)
    if ($partitions.Count -ne 1) { throw 'Expected exactly one guest partition.' }
    $partitionId = $partitions[0].PartitionInformation.Id
    $replicas = @(Get-ServiceFabricReplica -PartitionId $partitionId -TimeoutSec 10)
    if ($replicas.Count -ne 1 -or $replicas[0].ReplicaStatus -ne 'Ready' -or
        $replicas[0].HealthState -ne 'Ok' -or
        $replicas[0].NodeName -cnotin @($Nodes | Where-Object type -CEQ 'StatelessApi' | ForEach-Object name)) {
        throw 'Native guest is not Ready/Ok on an eligible API node.'
    }
    $replica = $replicas[0]
    if ($Latest['guest'].properties['Placement'] -cne "$serviceName @ $($replica.NodeName)") {
        throw 'Aspire and native replica placement differ.'
    }
    # Placement must agree within each run, but is not part of restart identity.
    $manifest = Get-ServiceFabricClusterManifest -TimeoutSec 10
    $runtime = Get-ItemProperty -LiteralPath $registryKey
    $generation = Split-Path $runtime.FabricDataRoot -Leaf
    if ($generation -cnotmatch '\A[a-f0-9]{32}\z' -or
        $runtime.FabricDataRoot -cne (Join-Path $dedicatedPath "data\$generation") -or
        $runtime.FabricLogRoot -cne (Join-Path $dedicatedPath "log\$generation")) {
        throw 'Registered native roots do not match the dedicated generation.'
    }
    $ownership = Join-Path $runtime.FabricDataRoot 'FabricLiftFreshOwnership.json'
    $proof = Get-Content -LiteralPath $ownership -Raw | ConvertFrom-Json
    if ($proof.generation -cne $generation -or $proof.dataRoot -cne $runtime.FabricDataRoot -or
        $proof.logRoot -cne $runtime.FabricLogRoot) { throw 'Fresh ownership marker does not match registered roots.' }
    $records = @(Get-ChildItem -LiteralPath (Join-Path $dedicatedPath "work\FabricLiftGenerations\$generation\Deployments") -File -Filter '*.json')
    if ($records.Count -ne 1) { throw 'Expected exactly one FabricLift deployment record.' }
    $record = Get-Content -LiteralPath $records[0].FullName -Raw | ConvertFrom-Json
    if ($record.completed -ne $true -or $record.applicationName -cne $appName -or
        $record.manifestSha256 -cne $proof.manifestSha256 -or -not $record.nativeApplicationId -or
        -not $record.nativeRegistrationId -or -not $record.nativeInstanceFileId) {
        throw 'Guest deployment record is incomplete.'
    }
    [ordered]@{
        generationId = $generation
        dataRoot = $runtime.FabricDataRoot
        logRoot = $runtime.FabricLogRoot
        manifestSha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($manifest)))
        ownershipSha256 = (Get-FileHash -LiteralPath $ownership).Hash
        deploymentSha256 = (Get-FileHash -LiteralPath $records[0].FullName).Hash
        app = $inventory.apps[0]
        service = $serviceName
        nativeAppId = $record.nativeApplicationId
        partitionId = [string] $partitionId
    }
}

function Invoke-AppHost([bool] $Fresh) {
    $frontend, $otlp, $resource = Get-LoopbackPorts
    $url = "http://127.0.0.1:$frontend"
    $proc = [Diagnostics.Process]::new()
    $httpHandler = [Net.Http.HttpClientHandler]::new()
    $httpHandler.UseProxy = $false
    $httpHandler.AllowAutoRedirect = $false
    $http = [Net.Http.HttpClient]::new($httpHandler)
    $http.Timeout = [TimeSpan]::FromSeconds(2)
    $started = $false
    try {
        $start = $proc.StartInfo
        $start.FileName = (Get-Command dotnet -CommandType Application).Source | Select-Object -First 1
        $start.UseShellExecute = $false
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.WorkingDirectory = $scratch
        $start.ArgumentList.Add($appDll)
        if ($Fresh) {
            foreach ($arg in '--fresh', $dedicatedPath, $guestPackage) { $start.ArgumentList.Add($arg) }
        }
        foreach ($name in @($start.Environment.Keys)) {
            if ($name -match '^(ASPIRE|DASHBOARD|ASPNETCORE|DOTNET_|FabricLift|OTEL_|Kestrel|Logging|DCP|URLS$|HTTPS?_PORTS$)') {
                $null = $start.Environment.Remove($name)
            }
        }
        $start.Environment['ASPNETCORE_URLS'] = $url
        $start.Environment['ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL'] = "http://127.0.0.1:$otlp"
        $start.Environment['ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL'] = "http://127.0.0.1:$resource"
        $start.Environment['ASPIRE_ALLOW_UNSECURED_TRANSPORT'] = 'true'
        $started = $proc.Start()
        if (-not $started) { throw 'AppHost failed to start.' }
        # Drain silently: Aspire output may include browser login tokens.
        $stderr = $proc.StandardError.ReadToEndAsync()
        $line = $proc.StandardOutput.ReadLineAsync()
        $latest = @{}
        $expected = @('fabric') + @($types | ForEach-Object -Begin { $i = 0 } -Process {
            $i++
            "fabric-node-$i | $_"
        })
        if ($Fresh) { $expected += 'guest' }
        $deadline = [Diagnostics.Stopwatch]::StartNew()
        while ($deadline.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
            if ($proc.HasExited) { throw "AppHost exited early ($($proc.ExitCode)); raw logs suppressed." }
            if ($line.Wait(250)) {
                $text = $line.GetAwaiter().GetResult()
                if ($null -eq $text) { throw 'AppHost snapshot stream closed early.' }
                if ($text.StartsWith('FL_SNAPSHOT ', [StringComparison]::Ordinal)) {
                    $snapshot = $text.Substring(12) | ConvertFrom-Json -AsHashtable
                    if ($snapshot.name -cin $expected) {
                        $latest[$snapshot.name] = $snapshot
                        if ($snapshot.state -ceq 'FailedToStart') {
                            throw "Aspire resource '$($snapshot.name)' failed to start; raw logs suppressed."
                        }
                    }
                }
                $line = $proc.StandardOutput.ReadLineAsync()
            }
            if (@($expected | Where-Object { -not $latest.ContainsKey($_) -or $latest[$_].state -cne 'Running' }).Count -ne 0) { continue }
            try { $response = $http.GetAsync($url).GetAwaiter().GetResult() }
            catch { continue }
            try { $status = [int] $response.StatusCode }
            finally { $response.Dispose() }
            if ($status -notin 200,302,401) { continue }
            $null = Connect-ServiceFabricCluster -ConnectionEndpoint 127.0.0.1:19000 -TimeoutSec 10
            $nodes = @(Get-NativeTopology)
            Assert-Snapshots $latest $nodes $Fresh
            Write-Host ("Dashboard HTTP $status; Aspire snapshots: " +
                (@($expected | ForEach-Object { $latest[$_] }) | ConvertTo-Json -Depth 6 -Compress))
            if ($Fresh) {
                return [ordered]@{ identity = Get-FreshIdentity $nodes $latest; nodes = $nodes }
            }
            return $nodes
        }
        $states = $expected | ForEach-Object {
            if ($latest.ContainsKey($_)) { "$_=$($latest[$_].state)" } else { "$_=unseen" }
        }
        throw "Bounded AppHost verification timed out. States: $($states -join ', ')."
    } finally {
        try {
            if ($started -and -not $proc.HasExited) {
                $proc.Kill($true)
                if (-not $proc.WaitForExit(10000)) { throw 'AppHost process did not exit after tree termination.' }
            }
        } finally {
            $http.Dispose()
            $proc.Dispose()
        }
    }
}

if (-not $IsWindows) { throw 'Windows is required.' }
if ($Mode -ne 'Fresh' -and ($DedicatedRoot -or $DedicatedComputerName)) {
    throw 'Dedicated options are permitted only in Fresh mode.'
}
if ($Mode -eq 'Fresh') {
    $dedicatedPath = Assert-FreshGuard
    if (-not $PSBoundParameters.ContainsKey('TimeoutSeconds')) { $TimeoutSeconds = 1900 }
}
if (-not (Test-Path -LiteralPath $PackagePath -PathType Leaf)) {
    throw 'Candidate package not found. Build and pack it or supply -PackagePath.'
}
$package = Get-Item -LiteralPath $PackagePath
if ($package.Name -ine $packageName) { throw 'Unexpected candidate package filename.' }
$packageHash = (Get-FileHash -LiteralPath $package.FullName).Hash
if ($PackageSha256 -and $packageHash -ine $PackageSha256) {
    throw 'Candidate package SHA-256 does not match supplied pin.'
}
$bundle = Join-Path $HOME '.aspire/bundle'
$dashboard = Join-Path $bundle 'dashboard/Aspire.Dashboard.exe'
$dcp = Join-Path $bundle 'dcp'
if (-not (Test-Path -LiteralPath $dashboard -PathType Leaf) -or
    -not (Test-Path -LiteralPath (Join-Path $dcp 'dcp.exe') -PathType Leaf)) {
    throw 'Install the Aspire 17 CLI bundle before running this fixture.'
}
$scratch = Join-Path $repo "artifacts/fabriclift-integration/$([guid]::NewGuid().ToString('N'))"
$projectDir = Join-Path $scratch 'FabricLift.Integration.AppHost'
$null = New-Item -Path $projectDir -ItemType Directory
Copy-Item -Path (Join-Path $PSScriptRoot 'FabricLift.Integration.AppHost/*.cs*') -Destination $projectDir
$project = Join-Path $projectDir 'FabricLift.Integration.AppHost.csproj'
$output = Join-Path $scratch 'apphost'
$cache = Join-Path $scratch 'packages'
$feed = Join-Path $scratch 'feed'
$null = New-Item -Path $feed -ItemType Directory
$candidate = Join-Path $feed $packageName
Copy-Item -LiteralPath $package.FullName -Destination $candidate
if ((Get-FileHash -LiteralPath $candidate).Hash -cne $packageHash) {
    throw 'Candidate changed while being staged.'
}
$candidateDllSha = Get-PackageDllHash $candidate
$packageSha512 = [Convert]::ToBase64String([Convert]::FromHexString(
    (Get-FileHash -LiteralPath $candidate -Algorithm SHA512).Hash))
$nugetConfig = Join-Path $scratch 'NuGet.Config'
# Only the staged feed can supply the candidate package ID.
@'
<configuration>
  <packageSources>
    <clear />
    <add key="candidate" value="feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="candidate">
      <package pattern="ServiceFabric.Aspire.Hosting" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
'@ | Set-Content -LiteralPath $nugetConfig -Encoding utf8
$restoreOptions = @('--configfile', $nugetConfig, '--packages', $cache, '--no-http-cache', '-p:NuGetAudit=false')
Invoke-LocalBuild (@('restore', $project) + $restoreOptions)
$assets = Get-Content -LiteralPath (Join-Path $projectDir 'obj/project.assets.json') -Raw | ConvertFrom-Json -AsHashtable
$library = $assets.libraries['ServiceFabric.Aspire.Hosting/17.0.1-preview.1']
$restored = Join-Path $cache 'servicefabric.aspire.hosting/17.0.1-preview.1'
$restoredPackage = Join-Path $restored $packageName.ToLowerInvariant()
$restoredDll = Join-Path $restored 'lib/net10.0/ServiceFabric.Aspire.Hosting.dll'
if ($null -eq $library -or $library.type -cne 'package' -or $library.sha512 -cne $packageSha512 -or
    -not (Test-Path -LiteralPath $restoredPackage -PathType Leaf) -or
    (Get-FileHash -LiteralPath $restoredPackage).Hash -cne $packageHash -or
    (Get-Content -LiteralPath "$restoredPackage.sha512" -Raw).Trim() -cne $packageSha512 -or
    (Get-FileHash -LiteralPath $restoredDll).Hash -cne $candidateDllSha) {
    throw 'Restored NuGet package or assembly differs from candidate.'
}
Invoke-LocalBuild @('build', $project, '-c', 'Release', '--no-restore', '-o', $output,
    "-p:AspireDashboardPath=$dashboard", "-p:DcpDir=$dcp")
$appDll = Join-Path $output 'FabricLift.Integration.AppHost.dll'
if ((Get-FileHash -LiteralPath (Join-Path $output 'ServiceFabric.Aspire.Hosting.dll')).Hash -cne $candidateDllSha) {
    throw 'Consumer runtime assembly differs from candidate.'
}
Write-Host "Package SHA-256 $packageHash; NuGet SHA-512 verified; consumer DLL SHA-256 $candidateDllSha"
if ($Mode -eq 'Observe') {
    Import-Module $module
    $before = Get-NativeInventory | ConvertTo-Json -Compress
    Write-Host "Before $before"
    try {
        $nodes = @(Invoke-AppHost $false)
        Write-Host ("Native nodes: " + ($nodes | ConvertTo-Json -Compress))
    } finally {
        $after = Get-NativeInventory | ConvertTo-Json -Compress
        Write-Host "After  $after"
        if ($after -cne $before) { throw 'Observe application/type inventory changed.' }
    }
    return
}

$guestProjectDir = Join-Path $scratch 'Guest'
$null = New-Item -Path $guestProjectDir -ItemType Directory
Copy-Item -Path (Join-Path $repo 'samples/FabricLift.Guest/*.cs*') -Destination $guestProjectDir
$guestProject = Join-Path $guestProjectDir 'FabricLift.Guest.csproj'
$guestPackage = Join-Path $scratch 'GuestPackage'
Copy-Item -LiteralPath (Join-Path $repo 'samples/FabricLift.AppHost/GuestPackage') -Destination $guestPackage -Recurse
$guestCode = Join-Path $guestPackage 'GuestService/Code'
Invoke-LocalBuild (@('restore', $guestProject) + $restoreOptions)
Invoke-LocalBuild @('build', $guestProject, '-c', 'Release', '--no-restore', '-o', $guestCode)
if (-not (Test-Path -LiteralPath (Join-Path $guestCode 'FabricLift.Guest.exe') -PathType Leaf)) {
    throw 'Staged guest executable is missing.'
}
$windowsPS = Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
& $windowsPS -NoProfile -NonInteractive -ExecutionPolicy Bypass `
    -File (Join-Path $PSScriptRoot 'FabricLift.Integration.AppHost/Test-GuestPackage.ps1') $guestPackage
if ($LASTEXITCODE -ne 0) { throw "Staged guest failed SDK validation ($LASTEXITCODE)." }
Write-Host 'SDK validated staged guest and StatelessApi placement parameter.'
if ($Mode -eq 'BuildOnly') { return }
$dedicatedPath = Assert-FreshGuard
$acl = [Security.AccessControl.DirectorySecurity]::new()
$acl.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)')
[void][IO.FileSystemAclExtensions]::CreateDirectory($acl, $dedicatedPath)
Import-Module $module
$first = Invoke-AppHost $true | ConvertTo-Json -Depth 6 -Compress
Write-Host "First $first"
$second = Invoke-AppHost $true | ConvertTo-Json -Depth 6 -Compress
Write-Host "Rerun $second"
if ($first -cne $second) { throw 'Cluster/application ownership, native identity, or topology changed on restart.' }
Write-Host 'Fresh and reuse verified. Cluster, application and evidence intentionally retained.'
