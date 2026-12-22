# Self-test for update-toolchain.ps1 and sync-agent-skills.ps1 on throwaway clones: one good update, one that drops a skill we load, a rollback, and the files of the three apps.
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# The toolchain lives on the Windows dev machine and its links are junctions.
if (-not $IsWindows) { Write-Output 'SKIP update-toolchain self-test (Windows only)'; exit 0 }

$root = Join-Path ([IO.Path]::GetTempPath()) "pw-toolchain-$([guid]::NewGuid().ToString('N'))"
$script = Join-Path $PSScriptRoot 'update-toolchain.ps1'
function Assert($condition, [string]$message) { if (-not $condition) { throw "FAIL $message" } }
function Git-In([string]$dir) { $out = & git -C $dir -c user.name=t -c user.email=t@example.invalid -c core.autocrlf=false @args 2>&1; if ($LASTEXITCODE) { throw "git $args failed: $out" }; $out }
function Write-Text([string]$path, [string]$text) { $null = New-Item -ItemType Directory -Force (Split-Path $path); [IO.File]::WriteAllText($path, $text) }
function Read-Lock { (Get-Content -Raw $lockPath | ConvertFrom-Json).sources }
function Invoke-Update { $out = & (Get-Process -Id $PID).Path -NoProfile -File $script -Root $root @args 2>&1 | Out-String; [pscustomobject]@{ Exit = $LASTEXITCODE; Text = $out } }

