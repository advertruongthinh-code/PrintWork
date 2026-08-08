[CmdletBinding()]
param([switch]$Quick, [switch]$Json)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Tooling.Common.psm1') -Force -DisableNameChecking
$root = Get-PrintWorkRoot
$lock = Get-ToolingLock
$tools = Get-ProjectToolPaths
$checks = New-Object 'System.Collections.Generic.List[object]'

function Add-Check([string]$Name, [bool]$Passed, [string]$Detail, [bool]$Required = $true) {
    $checks.Add([pscustomobject]@{name=$Name;passed=$Passed;required=$Required;detail=$Detail})
}

Add-Check 'git-repository' (Test-Path -LiteralPath (Join-Path $root '.git')) 'Git repository exists.'
Add-Check 'node-runtime' (Test-Path -LiteralPath $tools.Node) $tools.Node
if (Test-Path -LiteralPath $tools.Node) {
    $nodeVersion = (& $tools.Node --version).TrimStart('v')
    Add-Check 'node-version' ($nodeVersion -eq [string]$lock.runtimes.node.version) "actual=$nodeVersion expected=$($lock.runtimes.node.version)"
}
Add-Check 'bun-runtime' (Test-Path -LiteralPath $tools.Bun) $tools.Bun
if (Test-Path -LiteralPath $tools.Bun) {
    $bunVersion = (& $tools.Bun --version).Trim()
    Add-Check 'bun-version' ($bunVersion -eq [string]$lock.runtimes.bun.version) "actual=$bunVersion expected=$($lock.runtimes.bun.version)"
}
Add-Check 'uv-runtime' (Test-Path -LiteralPath $tools.Uv) $tools.Uv
Add-Check 'powershell-runtime' (Test-Path -LiteralPath $tools.Pwsh) $tools.Pwsh
Add-Check 'serena-runtime' (Test-Path -LiteralPath $tools.Serena) $tools.Serena
Add-Check 'graphify-runtime' (Test-Path -LiteralPath $tools.Graphify) $tools.Graphify
Add-Check 'pnpm-runtime' (Test-Path -LiteralPath $tools.Pnpm) $tools.Pnpm
$solServer = Join-Path $root '.tooling\vendor\sol-advisor\plugins\sol-advisor\mcp\server.ts'
$solWindowsPatch = if(Test-Path -LiteralPath $solServer){(Get-Content -Raw -LiteralPath $solServer) -match 'process\.platform!=="win32"&&\(st\.mode&0o077\)'}else{$false}
Add-Check 'sol-advisor-windows-patch' $solWindowsPatch 'POSIX mode guard is bypassed only on win32; remaining path guards stay intact.'

$allAgentSkills = @(
    'api-and-interface-design','browser-testing-with-devtools','ci-cd-and-automation','code-review-and-quality',
    'code-simplification','context-engineering','debugging-and-error-recovery','deprecation-and-migration',
    'documentation-and-adrs','doubt-driven-development','frontend-ui-engineering','git-workflow-and-versioning',
    'idea-refine','incremental-implementation','interview-me','observability-and-instrumentation',
    'performance-optimization','planning-and-task-breakdown','security-and-hardening','shipping-and-launch',
    'source-driven-development','spec-driven-development','test-driven-development','using-agent-skills'
)
$skillRoot = Join-Path $root '.agents\skills'
$missingAgentSkills = @($allAgentSkills | Where-Object { -not (Test-Path -LiteralPath (Join-Path $skillRoot "$_\SKILL.md")) })
Add-Check 'agent-skills-24' ($missingAgentSkills.Count -eq 0) $(if($missingAgentSkills){'missing=' + ($missingAgentSkills -join ',')}else{'24/24 present'})

$ponySkills = @('ponytail','ponytail-review','ponytail-audit','ponytail-debt','ponytail-gain','ponytail-help')
$missingPony = @($ponySkills | Where-Object { -not (Test-Path -LiteralPath (Join-Path $skillRoot "$_\SKILL.md")) })
Add-Check 'ponytail-project-skills' ($missingPony.Count -eq 0) $(if($missingPony){'missing=' + ($missingPony -join ',')}else{'6/6 present'})
Add-Check 'adhd-project-skill' (Test-Path -LiteralPath (Join-Path $skillRoot 'i-have-adhd\SKILL.md')) 'Project ADHD skill present.'
Add-Check 'impeccable-detector' (Test-Path -LiteralPath (Join-Path $skillRoot 'impeccable\scripts\detector\detect-antipatterns.mjs')) 'Full detector bundle present.'
Add-Check 'graphify-skill' (Test-Path -LiteralPath (Join-Path $skillRoot 'graphify\SKILL.md')) 'Graphify skill present.'

