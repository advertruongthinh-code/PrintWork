// AGENTS.md SSoT: the agent pre-tool guard blocks secret reads and history-destroying Git commands.
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { CONFIG, decide, sessionVerdict, verdict } from "../../scripts/tooling/pre-tool-guard.mjs";

// The wiring tests run once the hooks call this guard (card #178 phase 2).
const WIRED = (() => {
  try { return readFileSync(".claude/settings.json", "utf8").includes("pre-tool-guard.mjs"); } catch { return false; }
})();
const UNWIRED = !WIRED && "the hook wiring still runs the PowerShell guard (card #178 phase 2)";

// On a fixed branch: on main (CI after a merge) a push that names no refspec is HK3 before anything else.
const bash = (command) => verdict({ tool_name: "Bash", tool_input: { command } }, { branch: () => "feature/x" });

test("blocks secret reads and destructive Git commands", () => {
  for (const c of ["cat .env", 'echo "$(cat ".en""v")"', "head -5 src/.env.local", "type .dev.vars", "Get-Content ops\\ad.keytab", "cat ~/.ssh/id_ed25519", "git push --force origin x", "git push -f", "git push --force-with-lease", "git reset --hard HEAD~1", "git commit --no-verify -m x"]) {
    assert.ok(bash(c), c);
  }
  assert.ok(verdict({ tool_name: "Read", tool_input: { file_path: "/repo/.env" } }));
});

test("allows ordinary work", () => {
  for (const c of ["cat .env.example", "pnpm qa:docs", "git push -u origin claude/x", "grep -rn environment src", "ls -a", "git reset --soft HEAD~1"]) {
    assert.equal(bash(c), null, c);
  }
  assert.equal(verdict({ tool_name: "Read", tool_input: { file_path: "docs/key-terms.md" } }), null);
  assert.equal(verdict(null), null);
});

// Before the tool backup (design 13, plan_notes 12 R1-feas-10): login files, scoped by their parent folder, and the
// backup folder are secret too.
test("blocks login files and the tool backup folder, scoped by parent folder", () => {
  // gh on Windows keeps its login in %APPDATA%\GitHub CLI\hosts.yml; Claude Code and Gemini name theirs .credentials.json
  // and oauth_creds.json wherever they sit; Git keeps stored passwords in .git-credentials.
  for (const c of ["cat ~/.claude/.credentials.json", "Get-Content C:\\Users\\x\\.codex\\auth.json", "cat ~/.config/gh/hosts.yml",
    "type %APPDATA%\\GitHub CLI\\hosts.yml", "Get-Content \"$env:APPDATA/GitHub CLI/hosts.yml\"", "ls ~/.claude/mcp-oauth-cache",
    "cat E:/TruongThinh-Website-backup-20261206/manifest.json", "dir E:\\TruongThinh-Website-backup-20261206", "cat ~/.config/other/.credentials.json",
    "cat ~/.gemini/oauth_creds.json", "cat ~/.git-credentials", "dir E:\\TruongThinh-Website-backup-20261129b"]) {
    assert.ok(bash(c), c);
  }
  for (const file of ["C:/Users/x/.claude/.credentials.json", "C:\\Users\\x\\.codex\\auth.json", "/home/u/.config/gh/hosts.yml",
    "C:\\Users\\x\\AppData\\Roaming\\GitHub CLI\\hosts.yml", "/home/u/.claude/mcp-oauth-tokens.json", "E:/TruongThinh-Website-backup-20261206/manifest.json",
    "E:\\TruongThinh-Website-backup-20261206\\home\\.claude\\skills\\a\\SKILL.md", "C:/Users/x/.local/share/.credentials.json",
    "/home/u/.gemini/oauth_creds.json", "/home/u/.git-credentials"]) {
    assert.ok(verdict({ tool_name: "Read", tool_input: { file_path: file } }), file);
  }
  // The backup of 2026-11-29 (before this guard) stays readable: the owner still restores from it.
  for (const c of ["cat src/worker/auth.mjs", "cat .claude/settings.json", "cat config/hosts.yml", "cat docs/auth.json",
    "node scripts/tooling/setup/backup.mjs verify 20261206", "git log --oneline", "dir E:\\TruongThinh-Website-backup-20261129",
    "cat E:/TruongThinh-Website-backup-20261129/home/notes.md"]) {
    assert.equal(bash(c), null, c);
  }
  for (const file of ["src/worker/auth.mjs", ".claude/settings.json", "config/hosts.yml", "docs/auth.json", ".tmp/backup/20261206.manifest.json",
    "E:/TruongThinh-Website-backup-20261129/home/notes.md", "E:\\TruongThinh-Website-backup-20261129"]) {
    assert.equal(verdict({ tool_name: "Read", tool_input: { file_path: file } }), null, file);
  }
});

// Windows reaches a file by other spellings: an NTFS stream suffix (name::$DATA) or an 8.3 short name (CREDEN~1.JSO).
test("NTFS stream suffixes and 8.3 short names do not get around the secret names", () => {
  const read = (file_path) => verdict({ tool_name: "Read", tool_input: { file_path } });
  for (const file of ["C:\\Users\\x\\.claude\\.credentials.json::$DATA", "C:\\Users\\x\\.codex\\auth.json:hidden", "C:\\Users\\x\\.git-credentials::$DATA",
    "C:\\Users\\x\\AppData\\Roaming\\GitHub CLI\\hosts.yml::$DATA", "C:\\Users\\x\\.claude\\CREDEN~1.JSO", "C:\\Users\\x\\CODEX~1\\auth.json",
    "C:\\Users\\x\\.gemini\\OAUTH_~1.JSO", "E:\\repo\\notes.txt:hidden"]) {
    assert.ok(read(file), file);
  }
  for (const c of ["type C:\\Users\\x\\.claude\\.credentials.json::$DATA", "Get-Content 'C:\\Users\\x\\.codex\\auth.json::$DATA'",
    "type C:\\Users\\x\\.claude\\CREDEN~1.JSO", "type C:\\Users\\x\\CODEX~1\\auth.json", "cat ~/.gemini/oauth_creds.json:x", "type CREDEN~1.JSO"]) {
    assert.ok(bash(c), c);
  }
  // Git revision syntax uses ~N too.
  for (const c of ["git reset --soft HEAD~1", "git log main~1..main", "git show HEAD~1:src/site/a.js", "git diff origin/main~2", "git log origin/main~1..HEAD"]) {
    assert.equal(bash(c), null, c);
  }
  for (const file of ["C:\\repo\\src\\site\\a.js", "/home/u/repo/docs/a.md", "src/site/a.js"]) assert.equal(read(file), null, file);
});

// A short name with no extension (ENV~1 is .env, GIT-CR~1 is .git-credentials) reaches a secret as well; Git revisions
// keep their ~N.
test("extensionless 8.3 short names in commands are blocked, Git revisions are not", () => {
  for (const c of ["cat ENV~1", "type GIT-CR~1", "cat NETRC~1", "cat PYPIRC~1", "type CF-TOK~1", "Get-Content \"ENV~1\"", "cat ./ENV~1",
    "type C:\\Users\\x\\ENV~1"]) {
    assert.ok(bash(c), c);
  }
  for (const c of ["git reset --soft HEAD~1", "git log main~1..main", "git show HEAD~1:src/a.js", "git show abc~1:docs/x", "git log origin/main~1..HEAD",
    "git diff HEAD~2 HEAD", "git rebase HEAD~3"]) {
    assert.equal(bash(c), null, c);
  }
});

// A trailing separator still opens the same file on Windows.
test("a secret path with a trailing separator is still blocked", () => {
  for (const file of ["C:\\Users\\x\\.claude\\.credentials.json\\", "/home/u/.netrc/", "C:/Users/x/.codex/auth.json/"]) {
    assert.ok(verdict({ tool_name: "Read", tool_input: { file_path: file } }), file);
  }
  for (const c of ["type C:\\Users\\x\\.claude\\.credentials.json\\", "cat ~/.netrc/"]) assert.ok(bash(c), c);
});

// The hook has 15 s (.claude/settings.json); a timed-out hook lets the command run. Every rule must decide in linear
// time, and a command past the length cap is refused outright.
test("a crafted long command is decided within a second: checked below the length cap, blocked above it", () => {
  for (const unit of ["=", ":", "(", "/", "a=", "=a", "git push ", "~", ".", "\\a"]) {
    for (const length of [60000, 200000]) {
      const command = unit.repeat(Math.ceil(length / unit.length)).slice(0, length);
      const start = performance.now();
      const result = bash(command);
      const ms = performance.now() - start;
      assert.ok(ms < 1000, `${JSON.stringify(unit)} x ${length}: ${Math.round(ms)} ms`);
      if (length > 65536) assert.match(result ?? "", /longer than/, `${JSON.stringify(unit)} x ${length}`);
    }
  }
  assert.match(verdict({ tool_name: "Read", tool_input: { file_path: "a/".repeat(40000) } }) ?? "", /longer than/);
});

// Windows opens a file by spellings its name does not show: trailing dots or spaces, `.` segments, a trailing separator,
// an NTFS stream. Every secret name, in every such spelling, as a path and inside a command.
test("Windows spellings of a secret name are blocked as a path and in a command", () => {
  const read = (file_path) => verdict({ tool_name: "Read", tool_input: { file_path } });
  for (const name of [".env", ".git-credentials", ".netrc", "id_rsa", "a.pem", "ENV~1"]) {
    for (const tail of ["", ".", "..", " ", ". .", "\\.", "/.", "\\", "/", "::$DATA", ":x", "\\.\\", "/./"]) {
      const spelled = `${name}${tail}`;
      for (const file of [`C:\\x\\${spelled}`, `/home/u/${spelled}`, `C:\\x\\.\\${spelled}`]) assert.ok(read(file), JSON.stringify(file));
      for (const c of [`cat ${spelled}`, `type "${spelled}"`, `Get-Content 'C:\\x\\${spelled}'`, `cat ./${spelled}`]) assert.ok(bash(c), JSON.stringify(c));
    }
  }
  // The plain names and Git and package syntax that look alike stay allowed.
  for (const c of ["cat .env.example", "cat .env.example.", "cat docs/env.md", "ls .", "cd ..", "git diff HEAD~1 -- .", "git log main~1..main",
    "pnpm add react@~18.2", "pnpm add -D typescript@~5.3", "npm i lodash@~4.17.21", "git show HEAD~1:src/a.js", "node a.mjs --out=dist/."]) {
    assert.equal(bash(c), null, c);
  }
  for (const file of ["docs/key-terms.md", "C:\\repo\\src\\site\\.\\a.js", "/home/u/repo/docs/."]) assert.equal(read(file), null, file);
});

