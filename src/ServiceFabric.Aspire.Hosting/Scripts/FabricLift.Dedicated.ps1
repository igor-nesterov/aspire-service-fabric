Set-StrictMode -Version 2.0
. (Join-Path $PSScriptRoot 'FabricLift.NativeFileSystem.ps1')

function Get-FabricLiftOverwrite {
    param($Request)
    $overwrite = Get-FabricLiftProperty $Request 'overwrite'
    if ($null -eq $overwrite) { return }
    if ((Get-FabricLiftProperty $Request 'operation') -cne 'fresh' -or
        $overwrite -isnot [string] -or $overwrite -cnotin @('configuration', 'force')) {
        throw (New-FabricLiftSafeException 'Overwrite requires a dedicated fresh request and a valid policy.')
    }
    return $overwrite
}

function Assert-FabricLiftAnchorAcl {
    param([string] $Path, [Microsoft.Win32.RegistryKey] $Key)
    if ($null -eq $Key) {
        # WinPS Get-Acl resolves registry -LiteralPath inconsistently. Use the same
        # registry view and API as the state read/write, not an imported provider.
        if ($Path -notmatch '\AHKLM:\\(SOFTWARE(?:\\FabricLiftDedicated)?)\z') {
            throw (New-FabricLiftSafeException 'Invalid dedicated machine state key.')
        }
        $opened = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($Matches[1])
        if ($null -eq $opened) { throw (New-FabricLiftSafeException 'Dedicated machine state key is missing.') }
        try { Assert-FabricLiftAnchorAcl -Key $opened } finally { $opened.Dispose() }
        return
    }
    $acl = $Key.GetAccessControl([Security.AccessControl.AccessControlSections]'Owner, Access')
    $descriptor = [Security.AccessControl.RawSecurityDescriptor]::new($acl.GetSecurityDescriptorBinaryForm(), 0)
    $trusted = @('S-1-5-18', 'S-1-5-32-544',
        'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464') # TrustedInstaller
    if ($null -eq $descriptor.DiscretionaryAcl -or $descriptor.Owner.Value -notin $trusted) {
        throw (New-FabricLiftSafeException 'Dedicated machine state is not administrator-protected.')
    }
    # Raw masks retain GENERIC_WRITE/GENERIC_ALL and ACEs that RegistryAccessRule
    # can omit. CREATOR OWNER is an inheritance placeholder, not a token SID;
    # the concrete inherited SID (if any) is checked on the actual anchor.
    $write = 0x500D0026
    foreach ($ace in $descriptor.DiscretionaryAcl) {
        if ($ace.AceFlags.HasFlag([Security.AccessControl.AceFlags]::InheritOnly)) { continue }
        if ($ace -isnot [Security.AccessControl.CommonAce] -or $ace.IsCallback -or
            ($ace.AceQualifier -eq 'AccessAllowed' -and ($ace.AccessMask -band $write) -and
                $ace.SecurityIdentifier.Value -notin ($trusted + 'S-1-3-0'))) {
            throw (New-FabricLiftSafeException 'Dedicated machine state is not administrator-protected.')
        }
    }
}

function Get-FabricLiftDedicatedState {
    $key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SOFTWARE\FabricLiftDedicated')
    if ($null -eq $key) { return }
    try {
        Assert-FabricLiftAnchorAcl 'HKLM:\SOFTWARE'
        Assert-FabricLiftAnchorAcl -Key $key
        $text = $key.GetValue('Lifecycle')
        if ($text -isnot [string] -or -not $text.StartsWith('{')) {
            throw (New-FabricLiftSafeException 'Dedicated machine state is incomplete.')
        }
        $value = ConvertFrom-Json -InputObject $text -ErrorAction Stop
        if ($value -isnot [pscustomobject] -or (Get-FabricLiftProperty $value 'schemaVersion') -ne 3) {
            throw (New-FabricLiftSafeException 'Dedicated machine state has no supported isolated-generation proof.')
        }
        return $value
    } finally {
        $key.Dispose()
    }
}

function Set-FabricLiftDedicatedState {
    param($Record)
    Assert-FabricLiftAnchorAcl 'HKLM:\SOFTWARE'
    $key = [Microsoft.Win32.Registry]::LocalMachine.CreateSubKey('SOFTWARE\FabricLiftDedicated')
    try {
        Assert-FabricLiftAnchorAcl -Key $key
        $key.SetValue('Lifecycle', (ConvertTo-FabricLiftJson $Record), [Microsoft.Win32.RegistryValueKind]::String)
        $key.Flush()
    } finally {
        $key.Dispose()
    }
}

function Assert-FabricLiftExactDedicatedPath {
    param([string] $Path, [string] $Canonical)
    if (-not [string]::Equals($Path, $Canonical, [StringComparison]::Ordinal) -or $Path.Substring(2) -match '[/:*?"<>|\x00-\x1f]' -or
        $Path -match '(?:[. ]|~[0-9]+)(?:\\|$)') {
        throw (New-FabricLiftSafeException 'Dedicated paths must use exact local names without aliases.')
    }
    $drive = New-Object IO.DriveInfo([IO.Path]::GetPathRoot($Canonical))
    if ($drive.DriveType -ne 'Fixed' -or -not $drive.IsReady -or $drive.DriveFormat -cne 'NTFS') {
        throw (New-FabricLiftSafeException 'Dedicated paths require a fixed local NTFS volume.')
    }
    $current = $Canonical
    while ($current) {
        try {
            [void][IO.File]::GetAttributes($current)
        } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
            $current = [IO.Path]::GetDirectoryName($current)
            continue
        }
        $null = Get-FabricLiftDirectoryId $current
        return
    }
    throw (New-FabricLiftSafeException 'Could not establish dedicated path identity.')
}

function Assert-FabricLiftDedicatedRoots {
    param($Request, $Roots)
    foreach ($name in @('workRoot', 'dataRoot', 'logRoot')) {
        $path = $Roots.$name
        Assert-FabricLiftExactDedicatedPath (Get-FabricLiftProperty $Request $name) $path
        $parent = [IO.Path]::GetDirectoryName($path)
        if ($parent -eq [IO.Path]::GetPathRoot($path)) {
            throw (New-FabricLiftSafeException 'Dedicated roots must be below a dedicated parent directory.')
        }
        foreach ($folder in @('Windows', 'ProgramFiles', 'ProgramFilesX86', 'CommonApplicationData',
                'UserProfile', 'LocalApplicationData', 'ApplicationData')) {
            $systemPath = [Environment]::GetFolderPath($folder)
            if ($systemPath -and ((Test-FabricLiftPathContains $path $systemPath) -or
                ($folder -like 'ProgramFiles*' -or $folder -eq 'Windows') -and
                (Test-FabricLiftPathContains $systemPath $path))) {
                throw (New-FabricLiftSafeException 'Dedicated roots cannot be broad system or profile directories.')
            }
        }
    }
}

function Get-FabricLiftHostSockets {
    $zeroFileTime = [DateTime]::FromFileTimeUtc(0)
    foreach ($protocol in @('tcp', 'udp')) {
        $rows = if ($protocol -eq 'tcp') { Get-NetTCPConnection -ErrorAction Stop } else { Get-NetUDPEndpoint -ErrorAction Stop }
        foreach ($row in $rows) {
            $address = $null
            $port = 0
            if (-not [Net.IPAddress]::TryParse([string] $row.LocalAddress, [ref] $address) -or
                -not [int]::TryParse([string] $row.LocalPort, [ref] $port) -or $port -lt 0 -or $port -gt 65535) {
                throw (New-FabricLiftSafeException 'Could not inspect a host-bound socket.')
            }
            $created = Get-FabricLiftProperty $row 'CreationTime'
            $createdUtc = if ($created -is [DateTime]) { $created.ToUniversalTime() }
            $remote = $null
            $remotePort = 0
            $hasPeer = $protocol -ceq 'tcp' -and
                [Net.IPAddress]::TryParse([string](Get-FabricLiftProperty $row 'RemoteAddress'), [ref] $remote) -and
                [int]::TryParse([string](Get-FabricLiftProperty $row 'RemotePort'), [ref] $remotePort) -and
                $remotePort -ge 1 -and $remotePort -le 65535
            [pscustomobject]@{
                Protocol = $protocol; Address = $address.ToString(); Port = $port
                Owner = Get-FabricLiftProperty $row 'OwningProcess'; State = Get-FabricLiftProperty $row 'State'
                Remote = $(if ($hasPeer) { $remote.ToString() })
                RemotePort = $(if ($hasPeer) { $remotePort })
                # CIM can project a zero FILETIME as a DateTime, not null.
                # Keep malformed timestamps distinct from a missing timestamp.
                Created = if ($null -eq $created -or $createdUtc -eq $zeroFileTime) { '' }
                    elseif ($null -ne $createdUtc -and $createdUtc.Year -gt 1970) {
                        $createdUtc.Ticks.ToString([Globalization.CultureInfo]::InvariantCulture)
                    }
            }
        }
    }
}

function Test-FabricLiftOldLeaseSocket {
    param($Socket, $Topology)
    if ($Socket.Protocol -cne 'tcp' -or $Socket.Owner -ne 4 -or $Socket.State -ne 'Listen' -or -not $Socket.Created) {
        return $false
    }
    foreach ($node in $Topology.Nodes) {
        $type = $Topology.Types | Where-Object name -CEQ $node.type
        if ($Socket.Address -cin @($node.ip, '0.0.0.0', '::') -and $Socket.Port -eq $type.lease) { return $true }
    }
    return $false
}

function Get-FabricLiftHttpRequestQueues {
    $netsh = Join-Path $env:SystemRoot 'System32\netsh.exe'
    $snapshot = @(& $netsh http show servicestate view=requestq verbose=yes)
    if ($LASTEXITCODE -ne 0) {
        throw (New-FabricLiftSafeException 'Could not inspect HTTP.sys request queues.')
    }
    return $snapshot
}

function ConvertFrom-FabricLiftHttpPrefix {
    param([string] $Prefix)
    if ($Prefix -notmatch '\A(https?)://(\[[0-9a-f:.%]+\]|\+|\*|[a-z0-9._-]+)(?::([0-9]{1,5})(?::(\[[0-9a-f:.%]+\]|[0-9.]+))?)?(/[^\s?#\\]*/|/)\z') {
        throw (New-FabricLiftSafeException 'Could not read an HTTP.sys URL prefix.')
    }
    $scheme = $Matches[1]
    $hostName = $Matches[2].Trim('[', ']')
    $port = if ($Matches[3]) { [int] $Matches[3] } elseif ($scheme -ieq 'https') { 443 } else { 80 }
    $binding = $null
    $hostAddress = $null
    if ($port -lt 1 -or $port -gt 65535 -or
        ($Matches[2].StartsWith('[') -and -not [Net.IPAddress]::TryParse($hostName, [ref] $hostAddress)) -or
        ($Matches.ContainsKey(4) -and -not [Net.IPAddress]::TryParse($Matches[4].Trim('[', ']'), [ref] $binding))) {
        throw (New-FabricLiftSafeException 'Could not read an HTTP.sys URL prefix.')
    }
    return [pscustomobject]@{ Scheme = $scheme; Host = $hostName; Port = $port; Binding = $binding; Path = $Matches[5] }
}

