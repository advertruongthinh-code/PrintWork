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

# 5. Light jobs (gh calls, structure checks) prefer the DS918+ runner so they do not stall when the Windows PC is off;
#    heavy PR jobs must stay off the Celeron J3455 NAS.
function Get-RunsOn([string]$Text, [string]$Job, [string]$File) {
  $m = [regex]::Match($Text, '(?ms)^  ' + [regex]::Escape($Job) + ':\s*\r?\n.*?^    runs-on:\s*(?<v>[^\r\n]+)')
  if (-not $m.Success) { throw "Cannot find job '$Job' runs-on in $File." }
  return $m.Groups['v'].Value
}

$lightJobs = @(
  @{ File = '.github/workflows/issue-check.yml'; Job = 'check-issue-structure' },
  @{ File = '.github/workflows/pr-auto-merge.yml'; Job = 'sync-auto-merge' },
  @{ File = '.github/workflows/ci.yml'; Job = 'notify-auto-merge' },
  @{ File = '.github/workflows/nightly.yml'; Job = 'notify-nightly-failure' }
)
foreach ($item in $lightJobs) {
  $text = Read-Text $item.File
  $runsOn = Get-RunsOn $text $item.Job $item.File
  if ($runsOn -notmatch 'USE_SELF_HOSTED_NAS' -or $runsOn -notmatch 'nas-ds918') {
    throw "$($item.File): light job '$($item.Job)' must be routed to the DS918+ runner via USE_SELF_HOSTED_NAS."
  }
  if ($runsOn.IndexOf('USE_SELF_HOSTED_NAS') -gt $runsOn.IndexOf('USE_SELF_HOSTED_WINDOWS')) {
    throw "$($item.File): light job '$($item.Job)' must prefer the NAS runner before the Windows runner."
  }
}
$issueCheck = Read-Text '.github/workflows/issue-check.yml'
if ($issueCheck -notmatch '(?m)^\s+if:.*USE_SELF_HOSTED_NAS') {
  throw '.github/workflows/issue-check.yml must accept USE_SELF_HOSTED_NAS in its job condition.'
}

$ci = Read-Text '.github/workflows/ci.yml'
foreach ($heavy in @('repo-and-security', 'ci-gate', 'client-windows', 'server-windows')) {
  if ((Get-RunsOn $ci $heavy '.github/workflows/ci.yml') -match 'nas-ds918') {
    throw ".github/workflows/ci.yml: job '$heavy' must not run on the DS918+ runner (Celeron J3455 is reserved for light jobs and nightly)."
  }
}

Write-Output 'PASS test-nas-runner-config'
