[CmdletBinding()]
param(
  # Only check the tracked Claude settings; change nothing on disk.
  [switch]$Check,
  [string]$Root = (Join-Path $PSScriptRoot '../..')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'compute-fingerprints.ps1')
$rootPath = (Resolve-Path -LiteralPath $Root).Path

# Skills that run only when the owner asks for them (ADR #156). The ponytail gate in pre-tool-guard.ps1 is the one
# exception: it makes the agent read ponytail before a code edit.
$ownerOnly = @(
  'ponytail', 'caveman', 'graphify', 'interview-me', 'test-driven-development', 'incremental-implementation',
  'planning-and-task-breakdown', 'code-review-and-quality', 'code-simplification', 'doubt-driven-development',
  'source-driven-development', 'documentation-and-adrs', 'deprecation-and-migration', 'idea-refine',
  'performance-optimization'
)

# 1. Claude Code: the tracked settings hide these skills from the model and keep /name for the owner.
$settings = Get-Content -Raw -LiteralPath (Join-Path $rootPath '.claude/settings.json') | ConvertFrom-Json
$overrides = if ($settings.PSObject.Properties['skillOverrides']) { $settings.skillOverrides } else { $null }
$missing = @($ownerOnly | Where-Object {
    -not ($overrides -and $overrides.PSObject.Properties[$_] -and [string]$overrides.$_ -eq 'user-invocable-only')
  })
if ($missing.Count -gt 0) {
  throw ".claude/settings.json skillOverrides must set these skills to user-invocable-only: $($missing -join ', ')"
}
if ($Check) {
  Write-Output "PASS owner-only skills ($($ownerOnly.Count)) are hidden from the model in .claude/settings.json"
  return
}

# The rest is local, untracked setup in the main checkout. Upstream clones are never edited: the shared updater
# stops when a clone has local changes.
$shared = Get-PrintWorkSharedRoot $rootPath
$skillsDir = Join-Path $shared '.agents/skills'
$upstreamRoot = (Join-Path $shared '.dev\codex-toolchain\upstream') + [IO.Path]::DirectorySeparatorChar
if (-not (Test-Path -LiteralPath $skillsDir -PathType Container)) {
  Write-Output 'No .agents/skills in the main checkout; nothing to sync.'
  return
}

function Test-Link($item) { [bool]($item.Attributes -band [IO.FileAttributes]::ReparsePoint) }

# Removes a skill entry of ours: a link to upstream, or a wrapper folder. Links inside a wrapper are dropped as
# links first, so nothing is ever deleted through one.
function Remove-SkillEntry([string]$path) {
  $item = Get-Item -LiteralPath $path -Force
  if (Test-Link $item) { $item.Delete(); return }
  foreach ($link in @(Get-ChildItem -LiteralPath $path -Force -Recurse | Where-Object { Test-Link $_ })) {
    if (Test-Path -LiteralPath $link.FullName) { $link.Delete() }
  }
  Remove-Item -LiteralPath $path -Recurse -Force
}

