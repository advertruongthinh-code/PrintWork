[CmdletBinding()]
param(
  [ValidateSet('auto', 'gemini', 'codex', 'claude')]
  [string]$Provider = 'auto',
  [string]$Root = (Join-Path $PSScriptRoot "..\.."),
  [switch]$RefreshGraphify
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Resolve-EffectiveProvider([object]$payloadObj, [string]$requested) {
  if ($requested -ne 'auto') {
    return $requested
  }
  if ($null -ne $payloadObj -and $payloadObj.PSObject.Properties['tool_name']) {
    return 'codex'
  }
  return 'gemini'
}

function Write-GuardDecision([string]$effProvider, [string]$decision, [string]$reason = "") {
  if ($RefreshGraphify) {
    $status = @{ decision = $decision; reason = $reason } | ConvertTo-Json -Compress
    [IO.File]::WriteAllText((Join-Path $Root 'graphify-out/.printwork-ast-refresh.log'), $status)
    exit 0
  }
  if ($effProvider -eq 'gemini') {
    if ($decision -eq 'allow') {
      Write-Output '{"decision":"allow"}'
    } else {
      $resp = @{ decision = "deny"; reason = $reason } | ConvertTo-Json -Compress
      Write-Output $resp
    }
  } else {
    if ($decision -eq 'allow') {
      Write-Output '{}'
    } else {
      $resp = @{
        decision           = "block"
        reason             = $reason
        hookSpecificOutput = @{
          hookEventName            = "PreToolUse"
          permissionDecision       = "deny"
          permissionDecisionReason = $reason
        }
      } | ConvertTo-Json -Depth 4 -Compress
      Write-Output $resp
    }
  }
  exit 0
}

function Unquote-ArgString([object]$rawVal) {
  if ($null -eq $rawVal) {
    return ""
  }
  $s = [string]$rawVal
  if ($s.Length -ge 2 -and $s.StartsWith('"') -and $s.EndsWith('"')) {
    try {
      $unquoted = $s | ConvertFrom-Json
      if ($null -ne $unquoted) {
        return [string]$unquoted
      }
    } catch {
      return $s.Trim('"')
    }
  }
  return $s
}

function Parse-JsonIfString([object]$rawVal) {
  if ($null -eq $rawVal) {
    return $null
  }
  if ($rawVal -is [string]) {
    $s = Unquote-ArgString $rawVal
    if ([string]::IsNullOrWhiteSpace($s)) {
      return $null
    }
    try {
      return ($s | ConvertFrom-Json)
    } catch {
      return $null
    }
  }
  return $rawVal
}

function Normalize-RepoRelPath([string]$rawPath, [string]$repoRoot) {
  $u = Unquote-ArgString $rawPath
  if (Get-Command Resolve-PrintWorkRepoRelPath -ErrorAction SilentlyContinue) {
    return Resolve-PrintWorkRepoRelPath -RawPath $u -RepoRoot $repoRoot
  }
  return ($u.Replace('\', '/').Trim() -replace '/+', '/')
}

$stdinReader = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), [System.Text.Encoding]::UTF8)
$raw = if ($RefreshGraphify) { '{"tool_name":"mcp__graphify__query_graph"}' } else { $stdinReader.ReadToEnd() }
if ([string]::IsNullOrWhiteSpace($raw)) {
  Write-GuardDecision (Resolve-EffectiveProvider $null $Provider) 'allow'
}

try {
  $payload = $raw | ConvertFrom-Json
} catch {
  Write-GuardDecision (Resolve-EffectiveProvider $null $Provider) 'allow'
}

$effProvider = Resolve-EffectiveProvider $payload $Provider
$root = (Resolve-Path -LiteralPath $Root).Path
$fpHelper = Join-Path $root "scripts\tooling\compute-fingerprints.ps1"
$fingerprintHelperFailed = $false
if (Test-Path -LiteralPath $fpHelper -PathType Leaf) {
  try {
    . $fpHelper
  } catch {
    $fingerprintHelperFailed = $true
  }
}

$toolName = ""
$argsObj = $null
if ($payload.PSObject.Properties['toolCall'] -and $null -ne $payload.toolCall) {
  if ($payload.toolCall.PSObject.Properties['name']) {
    $toolName = [string]$payload.toolCall.name
  }
  if ($payload.toolCall.PSObject.Properties['args']) {
    $argsObj = $payload.toolCall.args
  }
} elseif ($payload.PSObject.Properties['tool_name']) {
  $toolName = [string]$payload.tool_name
  if ($payload.PSObject.Properties['tool_input']) {
    $argsObj = $payload.tool_input
  }
}

$mcpServer = ""
$mcpTool = ""
$mcpArgs = $null
if ($toolName -eq 'call_mcp_tool' -and $null -ne $argsObj) {
  if ($argsObj.PSObject.Properties['ServerName']) {
    $mcpServer = (Unquote-ArgString $argsObj.ServerName).ToLowerInvariant()
  }
  if ($argsObj.PSObject.Properties['ToolName']) {
    $mcpTool = Unquote-ArgString $argsObj.ToolName
  }
  if ($argsObj.PSObject.Properties['Arguments']) {
    $mcpArgs = Parse-JsonIfString $argsObj.Arguments
  }
} elseif ($toolName -match '^mcp__([^_]+)__(.+)$') {
  $mcpServer = $Matches[1].ToLowerInvariant()
  $mcpTool = $Matches[2]
  $mcpArgs = $argsObj
}

$cmd = ""
if ($null -ne $argsObj) {
  foreach ($cmdProp in @('CommandLine', 'command', 'cmd')) {
    if ($argsObj.PSObject.Properties[$cmdProp]) {
      $cmd = Unquote-ArgString $argsObj.$cmdProp
      break
    }
  }
}

# 1. Shell safety rules and commit/push verify-stamp gate.
if (-not [string]::IsNullOrWhiteSpace($cmd)) {
  $gitCmdPrefix = '(?:^|[;&|]\s*)git(?:\s+(?:-[Cc]\s+(?:"[^"]+"|''[^'']+''|\S+)|--[a-z0-9-]+(?:=\S+)?|-[a-zA-Z]))*\s+'

  $blockedRules = @(
    @{ Pattern = "${gitCmdPrefix}push\b[^\r\n]*(\s--force(\s|$)|\s-f(\s|$)|\s--force-with-lease(\s|$))"; Reason = 'Blocked force-push to preserve pushed Git history.' },
    @{ Pattern = "${gitCmdPrefix}reset\s+--hard\b"; Reason = 'Blocked git reset --hard to prevent accidental data loss.' },
    @{ Pattern = '\.keytab\b'; Reason = 'Blocked direct shell access to Kerberos keytab files.' },
    @{ Pattern = '(?i)(Get-Content|type|cat|more|head|tail)\b[^\r\n]*(^|[\s"''\\/])\.env($|[\s"'']|\.(?!example($|[\s"''])))'; Reason = 'Blocked reading local .env secret files.' },
    @{ Pattern = "${gitCmdPrefix}push\b[^\r\n]*\s--no-verify(\s|$)"; Reason = 'Blocked git push --no-verify; pre-push guard must run.' },
    @{ Pattern = "${gitCmdPrefix}config\b[^\r\n]*core\.hooksPath"; Reason = 'Blocked changing core.hooksPath; ask the owner.' }
  )

  foreach ($rule in $blockedRules) {
    if ($cmd -match $rule.Pattern) {
      Write-GuardDecision $effProvider 'deny' $rule.Reason
    }
  }

  $skipStampCheck = ($payload.PSObject.Properties['skipVerifyStampCheck'] -and ($payload.skipVerifyStampCheck -eq $true))
  if ((-not $skipStampCheck) -and ($cmd -match "${gitCmdPrefix}(commit|push)\b")) {
    $verifyOk = $false
    $needsServer = Test-Path -LiteralPath (Join-Path $root "Cargo.toml")
    $needsClient = Test-Path -LiteralPath (Join-Path $root "client\PrintWork.sln")
    $isLocalWin = ($env:OS -eq 'Windows_NT') -and ($env:GITHUB_ACTIONS -ne 'true')

    if ($payload.PSObject.Properties['testVerifyFresh'] -and ($null -ne $payload.testVerifyFresh)) {
      $fpOk = [bool]$payload.testVerifyFresh
      $scopes = if ($payload.PSObject.Properties['testScopes']) { @($payload.testScopes | ForEach-Object { [string]$_ }) } else { @('All') }
      $skipUi = if ($payload.PSObject.Properties['testSkipUiSmoke']) { [bool]$payload.testSkipUiSmoke } else { $false }
      $scopeOk = ($scopes -contains 'All') -or (
        ($scopes -contains 'Repo') -and
        ((-not $needsClient) -or ($scopes -contains 'Client')) -and
        ((-not $needsServer) -or ($scopes -contains 'Server'))
      )
      $uiOk = (-not $isLocalWin) -or (-not $skipUi)
      $verifyOk = $fpOk -and $scopeOk -and $uiOk
    } else {
      $stampFile = Join-Path $root ".dev\runs\latest\verify-stamp.json"
      if ((Get-Command Get-PrintWorkVerifyFingerprint -ErrorAction SilentlyContinue) -and (Test-Path -LiteralPath $stampFile -PathType Leaf)) {
        try {
          $stampObj = Get-Content -LiteralPath $stampFile -Raw | ConvertFrom-Json
          $expectedFp = Get-PrintWorkVerifyFingerprint $root
          $scopes = if ($stampObj.PSObject.Properties['scopes']) { @($stampObj.scopes | ForEach-Object { [string]$_ }) } else { @() }
          $skipUi = if ($stampObj.PSObject.Properties['skipUiSmoke']) { [bool]$stampObj.skipUiSmoke } else { $true }
          $scopeOk = ($scopes -contains 'All') -or (
            ($scopes -contains 'Repo') -and
            ((-not $needsClient) -or ($scopes -contains 'Client')) -and
            ((-not $needsServer) -or ($scopes -contains 'Server'))
          )
          $uiOk = (-not $isLocalWin) -or (-not $skipUi)
          if (([string]$stampObj.status -eq 'PASS') -and
              ([string]$stampObj.verifyFingerprint -eq $expectedFp) -and
              $scopeOk -and $uiOk) {
            $verifyOk = $true
          }
        } catch {
          $verifyOk = $false
        }
      }
    }

    if (-not $verifyOk) {
      Write-GuardDecision $effProvider 'deny' "Blocked git commit/push: .dev/runs/latest/verify-stamp.json is missing, stale, or incomplete (requires full Repo+Server+Client + UI smoke pass). Run 'pwsh -File scripts/tooling/verify.ps1' first."
    }
  }
}

# 2. 0-token Graphify freshness check and concurrency-safe automatic AST rebuild before any Graphify query.
$executablePattern = '(?:"(?:[^"\r\n]*[/\\])?{0}"|''(?:[^''\r\n]*[/\\])?{0}''|(?:[^\s"'';&|]*[/\\])?{0})'
$graphifyExecutable = $executablePattern -f 'graphify(?:\.exe)?'
$pythonExecutable = $executablePattern -f 'python(?:[0-9.]+)?(?:\.exe)?'
$graphifyShellQuery = '(?:^|[;&|\r\n])\s*&?\s*(?:{0}|{1}\s+-m\s+graphify)\s+(?:query|path|explain)\b' -f $graphifyExecutable, $pythonExecutable
$isGraphifyQuery = ($mcpServer -eq 'graphify') -or ($cmd -match $graphifyShellQuery)

if ($fingerprintHelperFailed) {
  if ($isGraphifyQuery) {
    Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: the fingerprint helper could not be loaded.'
  }
  Write-GuardDecision $effProvider 'allow'
}

if ($isGraphifyQuery) {
  if ($payload.PSObject.Properties['testGraphifyCheck'] -and $null -ne $payload.testGraphifyCheck) {
    $tg = $payload.testGraphifyCheck
    if ([bool]$tg.stale -and (-not [bool]$tg.rebuildOk)) {
      Write-GuardDecision $effProvider 'deny' "Blocked stale Graphify query: 0-token AST rebuild ('graphify update . --force') failed."
    }
    Write-GuardDecision $effProvider 'allow'
  }

  $graphOut = Join-Path $root "graphify-out"
  $pyMarker = Join-Path $graphOut ".graphify_python"
  $graphJson = Join-Path $graphOut "graph.json"
  if (-not (Test-Path -LiteralPath $graphJson -PathType Leaf)) {
    Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: graph.json is missing. Initialize the local graph and retry.'
  }
  if (-not (Test-Path -LiteralPath $pyMarker -PathType Leaf)) {
    Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: the local Graphify Python marker is missing.'
  }
  try {
    $graphPy = ([System.IO.File]::ReadAllText($pyMarker)).Trim()
    if ([string]::IsNullOrWhiteSpace($graphPy) -or -not (Test-Path -LiteralPath $graphPy -PathType Leaf)) {
      Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: the local Graphify Python executable is unavailable.'
    }
    $lockFile = Join-Path $graphOut ".printwork-ast.lock"
    $lockHandle = $null
    for ($attempt = 0; $attempt -lt 20; $attempt++) {
      try {
        $lockHandle = [System.IO.File]::Open($lockFile, [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
        break
      } catch {
        Start-Sleep -Milliseconds 150
      }
    }
    if ($null -eq $lockHandle) {
      Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: could not acquire the local AST lock. Retry after the current refresh finishes.'
    }

    try {
      $head = (& git --literal-pathspecs -C $root rev-parse HEAD 2>$null | Out-String).Trim()
      if ($LASTEXITCODE -ne 0 -or $head -notmatch '^(?:[a-f0-9]{40}|[a-f0-9]{64})$') {
        Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: Git HEAD could not be verified.'
      }
      $codeFp = Get-PrintWorkCodeAstFingerprint $root
      if ($codeFp -notmatch '^[a-f0-9]{64}$') {
        Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: the AST source fingerprint could not be verified.'
      }
      $graphHash = (Get-FileHash -LiteralPath $graphJson -Algorithm SHA256).Hash
      $astStampFile = Join-Path $graphOut ".printwork-ast-stamp.json"
      $needsAstUpdate = $true
      $needsCommitSync = $true

      if (Test-Path -LiteralPath $astStampFile -PathType Leaf) {
        try {
          $astStamp = Get-Content -LiteralPath $astStampFile -Raw | ConvertFrom-Json
          if ([string]$astStamp.codeAstFingerprint -eq $codeFp -and
              $astStamp.PSObject.Properties['graphSha256'] -and [string]$astStamp.graphSha256 -eq $graphHash) {
            $needsAstUpdate = $false
          }
          if ((-not $needsAstUpdate) -and ([string]$astStamp.head -eq $head)) {
            $needsCommitSync = $false
          }
        } catch {
          $needsAstUpdate = $true
          $needsCommitSync = $true
        }
      }

      if (($needsAstUpdate -or $needsCommitSync) -and -not $RefreshGraphify) {
        # Give the worker its own streams so the hook host can finish reading
        # our reply while the worker still holds the AST lock.
        $start = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
        $start.WorkingDirectory = $root
        $windows = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
        $start.UseShellExecute = $windows
        if ($windows) {
          $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
        } else {
          $start.RedirectStandardInput = $true
          $start.RedirectStandardOutput = $true
          $start.RedirectStandardError = $true
        }
        foreach ($argument in @('-NoProfile', '-File', $PSCommandPath, '-Root', $root, '-Provider', $effProvider, '-RefreshGraphify')) {
          $start.ArgumentList.Add($argument)
        }
        $worker = [Diagnostics.Process]::Start($start)
        try {
          if (-not $windows) { $worker.StandardInput.Close() }
        } finally {
          $worker.Dispose()
        }
        Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: the local graph is stale. A background refresh was started. Retry when it finishes.'
      }

      if ($needsAstUpdate) {
        Push-Location -LiteralPath $root
        try {
          & $graphPy -m graphify update . --force *> $null
          if ($LASTEXITCODE -ne 0) {
            Write-GuardDecision $effProvider 'deny' "Blocked stale Graphify query: 0-token AST rebuild ('graphify update . --force') failed with exit code $LASTEXITCODE."
          }
        } finally {
          Pop-Location
        }
      }

      if ($needsAstUpdate -or $needsCommitSync) {
        $syncScript = @'
import hashlib, json, os, sys
from pathlib import Path
gp = Path(sys.argv[1])
head = sys.argv[2]
pid = sys.argv[3]
raw = gp.read_bytes()
data = json.loads(raw)
if data.get("built_at_commit") != head:
    data["built_at_commit"] = head
    tmp = gp.with_suffix(f".json.{pid}.pwtmp")
    raw = json.dumps(data, ensure_ascii=False).encode("utf-8")
    tmp.write_bytes(raw)
    os.replace(tmp, gp)
print(hashlib.sha256(raw).hexdigest())
'@
        $validatedGraphHash = ($syncScript | & $graphPy - $graphJson $head "$PID" 2>$null | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $validatedGraphHash -notmatch '^[a-f0-9]{64}$') {
            Write-GuardDecision $effProvider 'deny' "Blocked Graphify query: failed to synchronize built_at_commit metadata."
          }
        $currentHead = (& git --literal-pathspecs -C $root rev-parse HEAD 2>$null | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $currentHead -ne $head -or (Get-PrintWorkCodeAstFingerprint $root) -ne $codeFp) {
          Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: source or HEAD changed during the refresh. Retry.'
        }
        if ((Get-FileHash -LiteralPath $graphJson -Algorithm SHA256).Hash -ne $validatedGraphHash) {
          Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: graph.json changed during verification. Retry.'
        }
        $stampTmp = "${astStampFile}.$PID.tmp"
        $stampJson = @{
          head               = $head
          codeAstFingerprint = $codeFp
          graphSha256        = $validatedGraphHash
          updatedUtc         = [DateTime]::UtcNow.ToString("o")
        } | ConvertTo-Json -Compress
        [System.IO.File]::WriteAllText($stampTmp, $stampJson, (New-Object System.Text.UTF8Encoding($false)))
        if (Test-Path -LiteralPath $astStampFile -PathType Leaf) {
          [System.IO.File]::Replace($stampTmp, $astStampFile, [NullString]::Value)
        } else {
          [System.IO.File]::Move($stampTmp, $astStampFile)
        }
      }
    } finally {
      if ($null -ne $lockHandle) {
        $lockHandle.Dispose()
      }
    }
  } catch {
    Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: the local graph could not be verified or refreshed.'
  }
}

# 3. Extract target file paths for direct file edits and Serena symbol edits.
$isDirectEdit = $false
$isSerenaEdit = $false
$editTargets = New-Object 'System.Collections.Generic.List[string]'

if ($toolName -in @('edit_file', 'write_file', 'Edit', 'Write', 'MultiEdit')) {
  $isDirectEdit = $true
  if ($null -ne $argsObj) {
    foreach ($pProp in @('Path', 'TargetFile', 'file_path', 'path')) {
      if ($argsObj.PSObject.Properties[$pProp]) {
        $rel = Normalize-RepoRelPath ([string]$argsObj.$pProp) $root
        if ($rel) { $editTargets.Add($rel) }
      }
    }
  }
} elseif ($toolName -in @('apply_patch', 'ApplyPatch')) {
  $isDirectEdit = $true
  $patchText = ""
  if ($argsObj -is [string]) {
    $patchText = $argsObj
  } elseif ($null -ne $argsObj) {
    foreach ($patchProp in @('patch', 'input', 'diff', 'content')) {
      if ($argsObj.PSObject.Properties[$patchProp]) {
        $patchText = Unquote-ArgString $argsObj.$patchProp
        break
      }
    }
  }
  foreach ($m in [regex]::Matches($patchText, '(?m)^\*\*\*\s+(?:Update|Add|Delete)\s+File:\s+(.+?)\s*$')) {
    $rel = Normalize-RepoRelPath $m.Groups[1].Value $root
    if ($rel) { $editTargets.Add($rel) }
  }
} elseif ($mcpServer -eq 'serena' -and $mcpTool -in @('replace_in_files', 'replace_symbol_body', 'insert_after_symbol', 'insert_before_symbol', 'rename_symbol', 'safe_delete_symbol')) {
  $isSerenaEdit = $true
  $isDryRun = ($null -ne $mcpArgs) -and $mcpArgs.PSObject.Properties['dry_run'] -and ([bool]$mcpArgs.dry_run -eq $true)
  $serenaRel = ""
  if ($null -ne $mcpArgs) {
    foreach ($sProp in @('relative_path', 'RelativePath', 'path', 'Path')) {
      if ($mcpArgs.PSObject.Properties[$sProp]) {
        $serenaRel = Normalize-RepoRelPath ([string]$mcpArgs.$sProp) $root
        break
      }
    }
  }
  if ($mcpTool -eq 'replace_in_files' -and (-not $isDryRun)) {
    if ([string]::IsNullOrWhiteSpace($serenaRel) -or ($serenaRel -match '[\*\?]')) {
      Write-GuardDecision $effProvider 'deny' "Blocked unscoped Serena replace_in_files: specify a concrete file in relative_path (or set dry_run=true) so safety and Level 1 gates can verify the target."
    }
    $diskCandidate = Join-Path $root ($serenaRel.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
    if (Test-Path -LiteralPath $diskCandidate -PathType Container) {
      Write-GuardDecision $effProvider 'deny' "Blocked directory-scoped Serena replace_in_files on '$serenaRel': specify an exact file path in relative_path."
    }
  }
  if ((-not $isDryRun) -and $serenaRel) {
    $editTargets.Add($serenaRel)
  }
}

if ($editTargets.Count -gt 0) {
  $txPath = ""
  foreach ($txProp in @('transcriptPath', 'transcript_path')) {
    if ($payload.PSObject.Properties[$txProp] -and $null -ne $payload.$txProp) {
      $txPath = [string]$payload.$txProp
      break
    }
  }

  $usedGraphify = $false
  $usedSerena = $isSerenaEdit
  $graphifyErrored = $false
  $serenaErrored = $false
  $sessionProductEdits = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

  if (-not (Get-Command Read-PrintWorkNormalizedTranscript -ErrorAction SilentlyContinue)) {
    Write-GuardDecision $effProvider 'allow'
  }
  $normEntries = Read-PrintWorkNormalizedTranscript -TranscriptPath $txPath
  $lastMcpServerCalled = ""
  foreach ($rec in $normEntries) {
    if ([bool]$rec.IsError) {
      if ($lastMcpServerCalled -eq 'serena') { $serenaErrored = $true }
      elseif ($lastMcpServerCalled -eq 'graphify') { $graphifyErrored = $true }
    }
    foreach ($tc in @($rec.ToolCalls)) {
      if ($null -eq $tc -or -not $tc.Name) { continue }
      $tcName = [string]$tc.Name
      $tcArgs = $tc.Args
      $lastMcpServerCalled = ""

      if ($tcName -eq 'call_mcp_tool' -and $null -ne $tcArgs -and $tcArgs.PSObject.Properties['ServerName']) {
        $srv = (Unquote-ArgString $tcArgs.ServerName).ToLowerInvariant()
        $lastMcpServerCalled = $srv
        if ($srv -eq 'graphify') { $usedGraphify = $true }
        if ($srv -eq 'serena') {
          $usedSerena = $true
          $sTool = if ($tcArgs.PSObject.Properties['ToolName']) { Unquote-ArgString $tcArgs.ToolName } else { "" }
          if ($sTool -in @('replace_in_files', 'replace_symbol_body', 'insert_after_symbol', 'insert_before_symbol', 'rename_symbol', 'safe_delete_symbol') -and $tcArgs.PSObject.Properties['Arguments']) {
            $sArgObj = Parse-JsonIfString $tcArgs.Arguments
            if ($null -ne $sArgObj -and $sArgObj.PSObject.Properties['relative_path']) {
              $er = Normalize-RepoRelPath ([string]$sArgObj.relative_path) $root
              if ($er -match '^(server/(src|tests|migrations)|crates/|client/(src|tests)/)') {
                [void]$sessionProductEdits.Add($er)
              }
            }
          }
        }
      } elseif ($tcName -match '^mcp__graphify__') {
        $lastMcpServerCalled = 'graphify'
        $usedGraphify = $true
      } elseif ($tcName -match '^mcp__serena__(.+)$') {
        $lastMcpServerCalled = 'serena'
        $usedSerena = $true
        $sTool = $Matches[1]
        if ($sTool -in @('replace_in_files', 'replace_symbol_body', 'insert_after_symbol', 'insert_before_symbol', 'rename_symbol', 'safe_delete_symbol') -and $null -ne $tcArgs) {
          foreach ($sp in @('relative_path', 'RelativePath', 'path')) {
            if ($tcArgs.PSObject.Properties[$sp]) {
              $er = Normalize-RepoRelPath ([string]$tcArgs.$sp) $root
              if ($er -match '^(server/(src|tests|migrations)|crates/|client/(src|tests)/)') {
                [void]$sessionProductEdits.Add($er)
              }
            }
          }
        }
      } elseif ($tcName -in @('edit_file', 'write_file', 'Edit', 'Write', 'MultiEdit') -and $null -ne $tcArgs) {
        foreach ($ep in @('Path', 'TargetFile', 'file_path', 'path')) {
          if ($tcArgs.PSObject.Properties[$ep]) {
            $er = Normalize-RepoRelPath ([string]$tcArgs.$ep) $root
            if ($er -match '^(server/(src|tests|migrations)|crates/|client/(src|tests)/)') {
              [void]$sessionProductEdits.Add($er)
            }
          }
        }
      } elseif ($tcName -in @('apply_patch', 'ApplyPatch') -and $null -ne $tcArgs) {
        $pt = if ($tcArgs -is [string]) { $tcArgs } elseif ($tcArgs.PSObject.Properties['patch']) { [string]$tcArgs.patch } else { "" }
        foreach ($pm in [regex]::Matches($pt, '(?m)^\*\*\*\s+(?:Update|Add|Delete)\s+File:\s+(.+?)\s*$')) {
          $er = Normalize-RepoRelPath $pm.Groups[1].Value $root
          if ($er -match '^(server/(src|tests|migrations)|crates/|client/(src|tests)/)') {
            [void]$sessionProductEdits.Add($er)
          }
        }
      }
    }
  }

  # 3a. Graphify + Serena survey enforcement before editing Rust (.rs) or C# (.cs) product/test code.
  $codeSurveyTargets = @($editTargets | Where-Object {
    ($_ -match '^(server/(src|tests)|crates|client/(src|tests))/.*\.(rs|cs)$') -and
    ($_ -notmatch '\.Designer\.cs$') -and
    ($_ -notmatch '(^|/)\.dev/')
  })

  if ($codeSurveyTargets.Count -gt 0 -and ($env:GITHUB_ACTIONS -ne 'true')) {
    $hasLocalGraphify = (Test-Path -LiteralPath (Join-Path $root 'graphify-out\graph.json') -PathType Leaf) -and
                        (Test-Path -LiteralPath (Join-Path $root 'graphify-out\.graphify_python') -PathType Leaf)
    $hasLocalSerena = Test-Path -LiteralPath (Join-Path $root '.serena\project.yml') -PathType Leaf
    $hasTranscript = (-not [string]::IsNullOrWhiteSpace($txPath)) -and (Test-Path -LiteralPath $txPath -PathType Leaf)

    if ($payload.PSObject.Properties['testMcpSurvey'] -and $null -ne $payload.testMcpSurvey) {
      $ms = $payload.testMcpSurvey
      $hasTranscript = $true
      $hasLocalGraphify = [bool]$ms.localGraphify
      $hasLocalSerena = [bool]$ms.localSerena
      $usedGraphify = [bool]$ms.usedGraphify
      $usedSerena = $isSerenaEdit -or [bool]$ms.usedSerena
      $graphifyErrored = if ($ms.PSObject.Properties['graphifyErrored']) { [bool]$ms.graphifyErrored } else { $false }
      $serenaErrored = if ($ms.PSObject.Properties['serenaErrored']) { [bool]$ms.serenaErrored } else { $false }
    }

    if ($hasTranscript) {
      $sampleTarget = $codeSurveyTargets[0]
      if ($hasLocalGraphify -and (-not $graphifyErrored) -and (-not $usedGraphify)) {
        Write-GuardDecision $effProvider 'deny' "Blocked Rust/C# edit on '$sampleTarget': survey architecture/blast radius with Graphify MCP first (e.g., query_graph, get_neighbors, or graph_stats)."
      }
      if ($isDirectEdit -and $hasLocalSerena -and (-not $serenaErrored) -and (-not $usedSerena)) {
        Write-GuardDecision $effProvider 'deny' "Blocked direct Rust/C# edit on '$sampleTarget': inspect symbols with Serena MCP first (e.g., get_symbols_overview, find_symbol, find_referencing_symbols) or use Serena symbol edit tools."
      }
    }
  }

  # 3b. Level 1 / Sensitive-Zone enforcement (requires active working checkpoint with Notion/owner_direct + approved SITEMAP spec + approval).
  $checkRoot = $root
  $sessionAgent = ""
  if ($payload.PSObject.Properties['testLevel1Gate'] -and $null -ne $payload.testLevel1Gate) {
    $lg = $payload.testLevel1Gate
    if ($lg.PSObject.Properties['root'] -and $lg.root) {
      $checkRoot = (Resolve-Path -LiteralPath ([string]$lg.root)).Path
    }
    if ($lg.PSObject.Properties['agent'] -and $lg.agent) {
      $sessionAgent = [string]$lg.agent
    }
  } else {
    $sessId = ""
    foreach ($sField in @('conversationId', 'session_id')) {
      if ($payload.PSObject.Properties[$sField] -and $payload.$sField) {
        $sessId = [string]$payload.$sField
        break
      }
    }
    if ($sessId) {
      $provPrefix = if ($effProvider -eq 'gemini') { 'gemini' } elseif ($Provider -eq 'claude') { 'claude' } else { 'codex' }
      $sessionAgent = "${provPrefix}:${sessId}"
    }
  }

  $touchedZones = New-Object 'System.Collections.Generic.List[string]'
  $requiredCpTargets = New-Object 'System.Collections.Generic.List[string]'
  foreach ($et in $editTargets) {
    $relNorm = Normalize-RepoRelPath $et $checkRoot
    $isProd = $relNorm -match '^(server/(src|tests|migrations)|crates/|client/(src|tests)/)'
    if ($isProd) {
      [void]$sessionProductEdits.Add($relNorm)
    }
    $zone = Get-PrintWorkSensitiveZone $relNorm
    if ($zone) {
      if (-not $touchedZones.Contains($zone)) { $touchedZones.Add($zone) }
      if (-not $requiredCpTargets.Contains($relNorm)) { $requiredCpTargets.Add($relNorm) }
    } elseif ($isProd) {
      if (-not $requiredCpTargets.Contains($relNorm)) { $requiredCpTargets.Add($relNorm) }
    }
  }

  $requiresLevel1 = ($touchedZones.Count -gt 0) -or ($sessionProductEdits.Count -ge 4)
  if ($requiresLevel1 -and ($env:GITHUB_ACTIONS -ne 'true')) {
    $handoffDir = Join-Path $checkRoot ".dev\handoff"
    $approvedSpecs = Get-PrintWorkApprovedSpecs $checkRoot
    $hasSitemap = Test-Path -LiteralPath (Join-Path $checkRoot "docs\designs\SITEMAP.md") -PathType Leaf
    $validCheckpoint = $false

    if (Test-Path -LiteralPath $handoffDir -PathType Container) {
      foreach ($taskDir in (Get-ChildItem -LiteralPath $handoffDir -Directory)) {
        $cpFile = Join-Path $taskDir.FullName "checkpoint.json"
        if (-not (Test-Path -LiteralPath $cpFile -PathType Leaf)) { continue }
        try {
          $cp = Get-Content -LiteralPath $cpFile -Raw | ConvertFrom-Json
        } catch {
          continue
        }
        if ([string]$cp.state -cne 'working') { continue }
        if ($sessionAgent -and ([string]$cp.agent -cne $sessionAgent)) { continue }

        $ts = if ($cp.PSObject.Properties['task_source'] -and $cp.task_source) { [string]$cp.task_source } else { "" }
        $ds = if ($cp.PSObject.Properties['design_spec'] -and $cp.design_spec) { ([string]$cp.design_spec).Replace('\', '/').Trim() } else { "" }
        $ap = if ($cp.PSObject.Properties['approval'] -and $cp.approval) { ([string]$cp.approval).Trim() } else { "" }

        if ($ts -cnotmatch '^(notion:[A-Za-z0-9-]{8,64}:doing:[A-Za-z0-9._@-]{2,64}|owner_direct(:[^\r\n]{1,200})?)$') { continue }
        if (-not $ds) { continue }
        if ($hasSitemap -and (-not $approvedSpecs.Contains($ds))) { continue }
        if ($ap.Length -lt 8) { continue }

        $cpPaths = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
        foreach ($p in @($cp.paths)) { [void]$cpPaths.Add((Normalize-RepoRelPath ([string]$p) $checkRoot)) }

        $coversRequired = $true
        foreach ($rt in $requiredCpTargets) {
          if (-not $cpPaths.Contains($rt)) {
            $coversRequired = $false
            break
          }
        }
        if (-not $coversRequired) { continue }

        $validCheckpoint = $true
        break
      }
    }

    if (-not $validCheckpoint) {
      $zoneDesc = if ($touchedZones.Count -gt 0) { "sensitive zone(s) [$($touchedZones -join ', ')]" } else { "Level 1 scope (>= 4 product files)" }
      Write-GuardDecision $effProvider 'deny' "Blocked edit on ${zoneDesc}: Level 1 tasks require owner approval, an approved design_spec in docs/designs/SITEMAP.md (or docs/domain.md), task_source ('notion:<id>:doing:<assignee>' or 'owner_direct'), and an active working checkpoint saved via 'pwsh -File scripts/tooling/handoff.ps1 Save' listing the target file(s)."
    }
  }
}

Write-GuardDecision $effProvider 'allow'
