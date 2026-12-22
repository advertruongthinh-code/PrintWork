#!/usr/bin/env node
// Every line that names a symbol or file: text search first, because Graphify and Serena miss XAML, serde strings and
// cfg(linux) code (23 of 28 files on 10 hard cases, text search 28; 2026-12-22). Same command as in TruongThinh-Website.
// node scripts/tooling/uses.mjs <name> [path...]
import { execFileSync } from 'node:child_process';
import { readFileSync, realpathSync } from 'node:fs';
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
const KEYWORDS = 'class|struct|enum|record|interface|trait|fn|type|const|static(?:\\s+mut)?|mod|union|macro_rules!|function|def';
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

// { code, comments, docs, related }: hits { file, line, text, def }; docs are Markdown files { file, lines, owns }, owns =
// its `source:` globs cover a file that defines the name; related = NameProperty or NameExtension defined in C#.
// `paths` narrow code and comments, never docs. Reads tracked and new files, never the ones Git ignores.
export function findUses(name, { cwd = process.cwd(), paths = [] } = {}) {
  const git = (args) => execFileSync('git', args, { cwd, encoding: 'utf8', maxBuffer: 1 << 28, stdio: ['ignore', 'pipe', 'pipe'] });
  const root = git(['rev-parse', '--show-toplevel']).trim();
  const inPaths = new Set(paths.flatMap((path) => {
    const files = git(['ls-files', '-coz', '--exclude-standard', '--full-name', '--', path]).split('\0').filter(Boolean);
    // An empty answer would read as "nobody uses it"; Git paths are case-sensitive on Windows too.
    if (!files.length) throw new Error(`no file matches the path ${path}`);
    return files;
  }));
  const short = xamlName(name);
  const longer = ['Property', 'Extension'].map((suffix) => name + suffix);
  const grep = (...flags) => {
    try {
      return git(['grep', ...flags, '--no-color', '--no-column', '--full-name', '-InwFz', ...[name, short, ...longer].filter(Boolean).flatMap((s) => ['-e', s]), '--', ':/']);
    } catch (error) {
      if (error.status !== 1) throw error; // 1 = no match
      return '';
    }
  };
  // Twice: --untracked alone skips a tracked file that matches .gitignore.
  const lines = [...new Set(`${grep()}${grep('--untracked')}`.split('\n'))].join('\n');
  const full = new RegExp(`(?<!\\w)${escape(name)}(?!\\w)`);
  const all = [...lines.matchAll(/^([^\0\n]+)\0(\d+)[\0:](.*)$/gm)].map(([, file, line, text]) => ({ file, line: Number(line), text }));
  const defines = definition(name);
  const code = [], comments = [], markdown = [];
  for (const h of all.filter((h) => full.test(h.text) || (short && h.file.endsWith('.xaml') && new RegExp(`(?<!\\w)${short}(?!\\w)`).test(h.text)))) {
    (h.file.endsWith('.md') ? markdown : isComment(h) ? comments : code).push({ ...h, def: defines(h) });
  }
  const defining = [...new Set(code.filter((h) => h.def).map((h) => h.file))];
  const docs = [...byFile(markdown)].map(([file, list]) => ({
    file, lines: list.map((h) => h.line), owns: sourceGlobs(root, file).map(globRegex).some((re) => defining.some((d) => re.test(d))),
  }));
  const wanted = (h) => !paths.length || inPaths.has(h.file);
  const related = longer.filter((s) => all.some((h) => h.file.endsWith('.cs') && !isComment(h) && definition(s)(h)));
  return { code: code.filter(wanted), comments: comments.filter(wanted), docs, related };
}

export function report(name, { code, comments, docs, related }) {
  const files = byFile(code);
  const short = xamlName(name);
  const out = [`CODE ${code.length} lines, ${files.size} files${short ? ` (also ${short} in *.xaml)` : ''}`];
  const long = code.length > MAX_LINES;
  const bare = name.split(/\.|::|\//).pop();
  if (!code.length && bare !== name) out.push(`No line has "${name}" as written: search the bare name ${bare}`);
  if (related.length) out.push(`XAML name of ${related.join(', ')}: run uses on that name too`);
  for (const [file, list] of files) {
    if (long) out.push(`  ${list.some((h) => h.def) ? '[def] ' : ''}${file}: ${list.length}`);
    else out.push(file, ...list.map((h) => `  ${h.line}  ${h.def ? '[def] ' : ''}${h.text.trim().slice(0, 160)}`));
  }
  if (long) out.push(`Over ${MAX_LINES} lines, so only counts: add a path, or use Serena find_referencing_symbols to tell which ones are this symbol.`);
  if (comments.length) out.push(`COMMENTS ${comments.length}: ${comments.map((h) => `${h.file}:${h.line}`).join(', ')}`);
  out.push(`DOCS ${docs.length} files`, ...[...docs].sort((a, b) => Number(b.owns) - Number(a.owns)).map((d) => `  ${d.owns ? '[source] ' : ''}${d.file}: ${d.lines.join(', ')}`));
  return out.join('\n');
}

if (process.argv[1] && import.meta.url === pathToFileURL(realpathSync(process.argv[1])).href) {
  const [arg = '', ...paths] = process.argv.slice(2);
  const name = arg.replace(/<.*/, ''); // Foo<T> is written Foo<Bar> where it is used
  if (!name || name.startsWith('-')) {
    console.error('usage: node scripts/tooling/uses.mjs <name> [path...]');
    process.exit(2);
  }
  console.log(report(name, findUses(name, { paths })));
}
