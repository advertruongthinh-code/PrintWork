<#
.SYNOPSIS
  Setup a GitHub Actions self-hosted runner on Windows (no Hyper-V / no Docker).
.DESCRIPTION
  Downloads the pinned GitHub Actions Windows x64 runner, verifies SHA-256,
  configures it with labels 'self-hosted,windows,x64,fast', and optionally
  installs and starts it as a Windows Service (requires elevated PowerShell).
  Host prerequisites on PATH: pwsh (7+), git, gh, dotnet (8+ SDK), cargo/rustc.
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory = $true)]
  [string]$RegistrationToken,

  [string]$RepoUrl = 'https://github.com/advertruongthinh-code/PrintWork',
  [string]$RunnerDir = 'C:\actions-runner',
  [string]$RunnerName = $env:COMPUTERNAME,
  [string]$RunnerVersion = '2.339.0',
  [string]$ExpectedSha256 = '49e22434985b55afba13e17301bdb2a67eee043f5528f65f261a6e7dda2bfded',
  [switch]$InstallService
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

foreach ($tool in @('pwsh', 'git', 'gh', 'dotnet', 'cargo')) {
  if ($null -eq (Get-Command $tool -ErrorAction SilentlyContinue)) {
    Write-Warning "Host prerequisite '$tool' was not found on PATH; CI jobs may fail until installed."
  }
}

if (-not (Test-Path -LiteralPath $RunnerDir)) {
  New-Item -ItemType Directory -Force -Path $RunnerDir | Out-Null
}

$zipName = "actions-runner-win-x64-$RunnerVersion.zip"
$zipPath = Join-Path $RunnerDir $zipName
$url = "https://github.com/actions/runner/releases/download/v$RunnerVersion/$zipName"

if (-not (Test-Path -LiteralPath (Join-Path $RunnerDir 'config.cmd'))) {
  Write-Host "Downloading $url ..."
  Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $zipPath
  $actualHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
  if ($actualHash -ne $ExpectedSha256.ToLowerInvariant()) {
    Remove-Item -Force -LiteralPath $zipPath
    throw "SHA-256 mismatch for $zipName (expected $ExpectedSha256, got $actualHash)"
  }
  Expand-Archive -LiteralPath $zipPath -DestinationPath $RunnerDir -Force
  Remove-Item -Force -LiteralPath $zipPath
}

Push-Location -LiteralPath $RunnerDir
try {
  & .\config.cmd --unattended `
    --url $RepoUrl `
    --token $RegistrationToken `
    --name $RunnerName `
    --labels 'self-hosted,windows,x64,fast' `
    --no-default-labels `
    --replace
  if ($LASTEXITCODE -ne 0) {
    throw "Runner config.cmd exited with $LASTEXITCODE"
  }

  if ($InstallService) {
    $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    $isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $isAdmin) {
      Write-Host "Runner configured in $RunnerDir. Run '.\svc.cmd install' and '.\svc.cmd start' from an elevated Administrator PowerShell prompt to register the Windows Service."
      return
    }
    & .\svc.cmd install
    if ($LASTEXITCODE -ne 0) {
      throw "svc.cmd install exited with $LASTEXITCODE"
    }
    & .\svc.cmd start
    if ($LASTEXITCODE -ne 0) {
      throw "svc.cmd start exited with $LASTEXITCODE"
    }
    Write-Host "Windows runner service installed and started in $RunnerDir."
  } else {
    Write-Host "Configured runner in $RunnerDir. Run '.\run.cmd' (interactive, supports UI smoke) or '.\svc.cmd install; .\svc.cmd start' from an elevated prompt."
  }
} finally {
  Pop-Location
}
