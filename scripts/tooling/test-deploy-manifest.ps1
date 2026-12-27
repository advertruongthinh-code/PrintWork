#requires -Version 7.0
<#
.SYNOPSIS
  Tests deploy-manifest signing (design DC-1): shared vectors, rejection of bad input, and an
  end-to-end sign and verify with a throwaway RSA key. Never reads the real signing key.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
. (Join-Path $root 'scripts/release/deploy-manifest-lib.ps1')
$signScript = Join-Path $root 'scripts/release/sign-deploy-manifest.ps1'
$pwshExe = (Get-Process -Id $PID).Path

function Assert-That([bool]$Condition, [string]$Message) {
  if (-not $Condition) { throw "test-deploy-manifest: $Message" }
}

function Assert-Throws([scriptblock]$Block, [string]$Message) {
  $threw = $false
  try { & $Block } catch { $threw = $true }
  Assert-That $threw $Message
}

# 1. Shared vectors: the canonical payload and its SHA-256 are fixed byte for byte.
$vectorFile = Get-Content -LiteralPath (Join-Path $root 'scripts/release/fixtures/deploy-manifest-vectors.json') -Raw | ConvertFrom-Json
$vectors = @($vectorFile.valid)
Assert-That ($vectors.Count -ge 2) 'vector file has no valid vectors'
Assert-That (@($vectorFile.invalid).Count -ge 10) 'vector file has no invalid vectors'
foreach ($bad in @($vectorFile.invalid)) {
  $threw = $false
  try { $null = Get-DeployManifestPayload $bad.version ([string]$bad.sequence) $bad.min_deployer_version $bad.packages } catch { $threw = $true }
  Assert-That $threw "invalid vector was accepted: $($bad.name)"
}
foreach ($v in $vectors) {
  $payload = Get-DeployManifestPayload $v.version ([string]$v.sequence) $v.min_deployer_version $v.packages
  Assert-That ($payload -ceq $v.payload) "payload mismatch for vector $($v.name)"
  $sha = Get-DeploySha256Hex ([Text.UTF8Encoding]::new($false).GetBytes($payload))
  Assert-That ($sha -ceq $v.payload_sha256) "payload sha256 mismatch for vector $($v.name)"
  Assert-That (-not $payload.Contains([string][char]13)) "payload contains CR in vector $($v.name)"
  Assert-That ($payload.EndsWith([string][char]10)) "payload does not end with LF in vector $($v.name)"
}

# 2. Invalid input is rejected.
$good = [pscustomobject]@{ name = 'printwork-server-1.0.0.tar.gz'; size = '10'; sha256 = ('a' * 64); max_schema_version = 6 }
Assert-Throws { Get-DeployManifestPayload '1.0.0' '1' '1.0.0' @([pscustomobject]@{ name = 'bad|name'; size = '1'; sha256 = ('a' * 64) }) } 'pipe in package name must be rejected'
Assert-Throws { Get-DeployManifestPayload '1.0.0' '1' '1.0.0' @([pscustomobject]@{ name = 'x y'; size = '1'; sha256 = ('a' * 64) }) } 'space in package name must be rejected'
Assert-Throws { Get-DeployManifestPayload '1.0.0' '1' '1.0.0' @([pscustomobject]@{ name = 'x'; size = '01'; sha256 = ('a' * 64) }) } 'leading zero size must be rejected'
Assert-Throws { Get-DeployManifestPayload '1.0.0' '1' '1.0.0' @([pscustomobject]@{ name = 'x'; size = '1'; sha256 = ('A' * 64) }) } 'uppercase sha256 must be rejected'
Assert-Throws { Get-DeployManifestPayload '1.0.0' '1' '1.0.0' @([pscustomobject]@{ name = 'x'; size = '1'; sha256 = ('a' * 63) }) } 'short sha256 must be rejected'
Assert-Throws { Get-DeployManifestPayload '1.0' '1' '1.0.0' @($good) } 'two-part version must be rejected'
Assert-Throws { Get-DeployManifestPayload '1.0.0' '01' '1.0.0' @($good) } 'leading zero sequence must be rejected'
Assert-Throws { Get-DeployManifestPayload '1.0.0' '1' '1.0.0' @($good, $good) } 'duplicate package name must be rejected'
# A trailing LF must not slip past the anchors ($ matches before a final LF in .NET; \z does not).
$lf = [string][char]10
Assert-Throws { Get-DeployManifestPayload '1.0.0' '1' '1.0.0' @([pscustomobject]@{ name = "x$lf"; size = '1'; sha256 = ('a' * 64) }) } 'trailing LF in package name must be rejected'
Assert-Throws { Get-DeployManifestPayload '1.0.0' '1' '1.0.0' @([pscustomobject]@{ name = 'x'; size = "1$lf"; sha256 = ('a' * 64) }) } 'trailing LF in size must be rejected'
Assert-Throws { Get-DeployManifestPayload '1.0.0' '1' '1.0.0' @([pscustomobject]@{ name = 'x'; size = '1'; sha256 = (('a' * 64) + $lf) }) } 'trailing LF in sha256 must be rejected'
Assert-Throws { Get-DeployManifestPayload "1.0.0$lf" '1' '1.0.0' @($good) } 'trailing LF in version must be rejected'
Assert-Throws { Get-DeployManifestPayload '1.0.0' "1$lf" '1.0.0' @($good) } 'trailing LF in sequence must be rejected'

