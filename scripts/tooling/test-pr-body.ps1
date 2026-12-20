# PR description rules, checked by CI on pull requests (ci.yml "PR body gate") before pr-auto-merge.yml can merge:
# no closing keyword (Closes, Fixes, Resolves) in the title, the description or a branch commit (CI writes the title as
# the first line of -PrBodyFile); a PR above the light tier names its
# card (`Card: #<n>`, an open issue of this repository) and at least one `Done:` line; each Done line matches exactly one
# checklist item of that card, so card-merge.ps1 can tick it after the merge.
param(
  [string]$Root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path,
  [Parameter(Mandatory)][string]$BaseRef,
  [Parameter(Mandatory)][string]$PrBodyFile,
  # Tests pass the card as a file instead of reading it with gh: open|closed on the first line, the body after it.
  [string]$CardFile = ''
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
. (Join-Path $PSScriptRoot 'card-rules.ps1')

function Invoke-Git([string[]]$GitArgs) {
  $out = & git -C $Root -c core.quotePath=false @GitArgs
  if ($LASTEXITCODE -ne 0) { throw "git $($GitArgs -join ' ') failed" }
  return @($out | ForEach-Object { [string]$_ })
}

$body = [IO.File]::ReadAllText($PrBodyFile).Normalize([Text.NormalizationForm]::FormC)
$mergeBase = @(Invoke-Git @('merge-base', $BaseRef, 'HEAD'))[0]
$commits = (Invoke-Git @('log', '--format=%B', "$mergeBase..HEAD")) -join "`n"
$errors = New-Object System.Collections.Generic.List[string]

if ((Test-ClosingKeyword $body) -or (Test-ClosingKeyword $commits)) {
  $errors.Add('closing keyword: the PR title, description or a commit uses Closes, Fixes or Resolves with an issue; write Refs #<card> (card-merge.ps1 closes the card after the merge)')
}

$card = Get-CardNumber $body
$done = @(Get-DoneItems $body)
$changed = @(Invoke-Git @('diff', '--name-only', '--no-renames', $mergeBase, 'HEAD') | Where-Object { $_ })
# compute-fingerprints.ps1 turns on strict mode: load it in a child scope so it stays there.
$fingerprints = Join-Path $PSScriptRoot 'compute-fingerprints.ps1'
$tier = & { . $fingerprints; Get-PrintWorkChangeTier $changed }
if (-not $card) {
  if ($tier -ne 'light') { $errors.Add("card: this $tier-tier PR has no 'Card: #<n>' line") }
} elseif ($done.Count -eq 0) {
  $errors.Add("card: the PR names card #$card but has no 'Done: <text of a card item>' line")
} else {
  if ($CardFile) {
    $lines = [IO.File]::ReadAllText($CardFile) -split "`n", 2
    $state = $lines[0].Trim(); $cardBody = $lines[1]; $isPr = $false
  } else {
    $raw = & gh api "repos/$env:GH_REPO/issues/$card"
    if ($LASTEXITCODE -eq 0) {
      $issue = ($raw -join "`n") | ConvertFrom-Json
      $state = [string]$issue.state; $cardBody = [string]$issue.body; $isPr = $null -ne $issue.PSObject.Properties['pull_request']
    } else { $state = 'unreadable'; $cardBody = ''; $isPr = $false }
  }
  if ($isPr) { $errors.Add("card: #$card is a pull request, not an issue") }
  elseif ($state -ne 'open') { $errors.Add("card: #$card is $state") }
  else {
    $items = @(Get-ChecklistItems $cardBody)
    foreach ($d in $done) { $hit = Find-CardItem $items $d; if ($hit -is [string]) { $errors.Add("card: $hit") } }
  }
}

if ($errors.Count -gt 0) {
  $errors | ForEach-Object { Write-Error $_ -ErrorAction Continue }
  exit 1
}
Write-Output "PASS test-pr-body ($tier tier$(if ($card) { ", card #$card, $($done.Count) Done line(s)" }))"
