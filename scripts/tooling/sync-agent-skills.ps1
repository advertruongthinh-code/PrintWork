# Gives Claude, Codex and Antigravity the same skills, subagents and MCP servers, from toolchain.lock.json (ADR #196).
[CmdletBinding()]
param(
  # Change nothing: fail on wrong tracked Claude settings, list what differs on this machine and exit 2.
  [switch]$Check,
  [string]$Root = (Join-Path $PSScriptRoot '../..')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'compute-fingerprints.ps1')
$rootPath = (Resolve-Path -LiteralPath $Root).Path

# Skills that run only when the owner asks for them (ADR #156). The ponytail gate of the guard (HK16) is the one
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
if ($Check) { Write-Output "PASS owner-only skills ($($ownerOnly.Count)) are hidden from the model in .claude/settings.json" }

# The rest is local, untracked setup in the main checkout. Upstream clones are never edited: the shared updater
# stops when a clone has local changes.
$shared = Get-PrintWorkSharedRoot $rootPath
$skillsDir = Join-Path $shared '.agents/skills'
$upstreamRoot = (Join-Path $shared '.dev\codex-toolchain\upstream') + [IO.Path]::DirectorySeparatorChar
if (-not (Test-Path -LiteralPath $upstreamRoot -PathType Container)) {
  Write-Output 'No agent toolchain on this machine; nothing to sync.'
  exit 0
}
$lock = Get-Content -Raw -LiteralPath (Join-Path $rootPath 'scripts/tooling/toolchain.lock.json') | ConvertFrom-Json
$drift = [Collections.Generic.List[string]]::new()     # what a run without -Check fixes
$problems = [Collections.Generic.List[string]]::new()  # what somebody has to look at

function Get-Field($object, [string]$name) { if ($object.PSObject.Properties[$name]) { $object.$name } }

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

# The upstream folder an entry stands for. A wrapper records it in the first line of its policy file.
function Get-SkillSource([string]$path) {
  if (-not (Test-Path -LiteralPath $path)) { return '' }
  $item = Get-Item -LiteralPath $path -Force
  if (Test-Link $item) { return $item.ResolveLinkTarget($true).FullName }
  $policy = Join-Path $path 'agents/openai.yaml'
  if ((Test-Path -LiteralPath $policy) -and ([string](Get-Content -LiteralPath $policy -TotalCount 1) -match '^# wrapper of: (.+)$')) { return [IO.Path]::GetFullPath($Matches[1]) }
  ''
}

# Puts a new entry in place. Windows refuses to rename a folder with an open file, so a failure leaves the old entry whole.
function Switch-SkillEntry([string]$path, [scriptblock]$create) {
  $old = "$path.old.tmp"
  if (Test-Path -LiteralPath $old) { Remove-SkillEntry $old }
  if (Test-Path -LiteralPath $path) { Rename-Item -LiteralPath $path -NewName (Split-Path -Leaf $old) }
  try { $null = & $create } catch {
    if (Test-Path -LiteralPath $old) { Rename-Item -LiteralPath $old -NewName (Split-Path -Leaf $path) }
    throw
  }
  if (Test-Path -LiteralPath $old) { Remove-SkillEntry $old }
}

# 2. Every skill the lock file lists is linked for Claude (.claude/skills) and for Codex and Antigravity (.agents/skills).
$wanted = [ordered]@{}
foreach ($source in $lock.sources.PSObject.Properties) {
  $clone = Join-Path $upstreamRoot $source.Name
  $head = if (Test-Path -LiteralPath $clone) { & git -C $clone rev-parse HEAD 2>$null }
  if ($head -ne $source.Value.commit) { $problems.Add("$($source.Name) is not at the commit of the lock file: run update-toolchain.ps1 -Apply") }
  $folder = Get-Field $source.Value 'skills'
  if (-not $folder -or -not (Test-Path -LiteralPath (Join-Path $clone $folder))) { continue }
  $only = @(Get-Field $source.Value 'only')
  $except = @(Get-Field $source.Value 'except')
  $found = @(Get-ChildItem -LiteralPath (Join-Path $clone $folder) -Directory | Where-Object {
      (Test-Path -LiteralPath (Join-Path $_.FullName 'SKILL.md')) -and $_.Name -notin $except -and (-not $only -or $_.Name -in $only) })
  foreach ($name in $only | Where-Object { $_ -notin $found.Name }) { $problems.Add("$($source.Name) has no skill $name") }
  foreach ($dir in $found) {
    if ($wanted.Contains($dir.Name)) { $problems.Add("skill $($dir.Name) comes from two sources; $($source.Name) is ignored"); continue }
    $wanted[$dir.Name] = "$($source.Name)/$folder"
    foreach ($app in '.claude/skills', '.agents/skills') {
      $entry = Join-Path $shared "$app/$($dir.Name)"
      if ((Get-SkillSource $entry) -eq $dir.FullName -and (Test-Path -LiteralPath (Join-Path $entry 'SKILL.md'))) { continue }
      if ((Test-Path -LiteralPath $entry) -and -not (Get-SkillSource $entry)) { $problems.Add("$app/$($dir.Name) is a folder made by hand: remove it"); continue }
      $drift.Add("$app/$($dir.Name) is missing or comes from somewhere else")
      if (-not $Check) { Switch-SkillEntry $entry { New-Item -ItemType Junction -Path $entry -Target $dir.FullName } }
    }
  }
}

