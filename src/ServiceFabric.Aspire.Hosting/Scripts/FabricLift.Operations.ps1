Set-StrictMode -Version 2.0
. (Join-Path $PSScriptRoot 'FabricLift.Dedicated.ps1')

function Resolve-FabricLiftOperationRoots {
    param($Request)
    $workRoot = Resolve-FabricLiftLocalPath (Get-FabricLiftProperty $Request 'workRoot') 'workRoot'
    $dataRoot = Resolve-FabricLiftLocalPath (Get-FabricLiftProperty $Request 'dataRoot') 'dataRoot'
    $logRoot = Resolve-FabricLiftLocalPath (Get-FabricLiftProperty $Request 'logRoot') 'logRoot'
    Assert-FabricLiftDistinctRoots $workRoot $dataRoot $logRoot
    [pscustomobject]@{ WorkRoot = $workRoot; DataRoot = $dataRoot; LogRoot = $logRoot }
}

function Resolve-FabricLiftApplicationName {
    param($Request)
    $name = Get-FabricLiftString (Get-FabricLiftProperty $Request 'applicationName') `
        'applicationName' -Required -MaximumLength 512
    if ($name -notmatch '^fabric:/[A-Za-z0-9][A-Za-z0-9._/-]{0,500}$' -or $name.Contains('../') -or
        $name.EndsWith('/')) {
        throw (New-FabricLiftSafeException 'applicationName is invalid.')
    }
    return $name
}

function Get-FabricLiftFreshIntentPath {
    param([string] $BundlePath)
    return Join-Path $BundlePath 'FreshProvisionIntent.json'
}

function Assert-FabricLiftFreshBootstrap {
    param($Ownership)
    foreach ($artifact in @(
        @{ Name = 'ClusterConfig.json'; Hash = $Ownership.configSha256 },
        @{ Name = 'ClusterConfigMetadata.json'; Hash = $Ownership.metadataSha256 }
    )) {
        $path = Join-Path $Ownership.dataRoot $artifact.Name
        Assert-FabricLiftNoReparsePath $path 'active fresh bootstrap'
        if ((Get-FabricLiftHash $path) -cne $artifact.Hash) {
            throw (New-FabricLiftSafeException 'Active bootstrap does not match fresh ownership.')
        }
    }
    $store = Join-Path $Ownership.dataRoot 'ImageStoreShare'
    Assert-FabricLiftNoReparsePath $store 'active fresh image store'
    if (-not (Test-Path -LiteralPath $store -PathType Container)) {
        throw (New-FabricLiftSafeException 'Active fresh image store is missing.')
    }
}

function Test-FabricLiftPathEmpty {
    param([string] $Path)
    Assert-FabricLiftNoReparsePath $Path 'host root'
    try {
        if (-not ([IO.File]::GetAttributes($Path) -band [IO.FileAttributes]::Directory)) { return $false }
    } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
        return $true
    }
    return @(Get-ChildItem -LiteralPath $Path -Force -ErrorAction Stop).Count -eq 0
}

function Test-FabricLiftConfigured {
    param($Runtime, [switch] $NativeOnly, [xml] $ExpectedNativeManifest)
    $dataRoot = Get-FabricLiftProperty $Runtime 'FabricDataRoot'
    $hasDataRoot = $null -ne $dataRoot -and $dataRoot -cne ''
    if ($hasDataRoot -and -not $NativeOnly) {
        $dataRoot = Resolve-FabricLiftLocalPath $dataRoot 'registered FabricDataRoot'
        $manifest = Join-Path $dataRoot 'clusterManifest.xml'
        Assert-FabricLiftNoReparsePath $manifest 'registered manifest'
        try {
            [void][IO.File]::GetAttributes($manifest)
            return $true
        } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
            # Native configuration can exist without this file; ask the SDK.
        }
    }
    Import-FabricLiftServiceFabricModule
    try {
        $configuration = @(Get-ServiceFabricNodeConfiguration -TimeoutSec 10 -ErrorAction Stop)
    } catch {
        # Native FabricGetDataRoot can report a missing registration before the cmdlet can emit no objects.
        if (-not $hasDataRoot -or $NativeOnly) {
            for ($errorCause = $_.Exception; $null -ne $errorCause; $errorCause = $errorCause.InnerException) {
                if ($errorCause -is [System.Fabric.FabricException] -and
                    $errorCause.ErrorCode -eq [System.Fabric.FabricErrorCode]::FabricDataRootNotFound) {
                    return $false
                }
            }
        }
        throw
    }
    # The native cmdlet uses WriteObject(null) when no manifest exists.
    if ($configuration.Count -eq 0 -or ($configuration.Count -eq 1 -and $null -eq $configuration[0])) {
        return $false
    }
    if ($configuration.Count -ne 1 -or $configuration[0] -isnot [string] -or
        [string]::IsNullOrWhiteSpace($configuration[0])) {
        throw (New-FabricLiftSafeException 'Could not establish native node configuration state.')
    }
    if ($null -ne $ExpectedNativeManifest -and
        (Get-FabricLiftXmlHash ([xml] $configuration[0])) -cne (Get-FabricLiftXmlHash $ExpectedNativeManifest)) {
        throw (New-FabricLiftSafeException 'Native node configuration does not match the pinned generation.')
    }
    return $true
}

function Test-FabricLiftClientListener {
    param([string] $Endpoint)
    $Endpoint = ConvertTo-FabricLiftEndpoint $Endpoint
    $address, $port = $Endpoint.Split(':')
    $client = New-Object Net.Sockets.TcpClient
    try {
        $pending = $client.BeginConnect([Net.IPAddress]::Parse($address), [int] $port, $null, $null)
        try {
            # Windows can report an actual loopback refusal after more than two seconds.
            if (-not $pending.AsyncWaitHandle.WaitOne(8000)) {
                throw (New-FabricLiftSafeException 'Could not establish that the client port is unoccupied.')
            }
            $client.EndConnect($pending)
            return $true
        } finally {
            $pending.AsyncWaitHandle.Dispose()
        }
    } catch {
        $cause = $_.Exception.GetBaseException()
        if ($cause -is [Net.Sockets.SocketException] -and
            $cause.SocketErrorCode -eq [Net.Sockets.SocketError]::ConnectionRefused) { return $false }
        throw
    } finally {
        $client.Dispose()
    }
}

function Assert-FabricLiftStoppedHost {
    param([string] $Endpoint, [switch] $SkipClientProbe, $RetiringProcesses)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $service = Get-Service -Name FabricHostSvc -ErrorAction Stop
        try {
            if ($service.Status -cne 'Stopped') {
                throw (New-FabricLiftSafeException 'Host is not empty because the Service Fabric host is not stopped.')
            }
        } finally {
            if ($service -is [IDisposable]) { $service.Dispose() }
        }
        $processes = @(Get-Process -ErrorAction Stop | Where-Object ProcessName -In @('FabricHost', 'Fabric'))
        if (-not $processes.Count) { break }
        if ($null -eq $RetiringProcesses) {
            throw (New-FabricLiftSafeException 'Host is not empty because Service Fabric processes remain.')
        }
        $cache = @{ Processes = @{} }
        $waiting = $false
        foreach ($process in $processes) {
            if (Test-FabricLiftRetiringProcess $process.Id $RetiringProcesses $cache) {
                $waiting = $true
                continue
            }
            # A pinned process can exit after Get-Process. Only a successful, empty
            # CIM lookup proves absence; incomplete or changed identity is a refusal.
            if ($RetiringProcesses.ContainsKey($process.Id) -and $cache.Processes.ContainsKey($process.Id) -and
                $null -eq $cache.Processes[$process.Id]) { continue }
            throw (New-FabricLiftSafeException 'Unproven Service Fabric process remains after stop.')
        }
        if (-not $waiting) { break }
        if ($timer.Elapsed.TotalSeconds -ge 30) {
            throw [TimeoutException]::new('Timed out waiting for pinned Service Fabric processes to exit.')
        }
        Start-Sleep -Milliseconds 500
    } while ($true)
    if (-not $SkipClientProbe -and (Test-FabricLiftClientListener $Endpoint)) {
        throw (New-FabricLiftSafeException 'Host is not empty because the cluster client port is occupied.')
    }
}

function Get-FabricLiftHostPortRanges {
    # Query both stacks and transports. Do not assume Windows default port policy.
    $netsh = Join-Path $env:SystemRoot 'System32\netsh.exe'
    foreach ($family in @('ipv4', 'ipv6')) {
        foreach ($protocol in @('tcp', 'udp')) {
            $dynamic = @(& $netsh interface $family show dynamicport $protocol)
            $fields = @($dynamic | Select-String '^[^:]+:\s*(\d{1,5})\s*$')
            if ($LASTEXITCODE -ne 0 -or $fields.Count -ne 2) {
                throw (New-FabricLiftSafeException 'Could not inspect dynamic host port ranges.')
            }
            $start = [int] $fields[0].Matches[0].Groups[1].Value
            $count = [int] $fields[1].Matches[0].Groups[1].Value
            $end = $start + $count - 1
            if ($start -lt 1 -or $count -lt 1 -or $end -gt 65535) {
                throw (New-FabricLiftSafeException 'Invalid dynamic host port range.')
            }
            [pscustomobject]@{ Start = $start; End = $end; Kind = 'dynamic' }

            $excluded = @(& $netsh interface $family show excludedportrange "protocol=$protocol")
            $table = $false
            if ($LASTEXITCODE -ne 0) { throw (New-FabricLiftSafeException 'Could not inspect excluded host port ranges.') }
            foreach ($line in $excluded) {
                if ($line -match '^\s*-+\s+-+\s*$') { $table = $true; continue }
                if (-not $table -or $line -match '^\s*(\*.*)?$') { continue }
                if ($line -notmatch '^\s*(\d{1,5})\s+(\d{1,5})\s*(\*)?\s*$' -or
                    [int] $Matches[1] -lt 1 -or [int] $Matches[2] -lt [int] $Matches[1] -or
                    [int] $Matches[2] -gt 65535) {
                    throw (New-FabricLiftSafeException 'Invalid excluded host port range.')
                }
                [pscustomobject]@{
                    Start = [int] $Matches[1]; End = [int] $Matches[2]; Kind = 'excluded'
                    Protocol = $protocol; Family = $family; Administered = $Matches.ContainsKey(3)
                }
            }
            if (-not $table) { throw (New-FabricLiftSafeException 'Could not read the excluded host port range table.') }
        }
    }
}

function Assert-FabricLiftFreshPorts {
    param($NodeTypes, $Previous, $CaptureRetiring, $Retiring)
    $selected = New-Object 'Collections.Generic.HashSet[int]'
    foreach ($type in (New-FabricLiftExpectedTopology $NodeTypes).Types) {
        foreach ($port in @($type.client, $type.lease, $type.cluster, $type.gateway) + @($type.appStart..$type.appEnd)) {
            if (-not $selected.Add($port)) { throw (New-FabricLiftSafeException 'Deterministic node type ports overlap.') }
        }
    }
    # Include bound non-listeners as well as listeners and address-specific sockets.
    # A host-wide reservation is conservative for native endpoints that may bind wildcard.
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $waiting = $false
        $socketProof = @{ Processes = @{}; Sockets = @(Get-FabricLiftHostSockets); EventStoreListeners = @{} }
        foreach ($socket in $socketProof.Sockets) {
            if (-not $selected.Contains($socket.Port)) { continue }
            $local = "$($socket.Address)|$($socket.Port)"
            $tuple = "$local|$($socket.Remote)|$($socket.RemotePort)"
            $pin = "$tuple|$($socket.Owner)|$($socket.Created)"
            $proven = $false
            if ($null -ne $Previous) {
                try {
                    $proven = Test-FabricLiftPreviousSocket $socket $Previous $socketProof
                } catch {
                    # Missing, malformed or changing ownership evidence is a conflict.
                    Write-Verbose "Socket ownership could not be established: $($_.Exception.Message)"
                }
            }
            if ($proven) {
                if ($null -ne $CaptureRetiring) {
                    if ($socket.Owner -gt 4) {
                        Add-FabricLiftRetiringProcess (Get-FabricLiftSocketProcess $socket.Owner $socketProof) $CaptureRetiring.Processes
                    }
                    $registrations = @(if ($socket.Owner -eq 4) {
                        $socketProof.Http | Where-Object Port -EQ $socket.Port
                    })
                    foreach ($registration in $registrations) {
                        foreach ($owner in $registration.Owners) {
                            Add-FabricLiftRetiringProcess (Get-FabricLiftSocketProcess $owner $socketProof) $CaptureRetiring.Processes
                        }
                    }
                    $CaptureRetiring.Sockets.Add($pin, $registrations)
                    if ($socket.State -eq 'Listen' -and -not $registrations.Count) {
                        [void] $CaptureRetiring.DrainListeners.Add($local)
                    }
                    if ($socket.Remote -and $socket.RemotePort -and $socket.State -in @(
                        'Established', 'FinWait1', 'FinWait2', 'CloseWait', 'Closing', 'LastAck')) {
                        $CaptureRetiring.Drain.Add($tuple, $socket.Created)
                    }
                }
                continue
            }
            if ($null -ne $Retiring -and $socket.Protocol -ceq 'tcp' -and $null -ne $socket.Owner) {
                if ($socket.Owner -eq 0 -and $socket.State -eq 'TimeWait' -and $socket.Remote -and
                    [Net.IPAddress]::IsLoopback([Net.IPAddress]::Parse($socket.Address)) -and
                    [Net.IPAddress]::IsLoopback([Net.IPAddress]::Parse($socket.Remote))) {
                    # Native readiness may open a new connection during stop. An unstamped
                    # TIME_WAIT row on the exact pinned listener can only delay removal.
                    $unstamped = $socket.Created -ceq ''
                    if (($unstamped -and $Retiring.DrainListeners.Contains($local)) -or
                        ($Retiring.Drain.ContainsKey($tuple) -and ($unstamped -or $socket.Created -ceq $Retiring.Drain[$tuple]))) {
                        $waiting = $true
                        continue
                    }
                }
                if ($Retiring.Sockets.ContainsKey($pin)) {
                    if ($socket.Owner -gt 4 -and (Test-FabricLiftRetiringProcess $socket.Owner $Retiring.Processes $socketProof)) {
                        $waiting = $true
                        continue
                    }
                    if ($socket.Owner -eq 4) {
                        if (-not $socketProof.ContainsKey('Http')) { $socketProof.Http = @(Get-FabricLiftHttpRegistrations) }
                        $registrations = @($socketProof.Http | Where-Object Port -EQ $socket.Port)
                        $priorRegistrations = $Retiring.Sockets[$pin]
                        # An unchanged kernel lease pin without HTTP queues is not an
                        # EventStore listener and cannot exempt a port reservation.
                        if (-not $priorRegistrations.Count -and -not $registrations.Count) {
                            $waiting = $true
                            continue
                        }
                        if ($priorRegistrations.Count -and (-not $registrations.Count -or
                            (ConvertTo-FabricLiftJson $registrations) -ceq (ConvertTo-FabricLiftJson $priorRegistrations))) {
                            if ($registrations.Count -and
                                -not (Test-FabricLiftRetiringProcess $registrations[0].Owners[0] $Retiring.Processes $socketProof)) {
                                throw (New-FabricLiftSafeException "Fresh allocation conflicts with host-bound port $($socket.Port).")
                            }
                            $family = if ($socket.Address.Contains(':')) { 'ipv6' } else { 'ipv4' }
                            $socketProof.EventStoreListeners["${family}:$($socket.Port)"] = $true
                            if ($socket.Address -ceq '::') { $socketProof.EventStoreListeners["ipv4:$($socket.Port)"] = $true }
                            $waiting = $true
                            continue
                        }
                    }
                }
            }
            throw (New-FabricLiftSafeException "Fresh allocation conflicts with host-bound port $($socket.Port).")
        }
        foreach ($range in @(Get-FabricLiftHostPortRanges)) {
            foreach ($port in $selected) {
                if ($port -lt $range.Start -or $port -gt $range.End) { continue }
                if (($null -ne $Previous -or $null -ne $Retiring) -and (Get-FabricLiftProperty $range 'Kind') -ceq 'excluded' -and
                    -not $range.Administered -and $range.Start -eq $range.End -and $range.Protocol -ceq 'tcp' -and
                    $socketProof.EventStoreListeners.ContainsKey("$($range.Family):$port")) {
                    $key = "$($range.Family):$port"
                    if ($null -ne $CaptureRetiring) { $CaptureRetiring.Exclusions[$key] = $true }
                    if ($null -eq $Retiring -or $Retiring.Exclusions.ContainsKey($key)) { continue }
                }
                throw (New-FabricLiftSafeException "Fresh allocation conflicts with reserved host port $port.")
            }
        }
        if (-not $waiting) { return }
        if ($timer.Elapsed.TotalSeconds -ge 240) {
            throw [TimeoutException]::new('Timed out waiting for retired generation TCP sockets to drain.')
        }
        Start-Sleep -Milliseconds 500
    } while ($true)
}

function Install-FabricLiftBootstrapFiles {
    param($Bundle, [string] $DataRoot)
    if (-not (Test-Path -LiteralPath $DataRoot -PathType Container)) {
        [void](New-Item -ItemType Directory -Path $DataRoot -Force)
    }
    $files = @(
        @{ Source = Join-Path $Bundle.BundlePath 'ClusterConfig.json'; Name = 'ClusterConfig.json'; Hash = $Bundle.Pin.configSha256 },
        @{ Source = Join-Path $Bundle.BundlePath 'ClusterConfigMetadata.json'; Name = 'ClusterConfigMetadata.json'; Hash = $Bundle.Pin.metadataSha256 }
    )
    foreach ($file in $files) {
        $target = Join-Path $DataRoot $file.Name
        Assert-FabricLiftNoReparsePath $target 'bootstrap target'
        if (Test-Path -LiteralPath $target -PathType Leaf) {
            if ((Get-FabricLiftHash $target) -cne $file.Hash) {
                throw (New-FabricLiftSafeException 'Existing UOS bootstrap baseline differs from the operator pin.')
            }
        } elseif (Test-Path -LiteralPath $target) {
            throw (New-FabricLiftSafeException 'UOS bootstrap target is not a regular file.')
        }
    }
    $imageStore = Join-Path $DataRoot 'ImageStoreShare'
    Assert-FabricLiftNoReparsePath $imageStore 'image store path'
    if ((Test-Path -LiteralPath $imageStore) -and -not (Test-Path -LiteralPath $imageStore -PathType Container)) {
        throw (New-FabricLiftSafeException 'Image store target is not a directory.')
    }
    foreach ($file in $files) {
        $target = Join-Path $DataRoot $file.Name
        if (-not (Test-Path -LiteralPath $target)) { [IO.File]::Copy($file.Source, $target) }
    }
    if (-not (Test-Path -LiteralPath $imageStore)) {
        [void](New-Item -ItemType Directory -Path $imageStore)
    }
}

function Start-FabricLiftHostBounded {
    $service = Get-Service -Name FabricHostSvc -ErrorAction Stop
    if ($service.Status -cne 'Running') {
        Start-Service -Name FabricHostSvc -ErrorAction Stop
        (Get-Service -Name FabricHostSvc).WaitForStatus('Running', [TimeSpan]::FromMinutes(2))
    }
}

function Assert-FabricLiftObservationTopology {
    param($Observation, $NodeTypes, [string] $ExpectedManifestSha256)
    if ($Observation.manifestSha256 -ine $ExpectedManifestSha256) {
        throw (New-FabricLiftSafeException 'Observed manifest does not match the operator pin.')
    }
    $expected = New-FabricLiftExpectedTopology $NodeTypes
    if (@($Observation.nodes).Count -ne $expected.Nodes.Count) {
        throw (New-FabricLiftSafeException 'Live node count does not match the operator topology.')
    }
    foreach ($node in $expected.Nodes) {
        $matches = @($Observation.nodes | Where-Object {
            $_.name -ceq $node.name -and $_.nodeType -ceq $node.type -and $_.ipOrFqdn -ceq $node.ip
        })
        if ($matches.Count -ne 1) {
            throw (New-FabricLiftSafeException 'Live node topology does not match the operator topology.')
        }
    }
}

function Invoke-FabricLiftBundle {
    param($Request)
    $roots = Resolve-FabricLiftOperationRoots $Request
    $endpoint = ConvertTo-FabricLiftEndpoint (Get-FabricLiftProperty $Request 'endpoint') -RequireDefault
    $nodeTypes = @(ConvertTo-FabricLiftNodeTypes (Get-FabricLiftProperty $Request 'nodeTypes'))
    $bundle = New-FabricLiftBundle $Request $nodeTypes $roots.WorkRoot $roots.DataRoot $roots.LogRoot
    [pscustomobject][ordered]@{
        health = ''
        uosHealth = ''
        nodes = @()
        applications = @()
        manifestSha256 = $bundle.Pin.manifestSha256
        bundlePath = $bundle.BundlePath
    }
}

function ConvertTo-FabricLiftApplicationParameters {
    param($Value)
    $result = @{}
    if ($null -eq $Value) { return $result }
    if ($Value -is [Collections.IDictionary]) {
        foreach ($key in $Value.Keys) { $result[[string] $key] = [string] $Value[$key] }
        return $result
    }
    foreach ($item in @($Value)) {
        $key = Get-FabricLiftProperty $item 'Key'
        $val = Get-FabricLiftProperty $item 'Value'
        if ($null -eq $key) { $key = Get-FabricLiftProperty $item 'Name' }
        if ($null -ne $key) { $result[[string] $key] = [string] $val }
    }
    return $result
}

function Test-FabricLiftParameterSetEqual {
    param([hashtable] $Expected, [hashtable] $Actual)
    if ($Expected.Count -ne $Actual.Count) { return $false }
    foreach ($key in $Expected.Keys) {
        if (-not $Actual.ContainsKey($key) -or $Actual[$key] -cne $Expected[$key]) { return $false }
    }
    return $true
}

function Get-FabricLiftDeploymentMarkerPath {
    param([string] $WorkRoot, [string] $ApplicationName, [string] $Generation)
    $hash = Get-FabricLiftTextHash $ApplicationName
    if ($Generation) {
        return Join-Path (Get-FabricLiftGenerationPath $WorkRoot $Generation) "Deployments\$hash.json"
    }
    return Join-Path $WorkRoot "FabricLiftDeployments\$hash.json"
}

function Get-FabricLiftDeploymentWorkRoot {
    param($Request, [string] $Pin)
    if ($null -eq (Get-FabricLiftProperty $Request 'workRoot') -and
        $null -eq (Get-FabricLiftProperty $Request 'dataRoot') -and $null -eq (Get-FabricLiftProperty $Request 'logRoot')) {
        return [pscustomobject]@{
            WorkRoot = Resolve-FabricLiftLocalPath (Join-Path $env:LOCALAPPDATA "FabricLift\$Pin") 'existing workRoot'
            DataRoot = ''
            LogRoot = ''
        }
    }
    return Resolve-FabricLiftOperationRoots $Request
}

function Get-FabricLiftObservedDeployment {
    param($Application, [string] $WorkRoot, [string] $StoreRoot, [string] $Pin, [string] $Id, [DateTime] $Deadline,
        [string] $Generation)
    $name = [string] $Application.ApplicationName
    $marker = if ($Generation) {
        $state = Get-FabricLiftDedicatedState
        if ($null -eq $state -or $state.phase -cne 'completed' -or $state.generation -cne $Generation -or
            $state.workRoot -cne $WorkRoot -or $state.manifestSha256 -cne $Pin) { return }
        Get-FabricLiftDedicatedDeployment $state $name
    } else {
        Read-FabricLiftJsonObject (Get-FabricLiftDeploymentMarkerPath $WorkRoot $name) 'Deployment marker'
    }
    if ($null -eq $marker -or $marker.schemaVersion -ne 3 -or $marker.completed -isnot [bool] -or
        -not $marker.completed -or $marker.imagePath -cne "FabricLift/$Id" -or $marker.manifestSha256 -cne $Pin -or
        $marker.applicationName -cne $name -or $marker.applicationType -cne $Application.ApplicationTypeName -or
        $marker.applicationTypeVersion -cne $Application.ApplicationTypeVersion) {
        return $null
    }
    $instance = Get-FabricLiftNativeApplicationId $StoreRoot $name $marker.applicationType `
        $marker.applicationTypeVersion -WithFileIdentity:([bool] $Generation)
    if ($Generation) {
        if ($instance.NativeId -cne $marker.nativeApplicationId -or $instance.FileId -cne $marker.nativeInstanceFileId) { return }
    } elseif ($instance -cne $marker.nativeApplicationId) { return }
    [xml] $manifest = Get-ServiceFabricApplicationManifest -ApplicationTypeName $marker.applicationType `
        -ApplicationTypeVersion $marker.applicationTypeVersion -TimeoutSec (Get-FabricLiftRemainingTimeout $Deadline) -ErrorAction Stop
    if ((Get-FabricLiftXmlHash $manifest) -cne $marker.applicationManifestSha256) { return $null }
    if ($Generation -and (Get-FabricLiftNativeRegistrationId $StoreRoot $marker.applicationType `
            $marker.applicationTypeVersion $marker.applicationManifestSha256) -cne $marker.nativeRegistrationId) { return }
    $actual = Get-FabricLiftManifestDefaults $manifest
    $overrides = ConvertTo-FabricLiftApplicationParameters $Application.ApplicationParameters
    foreach ($key in $overrides.Keys) { $actual[$key] = $overrides[$key] }
    if ((Get-FabricLiftParameterHash $actual) -cne $marker.parametersSha256) { return $null }

    $services = @(foreach ($service in $manifest.DocumentElement.SelectNodes(
            '*[local-name()="DefaultServices"]/*[local-name()="Service" or local-name()="ServiceGroup"]')) {
        $serviceName = $service.GetAttribute('Name')
        if ($serviceName -match '^\[([^\]]+)\]$') { $serviceName = $actual[$Matches[1]] }
        if ([string]::IsNullOrWhiteSpace($serviceName)) {
            throw (New-FabricLiftSafeException 'Could not resolve a default service name.')
        }
        [string] [uri] "$name/$serviceName"
    })
    return [pscustomobject]@{ Id = $Id; DefaultServices = $services }
}

