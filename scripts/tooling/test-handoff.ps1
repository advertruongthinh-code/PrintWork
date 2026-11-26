[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$pwsh = (Get-Process -Id $PID).Path
$script = Join-Path $PSScriptRoot 'handoff.ps1'
$hookScript = Join-Path $PSScriptRoot 'handoff-hook.ps1'
$dev = Join-Path (Join-Path $PSScriptRoot '../..') '.dev'
$fixture = Join-Path $dev ('handoff-test-' + [guid]::NewGuid().ToString('N'))

function Assert-That([bool]$condition, [string]$message) {
  if (-not $condition) { throw $message }
}

function Invoke-Handoff([string]$action, [hashtable]$body = @{}, [switch]$Fails) {
  $json = $body | ConvertTo-Json -Depth 10 -Compress
  $response = $json | & $pwsh -NoProfile -File $script $action -Task 'test-relay' -Root $fixture 2>&1
  if ($Fails) {
    Assert-That ($LASTEXITCODE -ne 0) "$action unexpectedly passed"
    return
  }
  if ($LASTEXITCODE -ne 0) { throw "$action failed: $response" }
  return ($response | Out-String | ConvertFrom-Json)
}

function Invoke-Hook([string]$provider, [string]$eventName, [hashtable]$body) {
  $json = $body | ConvertTo-Json -Depth 10 -Compress
  $response = $json | & $pwsh -NoProfile -File $hookScript -Provider $provider -Event $eventName -Root $fixture 2>&1
  if ($LASTEXITCODE -ne 0) { throw "$provider $eventName failed: $response" }
  return ($response | Out-String).Trim()
}

New-Item -ItemType Directory -Path $fixture -Force | Out-Null
try {
  git -C $fixture init -q
  git -C $fixture -c user.name=Fixture -c user.email=fixture@example.invalid commit -q --allow-empty -m Fixture
  if ($LASTEXITCODE -ne 0) { throw 'Cannot create the handoff fixture Git baseline' }
  $proof = Join-Path $fixture 'fixture.md'
  Set-Content -LiteralPath $proof -Value 'Review evidence'
  $body = @{
    expected_revision = 0
    agent = 'gemini:smoke'
    recipient = 'codex'
    state = 'working'
    reason = 'milestone'
    goal = 'Review fixture'
    scope = 'Only fixture.md'
    paths = @('fixture.md')
    done = 'Round 7 completed'
    next = 'Run round 8'
    verification = @(@{ command = 'fixture check'; result = 'pass'; evidence = '' })
    blocker = ''
    approval = ''
  }

  Assert-That ((Invoke-Handoff Check).status -eq 'missing') 'New tasks must be reported as missing'
  $incomplete = $body.Clone()
  $incomplete.Remove('next')
  Invoke-Handoff Save $incomplete -Fails
  $incomplete = $body.Clone()
  $incomplete.paths = @('../outside.txt')
  Invoke-Handoff Save $incomplete -Fails
  $incomplete.paths = @('.env')
  Invoke-Handoff Save $incomplete -Fails

  $saved = Invoke-Handoff Save $body
  Assert-That ($saved.checkpoint.revision -eq 1) 'First checkpoint must advance the revision'
  $geminiStart = Invoke-Hook gemini SessionStart @{ conversationId = 'smoke' } | ConvertFrom-Json
  Assert-That ($geminiStart.injectSteps[0].userMessage -match 'gemini:smoke.*test-relay') 'Gemini must expose the checkpoint'
  Invoke-Handoff Save $body -Fails
  Assert-That ((Invoke-Handoff Check).status -eq 'current') 'Failed saves must preserve the previous checkpoint'

  $fiveHour = Invoke-Handoff Tick @{ agent = 'gemini:smoke'; five_hour_used_percent = 81; weekly_used_percent = 10 }
  Assert-That ($fiveHour.trigger -eq 'quota_low') 'Five-hour threshold did not trigger'
  $weekly = Invoke-Handoff Tick @{ agent = 'gemini:smoke'; five_hour_used_percent = 10; weekly_used_percent = 80 }
  Assert-That ($weekly.trigger -eq 'quota_low') 'The exact weekly threshold did not trigger'
  $normal = Invoke-Handoff Tick @{ agent = 'gemini:smoke'; five_hour_used_percent = 79; weekly_used_percent = 79 }
  Assert-That ($normal.trigger -eq 'none') 'Healthy quotas must not trigger a handoff'
  $warning = Invoke-Handoff Tick @{ agent = 'gemini:smoke'; warning = $true }
  Assert-That ($warning.trigger -eq 'quota_warning') 'A quota warning must work without percentages'

  $pending = Invoke-Handoff Check
  Assert-That ($pending.observation.trigger -eq 'quota_warning') 'Agent interruption must leave a durable observation'
  $checkpointPath = Join-Path $fixture '.dev/handoff/test-relay/checkpoint.json'
  $old = $pending.checkpoint
  $old.saved_utc = [datetimeoffset]::UtcNow.AddMinutes(-21).ToString('o')
  $old | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $checkpointPath
  $oldObservation = $pending.observation
  $oldObservation.sampled_utc = $old.saved_utc
  $oldObservation.observed_utc = $old.saved_utc
  $observationPath = Join-Path $fixture '.dev/handoff/test-relay/observation.json'
  $oldObservation | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $observationPath
  $fallback = Invoke-Handoff Tick @{ agent = 'gemini:smoke' }
  Assert-That ($fallback.trigger -eq 'timer') 'Missing quota must fall back to the twenty-minute checkpoint'

  $oldObservation.sampled_utc = $old.saved_utc
  $oldObservation.observed_utc = $old.saved_utc
  $oldObservation | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $observationPath
  $geminiPre = Invoke-Hook gemini PreInvocation @{ conversationId = 'smoke' } | ConvertFrom-Json
  Assert-That ($geminiPre.injectSteps[0].userMessage -match 'test-relay \[timer\]') 'Gemini PreInvocation must surface timer reminder'

  Set-Content -LiteralPath $proof -Value 'Changed without another checkpoint'
  Assert-That ((Invoke-Handoff Check).status -eq 'stale') 'The same path with new bytes must invalidate the checkpoint'
  $geminiStop = Invoke-Hook gemini Stop @{ conversationId = 'smoke'; executionNum = 1 } | ConvertFrom-Json
  Assert-That ($geminiStop.decision -eq 'continue') 'Gemini must request a fresh checkpoint for workspace drift'
  Invoke-Handoff Resume @{ agent = 'codex:smoke'; expected_revision = 1; prior_agent_stopped = $true } -Fails
  $resumed = Invoke-Handoff Resume @{
    agent = 'codex:smoke'; expected_revision = 1; prior_agent_stopped = $true; reconciled = $true
  }
  Assert-That ($resumed.checkpoint.agent -eq 'codex:smoke') 'Interrupted handoff did not transfer ownership'
  Assert-That ($resumed.checkpoint.verification[0].result -eq 'stale') 'Reconciliation must invalidate old test results'
  $codexStart = Invoke-Hook codex SessionStart @{ session_id = 'smoke' } | ConvertFrom-Json
  Assert-That ($codexStart.hookSpecificOutput.additionalContext -match 'codex:smoke.*test-relay') 'Codex must expose the checkpoint'
  Invoke-Hook codex Failure @{ session_id = 'smoke'; error = 'Rate limit reached' } | Out-Null
  Assert-That ((Invoke-Handoff Check).observation.trigger -eq 'quota_warning') 'Provider failures must checkpoint immediately'
  Invoke-Handoff Resume @{ agent = 'claude:smoke'; expected_revision = 1; prior_agent_stopped = $true } -Fails
  $body.expected_revision = 2
  Invoke-Handoff Save $body -Fails

  $body.agent = 'codex:smoke'
  $body.recipient = 'claude'
  $body.state = 'waiting'
  $body.reason = 'handoff'
  $body.approval = 'Owner approval required'
  Invoke-Handoff Save $body | Out-Null
  Assert-That ((Invoke-Handoff Check).status -eq 'waiting') 'Approval dependencies must be visible'
  Invoke-Handoff Resume @{ agent = 'claude:smoke'; expected_revision = 3 } -Fails

  $body.expected_revision = 3
  $body.state = 'ready'
  $body.approval = 'Owner approved fixture continuation'
  Invoke-Handoff Save $body | Out-Null
  $received = Invoke-Handoff Resume @{ agent = 'claude:smoke'; expected_revision = 4 }
  Assert-That ($received.checkpoint.agent -eq 'claude:smoke') 'Claude did not receive the released task'
  $claudeStatus = Invoke-Hook claude StatusLine @{
    session_id = 'smoke'
    rate_limits = @{ five_hour = @{ used_percentage = 80 } }
  }
  Assert-That ($claudeStatus -match '5h 20% left.*checkpoint due') 'Claude must checkpoint at the 5-hour threshold'
  Assert-That ((Invoke-Handoff Check).observation.trigger -eq 'quota_low') 'Claude quota must persist an observation'
  Invoke-Hook claude Failure @{ session_id = 'smoke'; error = 'rate_limit' } | Out-Null
  $claudeStop = Invoke-Hook claude Stop @{ session_id = 'smoke'; stop_hook_active = $false } | ConvertFrom-Json
  Assert-That ($claudeStop.decision -eq 'block') 'Claude must request a fresh handoff on a quota warning'

  $emptyOut = ('' | & $pwsh -NoProfile -File $hookScript -Provider gemini -Event SessionStart 2>&1) | Out-String
  Assert-That ($LASTEXITCODE -eq 0 -and $emptyOut.Trim() -eq '{}') 'Empty stdin must return {} cleanly'
  $badOut = ('{bad' | & $pwsh -NoProfile -File $hookScript -Provider codex -Event Stop 2>&1) | Out-String
  Assert-That ($LASTEXITCODE -eq 0 -and $badOut.Trim() -eq '{}') 'Malformed JSON stdin must return {} cleanly'

  $geminiMidStop = Invoke-Hook gemini Stop @{ conversationId = 'smoke'; executionNum = 1; fullyIdle = $false } | ConvertFrom-Json
  Assert-That ($null -eq $geminiMidStop.PSObject.Properties['decision']) 'Gemini Stop with fullyIdle=false must not block'

  $crossShellOut = ('{"session_id":"smoke"}' | & $pwsh -NoProfile -ExecutionPolicy Bypass -Command "& (Join-Path (git rev-parse --show-toplevel) 'scripts/tooling/handoff-hook.ps1') -Provider codex -Event SessionStart" 2>&1) | Out-String
  Assert-That ($LASTEXITCODE -eq 0 -and $crossShellOut -match 'codex:smoke') 'Cross-shell hook invocation must pass stdin JSON cleanly'

  Write-Output 'PASS handoff lifecycle, quota thresholds, and recovery'
} finally {
  if (Test-Path -LiteralPath $fixture) {
    $resolved = (Resolve-Path -LiteralPath $fixture).Path
    $parent = (Resolve-Path -LiteralPath $dev).Path
    if ((Split-Path -Parent $resolved) -ne $parent -or (Split-Path -Leaf $resolved) -notmatch '^handoff-test-[a-f0-9]{32}$') {
      throw 'Refusing cleanup outside the handoff fixture'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
  }
}
