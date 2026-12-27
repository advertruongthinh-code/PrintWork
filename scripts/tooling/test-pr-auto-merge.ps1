# Exercise the workflow with an in-memory gh stub. No checkout, token or network is required.
$ErrorActionPreference = 'Stop'
$workflow = Get-Content (Join-Path $PSScriptRoot '../../.github/workflows/pr-auto-merge.yml') -Raw
if ($workflow -notmatch '(?m)^    types: \[labeled, unlabeled, ready_for_review, auto_merge_enabled\]' -or
    $workflow -notmatch "github.event.label.name == 'hold'" -or $workflow -notmatch 'workflow_run:' -or
    $workflow -notmatch '(?m)^  push:\r?\n    branches: \[main\]' -or $workflow -match '(?m)^\s*schedule:' -or
    $workflow -notmatch '(?m)^  cancel-in-progress: false\r?$' -or $workflow -notmatch '(?m)^    timeout-minutes: \d+\r?$' -or
    $workflow -match '(?i)\bStart-Sleep\b|gh run watch|--watch') {
  throw 'Expected label, CI completion and main push triggers in one serial group with a timeout and without polling'
}
# A run whose job is skipped must not join the serial group, or it evicts the pending real run. The group repeats the
# job condition, so the two must stay identical.
$jobIf = [regex]::Match($workflow, '(?ms)^    if: >\r?\n(?<c>.*?)^    runs-on:')
$group = [regex]::Match($workflow, "(?ms)^  group: >-\r?\n\s*\$\{\{ \((?<c>.*?)\) && 'pr-auto-merge' \|\| format\('pr-auto-merge-skipped-\{0\}', github\.run_id\) \}\}\r?\n  cancel-in-progress")
if (!$jobIf.Success -or !$group.Success -or
    (($jobIf.Groups['c'].Value -replace '\s+', ' ').Trim() -ne ($group.Groups['c'].Value -replace '\s+', ' ').Trim())) {
  throw 'Expected the concurrency group to join pr-auto-merge only under the job condition'
}
# A branch update pushes with GITHUB_TOKEN, which starts no CI, so the workflow dispatches CI and must accept that run.
if ($workflow -notmatch '(?m)^  actions: write\r?$' -or $workflow -notmatch '(?m)^      statuses: write\r?$' -or $workflow -match '(?m)^  statuses:' -or
    # A failed or cancelled dispatched run must also start a pass, or the update queue stalls behind it.
    $workflow -notmatch "\|\|\s+github.event.workflow_run.event == 'workflow_dispatch'\)\)" -or
    $workflow -cmatch '--force|--rebase|pr update-branch|/update-branch') {
  throw 'Expected a merge-only branch update that re-runs CI by workflow_dispatch'
}
# A CI run dispatched with GITHUB_TOKEN raises no workflow_run event, so CI hands its end back by dispatching this
# workflow, on every outcome and also after a person re-runs it (github.actor stays the bot, triggering_actor does not).
$ci = Get-Content (Join-Path $PSScriptRoot '../../.github/workflows/ci.yml') -Raw
if ($workflow -notmatch '(?m)^  workflow_dispatch:' -or $workflow -notmatch "github.event_name == 'workflow_dispatch'" -or
    $ci -notmatch "(?ms)^  notify-auto-merge:.*?if: always\(\) && github.event_name == 'workflow_dispatch' && github.actor == 'github-actions\[bot\]'.*?gh workflow run pr-auto-merge\.yml") {
  throw 'Expected PrintWork CI to dispatch PR Auto-Merge when a run it dispatched ends'
}
# The CI Gate is what the merge trusts: a lane that should have run but was skipped must not pass it.
$gateScript = [regex]::Match($ci, '(?ms)^  ci-gate:.*?^        run: \|\r?\n(?<s>.*?)(?=^\r?\n?  \S|^  #)')
if (!$gateScript.Success) { throw 'Cannot find the CI Gate script in ci.yml' }
$gateFile = Join-Path ([IO.Path]::GetTempPath()) ('pw-ci-gate-' + [guid]::NewGuid().ToString('N') + '.ps1')
$gateSummary = "$gateFile.md"
[IO.File]::WriteAllText($gateFile, ($gateScript.Groups['s'].Value -replace '(?m)^          ', ''))
try {
  # RUN_SERVER, RUN_DOCKER, RUN_CLIENT, repo, server-windows, server-linux, docker, client -> expected exit code
  foreach ($gateCase in @(
      @('false', 'false', 'false', 'success', 'skipped', 'skipped', 'skipped', 'skipped', 0),
      @('true', 'false', 'false', 'success', 'success', 'skipped', 'skipped', 'skipped', 0),
      @('true', 'false', 'false', 'success', 'skipped', 'success', 'skipped', 'skipped', 0),
      @('true', 'false', 'false', 'success', 'skipped', 'skipped', 'skipped', 'skipped', 1),
      @('false', 'false', 'true', 'success', 'skipped', 'skipped', 'skipped', 'skipped', 1),
      @('false', 'false', 'true', 'success', 'skipped', 'skipped', 'skipped', 'success', 0),
      @('false', 'true', 'false', 'success', 'skipped', 'skipped', 'skipped', 'skipped', 0),
      @('false', 'false', 'false', 'failure', 'skipped', 'skipped', 'skipped', 'skipped', 1),
      @('true', 'false', 'false', 'success', 'failure', 'success', 'skipped', 'skipped', 1))) {
    $env:RUN_SERVER, $env:RUN_DOCKER, $env:RUN_CLIENT = $gateCase[0], $gateCase[1], $gateCase[2]
    $env:RES_REPO, $env:RES_SERVER_WIN, $env:RES_SERVER_LINUX, $env:RES_DOCKER, $env:RES_CLIENT = $gateCase[3..7]
    $env:WEBUI_STAGE = '0'
    $env:WEBUI_REQUIRED = 'false'
    $env:GITHUB_STEP_SUMMARY = $gateSummary
    $null = & pwsh -NoProfile -File $gateFile
    if ($LASTEXITCODE -ne $gateCase[8]) { throw "CI Gate case $($gateCase[0..7] -join ','): expected exit $($gateCase[8]), got $LASTEXITCODE" }
  }
  # webui_stage, webui_required, RUN_CLIENT, webui_passed -> expected exit code and message; the gate works out the requirement itself.
  foreach ($webCase in @(
      @('', 'false', 'true', 'true', 1, 'Invalid or missing webui_stage'),
      @('0', 'false', 'true', '', 0, 'CI Gate passed'),
      @('1', 'false', 'true', '', 0, 'CI Gate passed'),
      @('2', 'true', 'true', 'true', 0, 'CI Gate passed'),
      @('3a', 'true', 'true', 'true', 0, 'CI Gate passed'),
      @('2', 'true', 'true', '', 1, 'requires the WebUI test receipt'),
      @('2', 'true', 'true', 'false', 1, 'requires the WebUI test receipt'),
      @('3b', 'true', 'true', 'True ', 1, 'requires the WebUI test receipt'),
      @('2', 'false', 'true', 'true', 1, 'does not match webui_stage'),
      @('3b', '', 'true', 'true', 1, 'does not match webui_stage'),
      @('1', 'true', 'true', 'true', 1, 'does not match webui_stage'),
      @('2', 'false', 'false', '', 0, 'CI Gate passed'))) {
    $env:RUN_SERVER, $env:RUN_DOCKER, $env:RUN_CLIENT = 'false', 'false', $webCase[2]
    $env:RES_REPO, $env:RES_SERVER_WIN, $env:RES_SERVER_LINUX, $env:RES_DOCKER, $env:RES_CLIENT = 'success', 'skipped', 'skipped', 'skipped', 'success'
    $env:WEBUI_STAGE, $env:WEBUI_REQUIRED, $env:WEBUI_PASSED = $webCase[0], $webCase[1], $webCase[3]
    $env:GITHUB_STEP_SUMMARY = $gateSummary
    $webOut = (& pwsh -NoProfile -File $gateFile) -join ' '
    if ($LASTEXITCODE -ne $webCase[4] -or $webOut -notlike "*$($webCase[5])*") {
      throw "CI Gate webui case $($webCase[0..3] -join ','): expected exit $($webCase[4]) with '$($webCase[5])', got $LASTEXITCODE with '$webOut'"
    }
  }
  # The receipt must reach the gate: verify step -> client-windows output -> gate variable, and only the verify script may write it.
  $verify = Get-Content (Join-Path $PSScriptRoot 'verify.ps1') -Raw
  if ($ci -notmatch '(?ms)^  client-windows:.*?webui_passed: \$\{\{ steps\.verify\.outputs\.webui_passed \}\}.*?id: verify\r?\n.*?verify\.ps1 -Scope Client' -or
      $ci -notmatch 'WEBUI_PASSED: \$\{\{ needs\.client-windows\.outputs\.webui_passed \}\}' -or $ci -match 'webui_passed=' -or
      $verify -notmatch "(?s)webui-receipt\.mjs.*?were skipped, empty or partial.*?'webui_passed=true'") {
    throw 'Expected webui_passed to come only from verify.ps1, after webui-receipt.mjs accepted the browser test run'
  }
} finally {
  Remove-Item -LiteralPath $gateFile, $gateSummary -Force -ErrorAction SilentlyContinue
  foreach ($key in 'RUN_SERVER', 'RUN_DOCKER', 'RUN_CLIENT', 'RES_REPO', 'RES_SERVER_WIN', 'RES_SERVER_LINUX', 'RES_DOCKER', 'RES_CLIENT', 'WEBUI_STAGE', 'WEBUI_REQUIRED', 'WEBUI_PASSED', 'GITHUB_STEP_SUMMARY') {
    Remove-Item "Env:$key" -ErrorAction SilentlyContinue
  }
}