function Get-FabricLiftNativeApplicationId {
    param([string] $StoreRoot, [string] $Name, [string] $TypeName, [string] $TypeVersion, [switch] $WithFileIdentity)
    # Pinned StoreLayoutSpecification.GetApplicationInstanceFile uses this layout.
    # The query cmdlet exposes the name URI but not the native incarnation ID.
    $appsRoot = Join-Path $StoreRoot "Store\$TypeName\apps"
    Assert-FabricLiftNoReparsePath $appsRoot 'application instances'
    $ids = @(foreach ($directory in Get-ChildItem -LiteralPath $appsRoot -Directory -Force -ErrorAction Stop) {
        $instancePath = Join-Path $directory.FullName 'ApplicationInstance.1.xml'
        Assert-FabricLiftNoReparsePath $instancePath 'application instance manifest'
        if (-not (Test-Path -LiteralPath $instancePath -PathType Leaf)) { continue }
        $instance = (Read-FabricLiftXmlFile $instancePath).DocumentElement
        if ($instance.LocalName -ne 'ApplicationInstance' -or
            $instance.GetAttribute('NameUri') -cne $Name) { continue }
        if ($instance.GetAttribute('Version') -cne '1' -or
            $instance.GetAttribute('ApplicationTypeName') -cne $TypeName -or
            $instance.GetAttribute('ApplicationTypeVersion') -cne $TypeVersion -or
            $instance.GetAttribute('ApplicationId') -cne $directory.Name) {
            throw (New-FabricLiftSafeException 'Application instance identity differs from the requested application.')
        }
        if ($WithFileIdentity) {
            $versions = @(Get-ChildItem -LiteralPath $directory.FullName -Force -Filter 'ApplicationInstance.*.xml' -ErrorAction Stop)
            if ($versions.Count -ne 1 -or $versions[0].Name -cne 'ApplicationInstance.1.xml') {
                throw (New-FabricLiftSafeException 'Dedicated application instance version changed.')
            }
            [pscustomobject]@{ NativeId = $directory.Name; FileId = Get-FabricLiftNativeStoreFileId $StoreRoot $instancePath }
        } else {
            $directory.Name
        }
    })
    if ($ids.Count -ne 1) {
        throw (New-FabricLiftSafeException 'Could not verify a unique native application instance ID.')
    }
    return $ids[0]
}

