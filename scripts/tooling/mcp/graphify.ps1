Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
$mcp = Join-Path $root '.tooling\venvs\graphify\Scripts\graphify-mcp.exe'
if (-not (Test-Path -LiteralPath $mcp)) { throw 'Graphify is not installed. Run scripts/tooling/bootstrap.ps1.' }
$gate = Join-Path $root 'scripts\tooling\test-graphify-freshness.ps1'
$previousPreference = $ErrorActionPreference
try {
    $ErrorActionPreference = 'Continue'
    $freshness = & $gate -Repair 2>&1
    $freshnessExit = $LASTEXITCODE
} finally {
    $ErrorActionPreference = $previousPreference
}
if ($freshnessExit -ne 0) {
    [Console]::Error.WriteLine(($freshness | Out-String).Trim())
    exit $freshnessExit
}
Set-Location $root
& $mcp $root
exit $LASTEXITCODE
