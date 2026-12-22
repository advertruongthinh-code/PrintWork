# Updates the skill clones and MCP packages the three agents share, at project scope (ADR #156).
#   (no switch)  fetch and show what would change; nothing moves
#   -Update      move to what the last report fetched and write toolchain.lock.json / toolchain-packages.txt
#   -Apply       make this machine match the two lock files, also backwards
[CmdletBinding(DefaultParameterSetName = 'Report')]
param(
  [Parameter(Mandatory, ParameterSetName = 'Update')][switch]$Update,
  [Parameter(Mandatory, ParameterSetName = 'Apply')][switch]$Apply,
  # Source names from toolchain.lock.json, or "packages". Default: everything.
  [string[]]$Only = @(),
  [string]$Root = (Join-Path $PSScriptRoot '../..')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'compute-fingerprints.ps1')
$rootPath = (Resolve-Path -LiteralPath $Root).Path
$shared = Get-PrintWorkSharedRoot $rootPath
$bundle = Join-Path $shared '.dev\codex-toolchain'
$upstream = Join-Path $bundle 'upstream'
$runtime = Join-Path $bundle 'python'
$uv = Join-Path $bundle 'runtime\uv.exe'
$lockPath = Join-Path $rootPath 'scripts/tooling/toolchain.lock.json'
$packagesPath = Join-Path $rootPath 'scripts/tooling/toolchain-packages.txt'
# What the last report resolved, so -Update installs exactly the reviewed package list.
$candidatePath = Join-Path $bundle 'packages-candidate.txt'
$requested = @('graphifyy>=0.9.97,<1', 'serena-agent>=2.1.0,<3')
$agentDirs = @('.claude\agents', '.agents\agents') | ForEach-Object { Join-Path $shared $_ }

$lock = Get-Content -Raw -LiteralPath $lockPath | ConvertFrom-Json
$Only = @($Only | ForEach-Object { $_ -split ',' } | Where-Object { $_ })
foreach ($name in $Only) {
  if ($name -ne 'packages' -and -not $lock.sources.PSObject.Properties[$name]) { throw "Unknown source '$name'" }
}
$names = @($lock.sources.PSObject.Properties.Name | Where-Object { -not $Only -or $_ -in $Only })
$withPackages = -not $Only -or 'packages' -in $Only
$failed = @()

function Invoke-Native([string]$exe, [string[]]$arguments) {
  $output = & $exe @arguments 2>&1
  if ($LASTEXITCODE -ne 0) { throw "$(Split-Path -Leaf $exe) $($arguments -join ' ') exited ${LASTEXITCODE}: $(@($output | Select-Object -Last 5) -join ' | ')" }
  @($output | Where-Object { $_ -isnot [Management.Automation.ErrorRecord] } | ForEach-Object { [string]$_ })
}

function Invoke-SourceGit([string]$name, [string[]]$arguments) { Invoke-Native 'git' (@('-C', (Join-Path $upstream $name)) + $arguments) }

function Save-Lock { [IO.File]::WriteAllText($lockPath, (($lock | ConvertTo-Json -Depth 4) -replace "`r`n", "`n") + "`n") }

# The agent personas that agents load from this source, by file name.
function Get-AgentFile([string]$name) {
  @($agentDirs | Where-Object { Test-Path -LiteralPath $_ } | ForEach-Object { Get-ChildItem -LiteralPath $_ -Filter *.md -File } |
      Where-Object { Test-Path -LiteralPath (Join-Path $upstream "$name\agents\$($_.Name)") } | ForEach-Object Name | Sort-Object -Unique)
}

