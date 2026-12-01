[CmdletBinding()]
param(
  [Parameter(Mandatory)]
  [ValidateSet('codex', 'claude', 'gemini')]
  [string]$Provider,
  [Parameter(Mandatory)]
  [ValidateSet('SessionStart', 'PreInvocation', 'PostToolUse', 'Stop', 'Failure', 'Interrupt', 'StatusLine')]
  [string]$Event,
  [string]$Root = (Join-Path $PSScriptRoot '../..')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$helper = Join-Path $PSScriptRoot 'handoff.ps1'
$rootPath = (Resolve-Path -LiteralPath $Root).Path
. (Join-Path $PSScriptRoot 'compute-fingerprints.ps1')

function Write-HookResult([string]$message = '', [switch]$Block) {
  $output = @{}
  if ($message) {
    if ($Provider -eq 'gemini') {
      if ($Event -eq 'Stop' -and $Block) {
        $output = @{ decision = 'continue'; reason = $message }
      } elseif ($Event -in @('SessionStart', 'PreInvocation')) {
        $output = @{ injectSteps = @(@{ userMessage = $message }) }
      }
    } elseif ($Block) {
      $output = @{ decision = 'block'; reason = $message }
    } elseif ($Event -in @('SessionStart', 'PostToolUse')) {
      $output = @{ hookSpecificOutput = @{ hookEventName = $Event; additionalContext = $message } }
    } elseif ($Event -eq 'Interrupt') {
      $output = @{ systemMessage = $message }
    }
  }
  $output | ConvertTo-Json -Depth 8 -Compress
}

$stdinReader = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), [System.Text.Encoding]::UTF8)
$raw = $stdinReader.ReadToEnd()
if ([string]::IsNullOrWhiteSpace($raw)) {
  if ($Event -ne 'StatusLine') { Write-HookResult }
  return
}
try {
  $payload = $raw | ConvertFrom-Json -AsHashtable
} catch {
  if ($Event -ne 'StatusLine') { Write-HookResult }
  return
}
if ($payload -isnot [hashtable]) {
  if ($Event -ne 'StatusLine') { Write-HookResult }
  return
}
$session = if ($Provider -eq 'gemini') { $payload['conversationId'] ?? $payload['session_id'] } else { $payload['session_id'] }
if ($session -cnotmatch '^[A-Za-z0-9_-]{1,128}$') {
  if ($Event -ne 'StatusLine') { Write-HookResult }
  return
}
$agent = "${Provider}:$session"
$tasks = ((& $helper List -Root $rootPath) | ConvertFrom-Json -AsHashtable).tasks
if ($Event -eq 'SessionStart') {
  $visible = @($tasks | Select-Object -First 8 | ForEach-Object { "$($_.task) [$($_.state), r$($_.revision)]" })
  $hint = if ($visible.Count) { " Checkpoints: $($visible -join ', ')." } else { '' }
  Write-HookResult "PrintWork agent ID for handoff: $agent.$hint Read AGENTS.md. Before editing a task already in progress, run handoff.ps1 Check and verify ownership. Do not take over an unrelated task. Defaults: ponytail ultra for code, i-have-adhd for owner replies, Graphify+Serena before reading/editing Rust/C#, subagent routing (flash/flash_lite for light lookups; pro/inherit for review/security/architecture)."
  return
}

$owned = @($tasks | Where-Object { $_.agent -ceq $agent })
$sample = @{ agent = $agent }
if ($Event -eq 'StatusLine') {
  $rate = if ($payload['rate_limits'] -is [System.Collections.IDictionary]) { $payload['rate_limits'] } else { @{} }
  $fiveHour = if ($rate['five_hour'] -is [System.Collections.IDictionary]) { $rate['five_hour'] } else { @{} }
  $week = if ($rate['seven_day'] -is [System.Collections.IDictionary]) { $rate['seven_day'] } else { @{} }
  $sample.five_hour_used_percent = $fiveHour['used_percentage']
  $sample.weekly_used_percent = $week['used_percentage']
}
if ($Event -in @('Failure', 'Stop')) {
  $errorText = if ($payload.ContainsKey('error') -and $null -ne $payload['error']) { [string]$payload['error'] } else { '' }
  $sample.warning = $errorText -match '(?i)rate[ _-]?limit|quota|usage limit'
  if ($Event -eq 'Failure' -and -not $sample.warning) { Write-HookResult; return }
}
if ($Event -eq 'Interrupt') { $sample.interrupted = $true }

