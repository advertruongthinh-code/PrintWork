# Exercise the workflow with an in-memory gh stub. No checkout, token or network is required.
$ErrorActionPreference = 'Stop'
$workflow = Get-Content (Join-Path $PSScriptRoot '../../.github/workflows/pr-auto-merge.yml') -Raw
if ($workflow -notmatch '(?m)^    types: \[labeled, unlabeled, ready_for_review, auto_merge_enabled\]' -or
    $workflow -notmatch "github.event.label.name == 'hold'" -or $workflow -notmatch 'workflow_run:' -or
    $workflow -notmatch '(?m)^  push:\r?\n    branches: \[main\]' -or $workflow -match '(?m)^\s*schedule:' -or
    $workflow -notmatch '(?m)^  group: pr-auto-merge\r?$' -or
    $workflow -match '(?i)\bStart-Sleep\b|gh run watch|--watch') {
  throw 'Expected label, CI completion and main push triggers in one serial group without polling'
}
# A branch update pushes with GITHUB_TOKEN, which starts no CI, so the workflow dispatches CI and must accept that run.
if ($workflow -notmatch '(?m)^  actions: write\r?$' -or
    # A failed or cancelled dispatched run must also start a pass, or the update queue stalls behind it.
    $workflow -notmatch "\|\|\s+github.event.workflow_run.event == 'workflow_dispatch'\)\)" -or
    $workflow -cmatch '--force|--rebase|pr update-branch|/update-branch') {
  throw 'Expected a merge-only branch update that re-runs CI by workflow_dispatch'
}
# A CI run dispatched with GITHUB_TOKEN raises no workflow_run event, so CI hands its end back by dispatching this
# workflow, on every outcome.
$ci = Get-Content (Join-Path $PSScriptRoot '../../.github/workflows/ci.yml') -Raw
if ($workflow -notmatch '(?m)^  workflow_dispatch:' -or $workflow -notmatch "github.event_name == 'workflow_dispatch'" -or
    $ci -notmatch "(?ms)^  notify-auto-merge:.*?if: always\(\) && github.event_name == 'workflow_dispatch' && github.triggering_actor == 'github-actions\[bot\]'.*?gh workflow run pr-auto-merge\.yml") {
  throw 'Expected PrintWork CI to dispatch PR Auto-Merge when a run it dispatched ends'
}
$steps = $workflow -split '(?m)^        run: \|\r?\n'
if ($steps.Count -ne 2) { throw 'Expected a single PR reconciliation script' }
$run = [scriptblock]::Create($steps[1])
$original = @{}
foreach ($key in 'GH_REPO', 'PR_NUMBER', 'HEAD_SHA') {
  $original[$key] = [Environment]::GetEnvironmentVariable($key)
}

