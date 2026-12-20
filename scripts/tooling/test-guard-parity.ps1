# Guard parity (card #178): runs the same hook payloads through the PowerShell guard still wired today
# (.agents/hooks/pre-tool-guard.ps1) and the Node guard that replaces it (scripts/tooling/pre-tool-guard.mjs).
# guard-parity-cases.json pins both decisions per case, so a change in either guard fails here; a case where the two
# differ carries its reason (KNOWN: an intended change, STRICTER: Node blocks more, LOOSER: Node allows a call ps1 refused
# for its own parsing limits, REGRESSION: Node lets through what ps1 blocked). Also checks the Node heavy list.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
# Both guards answer in UTF-8, and the table quotes Vietnamese owner lines.
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$pwshExe = (Get-Process -Id $PID).Path
$ps1Guard = Join-Path $root '.agents/hooks/pre-tool-guard.ps1'
$nodeGuard = Join-Path $root 'scripts/tooling/pre-tool-guard.mjs'
$tmp = (Join-Path ([IO.Path]::GetTempPath()) ('pw-parity-' + [guid]::NewGuid().ToString('N'))).Replace('\', '/')
$runId = [guid]::NewGuid().ToString('N')
$utf8 = [Text.UTF8Encoding]::new($false)
$watch = [Diagnostics.Stopwatch]::StartNew()
$failures = [Collections.Generic.List[string]]::new()
# The ps1 Level 1 and ponytail gates are off on GitHub runners; Node keeps its hold markers under CLAUDE_PROJECT_DIR.
$savedEnv = @{ GITHUB_ACTIONS = $env:GITHUB_ACTIONS; CLAUDE_PROJECT_DIR = $env:CLAUDE_PROJECT_DIR }

function Get-Field([object]$Object, [string]$Name) {
  $p = $Object.PSObject.Properties[$Name]
  if ($p) { return $p.Value }
  return $null
}

try {
  # Tokens: {{repo}}, {{tmp}}, {{run}} (per run), {{u:name}} (a fresh uuid per name and run, so one-shot approvals stay
  # unspent), {{tx:name}} (a transcript below), and each fixture repository by name.
  $raw = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'guard-parity-cases.json'))
  $repos = @(($raw | ConvertFrom-Json).repos)
  $uuids = @{}
  $text = [regex]::Replace($raw, '\{\{(?:(u|tx):)?(\w+)\}\}', {
      param($m)
      $kind = $m.Groups[1].Value
      $name = $m.Groups[2].Value
      if ($kind -eq 'u') {
        if (-not $uuids.ContainsKey($name)) { $uuids[$name] = [guid]::NewGuid().ToString() }
        return $uuids[$name]
      }
      if ($kind -eq 'tx') { return "$tmp/.claude/projects/parity/$name.jsonl" }
      if ($name -eq 'repo') { return $root.Replace('\', '/') }
      if ($name -eq 'tmp') { return $tmp }
      if ($name -eq 'run') { return $runId }
      if ($repos -contains $name) { return "$tmp/$name" }
      throw "Unknown token $($m.Value)"
    })
  $spec = $text | ConvertFrom-Json

  foreach ($r in $repos) {
    $null = New-Item -ItemType Directory -Force -Path "$tmp/$r"
    $null = & git -C "$tmp/$r" init -q -b pw-parity 2>&1
    if ($LASTEXITCODE -ne 0) { throw "git init failed in $tmp/$r" }
  }
  foreach ($f in $spec.files.PSObject.Properties) {
    $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $f.Name)
    $content = if ($f.Value -is [string]) { $f.Value } else { $f.Value | ConvertTo-Json -Depth 10 }
    [IO.File]::WriteAllText($f.Name, $content, $utf8)
  }
  foreach ($r in $spec.stage) {
    $null = & git -C "$tmp/$r" add -A 2>&1
    if ($LASTEXITCODE -ne 0) { throw "git add failed in $tmp/$r" }
  }
  $txDir = "$tmp/.claude/projects/parity"
  $null = New-Item -ItemType Directory -Force -Path $txDir
  foreach ($t in $spec.transcripts.PSObject.Properties) {
    $lines = [string[]]@($t.Value | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 20 })
    [IO.File]::WriteAllLines("$txDir/$($t.Name).jsonl", $lines, $utf8)
  }

  # A case gives its payload, or a shell command (cmd) run in the clean fixture repository with the ps1 verify-stamp
  # check skipped and no staged files; "with" adds or replaces top-level payload fields.
  $cases = for ($i = 0; $i -lt $spec.cases.Count; $i++) {
    $c = $spec.cases[$i]
    $why = Get-Field $c 'why'
    if ($c.ps1 -ne $c.node -and -not $why) { throw "Case '$($c.name)' decides differently without a why" }
    $payload = Get-Field $c 'payload'
    if ($null -eq $payload) {
      $payload = [ordered]@{ cwd = "$tmp/clean"; testStagedFiles = @(); skipVerifyStampCheck = $true }
      if ($c.provider -eq 'gemini') {
        $payload.toolCall = @{ name = 'run_command'; args = @{ CommandLine = $c.cmd } }
      } else {
        $payload.tool_name = if ($c.provider -eq 'claude') { 'PowerShell' } else { 'Bash' }
        $payload.tool_input = @{ command = $c.cmd }
      }
      $with = Get-Field $c 'with'
      if ($with) { foreach ($w in $with.PSObject.Properties) { $payload[$w.Name] = $w.Value } }
    }
    [pscustomobject]@{
      Index = $i; Name = $c.name; Provider = $c.provider; Ps1Root = Get-Field $c 'ps1Root'
      Json = $payload | ConvertTo-Json -Compress -Depth 20; Ps1 = $c.ps1; Node = $c.node; Why = $why
    }
  }

  $env:GITHUB_ACTIONS = $null
  $env:CLAUDE_PROJECT_DIR = "$tmp/clean"
  # ps1: exit 0 and a JSON decision (deny or block means deny). Node: exit 2 (Claude), or a JSON decision (Codex block,
  # Antigravity deny); anything else with exit 0 is allow.
  $results = @($cases | ForEach-Object -ThrottleLimit 8 -Parallel {
      $c = $_
      Set-Location $using:root
      $psArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $using:ps1Guard, '-Provider', $c.Provider)
      if ($c.Ps1Root) { $psArgs += @('-Root', $c.Ps1Root) }
      $out = ($c.Json | & $using:pwshExe @psArgs 2>$null) | Out-String
      $ps1 = if ($LASTEXITCODE -ne 0) { "exit $LASTEXITCODE" } else {
        $o = $out | ConvertFrom-Json
        if ($o -and $o.PSObject.Properties['decision'] -and $o.decision -in 'deny', 'block') { 'deny' } else { 'allow' }
      }
      $nodeArgs = @($using:nodeGuard) + @(if ($c.Provider -eq 'codex') { '--provider', 'codex' })
      $out = ($c.Json | & node @nodeArgs 2>$null) | Out-String
      $node = if ($LASTEXITCODE -eq 2) { 'deny' } elseif ($LASTEXITCODE -ne 0) { "exit $LASTEXITCODE" } elseif (-not $out.Trim()) { 'allow' } else {
        $o = $out | ConvertFrom-Json
        if ($o.PSObject.Properties['decision'] -and $o.decision -in 'deny', 'block') { 'deny' } else { 'allow' }
      }
      $c | Add-Member -NotePropertyName Ps1Got -NotePropertyValue $ps1 -PassThru | Add-Member -NotePropertyName NodeGot -NotePropertyValue $node -PassThru
    })

  # Node HK16 runs only when its checkout holds a ponytail SKILL.md (gitignored): "deny-if-skill" pins that.
  $ponytail = ([Uri](Join-Path $root 'scripts/tooling/hooks/ponytail-ultra.mjs')).AbsoluteUri
  $skill = (& node --input-type=module -e "import { existsSync } from 'node:fs'; const { SKILL_FILES } = await import('$ponytail'); console.log(SKILL_FILES.some((f) => existsSync(f)))") -eq 'true'
  $diffs = @(foreach ($r in ($results | Sort-Object Index)) {
      $wantNode = if ($r.Node -eq 'deny-if-skill') { if ($skill) { 'deny' } else { 'allow' } } else { $r.Node }
      if ($r.Ps1Got -ne $r.Ps1) { $failures.Add("ps1 '$($r.Name)': expected $($r.Ps1), got $($r.Ps1Got)") }
      if ($r.NodeGot -ne $wantNode) { $failures.Add("node '$($r.Name)': expected $wantNode, got $($r.NodeGot)") }
      if ($r.Ps1 -ne $wantNode) { [pscustomobject]@{ Name = $r.Name; Ps1 = $r.Ps1; Node = $wantNode; Why = $r.Why } }
    })

  # Heavy list: guard-config.json heavy (as Node reads it) matches Get-PrintWorkChangeTier, plus the guard's own files.
  . (Join-Path $PSScriptRoot 'compute-fingerprints.ps1')
  $samples = @(
    'server/migrations/0001.sql', 'server/src/db/mod.rs', 'server/src/auth.rs', 'server/src/krb5_shim.c', 'server/src/role_mapping.rs',
    'server/src/db/sessions.rs', 'server/src/routes/mod.rs', 'server/src/events.rs', 'server/src/routes/orders.rs', 'server/src/db/orders.rs',
    'server/src/files.rs', 'server/src/routes/system.rs', 'server/Cargo.toml', 'Server/Src/Auth.rs',
    'client/src/PrintWork.Core/Services/CertificatePinValidator.cs', 'client/src/PrintWork.Core/Services/RememberedSessionStore.cs',
    'client/src/PrintWork.Core/Services/SseEventListener.cs', 'client/src/PrintWork.Core/Services/RouteSelector.cs',
    'client/src/PrintWork.Core/Services/TrustedUpdateKeys.cs', 'client/src/PrintWork.Core/Services/UpdateService.cs',
    'client/src/PrintWork.Core/Contracts/ApiModels.cs', 'client/src/PrintWork.Desktop/trusted-endpoints.json',
    'client/src/PrintWork.Desktop/Views/UpdateGateWindow.xaml', 'client/src/PrintWork.Desktop/Views/UpdateGateWindow.xaml.cs',
    'client/src/PrintWork.Deployer/MainWindow.cs', 'client/src/PrintWork.Deployer.Core/Services/DeployPlanner.cs', 'installer/setup.iss',
    'deploy/compose.yml', 'scripts/release/pack.ps1', '.github/workflows/release.yml', 'VERSION', 'Cargo.toml', 'Cargo.lock',
    'crates/printwork-thumbs/Cargo.toml', '.claude/settings.json', '.claude/settings.local.json', '.agents/hooks.json', '.codex/hooks.json',
    '.githooks/pre-push', 'server/src/main.rs', 'server/src/jobs.rs', 'server/src/db/orders.rs.bak', 'client/src/PrintWork.Core/Services/CatalogStore.cs',
    'client/src/PrintWork.Deployerx/a.cs', 'crates/printwork-thumbs/src/lib.rs', 'docs/hooks.md', 'docs/designs/SITEMAP.md', 'AGENTS.md',
    'versions.txt', 'VERSION.md', '.agents/hooks/pre-tool-guard.ps1', 'scripts/tooling/verify.ps1', 'scripts/tooling/handoff.ps1',
    '.github/workflows/ci.yml', 'scripts/tooling/pre-tool-guard.mjs', 'scripts/tooling/guard-config.json', 'scripts/tooling/hooks/pw-rules.mjs',
    'scripts/tooling/hooks/handoff-gate.mjs'
  )
  $nodeHeavy = @((& node -e "const c = JSON.parse(require('fs').readFileSync(process.argv[1], 'utf8')); const r = new RegExp(c.heavy, 'i'); console.log(JSON.stringify(process.argv.slice(2).map((p) => r.test(p))))" -- (Join-Path $PSScriptRoot 'guard-config.json') @samples) | ConvertFrom-Json)
  if ($nodeHeavy.Count -ne $samples.Count) { throw "heavy list: node answered $($nodeHeavy.Count) of $($samples.Count) paths" }
  for ($i = 0; $i -lt $samples.Count; $i++) {
    $ps1Heavy = (Get-PrintWorkChangeTier @($samples[$i])) -eq 'heavy'
    $guardFile = $samples[$i] -match '^scripts/tooling/(pre-tool-guard\.mjs$|guard-config\.json$|hooks/)'
    if ($nodeHeavy[$i] -ne ($ps1Heavy -or $guardFile)) { $failures.Add("heavy list '$($samples[$i])': ps1 heavy=$ps1Heavy, Node heavy=$($nodeHeavy[$i])") }
  }

  Write-Output "Guard parity: $($cases.Count) cases, $($diffs.Count) decided differently (Node finds a ponytail SKILL.md: $skill)"
  Write-Output '| Case | ps1 | node | Why |'
  Write-Output '| --- | --- | --- | --- |'
  foreach ($d in $diffs) { Write-Output "| $($d.Name) | $($d.Ps1) | $($d.Node) | $($d.Why) |" }
  Write-Output "REGRESSION rows: $(@($diffs | Where-Object { $_.Why -like 'REGRESSION:*' }).Count)"
} finally {
  $env:GITHUB_ACTIONS = $savedEnv.GITHUB_ACTIONS
  $env:CLAUDE_PROJECT_DIR = $savedEnv.CLAUDE_PROJECT_DIR
  Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
if ($failures.Count -gt 0) {
  foreach ($f in $failures) { Write-Output "FAIL $f" }
  exit 1
}
Write-Output "PASS test-guard-parity ($($cases.Count) cases, $($diffs.Count) differences, $([int]$watch.Elapsed.TotalSeconds) s)"
