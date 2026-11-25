Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$raw = [Console]::In.ReadToEnd()
if ([string]::IsNullOrWhiteSpace($raw)) {
  Write-Output '{"decision":"allow"}'
  exit 0
}

try {
  $payload = $raw | ConvertFrom-Json
} catch {
  Write-Output '{"decision":"allow"}'
  exit 0
}

$cmd = ""
if ($payload.PSObject.Properties['toolCall'] -and $payload.toolCall.PSObject.Properties['args']) {
  $argsObj = $payload.toolCall.args
  if ($argsObj.PSObject.Properties['CommandLine']) {
    $cmd = [string]$argsObj.CommandLine
  }
}

$gitCmdPrefix = '(?:^|[;&|]\s*)git(?:\s+(?:-[Cc]\s+(?:"[^"]+"|''[^'']+''|\S+)|--[a-z0-9-]+(?:=\S+)?|-[a-zA-Z]))*\s+'

$blockedRules = @(
  @{ Pattern = "${gitCmdPrefix}push\b[^\r\n]*(\s--force(\s|$)|\s-f(\s|$)|\s--force-with-lease(\s|$))"; Reason = 'Blocked force-push to preserve pushed Git history.' },
  @{ Pattern = "${gitCmdPrefix}reset\s+--hard\b"; Reason = 'Blocked git reset --hard to prevent accidental data loss.' },
  @{ Pattern = '\.keytab\b'; Reason = 'Blocked direct shell access to Kerberos keytab files.' },
  @{ Pattern = '(?i)(Get-Content|type|cat|more|head|tail)\b[^\r\n]*(^|[\s"''\\/])\.env($|[\s"'']|\.(?!example($|[\s"''])))'; Reason = 'Blocked reading local .env secret files.' },
  @{ Pattern = "${gitCmdPrefix}push\b[^\r\n]*\s--no-verify(\s|$)"; Reason = 'Blocked git push --no-verify; pre-push guard must run.' },
  @{ Pattern = "${gitCmdPrefix}config\b[^\r\n]*core\.hooksPath"; Reason = 'Blocked changing core.hooksPath; ask the owner.' }
)

foreach ($rule in $blockedRules) {
  if ($cmd -match $rule.Pattern) {
    $resp = @{ decision = "deny"; reason = $rule.Reason } | ConvertTo-Json -Compress
    Write-Output $resp
    exit 0
  }
}

$skipStampCheck = ($payload.PSObject.Properties['skipVerifyStampCheck'] -and ($payload.skipVerifyStampCheck -eq $true))
if ((-not $skipStampCheck) -and ($cmd -match "${gitCmdPrefix}(commit|push)\b")) {
  $verifyOk = $false
  $root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..\..")).Path
  $needsServer = Test-Path -LiteralPath (Join-Path $root "Cargo.toml")
  $needsClient = Test-Path -LiteralPath (Join-Path $root "client\PrintWork.sln")
  $isLocalWin = ($env:OS -eq 'Windows_NT') -and ($env:GITHUB_ACTIONS -ne 'true')

  if ($payload.PSObject.Properties['testVerifyFresh'] -and ($null -ne $payload.testVerifyFresh)) {
    $fpOk = [bool]$payload.testVerifyFresh
    $scopes = if ($payload.PSObject.Properties['testScopes']) { @($payload.testScopes | ForEach-Object { [string]$_ }) } else { @('All') }
    $skipUi = if ($payload.PSObject.Properties['testSkipUiSmoke']) { [bool]$payload.testSkipUiSmoke } else { $false }
    $scopeOk = ($scopes -contains 'All') -or (
      ($scopes -contains 'Repo') -and
      ((-not $needsClient) -or ($scopes -contains 'Client')) -and
      ((-not $needsServer) -or ($scopes -contains 'Server'))
    )
    $uiOk = (-not $isLocalWin) -or (-not $skipUi)
    $verifyOk = $fpOk -and $scopeOk -and $uiOk
  } else {
    $fpHelper = Join-Path $root "scripts\tooling\compute-fingerprints.ps1"
    $stampFile = Join-Path $root ".dev\runs\latest\verify-stamp.json"
    if ((Test-Path -LiteralPath $fpHelper -PathType Leaf) -and (Test-Path -LiteralPath $stampFile -PathType Leaf)) {
      try {
        . $fpHelper
        $stampObj = Get-Content -LiteralPath $stampFile -Raw | ConvertFrom-Json
        $expectedFp = Get-PrintWorkVerifyFingerprint $root
        $scopes = if ($stampObj.PSObject.Properties['scopes']) { @($stampObj.scopes | ForEach-Object { [string]$_ }) } else { @() }
        $skipUi = if ($stampObj.PSObject.Properties['skipUiSmoke']) { [bool]$stampObj.skipUiSmoke } else { $true }
        $scopeOk = ($scopes -contains 'All') -or (
          ($scopes -contains 'Repo') -and
          ((-not $needsClient) -or ($scopes -contains 'Client')) -and
          ((-not $needsServer) -or ($scopes -contains 'Server'))
        )
        $uiOk = (-not $isLocalWin) -or (-not $skipUi)
        if (([string]$stampObj.status -eq 'PASS') -and
            ([string]$stampObj.verifyFingerprint -eq $expectedFp) -and
            $scopeOk -and $uiOk) {
          $verifyOk = $true
        }
      } catch {
        $verifyOk = $false
      }
    }
  }

  if (-not $verifyOk) {
    $resp = @{
      decision = "deny"
      reason   = "Blocked git commit/push: .dev/runs/latest/verify-stamp.json is missing, stale, or incomplete (requires full Repo+Server+Client + UI smoke pass). Run 'pwsh -File scripts/tooling/verify.ps1' first."
    } | ConvertTo-Json -Compress
    Write-Output $resp
    exit 0
  }
}

Write-Output '{"decision":"allow"}'
exit 0
