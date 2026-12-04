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
  if ($fullNorm.TrimEnd('/') -ieq $baseNorm.TrimEnd('/')) {
    return ""
  }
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

  return Get-PrintWorkUiFingerprint -RepoRoot $RepoRoot -Project "PrintWork.Desktop"
}

function Get-PrintWorkDeployerFingerprint {
  param([Parameter(Mandatory = $true)][string]$RepoRoot)

  return Get-PrintWorkUiFingerprint -RepoRoot $RepoRoot -Project "PrintWork.Deployer" -IncludeDesktopThemes
}

function Get-PrintWorkDeployerSmokeFiles {
  foreach ($screen in @('w1','w2','w3','w4','advanced','data','danger-dialog','hostkey-dialog','acl-dialog')) {
    foreach ($theme in @('light','dark')) { "deployer-$screen-$theme.png" }
  }
}

function Get-PrintWorkUiFingerprint {
  param([string]$RepoRoot, [string]$Project, [switch]$IncludeDesktopThemes)

  $projectRoot = Join-Path (Join-Path $RepoRoot 'client/src') $Project
  if (-not (Test-Path -LiteralPath $projectRoot)) {
    return ""
  }

  $allowedExts = @('.xaml', '.cs', '.resx', '.csproj', '.manifest')
  $files = @(Get-ChildItem -LiteralPath $projectRoot -Recurse -File |
    Where-Object {
      $full = $_.FullName
      $ext = [System.IO.Path]::GetExtension($full).ToLowerInvariant()
      ($ext -in $allowedExts) -and
        ($full -notmatch '[\\/](bin|obj)[\\/]') -and
        (-not $full.EndsWith('.Designer.cs', [System.StringComparison]::OrdinalIgnoreCase))
    })
  if ($IncludeDesktopThemes) {
    foreach ($palette in @('Light.xaml', 'Dark.xaml')) {
      $file = Join-Path $RepoRoot ('client/src/PrintWork.Desktop/Themes/' + $palette)
      if (Test-Path -LiteralPath $file -PathType Leaf) {
        $files += Get-Item -LiteralPath $file
      }
    }
  }
  $items = @($files | ForEach-Object {
      $rel = Get-PrintWorkRelativePath -BaseDir $RepoRoot -FullPath $_.FullName
      [PSCustomObject]@{ Rel = $rel; Full = $_.FullName }
    })

  return Get-PrintWorkManifestHash -Items $items
}

function Get-PrintWorkVerifyFingerprint {
  param(
    [Parameter(Mandatory = $true)]
    [string]$RepoRoot
  )

  $allowedExts = @('.cs', '.xaml', '.resx', '.csproj', '.sln', '.props', '.manifest', '.config', '.rs', '.c', '.h', '.toml', '.lock', '.sql', '.ps1', '.iss', '.json', '.yml', '.yaml', '.cer')
  $roots = @(
    (Join-Path (Join-Path $RepoRoot 'client') 'src'),
    (Join-Path (Join-Path $RepoRoot 'client') 'tests'),
    (Join-Path (Join-Path $RepoRoot 'server') 'src'),
    (Join-Path (Join-Path $RepoRoot 'server') 'tests'),
    (Join-Path (Join-Path $RepoRoot 'server') 'migrations'),
    (Join-Path (Join-Path (Join-Path $RepoRoot 'crates') 'printwork-thumbs') 'src'),
    (Join-Path (Join-Path $RepoRoot 'scripts') 'tooling'),
    (Join-Path (Join-Path $RepoRoot 'scripts') 'release'),
    (Join-Path (Join-Path $RepoRoot '.agents') 'hooks'),
    (Join-Path $RepoRoot '.githooks'),
    (Join-Path $RepoRoot 'installer')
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
      if ((($ext -in $allowedExts) -or ($name -in @('pre-commit', 'pre-push'))) -and
          ($full -notmatch '[\\/](bin|obj|target|\.dev)[\\/]') -and
          (-not $full.EndsWith('.Designer.cs', [System.StringComparison]::OrdinalIgnoreCase))) {
        $rel = Get-PrintWorkRelativePath -BaseDir $RepoRoot -FullPath $full
        $items.Add([PSCustomObject]@{ Rel = $rel; Full = $full })
      }
    }
  }

  foreach ($extraRel in @(
    'Cargo.toml', 'Cargo.lock', 'server/Cargo.toml', 'server/build.rs', 'crates/printwork-thumbs/Cargo.toml',
    'client/PrintWork.sln', 'client/Directory.Build.props',
    '.agents/hooks.json', '.codex/hooks.json', '.claude/settings.json',
    '.serena/project.yml', '.graphifyignore', '.githooks/pre-push', 'VERSION',
    'deploy/Dockerfile', 'deploy/Dockerfile.thumbs', 'deploy/docker-compose.yml', 'deploy/docker-compose.production.yml', 'deploy/.env.example',
    '.github/workflows/ci.yml', '.github/workflows/release.yml'
  )) {
    $extraFull = Join-Path $RepoRoot ($extraRel.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
    if (Test-Path -LiteralPath $extraFull -PathType Leaf) {
      $items.Add([PSCustomObject]@{ Rel = $extraRel; Full = $extraFull })
    }
  }

  return Get-PrintWorkManifestHash -Items $items
}

