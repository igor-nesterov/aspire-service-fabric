#requires -Version 5.1
param()

$ErrorActionPreference = 'Stop'
$WarningPreference = 'SilentlyContinue'
$InformationPreference = 'SilentlyContinue'
$ProgressPreference = 'SilentlyContinue'
$VerbosePreference = 'SilentlyContinue'
Set-StrictMode -Version 2.0
$script:FabricLiftFreshStage = ''
$isFresh = $false

try {
    if ($args.Count -ne 0) {
        throw (New-Object InvalidOperationException('FabricLift takes JSON only from standard input.'))
    }
    . (Join-Path $PSScriptRoot 'FabricLift.Common.ps1')
    . (Join-Path $PSScriptRoot 'FabricLift.Bundle.ps1')
    . (Join-Path $PSScriptRoot 'FabricLift.Operations.ps1')
    [Console]::InputEncoding = New-Object Text.UTF8Encoding($false, $true)
    $request = Read-FabricLiftRequest
    $isFresh = (Get-FabricLiftProperty $request 'operation') -ceq 'fresh'
    $stdout = [Console]::Out
    [Console]::SetOut([IO.TextWriter]::Null)
    try {
        $result = Invoke-FabricLiftRequest $request
        if ($result -isnot [pscustomobject]) {
            throw (New-FabricLiftSafeException 'Expected exactly one response object.')
        }
    } finally {
        [Console]::SetOut($stdout)
    }
    $encoding = New-Object Text.UTF8Encoding($false)
    [Console]::OutputEncoding = $encoding
    [Console]::Out.Write((ConvertTo-FabricLiftJson $result))
    exit 0
} catch {
    switch ($_.Exception.Data['FabricLiftRefusal']) {
        'Unowned' { exit 20 }
        'ConfigurationMismatch' { exit 21 }
    }
    if ($isFresh) {
        $stage = $script:FabricLiftFreshStage
        if ($stage -cnotin @('preflight', 'bundle', 'retiring-proof', 'retiring-stop', 'retiring-ports', 'retiring-seal',
                'retiring-remove', 'retiring-verify', 'provisioning-preflight', 'provisioning-native',
                'provisioning-readiness', 'provisioning-proof')) { $stage = 'preflight' }
        $category = Get-FabricLiftFreshFailureCategory $_.Exception
        $location = 'FabricLift.ps1:0'
        foreach ($file in @('FabricLift.ps1', 'FabricLift.Common.ps1', 'FabricLift.Bundle.ps1',
                'FabricLift.Dedicated.ps1', 'FabricLift.Operations.ps1', 'FabricLift.NativeFileSystem.ps1')) {
            if ($null -ne $_.InvocationInfo -and $_.InvocationInfo.ScriptName -ieq (Join-Path $PSScriptRoot $file) -and
                $_.InvocationInfo.ScriptLineNumber -ge 1 -and $_.InvocationInfo.ScriptLineNumber -le 999999) {
                $location = "${file}:$($_.InvocationInfo.ScriptLineNumber)"
                break
            }
        }
        [Console]::Error.WriteLine("FABRICLIFT-FRESH $stage $category $location")
    }
    [Console]::Error.WriteLine('FabricLift failed closed. No request values were written to diagnostics.')
    exit 1
}