// PowerShell and environment syntax put a secret path after a ':' in one word (-Path:, $env:USERPROFILE\, \\.\C:\);
// every ':'-separated piece of a word is read as a path.
test("a secret path after a ':' inside a command word is blocked", () => {
  for (const c of ["Get-Content -Path:.env.", "Get-Content -LiteralPath:C:\\x\\.env.", "Get-Content -Path:\"C:\\x\\.env.\"",
    "Select-String -Path:.env. -Pattern .", "Get-Content $env:USERPROFILE\\.git-credentials.", "gc $env:USERPROFILE\\.claude\\.credentials.json.",
    "Get-Content \"$env:USERPROFILE\\.netrc.\"", "Get-Content ${env:USERPROFILE}\\.netrc.", "cat \\\\.\\C:\\x\\.env."]) {
    assert.ok(bash(c), c);
  }
  for (const c of ["node a.js:12", "curl https://example.com/a.js", "git show HEAD~1:src/a.js", "git show abc~1:docs/x", "Get-Content -Path:docs\\a.md"]) {
    assert.equal(bash(c), null, c);
  }
});

// The Git rules read the command as written: a later line or a quoted message does not turn into a flag.
test("force-push, reset --hard and --no-verify are read on the raw command only", () => {
  for (const c of ["git push origin claude/x\nrm -f tmp", "git commit -m \"--no-verify\"", "git push origin x && rm -f a.txt"]) {
    assert.equal(bash(c), null, JSON.stringify(c));
  }
  for (const c of ["git push -f", "git push --force", "git push origin x --force", "git commit --no-verify -m x", "git reset --hard"]) {
    assert.ok(bash(c), c);
  }
});

// The Git rules read the words of each shell command: quotes removed, line continuations joined, the command ending at a
// newline, ;, &&, | or a parenthesis. A flag in quotes or glued to a separator is still the flag; a commit message is not.
test("the Git rules read quote-stripped words of each shell command", () => {
  const push = ["git", "push"].join(" ");
  const blocked = [`${push} -f;echo`, `${push} --force&&echo`, `${push} --force|cat`, `(${push} -f)`, `${push} origin x --force;`,
    `${push} --force-with-lease;ls`, `${push} origin x "--force"`, `${push} "-f"`, `git "push" -f`, "git reset \"--hard\"",
    "git commit '--no-verify' -m x", `${push} origin x \\\n--force`, `${push} origin x \`\n--force`, `${push} origin x \`\r\n--force`,
    `${push} --force-with-lease=origin/main`, `${push} -f`, `${push} --force`, "git commit --no-verify -m x", "git reset --hard"];
  for (const c of blocked) assert.ok(bash(c), JSON.stringify(c));
  const allowed = [`${push} origin feature\nrm -f tmp`, `${push} origin feature && rm -f tmp`, `${push} origin feature; rm -f tmp`,
    `${push} origin feature | rm -f tmp`, "git commit -m \"--no-verify\"", `${push} origin feature\nrm -rf -f build`, "git reset --soft HEAD~1"];
  for (const c of allowed) assert.equal(bash(c), null, JSON.stringify(c));
});

// A command handed to another shell or runner as one quoted word (bash -c '...', cmd /c "...", ssh host '...') is read
// as a command line of its own, up to three levels deep; a runner in front (env, sudo, xargs) does not hide git either.
test("the Git rules read a command wrapped in another shell or runner", () => {
  const push = ["git", "push"].join(" ");
  const blocked = [`bash -c '${push} --force origin x'`, "sh -c \"git commit --no-verify -m x\"", "sh -c \"git reset --hard\"",
    `powershell -Command "${push} -f"`, `pwsh -c '${push} -f'`, `cmd /c "${push} -f"`, `zsh -c '${push} --force'`, `ssh h '${push} -f'`,
    `env FOO=1 ${push} -f`, `sudo ${push} -f`, `xargs ${push} -f`, `bash -c "sh -c '${push} -f'"`];
  for (const c of blocked) assert.ok(bash(c), JSON.stringify(c));
  // A commit message is text, not a command, even when it mentions one: allowed. Pushing main itself is HK3 (hooks-guard.test.mjs).
  const allowed = [`${push} origin feature\nrm -f tmp`, "git commit -m \"--no-verify\"", `git commit -m "mention ${push} -f in msg"`,
    "bash -c 'git status'", `sh -c "${push} origin feature && rm -f tmp"`];
  for (const c of allowed) assert.equal(bash(c), null, JSON.stringify(c));
});

// A Glob pattern rooted at a drive or the file system root, or reaching one from its path, is a search from there.
test("a Glob pattern rooted at a drive or root, or reaching one from its path, is blocked", () => {
  const glob = (input) => verdict({ tool_name: "Glob", tool_input: input, cwd: "E:\\TruongThinh-Website" });
  for (const input of [{ pattern: "/**/*.js" }, { pattern: "/*" }, { pattern: "\\**" }, { pattern: "C:*" }, { pattern: "C:/**" },
    { path: "src", pattern: "../../**/*" }]) {
    assert.ok(glob(input), JSON.stringify(input));
  }
  for (const input of [{ path: "src", pattern: "../docs/*.md" }, { pattern: "**/*.mjs" }, { path: "src", pattern: "**/*.js" }]) {
    assert.equal(glob(input), null, JSON.stringify(input));
  }
});

// A search root with `..` is read after folding the `..` (and against the working folder when relative).
test("Grep and Glob: a search root that reaches a credential or root folder through .. is blocked", () => {
  const grep = (input) => verdict({ tool_name: "Grep", tool_input: input, cwd: "E:\\TruongThinh-Website" });
  const glob = (input) => verdict({ tool_name: "Glob", tool_input: input, cwd: "E:\\TruongThinh-Website" });
  for (const path of ["~/.claude/..", "C:\\Users\\x\\.claude\\..", "..\\..\\..\\..\\..\\..\\..", "../../../..", "C:\\Users\\x\\.aws", "~/.kube",
    "~/.docker", "~/.azure", "~/.gnupg", "C:\\Users\\x\\src\\..\\.ssh"]) {
    assert.ok(grep({ pattern: "x", path }), path);
    assert.ok(glob({ pattern: "**/*", path }), path);
  }
  for (const pattern of ["~/.claude/../**/*", "C:/Users/x/**/*", "../../../../../**/*"]) assert.ok(glob({ pattern }), pattern);
  for (const path of ["src/../docs", "src", "docs/..", "E:\\TruongThinh-Website\\src\\..\\docs"]) assert.equal(grep({ pattern: "x", path }), null, path);
  for (const pattern of ["src/**/*.mjs", "docs/../src/*.js"]) assert.equal(glob({ pattern }), null, pattern);
});

// Grep and Glob read many files at once: a glob naming a secret, or a search rooted at a home or credential folder,
// would print what Read refuses.
test("Grep and Glob: a secret glob or a search over a credential folder is blocked", () => {
  const grep = (input) => verdict({ tool_name: "Grep", tool_input: input });
  for (const input of [{ pattern: ".", glob: ".env" }, { pattern: ".", glob: "*.pem" }, { pattern: ".", glob: "**/.env*" },
    { pattern: "x", path: "C:\\Users\\x\\.claude" }, { pattern: "x", path: "~/.codex" }, { pattern: "x", path: "/home/u/.config/gh" },
    { pattern: "x", path: "C:\\Users\\x\\AppData\\Roaming\\GitHub CLI" }, { pattern: "x", path: "C:\\Users\\x" }, { pattern: "x", path: "~" },
    { pattern: "x", path: "C:\\" }, { pattern: "x", path: "E:\\TruongThinh-Website-backup-20261206" }]) {
    assert.ok(grep(input), JSON.stringify(input));
  }
  assert.ok(verdict({ tool_name: "Glob", tool_input: { pattern: "**/.env" } }));
  for (const input of [{ pattern: "TODO", path: "src" }, { pattern: "x", glob: "*.mjs" }, { pattern: "x", path: "E:\\TruongThinh-Website\\.claude\\skills" },
    { pattern: "x", path: ".claude" }, { pattern: "x" }]) {
    assert.equal(grep(input), null, JSON.stringify(input));
  }
  assert.equal(verdict({ tool_name: "Glob", tool_input: { pattern: "**/*.mjs" } }), null);
});

// One systematic check of every rule against backtracking: runs of the characters the rules care about, alone, mixed,
// and followed by a secret name, as a path and as a command, below and above the length cap.
test("pathological input is decided within a second, and a secret after a long run is still blocked", () => {
  const read = (file_path) => verdict({ tool_name: "Read", tool_input: { file_path } });
  const units = ["/", "\\", ".", ":", "~", "=", "(", " ", "\t", "'", "\"", "/.", "\\.", ". ", ":~", "=(", "~1", "a/", ".env:", ".pem.", "A~1.", "\\\\?\\", "git push "];
  for (const unit of units) {
    for (const length of [30000, 60000, 100000, 200000]) {
      const run = unit.repeat(Math.ceil(length / unit.length)).slice(0, length);
      for (const [text, secret] of [[run, false], [`a${run}x`, false], [`${run}/.env`, true], [`.env${run}`, false]]) {
        for (const [form, decide] of [["path", read], ["command", bash]]) {
          const start = performance.now();
          const result = decide(text);
          const ms = performance.now() - start;
          const label = `${form} ${JSON.stringify(unit)} x ${length}${secret ? " + /.env" : ""}`;
          assert.ok(ms < 1000, `${label}: ${Math.round(ms)} ms`);
          if (secret) assert.ok(result, label);
        }
      }
    }
  }
});

// Home-folder files that hold registry or account tokens.
test("blocks .netrc, .pypirc and ~/.claude.json", () => {
  for (const c of ["cat ~/.netrc", "type %USERPROFILE%\\_netrc", "cat ~/.pypirc", "cat ~/.claude.json", "Get-Content $HOME\\.claude.json.backup"]) assert.ok(bash(c), c);
  for (const file of ["/home/u/.netrc", "C:\\Users\\x\\.pypirc", "C:/Users/x/.claude.json"]) assert.ok(verdict({ tool_name: "Read", tool_input: { file_path: file } }), file);
  assert.equal(bash("cat .claude/settings.json"), null);
});

