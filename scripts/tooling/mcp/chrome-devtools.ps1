Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
$node = Join-Path $root '.tooling\runtime\node\node.exe'
$cli = Join-Path $root 'node_modules\chrome-devtools-mcp\build\src\bin.js'
$profile = Join-Path $root '.tooling\state\chrome-devtools-profile'
if (-not (Test-Path -LiteralPath $node) -or -not (Test-Path -LiteralPath $cli)) { throw 'Chrome DevTools MCP is not installed. Run scripts/tooling/bootstrap.ps1.' }
New-Item -ItemType Directory -Force -Path $profile | Out-Null
Set-Location $root
& $node $cli --user-data-dir=$profile --no-usage-statistics --isolated=true
exit $LASTEXITCODE
