Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..\..\..")).Path
$invoke = Get-Content -LiteralPath (Join-Path $root "scripts\tooling\invoke-graphify.ps1") -Raw
$freshness = Get-Content -LiteralPath (Join-Path $root "scripts\tooling\graphify-freshness.ps1") -Raw
$hooks = Get-Content -LiteralPath (Join-Path $root "scripts\tooling\graphify-git-hooks.ps1") -Raw
$watcher = Get-Content -LiteralPath (Join-Path $root "scripts\tooling\watch-graphify.ps1") -Raw

if ($invoke -notmatch "Invoke-GraphifyStructuralUpdate") {
  throw "Graphify wrapper does not enforce structural freshness."
}
if ($freshness -notmatch 'Get-GraphifyExe\) update') {
  throw "Graphify wrapper does not use the official structural update command."
}
if ($freshness -match 'graphify\.exe.*extract') {
  throw "Graphify wrapper may run semantic extraction."
}
if ($hooks -notmatch 'hook \$Action') {
  throw "Graphify Git hook wrapper is not using the official command."
}
if ($watcher -notmatch 'watch \$root') {
  throw "Graphify watcher is not using the official command."
}
if (Test-Path -LiteralPath (Join-Path $root ".codex\hooks.json")) {
  throw "Codex lifecycle hooks must remain absent."
}

Write-Output "PASS Graphify policy"
