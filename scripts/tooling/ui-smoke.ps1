param(
  [string]$OutDir = ".dev/runs/latest/screenshots"
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$desktopExe = Join-Path $root "client\src\PrintWork.Desktop\bin\Release\net48\PrintWork.Desktop.exe"

Write-Output "Building PrintWork.sln (Release) for UI smoke..."
& dotnet build (Join-Path $root "client\PrintWork.sln") --configuration Release -p:TreatWarningsAsErrors=true -p:EnforceCodeStyleInBuild=true
if ($LASTEXITCODE -ne 0) {
  throw "dotnet build failed ($LASTEXITCODE)"
}

if (-not (Test-Path -LiteralPath $desktopExe -PathType Leaf)) {
  throw "Missing compiled PrintWork.Desktop.exe at $desktopExe"
}

$resolvedOutDir = if ([System.IO.Path]::IsPathRooted($OutDir)) { $OutDir } else { Join-Path $root $OutDir }
New-Item -ItemType Directory -Force -Path $resolvedOutDir | Out-Null

$proc = Start-Process -FilePath $desktopExe -ArgumentList @("--ui-smoke", "`"$resolvedOutDir`"") -PassThru
if (-not $proc.WaitForExit(20000)) {
  try { $proc.Kill() } catch { }
  throw "PrintWork.Desktop --ui-smoke timed out after 20s"
}
if ($proc.ExitCode -ne 0) {
  $errFile = Join-Path $resolvedOutDir "smoke-error.txt"
  if (Test-Path -LiteralPath $errFile -PathType Leaf) {
    throw "PrintWork.Desktop --ui-smoke failed ($($proc.ExitCode)): $(Get-Content -LiteralPath $errFile -Raw)"
  }
  throw "PrintWork.Desktop --ui-smoke failed with exit code $($proc.ExitCode)"
}

$expectedFiles = @(
  "login-light.png",
  "login-dark.png",
  "settings-light.png",
  "office-orders-light.png",
  "office-orders-dark.png",
  "office-reports-light.png",
  "office-admin-light.png",
  "workshop-light.png",
  "workshop-dark.png"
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
Write-Output "PASS ui-smoke"
