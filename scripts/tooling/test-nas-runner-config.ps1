param(
  [string]$Root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
)

$ErrorActionPreference = 'Stop'

function Read-Text([string]$RelPath) {
  $full = Join-Path $Root $RelPath
  if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
    throw "Missing required CI/NAS runner file: $RelPath"
  }
  return [IO.File]::ReadAllText($full)
}

# 1. Base runner image already provides docker compose plugin; docker-compose-v2 conflicts on apt unpack.
$dockerfile = Read-Text 'scripts/tooling/nas-runner/Dockerfile'
if ($dockerfile -match '\bdocker-compose-v2\b') {
  throw 'scripts/tooling/nas-runner/Dockerfile must not install docker-compose-v2 (conflicts with base image docker-compose-plugin).'
}
if ($dockerfile -notmatch 'usermod\s+-aG\s+root\s+runner') {
  throw 'scripts/tooling/nas-runner/Dockerfile must add runner to root group (GID 0) for Synology DSM docker.sock access.'
}

# 2. Synology DSM kernel 4.4 lacks CPU CFS quota support; docker-compose.yml must not set cpus:.
$compose = Read-Text 'scripts/tooling/nas-runner/docker-compose.yml'
if ($compose -match '(?m)^\s*cpus\s*:') {
  throw 'scripts/tooling/nas-runner/docker-compose.yml must not set cpus: (unsupported on Synology DSM kernel 4.4).'
}
if ($compose -notmatch '(?m)^\s*mem_limit\s*:') {
  throw 'scripts/tooling/nas-runner/docker-compose.yml must set mem_limit to protect DS918+ RAM.'
}
# DSM stops containers on shutdown like a manual stop, so unless-stopped leaves the runner down after a reboot (#147).
if ($compose -notmatch '(?m)^\s*restart:\s*always\s*$') {
  throw 'scripts/tooling/nas-runner/docker-compose.yml must set restart: always so the runner comes back after a DS918+ reboot.'
}

# 3. Nightly on DS918+ must run -Scope Server (not -Scope Repo,Server) to avoid 30m PowerShell hook overhead on Celeron J3455.
$nightly = Read-Text '.github/workflows/nightly.yml'
if ($nightly -match 'verify\.ps1\s+-Scope\s+Repo,Server') {
  throw '.github/workflows/nightly.yml must scope DS918+ nightly verify to -Scope Server (Repo already runs on PC fast CI).'
}
if ($nightly -notmatch 'verify\.ps1\s+-Scope\s+Server\b') {
  throw '.github/workflows/nightly.yml must invoke scripts/tooling/verify.ps1 -Scope Server.'
}

# 4. pr-auto-merge.yml must avoid pull_request_target startup failures and rely on pull_request + workflow_run.
$autoMerge = Read-Text '.github/workflows/pr-auto-merge.yml'
if ($autoMerge -match '(?m)^\s*pull_request_target\s*:') {
  throw '.github/workflows/pr-auto-merge.yml must not use pull_request_target.'
}
if ($autoMerge -notmatch '(?m)^\s*workflow_run\s*:') {
  throw '.github/workflows/pr-auto-merge.yml must listen to workflow_run.'
}

# 5. Jobs outside nightly prefer GitHub-hosted runners; repo variable RUNNER_MODE=local (set by runner-fallback.yml
#    when hosted minutes run out) moves them to the local runners. Light local jobs use the printwork-light label that
#    both the Windows PC and the DS918+ carry, so one machine being off does not stall them. Heavy jobs never run on
#    the Celeron J3455 NAS.
function Get-RunsOn([string]$Text, [string]$Job, [string]$File) {
  $m = [regex]::Match($Text, '(?ms)^  ' + [regex]::Escape($Job) + ':\s*\r?\n.*?^    runs-on:\s*(?<v>[^\r\n]+)')
  if (-not $m.Success) { throw "Cannot find job '$Job' runs-on in $File." }
  return $m.Groups['v'].Value.Trim()
}

if ($compose -notmatch '(?m)^\s*LABELS:\s*\S*\bprintwork-light\b') {
  throw 'scripts/tooling/nas-runner/docker-compose.yml must register the shared printwork-light label.'
}
$actionlintConfig = Read-Text '.github/actionlint.yaml'
if ($actionlintConfig -notmatch '(?m)^\s*-\s*printwork-light\s*$') { throw '.github/actionlint.yaml must declare the printwork-light label.' }

