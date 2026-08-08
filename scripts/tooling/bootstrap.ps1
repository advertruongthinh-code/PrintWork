[CmdletBinding()]
param(
    [ValidateSet('Project','UserAndProject')]
    [string]$Scope = 'UserAndProject',
    [switch]$SkipBrowsers,
    [switch]$SkipGraphBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Tooling.Common.psm1') -Force -DisableNameChecking
$root = Get-PrintWorkRoot
$lock = Get-ToolingLock
$tools = Get-ProjectToolPaths
$created = New-Object 'System.Collections.Generic.List[string]'
$globalRollback = New-Object 'System.Collections.Generic.List[object]'

function Add-CreatedPath([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { $created.Add([System.IO.Path]::GetFullPath($Path)) }
}

function Remove-ManagedDirectory([string]$Path) {
    $full = [System.IO.Path]::GetFullPath($Path)
    $allowed = @(
        [System.IO.Path]::GetFullPath((Join-Path $root '.tooling')),
        [System.IO.Path]::GetFullPath((Join-Path $env:USERPROFILE '.codex\runtimes')),
        [System.IO.Path]::GetFullPath((Join-Path $env:USERPROFILE '.codex\plugins-sources'))
    )
    if (-not ($allowed | Where-Object { $full.StartsWith($_, [System.StringComparison]::OrdinalIgnoreCase) })) {
        throw "Refusing to remove unmanaged directory: $full"
    }
    if (Test-Path -LiteralPath $full) { Remove-Item -Recurse -Force -LiteralPath $full }
}

function Ensure-ProjectConfig {
    $template = Join-Path $root 'scripts\tooling\templates\codex'
    $codex = Ensure-Directory (Join-Path $root '.codex')
    foreach ($name in @('config.toml','hooks.json')) {
        $source = Join-Path $template $name
        $destination = Join-Path $codex $name
        if (-not (Test-Path -LiteralPath $destination) -or (Get-Sha256 $source) -ne (Get-Sha256 $destination)) {
            Copy-Item -Force -LiteralPath $source -Destination $destination
        }
    }
    & (Join-Path $root 'scripts\tooling\convert-personas.ps1') | Out-Host
}

function Install-PortableNode {
    $runtime = Join-Path $root '.tooling\runtime\node'
    $node = Join-Path $runtime 'node.exe'
    if (Test-Path -LiteralPath $node) {
        $actual = (& $node --version).TrimStart('v')
        if ($actual -ne [string]$lock.runtimes.node.version) {
            Remove-ManagedDirectory $runtime
        } else { return }
    }
    Add-CreatedPath $runtime
    $archive = Join-Path $root ".tooling\cache\downloads\node-$($lock.runtimes.node.version)-win-x64.zip"
    Invoke-VerifiedDownload -Url $lock.runtimes.node.url -Sha256 $lock.runtimes.node.sha256 -Destination $archive | Out-Null
    Expand-SingleRootArchive -Archive $archive -Destination $runtime | Out-Null
    if (-not (Test-Path -LiteralPath $node)) { throw 'Portable Node extraction did not produce node.exe.' }
}

function Install-Uv {
    $runtime = Join-Path $root '.tooling\runtime\uv'
    $uv = Join-Path $runtime 'uv.exe'
    if (Test-Path -LiteralPath $uv) {
        $versionText = & $uv --version
        if ($versionText -match [regex]::Escape([string]$lock.runtimes.uv.version)) { return }
        Remove-ManagedDirectory $runtime
    }
    Add-CreatedPath $runtime
    $archive = Join-Path $root ".tooling\cache\downloads\uv-$($lock.runtimes.uv.version)-win-x64.zip"
    Invoke-VerifiedDownload -Url $lock.runtimes.uv.url -Sha256 $lock.runtimes.uv.sha256 -Destination $archive | Out-Null
    Expand-SingleRootArchive -Archive $archive -Destination $runtime -KeepRoot | Out-Null
    if (-not (Test-Path -LiteralPath $uv)) {
        $nested = Get-ChildItem -Recurse -Filter uv.exe -LiteralPath $runtime | Select-Object -First 1
        if (-not $nested) { throw 'Portable uv extraction did not produce uv.exe.' }
        Copy-Item -Force -LiteralPath $nested.FullName -Destination $uv
    }
}

function Install-PortablePowerShell {
    $runtime = Join-Path $root '.tooling\runtime\powershell'
    $pwsh = Join-Path $runtime 'pwsh.exe'
    $managementModule = Join-Path $runtime 'Modules\Microsoft.PowerShell.Management\Microsoft.PowerShell.Management.psd1'
    if ((Test-Path -LiteralPath $pwsh) -and (Test-Path -LiteralPath $managementModule)) {
        $actual = (& $pwsh -NoLogo -NoProfile -Command '$PSVersionTable.PSVersion.ToString()').Trim()
        if ($actual -eq [string]$lock.runtimes.powershell.version) { return }
    }
    if (Test-Path -LiteralPath $runtime) { Remove-ManagedDirectory $runtime }
    Add-CreatedPath $runtime
    $archive = Join-Path $root ".tooling\cache\downloads\powershell-$($lock.runtimes.powershell.version)-win-x64.zip"
    Invoke-VerifiedDownload -Url $lock.runtimes.powershell.url -Sha256 $lock.runtimes.powershell.sha256 -Destination $archive | Out-Null
    Expand-SingleRootArchive -Archive $archive -Destination $runtime -KeepRoot | Out-Null
    if (-not (Test-Path -LiteralPath $pwsh) -or -not (Test-Path -LiteralPath $managementModule)) {
        throw 'Portable PowerShell extraction did not produce pwsh.exe and its required Core modules.'
    }
}

function Ensure-PythonEnvironment {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$PythonVersion,
        [Parameter(Mandatory)][string]$InputFile,
        [Parameter(Mandatory)][string]$LockFile
    )
    $env:UV_PYTHON_INSTALL_DIR = Join-Path $root '.tooling\runtime\python'
    $env:UV_CACHE_DIR = Join-Path $root '.tooling\cache\uv'
    $env:UV_LINK_MODE = 'copy'
    & $tools.Uv python install $PythonVersion
    if ($LASTEXITCODE -ne 0) { throw "uv could not install Python $PythonVersion." }
    $venv = Join-Path $root ".tooling\venvs\$Name"
    $python = Join-Path $venv 'Scripts\python.exe'
    $create = -not (Test-Path -LiteralPath $python)
    if (-not $create) {
        $actual = (& $python -c 'import platform; print(platform.python_version())').Trim()
        if ($actual -ne $PythonVersion) { Remove-ManagedDirectory $venv; $create = $true }
    }
    if ($create) {
        Add-CreatedPath $venv
        & $tools.Uv venv $venv --python $PythonVersion --python-preference only-managed
        if ($LASTEXITCODE -ne 0) { throw "Could not create $Name virtual environment." }
    }
    if (-not (Test-Path -LiteralPath $LockFile)) {
        & $tools.Uv pip compile $InputFile --python $python --generate-hashes --no-emit-index-url --output-file $LockFile
        if ($LASTEXITCODE -ne 0) { throw "Could not create $LockFile." }
    }
    # uv records the invocation in the header. Keep that useful provenance,
    # but make it clone-portable by replacing this checkout's absolute root.
    $lockText = [System.IO.File]::ReadAllText($LockFile, [System.Text.Encoding]::UTF8)
    $portableLockText = $lockText.Replace($root, '.')
    if ($portableLockText -ne $lockText) { Write-Utf8NoBomAtomic -Path $LockFile -Content $portableLockText }
    & $tools.Uv pip sync $LockFile --python $python --require-hashes
    if ($LASTEXITCODE -ne 0) { throw "Could not sync $Name dependencies." }
}

function Install-PnpmAndNodePackages {
    $prefix = Join-Path $root '.tooling\runtime\pnpm'
    $pnpm = Join-Path $prefix 'pnpm.cmd'
    $nodeDirectory = Split-Path -Parent $tools.Node
    if (-not (($env:Path -split ';') -contains $nodeDirectory)) { $env:Path = "$nodeDirectory;$env:Path" }
    if (-not (Test-Path -LiteralPath $pnpm)) {
        Add-CreatedPath $prefix
        & $tools.Node $tools.Npm install --global --prefix $prefix --ignore-scripts --no-audit --no-fund "pnpm@$($lock.runtimes.pnpm)"
        if ($LASTEXITCODE -ne 0) { throw 'Could not install portable pnpm.' }
    }
    $env:PNPM_HOME = $prefix
    if (-not (($env:Path -split ';') -contains $prefix)) { $env:Path = "$prefix;$env:Path" }
    $env:PNPM_STORE_DIR = Join-Path $root '.tooling\cache\pnpm'
    $env:PUPPETEER_CACHE_DIR = Join-Path $root '.tooling\runtime\puppeteer-browsers'
    $installArgs = @('install','--store-dir',$env:PNPM_STORE_DIR)
    if (Test-Path -LiteralPath (Join-Path $root 'pnpm-lock.yaml')) { $installArgs += '--frozen-lockfile' }
    Push-Location $root
    try {
        & $pnpm @installArgs
        if ($LASTEXITCODE -ne 0) { throw 'pnpm install failed.' }
        if (-not $SkipBrowsers) {
            $env:PLAYWRIGHT_BROWSERS_PATH = Join-Path $root '.tooling\runtime\playwright-browsers'
            & $pnpm exec playwright install chromium firefox webkit
            if ($LASTEXITCODE -ne 0) { throw 'Playwright browser installation failed.' }
        }
    } finally { Pop-Location }
}

function Get-SourceArchive([string]$Name, $Source) {
    $archive = Join-Path $root ".tooling\cache\downloads\$Name-$($Source.commit).zip"
    Invoke-VerifiedDownload -Url $Source.archiveUrl -Sha256 $Source.archiveSha256 -Destination $archive | Out-Null
    return $archive
}

function Install-ProjectVendor {
    $source = $lock.sources.ponytail
    $archive = Get-SourceArchive 'ponytail' $source
    $vendor = Join-Path $root '.tooling\vendor\ponytail'
    $manifest = Join-Path $vendor '.codex-plugin\plugin.json'
    $needsExtract = $true
    if (Test-Path -LiteralPath $manifest) {
        try { $needsExtract = (Get-Content -Raw -LiteralPath $manifest | ConvertFrom-Json).version -ne [string]$source.version } catch { $needsExtract = $true }
    }
    if ($needsExtract) { Expand-SingleRootArchive -Archive $archive -Destination $vendor | Out-Null }
    $mcp = Join-Path $vendor 'ponytail-mcp'
    $mcpLock = Join-Path $root 'scripts\tooling\locks\ponytail-mcp.pnpm-lock.yaml'
    Ensure-Directory (Split-Path -Parent $mcpLock) | Out-Null
    if (Test-Path -LiteralPath $mcpLock) { Copy-Item -Force -LiteralPath $mcpLock -Destination (Join-Path $mcp 'pnpm-lock.yaml') }
    $args = @('--dir',$mcp,'--ignore-workspace','install','--store-dir',(Join-Path $root '.tooling\cache\pnpm'))
    if (Test-Path -LiteralPath (Join-Path $mcp 'pnpm-lock.yaml')) { $args += '--frozen-lockfile' }
    & $tools.Pnpm @args
    if ($LASTEXITCODE -ne 0) { throw 'Ponytail MCP project dependency installation failed.' }
    if (-not (Test-Path -LiteralPath $mcpLock)) { Copy-Item -Force -LiteralPath (Join-Path $mcp 'pnpm-lock.yaml') -Destination $mcpLock }
    & $tools.Pnpm --dir $mcp --ignore-workspace test
    if ($LASTEXITCODE -ne 0) { throw 'Ponytail MCP project tests failed.' }
}

function Backup-GlobalFile([string]$Path, [string]$BackupRoot) {
    if (-not (Test-Path -LiteralPath $Path)) {
        # A new managed file must also participate in rollback.  A null backup
        # tells the catch handler to remove it if the transaction fails.
        $globalRollback.Add([pscustomobject]@{kind='file';path=$Path;backup=$null})
        return $null
    }
    $name = ([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($Path))).TrimEnd('=').Replace('/','_').Replace('+','-') + '.bak'
    $backup = Join-Path $BackupRoot $name
    Copy-Item -Force -LiteralPath $Path -Destination $backup
    $globalRollback.Add([pscustomobject]@{kind='file';path=$Path;backup=$backup})
    return $backup
}

function Invoke-CodexCaptured([string[]]$Arguments) {
    # Windows PowerShell promotes native stderr to ErrorRecord objects. Codex
    # may emit harmless cleanup warnings there even when its exit code is zero.
    $previousPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $lines = @(& codex @Arguments 2>&1)
        $exitCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previousPreference
    }
    return [pscustomobject]@{
        ExitCode = $exitCode
        Output = (($lines | ForEach-Object { [string]$_ }) -join "`n")
    }
}

