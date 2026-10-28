[CmdletBinding()]
param(
  [switch]$Quick,
  [switch]$Mcp
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "common.ps1")
. (Join-Path $PSScriptRoot "graphify-freshness.ps1")

$script:failures = 0
function Add-DoctorCheck {
  param(
    [Parameter(Mandatory)][string]$Name,
    [Parameter(Mandatory)][bool]$Passed,
    [Parameter(Mandatory)][string]$Detail
  )

  $prefix = if ($Passed) { "PASS" } else { "FAIL" }
  Write-Output "[$prefix] $Name - $Detail"
  if (-not $Passed) {
    $script:failures++
  }
}

$root = Get-ProjectRoot
Initialize-ToolingState
Add-DoctorCheck "global Python" (Test-Path -LiteralPath (Get-GlobalPython)) (Get-GlobalPython)
Add-DoctorCheck "global Serena" (Test-Path -LiteralPath (Get-SerenaExe)) (Get-SerenaExe)
Add-DoctorCheck "global Graphify" (Test-Path -LiteralPath (Get-GraphifyExe)) (Get-GraphifyExe)
try {
  $uvRoot = Get-GlobalUvRoot
  Add-DoctorCheck "global uv runtime" $true $uvRoot
  Use-GlobalToolPath
} catch {
  Add-DoctorCheck "global uv runtime" $false $_.Exception.Message
}

$configPath = Join-Path $root ".codex\config.toml"
$config = Get-Content -LiteralPath $configPath -Raw
Add-DoctorCheck "project Codex inheritance" ($config -notmatch '(?m)^\[mcp_servers\.') "no project-local MCP server"
Add-DoctorCheck "Codex lifecycle hooks" (-not (Test-Path -LiteralPath (Join-Path $root ".codex\hooks.json"))) "hooks.json is absent"
Add-DoctorCheck "project-local skills" (-not (Test-Path -LiteralPath (Join-Path $root ".agents"))) ".agents is absent"
Add-DoctorCheck "legacy Node tooling" (
  -not (Test-Path -LiteralPath (Join-Path $root "package.json")) -and
  -not (Test-Path -LiteralPath (Join-Path $root "pnpm-lock.yaml"))
) "Playwright/Wrangler tooling is not retained"

$versionsPath = Join-Path $root "tooling-versions.json"
try {
  $versions = Get-Content -LiteralPath $versionsPath -Raw | ConvertFrom-Json
  Add-DoctorCheck "portable version manifest" ($versions.scope.global.Count -gt 0) $versions.policy
} catch {
  Add-DoctorCheck "portable version manifest" $false $_.Exception.Message
}

$syncScript = Join-Path $PSScriptRoot "sync-serena-languages.ps1"
try {
  $syncOutput = & $syncScript -Check 2>&1 | Out-String
  $syncExit = $LASTEXITCODE
  Add-DoctorCheck "Serena language policy" ($syncExit -eq 0) $syncOutput.Trim()
} catch {
  Add-DoctorCheck "Serena language policy" $false $_.Exception.Message
}

if (-not $Quick) {
  $semantic = Get-GraphifySemanticStatus
  if ($semantic.available) {
    Write-Output "[INFO] Graphify semantic pending files: $($semantic.pending_count)"
  } else {
    Write-Output "[INFO] Graphify semantic status: $($semantic.error)"
  }
}

if ($Mcp) {
  $globalMcp = Join-Path (Get-GlobalToolingRoot) "bin\mcp.ps1"
  try {
    $mcpText = Get-Content -LiteralPath $globalMcp -Raw
    Add-DoctorCheck "global Serena MCP context" (
      $mcpText -match '--context \$Context' -and
      $mcpText -match '\[string\]\$Context = "codex"' -and
      $mcpText -match "--project-from-cwd"
    ) "codex context default and project-from-cwd are configured"
    Add-DoctorCheck "global Serena MCP runtime path" (
      $mcpText -match 'runtimes' -and
      $mcpText -match '\$uvRuntimeRoot' -and
      $mcpText -match 'uv-\*' -and
      $mcpText -match '--version'
    ) "global Node and uv paths are configured before Serena MCP starts"
    $smoke = Join-Path $PSScriptRoot "serena_mcp_smoke.py"
    $smokeOutput = & (Get-GlobalPython) $smoke --launcher $globalMcp 2>&1 | Out-String
    $smokeExit = $LASTEXITCODE
    Add-DoctorCheck "global Serena MCP handshake" ($smokeExit -eq 0) $smokeOutput.Trim()
  } catch {
    Add-DoctorCheck "global Serena MCP context" $false $_.Exception.Message
    Add-DoctorCheck "global Serena MCP runtime path" $false $_.Exception.Message
    Add-DoctorCheck "global Serena MCP handshake" $false $_.Exception.Message
  }

  try {
    $graphifySmoke = Join-Path $PSScriptRoot "graphify_mcp_smoke.py"
    $graphifySmokeOutput = & (Get-GlobalPython) $graphifySmoke --launcher $globalMcp 2>&1 | Out-String
    $graphifySmokeExit = $LASTEXITCODE
    Add-DoctorCheck "global Graphify MCP handshake" ($graphifySmokeExit -eq 0) $graphifySmokeOutput.Trim()
  } catch {
    Add-DoctorCheck "global Graphify MCP handshake" $false $_.Exception.Message
  }

  Set-GitSafeDirectory -Root $root
  Push-Location -LiteralPath $root
  try {
    $hookOutput = & (Get-GraphifyExe) hook status 2>&1 | Out-String
    $hookExit = $LASTEXITCODE
  } finally {
    Pop-Location
  }
  $hookNames = @("post-commit", "post-checkout", "post-merge", "post-rewrite")
  $hooksOk = $hookExit -eq 0 -and $hookOutput -notmatch "out of date"
  foreach ($name in $hookNames) {
    if ($hookOutput -notmatch "$($name): installed") {
      $hooksOk = $false
    }
  }
  Add-DoctorCheck "Graphify Git hooks" $hooksOk $hookOutput.Trim()
}

if ($script:failures -gt 0) {
  exit 1
}
