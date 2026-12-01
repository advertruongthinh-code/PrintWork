$ErrorActionPreference = 'Stop'
$guard = Join-Path $PSScriptRoot '../../.agents/hooks/pre-tool-guard.ps1'
$pwsh = (Get-Process -Id $PID).Path
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$fixture = Join-Path $tempRoot ('printwork-graphify-guard-' + [Guid]::NewGuid().ToString('N'))
$graphDir = Join-Path $fixture 'graphify-out'

function Assert-GraphifyDenied([string]$ExpectedReason, [string]$Command = '') {
  $payload = if ($Command) {
    @{ tool_name = 'Bash'; tool_input = @{ command = $Command } } | ConvertTo-Json -Compress
  } else {
    '{"tool_name":"mcp__graphify__query_graph","tool_input":{"question":"fixture"}}'
  }
  $raw = $payload | & $pwsh -NoProfile -File $guard -Provider codex -Root $fixture
  if ($LASTEXITCODE -ne 0) {
    throw "Graphify hook exited without a decision: $LASTEXITCODE"
  }
  $result = $raw | ConvertFrom-Json
  if ($result.decision -ne 'block' -or $result.reason -notlike "*$ExpectedReason*") {
    throw "Expected Graphify to block with '$ExpectedReason', got: $raw"
  }
}

New-Item -ItemType Directory -Path $graphDir -Force | Out-Null
try {
  Assert-GraphifyDenied 'graph.json is missing'
  Assert-GraphifyDenied 'graph.json is missing' 'graphify.exe query fixture'
  Assert-GraphifyDenied 'graph.json is missing' '& "E:/Local Tools/graphify.exe" query fixture'
  Assert-GraphifyDenied 'graph.json is missing' 'python -m graphify query fixture'
  Assert-GraphifyDenied 'graph.json is missing' '& "E:/Local Tools/python.exe" -m graphify query fixture'
  Assert-GraphifyDenied 'graph.json is missing' "Set-Location E:/PrintWork`ngraphify query fixture"
  [IO.File]::WriteAllText((Join-Path $graphDir 'graph.json'), '{}')
  Assert-GraphifyDenied 'Python marker is missing'
  $marker = Join-Path $graphDir '.graphify_python'
  [IO.File]::WriteAllText($marker, (Join-Path $fixture 'absent-python'))
  Assert-GraphifyDenied 'Python executable is unavailable'
  [IO.File]::WriteAllText($marker, $pwsh)

  $lock = [IO.File]::Open((Join-Path $graphDir '.printwork-ast.lock'), 'CreateNew', 'ReadWrite', 'None')
  try {
    Assert-GraphifyDenied 'could not acquire the local AST lock'
  } finally {
    $lock.Dispose()
  }
  # Git hooks export repository paths. Leave the temporary fixture outside that context.
  $gitPaths = @{}
  foreach ($name in 'GIT_DIR', 'GIT_COMMON_DIR', 'GIT_WORK_TREE') {
    $gitPaths[$name] = [Environment]::GetEnvironmentVariable($name)
    [Environment]::SetEnvironmentVariable($name, $null)
  }
  try {
    Assert-GraphifyDenied 'Git HEAD could not be verified'
  } finally {
    foreach ($name in $gitPaths.Keys) {
      [Environment]::SetEnvironmentVariable($name, $gitPaths[$name])
    }
  }
  $helperDir = Join-Path $fixture 'scripts/tooling'
  New-Item -ItemType Directory -Path $helperDir -Force | Out-Null
  [IO.File]::WriteAllText((Join-Path $helperDir 'compute-fingerprints.ps1'), "throw 'Fixture helper failure'")
  Assert-GraphifyDenied 'fingerprint helper could not be loaded'
  Write-Output 'PASS Graphify freshness guard blocks missing prerequisites and lock contention'
} finally {
  $resolved = (Resolve-Path -LiteralPath $fixture).Path
  if ([IO.Path]::GetDirectoryName($resolved).TrimEnd([IO.Path]::DirectorySeparatorChar) -ne
      $tempRoot.TrimEnd([IO.Path]::DirectorySeparatorChar)) {
    throw "Unexpected fixture cleanup location: $resolved"
  }
  Remove-Item -LiteralPath $resolved -Recurse -Force
}
