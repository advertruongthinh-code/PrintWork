param(
  [string]$Root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path,
  [string]$ManifestPath = '',
  [string]$OutputJsonPath = '',
  [string]$OutputMarkdownPath = '',
  [string]$RecentMergedPrsJsonPath = ''
)

$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path -LiteralPath $Root).Path
$rootPrefix = $Root.TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar

function Normalize-RelPath([string]$PathText) {
  if ([string]::IsNullOrWhiteSpace($PathText)) { return '' }
  $p = $PathText.Trim().Replace('\', '/')
  while ($p.StartsWith('./')) { $p = $p.Substring(2) }
  return $p
}

function Convert-GlobToRegex([string]$Glob) {
  $g = Normalize-RelPath $Glob
  $sb = New-Object System.Text.StringBuilder
  [void]$sb.Append('^')
  $i = 0
  while ($i -lt $g.Length) {
    if ($i + 2 -lt $g.Length -and $g.Substring($i, 3) -eq '**/') {
      [void]$sb.Append('(?:.+/)?')
      $i += 3
      continue
    }
    if ($i + 1 -lt $g.Length -and $g.Substring($i, 2) -eq '**') {
      [void]$sb.Append('.*')
      $i += 2
      continue
    }
    $ch = $g[$i]
    if ($ch -eq '*') { [void]$sb.Append('[^/]*') }
    elseif ($ch -eq '?') { [void]$sb.Append('[^/]') }
    else { [void]$sb.Append([regex]::Escape([string]$ch)) }
    $i++
  }
  [void]$sb.Append('$')
  return $sb.ToString()
}

$script:GlobCache = @{}
function Test-AnyGlob([string]$RelPath, [object[]]$Globs) {
  $p = Normalize-RelPath $RelPath
  foreach ($g in @($Globs)) {
    $gs = [string]$g
    if ([string]::IsNullOrWhiteSpace($gs)) { continue }
    if (-not $script:GlobCache.ContainsKey($gs)) {
      $script:GlobCache[$gs] = Convert-GlobToRegex $gs
    }
    if ($p -imatch $script:GlobCache[$gs]) { return $true }
  }
  return $false
}

function Invoke-GitCapture([string[]]$GitArgs, [switch]$AllowFailure) {
  $out = & git -C $Root -c core.quotePath=false @GitArgs 2>&1
  $code = $LASTEXITCODE
  if ($code -ne 0 -and -not $AllowFailure) {
    throw ("git $($GitArgs -join ' ') failed ($code): " + (($out | ForEach-Object { [string]$_ }) -join "`n"))
  }
  return [pscustomobject]@{
    ExitCode = $code
    Lines    = @($out | ForEach-Object { [string]$_ })
  }
}

function Strip-MarkdownCode([string]$Text) {
  $noFences = [regex]::Replace($Text, '(?ms)^```[^\r\n]*\r?\n.*?^```[ \t]*\r?$', '')
  return [regex]::Replace($noFences, '`[^`\r\n]+`', '')
}

if ([string]::IsNullOrWhiteSpace($ManifestPath)) {
  $ManifestPath = Join-Path $Root 'scripts/tooling/garden-manifest.json'
}
if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
  throw "CI Garden audit failed: missing manifest '$ManifestPath'."
}

$manifest = [System.IO.File]::ReadAllText($ManifestPath) | ConvertFrom-Json
$zones = @($manifest.zones)
$churnThreshold = [int]$manifest.defaults.churn_commits_without_doc_update
$staleDaysThreshold = [int]$manifest.defaults.stale_doc_days
$docCfg = $manifest.doc_integrity

