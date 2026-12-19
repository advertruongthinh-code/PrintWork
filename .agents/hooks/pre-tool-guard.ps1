[CmdletBinding()]
param(
  [ValidateSet('auto', 'gemini', 'codex', 'claude')]
  [string]$Provider = 'auto',
  [string]$Root = (Join-Path $PSScriptRoot "..\.."),
  [switch]$RefreshGraphify
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
# Refusal reasons may quote Vietnamese headings.
try { [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false) } catch { }

function Resolve-EffectiveProvider([object]$payloadObj, [string]$requested) {
  if ($requested -ne 'auto') {
    return $requested
  }
  if ($null -ne $payloadObj -and $payloadObj.PSObject.Properties['tool_name']) {
    return 'codex'
  }
  return 'gemini'
}

function Write-GuardDecision([string]$effProvider, [string]$decision, [string]$reason = "") {
  if ($RefreshGraphify) {
    $status = @{ decision = $decision; reason = $reason } | ConvertTo-Json -Compress
    $refreshRoot = try { (Resolve-Path -LiteralPath $Root).Path } catch { $Root }
    [IO.File]::WriteAllText((Join-Path (Join-Path $refreshRoot 'graphify-out') '.printwork-ast-refresh.log'), $status)
    if ($decision -ne 'allow') { exit 1 }
    exit 0
  }
  if ($effProvider -eq 'gemini') {
    if ($decision -eq 'allow') {
      Write-Output '{"decision":"allow"}'
    } else {
      $resp = @{ decision = "deny"; reason = $reason } | ConvertTo-Json -Compress
      Write-Output $resp
    }
  } else {
    if ($decision -eq 'allow') {
      Write-Output '{}'
    } else {
      $resp = @{
        decision           = "block"
        reason             = $reason
        hookSpecificOutput = @{
          hookEventName            = "PreToolUse"
          permissionDecision       = "deny"
          permissionDecisionReason = $reason
        }
      } | ConvertTo-Json -Depth 4 -Compress
      Write-Output $resp
    }
  }
  exit 0
}

# Phrases the owner types on their own line to enable/revoke cross-agent CLI calls for the current conversation
# (valid until superseded by a newer directive or the conversation ends; ADR #110).
# A hook "ask" is not used: in bypassPermissions mode it shows no prompt, so it would allow silently.
$ownerCliPhrase = "duy$([char]0x1EC7)t g$([char]0x1ECD)i CLI"
$ownerCliRevokePhrase = "d$([char]0x1EEB)ng g$([char]0x1ECD)i CLI"
$ownerCliRevokePhrases = @(
  "d$([char]0x1EEB)ng g$([char]0x1ECD)i CLI",
  "t$([char]0x1EAF)t g$([char]0x1ECD)i CLI",
  "h$([char]0x1EE7)y g$([char]0x1ECD)i CLI",
  "kh$([char]0x00F4)ng duy$([char]0x1EC7)t g$([char]0x1ECD)i CLI"
)
$ownerSshRootPhrase = "duy$([char]0x1EC7)t SSH root"
$ownerSshRootRevokePhrase = "d$([char]0x1EEB)ng SSH root"
$ownerSshRootRevokePhrases = @(
  "d$([char]0x1EEB)ng SSH root",
  "t$([char]0x1EAF)t SSH root",
  "h$([char]0x1EE7)y SSH root",
  "kh$([char]0x00F4)ng duy$([char]0x1EC7)t SSH root"
)
$ownerFablePhrase = "duy$([char]0x1EC7)t Fable"
# The hold label pauses auto-merge; only the owner decides that, one approval per label call (ADR #150).
$ownerHoldPhrase = "duy$([char]0x1EC7)t g$([char]0x1EAF)n hold"
# The owner can switch the ponytail gate off for a conversation and back on (ADR #156).
$ownerPonytailOffPhrase = "t$([char]0x1EAF)t ponytail"
$ownerPonytailOnPhrase = "b$([char]0x1EAD)t ponytail"

function Get-OwnerDirectiveInText([string]$rawText, [string]$allowPhrase, [string[]]$revokePhrases) {
  if ([string]::IsNullOrWhiteSpace($rawText)) { return '' }
  $msg = $rawText.Normalize([Text.NormalizationForm]::FormC)
  $ownLines = @($msg -split '\r?\n' | Where-Object { $_ -notmatch '^\s*(?:>|<!--)' })
  $state = ''
  foreach ($ln in $ownLines) {
    $matchedRevoke = $false
    foreach ($rp in $revokePhrases) {
      if ($ln -match ('(?i)^\s*' + [regex]::Escape($rp) + '\s*[.!]*\s*$')) {
        $state = 'deny'
        $matchedRevoke = $true
        break
      }
    }
    if (-not $matchedRevoke -and $ln -match ('(?i)^\s*' + [regex]::Escape($allowPhrase) + '\s*[.!]*\s*$')) {
      $state = 'allow'
    }
  }
  return $state
}

# Conversation-scoped owner approval across Claude, Codex, and Antigravity (ADR #110, ADR #119).
# Returns $true iff the latest owner directive in this conversation enables the action and no revoke supersedes it.
$script:OwnerApprovalWhy = ''
# Owner decision (#144): when the call's own line is not on disk yet (the app writes the line of the only tool call
# of a turn after PreToolUse), walk up from the last whole entry instead. That entry is the parent the pending call
# will chain to. Trade-off accepted by the owner: a line appended to the end becomes the start of the walk, so the
# anti-forgery guarantee now rests on the transcript-write block below, not on the tool_use anchor alone.
function Get-TailAnchorIndex([hashtable]$Lines, [hashtable]$ByUuid) {
  foreach ($k in @($Lines.Keys | Sort-Object -Descending)) {
    $e = $null
    try { $e = $Lines[$k] | ConvertFrom-Json -Depth 64 } catch { continue }
    $u = [string](Get-JsonProp $e 'uuid')
    if ($u -and $ByUuid.ContainsKey($u) -and $ByUuid[$u] -eq $k) { return [int]$k }
    return -1
  }
  return -1
}

function Test-OwnerDirective([object]$payloadObj, [string]$providerName, [string]$allowPhrase, [string[]]$revokePhrases) {
  # Names the branch that refused, so a denial can say why instead of only quoting the phrase.
  $script:OwnerApprovalWhy = 'no-directive'
  $path = [string](Get-JsonProp $payloadObj 'transcript_path')
  if ([string]::IsNullOrWhiteSpace($path)) { $path = [string](Get-JsonProp $payloadObj 'transcriptPath') }
  if ([string]::IsNullOrWhiteSpace($path)) { $script:OwnerApprovalWhy = 'no-transcript-path' }
  elseif (-not (Test-Path -LiteralPath $path -PathType Leaf)) { $script:OwnerApprovalWhy = 'transcript-missing' }
  elseif ($providerName -eq 'claude' -and [string]::IsNullOrWhiteSpace([string](Get-JsonProp $payloadObj 'tool_use_id'))) { $script:OwnerApprovalWhy = 'no-tool-use-id' }
  if ([string]::IsNullOrWhiteSpace($path) -and $providerName -eq 'gemini') {
    $cid = [string](Get-JsonProp $payloadObj 'conversationId')
    if ($cid -match '^[0-9A-Fa-f-]{8,64}$') {
      $cand = Join-Path $HOME (".gemini\antigravity\brain\$cid\.system_generated\logs\transcript.jsonl")
      if (Test-Path -LiteralPath $cand -PathType Leaf) { $path = $cand }
    }
  }
  if ([string]::IsNullOrWhiteSpace($path) -or -not (Test-Path -LiteralPath $path -PathType Leaf)) { return $false }
  $clock = [Diagnostics.Stopwatch]::StartNew()
  $budget = [TimeSpan]::FromSeconds(10)
  try {
    if ((Get-Item -LiteralPath $path).Length -gt 1GB) { return $false }
    if ($providerName -eq 'claude') {
      $callId = [string](Get-JsonProp $payloadObj 'tool_use_id')
      if ([string]::IsNullOrWhiteSpace($callId)) { return $false }
      $uuidRx = [regex]'"uuid":"([0-9A-Fa-f-]{8,64})"'
      $lines = @{}; $byUuid = @{}; $startIdx = -1; $i = -1
      # The app can write the assistant line holding this tool_use after the hook starts, so the first call of a
      # message may not be on disk yet. Re-read a few times before concluding the call is missing (issue #144).
      for ($attempt = 0; $attempt -lt 4 -and $startIdx -lt 0; $attempt++) {
      if ($attempt -gt 0) { Start-Sleep -Milliseconds 250 }
      $lines = @{}; $byUuid = @{}; $startIdx = -1; $i = -1
      # Open shared and dispose on every exit: ReadLines left the file locked after a break, which blocked the app's own append.
      $rdr = [IO.StreamReader]::new([IO.FileStream]::new($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]'ReadWrite,Delete'))
      try {
      while ($null -ne ($text = $rdr.ReadLine())) {
        $i++
        if (($i % 2000) -eq 0 -and $clock.Elapsed -gt $budget) { return $false }
        if ($text.IndexOf('"uuid":"', [StringComparison]::Ordinal) -lt 0) { continue }
        $lines[$i] = $text
        $n = 0
        foreach ($m in $uuidRx.Matches($text)) {
          if ((++$n % 2000) -eq 0 -and $clock.Elapsed -gt $budget) { return $false }
          if (-not $byUuid.ContainsKey($m.Groups[1].Value)) { $byUuid[$m.Groups[1].Value] = $i }
        }
        if ($startIdx -lt 0 -and $text.IndexOf($callId, [StringComparison]::Ordinal) -ge 0) {
          # A line the app is still writing is cut off: stop this pass (not skip the line, a later copy of the id must not
          # become the start) and let the next pass read it whole.
          try { $entry = $text | ConvertFrom-Json -Depth 64 } catch { $startIdx = -1; break }
          $content = Get-JsonProp (Get-JsonProp $entry 'message') 'content'
          if ([string](Get-JsonProp $entry 'type') -eq 'assistant' -and @($content | Where-Object { [string](Get-JsonProp $_ 'type') -eq 'tool_use' -and [string](Get-JsonProp $_ 'id') -eq $callId }).Count) { $startIdx = $i }
        }
      }
      } finally { $rdr.Dispose() }
      }
      if ($startIdx -lt 0) { $startIdx = Get-TailAnchorIndex $lines $byUuid }
      if ($startIdx -lt 0) { $script:OwnerApprovalWhy = 'tool-call-not-in-transcript'; return $false }
      $idx = $startIdx
      $seenOrigin = $false
      while ($idx -ge 0) {
        if ($clock.Elapsed -gt $budget) { return $false }
        $entry = $lines[$idx] | ConvertFrom-Json -Depth 64
        $uuid = [string](Get-JsonProp $entry 'uuid')
        if (-not $uuid -or $byUuid[$uuid] -ne $idx) { return $false }
        $type = [string](Get-JsonProp $entry 'type')
        if ($type -eq 'user' -and $null -ne (Get-JsonProp $entry 'origin')) {
          $kind = [string](Get-JsonProp (Get-JsonProp $entry 'origin') 'kind')
          if ($kind -ne 'human') {
            if (-not $seenOrigin) { return $false }
          } else {
            $seenOrigin = $true
            $content = Get-JsonProp (Get-JsonProp $entry 'message') 'content'
            $uText = if ($content -is [string]) { $content } else { (@($content) | Where-Object { [string](Get-JsonProp $_ 'type') -eq 'text' } | ForEach-Object { [string]$_.text }) -join "`n" }
            $dir = Get-OwnerDirectiveInText $uText $allowPhrase $revokePhrases
            if ($dir -eq 'deny') { return $false }
            if ($dir -eq 'allow') { return $true }
          }
        } elseif ($type -eq 'attachment') {
          $att = Get-JsonProp $entry 'attachment'
          $origin = Get-JsonProp $att 'origin'
          if ($null -ne $origin) {
            if ([string](Get-JsonProp $origin 'kind') -eq 'human' -and [string](Get-JsonProp $att 'type') -eq 'queued_command') {
              $seenOrigin = $true
              $dir = Get-OwnerDirectiveInText ([string](Get-JsonProp $att 'prompt')) $allowPhrase $revokePhrases
              if ($dir -eq 'deny') { return $false }
              if ($dir -eq 'allow') { return $true }
            } elseif (-not $seenOrigin) {
              return $false
            }
          }
        }
        $parent = [string](Get-JsonProp $entry 'parentUuid')
        if (-not $parent) { $parent = [string](Get-JsonProp $entry 'logicalParentUuid') }
        $next = if ($parent -and $byUuid.ContainsKey($parent)) { $byUuid[$parent] } else { -1 }
        $idx = if ($next -lt $idx) { $next } else { -1 }
      }
      $script:OwnerApprovalWhy = 'chain-ended-without-directive'
      return $false
    }
    if ($providerName -eq 'gemini') {
      $allowed = $false
      $i = 0
      foreach ($text in [IO.File]::ReadLines($path)) {
        if ((++$i % 2000) -eq 0 -and $clock.Elapsed -gt $budget) { return $false }
        if ($text.IndexOf('USER_EXPLICIT', [StringComparison]::Ordinal) -lt 0) { continue }
        $entry = $null
        try { $entry = $text | ConvertFrom-Json -Depth 16 } catch { continue }
        if ([string](Get-JsonProp $entry 'source') -ne 'USER_EXPLICIT') { continue }
        $body = [string](Get-JsonProp $entry 'content')
        $reqMatch = [regex]::Match($body, '(?s)<USER_REQUEST>\r?\n?(.*?)\r?\n?</USER_REQUEST>')
        if ($reqMatch.Success) { $body = $reqMatch.Groups[1].Value }
        $dir = Get-OwnerDirectiveInText $body $allowPhrase $revokePhrases
        if ($dir -eq 'allow') { $allowed = $true }
        elseif ($dir -eq 'deny') { $allowed = $false }
      }
      return $allowed
    }
    if ($providerName -eq 'codex') {
      $allowed = $false
      $i = 0
      foreach ($text in [IO.File]::ReadLines($path)) {
        if ((++$i % 2000) -eq 0 -and $clock.Elapsed -gt $budget) { return $false }
        if ($text.IndexOf('user_message', [StringComparison]::Ordinal) -lt 0) { continue }
        $entry = $null
        try { $entry = $text | ConvertFrom-Json -Depth 16 } catch { continue }
        if ([string](Get-JsonProp $entry 'type') -ne 'event_msg') { continue }
        $pl = Get-JsonProp $entry 'payload'
        if ([string](Get-JsonProp $pl 'type') -ne 'user_message') { continue }
        $dir = Get-OwnerDirectiveInText ([string](Get-JsonProp $pl 'message')) $allowPhrase $revokePhrases
        if ($dir -eq 'allow') { $allowed = $true }
        elseif ($dir -eq 'deny') { $allowed = $false }
      }
      return $allowed
    }
  } catch { return $false }
  return $false
}

function Get-JsonProp([object]$obj, [string]$name) {
  if ($null -ne $obj -and $obj -isnot [string] -and $obj.PSObject.Properties[$name]) { return $obj.$name }
  return $null
}

