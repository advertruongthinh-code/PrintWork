# Runs the project Graphify CLI on the graph of the main checkout, e.g. graphify.ps1 callers build_router
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'compute-fingerprints.ps1')
Set-Location -LiteralPath (Get-PrintWorkSharedRoot (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path)
# shortcut: callers cross-checks with the rg that Antigravity ships and skips that check without it, pin ripgrep in the toolchain if Antigravity goes away.
$env:PATH += ";$env:LOCALAPPDATA\Programs\Antigravity IDE\resources\app\node_modules\@vscode\ripgrep\bin"
$env:PYTHONUTF8 = '1'
& '.dev\codex-toolchain\python\Scripts\graphify.exe' @args
exit $LASTEXITCODE