function Get-FabricLiftHttpRegistrations {
    # HTTP.sys shares one kernel TCP listener across URL groups. Enumerate every registration
    # on the port, not just the first matching queue. Check declared counts before trusting output.
    $snapshot = [regex]::Split(((Get-FabricLiftHttpRequestQueues) -join "`n"), '(?m)^Request queue name:[ \t]+\S[^\n]*(?:\n|\z)')
    if ($snapshot[0] -notmatch '\A\s*Snapshot of HTTP service state \(Request Queue View\):\s*-+\s*(?:No active request queues\.\s*)?\z' -or
        ($snapshot.Count -gt 1 -and $snapshot[0] -match 'No active request queues\.')) {
        throw (New-FabricLiftSafeException 'Could not read HTTP.sys request queue state.')
    }
    $urlMarker = '(?im)^[ \t]*(?:Number of registered URLs:|Registered URLs:|[a-z][a-z0-9+.-]*://)'
    $groupMarker = '(?im)^[ \t]*URL group ID:'
    $seenGroups = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    for ($index = 1; $index -lt $snapshot.Count; $index++) {
        $groups = [regex]::Split($snapshot[$index], '(?im)^[ \t]*URL group ID:[ \t]+([0-9a-f]{16})[ \t\r]*(?:\n|\z)')
        $header = $groups[0]
        if ($header -match $urlMarker -or $header -match $groupMarker -or $header -match '(?im)^Request queue name:') {
            throw (New-FabricLiftSafeException 'HTTP.sys URL group structure is missing.')
        }
        $counts = [regex]::Matches($header, '(?im)^[ \t]*Number of active processes attached:[ \t]*(\d+)[ \t\r]*$')
        $processLines = [regex]::Matches($header, '(?im)^[ \t]+(?:ID:[ \t]*)?([1-9]\d*)(?:,[^\r\n]*)?[ \t\r]*$')
        $processHeadings = [regex]::Matches($header, '(?im)^[ \t]*(?:Processes|Process IDs):[ \t\r]*$')
        if ($counts.Count -ne 1 -or $processLines.Count -ne [long] $counts[0].Groups[1].Value -or
            $processHeadings.Count -gt 1 -or
            ($processLines.Count -gt 0 -and ($processHeadings.Count -ne 1 -or $processLines[0].Index -lt $processHeadings[0].Index)) -or
            [regex]::Matches($header, '(?im)^[ \t]+ID:').Count -gt $processLines.Count) {
            throw (New-FabricLiftSafeException 'Could not read HTTP.sys request queue processes.')
        }
        $owners = @($processLines | ForEach-Object { [int] $_.Groups[1].Value })
        $controllers = [regex]::Matches($header, '(?im)^[ \t]*Controller process ID:[ \t]*(\d+)(?:,[^\r\n]*)?[ \t\r]*$')
        if ($controllers.Count -gt 1 -or ($header -match '(?im)^\s*Controller process ID:' -and -not $controllers.Count)) {
            throw (New-FabricLiftSafeException 'Could not read HTTP.sys request queue controller.')
        }
        if ($owners.Count -ne @($owners | Select-Object -Unique).Count) {
            throw (New-FabricLiftSafeException 'Duplicate HTTP.sys request queue processes.')
        }
        if ($controllers.Count -and [int] $controllers[0].Groups[1].Value -gt 0) {
            $owners = @($owners + [int] $controllers[0].Groups[1].Value | Select-Object -Unique)
        }
        for ($groupIndex = 1; $groupIndex -lt $groups.Count; $groupIndex += 2) {
            $group = $groups[$groupIndex + 1]
            if (-not $seenGroups.Add($groups[$groupIndex]) -or $group -match $groupMarker -or
                $group -match '(?im)^Request queue name:') {
                throw (New-FabricLiftSafeException 'Ambiguous HTTP.sys URL group structure.')
            }
            $session = [regex]::Split($group, '(?im)^[ \t]*Server session ID:[ \t]+[0-9a-f]{16}[ \t\r]*(?:\n|\z)')
            if ($session.Count -gt 2 -or ($group -match '(?im)^[ \t]*Server session ID:' -and
                ($session.Count -ne 2 -or $session[0] -match '(?im)^[ \t]*Server session ID:' -or
                    $session[1] -match $urlMarker -or $session[1] -match '(?im)^[ \t]*Server session ID:'))) {
                throw (New-FabricLiftSafeException 'Could not read HTTP.sys server session state.')
            }
            $group = $session[0]
            $count = [regex]::Matches($group, '(?im)^[ \t]*Number of registered URLs:[ \t]*(\d+)[ \t\r]*$')
            $parts = [regex]::Split($group, '(?im)^[ \t]*Registered URLs:[ \t\r]*\n')
            $urls = if ($parts.Count -eq 2) { @($parts[1] -split '\r?\n' | Where-Object { $_.Trim() }) }
            $urls = @($urls | Where-Object { $_ })
            if ($count.Count -ne 1 -or $parts.Count -gt 2 -or $urls.Count -ne [long] $count[0].Groups[1].Value -or
                $parts[0] -match '(?im)^[ \t]*(?:Registered URLs:|[a-z][a-z0-9+.-]*://)') {
                throw (New-FabricLiftSafeException 'Could not read all registered HTTP.sys URLs.')
            }
            $active = $true
            foreach ($section in @($header) + $session) {
                $states = [regex]::Matches($section, '(?im)^[ \t]*State:[ \t]*(\S+)[ \t\r]*$')
                if ($states.Count -ne 1 -or $states[0].Groups[1].Value -ine 'Active') { $active = $false }
            }
            foreach ($url in $urls) {
                $prefix = ConvertFrom-FabricLiftHttpPrefix $url.Trim()
                $prefix | Add-Member -NotePropertyMembers @{ Owners = $owners; Active = ($active -and $processLines.Count -gt 0) }
                $prefix
            }
        }
    }
}

function Get-FabricLiftSocketProcess {
    param([int] $Id, [hashtable] $Cache)
    if ($Id -le 4) { return }
    if (-not $Cache.Processes.ContainsKey($Id)) {
        $Cache.Processes[$Id] = Get-CimInstance -ClassName Win32_Process -Filter "ProcessId = $Id" `
            -OperationTimeoutSec 5 -ErrorAction Stop
    }
    $process = $Cache.Processes[$Id]
    if ($null -ne $process -and $process.ProcessId -eq $Id -and $process.CreationDate -is [DateTime] -and
        $process.ExecutablePath) { return $process }
}

function Test-FabricLiftNativeSocketImage {
    param($Process, $Previous, $Node, [string] $RelativeImage, [switch] $ApplicationImage)
    if ($null -eq $Process) { return $false }
    $image = Join-Path $Previous.CodePath $RelativeImage
    Assert-FabricLiftNoReparsePath $image 'installed native socket image'
    if ($Process.ExecutablePath -ieq $image) { return $true }
    $nodeRoot = Join-Path $Previous.Record.dataRoot $Node.name
    if ($ApplicationImage) {
        $appNodeRoot = Join-Path (Join-Path $Previous.Record.dataRoot '_App') $Node.name
        if ($Process.ExecutablePath -ine (Join-Path $appNodeRoot $RelativeImage) -and
            $Process.ExecutablePath -ine (Join-Path $nodeRoot $RelativeImage)) { return $false }
    } elseif (-not (Test-FabricLiftPathContains $nodeRoot $Process.ExecutablePath) -or
        -not $Process.ExecutablePath.EndsWith("\$RelativeImage", [StringComparison]::OrdinalIgnoreCase)) {
        return $false
    }
    $path = $Process.ExecutablePath
    $root = $Previous.Record.dataRoot
    $parts = $path.Substring($root.Length + 1).Split('\')
    $current = $root
    for ($i = 0; $i -lt $parts.Count - 1; $i++) {
        $current = Join-Path $current $parts[$i]
        $item = Get-Item -LiteralPath $current -Force -ErrorAction Stop
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            $target = Get-FabricLiftNativeGenerationLinkTarget $item $root $Previous.Topology (Get-FabricLiftRuntimeGroups)
            if (-not $target) { return $false }
            $path = Join-Path $target ($parts[($i + 1)..($parts.Count - 1)] -join '\')
            break
        }
    }
    Assert-FabricLiftNoReparsePath $path 'native socket image'
    $null = Get-FabricLiftDirectoryId $path $false
    return (Get-FabricLiftHash $path) -ceq (Get-FabricLiftHash $image)
}

function Get-FabricLiftEventStoreEndpoints {
    param($Previous, [hashtable] $Cache)
    $deadline = [DateTime]::UtcNow.AddSeconds(28)
    . Connect-FabricLiftCluster $Previous.Record.endpoint -Deadline $deadline
    $native = Read-FabricLiftXmlFile (Join-Path $Previous.Record.dataRoot 'clusterManifest.xml') $Previous.Record.manifestSha256
    Assert-FabricLiftEndpointManifest $native $deadline
    $relativeImage = '__FabricSystem_App4294967295\ES.Code.Current\EventStore.Service.exe'
    foreach ($node in $Previous.Topology.Nodes) {
        $type = $Previous.Topology.Types | Where-Object name -CEQ $node.type
        $replicas = @(Get-ServiceFabricDeployedReplica -NodeName $node.name -ApplicationName 'fabric:/System' `
            -TimeoutSec (Get-FabricLiftRemainingTimeout $deadline) -ErrorAction Stop)
        $hosts = @($replicas | Where-Object {
            [string] $_.ServiceName -ceq 'fabric:/System/EventStoreService' -and
                $_.ServiceTypeName -ceq 'EventStoreServiceType' -and $_.ServiceManifestName -ceq 'ES' -and
                $_.CodePackageName -ceq 'Code' -and $_.ReplicaStatus -eq 'Ready'
        } | Group-Object HostProcessId)
        foreach ($replicasOnHost in $hosts) {
            $process = Get-FabricLiftSocketProcess $replicasOnHost.Group[0].HostProcessId $Cache
            if (-not (Test-FabricLiftNativeSocketImage $process $Previous $node $relativeImage -ApplicationImage)) { continue }
            $publishedUrls = @(foreach ($replica in $replicasOnHost.Group) {
                # Ready secondary replicas can have no published address.
                if ([string]::IsNullOrEmpty($replica.Address)) { continue }
                $published = ConvertFrom-Json -InputObject $replica.Address -ErrorAction Stop
                if ($published -isnot [pscustomobject]) {
                    throw (New-FabricLiftSafeException 'Could not establish EventStore replica endpoints.')
                }
                if (@($published.PSObject.Properties).Count -eq 0) { continue }
                $endpoints = Get-FabricLiftProperty $published 'Endpoints'
                $address = if ($null -ne $endpoints) { Get-FabricLiftProperty $endpoints 'RestEndpoint' }
                if ($address -isnot [string] -or -not $address) {
                    throw (New-FabricLiftSafeException 'Could not establish EventStore replica endpoints.')
                }
                ConvertFrom-FabricLiftHttpPrefix $address
            })
            # Some Ready replicas publish {}. The exact node's deployed ES image plus
            # its one active root queue proves a binding only if no address was published.
            if ($publishedUrls.Count -eq 0) {
                $appNode = Join-Path (Join-Path $Previous.Record.dataRoot '_App') $node.name
                $urls = @($Cache.Http | Where-Object { $process.ProcessId -in $_.Owners })
                if ($urls.Count -ne 1 -or $urls[0].Scheme -ine 'http' -or
                    $process.ExecutablePath -ine (Join-Path $appNode $relativeImage)) { continue }
            } else {
                $urls = @($publishedUrls | Sort-Object Scheme, Host, Port, Binding, Path -Unique)
                if ($urls.Count -ne 1 -or $urls[0].Host -cne $node.ip -or $null -ne $urls[0].Binding) { continue }
            }
            $url = $urls[0]
            if ($url.Path -cne '/' -or $url.Port -lt $type.appStart -or $url.Port -gt $type.appEnd) { continue }
            [pscustomobject]@{ Scheme = $url.Scheme; Host = $node.ip; Port = $url.Port; Owner = $process.ProcessId }
        }
    }
}

