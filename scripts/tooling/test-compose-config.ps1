#requires -Version 7.0
<#
.SYNOPSIS
  Validates that deploy/docker-compose.yml renders with default and customized host paths.
.DESCRIPTION
  Runs only on Linux (compose resolves absolute POSIX bind sources differently on Windows).
  Skips with exit 0 when docker is missing, except in CI where a missing docker is an error.
  Never touches a real .env file: it builds a temporary project directory with fake values.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$inCi = ($env:GITHUB_ACTIONS -eq 'true') -or ($env:CI -eq 'true')

function Skip-Or-Fail([string]$Reason) {
  if ($inCi) { throw "test-compose-config: $Reason (required in CI)" }
  Write-Host "SKIP test-compose-config: $Reason"
  exit 0
}

if (-not $IsLinux) {
  Write-Host 'SKIP test-compose-config: not running on Linux'
  exit 0
}
if ($null -eq (Get-Command docker -ErrorAction SilentlyContinue)) { Skip-Or-Fail 'docker not found' }
& docker compose version *> $null
if ($LASTEXITCODE -ne 0) { Skip-Or-Fail 'docker compose plugin not available' }

$required = [ordered]@{
  APP_VERSION                 = '9.9.9'
  PRINTWORK_UID               = '1026'
  PRINTWORK_GID               = '100'
  DEPLOYMENT_ID               = '11111111-1111-4111-8111-111111111111'
  TAILSCALE_LISTEN_ADDR       = '100.64.0.1:8080'
  WORKSHOP_PROXY_TAILSCALE_IP = '100.64.0.2'
}
# Keys that have a default value inside the compose files; the defaults case must not define them.
$optionalKeys = @(
  'NAS_VOLUME_ROOT', 'PRINTWORK_HOME', 'XUATFILE_HOST_DIR', 'SANXUAT_HOST_DIR',
  'AD_DC_HOST', 'AD_DC_IP', 'DROPZONE_DIR', 'SANXUAT_DIR'
)

function New-ProjectDir([hashtable]$Overrides, [bool]$DropOptional) {
  $dir = Join-Path ([IO.Path]::GetTempPath()) ('pw-compose-' + [Guid]::NewGuid().ToString('N'))
  New-Item -ItemType Directory -Path $dir | Out-Null
  Copy-Item -LiteralPath (Join-Path $root 'deploy/docker-compose.yml') -Destination $dir
  Copy-Item -LiteralPath (Join-Path $root 'deploy/docker-compose.production.yml') -Destination $dir
  $values = [ordered]@{}
  foreach ($line in Get-Content -LiteralPath (Join-Path $root 'deploy/.env.example')) {
    if ($line -match '^\s*([A-Z0-9_]+)=(.*)$') { $values[$Matches[1]] = $Matches[2] }
  }
  if ($DropOptional) { foreach ($k in $optionalKeys) { $values.Remove($k) } }
  foreach ($k in $required.Keys) { $values[$k] = $required[$k] }
  foreach ($k in $Overrides.Keys) { $values[$k] = $Overrides[$k] }
  $text = ($values.GetEnumerator() | ForEach-Object { '{0}={1}' -f $_.Key, $_.Value }) -join "`n"
  [IO.File]::WriteAllText((Join-Path $dir '.env'), $text + "`n", [Text.UTF8Encoding]::new($false))
  return $dir
}

function Get-RenderedConfig([string]$Dir) {
  $json = & docker compose --project-directory $Dir -f (Join-Path $Dir 'docker-compose.yml') -f (Join-Path $Dir 'docker-compose.production.yml') config --format json
  if ($LASTEXITCODE -ne 0) { throw "docker compose config failed for $Dir" }
  return ($json -join "`n") | ConvertFrom-Json
}

function Assert-That([bool]$Condition, [string]$Message) {
  if (-not $Condition) { throw "test-compose-config: $Message" }
}

function Get-Mounts($Service) { @($Service.volumes | ForEach-Object { '{0}->{1}' -f $_.source, $_.target }) }

function Get-HostMapping($Service, [string]$HostName) {
  # extra_hosts is a map or a list depending on the compose version; normalize to "host=ip".
  $entries = @()
  $eh = $Service.extra_hosts
  if ($eh -is [System.Management.Automation.PSCustomObject]) {
    $entries = @($eh.PSObject.Properties | ForEach-Object { '{0}={1}' -f $_.Name, ($_.Value -join ',') })
  } else {
    $entries = @($eh | ForEach-Object { ([string]$_) -replace '[:=]', '=' })
  }
  return @($entries | Where-Object { $_ -like "$HostName=*" })
}

