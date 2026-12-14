param(
  [string]$Root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path,
  [string]$ManifestPath = '',
  [string]$BaseRef = '',
  [string]$HeadRef = '',
  [string]$PrBody = '',
  [string]$PrBodyFile = '',
  [string]$PrLabels = '',
  [string]$OutputJsonPath = '',
  [switch]$SkipDiffCheck
)

$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path -LiteralPath $Root).Path

if ([string]::IsNullOrWhiteSpace($PrBody) -and -not [string]::IsNullOrWhiteSpace($PrBodyFile)) {
  if (Test-Path -LiteralPath $PrBodyFile -PathType Leaf) {
    $PrBody = [System.IO.File]::ReadAllText($PrBodyFile)
  }
}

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
    if ($ch -eq '*') {
      [void]$sb.Append('[^/]*')
    } elseif ($ch -eq '?') {
      [void]$sb.Append('[^/]')
    } else {
      [void]$sb.Append([regex]::Escape([string]$ch))
    }
    $i++
  }
  [void]$sb.Append('$')
  return $sb.ToString()
}

$script:GlobRegexCache = @{}
function Test-GardenGlob([string]$RelPath, [string]$Glob) {
  $p = Normalize-RelPath $RelPath
  if (-not $script:GlobRegexCache.ContainsKey($Glob)) {
    $script:GlobRegexCache[$Glob] = Convert-GlobToRegex $Glob
  }
  return ($p -imatch $script:GlobRegexCache[$Glob])
}