function Test-FabricLiftEstablishedLeaseSocket {
    param($Socket, $Previous, [hashtable] $Cache)
    if ($Socket.State -ne 'Established' -or -not $Socket.Created -or -not $Socket.Remote -or -not $Socket.RemotePort -or
        ($Socket.Address -ceq $Socket.Remote -and $Socket.Port -eq $Socket.RemotePort)) { return $false }
    $listeners = @($Cache.Sockets | Where-Object {
        (Test-FabricLiftOldLeaseSocket $_ $Previous.Topology) -and
            "$($_.Address):$($_.Port):$($_.Created)" -cin $Previous.Record.leaseSockets
    })
    # Lease uses the kernel PID. Require the other side of this exact local
    # connection on pinned addresses (Windows can use 127.0.0.1 at both ends).
    $reverse = @($Cache.Sockets | Where-Object {
        $_.Protocol -ceq 'tcp' -and $_.Owner -eq 4 -and $_.State -eq 'Established' -and
            $_.Address -ceq $Socket.Remote -and $_.Port -eq $Socket.RemotePort -and
            $_.Remote -ceq $Socket.Address -and $_.RemotePort -eq $Socket.Port -and $_.Created
    })
    if ($reverse.Count -ne 1) { return $false }
    $boundToLease = $false
    foreach ($side in @($Socket, $reverse[0])) {
        $pinned = @($listeners | Where-Object Address -CEQ $side.Address)
        if ($pinned.Count -ne 1 -or [long] $side.Created -lt [long] $pinned[0].Created -or
            ([long] $side.Created -eq [long] $pinned[0].Created -and
                [long] $side.Created % [TimeSpan]::TicksPerSecond -ne 0) -or
            @($Cache.Http | Where-Object Port -EQ $pinned[0].Port).Count) { return $false }
        if ($side.Port -eq $pinned[0].Port) { $boundToLease = $true }
    }
    return $boundToLease
}

function Test-FabricLiftPreviousSocket {
    param($Socket, $Previous, [hashtable] $Cache)
    if ($Socket.Protocol -cne 'tcp' -or $null -eq $Socket.Owner) { return $false }
    if ($Socket.Owner -eq 4) {
        if (-not $Cache.ContainsKey('Http')) { $Cache.Http = @(Get-FabricLiftHttpRegistrations) }
        $registered = @($Cache.Http | Where-Object Port -EQ $Socket.Port)
        if ($registered.Count -eq 0) {
            # Kernel lease has no userspace PID. Defer only unchanged candidates
            # on old lease endpoints, with a verified running native host.
            # This is not ownership; clean preflight must see them disappear.
            $candidate = if ($Socket.State -eq 'Established') {
                Test-FabricLiftEstablishedLeaseSocket $Socket $Previous $Cache
            } else {
                (Test-FabricLiftOldLeaseSocket $Socket $Previous.Topology) -and
                    "$($Socket.Address):$($Socket.Port):$($Socket.Created)" -cin $Previous.Record.leaseSockets
            }
            return $candidate -and $null -ne (Get-FabricLiftPinnedHostProcess $Previous.CodePath $Cache)
        }
        if ($registered.Count -ne 1 -or $Socket.State -ne 'Listen') { return $false }
        $registration = $registered[0]
        if (-not $registration.Active -or $registration.Host -cne '+' -or
            $null -ne (Get-FabricLiftProperty $registration 'Binding') -or
            $registration.Path -cne '/' -or $registration.Owners.Count -ne 1) { return $false }
        if (-not $Cache.ContainsKey('EventStore')) {
            $Cache.EventStore = @(Get-FabricLiftEventStoreEndpoints $Previous $Cache |
                Sort-Object Owner, Host, Port, Scheme -Unique)
        }
        $endpoints = @($Cache.EventStore | Where-Object {
            $_.Owner -eq $registration.Owners[0] -and $_.Port -eq $registration.Port -and
                $_.Scheme -ieq $registration.Scheme
        })
        if ($endpoints.Count -ne 1 -or -not $Socket.Created -or
            $Socket.Address -cnotin @($endpoints[0].Host, '0.0.0.0', '::')) { return $false }
        $family = if (([Net.IPAddress]::Parse($Socket.Address)).AddressFamily -eq 'InterNetwork') { 'ipv4' } else { 'ipv6' }
        $Cache.EventStoreListeners["${family}:$($Socket.Port)"] = $true
        # An HTTP.sys strong-wildcard URL can use one dual-stack kernel socket.
        if ($Socket.Address -ceq '::') { $Cache.EventStoreListeners["ipv4:$($Socket.Port)"] = $true }
        return $true
    }
    $proof = Get-FabricLiftNativeSocketProof $Socket $Previous $Cache
    return $null -ne $proof -and (-not $proof.Rounded -or
        $proof.Pin -cin (Get-FabricLiftProperty $Previous.Record 'nativeSocketPins'))
}

function Get-FabricLiftNativeSocketProof {
    param($Socket, $Previous, [hashtable] $Cache)
    if ($Socket.Protocol -cne 'tcp' -or $Socket.Owner -le 4 -or -not $Socket.Created) { return }
    foreach ($node in $Previous.Topology.Nodes) {
        $type = $Previous.Topology.Types | Where-Object name -CEQ $node.type
        if ($Socket.Address -cne $node.ip -or $Socket.Port -notin @($type.client, $type.cluster, $type.lease)) { continue }
        $process = Get-FabricLiftSocketProcess $Socket.Owner $Cache
        if ($null -eq $process) { return }
        $ticks = $process.CreationDate.ToUniversalTime().Ticks
        $socketTicks = [long] $Socket.Created
        $rounded = $ticks -gt $socketTicks
        $second = [TimeSpan]::TicksPerSecond
        if ($rounded -and ($socketTicks % $second -ne 0 -or $ticks - $socketTicks -ge $second)) { return }
        if (-not (Test-FabricLiftNativeSocketImage $process $Previous $node 'Fabric.exe')) {
            if ($Socket.Port -ne $type.client -or
                -not (Test-FabricLiftNativeSocketImage $process $Previous $node 'FabricGateway.exe')) { return }
            $parent = Get-FabricLiftSocketProcess $process.ParentProcessId $Cache
            if ((Test-FabricLiftNativeSocketImage $parent $Previous $node 'Fabric.exe') -and
                $parent.CreationDate -le $process.CreationDate) { $process = $parent }
        }
        $hostProcess = Get-FabricLiftPinnedHostProcess $Previous.CodePath $Cache
        if ($null -eq $hostProcess -or $process.ParentProcessId -ne $hostProcess.ProcessId -or
            $hostProcess.CreationDate -gt $process.CreationDate) { return }
        [pscustomobject]@{
            Rounded = $rounded
            Pin = "$($Socket.Address):$($Socket.Port):$($Socket.Owner):${ticks}:${socketTicks}:$($Socket.State):$($Socket.Remote):$($Socket.RemotePort)"
        }
        return
    }
}