# 3. Codex: a skill is implicit unless agents/openai.yaml says otherwise. Replace the link to the upstream skill by
# a wrapper: a copy of the upstream folder plus that one file. Codex does not read the Claude flag
# disable-model-invocation, so flagged skills get the same treatment. The copy goes stale when upstream moves, so
# every run copies again (the shared updater runs this after each update).
$wrapped = 0
foreach ($dir in @(Get-ChildItem -LiteralPath $skillsDir -Directory -ErrorAction SilentlyContinue | Where-Object Name -notlike '*.tmp')) {
  # Leave alone: a folder that is neither a link nor our wrapper, a source outside the upstream clones, and a skill
  # whose upstream ships its own Codex policy (agents/).
  $target = Get-SkillSource $dir.FullName
  if (-not $target -or -not ($target + '\').StartsWith($upstreamRoot, [StringComparison]::OrdinalIgnoreCase)) { continue }
  $skillFile = Join-Path $target 'SKILL.md'
  if (-not (Test-Path -LiteralPath $skillFile -PathType Leaf)) { continue }
  $flagged = [bool](@(Get-Content -LiteralPath $skillFile -TotalCount 30) -match '^disable-model-invocation:\s*true')
  if (($dir.Name -notin $ownerOnly -and -not $flagged) -or (Test-Path -LiteralPath (Join-Path $target 'agents'))) {
    if (Test-Link $dir) { continue }
    $drift.Add(".agents/skills/$($dir.Name) is a wrapper but should be a link")
    if (-not $Check) { Switch-SkillEntry $dir.FullName { New-Item -ItemType Junction -Path $dir.FullName -Target $target } }
    continue
  }
  if (@(Get-ChildItem -LiteralPath $target -Force -Recurse | Where-Object { Test-Link $_ }).Count -gt 0) {
    Write-Warning "Skipped $($dir.Name): its upstream folder contains links."
    continue
  }

  if ($Check) {
    if (Test-Link $dir) { $drift.Add(".agents/skills/$($dir.Name) is not owner-only"); continue }
    $texts = foreach ($file in $skillFile, (Join-Path $dir.FullName 'SKILL.md')) { ([regex]'(?m)^disable-model-invocation: true\r?\n').Replace([IO.File]::ReadAllText($file), '', 1) }
    if ($texts[0] -cne $texts[1]) { $drift.Add(".agents/skills/$($dir.Name) is an old copy") }
    continue
  }

  # Build the wrapper beside the entry and swap it in whole, so a failure leaves the old entry in place.
  $staging = $dir.FullName + '.tmp'
  if (Test-Path -LiteralPath $staging) { Remove-SkillEntry $staging }
  Copy-Item -LiteralPath $target -Destination $staging -Recurse
  if (-not $flagged) {
    # Antigravity scans .agents/skills too and honors this flag, so the copy carries it (the upstream file does not).
    $copy = Join-Path $staging 'SKILL.md'
    $body = [IO.File]::ReadAllText($copy)
    if ($body -notmatch '^---\r?\n') { Remove-SkillEntry $staging; Write-Warning "Skipped $($dir.Name): SKILL.md has no front matter."; continue }
    [IO.File]::WriteAllText($copy, ([regex]'^---(\r?\n)').Replace($body, '---$1disable-model-invocation: true$1', 1))
  }
  New-Item -ItemType Directory -Path (Join-Path $staging 'agents') | Out-Null
  [IO.File]::WriteAllText((Join-Path $staging 'agents/openai.yaml'), "# wrapper of: $target`npolicy:`n  allow_implicit_invocation: false`n")
  Switch-SkillEntry $dir.FullName { Rename-Item -LiteralPath $staging -NewName $dir.Name }
  $wrapped++
}

# The self-test of the updater has a lock file without this part.
$mcp = Get-Field $lock 'mcp'
if (-not $mcp) { Write-Output "Synced owner-only skills: $wrapped Codex wrapper(s) written."; exit 0 }

function Set-AppFile([string]$relative, [string]$text) {
  $path = Join-Path $shared $relative
  if ((Test-Path -LiteralPath $path) -and [IO.File]::ReadAllText($path) -ceq $text) { return }
  $drift.Add("$relative is missing or differs")
  if ($Check) { return }
  $null = New-Item -ItemType Directory -Force (Split-Path $path)
  if (Test-Path -LiteralPath $path) {
    # Somebody may have edited it by hand: keep the last replaced version.
    $kept = Join-Path $shared ".dev/codex-toolchain/replaced/$relative"
    $null = New-Item -ItemType Directory -Force (Split-Path $kept)
    Copy-Item -LiteralPath $path -Destination $kept -Force
    # Delete before writing: a persona may still be a hard link, and writing through it would change the upstream clone.
    Remove-Item -LiteralPath $path -Force
  }
  [IO.File]::WriteAllText($path, $text)
}
function ConvertTo-JsonFile($value) { (($value | ConvertTo-Json -Depth 8) -replace "`r`n", "`n") + "`n" }
# A JSON string or array of strings is also valid TOML.
function ConvertTo-Toml($value) { ConvertTo-Json -Compress -InputObject $value }

# 4. Antigravity scans .agents/skills, but its docs do not say that it follows links, so .agents/skills.json lists the linked ones.
$entries = foreach ($group in $wanted.Keys | Where-Object { $_ -notin $ownerOnly -and (Test-Path -LiteralPath (Join-Path $skillsDir $_)) -and (Test-Link (Get-Item -LiteralPath (Join-Path $skillsDir $_) -Force)) } | Group-Object { $wanted[$_] }) {
  [ordered]@{ path = ".dev/codex-toolchain/upstream/$($group.Name)"; include_only = @($group.Group) }
}
Set-AppFile '.agents/skills.json' (ConvertTo-JsonFile ([ordered]@{ entries = @($entries) }))

# 5. Subagents: the same personas, as Markdown for Claude and Antigravity and as TOML for Codex.
$personas = @(foreach ($source in $lock.sources.PSObject.Properties) {
    $folder = Get-Field $source.Value 'agents'
    if ($folder -and (Test-Path -LiteralPath (Join-Path $upstreamRoot "$($source.Name)/$folder"))) { Get-ChildItem -LiteralPath (Join-Path $upstreamRoot "$($source.Name)/$folder") -Filter *.md -File }
  })
foreach ($file in $personas) {
  $text = [IO.File]::ReadAllText($file.FullName)
  $head, $body = if ($text -match '(?s)^---\r?\n(.*?)\r?\n---\r?\n(.*)$') { $Matches[1], $Matches[2] } else { '', '' }
  $name = if ($head -match '(?m)^name:[ \t]*(\S+)') { $Matches[1] }
  $description = if ($head -match '(?m)^description:[ \t]*([^\s>|].*?)\r?$') { $Matches[1] -replace '^(["''])(.*)\1$', '$2' }
  if (-not $name -or -not $description) { $problems.Add("$($file.FullName) is skipped: it needs a name and a one-line description"); continue }
  Set-AppFile ".claude/agents/$($file.Name)" $text
  Set-AppFile ".agents/agents/$($file.Name)" $text
  # No model here: a TOML model would win over the one the caller passes (docs/designs/agent-model-routing.md).
  Set-AppFile ".codex/agents/$($file.BaseName).toml" "name = $(ConvertTo-Toml $name)`ndescription = $(ConvertTo-Toml $description)`ndeveloper_instructions = $(ConvertTo-Toml ($body -replace "`r`n", "`n").Trim())`n"
}

# 6. MCP servers. Only Serena differs: every app has its own context and state folder.
$version = $mcp.'chrome-devtools-mcp'
$nodeDir = Join-Path $shared '.dev/codex-toolchain/node'
$package = Join-Path $nodeDir 'node_modules/chrome-devtools-mcp/package.json'
function Get-Package { if (Test-Path -LiteralPath $package) { Get-Content -Raw -LiteralPath $package | ConvertFrom-Json } else { [pscustomobject]@{ version = '' } } }
if ((Get-Package).version -ne $version) {
  $drift.Add("chrome-devtools-mcp $version is not installed")
  if (-not $Check) {
    $null = New-Item -ItemType Directory -Force $nodeDir
    & npm install --prefix $nodeDir --no-audit --no-fund --no-save --ignore-scripts --loglevel error "chrome-devtools-mcp@$version"
    if ($LASTEXITCODE -ne 0) { throw "npm could not install chrome-devtools-mcp@$version" }
  }
}
$base = $shared -replace '\\', '/'
$tools = "$base/.dev/codex-toolchain"
function Get-McpServer([string]$context, [string]$state) {
  [ordered]@{
    'chrome-devtools' = [ordered]@{
      command = 'node'
      args    = @("$tools/node/node_modules/chrome-devtools-mcp/$(((Get-Package).bin.'chrome-devtools-mcp') -replace '^\./')", '--headless', '--isolated', '--no-usage-statistics', '--no-performance-crux', '--redact-network-headers')
    }
    graphify          = [ordered]@{ command = "$tools/python/Scripts/python.exe"; args = @('-m', 'graphify.serve', "$base/graphify-out/graph.json") }
    serena            = [ordered]@{
      command = "$tools/python/Scripts/serena.exe"
      args    = @('start-mcp-server', '--transport', 'stdio', '--context', $context, '--agent-interface', 'tools', '--project', $base, '--enable-web-dashboard', 'false', '--open-web-dashboard', 'false')
      env     = [ordered]@{ SERENA_HOME = "$tools/$state"; PYTHONUTF8 = '1'; PYTHONIOENCODING = 'utf-8' }
    }
  }
}
if ((Get-Package).version) {
  Set-AppFile '.mcp.json' (ConvertTo-JsonFile ([ordered]@{ mcpServers = Get-McpServer 'claude-code' 'agent-state/claude/serena' }))

  $servers = Get-McpServer 'antigravity' 'agent-state/antigravity/serena'
  foreach ($server in $servers.Values) { $server.cwd = $base }
  Set-AppFile '.agents/mcp_config.json' (ConvertTo-JsonFile ([ordered]@{ mcpServers = $servers }))

  $toml = "# Written by scripts/tooling/sync-agent-skills.ps1; edits here are overwritten.`n"
  $servers = Get-McpServer 'codex' 'serena-home'
  foreach ($name in $servers.Keys) {
    $server = $servers[$name]
    $toml += "`n[mcp_servers.$name]`ncommand = $(ConvertTo-Toml $server.command)`nargs = $(ConvertTo-Toml $server.args)`ncwd = $(ConvertTo-Toml $base)`nstartup_timeout_sec = 45`ntool_timeout_sec = 180`n"
    if ($server.Contains('env')) {
      $toml += "`n[mcp_servers.$name.env]`n"
      foreach ($key in $server.env.Keys) { $toml += "$key = $(ConvertTo-Toml $server.env[$key])`n" }
    }
  }
  # These local plugins carry a second copy of skills that .agents/skills already has.
  foreach ($plugin in 'egm', 'agent-skills') { $toml += "`n[plugins.`"$plugin@printwork-local`"]`nenabled = false`n" }
  Set-AppFile '.codex/config.toml' $toml
}

# 7. What an app would load besides the list. Never deleted here: somebody put it there by hand.
$expected = @{ '.claude/skills' = @($wanted.Keys); '.agents/skills' = @($wanted.Keys); '.claude/agents' = @($personas | ForEach-Object Name); '.agents/agents' = @($personas | ForEach-Object Name); '.codex/agents' = @($personas | ForEach-Object { "$($_.BaseName).toml" }) }
foreach ($folder in $expected.Keys | Sort-Object) {
  Get-ChildItem -LiteralPath (Join-Path $shared $folder) -ErrorAction SilentlyContinue | Where-Object Name -notin $expected[$folder] | ForEach-Object { $problems.Add("$folder/$($_.Name) is not in toolchain.lock.json: add it there or remove it") }
}
foreach ($line in $problems) { Write-Warning $line }
if ($Check) {
  foreach ($line in $drift) { Write-Warning $line }
  if ($drift.Count -or $problems.Count) { Write-Output 'Agent tools on this machine differ from the lock file: tell the owner; sync-agent-skills.ps1 without -Check fixes what is missing or differs.'; exit 2 }
  Write-Output "PASS Claude, Codex and Antigravity share $($wanted.Count) skills, $($personas.Count) subagents and the MCP servers"
  exit 0
}
foreach ($line in $drift) { Write-Output "Fixed: $line" }
Write-Output "Synced $($wanted.Count) skills ($wrapped owner-only wrappers), $($personas.Count) subagents and the MCP servers for Claude, Codex and Antigravity."
exit 0
