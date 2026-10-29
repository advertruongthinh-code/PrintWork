#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$running = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -match '^(Claude|ChatGPT|Codex)$' })
if ($running.Count) { throw 'Quit Claude, ChatGPT and Codex completely before running this file.' }
foreach ($name in @('KIE_API_KEY', 'DEEPSEEK_API_KEY')) {
    if (-not [Environment]::GetEnvironmentVariable($name, 'Process')) {
        $value = [Environment]::GetEnvironmentVariable($name, 'User')
        if ($value) { [Environment]::SetEnvironmentVariable($name, $value, 'Process') }
    }
}
python (Join-Path $PSScriptRoot 'switch.py') deepseek claude install
if ($LASTEXITCODE -ne 0) { throw 'Provider switch failed; no success is claimed.' }
