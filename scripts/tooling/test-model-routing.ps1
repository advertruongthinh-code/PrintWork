$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$pwshExe = (Get-Process -Id $PID).Path

function Get-Decision([string]$guard, [string]$provider, [hashtable]$payload, [string]$hookRoot = $root) {
  $out = ($payload | ConvertTo-Json -Compress -Depth 8 | & $pwshExe -NoProfile -ExecutionPolicy Bypass -File $guard -Provider $provider -Root $hookRoot) | Out-String
  if ($LASTEXITCODE -ne 0) { throw "guard exited with $LASTEXITCODE" }
  $r = $out | ConvertFrom-Json
  if ($r.PSObject.Properties['hookSpecificOutput']) { return $r.hookSpecificOutput.permissionDecision }
  if ($r.PSObject.Properties['decision']) { return $r.decision }
  return 'allow'
}

function Claude([hashtable]$toolInput) { @{ tool_name = 'Agent'; tool_input = $toolInput } }
function Codex([hashtable]$toolInput) { @{ tool_name = 'spawn_agent'; tool_input = $toolInput } }
function Gemini([string]$tool, [object]$toolArgs) { @{ toolCall = @{ name = $tool; args = $toolArgs } } }
function Cx([string]$role, [string]$effort) {
  Codex @{ agent_type = $role; model = 'gpt-6.2-sol'; reasoning_effort = $effort; fork_turns = 'none'; message = 'ponytail-review' }
}

# ADR #108: tier model routing is soft guidance in AGENTS.md; hard blocks remain only for astra, Gemini 4 Carbon, and Fable without owner approval.
$cases = @(
  @('codex', 'allow', @{ tool_name = 'collaborationspawn_agent'; tool_input = @{ agent_type = 'explorer'; reasoning_effort = 'high' } }),
  @('codex', 'allow', (Codex @{ task_name = 'explore_interactive_audit'; model = 'gpt-6.2-sol'; reasoning_effort = 'high'; fork_turns = 'none' })),
  @('codex', 'allow', (Codex @{ task_name = 'code_reviewer'; model = 'gpt-6.2-sol'; reasoning_effort = 'high'; fork_turns = 'none' })),
  @('codex', 'deny', (Codex @{ agent_type = 'worker'; model = 'gpt-6.3-astra'; reasoning_effort = 'high' })),
  @('gemini', 'allow', (Gemini 'invoke_subagent' 'not json')),
  # ADR #146: sonnet/haiku are no longer routed automatically, but an owner-chosen model must still pass.
  @('claude', 'allow', (Claude @{ subagent_type = 'Explore'; model = 'haiku'; effort = 'low' })),
  @('claude', 'allow', (Claude @{ model = 'sonnet'; effort = 'medium' })),
  @('claude', 'allow', (Claude @{ subagent_type = 'general-purpose'; model = 'opus'; effort = 'medium' })),
  @('claude', 'allow', (Claude @{ subagent_type = 'Explore'; model = 'opus'; effort = 'low' })),
  @('claude', 'allow', (Claude @{ subagent_type = 'egm:egm-design'; model = 'opus'; effort = 'xhigh' })),
  @('claude', 'allow', (Claude @{ subagent_type = 'fork' })),
  @('claude', 'allow', (Claude @{ subagent_type = 'worker'; model = 'sonnet' })),
  @('claude', 'allow', (Claude @{ subagent_type = 'worker'; model = 'opus'; effort = 'high' })),
  @('claude', 'allow', (Claude @{ subagent_type = 'security-auditor'; model = 'opus'; effort = 'high' })),
  @('claude', 'allow', (Claude @{ subagent_type = 'unknown-role'; model = 'sonnet'; effort = 'medium' })),
  @('claude', 'deny', (Claude @{ subagent_type = 'general-purpose'; model = 'fable'; effort = 'xhigh' })),
  @('claude', 'deny', (Claude @{ subagent_type = 'general-purpose'; model = 'fable'; effort = 'high' })),
  @('claude', 'deny', (Claude @{ subagent_type = 'code-reviewer'; model = 'fable'; effort = 'xhigh' })),
  @('claude', 'allow', (Claude @{ subagent_type = 'fork'; prompt = 'Do a security audit of the diff' })),
  @('codex', 'allow', (Cx 'explorer' 'low')),
  @('gemini', 'deny', (Gemini 'swarm' '{"action":"add","name":"s1-author","model":"gemini-4-carbon-high"}')),
  @('gemini', 'allow', (Gemini 'invoke_subagent' @{ TypeName = 'egm-style'; Model = 'pro'; Subagents = @() })),
  @('gemini', 'allow', (Gemini 'invoke_subagent' @{ Subagents = @('{"TypeName":"egm-style","Model":"pro"}') })),
  @('codex', 'allow', (Cx 'worker' 'medium')),
  @('codex', 'allow', (Cx 'security-auditor' 'xhigh')),
  @('codex', 'allow', (Cx 'security-auditor' 'high')),
  @('codex', 'allow', (Cx 'printwork-author' 'medium')),
  @('codex', 'allow', (Codex @{ agent_type = 'worker' })),
  @('gemini', 'allow', (Gemini 'invoke_subagent' @{ TypeName = 'research'; Model = 'flash' })),
  @('gemini', 'allow', (Gemini 'invoke_subagent' @{ TypeName = 'egm-style' })),
  @('gemini', 'allow', (Gemini 'swarm' @{ action = 'add'; name = 's4-author'; model = 'claude-opus-5-5-medium' })),
  @('gemini', 'allow', (Gemini 'swarm' @{ action = 'add'; name = 's5-author'; model = 'claude-sonnet-5-5-medium' })),
  @('gemini', 'allow', (Gemini 'swarm' @{ action = 'add'; name = 's4-verifier'; model = 'gemini-4-neon-high' })),
  @('gemini', 'allow', (Gemini 'swarm' @{ action = 'add'; name = 's4-author' })),
  @('gemini', 'allow', (Gemini 'swarm' @{ action = 'model'; name = 's4-verifier'; model = 'gemini-4-helium-high' })),
  @('gemini', 'allow', (Gemini 'swarm' @{ action = 'model'; model = 'gemini-4-neon-high' })),
  @('gemini', 'deny', (Gemini 'swarm' @{ action = 'model'; model = 'gemini-4-carbon-high' })),
  @('gemini', 'allow', (Gemini 'swarm' @{ action = 'title' }))
)

