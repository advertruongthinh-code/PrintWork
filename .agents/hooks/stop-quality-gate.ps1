Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Allow-Stop {
  Write-Output '{"decision":"allow"}'
  exit 0
}

function Normalize-ArgString([object]$rawVal) {
  if ($null -eq $rawVal) {
    return ""
  }
  $s = [string]$rawVal
  if ($s.Length -ge 2 -and $s.StartsWith('"') -and $s.EndsWith('"')) {
    try {
      $unquoted = $s | ConvertFrom-Json
      if ($null -ne $unquoted) {
        $s = [string]$unquoted
      }
    } catch {
      $s = $s.Trim('"')
    }
  }
  return $s.Replace('\', '/')
}

function Normalize-RepoPath([string]$rawPath, [string]$repoRoot) {
  if ([string]::IsNullOrWhiteSpace($rawPath)) {
    return ""
  }
  $p = $rawPath.Replace('\', '/').Trim()
  $rootNorm = $repoRoot.Replace('\', '/').TrimEnd('/') + '/'
  if ($p.StartsWith($rootNorm, [System.StringComparison]::OrdinalIgnoreCase)) {
    $p = $p.Substring($rootNorm.Length)
  }
  while ($p.StartsWith('./')) {
    $p = $p.Substring(2)
  }
  return $p.ToLowerInvariant()
}

$raw = [Console]::In.ReadToEnd()
if ([string]::IsNullOrWhiteSpace($raw)) {
  Allow-Stop
}

try {
  $payload = $raw | ConvertFrom-Json
} catch {
  Allow-Stop
}

$termReason = if ($payload.PSObject.Properties['terminationReason']) { [string]$payload.terminationReason } else { "" }
if ($termReason -ne 'NO_TOOL_CALL') {
  Allow-Stop
}

if ($payload.PSObject.Properties['fullyIdle'] -and ($payload.fullyIdle -eq $false)) {
  Allow-Stop
}

if ($payload.PSObject.Properties['executionNum']) {
  if ([int]$payload.executionNum -ge 3) {
    Allow-Stop
  }
} elseif ($payload.PSObject.Properties['continuationActive'] -and ($payload.continuationActive -eq $true)) {
  Allow-Stop
}

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..\..")).Path
. (Join-Path $root "scripts\tooling\compute-fingerprints.ps1")

$editedSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
$productEditedSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
$clientEdited = $false
$serverEdited = $false
$desktopUiEdited = $false
$readPngAfterLastUiEdit = $false
$uiSkillLoaded = $false
$invokedReview = $false
$stampFresh = $true
$verifyFresh = $true

if ($payload.PSObject.Properties['testOverride'] -and $null -ne $payload.testOverride) {
  $ov = $payload.testOverride
  if ($ov.PSObject.Properties['editedPaths']) {
    foreach ($p in @($ov.editedPaths)) {
      $norm = Normalize-RepoPath (Normalize-ArgString $p) $root
      if (($norm -match '^(client/src|client/tests|server/src|crates/|scripts/tooling|\.agents/hooks|installer)/') -and ($norm -notmatch '(^|/)\.dev/')) {
        [void]$editedSet.Add($norm)
        if ($norm -match '^(client/src|client/tests|server/src|crates/)/' -or $norm -match '^crates/') {
          [void]$productEditedSet.Add($norm)
        }
        if ($norm -match '^(client/src|client/tests)/') {
          $clientEdited = $true
        }
        if ($norm -match '^(server/src|crates/)/' -or $norm -match '^crates/') {
          $serverEdited = $true
        }
        if ($norm -match '^client/src/printwork\.desktop/.*\.(xaml|cs|resx)$') {
          $desktopUiEdited = $true
        }
      }
    }
  }
  $verifyFresh = if ($ov.PSObject.Properties['verifyFresh']) { [bool]$ov.verifyFresh } else { $false }
  $stampFresh = if ($ov.PSObject.Properties['stampFresh']) { [bool]$ov.stampFresh } else { $false }
  $uiSkillLoaded = if ($ov.PSObject.Properties['uiSkillLoaded']) { [bool]$ov.uiSkillLoaded } else { $false }
  $readPngAfterLastUiEdit = if ($ov.PSObject.Properties['readPngAfterLastUiEdit']) { [bool]$ov.readPngAfterLastUiEdit } else { $false }
  $invokedReview = if ($ov.PSObject.Properties['invokedReview']) { [bool]$ov.invokedReview } else { $false }
} else {
  $transcriptPath = if ($payload.PSObject.Properties['transcriptPath']) { [string]$payload.transcriptPath } else { "" }
  if ([string]::IsNullOrWhiteSpace($transcriptPath) -or (-not (Test-Path -LiteralPath $transcriptPath -PathType Leaf))) {
    Allow-Stop
  }

  $lines = @(Get-Content -LiteralPath $transcriptPath -Tail 800)
  $entries = New-Object 'System.Collections.Generic.List[object]'
  $lastUserIdx = -1
  for ($i = 0; $i -lt $lines.Count; $i++) {
    $line = $lines[$i]
    if ([string]::IsNullOrWhiteSpace($line)) {
      continue
    }
    try {
      $obj = $line | ConvertFrom-Json
      $entries.Add($obj)
      if ($obj.PSObject.Properties['source'] -and ([string]$obj.source -eq 'USER')) {
        $lastUserIdx = $entries.Count - 1
      }
    } catch {
      # Skip malformed or truncated transcript lines safely.
    }
  }

  # Scan full history slice for loaded UI design/audit skills.
  foreach ($entry in $entries) {
    if (-not $entry.PSObject.Properties['source'] -or ([string]$entry.source -ne 'MODEL')) {
      continue
    }
    if (-not $entry.PSObject.Properties['tool_calls'] -or $null -eq $entry.tool_calls) {
      continue
    }
    foreach ($tc in @($entry.tool_calls)) {
      if ($null -eq $tc) { continue }
      $toolName = if ($tc.PSObject.Properties['name']) { [string]$tc.name } else { "" }
      if ($toolName -eq 'read_file' -and $tc.PSObject.Properties['args'] -and $null -ne $tc.args -and $tc.args.PSObject.Properties['Path']) {
        $readPath = Normalize-ArgString $tc.args.Path
        if ($readPath -match '(impeccable|ui-ux-pro-max)/.*\.md$' -or $readPath -match '(^|/)PRODUCT\.md$') {
          $uiSkillLoaded = $true
        }
      }
    }
  }

  for ($idx = $lastUserIdx + 1; $idx -lt $entries.Count; $idx++) {
    $entry = $entries[$idx]
    if (-not $entry.PSObject.Properties['source'] -or ([string]$entry.source -ne 'MODEL')) {
      continue
    }
    if (-not $entry.PSObject.Properties['tool_calls'] -or $null -eq $entry.tool_calls) {
      continue
    }
    foreach ($tc in @($entry.tool_calls)) {
      if ($null -eq $tc) {
        continue
      }
      $toolName = if ($tc.PSObject.Properties['name']) { [string]$tc.name } else { "" }
      $toolArgs = if ($tc.PSObject.Properties['args']) { $tc.args } else { $null }
      if ($null -eq $toolArgs) {
        continue
      }

      if ($toolName -eq 'call_mcp_tool') {
        $mcpTool = if ($toolArgs.PSObject.Properties['ToolName']) { Normalize-ArgString $toolArgs.ToolName } else { "" }
        $mcpArgs = if ($toolArgs.PSObject.Properties['Arguments']) { $toolArgs.Arguments } else { $null }
        if ($mcpTool -in @('replace_in_files', 'replace_symbol_body', 'insert_after_symbol', 'insert_before_symbol', 'rename_symbol', 'safe_delete_symbol') -and $null -ne $mcpArgs) {
          $toolName = $mcpTool
          $toolArgs = $mcpArgs
        }
      }

      if ($toolName -in @('edit_file', 'write_file', 'replace_in_files', 'replace_symbol_body', 'insert_after_symbol', 'insert_before_symbol', 'rename_symbol', 'safe_delete_symbol')) {
        $rawTarget = ""
        foreach ($prop in @('Path', 'TargetFile', 'RelativePath', 'relative_path')) {
          if ($toolArgs.PSObject.Properties[$prop]) {
            $rawTarget = Normalize-RepoPath (Normalize-ArgString $toolArgs.$prop) $root
            break
          }
        }
        $isWatchedPath = (($rawTarget -match '^(client/src|client/tests|server/src|server/migrations|crates|scripts/tooling|\.agents/hooks|\.githooks|installer)/') -or
                          ($rawTarget -match '^(cargo\.toml|cargo\.lock|client/directory\.build\.props|client/printwork\.sln|\.agents/hooks\.json)$')) -and
                         ($rawTarget -notmatch '(^|/)\.dev/')
        if ($isWatchedPath) {
          [void]$editedSet.Add($rawTarget)
          if (($rawTarget -match '^(client/src|client/tests|server/src|server/migrations|crates)/') -or
              ($rawTarget -match '^(cargo\.toml|cargo\.lock|client/directory\.build\.props|client/printwork\.sln)$')) {
            [void]$productEditedSet.Add($rawTarget)
            $invokedReview = $false
          }
          if (($rawTarget -match '^(client/src|client/tests)/') -or
              ($rawTarget -match '^client/(directory\.build\.props|printwork\.sln)$')) {
            $clientEdited = $true
          }
          if (($rawTarget -match '^(server/(src|migrations)|crates)/') -or ($rawTarget -match '^cargo\.(toml|lock)$')) {
            $serverEdited = $true
          }
          if ($rawTarget -match '^client/src/printwork\.desktop/.*\.(xaml|cs|resx|manifest)$') {
            $desktopUiEdited = $true
            $readPngAfterLastUiEdit = $false
          }
        }
      } elseif ($toolName -eq 'read_file') {
        $readPath = if ($toolArgs.PSObject.Properties['Path']) { Normalize-ArgString $toolArgs.Path } else { "" }
        if ($readPath -match '(^|/)(screenshots|\.dev/runs)/.*\.png$') {
          $readPngAfterLastUiEdit = $true
        }
        if ($readPath -match '(code-review-and-quality|ponytail-review|ponytail-audit)/SKILL\.md$') {
          $invokedReview = $true
        }
      } elseif ($toolName -eq 'invoke_subagent') {
        $subType = if ($toolArgs.PSObject.Properties['TypeName']) { Normalize-ArgString $toolArgs.TypeName } else { "" }
        if ($subType -match 'code-reviewer|test-engineer|security-auditor') {
          $invokedReview = $true
        }
      }
    }
  }

  $bypassStamps = $payload.PSObject.Properties['testBypassDiskStamps'] -and ($payload.testBypassDiskStamps -eq $true)
  if ($editedSet.Count -gt 0 -and (-not $bypassStamps)) {
    $verifyFresh = $false
    $verifyStampFile = Join-Path $root ".dev\runs\latest\verify-stamp.json"
    if (Test-Path -LiteralPath $verifyStampFile -PathType Leaf) {
      try {
        $vStamp = Get-Content -LiteralPath $verifyStampFile -Raw | ConvertFrom-Json
        $expectedVerifyFp = Get-PrintWorkVerifyFingerprint $root
        $scopes = if ($vStamp.PSObject.Properties['scopes']) { @($vStamp.scopes | ForEach-Object { [string]$_ }) } else { @() }
        $hasRepo = ($scopes -contains 'All') -or ($scopes -contains 'Repo')
        $hasClient = (-not $clientEdited) -or ($scopes -contains 'All') -or ($scopes -contains 'Client')
        $hasServer = (-not $serverEdited) -or ($scopes -contains 'All') -or ($scopes -contains 'Server')
        $uiSmokeOk = (-not $clientEdited) -or ($env:OS -ne 'Windows_NT') -or ($env:GITHUB_ACTIONS -eq 'true') -or (-not [bool]$vStamp.skipUiSmoke)
        if (([string]$vStamp.status -eq 'PASS') -and
            ([string]$vStamp.verifyFingerprint -eq $expectedVerifyFp) -and
            $hasRepo -and $hasClient -and $hasServer -and $uiSmokeOk) {
          $verifyFresh = $true
        }
      } catch {
        $verifyFresh = $false
      }
    }
  }

  if ($desktopUiEdited -and (-not $bypassStamps)) {
    $stampFresh = $false
    $stampFile = Join-Path $root ".dev\runs\latest\ui-smoke-stamp.json"
    if (Test-Path -LiteralPath $stampFile -PathType Leaf) {
      try {
        $stampObj = Get-Content -LiteralPath $stampFile -Raw | ConvertFrom-Json
        $expectedFp = Get-PrintWorkDesktopFingerprint $root
        if (([string]$stampObj.status -eq 'PASS') -and ([string]$stampObj.desktopFingerprint -eq $expectedFp)) {
          $stampFresh = $true
        }
      } catch {
        $stampFresh = $false
      }
    }
  }
}

if ($editedSet.Count -eq 0) {
  Allow-Stop
}

$reasons = @()
if (-not $verifyFresh) {
  $reasons += "Code or tooling changed without a matching .dev/runs/latest/verify-stamp.json; run 'pwsh -File scripts/tooling/verify.ps1 -Scope Repo,Client' (or full verify.ps1)."
}
if ($desktopUiEdited -and (-not $stampFresh)) {
  $reasons += "Desktop UI changed without a matching .dev/runs/latest/ui-smoke-stamp.json; run 'pwsh -File scripts/tooling/verify.ps1 -Scope Repo,Client'."
}
if ($desktopUiEdited -and (-not $uiSkillLoaded)) {
  $reasons += "Desktop UI changed without loading the UI audit skill; read '.agents/skills/impeccable/SKILL.md' and '.agents/skills/impeccable/reference/audit.native.md' before auditing screenshots."
}
if ($desktopUiEdited -and (-not $readPngAfterLastUiEdit)) {
  $reasons += "Desktop UI changed without inspecting rendered PNG screenshots after the last UI edit; call read_file on the rendered screenshots in .dev/runs/latest/screenshots/ and audit UI/UX."
}
if ($productEditedSet.Count -ge 1 -and (-not $invokedReview)) {
  $reasons += "Product or test code was modified without an independent review/QA check; invoke code-reviewer/test-engineer/security-auditor (or run code-review-and-quality / ponytail-review) before finishing."
}

if ($reasons.Count -gt 0) {
  $resp = @{
    decision = "continue"
    reason   = "PYRAMID OF TRUST GATE: " + ($reasons -join " ")
  } | ConvertTo-Json -Compress
  Write-Output $resp
  exit 0
}

Allow-Stop
