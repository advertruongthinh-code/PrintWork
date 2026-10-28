param(
  [Parameter(Mandatory = $true, Position = 0)]
  [ValidateSet("query", "path", "explain")]
  [string]$Command,

  [Parameter(Position = 1, ValueFromRemainingArguments = $true)]
  [string[]]$Arguments
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "common.ps1")
. (Join-Path $PSScriptRoot "graphify-freshness.ps1")

$freshness = Invoke-GraphifyStructuralUpdate -EventLabel "GraphifyWrapper"
if (-not $freshness.fresh) {
  throw $freshness.message
}

$semantic = Get-GraphifySemanticStatus
if (-not $semantic.available) {
  [Console]::Error.WriteLine("Graphify semantic status is unavailable: $($semantic.error)")
} elseif ([int]$semantic.pending_count -gt 0) {
  $sample = @($semantic.pending_files | Select-Object -First 5) -join ", "
  [Console]::Error.WriteLine(
    "Graphify structural data is fresh; semantic extraction remains opt-in for $($semantic.pending_count) file(s): $sample"
  )
}

$root = Get-ProjectRoot
Push-Location -LiteralPath $root
try {
  & (Get-GraphifyExe) $Command @Arguments
  exit $LASTEXITCODE
} finally {
  Pop-Location
}
