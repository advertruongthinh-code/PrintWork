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

Push-Location -LiteralPath $root
try {
  $tracked = @(git ls-files)

  # 2. Enforce GitHub SSoT boundary: no internal backlog/notes/secrets tracked in Git.
  $forbiddenPatterns = @(
    '^docs/STATE\.md$',
    '^docs/decisions/',
    '^docs/reports/',
    '^docs/operations/',
    '(^|/)\.env(\.|$)',
    '\.keytab$',
    '\.pem$',
    '\.key$'
  )
  foreach ($file in $tracked) {
    foreach ($pat in $forbiddenPatterns) {
      if ($file -match $pat) {
        throw "Forbidden non-SSoT or secret file is tracked in Git: $file"
      }
    }
  }

  # 3. Block emoji characters in tracked text files (deterministic enforcement).
  $textExtensions = @('.md', '.ps1', '.json', '.toml', '.yml', '.yaml', '.rs', '.c', '.h', '.cpp', '.hpp', '.txt', '.sh', '.sql', '.js', '.ts', '.tsx', '.py', '.go', '.cs')
  $emojiRegex = [regex]'[\uD83C-\uDBFF][\uDC00-\uDFFF]|[\u2600-\u26FF\u2700-\u27BF]'
  foreach ($file in $tracked) {
    $ext = [System.IO.Path]::GetExtension($file).ToLowerInvariant()
    if ($ext -notin $textExtensions) { continue }
    $full = Join-Path $root $file
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
    $lines = [System.IO.File]::ReadAllLines($full)
    for ($ln = 0; $ln -lt $lines.Length; $ln++) {
      if ($emojiRegex.IsMatch($lines[$ln])) {
        throw "Emoji or forbidden symbol found at ${file}:$($ln + 1)"
      }
    }
  }

  # 4. Validate root VERSION file follows SemVer when present.
  $versionFile = Join-Path $root "VERSION"
  if (Test-Path -LiteralPath $versionFile) {
    $ver = ([System.IO.File]::ReadAllText($versionFile)).Trim()
    if ($ver -notmatch '^\d+\.\d+\.\d+(-rc\.\d+)?$') {
      throw "Invalid SemVer in VERSION file: '$ver'"
    }
  }

  # 5. Run Rust workspace tests when Cargo.toml exists.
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