function Get-FabricLiftPinnedHostProcess {
    param([string] $CodePath, [hashtable] $Cache)
    if (-not $Cache.ContainsKey('Host')) {
        $Cache.Host = Get-CimInstance -ClassName Win32_Service -Filter "Name = 'FabricHostSvc'" `
            -OperationTimeoutSec 5 -ErrorAction Stop
    }
    if ($null -eq $Cache.Host -or $Cache.Host.State -cne 'Running') { return }
    $process = Get-FabricLiftSocketProcess $Cache.Host.ProcessId $Cache
    $image = [IO.Path]::GetFullPath((Join-Path $CodePath '..\..\FabricHost.exe'))
    if ($null -ne $process -and $process.ExecutablePath -ieq $image) {
        Assert-FabricLiftNoReparsePath $image 'pinned native host image'
        return $process
    }
}

function Add-FabricLiftRetiringProcess {
    param($Process, [hashtable] $Pins)
    if ($null -eq $Process) {
        throw (New-FabricLiftSafeException 'Could not pin a retiring native process.')
    }
    $id = [int] $Process.ProcessId
    if ($Pins.ContainsKey($id) -and ($Pins[$id].CreationDate -ne $Process.CreationDate -or
        $Pins[$id].ExecutablePath -ine $Process.ExecutablePath)) {
        throw (New-FabricLiftSafeException 'Retiring native process identity changed before stop.')
    }
    $Pins[$id] = $Process
}

function Test-FabricLiftRetiringProcess {
    param([int] $Id, [hashtable] $Pins, [hashtable] $Cache)
    if (-not $Pins.ContainsKey($Id)) { return $false }
    $process = Get-FabricLiftSocketProcess $Id $Cache
    return $null -ne $process -and $process.CreationDate -eq $Pins[$Id].CreationDate -and
        $process.ExecutablePath -ieq $Pins[$Id].ExecutablePath
}

function Get-FabricLiftDedicatedSecurityDescriptor {
    param([string] $Path)
    Initialize-FabricLiftDirectoryIdentity
    # Managed GetAccessControl can project an unprotected native DACL as protected.
    return [Security.AccessControl.RawSecurityDescriptor]::new(
        [FabricLiftDirectoryIdentity]::ReadEntrySecurity($Path), 0)
}

function Get-FabricLiftRuntimeGroups {
    Initialize-FabricLiftDirectoryIdentity
    [string[]] $members = @()
    [string[]] $unused = @()
    $admins = [FabricLiftDirectoryIdentity]::ReadLocalGroup('ServiceFabricAdministrators', $true, [ref] $members)
    return @{
        Administrators = $admins
        Members = $members
        AllowedUsers = [FabricLiftDirectoryIdentity]::ReadLocalGroup('ServiceFabricAllowedUsers', $false, [ref] $unused)
    }
}

function Test-FabricLiftDedicatedAcl {
    param($Descriptor, [switch] $Ancestor, [switch] $Runtime, [switch] $ServiceOwner, $Groups)
    $trusted = @('S-1-5-18', 'S-1-5-32-544',
        'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464') # TrustedInstaller
    if ($null -eq $Descriptor.DiscretionaryAcl -or
        ($Descriptor.Owner.Value -notin $trusted -and
            -not ($ServiceOwner -and $Descriptor.Owner.Value -in @('S-1-5-19', 'S-1-5-20')))) { return $false }
    # GENERIC_ALL/WRITE, DELETE, WRITE_DAC/OWNER, DELETE_CHILD and write
    # attributes/EAs. Ancestors may allow creation of unrelated siblings.
    $write = if ($Ancestor) { 0x500D0150 } else { 0x500D0156 }
    foreach ($ace in $Descriptor.DiscretionaryAcl) {
        if ($ace -isnot [Security.AccessControl.CommonAce] -or $ace.IsCallback) { return $false }
        if ($ace.AceQualifier -ne 'AccessAllowed') { continue }
        $sid = $ace.SecurityIdentifier.Value
        if ($null -ne $Groups -and $sid -ceq $Groups.AllowedUsers -and
            ($ace.AccessMask -band (-bnot 0xA01200A9))) { return $false }
        if ($Runtime -and $null -ne $Groups -and $sid -ceq $Groups.Administrators) {
            if ($ace.AccessMask -band (-bnot 0xB01F01FF)) { return $false }
            continue
        }
        if ($ace.AceFlags.HasFlag([Security.AccessControl.AceFlags]::InheritOnly)) { continue }
        $serviceMask = if ($ServiceOwner -and $null -ne $Groups -and $Groups.Administrators -and
            $Groups.ContainsKey('Members') -and $sid -cin $Groups.Members) {
            0xB01F01FF # Native activation applies FULL_CONTROL to its runtime branches.
        } else { 0x1301BF }
        if (($ace.AccessMask -band $write) -and $sid -notin $trusted -and
            -not ($Runtime -and $sid -in @('S-1-5-19', 'S-1-5-20') -and
                -not ($ace.AccessMask -band (-bnot $serviceMask)))) { return $false }
    }
    return $true
}

function Protect-FabricLiftNativeEntry {
    param([string] $Path, [bool] $Directory, [switch] $Link, [string] $ExpectedId,
        [switch] $ServiceOwner, [switch] $RequireQuiescence, $Groups)
    $descriptor = Get-FabricLiftDedicatedSecurityDescriptor $Path
    if (-not (Test-FabricLiftDedicatedAcl $descriptor -Runtime -ServiceOwner:$ServiceOwner -Groups $Groups)) {
        throw (New-FabricLiftSafeException 'Dedicated native entry has unproven protection.')
    }
    $writers = @('S-1-5-19', 'S-1-5-20')
    if ($null -ne $Groups -and $Groups.Administrators) { $writers += $Groups.Administrators }
    $change = -not (Test-FabricLiftDedicatedAcl $descriptor) -or @($descriptor.DiscretionaryAcl | Where-Object {
        $_.AceQualifier -eq 'AccessAllowed' -and $_.SecurityIdentifier.Value -in $writers -and
            ($_.AccessMask -band (-bnot 0x1200A9))
    }).Count -gt 0
    if (-not $change -and -not $RequireQuiescence) { return $false }
    $before = [byte[]]::new($descriptor.BinaryLength)
    $descriptor.GetBinaryForm($before, 0)
    $after = $null
    if ($change) {
        foreach ($ace in $descriptor.DiscretionaryAcl) {
            if ($ace -is [Security.AccessControl.CommonAce] -and $ace.AceQualifier -eq 'AccessAllowed' -and
                $ace.SecurityIdentifier.Value -in $writers) {
                $ace.AccessMask = $ace.AccessMask -band 0x1200A9 # Read and execute only.
            }
        }
        if ($ServiceOwner -and $descriptor.Owner.Value -in @('S-1-5-19', 'S-1-5-20')) {
            $descriptor.Owner = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
        }
        $descriptor.SetFlags($descriptor.ControlFlags -bor [Security.AccessControl.ControlFlags]::DiscretionaryAclProtected)
        $after = [byte[]]::new($descriptor.BinaryLength)
        $descriptor.GetBinaryForm($after, 0)
    }
    Initialize-FabricLiftDirectoryIdentity
    [FabricLiftDirectoryIdentity]::Protect($Path, $Directory, $Link, $ExpectedId, $before, $after)
    if (-not (Test-FabricLiftDedicatedAcl (Get-FabricLiftDedicatedSecurityDescriptor $Path))) {
        throw (New-FabricLiftSafeException 'Dedicated filesystem entry is not sealed.')
    }
    return $change
}

function Get-FabricLiftProtectedLineage {
    param([string] $Path)
    $components = New-Object 'Collections.Generic.Stack[string]'
    for ($part = $Path; $part; $part = [IO.Path]::GetDirectoryName($part)) { $components.Push($part) }
    foreach ($component in $components) {
        $id = Get-FabricLiftDirectoryId $component
        $acl = Get-FabricLiftDedicatedSecurityDescriptor $component
        if (-not (Test-FabricLiftDedicatedAcl $acl -Ancestor:($component -ine $Path))) {
            throw (New-FabricLiftSafeException 'Dedicated path is not administrator-protected.')
        }
        $id
    }
}

function Assert-FabricLiftProtectedFile {
    param([string] $Path)
    $id = Get-FabricLiftDirectoryId $Path $false
    if (-not (Test-FabricLiftDedicatedAcl (Get-FabricLiftDedicatedSecurityDescriptor $Path))) {
        throw (New-FabricLiftSafeException 'Dedicated file is not administrator-protected.')
    }
    return $id
}

function Assert-FabricLiftLineage {
    param([string] $Path, $Expected)
    if ($Expected -isnot [array] -or -not $Expected.Count -or
        ($Expected -join ';') -cne (@(Get-FabricLiftProtectedLineage $Path) -join ';')) {
        throw (New-FabricLiftSafeException 'Dedicated protected directory identity changed.')
    }
}

function Initialize-FabricLiftDedicatedRoot {
    param([string] $Path)
    $null = @(Get-FabricLiftProtectedLineage ([IO.Path]::GetDirectoryName($Path)))
    if (-not (Test-Path -LiteralPath $Path)) {
        $null = New-Item -ItemType Directory -Path $Path -ErrorAction Stop
    }
    return Get-FabricLiftProtectedLineage $Path
}

function New-FabricLiftDedicatedDirectory {
    param([string] $Path)
    $null = @(Get-FabricLiftProtectedLineage ([IO.Path]::GetDirectoryName($Path)))
    # No -Force or CreateDirectory: even an empty preexisting generation is foreign.
    $null = New-Item -ItemType Directory -Path $Path -ErrorAction Stop
    return Get-FabricLiftProtectedLineage $Path
}

function Protect-FabricLiftNewNativeRoots {
    param($Record, $Runtime)
    Assert-FabricLiftRegisteredGeneration $Record $Runtime
    $groups = Get-FabricLiftRuntimeGroups
    foreach ($kind in @('data', 'log')) {
        $root = $Record.($kind + 'Root')
        $lineage = $Record.($kind + 'Lineage')
        Assert-FabricLiftLineage $Record.($kind + 'Base') $lineage[0..($lineage.Count - 2)]
        if ((Get-FabricLiftDirectoryId $root) -cne $lineage[-1]) {
            throw (New-FabricLiftSafeException 'Dedicated protected directory identity changed.')
        }
        $descriptor = Get-FabricLiftDedicatedSecurityDescriptor $root
        if ($groups.Administrators -and @($descriptor.DiscretionaryAcl | Where-Object {
            $_.SecurityIdentifier.Value -ceq $groups.Administrators -and $_.AceQualifier -eq 'AccessAllowed' -and
                -not $_.AceFlags.HasFlag([Security.AccessControl.AceFlags]::InheritOnly) -and
                ($_.AccessMask -band 0x500D0156)
        }).Count) {
            # Native runtime needs to create exact generation-local entries.
            if (-not (Test-FabricLiftDedicatedAcl $descriptor -Runtime -Groups $groups)) {
                throw (New-FabricLiftSafeException 'Dedicated native entry has unproven protection.')
            }
            continue
        }
        $stamped = Protect-FabricLiftNativeEntry $root $true -ExpectedId $lineage[-1] -RequireQuiescence
        Assert-FabricLiftLineage $root $lineage
        if ($kind -ceq 'data' -and $stamped) {
            # Native host can create these as NETWORK SERVICE. Provide only the
            # specific runtime directories, not write access at generation root.
            $acl = [Security.AccessControl.DirectorySecurity]::new()
            $acl.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OICI;0x1301bf;;;LS)(A;OICI;0x1301bf;;;NS)')
            foreach ($name in @('_App', 'IB')) {
                $path = Join-Path $root $name
                if (-not (Test-Path -LiteralPath $path)) { $null = [IO.Directory]::CreateDirectory($path, $acl) }
            }
            foreach ($name in @('clusterManifest.xml', 'TargetInformation.xml', 'FabricHostSettings.xml', 'ImageStoreShare')) {
                $path = Join-Path $root $name
                Assert-FabricLiftNoReparsePath $path 'dedicated native control path'
                if (Test-Path -LiteralPath $path) {
                    $null = Protect-FabricLiftNativeEntry $path ($name -ceq 'ImageStoreShare')
                }
            }
        }
    }
}

function Assert-FabricLiftNativeControlFile {
    param([string] $Path, $Groups)
    $null = Get-FabricLiftDirectoryId $Path $false
    if (-not (Test-FabricLiftDedicatedAcl (Get-FabricLiftDedicatedSecurityDescriptor $Path) -Runtime -Groups $Groups)) {
        throw (New-FabricLiftSafeException 'Dedicated file is not administrator-protected.')
    }
}

function Get-FabricLiftNativeGenerationLinkTarget {
    param($Item, [string] $Root, $Topology, $Groups)
    if (-not ($Item.Attributes -band [IO.FileAttributes]::Directory)) { return }
    $parts = $Item.FullName.Substring($Root.Length + 1).Split('\')
    $nodes = @($Topology.Nodes | ForEach-Object name)
    $offset = if ($parts[0] -ceq '_App') { 1 } else { 0 }
    if ($parts.Count -le $offset -or $parts[$offset] -cnotin $nodes) { return }
    $parent = [IO.Path]::GetDirectoryName($Item.FullName)
    if ($offset -eq 0 -and ($parts.Count -eq 2 -or ($parts.Count -eq 3 -and $parts[1] -ceq 'Fabric')) -and
        $Item.Name -ceq 'Fabric.Code') {
        $targetPattern = '\AFabric\.11\.3\.365\.1\z'
    } elseif ($offset -eq 1 -and $parts.Count -eq 4 -and $parts[2] -cmatch '\A[A-Za-z0-9_.-]+_App[0-9]+\z' -and
        $Item.Name -cmatch '\A([A-Za-z0-9_.-]+)\.Current\z') {
        $targetPattern = '\A' + [regex]::Escape($Matches[1]) + '\.[0-9]+(?:\.[0-9]+)*\z'
    } else { return }
    $descriptor = Get-FabricLiftDedicatedSecurityDescriptor $Item.FullName
    if (-not (Test-FabricLiftDedicatedAcl $descriptor -Runtime -ServiceOwner -Groups $Groups)) { return }
    # WinPS Target can strip the NT namespace prefix and turn UNC into a relative-looking path.
    Initialize-FabricLiftDirectoryIdentity
    $target = [FabricLiftDirectoryIdentity]::ReadLinkTarget($Item.FullName)
    if (-not $target) { return }
    if (-not [IO.Path]::IsPathRooted($target)) { $target = $parent + '\' + $target }
    if ([IO.Path]::GetDirectoryName($target) -ine $parent -or
        [IO.Path]::GetFileName($target) -cnotmatch $targetPattern) { return }
    # Validate direct target, never traverse through link (or another reparse point).
    $null = Get-FabricLiftDirectoryId $target
    return $target
}

function Protect-FabricLiftRetiringEntry {
    param($Entry, $RetiringProcesses, [Diagnostics.Stopwatch] $Wait)
    do {
        try {
            $null = Protect-FabricLiftNativeEntry @Entry -RequireQuiescence
            return
        } catch {
            $cause = $_.Exception.GetBaseException()
            if ($cause -isnot [ComponentModel.Win32Exception] -or $cause.NativeErrorCode -notin @(32, 33)) { throw }
            $Wait.Start()
            # A holder can close between Protect and ReadUsers. Empty is not a
            # seal; only retrying the full exclusive proof can establish it.
            $users = @([FabricLiftDirectoryIdentity]::ReadUsers($Entry.Path, $Entry.Directory, $Entry.Link, $Entry.ExpectedId))
            $cache = @{ Processes = @{} }
            foreach ($userId in $users) {
                if (-not (Test-FabricLiftRetiringProcess $userId $RetiringProcesses $cache)) { throw }
            }
            $remaining = 20000 - $Wait.ElapsedMilliseconds
            if ($remaining -le 0) {
                throw [TimeoutException]::new('Timed out waiting for pinned native filesystem users to exit.')
            }
            Start-Sleep -Milliseconds ([Math]::Min(500L, $remaining))
        }
    } while ($true)
}

function Test-FabricLiftNativeGenerationTree {
    param([string] $Root, $Topology, [switch] $Data, $Groups, [string] $ExpectedId, $RetiringProcesses, $SealWait)
    try {
        $pending = [Collections.Generic.Stack[string]]::new()
        $pending.Push($Root)
        $links = [Collections.Generic.List[object]]::new()
        $nodes = @($Topology.Nodes | ForEach-Object name)
        while ($pending.Count) {
            $path = $pending.Pop()
            $extended = '\\?\' + $path
            $name = [IO.Path]::GetFileName($path)
            $attributes = [IO.File]::GetAttributes($extended)
            $directory = [bool] ($attributes -band [IO.FileAttributes]::Directory)
            $link = [bool] ($attributes -band [IO.FileAttributes]::ReparsePoint)
            $rootEntry = $path -ceq $Root
            $parts = @(if (-not $rootEntry) { $path.Substring($Root.Length + 1).Split('\') })
            $branch = if ($parts) { $parts[0] }
            $branchDirectory = $branch -cin ($nodes + @('_App', 'IB', 'ImageBuilderProxy', 'ImageStoreShare', 'ReplicatorLog'))
            $nativeLeaf = $branch -cin @('clusterManifest.xml', 'ClusterConfig.json', 'ClusterConfigMetadata.json',
                'TargetInformation.xml', 'FabricHostSettings.xml', 'daclupdate.aclstamp', 'LeaseHeartbeatReopen.tmp', 'WFAppGroupCleanup.txt')
            $runtime = (-not $Data -or $rootEntry -or $branchDirectory -or $nativeLeaf)
            $serviceOwner = -not $rootEntry -and (-not $Data -or $branchDirectory -or $branch -ceq 'LeaseHeartbeatReopen.tmp')
            if ($rootEntry -and (-not $directory -or $link)) { return $false }
            if ($Data -and $parts.Count -eq 1 -and (($branchDirectory -and -not $directory) -or ($nativeLeaf -and $directory))) { return $false }
            if ($link -and (-not $Data -or -not $branchDirectory -or -not $directory)) { return $false }
            $id = if ($rootEntry) { $ExpectedId }
            # Native uninstall does not request -DeleteLog. Performance counters can
            # still hold ordinary .blg files; verify file identity/ACL, seal directories.
            if ($null -ne $RetiringProcesses -and $runtime -and ($Data -or $directory)) {
                $entry = @{ Path = $path; Directory = $directory; Link = $link; ServiceOwner = $serviceOwner
                    Groups = $Groups; ExpectedId = $id }
                Protect-FabricLiftRetiringEntry $entry $RetiringProcesses $SealWait
            } else {
                if (-not (Test-FabricLiftDedicatedAcl (Get-FabricLiftDedicatedSecurityDescriptor $path) `
                        -Runtime:$runtime -ServiceOwner:$serviceOwner -Groups $Groups)) { return $false }
                if (-not $link) {
                    $actual = Get-FabricLiftDirectoryId $path $directory
                    if ($id -and $actual -cne $id) { return $false }
                }
            }
            if ($link) {
                $links.Add([pscustomobject]@{ FullName = $path; Name = $name; Attributes = $attributes })
                continue
            }
            if ($directory) {
                foreach ($child in [IO.Directory]::GetFileSystemEntries($extended)) { $pending.Push($child.Substring(4)) }
            } elseif ($Data -and $name -imatch '\AClusterManifest(?:\.current)?\.xml\z') {
                # The remover can use a node's current manifest rather than the bootstrap manifest.
                if ((Read-FabricLiftXmlFile $path -ExactNativeEntry).SelectSingleNode('//*[local-name()="LogicalDirectories"]/*')) {
                    return $false
                }
            }
        }
        foreach ($link in $links) {
            if (-not (Get-FabricLiftNativeGenerationLinkTarget $link $Root $Topology $Groups)) { return $false }
        }
        return $true
    } catch {
        # Readiness can succeed without retirement authority; uncertainty is not ownership.
        if ($null -ne $RetiringProcesses) {
            throw [InvalidOperationException]::new('Dedicated native tree has an unproven link or protection.', $_.Exception)
        }
        Write-Verbose "Dedicated native tree was not proven: $($_.Exception.Message)"
        return $false
    }
}

