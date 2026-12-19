# Exercise the workflow with an in-memory gh stub. No checkout, token or network is required.
$ErrorActionPreference = 'Stop'
$workflow = Get-Content (Join-Path $PSScriptRoot '../../.github/workflows/pr-auto-merge.yml') -Raw
if ($workflow -notmatch '(?m)^    types: \[labeled, unlabeled, ready_for_review, auto_merge_enabled\]' -or
    $workflow -notmatch "github.event.label.name == 'hold'" -or $workflow -notmatch 'workflow_run:' -or
    $workflow -notmatch '(?m)^  push:\r?\n    branches: \[main\]' -or $workflow -match '(?m)^\s*schedule:' -or
    $workflow -match '(?i)\bStart-Sleep\b|gh run watch|--watch') {
  throw 'Expected label, CI completion and main push triggers without polling'
}
$steps = $workflow -split '(?m)^        run: \|\r?\n'
if ($steps.Count -ne 2) { throw 'Expected a single PR reconciliation script' }
$run = [scriptblock]::Create($steps[1])
$original = @{}
foreach ($key in 'GH_REPO', 'PR_NUMBER', 'HEAD_SHA') {
  $original[$key] = [Environment]::GetEnvironmentVariable($key)
}

# PR 7 is the PR under test (head abc). PR 8 is a second open PR that is always behind main (head other).
function gh {
  $global:LASTEXITCODE = 0
  $request = $args -join ' '
  switch -Wildcard ($request) {
    'pr list *' { return '[{"number":7,"headRefOid":"abc"},{"number":8,"headRefOid":"other"}]' }
    'pr view 7 *' {
      $trace.reads++
      if ($case -eq 'read-failed' -and $trace.reads -eq 2) { $global:LASTEXITCODE = 1; return }
      $held = $case -in 'held','native-held','ci-held','push-held' -or ($case -eq 'late-hold' -and $trace.reads -eq 2)
      $pr = @{
        state = 'OPEN'
        baseRefName = 'main'
        headRefOid = 'abc'
        isDraft = ($case -eq 'draft')
        isCrossRepository = ($case -eq 'fork')
        labels = @()
      }
      if ($held) { $pr.labels = @(@{ name = 'hold' }) }
      if ($case -eq 'native-held') { $pr.autoMergeRequest = @{ enabled = $true } }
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
      if ($case -in 'behind','behind-noted') { return '3' }
      return '0'
    }
    'api *compare/main...other*' { return '2' }
    'api --paginate *issues/7/comments*' {
      if ($case -eq 'behind-noted') { return '99' }
      return
    }
    'api --paginate *issues/8/comments*' { return }
    'pr comment * --body *printwork-behind-main*' {
      $trace.comments++
      return 'https://example.test/comment'
    }
    'api --paginate *pulls/7/files*' {
      if ($case -eq 'workflow') { return '.github/workflows/ci.yml' }
      return
    }
    'api *workflows/ci.yml/runs*head_sha=abc*' {
      if ($case -eq 'pending') { return '{"status":"in_progress"}' }
      return '{"status":"completed","conclusion":"success","run_attempt":2,"id":12}'
    }
    'api *runs/12/attempts/2/jobs*' {
      if ($case -eq 'gate-failed') { return '0' }
      return '1'
    }
    'pr merge 7 *' {
      if ($args -contains '--disable-auto') { $trace.disabled++; return }
      if ($request -notmatch '--squash --match-head-commit abc' -or $args -contains '--auto') {
        throw 'Merge must bind to the tested SHA without arming native auto-merge'
      }
      $trace.merges++
      return 'merged'
    }
    default { throw "Unexpected gh invocation: $request" }
  }
}

# Case name -> expected outcome. Cases with a ci- prefix run as a CI completion event, with a push- prefix as a push to main.
$expected = [ordered]@{
  'held'           = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'native-held'    = @{ merges = 0; disabled = 1; comments = 0; failed = $false }
  'ci-held'        = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'late-hold'      = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'draft'          = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'fork'           = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'workflow'       = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'pending'        = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'gate-failed'    = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'new-head'       = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'missing-labels' = @{ merges = 0; disabled = 0; comments = 0; failed = $true }
  'read-failed'    = @{ merges = 0; disabled = 0; comments = 0; failed = $true }
  'behind'         = @{ merges = 0; disabled = 0; comments = 1; failed = $false }
  'behind-noted'   = @{ merges = 0; disabled = 0; comments = 0; failed = $false }
  'compare-failed' = @{ merges = 0; disabled = 0; comments = 0; failed = $true }
  'released'       = @{ merges = 1; disabled = 0; comments = 1; failed = $false }
  'ci-passed'      = @{ merges = 1; disabled = 0; comments = 1; failed = $false }
  'push-merge'     = @{ merges = 1; disabled = 0; comments = 1; failed = $false }
  'push-held'      = @{ merges = 0; disabled = 0; comments = 1; failed = $false }
}

try {
  $env:GH_REPO = 'test/printwork'
  foreach ($case in $expected.Keys) {
    $env:PR_NUMBER = if ($case -like 'ci-*' -or $case -like 'push-*') { '' } else { '7' }
    $env:HEAD_SHA = if ($case -like 'push-*') { '' } else { 'abc' }
    $trace = @{ merges = 0; disabled = 0; reads = 0; comments = 0 }
    $failed = $false
    try { & $run 6>$null 3>$null } catch {
      if ($_.Exception.Message -notmatch '^Cannot (read PR|verify labels|compare PR)') { throw }
      $failed = $true
    }
    $want = $expected[$case]
    if ($trace.merges -ne $want.merges -or $trace.disabled -ne $want.disabled -or $trace.comments -ne $want.comments -or
        $failed -ne $want.failed -or ($want.merges -and $trace.reads -ne 2)) {
      throw "Unexpected merge decision for $case ($($trace | ConvertTo-Json -Compress))"
    }
  }
} finally {
  foreach ($key in $original.Keys) { [Environment]::SetEnvironmentVariable($key, $original[$key]) }
}
Write-Host "PASS PR hold and CI merge policy ($($expected.Count) cases)"
