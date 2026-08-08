[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('SessionStart','SubagentStart','UserPromptSubmit','PreToolUse','PostToolUse','Stop','SessionEnd')]
    [string]$Event
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Tooling.Common.psm1') -Force
$root = Get-PrintWorkRoot
$tools = Get-ProjectToolPaths
$env:SERENA_HOME = Join-Path $root '.tooling\state\serena-home'
$runtimeBins = @((Split-Path -Parent $tools.Node),(Split-Path -Parent $tools.Uv),(Split-Path -Parent $tools.Pwsh))
foreach ($runtimeBin in $runtimeBins) { if (-not (($env:Path -split ';') -contains $runtimeBin)) { $env:Path = "$runtimeBin;$env:Path" } }
$stateDir = Ensure-Directory (Join-Path $root '.tooling\state\hooks')
$logDir = Ensure-Directory (Join-Path $root '.tooling\logs')
$logPath = Join-Path $logDir 'hooks.ndjson'
$raw = [Console]::In.ReadToEnd()
if (-not $raw) { $raw = '{}' }

$depth = 0
if ($env:PRINTWORK_HOOK_DEPTH) { [int]::TryParse($env:PRINTWORK_HOOK_DEPTH, [ref]$depth) | Out-Null }
if ($depth -ge 1) { exit 0 }
$env:PRINTWORK_HOOK_DEPTH = [string]($depth + 1)

function Write-HookLog([string]$Level, [string]$Message) {
    $record = [ordered]@{ts=[DateTime]::UtcNow.ToString('o');event=$Event;level=$Level;message=$Message}
    $line = ($record | ConvertTo-Json -Compress) + "`n"
    try { [System.IO.File]::AppendAllText($logPath, $line, (New-Object System.Text.UTF8Encoding($false))) } catch {}
}

function Quote-ProcessArgument([string]$Value) {
    if ($Value -notmatch '[\s"]') { return $Value }
    return '"' + ($Value -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"'
}

function Invoke-HookProcess {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [string[]]$Arguments = @(),
        [string]$InputText = '',
        [int]$TimeoutSeconds = 10,
        [hashtable]$Environment = @{}
    )
    if (-not (Test-Path -LiteralPath $FilePath) -and -not (Get-Command $FilePath -ErrorAction SilentlyContinue)) {
        return [pscustomobject]@{ExitCode=127;StdOut='';StdErr="Missing executable: $FilePath";TimedOut=$false}
    }
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = $FilePath
    $info.Arguments = (@($Arguments | ForEach-Object { Quote-ProcessArgument $_ }) -join ' ')
    $info.WorkingDirectory = $root
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($key in $Environment.Keys) { $info.EnvironmentVariables[$key] = [string]$Environment[$key] }
    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $info
    [void]$process.Start()
    if ($InputText) { $process.StandardInput.Write($InputText) }
    $process.StandardInput.Close()
    $stdoutTask = $process.StandardOutput.ReadToEndAsync()
    $stderrTask = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
        try { $process.Kill() } catch {}
        return [pscustomobject]@{ExitCode=124;StdOut=$stdoutTask.Result;StdErr=$stderrTask.Result;TimedOut=$true}
    }
    return [pscustomobject]@{ExitCode=$process.ExitCode;StdOut=$stdoutTask.Result;StdErr=$stderrTask.Result;TimedOut=$false}
}

function Invoke-PowerShellHook([string]$Script, [string[]]$Arguments = @(), [int]$TimeoutSeconds = 10) {
    return Invoke-HookProcess -FilePath 'powershell.exe' -Arguments (@('-NoProfile','-ExecutionPolicy','Bypass','-File',$Script) + $Arguments) -InputText '' -TimeoutSeconds $TimeoutSeconds
}

function Get-InputObject {
    try { return $raw | ConvertFrom-Json } catch { return [pscustomobject]@{} }
}

