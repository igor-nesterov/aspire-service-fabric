Set-StrictMode -Version 2.0

function New-FabricLiftSafeException {
    param([string] $Message, [ValidateSet('Unowned', 'ConfigurationMismatch')] [string] $Refusal)
    $exception = New-Object InvalidOperationException($Message)
    $exception.Data['FabricLiftSafeFailure'] = $true
    if ($Refusal) { $exception.Data['FabricLiftRefusal'] = $Refusal }
    return $exception
}

function Get-FabricLiftFreshFailureCategory {
    param([Exception] $Exception)
    $category = 'unexpected'
    for ($cause = $Exception; $null -ne $cause; $cause = $cause.InnerException) {
        if ($cause -is [UnauthorizedAccessException]) { return 'access-denied' }
        if ($cause -is [TimeoutException] -or $cause.GetType().FullName -ceq 'System.ServiceProcess.TimeoutException') {
            return 'timeout'
        }
        $code = if ($cause -is [ComponentModel.Win32Exception]) { $cause.NativeErrorCode }
        if ($cause -is [IO.IOException]) {
            $category = 'io'
            if (($cause.HResult -band -65536) -eq -2147024896) { $code = $cause.HResult -band 65535 }
        }
        switch ($code) {
            { $_ -in @(2, 3) } { return 'not-found' }
            5 { return 'access-denied' }
            { $_ -in @(32, 33) } { return 'in-use' }
            { $_ -in @(1051, 1061, 1062) } { return 'service-control' }
            { $_ -in @(1053, 1460) } { return 'timeout' }
        }
        if ($cause.Data['FabricLiftSafeFailure']) { $category = 'proof-refused' }
    }
    return $category
}

function Read-FabricLiftRequest {
    $raw = [Console]::In.ReadToEnd()
    if ([string]::IsNullOrWhiteSpace($raw) -or $raw.Length -gt 1048576) {
        throw (New-FabricLiftSafeException 'Input must be a non-empty JSON object no larger than 1 MiB.')
    }

    $request = $raw | ConvertFrom-Json
    if ($null -eq $request -or $request -is [array]) {
        throw (New-FabricLiftSafeException 'Input must be one JSON object.')
    }

    $operation = Get-FabricLiftProperty $request 'operation'
    if (@('observe', 'bundle', 'fresh', 'deploy', 'validate') -notcontains $operation) {
        throw (New-FabricLiftSafeException 'Operation is not supported.')
    }

    $request
}

function Get-FabricLiftProperty {
    param(
        [Parameter(Mandatory = $true)] $Object,
        [Parameter(Mandatory = $true)] [string] $Name
    )
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) { return $null }
    return $property.Value
}

function ConvertTo-FabricLiftJson {
    param([Parameter(Mandatory = $true)] $Value)
    return ConvertTo-Json -InputObject $Value -Depth 100 -Compress
}

function Write-FabricLiftUtf8File {
    param(
        [Parameter(Mandatory = $true)] [string] $Path,
        [Parameter(Mandatory = $true)] [AllowEmptyString()] [string] $Text,
        [switch] $CreateNew,
        [switch] $AdministratorOnly
    )
    Assert-FabricLiftNoReparsePath $Path 'output file'
    $parent = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $parent -PathType Container)) {
        [void](New-Item -ItemType Directory -Path $parent -Force)
    }
    $encoding = New-Object Text.UTF8Encoding($false, $true)
    if ($CreateNew) {
        $stream = if ($AdministratorOnly) {
            $acl = [Security.AccessControl.FileSecurity]::new()
            $acl.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;;FA;;;BA)(A;;FA;;;SY)')
            [IO.FileStream]::new($Path, [IO.FileMode]::CreateNew, [Security.AccessControl.FileSystemRights]::Write,
                [IO.FileShare]::None, 4096, [IO.FileOptions]::None, $acl)
        } else {
            [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
        }
        try {
            $bytes = $encoding.GetBytes($Text)
            $stream.Write($bytes, 0, $bytes.Length)
            $stream.Flush($true)
        } finally {
            $stream.Dispose()
        }
    } else {
        [IO.File]::WriteAllText($Path, $Text, $encoding)
    }
}

function Read-FabricLiftJsonObject {
    param([string] $Path, [string] $Purpose)
    Assert-FabricLiftNoReparsePath $Path $Purpose
    try {
        $bytes = [IO.File]::ReadAllBytes($Path)
    } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
        return $null
    }
    try {
        $encoding = New-Object Text.UTF8Encoding($false, $true)
        $text = $encoding.GetString($bytes).TrimStart([char] 0xFEFF)
        if (-not $text.TrimStart().StartsWith('{')) { throw 'Expected a JSON object.' }
        $value = ConvertFrom-Json -InputObject $text -ErrorAction Stop
        if ($value -isnot [pscustomobject]) { throw 'Expected a JSON object.' }
        return $value
    } catch {
        throw (New-FabricLiftSafeException "$Purpose JSON is invalid.")
    }
}

function Get-FabricLiftString {
    param(
        $Value,
        [string] $Name,
        [switch] $Required,
        [int] $MaximumLength = 32768
    )
    if ($null -eq $Value) {
        if ($Required) { throw (New-FabricLiftSafeException "$Name is required.") }
        return $null
    }
    if ($Value -isnot [string]) { throw (New-FabricLiftSafeException "$Name must be a string.") }
    $text = [string] $Value
    if ($Required -and [string]::IsNullOrWhiteSpace($text)) {
        throw (New-FabricLiftSafeException "$Name must not be empty.")
    }
    if ($text.Length -gt $MaximumLength -or $text.IndexOf([char] 0) -ge 0) {
        throw (New-FabricLiftSafeException "$Name is invalid.")
    }
    return $text
}

