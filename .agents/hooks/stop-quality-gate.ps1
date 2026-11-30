[CmdletBinding()]
param(
  [ValidateSet('auto', 'gemini', 'codex', 'claude')]
  [string]$Provider = 'auto',
  [string]$Root = (Join-Path $PSScriptRoot "..\..")
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Resolve-EffectiveProvider([object]$payloadObj, [string]$requested) {
  if ($requested -ne 'auto') {
    return $requested
  }
  if ($null -ne $payloadObj -and ($payloadObj.PSObject.Properties['session_id'] -or $payloadObj.PSObject.Properties['stop_hook_active'])) {
    return 'codex'
  }
  return 'gemini'
}

function Allow-Stop([string]$effProvider = 'gemini') {
  if ($effProvider -eq 'gemini') {
    Write-Output '{"decision":"allow"}'
  } else {
    Write-Output '{}'
  }
  exit 0
}

function Block-Stop([string]$effProvider, [string]$reason) {
  $decisionKey = if ($effProvider -eq 'gemini') { 'continue' } else { 'block' }
  $resp = @{
    decision = $decisionKey
    reason   = $reason
  } | ConvertTo-Json -Compress
  Write-Output $resp
  exit 0
}

function Normalize-ArgString([object]$rawVal) {
  if ($null -eq $rawVal) {
    return ""
  }
  $s = [string]$rawVal
  if ($s.Length -ge 2 -and $s.StartsWith('"') -and $s.EndsWith('"')) {
    try {
      $unquoted = $s | ConvertFrom-Json
      if ($null -ne $unquoted) {
        $s = [string]$unquoted
      }
    } catch {
      $s = $s.Trim('"')
    }
  }
  return $s.Replace('\', '/')
}

function Normalize-RepoPath([string]$rawPath, [string]$repoRoot) {
  if ([string]::IsNullOrWhiteSpace($rawPath)) {
    return ""
  }
  if (Get-Command Resolve-PrintWorkRepoRelPath -ErrorAction SilentlyContinue) {
    return (Resolve-PrintWorkRepoRelPath -RawPath $rawPath -RepoRoot $repoRoot).ToLowerInvariant()
  }
  return (($rawPath.Replace('\', '/').Trim() -replace '/+', '/').ToLowerInvariant())
}

$stdinReader = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), [System.Text.Encoding]::UTF8)
$raw = $stdinReader.ReadToEnd()
if ([string]::IsNullOrWhiteSpace($raw)) {
  Allow-Stop (Resolve-EffectiveProvider $null $Provider)
}

try {
  $payload = $raw | ConvertFrom-Json
} catch {
  Allow-Stop (Resolve-EffectiveProvider $null $Provider)
}

$effProvider = Resolve-EffectiveProvider $payload $Provider

if ($effProvider -eq 'gemini') {
  $termReason = if ($payload.PSObject.Properties['terminationReason']) { [string]$payload.terminationReason } else { "" }
  if ($termReason -ne 'NO_TOOL_CALL') {
    Allow-Stop $effProvider
  }
  if ($payload.PSObject.Properties['fullyIdle'] -and ($payload.fullyIdle -eq $false)) {
    Allow-Stop $effProvider
  }
  if ($payload.PSObject.Properties['executionNum'] -and $null -ne $payload.executionNum) {
    $parsedExec = 0
    if ([int]::TryParse([string]$payload.executionNum, [ref]$parsedExec) -and $parsedExec -ge 3) {
      Allow-Stop $effProvider
    }
  } elseif ($payload.PSObject.Properties['continuationActive'] -and ($payload.continuationActive -eq $true)) {
    Allow-Stop $effProvider
  }
} else {
  if ($payload.PSObject.Properties['stop_hook_active'] -and ($payload.stop_hook_active -eq $true)) {
    Allow-Stop $effProvider
  }
}

$root = (Resolve-Path -LiteralPath $Root).Path
try {
  . (Join-Path $root "scripts\tooling\compute-fingerprints.ps1")
} catch {
  Allow-Stop $effProvider
}

$editedSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
$productEditedSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
$rustOrCsEdited = $false
$clientEdited = $false
$serverEdited = $false
$desktopUiEdited = $false
$deployerUiEdited = $false
$readPngAfterLastUiEdit = $false
$readDeployerPngAfterLastUiEdit = $false
$uiSkillLoaded = $false
$invokedReview = $false
$usedGraphify = $false
$usedSerena = $false
$graphifyErrored = $false
$serenaErrored = $false
$hasLocalGraphify = (Test-Path -LiteralPath (Join-Path $root 'graphify-out\graph.json') -PathType Leaf) -and
                    (Test-Path -LiteralPath (Join-Path $root 'graphify-out\.graphify_python') -PathType Leaf)
$hasLocalSerena = Test-Path -LiteralPath (Join-Path $root '.serena\project.yml') -PathType Leaf
$stampFresh = $true
$deployerStampFresh = $true
$verifyFresh = $true
$lastUserText = ""
$lastAssistantMessage = if ($payload.PSObject.Properties['last_assistant_message'] -and $null -ne $payload.last_assistant_message) {
  [string]$payload.last_assistant_message
} else { "" }

function Register-EditedRepoTarget([string]$norm) {
  if ([string]::IsNullOrWhiteSpace($norm)) { return }
  $isWatchedPath = (($norm -match '^(client/src|client/tests|server/src|server/tests|server/migrations|crates|scripts/tooling|\.agents/hooks|\.githooks|installer|deploy|\.github/workflows)/') -or
                    ($norm -match '^(cargo\.toml|cargo\.lock|client/directory\.build\.props|client/printwork\.sln|\.agents/hooks\.json|\.codex/hooks\.json|\.claude/settings\.json)$')) -and
                   ($norm -notmatch '(^|/)\.dev/')
  if (-not $isWatchedPath) { return }

  [void]$script:editedSet.Add($norm)
  if (($norm -match '^(client/src|client/tests|server/src|server/tests|server/migrations|crates)/') -or
      ($norm -match '^(cargo\.toml|cargo\.lock|client/directory\.build\.props|client/printwork\.sln)$')) {
    [void]$script:productEditedSet.Add($norm)
    $script:invokedReview = $false
  }
  if (($norm -match '^(client/src|client/tests|server/src|server/tests|crates)/.*\.(rs|cs)$') -and ($norm -notmatch '\.designer\.cs$')) {
    $script:rustOrCsEdited = $true
  }
  if (($norm -match '^(client/src|client/tests)/') -or
      ($norm -match '^client/(directory\.build\.props|printwork\.sln)$')) {
    $script:clientEdited = $true
  }
  if (($norm -match '^(server/(src|tests|migrations)|crates)/') -or ($norm -match '^cargo\.(toml|lock)$')) {
    $script:serverEdited = $true
  }
  if ($norm -match '^client/src/printwork\.desktop/.*\.(xaml|cs|resx|manifest)$') {
    $script:desktopUiEdited = $true
    $script:readPngAfterLastUiEdit = $false
  }
  if ($norm -match '^client/src/printwork\.deployer/.*\.(xaml|cs|resx|csproj|manifest)$') {
    $script:deployerUiEdited = $true
    $script:readDeployerPngAfterLastUiEdit = $false
  }
}

if ($payload.PSObject.Properties['testOverride'] -and $null -ne $payload.testOverride) {
  $ov = $payload.testOverride
  if ($ov.PSObject.Properties['editedPaths']) {
    foreach ($p in @($ov.editedPaths)) {
      Register-EditedRepoTarget (Normalize-RepoPath (Normalize-ArgString $p) $root)
    }
  }
  $verifyFresh = if ($ov.PSObject.Properties['verifyFresh']) { [bool]$ov.verifyFresh } else { $false }
  $stampFresh = if ($ov.PSObject.Properties['stampFresh']) { [bool]$ov.stampFresh } else { $false }
  $deployerStampFresh = if ($ov.PSObject.Properties['deployerStampFresh']) { [bool]$ov.deployerStampFresh } else { $false }
  $uiSkillLoaded = if ($ov.PSObject.Properties['uiSkillLoaded']) { [bool]$ov.uiSkillLoaded } else { $false }
  $readPngAfterLastUiEdit = if ($ov.PSObject.Properties['readPngAfterLastUiEdit']) { [bool]$ov.readPngAfterLastUiEdit } else { $false }
  $readDeployerPngAfterLastUiEdit = if ($ov.PSObject.Properties['readDeployerPngAfterLastUiEdit']) { [bool]$ov.readDeployerPngAfterLastUiEdit } else { $false }
  $invokedReview = if ($ov.PSObject.Properties['invokedReview']) { [bool]$ov.invokedReview } else { $false }
  $hasLocalGraphify = if ($ov.PSObject.Properties['localGraphify']) { [bool]$ov.localGraphify } else { $true }
  $hasLocalSerena = if ($ov.PSObject.Properties['localSerena']) { [bool]$ov.localSerena } else { $true }
  $usedGraphify = if ($ov.PSObject.Properties['usedGraphify']) { [bool]$ov.usedGraphify } else { $true }
  $usedSerena = if ($ov.PSObject.Properties['usedSerena']) { [bool]$ov.usedSerena } else { $true }
  if ($ov.PSObject.Properties['assistantMessage'] -and $null -ne $ov.assistantMessage) {
    $lastAssistantMessage = [string]$ov.assistantMessage
  }
  if ($ov.PSObject.Properties['userMessage'] -and $null -ne $ov.userMessage) {
    $lastUserText = [string]$ov.userMessage
  }
} else {
  $transcriptPath = ""
  foreach ($tpProp in @('transcriptPath', 'transcript_path')) {
    if ($payload.PSObject.Properties[$tpProp] -and $null -ne $payload.$tpProp) {
      $transcriptPath = [string]$payload.$tpProp
      break
    }
  }
  if ([string]::IsNullOrWhiteSpace($transcriptPath) -or (-not (Test-Path -LiteralPath $transcriptPath -PathType Leaf))) {
    if ([string]::IsNullOrWhiteSpace($lastAssistantMessage)) {
      Allow-Stop $effProvider
    }
  } else {
    $entries = Read-PrintWorkNormalizedTranscript -TranscriptPath $transcriptPath
    $lastUserIdx = -1
    for ($i = 0; $i -lt $entries.Count; $i++) {
      if ([string]$entries[$i].Role -eq 'user') {
        $lastUserIdx = $i
        $lastUserText = [string]$entries[$i].Text
      }
    }

    # Scan full history slice for loaded UI design/audit skills and session-wide Graphify/Serena usage/errors.
    $lastMcpServer = ""
    foreach ($entry in $entries) {
      if ([bool]$entry.IsError) {
        if ($lastMcpServer -eq 'serena') { $serenaErrored = $true }
        elseif ($lastMcpServer -eq 'graphify') { $graphifyErrored = $true }
      }
      foreach ($tc in @($entry.ToolCalls)) {
        if ($null -eq $tc -or -not $tc.Name) { continue }
        $tName = [string]$tc.Name
        $tArgs = $tc.Args
        $lastMcpServer = ""
        if ($tName -in @('read_file', 'Read') -and $null -ne $tArgs) {
          foreach ($rpProp in @('Path', 'file_path', 'path')) {
            if ($tArgs.PSObject.Properties[$rpProp]) {
              $readPath = Normalize-ArgString $tArgs.$rpProp
              if ($readPath -match '(impeccable|ui-ux-pro-max)/.*\.md$' -or $readPath -match '(^|/)PRODUCT\.md$') {
                $uiSkillLoaded = $true
              }
            }
          }
        } elseif ($tName -eq 'call_mcp_tool' -and $null -ne $tArgs -and $tArgs.PSObject.Properties['ServerName']) {
          $srv = (Normalize-ArgString $tArgs.ServerName).ToLowerInvariant()
          $lastMcpServer = $srv
          if ($srv -eq 'graphify') { $usedGraphify = $true }
          if ($srv -eq 'serena') { $usedSerena = $true }
        } elseif ($tName -match '^mcp__graphify__') {
          $lastMcpServer = 'graphify'
          $usedGraphify = $true
        } elseif ($tName -match '^mcp__serena__') {
          $lastMcpServer = 'serena'
          $usedSerena = $true
        }
      }
    }

    # Scan current turn (after last user prompt) for edits, PNG inspections, reviews, and final response text.
    for ($idx = $lastUserIdx + 1; $idx -lt $entries.Count; $idx++) {
      $entry = $entries[$idx]
      if ([string]$entry.Role -ne 'assistant') { continue }
      $hasCalls = @($entry.ToolCalls).Count -gt 0
      if ((-not $hasCalls) -and (-not [string]::IsNullOrWhiteSpace([string]$entry.Text))) {
        $lastAssistantMessage = [string]$entry.Text
      }
      foreach ($tc in @($entry.ToolCalls)) {
        if ($null -eq $tc -or -not $tc.Name) { continue }
        $toolName = [string]$tc.Name
        $toolArgs = $tc.Args
        if ($null -eq $toolArgs) { continue }

        if ($toolName -eq 'call_mcp_tool') {
          $mcpTool = if ($toolArgs.PSObject.Properties['ToolName']) { Normalize-ArgString $toolArgs.ToolName } else { "" }
          $mcpArgsRaw = if ($toolArgs.PSObject.Properties['Arguments']) { $toolArgs.Arguments } else { $null }
          $mcpArgs = $mcpArgsRaw
          if ($mcpArgsRaw -is [string]) {
            $unq = Normalize-ArgString $mcpArgsRaw
            try { $mcpArgs = $unq | ConvertFrom-Json } catch { $mcpArgs = $null }
          }
          if ($mcpTool -in @('replace_in_files', 'replace_symbol_body', 'insert_after_symbol', 'insert_before_symbol', 'rename_symbol', 'safe_delete_symbol') -and $null -ne $mcpArgs) {
            $toolName = $mcpTool
            $toolArgs = $mcpArgs
            $usedSerena = $true
          }
        } elseif ($toolName -match '^mcp__serena__(.+)$') {
          $sTool = $Matches[1]
          if ($sTool -in @('replace_in_files', 'replace_symbol_body', 'insert_after_symbol', 'insert_before_symbol', 'rename_symbol', 'safe_delete_symbol')) {
            $toolName = $sTool
            $usedSerena = $true
          }
        }

        if ($toolName -in @('edit_file', 'write_file', 'Edit', 'Write', 'MultiEdit', 'replace_in_files', 'replace_symbol_body', 'insert_after_symbol', 'insert_before_symbol', 'rename_symbol', 'safe_delete_symbol')) {
          foreach ($prop in @('Path', 'TargetFile', 'RelativePath', 'relative_path', 'file_path', 'path')) {
            if ($toolArgs.PSObject.Properties[$prop]) {
              Register-EditedRepoTarget (Normalize-RepoPath (Normalize-ArgString $toolArgs.$prop) $root)
              break
            }
          }
        } elseif ($toolName -in @('apply_patch', 'ApplyPatch')) {
          $pt = if ($toolArgs -is [string]) { $toolArgs } elseif ($toolArgs.PSObject.Properties['patch']) { Normalize-ArgString $toolArgs.patch } else { "" }
          foreach ($pm in [regex]::Matches($pt, '(?m)^\*\*\*\s+(?:Update|Add|Delete)\s+File:\s+(.+?)\s*$')) {
            Register-EditedRepoTarget (Normalize-RepoPath $pm.Groups[1].Value $root)
          }
        } elseif ($toolName -in @('read_file', 'Read', 'view_image')) {
          foreach ($rpProp in @('Path', 'file_path', 'path')) {
            if ($toolArgs.PSObject.Properties[$rpProp]) {
              $readPath = Normalize-ArgString $toolArgs.$rpProp
              if ($readPath -match '(^|/)(screenshots|\.dev/runs)/(?:.*/)?deployer-[^/]+\.png$') {
                $readDeployerPngAfterLastUiEdit = $true
              } elseif ($readPath -match '(^|/)(screenshots|\.dev/runs)/.*\.png$') {
                $readPngAfterLastUiEdit = $true
              }
              if ($readPath -match '(code-review-and-quality|ponytail-review|ponytail-audit)/SKILL\.md$') {
                $invokedReview = $true
              }
            }
          }
        } elseif ($toolName -in @('invoke_subagent', 'Agent', 'Task', 'spawn_agent', 'collaboration.spawn_agent')) {
          foreach ($stProp in @('TypeName', 'subagent_type', 'agent_type', 'name')) {
            if ($toolArgs.PSObject.Properties[$stProp]) {
              $subType = Normalize-ArgString $toolArgs.$stProp
              if ($subType -match 'code-reviewer|test-engineer|security-auditor|ponytail-review') {
                $invokedReview = $true
              }
            }
          }
        }
      }
    }

    $bypassStamps = $payload.PSObject.Properties['testBypassDiskStamps'] -and ($payload.testBypassDiskStamps -eq $true)
    if ($editedSet.Count -gt 0 -and (-not $bypassStamps)) {
      $verifyFresh = $false
      $verifyStampFile = Join-Path $root ".dev\runs\latest\verify-stamp.json"
      if (Test-Path -LiteralPath $verifyStampFile -PathType Leaf) {
        try {
          $vStamp = Get-Content -LiteralPath $verifyStampFile -Raw | ConvertFrom-Json
          $expectedVerifyFp = Get-PrintWorkVerifyFingerprint $root
          $scopes = if ($vStamp.PSObject.Properties['scopes']) { @($vStamp.scopes | ForEach-Object { [string]$_ }) } else { @() }
          $hasRepo = ($scopes -contains 'All') -or ($scopes -contains 'Repo')
          $hasClient = (-not $clientEdited) -or ($scopes -contains 'All') -or ($scopes -contains 'Client')
          $hasServer = (-not $serverEdited) -or ($scopes -contains 'All') -or ($scopes -contains 'Server')
          $uiSmokeOk = (-not $clientEdited) -or ($env:OS -ne 'Windows_NT') -or ($env:GITHUB_ACTIONS -eq 'true') -or (-not [bool]$vStamp.skipUiSmoke)
          if (([string]$vStamp.status -eq 'PASS') -and
              ([string]$vStamp.verifyFingerprint -eq $expectedVerifyFp) -and
              $hasRepo -and $hasClient -and $hasServer -and $uiSmokeOk) {
            $verifyFresh = $true
          }
        } catch {
          $verifyFresh = $false
        }
      }
    }

    if ($desktopUiEdited -and (-not $bypassStamps)) {
      $stampFresh = $false
      $stampFile = Join-Path $root ".dev\runs\latest\ui-smoke-stamp.json"
      if (Test-Path -LiteralPath $stampFile -PathType Leaf) {
        try {
          $stampObj = Get-Content -LiteralPath $stampFile -Raw | ConvertFrom-Json
          $expectedFp = Get-PrintWorkDesktopFingerprint $root
          if (([string]$stampObj.status -eq 'PASS') -and ([string]$stampObj.desktopFingerprint -eq $expectedFp)) {
            $stampFresh = $true
          }
        } catch {
          $stampFresh = $false
        }
      }
    }
    if ($deployerUiEdited -and (-not $bypassStamps)) {
      $deployerStampFresh = $false
      $deployerStampFile = Join-Path $root ".dev\runs\latest\deployer-ui-smoke-stamp.json"
      if (Test-Path -LiteralPath $deployerStampFile -PathType Leaf) {
        try {
          $deployerStamp = Get-Content -LiteralPath $deployerStampFile -Raw | ConvertFrom-Json
          $deployerStampFresh = ([string]$deployerStamp.status -eq 'PASS') -and
            ([string]$deployerStamp.deployerFingerprint -eq (Get-PrintWorkDeployerFingerprint $root)) -and
            ([int]$deployerStamp.screenshotCount -eq 16)
        } catch {
          $deployerStampFresh = $false
        }
      }
    }
  }
}

$reasons = @()

# Communication hygiene gates (apply to every turn when assistant text is available).
if (-not [string]::IsNullOrWhiteSpace($lastAssistantMessage)) {
  $emojiRegex = [regex]'[\uD83C-\uDBFF][\uDC00-\uDFFF]|[\u2600-\u26FF\u2700-\u27BF]'
  if ($emojiRegex.IsMatch($lastAssistantMessage)) {
    $reasons += "Final response contains forbidden emoji characters; rewrite concisely without emoji."
  }
  $normUserText = if (-not [string]::IsNullOrWhiteSpace($lastUserText)) {
    ($lastUserText.Normalize([System.Text.NormalizationForm]::FormD) -replace '\p{Mn}', '' -replace '[\u0110\u0111]', 'd')
  } else { "" }
  $userAskedRaw = (-not [string]::IsNullOrWhiteSpace($normUserText)) -and ($normUserText -match '(?i)\b(raw|full log|toan bo|in het|chi tiet log)\b')
  if (-not $userAskedRaw) {
    foreach ($blockMatch in [regex]::Matches($lastAssistantMessage, '(?ms)^```[^\r\n]*\r?\n(.*?)^```')) {
      $blockLines = @($blockMatch.Groups[1].Value -split "\r?\n").Count
      if ($blockLines -gt 45) {
        $reasons += "Final response dumps a fenced block exceeding 45 lines ($blockLines lines); summarize risks and link to files/artifacts instead of dumping raw logs."
        break
      }
    }
  }
  if ($editedSet.Count -gt 0 -and (-not $userAskedRaw) -and $lastAssistantMessage.Length -gt 3200) {
    $reasons += "Final completion report exceeds 3200 characters ($($lastAssistantMessage.Length) chars); compress to i-have-adhd style (status up front, <= 5 steps, 1 quick action < 2 min)."
  }
}

if ($editedSet.Count -gt 0) {
  if (-not $verifyFresh) {
    $reasons += "Code or tooling changed without a matching .dev/runs/latest/verify-stamp.json; run 'pwsh -File scripts/tooling/verify.ps1 -Scope Repo,Client' (or full verify.ps1)."
  }
  if ($desktopUiEdited -and (-not $stampFresh)) {
    $reasons += "Desktop UI changed without a matching .dev/runs/latest/ui-smoke-stamp.json; run 'pwsh -File scripts/tooling/verify.ps1 -Scope Repo,Client'."
  }
  if ($desktopUiEdited -and (-not $uiSkillLoaded)) {
    $reasons += "Desktop UI changed without loading the UI audit skill; read '.agents/skills/impeccable/SKILL.md' and '.agents/skills/impeccable/reference/audit.native.md' before auditing screenshots."
  }
  if ($desktopUiEdited -and (-not $readPngAfterLastUiEdit)) {
    $reasons += "Desktop UI changed without inspecting rendered PNG screenshots after the last UI edit; call read_file on the rendered screenshots in .dev/runs/latest/screenshots/ and audit UI/UX."
  }
  if ($deployerUiEdited -and (-not $deployerStampFresh)) {
    $reasons += "Deployer UI changed without a matching .dev/runs/latest/deployer-ui-smoke-stamp.json; run 'pwsh -File scripts/tooling/verify.ps1 -Scope Repo,Client'."
  }
  if ($deployerUiEdited -and (-not $uiSkillLoaded)) {
    $reasons += "Deployer UI changed without loading the UI audit skill."
  }
  if ($deployerUiEdited -and (-not $readDeployerPngAfterLastUiEdit)) {
    $reasons += "Deployer UI changed without inspecting Deployer PNG screenshots after the last Deployer UI edit."
  }
  if ($productEditedSet.Count -ge 1 -and (-not $invokedReview)) {
    $reasons += "Product or test code was modified without an independent review/QA check; invoke code-reviewer/test-engineer/security-auditor (or run code-review-and-quality / ponytail-review) before finishing."
  }
  if ($rustOrCsEdited -and ($env:GITHUB_ACTIONS -ne 'true')) {
    if ($hasLocalGraphify -and (-not $graphifyErrored) -and (-not $usedGraphify)) {
      $reasons += "Rust/C# code was modified without querying Graphify MCP for architecture/blast radius."
    }
    if ($hasLocalSerena -and (-not $serenaErrored) -and (-not $usedSerena)) {
      $reasons += "Rust/C# code was modified without inspecting or editing symbols via Serena MCP."
    }
  }
}

if ($reasons.Count -gt 0) {
  Block-Stop $effProvider ("PYRAMID OF TRUST GATE: " + ($reasons -join " "))
}

Allow-Stop $effProvider
