Set-StrictMode -Version 2.0

function New-FabricLiftConfigObject {
    param(
        [Parameter(Mandatory = $true)] $Install,
        [Parameter(Mandatory = $true)] $NodeTypes,
        [Parameter(Mandatory = $true)] [string] $DataRoot,
        [Parameter(Mandatory = $true)] [string] $LogRoot,
        [switch] $Dedicated
    )
    # Pinned standalone ValidateModel caps FabricDataRoot at 80. Use the
    # same budget for both physical roots in the dedicated layout.
    if ($Dedicated -and ($DataRoot.Length -gt 80 -or $LogRoot.Length -gt 80)) {
        throw (New-FabricLiftSafeException 'Dedicated physical data and log roots must be at most 80 characters (47-character bases).')
    }
    $config = Read-FabricLiftJsonObject $Install.TemplatePath 'SDK template'
    $baseNodeType = $config.properties.nodeTypes[0] | ConvertTo-Json -Depth 30 | ConvertFrom-Json
    $baseNode = $config.nodes[0] | ConvertTo-Json -Depth 30 | ConvertFrom-Json
    $manifestTypes = New-Object Collections.ArrayList
    $nodes = New-Object Collections.ArrayList
    $topology = New-FabricLiftExpectedTopology $NodeTypes

    for ($typeIndex = 0; $typeIndex -lt $topology.Types.Count; $typeIndex++) {
        $requested = $topology.Types[$typeIndex]
        $type = $baseNodeType | ConvertTo-Json -Depth 30 | ConvertFrom-Json
        $type.name = $requested.name
        $type.clientConnectionEndpointPort = [string] $requested.client
        $type.clusterConnectionEndpointPort = [string] $requested.cluster
        $type.leaseDriverEndpointPort = [string] $requested.lease
        $type.httpGatewayEndpointPort = [string] $requested.gateway
        $type.applicationPorts.startPort = [string] $requested.appStart
        $type.applicationPorts.endPort = [string] $requested.appEnd
        $type.isPrimary = ($typeIndex -lt 3)
        $type.PSObject.Properties.Remove('serviceConnectionEndpointPort') > $null
        $type.PSObject.Properties.Remove('reverseProxyEndpointPort') > $null
        [void] $manifestTypes.Add($type)
    }
    foreach ($assignment in $topology.Nodes) {
        $node = $baseNode | ConvertTo-Json -Depth 30 | ConvertFrom-Json
        $node.nodeName = $assignment.name
        $node.iPAddress = $assignment.ip
        $node.nodeTypeRef = $assignment.type
        $node.faultDomain = $assignment.faultDomain
        $node.upgradeDomain = $assignment.upgradeDomain
        [void] $nodes.Add($node)
    }

    $config.name = 'FabricLift'
    $config.nodes = @($nodes)
    $config.properties.nodeTypes = @($manifestTypes)
    $config.properties.diagnosticsStore.connectionstring = Join-Path $LogRoot 'DiagnosticsStore'

    $setupSection = @($config.properties.fabricSettings | Where-Object name -ceq 'Setup')[0]
    @($setupSection.parameters | Where-Object name -ceq 'FabricDataRoot')[0].value = $DataRoot
    @($setupSection.parameters | Where-Object name -ceq 'FabricLogRoot')[0].value = $LogRoot
    @($setupSection.parameters | Where-Object name -ceq 'SkipFirewallConfiguration')[0].value = 'true'
    $diagnosticsSection = @($config.properties.fabricSettings |
        Where-Object name -ceq 'Diagnostics')[0]
    @($diagnosticsSection.parameters | Where-Object name -ceq 'ProducerInstances')[0].value =
        'WinFabEtlFile,WinFabCrashDump,WinFabPerfCtrFolder'
    @($config.properties.fabricSettings |
        Where-Object name -ceq 'ServiceFabricEtlFile')[0].name = 'WinFabEtlFile'
    @($config.properties.fabricSettings |
        Where-Object name -ceq 'ServiceFabricPerfCtrFolder')[0].name = 'WinFabPerfCtrFolder'
    $config.properties.fabricSettings += [pscustomobject]@{
        name = 'WinFabCrashDump'
        parameters = @(
            [pscustomobject]@{ name = 'DataDeletionAgeInDays'; value = '3' },
            [pscustomobject]@{ name = 'IsEnabled'; value = 'true' },
            [pscustomobject]@{ name = 'ProducerType'; value = 'FolderProducer' },
            [pscustomobject]@{ name = 'FolderType'; value = 'WindowsFabricCrashDumps' }
        )
    }
    $management = @($config.properties.fabricSettings | Where-Object name -ceq 'Management')[0].parameters
    @($management | Where-Object name -ceq 'ImageStoreConnectionString')[0].value =
        "file:$(Join-Path $DataRoot 'ImageStoreShare')"
    $config.properties.fabricSettings = @($config.properties.fabricSettings | Where-Object {
        $_.name -notin @('HttpGateway', 'HttpApplicationGateway', 'ApplicationGateway/Http')
    })
    $config.properties.fabricSettings += [pscustomobject]@{
        name = 'HttpGateway'
        parameters = @([pscustomobject]@{ name = 'IsEnabled'; value = 'false' })
    }
    $config.properties.fabricSettings += [pscustomobject]@{
        name = 'ApplicationGateway/Http'
        parameters = @([pscustomobject]@{ name = 'IsEnabled'; value = 'false' })
    }
    return $config
}

