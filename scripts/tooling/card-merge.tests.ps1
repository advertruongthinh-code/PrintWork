# Self-test for card-merge.ps1 with a stubbed gh: what it ticks, closes, labels and says on the card for each case.
$ErrorActionPreference = 'Stop'
$script = Join-Path $PSScriptRoot 'card-merge.ps1'
$url = 'https://github.com/o/r/pull/16'
$nfcItem = "S`u{1EED}a t`u{E0}i li`u{1EC7}u"

# $case drives the stub: the PR body, the card and its comments. $trace records every write.
function gh {
  $global:LASTEXITCODE = 0
  $request = $args -join ' '
  switch -Wildcard ($request) {
    'pr list --repo o/r --state merged --base main --search merged:>=* --json number' {
      $trace.listed = $true
      return (ConvertTo-Json -Compress -InputObject @($case.listed | ForEach-Object { @{ number = $_ } }))
    }
    'api repos/o/r/pulls/16' {
      if ($case.ghFails) { $global:LASTEXITCODE = 1; return }
      $head = if ($case.fork) { 'someone/r' } else { 'o/r' }
      return (@{ merged = $true; body = $case.pr; html_url = $url; merge_commit_sha = '0123456789abcdef'; head = @{ repo = @{ full_name = $head } } } | ConvertTo-Json -Compress -Depth 4)
    }
    'api repos/o/r/issues/9' {
      $trace.issueReads++
      $stamp = if ($case.raced -and $trace.issueReads -eq 2) { '2026-12-20T02:00:00Z' } else { '2026-12-20T01:00:00Z' }
      $issue = @{ state = $case.state; state_reason = $case.reason; body = $case.card; updated_at = $stamp; labels = @(@{ name = 'status:doing' }, @{ name = 'type:adr' }) }
      if ($case.isPr) { $issue.pull_request = @{ url = 'x' } }
      return ($issue | ConvertTo-Json -Compress -Depth 4)
    }
    'api --paginate repos/o/r/issues/9/comments?per_page=100 --jq *' {
      return @($case.comments | ForEach-Object { @{ login = $_.user.login; body = $_.body } | ConvertTo-Json -Compress })
    }
    'api -X PATCH repos/o/r/issues/9 --input *' {
      $sent = [IO.File]::ReadAllText($args[-1]) | ConvertFrom-Json
      $case.card = $sent.body; $trace.ticked = $sent.body; return '{}'
    }
    'api -X PATCH repos/o/r/issues/9 -f state=closed*' { $trace.closed = $true; return '{}' }
    'api -X DELETE repos/o/r/issues/9/labels/*' { $trace.removed += $args[-1].Split('/')[-1]; return '{}' }
    'api -X POST repos/o/r/issues/9/comments*' { $trace.note = $args[-1]; return '{}' }
    default { throw "unexpected gh $request" }
  }
}

function Invoke-Case([string]$Label, [hashtable]$Case, [hashtable]$CardArgs = @{ Pr = 16 }) {
  $defaults = @{ pr = "Card: #9`r`nDone: Add the parser`r`nDone: $nfcItem"; state = 'open'; reason = $null
    card = "### Progress`n`n- [ ] Add the parser`n- [x] Write the docs`n- [ ] $($nfcItem.Normalize([Text.NormalizationForm]::FormD))`n"
    comments = @(); isPr = $false; ghFails = $false; raced = $false; listed = @(); fork = $false }
  foreach ($k in $defaults.Keys) { if (-not $Case.ContainsKey($k)) { $Case[$k] = $defaults[$k] } }
  $script:case = $Case
  $script:trace = @{ ticked = $null; closed = $false; removed = @(); note = $null; listed = $false; issueReads = 0 }
  $env:MERGED = $Case.merged
  try { $out = & $script @CardArgs -Repo o/r 3>&1 | Out-String } finally { $env:MERGED = $null }
  if ($LASTEXITCODE -ne 0) { throw "$Label : card-merge exited $LASTEXITCODE" }
  return @{ out = $out; trace = $script:trace }
}
function Assert-That([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message } }