$guard = Join-Path $root '.agents/hooks/pre-tool-guard.ps1'
$prepared = for ($idx = 0; $idx -lt $cases.Count; $idx++) {
  $c = $cases[$idx]
  [PSCustomObject]@{
    Index    = $idx + 1
    Provider = [string]$c[0]
    Expected = [string]$c[1]
    Json     = ($c[2] | ConvertTo-Json -Compress -Depth 8)
  }
}
$failures = @($prepared | ForEach-Object -ThrottleLimit 6 -Parallel {
  $item = $_
  $out = ($item.Json | & $using:pwshExe -NoProfile -ExecutionPolicy Bypass -File $using:guard -Provider $item.Provider -Root $using:root) | Out-String
  if ($LASTEXITCODE -ne 0) {
    return "routing case $($item.Index) ($($item.Provider)): guard exited with $LASTEXITCODE"
  }
  $r = $out | ConvertFrom-Json
  $actual = if ($r.PSObject.Properties['hookSpecificOutput']) { $r.hookSpecificOutput.permissionDecision } elseif ($r.PSObject.Properties['decision']) { $r.decision } else { 'allow' }
  if ($actual -ne $item.Expected) {
    return "routing case $($item.Index) ($($item.Provider)): expected $($item.Expected), got $actual for $($item.Json)"
  }
} | Where-Object { $_ })
if ($failures.Count -gt 0) {
  throw ($failures -join "`n")
}
$i = $cases.Count

