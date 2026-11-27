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
$kb4474419NeedsReboot = $false

function Test-StringEmpty([string]$value) {
  return ([string]::IsNullOrEmpty($value) -or ($value.Trim().Length -eq 0))
}

function Set-RegistryDword([string]$hiveKeyPath, [string]$name, [int]$value) {
  [Microsoft.Win32.Registry]::SetValue($hiveKeyPath, $name, $value, [Microsoft.Win32.RegistryValueKind]::DWord)
}

function Find-PackageFile([string]$dir, [string]$pattern) {
  if (-not (Test-Path -LiteralPath $dir -PathType Container)) {
    return $null
  }
  $files = [System.IO.Directory]::GetFiles($dir, $pattern)
  if ($null -eq $files -or $files.Length -eq 0) {
    return $null
  }
  return $files[0]
}

# 1. Install mandatory Windows 7 SP1 updates (Servicing Stack KB4490628, SHA-2 KB4474419, D3DCompiler_47, TLS 1.2 WinHTTP).
$requiredKbs = @("KB4490628", "KB4474419", "KB4019990", "KB3140245")
foreach ($kb in $requiredKbs) {
  $installed = $null
  try {
    $installed = Get-HotFix -Id $kb -ErrorAction SilentlyContinue
  } catch {
    $installed = $null
  }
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
  } elseif ($code -eq -2145124329) {
    Write-Output "[OK] $kb reported not applicable on this build (exit code $code)."
  } elseif ($code -eq 3010) {
    Write-Output "[OK] $kb applied (reboot required)."
    $rebootRequired = $true
    if ($kb -eq "KB4474419") {
      $kb4474419NeedsReboot = $true
    }
  } else {
    throw "Failed to install $kb via wusa.exe (exit code $code)."
  }
}

# 2. Install .NET Framework 4.8 (minimum Release DWORD = 528040), unless SHA-2 patch needs reboot first.
$rawRelease = [Microsoft.Win32.Registry]::GetValue(
  "HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full",
  "Release",
  0)
$ndpRelease = if ($null -eq $rawRelease) { 0 } else { [int]$rawRelease }

if ($ndpRelease -ge 528040) {
  Write-Output "[OK] .NET Framework 4.8+ already installed (Release=$ndpRelease)."
} elseif ($kb4474419NeedsReboot) {
  Write-Output "[WARN] KB4474419 requires reboot before .NET Framework 4.8 installation. Re-run this script after rebooting."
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

# 3. Import the packaged ISRG Root X1 and X2 certificates into LocalMachine\Root.
if (-not $SkipCert) {
  $rootDigests = @{
    'isrgrootx1.cer' = '96BCEC06264976F37460779ACF28C5A7CFE8A3C0AAE11A8FFCEE05C0BDDF08C6'
    'isrgrootx2.cer' = '69729B8E15A86EFC177A57AFB7171DFC64ADD28C2FCA8CF1507E34453CCB1470'
    'gtsrootr1.cer' = 'D947432ABDE7B7FA90FC2E6B59101B1280E0E1C7E4E40FA3C6887FFF57A7F4CF'
    'gtsrootr4.cer' = '349DFA4058C5E263123B398AE795573C4E1313C83FE68F93556CD5E8031B3C7D'
  }
  $rootCertificates = @()
  $sha256 = [Security.Cryptography.SHA256]::Create()
  try {
    foreach ($fileName in $rootDigests.Keys) {
      $certPath = Join-Path $PackageDir $fileName
      if (-not [IO.File]::Exists($certPath)) {
        throw "Missing packaged root certificate $fileName in '$PackageDir'."
      }
      $certBytes = [IO.File]::ReadAllBytes($certPath)
      $digest = [BitConverter]::ToString($sha256.ComputeHash($certBytes)).Replace('-', '')
      if ($digest -ne $rootDigests[$fileName]) {
        throw "Packaged root certificate $fileName failed SHA-256 verification."
      }
      $cert = New-Object Security.Cryptography.X509Certificates.X509Certificate2
      $cert.Import($certBytes)
      $rootCertificates += $cert
    }
  } finally {
    $sha256.Dispose()
  }

  $rootStore = New-Object Security.Cryptography.X509Certificates.X509Store -ArgumentList 'Root', 'LocalMachine'
  try {
    $rootStore.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
    foreach ($cert in $rootCertificates) {
      $rootStore.Add($cert)
      Write-Output "[OK] $($cert.Subject) imported into LocalMachine\Root."
    }
  } finally {
    $rootStore.Close()
  }
}

# 4. Write all TLS 1.2 registry keys for Schannel, .NET Framework v4 (x64 & Wow6432), and WinHTTP.
if (-not $SkipTlsRegistry) {
  Set-RegistryDword "HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\TLS 1.2\Client" "Enabled" 1
  Set-RegistryDword "HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\TLS 1.2\Client" "DisabledByDefault" 0

  Set-RegistryDword "HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\.NETFramework\v4.0.30319" "SchUseStrongCrypto" 1
  Set-RegistryDword "HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\.NETFramework\v4.0.30319" "SystemDefaultTlsVersions" 1

  Set-RegistryDword "HKEY_LOCAL_MACHINE\SOFTWARE\Wow6432Node\Microsoft\.NETFramework\v4.0.30319" "SchUseStrongCrypto" 1
  Set-RegistryDword "HKEY_LOCAL_MACHINE\SOFTWARE\Wow6432Node\Microsoft\.NETFramework\v4.0.30319" "SystemDefaultTlsVersions" 1

  Set-RegistryDword "HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Internet Settings\WinHttp" "DefaultSecureProtocols" 2560
  Set-RegistryDword "HKEY_LOCAL_MACHINE\SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Internet Settings\WinHttp" "DefaultSecureProtocols" 2560

  Write-Output "[OK] TLS 1.2 Schannel, .NET Framework, and WinHTTP registry settings applied."
}

if ($rebootRequired) {
  Write-Output "DONE with reboot required (exit 3010). Please restart Windows 7 before launching PrintWork."
  exit 3010
}

Write-Output "DONE Windows 7 prerequisite setup completed cleanly."
exit 0