$trackedFiles = @((Invoke-GitCapture @('ls-files') -AllowFailure).Lines | ForEach-Object { Normalize-RelPath $_ } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
$trackedExisting = @($trackedFiles | Where-Object { Test-Path -LiteralPath (Join-Path $Root $_) -PathType Leaf })

# 1. Check shallow clone status & doc staleness by Git ancestry per zone.
$shallowCheck = Invoke-GitCapture @('rev-parse', '--is-shallow-repository') -AllowFailure
$isShallow = ($shallowCheck.ExitCode -eq 0 -and $shallowCheck.Lines.Count -gt 0 -and $shallowCheck.Lines[0].Trim() -eq 'true')

$staleZones = New-Object System.Collections.Generic.List[object]
$coverageGaps = New-Object System.Collections.Generic.List[object]

foreach ($z in $zones) {
  $zoneCodeFiles = @($trackedExisting | Where-Object { Test-AnyGlob $_ @($z.code_globs) })
  $zoneDocFiles = @($z.living_docs | ForEach-Object { Normalize-RelPath ([string]$_) } | Where-Object { Test-Path -LiteralPath (Join-Path $Root $_) -PathType Leaf })
  $zoneTestFiles = @($trackedExisting | Where-Object { Test-AnyGlob $_ @($z.required_tests) })

  # Test count structure check.
  $testFuncCount = 0
  foreach ($tf in $zoneTestFiles) {
    $txt = [System.IO.File]::ReadAllText((Join-Path $Root $tf))
    $testFuncCount += [regex]::Matches($txt, '(#\[\s*(?:tokio::)?test\b|\[(?:Fact|Theory)\b|\bPASS\s+)').Count
  }
  if ($zoneCodeFiles.Count -gt 0 -and ($zoneTestFiles.Count -eq 0 -or $testFuncCount -eq 0)) {
    $coverageGaps.Add([pscustomobject]@{
      zone       = [string]$z.id
      code_files = $zoneCodeFiles.Count
      test_files = $zoneTestFiles.Count
      test_cases = $testFuncCount
      reason     = 'Zone has source files but 0 detected test cases'
    })
  }

  # Git ancestry staleness check.
  if ($isShallow) {
    $staleZones.Add([pscustomobject]@{
      zone              = [string]$z.id
      status            = 'cant_tell'
      commits_after_doc = 0
      lag_days          = 0
      detail            = "can't tell (shallow clone)"
      living_docs       = $zoneDocFiles
    })
    continue
  }

  if ($zoneCodeFiles.Count -eq 0 -or $zoneDocFiles.Count -eq 0) { continue }

  $codeLog = Invoke-GitCapture (@('log', '-1', '--format=%H|%cI', '--') + $zoneCodeFiles) -AllowFailure
  $docLog = Invoke-GitCapture (@('log', '-1', '--format=%H|%cI', '--') + $zoneDocFiles) -AllowFailure
  if ($codeLog.ExitCode -ne 0 -or $codeLog.Lines.Count -eq 0 -or $docLog.ExitCode -ne 0 -or $docLog.Lines.Count -eq 0) {
    $staleZones.Add([pscustomobject]@{
      zone              = [string]$z.id
      status            = 'cant_tell'
      commits_after_doc = 0
      lag_days          = 0
      detail            = "can't tell (missing git history for code or docs)"
      living_docs       = $zoneDocFiles
    })
    continue
  }

  $codeParts = $codeLog.Lines[0].Split('|')
  $docParts = $docLog.Lines[0].Split('|')
  $codeSha = $codeParts[0].Trim()
  $docSha = $docParts[0].Trim()
  if ($codeSha -eq $docSha) { continue }

  $anc = Invoke-GitCapture @('merge-base', '--is-ancestor', $docSha, $codeSha) -AllowFailure
  if ($anc.ExitCode -ne 0) {
    $revAnc = Invoke-GitCapture @('merge-base', '--is-ancestor', $codeSha, $docSha) -AllowFailure
    if ($revAnc.ExitCode -ne 0) {
      $staleZones.Add([pscustomobject]@{
        zone              = [string]$z.id
        status            = 'cant_tell'
        commits_after_doc = 0
        lag_days          = 0
        detail            = "can't tell (divergent commit ancestry)"
        living_docs       = $zoneDocFiles
      })
    }
    continue
  }

  $countRes = Invoke-GitCapture (@('rev-list', '--count', "${docSha}..${codeSha}", '--') + $zoneCodeFiles) -AllowFailure
  $commitsAfter = if ($countRes.ExitCode -eq 0 -and $countRes.Lines.Count -gt 0) { [int]$countRes.Lines[0].Trim() } else { 0 }
  $codeDate = [DateTimeOffset]::Parse($codeParts[1].Trim())
  $docDate = [DateTimeOffset]::Parse($docParts[1].Trim())
  $lagDays = [Math]::Max(0, [int][Math]::Floor(($codeDate - $docDate).TotalDays))

  if ($commitsAfter -ge $churnThreshold -or ($commitsAfter -ge 1 -and $lagDays -ge $staleDaysThreshold)) {
    $staleZones.Add([pscustomobject]@{
      zone              = [string]$z.id
      status            = 'stale'
      commits_after_doc = $commitsAfter
      lag_days          = $lagDays
      detail            = "$commitsAfter code commit(s) after latest living_doc update ($lagDays day lag)"
      living_docs       = $zoneDocFiles
    })
  }
}

# 2. Unmapped code files under unmapped_code_roots.
$unmappedFiles = New-Object System.Collections.Generic.List[string]
$unmappedRoots = @($manifest.unmapped_code_roots | ForEach-Object { Normalize-RelPath ([string]$_) })
foreach ($tf in $trackedExisting) {
  if ($tf -match '(^|/)(bin|obj|target)/') { continue }
  $inRoot = $false
  foreach ($ur in $unmappedRoots) {
    if ($tf.StartsWith($ur, [StringComparison]::OrdinalIgnoreCase)) { $inRoot = $true; break }
  }
  if (-not $inRoot) { continue }
  $mapped = $false
  foreach ($z in $zones) {
    if (Test-AnyGlob $tf @($z.code_globs)) { $mapped = $true; break }
  }
  if (-not $mapped) { $unmappedFiles.Add($tf) }
}

# 3. Orphan docs, superseded active references, and orphan tooling scripts.
$sitemapRel = Normalize-RelPath ([string]$docCfg.sitemap_path)
$designsDirRel = Normalize-RelPath ([string]$docCfg.designs_dir)
$supersededDocs = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
if (Test-Path -LiteralPath (Join-Path $Root $sitemapRel) -PathType Leaf) {
  foreach ($line in [System.IO.File]::ReadAllLines((Join-Path $Root $sitemapRel))) {
    if ($line -match '^\|\s*\[[^\]]+\]\(([^)]+\.md)\)\s*\|\s*superseded\s*\|') {
      [void]$supersededDocs.Add((Normalize-RelPath (Join-Path $designsDirRel $Matches[1])))
    }
  }
}

$reachableDocs = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
$queue = New-Object System.Collections.Generic.Queue[string]
foreach ($entry in @($docCfg.root_entry_docs)) {
  $eRel = Normalize-RelPath ([string]$entry)
  if (Test-Path -LiteralPath (Join-Path $Root $eRel) -PathType Leaf) {
    if ($reachableDocs.Add($eRel)) { $queue.Enqueue($eRel) }
  }
}

$supersededRefs = New-Object System.Collections.Generic.List[string]
$supersededRefSeen = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
while ($queue.Count -gt 0) {
  $cur = $queue.Dequeue()
  $full = Join-Path $Root $cur
  $dir = Split-Path -Parent $full
  $clean = Strip-MarkdownCode ([System.IO.File]::ReadAllText($full))
  foreach ($m in [regex]::Matches($clean, '\[[^\]]+\]\(([^)#\s]+\.md)(?:#[^)]+)?\)')) {
    $href = $m.Groups[1].Value.Trim()
    if ($href -match '^(https?:|mailto:|file:|#)') { continue }
    $abs = [System.IO.Path]::GetFullPath((Join-Path $dir $href))
    if ($abs.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $abs -PathType Leaf)) {
      $relTarget = Normalize-RelPath ($abs.Substring($rootPrefix.Length))
      if ($supersededDocs.Contains($relTarget) -and ($cur -ine $sitemapRel) -and (-not $supersededDocs.Contains($cur))) {
        $pair = "$cur -> $relTarget"
        if ($supersededRefSeen.Add($pair)) {
          $supersededRefs.Add($pair)
        }
      }
      if ($reachableDocs.Add($relTarget)) {
        $queue.Enqueue($relTarget)
      }
    }
  }
}

