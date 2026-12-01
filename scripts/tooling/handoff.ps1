[CmdletBinding()]
param(
  [Parameter(Mandatory, Position = 0)]
  [ValidateSet('Save', 'Refresh', 'Check', 'Resume', 'Tick', 'List')]
  [string]$Action,
  [ValidatePattern('^[a-z0-9][a-z0-9_-]{0,63}$')]
  [string]$Task,
  [string]$Root = (Join-Path $PSScriptRoot '../..'),
  [hashtable]$Data
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$rootPath = (Resolve-Path -LiteralPath $Root).Path
$now = [DateTimeOffset]::UtcNow
. (Join-Path $PSScriptRoot 'compute-fingerprints.ps1')

function Assert-RelPath([string]$relativePath, [switch]$Internal) {
  if ($relativePath -match '[\x00-\x1f\\:*?"<>|]' -or $relativePath.StartsWith('/') -or
      $relativePath -match '(^|/)(\.{0,2})(/|$)' -or $relativePath -match '[ .](/|$)') {
    throw 'Expected a repository-relative file path'
  }
  if ($relativePath -match '(^|/)(\.git|\.env(?!\.example$)|secrets?|credentials?)([./]|$)' -or
      $relativePath -match '\.(keytab|pem|key|pfx|p12|db|sqlite[0-9]*)([.-]|$)' -or
      $relativePath -match '(^|/)(id_(rsa|ed25519|ecdsa)|[^/]*_(ed25519|rsa))$') {
    throw 'Sensitive files cannot be included in a checkpoint'
  }
  if (-not $Internal -and $relativePath -match '^\.dev/' -and
      $relativePath -notmatch '^\.dev/(STATE\.md$|egm/.+\.md$|runs/)') {
    throw 'Use project files or approved local evidence paths'
  }
  $candidate = $rootPath
  foreach ($part in ($relativePath -split '/')) {
    $candidate = Join-Path $candidate $part
    $item = Get-Item -LiteralPath $candidate -Force -ErrorAction SilentlyContinue
    if ($null -ne $item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
      throw 'Checkpoint paths must not cross symbolic links or junctions'
    }
  }
  return $candidate
}

function Get-State([string]$file) {
  if (-not [IO.File]::Exists($file)) { return $null }
  $share = [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
  $reader = [IO.StreamReader]::new([IO.File]::Open($file, 'Open', 'Read', $share))
  try {
    return ($reader.ReadToEnd() | ConvertFrom-Json -AsHashtable)
  } finally {
    $reader.Dispose()
  }
}

function Write-State([string]$file, [System.Collections.IDictionary]$value) {
  $temporary = $file + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
  try {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($value | ConvertTo-Json -Depth 15) + "`n")
    $stream = [IO.File]::Open($temporary, 'CreateNew', 'Write', 'None')
    try {
      $stream.Write($bytes, 0, $bytes.Length)
      $stream.Flush($true)
    } finally {
      $stream.Dispose()
    }
    if ([IO.File]::Exists($file)) {
      [IO.File]::Replace($temporary, $file, [NullString]::Value)
    } else {
      [IO.File]::Move($temporary, $file)
    }
  } finally {
    [IO.File]::Delete($temporary)
  }
}

function Invoke-RepoGit([string[]]$gitArgs) {
  $result = & git --literal-pathspecs -C $rootPath -c core.quotePath=false -c core.safecrlf=false @gitArgs
  if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect the checkpoint Git workspace' }
  return $result
}

function Get-Workspace([string[]]$paths) {
  $rev = @(Invoke-RepoGit @('rev-parse', '--show-toplevel', 'HEAD', '--abbrev-ref', 'HEAD'))
  if ($rev.Count -ne 3) { throw 'Cannot inspect the checkpoint Git workspace' }
  if ((Resolve-Path -LiteralPath $rev[0]).Path -ne $rootPath) { throw 'Use the Git worktree root' }
  $files = [ordered]@{}
  foreach ($path in $paths) {
    $file = Assert-RelPath $path
    if ([IO.Directory]::Exists($file)) { throw 'Checkpoint scope must list files, not directories' }
    $files[$path] = if ([IO.File]::Exists($file)) {
      (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
    } else { $null }
  }
  $status = if ($paths.Count -gt 0) {
    Invoke-RepoGit (@('status', '--porcelain=v1', '--untracked-files=all', '--no-renames', '--') + $paths)
  }
  return [ordered]@{
    worktree = $rootPath
    branch = $rev[2]
    head = $rev[1]
    status = @($status | Where-Object { $_ })
    files = $files
  }
}

function Get-Drift($saved, $current) {
  $changes = @()
  foreach ($field in @('worktree', 'branch', 'head')) {
    if ($saved[$field] -ne $current[$field]) { $changes += $field }
  }
  if (($saved.status -join "`n") -cne ($current.status -join "`n")) { $changes += 'git_status' }
  foreach ($path in $saved.files.Keys) {
    if ($saved.files[$path] -cne $current.files[$path]) { $changes += $path }
  }
  return $changes
}

function Assert-Agent([string]$agent) {
  if ($agent -cnotmatch '^(codex|claude|gemini):[A-Za-z0-9_-]{1,128}$') {
    throw 'Use an agent identifier in the form provider:session'
  }
}

function Assert-Text($value, [string]$field, [switch]$Optional, [int]$MinLength = 1, [switch]$Substantive) {
  if ($value -isnot [string] -or $value.Length -gt 4000 -or
      (-not $Optional -and [string]::IsNullOrWhiteSpace($value))) {
    throw "Invalid checkpoint field: $field"
  }
  $trimmed = $value.Trim()
  if (-not $Optional -and $trimmed.Length -lt $MinLength) {
    throw "Checkpoint field '$field' must be at least $MinLength characters"
  }
  if ($Substantive -and $trimmed.Length -gt 0 -and
      $trimmed -match '^(?i)(ok|okay|done|none|n/?a|todo|wip|tbd|test|\.+|-+)$') {
    throw "Checkpoint field '$field' must contain substantive handoff details, not a placeholder"
  }
  if ($value -match '(?i)-----BEGIN [A-Z ]*PRIVATE KEY-----|\bBearer\s+[A-Za-z0-9._~-]{12,}|\b(api[_-]?key|password|access[_-]?token)\s*[:=]\s*\S+') {
    throw "Sensitive content is not allowed in checkpoint field: $field"
  }
}

function Assert-Level1Requirements([string[]]$targetPaths, [string]$taskSource, [string]$designSpec, [string]$approvalText) {
  $sensitiveZones = @($targetPaths | ForEach-Object { Get-PrintWorkSensitiveZone ([string]$_) } | Where-Object { $_ } | Sort-Object -Unique)
  $productFileCount = @($targetPaths | Where-Object { ([string]$_) -match '^(server/(src|tests|migrations)|crates/|client/(src|tests)/)' }).Count
  $isLevel1 = ($sensitiveZones.Count -gt 0) -or ($productFileCount -ge 4)
  if (-not $isLevel1) { return }
  if (-not $taskSource) {
    throw "Level 1 or sensitive-zone task requires task_source ('gh:<issue>:doing:<assignee>' or 'owner_direct[:note]')"
  }
  if ($taskSource -cnotmatch '^(gh:[1-9][0-9]*:doing:[A-Za-z0-9._@-]{2,64}|notion:[A-Za-z0-9-]{8,64}:doing:[A-Za-z0-9._@-]{2,64}|owner_direct(:[^\r\n]{1,200})?)$') {
    throw "Invalid task_source '$taskSource'; expected 'gh:<issue>:doing:<assignee>' or 'owner_direct[:note]'"
  }
  if (-not $designSpec) {
    throw "Level 1 or sensitive-zone task requires design_spec pointing to docs/domain.md or an approved spec in docs/designs/SITEMAP.md"
  }
  [void](Assert-RelPath $designSpec)
  $sitemapCheckPath = Join-Path $rootPath 'docs\designs\SITEMAP.md'
  if (Test-Path -LiteralPath $sitemapCheckPath -PathType Leaf) {
    $approvedSpecs = Get-PrintWorkApprovedSpecs $rootPath
    if (-not $approvedSpecs.Contains($designSpec)) {
      throw "design_spec '$designSpec' is not listed as approved/implemented in docs/designs/SITEMAP.md (or docs/domain.md)"
    }
  }
  Assert-Text $approvalText 'approval' -MinLength 8 -Substantive
}

function Assert-NoActiveCollision([string]$handoffRoot, [string]$currentTask, [string[]]$targetPaths, [string[]]$targetZones) {
  if (-not [IO.Directory]::Exists($handoffRoot)) { return }
  $pathSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
  foreach ($p in $targetPaths) { [void]$pathSet.Add($p) }
  $zoneSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
  foreach ($z in $targetZones) { if ($z) { [void]$zoneSet.Add($z) } }

  foreach ($dir in Get-ChildItem -LiteralPath $handoffRoot -Directory) {
    if ($dir.Name -ceq $currentTask -or $dir.Name -cnotmatch '^[a-z0-9][a-z0-9_-]{0,63}$' -or
        ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
    $other = Read-Checkpoint $dir.FullName
    if ($null -eq $other -or $other.state -cne 'working') { continue }
    foreach ($op in @($other.paths)) {
      if ($pathSet.Contains([string]$op)) {
        throw "Path collision with active working task '$($dir.Name)': $op"
      }
      $oz = Get-PrintWorkSensitiveZone ([string]$op)
      if ($oz -and $zoneSet.Contains($oz)) {
        throw "Sensitive zone collision ('$oz') with active working task '$($dir.Name)'"
      }
    }
  }
}

function Assert-Revision($record) {
  $expected = if ($null -eq $record) { 0 } else { $record.revision }
  if ($Data.expected_revision -isnot [long] -and $Data.expected_revision -isnot [int]) {
    throw 'An integer expected_revision is required'
  }
  if ($Data.expected_revision -ne $expected) { throw 'Checkpoint revision changed. Read it again before writing' }
}

function Read-Checkpoint([string]$directory) {
  $file = Join-Path $directory 'checkpoint.json'
  $item = Get-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
  if ($null -ne $item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Checkpoint files must not be symbolic links'
  }
  $checkpoint = Get-State $file
  if ($null -ne $checkpoint -and $checkpoint.schema_version -ne 1) {
    throw 'Unsupported checkpoint schema'
  }
  return $checkpoint
}

function Show-Result($value) {
  $value | ConvertTo-Json -Depth 15 -Compress
}

$handoffPath = Assert-RelPath '.dev/handoff' -Internal
if ($Action -eq 'List') {
  $tasks = @()
  if ([IO.Directory]::Exists($handoffPath)) {
    foreach ($item in Get-ChildItem -LiteralPath $handoffPath -Directory) {
      if ($item.Name -cnotmatch '^[a-z0-9][a-z0-9_-]{0,63}$' -or
          ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
      $entry = Read-Checkpoint $item.FullName
      if ($null -ne $entry) {
        $tasks += @{
          task = $item.Name
          agent = $entry.agent
          state = $entry.state
          revision = $entry.revision
          paths = @($entry.paths)
        }
      }
    }
  }
  Show-Result @{ tasks = $tasks }
  return
}

if (-not $Task -or $Task -cnotmatch '^[a-z0-9][a-z0-9_-]{0,63}$') { throw 'A lowercase task identifier is required' }
$directory = Assert-RelPath ".dev/handoff/$Task" -Internal
$checkpointFile = Assert-RelPath ".dev/handoff/$Task/checkpoint.json" -Internal
$observationFile = Assert-RelPath ".dev/handoff/$Task/observation.json" -Internal
$lockFile = Assert-RelPath ".dev/handoff/$Task/write.lock" -Internal
if ($Action -eq 'Check') {
  $record = Read-Checkpoint $directory
  if ($null -eq $record) {
    Show-Result @{ task = $Task; status = 'missing' }
    return
  }
  $drift = @(Get-Drift $record.workspace (Get-Workspace @($record.paths)))
  $status = if ($drift.Count) { 'stale' } elseif ($record.state -eq 'waiting') { 'waiting' } else { 'current' }
  $observation = Get-State $observationFile
  if ($null -ne $observation -and $observation.checkpoint_revision -ne $record.revision) { $observation = $null }
  Show-Result @{ task = $Task; status = $status; drift = $drift; checkpoint = $record; observation = $observation }
  return
}

if ($null -eq $Data) {
  if (-not [Console]::IsInputRedirected) {
    throw 'Pass -Data or pipe JSON on stdin via pwsh -File handoff.ps1'
  }
  $Data = [Console]::In.ReadToEnd() | ConvertFrom-Json -AsHashtable
}
if ($Data -isnot [System.Collections.IDictionary]) { throw 'Expected a JSON object on stdin' }
Assert-Agent $Data.agent

if ($Action -notin @('Save', 'Refresh') -and -not [IO.Directory]::Exists($directory)) {
  throw 'No checkpoint exists for this task'
}
[void][IO.Directory]::CreateDirectory($directory)
$lock = [IO.File]::Open($lockFile, 'OpenOrCreate', 'ReadWrite', 'None')
try {
  $record = Read-Checkpoint $directory
  if ($Action -eq 'Refresh') {
    if ($null -eq $record) { throw 'No checkpoint exists for this task' }
    if ($record.agent -cne $Data.agent) { throw 'This task belongs to another agent' }
    if (-not $Data.ContainsKey('expected_revision') -or $null -eq $Data['expected_revision']) {
      $Data['expected_revision'] = [int]$record.revision
    }
    foreach ($inheritKey in @('goal', 'scope', 'done', 'next', 'task_source', 'design_spec', 'state', 'reason', 'verification')) {
      if (-not $Data.ContainsKey($inheritKey) -or $null -eq $Data[$inheritKey]) {
        $Data[$inheritKey] = $record[$inheritKey]
      }
    }
    foreach ($optKey in @('recipient', 'blocker', 'approval')) {
      if (-not $Data.ContainsKey($optKey) -or $null -eq $Data[$optKey]) {
        $Data[$optKey] = if ($record.ContainsKey($optKey) -and $null -ne $record[$optKey]) { [string]$record[$optKey] } else { '' }
      }
    }
    [string[]]$mergedPaths = if ($Data.ContainsKey('paths') -and $null -ne $Data['paths']) {
      @($Data['paths'] | ForEach-Object { [string]$_ })
    } else {
      @($record.paths | ForEach-Object { [string]$_ })
    }
    if ($Data.ContainsKey('add_paths') -and $null -ne $Data['add_paths']) {
      if ($Data['add_paths'] -isnot [array]) { throw 'add_paths must be a JSON array' }
      [string[]]$extraPaths = @($Data['add_paths'] | ForEach-Object { [string]$_ })
      $mergedPaths = @($mergedPaths + $extraPaths | Select-Object -Unique)
    }
    $Data['paths'] = $mergedPaths
  }
  switch ($Action) {
    { $_ -in @('Save', 'Refresh') } {
      Assert-Revision $record
      if ($null -ne $record -and $record.agent -cne $Data.agent) { throw 'This task belongs to another agent' }
      foreach ($field in @('goal', 'scope', 'done', 'next')) { Assert-Text $Data[$field] $field -MinLength 8 -Substantive }
      foreach ($field in @('recipient', 'blocker', 'approval')) { Assert-Text $Data[$field] $field -Optional }
      $taskSource = if ($Data.ContainsKey('task_source') -and $null -ne $Data['task_source']) {
        [string]$Data['task_source']
      } elseif ($null -ne $record -and $record.ContainsKey('task_source') -and $null -ne $record['task_source']) {
        [string]$record['task_source']
      } else { '' }
      $designSpec = if ($Data.ContainsKey('design_spec') -and $null -ne $Data['design_spec']) {
        ([string]$Data['design_spec']).Replace('\', '/').Trim()
      } elseif ($null -ne $record -and $record.ContainsKey('design_spec') -and $null -ne $record['design_spec']) {
        ([string]$record['design_spec']).Replace('\', '/').Trim()
      } else { '' }
      Assert-Text $taskSource 'task_source' -Optional
      Assert-Text $designSpec 'design_spec' -Optional
      if ($taskSource -and $taskSource -cnotmatch '^(gh:[1-9][0-9]*:doing:[A-Za-z0-9._@-]{2,64}|notion:[A-Za-z0-9-]{8,64}:doing:[A-Za-z0-9._@-]{2,64}|owner_direct(:[^\r\n]{1,200})?)$') {
        throw "Invalid task_source '$taskSource'; expected 'gh:<issue>:doing:<assignee>' or 'owner_direct[:note]'"
      }
      if ($Data.recipient -and $Data.recipient -cnotmatch '^(codex|claude|gemini)(:[A-Za-z0-9_-]{1,128})?$') {
        throw 'Invalid handoff recipient'
      }
      if ($Data.state -cnotin @('working', 'ready', 'waiting') -or
          $Data.reason -cnotin @('start', 'milestone', 'before_long_work', 'handoff', 'quota', 'timer', 'stop')) {
        throw 'Invalid checkpoint state or reason'
      }
      if ($Data.state -eq 'waiting' -and -not ($Data.approval -or $Data.blocker)) { throw 'State waiting requires a blocker or approval' }
      if ($null -ne $record -and $record.state -eq 'waiting' -and $Data.state -ne 'waiting' -and
          $record.approval -and (-not $Data.approval -or $Data.approval -ceq $record.approval)) {
        throw 'Record evidence of the approval before releasing a waiting task'
      }
      if ($Data.paths -isnot [array] -or @($Data.paths | Sort-Object -Unique).Count -ne $Data.paths.Count) {
        throw 'Scope paths must be a JSON array of unique file names'
      }
      $sensitiveZones = @($Data.paths | ForEach-Object { Get-PrintWorkSensitiveZone ([string]$_) } | Where-Object { $_ } | Sort-Object -Unique)
      if ($Data.state -eq 'working') {
        Assert-Level1Requirements @($Data.paths | ForEach-Object { [string]$_ }) $taskSource $designSpec ([string]$Data['approval'])
        Assert-NoActiveCollision $handoffPath $Task @($Data.paths | ForEach-Object { [string]$_ }) $sensitiveZones
      }
      if ($Data.verification -isnot [array] -or $Data.verification.Count -eq 0) {
        throw 'Record at least one verification item'
      }
      $verification = @(foreach ($test in $Data.verification) {
        Assert-Text $test.command 'verification.command'
        Assert-Text $test.evidence 'verification.evidence' -Optional
        if ($test.result -cnotin @('pass', 'fail', 'not_run', 'stale')) { throw 'Invalid verification result' }
        if ($test.evidence) { [void](Assert-RelPath $test.evidence) }
        @{ command = $test.command; result = $test.result; evidence = $test.evidence }
      })
      $new = [ordered]@{
        schema_version = 1
        revision = $Data.expected_revision + 1
        task = $Task
        agent = $Data.agent
        recipient = $Data.recipient
        saved_utc = $now.ToString('o')
        state = $Data.state
        reason = $Data.reason
        task_source = $taskSource
        design_spec = $designSpec
        goal = $Data.goal
        scope = $Data.scope
        paths = @($Data.paths)
        done = $Data.done
        next = $Data.next
        verification = $verification
        blocker = $Data.blocker
        approval = $Data.approval
        workspace = Get-Workspace @($Data.paths)
      }
      Write-State $checkpointFile $new
      Show-Result @{ status = 'saved'; checkpoint = $new }
    }
    'Resume' {
      if ($null -eq $record) { throw 'No checkpoint exists for this task' }
      Assert-Revision $record
      $resumingWaiting = $record.state -eq 'waiting'
      $waitingBlocker = if ($record.ContainsKey('blocker') -and $null -ne $record['blocker']) { [string]$record['blocker'] } else { '' }
      $waitingApproval = if ($record.ContainsKey('approval') -and $null -ne $record['approval']) { [string]$record['approval'] } else { '' }
      $newApproval = if ($Data.ContainsKey('approval') -and $null -ne $Data['approval']) { [string]$Data['approval'] } else { '' }
      if ($resumingWaiting) {
        if ([string]::IsNullOrWhiteSpace($waitingBlocker)) {
          Assert-Text $newApproval 'approval' -MinLength 8 -Substantive
          if ($waitingApproval -and $newApproval -ceq $waitingApproval) {
            throw 'Record evidence of the approval before taking over a waiting task'
          }
        } elseif ($Data['blocker_resolved'] -isnot [bool] -or -not $Data.blocker_resolved) {
          throw 'Resolve the recorded blocker or approval before taking over'
        }
      }
      if ($record.recipient -and $record.recipient -cne $Data.agent -and
          $record.recipient -cne ($Data.agent -split ':')[0]) { throw 'The checkpoint has a different recipient' }
      if ($record.state -eq 'working' -and $Data['prior_agent_stopped'] -isnot [bool]) {
        throw 'Confirm the previous agent has stopped before taking over a working task'
      }
      if ($record.state -eq 'working' -and -not $Data.prior_agent_stopped) {
        throw 'The previous agent still owns the task'
      }
      $resumePaths = @($record.paths | ForEach-Object { [string]$_ })
      $resumeTs = if ($record.ContainsKey('task_source') -and $null -ne $record['task_source']) { [string]$record['task_source'] } else { '' }
      $resumeDs = if ($record.ContainsKey('design_spec') -and $null -ne $record['design_spec']) { [string]$record['design_spec'] } else { '' }
      $resumeAp = if ($record.ContainsKey('approval') -and $null -ne $record['approval']) { [string]$record['approval'] } else { '' }
      Assert-Level1Requirements $resumePaths $resumeTs $resumeDs $resumeAp
      $resumeZones = @($resumePaths | ForEach-Object { Get-PrintWorkSensitiveZone $_ } | Where-Object { $_ } | Sort-Object -Unique)
      Assert-NoActiveCollision $handoffPath $Task $resumePaths $resumeZones
      $workspace = Get-Workspace @($record.paths)
      $drift = @(Get-Drift $record.workspace $workspace)
      if ($record.workspace.worktree -ne $workspace.worktree) { throw 'The checkpoint belongs to a different worktree' }
      if ($drift.Count -and ($Data['reconciled'] -isnot [bool] -or -not $Data['reconciled'])) {
        throw 'Inspect and reconcile workspace changes before taking over'
      }
      if ($drift.Count) {
        foreach ($test in $record.verification) { $test.result = 'stale' }
      }
      $record.previous_agent = $record.agent
      $record.agent = $Data.agent
      $record.recipient = ''
      $record.revision++
      $record.saved_utc = $now.ToString('o')
      $record.reason = 'resume'
      $record.state = 'working'
      if ($resumingWaiting) {
        $record.blocker = ''
        if (-not [string]::IsNullOrWhiteSpace($newApproval)) { $record.approval = $newApproval }
      }
      $record.workspace = $workspace
      Write-State $checkpointFile $record
      Show-Result @{ status = 'resumed'; checkpoint = $record }
    }
    'Tick' {
      if ($null -eq $record -or $record.agent -cne $Data.agent) { throw 'This task belongs to another agent' }
      $quota = [ordered]@{}
      foreach ($window in @('five_hour_used_percent', 'weekly_used_percent')) {
        $value = $Data[$window]
        if ($value -is [ValueType] -and $value -isnot [bool] -and $value -isnot [char] -and $value -ge 0 -and $value -le 100) {
          $quota[$window] = [double]$value
        } else {
          $quota[$window] = $null
        }
      }
      $previous = Get-State $observationFile
      $recent = $null -ne $previous -and $record.revision -eq $previous.checkpoint_revision
      $hasSample = $null -ne $quota.five_hour_used_percent -or $null -ne $quota.weekly_used_percent
      $warning = $Data['warning'] -is [bool] -and $Data['warning']
      $sampled = if ($hasSample -or $warning) { $now }
      $trigger = 'none'
      if ($warning) { $trigger = 'quota_warning' }
      elseif ($Data['interrupted'] -is [bool] -and $Data['interrupted']) { $trigger = 'interrupted' }
      elseif ($quota.five_hour_used_percent -ge 80 -or $quota.weekly_used_percent -ge 80) { $trigger = 'quota_low' }
      elseif ($recent -and -not $hasSample -and $previous.trigger -in @('quota_low', 'quota_warning') -and
          ($now - [DateTimeOffset]$previous.sampled_utc).TotalMinutes -lt 20) {
        $trigger = $previous.trigger
        $quota = $previous.quota
        $sampled = [DateTimeOffset]$previous.sampled_utc
      }
      $lastObserved = [DateTimeOffset]$record.saved_utc
      if ($recent) { $lastObserved = [DateTimeOffset]$previous.observed_utc }
      $elapsed = ($now - $lastObserved).TotalMinutes
      if ($trigger -eq 'none' -and ($null -eq $quota.five_hour_used_percent -or $null -eq $quota.weekly_used_percent) -and
          $elapsed -ge 20) { $trigger = 'timer' }
      $cleared = $trigger -eq 'none' -and $hasSample -and $recent -and $previous.trigger -in @('quota_low', 'quota_warning')
      if ($cleared -or ($trigger -ne 'none' -and (-not $recent -or $previous.trigger -ne $trigger -or $elapsed -ge 20))) {
        Write-State $observationFile ([ordered]@{
          task = $Task
          agent = $Data.agent
          observed_utc = $now.ToString('o')
          trigger = $trigger
          checkpoint_revision = $record.revision
          quota = $quota
          sampled_utc = if ($null -ne $sampled) { $sampled.ToString('o') }
          workspace = Get-Workspace @($record.paths)
        })
      }
      Show-Result @{ status = 'observed'; trigger = $trigger; quota = $quota }
    }
  }
} finally {
  $lock.Dispose()
}
