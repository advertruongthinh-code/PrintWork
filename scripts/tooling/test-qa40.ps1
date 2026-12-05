[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$pwsh = (Get-Process -Id $PID).Path
$guard = Join-Path $PSScriptRoot '../../.agents/hooks/pre-tool-guard.ps1'
$gitGate = Join-Path $PSScriptRoot 'verify-git-target.ps1'
. (Join-Path $PSScriptRoot 'compute-fingerprints.ps1')
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('printwork-qa40-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $fixture

function Invoke-FixtureGit([string[]]$Arguments) {
  $output = & git -C $fixture @Arguments
  if ($LASTEXITCODE -ne 0) { throw "Fixture Git failed: $($Arguments[0])" }
  $output
}

function Assert-Decision([string]$Decision, [string]$Label) {
  $result = $payload | ConvertTo-Json -Depth 7 -Compress | & $pwsh -NoProfile -File $guard -Root $fixture -Provider codex
  $actual = $result | ConvertFrom-Json -AsHashtable
  if ($LASTEXITCODE -ne 0 -or ($Decision -eq 'allow' -and $actual.Count -ne 0) -or
      ($Decision -eq 'deny' -and (-not $actual.Contains('decision') -or $actual['decision'] -ne 'block'))) {
    throw "Unexpected guard decision for $Label"
  }
}

function Assert-Target([string]$Mode, [bool]$Allowed, [string]$Updates = '') {
  $output = $Updates | & $pwsh -NoProfile -File $gitGate -Mode $Mode -Root $fixture 2>&1
  if (($LASTEXITCODE -eq 0) -ne $Allowed) { throw "Unexpected Git ${Mode} result: $output" }
}

$githubActions = $env:GITHUB_ACTIONS
try {
  # Exercise local hook enforcement even when the fixture runs on a CI runner.
  $env:GITHUB_ACTIONS = $null
  Invoke-FixtureGit @('init', '--quiet')
  $null = New-Item -ItemType Directory -Path (Join-Path $fixture '.dev/handoff'), (Join-Path $fixture '.dev/runs/latest')
  $null = New-Item -ItemType Directory -Path (Join-Path $fixture 'graphify-out'), (Join-Path $fixture '.serena')
  Set-Content -LiteralPath (Join-Path $fixture '.gitignore') -Value @('.dev/', 'graphify-out/', '.serena/')
  Set-Content -LiteralPath (Join-Path $fixture 'graphify-out/graph.json') -Value '{}'
  Set-Content -LiteralPath (Join-Path $fixture 'graphify-out/.graphify_python') -Value 'fixture'
  Set-Content -LiteralPath (Join-Path $fixture '.serena/project.yml') -Value 'fixture'

  $sessionId = [guid]::NewGuid().ToString()
  $trace = Join-Path $fixture '.dev/handoff/fixture.jsonl'
  $header = @{ type = 'session_meta'; payload = @{ id = $sessionId; cwd = $fixture } }
  $events = foreach ($server in @('graphify', 'serena')) {
    @{
      type = 'event_msg'; payload = @{ type = 'item_completed'; item = @{
        type = 'McpToolCall'; status = 'completed'; server = $server; tool = 'query_test';
        arguments = @{}; result = @{ content = @(); isError = $false }
      } }
    }
  }
  $registry = @{ sessions = @(@{ agent = "codex:${sessionId}"; session_id = $sessionId; provider = 'codex'; transcript_path = $trace }) }
  $registry | ConvertTo-Json -Depth 6 -Compress | Set-Content -LiteralPath (Join-Path $fixture '.dev/handoff/sessions.json')
  @($header) + $events | ForEach-Object { $_ | ConvertTo-Json -Depth 7 -Compress } | Set-Content -LiteralPath $trace
  $payload = @{
    session_id = $sessionId; cwd = $fixture; tool_name = 'apply_patch';
    tool_input = @{ patch = "*** Begin Patch`n*** Add File: client/src/Qa40Fixture.cs`n+// fixture`n*** End Patch" }
  }
  Assert-Decision 'allow' 'registered Codex survey with no payload transcript'
  $payload.transcript_path = Join-Path $fixture '.dev/handoff/missing.jsonl'
  Assert-Decision 'allow' 'registered Codex survey with stale transcript pointer'
  $payload.session_id = [guid]::NewGuid().ToString()
  Assert-Decision 'deny' 'different session'
  $payload.session_id = $sessionId
  $header.payload.cwd = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
  @($header) + $events | ForEach-Object { $_ | ConvertTo-Json -Depth 7 -Compress } | Set-Content -LiteralPath $trace
  Assert-Decision 'deny' 'different Git checkout'

  $payload.tool_name = 'exec_command'
  $payload.skipVerifyStampCheck = $true
  foreach ($operation in @('commit', 'push')) {
    $payload.tool_input = @{ command = "git $operation --no-verify" }
    Assert-Decision 'deny' "Git $operation without target verification"
  }
  foreach ($options in @('-n', '-qn', '-pn', '"-n"', "'-pn'")) {
    $payload.tool_input = @{ command = "git commit $options" }
    Assert-Decision 'deny' 'Git commit short options without target verification'
  }
  foreach ($options in @('-q', '-qmnotes')) {
    $payload.tool_input = @{ command = "git commit $options" }
    Assert-Decision 'allow' 'Git commit with target verification enabled'
  }
  foreach ($command in @(
    'git commit -m "fix: handle -nullable options"',
    'git commit -m "fix: document --no-verify usage"',
    'git commit -m "fix: update tooling"; git log -n 1',
    'git commit -m -notes',
    'git commit --mess -notes',
    'git commit -pm -notes',
    'git commit "-m" -notes',
    'git commit -m "fix: document; git commit -n"',
    'git commit -- -notes',
    'git push -o --no-verify',
    'git push -nqo --no-verify'
  )) {
    $payload.tool_input = @{ command = $command }
    Assert-Decision 'allow' 'Git commit with option-like text outside commit options'
  }
  $payload.tool_input = @{ command = 'git commit -m "fix: update tooling" -qn' }
  Assert-Decision 'deny' 'Git commit bypass option after a quoted message'
  foreach ($command in @(
    'git commit "--no-verify"',
    'git commit --no-"verify"',
    'git commit "--no-veri"',
    'git commit -m "" --no-verify',
    "git push -o '' --no-verify",
    "git push '--no-verify'",
    'git push --no-verif'
  )) {
    $payload.tool_input = @{ command = $command }
    Assert-Decision 'deny' 'Git command with a quoted verification bypass option'
  }

  Set-Content -LiteralPath (Join-Path $fixture 'sample.txt') -Value 'older content'
  Invoke-FixtureGit @('add', '--', '.gitignore', 'sample.txt')
  Invoke-FixtureGit @('-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', 'commit', '--quiet', '-m', 'fixture')
  $oldCommit = Invoke-FixtureGit @('rev-parse', 'HEAD')
  Set-Content -LiteralPath (Join-Path $fixture 'sample.txt') -Value 'verified content'
  if (Get-PrintWorkVerifiedIndexTree $fixture) { throw 'Unstaged changes unexpectedly produced a proof tree' }
  Invoke-FixtureGit @('add', '--', 'sample.txt')
  $verified = Get-PrintWorkVerifiedIndexTree $fixture
  if (-not $verified) { throw 'Clean staged changes did not produce a proof tree' }
  @{
    status = 'PASS'; gitTree = $verified; scopes = @('All'); skipUiSmoke = $false
  } | ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $fixture '.dev/runs/latest/verify-stamp.json')
  Assert-Target 'Commit' $true
  Invoke-FixtureGit @('-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', 'commit', '--quiet', '-m', 'verified')
  $newCommit = Invoke-FixtureGit @('rev-parse', 'HEAD')
  $update = "refs/heads/test $newCommit refs/heads/test $oldCommit"
  Assert-Target 'Push' $true $update
  Assert-Target 'Push' $false "refs/heads/test $oldCommit refs/heads/test $newCommit"
  Assert-Target 'Push' $false "$update`nrefs/heads/other $oldCommit refs/heads/other $newCommit"
  Set-Content -LiteralPath (Join-Path $fixture 'sample.txt') -Value 'unverified stage'
  Invoke-FixtureGit @('add', '--', 'sample.txt')
  Set-Content -LiteralPath (Join-Path $fixture 'sample.txt') -Value 'verified content'
  Assert-Target 'Commit' $false
  Assert-Target 'Push' $true $update
  Write-Output 'PASS QA #40 Codex survey and Git target'
} finally {
  $env:GITHUB_ACTIONS = $githubActions
  $verifiedPath = (Resolve-Path -LiteralPath $fixture).Path
  $tempPrefix = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path.TrimEnd([IO.Path]::DirectorySeparatorChar)
  if ($verifiedPath.StartsWith($tempPrefix + [IO.Path]::DirectorySeparatorChar + 'printwork-qa40-', [StringComparison]::OrdinalIgnoreCase)) {
    Remove-Item -LiteralPath $verifiedPath -Recurse -Force
  }
}