function Test-AnyGlob([string]$RelPath, [object[]]$Globs) {
  foreach ($g in @($Globs)) {
    if ([string]::IsNullOrWhiteSpace([string]$g)) { continue }
    if (Test-GardenGlob $RelPath ([string]$g)) { return $true }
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
  $noInline = [regex]::Replace($noFences, '`[^`\r\n]+`', '')
  return $noInline
}

function Get-RustTestModuleRanges([string[]]$Lines) {
  $ranges = New-Object System.Collections.Generic.List[object]
  $i = 0
  while ($i -lt $Lines.Count) {
    if ($Lines[$i] -match '#\[\s*cfg\s*\(\s*test\s*\)\s*\]') {
      $attrStart = $i + 1
      $j = $i
      $foundMod = $false
      $braceDepth = 0
      $enteredBlock = $false
      while ($j -lt $Lines.Count) {
        $ln = $Lines[$j]
        if (-not $foundMod) {
          if ($ln -match '\bmod\s+[A-Za-z_][A-Za-z0-9_]*') {
            $foundMod = $true
          } elseif ($j -gt $i -and $ln.Trim() -ne '' -and $ln -notmatch '^\s*#\[') {
            # Not a #[cfg(test)] mod block (e.g. #[cfg(test)] use foo;).
            break
          }
        }
        if ($foundMod) {
          $opens = ([regex]::Matches($ln, '\{')).Count
          $closes = ([regex]::Matches($ln, '\}')).Count
          if ($opens -gt 0) { $enteredBlock = $true }
          $braceDepth += ($opens - $closes)
          if ($enteredBlock -and $braceDepth -le 0) {
            $ranges.Add([pscustomobject]@{ Start = $attrStart; End = ($j + 1) })
            $i = $j
            break
          }
          if (-not $enteredBlock -and $ln -match ';') {
            # External module declaration `#[cfg(test)] mod tests;`
            $ranges.Add([pscustomobject]@{ Start = $attrStart; End = ($j + 1) })
            $i = $j
            break
          }
        }
        $j++
      }
    }
    $i++
  }
  return $ranges.ToArray()
}

function Test-RustInlineTestChanged([string]$RelPath, [string]$EffectiveBase, [string]$HeadRefArg, [bool]$IsUntracked) {
  $full = Join-Path $Root $RelPath
  $content = if ([string]::IsNullOrWhiteSpace($HeadRefArg)) {
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { @() } else { [System.IO.File]::ReadAllLines($full) }
  } else {
    $show = Invoke-GitCapture @('show', "${HeadRefArg}:${RelPath}") -AllowFailure
    if ($show.ExitCode -ne 0) { @() } else { $show.Lines }
  }
  if ($content.Count -eq 0) { return $false }

  if ($IsUntracked) {
    foreach ($ln in $content) {
      if ($ln -match '#\[\s*(?:tokio::)?test\b') { return $true }
    }
    return $false
  }

  $testRanges = @(Get-RustTestModuleRanges $content)

  $diffArgs = @('diff', '--no-renames', '-U0')
  if (-not [string]::IsNullOrWhiteSpace($HeadRefArg)) {
    $diffArgs += @($EffectiveBase, $HeadRefArg)
  } else {
    $diffArgs += @($EffectiveBase)
  }
  $diffArgs += @('--', $RelPath)
  $diff = Invoke-GitCapture $diffArgs -AllowFailure
  if ($diff.ExitCode -ne 0) { return $false }

  foreach ($line in $diff.Lines) {
    if ($line -match '^\+.*#\[\s*(?:tokio::)?test\b') {
      return $true
    }
    if ($testRanges.Count -gt 0 -and $line -match '^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@') {
      $startLine = [int]$Matches[1]
      $span = if ([string]::IsNullOrWhiteSpace($Matches[2])) { 1 } else { [int]$Matches[2] }
      $endLine = if ($span -le 0) { $startLine } else { $startLine + $span - 1 }
      foreach ($r in $testRanges) {
        if ($endLine -ge $r.Start -and $startLine -le $r.End) {
          return $true
        }
      }
    }
  }
  return $false
}

function Get-SkipMarkerDelta([string[]]$Paths, [string]$EffectiveBase, [string]$HeadRefArg, [System.Collections.Generic.HashSet[string]]$UntrackedSet) {
  $skipRegex = '(#\[\s*ignore(?:\s*=|\s*\(|\s*\])|\[(?:Fact|Theory)\s*\([^\]]*\bSkip\s*=|\b(?:it|test|describe)\.skip\s*\()'
  $added = 0
  $removed = 0
  foreach ($rel in @($Paths)) {
    if ($rel -notmatch '\.(rs|cs|ts|tsx|js|jsx)$') { continue }
    if ([string]::IsNullOrWhiteSpace($HeadRefArg) -and $UntrackedSet.Contains($rel)) {
      $full = Join-Path $Root $rel
      if (Test-Path -LiteralPath $full -PathType Leaf) {
        foreach ($ln in [System.IO.File]::ReadAllLines($full)) {
          if ($ln -match $skipRegex) { $added++ }
        }
      }
      continue
    }
    $diffArgs = @('diff', '--no-renames', '-U0')
    if (-not [string]::IsNullOrWhiteSpace($HeadRefArg)) {
      $diffArgs += @($EffectiveBase, $HeadRefArg)
    } else {
      $diffArgs += @($EffectiveBase)
    }
    $diffArgs += @('--', $rel)
    $diff = Invoke-GitCapture $diffArgs -AllowFailure
    if ($diff.ExitCode -ne 0) { continue }
    foreach ($line in $diff.Lines) {
      if ($line.StartsWith('+++') -or $line.StartsWith('---')) { continue }
      if ($line.StartsWith('+') -and ($line.Substring(1) -match $skipRegex)) {
        $added++
      } elseif ($line.StartsWith('-') -and ($line.Substring(1) -match $skipRegex)) {
        $removed++
      }
    }
  }
  return ($added - $removed)
}

function Get-ManifestWithoutBaselinesJson([string]$JsonText) {
  $obj = $JsonText | ConvertFrom-Json
  $clean = [ordered]@{}
  foreach ($prop in ($obj.PSObject.Properties | Sort-Object Name)) {
    if ($prop.Name -eq 'ui_baselines') { continue }
    $clean[$prop.Name] = $prop.Value
  }
  return ($clean | ConvertTo-Json -Compress -Depth 12)
}

if ([string]::IsNullOrWhiteSpace($ManifestPath)) {
  $ManifestPath = Join-Path $Root 'scripts/tooling/garden-manifest.json'
}
if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
  throw "CI Garden check failed: missing manifest '$ManifestPath'."
}

