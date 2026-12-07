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
$version = '17.0.1-preview.3'
$packageName = "ServiceFabric.Aspire.Hosting.$version.nupkg"
if (-not $PackagePath) {
    $PackagePath = Join-Path $repo "artifacts/lifecycle-candidate/$packageName"
}
$applications = @(
    @{ resource = 'guest'; uri = 'fabric:/FabricLiftGuest'; type = 'FabricLiftGuestType'
       service = 'Guest'; serviceType = 'GuestType'; nodeType = 'StatelessApi' },
    @{ resource = 'second'; uri = 'fabric:/FabricLiftSecond'; type = 'FabricLiftSecondType'
       service = 'Guest'; serviceType = 'GuestType'; nodeType = 'StatelessWorker' }
)
$samples = Join-Path $repo 'samples'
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

function Invoke-WindowsPowerShell([string] $Script) {
    $powershell = Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($Script))
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $powershell
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in '-NoLogo', '-NoProfile', '-NonInteractive', '-EncodedCommand', $encoded) {
        $start.ArgumentList.Add($argument)
    }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $start
    try {
        $null = $process.Start()
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            $process.Kill($true)
            throw 'Offline native package validation timed out.'
        }
        [Threading.Tasks.Task]::WaitAll($stdout, $stderr)
        if ($process.ExitCode -ne 0) {
            throw "Offline native package validation failed ($($process.ExitCode)): $($stderr.Result)"
        }
        if (-not [string]::IsNullOrWhiteSpace($stdout.Result)) {
            Write-Host $stdout.Result.Trim()
        }
    } finally {
        $process.Dispose()
    }
}

function Invoke-BuildOnlyPackageValidation {
    $checks = @(
        @{ project = 'FabricLift.GuestApp/FabricLift.GuestApp.sfproj';
           output = 'guest package'; type = 'FabricLiftGuestType';
           placement = 'NodeTypeName == StatelessApi' },
        @{ project = 'FabricLift.SecondApp/FabricLift.SecondApp.sfproj';
           output = 'second package'; type = 'FabricLiftSecondType';
           placement = 'NodeTypeName == StatelessWorker' }
    )
    $privateRoot = Join-Path $scratch 'private package output'
    $null = New-Item -Path $privateRoot -ItemType Directory
    foreach ($check in $checks) {
        $project = Join-Path $samples $check.project
        $output = Join-Path $privateRoot $check.output
        if (Test-Path -LiteralPath $output) { throw 'Fresh private PackageLocation already exists.' }
        $sourcePackage = Join-Path (Split-Path $project) 'pkg/Release'
        if (Test-Path -LiteralPath $sourcePackage) {
            throw 'Source pkg/Release must stay untouched by offline validation.'
        }
        Invoke-LocalBuild @(
            'msbuild', $project, '-restore', '-t:Package', '-noAutoResponse',
            '-maxCpuCount:1', '-nodeReuse:false', '-p:UseSharedCompilation=false',
            '-p:Platform=x64', '-p:AddCorrelationIds=false', '-p:Configuration=Release',
            "-p:PackageLocation=$output"
        )
        if (-not (Test-Path -LiteralPath (Join-Path $output 'ApplicationManifest.xml') -PathType Leaf) -or
            -not (Test-Path -LiteralPath (Join-Path $output 'GuestService/ServiceManifest.xml') -PathType Leaf) -or
            -not (Test-Path -LiteralPath (Join-Path $output 'GuestService/Code/FabricLift.Guest.exe') -PathType Leaf) -or
            -not (Test-Path -LiteralPath (Join-Path $output 'GuestService/Code/FabricLift.Guest.dll') -PathType Leaf)) {
            throw "Official Package target omitted required files for $($check.project)."
        }
        $manifest = [xml](Get-Content -LiteralPath (Join-Path $output 'ApplicationManifest.xml') -Raw)
        if ($manifest.ApplicationManifest.ApplicationTypeName -cne $check.type -or
            $manifest.ApplicationManifest.ApplicationTypeVersion -cne '1.0.0' -or
            (Test-Path -LiteralPath $sourcePackage)) {
            throw "Package identity or output isolation differs for $($check.project)."
        }

        $escapedOutput = $output.Replace("'", "''")
        $escapedPlacement = $check.placement.Replace("'", "''")
        $escapedModule = $module.Replace("'", "''")
        Invoke-WindowsPowerShell @"
Import-Module -Name '$escapedModule' -Force
`$valid = [bool](Test-ServiceFabricApplicationPackage ``
    -ApplicationPackagePath '$escapedOutput' ``
    -ApplicationParameter @{ GuestPlacement = '$escapedPlacement' })
if (-not `$valid) { throw 'Native package validation rejected $($check.project).' }
'Validated $($check.type) 1.0.0 with $escapedPlacement.'
"@
    }
    Write-Host 'Official Package target created and natively validated both sfproj applications offline.'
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
        foreach ($app in $applications) {
            $snapshot = $Latest[$app.resource]
            if ($snapshot.kind -cne 'Service Fabric application' -or $snapshot.properties['Application'] -cne $app.uri -or
                $snapshot.properties['Health'] -cne 'Ok' -or $snapshot.properties['Ready replicas'] -cne '1' -or
                $snapshot.properties['Placed replicas'] -cne '1') { throw "Aspire '$($app.resource)' snapshot mismatch." }
        }
    }
}