function Resolve-FabricLiftLocalPath {
    param(
        $Value,
        [string] $Name,
        [switch] $MustExist
    )
    $text = Get-FabricLiftString $Value $Name -Required -MaximumLength 4096
    if ($text -notmatch '^[A-Za-z]:[\\/]') {
        throw (New-FabricLiftSafeException "$Name must be an absolute drive path.")
    }
    try {
        $full = [IO.Path]::GetFullPath($text)
    } catch {
        throw (New-FabricLiftSafeException "$Name is not a valid local path.")
    }
    $root = [IO.Path]::GetPathRoot($full)
    if ($root -notmatch '^[A-Za-z]:\\$' -or $full -eq $root) {
        throw (New-FabricLiftSafeException "$Name must be a directory or file below a local drive root.")
    }
    Assert-FabricLiftNoReparsePath $full $Name
    if ($MustExist -and -not (Test-Path -LiteralPath $full)) {
        throw (New-FabricLiftSafeException "$Name does not exist.")
    }
    return $full.TrimEnd('\')
}

function Assert-FabricLiftNoReparsePath {
    param([string] $Path, [string] $Name)
    $ancestors = New-Object 'Collections.Generic.Stack[string]'
    $current = $Path
    while ($current) {
        $ancestors.Push($current)
        $parent = Split-Path -Parent $current
        if ($parent -ceq $current -or [string]::IsNullOrEmpty($parent)) { break }
        $current = $parent
    }
    foreach ($ancestor in $ancestors) {
        try {
            $attributes = [IO.File]::GetAttributes($ancestor)
            if ($attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw (New-FabricLiftSafeException "$Name cannot contain reparse points.")
            }
        } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
            # Missing entries are allowed; all existing ancestors have been checked first.
        }
    }
}

