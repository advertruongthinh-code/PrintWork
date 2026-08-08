[CmdletBinding()]
param(
    [Parameter(Mandatory, Position = 0)]
    [ValidateSet('query','path','explain')]
    [string]$Command,
    [Parameter(Position = 1, ValueFromRemainingArguments = $true)]
    [string[]]$Arguments
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Tooling.Common.psm1') -Force
$root = Get-PrintWorkRoot
$tools = Get-ProjectToolPaths
$gate = Join-Path $PSScriptRoot 'test-graphify-freshness.ps1'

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
& $tools.Graphify $Command @Arguments
exit $LASTEXITCODE
