[CmdletBinding()]
param(
  [string[]]$Scope = @('All'),
  [switch]$SkipUiSmoke,
  [switch]$ReuseFreshStamp
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$OutputEncoding = [System.Text.Encoding]::UTF8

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
$pwshExe = (Get-Process -Id $PID).Path
. (Join-Path $PSScriptRoot "compute-fingerprints.ps1")
$initialVerifyFp = Get-PrintWorkVerifyFingerprint $root
$verifyStampPath = Join-Path $root ".dev\runs\latest\verify-stamp.json"
$verifyStampDir = Split-Path -Parent $verifyStampPath
if ($ReuseFreshStamp -and (Test-Path -LiteralPath $verifyStampPath -PathType Leaf)) {
  try {
    $prevStamp = Get-Content -LiteralPath $verifyStampPath -Raw | ConvertFrom-Json
    $prevScopes = if ($prevStamp.PSObject.Properties['scopes']) { @($prevStamp.scopes | ForEach-Object { [string]$_ }) } else { @() }
    $prevSkipUi = if ($prevStamp.PSObject.Properties['skipUiSmoke']) { [bool]$prevStamp.skipUiSmoke } else { $true }
    $prevScopeOk = ($prevScopes -contains 'All') -or (
      ((-not $runRepo) -or ($prevScopes -contains 'Repo')) -and
      ((-not $runServer) -or ($prevScopes -contains 'Server')) -and
      ((-not $runClient) -or ($prevScopes -contains 'Client'))
    )
    $prevUiOk = (-not $runClient) -or $SkipUiSmoke -or (-not $prevSkipUi)
    if (([string]$prevStamp.status -eq 'PASS') -and
        ([string]$prevStamp.verifyFingerprint -eq $initialVerifyFp) -and
        $prevScopeOk -and $prevUiOk) {
      Write-Output "PASS verify (reused fresh stamp)"
      exit 0
    }
  } catch {
    # Ignore unreadable prior stamp and run verification normally.
  }
}
$uiSmokePassed = $false

if ($runRepo) {
  # 1. Verify SQL migrations stay LF so schema checksums match Linux container builds.
  $migrationsDir = Join-Path $root "server\migrations"
  if (Test-Path -LiteralPath $migrationsDir) {
    $sqlFiles = Get-ChildItem -LiteralPath $migrationsDir -Filter "*.sql" -File
    foreach ($sql in $sqlFiles) {
      $bytes = [System.IO.File]::ReadAllBytes($sql.FullName)
      for ($i = 0; $i -lt ($bytes.Length - 1); $i++) {
        if ($bytes[$i] -eq 13 -and $bytes[$i + 1] -eq 10) {
          $rel = Get-PrintWorkRelativePath -BaseDir $root -FullPath $sql.FullName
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
      if ($file -match '\.Designer\.cs$' -or $file -match '^\.github/ISSUE_TEMPLATE/.*\.ya?ml$') { continue }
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

    # 5. Validate root VERSION file follows SemVer and matches Cargo.toml and deploy/.env.example.
    $versionFile = Join-Path $root "VERSION"
    if (Test-Path -LiteralPath $versionFile) {
      $ver = ([System.IO.File]::ReadAllText($versionFile)).Trim()
      if ($ver -notmatch '^\d+\.\d+\.\d+(-rc\.\d+)?$') {
        throw "Invalid SemVer in VERSION file: '$ver'"
      }
      $baseVer = $ver -replace '-rc\.\d+$', ''
      $cargoToml = Join-Path $root "Cargo.toml"
      if (Test-Path -LiteralPath $cargoToml -PathType Leaf) {
        $cargoRaw = [System.IO.File]::ReadAllText($cargoToml)
        if ($cargoRaw -notmatch '(?ms)^\[workspace\.package\][^\r\n]*\r?\n(?:(?!\[)[^\r\n]*\r?\n)*?^version\s*=\s*"([^"]+)"') {
          throw "Cargo.toml is missing [workspace.package] version"
        } elseif ($Matches[1] -notin @($ver, $baseVer)) {
          throw "Cargo.toml workspace.package version '$($Matches[1])' must match VERSION '$ver' (or base '$baseVer')"
        }
      }
      $envExample = Join-Path $root "deploy\.env.example"
      if (Test-Path -LiteralPath $envExample -PathType Leaf) {
        $envRaw = [System.IO.File]::ReadAllText($envExample)
        if ($envRaw -notmatch '(?m)^APP_VERSION=([^\r\n#]+)') {
          throw "deploy/.env.example is missing non-empty APP_VERSION"
        } elseif ($Matches[1].Trim() -notin @($ver, $baseVer)) {
          throw "deploy/.env.example APP_VERSION '$($Matches[1].Trim())' must match VERSION '$ver' (or base '$baseVer')"
        }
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
      $agentsRaw = [System.IO.File]::ReadAllText($hooksJsonPath)
      foreach ($reqTool in @('run_command', 'edit_file', 'write_file', 'call_mcp_tool')) {
        if ($agentsRaw -notmatch "\b$reqTool\b") {
          throw ".agents/hooks.json PreToolUse matcher must cover '$reqTool'"
        }
      }
    }

    # 6b. Verify Codex and Claude hook configs stay synchronized with pre-tool-guard and stop-quality-gate.
    foreach ($provHookRel in @('.codex/hooks.json', '.claude/settings.json')) {
      $provHookPath = Join-Path $root ($provHookRel.Replace('/', '\'))
      if (-not (Test-Path -LiteralPath $provHookPath -PathType Leaf)) {
        throw "Missing provider hook configuration: $provHookRel"
      }
      $provRaw = [System.IO.File]::ReadAllText($provHookPath)
      $null = $provRaw | ConvertFrom-Json
      if ($provRaw -notmatch 'pre-tool-guard\.ps1') {
        throw "$provHookRel must wire .agents/hooks/pre-tool-guard.ps1 in PreToolUse"
      }
      if ($provRaw -notmatch 'stop-quality-gate\.ps1') {
        throw "$provHookRel must wire .agents/hooks/stop-quality-gate.ps1 in Stop"
      }
      if ($provRaw -notmatch 'handoff-hook\.ps1') {
        throw "$provHookRel must wire scripts/tooling/handoff-hook.ps1"
      }
    }

    # 6c. Owner-only skills stay hidden from the model in the tracked Claude settings (ADR #156).
    & (Join-Path $PSScriptRoot 'sync-agent-skills.ps1') -Check -Root $root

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
    $guardArgs = @('-NoProfile')
    if ($env:OS -eq 'Windows_NT') {
      $guardArgs += @('-ExecutionPolicy', 'Bypass')
    }
    $guardArgs += @('-File', $guardPath)
    $guardCases = @(
      @{ Cmd = 'git push origin main'; Expected = 'allow'; SkipStamp = $true; VerifyFresh = $null; Scopes = $null; SkipUi = $null },
      @{ Cmd = 'git push --force origin main'; Expected = 'deny'; SkipStamp = $true; VerifyFresh = $null; Scopes = $null; SkipUi = $null },
      @{ Cmd = 'git -C . push --force origin main'; Expected = 'deny'; SkipStamp = $true; VerifyFresh = $null; Scopes = $null; SkipUi = $null },
      @{ Cmd = 'git push --force-with-lease origin feature/x'; Expected = 'deny'; SkipStamp = $true; VerifyFresh = $null; Scopes = $null; SkipUi = $null },
      @{ Cmd = 'git push --no-verify origin main'; Expected = 'deny'; SkipStamp = $true; VerifyFresh = $null; Scopes = $null; SkipUi = $null },
      @{ Cmd = 'git config core.hooksPath x'; Expected = 'deny'; SkipStamp = $true; VerifyFresh = $null; Scopes = $null; SkipUi = $null },
      @{ Cmd = 'git config --get core.hooksPath'; Expected = 'allow'; SkipStamp = $true; VerifyFresh = $null; Scopes = $null; SkipUi = $null },
      @{ Cmd = 'git config --get core.hooksPath; git config --unset core.hooksPath'; Expected = 'deny'; SkipStamp = $true; VerifyFresh = $null; Scopes = $null; SkipUi = $null },
      @{ Cmd = 'Get-Content .env'; Expected = 'deny'; SkipStamp = $true; VerifyFresh = $null; Scopes = $null; SkipUi = $null },
      @{ Cmd = 'Get-Content .env.example'; Expected = 'allow'; SkipStamp = $true; VerifyFresh = $null; Scopes = $null; SkipUi = $null },
      @{ Cmd = 'git push -u origin feature/x'; Expected = 'allow'; SkipStamp = $true; VerifyFresh = $null; Scopes = $null; SkipUi = $null },
      @{ Cmd = 'git -C . commit -m "chore: test"'; Expected = 'deny'; SkipStamp = $false; VerifyFresh = $false; Scopes = @('All'); SkipUi = $false },
      @{ Cmd = 'git -C . commit -m "chore: test"'; Expected = 'deny'; SkipStamp = $false; VerifyFresh = $true; Scopes = @('Repo'); SkipUi = $false },
      @{ Cmd = 'git -C . commit -m "chore: test"'; Expected = 'allow'; SkipStamp = $false; VerifyFresh = $true; Scopes = @('All'); SkipUi = $false; StagedFiles = @() }
    )
    foreach ($case in $guardCases) {
      $obj = @{
        toolCall             = @{ args = @{ CommandLine = $case.Cmd } }
        skipVerifyStampCheck = [bool]$case.SkipStamp
      }
      if ($null -ne $case.VerifyFresh) {
        $obj['testVerifyFresh'] = [bool]$case.VerifyFresh
      }
      if ($null -ne $case.Scopes) {
        $obj['testScopes'] = @($case.Scopes)
      }
      if ($null -ne $case.SkipUi) {
        $obj['testSkipUiSmoke'] = [bool]$case.SkipUi
      }
      if ($case.ContainsKey('StagedFiles')) {
        $obj['testStagedFiles'] = @($case.StagedFiles)
      }
      $payload = ($obj | ConvertTo-Json -Compress)
      $out = ($payload | & $pwshExe @guardArgs) | Out-String
      if ($LASTEXITCODE -ne 0) {
        throw "pre-tool-guard exited with $LASTEXITCODE for: $($case.Cmd)"
      }
      $actual = [string](($out | ConvertFrom-Json).decision)
      if ($actual -ne $case.Expected) {
        throw "pre-tool-guard self-test failed for: $($case.Cmd) (expected $($case.Expected), got $actual)"
      }
    }

    # Exercise local hook policies even when verify itself runs on a GitHub runner.
    function Invoke-LocalHookFixture([string]$Payload, [string[]]$HookArgs) {
      $githubActions = $env:GITHUB_ACTIONS
      try {
        $env:GITHUB_ACTIONS = $null
        $Payload | & $pwshExe @HookArgs
      } finally {
        $env:GITHUB_ACTIONS = $githubActions
      }
    }

    # Extended pre-tool-guard self-tests: Graphify 0-token auto-rebuild, Graphify+Serena survey, Codex/Claude payloads, and Level 1 sensitive-zone gate.
    $l1Fixture = Join-Path ([System.IO.Path]::GetTempPath()) ("pw-l1-guard-" + [Guid]::NewGuid().ToString("N"))
    try {
      New-Item -ItemType Directory -Force -Path (Join-Path $l1Fixture "docs\designs") | Out-Null
      New-Item -ItemType Directory -Force -Path (Join-Path $l1Fixture ".dev\handoff\auth-task") | Out-Null
      [System.IO.File]::WriteAllText((Join-Path $l1Fixture "docs\designs\SITEMAP.md"), "| Design | Status | Date | Note |`n| --- | --- | --- | --- |`n| [printwork-v1-rebuild.md](printwork-v1-rebuild.md) | approved | 2026-11-22 | Spec |`n")

      $extGuardCases = @(
        @{
          Name     = 'Graphify stale query blocks when 0-token rebuild fails'
          Payload  = @{
            toolCall          = @{ name = 'call_mcp_tool'; args = @{ ServerName = 'graphify'; ToolName = 'query_graph'; Arguments = '{}' } }
            testGraphifyCheck = @{ stale = $true; rebuildOk = $false }
          }
          Expected = 'deny'
        },
        @{
          Name     = 'Graphify stale query allows when 0-token rebuild succeeds'
          Payload  = @{
            toolCall          = @{ name = 'call_mcp_tool'; args = @{ ServerName = 'graphify'; ToolName = 'query_graph'; Arguments = '{}' } }
            testGraphifyCheck = @{ stale = $true; rebuildOk = $true }
          }
          Expected = 'allow'
        },
        @{
          Name     = 'Direct C# Level-0 edit without Graphify survey is allowed (ADR #106)'
          Payload  = @{
            toolCall      = @{ name = 'edit_file'; args = @{ Path = 'client/src/PrintWork.Core/Services/CatalogStore.cs' } }
            testMcpSurvey = @{ localGraphify = $true; localSerena = $true; usedGraphify = $false; usedSerena = $true }
          }
          Expected = 'allow'
        },
        @{
          Name     = 'Direct C# Level-0 edit without Serena survey is allowed (ADR #106)'
          Payload  = @{
            toolCall      = @{ name = 'edit_file'; args = @{ Path = 'client/src/PrintWork.Core/Services/CatalogStore.cs' } }
            testMcpSurvey = @{ localGraphify = $true; localSerena = $true; usedGraphify = $true; usedSerena = $false }
          }
          Expected = 'allow'
        },
        @{
          Name     = 'Direct C# Level-0 edit with Graphify + Serena surveys is allowed'
          Payload  = @{
            toolCall      = @{ name = 'edit_file'; args = @{ Path = 'client/src/PrintWork.Core/Services/CatalogStore.cs' } }
            testMcpSurvey = @{ localGraphify = $true; localSerena = $true; usedGraphify = $true; usedSerena = $true }
          }
          Expected = 'allow'
        },
        @{
          Name     = 'Direct Rust Level-0 edit falls back cleanly when Serena LSP errored'
          Payload  = @{
            toolCall      = @{ name = 'edit_file'; args = @{ Path = 'crates/printwork-thumbs/src/tiff_strip.rs' } }
            testMcpSurvey = @{ localGraphify = $true; localSerena = $true; usedGraphify = $true; usedSerena = $false; serenaErrored = $true }
          }
          Expected = 'allow'
        },
        @{
          Name               = 'Codex/Claude Bash force-push payload returns block and permissionDecision deny'
          Payload            = @{
            session_id           = 'codex-test'
            tool_name            = 'Bash'
            tool_input           = @{ command = 'git push --force origin main' }
            skipVerifyStampCheck = $true
          }
          Expected           = 'block'
          ExpectedPermission = 'deny'
        },
        @{
          Name               = 'Codex apply_patch on non-sensitive C# file is allowed without Graphify survey (ADR #106)'
          Payload            = @{
            session_id    = 'codex-patch-fixture'
            tool_name     = 'apply_patch'
            tool_input    = @{ command = "*** Begin Patch`n*** Update File: client/src/PrintWork.Core/Services/CatalogStore.cs`n@@`n-previous`n+changed`n*** End Patch" }
            testMcpSurvey = @{ localGraphify = $true; localSerena = $true; usedGraphify = $false; usedSerena = $true }
          }
          Expected           = 'allow-empty'
        },
        @{
          Name               = 'Codex apply_patch checks a move destination relative to the session directory'
          Payload            = @{
            session_id     = 'codex-patch-fixture'
            tool_name      = 'apply_patch'
            cwd            = Join-Path $root 'docs'
            tool_input     = @{ command = "*** Begin Patch`n*** Update File: fixture.md`n*** Move to: ../server/src/auth.rs`n@@`n-previous`n+changed`n*** End Patch" }
            testMcpSurvey  = @{ localGraphify = $true; localSerena = $true; usedGraphify = $true; usedSerena = $true }
            testLevel1Gate = @{ root = $l1Fixture; agent = 'codex:codex-patch-fixture' }
          }
          Expected           = 'block'
          ExpectedPermission = 'deny'
          ExpectedReason     = 'sensitive zone\(s\) \[auth\]'
        },
        @{
          Name     = 'Unscoped Serena replace_in_files without relative_path is denied'
          Payload  = @{
            toolCall = @{ name = 'call_mcp_tool'; args = @{ ServerName = 'serena'; ToolName = 'replace_in_files'; Arguments = '{"pattern":"foo","replacement":"bar"}' } }
          }
          Expected = 'deny'
        },
        @{
          Name     = 'Path traversal segment docs/../server/src/auth.rs still triggers Level 1 sensitive-zone gate'
          Payload  = @{
            toolCall       = @{ name = 'edit_file'; args = @{ Path = 'docs/../server/src/auth.rs' } }
            testMcpSurvey  = @{ localGraphify = $true; localSerena = $true; usedGraphify = $true; usedSerena = $true }
            testLevel1Gate = @{ root = $l1Fixture; agent = 'gemini:l1-session' }
          }
          Expected = 'deny'
        },
        @{
          Name     = 'Sensitive zone edit without Level 1 working checkpoint is denied'
          Payload  = @{
            toolCall       = @{ name = 'edit_file'; args = @{ Path = 'server/src/auth.rs' } }
            testMcpSurvey  = @{ localGraphify = $true; localSerena = $true; usedGraphify = $true; usedSerena = $true }
            testLevel1Gate = @{ root = $l1Fixture; agent = 'gemini:l1-session' }
          }
          Expected = 'deny'
        }
      )

      foreach ($ec in $extGuardCases) {
        $pJson = ($ec.Payload | ConvertTo-Json -Depth 6 -Compress)
        $eOut = (Invoke-LocalHookFixture -Payload $pJson -HookArgs $guardArgs) | Out-String
        if ($LASTEXITCODE -ne 0) {
          throw "pre-tool-guard exited with $LASTEXITCODE for: $($ec.Name)"
        }
        $eObj = $eOut | ConvertFrom-Json
        $eActual = if ($eObj.PSObject.Properties['decision']) { [string]$eObj.decision } else { 'allow-empty' }
        if ($eActual -ne $ec.Expected) {
          throw "pre-tool-guard self-test failed for: $($ec.Name) (expected $($ec.Expected), got $eActual)"
        }
        if ($ec.ContainsKey('ExpectedPermission') -and $ec.ExpectedPermission) {
          $permActual = if ($eObj.PSObject.Properties['hookSpecificOutput'] -and $null -ne $eObj.hookSpecificOutput) {
            [string]$eObj.hookSpecificOutput.permissionDecision
          } else { '' }
          if ($permActual -ne $ec.ExpectedPermission) {
            throw "pre-tool-guard permissionDecision self-test failed for: $($ec.Name) (expected $($ec.ExpectedPermission), got $permActual)"
          }
        }
        if ($ec.ContainsKey('ExpectedReason') -and ([string]$eObj.reason -notmatch $ec.ExpectedReason)) {
          throw "pre-tool-guard reason self-test failed for: $($ec.Name)"
        }
      }

      # Ponytail gate (ADR #156): a code edit is denied until the agent's own transcript shows ponytail/SKILL.md was read.
      $ponyDir = Join-Path $l1Fixture 'pony'
      New-Item -ItemType Directory -Force -Path $ponyDir | Out-Null
      $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
      $ponyRead = { param([string]$tool, [string]$prop) (@{ type = 'assistant'; message = @{ content = @(@{ type = 'tool_use'; name = $tool; input = @{ $prop = 'E:/x/.agents/skills/ponytail/SKILL.md' } }) } } | ConvertTo-Json -Compress -Depth 8) }
      $ponyUser = { param([string]$text) (@{ type = 'user'; message = @{ content = $text } } | ConvertTo-Json -Compress -Depth 8) }
      $ponyTx = @{
        empty     = @((& $ponyUser 'please fix the bug'))
        loaded    = @((& $ponyUser 'please fix the bug'), (& $ponyRead 'Read' 'file_path'))
        compacted = @((& $ponyRead 'Read' 'file_path'), (@{ type = 'system'; subtype = 'compact_boundary'; content = 'Conversation compacted' } | ConvertTo-Json -Compress))
        codexRead = @((@{ type = 'response_item'; payload = @{ type = 'function_call'; name = 'exec_command'; arguments = (@{ cmd = 'Get-Content E:/x/.agents/skills/ponytail/SKILL.md' } | ConvertTo-Json -Compress) } } | ConvertTo-Json -Compress -Depth 8))
        codexMode = @((@{ type = 'response_item'; payload = @{ type = 'custom_tool_call'; name = 'exec'; input = 'text(await tools.exec_command({cmd:"Get-Content -Raw .agents/skills/ponytail/SKILL.md"}))' } } | ConvertTo-Json -Compress -Depth 8))
        codexOff  = @((@{ type = 'event_msg'; payload = @{ type = 'user_message'; message = "t$([char]0x1EAF)t ponytail" } } | ConvertTo-Json -Compress -Depth 8))
        gemRead   = @((@{ source = 'MODEL'; type = 'PLANNER_RESPONSE'; content = ''; tool_calls = @(@{ name = 'view_file'; args = @{ AbsolutePath = 'E:\x\.agents\skills\ponytail\SKILL.md' } }) } | ConvertTo-Json -Compress -Depth 8))
        gemEmpty  = @((@{ source = 'USER_EXPLICIT'; content = 'please fix the bug' } | ConvertTo-Json -Compress -Depth 8))
      }
      foreach ($k in @($ponyTx.Keys)) {
        $f = Join-Path $ponyDir "$k.jsonl"
        [System.IO.File]::WriteAllLines($f, [string[]]$ponyTx[$k], $utf8NoBom)
        $ponyTx[$k] = $f
      }
      $codexPatch = "*** Begin Patch`n*** Update File: server/src/jobs.rs`n@@`n-previous`n+changed`n*** End Patch"
      $ponyCases = @(
        @{ Name = 'claude Edit on Rust without ponytail'; Provider = 'claude'; Expected = 'deny'; Payload = @{ session_id = 'p1'; transcript_path = $ponyTx.empty; tool_name = 'Edit'; tool_input = @{ file_path = 'server/src/jobs.rs' } } },
        @{ Name = 'claude Edit on Rust after reading ponytail'; Provider = 'claude'; Expected = 'allow'; Payload = @{ session_id = 'p1'; transcript_path = $ponyTx.loaded; tool_name = 'Edit'; tool_input = @{ file_path = 'server/src/jobs.rs' } } },
        @{ Name = 'claude Edit on Rust when the read predates compaction'; Provider = 'claude'; Expected = 'deny'; Payload = @{ session_id = 'p1'; transcript_path = $ponyTx.compacted; tool_name = 'Edit'; tool_input = @{ file_path = 'server/src/jobs.rs' } } },
        @{ Name = 'claude Edit on Markdown without ponytail'; Provider = 'claude'; Expected = 'allow'; Payload = @{ session_id = 'p1'; transcript_path = $ponyTx.empty; tool_name = 'Edit'; tool_input = @{ file_path = 'README.md' } } },
        @{ Name = 'claude Serena replace_symbol_body without ponytail'; Provider = 'claude'; Expected = 'deny'; Payload = @{ session_id = 'p1'; transcript_path = $ponyTx.empty; tool_name = 'mcp__serena__replace_symbol_body'; tool_input = @{ relative_path = 'server/src/jobs.rs'; name_path = 'run'; body = 'fn run() {}' } } },
        @{ Name = 'codex apply_patch on Rust without ponytail'; Provider = 'codex'; Expected = 'deny'; Payload = @{ session_id = 'p2'; transcript_path = $ponyTx.gemEmpty; tool_name = 'apply_patch'; tool_input = @{ command = $codexPatch } } },
        @{ Name = 'codex apply_patch on Rust after reading ponytail'; Provider = 'codex'; Expected = 'allow'; Payload = @{ session_id = 'p2'; transcript_path = $ponyTx.codexRead; tool_name = 'apply_patch'; tool_input = @{ command = $codexPatch } } },
        @{ Name = 'codex apply_patch on Rust after reading ponytail in code mode'; Provider = 'codex'; Expected = 'allow'; Payload = @{ session_id = 'p2'; transcript_path = $ponyTx.codexMode; tool_name = 'apply_patch'; tool_input = @{ command = $codexPatch } } },
        @{ Name = 'codex apply_patch on Rust after the owner switched ponytail off'; Provider = 'codex'; Expected = 'allow'; Payload = @{ session_id = 'p2'; transcript_path = $ponyTx.codexOff; tool_name = 'apply_patch'; tool_input = @{ command = $codexPatch } } },
        @{ Name = 'gemini edit_file on Rust without ponytail'; Provider = 'gemini'; Expected = 'deny'; Payload = @{ conversationId = 'p3'; transcriptPath = $ponyTx.gemEmpty; toolCall = @{ name = 'edit_file'; args = @{ Path = 'server/src/jobs.rs' } } } },
        @{ Name = 'gemini edit_file on Rust after reading ponytail'; Provider = 'gemini'; Expected = 'allow'; Payload = @{ conversationId = 'p3'; transcriptPath = $ponyTx.gemRead; toolCall = @{ name = 'edit_file'; args = @{ Path = 'server/src/jobs.rs' } } } }
      )
      foreach ($pc in $ponyCases) {
        $pcArgs = @($guardArgs) + @('-Provider', $pc.Provider)
        $pcOut = (Invoke-LocalHookFixture -Payload ($pc.Payload | ConvertTo-Json -Depth 6 -Compress) -HookArgs $pcArgs) | Out-String
        if ($LASTEXITCODE -ne 0) { throw "pre-tool-guard exited with $LASTEXITCODE for ponytail case: $($pc.Name)" }
        $pcDenied = $pcOut -match 'Blocked code edit: load ponytail'
        if ($pcDenied -ne ($pc.Expected -eq 'deny')) {
          throw "pre-tool-guard ponytail self-test failed for: $($pc.Name) (expected $($pc.Expected)): $pcOut"
        }
      }

      # Now write a valid Level 1 working checkpoint in $l1Fixture and confirm sensitive zone edit is allowed.
      $validCp = @{
        state       = 'working'
        agent       = 'gemini:l1-session'
        task_source = 'notion:40733284-9a0e-8142-a87f-f9523097f451:doing:halal'
        design_spec = 'docs/designs/printwork-v1-rebuild.md'
        approval    = 'Owner approved auth session plan'
        paths       = @('server/src/auth.rs')
      } | ConvertTo-Json -Depth 5
      [System.IO.File]::WriteAllText((Join-Path $l1Fixture ".dev\handoff\auth-task\checkpoint.json"), $validCp)

      $l1AllowPayload = (@{
        toolCall       = @{ name = 'edit_file'; args = @{ Path = 'server/src/auth.rs' } }
        testMcpSurvey  = @{ localGraphify = $true; localSerena = $true; usedGraphify = $true; usedSerena = $true }
        testLevel1Gate = @{ root = $l1Fixture; agent = 'gemini:l1-session' }
      } | ConvertTo-Json -Depth 6 -Compress)
      $l1AllowOut = (Invoke-LocalHookFixture -Payload $l1AllowPayload -HookArgs $guardArgs) | Out-String
      if ($LASTEXITCODE -ne 0 -or ([string](($l1AllowOut | ConvertFrom-Json).decision) -ne 'allow')) {
        throw "pre-tool-guard self-test failed to allow sensitive zone edit with valid Level 1 checkpoint."
      }
    } finally {
      if (Test-Path -LiteralPath $l1Fixture) {
        Remove-Item -LiteralPath $l1Fixture -Recurse -Force -ErrorAction SilentlyContinue
      }
    }

    $stopGatePath = Join-Path $root ".agents\hooks\stop-quality-gate.ps1"
    if (-not (Test-Path -LiteralPath $stopGatePath -PathType Leaf)) {
      throw "Missing agent stop quality gate script: .agents/hooks/stop-quality-gate.ps1"
    }
    $stopArgs = @('-NoProfile')
    if ($env:OS -eq 'Windows_NT') {
      $stopArgs += @('-ExecutionPolicy', 'Bypass')
    }
    $stopArgs += @('-File', $stopGatePath)
    $stopCases = @(
      @{
        Name     = 'executionNum 3 breaks loop'
        Payload  = @{
          terminationReason  = 'NO_TOOL_CALL'
          fullyIdle          = $true
          continuationActive = $true
          executionNum       = 3
          testOverride       = @{
            editedPaths            = @('client/src/PrintWork.Desktop/Views/LoginWindow.xaml')
            verifyFresh            = $false
            stampFresh             = $false
            uiSkillLoaded          = $false
            readPngAfterLastUiEdit = $false
            invokedReview          = $false
          }
        }
        Expected = 'allow'
      },
      @{
        Name     = 'executionNum 1 still enforces missing gates'
        Payload  = @{
          terminationReason  = 'NO_TOOL_CALL'
          fullyIdle          = $true
          continuationActive = $true
          executionNum       = 1
          testOverride       = @{
            editedPaths            = @('client/src/PrintWork.Core/A.cs')
            verifyFresh            = $false
            stampFresh             = $true
            uiSkillLoaded          = $true
            readPngAfterLastUiEdit = $true
            invokedReview          = $true
          }
        }
        Expected = 'continue'
      },
      @{
        Name     = 'fullyIdle false allows waiting'
        Payload  = @{
          terminationReason  = 'NO_TOOL_CALL'
          fullyIdle          = $false
          continuationActive = $false
          executionNum       = 1
          testOverride       = @{
            editedPaths            = @('client/src/PrintWork.Desktop/Views/LoginWindow.xaml')
            verifyFresh            = $false
            stampFresh             = $false
            uiSkillLoaded          = $false
            readPngAfterLastUiEdit = $false
            invokedReview          = $false
          }
        }
        Expected = 'allow'
      },
      @{
        Name     = '1-file code edit without verify-stamp blocks stop'
        Payload  = @{
          terminationReason  = 'NO_TOOL_CALL'
          fullyIdle          = $true
          continuationActive = $false
          executionNum       = 1
          testOverride       = @{
            editedPaths            = @('client/src/PrintWork.Core/A.cs')
            verifyFresh            = $false
            stampFresh             = $true
            uiSkillLoaded          = $true
            readPngAfterLastUiEdit = $true
            invokedReview          = $true
          }
        }
        Expected = 'continue'
      },
      @{
        Name     = 'heavy-tier edit without review is not gated (review is a written rule)'
        Payload  = @{
          terminationReason  = 'NO_TOOL_CALL'
          fullyIdle          = $true
          continuationActive = $false
          executionNum       = 1
          testOverride       = @{
            editedPaths            = @('client/src/PrintWork.Core/Contracts/ApiModels.cs')
            verifyFresh            = $true
            stampFresh             = $true
            uiSkillLoaded          = $true
            readPngAfterLastUiEdit = $true
            invokedReview          = $false
            localGraphify          = $false
            localSerena            = $false
          }
        }
        Expected = 'allow'
      },
      @{
        Name     = 'desktop ui edit without uiSkillLoaded allows stop'
        Payload  = @{
          terminationReason  = 'NO_TOOL_CALL'
          fullyIdle          = $true
          continuationActive = $false
          executionNum       = 1
          testOverride       = @{
            editedPaths            = @('client/src/PrintWork.Desktop/Views/LoginWindow.xaml')
            verifyFresh            = $true
            stampFresh             = $true
            uiSkillLoaded          = $false
            readPngAfterLastUiEdit = $true
            invokedReview          = $true
          }
        }
        Expected = 'allow'
      },
      @{
        Name     = 'desktop ui edit without png inspection blocks stop'
        Payload  = @{
          terminationReason  = 'NO_TOOL_CALL'
          fullyIdle          = $true
          continuationActive = $false
          executionNum       = 1
          testOverride       = @{
            editedPaths            = @('client/src/PrintWork.Desktop/Views/LoginWindow.xaml')
            verifyFresh            = $true
            stampFresh             = $true
            uiSkillLoaded          = $true
            readPngAfterLastUiEdit = $false
            invokedReview          = $true
          }
        }
        Expected = 'continue'
      },
      @{
        Name     = 'desktop ui + core edit with all gates satisfied allows stop'
        Payload  = @{
          terminationReason  = 'NO_TOOL_CALL'
          fullyIdle          = $true
          continuationActive = $false
          executionNum       = 1
          testOverride       = @{
            editedPaths            = @('client/src/PrintWork.Desktop/Views/LoginWindow.xaml', 'client/src/PrintWork.Core/B.cs')
            verifyFresh            = $true
            stampFresh             = $true
            uiSkillLoaded          = $true
            readPngAfterLastUiEdit = $true
            invokedReview          = $true
          }
        }
        Expected = 'allow'
      },
      @{
        Name     = 'assistant reply containing emoji blocks stop even with zero file edits'
        Payload  = @{
          terminationReason  = 'NO_TOOL_CALL'
          fullyIdle          = $true
          continuationActive = $false
          executionNum       = 1
          testOverride       = @{
            editedPaths      = @()
            assistantMessage = ('Status ready ' + [char]0x26A0)
          }
        }
        Expected = 'continue'
      },
      @{
        Name     = 'assistant reply dumping >45-line raw log block blocks stop'
        Payload  = @{
          terminationReason  = 'NO_TOOL_CALL'
          fullyIdle          = $true
          continuationActive = $false
          executionNum       = 1
          testOverride       = @{
            editedPaths      = @()
            userMessage      = 'kiem tra trang thai'
            assistantMessage = ("Summary:`n``````text`n" + ((1..50 | ForEach-Object { "line $_" }) -join "`n") + "`n``````")
          }
        }
        Expected = 'continue'
      },
      @{
        Name     = 'assistant reply with >45-line block allowed when user requested raw log'
        Payload  = @{
          terminationReason  = 'NO_TOOL_CALL'
          fullyIdle          = $true
          continuationActive = $false
          executionNum       = 1
          testOverride       = @{
            editedPaths      = @()
            userMessage      = 'in het raw log cho toi'
            assistantMessage = ("Log:`n``````text`n" + ((1..50 | ForEach-Object { "line $_" }) -join "`n") + "`n``````")
          }
        }
        Expected = 'allow'
      },
      @{
        Name     = 'C# edit without Serena/Graphify usage allows stop (ADR #106)'
        Payload  = @{
          terminationReason  = 'NO_TOOL_CALL'
          fullyIdle          = $true
          continuationActive = $false
          executionNum       = 1
          testOverride       = @{
            editedPaths            = @('client/src/PrintWork.Core/B.cs')
            verifyFresh            = $true
            stampFresh             = $true
            uiSkillLoaded          = $true
            readPngAfterLastUiEdit = $true
            invokedReview          = $true
            localGraphify          = $true
            localSerena            = $true
            usedGraphify           = $true
            usedSerena             = $false
          }
        }
        Expected = 'allow'
      }
    )
    foreach ($case in $stopCases) {
      $payload = ($case.Payload | ConvertTo-Json -Depth 6 -Compress)
      $out = (Invoke-LocalHookFixture -Payload $payload -HookArgs $stopArgs) | Out-String
      if ($LASTEXITCODE -ne 0) {
        throw "stop-quality-gate exited with $LASTEXITCODE for: $($case.Name)"
      }
      $actual = [string](($out | ConvertFrom-Json).decision)
      if ($actual -ne $case.Expected) {
        throw "stop-quality-gate self-test failed for: $($case.Name) (expected $($case.Expected), got $actual)"
      }
    }

    $deployerFixture = @{
      session_id = 'codex-deployer-ui-fixture'
      testOverride = @{
        editedPaths = @('client/src/PrintWork.Deployer/Views/MainWindow.xaml')
        verifyFresh = $true
        stampFresh = $true
        uiSkillLoaded = $true
        invokedReview = $true
        readPngAfterLastUiEdit = $true
        deployerStampFresh = $false
        readDeployerPngAfterLastUiEdit = $false
      }
    }
    $deployerBlocked = (Invoke-LocalHookFixture -Payload ($deployerFixture | ConvertTo-Json -Depth 5 -Compress) -HookArgs $stopArgs | Out-String) | ConvertFrom-Json
    if ($deployerBlocked.decision -ne 'block' -or $deployerBlocked.reason -notmatch 'deployer-ui-smoke-stamp' -or $deployerBlocked.reason -notmatch 'Deployer PNG') {
      throw 'Deployer UI hook accepted Desktop evidence.'
    }
    $deployerFixture.testOverride.deployerStampFresh = $true
    $deployerFixture.testOverride.readDeployerPngAfterLastUiEdit = $true
    $deployerAllowed = Invoke-LocalHookFixture -Payload ($deployerFixture | ConvertTo-Json -Depth 5 -Compress) -HookArgs $stopArgs | Out-String
    if ($LASTEXITCODE -ne 0 -or $deployerAllowed.Trim() -ne '{}') {
      throw 'Deployer UI hook blocked a verified change with inspected Deployer screenshots.'
    }

    $deployerScreens = @(Get-PrintWorkDeployerSmokeFiles)
    if ($deployerScreens.Count -ne 18 -or @($deployerScreens | Sort-Object -Unique).Count -ne 18 -or
        $deployerScreens -notcontains 'deployer-hostkey-dialog-dark.png' -or $deployerScreens -notcontains 'deployer-acl-dialog-light.png') {
      throw 'Unexpected Deployer UI screenshot contract.'
    }
    if ((Get-PrintWorkSensitiveZone 'client/src/PrintWork.Deployer.Core/Services/DeployPlanner.cs') -ne 'deploy-backup' -or
        (Get-PrintWorkSensitiveZone 'scripts/release/sign-deploy-manifest.ps1') -ne 'deploy-backup') {
      throw 'Deployer and release code must share the deploy-backup checkpoint zone.'
    }
    $deployerRoot = Join-Path $root 'client/src/PrintWork.Deployer'
    if (Test-Path -LiteralPath $deployerRoot -PathType Container) {
      $deployerFingerprint = Get-PrintWorkDeployerFingerprint $root
      if ($deployerFingerprint -notmatch '\A[a-f0-9]{64}\z' -or
          $deployerFingerprint -eq (Get-PrintWorkDesktopFingerprint $root)) {
        throw 'Missing or reused Deployer UI fingerprint.'
      }
    }

    # Self-test real JSONL transcript parsing (without relying on testOverride).
    $tempTranscript = Join-Path ([System.IO.Path]::GetTempPath()) ("pw-stop-gate-" + [Guid]::NewGuid().ToString("N") + ".jsonl")
    $reviewFixtureRoot = "$tempTranscript.repo"
    try {
      $jsonlLines = @(
        (@{ source = 'USER_EXPLICIT'; content = 'edit ui' } | ConvertTo-Json -Compress -Depth 6),
        (@{
          source     = 'MODEL'
          tool_calls = @(
            @{ name = 'read_file'; args = @{ Path = (Join-Path $root '.dev\codex-toolchain\upstream\ponytail\skills\ponytail\SKILL.md') } },
            @{ name = 'read_file'; args = @{ Path = (Join-Path $root '.agents\skills\impeccable\SKILL.md') } },
            @{ name = 'call_mcp_tool'; args = @{ ServerName = 'graphify'; ToolName = 'graph_stats'; Arguments = '{}' } },
            @{ name = 'call_mcp_tool'; args = @{ ServerName = 'serena'; ToolName = 'get_symbols_overview'; Arguments = '{}' } },
            @{ name = 'edit_file'; args = @{ Path = (Join-Path $root 'client\src\PrintWork.Desktop\Views\LoginWindow.xaml') } },
            @{ name = 'invoke_subagent'; args = @{ TypeName = 'code-reviewer' } }
          )
        } | ConvertTo-Json -Compress -Depth 6)
      )
      [System.IO.File]::WriteAllLines($tempTranscript, $jsonlLines, (New-Object System.Text.UTF8Encoding($false)))

      $txPayload1 = (@{
        terminationReason    = 'NO_TOOL_CALL'
        fullyIdle            = $true
        executionNum         = 1
        transcriptPath       = $tempTranscript
        testBypassDiskStamps = $true
      } | ConvertTo-Json -Compress)
      $txOut1 = (Invoke-LocalHookFixture -Payload $txPayload1 -HookArgs $stopArgs) | Out-String
      if ($LASTEXITCODE -ne 0 -or ([string](($txOut1 | ConvertFrom-Json).decision) -ne 'continue')) {
        throw "stop-quality-gate transcript self-test failed to block missing PNG inspection."
      }

      $pngReadLine = (@{
        source     = 'MODEL'
        tool_calls = @(
          @{ name = 'read_file'; args = @{ Path = (Join-Path $root '.dev\runs\latest\screenshots\login-light.png') } }
        )
      } | ConvertTo-Json -Compress -Depth 6)
      [System.IO.File]::AppendAllLines($tempTranscript, [string[]]@($pngReadLine), (New-Object System.Text.UTF8Encoding($false)))

      $txOut2 = (Invoke-LocalHookFixture -Payload $txPayload1 -HookArgs $stopArgs) | Out-String
      if ($LASTEXITCODE -ne 0 -or ([string](($txOut2 | ConvertFrom-Json).decision) -ne 'allow')) {
        throw "stop-quality-gate transcript self-test failed to allow after PNG inspection."
      }

      # Self-test Claude Code JSONL schema (tool_use / Read / Edit / Agent / mcp__graphify__* / mcp__serena__*).
      $claudeStopArgs = $stopArgs + @('-Provider', 'claude')
      $claudeLines = @(
        (@{ type = 'user'; message = @{ role = 'user'; content = 'fix catalog store' } } | ConvertTo-Json -Compress -Depth 8),
        (@{
          type    = 'assistant'
          message = @{
            role    = 'assistant'
            content = @(
              @{ type = 'tool_use'; name = 'Read'; input = @{ file_path = (Join-Path $root '.dev\codex-toolchain\upstream\ponytail\skills\ponytail\SKILL.md') } },
              @{ type = 'tool_use'; name = 'mcp__graphify__graph_stats'; input = @{} },
              @{ type = 'tool_use'; name = 'mcp__serena__get_symbols_overview'; input = @{ relative_path = 'client/src/PrintWork.Core/Services/CatalogStore.cs' } },
              @{ type = 'tool_use'; name = 'Edit'; input = @{ file_path = (Join-Path $root 'client\src\PrintWork.Core\Contracts\ApiModels.cs') } }
            )
          }
        } | ConvertTo-Json -Compress -Depth 8)
      )
      [System.IO.File]::WriteAllLines($tempTranscript, $claudeLines, (New-Object System.Text.UTF8Encoding($false)))

      # PreToolUse allows direct C# edit on Claude transcript because mcp__graphify__* and mcp__serena__* were called.
      $claudePrePayload = (@{
        session_id      = 'claude-tx'
        transcript_path = $tempTranscript
        tool_name       = 'Edit'
        tool_input      = @{ file_path = 'client/src/PrintWork.Core/Services/CatalogStore.cs' }
      } | ConvertTo-Json -Compress -Depth 6)
      $claudePreOut = (Invoke-LocalHookFixture -Payload $claudePrePayload -HookArgs $guardArgs) | Out-String
      if ($LASTEXITCODE -ne 0 -or $claudePreOut.Trim() -ne '{}') {
        throw "pre-tool-guard failed to recognize mcp__graphify__/mcp__serena__ in Claude JSONL transcript: $claudePreOut"
      }

      $claudeStopPayload = (@{
        session_id           = 'claude-tx'
        transcript_path      = $tempTranscript
        stop_hook_active     = $false
        testBypassDiskStamps = $true
      } | ConvertTo-Json -Compress)

      # Append Claude Agent code-reviewer call and verify Stop allows ({}).
      $claudeRevLine = (@{
        type    = 'assistant'
        message = @{
          role    = 'assistant'
          content = @(
            @{ type = 'tool_use'; name = 'Agent'; input = @{ subagent_type = 'code-reviewer' } }
          )
        }
      } | ConvertTo-Json -Compress -Depth 8)
      [System.IO.File]::AppendAllLines($tempTranscript, [string[]]@($claudeRevLine), (New-Object System.Text.UTF8Encoding($false)))
      $claudeStopOut2 = (Invoke-LocalHookFixture -Payload $claudeStopPayload -HookArgs $claudeStopArgs) | Out-String
      if ($LASTEXITCODE -ne 0 -or $claudeStopOut2.Trim() -ne '{}') {
        throw "stop-quality-gate failed to allow Claude JSONL transcript after Agent review: $claudeStopOut2"
      }

      # Codex reviewers still get the verdict-line instruction; review itself is a written rule (owner 2026-12-07).
      $reviewEventArgs = $stopArgs + @('-Root', $reviewFixtureRoot, '-Provider', 'codex', '-RecordCodexReview')
      $fixtureTooling = [IO.Directory]::CreateDirectory((Join-Path $reviewFixtureRoot 'scripts/tooling')).FullName
      Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'compute-fingerprints.ps1') -Destination $fixtureTooling
      $reviewEvent = @{ session_id = 'codex-review-fixture'; agent_id = 'fixture-reviewer'; agent_type = 'code-reviewer'; hook_event_name = 'SubagentStart' }
      $start = Invoke-LocalHookFixture -Payload ($reviewEvent | ConvertTo-Json -Compress) -HookArgs $reviewEventArgs | Out-String
      if ($LASTEXITCODE -ne 0 -or $start -notmatch 'PrintWork-Review: pass') { throw 'Codex reviewer did not receive verdict instructions.' }
      # ADR #83 removed the per-session ">= 4 product files" count, so historical patches are no longer counted.
    } finally {
      if (Test-Path -LiteralPath $tempTranscript -PathType Leaf) {
        Remove-Item -LiteralPath $tempTranscript -Force -ErrorAction SilentlyContinue
      }
      if ((Test-Path -LiteralPath $reviewFixtureRoot -PathType Container) -and
          (Resolve-Path -LiteralPath $reviewFixtureRoot).Path -eq [IO.Path]::GetFullPath($reviewFixtureRoot)) {
        Remove-Item -LiteralPath $reviewFixtureRoot -Recurse -Force
      }
    }

    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-handoff.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Handoff checkpoint self-test failed' }

    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-model-routing.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Agent model routing self-test failed' }

    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-pyramid-of-trust.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Hook pyramid-of-trust self-test failed' }

    # Every UI gate trusts the hidden-desktop runner to pass exit codes and timeouts through.
    if (($env:OS -eq 'Windows_NT') -and ($env:GITHUB_ACTIONS -ne 'true')) {
      . (Join-Path $PSScriptRoot 'hidden-desktop.ps1')
      $cmdExe = Join-Path $env:SystemRoot 'System32\cmd.exe'
      if ((Invoke-OnHiddenDesktop $cmdExe '/c exit 7' 10) -ne 7) { throw 'Hidden desktop runner lost the exit code' }
      $timedOut = $false
      try { $null = Invoke-OnHiddenDesktop $cmdExe '/c ping -n 6 127.0.0.1 >nul' 1 } catch { $timedOut = $_.Exception.Message -match 'timed out' }
      if (-not $timedOut) { throw 'Hidden desktop runner did not enforce its timeout' }
    }

    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-pr-auto-merge.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'PR hold and CI merge policy tests failed' }

    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-runner-fallback.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Runner fallback policy tests failed' }

    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-nas-runner-config.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Runner routing tests failed' }

    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-pr-autofix.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'PR auto-fix policy tests failed' }

    # Every issue form must carry a checklist so progress stays visible on GitHub.
    foreach ($form in Get-ChildItem (Join-Path $root '.github/ISSUE_TEMPLATE') -Filter *.yml | Where-Object Name -ne 'config.yml') {
      $text = [IO.File]::ReadAllText($form.FullName)
      if ([regex]::Matches($text, '(?m)^ +label: Ti\u1ebfn \u0111\u1ed9\r?$').Count -ne 1 -or
          $text -notmatch '(?m)^ +- \[ \] \S' -or $text -match 'label: Vi\u1ec7c k\u1ef9 thu\u1eadt|Owner nghi\u1ec7m thu') {
        throw "Issue form $($form.Name) must have one progress checklist with concrete tasks"
      }
    }

    # Every hook refusal needs a written rule in docs/hooks.md.
    $hookDoc = [IO.File]::ReadAllText((Join-Path $root 'docs/hooks.md'))
    $refusal = '(?:''(Blocked [^''\r\n$]+)|"(Blocked [^"\r\n$]+)|\$reasons \+= ''([^''\r\n$]+)|\$reasons \+= "([^"\r\n$]+)|Block-Stop \$\w+ "(?:PYRAMID OF TRUST GATE: )?([^"\r\n$]+)|"(PrintWork checkpoint due:[^"\r\n$]*))'
    foreach ($hook in '.agents/hooks/pre-tool-guard.ps1', '.agents/hooks/stop-quality-gate.ps1', 'scripts/tooling/handoff-hook.ps1') {
      foreach ($match in [regex]::Matches([IO.File]::ReadAllText((Join-Path $root $hook)), $refusal)) {
        $text = @($match.Groups[1..6] | Where-Object Success)[0].Value
        $prefix = $text.Substring(0, [Math]::Min(45, $text.Length)).TrimEnd()
        if (-not $hookDoc.Contains($prefix)) { throw "docs/hooks.md has no rule for hook refusal: $prefix" }
      }
      # A message built wholly from a variable has no text to check, so it is refused.
      # Exempt only the two calls that pass on text checked above: the guard's rule table and the stop gate's joined $reasons.
      $variableMessage = [regex]::Match([IO.File]::ReadAllText((Join-Path $root $hook)), '(?m)(?:\$reasons \+= |Block-Stop \$\w+ (?!\$reason\s*$)|Write-GuardDecision \$\w+ ''deny'' (?!\$rule\.Reason\s*$))(?:"(?:PYRAMID OF TRUST GATE: )?)?\$[^\r\n]*')
      if ($variableMessage.Success) { throw "$hook builds a refusal message from a variable, so docs/hooks.md cannot be checked: $($variableMessage.Value)" }
    }
    # The handoff hook blocks only with its checkpoint message; any other blocking message would skip the docs check.
    $handoffBlocks = @([regex]::Matches([IO.File]::ReadAllText((Join-Path $root 'scripts/tooling/handoff-hook.ps1')), '(?m)^.*Write-HookResult\b.*-Block\b.*$') | ForEach-Object { $_.Value.Trim() })
    if ($handoffBlocks.Count -ne 1 -or $handoffBlocks[0] -ne 'Write-HookResult $message -Block:$block') { throw "scripts/tooling/handoff-hook.ps1 has a blocking message other than the checkpoint reminder: $($handoffBlocks -join ' | ')" }

    # Antigravity truncates a rule file above 24000 bytes, silently dropping rules.
    if ((Get-Item (Join-Path $root 'AGENTS.md')).Length -gt 20000) { throw 'AGENTS.md exceeds 20000 bytes; move detail to a linked file' }
    if ($hookDoc -notmatch 'PrintWork agent ID:') { throw 'docs/hooks.md has no rule for the session start reminder' }
    $handoffSource = [IO.File]::ReadAllText((Join-Path $root 'scripts/tooling/handoff-hook.ps1'))
    foreach ($match in [regex]::Matches($handoffSource, '\$reminders \+= ''([^'' \r\n]+)|"(PrintWork checkpoint due:)')) {
      $text = @($match.Groups[1..2] | Where-Object Success)[0].Value
      if (-not $hookDoc.Contains($text)) { throw "docs/hooks.md has no rule for handoff reminder: $text" }
    }

    # 7a. Deploy manifest signing: shared vectors, tamper checks, and a sign/verify round trip with a throwaway key.
    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-deploy-manifest.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Deploy manifest signing self-test failed' }

    # 7a-2. UI/UX 1:1 Mockup Parity static gate (Desktop + Deployer XAML/token contracts from garden-manifest.json).
    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-mockup-parity.ps1') -Root $root
    if ($LASTEXITCODE -ne 0) { throw 'UI/UX Mockup Parity gate failed' }

    # 7a-3. CI Garden & Contract Sync self-tests and repository contract gate.
    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-garden-sync.tests.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'CI Garden contract sync self-test failed' }
    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'audit-garden.tests.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'CI Garden nightly audit self-test failed' }

    $gardenArgs = @('-NoProfile', '-File', (Join-Path $PSScriptRoot 'test-garden-sync.ps1'), '-Root', $root)
    if ($env:PRINTWORK_GARDEN_DEFER_DIFF -eq '1') {
      $gardenArgs += '-SkipDiffCheck'
    }
    & $pwshExe @gardenArgs
    if ($LASTEXITCODE -ne 0) { throw 'CI Garden contract sync gate failed' }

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
  # 8a. Render deploy/docker-compose.yml with default and custom host paths (Linux with docker only).
  if ($runServer) {
    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-compose-config.ps1')
    if ($LASTEXITCODE -ne 0) {
      throw "test-compose-config.ps1 failed with exit code $LASTEXITCODE."
    }
  }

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
    if (-not $runRepo) {
      & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-mockup-parity.ps1') -Root $root
      if ($LASTEXITCODE -ne 0) { throw 'UI/UX Mockup Parity gate failed' }
    }
    $slnFiles = @($repoFiles | Where-Object { $_ -match '\.sln$' })
    $csprojFiles = @($repoFiles | Where-Object { $_ -match '\.csproj$' })
    if ($slnFiles.Count -gt 0) {
      foreach ($sln in $slnFiles) {
        $slnPath = Join-Path $root $sln
        if ($sln -eq 'client/PrintWork.sln' -and (Test-Path -LiteralPath (Join-Path $root 'client/src/PrintWork.Deployer/PrintWork.Deployer.csproj'))) {
          $deployerSolution = [System.IO.File]::ReadAllText($slnPath)
          foreach ($required in @('PrintWork.Deployer.csproj','PrintWork.Deployer.Core.Tests.csproj','PrintWork.Deployer.Remote.Tests.csproj','PrintWork.Deployer.InteractiveAudit.csproj')) {
            if ($deployerSolution -notmatch [regex]::Escape($required)) {
              throw "Missing $required in $sln."
            }
          }
        }
        & dotnet build $slnPath --configuration Release -p:TreatWarningsAsErrors=true -p:EnforceCodeStyleInBuild=true
        if ($LASTEXITCODE -ne 0) {
          throw "dotnet build failed for $sln with exit code $LASTEXITCODE."
        }

        & dotnet test $slnPath --configuration Release --no-build
        if ($LASTEXITCODE -ne 0) {
          throw "dotnet test failed for $sln with exit code $LASTEXITCODE."
        }
      }

      if ((-not $SkipUiSmoke) -and ($env:OS -eq 'Windows_NT') -and ($env:GITHUB_ACTIONS -ne 'true')) {
        $uiSmokeScript = Join-Path $PSScriptRoot "ui-smoke.ps1"
        if (Test-Path -LiteralPath $uiSmokeScript -PathType Leaf) {
          & $pwshExe -NoProfile -File $uiSmokeScript -SkipBuild
          if ($LASTEXITCODE -ne 0) {
            throw "ui-smoke.ps1 failed with exit code $LASTEXITCODE."
          }
          $uiSmokePassed = $true
        }

        $runDir = Join-Path $root ('.dev/runs/' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
        . (Join-Path $PSScriptRoot 'hidden-desktop.ps1')
        foreach ($auditProject in @('PrintWork.InteractiveAudit', 'PrintWork.Deployer.InteractiveAudit')) {
          $auditExe = Join-Path $root "client/tests/$auditProject/bin/Release/net48/$auditProject.exe"
          $auditProjectFile = Join-Path $root "client/tests/$auditProject/$auditProject.csproj"
          if (-not (Test-Path -LiteralPath $auditProjectFile -PathType Leaf)) { continue }
          if (-not (Test-Path -LiteralPath $auditExe -PathType Leaf)) { throw "Missing $auditExe" }
          $auditDir = Join-Path $runDir $(if ($auditProject -eq 'PrintWork.InteractiveAudit') { 'interactive' } else { 'deployer-interactive' })
          Write-Output "Client QA evidence: $runDir"
          $auditExit = Invoke-OnHiddenDesktop $auditExe ('"' + $auditDir + '"') 60
          $report = Join-Path $auditDir 'audit-report.txt'
          if ($auditExit -ne 0 -or -not (Test-Path -LiteralPath $report -PathType Leaf)) {
            throw "Interactive WPF audit failed ($auditExit). See $report"
          }
          Write-Output "PASS interactive WPF audit: $report"
        }
      }
    }
    elseif ($csprojFiles.Count -gt 0) {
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
}
finally {
  Pop-Location
}

if (-not (Test-Path -LiteralPath $verifyStampDir)) {
  New-Item -ItemType Directory -Force -Path $verifyStampDir | Out-Null
}
$newVerifyFp = Get-PrintWorkVerifyFingerprint $root
if ($newVerifyFp -cne $initialVerifyFp) {
  throw 'Verification inputs changed while checks were running. Run verify again on a stable workspace.'
}
$newDesktopFp = Get-PrintWorkDesktopFingerprint $root
$mergedScopes = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
foreach ($sc in $normalizedScopes) {
  [void]$mergedScopes.Add($sc)
}
$effectiveSkipUiSmoke = -not $uiSmokePassed
if (Test-Path -LiteralPath $verifyStampPath -PathType Leaf) {
  try {
    $prevStamp = Get-Content -LiteralPath $verifyStampPath -Raw | ConvertFrom-Json
    if (([string]$prevStamp.status -eq 'PASS') -and ([string]$prevStamp.verifyFingerprint -eq $newVerifyFp)) {
      if ($prevStamp.PSObject.Properties['scopes']) {
        foreach ($psc in @($prevStamp.scopes)) {
          [void]$mergedScopes.Add([string]$psc)
        }
      }
      if ($prevStamp.PSObject.Properties['skipUiSmoke'] -and (-not [bool]$prevStamp.skipUiSmoke)) {
        $effectiveSkipUiSmoke = $false
      }
    }
  } catch {
    # Ignore unreadable prior stamp and write fresh stamp below.
  }
}
$verifyStampJson = [PSCustomObject]@{
  status             = "PASS"
  timestampUtc       = [DateTime]::UtcNow.ToString("o")
  scopes             = @($mergedScopes | Sort-Object)
  skipUiSmoke        = $effectiveSkipUiSmoke
  verifyFingerprint  = $newVerifyFp
  desktopFingerprint = $newDesktopFp
} | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText($verifyStampPath, $verifyStampJson, (New-Object System.Text.UTF8Encoding($false)))

Write-Output "PASS verify"
exit 0