function Get-FabricLiftParameterHash {
    param([hashtable] $Parameters)
    $ordered = [ordered]@{}
    foreach ($key in @($Parameters.Keys | Sort-Object)) { $ordered[$key.ToUpperInvariant()] = $Parameters[$key] }
    return Get-FabricLiftTextHash (ConvertTo-FabricLiftJson $ordered)
}

function Resolve-FabricLiftManifestPin {
    param($Request, [switch] $Required)
    $pin = Get-FabricLiftString (Get-FabricLiftProperty $Request 'manifestSha256') `
        'manifestSha256' -Required:$Required -MaximumLength 64
    if ($null -eq $pin) { return $null }
    if ($pin -notmatch '^[A-Fa-f0-9]{64}$') {
        throw (New-FabricLiftSafeException 'manifestSha256 must be one SHA-256 hexadecimal value.')
    }
    return $pin.ToUpperInvariant()
}

function Publish-FabricLiftImagePackage {
    param([string] $StoreRoot, [string] $ImageName, [string] $UploadPath, [string] $TreeHash)
    if ((Get-FabricLiftDirectoryHash $UploadPath) -cne $TreeHash) {
        throw (New-FabricLiftSafeException 'The staged image package differs from the validated source.')
    }
    $destination = Join-Path $StoreRoot $ImageName
    Assert-FabricLiftNoReparsePath $destination 'image package destination'
    if (Test-Path -LiteralPath $destination) {
        throw (New-FabricLiftSafeException 'Image store package path is already occupied.')
    }
    $parent = [IO.Directory]::CreateDirectory((Split-Path -Parent $destination))
    $stage = Join-Path $parent.FullName ("stage-$([guid]::NewGuid().ToString('N'))")
    [void](New-Item -ItemType Directory -Path $stage)
    foreach ($item in Get-ChildItem -LiteralPath $UploadPath -Force) {
        Copy-Item -LiteralPath $item.FullName -Destination $stage -Recurse
    }
    if ((Get-FabricLiftDirectoryHash $stage) -cne $TreeHash) {
        throw (New-FabricLiftSafeException 'The image store staging copy differs from the validated source.')
    }
    # The SDK cmdlet uses AtomicCopy (overwrite), even without -Force.
    # Same-volume directory rename never replaces a preexisting destination.
    [IO.Directory]::Move($stage, $destination)
}

function Get-FabricLiftProvisionedManifestHash {
    param([xml] $Manifest, [string] $TypeName, [string] $CodePath)
    # ImageBuilder reserializes these schemas (including dropping explicit default attributes).
    if ($CodePath) {
        $modelPath = Join-Path $CodePath 'System.Fabric.Management.ServiceModel.dll'
        Assert-FabricLiftNoReparsePath $modelPath 'Service Fabric service model assembly'
        [void][Reflection.Assembly]::LoadFrom($modelPath)
    }
    $schema = [type] "System.Fabric.Management.ServiceModel.$TypeName"
    $serializer = New-Object Xml.Serialization.XmlSerializer($schema)
    $reader = New-Object Xml.XmlNodeReader($Manifest)
    $stream = New-Object IO.MemoryStream
    try {
        $model = $serializer.Deserialize($reader)
        if ($TypeName -ceq 'ApplicationManifestType') {
            $management = Join-Path $CodePath 'System.Fabric.Management.dll'
            Assert-FabricLiftNoReparsePath $management 'ImageBuilder assembly'
            $assembly = [Reflection.Assembly]::LoadFrom($management)
            $sorter = $assembly.GetType('System.Fabric.Management.ImageBuilder.ImageBuilderSorterUtility', $true)
            $sort = $sorter.GetMethod('SortApplicationManifestType', [Reflection.BindingFlags]'Static,Public,NonPublic',
                $null, [type[]]@($schema), $null)
            if ($null -eq $sort -or $sort.ReturnType -ne [void]) {
                throw (New-FabricLiftSafeException 'Pinned ImageBuilder manifest sorter is unavailable.')
            }
            [void]$sort.Invoke($null, [object[]]@($model))
        }
        $serializer.Serialize($stream, $model)
        $stream.Position = 0
        $normalized = New-Object Xml.XmlDocument
        $normalized.XmlResolver = $null
        $normalized.Load($stream)
        return Get-FabricLiftXmlHash $normalized
    } finally {
        $stream.Dispose()
        $reader.Dispose()
    }
}

function Assert-FabricLiftRegisteredPackage {
    param([string] $StoreRoot, [string] $ImageName, [string] $Source, [string] $TreeHash, $Identity,
        [DateTime] $Deadline, [string] $ApplicationManifestHash, [string] $ImageTreeHash = $TreeHash)
    $uploaded = Join-Path $StoreRoot $ImageName
    if ((Get-FabricLiftDirectoryHash $uploaded) -cne $ImageTreeHash -or
        (Get-FabricLiftDirectoryHash $Source) -cne $TreeHash) {
        throw (New-FabricLiftSafeException 'Image store package content differs from the deployment marker.')
    }
    $app = Read-FabricLiftXmlFile (Join-Path $uploaded 'ApplicationManifest.xml')
    [xml] $registered = Get-ServiceFabricApplicationManifest -ApplicationTypeName $Identity.TypeName `
        -ApplicationTypeVersion $Identity.TypeVersion -TimeoutSec (Get-FabricLiftRemainingTimeout $Deadline)
    if ($ApplicationManifestHash -cne (Get-FabricLiftXmlHash $registered)) {
        throw (New-FabricLiftSafeException 'Registered application manifest differs from the uploaded package.')
    }

    # Validate provisioned files, not just the retained upload or a name/version collision.
    $imports = $app.DocumentElement.SelectNodes('*[local-name()="ServiceManifestImport"]/*[local-name()="ServiceManifestRef"]')
    if ($imports.Count -eq 0) { return }
    $type = [System.Fabric.FabricClient].Assembly.GetType('System.Fabric.Common.ImageModel.StoreLayoutSpecification', $true)
    $flags = [Reflection.BindingFlags]'Static,Instance,Public,NonPublic'
    $layout = $type.GetMethod('Create', $flags).Invoke($null, @())
    # The layout adds its own Store directory.
    [void]$type.GetMethod('SetRoot', $flags).Invoke($layout, [string[]]@($StoreRoot))
    foreach ($import in $imports) {
        $serviceName = $import.GetAttribute('ServiceManifestName')
        $serviceVersion = $import.GetAttribute('ServiceManifestVersion')
        $serviceRoot = Join-Path $uploaded $serviceName
        $provisioned = $type.GetMethod('GetServiceManifestFile', $flags).Invoke($layout, [string[]]@($Identity.TypeName, $serviceName, $serviceVersion))
        $service = Read-FabricLiftXmlFile (Join-Path $serviceRoot 'ServiceManifest.xml')
        if ((Get-FabricLiftProvisionedManifestHash $service 'ServiceManifestType') -cne
            (Get-FabricLiftXmlHash (Read-FabricLiftXmlFile $provisioned))) {
            throw (New-FabricLiftSafeException 'Provisioned service manifest differs from the uploaded package.')
        }
        foreach ($kind in @('Code', 'Config', 'Data')) {
            foreach ($package in $service.DocumentElement.SelectNodes("*[local-name()='${kind}Package']")) {
                $name = $package.GetAttribute('Name')
                $version = $package.GetAttribute('Version')
                $from = Join-Path $serviceRoot $name
                $to = $type.GetMethod("Get${kind}PackageFolder", $flags).Invoke($layout, [string[]]@($Identity.TypeName, $serviceName, $name, $version))
                Assert-FabricLiftNoReparsePath $to 'provisioned package path'
                if (Test-Path -LiteralPath $from -PathType Container) {
                    $matches = (Get-FabricLiftDirectoryHash $from) -ceq (Get-FabricLiftDirectoryHash $to)
                } else {
                    $fromArchive = $type.GetMethod('GetSubPackageArchiveFile', $flags).Invoke($layout, [string[]]@($from))
                    $toArchive = $type.GetMethod('GetSubPackageArchiveFile', $flags).Invoke($layout, [string[]]@($to))
                    Assert-FabricLiftNoReparsePath $toArchive 'provisioned package archive'
                    $matches = (Get-FabricLiftHash $fromArchive) -ceq (Get-FabricLiftHash $toArchive)
                }
                if (-not $matches) {
                    throw (New-FabricLiftSafeException 'Provisioned package bytes differ from the uploaded package.')
                }
            }
        }
    }
}

