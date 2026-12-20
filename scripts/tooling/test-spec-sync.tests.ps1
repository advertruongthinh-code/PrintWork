# Self-test for test-spec-sync.ps1, test-doc-links.ps1 and the ui-baselines checks of test-mockup-parity.ps1,
# each on a throwaway repository.
$ErrorActionPreference = 'Stop'
$script = Join-Path $PSScriptRoot 'test-spec-sync.ps1'
$pwshExe = (Get-Process -Id $PID).Path
$repo = Join-Path ([IO.Path]::GetTempPath()) ('pw-spec-sync-' + [guid]::NewGuid().ToString('N'))
$waiver = "Spec: kh$([char]0xF4)ng $([char]0x111)$([char]0x1ED5)i - refactor only"
$spec = "---`nsource:`n  - src/**/*.rs`n---`n# A`n"

function Invoke-Repo([string[]]$GitArgs) { & git -C $repo @GitArgs *> $null; if ($LASTEXITCODE -ne 0) { throw "git $GitArgs failed" } }
function Set-File([string]$Rel, [string]$Text) {
  $full = Join-Path $repo $Rel
  [void][IO.Directory]::CreateDirectory((Split-Path -Parent $full))
  [IO.File]::WriteAllText($full, $Text)
}
function Invoke-Check([string]$Label, [int]$Want, [string[]]$Extra = @(), [string]$Tool = $script) {
  # The message is written on one line: on Linux the default error view wraps and cuts long messages to the console width.
  $quote = { param($v) if ($v -like '-*') { $v } else { "'" + ($v -replace "'", "''") + "'" } }
  $call = "& $(& $quote $Tool) -Root $(& $quote $repo) $(($Extra | ForEach-Object { & $quote $_ }) -join ' ')"
  $out = & $pwshExe -NoProfile -Command "try { $call; exit `$LASTEXITCODE } catch { [Console]::Out.WriteLine(`$_.Exception.Message); exit 1 }" 2>&1 | Out-String
  if ($LASTEXITCODE -ne $Want) { throw "$Label : expected exit $Want, got $LASTEXITCODE`n$out" }
  return $out
}
function Invoke-Sync([string]$Label, [int]$Want, [string[]]$Extra = @()) { Invoke-Check $Label $Want (@('-BaseRef', 'main') + $Extra) }
function New-Repo {
  if (Test-Path -LiteralPath $repo) { Remove-Item -LiteralPath $repo -Recurse -Force }
  [void][IO.Directory]::CreateDirectory($repo)
  Invoke-Repo @('init', '-q', '-b', 'main')
  Invoke-Repo @('config', 'user.email', 'test@example.com')
  Invoke-Repo @('config', 'user.name', 'Test')
}