function New-FabricLiftExpectedTopology {
    param([Parameter(Mandatory = $true)] $NodeTypes)
    $types = New-Object Collections.ArrayList
    $nodes = New-Object Collections.ArrayList
    $nodeIndex = 0
    for ($typeIndex = 0; $typeIndex -lt $NodeTypes.Count; $typeIndex++) {
        $requested = $NodeTypes[$typeIndex]
        $portBase = 19000 + ($typeIndex * 100)
        [void] $types.Add([pscustomobject]@{
            name = $requested.name
            client = $portBase
            lease = $portBase + 1
            cluster = $portBase + 2
            gateway = $portBase + 80
            appStart = 30001 + ($typeIndex * 1000)
            appEnd = 31000 + ($typeIndex * 1000)
            count = $requested.count
        })
        for ($memberIndex = 0; $memberIndex -lt $requested.count; $memberIndex++) {
            [void] $nodes.Add([pscustomobject]@{
                name = "_Node_$nodeIndex"
                ip = "127.0.0.$($nodeIndex + 1)"
                type = $requested.name
                faultDomain = "fd:/$nodeIndex"
                upgradeDomain = [string] $nodeIndex
            })
            $nodeIndex++
        }
    }
    [pscustomobject]@{ Types = @($types); Nodes = @($nodes) }
}