function Get-PrintWorkVerifiedIndexTree([string]$RepoRoot) {
  $null = & git -C $RepoRoot diff --no-ext-diff --quiet -- 2>$null
  if ($LASTEXITCODE -ne 0) { return '' }
  $untracked = @(& git -C $RepoRoot ls-files --others --exclude-standard 2>$null)
  if ($LASTEXITCODE -ne 0 -or $untracked.Count -gt 0) { return '' }
  $tree = (& git -C $RepoRoot write-tree 2>$null | Out-String).Trim()
  if ($LASTEXITCODE -ne 0 -or $tree -notmatch '^(?:[a-f0-9]{40}|[a-f0-9]{64})$') { return '' }
  return $tree
}

function Get-PrintWorkCodeAstFingerprint {
  param(
    [Parameter(Mandatory = $true)]
    [string]$RepoRoot
  )

  $allowedExts = @('.cs', '.rs', '.toml', '.sln', '.csproj', '.props', '.c', '.h')
  $roots = @(
    (Join-Path (Join-Path $RepoRoot 'client') 'src'),
    (Join-Path (Join-Path $RepoRoot 'client') 'tests'),
    (Join-Path (Join-Path $RepoRoot 'server') 'src'),
    (Join-Path (Join-Path $RepoRoot 'server') 'tests'),
    (Join-Path (Join-Path (Join-Path $RepoRoot 'crates') 'printwork-thumbs') 'src')
  )

  $items = New-Object 'System.Collections.Generic.List[object]'
  foreach ($dir in $roots) {
    if (-not (Test-Path -LiteralPath $dir)) {
      continue
    }
    foreach ($f in (Get-ChildItem -LiteralPath $dir -Recurse -File)) {
      $full = $f.FullName
      $ext = [System.IO.Path]::GetExtension($full).ToLowerInvariant()
      if (($ext -in $allowedExts) -and
          ($full -notmatch '[\\/](bin|obj|target|\.dev)[\\/]') -and
          (-not $full.EndsWith('.Designer.cs', [System.StringComparison]::OrdinalIgnoreCase))) {
        $rel = Get-PrintWorkRelativePath -BaseDir $RepoRoot -FullPath $full
        $items.Add([PSCustomObject]@{ Rel = $rel; Full = $full })
      }
    }
  }

  foreach ($extraRel in @(
    'Cargo.toml', 'server/Cargo.toml', 'crates/printwork-thumbs/Cargo.toml',
    'client/PrintWork.sln', 'client/Directory.Build.props', '.graphifyignore'
  )) {
    $extraFull = Join-Path $RepoRoot ($extraRel.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
    if (Test-Path -LiteralPath $extraFull -PathType Leaf) {
      $items.Add([PSCustomObject]@{ Rel = $extraRel; Full = $extraFull })
    }
  }

  return Get-PrintWorkManifestHash -Items $items
}

function Resolve-PrintWorkRepoRelPath {
  param(
    [Parameter(Mandatory = $true)]
    [AllowEmptyString()]
    [string]$RawPath,
    [Parameter(Mandatory = $true)]
    [string]$RepoRoot,
    [string]$WorkingDirectory = ''
  )

  if ([string]::IsNullOrWhiteSpace($RawPath)) {
    return ""
  }
  $s = $RawPath.Trim()
  if ($s.Length -ge 2 -and $s.StartsWith('"') -and $s.EndsWith('"')) {
    try {
      $unq = $s | ConvertFrom-Json
      if ($null -ne $unq) { $s = [string]$unq }
    } catch {
      $s = $s.Trim('"')
    }
  }
  $s = $s.Replace('\', '/').Trim()
  if ([string]::IsNullOrWhiteSpace($s)) {
    return ""
  }
  try {
    if ((-not [System.IO.Path]::IsPathRooted($s)) -and ($s -match '^[A-Za-z]:/')) {
      return $s
    }
    $candidate = if ([System.IO.Path]::IsPathRooted($s)) {
      $s
    } else {
      $baseDir = if ([System.IO.Path]::IsPathFullyQualified($WorkingDirectory)) { $WorkingDirectory } else { $RepoRoot }
      Join-Path $baseDir ($s.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
    }
    $full = [System.IO.Path]::GetFullPath($candidate)
    return Get-PrintWorkRelativePath -BaseDir $RepoRoot -FullPath $full
  } catch {
    $rootNorm = $RepoRoot.Replace('\', '/').TrimEnd('/') + '/'
    if ($s.StartsWith($rootNorm, [System.StringComparison]::OrdinalIgnoreCase)) {
      $s = $s.Substring($rootNorm.Length)
    }
    while ($s.StartsWith('./')) {
      $s = $s.Substring(2)
    }
    return ($s -replace '/+', '/')
  }
}

function Get-PrintWorkSensitiveZone {
  param(
    [Parameter(Mandatory = $true)]
    [AllowEmptyString()]
    [string]$RelPath
  )

  if ([string]::IsNullOrWhiteSpace($RelPath)) {
    return ""
  }
  $norm = ($RelPath.Replace('\', '/').Trim() -replace '/+', '/')
  while ($norm.StartsWith('./')) {
    $norm = $norm.Substring(2)
  }
  $lower = $norm.ToLowerInvariant()

  if ($lower -match '^server/(migrations/|src/db/mod\.rs$)') {
    return 'schema'
  }
  if ($lower -match '^server/src/(auth\.rs|krb5_shim\.c|db/sessions\.rs|routes/mod\.rs)$' -or
      $lower -match '^client/src/printwork\.core/services/(certificatepinvalidator|rememberedsessionstore)\.cs$' -or
      $lower -match '^client/src/printwork\.desktop/trusted-endpoints\.json$') {
    return 'auth'
  }
  if ($lower -match '^server/src/events\.rs$' -or
      $lower -match '^client/src/printwork\.core/services/(sseeventlistener|routeselector)\.cs$') {
    return 'realtime'
  }
  if ($lower -match '^server/src/(routes/orders\.rs|db/orders\.rs|files\.rs)$') {
    return 'order-publish'
  }
  if ($lower -match '^server/src/routes/system\.rs$' -or
      $lower -match '^client/src/printwork\.core/services/(trustedupdatekeys|updateservice)\.cs$' -or
      $lower -match '^client/src/printwork\.desktop/views/updategatewindow\.xaml(\.cs)?$' -or
      $lower -match '^installer/') {
    return 'update'
  }
  if ($lower -match '^(deploy/|scripts/release/|client/src/printwork\.deployer(?:\.[^/]+)?/|\.github/workflows/release\.yml$)') {
    return 'deploy-backup'
  }

  return ""
}

function Get-PrintWorkApprovedSpecs {
  param(
    [Parameter(Mandatory = $true)]
    [string]$RepoRoot
  )

  $specs = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
  $domainPath = Join-Path (Join-Path $RepoRoot 'docs') 'domain.md'
  if (Test-Path -LiteralPath $domainPath -PathType Leaf) {
    [void]$specs.Add('docs/domain.md')
  }
  $sitemapPath = Join-Path (Join-Path (Join-Path $RepoRoot 'docs') 'designs') 'SITEMAP.md'
  if (Test-Path -LiteralPath $sitemapPath -PathType Leaf) {
    foreach ($line in [System.IO.File]::ReadAllLines($sitemapPath)) {
      if ($line -match '^\|\s*\[[^\]]+\]\(([^)]+\.md)\)\s*\|\s*(approved|implemented)\s*\|') {
        $rel = ('docs/designs/' + $Matches[1].Replace('\', '/').TrimStart('./'))
        [void]$specs.Add($rel)
      }
    }
  }
  return $specs
}

function Protect-PrintWorkSecretText {
  param(
    [AllowEmptyString()]
    [string]$Text,
    [int]$MaxLength = 400
  )

  if ([string]::IsNullOrWhiteSpace($Text)) { return '' }
  $clean = $Text
  $clean = [regex]::Replace($clean, '(?s)-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----.*?(?:-----END [A-Z0-9 ]*PRIVATE KEY-----|\z)', '[REDACTED_KEY]')
  $clean = [regex]::Replace($clean, '(?i)\b(Authorization\s*:\s*)?(Bearer|Basic|Token)\s+[A-Za-z0-9._~+/=-]{8,}', '$1$2 [REDACTED]')
  $clean = [regex]::Replace($clean, '([a-zA-Z][a-zA-Z0-9+.-]*://)[^\s/@:]+:[^\s/@]+@', '$1[REDACTED]@')
  $clean = [regex]::Replace($clean, '(?i)(["'']?[A-Za-z0-9_]*(?:api[_-]?key|password|passwd|access[_-]?token|refresh[_-]?token|client_secret|private_key|secret)[A-Za-z0-9_]*["'']?\s*[:=]\s*)(?:"[^"]*"|''[^'']*''|\S+)', '${1}[REDACTED]')
  $clean = [regex]::Replace($clean, '\b(?:gh[pousr]_[A-Za-z0-9_]{12,}|github_pat_[A-Za-z0-9_]{12,}|sk-[A-Za-z0-9_-]{12,}|AIza[0-9A-Za-z_-]{20,}|AKIA[0-9A-Z]{12,})', '[REDACTED_TOKEN]')
  $clean = ([regex]::Replace($clean, '\s+', ' ')).Trim()
  if ($MaxLength -gt 3 -and $clean.Length -gt $MaxLength) {
    return $clean.Substring(0, $MaxLength - 3) + '...'
  }
  return $clean
}

function Test-PrintWorkSafeTranscriptPath {
  param(
    [AllowEmptyString()]
    [string]$TranscriptPath
  )

  if ([string]::IsNullOrWhiteSpace($TranscriptPath)) { return $false }
  $trimmed = $TranscriptPath.Trim()
  if ($trimmed -match '^(\\\\|//)') { return $false }
  if (-not $trimmed.EndsWith('.jsonl', [StringComparison]::OrdinalIgnoreCase)) { return $false }
  if ($trimmed -match '(?i)(^|[\\/])(\.git|\.env(?!\.example$)|secrets?|credentials?|id_(?:rsa|ed25519|ecdsa)|[^\\/]*_(?:ed25519|rsa))([.\\/]|$)' -or
      $trimmed -match '(?i)\.(keytab|pem|key|pfx|p12|db|sqlite[0-9]*)([.-]|$)') {
    return $false
  }
  if (-not [System.IO.File]::Exists($trimmed)) { return $false }
  try {
    $item = Get-Item -LiteralPath $trimmed -Force -ErrorAction Stop
    if ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) { return $false }
    $dir = $item.Directory
    while ($null -ne $dir) {
      if ($dir.Attributes -band [System.IO.FileAttributes]::ReparsePoint) { return $false }
      $dir = $dir.Parent
    }
  } catch {
    return $false
  }
  return $true
}

function Get-PrintWorkCodexRegisteredTranscript {
  param([string]$RepoRoot, [string]$SessionId)

  if ($SessionId -notmatch '^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$') { return '' }
  $registry = Join-Path $RepoRoot '.dev/handoff/sessions.json'
  if (-not (Test-Path -LiteralPath $registry -PathType Leaf)) { return '' }

  try {
    foreach ($path in @($registry, (Split-Path -Parent $registry), (Join-Path $RepoRoot '.dev'))) {
      if ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { return '' }
    }
    $sessions = (Get-Content -LiteralPath $registry -Raw | ConvertFrom-Json -AsHashtable).sessions
    $entries = @($sessions | Where-Object {
      $_.agent -eq "codex:${SessionId}" -and $_.provider -eq 'codex' -and $_.session_id -eq $SessionId
    })
    if ($entries.Count -ne 1) { return '' }
    $candidate = [string]$entries[0].transcript_path
    if (-not (Test-PrintWorkSafeTranscriptPath $candidate)) { return '' }
    $header = Get-Content -LiteralPath $candidate -TotalCount 1 | ConvertFrom-Json -AsHashtable
    if ($header.type -ne 'session_meta' -or $header.payload.id -ne $SessionId -or -not $header.payload.cwd) { return '' }
    $registeredRoot = (& git -C ([string]$header.payload.cwd) rev-parse --show-toplevel 2>$null | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or -not $registeredRoot) { return '' }
    $sessionCheckout = [IO.Path]::GetFullPath($registeredRoot).Replace('\', '/').TrimEnd('/')
    $checkout = [IO.Path]::GetFullPath($RepoRoot).Replace('\', '/').TrimEnd('/')
    $comparison = if ([IO.Path]::DirectorySeparatorChar -eq '\') { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
    if ($sessionCheckout.Equals($checkout, $comparison)) {
      return $candidate
    }
  } catch {
    return ''
  }
  return ''
}

function Test-PrintWorkGraphifyCliCommand {
  param(
    [AllowEmptyString()]
    [string]$Command
  )

  if ([string]::IsNullOrWhiteSpace($Command)) { return $false }
  $exe = '(?:"(?:[^"\r\n]*[/\\])?{0}"|''(?:[^''\r\n]*[/\\])?{0}''|(?:[^\s"'';&|]*[/\\])?{0})'
  $gExe = $exe -f 'graphify(?:\.exe)?'
  $pExe = $exe -f 'python(?:[0-9.]+)?(?:\.exe)?'
  $pat = '(?:^|[;&|\r\n])\s*&?\s*(?:{0}|{1}\s+-m\s+graphify)\s+(?:query|path|explain)\b' -f $gExe, $pExe
  return ($Command -match $pat)
}

function Read-PrintWorkNormalizedTranscript {
  param(
    [Parameter(Mandatory = $true)]
    [AllowEmptyString()]
    [string]$TranscriptPath,
    [int]$TailLines = 800
  )

  $records = New-Object 'System.Collections.Generic.List[object]'
  $codexWorkingDirectory = ''
  if (-not (Test-PrintWorkSafeTranscriptPath $TranscriptPath)) {
    return ,$records.ToArray()
  }

  $errPattern = 'Language server status:\s*error|language server manager is not initialized|not allowed in this context|tool .* is not allowed'
  $mcpUnavailPattern = '(?i)not allowed in this context|tool .* is not allowed'
  $shellFailPattern = '(?m)^(?:Command|Process) exited with code [1-9]\d*\b|No module named graphify'
  $hookDenyPattern = 'Blocked (?:Graphify query|stale Graphify query|routing high-stakes|unsupported swarm|weak model|Codex model|model|review subagent|review/verification swarm worker|cross-agent CLI|mixed git commit|unscoped Serena|directory-scoped Serena|Rust/C# edit|direct Rust/C# edit|broad code grep|full-file raw read|reading >= 3|edit on |force-push|git reset|direct shell access|reading local \.env|git push|changing core\.hooksPath|git commit/push)'
  foreach ($line in @(Get-Content -LiteralPath $TranscriptPath -Tail $TailLines -Encoding UTF8)) {
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    $obj = $null
    try {
      $obj = $line | ConvertFrom-Json
    } catch {
      continue
    }
    if ($null -eq $obj) { continue }

    # 1. Gemini / Antigravity transcript schema
    if ($obj.PSObject.Properties['source']) {
      $src = [string]$obj.source
      if ($src -in @('USER', 'USER_EXPLICIT')) {
        $txt = if ($obj.PSObject.Properties['content'] -and $null -ne $obj.content) { [string]$obj.content } else { "" }
        $records.Add([PSCustomObject]@{ Role = 'user'; Text = $txt; ToolCalls = @(); IsError = $false; IsHookDenial = $false; ErrorText = ""; McpUnavailable = $false })
        continue
      }
      if ($src -eq 'MODEL') {
        $rawContent = if ($obj.PSObject.Properties['content'] -and $null -ne $obj.content) { [string]$obj.content } else { "" }
        $isDenial = $rawContent -match $hookDenyPattern
        $entryType = if ($obj.PSObject.Properties['type']) { [string]$obj.type } else { 'PLANNER_RESPONSE' }
        $statusStr = if ($obj.PSObject.Properties['status']) { [string]$obj.status } else { '' }
        $isShellFail = ($entryType -eq 'GENERIC') -and ($rawContent -match $shellFailPattern)
        $isErr = (-not $isDenial) -and ($entryType -eq 'GENERIC') -and (
          ($statusStr -eq 'ERROR') -or
          ($rawContent -match $errPattern) -or
          $isShellFail
        )
        $isMcpUnavail = (-not $isDenial) -and ($entryType -eq 'GENERIC') -and ($statusStr -eq 'ERROR') -and ($rawContent -match $mcpUnavailPattern)
        $tcs = New-Object 'System.Collections.Generic.List[object]'
        if ($obj.PSObject.Properties['tool_calls'] -and $null -ne $obj.tool_calls) {
          foreach ($tc in @($obj.tool_calls)) {
            if ($null -ne $tc -and $tc.PSObject.Properties['name']) {
              $tcArgs = if ($tc.PSObject.Properties['args']) { $tc.args } else { $null }
              $tcs.Add([PSCustomObject]@{ Name = [string]$tc.name; Args = $tcArgs })
            }
          }
        }
        $txt = if ($tcs.Count -eq 0 -and $entryType -eq 'PLANNER_RESPONSE') { $rawContent } else { "" }
        $role = if ($entryType -eq 'GENERIC') { 'tool_result' } else { 'assistant' }
        $errTxt = if ($isErr -and $rawContent) { $rawContent } else { "" }
        $records.Add([PSCustomObject]@{ Role = $role; Text = $txt; ToolCalls = $tcs.ToArray(); IsError = $isErr; IsHookDenial = $isDenial; ErrorText = $errTxt; McpUnavailable = $isMcpUnavail })
        continue
      }
      continue
    }

    $recType = if ($obj.PSObject.Properties['type']) { [string]$obj.type } else { "" }
    if ($recType -eq 'turn_context') {
      $codexWorkingDirectory = ''
      if ($obj.PSObject.Properties['payload'] -and $null -ne $obj.payload -and $obj.payload.PSObject.Properties['cwd']) {
        $codexWorkingDirectory = [string]$obj.payload.cwd
      }
      continue
    }

    # 2. Claude Code transcript schema ({ type: "user" | "assistant", message: { content: ... } })
    if ($recType -in @('user', 'assistant') -and $obj.PSObject.Properties['message'] -and $null -ne $obj.message) {
      $msg = $obj.message
      $contentVal = if ($msg.PSObject.Properties['content']) { $msg.content } else { $null }
      if ($recType -eq 'user') {
        if ($contentVal -is [string]) {
          $records.Add([PSCustomObject]@{ Role = 'user'; Text = $contentVal; ToolCalls = @(); IsError = $false; IsHookDenial = $false; ErrorText = ""; McpUnavailable = $false })
        } elseif ($null -ne $contentVal) {
          $toolResultRecs = New-Object 'System.Collections.Generic.List[object]'
          $userTexts = New-Object 'System.Collections.Generic.List[string]'
          foreach ($blk in @($contentVal)) {
            if ($null -eq $blk) { continue }
            $bType = if ($blk.PSObject.Properties['type']) { [string]$blk.type } else { "" }
            if ($bType -eq 'tool_result') {
              $resText = ""
              if ($blk.PSObject.Properties['content'] -and $null -ne $blk.content) {
                if ($blk.content -is [string]) {
                  $resText = $blk.content
                } else {
                  $parts = New-Object 'System.Collections.Generic.List[string]'
                  foreach ($cb in @($blk.content)) {
                    if ($null -ne $cb -and $cb.PSObject.Properties['text']) { $parts.Add([string]$cb.text) }
                  }
                  $resText = $parts -join "`n"
                }
              }
              $isDenial = $resText -match $hookDenyPattern
              $blkErr = $blk.PSObject.Properties['is_error'] -and [bool]$blk.is_error
              $isMcpUnavail = (-not $isDenial) -and $blkErr -and ($resText -match $mcpUnavailPattern)
              $isErr = (-not $isDenial) -and (
                $blkErr -or
                ($resText -match $errPattern)
              )
              $errTxt = if ($isErr -and $resText) { $resText } else { "" }
              $toolResultRecs.Add([PSCustomObject]@{ Role = 'tool_result'; Text = ""; ToolCalls = @(); IsError = $isErr; IsHookDenial = $isDenial; ErrorText = $errTxt; McpUnavailable = $isMcpUnavail })
            } elseif ($bType -eq 'text' -and $blk.PSObject.Properties['text']) {
              $userTexts.Add([string]$blk.text)
            }
          }
          if ($toolResultRecs.Count -gt 0) {
            foreach ($tr in $toolResultRecs) { $records.Add($tr) }
          } elseif ($userTexts.Count -gt 0) {
            $records.Add([PSCustomObject]@{ Role = 'user'; Text = ($userTexts -join "`n"); ToolCalls = @(); IsError = $false; IsHookDenial = $false; ErrorText = ""; McpUnavailable = $false })
          }
        }
        continue
      }
      if ($recType -eq 'assistant') {
        $tcs = New-Object 'System.Collections.Generic.List[object]'
        $asstTexts = New-Object 'System.Collections.Generic.List[string]'
        if ($contentVal -is [string]) {
          $asstTexts.Add($contentVal)
        } elseif ($null -ne $contentVal) {
          foreach ($blk in @($contentVal)) {
            if ($null -eq $blk) { continue }
            $bType = if ($blk.PSObject.Properties['type']) { [string]$blk.type } else { "" }
            if ($bType -eq 'tool_use' -and $blk.PSObject.Properties['name']) {
              $inp = if ($blk.PSObject.Properties['input']) { $blk.input } else { $null }
              $tcs.Add([PSCustomObject]@{ Name = [string]$blk.name; Args = $inp })
            } elseif ($bType -eq 'text' -and $blk.PSObject.Properties['text']) {
              $asstTexts.Add([string]$blk.text)
            }
          }
        }
        $records.Add([PSCustomObject]@{ Role = 'assistant'; Text = ($asstTexts -join "`n"); ToolCalls = $tcs.ToArray(); IsError = $false; IsHookDenial = $false; ErrorText = ""; McpUnavailable = $false })
        continue
      }
    }

    # 3. OpenAI Codex rollout transcript schema ({ type: "response_item" | "event_msg", payload: { ... } })
    if ($recType -eq 'event_msg' -and $obj.PSObject.Properties['payload'] -and $null -ne $obj.payload) {
      $pl = $obj.payload
      $pType = if ($pl.PSObject.Properties['type']) { [string]$pl.type } else { "" }
      if ($pType -eq 'user_message') {
        $uMsg = if ($pl.PSObject.Properties['message']) { [string]$pl.message } else { "" }
        $records.Add([PSCustomObject]@{ Role = 'user'; Text = $uMsg; ToolCalls = @(); IsError = $false; IsHookDenial = $false; ErrorText = ""; McpUnavailable = $false })
      } elseif ($pType -eq 'item_completed' -and $pl.PSObject.Properties['item'] -and $null -ne $pl.item) {
        # Code-mode MCP calls are recorded as host events instead of response items.
        $item = $pl.item
        if ($item.type -eq 'McpToolCall' -and $item.status -eq 'completed' -and
            $item.server -in @('graphify', 'serena') -and $item.tool -match '^[a-z_]+$' -and
            $null -ne $item.result -and -not $item.result.isError) {
          $tcs = @([PSCustomObject]@{ Name = "mcp__$($item.server)__$($item.tool)"; Args = $item.arguments })
          $records.Add([PSCustomObject]@{ Role = 'assistant'; Text = ""; ToolCalls = $tcs; IsError = $false; IsHookDenial = $false; ErrorText = ""; McpUnavailable = $false; WorkingDirectory = $codexWorkingDirectory })
          $records.Add([PSCustomObject]@{ Role = 'tool_result'; Text = ""; ToolCalls = @(); IsError = $false; IsHookDenial = $false; ErrorText = ""; McpUnavailable = $false })
        }
      }
      continue
    }
    if ($recType -eq 'response_item' -and $obj.PSObject.Properties['payload'] -and $null -ne $obj.payload) {
      $pl = $obj.payload
      $pType = if ($pl.PSObject.Properties['type']) { [string]$pl.type } else { "" }
      if ($pType -in @('function_call', 'custom_tool_call') -and $pl.PSObject.Properties['name']) {
        $cArgs = $null
        if ($pl.PSObject.Properties['arguments'] -and $null -ne $pl.arguments) {
          if ($pl.arguments -is [string]) {
            try { $cArgs = $pl.arguments | ConvertFrom-Json } catch { $cArgs = [PSCustomObject]@{ patch = $pl.arguments } }
          } else {
            $cArgs = $pl.arguments
          }
        } elseif ($pl.PSObject.Properties['input'] -and $null -ne $pl.input) {
          if ($pl.input -is [string]) {
            try { $cArgs = $pl.input | ConvertFrom-Json } catch { $cArgs = [PSCustomObject]@{ patch = $pl.input } }
          } else {
            $cArgs = $pl.input
          }
        }
        $tcs = @([PSCustomObject]@{ Name = [string]$pl.name; Args = $cArgs })
        $records.Add([PSCustomObject]@{ Role = 'assistant'; Text = ""; ToolCalls = $tcs; IsError = $false; IsHookDenial = $false; ErrorText = ""; McpUnavailable = $false; WorkingDirectory = $codexWorkingDirectory })
      } elseif ($pType -in @('function_call_output', 'custom_tool_call_output')) {
        $outStr = if ($pl.PSObject.Properties['output']) { [string]$pl.output } else { "" }
        $isDenial = $outStr -match $hookDenyPattern
        $isShellFail = $outStr -match $shellFailPattern
        $isMcpUnavail = (-not $isDenial) -and ($outStr -match $mcpUnavailPattern)
        $isErr = (-not $isDenial) -and ($isShellFail -or ($outStr -match ($errPattern + '|failed to load|connection closed|transport closed|server exited|\bEOF\b')))
        $errTxt = if ($isErr -and $outStr) { $outStr } else { "" }
        $records.Add([PSCustomObject]@{ Role = 'tool_result'; Text = ""; ToolCalls = @(); IsError = $isErr; IsHookDenial = $isDenial; ErrorText = $errTxt; McpUnavailable = $isMcpUnavail })
      } elseif ($pType -eq 'message' -and $pl.PSObject.Properties['role']) {
        $mRole = [string]$pl.role
        $mTexts = New-Object 'System.Collections.Generic.List[string]'
        if ($pl.PSObject.Properties['content'] -and $null -ne $pl.content) {
          if ($pl.content -is [string]) {
            $mTexts.Add($pl.content)
          } else {
            foreach ($cb in @($pl.content)) {
              if ($null -ne $cb -and $cb.PSObject.Properties['text']) { $mTexts.Add([string]$cb.text) }
            }
          }
        }
        if ($mRole -in @('user', 'assistant') -and $mTexts.Count -gt 0) {
          $records.Add([PSCustomObject]@{ Role = $mRole; Text = ($mTexts -join "`n"); ToolCalls = @(); IsError = $false; IsHookDenial = $false; ErrorText = ""; McpUnavailable = $false })
        }
      }
      continue
    }
  }

  return ,$records.ToArray()
}

function Get-PrintWorkSwarmParentInfo {
  param(
    [Parameter(Mandatory = $true)]
    [AllowEmptyString()]
    [string]$TranscriptPath
  )

  $empty = [PSCustomObject]@{
    IsSwarmWorker        = $false
    ParentSessionId      = ''
    ParentTranscriptPath = ''
  }
  if (-not (Test-PrintWorkSafeTranscriptPath $TranscriptPath)) {
    return $empty
  }

  $isSwarm = $false
  $parentId = ''
  $workerId = ''
  try {
    $workerDirObj = (Get-Item -LiteralPath $TranscriptPath -Force).Directory.Parent.Parent
    if ($null -ne $workerDirObj) { $workerId = $workerDirObj.Name }
  } catch { $workerId = '' }

  foreach ($line in @(Get-Content -LiteralPath $TranscriptPath -TotalCount 40 -Encoding UTF8)) {
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    $obj = $null
    try { $obj = $line | ConvertFrom-Json } catch { continue }
    if ($null -eq $obj) { continue }
    $src = if ($obj.PSObject.Properties['source']) { [string]$obj.source } else { '' }
    $typ = if ($obj.PSObject.Properties['type']) { [string]$obj.type } else { '' }
    if ($src -cne 'SYSTEM' -or $typ -cne 'SYSTEM_MESSAGE') { continue }
    $cnt = if ($obj.PSObject.Properties['content'] -and $null -ne $obj.content) { [string]$obj.content } else { '' }
    if ($cnt -match '<SYSTEM_MESSAGE>\r?\n\[Message\]\s+(?:timestamp=\S+\s+)?sender=([A-Za-z0-9_-]{8,128})\s+priority=\S+\s+content=You have just started\. Your assignment \(recorded on the board as #') {
      $candParent = $Matches[1]
      if ($candParent -and ($candParent -cne $workerId)) {
        $parentId = $candParent
        $isSwarm = $true
        break
      }
    }
  }

  $parentTx = ''
  if ($isSwarm -and $parentId) {
    try {
      $workerDir = (Get-Item -LiteralPath $TranscriptPath -Force).Directory.Parent.Parent
      $brainDir = if ($null -ne $workerDir) { $workerDir.Parent } else { $null }
      if ($null -ne $brainDir) {
        $cand = Join-Path (Join-Path (Join-Path (Join-Path $brainDir.FullName $parentId) '.system_generated') 'logs') 'transcript.jsonl'
        if (Test-PrintWorkSafeTranscriptPath $cand) {
          $parentTx = $cand
        }
      }
    } catch {
      $parentTx = ''
    }
  }

  return [PSCustomObject]@{
    IsSwarmWorker        = $isSwarm
    ParentSessionId      = $parentId
    ParentTranscriptPath = $parentTx
  }
}

function Get-PrintWorkParentMcpSurvey {
  param(
    [Parameter(Mandatory = $true)]
    [AllowEmptyString()]
    [string]$ParentTranscriptPath
  )

  $res = [PSCustomObject]@{
    UsedGraphify = $false
    UsedSerena   = $false
  }
  if (-not (Test-PrintWorkSafeTranscriptPath $ParentTranscriptPath)) {
    return $res
  }

  $entries = Read-PrintWorkNormalizedTranscript -TranscriptPath $ParentTranscriptPath -TailLines 1200
  $pendingG = $false
  $pendingS = $false
  foreach ($rec in $entries) {
    $isDenial = $rec.PSObject.Properties['IsHookDenial'] -and [bool]$rec.IsHookDenial
    if ($rec.Role -eq 'tool_result') {
      if ($isDenial -or [bool]$rec.IsError) {
        $pendingG = $false
        $pendingS = $false
      } else {
        if ($pendingG) { $res.UsedGraphify = $true; $pendingG = $false }
        if ($pendingS) { $res.UsedSerena = $true; $pendingS = $false }
      }
      continue
    }
    if ($pendingG) { $res.UsedGraphify = $true; $pendingG = $false }
    if ($pendingS) { $res.UsedSerena = $true; $pendingS = $false }
    foreach ($tc in @($rec.ToolCalls)) {
      if ($null -eq $tc -or -not $tc.Name) { continue }
      $n = [string]$tc.Name
      $a = $tc.Args
      if ($n -eq 'call_mcp_tool' -and $null -ne $a -and $a.PSObject.Properties['ServerName']) {
        $srv = ([string]$a.ServerName).Trim('"').ToLowerInvariant()
        if ($srv -match '(?:^|_)graphify$') { $pendingG = $true }
        elseif ($srv -match '(?:^|_)serena$') { $pendingS = $true }
      } elseif ($n -match '^mcp__(.+?)__(.+)$') {
        $srv = ($Matches[1]).ToLowerInvariant()
        if ($srv -match '(?:^|_)graphify$') { $pendingG = $true }
        elseif ($srv -match '(?:^|_)serena$') { $pendingS = $true }
      } elseif ($n -in @('run_command', 'Bash', 'shell', 'exec_command') -and $null -ne $a) {
        foreach ($cp in @('CommandLine', 'command', 'cmd')) {
          if ($a.PSObject.Properties[$cp] -and $null -ne $a.$cp) {
            if (Test-PrintWorkGraphifyCliCommand ([string]$a.$cp)) { $pendingG = $true }
            break
          }
        }
      }
    }
  }
  if ($pendingG) { $res.UsedGraphify = $true }
  if ($pendingS) { $res.UsedSerena = $true }
  return $res
}