try {
  New-Repo
  Set-File 'docs/designs/a.md' $spec
  Set-File 'src/core/x.rs' "fn x() {}`n"
  Set-File 'src/core/y.rs' "#[ignore]`nfn y() {}`n"
  Set-File 'other.txt' "x`n"
  Invoke-Repo @('add', '-A'); Invoke-Repo @('commit', '-q', '-m', 'init')
  $null = Invoke-Sync 'clean tree' 0

  # sync and waiver
  Invoke-Repo @('switch', '-q', '-c', 'f1')
  Set-File 'src/core/x.rs' "fn x() { 1; }`n"
  $out = Invoke-Sync 'owned change without spec or waiver' 1
  if ($out -notmatch 'sync: src/core/x.rs changed but docs/designs/a.md did not') { throw "missing sync message: $out" }
  Set-File 'other.txt' "y`n"
  Invoke-Repo @('add', '-A'); Invoke-Repo @('commit', '-q', '-m', "change x`n`n$waiver")
  $null = Invoke-Sync 'waiver in a branch commit' 0
  $body = Join-Path $repo '.git/body.txt'
  [IO.File]::WriteAllText($body, "Spec: kh$([char]0xF4)ng $([char]0x111)$([char]0x1ED5)i - <l$([char]0xFD) do>")
  Invoke-Repo @('commit', '-q', '--amend', '-m', 'change x')
  $null = Invoke-Sync 'placeholder waiver in PR body' 1 @('-PrBodyFile', $body)
  [IO.File]::WriteAllText($body, $waiver.Normalize([Text.NormalizationForm]::FormD))
  $null = Invoke-Sync 'decomposed waiver in PR body' 0 @('-PrBodyFile', $body)

  # editing the spec clears sync; the skip ratchet counts additions minus removals, tracked or not
  Set-File 'docs/designs/a.md' ($spec + "v2`n")
  $null = Invoke-Sync 'spec edited with its code' 0
  Set-File 'src/core/x.rs' "#[ignore]`nfn x() { 1; }`n"
  $out = Invoke-Sync 'added skip marker' 1
  if ($out -notmatch 'skip ratchet: this branch adds 1' -or $out -match 'sync:') { throw "wrong ratchet result: $out" }
  Set-File 'src/core/y.rs' "fn y() {}`n"
  $null = Invoke-Sync 'skip marker moved between files' 0
  Set-File 'web/a.test.js' "it.skip('x', () => {});`n"
  $out = Invoke-Sync 'skip marker in an untracked file' 1
  if ($out -notmatch 'skip ratchet: this branch adds 1') { throw "untracked marker missed: $out" }
  Remove-Item -LiteralPath (Join-Path $repo 'web') -Recurse -Force
  Set-File 'src/core/z.cs' "[Fact(Skip = `"flaky`")]`n"
  $out = Invoke-Sync 'xunit Skip marker' 1
  if ($out -notmatch 'skip ratchet: this branch adds 1') { throw "xunit Skip missed: $out" }

  # waiver cap: 4 commits behind still waivable, 5 is not
  Invoke-Repo @('switch', '-q', '-f', 'main'); Invoke-Repo @('clean', '-qfd')
  foreach ($n in 1..4) { Set-File 'src/core/x.rs' "fn x() { $n; }`n"; Invoke-Repo @('commit', '-q', '-am', "src $n") }
  Invoke-Repo @('switch', '-q', '-c', 'f2')
  Set-File 'src/core/x.rs' "fn x() { 40; }`n"
  Invoke-Repo @('commit', '-q', '-am', "change x`n`n$waiver")
  $null = Invoke-Sync 'waiver at 4 commits behind' 0
  Invoke-Repo @('switch', '-q', 'main')
  Set-File 'src/core/x.rs' "fn x() { 5; }`n"; Invoke-Repo @('commit', '-q', '-am', 'src 5')
  $stale = & $pwshExe -NoProfile -File $script -Root $repo -StaleReport -Min 5 | Out-String
  if ($stale -notmatch '\| docs/designs/a.md \| 5 \|') { throw "stale report missed a.md: $stale" }
  Invoke-Repo @('switch', '-q', '-c', 'f3')
  Set-File 'src/core/x.rs' "fn x() { 6; }`n"
  Invoke-Repo @('commit', '-q', '-am', "change x`n`n$waiver")
  $out = Invoke-Sync 'waiver over the cap' 1
  if ($out -notmatch 'sync cap: docs/designs/a.md is 5 source commits behind') { throw "missing cap message: $out" }

  # source: globs must name tracked files, and a source: key must carry a list
  Set-File 'docs/designs/b.md' "---`nsource:`n  - gone/*.rs`n---`n# B`n"
  Invoke-Repo @('add', '-A'); Invoke-Repo @('commit', '-q', '-m', 'b')
  $out = Invoke-Check 'glob with no tracked file' 1 @('-SkipDiff')
  if ($out -notmatch 'lists gone/\*\.rs, which matches no tracked file') { throw "missing glob message: $out" }
  Set-File 'docs/designs/b.md' "---`nstatus: planned`nsource:`n  - gone/*.rs`n---`n# B`n"
  $null = Invoke-Check 'planned spec may name missing code' 0 @('-SkipDiff')
  Set-File 'docs/designs/b.md' "---`nsource: [src/core/x.rs]`n---`n# B`n"
  $out = Invoke-Check 'inline source list' 1 @('-SkipDiff')
  if ($out -notmatch 'has a source: key but no') { throw "malformed source: accepted: $out" }
  Set-File 'docs/designs/b.md' "---`nsource:`n- src/core/x.rs`n---`n# B`n"
  $null = Invoke-Check 'unindented source list' 0 @('-SkipDiff')

  # test-doc-links: SITEMAP registration, status and relative links
  $links = Join-Path $PSScriptRoot 'test-doc-links.ps1'
  New-Repo
  Set-File 'docs/designs/SITEMAP.md' "| Design | Status |`n| --- | --- |`n| [a.md](a.md) | approved |`n"
  Set-File 'docs/designs/a.md' "# A`n[ok](../../README.md)`n"
  Set-File 'README.md' "# R`n"
  $null = Invoke-Check 'doc links clean' 0 @() $links
  Set-File 'docs/designs/b.md' "# B`n"
  $out = Invoke-Check 'unlisted design doc' 1 @() $links
  if ($out -notmatch "Design file 'docs/designs/b.md' is not registered") { throw "unlisted doc missed: $out" }
  Set-File 'docs/designs/SITEMAP.md' "| Design | Status |`n| --- | --- |`n| [a.md](a.md) | approved |`n| [b.md](b.md) | draft |`n"
  $out = Invoke-Check 'invalid SITEMAP status' 1 @() $links
  if ($out -notmatch "invalid status 'draft'") { throw "bad status missed: $out" }
  Set-File 'docs/designs/SITEMAP.md' "| Design | Status |`n| --- | --- |`n| [a.md](a.md) | approved |`n| [b.md](b.md) | approved |`n"
  Set-File 'docs/designs/b.md' "# B`n[x](nope.md)`n"
  $out = Invoke-Check 'broken relative link' 1 @() $links
  if ($out -notmatch "Broken relative link in 'docs/designs/b.md': 'nope.md'") { throw "broken link missed: $out" }

  # test-mockup-parity: duplicate ids and missing spec_ref in ui-baselines.json
  $parity = Join-Path $PSScriptRoot 'test-mockup-parity.ps1'
  Set-File 'v.xaml' '<Grid Height="45" />'
  $rule = @{ id = 'r1'; file = 'v.xaml'; kind = 'contains'; pattern = 'Height="45"'; description = 'height'; spec_ref = 'docs/designs/a.md' }
  Set-File 'ui.json' (@{ ui_baselines = @($rule) } | ConvertTo-Json -Depth 4)
  $null = Invoke-Check 'baselines clean' 0 @('-ManifestPath', (Join-Path $repo 'ui.json')) $parity
  Set-File 'ui.json' (@{ ui_baselines = @($rule, $rule) } | ConvertTo-Json -Depth 4)
  $out = Invoke-Check 'duplicate baseline id' 1 @('-ManifestPath', (Join-Path $repo 'ui.json')) $parity
  if ($out -notmatch "duplicate ui_baseline id 'r1'") { throw "duplicate id missed: $out" }
  $rule.spec_ref = 'docs/designs/gone.md'
  Set-File 'ui.json' (@{ ui_baselines = @($rule) } | ConvertTo-Json -Depth 4)
  $out = Invoke-Check 'missing spec_ref' 1 @('-ManifestPath', (Join-Path $repo 'ui.json')) $parity
  if ($out -notmatch "missing spec_ref 'docs/designs/gone.md'") { throw "missing spec_ref missed: $out" }

  Write-Output 'PASS test-spec-sync.tests (sync, waiver, cap, glob, ratchet, stale report, doc links, ui baselines)'
} finally {
  if (Test-Path -LiteralPath $repo) { Remove-Item -LiteralPath $repo -Recurse -Force }
}