$manifestRawText = [System.IO.File]::ReadAllText($ManifestPath)
$manifest = $manifestRawText | ConvertFrom-Json
if ([int]$manifest.schema_version -ne 1) {
  throw "CI Garden check failed: unsupported schema_version '$($manifest.schema_version)'."
}

$zones = @($manifest.zones)
$uiBaselines = @($manifest.ui_baselines)
if ($zones.Count -eq 0) { throw 'CI Garden check failed: manifest defines no zones.' }
if ($uiBaselines.Count -eq 0) { throw 'CI Garden check failed: manifest defines no ui_baselines.' }

$hardErrors = New-Object System.Collections.Generic.List[string]
$holdRequests = New-Object System.Collections.Generic.List[object]
$autoExemptions = New-Object System.Collections.Generic.List[string]
$approvedExemptions = New-Object System.Collections.Generic.List[string]

# 1. Validate manifest paths and unique IDs.
$seenZoneIds = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
foreach ($z in $zones) {
  $zid = [string]$z.id
  if ([string]::IsNullOrWhiteSpace($zid) -or -not $seenZoneIds.Add($zid)) {
    $hardErrors.Add("Manifest has missing or duplicate zone id '$zid'.")
  }
  foreach ($doc in @($z.living_docs)) {
    $rel = Normalize-RelPath ([string]$doc)
    if (-not (Test-Path -LiteralPath (Join-Path $Root $rel) -PathType Leaf)) {
      $hardErrors.Add("Manifest zone '$zid' references missing living_doc '$rel'.")
    }
  }
}

$seenBaselineIds = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
foreach ($b in $uiBaselines) {
  $bid = [string]$b.id
  if ([string]::IsNullOrWhiteSpace($bid) -or -not $seenBaselineIds.Add($bid)) {
    $hardErrors.Add("Manifest has missing or duplicate ui_baseline id '$bid'.")
  }
  foreach ($prop in @('file', 'spec_ref')) {
    $rel = Normalize-RelPath ([string]$b.$prop)
    if ([string]::IsNullOrWhiteSpace($rel) -or -not (Test-Path -LiteralPath (Join-Path $Root $rel) -PathType Leaf)) {
      $hardErrors.Add("Manifest ui_baseline '$bid' references missing $prop '$rel'.")
    }
  }
}

# 2. Validate SITEMAP.md parity and relative doc links.
$docCfg = $manifest.doc_integrity
$sitemapRel = Normalize-RelPath ([string]$docCfg.sitemap_path)
$sitemapFull = Join-Path $Root $sitemapRel
$supersededDocs = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
$sitemapFiles = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
$validStatuses = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
foreach ($st in @($docCfg.valid_sitemap_statuses)) { [void]$validStatuses.Add([string]$st) }

if (-not (Test-Path -LiteralPath $sitemapFull -PathType Leaf)) {
  $hardErrors.Add("Doc integrity failed: missing SITEMAP file '$sitemapRel'.")
} else {
  $designsDirRel = Normalize-RelPath ([string]$docCfg.designs_dir)
  $sitemapLines = [System.IO.File]::ReadAllLines($sitemapFull)
  foreach ($line in $sitemapLines) {
    if ($line -match '^\|\s*\[[^\]]+\]\(([^)]+\.md)\)\s*\|\s*([^|\s]+)\s*\|') {
      $entryFile = Normalize-RelPath $Matches[1]
      $entryStatus = $Matches[2].Trim()
      $entryRel = Normalize-RelPath (Join-Path $designsDirRel $entryFile)
      [void]$sitemapFiles.Add($entryRel)
      if (-not $validStatuses.Contains($entryStatus)) {
        $hardErrors.Add("SITEMAP '$sitemapRel' has invalid status '$entryStatus' for '$entryFile'.")
      }
      if (-not (Test-Path -LiteralPath (Join-Path $Root $entryRel) -PathType Leaf)) {
        $hardErrors.Add("SITEMAP '$sitemapRel' references missing design file '$entryRel'.")
      }
      if ($entryStatus -ieq 'superseded') {
        [void]$supersededDocs.Add($entryRel)
      }
    }
  }

  $designsDirFull = Join-Path $Root $designsDirRel
  if (Test-Path -LiteralPath $designsDirFull -PathType Container) {
    foreach ($f in @(Get-ChildItem -LiteralPath $designsDirFull -Filter '*.md' -File)) {
      $rel = Normalize-RelPath (Join-Path $designsDirRel $f.Name)
      if ($rel -ieq $sitemapRel) { continue }
      if (-not $sitemapFiles.Contains($rel)) {
        $hardErrors.Add("Design file '$rel' is not registered in '$sitemapRel'.")
      }
    }
  }
}