test("every command-running tool passes through the guard", { skip: UNWIRED }, async () => {
  const { readFileSync } = await import("node:fs");
  const settings = JSON.parse(readFileSync(".claude/settings.json", "utf8"));
  const guards = settings.hooks.PreToolUse.filter((h) => h.hooks.some((x) => x.command.includes("pre-tool-guard.mjs")));
  const matchers = guards.map((h) => new RegExp(`^(${h.matcher})$`));
  // Shell tools of Claude Code on Windows and the desktop app's terminal tool run commands too (PR #1199 review).
  for (const tool of ["Bash", "PowerShell", "mcp__terminal__run_in_terminal", "Read", "Edit", "Write", "Grep", "Glob"]) {
    assert.ok(matchers.some((m) => m.test(tool)), tool);
  }
  // A Glob call goes through the hook the settings name and is refused there.
  const globHook = guards.find((g) => new RegExp(`^(${g.matcher})$`).test("Glob"));
  assert.ok(globHook, "a guard hook matches Glob");
  const script = globHook.hooks[0].command.match(/"\$CLAUDE_PROJECT_DIR\/([^"]+)"/)[1];
  for (const tool_input of [{ pattern: "**/.env" }, { pattern: "**/*", path: "~/.claude" }]) {
    const run = spawnSync(process.execPath, [script], { input: JSON.stringify({ tool_name: "Glob", tool_input }), encoding: "utf8" });
    assert.equal(run.status, 2, JSON.stringify(tool_input));
  }
  // The cloud setup writes the same hooks into ~/.claude/settings.json (tests/tooling/cloud-setup.test.mjs).
  for (const tool of ["MultiEdit", "mcp__graphify__query_graph", "mcp__serena__find_symbol", "Workflow", "Agent", "Task", "mcp__ccd_session__start_session", "mcp__ccd_session_mgmt__set_session_model", "mcp__ccd_pr__set_auto_merge",
    "mcp__plugin_probe-mcp_serena__find_symbol", "mcp__plugin_graphify_graphify__query_graph"]) {
    assert.ok(matchers.some((m) => m.test(tool)), tool);
  }
  assert.ok(verdict({ tool_name: "PowerShell", tool_input: { command: "Get-Content .env" } }));
  assert.ok(verdict({ tool_name: "mcp__terminal__run_in_terminal", tool_input: { command: "git push --force" } }));
});

test("reads a comma-separated PowerShell path list", () => {
  assert.ok(verdict({ tool_name: "PowerShell", tool_input: { command: "Get-Content -Path .env,notes.txt" } }), "a comma-separated path list");
});

test("answers each host in its own format", () => {
  const run = (payload) => spawnSync(process.execPath, ["scripts/tooling/pre-tool-guard.mjs"], { input: JSON.stringify(payload), encoding: "utf8" });
  const claude = run({ tool_name: "Bash", tool_input: { command: "cat .env" } });
  assert.equal(claude.status, 2);
  assert.match(claude.stderr, /Blocked/);
  assert.equal(run({ tool_name: "Bash", tool_input: { command: "ls" } }).status, 0);
  const agy = run({ toolCall: { args: { CommandLine: "git reset --hard" } } });
  assert.equal(JSON.parse(agy.stdout).decision, "deny");
});

test("Serena paths pass through the secret check", () => {
  assert.ok(verdict({ tool_name: "mcp__serena__read_file", tool_input: { relative_path: ".env" } }));
});

// hooks.md: Claude Code, Codex and Antigravity call the same guard script (owner 2026-12-19, like PrintWork).
test("every agent host calls the same guard", { skip: UNWIRED }, async () => {
  const { readFileSync } = await import("node:fs");
  // Every hook `command` string of a config file that runs the guard.
  const walk = (v) => (Array.isArray(v) ? v.flatMap(walk) : v && typeof v === "object" ? Object.entries(v).flatMap(([k, x]) => (k === "command" ? [x] : walk(x))) : []);
  const commands = (file) => walk(JSON.parse(readFileSync(file, "utf8"))).filter((c) => /pre-tool-guard\.mjs/.test(c));
  for (const file of [".claude/settings.json", ".codex/hooks.json", ".agents/hooks.json"]) assert.ok(commands(file).length, file);
  assert.ok(commands(".codex/hooks.json").every((c) => c.includes("--provider codex")));
  // Each host gets the block in its own format from the same script.
  const run = (payload) => spawnSync(process.execPath, ["scripts/tooling/pre-tool-guard.mjs"], { input: JSON.stringify(payload), encoding: "utf8" });
  const secret = ["cat", ".env"].join(" ");
  assert.equal(run({ tool_name: "Bash", tool_input: { command: secret } }).status, 2);
  assert.equal(JSON.parse(run({ toolCall: { name: "run_command", args: { CommandLine: secret } } }).stdout).decision, "deny");
  assert.equal(JSON.parse(run({ toolCall: { name: "call_mcp_tool", args: { CommandLine: "ls" } } }).stdout).decision, "allow");
  const codex = (payload) => spawnSync(process.execPath, ["scripts/tooling/pre-tool-guard.mjs", "--provider", "codex"], { input: JSON.stringify(payload), encoding: "utf8" });
  const blocked = codex({ tool_name: "Bash", tool_input: { command: secret } });
  assert.equal(blocked.status, 0, blocked.stderr);
  const answer = JSON.parse(blocked.stdout);
  assert.equal(answer.decision, "block");
  assert.equal(answer.hookSpecificOutput.permissionDecision, "deny");
  assert.equal(codex({ tool_name: "Bash", tool_input: { command: "ls" } }).stdout, "");
});

// Codex: shell commands as `cmd` or an argv array, and apply_patch, go through the same rules.
test("Codex payloads: argv commands, cmd and apply_patch targets", () => {
  const env = [".", "env"].join("");
  assert.match(verdict({ tool_name: "exec_command", tool_input: { cmd: "git push --force origin x" } }) ?? "", /^Blocked HK2/);
  assert.match(verdict({ tool_name: "shell", tool_input: { command: ["bash", "-lc", "git reset --hard"] } }) ?? "", /^Blocked HK2/);
  assert.match(verdict({ tool_name: "Bash", tool_input: { command: ["gh", "pr", "merge", "12"] } }) ?? "", /^Blocked HK3/);
  const patch = (file) => ({ tool_name: "apply_patch", tool_input: { command: `*** Begin Patch\n*** Update File: ${file}\n@@\n-a\n+b\n*** End Patch` } });
  assert.match(verdict(patch(".git/config")) ?? "", /^Blocked HK2/);
  assert.match(verdict(patch(`src/${env}`)) ?? "", /^Blocked HK1/);
  assert.match(verdict({ tool_name: "apply_patch", tool_input: "*** Begin Patch\n*** Add File: .git/hooks/pre-push\n+x\n*** End Patch" }) ?? "", /^Blocked HK2/);
  assert.equal(verdict(patch("src/site/app.js")), null);
  // Codex applies indented headers, a later file of several, Move to targets and CRLF patches (code review of #1641).
  const text = (lines) => ({ tool_name: "apply_patch", tool_input: { command: ["*** Begin Patch", ...lines, "*** End Patch"].join("\r\n") } });
  assert.match(verdict(text(["  *** Update File: .git/config", "@@", "-a", "+b"])) ?? "", /^Blocked HK2/);
  assert.match(verdict(text(["\t*** Add File: src/" + env, "+x"])) ?? "", /^Blocked HK1/);
  assert.match(verdict(text(["*** Add File: src/a.js", "+x", "*** Delete File: src/" + env])) ?? "", /^Blocked HK1/);
  assert.match(verdict(text(["*** Update File: src/a.js", "*** Move to: .git/hooks/pre-push", "@@", "-a", "+b"])) ?? "", /^Blocked HK2/);
  // A relative path is read from the folder the patch runs in.
  assert.match(verdict({ ...text(["*** Update File: config", "@@", "-a", "+b"]), cwd: "E:/repo/.git" }) ?? "", /^Blocked HK2/);
  assert.match(verdict({ tool_name: "apply_patch", cwd: "E:/repo", tool_input: { workdir: ".git", command: "*** Begin Patch\n*** Update File: config\n*** End Patch" } }) ?? "", /^Blocked HK2/);
  // A command in a later field is still checked when an earlier one is empty.
  assert.match(verdict({ tool_name: "exec_command", tool_input: { command: "", cmd: "git reset --hard" } }) ?? "", /^Blocked HK2/);
  // Security review of #1641: a decoy field, a value String() cannot read, argv words with quotes or empty strings,
  // apply_patch run from the shell, patch text in content, a patch with no header, and write_stdin.
  assert.match(verdict({ tool_name: "exec_command", tool_input: { command: "ls", cmd: "git reset --hard" } }) ?? "", /^Blocked HK2/);
  assert.match(verdict({ tool_name: "mcp__github__merge_pull_request", tool_input: { pullNumber: 1, cmd: { toString: 1 } } }) ?? "", /^Blocked HK3/);
  assert.match(verdict({ tool_name: "mcp__serena__read_file", tool_input: { relative_path: env, cmd: { toString: 1 } } }) ?? "", /^Blocked HK1/);
  assert.match(verdict({ tool_name: "exec_command", tool_input: { command: ["git", "-c", "x.y='", "commit", "--no-verify"] } }) ?? "", /^Blocked HK2/);
  assert.match(verdict({ tool_name: "exec_command", tool_input: { command: ["git", "-c", 'x.y="', "commit", "--no-verify", "-m", 'a"b'] } }) ?? "", /^Blocked HK2/);
  assert.match(verdict({ tool_name: "exec_command", tool_input: { command: ["git", "commit", "--allow-empty-message", "-m", "", "--no-verify"] } }) ?? "", /^Blocked HK2/);
  // The plain join of argv words is checked too, so a message that reads like a command blocks (the safe direction).
  assert.match(verdict({ tool_name: "exec_command", tool_input: { command: ["git", "commit", "-m", "fix; git reset --hard"] } }) ?? "", /^Blocked HK2/);
  assert.match(verdict({ tool_name: "exec_command", tool_input: { command: ["apply_patch", "*** Begin Patch\n*** Update File: .git/config\n*** End Patch"] } }) ?? "", /^Blocked HK2/);
  assert.match(verdict({ tool_name: "Bash", tool_input: { command: "apply_patch <<'EOF'\n*** Begin Patch\n*** Add File: .git/hooks/pre-push\n+x\n*** End Patch\nEOF" } }) ?? "", /^Blocked HK2/);
  assert.match(verdict({ tool_name: "apply_patch", tool_input: { content: "*** Begin Patch\n*** Update File: .git/config\n*** End Patch" } }) ?? "", /^Blocked HK2/);
  assert.match(verdict({ tool_name: "apply_patch", tool_input: { command: "no header here" } }) ?? "", /^Blocked HK2/);
  assert.match(verdict({ tool_name: "write_stdin", tool_input: { chars: "git reset --hard\n" } }) ?? "", /^Blocked HK2/);
  // Security recheck: a shell behind env, timeout or sudo, combined flags, a secret read inside it, and deep nesting.
  for (const argv of [["env", "bash", "-c", "git reset --hard"], ["/usr/bin/env", "bash", "-c", "git reset --hard"], ["timeout", "5", "bash", "-c", "git reset --hard"],
    ["sudo", "sh", "-c", "git push --force origin x"], ["bash", "-ec", "git reset --hard"], ["bash", "-lic", "git reset --hard"]]) {
    assert.match(verdict({ tool_name: "exec_command", tool_input: { command: argv } }) ?? "", /^Blocked HK2/, argv.join(" "));
  }
  assert.match(verdict({ tool_name: "exec_command", tool_input: { command: ["env", "bash", "-c", `cat ${env}`] } }) ?? "", /^Blocked HK1/);
  let deep = []; for (let i = 0; i < 20000; i++) deep = [deep];
  assert.match(verdict({ tool_name: "mcp__serena__read_file", tool_input: { relative_path: "a.txt", cmd: deep } }) ?? "", /^Blocked HK1 guard/);
  assert.equal(verdict({ tool_name: "Bash", tool_input: { command: 'git commit -m "fix: a; b | c"' } }), null);
});

