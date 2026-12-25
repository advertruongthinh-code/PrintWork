[CmdletBinding()]
param(
  [string]$OutDir = ".dev/runs/latest/screenshots",
  [switch]$SkipBuild,
  # Only the Office Web UI, in headless Chrome: no build, no window, no WPF or Deployer capture.
  [switch]$WebUi
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$desktopExe = Join-Path $root "client\src\PrintWork.Desktop\bin\Release\net48\PrintWork.Desktop.exe"

if (-not $SkipBuild -and -not $WebUi) {
  Write-Output "Building PrintWork.sln (Release) for UI smoke..."
  & dotnet build (Join-Path $root "client\PrintWork.sln") --configuration Release -p:TreatWarningsAsErrors=true -p:EnforceCodeStyleInBuild=true
  if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed ($LASTEXITCODE)"
  }
}

if (-not $WebUi -and -not (Test-Path -LiteralPath $desktopExe -PathType Leaf)) {
  throw "Missing compiled PrintWork.Desktop.exe at $desktopExe"
}

$resolvedOutDir = if ([System.IO.Path]::IsPathRooted($OutDir)) { $OutDir } else { Join-Path $root $OutDir }
# A trailing backslash would escape the closing quote of the argument.
$resolvedOutDir = $resolvedOutDir.TrimEnd('\', '/')
New-Item -ItemType Directory -Force -Path $resolvedOutDir | Out-Null

if (-not $WebUi) { . (Join-Path $PSScriptRoot "hidden-desktop.ps1") }

function Invoke-UiSmoke([string]$Exe, [string]$ErrorFile) {
  $exitCode = Invoke-OnHiddenDesktop $Exe "--ui-smoke `"$resolvedOutDir`"" 45
  if ($exitCode -ne 0) {
    $errorPath = Join-Path $resolvedOutDir $ErrorFile
    throw "$Exe --ui-smoke failed ($exitCode). See $errorPath"
  }
}

function Assert-UiSmokeFiles([string[]]$Names, [datetime]$StartedUtc) {
  foreach ($name in $Names) {
    $path = Join-Path $resolvedOutDir $name
    $capture = Get-Item -LiteralPath $path -ErrorAction SilentlyContinue
    if ($null -eq $capture -or $capture.PSIsContainer -or $capture.Length -lt 4096 -or $capture.LastWriteTimeUtc -lt $StartedUtc) {
      throw "Screenshot is missing, incomplete or stale: $path"
    }
    Write-Output "[OK] Rendered $path ($($capture.Length) bytes)"
  }
}

# The capture serves the repository's WebUI files with sample data; PW_QA_CHROME picks another Chrome.
function Invoke-WebUiSmoke {
  if (-not (Get-Command node -ErrorAction SilentlyContinue)) { throw 'Node.js is required for the Web UI smoke (node not found)' }
  $started = [DateTime]::UtcNow
  & node (Join-Path $root 'client/tests/WebUI/capture-office.mjs') $resolvedOutDir --app-only
  if ($LASTEXITCODE -ne 0) { throw "Web UI capture failed ($LASTEXITCODE)" }
  $files = foreach ($screen in @('orders','inspector','inspector-due','inspector-conflict','dropzone-dock','calendar-month','calendar-week')) {
    foreach ($theme in @('light','dark')) { "webui-$screen-$theme.png" }
  }
  Assert-UiSmokeFiles $files $started
}

if ($WebUi) {
  Invoke-WebUiSmoke
  Write-Output "PASS ui-smoke (Web UI)"
  exit 0
}

$desktopStarted = [DateTime]::UtcNow
Invoke-UiSmoke $desktopExe "smoke-error.txt"
$expectedFiles = @(
  "login-light.png",
  "login-dark.png",
  "settings-light.png",
  "settings-dark.png",
  "settings-endpoints-light.png",
  "settings-endpoints-dark.png",
  "help-light.png",
  "help-dark.png",
  "office-orders-light.png",
  "office-orders-dark.png",
  "office-batch-bar-light.png",
  "office-batch-bar-dark.png",
  "batch-confirm-light.png",
  "batch-confirm-dark.png",
  "admin-sessions-batch-light.png",
  "workshop-batch-actionbar-light.png",
  "workshop-batch-actionbar-dark.png",
  "dropzone-content-light.png",
  "dropzone-content-dark.png",
  "office-reports-light.png",
  "office-admin-light.png",
  "office-orders-filtered-newrecord-light.png",
  "office-orders-filtered-newrecord-dark.png",
  "office-admin-crossstats-light.png",
  "office-admin-crossstats-dark.png",
  "office-admin-coord-readonly-light.png",
  "office-admin-coord-readonly-dark.png",
  "workshop-light.png",
  "workshop-dark.png",
  "workshop-1366-light.png",
  "workshop-1366-dark.png",
  "workshop-grouped-light.png",
  "workshop-grouped-dark.png",
  "workshop-calendar-light.png",
  "workshop-calendar-dark.png"
)
Assert-UiSmokeFiles $expectedFiles $desktopStarted
Invoke-WebUiSmoke

. (Join-Path $PSScriptRoot "compute-fingerprints.ps1")
$desktopFingerprint = Get-PrintWorkDesktopFingerprint $root

$stampPath = Join-Path $root ".dev\runs\latest\ui-smoke-stamp.json"
$stampDir = Split-Path -Parent $stampPath
if (-not (Test-Path -LiteralPath $stampDir)) {
  New-Item -ItemType Directory -Force -Path $stampDir | Out-Null
}
$stampJson = [PSCustomObject]@{
  status             = "PASS"
  timestampUtc       = [DateTime]::UtcNow.ToString("o")
  desktopFingerprint = $desktopFingerprint
  screenshotCount    = $expectedFiles.Count
  outDir             = $resolvedOutDir
} | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText($stampPath, $stampJson, (New-Object System.Text.UTF8Encoding($false)))

$deployerProject = Join-Path $root "client/src/PrintWork.Deployer/PrintWork.Deployer.csproj"
if (Test-Path -LiteralPath $deployerProject -PathType Leaf) {
  $deployerExe = Join-Path $root "client/src/PrintWork.Deployer/bin/Release/net48/PrintWork.Deployer.exe"
  if (-not (Test-Path -LiteralPath $deployerExe -PathType Leaf)) {
    throw "Missing compiled PrintWork.Deployer.exe at $deployerExe"
  }
  $deployerStarted = [DateTime]::UtcNow
  Invoke-UiSmoke $deployerExe "deployer-smoke-error.txt"
  $deployerFiles = @(Get-PrintWorkDeployerSmokeFiles)
  Assert-UiSmokeFiles $deployerFiles $deployerStarted
  $deployerStamp = [PSCustomObject]@{
    status = 'PASS'
    timestampUtc = [DateTime]::UtcNow.ToString('o')
    deployerFingerprint = Get-PrintWorkDeployerFingerprint $root
    screenshotCount = $deployerFiles.Count
    outDir = $resolvedOutDir
  } | ConvertTo-Json -Depth 4
  $deployerStampPath = Join-Path $stampDir "deployer-ui-smoke-stamp.json"
  [System.IO.File]::WriteAllText($deployerStampPath, $deployerStamp, (New-Object System.Text.UTF8Encoding($false)))
}

Write-Output "PASS ui-smoke"
