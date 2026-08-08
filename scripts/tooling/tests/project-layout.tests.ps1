[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))

$expected = @(
    'scripts\tooling\requirements\serena.in'
    'scripts\tooling\requirements\serena.lock'
    'scripts\tooling\requirements\graphify.in'
    'scripts\tooling\requirements\graphify.lock'
    'scripts\tooling\config\playwright.config.js'
    'scripts\tooling\patches\sol-advisor-windows.patch'
    'scripts\tooling\tests\sol-advisor-windows-smoke.ts'
    'docs\index.md'
    'docs\STATE.md'
    'docs\specs\_template.md'
    'docs\decisions\index.md'
    'docs\decisions\_template.md'
    'docs\reports\index.md'
    'docs\reports\_template.md'
    'docs\operations\tooling.md'
)
foreach ($relativePath in $expected) {
    if (-not (Test-Path -LiteralPath (Join-Path $root $relativePath))) {
        throw "Grouped project file is missing: $relativePath"
    }
}

$forbiddenAtRoot = @(
    'requirements-serena.in'
    'requirements-serena.lock'
    'requirements-graphify.in'
    'requirements-graphify.lock'
    'playwright.config.js'
    'INSTALL-REPORT.md'
    '.tooling-staging'
    'test-results'
)
foreach ($relativePath in $forbiddenAtRoot) {
    if (Test-Path -LiteralPath (Join-Path $root $relativePath)) {
        throw "Tooling file still clutters the repository root: $relativePath"
    }
}

$bootstrap = Get-Content -Raw -LiteralPath (Join-Path $root 'scripts\tooling\bootstrap.ps1')
foreach ($reference in @(
    'scripts\tooling\requirements\serena.in'
    'scripts\tooling\requirements\serena.lock'
    'scripts\tooling\requirements\graphify.in'
    'scripts\tooling\requirements\graphify.lock'
    '.tooling\reports\INSTALL-REPORT.md'
)) {
    if ($bootstrap -notmatch [regex]::Escape($reference)) { throw "Bootstrap does not use grouped path: $reference" }
}

foreach ($legacyDoc in @(
    'docs\README.md'
    'docs\memory\CURRENT.md'
    'docs\memory\DECISIONS.md'
    'docs\tooling\INSTALL-REPORT.md'
)) {
    if (Test-Path -LiteralPath (Join-Path $root $legacyDoc)) {
        throw "Legacy documentation path still exists: $legacyDoc"
    }
}

$verify = Get-Content -Raw -LiteralPath (Join-Path $root 'scripts\tooling\verify.ps1')
if ($verify -notmatch '--config' -or $verify -notmatch 'scripts/tooling/config/playwright\.config\.js') {
    throw 'Verification must load the grouped Playwright config explicitly.'
}
$playwrightConfig = Get-Content -Raw -LiteralPath (Join-Path $root 'scripts\tooling\config\playwright.config.js')
if ($playwrightConfig -notmatch 'outputDir' -or $playwrightConfig -notmatch '\.tooling.*cache.*playwright-results') {
    throw 'Playwright output must stay under the ignored .tooling cache.'
}

$gitignore = Get-Content -Raw -LiteralPath (Join-Path $root '.gitignore')
foreach ($requiredIgnore in @(
    '.tooling/'
    'graphify-out/'
    'node_modules/'
    '.env'
    '*.pem'
)) {
    if ($gitignore -notmatch "(?m)^$([regex]::Escape($requiredIgnore))$") {
        throw "Git ignore rule is missing: $requiredIgnore"
    }
}

$attributes = Get-Content -Raw -LiteralPath (Join-Path $root '.gitattributes')
if ($attributes -match '(?m)^graphify-out/') {
    throw 'Generated Graphify output must stay local and must not have tracked merge attributes.'
}

$dispatcher = Get-Content -Raw -LiteralPath (Join-Path $root 'scripts\tooling\hook-dispatcher.ps1')
if ($dispatcher -match "\(edit\|write\|apply_patch\|shell_command\)") {
    throw 'Read-only shell commands must not enqueue Graphify refresh processes.'
}
if ($dispatcher -notmatch 'refresh-launch\.json' -or $dispatcher -notmatch '\.tooling\\state\\graphify' -or $dispatcher -notmatch "'update\.lock'") {
    throw 'Graphify background refresh must debounce before spawning and skip while the shared update lock is busy.'
}
if ($dispatcher -notmatch "'-Background'" -or (Get-Content -Raw -LiteralPath (Join-Path $root 'scripts\tooling\update-graphify.ps1')) -notmatch 'background-suspend\.json') {
    throw 'Graphify background refresh must honor the verify suspension marker.'
}

Write-Host '[PASS] Project tooling files are grouped without relying on root-level clutter.' -ForegroundColor Green