// Antigravity wraps MCP tools in call_mcp_tool: the MCP merge rule and the secret path rule see the unwrapped call.
test("Antigravity call_mcp_tool is unwrapped before the MCP and path rules", () => {
  const env = [".", "env"].join("");
  const call = (ServerName, ToolName, Arguments) => ({ toolCall: { name: "call_mcp_tool", args: { ServerName, ToolName, Arguments } } });
  assert.match(verdict(call("github", "merge_pull_request", "{\"pull_number\": 3}")) ?? "", /^Blocked HK3/);
  assert.match(verdict(call("serena", "read_file", { relative_path: env })) ?? "", /^Blocked HK1/);
  assert.equal(verdict(call("serena", "find_symbol", "{\"name_path\": \"x\"}")), null);
  assert.equal(verdict(call("serena", "find_symbol", "not json")), null);
  const nested = `{"relative_path":"a.txt","cmd":${"[".repeat(20000)}${"]".repeat(20000)}}`;
  assert.match(verdict(call("serena", "read_file", nested)) ?? "", /^Blocked HK1 guard/);
  // Arguments encoded twice, an empty server name, and arguments that are only text still meet the rules.
  assert.match(verdict(call("serena", "read_file", JSON.stringify(JSON.stringify({ relative_path: env })))) ?? "", /^Blocked HK1/);
  assert.match(verdict(call("GitHub", "merge_pull_request", {})) ?? "", /^Blocked HK3/);
  assert.match(verdict(call("", "x", "git reset --hard")) ?? "", /^Blocked HK2/);
});

// hooks.md HK1, the Antigravity probe: the hook starts in `.agents/` and fails open.
test("Antigravity: the hook command starts from .agents/ and the file tools are guarded", { skip: UNWIRED }, async () => {
  const { readFileSync } = await import("node:fs");
  const [entry] = JSON.parse(readFileSync(".agents/hooks.json", "utf8"))["printwork-safety-guard"].PreToolUse;
  const [script, ...flags] = entry.hooks[0].command.replace(/^node /, "").split(" ");
  for (const name of ["run_command", "read_file", "write_file", "edit_file"]) {
    assert.match(name, new RegExp(`^(${entry.matcher})$`));
  }
  const run = (name, args) => spawnSync(process.execPath, [script, ...flags], { cwd: ".agents", input: JSON.stringify({ toolCall: { name, args } }), encoding: "utf8" });
  for (const name of ["read_file", "write_file", "edit_file"]) {
    const result = run(name, { Path: "C:\\repo\\.env" });
    assert.equal(result.status, 0, result.stderr);
    assert.equal(JSON.parse(result.stdout).decision, "deny", name);
  }
  assert.equal(JSON.parse(run("read_file", { Path: "C:\\repo\\.env.example" }).stdout).decision, "allow");
  // Antigravity writes name the file TargetFile and view_file names it AbsolutePath (security review, card #178).
  for (const name of ["view_file", "write_to_file", "replace_file_content"]) assert.match(name, new RegExp(`^(${entry.matcher})$`));
  assert.equal(JSON.parse(run("view_file", { AbsolutePath: "C:\\repo\\.env" }).stdout).decision, "deny");
  assert.equal(JSON.parse(run("write_to_file", { TargetFile: "C:\\repo\\.git\\hooks\\pre-push" }).stdout).decision, "deny");
  assert.equal(JSON.parse(run("replace_file_content", { TargetFile: "C:\\repo\\src\\a.md" }).stdout).decision, "allow");
});

// cloud-setup.sh copies the guard alone into the user settings: on its own it must still block secret reads.
test("the guard copied alone, as cloud-setup.sh does, still blocks a secret read and lets edits through", async (t) => {
  const { mkdtempSync, rmSync, copyFileSync } = await import("node:fs");
  const { join } = await import("node:path");
  const { tmpdir } = await import("node:os");
  const dir = mkdtempSync(join(tmpdir(), "tt-alone-"));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  copyFileSync("scripts/tooling/pre-tool-guard.mjs", join(dir, "pre-tool-guard.mjs"));
  const run = (payload) => spawnSync(process.execPath, [join(dir, "pre-tool-guard.mjs")], { input: JSON.stringify(payload), encoding: "utf8", env: { ...process.env, CLAUDE_PROJECT_DIR: dir } });
  assert.equal(run({ tool_name: "Read", tool_input: { file_path: join(dir, ".env") } }).status, 2);
  assert.equal(run({ session_id: "s", tool_name: "Edit", tool_input: { file_path: join(dir, "src/site/a.js") }, cwd: dir }).status, 0);
});

test("HK20: raw git worktree add and move are blocked unless guard-config.json turns HK20 off; listing and removing are not", () => {
  for (const c of ["git worktree add ../x -b y origin/main", "git -C E:/repo worktree add .claude/worktrees/x", "git worktree move a b"]) {
    if (CONFIG.modules?.HK20 === false) assert.equal(bash(c), null, c);
    else assert.match(bash(c) ?? "", /HK20/, c);
  }
  for (const c of ["git worktree list", "git worktree remove x", "git worktree prune", "pnpm worktree:new claude/x"]) assert.equal(bash(c), null, c);
});

// HK21 (owner 2026-12-20): no subagent runs on Fable, Astra or Carbon; no owner line lifts it.
test("HK21 blocks a banned model asked by a spawn, a Workflow or an agent CLI", () => {
  const model = (payload) => assert.match(verdict(payload) ?? "", /^Blocked HK21: Fable, Astra and Carbon are blocked for subagents\.$/, JSON.stringify(payload));
  model({ tool_name: "Agent", tool_input: { subagent_type: "general-purpose", model: "claude-fable-5-2" } });
  model({ tool_name: "spawn_agent", tool_input: { model: "gpt-6.3-astra" } });
  model({ tool_name: "collaboration.spawn_agent", tool_input: { model: "GPT-6.3-Astra" } });
  model({ toolCall: { name: "invoke_subagent", args: { Subagents: [{ Model: "gemini-4-carbon-high" }] } } });
  model({ tool_name: "Workflow", tool_input: { script: "agent('x', { model: 'claude-fable-5-2' })" } });
  model({ tool_name: "Workflow", tool_input: { script: "x", args: { opts: { model: "fable" } } } });
  model({ tool_name: "Workflow", tool_input: { script: "const models = ['claude-opus-5-5', 'claude-fable-5-2'];" } });
  model({ tool_name: "mcp__ccd_session__start_session", tool_input: { initiation: "user_asked", model: "claude-fable-5-2" } });
  model({ tool_name: "mcp__ccd_session_mgmt__set_session_model", tool_input: { session_id: "self", model: "claude-fable-5-2" } });
  for (const c of ["cmd /c codex exec -m gpt-6.3-astra x", "cmd.exe /C claude -p x --model fable"]) assert.match(bash(c) ?? "", /^Blocked HK21/, c);
  // Paths and file names are no model id.
  assert.equal(verdict({ tool_name: "Workflow", tool_input: { script: "read('docs/fable.md'); read('notes/carbon/x')" } }), null);
  for (const c of ["claude -p hi --model fable", "codex exec -m gpt-6.3-astra x", "gemini --model=gemini-4-carbon -p x"]) assert.match(bash(c) ?? "", /^Blocked HK21/, c);
  for (const payload of [{ tool_name: "Agent", tool_input: { model: "opus" } }, { tool_name: "Agent", tool_input: { subagent_type: "fork", model: "fable" } },
    { tool_name: "Workflow", tool_input: { script: "agent('write about the carbon cycle and a fable')" } }]) assert.equal(verdict(payload), null, JSON.stringify(payload));
});

