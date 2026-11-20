[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..\..")).Path

# 1. Verify SQL migrations stay LF so schema checksums match Linux container builds.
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

# 2. Enforce GitHub SSoT boundary: no internal backlog/notes/secrets tracked in Git.
Push-Location -LiteralPath $root
try {
  $tracked = @(git ls-files)
  $forbiddenPatterns = @(
    '^docs/STATE\.md$',
    '^docs/decisions/',
    '^docs/reports/',
    '^docs/operations/',
    '(^|/)\.env(\.|$)',
    '\.keytab$'
  )
  foreach ($file in $tracked) {
    foreach ($pat in $forbiddenPatterns) {
      if ($file -match $pat) {
        throw "Forbidden non-SSoT or secret file is tracked in Git: $file"
      }
    }
  }

  # 3. Run Rust workspace tests when Cargo.toml exists.
  if (Test-Path -LiteralPath (Join-Path $root "Cargo.toml")) {
    & cargo test --workspace
    if ($LASTEXITCODE -ne 0) {
      throw "cargo test --workspace failed with exit code $LASTEXITCODE."
    }
  }
} finally {
  Pop-Location
}

Write-Output "PASS verify"
exit 0
