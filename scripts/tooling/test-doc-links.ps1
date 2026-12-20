param(
  [string]$Root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
)

# Every design doc is listed in SITEMAP.md with a valid status, and relative links in the main docs resolve.
$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path -LiteralPath $Root).Path
$errors = New-Object System.Collections.Generic.List[string]
$sitemapRel = 'docs/designs/SITEMAP.md'
$validStatuses = @('approved', 'implemented', 'superseded')
$listed = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
$superseded = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)

foreach ($line in [IO.File]::ReadAllLines((Join-Path $Root $sitemapRel))) {
  if ($line -notmatch '^\|\s*\[[^\]]+\]\(([^)/]+\.md)\)\s*\|\s*([^|\s]+)\s*\|') { continue }
  $rel = "docs/designs/$($Matches[1])"
  $status = $Matches[2].Trim()
  [void]$listed.Add($rel)
  if ($status -notin $validStatuses) { $errors.Add("SITEMAP has invalid status '$status' for '$rel'.") }
  if (-not (Test-Path -LiteralPath (Join-Path $Root $rel) -PathType Leaf)) { $errors.Add("SITEMAP references missing design file '$rel'.") }
  if ($status -eq 'superseded') { [void]$superseded.Add($rel) }
}
foreach ($f in Get-ChildItem -LiteralPath (Join-Path $Root 'docs/designs') -Filter '*.md' -File) {
  $rel = "docs/designs/$($f.Name)"
  if ($rel -ne $sitemapRel -and -not $listed.Contains($rel)) { $errors.Add("Design file '$rel' is not registered in $sitemapRel.") }
}

$docs = @(& git -C $Root -c core.quotePath=false ls-files --cached --others --exclude-standard -- '*.md') |
  ForEach-Object { [string]$_ } |
  Where-Object { $_ -match '^(AGENTS|README)\.md$|^docs/[^/]+\.md$|^docs/designs/[^/]+\.md$' } |
  Sort-Object -Unique
if ($LASTEXITCODE -ne 0) { throw 'git ls-files failed' }
foreach ($rel in $docs) {
  $full = Join-Path $Root $rel
  if ($superseded.Contains($rel) -or -not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
  $text = [regex]::Replace([IO.File]::ReadAllText($full), '(?ms)^```[^\r\n]*\r?\n.*?^```[ \t]*\r?$', '')
  $text = [regex]::Replace($text, '`[^`\r\n]+`', '')
  foreach ($m in [regex]::Matches($text, '\[[^\]]+\]\(([^)#\s]+)(?:#[^)]+)?\)')) {
    $href = $m.Groups[1].Value.Trim()
    if ($href -match '^(https?:|mailto:|file:|conversation:|#)') { continue }
    if (-not (Test-Path -LiteralPath ([IO.Path]::GetFullPath((Join-Path (Split-Path -Parent $full) $href))))) {
      $errors.Add("Broken relative link in '$rel': '$href'.")
    }
  }
}

if ($errors.Count -gt 0) {
  $errors | ForEach-Object { Write-Error $_ -ErrorAction Continue }
  exit 1
}
Write-Output "PASS test-doc-links ($($listed.Count) SITEMAP entries, $($docs.Count) docs scanned)"
exit 0
