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
$steps = $workflow -split '(?m)^        run: \|\r?\n'
if ($steps.Count -ne 2) { throw 'Expected a single PR reconciliation script' }
$run = [scriptblock]::Create($steps[1])
$original = @{}
foreach ($key in 'GH_REPO', 'PR_NUMBER', 'HEAD_SHA') {
  $original[$key] = [Environment]::GetEnvironmentVariable($key)
}

# PR 7 is the PR under test (head abc). PR 8 is a second open PR (head other); $pr8 says how it looks:
# 'behind-noted' is behind main and already told, 'behind' is behind main and not told yet, 'synced' is merge-ready.
function gh {
  $global:LASTEXITCODE = 0
  $request = $args -join ' '
  $bot = '{"login":"github-actions[bot]","body":"<!-- printwork-behind-main -->\nbehind"}'
  switch -Wildcard ($request) {
    'pr list *' { return '[{"number":8},{"number":7}]' }
    'pr view 7 *' {
      $trace.reads++
      if ($case -eq 'read-failed' -and $trace.reads -eq 2) { $global:LASTEXITCODE = 1; return }
      if ($case -eq 'read-failed-first' -and $trace.reads -eq 1) { $global:LASTEXITCODE = 1; return }
      $held = $case -in 'held','native-held','held-and-behind' -or ($case -eq 'late-hold' -and $trace.reads -eq 2)
      $pr = @{
        state = 'OPEN'
        baseRefName = 'main'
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
      return @{ state = 'OPEN'; baseRefName = 'main'; headRefOid = 'other'; isDraft = $false; isCrossRepository = $false; labels = @() } |
        ConvertTo-Json -Compress -Depth 5
    }
    'api *compare/main...abc*' {
      if ($case -eq 'compare-failed') { $global:LASTEXITCODE = 1; return }
      if ($case -in 'behind','behind-noted','behind-spoofed') { return '3' }
      return '0'
    }
    'api *compare/main...other*' { return $(if ($pr8 -eq 'synced') { '0' } else { '2' }) }
    'api --paginate *issues/7/comments*' {
      if ($case -eq 'behind-noted') { return $bot }
      if ($case -eq 'behind-spoofed') { return '{"login":"someone","body":"<!-- printwork-behind-main -->"}' }
      return
    }
    'api --paginate *issues/8/comments*' {
      if ($pr8 -eq 'behind-noted') { return $bot }
      return
    }
    'pr comment * --body *printwork-behind-main*' {
      $trace.comments++
      return 'https://example.test/comment'
    }
    'api --paginate *pulls/7/files*' {
      if ($case -eq 'workflow') { return '{"filename":".github/workflows/ci.yml","previous_filename":null}' }
      if ($case -eq 'rename') { return '{"filename":"docs/ci.yml","previous_filename":".github/workflows/ci.yml"}' }
      return '{"filename":"docs/a.md","previous_filename":null}'
    }
    'api --paginate *pulls/8/files*' { return '{"filename":"docs/b.md","previous_filename":null}' }
    'api *workflows/ci.yml/runs*head_sha=abc*' {
      if ($case -eq 'pending') { return '{"status":"in_progress"}' }
      return '{"status":"completed","conclusion":"success","run_attempt":2,"id":12}'
    }
    'api *workflows/ci.yml/runs*head_sha=other*' { return '{"status":"completed","conclusion":"success","run_attempt":1,"id":13}' }
    'api *runs/12/attempts/2/jobs*' {
      if ($case -eq 'gate-failed') { return '0' }
      return '1'
    }
    'api *runs/13/attempts/1/jobs*' { return '1' }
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

# Case name -> expected outcome. Unless a case says otherwise PR 8 is behind main and already told.
$expected = [ordered]@{
  'held'              = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'native-held'       = @{ merges = 0; disabled = 1; comments = 0; failed = $false }
  'native-armed'      = @{ merges = 1; disabled = 1; comments = 0; failed = $false }
  'late-hold'         = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'draft'             = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'fork'              = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'workflow'          = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'rename'            = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'pending'           = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'gate-failed'       = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'new-head'          = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'missing-labels'    = @{ merges = 0; disabled = 0; comments = 0; failed = $true }
  'read-failed'       = @{ merges = 0; disabled = 0; comments = 0; failed = $true }
  'read-failed-first' = @{ merges = 0; disabled = 0; comments = 1; failed = $true; pr8 = 'behind' }
  'behind'            = @{ merges = 0; disabled = 0; comments = 1; failed = $false }
  'behind-noted'      = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'behind-spoofed'    = @{ merges = 0; disabled = 0; comments = 1; failed = $false }
  'compare-failed'    = @{ merges = 0; disabled = 0; comments = 0; failed = $true }
  'held-and-behind'   = @{ merges = 0; disabled = 0; comments = 1; failed = $false; pr8 = 'behind' }
  'released'          = @{ merges = 1; disabled = 0; comments = 0; failed = $false }
  'released-notifies' = @{ merges = 1; disabled = 0; comments = 1; failed = $false; pr8 = 'behind' }
  'sweep-synced'      = @{ merges = 1; disabled = 0; comments = 0; failed = $false; pr8 = 'synced' }
}

try {
  $env:GH_REPO = 'test/printwork'
  foreach ($case in $expected.Keys) {
    $want = $expected[$case]
    $pr8 = if ($want.ContainsKey('pr8')) { $want.pr8 } else { 'behind-noted' }
    $trace = @{ merges = 0; disabled = 0; reads = 0; comments = 0 }
    $failed = $false
    try { & $run 6>$null 3>$null } catch {
      if ($_.Exception.Message -notmatch '^Cannot (read PR|verify labels|compare PR)') { throw }
      $failed = $true
    }
    if ($trace.merges -ne $want.merges -or $trace.disabled -ne $want.disabled -or $trace.comments -ne $want.comments -or
        $failed -ne $want.failed -or ($want.merges -and $trace.reads -ne 2)) {
      throw "Unexpected merge decision for $case ($($trace | ConvertTo-Json -Compress))"
    }
  }
} finally {
  foreach ($key in $original.Keys) { [Environment]::SetEnvironmentVariable($key, $original[$key]) }
}
Write-Host "PASS PR hold and CI merge policy ($($expected.Count) cases)"
