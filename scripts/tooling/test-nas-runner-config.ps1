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

Write-Output 'PASS test-nas-runner-config'
