[CmdletBinding()]
param(
  [switch]$SkipGitHooks,
  [switch]$SkipSerenaSync
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "common.ps1")

Initialize-ToolingState
Get-GlobalPython | Out-Null
Get-SerenaExe | Out-Null
Get-GraphifyExe | Out-Null

if (-not $SkipGitHooks) {
  & (Join-Path $PSScriptRoot "graphify-git-hooks.ps1") -Action install
  if ($LASTEXITCODE -ne 0) {
    throw "Graphify Git hook installation failed."
  }
}

if (-not $SkipSerenaSync) {
  & (Join-Path $PSScriptRoot "sync-serena-languages.ps1") -Apply
  if ($LASTEXITCODE -ne 0) {
    throw "Serena language synchronization failed."
  }
}

& (Join-Path $PSScriptRoot "doctor.ps1") -Mcp
exit $LASTEXITCODE
