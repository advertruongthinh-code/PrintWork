[CmdletBinding()]
param(
  [string]$OutDir = ".dev/runs/latest/screenshots",
  [switch]$SkipBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$desktopExe = Join-Path $root "client\src\PrintWork.Desktop\bin\Release\net48\PrintWork.Desktop.exe"

if (-not $SkipBuild) {
  Write-Output "Building PrintWork.sln (Release) for UI smoke..."
  & dotnet build (Join-Path $root "client\PrintWork.sln") --configuration Release -p:TreatWarningsAsErrors=true -p:EnforceCodeStyleInBuild=true
  if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed ($LASTEXITCODE)"
  }
}

if (-not (Test-Path -LiteralPath $desktopExe -PathType Leaf)) {
  throw "Missing compiled PrintWork.Desktop.exe at $desktopExe"
}

$resolvedOutDir = if ([System.IO.Path]::IsPathRooted($OutDir)) { $OutDir } else { Join-Path $root $OutDir }
New-Item -ItemType Directory -Force -Path $resolvedOutDir | Out-Null

$proc = Start-Process -FilePath $desktopExe -ArgumentList @("--ui-smoke", "`"$resolvedOutDir`"") -PassThru
try {
  if (-not $proc.WaitForExit(45000)) {
    try { $proc.Kill() } catch { }
    throw "PrintWork.Desktop --ui-smoke timed out after 45s"
  }
  if ($proc.ExitCode -ne 0) {
    $errFile = Join-Path $resolvedOutDir "smoke-error.txt"
    if (Test-Path -LiteralPath $errFile -PathType Leaf) {
      throw "PrintWork.Desktop --ui-smoke failed ($($proc.ExitCode)): $(Get-Content -LiteralPath $errFile -Raw)"
    }
    throw "PrintWork.Desktop --ui-smoke failed with exit code $($proc.ExitCode)"
  }
}
finally {
  $proc.Dispose()
}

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
  "workshop-table-light.png",
  "workshop-table-dark.png"
)
foreach ($f in $expectedFiles) {
  $p = Join-Path $resolvedOutDir $f
  if (-not (Test-Path -LiteralPath $p -PathType Leaf)) {
    throw "Missing expected screenshot: $p"
  }
  $len = (Get-Item -LiteralPath $p).Length
  if ($len -lt 4096) {
    throw "Screenshot too small ($len bytes): $p"
  }
  Write-Output "[OK] Rendered $p ($len bytes)"
}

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

Write-Output "PASS ui-smoke"