$orphanDocs = New-Object System.Collections.Generic.List[string]
foreach ($md in @($trackedExisting | Where-Object { Test-AnyGlob $_ @($docCfg.scan_globs) })) {
  if ($supersededDocs.Contains($md)) { continue }
  if (-not $reachableDocs.Contains($md)) {
    $orphanDocs.Add($md)
  }
}

$orphanScripts = New-Object System.Collections.Generic.List[string]
$refFiles = @($trackedExisting | Where-Object {
  $_ -like '.github/workflows/*' -or
  $_ -like '.agents/hooks/*' -or
  $_ -eq '.agents/hooks.json' -or
  $_ -eq '.codex/hooks.json' -or
  $_ -eq '.claude/settings.json' -or
  $_ -like '.githooks/*' -or
  $_ -like 'docs/*.md' -or
  $_ -like 'docs/designs/*.md' -or
  $_ -eq 'README.md' -or
  $_ -eq 'AGENTS.md' -or
  $_ -eq 'scripts/tooling/README.md' -or
  $_ -eq 'scripts/tooling/garden-manifest.json' -or
  $_ -like 'scripts/tooling/*.ps1'
})
$refTextByFile = @{}
foreach ($rf in $refFiles) {
  $refTextByFile[$rf] = [System.IO.File]::ReadAllText((Join-Path $Root $rf))
}
foreach ($ps in @($trackedExisting | Where-Object { $_ -match '^scripts/tooling/[^/]+\.ps1$' })) {
  $baseName = [System.IO.Path]::GetFileName($ps)
  if ($baseName -eq 'verify.ps1') { continue }
  $isReferenced = $false
  foreach ($rf in $refFiles) {
    if ($rf -ieq $ps) { continue }
    if ($refTextByFile[$rf].IndexOf($baseName, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
      $isReferenced = $true
      break
    }
  }
  if (-not $isReferenced) {
    $orphanScripts.Add($ps)
  }
}

# 4. Skipped/ignored test debt & shortcut comments + 14-day exemption ledger.
$skippedTests = New-Object System.Collections.Generic.List[string]
$skipPattern = '(#\[\s*ignore(?:\s*=|\s*\(|\s*\])|\[(?:Fact|Theory)\s*\([^\]]*\bSkip\s*=|\b(?:it|test|describe)\.skip\s*\(|\bshortcut:)'
foreach ($sf in @($trackedExisting | Where-Object { $_ -match '^(server|crates|client)/.+\.(rs|cs)$' })) {
  $lines = [System.IO.File]::ReadAllLines((Join-Path $Root $sf))
  for ($i = 0; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -match $skipPattern) {
      $skippedTests.Add("${sf}:$($i + 1) | $($lines[$i].Trim())")
    }
  }
}