function Get-FreshApplicationIdentity($App, $Nodes, $Latest, $Records, $Proof) {
    $appName = $App.uri
    if ((Get-ServiceFabricApplicationHealth -ApplicationName $appName -TimeoutSec 10).AggregatedHealthState -ne 'Ok') {
        throw "Native '$($App.resource)' application is not healthy."
    }
    $services = @(Get-ServiceFabricService -ApplicationName $appName -TimeoutSec 10)
    if ($services.Count -ne 1 -or $services[0].HealthState -ne 'Ok') {
        throw "Expected one healthy native service for '$($App.resource)'."
    }
    $serviceName = [string] $services[0].ServiceName
    if ($serviceName -cne "$appName/$($App.service)" -or
        $services[0].ServiceTypeName -cne $App.serviceType) {
        throw "Native '$($App.resource)' service identity mismatch."
    }
    $desc = Get-ServiceFabricServiceDescription -ServiceName $serviceName -TimeoutSec 10
    if ($desc.PlacementConstraints -cne "NodeTypeName == $($App.nodeType)" -or $desc.InstanceCount -ne 1) {
        throw "Placement parameter for '$($App.resource)' was not applied."
    }
    $partitions = @(Get-ServiceFabricPartition -ServiceName $serviceName -TimeoutSec 10)
    if ($partitions.Count -ne 1) { throw "Expected one partition for '$($App.resource)'." }
    $partitionId = $partitions[0].PartitionInformation.Id
    $replicas = @(Get-ServiceFabricReplica -PartitionId $partitionId -TimeoutSec 10)
    if ($replicas.Count -ne 1 -or $replicas[0].ReplicaStatus -ne 'Ready' -or
        $replicas[0].HealthState -ne 'Ok' -or
        $replicas[0].NodeName -cnotin @($Nodes | Where-Object type -CEQ $App.nodeType | ForEach-Object name)) {
        throw "Native '$($App.resource)' is not Ready/Ok on an eligible node."
    }
    $replica = $replicas[0]
    if ($Latest[$App.resource].properties['Placement'] -cne "$serviceName @ $($replica.NodeName)") {
        throw 'Aspire and native replica placement differ.'
    }
    $matches = @($Records | Where-Object { $_.content.applicationName -ceq $appName })
    if ($matches.Count -ne 1) { throw "Expected one deployment record for '$($App.resource)'." }
    $record = $matches[0].content
    if ($record.completed -ne $true -or $record.manifestSha256 -cne $Proof.manifestSha256 -or
        $record.applicationType -cne $App.type -or $record.applicationTypeVersion -cne '1.0.0' -or
        -not $record.nativeApplicationId -or -not $record.nativeRegistrationId -or -not $record.nativeInstanceFileId) {
        throw "Deployment record for '$($App.resource)' is incomplete."
    }
    [ordered]@{
        deploymentSha256 = $matches[0].sha256
        app = "$appName|$($App.type)|1.0.0"
        service = $serviceName
        nativeAppId = $record.nativeApplicationId
        partitionId = [string] $partitionId
    }
}

function Get-FreshIdentity($Nodes, $Latest) {
    $inventory = Get-NativeInventory
    if ($inventory.apps.Count -ne $applications.Count -or $inventory.types.Count -ne $applications.Count) {
        throw 'Native app/type inventory count mismatch.'
    }
    foreach ($app in $applications) {
        if ("$($app.uri)|$($app.type)|1.0.0" -cnotin $inventory.apps -or "$($app.type)|1.0.0" -cnotin $inventory.types) {
            throw "Native app/type identity mismatch for '$($app.resource)'."
        }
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
    $records = @(Get-ChildItem -LiteralPath (Join-Path $dedicatedPath "work\FabricLiftGenerations\$generation\Deployments") -File -Filter '*.json' |
        ForEach-Object {
            @{ content = Get-Content -LiteralPath $_.FullName -Raw | ConvertFrom-Json
               sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash }
        })
    if ($records.Count -ne $applications.Count) { throw 'Deployment record count mismatch.' }
    [ordered]@{
        generationId = $generation
        dataRoot = $runtime.FabricDataRoot
        logRoot = $runtime.FabricLogRoot
        manifestSha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($manifest)))
        ownershipSha256 = (Get-FileHash -LiteralPath $ownership).Hash
        applications = @($applications | ForEach-Object { Get-FreshApplicationIdentity $_ $Nodes $Latest $records $proof })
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
            foreach ($arg in '--fresh', $dedicatedPath, $samples) { $start.ArgumentList.Add($arg) }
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
        $stderr = $proc.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
        $line = $proc.StandardOutput.ReadLineAsync()
        $latest = @{}
        $expected = @('fabric') + @($types | ForEach-Object -Begin { $i = 0 } -Process {
            $i++
            "fabric-node-$i | $_"
        })
        if ($Fresh) { $expected += @($applications | ForEach-Object { $_.resource }) }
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
} elseif ($Mode -eq 'BuildOnly' -and -not $PSBoundParameters.ContainsKey('TimeoutSeconds')) {
    $TimeoutSeconds = 1500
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
$library = $assets.libraries["ServiceFabric.Aspire.Hosting/$version"]
$restored = Join-Path $cache "servicefabric.aspire.hosting/$version"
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
if ($Mode -eq 'BuildOnly') {
    Invoke-BuildOnlyPackageValidation
    return
}
if (-not (Test-Path -LiteralPath $dashboard -PathType Leaf) -or
    -not (Test-Path -LiteralPath (Join-Path $dcp 'dcp.exe') -PathType Leaf)) {
    throw 'Install the Aspire 17 CLI bundle before running this fixture.'
}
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
Write-Host 'Fresh and reuse verified. Cluster, applications and evidence intentionally retained.'
