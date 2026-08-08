[CmdletBinding()]
param(
    [ValidateSet('watch','manual','off')][string]$Profile = 'watch',
    [switch]$SemanticPass,
    [switch]$Stop
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Tooling.Common.psm1') -Force
$root = Get-PrintWorkRoot
$tools = Get-ProjectToolPaths
$stateDir = Ensure-Directory (Join-Path $root '.tooling\state\graphify')
$pidPath = Join-Path $stateDir 'watch.pid.json'
$profilePath = Join-Path $stateDir 'profile.json'

function Stop-Watcher {
    if (-not (Test-Path -LiteralPath $pidPath)) { return }
    try {
        $record = Get-Content -Raw -LiteralPath $pidPath | ConvertFrom-Json
        $process = Get-Process -Id ([int]$record.pid) -ErrorAction SilentlyContinue
        if ($process) {
            $path = $null
            try { $path = $process.Path } catch {}
            if ($path -and $path.StartsWith((Join-Path $root '.tooling'), [System.StringComparison]::OrdinalIgnoreCase)) {
                Stop-Process -Id $process.Id -Force
            }
        }
    } finally { Remove-Item -Force -LiteralPath $pidPath -ErrorAction SilentlyContinue }
}

if ($Stop -or $Profile -in @('manual','off')) { Stop-Watcher }
if ($SemanticPass) { & (Join-Path $PSScriptRoot 'update-graphify.ps1') -ManualSemanticPass }

if ($Profile -eq 'watch' -and -not $Stop) {
    # The project dispatcher and Graphify Git hooks already refresh after edits,
    # commits and checkouts. A second long-lived native watcher races with those
    # updates on Windows and can hold the shared freshness lock indefinitely.
    Stop-Watcher
}

$profileRecord = [ordered]@{
    profile = $Profile
    implementation = 'hooks-and-fingerprint-gate'
    updatedAt = [DateTime]::UtcNow.ToString('o')
    semanticAutoUpdate = $false
}
Write-Utf8NoBomAtomic -Path $profilePath -Content (($profileRecord | ConvertTo-Json) + "`n")
Write-Host "Graphify profile: $Profile; semantic auto-update: disabled"
