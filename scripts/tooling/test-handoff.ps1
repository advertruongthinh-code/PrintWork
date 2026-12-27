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

function Invoke-Handoff([string]$action, [hashtable]$body = @{}, [switch]$Fails, [string]$TaskName = 'test-relay', [switch]$ViaStdin) {
  if ($ViaStdin) {
    $json = $body | ConvertTo-Json -Depth 10 -Compress
    $response = $json | & $pwsh -NoProfile -File $script $action -Task $TaskName -Root $fixture 2>&1
    if ($Fails) {
      Assert-That ($LASTEXITCODE -ne 0) "$action ($TaskName) unexpectedly passed"
      return
    }
    if ($LASTEXITCODE -ne 0) { throw "$action ($TaskName) failed: $response" }
    $text = ($response | Out-String).Trim()
    try { return ($text | ConvertFrom-Json) } catch { throw "$action ($TaskName) invalid JSON: $text" }
  }
  $cloned = if ($action -in @('Check', 'List')) { $null } else { ($body | ConvertTo-Json -Depth 10 -Compress | ConvertFrom-Json -AsHashtable) }
  if ($Fails) {
    $failed = $false
    try {
      if ($null -eq $cloned) {
        $null = & $script $action -Task $TaskName -Root $fixture
      } else {
        $null = & $script $action -Task $TaskName -Root $fixture -Data $cloned
      }
    } catch {
      $failed = $true
    }
    Assert-That $failed "$action ($TaskName) unexpectedly passed"
    return
  }
  $response = if ($null -eq $cloned) {
    & $script $action -Task $TaskName -Root $fixture
  } else {
    & $script $action -Task $TaskName -Root $fixture -Data $cloned
  }
  $text = ($response | Out-String).Trim()
  try { return ($text | ConvertFrom-Json) } catch { throw "$action ($TaskName) invalid JSON: $text" }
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

  $saved = Invoke-Handoff Save $body -ViaStdin
  Assert-That ($saved.checkpoint.revision -eq 1) 'First checkpoint must advance the revision'
  Assert-That ($saved.checkpoint.workspace.head -match '^[0-9a-f]{40,64}$' -and $saved.checkpoint.workspace.head -ne $saved.checkpoint.workspace.branch) 'workspace.head must record a full commit SHA distinct from branch'
  $geminiStart = Invoke-Hook gemini SessionStart @{ conversationId = 'smoke' } | ConvertFrom-Json
  Assert-That ($geminiStart.injectSteps[0].userMessage -match '(?s)gemini:smoke.*test-relay') 'Gemini must expose the checkpoint'
  Assert-That ($geminiStart.injectSteps[0].userMessage -match 'GitHub issues unavailable') 'A repository without GitHub must say issues are unavailable'
  $issue = { param($n, $title, $labels, $when) @{ number = $n; title = $title; updatedAt = $when; labels = @($labels | ForEach-Object { @{ name = $_ } }) } }
  $view = (& $script Overview -Root $fixture -Data @{ issues = @(
        (& $issue 1 'older' @('type:qa') '2026-12-06T10:00:00Z'), (& $issue 2 'newer' @('type:qa') ([datetime]'2027-01-05T10:00:00Z')), (& $issue 3 'broken' @('type:bug') '2025-01-01'),
        (& $issue 4 'running' @('status:doing') '2026-01-01'), (& $issue 5 'waiting' @('status:needs-owner', 'status:doing') '2026-01-01'),
        (& $issue 6 'record' @('type:adr') '2026-01-01'), (& $issue 7 'bare' @() '2024-01-01')) } | Out-String) | ConvertFrom-Json
  Assert-That (($view.next -join '|') -eq '#3 broken|#2 newer|#1 older|#7 bare') 'Overview must list bugs first, then newest, without records or active work'
  Assert-That (($view.doing -join '|') -eq '#4 running' -and ($view.needs_owner -join '|') -eq '#5 waiting') 'Overview must separate work in progress from work waiting for the owner'
  $secret = (& $script Overview -Root $fixture -Data @{ issues = @((& $issue 8 ('leak Bearer secret-token-1234567890 ' + ('x' * 300)) @() '2026-01-01')) } | Out-String) | ConvertFrom-Json
  Assert-That ($secret.next[0] -notmatch 'secret-token' -and $secret.next[0].Length -lt 120) 'Overview must redact and cap issue titles'
  Assert-That ($view.checkpoints[0].task -eq 'test-relay' -and $view.checkpoints[0].status -eq 'current') 'Overview must report the newest checkpoint with its drift status'
  # Card numbers and expiry: a checkpoint of a closed card or of a deleted branch no longer describes live work, unless it
  # is working (it still holds its paths).
  $cardBody = $body.Clone(); $cardBody.paths = @('card.md'); $cardBody.card = '175'; $cardBody.state = 'waiting'; $cardBody.blocker = 'test'
  Assert-That ((Invoke-Handoff Save $cardBody -TaskName 'card-task').checkpoint.card -eq '#175') 'Save must store the card as #<n>'
  $badCard = $body.Clone(); $badCard.paths = @('card-bad.md'); $badCard.card = 'abc'
  Invoke-Handoff Save $badCard -Fails -TaskName 'card-bad'
  $badCard.card = '#1234567890'
  Invoke-Handoff Save $badCard -Fails -TaskName 'card-bad'
  $moved = $cardBody.Clone(); $moved.Remove('card'); $moved.expected_revision = 1; $moved.task_source = 'gh:176:doing:alice'
  Assert-That ((Invoke-Handoff Save $moved -TaskName 'card-task').checkpoint.card -eq '#176') 'A new gh task_source must move the card'
  $kept = $cardBody.Clone(); $kept.Remove('card'); $kept.expected_revision = 2
  Assert-That ((Invoke-Handoff Save $kept -TaskName 'card-task').checkpoint.card -eq '#176') 'A save without card or task_source keeps the card'
  $back = $cardBody.Clone(); $back.expected_revision = 3; $back.task_source = 'gh:175:doing:alice'
  $null = Invoke-Handoff Save $back -TaskName 'card-task'
  $clash = $back.Clone(); $clash.expected_revision = 4; $clash.task_source = 'gh:999:doing:alice'
  Invoke-Handoff Save $clash -Fails -TaskName 'card-task'
  $openView = (& $script Overview -Root $fixture -Data @{ issues = @((& $issue 175 'card' @('status:doing') '2026-01-01')) } | Out-String) | ConvertFrom-Json
  Assert-That (@($openView.checkpoints | Where-Object { $_.task -eq 'card-task' -and $_.card -eq '#175' }).Count -eq 1) 'Overview must show the checkpoint of an open card with its number'
  $closedView = (& $script Overview -Root $fixture -Data @{ issues = @() } | Out-String) | ConvertFrom-Json
  Assert-That (@($closedView.checkpoints | Where-Object task -eq 'card-task').Count -eq 0 -and $closedView.expired_checkpoints -eq 1) 'Overview must hide the checkpoint of a closed card'
  $baseBranch = [string](git -C $fixture rev-parse --abbrev-ref HEAD)
  git -C $fixture switch -q -c merged-branch
  $branchBody = $body.Clone(); $branchBody.paths = @('branch.md')
  $null = Invoke-Handoff Save $branchBody -TaskName 'branch-task'
  git -C $fixture switch -q $baseBranch
  git -C $fixture branch -q -D merged-branch
  $reuse = $body.Clone(); $reuse.paths = @('branch.md')
  Invoke-Handoff Save $reuse -Fails -TaskName 'branch-reuse'
  git -C $fixture switch -q -c pushed-branch
  git -C $fixture config branch.pushed-branch.remote .
  git -C $fixture config branch.pushed-branch.merge refs/heads/deleted-upstream
  $pushedBody = $body.Clone(); $pushedBody.paths = @('pushed.md'); $pushedBody.state = 'waiting'; $pushedBody.blocker = 'test'
  $null = Invoke-Handoff Save $pushedBody -TaskName 'pushed-task'
  git -C $fixture switch -q $baseBranch
  $goneView = (& $script Overview -Root $fixture -Data @{ issues = @((& $issue 175 'card' @() '2026-01-01')) } | Out-String) | ConvertFrom-Json
  Assert-That (@($goneView.checkpoints | Where-Object task -eq 'branch-task').Count -eq 1) 'Overview must keep a working checkpoint of a deleted branch'
  Assert-That (@($goneView.checkpoints | Where-Object task -eq 'pushed-task').Count -eq 0 -and $goneView.expired_checkpoints -eq 1) 'Overview must hide the checkpoint of a branch whose upstream is gone'
  Assert-That (@($goneView.checkpoints | Where-Object task -eq 'card-task').Count -eq 1) 'Overview must keep live checkpoints'
  $digest = (& $script Digest -Root $fixture -Task 'branch-task' | Out-String) | ConvertFrom-Json
  Assert-That ($digest.checkpoints[0].expired -eq 'branch_deleted' -and -not (@($digest.next_actions) -match 'Resume -Task branch-task')) 'Digest must mark an expired checkpoint and not offer to resume it'
  $hookStart = (Invoke-Hook gemini SessionStart @{ conversationId = 'smoke' } | ConvertFrom-Json).injectSteps[0].userMessage
  Assert-That ($hookStart -match 'card-task #175 \[' -and $hookStart -match 'Hidden: 1 expired checkpoint') 'The session-start overview must show the card and how many checkpoints it hid'
  foreach ($extra in 'card-task', 'branch-task', 'branch-reuse', 'pushed-task', 'card-bad') { Remove-Item -LiteralPath (Join-Path $fixture ".dev/handoff/$extra") -Recurse -Force -ErrorAction SilentlyContinue }
  Invoke-Handoff Save $body -Fails
  Assert-That ((Invoke-Handoff Check).status -eq 'current') 'Failed saves must preserve the previous checkpoint'

  $fiveHour = Invoke-Handoff Tick @{ agent = 'gemini:smoke'; five_hour_used_percent = 81; weekly_used_percent = 10 }
  Assert-That ($fiveHour.trigger -eq 'quota_low') 'Five-hour threshold did not trigger'
  $fiveHourCooldown = Invoke-Handoff Tick @{ agent = 'gemini:smoke'; five_hour_used_percent = 82; weekly_used_percent = 10 }
  Assert-That ($fiveHourCooldown.trigger -eq 'none') 'Repeated quota_low within cooldown must not spam'
  $fiveHourCooldown3 = Invoke-Handoff Tick @{ agent = 'gemini:smoke'; five_hour_used_percent = 83; weekly_used_percent = 10 }
  Assert-That ($fiveHourCooldown3.trigger -eq 'none') 'Third quota_low tick within cooldown must not oscillate'
  $normal = Invoke-Handoff Tick @{ agent = 'gemini:smoke'; five_hour_used_percent = 79; weekly_used_percent = 79 }
  Assert-That ($normal.trigger -eq 'none') 'Healthy quotas must not trigger a handoff'
  $weekly = Invoke-Handoff Tick @{ agent = 'gemini:smoke'; five_hour_used_percent = 10; weekly_used_percent = 80 }
  Assert-That ($weekly.trigger -eq 'quota_low') 'The exact weekly threshold did not trigger'
  $normal2 = Invoke-Handoff Tick @{ agent = 'gemini:smoke'; five_hour_used_percent = 79; weekly_used_percent = 79 }
  Assert-That ($normal2.trigger -eq 'none') 'Healthy quotas must clear quota_low'

  $warning = Invoke-Handoff Tick @{ agent = 'gemini:smoke'; warning = $true }
  Assert-That ($warning.trigger -eq 'quota_warning') 'A quota warning must work without percentages'
  $warningCooldown = Invoke-Handoff Tick @{ agent = 'gemini:smoke'; warning = $true }
  Assert-That ($warningCooldown.trigger -eq 'none') 'Repeated quota_warning within cooldown must not spam'
  $warningWithPct = Invoke-Handoff Tick @{ agent = 'gemini:smoke'; warning = $true; five_hour_used_percent = 50 }
  Assert-That ($warningWithPct.trigger -eq 'none') 'Quota warning with healthy percentage sample during cooldown must not clear and re-trigger'
  $noSampleFollowup = Invoke-Handoff Tick @{ agent = 'gemini:smoke' }
  Assert-That ($noSampleFollowup.trigger -eq 'none') 'Missing-sample Tick must not re-trigger sticky quota_warning'

  $geminiPre = Invoke-Hook gemini PreInvocation @{ conversationId = 'smoke' } | ConvertFrom-Json
  Assert-That ($null -eq $geminiPre.PSObject.Properties['injectSteps']) 'PreInvocation must not inject mid-turn userMessage'
  $codexPost = Invoke-Hook codex PostToolUse @{ session_id = 'smoke' } | ConvertFrom-Json
  Assert-That ($null -eq $codexPost.PSObject.Properties['hookSpecificOutput']) 'PostToolUse must not inject mid-turn context'
  $codexInt = Invoke-Hook codex Interrupt @{ session_id = 'smoke' } | ConvertFrom-Json
  Assert-That ($null -eq $codexInt.PSObject.Properties['decision']) 'Interrupt hook must not block'
  $codexHealthyPost = Invoke-Hook codex Failure @{ session_id = 'smoke'; status = 'completed'; error = $null } | ConvertFrom-Json
  Assert-That ($null -eq $codexHealthyPost.PSObject.Properties['decision']) 'PostModelRequest without error must not block'
  $sessAfterHealthy = (Get-Content -LiteralPath (Join-Path (Join-Path $fixture '.dev') 'handoff/sessions.json') -Raw | ConvertFrom-Json).sessions | Where-Object { $_.agent -eq 'codex:smoke' } | Select-Object -First 1
  Assert-That ($sessAfterHealthy.last_event -ne 'Failure') 'PostModelRequest without error must not mark last_event as Failure'
  $codexFail = Invoke-Hook codex Failure @{ session_id = 'smoke'; error = 'Rate limit reached with Bearer secret-token-1234567890 and AD_PASSWORD=mySecret99' } | ConvertFrom-Json
  Assert-That ($null -eq $codexFail.PSObject.Properties['decision']) 'Failure hook must not block'
  $sessAfterFail = (Get-Content -LiteralPath (Join-Path (Join-Path $fixture '.dev') 'handoff/sessions.json') -Raw | ConvertFrom-Json).sessions | Where-Object { $_.agent -eq 'codex:smoke' } | Select-Object -First 1
  Assert-That ($sessAfterFail.last_event -eq 'Failure' -and $sessAfterFail.last_error -match 'Bearer \[REDACTED\]' -and $sessAfterFail.last_error -match 'AD_PASSWORD=\[REDACTED\]') 'sessions.json must redact secrets in last_error'
  foreach ($request in @(
    @{ status = 'failed'; event = 'Failure'; expectedError = 'Codex model request failed without error details.' },
    @{ status = 'cancelled'; event = 'Cancelled'; expectedError = 'Codex model request was cancelled.' }
  )) {
    $reply = Invoke-Hook codex Failure @{ session_id = 'smoke'; status = $request.status; error = $null } | ConvertFrom-Json
    $record = (Get-Content -LiteralPath (Join-Path $fixture '.dev/handoff/sessions.json') -Raw | ConvertFrom-Json).sessions | Where-Object { $_.agent -eq 'codex:smoke' } | Select-Object -First 1
    Assert-That ($null -eq $reply.PSObject.Properties['decision'] -and $record.last_event -eq $request.event -and $record.last_error -eq $request.expectedError) "PostModelRequest must record $($request.status) without interrupting the turn"
  }

  Set-Content -LiteralPath $proof -Value 'Changed without another checkpoint'
  Assert-That ((Invoke-Handoff Check).status -eq 'stale') 'The same path with new bytes must invalidate the checkpoint'
  $geminiStop = Invoke-Hook gemini Stop @{ conversationId = 'smoke'; executionNum = 1 } | ConvertFrom-Json
  Assert-That ($null -eq $geminiStop.PSObject.Properties['decision']) 'Non-Level-1 stale workspace must not trigger Stop loop'

  Invoke-Handoff Resume @{ agent = 'codex:smoke'; prior_agent_stopped = $false } -Fails
  Invoke-Handoff Resume @{ agent = 'codex:smoke'; reconciled = $false } -Fails
  $resumed = Invoke-Handoff Resume @{ agent = 'codex:smoke' }
  Assert-That ($resumed.checkpoint.agent -eq 'codex:smoke') 'Frictionless Resume did not transfer ownership'
  Assert-That ($resumed.checkpoint.verification[0].result -eq 'stale') 'Resume with drift must invalidate old test results'
  $refreshedAfterResume = Invoke-Handoff Refresh @{ agent = 'codex:smoke'; done = 'Continued after frictionless Resume' }
  Assert-That ($refreshedAfterResume.checkpoint.reason -eq 'resume' -and $refreshedAfterResume.checkpoint.revision -eq 3) 'Refresh after Resume must accept reason=resume'

  $codexStart = Invoke-Hook codex SessionStart @{ session_id = 'smoke' } | ConvertFrom-Json
  Assert-That ($codexStart.hookSpecificOutput.additionalContext -match 'handoff\.ps1 Digest -ExcludeAgent codex:smoke') 'SessionStart on dirty workspace must surface valid Digest -ExcludeAgent command'
  $excludeOut = ('' | & $pwsh -NoProfile -File $script Digest -Root $fixture -ExcludeAgent 'codex:smoke' | Out-String).Trim() | ConvertFrom-Json
  Assert-That ($null -eq $excludeOut.session -or $excludeOut.session.agent -ne 'codex:smoke') 'Digest -ExcludeAgent must never return the excluded agent'
  Assert-That ((@($excludeOut.next_actions) -join "`n") -notmatch '-Data @\{') 'Digest next_actions must not emit unbindable -File -Data @{...}'
  Assert-That ((@($excludeOut.next_actions) -join "`n") -match 'pwsh -File scripts/tooling/handoff\.ps1 Resume -Task test-relay') 'Digest next_actions must emit stdin-piped Resume command'

  $longErrPadding = 'x' * 310
  $geminiTx = Join-Path $fixture 'gemini-tx.jsonl'
  $geminiTxLines = @(
    (@{ source = 'USER'; content = 'PrintWork agent ID: gemini:g1. Read AGENTS.md.' } | ConvertTo-Json -Compress -Depth 6),
    (@{ source = 'USER'; content = 'Fix migration 0007 and "password": "topsecret123" and https://alice:pass99@db.internal/pw' } | ConvertTo-Json -Compress -Depth 6),
    (@{ source = 'MODEL'; type = 'PLANNER_RESPONSE'; content = 'Working on migration with Bearer my-secret-bearer-token-999' } | ConvertTo-Json -Compress -Depth 6),
    (@{ source = 'MODEL'; type = 'PLANNER_RESPONSE'; tool_calls = @(
      @{ name = 'edit_file'; args = @{ Path = (Join-Path $fixture 'fixture.md') } },
      @{ name = 'mcp__printwork-toolchain_serena__replace_symbol_body'; args = @{ relative_path = 'fixture.md' } },
      @{ name = 'edit_file'; args = @{ Path = 'C:\Windows\System32\drivers\etc\hosts' } },
      @{ name = 'edit_file'; args = @{ Path = ([IO.Path]::GetFullPath((Join-Path $fixture '../outside-hosts'))) } }
    ) } | ConvertTo-Json -Compress -Depth 6),
    (@{ source = 'MODEL'; type = 'GENERIC'; status = 'ERROR'; content = ($longErrPadding + " -----BEGIN RSA PRIVATE KEY-----`nMIIEowIBAAKCAQEA`nLINE2SECRET sk-proj-abcdef1234567890abcdef") } | ConvertTo-Json -Compress -Depth 6)
  )
  Set-Content -LiteralPath $geminiTx -Value $geminiTxLines -Encoding UTF8
  [void](Invoke-Hook gemini SessionStart @{ conversationId = 'g1'; transcriptPath = $geminiTx })
  [void](Invoke-Hook gemini Failure @{ conversationId = 'g1'; error = '429 quota reached' })
  $digestGemini = Invoke-Handoff Digest @{ agent = 'gemini:g1' }
  Assert-That ($digestGemini.session.transcript_read -eq $true) 'Digest must read Gemini transcript'
  Assert-That ($digestGemini.transcript.recent_user_requests.Count -eq 1 -and $digestGemini.transcript.recent_user_requests[0] -match '\[REDACTED\]' -and $digestGemini.transcript.recent_user_requests[0] -notmatch 'topsecret123' -and $digestGemini.transcript.recent_user_requests[0] -notmatch 'pass99') 'Digest must skip onboarding prompt and redact JSON password and URL credentials'
  Assert-That ($digestGemini.transcript.last_assistant_messages[0] -match 'Bearer \[REDACTED\]') 'Digest must redact Bearer token'
  Assert-That (($digestGemini.transcript.recent_touched_files -contains 'fixture.md') -and ($digestGemini.transcript.recent_touched_files.Count -eq 1)) 'Digest must extract in-repo files and exclude out-of-repo paths'
  Assert-That ($digestGemini.transcript.recent_tool_errors[0] -notmatch 'MIIEowIBAAKCAQEA' -and $digestGemini.transcript.recent_tool_errors[0] -notmatch 'LINE2SECRET' -and $digestGemini.transcript.recent_tool_errors[0] -notmatch 'sk-proj-') 'Digest must redact secrets even past 300 chars and multi-line truncated PEM blocks'

  $claudeTx = Join-Path $fixture 'claude-tx.jsonl'
  $claudeTxLines = @(
    (@{ type = 'user'; message = @{ content = @(@{ type = 'text'; text = 'Review server/src/domain.rs' }) } } | ConvertTo-Json -Compress -Depth 6),
    (@{ type = 'assistant'; message = @{ content = @(@{ type = 'tool_use'; name = 'Edit'; input = @{ file_path = 'fixture.md' } }, @{ type = 'text'; text = 'Inspected domain.rs' }) } } | ConvertTo-Json -Compress -Depth 6),
    (@{ type = 'user'; message = @{ content = @(@{ type = 'tool_result'; is_error = $true; content = 'clippy failed on line 10' }) } } | ConvertTo-Json -Compress -Depth 6)
  )
  Set-Content -LiteralPath $claudeTx -Value $claudeTxLines -Encoding UTF8
  [void](Invoke-Hook claude SessionStart @{ session_id = 'c1'; transcript_path = $claudeTx })
  $digestClaude = Invoke-Handoff Digest @{ agent = 'claude:c1' }
  Assert-That ($digestClaude.session.transcript_read -eq $true -and $digestClaude.transcript.recent_tool_errors[0] -match 'clippy failed') 'Digest must parse Claude Code transcript'

  $codexTx = Join-Path $fixture 'codex-tx.jsonl'
  $codexTxLines = @(
    (@{ type = 'event_msg'; payload = @{ type = 'user_message'; message = 'Run cargo test' } } | ConvertTo-Json -Compress -Depth 6),
    (@{ type = 'response_item'; payload = @{ type = 'custom_tool_call'; name = 'apply_patch'; input = "*** Update File: fixture.md`n@@`n-a`n+b" } } | ConvertTo-Json -Compress -Depth 6),
    (@{ type = 'response_item'; payload = @{ type = 'custom_tool_call_output'; output = 'exit code 101 connection closed' } } | ConvertTo-Json -Compress -Depth 6)
  )
  Set-Content -LiteralPath $codexTx -Value $codexTxLines -Encoding UTF8
  [void](Invoke-Hook codex SessionStart @{ session_id = 'x1'; transcript_path = $codexTx })
  $digestCodex = Invoke-Handoff Digest @{ agent = 'codex:x1' }
  Assert-That ($digestCodex.session.transcript_read -eq $true -and ($digestCodex.transcript.recent_touched_files -contains 'fixture.md')) 'Digest must parse Codex transcript'

  # Bare Digest (no -Data) after new SessionStart must select previous non-SessionStart session (gemini:g1) instead of empty SessionStart.
  $newStartTx = Join-Path $fixture 'new-start.jsonl'
  Set-Content -LiteralPath $newStartTx -Value (@(@{ source = 'USER'; content = 'hello' } | ConvertTo-Json -Compress)) -Encoding UTF8
  [void](Invoke-Hook gemini SessionStart @{ conversationId = 'g2'; transcriptPath = $newStartTx })
  $bareDigest = Invoke-Handoff Digest
  Assert-That ($bareDigest.session.agent -eq 'gemini:g1') 'Bare Digest must prefer previous active session over brand-new SessionStart'

  # Unsafe paths (.env, .key.jsonl, UNC) must be refused by Digest.
  $envFake = Join-Path $fixture '.env'
  Set-Content -LiteralPath $envFake -Value 'SECRET=do_not_read'
  [void](Invoke-Hook codex SessionStart @{ session_id = 'bad1'; transcript_path = $envFake })
  $digestBad = Invoke-Handoff Digest @{ agent = 'codex:bad1' }
  Assert-That ($digestBad.session.transcript_read -eq $false) 'Digest must refuse non-.jsonl transcript paths'
  $keyJsonl = Join-Path $fixture 'signing.key.jsonl'
  Set-Content -LiteralPath $keyJsonl -Value '{}'
  [void](Invoke-Hook codex SessionStart @{ session_id = 'bad2'; transcript_path = $keyJsonl })
  $digestKey = Invoke-Handoff Digest @{ agent = 'codex:bad2' }
  Assert-That ($digestKey.session.transcript_read -eq $false) 'Digest must refuse .key.jsonl sensitive paths'
  [void](Invoke-Hook codex SessionStart @{ session_id = 'bad3'; transcript_path = '\\evil-host\share\trace.jsonl' })
  $digestUnc = Invoke-Handoff Digest @{ agent = 'codex:bad3' }
  Assert-That ($digestUnc.session.transcript_read -eq $false) 'Digest must refuse UNC transcript paths'

  $body.expected_revision = 3
  Invoke-Handoff Save $body -Fails

  $body.expected_revision = 3
  $body.agent = 'codex:smoke'
  $body.recipient = 'claude'
  $body.state = 'waiting'
  $body.reason = 'handoff'
  $body.approval = 'Owner approval required'
  Invoke-Handoff Save $body | Out-Null
  Assert-That ((Invoke-Handoff Check).status -eq 'waiting') 'Approval dependencies must be visible'
  Invoke-Handoff Resume @{ agent = 'claude:smoke'; expected_revision = 4 } -Fails

  $body.expected_revision = 4
  $body.state = 'ready'
  $body.approval = 'Owner approved fixture continuation'
  Invoke-Handoff Save $body | Out-Null
  $received = Invoke-Handoff Resume @{ agent = 'claude:smoke'; expected_revision = 5 }
  Assert-That ($received.checkpoint.agent -eq 'claude:smoke') 'Claude did not receive the released task'
  $claudeStatus = Invoke-Hook claude StatusLine @{
    session_id = 'smoke'
    rate_limits = @{ five_hour = @{ used_percentage = 80 } }
  }
  Assert-That ($claudeStatus -match '5h 20% left.*quota low') 'Claude StatusLine must display quota low at 80% used'

  $emptyOut = ('' | & $pwsh -NoProfile -File $hookScript -Provider gemini -Event SessionStart 2>&1) | Out-String
  Assert-That ($LASTEXITCODE -eq 0 -and $emptyOut.Trim() -eq '{}') 'Empty stdin must return {} cleanly'
  $badOut = ('{bad' | & $pwsh -NoProfile -File $hookScript -Provider codex -Event Stop 2>&1) | Out-String
  Assert-That ($LASTEXITCODE -eq 0 -and $badOut.Trim() -eq '{}') 'Malformed JSON stdin must return {} cleanly'

  $geminiMidStop = Invoke-Hook gemini Stop @{ conversationId = 'smoke'; executionNum = 1; fullyIdle = $false } | ConvertFrom-Json
  Assert-That ($null -eq $geminiMidStop.PSObject.Properties['decision']) 'Gemini Stop with fullyIdle=false must not block'

  $crossShellOut = ('{"session_id":"smoke"}' | & $pwsh -NoProfile -ExecutionPolicy Bypass -Command "& (Join-Path (git rev-parse --show-toplevel) 'scripts/tooling/handoff-hook.ps1') -Provider codex -Event SessionStart -Root '$fixture'" 2>&1) | Out-String
  Assert-That ($LASTEXITCODE -eq 0 -and $crossShellOut -match 'codex:smoke') 'Cross-shell hook invocation must pass stdin JSON cleanly'

  # Test substantive content enforcement (reject lazy placeholders like "ok" / "done").
  $lazyBody = @{
    expected_revision = 0
    agent = 'gemini:lazy'
    recipient = ''
    state = 'working'
    reason = 'start'
    goal = 'Review fixture'
    scope = 'Only fixture.md'
    paths = @('other.md')
    done = 'done'
    next = 'Run round 8'
    verification = @(@{ command = 'fixture check'; result = 'pass'; evidence = '' })
    blocker = ''
    approval = ''
  }
  Set-Content -LiteralPath (Join-Path $fixture 'other.md') -Value 'Other content'
  Invoke-Handoff Save $lazyBody -Fails -TaskName 'lazy-task'

  # Test Level 1 / sensitive-zone enforcement (Notion/owner_direct + approved SITEMAP spec + approval + collision guard).
  New-Item -ItemType Directory -Force -Path (Join-Path $fixture 'docs/designs') | Out-Null
  New-Item -ItemType Directory -Force -Path (Join-Path $fixture 'server/src') | Out-Null
  Set-Content -LiteralPath (Join-Path $fixture 'docs/designs/auth-spec.md') -Value '# Approved Auth Spec'
  Set-Content -LiteralPath (Join-Path $fixture 'docs/designs/draft-spec.md') -Value '# Draft Spec'
  Set-Content -LiteralPath (Join-Path $fixture 'docs/designs/SITEMAP.md') -Value @"
| Design | Status | Date | Note |
| --- | --- | --- | --- |
| [auth-spec.md](auth-spec.md) | approved | 2026-11-27 | Approved spec |
| [draft-spec.md](draft-spec.md) | draft | 2026-11-27 | Unapproved draft |
"@
  Set-Content -LiteralPath (Join-Path $fixture 'server/src/auth.rs') -Value '// auth'
  Set-Content -LiteralPath (Join-Path $fixture 'server/src/krb5_shim.c') -Value '// krb5'

  $sensBase = @{
    expected_revision = 0
    agent = 'gemini:sec1'
    recipient = ''
    state = 'working'
    reason = 'start'
    goal = 'Harden Kerberos session check'
    scope = 'Only server/src/auth.rs'
    paths = @('server/src/auth.rs')
    done = 'Surveyed auth module symbols'
    next = 'Update token validation and run verify'
    verification = @(@{ command = 'cargo test'; result = 'not_run'; evidence = '' })
    blocker = ''
    approval = ''
  }
  # Fails without task_source / design_spec / approval
  Invoke-Handoff Save $sensBase -Fails -TaskName 'sec-auth-1'

  # Rejects invalid GitHub issue task_source (issue 0)
  $badGh = $sensBase.Clone()
  $badGh.task_source = 'gh:0:doing:alice'
  $badGh.design_spec = 'docs/designs/auth-spec.md'
  $badGh.approval = 'Owner approved plan in session'
  Invoke-Handoff Save $badGh -Fails -TaskName 'sec-auth-1'

  # Fails with unapproved draft spec
  $unapproved = $sensBase.Clone()
  $unapproved.task_source = 'gh:42:doing:advertruongthinh-code'
  $unapproved.design_spec = 'docs/designs/draft-spec.md'
  $unapproved.approval = 'Owner approved plan in session'
  Invoke-Handoff Save $unapproved -Fails -TaskName 'sec-auth-1'

  # Passes with valid GitHub Issue doing source + approved spec + substantive approval
  $validSens = $unapproved.Clone()
  $validSens.design_spec = 'docs/designs/auth-spec.md'
  $savedSens = Invoke-Handoff Save $validSens -TaskName 'sec-auth-1'
  Assert-That ($savedSens.checkpoint.task_source -match '^gh:42:doing:') 'Sensitive task must persist gh task_source'

  # Blocks another agent trying to work concurrently in the same sensitive zone ('auth'), even on a different file!
  $collidingSens = @{
    expected_revision = 0
    agent = 'codex:sec2'
    recipient = ''
    state = 'working'
    reason = 'start'
    task_source = 'owner_direct:urgent hotfix'
    design_spec = 'docs/designs/auth-spec.md'
    goal = 'Touch krb5 shim concurrently'
    scope = 'Only server/src/krb5_shim.c'
    paths = @('server/src/krb5_shim.c')
    done = 'Checked krb5 shim symbols'
    next = 'Patch shim and test'
    verification = @(@{ command = 'cargo test'; result = 'not_run'; evidence = '' })
    blocker = ''
    approval = 'Owner approved hotfix in chat'
  }
  Invoke-Handoff Save $collidingSens -Fails -TaskName 'sec-auth-2'

  # Dirty sensitive file not covered by a fresh checkpoint blocks Stop hook.
  Set-Content -LiteralPath (Join-Path $fixture 'server/src/krb5_shim.c') -Value '// modified without checkpoint'
  $dirtyStop = Invoke-Hook gemini Stop @{ conversationId = 'unregistered'; executionNum = 1 } | ConvertFrom-Json
  Assert-That ($dirtyStop.decision -eq 'continue' -and $dirtyStop.reason -match 'level1-dirty-workspace') 'Uncovered dirty sensitive file must block Stop'

  # Refresh inherits existing fields, merges add_paths, increments revision, and rejects another agent.
  Set-Content -LiteralPath (Join-Path $fixture 'server/src/krb5_shim.c') -Value '// refreshed content'
  $refreshed = Invoke-Handoff Refresh @{
    agent     = 'gemini:sec1'
    add_paths = @('server/src/krb5_shim.c')
    done      = 'Refreshed krb5 shim checkpoint via Refresh'
  } -TaskName 'sec-auth-1' -ViaStdin
  Assert-That ($refreshed.checkpoint.revision -eq 2 -and $refreshed.checkpoint.goal -eq 'Harden Kerberos session check' -and ($refreshed.checkpoint.paths -contains 'server/src/krb5_shim.c')) 'Refresh must inherit fields, merge add_paths, and increment revision'
  Invoke-Handoff Refresh @{ agent = 'codex:other'; done = 'Should fail ownership check' } -Fails -TaskName 'sec-auth-1'

  # F5: Resuming a waiting checkpoint requires blocker_resolved=$true and clears blocker upon takeover.
  $waitSave = @{
    expected_revision = 2
    agent = 'gemini:sec1'
    recipient = ''
    state = 'waiting'
    reason = 'handoff'
    task_source = 'gh:42:doing:advertruongthinh-code'
    design_spec = 'docs/designs/auth-spec.md'
    goal = 'Harden Kerberos session check'
    scope = 'Only server/src/auth.rs'
    paths = @('server/src/auth.rs', 'server/src/krb5_shim.c')
    done = 'Handed off waiting on hardware QA'
    next = 'Run hardware QA and verify'
    verification = @(@{ command = 'cargo test'; result = 'pass'; evidence = '' })
    blocker = 'Waiting for owner QA confirmation'
    approval = 'Owner approved plan in session'
  }
  [void](Invoke-Handoff Save $waitSave -TaskName 'sec-auth-1')
  Invoke-Handoff Resume @{ expected_revision = 3; agent = 'codex:takeover' } -Fails -TaskName 'sec-auth-1'
  $resumedWait = Invoke-Handoff Resume @{ expected_revision = 3; agent = 'codex:takeover'; blocker_resolved = $true } -TaskName 'sec-auth-1'
  Assert-That ($resumedWait.checkpoint.revision -eq 4 -and $resumedWait.checkpoint.state -eq 'working' -and $resumedWait.checkpoint.agent -eq 'codex:takeover' -and $resumedWait.checkpoint.blocker -eq '') 'Resume on waiting with blocker_resolved=$true must take over and clear blocker'

  # Approval-only waiting checkpoint must NOT be bypassed by blocker_resolved=$true alone; requires new distinct approval.
  $approvalWait = $waitSave.Clone()
  $approvalWait.expected_revision = 4
  $approvalWait.agent = 'codex:takeover'
  $approvalWait.blocker = ''
  $approvalWait.approval = 'Owner approval required before prod cutover'
  [void](Invoke-Handoff Save $approvalWait -TaskName 'sec-auth-1')
  Invoke-Handoff Resume @{ expected_revision = 5; agent = 'gemini:sec2'; blocker_resolved = $true } -Fails -TaskName 'sec-auth-1'
  Invoke-Handoff Resume @{ expected_revision = 5; agent = 'gemini:sec2'; approval = 'Owner approval required before prod cutover' } -Fails -TaskName 'sec-auth-1'
  $resumedApp = Invoke-Handoff Resume @{ expected_revision = 5; agent = 'gemini:sec2'; approval = 'Owner explicitly approved cutover on 2026-12-01' } -TaskName 'sec-auth-1'
  Assert-That ($resumedApp.checkpoint.revision -eq 6 -and $resumedApp.checkpoint.state -eq 'working' -and $resumedApp.checkpoint.approval -eq 'Owner explicitly approved cutover on 2026-12-01') 'Approval-only waiting Resume must persist new approval evidence'

  Set-Content -LiteralPath (Join-Path $fixture 'server/src/auth.rs') -Value '// changed between fixture sessions'
  $rotation = Invoke-Handoff Resume @{ expected_revision = 6; agent = 'gemini:rotated-account' } -TaskName 'sec-auth-1'
  Assert-That ($rotation.checkpoint.revision -eq 7 -and $rotation.checkpoint.previous_agent -eq 'gemini:sec2' -and $rotation.checkpoint.agent -eq 'gemini:rotated-account') 'Resume must transfer between separate sessions of the same provider'
  Assert-That ($rotation.checkpoint.verification[0].result -eq 'stale' -and ($rotation.checkpoint.paths -join ',') -eq ($resumedApp.checkpoint.paths -join ',')) 'Within-provider rotation must preserve scope and invalidate verification on drift'
  Invoke-Handoff Refresh @{ agent = 'gemini:sec2'; done = 'Old session must not regain ownership' } -Fails -TaskName 'sec-auth-1'

  # Cross-agent takeover (gemini -> codex): reset verification to pass, introduce drift, then Resume must mark stale
  $null = Invoke-Handoff Refresh @{ agent = 'gemini:rotated-account'; verification = @(@{ command = 'cargo test'; result = 'pass'; evidence = '' }) } -TaskName 'sec-auth-1'
  Set-Content -LiteralPath (Join-Path $fixture 'server/src/auth.rs') -Value '// changed before codex takeover'
  $crossTakeover = Invoke-Handoff Resume @{ expected_revision = 8; agent = 'codex:takeover-2' } -TaskName 'sec-auth-1'
  Assert-That ($crossTakeover.checkpoint.revision -eq 9 -and $crossTakeover.checkpoint.previous_agent -eq 'gemini:rotated-account' -and $crossTakeover.checkpoint.agent -eq 'codex:takeover-2') 'Cross-agent Resume must transfer ownership from gemini to codex'
  Assert-That ($crossTakeover.checkpoint.verification[0].result -eq 'stale' -and ($crossTakeover.checkpoint.paths -join ',') -eq ($rotation.checkpoint.paths -join ',')) 'Cross-agent Resume must preserve scope and mark verification stale on drift'

  # Issue #66: a session in a linked worktree keeps handoff state in the main checkout.
  . (Join-Path $PSScriptRoot 'compute-fingerprints.ps1')

  # The transcript tail is read in bounded time (a picture is one line of several MB) and keeps the last lines whole.
  $readTail = {
    param([string]$path, [string]$readArgs = '')
    $command = ". '$PSScriptRoot/compute-fingerprints.ps1'; `$OutputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new(`$false); ((Read-PrintWorkNormalizedTranscript -TranscriptPath '$path' $readArgs) | ForEach-Object { `$_.Text }) -join '|'"
    $start = [Diagnostics.ProcessStartInfo]::new($pwsh)
    foreach ($argument in @('-NoProfile', '-Command', $command)) { $start.ArgumentList.Add($argument) }
    $start.RedirectStandardOutput = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $child = [Diagnostics.Process]::Start($start)
    $output = $child.StandardOutput.ReadToEndAsync()
    if (-not $child.WaitForExit(20000)) { $child.Kill($true); throw 'Reading the transcript tail took more than 20 s' }
    $output.Result.Trim()
  }
  $e = "`u{1EBF}" # three bytes in UTF-8
  $line = { param([string]$text) '{"source":"USER","content":"' + $text + '"}' }
  $tailTx = Join-Path $fixture 'tail-tx.jsonl'
  $picture = '{"type":"attachment","data":"' + ('A' * 3MB) + '"}'
  [IO.File]::WriteAllLines($tailTx, [string[]]@((& $line "first$e"), $picture, $picture, (& $line "mid$e"), $picture, (& $line "last$e")))
  $tailText = & $readTail $tailTx
  Assert-That ($tailText -ceq "first$e|mid$e|last$e") "A transcript with long lines must keep its short lines, got '$tailText'"
  $tailText = & $readTail $tailTx '-TailLines 3'
  Assert-That ($tailText -ceq "mid$e|last$e") "TailLines must count whole lines, got '$tailText'"
  # Each cut position around a line start and inside a three-byte character.
  [IO.File]::WriteAllText($tailTx, (@((& $line "first$e"), (& $line "mid$e"), (& $line "last$e")) -join "`r`n"))
  $lastTwo = [Text.Encoding]::UTF8.GetByteCount((& $line "mid$e") + "`r`n" + (& $line "last$e"))
  foreach ($extra in 0, 1, 2, 4, 5, 6, 7) {
    $entries = Read-PrintWorkNormalizedTranscript -TranscriptPath $tailTx -MaxBytes ($lastTwo + $extra)
    Assert-That ((@($entries | ForEach-Object { $_.Text }) -join '|') -ceq "mid$e|last$e") "A cut $extra byte(s) before a line must drop only the cut line"
  }
  $entries = Read-PrintWorkNormalizedTranscript -TranscriptPath $tailTx -MaxBytes ($lastTwo - 1)
  Assert-That ((@($entries | ForEach-Object { $_.Text }) -join '|') -ceq "last$e") 'A line cut at its first byte must be dropped'

  # A hook that hangs (here: stdin never closes) must end itself; a host that gives up may leave the process running.
  $start = [Diagnostics.ProcessStartInfo]::new($pwsh)
  foreach ($argument in @('-NoProfile', '-File', $hookScript, '-Provider', 'claude', '-Event', 'Stop', '-Root', $fixture, '-DeadlineSeconds', '2')) { $start.ArgumentList.Add($argument) }
  $start.RedirectStandardInput = $true
  $hung = [Diagnostics.Process]::Start($start)
  $ended = $hung.WaitForExit(20000)
  if (-not $ended) { $hung.Kill($true) }
  # A hook that fails to start exits with 1; a killed one reports -1 on Windows and 137 on Linux.
  Assert-That ($ended -and $hung.ExitCode -notin 0, 1) "A hung handoff hook must end itself at its deadline (exit $($hung.ExitCode))"
  Assert-That ([IO.Path]::GetFullPath((Get-PrintWorkSharedRoot $fixture)).TrimEnd('\', '/') -eq [IO.Path]::GetFullPath($fixture).TrimEnd('\', '/')) 'A standalone checkout must keep its own handoff state'
  $wtRepo = Join-Path ([IO.Path]::GetTempPath()) ('pw-wt-' + [guid]::NewGuid().ToString('N'))
  try {
    $null = & git init -q $wtRepo 2>&1
    [IO.File]::WriteAllText((Join-Path $wtRepo 'notes.md'), "notes`n")
    $null = & git -C $wtRepo add notes.md 2>&1
    $null = & git -C $wtRepo -c user.name=t -c user.email=t@t commit -q -m init 2>&1
    $linked = Join-Path $wtRepo '.claude/worktrees/a'
    $null = & git -C $wtRepo worktree add -q -b wt-a $linked 2>&1
    $mainFull = [IO.Path]::GetFullPath($wtRepo).TrimEnd('\', '/')
    Assert-That (([IO.Path]::GetFullPath((Get-PrintWorkSharedRoot $linked))).TrimEnd('\', '/') -eq $mainFull) 'A linked worktree must use the main checkout for handoff state'
    Assert-That (([IO.Path]::GetFullPath((Get-PrintWorkSharedRoot $wtRepo))).TrimEnd('\', '/') -eq $mainFull) 'The main checkout must keep its own handoff state'
    $wtData = { param($agent) @{ agent = $agent; expected_revision = 0; recipient = ''; blocker = ''; approval = ''; reason = 'start'; state = 'working'
        goal = 'Edit the shared file'; scope = 'One shared file only'; paths = @('notes.md'); done = 'Nothing done yet'; next = 'Edit notes.md now'
        verification = @(@{ command = 'none'; result = 'not_run'; evidence = '' }) } }
    $null = & $script Save -Task 'wt-a' -Root $linked -Data (& $wtData 'claude:wt-a')
    Assert-That (Test-Path -LiteralPath (Join-Path $wtRepo '.dev/handoff/wt-a/checkpoint.json')) 'A checkpoint saved in a linked worktree must land in the main checkout'
    $collided = $false
    try { $null = & $script Save -Task 'wt-b' -Root $wtRepo -Data (& $wtData 'claude:wt-b') } catch { $collided = $_.Exception.Message -match 'Path collision' }
    Assert-That $collided 'A working task in one worktree must block the same path from another checkout'
    $listed = (& $script List -Root $wtRepo | ConvertFrom-Json).tasks | Where-Object { $_.task -eq 'wt-a' }
    Assert-That ($null -ne $listed) 'The main checkout must list a task saved from a linked worktree'
    $otherCheck = & $script Check -Task 'wt-a' -Root $wtRepo | ConvertFrom-Json
    Assert-That ($otherCheck.status -eq 'other_worktree') "A task from another worktree must report other_worktree, got '$($otherCheck.status)'"
    $null = & git -C $wtRepo worktree remove $linked 2>&1
    $null = & $script Save -Task 'wt-b' -Root $wtRepo -Data (& $wtData 'claude:wt-b')
    Assert-That (Test-Path -LiteralPath (Join-Path $wtRepo '.dev/handoff/wt-b/checkpoint.json')) 'A task from a removed worktree must not block the same path'
  } finally {
    if ((Split-Path -Leaf $wtRepo) -match '^pw-wt-[a-f0-9]{32}$') { Remove-Item -LiteralPath $wtRepo -Recurse -Force -ErrorAction SilentlyContinue }
  }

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
