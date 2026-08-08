[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot '..\Tooling.Common.psm1') -Force -DisableNameChecking

$root = Get-PrintWorkRoot
$tools = Get-ProjectToolPaths
$fixture = Join-Path $root '.tooling\staging\verify-graphify-unicode'

if (Test-Path -LiteralPath $fixture) {
    Remove-Item -Recurse -Force -LiteralPath $fixture
}
New-Item -ItemType Directory -Force -Path $fixture | Out-Null

try {
    [System.IO.File]::WriteAllText(
        (Join-Path $fixture 'kiểm-tra.py'),
        "MESSAGE = 'tiếng Việt'`n",
        (New-Object System.Text.UTF8Encoding($false))
    )

    $previousEncoding = $env:PYTHONIOENCODING
    $env:PYTHONIOENCODING = 'cp1252'
    try {
        $raw = & $tools.GraphifyPython (Join-Path $root 'scripts\tooling\graphify-corpus-state.py') --root $fixture
        if ($LASTEXITCODE -ne 0) { throw 'Graphify corpus state failed with a cp1252 stdout encoding.' }
    } finally {
        $env:PYTHONIOENCODING = $previousEncoding
    }

    $state = $raw | ConvertFrom-Json
    if ($state.codeFiles -ne 1 -or @($state.codePaths)[0] -notmatch 'kiểm-tra\.py$') {
        throw 'Graphify corpus state did not preserve the Unicode path.'
    }
} finally {
    Remove-Item -Recurse -Force -LiteralPath $fixture -ErrorAction SilentlyContinue
}

Write-Host '[PASS] Graphify corpus fingerprints survive Windows cp1252 output with Unicode paths.' -ForegroundColor Green