function Test-FabricLiftPathContains {
    param([string] $Parent, [string] $Child)
    $a = $Parent.TrimEnd('\') + '\'
    $b = $Child.TrimEnd('\') + '\'
    return $b.StartsWith($a, [StringComparison]::OrdinalIgnoreCase)
}

function Assert-FabricLiftDistinctRoots {
    param([string] $WorkRoot, [string] $DataRoot, [string] $LogRoot)
    $roots = @($WorkRoot, $DataRoot, $LogRoot)
    for ($i = 0; $i -lt $roots.Count; $i++) {
        for ($j = $i + 1; $j -lt $roots.Count; $j++) {
            if ((Test-FabricLiftPathContains $roots[$i] $roots[$j]) -or
                (Test-FabricLiftPathContains $roots[$j] $roots[$i])) {
                throw (New-FabricLiftSafeException 'Work, data, and log roots must be distinct and non-overlapping.')
            }
        }
    }
}

function ConvertTo-FabricLiftEndpoint {
    param($Value, [switch] $RequireDefault)
    $endpoint = Get-FabricLiftString $Value 'endpoint' -Required -MaximumLength 128
    if ($endpoint -notmatch '^127\.0\.0\.([0-9]{1,3}):([0-9]{1,5})$') {
        throw (New-FabricLiftSafeException 'Endpoint must be a numeric IPv4 loopback address and port.')
    }
    $octet = [int] $Matches[1]
    $port = [int] $Matches[2]
    if ($octet -lt 1 -or $octet -gt 255 -or $port -lt 1 -or $port -gt 65535) {
        throw (New-FabricLiftSafeException 'Endpoint is outside the local loopback range.')
    }
    if ($RequireDefault -and $endpoint -cne '127.0.0.1:19000') {
        throw (New-FabricLiftSafeException 'Provisioning operations require endpoint 127.0.0.1:19000.')
    }
    return $endpoint
}

function ConvertTo-FabricLiftNodeTypes {
    param($Value)
    if ($null -eq $Value) { throw (New-FabricLiftSafeException 'nodeTypes is required.') }
    $types = @($Value)
    if ($types.Count -lt 1 -or $types.Count -gt 8) {
        throw (New-FabricLiftSafeException 'nodeTypes must contain from one to eight entries.')
    }
    $names = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    $result = New-Object Collections.ArrayList
    foreach ($type in $types) {
        $name = Get-FabricLiftString (Get-FabricLiftProperty $type 'name') 'node type name' -Required -MaximumLength 64
        if ($name -notmatch '^[A-Za-z][A-Za-z0-9_-]{0,63}$') {
            throw (New-FabricLiftSafeException 'A node type name is invalid.')
        }
        if (-not $names.Add($name)) { throw (New-FabricLiftSafeException 'Node type names must be unique.') }
        $countValue = Get-FabricLiftProperty $type 'count'
        $count = 0
        if (-not [int]::TryParse([string] $countValue, [ref] $count) -or $count -lt 1 -or $count -gt 3) {
            throw (New-FabricLiftSafeException 'Each node type count must be an integer from one to three.')
        }
        [void] $result.Add([pscustomobject][ordered]@{ name = $name; count = $count })
    }
    return @($result)
}

function ConvertTo-FabricLiftParameters {
    param($Value)
    $result = @{}
    if ($null -eq $Value) { return $result }
    $properties = @($Value.PSObject.Properties)
    if ($properties.Count -gt 256) { throw (New-FabricLiftSafeException 'Too many application parameters.') }
    foreach ($property in $properties) {
        $name = Get-FabricLiftString $property.Name 'parameter name' -Required -MaximumLength 128
        $text = Get-FabricLiftString $property.Value 'parameter value' -MaximumLength 16384
        if ($null -eq $text) { throw (New-FabricLiftSafeException 'Application parameter values must be strings.') }
        if ($name -match '[\x00-\x1F]') { throw (New-FabricLiftSafeException 'A parameter name is invalid.') }
        $result[$name] = $text
    }
    return $result
}

function Resolve-FabricLiftSdkInstall {
    $runtimeKey = 'HKLM:\SOFTWARE\Microsoft\Service Fabric'
    $sdkKey = 'HKLM:\SOFTWARE\Microsoft\Service Fabric SDK'
    if (-not (Test-Path -LiteralPath $runtimeKey) -or -not (Test-Path -LiteralPath $sdkKey)) {
        throw (New-FabricLiftSafeException 'Pinned Service Fabric runtime and SDK are required.')
    }
    $runtime = Get-ItemProperty -LiteralPath $runtimeKey
    $sdk = Get-ItemProperty -LiteralPath $sdkKey
    if ((Get-FabricLiftProperty $runtime 'FabricVersion') -cne '11.3.365.1' -or
        (Get-FabricLiftProperty $sdk 'FabricSDKVersion') -cne '8.3.365.1') {
        throw (New-FabricLiftSafeException 'Installed Service Fabric runtime or SDK version is not pinned.')
    }

    $codePath = Resolve-FabricLiftLocalPath (Get-FabricLiftProperty $runtime 'FabricCodePath') 'FabricCodePath' -MustExist
    $sdkPath = Resolve-FabricLiftLocalPath (Get-FabricLiftProperty $sdk 'FabricSDKInstallPath') 'FabricSDKInstallPath' -MustExist
    $template = Join-Path $sdkPath 'ClusterSetup\NonSecure\OneNode\ClusterManifestTemplate.json'
    $deploymentManager = Join-Path $codePath 'Microsoft.ServiceFabric.DeploymentManager.dll'
    if (-not (Test-Path -LiteralPath $template -PathType Leaf) -or
        -not (Test-Path -LiteralPath $deploymentManager -PathType Leaf)) {
        throw (New-FabricLiftSafeException 'Pinned SDK private generator artifacts are missing.')
    }

    [pscustomobject]@{
        Runtime = $runtime
        Sdk = $sdk
        CodePath = $codePath
        SdkPath = $sdkPath
        TemplatePath = $template
        DeploymentManagerPath = $deploymentManager
    }
}

function Import-FabricLiftServiceFabricModule {
    if (Get-Module ServiceFabric) { return }
    if ($PSVersionTable.PSVersion.Major -ge 6) {
        Import-Module ServiceFabric -SkipEditionCheck -Force
    } else {
        Import-Module ServiceFabric -Force
    }
}

function Get-FabricLiftPrivateStandaloneUtility {
    param([Parameter(Mandatory = $true)] $Install)
    Import-FabricLiftServiceFabricModule
    Assert-FabricLiftNoReparsePath $Install.DeploymentManagerPath 'DeploymentManager assembly'
    [void][Reflection.Assembly]::LoadFrom($Install.DeploymentManagerPath)
    $type = [type]'Microsoft.ServiceFabric.DeploymentManager.Common.StandaloneUtility'
    $modelPath = Join-Path $Install.CodePath 'System.Fabric.Management.ServiceModel.dll'
    Assert-FabricLiftNoReparsePath $modelPath 'Service Fabric service model assembly'
    $manifestType = [Reflection.Assembly]::LoadFrom($modelPath).GetType(
        'System.Fabric.Management.ServiceModel.ClusterManifestType', $true)
    $flags = [Reflection.BindingFlags]'Static,Public,NonPublic'
    $getResource = $type.GetMethod(
        'GetClusterResource',
        $flags,
        $null,
        [type[]]@([string], [string]),
        $null)
    $toFile = $type.GetMethod('ClusterManifestToFile', $flags, $null,
        [type[]]@($manifestType, [string], [string]), $null)
    $settings = $type.GetMethod(
        'GetStandAloneClusterSerializerSettings',
        $flags,
        $null,
        [type[]]@(),
        $null)
    if ($null -eq $getResource -or $getResource.ReturnType.FullName -cne
            'Microsoft.ServiceFabric.DeploymentManager.Common.StandAloneCluster' -or
        $null -eq $toFile -or $toFile.ReturnType -ne [IO.FileInfo] -or
        $toFile.GetParameters()[0].ParameterType -ne $manifestType -or
        $toFile.GetParameters()[1].ParameterType -ne [string] -or
        $toFile.GetParameters()[2].ParameterType -ne [string] -or
        $null -eq $settings -or $settings.ReturnType.FullName -cne 'Newtonsoft.Json.JsonSerializerSettings') {
        throw (New-FabricLiftSafeException 'Pinned private DeploymentManager signatures are unavailable.')
    }
    [pscustomobject]@{ Type = $type; GetResource = $getResource; ToFile = $toFile; SerializerSettings = $settings }
}

function Get-FabricLiftHash {
    param([Parameter(Mandatory = $true)] [string] $Path)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $stream = [IO.File]::OpenRead($Path)
        try {
            return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '')
        } finally {
            $stream.Dispose()
        }
    } finally {
        $sha.Dispose()
    }
}

function Get-FabricLiftTextHash {
    param([Parameter(Mandatory = $true)] [string] $Text)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes($Text)
        return [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '')
    } finally {
        $sha.Dispose()
    }
}

