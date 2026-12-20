// PrintWork's own rules on top of the shared guard (guard-config.json modules.pwRules, docs/hooks.md PW1-PW5).
// pwVerdict() answers like the guard's verdict(): a block message or null. Shell rules read the guard's parsed words
// (commandArgs, gitParts, ghParts), not the raw text; Git errors let the call through, like the guard's other failures.
import { execFileSync } from 'node:child_process';
import { readFileSync, statSync } from 'node:fs';
import { resolve } from 'node:path';
import { argvCommand, baseName, commandArgs, ghParts, gitParts, gitTop, hookMessage, isGh, isGit, isRunner, text, toolCall, workRoot } from '../pre-tool-guard.mjs';

export const MESSAGES = {
  addCommit: 'Blocked PW1 commit: git add and git commit run as two commands',
  mixed: 'Blocked PW1 commit: tooling files and product files (client/, server/, crates/) go in separate commits',
  root: 'Blocked PW2 root: SSH as root, sudo and system package changes need the owner line "duyệt SSH root"',
  watch: 'Blocked PW3 watch: polling GitHub watchers are not used',
  issue: 'Blocked PW4 issue: gh issue create needs a body written beforehand with one "Tiến độ" checklist',
  serena: 'Blocked PW5 serena: replace_in_files edits one named file',
};
// PW2 owner lines, lowercase: the first grants until one of the others.
export const ROOT_LINES = ['duyệt ssh root', 'dừng ssh root', 'tắt ssh root', 'hủy ssh root', 'huỷ ssh root', 'không duyệt ssh root'];
const block = (key, advice) => hookMessage(/PW\d+/.exec(MESSAGES[key])[0], MESSAGES[key], advice);
const git = (cwd, ...args) => execFileSync('git', args, { cwd, encoding: 'utf8', timeout: 3000, stdio: ['ignore', 'pipe', 'ignore'] });
const lines = (out) => out.split('\n').map((l) => l.trim()).filter(Boolean);

// PW1: one git commit with tooling and product files (a merge commit is exempt), or add and commit in one command line.
const TOOLING = /^(\.agents|\.codex|\.claude|scripts\/tooling)\//;
const PRODUCT = /^(client|server|crates)\//;
function commitHit(all, cwd) {
  const gits = all.map((args) => (args.findIndex(isGit) === -1 ? null : gitParts(args, args.findIndex(isGit)))).filter(Boolean);
  const commit = gits.find((g) => g.sub === 'commit');
  if (!commit) return null;
  if (gits.some((g) => g.sub === 'add' || g.sub === 'stage')) return block('addCommit', 'Run git add, then git commit as its own command');
  const dir = resolve(cwd, commit.dir ?? '.');
  try {
    try { git(dir, 'rev-parse', '-q', '--verify', 'MERGE_HEAD'); return null; } catch { /* no merge in progress */ }
    // -a stages tracked changes: a cluster letter before one that takes a value (-am "x").
    const every = commit.rest.some((w) => w === '--all' || (/^-[A-Za-z]+$/.test(w) && w.slice(1).split(/[mFCctuS]/)[0].includes('a')));
    const files = lines(git(dir, '-c', 'core.quotePath=false', 'diff', '--cached', '--name-only'));
    if (every) files.push(...lines(git(dir, '-c', 'core.quotePath=false', 'diff', '--name-only')));
    return files.some((f) => TOOLING.test(f)) && files.some((f) => PRODUCT.test(f)) ? block('mixed', 'Stage and commit each side on its own') : null;
  } catch { return null; }
}

