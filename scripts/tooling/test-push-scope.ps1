# Pre-push: a branch that changes server or client files needs a green verify of that area on the same files. Reads the
# verify stamp only; it never builds. The area patterns come from ci.yml, so the push asks for what CI will run.
param([string]$Root = (Join-Path $PSScriptRoot '../..'), [string]$BaseRef = 'origin/main')

$ErrorActionPreference = 'Stop'
# Git writes commit messages and file names in UTF-8.
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$Root = (Resolve-Path -LiteralPath $Root).Path
. (Join-Path $PSScriptRoot 'compute-fingerprints.ps1')

$changed = @(& git -C $Root -c core.quotePath=false diff --name-only "$BaseRef...HEAD")
if ($LASTEXITCODE -ne 0) { throw "git diff against $BaseRef failed" }
$dirty = @(& git -C $Root status --porcelain --untracked-files=all | ForEach-Object { $_.Substring(3) })
$ci = [IO.File]::ReadAllText((Join-Path $Root '.github/workflows/ci.yml'))
$stamp = $null
try { $stamp = Get-Content -LiteralPath (Join-Path $Root '.dev/runs/latest/verify-stamp.json') -Raw | ConvertFrom-Json } catch { $stamp = $null }
$fresh = $stamp -and $stamp.status -eq 'PASS' -and $stamp.verifyFingerprint -eq (Get-PrintWorkVerifyFingerprint $Root)

$missing = @(foreach ($area in 'Server', 'Client') {
  $rule = [regex]::Match($ci, "(?s)\`$run$area = 'false'.*?Test-AreaMatch '([^']+)'")
  if (-not $rule.Success) { throw "ci.yml has no area pattern for $area" }
  $pattern = $rule.Groups[1].Value
  if (-not ($changed -match $pattern)) { continue }
  # The stamp covers the files on disk: an uncommitted change there means it does not vouch for the commit.
  if ($fresh -and ($stamp.scopes -contains 'All' -or $stamp.scopes -contains $area) -and -not ($dirty -match $pattern)) { continue }
  $area
})
if ($missing.Count -eq 0) { exit 0 }
# "Test chua chay: <reason>" (with its Vietnamese marks) in the last commit message lets that push through; CI still runs.
$message = (& git -C $Root log -1 --format=%B) -join "`n"
if ($message -match '(?m)^Test ch\u01B0a ch\u1EA1y: (?!<)\S') { exit 0 }
$scopes = $missing -join ','
Write-Output "Blocked pre-push: this branch changes $($missing -join ' and ') files with no green verify of that area on this commit. Commit, run pwsh -File scripts/tooling/verify.ps1 -Scope $scopes, then push (docs/hooks.md, pre-push)"
exit 1