try {
  $lockPath = Join-Path $root 'scripts/tooling/toolchain.lock.json'
  $sources = [ordered]@{}
  foreach ($name in 'good', 'bad') {
    $origin = Join-Path $root "origin/$name"
    Write-Text "$origin/skills/$name-skill/SKILL.md" "---`nname: $name-skill`n---`nv1`n"
    Write-Text "$origin/agents/$name.md" "v1`n"
    $null = & git init -q -b main $origin
    $null = Git-In $origin add -A
    $null = Git-In $origin commit -q -m v1
    $clone = Join-Path $root ".dev/codex-toolchain/upstream/$name"
    $null = & git clone -q -c core.autocrlf=false $origin $clone 2>&1
    $sources[$name] = @{ branch = 'main'; commit = [string](Git-In $clone rev-parse HEAD) }
    foreach ($dir in '.agents/skills', '.claude/skills') {
      $null = New-Item -ItemType Directory -Force (Join-Path $root $dir)
      $null = New-Item -ItemType Junction -Path (Join-Path $root "$dir/$name-skill") -Target (Join-Path $clone "skills\$name-skill")
    }
    $null = New-Item -ItemType Directory -Force (Join-Path $root '.claude/agents')
    $null = New-Item -ItemType HardLink -Path (Join-Path $root ".claude/agents/$name.md") -Target (Join-Path $clone "agents\$name.md")
  }
  Write-Text $lockPath (@{ sources = $sources } | ConvertTo-Json -Depth 4)
  Write-Text (Join-Path $root '.claude/settings.json') (Get-Content -Raw (Join-Path $PSScriptRoot '../../.claude/settings.json'))
  $before = Read-Lock

  # Upstream moves: "good" changes its skill and persona, "bad" removes the skill the agents load.
  Write-Text "$root/origin/good/skills/good-skill/SKILL.md" "---`nname: good-skill`n---`nv2`n"
  Write-Text "$root/origin/good/agents/good.md" "v2`n"
  $null = Git-In "$root/origin/good" commit -q -am v2
  $null = Git-In "$root/origin/bad" rm -q -r skills
  $null = Git-In "$root/origin/bad" commit -q -m v2

  $report = Invoke-Update -Only 'good,bad'
  Assert ($report.Exit -eq 0 -and $report.Text -match 'good 1 new commit' -and $report.Text -match 'bad 1 new commit') "report lists both updates: $($report.Text)"
  Assert ((Read-Lock).good.commit -eq $before.good.commit) 'report changes nothing'

  # A commit pushed after the report was never reviewed, so -Update must not take it.
  $reviewed = [string](Git-In "$root/origin/good" rev-parse HEAD)
  $null = Git-In "$root/origin/good" commit -q --allow-empty -m v3
  $update = Invoke-Update -Update -Only 'good,bad'
  $after = Read-Lock
  Assert ($update.Exit -ne 0 -and $update.Text -match 'bad stays at its old version') "a failed source is reported: $($update.Text)"
  Assert ($after.good.commit -eq $reviewed) 'the good source moves to the reported commit only'
  Assert ($after.bad.commit -eq $before.bad.commit) 'the bad source keeps its lock'
  Assert (Test-Path "$root/.claude/skills/bad-skill/SKILL.md") 'the bad source is put back on disk'
  Assert ((Get-Content -Raw "$root/.claude/skills/good-skill/SKILL.md") -match 'v2') 'the good skill is new on disk'
  Assert ((Get-Content -Raw "$root/.claude/agents/good.md") -match 'v2') 'the agent persona follows its source'

  # Restoring the old lock file and applying it goes backwards.
  Write-Text $lockPath (@{ sources = $before } | ConvertTo-Json -Depth 4)
  $apply = Invoke-Update -Apply -Only 'good,bad'
  Assert ($apply.Exit -eq 0 -and (Get-Content -Raw "$root/.claude/agents/good.md") -match 'v1') "apply restores the locked version: $($apply.Text)"

  # A file another program holds open cannot be replaced; the clone must go back whole instead of half updated.
  $goodClone = "$root/.dev/codex-toolchain/upstream/good"
  Write-Text $lockPath (@{ sources = $after } | ConvertTo-Json -Depth 4)
  $held = [IO.File]::Open("$goodClone/skills/good-skill/SKILL.md", 'Open', 'Read', 'Read')
  try { $inUse = Invoke-Update -Apply -Only good } finally { $held.Dispose() }
  Assert ($inUse.Exit -ne 0 -and -not (Git-In $goodClone status --porcelain) -and [string](Git-In $goodClone rev-parse HEAD) -eq $before.good.commit) "a file in use rolls back: $($inUse.Text)"

  # A machine that never fetched the locked commit gets it with -Apply.
  $new = [string](Git-In "$root/origin/good" rev-parse HEAD)
  $after.good.commit = $new
  Write-Text $lockPath (@{ sources = $after } | ConvertTo-Json -Depth 4)
  $fetched = Invoke-Update -Apply -Only good
  Assert ($fetched.Exit -eq 0 -and [string](Git-In $goodClone rev-parse HEAD) -eq $new) "apply fetches a missing commit: $($fetched.Text)"

  # One lock file gives the three apps the same skills, subagents and MCP servers; -Check only reports.
  $personaText = "---`nname: good-role`ndescription: Checks a `"quoted`" change`n---`n`nBody \ line`n"
  foreach ($file in 'skills/extra/SKILL.md', 'skills/other/SKILL.md', 'skills/ponytail/SKILL.md') { Write-Text "$goodClone/$file" "---`nname: x`n---`n" }
  Write-Text "$goodClone/agents/good.md" $personaText
  Write-Text "$root/.dev/codex-toolchain/node/node_modules/chrome-devtools-mcp/package.json" '{"version":"9.9.9","bin":{"chrome-devtools-mcp":"./cli.js"}}'
  $appLock = @{ sources = @{ good = @{ branch = 'main'; commit = $new; skills = 'skills'; except = @('extra'); agents = 'agents' } }; mcp = @{ 'chrome-devtools-mcp' = '9.9.9' } }
  Write-Text $lockPath ($appLock | ConvertTo-Json -Depth 5)
  $sync = Join-Path $PSScriptRoot 'sync-agent-skills.ps1'
  function Invoke-Sync { $out = & (Get-Process -Id $PID).Path -NoProfile -File $sync -Root $root @args 2>&1 | Out-String; [pscustomobject]@{ Exit = $LASTEXITCODE; Text = $out } }
  $generated = '.mcp.json', '.agents/mcp_config.json', '.codex/config.toml', '.agents/skills.json', '.agents/agents/good.md', '.codex/agents/good.toml'
  $report = Invoke-Sync -Check
  Assert ($report.Exit -eq 2 -and $report.Text -match 'skills/other is missing' -and $report.Text -match 'bad-skill is not in') "check reports the differences: $($report.Text)"
  Assert (-not ($generated | Where-Object { Test-Path "$root/$_" }) -and -not (Test-Path "$root/.claude/skills/other")) 'check changes nothing'
  $synced = Invoke-Sync
  Assert ($synced.Exit -eq 0 -and -not ($generated | Where-Object { -not (Test-Path "$root/$_") })) "sync writes every app file: $($synced.Text)"
  foreach ($app in '.claude/skills', '.agents/skills') {
    Assert ((Test-Path "$root/$app/other/SKILL.md") -and -not (Test-Path "$root/$app/extra")) "$app follows the lock file"
    Assert (Test-Path "$root/$app/bad-skill") "$app keeps an entry the lock file does not know"
    (Get-Item "$root/$app/bad-skill").Delete()
  }
  foreach ($json in '.mcp.json', '.agents/mcp_config.json') {
    Assert (((Get-Content -Raw "$root/$json" | ConvertFrom-Json).mcpServers.PSObject.Properties.Name -join ',') -eq 'chrome-devtools,graphify,serena') "$json has the servers"
  }
  $toml = Get-Content -Raw "$root/.codex/config.toml"
  Assert (([regex]::Matches($toml, '(?m)^\[mcp_servers\.([\w-]+)\]') | ForEach-Object { $_.Groups[1].Value }) -join ',' -eq 'chrome-devtools,graphify,serena') "config.toml has the servers: $toml"
  Assert ((Get-Content -Raw "$root/.codex/agents/good.toml") -eq "name = `"good-role`"`ndescription = `"Checks a \`"quoted\`" change`"`ndeveloper_instructions = `"Body \\ line`"`n") 'the persona becomes TOML'
  $null = Remove-Item "$root/.claude/agents/bad.md"
  $clean = Invoke-Sync -Check
  Assert ($clean.Exit -eq 0) "check passes after a sync: $($clean.Text)"
  Write-Text "$root/.agents/mcp_config.json" '{}'
  $edited = Invoke-Sync -Check
  Assert ($edited.Exit -eq 2 -and $edited.Text -match 'mcp_config.json is missing or differs') "check sees a hand edit: $($edited.Text)"
  Assert ((Invoke-Sync).Exit -eq 0 -and (Get-Content -Raw "$root/.dev/codex-toolchain/replaced/.agents/mcp_config.json") -eq '{}') 'a replaced file is kept'

  # An owner-only skill is a copy for Codex: a stale copy is renewed, and a copy that is no longer owner-only becomes a link.
  Assert ((Get-Content -Raw "$root/.agents/skills/ponytail/SKILL.md") -match 'disable-model-invocation: true' -and -not (Get-Item "$root/.agents/skills/ponytail").LinkTarget) 'an owner-only skill is wrapped'
  Write-Text "$goodClone/skills/ponytail/SKILL.md" "---`nname: ponytail`n---`nnew`n"
  (Get-Item "$root/.agents/skills/other").Delete()
  Write-Text "$root/.agents/skills/other/SKILL.md" "---`ndisable-model-invocation: true`nname: x`n---`n"
  Write-Text "$root/.agents/skills/other/agents/openai.yaml" "# wrapper of: $((Resolve-Path "$goodClone/skills/other").Path)`n"
  $old = Invoke-Sync -Check
  Assert ($old.Text -match 'ponytail is an old copy' -and $old.Text -match 'other is a wrapper but should be a link') "check sees old wrappers: $($old.Text)"
  $renewed = Invoke-Sync
  Assert ($renewed.Exit -eq 0 -and (Get-Content -Raw "$root/.agents/skills/ponytail/SKILL.md") -match 'new' -and (Get-Item "$root/.agents/skills/other").LinkTarget) "sync renews the wrappers: $($renewed.Text)"
  $held = [IO.File]::Open("$root/.agents/skills/ponytail/SKILL.md", 'Open', 'Read', 'Read')
  try { $busy = Invoke-Sync } finally { $held.Dispose() }
  Assert ($busy.Exit -ne 0 -and (Test-Path "$root/.agents/skills/ponytail/agents/openai.yaml")) "a wrapper in use stays whole: $($busy.Text)"

  # Another branch's lock file, or a persona we cannot read, must not stop -Check (verify runs it before every push).
  Write-Text "$goodClone/agents/README.md" 'no front matter'
  $appLock.sources.good.commit = '0' * 40
  $appLock.sources.absent = @{ branch = 'main'; commit = '1' * 40; skills = 'skills'; agents = 'agents' }
  Write-Text $lockPath ($appLock | ConvertTo-Json -Depth 5)
  $foreign = Invoke-Sync -Check
  Assert ($foreign.Exit -eq 2 -and $foreign.Text -match 'good is not at the commit' -and $foreign.Text -match 'absent is not at the commit' -and $foreign.Text -match 'README.md is skipped') "check survives a foreign lock file: $($foreign.Text)"
  $null = Git-In $goodClone clean -qfd
  $null = Git-In $goodClone checkout -q -- .
  Write-Text $lockPath (@{ sources = $after } | ConvertTo-Json -Depth 4)
  Remove-Item "$root/.codex", "$root/.agents/skills/other", "$root/.claude/skills/other", "$root/.agents/skills/ponytail", "$root/.claude/skills/ponytail" -Recurse -Force

  # Packages: -Update needs the reviewed list; -Apply repairs a swap that died after removing Lib.
  $noReport = Invoke-Update -Update -Only packages
  Assert ($noReport.Exit -ne 0 -and $noReport.Text -match 'run the report first') "packages need a report: $($noReport.Text)"
  $packages = "demo==1`n"
  $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($packages))).Substring(0, 12).ToLowerInvariant()
  Write-Text "$root/scripts/tooling/toolchain-packages.txt" $packages
  Write-Text "$root/.dev/codex-toolchain/python-$hash/Lib/marker.txt" 'new'
  Write-Text "$root/.dev/codex-toolchain/python-$hash/probe-passed" ''
  $null = New-Item -ItemType Directory -Force "$root/.dev/codex-toolchain/python"
  $repair = Invoke-Update -Apply -Only packages
  Assert ($repair.Exit -eq 0 -and (Test-Path "$root/.dev/codex-toolchain/python/Lib/marker.txt")) "apply repairs a missing Lib: $($repair.Text)"
  (Get-Item "$root/.dev/codex-toolchain/python/Lib").Delete()

  Write-Text "$goodClone/local.txt" 'x'
  Write-Text $lockPath (@{ sources = $before } | ConvertTo-Json -Depth 4)
  $dirty = Invoke-Update -Apply -Only good
  Assert ($dirty.Exit -ne 0 -and $dirty.Text -match 'local changes') "a clone with local changes is left alone: $($dirty.Text)"
  Write-Output 'PASS update-toolchain self-test'
} finally {
  if (Test-Path -LiteralPath $root) {
    foreach ($link in @(Get-ChildItem -Path "$root/.agents/skills", "$root/.claude/skills" -Directory -ErrorAction SilentlyContinue | Where-Object LinkTarget)) { $link.Delete() }
    Remove-Item -LiteralPath $root -Recurse -Force
  }
}