$docsToScan = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
foreach ($sf in @($docCfg.scan_files)) {
  $rel = Normalize-RelPath ([string]$sf)
  if (Test-Path -LiteralPath (Join-Path $Root $rel) -PathType Leaf) {
    [void]$docsToScan.Add($rel)
  }
}
$allTrackedMd = Invoke-GitCapture @('ls-files', '*.md') -AllowFailure
$allUntrackedMd = Invoke-GitCapture @('ls-files', '--others', '--exclude-standard', '*.md') -AllowFailure
foreach ($mdRelRaw in @($allTrackedMd.Lines) + @($allUntrackedMd.Lines)) {
  $mdRel = Normalize-RelPath $mdRelRaw
  if ([string]::IsNullOrWhiteSpace($mdRel)) { continue }
  if (Test-AnyGlob $mdRel @($docCfg.scan_globs)) {
    if (Test-Path -LiteralPath (Join-Path $Root $mdRel) -PathType Leaf) {
      [void]$docsToScan.Add($mdRel)
    }
  }
}

foreach ($mdRel in $docsToScan) {
  if ($supersededDocs.Contains($mdRel)) { continue }
  $full = Join-Path $Root $mdRel
  $dir = Split-Path -Parent $full
  $rawText = [System.IO.File]::ReadAllText($full)
  $cleanText = Strip-MarkdownCode $rawText
  foreach ($m in [regex]::Matches($cleanText, '\[[^\]]+\]\(([^)#\s]+)(?:#[^)]+)?\)')) {
    $href = $m.Groups[1].Value.Trim()
    if ($href -match '^(https?:|mailto:|file:|conversation:|#)') { continue }
    $target = [System.IO.Path]::GetFullPath((Join-Path $dir $href))
    if (-not (Test-Path -LiteralPath $target)) {
      $hardErrors.Add("Broken relative link in '$mdRel': '$href'.")
    }
  }
}

# 3. Check unmapped code files across unmapped_code_roots.
$unmappedRoots = @($manifest.unmapped_code_roots | ForEach-Object { Normalize-RelPath ([string]$_) })
$trackedAll = Invoke-GitCapture @('ls-files') -AllowFailure
$untrackedAll = Invoke-GitCapture @('ls-files', '--others', '--exclude-standard') -AllowFailure
$untrackedSet = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
foreach ($uRaw in $untrackedAll.Lines) {
  $uNorm = Normalize-RelPath $uRaw
  if (-not [string]::IsNullOrWhiteSpace($uNorm)) { [void]$untrackedSet.Add($uNorm) }
}

$candidateFiles = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
foreach ($fRaw in @($trackedAll.Lines) + @($untrackedAll.Lines)) {
  $f = Normalize-RelPath $fRaw
  if ([string]::IsNullOrWhiteSpace($f)) { continue }
  if ($f -match '(^|/)(bin|obj|target)/') { continue }
  if (-not (Test-Path -LiteralPath (Join-Path $Root $f) -PathType Leaf)) { continue }
  foreach ($ur in $unmappedRoots) {
    if ($f.StartsWith($ur, [StringComparison]::OrdinalIgnoreCase)) {
      [void]$candidateFiles.Add($f)
      break
    }
  }
}
foreach ($cf in $candidateFiles) {
  $matched = $false
  foreach ($z in $zones) {
    if (Test-AnyGlob $cf @($z.code_globs)) {
      $matched = $true
      break
    }
  }
  if (-not $matched) {
    $hardErrors.Add("Unmapped code file '$cf': assign it to a zone in scripts/tooling/garden-manifest.json.")
  }
}

