// HK16 (owner 2026-12-13 "luôn bật ponytail ultra"; since #1666 only for code): the ponytail ruleset at level ultra.
// - Claude Code, Codex: pre-tool-guard.mjs calls ponytailVerdict() before a write tool touches a file that is not *.md;
//   the call is refused until the agent's own transcript shows, after its last compaction, that it read ponytail/SKILL.md
//   (or called Skill ponytail). Nothing is put in context up front, so work that edits no code spends no tokens on it.
// - Antigravity: gated the same way when its payload names a transcript (transcriptPath, tool_calls records); setup.mjs
//   still writes the always-on rule rules/ponytail.md from
//   instructions() (setup/budget.mjs), cut to ultra the way upstream does (filterSkillBodyForMode in
//   dietrichgebert/ponytail hooks/ponytail-instructions.js).
// Fails open: no installed SKILL.md, no transcript, a transcript in a shape it does not know, or any error lets the write
// through. Shell commands that write files are not seen (docs/hooks.md HK16).
import { existsSync, readFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { hookMessage, mainCheckout, workRoot } from '../pre-tool-guard.mjs';
import { fromTail, ownerLineIn, ownTranscript, textOf } from './transcript.mjs';

export const MODE = 'ultra';
export const MESSAGES = {
  active: 'PONYTAIL MODE ACTIVE — level:',
  gate: 'Blocked HK16 ponytail: read the ponytail skill before the first code edit',
};
export const HEADER = `${MESSAGES.active} ${MODE}`;
const MODES = ['lite', 'full', 'ultra'];
// The skill in a checkout (Claude Code, then Antigravity and Codex), then in the home folder, then in the user-scope plugin
// of a cloud thread (setup.mjs --cloud). PrintWork (owner 2026-12-20): the gate reads the main checkout of the call's
// repository, never the worktree (skills are gitignored, so a worktree has none).
export const skillFiles = (root) => {
  const config = process.env.CLAUDE_CONFIG_DIR || join(homedir(), '.claude');
  return [join(root, '.agents', 'skills', 'ponytail', 'SKILL.md'), join(root, '.claude', 'skills', 'ponytail', 'SKILL.md'),
    join(config, 'skills', 'ponytail', 'SKILL.md'), join(homedir(), '.agents', 'skills', 'ponytail', 'SKILL.md'),
    join(config, 'skills', 'truongthinh-website', 'skills', 'ponytail', 'SKILL.md')];
};
export const SKILL_FILES = skillFiles(fileURLToPath(new URL('../../..', import.meta.url)));

// The skill body for one level: frontmatter dropped, and of the lines keyed by a level name (a `| **lite** |` table row,
// a `- lite: "..."` worked example) only the ones of that level kept. Every other line stays verbatim.
export function filterForMode(text, mode = MODE) {
  const keyed = (label) => {
    const name = label.trim().toLowerCase();
    return MODES.includes(name) ? name : null;
  };
  return String(text ?? '').replace(/^\uFEFF?---[\s\S]*?---\s*/, '').split(/\r?\n/).filter((line) => {
    const row = line.match(/^\|\s*\*\*(.+?)\*\*\s*\|/);
    if (row && keyed(row[1])) return keyed(row[1]) === mode;
    const example = line.match(/^-\s*([^:]+):\s*"/);
    if (example && keyed(example[1])) return keyed(example[1]) === mode;
    return true;
  }).join('\n').trim();
}

// Used only when no SKILL.md can be read: the core of the ruleset, so a fresh clone before setup.mjs still gets ultra.
export const FALLBACK = [
  'You are a lazy senior developer. The best code is the code never written. You solve the whole problem with the least new code.',
  'Before building, question the request: push back on any part the need does not justify.',
  'Take the first option that fully works: skip what nobody asked for, reuse what the codebase has, then the standard library, then an installed dependency, then the minimum new code.',
  'Never cut: validation at trust boundaries, error handling that prevents data loss, security, accessibility, anything the user asked for.',
  'End your reply with one or two lines: what you skipped or did not check, and any risk the user must know.',
].join('\n');

export function instructions(files = SKILL_FILES) {
  for (const file of files) {
    try {
      const body = filterForMode(readFileSync(file, 'utf8'));
      if (body) return `${HEADER}\n\n${body}`;
    } catch { /* the next copy, then the fallback */ }
  }
  return `${HEADER}\n\n${FALLBACK}`;
}

// The tool calls of one transcript record as [tool name, input]: Claude Code assistant tool_use blocks, Codex
// response_item *_call payloads (name '', input as text; shapes read from a real rollout, 2026-12-20).
// Antigravity: tool_calls of a model record (name '', arguments as JSON text).
const callsOf = (r) => (r?.type === 'assistant' && Array.isArray(r.message?.content)
  ? r.message.content.filter((b) => b?.type === 'tool_use').map((b) => [b.name, b.input])
  : r?.type === 'response_item' && /_call$/.test(String(r.payload?.type)) ? [['', r.payload.input ?? r.payload.arguments]]
    : Array.isArray(r?.tool_calls) ? r.tool_calls.map((c) => ['', JSON.stringify(c?.args ?? '')]) : []);
const SKILL_PATH = /ponytail[\\/]+SKILL\.md/i;
// Claude Code: Read of the skill file or Skill ponytail; Codex: any call naming the file (it reads skills through the shell).
const readsSkill = ([name, input]) => (name === 'Skill' ? /(^|:)ponytail$/.test(String(input?.skill ?? ''))
  : name === 'Read' ? SKILL_PATH.test(String(input?.file_path ?? '')) : name === '' && SKILL_PATH.test(String(input ?? '')));
// The owner typed /ponytail: the skill text came in with it.
const typedSkill = (r) => r?.type === 'user' && /<command-name>\/ponytail<\/command-name>/.test(textOf(r));
const compaction = (r) => r?.subtype === 'compact_boundary' || r?.type === 'compacted';
const KNOWN = new Set(['user', 'assistant', 'response_item', 'session_meta']);

// true: read since the last compaction; false or undefined: not read; null: no record of a known shape (allow).
export const skillRead = (file) => fromTail(file, (records) => {
  for (let i = records.length - 1; i >= 0; i--) {
    if (typedSkill(records[i]) || callsOf(records[i]).some(readsSkill)) return true;
    if (compaction(records[i])) return false;
  }
  return records.some((r) => KNOWN.has(r?.type) || typeof r?.source === 'string') ? undefined : null;
});

// The block for a code edit, or null. Owner lines come from the session transcript (a subagent's file holds none).
// Off on GitHub runners, where no agent edits.
export function ponytailVerdict(payload, files = skillFiles(mainCheckout(workRoot(payload)))) {
  if (process.env.GITHUB_ACTIONS === 'true') return null;
  const skill = files.find((f) => existsSync(f));
  const own = ownTranscript(payload);
  // A subagent whose own file is not found reads into a file this cannot see: allow rather than lock it out.
  if (!skill || !own || ((payload.agent_id || payload.agent_type) && own === payload.transcript_path)) return null;
  const read = skillRead(own);
  if (read || read === null) return null;
  if (ownerLineIn(payload.transcript_path, ['tắt ponytail', 'bật ponytail']) === 'tắt ponytail') return null;
  return hookMessage('HK16', MESSAGES.gate, `Read ${skill}, then edit again; *.md files need no read`);
}