function Test-FabricLiftNativeManifest {
    param(
        [Parameter(Mandatory = $true)] [string] $ManifestPath,
        [Parameter(Mandatory = $true)] $NodeTypes,
        [Parameter(Mandatory = $true)] [string] $DataRoot,
        [Parameter(Mandatory = $true)] [string] $LogRoot,
        [string] $ExpectedManifestSha256,
        [switch] $SkipSdkValidation
    )
    $manifest = Read-FabricLiftXmlFile $ManifestPath $ExpectedManifestSha256
    $expected = New-FabricLiftExpectedTopology $NodeTypes
    $actualTypes = @($manifest.ClusterManifest.NodeTypes.NodeType)
    $actualNodes = @($manifest.ClusterManifest.Infrastructure.WindowsServer.NodeList.Node)
    if ($actualTypes.Count -ne $expected.Types.Count -or $actualNodes.Count -ne $expected.Nodes.Count) {
        throw (New-FabricLiftSafeException 'Native manifest topology count mismatch.')
    }
    if ($manifest.ClusterManifest.Infrastructure.WindowsServer.IsScaleMin -ne 'true') {
        throw (New-FabricLiftSafeException 'Native manifest is not in single-machine mode.')
    }

    for ($index = 0; $index -lt $expected.Types.Count; $index++) {
        $want = $expected.Types[$index]
        $have = @($actualTypes | Where-Object Name -ceq $want.name)
        if ($have.Count -ne 1) { throw (New-FabricLiftSafeException 'Native node type is missing or duplicated.') }
        $endpoint = $have[0].Endpoints
        if ([int] $endpoint.ClientConnectionEndpoint.Port -ne $want.client -or
            [int] $endpoint.LeaseDriverEndpoint.Port -ne $want.lease -or
            [int] $endpoint.ClusterConnectionEndpoint.Port -ne $want.cluster -or
            [int] $endpoint.HttpGatewayEndpoint.Port -ne $want.gateway -or
            [int] $endpoint.ApplicationEndpoints.StartPort -ne $want.appStart -or
            [int] $endpoint.ApplicationEndpoints.EndPort -ne $want.appEnd) {
            throw (New-FabricLiftSafeException 'Native node type endpoint block mismatch.')
        }
        if ($endpoint.SelectSingleNode('*[local-name()="ServiceConnectionEndpoint"]') -or
            $endpoint.SelectSingleNode('*[local-name()="HttpApplicationGatewayEndpoint"]')) {
            throw (New-FabricLiftSafeException 'IPC or HTTP reverse-proxy endpoint is present.')
        }
    }

    for ($index = 0; $index -lt $expected.Nodes.Count; $index++) {
        $want = $expected.Nodes[$index]
        $have = @($actualNodes | Where-Object NodeName -ceq $want.name)
        if ($have.Count -ne 1 -or
            [string] $have[0].IPAddressOrFQDN -cne $want.ip -or
            [string] $have[0].NodeTypeRef -cne $want.type -or
            [string] $have[0].FaultDomain -cne $want.faultDomain -or
            [string] $have[0].UpgradeDomain -cne $want.upgradeDomain) {
            throw (New-FabricLiftSafeException 'Native node assignment mismatch.')
        }
    }

    foreach ($sectionName in @('HttpGateway', 'ApplicationGateway/Http')) {
        $section = @($manifest.ClusterManifest.FabricSettings.Section | Where-Object Name -ceq $sectionName)
        $value = if ($section.Count -eq 1) {
            @($section[0].Parameter | Where-Object Name -ceq 'IsEnabled')[0].Value
        } else {
            $null
        }
        if ([string] $value -cne 'false') {
            throw (New-FabricLiftSafeException 'An HTTP gateway section is not disabled.')
        }
    }

    $setup = @($manifest.ClusterManifest.FabricSettings.Section | Where-Object Name -ceq 'Setup')[0]
    $activeData = @($setup.Parameter | Where-Object Name -ceq 'FabricDataRoot')[0].Value
    $activeLog = @($setup.Parameter | Where-Object Name -ceq 'FabricLogRoot')[0].Value
    if ([string] $activeData -cne $DataRoot -or [string] $activeLog -cne $LogRoot) {
        throw (New-FabricLiftSafeException 'Native manifest root assignments mismatch.')
    }
    if ($SkipSdkValidation) { return $manifest }
    # The pinned validator opens deployer traces even for validation-only calls. Keep its
    # environment AND the Setup roots in the validation copy off registered/live paths.
    $sandbox = Join-Path ([IO.Path]::GetTempPath()) ("FabricLift-validate-$([guid]::NewGuid().ToString('N'))")
    Assert-FabricLiftNoReparsePath $sandbox 'manifest validation workspace'
    [void](New-Item -ItemType Directory -Path $sandbox)
    $oldData = $env:FabricDataRoot
    $oldLog = $env:FabricLogRoot
    try {
        $env:FabricDataRoot = Join-Path $sandbox 'Data'
        $env:FabricLogRoot = Join-Path $sandbox 'Log'
        [xml] $validation = $manifest.Clone()
        $validationSetup = @($validation.ClusterManifest.FabricSettings.Section | Where-Object Name -ceq 'Setup')[0]
        @($validationSetup.Parameter | Where-Object Name -ceq 'FabricDataRoot')[0].Value = $env:FabricDataRoot
        @($validationSetup.Parameter | Where-Object Name -ceq 'FabricLogRoot')[0].Value = $env:FabricLogRoot
        $validationPath = Join-Path $sandbox 'ClusterManifest.xml'
        $validation.Save($validationPath)
        Import-FabricLiftServiceFabricModule
        if ((Test-ServiceFabricClusterManifest -ClusterManifestPath $validationPath) -ne $true) {
            throw (New-FabricLiftSafeException 'Native Service Fabric manifest validation failed.')
        }
    } finally {
        $env:FabricDataRoot = $oldData
        $env:FabricLogRoot = $oldLog
        Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue
    }
    return $manifest
}

