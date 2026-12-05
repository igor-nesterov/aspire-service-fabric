#requires -Version 5.1
param()

$ErrorActionPreference = 'Stop'
$WarningPreference = 'SilentlyContinue'
$InformationPreference = 'SilentlyContinue'
$ProgressPreference = 'SilentlyContinue'
$VerbosePreference = 'SilentlyContinue'
Set-StrictMode -Version 2.0

try {
    if ($args.Count -ne 0) {
        throw (New-Object InvalidOperationException('FabricLift takes JSON only from standard input.'))
    }
    . (Join-Path $PSScriptRoot 'FabricLift.Common.ps1')
    . (Join-Path $PSScriptRoot 'FabricLift.Bundle.ps1')
    . (Join-Path $PSScriptRoot 'FabricLift.Operations.ps1')
    [Console]::InputEncoding = New-Object Text.UTF8Encoding($false, $true)
    $request = Read-FabricLiftRequest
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
    [Console]::Error.WriteLine('FabricLift failed closed. No request values were written to diagnostics.')
    exit 1
}
