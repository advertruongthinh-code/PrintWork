[CmdletBinding()]
param([switch]$SkipTests)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Tooling.Common.psm1') -Force -DisableNameChecking

$root = Get-PrintWorkRoot
$lock = Get-ToolingLock
$tools = Get-ProjectToolPaths
$source = $lock.sources.solAdvisor
$codexHome = Join-Path $env:USERPROFILE '.codex'
$managedPath = Join-Path $codexHome 'managed\printwork-tooling.json'
$previousUserPath = [Environment]::GetEnvironmentVariable('Path', 'User')
$manifestBackup = if (Test-Path -LiteralPath $managedPath) { Get-Content -Raw -LiteralPath $managedPath } else { $null }
$pluginWasInstalled = $false
$marketplaceWasAdded = $false
$globalBunWasCreated = $false
$bunShimBackup = $null

function Invoke-CodexCaptured([string[]]$Arguments) {
    $previousPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $lines = @(& codex @Arguments 2>&1)
        $exitCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previousPreference
    }
    [pscustomobject]@{ ExitCode = $exitCode; Output = (($lines | ForEach-Object { [string]$_ }) -join "`n") }
}

function Install-ProjectBun {
    $runtime = Split-Path -Parent $tools.Bun
    if (Test-Path -LiteralPath $tools.Bun) {
        $actual = (& $tools.Bun --version).Trim()
        if ($actual -eq [string]$lock.runtimes.bun.version) { return }
        $full = [System.IO.Path]::GetFullPath($runtime)
        $allowed = [System.IO.Path]::GetFullPath((Join-Path $root '.tooling\runtime\bun'))
        if (-not [string]::Equals($full, $allowed, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing to replace unmanaged Bun runtime: $full"
        }
        Remove-Item -Recurse -Force -LiteralPath $full
    }

    $archive = Join-Path $root ".tooling\cache\downloads\bun-$($lock.runtimes.bun.version)-windows-x64.zip"
    Invoke-VerifiedDownload -Url $lock.runtimes.bun.url -Sha256 $lock.runtimes.bun.sha256 -Destination $archive | Out-Null
    Expand-SingleRootArchive -Archive $archive -Destination $runtime | Out-Null
    if (-not (Test-Path -LiteralPath $tools.Bun)) { throw 'Bun archive did not produce bun.exe.' }
    $actual = (& $tools.Bun --version).Trim()
    if ($actual -ne [string]$lock.runtimes.bun.version) { throw "Unexpected Bun version: $actual" }
}

function Install-UserBunBridge {
    $binDir = Ensure-Directory (Join-Path $codexHome 'bin')
    $globalRoot = Join-Path $codexHome "runtimes\bun\$($lock.runtimes.bun.version)"
    $globalExe = Join-Path $globalRoot 'bun.exe'
    if (-not (Test-Path -LiteralPath $globalExe)) {
        Ensure-Directory (Split-Path -Parent $globalRoot) | Out-Null
        Copy-Item -Recurse -Force -LiteralPath (Split-Path -Parent $tools.Bun) -Destination $globalRoot
        $script:globalBunWasCreated = $true
    }
    $actual = (& $globalExe --version).Trim()
    if ($actual -ne [string]$lock.runtimes.bun.version) { throw "Unexpected user-local Bun version: $actual" }

    $shim = Join-Path $binDir 'bun.cmd'
    $managedOwnsShim = $false
    if (Test-Path -LiteralPath $managedPath) {
        try {
            $managedState = Get-Content -Raw -LiteralPath $managedPath | ConvertFrom-Json
            $managedOwnsShim = ($managedState.PSObject.Properties.Name -contains 'bunShim') -and
                [string]::Equals([string]$managedState.bunShim, $shim, [System.StringComparison]::OrdinalIgnoreCase)
        } catch {}
    }
    if ((Test-Path -LiteralPath $shim) -and -not $managedOwnsShim) {
        $backupRoot = Ensure-Directory (Join-Path $codexHome ("managed-backups\printwork\" + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')))
        $script:bunShimBackup = Join-Path $backupRoot 'bun.cmd.bak'
        Copy-Item -Force -LiteralPath $shim -Destination $script:bunShimBackup
    }
    $shimText = "@echo off`r`n`"%~dp0..\runtimes\bun\$($lock.runtimes.bun.version)\bun.exe`" %*`r`n"
    Write-Utf8NoBomAtomic -Path $shim -Content $shimText

    $segments = @($previousUserPath -split ';' | Where-Object { $_ })
    if (-not ($segments | Where-Object { [string]::Equals($_.TrimEnd('\'), $binDir.TrimEnd('\'), [System.StringComparison]::OrdinalIgnoreCase) })) {
        [Environment]::SetEnvironmentVariable('Path', (($segments + $binDir) -join ';'), 'User')
    }
    if (-not (($env:Path -split ';') | Where-Object { [string]::Equals($_.TrimEnd('\'), $binDir.TrimEnd('\'), [System.StringComparison]::OrdinalIgnoreCase) })) {
        $env:Path = "$binDir;$env:Path"
    }
    [pscustomobject]@{ BinDir = $binDir; Root = $globalRoot; Shim = $shim }
}

function Install-PinnedMarketplace {
    $archive = Join-Path $root ".tooling\cache\downloads\sol-advisor-$($source.commit).zip"
    Invoke-VerifiedDownload -Url $source.archiveUrl -Sha256 $source.archiveSha256 -Destination $archive | Out-Null
    $vendor = Join-Path $root '.tooling\vendor\sol-advisor'
    $statePath = Join-Path $root '.tooling\state\sol-advisor.json'
    $currentCommit = $null
    if (Test-Path -LiteralPath $statePath) {
        try { $currentCommit = (Get-Content -Raw -LiteralPath $statePath | ConvertFrom-Json).commit } catch {}
    }
    if ($currentCommit -ne [string]$source.commit -or -not (Test-Path -LiteralPath (Join-Path $vendor '.agents\plugins\marketplace.json'))) {
        Expand-SingleRootArchive -Archive $archive -Destination $vendor | Out-Null
        Write-Utf8NoBomAtomic -Path $statePath -Content (([ordered]@{
            commit = [string]$source.commit
            archiveSha256 = [string]$source.archiveSha256
        } | ConvertTo-Json) + "`n")
    }

    $pluginRoot = Join-Path $vendor 'plugins\sol-advisor'
    $pluginManifest = Join-Path $pluginRoot '.codex-plugin\plugin.json'
    if (-not (Test-Path -LiteralPath $pluginManifest)) { throw 'Pinned Sol Advisor snapshot is missing its Codex manifest.' }
    $version = [string](Get-Content -Raw -LiteralPath $pluginManifest | ConvertFrom-Json).version
    if ($version -ne [string]$source.version) { throw "Sol Advisor version mismatch: $version" }

    if ([System.Environment]::OSVersion.Platform -eq [System.PlatformID]::Win32NT) {
        $patch = Join-Path $root 'scripts\tooling\patches\sol-advisor-windows.patch'
        Push-Location $root
        try {
            & git apply --check --whitespace=error-all --directory=.tooling/vendor/sol-advisor $patch 2>$null
            if ($LASTEXITCODE -eq 0) {
                & git apply --whitespace=error-all --directory=.tooling/vendor/sol-advisor $patch
                if ($LASTEXITCODE -ne 0) { throw 'Could not apply the Sol Advisor Windows compatibility patch.' }
            } else {
                & git apply --reverse --check --directory=.tooling/vendor/sol-advisor $patch 2>$null
                if ($LASTEXITCODE -ne 0) { throw 'The Sol Advisor Windows patch does not match the locked upstream source.' }
            }
        } finally { Pop-Location }
        $serverText = Get-Content -Raw -LiteralPath (Join-Path $pluginRoot 'mcp\server.ts')
        if ($serverText -notmatch 'process\.platform!=="win32"&&\(st\.mode&0o077\)') {
            throw 'The Sol Advisor Windows compatibility patch was not observed after apply.'
        }
    }

    if (-not $SkipTests) {
        if ([System.Environment]::OSVersion.Platform -eq [System.PlatformID]::Win32NT) {
            $smoke = Join-Path $root 'scripts\tooling\tests\sol-advisor-windows-smoke.ts'
            & $tools.Bun $smoke (Join-Path $pluginRoot 'mcp\server.ts') | Out-Host
            if ($LASTEXITCODE -ne 0) { throw 'Sol Advisor Windows MCP smoke test failed.' }
        } else {
            Push-Location $vendor
            try { & $tools.Bun test 'plugins/sol-advisor/mcp/server.test.ts' 'tools/cursor-local.test.ts' | Out-Host } finally { Pop-Location }
            if ($LASTEXITCODE -ne 0) { throw 'Sol Advisor Bun tests failed.' }
        }
    }

    $marketResult = Invoke-CodexCaptured @('plugin', 'marketplace', 'list')
    if ($marketResult.ExitCode -ne 0) { throw "Could not list Codex marketplaces: $($marketResult.Output)" }
    $marketLine = @($marketResult.Output -split "`r?`n" | Where-Object { $_ -match '^sol-advisor\s+' }) | Select-Object -First 1
    if ($marketLine) {
        if ($marketLine -notmatch [regex]::Escape($vendor)) {
            throw "An unmanaged sol-advisor marketplace already exists: $marketLine"
        }
    } else {
        $addMarket = Invoke-CodexCaptured @('plugin', 'marketplace', 'add', $vendor)
        if ($addMarket.ExitCode -ne 0) { throw "Could not add pinned Sol Advisor marketplace: $($addMarket.Output)" }
        $script:marketplaceWasAdded = $true
    }

    $pluginResult = Invoke-CodexCaptured @('plugin', 'list', '--json')
    if ($pluginResult.ExitCode -ne 0) { throw "Could not list Codex plugins: $($pluginResult.Output)" }
    $plugins = $pluginResult.Output | ConvertFrom-Json
    $installed = @($plugins.installed | Where-Object { $_.pluginId -eq 'sol-advisor@sol-advisor' }) | Select-Object -First 1
    if ($installed) {
        $installedPath = [System.IO.Path]::GetFullPath([string]$installed.source.path)
        $expectedPath = [System.IO.Path]::GetFullPath($pluginRoot)
        if (-not [string]::Equals($installedPath, $expectedPath, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "An unmanaged Sol Advisor plugin is already installed from $installedPath"
        }
        if (-not $installed.enabled -or [string]$installed.version -ne [string]$source.version) {
            $remove = Invoke-CodexCaptured @('plugin', 'remove', 'sol-advisor')
            if ($remove.ExitCode -ne 0) { throw "Could not replace Sol Advisor plugin: $($remove.Output)" }
            $installed = $null
        }
    }
    if (-not $installed) {
        $addPlugin = Invoke-CodexCaptured @('plugin', 'add', 'sol-advisor@sol-advisor', '--json')
        if ($addPlugin.ExitCode -ne 0) { throw "Could not install sol-advisor@sol-advisor: $($addPlugin.Output)" }
        $script:pluginWasInstalled = $true
    }
    [pscustomobject]@{ Vendor = $vendor; PluginRoot = $pluginRoot }
}

function Update-ManagedManifest($Bridge, $Marketplace) {
    $manifest = [ordered]@{}
    if (Test-Path -LiteralPath $managedPath) {
        $existing = Get-Content -Raw -LiteralPath $managedPath | ConvertFrom-Json
        foreach ($property in $existing.PSObject.Properties) { $manifest[$property.Name] = $property.Value }
    } else {
        $manifest['schemaVersion'] = 1
        $manifest['installedAt'] = [DateTime]::UtcNow.ToString('o')
        $manifest['project'] = 'PrintWork'
        $manifest['userPathBefore'] = $previousUserPath
        $manifest['managedPathEntry'] = $Bridge.BinDir
    }
    $existingBunBackupPresent = $manifest.Contains('bunShimBackup')
    $existingBunBackup = if ($existingBunBackupPresent) { $manifest['bunShimBackup'] } else { $null }
    $manifest['bunVersion'] = [string]$lock.runtimes.bun.version
    $manifest['bunRoot'] = $Bridge.Root
    $manifest['bunShim'] = $Bridge.Shim
    $manifest['bunShimBackup'] = if ($existingBunBackupPresent) { $existingBunBackup } else { $bunShimBackup }
    $manifest['solAdvisorMarketplace'] = 'sol-advisor'
    $manifest['solAdvisorMarketplaceRoot'] = $Marketplace.Vendor
    $manifest['solAdvisorPlugin'] = 'sol-advisor@sol-advisor'
    $manifest['solAdvisorCommit'] = [string]$source.commit
    Write-Utf8NoBomAtomic -Path $managedPath -Content (($manifest | ConvertTo-Json -Depth 20) + "`n")
}

try {
    Install-ProjectBun
    $bridge = Install-UserBunBridge
    $marketplace = Install-PinnedMarketplace
    Update-ManagedManifest -Bridge $bridge -Marketplace $marketplace

    $userAdapters = @(Get-ChildItem -LiteralPath (Join-Path $codexHome 'agents') -Filter 'sol-advisor-*.toml' -File -ErrorAction SilentlyContinue)
    if ($userAdapters.Count -gt 0) { throw 'Sol Advisor user-scope adapters exist; project scope cannot be guaranteed.' }
    Write-Host 'Sol Advisor plugin installed from the pinned project snapshot.' -ForegroundColor Green
    Write-Host 'Restart Codex, then run $sol-advisor:setup and select Codex project scope.' -ForegroundColor Yellow
} catch {
    if ($pluginWasInstalled) { & codex plugin remove sol-advisor 2>$null | Out-Null }
    if ($marketplaceWasAdded) { & codex plugin marketplace remove sol-advisor 2>$null | Out-Null }
    if ($globalBunWasCreated) {
        $globalRoot = Join-Path $codexHome "runtimes\bun\$($lock.runtimes.bun.version)"
        if (Test-Path -LiteralPath $globalRoot) { Remove-Item -Recurse -Force -LiteralPath $globalRoot }
    }
    $shim = Join-Path $codexHome 'bin\bun.cmd'
    if ($bunShimBackup -and (Test-Path -LiteralPath $bunShimBackup)) { Copy-Item -Force -LiteralPath $bunShimBackup -Destination $shim }
    elseif (Test-Path -LiteralPath $shim) { Remove-Item -Force -LiteralPath $shim }
    [Environment]::SetEnvironmentVariable('Path', $previousUserPath, 'User')
    if ($null -ne $manifestBackup) { Write-Utf8NoBomAtomic -Path $managedPath -Content $manifestBackup }
    elseif (Test-Path -LiteralPath $managedPath) { Remove-Item -Force -LiteralPath $managedPath }
    throw
}