# Issue #63: Fable needs the owner's own chat approval, spent on first use; a hook "ask" shows no prompt in bypass mode.
$fableOk = "duy$([char]0x1EC7)t Fable"
$cliOk = "duy$([char]0x1EC7)t g$([char]0x1ECD)i CLI"
$fableTx = New-TemporaryFile
try {
  $owner = { param($text) @{ type = 'user'; uuid = [guid]::NewGuid().ToString(); origin = @{ kind = 'human' }; message = @{ role = 'user'; content = $text } } | ConvertTo-Json -Compress -Depth 6 }
  $peer = { param($text) @{ type = 'user'; uuid = [guid]::NewGuid().ToString(); origin = @{ kind = 'peer' }; message = @{ role = 'user'; content = $text } } | ConvertTo-Json -Compress -Depth 6 }
  # Appends the assistant entry that holds a tool call, under $parentId, and returns the call's tool_use_id.
  $useCall = { param($parentId)
    $id = 'toolu_' + [guid]::NewGuid().ToString('N')
    [IO.File]::AppendAllLines($fableTx.FullName, [string[]]@((@{ type = 'assistant'; uuid = [guid]::NewGuid().ToString(); parentUuid = $parentId; message = @{ role = 'assistant'; content = @(@{ type = 'tool_use'; id = $id; name = 'Agent' }) } } | ConvertTo-Json -Compress -Depth 6)), [Text.UTF8Encoding]::new($false))
    $id
  }
  $spawn = Claude @{ subagent_type = 'general-purpose'; model = 'fable'; effort = 'xhigh' }
  $switch = @{ tool_name = 'mcp__ccd_session_mgmt__set_session_model'; tool_input = @{ session_id = 'self'; model = 'claude-fable-5-2' } }
  $wfFable = @{ tool_name = 'Workflow'; tool_input = @{ script = "export const meta = {name:'x'}; await agent('hi', { model: 'fable' })" } }
  $wfPlain = @{ tool_name = 'Workflow'; tool_input = @{ script = "export const meta = {name:'x'}; await agent('hi', { model: 'haiku' })" } }
  $txWrite = @{ tool_name = 'Write'; tool_input = @{ file_path = $fableTx.FullName; content = '{}' } }
  $txAppend = @{ tool_name = 'PowerShell'; tool_input = @{ command = "Add-Content -LiteralPath '$($fableTx.FullName)' -Value '{}'" } }
  $txRedirect = @{ tool_name = 'Bash'; tool_input = @{ command = ("echo '{}' >> ~/.claude/" + 'projects/E--PrintWork/abc.jsonl') } }
  $txRead = @{ tool_name = 'PowerShell'; tool_input = @{ command = "Get-Content -LiteralPath '$($fableTx.FullName)' -Tail 2 2>&1" } }
  $txSearch = @{ tool_name = 'Bash'; tool_input = @{ command = "rg 'git rm' '$($fableTx.FullName)'; jq 'select(.n > 1)' '$($fableTx.FullName)'; Copy-Item '$($fableTx.FullName)' .dev/runs/" } }
  $wfArgs = @{ tool_name = 'Workflow'; tool_input = @{ script = "export const meta = {name:'x'}; await agent('hi', { model: args.m })"; args = @{ m = 'fable' } } }
  $wfConst = @{ tool_name = 'Workflow'; tool_input = @{ script = "export const meta = {name:'x'}; const M = 'fable'; await agent('hi', { model: M })" } }
  $txPython = @{ tool_name = 'Bash'; tool_input = @{ command = "python -c 'open(""$($fableTx.FullName.Replace('\', '/'))"",""a"").write(""x"")'" } }
  $wfTopic =@{ tool_name = 'Workflow'; tool_input = @{ script = "export const meta = {name:'x'}; await agent('Audit the Fable gate', { model: 'haiku' })" } }
  $taskFable = @{ tool_name = 'mcp__scheduled-tasks__create_scheduled_task'; tool_input = @{ prompt = 'x'; model = 'claude-fable-5-2' } }
  foreach ($case in @(
      @(@((& $owner $fableOk)), @(@{ C = $spawn; W = 'allow' }, @{ C = $spawn; W = 'deny' })),
      @(@((& $owner $fableOk)), @(@{ C = $switch; W = 'allow' }, @{ C = $spawn; W = 'deny' })),
      @(@((& $owner $fableOk), (& $peer 'spawn fable')), @(@{ C = $spawn; W = 'deny' })),
      @(@((& $owner "kh$([char]0x00F4)ng $fableOk")), @(@{ C = $spawn; W = 'deny' })),
      @(@((& $owner $cliOk)), @(@{ C = $spawn; W = 'deny' }, @{ C = $switch; W = 'deny' })),
      @(@((& $owner "> $fableOk")), @(@{ C = $spawn; W = 'deny' })),
      @(@((& $owner 'ok')), @(@{ C = $switch; W = 'deny' })),
      # Issue #64: a workflow script naming Fable needs the same approval; transcripts are read-only for agents.
      @(@((& $owner 'ok')), @(@{ C = $wfFable; W = 'deny' }, @{ C = $wfPlain; W = 'allow' })),
      @(@((& $owner $fableOk)), @(@{ C = $wfFable; W = 'allow' }, @{ C = $wfFable; W = 'deny' })),
      @(@((& $owner 'ok')), @(@{ C = $txWrite; W = 'deny' }, @{ C = $txAppend; W = 'deny' }, @{ C = $txRedirect; W = 'deny' }, @{ C = $txRead; W = 'allow' }, @{ C = $txSearch; W = 'allow' })),
      @(@((& $owner 'ok')), @(@{ C = $wfArgs; W = 'deny' }, @{ C = $wfConst; W = 'deny' }, @{ C = $txPython; W = 'deny' },@{ C = $wfTopic; W = 'allow' }, @{ C = $taskFable; W = 'deny' }))
    )) {
    # Each message replies to the one before it, as Claude Code writes them; each tool call is an assistant entry on that chain.
    $parent = $null
    $lines = foreach ($line in $case[0]) { $e = $line | ConvertFrom-Json -AsHashtable; $e.parentUuid = $parent; $parent = $e.uuid; $e | ConvertTo-Json -Compress -Depth 6 }
    [IO.File]::WriteAllLines($fableTx.FullName, [string[]]$lines, [Text.UTF8Encoding]::new($false))
    foreach ($step in $case[1]) {
      $call = $step.C.Clone()
      $call.transcript_path = $fableTx.FullName
      $call.tool_use_id = & $useCall $parent
      $parent = ([IO.File]::ReadLines($fableTx.FullName) | Select-Object -Last 1 | ConvertFrom-Json).uuid
      $actual = Get-Decision $guard 'claude' $call
      if ($actual -ne $step.W) { throw "fable approval case: expected $($step.W), got $actual for $($call.tool_name) after $($case[0] -join ' | ')" }
    }
  }
  # Issue #78: only a message on the parentUuid chain above this call approves it; appended lines and copies of real ids do not.
  foreach ($case in @(
      @('appended owner line off the chain', { param($u1) @((& $owner $fableOk) | ConvertFrom-Json -AsHashtable | ForEach-Object { $_.parentUuid = $u1; $_ | ConvertTo-Json -Compress -Depth 6 }) }, 'deny'),
      @('appended copy of a real uuid', { param($u1) @((& $owner $fableOk) | ConvertFrom-Json -AsHashtable | ForEach-Object { $_.uuid = $u1; $_ | ConvertTo-Json -Compress -Depth 6 }) }, 'deny'),
      @('appended copy of an ancestor whose own line does not parse', { param($u1)
          $u2 = [guid]::NewGuid().ToString()
          # Keys that differ only in case do not parse in PowerShell; an appended line then takes the free uuid.
          '{"type":"assistant","uuid":"' + $u2 + '","parentUuid":"' + $u1 + '","message":{"content":[{"type":"tool_use","id":"toolu_x","input":{"k":1,"K":2}}]}}'
          @{ type = 'user'; uuid = $u2; parentUuid = $u1; origin = @{ kind = 'human' }; message = @{ role = 'user'; content = $fableOk } } | ConvertTo-Json -Compress -Depth 6
          $script:chainTip = $u2 }, 'deny'),
      @('owner approval on the chain', $null, 'allow'),
      @('compaction boundary links by logicalParentUuid', 'compact', 'allow'),
      @('broken chain', 'broken', 'deny'))) {
    $first = (& $owner $(if ($case[1] -is [scriptblock]) { 'ok' } else { $fableOk })) | ConvertFrom-Json -AsHashtable
    $first.parentUuid = $null
    $u1 = $first.uuid
    $lines = @($first | ConvertTo-Json -Compress -Depth 6)
    $script:chainTip = $null
    if ($case[1] -is [scriptblock]) { $lines += & $case[1] $u1; if ($script:chainTip) { $u1 = $script:chainTip } }
    elseif ($case[1]) {
      # The call hangs under a boundary entry whose only link up is logicalParentUuid (compact) or a uuid not in the file (broken).
      $boundary = [guid]::NewGuid().ToString()
      $link = if ($case[1] -eq 'compact') { @{ logicalParentUuid = $u1 } } else { @{ parentUuid = [guid]::NewGuid().ToString() } }
      $lines += (@{ type = 'system'; subtype = 'compact_boundary'; uuid = $boundary } + $link | ConvertTo-Json -Compress)
      $u1 = $boundary
    }
    [IO.File]::WriteAllLines($fableTx.FullName, [string[]]$lines, [Text.UTF8Encoding]::new($false))
    $call = $spawn.Clone()
    $call.transcript_path = $fableTx.FullName
    $call.tool_use_id = & $useCall $u1
    $actual = Get-Decision $guard 'claude' $call
    if ($actual -ne $case[2]) { throw "approval chain case '$($case[0])': expected $($case[2]), got $actual" }
  }
  [IO.File]::WriteAllLines($fableTx.FullName, [string[]]@((& $owner $fableOk)), [Text.UTF8Encoding]::new($false))
  $call = $spawn.Clone()
  $call.transcript_path = $fableTx.FullName
  if ((Get-Decision $guard 'claude' $call) -ne 'deny') { throw 'approval chain case: a call without tool_use_id must be denied' }
  # Skills are gitignored, so a worktree session finds them in a parent checkout's .claude folder.
  $skillTmp = Join-Path ([IO.Path]::GetTempPath()) ("pw-skill-" + [guid]::NewGuid().ToString('N'))
  try {
    $skillDir = New-Item -ItemType Directory -Force -Path (Join-Path $skillTmp '.claude\skills\fabtest')
    [IO.File]::WriteAllText((Join-Path $skillDir.FullName 'SKILL.md'), "---`nname: fabtest`nmodel: claude-fable-5-2`n---`nbody", [Text.UTF8Encoding]::new($false))
    $wtRoot = (New-Item -ItemType Directory -Force -Path (Join-Path $skillTmp 'wt')).FullName
    # An empty SKILL.md of the same name nearer the root must not crash the guard before it sees the Fable one.
    $emptyDir = New-Item -ItemType Directory -Force -Path (Join-Path $wtRoot '.claude\skills\fabtest')
    [IO.File]::WriteAllText((Join-Path $emptyDir.FullName 'SKILL.md'), '', [Text.UTF8Encoding]::new($false))
    [IO.File]::WriteAllLines($fableTx.FullName, [string[]]@((& $owner 'ok')), [Text.UTF8Encoding]::new($false))
    foreach ($sk in @(@('fabtest', 'deny'), @('ponytail-help', 'allow'))) {
      $actual = Get-Decision $guard 'claude' @{ tool_name = 'Skill'; tool_input = @{ skill = $sk[0] }; transcript_path = $fableTx.FullName } $wtRoot
      if ($actual -ne $sk[1]) { throw "skill fable case $($sk[0]): expected $($sk[1]), got $actual" }
    }
  } finally {
    Remove-Item -LiteralPath $skillTmp -Recurse -Force -ErrorAction SilentlyContinue
  }
} finally {
  Remove-Item -LiteralPath $fableTx.FullName -Force -ErrorAction SilentlyContinue
}
$temp = New-TemporaryFile
try {
  $body = [regex]::Unescape('## Ti\u1ebfn \u0111\u1ed9\n- [ ] task\n')
  $emptySection = $body.Replace('- [ ] task', "## Notes`n- [ ] elsewhere")
  $legacyBody = [regex]::Unescape('## Vi\u1ec7c k\u1ef9 thu\u1eadt\n- [ ] task\n')
  [IO.File]::WriteAllText($temp.FullName, $body, [Text.UTF8Encoding]::new($false))
  $file = $temp.FullName.Replace('\', '/')
  foreach ($case in @(
      @('allow', "gh issue create --title t --body-file `"$file`""),
      @('allow', 'git log --grep "gh issue create"'),
      @('allow', 'gh issue create --help'),
      @('allow', 'gh issue create --title t --help'),
      @('allow', "gh issue create --title `"Support -F flag`" --body-file `"$file`""),
      @('allow', "gh issue create --title t --body `"$body`""),
      @('allow', "gh issue create --title t --body `"$($body.Replace('## ', '### ').Replace('[ ]', '[x]'))`""),
      @('deny', "gh issue create --title t --body `"$emptySection`""),
      @('deny', "gh issue create --title t --body `"$legacyBody`""),
      @('deny', "gh issue create --title t --body `"$body$legacyBody`""),
      @('deny', "gh issue create --title t --body `"$body$body`""),
      @('deny', "gh issue create --title t --body `"- [ ] other`n$body`""),
      @('deny', "gh issue create --title t --body `"$($body.Replace('task', [regex]::Unescape('Owner nghi\u1ec7m thu')))`""),
      @('deny', 'gh issue create --body-file missing-body.md'),
      @('allow', "rm -f old.txt; gh issue create --body-file `"$file`""),
      @('deny', "cp -f `"$file`" x; gh issue create --body text"),
      @('deny', "echo bad > `"$file`"; gh issue create --body-file `"$file`""),
      @('deny', 'gh issue new --body text'),
      @('deny', 'GH_REPO=o/r gh issue -R o/r create --body text'),
      @('deny', 'gh issue create --title t --body text'),
      @('deny', 'x=1; gh issue create --title t --web'),
      @('deny', "gh issue create --label type:slice --label level:1 --body-file `"$file`""))) {
    $actual = Get-Decision $guard 'claude' @{ tool_name = 'Bash'; tool_input = @{ command = $case[1] } }
    if ($actual -ne $case[0]) { throw "issue checklist case: expected $($case[0]), got $actual for $($case[1])" }
  }
} finally {
  Remove-Item -LiteralPath $temp.FullName -Force
}

# Claude Code on Windows runs most commands through its PowerShell tool, so the shell rules must cover it.
if (-not ((Get-Content (Join-Path $root '.claude/settings.json') -Raw | ConvertFrom-Json).hooks.PreToolUse.matcher -match '(^|\|)PowerShell(\||$)')) {
  throw 'The Claude PreToolUse matcher does not include PowerShell'
}
foreach ($case in @(
    @('deny', 'git push --force origin main'),
    @('deny', '& "C:\Program Files\Git\cmd\git.exe" push -f'),
    @('deny', 'git reset --hard HEAD~1'),
    @('deny', 'Get-Content .env'),
    @('deny', 'gc .\.env'),
    @('deny', 'Select-String -Path .env -Pattern x'),
    @('deny', 'claude -p hi'),
    @('deny', '$out = git push --force origin main 2>&1'),
    @('deny', 'git push --force-with-lease=main origin main'),
    @('deny', 'git push origin +main'),
    @('deny', 'git reset HEAD~1 --hard'),
    @('deny', 'git -c core.hooksPath=NUL push origin main'),
    @('deny', '& "git" push -f'),
    @('deny', 'Get-Content .env; Write-Output done'),
    @('deny', '$v = (Get-Content .env)'),
    @('allow', 'Test-Path -PathType Leaf .env'),
    @('allow', 'git log --oneline HEAD -- .env'),
    @('deny', 'git push origin main 2>&1 --force'),
    @('deny', 'git push origin main 2>&1 --no-verify'),
    @('deny', 'git push -o "a;b" --force'),
    @('deny', 'HEAD -n 3 .env'),
    @('deny', 'Tail .env'),
    @('deny', 'cat .env.example.bak'),
    @('allow', 'git push origin main 2>&1 | Out-String'),
    @('deny', 'git push -o "x\"y" --force origin main'),
    @('deny', 'git push -o "x\"y" --no-verify origin main'),
    @('deny', 'Get-Content .env.example,.env'),
    @('deny', 'gc .env.example,.env'),
    @('deny', '$x = Head .env'),
    @('allow', 'git push -o "note --force" origin main'),
    @('allow', 'Get-Content README.md,CHANGELOG.md'),
    @('deny', 'git push -o "a\"b" --force origin "main"'),
    @('deny', 'git push -o "a`"b" --force origin "main"'),
    @('deny', 'git push -o "a\"b" --no-verify origin "main"'),
    @('deny', 'git push <#"#> --force <#"#> origin main'),
    @('deny', 'git push "--force" origin main'),
    @('deny', 'git push origin "+main"'),
    @('deny', 'git push origin +"main"'),
    @('deny', 'git reset "--hard" HEAD~1'),
    @('deny', '& ''HEAD'' .env'),
    @('deny', '& "C:\Program Files\Git\usr\bin\Head.exe" .env'),
    @('deny', 'git push origin "HEAD:refs/heads/x#1" --force "main"'),
    @('deny', 'git push -o ''a\b'' --force origin ''main'''),
    @('deny', 'git push -o "a#b" --no-verify origin "main"'),
    @('deny', 'git push -o \"x --force "main"'),
    @('deny', 'git push -o `"x --force "main"'),
    @('deny', 'git push --fo"rce" origin main'),
    @('deny', 'git reset --ha"rd" HEAD~1'),
    @('allow', 'git push origin "my-branch"'),
    @('allow', 'git push origin "release#2" 2>&1 | Select-Object -First 5'),
    @('allow', 'git push origin "fix#60"; Get-ChildItem -Filter *.log'),
    @('deny', 'git push -4f origin main'),
    @('deny', 'git push -f4 origin main'),
    @('deny', 'git push -fu origin main'),
    @('deny', "git push origin main ```n  --force"),
    @('deny', 'try { git reset --hard } catch { }'),
    @('deny', 'rg KEY .env'),
    @('deny', 'findstr KEY .env'),
    @('allow', 'gh issue comment 56 --body "Done (git push --force)"'),
    @('allow', 'gh issue comment 56 --body "git -c core.hooksPath=x push is blocked"'),
    @('allow', 'Select-String -Path .gitignore -Pattern ''\.env'''),
    @('allow', 'Select-String -Path deploy/x.yml -Pattern ''env_file: .env'''),
    @('allow', 'grep -n ".env" .gitignore'),
    @('allow', 'gh issue list --label type:qa --search .env'),
    @('allow', 'git status'),
    @('allow', 'Get-Content .env.example'),
    @('allow', 'pwsh -File scripts/tooling/verify.ps1'))) {
  $actual = Get-Decision $guard 'claude' @{ tool_name = 'PowerShell'; tool_input = @{ command = $case[1] }; skipVerifyStampCheck = $true }
  if ($actual -ne $case[0]) { throw "PowerShell case: expected $($case[0]), got $actual for $($case[1])" }
}

# A hook that runs past its timeout does not block, so padded commands must be denied quickly, not scanned forever.
# The worst cases deliberately run into the guard's 5 s rule budget. Limits scale with a plain call timed just before,
# so a loaded CI runner (a plain call took 12 s there) slows both alike instead of failing on a fixed wall clock.
function Get-PaddedLimit {
  $watch = [Diagnostics.Stopwatch]::StartNew()
  $null = Get-Decision $guard 'claude' @{ tool_name = 'PowerShell'; tool_input = @{ command = 'git status' }; skipVerifyStampCheck = $true }
  return 3 * $watch.Elapsed.TotalSeconds + 8
}
foreach ($long in ('git push origin main ' + ('>&' * 20000)), ('cat x ' + (' ' * 50000) + ' .env')) {
  $limit = Get-PaddedLimit
  $watch = [Diagnostics.Stopwatch]::StartNew()
  $null = Get-Decision $guard 'claude' @{ tool_name = 'PowerShell'; tool_input = @{ command = $long }; skipVerifyStampCheck = $true }
  if ($watch.Elapsed.TotalSeconds -gt $limit) { throw "guard took $([int]$watch.Elapsed.TotalSeconds)s on a long command (limit $([int]$limit)s)" }
}
foreach ($long in (('{git push }' * 8000) + '; git push --force origin main'), (('cat ' * 8000) + ('.envx ' * 4000) + '; Get-Content .env'), ('git' + (' -c' * 40) + ' status')) {
  $limit = Get-PaddedLimit
  $watch = [Diagnostics.Stopwatch]::StartNew()
  $actual = Get-Decision $guard 'claude' @{ tool_name = 'PowerShell'; tool_input = @{ command = $long }; skipVerifyStampCheck = $true }
  if ($actual -ne 'deny' -or $watch.Elapsed.TotalSeconds -gt $limit) {
    throw "padded command: expected a quick deny, got $actual after $([int]$watch.Elapsed.TotalSeconds)s (limit $([int]$limit)s)"
  }
}

foreach ($tool in 'Read', 'Grep') {
  $actual = Get-Decision $guard 'claude' @{ tool_name = $tool; tool_input = @{ file_path = 'E:/x/.env'; path = 'E:/x/.env' } }
  if ($actual -ne 'deny') { throw "$tool of .env: expected deny, got $actual" }
}

# ADR #106: Stop and SubagentStop no longer block on undeclared Skill: lines.
$tx = Join-Path ([IO.Path]::GetTempPath()) ('pw-skill-' + [guid]::NewGuid().ToString('N') + '.jsonl')
try {
  $gate = Join-Path $root '.agents/hooks/stop-quality-gate.ps1'
  $loads = @(
    @{ name = 'Skill'; input = @{ skill = 'egm:egm-review' } },
    @{ name = 'Read'; input = @{ file_path = 'E:\x\.claude\skills\context-engineering\SKILL.md' } })
  [IO.File]::WriteAllLines($tx, [string[]]@(
      (@{ type = 'user'; message = @{ role = 'user'; content = 'go' } } | ConvertTo-Json -Compress -Depth 8),
      (@{ type = 'assistant'; message = @{ role = 'assistant'; content = @($loads | ForEach-Object { @{ type = 'tool_use'; id = 't'; name = $_.name; input = $_.input } }) } } | ConvertTo-Json -Compress -Depth 8)))
  foreach ($evt in @('Stop', 'SubagentStop')) {
    $payload = @{ hook_event_name = $evt; session_id = 'skill-test'; stop_hook_active = $false; last_assistant_message = 'done'; testBypassDiskStamps = $true }
    if ($evt -eq 'Stop') { $payload.transcript_path = $tx } else { $payload.agent_transcript_path = $tx }
    $out = ($payload | ConvertTo-Json -Compress | & $pwshExe -NoProfile -ExecutionPolicy Bypass -File $gate -Provider claude) | Out-String
    if ($out -match 'does not declare loaded skill') { throw "skill disclosure $evt must no longer block (ADR #106): $out" }
  }
} finally {
  Remove-Item -LiteralPath $tx -Force -ErrorAction SilentlyContinue
}

# issue-check must round-trip Vietnamese text through a gh that writes raw UTF-8 bytes.
if ($env:OS -eq 'Windows_NT') {
  $fake = Join-Path ([IO.Path]::GetTempPath()) ('pw-gh-' + [guid]::NewGuid().ToString('N'))
  $savedPath = $env:PATH
  try {
    $null = New-Item -ItemType Directory -Force -Path $fake
    $original = [regex]::Unescape('## Ti\u1ebfn \u0111\u1ed9\n- [ ] Ki\u1ec3m tra b\u1ed9 l\u1ecdc\n- [ ] verify')
    $utf8 = [Text.UTF8Encoding]::new($false)
    [IO.File]::WriteAllText("$fake/view.json", (@{ body = $original; updatedAt = 't' } | ConvertTo-Json -Compress), $utf8)
    [IO.File]::WriteAllText("$fake/gh.cmd", "@echo off`r`nif `"%2`"==`"view`" (type `"%~dp0view.json`") else (copy /y `"%5`" `"%~dp0edited.md`" >nul)`r`n")
    $env:PATH = "$fake;$env:PATH"
    $item = [regex]::Unescape('Ki\u1ec3m tra b\u1ed9 l\u1ecdc')
    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'issue-check.ps1') -Issue 1 -Item $item | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'issue-check failed against the fake gh' }
    $edited = [IO.File]::ReadAllText("$fake/edited.md", $utf8)
    if ($edited -cne $original.Replace("- [ ] $item", "- [x] $item")) { throw "issue-check damaged the body: $edited" }
  } finally {
    $env:PATH = $savedPath
    Remove-Item -LiteralPath $fake -Recurse -Force -ErrorAction SilentlyContinue
  }
}

# ADR #108: guard no longer depends on scripts/tooling/model-routing.json to allow normal spawns.
$temp = Join-Path ([IO.Path]::GetTempPath()) ('pw-routing-' + [guid]::NewGuid().ToString('N'))
try {
  New-Item -ItemType Directory -Force -Path "$temp/.agents/hooks", "$temp/scripts/tooling" | Out-Null
  Copy-Item $guard "$temp/.agents/hooks/"
  Copy-Item (Join-Path $root 'scripts/tooling/compute-fingerprints.ps1') "$temp/scripts/tooling/"
  $actual = Get-Decision "$temp/.agents/hooks/pre-tool-guard.ps1" 'claude' (Claude @{ subagent_type = 'Explore'; model = 'haiku'; effort = 'low' })
  if ($actual -ne 'allow') { throw "missing routing table: expected allow under soft routing (ADR #108), got $actual" }
} finally {
  Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
}

# These variables silently override per-call model and effort.
foreach ($name in 'CLAUDE_CODE_SUBAGENT_MODEL_FORCE', 'CLAUDE_CODE_SUBAGENT_MODEL', 'CLAUDE_CODE_EFFORT_LEVEL', 'CLAUDE_CODE_SUBAGENT_EFFORT') {
  if ([Environment]::GetEnvironmentVariable($name)) { throw "$name is set and defeats model routing" }
}
# A Codex agent file wins over spawn parameters, so it must not pin them (local files, absent on CI).
$pinned = @(Get-ChildItem (Join-Path $root '.codex/agents') -Filter *.toml -ErrorAction SilentlyContinue |
    Select-String -Pattern '^\s*(model|model_reasoning_effort)\s*=')
if ($pinned.Count) { throw "Remove model pins from Codex agent files: $(($pinned.Path | Sort-Object -Unique) -join ', ')" }

Write-Output "PASS test-model-routing ($i cases)"