$dirs = @()
try {
  # Case 0: no optional variable defined at all, so only the compose defaults apply.
  $d0 = New-ProjectDir @{} $true
  $dirs += $d0
  $c0 = Get-RenderedConfig $d0
  $s0 = Get-Mounts $c0.services.'printwork-server'
  $t0 = Get-Mounts $c0.services.'printwork-thumbs'
  Assert-That ($s0 -contains '/volume1->/mnt/volume1') 'default server volume root mount changed'
  Assert-That ($s0 -contains '/volume1/Setup/PrintWork/data->/data') 'default data mount changed'
  Assert-That ($s0 -contains '/volume1/Setup/PrintWork/backup->/backup') 'default backup mount changed'
  Assert-That ($s0 -contains '/volume1/Setup/PrintWork/updates->/updates') 'default updates mount changed'
  Assert-That ($s0 -contains '/volume1/Setup/PrintWork/secrets->/secrets') 'default secrets mount changed'
  Assert-That ($s0 -contains '/volume1/Setup/PrintWork/config/krb5.conf->/etc/krb5.conf') 'default krb5.conf mount changed'
  Assert-That ($s0 -contains '/volume1/Setup/PrintWork/thumbs_cache->/thumbs/cache') 'default thumbs cache mount changed'
  Assert-That ($t0 -contains '/volume1/XuatFile->/mnt/volume1/XuatFile') 'default XuatFile mount changed'
  Assert-That ($t0 -contains '/volume1/SanXuat->/mnt/volume1/SanXuat') 'default SanXuat mount changed'
  Assert-That ($c0.services.'printwork-thumbs'.environment.DROPZONE_DIR -eq '/mnt/volume1/XuatFile') 'default DROPZONE_DIR changed'
  Assert-That ($c0.services.'printwork-thumbs'.environment.SANXUAT_DIR -eq '/mnt/volume1/SanXuat') 'default SANXUAT_DIR changed'
  Assert-That ((Get-HostMapping $c0.services.'printwork-server' 'NAS.adver-tt.local') -contains 'NAS.adver-tt.local=127.0.0.1') 'default AD host mapping changed'

  # Case 1: the shipped .env.example values must render the same layout.
  $d1 = New-ProjectDir @{} $false
  $dirs += $d1
  $s1 = Get-Mounts (Get-RenderedConfig $d1).services.'printwork-server'
  Assert-That ($s1 -contains '/volume1->/mnt/volume1') '.env.example NAS_VOLUME_ROOT changed the layout'

  # Case 2: customized values flow through, including the container-side paths.
  $d2 = New-ProjectDir @{
    NAS_VOLUME_ROOT   = '/volume2'
    PRINTWORK_HOME    = '/volume2/Apps/PrintWork'
    XUATFILE_HOST_DIR = '/volume2/XuatFile'
    SANXUAT_HOST_DIR  = '/volume2/SanXuat'
    DROPZONE_DIR      = '/mnt/volume1/Custom/XuatFile'
    SANXUAT_DIR       = '/mnt/volume1/Custom/SanXuat'
    AD_DC_HOST        = 'DC1.example.test'
    AD_DC_IP          = '10.1.2.3'
  } $true
  $dirs += $d2
  $c2 = Get-RenderedConfig $d2
  $s2 = Get-Mounts $c2.services.'printwork-server'
  $t2 = Get-Mounts $c2.services.'printwork-thumbs'
  Assert-That ($s2 -contains '/volume2->/mnt/volume1') 'custom NAS_VOLUME_ROOT not applied'
  Assert-That ($s2 -contains '/volume2/Apps/PrintWork/data->/data') 'custom PRINTWORK_HOME not applied'
  Assert-That ($t2 -contains '/volume2/XuatFile->/mnt/volume1/Custom/XuatFile') 'custom XUATFILE_HOST_DIR and DROPZONE_DIR not applied'
  Assert-That ($t2 -contains '/volume2/SanXuat->/mnt/volume1/Custom/SanXuat') 'custom SANXUAT_HOST_DIR and SANXUAT_DIR not applied'
  Assert-That ($c2.services.'printwork-thumbs'.environment.DROPZONE_DIR -eq '/mnt/volume1/Custom/XuatFile') 'custom DROPZONE_DIR env not applied'
  Assert-That ((Get-HostMapping $c2.services.'printwork-server' 'DC1.example.test') -contains 'DC1.example.test=10.1.2.3') 'custom AD host mapping not applied'

  # Case 3: a guessed place would leave deploy-state uncovered when PRINTWORK_HOME is another folder, so an empty value must stop compose.
  $d3 = New-ProjectDir @{ PRINTWORK_HOME_IN_CONTAINER = '' } $false
  $dirs += $d3
  & docker compose --project-directory $d3 -f (Join-Path $d3 'docker-compose.yml') -f (Join-Path $d3 'docker-compose.production.yml') config --quiet *> $null
  Assert-That ($LASTEXITCODE -ne 0) 'compose must refuse an empty PRINTWORK_HOME_IN_CONTAINER'
  Write-Host 'PASS test-compose-config'
}
finally {
  foreach ($d in $dirs) { if (Test-Path -LiteralPath $d) { Remove-Item -LiteralPath $d -Recurse -Force } }
}
