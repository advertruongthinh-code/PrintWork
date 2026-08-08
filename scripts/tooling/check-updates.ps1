[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Tooling.Common.psm1') -Force -DisableNameChecking
$lock = Get-ToolingLock
$headers = @{'User-Agent'='PrintWork-tooling-update-check';'Accept'='application/vnd.github+json'}

Write-Host 'Report only: no lockfile or installation will be modified.' -ForegroundColor Cyan
foreach ($property in $lock.sources.PSObject.Properties) {
    $name = $property.Name
    $source = $property.Value
    $latest = $null
    try { $latest = Invoke-RestMethod -Headers $headers -Uri "https://api.github.com/repos/$($source.repo)/releases/latest" } catch {}
    if ($latest) {
        $status = if([string]$latest.tag_name -eq [string]$source.ref){'current'}else{'update available'}
        Write-Host ("{0}: locked={1}; latest={2}; {3}" -f $name,$source.ref,$latest.tag_name,$status)
    } else {
        $repo = Invoke-RestMethod -Headers $headers -Uri "https://api.github.com/repos/$($source.repo)"
        $commit = Invoke-RestMethod -Headers $headers -Uri "https://api.github.com/repos/$($source.repo)/commits/$($repo.default_branch)"
        $status = if([string]$commit.sha -eq [string]$source.commit){'current'}else{'new commit available'}
        Write-Host ("{0}: locked={1}; head={2}; {3}" -f $name,$source.commit,$commit.sha,$status)
    }
}
foreach ($name in @('playwright','chrome-devtools-mcp','pnpm','impeccable')) {
    $encoded = [uri]::EscapeDataString($name)
    $latest = Invoke-RestMethod -Uri "https://registry.npmjs.org/$encoded/latest"
    $locked = if($lock.npm.PSObject.Properties.Name -contains $name){$lock.npm.$name.version}elseif($name -eq 'impeccable'){$lock.sources.impeccable.packageVersion}else{'n/a'}
    Write-Host ("npm {0}: locked={1}; latest={2}" -f $name,$locked,$latest.version)
}
foreach ($name in @('serena-agent','graphifyy')) {
    $latest = Invoke-RestMethod -Uri "https://pypi.org/pypi/$name/json"
    $locked = $lock.python.$name
    Write-Host ("PyPI {0}: locked={1}; latest={2}" -f $name,$locked,$latest.info.version)
}
$bunLatest = Invoke-RestMethod -Headers $headers -Uri 'https://api.github.com/repos/oven-sh/bun/releases/latest'
Write-Host ("Bun: locked={0}; latest={1}" -f $lock.runtimes.bun.version,([string]$bunLatest.tag_name).TrimStart('bun-v'))