function Assert-FabricLiftRegisteredGeneration {
    param($Record, $Runtime, [switch] $AfterRemoval)
    foreach ($pair in @(@('FabricDataRoot', 'dataRoot'), @('FabricLogRoot', 'logRoot'))) {
        # Reading the property directly preserves a REG_MULTI_SZ array, including an empty one.
        $property = $Runtime.PSObject.Properties[$pair[0]]
        if ($AfterRemoval -and $null -eq $property) { continue }
        $registered = if ($null -ne $property) { ,$property.Value }
        if ($registered -isnot [string] -or -not [string]::Equals($registered, $Record.($pair[1]), [StringComparison]::Ordinal)) {
            throw (New-FabricLiftSafeException 'Registered Service Fabric roots do not match the dedicated generation.')
        }
    }
}

function New-FabricLiftFreshOwnership {
    param($Bundle, $NodeTypes, [string] $Endpoint, [string] $DataRoot, [string] $LogRoot, [string] $Generation)
    [pscustomobject][ordered]@{
        schemaVersion = 2
        generation = $Generation
        endpoint = $Endpoint
        manifestSha256 = $Bundle.Pin.manifestSha256
        topologySha256 = Get-FabricLiftTopologyHash $NodeTypes $DataRoot $LogRoot
        configSha256 = $Bundle.Pin.configSha256
        metadataSha256 = $Bundle.Pin.metadataSha256
        dataRoot = $DataRoot
        logRoot = $LogRoot
    }
}

function Assert-FabricLiftDedicatedBundleFiles {
    param([string] $Path, $Proof, [string] $PinHash, [string] $Failure)
    foreach ($artifact in @(
        @{ Name = 'OperatorPin.json'; Hash = $PinHash },
        @{ Name = 'ClusterManifest.xml'; Hash = $Proof.manifestSha256 },
        @{ Name = 'ClusterConfig.json'; Hash = $Proof.configSha256 },
        @{ Name = 'ClusterConfigMetadata.json'; Hash = $Proof.metadataSha256 }
    )) {
        $file = Join-Path $Path $artifact.Name
        $null = Assert-FabricLiftProtectedFile $file
        if ((Get-FabricLiftHash $file) -cne $artifact.Hash) {
            throw (New-FabricLiftSafeException $Failure)
        }
    }
}

function Get-FabricLiftOwnedDedicatedGeneration {
    param($Record, $Roots, $Runtime, [string] $Endpoint, [string] $CodePath)
    if ($Record.endpoint -cne $Endpoint -or $Record.dataBase -cne $Roots.DataRoot -or
        $Record.logBase -cne $Roots.LogRoot -or $Record.workRoot -cne $Roots.WorkRoot) {
        throw (New-FabricLiftSafeException 'Dedicated generation roots or endpoint changed; overwrite cannot relocate them.')
    }
    Assert-FabricLiftGenerationPaths $Record $Runtime
    $ownershipPath = Join-Path $Record.dataRoot 'FabricLiftFreshOwnership.json'
    if ((Assert-FabricLiftProtectedFile $ownershipPath) -cne $Record.ownershipId -or
        (Get-FabricLiftHash $ownershipPath) -cne $Record.ownershipSha256) {
        throw (New-FabricLiftSafeException 'Fresh ownership marker does not match the operator pin.')
    }
    $bundlePath = Join-Path (Get-FabricLiftGenerationPath $Roots.WorkRoot $Record.generation) 'Bundle'
    Assert-FabricLiftDedicatedBundleFiles $bundlePath $Record $Record.bundlePinSha256 `
        'Previous dedicated bundle does not match machine ownership.'
    $oldTypes = @(ConvertTo-FabricLiftNodeTypes $Record.nodeTypes)
    $null = Assert-FabricLiftActiveManifest $Endpoint $Record.manifestSha256 $oldTypes `
        $Record.dataRoot $Record.logRoot -WorkRoot $Roots.WorkRoot -SkipSdkValidation -SkipConnect
    Assert-FabricLiftFreshBootstrap $Record
    Assert-FabricLiftNativeGenerationConfiguration $Record $Runtime
    # Observation verifies the manifest served by the native endpoint, not just a local file.
    $observation = Get-FabricLiftObservation $Endpoint -ExpectedManifestSha256 $Record.manifestSha256 -ClusterOnly
    Assert-FabricLiftObservationTopology $observation $oldTypes $Record.manifestSha256
    if (-not (Test-FabricLiftObservationReady $observation)) {
        throw (New-FabricLiftSafeException 'Owned fresh cluster is not healthy; recovery is not supported.')
    }
    return [pscustomobject]@{ Record = $Record; BundlePath = $bundlePath; Observation = $observation;
        Topology = New-FabricLiftExpectedTopology $oldTypes; CodePath = $CodePath }
}

function Assert-FabricLiftNativeGenerationConfiguration {
    param($Record, $Runtime)
    $groups = Get-FabricLiftRuntimeGroups
    $path = Join-Path $Record.dataRoot 'clusterManifest.xml'
    Assert-FabricLiftNativeControlFile $path $groups
    $manifest = Read-FabricLiftXmlFile $path $Record.manifestSha256
    Assert-FabricLiftNativeSetupTarget $Record -Groups $groups
    if (-not (Test-FabricLiftConfigured $Runtime -NativeOnly -ExpectedNativeManifest $manifest)) {
        throw (New-FabricLiftSafeException 'Completed dedicated generation has no native node configuration.')
    }
}

function Assert-FabricLiftNativeSetupTarget {
    param($Record, [switch] $AfterRemoval, $Groups)
    $targetInfo = Join-Path $Record.dataRoot 'TargetInformation.xml'
    Assert-FabricLiftNoReparsePath $targetInfo 'dedicated native setup metadata'
    if (Test-Path -LiteralPath $targetInfo) {
        Assert-FabricLiftNativeControlFile $targetInfo $Groups
        $information = (Read-FabricLiftXmlFile $targetInfo).DocumentElement
        $targets = @($information.SelectNodes('*[local-name()="TargetInstallation"]'))
        $current = @($information.SelectNodes('*[local-name()="CurrentInstallation"]'))
        $failure = 'Native node configuration has pending or unproven setup metadata.'
        $namespace = 'http://schemas.microsoft.com/2011/01/fabric'
        if ($information.LocalName -cne 'TargetInformation' -or $information.NamespaceURI -cnotin @('', $namespace) -or
            @($information.Attributes | Where-Object NamespaceURI -CNE 'http://www.w3.org/2000/xmlns/').Count -or
            $information.SelectNodes('*').Count -ne ($targets.Count + $current.Count) -or $targets.Count -gt 1 -or
            (-not $AfterRemoval -and $targets.Count -ne 1) -or $current.Count -gt 1) {
            throw (New-FabricLiftSafeException $failure)
        }
        foreach ($installation in ($targets + $current)) {
            if ($installation.NamespaceURI -cne $information.NamespaceURI -or $installation.SelectNodes('*').Count) {
                throw (New-FabricLiftSafeException $failure)
            }
            foreach ($attribute in $installation.Attributes) {
                if ($attribute.NamespaceURI -ceq 'http://www.w3.org/2000/xmlns/') { continue }
                if ($attribute.NamespaceURI) { throw (New-FabricLiftSafeException $failure) }
                $allowed = switch -CaseSensitive ($attribute.LocalName) {
                    'ClusterManifestLocation' { $true }
                    'InstanceId' { $attribute.Value -cmatch '\A[0-9]{0,20}\z' }
                    'TargetVersion' { $attribute.Value -cin @('', '11.3.365.1') }
                    'RemoveNodeState' { $attribute.Value -ceq 'false' }
                    'UpgradeEntryPointExe' {
                        $attribute.Value -ceq '' -or (-not $AfterRemoval -and
                            $installation.LocalName -ceq 'TargetInstallation' -and
                            $attribute.Value -ceq 'FabricSetup.exe' -and
                            $installation.GetAttribute('UpgradeEntryPointExeParameters') -ceq '/operation:Install')
                    }
                    'UpgradeEntryPointExeParameters' {
                        $attribute.Value -ceq '' -or (-not $AfterRemoval -and
                            $installation.LocalName -ceq 'TargetInstallation' -and
                            $installation.GetAttribute('UpgradeEntryPointExe') -ceq 'FabricSetup.exe' -and
                            $attribute.Value -ceq '/operation:Install')
                    }
                    'UndoUpgradeEntryPointExe' {
                        $AfterRemoval -and $installation.LocalName -ceq 'CurrentInstallation' -and
                            $attribute.Value -ceq 'FabricSetup.exe' -and
                            $installation.GetAttribute('UndoUpgradeEntryPointExeParameters') -ceq '/operation:Uninstall '
                    }
                    'UndoUpgradeEntryPointExeParameters' {
                        $AfterRemoval -and $installation.GetAttribute('UndoUpgradeEntryPointExe') -ceq 'FabricSetup.exe' -and
                            $attribute.Value -ceq '/operation:Uninstall '
                    }
                    default { $attribute.Value -ceq '' -and $attribute.LocalName -cin @('MSILocation',
                        'InfrastructureManifestLocation', 'NodeName') }
                }
                if (-not $allowed) { throw (New-FabricLiftSafeException $failure) }
            }
            $location = $installation.GetAttribute('ClusterManifestLocation')
            if (-not $location) { continue }
            $bundle = Join-Path (Get-FabricLiftGenerationPath $Record.workRoot $Record.generation) 'Bundle'
            if ($location -ine (Join-Path $bundle 'ClusterManifest.xml') -and
                $location -ine (Join-Path $Record.dataRoot 'clusterManifest.xml')) {
                throw (New-FabricLiftSafeException 'Native node configuration points outside the dedicated generation.')
            }
            if ($location -ine [IO.Path]::GetFullPath($location) -or $location.Substring(2) -match '[/:*?"<>|\x00-\x1f]' -or
                $location -match '(?:[. ]|~[0-9]+)(?:\\|$)') {
                throw (New-FabricLiftSafeException 'Native node configuration target is not an exact path.')
            }
            if ($AfterRemoval) {
                Assert-FabricLiftNoReparsePath $location 'residual native manifest'
                if (-not (Test-Path -LiteralPath $location)) { continue }
            }
            if ([IO.Path]::GetDirectoryName($location) -ieq $bundle) {
                $null = Assert-FabricLiftProtectedFile $location
            } else {
                Assert-FabricLiftNativeControlFile $location $Groups
            }
            $null = Read-FabricLiftXmlFile $location $Record.manifestSha256
        }
    }
}

