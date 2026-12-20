param(
  [string]$Root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path,
  [string]$BaseRef = '',
  [string]$PrBodyFile = '',
  [switch]$SkipDiff,
  [switch]$StaleReport,
  [int]$Min = 1
)

# A spec (docs/*.md, docs/designs/*.md) owns code through the `source:` globs in its frontmatter (docs/hooks.md).
# Always: every glob matches a tracked file. On a branch diff: owned code changed without its spec needs the waiver line
# "Spec: khong doi - <reason>" (with diacritics) in the PR body or a branch commit, valid while the spec is under 5 source
# commits behind; and the number of skipped-test markers must not grow. -StaleReport prints the stale table for nightly.
$ErrorActionPreference = 'Stop'
# The waiver line is Vietnamese: read git and gh output as UTF-8 whatever the console code page is.
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$Root = (Resolve-Path -LiteralPath $Root).Path
$waiverCap = 5
$waiverRegex = '(?m)^Spec: kh\u00f4ng \u0111\u1ed5i - (?!<)\S'
$skipRegex = '(#\[\s*ignore(?:\s*=|\s*\(|\s*\])|\[(?:Fact|Theory)\s*\([^\]]*\bSkip\s*=|\b(?:it|test|describe)\.skip\s*\()'

# -Z: the command was given -z, so names (even with quotes or tabs) come back NUL-separated and unquoted.
function Invoke-Git([string[]]$GitArgs, [switch]$Z) {
  $out = & git -C $Root -c core.quotePath=false @GitArgs 2>&1
  $data = @($out | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] } | ForEach-Object { [string]$_ })
  if ($LASTEXITCODE -ne 0) { throw "git $($GitArgs -join ' ') failed: $($out -join ' ')" }
  if ($Z) { $data = @(($data -join "`n") -split "`0") }
  return @($data | Where-Object { $_ -ne '' })
}

function Convert-GlobToRegex([string]$Glob) {
  $sb = New-Object System.Text.StringBuilder '^'
  for ($i = 0; $i -lt $Glob.Length; $i++) {
    if ($Glob.Substring($i).StartsWith('**/')) { [void]$sb.Append('(?:.+/)?'); $i += 2 }
    elseif ($Glob.Substring($i).StartsWith('**')) { [void]$sb.Append('.*'); $i += 1 }
    elseif ($Glob[$i] -eq '*') { [void]$sb.Append('[^/]*') }
    elseif ($Glob[$i] -eq '?') { [void]$sb.Append('[^/]') }
    else { [void]$sb.Append([regex]::Escape([string]$Glob[$i])) }
  }
  return $sb.Append('$').ToString()
}

function Get-Frontmatter([string]$Rel) {
  $m = [regex]::Match([IO.File]::ReadAllText((Join-Path $Root $Rel)), '\A---\r?\n(.*?)\r?\n---\r?\n', 'Singleline')
  if ($m.Success) { return $m.Groups[1].Value } else { return '' }
}

# Source commits since the spec's own last commit, counted up to $Head.
function Get-CommitsBehind([object]$Spec, [string]$Head) {
  $last = @(Invoke-Git @('log', '-1', '--format=%H', $Head, '--', $Spec.File))
  if ($last.Count -eq 0) { return 0 }
  return [int](@(Invoke-Git (@('rev-list', '--count', '--no-merges', "$($last[0])..$Head", '--') + @($Spec.Globs | ForEach-Object { ":(glob)$_" })))[0])
}

$errors = New-Object System.Collections.Generic.List[string]
$tracked = Invoke-Git @('ls-files', '-z') -Z
$specs = foreach ($rel in $tracked | Where-Object { $_ -cmatch '^docs/(designs/)?[^/]+\.md$' }) {
  $front = Get-Frontmatter $rel
  $block = [regex]::Match($front, '(?m)^source:[ \t]*\r?\n((?:[ \t]*- .+(?:\r?\n|$))+)')
  if (-not $block.Success) {
    # A source: line that yields no glob would silently drop the spec's ownership.
    if ($front -match '(?m)^source:') { $errors.Add("source: $rel has a source: key but no '  - <glob>' list under it") }
    continue
  }
  $globs = @($block.Groups[1].Value -split '\r?\n' | ForEach-Object { ($_ -replace '^\s*-\s*', '').Trim() } | Where-Object { $_ })
  [pscustomobject]@{ File = $rel; Globs = $globs; Regex = @($globs | ForEach-Object { Convert-GlobToRegex $_ }); Planned = ($front -match '(?m)^status: planned\s*$') }
}
$specs = @($specs)