// PW2: ssh or scp as root (root@, -l root, -o User=root, a *-root alias), sudo, doas, su, and package changes with
// synopkg, apt, winget, choco, read at command position (after runners, VAR=x and options) and again in the command ssh
// runs. Words are compared one by one, so the cost stays linear.
const ELEVATE = new Set(['sudo', 'doas', 'su']);
const SSH_VALUE = new Set(['-b', '-c', '-D', '-E', '-e', '-F', '-I', '-i', '-J', '-L', '-l', '-m', '-O', '-o', '-p', '-Q', '-R', '-S', '-W', '-w']);
const PACKAGE_OPS = {
  synopkg: ['install', 'install_from_server', 'uninstall', 'upgrade', 'upgradeall'],
  apt: ['install', 'remove', 'purge', 'upgrade', 'dist-upgrade'],
  'apt-get': ['install', 'remove', 'purge', 'upgrade', 'dist-upgrade'],
  winget: ['install', 'add', 'uninstall', 'remove', 'upgrade', 'update'],
  choco: ['install', 'uninstall', 'upgrade'],
};
const isRootUser = (word, next) => {
  const w = word.toLowerCase();
  return (w === '-l' && next === 'root') || w === '-lroot' || ((w === '-o' || w === '-ouser') && /^(user[\s=]*)?root$/i.test(next ?? ''))
    || /^-ouser[\s=]*root$/.test(w);
};
export function rootHit(args) {
  for (let i = 0; i < args.length; i++) {
    const name = baseName(args[i]);
    if (ELEVATE.has(name)) return true;
    if (name === 'ssh' || name === 'scp') {
      let j = i + 1;
      for (; j < args.length && args[j].startsWith('-'); j += SSH_VALUE.has(args[j]) ? 2 : 1) if (isRootUser(args[j], args[j + 1])) return true;
      if (name === 'scp') return args.slice(j).some((w) => /^root@/i.test(w));
      const host = args[j] ?? '';
      if (/^root@/i.test(host) || /-root$/i.test(host)) return true;
      i = j;
      continue;
    }
    if (isRunner(args[i]) || /^(\w+=|-|\d)/.test(args[i])) continue;
    const ops = Object.hasOwn(PACKAGE_OPS, name) ? PACKAGE_OPS[name] : null;
    return Boolean(ops && args.slice(i + 1).some((w) => ops.includes(w)));
  }
  return false;
}

// PW3: gh run watch and gh pr checks --watch poll GitHub; gh event listen waits for one event instead.
function watchHit(all) {
  for (const args of all) {
    const at = args.findIndex(isGh);
    if (at === -1) continue;
    const { area, action, rest } = ghParts(args, at);
    if ((area === 'run' && action === 'watch') || (area === 'pr' && action === 'checks' && rest.some((w) => w === '--watch' || w === '-w'))) {
      return block('watch', 'Run gh event listen --resource <PR URL> --event <events> --timeout 30m once, then read gh pr checks or gh run view once');
    }
  }
  return null;
}

