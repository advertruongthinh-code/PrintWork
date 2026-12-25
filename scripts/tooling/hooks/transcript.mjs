// Reading the session transcript (payload transcript_path, JSON lines) for HK11, HK16, HK21 and HK22, which depend on
// what the owner wrote ("dùng ultracode") or what the agent did. Transcripts run to tens of MB and a hook has
// 10 s, so only the tail is read: first 2 MB, then 16 MB when the tail holds no answer.
import { closeSync, existsSync, fstatSync, openSync, readSync } from 'node:fs';
import { basename, dirname, join } from 'node:path';

// shortcut: records older than the last 16 MB are never read, switch to a full backward scan if long sessions lose switches.
// An owner switch or skill read typed earlier than that is lost and must be repeated.
export const TAILS = [2 * 1024 * 1024, 16 * 1024 * 1024];

// The last `bytes` of the file as parsed records; a first line cut in half is dropped. Throws when the file is unreadable.
export function readTail(file, bytes) {
  const fd = openSync(file, 'r');
  try {
    const size = fstatSync(fd).size;
    const start = Math.max(0, size - bytes);
    const buffer = Buffer.alloc(size - start);
    readSync(fd, buffer, 0, buffer.length, start);
    const lines = buffer.toString('utf8').split('\n');
    if (start > 0) lines.shift();
    const records = [];
    for (const line of lines) {
      if (!line.trim()) continue;
      try { records.push(JSON.parse(line)); } catch { /* a line still being written */ }
    }
    return { records, whole: start === 0 };
  } finally {
    closeSync(fd);
  }
}

// Runs `pick(records)` on growing tails until it answers (not undefined) or the whole file or the last tail was read.
export function fromTail(file, pick) {
  for (const bytes of TAILS) {
    const { records, whole } = readTail(file, bytes);
    const answer = pick(records);
    if (answer !== undefined || whole) return answer;
  }
  return undefined;
}

export const textOf = (record) => {
  const content = record?.message?.content;
  if (typeof content === 'string') return content;
  return Array.isArray(content) ? content.filter((b) => b?.type === 'text').map((b) => b.text).join('\n') : '';
};
const isToolResult = (record) => Array.isArray(record?.message?.content) && record.message.content.some((b) => b?.type === 'tool_result');
// Harness text that arrives as a user record without an origin: notifications, reminders, CI events, local command output,
// and the summary a compaction writes (it quotes old owner messages, so it never counts).
const HARNESS_TEXT = /^\s*(<[\w-]+>|This session is being continued)/;

// A message the owner typed (design: TH-11; shapes read from transcripts 2026-12-06). The desktop app marks it
// origin.kind "human"; notifications, peers (SendMessage) and synthetic turns carry another origin. A record without an
// origin (CLI) counts only in a transcript that marks no origin at all (`marked`), and only when nothing marks it as
// harness text.
export function isOwnerMessage(record, marked = false) {
  if (record?.type !== 'user' || record.isMeta || record.isSidechain || isToolResult(record)) return false;
  if (record.origin) return record.origin.kind === 'human';
  if (marked || record.promptSource === 'system' || (record.turnOrigin && record.turnOrigin !== 'human')) return false;
  return !HARNESS_TEXT.test(textOf(record));
}
// A slash command the owner typed: his latest message, though it grants nothing.
const isTypedCommand = (record) => record?.type === 'user' && !record.isMeta && (!record.origin || record.origin.kind === 'human')
  && (!record.turnOrigin || record.turnOrigin === 'human') && /^\s*<command-name>/.test(textOf(record));
// Inside the owner's own record these are not his words: harness reminders, text he pasted, and what the app adds about an
// artifact or a page he has open (others may have written it).
const WRAP = /<(\/?)(system-reminder|pasted_content|artifact-view-context|browser_instruction|ide_\w+)\b([^>]{0,200})>?/g;
// One pass: only text outside every wrapper is his. A wrapper ends at a closing tag with its own name and id, so a tag inside
// a paste ends nothing; a closing tag too many means a paste closed early, and all text before it is dropped. An unclosed
// wrapper drops the rest.
const typedOnly = (text) => {
  let open = '';
  let depth = 0;
  let from = 0;
  let out = '';
  for (const m of text.matchAll(WRAP)) {
    const tag = `${m[2]} ${/\bid="([^"]*)"/.exec(m[3])?.[1] ?? ''}`;
    if (!m[1]) {
      if (!depth) {
        out += text.slice(from, m.index);
        open = tag;
      }
      if (tag === open) depth++;
    } else if (!depth) out = '';
    else if (tag !== open || --depth) continue;
    if (m[1]) from = m.index + m[0].length;
  }
  return depth ? out : out + text.slice(from);
};

// The text of the owner's latest message ('' for a typed slash command), or null when the records hold none.
export function latestOwnerMessage(records) {
  const marked = records.some((r) => r?.origin);
  for (let i = records.length - 1; i >= 0; i--) {
    if (isOwnerMessage(records[i], marked)) return typedOnly(textOf(records[i]));
    if (isTypedCommand(records[i])) return '';
  }
  return null;
}

// The owner's latest message in a transcript file; null when none is found. Throws when the file is unreadable.
export const ownerMessageIn = (file) => fromTail(file, (records) => latestOwnerMessage(records) ?? undefined) ?? null;

// The text of a message the owner typed, or null: a Claude Code owner record, or a Codex event_msg user_message (only
// typed input; shape read from a real rollout, 2026-12-20). Antigravity transcripts are not read (docs/hooks.md).
const ownerText = (record, marked) => (record?.type === 'event_msg' && record.payload?.type === 'user_message'
  ? (typeof record.payload.message === 'string' ? typedOnly(record.payload.message) : null)
  : isOwnerMessage(record, marked) ? typedOnly(textOf(record)) : null);
// Of `lines` (lowercase), the latest one the owner typed as a whole line (any case, spaces around ignored), or null: an
// owner switch that holds until he types another (HK16 "tắt ponytail", HK22 "duyệt gọi CLI"). Throws when unreadable.
export const ownerLineIn = (file, lines) => fromTail(file, (records) => {
  const marked = records.some((r) => r?.origin);
  for (let i = records.length - 1; i >= 0; i--) {
    const said = ownerText(records[i], marked);
    if (said === null) continue;
    const typed = said.split('\n').map((l) => l.trim().normalize('NFC').toLowerCase());
    const found = typed.filter((l) => lines.includes(l)).at(-1);
    if (found) return found;
  }
  return undefined;
}) ?? null;

// The transcript of the agent that makes the call: a subagent writes its own file next to the session's
// (<session transcript without .jsonl>/subagents/agent-<id>.jsonl); the session's when there is none.
export const subagentFile = (transcriptPath, agentId) => (transcriptPath && /^[\w-]+$/.test(String(agentId ?? ''))
  ? join(dirname(transcriptPath), basename(transcriptPath, '.jsonl'), 'subagents', `agent-${agentId}.jsonl`) : null);
export function ownTranscript(payload) {
  const own = subagentFile(payload?.transcript_path, payload?.agent_id);
  return own && existsSync(own) ? own : payload?.transcript_path;
}

// The model of the latest assistant turn ('' when none): what a fork or a subagent without a model inherits. Placeholder
// models (<synthetic>, written for an API error) are skipped.
export const latestModel = (file) => fromTail(file, (records) => {
  for (let i = records.length - 1; i >= 0; i--) {
    const model = records[i]?.type === 'assistant' ? records[i].message?.model : '';
    if (typeof model === 'string' && model && !model.startsWith('<')) return model;
  }
  return undefined;
}) ?? '';