$lightHosted = "`${{ vars.RUNNER_MODE == 'local' && fromJSON('[`"self-hosted`", `"printwork-light`"]') || 'ubuntu-latest' }}"
$localOnly = '[self-hosted, printwork-light]'
$expected = @(
  @{ File = '.github/workflows/issue-check.yml'; Job = 'check-issue-structure'; RunsOn = $lightHosted },
  @{ File = '.github/workflows/pr-auto-merge.yml'; Job = 'sync-auto-merge'; RunsOn = $lightHosted },
  @{ File = '.github/workflows/pr-auto-merge.yml'; Job = 'card-merge'; RunsOn = $lightHosted },
  @{ File = '.github/workflows/ci.yml'; Job = 'ci-gate'; RunsOn = $lightHosted },
  # Fork PRs never reach the local machines, even in local mode.
  @{ File = '.github/workflows/ci.yml'; Job = 'repo-and-security'; RunsOn = "`${{ vars.RUNNER_MODE == 'local' && (github.event_name != 'pull_request' || github.event.pull_request.head.repo.full_name == github.repository) && fromJSON('[`"self-hosted`", `"windows`", `"fast`"]') || 'ubuntu-latest' }}" },
  @{ File = '.github/workflows/ci.yml'; Job = 'client-windows'; RunsOn = "`${{ vars.RUNNER_MODE == 'local' && (github.event_name != 'pull_request' || github.event.pull_request.head.repo.full_name == github.repository) && fromJSON('[`"self-hosted`", `"windows`", `"fast`"]') || 'windows-latest' }}" },
  @{ File = '.github/workflows/ci.yml'; Job = 'server-windows'; RunsOn = '[self-hosted, windows, fast]' },
  # These must run exactly when hosted minutes may be gone, or only on the local machines.
  @{ File = '.github/workflows/runner-fallback.yml'; Job = 'fall-back-to-local'; RunsOn = $localOnly },
  @{ File = '.github/workflows/ci.yml'; Job = 'notify-auto-merge'; RunsOn = $localOnly },
  @{ File = '.github/workflows/nightly.yml'; Job = 'nightly-webui-chromium109'; RunsOn = '[self-hosted, windows, fast]' },
  @{ File = '.github/workflows/nightly.yml'; Job = 'reset-runner-mode'; RunsOn = $localOnly },
  @{ File = '.github/workflows/nightly.yml'; Job = 'notify-nightly-failure'; RunsOn = $localOnly }
)
foreach ($item in $expected) {
  $runsOn = Get-RunsOn (Read-Text $item.File) $item.Job $item.File
  if ($runsOn -ne $item.RunsOn) { throw "$($item.File): job '$($item.Job)' must use runs-on: $($item.RunsOn) (got $runsOn)." }
}
$ci = Read-Text '.github/workflows/ci.yml'
foreach ($pair in @(@('server-windows', "vars.RUNNER_MODE == 'local'"), @('server-linux', "vars.RUNNER_MODE != 'local'"), @('docker-smoke', "vars.RUNNER_MODE != 'local'"))) {
  if ($ci -notmatch ('(?ms)^  ' + $pair[0] + ':\s*\r?\n.*?^    if:[^\r\n]*' + [regex]::Escape($pair[1]))) {
    throw ".github/workflows/ci.yml: job '$($pair[0])' must run only when $($pair[1])."
  }
}
foreach ($file in '.github/workflows/ci.yml', '.github/workflows/pr-auto-merge.yml', '.github/workflows/issue-check.yml') {
  if ((Read-Text $file) -match 'USE_SELF_HOSTED_|nas-ds918') { throw "$file must route by RUNNER_MODE, not by USE_SELF_HOSTED_* or the NAS label." }
}
# Only nightly may depend on the DS918+ alone; everything else must keep running when it is down.
foreach ($wf in Get-ChildItem (Join-Path $Root '.github/workflows') -Filter '*.yml' | Where-Object Name -ne 'nightly.yml') {
  if ([IO.File]::ReadAllText($wf.FullName) -match 'nas-ds918') { throw ".github/workflows/$($wf.Name) must not need the DS918+ runner (nas-ds918); use printwork-light." }
}
$fallback = Read-Text '.github/workflows/runner-fallback.yml'
# Not gated on RUNNER_MODE: runs refused after the first switch still need their re-run. CI runs dispatched with
# GITHUB_TOKEN raise no workflow_run event, so notify-auto-merge hands them over by workflow_dispatch.
$notify = [regex]::Match((Read-Text '.github/workflows/ci.yml'), '(?ms)^  notify-auto-merge:.*').Value
if ($fallback -notmatch 'secrets\.PRINTWORK_RUNNER_MODE_TOKEN' -or $fallback -notmatch 'gh run rerun' -or
    $fallback -match '(?ms)^    if:[^\r\n]*(\r?\n      [^\r\n]*)*RUNNER_MODE' -or $fallback -notmatch "github\.event\.workflow_run\.conclusion == 'failure'" -or
    $fallback -notmatch '(?m)^  workflow_dispatch:' -or $notify -notmatch 'gh workflow run runner-fallback\.yml') {
  throw '.github/workflows/runner-fallback.yml must switch RUNNER_MODE with its token and re-run the refused jobs.'
}

Write-Output 'PASS test-nas-runner-config'
