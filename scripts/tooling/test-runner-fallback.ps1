# Exercise runner-fallback.yml and the nightly reset with an in-memory gh stub. No token or network is required.
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '../..'
$fallback = Get-Content (Join-Path $root '.github/workflows/runner-fallback.yml') -Raw
$nightly = Get-Content (Join-Path $root '.github/workflows/nightly.yml') -Raw
if ($fallback -notmatch 'workflows: \["PrintWork CI", "PR Auto-Merge", "Issue Checklist Check"\]' -or
    $fallback -match '(?i)gh run watch|--watch|(?m)^\s*schedule:' -or $fallback -notmatch 'for \(\$i = 0; \$i -lt 18; \$i\+\+\)' -or
    $fallback -notmatch "\(github\.event\.workflow_run\.conclusion == 'cancelled' && github\.event\.workflow_run\.name == 'PrintWork CI'\)") {
  throw 'Expected runner-fallback to follow every hosted-first workflow, wait at most 3 minutes and react to cancelled CI runs only'
}
# 'exit 0' would end this test process; inside the script block 'return' ends only the step.
$fallbackRun = [scriptblock]::Create(((($fallback -split '(?m)^        run: \|\r?\n')[1]) -replace '\bexit 0\b', 'return'))
$resetScript = [regex]::Match($nightly, '(?ms)^  reset-runner-mode:.*?^        run: \|\r?\n(?<s>.*?)(?=^\r?\n?  \S|\z)').Groups['s'].Value
if (!$resetScript) { throw 'Cannot find the reset-runner-mode script in nightly.yml' }
$resetRun = [scriptblock]::Create(($resetScript -replace '\bexit 0\b', 'return'))

function gh {
  $global:LASTEXITCODE = 0
  $request = $args -join ' '
  switch -Wildcard ($request) {
    'api --paginate *actions/runs/55/attempts/*/jobs*' {
      if ($request -match [regex]::Escape('((.labels // []) | index("self-hosted")) != null')) {
        if ($request -notmatch [regex]::Escape('select((.conclusion == "failure" or .conclusion == "cancelled") and')) {
          throw 'Only failed or cancelled jobs on a local runner may count as a lost runner'
        }
        if ($case -eq 'lost-shutdown') { return '905' }
        if ($case -like 'lost-*' -or $case -eq 'refused-and-lost') { return '903' }
        if ($case -eq 'red-local') { return '904' }
        return
      }
      if ($request -notmatch [regex]::Escape('select(.conclusion == "failure" and (.runner_name // "") == "" and ((.steps // []) | length) == 0)')) {
        throw 'Only failed jobs that never got a runner or a step may count as refused'
      }
      if ($case -eq 'red-tests' -or $case -like 'lost-*' -or $case -eq 'red-local') { return }
      if ($case -eq 'refused-and-lost') { return '901' }
      return @('901', '902')
    }
    'api *check-runs/903/annotations*' { return 'The self-hosted runner: ds918-nightly lost communication with the server. Verify the machine is running and has a healthy network connection.' }
    'api *check-runs/904/annotations*' { return 'Process completed with exit code 1.' }
    'api *check-runs/905/annotations*' { return 'The runner has received a shutdown signal. This can happen when the runner service is stopped.' }
    'api repos/test/printwork/actions/runs/55 --jq*' {
      return '{"status":"completed","name":"PrintWork CI","event":"pull_request","head_branch":"fix/x y","workflow_id":77}'
    }
    'api repos/test/printwork/actions/workflows/77/runs?branch=fix%2Fx%20y&per_page=1 --jq*' {
      return $(if ($case -eq 'lost-superseded') { '56' } else { '55' })
    }
    'api *check-runs/90?/annotations*' {
      if ($case -eq 'other-refusal' -or ($case -eq 'mixed' -and $request -match 'check-runs/902/')) { return 'The hosted runner lost communication with the server.' }
      return 'The job was not started because recent account payments have failed or your spending limit needs to be increased.'
    }
    'variable set *' {
      if ($env:GH_TOKEN -ne 'mode-token') { throw 'Repo variables must be written with PRINTWORK_RUNNER_MODE_TOKEN' }
      $trace.vars += "$($args[2])=$($args[6])"
      return
    }
    'run rerun 55 *--failed*' {
      if ($env:GH_TOKEN -ne 'mode-token') { throw 'Re-runs must use the token so they raise workflow_run events' }
      $trace.reruns++
      return
    }
    default { throw "Unexpected gh invocation: $request" }
  }
}

