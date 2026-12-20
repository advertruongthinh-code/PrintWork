# Card rules shared by test-pr-body.ps1 (CI, before merge) and card-merge.ps1 (after merge). Pure: no gh, no git.
# A PR names its card with `Card: #<n>` and each card item it finished with one `Done: <text of the item>` line.
# Commits and the PR say `Refs #<n>`: closing keywords would close the card before its items are ticked.
function Get-CardNumber([string]$Text) {
  $m = [regex]::Match($Text, '(?m)^Card:[ \t]*#(\d+)[ \t]*\r?$')
  if ($m.Success) { return [int]$m.Groups[1].Value }
  return $null
}

function Get-DoneItems([string]$Text) {
  return @([regex]::Matches($Text, '(?m)^Done:[ \t]*(\S.*?)[ \t]*\r?$') | ForEach-Object { $_.Groups[1].Value })
}

# `Closes #3`, `fixes owner/repo#3` or a closing keyword before an issue URL; not "fixes the #3 bug", fix(hook) or C#8.
function Test-ClosingKeyword([string]$Text) {
  return $Text -match '(?im)(?:^|\s)(?:close[sd]?|fix(?:e[sd])?|resolve[sd]?):?[ \t]+(?:(?:[\w.-]+/[\w.-]+)?#\d+|https?://\S+/issues/\d+)'
}

# Checklist lines of a card body: Index (line number), Ticked, Text (after the box).
function Get-ChecklistItems([string]$Body) {
  $lines = $Body -split "`n"
  for ($i = 0; $i -lt $lines.Count; $i++) {
    $m = [regex]::Match($lines[$i], '^\s*- \[([ xX])\] (.*?)\r?$')
    if ($m.Success) { [pscustomobject]@{ Index = $i; Ticked = ($m.Groups[1].Value -ne ' '); Text = $m.Groups[2].Value } }
  }
}

# The one checklist item a Done line names (its text contains the Done text), or an error string. Both sides are
# compared in NFC: a card typed on another keyboard may store Vietnamese letters decomposed.
function Find-CardItem([object[]]$Items, [string]$Done) {
  $want = $Done.Normalize([Text.NormalizationForm]::FormC)
  $hits = @($Items | Where-Object { $_.Text.Normalize([Text.NormalizationForm]::FormC).Contains($want) })
  if ($hits.Count -eq 1) { return $hits[0] }
  return "Done: '$Done' matches $($hits.Count) checklist items of the card (need exactly one)"
}

# The card body with the checklist lines at these indexes ticked; everything else stays byte for byte.
function Set-ChecklistTicks([string]$Body, [int[]]$Indexes) {
  $lines = $Body -split "`n"
  foreach ($i in $Indexes) { $lines[$i] = ([regex]'\[ \]').Replace($lines[$i], '[x]', 1) }
  return $lines -join "`n"
}
