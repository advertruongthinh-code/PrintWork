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

$blockedRules = @(
  @{ Pattern = 'git\s+push\b[^\r\n]*(\s--force(\s|$)|\s-f(\s|$)|\s--force-with-lease(\s|$))'; Reason = 'Blocked force-push to preserve pushed Git history.' },
  @{ Pattern = 'git\s+reset\s+--hard\b'; Reason = 'Blocked git reset --hard to prevent accidental data loss.' },
  @{ Pattern = '\.keytab\b'; Reason = 'Blocked direct shell access to Kerberos keytab files.' },
  @{ Pattern = '(?i)(Get-Content|type|cat|more|head|tail)\b[^\r\n]*(^|[\s"''\\/])\.env($|[\s"''\.]|\.(?!example))'; Reason = 'Blocked reading local .env secret files.' },
  @{ Pattern = 'git\s+push\b[^\r\n]*\s(\S*:)?(refs/heads/)?main(\s|$)'; Reason = 'Blocked direct push to main; push a branch and open a Pull Request.' },
  @{ Pattern = 'git\s+push\b[^\r\n]*\s--no-verify(\s|$)'; Reason = 'Blocked git push --no-verify; pre-push guard must run.' },
  @{ Pattern = 'git\s+config\b[^\r\n]*core\.hooksPath'; Reason = 'Blocked changing core.hooksPath; ask the owner.' }
)

foreach ($rule in $blockedRules) {
  if ($cmd -match $rule.Pattern) {
    $resp = @{ decision = "deny"; reason = $rule.Reason } | ConvertTo-Json -Compress
    Write-Output $resp
    exit 0
  }
}

Write-Output '{"decision":"allow"}'
exit 0