$month = (Get-Date).ToUniversalTime().ToString('yyyy-MM')
$cases = [ordered]@{
  'refused'       = @{ token = 'mode-token'; attempt = '1'; vars = "RUNNER_MODE_SINCE=$month,RUNNER_MODE=local"; reruns = 1 }
  'red-tests'     = @{ token = 'mode-token'; attempt = '1'; vars = ''; reruns = 0 }
  'other-refusal' = @{ token = 'mode-token'; attempt = '1'; vars = ''; reruns = 0 }
  'no-token'      = @{ token = ''; attempt = '1'; vars = ''; reruns = 0 }
  'third-attempt' = @{ token = 'mode-token'; attempt = '3'; vars = "RUNNER_MODE_SINCE=$month,RUNNER_MODE=local"; reruns = 0 }
  # One job refused, another lost for another reason: the refusal still switches and re-runs.
  'mixed'         = @{ token = 'mode-token'; attempt = '1'; vars = "RUNNER_MODE_SINCE=$month,RUNNER_MODE=local"; reruns = 1 }
  # Already switched by an earlier refused run: keep the month, only re-run this one.
  'already-local' = @{ token = 'mode-token'; attempt = '1'; vars = ''; reruns = 1; mode = 'local' }
  # The DS918+ died mid-job: re-run once on whichever local runner is up, without touching the runner mode.
  'lost-runner'   = @{ token = 'mode-token'; attempt = '1'; vars = ''; reruns = 1; mode = 'local' }
  'lost-again'    = @{ token = 'mode-token'; attempt = '2'; vars = ''; reruns = 0; mode = 'local' }
  'lost-no-token' = @{ token = ''; attempt = '1'; vars = ''; reruns = 0; mode = 'local' }
  # A real test failure on a local runner is a CI result, not a lost runner.
  'lost-shutdown' = @{ token = 'mode-token'; attempt = '1'; vars = ''; reruns = 1; mode = 'local' }
  # A newer CI run replaced this one on the branch: re-running it would cancel the newer run.
  'lost-superseded' = @{ token = 'mode-token'; attempt = '1'; vars = ''; reruns = 0; mode = 'local' }
  # Hosted minutes win over a lost runner in the same run: switch the mode, then re-run once.
  'refused-and-lost' = @{ token = 'mode-token'; attempt = '1'; vars = "RUNNER_MODE_SINCE=$month,RUNNER_MODE=local"; reruns = 1 }
  'red-local'     = @{ token = 'mode-token'; attempt = '1'; vars = ''; reruns = 0; mode = 'local' }
}
$saved = @{}
foreach ($key in 'GH_TOKEN', 'GH_REPO', 'MODE_TOKEN', 'RUN_ID', 'RUN_ATTEMPT', 'SINCE', 'CURRENT_MODE') { $saved[$key] = [Environment]::GetEnvironmentVariable($key) }
try {
  foreach ($case in $cases.Keys) {
    $want = $cases[$case]
    $env:GH_TOKEN = 'github-token'; $env:GH_REPO = 'test/printwork'; $env:MODE_TOKEN = $want.token
    $env:RUN_ID = '55'; $env:RUN_ATTEMPT = $want.attempt
    $env:CURRENT_MODE = if ($want.ContainsKey('mode')) { $want.mode } else { '' }
    $trace = @{ vars = @(); reruns = 0 }
    & $fallbackRun 6>$null 3>$null
    if (($trace.vars -join ',') -ne $want.vars -or $trace.reruns -ne $want.reruns) {
      throw "Unexpected fallback for $case ($($trace | ConvertTo-Json -Compress))"
    }
  }

  # The nightly reset returns to hosted runners only once the month that ran out is over.
  foreach ($reset in @(@($month, 'mode-token', ''), @('2000-01', 'mode-token', 'RUNNER_MODE=hosted'), @('2000-01', '', ''))) {
    $env:SINCE = $reset[0]; $env:GH_TOKEN = $reset[1]; $env:GH_REPO = 'test/printwork'
    $trace = @{ vars = @(); reruns = 0 }
    & $resetRun 6>$null 3>$null
    if (($trace.vars -join ',') -ne $reset[2]) { throw "Unexpected reset for since=$($reset[0]) token=$($reset[1]): $($trace.vars -join ',')" }
  }
} finally {
  foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
}
Write-Host "PASS runner fallback policy ($($cases.Count) cases, 3 reset cases)"
