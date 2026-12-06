[CmdletBinding()]
param(
  [ValidateSet('auto', 'gemini', 'codex', 'claude')]
  [string]$Provider = 'auto',
  [string]$Root = (Join-Path $PSScriptRoot "..\.."),
  [switch]$RecordCodexReview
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

function Add-LoadedSkills([System.Collections.Generic.HashSet[string]]$loaded, $toolCalls) {
  foreach ($call in @($toolCalls)) {
    if ($null -eq $call -or -not $call.Name -or $null -eq $call.Args) { continue }
    if ([string]$call.Name -ceq 'Skill') {
      if ($call.Args.PSObject.Properties['skill']) { [void]$loaded.Add(([string]$call.Args.skill -replace '^.*:', '')) }
      continue
    }
    $pattern = '(?i:[\\/]skills[\\/])([\w.-]+)(?i:[\\/]SKILL\.md)'
    $props = @('Path', 'file_path', 'path', 'AbsolutePath')
    $fromShell = $false
    if ([string]$call.Name -in @('run_command', 'Bash', 'PowerShell', 'shell', 'exec_command')) {
      # Only commands that print the file count as loading it; searching it does not.
      $pattern = '(?m)(?:^|[;&|]\s*)(?:(?i:Get-Content|gc)|cat|type|head|sed)\b[^\r\n]*?([^\s"'';&|]*' + $pattern + ')'
      $fromShell = $true
      $props = @('CommandLine', 'command', 'cmd')
    } elseif ([string]$call.Name -notin @('read_file', 'Read', 'view_file')) { continue }
    foreach ($prop in $props) {
      if ($call.Args.PSObject.Properties[$prop] -and [string]$call.Args.$prop -cmatch $pattern) {
        if (-not $fromShell) {
          [void]$loaded.Add($Matches[1])
        } else {
          $skillFile = $Matches[1]
          $skillName = $Matches[2]
          if (-not [IO.Path]::IsPathRooted($skillFile)) { $skillFile = Join-Path $root $skillFile }
          if (Test-Path -LiteralPath $skillFile -PathType Leaf) { [void]$loaded.Add($skillName) }
        }
        break
      }
    }
  }
}

# A Skill call whose result is an error loaded nothing, so it must not be disclosed (results match calls by id).
function Add-LoadedSkillsFromEntries([System.Collections.Generic.HashSet[string]]$loaded, $entries) {
  $failed = New-Object 'System.Collections.Generic.HashSet[string]'
  foreach ($entry in @($entries)) {
    if ([string]$entry.Role -eq 'tool_result' -and $entry.PSObject.Properties['IsError'] -and [bool]$entry.IsError -and
        $entry.PSObject.Properties['ToolUseId'] -and $entry.ToolUseId) {
      [void]$failed.Add([string]$entry.ToolUseId)
    }
  }
  foreach ($entry in @($entries)) {
    if ([string]$entry.Role -ne 'assistant') { continue }
    Add-LoadedSkills $loaded @(@($entry.ToolCalls) | Where-Object { -not ($_.PSObject.Properties['Id'] -and $_.Id -and $failed.Contains([string]$_.Id)) })
  }
}

function Get-UndeclaredSkills([System.Collections.Generic.HashSet[string]]$loaded, [string]$message) {
  $declared = (@([regex]::Matches($message, '(?im)^[\s>*_\-\d.|]*Skills?\b[^:\r\n]*:(.+)$') | ForEach-Object { $_.Groups[1].Value }) -join ',')
  return @($loaded | Where-Object { $declared -notmatch ('(?i)(?<![\w-])' + [regex]::Escape($_) + '(?![\w-])') } | Sort-Object)
}

function Normalize-McpServerName([object]$name) {
  $n = (Normalize-ArgString $name).ToLowerInvariant()
  if ($n -match '(?:^|_)graphify$') { return 'graphify' }
  if ($n -match '(?:^|_)serena$') { return 'serena' }
  return $n
}

function Normalize-RepoPath([string]$rawPath, [string]$repoRoot, [string]$workingDirectory = '') {
  if ([string]::IsNullOrWhiteSpace($rawPath)) {
    return ""
  }
  if (Get-Command Resolve-PrintWorkRepoRelPath -ErrorAction SilentlyContinue) {
    return (Resolve-PrintWorkRepoRelPath -RawPath $rawPath -RepoRoot $repoRoot -WorkingDirectory $workingDirectory).ToLowerInvariant()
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
$patchCwd = if ($effProvider -eq 'codex' -and $payload.PSObject.Properties['cwd']) { [string]$payload.cwd } else { '' }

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
} elseif ($effProvider -eq 'claude') {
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

$loadedSkills = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
$codexReviewDir = ''
if ($effProvider -eq 'codex' -and $payload.PSObject.Properties['session_id'] -and
    ([string]$payload.session_id -match '^[a-z0-9][a-z0-9_-]{0,127}$')) {
  $codexReviewDir = Join-Path $root ".dev/handoff/reviews/$($payload.session_id)"
}
if ($RecordCodexReview) {
  if (-not $codexReviewDir -or -not $payload.PSObject.Properties['hook_event_name'] -or
      -not $payload.PSObject.Properties['agent_type'] -or
      $payload.agent_type -notin @('code-reviewer', 'test-engineer', 'security-auditor') -or
      -not $payload.PSObject.Properties['agent_id'] -or
      ([string]$payload.agent_id -notmatch '^[a-z0-9][a-z0-9_-]{0,127}$')) {
    Allow-Stop $effProvider
  }
  $role = $payload.agent_type.ToLowerInvariant()
  $startFile = Join-Path $codexReviewDir "started/$role/$($payload.agent_id).txt"
  if ($payload.hook_event_name -eq 'SubagentStart') {
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $startFile))
    [IO.File]::WriteAllText($startFile, (Get-PrintWorkVerifyFingerprint $root).ToLowerInvariant())
    Write-Output 'Read ponytail-review/SKILL.md, review the assigned changes, and finish with one plain line: PrintWork-Review: pass or PrintWork-Review: findings. Use findings only after providing your concrete findings. Put the line Skill: ponytail-review above it.'
    exit 0
  }
  if ($payload.hook_event_name -eq 'SubagentStop' -and
      $payload.PSObject.Properties['last_assistant_message'] -and
      (([string]$payload.last_assistant_message).TrimEnd() -match '(?im)^PrintWork-Review: (?:pass|findings)(?:\r?\n[\s>*_\-\d.|]*Skills?\b[^:\r\n]*:.*)*\z') -and
      (Test-Path -LiteralPath $startFile -PathType Leaf)) {
    $reviewFingerprint = (Get-PrintWorkVerifyFingerprint $root).ToLowerInvariant()
    if ([IO.File]::ReadAllText($startFile) -ceq $reviewFingerprint) {
      [void][IO.Directory]::CreateDirectory((Join-Path $codexReviewDir "$reviewFingerprint/$role"))
    }
  }
  Allow-Stop $effProvider
}

# Subagents are held to skill disclosure only; the other gates belong to the main session.
if ($payload.PSObject.Properties['hook_event_name'] -and $payload.hook_event_name -eq 'SubagentStop') {
  if ($payload.PSObject.Properties['stop_hook_active'] -and $payload.stop_hook_active) { Allow-Stop $effProvider }
  $agentTranscript = if ($payload.PSObject.Properties['agent_transcript_path']) { [string]$payload.agent_transcript_path } else { '' }
  $finalText = if ($payload.PSObject.Properties['last_assistant_message']) { [string]$payload.last_assistant_message } else { '' }
  if ($finalText -and $agentTranscript -and (Test-Path -LiteralPath $agentTranscript -PathType Leaf)) {
    $agentEntries = Read-PrintWorkNormalizedTranscript -TranscriptPath $agentTranscript
    Add-LoadedSkillsFromEntries $loadedSkills $agentEntries
    $undeclared = @(Get-UndeclaredSkills $loadedSkills $finalText)
    if ($undeclared.Count) {
      Block-Stop $effProvider "PYRAMID OF TRUST GATE: Final response does not declare loaded skill(s): $($undeclared -join ', '). Resend your full final answer unchanged, with a line 'Skill: <name>' above the last line."
    }
  }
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
$ponytailSkillLoaded = $false
$invokedReview = $false
$invokedSecurityAuditor = $false
$securitySensitiveEdited = $false
$subagentErrored = $false
$securitySkillRead = $false
$usedGraphify = $false
$usedSerena = $false
$graphifyErrored = $false
$serenaErrored = $false
$isSwarmWorker = $false
$hasLocalGraphify = (Test-Path -LiteralPath (Join-Path (Join-Path $root 'graphify-out') 'graph.json') -PathType Leaf) -and
                    (Test-Path -LiteralPath (Join-Path (Join-Path $root 'graphify-out') '.graphify_python') -PathType Leaf)
$hasLocalSerena = Test-Path -LiteralPath (Join-Path (Join-Path $root '.serena') 'project.yml') -PathType Leaf
$stampFresh = $true
$deployerStampFresh = $true
$verifyFresh = $true
$lastUserText = ""
$lastAssistantMessage = if ($payload.PSObject.Properties['last_assistant_message'] -and $null -ne $payload.last_assistant_message) {
  [string]$payload.last_assistant_message
} else { "" }

function Register-EditedRepoTarget([string]$norm) {
  if ([string]::IsNullOrWhiteSpace($norm)) { return }
  $isWatchedPath = (($norm -match '^(client/src|client/tests|server/src|server/tests|server/migrations|crates|scripts/tooling|scripts/release|\.agents/hooks|\.githooks|installer|deploy|\.github/workflows)/') -or
                    ($norm -match '^(cargo\.toml|cargo\.lock|version|server/cargo\.toml|server/build\.rs|crates/[^/]+/cargo\.toml|client/directory\.build\.props|client/printwork\.sln|\.agents/hooks\.json|\.codex/hooks\.json|\.claude/settings\.json)$')) -and
                   ($norm -notmatch '(^|/)\.dev/')
  if (-not $isWatchedPath) { return }

  [void]$script:editedSet.Add($norm)
  if (($norm -match '^(client/src|client/tests|server/src|server/tests|server/migrations|crates|scripts/tooling|scripts/release|\.agents/hooks|deploy|\.github/workflows)/') -or
      ($norm -match '^(cargo\.toml|cargo\.lock|version|server/cargo\.toml|server/build\.rs|crates/[^/]+/cargo\.toml|client/directory\.build\.props|client/printwork\.sln|\.agents/hooks\.json|\.codex/hooks\.json|\.claude/settings\.json)$')) {
    [void]$script:productEditedSet.Add($norm)
    $script:invokedReview = $false
    $script:invokedSecurityAuditor = $false
    $script:pendingReviewSubagent = $false
    $script:pendingSecuritySubagent = $false
  }
  $zone = Get-PrintWorkSensitiveZone $norm
  if ($zone -in @('auth', 'update', 'deploy-backup')) {
    $script:securitySensitiveEdited = $true
  }
  if (($norm -match '^(client/src|client/tests|server/src|server/tests|crates)/.*\.(rs|cs)$') -and ($norm -notmatch '\.designer\.cs$')) {
    $script:rustOrCsEdited = $true
  }
  if (($norm -match '^(client/src|client/tests)/') -or
      ($norm -match '^client/(directory\.build\.props|printwork\.sln)$')) {
    $script:clientEdited = $true
  }
  if (($norm -match '^(server/(src|tests|migrations)|crates)/') -or ($norm -match '^(cargo\.(toml|lock)|server/cargo\.toml|server/build\.rs|crates/[^/]+/cargo\.toml)$')) {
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
  $ponytailSkillLoaded = if ($ov.PSObject.Properties['ponytailSkillLoaded']) { [bool]$ov.ponytailSkillLoaded } else { $true }
  $readPngAfterLastUiEdit = if ($ov.PSObject.Properties['readPngAfterLastUiEdit']) { [bool]$ov.readPngAfterLastUiEdit } else { $false }
  $readDeployerPngAfterLastUiEdit = if ($ov.PSObject.Properties['readDeployerPngAfterLastUiEdit']) { [bool]$ov.readDeployerPngAfterLastUiEdit } else { $false }
  $invokedReview = if ($ov.PSObject.Properties['invokedReview']) { [bool]$ov.invokedReview } else { $false }
  $invokedSecurityAuditor = if ($ov.PSObject.Properties['invokedSecurityAuditor']) { [bool]$ov.invokedSecurityAuditor } else { $invokedReview }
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
        if ($entries[$i].PSObject.Properties['IsMeta'] -and $entries[$i].IsMeta) { continue }
        if ($effProvider -eq 'codex' -and [string]$entries[$i].Text -match '^(PYRAMID OF TRUST GATE:|PrintWork checkpoint due:)') { continue }
        $lastUserIdx = $i
        $lastUserText = [string]$entries[$i].Text
      }
    }

    Add-LoadedSkillsFromEntries $loadedSkills @($entries | Select-Object -Skip ($lastUserIdx + 1))
    # Scan full history slice for loaded UI design/audit skills and session-wide Graphify/Serena usage/errors.
    $lastMcpServer = ""
    $pendingGraphify = $false
    $pendingSerena = $false
    foreach ($entry in $entries) {
      $isDenial = $entry.PSObject.Properties['IsHookDenial'] -and [bool]$entry.IsHookDenial
      if ($entry.Role -eq 'tool_result') {
        if ($isDenial) {
          $pendingGraphify = $false
          $pendingSerena = $false
        } elseif ($entry.PSObject.Properties['McpUnavailable'] -and [bool]$entry.McpUnavailable -and ($lastMcpServer -in @('graphify', 'serena'))) {
          $graphifyErrored = $true
          $serenaErrored = $true
          $pendingGraphify = $false
          $pendingSerena = $false
        } elseif ([bool]$entry.IsError) {
          if ($lastMcpServer -eq 'serena') { $serenaErrored = $true }
          elseif ($lastMcpServer -eq 'graphify') { $graphifyErrored = $true }
          $pendingGraphify = $false
          $pendingSerena = $false
        } else {
          if ($pendingGraphify) { $usedGraphify = $true; $pendingGraphify = $false }
          if ($pendingSerena) { $usedSerena = $true; $pendingSerena = $false }
        }
        $lastMcpServer = ""
        continue
      }
      if ($pendingGraphify) { $usedGraphify = $true; $pendingGraphify = $false }
      if ($pendingSerena) { $usedSerena = $true; $pendingSerena = $false }
      $entryHadMcp = $false
      foreach ($tc in @($entry.ToolCalls)) {
        if ($null -eq $tc -or -not $tc.Name) { continue }
        $tName = [string]$tc.Name
        $tArgs = $tc.Args
        if ($tName -in @('read_file', 'Read') -and $null -ne $tArgs) {
          foreach ($rpProp in @('Path', 'file_path', 'path')) {
            if ($tArgs.PSObject.Properties[$rpProp]) {
              $readPath = Normalize-ArgString $tArgs.$rpProp
              if ($readPath -match '(impeccable|ui-ux-pro-max)/.*\.md$') {
                $uiSkillLoaded = $true
              }
              if ($readPath -match '(^|[/\\])ponytail[/\\]SKILL\.md$') {
                $ponytailSkillLoaded = $true
              }
            }
          }
        } elseif ($tName -eq 'call_mcp_tool' -and $null -ne $tArgs -and $tArgs.PSObject.Properties['ServerName']) {
          $srv = Normalize-McpServerName $tArgs.ServerName
          $lastMcpServer = $srv
          $entryHadMcp = $true
          if ($srv -eq 'graphify') { $pendingGraphify = $true }
          if ($srv -eq 'serena') { $pendingSerena = $true }
        } elseif ($tName -match '^mcp__(.+?)__(.+)$') {
          $normSrv = Normalize-McpServerName $Matches[1]
          if ($normSrv -eq 'graphify') {
            $lastMcpServer = 'graphify'
            $entryHadMcp = $true
            $pendingGraphify = $true
          } elseif ($normSrv -eq 'serena') {
            $lastMcpServer = 'serena'
            $entryHadMcp = $true
            $pendingSerena = $true
          }
        } elseif ($tName -in @('list_resources', 'read_resource') -and $null -ne $tArgs -and $tArgs.PSObject.Properties['ServerName']) {
          $srv = Normalize-McpServerName $tArgs.ServerName
          if ($srv -in @('graphify', 'serena')) {
            $lastMcpServer = $srv
            $entryHadMcp = $true
          }
        } elseif ($tName -in @('run_command', 'Bash', 'PowerShell', 'shell', 'exec_command') -and $null -ne $tArgs) {
          $cmdRun = ''
          foreach ($cp in @('CommandLine', 'command', 'cmd')) {
            if ($tArgs.PSObject.Properties[$cp] -and $null -ne $tArgs.$cp) {
              $cmdRun = Normalize-ArgString $tArgs.$cp
              break
            }
          }
          if ((Get-Command Test-PrintWorkGraphifyCliCommand -ErrorAction SilentlyContinue) -and (Test-PrintWorkGraphifyCliCommand $cmdRun)) {
            $lastMcpServer = 'graphify-cli'
            $entryHadMcp = $true
            $pendingGraphify = $true
          }
          if ($cmdRun -match 'ponytail[/\\]SKILL\.md') {
            $ponytailSkillLoaded = $true
          }
        }
      }
      if ($isDenial) {
        $pendingGraphify = $false
        $pendingSerena = $false
        $lastMcpServer = ""
      } elseif ($entry.PSObject.Properties['McpUnavailable'] -and [bool]$entry.McpUnavailable -and ($lastMcpServer -in @('graphify', 'serena'))) {
        $graphifyErrored = $true
        $serenaErrored = $true
        $pendingGraphify = $false
        $pendingSerena = $false
      } elseif ([bool]$entry.IsError) {
        if ($lastMcpServer -eq 'serena') { $serenaErrored = $true }
        elseif ($lastMcpServer -eq 'graphify') { $graphifyErrored = $true }
      }
      if (-not $entryHadMcp -and @($entry.ToolCalls).Count -gt 0) {
        $lastMcpServer = ""
      }
    }
    if ($pendingGraphify) { $usedGraphify = $true }
    if ($pendingSerena) { $usedSerena = $true }
    $swarmStopInfo = if (Get-Command Get-PrintWorkSwarmParentInfo -ErrorAction SilentlyContinue) {
      Get-PrintWorkSwarmParentInfo $transcriptPath
    } else {
      [PSCustomObject]@{ IsSwarmWorker = $false; ParentSessionId = ''; ParentTranscriptPath = '' }
    }
    if ($swarmStopInfo.IsSwarmWorker) {
      $isSwarmWorker = $true
      if ($swarmStopInfo.ParentTranscriptPath -and (Get-Command Get-PrintWorkParentMcpSurvey -ErrorAction SilentlyContinue)) {
        $pSurvey = Get-PrintWorkParentMcpSurvey $swarmStopInfo.ParentTranscriptPath
        if ($pSurvey.UsedGraphify) { $usedGraphify = $true }
        if ($pSurvey.UsedSerena) { $usedSerena = $true }
      }
    }

    # Scan current turn (after last user prompt) for edits, PNG inspections, reviews, and final response text.
    $lastSubagentCalled = $false
    $script:pendingReviewSubagent = $false
    $script:pendingSecuritySubagent = $false
    $transcriptAssistantMessage = ""
    for ($idx = $lastUserIdx + 1; $idx -lt $entries.Count; $idx++) {
      $entry = $entries[$idx]
      $isDenial = $entry.PSObject.Properties['IsHookDenial'] -and [bool]$entry.IsHookDenial
      if ($entry.Role -eq 'tool_result') {
        if ($isDenial) {
          $script:pendingReviewSubagent = $false
          $script:pendingSecuritySubagent = $false
        } elseif ([bool]$entry.IsError) {
          if ($lastSubagentCalled) { $subagentErrored = $true }
          $script:pendingReviewSubagent = $false
          $script:pendingSecuritySubagent = $false
        } else {
          if ($script:pendingReviewSubagent) { $invokedReview = $true; $script:pendingReviewSubagent = $false }
          if ($script:pendingSecuritySubagent) { $invokedSecurityAuditor = $true; $script:pendingSecuritySubagent = $false }
        }
        $lastSubagentCalled = $false
        continue
      }
      if ([string]$entry.Role -ne 'assistant') { continue }
      if ($script:pendingReviewSubagent) { $invokedReview = $true; $script:pendingReviewSubagent = $false }
      if ($script:pendingSecuritySubagent) { $invokedSecurityAuditor = $true; $script:pendingSecuritySubagent = $false }
      $hasCalls = @($entry.ToolCalls).Count -gt 0
      if ($hasCalls) {
        $transcriptAssistantMessage = ""
      } elseif (-not [string]::IsNullOrWhiteSpace([string]$entry.Text)) {
        $transcriptAssistantMessage = [string]$entry.Text
      }
      $entryHadSubagent = $false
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
            try {
              $parsed = $mcpArgsRaw | ConvertFrom-Json
              if ($parsed -is [string]) {
                $parsed = $parsed | ConvertFrom-Json
              }
              $mcpArgs = $parsed
            } catch {
              $mcpArgs = $null
            }
          }
          if ($mcpTool -in @('replace_content', 'replace_in_files', 'replace_symbol_body', 'insert_after_symbol', 'insert_before_symbol', 'rename_symbol', 'safe_delete_symbol') -and $null -ne $mcpArgs) {
            $toolName = $mcpTool
            $toolArgs = $mcpArgs
          }
        } elseif ($toolName -match '^mcp__(.+?)__(.+)$') {
          $normSrv = Normalize-McpServerName $Matches[1]
          $sTool = $Matches[2]
          if ($normSrv -eq 'serena' -and $sTool -in @('replace_content', 'replace_in_files', 'replace_symbol_body', 'insert_after_symbol', 'insert_before_symbol', 'rename_symbol', 'safe_delete_symbol')) {
            $toolName = $sTool
          }
        }

        if ($toolName -in @('edit_file', 'write_file', 'Edit', 'Write', 'MultiEdit', 'replace_content', 'replace_in_files', 'replace_symbol_body', 'insert_after_symbol', 'insert_before_symbol', 'rename_symbol', 'safe_delete_symbol')) {
          foreach ($prop in @('Path', 'TargetFile', 'RelativePath', 'relative_path', 'file_path', 'path')) {
            if ($toolArgs.PSObject.Properties[$prop]) {
              Register-EditedRepoTarget (Normalize-RepoPath (Normalize-ArgString $toolArgs.$prop) $root)
              break
            }
          }
        } elseif ($toolName -in @('apply_patch', 'ApplyPatch')) {
          $pt = ""
          if ($toolArgs -is [string]) {
            $pt = $toolArgs
          } elseif ($null -ne $toolArgs) {
            foreach ($pProp in @('command', 'patch', 'input', 'diff', 'content')) {
              if ($toolArgs.PSObject.Properties[$pProp]) {
                $pt = Normalize-ArgString $toolArgs.$pProp
                break
              }
            }
          }
          foreach ($pm in [regex]::Matches($pt, '(?m)^\*\*\*\s+(?:(?:Update|Add|Delete)\s+File|Move\s+to):\s+(.+?)\s*$')) {
            Register-EditedRepoTarget (Normalize-RepoPath $pm.Groups[1].Value $root $patchCwd)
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
              if ($subagentErrored -and ($readPath -match '(code-review-and-quality|ponytail-review|ponytail-audit)/SKILL\.md$')) {
                $invokedReview = $true
              }
              if ($readPath -match 'security-and-hardening/SKILL\.md$') {
                $securitySkillRead = $true
              }
            }
          }
        } elseif ($toolName -in @('invoke_subagent', 'Agent', 'Task', 'spawn_agent', 'collaboration.spawn_agent')) {
          foreach ($stProp in @('TypeName', 'subagent_type', 'agent_type', 'name')) {
            if ($toolArgs.PSObject.Properties[$stProp]) {
              $subType = Normalize-ArgString $toolArgs.$stProp
              if ($subType -match 'code-reviewer|test-engineer|security-auditor|ponytail-review') {
                $script:pendingReviewSubagent = $effProvider -ne 'codex'
                $lastSubagentCalled = $true
                $entryHadSubagent = $true
              }
              if ($subType -match 'security-auditor') {
                $script:pendingSecuritySubagent = $effProvider -ne 'codex'
              }
            }
          }
        } elseif ($effProvider -ne 'codex' -and $toolName -eq 'swarm' -and $null -ne $toolArgs) {
          $swAction = if ($toolArgs.PSObject.Properties['action']) { (Normalize-ArgString $toolArgs.action).ToLowerInvariant() } else { '' }
          if ($swAction -eq 'add') {
            $swName = if ($toolArgs.PSObject.Properties['name']) { Normalize-ArgString $toolArgs.name } else { '' }
            $swBrief = if ($toolArgs.PSObject.Properties['brief']) { Normalize-ArgString $toolArgs.brief } else { '' }
            $isReviewName = ($swName -match '(?i)(?:^|[-_])(verifier|reviewer|auditor|security-auditor)(?:$|[-_0-9])') -and
                            ($swName -notmatch '(?i)(?:^|[-_])(author|fix|fixer|impl|implementer|builder)(?:$|[-_0-9])')
            $isReviewBrief = $swBrief -match '(?i)\b(independent\s+(?:code\s+)?review|code\s+review|security\s+(?:review|audit)|verif(?:y|ier|ication|ying)\s+the\s+diff)\b'
            if ($isReviewName -or $isReviewBrief) {
              $script:pendingReviewSubagent = $true
              $lastSubagentCalled = $true
              $entryHadSubagent = $true
            }
            if (($swName -match '(?i)(?:^|[-_])security-(?:auditor|reviewer)(?:$|[-_0-9])') -or ($swBrief -match '(?i)\bsecurity\s+(?:review|audit)\b')) {
              $script:pendingSecuritySubagent = $true
            }
          }
        }
      }
      if ($isDenial) {
        $script:pendingReviewSubagent = $false
        $script:pendingSecuritySubagent = $false
      } elseif ([bool]$entry.IsError) {
        if ($lastSubagentCalled) { $subagentErrored = $true }
        $script:pendingReviewSubagent = $false
        $script:pendingSecuritySubagent = $false
      }
      if (-not $entryHadSubagent -and $hasCalls) {
        $lastSubagentCalled = $false
      }
    }
    if ($script:pendingReviewSubagent) { $invokedReview = $true }
    if ($script:pendingSecuritySubagent) { $invokedSecurityAuditor = $true }
    if ($codexReviewDir -and $productEditedSet.Count -gt 0 -and (Test-Path -LiteralPath $codexReviewDir -PathType Container)) {
      $reviewRoot = Join-Path $codexReviewDir (Get-PrintWorkVerifyFingerprint $root).ToLowerInvariant()
      $invokedSecurityAuditor = Test-Path -LiteralPath (Join-Path $reviewRoot 'security-auditor') -PathType Container
      $invokedReview = $invokedReview -or $invokedSecurityAuditor -or
        (Test-Path -LiteralPath (Join-Path $reviewRoot 'code-reviewer') -PathType Container) -or
        (Test-Path -LiteralPath (Join-Path $reviewRoot 'test-engineer') -PathType Container)
    }
    if ([string]::IsNullOrWhiteSpace($lastAssistantMessage) -and (-not [string]::IsNullOrWhiteSpace($transcriptAssistantMessage))) {
      $lastAssistantMessage = $transcriptAssistantMessage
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
          $expectedDeployerCount = @(Get-PrintWorkDeployerSmokeFiles).Count
          $deployerStampFresh = ([string]$deployerStamp.status -eq 'PASS') -and
            ([string]$deployerStamp.deployerFingerprint -eq (Get-PrintWorkDeployerFingerprint $root)) -and
            ([int]$deployerStamp.screenshotCount -eq $expectedDeployerCount)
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
  $undeclared = @(Get-UndeclaredSkills $loadedSkills $lastAssistantMessage)
  if ($undeclared.Count) {
    $reasons += "Final response does not declare loaded skill(s): $($undeclared -join ', '). Add a line 'Skill: <name>'."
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
  if ((-not $userAskedRaw) -and $lastAssistantMessage.Length -gt 3200) {
    $reasons += "Final response exceeds 3200 characters ($($lastAssistantMessage.Length) chars); compress to i-have-adhd style (status up front, <= 5 steps, 1 quick action < 2 min)."
  }
  if ($lastAssistantMessage -match '^(?i)\s*(great question|sure,?\s+i''?d be happy|certainly!|of course!)') {
    $reasons += "Final response starts with banned filler pleasantries; lead directly with status/answer per i-have-adhd."
  }
  $fencedStripped = [regex]::Replace($lastAssistantMessage, '(?ms)```.*?```', ' ')
  $strippedMsg = [regex]::Replace($fencedStripped, '`[^`]*`', ' ')
  $normMsg = ($strippedMsg.Normalize([System.Text.NormalizationForm]::FormD) -replace '\p{Mn}', '' -replace '[\u0110\u0111]', 'd')
  $normForFinding = [regex]::Replace($normMsg, '(?i)\b(?:0|zero|no|without|none|khong\s+con|khong\s+co|khong|het)\s+(?:open|remaining|unresolved|unfixed|deferred)?\s*(?:qa\s+|ui\s+|ux\s+|security\s+|audit\s+|review\s+)?(?:finding|bug|defect|vulnerability|issue|loi|lo\s+hong)s?\b', ' ')
  $deferredFindingPattern = '(?i)(\b(?:deferred|unresolved|open|remaining|unfixed)\s+(?:qa\s+|ui\s+|ux\s+|security\s+|audit\s+|review\s+)?(?:finding|bug|defect|vulnerability|issue)s?\b|\b(?:finding|loi|lo\s+hong)\s+(?:qa\s+|ui\s+|ux\s+|bao\s+mat\s+)?(?:chua\s+(?:sua|va|xu\s+ly)|con\s+ton|ton\s+dong|de\s+(?:lai|sua\s+sau|va\s+sau))\b|\b(?:left\s+unfixed|not\s+fixed\s+yet|fix\s+in\s+a?\s*follow-?up)\b)'
  if ($normForFinding -match $deferredFindingPattern) {
    $withoutProjectRef = [regex]::Replace($fencedStripped, '(?i)\bproject\s*#\d+\b', ' ')
    $hasIssueRef = $withoutProjectRef -match '(?:^|[\s(\[*`])#[1-9]\d*\b|github\.com/[^/\s]+/[^/\s]+/issues/[1-9]\d*\b'
    if (-not $hasIssueRef) {
      $reasons += "Final response reports unresolved/deferred QA, review, or audit findings without a GitHub Issue reference (#<number>); create a type:bug or type:qa Issue via 'gh issue create' (and link to the parent Plan or Project #1) before stopping."
    }
  }
}

if ($editedSet.Count -gt 0) {
  if (-not $isSwarmWorker) {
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
      $reasons += "Desktop UI changed without inspecting rendered PNG screenshots after the last UI edit; call read_file on the rendered screenshots in .dev/runs/latest/screenshots/ and verify 1:1 mockup parity against docs/designs/printwork-v1x-client-ui-overhaul.md."
    }
    if ($deployerUiEdited -and (-not $deployerStampFresh)) {
      $reasons += "Deployer UI changed without a matching .dev/runs/latest/deployer-ui-smoke-stamp.json; run 'pwsh -File scripts/tooling/verify.ps1 -Scope Repo,Client'."
    }
    if ($deployerUiEdited -and (-not $uiSkillLoaded)) {
      $reasons += "Deployer UI changed without loading the UI audit skill."
    }
    if ($deployerUiEdited -and (-not $readDeployerPngAfterLastUiEdit)) {
      $reasons += "Deployer UI changed without inspecting Deployer PNG screenshots after the last Deployer UI edit; call read_file on deployer-*.png and verify 1:1 mockup/theme parity."
    }
    if ($productEditedSet.Count -ge 1 -and (-not $ponytailSkillLoaded)) {
      $reasons += "Product, test, or tooling/CI code was modified without loading '/ponytail ultra'; read the ponytail SKILL.md before editing or stopping."
    }
    # ADR #83 (owner 2026-12-07): only heavy-tier work needs an independent review; rule and hook files never do.
    $reviewNeeded = @($productEditedSet | Where-Object {
        ($_ -notmatch '^(\.agents|\.claude|\.codex|\.gemini|\.githooks)/') -and ((Get-PrintWorkChangeTier @($_)) -eq 'heavy')
      }).Count -gt 0
    if ($reviewNeeded -and (-not $invokedReview)) {
      if ($effProvider -eq 'codex') {
        $reasons += 'Await a completed independent reviewer for the current files. The reviewer must end with PrintWork-Review: pass or PrintWork-Review: findings.'
      } else {
        $reasons += "Product, test, or tooling/CI code was modified without an independent review/QA check; invoke code-reviewer/test-engineer/security-auditor before finishing."
      }
    }
    if ($securitySensitiveEdited -and (-not $invokedSecurityAuditor) -and (-not ($subagentErrored -and $securitySkillRead))) {
      $reasons += "Security-sensitive zone (auth/update/deploy-backup) was modified without invoking security-auditor."
    }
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
  $reason = "PYRAMID OF TRUST GATE: " + ($reasons -join " ")
  if ($effProvider -eq 'codex' -and $payload.PSObject.Properties['stop_hook_active'] -and $payload.stop_hook_active) {
    @{ continue = $false; stopReason = $reason; systemMessage = $reason } | ConvertTo-Json -Compress
    exit 0
  }
  Block-Stop $effProvider $reason
}

Allow-Stop $effProvider