$personaNames = @('code-reviewer','test-engineer','security-auditor','web-performance-auditor')
$personaProblems = @()
foreach ($name in $personaNames) {
    $path = Join-Path $root ".codex\agents\$name.toml"
    if (-not (Test-Path -LiteralPath $path)) { $personaProblems += "$name missing"; continue }
    if ((Get-Content -Raw -LiteralPath $path) -notmatch 'sandbox_mode\s*=\s*"read-only"') { $personaProblems += "$name not read-only" }
}
Add-Check 'personas-read-only' ($personaProblems.Count -eq 0) $(if($personaProblems){$personaProblems -join '; '}else{'4/4 read-only'})

$configPath = Join-Path $root '.codex\config.toml'
$configText = if(Test-Path -LiteralPath $configPath){Get-Content -Raw -LiteralPath $configPath}else{''}
$mcpNames = @([regex]::Matches($configText,'(?m)^\[mcp_servers\.([^\]]+)\]') | ForEach-Object { $_.Groups[1].Value })
Add-Check 'project-mcp-set' (($mcpNames -join ',') -eq 'serena,graphify,chrome-devtools') "registered=$($mcpNames -join ',')"
Add-Check 'ponytail-mcp-unregistered' ($configText -notmatch '(?im)^\[mcp_servers\.ponytail') 'Ponytail MCP is absent.'

$hooksPath = Join-Path $root '.codex\hooks.json'
$hookProblems = @()
try {
    $hookConfig = Get-Content -Raw -LiteralPath $hooksPath | ConvertFrom-Json
    foreach ($event in @('SessionStart','SubagentStart','UserPromptSubmit','PreToolUse','PostToolUse','Stop','SessionEnd')) {
        $entries = @($hookConfig.hooks.$event)
        if ($entries.Count -ne 1 -or @($entries[0].hooks).Count -ne 1) { $hookProblems += "$event=$($entries.Count)" }
    }
} catch { $hookProblems += $_.Exception.Message }
Add-Check 'single-hook-dispatcher' ($hookProblems.Count -eq 0) $(if($hookProblems){$hookProblems -join '; '}else{'one handler per event'})

$visible = @(Get-GitVisibleFiles $root | Where-Object {
    $_ -match '^(scripts/tooling/|\.codex/|\.serena/project\.yml$|[^/]+\.(ps1|py|js|json|toml|ya?ml)$)'
})
$machineLeaks = @()
foreach ($relative in $visible) {
    $path = Join-Path $root $relative
    if ((Get-Item -LiteralPath $path).Length -gt 2MB) { continue }
    try {
        $text = [System.IO.File]::ReadAllText($path, [System.Text.Encoding]::UTF8)
        if ($text.Contains($root) -or $text.Contains($env:USERNAME)) { $machineLeaks += $relative }
    } catch {}
}
Add-Check 'no-machine-paths' ($machineLeaks.Count -eq 0) $(if($machineLeaks){'machine-specific text=' + ($machineLeaks -join ',')}else{'no repo root or username in tracked tooling scripts/config'})

