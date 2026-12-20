// HK23 for PrintWork (guard-config.json handoffGate): the first edit of a heavy-tier file waits for a handoff checkpoint
// of its branch, saved by scripts/tooling/handoff.ps1 under .dev/handoff of the main checkout (a linked worktree's notes
// live there too). Same contract as TruongThinh-Website's gateReason: a reason, or null to let the edit through.
import { execFileSync } from 'node:child_process';
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';

const git = (cwd, ...args) => execFileSync('git', args, { cwd, encoding: 'utf8', timeout: 3000, stdio: ['ignore', 'pipe', 'ignore'] }).trim();

export function gateReason(file, cwd, isHeavy) {
  const path = resolve(cwd, file);
  let top = dirname(path);
  while (!existsSync(join(top, '.git')) && dirname(top) !== top) top = dirname(top);
  const rel = path.slice(top.length + 1).replaceAll('\\', '/');
  // Only a checkout with handoff.ps1 has the gate; any other passes.
  if (!existsSync(join(top, '.git')) || !existsSync(join(top, 'scripts', 'tooling', 'handoff.ps1')) || !isHeavy(rel)) return null;
  // handoff.ps1 stores --abbrev-ref: the branch name, or HEAD when detached; symbolic-ref also names an unborn branch.
  let branch = 'HEAD';
  try { branch = git(top, 'symbolic-ref', '--short', '-q', 'HEAD'); } catch { /* detached */ }
  const notes = join(resolve(top, git(top, 'rev-parse', '--git-common-dir')), '..', '.dev', 'handoff');
  let tasks = [];
  try { tasks = readdirSync(notes); } catch { /* no notes yet */ }
  for (const task of tasks) {
    try {
      const checkpoint = JSON.parse(readFileSync(join(notes, task, 'checkpoint.json'), 'utf8').replace(/^\uFEFF/, ''));
      if (checkpoint?.workspace?.branch === branch) return null;
    } catch { /* not a checkpoint */ }
  }
  return `${rel} is heavy tier and branch ${branch} has no handoff note`;
}