# 3. End to end with a throwaway key.
$work = Join-Path ([IO.Path]::GetTempPath()) ('pw-deploy-manifest-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$savedKey = $env:PW_TEST_SIGNING_KEY
try {
  $rsa = [System.Security.Cryptography.RSA]::Create(2048)
  $other = [System.Security.Cryptography.RSA]::Create(2048)
  $env:PW_TEST_SIGNING_KEY = $rsa.ExportRSAPrivateKeyPem()
  $trusted = Join-Path $work 'TrustedUpdateKeys.cs'
  [IO.File]::WriteAllText($trusted, 'public const string K = "' + $rsa.ToXmlString($false) + '";')
  $trustedOther = Join-Path $work 'TrustedOther.cs'
  [IO.File]::WriteAllText($trustedOther, 'public const string K = "' + $other.ToXmlString($false) + '";')

  $dist = Join-Path $work 'dist'
  New-Item -ItemType Directory -Path $dist | Out-Null
  $ver = '2.3.4'
  $files = [ordered]@{
    "printwork-server-$ver.tar.gz"      = 'server-bytes'
    "printwork-thumbs-$ver.tar.gz"      = 'thumbs-bytes'
    "PrintWork-Portable-$ver-x64.zip"   = 'portable-bytes'
    'release-manifest.json'             = '{"latest_version":"2.3.4"}'
  }
  foreach ($k in $files.Keys) { [IO.File]::WriteAllText((Join-Path $dist $k), $files[$k]) }
  $out = Join-Path $work 'deploy-manifest.json'

  & $pwshExe -NoProfile -File $signScript -DistDir $dist -Version $ver -Sequence '42' -OutputPath $out -TrustedKeysFile $trusted -PrivateKeyEnvVar PW_TEST_SIGNING_KEY | Out-Null
  Assert-That ($LASTEXITCODE -eq 0) 'sign script failed with a valid key'
  Assert-That (Test-Path -LiteralPath $out) 'manifest was not written'
  $raw = [IO.File]::ReadAllBytes($out)
  Assert-That (-not ($raw.Length -ge 3 -and $raw[0] -eq 0xEF -and $raw[1] -eq 0xBB -and $raw[2] -eq 0xBF)) 'manifest must not start with a BOM'
  $m = [Text.Encoding]::UTF8.GetString($raw) | ConvertFrom-Json

  Assert-That ($m.schema_version -eq 1) 'schema_version should be 1'
  Assert-That ($m.version -eq $ver) 'version mismatch'
  Assert-That ($m.sequence -eq 42) 'sequence mismatch'
  Assert-That ($m.min_deployer_version -eq $ver) 'min_deployer_version should default to version'
  Assert-That (@($m.packages).Count -eq 4) 'expected 4 packages'
  $names = @($m.packages | ForEach-Object { $_.name })
  $ordinal = @($names | ForEach-Object { $_ })
  [Array]::Sort($ordinal, [StringComparer]::Ordinal)
  Assert-That (($names -join ',') -ceq ($ordinal -join ',')) 'packages in the manifest must be sorted by ordinal name'
  $server = $m.packages | Where-Object { $_.name -eq "printwork-server-$ver.tar.gz" }
  $latest = (Select-String -Path (Join-Path $root 'server/src/db/mod.rs') -Pattern 'LATEST_SCHEMA_VERSION:\s*i64\s*=\s*(\d+)').Matches[0].Groups[1].Value
  Assert-That ([int]$server.max_schema_version -eq [int]$latest) 'max_schema_version must equal LATEST_SCHEMA_VERSION in db/mod.rs'
  # The Deployer may be ahead of the server, never behind: it would refuse the package only at deployment.
  $supported = (Select-String -Path (Join-Path $root 'client/src/PrintWork.Deployer.Core/Services/DeployPlanner.cs') -Pattern '(?m)^\s*public const int MaxSupportedSchema\s*=\s*(\d+)\s*;').Matches[0].Groups[1].Value
  Assert-That ([int]$latest -le [int]$supported) "LATEST_SCHEMA_VERSION $latest is above MaxSupportedSchema $supported of the Deployer (DeployPlanner.cs)"
  $thumbs = $m.packages | Where-Object { $_.name -eq "printwork-thumbs-$ver.tar.gz" }
  Assert-That (-not ($thumbs.PSObject.Properties.Name -contains 'max_schema_version')) 'only the server package carries max_schema_version'
  foreach ($p in $m.packages) {
    $actual = (Get-FileHash -LiteralPath (Join-Path $dist $p.name) -Algorithm SHA256).Hash.ToLowerInvariant()
    Assert-That ($actual -ceq $p.sha256) "sha256 mismatch for $($p.name)"
    Assert-That ((Get-Item -LiteralPath (Join-Path $dist $p.name)).Length -eq $p.size) "size mismatch for $($p.name)"
  }

  # The signature must verify against the rebuilt payload and fail when anything changes.
  $pubXml = Get-PinnedPublicKeyXml $trusted
  $payload = Get-DeployManifestPayload $m.version ([string]$m.sequence) $m.min_deployer_version $m.packages
  Assert-That (Test-DeploySignature $pubXml $payload $m.signature) 'signature does not verify'
  $tampered = Get-DeployManifestPayload '2.3.5' ([string]$m.sequence) $m.min_deployer_version $m.packages
  Assert-That (-not (Test-DeploySignature $pubXml $tampered $m.signature)) 'signature verified a tampered version'
  $tamperedSeq = Get-DeployManifestPayload $m.version '43' $m.min_deployer_version $m.packages
  Assert-That (-not (Test-DeploySignature $pubXml $tamperedSeq $m.signature)) 'signature verified a tampered sequence'
  $badPkgs = @($m.packages | ForEach-Object { $_ | Select-Object * })
  $badPkgs[0].sha256 = ('0' * 64)
  $tamperedPkg = Get-DeployManifestPayload $m.version ([string]$m.sequence) $m.min_deployer_version $badPkgs
  Assert-That (-not (Test-DeploySignature $pubXml $tamperedPkg $m.signature)) 'signature verified a tampered package hash'

  # Self-verification must fail closed when the pinned key does not match the signing key.
  $bad = Join-Path $work 'bad-manifest.json'
  $msg = (& $pwshExe -NoProfile -File $signScript -DistDir $dist -Version $ver -Sequence '42' -OutputPath $bad -TrustedKeysFile $trustedOther -PrivateKeyEnvVar PW_TEST_SIGNING_KEY *>&1 | Out-String)
  Assert-That ($LASTEXITCODE -ne 0) 'sign script must fail when the pinned public key does not match'
  Assert-That ($msg -match 'Self-verification failed') "wrong failure for pinned key mismatch: $msg"
  Assert-That (-not (Test-Path -LiteralPath $bad)) 'no manifest may be written after a failed self-verification'

  # A schema 8 server must not be offered to a Deployer older than M0b. Early candidates of 0.8.0 were packaged before M0b, so a candidate is
  # only accepted while that very candidate, or a later one, is what the Deployer must be.
  $rc = '0.8.0-rc.10'
  $rcDist = Join-Path $work 'dist-rc'
  New-Item -ItemType Directory -Path $rcDist | Out-Null
  Copy-Item -LiteralPath (Join-Path $dist "printwork-server-$ver.tar.gz") -Destination (Join-Path $rcDist "printwork-server-$rc.tar.gz")
  $old = Join-Path $work 'migrations-7'
  New-Item -ItemType Directory -Path $old | Out-Null
  [IO.File]::WriteAllText((Join-Path $old '0007.sql'), 'PRAGMA user_version = 7;')
  $next = Join-Path $work 'migrations-9'
  New-Item -ItemType Directory -Path $next | Out-Null
  [IO.File]::WriteAllText((Join-Path $next '0009.sql'), 'PRAGMA user_version = 9;')
  foreach ($case in @(
      @{ min = '0.7.9'; migrations = $next; signed = $false },
      @{ min = '0.8.0'; migrations = $next; signed = $true },
      @{ min = '0.7.9'; migrations = ''; signed = $false },
      @{ min = '0.8.0-rc.1'; migrations = ''; signed = $false },
      @{ min = '0.8.0'; migrations = ''; signed = $true },
      @{ min = '0.7.9'; migrations = $old; signed = $true },
      @{ min = '0.8.0-rc.2'; migrations = ''; signed = $false; rc = $true },
      @{ min = '0.8.0-rc.10'; migrations = ''; signed = $true; rc = $true },
      @{ min = '0.8.0'; migrations = ''; signed = $true; rc = $true })) {
    $floor = Join-Path $work 'floor-manifest.json'
    $isRc = $case.ContainsKey('rc')
    $msg = (& $pwshExe -NoProfile -File $signScript -DistDir ($isRc ? $rcDist : $dist) -Version ($isRc ? $rc : $ver) -Sequence '42' -MinDeployerVersion $case.min -MigrationsDir $case.migrations -OutputPath $floor -TrustedKeysFile $trusted -PrivateKeyEnvVar PW_TEST_SIGNING_KEY *>&1 | Out-String)
    Assert-That (($LASTEXITCODE -eq 0) -eq $case.signed) "min_deployer_version $($case.min) with migrations '$($case.migrations)': $msg"
    Assert-That ((Test-Path -LiteralPath $floor) -eq $case.signed) "wrong manifest state for min_deployer_version $($case.min)"
    if (-not $case.signed) { Assert-That ($msg -match 'is below 0\.8\.0') "wrong failure for an old min_deployer_version: $msg" }
  }

  # A missing server package or missing key is an error.
  Remove-Item -LiteralPath (Join-Path $dist "printwork-server-$ver.tar.gz")
  $msg = (& $pwshExe -NoProfile -File $signScript -DistDir $dist -Version $ver -Sequence '42' -OutputPath $bad -TrustedKeysFile $trusted -PrivateKeyEnvVar PW_TEST_SIGNING_KEY *>&1 | Out-String)
  Assert-That ($LASTEXITCODE -ne 0) 'sign script must fail without the server package'
  Assert-That ($msg -match 'Server package .* is required') "wrong failure for missing server package: $msg"
  $env:PW_TEST_SIGNING_KEY = ''
  $msg = (& $pwshExe -NoProfile -File $signScript -DistDir $dist -Version $ver -Sequence '42' -OutputPath $bad -TrustedKeysFile $trusted -PrivateKeyEnvVar PW_TEST_SIGNING_KEY *>&1 | Out-String)
  Assert-That ($LASTEXITCODE -ne 0) 'sign script must fail without a signing key'
  Assert-That ($msg -match 'Missing signing key') "wrong failure for missing key: $msg"

  # A failed re-run must remove an older manifest from the same path.
  [IO.File]::WriteAllText($bad, 'stale')
  & $pwshExe -NoProfile -File $signScript -DistDir $dist -Version $ver -Sequence '42' -OutputPath $bad -TrustedKeysFile $trusted -PrivateKeyEnvVar PW_TEST_SIGNING_KEY *> $null
  Assert-That (-not (Test-Path -LiteralPath $bad)) 'a failed run must not leave an older manifest behind'

  $rsa.Dispose(); $other.Dispose()
  Write-Host 'PASS test-deploy-manifest'
}
finally {
  $env:PW_TEST_SIGNING_KEY = $savedKey
  if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