function Resolve-FabricLiftPackageParameters {
    param($Identity, [hashtable] $Parameters)
    $resolved = $Identity.Defaults.Clone()
    foreach ($name in $Parameters.Keys) {
        if (-not $resolved.ContainsKey($name)) {
            throw (New-FabricLiftSafeException 'An application parameter is not declared by the package.')
        }
        $resolved[$name] = $Parameters[$name]
    }
    return $resolved
}

function Assert-FabricLiftNativePackage {
    param([string] $Path, [hashtable] $EffectiveParameters)
    $valid = Test-ServiceFabricApplicationPackage -ApplicationPackagePath $Path -ApplicationParameter $EffectiveParameters
    if ($valid -isnot [bool] -or -not $valid) {
        throw (New-FabricLiftSafeException 'Service Fabric application package validation failed.')
    }
}

function Invoke-FabricLiftValidatePackage {
    param($Request)
    $null = Resolve-FabricLiftApplicationName $Request
    $parameters = ConvertTo-FabricLiftParameters (Get-FabricLiftProperty $Request 'parameters')
    $source = Get-FabricLiftProperty $Request 'packagePath'
    $snapshot = Get-FabricLiftProperty $Request 'snapshotPackage'
    if ($null -ne $snapshot -and $snapshot -isnot [bool]) {
        throw (New-FabricLiftSafeException 'snapshotPackage must be a Boolean.')
    }
    $copy = if ($snapshot) {
        Copy-FabricLiftPackageSnapshot $source (Join-Path $PSScriptRoot "validate-$([guid]::NewGuid().ToString('N'))")
    }
    if ($null -ne $copy) { $source = $copy.Path }
    # Pinned deployment reuses the verified archive extraction in this private host directory.
    $expanded = Expand-FabricLiftApplicationPackage $source $PSScriptRoot
    if ($null -ne $copy -and $expanded.Hash -cne $copy.Hash) {
        throw (New-FabricLiftSafeException 'Private package changed before offline validation.')
    }
    $identity = Get-FabricLiftApplicationManifestIdentity $expanded.Path
    $effective = Resolve-FabricLiftPackageParameters $identity $parameters
    $install = Resolve-FabricLiftSdkInstall
    $modulePath = Join-Path $install.CodePath 'ServiceFabric.psd1'
    Assert-FabricLiftNoReparsePath $modulePath 'Service Fabric module'
    Import-Module -Name $modulePath -Force
    Assert-FabricLiftNativePackage $expanded.Path $effective
    Assert-FabricLiftPackageUnchanged $expanded
    [pscustomobject]@{
        packageSha256 = $expanded.Hash
        packageTreeSha256 = $expanded.TreeHash
        packageTypeName = $identity.TypeName
        packageTypeVersion = $identity.TypeVersion
        # Windows PowerShell serializes an empty branch as {}, not JSON null.
        packagePath = if ($null -ne $copy) { $copy.Path } else { $null }
    }
}

