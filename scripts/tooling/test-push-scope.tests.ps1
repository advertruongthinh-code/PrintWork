# Self-test for test-push-scope.ps1 on a throwaway repository.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'compute-fingerprints.ps1')
$script = Join-Path $PSScriptRoot 'test-push-scope.ps1'
$repo = Join-Path ([IO.Path]::GetTempPath()) ('pw-push-scope-' + [guid]::NewGuid().ToString('N'))

function Invoke-Repo([string[]]$GitArgs) { & git -C $repo @GitArgs *> $null; if ($LASTEXITCODE -ne 0) { throw "git $GitArgs failed" } }
function Set-File([string]$Rel, [string]$Text) {
  $full = Join-Path $repo $Rel
  [void][IO.Directory]::CreateDirectory((Split-Path -Parent $full))
  [IO.File]::WriteAllText($full, $Text)
}
function Set-Stamp([string[]]$Scopes) {
  Set-File '.dev/runs/latest/verify-stamp.json' (@{ status = 'PASS'; scopes = $Scopes; verifyFingerprint = (Get-PrintWorkVerifyFingerprint $repo) } | ConvertTo-Json)
}
function Save-Commit([string]$Message) { Invoke-Repo @('add', '-A'); Invoke-Repo @('commit', '-q', '--allow-empty', '-m', $Message) }
function Test-Push([string]$Label, [int]$Want, [string]$Match = '') {
  $out = & $script -Root $repo -BaseRef main 2>&1 | Out-String
  if ($LASTEXITCODE -ne $Want -or $out -notmatch $Match) { throw "$Label : expected exit $Want and '$Match', got $LASTEXITCODE`n$out" }
}

try {
  [void][IO.Directory]::CreateDirectory($repo)
  Invoke-Repo @('init', '-q', '-b', 'main')
  Invoke-Repo @('config', 'user.email', 'test@example.com')
  Invoke-Repo @('config', 'user.name', 'Test')
  Set-File '.gitignore' ".dev/`n"
  # The real workflow, so a renamed area rule turns this test red.
  Set-File '.github/workflows/ci.yml' ([IO.File]::ReadAllText((Join-Path $PSScriptRoot '../../.github/workflows/ci.yml')))
  Set-File 'server/src/main.rs' "fn main() {}`n"
  Save-Commit 'init'
  Invoke-Repo @('switch', '-q', '-c', 'feature')

  Set-File 'docs/a.md' "a`n"; Save-Commit 'docs'
  Test-Push 'docs only' 0
  Set-File 'server/src/main.rs' "fn main() { }`n"; Save-Commit 'server'
  Test-Push 'no stamp' 1 'Blocked pre-push: .*Server files.*-Scope Server,'
  Set-Stamp @('Repo')
  Test-Push 'a Repo stamp does not cover the server' 1 'Server files'
  Set-Stamp @('Repo', 'Server')
  Test-Push 'server verified' 0
  Set-File 'client/src/A.cs' "class A {}`n"; Save-Commit 'client'
  Test-Push 'a stamp of older files' 1 '-Scope Server,Client,'
  Set-Stamp @('All')
  Test-Push 'everything verified' 0
  Set-File 'client/src/A.cs' "class A { }`n"; Set-Stamp @('All')
  Test-Push 'the stamp vouches for an uncommitted file' 1 'Client files'
  Save-Commit 'client again'
  Test-Push 'same files, now committed' 0
  Remove-Item -LiteralPath (Join-Path $repo '.dev') -Recurse -Force
  $waiver = "Test ch$([char]0x01B0)a ch$([char]0x1EA1)y: "
  Save-Commit "x`n`n${waiver}<reason>"
  Test-Push 'an empty reason' 1
  Save-Commit "x`n`n${waiver}no dotnet here"
  Test-Push 'a reason lets the push through' 0
  Save-Commit 'next'
  Test-Push 'the reason covers one push' 1
} finally {
  if (Test-Path -LiteralPath $repo) { Remove-Item -LiteralPath $repo -Recurse -Force }
}
Write-Output 'PASS test-push-scope'