function Get-FabricLiftBundlePath {
    param($NodeTypes, [string] $WorkRoot, [string] $DataRoot, [string] $LogRoot)
    $topologyHash = Get-FabricLiftTopologyHash $NodeTypes $DataRoot $LogRoot
    return Join-Path $WorkRoot "FabricLiftBundles\$topologyHash"
}

function Get-FabricLiftGenerationPath {
    param([string] $WorkRoot, [string] $Generation)
    if ($Generation -cnotmatch '^[a-f0-9]{32}$') {
        throw (New-FabricLiftSafeException 'Dedicated generation ID is invalid.')
    }
    return Join-Path $WorkRoot "FabricLiftGenerations\$Generation"
}

function New-FabricLiftBundle {
    param(
        [Parameter(Mandatory = $true)] $Request,
        [Parameter(Mandatory = $true)] $NodeTypes,
        [Parameter(Mandatory = $true)] [string] $WorkRoot,
        [Parameter(Mandatory = $true)] [string] $DataRoot,
        [Parameter(Mandatory = $true)] [string] $LogRoot,
        [switch] $ExistingOnly,
        [string] $Generation,
        [string] $ConfigJson
    )
    $install = Resolve-FabricLiftSdkInstall
    Assert-FabricLiftWorkOutsideActiveRoots $WorkRoot $install.Runtime
    $topologyHash = Get-FabricLiftTopologyHash $NodeTypes $DataRoot $LogRoot
    $bundlePath = Get-FabricLiftBundlePath $NodeTypes $WorkRoot $DataRoot $LogRoot
    if ($Generation) {
        $generationPath = Get-FabricLiftGenerationPath $WorkRoot $Generation
        Assert-FabricLiftNoReparsePath $generationPath 'generation path'
        if (Test-Path -LiteralPath $generationPath) {
            throw (New-FabricLiftSafeException 'Dedicated bundle generation already exists.')
        }
        $bundlePath = Join-Path $generationPath 'Bundle'
    }
    Assert-FabricLiftNoReparsePath $bundlePath 'bundle path'
    $pinPath = Join-Path $bundlePath 'OperatorPin.json'
    $manifestPath = Join-Path $bundlePath 'ClusterManifest.xml'

    $pin = Read-FabricLiftJsonObject $pinPath 'Operator pin'
    if ($null -ne $pin) {
        $configPath = Join-Path $bundlePath 'ClusterConfig.json'
        $metadataPath = Join-Path $bundlePath 'ClusterConfigMetadata.json'
        foreach ($file in @($pinPath, $manifestPath, $configPath, $metadataPath)) {
            Assert-FabricLiftNoReparsePath $file 'bundle artifact'
        }
        if ($pin.schemaVersion -ne 1 -or $pin.runtimeVersion -cne '11.3.365.1' -or
            $pin.sdkVersion -cne '8.3.365.1' -or [string] $pin.topologySha256 -cne $topologyHash -or
            -not (Test-Path -LiteralPath $manifestPath -PathType Leaf) -or
            -not (Test-Path -LiteralPath $configPath -PathType Leaf) -or
            -not (Test-Path -LiteralPath $metadataPath -PathType Leaf) -or
            [string] $pin.manifestSha256 -cne (Get-FabricLiftHash $manifestPath) -or
            [string] $pin.configSha256 -cne (Get-FabricLiftHash $configPath) -or
            [string] $pin.metadataSha256 -cne (Get-FabricLiftHash $metadataPath) -or
            [string] $pin.endpoint -cne '127.0.0.1:19000' -or
            [string] $pin.dataRoot -cne $DataRoot -or [string] $pin.logRoot -cne $LogRoot) {
            throw (New-FabricLiftSafeException 'Existing bundle pin is incomplete or mismatched.')
        }
        [void](Test-FabricLiftNativeManifest $manifestPath $NodeTypes $DataRoot $LogRoot $pin.manifestSha256 `
            -SkipSdkValidation:$ExistingOnly)
        return [pscustomobject]@{ BundlePath = $bundlePath; Pin = $pin }
    }
    if ($ExistingOnly -or (Test-Path -LiteralPath $bundlePath)) {
        throw (New-FabricLiftSafeException 'Bundle destination exists without a complete pin.')
    }
    $utility = Get-FabricLiftPrivateStandaloneUtility $install
    Assert-FabricLiftNoReparsePath ([IO.Path]::GetTempPath()) 'native manifest generation workspace'
    if ($Generation) {
        $null = @(New-FabricLiftDedicatedDirectory $generationPath)
        $null = @(New-FabricLiftDedicatedDirectory $bundlePath)
    } else {
        [void](New-Item -ItemType Directory -Path $bundlePath -Force)
    }

    $configPath = Join-Path $bundlePath 'ClusterConfig.json'
    $configMetadataPath = Join-Path $bundlePath 'ClusterConfigMetadata.json'
    if (-not $ConfigJson) {
        $ConfigJson = ConvertTo-FabricLiftJson (New-FabricLiftConfigObject $install $NodeTypes $DataRoot $LogRoot)
    }
    Write-FabricLiftUtf8File $configPath $ConfigJson -CreateNew
    $clusterIdHex = (Get-FabricLiftTextHash $topologyHash).Substring(0, 32).ToLowerInvariant()
    if ($Generation) { $clusterIdHex = $Generation }
    $clusterId = [guid]($clusterIdHex.Substring(0, 8) + '-' +
        $clusterIdHex.Substring(8, 4) + '-' + $clusterIdHex.Substring(12, 4) + '-' +
        $clusterIdHex.Substring(16, 4) + '-' + $clusterIdHex.Substring(20, 12))
    $resource = $utility.GetResource.Invoke(
        $null,
        [string[]]@([string] $configPath, [string] $clusterId.ToString()))
    $nativeManifest = $resource.Current.ExternalState.ClusterManifest
    $nativeManifest.Infrastructure.Item.IsScaleMin = $true
    foreach ($nativeType in @($nativeManifest.NodeTypes)) {
        $nativeType.Endpoints.ServiceConnectionEndpoint = $null
        $nativeType.Endpoints.HttpApplicationGatewayEndpoint = $null
    }

    $generated = $utility.ToFile.Invoke(
        $null,
        [object[]]@($nativeManifest, [string] "FabricLift-$clusterId", [string] '1'))
    try {
        [IO.File]::Copy($generated.FullName, $manifestPath)
    } finally {
        if (Test-Path -LiteralPath $generated.FullName) { Remove-Item -LiteralPath $generated.FullName }
    }
    $serializerSettings = $utility.SerializerSettings.Invoke($null, @())
    $metadata = [Newtonsoft.Json.JsonConvert]::SerializeObject($resource, $serializerSettings)
    Write-FabricLiftUtf8File $configMetadataPath $metadata
    [void](Test-FabricLiftNativeManifest $manifestPath $NodeTypes $DataRoot $LogRoot)

    $manifestSha256 = Get-FabricLiftHash $manifestPath
    $pin = [pscustomobject][ordered]@{
        schemaVersion = 1
        runtimeVersion = '11.3.365.1'
        sdkVersion = '8.3.365.1'
        privateApis = @(
            'StandaloneUtility.GetClusterResource(string,string)',
            'StandaloneUtility.ClusterManifestToFile(ClusterManifestType,string,string)',
            'StandaloneUtility.GetStandAloneClusterSerializerSettings()'
        )
        topologySha256 = $topologyHash
        configSha256 = Get-FabricLiftHash $configPath
        metadataSha256 = Get-FabricLiftHash $configMetadataPath
        manifestSha256 = $manifestSha256
        endpoint = '127.0.0.1:19000'
        dataRoot = $DataRoot
        logRoot = $LogRoot
        nodeTypes = @($NodeTypes | ForEach-Object {
            [pscustomobject][ordered]@{ name = $_.name; count = $_.count }
        })
    }
    Write-FabricLiftUtf8File $pinPath (ConvertTo-FabricLiftJson $pin)
    return [pscustomobject]@{ BundlePath = $bundlePath; Pin = $pin }
}

function Assert-FabricLiftActiveManifest {
    param(
        [Parameter(Mandatory = $true)] [string] $Endpoint,
        [Parameter(Mandatory = $true)] [string] $ExpectedManifestSha256,
        [Parameter(Mandatory = $true)] $NodeTypes,
        [string] $DataRoot,
        [string] $LogRoot,
        [switch] $SkipConnect,
        [switch] $SkipSdkValidation,
        [switch] $AllowMissingBootstrap,
        [string] $WorkRoot,
        [DateTime] $Deadline = [DateTime]::MaxValue,
        [scriptblock] $ImageStoreAction
    )
    $runtime = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Service Fabric'
    $runtimeData = Resolve-FabricLiftLocalPath (Get-FabricLiftProperty $runtime 'FabricDataRoot') 'active FabricDataRoot' -MustExist
    $runtimeLog = Resolve-FabricLiftLocalPath (Get-FabricLiftProperty $runtime 'FabricLogRoot') 'active FabricLogRoot' -MustExist
    if (-not $DataRoot -and -not $LogRoot) {
        $DataRoot = $runtimeData
        $LogRoot = $runtimeLog
    }
    Assert-FabricLiftDistinctRoots $WorkRoot $DataRoot $LogRoot
    if ($runtimeData -cne $DataRoot -or $runtimeLog -cne $LogRoot) {
        throw (New-FabricLiftSafeException 'Active Service Fabric roots do not match the operator roots.')
    }
    $manifestPath = Join-Path $runtimeData 'clusterManifest.xml'
    $configPath = Join-Path $runtimeData 'ClusterConfig.json'
    $metadataPath = Join-Path $runtimeData 'ClusterConfigMetadata.json'
    $bootstrapMissing = -not (Test-Path -LiteralPath $configPath -PathType Leaf) -or
        -not (Test-Path -LiteralPath $metadataPath -PathType Leaf)
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf) -or
        ($bootstrapMissing -and -not $AllowMissingBootstrap)) {
        throw (New-FabricLiftSafeException 'Active cluster bootstrap artifacts are missing.')
    }
    $native = Test-FabricLiftNativeManifest $manifestPath $NodeTypes $DataRoot $LogRoot $ExpectedManifestSha256 `
        -SkipSdkValidation:$SkipSdkValidation
    if (-not $bootstrapMissing) {
        $config = Read-FabricLiftJsonObject $configPath 'Active config'
        $metadata = Read-FabricLiftJsonObject $metadataPath 'Active config metadata'
        if ($null -eq $config -or $null -eq $metadata) {
            throw (New-FabricLiftSafeException 'Active cluster bootstrap JSON is invalid.')
        }
        if (@($config.nodes).Count -ne (New-FabricLiftExpectedTopology $NodeTypes).Nodes.Count) {
            throw (New-FabricLiftSafeException 'Active original config topology mismatch.')
        }
    }
    if (-not $SkipConnect) {
        . Connect-FabricLiftCluster $Endpoint -Deadline $Deadline
        Assert-FabricLiftEndpointManifest $native $Deadline
    }
    if ($ImageStoreAction) {
        if ($SkipConnect) { throw (New-FabricLiftSafeException 'Image store access requires a pinned live connection.') }
        & $ImageStoreAction (Get-FabricLiftPinnedImageStore $native $runtimeData)
    }
    return $manifestPath
}

function Get-FabricLiftPinnedImageStore {
    param([xml] $Manifest, [string] $RuntimeData)
    $storeRoot = Join-Path $RuntimeData 'ImageStoreShare'
    $imageStore = $Manifest.DocumentElement.SelectSingleNode(
        '*[local-name()="FabricSettings"]/*[local-name()="Section" and @Name="Management"]/*[local-name()="Parameter" and @Name="ImageStoreConnectionString"]')
    Assert-FabricLiftNoReparsePath $storeRoot 'image store path'
    if ($null -eq $imageStore -or $imageStore.GetAttribute('Value') -cne "file:$storeRoot" -or
        -not (Test-Path -LiteralPath $storeRoot -PathType Container)) {
        throw (New-FabricLiftSafeException 'The pinned endpoint does not use the expected local image store.')
    }
    return $storeRoot
}

function Assert-FabricLiftWorkOutsideActiveRoots {
    param([string] $WorkRoot, $Runtime)
    foreach ($name in @('FabricDataRoot', 'FabricLogRoot')) {
        $active = Get-FabricLiftProperty $Runtime $name
        if ($active -and ((Test-FabricLiftPathContains $active $WorkRoot) -or
            (Test-FabricLiftPathContains $WorkRoot $active))) {
            throw (New-FabricLiftSafeException 'Work root overlaps a registered Service Fabric root.')
        }
    }
}
