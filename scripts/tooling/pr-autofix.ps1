# Event-driven PR repair. Detection and every limit are deterministic (autofix-policy.ps1); only the code change is done by an agent.
# One run handles every behind-main PR with a plain branch update (no AI) and at most one agent repair, then exits.
# Env: GH_TOKEN (workflow token), GH_REPO, PRINTWORK_BOT_TOKEN (owner-provided PAT so pushes start CI),
#      AUTOFIX_AGENT (claude|codex|gemini), AUTOFIX_MAX_ATTEMPTS (default 3), AUTOFIX_DRY_RUN ('true' to only log decisions).
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'autofix-policy.ps1')

$script:AttemptMarker = '<!-- printwork-autofix-attempt -->'
$script:Trusted = @('OWNER', 'MEMBER', 'COLLABORATOR')

function Invoke-Gh([string[]]$GhArgs) {
  $out = & gh @GhArgs
  if ($LASTEXITCODE -ne 0) { throw "gh $($GhArgs[0]) $($GhArgs[1]) failed" }
  return (@($out) -join "`n")
}

function ConvertFrom-JsonLines([string]$Text) {
  return @($Text -split "`n" | Where-Object { $_.Trim() } | ForEach-Object { $_ | ConvertFrom-Json -DateKind String })
}

function Get-BotComments([int]$Number) {
  $text = Invoke-Gh @('api', '--paginate', "repos/$($env:GH_REPO)/issues/$Number/comments?per_page=100", '--jq', '.[] | {login: .user.login, body}')
  return @(ConvertFrom-JsonLines $text | Where-Object { $_.login -eq 'github-actions[bot]' })
}

function Get-AutofixConfig {
  $config = Get-Content (Join-Path $PSScriptRoot 'autofix-agents.json') -Raw | ConvertFrom-Json
  $routing = Get-Content (Join-Path $PSScriptRoot 'model-routing.json') -Raw | ConvertFrom-Json
  $config | Add-Member -NotePropertyName tier -NotePropertyValue $routing.tiers.($config.routingTier) -Force
  $config | Add-Member -NotePropertyName codexModel -NotePropertyValue $routing.codexModel -Force
  return $config
}

# Gather everything the policy needs. Reviews and inline comments only count from trusted authors, newer than the head commit.
function Get-AutofixFacts([int]$Number, [hashtable]$Context) {
  $repo = "repos/$($env:GH_REPO)"
  $pr = (Invoke-Gh @('pr', 'view', $Number, '--repo', $env:GH_REPO, '--json', 'state,headRefName,headRefOid,isDraft,isCrossRepository,labels,reviews')) | ConvertFrom-Json -DateKind String
  $sha = [string]$pr.headRefOid
  $files = @((Invoke-Gh @('pr', 'diff', $Number, '--repo', $env:GH_REPO, '--name-only')) -split "`n" | Where-Object { $_ })
  $behind = (Invoke-Gh @('api', "$repo/compare/main...$sha", '--jq', '.behind_by'))
  if ($behind -notmatch '^\d+$') { throw "Cannot compare PR #$Number with main" }
  $headDate = [DateTimeOffset]::Parse((Invoke-Gh @('api', "$repo/commits/$sha", '--jq', '.commit.committer.date')))

  $feedback = @()
  foreach ($review in @($pr.reviews)) {
    if ($review.authorAssociation -in $script:Trusted -and $review.author.login -ne 'github-actions[bot]' -and
        $review.state -in 'CHANGES_REQUESTED', 'COMMENTED' -and "$($review.body)".Trim() -and
        [DateTimeOffset]::Parse([string]$review.submittedAt) -gt $headDate) {
      $feedback += "Review ($($review.state)): $($review.body)"
    }
  }
  $inline = Invoke-Gh @('api', '--paginate', "$repo/pulls/$Number/comments?per_page=100", '--jq', '.[] | {login: .user.login, assoc: .author_association, body, path, line, created_at}')
  foreach ($comment in ConvertFrom-JsonLines $inline) {
    if ($comment.assoc -in $script:Trusted -and $comment.login -ne 'github-actions[bot]' -and
        [DateTimeOffset]::Parse([string]$comment.created_at) -gt $headDate) {
      $feedback += "Inline comment on $($comment.path):$($comment.line): $($comment.body)"
    }
  }

  $ciState = 'none'; $ciLog = ''; $flaky = $false
  $runRaw = Invoke-Gh @('api', "$repo/actions/workflows/ci.yml/runs?event=pull_request&head_sha=$sha&per_page=1", '--jq', '.workflow_runs[0] | {id,status,conclusion}')
  if ($runRaw -and $runRaw -ne 'null') {
    $run = $runRaw | ConvertFrom-Json
    if ($run.status -ne 'completed') { $ciState = 'pending' }
    elseif ($run.conclusion -eq 'success') { $ciState = 'success' }
    elseif ($run.conclusion -in 'failure', 'timed_out') {
      $ciState = 'failure'
      $log = (Invoke-Gh @('run', 'view', [string]$run.id, '--repo', $env:GH_REPO, '--log-failed')) -replace '\x1b\[[0-9;]*m', ''
      $ciLog = (($log -split "`n") | Select-Object -Last 150) -join "`n"
      $flaky = @($Context.FlakyPatterns | Where-Object { $log.Contains($_) }).Count -gt 0
    }
  }

  $attempts = @(Get-BotComments $Number | Where-Object { "$($_.body)".Contains($script:AttemptMarker) }).Count
  return @{
    Number = $Number; Branch = [string]$pr.headRefName; Sha = $sha
    Open = ($pr.state -eq 'OPEN'); Draft = [bool]$pr.isDraft; Fork = [bool]$pr.isCrossRepository
    Labels = @($pr.labels | ForEach-Object { $_.name }); ChangedFiles = $files; BehindBy = [int]$behind
    SyncFailed = $false; CiState = $ciState; CiFlaky = $flaky; Feedback = $feedback.Count; FeedbackText = ($feedback -join "`n---`n")
    CiLog = $ciLog; Attempts = $attempts; MaxAttempts = $Context.MaxAttempts
    HasCredential = [bool]$Context.BotToken; AgentEnabled = [bool]$Context.AgentEnabled
  }
}