# What the agents load from this source but the current commit no longer has.
function Get-MissingEntry([string]$name, [string[]]$agentFiles) {
  $source = (Join-Path $upstream $name) + '\'
  foreach ($file in $agentFiles) { if (-not (Test-Path -LiteralPath "${source}agents\$file")) { "agent $file" } }
  foreach ($dir in @('.agents\skills', '.claude\skills') | ForEach-Object { Join-Path $shared $_ }) {
    if (-not (Test-Path -LiteralPath $dir)) { continue }
    foreach ($entry in Get-ChildItem -LiteralPath $dir -Directory) {
      $policy = Join-Path $entry.FullName 'agents/openai.yaml'
      # A wrapper folder names its source in the first line of its policy file (sync-agent-skills.ps1).
      $target = if ($entry.LinkTarget) { $entry.LinkTarget }
      elseif ((Test-Path -LiteralPath $policy) -and ([string](Get-Content -LiteralPath $policy -TotalCount 1) -match '^# wrapper of: (.+)$')) { $Matches[1] }
      else { continue }
      if (-not $target.StartsWith($source, [StringComparison]::OrdinalIgnoreCase)) { continue }
      if (-not (Test-Path -LiteralPath (Join-Path $target 'SKILL.md'))) { "skill $($entry.Name)" }
      # sync-agent-skills.ps1 does not wrap a skill with its own agents/ folder, so the wrapper would stay old.
      elseif (-not $entry.LinkTarget -and (Test-Path -LiteralPath (Join-Path $target 'agents'))) { "skill $($entry.Name) without its own agents folder" }
    }
  }
  $registry = Join-Path $shared '.agents/skills.json'
  if (-not (Test-Path -LiteralPath $registry)) { return }
  foreach ($entry in @((Get-Content -Raw -LiteralPath $registry | ConvertFrom-Json).entries)) {
    $folder = [IO.Path]::GetFullPath((Join-Path $shared ([string]$entry.path)))
    if (-not ($folder + '\').StartsWith($source, [StringComparison]::OrdinalIgnoreCase)) { continue }
    if (-not (Test-Path -LiteralPath $folder)) { "folder $($entry.path)"; continue }
    if (-not $entry.PSObject.Properties['include_only']) { continue }
    foreach ($skill in $entry.include_only) { if (-not (Test-Path -LiteralPath (Join-Path $folder "$skill\SKILL.md"))) { "skill $skill" } }
  }
}

# Moves one clone. Puts it back when it no longer holds something the agents load.
function Move-Source([string]$name, [string]$commit) {
  $old = Invoke-SourceGit $name @('rev-parse', 'HEAD')
  if (Invoke-SourceGit $name @('status', '--porcelain')) { throw 'the clone has local changes' }
  $agentFiles = @(Get-AgentFile $name)
  if ($old -ne $commit) {
    # -Apply on a machine that has not seen the locked commit yet.
    & git -C (Join-Path $upstream $name) cat-file -e "$commit^{commit}" 2>$null
    if ($LASTEXITCODE -ne 0) { $null = Invoke-SourceGit $name @('fetch', '--quiet', '--no-tags', 'origin', $lock.sources.$name.branch) }
    try {
      $null = Invoke-SourceGit $name @('checkout', '--quiet', '--detach', $commit)
      # git exits 0 even when a file held open by another program could not be replaced.
      if (Invoke-SourceGit $name @('status', '--porcelain')) { throw 'some files are in use and could not be replaced' }
      $missing = @(Get-MissingEntry $name $agentFiles | Sort-Object -Unique)
      if ($missing) { throw "$($commit.Substring(0, 9)) no longer has: $($missing -join ', ')" }
    } catch {
      # The clone was clean before, so this drops nothing of ours. A plain checkout would try to replace the file in use
      # again; it still has its old content, so resetting the index first leaves it alone.
      $null = Invoke-SourceGit $name @('reset', '--quiet', '--mixed', $old)
      $null = Invoke-SourceGit $name @('checkout', '--quiet', '--', '.')
      $null = Invoke-SourceGit $name @('clean', '--quiet', '-fd')
      throw
    }
    Write-Output "$name $($old.Substring(0, 9)) -> $($commit.Substring(0, 9))"
  }
  # git replaces changed files, which breaks the hard links to the agent personas. Also repairs an earlier failed copy.
  foreach ($file in $agentFiles) {
    $from = Join-Path $upstream "$name\agents\$file"
    foreach ($to in $agentDirs | ForEach-Object { Join-Path $_ $file } | Where-Object { Test-Path -LiteralPath $_ }) {
      if ((Get-FileHash -LiteralPath $from).Hash -ne (Get-FileHash -LiteralPath $to).Hash) { Copy-Item -LiteralPath $from -Destination $to -Force }
    }
  }
}

function Resolve-Package([string]$out) {
  $in = "$out.in"
  [IO.File]::WriteAllText($in, ($requested -join "`n") + "`n")
  $null = Invoke-Native $uv @('pip', 'compile', '--quiet', '--upgrade', '--no-header', '--no-annotate', '--python-version', '3.13', $in, '-o', $out)
}

# Builds the environment next to the live one, probes it, then points python\Lib at it. Only Lib moves: a running
# serena.exe locks the Scripts folder. Running agent sessions keep what they have loaded; restart them to get the rest.
# shortcut: python\Scripts keeps its first launchers, rebuild it with all agents closed if a package renames its entry point.
function Install-Package([string]$file) {
  $text = [IO.File]::ReadAllText($file) -replace "`r`n", "`n"
  $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text))).Substring(0, 12).ToLowerInvariant()
  $target = Join-Path $bundle "python-$hash"
  $live = Join-Path $runtime 'Lib'
  # Lib is missing when an earlier run died in the middle of the swap below.
  $old = if (Test-Path -LiteralPath $live) { (Get-Item -LiteralPath $live).LinkTarget } else { '' }
  if ($old -eq (Join-Path $target 'Lib')) { return }
  $passed = Join-Path $target 'probe-passed'
  if (-not (Test-Path -LiteralPath $passed)) {
    if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force }
    $null = Invoke-Native $uv @('venv', '--quiet', '--python', '3.13', $target)
    $null = Invoke-Native $uv @('pip', 'sync', '--quiet', '--python', (Join-Path $target 'Scripts\python.exe'), $file)
    try {
      $env:PRINTWORK_PROBE_RUNTIME = Join-Path $target 'Scripts'
      Invoke-Probe 'probe-toolchain-mcp.py' $target
    } finally { $env:PRINTWORK_PROBE_RUNTIME = $null }
    [IO.File]::WriteAllText($passed, '')
  }
  # shortcut: old python-<hash> folders (250 MB each) stay on disk, delete them by hand or add cleanup when they pile up.
  if ($old) { (Get-Item -LiteralPath $live).Delete() } elseif (Test-Path -LiteralPath $live) { $old = Join-Path $runtime 'Lib-before-lock'; Rename-Item -LiteralPath $live -NewName 'Lib-before-lock' }
  try { $null = New-Item -ItemType Junction -Path $live -Target (Join-Path $target 'Lib') } catch {
    if ($old) { $null = New-Item -ItemType Junction -Path $live -Target $old }
    throw
  }
  Write-Output "packages -> python-$hash"
}