function Get-ToolName($InputObject) {
    foreach ($name in @('tool_name','toolName')) {
        if ($InputObject.PSObject.Properties.Name -contains $name) { return [string]$InputObject.$name }
    }
    return ''
}

function Add-ContextFromJson([System.Collections.Generic.List[string]]$Contexts, [string]$JsonText) {
    if (-not $JsonText) { return }
    try {
        $obj = $JsonText | ConvertFrom-Json
        if ($obj.additionalContext) { $Contexts.Add([string]$obj.additionalContext) }
        if ($obj.hookSpecificOutput -and $obj.hookSpecificOutput.additionalContext) { $Contexts.Add([string]$obj.hookSpecificOutput.additionalContext) }
    } catch { Write-HookLog 'warn' 'A child hook returned non-JSON output.' }
}

function Test-PonytailGlobalActive {
    if ($env:PRINTWORK_FORCE_PONYTAIL_FALLBACK -eq '1') { return $false }
    if ($env:PRINTWORK_FORCE_PONYTAIL_GLOBAL -eq '1') { return $true }
    $cachePath = Join-Path $stateDir 'ponytail-global.json'
    if (Test-Path -LiteralPath $cachePath) {
        try {
            $cache = Get-Content -Raw -LiteralPath $cachePath | ConvertFrom-Json
            if (([DateTime]::UtcNow - [DateTime]::Parse([string]$cache.checkedAt).ToUniversalTime()).TotalSeconds -lt 60) {
                return [bool]$cache.active
            }
        } catch {}
    }
    $result = Invoke-HookProcess -FilePath 'codex.exe' -Arguments @('plugin','list') -TimeoutSeconds 4
    $active = $result.ExitCode -eq 0 -and $result.StdOut -match '(?m)^ponytail@ponytail\s+installed, enabled\b'
    $cache = [ordered]@{checkedAt=[DateTime]::UtcNow.ToString('o');active=$active}
    Write-Utf8NoBomAtomic -Path $cachePath -Content (($cache | ConvertTo-Json) + "`n")
    return $active
}

function Invoke-PonytailFallback([string]$HookEvent) {
    if (Test-PonytailGlobalActive) { return $null }
    $hookName = switch ($HookEvent) {
        'SessionStart' { 'ponytail-activate.js' }
        'SubagentStart' { 'ponytail-subagent.js' }
        'UserPromptSubmit' { 'ponytail-mode-tracker.js' }
        default { return $null }
    }
    $vendor = Join-Path $root '.tooling\vendor\ponytail'
    $script = Join-Path $vendor "hooks\$hookName"
    if (-not (Test-Path -LiteralPath $script) -or -not (Test-Path -LiteralPath $tools.Node)) { return $null }
    return Invoke-HookProcess -FilePath $tools.Node -Arguments @($script) -InputText $raw -TimeoutSeconds 5 -Environment @{CLAUDE_PLUGIN_ROOT=$vendor;PONYTAIL_DEFAULT_MODE='ultra'}
}