test("HK21 reads the model a spawn would run on: agent file, CLAUDE_CODE_SUBAGENT_MODEL, the parent's for a fork", async (t) => {
  const dir = mkdtempSync(join(tmpdir(), "tt-hk21-"));
  const saved = { CLAUDE_PROJECT_DIR: process.env.CLAUDE_PROJECT_DIR, CLAUDE_CODE_SUBAGENT_MODEL: process.env.CLAUDE_CODE_SUBAGENT_MODEL };
  t.after(() => {
    rmSync(dir, { recursive: true, force: true });
    for (const [key, value] of Object.entries(saved)) {
      if (value === undefined) delete process.env[key];
      else process.env[key] = value;
    }
  });
  process.env.CLAUDE_PROJECT_DIR = dir;
  delete process.env.CLAUDE_CODE_SUBAGENT_MODEL;
  mkdirSync(join(dir, ".claude", "agents"), { recursive: true });
  writeFileSync(join(dir, ".claude", "agents", "pricey.md"), "---\nname: pricey\nmodel: claude-fable-5-2\n---\nbody\n");
  const transcript = join(dir, "s.jsonl");
  // The latest turn may be a <synthetic> placeholder: the real model before it counts.
  const parent = (model) => writeFileSync(transcript, [model, "<synthetic>"].map((m) => JSON.stringify({ type: "assistant", message: { model: m, content: [] } })).join("\n") + "\n");
  const spawn = async (tool_input) => (await sessionVerdict({ tool_name: "Agent", tool_input, transcript_path: transcript })).block ?? null;
  parent("claude-opus-5-5");
  assert.match(await spawn({ subagent_type: "pricey" }) ?? "", /^Blocked HK21/);
  assert.equal(await spawn({ subagent_type: "pricey", model: "opus" }), null, "the param comes first");
  assert.equal(await spawn({ subagent_type: "fork" }), null);
  process.env.CLAUDE_CODE_SUBAGENT_MODEL = "claude-fable-5-2";
  assert.match(await spawn({ subagent_type: "general-purpose" }) ?? "", /^Blocked HK21/);
  // Its order against the param is not verified, so a banned value blocks even a spawn that names a model.
  assert.match(verdict({ tool_name: "Agent", tool_input: { model: "opus" } }) ?? "", /^Blocked HK21/);
  process.env.CLAUDE_CODE_SUBAGENT_MODEL = "sonnet";
  assert.equal(await spawn({ subagent_type: "general-purpose" }), null, "a set default is used before the parent's model");
  delete process.env.CLAUDE_CODE_SUBAGENT_MODEL;
  parent("claude-fable-5-2");
  assert.match(await spawn({ subagent_type: "fork", model: "opus" }) ?? "", /^Blocked HK21/, "a fork runs on the parent's model");
  assert.match(await spawn({ subagent_type: "general-purpose" }) ?? "", /^Blocked HK21/, "no model inherits the parent's");
  assert.equal(await spawn({ subagent_type: "general-purpose", model: "sonnet" }), null);
  // A desktop session started as a fork or without a model runs on the caller's model.
  const start = async (tool_input) => (await sessionVerdict({ tool_name: "mcp__ccd_session__start_session", tool_input, transcript_path: transcript })).block ?? null;
  assert.match(await start({ initiation: "user_asked", prompt: "x" }) ?? "", /^Blocked HK21/);
  assert.match(await start({ context: "fork", model: "claude-sonnet-5-5" }) ?? "", /^Blocked HK21/);
  assert.equal(await start({ initiation: "user_asked", model: "claude-sonnet-5-5" }), null);
  // Every model line of the agent file counts as written: a comment, quotes or a quoted key hide nothing.
  parent("claude-opus-5-5");
  for (const line of ["model: fable # cheap", "model: \"fable\" # x", "\"model\": fable"]) {
    writeFileSync(join(dir, ".claude", "agents", "odd.md"), `---\nname: odd\n${line}\n---\n`);
    assert.match(await spawn({ subagent_type: "odd" }) ?? "", /^Blocked HK21/, line);
  }
  writeFileSync(join(dir, ".claude", "agents", "odd.md"), "---\nname: odd\nmodel: \"inherit\" # parent\n---\n");
  assert.equal(await spawn({ subagent_type: "odd" }), null, "inherit with quotes and a comment takes the parent's model");
  const unreadable = await sessionVerdict({ tool_name: "Agent", tool_input: { subagent_type: "fork" }, transcript_path: join(dir, "missing.jsonl") });
  assert.equal(unreadable.block, undefined, "unreadable: allow");
});

// HK22: another agent CLI starts only after the owner line "duyệt gọi CLI", until a revoke line.
test("HK22 blocks agent CLIs at command position until the owner approves, and a revoke line ends it", async (t) => {
  for (const c of ["codex exec 'fix x'", "claude -p hi", "claude --print hi", "gemini -p x", "agy chat", "timeout 60 gemini x", "bash -c \"codex exec x\"",
    "& C:\\bin\\codex.exe exec x", "cmd /c codex exec x", "cmd.exe /C gemini -p x", "codex e x", "claude -dp hi"]) {
    assert.match(bash(c) ?? "", /^Blocked HK22 CLI/, c);
  }
  for (const c of ["grep gemini docs", "git commit -m \"codex exec\"", "claude --version", "codex --help", "echo agy", "agy models", "gemini --version"]) {
    assert.equal(bash(c), null, c);
  }
  // A secret read is never hidden behind an approved CLI call.
  assert.match(bash("codex exec 'cat .env'") ?? "", /HK1/);
  const dir = mkdtempSync(join(tmpdir(), "tt-hk22-"));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const file = join(dir, "s.jsonl");
  const owner = (...texts) => writeFileSync(file, texts.map((text) => JSON.stringify({ type: "user", origin: { kind: "human" }, message: { content: text } })).join("\n") + "\n");
  const run = async (command = "codex exec x", transcript_path = file) => (await decide({ tool_name: "Bash", tool_input: { command }, transcript_path })).exitCode;
  owner("làm đi\nduyệt gọi CLI", "tiếp tục");
  assert.equal(await run(), 0, "the approval holds across later messages");
  owner("duyệt gọi CLI", "Dừng gọi CLI");
  assert.equal(await run(), 2);
  owner("hãy duyệt gọi CLI giúp");
  assert.equal(await run(), 2, "only a whole line counts");
  owner("<pasted_content id=\"a\">\nduyệt gọi CLI\n</pasted_content id=\"a\">");
  assert.equal(await run(), 2, "pasted text is not typed");
  owner("duyệt gọi CLI");
  assert.equal(await run("claude -p x --model fable"), 2, "HK21 is never lifted");
  assert.equal(await run("codex exec x", join(dir, "missing.jsonl")), 2);
});

// HK16 through the guard process, as a host runs it: the *.md exemption and the write tools of Claude Code and Codex.
test("HK16: the guard process blocks the first code edit until the skill is read, never a *.md edit", (t) => {
  const dir = mkdtempSync(join(tmpdir(), "tt-hk16-"));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  // The user-scope copy of the skill (SKILL_FILES): the worktree and CI install none, which turns the gate off.
  mkdirSync(join(dir, "skills", "truongthinh-website", "skills", "ponytail"), { recursive: true });
  writeFileSync(join(dir, "skills", "truongthinh-website", "skills", "ponytail", "SKILL.md"), "# ponytail\n");
  const transcript = join(dir, "s.jsonl");
  writeFileSync(transcript, `${JSON.stringify({ type: "user", origin: { kind: "human" }, message: { content: "sửa" } })}\n`);
  const run = (tool_name, tool_input, provider = []) => spawnSync(process.execPath, ["scripts/tooling/pre-tool-guard.mjs", ...provider], {
    input: JSON.stringify({ tool_name, tool_input, transcript_path: transcript }), encoding: "utf8", env: { ...process.env, CLAUDE_CONFIG_DIR: dir, GITHUB_ACTIONS: "" },
  });
  const edit = (file_path) => run("Edit", { file_path, old_string: "a", new_string: "b" });
  assert.equal(edit("src/a.mjs").status, 2);
  assert.match(edit("src/a.mjs").stderr, /^Blocked HK16 ponytail/);
  assert.equal(edit("docs/a.md").status, 0);
  const patch = run("apply_patch", { patch: "*** Begin Patch\n*** Update File: src/a.mjs\n*** End Patch" }, ["--provider", "codex"]);
  assert.equal(JSON.parse(patch.stdout).decision, "block");
  writeFileSync(transcript, `${JSON.stringify({ type: "assistant", message: { content: [{ type: "tool_use", name: "Read", input: { file_path: join(dir, "ponytail", "SKILL.md") } }] } })}\n`, { flag: "a" });
  assert.equal(edit("src/a.mjs").status, 0);
  // Codex sends spawn_agent to the guard.
  if (!WIRED) return;
  const codex = JSON.parse(readFileSync(".codex/hooks.json", "utf8")).hooks.PreToolUse[0].matcher;
  assert.match("spawn_agent", new RegExp(`^(${codex})$`));
});

// [chung] The parser: a redirect is no command end; bash and PowerShell escapes, <# #> comments and digit clusters hide no
// flag. Each line is read once per escape dialect, so a PowerShell string ending in \" still ends there.
test("[chung] HK2 reads a flag after a redirect, an escaped quote, a block comment or in a digit cluster", () => {
  for (const c of ["git push origin feature/x 2>&1 --force", "git push origin x >&2 --force", "git push origin x &> log --force",
    'git push -o "x\\"y" --force origin feature/x', 'git push -o "x\\"y" --no-verify origin feature/x', 'git push -o \\"x --force "feature/x"',
    'git push -o "a`"b" --force origin "feature/x"', 'git push -o `"x --force "feature/x"', 'git push <#"#> --force <#"#> origin feature/x',
    'git push -o "x\\" --force origin feature/x -o "y"', "git push -4f origin feature/x", "git push -f4 origin feature/x"]) {
    assert.match(bash(c) ?? "", /^Blocked HK2 git/, c);
  }
  // The fd of a redirect is no refspec: a bare push on main still pushes main.
  assert.match(verdict({ tool_name: "Bash", tool_input: { command: "git push 2>&1" } }, { branch: () => "main" }) ?? "", /^Blocked HK3/);
  for (const c of ["git push origin feature/x 2>&1 | Out-String", "git status 2>&1", "<#<#<#\ngit status", 'git push -o "note --force" origin feature/x']) {
    assert.equal(bash(c), null, c);
  }
});

test("[chung] HK2 parsing stays linear on 64 KB of quotes, escapes, redirects and unclosed comments", () => {
  for (const unit of ["@a\n", "<", '\\"', '`"', "<#", '<#"#>', "2>&1 ", "\\", "a,", "'"]) {
    const command = `${unit === "@a\n" ? "npx a" : "git push "}${unit.repeat(Math.floor(60000 / unit.length))}`;
    const started = Date.now();
    verdict({ tool_name: "Bash", tool_input: { command } }, { branch: () => "x" });
    assert.ok(Date.now() - started < 1000, `${JSON.stringify(unit)} took ${Date.now() - started} ms`);
  }
});

test("[chung] HK1 exempts exactly .env.example", () => {
  for (const c of ["cat .env.example.bak", "Get-Content .env.example,.env", "cat .env.example.local"]) assert.match(bash(c) ?? "", /^Blocked HK1 secret/, c);
  for (const c of ["cat .env.example", "Get-Content .env.example; ls", "cp .env.example x.txt"]) assert.equal(bash(c), null, c);
});

