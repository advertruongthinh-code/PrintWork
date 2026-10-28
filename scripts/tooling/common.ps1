Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Get-ProjectRoot {
  return (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..\..")).Path
}

function Get-GlobalToolingRoot {
  $root = if ($env:CODEX_GLOBAL_TOOLING_ROOT) {
    $env:CODEX_GLOBAL_TOOLING_ROOT
  } else {
    Join-Path $env:USERPROFILE ".codex\tooling"
  }
  return [System.IO.Path]::GetFullPath($root)
}

function Get-GlobalCodexRoot {
  return (Split-Path -Parent (Get-GlobalToolingRoot))
}

function Get-GlobalNodeRoot {
  $runtimeRoot = Join-Path (Get-GlobalCodexRoot) "runtimes\node"
  if (-not (Test-Path -LiteralPath $runtimeRoot -PathType Container)) {
    throw "Global Node runtime directory is missing: $runtimeRoot"
  }

  $nodeRoot = Get-ChildItem -LiteralPath $runtimeRoot -Directory |
    Sort-Object Name -Descending |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName "node.exe") -PathType Leaf } |
    Select-Object -First 1 -ExpandProperty FullName
  if (-not $nodeRoot) {
    throw "No global Node runtime with node.exe is available under: $runtimeRoot"
  }
  return $nodeRoot
}

function Get-GlobalUvRoot {
  $runtimeRoot = Join-Path (Get-GlobalToolingRoot) "runtimes"
  if (-not (Test-Path -LiteralPath $runtimeRoot -PathType Container)) {
    throw "Global runtime directory is missing: $runtimeRoot"
  }

  $uvRoot = Get-ChildItem -LiteralPath $runtimeRoot -Directory -Filter "uv-*" |
    Sort-Object Name -Descending |
    Where-Object {
      (Test-Path -LiteralPath (Join-Path $_.FullName "uv.exe") -PathType Leaf) -and
      (Test-Path -LiteralPath (Join-Path $_.FullName "uvx.exe") -PathType Leaf)
    } |
    Select-Object -First 1 -ExpandProperty FullName
  if (-not $uvRoot) {
    throw "No global uv runtime with uv.exe and uvx.exe is available under: $runtimeRoot"
  }
  return $uvRoot
}

function Get-GlobalPython {
  $python = Join-Path (Get-GlobalToolingRoot) "python\Scripts\python.exe"
  if (-not (Test-Path -LiteralPath $python -PathType Leaf)) {
    throw "Global tooling Python is missing: $python"
  }
  return $python
}

function Get-SerenaExe {
  $exe = Join-Path (Get-GlobalToolingRoot) "python\Scripts\serena.exe"
  if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
    throw "Global Serena executable is missing: $exe"
  }
  return $exe
}

function Get-GraphifyExe {
  $exe = Join-Path (Get-GlobalToolingRoot) "python\Scripts\graphify.exe"
  if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
    throw "Global Graphify executable is missing: $exe"
  }
  return $exe
}

function Use-GlobalToolPath {
  $globalRoot = Get-GlobalToolingRoot
  $pythonRoot = Join-Path $globalRoot "python\Scripts"
  $nodeRoot = Get-GlobalNodeRoot
  $uvRoot = Get-GlobalUvRoot

  $env:SERENA_HOME = Join-Path $globalRoot "state\serena\home"
  $env:PYTHONUTF8 = "1"
  $env:PATH = (@($uvRoot, $nodeRoot, $pythonRoot, $env:PATH) -join ";")
}

function Set-GitSafeDirectory {
  param([string]$Root = (Get-ProjectRoot))

  $normalized = [System.IO.Path]::GetFullPath($Root).Replace("\", "/")
  $env:GIT_CONFIG_COUNT = "1"
  $env:GIT_CONFIG_KEY_0 = "safe.directory"
  $env:GIT_CONFIG_VALUE_0 = $normalized
}

function Initialize-ToolingState {
  $root = Get-ProjectRoot
  foreach ($relative in @(
    ".tooling\logs",
    ".tooling\state\graphify",
    ".tooling\state\serena"
  )) {
    New-Item -ItemType Directory -Path (Join-Path $root $relative) -Force | Out-Null
  }
}
