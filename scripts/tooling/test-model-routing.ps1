$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$pwshExe = (Get-Process -Id $PID).Path

function Get-Decision([string]$guard, [string]$provider, [hashtable]$payload) {
  $out = ($payload | ConvertTo-Json -Compress -Depth 8 | & $pwshExe -NoProfile -ExecutionPolicy Bypass -File $guard -Provider $provider) | Out-String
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

$review = 'Run /ponytail-review'
$cases = @(
  @('codex', 'deny', @{ tool_name = 'collaborationspawn_agent'; tool_input = @{ agent_type = 'explorer'; reasoning_effort = 'high' } }),
  @('codex', 'allow', (Codex @{ task_name = 'explore_interactive_audit'; model = 'gpt-6.2-sol'; reasoning_effort = 'high'; fork_turns = 'none' })),
  @('codex', 'deny', (Codex @{ task_name = 'code_reviewer'; model = 'gpt-6.2-sol'; reasoning_effort = 'high'; fork_turns = 'none'; message = 'ponytail-review' })),
  @('codex', 'allow', (Codex @{ task_name = 'explore_files'; model = 'gpt-6.2-sol'; reasoning_effort = 'high'; fork_turns = 'none' })),
  @('gemini', 'deny', (Gemini 'invoke_subagent' 'not json')),
  @('claude', 'allow', (Claude @{ subagent_type = 'Explore'; model = 'haiku'; effort = 'low' })),
  @('claude', 'allow', (Claude @{ model = 'sonnet'; effort = 'medium' })),
  @('claude', 'allow', (Claude @{ subagent_type = 'egm:egm-design'; model = 'opus'; effort = 'xhigh' })),
  @('claude', 'allow', (Claude @{ subagent_type = 'fork' })),
  @('claude', 'deny', (Claude @{ subagent_type = 'worker'; model = 'sonnet' })),
  @('claude', 'deny', (Claude @{ subagent_type = 'worker'; model = 'opus'; effort = 'high' })),
  @('claude', 'allow', (Claude @{ subagent_type = 'worker'; model = 'opus'; effort = 'high'; prompt = 'PrintWork-Route: T2 touches auth' })),
  @('claude', 'deny', (Claude @{ subagent_type = 'security-auditor'; model = 'opus'; effort = 'high'; prompt = "PrintWork-Route: T2 downgrade`n$review" })),
  @('claude', 'deny', (Claude @{ subagent_type = 'unknown-role'; model = 'sonnet'; effort = 'medium' })),
  @('claude', 'ask', (Claude @{ subagent_type = 'general-purpose'; model = 'fable'; effort = 'xhigh' })),
  @('claude', 'deny', (Claude @{ subagent_type = 'general-purpose'; model = 'fable'; effort = 'high' })),
  @('claude', 'deny', (Claude @{ subagent_type = 'code-reviewer'; model = 'fable'; effort = 'xhigh'; prompt = 'no review skill' })),
  @('claude', 'allow', (Claude @{ subagent_type = 'Explore'; model = 'haiku'; effort = 'low'; prompt = 'find PrintWork-Route: T3 usage in docs' })),
  @('claude', 'deny', (Claude @{ subagent_type = 'fork'; prompt = 'Do a security audit of the diff' })),
  @('codex', 'allow', (Cx 'explorer' 'low')),
  @('gemini', 'deny', (Gemini 'swarm' '{"action":"add","name":"s1-author","model":"gemini-4-carbon-high"}')),
  @('gemini', 'allow', (Gemini 'invoke_subagent' @{ TypeName = 'egm-style'; Model = 'pro'; Subagents = @() })),
  @('gemini', 'allow', (Gemini 'invoke_subagent' @{ Subagents = @('{"TypeName":"egm-style","Model":"pro"}') })),
  @('codex', 'allow', (Cx 'worker' 'medium')),
  @('codex', 'allow', (Cx 'security-auditor' 'xhigh')),
  @('codex', 'deny', (Cx 'security-auditor' 'high')),
  @('codex', 'deny', (Cx 'printwork-author' 'medium')),
  @('codex', 'deny', (Codex @{ agent_type = 'worker' })),
  @('gemini', 'allow', (Gemini 'invoke_subagent' @{ TypeName = 'research'; Model = 'flash' })),
  @('gemini', 'deny', (Gemini 'invoke_subagent' @{ TypeName = 'egm-style' })),
  @('gemini', 'allow', (Gemini 'invoke_subagent' @{ Subagents = @(@{ TypeName = 'egm-style'; Model = 'pro' }) })),
  @('gemini', 'deny', (Gemini 'invoke_subagent' @{ Subagents = @(@{ TypeName = 'egm-style'; Model = 'pro' }, @{ TypeName = 'research'; Model = 'pro' }) })),
  @('gemini', 'allow', (Gemini 'swarm' @{ action = 'add'; name = 's4-author'; model = 'claude-sonnet-5-5-medium' })),
  @('gemini', 'allow', (Gemini 'swarm' @{ action = 'add'; name = 's4-verifier'; model = 'gemini-4-neon-high'; brief = $review })),
  @('gemini', 'deny', (Gemini 'swarm' @{ action = 'add'; name = 's4-author' })),
  @('gemini', 'deny', (Gemini 'swarm' @{ action = 'model'; name = 's4-verifier'; model = 'gemini-4-hydrogen-high' })),
  @('gemini', 'allow', (Gemini 'swarm' @{ action = 'title' }))
)

$guard = Join-Path $root '.agents/hooks/pre-tool-guard.ps1'
$i = 0
foreach ($case in $cases) {
  $i++
  $actual = Get-Decision $guard $case[0] $case[2]
  if ($actual -ne $case[1]) {
    throw "routing case $i ($($case[0])): expected $($case[1]), got $actual for $($case[2] | ConvertTo-Json -Compress -Depth 8)"
  }
}

$temp = New-TemporaryFile
try {
  $body = [regex]::Unescape('## Ti\u1ebfn \u0111\u1ed9\n- [ ] \u0110\u00e3 r\u00f5 y\u00eau c\u1ea7u\n- [ ] \u0110\u00e3 l\u00e0m xong\n- [x] \u0110\u00e3 ki\u1ec3m v\u00e0 review\n- [ ] \u0110\u00e3 l\u00ean main\n- [ ] B\u1ea1n nghi\u1ec7m thu\n\n## Vi\u1ec7c k\u1ef9 thu\u1eadt\n- [ ] task\n')
  [IO.File]::WriteAllText($temp.FullName, $body, [Text.UTF8Encoding]::new($false))
  $file = $temp.FullName.Replace('\', '/')
  foreach ($case in @(
      @('allow', "gh issue create --title t --body-file `"$file`""),
      @('allow', 'git log --grep "gh issue create"'),
      @('allow', 'gh issue create --help'),
      @('allow', 'gh issue create --title t --help'),
      @('allow', "gh issue create --title `"Support -F flag`" --body-file `"$file`""),
      @('allow', "gh issue create --title t --body `"$body`""),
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

# issue-check must round-trip Vietnamese text through a gh that writes raw UTF-8 bytes.
if ($env:OS -eq 'Windows_NT') {
  $fake = Join-Path ([IO.Path]::GetTempPath()) ('pw-gh-' + [guid]::NewGuid().ToString('N'))
  $savedPath = $env:PATH
  try {
    $null = New-Item -ItemType Directory -Force -Path $fake
    $original = [regex]::Unescape('## Ti\u1ebfn \u0111\u1ed9\n- [ ] \u0110\u00e3 l\u00e0m xong\n- [ ] verify')
    $utf8 = [Text.UTF8Encoding]::new($false)
    [IO.File]::WriteAllText("$fake/view.json", (@{ body = $original; updatedAt = 't' } | ConvertTo-Json -Compress), $utf8)
    [IO.File]::WriteAllText("$fake/gh.cmd", "@echo off`r`nif `"%2`"==`"view`" (type `"%~dp0view.json`") else (copy /y `"%5`" `"%~dp0edited.md`" >nul)`r`n")
    $env:PATH = "$fake;$env:PATH"
    $item = [regex]::Unescape('\u0110\u00e3 l\u00e0m xong')
    & $pwshExe -NoProfile -File (Join-Path $PSScriptRoot 'issue-check.ps1') -Issue 1 -Item $item | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'issue-check failed against the fake gh' }
    $edited = [IO.File]::ReadAllText("$fake/edited.md", $utf8)
    if ($edited -cne $original.Replace("- [ ] $item", "- [x] $item")) { throw "issue-check damaged the body: $edited" }
  } finally {
    $env:PATH = $savedPath
    Remove-Item -LiteralPath $fake -Recurse -Force -ErrorAction SilentlyContinue
  }
}

# A guard without its routing table must refuse to spawn.
$temp = Join-Path ([IO.Path]::GetTempPath()) ('pw-routing-' + [guid]::NewGuid().ToString('N'))
try {
  New-Item -ItemType Directory -Force -Path "$temp/.agents/hooks", "$temp/scripts/tooling" | Out-Null
  Copy-Item $guard "$temp/.agents/hooks/"
  Copy-Item (Join-Path $root 'scripts/tooling/compute-fingerprints.ps1') "$temp/scripts/tooling/"
  $actual = Get-Decision "$temp/.agents/hooks/pre-tool-guard.ps1" 'claude' (Claude @{ subagent_type = 'Explore'; model = 'haiku'; effort = 'low' })
  if ($actual -ne 'deny') { throw "missing routing table: expected deny, got $actual" }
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