function Get-FabricLiftTopologyHash {
    param($NodeTypes, [string] $DataRoot, [string] $LogRoot)
    $canonical = [ordered]@{
        nodeTypes = @($NodeTypes | ForEach-Object { [ordered]@{ name = $_.name; count = $_.count } })
        dataRoot = $DataRoot
        logRoot = $LogRoot
        version = 'FabricLift-1'
    }
    return Get-FabricLiftTextHash (ConvertTo-FabricLiftJson $canonical)
}

function Open-FabricLiftHostMutex {
    $mutex = New-Object Threading.Mutex($false, 'Global\FabricLift-Host')
    try {
        if ($mutex.WaitOne([TimeSpan]::FromSeconds(30))) { return $mutex }
        throw (New-FabricLiftSafeException 'Timed out waiting for the host mutex.')
    } catch [Threading.AbandonedMutexException] {
        # Windows granted ownership. The operation still rechecks persistent state under the lock.
        return $mutex
    } catch {
        $mutex.Dispose()
        throw
    }
}

function Close-FabricLiftHostMutex {
    param([Parameter(Mandatory = $true)] [Threading.Mutex] $Mutex)
    try { $Mutex.ReleaseMutex() } finally { $Mutex.Dispose() }
}

function Assert-FabricLiftAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw (New-FabricLiftSafeException 'Fresh provisioning requires an administrator process.')
    }
}

function Connect-FabricLiftCluster {
    # Dot-source from the query owner's scope: native cmdlets store their connection in that scope.
    param([string] $Endpoint, [DateTime] $Deadline = [DateTime]::MaxValue)
    Import-FabricLiftServiceFabricModule
    $timeout = Get-FabricLiftRemainingTimeout $Deadline 15
    $null = Connect-ServiceFabricCluster -ConnectionEndpoint $Endpoint `
        -ConnectionInitializationTimeoutInSec $timeout -TimeoutSec $timeout -ErrorAction Stop
}

function Get-FabricLiftRemainingTimeout {
    param([DateTime] $Deadline, [int] $Maximum = 30)
    $seconds = [Math]::Floor(($Deadline - [DateTime]::UtcNow).TotalSeconds)
    if ($seconds -lt 1) { throw (New-FabricLiftSafeException 'The operation reached its deadline.') }
    return [int] [Math]::Min([double] $Maximum, $seconds)
}

function Get-FabricLiftXmlHash {
    param([xml] $Document)
    Add-Type -AssemblyName System.Security
    $canonical = New-Object Security.Cryptography.Xml.XmlDsigExcC14NTransform
    $canonical.LoadInput($Document)
    $stream = $canonical.GetOutput([IO.Stream])
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '')
    } finally {
        $stream.Dispose()
        $sha.Dispose()
    }
}

function Read-FabricLiftXmlFile {
    param([string] $Path, [string] $ExpectedManifestSha256, [switch] $ExactNativeEntry)
    if ($ExactNativeEntry) {
        $null = Get-FabricLiftDirectoryId $Path $false
        $stream = [IO.File]::OpenRead('\\?\' + $Path)
    } else {
        Assert-FabricLiftNoReparsePath $Path 'manifest path'
        $stream = [IO.File]::OpenRead($Path)
    }
    try {
        if ($ExpectedManifestSha256) {
            $sha = [Security.Cryptography.SHA256]::Create()
            try {
                $hash = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '')
            } finally {
                $sha.Dispose()
            }
            if ($hash -ine $ExpectedManifestSha256) {
                throw (New-FabricLiftSafeException 'The local manifest does not match the operator pin.')
            }
            $stream.Position = 0
        }
        $xml = New-Object Xml.XmlDocument
        $xml.XmlResolver = $null
        $settings = [Xml.XmlReaderSettings]::new()
        $settings.XmlResolver = $null
        $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
        $reader = [Xml.XmlReader]::Create($stream, $settings)
        try {
            $xml.Load($reader)
            return $xml
        } finally { $reader.Dispose() }
    } finally {
        $stream.Dispose()
    }
}

function Assert-FabricLiftEndpointManifest {
    param([xml] $Local, [DateTime] $Deadline)
    [xml] $live = Get-ServiceFabricClusterManifest -TimeoutSec (Get-FabricLiftRemainingTimeout $Deadline) -ErrorAction Stop
    if ((Get-FabricLiftXmlHash $live) -cne (Get-FabricLiftXmlHash $Local)) {
        throw (New-FabricLiftSafeException 'The connected endpoint does not serve the pinned manifest.')
    }
}

function Get-FabricLiftHealthText {
    param($Value)
    if ($null -eq $Value) { return 'Unknown' }
    $state = Get-FabricLiftProperty $Value 'AggregatedHealthState'
    if ($null -eq $state) { $state = Get-FabricLiftProperty $Value 'HealthState' }
    if ($null -eq $state) { return [string] $Value }
    return [string] $state
}

function Test-FabricLiftApplicationPlacement {
    param($Application, $Replicas, $Nodes, [DateTime] $Deadline, [string[]] $DefaultServices)
    if ($Application.ApplicationStatus -cne 'Ready') { return $false }
    $services = @(Get-ServiceFabricService -ApplicationName $Application.ApplicationName `
        -TimeoutSec (Get-FabricLiftRemainingTimeout $Deadline))
    if ($services.Count -eq 0) { return $false }
    $names = @($services | ForEach-Object { [string] $_.ServiceName })
    foreach ($expected in $DefaultServices) {
        if ($names -cnotcontains $expected) { return $false }
    }

    $upNodes = @($Nodes | Where-Object NodeStatus -CEQ 'Up' | ForEach-Object NodeName)
    $partitionIds = New-Object 'Collections.Generic.HashSet[guid]'
    foreach ($service in $services) {
        $description = Get-ServiceFabricServiceDescription -ServiceName $service.ServiceName `
            -TimeoutSec (Get-FabricLiftRemainingTimeout $Deadline)
        $scheme = $description.PartitionSchemeDescription
        $desiredPartitions = switch ([string] $scheme.Scheme) {
            'Singleton' { 1 }
            'Named' { $scheme.PartitionNames.Count }
            'UniformInt64Range' { $scheme.PartitionCount }
            default { return $false }
        }
        $partitions = @(Get-ServiceFabricPartition -ServiceName $service.ServiceName `
            -TimeoutSec (Get-FabricLiftRemainingTimeout $Deadline))
        if ($desiredPartitions -lt 1 -or $partitions.Count -ne $desiredPartitions) { return $false }
        foreach ($partition in $partitions) {
            $id = [guid] $partition.PartitionInformation.Id
            if ($id -eq [guid]::Empty -or -not $partitionIds.Add($id) -or
                $partition.PartitionStatus -cne 'Ready' -or
                [string] $partition.ServiceKind -cne [string] $description.Kind) { return $false }
            $placed = @($Replicas | Where-Object {
                $_.partitionId -eq $id -and $_.serviceName -ceq [string] $service.ServiceName -and
                    $_.status -ceq 'Ready' -and $upNodes -ccontains $_.nodeName -and $null -ne $_.id
            })
            if ($placed.Count -ne @($placed | Group-Object nodeName).Count -or
                $placed.Count -ne @($placed | Group-Object id).Count) { return $false }

            if ($partition.ServiceKind -ceq 'Stateless') {
                $desired = $description.InstanceCount
                if ($desired -eq -1) {
                    # Partition InstanceCount is observed, not the target. The cmdlet formats no constraints as 'None'.
                    $constraints = $description.PlacementConstraints
                    if (($constraints -cne 'None' -and -not [string]::IsNullOrWhiteSpace($constraints)) -or
                        $description.PlacementPolicies.Count -ne 0) { return $false }
                    $desired = $upNodes.Count
                }
                if ($desired -lt 1 -or $placed.Count -lt $desired) { return $false }
            } elseif ($partition.ServiceKind -ceq 'Stateful') {
                $target = [Math]::Max([long] $partition.TargetReplicaSetSize, [long] $description.TargetReplicaSetSize)
                $minimum = [Math]::Max([long] $partition.MinReplicaSetSize, [long] $description.MinReplicaSetSize)
                $primary = @($placed | Where-Object role -CEQ 'Primary').Count
                $active = @($placed | Where-Object role -CEQ 'ActiveSecondary').Count + $primary
                $auxiliary = @($placed | Where-Object role -In @('ActiveAuxiliary', 'PrimaryAuxiliary')).Count
                $partitionAuxiliary = $partition.AuxiliaryReplicaCount
                if ('None' -ceq $partitionAuxiliary) { $partitionAuxiliary = 0 }
                if ($minimum -lt 1 -or $target -lt $minimum -or $primary -ne 1 -or $active -lt $target -or
                    $auxiliary -lt [Math]::Max([long] $partitionAuxiliary, [long] $description.AuxiliaryReplicaCount)) {
                    return $false
                }
            } else {
                return $false
            }
        }
    }
    return $true
}

