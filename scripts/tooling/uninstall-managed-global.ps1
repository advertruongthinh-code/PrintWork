[CmdletBinding(SupportsShouldProcess=$true, ConfirmImpact='High')]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Tooling.Common.psm1') -Force -DisableNameChecking
$manifestPath = Join-Path $env:USERPROFILE '.codex\managed\printwork-tooling.json'
if (-not (Test-Path -LiteralPath $manifestPath)) { Write-Host 'No PrintWork-managed global installation found.'; exit 0 }
$managed = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json

if ($PSCmdlet.ShouldProcess('ponytail@ponytail','Remove managed Codex plugin')) {
    & codex plugin remove ponytail 2>$null | Out-Host
    & codex plugin marketplace remove $managed.ponytailMarketplace 2>$null | Out-Host
}

if ($PSCmdlet.ShouldProcess($managed.agentsPath,'Remove only the managed ADHD marker block')) {
    if (Test-Path -LiteralPath $managed.agentsPath) {
        $text = [System.IO.File]::ReadAllText($managed.agentsPath,[System.Text.Encoding]::UTF8)
        $pattern = '(?s)\r?\n?<!-- printwork:i-have-adhd:start -->.*?<!-- printwork:i-have-adhd:end -->\r?\n?'
        $text = [regex]::Replace($text,$pattern,"`r`n").TrimEnd() + "`r`n"
        Write-Utf8NoBomAtomic -Path $managed.agentsPath -Content $text
    }
}

if ($PSCmdlet.ShouldProcess($managed.adhdSkill,'Remove managed global ADHD skill when unchanged')) {
    if ((Get-TreeDigest $managed.adhdSkill) -eq [string]$managed.adhdDigest) {
        Remove-Item -Recurse -Force -LiteralPath $managed.adhdSkill
    } else { Write-Warning 'Global ADHD skill was modified after install; left in place.' }
}

if ($PSCmdlet.ShouldProcess($managed.ponytailConfig,'Restore only Ponytail defaultMode')) {
    if (Test-Path -LiteralPath $managed.ponytailConfig) {
        $current = Get-Content -Raw -LiteralPath $managed.ponytailConfig | ConvertFrom-Json
        $previousHasMode = $false
        $previousMode = $null
        if ($managed.ponytailConfigBackup -and (Test-Path -LiteralPath $managed.ponytailConfigBackup)) {
            try {
                $previous = Get-Content -Raw -LiteralPath $managed.ponytailConfigBackup | ConvertFrom-Json
                $previousHasMode = $previous.PSObject.Properties.Name -contains 'defaultMode'
                if ($previousHasMode) { $previousMode = $previous.defaultMode }
            } catch {}
        }
        if ($previousHasMode) { $current.defaultMode = $previousMode }
        else { $current.PSObject.Properties.Remove('defaultMode') }
        if (-not $managed.ponytailConfigBackup -and $current.PSObject.Properties.Count -eq 0) {
            Remove-Item -Force -LiteralPath $managed.ponytailConfig
        } else {
            Write-Utf8NoBomAtomic -Path $managed.ponytailConfig -Content (($current | ConvertTo-Json -Depth 20) + "`n")
        }
    }
}

if ($PSCmdlet.ShouldProcess('User PATH','Remove only the managed ~/.codex/bin entry')) {
    $path = [Environment]::GetEnvironmentVariable('Path','User')
    $segments = @($path -split ';' | Where-Object { $_ -and -not [string]::Equals($_.TrimEnd('\'),([string]$managed.managedPathEntry).TrimEnd('\'),[System.StringComparison]::OrdinalIgnoreCase) })
    [Environment]::SetEnvironmentVariable('Path',($segments -join ';'),'User')
}

if ($managed.nodeShim -and $PSCmdlet.ShouldProcess($managed.nodeShim,'Restore or remove managed Node shim')) {
    if (($managed.PSObject.Properties.Name -contains 'nodeShimBackup') -and $managed.nodeShimBackup -and (Test-Path -LiteralPath $managed.nodeShimBackup)) {
        Copy-Item -Force -LiteralPath $managed.nodeShimBackup -Destination $managed.nodeShim
    } elseif (Test-Path -LiteralPath $managed.nodeShim) {
        Remove-Item -Force -LiteralPath $managed.nodeShim
    }
}

foreach ($path in @($managed.nodeRoot,$managed.ponytailMarketplaceRoot)) {
    if ($path -and $PSCmdlet.ShouldProcess($path,'Remove managed path')) {
        if (Test-Path -LiteralPath $path) {
            $item = Get-Item -LiteralPath $path
            if ($item.PSIsContainer) { Remove-Item -Recurse -Force -LiteralPath $path } else { Remove-Item -Force -LiteralPath $path }
        }
    }
}
if ($PSCmdlet.ShouldProcess($manifestPath,'Remove managed manifest')) { Remove-Item -Force -LiteralPath $manifestPath }
Write-Host 'Removed only PrintWork-managed global components. Project tooling was not changed.'
