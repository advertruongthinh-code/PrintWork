[CmdletBinding()]
param([switch]$Repair)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$update = Join-Path $PSScriptRoot 'update-graphify.ps1'
$result = & $update -CheckOnly 2>&1
$code = $LASTEXITCODE
if ($code -eq 0) { $result; exit 0 }
if ($Repair) {
    & $update
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    $result = & $update -CheckOnly 2>&1
    if ($LASTEXITCODE -eq 0) { $result; exit 0 }
}
$result | Write-Error
exit 2