function Assert-FabricLiftGenerationPaths {
    param($Record, $Runtime)
    $workGeneration = Get-FabricLiftGenerationPath $Record.workRoot $Record.generation
    if (-not [string]::Equals($Record.dataRoot, (Join-Path $Record.dataBase $Record.generation), [StringComparison]::Ordinal) -or
        -not [string]::Equals($Record.logRoot, (Join-Path $Record.logBase $Record.generation), [StringComparison]::Ordinal)) {
        throw (New-FabricLiftSafeException 'Dedicated generation does not have isolated native roots.')
    }
    Assert-FabricLiftRegisteredGeneration $Record $Runtime
    $groups = Get-FabricLiftRuntimeGroups
    foreach ($kind in @('data', 'log')) {
        $root = $Record.($kind + 'Root')
        $lineage = $Record.($kind + 'Lineage')
        if ($lineage -isnot [array] -or $lineage.Count -lt 2) {
            throw (New-FabricLiftSafeException 'Dedicated protected directory identity changed.')
        }
        Assert-FabricLiftLineage $Record.($kind + 'Base') $lineage[0..($lineage.Count - 2)]
        if ((Get-FabricLiftDirectoryId $root) -cne $lineage[-1]) {
            throw (New-FabricLiftSafeException 'Dedicated protected directory identity changed.')
        }
        if (-not (Test-FabricLiftDedicatedAcl (Get-FabricLiftDedicatedSecurityDescriptor $root) -Runtime -Groups $groups)) {
            throw (New-FabricLiftSafeException 'Dedicated path is not administrator-protected.')
        }
    }
    Assert-FabricLiftLineage (Join-Path $workGeneration 'Deployments') $Record.deploymentLineage
    Assert-FabricLiftLineage (Join-Path $workGeneration 'Bundle') $Record.bundleLineage
}

function Assert-FabricLiftRetirementFiles {
    param($Record, $Topology, $RetiringProcesses)
    $groups = Get-FabricLiftRuntimeGroups
    $evidence = @{ Groups = $groups; RetiringProcesses = $RetiringProcesses; SealWait = [Diagnostics.Stopwatch]::new() }
    if (-not (Test-FabricLiftNativeGenerationTree $Record.dataRoot $Topology -Data -ExpectedId $Record.dataLineage[-1] @evidence) -or
        -not (Test-FabricLiftNativeGenerationTree $Record.logRoot $Topology -ExpectedId $Record.logLineage[-1] @evidence)) {
        throw (New-FabricLiftSafeException 'Dedicated native tree has an unproven link or protection.')
    }
    foreach ($file in @('clusterManifest.xml', 'ClusterConfig.json', 'ClusterConfigMetadata.json')) {
        Assert-FabricLiftNativeControlFile (Join-Path $Record.dataRoot $file) $groups
    }
    $manifest = Read-FabricLiftXmlFile (Join-Path $Record.dataRoot 'clusterManifest.xml') $Record.manifestSha256
    # The native remover also walks LogicalDirectories mappings. Those are not owned data/log roots.
    if ($manifest.SelectSingleNode('//*[local-name()="LogicalDirectories"]/*')) {
        throw (New-FabricLiftSafeException 'Dedicated retirement cannot delete native logical-directory mappings.')
    }
}

function Get-FabricLiftDedicatedDeployment {
    param($State, [string] $ApplicationName)
    $path = Get-FabricLiftDeploymentMarkerPath $State.workRoot $ApplicationName $State.generation
    $receipts = @($State.deploymentReceipts | Where-Object applicationName -CEQ $ApplicationName)
    if ($receipts.Count -eq 0 -and -not (Test-Path -LiteralPath $path)) { return }
    if ($receipts.Count -ne 1 -or
        (Assert-FabricLiftProtectedFile $path) -cne $receipts[0].id -or
        (Get-FabricLiftHash $path) -cne $receipts[0].sha256) {
        throw (New-FabricLiftSafeException 'Dedicated deployment has no protected completion receipt.')
    }
    $marker = Read-FabricLiftJsonObject $path 'Dedicated deployment'
    if ($marker.schemaVersion -ne 3 -or $marker.completed -isnot [bool] -or -not $marker.completed -or
        $marker.applicationName -cne $ApplicationName -or $marker.manifestSha256 -cne $State.manifestSha256 -or
        $marker.imagePath -cnotmatch '\AFabricLift/[a-f0-9]{32}\z' -or
        -not $marker.nativeApplicationId -or -not $marker.nativeRegistrationId -or -not $marker.nativeInstanceFileId) {
        throw (New-FabricLiftSafeException 'Dedicated deployment has no protected completion receipt.')
    }
    return $marker
}

