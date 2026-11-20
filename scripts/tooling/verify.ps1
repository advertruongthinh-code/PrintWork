[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..\..")).Path

# Verify SQL migrations stay LF so schema checksums match Linux container builds.
$migrationsDir = Join-Path $root "server\migrations"
if (Test-Path -LiteralPath $migrationsDir) {
  $sqlFiles = Get-ChildItem -LiteralPath $migrationsDir -Filter "*.sql" -File
  foreach ($sql in $sqlFiles) {
    $bytes = [System.IO.File]::ReadAllBytes($sql.FullName)
    for ($i = 0; $i -lt ($bytes.Length - 1); $i++) {
      if ($bytes[$i] -eq 13 -and $bytes[$i + 1] -eq 10) {
        $rel = [System.IO.Path]::GetRelativePath($root, $sql.FullName)
        throw "SQL migration contains CRLF line endings: $rel"
      }
    }
  }
}

# Preserve flat layout under docs/reports.
$reportsRoot = Join-Path $root "docs\reports"
if (Test-Path -LiteralPath $reportsRoot) {
  $nestedDirs = @(Get-ChildItem -LiteralPath $reportsRoot -Directory -Recurse)
  if ($nestedDirs.Count -gt 0) {
    $rels = $nestedDirs | ForEach-Object { [System.IO.Path]::GetRelativePath($root, $_.FullName) }
    throw "Reports must be direct children of docs/reports: $($rels -join ', ')"
  }
}

Push-Location -LiteralPath $root
try {
  & cargo test --workspace
  if ($LASTEXITCODE -ne 0) {
    throw "cargo test --workspace failed with exit code $LASTEXITCODE."
  }
} finally {
  Pop-Location
}

Write-Output "PASS verify"
exit 0