# PR 7 is the PR under test (head abc, branch br7). PR 8 is a second open PR (head other, branch br8); $pr8 says how
# it looks: 'ready' is behind main with green CI, 'red' is behind main with failed CI and not told yet, 'synced' is
# merge-ready.
function gh {
  $global:LASTEXITCODE = 0
  $request = $args -join ' '
  $bot = '{"login":"github-actions[bot]","body":"<!-- printwork-behind-main -->\nbehind"}'
  $ok = '{"status":"completed","conclusion":"success","run_attempt":2,"id":12}'
  $red = '{"status":"completed","conclusion":"failure","run_attempt":1,"id":14}'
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
      if ($case -in 'behind','behind-noted','behind-spoofed','behind-green','update-conflict','dispatch-failed','late-hold-update','behind-pending','update-failed-noted') { return '3' }
      return '0'
    }
    'api *compare/main...other*' { return $(if ($pr8 -eq 'synced') { '0' } else { '2' }) }
    'api --paginate *issues/7/comments*' {
      if ($case -eq 'behind-noted') { return $bot }
      if ($case -eq 'behind-spoofed') { return '{"login":"someone","body":"<!-- printwork-behind-main -->"}' }
      if ($case -eq 'update-failed-noted') { return '{"login":"github-actions[bot]","body":"<!-- printwork-update-failed -->\nfailed"}' }
      return
    }
    'api --paginate *issues/8/comments*' { return }
    'pr comment * --body *printwork-behind-main*' {
      $trace.comments++
      return 'https://example.test/comment'
    }
    'pr comment 7 * --body *printwork-update-failed*' {
      $trace.failNotes++
      return 'https://example.test/comment'
    }
    'api --paginate *pulls/7/files*' {
      if ($case -eq 'workflow') { return '{"filename":".github/workflows/ci.yml","previous_filename":null}' }
      if ($case -eq 'rename') { return '{"filename":"docs/ci.yml","previous_filename":".github/workflows/ci.yml"}' }
      return '{"filename":"docs/a.md","previous_filename":null}'
    }
    'api --paginate *pulls/8/files*' { return '{"filename":"docs/b.md","previous_filename":null}' }
    'api *workflows/ci.yml/runs*head_sha=abc*' {
      if ($request -notmatch 'select\(\(\.event == "pull_request" or \(\.event == "workflow_dispatch" and \.triggering_actor\.login == "github-actions\[bot\]"\)\) and \.conclusion != "action_required"\)') {
        throw 'CI gate must only count PR runs and runs this workflow dispatched, skipping runs that never started'
      }
      if ($case -in 'pending','behind-pending') { return '{"status":"in_progress","id":12}' }
      if ($case -in 'behind','behind-noted','behind-spoofed') { return $red }
      if ($case -eq 'no-ci') { return '{"id":null,"status":null,"conclusion":null,"run_attempt":null}' }
      return $ok
    }
    'api *workflows/ci.yml/runs*head_sha=other*' {
      if ($pr8 -eq 'red') { return $red }
      return '{"status":"completed","conclusion":"success","run_attempt":1,"id":13}'
    }
    'api *runs/12/attempts/2/jobs*' {
      if ($case -eq 'gate-failed') { return '0' }
      return '1'
    }
    'api *runs/13/attempts/1/jobs*' { return '1' }
    'api -X POST *merges*' {
      if ($request -notmatch 'base=(br\d) -f head=main ') { throw "Branch update must merge main into the PR branch: $request" }
      $branch = $Matches[1]
      if ($case -in 'update-conflict','update-failed-noted' -and $branch -eq 'br7') { $global:LASTEXITCODE = 1; return }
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
  'pending'           = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = '' }
  'gate-failed'       = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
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
  'synced-before-update' = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'behind-pending'    = @{ merges = 0; disabled = 0; comments = 0; failed = $false; updated = 'br8' }
  'dispatch-failed'   = @{ merges = 0; disabled = 0; comments = 0; failed = $true; updated = 'br7'; failNotes = 1 }
}

try {
  $env:GH_REPO = 'test/printwork'
  foreach ($case in $expected.Keys) {
    $want = $expected[$case]
    $pr8 = if ($want.ContainsKey('pr8')) { $want.pr8 } else { 'ready' }
    $trace = @{ merges = 0; disabled = 0; reads = 0; comments = 0; failNotes = 0; compares7 = 0; updated = @(); dispatched = @() }
    $failed = $false
    try { & $run 6>$null 3>$null } catch {
      if ($_.Exception.Message -notmatch '^(Cannot (read PR|verify labels|compare PR)|Updated PR #\d+ to)') { throw }
      $failed = $true
    }
    $wantNotes = if ($want.ContainsKey('failNotes')) { $want.failNotes } else { 0 }
    $updated = $trace.updated -join ','
    $dispatchOk = ($trace.dispatched -join ',') -eq $(if ($case -eq 'dispatch-failed') { '' } else { $updated })
    if ($trace.merges -ne $want.merges -or $trace.disabled -ne $want.disabled -or $trace.comments -ne $want.comments -or
        $failed -ne $want.failed -or ($want.merges -and $trace.reads -ne 2) -or $updated -ne $want.updated -or
        $trace.failNotes -ne $wantNotes -or !$dispatchOk) {
      throw "Unexpected merge decision for $case ($($trace | ConvertTo-Json -Compress))"
    }
  }
} finally {
  foreach ($key in $original.Keys) { [Environment]::SetEnvironmentVariable($key, $original[$key]) }
}
Write-Host "PASS PR hold, CI merge and branch update policy ($($expected.Count) cases)"