if (-not $Quick) {
    if (Test-Path -LiteralPath $tools.SerenaPython) {
        $version = (& $tools.SerenaPython -c "import importlib.metadata; print(importlib.metadata.version('serena-agent'))").Trim()
        Add-Check 'serena-version' ($version -eq [string]$lock.python.'serena-agent') "actual=$version"
    }
    if (Test-Path -LiteralPath $tools.GraphifyPython) {
        $version = (& $tools.GraphifyPython -c "import importlib.metadata; print(importlib.metadata.version('graphifyy'))").Trim()
        Add-Check 'graphify-version' ($version -eq [string]$lock.python.graphifyy) "actual=$version"
        $hotReload = & $tools.GraphifyPython -c "import inspect,graphify.serve; s=inspect.getsource(graphify.serve._GraphContextCache.load); print('pass' if 'st_mtime_ns' in s and 'st_size' in s else 'fail')"
        Add-Check 'graphify-mcp-hot-reload' ($hotReload.Trim() -eq 'pass') 'Graph cache key uses mtime_ns and size.'
    }
    $freshness = & (Join-Path $PSScriptRoot 'update-graphify.ps1') -CheckOnly 2>&1
    Add-Check 'graphify-freshness-gate' ($LASTEXITCODE -eq 0) ($freshness | Out-String).Trim()
    $serenaState = Join-Path $root '.serena\language-state.json'
    Add-Check 'serena-language-state' (Test-Path -LiteralPath $serenaState) $(if(Test-Path $serenaState){(Get-Content -Raw $serenaState)}else{'missing'})
    Add-Check 'playwright-browsers' (Test-Path -LiteralPath (Join-Path $root '.tooling\runtime\playwright-browsers')) 'Project-local browser cache.'
    $globalManifest = Join-Path $env:USERPROFILE '.codex\managed\printwork-tooling.json'
    if (Test-Path -LiteralPath $globalManifest) {
        $globalAdhd = Join-Path $env:USERPROFILE '.codex\skills\i-have-adhd'
        $projectAdhd = Join-Path $root '.agents\skills\i-have-adhd'
        Add-Check 'adhd-scope-hash' ((Get-TreeDigest $globalAdhd) -eq (Get-TreeDigest $projectAdhd)) 'Global and project trees are identical.'
        $agents = [System.IO.File]::ReadAllText((Join-Path $env:USERPROFILE '.codex\AGENTS.md'),[System.Text.Encoding]::UTF8)
        $markerCount = ([regex]::Matches($agents,'<!-- printwork:i-have-adhd:start -->')).Count
        Add-Check 'adhd-always-on-single' ($markerCount -eq 1) "markerCount=$markerCount"
        $ponyConfig = Get-Content -Raw -LiteralPath (Join-Path $env:APPDATA 'ponytail\config.json') | ConvertFrom-Json
        Add-Check 'ponytail-ultra' ([string]$ponyConfig.defaultMode -eq 'ultra') "defaultMode=$($ponyConfig.defaultMode)"
        $shim = Join-Path $env:USERPROFILE '.codex\bin\node.cmd'
        $shimVersion = if(Test-Path $shim){(& $shim --version).TrimStart('v')}else{''}
        Add-Check 'global-node-shim' ($shimVersion -eq [string]$lock.runtimes.node.version) "actual=$shimVersion"
        $bunShim = Join-Path $env:USERPROFILE '.codex\bin\bun.cmd'
        $bunShimVersion = if(Test-Path $bunShim){(& $bunShim --version).Trim()}else{''}
        Add-Check 'global-bun-shim' ($bunShimVersion -eq [string]$lock.runtimes.bun.version) "actual=$bunShimVersion"
        $previousPreference = $ErrorActionPreference
        try {
            $ErrorActionPreference = 'Continue'
            $pluginList = ((@(& codex plugin list 2>&1) | ForEach-Object { [string]$_ }) -join "`n")
            $pluginExitCode = $LASTEXITCODE
        } finally { $ErrorActionPreference = $previousPreference }
        Add-Check 'codex-plugin-list' ($pluginExitCode -eq 0) "exitCode=$pluginExitCode"
        Add-Check 'ponytail-global-plugin' ($pluginList -match '(?m)^ponytail@ponytail\s+installed, enabled') 'ponytail@ponytail installed and enabled.'
        Add-Check 'sol-advisor-plugin' ($pluginList -match '(?m)^sol-advisor@sol-advisor\s+installed, enabled') 'sol-advisor@sol-advisor installed and enabled.'
        $userSolAdapters = @(Get-ChildItem -LiteralPath (Join-Path $env:USERPROFILE '.codex\agents') -Filter 'sol-advisor-*.toml' -File -ErrorAction SilentlyContinue)
        Add-Check 'sol-advisor-no-user-adapters' ($userSolAdapters.Count -eq 0) $(if($userSolAdapters){'unexpected user adapters=' + ($userSolAdapters.Name -join ',')}else{'project scope preserved'})
        $projectSolAdapters = @(Get-ChildItem -LiteralPath (Join-Path $root '.codex\agents') -Filter 'sol-advisor-*.toml' -File -ErrorAction SilentlyContinue)
        Add-Check 'sol-advisor-project-setup' ($projectSolAdapters.Count -gt 0) $(if($projectSolAdapters){"$($projectSolAdapters.Count) project adapters"}else{'pending first-use setup after Codex restart'}) $false
    }
}

$failed = @($checks | Where-Object { $_.required -and -not $_.passed })
if ($Json) {
    [pscustomobject]@{passed=($failed.Count -eq 0);checks=$checks} | ConvertTo-Json -Depth 10
} else {
    foreach ($check in $checks) {
        $label = if($check.passed){'PASS'}else{'FAIL'}
        $color = if($check.passed){'Green'}else{'Red'}
        Write-Host ("[{0}] {1}: {2}" -f $label,$check.name,$check.detail) -ForegroundColor $color
    }
    Write-Host "Doctor: $($checks.Count - $failed.Count)/$($checks.Count) required checks passed."
}
if ($failed.Count -gt 0) { exit 1 }