# The owner's message, if the nearest message with an origin above this tool call is one the owner typed.
# It walks the parentUuid chain up from the entry holding this call's tool_use_id, so a line appended to the
# end of the transcript is never on it. A message from another session or a notification ends the approval.
# The first line with a given uuid or tool_use id wins and a parent must sit on an earlier line than its child,
# so an appended copy cannot replace or stand in for a real ancestor, even one whose own line failed to parse.
# Any read or parse error, a missing tool_use_id, a broken chain or running out of time counts as none.
# shortcut: a line rewritten in the middle of the transcript still passes; needs a signed transcript to close.
function Get-LastOwnerMessage([object]$payloadObj) {
  $path = [string](Get-JsonProp $payloadObj 'transcript_path')
  $callId = [string](Get-JsonProp $payloadObj 'tool_use_id')
  if ([string]::IsNullOrWhiteSpace($path) -or [string]::IsNullOrWhiteSpace($callId) -or -not (Test-Path -LiteralPath $path -PathType Leaf)) { return $null }
  # A hook past its timeout does not block, so the walk has its own budget and running out counts as no approval.
  $clock = [Diagnostics.Stopwatch]::StartNew()
  $budget = [TimeSpan]::FromSeconds(10)
  try {
    # shortcut: a transcript over 1 GB is not read (counts as no approval), keeps memory bounded; raise it if sessions grow that large.
    if ((Get-Item -LiteralPath $path).Length -gt 1GB) { return $null }
    # Stream the file under the clock and keep only lines that carry a uuid: a line without one cannot be on the chain.
    # Lines are indexed by the uuids they mention without parsing them all; a line is parsed only when the walk reaches it,
    # and its parsed uuid must match, so a line that only quotes a uuid is rejected there.
    $uuidRx = [regex]'"uuid":"([0-9A-Fa-f-]{8,64})"'
    $lines = @{}; $byUuid = @{}; $startIdx = -1; $i = -1
    # The assistant line holding this tool_use can land on disk after the hook starts; re-read briefly (issue #144).
    for ($attempt = 0; $attempt -lt 4 -and $startIdx -lt 0; $attempt++) {
    if ($attempt -gt 0) { Start-Sleep -Milliseconds 250 }
    $lines = @{}; $byUuid = @{}; $startIdx = -1; $i = -1
    # Open shared and dispose on every exit: ReadLines left the file locked after a break, which blocked the app's own append.
    $rdr = [IO.StreamReader]::new([IO.FileStream]::new($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]'ReadWrite,Delete'))
    try {
    while ($null -ne ($text = $rdr.ReadLine())) {
      $i++
      if (($i % 2000) -eq 0 -and $clock.Elapsed -gt $budget) { return $null }
      if ($text.IndexOf('"uuid":"', [StringComparison]::Ordinal) -lt 0) { continue }
      $lines[$i] = $text
      $n = 0
      foreach ($m in $uuidRx.Matches($text)) {
        # One huge line can hold millions of matches, so the clock is checked inside the line too.
        if ((++$n % 2000) -eq 0 -and $clock.Elapsed -gt $budget) { return $null }
        if (-not $byUuid.ContainsKey($m.Groups[1].Value)) { $byUuid[$m.Groups[1].Value] = $i }
      }
      if ($startIdx -lt 0 -and $text.IndexOf($callId, [StringComparison]::Ordinal) -ge 0) {
        # A line the app is still writing is cut off: stop this pass and let the next pass read it whole.
        try { $entry = $text | ConvertFrom-Json -Depth 64 } catch { $startIdx = -1; break }
        $content = Get-JsonProp (Get-JsonProp $entry 'message') 'content'
        if ([string](Get-JsonProp $entry 'type') -eq 'assistant' -and @($content | Where-Object { [string](Get-JsonProp $_ 'type') -eq 'tool_use' -and [string](Get-JsonProp $_ 'id') -eq $callId }).Count) { $startIdx = $i }
      }
    }
    } finally { $rdr.Dispose() }
    }
    if ($startIdx -lt 0) { $startIdx = Get-TailAnchorIndex $lines $byUuid }
    $idx = $startIdx
    while ($idx -ge 0) {
      if ($clock.Elapsed -gt $budget) { return $null }
      $entry = $lines[$idx] | ConvertFrom-Json -Depth 64
      $uuid = [string](Get-JsonProp $entry 'uuid')
      if (-not $uuid -or $byUuid[$uuid] -ne $idx) { return $null }
      $type = [string](Get-JsonProp $entry 'type')
      if ($type -eq 'user' -and $null -ne (Get-JsonProp $entry 'origin')) {
        if ([string](Get-JsonProp (Get-JsonProp $entry 'origin') 'kind') -ne 'human') { return $null }
        $content = Get-JsonProp (Get-JsonProp $entry 'message') 'content'
        $text = if ($content -is [string]) { $content } else { (@($content) | Where-Object { [string](Get-JsonProp $_ 'type') -eq 'text' } | ForEach-Object { [string]$_.text }) -join "`n" }
        return [pscustomobject]@{ Text = $text; Id = $uuid }
      }
      if ($type -eq 'attachment') {
        $att = Get-JsonProp $entry 'attachment'
        $origin = Get-JsonProp $att 'origin'
        if ($null -ne $origin) {
          if ([string](Get-JsonProp $origin 'kind') -eq 'human' -and [string](Get-JsonProp $att 'type') -eq 'queued_command') { return [pscustomobject]@{ Text = [string](Get-JsonProp $att 'prompt'); Id = $uuid } }
          return $null
        }
      }
      # A compaction boundary has no parentUuid; logicalParentUuid links it to the conversation before it.
      $parent = [string](Get-JsonProp $entry 'parentUuid')
      if (-not $parent) { $parent = [string](Get-JsonProp $entry 'logicalParentUuid') }
      # A parent is always written before its child; one found on a later line was appended, so the chain breaks there.
      $next = if ($parent -and $byUuid.ContainsKey($parent)) { $byUuid[$parent] } else { -1 }
      $idx = if ($next -lt $idx) { $next } else { -1 }
    }
  } catch { return $null }
  return $null
}

# The owner approves in their own words; a quoted line of a reply-with-quote is the agent's text, not theirs.
# With -OneShot the approval is spent on first use: a marker named after the owner's message is created once.
function Test-OwnerApproved([object]$payloadObj, [string]$phrase, [string]$OneShot = '') {
  $owner = Get-LastOwnerMessage $payloadObj
  if ($null -eq $owner -or [string]::IsNullOrEmpty($owner.Text)) { return $false }
  $msg = $owner.Text.Normalize([Text.NormalizationForm]::FormC)
  $own = @($msg -split '\r?\n' | Where-Object { $_ -notmatch '^\s*(?:>|<!--)' }) -join "`n"
  if ($own -notmatch ('(?im)^\s*' + [regex]::Escape($phrase) + '\s*[.!]*\s*$')) { return $false }
  if (-not $OneShot) { return $true }
  if ($owner.Id -notmatch '^[0-9A-Za-z-]{8,64}$') { return $false }
  try {
    # The git common dir is shared by every worktree, so one approval cannot be spent once per checkout.
    $common = & git -C $Root rev-parse --path-format=absolute --git-common-dir 2>$null
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace([string]$common)) { return $false }
    $dir = Join-Path ([string]$common).Trim() 'printwork-approvals'
    [void][IO.Directory]::CreateDirectory($dir)
    ([IO.File]::Open((Join-Path $dir "$OneShot-$($owner.Id)"), [IO.FileMode]::CreateNew)).Dispose()
    return $true
  } catch { return $false }
}

function Unquote-ArgString([object]$rawVal) {
  if ($null -eq $rawVal) {
    return ""
  }
  $s = [string]$rawVal
  if ($s.Length -ge 2 -and $s.StartsWith('"') -and $s.EndsWith('"')) {
    try {
      $unquoted = $s | ConvertFrom-Json
      if ($null -ne $unquoted) {
        return [string]$unquoted
      }
    } catch {
      return $s.Trim('"')
    }
  }
  return $s
}

function Normalize-McpServerName([object]$name) {
  $n = (Unquote-ArgString $name).ToLowerInvariant()
  if ($n -match '(?:^|_)graphify$') { return 'graphify' }
  if ($n -match '(?:^|_)serena$') { return 'serena' }
  return $n
}

function Parse-JsonIfString([object]$rawVal) {
  if ($null -eq $rawVal) {
    return $null
  }
  if ($rawVal -is [string]) {
    $s = Unquote-ArgString $rawVal
    if ([string]::IsNullOrWhiteSpace($s)) {
      return $null
    }
    try {
      return ($s | ConvertFrom-Json)
    } catch {
      return $null
    }
  }
  return $rawVal
}

function Normalize-RepoRelPath([string]$rawPath, [string]$repoRoot, [string]$workingDirectory = '') {
  $u = Unquote-ArgString $rawPath
  if (Get-Command Resolve-PrintWorkRepoRelPath -ErrorAction SilentlyContinue) {
    return Resolve-PrintWorkRepoRelPath -RawPath $u -RepoRoot $repoRoot -WorkingDirectory $workingDirectory
  }
  return ($u.Replace('\', '/').Trim() -replace '/+', '/')
}

function Get-PatchPaths([object]$patchArgs) {
  $patchText = ""
  if ($patchArgs -is [string]) {
    $patchText = $patchArgs
  } elseif ($null -ne $patchArgs) {
    foreach ($patchProp in @('command', 'patch', 'input', 'diff', 'content')) {
      if ($patchArgs.PSObject.Properties[$patchProp]) {
        $patchText = Unquote-ArgString $patchArgs.$patchProp
        break
      }
    }
  }
  foreach ($match in [regex]::Matches($patchText, '(?m)^\*\*\*\s+(?:(?:Update|Add|Delete)\s+File|Move\s+to):\s+(.+?)\s*$')) {
    $match.Groups[1].Value
  }
}

$stdinReader = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), [System.Text.Encoding]::UTF8)
$raw = if ($RefreshGraphify) { '{"tool_name":"mcp__graphify__query_graph"}' } else { $stdinReader.ReadToEnd() }
if ([string]::IsNullOrWhiteSpace($raw)) {
  Write-GuardDecision (Resolve-EffectiveProvider $null $Provider) 'allow'
}

try {
  $payload = $raw | ConvertFrom-Json
} catch {
  Write-GuardDecision (Resolve-EffectiveProvider $null $Provider) 'allow'
}

$effProvider = Resolve-EffectiveProvider $payload $Provider
$root = (Resolve-Path -LiteralPath $Root).Path
$fpHelper = Join-Path $root "scripts\tooling\compute-fingerprints.ps1"
if (-not (Test-Path -LiteralPath $fpHelper -PathType Leaf)) {
  $fpHelper = Join-Path $PSScriptRoot "..\..\scripts\tooling\compute-fingerprints.ps1"
}
$fingerprintHelperFailed = $false
if (Test-Path -LiteralPath $fpHelper -PathType Leaf) {
  try {
    . $fpHelper
  } catch {
    $fingerprintHelperFailed = $true
  }
}

$toolName = ""
$argsObj = $null
if ($payload.PSObject.Properties['toolCall'] -and $null -ne $payload.toolCall) {
  if ($payload.toolCall.PSObject.Properties['name']) {
    $toolName = [string]$payload.toolCall.name
  }
  if ($payload.toolCall.PSObject.Properties['args']) {
    $argsObj = $payload.toolCall.args
  }
} elseif ($payload.PSObject.Properties['tool_name']) {
  $toolName = [string]$payload.tool_name
  if ($payload.PSObject.Properties['tool_input']) {
    $argsObj = $payload.tool_input
  }
}

$mcpServer = ""
$mcpTool = ""
$mcpArgs = $null
if ($toolName -eq 'call_mcp_tool' -and $null -ne $argsObj) {
  if ($argsObj.PSObject.Properties['ServerName']) {
    $mcpServer = Normalize-McpServerName $argsObj.ServerName
  }
  if ($argsObj.PSObject.Properties['ToolName']) {
    $mcpTool = Unquote-ArgString $argsObj.ToolName
  }
  if ($argsObj.PSObject.Properties['Arguments']) {
    $mcpArgs = Parse-JsonIfString $argsObj.Arguments
  }
} elseif ($toolName -match '^mcp__(.+?)__(.+)$') {
  $mcpServer = Normalize-McpServerName $Matches[1]
  $mcpTool = $Matches[2]
  $mcpArgs = $argsObj
}

$cmd = ""
if ($null -ne $argsObj) {
  foreach ($cmdProp in @('CommandLine', 'command', 'cmd')) {
    if ($argsObj.PSObject.Properties[$cmdProp]) {
      $cmd = Unquote-ArgString $argsObj.$cmdProp
      break
    }
  }
}

$executablePattern = '(?:"(?:[^"\r\n]*[/\\])?{0}"|''(?:[^''\r\n]*[/\\])?{0}''|(?:[^\s"'';&|]*[/\\])?{0})'