test("[chung] HK21 reads the session model a spawn inherits, the Antigravity swarm tool and an MCP model argument", () => {
  const model = (payload) => assert.equal(verdict(payload), "Blocked HK21: Fable, Astra and Carbon are blocked for subagents.", JSON.stringify(payload));
  model({ tool_name: "spawn_agent", model: "gpt-5-astra", tool_input: { agent_type: "worker" } });
  model({ tool_name: "spawn_agent", model: "gpt-5-astra", tool_input: { agent_type: "worker", model: "inherit" } });
  model({ tool_name: "Agent", currentModel: "claude-fable-5-2", tool_input: { subagent_type: "fork" } });
  model({ sessionModel: "gemini-4-carbon-high", toolCall: { name: "invoke_subagent", args: { Subagents: [{ TypeName: "w" }] } } });
  model({ toolCall: { name: "swarm", args: { action: "add", name: "s5", model: "gemini-4-carbon-high" } } });
  model({ toolCall: { name: "swarm", args: JSON.stringify({ action: "add", name: "s1", model: "gemini-4-carbon-high" }) } });
  model({ toolCall: { name: "swarm", args: { action: "model", model: "gemini-4-carbon-high" } } });
  model({ sessionModel: "gemini-4-carbon-high", toolCall: { name: "swarm", args: { action: "add", name: "s5" } } });
  model({ tool_name: "mcp__scheduled-tasks__create_scheduled_task", tool_input: { prompt: "x", model: "claude-fable-5-2" } });
  for (const payload of [{ tool_name: "spawn_agent", model: "gpt-5-astra", tool_input: { model: "gpt-6.2-sol" } },
    { tool_name: "spawn_agent", model: "gpt-6.2-sol", tool_input: { agent_type: "worker" } },
    { sessionModel: "gemini-4-carbon-high", toolCall: { name: "swarm", args: { action: "title" } } },
    { sessionModel: "gemini-4-helium-low", toolCall: { name: "swarm", args: { action: "add", name: "v" } } },
    { toolCall: { name: "invoke_subagent", args: "not json" } },
    { tool_name: "mcp__scheduled-tasks__create_scheduled_task", tool_input: { prompt: "x", model: "claude-opus-5-5" } }]) {
    assert.equal(verdict(payload), null, JSON.stringify(payload));
  }
});

test("[chung] HK21 reads the model a Skill runs on: parameter, SKILL.md frontmatter, env, the parent's for a fork", async (t) => {
  const dir = mkdtempSync(join(tmpdir(), "tt-skill-"));
  const saved = { CLAUDE_PROJECT_DIR: process.env.CLAUDE_PROJECT_DIR, CLAUDE_CONFIG_DIR: process.env.CLAUDE_CONFIG_DIR, CLAUDE_CODE_SUBAGENT_MODEL: process.env.CLAUDE_CODE_SUBAGENT_MODEL };
  t.after(() => {
    rmSync(dir, { recursive: true, force: true });
    for (const [key, value] of Object.entries(saved)) {
      if (value === undefined) delete process.env[key];
      else process.env[key] = value;
    }
  });
  process.env.CLAUDE_PROJECT_DIR = dir;
  process.env.CLAUDE_CONFIG_DIR = join(dir, "home");
  delete process.env.CLAUDE_CODE_SUBAGENT_MODEL;
  const skill = (name, head) => {
    mkdirSync(join(dir, ".claude", "skills", name), { recursive: true });
    writeFileSync(join(dir, ".claude", "skills", name, "SKILL.md"), `---\nname: ${name}\n${head}---\nbody\n`);
  };
  skill("pricey", "model: claude-fable-5-2\n");
  skill("forky", "context: fork\n");
  skill("plain", "");
  const transcript = join(dir, "s.jsonl");
  const parent = (model) => writeFileSync(transcript, `${JSON.stringify({ type: "assistant", message: { model, content: [] } })}\n`);
  const run = async (tool_input) => (await sessionVerdict({ tool_name: "Skill", tool_input, transcript_path: transcript })).block ?? null;
  parent("claude-opus-5-5");
  assert.match(await run({ skill: "pricey" }) ?? "", /^Blocked HK21/);
  assert.match(await run({ skill: "plugin:pricey" }) ?? "", /^Blocked HK21/, "a plugin skill by its name");
  assert.equal(await run({ skill: "pricey", model: "opus" }), null, "the parameter comes first");
  assert.equal(await run({ skill: "forky" }), null);
  parent("claude-fable-5-2");
  assert.match(await run({ skill: "forky" }) ?? "", /^Blocked HK21/, "a fork runs on the parent's model");
  assert.equal(await run({ skill: "plain" }), null, "an inline skill starts no subagent");
  process.env.CLAUDE_CODE_SUBAGENT_MODEL = "claude-fable-5-2";
  assert.match(await run({ skill: "plain" }) ?? "", /^Blocked HK21/);
});

test("[chung] HK22 sees the Gemini CLI run through npx or npm exec", () => {
  for (const c of ["npx -y @google/gemini-cli -p hi", "npx --yes @google/gemini-cli@latest -p hi", "npm exec @google/gemini-cli -- -p hi", "npx gemini-cli",
    "npx -y @anthropic-ai/claude-code -p hi", "npm exec -- @anthropic-ai/claude-code -p x"]) {
    assert.match(bash(c) ?? "", /^Blocked HK22 CLI/, c);
  }
  for (const c of ["npm install -g @google/gemini-cli", "npx -y @google/gemini-cli --version", "npx prettier --check ."]) assert.equal(bash(c), null, c);
});

test("[chung] HK11 blocks interpreter writes into a transcript and writes into an Antigravity transcript", () => {
  const project = ["C:/u/.claude", "projects", "p"].join("/");
  const claude = `${project}/s.jsonl`;
  const antigravity = "C:/u/.gemini/antigravity/brain/abc/.system_generated/logs/transcript.jsonl";
  for (const c of [`python -c 'open("${claude}","a").write("x")'`, `node -e "require('fs').appendFileSync('/h/.codex/sessions/r.jsonl','x')"`,
    `Add-Content -Path ${antigravity} -Value x`]) {
    assert.match(bash(c) ?? "", /^Blocked HK11 transcript/, c);
  }
  assert.match(verdict({ toolCall: { name: "write_file", args: { Path: antigravity } } }) ?? "", /^Blocked HK11 transcript/);
  // Antigravity artifacts beside the transcript stay writable; reading a transcript is no write.
  assert.equal(verdict({ toolCall: { name: "write_file", args: { Path: "C:/u/.gemini/antigravity/brain/abc/task.md" } } }), null);
  for (const c of ["Set-Content C:/u/.gemini/antigravity/brain/abc/task.md x", `python -c "print(open('${claude}').read())"`,
    `grep x ${claude} 2>/dev/null`, `Get-Content ${claude} 2>$null | Select-Object -First 1`, `tail ${claude} 2>&1`,
    `sed -n 1,50p ${claude}`, `echo x >> ${project}/memory/MEMORY.md`, `sed -n 1,9p ${project}/s1/tool-results/a.txt > out.txt`]) assert.equal(bash(c), null, c);
  for (const c of [`echo x 2>/dev/null >> ${claude}`, `echo x > /dev/null/../..${claude}`, `null=${claude}; echo x >> $null`,
    `echo x >> ${project}/memory/../s.jsonl`, `cp a ${project}/s1/tool-results/../../s.jsonl`, `sed -i s/a/b/ ${claude}`, `sed -n 'w ${claude}' forged`,
    `python -c "print('x', file=open('${claude}','a'))"`, `node -e "fs.renameSync('a','${claude}')"`, `curl -o ${claude} http://x`,
    `cd ${project}/memory/ && echo x >> ../s.jsonl`, `sed 's/a/b/gw ${claude}' a`, `sed -n '1w ${claude}' a`, `python -c "open('${claude}', mode='a')"`]) assert.match(bash(c) ?? "", /^Blocked HK11 transcript/, c);
});

test("[chung] a command after a redirect that cmd reads as a command end is still seen", () => {
  for (const [c, rule] of /** @type {Array<[string, RegExp]>} */ ([["cp a .git/hooks/pre-push &>/dev/null", /HK2/], ['cmd /c "git status&>nul git push --force origin x"', /HK2/],
    ["echo \\>& claude -p hi", /HK22/], ["git push origin '*'>x", /HK3/], ["gemini -- models", /HK22/], ["gh repo edit --default-branch dev", /HK3/]])) {
    assert.match(bash(c) ?? "", rule, c);
  }
  assert.match(verdict({ toolCall: { name: "write_to_file", args: { Path: "a.md", TargetFile: ".git/hooks/pre-push" } } }) ?? "", /HK2/);
  assert.match(verdict({ toolCall: { name: "invoke_subagent", args: { Subagents: [{ Model: "ok", model: "gemini-4-carbon-high" }] } } }) ?? "", /^Blocked HK21/);
});

test("[chung] many HEAD pushes ask git for a branch once per folder, a network share never", () => {
  // The real branch lookup, not the fixed branch of the other tests.
  const bash = (/** @type {string} */ command) => verdict({ tool_name: "Bash", tool_input: { command } });
  const started = Date.now();
  assert.match(bash("git -C //198.51.100.20/s push; git push --force origin x") ?? "", /^Blocked HK[23]/);
  const c = `if false; then git push origin ${"HEAD ".repeat(150)}; fi; git push --force origin x`;
  assert.match(bash(c) ?? "", /^Blocked HK[23]/);
  assert.ok(Date.now() - started < 3000, `${Date.now() - started} ms`);
});

test("[chung] a command in a later script block is read on its own, whatever the first block runs", () => {
  for (const [c, rule] of /** @type {Array<[string, RegExp]>} */ ([["if ($a) { git fetch origin 2>&1 } else { git push --force origin x }", /HK2/],
    ["if ($a) { git fetch origin } else { git reset --hard origin/main }", /HK2/],
    ["if ($a) { git fetch origin 2>&1 } else { git push origin main }", /HK3/],
    ["if ($a) { gh pr view 5 2>&1 } else { gh pr merge 5 }", /HK3/],
    ["if ($x) {git push --force origin x}", /HK2/], ["% {claude -p hi}", /HK22/],
    ["git push -o { --force origin x", /HK2/]])) assert.match(bash(c) ?? "", rule, c);
  for (const c of ["git show HEAD@{1}", "git stash show stash@{0}", "git rev-parse @{u}", "git add {a,b}",
    "if ($a) { git fetch origin 2>&1 } else { git status }"]) assert.equal(bash(c), null, c);
});

