[CmdletBinding()]
param([switch]$SkipIdempotence, [switch]$SkipGitFixture)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Tooling.Common.psm1') -Force -DisableNameChecking
$root = Get-PrintWorkRoot
$tools = Get-ProjectToolPaths
$env:Path = "$(Split-Path -Parent $tools.Node);$env:Path"
$pnpmCli = Join-Path $root '.tooling\runtime\pnpm\node_modules\pnpm\bin\pnpm.cjs'
$failures = New-Object 'System.Collections.Generic.List[string]'
$graphStateDir = Ensure-Directory (Join-Path $root '.tooling\state\graphify')
$backgroundSuspendPath = Join-Path $graphStateDir 'background-suspend.json'
$backgroundSuspend = [ordered]@{pid=$PID;startedAt=[DateTime]::UtcNow.ToString('o')}
[System.IO.File]::WriteAllText($backgroundSuspendPath, (($backgroundSuspend | ConvertTo-Json) + "`n"), (New-Object System.Text.UTF8Encoding($false)))

function Assert-Step([bool]$Condition, [string]$Message) {
    if ($Condition) { Write-Host "[PASS] $Message" -ForegroundColor Green }
    else { Write-Host "[FAIL] $Message" -ForegroundColor Red; $failures.Add($Message) }
}

$profileReady = $true
try { & (Join-Path $PSScriptRoot 'set-graphify-profile.ps1') -Profile watch *> $null }
catch { Write-Warning $_; $profileReady = $false }
$watchPidPath = Join-Path $root '.tooling\state\graphify\watch.pid.json'
Assert-Step ($profileReady -and -not (Test-Path -LiteralPath $watchPidPath)) 'Graphify watch profile uses hooks and the fingerprint gate without a competing watcher process'

$graphifyUnicodePass = $true
try { & (Join-Path $PSScriptRoot 'tests\graphify-corpus-state.tests.ps1') }
catch { Write-Warning $_; $graphifyUnicodePass = $false }
Assert-Step $graphifyUnicodePass 'Graphify fingerprints support Unicode paths on Windows code pages'

& (Join-Path $PSScriptRoot 'update-graphify.ps1') *> $null
Assert-Step ($LASTEXITCODE -eq 0) 'Graphify is refreshed before repository health checks'

& (Join-Path $PSScriptRoot 'doctor.ps1')
Assert-Step ($LASTEXITCODE -eq 0) 'doctor.ps1 passes'

$layoutPass = $true
try { & (Join-Path $PSScriptRoot 'tests\project-layout.tests.ps1') }
catch { Write-Warning $_; $layoutPass = $false }
Assert-Step $layoutPass 'Project root contains only conventional entry files'

$graphifyBoundaryPass = $true
try { & (Join-Path $PSScriptRoot 'tests\graphify-query-boundary.tests.ps1') }
catch { Write-Warning $_; $graphifyBoundaryPass = $false }
Assert-Step $graphifyBoundaryPass 'Graphify CLI and MCP query boundaries repair or block stale graphs'

$env:PLAYWRIGHT_BROWSERS_PATH = Join-Path $root '.tooling\runtime\playwright-browsers'
$playwrightRoot = Join-Path $root 'node_modules\playwright'
$playwrightPackage = Get-Content -Raw -LiteralPath (Join-Path $playwrightRoot 'package.json') | ConvertFrom-Json
$playwrightCli = Join-Path $playwrightRoot ([string]$playwrightPackage.bin.playwright)
& $tools.Node $playwrightCli test --config 'scripts/tooling/config/playwright.config.js' 'scripts/tooling/tests/playwright-smoke.spec.js'
Assert-Step ($LASTEXITCODE -eq 0) 'Playwright launches Chromium, Firefox, and WebKit'

$chromeRoot = Join-Path $root 'node_modules\chrome-devtools-mcp'
$chromePackage = Get-Content -Raw -LiteralPath (Join-Path $chromeRoot 'package.json') | ConvertFrom-Json
$chromeCli = Join-Path $chromeRoot ([string]$chromePackage.bin.'chrome-devtools-mcp')
$chromeHelp = & $tools.Node $chromeCli --help 2>&1 | Out-String
Assert-Step ($LASTEXITCODE -eq 0 -and $chromeHelp -match 'user-data-dir' -and $chromeHelp -match 'usage-statistics') 'Chrome DevTools MCP supports isolated profile and statistics opt-out flags'

