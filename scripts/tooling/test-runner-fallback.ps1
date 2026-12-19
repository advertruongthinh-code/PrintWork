# Exercise runner-fallback.yml and the nightly reset with an in-memory gh stub. No token or network is required.
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '../..'
$fallback = Get-Content (Join-Path $root '.github/workflows/runner-fallback.yml') -Raw
$nightly = Get-Content (Join-Path $root '.github/workflows/nightly.yml') -Raw
if ($fallback -notmatch 'workflows: \["PrintWork CI", "PR Auto-Merge", "Issue Checklist Check"\]' -or
    $fallback -match '(?i)\bStart-Sleep\b|gh run watch|--watch|(?m)^\s*schedule:') {
  throw 'Expected runner-fallback to follow every hosted-first workflow without polling'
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
      if ($request -notmatch [regex]::Escape('select(.conclusion == "failure" and (.runner_name // "") == "" and ((.steps // []) | length) == 0)')) {
        throw 'Only failed jobs that never got a runner or a step may count as refused'
      }
      if ($case -eq 'red-tests') { return }
      return @('901', '902')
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
