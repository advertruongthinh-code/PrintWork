param(
  [ValidateSet("install", "status", "uninstall")]
  [string]$Action = "status"
)

. (Join-Path $PSScriptRoot "common.ps1")
$root = Get-ProjectRoot
Set-GitSafeDirectory -Root $root

Push-Location -LiteralPath $root
try {
  & (Get-GraphifyExe) hook $Action
  if ($LASTEXITCODE -ne 0) {
    throw "Graphify hook $Action failed with exit code $LASTEXITCODE."
  }
} finally {
  Pop-Location
}
