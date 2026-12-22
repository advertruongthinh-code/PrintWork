# Self-test for update-toolchain.ps1 on throwaway clones: one good update, one that drops a skill we load, and a rollback.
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