function Get-FabricLiftObservation {
    param([string] $Endpoint, [string] $OnlyApplicationName, [string] $ExpectedManifestSha256,
        [DateTime] $Deadline = [DateTime]::UtcNow.AddSeconds(28), [string] $WorkRoot, [hashtable] $OwnedDeployments,
        [switch] $ClusterOnly, [string] $Generation)
    . Connect-FabricLiftCluster $Endpoint -Deadline $Deadline
    $manifestHash = ''
    $storeRoot = $null
    $runtime = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Service Fabric'
    $dataRoot = Get-FabricLiftProperty $runtime 'FabricDataRoot'
    if (-not [string]::IsNullOrWhiteSpace($dataRoot)) {
        $manifestPath = Join-Path $dataRoot 'clusterManifest.xml'
        if (Test-Path -LiteralPath $manifestPath -PathType Leaf) {
            if ($ExpectedManifestSha256) {
                $native = Read-FabricLiftXmlFile $manifestPath $ExpectedManifestSha256
                Assert-FabricLiftEndpointManifest $native $Deadline
                $manifestHash = $ExpectedManifestSha256
                if ($null -ne $OwnedDeployments) {
                    $storeRoot = Get-FabricLiftPinnedImageStore $native $dataRoot
                }
            } else {
                $manifestHash = Get-FabricLiftHash $manifestPath
            }
        }
    }
    if ($ExpectedManifestSha256 -and -not $manifestHash) {
        throw (New-FabricLiftSafeException 'The local manifest is missing.')
    }
    $clusterHealth = Get-ServiceFabricClusterHealth -TimeoutSec (Get-FabricLiftRemainingTimeout $Deadline)
    $nodes = @(Get-ServiceFabricNode -TimeoutSec (Get-FabricLiftRemainingTimeout $Deadline))
    $nodeResult = @($nodes | ForEach-Object {
        $nodeHealth = Get-ServiceFabricNodeHealth -NodeName $_.NodeName -TimeoutSec (Get-FabricLiftRemainingTimeout $Deadline)
        [pscustomobject][ordered]@{
            name = [string] $_.NodeName
            nodeType = [string] $_.NodeType
            ipOrFqdn = [string] (Get-FabricLiftProperty $_ 'IpAddressOrFQDN')
            status = [string] (Get-FabricLiftProperty $_ 'NodeStatus')
            health = Get-FabricLiftHealthText $nodeHealth
        }
    })

    $apps = if ($ClusterOnly) {
        @()
    } elseif ($OnlyApplicationName) {
        @(Get-ServiceFabricApplication -ApplicationName $OnlyApplicationName -TimeoutSec (Get-FabricLiftRemainingTimeout $Deadline))
    } else {
        @(Get-ServiceFabricApplication -TimeoutSec (Get-FabricLiftRemainingTimeout $Deadline) | Where-Object {
            [string] $_.ApplicationName -ne 'fabric:/System'
        })
    }
    $applications = @($apps | ForEach-Object {
        $app = $_
        $health = $null
        try {
            $health = Get-ServiceFabricApplicationHealth -ApplicationName $app.ApplicationName `
                -TimeoutSec (Get-FabricLiftRemainingTimeout $Deadline)
        } catch {
            # The application can still be provisioning or disappear during this observation.
        }
        $replicas = New-Object Collections.ArrayList
        $replicasKnown = $true
        foreach ($node in $nodes) {
            try {
                $deployed = @(Get-ServiceFabricDeployedReplica -NodeName $node.NodeName `
                    -ApplicationName $app.ApplicationName -TimeoutSec (Get-FabricLiftRemainingTimeout $Deadline))
            } catch {
                $deployed = @()
                $replicasKnown = $false
            }
            foreach ($replica in $deployed) {
                $status = Get-FabricLiftProperty $replica 'ReplicaStatus'
                if ($null -eq $status) { $status = Get-FabricLiftProperty $replica 'Status' }
                $id = Get-FabricLiftProperty $replica 'InstanceId'
                if ($null -eq $id) { $id = Get-FabricLiftProperty $replica 'ReplicaId' }
                [void] $replicas.Add([pscustomobject][ordered]@{
                    nodeName = [string] $node.NodeName
                    serviceName = [string] (Get-FabricLiftProperty $replica 'ServiceName')
                    status = [string] $status
                    partitionId = Get-FabricLiftProperty $replica 'PartitionId'
                    id = $id
                    role = [string] (Get-FabricLiftProperty $replica 'ReplicaRole')
                })
            }
        }
        $name = [string] $app.ApplicationName
        $owner = $null
        $ready = $false
        try {
            if ($null -ne $OwnedDeployments -and $OwnedDeployments.ContainsKey($name)) {
                $owner = Get-FabricLiftObservedDeployment $app $WorkRoot $storeRoot $ExpectedManifestSha256 `
                    $OwnedDeployments[$name] $Deadline $Generation
            }
            if ($replicasKnown -and (Get-FabricLiftHealthText $health) -ceq 'Ok' -and
                ($null -eq $OwnedDeployments -or $null -ne $owner)) {
                $defaults = if ($null -ne $owner) { $owner.DefaultServices } else { @() }
                $ready = Test-FabricLiftApplicationPlacement $app $replicas $nodes $Deadline $defaults
            }
        } catch {
            # Unknown or changing query data never marks an application ready.
            $ready = $false
        }
        [pscustomobject][ordered]@{
            name = $name
            health = if ($replicasKnown) { Get-FabricLiftHealthText $health } else { 'Unknown' }
            replicas = @($replicas)
            ready = $ready
            deploymentId = if ($null -ne $owner) { $owner.Id } else { $null }
        }
    })

    $uosHealth = 'Unknown'
    try {
        $uos = Get-ServiceFabricServiceHealth `
            -ServiceName 'fabric:/System/UpgradeOrchestrationService' -TimeoutSec (Get-FabricLiftRemainingTimeout $Deadline)
        $uosHealth = Get-FabricLiftHealthText $uos
    } catch {
        $uosHealth = 'Unknown'
    }

    [pscustomobject][ordered]@{
        health = Get-FabricLiftHealthText $clusterHealth
        uosHealth = $uosHealth
        nodes = $nodeResult
        applications = $applications
        manifestSha256 = $manifestHash
        bundlePath = ''
    }
}

function Test-FabricLiftObservationReady {
    param($Observation)
    if ($Observation.health -cne 'Ok' -or $Observation.uosHealth -cne 'Ok' -or
        @($Observation.nodes).Count -eq 0) {
        return $false
    }
    foreach ($node in $Observation.nodes) {
        if ($node.health -cne 'Ok' -or $node.status -cne 'Up') { return $false }
    }
    return $true
}

function Wait-FabricLiftObservationReady {
    param(
        [string] $Endpoint,
        [string] $OnlyApplicationName,
        [int] $TimeoutSeconds = 600,
        [switch] $RequireApplication,
        [string] $ExpectedManifestSha256,
        [DateTime] $Deadline = [DateTime]::MaxValue,
        [string] $WorkRoot,
        [hashtable] $OwnedDeployments,
        [int] $ConsecutiveReady = 1,
        [switch] $ClusterOnly,
        [string] $Generation
    )
    $limit = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    if ($Deadline -gt $limit) { $Deadline = $limit }
    $last = $null
    $readyCount = 0
    while ([DateTime]::UtcNow -lt $Deadline) {
        try {
            $last = Get-FabricLiftObservation $Endpoint $OnlyApplicationName $ExpectedManifestSha256 `
                -Deadline $Deadline -WorkRoot $WorkRoot -OwnedDeployments $OwnedDeployments `
                -ClusterOnly:$ClusterOnly -Generation $Generation
            $ready = Test-FabricLiftObservationReady $last
            if ($RequireApplication) {
                $ready = $ready -and @($last.applications).Count -eq 1 -and $last.applications[0].ready
            }
            if ($ready) {
                $readyCount++
                if ($readyCount -ge $ConsecutiveReady) { return $last }
            } else {
                $readyCount = 0
            }
        } catch {
            $last = $null
            $readyCount = 0
        }
        $remaining = [Math]::Min(5000, ($Deadline - [DateTime]::UtcNow).TotalMilliseconds)
        if ($remaining -gt 0) { Start-Sleep -Milliseconds ([int] $remaining) }
    }
    if (-not $RequireApplication) {
        throw (New-FabricLiftSafeException 'Readiness did not converge before the bounded timeout.')
    }
    return $last
}

function Get-FabricLiftApplicationManifestIdentity {
    param([Parameter(Mandatory = $true)] [string] $PackagePath)
    $manifestPath = Join-Path $PackagePath 'ApplicationManifest.xml'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw (New-FabricLiftSafeException 'Application package is missing ApplicationManifest.xml.')
    }
    $manifest = Read-FabricLiftXmlFile $manifestPath
    $typeName = [string] $manifest.ApplicationManifest.ApplicationTypeName
    $version = [string] $manifest.ApplicationManifest.ApplicationTypeVersion
    if ([string]::IsNullOrWhiteSpace($typeName) -or [string]::IsNullOrWhiteSpace($version)) {
        throw (New-FabricLiftSafeException 'Application manifest identity is invalid.')
    }
    [pscustomobject]@{ TypeName = $typeName; TypeVersion = $version; Defaults = (Get-FabricLiftManifestDefaults $manifest) }
}