# 1. Shell safety rules and commit/push verify-stamp gate.
if ($toolName -in @('', 'Bash', 'PowerShell', 'run_command', 'exec_command', 'shell_command', 'shell', 'mcp__terminal__run_in_terminal') -and
    -not [string]::IsNullOrWhiteSpace($cmd)) {
  # A command may start a line or statement, a script block, a variable assignment or a subexpression.
  $gitStart = '(?m)(?:^|[;&|\r\n{]|\$[\w:.]+\s*=|[$@]\()\s*&?\s*' + ($executablePattern -f 'git(?:\.exe)?')
  function Remove-ShellComments([string]$Text, [switch]$PowerShell) {
    # '<#.*?#>' rescans to the end of the text from every opener that never closes, so many openers after the last
    # '#>' cost openers x length and push the guard near its regex timeouts on a loaded machine. Such text has no
    # closing '#>' for them anyway: refuse it in linear time (fail closed) instead of scanning.
    # Ordinal: a culture-aware search skips '<#' followed by a combining mark, which the regex still sees.
    $lastClose = $Text.LastIndexOf('#>', [StringComparison]::Ordinal)
    $open = $Text.IndexOf('<#', [Math]::Max(0, $lastClose), [StringComparison]::Ordinal)
    $unclosed = 0
    while ($open -ge 0 -and $unclosed -le 16) {
      $unclosed++
      $open = $Text.IndexOf('<#', $open + 2, [StringComparison]::Ordinal)
    }
    if ($unclosed -gt 16) { throw [FormatException]::new('PrintWork: unclosed block comments') }
    $dq = if ($PowerShell) { '"(?:`.|""|[^"`])*"' } else { '"(?:\\.|`.|[^"\\`])*"' }
    return [regex]::Replace($Text, "(?ms)'[^']*'|${dq}|<#.*?#>|(?<=^|[\s;&|({]|#>)#[^\r\n]*", {
      param($m)
      if ($m.Value.StartsWith('<#')) { return ' ' }
      if ($m.Value.StartsWith('#')) { return '' }
      return $m.Value
    }, [Text.RegularExpressions.RegexOptions]::None, [TimeSpan]::FromSeconds(2))
  }
  $gitVal = '(?:[^\s"'';&|\r\n]|"(?:\\(?="(?:\s|$|[;&|]))|\\.|`.|[^"\\`\r\n])*"|''[^''\r\n]*'')+'
  $gitValBash = '(?:\\[^\r\n]|[^\s"'';&|\\\r\n]|"(?:\\.|`.|[^"\\`\r\n])*"|''[^''\r\n]*'')+'
  $gitValPs = '(?:`[^\r\n]|[^\s"'';&|`\r\n]|"(?:`.|""|[^"`\r\n])*"|''[^''\r\n]*'')+'
  # Keep -[Cc]\s+$gitVal and -[a-zA-Z] separate: test-model-routing verifies repeated -c times out fail-closed.
  function Build-GitCmdPrefix([string]$valPat) {
    return $gitStart + "(?:\s+(?:-[Cc]\s+$valPat|-[Cc]$valPat|--(?:git-dir|work-tree|namespace|super-prefix|config-env)(?:\s+$valPat|=(?:$valPat)?)|--(?!(?:git-dir|work-tree|namespace|super-prefix|config-env)\b)[a-z0-9-]+(?:=(?:$valPat)?)?|-[a-zA-Z0-9]))*\s+"
  }
  $gitCmdPrefix = Build-GitCmdPrefix $gitVal
  $gitCmdPrefixBash = Build-GitCmdPrefix $gitValBash
  $gitCmdPrefixPs = Build-GitCmdPrefix $gitValPs
  # Strip comments outside quotes before joining line continuations so '# note \' cannot swallow the next line.
  try {
    $cleanCmd = Remove-ShellComments $cmd
    $psCleanCmd = Remove-ShellComments $cmd -PowerShell
  } catch [Text.RegularExpressions.RegexMatchTimeoutException] {
    Write-GuardDecision $effProvider 'deny' 'Blocked shell command: too long to check safely; split it or move the text into a file.'
  } catch [FormatException] {
    Write-GuardDecision $effProvider 'deny' 'Blocked shell command: more than 16 unclosed <# block comments; close them or move the text into a file.'
  }
  $normCmd = $cleanCmd -replace '[`\\][ \t]*\r?\n[ \t]*', ' '
  $psNormCmd = $psCleanCmd -replace '`[ \t]*\r?\n[ \t]*', ' '
  $gitPrefixes = @(@{ Prefix = $gitCmdPrefix; Val = $gitVal })
  if ($cmd.Contains('\"') -or $cmd.Contains("\'") -or ($cmd -match '\\[\s;&|]') -or ($normCmd -match '\\[\s;&|]')) { $gitPrefixes += @{ Prefix = $gitCmdPrefixBash; Val = $gitValBash } }
  if ($cmd.Contains('`') -or $cmd.Contains('""')) { $gitPrefixes += @{ Prefix = $gitCmdPrefixPs; Val = $gitValPs } }
  $expandSplitGitTokens = {
    param([string]$Text)
    $hasGitLike = $Text -match '(?i)g[\\`"'']*i[\\`"'']*t'
    return [regex]::Replace($Text, '(?:^|(?<=[\s;&|({<>=]))((?:[A-Za-z0-9_.\\/`=:-]|"(?:\\(?="(?:\s|$|[;&|]))|\\.|`.|[^"\\`\r\n])*"|''[^''\r\n]*'')+)(?=\s|$|[;&|)}<>])', {
        param($m)
        $raw = $m.Groups[1].Value
        if ($raw -notmatch '[\\`"'']') { return $m.Value }
        if ($hasGitLike) {
          if ($raw -match '^-[\\`"'']') {
            $script:obfuscatedGitFlag = $true
            return $m.Value
          }
          if ($raw.StartsWith('--') -and $raw.Contains('=')) {
            $lhsCheck = $raw.Substring(0, $raw.IndexOf('='))
            if ((($lhsCheck.Split('"').Count % 2) -eq 0) -or (($lhsCheck.Split("'").Count % 2) -eq 0)) {
              $script:obfuscatedGitFlag = $true
              return $m.Value
            }
          }
        }
        if ($raw -match '^"((?:\\(?="(?:\s|$|[;&|]))|\\.|`.|[^"\\`\r\n])*)"$') {
          $inner = $Matches[1]
          if ($inner -match '^(?i:(-[Cc])(.+))$') { return $Matches[1] + '"' + $Matches[2] + '"' }
          if ($inner -match '^(?i:(--[a-z0-9-]+=))(.*)$') { return $Matches[1] + '"' + $Matches[2] + '"' }
        } elseif ($raw -match '^''([^''\r\n]*)''$') {
          $inner = $Matches[1]
          if ($inner -match '^(?i:(-[Cc])(.+))$') { return $Matches[1] + "'" + $Matches[2] + "'" }
          if ($inner -match '^(?i:(--[a-z0-9-]+=))(.*)$') { return $Matches[1] + "'" + $Matches[2] + "'" }
        }
        if ($raw -match '^(?i:(["'']?-[Cc]["'']?)(["''].+))$') {
          $flagPart = $Matches[1]
          $valPart = $Matches[2]
          if ($flagPart -match '[`"'']') {
            return ($flagPart -replace '[`"'']', '') + $valPart
          }
        }
        $eqIdx = $raw.IndexOf('=')
        if ($eqIdx -gt 0) {
          $lhsRaw = $raw.Substring(0, $eqIdx)
          if ($lhsRaw -match '[\\`"'']') {
            $lhs = $lhsRaw -replace '[\\`"'']', ''
            if ($lhs -match '^(?i:--[a-z0-9-]+)$') { return $lhs + $raw.Substring($eqIdx) }
          }
        }
        $noQ = $raw -replace '[`"'']', ''
        if ($noQ -match '^(?i:-[Cc]\S+|--(?:git-dir|work-tree|namespace|super-prefix|config-env)=\S*|(?:[^\s"'';&|]*[/\\])?git(?:\.exe)?)$') { return $noQ }
        $stripped = $raw -replace '[\\`"'']', ''
        if ($stripped -match '^(?i:(?:[^\s"'';&|]*[/\\])?git(?:\.exe)?|commit|push|add|reset|config|-[0-9a-zA-Z]+|--[a-z0-9-]+)$') { return $stripped }
        return $m.Value
      }, [Text.RegularExpressions.RegexOptions]::None, [TimeSpan]::FromSeconds(2))
  }
  $script:obfuscatedGitFlag = $false
  $baseScanCmds = @($cmd, $normCmd, $psNormCmd | Select-Object -Unique)
  try {
    $expandedScanCmds = @($baseScanCmds | ForEach-Object { & $expandSplitGitTokens $_ })
  } catch [Text.RegularExpressions.RegexMatchTimeoutException] {
    Write-GuardDecision $effProvider 'deny' 'Blocked shell command: too long to check safely; split it or move the text into a file.'
  }
  if ($script:obfuscatedGitFlag) {
    Write-GuardDecision $effProvider 'deny' 'Blocked obfuscated git flag: pass standard unescaped git flags.'
  }
  $scanCmd = ((@($cmd, ($normCmd -replace '(?<=[\w-])["''](?=[\w-])', ''), ($psNormCmd -replace '(?<=[\w-])["''](?=[\w-])', '')) + $expandedScanCmds) | Select-Object -Unique) -join "`n"
  # A search pattern such as -Pattern '.env' is text to find, not a file to read.
  $pathCmd = $scanCmd -replace '(?i)-Pattern\s+(?:''[^'']*''|"[^"]*"|\S+)', ''
  $envFile = '(?<![\s"''^]\\)\.env(?!\.example(?![\w.-]))(?![\w-])'

  # Push arguments up to the next command separator; redirects and quoted separators do not end them.
  # A quote without a partner on the line is plain text, and each ">" can be read only one way (no backtracking blowup).
  # Quoted text with an escape or comment character may not be the pair it looks like, so it is read as plain text.
  $pushArgs = '(?:[^\r\n;&|"''>]|(?<![\\`])"[^"\r\n\\`#]*"|(?<![\\`])''[^''\r\n\\`#]*''|>(?!&)|>&|&>)*(?:(?:(?<=[\\`])["'']|"(?![^"\r\n\\`#]*")|''(?![^''\r\n\\`#]*''))[^\r\n]*)?'

  $envPrefix = '(?:[A-Za-z_][A-Za-z0-9_]*=(?:"[^"\r\n]*"|''[^''\r\n]*''|\S+)\s+|env\s+)*'
  $sshExe = $executablePattern -f 'ssh(?:\.exe)?'
  $sudoExe = $executablePattern -f 'sudo(?:\.exe)?'
  $synopkgExe = $executablePattern -f 'synopkg'
  $aptExe = $executablePattern -f 'apt(?:-get)?'
  $wingetExe = $executablePattern -f 'winget(?:\.exe)?'
  $chocoExe = $executablePattern -f 'choco(?:\.exe)?'
  $pkgOps = "(?:${synopkgExe}\s+(?:install(?:_from_server)?|uninstall|upgrade(?:all)?)|${aptExe}\s+(?:-\S+\s+)*(?:install|remove|purge|upgrade|dist-upgrade)|${wingetExe}\s+(?:install|uninstall|upgrade)|${chocoExe}\s+(?:install|uninstall|upgrade))\b"
  $sshRootPattern = "(?m)(?:^|[;&|\r\n(]|\$\()\s*&?\s*${envPrefix}(?:${sshExe}\b[^\r\n;&|]*?(?:\broot@|(?:^|\s)(?:-l\s*root\b|-o\s*[`"']?User\s*[=\s]\s*root\b|[`"']?[a-z0-9_.-]+-root(?=[`"']?(?:\s|$|[;&|])))|(?:^|[\s`"';&|(])${sudoExe}(?=\s|$|[;&|)])|(?:^|[\s`"';&|(])${pkgOps})|${sudoExe}(?=\s|$|[;&|)])|${pkgOps})"
  $ghExe = $executablePattern -f 'gh(?:\.exe)?'
  $ghWatcherPattern = "(?m)(?:^|[;&|\r\n(]|\$\()\s*&?\s*${envPrefix}${ghExe}\s+(?:run\s+watch\b|pr\s+checks\b[^\r\n;&|]*?(?:\s--watch\b|\s-w\b))"

  $blockedRules = @(
    foreach ($gp in $gitPrefixes) {
      @{ Pattern = "$($gp.Prefix)push\b$pushArgs(?:\s[`"']?--force(?:-with-lease)?(?![\w-])|\s[`"']?(?-i:-[a-zA-Z0-9]*f[a-zA-Z0-9]*)(?![\w-])|\s[`"']?\+[^\s+])"; Reason = 'Blocked force-push to preserve pushed Git history.' }
      @{ Pattern = "$($gp.Prefix)reset\b[^\r\n;&|]*\s[`"']?--hard\b"; Reason = 'Blocked git reset --hard to prevent accidental data loss.' }
      @{ Pattern = "$($gp.Prefix)push\b$pushArgs\s[`"']?--no-verify(?![\w-])"; Reason = 'Blocked git push --no-verify; pre-push guard must run.' }
      @{ Pattern = "$($gp.Prefix)config\b(?![^\S\r\n]+(?:--get(?:-all)?|get(?:[^\S\r\n]+--all)?)[^\S\r\n]+(?:core\.hooksPath|`"core\.hooksPath`"|'core\.hooksPath')[^\S\r\n]*(?=[;&|\r\n]|$))[^\r\n]*core\.hooksPath"; Reason = 'Blocked changing core.hooksPath; ask the owner.' }
    }
    @{ Pattern = '\.keytab\b'; Reason = 'Blocked direct shell access to Kerberos keytab files.' },
    @{ Pattern = '(?i)^(?=[\s\S]*\.env)[\s\S]*?(?:(?:(?<!-Path)(?<!-Item)(?:Get-Content|type(?!:)|cat|more)|(?-i:head|tail))\b|(?:^|(?<=[;&|({\r\n=]))\s*&?\s*' + ($executablePattern -f '(?:head|tail)(?:\.exe)?') + '(?![\w-]))[^\r\n]*(?:^|[\s"''\\/,])\.env(?!\.example(?![\w.-]))(?![\w-])'; Reason = 'Blocked reading local .env secret files.' },
    @{ Pattern = '(?im)(?:^|[;&|\r\n({=])\s*&?\s*(?:gc|sls|Select-String|Import-Csv)\b[^\r\n;|]*?[\s"''\\/,]' + $envFile; Subject = $pathCmd; Reason = 'Blocked reading local .env secret files.' },
    @{ Pattern = '(?i)::ReadAll(?:Text|Lines|Bytes)\(\s*["''][^"''\r\n]*\.env(?!\.example(?![\w.-]))(?![\w-])'; Reason = 'Blocked reading local .env secret files.' },
    @{ Pattern = '(?im)(?:^|[;&|\r\n({=])\s*&?\s*(?:rg|grep|findstr)\b[^\r\n;|&]*[\s"''\\/]' + $envFile + '["'']?\s*(?:$|[;|&>)])'; Reason = 'Blocked reading local .env secret files.' },
    @{ Pattern = "(?i)${gitStart}(?:\s+-\S+(?:\s+[^\s-]\S*)?)*?\s+-c\s*[`"']?core\.hooksPath="; Reason = 'Blocked changing core.hooksPath; ask the owner.' },
    @{ Pattern = '(?m)(?:^|[;&|\r\n(]|\$\()\s*&?\s*(?:codex(?:\.exe)?\s+exec\b|claude(?:\.exe)?\s+(?:-p|--print)\b|(?:"[^"\r\n]*[\\/]|''[^''\r\n]*[\\/]|["'']?[^\s"'';&|]*[\\/])?gemini(?:\.cmd|\.exe|\.ps1)?["'']?(?=\s|$|\))|(?:npx(?:\s+-\S+)*|npm\s+exec|pnpm\s+dlx|bunx)\s+@google/gemini-cli\b)'; OwnerApproval = 'cli'; Reason = "Blocked cross-agent CLI invocation: name the exact command in chat and ask the owner; run it only after the owner sends '$ownerCliPhrase' on its own line in this conversation (valid until '$ownerCliRevokePhrase' or the conversation ends)." },
    @{ Pattern = $sshRootPattern; OwnerApproval = 'ssh_root'; Reason = "Blocked SSH root, sudo, or system package command: name the exact command in chat and ask the owner; run it only after the owner sends '$ownerSshRootPhrase' on its own line in this conversation (valid until '$ownerSshRootRevokePhrase' or the conversation ends)." },
    @{ Pattern = '(?m)\bgh(?:\.exe)?["'']?\s+(?:(?:pr|issue)\s+edit\b[^\r\n;&|]*?\s--add-label(?:\s+|=)|(?:pr|issue)\s+create\b[^\r\n;&|]*?\s(?:--label|-l)(?:\s+|=)|api\b[^\r\n;&|]*?labels\b[^\r\n;&|]*?(?:-f|-F|--field|--raw-field|--input|-X\s*(?:POST|PUT|PATCH)|--method\s+(?:POST|PUT|PATCH))\b[^\r\n;&|]*?)["'']?(?:[^\s"'',;&|]*,)*["'']?hold\b'; OwnerApproval = 'hold'; Reason = "Blocked adding the 'hold' label: only the owner decides to pause a merge. Ask in chat; run it only after the owner's newest message has '$ownerHoldPhrase' on its own line; one approval allows one call." },
    @{ Pattern = $ghWatcherPattern; Reason = "Blocked polling GitHub CLI watcher: use 'gh event listen' for PR events (or one-shot 'gh pr checks' / 'gh run view') instead of 'gh run watch' or 'gh pr checks --watch'." }
  )

  # A hook that runs past its timeout does not block, so all rules share one time budget and running out denies.
  $budget = [TimeSpan]::FromSeconds(5)
  $clock = [Diagnostics.Stopwatch]::StartNew()
  foreach ($rule in $blockedRules) {
    $subject = if ($rule.ContainsKey('Subject')) { $rule.Subject } else { $scanCmd }
    $left = $budget - $clock.Elapsed
    $hit = $false
    $late = $left -le [TimeSpan]::Zero
    if (-not $late) {
      try { $hit = [regex]::IsMatch($subject, $rule.Pattern, [Text.RegularExpressions.RegexOptions]::IgnoreCase, $left) }
      catch [Text.RegularExpressions.RegexMatchTimeoutException] { $late = $true }
    }
    if ($late) {
      Write-GuardDecision $effProvider 'deny' 'Blocked shell command: too long to check safely; split it or move the text into a file.'
    }
    if ($hit) {
      if ($rule.ContainsKey('OwnerApproval')) {
        $kind = [string]$rule.OwnerApproval
        if ($kind -eq 'cli' -and (Test-OwnerDirective $payload $effProvider $ownerCliPhrase $ownerCliRevokePhrases)) { continue }
        if ($kind -eq 'ssh_root' -and (Test-OwnerDirective $payload $effProvider $ownerSshRootPhrase $ownerSshRootRevokePhrases)) { continue }
        if ($kind -eq 'hold') {
          if ($effProvider -eq 'claude' -and (Test-OwnerApproved $payload $ownerHoldPhrase -OneShot 'hold')) { continue }
          if ($effProvider -ne 'claude' -and (Test-OwnerDirective $payload $effProvider $ownerHoldPhrase @())) { continue }
          Write-GuardDecision $effProvider 'deny' $rule.Reason
        }
        Write-GuardDecision $effProvider 'deny' ($rule.Reason + " [approval check: $($script:OwnerApprovalWhy)]")
      }
      Write-GuardDecision $effProvider 'deny' $rule.Reason
    }
  }

  function Get-SafeRegexMatches([string]$Text, [string]$Pattern, [string]$EffProvider) {
    try {
      return [regex]::Matches($Text, $Pattern, [Text.RegularExpressions.RegexOptions]::IgnoreCase, [TimeSpan]::FromSeconds(2))
    } catch [Text.RegularExpressions.RegexMatchTimeoutException] {
      Write-GuardDecision $EffProvider 'deny' 'Blocked shell command: too long to check safely; split it or move the text into a file.'
    }
  }

  function Resolve-GitTargetRoot([string]$FullCmd, [System.Text.RegularExpressions.Match]$GitMatch, [string]$DefaultRoot, [string]$PayloadCwd, [string]$GitStartPattern, [string]$GitValPattern) {
    try {
      $rawPrefix = $FullCmd.Substring(0, $GitMatch.Index)
      if (($rawPrefix -match '(?i)\b(?:cd|chdir|Set-Location|Push-Location|sl|pushd|Pop-Location|popd)\b') -and
          ($rawPrefix.Contains('<#') -or $rawPrefix.Contains('\"') -or $rawPrefix.Contains("\'") -or $rawPrefix.Contains('`"') -or $rawPrefix.Contains("`'"))) {
        return $null
      }

      function Split-ShellSegments([string]$Text, [char[]]$Delims) {
        $segs = New-Object 'System.Collections.Generic.List[string]'
        $sb = New-Object 'System.Text.StringBuilder'
        $inSq = $false
        $inDq = $false
        for ($idx = 0; $idx -lt $Text.Length; $idx++) {
          $ch = $Text[$idx]
          if ($inSq) {
            [void]$sb.Append($ch)
            if ($ch -eq "'") { $inSq = $false }
            continue
          }
          if ($inDq) {
            [void]$sb.Append($ch)
            if (($ch -eq '\' -or $ch -eq '`') -and ($idx + 1) -lt $Text.Length) {
              $idx++
              [void]$sb.Append($Text[$idx])
            } elseif ($ch -eq '"') {
              $inDq = $false
            }
            continue
          }
          if ($ch -eq "'") {
            $inSq = $true
            [void]$sb.Append($ch)
          } elseif ($ch -eq '"') {
            $inDq = $true
            [void]$sb.Append($ch)
          } elseif ($Delims -contains $ch) {
            $segs.Add($sb.ToString())
            $sb.Length = 0
          } else {
            [void]$sb.Append($ch)
          }
        }
        if ($sb.Length -gt 0) { $segs.Add($sb.ToString()) }
        if ($inSq -or $inDq) { return $null }
        return ,$segs
      }

      $prefixClean = Remove-ShellComments $rawPrefix
      $verbRx = '^(?i:cd|chdir|Set-Location|Push-Location|sl|pushd|Pop-Location|popd)$'
      $quoteSegs = Split-ShellSegments $prefixClean @(';', '&', '|', "`r", "`n", '{', '(', ')')
      $rawSegs = @($prefixClean -split '[;&|\r\n{()]')
      $scanSegs = @($(if ($null -ne $quoteSegs) { @($quoteSegs) + $rawSegs } else { $rawSegs }) | Select-Object -Unique)
      foreach ($seg in $scanSegs) {
        $toks = @([regex]::Matches($seg, '(?:[^\s"'']|"(?:\\.|`.|[^"\\`])*"|''[^'']*'')+', [Text.RegularExpressions.RegexOptions]::None, [TimeSpan]::FromSeconds(2)) | ForEach-Object { $_.Value })
        $i = 0
        $afterWrapper = $false
        while ($i -lt $toks.Count) {
          $t = $toks[$i]
          if ($t -match '^\$[\w:.]+$') {
            if (($i + 1) -lt $toks.Count) {
              if ($toks[$i + 1] -eq '=') { $i += 2; continue }
              if ($toks[$i + 1].StartsWith('=')) { $toks[$i + 1] = $toks[$i + 1].Substring(1); $i++; continue }
            }
            break
          }
          if ($t -match '^\$[\w:.]+=(.*)$') {
            if ([string]::IsNullOrEmpty($Matches[1])) { $i++ } else { $toks[$i] = $Matches[1] }
            continue
          }
          if ($t -eq '&' -or $t -eq '.' -or $t -eq '!') { $i++; continue }
          if ($t -match '^(?:[&!]+|\.(?=[''"`\\A-Za-z_]))(.+)$') { $toks[$i] = $Matches[1]; continue }
          if ($t -match '^[0-9]*(?:>>?|<&?|>&)$') { $i += 2; continue }
          if ($t -match '^[0-9]*(?:>>?|<).+') { $i++; continue }
          if ($t -match '^[A-Za-z_][A-Za-z0-9_]*=') { $i++; continue }
          if ($afterWrapper -and $t -match '^-') { $i++; continue }
          $tClean = $t -replace '[\\`"'']', ''
          if ($tClean -match '^(?i:if|then|else|elif|do)$') { $i++; continue }
          if ($tClean -match '^(?i:builtin|command|time|exec|env)$') { $afterWrapper = $true; $i++; continue }
          if ($t -match '[\\`"'']') {
            $leafClean = ($t -replace '^.*[\\/]', '') -replace '[\\`"'']', ''
            if (($tClean -match $verbRx) -or ($leafClean -match $verbRx)) { return $null }
          }
          break
        }
      }
      $tailClean = Remove-ShellComments ($FullCmd.Substring($GitMatch.Index + $GitMatch.Length))
      $tailCode = [regex]::Replace($tailClean, '''[^'']*''|"(?:\\.|`.|[^"\\`])*"', '""', [Text.RegularExpressions.RegexOptions]::None, [TimeSpan]::FromSeconds(2))
      if (($prefixClean + "`n" + $GitMatch.Value + "`n" + $tailCode) -match '(?i)\b(?:GIT_DIR|GIT_WORK_TREE|GIT_COMMON_DIR|GIT_CONFIG_PARAMETERS|GIT_CONFIG_COUNT)\b') {
        return $null
      }

      $redirected = $false
      $dir = $DefaultRoot
      if (-not [string]::IsNullOrWhiteSpace($PayloadCwd)) {
        if (Test-Path -LiteralPath $PayloadCwd -PathType Container) {
          $dir = (Resolve-Path -LiteralPath $PayloadCwd).Path
          $redirected = $dir -ine $DefaultRoot
        } else {
          return $null
        }
      }

      $prefixCode = [regex]::Replace($prefixClean, '''[^'']*''|"(?:\\.|`.|[^"\\`])*"', '""', [Text.RegularExpressions.RegexOptions]::None, [TimeSpan]::FromSeconds(2))
      if ($prefixCode.Contains('<#')) { return $null }
      if ($prefixCode -match '(?i)\b(?:cd|chdir|Set-Location|Push-Location|sl|pushd|Pop-Location|popd)\b') {
        if ($prefixCode -match '[(){}&|#`]|<<|@["'']|<#' -or $prefixCode -match '(?i)\b(?:if|then|else|elif|fi|for|while|until|do|done|case|esac|try|catch|finally|switch|foreach)\b') {
          return $null
        }
        $stmts = Split-ShellSegments $prefixClean @(';', '|', "`r", "`n")
        if ($null -eq $stmts) { return $null }

        $dirStack = New-Object 'System.Collections.Generic.Stack[string]'
        foreach ($stmt in $stmts) {
          $cdMatch = [regex]::Match($stmt, '^\s*(cd|chdir|Set-Location|Push-Location|sl|pushd|Pop-Location|popd)\b(.*)$', [Text.RegularExpressions.RegexOptions]::IgnoreCase)
          if (-not $cdMatch.Success) {
            $stmtCode = [regex]::Replace($stmt, '''[^'']*''|"(?:\\.|`.|[^"\\`])*"', '""', [Text.RegularExpressions.RegexOptions]::None, [TimeSpan]::FromSeconds(2))
            if ($stmtCode -match '(?i)\b(?:cd|chdir|Set-Location|Push-Location|sl|pushd|Pop-Location|popd)\b') { return $null }
            continue
          }
          $verb = $cdMatch.Groups[1].Value.ToLowerInvariant()
          if ($verb -in @('pop-location', 'popd')) {
            if (-not [string]::IsNullOrWhiteSpace($cdMatch.Groups[2].Value)) { return $null }
            if ($dirStack.Count -eq 0) { return $null }
            $dir = $dirStack.Pop()
            continue
          }
          $tail = $cdMatch.Groups[2].Value.Trim() -replace '(?i)^(?:-(?:LiteralPath|Path)\s+)', ''
          $tok = [regex]::Match($tail, '^(?:"([^"]*)"|''([^'']*)''|([^\s;&|]+))')
          if (-not $tok.Success) { return $null }
          if (-not [string]::IsNullOrWhiteSpace($tail.Substring($tok.Length))) { return $null }
          $targets = @($tok.Groups[1].Value, $tok.Groups[2].Value, $tok.Groups[3].Value | Where-Object { $_ })
          if ($targets.Count -eq 0) { return $null }
          $target = $targets[0]
          if ([string]::IsNullOrWhiteSpace($target) -or $target.Contains('$') -or $target -eq '-' -or $target -eq '+' -or $target.StartsWith('~')) {
            return $null
          }
          if ($verb -in @('push-location', 'pushd')) { $dirStack.Push($dir) }
          $next = if ([IO.Path]::IsPathRooted($target)) { $target } else { Join-Path $dir $target }
          if (-not (Test-Path -LiteralPath $next -PathType Container)) { return $null }
          $dir = (Resolve-Path -LiteralPath $next).Path
          $redirected = $true
        }
      }

      $flagsText = [regex]::Replace($GitMatch.Value, "^$GitStartPattern", '', [Text.RegularExpressions.RegexOptions]::IgnoreCase)
      $flagsText = [regex]::Replace($flagsText, '\s*(?:commit|push)\s*$', '', [Text.RegularExpressions.RegexOptions]::IgnoreCase)
      $hasAmbiguousQuote = { param([string]$s) $s.Contains('\"') -or $s.Contains('`"') -or $s.Contains("\'") -or $s.Contains('""') }
      $flagTokens = @([regex]::Matches($flagsText, "$GitValPattern|\S+", [Text.RegularExpressions.RegexOptions]::None, [TimeSpan]::FromSeconds(2)) | ForEach-Object { $_.Value })
      for ($i = 0; $i -lt $flagTokens.Count; $i++) {
        $tok = $flagTokens[$i]
        if ($tok -cmatch '^--(?:git-dir|work-tree)(?:=|$)') {
          return $null
        }
        $cfgVal = $null
        if ($tok -ceq '-c' -or $tok -ceq '--config-env') {
          $i++
          if ($i -ge $flagTokens.Count) { return $null }
          $cfgVal = $flagTokens[$i]
        } elseif ($tok -cmatch '^(?:-c|--config-env=)(.+)$') {
          $cfgVal = $Matches[1]
        }
        if ($null -ne $cfgVal) {
          if ((& $hasAmbiguousQuote $cfgVal) -or (($cfgVal -replace '[\\`"'']', '') -match '(?i)\bcore\.(?:worktree|bare)\b')) { return $null }
          continue
        }
        if ($tok -cmatch '^--(?:namespace|super-prefix)$') {
          $i++
          if ($i -ge $flagTokens.Count -or (& $hasAmbiguousQuote $flagTokens[$i])) { return $null }
          continue
        }
        $cRaw = $null
        if ($tok -ceq '-C') {
          $i++
          if ($i -ge $flagTokens.Count) { return $null }
          $cRaw = $flagTokens[$i]
        } elseif ($tok -cmatch '^-C(.+)$') {
          $cRaw = $Matches[1]
        } else {
          if (& $hasAmbiguousQuote $tok) { return $null }
        }
        if ($null -ne $cRaw) {
          if ($cRaw.Contains('`"') -or $cRaw.Contains("\'") -or $cRaw.Contains('""') -or ($cRaw.Contains('\"') -and ($i + 1) -lt $flagTokens.Count)) { return $null }
          $cArg = $cRaw
          if (($cArg.StartsWith('"') -and $cArg.EndsWith('"')) -or ($cArg.StartsWith("'") -and $cArg.EndsWith("'"))) {
            if ($cArg.Length -lt 2) { return $null }
            $cArg = $cArg.Substring(1, $cArg.Length - 2)
          }
          if ([string]::IsNullOrWhiteSpace($cArg) -or $cArg.Contains('$')) { return $null }
          $next = if ([IO.Path]::IsPathRooted($cArg)) { $cArg } else { Join-Path $dir $cArg }
          if (-not (Test-Path -LiteralPath $next -PathType Container)) { return $null }
          $dir = (Resolve-Path -LiteralPath $next).Path
          $redirected = $true
        }
      }

      $top = & git -C $dir rev-parse --show-toplevel 2>$null
      if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace([string]$top)) {
        $defCommon = & git -C $DefaultRoot rev-parse --path-format=absolute --git-common-dir 2>$null
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace([string]$defCommon)) {
          $dirCommon = & git -C $dir rev-parse --path-format=absolute --git-common-dir 2>$null
          if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace([string]$dirCommon)) { return $null }
          if ([IO.Path]::GetFullPath(([string]$dirCommon).Trim()) -ine [IO.Path]::GetFullPath(([string]$defCommon).Trim())) {
            return $null
          }
        }
        return [IO.Path]::GetFullPath(([string]$top).Trim())
      }
      if ($redirected) { return $null }
      return $DefaultRoot
    } catch {
      return $null
    }
  }

  $payloadCwd = if ($payload.PSObject.Properties['cwd'] -and $payload.cwd) { [string]$payload.cwd } else { '' }
  $skipStampCheck = ($payload.PSObject.Properties['skipVerifyStampCheck'] -and ($payload.skipVerifyStampCheck -eq $true))
  $candidateCmds = @($baseScanCmds + $expandedScanCmds | Select-Object -Unique)
  if (-not $skipStampCheck) {
    $isLocalWin = ($env:OS -eq 'Windows_NT') -and ($env:GITHUB_ACTIONS -ne 'true')
    $verifyCache = @{}
    foreach ($candidateCmd in $candidateCmds) {
      foreach ($gp in $gitPrefixes) {
        $gitWriteMatches = @(Get-SafeRegexMatches $candidateCmd "$($gp.Prefix)(?:commit|push|merge\s+--continue)\b" $effProvider)
        foreach ($gm in $gitWriteMatches) {
          if ($gm.Value -match '\bpush\b') {
            $pushTail = (($candidateCmd.Substring($gm.Index + $gm.Length)) -split '[;&|\r\n)]', 2)[0]
            if ($pushTail -match '^\s*[A-Za-z0-9._/-]+\s+(?:--delete|-d)\s+[A-Za-z0-9._/@-]+(?:\s+[A-Za-z0-9._/@-]+)*(?:\s+(?:2>&1|[12]?>\$null))*\s*$' -or
                $pushTail -match '^\s*(?:--delete|-d)\s+[A-Za-z0-9._/-]+\s+[A-Za-z0-9._/@-]+(?:\s+[A-Za-z0-9._/@-]+)*(?:\s+(?:2>&1|[12]?>\$null))*\s*$' -or
                $pushTail -match '^\s*[A-Za-z0-9._/-]+\s+:[A-Za-z0-9._/@-]+(?:\s+:[A-Za-z0-9._/@-]+)*(?:\s+(?:2>&1|[12]?>\$null))*\s*$') {
              continue
            }
          }
          $verifyOk = $false
          $needsServer = Test-Path -LiteralPath (Join-Path $root "Cargo.toml")
          $needsClient = Test-Path -LiteralPath (Join-Path $root "client\PrintWork.sln")
          $changeTier = 'heavy'
          $gitRoot = if ($payload.PSObject.Properties['testVerifyFresh'] -and ($null -ne $payload.testVerifyFresh)) {
            $root
          } else {
            Resolve-GitTargetRoot $candidateCmd $gm $root $payloadCwd $gitStart $gp.Val
          }
          if (-not [string]::IsNullOrWhiteSpace($gitRoot)) {
            $useVerifyCache = (-not ($payload.PSObject.Properties['testVerifyFresh'] -and ($null -ne $payload.testVerifyFresh))) -and (-not $payload.PSObject.Properties['testChangedFiles'])
            $stampCacheKey = $gitRoot.ToLowerInvariant()
            if ($useVerifyCache -and $verifyCache.ContainsKey($stampCacheKey)) {
              $cached = $verifyCache[$stampCacheKey]
              $verifyOk = $cached.Ok
              $changeTier = $cached.Tier
              $needsServer = $cached.Server
              $needsClient = $cached.Client
            } else {
              $needsServer = Test-Path -LiteralPath (Join-Path $gitRoot "Cargo.toml")
              $needsClient = Test-Path -LiteralPath (Join-Path $gitRoot "client\PrintWork.sln")
              # ADR #83: required verify scopes follow the change tier of the whole branch; unknown means heavy (full verify).
              $changedFiles = if ($payload.PSObject.Properties['testChangedFiles']) {
                if ($null -eq $payload.testChangedFiles) { $null } else { [string[]]@($payload.testChangedFiles) }
              } elseif ((-not $payload.PSObject.Properties['testVerifyFresh']) -and (Get-Command Get-PrintWorkBranchChangedFiles -ErrorAction SilentlyContinue)) {
                Get-PrintWorkBranchChangedFiles $gitRoot
              } else { $null }
              $changeTier = if (Get-Command Get-PrintWorkChangeTier -ErrorAction SilentlyContinue) { Get-PrintWorkChangeTier $changedFiles } else { 'heavy' }
              if ($changeTier -ne 'heavy') {
                $needsServer = $needsServer -and (@($changedFiles | Where-Object { $_ -match '^(server|crates)/' }).Count -gt 0)
                $needsClient = $needsClient -and (@($changedFiles | Where-Object { $_ -match '^client/' }).Count -gt 0)
              }

              if ($payload.PSObject.Properties['testVerifyFresh'] -and ($null -ne $payload.testVerifyFresh)) {
                $fpOk = [bool]$payload.testVerifyFresh
                $scopes = if ($payload.PSObject.Properties['testScopes']) { @($payload.testScopes | ForEach-Object { [string]$_ }) } else { @('All') }
                $skipUi = if ($payload.PSObject.Properties['testSkipUiSmoke']) { [bool]$payload.testSkipUiSmoke } else { $false }
                $scopeOk = ($scopes -contains 'All') -or (
                  ($scopes -contains 'Repo') -and
                  ((-not $needsClient) -or ($scopes -contains 'Client')) -and
                  ((-not $needsServer) -or ($scopes -contains 'Server'))
                )
                $uiOk = (-not $isLocalWin) -or (-not $needsClient) -or (-not $skipUi)
                $verifyOk = $fpOk -and $scopeOk -and $uiOk
              } else {
                $stampFile = Join-Path $gitRoot ".dev\runs\latest\verify-stamp.json"
                if ((Get-Command Get-PrintWorkVerifyFingerprint -ErrorAction SilentlyContinue) -and (Test-Path -LiteralPath $stampFile -PathType Leaf)) {
                  try {
                    $stampObj = Get-Content -LiteralPath $stampFile -Raw | ConvertFrom-Json
                    $expectedFp = Get-PrintWorkVerifyFingerprint $gitRoot
                    $scopes = if ($stampObj.PSObject.Properties['scopes']) { @($stampObj.scopes | ForEach-Object { [string]$_ }) } else { @() }
                    $skipUi = if ($stampObj.PSObject.Properties['skipUiSmoke']) { [bool]$stampObj.skipUiSmoke } else { $true }
                    $scopeOk = ($scopes -contains 'All') -or (
                      ($scopes -contains 'Repo') -and
                      ((-not $needsClient) -or ($scopes -contains 'Client')) -and
                      ((-not $needsServer) -or ($scopes -contains 'Server'))
                    )
                    $uiOk = (-not $isLocalWin) -or (-not $needsClient) -or (-not $skipUi)
                    if (([string]$stampObj.status -eq 'PASS') -and
                        ([string]$stampObj.verifyFingerprint -eq $expectedFp) -and
                        $scopeOk -and $uiOk) {
                      $verifyOk = $true
                    }
                  } catch {
                    $verifyOk = $false
                  }
                }
                if ($useVerifyCache) {
                  $verifyCache[$stampCacheKey] = @{ Ok = $verifyOk; Tier = $changeTier; Server = $needsServer; Client = $needsClient }
                }
              }
            }
          }

          if (-not $verifyOk) {
            Write-GuardDecision $effProvider 'deny' "Blocked git commit/push: .dev/runs/latest/verify-stamp.json is missing, stale, or incomplete for this $changeTier change (requires Repo$(if ($needsServer) { '+Server' })$(if ($needsClient) { '+Client + UI smoke' }) pass). Run 'pwsh -File scripts/tooling/verify.ps1' first (light changes: '-Scope Repo')."
          }
        }
      }
    }
  }

  $gitFilesCache = @{}
  foreach ($candidateCmd in $candidateCmds) {
    foreach ($gp in $gitPrefixes) {
      $gitCommitMatches = @(Get-SafeRegexMatches $candidateCmd "$($gp.Prefix)commit\b" $effProvider)
      foreach ($cm in $gitCommitMatches) {
        $isMergeCommit = $false
        if ($payload.PSObject.Properties['testStagedFiles'] -and $null -ne $payload.testStagedFiles) {
          $stagedFiles = @($payload.testStagedFiles | ForEach-Object { ([string]$_).Replace('\', '/').Trim() })
        } else {
          $commitRoot = Resolve-GitTargetRoot $candidateCmd $cm $root $payloadCwd $gitStart $gp.Val
          if ([string]::IsNullOrWhiteSpace($commitRoot)) {
            Write-GuardDecision $effProvider 'deny' 'Blocked mixed git commit: stage tooling/hook files and product files (client/server/crates) in separate commits.'
          }
          $null = & git -C $commitRoot rev-parse --verify -q MERGE_HEAD 2>$null
          if ($LASTEXITCODE -eq 0) {
            $isMergeCommit = $true
          }
          if (-not $isMergeCommit) {
            $hasAllFlag = @(Get-SafeRegexMatches $candidateCmd "$($gp.Prefix)commit\b[^\r\n]*(?:\s-(?:[a-zA-Z]*a[a-zA-Z]*)\b|\s--all\b)" $effProvider).Count -gt 0
            $hasGitAdd = @(Get-SafeRegexMatches $candidateCmd "$($gp.Prefix)add\b" $effProvider).Count -gt 0
            $gitCacheKey = "$($commitRoot.ToLowerInvariant())|$hasAllFlag|$hasGitAdd"
            if (-not $gitFilesCache.ContainsKey($gitCacheKey)) {
              $cFiles = @(& git --literal-pathspecs -C $commitRoot -c core.quotePath=false diff --cached --name-only 2>$null | ForEach-Object { ([string]$_).Replace('\', '/').Trim() })
              if ($hasAllFlag -or $hasGitAdd) {
                $cFiles += @(& git --literal-pathspecs -C $commitRoot -c core.quotePath=false diff --name-only 2>$null | ForEach-Object { ([string]$_).Replace('\', '/').Trim() })
                if ($hasGitAdd) {
                  $cFiles += @(& git --literal-pathspecs -C $commitRoot -c core.quotePath=false ls-files --others --exclude-standard 2>$null | ForEach-Object { ([string]$_).Replace('\', '/').Trim() })
                }
              }
              $gitFilesCache[$gitCacheKey] = @($cFiles | Where-Object { $_ } | Select-Object -Unique)
            }
            $stagedFiles = $gitFilesCache[$gitCacheKey]
          }
        }
        if (-not $isMergeCommit) {
          $hasToolingStaged = @($stagedFiles | Where-Object { $_ -match '^(\.agents/|\.codex/|\.claude/|scripts/tooling/)' }).Count -gt 0
          $hasProductStaged = @($stagedFiles | Where-Object { $_ -match '^(client/|server/|crates/)' }).Count -gt 0
          if ($hasToolingStaged -and $hasProductStaged) {
            Write-GuardDecision $effProvider 'deny' 'Blocked mixed git commit: stage tooling/hook files and product files (client/server/crates) in separate commits.'
          }
        }
      }
    }
  }
}

# 1a. Issues created from the CLI skip the web forms, so require the standard checklist (docs/hooks.md).
$issueCreate = [regex]::Match([string]$cmd, '(?m)(?:^|[;&|(\r\n])\s*&?\s*(?:\w+=\S+\s+)*(?:"[^"\r\n]*[\\/]gh(?:\.exe)?"|(?:[^\s"'';&|()]*[\\/])?gh(?:\.exe)?)\s+issue\s+(?:(?:-R|--repo)\s+\S+\s+)?(?:create|new)\b')
$issueTail = if ($issueCreate.Success) { ([string]$cmd).Substring($issueCreate.Index + $issueCreate.Length) } else { '' }
if ($issueCreate.Success -and $issueTail -cnotmatch '\s(?:--help|-h)(?:\s|$)') {
  $issueBody = ''
  # Flags are case sensitive and must belong to this gh call, not to an earlier command.
  $pathValue = '(?:\s+|=)(?:"([^"]+)"|''([^'']+)''|([^\s;&|)]+))'
  # Prefer the long flag so a " -F " inside the title cannot be read as the body file.
  if ($issueTail -cmatch ("--body-file" + $pathValue) -or $issueTail -cmatch ("\s-F" + $pathValue)) {
    $bodyPath = @($Matches[1], $Matches[2], $Matches[3] | Where-Object { $_ })[0]
    $writes = '(?:>|\bSet-Content\b|\bOut-File\b|\btee\b|\bcp\b|\bmv\b)[^;&|\r\n]*' + [regex]::Escape([IO.Path]::GetFileName($bodyPath))
    if (([string]$cmd).Substring(0, $issueCreate.Index) -match $writes) {
      Write-GuardDecision $effProvider 'deny' "Blocked issue creation: write the body file in a separate command, so the checked content is the one posted."
    }
    if (-not [IO.Path]::IsPathRooted($bodyPath)) {
      $base = if ($payload.PSObject.Properties['cwd'] -and $payload.cwd) { [string]$payload.cwd } else { $Root }
      $bodyPath = Join-Path $base $bodyPath
    }
    try { $issueBody = [IO.File]::ReadAllText($bodyPath, [Text.Encoding]::UTF8) } catch {
      Write-GuardDecision $effProvider 'deny' "Blocked issue creation: cannot read body file '$bodyPath'; pass a literal path to an existing file."
    }
  } elseif ($issueTail -cmatch '(?:--body|\s-b)(?:\s+|=)') {
    $issueBody = $issueTail -creplace '^[\s\S]*?(?:--body|\s-b)(?:\s+|=)["'']?', ''
  }
  $required = @()
  if ("$cmd`n$issueBody" -match 'type:slice' -and "$cmd`n$issueBody" -match 'level:1\b') {
    $required += 'T\u1ec7p s\u1ebd s\u1eeda', 'R\u1ee7i ro', 'C\u00e1ch ho\u00e0n t\u00e1c', 'C\u00e1ch ki\u1ec3m'
  }
  $missing = @($required | Where-Object { $issueBody -notmatch ('(?m)^#{2,3} ' + $_) } | ForEach-Object { "'## $([regex]::Unescape($_))'" })
  $progressPattern = '(?im)^#{2,3}[ \t]+Ti\u1ebfn \u0111\u1ed9[ \t]*\r?$'
  $tasks = '(?m)^[ \t]*[-*][ \t]+\[[ xX]\][ \t]+\S'
  $sections = [regex]::Split($issueBody, $progressPattern)
  if ($sections.Count -ne 2) {
    $missing += "exactly one '## $([regex]::Unescape('Ti\u1ebfn \u0111\u1ed9'))' section"
  } else {
    $parts = $sections[1] -split '(?m)^#{1,3}[ \t]', 2
    if ($parts[0] -notmatch $tasks -or $sections[0] -match $tasks -or ($parts.Count -gt 1 -and $parts[1] -match $tasks)) {
      $missing += 'task checkboxes grouped under the progress heading'
    }
  }
  if ($issueBody -match '(?m)^#{2,3}[ \t]+Vi\u1ec7c k\u1ef9 thu\u1eadt[ \t]*\r?$|^[ \t]*[-*][ \t]+\[[ xX]\][ \t]+Owner nghi\u1ec7m thu\b') {
    $missing += 'the single-checklist format (remove the separate technical heading and owner sign-off)'
  }
  if ($missing.Count) {
    Write-GuardDecision $effProvider 'deny' "Blocked issue creation: the body (--body-file written beforehand, or --body) is missing $($missing -join ', ')."
  }
}

# 1b. Cost/policy guardrails for subagent and swarm spawns (ADR #108: tier model routing is soft guidance in AGENTS.md).
function Get-SpawnField([object]$spec, [string[]]$names) {
  foreach ($n in $names) {
    if ($null -ne $spec -and $spec.PSObject.Properties[$n] -and (-not [string]::IsNullOrWhiteSpace([string]$spec.$n))) {
      return (Unquote-ArgString $spec.$n).Trim()
    }
  }
  return ''
}

# Codex namespaces this tool and the docs do not fix the separator, so match the suffix.
$codexSpawn = $toolName -match 'spawn_agent$' -or
              ($effProvider -eq 'codex' -and $toolName -in @('Agent', 'Task'))
# Some hosts send arguments (or each Subagents entry) as a JSON string.
$spawnArgs = Parse-JsonIfString $argsObj
$swAction = if ($toolName -eq 'swarm') { (Get-SpawnField $spawnArgs @('action')).ToLowerInvariant() } else { '' }
$isSpawn = $codexSpawn -or $toolName -in @('invoke_subagent', 'Agent', 'Task') -or $swAction -in @('add', 'model')

# transcript_path is sent by real Codex hook calls and not by test fixtures.
if ($isSpawn -and $effProvider -eq 'codex' -and $payload.PSObject.Properties['transcript_path']) {
  # Evidence that the host really invoked this hook for a spawn: names and argument keys only, never values.
  try {
    $logDir = Join-Path $Root '.dev/runs/latest'
    $null = New-Item -ItemType Directory -Force -Path $logDir
    $keys = if ($null -ne $spawnArgs) { ($spawnArgs.PSObject.Properties.Name | Sort-Object) -join ',' } else { '' }
    Add-Content -LiteralPath (Join-Path $logDir 'codex-spawn-hook.log') -Value "$([DateTime]::UtcNow.ToString('o')) tool=$toolName keys=$keys"
  } catch { }
}

if ($isSpawn -and $null -ne $spawnArgs) {
  $specs = @()
  if ($toolName -eq 'invoke_subagent' -and $spawnArgs.PSObject.Properties['Subagents']) {
    $specs = @(@(Parse-JsonIfString $spawnArgs.Subagents) | ForEach-Object { Parse-JsonIfString $_ } | Where-Object { $null -ne $_ })
  }
  if ($specs.Count -eq 0) { $specs = @($spawnArgs) }

  $askOwner = ''
  foreach ($spec in $specs) {
    $role = if ($toolName -eq 'swarm') { (Get-SpawnField $spec @('name')).ToLowerInvariant() } else {
      (Get-SpawnField $spec @('TypeName', 'subagent_type', 'agent_type', 'name')).ToLowerInvariant() -replace '^[^:]+:', ''
    }
    $model = (Get-SpawnField $spec @('Model', 'model')).ToLowerInvariant()
    $effort = (Get-SpawnField $spec @($(if ($codexSpawn) { 'reasoning_effort' } else { 'effort' }))).ToLowerInvariant()

    # Banned models are rejected even when inherited from the session.
    $effective = if ($model -and $model -notin @('inherit', 'default')) { $model } else { (Get-SpawnField $payload @('model', 'currentModel', 'sessionModel')).ToLowerInvariant() }
    if ($codexSpawn -and $effective -match 'astra') {
      Write-GuardDecision $effProvider 'deny' "Blocked Codex model '$effective': model 'astra' is disallowed by owner policy."
    }
    if ($effective -match 'carbon') {
      Write-GuardDecision $effProvider 'deny' "Blocked model '$effective': Gemini 4 Carbon is disallowed by owner policy."
    }
    if (-not $codexSpawn -and $toolName -in @('Agent', 'Task') -and $model -match 'fable') {
      $askOwner = "Owner approval required: escalate '$role' to model '$model' effort '$effort'?"
    }
  }

  # A hook "ask" shows no prompt in bypassPermissions mode, so the owner approves in chat instead.
  if ($askOwner -and -not (Test-OwnerApproved $payload $ownerFablePhrase -OneShot 'fable')) {
    Write-GuardDecision $effProvider 'deny' "Blocked Fable escalation without owner approval: $askOwner Ask in chat; spawn only after the owner's newest message has '$ownerFablePhrase' on its own line; one approval allows one spawn."
  }
}

# Switching a session (or a scheduled task, or any MCP tool) to Fable is the same escalation as spawning a Fable agent.
if ($toolName -match '^mcp__' -and [string](Get-JsonProp $argsObj 'model') -match '(?i)fable' -and
    -not (Test-OwnerApproved $payload $ownerFablePhrase -OneShot 'fable')) {
  Write-GuardDecision $effProvider 'deny' "Blocked Fable escalation without owner approval: $toolName sets model '$(Get-JsonProp $argsObj 'model')'. Ask in chat; run it only after the owner's newest message has '$ownerFablePhrase' on its own line; one approval allows one call."
}

# A workflow script or a skill can start a Fable agent without an Agent call the routing check sees.
$namesFable = $false
if ($toolName -in @('Workflow', 'Skill')) {
  # Skills and workflows live in .claude of the main checkout (gitignored, so absent in worktrees) or the user profile.
  $claudeDirs = @(Join-Path $HOME '.claude')
  for ($d = $root; $d; $d = Split-Path -Parent $d) { $claudeDirs += Join-Path $d '.claude' }
  $fableModel = '(?i)\bmodel\s*:\s*[^,}\r\n]*fable'
}
if ($toolName -eq 'Workflow') {
  $wfText = [string](Get-JsonProp $argsObj 'script')
  $wfFiles = @([string](Get-JsonProp $argsObj 'scriptPath'))
  $wfName = [string](Get-JsonProp $argsObj 'name')
  if ($wfName -match '^[\w.-]+$') {
    foreach ($cd in $claudeDirs) { $wfFiles += @(Get-ChildItem -Path (Join-Path $cd "workflows\$wfName.*") -File -ErrorAction SilentlyContinue | ForEach-Object FullName) }
  }
  foreach ($wfFile in $wfFiles) {
    if ($wfFile -and (Test-Path -LiteralPath $wfFile -PathType Leaf)) { $wfText += "`n" + (Get-Content -LiteralPath $wfFile -Raw -ErrorAction SilentlyContinue) }
  }
  # A model name can also arrive through args and be read by the script at run time.
  $argLeaves = New-Object 'System.Collections.Generic.List[string]'
  $walk = { param($o) if ($o -is [string]) { $argLeaves.Add($o) } elseif ($o -is [System.Management.Automation.PSCustomObject]) { foreach ($p in $o.PSObject.Properties) { & $walk $p.Value } } elseif ($o -is [System.Collections.IEnumerable]) { foreach ($x in $o) { & $walk $x } } }
  & $walk (Get-JsonProp $argsObj 'args')
  # A quoted string that is exactly a Fable model name, wherever it is assigned in the script.
  $namesFable = ($wfText -match '(?i)(["''`])\s*(?:claude-)?fable[-.\w\[\]]*\s*\1') -or @($argLeaves | Where-Object { $_ -match '(?i)^\s*(?:claude-)?fable(?:[-.\d\[\]a-z]*)?\s*$' }).Count -gt 0
} elseif ($toolName -eq 'Skill') {
  $skillArg = [string](Get-JsonProp $argsObj 'skill')
  $skillName = $skillArg -replace '^.*:', ''
  if ($skillName -match '^[\w.-]+$') {
    # shortcut: plugin skills (name:skill) are not looked up under plugin caches; add when a plugin skill sets a model.
    foreach ($cd in $claudeDirs) {
      foreach ($sf in @(Get-ChildItem -Path (Join-Path $cd "skills\$skillName\SKILL.md"), (Join-Path $cd "skills\synced\*\$skillName\SKILL.md") -File -ErrorAction SilentlyContinue)) {
        $front = [regex]::Match("$(Get-Content -LiteralPath $sf.FullName -Raw -ErrorAction SilentlyContinue)", '\A\s*---\r?\n([\s\S]*?)\r?\n---')
        if ($front.Success -and $front.Groups[1].Value -match $fableModel) { $namesFable = $true }
      }
    }
  }
}
if ($namesFable -and -not (Test-OwnerApproved $payload $ownerFablePhrase -OneShot 'fable')) {
  Write-GuardDecision $effProvider 'deny' "Blocked Fable escalation without owner approval: this $toolName call names a Fable model. Ask in chat; run it only after the owner's newest message has '$ownerFablePhrase' on its own line; one approval allows one call."
}

# The owner-approval gates trust the session transcript, so agents must not write to transcripts.
$transcriptFile = [string](Get-JsonProp $payload 'transcript_path')
if ([string]::IsNullOrWhiteSpace($transcriptFile)) { $transcriptFile = [string](Get-JsonProp $payload 'transcriptPath') }
$transcriptLeaf = if ($transcriptFile) { [regex]::Escape((Split-Path -Leaf $transcriptFile)) } else { '(?!)' }
$transcriptPath = '(?:\.claude[\\/]+projects[\\/][^\r\n]*?\.jsonl|\.gemini[\\/]+antigravity[\\/]+brain[\\/][^\r\n]*?\.jsonl|\.codex[\\/]+sessions[\\/][^\r\n]*?\.jsonl|' + $transcriptLeaf + ')'
$transcriptRef = '(?i)' + $transcriptPath
$touchesTranscript = $false
if ($toolName -in @('edit_file', 'write_file', 'Edit', 'Write', 'MultiEdit', 'NotebookEdit')) {
  foreach ($pProp in @('Path', 'TargetFile', 'file_path', 'path', 'notebook_path')) {
    if ([string](Get-JsonProp $argsObj $pProp) -match $transcriptRef) { $touchesTranscript = $true }
  }
} elseif ($cmd -match $transcriptRef) {
  # Write verbs inside single-quoted text (rg 'git rm', jq filters) are search text, unless that text names the transcript.
  $cmdCode = [regex]::Replace($cmd, "'[^'\r\n]*'", { param($m) if ($m.Value -match $transcriptRef) { $m.Value } else { "''" } })
  # shortcut: a path in a variable, cd then a relative redirect, 8.3 names, or node/python writes still pass; see docs/hooks.md.
  $touchesTranscript = ($cmdCode -match '(?i)\b(?:Add-Content|Set-Content|Out-File|Tee-Object|Move-Item|Rename-Item|Remove-Item|New-Item|tee|mv|rm|truncate|sed\s+-i)\b|::(?:Write|Append)All|StreamWriter|OpenWrite|\.Write(?:Line)?\(') -or
    ($cmd -match ('(?i)(?<![\d&=-])>{1,2}\s*["'']?[^\s"''|;&]*?' + $transcriptPath))
}
if ($touchesTranscript) {
  Write-GuardDecision $effProvider 'deny' 'Blocked edit on a session transcript: transcripts record what the owner typed, so agents may read them but never write to them.'
}

# 2. 0-token Graphify freshness check and concurrency-safe automatic AST rebuild before any Graphify query.
$graphifyExecutable = $executablePattern -f 'graphify(?:\.exe)?'
$pythonExecutable = $executablePattern -f 'python(?:[0-9.]+)?(?:\.exe)?'
$graphifyShellQuery = '(?:^|[;&|\r\n])\s*&?\s*(?:{0}|{1}\s+-m\s+graphify)\s+(?:query|path|explain)\b' -f $graphifyExecutable, $pythonExecutable
$isGraphifyQuery = ($mcpServer -eq 'graphify') -or ($cmd -match $graphifyShellQuery)
$codexGraphifyMcp = $effProvider -eq 'codex' -and $mcpServer -eq 'graphify' -and -not $RefreshGraphify

if ($fingerprintHelperFailed) {
  if ($isGraphifyQuery) {
    Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: the fingerprint helper could not be loaded.'
  }
  Write-GuardDecision $effProvider 'allow'
}

if ($isGraphifyQuery) {
  if ($payload.PSObject.Properties['testGraphifyCheck'] -and $null -ne $payload.testGraphifyCheck) {
    $tg = $payload.testGraphifyCheck
    if ([bool]$tg.stale -and (-not [bool]$tg.rebuildOk)) {
      Write-GuardDecision $effProvider 'deny' "Blocked stale Graphify query: 0-token AST rebuild ('graphify update . --force') failed."
    }
    Write-GuardDecision $effProvider 'allow'
  }

  $graphOut = Join-Path $root "graphify-out"
  $pyMarker = Join-Path $graphOut ".graphify_python"
  $graphJson = Join-Path $graphOut "graph.json"
  if (-not (Test-Path -LiteralPath $graphJson -PathType Leaf)) {
    Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: graph.json is missing. Initialize the local graph and retry.'
  }
  if (-not (Test-Path -LiteralPath $pyMarker -PathType Leaf)) {
    Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: the local Graphify Python marker is missing.'
  }
  try {
    $graphPy = ([System.IO.File]::ReadAllText($pyMarker)).Trim()
    if ([string]::IsNullOrWhiteSpace($graphPy) -or -not (Test-Path -LiteralPath $graphPy -PathType Leaf)) {
      Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: the local Graphify Python executable is unavailable.'
    }
    $lockFile = Join-Path $graphOut ".printwork-ast.lock"
    $lockHandle = $null
    $lockWaitMs = if ($codexGraphifyMcp) { 20000 } else { 10000 }
    if ($env:PRINTWORK_AST_LOCK_WAIT_MS) {
      $parsedWait = 0
      if ([int]::TryParse($env:PRINTWORK_AST_LOCK_WAIT_MS, [ref]$parsedWait)) {
        $lockWaitMs = [Math]::Max(500, [Math]::Min(15000, $parsedWait))
      }
    }
    $lockDeadline = [DateTime]::UtcNow.AddMilliseconds($lockWaitMs)
    while ([DateTime]::UtcNow -le $lockDeadline) {
      try {
        $lockHandle = [System.IO.File]::Open($lockFile, [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
        break
      } catch {
        Start-Sleep -Milliseconds 150
      }
    }
    if ($null -eq $lockHandle) {
      Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: could not acquire the local AST lock. Retry after the current refresh finishes.'
    }

    try {
      $head = (& git --literal-pathspecs -C $root rev-parse HEAD 2>$null | Out-String).Trim()
      if ($LASTEXITCODE -ne 0 -or $head -notmatch '^(?:[a-f0-9]{40}|[a-f0-9]{64})$') {
        Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: Git HEAD could not be verified.'
      }
      $codeFp = Get-PrintWorkCodeAstFingerprint $root
      if ($codeFp -notmatch '^[a-f0-9]{64}$') {
        Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: the AST source fingerprint could not be verified.'
      }
      $graphHash = (Get-FileHash -LiteralPath $graphJson -Algorithm SHA256).Hash
      $astStampFile = Join-Path $graphOut ".printwork-ast-stamp.json"
      $needsAstUpdate = $true
      $needsCommitSync = $true

      if (Test-Path -LiteralPath $astStampFile -PathType Leaf) {
        try {
          $astStamp = Get-Content -LiteralPath $astStampFile -Raw | ConvertFrom-Json
          if ([string]$astStamp.codeAstFingerprint -eq $codeFp -and
              $astStamp.PSObject.Properties['graphSha256'] -and [string]$astStamp.graphSha256 -eq $graphHash) {
            $needsAstUpdate = $false
          }
          if ((-not $needsAstUpdate) -and ([string]$astStamp.head -eq $head)) {
            $needsCommitSync = $false
          }
        } catch {
          $needsAstUpdate = $true
          $needsCommitSync = $true
        }
      }

      if ($needsAstUpdate -and -not $RefreshGraphify) {
        if ($null -ne $lockHandle) {
          $lockHandle.Dispose()
          $lockHandle = $null
        }
        # Give the worker its own streams so the hook host can finish reading
        # our reply if the worker outlives the bounded wait.
        $start = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
        $start.WorkingDirectory = $root
        $windows = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
        $start.UseShellExecute = $windows
        if ($windows) {
          $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
        } else {
          $start.RedirectStandardInput = $true
          $start.RedirectStandardOutput = $true
          $start.RedirectStandardError = $true
        }
        $workerArgs = if ($windows) {
          @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath, '-Root', $root, '-Provider', $effProvider, '-RefreshGraphify')
        } else {
          @('-NoProfile', '-File', $PSCommandPath, '-Root', $root, '-Provider', $effProvider, '-RefreshGraphify')
        }
        foreach ($argument in $workerArgs) {
          $start.ArgumentList.Add($argument)
        }
        $worker = [Diagnostics.Process]::Start($start)
        $refreshOk = $false
        try {
          if (-not $windows) { $worker.StandardInput.Close() }
          $refreshWaitMs = if ($codexGraphifyMcp) { 45000 } else { 15000 }
          if ($worker.WaitForExit($refreshWaitMs) -and $worker.ExitCode -eq 0 -and (Test-Path -LiteralPath $astStampFile -PathType Leaf)) {
            try {
              $newStamp = Get-Content -LiteralPath $astStampFile -Raw | ConvertFrom-Json
              $latestGraphHash = (Get-FileHash -LiteralPath $graphJson -Algorithm SHA256).Hash
              if ([string]$newStamp.codeAstFingerprint -eq $codeFp -and
                  [string]$newStamp.head -eq $head -and
                  $newStamp.PSObject.Properties['graphSha256'] -and
                  ([string]$newStamp.graphSha256 -eq $latestGraphHash)) {
                $refreshOk = $true
              }
            } catch {
              $refreshOk = $false
            }
          }
        } finally {
          $worker.Dispose()
        }
        if (-not $refreshOk) {
          Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: the local graph is stale. A background refresh was started. Retry when it finishes.'
        }
        $needsAstUpdate = $false
        $needsCommitSync = $false
      }

      if ($needsAstUpdate) {
        Push-Location -LiteralPath $root
        try {
          & $graphPy -m graphify update . --force *> $null
          if ($LASTEXITCODE -ne 0) {
            Write-GuardDecision $effProvider 'deny' "Blocked stale Graphify query: 0-token AST rebuild ('graphify update . --force') failed with exit code $LASTEXITCODE."
          }
        } finally {
          Pop-Location
        }
      }

      if ($needsAstUpdate -or $needsCommitSync) {
        $syncScript = @'
import hashlib, json, os, sys
from pathlib import Path
gp = Path(sys.argv[1])
head = sys.argv[2]
pid = sys.argv[3]
raw = gp.read_bytes()
data = json.loads(raw)
if data.get("built_at_commit") != head:
    data["built_at_commit"] = head
    tmp = gp.with_suffix(f".json.{pid}.pwtmp")
    raw = json.dumps(data, ensure_ascii=False).encode("utf-8")
    tmp.write_bytes(raw)
    os.replace(tmp, gp)
print(hashlib.sha256(raw).hexdigest())
'@
        $validatedGraphHash = ($syncScript | & $graphPy - $graphJson $head "$PID" 2>$null | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $validatedGraphHash -notmatch '^[a-f0-9]{64}$') {
            Write-GuardDecision $effProvider 'deny' "Blocked Graphify query: failed to synchronize built_at_commit metadata."
          }
        $currentHead = (& git --literal-pathspecs -C $root rev-parse HEAD 2>$null | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $currentHead -ne $head -or (Get-PrintWorkCodeAstFingerprint $root) -ne $codeFp) {
          Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: source or HEAD changed during the refresh. Retry.'
        }
        if ((Get-FileHash -LiteralPath $graphJson -Algorithm SHA256).Hash -ne $validatedGraphHash) {
          Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: graph.json changed during verification. Retry.'
        }
        $stampTmp = "${astStampFile}.$PID.tmp"
        $stampJson = @{
          head               = $head
          codeAstFingerprint = $codeFp
          graphSha256        = $validatedGraphHash
          updatedUtc         = [DateTime]::UtcNow.ToString("o")
        } | ConvertTo-Json -Compress
        [System.IO.File]::WriteAllText($stampTmp, $stampJson, (New-Object System.Text.UTF8Encoding($false)))
        if (Test-Path -LiteralPath $astStampFile -PathType Leaf) {
          [System.IO.File]::Replace($stampTmp, $astStampFile, [NullString]::Value)
        } else {
          [System.IO.File]::Move($stampTmp, $astStampFile)
        }
      }
    } finally {
      if ($null -ne $lockHandle) {
        $lockHandle.Dispose()
      }
    }
  } catch {
    Write-GuardDecision $effProvider 'deny' 'Blocked Graphify query: the local graph could not be verified or refreshed.'
  }
}

# 3. Extract target file paths for direct file edits and Serena symbol edits.
$patchCwd = if ($effProvider -eq 'codex' -and $payload.PSObject.Properties['cwd']) { [string]$payload.cwd } else { '' }
$isDirectEdit = $false
$isSerenaEdit = $false
$editTargets = New-Object 'System.Collections.Generic.List[string]'

if ($toolName -in @('edit_file', 'write_file', 'Edit', 'Write', 'MultiEdit')) {
  $isDirectEdit = $true
  if ($null -ne $argsObj) {
    foreach ($pProp in @('Path', 'TargetFile', 'file_path', 'path')) {
      if ($argsObj.PSObject.Properties[$pProp]) {
        $rel = Normalize-RepoRelPath ([string]$argsObj.$pProp) $root
        if ($rel) { $editTargets.Add($rel) }
      }
    }
  }
} elseif ($toolName -in @('apply_patch', 'ApplyPatch')) {
  $isDirectEdit = $true
  foreach ($path in (Get-PatchPaths $argsObj)) {
    $rel = Normalize-RepoRelPath $path $root $patchCwd
    if ($rel) { $editTargets.Add($rel) }
  }
} elseif ($mcpServer -eq 'serena' -and $mcpTool -in @('replace_content', 'replace_in_files', 'replace_symbol_body', 'insert_after_symbol', 'insert_before_symbol', 'rename_symbol', 'safe_delete_symbol')) {
  $isSerenaEdit = $true
  $isDryRun = ($null -ne $mcpArgs) -and $mcpArgs.PSObject.Properties['dry_run'] -and ([bool]$mcpArgs.dry_run -eq $true)
  $serenaRel = ""
  if ($null -ne $mcpArgs) {
    foreach ($sProp in @('relative_path', 'RelativePath', 'path', 'Path')) {
      if ($mcpArgs.PSObject.Properties[$sProp]) {
        $serenaRel = Normalize-RepoRelPath ([string]$mcpArgs.$sProp) $root
        break
      }
    }
  }
  if ($mcpTool -eq 'replace_in_files' -and (-not $isDryRun)) {
    if ([string]::IsNullOrWhiteSpace($serenaRel) -or ($serenaRel -match '[\*\?]')) {
      Write-GuardDecision $effProvider 'deny' "Blocked unscoped Serena replace_in_files: specify a concrete file in relative_path (or set dry_run=true) so safety and Level 1 gates can verify the target."
    }
    $diskCandidate = Join-Path $root ($serenaRel.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
    if (Test-Path -LiteralPath $diskCandidate -PathType Container) {
      Write-GuardDecision $effProvider 'deny' "Blocked directory-scoped Serena replace_in_files on '$serenaRel': specify an exact file path in relative_path."
    }
  }
  if ((-not $isDryRun) -and $serenaRel) {
    $editTargets.Add($serenaRel)
  }
}

$isCodeRead = $false
$isCodeGrep = $false
$isNarrowRead = $false
$readRel = ""
if ($toolName -in @('read_file', 'Read', 'Grep') -and $null -ne $argsObj) {
  foreach ($sProp in @('Path', 'file_path', 'path')) {
    if ($argsObj.PSObject.Properties[$sProp] -and $null -ne $argsObj.$sProp -and
        ((Unquote-ArgString $argsObj.$sProp) -replace '^.*[\\/]', '') -match '^\.env(?:\.(?!example$)[^/\\]+)?$') {
      Write-GuardDecision $effProvider 'deny' 'Blocked reading local .env secret files.'
    }
  }
}
if ($toolName -in @('read_file', 'Read') -and $null -ne $argsObj) {
  foreach ($rProp in @('Path', 'file_path', 'path')) {
    if ($argsObj.PSObject.Properties[$rProp]) {
      $readRel = Normalize-RepoRelPath (Unquote-ArgString $argsObj.$rProp) $root
      break
    }
  }
  if ($readRel -match '^(server/(src|tests)|crates|client/(src|tests))/.*\.(rs|cs)$' -and
      $readRel -notmatch '\.Designer\.cs$' -and $readRel -notmatch '(^|/)\.dev/') {
    $isCodeRead = $true
    if ($argsObj.PSObject.Properties['StartLine'] -and $argsObj.PSObject.Properties['EndLine'] -and
        $null -ne $argsObj.StartLine -and $null -ne $argsObj.EndLine) {
      try {
        $span = [int]$argsObj.EndLine - [int]$argsObj.StartLine + 1
        if ($span -ge 1 -and $span -le 120) { $isNarrowRead = $true }
      } catch {}
    } elseif ($argsObj.PSObject.Properties['limit'] -and $null -ne $argsObj.limit) {
      try {
        if ([int]$argsObj.limit -ge 1 -and [int]$argsObj.limit -le 120) { $isNarrowRead = $true }
      } catch {}
    }
  }
} elseif ($toolName -eq 'Grep' -and $null -ne $argsObj) {
  $grepRel = ""
  if ($argsObj.PSObject.Properties['path'] -and $null -ne $argsObj.path) {
    $grepRel = Normalize-RepoRelPath (Unquote-ArgString $argsObj.path) $root
  }
  if ([string]::IsNullOrWhiteSpace($grepRel) -or
      $grepRel -match '^(server/(src|tests)|crates|client/(src|tests)|server|crates|client)(/|$)') {
    $isCodeGrep = $true
  }
}

if ($editTargets.Count -gt 0 -or $isCodeRead -or $isCodeGrep) {
  $txPath = ""
  foreach ($txProp in @('transcriptPath', 'transcript_path')) {
    if ($payload.PSObject.Properties[$txProp] -and $null -ne $payload.$txProp) {
      $txPath = [string]$payload.$txProp
      break
    }
  }

  $usedGraphify = $false
  $usedSerena = $isSerenaEdit
  $graphifyErrored = $false
  $serenaErrored = $false
  $priorCodeReads = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

  if (-not (Get-Command Read-PrintWorkNormalizedTranscript -ErrorAction SilentlyContinue)) {
    Write-GuardDecision $effProvider 'allow'
  }
  $normEntries = Read-PrintWorkNormalizedTranscript -TranscriptPath $txPath
  $lastMcpServerCalled = ""
  $pendingGraphify = $false
  $pendingSerena = $false
  $pendingCodeReads = New-Object 'System.Collections.Generic.List[string]'
  foreach ($rec in $normEntries) {
    $isDenial = $rec.PSObject.Properties['IsHookDenial'] -and [bool]$rec.IsHookDenial
    if ($rec.Role -eq 'tool_result') {
      if ($isDenial) {
        $pendingGraphify = $false
        $pendingSerena = $false
        $pendingCodeReads.Clear()
      } elseif ($rec.PSObject.Properties['McpUnavailable'] -and [bool]$rec.McpUnavailable -and ($lastMcpServerCalled -in @('graphify', 'serena'))) {
        $graphifyErrored = $true
        $serenaErrored = $true
        $pendingGraphify = $false
        $pendingSerena = $false
        $pendingCodeReads.Clear()
      } elseif ([bool]$rec.IsError) {
        if ($lastMcpServerCalled -eq 'serena') { $serenaErrored = $true }
        elseif ($lastMcpServerCalled -eq 'graphify') { $graphifyErrored = $true }
        $pendingGraphify = $false
        $pendingSerena = $false
        $pendingCodeReads.Clear()
      } else {
        if ($pendingGraphify) { $usedGraphify = $true; $pendingGraphify = $false }
        if ($pendingSerena) { $usedSerena = $true; $pendingSerena = $false }
        foreach ($pcr in $pendingCodeReads) { [void]$priorCodeReads.Add($pcr) }
        $pendingCodeReads.Clear()
      }
      $lastMcpServerCalled = ""
      continue
    }
    if ($pendingGraphify) { $usedGraphify = $true; $pendingGraphify = $false }
    if ($pendingSerena) { $usedSerena = $true; $pendingSerena = $false }
    foreach ($pcr in $pendingCodeReads) { [void]$priorCodeReads.Add($pcr) }
    $pendingCodeReads.Clear()
    $entryHadMcp = $false
    foreach ($tc in @($rec.ToolCalls)) {
      if ($null -eq $tc -or -not $tc.Name) { continue }
      $tcName = [string]$tc.Name
      $tcArgs = $tc.Args

      if ($tcName -eq 'call_mcp_tool' -and $null -ne $tcArgs -and $tcArgs.PSObject.Properties['ServerName']) {
        $srv = Normalize-McpServerName $tcArgs.ServerName
        $lastMcpServerCalled = $srv
        $entryHadMcp = $true
        if ($srv -eq 'graphify') { $pendingGraphify = $true }
        if ($srv -eq 'serena') {
          $pendingSerena = $true
        }
      } elseif ($tcName -match '^mcp__(.+?)__(.+)$') {
        $normSrv = Normalize-McpServerName $Matches[1]
        if ($normSrv -eq 'graphify') {
          $lastMcpServerCalled = 'graphify'
          $entryHadMcp = $true
          $pendingGraphify = $true
        } elseif ($normSrv -eq 'serena') {
          $lastMcpServerCalled = 'serena'
          $entryHadMcp = $true
          $pendingSerena = $true
        }
      } elseif ($tcName -in @('list_resources', 'read_resource') -and $null -ne $tcArgs -and $tcArgs.PSObject.Properties['ServerName']) {
        $srv = Normalize-McpServerName $tcArgs.ServerName
        if ($srv -in @('graphify', 'serena')) {
          $lastMcpServerCalled = $srv
          $entryHadMcp = $true
        }
      } elseif ($tcName -in @('run_command', 'Bash', 'PowerShell', 'shell', 'exec_command') -and $null -ne $tcArgs) {
        $runCmdTxt = ""
        foreach ($cp in @('CommandLine', 'command', 'cmd')) {
          if ($tcArgs.PSObject.Properties[$cp] -and $null -ne $tcArgs.$cp) {
            $runCmdTxt = Unquote-ArgString $tcArgs.$cp
            break
          }
        }
        if (Test-PrintWorkGraphifyCliCommand $runCmdTxt) {
          $lastMcpServerCalled = 'graphify-cli'
          $entryHadMcp = $true
          $pendingGraphify = $true
        }
      } elseif ($tcName -in @('read_file', 'Read') -and $null -ne $tcArgs) {
        if (-not $isDenial) {
          foreach ($rp in @('Path', 'file_path', 'path')) {
            if ($tcArgs.PSObject.Properties[$rp]) {
              $rr = Normalize-RepoRelPath ([string]$tcArgs.$rp) $root
              if ($rr -match '^(server/(src|tests)|crates|client/(src|tests))/.*\.(rs|cs)$' -and
                  $rr -notmatch '\.Designer\.cs$' -and $rr -notmatch '(^|/)\.dev/') {
                $pendingCodeReads.Add($rr)
              }
              break
            }
          }
        }
      }
    }
    if ($isDenial) {
      $pendingGraphify = $false
      $pendingSerena = $false
      $pendingCodeReads.Clear()
      $lastMcpServerCalled = ""
    } elseif ($rec.PSObject.Properties['McpUnavailable'] -and [bool]$rec.McpUnavailable -and ($lastMcpServerCalled -in @('graphify', 'serena'))) {
      $graphifyErrored = $true
      $serenaErrored = $true
      $pendingGraphify = $false
      $pendingSerena = $false
    } elseif ([bool]$rec.IsError) {
      if ($lastMcpServerCalled -eq 'serena') { $serenaErrored = $true }
      elseif ($lastMcpServerCalled -eq 'graphify') { $graphifyErrored = $true }
    }
    if (-not $entryHadMcp -and @($rec.ToolCalls).Count -gt 0) {
      $lastMcpServerCalled = ""
    }
  }
  if ($pendingGraphify) { $usedGraphify = $true }
  if ($pendingSerena) { $usedSerena = $true }
  foreach ($pcr in $pendingCodeReads) { [void]$priorCodeReads.Add($pcr) }

  $swarmInfo = if (Get-Command Get-PrintWorkSwarmParentInfo -ErrorAction SilentlyContinue) {
    Get-PrintWorkSwarmParentInfo $txPath
  } else {
    [PSCustomObject]@{ IsSwarmWorker = $false; ParentSessionId = ''; ParentTranscriptPath = '' }
  }
  if ($swarmInfo.IsSwarmWorker) {
    if ($swarmInfo.ParentTranscriptPath -and (Get-Command Get-PrintWorkParentMcpSurvey -ErrorAction SilentlyContinue)) {
      $parentSurvey = Get-PrintWorkParentMcpSurvey $swarmInfo.ParentTranscriptPath
      if ($parentSurvey.UsedGraphify) { $usedGraphify = $true }
      if ($parentSurvey.UsedSerena) { $usedSerena = $true }
    }
  }

  # Owner 2026-12-14 (#106): Graphify and Serena are optional aids; no hard PreToolUse block on reading, grepping, or editing Rust/C#.

  # 3b. Level 1 / Sensitive-Zone enforcement (requires active working checkpoint with Notion/owner_direct + approved SITEMAP spec + approval).
  $checkRoot = $root
  $sessionAgent = ""
  if ($payload.PSObject.Properties['testLevel1Gate'] -and $null -ne $payload.testLevel1Gate) {
    $lg = $payload.testLevel1Gate
    if ($lg.PSObject.Properties['root'] -and $lg.root) {
      $checkRoot = (Resolve-Path -LiteralPath ([string]$lg.root)).Path
    }
    if ($lg.PSObject.Properties['agent'] -and $lg.agent) {
      $sessionAgent = [string]$lg.agent
    }
  } else {
    $sessId = ""
    foreach ($sField in @('conversationId', 'session_id')) {
      if ($payload.PSObject.Properties[$sField] -and $payload.$sField) {
        $sessId = [string]$payload.$sField
        break
      }
    }
    if ($sessId) {
      $provPrefix = if ($effProvider -eq 'gemini') { 'gemini' } elseif ($effProvider -eq 'claude') { 'claude' } else { 'codex' }
      $sessionAgent = "${provPrefix}:${sessId}"
    }
  }

  $touchedZones = New-Object 'System.Collections.Generic.List[string]'
  $requiredCpTargets = New-Object 'System.Collections.Generic.List[string]'
  foreach ($et in $editTargets) {
    $relNorm = Normalize-RepoRelPath $et $checkRoot
    # ADR #83: heavy-tier files (sensitive zones, VERSION, Cargo, hook wiring) need the Level 1 checkpoint.
    $zone = Get-PrintWorkSensitiveZone $relNorm
    if (-not $zone -and (Get-PrintWorkChangeTier @($relNorm)) -eq 'heavy') { $zone = 'heavy-tier' }
    if ($zone) {
      if (-not $touchedZones.Contains($zone)) { $touchedZones.Add($zone) }
      if (-not $requiredCpTargets.Contains($relNorm)) { $requiredCpTargets.Add($relNorm) }
    }
  }

  $requiresLevel1 = ($touchedZones.Count -gt 0)
  if (($editTargets.Count -gt 0) -and $requiresLevel1 -and ($env:GITHUB_ACTIONS -ne 'true')) {
    # Checkpoints from every worktree live in the main checkout (see Get-PrintWorkSharedRoot).
    $handoffBase = if (Get-Command Get-PrintWorkSharedRoot -ErrorAction SilentlyContinue) { Get-PrintWorkSharedRoot $checkRoot } else { $checkRoot }
    $handoffDir = Join-Path (Join-Path $handoffBase '.dev') 'handoff'
    $approvedSpecs = Get-PrintWorkApprovedSpecs $checkRoot
    $hasSitemap = Test-Path -LiteralPath (Join-Path (Join-Path (Join-Path $checkRoot 'docs') 'designs') 'SITEMAP.md') -PathType Leaf
    $validCheckpoint = $false
    $provPrefix = if ($effProvider -eq 'gemini') { 'gemini' } elseif ($effProvider -eq 'claude') { 'claude' } else { 'codex' }
    $allowedCpAgents = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
    if ($sessionAgent) { [void]$allowedCpAgents.Add($sessionAgent) }
    if ($swarmInfo.IsSwarmWorker -and $swarmInfo.ParentSessionId) {
      [void]$allowedCpAgents.Add("${provPrefix}:$($swarmInfo.ParentSessionId)")
    }

    if (Test-Path -LiteralPath $handoffDir -PathType Container) {
      foreach ($taskDir in (Get-ChildItem -LiteralPath $handoffDir -Directory)) {
        $cpFile = Join-Path $taskDir.FullName "checkpoint.json"
        if (-not (Test-Path -LiteralPath $cpFile -PathType Leaf)) { continue }
        try {
          $cp = Get-Content -LiteralPath $cpFile -Raw | ConvertFrom-Json
        } catch {
          continue
        }
        $cpState = if ($cp.PSObject.Properties['state'] -and $cp.state) { [string]$cp.state } else { "" }
        $cpAgent = if ($cp.PSObject.Properties['agent'] -and $cp.agent) { [string]$cp.agent } else { "" }
        if ($cpState -cne 'working') { continue }
        if ($allowedCpAgents.Count -gt 0 -and (-not $allowedCpAgents.Contains($cpAgent))) { continue }

        $ts = if ($cp.PSObject.Properties['task_source'] -and $cp.task_source) { [string]$cp.task_source } else { "" }
        $ds = if ($cp.PSObject.Properties['design_spec'] -and $cp.design_spec) { ([string]$cp.design_spec).Replace('\', '/').Trim() } else { "" }
        $ap = if ($cp.PSObject.Properties['approval'] -and $cp.approval) { ([string]$cp.approval).Trim() } else { "" }

        if ($ts -cnotmatch '^(gh:[1-9][0-9]*:doing:[A-Za-z0-9._@-]{2,64}|notion:[A-Za-z0-9-]{8,64}:doing:[A-Za-z0-9._@-]{2,64}|owner_direct(:[^\r\n]{1,200})?)$') { continue }
        if (-not $ds) { continue }
        if ($hasSitemap -and (-not $approvedSpecs.Contains($ds))) { continue }
        if ($ap.Length -lt 8) { continue }

        $cpPaths = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
        $rawPaths = if ($cp.PSObject.Properties['paths'] -and $cp.paths) { @($cp.paths) } else { @() }
        foreach ($p in $rawPaths) { [void]$cpPaths.Add((Normalize-RepoRelPath ([string]$p) $checkRoot)) }

        $coversRequired = $true
        foreach ($rt in $requiredCpTargets) {
          if (-not $cpPaths.Contains($rt)) {
            $coversRequired = $false
            break
          }
        }
        if (-not $coversRequired) { continue }

        $validCheckpoint = $true
        break
      }
    }

    if (-not $validCheckpoint) {
      $zoneDesc = "sensitive zone(s) [$($touchedZones -join ', ')]"
      Write-GuardDecision $effProvider 'deny' "Blocked edit on ${zoneDesc}: heavy-tier (Level 1) tasks require owner approval, an approved design_spec in docs/designs/SITEMAP.md (or docs/domain.md), task_source ('gh:<issue>:doing:<assignee>' or 'owner_direct'), and an active working checkpoint saved via 'pwsh -File scripts/tooling/handoff.ps1 Save' listing the target file(s)."
    }
  }

  # 3c. Ponytail gate (ADR #156): a code edit waits until this agent has loaded ponytail at level ultra.
  # Evidence is a read of ponytail/SKILL.md (or a Skill call) in the agent's own transcript, after the last compaction.
  # No transcript (test fixtures) means no gate. Shell writes do not pass through here.
  $ponyTargets = @($editTargets | Where-Object {
      ($_ -match '^(client|server|crates|scripts|deploy|\.agents/hooks)/.+\.(rs|cs|ps1|py|js|html|css|sql|sh)$') -or ($_ -match '^\.githooks/')
    })
  $ponyTx = $txPath
  if (-not $ponyTx -and $effProvider -eq 'gemini' -and [string](Get-JsonProp $payload 'conversationId') -match '^[0-9A-Fa-f-]{8,64}$') {
    # Antigravity may leave the transcript path out; it is at a fixed place per conversation (as in Test-OwnerDirective).
    $ponyTx = Join-Path $HOME (".gemini\antigravity\brain\$($Matches[0])\.system_generated\logs\transcript.jsonl")
  }
  $subagentId = [string](Get-JsonProp $payload 'agent_id')
  if ($ponyTx -and $effProvider -eq 'claude' -and $subagentId -match '^[A-Za-z0-9_-]{1,128}$') {
    # Claude keeps a subagent's own transcript at <session>/subagents/agent-<id>.jsonl next to the session file.
    # When that file is not there, the session transcript is used, so the parent's read counts.
    $subTx = Join-Path (Join-Path (Join-Path (Split-Path -Parent $ponyTx) ([IO.Path]::GetFileNameWithoutExtension($ponyTx))) 'subagents') "agent-$subagentId.jsonl"
    if (Test-Path -LiteralPath $subTx -PathType Leaf) { $ponyTx = $subTx }
  }
  if ($ponyTargets.Count -gt 0 -and $ponyTx -and (Test-PrintWorkSafeTranscriptPath $ponyTx) -and ($env:GITHUB_ACTIONS -ne 'true')) {
    # The shared reader only parses the last 800 lines. Scan the whole file for the few lines that can matter (a
    # mention of ponytail or a compaction mark) and let the shared reader parse just those. A scan that fails or
    # runs past 10 seconds counts as not loaded; the owner's switch still works then.
    $ponyLoaded = $false
    try {
      $ponyLines = New-Object 'System.Collections.Generic.List[string]'
      $ponyClock = [Diagnostics.Stopwatch]::StartNew()
      $ponyReader = [IO.StreamReader]::new([IO.FileStream]::new($ponyTx, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]'ReadWrite,Delete'))
      try {
        while ($null -ne ($ponyLine = $ponyReader.ReadLine())) {
          if ($ponyClock.Elapsed.TotalSeconds -gt 10) { throw 'ponytail scan ran out of time' }
          if ($ponyLine.IndexOf('ponytail', [StringComparison]::Ordinal) -ge 0 -or $ponyLine.IndexOf('compact_boundary', [StringComparison]::Ordinal) -ge 0 -or
              $ponyLine.IndexOf('"compacted"', [StringComparison]::Ordinal) -ge 0) { $ponyLines.Add($ponyLine) }
        }
      } finally { $ponyReader.Dispose() }
      $ponyTail = [string[]]@($ponyLines | Select-Object -Last 400)
      foreach ($rec in (Read-PrintWorkNormalizedTranscript -TranscriptPath $ponyTx -Lines $ponyTail)) {
        if ($rec.Role -eq 'compact') { $ponyLoaded = $false; continue }
        foreach ($tc in @($rec.ToolCalls)) {
          if ($null -eq $tc -or -not $tc.Name -or $null -eq $tc.Args) { continue }
          $tcName = [string]$tc.Name
          if ($tcName -eq 'Skill') {
            if ([string](Get-JsonProp $tc.Args 'skill') -match '(^|:)ponytail$') { $ponyLoaded = $true }
          } elseif ($tcName -match '^(Read|read_file|view_file|Bash|PowerShell|shell|local_shell|exec_command|run_command|exec)$|__read_file$') {
            # 'exec' is Codex code mode: one call whose input is a script such as tools.exec_command({cmd:"Get-Content ..."}).
            $argText = try { $tc.Args | ConvertTo-Json -Depth 8 -Compress } catch { '' }
            if ($argText -match 'ponytail[\\/]+SKILL\.md') { $ponyLoaded = $true }
          }
        }
      }
    } catch {
      $ponyLoaded = $false
    }
    if (-not $ponyLoaded -and -not (Test-OwnerDirective $payload $effProvider $ownerPonytailOffPhrase @($ownerPonytailOnPhrase))) {
      $sharedBase = if (Get-Command Get-PrintWorkSharedRoot -ErrorAction SilentlyContinue) { Get-PrintWorkSharedRoot $root } else { $root }
      $ponySkill = (Join-Path $sharedBase '.agents/skills/ponytail/SKILL.md').Replace('\', '/')
      Write-GuardDecision $effProvider 'deny' "Blocked code edit: load ponytail at level ultra first (read $ponySkill and apply level `"ultra`" for the rest of this session; a subagent reads it itself), then retry. The owner can switch this off with '$ownerPonytailOffPhrase' on its own line."
    }
  }
}

Write-GuardDecision $effProvider 'allow'