function Start-GraphifyRefresh {
    if (-not (Test-Path -LiteralPath $tools.Graphify)) { return }

    $graphStateDir = Ensure-Directory (Join-Path $root '.tooling\state\graphify')
    $updateLockPath = Join-Path $graphStateDir 'update.lock'
    $updateLock = $null
    try {
        $updateLock = [System.IO.File]::Open($updateLockPath, 'OpenOrCreate', 'ReadWrite', 'None')
    } catch [System.IO.IOException] {
        return
    } finally {
        if ($updateLock) { $updateLock.Dispose() }
    }

    $launchStamp = Join-Path $graphStateDir 'refresh-launch.json'
    if (Test-Path -LiteralPath $launchStamp) {
        try {
            $stamp = Get-Content -Raw -LiteralPath $launchStamp | ConvertFrom-Json
            if (([DateTime]::UtcNow - [DateTime]::Parse([string]$stamp.launchedAt).ToUniversalTime()).TotalSeconds -lt 3) { return }
        } catch {}
    }
    Write-Utf8NoBomAtomic -Path $launchStamp -Content ((@{launchedAt=[DateTime]::UtcNow.ToString('o')} | ConvertTo-Json) + "`n")
    Start-Process -FilePath 'powershell.exe' -ArgumentList @('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $PSScriptRoot 'update-graphify.ps1'),'-Debounced','-Background') -WorkingDirectory $root -WindowStyle Hidden | Out-Null
}

$lockPath = Join-Path $stateDir ("$Event.lock")
$lock = $null
$deadline = [DateTime]::UtcNow.AddSeconds(2)
while (-not $lock -and [DateTime]::UtcNow -lt $deadline) {
    try { $lock = [System.IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None') }
    catch [System.IO.IOException] { Start-Sleep -Milliseconds 75 }
}
if (-not $lock) { Write-HookLog 'warn' 'Skipped duplicate event because the event lock was busy.'; exit 0 }

try {
    $inputObject = Get-InputObject
    $toolName = Get-ToolName $inputObject
    $contexts = New-Object 'System.Collections.Generic.List[string]'

    switch ($Event) {
        'SessionStart' {
            $contexts.Add('PrintWork tooling is active. Use using-agent-skills to select a workflow; orient with Serena/Graphify before broad raw reads. This repository remains tooling-only until the owner starts interview-me in a new task.')
            $doctor = Invoke-PowerShellHook (Join-Path $PSScriptRoot 'doctor.ps1') @('-Quick') 8
            if ($doctor.ExitCode -ne 0) { $contexts.Add('PrintWork tooling doctor found an issue. Run scripts/tooling/doctor.ps1 for details before coding.') }
            [void](Invoke-PowerShellHook (Join-Path $PSScriptRoot 'sync-serena-languages.ps1') @('-Quiet','-SkipHealthCheck') 15)
            if (Test-Path -LiteralPath $tools.SerenaHooks) {
                $serena = Invoke-HookProcess -FilePath $tools.SerenaHooks -Arguments @('activate','--client=codex') -InputText $raw -TimeoutSeconds 5
                Add-ContextFromJson $contexts $serena.StdOut
            }
            Start-GraphifyRefresh
            [void](Invoke-PowerShellHook (Join-Path $PSScriptRoot 'set-graphify-profile.ps1') @('-Profile','watch') 8)
            $pony = Invoke-PonytailFallback $Event
            if ($pony) { Add-ContextFromJson $contexts $pony.StdOut }
        }
        'SubagentStart' {
            $contexts.Add('This is a read-only review persona unless the parent explicitly states otherwise. Do not spawn another persona; return evidence to the parent.')
            $pony = Invoke-PonytailFallback $Event
            if ($pony) { Add-ContextFromJson $contexts $pony.StdOut }
        }
        'UserPromptSubmit' {
            $pony = Invoke-PonytailFallback $Event
            if ($pony) { Add-ContextFromJson $contexts $pony.StdOut }
        }
        'PreToolUse' {
            $lower = $toolName.ToLowerInvariant()
            if ($lower -match 'graphify' -and $lower -match '(query|path|explain|search)') {
                $fresh = Invoke-PowerShellHook (Join-Path $PSScriptRoot 'test-graphify-freshness.ps1') @('-Repair') 30
                if ($fresh.ExitCode -ne 0) {
                    $reason = 'Graphify query blocked: structural graph could not be refreshed, or semantic sources changed and require an explicit semantic pass.'
                    @{hookSpecificOutput=@{hookEventName='PreToolUse';permissionDecision='deny';permissionDecisionReason=$reason}} | ConvertTo-Json -Depth 5 -Compress
                    exit 0
                }
            }
            $restartPath = Join-Path $root '.serena\restart-required.json'
            $isSerena = $lower -match 'serena'
            $isRemediation = $lower -match '(restart_language_server|activate_project|get_current_config|health|config)'
            if ($isSerena -and -not $isRemediation -and (Test-Path -LiteralPath $restartPath)) {
                $reason = 'Serena symbolic operation blocked because the detected language set changed. Run restart_language_server or re-activate the project first.'
                @{hookSpecificOutput=@{hookEventName='PreToolUse';permissionDecision='deny';permissionDecisionReason=$reason}} | ConvertTo-Json -Depth 5 -Compress
                exit 0
            }
            if (Test-Path -LiteralPath $tools.SerenaHooks) {
                $serena = Invoke-HookProcess -FilePath $tools.SerenaHooks -Arguments @('remind','--client=codex') -InputText $raw -TimeoutSeconds 5
                if ($serena.StdOut.Trim()) { $serena.StdOut.Trim(); exit 0 }
            }
        }
        'PostToolUse' {
            $lower = $toolName.ToLowerInvariant()
            if ($lower -match '(edit|write|apply_patch)') {
                [void](Invoke-PowerShellHook (Join-Path $PSScriptRoot 'update-graphify.ps1') @('-MarkDirty','-DirtyReason',"PostToolUse:$toolName") 10)
                [void](Invoke-PowerShellHook (Join-Path $PSScriptRoot 'sync-serena-languages.ps1') @('-Quiet','-SkipHealthCheck') 15)
                Start-GraphifyRefresh
            }
            $impeccable = Join-Path $root '.agents\skills\impeccable\scripts\hook.mjs'
            if ((Test-Path -LiteralPath $impeccable) -and (Test-Path -LiteralPath $tools.Node)) {
                $result = Invoke-HookProcess -FilePath $tools.Node -Arguments @($impeccable) -InputText $raw -TimeoutSeconds 8
                if ($result.StdOut.Trim()) { $result.StdOut.Trim(); exit 0 }
            }
        }
        'Stop' {
            [void](Invoke-PowerShellHook (Join-Path $PSScriptRoot 'sync-serena-languages.ps1') @('-Quiet','-SkipHealthCheck') 15)
            [void](Invoke-PowerShellHook (Join-Path $PSScriptRoot 'update-graphify.ps1') @() 35)
            $impeccable = Join-Path $root '.agents\skills\impeccable\scripts\hook.mjs'
            $impeccableOutput = ''
            if ((Test-Path -LiteralPath $impeccable) -and (Test-Path -LiteralPath $tools.Node)) {
                $result = Invoke-HookProcess -FilePath $tools.Node -Arguments @($impeccable) -InputText $raw -TimeoutSeconds 30
                $impeccableOutput = $result.StdOut.Trim()
            }
            if (Test-Path -LiteralPath $tools.SerenaHooks) {
                [void](Invoke-HookProcess -FilePath $tools.SerenaHooks -Arguments @('cleanup','--client=codex') -InputText $raw -TimeoutSeconds 5)
            }
            if ($impeccableOutput) { $impeccableOutput; exit 0 }
        }
        'SessionEnd' {
            if (Test-Path -LiteralPath $tools.SerenaHooks) {
                [void](Invoke-HookProcess -FilePath $tools.SerenaHooks -Arguments @('cleanup','--client=codex') -InputText $raw -TimeoutSeconds 5)
            }
            [void](Invoke-PowerShellHook (Join-Path $PSScriptRoot 'set-graphify-profile.ps1') @('-Profile','off','-Stop') 8)
        }
    }

    if ($contexts.Count -gt 0) {
        @{hookSpecificOutput=@{hookEventName=$Event;additionalContext=($contexts -join "`n`n")}} | ConvertTo-Json -Depth 5 -Compress
    }
} catch {
    Write-HookLog 'error' $_.Exception.Message
    exit 0
} finally {
    if ($lock) { $lock.Dispose() }
    $env:PRINTWORK_HOOK_DEPTH = [string]$depth
}