$recentExemptions = New-Object System.Collections.Generic.List[string]
$exLog = Invoke-GitCapture @('log', '--since=14 days ago', '--format=%h|%s%n%b%n===END===') -AllowFailure
if ($exLog.ExitCode -eq 0 -and $exLog.Lines.Count -gt 0) {
  $joined = ($exLog.Lines -join "`n") -split '===END==='
  foreach ($entry in $joined) {
    if ($entry -match '(?mi)^\s*(Garden-Exempt(?:-Request)?:\s*.+)$') {
      $firstLine = ($entry.Trim() -split "`n")[0]
      $parts = $firstLine -split '\|', 3
      $sha = if ($parts.Count -ge 1) { $parts[0].Trim() } else { '' }
      $subj = if ($parts.Count -ge 2) { $parts[1].Trim() } else { '' }
      $recentExemptions.Add("commit $sha ($subj): $($Matches[1].Trim())")
    }
  }
}
if (-not [string]::IsNullOrWhiteSpace($RecentMergedPrsJsonPath) -and (Test-Path -LiteralPath $RecentMergedPrsJsonPath -PathType Leaf)) {
  $prs = [System.IO.File]::ReadAllText($RecentMergedPrsJsonPath) | ConvertFrom-Json
  $cutoff = [DateTimeOffset]::UtcNow.AddDays(-14)
  foreach ($pr in @($prs)) {
    if ($null -eq $pr -or [string]::IsNullOrWhiteSpace([string]$pr.mergedAt)) { continue }
    $mergedAt = [DateTimeOffset]::Parse([string]$pr.mergedAt)
    if ($mergedAt -lt $cutoff) { continue }
    $lblNames = @($pr.labels | ForEach-Object { [string]$_.name })
    $hasApproved = $lblNames -contains ([string]$manifest.exemptions.approval_label)
    $bodyMatch = [regex]::Match([string]$pr.body, '(?mi)^\s*(Garden-Exempt(?:-Request)?:\s*.+)$')
    if ($hasApproved -or $bodyMatch.Success) {
      $detail = if ($bodyMatch.Success) { $bodyMatch.Groups[1].Value.Trim() } else { "label '$($manifest.exemptions.approval_label)'" }
      $recentExemptions.Add("PR #$($pr.number) ($($pr.title)): $detail")
    }
  }
}

