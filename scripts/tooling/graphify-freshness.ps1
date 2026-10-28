. (Join-Path $PSScriptRoot "common.ps1")

function Get-GraphifyStatePath {
  param([Parameter(Mandatory)][string]$Name)
  return Join-Path (Get-ProjectRoot) ".tooling\state\graphify\$Name"
}

function Get-GraphifyStructuralFingerprint {
  $root = Get-ProjectRoot
  $excludedTopLevel = @(
    ".git",
    ".tooling",
    ".serena",
    "graphify-out",
    "node_modules",
    "dist",
    "build",
    "coverage",
    "playwright-report",
    "test-results"
  )
  $records = [System.Collections.Generic.List[string]]::new()

  foreach ($file in Get-ChildItem -LiteralPath $root -Force -Recurse -File) {
    $relative = $file.FullName.Substring($root.Length).TrimStart([char[]]@("\", "/")).Replace("\", "/")
    $topLevel = $relative.Split("/")[0]
    if ($excludedTopLevel -contains $topLevel) {
      continue
    }
    $records.Add("$relative|$($file.Length)|$($file.LastWriteTimeUtc.Ticks)")
  }

  $bytes = [System.Text.UTF8Encoding]::new($false).GetBytes((@($records | Sort-Object) -join [Environment]::NewLine))
  $sha = [System.Security.Cryptography.SHA256]::Create()
  try {
    return (($sha.ComputeHash($bytes) | ForEach-Object { $_.ToString("x2") }) -join "")
  } finally {
    $sha.Dispose()
  }
}

function Get-StoredGraphifyFingerprint {
  $path = Get-GraphifyStatePath "fingerprint.txt"
  if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
    return $null
  }
  return (Get-Content -LiteralPath $path -Raw).Trim()
}

function Set-StoredGraphifyFingerprint {
  param([Parameter(Mandatory)][string]$Fingerprint)

  Initialize-ToolingState
  $path = Get-GraphifyStatePath "fingerprint.txt"
  $temporary = "$path.$PID.tmp"
  [System.IO.File]::WriteAllText(
    $temporary,
    "$Fingerprint$([Environment]::NewLine)",
    [System.Text.UTF8Encoding]::new($false)
  )
  Move-Item -LiteralPath $temporary -Destination $path -Force
}

function Test-GraphifyStructuralUpdateRequired {
  $stored = Get-StoredGraphifyFingerprint
  if (-not $stored) {
    return $true
  }
  return $stored -ne (Get-GraphifyStructuralFingerprint)
}

function Invoke-GraphifyStructuralUpdate {
  param([string]$EventLabel = "GraphifyWrapper")

  Initialize-ToolingState
  $root = Get-ProjectRoot
  if (-not (Test-GraphifyStructuralUpdateRequired)) {
    return [pscustomobject]@{
      fresh = $true
      updated = $false
      message = "Graphify structural graph is fresh."
    }
  }

  Set-GitSafeDirectory -Root $root
  $before = Get-GraphifyStructuralFingerprint
  $log = Join-Path $root ".tooling\logs\graphify-structural-update.log"

  Push-Location -LiteralPath $root
  try {
    $output = & (Get-GraphifyExe) update $root 2>&1 | Out-String
    $exitCode = $LASTEXITCODE
  } finally {
    Pop-Location
  }

  [System.IO.File]::AppendAllText(
    $log,
    "$(Get-Date -Format o) [$EventLabel] exit=$exitCode$([Environment]::NewLine)$output$([Environment]::NewLine)",
    [System.Text.UTF8Encoding]::new($false)
  )

  if ($exitCode -ne 0) {
    return [pscustomobject]@{
      fresh = $false
      updated = $false
      message = "Graphify structural update failed. Inspect .tooling/logs/graphify-structural-update.log."
    }
  }

  $after = Get-GraphifyStructuralFingerprint
  if ($after -ne $before) {
    return [pscustomobject]@{
      fresh = $false
      updated = $true
      message = "Files changed during the Graphify structural update; run the query again."
    }
  }

  Set-StoredGraphifyFingerprint -Fingerprint $after
  return [pscustomobject]@{
    fresh = $true
    updated = $true
    message = "Graphify structural graph was updated without semantic extraction."
  }
}

function Get-GraphifySemanticStatus {
  $root = Get-ProjectRoot
  $manifest = Join-Path $root "graphify-out\manifest.json"
  if (-not (Test-Path -LiteralPath $manifest -PathType Leaf)) {
    return [pscustomobject]@{
      available = $false
      pending_count = $null
      pending_files = @()
      error = "Graphify manifest is missing."
    }
  }

  $helper = Join-Path $PSScriptRoot "graphify-semantic-status.py"
  try {
    $raw = & (Get-GlobalPython) $helper $root $manifest 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) {
      throw $raw.Trim()
    }
    return ($raw.Trim() | ConvertFrom-Json)
  } catch {
    return [pscustomobject]@{
      available = $false
      pending_count = $null
      pending_files = @()
      error = $_.Exception.Message
    }
  }
}
