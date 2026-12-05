#requires -Version 5.1
[CmdletBinding()]
param(
    [string] $ArtifactRoot
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

function Invoke-FabricLiftJson {
    param(
        [Parameter(Mandatory = $true)] $Request,
        [Parameter(Mandatory = $true)] [string] $ScriptPath
    )
    $process = New-Object Diagnostics.Process
    try {
        $process.StartInfo.FileName =
            Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $process.StartInfo.Arguments =
            '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $ScriptPath + '"'
        $process.StartInfo.UseShellExecute = $false
        $process.StartInfo.RedirectStandardInput = $true
        $process.StartInfo.RedirectStandardOutput = $true
        $process.StartInfo.RedirectStandardError = $true
        $process.StartInfo.StandardOutputEncoding = New-Object Text.UTF8Encoding($false)
        $process.StartInfo.StandardErrorEncoding = New-Object Text.UTF8Encoding($false)
        if (-not $process.Start()) { throw 'Failed to start the pinned Windows PowerShell host.' }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $bytes = [Text.Encoding]::UTF8.GetBytes(($Request | ConvertTo-Json -Depth 100 -Compress))
        $stdin = $process.StandardInput.BaseStream
        $input = $stdin.WriteAsync($bytes, 0, $bytes.Length)
        if (-not $input.Wait(15000)) {
            $process.Kill()
            throw 'FabricLift child did not accept the offline request within 15 seconds.'
        }
        $stdin.Close()
        if (-not $process.WaitForExit(240000)) {
            $process.Kill()
            throw 'FabricLift child process exceeded the offline validation bound.'
        }
        if (-not [Threading.Tasks.Task]::WaitAll(@($stdout, $stderr), 5000)) {
            throw 'FabricLift child output did not close within the offline validation bound.'
        }
        [pscustomobject]@{
            ExitCode = $process.ExitCode
            Stdout = $stdout.Result
            Stderr = $stderr.Result
        }
    } finally {
        $process.Dispose()
    }
}

function Test-FabricLiftSuccess {
    param(
        [Parameter(Mandatory = $true)] $NodeTypes,
        [Parameter(Mandatory = $true)] [string] $CaseRoot,
        [Parameter(Mandatory = $true)] [string] $ScriptPath
    )
    $workRoot = Join-Path $CaseRoot 'work'
    $dataRoot = Join-Path $CaseRoot 'cluster-data'
    $logRoot = Join-Path $CaseRoot 'cluster-log'
    $request = [pscustomobject][ordered]@{
        operation = 'bundle'
        endpoint = '127.0.0.1:19000'
        nodeTypes = $NodeTypes
        workRoot = $workRoot
        dataRoot = $dataRoot
        logRoot = $logRoot
        manifestSha256 = ''
        packagePath = ''
        applicationName = 'fabric:/Name'
        parameters = [pscustomobject]@{}
    }
    $run = Invoke-FabricLiftJson $request $ScriptPath
    if ($run.ExitCode -ne 0 -or $run.Stderr.Length -ne 0) {
        throw 'Offline bundle child process failed.'
    }
    try {
        $result = $run.Stdout | ConvertFrom-Json
    } catch {
        throw 'Offline bundle stdout was not one JSON object.'
    }
    if (-not $result -or $run.Stdout.Trim() -cne $run.Stdout) {
        throw 'Offline bundle stdout contained extra text or whitespace.'
    }
    if ([string] $result.manifestSha256 -notmatch '^[A-F0-9]{64}$') {
        throw 'Offline bundle pin is not a SHA-256 value.'
    }
    $bundlePath = [string] $result.bundlePath
    foreach ($file in @(
        'ClusterConfig.json',
        'ClusterManifest.xml',
        'ClusterConfigMetadata.json',
        'OperatorPin.json')) {
        if (-not (Test-Path -LiteralPath (Join-Path $bundlePath $file) -PathType Leaf)) {
            throw "Offline bundle is missing $file."
        }
    }
    $pin = Get-Content -LiteralPath (Join-Path $bundlePath 'OperatorPin.json') -Encoding UTF8 -Raw |
        ConvertFrom-Json
    if ([string] $pin.manifestSha256 -cne [string] $result.manifestSha256 -or
        [string] $pin.runtimeVersion -cne '11.3.365.1' -or
        [string] $pin.sdkVersion -cne '8.3.365.1') {
        throw 'Offline operator pin does not match the child result.'
    }

    $second = Invoke-FabricLiftJson $request $ScriptPath
    if ($second.ExitCode -ne 0 -or $second.Stderr.Length -ne 0) {
        throw 'Offline idempotent rerun failed.'
    }
    $secondResult = $second.Stdout | ConvertFrom-Json
    if ([string] $secondResult.manifestSha256 -cne [string] $result.manifestSha256 -or
        [string] $secondResult.bundlePath -cne [string] $result.bundlePath) {
        throw 'Offline idempotent rerun changed the pin or bundle.'
    }
    return $result
}

$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$scriptPath = Join-Path $PSScriptRoot 'FabricLift.ps1'
if ([string]::IsNullOrWhiteSpace($ArtifactRoot)) {
    $ArtifactRoot = Join-Path $repositoryRoot ('artifacts\fabriclift-offline-' + [guid]::NewGuid().ToString('N'))
} else {
    $ArtifactRoot = [IO.Path]::GetFullPath($ArtifactRoot)
}
[void](New-Item -ItemType Directory -Path $ArtifactRoot -Force)

$oneTwoOne = @(
    [pscustomobject]@{ name = 'Stateful'; count = 1 },
    [pscustomobject]@{ name = 'StatelessApi'; count = 2 },
    [pscustomobject]@{ name = 'StatelessWorker'; count = 1 }
)
$maximum = @(1..8 | ForEach-Object {
    [pscustomobject]@{ name = "Type$_"; count = 3 }
})
$oneTwoOneResult = Test-FabricLiftSuccess $oneTwoOne (Join-Path $ArtifactRoot "one-two-one-$([char] 0xE9)") $scriptPath
$maximumResult = Test-FabricLiftSuccess $maximum (Join-Path $ArtifactRoot 'maximum') $scriptPath

$invalid = [pscustomobject][ordered]@{
    operation = 'bundle'
    endpoint = '127.0.0.1:19000'
    nodeTypes = @(0..8 | ForEach-Object {
        [pscustomobject]@{ name = "Type$_"; count = 1 }
    })
    workRoot = Join-Path $ArtifactRoot 'invalid\work'
    dataRoot = Join-Path $ArtifactRoot 'invalid\cluster-data'
    logRoot = Join-Path $ArtifactRoot 'invalid\cluster-log'
    manifestSha256 = ''
    packagePath = ''
    applicationName = 'fabric:/Name'
    parameters = [pscustomobject]@{}
}
$invalidRun = Invoke-FabricLiftJson $invalid $scriptPath
if ($invalidRun.ExitCode -eq 0 -or $invalidRun.Stdout.Length -ne 0) {
    throw 'Node type upper-bound input did not fail closed.'
}

[pscustomobject][ordered]@{
    outcome = 'passed'
    oneTwoOneManifestSha256 = $oneTwoOneResult.manifestSha256
    maximumManifestSha256 = $maximumResult.manifestSha256
    artifactRoot = $ArtifactRoot
} | ConvertTo-Json -Compress