function Merge-AdhdInstructions([string]$AgentsPath) {
    $start = '<!-- printwork:i-have-adhd:start -->'
    $end = '<!-- printwork:i-have-adhd:end -->'
    $block = @"
$start
## Output style

The reader has ADHD. Shape every response so it can be acted on:

1. Lead with the answer or next action: command, path, or snippet first.
2. Number multi-step work; one bounded action per step.
3. End with one next action doable in under two minutes.
4. Finish the current issue before raising a new one.
5. Restate progress each turn ("step 3 of 5 done").
6. Give time estimates in concrete units, never "a bit".
7. After a change, show what now works.
8. Errors: state location, cause, and fix. No drama.
9. Cap lists at 5 items.
10. No preamble, no recaps, no closers.

Exceptions: explain fully when asked to explain. Confirm before destructive actions. After three failed fixes, stop and name the doubtful assumption. If the request is ambiguous, ask one short question.
$end
"@
    $existing = ''
    if (Test-Path -LiteralPath $AgentsPath) { $existing = [System.IO.File]::ReadAllText($AgentsPath, [System.Text.Encoding]::UTF8) }
    $pattern = '(?s)' + [regex]::Escape($start) + '.*?' + [regex]::Escape($end)
    if ([regex]::IsMatch($existing, $pattern)) { $merged = [regex]::Replace($existing, $pattern, $block.TrimEnd()) }
    else { $merged = $existing.TrimEnd() + "`r`n`r`n" + $block.Trim() + "`r`n" }
    Write-Utf8NoBomAtomic -Path $AgentsPath -Content $merged
}