function Invoke-FabricLiftDeploy {
    param($Request)
    $deadline = [DateTime]::UtcNow.AddMinutes(13)
    $endpoint = ConvertTo-FabricLiftEndpoint (Get-FabricLiftProperty $Request 'endpoint') -RequireDefault
    $nodeTypes = @(ConvertTo-FabricLiftNodeTypes (Get-FabricLiftProperty $Request 'nodeTypes'))
    $pin = Resolve-FabricLiftManifestPin $Request -Required
    $roots = Get-FabricLiftDeploymentWorkRoot $Request $pin
    $applicationName = Resolve-FabricLiftApplicationName $Request
    $parameters = ConvertTo-FabricLiftParameters (Get-FabricLiftProperty $Request 'parameters')
    $packageSource = Get-FabricLiftString (Get-FabricLiftProperty $Request 'packagePath') `
        'packagePath' -Required -MaximumLength 4096
    $install = Resolve-FabricLiftSdkInstall
    $mutex = Open-FabricLiftHostMutex
    try {
        $generation = Get-FabricLiftProperty $Request 'generationId'
        $deploymentRoot = Get-FabricLiftDeploymentGenerationRoot $Request $roots $pin
        $dedicated = if ($generation) { Get-FabricLiftDedicatedState }
        $active = @{ Endpoint = $endpoint; ExpectedManifestSha256 = $pin; NodeTypes = $nodeTypes
            DataRoot = $roots.DataRoot; LogRoot = $roots.LogRoot; WorkRoot = $roots.WorkRoot; Deadline = $deadline }
        if ($null -ne $dedicated) {
            $active.DataRoot = $dedicated.dataRoot
            $active.LogRoot = $dedicated.logRoot
        }
        $null = Assert-FabricLiftActiveManifest @active
        $packagePin = Get-FabricLiftProperty $Request 'packageSha256'
        $treePin = Get-FabricLiftProperty $Request 'packageTreeSha256'
        $expanded = Expand-FabricLiftApplicationPackage $packageSource $PSScriptRoot
        if (($null -ne $packagePin -or $null -ne $treePin) -and
            ($packagePin -isnot [string] -or $expanded.Hash -cne $packagePin -or
             $treePin -isnot [string] -or $expanded.TreeHash -cne $treePin)) {
            throw (New-FabricLiftSafeException 'Package changed after offline validation.')
        }
        . Connect-FabricLiftCluster $endpoint -Deadline $deadline
        $identity = Get-FabricLiftApplicationManifestIdentity $expanded.Path
        $resolved = Resolve-FabricLiftPackageParameters $identity $parameters
        Assert-FabricLiftNativePackage $expanded.Path $resolved
        Assert-FabricLiftPackageUnchanged $expanded
        $sourceManifest = Read-FabricLiftXmlFile (Join-Path $expanded.Path 'ApplicationManifest.xml')
        $applicationManifestHash = Get-FabricLiftProvisionedManifestHash $sourceManifest 'ApplicationManifestType' $install.CodePath
        $parameterHash = Get-FabricLiftParameterHash $resolved
        $treeHash = $expanded.TreeHash
        $ready = Wait-FabricLiftObservationReady $endpoint -ExpectedManifestSha256 $pin -Deadline $deadline
        Assert-FabricLiftObservationTopology $ready $nodeTypes $pin
        $existingApps = @(Get-ServiceFabricApplication -ApplicationName $applicationName `
            -TimeoutSec (Get-FabricLiftRemainingTimeout $deadline))
        $markerPath = Get-FabricLiftDeploymentMarkerPath $roots.WorkRoot $applicationName $generation
        Assert-FabricLiftNoReparsePath $markerPath 'deployment marker path'
        $marker = if ($null -ne $dedicated) {
            Get-FabricLiftDedicatedDeployment $dedicated $applicationName
        } else {
            Read-FabricLiftJsonObject $markerPath 'Deployment marker'
        }
        $id = [guid]::NewGuid().ToString('N')
        $intent = [pscustomobject][ordered]@{
            schemaVersion = 3
            manifestSha256 = $pin
            packageSha256 = $expanded.Hash
            treeSha256 = $treeHash
            applicationName = $applicationName
            applicationType = $identity.TypeName
            applicationTypeVersion = $identity.TypeVersion
            applicationManifestSha256 = $applicationManifestHash
            nativeApplicationId = ''
            parametersSha256 = $parameterHash
            imagePath = "FabricLift/$id"
            completed = $false
        }

        $registered = @(Get-ServiceFabricApplicationType `
            -ApplicationTypeName $identity.TypeName `
            -ApplicationTypeVersion $identity.TypeVersion -TimeoutSec (Get-FabricLiftRemainingTimeout $deadline))
        if ($null -ne $marker) {
            if ($marker.schemaVersion -ne 3 -or $marker.completed -isnot [bool] -or -not $marker.completed -or
                $marker.imagePath -cnotmatch '^FabricLift/[a-f0-9]{32}$') {
                throw (New-FabricLiftSafeException 'Interrupted or unverifiable deployment. No registration will be adopted.')
            }
            if ($expanded.ArchivePath -and $marker.treeSha256 -cne $treeHash) {
                # Reconstruct the old image hash without putting cache metadata in the package.
                $pinJson = ConvertTo-FabricLiftSourcePinJson $expanded.Hash $treeHash
                $intent.treeSha256 = Get-FabricLiftDirectoryHash $expanded.Path -LegacySourcePinHash (Get-FabricLiftTextHash $pinJson)
            }
            foreach ($field in @('manifestSha256', 'packageSha256', 'treeSha256', 'parametersSha256',
                    'applicationType', 'applicationTypeVersion', 'applicationName', 'applicationManifestSha256')) {
                if ($marker.$field -cne $intent.$field) {
                    throw (New-FabricLiftSafeException 'Deployment marker does not match the requested deployment.')
                }
            }
            if ($existingApps.Count -ne 1 -or $registered.Count -ne 1 -or
                [string] $existingApps[0].ApplicationTypeName -cne $identity.TypeName -or
                [string] $existingApps[0].ApplicationTypeVersion -cne $identity.TypeVersion -or
                [string] $registered[0].ApplicationTypeName -cne $identity.TypeName -or
                [string] $registered[0].ApplicationTypeVersion -cne $identity.TypeVersion) {
                throw (New-FabricLiftSafeException 'The owned application or registration is missing or mismatched.')
            }
            $actual = $identity.Defaults.Clone()
            $overrides = ConvertTo-FabricLiftApplicationParameters $existingApps[0].ApplicationParameters
            foreach ($name in $overrides.Keys) { $actual[$name] = $overrides[$name] }
            if (-not (Test-FabricLiftParameterSetEqual $resolved $actual)) {
                throw (New-FabricLiftSafeException 'Existing application parameters differ from the deployment marker.')
            }
            $imageName = [string] $marker.imagePath
        } else {
            if ($existingApps.Count -ne 0 -or $registered.Count -ne 0) {
                throw (New-FabricLiftSafeException 'An application or type registration already exists without ownership proof.')
            }
            $imageName = $intent.imagePath
            $stage = Join-Path $deploymentRoot "FabricLiftDeployments\stage-$id"
            if (Test-FabricLiftPathContains $expanded.Path $stage) {
                throw (New-FabricLiftSafeException 'Deployment staging cannot be inside the source package.')
            }
            [void](New-Item -ItemType Directory -Path $stage)
            try {
                $null = Copy-ServiceFabricApplicationPackage -ApplicationPackagePath $expanded.Path `
                    -ImageStoreConnectionString "file:$stage" -ApplicationPackagePathInImageStore 'package' `
                    -TimeoutSec (Get-FabricLiftRemainingTimeout $deadline 120) -ErrorAction Stop
                $upload = Join-Path $stage 'package'
                if ((Get-FabricLiftDirectoryHash $upload) -cne $treeHash) {
                    throw (New-FabricLiftSafeException 'The staged image package differs from the validated source.')
                }
                Write-FabricLiftUtf8File $markerPath (ConvertTo-FabricLiftJson $intent) -CreateNew
                $null = Assert-FabricLiftActiveManifest @active -ImageStoreAction {
                    param($storeRoot)
                    $typeStore = Join-Path (Join-Path $storeRoot 'Store') $identity.TypeName
                    Assert-FabricLiftNoReparsePath $typeStore 'provisioned application path'
                    if (Test-Path -LiteralPath $typeStore) {
                        throw (New-FabricLiftSafeException 'Provisioned content already exists for this application type.')
                    }
                    Publish-FabricLiftImagePackage $storeRoot $imageName $upload $treeHash
                }
            } finally {
                Remove-Item -LiteralPath $stage -Recurse -Force
            }
            $null = Register-ServiceFabricApplicationType -ApplicationPathInImageStore $imageName `
                -ApplicationPackageCleanupPolicy Manual -TimeoutSec (Get-FabricLiftRemainingTimeout $deadline 480) -ErrorAction Stop
        }

        $identityCheck = @{}
        $null = Assert-FabricLiftActiveManifest @active -ImageStoreAction {
            param($storeRoot)
            Assert-FabricLiftRegisteredPackage $storeRoot $imageName $expanded.Path $treeHash $identity $deadline `
                $applicationManifestHash -ImageTreeHash $intent.treeSha256
            if ($null -ne $dedicated) {
                $identityCheck.RegistrationId = Get-FabricLiftNativeRegistrationId $storeRoot $identity.TypeName `
                    $identity.TypeVersion $applicationManifestHash
                if ($null -ne $marker -and $marker.nativeRegistrationId -cne $identityCheck.RegistrationId) {
                    throw (New-FabricLiftSafeException 'The native registration differs from the deployment receipt.')
                }
            }
        }
        if ($null -eq $marker) {
            $null = New-ServiceFabricApplication -ApplicationName $applicationName -ApplicationTypeName $identity.TypeName `
                -ApplicationTypeVersion $identity.TypeVersion -ApplicationParameter $resolved `
                -TimeoutSec (Get-FabricLiftRemainingTimeout ($deadline.AddSeconds(-30)) 120) -ErrorAction Stop
        }
        $null = Assert-FabricLiftActiveManifest @active -SkipSdkValidation -ImageStoreAction {
            param($storeRoot)
            $instance = Get-FabricLiftNativeApplicationId $storeRoot $applicationName $identity.TypeName `
                $identity.TypeVersion -WithFileIdentity:($null -ne $dedicated)
            if ($null -ne $dedicated) {
                $identityCheck.NativeId = $instance.NativeId
                $identityCheck.InstanceFileId = $instance.FileId
            } else {
                $identityCheck.NativeId = $instance
            }
            if ($null -ne $dedicated -and $identityCheck.RegistrationId -cne
                (Get-FabricLiftNativeRegistrationId $storeRoot $identity.TypeName $identity.TypeVersion $applicationManifestHash)) {
                throw (New-FabricLiftSafeException 'The native registration changed during deployment.')
            }
        }
        if ($null -eq $marker) {
            $intent.nativeApplicationId = $identityCheck.NativeId
            if ($null -ne $dedicated) {
                $intent | Add-Member -NotePropertyMembers @{
                    nativeRegistrationId = $identityCheck.RegistrationId
                    nativeInstanceFileId = $identityCheck.InstanceFileId
                }
            }
            $intent.completed = $true
            $commitPath = "$markerPath.$id"
            Write-FabricLiftUtf8File $commitPath (ConvertTo-FabricLiftJson $intent) -CreateNew
            [IO.File]::Replace($commitPath, $markerPath, [NullString]::Value)
            if ($null -ne $dedicated) {
                $dedicated.deploymentReceipts = @($dedicated.deploymentReceipts) + [pscustomobject]@{
                    applicationName = $applicationName
                    id = Assert-FabricLiftProtectedFile $markerPath
                    sha256 = Get-FabricLiftHash $markerPath
                }
                Set-FabricLiftDedicatedState $dedicated
            }
        } elseif ($marker.nativeApplicationId -cne $identityCheck.NativeId -or
            ($null -ne $dedicated -and $marker.nativeInstanceFileId -cne $identityCheck.InstanceFileId)) {
            throw (New-FabricLiftSafeException 'The native application instance differs from the deployment marker.')
        }
        $deploymentId = $imageName.Substring('FabricLift/'.Length)
        $owned = @{}
        $owned[$applicationName] = $deploymentId
        $observation = Wait-FabricLiftObservationReady $endpoint $applicationName `
            -ExpectedManifestSha256 $pin -Deadline $deadline -RequireApplication `
            -WorkRoot $roots.WorkRoot -OwnedDeployments $owned -Generation $generation
        if ($null -ne $observation) {
            try {
                Assert-FabricLiftObservationTopology $observation $nodeTypes $pin
            } catch [InvalidOperationException] {
                $observation = $null
            }
        }
        if ($null -eq $observation) {
            $observation = [pscustomobject][ordered]@{
                health = 'Unknown'; uosHealth = 'Unknown'; nodes = @(); applications = @()
                manifestSha256 = $pin; bundlePath = ''
            }
        }
        if (@($observation.applications).Count -ne 1 -or $observation.applications[0].deploymentId -cne $deploymentId) {
            # Submission/ownership checks succeeded. A readiness deadline does not erase ownership,
            # but only a subsequent verified observation can mark this application healthy.
            $observation.applications = @([pscustomobject][ordered]@{
                name = $applicationName; health = 'Unknown'; replicas = @(); ready = $false; deploymentId = $deploymentId
            })
        }
        $observation.bundlePath = ''
        return $observation
    } finally {
        Close-FabricLiftHostMutex $mutex
    }
}