# Every job has a timeout, so a hung step cannot hold the single Windows runner (or the NAS) for 6 h.
$repoRoot = Join-Path $PSScriptRoot '../..'
foreach ($wf in 'ci.yml', 'nightly.yml', 'issue-check.yml', 'pr-auto-merge.yml') {
  $text = Get-Content (Join-Path $repoRoot ".github/workflows/$wf") -Raw
  $jobsText = ($text -split '(?m)^jobs:\r?$', 2)[1]
  foreach ($block in [regex]::Split($jobsText, '(?m)^(?=  [A-Za-z0-9_-]+:\r?$)') | Where-Object { $_ -match '^  [A-Za-z0-9_-]+:' }) {
    if ($block -notmatch '(?m)^    timeout-minutes: \d+\r?$') { throw "$wf job '$(($block -split ':')[0].Trim())' has no timeout-minutes" }
  }
}

# A client build reads files outside client/ (VERSION, compose files, server fixtures). Each must trigger the client
# lane, or a change to it merges green without the client tests that use it.
$clientFilter = [regex]::Match($ci, "(?ms)\`$runClient = 'false'.*?Test-AreaMatch '(?<p>[^']+)'").Groups['p'].Value
if (!$clientFilter) { throw 'Cannot find the client path filter in ci.yml' }
$clientDir = (Resolve-Path (Join-Path $repoRoot 'client')).Path
$rootFull = (Resolve-Path $repoRoot).Path
foreach ($proj in Get-ChildItem $clientDir -Recurse -Include '*.csproj', '*.props', '*.targets' -File) {
  $projText = Get-Content -LiteralPath $proj.FullName -Raw
  $refs = @([regex]::Matches($projText, '(?:Include="|\)|'')(?<r>(?:\.\.\\)+[^"'';*]+)') | ForEach-Object { $_.Groups['r'].Value })
  foreach ($ref in $refs) {
    $full = [IO.Path]::GetFullPath((Join-Path $proj.DirectoryName $ref))
    if ($full.StartsWith($clientDir, [StringComparison]::OrdinalIgnoreCase)) { continue }
    $rel = $full.Substring($rootFull.Length).TrimStart('\', '/') -replace '\\', '/'
    if ($rel -notmatch $clientFilter) { throw "$($proj.Name) uses $rel, which the client path filter in ci.yml does not cover" }
  }
}

$steps = $workflow -split '(?m)^        run: \|\r?\n'
if ($steps.Count -ne 2) { throw 'Expected a single PR reconciliation script' }
$run = [scriptblock]::Create($steps[1])
$original = @{}
foreach ($key in 'GH_REPO', 'PR_NUMBER', 'HEAD_SHA', 'GITHUB_OUTPUT') {
  $original[$key] = [Environment]::GetEnvironmentVariable($key)
}

# PR 7 is the PR under test (head abc, branch br7). PR 8 is a second open PR (head other, branch br8); $pr8 says how
# it looks: 'ready' is behind main with green CI, 'red' is behind main with failed CI and not told yet, 'synced' is
# merge-ready.
function gh {
  $global:LASTEXITCODE = 0
  $request = $args -join ' '
  $bot = '{"login":"github-actions[bot]","body":"<!-- printwork-behind-main -->\nbehind"}'
  $gateOk = '{"status":"completed","conclusion":"success"}'
  $gateRed = '{"status":"completed","conclusion":"failure"}'
  switch -Wildcard ($request) {
    'pr list *' { return '[{"number":8},{"number":7}]' }
    'pr view 7 *' {
      $trace.reads++
      if ($case -eq 'read-failed' -and $trace.reads -eq 2) { $global:LASTEXITCODE = 1; return }
      if ($case -eq 'read-failed-first' -and $trace.reads -eq 1) { $global:LASTEXITCODE = 1; return }
      $held = $case -in 'held','native-held','held-and-behind' -or ($case -in 'late-hold','late-hold-update' -and $trace.reads -eq 2)
      $pr = @{
        state = 'OPEN'
        baseRefName = 'main'
        headRefName = 'br7'
        headRefOid = 'abc'
        isDraft = ($case -eq 'draft')
        isCrossRepository = ($case -eq 'fork')
        labels = @()
      }
      if ($held) { $pr.labels = @(@{ name = 'hold' }) }
      if ($case -in 'native-held','native-armed' -and $trace.reads -eq 1) { $pr.autoMergeRequest = @{ enabled = $true } }
      if ($case -eq 'new-head' -and $trace.reads -eq 2) { $pr.headRefOid = 'def' }
      if ($case -eq 'missing-labels') { $pr.Remove('labels') }
      return $pr | ConvertTo-Json -Compress -Depth 5
    }
    'pr view 8 *' {
      return @{ state = 'OPEN'; baseRefName = 'main'; headRefName = 'br8'; headRefOid = 'other'; isDraft = $false; isCrossRepository = $false; labels = @() } |
        ConvertTo-Json -Compress -Depth 5
    }
    'api *compare/main...abc*' {
      if ($case -eq 'compare-failed') { $global:LASTEXITCODE = 1; return }
      $trace.compares7++
      if ($case -eq 'synced-before-update') { return $(if ($trace.compares7 -eq 1) { '3' } else { '0' }) }
      if ($case -in 'behind','behind-noted','behind-spoofed','behind-green','update-conflict','dispatch-failed','late-hold-update',
          'behind-pending','update-failed-noted','update-failed-old-head','already-synced') { return '3' }
      return '0'
    }
    'api *compare/main...other*' { return $(if ($pr8 -eq 'synced') { '0' } else { '2' }) }
    'api --paginate *issues/7/comments*' {
      if ($case -eq 'behind-noted') { return $bot }
      if ($case -eq 'behind-spoofed') { return '{"login":"someone","body":"<!-- printwork-behind-main -->"}' }
      if ($case -eq 'update-failed-noted') { return '{"login":"github-actions[bot]","body":"<!-- printwork-update-failed:abc -->\nfailed"}' }
      if ($case -eq 'update-failed-old-head') { return '{"login":"github-actions[bot]","body":"<!-- printwork-update-failed:old -->\nfailed"}' }
      return
    }
    'api --paginate *issues/8/comments*' { return }
    'pr comment * --body *printwork-behind-main*' {
      $trace.comments++
      return 'https://example.test/comment'
    }
    'pr comment 7 * --body *printwork-update-failed:abc -->*' {
      $trace.failNotes++
      return 'https://example.test/comment'
    }
    'pr comment 7 * --body *printwork-ci-start-failed:1111111111111111111111111111111111111111 -->*' {
      $trace.startNotes++
      return 'https://example.test/comment'
    }
    'api --paginate *pulls/7/files*' {
      if ($case -eq 'workflow') { return '{"filename":".github/workflows/ci.yml","previous_filename":null}' }
      if ($case -eq 'rename') { return '{"filename":"docs/ci.yml","previous_filename":".github/workflows/ci.yml"}' }
      if ($case -eq 'files-3000') { return @(1..3000 | ForEach-Object { "{`"filename`":`"docs/f$_.md`",`"previous_filename`":null}" }) }
      return '{"filename":"docs/a.md","previous_filename":null}'
    }
    'api --paginate *pulls/8/files*' { return '{"filename":"docs/b.md","previous_filename":null}' }
    'api *workflows/ci.yml/runs*head_sha=abc*' {
      if ($request -notmatch 'select\(\(\.event == "pull_request" and \.actor\.login != "github-actions\[bot\]" and \.conclusion != "action_required"\) or \(\.event == "workflow_dispatch" and \.actor\.login == "github-actions\[bot\]"\)\)') {
        throw 'CI gate must only count PR runs people started and runs this workflow dispatched'
      }
      if ($case -eq 'no-ci') { return '{"id":null,"run_attempt":null,"status":null}' }
      if ($case -in 'pending','behind-pending','gate-not-created','notify-running') { return '{"id":12,"run_attempt":2,"status":"in_progress","event":"pull_request"}' }
      if ($case -in 'dispatched','status-failed','dispatch-on-push') { return '{"id":12,"run_attempt":2,"status":"completed","event":"workflow_dispatch","html_url":"https://example.test/run/12"}' }
      return '{"id":12,"run_attempt":2,"status":"completed","event":"pull_request"}'
    }
    'api *workflows/ci.yml/runs*head_sha=other*' { return '{"id":13,"run_attempt":1,"status":"completed"}' }
    'api *runs/12/attempts/2/jobs*' {
      if ($request -notmatch 'select\(\.name == "CI Gate"\)') { throw 'CI gate must read the CI Gate job' }
      if ($case -in 'pending','behind-pending') { return '{"status":"in_progress","conclusion":null}' }
      if ($case -in 'gate-not-created','no-gate-job') { return '{"status":null,"conclusion":null}' }
      if ($case -in 'gate-failed','behind','behind-noted','behind-spoofed') { return $gateRed }
      return $gateOk
    }
    'api *runs/13/attempts/1/jobs*' { return $(if ($pr8 -eq 'red') { $gateRed } else { $gateOk }) }
    'api repos/*/commits/abc *' {
      if ($request -notmatch '\.author\.login == "github-actions\[bot\]" and \.commit\.verification\.verified') { throw 'Status must need a bot-made commit' }
      return $(if ($case -eq 'dispatch-on-push') { 'false' } else { 'true' })
    }
    'api -X POST *statuses/abc *' {
      if ($request -notmatch '-f state=success -f context=CI Gate -f target_url=https://example\.test/run/12 ') {
        throw "CI Gate status must name the dispatched run: $request"
      }
      if ($case -eq 'status-failed') { $global:LASTEXITCODE = 1; return }
      $trace.statuses++
      return
    }
    'api -X POST *merges*' {
      if ($request -notmatch 'base=(br\d) -f head=main ') { throw "Branch update must merge main into the PR branch: $request" }
      $branch = $Matches[1]
      if ($case -in 'update-conflict','update-failed-noted','update-failed-old-head' -and $branch -eq 'br7') { $global:LASTEXITCODE = 1; return }
      if ($case -eq 'already-synced' -and $branch -eq 'br7') { return }
      $trace.updated += $branch
      return ('1' * 40)
    }
    'workflow run ci.yml *' {
      if ($case -eq 'dispatch-failed') { $global:LASTEXITCODE = 1; return }
      $trace.dispatched += ($request -replace '^.*--ref ', '')
      return
    }
    'pr merge 7 *' {
      if ($args -contains '--disable-auto') { $trace.disabled++; return }
      if ($request -notmatch '--squash --match-head-commit abc' -or $args -contains '--auto') {
        throw 'Merge must bind to the tested SHA without arming native auto-merge'
      }
      $trace.merges++
      return 'merged'
    }
    'pr merge 8 *' {
      if ($args -contains '--disable-auto') { $trace.disabled++; return }
      $trace.merges++
      return 'merged'
    }
    default { throw "Unexpected gh invocation: $request" }
  }
}

# Case name -> expected outcome. Unless a case says otherwise PR 8 is behind main with green CI, so it is the branch
# a run updates when PR 7 needs nothing. 'updated' lists the branches main was merged into, in order.
$expected = [ordered]@{
  'held'              = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'native-held'       = @{ merges = 0; disabled = 1; comments = 0; failed = $false; updated = 'br8' }
  'native-armed'      = @{ merges = 1; disabled = 1; comments = 0; failed = $false; updated = 'br8' }
  'late-hold'         = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'draft'             = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'fork'              = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'workflow'          = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'rename'            = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'files-3000'        = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'pending'           = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = '' }
  'gate-not-created'  = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = '' }
  'notify-running'    = @{ merges = 1; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'gate-failed'       = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'no-gate-job'       = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'no-ci'             = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'new-head'          = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'missing-labels'    = @{ merges = 0; disabled = 0; comments = 0; failed = $true; updated = 'br8' }
  'read-failed'       = @{ merges = 0; disabled = 0; comments = 0; failed = $true; updated = 'br8' }
  'read-failed-first' = @{ merges = 0; disabled = 0; comments = 1; failed = $true; updated = ''; pr8 = 'red' }
  'behind'            = @{ merges = 0; disabled = 0; comments = 1; failed = $false; updated = 'br8' }
  'behind-noted'      = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'behind-spoofed'    = @{ merges = 0; disabled = 0; comments = 1; failed = $false; updated = 'br8' }
  'compare-failed'    = @{ merges = 0; disabled = 0; comments = 0; failed = $true; updated = 'br8' }
  'held-and-behind'   = @{ merges = 0; disabled = 0; comments = 1; failed = $false; updated = ''; pr8 = 'red' }
  'released'          = @{ merges = 1; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'released-notifies' = @{ merges = 1; disabled = 0; comments = 1; failed = $false; updated = ''; pr8 = 'red' }
  'sweep-synced'      = @{ merges = 1; disabled = 0; comments = 0; failed = $false; updated = ''; pr8 = 'synced' }
  'behind-green'      = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br7' }
  'late-hold-update'  = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'update-conflict'   = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8'; failNotes = 1 }
  'update-failed-noted' = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'update-failed-old-head' = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8'; failNotes = 1 }
  'already-synced'    = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = '' }
  'synced-before-update' = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'behind-pending'    = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'dispatch-failed'   = @{ merges = 0; disabled = 0; comments = 0; failed = $true; updated = 'br7'; startNotes = 1 }
  'dispatched'        = @{ merges = 1; disabled = 0; comments = 0; failed = $false; updated = 'br8'; statuses = 1 }
  'dispatch-on-push'  = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'status-failed'     = @{ merges = 0; disabled = 0; comments = 0; failed = $true; updated = 'br8' }
}

