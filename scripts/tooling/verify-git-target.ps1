[CmdletBinding()]
param(
  [Parameter(Mandatory)][ValidateSet('Commit', 'Push')][string]$Mode,
  [string]$Root = (Join-Path $PSScriptRoot '../..')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$treePattern = '^(?:[a-f0-9]{40}|[a-f0-9]{64})$'
$trees = @()
if ($Mode -eq 'Commit') {
  $trees = @(& git -C $Root write-tree)
  if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve the staged Git tree.' }
} else {
  foreach ($update in ([Console]::In.ReadToEnd() -split '\r?\n')) {
    if (-not $update.Trim()) { continue }
    $fields = $update.Trim() -split '\s+'
    if ($fields.Count -ne 4 -or $fields[1] -notmatch $treePattern) { throw 'Invalid pre-push ref update.' }
    $localObject = $fields[1]
    if ($localObject -match '^0+$') { continue }
    $trees += @(& git -C $Root rev-parse --verify "$localObject^{tree}")
    if ($LASTEXITCODE -ne 0) { throw "Cannot resolve the tree being pushed for $($fields[0])." }
  }
  if ($trees.Count -eq 0) { exit 0 }
}

$stampPath = Join-Path $Root '.dev/runs/latest/verify-stamp.json'
$stamp = if (Test-Path -LiteralPath $stampPath -PathType Leaf) {
  Get-Content -LiteralPath $stampPath -Raw | ConvertFrom-Json -AsHashtable
}
if ($null -eq $stamp -or $stamp.status -ne 'PASS' -or $stamp.gitTree -notmatch $treePattern -or
    @($trees | Where-Object { $_ -cne $stamp.gitTree }).Count -gt 0) {
  throw "Git $Mode target does not match the verified tree. Stage the intended files and run verify.ps1 on the exact candidate checkout."
}

$scopes = @($stamp.scopes)
$scopeOk = $scopes -contains 'All' -or (
  $scopes -contains 'Repo' -and
  (-not (Test-Path -LiteralPath (Join-Path $Root 'Cargo.toml')) -or $scopes -contains 'Server') -and
  (-not (Test-Path -LiteralPath (Join-Path $Root 'client/PrintWork.sln')) -or $scopes -contains 'Client')
)
$localWindows = $env:OS -eq 'Windows_NT' -and $env:GITHUB_ACTIONS -ne 'true'
if (-not $scopeOk -or ($localWindows -and $stamp.skipUiSmoke -ne $false)) {
  throw 'Git target requires full verification and a local Windows UI smoke pass.'
}