# Comment once per (reason, head) and ask the owner; used when the policy refuses to continue.
function Send-StopNotice([hashtable]$Facts, [hashtable]$Decision) {
  $slug = ([string]$Decision.Reason -replace '[^A-Za-z0-9_-]', '_')
  $marker = "<!-- printwork-autofix-stop:$($slug.Substring(0, [Math]::Min(40, $slug.Length))):$($Facts.Sha.Substring(0, 7)) -->"
  if (Get-BotComments $Facts.Number | Where-Object { "$($_.body)".Contains($marker) }) { return }
  $null = & gh pr edit $Facts.Number --repo $env:GH_REPO --add-label 'status:needs-owner'
  $null = & gh pr comment $Facts.Number --repo $env:GH_REPO --body "$marker`nAuto-fix stopped on this PR ($($Decision.Kind)): $($Decision.Reason). The owner decides the next step."
}

function Invoke-WithToken([string]$Token, [scriptblock]$Action) {
  $b64 = [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes("x-access-token:$Token"))
  $env:GIT_CONFIG_COUNT = '1'
  $env:GIT_CONFIG_KEY_0 = 'http.https://github.com/.extraheader'
  $env:GIT_CONFIG_VALUE_0 = "AUTHORIZATION: basic $b64"
  try { & $Action } finally {
    Remove-Item Env:GIT_CONFIG_COUNT, Env:GIT_CONFIG_KEY_0, Env:GIT_CONFIG_VALUE_0 -ErrorAction SilentlyContinue
  }
}

# Branch update through the API (a merge of main into the branch; no rebase, no force-push). Returns 'synced' or 'conflict'.
function Invoke-AutofixSync([hashtable]$Facts, [string]$Token) {
  $saved = $env:GH_TOKEN
  $env:GH_TOKEN = $Token
  try { $out = (& gh pr update-branch $Facts.Number --repo $env:GH_REPO 2>&1 | Out-String) } finally { $env:GH_TOKEN = $saved }
  if ($LASTEXITCODE -eq 0) { return 'synced' }
  if ($out -match '(?i)conflict') { return 'conflict' }
  throw "Cannot update the branch of PR #$($Facts.Number): $($out.Trim())"
}