function Install-ManagedGlobals {
    $codexHome = Join-Path $env:USERPROFILE '.codex'
    $managedDir = Ensure-Directory (Join-Path $codexHome 'managed')
    $managedPath = Join-Path $managedDir 'printwork-tooling.json'
    $existingManifest = $null
    if (Test-Path -LiteralPath $managedPath) { try { $existingManifest = Get-Content -Raw -LiteralPath $managedPath | ConvertFrom-Json } catch {} }
    $stamp = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')
    $backupRoot = Ensure-Directory (Join-Path $codexHome "managed-backups\printwork\$stamp")

    $previousUserPath = [Environment]::GetEnvironmentVariable('Path','User')
    $globalRollback.Add([pscustomobject]@{kind='userPath';value=$previousUserPath})
    $originalUserPathBefore = if ($existingManifest -and ($existingManifest.PSObject.Properties.Name -contains 'userPathBefore')) {
        [string]$existingManifest.userPathBefore
    } else { $previousUserPath }

    $globalNodeRoot = Join-Path $codexHome "runtimes\node\$($lock.runtimes.node.version)"
    if (-not (Test-Path -LiteralPath (Join-Path $globalNodeRoot 'node.exe'))) {
        Add-CreatedPath $globalNodeRoot
        Ensure-Directory (Split-Path -Parent $globalNodeRoot) | Out-Null
        Copy-Item -Recurse -Force -LiteralPath (Join-Path $root '.tooling\runtime\node') -Destination $globalNodeRoot
    }
    $binDir = Ensure-Directory (Join-Path $codexHome 'bin')
    $shim = Join-Path $binDir 'node.cmd'
    $nodeShimBackup = Backup-GlobalFile $shim $backupRoot
    $originalNodeShimBackup = if ($existingManifest -and ($existingManifest.PSObject.Properties.Name -contains 'nodeShimBackup')) {
        $existingManifest.nodeShimBackup
    } elseif ($existingManifest) { $null } else { $nodeShimBackup }
    $shimText = "@echo off`r`n`"%~dp0..\runtimes\node\$($lock.runtimes.node.version)\node.exe`" %*`r`n"
    Write-Utf8NoBomAtomic -Path $shim -Content $shimText
    $segments = @($previousUserPath -split ';' | Where-Object { $_ })
    if (-not ($segments | Where-Object { [string]::Equals($_.TrimEnd('\'), $binDir.TrimEnd('\'), [System.StringComparison]::OrdinalIgnoreCase) })) {
        $newUserPath = (($segments + $binDir) -join ';')
        [Environment]::SetEnvironmentVariable('Path',$newUserPath,'User')
    }
    if (-not (($env:Path -split ';') -contains $binDir)) { $env:Path = "$binDir;$env:Path" }

    $projectAdhd = Join-Path $root '.agents\skills\i-have-adhd'
    $globalAdhd = Join-Path $codexHome 'skills\i-have-adhd'
    $projectDigest = Get-TreeDigest $projectAdhd
    if ((Get-TreeDigest $globalAdhd) -ne $projectDigest) {
        if (Test-Path -LiteralPath $globalAdhd) {
            $skillBackup = Join-Path $backupRoot 'i-have-adhd'
            Copy-Item -Recurse -Force -LiteralPath $globalAdhd -Destination $skillBackup
            $globalRollback.Add([pscustomobject]@{kind='directory';path=$globalAdhd;backup=$skillBackup})
            Remove-Item -Recurse -Force -LiteralPath $globalAdhd
        }
        Ensure-Directory (Split-Path -Parent $globalAdhd) | Out-Null
        Copy-Item -Recurse -Force -LiteralPath $projectAdhd -Destination $globalAdhd
    }
    if ((Get-TreeDigest $globalAdhd) -ne $projectDigest) { throw 'Global and project i-have-adhd digests differ.' }

    $agentsPath = Join-Path $codexHome 'AGENTS.md'
    $agentsBackup = Backup-GlobalFile $agentsPath $backupRoot
    $originalAgentsBackup = if ($existingManifest -and ($existingManifest.PSObject.Properties.Name -contains 'agentsBackup')) {
        $existingManifest.agentsBackup
    } else { $agentsBackup }
    Merge-AdhdInstructions $agentsPath

    $modePath = Join-Path $env:APPDATA 'ponytail\config.json'
    $modeBackup = Backup-GlobalFile $modePath $backupRoot
    $originalPonytailConfigBackup = if ($existingManifest -and ($existingManifest.PSObject.Properties.Name -contains 'ponytailConfigBackup')) {
        $existingManifest.ponytailConfigBackup
    } else { $modeBackup }
    $mode = [ordered]@{}
    if (Test-Path -LiteralPath $modePath) {
        try {
            $oldMode = Get-Content -Raw -LiteralPath $modePath | ConvertFrom-Json
            foreach ($property in $oldMode.PSObject.Properties) { $mode[$property.Name] = $property.Value }
        } catch {}
    }
    $mode['defaultMode'] = 'ultra'
    Write-Utf8NoBomAtomic -Path $modePath -Content (($mode | ConvertTo-Json -Depth 20) + "`n")

    $commit = [string]$lock.sources.ponytail.commit
    $marketRoot = Join-Path $codexHome "plugins-sources\ponytail\$commit"
    $pluginDir = Join-Path $marketRoot 'plugins\ponytail'
    $pluginManifest = Join-Path $pluginDir '.codex-plugin\plugin.json'
    if (-not (Test-Path -LiteralPath $pluginManifest)) {
        Add-CreatedPath $marketRoot
        Ensure-Directory (Split-Path -Parent $pluginDir) | Out-Null
        $ponytailArchive = Get-SourceArchive 'ponytail' $lock.sources.ponytail
        Expand-SingleRootArchive -Archive $ponytailArchive -Destination $pluginDir | Out-Null
    }
    $marketplace = [ordered]@{
        name = 'ponytail'
        interface = [ordered]@{displayName='Ponytail'}
        plugins = @([ordered]@{
            name='ponytail'
            source=[ordered]@{source='local';path='./plugins/ponytail'}
            policy=[ordered]@{installation='AVAILABLE';authentication='ON_INSTALL'}
            category='Productivity'
        })
    }
    $marketPath = Join-Path $marketRoot '.agents\plugins\marketplace.json'
    Write-Utf8NoBomAtomic -Path $marketPath -Content (($marketplace | ConvertTo-Json -Depth 20) + "`n")

    $globalMcp = Join-Path $pluginDir 'ponytail-mcp'
    $mcpLock = Join-Path $root 'scripts\tooling\locks\ponytail-mcp.pnpm-lock.yaml'
    $pnpmCli = Join-Path $root '.tooling\runtime\pnpm\node_modules\pnpm\bin\pnpm.cjs'
    if (Test-Path -LiteralPath $mcpLock) { Copy-Item -Force -LiteralPath $mcpLock -Destination (Join-Path $globalMcp 'pnpm-lock.yaml') }
    & $tools.Node $pnpmCli --dir $globalMcp --ignore-workspace install --frozen-lockfile --config.node-linker=hoisted --store-dir (Join-Path $root '.tooling\cache\pnpm')
    if ($LASTEXITCODE -ne 0) { throw 'Global Ponytail MCP dependency installation failed.' }
    Push-Location $globalMcp
    try { & $tools.Node --test './test/*.test.js' } finally { Pop-Location }
    if ($LASTEXITCODE -ne 0) { throw 'Global Ponytail MCP tests failed.' }

    $marketResult = Invoke-CodexCaptured @('plugin','marketplace','list')
    if ($marketResult.ExitCode -ne 0) { throw "Could not list Codex marketplaces: $($marketResult.Output)" }
    if ($marketResult.Output -notmatch [regex]::Escape($marketRoot)) {
        $addMarketResult = Invoke-CodexCaptured @('plugin','marketplace','add',$marketRoot)
        if ($addMarketResult.ExitCode -ne 0) { throw "Could not add the pinned Ponytail marketplace: $($addMarketResult.Output)" }
    }
    $pluginResult = Invoke-CodexCaptured @('plugin','list')
    if ($pluginResult.ExitCode -ne 0) { throw "Could not list Codex plugins: $($pluginResult.Output)" }
    $pluginList = $pluginResult.Output
    $ponyVersionPattern = [regex]::Escape([string]$lock.sources.ponytail.version)
    if ($pluginList -notmatch "(?m)^ponytail@ponytail\s+installed, enabled\s+$ponyVersionPattern\b") {
        if ($pluginList -match '(?m)^ponytail@ponytail\s+installed') {
            $removeResult = Invoke-CodexCaptured @('plugin','remove','ponytail')
            if ($removeResult.ExitCode -ne 0) { throw "Could not remove the previous Ponytail plugin: $($removeResult.Output)" }
        }
        $addPluginResult = Invoke-CodexCaptured @('plugin','add','ponytail@ponytail')
        if ($addPluginResult.ExitCode -ne 0) { throw "Could not install ponytail@ponytail: $($addPluginResult.Output)" }
    }

    $manifest = [ordered]@{
        schemaVersion=1
        installedAt=[DateTime]::UtcNow.ToString('o')
        project='PrintWork'
        userPathBefore=$originalUserPathBefore
        managedPathEntry=$binDir
        nodeVersion=[string]$lock.runtimes.node.version
        nodeRoot=$globalNodeRoot
        nodeShim=$shim
        nodeShimBackup=$originalNodeShimBackup
        adhdSkill=$globalAdhd
        adhdDigest=$projectDigest
        agentsPath=$agentsPath
        agentsBackup=$originalAgentsBackup
        ponytailConfig=$modePath
        ponytailConfigBackup=$originalPonytailConfigBackup
        ponytailMarketplace='ponytail'
        ponytailMarketplaceRoot=$marketRoot
        ponytailPlugin='ponytail@ponytail'
    }
    foreach ($propertyName in @(
        'bunVersion','bunRoot','bunShim','bunShimBackup',
        'solAdvisorMarketplace','solAdvisorMarketplaceRoot','solAdvisorPlugin','solAdvisorCommit'
    )) {
        if ($existingManifest -and ($existingManifest.PSObject.Properties.Name -contains $propertyName)) {
            $manifest[$propertyName] = $existingManifest.$propertyName
        }
    }
    Write-Utf8NoBomAtomic -Path $managedPath -Content (($manifest | ConvertTo-Json -Depth 20) + "`n")
}

