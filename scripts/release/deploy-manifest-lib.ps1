# Shared helpers for deploy-manifest.json (design DC-1). Dot-source this file; it has no side effects.
Set-StrictMode -Version Latest

$script:DeployManifestTag = 'PRINTWORK-DEPLOY-MANIFEST/1'
$script:LF = [string][char]10

function Assert-DeploySemVer([string]$Value, [string]$Field) {
  if ($Value -cnotmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-rc\.(0|[1-9][0-9]*))?\z') {
    throw "Invalid SemVer for $($Field): '$Value'"
  }
}

function Assert-DeployPackage($Package) {
  $name = [string]$Package.name
  $size = [string]$Package.size
  $sha = [string]$Package.sha256
  if ($name -cnotmatch '^[A-Za-z0-9._-]+\z') { throw "Invalid package name: '$name'" }
  if ($size -cnotmatch '^(0|[1-9][0-9]*)\z') { throw "Invalid package size for $($name): '$size'" }
  if ($sha -cnotmatch '^[0-9a-f]{64}\z') { throw "Invalid package sha256 for $($name): '$sha'" }
  $max = $null
  if ($Package.PSObject.Properties.Name -contains 'max_schema_version') { $max = $Package.max_schema_version }
  if ($null -ne $max -and ([string]$max) -cnotmatch '^(0|[1-9][0-9]*)\z') {
    throw "Invalid max_schema_version for $($name): '$max'"
  }
}

# Builds the exact string that is signed: tag, version, sequence, min_deployer_version, then one
# package line per package sorted by ordinal name; every line ends with a single LF.
function Get-DeployManifestPayload([string]$Version, [string]$Sequence, [string]$MinDeployerVersion, $Packages) {
  Assert-DeploySemVer $Version 'version'
  Assert-DeploySemVer $MinDeployerVersion 'min_deployer_version'
  if ($Sequence -cnotmatch '^(0|[1-9][0-9]*)\z') { throw "Invalid sequence: '$Sequence'" }
  $list = @($Packages)
  $names = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
  foreach ($p in $list) {
    Assert-DeployPackage $p
    if (-not $names.Add([string]$p.name)) { throw "Duplicate package name: '$($p.name)'" }
  }
  $sorted = [System.Linq.Enumerable]::OrderBy([object[]]$list, [Func[object, string]]{ param($x) [string]$x.name }, [StringComparer]::Ordinal)
  $sb = New-Object System.Text.StringBuilder
  [void]$sb.Append($script:DeployManifestTag).Append($script:LF)
  [void]$sb.Append('version=').Append($Version).Append($script:LF)
  [void]$sb.Append('sequence=').Append($Sequence).Append($script:LF)
  [void]$sb.Append('min_deployer_version=').Append($MinDeployerVersion).Append($script:LF)
  foreach ($p in $sorted) {
    $max = ''
    if ($p.PSObject.Properties.Name -contains 'max_schema_version' -and $null -ne $p.max_schema_version) { $max = [string]$p.max_schema_version }
    [void]$sb.Append('package=').Append([string]$p.name).Append('|').Append([string]$p.size).Append('|').Append([string]$p.sha256).Append('|').Append($max).Append($script:LF)
  }
  return $sb.ToString()
}

function Get-DeploySha256Hex([byte[]]$Bytes) {
  $sha = [System.Security.Cryptography.SHA256]::Create()
  try { return -join ($sha.ComputeHash($Bytes) | ForEach-Object { $_.ToString('x2') }) } finally { $sha.Dispose() }
}

# Highest PRAGMA user_version set by the migration files (matches LATEST_SCHEMA_VERSION in db/mod.rs).
function Get-MaxSchemaVersion([string]$MigrationsDir) {
  $max = -1
  foreach ($f in Get-ChildItem -LiteralPath $MigrationsDir -Filter '*.sql' -File) {
    foreach ($m in [regex]::Matches([IO.File]::ReadAllText($f.FullName), '(?i)PRAGMA\s+user_version\s*=\s*(\d+)\s*;')) {
      $v = [int]$m.Groups[1].Value
      if ($v -gt $max) { $max = $v }
    }
  }
  if ($max -lt 0) { throw "No PRAGMA user_version found in $MigrationsDir" }
  return $max
}

# First version whose Deployer keeps role-mapping.json and a run journal (milestone M0b). No release before it carried a Deployer.
$script:FirstJournalingDeployerVersion = '0.8.0'

# A server with schema 8 lets managers edit the role mapping, and a Deployer older than M0b would overwrite it. Candidates of that version
# were packaged before M0b, so a candidate only counts while it is itself the release being signed.
function Assert-DeployerFloor([string]$MinDeployerVersion, [int]$MaxSchemaVersion, [string]$Version) {
  $floor = $script:FirstJournalingDeployerVersion
  if ($Version -like "$floor-rc.*") { $floor = $Version }
  if ($MaxSchemaVersion -ge 8 -and [semver]$MinDeployerVersion -lt [semver]$floor) {
    throw "min_deployer_version $MinDeployerVersion is below $floor, the first Deployer that can install schema $MaxSchemaVersion"
  }
}

# Rejects a server package whose declared max_schema_version is lower than the database schema version (e.g. package 7 for DB v8).
function Assert-DeployPackageSchemaCompatibility([int]$PackageMaxSchemaVersion, [int]$DatabaseSchemaVersion) {
  if ($PackageMaxSchemaVersion -lt $DatabaseSchemaVersion) {
    throw "Server package max_schema_version ($PackageMaxSchemaVersion) does not support database schema v$DatabaseSchemaVersion"
  }
}

function ConvertTo-DeploySignature([string]$PrivateKeyPem, [string]$Payload) {
  $rsa = [System.Security.Cryptography.RSA]::Create()
  try {
    $rsa.ImportFromPem($PrivateKeyPem)
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes($Payload)
    $sig = $rsa.SignData($bytes, [System.Security.Cryptography.HashAlgorithmName]::SHA256, [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
    return [Convert]::ToBase64String($sig)
  } finally { $rsa.Dispose() }
}

function Test-DeploySignature([string]$PublicKeyXml, [string]$Payload, [string]$SignatureBase64) {
  $rsa = [System.Security.Cryptography.RSA]::Create()
  try {
    $rsa.FromXmlString($PublicKeyXml)
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes($Payload)
    $sig = [Convert]::FromBase64String($SignatureBase64)
    return $rsa.VerifyData($bytes, $sig, [System.Security.Cryptography.HashAlgorithmName]::SHA256, [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
  } finally { $rsa.Dispose() }
}

function Get-PinnedPublicKeyXml([string]$TrustedKeysFile) {
  $text = [IO.File]::ReadAllText($TrustedKeysFile)
  $m = [regex]::Match($text, '(?s)<RSAKeyValue>.*?</RSAKeyValue>')
  if (-not $m.Success) { throw "Could not extract pinned RSA public key from $TrustedKeysFile" }
  return $m.Value
}
