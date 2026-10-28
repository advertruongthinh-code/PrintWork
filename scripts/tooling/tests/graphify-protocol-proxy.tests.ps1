Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..\..\..")).Path
$proxy = Join-Path $root "scripts\tooling\graphify_protocol_proxy.py"
$source = Get-Content -LiteralPath $proxy -Raw

if (-not $source.Contains('PROTOCOL_VERSION = "2025-06-18"')) {
  throw "proxy must pin the 2025-06-18 handshake"
}
if (-not $source.Contains('server/discover')) {
  throw "proxy must reject the modern server/discover probe so DSH falls back"
}
if (-not $source.Contains('"tools/call"')) {
  throw "proxy must relay tools/call"
}

Write-Output "PASS graphify protocol proxy"
