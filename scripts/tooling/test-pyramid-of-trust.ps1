[CmdletBinding()]
param(
  [string]$Root = (Join-Path $PSScriptRoot '..\..'),
  [int]$Chunk = 0
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$rootPath = (Resolve-Path -LiteralPath $Root).Path
$pwshExe = (Get-Process -Id $PID).Path
$isWin = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
. (Join-Path $rootPath 'scripts\tooling\compute-fingerprints.ps1')

if ($Chunk -eq 0) {
  $selfScript = $PSCommandPath
  $results = 1..4 | ForEach-Object -ThrottleLimit 4 -Parallel {
    $c = $_
    $exe = $using:pwshExe
    $scriptPath = $using:selfScript
    $rootDir = $using:rootPath
    $out = & $exe -NoProfile -File $scriptPath -Root $rootDir -Chunk $c 2>&1
    [PSCustomObject]@{ Chunk = $c; ExitCode = $LASTEXITCODE; Output = ($out | Out-String) }
  }
  $failed = @($results | Where-Object { $_.ExitCode -ne 0 })
  if ($failed.Count -gt 0) {
    foreach ($f in $failed) {
      Write-Error "Chunk $($f.Chunk) failed (exit $($f.ExitCode)):`n$($f.Output)"
    }
    exit 1
  }
  Write-Output "PASS test-pyramid-of-trust (all adversarial test groups passed)"
  exit 0
}

$prevGhActions = $env:GITHUB_ACTIONS
$env:GITHUB_ACTIONS = ''

function Assert-Decision([object]$Resp, [string]$Expected, [string]$Label) {
  $actual = if ($null -ne $Resp -and $Resp.PSObject.Properties['decision']) { [string]$Resp.decision } else { '<missing>' }
  $reason = if ($null -ne $Resp -and $Resp.PSObject.Properties['reason']) { [string]$Resp.reason } else { '' }
  if ($actual -ne $Expected) {
    throw "$Label : expected '$Expected', got '$actual' (reason: $reason)"
  }
}

$tmpDir = Join-Path ([IO.Path]::GetTempPath()) ("pw_pot_test_" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null

try {
  if ($Chunk -eq 1) {
  # 11. Deployer UI smoke contract: Get-PrintWorkDeployerSmokeFiles lists 34 distinct screenshots, among them every question about an
  # unfinished run (card #207), the Deployer and release code share one checkpoint zone, and the Deployer has its own UI
  # fingerprint (moved from verify.ps1, card #178).
  $deployerScreens = @(Get-PrintWorkDeployerSmokeFiles)
  $resolveScreens = @('resume', 'keep', 'return', 'return-instead', 'retry', 'nothing', 'state-lost' | ForEach-Object { "deployer-resolve-$_-light.png"; "deployer-resolve-$_-dark.png" })
  if ($deployerScreens.Count -ne 34 -or @($deployerScreens | Sort-Object -Unique).Count -ne 34 -or
      @($resolveScreens | Where-Object { $deployerScreens -notcontains $_ }).Count -ne 0 -or
      $deployerScreens -notcontains 'deployer-hostkey-dialog-dark.png' -or $deployerScreens -notcontains 'deployer-acl-dialog-light.png') {
    throw "Unexpected Deployer UI screenshot contract ($($deployerScreens.Count) files)"
  }
  if ((Get-PrintWorkSensitiveZone 'client/src/PrintWork.Deployer.Core/Services/DeployPlanner.cs') -ne 'deploy-backup' -or
      (Get-PrintWorkSensitiveZone 'scripts/release/sign-deploy-manifest.ps1') -ne 'deploy-backup') {
    throw 'Deployer and release code must share the deploy-backup checkpoint zone.'
  }
  if (Test-Path -LiteralPath (Join-Path $rootPath 'client/src/PrintWork.Deployer') -PathType Container) {
    $deployerFingerprint = Get-PrintWorkDeployerFingerprint $rootPath
    if ($deployerFingerprint -notmatch '\A[a-f0-9]{64}\z' -or $deployerFingerprint -eq (Get-PrintWorkDesktopFingerprint $rootPath)) {
      throw 'Missing or reused Deployer UI fingerprint.'
    }
  }
  # 16. Verify fingerprint invalidates when .c, .h, or server/build.rs changes
  $fakeRepo = Join-Path $tmpDir 'fake-repo'
  New-Item -ItemType Directory -Force -Path (Join-Path $fakeRepo 'server\src') | Out-Null
  [IO.File]::WriteAllText((Join-Path $fakeRepo 'server\build.rs'), 'fn main() {}', [Text.UTF8Encoding]::new($false))
  [IO.File]::WriteAllText((Join-Path $fakeRepo 'server\src\krb5_shim.c'), 'int shim(void) { return 0; }', [Text.UTF8Encoding]::new($false))
  [IO.File]::WriteAllText((Join-Path $fakeRepo 'server\src\krb5_shim.h'), 'int shim(void);', [Text.UTF8Encoding]::new($false))
  $fp1 = Get-PrintWorkVerifyFingerprint -RepoRoot $fakeRepo
  [IO.File]::WriteAllText((Join-Path $fakeRepo 'server\build.rs'), 'fn main() { println!("changed"); }', [Text.UTF8Encoding]::new($false))
  $fp2 = Get-PrintWorkVerifyFingerprint -RepoRoot $fakeRepo
  [IO.File]::WriteAllText((Join-Path $fakeRepo 'server\src\krb5_shim.c'), 'int shim(void) { return 1; }', [Text.UTF8Encoding]::new($false))
  $fp3 = Get-PrintWorkVerifyFingerprint -RepoRoot $fakeRepo
  [IO.File]::WriteAllText((Join-Path $fakeRepo 'server\src\krb5_shim.h'), 'int shim(int x);', [Text.UTF8Encoding]::new($false))
  $fp4 = Get-PrintWorkVerifyFingerprint -RepoRoot $fakeRepo
  if ($fp1 -eq $fp2 -or $fp2 -eq $fp3 -or $fp3 -eq $fp4) {
    throw "Verify fingerprint failed to invalidate on server/build.rs, .c, or .h change"
  }

  # The picture fingerprint follows the Web UI sample data and capture scripts, not the test suites.
  New-Item -ItemType Directory -Force -Path (Join-Path $fakeRepo 'client\src\PrintWork.Desktop'), (Join-Path $fakeRepo 'client\tests\WebUI\harness'), (Join-Path $fakeRepo 'client\tests\fixtures') | Out-Null
  $pictureFp = Get-PrintWorkDesktopFingerprint $fakeRepo
  foreach ($case in @(
      @('client\tests\fixtures\orders.json', $true), @('client\tests\WebUI\capture-office.mjs', $true),
      @('client\tests\WebUI\harness\serve.mjs', $true), @('client\tests\WebUI\kanban.test.mjs', $false))) {
    [IO.File]::WriteAllText((Join-Path $fakeRepo $case[0]), '{}', [Text.UTF8Encoding]::new($false))
    $nextFp = Get-PrintWorkDesktopFingerprint $fakeRepo
    if (($nextFp -ne $pictureFp) -ne $case[1]) { throw "Unexpected picture fingerprint after a change of $($case[0])" }
    $pictureFp = $nextFp
  }

  & pwsh -NoProfile -File (Join-Path $rootPath 'scripts\tooling\test-mockup-parity.ps1') -Root $rootPath | Out-Null
  if ($LASTEXITCODE -ne 0) {
    throw '23g: test-mockup-parity.ps1 must pass on current repo'
  }
  }

  if ($Chunk -eq 2) {
  # 17e. ADR #83: tier floor by path, and branch diff includes committed work so splitting commits cannot lower it.
  $l1Root = Join-Path $tmpDir 'l1-gh-test'
  New-Item -ItemType Directory -Force -Path (Join-Path $l1Root 'docs\designs') | Out-Null
  New-Item -ItemType Directory -Force -Path (Join-Path $l1Root 'server\src') | Out-Null
  [IO.File]::WriteAllText((Join-Path $l1Root 'docs\designs\SITEMAP.md'), "| [auth-spec.md](auth-spec.md) | approved | 2026-12-01 | ok |`n", [Text.UTF8Encoding]::new($false))
  [IO.File]::WriteAllText((Join-Path $l1Root 'server\src\auth.rs'), '// auth', [Text.UTF8Encoding]::new($false))
  $null = & git -C $l1Root init -q 2>&1
  $null = & git -C $l1Root add docs server 2>&1
  $null = & git -C $l1Root -c user.name=t -c user.email=t@t commit -q -m init 2>&1
  $tierCases = @(
    @{ Paths = @('AGENTS.md', '.github/ISSUE_TEMPLATE/adr.yml'); Tier = 'light' },
    @{ Paths = @('docs/hooks.md', 'scripts/tooling/pre-tool-guard.mjs'); Tier = 'medium' },
    @{ Paths = @('docs/designs/x.md'); Tier = 'medium' },
    @{ Paths = @('.claude/agents/reviewer.md'); Tier = 'medium' },
    @{ Paths = @('docs/a.md', 'server/src/auth.rs'); Tier = 'heavy' },
    @{ Paths = @('.claude/settings.json'); Tier = 'heavy' }
  )
  foreach ($tc in $tierCases) {
    $got = Get-PrintWorkChangeTier $tc.Paths
    if ($got -ne $tc.Tier) { throw "17e: tier of [$($tc.Paths -join ', ')] expected $($tc.Tier), got $got" }
  }
  if ((Get-PrintWorkChangeTier $null) -ne 'heavy') { throw '17e: unknown change set must be heavy' }
  if ($null -ne (Get-PrintWorkBranchChangedFiles $l1Root)) { throw '17e: repo without origin/main must return null (fail closed)' }
  # Publish HEAD as main on a local bare "origin"; the tier base is read from the remote, not the local ref.
  $publishMain = {
    param([string]$repo)
    $bare = "$repo.origin.git"
    if (-not (Test-Path -LiteralPath $bare)) {
      $null = & git init -q --bare $bare 2>&1
      $null = & git -C $repo remote add origin $bare 2>&1
    }
    $null = & git -C $repo push -q origin HEAD:refs/heads/main 2>&1
  }
  & $publishMain $l1Root
  [IO.File]::WriteAllText((Join-Path $l1Root 'server\src\auth.rs'), '// auth v2', [Text.UTF8Encoding]::new($false))
  $null = & git -C $l1Root -c user.name=t -c user.email=t@t commit -q -am split 2>&1
  [IO.File]::WriteAllText((Join-Path $l1Root 'notes.md'), 'n', [Text.UTF8Encoding]::new($false))
  $branchFiles = Get-PrintWorkBranchChangedFiles $l1Root
  if (($branchFiles -notcontains 'server/src/auth.rs') -or ($branchFiles -notcontains 'notes.md') -or ((Get-PrintWorkChangeTier $branchFiles) -ne 'heavy')) {
    throw "17e: branch diff must include committed and untracked files, got: $($branchFiles -join ', ')"
  }
  $null = & git -C $l1Root update-ref refs/remotes/origin/main HEAD 2>&1
  $movedRefFiles = Get-PrintWorkBranchChangedFiles $l1Root
  if ($movedRefFiles -notcontains 'server/src/auth.rs') { throw "17e: moving the local origin/main ref must not hide committed work, got: $($movedRefFiles -join ', ')" }
  & $publishMain $l1Root
  Remove-Item -LiteralPath (Join-Path $l1Root 'notes.md')
  [IO.File]::WriteAllText((Join-Path $l1Root 'server\src\auth.rs'), '// auth v3', [Text.UTF8Encoding]::new($false))
  $null = & git -C $l1Root add server/src/auth.rs 2>&1
  $null = & git -C $l1Root restore --worktree --source=HEAD server/src/auth.rs 2>&1
  $stagedOnlyFiles = Get-PrintWorkBranchChangedFiles $l1Root
  if ($stagedOnlyFiles -notcontains 'server/src/auth.rs') { throw "17e: staged-only change must be listed, got: $($stagedOnlyFiles -join ', ')" }
  $null = & git -C $l1Root restore --staged server/src/auth.rs 2>&1
  $null = & git -C $l1Root mv server/src/auth.rs docs/auth.md 2>&1
  $renameFiles = Get-PrintWorkBranchChangedFiles $l1Root
  if ((Get-PrintWorkChangeTier $renameFiles) -ne 'heavy') { throw "17e: renaming a sensitive file to .md must stay heavy, got: $($renameFiles -join ', ')" }
  New-Item -ItemType Directory -Force -Path (Join-Path $l1Root 'server\migrations') | Out-Null
  [IO.File]::WriteAllText((Join-Path $l1Root "server\migrations\0099_$([char]0x0111)$([char]0x01A1)n.sql"), 'select 1;', [Text.UTF8Encoding]::new($false))
  $unicodeFiles = Get-PrintWorkBranchChangedFiles $l1Root
  if ((Get-PrintWorkChangeTier $unicodeFiles) -ne 'heavy') { throw "17e: untracked non-ASCII migration must be heavy, got: $($unicodeFiles -join ', ')" }
  }

  if ($Chunk -eq 3) {
  # 19. handoff-hook.ps1: read-only turn skip & cross-thread stale cascade fix
  $hhRepo = Join-Path $tmpDir 'hh-repo'
  New-Item -ItemType Directory -Force -Path (Join-Path $hhRepo 'server\src') | Out-Null
  [IO.File]::WriteAllText((Join-Path $hhRepo 'server\src\auth.rs'), '// v1', [Text.UTF8Encoding]::new($false))
  [IO.File]::WriteAllText((Join-Path $hhRepo 'server\src\events.rs'), '// events v1', [Text.UTF8Encoding]::new($false))
  git -C $hhRepo init -q
  git -C $hhRepo config user.email 'test@example.com'
  git -C $hhRepo config user.name 'Test'
  git -C $hhRepo add -A
  git -C $hhRepo commit -q -m 'init'
  [IO.File]::WriteAllText((Join-Path $hhRepo 'server\src\auth.rs'), '// dirty v2', [Text.UTF8Encoding]::new($false))
  [IO.File]::WriteAllText((Join-Path $hhRepo 'server\src\events.rs'), '// events dirty v2', [Text.UTF8Encoding]::new($false))

  $roTranscript = Join-Path $tmpDir 'ro-transcript.jsonl'
  $roLines = @(
    (@{ type = 'user'; message = @{ content = @(@{ type = 'text'; text = 'Review auth.rs' }) } } | ConvertTo-Json -Compress -Depth 6),
    (@{ type = 'assistant'; message = @{ content = @(@{ type = 'tool_use'; name = 'read_file'; input = @{ Path = 'server/src/auth.rs' } }) } } | ConvertTo-Json -Compress -Depth 6)
  )
  [IO.File]::WriteAllLines($roTranscript, $roLines, [Text.UTF8Encoding]::new($false))

  $hhScript = Join-Path $rootPath 'scripts\tooling\handoff-hook.ps1'
  $r19aJson = (@{ conversationId = 'ro-subagent'; executionNum = 1; terminationReason = 'NO_TOOL_CALL'; fullyIdle = $true; transcriptPath = $roTranscript } | ConvertTo-Json -Compress) |
    & $pwshExe -NoProfile -ExecutionPolicy Bypass -File $hhScript -Provider gemini -Event Stop -Root $hhRepo | Out-String
  $r19a = $r19aJson | ConvertFrom-Json
  $r19aDec = if ($r19a.PSObject.Properties['decision']) { [string]$r19a.decision } else { '' }
  if ($r19aDec -eq 'continue') {
    throw "19a: Read-only turn should not be blocked by handoff-hook.ps1 (reason: $($r19a.reason))"
  }

  # The tail that was read may start after the user's message and the edit: such a turn is not known to be read-only.
  $cutTranscript = Join-Path $tmpDir 'cut-transcript.jsonl'
  [IO.File]::WriteAllLines($cutTranscript, [string[]]@($roLines[1]), [Text.UTF8Encoding]::new($false))
  $r19dJson = (@{ conversationId = 'cut-agent'; executionNum = 1; terminationReason = 'NO_TOOL_CALL'; fullyIdle = $true; transcriptPath = $cutTranscript } | ConvertTo-Json -Compress) |
    & $pwshExe -NoProfile -ExecutionPolicy Bypass -File $hhScript -Provider gemini -Event Stop -Root $hhRepo | Out-String
  Assert-Decision ($r19dJson | ConvertFrom-Json) 'continue' '19d: A turn whose start was not read must still block Stop on uncovered dirty workspace'

  $mutTranscript = Join-Path $tmpDir 'mut-transcript.jsonl'
  $mutLines = @(
    (@{ type = 'user'; message = @{ content = @(@{ type = 'text'; text = 'Edit auth.rs' }) } } | ConvertTo-Json -Compress -Depth 6),
    (@{ type = 'assistant'; message = @{ content = @(@{ type = 'tool_use'; name = 'edit_file'; input = @{ Path = 'server/src/auth.rs' } }) } } | ConvertTo-Json -Compress -Depth 6)
  )
  [IO.File]::WriteAllLines($mutTranscript, $mutLines, [Text.UTF8Encoding]::new($false))
  $r19cJson = (@{ conversationId = 'mut-agent'; executionNum = 1; terminationReason = 'NO_TOOL_CALL'; fullyIdle = $true; transcriptPath = $mutTranscript } | ConvertTo-Json -Compress) |
    & $pwshExe -NoProfile -ExecutionPolicy Bypass -File $hhScript -Provider gemini -Event Stop -Root $hhRepo | Out-String
  $r19c = $r19cJson | ConvertFrom-Json
  Assert-Decision $r19c 'continue' '19c: Mutating turn with transcript must still block Stop on uncovered dirty workspace'

  $handoffExe = Join-Path $rootPath 'scripts\tooling\handoff.ps1'
  $cpA = @{
    expected_revision = 0; agent = 'codex:thread-a'; recipient = ''; state = 'waiting'; reason = 'stop'
    task_source = 'owner_direct'; design_spec = 'docs/designs/auth-spec.md'; approval = 'Owner approved'
    goal = 'Work on auth and events'; scope = 'auth.rs and events.rs'
    paths = @('server/src/auth.rs', 'server/src/events.rs')
    done = 'Updated both files in thread A'; next = 'Verify in thread A'; blocker = 'Waiting on thread B'
    verification = @(@{ command = 'verify.ps1'; result = 'not_run'; evidence = '' })
  } | ConvertTo-Json -Compress -Depth 6
  $cpA | & $pwshExe -NoProfile -ExecutionPolicy Bypass -File $handoffExe Save -Task 'thread-a' -Root $hhRepo | Out-Null

  # Modify events.rs so thread-a becomes stale with drift = server/src/events.rs
  [IO.File]::WriteAllText((Join-Path $hhRepo 'server\src\events.rs'), '// events dirty v3', [Text.UTF8Encoding]::new($false))
  $r19b1Json = (@{ conversationId = 'thread-b'; executionNum = 1; terminationReason = 'NO_TOOL_CALL'; fullyIdle = $true } | ConvertTo-Json -Compress) |
    & $pwshExe -NoProfile -ExecutionPolicy Bypass -File $hhScript -Provider gemini -Event Stop -Root $hhRepo | Out-String
  $r19b1 = $r19b1Json | ConvertFrom-Json
  Assert-Decision $r19b1 'continue' '19b1: Drifted uncovered events.rs must block Stop'

  $cpB = @{
    expected_revision = 0; agent = 'gemini:thread-b'; recipient = ''; state = 'ready'; reason = 'stop'
    task_source = 'owner_direct'; design_spec = 'docs/designs/auth-spec.md'; approval = 'Owner approved'
    goal = 'Patch events.rs only'; scope = 'server/src/events.rs'
    paths = @('server/src/events.rs')
    done = 'Updated server/src/events.rs'; next = 'Ready for merge'; blocker = ''
    verification = @(@{ command = 'verify.ps1'; result = 'pass'; evidence = '' })
  } | ConvertTo-Json -Compress -Depth 6
  $cpB | & $pwshExe -NoProfile -ExecutionPolicy Bypass -File $handoffExe Save -Task 'thread-b' -Root $hhRepo | Out-Null

  $r19b2Json = (@{ conversationId = 'thread-b'; executionNum = 1; terminationReason = 'NO_TOOL_CALL'; fullyIdle = $true } | ConvertTo-Json -Compress) |
    & $pwshExe -NoProfile -ExecutionPolicy Bypass -File $hhScript -Provider gemini -Event Stop -Root $hhRepo | Out-String
  $r19b2 = $r19b2Json | ConvertFrom-Json
  $r19b2Dec = if ($r19b2.PSObject.Properties['decision']) { [string]$r19b2.decision } else { '' }
  if ($r19b2Dec -eq 'continue') {
    throw "19b2: Untouched auth.rs in stale thread-a must remain covered without cascading (reason: $($r19b2.reason))"
  }


  # 20b (F2): Read-only shell run_command does not block Stop; mutating or pipe/redirect bypass commands still block
  $roShellTx = Join-Path $tmpDir 'f2-ro-shell.jsonl'
  $roShellLines = @(
    (@{ type = 'user'; message = @{ content = @(@{ type = 'text'; text = 'Check git and issues' }) } } | ConvertTo-Json -Compress -Depth 6),
    (@{ type = 'assistant'; message = @{ content = @(@{ type = 'tool_use'; name = 'run_command'; input = @{ CommandLine = 'git status --short; gh issue list --state open | Select-Object -First 5' } }) } } | ConvertTo-Json -Compress -Depth 6)
  )
  [IO.File]::WriteAllLines($roShellTx, $roShellLines, [Text.UTF8Encoding]::new($false))
  $r20b1Json = (@{ conversationId = 'ro-shell-agent'; executionNum = 1; terminationReason = 'NO_TOOL_CALL'; fullyIdle = $true; transcriptPath = $roShellTx } | ConvertTo-Json -Compress) |
    & $pwshExe -NoProfile -ExecutionPolicy Bypass -File $hhScript -Provider gemini -Event Stop -Root $hhRepo | Out-String
  $r20b1 = $r20b1Json | ConvertFrom-Json
  $r20b1Dec = if ($r20b1.PSObject.Properties['decision']) { [string]$r20b1.decision } else { '' }
  if ($r20b1Dec -eq 'continue') {
    throw "20b1 (F2): Read-only shell turn must not be blocked by level1-dirty-workspace (reason: $($r20b1.reason))"
  }

  [IO.File]::WriteAllText((Join-Path $hhRepo 'server\src\events.rs'), '// events dirty v4', [Text.UTF8Encoding]::new($false))
  foreach ($bypassCmd in @(
    'Set-Content server/src/events.rs "// x"',
    'git status | ForEach-Object { Remove-Item x }',
    'git status 1>server/src/events.rs',
    'git status || rm server/src/events.rs',
    'git branch -D main'
  )) {
    $mutShellTx = Join-Path $tmpDir 'f2-mut-shell.jsonl'
    $mutShellLines = @(
      (@{ type = 'user'; message = @{ content = @(@{ type = 'text'; text = 'Run cmd' }) } } | ConvertTo-Json -Compress -Depth 6),
      (@{ type = 'assistant'; message = @{ content = @(@{ type = 'tool_use'; name = 'run_command'; input = @{ CommandLine = $bypassCmd } }) } } | ConvertTo-Json -Compress -Depth 6)
    )
    [IO.File]::WriteAllLines($mutShellTx, $mutShellLines, [Text.UTF8Encoding]::new($false))
    $r20b2Json = (@{ conversationId = 'mut-shell-agent'; executionNum = 1; terminationReason = 'NO_TOOL_CALL'; fullyIdle = $true; transcriptPath = $mutShellTx } | ConvertTo-Json -Compress) |
      & $pwshExe -NoProfile -ExecutionPolicy Bypass -File $hhScript -Provider gemini -Event Stop -Root $hhRepo | Out-String
    $r20b2 = $r20b2Json | ConvertFrom-Json
    Assert-Decision $r20b2 'continue' "20b2 (F2): Bypass shell command '$bypassCmd' must still block Stop"
  }

  # 21. Issue #38: a Swarm Worker inherits the parent Level-1 checkpoint in the handoff Stop check
  $swRepo = Join-Path $tmpDir 'swarm-inherit-repo'
  New-Item -ItemType Directory -Force -Path (Join-Path (Join-Path $swRepo 'server') 'src') | Out-Null
  New-Item -ItemType Directory -Force -Path (Join-Path (Join-Path $swRepo 'docs') 'designs') | Out-Null
  New-Item -ItemType Directory -Force -Path (Join-Path $swRepo 'graphify-out') | Out-Null
  New-Item -ItemType Directory -Force -Path (Join-Path $swRepo '.serena') | Out-Null
  $swServerSrc = Join-Path (Join-Path $swRepo 'server') 'src'
  $swDesigns = Join-Path (Join-Path $swRepo 'docs') 'designs'
  [IO.File]::WriteAllText((Join-Path $swServerSrc 'domain.rs'), ((1..140 | ForEach-Object { "// line $_" }) -join "`n"), [Text.UTF8Encoding]::new($false))
  [IO.File]::WriteAllText((Join-Path $swServerSrc 'events.rs'), "// events`n", [Text.UTF8Encoding]::new($false))
  [IO.File]::WriteAllText((Join-Path $swServerSrc 'auth.rs'), "// auth`n", [Text.UTF8Encoding]::new($false))
  [IO.File]::WriteAllText((Join-Path $swDesigns 'SITEMAP.md'), "| Design | Status | Date | Note |`n| --- | --- | --- | --- |`n| [s1.md](s1.md) | approved | 2026-12-02 | S1 |`n", [Text.UTF8Encoding]::new($false))
  [IO.File]::WriteAllText((Join-Path $swDesigns 's1.md'), "# S1`n", [Text.UTF8Encoding]::new($false))
  [IO.File]::WriteAllText((Join-Path (Join-Path $swRepo 'graphify-out') 'graph.json'), '{}', [Text.UTF8Encoding]::new($false))
  [IO.File]::WriteAllText((Join-Path (Join-Path $swRepo 'graphify-out') '.graphify_python'), 'python', [Text.UTF8Encoding]::new($false))
  [IO.File]::WriteAllText((Join-Path (Join-Path $swRepo '.serena') 'project.yml'), 'project_name: test', [Text.UTF8Encoding]::new($false))
  git -C $swRepo init -q
  git -C $swRepo config user.email 'test@example.com'
  git -C $swRepo config user.name 'Test'
  git -C $swRepo add -A
  git -C $swRepo commit -q -m 'init'

  $swBrain = Join-Path $tmpDir 'sw-brain'
  $parentId = 'aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb'
  $workerId = 'cccccccc-4444-5555-6666-dddddddddddd'
  $parentTx = Join-Path (Join-Path (Join-Path (Join-Path $swBrain $parentId) '.system_generated') 'logs') 'transcript.jsonl'
  $workerTx = Join-Path (Join-Path (Join-Path (Join-Path $swBrain $workerId) '.system_generated') 'logs') 'transcript.jsonl'
  New-Item -ItemType Directory -Force -Path (Split-Path -Parent $parentTx) | Out-Null
  New-Item -ItemType Directory -Force -Path (Split-Path -Parent $workerTx) | Out-Null

  $parentLines = @(
    (@{ source = 'USER'; content = 'start S1' } | ConvertTo-Json -Compress),
    (@{ source = 'MODEL'; tool_calls = @(
      @{ name = 'call_mcp_tool'; args = @{ ServerName = 'graphify'; ToolName = 'query_graph'; Arguments = '{}' } },
      @{ name = 'call_mcp_tool'; args = @{ ServerName = 'serena'; ToolName = 'find_symbol'; Arguments = '{}' } }
    ) } | ConvertTo-Json -Compress -Depth 6)
  )
  [IO.File]::WriteAllLines($parentTx, $parentLines, [Text.UTF8Encoding]::new($false))

  $workerLines = @(
    (@{ source = 'SYSTEM'; type = 'SYSTEM_MESSAGE'; content = "The following is a <SYSTEM_MESSAGE>:`n<SYSTEM_MESSAGE>`n[Message] sender=system priority=MESSAGE_PRIORITY_HIGH content=[swarm] new board message #30`n</SYSTEM_MESSAGE>" } | ConvertTo-Json -Compress),
    (@{ source = 'SYSTEM'; type = 'SYSTEM_MESSAGE'; content = "The following is a <SYSTEM_MESSAGE>:`n<SYSTEM_MESSAGE>`n[Message] sender=$parentId priority=MESSAGE_PRIORITY_HIGH content=You have just started. Your assignment (recorded on the board as #30 for @s1-author):`nOwn server/src/domain.rs and server/src/events.rs`n</SYSTEM_MESSAGE>" } | ConvertTo-Json -Compress),
    # ADR #156: the worker reads ponytail itself before its first code edit.
    (@{ source = 'MODEL'; tool_calls = @(@{ name = 'view_file'; args = @{ AbsolutePath = '.agents/skills/ponytail/SKILL.md' } }) } | ConvertTo-Json -Compress -Depth 6),
    (@{ source = 'MODEL'; tool_calls = @(@{ name = 'edit_file'; args = @{ Path = 'server/src/events.rs' } }) } | ConvertTo-Json -Compress -Depth 6),
    (@{ source = 'MODEL'; type = 'PLANNER_RESPONSE'; content = "@s1-verifier [ready]`nSkill: ponytail, ponytail-review, ponytail-audit, code-review-and-quality, security-and-hardening" } | ConvertTo-Json -Compress)
  )
  [IO.File]::WriteAllLines($workerTx, $workerLines, [Text.UTF8Encoding]::new($false))

  # Save parent Coordinator Level-1 checkpoint covering server/src/domain.rs and sensitive server/src/events.rs (realtime zone)
  $swCp = @{
    expected_revision = 0; agent = "gemini:$parentId"; recipient = ''; state = 'working'; reason = 'start'
    task_source = 'gh:29:doing:antigravity'; design_spec = 'docs/designs/s1.md'; approval = 'Owner approved S1'
    goal = 'Implement S1 domain and events'; scope = 'server/src/domain.rs, server/src/events.rs'; paths = @('server/src/domain.rs', 'server/src/events.rs')
    done = 'Surveyed domain and events'; next = 'Edit domain and events'; verification = @(@{ command = 'cargo test'; result = 'not_run'; evidence = '' })
    blocker = ''
  } | ConvertTo-Json -Compress -Depth 6
  $hhArgsPrefix = if ($isWin) { @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File') } else { @('-NoProfile', '-File') }
  $swCp | & $pwshExe @hhArgsPrefix $handoffExe Save -Task 'sw-s1' -Root $swRepo | Out-Null

  # 21a: Swarm Worker Stop passes on parent-covered sensitive events.rs
  [IO.File]::WriteAllText((Join-Path $swServerSrc 'events.rs'), "// edited sensitive file by worker`n", [Text.UTF8Encoding]::new($false))

  $r21aHandoffStop = (@{ conversationId = $workerId; executionNum = 1; terminationReason = 'NO_TOOL_CALL'; fullyIdle = $true; transcriptPath = $workerTx } | ConvertTo-Json -Compress) |
    & $pwshExe @hhArgsPrefix $hhScript -Provider gemini -Event Stop -Root $swRepo | Out-String | ConvertFrom-Json
  $r21aHhDec = if ($r21aHandoffStop.PSObject.Properties['decision']) { [string]$r21aHandoffStop.decision } else { '' }
  if ($r21aHhDec -eq 'continue') { throw "21a-handoff: Swarm Worker Stop should not block on parent-covered sensitive events.rs (reason: $($r21aHandoffStop.reason))" }

  # 21b: Swarm Worker Stop still blocks on an uncovered sensitive file (server/src/auth.rs)
  [IO.File]::WriteAllText((Join-Path $swServerSrc 'auth.rs'), "// uncovered dirty edit`n", [Text.UTF8Encoding]::new($false))
  $r21bHhStop = (@{ conversationId = $workerId; executionNum = 1; terminationReason = 'NO_TOOL_CALL'; fullyIdle = $true; transcriptPath = $workerTx } | ConvertTo-Json -Compress) |
    & $pwshExe @hhArgsPrefix $hhScript -Provider gemini -Event Stop -Root $swRepo | Out-String | ConvertFrom-Json
  Assert-Decision $r21bHhStop 'continue' '21b-handoff: Swarm Worker Stop must STILL block when uncovered sensitive auth.rs is dirty'
  git -C $swRepo checkout -- server/src/auth.rs | Out-Null
  }

  if ($Chunk -eq 4) {
  # 26f: verify.ps1 -ReuseFreshStamp reuses a matching stamp
  $tmpVerify = Join-Path $tmpDir 'tmp-verify-reuse'
  New-Item -ItemType Directory -Force -Path (Join-Path $tmpVerify 'scripts\tooling') | Out-Null
  Copy-Item -LiteralPath (Join-Path $rootPath 'scripts\tooling\verify.ps1') -Destination (Join-Path $tmpVerify 'scripts\tooling\verify.ps1')
  Copy-Item -LiteralPath (Join-Path $rootPath 'scripts\tooling\compute-fingerprints.ps1') -Destination (Join-Path $tmpVerify 'scripts\tooling\compute-fingerprints.ps1')
  & git -C $tmpVerify init -q
  & git -C $tmpVerify -c user.name=t -c user.email=t@t add scripts
  & git -C $tmpVerify -c user.name=t -c user.email=t@t commit -q -m init
  $stampDirReuse = Join-Path $tmpVerify '.dev\runs\latest'
  New-Item -ItemType Directory -Force -Path $stampDirReuse | Out-Null
  $fpReuse = Get-PrintWorkVerifyFingerprint $tmpVerify
  $stampReuseJson = @{ status = 'PASS'; scopes = @('Repo'); skipUiSmoke = $true; verifyFingerprint = $fpReuse } | ConvertTo-Json -Compress
  [IO.File]::WriteAllText((Join-Path $stampDirReuse 'verify-stamp.json'), $stampReuseJson, [Text.UTF8Encoding]::new($false))
  $reuseOut = & $pwshExe -NoProfile -File (Join-Path $tmpVerify 'scripts\tooling\verify.ps1') -Scope Repo -ReuseFreshStamp 2>&1 | Out-String
  if ($LASTEXITCODE -ne 0 -or $reuseOut -notmatch 'PASS verify \(reused fresh stamp\)') {
    throw "26f: expected verify.ps1 -Scope Repo -ReuseFreshStamp to reuse stamp, got exit=$LASTEXITCODE out=$reuseOut"
  }
  }

  Write-Output "PASS test-pyramid-of-trust (chunk $Chunk passed)"
} finally {
  $env:GITHUB_ACTIONS = $prevGhActions
  if (Test-Path -LiteralPath $tmpDir) {
    Remove-Item -LiteralPath $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
  }
}
