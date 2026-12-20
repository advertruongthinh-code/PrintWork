[CmdletBinding()]
param(
  [Parameter(Mandatory, Position = 0)]
  [ValidateSet('Save', 'Refresh', 'Check', 'Resume', 'Tick', 'List', 'Digest', 'Overview')]
  [string]$Action,
  [ValidatePattern('^[a-z0-9][a-z0-9_-]{0,63}$')]
  [string]$Task,
  [string]$Root = (Join-Path $PSScriptRoot '../..'),
  [hashtable]$Data,
  [string]$ExcludeAgent = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$rootPath = (Resolve-Path -LiteralPath $Root).Path
$now = [DateTimeOffset]::UtcNow
. (Join-Path $PSScriptRoot 'compute-fingerprints.ps1')
$sharedRoot = Get-PrintWorkSharedRoot $rootPath

function Assert-RelPath([string]$relativePath, [switch]$Internal, [string]$Base = $rootPath) {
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
  $candidate = $Base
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
  # ADR #83: Level 1 requirements apply to heavy-tier work (sensitive zones, VERSION, Cargo, hook wiring).
  $isLevel1 = (@($targetPaths).Count -gt 0) -and ((Get-PrintWorkChangeTier ([string[]]@($targetPaths))) -eq 'heavy')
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
  $sitemapCheckPath = Join-Path (Join-Path (Join-Path $rootPath 'docs') 'designs') 'SITEMAP.md'
  if (Test-Path -LiteralPath $sitemapCheckPath -PathType Leaf) {
    $approvedSpecs = Get-PrintWorkApprovedSpecs $rootPath
    if (-not $approvedSpecs.Contains($designSpec)) {
      throw "design_spec '$designSpec' is not listed as approved/implemented in docs/designs/SITEMAP.md (or docs/domain.md)"
    }
  }
  Assert-Text $approvalText 'approval' -MinLength 8 -Substantive
}

# A checkpoint saved from another worktree cannot drift against this tree or be resumed here.
function Test-OtherWorktree($workspace) {
  $tree = try { [string]$workspace.worktree } catch { '' }
  return [bool]($tree -and [IO.Path]::GetFullPath($tree).TrimEnd('\', '/') -ne [IO.Path]::GetFullPath($rootPath).TrimEnd('\', '/'))
}

# The card a checkpoint belongs to: its card field ('#<n>'), else the issue of a 'gh:<n>:' task_source; 0 when none.
function Get-CheckpointCard($checkpoint) {
  if ($checkpoint.ContainsKey('card') -and [string]$checkpoint['card'] -match '^#([1-9][0-9]{0,8})$') { return [int]$Matches[1] }
  if ($checkpoint.ContainsKey('task_source') -and [string]$checkpoint['task_source'] -match '^gh:([1-9][0-9]{0,8}):') { return [int]$Matches[1] }
  return 0
}

# Local branch name -> $true when its upstream is gone (GitHub deleted the branch after the merge; seen after
# git fetch --prune). $null when Git cannot say, so no checkpoint expires on a Git error.
function Get-BranchStates {
  try {
    $states = New-Object 'System.Collections.Generic.Dictionary[string,bool]' ([StringComparer]::Ordinal)
    foreach ($line in @(Invoke-RepoGit @('for-each-ref', '--format=%(refname:lstrip=2)%09%(upstream:track)', 'refs/heads'))) {
      $name, $track = ([string]$line) -split "`t", 2
      if ($name) { $states[$name] = ($track -ceq '[gone]') }
    }
    return , $states
  } catch { return $null }
}

# Why a checkpoint no longer describes live work, or '' while it still does: its branch was deleted, the branch's
# upstream is gone, or its card is closed. $openCards is $null when the open issues are unknown or incomplete.
function Get-CheckpointExpiry($checkpoint, $branches, $openCards) {
  $branch = try { [string]$checkpoint.workspace.branch } catch { '' }
  if ($null -ne $branches -and $branch -and $branch -cne 'HEAD') {
    if (-not $branches.ContainsKey($branch)) { return 'branch_deleted' }
    if ($branches[$branch]) { return 'branch_gone' }
  }
  $card = Get-CheckpointCard $checkpoint
  if ($card -and $null -ne $openCards -and -not $openCards.Contains($card)) { return 'card_closed' }
  return ''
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
    # A task whose worktree was removed (cleaned up after its PR) cannot hold a lock.
    $otherTree = try { [string]$other.workspace.worktree } catch { '' }
    if ($otherTree -and -not [IO.Directory]::Exists($otherTree)) { continue }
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

$handoffPath = Assert-RelPath '.dev/handoff' -Internal -Base $sharedRoot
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

# Open GitHub issues, or $null when there is no GitHub remote or gh fails or is slow.
function Get-OpenIssues {
  try {
    $remote = & git -C $rootPath remote get-url origin 2>$null
    if ("$remote" -notmatch 'github\.com') { return $null }
    $start = [Diagnostics.ProcessStartInfo]::new('gh')
    foreach ($arg in 'issue', 'list', '--state', 'open', '--limit', '100', '--json', 'number,title,labels,updatedAt') { $start.ArgumentList.Add($arg) }
    $start.WorkingDirectory = $rootPath
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $process = [Diagnostics.Process]::Start($start)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $null = $process.StandardError.ReadToEndAsync()
    # The session start hook has a 10s budget in total.
    if (-not $process.WaitForExit(4000)) { $process.Kill(); return $null }
    if ($process.ExitCode -ne 0) { return $null }
    return , @($stdout.Result | ConvertFrom-Json -DateKind String)
  } catch {
    return $null
  }
}

if ($Action -eq 'Overview') {
  $records = @()
  if ([IO.Directory]::Exists($handoffPath)) {
    foreach ($item in Get-ChildItem -LiteralPath $handoffPath -Directory) {
      if ($item.Name -cnotmatch '^[a-z0-9][a-z0-9_-]{0,63}$' -or
          ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
      $entry = Read-Checkpoint $item.FullName
      if ($null -ne $entry) { $records += @{ task = $item.Name; saved = [DateTimeOffset]$entry.saved_utc; entry = $entry } }
    }
  }
  $issues = if ($null -ne $Data -and $Data.ContainsKey('issues')) { , @($Data.issues) } else { Get-OpenIssues }
  # gh lists at most 100 open issues: a card missing from a full page may still be open.
  $openCards = if ($null -ne $issues -and @($issues).Count -lt 100) {
    $set = New-Object 'System.Collections.Generic.HashSet[int]'
    foreach ($issue in @($issues)) { [void]$set.Add([int]$issue.number) }
    , $set
  } else { $null }
  $branches = Get-BranchStates
  # A working checkpoint stays listed whatever its branch or card says: it still holds its paths.
  $live = @(foreach ($record in @($records | Sort-Object { $_.saved } -Descending)) {
      if ($record.entry.state -ceq 'working' -or -not (Get-CheckpointExpiry $record.entry $branches $openCards)) { $record }
    })
  $expired = $records.Count - $live.Count
  # Only the newest few live ones are checked for drift, so old checkpoints cost nothing.
  $checkpoints = @(foreach ($record in @($live | Select-Object -First 5)) {
      $entry = $record.entry
      $card = Get-CheckpointCard $entry
      $status = try {
        if (Test-OtherWorktree $entry.workspace) { 'other_worktree' }
        elseif (@(Get-Drift $entry.workspace (Get-Workspace @($entry.paths))).Count) { 'stale' } else { 'current' }
      } catch { 'unknown' }
      [ordered]@{
        task = $record.task; card = $(if ($card) { "#$card" } else { '' }); agent = $entry.agent; state = $entry.state; status = $status
        saved = $record.saved.ToLocalTime().ToString('MM-dd HH:mm'); next = Protect-PrintWorkSecretText ([string]$entry.next) 140
      }
    })

  $sessionsFile = Join-Path $handoffPath 'sessions.json'
  $sessionState = if ([IO.File]::Exists($sessionsFile)) { Get-State $sessionsFile }
  $sessions = @(if ($null -ne $sessionState -and $sessionState.ContainsKey('sessions')) {
      @($sessionState.sessions) | Where-Object { $_.agent -cne $ExcludeAgent -and $_.last_event -cne 'SessionStart' } |
        Select-Object -First 4 | ForEach-Object { [ordered]@{ agent = $_.agent; last_event = $_.last_event } }
    })

  $dirty = @(& git --literal-pathspecs -C $rootPath -c core.quotePath=false status --porcelain=v1 --untracked-files=all --no-renames 2>$null |
      Where-Object { $_.Length -gt 3 -and $_.Substring(3).Trim('"') -notmatch '^\.dev/' })

  $groups = [ordered]@{ doing = @(); needs_owner = @(); next = @() }
  if ($null -ne $issues) {
    $rows = @(foreach ($issue in $issues) {
        $names = @($issue.labels | ForEach-Object { $_.name })
        [pscustomobject]@{
          # Titles reach every session start, so redact and cap them like checkpoint notes.
          text = "#$($issue.number) $(Protect-PrintWorkSecretText ([string]$issue.title) 100)"; names = $names
          bug = [int]($names -contains 'type:bug'); updated = [DateTimeOffset]$issue.updatedAt
        }
      })
    $rows = @($rows | Sort-Object -Property @{ Expression = 'bug'; Descending = $true }, @{ Expression = 'updated'; Descending = $true })
    $groups.needs_owner = @($rows | Where-Object { $_.names -contains 'status:needs-owner' } | ForEach-Object text)
    $groups.doing = @($rows | Where-Object { $_.names -contains 'status:doing' -and $_.names -notcontains 'status:needs-owner' } | ForEach-Object text)
    $groups.next = @($rows | Where-Object {
        $_.names -notcontains 'status:doing' -and $_.names -notcontains 'status:needs-owner' -and
        $_.names -notcontains 'status:blocked' -and $_.names -notcontains 'type:adr'
      } | ForEach-Object text)
  }

  Show-Result ([ordered]@{
      status = 'ok'
      dirty_files = $dirty.Count
      checkpoints = $checkpoints
      expired_checkpoints = $expired
      sessions = $sessions
      issues_available = $null -ne $issues
      doing = $groups.doing
      needs_owner = $groups.needs_owner
      next = $groups.next
    })
  return
}

if ($Action -eq 'Digest') {
  $digestData = if ($null -ne $Data) { $Data } else { @{} }
  if ($digestData -isnot [System.Collections.IDictionary]) { $digestData = @{} }

  $sessionsFile = Join-Path $handoffPath 'sessions.json'
  $sessions = @()
  $sessItem = Get-Item -LiteralPath $sessionsFile -Force -ErrorAction SilentlyContinue
  if ($null -ne $sessItem -and (-not ($sessItem.Attributes -band [IO.FileAttributes]::ReparsePoint))) {
    $sessState = Get-State $sessionsFile
    if ($null -ne $sessState -and $sessState.ContainsKey('sessions') -and $null -ne $sessState['sessions']) {
      $sessions = @($sessState['sessions'] | Where-Object { $_ -is [System.Collections.IDictionary] -and $_.ContainsKey('agent') })
    }
  }

  $targetAgent = if ($digestData.ContainsKey('agent') -and $null -ne $digestData['agent']) { [string]$digestData['agent'] } else { '' }
  $excludeAgent = if ($ExcludeAgent) {
    $ExcludeAgent
  } elseif ($digestData.ContainsKey('exclude_agent') -and $null -ne $digestData['exclude_agent']) {
    [string]$digestData['exclude_agent']
  } else { '' }
  $selectedSession = $null
  if ($targetAgent) {
    $selectedSession = $sessions | Where-Object { [string]$_['agent'] -ceq $targetAgent } | Select-Object -First 1
  } else {
    $candidates = @(if ($excludeAgent) { $sessions | Where-Object { [string]$_['agent'] -cne $excludeAgent } } else { $sessions })
    $selectedSession = $candidates | Where-Object {
      $tpCand = if ($_.ContainsKey('transcript_path')) { [string]$_['transcript_path'] } else { '' }
      $evCand = if ($_.ContainsKey('last_event')) { [string]$_['last_event'] } else { '' }
      (Test-PrintWorkSafeTranscriptPath $tpCand) -and ($evCand -cne 'SessionStart')
    } | Select-Object -First 1
    if ($null -eq $selectedSession) {
      $selectedSession = $candidates | Where-Object {
        $tpCand = if ($_.ContainsKey('transcript_path')) { [string]$_['transcript_path'] } else { '' }
        Test-PrintWorkSafeTranscriptPath $tpCand
      } | Select-Object -First 1
    }
    if ($null -eq $selectedSession) {
      $selectedSession = $candidates | Select-Object -First 1
    }
  }

  $recentUserRequests = New-Object 'System.Collections.Generic.List[string]'
  $lastAssistantMessages = New-Object 'System.Collections.Generic.List[string]'
  $recentTouchedSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
  $recentTouchedFiles = New-Object 'System.Collections.Generic.List[string]'
  $recentToolErrors = New-Object 'System.Collections.Generic.List[string]'
  $transcriptRead = $false

  $tp = if ($null -ne $selectedSession -and $selectedSession.ContainsKey('transcript_path')) { [string]$selectedSession['transcript_path'] } else { '' }
  if (Test-PrintWorkSafeTranscriptPath $tp) {
    $transcriptRead = $true
    $entries = Read-PrintWorkNormalizedTranscript -TranscriptPath $tp -TailLines 800
    $mutatingTools = @('edit_file', 'write_file', 'Edit', 'Write', 'MultiEdit', 'replace_content', 'replace_in_files', 'replace_symbol_body', 'insert_after_symbol', 'insert_before_symbol', 'rename_symbol', 'safe_delete_symbol')
    foreach ($entry in $entries) {
      if ([string]$entry.Role -eq 'user') {
        $uTxt = ([string]$entry.Text).Trim()
        if ($uTxt -and $uTxt -notmatch '^(?i)PrintWork (?:agent ID|checkpoint due):') {
          [void]$recentUserRequests.Add((Protect-PrintWorkSecretText $uTxt 400))
        }
      } elseif ([string]$entry.Role -eq 'assistant') {
        $aTxt = ([string]$entry.Text).Trim()
        if ($aTxt) {
          [void]$lastAssistantMessages.Add((Protect-PrintWorkSecretText $aTxt 600))
        }
        foreach ($tc in @($entry.ToolCalls)) {
          if ($null -eq $tc -or -not $tc.Name) { continue }
          $tName = [string]$tc.Name
          $tArgs = $tc.Args
          if ($tName -eq 'call_mcp_tool' -and $null -ne $tArgs -and $tArgs.PSObject.Properties['ToolName']) {
            $mTool = [string]$tArgs.ToolName
            if ($mTool -in $mutatingTools -and $tArgs.PSObject.Properties['Arguments']) {
              $mArgs = $tArgs.Arguments
              if ($mArgs -is [string]) {
                try { $mArgs = $mArgs | ConvertFrom-Json } catch { $mArgs = $null }
              }
              $tName = $mTool
              $tArgs = $mArgs
            }
          } elseif ($tName -match '^mcp__(.+?)__(.+)$') {
            $tName = $Matches[2]
          }
          if ($tName -in $mutatingTools -and $null -ne $tArgs) {
            foreach ($prop in @('Path', 'TargetFile', 'RelativePath', 'relative_path', 'file_path', 'path')) {
              if ($tArgs.PSObject.Properties[$prop] -and $null -ne $tArgs.$prop) {
                $rel = Resolve-PrintWorkRepoRelPath -RawPath ([string]$tArgs.$prop) -RepoRoot $rootPath
                if ($rel -and (-not [IO.Path]::IsPathRooted($rel)) -and ($rel -notmatch '^(?:[A-Za-z]:/|\.\./)') -and $recentTouchedSet.Add($rel)) {
                  [void]$recentTouchedFiles.Add($rel)
                }
                break
              }
            }
          } elseif ($tName -in @('apply_patch', 'ApplyPatch') -and $null -ne $tArgs) {
            $pt = ''
            if ($tArgs -is [string]) {
              $pt = $tArgs
            } else {
              foreach ($pProp in @('patch', 'input', 'diff', 'content')) {
                if ($tArgs.PSObject.Properties[$pProp] -and $null -ne $tArgs.$pProp) {
                  $pt = [string]$tArgs.$pProp
                  break
                }
              }
            }
            foreach ($pm in [regex]::Matches($pt, '(?m)^\*\*\*\s+(?:Update|Add|Delete)\s+File:\s+(.+?)\s*$')) {
              $rel = Resolve-PrintWorkRepoRelPath -RawPath $pm.Groups[1].Value -RepoRoot $rootPath
              if ($rel -and (-not [IO.Path]::IsPathRooted($rel)) -and ($rel -notmatch '^(?:[A-Za-z]:/|\.\./)') -and $recentTouchedSet.Add($rel)) {
                [void]$recentTouchedFiles.Add($rel)
              }
            }
          }
        }
      }
      if ([bool]$entry.IsError -and (-not [bool]$entry.IsHookDenial)) {
        $errTxt = if ($entry.PSObject.Properties['ErrorText'] -and $entry.ErrorText) { [string]$entry.ErrorText } else { [string]$entry.Text }
        $cleanErr = Protect-PrintWorkSecretText $errTxt 300
        if ($cleanErr) { [void]$recentToolErrors.Add($cleanErr) }
      }
    }
  }

  $tailUsers = @(if ($recentUserRequests.Count -gt 5) { $recentUserRequests.GetRange($recentUserRequests.Count - 5, 5) } else { $recentUserRequests })
  $tailAssts = @(if ($lastAssistantMessages.Count -gt 3) { $lastAssistantMessages.GetRange($lastAssistantMessages.Count - 3, 3) } else { $lastAssistantMessages })
  $tailErrs = @(if ($recentToolErrors.Count -gt 5) { $recentToolErrors.GetRange($recentToolErrors.Count - 5, 5) } else { $recentToolErrors })

  $revInfo = @(Invoke-RepoGit @('rev-parse', 'HEAD', '--abbrev-ref', 'HEAD'))
  $gitStatusRaw = @(Invoke-RepoGit @('status', '--porcelain=v1', '--untracked-files=all', '--no-renames'))
  $dirtyFiles = @(foreach ($line in $gitStatusRaw) {
    if ($line.Length -gt 3) {
      $rel = $line.Substring(3).Trim().Trim('"').Replace('\', '/')
      if ($rel -and $rel -notmatch '^\.dev/') { $line.TrimEnd() }
    }
  })
  $diffStatRaw = @(& git --literal-pathspecs -C $rootPath -c core.quotePath=false diff --stat -- . ':!.dev' 2>$null)
  $diffStat = @(if ($LASTEXITCODE -eq 0) { $diffStatRaw | Select-Object -First 40 })

  $checkpoints = @()
  $digestBranches = Get-BranchStates
  if ([IO.Directory]::Exists($handoffPath)) {
    foreach ($item in Get-ChildItem -LiteralPath $handoffPath -Directory) {
      if ($item.Name -cnotmatch '^[a-z0-9][a-z0-9_-]{0,63}$' -or
          ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
      if ($Task -and $item.Name -cne $Task) { continue }
      $cp = Read-Checkpoint $item.FullName
      if ($null -eq $cp) { continue }
      $cpOther = Test-OtherWorktree $cp.workspace
      $cpDrift = @(if (-not $cpOther) { Get-Drift $cp.workspace (Get-Workspace @($cp.paths)) })
      $cpStatus = if ($cpOther) { 'other_worktree' } elseif ($cpDrift.Count) { 'stale' } elseif ($cp.state -eq 'waiting') { 'waiting' } else { 'current' }
      $checkpoints += [ordered]@{
        task = $item.Name
        agent = $cp.agent
        state = $cp.state
        status = $cpStatus
        revision = $cp.revision
        task_source = if ($cp.ContainsKey('task_source')) { $cp.task_source } else { '' }
        card = $(if (($cpCard = Get-CheckpointCard $cp)) { "#$cpCard" } else { '' })
        expired = Get-CheckpointExpiry $cp $digestBranches $null
        design_spec = if ($cp.ContainsKey('design_spec')) { $cp.design_spec } else { '' }
        done = Protect-PrintWorkSecretText ([string]$cp.done) 400
        next = Protect-PrintWorkSecretText ([string]$cp.next) 400
        drift = $cpDrift
      }
    }
  }

  $verifyInfo = $null
  $verifyStampPath = Assert-RelPath '.dev/runs/latest/verify-stamp.json' -Internal
  if ([IO.File]::Exists($verifyStampPath)) {
    try {
      $vObj = Get-Content -LiteralPath $verifyStampPath -Raw | ConvertFrom-Json
      $expectedVerifyFp = Get-PrintWorkVerifyFingerprint $rootPath
      $verifyInfo = [ordered]@{
        status = [string]$vObj.status
        scopes = if ($vObj.PSObject.Properties['scopes']) { @($vObj.scopes | ForEach-Object { [string]$_ }) } else { @() }
        fresh = ([string]$vObj.verifyFingerprint -eq $expectedVerifyFp)
      }
    } catch {
      $verifyInfo = [ordered]@{ status = 'unreadable'; scopes = @(); fresh = $false }
    }
  }

  $nextActions = New-Object 'System.Collections.Generic.List[string]'
  [void]$nextActions.Add('Run: gh issue list --label status:doing --state open')
  foreach ($cpItem in $checkpoints) {
    if ($cpItem.task_source -match '^gh:([1-9][0-9]*):') {
      [void]$nextActions.Add("Run: gh issue view $($Matches[1])")
    }
    if ($cpItem.state -in @('working', 'ready') -and $cpItem.status -ne 'other_worktree' -and -not $cpItem.expired) {
      [void]$nextActions.Add("To take over '$($cpItem.task)': '{`"agent`":`"<your_agent>`"}' | pwsh -File scripts/tooling/handoff.ps1 Resume -Task $($cpItem.task)")
    }
  }
  if (@($dirtyFiles | Where-Object { $_ -match '\.(rs|cs)$' }).Count -gt 0) {
    [void]$nextActions.Add('Survey dirty .rs/.cs files with Graphify and Serena MCP before editing')
  }

  $sessionSummary = if ($null -ne $selectedSession) {
    [ordered]@{
      agent = $selectedSession['agent']
      provider = $selectedSession['provider']
      last_event = if ($selectedSession.ContainsKey('last_event')) { $selectedSession['last_event'] } else { '' }
      last_error = if ($selectedSession.ContainsKey('last_error')) { Protect-PrintWorkSecretText ([string]$selectedSession['last_error']) 240 } else { '' }
      updated_utc = if ($selectedSession.ContainsKey('updated_utc')) { $selectedSession['updated_utc'] } else { '' }
      transcript_read = $transcriptRead
    }
  } else {
    $null
  }

  Show-Result ([ordered]@{
    status = 'ok'
    session = $sessionSummary
    transcript = [ordered]@{
      recent_user_requests = @($tailUsers)
      last_assistant_messages = @($tailAssts)
      recent_touched_files = @($recentTouchedFiles)
      recent_tool_errors = @($tailErrs)
    }
    workspace = [ordered]@{
      branch = if ($revInfo.Count -ge 2) { $revInfo[1] } else { '' }
      head = if ($revInfo.Count -ge 1) { $revInfo[0] } else { '' }
      dirty_files = @($dirtyFiles)
      diff_stat = @($diffStat)
    }
    checkpoints = @($checkpoints)
    verify = $verifyInfo
    next_actions = @($nextActions)
  })
  return
}

if (-not $Task -or $Task -cnotmatch '^[a-z0-9][a-z0-9_-]{0,63}$') { throw 'A lowercase task identifier is required' }
$directory = Assert-RelPath ".dev/handoff/$Task" -Internal -Base $sharedRoot
$checkpointFile = Assert-RelPath ".dev/handoff/$Task/checkpoint.json" -Internal -Base $sharedRoot
$observationFile = Assert-RelPath ".dev/handoff/$Task/observation.json" -Internal -Base $sharedRoot
$lockFile = Assert-RelPath ".dev/handoff/$Task/write.lock" -Internal -Base $sharedRoot
if ($Action -eq 'Check') {
  $record = Read-Checkpoint $directory
  if ($null -eq $record) {
    Show-Result @{ task = $Task; status = 'missing' }
    return
  }
  $otherTree = Test-OtherWorktree $record.workspace
  $drift = @(if (-not $otherTree) { Get-Drift $record.workspace (Get-Workspace @($record.paths)) })
  $status = if ($otherTree) { 'other_worktree' } elseif ($drift.Count) { 'stale' } elseif ($record.state -eq 'waiting') { 'waiting' } else { 'current' }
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
    # A new gh task_source moves the card, so the saved card is inherited only when neither is given.
    if ((-not $Data.ContainsKey('card') -or $null -eq $Data['card']) -and
        -not ($Data.ContainsKey('task_source') -and [string]$Data['task_source'] -match '^gh:')) {
      $Data['card'] = if ($record.ContainsKey('card')) { $record['card'] } else { $null }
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
      # A card given now wins, then the issue of a task_source given now, then the card saved before.
      $card = if ($Data.ContainsKey('card') -and $null -ne $Data['card'] -and ([string]$Data['card']).Trim()) {
        ([string]$Data['card']).Trim()
      } elseif ($Data.ContainsKey('task_source') -and [string]$Data['task_source'] -match '^gh:([1-9][0-9]*):') {
        "#$($Matches[1])"
      } elseif ($null -ne $record -and $record.ContainsKey('card') -and [string]$record['card']) {
        [string]$record['card']
      } elseif ($taskSource -match '^gh:([1-9][0-9]*):') { "#$($Matches[1])" } else { '' }
      if ($card -cmatch '^[1-9][0-9]*$') { $card = "#$card" }
      if ($card -and $card -cnotmatch '^#[1-9][0-9]{0,8}$') { throw "Invalid card '$card'; expected '#<issue number>'" }
      if ($card -and $taskSource -match '^gh:([1-9][0-9]*):' -and $card -cne "#$($Matches[1])") {
        throw "Card '$card' does not match the issue of task_source '$taskSource'"
      }
      if ($taskSource -and $taskSource -cnotmatch '^(gh:[1-9][0-9]*:doing:[A-Za-z0-9._@-]{2,64}|notion:[A-Za-z0-9-]{8,64}:doing:[A-Za-z0-9._@-]{2,64}|owner_direct(:[^\r\n]{1,200})?)$') {
        throw "Invalid task_source '$taskSource'; expected 'gh:<issue>:doing:<assignee>' or 'owner_direct[:note]'"
      }
      if ($Data.recipient -and $Data.recipient -cnotmatch '^(codex|claude|gemini)(:[A-Za-z0-9_-]{1,128})?$') {
        throw 'Invalid handoff recipient'
      }
      if ($Data.state -cnotin @('working', 'ready', 'waiting') -or
          $Data.reason -cnotin @('start', 'milestone', 'before_long_work', 'handoff', 'quota', 'timer', 'stop', 'resume')) {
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
        card = $card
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
      if ($Data.ContainsKey('expected_revision') -and $null -ne $Data['expected_revision']) {
        Assert-Revision $record
      }
      $resumingWaiting = $record.state -eq 'waiting'
      $waitingBlocker = if ($record.ContainsKey('blocker') -and $null -ne $record['blocker']) { [string]$record['blocker'] } else { '' }
      $waitingApproval = if ($record.ContainsKey('approval') -and $null -ne $record['approval']) { ([string]$record['approval']).Trim() } else { '' }
      $newApproval = if ($Data.ContainsKey('approval') -and $null -ne $Data['approval']) { ([string]$Data['approval']).Trim() } else { '' }
      if ($newApproval) {
        Assert-Text $newApproval 'approval' -MinLength 8 -Substantive
      }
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
      if ($record.state -eq 'working' -and $Data.ContainsKey('prior_agent_stopped') -and
          ($Data['prior_agent_stopped'] -is [bool]) -and (-not $Data.prior_agent_stopped)) {
        throw 'The previous agent still owns the task'
      }
      $resumePaths = @($record.paths | ForEach-Object { [string]$_ })
      $resumeTs = if ($record.ContainsKey('task_source') -and $null -ne $record['task_source']) { [string]$record['task_source'] } else { '' }
      $resumeDs = if ($record.ContainsKey('design_spec') -and $null -ne $record['design_spec']) { [string]$record['design_spec'] } else { '' }
      $resumeAp = if ($newApproval) { $newApproval } elseif ($record.ContainsKey('approval') -and $null -ne $record['approval']) { [string]$record['approval'] } else { '' }
      Assert-Level1Requirements $resumePaths $resumeTs $resumeDs $resumeAp
      $resumeZones = @($resumePaths | ForEach-Object { Get-PrintWorkSensitiveZone $_ } | Where-Object { $_ } | Sort-Object -Unique)
      Assert-NoActiveCollision $handoffPath $Task $resumePaths $resumeZones
      $workspace = Get-Workspace @($record.paths)
      $drift = @(Get-Drift $record.workspace $workspace)
      if ($record.workspace.worktree -ne $workspace.worktree) { throw 'The checkpoint belongs to a different worktree' }
      if ($drift.Count -and $Data.ContainsKey('reconciled') -and
          ($Data['reconciled'] -is [bool]) -and (-not $Data['reconciled'])) {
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
      $quotaLow = ($quota.five_hour_used_percent -ge 80 -or $quota.weekly_used_percent -ge 80)
      $trigger = 'none'
      if ($warning) {
        if (-not ($recent -and $previous.trigger -eq 'quota_warning' -and
            ($now - [DateTimeOffset]$previous.observed_utc).TotalMinutes -lt 20)) {
          $trigger = 'quota_warning'
        }
      } elseif ($Data['interrupted'] -is [bool] -and $Data['interrupted']) {
        $trigger = 'interrupted'
      } elseif ($quotaLow) {
        if (-not ($recent -and $previous.trigger -eq 'quota_low' -and
            ($now - [DateTimeOffset]$previous.observed_utc).TotalMinutes -lt 20)) {
          $trigger = 'quota_low'
        }
      }
      $lastObserved = [DateTimeOffset]$record.saved_utc
      if ($recent) { $lastObserved = [DateTimeOffset]$previous.observed_utc }
      $elapsed = ($now - $lastObserved).TotalMinutes
      if ($trigger -eq 'none' -and ($null -eq $quota.five_hour_used_percent -or $null -eq $quota.weekly_used_percent) -and
          $elapsed -ge 20) { $trigger = 'timer' }
      $cleared = $trigger -eq 'none' -and $hasSample -and (-not $warning) -and (-not $quotaLow) -and $recent -and $previous.trigger -in @('quota_low', 'quota_warning')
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