$projectMcp = Join-Path $root '.tooling\vendor\ponytail\ponytail-mcp'
Push-Location $projectMcp
try { & $tools.Node --test './test/*.test.js' } finally { Pop-Location }
Assert-Step ($LASTEXITCODE -eq 0) 'Project Ponytail MCP dependencies and tests pass'
$managedPath = Join-Path $env:USERPROFILE '.codex\managed\printwork-tooling.json'
if (Test-Path -LiteralPath $managedPath) {
    $managed = Get-Content -Raw -LiteralPath $managedPath | ConvertFrom-Json
    $globalMcp = Join-Path $managed.ponytailMarketplaceRoot 'plugins\ponytail\ponytail-mcp'
    Push-Location $globalMcp
    try { & $tools.Node --test './test/*.test.js' } finally { Pop-Location }
    Assert-Step ($LASTEXITCODE -eq 0) 'Global Ponytail MCP dependencies and tests pass'
}

$env:CLAUDE_PLUGIN_ROOT = Join-Path $root '.tooling\vendor\ponytail'
$env:PONYTAIL_DEFAULT_MODE = 'ultra'
$hookInput = '{"session_id":"verify","hook_event_name":"SessionStart","source":"startup"}'
$ponyOutput = $hookInput | & $tools.Node (Join-Path $env:CLAUDE_PLUGIN_ROOT 'hooks\ponytail-activate.js') | Out-String
Assert-Step ($ponyOutput -match '(?i)ultra') 'Ponytail SessionStart reports Ultra'
$subOutput = '{"session_id":"verify","hook_event_name":"SubagentStart"}' | & $tools.Node (Join-Path $env:CLAUDE_PLUGIN_ROOT 'hooks\ponytail-subagent.js') | Out-String
Assert-Step ($subOutput -match '(?i)ultra') 'Ponytail SubagentStart reports Ultra'
$promptOutput = '{"session_id":"verify","hook_event_name":"UserPromptSubmit","prompt":"verify"}' | & $tools.Node (Join-Path $env:CLAUDE_PLUGIN_ROOT 'hooks\ponytail-mode-tracker.js') | Out-String
Assert-Step ($LASTEXITCODE -eq 0) 'Ponytail UserPromptSubmit hook runs'

$fixtureRoot = Join-Path $root '.tooling\staging\verify-serena'
if (Test-Path -LiteralPath $fixtureRoot) { Remove-Item -Recurse -Force -LiteralPath $fixtureRoot }
New-Item -ItemType Directory -Force -Path $fixtureRoot | Out-Null
& git -C $fixtureRoot init --quiet
[System.IO.File]::WriteAllText((Join-Path $fixtureRoot 'tool.ps1'),'Write-Output ok',[Text.Encoding]::UTF8)
[System.IO.File]::WriteAllText((Join-Path $fixtureRoot 'app.ts'),'export const ok = true;',[Text.Encoding]::UTF8)
[System.IO.File]::WriteAllText((Join-Path $fixtureRoot '.gitignore'),'ignored.py',[Text.Encoding]::UTF8)
[System.IO.File]::WriteAllText((Join-Path $fixtureRoot 'ignored.py'),'print("ignored")',[Text.Encoding]::UTF8)
$detector = Join-Path $root 'scripts\tooling\serena-detect-languages.py'
$first = (& $tools.SerenaPython $detector --root $fixtureRoot | ConvertFrom-Json)
Assert-Step ($first.languages -contains 'powershell' -and $first.languages -contains 'typescript' -and $first.languages -notcontains 'python') 'Serena adds matching languages and ignores gitignored files'
Remove-Item -Force -LiteralPath (Join-Path $fixtureRoot 'app.ts')
$second = (& $tools.SerenaPython $detector --root $fixtureRoot | ConvertFrom-Json)
Assert-Step ($second.languages -notcontains 'typescript') 'Serena removes a language after its last matching file is removed'
[System.IO.File]::WriteAllText((Join-Path $fixtureRoot 'ambiguous.m'),'void main() {}',[Text.Encoding]::UTF8)
$conflict = (& $tools.SerenaPython $detector --root $fixtureRoot | ConvertFrom-Json)
Assert-Step (@($conflict.conflicts).Count -ge 1) 'Serena reports an ambiguous extension conflict'
Remove-Item -Recurse -Force -LiteralPath $fixtureRoot

