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
$toolDrift = $false
$script:webUiNodeChecksDone = $false
$runServer = ($normalizedScopes -contains 'All') -or ($normalizedScopes -contains 'Server')
$runClient = ($normalizedScopes -contains 'All') -or ($normalizedScopes -contains 'Client')

function Invoke-PrintWorkWebUiNodeChecks {
  if ($script:webUiNodeChecksDone) { return }
  $script:webUiNodeChecksDone = $true
  if (-not (Get-Command node -ErrorAction SilentlyContinue)) { throw 'Node.js is required for WebUI checks (node not found)' }
  $nodeMajor = (& node -p 'process.versions.node.split(".")[0]')
  if ($LASTEXITCODE -ne 0 -or [int]$nodeMajor -lt 20) {
    throw "Node.js >= 20 is required for WebUI checks (found '$nodeMajor')"
  }
  Push-Location -LiteralPath $root
  try {
    & node 'scripts/tooling/test-webui-compat.mjs'
    if ($LASTEXITCODE -ne 0) { throw 'WebUI compatibility gate failed' }
    & node --test 'tests/tooling/webui-compat-rules.test.mjs' 'tests/tooling/ui-smoke-webui.test.mjs' 'tests/tooling/webui-receipt.test.mjs' 'client/tests/WebUI/gh-filter-engine.test.mjs'
    if ($LASTEXITCODE -ne 0) { throw 'WebUI compatibility rule samples, smoke fixture guard, receipt samples or filter engine unit tests failed' }
  } finally { Pop-Location }
}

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
      '.txt', '.sh', '.sql', '.js', '.mjs', '.ts', '.tsx', '.py', '.go', '.cs', '.xaml',
      '.html', '.css', '.iss', '.csproj', '.sln', '.props', '.config', '.manifest'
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
      '.rs', '.cs', '.xaml', '.ps1', '.sql', '.sh', '.py', '.js', '.mjs', '.ts', '.tsx', '.go',
      '.c', '.h', '.cpp', '.hpp', '.toml', '.yml', '.yaml', '.iss', '.csproj', '.sln',
      '.props', '.config', '.manifest'
    )
    $vietnameseRegex = [regex]'[\u00C0-\u00C3\u00C8-\u00CA\u00CC-\u00CD\u00D2-\u00D5\u00D9-\u00DA\u00DD\u00E0-\u00E3\u00E8-\u00EA\u00EC-\u00ED\u00F2-\u00F5\u00F9-\u00FA\u00FD\u0102-\u0103\u0110-\u0111\u0128-\u0129\u0168-\u0169\u01A0-\u01A1\u01AF-\u01B0\u1EA0-\u1EF9\u0300-\u0303\u0306\u0309\u031B\u0323]'
    foreach ($file in $repoFiles) {
      if ($file -match '\.Designer\.cs$' -or $file -match '^\.github/ISSUE_TEMPLATE/.*\.ya?ml$') { continue }
      # Shared Node guard files match literal Vietnamese owner phrases from transcripts.
      if ($file -match '^(scripts/tooling/pre-tool-guard\.mjs|scripts/tooling/hooks/.*\.mjs|tests/tooling/.*\.mjs)$') { continue }
      $ext = [System.IO.Path]::GetExtension($file).ToLowerInvariant()
      $fileName = [System.IO.Path]::GetFileName($file)
      $isWebUiMarkup = ($ext -in @('.html', '.css')) -and ($file -like 'client/src/PrintWork.Desktop/WebUI/*')
      if (($ext -notin $codeExtensions) -and (-not $isWebUiMarkup) -and ($fileName -ine 'Dockerfile')) { continue }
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

    # 6. Verify .agents/hooks.json script targets (-File or node) resolve relative to the .agents directory.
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
              if ([string]$h.command -match '(?:^|\s)(?:-File|node)\s+("([^"]+)"|(\S+))') {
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

    # 6b. Verify Codex and Claude hook configs wire the Node pre-tool guard and the handoff hook.
    foreach ($provHookRel in @('.codex/hooks.json', '.claude/settings.json')) {
      $provHookPath = Join-Path $root ($provHookRel.Replace('/', '\'))
      if (-not (Test-Path -LiteralPath $provHookPath -PathType Leaf)) {
        throw "Missing provider hook configuration: $provHookRel"
      }
      $provRaw = [System.IO.File]::ReadAllText($provHookPath)
      $null = $provRaw | ConvertFrom-Json
      if ($provRaw -notmatch 'scripts/tooling/pre-tool-guard\.mjs') {
        throw "$provHookRel must wire scripts/tooling/pre-tool-guard.mjs in PreToolUse"
      }
      if ($provRaw -notmatch 'handoff-hook\.ps1') {
        throw "$provHookRel must wire scripts/tooling/handoff-hook.ps1"
      }
    }

    # 6c. Owner-only skills stay hidden from the model in the tracked Claude settings (ADR #156).
    & (Join-Path $PSScriptRoot 'sync-agent-skills.ps1') -Check -Root $root
    # Only a warning, repeated at the end: the machine may follow another branch's lock file.
    $toolDrift = $LASTEXITCODE -eq 2
    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-update-toolchain.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Toolchain updater self-test failed' }

    # 7. Verify versioned .githooks/pre-push (LF).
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

    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-handoff.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Handoff checkpoint self-test failed' }

    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-pyramid-of-trust.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Hook pyramid-of-trust self-test failed' }

    # The Node pre-tool guard shared with TruongThinh-Website, PrintWork's rules on it, and its messages in docs/hooks.md (card #178).
    if (-not (Get-Command node -ErrorAction SilentlyContinue)) { throw 'Node.js is required for the pre-tool guard tests (node not found)' }
    Push-Location $root
    try {
      & node --test 'tests/tooling/pre-tool-guard.test.mjs' 'tests/tooling/pw-guard.test.mjs' 'tests/tooling/hooks-doc.test.mjs' 'tests/tooling/uses.test.mjs'
      if ($LASTEXITCODE -ne 0) { throw 'Node tooling tests failed' }
    } finally { Pop-Location }
    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-guard-parity.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Pinned Node pre-tool guard cases failed' }

    # 7a-0. WebUI Chrome 109 static compatibility gate and deterministic filter engine unit tests (once per run).
    Invoke-PrintWorkWebUiNodeChecks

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

    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-pr-body.tests.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'PR body and card rules self-test failed' }
    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-push-scope.tests.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Push scope self-test failed' }
    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'card-merge.tests.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'card-merge self-test failed' }

    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-runner-fallback.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Runner fallback policy tests failed' }

    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-nas-runner-config.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Runner routing tests failed' }

    # Every issue form must carry a checklist so progress stays visible on GitHub.
    foreach ($form in Get-ChildItem (Join-Path $root '.github/ISSUE_TEMPLATE') -Filter *.yml | Where-Object Name -ne 'config.yml') {
      $text = [IO.File]::ReadAllText($form.FullName)
      if ([regex]::Matches($text, '(?m)^ +label: Ti\u1ebfn \u0111\u1ed9\r?$').Count -ne 1 -or
          $text -notmatch '(?m)^ +- \[ \] \S' -or $text -match 'label: Vi\u1ec7c k\u1ef9 thu\u1eadt|Owner nghi\u1ec7m thu') {
        throw "Issue form $($form.Name) must have one progress checklist with concrete tasks"
      }
    }

    # Every hook refusal needs a written rule in docs/hooks.md (Node guard messages: tests/tooling/hooks-doc.test.mjs).
    $hookDoc = [IO.File]::ReadAllText((Join-Path $root 'docs/hooks.md'))
    $refusal = '(?:''(Blocked [^''\r\n$]+)|"(Blocked [^"\r\n$]+)|"(PrintWork checkpoint due:[^"\r\n$]*))'
    foreach ($hook in @('scripts/tooling/handoff-hook.ps1')) {
      foreach ($match in [regex]::Matches([IO.File]::ReadAllText((Join-Path $root $hook)), $refusal)) {
        $text = @($match.Groups[1..3] | Where-Object Success)[0].Value
        $prefix = $text.Substring(0, [Math]::Min(45, $text.Length)).TrimEnd()
        if (-not $hookDoc.Contains($prefix)) { throw "docs/hooks.md has no rule for hook refusal: $prefix" }
      }
      # A message built wholly from a variable has no text to check, so it is refused.
      # Exempt only the guard's rule table, whose text is checked above.
      $variableMessage = [regex]::Match([IO.File]::ReadAllText((Join-Path $root $hook)), '(?m)Write-GuardDecision \$\w+ ''deny'' (?!\$rule\.Reason\s*$)"?\$[^\r\n]*')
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

    # 7a-2. UI/UX 1:1 Mockup Parity static gate (Desktop + Deployer XAML/token contracts from ui-baselines.json).
    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-mockup-parity.ps1') -Root $root
    if ($LASTEXITCODE -ne 0) { throw 'UI/UX Mockup Parity gate failed' }

    # 7a-3. Design docs: SITEMAP and relative links, then spec `source:` sync (CI runs the diff part with the PR body).
    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-doc-links.ps1') -Root $root
    if ($LASTEXITCODE -ne 0) { throw 'Doc SITEMAP or link check failed' }
    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-spec-sync.tests.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Spec sync self-test failed' }
    $specArgs = @('-NoProfile', '-File', (Join-Path $PSScriptRoot 'test-spec-sync.ps1'), '-Root', $root)
    if ($env:PRINTWORK_SPEC_SYNC_DEFER_DIFF -eq '1') { $specArgs += '-SkipDiff' }
    if ($env:PRINTWORK_PR_BODY_FILE) { $specArgs += @('-PrBodyFile', $env:PRINTWORK_PR_BODY_FILE) }
    & $pwshExe @specArgs
    if ($LASTEXITCODE -ne 0) { throw 'Spec sync gate failed' }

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

    & cargo clippy --workspace --all-targets --features printwork-server/test-hooks -- -D warnings
    if ($LASTEXITCODE -ne 0) {
      throw "cargo clippy --all-targets failed with exit code $LASTEXITCODE."
    }

    & cargo clippy --workspace --lib --bins -- -D warnings -D clippy::unwrap_used -D clippy::expect_used
    if ($LASTEXITCODE -ne 0) {
      throw "cargo clippy production unwrap/expect check failed with exit code $LASTEXITCODE."
    }

    # The contract on main: api_contract.rs refuses a breaking change against it, so editing contracts/api by hand on the
    # branch does not hide one.
    $contractBase = Join-Path $root '.dev\api-contract-base'
    if (Test-Path -LiteralPath $contractBase) { Remove-Item -LiteralPath $contractBase -Recurse -Force }
    New-Item -ItemType Directory -Force $contractBase | Out-Null
    $baseCommit = & git -C $root merge-base origin/main HEAD
    if ($LASTEXITCODE -ne 0) { throw 'API contract gate: no merge-base with origin/main; run git fetch origin main (CI: fetch-depth 0)' }
    foreach ($file in @(& git -C $root ls-tree -r --name-only $baseCommit -- contracts/api)) {
      & git -C $root show "${baseCommit}:$file" | Set-Content -LiteralPath (Join-Path $contractBase (Split-Path -Leaf $file))
    }
    $env:API_CONTRACT_BASE = $contractBase
    & cargo test --workspace --features printwork-server/test-hooks
    if ($LASTEXITCODE -ne 0) {
      throw "cargo test --workspace --features printwork-server/test-hooks failed with exit code $LASTEXITCODE."
    }
  }

  # 9. Run C# Release build (warnings as errors) and tests when .sln or .csproj exists.
  if ($runClient) {
    if (-not $runRepo) {
      & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'test-mockup-parity.ps1') -Root $root
      if ($LASTEXITCODE -ne 0) { throw 'UI/UX Mockup Parity gate failed' }
      Invoke-PrintWorkWebUiNodeChecks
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
    # The embedded Web UI in a headless Chrome or Edge (CHROME_PATH overrides); a missing browser fails, it never skips.
    # After the build: built-desktop.test.mjs drives the PrintWork.Desktop.exe that was just built and fails without it.
    $webUiTests = @(Get-ChildItem -LiteralPath (Join-Path $root 'client/tests/WebUI') -Filter '*.test.mjs' | Sort-Object Name | ForEach-Object { $_.FullName })
    $receiptTool = Join-Path $PSScriptRoot 'webui-receipt.mjs'
    $webUiResults = Join-Path ([IO.Path]::GetTempPath()) ('pw-webui-' + [guid]::NewGuid().ToString('N') + '.ndjson')
    try {
      & node --test --test-reporter=spec --test-reporter-destination=stdout "--test-reporter=$(([uri]$receiptTool).AbsoluteUri)" "--test-reporter-destination=$webUiResults" @webUiTests
      if ($LASTEXITCODE -ne 0) { throw 'WebUI browser tests failed' }
      & node $receiptTool $webUiResults @webUiTests
      if ($LASTEXITCODE -ne 0) { throw 'WebUI browser tests were skipped, empty or partial' }
    } finally { Remove-Item -LiteralPath $webUiResults -Force -ErrorAction SilentlyContinue }
    # The receipt CI Gate asks for from webui_stage 2 on.
    if ($env:GITHUB_OUTPUT) { Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value 'webui_passed=true' }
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

if ($toolDrift) { Write-Warning 'Agent tools differ from toolchain.lock.json (listed above): tell the owner, scripts/tooling/README.md says how to fix it' }
Write-Output "PASS verify"
exit 0
