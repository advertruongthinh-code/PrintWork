#!/usr/bin/env node
// HK15 (owner 2026-12-12): every skill load shows a line to the owner, written by this hook and not by the model.
// The line is hook `systemMessage`, which Claude Code shows to the user and does not send to the model.
// Events (docs/hooks.md HK15):
// - PostToolUse matcher Skill: the session called the Skill tool. Inside a subagent the line lands in the subagent's
//   own transcript only (trial 2026-12-12), so the parent gets its own line from the Agent case below.
// - PostToolUse matcher Agent|Task: a subagent finished; one line in the parent for the skills it preloaded through
//   its frontmatter `skills:` (no tool call) and the skills it called, read from its transcript.
// - UserPromptExpansion: the owner typed /skill.
// - MessageDisplay: the desktop app does not show a hook systemMessage (owner, focus mode, 2026-12-13), so every line of
//   the current prompt is also kept in .tmp/hooks/skills-<session>.json and added under the text of each assistant
//   message of that prompt (displayContent: what the user sees, not the transcript or the model). All lines of the
//   prompt go under each message, because focus mode shows only the last one.
// Each run writes one line to .tmp/hooks/skill-announce.log: time, session, event, names, what it printed.
// The hook never blocks: bad input, an unknown event or any error prints nothing and exits 0. Node built-ins and transcript.mjs only.
import { appendFileSync, mkdirSync, readdirSync, readFileSync, writeFileSync, writeSync } from 'node:fs';
import { homedir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { subagentFile } from './transcript.mjs';

export const MESSAGES = { loaded: 'Skill vừa nạp:' };

const clean = (v) => (typeof v === 'string' ? v.trim().replace(/^\//, '') : '');
// Names render as inline code, like command and file names elsewhere in replies (owner 2026-12-13).
const code = (name) => `\`${name}\``;
const unique = (list) => [...new Set(list.map(clean).filter(Boolean))];

// The names listed by a `skills:` frontmatter field: inline `[a, b]`, a comma list, or a YAML block list.
export function frontmatterSkills(text) {
  const head = String(text ?? '').replace(/^\uFEFF/, '').match(/^---\r?\n([\s\S]*?)\r?\n---/);
  if (!head) return [];
  const lines = head[1].split(/\r?\n/);
  const i = lines.findIndex((l) => /^skills\s*:/.test(l));
  if (i < 0) return [];
  const inline = lines[i].replace(/^skills\s*:\s*/, '').trim();
  let items = inline.replace(/^\[|\]$/g, '').split(',');
  if (!inline) {
    items = [];
    for (const line of lines.slice(i + 1)) {
      const item = line.match(/^\s*-\s+(.+)$/);
      if (!item) break;
      items.push(item[1]);
    }
  }
  return items.map((s) => s.trim().replace(/^['"]|['"]$/g, '')).filter(Boolean);
}

// The skills preloaded by the agent definition whose frontmatter `name` is agentType, project agents first.
export function preloadedSkills(agentType, dirs) {
  for (const dir of dirs) {
    let files;
    try { files = readdirSync(dir).filter((f) => f.endsWith('.md')); } catch { continue; }
    for (const file of files) {
      let text;
      try { text = readFileSync(join(dir, file), 'utf8'); } catch { continue; }
      const name = text.match(/^---\r?\n[\s\S]*?^name\s*:\s*['"]?([^'"\r\n]+?)['"]?\s*$/m)?.[1];
      if (name === agentType) return frontmatterSkills(text);
    }
  }
  return [];
}

// The Skill tool calls in a subagent transcript: <session transcript without .jsonl>/subagents/agent-<id>.jsonl.
export function calledSkills(transcriptPath, agentId) {
  const file = subagentFile(transcriptPath, agentId);
  if (!file) return [];
  let text;
  try { text = readFileSync(file, 'utf8'); } catch { return []; }
  const names = [];
  for (const line of text.split('\n')) {
    if (!line.includes('"Skill"')) continue;
    try {
      for (const part of JSON.parse(line)?.message?.content ?? []) {
        if (part?.type === 'tool_use' && part.name === 'Skill') names.push(part.input?.skill);
      }
    } catch { /* a torn line is skipped */ }
  }
  return names;
}

const agentDirs = (payload) => {
  const root = process.env.CLAUDE_PROJECT_DIR || payload?.cwd;
  return [root && join(root, '.claude', 'agents'), join(homedir(), '.claude', 'agents')].filter(Boolean);
};

// The line for one hook payload, or null when nothing loaded a skill.
export function announcement(payload, { dirs = agentDirs(payload) } = {}) {
  const event = payload?.hook_event_name;
  const tool = payload?.tool_name;
  let names = [];
  let who = clean(payload?.agent_type);
  if (event === 'PostToolUse' && tool === 'Skill') names = [payload?.tool_input?.skill];
  else if (event === 'PostToolUse' && (tool === 'Agent' || tool === 'Task')) {
    const result = payload?.tool_response ?? {};
    who = clean(result.agentType) || clean(payload?.tool_input?.subagent_type) || 'general-purpose';
    names = [...preloadedSkills(who, dirs), ...calledSkills(payload?.transcript_path, result.agentId)];
  } else if (event === 'UserPromptExpansion' && (payload?.expansion_type ?? 'slash_command') === 'slash_command') {
    names = [payload?.command_name];
  }
  names = unique(names);
  if (!names.length) return null;
  return `${MESSAGES.loaded} ${names.map(code).join(', ')}${who ? ` (subagent ${code(who)})` : ''}`;
}

// .tmp/hooks of the project; the session id only names a file when it is a plain id.
const stateDir = (payload) => join(process.env.CLAUDE_PROJECT_DIR || payload?.cwd || '.', '.tmp', 'hooks');
const sessionFile = (payload) => (/^[\w-]+$/.test(String(payload?.session_id ?? ''))
  ? join(stateDir(payload), `skills-${payload.session_id}.json`) : null);

// The lines kept for the payload's prompt: { prompt, lines }.
function readKept(payload) {
  try {
    const kept = JSON.parse(readFileSync(sessionFile(payload), 'utf8'));
    return kept.prompt === payload?.prompt_id && Array.isArray(kept.lines) ? kept : { prompt: payload?.prompt_id, lines: [] };
  } catch {
    return { prompt: payload?.prompt_id, lines: [] };
  }
}

// Keep a line for the rest of this prompt; the file holds one prompt only, so a new prompt starts it over.
export function keep(payload, line) {
  const file = sessionFile(payload);
  if (!file || !payload?.prompt_id) return;
  const kept = readKept(payload);
  if (kept.lines.includes(line)) return;
  mkdirSync(stateDir(payload), { recursive: true });
  writeFileSync(file, JSON.stringify({ prompt: payload.prompt_id, lines: [...kept.lines, line] }));
}

// The text shown for the last batch of a main-session assistant message: the batch, then every line of this prompt.
export function display(payload) {
  if (payload?.hook_event_name !== 'MessageDisplay' || payload.final !== true || payload.agent_id || !sessionFile(payload)) return null;
  const { lines } = readKept(payload);
  if (!lines.length) return null;
  const delta = String(payload.delta ?? '');
  return `${delta}${delta.endsWith('\n') ? '' : '\n'}\n${lines.join('\n')}\n`;
}

function log(payload, note) {
  try {
    mkdirSync(stateDir(payload), { recursive: true });
    appendFileSync(join(stateDir(payload), 'skill-announce.log'),
      `${new Date().toISOString()}\t${payload?.session_id ?? ''}\t${payload?.hook_event_name ?? ''}\t${note}\n`);
  } catch { /* logging never blocks */ }
}

async function main() {
  let raw = '';
  for await (const chunk of process.stdin) raw += chunk;
  const payload = JSON.parse(raw || 'null');
  if (payload?.hook_event_name === 'MessageDisplay') {
    const content = display(payload);
    if (!content) return;
    // One synchronous write before the exit, so the JSON is never cut; no output at all leaves the reply as it is.
    writeSync(1, JSON.stringify({ hookSpecificOutput: { hookEventName: 'MessageDisplay', displayContent: content } }));
    log(payload, `displayContent ${readKept(payload).lines.length} line(s)`);
    return;
  }
  const line = announcement(payload);
  if (line) {
    keep(payload, line);
    writeSync(1, JSON.stringify({ systemMessage: line }));
  }
  log(payload, line ? `systemMessage ${line}` : `nothing (${payload?.tool_name ?? payload?.command_name ?? ''})`);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  main().catch(() => {}).finally(() => process.exit(0));
}