function Write-InstallReport {
    $serenaState = $null
    $graphState = $null
    try { $serenaState = Get-Content -Raw -LiteralPath (Join-Path $root '.serena\language-state.json') | ConvertFrom-Json } catch {}
    try { $graphState = Get-Content -Raw -LiteralPath (Join-Path $root '.tooling\state\graphify\freshness.json') | ConvertFrom-Json } catch {}
    $skills = @(Get-ChildItem -Directory -LiteralPath (Join-Path $root '.agents\skills'))
    $browserRoot = Join-Path $root '.tooling\runtime\playwright-browsers'
    $browsersInstalled = (@('chromium','firefox','webkit') | Where-Object {
        @(Get-ChildItem -Directory -LiteralPath $browserRoot -Filter "$_-*" -ErrorAction SilentlyContinue).Count -gt 0
    }).Count -eq 3
    $globalManagedPath = Join-Path $env:USERPROFILE '.codex\managed\printwork-tooling.json'
    $globalManaged = Test-Path -LiteralPath $globalManagedPath
    $managedPathEntry = Join-Path $env:USERPROFILE '.codex\bin'
    $userPathHasManagedEntry = @([Environment]::GetEnvironmentVariable('Path','User') -split ';' | Where-Object {
        $_ -and [string]::Equals($_.TrimEnd('\'),$managedPathEntry.TrimEnd('\'),[System.StringComparison]::OrdinalIgnoreCase)
    }).Count -eq 1
    $graphFresh = $false
    try {
        & (Join-Path $PSScriptRoot 'update-graphify.ps1') -CheckOnly *> $null
        $graphFresh = $LASTEXITCODE -eq 0
    } catch { $graphFresh = $false }
    $report = @"
# PrintWork tooling install report

- Generated: $([DateTime]::UtcNow.ToString('u'))
- Scope: $Scope
- Git: initialized; no commit created by bootstrap
- Node.js: $($lock.runtimes.node.version), SHA-256 verified
- Bun: $($lock.runtimes.bun.version), SHA-256 verified; required by Sol Advisor MCP
- uv: $($lock.runtimes.uv.version), SHA-256 verified
- PowerShell: $($lock.runtimes.powershell.version) portable, SHA-256 verified
- Python/Serena: $($lock.runtimes.pythonSerena) / serena-agent $($lock.python.'serena-agent')
- Python/Graphify: $($lock.runtimes.pythonGraphify) / graphifyy[all] $($lock.python.graphifyy)
- pnpm: $($lock.runtimes.pnpm)
- Playwright: $($lock.npm.playwright.version), Chromium + Firefox + WebKit installed: $browsersInstalled
- Chrome DevTools MCP: $($lock.npm.'chrome-devtools-mcp'.version), isolated project profile, usage statistics disabled
- Agent skills: $($skills.Count) total; 24 addyosmani skills, 6 Ponytail skills, ADHD, Impeccable, Graphify
- Personas: code-reviewer, test-engineer, security-auditor, web-performance-auditor (read-only)
- Project MCP: Serena, Graphify, Chrome DevTools; Ponytail MCP intentionally not registered
- Project hooks: one dispatcher per event; simplify-ignore and hosted WebFetch cache disabled
- Serena languages: $(if($serenaState){$serenaState.languages -join ', '}else{'not generated'})
- Serena reload required: $(Test-Path -LiteralPath (Join-Path $root '.serena\restart-required.json'))
- Graphify code freshness: $(if($graphFresh){'fresh'}elseif($graphState){'stale'}else{'not built'})
- Graphify semantic status: $(if($graphState){$graphState.semanticStatus}else{'not-built'})
- Graphify profile: watch
- Global ADHD: $(if($globalManaged){'installed, always-on marker managed'}else{'not managed by PrintWork'})
- Global Ponytail: $(if($globalManaged){'ponytail@ponytail installed from pinned local snapshot; defaultMode ultra'}else{'not managed by PrintWork'})
- Sol Advisor: $(if($globalManaged){'plugin installed from pinned project snapshot; adapters restricted to project scope'}else{'run install-sol-advisor.ps1 to register the project plugin'})
- User PATH marker: $(if($userPathHasManagedEntry){'~/.codex/bin (exactly once)'}else{'not installed'})
- Ponytail MCP: dependencies installed and tests passed in project$(if($globalManaged){' and global'}else{''}); registration absent

Run `powershell -ExecutionPolicy Bypass -File .\scripts\tooling\verify.ps1` for detailed evidence.
"@
    Write-Utf8NoBomAtomic -Path (Join-Path $root '.tooling\reports\INSTALL-REPORT.md') -Content ($report.TrimEnd() + "`n")
}

try {
    Write-Host 'PrintWork tooling bootstrap: project configuration' -ForegroundColor Cyan
    if (-not (Test-Path -LiteralPath (Join-Path $root '.git'))) { & git -C $root init --initial-branch=main | Out-Host }
    Ensure-ProjectConfig
    Install-PortableNode
    Install-Uv
    Install-PortablePowerShell
    $env:SERENA_HOME = Join-Path $root '.tooling\state\serena-home'
    foreach ($runtimeBin in @((Split-Path -Parent $tools.Node),(Split-Path -Parent $tools.Uv),(Split-Path -Parent $tools.Pwsh))) {
        if (-not (($env:Path -split ';') -contains $runtimeBin)) { $env:Path = "$runtimeBin;$env:Path" }
    }
    Ensure-PythonEnvironment -Name 'serena' -PythonVersion $lock.runtimes.pythonSerena -InputFile (Join-Path $root 'scripts\tooling\requirements\serena.in') -LockFile (Join-Path $root 'scripts\tooling\requirements\serena.lock')
    Ensure-PythonEnvironment -Name 'graphify' -PythonVersion $lock.runtimes.pythonGraphify -InputFile (Join-Path $root 'scripts\tooling\requirements\graphify.in') -LockFile (Join-Path $root 'scripts\tooling\requirements\graphify.lock')
    Install-PnpmAndNodePackages
    Install-ProjectVendor

    $serenaSync = Join-Path $root 'scripts\tooling\sync-serena-languages.ps1'
    $projectPwsh = Join-Path $root 'scripts\tooling\project-pwsh.cmd'
    & $projectPwsh -NoLogo -NoProfile -ExecutionPolicy Bypass -File $serenaSync | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Serena language synchronization failed.' }
    if (Test-Path -LiteralPath (Join-Path $root '.serena\restart-required.json')) {
        throw 'Serena health-check did not verify reload; global installation was not started.'
    }
    if (-not $SkipGraphBuild) {
        & (Join-Path $root 'scripts\tooling\update-graphify.ps1') | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Graphify initial update failed.' }
        & $tools.Graphify hook install
        if ($LASTEXITCODE -ne 0) { throw 'Graphify Git hook installation failed.' }
        & (Join-Path $root 'scripts\tooling\set-graphify-profile.ps1') -Profile watch | Out-Host
    }

    if ($Scope -eq 'UserAndProject') {
        Write-Host 'PrintWork tooling bootstrap: managed user scope' -ForegroundColor Cyan
        Install-ManagedGlobals
        & (Join-Path $PSScriptRoot 'install-sol-advisor.ps1')
        if ($LASTEXITCODE -ne 0) { throw 'Sol Advisor installation failed.' }
    }
    Write-InstallReport
    Write-Host 'Bootstrap completed. Run scripts/tooling/verify.ps1, then restart Codex.' -ForegroundColor Green
} catch {
    Write-Host ("Bootstrap failed: " + $_.Exception.Message) -ForegroundColor Red
    for ($rollbackIndex = $globalRollback.Count - 1; $rollbackIndex -ge 0; $rollbackIndex--) {
        $operation = $globalRollback[$rollbackIndex]
        try {
            if ($operation.kind -eq 'userPath') { [Environment]::SetEnvironmentVariable('Path',$operation.value,'User') }
            elseif ($operation.kind -eq 'file') {
                if ($operation.backup -and (Test-Path -LiteralPath $operation.backup)) { Copy-Item -Force -LiteralPath $operation.backup -Destination $operation.path }
                elseif (Test-Path -LiteralPath $operation.path) { Remove-Item -Force -LiteralPath $operation.path }
            } elseif ($operation.kind -eq 'directory') {
                if (Test-Path -LiteralPath $operation.path) { Remove-Item -Recurse -Force -LiteralPath $operation.path }
                if ($operation.backup -and (Test-Path -LiteralPath $operation.backup)) { Copy-Item -Recurse -Force -LiteralPath $operation.backup -Destination $operation.path }
            }
        } catch {}
    }
    for ($createdIndex = $created.Count - 1; $createdIndex -ge 0; $createdIndex--) {
        $path = $created[$createdIndex]
        try { if (Test-Path -LiteralPath $path) { Remove-ManagedDirectory $path } } catch {}
    }
    throw
}
