Set-StrictMode -Version Latest

function Get-PrintWorkRelativePath {
  param(
    [Parameter(Mandatory = $true)]
    [string]$BaseDir,
    [Parameter(Mandatory = $true)]
    [string]$FullPath
  )

  $baseNorm = ([System.IO.Path]::GetFullPath($BaseDir)).Replace('\', '/').TrimEnd('/') + '/'
  $fullNorm = ([System.IO.Path]::GetFullPath($FullPath)).Replace('\', '/')
  if ($fullNorm.StartsWith($baseNorm, [System.StringComparison]::OrdinalIgnoreCase)) {
    return $fullNorm.Substring($baseNorm.Length)
  }
  return $fullNorm
}

function Get-PrintWorkManifestHash {
  param(
    [Parameter(Mandatory = $true)]
    [System.Collections.Generic.IEnumerable[object]]$Items
  )

  $sorted = $Items |
    Sort-Object -Property Rel -Culture ([System.Globalization.CultureInfo]::InvariantCulture) -Unique

  $sha256 = [System.Security.Cryptography.SHA256]::Create()
  $sb = New-Object System.Text.StringBuilder
  try {
    foreach ($item in $sorted) {
      if (-not (Test-Path -LiteralPath $item.Full -PathType Leaf)) {
        continue
      }
      $bytes = [System.IO.File]::ReadAllBytes($item.Full)
      $fileHash = [System.BitConverter]::ToString($sha256.ComputeHash($bytes)).Replace('-', '').ToLowerInvariant()
      [void]$sb.Append($item.Rel).Append(':').Append($fileHash).Append("`n")
    }
    $manifestBytes = [System.Text.Encoding]::UTF8.GetBytes($sb.ToString())
    return [System.BitConverter]::ToString($sha256.ComputeHash($manifestBytes)).Replace('-', '').ToLowerInvariant()
  } finally {
    $sha256.Dispose()
  }
}

function Get-PrintWorkDesktopFingerprint {
  param(
    [Parameter(Mandatory = $true)]
    [string]$RepoRoot
  )

  $desktopRoot = Join-Path $RepoRoot "client\src\PrintWork.Desktop"
  if (-not (Test-Path -LiteralPath $desktopRoot)) {
    return ""
  }

  $allowedExts = @('.xaml', '.cs', '.resx', '.csproj', '.manifest')
  $items = Get-ChildItem -LiteralPath $desktopRoot -Recurse -File |
    Where-Object {
      $full = $_.FullName
      $ext = [System.IO.Path]::GetExtension($full).ToLowerInvariant()
      ($ext -in $allowedExts) -and
        ($full -notmatch '[\\/](bin|obj)[\\/]') -and
        (-not $full.EndsWith('.Designer.cs', [System.StringComparison]::OrdinalIgnoreCase))
    } |
    ForEach-Object {
      $rel = Get-PrintWorkRelativePath -BaseDir $RepoRoot -FullPath $_.FullName
      [PSCustomObject]@{ Rel = $rel; Full = $_.FullName }
    }

  return Get-PrintWorkManifestHash -Items $items
}

function Get-PrintWorkVerifyFingerprint {
  param(
    [Parameter(Mandatory = $true)]
    [string]$RepoRoot
  )

  $allowedExts = @('.cs', '.xaml', '.resx', '.csproj', '.sln', '.props', '.manifest', '.config', '.rs', '.toml', '.lock', '.sql', '.ps1', '.iss', '.json', '.yml', '.yaml', '.cer')
  $roots = @(
    (Join-Path $RepoRoot "client\src"),
    (Join-Path $RepoRoot "client\tests"),
    (Join-Path $RepoRoot "server\src"),
    (Join-Path $RepoRoot "server\tests"),
    (Join-Path $RepoRoot "server\migrations"),
    (Join-Path $RepoRoot "crates\printwork-thumbs\src"),
    (Join-Path $RepoRoot "scripts\tooling"),
    (Join-Path $RepoRoot ".agents\hooks"),
    (Join-Path $RepoRoot ".githooks"),
    (Join-Path $RepoRoot "installer")
  )

  $items = New-Object 'System.Collections.Generic.List[object]'
  foreach ($dir in $roots) {
    if (-not (Test-Path -LiteralPath $dir)) {
      continue
    }
    foreach ($f in (Get-ChildItem -LiteralPath $dir -Recurse -File)) {
      $full = $f.FullName
      $ext = [System.IO.Path]::GetExtension($full).ToLowerInvariant()
      $name = $f.Name
      if ((($ext -in $allowedExts) -or ($name -eq 'pre-push')) -and
          ($full -notmatch '[\\/](bin|obj|target|\.dev)[\\/]') -and
          (-not $full.EndsWith('.Designer.cs', [System.StringComparison]::OrdinalIgnoreCase))) {
        $rel = Get-PrintWorkRelativePath -BaseDir $RepoRoot -FullPath $full
        $items.Add([PSCustomObject]@{ Rel = $rel; Full = $full })
      }
    }
  }

  foreach ($extraRel in @(
    'Cargo.toml', 'Cargo.lock', 'server/Cargo.toml', 'crates/printwork-thumbs/Cargo.toml',
    'client/PrintWork.sln', 'client/Directory.Build.props',
    '.agents/hooks.json', '.githooks/pre-push', 'VERSION',
    'deploy/Dockerfile', 'deploy/Dockerfile.thumbs', 'deploy/docker-compose.yml', 'deploy/.env.example',
    '.github/workflows/ci.yml', '.github/workflows/release.yml'
  )) {
    $extraFull = Join-Path $RepoRoot ($extraRel.Replace('/', '\'))
    if (Test-Path -LiteralPath $extraFull -PathType Leaf) {
      $items.Add([PSCustomObject]@{ Rel = $extraRel; Full = $extraFull })
    }
  }

  return Get-PrintWorkManifestHash -Items $items
}
