Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..\..\..")).Path
$map = Get-Content -LiteralPath (Join-Path $root "scripts\tooling\serena-language-map.json") -Raw | ConvertFrom-Json
$project = Get-Content -LiteralPath (Join-Path $root ".serena\project.yml") -Raw
$sync = Get-Content -LiteralPath (Join-Path $root "scripts\tooling\sync-serena-languages.ps1") -Raw
$doctor = Get-Content -LiteralPath (Join-Path $root "scripts\tooling\doctor.ps1") -Raw

if (
  $map.extensions.".rs" -ne "rust" -or
  $map.extensions.".cpp" -ne "cpp" -or
  $map.extensions.".h" -ne "cpp" -or
  $map.extensions.".ps1" -ne "powershell" -or
  $map.extensions.".md" -ne "markdown"
) {
  throw "Serena language map lacks required application or documentation languages."
}
if ($project -notmatch "(?m)^(languages|language_servers):") {
  throw "Serena project configuration has no synchronized language field."
}
if ($project -notmatch "(?m)^- rust$" -or $project -notmatch "(?m)^- cpp$") {
  throw "Serena project configuration is missing Rust or C++."
}
if ($map.priority -notcontains "rust" -or $map.priority -notcontains "cpp") {
  throw "Serena language priority is missing Rust or C++."
}
if ($sync -notmatch "serena_sync.py") {
  throw "Serena lifecycle wrapper is missing."
}

$globalMcp = Join-Path $env:USERPROFILE ".codex\tooling\bin\mcp.ps1"
$mcp = Get-Content -LiteralPath $globalMcp -Raw
if ($mcp -notmatch '--context \$Context' -or $mcp -notmatch '\[string\]\$Context = "codex"' -or $mcp -notmatch "--project-from-cwd") {
  throw "Global Serena MCP must default to the codex context and pass project-from-cwd."
}
if ($mcp -notmatch 'runtimes' -or $mcp -notmatch '\$uvRuntimeRoot' -or $mcp -notmatch 'uv-\*' -or $mcp -notmatch '--version') {
  throw "Global Serena MCP must prepare global runtime paths and run a version health check."
}
if ($mcp -notmatch 'PYTHONUTF8' -or $mcp -notmatch 'PYTHONIOENCODING') {
  throw "Global Serena MCP must force UTF-8 for Windows stdio."
}
if ($mcp -notmatch 'if \(\$env:ProgramFiles\)' -or $mcp -match '\(Join-Path \$env:ProgramFiles "nodejs"\)') {
  throw "Global MCP launcher must tolerate a minimal environment without ProgramFiles."
}
if ($doctor -notmatch 'serena_mcp_smoke.py' -or $doctor -notmatch 'global Serena MCP handshake') {
  throw "Doctor must execute a real Serena MCP handshake."
}

Write-Output "PASS Serena lifecycle"
