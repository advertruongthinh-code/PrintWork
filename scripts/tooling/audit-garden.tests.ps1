$ErrorActionPreference = 'Stop'

$pwsh = (Get-Process -Id $PID).Path
$auditPath = Join-Path $PSScriptRoot 'audit-garden.ps1'
$tempRoot = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath())
$fixture = Join-Path $tempRoot ('printwork-garden-audit-' + [Guid]::NewGuid().ToString('N'))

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

New-Item -ItemType Directory -Path $fixture -Force | Out-Null
try {
  Invoke-GitFixture $fixture @('init', '-b', 'main')
  Invoke-GitFixture $fixture @('config', 'user.email', 'test@printwork.local')
  Invoke-GitFixture $fixture @('config', 'user.name', 'PrintWork Test')

  Write-FixtureFile $fixture 'README.md' "See [domain](docs/domain.md) and [SITEMAP](docs/designs/SITEMAP.md).`n"
  Write-FixtureFile $fixture 'AGENTS.md' "See [domain](docs/domain.md) and [ops](docs/agent-ops.md).`n"
  Write-FixtureFile $fixture 'docs/agent-ops.md' "Ops guide.`n"
  Write-FixtureFile $fixture 'docs/domain.md' "See [old](designs/old-spec.md).`n"
  Write-FixtureFile $fixture 'docs/orphan-note.md' "Unlinked note.`n"
  Write-FixtureFile $fixture 'docs/designs/SITEMAP.md' @"
# SITEMAP

| Design | Status | Date | Note |
| --- | --- | --- | --- |
| [ui-spec.md](ui-spec.md) | approved | 2026-12-14 | UI |
| [old-spec.md](old-spec.md) | superseded | 2026-10-01 | Legacy |
"@
  Write-FixtureFile $fixture 'docs/designs/ui-spec.md' "# UI Spec`n"
  Write-FixtureFile $fixture 'docs/designs/old-spec.md' "# Old Spec`n"
  Write-FixtureFile $fixture 'server/src/orders.rs' "pub fn v() -> u32 { 1 }`n"
  Write-FixtureFile $fixture 'server/tests/integration_api.rs' "#[ignore]`n#[test] fn t() { assert!(true); }`n"
  Write-FixtureFile $fixture 'client/src/PrintWork.Desktop/Views/OfficeShellWindow.xaml' "<Window><Border Height=`"45`" /></Window>`n"
  Write-FixtureFile $fixture 'scripts/tooling/unused-helper.ps1' "Write-Output 'hi'`n"
  Write-FixtureFile $fixture 'scripts/tooling/garden-manifest.json' @"
{
  "schema_version": 1,
  "defaults": {
    "max_auto_exempt_lines": 30,
    "allow_auto_exempt_file_add_delete": false,
    "churn_commits_without_doc_update": 2,
    "stale_doc_days": 45
  },
  "exemptions": {
    "auto_reasons": ["internal-bugfix"],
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
    "root_entry_docs": ["README.md", "AGENTS.md", "docs/designs/SITEMAP.md", "docs/agent-ops.md"]
  },
  "zones": [
    {
      "id": "server-orders",
      "code_globs": ["server/src/orders.rs"],
      "living_docs": ["docs/domain.md"],
      "required_tests": ["server/tests/integration_api.rs"],
      "high_impact_globs": [],
      "ci_jobs": ["server-linux"]
    },
    {
      "id": "desktop-ui",
      "code_globs": ["client/src/PrintWork.Desktop/**"],
      "living_docs": ["docs/designs/ui-spec.md"],
      "required_tests": ["client/tests/**"],
      "high_impact_globs": [],
      "ci_jobs": ["client-windows"]
    }
  ],
  "ui_baselines": [
    {
      "id": "office-topbar-height",
      "file": "client/src/PrintWork.Desktop/Views/OfficeShellWindow.xaml",
      "kind": "contains",
      "pattern": "Height=\"45\"",
      "description": "TopBar 45px",
      "spec_ref": "docs/designs/ui-spec.md"
    }
  ]
}
"@

  Invoke-GitFixture $fixture @('add', '.')
  Invoke-GitFixture $fixture @('commit', '-m', 'chore: initial fixture')

  # Add 2 code-only commits to trigger churn_commits_without_doc_update = 2 and test exemption ledger.
  Write-FixtureFile $fixture 'server/src/orders.rs' "pub fn v() -> u32 { 2 }`n"
  Invoke-GitFixture $fixture @('add', 'server/src/orders.rs')
  Invoke-GitFixture $fixture @('commit', '-m', "fix: bump v to 2`n`nGarden-Exempt: internal-bugfix | tiny constant update")
  Write-FixtureFile $fixture 'server/src/orders.rs' "pub fn v() -> u32 { 3 }`n"
  Invoke-GitFixture $fixture @('add', 'server/src/orders.rs')
  Invoke-GitFixture $fixture @('commit', '-m', 'fix: bump v to 3')

  $jsonOut = Join-Path $fixture 'audit.json'
  $mdOut = Join-Path $fixture 'audit.md'
  $out = & $pwsh -NoProfile -File $auditPath -Root $fixture -OutputJsonPath $jsonOut -OutputMarkdownPath $mdOut 2>&1
  if ($LASTEXITCODE -ne 0) {
    throw "audit-garden failed ($LASTEXITCODE): $out"
  }

  $rep = [System.IO.File]::ReadAllText($jsonOut) | ConvertFrom-Json
  $md = [System.IO.File]::ReadAllText($mdOut)

  if (@($rep.stale_zones | Where-Object { $_.zone -eq 'server-orders' -and $_.status -eq 'stale' }).Count -ne 1) {
    throw "Expected server-orders to be flagged stale; got: $($rep.stale_zones | ConvertTo-Json -Compress)"
  }
  if (@($rep.test_coverage_gaps | Where-Object { $_.zone -eq 'desktop-ui' }).Count -ne 1) {
    throw "Expected desktop-ui coverage gap; got: $($rep.test_coverage_gaps | ConvertTo-Json -Compress)"
  }
  if (@($rep.orphan_docs) -notcontains 'docs/orphan-note.md') {
    throw "Expected docs/orphan-note.md in orphan_docs; got: $($rep.orphan_docs -join ', ')"
  }
  if (@($rep.superseded_refs).Count -lt 1) {
    throw 'Expected active reference to superseded old-spec.md to be flagged'
  }
  if (@($rep.orphan_scripts) -notcontains 'scripts/tooling/unused-helper.ps1') {
    throw "Expected scripts/tooling/unused-helper.ps1 in orphan_scripts; got: $($rep.orphan_scripts -join ', ')"
  }
  if (@($rep.skipped_tests).Count -lt 1) {
    throw 'Expected #[ignore] test to be listed in skipped_tests'
  }
  if (@($rep.recent_exemptions).Count -lt 1) {
    throw 'Expected Garden-Exempt commit trailer to appear in recent_exemptions'
  }
  if (-not $rep.ui_baseline_passed) {
    throw "Expected ui_baseline_passed = true; got detail: $($rep.ui_baseline_detail)"
  }
  if ($md -notmatch '<!-- printwork-garden-report -->' -or $md -notmatch '(?m)^## Ti\u1ebfn \u0111\u1ed9\r?\n- \[ \] \S' -or
      $md -match 'Vi\u1ec7c k\u1ef9 thu\u1eadt|Owner nghi\u1ec7m thu') {
    throw 'Expected the report marker and a single progress checklist'
  }

  # Regression test for relative -Root '.' (Nightly CI calls audit-garden.ps1 -Root '.').
  $relJson = Join-Path $tempRoot ('printwork-garden-audit-rel-' + [Guid]::NewGuid().ToString('N') + '.json')
  Push-Location -LiteralPath $fixture
  try {
    $relOut = & $pwsh -NoProfile -File $auditPath -Root '.' -OutputJsonPath $relJson 2>&1
    if ($LASTEXITCODE -ne 0) {
      throw "Relative -Root '.' failed ($LASTEXITCODE): $relOut"
    }
    $relRep = [System.IO.File]::ReadAllText($relJson) | ConvertFrom-Json
    if (@($relRep.orphan_docs) -contains 'docs/domain.md' -or @($relRep.orphan_docs) -contains 'docs/designs/ui-spec.md') {
      throw "Relative -Root '.' broke BFS reachability; orphan_docs=$($relRep.orphan_docs -join ', ')"
    }
    if (@($relRep.superseded_refs).Count -lt 1) {
      throw "Relative -Root '.' failed to detect superseded_refs"
    }
  } finally {
    Pop-Location
    if (Test-Path -LiteralPath $relJson) { Remove-Item -LiteralPath $relJson -Force }
  }

  Write-Output 'PASS audit-garden.tests (all 8 nightly audit assertions passed)'
  exit 0
} finally {
  $resolved = (Resolve-Path -LiteralPath $fixture).Path
  if ([System.IO.Path]::GetDirectoryName($resolved).TrimEnd([System.IO.Path]::DirectorySeparatorChar) -ne
      $tempRoot.TrimEnd([System.IO.Path]::DirectorySeparatorChar)) {
    throw "Unexpected fixture cleanup location: $resolved"
  }
  Remove-Item -LiteralPath $resolved -Recurse -Force
}
