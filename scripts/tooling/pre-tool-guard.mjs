#!/usr/bin/env node
// Agent pre-tool guard (AGENTS.md SSoT, owner 2026-11-21): blocks reading secret files and history-destroying Git
// commands before the agent runs them. Best effort only: a script that opens a secret by itself is not seen here;
// the qa:docs secret checks are the gate. Reads the hook payload on stdin and answers in the caller's format:
// Claude Code (tool_name/tool_input: exit 2 with the reason on stderr), Codex (`--provider codex`: JSON block decision, as
// PrintWork's guard answers Codex) or Antigravity (toolCall.args: JSON decision).
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { appendFileSync, existsSync, mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

// Another repository tunes this shared guard in guard-config.json next to it; no file, an unreadable one or a missing key
// keeps the TruongThinh-Website behaviour. Keys: messages (a MESSAGES text by key, kept only when it names the same HK
// code), modules ({ HK20: false } turns the worktree block off, { hold: true } adds the hold label rule, { pwRules: true }
// loads hooks/pw-rules.mjs), heavy (the
// regex of heavy-tier paths for HK23), handoffGate (./hooks/<name>.mjs, whose gateReason HK23 asks) and handoffSave (the command
// HK23 advises).
export const CONFIG = (() => {
  let raw;
  // A repository whose hook wiring passes --require-config treats a missing file as broken (PrintWork, card #184).
  try { raw = readFileSync(new URL('./guard-config.json', import.meta.url), 'utf8'); } catch { return process.argv.includes('--require-config') ? { broken: true } : {}; }
  try {
    const value = JSON.parse(raw);
    // With the flag, a config that leaves out the repository's own rules counts as broken too.
    const whole = !process.argv.includes('--require-config') || (value?.modules?.pwRules === true && value.modules.hold === true && Boolean(value.heavy) && typeof value.heavy === 'string' && typeof value.handoffGate === 'string');
    if (value && typeof value === 'object' && !Array.isArray(value) && whole) return value;
  } catch { /* below */ }
  // A config that exists but does not parse would turn the repository's rules off unseen: verdict() blocks instead.
  return { broken: true };
})();
const enabled = (name, fallback) => (typeof CONFIG.modules?.[name] === 'boolean' ? CONFIG.modules[name] : fallback);

// Secret file names; scripts/docs/agents-rules.mjs reuses this for the tracked-file check and setup/backup.mjs for the
// files a backup leaves out. .credentials.json (Claude Code), oauth_creds.json (Gemini) and .git-credentials are secret
// wherever they sit; auth.json and hosts.yml only under their own parent folder (.codex/auth.json, gh/hosts.yml, and
// GitHub CLI/hosts.yml, where gh keeps its login on Windows), so src/worker/auth.mjs or a hosts.yml elsewhere stay
// readable. mcp-oauth* and the tool backup folder are secret with every path inside them (design 13, plan_notes 12
// R1-feas-10: in place before the backup of the tool cleanup), except the backup of 2026-11-29, made before this guard,
// that the owner still restores from.
// .netrc, _netrc, .pypirc and ~/.claude.json (with its .backup copies) hold registry or account tokens.
//
// Every regex here runs on agent-controlled text inside a 10 s hook, so each must stay linear: no two quantifiers that
// can match the same characters next to each other, no `[...]+$` on user text. Windows spellings (trailing dots and
// spaces, `.` segments, trailing separators, NTFS streams) are not chased with more regex: normalizePath() rewrites a
// path or command word to its plain spelling in one pass, and every rule runs on the raw and the normalized text.
export const BACKUP_PREFIX = 'TruongThinh-Website-backup-';
export const SECRET_FILE = /(^|[\\/])(\.env(?!\.example$)[^\\/]*|\.dev\.vars[^\\/]*|id_(rsa|ed25519|ecdsa)[^\\/]*|cf-token-admin|[^\\/]+\.(keytab|pem|key|p12|pfx|sqlite3?|db)|\.credentials\.json|oauth_creds\.json|\.git-credentials|[._]netrc|\.pypirc|\.claude\.json[^\\/:]*|\.codex[\\/]auth\.json|(gh|GitHub CLI)[\\/]hosts\.yml)$|(^|[\\/])(mcp-oauth[^\\/]*|TruongThinh-Website-backup-(?!20261129([\\/]|$))[^\\/]*)([\\/]|$)/i;
const SECRET_WORD = /(^|[\s"'=:\\/(])(\.env(?!\.example(?=$|[\s"';,|&)<>:\\/]))(\.[\w-]+)*|\.dev\.vars(\.[\w-]+)*|[\w.-]*\.(keytab|pem|p12|pfx)|id_(rsa|ed25519|ecdsa)\w*|cf-token-admin|\.credentials\.json|oauth_creds\.json|\.git-credentials|[._]netrc|\.pypirc|\.claude\.json(\.[\w-]+)*|\.codex[\\/]auth\.json|(gh|GitHub CLI)[\\/]hosts\.yml)(?=$|[\s"';,|&)<>:\\/])|(^|[\s"'=:\\/(])(mcp-oauth[\w.-]*|TruongThinh-Website-backup-(?!20261129(?=$|[\s"';,|&)<>\\/]))[\w.-]*)(?=$|[\s"';,|&)<>\\/:])/i;
// Windows reaches any file by other spellings that the names above cannot see: an NTFS stream (a ':' after the drive
// letter) or an 8.3 short name (CREDEN~1.JSO, CODEX~1). A path in either form is refused whatever it names; scripts
// that read a path list (setup/backup.mjs) refuse it too.
export const OTHER_SPELLING = /^[A-Za-z]:[^:]*:|^(?![A-Za-z]:)[^:]*:|(^|[\\/])[^\\/]*~\d/;
// In a command, a short name is a token with ~N before an extension of up to 3 characters or a path separator, or an
// uppercase name of up to 6 characters with ~N (ENV~1 is .env, GIT-CR~1 is .git-credentials). Git revisions stay
// allowed: HEAD~1 is excepted, branch names and commit ids are lowercase (main~1..main, abc~1:docs/x). A lowercase short
// name with no extension (env~1) is not caught (hooks.md HK1). The token class leaves out every character that can start a
// token, so the match is linear in the command length.
// A package range (react@~18.2) is not a short name: the ~ follows @.
const SHORT_NAME_WORD = /(^|[\s"'=:\\/(])(?:[^\s"'=:\\/(<>|]*(?<!@)~\d+(?:\.[A-Za-z0-9]{1,3}(?=$|[\s"';,|&)<>:\\/])|[\\/])|(?!HEAD~)[A-Z0-9_-]{1,6}~\d+(?=$|[\s"';,|&)<>:\\/]))/;
// The hook has 10 s (.claude/settings.json) and a timed-out hook lets the tool run, so a longer command plus paths is
// refused before anything else is read (hooks.md HK1).
export const MAX_INSPECTED = 65536;

// The plain spelling Windows opens for one path: separators as /, trailing dots and spaces cut from every segment, `.`
// and empty segments dropped, `..` folded into the segment before it (and dropped at the root of an absolute path). One
// pass with loops, no regex on the text.
export function plainPath(text) {
  const slashed = String(text).split('\\').join('/');
  const code = slashed.charCodeAt(0) | 32;
  const drive = slashed[1] === ':' && code >= 97 && code <= 122 ? slashed.slice(0, 2) : '';
  const rest = slashed.slice(drive.length);
  const absolute = Boolean(drive) || rest.startsWith('/');
  const segments = [];
  for (const part of rest.split('/')) {
    let end = part.length;
    if (part !== '..') while (end > 0 && (part[end - 1] === '.' || part[end - 1] === ' ')) end--;
    if (end === 0) continue;
    if (part !== '..') segments.push(part.slice(0, end));
    else if (segments.length && segments[segments.length - 1] !== '..' && !HOME_MARK.has(segments[segments.length - 1])) segments.pop();
    else if (!absolute || segments.length) segments.push('..');
  }
  return drive + (rest.startsWith('/') ? '/' : '') + segments.join('/');
}
// A `..` never folds a home marker away: ~/.. stays visible to the search-root check.
const HOME_MARK = new Set(['~', '$HOME', '%USERPROFILE%', '$env:USERPROFILE', '${env:USERPROFILE}']);

// A path or command word may hold more than one path around ':' (PowerShell -Path:x, $env:USERPROFILE\x, \\.\C:\x, an
// NTFS stream name::$DATA). Every ':'-separated piece is read as its own path; a drive letter stays with the piece after
// it. Returns the plain spellings, empty ones dropped.
const DRIVE_END = /(^|[\\/])[A-Za-z]$/;
export function plainPieces(text) {
  const parts = String(text).split(':');
  const pieces = [];
  for (let i = 0; i < parts.length; i++) {
    const next = parts[i + 1];
    if (next !== undefined && (next[0] === '\\' || next[0] === '/') && DRIVE_END.test(parts[i])) {
      pieces.push(`${parts[i]}:${next}`);
      i++;
    } else {
      pieces.push(parts[i]);
    }
  }
  return pieces.map(plainPath).filter(Boolean);
}

// The body of a heredoc whose `<<` starts at i: { start, end, after } (start: after the opening line, end: the newline
// before the closing line, after: past the closing line), or null.
const HEREDOC = /<<-?[ \t]*(\\|['"]?)([\w.-]+)\1?(?!\)\))[^\n]*\n/y;
export function heredocAt(text, i) {
  if (text[i] !== '<' || text[i + 1] !== '<' || text[i - 1] === '<' || text[i + 2] === '<') return null;
  HEREDOC.lastIndex = i;
  const h = HEREDOC.exec(text);
  if (!h) return null;
  // Same rule as closeKey(): spaces or tabs around the delimiter, a carriage return at the end.
  const close = new RegExp(`\n[ \t]*${h[2]}[ \t]*\r?(?=\n|$)`, 'g');
  close.lastIndex = i + h[0].length - 1;
  const t = close.exec(text);
  return t ? { start: i + h[0].length, end: t.index, after: t.index + t[0].length } : null;
}

// Commands that run the text handed to them: a quoted word after one of these is read as a command line of its own.
const RUNNERS = new Set(['bash', 'sh', 'zsh', 'dash', 'ksh', 'fish', 'pwsh', 'powershell', 'cmd', 'ssh', 'eval', 'sudo', 'doas', 'su', 'env',
  'xargs', 'wsl', 'busybox', 'nohup', 'exec', 'command', 'nice', 'timeout', 'time', 'watch', 'start', 'runas', 'iex', 'invoke-expression', 'source',
  'setsid', 'stdbuf', 'winpty', 'builtin', 'trap']);
export const baseName = (word) => String(word).split(/[\\/]/).pop().toLowerCase().replace(/\.exe$/, '');
export const isRunner = (word) => RUNNERS.has(baseName(word));
// A runner anywhere in the command line: a heredoc body is then read as commands, wherever the pipe or the sourcing sits
// (cat <<EOF | bash, ( cat <<EOF ... ) | sh, source /dev/stdin <<EOF, . /dev/stdin <<EOF).
const hasRunner = (command) => command.split(/[\s|;&(){}]+/).some(isRunner) || /(^|[\n;&|({][ \t]*)\.[ \t]/.test(command);

// A line as a heredoc closer: without a carriage return at the end and without spaces or tabs around (heredocAt's rule).
function closeKey(line) {
  let end = line.endsWith('\r') ? line.length - 1 : line.length;
  let start = 0;
  while (start < end && (line[start] === ' ' || line[start] === '\t')) start++;
  while (end > start && (line[end - 1] === ' ' || line[end - 1] === '\t')) end--;
  return line.slice(start, end);
}

// Every heredoc of a command line in one pass (security confirm-review of 6995cd86: a search per heredoc grew with the
// square of the length and let a long command outlast the hook's 10 s): closing lines come from an index of the lines,
// and one heredoc per opening line is read (bash stacks more; their bodies are then read as commands). Quotes are not
// known here, so commandSegments only uses the spans it meets outside quotes. Map(index of << -> { start, end, after, live }), live when
// the shell runs a $( ) in the body (an unquoted delimiter).
function heredocSpans(command) {
  const closers = new Map();
  for (let nl = command.indexOf('\n'); nl !== -1; nl = command.indexOf('\n', nl + 1)) {
    const next = command.indexOf('\n', nl + 1);
    const key = closeKey(command.slice(nl + 1, next === -1 ? command.length : next));
    if (!closers.has(key)) closers.set(key, []);
    closers.get(key).push(nl);
  }
  // The first newline index in an ascending list that is at least `min`.
  const firstFrom = (list, min) => {
    let lo = 0;
    let hi = list.length;
    while (lo < hi) {
      const mid = (lo + hi) >> 1;
      if (list[mid] < min) lo = mid + 1;
      else hi = mid;
    }
    return list[lo];
  };
  const spans = new Map();
  let from = 0;
  let i = command.indexOf('<<');
  while (i !== -1) {
    if (command[i - 1] === '<' || command[i + 2] === '<') {
      i = command.indexOf('<<', i + 1);
      continue;
    }
    const eol = command.indexOf('\n', i);
    if (eol === -1) break;
    HEREDOC.lastIndex = i;
    const h = HEREDOC.exec(command);
    const start = h ? i + h[0].length : -1;
    const nl = h ? firstFrom(closers.get(h[2]) ?? [], start - 1) : undefined;
    if (nl !== undefined) {
      const next = command.indexOf('\n', nl + 1);
      const after = next === -1 ? command.length : next;
      spans.set(i, { start, end: nl, after, live: !h[1] });
      from = after;
    }
    i = command.indexOf('<<', Math.max(eol + 1, from));
  }
  return spans;
}

// The shell commands of a command line, each as its words: quotes kept together and removed, a line continuation (\ or
// ` before a line end) joined, a command ending at a line end, ;, &, |, ( or ). A heredoc body is text, not commands,
// unless a shell runner takes it. `=` splits an option from its value (--force-with-lease=x) but not key=value
// (-c user.email=x). One pass, no regex on the text.
const COMMAND_END = new Set(['\n', ';', '|', '&', '(', ')']);
const WORD_BREAK = new Set([' ', '\t', '\r', '<', '>', ',', '=', '`']);
// Heredoc bodies the parser meets are skipped as text; then the runner check runs once on the command without those
// bodies, and a runner anywhere (cat <<EOF | bash, ( ... ) | sh, source) means a second parse that reads every body. A
// runner word inside a body (a commit message saying "time") does not count. Two passes at most, both linear.
// The host shell is not known, so the line is read once per escape dialect it may use and every reading counts: none
// (cmd), bash (\ escapes, also inside double quotes) and PowerShell (` escapes, <# #> comments). With a # in it, the last two
// read it twice: a line ends at a # comment, so a quote in one (# don't) hides no command, and it does not, so a # that is
// none ("$(echo "Fix #12")") hides none either. With a "$( )", `...` or $' in it, each of these is read twice as well: `whole`
// takes the inside as one piece, and the other reading holds when the end of that piece was guessed wrong. Identical segments are kept once, so a line with no \, ` or # is read once.
// `to` of a segment holds the files its redirects write; `feeds` is set when its output goes on (a pipe, the end of a $( )).
/** @typedef {string[] & { to?: string[], feeds?: boolean }} Words */
/** @returns {Words[] & { subs?: Set<string>, readings?: number }} `subs`: the commands inside a quoted "$(...)" or `...` */
function commandSegments(command) {
  const hash = command.includes('#');
  const nested = command.includes("$'") || (command.includes('"') && (command.includes('$(') || command.includes('`')));
  const readings = ['', '\\', '`'].filter((e) => !e || hash || command.includes(e) || (e === '\\' && /[<>]&|&>|`/.test(command)))
    .flatMap((e) => (e && hash ? [[e, false], [e, true]] : [[e, false]]))
    .flatMap(([e, comments]) => (nested ? [true, false] : [false]).map((whole) => dialectSegments(command, e, comments, whole)));
  const seen = new Set();
  /** @type {Words[] & { subs?: Set<string>, readings?: number }} */
  const segments = readings.length === 1 ? readings[0].segments : readings.flatMap((r) => r.segments).filter((words) => {
    const key = [...words, '>', ...(words.to ?? []), String(words.feeds)].join('\0');
    return !seen.has(key) && seen.add(key);
  });
  segments.subs = new Set(readings.flatMap((r) => r.subs));
  segments.readings = readings.length;
  return segments;
}
function dialectSegments(command, escape, comments, whole) {
  const first = parseSegments(command, true, escape, comments, whole);
  if (!first.skipped.length) return first;
  let outside = '';
  let from = 0;
  for (const body of first.skipped) {
    outside += command.slice(from, body.start);
    from = body.after;
  }
  return hasRunner(outside + command.slice(from)) ? parseSegments(command, false, escape, comments, whole) : first;
}
// Whether an odd number of \ stands before a character.
function isEscaped(command, at) {
  let i = at;
  while (command[i - 1] === '\\') i--;
  return (at - i) % 2 === 1;
}
// The index of the ) that closes a $( whose text starts at `at`, past quotes, inner parentheses and heredoc bodies; the end
// of the command when there is none.
function substitutionEnd(command, at, heredoc) {
  let depth = 1;
  let quote = '';
  for (let i = at; i < command.length; i++) {
    const ch = command[i];
    if (ch === '\\' && quote !== "'") i++;
    else if (quote) quote = ch === quote ? '' : quote;
    else if (ch === '"' || ch === "'") quote = ch;
    else if (ch === '<' && heredoc(i)) i = heredoc(i).after - 1;
    else if (ch === '(') depth++;
    else if (ch === ')' && --depth === 0) return i;
  }
  return command.length;
}
// The command substitution that starts at i ($( or `): { text, end }, end being the index of its last character.
function substitutionAt(command, i, heredoc) {
  const start = i + (command[i] === '$' ? 2 : 1);
  const close = command[i] === '$' ? substitutionEnd(command, start, heredoc) : command.indexOf('`', start);
  const end = close === -1 ? command.length : close;
  return { text: command.slice(start, end), end };
}
const startsSubstitution = (command, i) => command[i] === '`' || (command[i] === '$' && command[i + 1] === '(');
function parseSegments(command, skipBodies, escape, comments, whole) {
  /** @type {Words[]} */
  const segments = [];
  const skipped = [];
  const subs = [];
  /** @type {Words} */
  let words = [];
  // Set by a > outside quotes: the next word is the file it writes.
  let redirect = false;
  let word = '';
  let quote = '';
  let skip = null;
  /** @type {Map<number, { start: number, end: number, after: number }> | null} */
  let heredocs = null;
  // Whether part of the word was quoted or escaped.
  let literal = false;
  // Whether the word starts with -, kept aside: asking the growing string itself on every character is quadratic.
  let option = false;
  const add = (ch) => {
    if (!word) option = ch[0] === '-';
    word += ch;
  };
  const endWord = () => {
    if (word) words.push(word);
    if (word && redirect) {
      (words.to ??= []).push(word);
      redirect = false;
    }
    word = '';
    literal = false;
  };
  // A script block ({ ... } else { ... }) holds commands of its own: the segment is read whole and once per block.
  const endSegment = () => {
    if (words.length) segments.push(words);
    const pieces = words.flatMap((w) => w.split(/^(\{)|(\})$/).filter(Boolean));
    if (pieces.includes('{') || pieces.includes('}')) {
      let part = [];
      for (const w of [...pieces, '}']) {
        if (w !== '{' && w !== '}') part.push(w);
        else if (part.length) {
          segments.push(part);
          part = [];
        }
      }
    }
    words = [];
  };
  // Set once a <# found no #> after it, so the search runs at most once past the last closer (linear).
  let unclosed = false;
  // Inside $'...', where \ escapes a quote.
  let ansi = false;
  const heredocAtIndex = (i) => (heredocs ??= heredocSpans(command)).get(i);
  for (let i = 0; i < command.length; i++) {
    if (skip && i === skip.start) {
      for (let at = i; skip.live && at < skip.end; at++) if (startsSubstitution(command, at) && !isEscaped(command, at)) {
        const sub = substitutionAt(command.slice(0, skip.end), at, () => undefined);
        subs.push(sub.text);
        at = sub.end;
      }
      i = skip.after - 1;
      skip = null;
      continue;
    }
    const ch = command[i];
    if (escape === '`' && !quote && !unclosed && ch === '<' && command[i + 1] === '#') {
      const end = command.indexOf('#>', i + 2);
      if (end !== -1) {
        endWord();
        i = end + 1;
        continue;
      }
      // An unclosed comment stays text: its words are read, which only blocks more.
      unclosed = true;
    }
    if (comments && ch === '#' && !quote && /[\s;&|(){},"'`]/.test(command[i - 1] ?? ' ')) {
      endWord();
      const end = command.indexOf('\n', i);
      if (end === -1) break;
      i = end - 1;
      continue;
    }
    // Read as a command of its own, and kept whole in the word: its quotes are not the ones around it.
    if (whole && quote === '"' && startsSubstitution(command, i) && (escape === '`' ? ch === '$' && command[i - 1] !== '`' : !isEscaped(command, i))) {
      const sub = substitutionAt(command, i, heredocAtIndex);
      subs.push(sub.text);
      add(command.slice(i, sub.end + 1));
      i = sub.end;
      continue;
    }
    if (quote) {
      if (escape && ch === escape && quote === '"' && (command[i + 1] === '"' || command[i + 1] === escape)) add(command[++i]);
      else if (ansi && ch === '\\' && i + 1 < command.length) add(command[++i]);
      else if (ch === quote) quote = '';
      else add(ch);
    } else if ((ch === '\\' || ch === '`') && (command[i + 1] === '\n' || (command[i + 1] === '\r' && command[i + 2] === '\n'))) {
      endWord();
      i += command[i + 1] === '\r' ? 2 : 1;
    } else if (escape && ch === escape && i + 1 < command.length) {
      add(command[++i]);
      literal = true;
    } else if (ch === '"' || ch === "'") {
      quote = ch;
      ansi = whole && ch === "'" && escape === '\\' && command[i - 1] === '$';
      literal = true;
    } else if (escape && ch === '&' && (command[i - 1] === '>' || command[i - 1] === '<' || command[i + 1] === '>')) {
      // A redirect, not a command end, for bash and PowerShell; cmd may end the command there, so the plain reading does: 2>&1, >&2, <&0 (the fd after it is dropped), &> and &>>.
      endWord();
      if (command[i + 1] !== '>') while (/[\d-]/.test(command[i + 1] ?? '')) {
        i++;
        redirect = false;
      }
    } else if (COMMAND_END.has(ch) || (ch === '`' && escape === '\\')) {
      endWord();
      if (ch === ')' || ch === '`' || (ch === '|' && command[i + 1] !== '|' && command[i - 1] !== '|')) words.feeds = true;
      endSegment();
    } else if (ch === '=' && !option) {
      add(ch);
    } else if (WORD_BREAK.has(ch)) {
      // The fd number of a redirect (2>x, 2>&1, *>&1 in PowerShell) is no argument: a push must not read it as a refspec.
      if ((ch === '>' || ch === '<') && !literal && ((escape && word === '*') || /^\d+$/.test(word))) word = '';
      endWord();
      if (ch === '>') redirect = true;
      if (ch === '<' && !skip && skipBodies) {
        const body = heredocAtIndex(i);
        if (body) {
          skip = body;
          skipped.push(body);
        }
      }
    } else {
      add(ch);
    }
  }
  endWord();
  endSegment();
  return { segments, skipped, subs };
}
const commandWords = (command) => {
  const segments = commandSegments(command);
  return [...segments, ...[...segments.subs].flatMap((inner) => commandSegments(inner))].flat();
};
// The command again with every word in its plain spellings, quoted when one holds a space.
const normalizeCommand = (command) => commandWords(command).flatMap(plainPieces)
  .map((word) => (/\s/.test(word) ? `"${word}"` : word)).join(' ');

// A Grep or Glob search rooted at a home folder, its credential folders, a drive or system root reads files Read refuses.
// A home marker followed by .. (the folder above home) counts too.
const CREDENTIAL_ROOT = /^(?:(?:~|\$HOME|\$env:USERPROFILE|\$\{env:USERPROFILE\}|%USERPROFILE%|[a-z]:\/Users\/[^/]+|\/home\/[^/]+|\/Users\/[^/]+|\/root)(?:\/(?:\.claude|\.codex|\.gemini|\.ssh|\.aws|\.azure|\.docker|\.kube|\.gnupg|\.config|\.config\/gh|AppData|AppData\/Roaming|AppData\/Roaming\/GitHub CLI)|\/\.\.(?:\/.*)?)?|%APPDATA%(?:\/GitHub CLI)?|[a-z]:\/?|\/|[a-z]:\/Users|\/home|\/Users)$/i;
const SEARCH_TOOLS = /^(Grep|Glob|grep_search|find_by_name)$/;
// A search root as the folder it names: folded through .., and resolved against the working folder when relative.
const ROOTED = /^(?:[a-z]:|\/|~|\$|%)/i;
function searchRoot(text, cwd) {
  const plain = plainPath(text);
  return ROOTED.test(plain) || !cwd ? plain : plainPath(`${cwd}/${plain}`);
}
// The folder a Glob pattern starts from: its segments before the first one with a wildcard, or the drive or file system
// root when the pattern starts there with a wildcard (/**, C:*).
function globRoot(pattern) {
  const plain = plainPath(pattern);
  const segments = plain.split('/');
  const wild = segments.findIndex((segment) => /[*?[{]/.test(segment));
  return (wild === -1 ? segments : segments.slice(0, wild)).join('/') || plain.match(/^(?:[a-z]:)?\/?/i)[0];
}
// Every block or reminder of a hook starts with its code and ends with its row in docs/hooks.md. Defined
// here because this file must run without the modules of ./hooks/.
export const hookMessage = (code, prefix, advice) => `${prefix}${advice ? `. ${advice}` : ''} (docs/hooks.md#${code}).`;
const ASK = 'Ask the owner if this is really needed';
const GUARD_ADVICE = 'Edit a guard file with the Write or Edit tool, and name what a command writes by its plain path';
// The fixed start of every block of this file (tests/tooling/hooks-doc.test.mjs holds each to a row of hooks.md).
export const MESSAGES = {
  handoff: 'Blocked HK23 handoff: save a handoff note before the first edit of a heavy-tier file',
  long: 'Blocked HK1 guard: the command or path is longer than the guard checks in time',
  secretName: 'Blocked HK1 secret: the command names a secret file',
  shortName: 'Blocked HK1 secret: the command names a file by an 8.3 short name',
  secretFile: 'Blocked HK1 secret: secret files are never read by agents',
  otherSpelling: 'Blocked HK1 secret: an NTFS stream or 8.3 short name can hide a secret file name',
  search: 'Blocked HK1 secret: a search over a home, credential or root folder can print secret files',
  token: 'Blocked HK1 token: the command prints the GitHub token or a stored credential',
  noVerify: 'Blocked HK2 git: --no-verify skips the Git hooks',
  commitNoVerify: 'Blocked HK2 git: commit -n skips the Git hooks',
  hooksPath: 'Blocked HK2 git: changing core.hooksPath turns the Git hooks off',
  configKey: 'Blocked HK2 git: this git config key changes what push, hooks or aliases do',
  configEnv: 'Blocked HK2 git: GIT_CONFIG_*, HOME or XDG_CONFIG_HOME swap the config git reads',
  gitDir: 'Blocked HK2 git: writing a git config file or under .git/hooks changes the Git hooks',
  force: 'Blocked HK2 git: force-push rewrites pushed history',
  mirror: 'Blocked HK2 git: push --mirror overwrites every remote branch',
  resetHard: 'Blocked HK2 git: git reset --hard discards work',
  merge: 'Blocked HK3 merge: only the owner and merge-gate merge PRs',
  hold: 'Blocked HK3 hold: only the owner adds the hold label',
  config: 'Blocked HK1 guard: scripts/tooling/guard-config.json is broken, missing or turns rules off',
  guardFile: 'Blocked HK1 guard: this writes or deletes the guard, its config, hook wiring, .githooks or a used hold approval',
  autoMerge: 'Blocked HK3 merge: auto-merge merges without merge-gate',
  pushMain: 'Blocked HK3 merge: pushing main skips the PR and merge-gate',
  visibility: 'Blocked HK3 merge: only the owner changes the repository visibility',
  ownerGate: 'Blocked HK3 merge: only merge-gate and Owner gate write the owner-gate status',
  patchUnread: 'Blocked HK2 git: an apply_patch with no file header the guard can read may write the Git hooks',
  worktree: 'Blocked HK20 worktree: worktrees are made by pnpm worktree:new under .claude/worktrees',
  transcript: 'Blocked HK11 transcript: session transcripts are written by Claude Code only',
  hookError: 'Reminder hook error: a session hook failed and let the call through',
  hk11Error: 'Blocked HK11 ultracode: the hook could not read the owner\'s latest message',
  model: 'Blocked HK21: Fable, Astra and Carbon are blocked for subagents',
  cli: 'Blocked HK22 CLI: starting another agent CLI needs the owner line "duyệt gọi CLI"',
};
// A repository's own wording (guard-config.json messages) replaces a text only when it keeps the same HK code and topic.
// HK21, HK23, the config block and the hook error texts never change.
const CODE = /^Blocked HK\d+ \w+:/;
const FIXED = new Set(['model', 'handoff', 'config', 'hookError', 'hk11Error']);
export function overrideMessages(overrides) {
  for (const [key, value] of Object.entries(overrides && typeof overrides === 'object' ? overrides : {})) {
    const code = Object.hasOwn(MESSAGES, key) && !FIXED.has(key) ? CODE.exec(MESSAGES[key])?.[0] : undefined;
    if (code && typeof value === 'string' && CODE.exec(value)?.[0] === code) MESSAGES[key] = value;
  }
}
overrideMessages(CONFIG.messages);
// HK21 (owner 2026-12-20): a model whose name holds one of these never runs a subagent, whatever the owner writes; an
// agent the owner opens is not a spawn and is not seen here.
export const BANNED_MODEL = /fable|astra|carbon/i;
// HK22 owner lines, lowercase: the first grants, the others take the grant back.
const CLI_LINES = ['duyệt gọi cli', 'dừng gọi cli', 'tắt gọi cli', 'hủy gọi cli', 'huỷ gọi cli', 'không duyệt gọi cli'];
// Codex lists spawn_agent in a "collaboration" namespace, so a prefixed name counts too.
// The desktop app's session tools start or switch a whole session (start_session, set_session_model).
const START_SESSION = 'mcp__ccd_session__start_session';
const SPAWN_TOOLS = /^(Agent|Task|invoke_subagent|mcp__ccd_session__start_session|mcp__ccd_session_mgmt__set_session_model)$|spawn_agent$/;
// A quoted model id in a Workflow script or its args ('claude-fable-5-2', "fable"): a piece between two quote marks made
// of word characters, dots and dashes only, so prose, paths and file names (fable.md) are no model. A split and
// single-class tests, so it stays linear.
const quotedModel = (value) => text(value).split(/["'`]/)
  .some((piece, i, all) => i > 0 && i < all.length - 1 && /^[\w.-]+$/.test(piece) && !/\.md$/i.test(piece) && BANNED_MODEL.test(piece));
// Info calls of gemini and agy start no agent (AGENTS.md routing reads `agy models`).
const CLI_INFO = new Set(['--version', '-v', '--help', '-h', 'models']);

// Shell rules read the words of each shell command (commandSegments): a flag in quotes, glued to ;, && or |, or after a
// line continuation is still the flag; a later command's flag and a commit message are not. Git and gh are read by
// subcommand after their global options. Word comparisons, no regex on the whole command.
const MESSAGE_OPTION = new Set(['-m', '--message', '-F', '--file']);
const MESSAGE_SUBS = new Set(['commit', 'tag', 'merge', 'notes', 'stash']);
const named = (...names) => (word) => names.includes(baseName(word));
export const isGit = named('git');
export const isGh = named('gh');
// A long option written short: git accepts any unambiguous prefix (--har for --hard, --forc for --force).
const abbreviates = (word, option, shortest) => word.length >= shortest && option.startsWith(word);
// Global options of git that take the next word (the = of --git-dir=x splits it off too).
const GIT_VALUE = new Set(['-C', '-c', '--git-dir', '--work-tree', '--namespace', '--exec-path', '--config-env', '--super-prefix']);
export function gitParts(args, at) {
  const configs = [];
  let dir;
  let i = at + 1;
  while (i < args.length && args[i].startsWith('-')) {
    if (args[i] === '-c' || args[i] === '--config-env') configs.push(args[i + 1] ?? '');
    else if (/^-c./.test(args[i])) configs.push(args[i].slice(2));
    if (args[i] === '-C') dir = args[i + 1];
    i += GIT_VALUE.has(args[i]) ? 2 : 1;
  }
  return { sub: args[i], rest: args.slice(i + 1), configs: configs.map((c) => c.toLowerCase().split('=')[0]), dir };
}
const HOOKS_PATH = 'core.hookspath';
// Config keys that move hooks, change what a push sends, or hide a command behind another name.
const HIDING_KEY = /^(alias\..+|include\.path|includeif\..+\.path|push\.default|extensions\.worktreeconfig)$/;
const PUSH_KEY = /^remote\..+\.push$/;
const configRule = (key) => (key === HOOKS_PATH ? 'hooksPath' : HIDING_KEY.test(key) ? 'configKey' : PUSH_KEY.test(key) ? 'pushMain' : null);
const CONFIG_READ = new Set(['--get', '--get-all', '--get-regexp', '--get-urlmatch', '--get-color', '--get-colorbool', 'get', '--list', '-l', 'list']);
const CONFIG_WRITE = new Set(['--unset', '--unset-all', '--add', '--replace-all', 'set', 'unset', '--edit', '-e']);
const PUSH_VALUE = new Set(['-o', '--push-option', '--repo', '--receive-pack', '--exec']);

function gitHit(args, at, branch) {
  const { sub, rest, configs, dir } = gitParts(args, at);
  const fromConfig = configs.map(configRule).find(Boolean);
  if (fromConfig) return fromConfig;
  if (sub === 'config') {
    const words = rest.map((w) => w.toLowerCase());
    if (words.some((w, i) => /^(--)?(remove|rename)-section$/.test(w) && words[i + 1] === 'core')) return 'hooksPath';
    // Found by the key itself: options with a value (--file x, --type path) come before it.
    const k = words.findIndex(configRule);
    const rule = configRule(words[k] ?? '');
    if (rule && !words.some((w) => CONFIG_READ.has(w)) && (words.some((w) => CONFIG_WRITE.has(w)) || k < words.length - 1)) return rule;
  }
  if (sub === 'credential' || sub === 'credential-manager') return 'token';
  if (sub === 'commit') {
    for (const word of rest) {
      if (!/^-[A-Za-z]+$/.test(word)) continue;
      // Letters after one that takes a value (-m, -F, -C, -c, -t, and the glued -u<mode>, -S<key>) are that value.
      const letters = word.slice(1).split(/[mFCctuS]/)[0];
      if (letters.includes('n')) return 'commitNoVerify';
    }
  }
  if (sub === 'reset' && rest.some((w) => abbreviates(w, '--hard', 4))) return 'resetHard';
  // One way to make a worktree: pnpm worktree:new puts it under .claude/worktrees, where HK19 cleans it up.
  if (enabled('HK20', true) && sub === 'worktree' && (rest[0] === 'add' || rest[0] === 'move')) return 'worktree';
  if (sub === 'push' && !rest.some((w) => w === '--dry-run' || w === '-n')) {
    const positional = [];
    let force = false;
    let mirror = false;
    let every = false;
    for (let j = 0; j < rest.length; j++) {
      const word = rest[j];
      if (PUSH_VALUE.has(word)) j++;
      else if (word.startsWith('--')) {
        force ||= abbreviates(word, '--force', 5) || abbreviates(word, '--force-with-lease', 8);
        mirror ||= abbreviates(word, '--mirror', 5);
        every ||= word === '--all' || word === '--branches';
      } else if (/^-[A-Za-z0-9]+$/.test(word)) force ||= word.includes('f');
      else positional.push(word);
    }
    const refspecs = positional.slice(1);
    if (force || refspecs.some((r) => r.startsWith('+'))) return 'force';
    if (mirror) return 'mirror';
    // The destination of a refspec: after its colon, HEAD and @ meaning the current branch; main by its last segment.
    const current = () => branch(dir);
    const target = (r) => {
      const dest = r.split(':').pop();
      return dest === 'HEAD' || dest === '@' ? current() : dest;
    };
    if (every || refspecs.some((r) => r === ':' || r.includes('*') || /^((refs\/)?heads\/)?main$/.test(target(r)))) return 'pushMain';
    if (!refspecs.length && !rest.includes('--tags') && current() === 'main') return 'pushMain';
  }
  return null;
}

// gh <global flags> <area> <action>: -R and --repo take a value.
export function ghParts(args, at) {
  const skip = (i) => {
    while (i < args.length && args[i].startsWith('-')) i += args[i] === '-R' || args[i] === '--repo' ? 2 : 1;
    return i;
  };
  const a = skip(at + 1);
  const b = skip(a + 1);
  return { area: args[a], action: args[b], rest: args.slice(b + 1), words: args.slice(a + 1) };
}
// HK3 hold: the label that pauses auto-merge, in a comma list (gh pr edit --add-label, gh issue create -l); decide() lifts
// it once for each owner message with its line.
const hasHold = (value) => String(value ?? '').split(',').some((label) => label.trim().toLowerCase() === 'hold');
const HOLD_LINE = 'duyệt gắn hold';
const HOLD_ADVICE = `Ask in chat; run it only after the owner's newest message has the line "${HOLD_LINE}"; one approval allows one call`;
// The parser splits an unquoted list (bug,hold, one word in bash) at its commas, so every word after the flag up to the
// next option counts.
const holdAfter = (rest, i) => {
  for (let j = i + 1; j < rest.length && !rest[j].startsWith('-'); j++) if (hasHold(rest[j])) return true;
  return false;
};
function holdHit(area, action, rest) {
  if (area !== 'pr' && area !== 'issue') return false;
  if (action === 'edit') return rest.some((w, i) => w === '--add-label' && holdAfter(rest, i));
  if (action !== 'create' && action !== 'new') return false;
  return rest.some((w, i) => ((w === '--label' || w === '-l') && holdAfter(rest, i)) || (/^-l./.test(w) && (hasHold(w.slice(2)) || holdAfter(rest, i))));
}
function ghHit(args, at) {
  const { area, action, rest, words } = ghParts(args, at);
  if (area === 'auth' && (action === 'token' || action === 'git-credential')) return 'token';
  if (area === 'auth' && action === 'status' && rest.some((w) => /^-[a-z]*t[a-z]*$/i.test(w) || abbreviates(w, '--show-token', 7))) return 'token';
  if (area === 'pr' && action === 'merge') return 'merge';
  if (area === 'repo' && action === 'edit' && rest.includes('--enable-auto-merge')) return 'autoMerge';
  if (area === 'repo' && action === 'edit' && rest.some((w) => w.startsWith('--default-branch'))) return 'pushMain';
  if (area === 'repo' && action === 'edit' && rest.some((w) => w === '--visibility' || w.startsWith('--visibility='))) return 'visibility';
  if (area === 'alias' && action === 'set' && rest.some((w) => /\b(merge|api)\b/.test(w))) return 'merge';
  if (area === 'api') {
    if (words.some((w) => /mergePullRequest|mergeBranch/.test(w))) return 'merge';
    if (words.some((w) => /enablePullRequestAutoMerge/.test(w))) return 'autoMerge';
    // GraphQL mutations that move a branch name it in variables the hook does not follow, so each of them is blocked.
    if (words.some((w) => /\b(updateRefs?|createRef|createCommitOnBranch)\b/.test(w))) return 'pushMain';
    // A GraphQL query from a file cannot be read here.
    if (words[0] === 'graphql' && words.some((w) => w === '--input' || /^[^=]*=@|^@/.test(w))) return 'merge';
    if (words.some((w, i) => /^allow_auto_merge=(true|1)$/i.test(w) || (w === 'allow_auto_merge' && /^(true|1)$/i.test(words[i + 1] ?? '')))) return 'autoMerge';
    // gh takes the last method flag.
    const method = words.map((w, i) => (w === '-X' || w === '--method' ? words[i + 1] : /^-X(.+)$/.exec(w)?.[1])).filter(Boolean).at(-1) ?? '';
    // Fields as key=v, from field flags only (a -t, --jq or -H value is no field): -f key=v, --field key=v, --field=key=v,
    // and a glued -fkey=v, kept whole or cut at its = by the word split.
    const fields = words.flatMap((w, i) => {
      if (/^(-[fF]|--field|--raw-field)$/.test(w)) return [words[i + 1] ?? ''];
      if (/^-[fF][^=]+$/.test(w)) return [`${w.slice(2)}=${words[i + 1] ?? ''}`];
      const glued = /^(?:-[fF]|--(?:raw-)?field=)([^=]+=.*)$/.exec(w);
      return glued ? [glued[1]] : [];
    });
    const field = (re) => fields.some((f) => re.test(f));
    // A body (--input) or a field value (key=@file) from a file cannot be read here.
    const fromFile = words.some((w) => w.startsWith('--input')) || field(/^[^=]*=@/);
    // An explicit method other than GET writes; without one, fields mean a write.
    const writes = method ? method.toUpperCase() !== 'GET' : fromFile || words.some((w) => /^(-[fF]|--field|--raw-field)/.test(w));
    if (!writes) return null;
    // Paths as GitHub reads them: no query or fragment, no scheme and host, percent-decoded.
    const paths = words.map((w) => {
      const p = w.split(/[?#]/)[0].replace(/^https?:\/\/[^/]+/i, '');
      try { return decodeURIComponent(p); } catch { return p; }
    });
    const path = (re) => paths.some((p) => re.test(p));
    // Merging without a PR, or moving main or the default branch another way (design #1351, "Bảo vệ main" 4): main's ref,
    // a new ref named main, a file written on the default branch, a branch renamed to or from main, a new default branch.
    if (path(/(^|\/)(pulls\/[^/]+\/merge|merges)$/)) return 'merge';
    if (path(/(^|\/)git\/refs\/heads\/main$/) || (path(/(^|\/)git\/refs$/) && (fromFile || field(/^ref=refs\/heads\/main$/)))) return 'pushMain';
    // gh keeps the last value of a repeated field.
    const branch = fields.filter((f) => f.startsWith('branch=')).at(-1) ?? '';
    if (path(/(^|\/)contents\/./) && (fromFile || !/^branch=(?!(refs\/heads\/)?main$)./.test(branch))) return 'pushMain';
    if (path(/(^|\/)branches\/main\/rename$/) || (path(/(^|\/)branches\/[^/]+\/rename$/) && (fromFile || field(/^new_name=main$/)))) return 'pushMain';
    const repoRoot = path(/^\/?repos\/[^/]+\/[^/]+\/?$/);
    if (repoRoot && field(/^default_branch=/)) return 'pushMain';
    if (repoRoot && (fromFile || field(/^(visibility|private)=/))) return 'visibility';
    if (path(/(^|\/)statuses\/[^/]+$/) && (fromFile || field(/^context=owner-gate$/))) return 'ownerGate';
    // Last: the owner may lift it, and a lifted rule must hide no other.
    if (enabled('hold', false) && path(/(^|\/)issues\/[^/]+\/labels\/?$/) && (fromFile || fields.some((f) => hasHold(f.slice(f.indexOf('=') + 1))))) return 'hold';
    if (enabled('hold', false) && path(/(^|\/)issues(\/[^/]+)?\/?$/) && fields.some((f) => /^labels(\[\])?=/.test(f) && hasHold(f.slice(f.indexOf('=') + 1)))) return 'hold';
  }
  return enabled('hold', false) && holdHit(area, action, rest) ? 'hold' : null;
}

// Words that set git config through the environment (GIT_CONFIG_COUNT, _KEY_n, _VALUE_n, GIT_CONFIG_PARAMETERS).
// A GIT_CONFIG* variable, HOME or XDG_CONFIG_HOME set for a command or exported (HOME=x git ..., export GIT_CONFIG_GLOBAL=x,
// $env:HOME = x) changes the config git reads. Naming one (grep GIT_CONFIG) is no assignment.
const HOME_SET = /^(HOME|XDG_CONFIG_HOME|GIT_CONFIG\w*)=/i;
const HOME_ENV = /^\$env:(HOME|XDG_CONFIG_HOME|GIT_CONFIG\w*)(=.*)?$/i;
const TOKEN_WORD = /oauth_token|\$\{?(env:)?(GH_TOKEN|GITHUB_TOKEN)\b/i;
// Commands that write files, for the paths only the owner, Git or Claude Code write. The first set also takes away the
// files or folders it names.
const REMOVERS = new Set(['rm', 'rmdir', 'rd', 'del', 'erase', 'unlink', 'shred', 'ri', 'remove-item', 'robocopy', 'mv', 'move', 'mi', 'move-item', 'ren', 'rni', 'rename-item', 'rimraf']);
const WRITERS = new Set([...REMOVERS, 'cp', 'ln', 'tee', 'tee-object', 'install', 'rsync', 'xcopy', 'chmod', 'dd', 'truncate', 'copy-item', 'set-content', 'add-content',
  'clear-content', 'clc', 'out-file', 'new-item', 'ni', 'mklink', 'copy', 'cpi', 'sc', 'ac', 'curl', 'wget', 'iwr', 'invoke-webrequest',
  'irm', 'invoke-restmethod', 'export-csv', 'sponge']);
// Commands that write only their destination; the moving ones take their sources away too.
const COPIERS = new Set(['cp', 'ln', 'install', 'rsync', 'copy-item', 'cpi', 'copy', 'xcopy', 'mv', 'move', 'mi', 'move-item', 'ren', 'rni', 'rename-item']);
// Commands that write their files only with -i or --in-place.
const IN_PLACE = new Set(['sed', 'perl', 'ruby', 'awk', 'gawk']);
// .NET calls that write or delete a file: [IO.File]::WriteAllText(...), (Get-Item x).Delete().
const NET_WRITE = /\[(system\.)?io\.\w+\]::(write|append|delete|move|copy|create|open|replace)\w*$|\[(system\.)?io\.streamwriter\]::new$|\.(delete|moveto|copyto)$/i;
const slashed = (text) => String(text).split('\\').join('/');
/** @type {Array<[RegExp, string]>} */
export const PROTECTED = [
  [/(^|\/)\.git\/(hooks(\/|$)|config(\.worktree)?$)|(^|\/)\.gitconfig$|(^|\/)\.config\/git\/config$/i, 'gitDir'],
  [/(^|\/)\.git\/agent-guard(\/|$)/i, 'guardFile'],
  [/(^|\/)\.claude\/projects\/.+\.jsonl$|(^|\/)\.codex\/sessions\/|(^|\/)\.gemini\/antigravity\/brain\/[^/]+\/\.system_generated\//i, 'transcript'],
];
// Files a shell command may not write or delete, nor any folder above them; the Write and Edit tools still reach them
// through HK23 (card #184). A path that ends in / is a folder with all it holds.
const GUARD_PATHS = ['scripts/tooling/pre-tool-guard.mjs', 'scripts/tooling/guard-config.json', 'scripts/tooling/hooks/', '.githooks/',
  '.claude/settings.json', '.codex/hooks.json', '.agents/hooks.json', '.git/agent-guard/', '.git/hooks/']
  .map((path) => ({ want: path.split('/').filter(Boolean), folder: path.endsWith('/') }));
// Names no other file has: they count behind a variable ($dir/guard-config.json).
const GUARD_NAMES = ['pre-tool-guard.mjs', 'guard-config.json', 'agent-guard'];
// One spelling for comparing paths: / separators, lowercase, /e/x (Git Bash) as e:/x.
const comparable = (path) => plainPath(slashed(path)).toLowerCase().replace(/^\/([a-z])(?=\/|$)/, '$1:');
const GUARD_ROOT = comparable(fileURLToPath(new URL('../..', import.meta.url)));
const WILD = /[*?[{]/;
// A segment with a wildcard matches by what stands before its first, between and after its last one.
function segmentIs(segment, name) {
  const first = segment.search(WILD);
  if (first === -1) return segment === name;
  if (!name.startsWith(segment.slice(0, first))) return false;
  if (/[[\]{}]/.test(segment)) return true;
  const pieces = segment.split(/[*?]+/);
  return name.endsWith(pieces.at(-1)) && pieces.every((piece) => name.includes(piece));
}
// Whether a comparable path is a guard file; with `removes`, a folder that holds one counts too.
function isGuardPath(path, removes) {
  if (removes && (!path || `${GUARD_ROOT}/`.startsWith(`${path}/`))) return true;
  const segments = path.split('/').filter(Boolean);
  if (/[$%]/.test(path) && GUARD_NAMES.some((name) => segments.includes(name))) return true;
  // A leading wildcard (rm -rf *) names the guard only from the root of the repository.
  const root = path.startsWith(`${GUARD_ROOT}/`) ? GUARD_ROOT.split('/').filter(Boolean).length : 0;
  return GUARD_PATHS.some(({ want, folder }) => segments.some((segment, at) => {
    if (at > 0 && at !== root && WILD.test(segment)) return false;
    const left = segments.length - at;
    return want.every((name, i) => i >= left || segmentIs(segments[at + i], name)) && (left === want.length || (left < want.length ? removes : folder));
  }));
}
// The files one command writes ({ writes }) and those it takes away ({ removes }); `piped` when some come from a pipe,
// `long` when there are more to join than the hook has time for. null for a command that writes nothing.
const KEYWORDS = new Set(['if', 'then', 'else', 'elif', 'do', 'while', 'until', '!', '{']);
const CD = new Set(['cd', 'chdir', 'pushd', 'sl', 'set-location', 'push-location']);
const MAX_JOINED = 4e5;
const joined = (dirs, names) => dirs.length * names.join('').length + names.length * dirs.join('').length;
const isInPlace = (words) => IN_PLACE.has(baseName(words[0] ?? '')) && words.some((w) => /^(-[A-Za-z]*i|--in-place)/.test(w));
function isFindWrite(words) {
  if (baseName(words[0] ?? '') !== 'find') return false;
  if (words.includes('-delete')) return true;
  const run = words.findIndex((w, i) => /^-(exec|ok)(dir)?$/.test(w) && [WRITERS, IN_PLACE, RUNNERS].some((set) => set.has(baseName(words[i + 1] ?? ''))));
  if (run === -1) return false;
  // Behind a runner (-exec sudo rm, -exec sh -c 'rm "$1"') any later word may name the writer.
  const rest = words.slice(run + 1);
  return WRITERS.has(baseName(rest[0])) || isInPlace(rest) || (isRunner(rest[0]) && rest.some((w) => w.split(/\s+/).some((x) => WRITERS.has(baseName(x)))));
}
// find looks in every folder below its roots, so a name pattern counts when it fits a guard file or folder wherever it is.
let hookFiles;
function fitsGuard(pattern) {
  const parts = pattern.toLowerCase().split('/').filter((part) => part && !/^[.*]+$/.test(part));
  hookFiles ??= ['scripts/tooling/hooks', '.githooks'].flatMap((dir) => { try { return readdirSync(new URL(`../../${dir}`, import.meta.url)); } catch { return []; } });
  // The folders on the way count too, but for the first (scripts), which holds more than the guard.
  return !parts.length || parts.some((part) => [...GUARD_PATHS.flatMap(({ want }) => (want.length > 1 ? want.slice(1) : want)), ...hookFiles].some((name) => segmentIs(part, name)));
}
/** @param {Words} args */
function commandFiles(args) {
  let at = args.findIndex((w) => !KEYWORDS.has(w) && !/^\w+=/.test(w));
  const known = (w) => WRITERS.has(baseName(w)) || CD.has(baseName(w)) || IN_PLACE.has(baseName(w)) || baseName(w) === 'find' || isGit(w);
  if (at !== -1 && (isRunner(args[at]) || baseName(args[at]) === 'npx')) at = args.findIndex((w, i) => i > at && known(w));
  let words = at === -1 ? [] : args.slice(at);
  let name = baseName(words[0] ?? '');
  if (CD.has(name)) {
    const to = words.slice(1).filter((w) => !w.startsWith('-'));
    return { cd: (/^\/d$/i.test(to[0] ?? '') ? to[1] : undefined) ?? to[0] ?? '~' };
  }
  if (name === 'git') {
    const { sub, rest, dir } = gitParts(words, 0);
    if (sub === 'rm' || sub === 'mv') {
      if (dir && joined([dir], rest) > MAX_JOINED) return { long: true };
      name = sub;
      words = [sub, ...rest.map((w) => (dir && !w.startsWith('-') ? `${dir}/${w}` : w))];
    }
  }
  // Without options and cmd switches; -Path:x and of=x count as x. curl -O https://x/a saves a; {} names no file.
  // sed, perl and awk: neither does the script, after -e or -f, or else the first word.
  const scripted = IN_PLACE.has(name) && words.some((w) => /^(-[A-Za-z]*[ef]|--expression$|--file$)/.test(w));
  const files = words.slice(1).filter((_, i) => !(scripted && /^(-[A-Za-z]*[ef]|--expression|--file)$/.test(words[i])))
    .map((w) => w.replace(/^(-\w+:|\w+=|https?:\/\/.*\/)/i, '')).filter((w) => w && !/^(-|\/[a-z]$|[{}]+$)|\]::/i.test(w));
  if (IN_PLACE.has(name)) {
    if (files[0] === 'inplace') files.shift();
    if (!scripted) files.shift();
  }
  const find = isFindWrite(words);
  const writer = WRITERS.has(name) || isInPlace(words) || find || words.some((w) => NET_WRITE.test(w));
  let writes = [];
  let removes = [];
  if (find) {
    const roots = files.slice(0, Math.max(words.findIndex((w) => w.startsWith('-')) - 1, 0));
    if (!roots.length) roots.push('.');
    // A negated name (! -name x) takes away everything else.
    const names = words.filter((_, i) => /^-i?(name|path|wholename)$/.test(words[i - 1] ?? '') && !/^(!|-not)$/.test(words[i - 2] ?? ''));
    if (joined(roots, names) > MAX_JOINED) return { long: true };
    writes = roots;
    removes = !names.length || names.some(fitsGuard) ? roots : roots.flatMap((root) => names.map((n) => `${root}/${n}`));
  } else if (COPIERS.has(name)) {
    // cp -t <dir>, --target-directory <dir> and -Destination <path> name the destination, else the last word does.
    const t = words.findIndex((w) => /^(-t|--target-directory|-des\w*)$/i.test(w));
    const to = (t === -1 ? undefined : words[t + 1]) ?? files.at(-1);
    const from = files.filter((f) => f !== to);
    if (joined([to ?? ''], from) > MAX_JOINED) return { long: true };
    writes = to === undefined ? [] : [to];
    // Into a folder: the destination plus the name of each source, which may be a folder itself.
    removes = [...(to === undefined ? [] : from.map((f) => `${to}/${slashed(f).split('/').pop()}`)), ...(REMOVERS.has(name) ? from : [])];
  } else if (REMOVERS.has(name)) removes = files;
  else if (writer) writes = files;
  // From a pipe: no file named (xargs rm, xargs sed -i s/a/b/), $_ or {}. A .NET call has its path in the next command. The
  // {} of a find comes from its own roots.
  const piped = writer && !find && (!files.length || words.some((w) => NET_WRITE.test(w) || /^\$_?$|^\$_\.|\{\}/.test(w)));
  // A target from $( ) comes from the commands whose output goes on.
  const substituted = writer && !find && words.some((w) => /\$\(|`/.test(w));
  // git diff --output=x, sort -o x.
  const out = words.findIndex((w) => w === '--output' || (w === '-o' && name === 'sort'));
  if (out !== -1 && words[out + 1]) writes = [...writes, words[out + 1]];
  if (args.to) writes = [...writes, ...args.to];
  return writer || writes.length ? { writes, removes, piped, substituted } : null;
}
// The protected path a command writes: through a redirect, or as an argument of a writing command.
// Owner grants are read from transcripts, so a command that names one next to anything that writes is refused whole.
// Antigravity keeps its transcript in brain/<id>/.system_generated/; its artifacts beside it stay writable. Interpreter
// write APIs (python .write(), node writeFileSync/appendFile, .NET StreamWriter) count as write words. The memory/ and
// <session>/tool-results/ folders of a Claude Code project hold no transcript; a path with .. gets no such pass.
const TRANSCRIPT_DIR = /\.claude[\\/]+projects[\\/]+(?![^\\/\s"']+[\\/]+(?:memory|[^\\/\s"']+[\\/]+tool-results)[\\/])|\.codex[\\/]+sessions[\\/]|\.gemini[\\/]+antigravity[\\/]+brain[\\/]+[^\\/\s"']+[\\/]+\.system_generated[\\/]/i;
const WRITE_WORD = />|\b(append|write)all\w*|\.write\w*\s*\(|appendfile|copyfile|cpsync|\brename\w*\s*\(|os\.replace|\b(curl|perl)\b|createwritestream|streamwriter|openwrite|\b(out-file|set-content|add-content|tee|sc|ac|cp|mv|copy|move|copy-item|move-item|dd)\b/i;
const SED_WRITE = /\s-[a-z]*i|--in-place|(?<![a-z])(?:[gpiem\d]{1,8}w\b|w[\s~/.$]|w[a-z]:)/i;
const PROJECTS = /\.claude[\\/]+projects[\\/]/i;
const OPEN_WRITE = /["'](?:[awx]b?t?\+?|r[bt]?\+)["']/;
// Output thrown away or sent to another stream (2>/dev/null, 2>$null, 2>&1) writes no file.
const NO_FILE = />{1,2}[ \t]*(\/dev\/null|\$null|&\d)(?=[\s;|&)]|$)/gi;
// $null is an ordinary variable in bash: a command that names null any other way may have set it.
const NULL_SET = /(?<![$/])\bnull\b/i;
const MAX_BASES = 8;
// No file system opens a longer path.
const MAX_PATH = 4096;
// A redirect inside a quoted word (awk '{print > "x"}') is read only for the files Git runs.
const INNER_REDIRECT = />{1,2}[ \t]*["']?([^\s"';&|<>]+)/g;
// The folder the shell stands in, and the project's, by name.
const HERE = /^\$(\{(env:)?PWD\}|(env:)?PWD\b)/i;
const PROJECT = /^\$(\{(env:)?CLAUDE_PROJECT_DIR\}|(env:)?CLAUDE_PROJECT_DIR\b)/i;
function protectedWrite(command, cwd) {
  const nullSet = NULL_SET.test(command);
  const isNull = (path) => !nullSet && /^\$null$/i.test(path);
  if (TRANSCRIPT_DIR.test(command) || (command.includes('..') && PROJECTS.test(command))) {
    const rest = command.replace(NO_FILE, (all, to) => (nullSet && /^\$null$/i.test(to) ? all : ' '));
    if (WRITE_WORD.test(rest) || (/\bopen\b/.test(rest) && OPEN_WRITE.test(rest)) || (/\bsed\b/i.test(rest) && SED_WRITE.test(rest))) return 'transcript';
  }
  const all = commandArgs(command);
  if (all.some((args) => args.some((w) => w.includes('>') && [...slashed(w).matchAll(INNER_REDIRECT)].some((m) => PROTECTED[0][0].test(plainPath(m[1])))))) return 'gitDir';
  const files = all.map(commandFiles);
  if (files.some((f) => f?.long)) return 'long';
  if (!files.some((f) => f?.writes)) return null;
  // Every folder the command may stand in: where it starts and after each cd, in any order the shell may run them.
  const from = (dir, path) => {
    const named = path.replace(HERE, '.').replace(PROJECT, () => GUARD_ROOT);
    return ROOTED.test(named) || !dir ? comparable(named) : comparable(`${dir}/${named}`);
  };
  let base = comparable(cwd);
  const bases = new Set([base]);
  for (const f of files) {
    if (f?.cd === undefined) continue;
    bases.add(base = from(base, f.cd));
    if (bases.size > MAX_BASES || base.length > MAX_PATH) return 'long';
  }
  let work = 0;
  const hit = (path, removes) => {
    if (isNull(path)) return undefined;
    for (const dir of bases) {
      // Joining and matching cost time by length; past the budget the hook might time out, which lets the call through.
      if ((work += dir.length + path.length + 20) > MAX_JOINED) return 'long';
      const file = from(dir, path);
      if (file.length > MAX_PATH) continue;
      const rule = PROTECTED.find(([re]) => re.test(file))?.[1] ?? (isGuardPath(file, removes) ? 'guardFile' : undefined);
      if (rule) return rule;
    }
    return undefined;
  };
  for (const f of files) {
    if (!f?.writes) continue;
    for (const [paths, removes] of [[f.writes, false], [f.removes, true]]) for (const path of paths) {
      const rule = hit(path, removes);
      if (rule) return rule;
    }
  }
  // A target from a pipe (ls x | xargs rm, ls x | while read f) or a variable (x=...; rm $x): a guard file named beside it is
  // taken as that target; from a pipe, a folder that holds one is too.
  const variable = files.some((f) => f?.writes && [...f.writes, ...f.removes].some((path) => /[$%]/.test(path) && !isNull(path)));
  const piped = files.some((f) => f?.piped) || (variable && all.some((args) => args.some((w) => /^(read|mapfile|readarray)$/.test(w))));
  const substituted = files.some((f) => f?.substituted);
  if (!piped && !variable && !substituted) return null;
  for (const [i, args] of all.entries()) {
    // Of a folder, only what is handed on (ls x | xargs rm) counts: the ones a command removes itself are judged above.
    const folders = (piped || substituted) && args.feeds && !files[i]?.removes?.length;
    const sets = piped || (substituted && args.feeds) || args.includes('=') || args.includes('in');
    // A bare listing (ls -A | xargs rm, git ls-files | xargs rm) hands on the whole folder.
    const listed = args.filter((w) => !w.startsWith('-')).map(baseName).join(' ');
    const untracked = args.some(isGit) && args.some((w) => /^(-[a-z]*[od][a-z]*|--others|--deleted)$/.test(w))
      && !args.some((w) => /^(-[a-z]*c[a-z]*|--cached)$/.test(w));
    if (folders && !untracked && /^(ls|dir|gci|get-childitem|git ls-files)$/.test(listed) && hit('.', true)) return 'guardFile';
    for (const w of args) {
      const value = /^\$?[\w:]+=(.+)$/.exec(w)?.[1] ?? (sets ? w : '');
      // {}, -I{}, a script block, a .NET type and an address name no file.
      if (!value || /^((-\w)?[{}]+$|\{[^,]*\}$|https?:\/\/)|\]::/i.test(value)) continue;
      if (comparable(value).split('/').some((part) => GUARD_NAMES.includes(part))) return 'guardFile';
      const rule = hit(value, folders && !/^[./~*\\]*$/.test(value));
      if (rule) return rule === 'long' ? rule : 'guardFile';
    }
  }
  return null;
}

// The words of every command, wrapped ones first (a "$(...)", and a quoted word with whitespace, a redirect or a command end after a shell runner, up to WRAP_DEPTH
// levels and MAX_READ characters). The message of a git subcommand that takes one
// (-m, -F, --file, and a cluster ending in m or F such as -am) is left out.
const WRAP_DEPTH = 10;
// Reading nested commands again and again could outlast the hook: over this many characters, or deeper, the command is
// refused (isLong).
const MAX_READ = 1e6;
let lastRead = { command: '', args: /** @type {Words[]} */ ([]), long: false };
/** @returns {Words[]} */
export function commandArgs(command) {
  const text = String(command ?? '');
  if (text !== lastRead.command) lastRead = readCommand(text);
  return lastRead.args;
}
const isLong = (command) => commandArgs(command) && lastRead.long;
function readCommand(command) {
  /** @type {Words[]} */
  const all = [];
  const seen = new Set();
  let read = 0;
  let long = false;
  const walk = (text, depth) => {
    if (long || seen.has(text)) return;
    seen.add(text);
    const segments = depth > WRAP_DEPTH ? null : commandSegments(text);
    long = !segments || (read += text.length * segments.readings) > MAX_READ;
    if (!segments || long) return;
    // The ) marks its last command as one whose output goes on.
    for (const inner of segments.subs) walk(`${inner})`, depth + 1);
    for (const words of segments) {
      /** @type {Words} */
      const args = [];
      args.to = words.to;
      args.feeds = words.feeds;
      const git = words.findIndex(isGit);
      const sub = git === -1 ? -1 : words.length - gitParts(words, git).rest.length - 1;
      const takesMessage = MESSAGE_SUBS.has(words[sub]);
      for (let i = 0; i < words.length; i++) {
        if (takesMessage && i > sub && MESSAGE_OPTION.has(words[i])) i++;
        else if (takesMessage && i > sub && /^-[A-Za-z]+[mF]$/.test(words[i])) args.push(words[i++]);
        else args.push(words[i]);
      }
      const runner = args.findIndex(isRunner);
      if (runner !== -1) for (const arg of args.slice(runner + 1)) if (/[\s>;&|]/.test(arg)) walk(arg, depth + 1);
      all.push(args);
    }
  };
  walk(command, 0);
  return { command, args: all, long };
}
// The first rule a command breaks, as a MESSAGES key, or null.
// Rules the owner can lift (decide()) are kept for last, so a lift hides no other rule; a lifted one is skipped.
const LIFTABLE = new Set(['hold', 'visibility']);
function commandRuleHit(command, branch, lifted, cwd) {
  let deferred = null;
  for (const args of commandArgs(command)) {
    if (args.some((w) => w.length >= 6 && '--no-verify'.startsWith(w))) return 'noVerify';
    if (args.some((w, i) => HOME_SET.test(w) || (HOME_ENV.test(w) && (w.includes('=') || (args[i + 1] ?? '').startsWith('='))))) return 'configEnv';
    if (args.some((w) => TOKEN_WORD.test(w)) || (baseName(args[0] ?? '') === 'printenv' && args.some((w) => /^(GH|GITHUB)_TOKEN$/.test(w)))) return 'token';
    const git = args.findIndex(isGit);
    const gh = args.findIndex(isGh);
    const hit = (git !== -1 && gitHit(args, git, branch)) || (gh !== -1 && ghHit(args, gh));
    if (hit && LIFTABLE.has(hit)) deferred ??= lifted.has(hit) ? null : hit;
    else if (hit) return hit;
  }
  return protectedWrite(command, cwd) ?? deferred;
}
// HK21, HK22: a command that starts another agent CLI (codex exec, claude -p/--print, gemini, agy), named at command
// position (after runners, VAR=x, options, cmd switches such as /c and numbers such as a timeout); codex e is codex exec,
// and claude -p may sit in a cluster (-dp). 'model' when its -m/--model names a banned
// model, else 'cli', else null.
function agentCliHit(command) {
  let hit = null;
  for (const args of commandArgs(command)) {
    let at = args.findIndex((w) => !isRunner(w) && !/^(\w+=|-|\d|\/[a-z]$)/i.test(w));
    let name = baseName(args[at] ?? '').replace(/\.(cmd|ps1|bat)$/, '');
    // npx [options] <package> and npm exec|x [options] <package> run the package's CLI: @google/gemini-cli@1 is gemini,
    // @anthropic-ai/claude-code is claude.
    if (name === 'npx' || (name === 'npm' && (args[at + 1] === 'exec' || args[at + 1] === 'x'))) {
      at += name === 'npx' ? 1 : 2;
      while (args[at]?.startsWith('-')) at++;
      name = baseName(args[at] ?? '').replace(/(?!^)@[^]*$/, '').replace(/^gemini-cli$/, 'gemini').replace(/^claude-code$/, 'claude');
    }
    const given = args.slice(at + 1);
    const info = given.length > 0 && given.every((w) => CLI_INFO.has(w));
    const rest = given.filter((w) => w !== '--');
    if (!(((name === 'gemini' || name === 'agy') && !info) || (name === 'claude' && rest.some((w) => w === '--print' || /^-[a-z]*p/i.test(w))) || (name === 'codex' && rest.some((w) => w === 'exec' || w === 'e')))) continue;
    if (rest.some((w, i) => (w === '-m' || w === '--model') && BANNED_MODEL.test(rest[i + 1] ?? ''))) return 'model';
    hit = 'cli';
  }
  return hit;
}
// HK21 says only that the three models are blocked (owner 2026-12-20): no advice, no doc link.
const block = (key, advice = ASK) => (key === 'model' ? `${MESSAGES.model}.` : hookMessage(/HK\d+/.exec(MESSAGES[key])[0], MESSAGES[key], advice));
// Name rules read the command as written and in its plain spellings.
/** @type {Array<[RegExp, string]>} */
const NAME_RULES = [
  [SECRET_WORD, 'secretName'],
  [SHORT_NAME_WORD, 'shortName'],
];

// The repository of a folder, or '' when it is none.
export function gitTop(dir) {
  if (!dir) return '';
  try {
    return execFileSync('git', ['rev-parse', '--show-toplevel'], { cwd: dir, encoding: 'utf8', timeout: 3000, stdio: ['ignore', 'pipe', 'ignore'] }).trim();
  } catch { return ''; }
}
const SCRIPT_CLONE = resolve(fileURLToPath(new URL('../..', import.meta.url)));
// Where the session's project lives: CLAUDE_PROJECT_DIR, else the repository of the payload's working folder, else the
// clone this script sits in (a cloud thread runs user hooks with the variable empty and the working folder /home/user).
export const projectRoot = (payload) => process.env.CLAUDE_PROJECT_DIR || gitTop(payload?.cwd) || SCRIPT_CLONE;
// Where git commands of the payload run: its own repository (a worktree), else the project.
export const workRoot = (payload) => gitTop(payload?.cwd) || projectRoot(payload);
// The main checkout of a folder's repository (the parent of its git common dir), where every worktree finds the
// gitignored skills; the folder itself when it is no repository.
export function mainCheckout(dir) {
  try {
    return dirname(execFileSync('git', ['rev-parse', '--path-format=absolute', '--git-common-dir'], { cwd: dir, encoding: 'utf8', timeout: 3000, stdio: ['ignore', 'pipe', 'ignore'] }).trim());
  } catch { return dir; }
}

// The current branch of a folder (-C relative to the shell's working folder `cwd`), read only for a push that names no
// refspec or names HEAD.
// Each folder is asked once and at most 8 of them, a network share never: git calls would outlast the hook, so the rest
// count as main.
const currentBranch = (payload, seen = new Map()) => (dir) => {
  if (!seen.has(dir)) seen.set(dir, seen.size < 8 && !/^[\\/]{2}/.test(dir ?? '') ? readBranch(payload, dir) : 'main');
  return seen.get(dir);
};
const readBranch = (payload, dir) => {
  try {
    // The repository is looked up only when a push needs its branch.
    const root = workRoot(payload);
    return execFileSync('git', ['rev-parse', '--abbrev-ref', 'HEAD'], { cwd: dir ? resolve(payload?.cwd || root, dir) : root, encoding: 'utf8', timeout: 3000, stdio: ['ignore', 'pipe', 'ignore'] }).trim();
  } catch { return ''; }
};

// MCP servers loaded through a plugin carry the plugin name: mcp__plugin_<plugin>_<server>__<tool>. Plugin names are
// kebab-case, so the first underscore after the prefix ends the plugin name. Anything else stays as it is.
export function normalizeTool(name) {
  const text = String(name ?? '');
  const m = /^mcp__plugin_([^_]+)_([^_].*?)__(.+)$/.exec(text);
  return m ? `mcp__${m[2]}__${m[3]}` : text;
}
const WRITE_TOOLS = /^(Write|Edit|MultiEdit|NotebookEdit|write_file|edit_file|write_to_file|replace_file_content|multi_replace_file_content|apply_patch|ApplyPatch)$/;
// Every field a write tool may name its file in: a second one must not hide behind the first.
const writeTargets = (input) => [input.file_path, input.notebook_path, input.Path, input.TargetFile, input.AbsolutePath].filter(Boolean).map(text);
// Serena tools that write the file named by relative_path.
const SERENA_WRITE = /^mcp__serena__(replace_symbol_body|insert_after_symbol|insert_before_symbol|rename_symbol|replace_content|replace_in_files|safe_delete_symbol|create_text_file|delete_lines|replace_lines|insert_at_line)$/;

// Any agent-sent value as text without throwing: a JSON object like {"toString":1} breaks String() and a crash lets the
// call through, so objects become their JSON text and arrays their words (security review of #1641).
// A JSON object sent as text, parsed; anything else (or `fallback`) when it is no object.
const parsed = (v, fallback = {}) => {
  if (typeof v !== 'string') return v;
  try {
    const value = JSON.parse(v);
    return value && typeof value === 'object' && !Array.isArray(value) ? value : fallback;
  } catch { return fallback; }
};
export const text = (v) => (typeof v === 'string' ? v : Array.isArray(v) ? v.map(text).join(' ') : v == null ? '' : typeof v === 'object' ? JSON.stringify(v) : String(v));

// One tool call as { tool, input } whatever the host. Antigravity wraps MCP tools in call_mcp_tool { ServerName, ToolName,
// Arguments (JSON text, maybe encoded twice, or object) }: unwrapped to mcp__<server>__<tool> so the MCP rules see it like
// Claude Code's; arguments that are not an object are kept as text for the command rules.
export function toolCall(payload) {
  let tool = normalizeTool(text(payload?.tool_name ?? payload?.toolCall?.name ?? ''));
  let input = payload?.tool_input ?? payload?.toolCall?.args ?? {};
  if (tool === 'call_mcp_tool' && input && typeof input === 'object') {
    const server = text(input.ServerName).toLowerCase().replace(/[^\w-]/g, '_');
    tool = normalizeTool(`mcp__${server}__${text(input.ToolName)}`);
    let args = input.Arguments ?? {};
    for (let i = 0; i < 2 && typeof args === 'string'; i++) { try { args = JSON.parse(args); } catch { break; } }
    input = args && typeof args === 'object' && !Array.isArray(args) ? args : { command: text(args) };
  }
  // Arguments sent as JSON text (an Antigravity swarm call) are read as the object they hold.
  if (typeof input === 'string') input = parsed(input, input);
  // Codex apply_patch may send the patch text itself instead of an object.
  if (typeof input === 'string' || Array.isArray(input)) input = { patch: text(input) };
  if (!input || typeof input !== 'object') input = {};
  return { tool, input };
}

// Files an apply_patch (Codex) touches: the "*** Add|Update|Delete File:" and "*** Move to:" lines of the patch text. Codex
// accepts a header indented with spaces or tabs, so the guard does too (a context line that looks like one only blocks more).
export const patchPaths = (patch) => [...text(patch).matchAll(/^[ \t]*\*\*\*[ \t]+(?:(?:Add|Update|Delete)[ \t]+File|Move[ \t]+to):[ \t]*(.+)$/gm)].map((m) => m[1].trim());

// A Codex argv array runs without a shell: its elements are words, so quotes, spaces and empty strings inside them are data.
// Each word is flattened to a plain token for the shell-word rules; only the script after a shell's -c, -lc, -Command or /c
// is shell text and kept as it is.
// The shell may sit behind env, timeout, sudo or xargs, and its flags may be combined (-ec, -lic); the plain join of the
// words is checked as well, so a shell this misses still meets the rules (security recheck of #1641).
const SHELL_RUNNER = /(^|[\\/])((ba|z|da|k)?sh|pwsh|powershell|cmd)(\.exe)?$/i;
const SCRIPT_FLAG = /^(-[a-z]*c[a-z]*|-c(o(m(m(a(n(d)?)?)?)?)?)?|\/c)$/i;
export function argvCommand(argv) {
  const words = argv.map(text);
  const flat = (w) => w.replace(/[\s'"`\\$;&|<>()]/g, '_') || '_';
  const shell = words.findIndex((w) => SHELL_RUNNER.test(w));
  const at = shell < 0 ? -1 : words.findIndex((w, i) => i > shell && SCRIPT_FLAG.test(w));
  const flatWords = at < 0 ? words.map(flat).join(' ') : `${words.slice(0, at + 1).map(flat).join(' ')}\n${words.slice(at + 1).join(' ')}`;
  return `${flatWords}\n${words.join(' ')}`;
}

// Nesting deeper than text() should walk: checked with a loop, so a payload nested thousands deep blocks instead of
// overflowing the stack (a crash lets the call through).
const MAX_DEPTH = 50;
export function tooDeep(value) {
  const stack = [[value, 0]];
  while (stack.length) {
    const [v, depth] = stack.pop();
    if (!v || typeof v !== 'object') continue;
    if (depth > MAX_DEPTH) return true;
    for (const child of Object.values(v)) stack.push([child, depth + 1]);
  }
  return false;
}

// The host's own shell tools (the matchers of the hook wiring); a command field of any other tool is no command.
const SHELL_TOOLS = /^(Bash|PowerShell|shell|shell_command|exec_command|run_command)$/;
export function verdict(payload, { branch = /** @type {((dir?: string) => string) | undefined} */ (undefined), lifted = new Set() } = {}) {
  if (tooDeep(payload)) return block('long', `Nested deeper than ${MAX_DEPTH} levels: send flat arguments`);
  const { tool, input } = toolCall(payload);
  // Arguments parsed from text (call_mcp_tool) are measured again.
  if (tooDeep(input)) return block('long', `Nested deeper than ${MAX_DEPTH} levels: send flat arguments`);
  // The repair is let through: a write tool, or a Codex patch, whose every target is guard-config.json, and the plain git restore of it.
  const repairs = /^(apply_patch|ApplyPatch)$/.test(tool) ? patchPaths([input.patch, input.input, input.command].map(text).join('\n'))
    : WRITE_TOOLS.test(tool) ? writeTargets(input) : [];
  const restores = SHELL_TOOLS.test(tool) && /^git (checkout --|restore) scripts\/tooling\/guard-config\.json$/.test([input.command, input.CommandLine, input.cmd, input.chars].map(text).filter(Boolean).join('\n').trim());
  if (CONFIG.broken && !restores && !(repairs.length && repairs.every((f) => /(^|[\\/])guard-config\.json$/.test(f)))) {
    return block('config', 'Run git checkout -- scripts/tooling/guard-config.json, or write it back with the Write tool');
  }
  // Any MCP tool that merges; one that turns auto-merge on or off is blocked only when it turns it on.
  if (/^mcp__.*merge/i.test(tool) && (!/auto_?merge/i.test(tool) || input.enabled !== false)) return block(/auto_?merge/i.test(tool) ? 'autoMerge' : 'merge');
  // HK21: the model a spawn asks for (Claude Agent/Task model, Codex spawn_agent model, Antigravity invoke_subagent Model
  // and Subagents[].Model); a fork ignores it and runs on the parent's model (sessionVerdict). Never lifted.
  // A spawn that names no model (or inherit, default) runs on the session's: payload model, currentModel or sessionModel
  // (Codex, Antigravity). The Antigravity swarm tool spawns on add and switches its workers on model.
  if (SPAWN_TOOLS.test(tool) || (tool === 'swarm' && /^(add|model)$/i.test(text(input.action)))) {
    const fork = input.subagent_type === 'fork';
    const subs = Array.isArray(input.Subagents) ? input.Subagents.map((s) => parsed(s)) : [];
    const asked = fork ? [''] : (subs.length ? subs : [input]).map((s) => text(s?.Model || s?.model).trim());
    const session = [payload?.model, payload?.currentModel, payload?.sessionModel].map(text);
    if ((!fork && [input.model, input.Model, ...asked, ...subs.map((s) => s?.model)].some((m) => BANNED_MODEL.test(text(m))))
      || (asked.some((m) => /^(inherit|default)?$/i.test(m)) && session.some((m) => BANNED_MODEL.test(m)))) return block('model', '');
  }
  // Any MCP tool that sets a model (a scheduled task, a session) is the same escalation.
  if (/^mcp__/.test(tool) && BANNED_MODEL.test(text(input.model))) return block('model', '');
  // Whether CLAUDE_CODE_SUBAGENT_MODEL beats the model param is not verified (the Agent tool text says no), so a banned
  // value blocks every spawn.
  if ((tool === 'Agent' || tool === 'Task') && BANNED_MODEL.test(process.env.CLAUDE_CODE_SUBAGENT_MODEL ?? '')) {
    return block('model', '');
  }
  if (tool === 'Workflow' && Object.values(input).some(quotedModel)) return block('model', '');
  const patching = /^(apply_patch|ApplyPatch)$/.test(tool);
  // Every field a host may put a shell command in is checked, not the first one present (an empty decoy hides nothing):
  // Claude Code `command`, Antigravity `CommandLine`, Codex `cmd` or an argv array, Codex write_stdin `chars`.
  const command = patching ? '' : [input.command, input.CommandLine, input.cmd, input.chars]
    .map((v) => (Array.isArray(v) ? argvCommand(v) : text(v))).filter(Boolean).join('\n');
  // Antigravity's file tools name the argument `Path`, `TargetFile` (writes) or `AbsolutePath` (view_file). A Grep glob, and a Glob pattern, name files like a path does.
  const searchRoots = [input.path, input.Path].filter(Boolean).map(text);
  // Patch paths are relative to the folder Codex runs the patch in (payload cwd, or the tool's workdir): checked as written
  // and resolved. A shell command can run apply_patch too (Codex intercepts it), so its text is read for patch headers.
  const patchDir = resolve(text(payload?.cwd) || process.cwd(), text(input.workdir) || '.');
  const patchText = patching ? [input.patch, input.input, input.command, input.diff, input.content].map(text).join('\n')
    : [input.command, input.CommandLine, input.cmd, input.chars].map(text).join('\n');
  const patched = patchPaths(patchText).flatMap((p) => [p, resolve(patchDir, p)]);
  if (patching && !patched.length) return block('patchUnread');
  const paths = [input.file_path, ...searchRoots, input.TargetFile, input.AbsolutePath, input.notebook_path, input.relative_path, input.glob, tool === 'Glob' ? input.pattern : null, ...patched]
    .filter(Boolean).map(text);
  // Raw lengths first: nothing longer is normalized or matched.
  if (command.length + paths.reduce((sum, p) => sum + p.length, 0) > MAX_INSPECTED) {
    return block('long', `Over ${MAX_INSPECTED} characters: put long content in a file (Write tool) and pass its path`);
  }
  const targets = SERENA_WRITE.test(tool) ? [text(input.relative_path)] : WRITE_TOOLS.test(tool) && !patching ? writeTargets(input) : patched;
  for (const target of targets) {
    const file = plainPath(slashed(target));
    const hit = PROTECTED.find(([re]) => re.test(file))?.[1] ?? (payload?.transcript_path && file === slashed(text(payload.transcript_path)) ? 'transcript' : null);
    if (hit) return block(hit, hit === 'guardFile' ? GUARD_ADVICE : ASK);
  }
  if (isLong(command)) return block('long', 'Split the command into shorter ones');
  const commands = command ? [command, normalizeCommand(command)] : [];
  const cwd = String(payload?.cwd || process.env.CLAUDE_PROJECT_DIR || process.cwd());
  const agentCli = command ? agentCliHit(command) : null;
  if (agentCli === 'model') return block('model', '');
  const rule = command ? commandRuleHit(command, branch ?? currentBranch(payload), lifted, cwd) : null;
  if (rule && !LIFTABLE.has(rule)) return block(rule, { worktree: 'Run pnpm worktree:new <branch> [--base <ref>]; it prints the path', guardFile: GUARD_ADVICE, long: 'Split the command into shorter ones' }[rule] ?? ASK);
  const hit = NAME_RULES.find(([re]) => commands.some((text) => re.test(text)));
  if (hit) return block(hit[1]);
  const spellings = paths.flatMap((p) => [p, ...plainPieces(p)]);
  if (spellings.some((p) => SECRET_FILE.test(p))) return block('secretFile');
  if (paths.some((p) => OTHER_SPELLING.test(p))) return block('otherSpelling', `Use the long path. ${ASK}`);
  // A relative Glob pattern starts from the Glob path when one is given.
  const roots = searchRoots.map((p) => searchRoot(p, cwd));
  const patternRoot = tool === 'Glob' && input.pattern ? globRoot(String(input.pattern)) : '';
  if (patternRoot) roots.push(searchRoot(patternRoot, roots[0] ?? cwd));
  if (SEARCH_TOOLS.test(tool) && roots.some((p) => CREDENTIAL_ROOT.test(p))) return block('search', `Search a project folder instead. ${ASK}`);
  // Last rules: decide() lifts them, so they must not hide any rule above (hold once per owner line, CLI while it stands).
  if (rule) return block(rule, rule === 'hold' ? HOLD_ADVICE : ASK);
  if (agentCli && !lifted.has('cli')) return block('cli', 'Do the work in this session, or ask the owner to type the line "duyệt gọi CLI"');
  return null;
}

// Where every hook keeps its session files: .tmp/hooks of the project (projectRoot).
export const stateDir = (payload, root = projectRoot(payload)) => join(root, '.tmp', 'hooks');
// One line of a .tmp/hooks log; logging never blocks.
export function logLine(payload, name, line) {
  try {
    mkdirSync(stateDir(payload), { recursive: true });
    appendFileSync(join(stateDir(payload), name), `${new Date().toISOString()}\t${payload?.session_id ?? ''}\t${line}\n`);
  } catch { /* the hook goes on */ }
}

// A hook that failed: logged to .tmp/hooks/hook-errors.log and returned as a reminder; the call goes through (HK1-HK3 pass with a warning).
export function hookFailed(code, error, payload) {
  const text = hookMessage(code, MESSAGES.hookError, `${code}: ${String(error?.message ?? error).split('\n')[0]}`);
  logLine(payload, 'hook-errors.log', `${code}\t${text}`);
  return text;
}

// The model frontmatter of the agent definition <type>.md, project agents first; '' when none. A plugin agent (plugin:name)
// is not looked up: it falls back to CLAUDE_CODE_SUBAGENT_MODEL, then the parent's model.
const CONFIG_DIR = () => process.env.CLAUDE_CONFIG_DIR || join(homedir(), '.claude');
// The frontmatter of a Markdown file ('' when it has none), or undefined when the file cannot be read.
function frontOf(file) {
  try { return readFileSync(file, 'utf8').replace(/^\uFEFF/, '').match(/^---\r?\n([\s\S]*?)\r?\n---/)?.[1] ?? ''; } catch { return undefined; }
}
// The model a frontmatter sets, '' when none. Every model line counts as written (a comment, quotes or a quoted key do
// not hide a banned name).
function frontModel(head) {
  const lines = head.split(/\r?\n/).filter((l) => /^["']?model["']?\s*:/.test(l));
  const banned = lines.find((l) => BANNED_MODEL.test(l));
  if (banned) return banned.trim();
  return (lines[0] ?? '').replace(/^["']?model["']?\s*:/, '').replace(/#.*$/, '').trim().replace(/^["']|["']$/g, '');
}
function agentModel(type, root) {
  if (!/^[\w-]+$/.test(type)) return '';
  for (const dir of [join(root, '.claude', 'agents'), join(CONFIG_DIR(), 'agents')]) {
    const model = frontModel(frontOf(join(dir, `${type}.md`)) ?? '');
    if (model) return model;
  }
  return '';
}
// The model of the caller's latest turn, read from its own transcript; '' when unreadable.
async function parentModel(payload) {
  try {
    const { latestModel, ownTranscript } = await import('./hooks/transcript.mjs');
    return ownTranscript(payload) ? latestModel(ownTranscript(payload)) : '';
  } catch { return ''; }
}

// HK11 (Workflow), HK21 for a Claude Code spawn that names no model, HK16 (ponytail) need more than this file: loaded on
// demand from ./hooks/. Returns { block } or {}.
export async function sessionVerdict(payload) {
  const { tool, input } = toolCall(payload);
  // A spawn runs on: the model param (checked in verdict()), else its agent file, else CLAUDE_CODE_SUBAGENT_MODEL, else the
  // parent's model (the Agent tool's own order); a fork and model: inherit always take the parent's, read from the caller's
  // own transcript. Unreadable: allow.
  // start_session: a fork, or a fresh session with no model, runs on the caller's model.
  if (tool === 'Agent' || tool === 'Task' || tool === START_SESSION) {
    const fork = input.subagent_type === 'fork' || input.context === 'fork';
    let model = fork ? '' : text(input.model) || (tool === START_SESSION ? ''
      : agentModel(text(input.subagent_type), projectRoot(payload)) || process.env.CLAUDE_CODE_SUBAGENT_MODEL || '');
    if (!model || model === 'inherit') model = await parentModel(payload);
    if (BANNED_MODEL.test(model)) return { block: block('model', '') };
  }
  // A skill runs on: the Skill call's model, else its SKILL.md frontmatter model, else CLAUDE_CODE_SUBAGENT_MODEL, else the
  // parent's when it runs as a fork (context: fork). SKILL.md is looked up in .claude/skills of the project, of the main
  // checkout and of the user; a plugin skill (plugin:name) by its name.
  if (tool === 'Skill') {
    const name = text(input.skill).split(':').pop() ?? '';
    const root = workRoot(payload);
    const head = !/^[\w-]+$/.test(name) ? '' : [join(root, '.claude'), join(mainCheckout(root), '.claude'), CONFIG_DIR()]
      .map((dir) => frontOf(join(dir, 'skills', name, 'SKILL.md'))).find((h) => h !== undefined) ?? '';
    let model = text(input.model) || frontModel(head) || process.env.CLAUDE_CODE_SUBAGENT_MODEL || '';
    if ((!model || model === 'inherit') && /^context\s*:\s*["']?fork\b/m.test(head)) model = await parentModel(payload);
    if (BANNED_MODEL.test(model)) return { block: block('model', '') };
  }
  // The first edit of a file that is not *.md (Claude Code, Codex write tools).
  const patching = /^(apply_patch|ApplyPatch)$/.test(tool);
  const targets = SERENA_WRITE.test(tool) ? [text(input.relative_path)] : !WRITE_TOOLS.test(tool) ? []
    : patching ? patchPaths([input.patch, input.input, input.command].map(text).join('\n')) : writeTargets(input);
  // Antigravity names its transcript transcriptPath.
  const transcript = payload?.transcript_path || payload?.transcriptPath;
  if (transcript && targets.some((f) => f && !/\.md$/i.test(f))) {
    try {
      const { ponytailVerdict } = await import('./hooks/ponytail-ultra.mjs');
      const reason = ponytailVerdict({ ...payload, transcript_path: transcript });
      if (reason) return { block: reason };
    } catch { /* HK16 fails open */ }
  }
  // HK23: the first edit of a heavy-tier file waits for a handoff note of its branch (scripts/tooling/handoff.mjs).
  if (targets.some(Boolean)) {
    try {
      const heavy = typeof CONFIG.heavy === 'string' ? new RegExp(CONFIG.heavy, 'i') : null;
      const [{ isHeavyFile }, { gateReason }] = await Promise.all([
        heavy ? { isHeavyFile: (/** @type {string} */ f) => heavy.test(f) } : import('../docs/agents-rules.mjs'),
        import(/^\.\/hooks\/[\w-]+\.mjs$/.test(String(CONFIG.handoffGate)) ? CONFIG.handoffGate : './handoff.mjs'),
      ]);
      const save = typeof CONFIG.handoffSave === 'string' ? CONFIG.handoffSave : 'node scripts/tooling/handoff.mjs save --done "<what is done>" --next "<next step>"';
      // The plain spelling Windows opens (trailing dots and spaces cut), so auth.rs. is auth.rs.
      const reason = targets.filter(Boolean).map((f) => gateReason(plainPath(slashed(f)), text(payload?.cwd) || process.cwd(), isHeavyFile)).find(Boolean);
      if (reason) return { block: hookMessage('HK23', MESSAGES.handoff, `${reason}; run ${save} in that worktree, then edit again`) };
    } catch { /* HK23 fails open */ }
  }
  if (tool === 'Workflow') {
    try {
      const [{ ownerMessageIn }, { ultracodeVerdict }] = await Promise.all([import('./hooks/transcript.mjs'), import('./hooks/ultracode.mjs')]);
      return { block: ultracodeVerdict(ownerMessageIn(payload.transcript_path)) };
    } catch (error) {
      // HK11 is the one hook that blocks when it fails: CI cannot see a Workflow run (design question 6).
      return { block: hookMessage('HK11', `${MESSAGES.hk11Error} (${String(error?.message ?? error).split('\n')[0]})`, 'Ask the owner to write "dùng ultracode" again, or work without the Workflow tool') };
    }
  }
  return {};
}

// Liftable rules: HK3 hold once per owner message with its line, HK3 visibility while the owner's latest message asks for
// it (hooks/visibility.mjs), HK22 CLI from the owner's line until a later line takes it back.
const LIFTS = ['hold', 'visibility', 'cli'];
async function ownerGrant(key, payload) {
  const transcript = await import('./hooks/transcript.mjs');
  const file = payload.transcript_path;
  if (key === 'cli') return transcript.ownerLineIn(file, CLI_LINES) === CLI_LINES[0] ? {} : null;
  const owner = transcript.ownerMessageIn(file);
  if (key === 'visibility') return (await import('./hooks/visibility.mjs')).visibilityAllowed(owner) ? {} : null;
  if (!owner || !owner.split('\n').some((l) => l.trim().normalize('NFC').toLowerCase() === HOLD_LINE)) return null;
  // The approval is named after the owner's record (its uuid), kept in the project's git common dir, where every
  // worktree sees it and standing in another repository does not reuse it.
  const record = transcript.fromTail(file, (records) => {
    const marked = records.some((r) => r?.origin);
    for (let i = records.length - 1; i >= 0; i--) if (transcript.isOwnerMessage(records[i], marked)) return records[i];
    return undefined;
  });
  const id = String(record?.uuid ?? record?.timestamp ?? createHash('sha256').update(owner).digest('hex')).replace(/[^\w-]/g, '_').slice(0, 80);
  let dir = stateDir(payload);
  try {
    dir = join(execFileSync('git', ['rev-parse', '--path-format=absolute', '--git-common-dir'], { cwd: process.env.CLAUDE_PROJECT_DIR || SCRIPT_CLONE, encoding: 'utf8', timeout: 3000, stdio: ['ignore', 'pipe', 'ignore'] }).trim(), 'agent-guard');
  } catch { /* not a repository: .tmp/hooks */ }
  const mark = join(dir, `hold-${id}`);
  return existsSync(mark) ? null : { mark };
}

// The answer for one payload: { stdout, stderr, exitCode } in the caller's format. `check` is the rule set (tests replace
// it to make it fail).
export async function decide(payload, { check = verdict, provider = '' } = {}) {
  let note = '';
  let reason = null;
  // Owner grants lift one rule at a time; the rules then run again without it, so a lift hides nothing (at most 3 rounds).
  const lifted = new Set();
  let spend = null;
  for (;;) {
    // A guard that fails lets the call through with a reminder (docs/hooks.md, Khi hook lỗi).
    try {
      reason = check(payload, { lifted });
    } catch (error) {
      reason = null;
      note = hookFailed('HK1', error, payload);
      break;
    }
    const key = reason ? LIFTS.find((k) => reason.startsWith(`${MESSAGES[k]}.`)) : undefined;
    if (!key || lifted.has(key) || !payload?.transcript_path) break;
    let grant = null;
    try { grant = await ownerGrant(key, payload); } catch { /* unreadable transcript: keep the block */ }
    if (!grant) break;
    lifted.add(key);
    spend = grant.mark ?? spend;
  }
  // Rules of one repository only (guard-config.json modules.pwRules): hooks/pw-rules.mjs, same verdict shape. The path is no
  // literal import, because a repository without that file (TruongThinh-Website) pins this guard's import closure.
  if (!reason && enabled('pwRules', false)) {
    try {
      const { pwVerdict } = await import(new URL('./hooks/pw-rules.mjs', import.meta.url).href);
      reason = await pwVerdict(payload);
    } catch (error) {
      note ||= hookFailed('PW', error, payload);
    }
  }
  if (!reason && (payload?.tool_name || payload?.toolCall)) reason = (await sessionVerdict(payload)).block ?? null;
  // A hold approval is spent only by a call that goes through; a used one blocks again.
  if (!reason && spend) {
    try {
      mkdirSync(dirname(spend), { recursive: true });
      writeFileSync(spend, '', { flag: 'wx' });
    } catch { reason = block('hold', HOLD_ADVICE); }
  }
  if (payload?.toolCall) {
    const answer = reason ? { decision: 'deny', reason } : { decision: 'allow', ...(note && { reason: note }) };
    return { stdout: JSON.stringify(answer), stderr: '', exitCode: 0 };
  }
  if (reason && provider === 'codex') {
    const answer = { decision: 'block', reason, hookSpecificOutput: { hookEventName: 'PreToolUse', permissionDecision: 'deny', permissionDecisionReason: reason } };
    return { stdout: JSON.stringify(answer), stderr: '', exitCode: 0 };
  }
  if (reason) return { stdout: '', stderr: reason, exitCode: 2 };
  // No permissionDecision: "allow" would skip the owner's permission prompt; the reminder only adds context.
  const stdout = note ? JSON.stringify({ hookSpecificOutput: { hookEventName: 'PreToolUse', additionalContext: note } }) : '';
  return { stdout, stderr: '', exitCode: 0 };
}

// Not a top-level await: the modules of ./hooks/ import this file, so it must finish loading before main() imports them.
async function main() {
  let raw = '';
  for await (const chunk of process.stdin) raw += chunk;
  let payload = null;
  try { payload = JSON.parse(raw || 'null'); } catch { /* unreadable payload: allow */ }
  const provider = process.argv.includes('--provider') ? process.argv[process.argv.indexOf('--provider') + 1] : '';
  const { stdout, stderr, exitCode } = await decide(payload, { provider });
  if (stdout) process.stdout.write(stdout);
  if (stderr) process.stderr.write(stderr);
  process.exitCode = exitCode;
}
if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) main();