$r = Invoke-Case 'all Done items, NFD card' @{}
Assert-That ($r.trace.ticked -match '(?m)^- \[x\] Add the parser$' -and $r.trace.ticked.Normalize([Text.NormalizationForm]::FormC).Contains("- [x] $nfcItem")) "items not ticked: $($r.out)"
Assert-That ($r.trace.ticked.Contains("- [x] $($nfcItem.Normalize([Text.NormalizationForm]::FormD))")) 'the card text must stay as it was stored (NFD)'
Assert-That ($r.trace.closed -and ($r.trace.removed -join ',') -eq 'status%3Adoing') "card not closed or labels wrong: $($r.trace | ConvertTo-Json -Compress)"
Assert-That ($r.trace.note -match [regex]::Escape($url) -and $r.trace.note -match "t`u{1EF1} `u{111}`u{1ED9}ng") "close note missing: $($r.trace.note)"

$r = Invoke-Case 'already noted by the bot' @{ comments = @(@{ user = @{ login = 'github-actions[bot]' }; body = "$url `u{111}`u{E3} merge" }) }
Assert-That (-not $r.trace.ticked -and -not $r.trace.closed -and -not $r.trace.note) 're-run must change nothing'
$r = Invoke-Case 'URL posted by a person' @{ comments = @(@{ user = @{ login = 'someone' }; body = "see $url" }) }
Assert-That ($r.trace.closed) 'a comment by someone else must not stop card-merge'
$r = Invoke-Case 'note for pull/160' @{ comments = @(@{ user = @{ login = 'github-actions[bot]' }; body = "${url}0 `u{111}`u{E3} merge" }) }
Assert-That ($r.trace.closed) 'the note for PR 160 must not count for PR 16'

$r = Invoke-Case 'one item left' @{ pr = "Card: #9`nDone: Add the parser" }
Assert-That ($r.trace.ticked -and -not $r.trace.closed -and $r.trace.note -match "c`u{F2}n 1 m`u{1EE5}c") "partial PR: $($r.trace | ConvertTo-Json -Compress)"
$r = Invoke-Case 'unmatched Done' @{ pr = "Card: #9`nDone: Add the parser`nDone: $nfcItem`nDone: @someone ship it" }
Assert-That (-not $r.trace.closed -and $r.trace.note -match "1 d`u{F2}ng Done" -and $r.trace.note -notmatch '@someone') "unmatched Done: $($r.trace.note)"
$r = Invoke-Case 'no checklist' @{ card = 'Plain issue.'; pr = "Card: #9`nDone: x" }
Assert-That (-not $r.trace.closed -and -not $r.trace.ticked) 'an issue without a checklist must never be closed'
$r = Invoke-Case 'all ticked, no Done' @{ card = "- [x] Add the parser`n"; pr = 'Card: #9' }
Assert-That (-not $r.trace.closed -and $r.trace.note -match "kh`u{F4}ng t`u{1EF1} `u{111}`u{F3}ng") "no Done: $($r.trace.note)"
$r = Invoke-Case 'closed as not planned' @{ state = 'closed'; reason = 'not_planned' }
Assert-That (-not $r.trace.ticked -and -not $r.trace.note) 'a card closed as not planned stays quiet'
$r = Invoke-Case 'closed as completed with items left' @{ state = 'closed'; reason = 'completed' }
Assert-That (-not $r.trace.ticked -and -not $r.trace.closed -and $r.trace.note -match "m`u{1EDF} l`u{1EA1}i") "closed card: $($r.trace.note)"
$r = Invoke-Case 'card is a PR' @{ isPr = $true }
Assert-That (-not $r.trace.note -and $r.out -match 'not an issue') "PR as card: $($r.out)"
$r = Invoke-Case 'gh fails' @{ ghFails = $true }
Assert-That ($r.out -match 'PR #16: gh api \S+ failed' -and -not $r.trace.note) "gh failure must be a warning: $($r.out)"
$r = Invoke-Case 'fork PR' @{ fork = $true }
Assert-That (-not $r.trace.ticked -and -not $r.trace.closed -and -not $r.trace.note -and $r.out -match 'fork') "fork PR: $($r.out)"
$r = Invoke-Case 'card changed while ticking' @{ raced = $true }
Assert-That (-not $r.trace.ticked -and -not $r.trace.note -and $r.out -match 'changed while ticking') "race: $($r.out)"
$r = Invoke-Case 'scan merges by merge date' @{ listed = @(16) } @{}
Assert-That ($r.trace.listed -and $r.trace.closed) 'PRs merged in the last days must be scanned by merge date'
$r = Invoke-Case 'merged output without a scan hit' @{ merged = '16' } @{}
Assert-That ($r.trace.listed -and $r.trace.closed) 'the PR this run merged must be taken even when the search misses it'
Write-Output 'PASS card-merge.tests (tick, close, notes, idempotent, scan)'