$readOnlyTurn = $false
if ($Event -eq 'Stop' -and -not $sample.warning) {
  $tp = ''
  foreach ($tpProp in @('transcriptPath', 'transcript_path')) {
    if ($payload.ContainsKey($tpProp) -and $null -ne $payload[$tpProp]) {
      $tp = [string]$payload[$tpProp]
      break
    }
  }
  if ($tp -and (Test-Path -LiteralPath $tp -PathType Leaf)) {
    $entries = Read-PrintWorkNormalizedTranscript -TranscriptPath $tp
    $lastUserIdx = -1
    for ($i = 0; $i -lt $entries.Count; $i++) {
      if ([string]$entries[$i].Role -eq 'user') { $lastUserIdx = $i }
    }
    $startIdx = if ($lastUserIdx -ge 0) { $lastUserIdx + 1 } else { 0 }
    $hasMutatingTool = $false
    $mcpVerbPattern = '(?:^|__)(replace_|insert_|rename_symbol|safe_delete_symbol|write_memory|edit_memory|delete_memory|rename_memory)'
    $readOnlyShellSegment = '^\s*(?:git\s+(?:status|diff|log|show|rev-parse|check-ignore|ls-files)\b|git\s+branch(?:\s+(?:--list|--show-current|-a|-r|-v|--all|--remotes|--verbose))*\s*$|gh\s+(?:issue|run|pr)\s+(?:list|view|status)\b|(?:pwsh|powershell)(?:\.exe)?\s+(?:-[A-Za-z]+\s+)*-File\s+[''"]?scripts[/\\]tooling[/\\]handoff\.ps1[''"]?\s+(?:List|Check)\b|Select-String\b|Get-Content\b|Test-Path\b|Write-Output\b|cmdkey\s+/list\b)'
    $readOnlyPipeFilter = '^\s*(?:Select-Object|Select-String|Measure-Object|Sort-Object|Out-String|ConvertFrom-Json|Format-Table|Format-List|head|tail|findstr)\b'
    $writeShellPattern = '(?:[\r\n]|\$\(|`|\|\||(?i)\b(?:Set-Content|Add-Content|Out-File|Remove-Item|Move-Item|Copy-Item|New-Item|Clear-Content|Invoke-Expression|iex|tee|rm|mv|cp|git\s+(?:add|commit|push|reset|checkout|restore|merge|rebase|cherry-pick|apply|clean|rm|mv)|handoff\.ps1[''"]?\s+(?:Save|Resume|Tick))\b|(?i)--output(?:=|\s))'
    for ($i = $startIdx; $i -lt $entries.Count; $i++) {
      $entry = $entries[$i]
      if ([string]$entry.Role -ne 'assistant' -or $null -eq $entry.ToolCalls) { continue }
      foreach ($tc in @($entry.ToolCalls)) {
        $tName = [string]$tc.Name
        if ($tName -in @('edit_file', 'write_file', 'Write', 'Edit', 'MultiEdit', 'NotebookEdit', 'apply_patch', 'ApplyPatch')) {
          $hasMutatingTool = $true; break
        }
        if ($tName -in @('run_command', 'Bash', 'shell', 'exec_command')) {
          $cmdText = ''
          if ($null -ne $tc.Args) {
            foreach ($cp in @('CommandLine', 'command', 'cmd')) {
              if ($tc.Args.PSObject.Properties[$cp] -and (-not [string]::IsNullOrWhiteSpace([string]$tc.Args.$cp))) {
                $cmdText = [string]$tc.Args.$cp; break
              }
            }
          }
          $isSafeReadOnlyCmd = $false
          $sanitizedCmd = $cmdText -replace '(?i)\b2>\s*(?:&1|\$null|/dev/null)\b', ''
          if (-not [string]::IsNullOrWhiteSpace($sanitizedCmd) -and ($sanitizedCmd -notmatch '>') -and ($sanitizedCmd -notmatch $writeShellPattern)) {
            $segments = @($sanitizedCmd -split '(?:\s*;\s*|\s*&&\s*)' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
            if ($segments.Count -gt 0) {
              $allReadOnly = $true
              foreach ($seg in $segments) {
                $pipeParts = @($seg -split '\|')
                if ($pipeParts[0] -notmatch $readOnlyShellSegment) { $allReadOnly = $false; break }
                for ($pi = 1; $pi -lt $pipeParts.Count; $pi++) {
                  if (($pipeParts[$pi] -match '[{}]') -or ($pipeParts[$pi] -notmatch $readOnlyPipeFilter)) {
                    $allReadOnly = $false; break
                  }
                }
                if (-not $allReadOnly) { break }
              }
              $isSafeReadOnlyCmd = $allReadOnly
            }
          }
          if (-not $isSafeReadOnlyCmd) {
            $hasMutatingTool = $true; break
          }
        }
        if ($tName -eq 'call_mcp_tool' -and $null -ne $tc.Args -and $tc.Args.PSObject.Properties['ToolName']) {
          if ([string]$tc.Args.ToolName -match $mcpVerbPattern) {
            $hasMutatingTool = $true; break
          }
        } elseif ($tName -match $mcpVerbPattern) {
          $hasMutatingTool = $true; break
        }
      }
      if ($hasMutatingTool) { break }
    }
    if (-not $hasMutatingTool) { $readOnlyTurn = $true }
  }
}

$reminders = @()
foreach ($task in $owned) {
  if ($task.state -eq 'working') {
    $result = (& $helper Tick -Task $task.task -Root $rootPath -Data $sample) | ConvertFrom-Json -AsHashtable
    if ($result.trigger -ne 'none') { $reminders += "$($task.task) [$($result.trigger)]" }
  }
  if ($Event -eq 'Stop' -and -not $sample.warning -and -not $readOnlyTurn) {
    $check = (& $helper Check -Task $task.task -Root $rootPath) | ConvertFrom-Json -AsHashtable
    if ($check.status -eq 'stale') { $reminders += "$($task.task) [workspace changed]" }
  }
}

if ($Event -eq 'Stop' -and -not $sample.warning -and -not $readOnlyTurn) {
  $gitDirty = @(& git --literal-pathspecs -C $rootPath -c core.quotePath=false status --porcelain=v1 --untracked-files=all --no-renames 2>$null)
  if ($LASTEXITCODE -eq 0 -and $gitDirty.Count -gt 0) {
    $dirtyPaths = @(foreach ($line in $gitDirty) {
      if ($line.Length -gt 3) {
        $rel = $line.Substring(3).Trim().Trim('"').Replace('\', '/')
        if ($rel -and $rel -notmatch '^\.dev/') { $rel }
      }
    })
    $dirtySensitive = @($dirtyPaths | Where-Object { (Get-PrintWorkSensitiveZone $_) -ne '' })
    $dirtyProducts = @($dirtyPaths | Where-Object { $_ -match '^(server/(src|tests|migrations)|crates/|client/(src|tests)/)' })
    if ($dirtySensitive.Count -gt 0 -or $dirtyProducts.Count -ge 4) {
      $coveredSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
      foreach ($task in $tasks) {
        $chk = (& $helper Check -Task $task.task -Root $rootPath) | ConvertFrom-Json -AsHashtable
        if ($chk.status -in @('current', 'waiting')) {
          foreach ($cp in @($task.paths)) { [void]$coveredSet.Add([string]$cp) }
        } elseif ($chk.status -eq 'stale') {
          $driftSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
          foreach ($dp in @($chk.drift)) { [void]$driftSet.Add([string]$dp) }
          foreach ($cp in @($task.paths)) {
            if (-not $driftSet.Contains([string]$cp)) { [void]$coveredSet.Add([string]$cp) }
          }
        }
      }
      $uncoveredSens = @($dirtySensitive | Where-Object { -not $coveredSet.Contains($_) })
      $uncoveredProd = @($dirtyProducts | Where-Object { -not $coveredSet.Contains($_) })
      if ($uncoveredSens.Count -gt 0 -or $uncoveredProd.Count -ge 4) {
        $reminders += 'level1-dirty-workspace [checkpoint required]'
      }
    }
  }
}

if ($Event -eq 'StatusLine') {
  $limits = foreach ($entry in @(@('5h', $sample.five_hour_used_percent), @('7d', $sample.weekly_used_percent))) {
    if ($entry[1] -is [ValueType] -and $entry[1] -isnot [bool] -and $entry[1] -isnot [char] -and $entry[1] -ge 0 -and $entry[1] -le 100) {
      "$($entry[0]) $([math]::Round(100 - $entry[1], 1))% left"
    }
  }
  $parts = @('PrintWork') + @($limits)
  if ($reminders.Count) { $parts += 'checkpoint due' }
  Write-Output ($parts -join ' | ')
  return
}

$execNum = 0
if ($payload.ContainsKey('executionNum') -and $null -ne $payload['executionNum']) {
  [void][int]::TryParse([string]$payload['executionNum'], [ref]$execNum)
}
$retrying = ($payload.ContainsKey('stop_hook_active') -and $payload['stop_hook_active'] -eq $true) -or
            ($execNum -gt 1) -or
            ((-not $payload.ContainsKey('executionNum')) -and $payload.ContainsKey('continuationActive') -and [bool]$payload['continuationActive'])
$notIdle = ($Provider -eq 'gemini') -and $payload.ContainsKey('fullyIdle') -and (-not [bool]$payload['fullyIdle'])
$geminiNonStopTerm = ($Provider -eq 'gemini') -and ($Event -eq 'Stop') -and $payload.ContainsKey('terminationReason') -and ([string]$payload['terminationReason'] -ne 'NO_TOOL_CALL')
$message = if ($reminders.Count) {
  "PrintWork checkpoint due: $($reminders -join ', '). Record the current work, verification and next step with handoff.ps1 Save. If quota is low, start no new work and leave the task ready or waiting."
}
$block = $Event -eq 'Stop' -and $reminders.Count -gt 0 -and -not $retrying -and -not $notIdle -and -not $geminiNonStopTerm -and -not $sample.warning
Write-HookResult $message -Block:$block