function Invoke-AgentProcess($Adapter, [string]$Prompt, [string]$WorkDir, [string]$Model, [int]$TimeoutMinutes) {
  $exe = (Get-Command $Adapter.exe -ErrorAction Stop).Source
  $stdin = Join-Path $env:RUNNER_TEMP "autofix-prompt-$([guid]::NewGuid().ToString('N')).txt"
  $stdout = "$stdin.out"; $stderr = "$stdin.err"
  [IO.File]::WriteAllText($stdin, $Prompt, [Text.UTF8Encoding]::new($false))
  $arguments = @($Adapter.args | ForEach-Object { $_.Replace('{claudeModel}', $Model).Replace('{codexModel}', $Model) })
  # The agent never sees a token: it cannot push or call the API on its own.
  $saved = @{ GH_TOKEN = $env:GH_TOKEN; GITHUB_TOKEN = $env:GITHUB_TOKEN }
  Remove-Item Env:GH_TOKEN, Env:GITHUB_TOKEN -ErrorAction SilentlyContinue
  try {
    $p = Start-Process -FilePath $exe -ArgumentList $arguments -WorkingDirectory $WorkDir -NoNewWindow -PassThru `
      -RedirectStandardInput $stdin -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    if (!$p.WaitForExit($TimeoutMinutes * 60000)) {
      & taskkill.exe /T /F /PID $p.Id | Out-Null
      return @{ Ok = $false; Reason = 'agent-timeout' }
    }
    return @{ Ok = ($p.ExitCode -eq 0); Reason = "agent-exit-$($p.ExitCode)" }
  } finally {
    foreach ($k in $saved.Keys) { if ($saved[$k]) { Set-Item "Env:$k" $saved[$k] } }
    Remove-Item $stdin, $stdout, $stderr -ErrorAction SilentlyContinue
  }
}

function Invoke-AutofixAgent([hashtable]$Facts, [hashtable]$Decision, $Config, [string]$AgentName, [string]$Token) {
  $number = $Facts.Number
  $adapter = $Config.agents.$AgentName
  $model = if ($AgentName -eq 'codex') { $Config.codexModel } else { $Config.tier.claudeModel }
  $attempt = $Facts.Attempts + 1
  # Count the attempt first so a crash or hang still uses it up.
  $null = & gh pr comment $number --repo $env:GH_REPO --body "$($script:AttemptMarker)`nAuto-fix attempt $attempt of $($Facts.MaxAttempts): $($Decision.Kind), agent $AgentName."

  $work = Join-Path $env:RUNNER_TEMP "autofix-pr-$number"
  if (Test-Path $work) { & git worktree remove --force $work 2>$null; Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
  try {
    Invoke-WithToken $Token { & git fetch --quiet origin "+refs/heads/$($Facts.Branch):refs/remotes/origin/$($Facts.Branch)" '+refs/heads/main:refs/remotes/origin/main' }
    if ($LASTEXITCODE -ne 0) { throw 'Cannot fetch the PR branch' }
    & git worktree add --detach $work "origin/$($Facts.Branch)" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Cannot create the repair worktree' }
    if ((& git -C $work rev-parse HEAD) -ne $Facts.Sha) { return @{ Done = $false; Reason = 'head-moved' } }

    $evidence = $Facts.FeedbackText
    if ($Decision.Kind -eq 'conflict') {
      & git -C $work merge --no-commit --no-ff origin/main 2>&1 | Out-Null
      $conflicted = @(& git -C $work diff --name-only --diff-filter=U)
      $bad = @(Get-AutofixDiffViolations $conflicted $false | Where-Object { $_ -like 'test file:*' })
      if ($bad.Count -or (@($conflicted | Where-Object { Test-AutofixProtectedPath $_ }).Count -and @($Facts.Labels) -notcontains 'autofix-approved')) {
        & git -C $work merge --abort 2>$null
        return @{ Done = $false; Reason = 'conflict-in-guarded-file' }
      }
      $evidence = "Conflicted files:`n$($conflicted -join "`n")"
    } elseif ($Decision.Kind -eq 'ci-failure') { $evidence = $Facts.CiLog }
    if ($evidence.Length -gt 8000) { $evidence = $evidence.Substring($evidence.Length - 8000) }

    $result = Invoke-AgentProcess $adapter (New-AutofixPrompt $Decision.Kind ([string]$number) $evidence) $work $model ([int]$Config.timeoutMinutes)
    if (!$result.Ok) { return @{ Done = $false; Reason = $result.Reason } }

    & git -C $work add -A
    $changed = @(& git -C $work diff --cached --name-only)
    if ($Decision.Kind -ne 'conflict') {
      if (!$changed.Count) { return @{ Done = $false; Reason = 'no-change' } }
      $violations = @(Get-AutofixDiffViolations $changed (@($Facts.Labels) -contains 'autofix-approved'))
      if ($violations.Count) { return @{ Done = $false; Reason = "guarded-change: $($violations -join '; ')" } }
    } elseif (@(& git -C $work diff --name-only --diff-filter=U).Count -or (& git -C $work grep -l -E '^(<<<<<<<|>>>>>>>) ' -- . 2>$null)) {
      return @{ Done = $false; Reason = 'conflict-unresolved' }
    }

    & pwsh -NoProfile -File (Join-Path $work 'scripts/tooling/verify.ps1') -Scope Repo | Out-Null
    if ($LASTEXITCODE -ne 0) { return @{ Done = $false; Reason = 'verify-failed' } }

    $message = "fix(autofix): $($Decision.Kind) on PR #$number"
    & git -C $work -c user.name='PrintWork Autofix' -c user.email='noreply@users.noreply.github.com' commit --quiet -m $message -m "Automated repair, attempt $attempt of $($Facts.MaxAttempts), agent $AgentName."
    if ($LASTEXITCODE -ne 0) { return @{ Done = $false; Reason = 'nothing-to-commit' } }
    Invoke-WithToken $Token { & git -C $work push --quiet origin "HEAD:refs/heads/$($Facts.Branch)" }
    if ($LASTEXITCODE -ne 0) { return @{ Done = $false; Reason = 'push-rejected' } }
    return @{ Done = $true; Reason = 'pushed' }
  } finally {
    & git worktree remove --force $work 2>$null
  }
}

function Invoke-AutofixMain {
  $context = @{
    MaxAttempts = [int]$(if ($env:AUTOFIX_MAX_ATTEMPTS) { $env:AUTOFIX_MAX_ATTEMPTS } else { 3 })
    BotToken = $env:PRINTWORK_BOT_TOKEN
  }
  Remove-Item Env:PRINTWORK_BOT_TOKEN -ErrorAction SilentlyContinue
  $config = Get-AutofixConfig
  $context.FlakyPatterns = @($config.flakyPatterns)
  $agentName = if ($env:AUTOFIX_AGENT) { $env:AUTOFIX_AGENT } else { 'claude' }
  $adapter = $config.agents.$agentName
  $context.AgentEnabled = ($null -ne $adapter -and $adapter.enabled -and [bool](Get-Command $adapter.exe -ErrorAction SilentlyContinue))
  $dry = $env:AUTOFIX_DRY_RUN -eq 'true'

  $raw = Invoke-Gh @('pr', 'list', '--repo', $env:GH_REPO, '--state', 'open', '--base', 'main', '--limit', '1000', '--json', 'number')
  $numbers = @($raw | ConvertFrom-Json | ForEach-Object { [int]$_.number } | Sort-Object)
  $errors = @()
  $repaired = $false
  foreach ($number in $numbers) {
    try {
      $facts = Get-AutofixFacts $number $context
      $decision = Get-AutofixDecision $facts
      if ($decision.Action -eq 'sync' -and !$dry) {
        if ((Invoke-AutofixSync $facts $context.BotToken) -eq 'conflict') {
          $facts.SyncFailed = $true
          $decision = Get-AutofixDecision $facts
        } else { Write-Host "PR #${number}: branch updated with main."; continue }
      }
      Write-Host "PR #${number}: $($decision.Action) $($decision.Kind) $($decision.Reason)"
      if ($dry -or $decision.Action -eq 'none') { continue }
      if ($decision.Action -eq 'stop') { Send-StopNotice $facts $decision; continue }
      if ($decision.Action -eq 'agent' -and !$repaired) {
        $repaired = $true
        $outcome = Invoke-AutofixAgent $facts $decision $config $agentName $context.BotToken
        if (!$outcome.Done) {
          Send-StopNotice $facts @{ Kind = $decision.Kind; Reason = $outcome.Reason }
        }
      }
    } catch {
      $errors += "PR #${number}: $($_.Exception.Message)"
    }
  }
  if ($errors.Count) { throw ($errors -join '; ') }
}

if ($MyInvocation.InvocationName -ne '.') { Invoke-AutofixMain }