if ($StaleReport) {
  $rows = @($specs | ForEach-Object { [pscustomobject]@{ File = $_.File; Behind = (Get-CommitsBehind $_ 'HEAD') } } |
    Where-Object { $_.Behind -ge $Min } | Sort-Object -Property @{ Expression = 'Behind'; Descending = $true }, File)
  Write-Output '| Doc | Source commits since the doc changed |'
  Write-Output '| --- | --- |'
  $rows | ForEach-Object { Write-Output "| $($_.File) | $($_.Behind) |" }
  exit 0
}

foreach ($spec in $specs | Where-Object { -not $_.Planned }) {
  for ($i = 0; $i -lt $spec.Globs.Count; $i++) {
    $re = $spec.Regex[$i]
    if (-not ($tracked | Where-Object { $_ -cmatch $re } | Select-Object -First 1)) {
      $errors.Add("source: $($spec.File) lists $($spec.Globs[$i]), which matches no tracked file")
    }
  }
}

$base = $BaseRef
if (-not $SkipDiff -and -not $base) {
  & git -C $Root rev-parse --verify -q origin/main *> $null
  if ($LASTEXITCODE -eq 0) { $base = 'origin/main' } else { Write-Output 'test-spec-sync: no origin/main, diff checks skipped' }
}
if (-not $SkipDiff -and $base) {
  $mergeBase = @(Invoke-Git @('merge-base', $base, 'HEAD'))[0]
  # Compare the merge base with the working tree so a local run before commit sees the change too.
  $changed = @(Invoke-Git @('diff', '--name-only', '--no-renames', '-z', $mergeBase) -Z) + @(Invoke-Git @('ls-files', '--others', '--exclude-standard', '-z') -Z)
  $body = ''
  if ($PrBodyFile -and (Test-Path -LiteralPath $PrBodyFile -PathType Leaf)) { $body = [IO.File]::ReadAllText($PrBodyFile) }
  $body += "`n" + ((Invoke-Git @('log', '--format=%B', "$mergeBase..HEAD")) -join "`n")
  $waived = $body.Normalize([Text.NormalizationForm]::FormC) -match $waiverRegex
  foreach ($spec in $specs) {
    if ($changed -contains $spec.File) { continue }
    $touched = @($changed | Where-Object { $f = $_; @($spec.Regex | Where-Object { $f -cmatch $_ }).Count -gt 0 })
    if ($touched.Count -eq 0) { continue }
    if (-not $waived) {
      $errors.Add("sync: $($touched -join ', ') changed but $($spec.File) did not; update the spec or add this line, alone and unformatted, to a commit message on this branch or the PR body (a local run reads the PR body draft from PRINTWORK_PR_BODY_FILE): Spec: kh$([char]0xF4)ng $([char]0x111)$([char]0x1ED5)i - <l$([char]0xFD) do>")
      continue
    }
    $behind = Get-CommitsBehind $spec $mergeBase
    if ($behind -ge $waiverCap) {
      $errors.Add("sync cap: $($spec.File) is $behind source commits behind (cap $waiverCap), so the waiver does not cover it; update that doc in this PR")
    }
  }

  # Ratchet: a branch may not add more skipped-test markers than it removes.
  $delta = 0
  foreach ($line in Invoke-Git @('diff', '--no-renames', '-U0', $mergeBase, '--', '*.rs', '*.cs', '*.ts', '*.js')) {
    if ($line -match '^(\+\+\+|---) ') { continue }
    if ($line.StartsWith('+') -and $line.Substring(1) -match $skipRegex) { $delta++ }
    elseif ($line.StartsWith('-') -and $line.Substring(1) -match $skipRegex) { $delta-- }
  }
  foreach ($rel in Invoke-Git @('ls-files', '--others', '--exclude-standard', '-z', '--', '*.rs', '*.cs', '*.ts', '*.js') -Z) {
    $delta += @([IO.File]::ReadAllLines((Join-Path $Root $rel)) | Where-Object { $_ -match $skipRegex }).Count
  }
  if ($delta -gt 0) { $errors.Add("skip ratchet: this branch adds $delta skipped or ignored test marker(s); fix the test instead of skipping it") }
}

if ($errors.Count -gt 0) {
  $errors | ForEach-Object { Write-Error $_ -ErrorAction Continue }
  exit 1
}
Write-Output "PASS test-spec-sync ($($specs.Count) specs)"
exit 0