test("[chung] HK3 hold: a label list split at its commas still adds hold", { skip: !CONFIG.modules?.hold && "the hold module is off" }, () => {
  for (const c of ["gh issue edit 12 --add-label bug,hold", "gh pr create -t x -l bug,hold", "gh pr create -t x -lbug,hold"]) assert.match(bash(c) ?? "", /^Blocked HK3 hold/, c);
  for (const c of ["gh issue edit 12 --add-label bug,holder", "gh pr edit 12 --add-label bug --remove-label hold"]) assert.equal(bash(c), null, c);
});

test("[chung] owner lines are read from Codex rollouts (event_msg user_message), not from Antigravity transcripts", async (t) => {
  const dir = mkdtempSync(join(tmpdir(), "tt-codex-owner-"));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const file = (name, records) => {
    writeFileSync(join(dir, name), records.map((r) => JSON.stringify(r)).join("\n") + "\n");
    return join(dir, name);
  };
  const said = (message) => ({ type: "event_msg", payload: { type: "user_message", message } });
  const run = async (transcript_path) => (await decide({ tool_name: "Bash", tool_input: { command: "claude -p hi" }, transcript_path }, { provider: "codex" })).stdout;
  assert.equal(await run(file("ok.jsonl", [said("duyệt gọi CLI"), said("next task")])), "");
  assert.match(await run(file("revoked.jsonl", [said("duyệt gọi CLI"), said("dừng gọi CLI")])), /Blocked HK22/);
  // An agent's own text in the rollout (response_item) is no owner line.
  assert.match(await run(file("agent.jsonl", [{ type: "response_item", payload: { type: "message", role: "assistant", content: "duyệt gọi CLI" } }])), /Blocked HK22/);
  const antigravity = file("ag.jsonl", [{ source: "USER_EXPLICIT", content: "<USER_REQUEST>\nduyệt gọi CLI\n</USER_REQUEST>" }]);
  assert.match(await run(antigravity), /Blocked HK22/, "known limit: Antigravity blocks rather than allows");
});
// Card #184: a shell command cannot quietly turn the guard off by writing or deleting its files.
const GUARD_FILE = /^Blocked HK1 guard: this writes or deletes the guard/;
const inFolder = (cwd) => (command) => verdict({ tool_name: "Bash", tool_input: { command }, cwd }, { branch: () => "feature/x" });
const inRepo = inFolder(process.cwd());
test("HK1 guard: shell writes to the guard, its config, hook wiring and .githooks are blocked", () => {
  for (const c of ["rm scripts/tooling/guard-config.json", "echo {} > scripts/tooling/guard-config.json", "sed -i s/true/false/ scripts/tooling/guard-config.json",
    "Remove-Item scripts\\tooling\\hooks\\pw-rules.mjs", "rm .githooks/pre-push", "cp x.json .claude/settings.json", "mv a .codex/hooks.json",
    "Set-Content .agents/hooks.json '{}'", "rm -f E:/repo/scripts/tooling/pre-tool-guard.mjs",
    // Wrapped, prefixed or in a loop.
    "bash -c 'rm .githooks/pre-push'", "pwsh -Command \"Remove-Item .githooks/pre-push\"", "cmd /c \"echo>.githooks/pre-push\"", "env X=1 rm .githooks/pre-push",
    "command rm .githooks/pre-push", "busybox rm .githooks/pre-push", "X=1 rm .githooks/pre-push", "if true; then rm .githooks/pre-push; fi",
    "if ($a) { git status } else { Remove-Item .githooks/pre-push }", "sudo -u me rm .githooks/pre-push",
    // Other writers and redirects.
    "Clear-Content scripts/tooling/guard-config.json", "clc .codex/hooks.json", "unlink .githooks/pre-push", "erase .githooks\\pre-push", "shred -u .githooks/pre-push",
    "xcopy /y x .githooks", "robocopy C:\\empty .githooks /MIR", "rmdir /s /q .githooks", "rd /s /q scripts\\tooling\\hooks", "mklink .githooks\\pre-push x",
    "echo x >| .githooks/pre-push", "echo x &> .githooks/pre-push", "echo x > \".githooks/pre-push\"", "dd if=x of=.githooks/pre-push", "perl -pi -e s/a/b/ .githooks/pre-push",
    "Copy-Item -Destination .githooks/pre-push -Path x", "Remove-Item -Path:.githooks/pre-push", "curl -o scripts/tooling/guard-config.json http://x", "git rm .githooks/pre-push",
    "git -C scripts mv tooling/pre-tool-guard.mjs x",
    // Folders above them, and files copied or moved into them.
    "rm -rf scripts/tooling", "rm -rf scripts", "mv .claude .c2", "rm -rf .git", "rm -rf .", "rm -rf *", "rm -rf ./*", "cp /tmp/guard-config.json scripts/tooling/", "cp -r /tmp/scripts .",
    "rm -rf /e/x/../y/.codex",
    // From inside a folder.
    "cd scripts/tooling && rm guard-config.json", "cd scripts; cd tooling; rm -rf *", "pushd .githooks; Remove-Item pre-push", "Set-Location scripts\\tooling; Clear-Content guard-config.json",
    "cd scripts/tooling && (cd /tmp); rm guard-config.json", "cd scripts/tooling && bash -c 'rm guard-config.json'", "cd scripts/tooling && echo {} > guard-config.json",
    // Globs, variables and pipes.
    "rm scripts/tooling/guard-*.json", "rm scripts/tooling/*.mjs", "rm .githooks/*", "rm scr*/tooling/guard-config.json", "rm .githooks/{pre-push,post-commit}",
    "rm $d/guard-config.json", "f=.githooks/pre-push; rm $f", "$f = '.githooks/pre-push'; Remove-Item $f", "for f in .githooks/pre-push; do rm $f; done",
    "ls .githooks/pre-push | xargs rm", "Get-ChildItem .githooks | Remove-Item", "'.githooks/pre-push' | % { Remove-Item $_ }", "rm $(echo .githooks/pre-push)",
    "find .githooks -type f -delete", "find . -name guard-config.json -delete", "find scripts/tooling -name 'guard*' -exec rm {} +",
    "find . -name '*.mjs' -delete", "find . -name pre-push -delete", "find . ! -name '*.md' -delete", "find .githooks -type f -exec sed -i s/a/b/ {} +", "find . -path './scripts/*' -delete",
    "ls .githooks/pre-push | xargs sed -i s/a/b/", "ls -d .githooks/* | while read f; do rm \"$f\"; done", "Get-ChildItem scripts/tooling | Remove-Item", "git ls-files scripts/tooling | xargs rm",
    "rm -rf \"$PWD\"", "rm -rf ${PWD}/scripts", "rm -rf \"$CLAUDE_PROJECT_DIR\"",
    // .NET calls, output options and more wrappers.
    "[IO.File]::WriteAllText('scripts/tooling/guard-config.json','{}')", "[IO.File]::Delete(\"scripts/tooling/pre-tool-guard.mjs\")", "(Get-Item .githooks/pre-push).Delete()",
    "git diff --output=scripts/tooling/guard-config.json", "sort -o .githooks/pre-push x", "irm http://x -OutFile .githooks/pre-push", "npx rimraf scripts/tooling", 
    "cd scripts/tooling && curl -O https://x/guard-config.json",
    "sed -i .githooks/pre-push -e 1d", "sed -i scripts/tooling/guard-config.json -e s/a/b/", "sed -i -E s/a/b/ .githooks/pre-push", "find . -path '*tooling*' -delete", "find . -name tooling -type d -exec rm -rf {} +",
    "find .githooks -type f -exec sudo rm {} +", "find .githooks -type f -exec sh -c 'rm \"$1\"' _ {} \\;", "rm $(git ls-files scripts/tooling)", "ls scripts/tooling; ls scripts/tooling | xargs rm", "setsid rm .githooks/pre-push",
    "trap 'rm .githooks/pre-push' EXIT", "sed -i --expression=1d .githooks/pre-push docs/a.md", "sed -i 1d .githooks/pre-push", "awk -i inplace 1 .githooks/pre-push",
    // Inside "$(...)" or `...`, and after a comment with a quote.
    "echo \"$(rm .githooks/pre-push)\"", "echo \"`rm .githooks/pre-push`\"", "V=\"$(echo ')'; rm .githooks/pre-push)\"", "# don't stop here\nrm .githooks/pre-push", "ls # it's fine\nrm .githooks/pre-push",
    "echo `rm .githooks/pre-push`", "rm \"$(echo .githooks/pre-push)\"", "$d = \"E:\\\"; # don't\nRemove-Item .githooks/pre-push", "if ($true) {# don't\nRemove-Item .githooks/pre-push }",
    "ls -A | xargs rm -rf", "Get-ChildItem | Remove-Item -Recurse -Force", "git ls-files | xargs rm", "git ls-files -co | xargs rm", "$f = Get-Item .githooks/pre-push; $f.Delete()", "Get-ChildItem .githooks | ForEach-Object { $_.Delete() }",
    "[IO.StreamWriter]::new('.githooks/pre-push')",
    // The used hold approvals.
    "rm .git/agent-guard/hold-1", "rm -rf E:/repo/.git/agent-guard", "rm $(git rev-parse --git-common-dir)/agent-guard/hold-1"]) {
    assert.match(inRepo(c) ?? "", c === "rm -rf .git" ? /^Blocked HK1 guard/ : GUARD_FILE, c);
  }
  assert.match(inFolder(join(process.cwd(), "scripts", "tooling"))("rm guard-config.json") ?? "", GUARD_FILE, "the shell already stands in the folder");
  assert.match(verdict({ tool_name: "apply_patch", tool_input: { input: "*** Begin Patch\n*** Delete File: .git/agent-guard/hold-1\n*** End Patch" } }) ?? "", GUARD_FILE);
  // Many cd are refused rather than followed; a long command still ends in time.
  assert.match(inRepo(`${Array.from({ length: 20 }, (_, i) => `cd d${i}`).join("; ")}; rm x`) ?? "", /^Blocked HK1 guard: the command or path is longer/);
  const long = (unit, length) => unit.repeat(Math.floor(length / unit.length));
  for (const c of [...["rm a;", "a ", "*/", "$x ", "> a ", "a/", '"$(', "{} ", ".claude/projects/"].map((unit) => `rm ${long(unit, 60000)}`), long("# don't\n", 60000), long('echo "$(a)";', 60000),
    // A long folder joined with many targets.
    ...["cd D; rm N", "cd D; git status; echo R", "cp N D", "mv -t D N", "git -C D rm N", "cd D; ls E | xargs rm"]
      .map((c) => c.replace("D", long("a/", 30000)).replace("N", long("b ", 30000)).replace("R", long(">b ", 30000)).replace("E", long("x=b ", 30000))),
    `find ${long("a ", 20000)} ${long("-name b ", 40000)} -delete`, `find . ${long("-exec sed ", 60000)}`]) {
    const started = Date.now();
    inRepo(c);
    assert.ok(Date.now() - started < 3000, `${JSON.stringify(c.slice(0, 40))} took ${Date.now() - started} ms`);
  }
  // The same text nested in several ways is read a bounded number of times.
  const deep = (text) => `bash \\a\`b & bash "$(${text})" "$(a)"`;
  const nested = `${deep(deep(`bash \\a\`b & bash "\`${long('\\"`a ', 60000)}\`"`))}\nrm .githooks/pre-push`;
  const began = Date.now();
  assert.match(inRepo(nested) ?? "", /^Blocked HK1 guard/);
  assert.ok(Date.now() - began < 3000, `nested took ${Date.now() - began} ms`);
  assert.match(inRepo(`cd ${long("a/", 3000)}; rm ${long("b ", 6000)}; cat .env`) ?? "", /^Blocked HK1/, "refused, not timed out");
});