$graphFixture = Join-Path $root 'scripts\tooling\tests\runtime-graphify-fixture.py'
[System.IO.File]::WriteAllText($graphFixture,'def external_editor_change(): return True',[Text.Encoding]::UTF8)
& (Join-Path $PSScriptRoot 'update-graphify.ps1') -CheckOnly *> $null
Assert-Step ($LASTEXITCODE -ne 0) 'Graphify detects an external editor change as stale'
& (Join-Path $PSScriptRoot 'update-graphify.ps1') *> $null
Assert-Step ($LASTEXITCODE -eq 0) 'Graphify refreshes after an external editor change'
Remove-Item -Force -LiteralPath $graphFixture
& (Join-Path $PSScriptRoot 'update-graphify.ps1') *> $null
Assert-Step ($LASTEXITCODE -eq 0) 'Graphify refreshes after file removal'

if (-not $SkipGitFixture) {
    $gitFixture = Join-Path $root '.tooling\staging\verify-graphify-git'
    if (Test-Path -LiteralPath $gitFixture) { Remove-Item -Recurse -Force -LiteralPath $gitFixture }
    New-Item -ItemType Directory -Force -Path $gitFixture | Out-Null
    & git -C $gitFixture init --initial-branch=main --quiet
    & git -C $gitFixture config user.name 'PrintWork Verify'
    & git -C $gitFixture config user.email 'verify@invalid.local'
    [System.IO.File]::WriteAllText((Join-Path $gitFixture 'sample.py'),'VALUE = 1',[Text.Encoding]::UTF8)
    & git -C $gitFixture add sample.py
    & git -C $gitFixture commit -m initial --quiet
    Push-Location $gitFixture
    try {
        & $tools.Graphify extract $gitFixture --code-only --no-viz *> $null
        & $tools.Graphify hook install *> $null
        & git switch -c verify-branch --quiet
        [System.IO.File]::WriteAllText((Join-Path $gitFixture 'sample.py'),'VALUE = 2',[Text.Encoding]::UTF8)
        & git add sample.py
        & git commit -m change --quiet
        & git switch main --quiet
        Start-Sleep -Seconds 3
        $hookStatus = & $tools.Graphify hook status | Out-String
    } finally { Pop-Location }
    Assert-Step ($hookStatus -match 'post-commit: installed' -and $hookStatus -match 'post-checkout: installed') 'Graphify Git post-commit and post-checkout hooks are installed and exercised in a fixture'
    Remove-Item -Recurse -Force -LiteralPath $gitFixture
}

if (-not $SkipIdempotence) {
    & (Join-Path $PSScriptRoot 'bootstrap.ps1') -Scope Project -SkipBrowsers -SkipGraphBuild
    Assert-Step ($LASTEXITCODE -eq 0) 'Project bootstrap rerun is idempotent'
}

$mcpText = Get-Content -Raw -LiteralPath (Join-Path $root '.codex\config.toml')
Assert-Step ($mcpText -notmatch '(?im)^\[mcp_servers\.ponytail') 'Ponytail MCP remains unregistered'

Remove-Item -Force -LiteralPath $backgroundSuspendPath -ErrorAction SilentlyContinue
if ($failures.Count -gt 0) {
    Write-Host "Verification failed: $($failures.Count) check(s)." -ForegroundColor Red
    $failures | ForEach-Object { Write-Host "- $_" }
    exit 1
}
Write-Host 'All PrintWork tooling verification checks passed.' -ForegroundColor Green
