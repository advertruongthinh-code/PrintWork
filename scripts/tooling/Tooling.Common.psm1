Set-StrictMode -Version Latest

function Get-PrintWorkRoot {
    return [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
}

function Get-ToolingLock {
    $root = Get-PrintWorkRoot
    return Get-Content -Raw -LiteralPath (Join-Path $root 'tooling.lock.json') | ConvertFrom-Json
}

function Ensure-Directory([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) {
        New-Item -ItemType Directory -Force -Path $Path | Out-Null
    }
    return [System.IO.Path]::GetFullPath($Path)
}

function Get-Sha256([string]$Path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

function Write-Utf8NoBomAtomic {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Content)
    $parent = Split-Path -Parent $Path
    Ensure-Directory $parent | Out-Null
    $temp = "$Path.$([guid]::NewGuid().ToString('N')).tmp"
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($temp, $Content, $utf8)
    if (Test-Path -LiteralPath $Path) {
        $replaceBackup = "$Path.$([guid]::NewGuid().ToString('N')).replace-backup"
        try { [System.IO.File]::Replace($temp, $Path, $replaceBackup, $true) }
        finally { if (Test-Path -LiteralPath $replaceBackup) { Remove-Item -Force -LiteralPath $replaceBackup } }
    } else {
        Move-Item -LiteralPath $temp -Destination $Path
    }
}

function Invoke-VerifiedDownload {
    param(
        [Parameter(Mandatory)][string]$Url,
        [Parameter(Mandatory)][string]$Sha256,
        [Parameter(Mandatory)][string]$Destination
    )
    Ensure-Directory (Split-Path -Parent $Destination) | Out-Null
    if (Test-Path -LiteralPath $Destination) {
        if ((Get-Sha256 $Destination) -eq $Sha256.ToLowerInvariant()) { return $Destination }
        Remove-Item -Force -LiteralPath $Destination
    }
    $partial = "$Destination.partial"
    if (Test-Path -LiteralPath $partial) { Remove-Item -Force -LiteralPath $partial }
    Invoke-WebRequest -UseBasicParsing -Headers @{'User-Agent'='PrintWork-tooling-bootstrap'} -Uri $Url -OutFile $partial
    $actual = Get-Sha256 $partial
    if ($actual -ne $Sha256.ToLowerInvariant()) {
        Remove-Item -Force -LiteralPath $partial
        throw "Checksum mismatch for $Url. Expected $Sha256, got $actual."
    }
    Move-Item -LiteralPath $partial -Destination $Destination
    return $Destination
}

function Expand-SingleRootArchive {
    param(
        [Parameter(Mandatory)][string]$Archive,
        [Parameter(Mandatory)][string]$Destination,
        [switch]$KeepRoot
    )
    $temp = "$Destination.extract-$([guid]::NewGuid().ToString('N'))"
    if (Test-Path -LiteralPath $temp) { Remove-Item -Recurse -Force -LiteralPath $temp }
    Ensure-Directory $temp | Out-Null
    Expand-Archive -LiteralPath $Archive -DestinationPath $temp -Force
    $children = @(Get-ChildItem -Force -LiteralPath $temp)
    $source = $temp
    if (-not $KeepRoot -and $children.Count -eq 1 -and $children[0].PSIsContainer) {
        $source = $children[0].FullName
    }
    $newPath = "$Destination.new-$([guid]::NewGuid().ToString('N'))"
    Ensure-Directory $newPath | Out-Null
    Get-ChildItem -Force -LiteralPath $source | ForEach-Object {
        Copy-Item -Recurse -Force -LiteralPath $_.FullName -Destination $newPath
    }
    if (Test-Path -LiteralPath $Destination) { Remove-Item -Recurse -Force -LiteralPath $Destination }
    Move-Item -LiteralPath $newPath -Destination $Destination
    Remove-Item -Recurse -Force -LiteralPath $temp
    return $Destination
}

function Get-TreeDigest {
    param([Parameter(Mandatory)][string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    $root = [System.IO.Path]::GetFullPath($Path).TrimEnd('\')
    $rows = foreach ($file in Get-ChildItem -Recurse -File -Force -LiteralPath $root | Sort-Object FullName) {
        $relative = $file.FullName.Substring($root.Length).TrimStart('\').Replace('\','/')
        "$relative`0$(Get-Sha256 $file.FullName)"
    }
    $bytes = [System.Text.Encoding]::UTF8.GetBytes(($rows -join "`n"))
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

function Get-ProjectToolPaths {
    $root = Get-PrintWorkRoot
    [pscustomobject]@{
        Root = $root
        Node = Join-Path $root '.tooling\runtime\node\node.exe'
        Bun = Join-Path $root '.tooling\runtime\bun\bun.exe'
        Npm = Join-Path $root '.tooling\runtime\node\node_modules\npm\bin\npm-cli.js'
        Pnpm = Join-Path $root '.tooling\runtime\pnpm\pnpm.cmd'
        Uv = Join-Path $root '.tooling\runtime\uv\uv.exe'
        Pwsh = Join-Path $root '.tooling\runtime\powershell\pwsh.exe'
        SerenaPython = Join-Path $root '.tooling\venvs\serena\Scripts\python.exe'
        Serena = Join-Path $root '.tooling\venvs\serena\Scripts\serena.exe'
        SerenaHooks = Join-Path $root '.tooling\venvs\serena\Scripts\serena-hooks.exe'
        GraphifyPython = Join-Path $root '.tooling\venvs\graphify\Scripts\python.exe'
        Graphify = Join-Path $root '.tooling\venvs\graphify\Scripts\graphify.exe'
        GraphifyMcp = Join-Path $root '.tooling\venvs\graphify\Scripts\graphify-mcp.exe'
    }
}

function Invoke-Checked {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [string[]]$Arguments = @(),
        [string]$WorkingDirectory = (Get-PrintWorkRoot),
        [switch]$Quiet
    )
    Push-Location $WorkingDirectory
    try {
        if (-not $Quiet) { Write-Host "> $FilePath $($Arguments -join ' ')" -ForegroundColor DarkGray }
        & $FilePath @Arguments
        if ($LASTEXITCODE -ne 0) { throw "Command failed ($LASTEXITCODE): $FilePath $($Arguments -join ' ')" }
    } finally { Pop-Location }
}

function Get-GitVisibleFiles {
    param([string]$Root = (Get-PrintWorkRoot))
    $output = & git -C $Root ls-files --cached --others --exclude-standard 2>$null
    if ($LASTEXITCODE -ne 0) { return @() }
    return @($output | Where-Object { $_ -and (Test-Path -LiteralPath (Join-Path $Root $_)) })
}

Export-ModuleMember -Function Get-PrintWorkRoot,Get-ToolingLock,Ensure-Directory,Get-Sha256,Write-Utf8NoBomAtomic,Invoke-VerifiedDownload,Expand-SingleRootArchive,Get-TreeDigest,Get-ProjectToolPaths,Invoke-Checked,Get-GitVisibleFiles