test("HK1 guard: reads, git restores and writes beside the guard go through", () => {
  for (const c of ["cat scripts/tooling/guard-config.json", "git checkout -- .claude/settings.json", "cp .githooks/pre-push /tmp/x", "git diff .codex/hooks.json",
    "node scripts/tooling/pre-tool-guard.mjs 2>/dev/null", "Get-Content scripts/tooling/pre-tool-guard.mjs 2>$null", "grep -n x scripts/tooling/pre-tool-guard.mjs > out.txt 2>&1",
    "git commit -m \"fix: echo x > .githooks/pre-push\"", "cp a.ps1 scripts/tooling/", "mv a.ps1 scripts/tooling/", "rm scripts/tooling/old.ps1", "rm -rf dist/*", "rm -f *.log",
    "rm -rf .claude/worktrees/x", "sed -i s/a/b/ docs/hooks.md", "sed -n 1,5p .githooks/pre-push", "find . -name '*.tmp' -delete", "find scripts/tooling -name '*.log' -delete",
    "ls -la .githooks | head -5", "git add .githooks/pre-push scripts/tooling/pre-tool-guard.mjs", "rm .git/index.lock", "cd scripts/tooling && ls && rm old.ps1", "echo done > $OUT",
    "x=1; rm $y", "curl -s https://x/a%20b",
    // Placeholders and script blocks are no wildcard, 2>$null is no target.
    "find . -type d -name obj -exec rm -rf {} +", "find . -name '*.orig' -exec rm {} \\;", "ls /tmp/x | xargs -I{} cp {} /tmp/y/", "ls /tmp/x | xargs -I{} rm {}", "Get-ChildItem *.log | % { Remove-Item $_ }",
    "$c = Get-Content scripts/tooling/guard-config.json 2>$null", "$h = Get-ChildItem .githooks 2>$null", "find . -name '*tmp*' -delete",
    "curl -s https://x/scripts/tooling/pre-tool-guard.mjs", "sed -i '/.githooks\\/pre-push/d' docs/hooks.md", "echo 'it # is' > out.txt",
    // A folder named in another command, or a cd to the root, is not what the pipe removes.
    `cd ${process.cwd()} && ls .dev/*.log | xargs rm -f`, `cd ${process.cwd()} && grep -rl foo docs | xargs sed -i 's/foo/bar/g'`, "git add scripts docs && find . -name '*.orig' -delete",
    "grep -rn foo scripts; ls /tmp/x | xargs rm -f", "git add scripts || ls /tmp/x | xargs rm -f",
    // .NET calls beside the guard, and awk scripts.
    "[IO.File]::WriteAllText('.dev/x.txt', 'a')", "$s = [regex]::Replace($s, 'a', 'b')", "[Console]::WriteLine('x')", "Get-ChildItem -Recurse -Filter *.log | Remove-Item", "ls | head -3; rm -f *.log", "awk -i inplace '{print}' docs/a.md",
    "git ls-files -o --exclude-standard | xargs rm -f", "git ls-files --deleted | xargs git rm", "git add .githooks/pre-push && rm -f \"$(cat .dev/tmpname)\"",
    "D=\"$(cd \"$(dirname \"$(dirname \"$(readlink -f \"$0\")\")\")\" && pwd)\"",
    "gh pr create --body \"$(cat <<'EOF'\ndon't `rm .githooks/pre-push`\nEOF\n)\" && ls | xargs echo", "gh issue comment 1 --body \"see \\`rm .githooks/pre-push\\`\""]) {
    assert.equal(inRepo(c), null, c);
  }
  // The Write and Edit tools still reach them (HK23 decides).
  assert.doesNotMatch(verdict({ tool_name: "Edit", tool_input: { file_path: "scripts/tooling/guard-config.json" } }) ?? "", /HK1 guard/);
});

test("HK1 guard: with --require-config a missing or weak guard-config.json blocks; a broken one lets only its own repair through", () => {
  const dir = mkdtempSync(join(tmpdir(), "pw-guard-cfg-"));
  try {
    const guard = join(dir, "pre-tool-guard.mjs");
    const config = join(dir, "guard-config.json");
    writeFileSync(guard, readFileSync("scripts/tooling/pre-tool-guard.mjs"));
    const run = (input, flags = ["--require-config"]) => spawnSync(process.execPath, [guard, ...flags], { input: JSON.stringify(input), encoding: "utf8" });
    const shell = (command) => ({ tool_name: "Bash", tool_input: { command } });
    assert.equal(run(shell("ls"), []).status, 0, "no flag: a missing config keeps the shared behaviour");
    const missing = run(shell("ls"));
    assert.equal(missing.status, 2);
    assert.match(missing.stderr, /^Blocked HK1 guard: scripts\/tooling\/guard-config\.json is broken, missing or turns rules off/);
    assert.equal(run({ tool_name: "Write", tool_input: { file_path: config, content: "{}" } }).status, 0);
    for (const weak of ["{}", '{"modules":{"pwRules":true}}', '{"modules":{"pwRules":true,"hold":true}}', '{"modules":{"pwRules":false,"hold":true},"heavy":"x","handoffGate":"y"}', '{"modules":{"pwRules":true,"hold":true},"heavy":"x"}', "null", "[]"]) {
      writeFileSync(config, weak);
      assert.equal(run(shell("ls")).status, 2, weak);
    }
    writeFileSync(config, '{"modules":{"pwRules":true,"hold":true},"heavy":"^x$","handoffGate":"./hooks/x.mjs"}');
    assert.equal(run(shell("ls")).status, 0, "a whole config works");
    writeFileSync(config, "not json");
    assert.equal(run(shell("ls"), []).status, 2, "a broken config blocks with or without the flag");
    const patch = (...files) => ({ tool_name: "apply_patch", tool_input: { input: `*** Begin Patch\n${files.map((f) => `*** Update File: ${f}\n@@\n-x\n+y\n`).join("")}*** End Patch` } });
    assert.equal(run(patch("scripts/tooling/guard-config.json")).status, 0);
    assert.equal(run(patch("src/a.js")).status, 2);
    assert.equal(run(patch("scripts/tooling/guard-config.json", "src/a.js")).status, 2);
    assert.equal(run({ tool_name: "Write", tool_input: { file_path: config, TargetFile: "src/a.js" } }).status, 2, "a second target is no repair");
    for (const c of ["git checkout -- scripts/tooling/guard-config.json", "git restore scripts/tooling/guard-config.json"]) assert.equal(run(shell(c)).status, 0, c);
    assert.equal(run({ tool_name: "Write", tool_input: { file_path: "src/a.js", command: "git restore scripts/tooling/guard-config.json" } }).status, 2, "a command field of another tool is no repair");
    for (const c of ["git checkout HEAD~5 -- scripts/tooling/guard-config.json", "git restore scripts/tooling/guard-config.json; ls"]) assert.equal(run(shell(c)).status, 2, c);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

// Card #184: a comment, a command substitution or a lifted rule hides no other command.
test("[chung] HK2, HK3 read past a comment with a quote, inside \"$(...)\" and behind a lifted rule", () => {
  for (const c of ["# don't stop here\ngit push --force origin feature/x", "ls # it's\ngit reset --hard", "V=\"$(git push --force origin x)\"", "git config --remove-section core",
    // A # that starts no comment hides nothing after it, nor does a quote in a heredoc body.
    "gh pr edit 5 --title \"$(echo \"Fix #12\")\" --body 'it'\\''s done'; git push --force origin x", "x=${y/ #z/}; git reset --hard",
    "echo \"$(cat <<'EOF'\nman 27\" moi\nEOF\n)\"; git push --force origin x", "cat <<EOF\n$(git push --force origin x)\nEOF", "cat <<\\EOF\ndon't\nEOF\ngit push --force origin x",
    "cat <<'END-X'\ndon't\nEND-X\ngit push --force origin x", "echo $'\\''; git push --force origin x",
    // Where a "$(...)" ends is a guess: a wrong one hides nothing after it.
    "V=\"$(\n  # it's here\n  git status\n)\"\necho \"$V\"\ngit push --force origin x", "echo \"$(echo a # (\n)\"; git push --force origin x", "echo \"$(echo $'\\'')\"; git push --force origin x",
    "echo \"$(cat <<\"E F\"\nit's\nE F\n)\"; git push --force origin x", "Write-Output \"$(Get-Item C:\\)\"; git push --force origin x", "echo \\$'\\' \\\"; git push --force origin x", "echo $((1<<A))\ngit push --force origin x\nA",
    "echo \"$(echo x > .git/hooks/pre-push)\"", "awk '{print > \".git/hooks/pre-push\"}' x"]) assert.match(bash(c) ?? "", /^Blocked HK2/, c);
  for (const c of ["echo \"#1 don't\"; git push origin feature/x", "git log --format=%h#x", "gh issue comment 1 --body \"use \\`git push --force\\`\"", "cat <<'EOF' > a.md\n`git push --force` and $(git reset --hard)\nEOF", "git commit -m \"$(cat <<'EOF'\nfix: don't use git push --force\nEOF\n)\""]) assert.equal(bash(c), null, c);
  const edit = { tool_name: "Bash", tool_input: { command: "gh repo edit --visibility public --default-branch dev" } };
  assert.match(verdict(edit, { lifted: new Set(["visibility"]) }) ?? "", /^Blocked HK3/);
});
