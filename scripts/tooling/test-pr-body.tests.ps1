# Self-test for test-pr-body.ps1 and card-rules.ps1 on a throwaway repository; the card comes from a file, not gh.
$ErrorActionPreference = 'Stop'
$script = Join-Path $PSScriptRoot 'test-pr-body.ps1'
$pwshExe = (Get-Process -Id $PID).Path
$repo = Join-Path ([IO.Path]::GetTempPath()) ('pw-pr-body-' + [guid]::NewGuid().ToString('N'))
$cardFile = Join-Path $repo '.git/card.txt'
$bodyFile = Join-Path $repo '.git/body.txt'

function Invoke-Repo([string[]]$GitArgs) { & git -C $repo @GitArgs *> $null; if ($LASTEXITCODE -ne 0) { throw "git $GitArgs failed" } }
function Set-File([string]$Rel, [string]$Text) {
  $full = Join-Path $repo $Rel
  [void][IO.Directory]::CreateDirectory((Split-Path -Parent $full))
  [IO.File]::WriteAllText($full, $Text)
}
function Invoke-Body([string]$Label, [int]$Want, [string]$Body, [string]$Card = "open`n### Progress`n`n- [ ] Add the parser`n- [x] Write the docs`n") {
  [IO.File]::WriteAllText($bodyFile, $Body)
  [IO.File]::WriteAllText($cardFile, $Card)
  $out = & $pwshExe -NoProfile -File $script -Root $repo -BaseRef main -PrBodyFile $bodyFile -CardFile $cardFile 2>&1 | Out-String
  if ($LASTEXITCODE -ne $Want) { throw "$Label : expected exit $Want, got $LASTEXITCODE`n$out" }
  return $out
}

try {
  [void][IO.Directory]::CreateDirectory($repo)
  Invoke-Repo @('init', '-q', '-b', 'main')
  Invoke-Repo @('config', 'user.email', 'test@example.com')
  Invoke-Repo @('config', 'user.name', 'Test')
  Set-File 'README.md' "# R`n"
  Invoke-Repo @('add', '-A'); Invoke-Repo @('commit', '-q', '-m', 'init')

  Invoke-Repo @('switch', '-q', '-c', 'light')
  Set-File 'notes.md' "x`n"
  Invoke-Repo @('add', 'notes.md'); Invoke-Repo @('commit', '-q', '-m', 'docs')
  $null = Invoke-Body 'light PR without a card' 0 'Docs only.'
  $out = Invoke-Body 'closing keyword in the body' 1 "Closes #12"
  if ($out -notmatch 'closing keyword') { throw "closing keyword missed: $out" }

  Invoke-Repo @('switch', '-q', '-c', 'medium', 'main')
  Set-File 'src/a.rs' "fn a() {}`n"
  Invoke-Repo @('add', 'src/a.rs'); Invoke-Repo @('commit', '-q', '-m', "feat: a`n`nFixes #9")
  $out = Invoke-Body 'closing keyword in a commit' 1 "Card: #9`nDone: Add the parser"
  if ($out -notmatch 'closing keyword') { throw "commit keyword missed: $out" }
  Invoke-Repo @('commit', '-q', '--amend', '-m', "feat: a`n`nRefs #9")
  $out = Invoke-Body 'medium PR without a card' 1 'Some text.'
  if ($out -notmatch "medium-tier PR has no 'Card: #<n>' line") { throw "missing card not reported: $out" }
  $out = Invoke-Body 'card without Done' 1 'Card: #9'
  if ($out -notmatch "no 'Done:") { throw "missing Done not reported: $out" }
  $null = Invoke-Body 'Done matches one item' 0 "Card: #9`nDone: Add the parser"
  $null = Invoke-Body 'Done on an already ticked item, CRLF body' 0 "fix(hook): x`r`n`r`nCard: #9  `r`nDone: Write the docs`r`n"
  $null = Invoke-Body 'C# and fix(scope) are not closing keywords' 0 "fix C#8 and fix(hook) parsing`nCard: #9`nDone: Add the parser"
  $out = Invoke-Body 'card URL is not a card line' 1 "Card: https://github.com/other/repo/issues/9`nDone: Add the parser"
  if ($out -notmatch "has no 'Card: #<n>' line") { throw "card URL accepted: $out" }
  $out = Invoke-Body 'closing keyword in brackets' 1 "feat: parser (Closes #9)`nCard: #9`nDone: Add the parser"
  if ($out -notmatch 'closing keyword') { throw "bracketed keyword missed: $out" }
  $out = Invoke-Body 'closing keyword in the title' 1 "Fixes #9 parser`n`nCard: #9`nDone: Add the parser"
  if ($out -notmatch 'closing keyword') { throw "title keyword missed: $out" }
  $nfd = "S`u{1EED}a t`u{E0}i li`u{1EC7}u"
  $null = Invoke-Body 'NFC Done matches an NFD card item' 0 "Card: #9`nDone: $nfd" "open`n- [ ] $($nfd.Normalize([Text.NormalizationForm]::FormD))`n"
  $out = Invoke-Body 'Done matches no item' 1 "Card: #9`nDone: Ship it"
  if ($out -notmatch "matches 0 checklist items") { throw "unmatched Done not reported: $out" }
  $out = Invoke-Body 'Done matches two items' 1 "Card: #9`nDone: the"
  if ($out -notmatch "matches 2 checklist items") { throw "ambiguous Done not reported: $out" }
  $out = Invoke-Body 'closed card' 1 "Card: #9`nDone: Add the parser" "closed`n- [ ] Add the parser`n"
  if ($out -notmatch 'card: #9 is closed') { throw "closed card not reported: $out" }
  Write-Output 'PASS test-pr-body.tests (tier, card, Done, closing keywords)'
} finally {
  if (Test-Path -LiteralPath $repo) { Remove-Item -LiteralPath $repo -Recurse -Force }
}
