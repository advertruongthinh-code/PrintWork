# Exercise the workflow with an in-memory gh stub. No checkout, token or network is required.
$ErrorActionPreference = 'Stop'
$workflow = Get-Content (Join-Path $PSScriptRoot '../../.github/workflows/pr-auto-merge.yml') -Raw
if ($workflow -notmatch '(?m)^    types: \[labeled, unlabeled, ready_for_review, auto_merge_enabled\]' -or
    $workflow -notmatch "github.event.label.name == 'hold'" -or $workflow -notmatch 'workflow_run:') {
  throw 'Expected label transitions and CI completion triggers'
}
$steps = $workflow -split '(?m)^        run: \|\r?\n'
if ($steps.Count -ne 2) { throw 'Expected a single PR reconciliation script' }
$run = [scriptblock]::Create($steps[1])
$original = @{}
foreach ($key in 'GH_REPO', 'PR_NUMBER', 'HEAD_SHA') {
  $original[$key] = [Environment]::GetEnvironmentVariable($key)
}

function gh {
  $global:LASTEXITCODE = 0
  $request = $args -join ' '
  switch -Wildcard ($request) {
    'pr list *' { return '[{"number":7,"headRefOid":"abc"},{"number":8,"headRefOid":"other"}]' }
    'pr view 7 *' {
      $trace.reads++
      if ($case -eq 'read-failed' -and $trace.reads -eq 2) { $global:LASTEXITCODE = 1; return }
      $held = $case -in 'held','native-held','ci-held' -or ($case -eq 'late-hold' -and $trace.reads -eq 2)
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
      return
    }
    default { throw "Unexpected gh invocation: $request" }
  }
}

try {
  $env:GH_REPO = 'test/printwork'
  $env:HEAD_SHA = 'abc'
  foreach ($case in 'held','native-held','ci-held','late-hold','draft','fork','workflow','pending',
                     'gate-failed','new-head','missing-labels','read-failed','released','ci-passed') {
    $env:PR_NUMBER = if ($case -like 'ci-*') { '' } else { '7' }
    $trace = @{ merges = 0; disabled = 0; reads = 0 }
    $failed = $false
    try { & $run 6>$null } catch {
      if ($_.Exception.Message -notmatch '^Cannot (read PR|verify labels)') { throw }
      $failed = $true
    }
    $expectMerge = $case -in 'released','ci-passed'
    if ($trace.merges -ne [int]$expectMerge -or $trace.disabled -ne [int]($case -eq 'native-held') -or
        $failed -ne ($case -in 'missing-labels','read-failed') -or ($expectMerge -and $trace.reads -ne 2)) {
      throw "Unexpected merge decision for $case ($($trace | ConvertTo-Json -Compress))"
    }
  }
} finally {
  foreach ($key in $original.Keys) { [Environment]::SetEnvironmentVariable($key, $original[$key]) }
}
Write-Host 'PASS PR hold and CI merge policy (14 cases)'
