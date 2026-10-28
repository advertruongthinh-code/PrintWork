[CmdletBinding()]
param([switch]$SkipMcp)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$tests = @(
  "project-layout.tests.ps1",
  "graphify-policy.tests.ps1",
  "serena-lifecycle.tests.ps1",
  "graphify-protocol-proxy.tests.ps1",
  "verify-runner.tests.ps1"
)

foreach ($test in $tests) {
  $path = Join-Path $PSScriptRoot "tests\$test"
  Write-Output "Running $test"
  & $path
  $testSucceeded = $?
  if (-not $testSucceeded) {
    throw "$test failed."
  }
}

if ($SkipMcp) {
  & (Join-Path $PSScriptRoot "doctor.ps1")
} else {
  & (Join-Path $PSScriptRoot "doctor.ps1") -Mcp
}
$doctorSucceeded = $?
if (-not $doctorSucceeded) {
  exit 1
}
exit 0