function Get-FabricLiftNativeStoreFileId {
    param([string] $StoreRoot, [string] $Path)
    $data = [IO.Path]::GetDirectoryName($StoreRoot)
    if (-not [string]::Equals($StoreRoot, (Join-Path $data 'ImageStoreShare'), [StringComparison]::Ordinal) -or
        -not $Path.StartsWith((Join-Path $StoreRoot 'Store\'), [StringComparison]::Ordinal) -or
        -not [string]::Equals($Path, [IO.Path]::GetFullPath($Path), [StringComparison]::Ordinal)) {
        throw (New-FabricLiftSafeException 'Dedicated application instance is outside the pinned native store.')
    }
    Assert-FabricLiftNoReparsePath $Path 'dedicated native image store identity'
    $null = @(Get-FabricLiftProtectedLineage ([IO.Path]::GetDirectoryName($data)))
    $groups = Get-FabricLiftRuntimeGroups
    for ($entry = $Path; $entry.StartsWith($data + '\', [StringComparison]::Ordinal); $entry = [IO.Path]::GetDirectoryName($entry)) {
        # ImageBuilder owns Store and its children. The generation root and
        # ImageStoreShare itself still require the administrator-owned runtime ACL.
        $imageBuilderEntry = -not [string]::Equals($entry, $StoreRoot, [StringComparison]::Ordinal)
        if (-not (Test-FabricLiftDedicatedAcl (Get-FabricLiftDedicatedSecurityDescriptor $entry) `
                -Runtime -ServiceOwner:$imageBuilderEntry -Groups $groups)) {
            throw (New-FabricLiftSafeException 'Dedicated image store evidence is not protected.')
        }
    }
    $null = Get-FabricLiftDirectoryId $data
    if (-not (Test-FabricLiftDedicatedAcl (Get-FabricLiftDedicatedSecurityDescriptor $data) -Runtime -Groups $groups)) {
        throw (New-FabricLiftSafeException 'Dedicated native data root is not protected.')
    }
    return Get-FabricLiftDirectoryId $Path $false
}

function Get-FabricLiftNativeRegistrationId {
    param([string] $StoreRoot, [string] $Type, [string] $Version, [string] $ManifestHash)
    # The pinned file image store writes this manifest on registration.
    if ($Type -notmatch '\A[A-Za-z0-9_-][A-Za-z0-9_.-]*\z' -or
        $Version -notmatch '\A[A-Za-z0-9_-][A-Za-z0-9_.-]*\z') {
        throw (New-FabricLiftSafeException 'Dedicated application registration identity is unsupported.')
    }
    $path = Join-Path $StoreRoot "Store\$Type\ApplicationManifest.$Version.xml"
    $id = Get-FabricLiftNativeStoreFileId $StoreRoot $path
    if ((Get-FabricLiftXmlHash (Read-FabricLiftXmlFile $path)) -cne $ManifestHash) {
        throw (New-FabricLiftSafeException 'Native registration manifest differs from the completed deployment.')
    }
    return $id
}

function Assert-FabricLiftRetirementInventory {
    param($Record)
    $failure = 'Native application inventory does not match protected deployment receipts.'
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    . Connect-FabricLiftCluster $Record.endpoint -Deadline $deadline
    $manifest = Read-FabricLiftXmlFile (Join-Path $Record.dataRoot 'clusterManifest.xml') $Record.manifestSha256
    Assert-FabricLiftEndpointManifest $manifest $deadline
    $store = Get-FabricLiftPinnedImageStore $manifest $Record.dataRoot
    # Pinned cmdlets enumerate every page unless GetSinglePage is requested
    # (and types require UsePaging instead of the legacy unpaged query).
    $apps = @(Get-ServiceFabricApplication -TimeoutSec (Get-FabricLiftRemainingTimeout $deadline) -ErrorAction Stop |
        Where-Object { [string] $_.ApplicationName -cne 'fabric:/System' })
    $types = @(Get-ServiceFabricApplicationType -UsePaging -TimeoutSec (Get-FabricLiftRemainingTimeout $deadline) -ErrorAction Stop)
    $receipts = $Record.deploymentReceipts
    if ($receipts -isnot [array] -or $apps.Count -ne $receipts.Count -or $types.Count -ne $receipts.Count) {
        throw (New-FabricLiftSafeException $failure)
    }
    $markerFolder = Join-Path (Get-FabricLiftGenerationPath $Record.workRoot $Record.generation) 'Deployments'
    if (@(Get-ChildItem -LiteralPath $markerFolder -Force -ErrorAction Stop).Count -ne $receipts.Count) {
        throw (New-FabricLiftSafeException $failure)
    }
    $seenNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $seenTypes = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($app in $apps) {
        $name = [string] $app.ApplicationName
        $marker = Get-FabricLiftDedicatedDeployment $Record $name
        if ($null -eq $marker -or -not $seenNames.Add($name) -or $app.ApplicationStatus -ne 'Ready' -or
            $app.ApplicationTypeName -cne $marker.applicationType -or
            $app.ApplicationTypeVersion -cne $marker.applicationTypeVersion -or
            -not $seenTypes.Add("$($marker.applicationType)/$($marker.applicationTypeVersion)")) {
            throw (New-FabricLiftSafeException $failure)
        }
        $registration = @($types | Where-Object {
            $_.ApplicationTypeName -ceq $marker.applicationType -and $_.ApplicationTypeVersion -ceq $marker.applicationTypeVersion
        })
        if ($registration.Count -ne 1 -or $registration[0].Status -ne 'Available' -or
            $null -eq (Get-FabricLiftObservedDeployment $app $Record.workRoot $store $Record.manifestSha256 `
                $marker.imagePath.Substring('FabricLift/'.Length) $deadline $Record.generation)) {
            throw (New-FabricLiftSafeException $failure)
        }
    }
}

function Request-FabricLiftHostStop {
    param($Service)
    if (-not ('FabricLiftServiceControl' -as [type])) {
        Add-Type -TypeDefinition @'
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.ServiceProcess;

public static class FabricLiftServiceControl
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint Type, State, Accepted, Win32ExitCode, ServiceExitCode, Checkpoint, WaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(SafeHandle service, uint control, out ServiceStatus status);

    public static void Stop(ServiceController service)
    {
        // SERVICE_CONTROL_STOP fails if dependent services are running. Unlike
        // ServiceController.Stop(), it never stops or waits on those services.
        using (var handle = service.ServiceHandle)
        {
            ServiceStatus status;
            if (!ControlService(handle, 1, out status))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }
}
'@ -ReferencedAssemblies System.ServiceProcess.dll -ErrorAction Stop
    }
    [FabricLiftServiceControl]::Stop($Service)
}

function Invoke-FabricLiftRetireDedicated {
    param($Record, $Roots, $Previous, $NodeTypes, [string] $Endpoint)
    if ($Record.retirable -isnot [bool] -or -not $Record.retirable) {
        throw (New-FabricLiftSafeException 'Dedicated native tree was not proven at completion.')
    }
    $runtime = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Service Fabric' -ErrorAction Stop
    $verified = Get-FabricLiftOwnedDedicatedGeneration $Record $Roots $runtime $Endpoint $Previous.CodePath
    Assert-FabricLiftRetirementFiles $Record $verified.Topology
    Assert-FabricLiftRetirementInventory $Record
    $retiring = @{
        Processes = @{}; Exclusions = @{}
        Sockets = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
        Drain = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
        DrainListeners = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    }
    Assert-FabricLiftFreshPorts $NodeTypes $verified -CaptureRetiring $retiring
    $cache = @{ Processes = @{} }
    $hostProcess = Get-FabricLiftPinnedHostProcess $verified.CodePath $cache
    if ($null -eq $hostProcess) {
        throw (New-FabricLiftSafeException 'Could not verify the running pinned Service Fabric host.')
    }
    Add-FabricLiftRetiringProcess $hostProcess $retiring.Processes
    foreach ($entry in @(Get-Process -ErrorAction Stop | Where-Object ProcessName -In @('FabricHost', 'Fabric'))) {
        if ($entry.ProcessName -ieq 'FabricHost' -and $entry.Id -eq $hostProcess.ProcessId) { continue }
        $process = Get-FabricLiftSocketProcess $entry.Id $cache
        if ($entry.ProcessName -ine 'Fabric' -or $null -eq $process -or
            $process.ParentProcessId -ne $hostProcess.ProcessId -or $process.CreationDate -lt $hostProcess.CreationDate -or
            -not @($verified.Topology.Nodes | Where-Object { Test-FabricLiftNativeSocketImage $process $verified $_ 'Fabric.exe' }).Count) {
            throw (New-FabricLiftSafeException 'Could not pin a retiring native process.')
        }
        Add-FabricLiftRetiringProcess $process $retiring.Processes
    }
    $script:FabricLiftFreshStage = 'retiring-stop'
    $service = Get-Service -Name FabricHostSvc -ErrorAction Stop
    try {
        if ($service.Status -ne 'Running' -or @($service.DependentServices).Count) {
            throw (New-FabricLiftSafeException 'Dedicated host is not running alone; stop was not requested.')
        }
        $Record.phase = 'retiring-stop'
        Set-FabricLiftDedicatedState $Record
        $stopwatch = [Diagnostics.Stopwatch]::StartNew()
        Request-FabricLiftHostStop $service
        $remaining = [TimeSpan]::FromMinutes(2) - $stopwatch.Elapsed
        if ($remaining -le [TimeSpan]::Zero) {
            throw (New-FabricLiftSafeException 'Dedicated service stop exceeded its deadline.')
        }
        $service.WaitForStatus('Stopped', $remaining)
    } finally {
        $service.Dispose()
    }
    Assert-FabricLiftStoppedHost $Endpoint -SkipClientProbe -RetiringProcesses $retiring.Processes
    $script:FabricLiftFreshStage = 'retiring-ports'
    Assert-FabricLiftFreshPorts $NodeTypes -Retiring $retiring
    $script:FabricLiftFreshStage = 'retiring-seal'
    $runtime = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Service Fabric' -ErrorAction Stop
    Assert-FabricLiftGenerationPaths $Record $runtime
    Assert-FabricLiftFreshBootstrap $Record
    Assert-FabricLiftRetirementFiles $Record $verified.Topology $retiring.Processes
    $runtime = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Service Fabric' -ErrorAction Stop
    Assert-FabricLiftGenerationPaths $Record $runtime
    Assert-FabricLiftFreshBootstrap $Record
    $marker = Join-Path $Record.dataRoot 'FabricLiftFreshOwnership.json'
    if ((Assert-FabricLiftProtectedFile $marker) -cne $Record.ownershipId -or
        (Get-FabricLiftHash $marker) -cne $Record.ownershipSha256) {
        throw (New-FabricLiftSafeException 'Fresh ownership marker does not match the operator pin.')
    }
    Assert-FabricLiftNativeGenerationConfiguration $Record $runtime
    # Sealing a large tree takes time. Only a clean, current observation authorizes native removal.
    $script:FabricLiftFreshStage = 'retiring-ports'
    Assert-FabricLiftStoppedHost $Endpoint -SkipClientProbe
    Assert-FabricLiftFreshPorts $NodeTypes
    $script:FabricLiftFreshStage = 'retiring-remove'
    $Record.phase = 'retiring-remove'
    Set-FabricLiftDedicatedState $Record
    # Native removal can delete FabricDataRoot even without -DeleteLog.
    $null = Remove-ServiceFabricNodeConfiguration -Force -Confirm:$false -ErrorAction Stop
    $script:FabricLiftFreshStage = 'retiring-verify'
    Assert-FabricLiftStoppedHost $Endpoint -SkipClientProbe
    $runtime = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Service Fabric' -ErrorAction Stop
    Assert-FabricLiftRegisteredGeneration $Record $runtime -AfterRemoval
    if (Test-FabricLiftConfigured $runtime -NativeOnly) {
        throw (New-FabricLiftSafeException 'Native removal did not confirm an unconfigured node.')
    }
    if (Test-Path -LiteralPath $Record.dataRoot) { Assert-FabricLiftLineage $Record.dataRoot $Record.dataLineage }
    if (Test-Path -LiteralPath $Record.logRoot) { Assert-FabricLiftLineage $Record.logRoot $Record.logLineage }
    $bootstrapManifest = Join-Path $Record.dataRoot 'clusterManifest.xml'
    Assert-FabricLiftNoReparsePath $bootstrapManifest 'retired bootstrap manifest'
    try {
        [void] [IO.File]::GetAttributes($bootstrapManifest)
        throw (New-FabricLiftSafeException 'Native removal left the dedicated bootstrap manifest.')
    } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
        # The SDK's unconfigured reply alone does not prove the old manifest was removed.
    }
    Assert-FabricLiftNativeSetupTarget $Record -AfterRemoval -Groups (Get-FabricLiftRuntimeGroups)
    # No archive, rename, or registry edits. Native may leave its root values
    # behind; only this transaction can replace exact old values after absence proof.
    $Record.phase = 'retired'
    Set-FabricLiftDedicatedState $Record
    return [pscustomobject][ordered]@{
        generationId = $Record.generation
        nativeRemovalConfirmed = $true
        dataPath = $Record.dataRoot
        logPath = $Record.logRoot
    }
}

function Invoke-FabricLiftFresh {
    param($Request)
    $script:FabricLiftFreshStage = 'preflight'
    $overwrite = Get-FabricLiftOverwrite $Request
    $roots = Resolve-FabricLiftOperationRoots $Request
    $endpoint = ConvertTo-FabricLiftEndpoint (Get-FabricLiftProperty $Request 'endpoint') -RequireDefault
    $nodeTypes = @(ConvertTo-FabricLiftNodeTypes (Get-FabricLiftProperty $Request 'nodeTypes'))
    Assert-FabricLiftAdministrator
    $mutex = Open-FabricLiftHostMutex
    try {
        Assert-FabricLiftDedicatedRoots $Request $roots
        foreach ($root in @('FabricDataRoot', 'FabricLogRoot')) {
            if ([Environment]::GetEnvironmentVariable($root) -or [Environment]::GetEnvironmentVariable($root, 'Machine')) {
                throw (New-FabricLiftSafeException 'Native root environment override blocks dedicated provisioning.')
            }
        }
        $runtimeKey = 'HKLM:\SOFTWARE\Microsoft\Service Fabric'
        $runtime = Get-ItemProperty -LiteralPath $runtimeKey -ErrorAction Stop
        $record = Get-FabricLiftDedicatedState
        if ($null -ne $record -and $record.phase -cne 'completed') {
            throw (New-FabricLiftSafeException 'Interrupted or missing dedicated generation; no operation will be retried.')
        }
        if ($null -eq $record) {
            if ($runtime.PSObject.Properties['FabricDataRoot'] -or $runtime.PSObject.Properties['FabricLogRoot']) {
                throw (New-FabricLiftSafeException 'Host has pre-existing native root registrations.' -Refusal Unowned)
            }
            if (Test-FabricLiftConfigured $runtime -NativeOnly) {
                throw (New-FabricLiftSafeException 'Configured host has no completed fresh ownership marker.' -Refusal Unowned)
            }
            $legacy = Get-FabricLiftBundlePath $nodeTypes $roots.WorkRoot $roots.DataRoot $roots.LogRoot
            if ($null -ne (Read-FabricLiftJsonObject (Get-FabricLiftFreshIntentPath $legacy) 'Fresh provision intent')) {
                throw (New-FabricLiftSafeException 'Interrupted fresh provisioning is not recoverable.')
            }
            Assert-FabricLiftStoppedHost $endpoint
            Assert-FabricLiftFreshPorts $nodeTypes
        }
        $install = Resolve-FabricLiftSdkInstall
        $generation = [guid]::NewGuid().ToString('N')
        $dataPath = Join-Path $roots.DataRoot $generation
        $logPath = Join-Path $roots.LogRoot $generation
        $config = ConvertTo-FabricLiftJson (New-FabricLiftConfigObject $install $nodeTypes $dataPath $logPath -Dedicated)
        # Compare desired inputs, not emitted paths containing a new generation ID.
        $desired = ConvertTo-FabricLiftJson (New-FabricLiftConfigObject $install $nodeTypes $roots.DataRoot $roots.LogRoot)
        $desiredHash = Get-FabricLiftTextHash $desired
        $topologyHash = Get-FabricLiftTopologyHash $nodeTypes $roots.DataRoot $roots.LogRoot
        if ($null -ne $record) {
            $previous = Get-FabricLiftOwnedDedicatedGeneration $record $roots $runtime $endpoint $install.CodePath
            $equal = $desiredHash -ceq $record.desiredSha256 -and $topologyHash -ceq $record.topologySha256
            if ($equal -and $overwrite -cne 'force') {
                $previous.Observation.bundlePath = $previous.BundlePath
                $previous.Observation | Add-Member -NotePropertyName generationId -NotePropertyValue $record.generation
                $previous.Observation | Add-Member -NotePropertyName retirementEligibleAtCompletion -NotePropertyValue $record.retirable
                $previous.Observation | Add-Member -NotePropertyName retirement -NotePropertyValue $null
                return $previous.Observation
            }
            if (-not $overwrite) {
                throw (New-FabricLiftSafeException 'Dedicated cluster configuration differs; no changes were made.' -Refusal ConfigurationMismatch)
            }
            if (!$record.retirable) { throw (New-FabricLiftSafeException 'Dedicated native tree was not proven at completion.') }
            Assert-FabricLiftRetirementFiles $record $previous.Topology
            Assert-FabricLiftFreshPorts $nodeTypes $previous
            Assert-FabricLiftRetirementInventory $record
        }

        $script:FabricLiftFreshStage = 'bundle'
        # Protect parents before any mkdir, including work paths that will hold receipts.
        foreach ($base in @($roots.WorkRoot, $roots.DataRoot, $roots.LogRoot,
                (Join-Path $roots.WorkRoot 'FabricLiftGenerations'))) {
            $null = @(Initialize-FabricLiftDedicatedRoot $base)
        }
        $dataLineage = @(New-FabricLiftDedicatedDirectory $dataPath)
        $logLineage = @(New-FabricLiftDedicatedDirectory $logPath)
        $bundle = New-FabricLiftBundle $Request $nodeTypes $roots.WorkRoot $dataPath $logPath `
            -Generation $generation -ConfigJson $config
        $ownership = New-FabricLiftFreshOwnership $bundle $nodeTypes $endpoint $dataPath $logPath $generation
        $pinPath = Join-Path $bundle.BundlePath 'OperatorPin.json'
        $pinHash = Get-FabricLiftHash $pinPath
        $workGeneration = Get-FabricLiftGenerationPath $roots.WorkRoot $generation
        if ($bundle.BundlePath -cne (Join-Path $workGeneration 'Bundle')) {
            throw (New-FabricLiftSafeException 'Desired bundle is not in the dedicated generation directory.')
        }
        $bundleLineage = @(Get-FabricLiftProtectedLineage $bundle.BundlePath)
        $deploymentLineage = @(New-FabricLiftDedicatedDirectory (Join-Path $workGeneration 'Deployments'))
        if ($ownership.configSha256 -cne (Get-FabricLiftTextHash $config) -or
            ($null -ne $record -and $ownership.manifestSha256 -ceq $record.manifestSha256)) {
            throw (New-FabricLiftSafeException 'Desired bundle does not match configuration or is not a new generation.')
        }
        $bundleFailure = 'Desired dedicated bundle changed during preflight.'
        Assert-FabricLiftDedicatedBundleFiles $bundle.BundlePath $ownership $pinHash $bundleFailure
        $retirement = $null
        if ($null -ne $record) {
            $script:FabricLiftFreshStage = 'retiring-proof'
            # Generation can take time. Repeat the old endpoint/health/identity proof just before retirement.
            if ((ConvertTo-FabricLiftJson (Get-FabricLiftDedicatedState)) -cne (ConvertTo-FabricLiftJson $record)) {
                throw (New-FabricLiftSafeException 'Dedicated machine ownership changed during preflight.')
            }
            $retirement = Invoke-FabricLiftRetireDedicated $record $roots $previous $nodeTypes $endpoint
        }
        $script:FabricLiftFreshStage = 'provisioning-preflight'
        $runtime = Get-ItemProperty -LiteralPath $runtimeKey -ErrorAction Stop
        if ($null -ne $retirement) {
            Assert-FabricLiftRegisteredGeneration $record $runtime -AfterRemoval
        } elseif ($runtime.PSObject.Properties['FabricDataRoot'] -or $runtime.PSObject.Properties['FabricLogRoot']) {
            throw (New-FabricLiftSafeException 'Host has pre-existing native root registrations.')
        }
        if (Test-FabricLiftConfigured $runtime -NativeOnly) {
            throw (New-FabricLiftSafeException 'Host is configured after dedicated preflight.')
        }
        Assert-FabricLiftStoppedHost $endpoint -SkipClientProbe:($null -ne $retirement)
        Assert-FabricLiftFreshPorts $nodeTypes
        if ($null -ne $retirement -and (Test-FabricLiftClientListener $endpoint)) {
            throw (New-FabricLiftSafeException 'Host is not empty because the cluster client port is occupied.')
        }
        Assert-FabricLiftLineage $dataPath $dataLineage
        Assert-FabricLiftLineage $logPath $logLineage
        Assert-FabricLiftLineage $bundle.BundlePath $bundleLineage
        Assert-FabricLiftLineage (Join-Path $workGeneration 'Deployments') $deploymentLineage
        if (-not (Test-FabricLiftPathEmpty $dataPath) -or -not (Test-FabricLiftPathEmpty $logPath)) {
            throw (New-FabricLiftSafeException 'New dedicated physical roots are not empty.')
        }

        $next = [pscustomobject][ordered]@{ schemaVersion = 3; phase = 'provisioning-native'; generation = $generation
            previousGeneration = if ($null -ne $retirement) { $record.generation } else { '' }
            endpoint = $endpoint; workRoot = $roots.WorkRoot; dataBase = $roots.DataRoot; logBase = $roots.LogRoot
            dataRoot = $dataPath; logRoot = $logPath; desiredSha256 = $desiredHash
            nodeTypes = $nodeTypes; manifestSha256 = $ownership.manifestSha256; topologySha256 = $topologyHash
            configSha256 = $ownership.configSha256; metadataSha256 = $ownership.metadataSha256
            bundlePinSha256 = $pinHash; ownershipId = ''; ownershipSha256 = ''
            retirable = $false; leaseSockets = @(); nativeSocketPins = @(); deploymentReceipts = @()
            dataLineage = $dataLineage; logLineage = $logLineage
            bundleLineage = $bundleLineage; deploymentLineage = $deploymentLineage
        }
        $manifestPath = Join-Path $bundle.BundlePath 'ClusterManifest.xml'
        $script:FabricLiftFreshStage = 'provisioning-native'
        Assert-FabricLiftDedicatedBundleFiles $bundle.BundlePath $ownership $pinHash $bundleFailure
        $null = Read-FabricLiftXmlFile $manifestPath $ownership.manifestSha256
        Write-FabricLiftUtf8File (Get-FabricLiftFreshIntentPath $bundle.BundlePath) (ConvertTo-FabricLiftJson $ownership) -CreateNew
        Set-FabricLiftDedicatedState $next
        $null = New-ServiceFabricNodeConfiguration -ClusterManifestPath $manifestPath `
            -FabricDataRoot $dataPath -FabricLogRoot $logPath -RunFabricHostServiceAsManual -ErrorAction Stop
        if ((Get-Service -Name FabricHostSvc -ErrorAction Stop).Status -cne 'Stopped') {
            throw (New-FabricLiftSafeException 'Native configuration started the host before the baseline was saved.')
        }
        $runtime = Get-ItemProperty -LiteralPath $runtimeKey -ErrorAction Stop
        Protect-FabricLiftNewNativeRoots $next $runtime
        Assert-FabricLiftGenerationPaths $next $runtime
        $groups = Get-FabricLiftRuntimeGroups
        Assert-FabricLiftNativeControlFile (Join-Path $dataPath 'clusterManifest.xml') $groups
        Assert-FabricLiftNativeGenerationConfiguration $next $runtime
        $null = Assert-FabricLiftActiveManifest $endpoint $ownership.manifestSha256 $nodeTypes `
            $dataPath $logPath -WorkRoot $roots.WorkRoot -SkipConnect -AllowMissingBootstrap
        Install-FabricLiftBootstrapFiles $bundle $dataPath
        Assert-FabricLiftFreshBootstrap $ownership
        foreach ($file in @('ClusterConfig.json', 'ClusterConfigMetadata.json')) {
            Assert-FabricLiftNativeControlFile (Join-Path $dataPath $file) $groups
        }
        $imageStore = Join-Path $dataPath 'ImageStoreShare'
        $null = Get-FabricLiftDirectoryId $imageStore
        if (-not (Test-FabricLiftDedicatedAcl (Get-FabricLiftDedicatedSecurityDescriptor $imageStore) -Runtime -Groups $groups)) {
            throw (New-FabricLiftSafeException 'Dedicated path is not administrator-protected.')
        }
        $null = Assert-FabricLiftActiveManifest $endpoint $ownership.manifestSha256 $nodeTypes `
            $dataPath $logPath -WorkRoot $roots.WorkRoot -SkipConnect -SkipSdkValidation
        $script:FabricLiftFreshStage = 'provisioning-readiness'
        $next.phase = 'provisioning-readiness'
        Set-FabricLiftDedicatedState $next
        Start-FabricLiftHostBounded
        $observation = Wait-FabricLiftObservationReady $endpoint -ExpectedManifestSha256 $ownership.manifestSha256 `
            -TimeoutSeconds 600 -ConsecutiveReady 2 -ClusterOnly
        $script:FabricLiftFreshStage = 'provisioning-proof'
        Assert-FabricLiftObservationTopology $observation $nodeTypes $ownership.manifestSha256
        $null = Assert-FabricLiftActiveManifest $endpoint $ownership.manifestSha256 $nodeTypes `
            $dataPath $logPath -WorkRoot $roots.WorkRoot -SkipSdkValidation
        $runtime = Get-ItemProperty -LiteralPath $runtimeKey -ErrorAction Stop
        Assert-FabricLiftGenerationPaths $next $runtime
        Assert-FabricLiftNativeGenerationConfiguration $next $runtime
        Assert-FabricLiftFreshBootstrap $ownership
        $ownershipPath = Join-Path $dataPath 'FabricLiftFreshOwnership.json'
        Write-FabricLiftUtf8File $ownershipPath (ConvertTo-FabricLiftJson $ownership) -CreateNew -AdministratorOnly
        $next.ownershipId = Assert-FabricLiftProtectedFile $ownershipPath
        $next.ownershipSha256 = Get-FabricLiftHash $ownershipPath
        $topology = New-FabricLiftExpectedTopology $nodeTypes
        $groups = Get-FabricLiftRuntimeGroups
        $next.retirable = (Test-FabricLiftNativeGenerationTree $dataPath $topology -Data `
                -Groups $groups -ExpectedId $next.dataLineage[-1]) -and
            (Test-FabricLiftNativeGenerationTree $logPath $topology -Groups $groups -ExpectedId $next.logLineage[-1])
        $sockets = @(Get-FabricLiftHostSockets)
        $next.leaseSockets = @(foreach ($socket in $sockets) {
            if (Test-FabricLiftOldLeaseSocket $socket $topology) {
                "$($socket.Address):$($socket.Port):$($socket.Created)"
            }
        })
        $native = @{ Record = $next; Topology = $topology; CodePath = $install.CodePath }
        $socketProof = @{ Processes = @{} }
        $next.nativeSocketPins = @(foreach ($socket in $sockets) {
            if (-not $socket.Created -or [long] $socket.Created % [TimeSpan]::TicksPerSecond -ne 0) { continue }
            try {
                $proof = Get-FabricLiftNativeSocketProof $socket $native $socketProof
                if ($null -ne $proof -and $proof.Rounded) { $proof.Pin }
            } catch {
                # Unknown at readiness grants no future reset authority.
                Write-Verbose "Native socket pin could not be established: $($_.Exception.Message)"
            }
        })
        $next.phase = 'completed'
        Set-FabricLiftDedicatedState $next
        $observation.bundlePath = $bundle.BundlePath
        $observation | Add-Member -NotePropertyName generationId -NotePropertyValue $generation
        $observation | Add-Member -NotePropertyName retirementEligibleAtCompletion -NotePropertyValue $next.retirable
        $observation | Add-Member -NotePropertyName retirement -NotePropertyValue $retirement
        return $observation
    } finally {
        Close-FabricLiftHostMutex $mutex
    }
}

function Get-FabricLiftDeploymentGenerationRoot {
    param($Request, $Roots, [string] $Pin)
    $generation = Get-FabricLiftProperty $Request 'generationId'
    $state = Get-FabricLiftDedicatedState
    if ($null -eq $generation -and $null -eq $state) { return $Roots.WorkRoot }
    if ($generation -isnot [string] -or -not $Roots.DataRoot -or -not $Roots.LogRoot) {
        throw (New-FabricLiftSafeException 'Dedicated deployment requires generation and roots.')
    }
    if ($null -eq $state -or $state.phase -cne 'completed' -or $state.generation -cne $generation -or
        $state.manifestSha256 -cne $Pin -or $state.workRoot -cne $Roots.WorkRoot -or
        $state.dataBase -cne $Roots.DataRoot -or $state.logBase -cne $Roots.LogRoot) {
        throw (New-FabricLiftSafeException 'Dedicated deployment does not match the completed generation.')
    }
    Assert-FabricLiftGenerationPaths $state (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Service Fabric' -ErrorAction Stop)
    return Get-FabricLiftGenerationPath $Roots.WorkRoot $generation
}