# 5. UI baseline parity status.
$pwsh = (Get-Process -Id $PID).Path
$mockupOut = & $pwsh -NoProfile -File (Join-Path $PSScriptRoot 'test-mockup-parity.ps1') -Root $Root -ManifestPath $ManifestPath 2>&1
$mockupPassed = ($LASTEXITCODE -eq 0)
$mockupSummary = ($mockupOut | ForEach-Object { [string]$_ }) -join '; '

$actionableCount =
  @($staleZones | Where-Object { $_.status -eq 'stale' }).Count +
  $coverageGaps.Count +
  $unmappedFiles.Count +
  $orphanDocs.Count +
  $supersededRefs.Count +
  $orphanScripts.Count +
  $skippedTests.Count +
  $(if ($mockupPassed) { 0 } else { 1 })

$reportObj = [pscustomobject]@{
  generated_utc      = [DateTimeOffset]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
  shallow_clone      = $isShallow
  findings_count     = $actionableCount
  stale_zones        = $staleZones.ToArray()
  test_coverage_gaps = $coverageGaps.ToArray()
  unmapped_files     = $unmappedFiles.ToArray()
  orphan_docs        = $orphanDocs.ToArray()
  superseded_refs    = $supersededRefs.ToArray()
  orphan_scripts     = $orphanScripts.ToArray()
  skipped_tests      = $skippedTests.ToArray()
  recent_exemptions  = $recentExemptions.ToArray()
  ui_baseline_passed = $mockupPassed
  ui_baseline_detail = $mockupSummary
}

if (-not [string]::IsNullOrWhiteSpace($OutputJsonPath)) {
  $dir = Split-Path -Parent $OutputJsonPath
  if (-not [string]::IsNullOrWhiteSpace($dir) -and -not (Test-Path -LiteralPath $dir)) {
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
  }
  [System.IO.File]::WriteAllText($OutputJsonPath, ($reportObj | ConvertTo-Json -Depth 8), [System.Text.UTF8Encoding]::new($false))
}

