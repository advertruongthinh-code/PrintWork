<#
.SYNOPSIS
  Creates and signs deploy-manifest.json for a release (design DC-1).
.DESCRIPTION
  Lists the packages present in -DistDir, hashes them, signs the canonical payload with the
  private key read from an environment variable (never from disk), and verifies the signature
  against the public key pinned in TrustedUpdateKeys.cs before writing the manifest.
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)][string]$DistDir,
  [Parameter(Mandatory)][string]$Version,
  [Parameter(Mandatory)][string]$Sequence,
  [string]$MinDeployerVersion = '',
  [string]$OutputPath = '',
  [string]$MigrationsDir = '',
  [string]$TrustedKeysFile = '',
  [string]$PrivateKeyEnvVar = 'PRINTWORK_SIGNING_PRIVATE_KEY'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'deploy-manifest-lib.ps1')

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
if ([string]::IsNullOrWhiteSpace($MinDeployerVersion)) { $MinDeployerVersion = $Version }
if ([string]::IsNullOrWhiteSpace($OutputPath)) { $OutputPath = Join-Path $DistDir 'deploy-manifest.json' }
if ([string]::IsNullOrWhiteSpace($MigrationsDir)) { $MigrationsDir = Join-Path $repoRoot 'server/migrations' }
if ([string]::IsNullOrWhiteSpace($TrustedKeysFile)) { $TrustedKeysFile = Join-Path $repoRoot 'client/src/PrintWork.Core/Services/TrustedUpdateKeys.cs' }

# A failed run must never leave an earlier manifest behind.
if (Test-Path -LiteralPath $OutputPath) { Remove-Item -LiteralPath $OutputPath -Force }

$privateKey = [Environment]::GetEnvironmentVariable($PrivateKeyEnvVar)
if ([string]::IsNullOrWhiteSpace($privateKey)) { throw "Missing signing key in environment variable $PrivateKeyEnvVar." }

# Packages that can appear in a release; only the ones present in DistDir are listed.
$serverName = "printwork-server-$Version.tar.gz"
$candidates = @(
  $serverName,
  "printwork-thumbs-$Version.tar.gz",
  "PrintWork-Portable-$Version-x64.zip",
  "printwork-win7-prereq-$Version.zip",
  "PrintWork-Deployer-$Version-x64.zip",
  'release-manifest.json'
)
$packages = @()
foreach ($name in $candidates) {
  $path = Join-Path $DistDir $name
  if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { continue }
  $item = [ordered]@{
    name   = $name
    size   = [string](Get-Item -LiteralPath $path).Length
    sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
  }
  if ($name -eq $serverName) {
    $item['max_schema_version'] = Get-MaxSchemaVersion $MigrationsDir
  }
  $packages += [pscustomobject]$item
}
if (-not ($packages | Where-Object { $_.name -eq $serverName })) {
  throw "Server package $serverName is required in $DistDir."
}

# List packages in ordinal name order, the same order as the signed payload.
$packages = @([System.Linq.Enumerable]::OrderBy([object[]]$packages, [Func[object, string]]{ param($x) [string]$x.name }, [StringComparer]::Ordinal))
$payload = Get-DeployManifestPayload $Version $Sequence $MinDeployerVersion $packages
Assert-DeployerFloor $MinDeployerVersion (Get-MaxSchemaVersion $MigrationsDir) $Version
$signature = ConvertTo-DeploySignature $privateKey $payload
$publicKeyXml = Get-PinnedPublicKeyXml $TrustedKeysFile
if (-not (Test-DeploySignature $publicKeyXml $payload $signature)) {
  throw 'Self-verification failed: signature does not match the public key pinned in TrustedUpdateKeys.cs.'
}

$manifestPackages = @()
foreach ($p in $packages) {
  $o = [ordered]@{ name = $p.name; size = [long]$p.size; sha256 = $p.sha256 }
  if ($p.PSObject.Properties.Name -contains 'max_schema_version') { $o['max_schema_version'] = [int]$p.max_schema_version }
  $manifestPackages += [pscustomobject]$o
}
$manifest = [ordered]@{
  schema_version       = 1
  version              = $Version
  sequence             = [long]$Sequence
  min_deployer_version = $MinDeployerVersion
  created_utc          = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
  packages             = $manifestPackages
  signature            = $signature
}
$json = $manifest | ConvertTo-Json -Depth 6
[IO.File]::WriteAllText($OutputPath, $json + [string][char]10, [Text.UTF8Encoding]::new($false))
Write-Host "Signed $OutputPath with $($packages.Count) package(s)."
