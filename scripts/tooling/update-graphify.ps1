[CmdletBinding()]
param(
    [switch]$Debounced,
    [switch]$Force,
    [switch]$CheckOnly,
    [switch]$ManualSemanticPass,
    [switch]$Background,
    [switch]$MarkDirty,
    [string]$DirtyReason = 'manual',
    [int]$LockTimeoutSeconds = 30
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Tooling.Common.psm1') -Force
$root = Get-PrintWorkRoot
$tools = Get-ProjectToolPaths
$stateDir = Ensure-Directory (Join-Path $root '.tooling\state\graphify')
$statePath = Join-Path $stateDir 'freshness.json'
$lockPath = Join-Path $stateDir 'update.lock'
$dirtyPath = Join-Path $stateDir 'dirty.json'
$graphPath = Join-Path $root 'graphify-out\graph.json'
$backgroundSuspendPath = Join-Path $stateDir 'background-suspend.json'

if (-not (Test-Path -LiteralPath $tools.GraphifyPython) -or -not (Test-Path -LiteralPath $tools.Graphify)) {
    throw 'Graphify environment is not installed. Run bootstrap.ps1 first.'
}

function Invoke-GraphifyNative {
    param(
        [Parameter(Mandatory)][string[]]$Arguments,
        [Parameter(Mandatory)][string]$FailureMessage
    )

    # Windows PowerShell 5.1 converts native stderr into ErrorRecord objects.
    # Graphify writes non-fatal warnings there, so temporarily keep them
    # non-terminating and use the native exit code as the source of truth.
    $previousPreference = $ErrorActionPreference
    $exitCode = 1
    try {
        $ErrorActionPreference = 'Continue'
        & $tools.Graphify @Arguments
        $exitCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previousPreference
    }
    if ($exitCode -ne 0) { throw "$FailureMessage (exit code $exitCode)." }
}

function Test-BackgroundRefreshSuspended {
    if (-not (Test-Path -LiteralPath $backgroundSuspendPath)) { return $false }
    try {
        $record = Get-Content -Raw -LiteralPath $backgroundSuspendPath | ConvertFrom-Json
        if ($record.pid -and (Get-Process -Id ([int]$record.pid) -ErrorAction SilentlyContinue)) { return $true }
    } catch {}
    Remove-Item -Force -LiteralPath $backgroundSuspendPath -ErrorAction SilentlyContinue
    return $false
}

function Write-GraphifyDirtyMarker {
    param(
        [Parameter(Mandatory)][string]$Reason,
        [object]$Corpus
    )

    $record = [ordered]@{
        markedAt = [DateTime]::UtcNow.ToString('o')
        reason = $Reason
    }
    if ($Corpus) {
        $record.codeFingerprint = $Corpus.codeFingerprint
        $record.semanticFingerprint = $Corpus.semanticFingerprint
    }
    Write-Utf8NoBomAtomic -Path $dirtyPath -Content (($record | ConvertTo-Json -Depth 10) + "`n")
}

function Clear-GraphifyDirtyMarker {
    Remove-Item -LiteralPath $dirtyPath -Force -ErrorAction SilentlyContinue
}

function Get-GraphifyCorpusState {
    $corpusScript = Join-Path $root 'scripts\tooling\graphify-corpus-state.py'
    $raw = & $tools.GraphifyPython $corpusScript --root $root
    if ($LASTEXITCODE -ne 0) { throw 'Could not compute Graphify corpus fingerprints.' }
    return ($raw | ConvertFrom-Json)
}

if ($MarkDirty) {
    $dirtyCorpus = Get-GraphifyCorpusState
    Write-GraphifyDirtyMarker -Reason $DirtyReason -Corpus $dirtyCorpus
    [pscustomobject]@{ dirtyMarker = $true; codeFingerprint = $dirtyCorpus.codeFingerprint }
    exit 0
}

if ($Background -and (Test-BackgroundRefreshSuspended)) { exit 0 }

$stream = $null
$deadline = [DateTime]::UtcNow.AddSeconds($LockTimeoutSeconds)
while (-not $stream -and [DateTime]::UtcNow -lt $deadline) {
    try { $stream = [System.IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None') }
    catch [System.IO.IOException] { Start-Sleep -Milliseconds 150 }
}
if (-not $stream) { throw "Timed out waiting for Graphify update lock: $lockPath" }

$current = $null
try {
    if ($Background -and (Test-BackgroundRefreshSuspended)) { exit 0 }
    $current = Get-GraphifyCorpusState
    $previous = $null
    if (Test-Path -LiteralPath $statePath) {
        try { $previous = Get-Content -Raw -LiteralPath $statePath | ConvertFrom-Json } catch { $previous = $null }
    }

    $semanticStatus = 'not-built'
    if ($previous -and $previous.semanticStatus) {
        $semanticStatus = [string]$previous.semanticStatus
        if ($semanticStatus -eq 'fresh' -and $previous.semanticFingerprint -ne $current.semanticFingerprint) {
            $semanticStatus = 'semantic-update-required'
        }
    }
    if ([int]$current.semanticFiles -eq 0) { $semanticStatus = 'not-built' }

    $hasDirtyMarker = Test-Path -LiteralPath $dirtyPath
    $codeFresh = $previous -and $previous.codeFingerprint -eq $current.codeFingerprint -and (Test-Path -LiteralPath $graphPath) -and -not $hasDirtyMarker
    if ($CheckOnly) {
        [pscustomobject]@{
            codeFresh = [bool]$codeFresh
            dirtyMarker = [bool]$hasDirtyMarker
            semanticStatus = $semanticStatus
            codeFingerprint = $current.codeFingerprint
            semanticFingerprint = $current.semanticFingerprint
            graphExists = Test-Path -LiteralPath $graphPath
        } | ConvertTo-Json -Depth 10
        if (-not $codeFresh -or $semanticStatus -eq 'semantic-update-required') { exit 2 }
        exit 0
    }

    if ($Debounced -and $previous -and $previous.updatedAt) {
        $last = [DateTime]::Parse([string]$previous.updatedAt).ToUniversalTime()
        if (([DateTime]::UtcNow - $last).TotalSeconds -lt 1.5 -and -not $Force) { exit 0 }
    }

    $env:PYTHONHASHSEED = '0'
    $env:GRAPHIFY_MAX_WORKERS = '1'
    Push-Location $root
    try {
        if ($ManualSemanticPass) {
            Invoke-GraphifyNative -Arguments @('extract', $root, '--no-viz') -FailureMessage 'Manual semantic Graphify pass failed'
            $semanticStatus = 'fresh'
        } elseif (-not (Test-Path -LiteralPath $graphPath)) {
            Invoke-GraphifyNative -Arguments @('extract', $root, '--code-only', '--no-viz') -FailureMessage 'Initial code-only Graphify build failed'
        } elseif (-not $codeFresh -or $Force) {
            Invoke-GraphifyNative -Arguments @('update', $root) -FailureMessage 'Graphify structural update failed'
        }
    } finally { Pop-Location }

    $after = Get-GraphifyCorpusState
    if ($after.codeFingerprint -ne $current.codeFingerprint) {
        Write-GraphifyDirtyMarker -Reason 'changed-during-update' -Corpus $after
        throw 'Graphify sources changed during refresh; query is blocked until the next refresh succeeds.'
    }
    $state = [ordered]@{
        updatedAt = [DateTime]::UtcNow.ToString('o')
        codeFingerprint = $after.codeFingerprint
        semanticFingerprint = $after.semanticFingerprint
        semanticStatus = $semanticStatus
        codeFiles = $after.codeFiles
        semanticFiles = $after.semanticFiles
        profile = 'watch'
        graphPath = 'graphify-out/graph.json'
    }
    Write-Utf8NoBomAtomic -Path $statePath -Content (($state | ConvertTo-Json -Depth 10) + "`n")
    if (-not (Test-Path -LiteralPath $graphPath)) { throw 'Graphify completed without graphify-out/graph.json.' }
    Clear-GraphifyDirtyMarker
    [pscustomobject]@{ codeFresh=$true; semanticStatus=$semanticStatus; graph=$graphPath }
} catch {
    if ($current) {
        try { Write-GraphifyDirtyMarker -Reason 'refresh-failed' -Corpus $current } catch {}
    }
    throw
} finally {
    if ($stream) { $stream.Dispose() }
}
