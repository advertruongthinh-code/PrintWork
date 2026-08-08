[CmdletBinding()]
param(
    [string]$SourceDirectory,
    [string]$DestinationDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Tooling.Common.psm1') -Force -DisableNameChecking
$root = Get-PrintWorkRoot
if (-not $SourceDirectory) { $SourceDirectory = Join-Path $root '.agents\vendor\agent-skills\personas' }
if (-not $DestinationDirectory) { $DestinationDirectory = Join-Path $root '.codex\agents' }
Ensure-Directory $DestinationDirectory | Out-Null

$expected = @('code-reviewer','test-engineer','security-auditor','web-performance-auditor')
foreach ($name in $expected) {
    $path = Join-Path $SourceDirectory "$name.md"
    if (-not (Test-Path -LiteralPath $path)) { throw "Missing upstream persona: $path" }
    $text = [System.IO.File]::ReadAllText($path, [System.Text.Encoding]::UTF8)
    if ($text -notmatch '(?s)^---\s*\r?\n(.*?)\r?\n---\s*\r?\n(.*)$') { throw "Invalid persona frontmatter: $path" }
    $front = $Matches[1]
    $body = $Matches[2].Trim()
    $descriptionMatch = [regex]::Match($front, '(?m)^description:\s*(.+)$')
    if (-not $descriptionMatch.Success) { throw "Missing persona description: $path" }
    $description = $descriptionMatch.Groups[1].Value.Trim().Trim('"') -replace '\\','\\' -replace '"','\"'
    if ($body.Contains("'''")) { throw "Persona body contains unsupported TOML literal delimiter: $path" }
    $instructions = $body + "`n`nAdditional PrintWork constraints:`n- Read and report only; never modify files, Git state, issues, or external systems.`n- Do not invoke another persona. Return evidence and recommendations to the parent agent.`n- Tests, security, accessibility, and explicit acceptance criteria outrank Ponytail simplification."
    $toml = @"
name = "$name"
description = "$description"
sandbox_mode = "read-only"
developer_instructions = '''
$instructions
'''
"@
    Write-Utf8NoBomAtomic -Path (Join-Path $DestinationDirectory "$name.toml") -Content ($toml.TrimEnd() + "`n")
}
Write-Host "Converted $($expected.Count) read-only Codex personas."
