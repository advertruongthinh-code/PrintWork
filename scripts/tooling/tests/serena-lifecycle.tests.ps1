[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
$hookText = Get-Content -Raw -LiteralPath (Join-Path $root 'scripts\tooling\hook-dispatcher.ps1')
$mcpText = Get-Content -Raw -LiteralPath (Join-Path $root 'scripts\tooling\mcp\serena.ps1')
$syncText = Get-Content -Raw -LiteralPath (Join-Path $root 'scripts\tooling\sync-serena-languages.ps1')
$bootstrapText = Get-Content -Raw -LiteralPath (Join-Path $root 'scripts\tooling\bootstrap.ps1')
$configText = Get-Content -Raw -LiteralPath (Join-Path $root 'scripts\tooling\templates\codex\config.toml')
$verifyText = Get-Content -Raw -LiteralPath (Join-Path $root 'scripts\tooling\verify.ps1')

$syncCalls = ([regex]::Matches($hookText, 'sync-serena-languages\.ps1')).Count
$fastSyncCalls = ([regex]::Matches($hookText, "sync-serena-languages\.ps1'\) @\('-Quiet','-SkipHealthCheck'\)")).Count
if ($syncCalls -ne $fastSyncCalls) { throw 'Lifecycle hooks must detect languages without launching the long Serena health-check.' }
if ($hookText -match 'Remove-Item[^\r\n]+restart-required') { throw 'A lifecycle hook must not clear the Serena reload gate without a verified health-check.' }
if ($mcpText -match "throw 'Serena language configuration changed") { throw 'The MCP wrapper must start so remediation tools remain available while symbolic calls are hook-gated.' }
if ($mcpText -notmatch '--open-web-dashboard\s+false') { throw 'The Serena MCP wrapper must not open the web dashboard automatically.' }
if ($syncText -notmatch 'reload is not verified') { throw 'A failed or timed-out health-check must recreate the Serena reload gate.' }
$hostShim = Join-Path $root 'scripts\tooling\project-pwsh.cmd'
if (-not (Test-Path -LiteralPath $hostShim)) { throw 'Portable PowerShell host shim is missing.' }
if ($bootstrapText -notmatch 'project-pwsh\.cmd') { throw 'Bootstrap must launch Serena sync through the portable PowerShell host shim.' }
$portableMcpHosts = ([regex]::Matches($configText, 'command = "scripts/tooling/project-pwsh\.cmd"')).Count
if ($portableMcpHosts -ne 3) { throw 'All project MCP wrappers must run through the portable PowerShell host shim.' }
if ($bootstrapText -match "Copy-Item -Recurse -Force -LiteralPath \(Join-Path `$root '\.tooling\\vendor\\ponytail'\) -Destination `$pluginDir") { throw 'Global Ponytail must be extracted from a clean snapshot, not copied with project node_modules.' }
if ($bootstrapText -notmatch '--config\.node-linker=hoisted') { throw 'Global Ponytail MCP must use pnpm hoisted layout to stay below Windows path limits.' }
if ($bootstrapText -notmatch '& \$tools\.Node \$pnpmCli --dir \$globalMcp') { throw 'Global Ponytail install must invoke pnpm.cjs with node.exe explicitly instead of nesting batch shims.' }
if ($bootstrapText -notmatch "& \`$tools\.Node --test '\./test/\*\.test\.js'") { throw 'Global Ponytail tests must invoke node --test directly without pnpm dependency auto-install.' }
if ($verifyText -notmatch "& \`$tools\.Node --test '\./test/\*\.test\.js'") { throw 'Global Ponytail verification must invoke node --test directly without pnpm dependency auto-install.' }
if ($verifyText -notmatch '\$env:Path\s*=\s*"\$\(Split-Path -Parent \$tools\.Node\);\$env:Path"') { throw 'Verification must expose project-local Node to child processes without requiring a shell restart.' }
if ($verifyText -match '\$pnpmCli exec playwright') { throw 'Playwright verification must invoke the pinned package CLI directly.' }
if ($verifyText -notmatch "bin\.'chrome-devtools-mcp'") { throw 'Chrome DevTools verification must resolve the pinned package CLI from package.json.' }
if ($verifyText -notmatch '& \$tools\.Node --test' -or $verifyText -match '--dir \$projectMcp --ignore-workspace test') { throw 'Project Ponytail verification must invoke node --test directly.' }
if ($bootstrapText -notmatch 'originalPonytailConfigBackup') { throw 'Global reruns must preserve the original Ponytail config backup for uninstall.' }
if ($bootstrapText -notmatch 'originalNodeShimBackup') { throw 'Global reruns must preserve a pre-existing Node shim for uninstall.' }
if ($bootstrapText -notmatch 'originalUserPathBefore') { throw 'Global reruns must preserve the pre-install user PATH snapshot.' }
if ($bootstrapText -match 'Chromium \+ Firefox \+ WebKit installed: \$\(-not \$SkipBrowsers\)') { throw 'Install report must inspect browser state instead of echoing the current bootstrap flag.' }
if ($bootstrapText -match '\$Scope -eq ''UserAndProject''.*Global Ponytail') { throw 'Install report must inspect managed global state instead of echoing the current bootstrap scope.' }

$savedModulePath = $env:PSModulePath
try {
    $env:PSModulePath = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\Modules'
    $moduleProbe = & $hostShim -NoLogo -NoProfile -Command 'Join-Path $PSHOME "Modules"' 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0 -or $moduleProbe -notmatch 'PowerShell\\Modules') { throw 'Portable PowerShell host shim did not repair PSModulePath.' }
} finally { $env:PSModulePath = $savedModulePath }

$python = Join-Path $root '.tooling\venvs\serena\Scripts\python.exe'
$runner = Join-Path $root 'scripts\tooling\serena-health-timeout.py'
$pwsh = Join-Path $root '.tooling\runtime\powershell\pwsh.exe'
$oldPreference = $ErrorActionPreference
$timer = [System.Diagnostics.Stopwatch]::StartNew()
try {
    $ErrorActionPreference = 'Continue'
    & $python $runner --timeout 1 -- $pwsh -NoLogo -NoProfile -Command 'Start-Sleep -Seconds 20' 2>&1 | Out-Null
    $timeoutExit = $LASTEXITCODE
} finally {
    $timer.Stop()
    $ErrorActionPreference = $oldPreference
}
if ($timeoutExit -ne 124) { throw "Timeout guard returned $timeoutExit instead of 124." }
if ($timer.Elapsed.TotalSeconds -gt 10) { throw "Timeout guard took $([math]::Round($timer.Elapsed.TotalSeconds, 1)) seconds." }

Write-Host '[PASS] Serena lifecycle hooks are non-blocking and the health timeout kills its process tree.' -ForegroundColor Green
