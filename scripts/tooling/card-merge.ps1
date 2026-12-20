# After a PR merges: tick the card items its `Done:` lines name, and close the card when every item is ticked and every
# Done line matched one item; otherwise say on the card what is left. pr-auto-merge.yml runs it after its own merge and
# on each push to main (a merge by hand). Without -Pr it takes the PR named by MERGED (this run's own merge) and every PR
# merged into main in the last 3 days, so a push run GitHub replaced in the queue is caught up by the next run that
# merges. A card that already has this script's note for the PR is left alone, so a re-run changes nothing. A card
# problem is a warning (also a workflow annotation) and never fails the workflow: the PR is merged.
[CmdletBinding()]
param(
  [int[]]$Pr = @(),
  [string]$Repo = $env:GH_REPO,
  [int]$Days = 3
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
. (Join-Path $PSScriptRoot 'card-rules.ps1')

function Invoke-Gh([string[]]$GhArgs) {
  $out = & gh @GhArgs
  if ($LASTEXITCODE -ne 0) { throw "gh $($GhArgs[0..1] -join ' ') failed" }
  return ($out -join "`n")
}
function Get-Issue([int]$Number) { return Invoke-Gh @('api', "repos/$Repo/issues/$Number") | ConvertFrom-Json }
function Write-CardWarning([string]$Text) {
  Write-Warning "card-merge: $Text"
  # Write-Host, not the output stream: a caller capturing the result would prefix the line and GitHub would drop it.
  if ($env:GITHUB_ACTIONS -eq 'true') { Write-Host "::warning title=card-merge::$($Text -replace '[\r\n%]', ' ')" }
}

function Invoke-CardMerge([int]$Number) {
  $pull = Invoke-Gh @('api', "repos/$Repo/pulls/$Number") | ConvertFrom-Json
  if (-not $pull.merged) { return "PR #$Number is not merged" }
  # A fork's author can still edit the body after the merge, and the rescan reads the body as it is now: act only on
  # PRs from branches of this repository, whose authors could edit the card anyway.
  $headRepo = if ($pull.head.repo) { [string]$pull.head.repo.full_name } else { '' }
  if ($headRepo -ne $Repo) { return "PR #$Number comes from a fork; its card is left to the owner" }
  $body = [string]$pull.body
  $card = Get-CardNumber $body
  if (-not $card) { return "PR #$Number names no card" }
  try { $issue = Get-Issue $card } catch { $issue = $null }
  if (-not $issue -or $issue.PSObject.Properties['pull_request']) {
    Write-CardWarning "PR #$Number names #$card, which is not an issue"
    return
  }
  # Only this script's own note counts (anyone can mention a PR on a card); pull/16 must not match pull/160.
  $url = [string]$pull.html_url
  $raw = & gh api --paginate "repos/$Repo/issues/$card/comments?per_page=100" --jq '.[] | {login: .user.login, body}'
  if ($LASTEXITCODE -ne 0) { throw "cannot read the comments of card #$card" }
  $notes = @($raw | Where-Object { $_ } | ForEach-Object { $_ | ConvertFrom-Json } |
      Where-Object { $_.login -eq 'github-actions[bot]' } | ForEach-Object { [string]$_.body })
  if (@($notes | Where-Object { $_ -match ([regex]::Escape($url) + '(?!\d)') }).Count) { return "card #$card already has the note for PR #$Number" }

  $items = @(Get-ChecklistItems ([string]$issue.body))
  $ticks = @(); $matched = 0; $unmatched = 0
  foreach ($done in Get-DoneItems $body) {
    $item = Find-CardItem $items $done
    if ($item -is [string]) { $unmatched++; continue }
    $matched++
    if (-not $item.Ticked) { $ticks += $item.Index }
  }
  if ($ticks.Count -and $issue.state -eq 'open') {
    $now = Get-Issue $card
    if ([string]$now.updated_at -ne [string]$issue.updated_at) { throw "card #$card changed while ticking; run again" }
    $payload = Join-Path ([IO.Path]::GetTempPath()) "card-merge-$card-$PID.json"
    try {
      $json = @{ body = (Set-ChecklistTicks ([string]$issue.body) @($ticks | Sort-Object -Unique)) } | ConvertTo-Json -Compress
      [IO.File]::WriteAllText($payload, $json, [Text.UTF8Encoding]::new($false))
      Invoke-Gh @('api', '-X', 'PATCH', "repos/$Repo/issues/$card", '--input', $payload) | Out-Null
    } finally { Remove-Item -LiteralPath $payload -Force -ErrorAction SilentlyContinue }
    $issue = Get-Issue $card
    $items = @(Get-ChecklistItems ([string]$issue.body))
  }

  # The note quotes no PR text: a Done line is the author's words, not this bot's.
  $left = @($items | Where-Object { -not $_.Ticked }).Count
  $sha = [string]$pull.merge_commit_sha
  $head = "$url `u{111}`u{E3} merge (commit $($sha.Substring(0, [Math]::Min(8, $sha.Length))))"
  $extra = if ($unmatched) { " $unmatched d`u{F2}ng Done kh`u{F4}ng kh`u{1EDB}p `u{111}`u{FA}ng m`u{1ED9}t m`u{1EE5}c card." } else { '' }
  if ($issue.state -ne 'open') {
    # Closed by hand: report unticked items only on a card closed as completed; not planned or duplicate stays quiet.
    if ($left -eq 0 -or [string]$issue.state_reason -ne 'completed') { return "card #$card is closed" }
    $text = "$head; card `u{111}`u{E3} `u{111}`u{F3}ng nh`u{1B0}ng c`u{F2}n $left m`u{1EE5}c ch`u{1B0}a tick: tick m`u{1EE5}c `u{111}`u{E3} xong, ho`u{1EB7}c m`u{1EDF} l`u{1EA1}i card.$extra"
    $result = "card #$card closed with $left unticked, reported"
  } elseif ($left -eq 0 -and $items.Count -gt 0 -and $matched -gt 0 -and $unmatched -eq 0) {
    # Close first, then say so: a failed close never leaves a note claiming it.
    Invoke-Gh @('api', '-X', 'PATCH', "repos/$Repo/issues/$card", '-f', 'state=closed', '-f', 'state_reason=completed') | Out-Null
    foreach ($label in @($issue.labels | Where-Object { $_.name -like 'status:*' })) {
      Invoke-Gh @('api', '-X', 'DELETE', "repos/$Repo/issues/$card/labels/$([uri]::EscapeDataString($label.name))") | Out-Null
    }
    $text = "$head; card `u{111}`u{F3}ng t`u{1EF1} `u{111}`u{1ED9}ng (card-merge)."
    $result = "card #$card closed"
  } elseif ($items.Count -eq 0) {
    $text = "$head; card kh`u{F4}ng c`u{F3} checklist n`u{EA}n card-merge kh`u{F4}ng t`u{1EF1} `u{111}`u{F3}ng.$extra"
    $result = "card #$card left open (no checklist)"
  } elseif ($left -eq 0) {
    $text = "$head; card kh`u{F4}ng c`u{F2}n m`u{1EE5}c ch`u{1B0}a tick nh`u{1B0}ng PR kh`u{F4}ng ghi `u{111}`u{1EE7} d`u{F2}ng Done kh`u{1EDB}p m`u{1EE5}c card n`u{EA}n card-merge kh`u{F4}ng t`u{1EF1} `u{111}`u{F3}ng.$extra"
    $result = "card #$card left open (Done lines do not cover it)"
  } else {
    $text = "$head; card c`u{F2}n $left m`u{1EE5}c ch`u{1B0}a tick n`u{EA}n `u{111}`u{1EC3} m`u{1EDF}.$extra"
    $result = "card #$card kept open ($left left)"
  }
  Invoke-Gh @('api', '-X', 'POST', "repos/$Repo/issues/$card/comments", '-f', "body=$text") | Out-Null
  return $result
}

try {
  if (-not $Pr.Count) {
    if ($env:MERGED -match '^\d+$') { $Pr += [int]$env:MERGED }
    # gh pr list orders by creation date; search by merge date so a PR that stayed open long is not cut off.
    $since = [DateTime]::UtcNow.AddDays(-$Days).ToString('yyyy-MM-dd')
    $recent = Invoke-Gh @('pr', 'list', '--repo', $Repo, '--state', 'merged', '--base', 'main', '--search', "merged:>=$since", '--limit', '200', '--json', 'number') | ConvertFrom-Json
    $Pr += @($recent | ForEach-Object { [int]$_.number })
  }
} catch {
  Write-CardWarning "cannot list merged PRs: $($_.Exception.Message)"
}
foreach ($number in ($Pr | Sort-Object -Unique)) {
  try {
    $note = Invoke-CardMerge $number
    if ($note) { Write-Output "card-merge: $note" }
  } catch { Write-CardWarning "PR #${number}: $($_.Exception.Message)" }
}
exit 0
