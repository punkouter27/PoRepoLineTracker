#!/usr/bin/env pwsh
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Set-Location (Split-Path $PSScriptRoot -Parent)

function Invoke-Check([string]$Name, [scriptblock]$Command) {
    Write-Host "==> $Name"
    & $Command
    $code = $LASTEXITCODE
    if ($code -ne 0) { throw "$Name failed (exit $code)." }
}

if (-not (az bicep version 2>$null)) {
    Invoke-Check 'Install Bicep CLI' { az bicep install }
}
foreach ($file in Get-ChildItem -LiteralPath infra -Filter '*.bicep' -File -Recurse) {
    Invoke-Check "Compile Bicep: $($file.Name)" {
        az bicep build --file $file.FullName --stdout > $null
    }
}
foreach ($file in Get-ChildItem -LiteralPath infra -Filter '*.bicepparam' -File -Recurse) {
    Invoke-Check "Compile Bicep params: $($file.Name)" {
        az bicep build-params --file $file.FullName --stdout > $null
    }
}
Write-Host 'ci-checks: all passed.'
