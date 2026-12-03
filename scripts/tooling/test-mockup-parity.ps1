param(
  [string]$Root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
)

$ErrorActionPreference = 'Stop'

function Read-RepoText([string]$RelPath) {
  $full = Join-Path $Root $RelPath
  if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
    throw "Mockup parity check failed: missing required file '$RelPath'."
  }
  return [System.IO.File]::ReadAllText($full)
}

function Assert-Contains([string]$Text, [string]$Pattern, [string]$Label) {
  if ($Text -notmatch $Pattern) {
    throw "Mockup parity violation: $Label (expected pattern: $Pattern)."
  }
}

function Assert-NotContains([string]$Text, [string]$Pattern, [string]$Label) {
  if ($Text -match $Pattern) {
    throw "Mockup parity violation: $Label (forbidden pattern found: $Pattern)."
  }
}

function Assert-AllBrushesFrozen([string]$RelPath, [string]$Text) {
  $brushMatches = [regex]::Matches($Text, '<SolidColorBrush(?=\s|>)[^>]*>')
  if ($brushMatches.Count -eq 0) {
    throw "Mockup parity violation: '$RelPath' contains no <SolidColorBrush> definitions."
  }
  foreach ($m in $brushMatches) {
    if ($m.Value -notmatch 'po:Freeze="True"') {
      throw "Mockup parity violation: unfrozen SolidColorBrush in '$RelPath': $($m.Value)"
    }
  }
}

# 1. Theme dictionaries (Light & Dark 1:1 Claude Code tokens + 100% frozen brushes)
$lightXaml = Read-RepoText 'client/src/PrintWork.Desktop/Themes/Light.xaml'
Assert-AllBrushesFrozen 'client/src/PrintWork.Desktop/Themes/Light.xaml' $lightXaml
foreach ($tok in @('#F9F9F9', '#FFFFFF', '#1B365D', '#C24E0E', '#257DE0')) {
  Assert-Contains $lightXaml ([regex]::Escape($tok)) "Light.xaml missing approved mockup token '$tok'"
}

$darkXaml = Read-RepoText 'client/src/PrintWork.Desktop/Themes/Dark.xaml'
Assert-AllBrushesFrozen 'client/src/PrintWork.Desktop/Themes/Dark.xaml' $darkXaml
foreach ($tok in @('#0B0B0B', '#141414', '#2D5A9E', '#F0803C', '#257DE0')) {
  Assert-Contains $darkXaml ([regex]::Escape($tok)) "Dark.xaml missing approved mockup token '$tok'"
}

# 2. BaseStyles.xaml (BrandNavy PrimaryButton + 100ms ResizeBlue GridSplitter)
$baseStyles = Read-RepoText 'client/src/PrintWork.Desktop/Themes/BaseStyles.xaml'
Assert-Contains $baseStyles 'BrandNavyBrush' 'BaseStyles.xaml PrimaryButton must use BrandNavyBrush'
Assert-Contains $baseStyles 'BrandNavyInkBrush' 'BaseStyles.xaml PrimaryButton must use BrandNavyInkBrush'
Assert-Contains $baseStyles 'BeginTime="0:0:0\.1"' 'BaseStyles.xaml GridSplitter must use 100ms hover delay'
Assert-Contains $baseStyles 'SplitterActiveBrush' 'BaseStyles.xaml GridSplitter must define SplitterActiveBrush'
Assert-Contains $baseStyles '#257DE0' 'BaseStyles.xaml GridSplitter must use #257DE0'

# 3. OfficeShellWindow.xaml (45px TopBar + PrintWork wordmark, no legacy IDE activity bar)
$officeShell = Read-RepoText 'client/src/PrintWork.Desktop/Views/OfficeShellWindow.xaml'
Assert-Contains $officeShell 'Height="45"' 'OfficeShellWindow.xaml TopBar must be 45px'
Assert-Contains $officeShell 'WordmarkPrimaryBrush' 'OfficeShellWindow.xaml missing WordmarkPrimaryBrush'
Assert-Contains $officeShell 'WordmarkAccentBrush' 'OfficeShellWindow.xaml missing WordmarkAccentBrush'
Assert-NotContains $officeShell 'IdeActivityBarTabControl' 'OfficeShellWindow.xaml must not reintroduce IdeActivityBarTabControl'

# 4. OrdersWorkspaceView.xaml (44px SubbarHost, no KPI cards, no Alert row stripe, no QuickAdd)
$ordersView = Read-RepoText 'client/src/PrintWork.Desktop/Views/Tabs/OrdersWorkspaceView.xaml'
Assert-Contains $ordersView 'SubbarHost' 'OrdersWorkspaceView.xaml missing SubbarHost'
Assert-Contains $ordersView 'Height="44"' 'OrdersWorkspaceView.xaml SubbarHost must be 44px'
Assert-NotContains $ordersView 'KpiCardBorder' 'OrdersWorkspaceView.xaml must not render KPI cards'
Assert-NotContains $ordersView 'AlertOrderRowStyle' 'OrdersWorkspaceView.xaml must not use AlertOrderRowStyle'
Assert-NotContains $ordersView 'QuickAddRowPresenter' 'OrdersWorkspaceView.xaml must not reintroduce QuickAddRowPresenter'

# 5. DropzoneExplorerView.xaml (flush hairline split, no boxed NotionCardBorder)
$dropzone = Read-RepoText 'client/src/PrintWork.Desktop/Controls/DropzoneExplorerView.xaml'
Assert-NotContains $dropzone 'NotionCardBorder' 'DropzoneExplorerView.xaml must use flush hairline splits instead of NotionCardBorder'

# 6. PrintWork.Deployer theme anchor (extensible for Phase 2 Deployer mockup parity)
$deployerApp = Read-RepoText 'client/src/PrintWork.Deployer/App.xaml'
Assert-Contains $deployerApp 'Themes/Light\.xaml' 'PrintWork.Deployer/App.xaml must load Themes/Light.xaml'
Assert-Contains $deployerApp 'Themes/DeployerStyles\.xaml' 'PrintWork.Deployer/App.xaml must load Themes/DeployerStyles.xaml'

Write-Output 'PASS test-mockup-parity'
exit 0
