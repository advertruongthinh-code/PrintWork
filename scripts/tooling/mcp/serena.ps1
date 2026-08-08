Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
$serena = Join-Path $root '.tooling\venvs\serena\Scripts\serena.exe'
$nodeDir = Join-Path $root '.tooling\runtime\node'
$uvDir = Join-Path $root '.tooling\runtime\uv'
$pwshDir = Join-Path $root '.tooling\runtime\powershell'
$env:Path = "$nodeDir;$uvDir;$pwshDir;$env:Path"
$env:SERENA_HOME = Join-Path $root '.tooling\state\serena-home'
if (-not (Test-Path -LiteralPath $serena)) { throw 'Serena is not installed. Run scripts/tooling/bootstrap.ps1.' }
Set-Location $root
& $serena start-mcp-server --project-from-cwd --context=codex --open-web-dashboard false
exit $LASTEXITCODE
