param(
  [string]$PackageDir = "",
  [switch]$SkipCert,
  [switch]$SkipTlsRegistry
)

$ErrorActionPreference = "Stop"

# PowerShell 2.0 compatible prerequisite setup for Windows 7 SP1 x64 RIP workstations.
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal $identity
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
  Write-Error "Administrator privileges are required to install OS patches, certificates, and TLS 1.2 registry settings."
  exit 1
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
if ([string]::IsNullOrEmpty($PackageDir) -or ($PackageDir.Trim().Length -eq 0)) {
  $PackageDir = $scriptDir
}

$rebootRequired = $false

function Test-StringEmpty([string]$value) {
  return ([string]::IsNullOrEmpty($value) -or ($value.Trim().Length -eq 0))
}

function Set-RegistryDword([string]$regPath, [string]$name, [int]$value) {
  if (-not (Test-Path -LiteralPath $regPath)) {
    New-Item -Path $regPath -Force | Out-Null
  }
  Set-ItemProperty -Path $regPath -Name $name -Value $value -Type DWord
}

function Find-PackageFile([string]$dir, [string]$pattern) {
  if (-not (Test-Path -LiteralPath $dir -PathType Container)) {
    return $null
  }
  $match = Get-ChildItem -LiteralPath $dir -Filter $pattern | Where-Object { -not $_.PSIsContainer } | Select-Object -First 1
  if ($null -eq $match) {
    return $null
  }
  return $match.FullName
}

# 1. Install mandatory Windows 7 SP1 updates (SHA-2 signing, D3DCompiler_47, TLS 1.2 WinHTTP).
$requiredKbs = @("KB4474419", "KB4019990", "KB3140245")
foreach ($kb in $requiredKbs) {
  $installed = Get-HotFix -Id $kb -ErrorAction SilentlyContinue
  if ($null -ne $installed) {
    Write-Output "[OK] Hotfix already installed: $kb"
    continue
  }

  $msuPath = Find-PackageFile $PackageDir "*$kb*.msu"
  if (Test-StringEmpty $msuPath) {
    Write-Output "[WARN] Hotfix $kb missing and no matching .msu found in '$PackageDir'."
    continue
  }

  Write-Output "[INSTALL] Installing $kb from $msuPath..."
  $proc = Start-Process -FilePath "wusa.exe" -ArgumentList @("`"$msuPath`"", "/quiet", "/norestart") -Wait -PassThru
  $code = $proc.ExitCode
  if ($code -eq 0 -or $code -eq 2359302) {
    Write-Output "[OK] $kb applied (exit code $code)."
  } elseif ($code -eq 3010) {
    Write-Output "[OK] $kb applied (reboot required)."
    $rebootRequired = $true
  } else {
    throw "Failed to install $kb via wusa.exe (exit code $code)."
  }
}

# 2. Install .NET Framework 4.8 (minimum Release DWORD = 528040).
$ndpKey = "HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full"
$ndpRelease = 0
if (Test-Path -LiteralPath $ndpKey) {
  $props = Get-ItemProperty -Path $ndpKey
  if ($null -ne $props.Release) {
    $ndpRelease = [int]$props.Release
  }
}

if ($ndpRelease -ge 528040) {
  Write-Output "[OK] .NET Framework 4.8+ already installed (Release=$ndpRelease)."
} else {
  $ndpExe = Find-PackageFile $PackageDir "*NDP48*.exe"
  if (Test-StringEmpty $ndpExe) {
    Write-Output "[WARN] .NET Framework 4.8 not installed and offline installer missing in '$PackageDir'."
  } else {
    Write-Output "[INSTALL] Installing .NET Framework 4.8 from $ndpExe..."
    $proc = Start-Process -FilePath $ndpExe -ArgumentList @("/q", "/norestart") -Wait -PassThru
    $code = $proc.ExitCode
    if ($code -eq 0) {
      Write-Output "[OK] .NET Framework 4.8 installed."
    } elseif ($code -eq 3010 -or $code -eq 1641) {
      Write-Output "[OK] .NET Framework 4.8 installed (reboot required)."
      $rebootRequired = $true
    } else {
      throw "Failed to install .NET Framework 4.8 (exit code $code)."
    }
  }
}

# 3. Import ISRG Root X1 certificate into LocalMachine\Root when offline cert file is present.
if (-not $SkipCert) {
  $certPath = Find-PackageFile $PackageDir "*isrgrootx1*.cer"
  if (Test-StringEmpty $certPath) {
    $certPath = Find-PackageFile $PackageDir "*isrgrootx1*.crt"
  }
  if (Test-StringEmpty $certPath) {
    Write-Output "[WARN] No isrgrootx1.cer/.crt found in '$PackageDir'; skipping Root cert import."
  } else {
    Write-Output "[CERT] Importing ISRG Root X1 from $certPath..."
    & certutil.exe -addstore -f Root $certPath
    if ($LASTEXITCODE -ne 0) {
      throw "certutil failed to import ISRG Root X1 (exit code $LASTEXITCODE)."
    }
    Write-Output "[OK] ISRG Root X1 imported into LocalMachine\Root."
  }
}

# 4. Write all TLS 1.2 registry keys for Schannel, .NET Framework v4 (x64 & Wow6432), and WinHTTP.
if (-not $SkipTlsRegistry) {
  Set-RegistryDword "HKLM:\SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\TLS 1.2\Client" "Enabled" 1
  Set-RegistryDword "HKLM:\SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\TLS 1.2\Client" "DisabledByDefault" 0

  Set-RegistryDword "HKLM:\SOFTWARE\Microsoft\.NETFramework\v4.0.30319" "SchUseStrongCrypto" 1
  Set-RegistryDword "HKLM:\SOFTWARE\Microsoft\.NETFramework\v4.0.30319" "SystemDefaultTlsVersions" 1

  Set-RegistryDword "HKLM:\SOFTWARE\Wow6432Node\Microsoft\.NETFramework\v4.0.30319" "SchUseStrongCrypto" 1
  Set-RegistryDword "HKLM:\SOFTWARE\Wow6432Node\Microsoft\.NETFramework\v4.0.30319" "SystemDefaultTlsVersions" 1

  Set-RegistryDword "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Internet Settings\WinHttp" "DefaultSecureProtocols" 2560
  Set-RegistryDword "HKLM:\SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Internet Settings\WinHttp" "DefaultSecureProtocols" 2560

  Write-Output "[OK] TLS 1.2 Schannel, .NET Framework, and WinHTTP registry settings applied."
}

if ($rebootRequired) {
  Write-Output "DONE with reboot required (exit 3010). Please restart Windows 7 before launching PrintWork."
  exit 3010
}

Write-Output "DONE Windows 7 prerequisite setup completed cleanly."
exit 0