# 2. Codex: a skill is implicit unless agents/openai.yaml says otherwise. Replace the link to the upstream skill by
# a wrapper: a copy of the upstream folder plus that one file. Codex does not read the Claude flag
# disable-model-invocation, so flagged skills get the same treatment. The copy goes stale when upstream moves, so
# every run copies again (the shared updater runs this after each update).
$wrapped = 0
foreach ($dir in @(Get-ChildItem -LiteralPath $skillsDir -Directory | Where-Object Name -notlike '*.tmp')) {
  $skillFile = Join-Path $dir.FullName 'SKILL.md'
  if (-not (Test-Path -LiteralPath $skillFile -PathType Leaf)) { continue }
  $flagged = [bool](@(Get-Content -LiteralPath $skillFile -TotalCount 30) -match '^disable-model-invocation:\s*true')
  if ($dir.Name -notin $ownerOnly -and -not $flagged) { continue }

  # A wrapper records where it came from in the first line of its policy file.
  $policyFile = Join-Path $dir.FullName 'agents/openai.yaml'
  $target = if (Test-Link $dir) { $dir.ResolveLinkTarget($true).FullName }
  elseif ((Test-Path -LiteralPath $policyFile) -and ([string](Get-Content -LiteralPath $policyFile -TotalCount 1) -match '^# wrapper of: (.+)$')) { $Matches[1] }
  else { '' }
  # Leave alone: a folder that is neither a link nor our wrapper, a source outside the upstream clones, a skill
  # whose upstream ships its own Codex policy (agents/), and a source that holds links of its own.
  if (-not $target -or -not ([IO.Path]::GetFullPath($target) + '\').StartsWith($upstreamRoot, [StringComparison]::OrdinalIgnoreCase)) { continue }
  if (-not (Test-Path -LiteralPath (Join-Path $target 'SKILL.md') -PathType Leaf) -or (Test-Path -LiteralPath (Join-Path $target 'agents'))) { continue }
  if (@(Get-ChildItem -LiteralPath $target -Force -Recurse | Where-Object { Test-Link $_ }).Count -gt 0) {
    Write-Warning "Skipped $($dir.Name): its upstream folder contains links."
    continue
  }

  # Build the wrapper beside the entry and swap it in whole, so a failure leaves the old entry in place.
  $staging = $dir.FullName + '.tmp'
  if (Test-Path -LiteralPath $staging) { Remove-SkillEntry $staging }
  Copy-Item -LiteralPath $target -Destination $staging -Recurse
  if (-not (@(Get-Content -LiteralPath (Join-Path $target 'SKILL.md') -TotalCount 30) -match '^disable-model-invocation:\s*true')) {
    # Antigravity scans .agents/skills too and honors this flag, so the copy carries it (the upstream file does not).
    $copy = Join-Path $staging 'SKILL.md'
    $body = [IO.File]::ReadAllText($copy)
    if ($body -notmatch '^---\r?\n') { Remove-SkillEntry $staging; Write-Warning "Skipped $($dir.Name): SKILL.md has no front matter."; continue }
    [IO.File]::WriteAllText($copy, ([regex]'^---(\r?\n)').Replace($body, '---$1disable-model-invocation: true$1', 1))
  }
  New-Item -ItemType Directory -Path (Join-Path $staging 'agents') | Out-Null
  [IO.File]::WriteAllText((Join-Path $staging 'agents/openai.yaml'), "# wrapper of: $target`npolicy:`n  allow_implicit_invocation: false`n")
  Remove-SkillEntry $dir.FullName
  Rename-Item -LiteralPath $staging -NewName $dir.Name
  $wrapped++
}

# Codex also loads the agent-skills plugin's own copy of every skill (agent-skills:<name>), which no wrapper covers,
# and a project config cannot switch single plugin skills off. The plugin only ships skills that .agents/skills
# already links, so switch the plugin off in the local Codex config.
$codexConfig = Join-Path $shared '.codex/config.toml'
if (Test-Path -LiteralPath $codexConfig -PathType Leaf) {
  $text = [IO.File]::ReadAllText($codexConfig)
  $off = [regex]::Replace($text, '(?m)(^\[plugins\."agent-skills@printwork-local"\]\r?\nenabled = )true', '${1}false')
  if ($off -ne $text) { [IO.File]::WriteAllText($codexConfig, $off) }
}

# 3. Antigravity: it loads what .agents/skills.json lists and has no owner-only mode, so drop the names there.
# shortcut: an entry that listed a whole folder becomes a fixed include_only list, upgrade when a skill added upstream must load in Antigravity.
$registry = Join-Path $shared '.agents/skills.json'
$dropped = 0
if (Test-Path -LiteralPath $registry -PathType Leaf) {
  $doc = Get-Content -Raw -LiteralPath $registry | ConvertFrom-Json
  $kept = foreach ($entry in @($doc.entries)) {
    $source = Join-Path $shared ([string]$entry.path)
    $names = @(if ($entry.PSObject.Properties['include_only']) { $entry.include_only }
      elseif (Test-Path -LiteralPath $source -PathType Container) {
        Get-ChildItem -LiteralPath $source -Directory | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'SKILL.md') } | ForEach-Object Name
      })
    $rest = @($names | Where-Object { $_ -notin $ownerOnly })
    if ($rest.Count -eq $names.Count) { $entry; continue }
    $dropped += $names.Count - $rest.Count
    if ($rest.Count -eq 0) { continue }
    $entry | Add-Member -NotePropertyName include_only -NotePropertyValue $rest -Force
    $entry
  }
  $doc.entries = @($kept)
  [IO.File]::WriteAllText($registry, ($doc | ConvertTo-Json -Depth 8) + "`n")
}

Write-Output "Synced owner-only skills: $wrapped Codex wrapper(s) written, $dropped name(s) removed from .agents/skills.json."
