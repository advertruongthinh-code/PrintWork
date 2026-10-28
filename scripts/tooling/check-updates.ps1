[CmdletBinding()]
param([switch]$Online)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "common.ps1")

$root = Get-ProjectRoot
Initialize-ToolingState
$versions = Get-Content -LiteralPath (Join-Path $root "tooling-versions.json") -Raw | ConvertFrom-Json
$result = [ordered]@{
  checked_at = (Get-Date).ToUniversalTime().ToString("o")
  policy = "notify-only"
  global = $versions.scope.global
  repositories = @()
}

if ($Online) {
  foreach ($property in $versions.repository_urls.PSObject.Properties) {
    $head = & git ls-remote $property.Value HEAD 2>$null
    $result.repositories += [ordered]@{
      repository = $property.Name
      url = $property.Value
      head = $head
    }
  }
}

$statePath = Join-Path $root ".tooling\state\update-check.json"
$result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $statePath -Encoding utf8
$result | ConvertTo-Json -Depth 8