function Invoke-Probe([string]$script, [string]$environment) {
  $env:PYTHONUTF8 = '1'
  Push-Location -LiteralPath $shared
  try { Invoke-Native (Join-Path $environment 'Scripts\python.exe') @((Join-Path $PSScriptRoot $script)) } finally { Pop-Location }
}

if (-not $Update -and -not $Apply) {
  foreach ($name in $names) {
    $source = $lock.sources.$name
    $null = Invoke-SourceGit $name @('fetch', '--quiet', '--no-tags', 'origin', $source.branch)
    $disk = Invoke-SourceGit $name @('rev-parse', 'HEAD')
    $new = Invoke-SourceGit $name @('rev-parse', "origin/$($source.branch)")
    $url = (Invoke-SourceGit $name @('remote', 'get-url', 'origin')) -replace '\.git$', ''
    if ($disk -ne $source.commit) { Write-Output "$name on disk is $($disk.Substring(0, 9)), lock says $($source.commit.Substring(0, 9)): run -Apply" }
    if ($new -eq $source.commit) { Write-Output "$name is current"; continue }
    Write-Output "$name $(Invoke-SourceGit $name @('rev-list', '--count', "$($source.commit)..$new")) new commit(s): $url/compare/$($source.commit.Substring(0, 9))...$($new.Substring(0, 9))"
  }
  if ($withPackages) {
    Resolve-Package $candidatePath
    $changes = @(Compare-Object (Get-Content -LiteralPath $packagesPath) (Get-Content -LiteralPath $candidatePath) | Sort-Object InputObject, SideIndicator)
    if (-not $changes) { Write-Output 'packages are current' }
    foreach ($change in $changes) { Write-Output "packages $(if ($change.SideIndicator -eq '=>') { '+' } else { '-' }) $($change.InputObject)" }
    if ($lock.PSObject.Properties['mcp']) {
      $current = $lock.mcp.'chrome-devtools-mcp'
      $newest = Invoke-Native 'npm' @('view', 'chrome-devtools-mcp', 'version')
      Write-Output $(if ($newest -eq $current) { 'chrome-devtools-mcp is current' } else { "chrome-devtools-mcp $current -> ${newest}: change toolchain.lock.json, then run sync-agent-skills.ps1" })
    }
  }
  return
}

foreach ($name in $names) {
  try {
    $source = $lock.sources.$name
    # No fetch here: -Update takes exactly what the report showed and the agent reviewed.
    $commit = if ($Update) { Invoke-SourceGit $name @('rev-parse', "origin/$($source.branch)") } else { $source.commit }
    if ($Update) { $null = Invoke-SourceGit $name @('merge-base', '--is-ancestor', $source.commit, $commit) }
    Move-Source $name $commit
    if ($Update) { $source.commit = $commit; Save-Lock }
  } catch { $failed += $name; Write-Warning "${name} stays at its old version: $($_.Exception.Message)" }
}

if ($withPackages) {
  try {
    if ($Update -and -not (Test-Path -LiteralPath $candidatePath)) { throw 'run the report first' }
    Install-Package $(if ($Update) { $candidatePath } else { $packagesPath })
    if ($Update) { Copy-Item -LiteralPath $candidatePath -Destination $packagesPath -Force }
  } catch { $failed += 'packages'; Write-Warning "packages stay at their old version: $($_.Exception.Message)" }
}

# Rebuild the owner-only wrappers from the moved clones, then check what Codex really loads.
try { & (Join-Path $PSScriptRoot 'sync-agent-skills.ps1') -Root $rootPath } catch { $failed += 'sync'; Write-Warning "sync-agent-skills.ps1 stopped half way, run it again: $($_.Exception.Message)" }
if (Test-Path -LiteralPath (Join-Path $shared '.codex/config.toml')) { Invoke-Probe 'probe-toolchain-codex.py' $runtime }
if ($failed) { throw "Not updated: $($failed -join ', ')" }
Write-Output 'PASS toolchain. Restart open agent sessions to load the new version.'
