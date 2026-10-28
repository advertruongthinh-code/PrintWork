Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..\..\..")).Path
$required = @(
  "AGENTS.md",
  ".codex\config.toml",
  ".serena\project.yml",
  ".graphifyignore",
  "tooling-versions.json",
  ".vscode\tasks.json",
  "scripts\tooling\bootstrap.ps1",
  "scripts\tooling\doctor.ps1",
  "scripts\tooling\verify.ps1",
  "scripts\tooling\graphify_mcp_smoke.py",
  "scripts\tooling\graphify-cloud-mcp.ps1",
  "scripts\tooling\graphify_protocol_proxy.py"
)

foreach ($relative in $required) {
  if (-not (Test-Path -LiteralPath (Join-Path $root $relative))) {
    throw "Required portable file is missing: $relative"
  }
}

$forbidden = @(
  ".agents",
  ".codex\hooks.json",
  ".codex\agents",
  "package.json",
  "pnpm-lock.yaml",
  "pnpm-workspace.yaml",
  "tooling.lock.json",
  "scripts\tooling\mcp",
  "scripts\tooling\requirements",
  ".tooling\runtime",
  ".tooling\runtimes",
  ".tooling\venv",
  ".tooling\node_modules",
  ".tooling\mcp"
)

foreach ($relative in $forbidden) {
  if (Test-Path -LiteralPath (Join-Path $root $relative)) {
    throw "Retired local stack path remains: $relative"
  }
}

$config = Get-Content -LiteralPath (Join-Path $root ".codex\config.toml") -Raw
if ($config -match '(?m)^\[mcp_servers\.') {
  throw "Project-local MCP configuration remains in .codex/config.toml."
}

$reportsRoot = Join-Path $root "docs\reports"
$nestedReportDirectories = @(Get-ChildItem -LiteralPath $reportsRoot -Directory -Recurse)
if ($nestedReportDirectories.Count -gt 0) {
  $relativeDirectories = $nestedReportDirectories | ForEach-Object {
    [System.IO.Path]::GetRelativePath($root, $_.FullName)
  }
  throw "Reports must be direct children of docs/reports: $($relativeDirectories -join ', ')"
}

Write-Output "PASS project layout"
