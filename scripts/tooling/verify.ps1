[CmdletBinding()]
param(
  [string[]]$Scope = @('All')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$allowedScopes = @('All', 'Repo', 'Server', 'Client')
$normalizedScopes = @(
  $Scope |
    ForEach-Object { $_ -split ',' } |
    ForEach-Object { $_.Trim() } |
    Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
)
if ($normalizedScopes.Count -eq 0) {
  $normalizedScopes = @('All')
}
foreach ($s in $normalizedScopes) {
  if ($s -notin $allowedScopes) {
    throw "Invalid -Scope value '$s'. Allowed values: $($allowedScopes -join ', ')"
  }
}

$runRepo = ($normalizedScopes -contains 'All') -or ($normalizedScopes -contains 'Repo')
$runServer = ($normalizedScopes -contains 'All') -or ($normalizedScopes -contains 'Server')
$runClient = ($normalizedScopes -contains 'All') -or ($normalizedScopes -contains 'Client')

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..\..")).Path

if ($runRepo) {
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
}

Push-Location -LiteralPath $root
try {
  $repoFiles = @(git ls-files --cached --others --exclude-standard)

  if ($runRepo) {
    # 2. Enforce GitHub SSoT boundary: no internal backlog/notes/secrets in repo (.env.example exempt).
    $forbiddenPatterns = @(
      '^docs/STATE\.md$',
      '^docs/decisions/',
      '^docs/reports/',
      '^docs/operations/',
      '(^|/)\.env($|\.(?!example$))',
      '\.keytab$',
      '\.pem$',
      '\.key$'
    )
    foreach ($file in $repoFiles) {
      foreach ($pat in $forbiddenPatterns) {
        if ($file -match $pat) {
          throw "Forbidden non-SSoT or secret file is present in repo: $file"
        }
      }
    }

    # 3. Block emoji characters in repo text files (deterministic enforcement).
    $textExtensions = @(
      '.md', '.ps1', '.json', '.toml', '.yml', '.yaml', '.rs', '.c', '.h', '.cpp', '.hpp',
      '.txt', '.sh', '.sql', '.js', '.ts', '.tsx', '.py', '.go', '.cs', '.xaml',
      '.iss', '.csproj', '.sln', '.props', '.config', '.manifest'
    )
    $emojiRegex = [regex]'[\uD83C-\uDBFF][\uDC00-\uDFFF]|[\u2600-\u26FF\u2700-\u27BF]'
    foreach ($file in $repoFiles) {
      $ext = [System.IO.Path]::GetExtension($file).ToLowerInvariant()
      $fileName = [System.IO.Path]::GetFileName($file)
      if (($ext -notin $textExtensions) -and ($fileName -ine 'Dockerfile')) { continue }
      $full = Join-Path $root $file
      if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
      $lines = [System.IO.File]::ReadAllLines($full)
      for ($ln = 0; $ln -lt $lines.Length; $ln++) {
        if ($emojiRegex.IsMatch($lines[$ln])) {
          throw "Emoji or forbidden symbol found at ${file}:$($ln + 1)"
        }
      }
    }

    # 4. Block Vietnamese diacritics in source and config files; keep Vietnamese UI strings in .resx files.
    # shortcut: checks Vietnamese diacritics only (not unaccented Vietnamese), add spellcheck if unaccented Vietnamese ever slips in
    $codeExtensions = @(
      '.rs', '.cs', '.xaml', '.ps1', '.sql', '.sh', '.py', '.js', '.ts', '.tsx', '.go',
      '.c', '.h', '.cpp', '.hpp', '.toml', '.yml', '.yaml', '.iss', '.csproj', '.sln',
      '.props', '.config', '.manifest'
    )
    $vietnameseRegex = [regex]'[\u00C0-\u00C3\u00C8-\u00CA\u00CC-\u00CD\u00D2-\u00D5\u00D9-\u00DA\u00DD\u00E0-\u00E3\u00E8-\u00EA\u00EC-\u00ED\u00F2-\u00F5\u00F9-\u00FA\u00FD\u0102-\u0103\u0110-\u0111\u0128-\u0129\u0168-\u0169\u01A0-\u01A1\u01AF-\u01B0\u1EA0-\u1EF9\u0300-\u0303\u0306\u0309\u031B\u0323]'
    foreach ($file in $repoFiles) {
      if ($file -match '\.Designer\.cs$') { continue }
      $ext = [System.IO.Path]::GetExtension($file).ToLowerInvariant()
      $fileName = [System.IO.Path]::GetFileName($file)
      if (($ext -notin $codeExtensions) -and ($fileName -ine 'Dockerfile')) { continue }
      $full = Join-Path $root $file
      if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
      $lines = [System.IO.File]::ReadAllLines($full)
      for ($ln = 0; $ln -lt $lines.Length; $ln++) {
        if ($vietnameseRegex.IsMatch($lines[$ln])) {
          throw "Vietnamese diacritics found in code at ${file}:$($ln + 1) (move UI strings to .resx and write code/comments/logs in English)"
        }
      }
    }

    # 5. Validate root VERSION file follows SemVer when present.
    $versionFile = Join-Path $root "VERSION"
    if (Test-Path -LiteralPath $versionFile) {
      $ver = ([System.IO.File]::ReadAllText($versionFile)).Trim()
      if ($ver -notmatch '^\d+\.\d+\.\d+(-rc\.\d+)?$') {
        throw "Invalid SemVer in VERSION file: '$ver'"
      }
    }

    # 6. Verify .agents/hooks.json -File targets resolve relative to the .agents directory.
    $hooksJsonPath = Join-Path $root ".agents\hooks.json"
    if (Test-Path -LiteralPath $hooksJsonPath -PathType Leaf) {
      $hooksDir = Split-Path -Parent $hooksJsonPath
      $hooksCfg = Get-Content -LiteralPath $hooksJsonPath -Raw | ConvertFrom-Json
      foreach ($hookProp in $hooksCfg.PSObject.Properties) {
        $hookObj = $hookProp.Value
        foreach ($evName in @('SessionStart', 'PreToolUse', 'PostToolUse', 'PreInvocation', 'PostInvocation', 'Stop')) {
          if (-not $hookObj.PSObject.Properties[$evName]) { continue }
          foreach ($entry in @($hookObj.$evName)) {
            $handlers = if ($entry.PSObject.Properties['hooks']) { @($entry.hooks) } else { @($entry) }
            foreach ($h in $handlers) {
              if (-not $h.PSObject.Properties['command']) { continue }
              if ([string]$h.command -match '(?:^|\s)-File\s+("([^"]+)"|(\S+))') {
                $targetPath = if ($Matches[2]) { $Matches[2] } else { $Matches[3] }
                $resolvedHook = Join-Path $hooksDir $targetPath
                if (-not (Test-Path -LiteralPath $resolvedHook -PathType Leaf)) {
                  throw "Hook command script path does not exist relative to .agents/: '$targetPath' in .agents/hooks.json"
                }
              }
            }
          }
        }
      }
    }

    # 7. Verify versioned .githooks/pre-push (LF) and self-test .agents/hooks/pre-tool-guard.ps1.
    $prePushHook = Join-Path $root ".githooks\pre-push"
    if (-not (Test-Path -LiteralPath $prePushHook -PathType Leaf)) {
      throw "Missing versioned git hook: .githooks/pre-push"
    }
    $prePushBytes = [System.IO.File]::ReadAllBytes($prePushHook)
    for ($i = 0; $i -lt ($prePushBytes.Length - 1); $i++) {
      if ($prePushBytes[$i] -eq 13 -and $prePushBytes[$i + 1] -eq 10) {
        throw "Git hook contains CRLF line endings: .githooks/pre-push"
      }
    }

    $guardPath = Join-Path $root ".agents\hooks\pre-tool-guard.ps1"
    if (-not (Test-Path -LiteralPath $guardPath -PathType Leaf)) {
      throw "Missing agent safety guard script: .agents/hooks/pre-tool-guard.ps1"
    }
    $pwshExe = (Get-Process -Id $PID).Path
    $guardArgs = @('-NoProfile')
    if ($env:OS -eq 'Windows_NT') {
      $guardArgs += @('-ExecutionPolicy', 'Bypass')
    }
    $guardArgs += @('-File', $guardPath)
    $guardCases = @(
      @{ Cmd = 'git push origin main'; Expected = 'allow' },
      @{ Cmd = 'git push --force origin main'; Expected = 'deny' },
      @{ Cmd = 'git push --force-with-lease origin feature/x'; Expected = 'deny' },
      @{ Cmd = 'git push --no-verify origin main'; Expected = 'deny' },
      @{ Cmd = 'git config core.hooksPath x'; Expected = 'deny' },
      @{ Cmd = 'git push -u origin feature/x'; Expected = 'allow' }
    )
    foreach ($case in $guardCases) {
      $payload = (@{ toolCall = @{ args = @{ CommandLine = $case.Cmd } } } | ConvertTo-Json -Compress)
      $out = ($payload | & $pwshExe @guardArgs) | Out-String
      if ($LASTEXITCODE -ne 0) {
        throw "pre-tool-guard exited with $LASTEXITCODE for: $($case.Cmd)"
      }
      $actual = [string](($out | ConvertFrom-Json).decision)
      if ($actual -ne $case.Expected) {
        throw "pre-tool-guard self-test failed for: $($case.Cmd) (expected $($case.Expected), got $actual)"
      }
    }

    # 7b. Verify installer/*.ps1 preserves Windows PowerShell 2.0 compatibility.
    $installerPsScripts = @($repoFiles | Where-Object { $_ -like 'installer/*.ps1' })
    foreach ($relScript in $installerPsScripts) {
      $scriptPath = Join-Path $root $relScript
      $scriptText = [System.IO.File]::ReadAllText($scriptPath)
      $parseErrors = $null
      [void][System.Management.Automation.PSParser]::Tokenize($scriptText, [ref]$parseErrors)
      if ($parseErrors -and $parseErrors.Count -gt 0) {
        $errMsgs = @($parseErrors | ForEach-Object { "$($_.Token.StartLine): $($_.Message)" }) -join '; '
        throw "PowerShell syntax error in ${relScript}: $errMsgs"
      }
      if ($scriptText -match '\$PSScriptRoot\b') {
        throw "PowerShell 2.0 incompatibility in ${relScript}: `$PSScriptRoot is unavailable in Win7 PS 2.0."
      }
      if ($scriptText -match 'IsNullOrWhiteSpace') {
        throw "PowerShell 2.0 incompatibility in ${relScript}: string::IsNullOrWhiteSpace requires .NET 4+."
      }
      if ($scriptText -match 'Get-ChildItem\s+[^\r\n]*-File\b') {
        throw "PowerShell 2.0 incompatibility in ${relScript}: Get-ChildItem -File requires PS 3.0+."
      }
      if ($scriptText -match 'Set-ItemProperty\s+[^\r\n]*-Type\s+DWord\b') {
        throw "PowerShell 2.0 incompatibility in ${relScript}: Set-ItemProperty -Type fails in PS 2.0; use Registry::SetValue."
      }
    }
  }

  # 8. Run Rust fmt, clippy (including production unwrap/expect ban), and tests when Cargo.toml exists.
  if ($runServer -and (Test-Path -LiteralPath (Join-Path $root "Cargo.toml"))) {
    & cargo fmt --all -- --check
    if ($LASTEXITCODE -ne 0) {
      throw "cargo fmt --all -- --check failed with exit code $LASTEXITCODE."
    }

    & cargo clippy --workspace --all-targets -- -D warnings
    if ($LASTEXITCODE -ne 0) {
      throw "cargo clippy --all-targets failed with exit code $LASTEXITCODE."
    }

    & cargo clippy --workspace --lib --bins -- -D warnings -D clippy::unwrap_used -D clippy::expect_used
    if ($LASTEXITCODE -ne 0) {
      throw "cargo clippy production unwrap/expect check failed with exit code $LASTEXITCODE."
    }

    & cargo test --workspace
    if ($LASTEXITCODE -ne 0) {
      throw "cargo test --workspace failed with exit code $LASTEXITCODE."
    }
  }

  # 9. Run C# Release build (warnings as errors) and tests when .sln or .csproj exists.
  if ($runClient) {
    $slnFiles = @($repoFiles | Where-Object { $_ -match '\.sln$' })
    $csprojFiles = @($repoFiles | Where-Object { $_ -match '\.csproj$' })
    if ($slnFiles.Count -gt 0) {
      foreach ($sln in $slnFiles) {
        $slnPath = Join-Path $root $sln
        & dotnet build $slnPath --configuration Release -p:TreatWarningsAsErrors=true -p:EnforceCodeStyleInBuild=true
        if ($LASTEXITCODE -ne 0) {
          throw "dotnet build failed for $sln with exit code $LASTEXITCODE."
        }

        & dotnet test $slnPath --configuration Release --no-build
        if ($LASTEXITCODE -ne 0) {
          throw "dotnet test failed for $sln with exit code $LASTEXITCODE."
        }
      }
    } elseif ($csprojFiles.Count -gt 0) {
      foreach ($proj in $csprojFiles) {
        $projPath = Join-Path $root $proj
        & dotnet build $projPath --configuration Release -p:TreatWarningsAsErrors=true -p:EnforceCodeStyleInBuild=true
        if ($LASTEXITCODE -ne 0) {
          throw "dotnet build failed for $proj with exit code $LASTEXITCODE."
        }

        if ([System.IO.File]::ReadAllText($projPath) -match 'Microsoft\.NET\.Test\.Sdk|xunit') {
          & dotnet test $projPath --configuration Release --no-build
          if ($LASTEXITCODE -ne 0) {
            throw "dotnet test failed for $proj with exit code $LASTEXITCODE."
          }
        }
      }
    }
  }
} finally {
  Pop-Location
}

Write-Output "PASS verify"
exit 0