function Get-FabricLiftManifestDefaults {
    param([xml] $Manifest)
    $defaults = @{}
    foreach ($parameter in $manifest.DocumentElement.SelectNodes('*[local-name()="Parameters"]/*[local-name()="Parameter"]')) {
        $defaults[$parameter.GetAttribute('Name')] = $parameter.GetAttribute('DefaultValue')
    }
    return $defaults
}

function Get-FabricLiftPackageItems {
    param([string] $Path)
    Assert-FabricLiftNoReparsePath $Path 'packagePath'
    foreach ($item in Get-ChildItem -LiteralPath $Path -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw (New-FabricLiftSafeException 'Application package contains a reparse point.')
        }
        $item
        if ($item.PSIsContainer) { Get-FabricLiftPackageItems $item.FullName }
    }
}

function Get-FabricLiftDirectoryHash {
    param(
        [Parameter(Mandatory = $true)] [string] $Path,
        [string] $LegacySourcePinHash
    )
    Assert-FabricLiftNoReparsePath $Path 'packagePath'
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $root = $Path.TrimEnd('\') + '\'
        $files = @(
            Get-FabricLiftPackageItems $Path | Where-Object { -not $_.PSIsContainer }
            if ($LegacySourcePinHash) {
                # Historical receipts hashed this generated file in normal path order.
                $pinPath = Join-Path $Path 'FabricLiftSourcePin.json'
                if (Test-Path -LiteralPath $pinPath) {
                    throw (New-FabricLiftSafeException 'Application archive occupies the historical extraction pin path.')
                }
                [IO.FileInfo]::new($pinPath)
            }
        )
        foreach ($file in ($files | Sort-Object FullName)) {
            $relative = $file.FullName.Substring($root.Length).Replace('\', '/')
            $fileHash = if ($LegacySourcePinHash -and $file.FullName -ceq $pinPath) {
                $LegacySourcePinHash
            } else {
                Assert-FabricLiftNoReparsePath $file.FullName 'packagePath'
                Get-FabricLiftHash $file.FullName
            }
            $relativeBytes = [Text.Encoding]::UTF8.GetBytes("$($relative.Length):$relative$fileHash")
            $sha.TransformBlock($relativeBytes, 0, $relativeBytes.Length, $null, 0) > $null
        }
        $sha.TransformFinalBlock([byte[]]@(), 0, 0)
        return [BitConverter]::ToString($sha.Hash).Replace('-', '')
    } finally {
        $sha.Dispose()
    }
}

function Copy-FabricLiftPackageFile {
    param([string] $Source, [string] $Destination)
    Assert-FabricLiftNoReparsePath $Source 'packagePath'
    $inputFile = [IO.File]::OpenRead($Source)
    try {
        $output = [IO.File]::Open($Destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $inputFile.CopyTo($output) } finally { $output.Dispose() }
    } finally {
        $inputFile.Dispose()
    }
}

function Copy-FabricLiftPackageSnapshot {
    param($PackagePath, [string] $SnapshotRoot)
    $source = Resolve-FabricLiftLocalPath $PackagePath 'packagePath' -MustExist
    $directory = Test-Path -LiteralPath $source -PathType Container
    if ($directory -and (Test-FabricLiftPathContains $source $SnapshotRoot)) {
        throw (New-FabricLiftSafeException 'Private staging cannot be inside the source package.')
    }
    if (-not $directory -and [IO.Path]::GetExtension($source) -cne '.sfpkg') {
        throw (New-FabricLiftSafeException 'packagePath must be a directory or an .sfpkg file.')
    }
    Assert-FabricLiftNoReparsePath $SnapshotRoot 'private staging path'
    [void](New-Item -ItemType Directory -Path $SnapshotRoot)
    if ($directory) {
        $target = Join-Path $SnapshotRoot 'package'
        $before = Get-FabricLiftDirectoryHash $source
        [void][IO.Directory]::CreateDirectory($target)
        foreach ($item in Get-FabricLiftPackageItems $source) {
            $destination = Join-Path $target $item.FullName.Substring($source.Length + 1)
            if ($item.PSIsContainer) {
                [void][IO.Directory]::CreateDirectory($destination)
            } else {
                Copy-FabricLiftPackageFile $item.FullName $destination
            }
        }
        $copied = Get-FabricLiftDirectoryHash $target
        $after = Get-FabricLiftDirectoryHash $source
    } else {
        $target = Join-Path $SnapshotRoot 'package.sfpkg'
        $before = Get-FabricLiftHash $source
        Copy-FabricLiftPackageFile $source $target
        $copied = Get-FabricLiftHash $target
        Assert-FabricLiftNoReparsePath $source 'packagePath'
        $after = Get-FabricLiftHash $source
    }
    if ($copied -cne $before -or $after -cne $before) {
        throw (New-FabricLiftSafeException 'Application package changed during snapshot copy.')
    }
    [pscustomobject]@{ Path = $target; Hash = $copied }
}

function ConvertTo-FabricLiftSourcePinJson {
    param([string] $ArchiveHash, [string] $ExtractedHash)
    return ConvertTo-FabricLiftJson ([pscustomobject][ordered]@{
        archiveSha256 = $ArchiveHash
        extractedSha256 = $ExtractedHash
    })
}

function Expand-FabricLiftApplicationPackage {
    param([string] $PackagePath, [string] $WorkRoot)
    $path = Resolve-FabricLiftLocalPath $PackagePath 'packagePath' -MustExist
    if (Test-Path -LiteralPath $path -PathType Container) {
        $hash = Get-FabricLiftDirectoryHash $path
        return [pscustomobject]@{ Path = $path; Hash = $hash; TreeHash = $hash; ArchivePath = $null }
    }
    if ([IO.Path]::GetExtension($path) -cne '.sfpkg') {
        throw (New-FabricLiftSafeException 'packagePath must be a directory or an .sfpkg file.')
    }
    $hash = Get-FabricLiftHash $path
    $destination = Join-Path $WorkRoot "FabricLiftPackages\$hash"
    $sourcePinPath = "$destination.json"
    Assert-FabricLiftNoReparsePath $sourcePinPath 'application extraction path'
    if (Test-Path -LiteralPath $destination) {
        if (-not (Test-Path -LiteralPath $destination -PathType Container)) {
            throw (New-FabricLiftSafeException 'Application extraction destination is not a directory.')
        }
        $sourcePin = Read-FabricLiftJsonObject $sourcePinPath 'Application extraction pin'
        $actualExtractedHash = Get-FabricLiftDirectoryHash $destination
        if ($null -eq $sourcePin -or [string] $sourcePin.archiveSha256 -cne $hash -or
            [string] $sourcePin.extractedSha256 -cne $actualExtractedHash) {
            throw (New-FabricLiftSafeException 'Existing application extraction differs from its source pin.')
        }
        return [pscustomobject]@{ Path = $destination; Hash = $hash; TreeHash = $actualExtractedHash; ArchivePath = $path }
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [void](New-Item -ItemType Directory -Path $destination -Force)
    $archive = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $total = 0L
        $count = 0
        foreach ($entry in $archive.Entries) {
            $count++
            $total += $entry.Length
            if ($count -gt 10000 -or $total -gt 1073741824L) {
                throw (New-FabricLiftSafeException 'Application archive exceeds supported limits.')
            }
            $entryName = $entry.FullName.Replace('/', '\')
            if ($entryName.StartsWith('\') -or $entryName -match '(^|\\)\.\.(\\|$)' -or $entryName.Contains(':')) {
                throw (New-FabricLiftSafeException 'Application archive contains an unsafe entry.')
            }
            $target = [IO.Path]::GetFullPath((Join-Path $destination $entryName))
            if (-not (Test-FabricLiftPathContains $destination $target) -and $target -cne $destination) {
                throw (New-FabricLiftSafeException 'Application archive entry escapes its destination.')
            }
            Assert-FabricLiftNoReparsePath $target 'application archive entry'
            if ([string]::IsNullOrEmpty($entry.Name)) {
                [void](New-Item -ItemType Directory -Path $target -Force)
                continue
            }
            $parent = Split-Path -Parent $target
            if (-not (Test-Path -LiteralPath $parent)) {
                [void](New-Item -ItemType Directory -Path $parent -Force)
            }
            if (Test-Path -LiteralPath $target) {
                throw (New-FabricLiftSafeException 'Application archive overlaps an existing extraction.')
            }
            $input = $entry.Open()
            try {
                $output = [IO.File]::Open($target, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
                try { $input.CopyTo($output) } finally { $output.Dispose() }
            } finally {
                $input.Dispose()
            }
        }
    } finally {
        $archive.Dispose()
    }
    $extractedHash = Get-FabricLiftDirectoryHash $destination
    Write-FabricLiftUtf8File $sourcePinPath (ConvertTo-FabricLiftSourcePinJson $hash $extractedHash) -CreateNew
    return [pscustomobject]@{ Path = $destination; Hash = $hash; TreeHash = $extractedHash; ArchivePath = $path }
}

function Assert-FabricLiftPackageUnchanged {
    param($Expanded)
    if ((Get-FabricLiftDirectoryHash $Expanded.Path) -cne $Expanded.TreeHash) {
        throw (New-FabricLiftSafeException 'Expanded package changed during native validation.')
    }
    if ($Expanded.ArchivePath) {
        Assert-FabricLiftNoReparsePath $Expanded.ArchivePath 'application archive'
        if ((Get-FabricLiftHash $Expanded.ArchivePath) -cne $Expanded.Hash) {
            throw (New-FabricLiftSafeException 'Application archive changed during native validation.')
        }
    }
}
