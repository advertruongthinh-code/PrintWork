param(
  [ValidateSet('search', 'read', 'compact', 'gemini')]
  [string]$Mode = 'search'
)

$ErrorActionPreference = 'SilentlyContinue'

function Write-FallbackAllow {
  if ($Mode -eq 'gemini') {
    Write-Output '{"decision":"allow"}'
  }
  exit 0
}

# Read stdin once so it can be forwarded verbatim to `python -m graphify hook-guard <mode>`.
$stdinText = ''
if ($Mode -ne 'gemini') {
  try {
    if ([Console]::IsInputRedirected) {
      $stdinText = [Console]::In.ReadToEnd()
    }
  } catch { $stdinText = '' }
}

# Locate the shared repo Python with graphify installed (works across main checkout and linked worktrees).
$pythonExe = ''
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$candidates = New-Object System.Collections.Generic.List[string]

$markerFile = Join-Path $repoRoot 'graphify-out/.graphify_python'
if (Test-Path -LiteralPath $markerFile -PathType Leaf) {
  $m = ([IO.File]::ReadAllText($markerFile)).Trim()
  if ($m) { [void]$candidates.Add($m) }
}

$commonDir = (& git -C $repoRoot rev-parse --path-format=absolute --git-common-dir 2>$null)
if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace([string]$commonDir)) {
  $sharedRoot = Split-Path -Parent ([string]$commonDir).Trim()
  [void]$candidates.Add((Join-Path $sharedRoot '.dev/codex-toolchain/python/Scripts/python.exe'))
  [void]$candidates.Add((Join-Path $sharedRoot '.dev/codex-toolchain/python/bin/python'))
  $sharedMarker = Join-Path $sharedRoot 'graphify-out/.graphify_python'
  if (Test-Path -LiteralPath $sharedMarker -PathType Leaf) {
    $sm = ([IO.File]::ReadAllText($sharedMarker)).Trim()
    if ($sm) { [void]$candidates.Add($sm) }
  }
}

[void]$candidates.Add((Join-Path $repoRoot '.dev/codex-toolchain/python/Scripts/python.exe'))

foreach ($cand in ($candidates | Select-Object -Unique)) {
  if (-not [string]::IsNullOrWhiteSpace($cand) -and (Test-Path -LiteralPath $cand -PathType Leaf)) {
    $pythonExe = $cand
    break
  }
}

try {
  $psi = New-Object System.Diagnostics.ProcessStartInfo
  if ($pythonExe) {
    $psi.FileName = $pythonExe
    $psi.Arguments = "-m graphify hook-guard $Mode"
  } elseif (Get-Command graphify -ErrorAction SilentlyContinue) {
    $psi.FileName = (Get-Command graphify).Source
    $psi.Arguments = "hook-guard $Mode"
  } else {
    Write-FallbackAllow
  }
  $workDir = $repoRoot
  if (-not (Test-Path -LiteralPath (Join-Path $repoRoot 'graphify-out/graph.json') -PathType Leaf) -and
      $sharedRoot -and (Test-Path -LiteralPath (Join-Path $sharedRoot 'graphify-out/graph.json') -PathType Leaf)) {
    $workDir = $sharedRoot
  }
  $psi.WorkingDirectory = $workDir
  $psi.UseShellExecute = $false
  $psi.RedirectStandardInput = $true
  $psi.RedirectStandardOutput = $true
  $psi.RedirectStandardError = $true
  $psi.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
  $psi.StandardErrorEncoding = [Text.UTF8Encoding]::new($false)
  $psi.EnvironmentVariables['PYTHONUTF8'] = '1'
  $psi.EnvironmentVariables['PYTHONIOENCODING'] = 'utf-8'

  $proc = [System.Diagnostics.Process]::Start($psi)
  if ($null -eq $proc) { Write-FallbackAllow }
  if ($stdinText) {
    $utf8 = [Text.UTF8Encoding]::new($false)
    $bytes = $utf8.GetBytes($stdinText)
    $proc.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
  }
  $proc.StandardInput.Close()
  $out = $proc.StandardOutput.ReadToEnd()
  if (-not $proc.WaitForExit(8000)) {
    try { $proc.Kill() } catch {}
    Write-FallbackAllow
  }
  if ($proc.ExitCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($out)) {
    [Console]::Out.Write($out)
    exit 0
  }
} catch {}

Write-FallbackAllow