# 4. Diff-based checks (baseline-to-spec coupling, zone contract sync, anti-weakening).
$changedFiles = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
$addedOrDeletedFiles = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
$fileLineChurn = @{}
$effectiveBase = ''

if (-not $SkipDiffCheck) {
  if (-not [string]::IsNullOrWhiteSpace($HeadRef)) {
    if ([string]::IsNullOrWhiteSpace($BaseRef)) {
      throw 'CI Garden check failed: -BaseRef is required when -HeadRef is provided.'
    }
    $mb = Invoke-GitCapture @('merge-base', $BaseRef, $HeadRef) -AllowFailure
    $effectiveBase = if ($mb.ExitCode -eq 0 -and $mb.Lines.Count -gt 0) { $mb.Lines[0].Trim() } else { $BaseRef }
  } else {
    if (-not [string]::IsNullOrWhiteSpace($BaseRef)) {
      $mb = Invoke-GitCapture @('merge-base', $BaseRef, 'HEAD') -AllowFailure
      $effectiveBase = if ($mb.ExitCode -eq 0 -and $mb.Lines.Count -gt 0) { $mb.Lines[0].Trim() } else { $BaseRef }
    } else {
      $originMain = Invoke-GitCapture @('rev-parse', '--verify', 'origin/main') -AllowFailure
      if ($originMain.ExitCode -eq 0) {
        $mb = Invoke-GitCapture @('merge-base', 'origin/main', 'HEAD') -AllowFailure
        $effectiveBase = if ($mb.ExitCode -eq 0 -and $mb.Lines.Count -gt 0) { $mb.Lines[0].Trim() } else { 'HEAD' }
      } else {
        $effectiveBase = 'HEAD'
      }
    }
  }

  $nameStatusArgs = if ([string]::IsNullOrWhiteSpace($HeadRef)) {
    @('diff', '--no-renames', '--name-status', $effectiveBase)
  } else {
    @('diff', '--no-renames', '--name-status', $effectiveBase, $HeadRef)
  }
  $nsRes = Invoke-GitCapture $nameStatusArgs -AllowFailure
  foreach ($line in $nsRes.Lines) {
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    $parts = $line -split "`t"
    if ($parts.Count -lt 2) { continue }
    $st = $parts[0].Trim()
    $p = Normalize-RelPath $parts[1]
    [void]$changedFiles.Add($p)
    if ($st -eq 'A' -or $st -eq 'D') {
      [void]$addedOrDeletedFiles.Add($p)
    }
  }

  $numstatArgs = if ([string]::IsNullOrWhiteSpace($HeadRef)) {
    @('diff', '--no-renames', '--numstat', $effectiveBase)
  } else {
    @('diff', '--no-renames', '--numstat', $effectiveBase, $HeadRef)
  }
  $numRes = Invoke-GitCapture $numstatArgs -AllowFailure
  foreach ($line in $numRes.Lines) {
    if ($line -match '^(\d+|-)\t(\d+|-)\t(.+)$') {
      $addN = if ($Matches[1] -eq '-') { 100 } else { [int]$Matches[1] }
      $delN = if ($Matches[2] -eq '-') { 100 } else { [int]$Matches[2] }
      $p = Normalize-RelPath $Matches[3]
      $fileLineChurn[$p] = $addN + $delN
    }
  }

  if ([string]::IsNullOrWhiteSpace($HeadRef)) {
    foreach ($u in $untrackedSet) {
      $uFull = Join-Path $Root $u
      if (-not (Test-Path -LiteralPath $uFull -PathType Leaf)) { continue }
      [void]$changedFiles.Add($u)
      [void]$addedOrDeletedFiles.Add($u)
      $fileLineChurn[$u] = @([System.IO.File]::ReadAllLines($uFull)).Count
    }
  }

  if ($changedFiles.Count -gt 0) {
    $manifestOnlyUiBaselinesChanged = $false

    # 4a. UI baseline changes must update their spec_ref in the same PR.
    if ($changedFiles.Contains('scripts/tooling/garden-manifest.json')) {
      $oldShow = Invoke-GitCapture @('show', "${effectiveBase}:scripts/tooling/garden-manifest.json") -AllowFailure
      if ($oldShow.ExitCode -eq 0 -and $oldShow.Lines.Count -gt 0) {
        $oldRawText = $oldShow.Lines -join "`n"
        $oldManifest = $oldRawText | ConvertFrom-Json
        $newMap = @{}
        foreach ($nb in $uiBaselines) {
          $newMap[[string]$nb.id] = ($nb | ConvertTo-Json -Compress -Depth 6)
        }
        foreach ($ob in @($oldManifest.ui_baselines)) {
          $oid = [string]$ob.id
          $oldSig = ($ob | ConvertTo-Json -Compress -Depth 6)
          $changedOrRemoved = (-not $newMap.ContainsKey($oid)) -or ($newMap[$oid] -ne $oldSig)
          if ($changedOrRemoved) {
            $oldSpec = Normalize-RelPath ([string]$ob.spec_ref)
            $newSpec = ''
            if ($newMap.ContainsKey($oid)) {
              $nbObj = @($uiBaselines | Where-Object { [string]$_.id -eq $oid }) | Select-Object -First 1
              $newSpec = Normalize-RelPath ([string]$nbObj.spec_ref)
            }
            $specUpdated = $changedFiles.Contains($oldSpec) -or (-not [string]::IsNullOrWhiteSpace($newSpec) -and $changedFiles.Contains($newSpec))
            if (-not $specUpdated) {
              $hardErrors.Add("UI baseline '$oid' was modified or removed without updating its spec '$oldSpec' in the same PR.")
            }
          }
        }

        $oldCore = Get-ManifestWithoutBaselinesJson $oldRawText
        $newCore = Get-ManifestWithoutBaselinesJson $manifestRawText
        if ($oldCore -eq $newCore) {
          $manifestOnlyUiBaselinesChanged = $true
        }
      }
    }

    # Gather exemption signals from PR body, commit messages in range, and local env var.
    $signalSources = New-Object System.Collections.Generic.List[string]
    if (-not [string]::IsNullOrWhiteSpace($PrBody)) { $signalSources.Add($PrBody) }
    $logRange = if ([string]::IsNullOrWhiteSpace($HeadRef)) { "${effectiveBase}..HEAD" } else { "${effectiveBase}..${HeadRef}" }
    $commitLog = Invoke-GitCapture @('log', '--format=%B', $logRange) -AllowFailure
    if ($commitLog.ExitCode -eq 0 -and $commitLog.Lines.Count -gt 0) {
      $signalSources.Add(($commitLog.Lines -join "`n"))
    }
    if ([string]::IsNullOrWhiteSpace($HeadRef) -and -not [string]::IsNullOrWhiteSpace($env:PRINTWORK_GARDEN_EXEMPT)) {
      $signalSources.Add($env:PRINTWORK_GARDEN_EXEMPT)
    }
    $combinedSignals = ($signalSources -join "`n")

    $autoReasons = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
    foreach ($ar in @($manifest.exemptions.auto_reasons)) { [void]$autoReasons.Add([string]$ar) }

    $hasValidAutoExempt = $false
    $autoExemptReason = ''
    foreach ($m in [regex]::Matches($combinedSignals, '(?mi)^\s*Garden-Exempt:\s*([a-z0-9-]+)\s*\|\s*(.+)$')) {
      $candidateReason = $m.Groups[1].Value.Trim()
      $candidateDetail = $m.Groups[2].Value.Trim()
      if ($autoReasons.Contains($candidateReason) -and $candidateDetail.Length -ge 10) {
        $hasValidAutoExempt = $true
        $autoExemptReason = "$candidateReason ($candidateDetail)"
        break
      }
    }

    $hasValidExemptRequest = $false
    $exemptRequestDetail = ''
    foreach ($m in [regex]::Matches($combinedSignals, '(?mi)^\s*Garden-Exempt-Request:\s*(.+)$')) {
      $reqText = $m.Groups[1].Value.Trim()
      if ($reqText.Length -ge 10) {
        $hasValidExemptRequest = $true
        $exemptRequestDetail = $reqText
        break
      }
    }

    $labelSet = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
    foreach ($lbl in ($PrLabels -split ',')) {
      $t = $lbl.Trim()
      if (-not [string]::IsNullOrWhiteSpace($t)) { [void]$labelSet.Add($t) }
    }
    $approvalLabel = [string]$manifest.exemptions.approval_label
    $hasOwnerApproval = $labelSet.Contains($approvalLabel)

    $defaultMaxLines = [int]$manifest.defaults.max_auto_exempt_lines
    $allowAddDel = [bool]$manifest.defaults.allow_auto_exempt_file_add_delete
    $anyLivingDocUpdated = $false

    # 4b. Zone contract sync checks.
    foreach ($z in $zones) {
      $zoneCodeChanged = New-Object System.Collections.Generic.List[string]
      $zoneDocChanged = New-Object System.Collections.Generic.List[string]
      $zoneTestChanged = New-Object System.Collections.Generic.List[string]
      $touchesHighImpact = $false
      $hasAddOrDel = $false
      $codeLines = 0

      foreach ($cf in $changedFiles) {
        $isCode = Test-AnyGlob $cf @($z.code_globs)
        $isDoc = Test-AnyGlob $cf @($z.living_docs)
        $isReqTest = Test-AnyGlob $cf @($z.required_tests)
        $isHighImpact = Test-AnyGlob $cf @($z.high_impact_globs)
        $isPureTestOnly = $isReqTest -and ($cf -match '(^|/)tests/|\.tests\.ps1$|^scripts/tooling/test-') -and (-not $isHighImpact)

        # Updating only ui_baselines inside garden-manifest.json is governed by 4a (spec_ref coupling), not ci-tooling churn.
        if (([string]$z.id -eq 'ci-tooling') -and ($cf -ieq 'scripts/tooling/garden-manifest.json') -and $manifestOnlyUiBaselinesChanged) {
          $isCode = $false
        }

        if ($isDoc) {
          $zoneDocChanged.Add($cf)
          $anyLivingDocUpdated = $true
        }
        if ($isReqTest) {
          if ($cf -match '^(server/src|crates/[^/]+/src)/.+\.rs$') {
            $isUntracked = [string]::IsNullOrWhiteSpace($HeadRef) -and $untrackedSet.Contains($cf)
            if (Test-RustInlineTestChanged $cf $effectiveBase $HeadRef $isUntracked) {
              $zoneTestChanged.Add($cf)
            }
          } else {
            $zoneTestChanged.Add($cf)
          }
        }
        if ($isCode -and -not $isPureTestOnly) {
          $zoneCodeChanged.Add($cf)
          if ($isHighImpact) {
            $touchesHighImpact = $true
          }
          if ($addedOrDeletedFiles.Contains($cf)) {
            $hasAddOrDel = $true
          }
          if ($fileLineChurn.ContainsKey($cf)) {
            $codeLines += [int]$fileLineChurn[$cf]
          }
        }
      }

      if ($zoneCodeChanged.Count -eq 0) { continue }

      $missing = New-Object System.Collections.Generic.List[string]
      if ($zoneDocChanged.Count -eq 0) { $missing.Add('living_docs') }
      if ($zoneTestChanged.Count -eq 0) { $missing.Add('required_tests') }

      if ($missing.Count -eq 0) { continue }

      if ($hasOwnerApproval) {
        $approvedExemptions.Add("$($z.id) (owner label '$approvalLabel')")
        continue
      }

      $maxLines = if ($z.PSObject.Properties['max_auto_exempt_lines'] -and $null -ne $z.max_auto_exempt_lines) {
        [int]$z.max_auto_exempt_lines
      } else {
        $defaultMaxLines
      }

      $eligibleForAuto = (-not $touchesHighImpact) -and ($allowAddDel -or -not $hasAddOrDel) -and ($codeLines -le $maxLines)
      if ($hasValidAutoExempt -and $eligibleForAuto) {
        $autoExemptions.Add("$($z.id): $autoExemptReason ($codeLines lines)")
        continue
      }

      $missingText = ($missing -join ' and ')
      $docHint = (@($z.living_docs) -join ', ')
      $testHint = (@($z.required_tests) -join ', ')
      $reasonFlags = New-Object System.Collections.Generic.List[string]
      if ($touchesHighImpact) { $reasonFlags.Add('touches high_impact_globs') }
      if ($hasAddOrDel) { $reasonFlags.Add('adds/deletes source files') }
      if ($codeLines -gt $maxLines) { $reasonFlags.Add("$codeLines changed lines > $maxLines limit") }
      $thresholdNote = if ($reasonFlags.Count -gt 0) { "Auto-exemption disallowed (" + ($reasonFlags -join '; ') + ")." } else { "Provide 'Garden-Exempt: <refactor-only|internal-bugfix|formatting-only> | <reason>' if truly internal." }

      if ($hasValidExemptRequest) {
        $holdRequests.Add([pscustomobject]@{
          zone           = [string]$z.id
          missing        = $missing.ToArray()
          changed_code   = $zoneCodeChanged.ToArray()
          living_docs    = @($z.living_docs)
          required_tests = @($z.required_tests)
          changed_lines  = $codeLines
          high_impact    = $touchesHighImpact
          add_or_delete  = $hasAddOrDel
          request_reason = $exemptRequestDetail
        })
      } else {
        $hardErrors.Add("Zone '$($z.id)' changed code ($($zoneCodeChanged -join ', ')) without updating $missingText. Expected docs: [$docHint]. Expected tests: [$testHint]. $thresholdNote")
      }
    }

    # 4c. Anti-weakening guard (net added skipped/ignored tests).
    $netSkipDelta = Get-SkipMarkerDelta @($changedFiles) $effectiveBase $HeadRef $untrackedSet
    if ($netSkipDelta -gt 0 -and -not $anyLivingDocUpdated -and -not $hasOwnerApproval) {
      $hardErrors.Add("Anti-weakening guard: diff adds $netSkipDelta skipped/ignored test marker(s) without updating a living_doc or obtaining label '$approvalLabel'.")
    }
  }
}

