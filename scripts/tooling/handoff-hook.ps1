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

$raw = [Console]::In.ReadToEnd()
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
  Write-HookResult "PrintWork agent ID for handoff: $agent.$hint Read AGENTS.md. Before editing a task already in progress, run handoff.ps1 Check and verify ownership. Do not take over an unrelated task."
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

$reminders = @()
foreach ($task in $owned) {
  if ($task.state -eq 'working') {
    $result = (& $helper Tick -Task $task.task -Root $rootPath -Data $sample) | ConvertFrom-Json -AsHashtable
    if ($result.trigger -ne 'none') { $reminders += "$($task.task) [$($result.trigger)]" }
  }
  if ($Event -eq 'Stop' -and -not $sample.warning) {
    $check = (& $helper Check -Task $task.task -Root $rootPath) | ConvertFrom-Json -AsHashtable
    if ($check.status -eq 'stale') { $reminders += "$($task.task) [workspace changed]" }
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
$retrying = ($payload.ContainsKey('stop_hook_active') -and $payload['stop_hook_active'] -eq $true) -or ($execNum -gt 1)
$notIdle = ($Provider -eq 'gemini') -and $payload.ContainsKey('fullyIdle') -and (-not [bool]$payload['fullyIdle'])
$message = if ($reminders.Count) {
  "PrintWork checkpoint due: $($reminders -join ', '). Record the current work, verification and next step with handoff.ps1 Save. If quota is low, start no new work and leave the task ready or waiting."
}
$block = $Event -eq 'Stop' -and $reminders.Count -gt 0 -and -not $retrying -and -not $notIdle -and -not $sample.warning
Write-HookResult $message -Block:$block
