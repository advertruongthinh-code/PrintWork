// scripts/tooling/uses.mjs lists every line naming a symbol. The shapes below are the ones Graphify and Serena missed.
import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { findUses, globRegex, report } from '../../scripts/tooling/uses.mjs';

for (const name of Object.keys(process.env)) if (name.startsWith('GIT_')) delete process.env[name];

function repo(t, files) {
  const cwd = mkdtempSync(join(tmpdir(), 'pw-uses-'));
  t.after(() => rmSync(cwd, { recursive: true, force: true }));
  for (const [file, text] of Object.entries(files)) {
    mkdirSync(dirname(join(cwd, file)), { recursive: true });
    writeFileSync(join(cwd, file), text);
  }
  execFileSync('git', ['init', '-q'], { cwd });
  return cwd;
}
const at = (hits) => hits.map((h) => `${h.file}:${h.line}`).sort();

test('Rust: serde string, macro, cfg and new files are code; ignored files and longer names are left out', (t) => {
  const cwd = repo(t, {
    '.gitignore': 'target/\n',
    'target/x.rs': 'parse_sid();\n',
    'server/a.rs': '/// parse_sid reads a SID.\npub fn parse_sid(s: &str) -> Sid {}\n',
    'server/b.rs': '#[serde(deserialize_with = "crate::a::parse_sid")]\n#[cfg(target_os = "linux")]\nuse a::parse_sid;\nroute!(get, parse_sid);\nparse_sids();\n',
    'docs/domain.md': '---\r\nstatus: approved\r\nsource:\r\n  - server/**\r\n---\r\n- server/z.rs\r\n`parse_sid`\r\n',
    'docs/designs/other.md': '---\nsource:\n  - client/**\n---\nparse_sid\n',
  });
  const uses = findUses('parse_sid', { cwd });
  assert.deepEqual(at(uses.code), ['server/a.rs:2', 'server/b.rs:1', 'server/b.rs:3', 'server/b.rs:4']);
  assert.deepEqual(at(uses.comments), ['server/a.rs:1']);
  assert.deepEqual(uses.docs.map((d) => [d.file, d.owns]).sort(), [['docs/designs/other.md', false], ['docs/domain.md', true]]);
  const text = report('parse_sid', uses);
  assert.match(text, /^CODE 4 lines, 2 files\n/);
  assert.match(text, /2 {2}\[def\] pub fn parse_sid/);
  assert.match(text, /DOCS 2 files\n {2}\[source\] docs\/domain\.md: 7\n/);
  assert.match(text, /\nCOMMENTS 1: server\/a\.rs:1\n/);
  // A path narrows the code, not the documents; a run from a subfolder still reads the whole repository.
  const narrowed = findUses('parse_sid', { cwd: join(cwd, 'docs'), paths: ['../server/b.rs'] });
  assert.deepEqual([at(narrowed.code).length, narrowed.comments.length, narrowed.docs.filter((d) => d.owns).length], [3, 0, 1]);
  assert.deepEqual(at(findUses('parse_sid', { cwd: join(cwd, 'docs') }).code), at(uses.code));
});

test('XAML sets a dependency property without its suffix; the short name is searched in *.xaml only', (t) => {
  const cwd = repo(t, {
    'client/Row.cs': 'public static readonly DependencyProperty IsOpenProperty =\n    Register("IsOpen");\n',
    'client/Loc.cs': 'public sealed class LocExtension : MarkupExtension\n',
    'client/View.xaml': '<Grid c:Row.IsOpen="True"\r\n      Text="{res:Loc Title}" />\r\n<!-- IsOpen is off -->\r\n<!-- a --><Grid c:Row.IsOpen="False" />\r\n',
  });
  const uses = findUses('IsOpenProperty', { cwd });
  assert.deepEqual(at(uses.code), ['client/Row.cs:1', 'client/View.xaml:1', 'client/View.xaml:4']);
  assert.deepEqual(at(uses.comments), ['client/View.xaml:3']);
  assert.match(report('IsOpenProperty', uses), /^CODE 3 lines, 2 files \(also IsOpen in \*\.xaml\)/);
  assert.deepEqual(at(findUses('LocExtension', { cwd }).code), ['client/Loc.cs:1', 'client/View.xaml:2']);
  const short = findUses('IsOpen', { cwd });
  assert.deepEqual(at(short.code), ['client/Row.cs:2', 'client/View.xaml:1', 'client/View.xaml:4']);
  assert.match(report('IsOpen', short), /XAML name of IsOpenProperty: run uses on that name too/);
});

test('reads a tracked file that matches .gitignore, whatever colour and column settings Git has', (t) => {
  const cwd = repo(t, { '.gitignore': 'gen/\n', 'gen/a.cs': 'Foo();\n', 'b.cs': '// Foo\nFoo();\n' });
  const git = (...args) => execFileSync('git', args, { cwd });
  git('add', '-f', 'gen/a.cs');
  git('config', 'color.ui', 'always');
  git('config', 'grep.column', 'true');
  const uses = findUses('Foo', { cwd });
  assert.deepEqual([at(uses.code), at(uses.comments)], [['b.cs:2', 'gen/a.cs:1'], ['b.cs:1']]);
});

