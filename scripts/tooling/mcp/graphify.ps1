Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
$mcp = Join-Path $root '.tooling\venvs\graphify\Scripts\graphify-mcp.exe'
if (-not (Test-Path -LiteralPath $mcp)) { throw 'Graphify is not installed. Run scripts/tooling/bootstrap.ps1.' }
Set-Location $root
& $mcp $root
exit $LASTEXITCODE
