. (Join-Path $PSScriptRoot "common.ps1")
$root = Get-ProjectRoot
Set-GitSafeDirectory -Root $root

Write-Output "Watching $root with Graphify structural updates only. Press Ctrl+C to stop."
& (Get-GraphifyExe) watch $root
if ($LASTEXITCODE -ne 0) {
  throw "Graphify watcher failed with exit code $LASTEXITCODE."
}
