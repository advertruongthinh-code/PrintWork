#!/usr/bin/env node
// Every line that names a symbol or file: text search first, because Graphify and Serena miss XAML, serde strings and
// cfg(linux) code (23 of 28 files on 10 hard cases, text search 28; 2026-12-22). Same command as in TruongThinh-Website.
// node scripts/tooling/uses.mjs <name> [path...]
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';

const MAX_LINES = 150;
// Whole-line comments only, and code when in doubt: `* x` can continue a Rust or C# expression, so it is not a comment.
const SLASH = /^\s*(\/\/|\/\*(?!.*\*\/\s*\S))/;
const HASH = /^\s*#/;
const MARKUP = /^\s*<!--(?!.*-->\s*\S)/;
const commentStyle = (file) => (/\.(xaml|html|csproj|props|config|manifest|resx)$/.test(file) ? MARKUP
  : /\.(sh|ps1|py|ya?ml|toml)$|(^|\/)Dockerfile$|^\.githooks\//.test(file) ? HASH : SLASH);
const isComment = ({ file, text }) => commentStyle(file).test(text);

const escape = (text) => text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
const KEYWORDS = 'class|struct|enum|record|interface|trait|fn|type|const|static(?:\\s+mut)?|function|def';
const MODIFIERS = 'public|private|protected|internal|static|readonly|const|override|virtual|abstract|sealed|async|partial|extern|unsafe|new|event|delegate|required|volatile';
const NOT_A_TYPE = 'return|await|new|throw|else|do|case|in|is|as|and|or|not|when|where|select|orderby|by|on|equals|out|ref|goto';
const TYPE = `(?!(?:${NOT_A_TYPE})\\b)(?:[\\w.:]+(?:<.*>)?|\\([^()]*,.*\\))(?:\\[[\\],]*|[?*])*`;
// shortcut: a C# member split over lines before its name gets no [def], use Serena find_symbol when that matters.
function definition(name) {
  const n = `${escape(name)}(?!\\w)`;
  const keyword = new RegExp(`\\b(?:${KEYWORDS})\\s+${n}`);
  // C# members: with a modifier any member, without one only a method (interface members), so `return Name(` is a call.
  const member = new RegExp(`^\\s*(?:\\[[^\\]]*\\]\\s*)*(?:(?:(?:${MODIFIERS})\\s+)+${TYPE}\\s+${n}\\s*(?:[<({;=]|$)|${TYPE}\\s+${n}\\s*(?:<[^>]*>)?\\()`);
  return ({ file, text }) => keyword.test(text) || (/\.cs?$/.test(file) && member.test(text));
}

// The name XAML uses: IsRowOpenProperty is set as IsRowOpen, LocExtension as {res:Loc ...}.
export const xamlName = (name) => /^(\w+)(?:Property|Extension)$/.exec(name)?.[1];

// The `source:` globs of a spec, read the way test-spec-sync.ps1 reads them.
function sourceGlobs(root, file) {
  if (!/^docs\/(designs\/)?[^/]+\.md$/.test(file)) return [];
  const front = /^---\r?\n([\s\S]*?)\r?\n---\r?\n/.exec(readFileSync(join(root, file), 'utf8').replace(/^\uFEFF/, ''))?.[1] ?? '';
  const list = /^source:[ \t]*\r?\n((?:[ \t]*- .+(?:\r?\n|$))+)/m.exec(front)?.[1] ?? '';
  return list.split(/\r?\n/).map((line) => line.replace(/^\s*-\s*/, '').trim()).filter(Boolean);
}
const WILDCARD = { '**/': '(?:.+/)?', '**': '.*', '*': '[^/]*', '?': '[^/]' };
export const globRegex = (glob) => new RegExp(`^${glob.replace(/\*\*\/|\*\*|[*?]|[^*?]+/g, (part) => WILDCARD[part] ?? escape(part))}$`);

function byFile(hits) {
  const files = new Map();
  for (const hit of hits) files.set(hit.file, [...(files.get(hit.file) ?? []), hit]);
  return files;
}

// { code, comments, docs }: hits { file, line, text, def }; docs are Markdown files { file, lines, owns }, owns = its
// `source:` globs cover a file that defines the name. Reads tracked and new files, never the ones Git ignores.
export function findUses(name, { cwd = process.cwd(), paths = [] } = {}) {
  const git = (args) => execFileSync('git', args, { cwd, encoding: 'utf8', maxBuffer: 1 << 28, stdio: ['ignore', 'pipe', 'pipe'] });
  const root = git(['rev-parse', '--show-toplevel']).trim();
  const short = xamlName(name);
  let out = '';
  try {
    out = git(['grep', '--untracked', '--full-name', '-InwFz', ...[name, short].filter(Boolean).flatMap((s) => ['-e', s]), '--', ...(paths.length ? paths : [':/'])]);
  } catch (error) {
    if (error.status !== 1) throw error; // 1 = no match
  }
  const full = new RegExp(`(?<!\\w)${escape(name)}(?!\\w)`);
  const defines = definition(name);
  const hits = [...out.matchAll(/^([^\0\n]+)\0(\d+)[\0:](.*)$/gm)]
    .map(([, file, line, text]) => ({ file, line: Number(line), text }))
    .filter((h) => !short || h.file.endsWith('.xaml') || full.test(h.text));
  const comments = [], code = [], markdown = [];
  for (const h of hits) (h.file.endsWith('.md') ? markdown : isComment(h) ? comments : code).push({ ...h, def: defines(h) });
  const defining = new Set(code.filter((h) => h.def).map((h) => h.file));
  const docs = [...byFile(markdown)].map(([file, list]) => ({
    file, lines: list.map((h) => h.line), owns: sourceGlobs(root, file).map(globRegex).some((re) => [...defining].some((d) => re.test(d))),
  }));
  return { code, comments, docs };
}

export function report(name, { code, comments, docs }) {
  const files = byFile(code);
  const short = xamlName(name);
  const out = [`CODE ${code.length} lines, ${files.size} files${short ? ` (also ${short} in *.xaml)` : ''}`];
  const long = code.length > MAX_LINES;
  for (const [file, list] of files) {
    if (long) out.push(`  ${list.some((h) => h.def) ? '[def] ' : ''}${file}: ${list.length}`);
    else out.push(file, ...list.map((h) => `  ${h.line}  ${h.def ? '[def] ' : ''}${h.text.trim().slice(0, 160)}`));
  }
  if (long) out.push(`Over ${MAX_LINES} lines, so only counts: add a path, or use Serena find_referencing_symbols to tell which ones are this symbol.`);
  if (comments.length) out.push(`COMMENTS ${comments.length}: ${comments.map((h) => `${h.file}:${h.line}`).join(', ')}`);
  out.push(`DOCS ${docs.length} files`, ...[...docs].sort((a, b) => Number(b.owns) - Number(a.owns)).map((d) => `  ${d.owns ? '[source] ' : ''}${d.file}: ${d.lines.join(', ')}`));
  return out.join('\n');
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const [arg = '', ...paths] = process.argv.slice(2);
  const name = arg.replace(/<.*/, ''); // Foo<T> is written Foo<Bar> where it is used
  // git grep answers "no match" for a path that does not exist, which reads as "nobody uses it".
  const missing = paths.filter((path) => !/[*?[:]/.test(path) && !existsSync(path));
  if (!name || name.startsWith('-') || missing.length) {
    console.error(missing.length ? `no such path: ${missing.join(', ')}` : 'usage: node scripts/tooling/uses.mjs <name> [path...]');
    process.exit(2);
  }
  console.log(report(name, findUses(name, { paths })));
}
