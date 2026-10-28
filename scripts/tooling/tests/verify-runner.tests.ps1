Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..\..\..")).Path
$verify = Get-Content -LiteralPath (Join-Path $root "scripts\tooling\verify.ps1") -Raw

if ($verify -notmatch '\$testSucceeded\s*=\s*\$\?') {
  throw "Verify runner must use PowerShell success status for child test scripts."
}
if ($verify -notmatch '\$doctorSucceeded\s*=\s*\$\?' -or $verify -notmatch '\) -Mcp') {
  throw "Verify runner must use PowerShell success status for doctor."
}

Write-Output "PASS verify runner"
