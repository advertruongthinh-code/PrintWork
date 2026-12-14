$ErrorActionPreference = 'Stop'

$pwsh = (Get-Process -Id $PID).Path
$scriptPath = Join-Path $PSScriptRoot 'test-garden-sync.ps1'
$mockupPath = Join-Path $PSScriptRoot 'test-mockup-parity.ps1'
$tempRoot = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath())
$fixture = Join-Path $tempRoot ('printwork-garden-sync-' + [Guid]::NewGuid().ToString('N'))
$jsonOut = Join-Path $tempRoot ('printwork-garden-sync-res-' + [Guid]::NewGuid().ToString('N') + '.json')

function Invoke-GitFixture([string]$Dir, [string[]]$GitArgs) {
  $out = & git -C $Dir @GitArgs 2>&1
  if ($LASTEXITCODE -ne 0) {
    throw ("Fixture git $($GitArgs -join ' ') failed ($LASTEXITCODE): " + (($out | ForEach-Object { [string]$_ }) -join "`n"))
  }
}

function Write-FixtureFile([string]$Dir, [string]$Rel, [string]$Content) {
  $full = Join-Path $Dir $Rel
  $parent = Split-Path -Parent $full
  if (-not (Test-Path -LiteralPath $parent)) {
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
  }
  [System.IO.File]::WriteAllText($full, $Content, [System.Text.UTF8Encoding]::new($false))
}

function Run-GardenSync([string]$Dir, [hashtable]$ExtraArgs = @{}) {
  if (Test-Path -LiteralPath $jsonOut) { Remove-Item -LiteralPath $jsonOut -Force }
  $params = @{
    Root           = $Dir
    OutputJsonPath = $jsonOut
  }
  foreach ($k in $ExtraArgs.Keys) { $params[$k] = $ExtraArgs[$k] }
  $output = & $pwsh -NoProfile -File $scriptPath @params 2>&1
  $code = $LASTEXITCODE
  $json = if (Test-Path -LiteralPath $jsonOut) {
    [System.IO.File]::ReadAllText($jsonOut) | ConvertFrom-Json
  } else {
    $null
  }
  return [pscustomobject]@{
    ExitCode = $code
    Output   = ($output | ForEach-Object { [string]$_ }) -join "`n"
    Result   = $json
  }
}

function Reset-FixtureToBase([string]$Dir) {
  Invoke-GitFixture $Dir @('reset', '--hard', 'base-tag')
  Invoke-GitFixture $Dir @('clean', '-fd')
}