$action = 'pass'
if ($hardErrors.Count -gt 0) {
  $action = 'block'
} elseif ($holdRequests.Count -gt 0) {
  $action = 'require_hold'
}

$resultObj = [pscustomobject]@{
  action              = $action
  base_ref            = $effectiveBase
  changed_files_count = $changedFiles.Count
  hard_errors         = $hardErrors.ToArray()
  hold_requests       = $holdRequests.ToArray()
  auto_exemptions     = $autoExemptions.ToArray()
  approved_exemptions = $approvedExemptions.ToArray()
}

if (-not [string]::IsNullOrWhiteSpace($OutputJsonPath)) {
  $outDir = Split-Path -Parent $OutputJsonPath
  if (-not [string]::IsNullOrWhiteSpace($outDir) -and -not (Test-Path -LiteralPath $outDir)) {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
  }
  [System.IO.File]::WriteAllText($OutputJsonPath, ($resultObj | ConvertTo-Json -Depth 8), [System.Text.UTF8Encoding]::new($false))
}

foreach ($ae in $autoExemptions) {
  Write-Output "INFO test-garden-sync auto-exemption accepted: $ae"
}
foreach ($oe in $approvedExemptions) {
  Write-Output "INFO test-garden-sync owner-approved exemption: $oe"
}

if ($action -eq 'block') {
  foreach ($err in $hardErrors) {
    Write-Error $err -ErrorAction Continue
  }
  exit 1
}

if ($action -eq 'require_hold') {
  foreach ($hr in $holdRequests) {
    Write-Error ("Zone '$($hr.zone)' requested over-threshold exemption ('$($hr.request_reason)') while missing $($hr.missing -join ' and '). Owner review required (apply label '$($manifest.exemptions.hold_label)' until owner adds '$($manifest.exemptions.approval_label)' or updates docs/tests).") -ErrorAction Continue
  }
  exit 2
}

Write-Output "PASS test-garden-sync (zones=$($zones.Count), baselines=$($uiBaselines.Count), changed=$($changedFiles.Count))"
exit 0
