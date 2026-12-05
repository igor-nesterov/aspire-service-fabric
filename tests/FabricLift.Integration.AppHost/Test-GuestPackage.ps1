#requires -Version 5.1
param([Parameter(Mandatory = $true)] [string] $PackagePath)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$WarningPreference = 'SilentlyContinue'
try {
    Import-Module (Join-Path $env:ProgramFiles 'Microsoft Service Fabric/bin/Fabric/Fabric.Code/ServiceFabric.psd1')
    $valid = Test-ServiceFabricApplicationPackage -ApplicationPackagePath (Convert-Path -LiteralPath $PackagePath) `
        -ApplicationParameter @{ GuestPlacement = 'NodeTypeName == StatelessApi' }
    if ($valid -ne $true) { exit 1 }
} catch {
    Write-Error 'Native SDK rejected staged package or could not validate it.' -ErrorAction Continue
    exit 1
}
exit 0