test('only whole-line comments leave CODE: attributes, directives and code around a comment stay', (t) => {
  const code = {
    'a.rs': ['#[derive(Total)]', '#![allow(Total)]', '/* why */ let x = Total;', '    * Total'],
    'a.cs': ['#if Total', '#region Total', '/* a */ Total(); /* b */', 'x = 1; // Total'],
    'a.ps1': ['Total # note'],
    'a.css': ['#Total { color: red }'],
  };
  const comments = { 'b.rs': ['// Total', '/// Total', '//! Total', '/* Total */'], 'b.ps1': ['# Total'], 'b.yml': ['  # Total'], Dockerfile: ['# Total'], '.githooks/pre-push': ['# Total'], 'b.csproj': ['<!-- Total -->'] };
  const lines = (set) => Object.entries(set).flatMap(([file, list]) => list.map((_, i) => `${file}:${i + 1}`)).sort();
  const cwd = repo(t, Object.fromEntries(Object.entries({ ...code, ...comments }).map(([file, list]) => [file, `${list.join('\n')}\n`])));
  const uses = findUses('Total', { cwd });
  assert.deepEqual(at(uses.code), lines(code));
  assert.deepEqual(at(uses.comments), lines(comments));
});

test('[def] marks Rust and C# definitions, not calls', (t) => {
  const def = {
    'a.rs': ['pub struct Foo {', 'enum Foo {', 'pub(crate) trait Foo {', 'pub async fn Foo<T>(', 'type Foo = u8;', 'const Foo: u8 = 1;', 'static mut Foo: u8 = 1;', 'mod Foo {', 'macro_rules! Foo {'],
    'a.cs': ['public sealed class Foo<T>', 'internal readonly record struct Foo(int A);', 'public interface Foo', 'public async Task<List<int>> Foo(int a)', 'Task Foo(string a, CancellationToken b);',
      '(int A, string B) Foo();', '[Test] public void Foo()', 'public string? Foo { get; set; }', 'public event EventHandler<int>? Foo;', 'private const string Foo = "a";', 'byte[] Foo<T>(T a);'],
  };
  const use = {
    'b.rs': ['let a = Foo(1);', 'return Foo(1);', 'impl Foo {'],
    'b.cs': ['return Foo(1);', 'await Foo(1);', 'throw new Foo(1);', 'else Foo(1);', 'Foo(1);', 'var a = Foo(1);', 'public int Bar(Foo a)', 'static x => Foo(1)', 'public Bar() : this(Foo) {}'],
  };
  const cwd = repo(t, Object.fromEntries(Object.entries({ ...def, ...use }).map(([file, list]) => [file, `${list.join('\n')}\n`])));
  const { code } = findUses('Foo', { cwd });
  assert.equal(code.length, [...Object.values(def), ...Object.values(use)].flat().length);
  assert.deepEqual(code.filter((h) => h.def).map((h) => h.text).sort(), Object.values(def).flat().sort());
});

test('source: globs mean what test-spec-sync.ps1 says they mean', () => {
  assert.ok(globRegex('a/**').test('a/b/.c'));
  assert.ok(globRegex('a/**/*.rs').test('a/x.rs'));
  assert.ok(globRegex('a/T*.cs').test('a/Thumb.cs'));
  assert.ok(!globRegex('a/*.rs').test('a/b/x.rs'));
  assert.ok(!globRegex('a/x.rs').test('a/xrrs'));
});

test('command: a generic name is searched bare, counts replace lines over the limit, a wrong path or folder is an error', (t) => {
  const cwd = repo(t, { 'a.cs': `public class Save<T> {}\n${'new Save<int>();\n'.repeat(150)}` });
  const run = (...args) => spawnSync(process.execPath, [fileURLToPath(new URL('../../scripts/tooling/uses.mjs', import.meta.url)), ...args], { cwd, encoding: 'utf8' });
  assert.match(run('Save<T>').stdout, /^CODE 151 lines, 1 files\n {2}\[def\] a\.cs: 151\nOver 150 lines/);
  assert.match(run('Nothing').stdout, /^CODE 0 lines, 0 files\nDOCS 0 files/);
  assert.match(run('Store.Save').stdout, /^CODE 0 lines, 0 files\nNo line has "Store\.Save" as written: search the bare name Save\n/);
  for (const path of ['no/such', 'A.cs', 'no/*.cs']) assert.match(run('Save', path).stderr, /no file matches the path/, path);
  assert.throws(() => findUses('Save', { cwd: tmpdir() }), /not a git repository/);
  assert.equal(run().status, 2);
});