// PW4: the body of gh issue create (a --body-file written by an earlier command, or --body) has exactly one "Tiến độ"
// heading with every checkbox under it, and no separate technical heading or owner sign-off item.
const PROGRESS = /^#{2,3}[ \t]+tiến độ[ \t]*\r?$/im;
const TASK = /^[ \t]*[-*][ \t]+\[[ xX]\][ \t]+\S/m;
const OLD_FORMAT = /^#{2,3}[ \t]+việc kỹ thuật[ \t]*\r?$|^[ \t]*[-*][ \t]+\[[ xX]\][ \t]+owner nghiệm thu/im;
const WRITER = /(>|\b(set-content|add-content|out-file|tee|cp|mv|copy-item|move-item)\b)/i;
// A type:slice + level:1 issue also needs these sections (the Level 1 plan, as the ps1 guard asked).
const SLICE_SECTIONS = ['Tệp sẽ sửa', 'Rủi ro', 'Cách hoàn tác', 'Cách kiểm'];
export function bodyProblem(body, level1Slice = false) {
  const missing = level1Slice ? SLICE_SECTIONS.filter((s) => !new RegExp(`^#{2,3} ${s}`, 'm').test(body.normalize('NFC'))) : [];
  if (missing.length) return `a type:slice level:1 issue needs the sections ${missing.map((s) => `"## ${s}"`).join(', ')}`;
  const sections = body.normalize('NFC').split(PROGRESS);
  if (sections.length !== 2) return 'it needs exactly one "### Tiến độ" heading';
  const [inside, ...after] = sections[1].split(/^#{1,3}[ \t]/m);
  if (!TASK.test(inside) || TASK.test(sections[0]) || after.some((part) => TASK.test(part))) return 'every checkbox goes under "### Tiến độ"';
  if (OLD_FORMAT.test(body.normalize('NFC'))) return 'it uses one checklist, without a technical heading or an owner sign-off item';
  return '';
}
function issueHit(command, all, cwd) {
  const args = all.find((a) => a.findIndex(isGh) !== -1 && ['create', 'new'].includes(ghParts(a, a.findIndex(isGh)).action)
    && ghParts(a, a.findIndex(isGh)).area === 'issue');
  if (!args) return null;
  const { rest } = ghParts(args, args.findIndex(isGh));
  if (rest.some((w) => w === '--help' || w === '-h')) return null;
  const value = (...flags) => rest.find((w, i) => i > 0 && flags.includes(rest[i - 1]));
  const file = value('--body-file', '-F');
  let body = value('--body', '-b') ?? '';
  if (file) {
    const name = baseName(file);
    // The body file must exist before this command: a writer naming it in another piece of the line comes too late.
    if (command.split(/[;&|\n]/).some((piece) => !/\bgh(\.exe)?\b/i.test(piece) && piece.toLowerCase().includes(name) && WRITER.test(piece))) {
      return block('issue', 'Write the body file in a separate command first');
    }
    try { body = readFileSync(resolve(cwd, file), 'utf8').replace(/^\uFEFF/, ''); } catch {
      return block('issue', `Cannot read the body file ${file}; pass the path of a file that exists`);
    }
  }
  const labelled = `${command}\n${body}`;
  const problem = bodyProblem(body, /type:slice/i.test(labelled) && /level:1\b/i.test(labelled));
  return problem ? block('issue', `Follow .github/ISSUE_TEMPLATE: ${problem}`) : null;
}

// PW5: Serena replace_in_files on no file, or on a folder, edits files no other rule has seen.
function serenaHit(tool, input, payload) {
  if (tool !== 'mcp__serena__replace_in_files' || input.dry_run === true) return null;
  const rel = text(input.relative_path).trim();
  let folder = !rel || rel === '.';
  // Serena reads relative_path from its project, the repository the call runs in.
  const cwd = text(payload?.cwd);
  const root = cwd ? gitTop(cwd) || cwd : workRoot(payload);
  try { folder ||= statSync(resolve(root, rel)).isDirectory(); } catch { /* a file that does not exist yet */ }
  return folder ? block('serena', 'Name one file in relative_path, or set dry_run to true') : null;
}

export async function pwVerdict(payload) {
  const { tool, input } = toolCall(payload);
  const serena = serenaHit(tool, input, payload);
  if (serena) return serena;
  if (/^(apply_patch|ApplyPatch)$/.test(tool)) return null;
  const command = [input.command, input.CommandLine, input.cmd, input.chars]
    .map((v) => (Array.isArray(v) ? argvCommand(v) : text(v))).filter(Boolean).join('\n');
  if (!command) return null;
  const cwd = text(payload?.cwd) || process.cwd();
  const all = [...commandArgs(command)];
  const hit = commitHit(all, cwd) ?? watchHit(all) ?? issueHit(command, all, cwd);
  if (hit) return hit;
  // Last, so the owner's line hides no rule above.
  if (!all.some(rootHit)) return null;
  try {
    const { ownerLineIn } = await import('./transcript.mjs');
    if (payload?.transcript_path && ownerLineIn(payload.transcript_path, ROOT_LINES) === ROOT_LINES[0]) return null;
  } catch { /* keep the block */ }
  return block('root', 'Name the exact command in chat; run it after the owner types "duyệt SSH root" on its own line (valid until "dừng SSH root")');
}