try {
  $env:GH_REPO = 'test/printwork'
  foreach ($case in $expected.Keys) {
    $want = $expected[$case]
    $pr8 = if ($want.ContainsKey('pr8')) { $want.pr8 } else { 'ready' }
    $trace = @{ statuses = 0; merges = 0; disabled = 0; reads = 0; comments = 0; failNotes = 0; startNotes = 0; compares7 = 0; updated = @(); dispatched = @() }
    $failed = $false
    # The merged output starts the card-merge job: it names the merged PR and is absent when nothing merged.
    $env:GITHUB_OUTPUT = Join-Path ([IO.Path]::GetTempPath()) "pr-auto-merge-output-$PID.txt"
    [IO.File]::WriteAllText($env:GITHUB_OUTPUT, '')
    try { & $run 6>$null 3>$null } catch {
      if ($_.Exception.Message -notmatch '^(Cannot (read PR|verify labels|compare PR|post the CI Gate status)|Updated PR #\d+ to)') { throw }
      $failed = $true
    }
    $wantNotes = if ($want.ContainsKey('failNotes')) { $want.failNotes } else { 0 }
    $wantStatuses = if ($want.ContainsKey('statuses')) { $want.statuses } else { 0 }
    $wantStart = if ($want.ContainsKey('startNotes')) { $want.startNotes } else { 0 }
    $updated = $trace.updated -join ','
    $dispatchOk = ($trace.dispatched -join ',') -eq $(if ($case -eq 'dispatch-failed') { '' } else { $updated })
    if ($trace.merges -ne $want.merges -or $trace.disabled -ne $want.disabled -or $trace.comments -ne $want.comments -or
        $failed -ne $want.failed -or ($want.merges -and $trace.reads -ne 2) -or $updated -ne $want.updated -or
        $trace.failNotes -ne $wantNotes -or $trace.startNotes -ne $wantStart -or $trace.statuses -ne $wantStatuses -or !$dispatchOk -or
        ([IO.File]::ReadAllText($env:GITHUB_OUTPUT).Trim() -ne $(if ($want.merges) { 'merged=7' } else { '' }))) {
      throw "Unexpected merge decision for $case ($($trace | ConvertTo-Json -Compress))"
    }
  }
} finally {
  if ($env:GITHUB_OUTPUT -and (Test-Path -LiteralPath $env:GITHUB_OUTPUT)) { Remove-Item -LiteralPath $env:GITHUB_OUTPUT -Force }
  foreach ($key in $original.Keys) { [Environment]::SetEnvironmentVariable($key, $original[$key]) }
}
Write-Host "PASS PR hold, CI merge and branch update policy ($($expected.Count) cases)"
