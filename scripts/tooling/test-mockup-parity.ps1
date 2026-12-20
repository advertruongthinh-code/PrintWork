param(
  [string]$Root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path,
  [string]$ManifestPath = ''
)

$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path -LiteralPath $Root).Path

if ([string]::IsNullOrWhiteSpace($ManifestPath)) {
  $ManifestPath = Join-Path $Root 'scripts/tooling/ui-baselines.json'
}
if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
  throw "Mockup parity check failed: missing manifest '$ManifestPath'."
}

$manifest = [System.IO.File]::ReadAllText($ManifestPath) | ConvertFrom-Json
$baselines = @($manifest.ui_baselines)
if ($baselines.Count -eq 0) {
  throw "Mockup parity check failed: manifest '$ManifestPath' defines no ui_baselines."
}

$fileCache = @{}
function Read-RepoText([string]$RelPath) {
  if ($fileCache.ContainsKey($RelPath)) {
    return $fileCache[$RelPath]
  }
  $full = Join-Path $Root $RelPath
  if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
    throw "Mockup parity check failed: missing required file '$RelPath'."
  }
  $text = [System.IO.File]::ReadAllText($full)
  $fileCache[$RelPath] = $text
  return $text
}

function Format-Violation([object]$Rule, [string]$Detail) {
  $hint = "If this UI change was intentionally approved by the owner, update baseline '$($Rule.id)' in scripts/tooling/ui-baselines.json AND its spec '$($Rule.spec_ref)' in the same PR."
  return "Mockup parity violation [$($Rule.id)]: $Detail. $hint"
}

function Assert-AllBrushesFrozen([object]$Rule, [string]$Text) {
  $brushMatches = [regex]::Matches($Text, '<SolidColorBrush(?=\s|>)[^>]*>')
  if ($brushMatches.Count -eq 0) {
    throw (Format-Violation $Rule "'$($Rule.file)' contains no <SolidColorBrush> definitions")
  }
  foreach ($m in $brushMatches) {
    if ($m.Value -notmatch 'po:Freeze="True"') {
      throw (Format-Violation $Rule "unfrozen SolidColorBrush in '$($Rule.file)': $($m.Value)")
    }
  }
}

$seenIds = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
foreach ($rule in $baselines) {
  if ([string]::IsNullOrWhiteSpace([string]$rule.id) -or -not $seenIds.Add([string]$rule.id)) {
    throw "Mockup parity check failed: missing or duplicate ui_baseline id '$($rule.id)'."
  }
  if (-not (Test-Path -LiteralPath (Join-Path $Root ([string]$rule.spec_ref)) -PathType Leaf)) {
    throw "Mockup parity check failed: ui_baseline '$($rule.id)' references missing spec_ref '$($rule.spec_ref)'."
  }
  $text = Read-RepoText ([string]$rule.file)
  switch ([string]$rule.kind) {
    'frozen_brushes' {
      Assert-AllBrushesFrozen $rule $text
    }
    'contains' {
      $pattern = [string]$rule.pattern
      if ($text -notmatch $pattern) {
        throw (Format-Violation $rule "$($rule.description) (expected pattern: $pattern)")
      }
    }
    'not_contains' {
      $pattern = [string]$rule.pattern
      if ($text -match $pattern) {
        throw (Format-Violation $rule "$($rule.description) (forbidden pattern found: $pattern)")
      }
    }
    'contains_all_literals' {
      foreach ($lit in @($rule.literals)) {
        $escaped = [regex]::Escape([string]$lit)
        if ($text -notmatch $escaped) {
          throw (Format-Violation $rule "$($rule.description) (missing literal token '$lit')")
        }
      }
    }
    default {
      throw "Mockup parity check failed: unsupported ui_baseline kind '$($rule.kind)' on rule '$($rule.id)'."
    }
  }
}

Write-Output "PASS test-mockup-parity ($($baselines.Count) baselines)"
exit 0
