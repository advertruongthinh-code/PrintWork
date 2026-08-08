[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))

$updatePath = Join-Path $root 'scripts\tooling\update-graphify.ps1'
$gatePath = Join-Path $root 'scripts\tooling\test-graphify-freshness.ps1'
$wrapperPath = Join-Path $root 'scripts\tooling\invoke-graphify.ps1'
$mcpPath = Join-Path $root 'scripts\tooling\mcp\graphify.ps1'
$agentPath = Join-Path $root 'AGENTS.md'

foreach ($path in @($updatePath, $gatePath, $wrapperPath, $mcpPath, $agentPath)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Graphify query boundary file is missing: $path" }
}

$updateText = Get-Content -Raw -LiteralPath $updatePath
$gateText = Get-Content -Raw -LiteralPath $gatePath
$wrapperText = Get-Content -Raw -LiteralPath $wrapperPath
$mcpText = Get-Content -Raw -LiteralPath $mcpPath
$agentText = Get-Content -Raw -LiteralPath $agentPath

if ($updateText -notmatch 'MarkDirty' -or $updateText -notmatch 'dirty\.json') { throw 'Graphify update must track a dirty marker.' }
if ($updateText -notmatch 'File\]::Open\(\$lockPath, ''OpenOrCreate'', ''ReadWrite'', ''None''\)') { throw 'Graphify update must keep its exclusive update lock.' }
if ($gateText -notmatch '-CheckOnly' -or $gateText -notmatch '\$Repair') { throw 'Graphify freshness gate must check first and repair only when requested.' }
if ($wrapperText -notmatch 'test-graphify-freshness\.ps1' -or $wrapperText -notmatch 'if \(\$freshnessExit -ne 0\)') { throw 'Graphify CLI wrapper must block the command when freshness repair fails.' }
if ($mcpText -notmatch 'test-graphify-freshness\.ps1' -or $mcpText -notmatch 'if \(\$freshnessExit -ne 0\)') { throw 'Graphify MCP startup must block when freshness repair fails.' }
if ($agentText -notmatch 'invoke-graphify\.ps1') { throw 'Project instructions must direct Graphify CLI queries through the freshness wrapper.' }

& $updatePath -MarkDirty -DirtyReason 'graphify-query-boundary-test' *> $null
if ($LASTEXITCODE -ne 0) { throw 'Could not mark Graphify dirty for the boundary test.' }
& $gatePath -Repair *> $null
if ($LASTEXITCODE -ne 0) { throw 'Graphify freshness gate did not repair a dirty graph.' }
$status = (& $updatePath -CheckOnly | ConvertFrom-Json)
if (-not $status.codeFresh -or $status.dirtyMarker) { throw 'Graphify query boundary left the graph dirty after repair.' }

Write-Host '[PASS] Graphify query boundary repairs exactly through the shared freshness gate and blocks unsafe startup.' -ForegroundColor Green