function Invoke-FabricLiftObserve {
    param($Request)
    $endpoint = ConvertTo-FabricLiftEndpoint (Get-FabricLiftProperty $Request 'endpoint')
    $pin = Resolve-FabricLiftManifestPin $Request
    $deployments = Get-FabricLiftProperty $Request 'ownedDeployments'
    if ($null -eq $deployments) { return Get-FabricLiftObservation $endpoint -ExpectedManifestSha256 $pin }
    if (-not $pin -or $deployments -isnot [pscustomobject]) {
        throw (New-FabricLiftSafeException 'Owned deployment observation requires a manifest pin and deployment IDs.')
    }
    $owned = @{}
    foreach ($entry in $deployments.PSObject.Properties) {
        if ($entry.Value -isnot [string] -or $entry.Value -cnotmatch '^[a-f0-9]{32}$') {
            throw (New-FabricLiftSafeException 'Deployment ID is invalid.')
        }
        $owned[$entry.Name] = $entry.Value
    }
    $roots = Get-FabricLiftDeploymentWorkRoot $Request $pin
    $null = Get-FabricLiftDeploymentGenerationRoot $Request $roots $pin
    return Get-FabricLiftObservation $endpoint -ExpectedManifestSha256 $pin -WorkRoot $roots.WorkRoot `
        -OwnedDeployments $owned -Generation (Get-FabricLiftProperty $Request 'generationId')
}

function Invoke-FabricLiftRequest {
    param($Request)
    $operation = Get-FabricLiftProperty $Request 'operation'
    if ($operation -cne 'fresh') { $null = Get-FabricLiftOverwrite $Request }
    switch ($operation) {
        'observe' { return Invoke-FabricLiftObserve $Request }
        'bundle' { return Invoke-FabricLiftBundle $Request }
        'fresh' { return Invoke-FabricLiftFresh $Request }
        'deploy' { return Invoke-FabricLiftDeploy $Request }
        'validate' { return Invoke-FabricLiftValidatePackage $Request }
        default { throw (New-FabricLiftSafeException 'Operation is not supported.') }
    }
}