$mdLines = New-Object System.Collections.Generic.List[string]
$mdLines.Add('<!-- printwork-garden-report -->')
$mdLines.Add("Automated report from ``scripts/tooling/audit-garden.ps1`` (UTC: $($reportObj.generated_utc)).")
$mdLines.Add('')
$mdLines.Add("## Summary")
$mdLines.Add("- Actionable findings: **$actionableCount**")
$mdLines.Add("- Shallow clone: ``$isShallow``")
$mdLines.Add("- UI baseline parity: ``$(if ($mockupPassed) { 'PASS' } else { 'FAIL' })`` ($mockupSummary)")
$mdLines.Add("- Recent 14-day exemptions: **$($recentExemptions.Count)**")
$mdLines.Add('')
$mdLines.Add([regex]::Unescape('## Ti\u1ebfn \u0111\u1ed9'))
$mdLines.Add([regex]::Unescape('- [ ] \u0110\u00e3 r\u00f5 y\u00eau c\u1ea7u'))
$mdLines.Add([regex]::Unescape('- [ ] \u0110\u00e3 l\u00e0m xong'))
$mdLines.Add([regex]::Unescape('- [ ] \u0110\u00e3 ki\u1ec3m v\u00e0 review'))
$mdLines.Add([regex]::Unescape('- [ ] \u0110\u00e3 l\u00ean main'))
$mdLines.Add([regex]::Unescape('- [ ] Owner nghi\u1ec7m thu'))
$mdLines.Add('')
$mdLines.Add([regex]::Unescape('## Vi\u1ec7c k\u1ef9 thu\u1eadt'))

if (-not $mockupPassed) {
  $mdLines.Add("- [ ] Fix UI baseline parity failure: $mockupSummary")
}
foreach ($sz in $staleZones) {
  if ($sz.status -eq 'stale') {
    $mdLines.Add("- [ ] Review stale zone ``$($sz.zone)``: $($sz.detail) -> docs: ``$($sz.living_docs -join ', ')``")
  } else {
    $mdLines.Add("- [ ] Note (cannot verify git ancestry) for zone ``$($sz.zone)``: $($sz.detail)")
  }
}
foreach ($cg in $coverageGaps) {
  $mdLines.Add("- [ ] Add test coverage for zone ``$($cg.zone)`` ($($cg.code_files) code files, $($cg.test_cases) test cases)")
}
foreach ($uf in $unmappedFiles) {
  $mdLines.Add("- [ ] Map unmapped code file ``$uf`` into ``scripts/tooling/garden-manifest.json``")
}
foreach ($od in $orphanDocs) {
  $mdLines.Add("- [ ] Link or prune orphan doc ``$od``")
}
foreach ($sr in $supersededRefs) {
  $mdLines.Add("- [ ] Update active link to superseded spec: ``$sr``")
}
foreach ($os in $orphanScripts) {
  $mdLines.Add("- [ ] Document, wire, or prune orphan tooling script ``$os``")
}
foreach ($st in $skippedTests) {
  $mdLines.Add("- [ ] Resolve skipped/debt marker: ``$st``")
}
if ($actionableCount -eq 0) {
  $mdLines.Add('- [x] Garden is clean (0 actionable findings).')
}
if ($recentExemptions.Count -gt 0) {
  $mdLines.Add('')
  $mdLines.Add('## Recent Exemptions (14 days)')
  foreach ($re in $recentExemptions) {
    $mdLines.Add("- $re")
  }
}

$mdText = $mdLines -join "`n"
if (-not [string]::IsNullOrWhiteSpace($OutputMarkdownPath)) {
  $dir = Split-Path -Parent $OutputMarkdownPath
  if (-not [string]::IsNullOrWhiteSpace($dir) -and -not (Test-Path -LiteralPath $dir)) {
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
  }
  [System.IO.File]::WriteAllText($OutputMarkdownPath, $mdText, [System.Text.UTF8Encoding]::new($false))
}

Write-Output "PASS audit-garden (findings=$actionableCount, stale=$(@($staleZones | Where-Object { $_.status -eq 'stale' }).Count), orphans=$($orphanDocs.Count + $orphanScripts.Count), skipped=$($skippedTests.Count))"
exit 0