New-Item -ItemType Directory -Path $fixture -Force | Out-Null
try {
  Invoke-GitFixture $fixture @('init', '-b', 'main')
  Invoke-GitFixture $fixture @('config', 'user.email', 'test@printwork.local')
  Invoke-GitFixture $fixture @('config', 'user.name', 'PrintWork Test')

  Write-FixtureFile $fixture 'README.md' "See [domain](docs/domain.md) and [SITEMAP](docs/designs/SITEMAP.md).`n"
  Write-FixtureFile $fixture 'AGENTS.md' "See [domain](docs/domain.md).`n"
  Write-FixtureFile $fixture 'docs/domain.md' "# Domain`nInitial spec.`n"
  Write-FixtureFile $fixture 'docs/agent-ops.md' "# Ops`nSee [domain](domain.md).`n"
  Write-FixtureFile $fixture 'docs/designs/SITEMAP.md' @"
# SITEMAP

| Design | Status | Date | Note |
| --- | --- | --- | --- |
| [ui-spec.md](ui-spec.md) | approved | 2026-12-14 | UI spec |
| [old-spec.md](old-spec.md) | superseded | 2026-10-01 | Legacy |
"@
  Write-FixtureFile $fixture 'docs/designs/ui-spec.md' "# UI Spec`nTopBar Height 45px. See [domain](../domain.md).`n"
  Write-FixtureFile $fixture 'docs/designs/old-spec.md' "# Legacy`nBroken link [gone](nope.md) ignored because superseded.`n"
  Write-FixtureFile $fixture 'server/src/orders.rs' @"
#[cfg(test)]
use std::fmt;

pub fn calc_area(w: u32, h: u32) -> u32 {
    w * h
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn works() {
        assert_eq!(calc_area(2, 3), 6);
    }
}
"@
  Write-FixtureFile $fixture 'server/src/routes/orders.rs' "pub fn route_list() -> &'static str { `"ok`" }`n"
  Write-FixtureFile $fixture 'server/tests/integration_api.rs' "#[test] fn smoke() { assert!(true); }`n"
  Write-FixtureFile $fixture 'client/src/PrintWork.Desktop/Views/OfficeShellWindow.xaml' "<Window><Border Height=`"45`" /></Window>`n"
  Write-FixtureFile $fixture 'client/tests/PrintWork.Core.Tests/ShellTests.cs' "[Fact] public void Ok() { }`n"
  Write-FixtureFile $fixture 'scripts/tooling/test-garden-sync.ps1' "# gate placeholder`n"
  Write-FixtureFile $fixture 'scripts/tooling/garden-manifest.json' @"
{
  "schema_version": 1,
  "defaults": {
    "max_auto_exempt_lines": 5,
    "allow_auto_exempt_file_add_delete": false,
    "churn_commits_without_doc_update": 5,
    "stale_doc_days": 45
  },
  "exemptions": {
    "auto_reasons": ["refactor-only", "internal-bugfix"],
    "approval_label": "garden-approved",
    "hold_label": "hold"
  },
  "unmapped_code_roots": ["server/src/", "client/src/"],
  "doc_integrity": {
    "scan_files": ["AGENTS.md", "README.md"],
    "scan_globs": ["docs/*.md", "docs/designs/*.md"],
    "sitemap_path": "docs/designs/SITEMAP.md",
    "designs_dir": "docs/designs",
    "valid_sitemap_statuses": ["approved", "implemented", "superseded"],
    "root_entry_docs": ["README.md", "AGENTS.md", "docs/designs/SITEMAP.md"]
  },
  "zones": [
    {
      "id": "server-orders",
      "code_globs": ["server/src/orders.rs", "server/src/routes/orders.rs"],
      "living_docs": ["docs/domain.md"],
      "required_tests": ["server/tests/integration_api.rs", "server/src/**"],
      "high_impact_globs": ["server/src/routes/**"],
      "ci_jobs": ["server-linux"]
    },
    {
      "id": "desktop-ui",
      "code_globs": ["client/src/PrintWork.Desktop/**"],
      "living_docs": ["docs/designs/ui-spec.md"],
      "required_tests": ["client/tests/PrintWork.Core.Tests/**"],
      "high_impact_globs": ["client/src/PrintWork.Desktop/Views/**"],
      "ci_jobs": ["client-windows"]
    },
    {
      "id": "ci-tooling",
      "code_globs": ["scripts/tooling/**"],
      "living_docs": ["docs/agent-ops.md"],
      "required_tests": ["scripts/tooling/test-*.ps1"],
      "high_impact_globs": ["scripts/tooling/garden-manifest.json", "scripts/tooling/test-garden-sync.ps1"],
      "ci_jobs": ["repo-and-security"]
    }
  ],
  "ui_baselines": [
    {
      "id": "office-topbar-height",
      "file": "client/src/PrintWork.Desktop/Views/OfficeShellWindow.xaml",
      "kind": "contains",
      "pattern": "Height=\"45\"",
      "description": "TopBar height 45px",
      "spec_ref": "docs/designs/ui-spec.md"
    }
  ]
}
"@

  Invoke-GitFixture $fixture @('add', '.')
  Invoke-GitFixture $fixture @('commit', '-m', 'chore: initial fixture')
  Invoke-GitFixture $fixture @('tag', 'base-tag')

  # Case 1: Clean repo passes both test-garden-sync and manifest-driven test-mockup-parity.
  $res = Run-GardenSync $fixture @{ BaseRef = 'base-tag' }
  if ($res.ExitCode -ne 0 -or $res.Result.action -ne 'pass') {
    throw "Case 1 failed: expected clean repo pass, got exit=$($res.ExitCode) out=$($res.Output)"
  }
  & $pwsh -NoProfile -File $mockupPath -Root $fixture | Out-Null
  if ($LASTEXITCODE -ne 0) {
    throw 'Case 1b failed: test-mockup-parity did not pass on fixture'
  }

  # Case 2: Unmapped new feature file (like adding embedding search outside zones) must fail.
  Write-FixtureFile $fixture 'server/src/embedding_search.rs' "pub fn embed() -> usize { 1 }`n"
  $res = Run-GardenSync $fixture @{ BaseRef = 'base-tag' }
  if ($res.ExitCode -ne 1 -or $res.Output -notmatch 'Unmapped code file') {
    throw "Case 2 failed: expected unmapped code file failure, got exit=$($res.ExitCode) out=$($res.Output)"
  }
  Reset-FixtureToBase $fixture

  # Case 3: Broken relative link in active doc and unregistered design file must fail.
  Write-FixtureFile $fixture 'docs/domain.md' "# Domain`nBad link [broken](missing-file.md).`n"
  Write-FixtureFile $fixture 'docs/designs/orphan-spec.md' "# Orphan`n"
  $res = Run-GardenSync $fixture @{ BaseRef = 'base-tag' }
  if ($res.ExitCode -ne 1 -or $res.Output -notmatch 'Broken relative link' -or $res.Output -notmatch 'not registered in') {
    throw "Case 3 failed: expected broken link + SITEMAP failure, got exit=$($res.ExitCode) out=$($res.Output)"
  }
  Reset-FixtureToBase $fixture

  # Case 4: Navbar/TopBar height changed + ui_baselines updated WITHOUT spec_ref must fail;
  # updating UI + ui_baselines + spec_ref + Desktop test must PASS even with ci-tooling zone present!
  Write-FixtureFile $fixture 'client/src/PrintWork.Desktop/Views/OfficeShellWindow.xaml' "<Window><Border Height=`"48`" /></Window>`n"
  $mText = ([System.IO.File]::ReadAllText((Join-Path $fixture 'scripts/tooling/garden-manifest.json'))).Replace('Height=\"45\"', 'Height=\"48\"')
  Write-FixtureFile $fixture 'scripts/tooling/garden-manifest.json' $mText
  Write-FixtureFile $fixture 'client/tests/PrintWork.Core.Tests/ShellTests.cs' "[Fact] public void Ok48() { }`n"
  $res = Run-GardenSync $fixture @{ BaseRef = 'base-tag' }
  if ($res.ExitCode -ne 1 -or $res.Output -notmatch "UI baseline 'office-topbar-height' was modified") {
    throw "Case 4a failed: expected baseline-without-spec failure, got exit=$($res.ExitCode) out=$($res.Output)"
  }
  Write-FixtureFile $fixture 'docs/designs/ui-spec.md' "# UI Spec`nTopBar Height 48px approved. See [domain](../domain.md).`n"
  $res = Run-GardenSync $fixture @{ BaseRef = 'base-tag' }
  if ($res.ExitCode -ne 0) {
    throw "Case 4b failed: expected UI+ui_baselines+spec+test to pass without ci-tooling self-block, got exit=$($res.ExitCode) out=$($res.Output)"
  }
  Reset-FixtureToBase $fixture

  # Case 5: Rust production code change below top-of-file #[cfg(test)] use must NOT satisfy inline #[cfg(test)] mod test check.
  $rsText = ([System.IO.File]::ReadAllText((Join-Path $fixture 'server/src/orders.rs'))).Replace('w * h', 'w.saturating_mul(h)')
  Write-FixtureFile $fixture 'server/src/orders.rs' $rsText
  Write-FixtureFile $fixture 'docs/domain.md' "# Domain`nUse saturating_mul.`n"
  $res = Run-GardenSync $fixture @{ BaseRef = 'base-tag' }
  if ($res.ExitCode -ne 1 -or $res.Output -notmatch 'without updating required_tests') {
    throw "Case 5a failed: expected missing required_tests when Rust prod lines changed outside #[cfg(test)] mod, got exit=$($res.ExitCode) out=$($res.Output)"
  }
  $rsText2 = $rsText.Replace('assert_eq!(calc_area(2, 3), 6);', "assert_eq!(calc_area(2, 3), 6);`n        assert_eq!(calc_area(u32::MAX, 2), u32::MAX);")
  Write-FixtureFile $fixture 'server/src/orders.rs' $rsText2
  $res = Run-GardenSync $fixture @{ BaseRef = 'base-tag' }
  if ($res.ExitCode -ne 0) {
    throw "Case 5b failed: expected Rust inline #[cfg(test)] mod + doc update to pass, got exit=$($res.ExitCode) out=$($res.Output)"
  }
  Reset-FixtureToBase $fixture

  # Case 6: Small internal change (<=5 lines, non high_impact) WITH valid Garden-Exempt passes (tested via -PrBodyFile too).
  $rsSmall = ([System.IO.File]::ReadAllText((Join-Path $fixture 'server/src/orders.rs'))).Replace('w * h', 'w.saturating_mul(h)')
  Write-FixtureFile $fixture 'server/src/orders.rs' $rsSmall
  $prFile = Join-Path $tempRoot ('printwork-pr-body-' + [Guid]::NewGuid().ToString('N') + '.txt')
  [System.IO.File]::WriteAllText($prFile, "Garden-Exempt: internal-bugfix | prevent overflow inside existing calc_area helper`n")
  try {
    $res = Run-GardenSync $fixture @{
      BaseRef    = 'base-tag'
      PrBodyFile = $prFile
    }
    if ($res.ExitCode -ne 0 -or $res.Result.auto_exemptions.Count -ne 1) {
      throw "Case 6 failed: expected small auto-exemption pass via -PrBodyFile, got exit=$($res.ExitCode) out=$($res.Output)"
    }
  } finally {
    if (Test-Path -LiteralPath $prFile) { Remove-Item -LiteralPath $prFile -Force }
  }
  Reset-FixtureToBase $fixture

  # Case 7: High-impact route change CANNOT use auto-exemption; Garden-Exempt-Request triggers require_hold (exit 2) until garden-approved label is present.
  Write-FixtureFile $fixture 'server/src/routes/orders.rs' "pub fn route_list() -> &'static str { `"v2`" }`n"
  $resAuto = Run-GardenSync $fixture @{
    BaseRef = 'base-tag'
    PrBody  = 'Garden-Exempt: internal-bugfix | trying to bypass high impact route change'
  }
  if ($resAuto.ExitCode -ne 1 -or $resAuto.Result.action -ne 'block') {
    throw "Case 7a failed: high-impact auto-exempt must be blocked, got exit=$($resAuto.ExitCode) out=$($resAuto.Output)"
  }
  $resHold = Run-GardenSync $fixture @{
    BaseRef = 'base-tag'
    PrBody  = 'Garden-Exempt-Request: emergency hotfix approved verbally by owner'
  }
  if ($resHold.ExitCode -ne 2 -or $resHold.Result.action -ne 'require_hold') {
    throw "Case 7b failed: high-impact exempt request must return exit 2 / require_hold, got exit=$($resHold.ExitCode) out=$($resHold.Output)"
  }
  $resApproved = Run-GardenSync $fixture @{
    BaseRef  = 'base-tag'
    PrBody   = 'Garden-Exempt-Request: emergency hotfix approved verbally by owner'
    PrLabels = 'hold,garden-approved'
  }
  if ($resApproved.ExitCode -ne 0 -or $resApproved.Result.approved_exemptions.Count -ne 1) {
    throw "Case 7c failed: garden-approved label must pass, got exit=$($resApproved.ExitCode) out=$($resApproved.Output)"
  }
  Reset-FixtureToBase $fixture

  # Case 8: Anti-weakening guard blocks adding #[ignore] in tracked AND untracked test files.
  Write-FixtureFile $fixture 'server/tests/integration_api.rs' "#[ignore]`n#[test] fn smoke() { assert!(true); }`n"
  $res = Run-GardenSync $fixture @{ BaseRef = 'base-tag' }
  if ($res.ExitCode -ne 1 -or $res.Output -notmatch 'Anti-weakening guard') {
    throw "Case 8a failed: expected anti-weakening failure on tracked test, got exit=$($res.ExitCode) out=$($res.Output)"
  }
  Reset-FixtureToBase $fixture
  Write-FixtureFile $fixture 'client/tests/PrintWork.Core.Tests/NewSkippedTests.cs' "[Fact(Skip = `"later`")] public void Skipped() { }`n"
  $res = Run-GardenSync $fixture @{ BaseRef = 'base-tag' }
  if ($res.ExitCode -ne 1 -or $res.Output -notmatch 'Anti-weakening guard') {
    throw "Case 8b failed: expected anti-weakening failure on untracked test, got exit=$($res.ExitCode) out=$($res.Output)"
  }
  Reset-FixtureToBase $fixture

  # Case 9: Anti-bypass on CI Garden itself — raising max_auto_exempt_lines or editing test-garden-sync.ps1 cannot self-exempt.
  $mWeak = ([System.IO.File]::ReadAllText((Join-Path $fixture 'scripts/tooling/garden-manifest.json'))).Replace('"max_auto_exempt_lines": 5', '"max_auto_exempt_lines": 999')
  Write-FixtureFile $fixture 'scripts/tooling/garden-manifest.json' $mWeak
  $resWeak = Run-GardenSync $fixture @{
    BaseRef = 'base-tag'
    PrBody  = 'Garden-Exempt: internal-bugfix | quietly weakening exemption threshold'
  }
  if ($resWeak.ExitCode -ne 1 -or $resWeak.Output -notmatch 'touches high_impact_globs') {
    throw "Case 9a failed: weakening garden-manifest.json thresholds must be blocked as high_impact, got exit=$($resWeak.ExitCode) out=$($resWeak.Output)"
  }
  Reset-FixtureToBase $fixture

  Write-FixtureFile $fixture 'scripts/tooling/test-garden-sync.ps1' "# weakened gate`nexit 0`n"
  $resGate = Run-GardenSync $fixture @{
    BaseRef = 'base-tag'
    PrBody  = 'Garden-Exempt: internal-bugfix | quietly bypassing gate script'
  }
  if ($resGate.ExitCode -ne 1 -or $resGate.Output -notmatch 'touches high_impact_globs') {
    throw "Case 9b failed: editing test-garden-sync.ps1 must be blocked as high_impact, got exit=$($resGate.ExitCode) out=$($resGate.Output)"
  }
  Reset-FixtureToBase $fixture

  Write-Output 'PASS test-garden-sync.tests (all 9 adversarial scenarios passed)'
  exit 0
} finally {
  if (Test-Path -LiteralPath $jsonOut) { Remove-Item -LiteralPath $jsonOut -Force }
  $resolved = (Resolve-Path -LiteralPath $fixture).Path
  if ([System.IO.Path]::GetDirectoryName($resolved).TrimEnd([System.IO.Path]::DirectorySeparatorChar) -ne
      $tempRoot.TrimEnd([System.IO.Path]::DirectorySeparatorChar)) {
    throw "Unexpected fixture cleanup location: $resolved"
  }
  Remove-Item -LiteralPath $resolved -Recurse -Force
}
