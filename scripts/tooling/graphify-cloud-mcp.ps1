param(
  [string]$Log = "E:\PrintWork\.tooling\logs\graphify-cloud-mcp.log"
)

$ErrorActionPreference = "Stop"
$node = "C:\Program Files\nodejs\node.exe"
if (-not (Test-Path -LiteralPath $node -PathType Leaf)) {
  throw "Node.js is missing: $node"
}

$env:PATH = "C:\Program Files\nodejs;$env:PATH"
if (-not $env:USERPROFILE) { $env:USERPROFILE = "C:\Users\halal" }
if (-not $env:APPDATA) { $env:APPDATA = Join-Path $env:USERPROFILE "AppData\Roaming" }
if (-not $env:LOCALAPPDATA) { $env:LOCALAPPDATA = Join-Path $env:USERPROFILE "AppData\Local" }

$cacheRoot = Join-Path $env:LOCALAPPDATA "npm-cache\_npx"
$proxy = Get-ChildItem -LiteralPath $cacheRoot -Recurse -File -Filter proxy.js -ErrorAction SilentlyContinue |
  Where-Object { $_.FullName -match '\\mcp-remote\\dist\\proxy\.js$' } |
  Select-Object -First 1 -ExpandProperty FullName

New-Item -ItemType Directory -Path (Split-Path -Parent $Log) -Force | Out-Null
"[$(Get-Date -Format o)] start node=$node proxy=$proxy" | Add-Content -LiteralPath $Log -Encoding utf8

if ($proxy) {
  & $node $proxy https://api.graphify.com/mcp 2>> $Log
} else {
  $npx = "C:\Program Files\nodejs\node_modules\npm\bin\npx-cli.js"
  "[$(Get-Date -Format o)] proxy missing, fallback npx" | Add-Content -LiteralPath $Log -Encoding utf8
  & $node $npx -y mcp-remote@0.15.2 https://api.graphify.com/mcp 2>> $Log
}
$code = $LASTEXITCODE
"[$(Get-Date -Format o)] exit=$code" | Add-Content -LiteralPath $Log -Encoding utf8
exit $code
