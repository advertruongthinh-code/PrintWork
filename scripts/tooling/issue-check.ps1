# Ticks (or unticks with -Undo) exactly one checklist item of a GitHub issue so the owner can follow progress.
[CmdletBinding()]
param(
  [Parameter(Mandatory)][int]$Issue,
  [Parameter(Mandatory)][string]$Item,
  [switch]$Undo
)
$ErrorActionPreference = 'Stop'
# gh speaks UTF-8; the default console code page would garble the body and write it back damaged.
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

$view = gh issue view $Issue --json body,updatedAt | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { throw "Cannot read issue #$Issue" }
$body = $view.body
$from, $to = if ($Undo) { '\[[xX]\]', '[ ]' } else { '\[ \]', '[x]' }
$lines = $body -split "`n"
$hits = @(0..($lines.Count - 1) | Where-Object { $lines[$_] -match "^\s*- $from " -and $lines[$_].Contains($Item) })
if ($hits.Count -ne 1) { throw "Expected one matching checklist item in #$Issue, found $($hits.Count)" }
$lines[$hits[0]] = ([regex]$from).Replace($lines[$hits[0]], $to, 1)

$temp = New-TemporaryFile
try {
  [IO.File]::WriteAllText($temp.FullName, ($lines -join "`n"), [Text.UTF8Encoding]::new($false))
  $now = gh issue view $Issue --json updatedAt | ConvertFrom-Json
  if ($now.updatedAt -ne $view.updatedAt) { throw "Issue #$Issue changed while ticking; run again" }
  gh issue edit $Issue --body-file $temp.FullName | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "Cannot update issue #$Issue" }
} finally {
  Remove-Item -LiteralPath $temp.FullName -Force
}
Write-Output "#$Issue $($lines[$hits[0]].Trim())"
