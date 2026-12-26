// Samples for scripts/tooling/webui-compat-rules.mjs: each bad one must be refused, each good one must pass.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { cpSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { checkSource } from '../../scripts/tooling/webui-compat-rules.mjs';

const BAD = {
  '.js': [
    ['rows.with(0, x)', /Chrome 110/],
    ['rows?.with?.(0, x)', /Chrome 110/],
    ['rows.toSorted()', /Chrome 110/],
    ['rows.findLast(f)', /ES2020/],
    ['Array.fromAsync(it)', /Chrome 121/],
    ['Object.groupBy(rows, f)', /Chrome 117/],
    ['Promise.withResolvers()', /Chrome 119/],
    ['URL.canParse(u)', /Chrome 120/],
    ['a.union(b)', /Chrome 122/],
    ['a.isSubsetOf(b)', /Chrome 122/],
    ['a.isDisjointFrom(b)', /Chrome 122/],
    ['el.showPopover()', /Chrome 114/],
    ['const re = /[\\p{L}--[a-z]]/v;', /v flag/],
    ['return /a"b/giv.test(s)', /v flag/],
    ["new RegExp('(a)', 'gv')", /v flag/],
    ['RegExp(source(), "v")', /v flag/],
    ["import data from './a.json' with { type: 'json' };", /import attributes/],
    ["import './a.css' with { type: 'css' };", /import attributes/],
    ["await import('./a.json', { with: { type: 'json' } })", /import attributes/],
    ['el.innerHTML = x', /innerHTML/],
    ['el.innerHTML += x', /innerHTML/],
    ['el.innerHTML ||= x', /innerHTML/],
    ['el.innerHTML &&= x', /innerHTML/],
    ['el.innerHTML ??= x', /innerHTML/],
    ["el['innerHTML'] ??= x", /by bracket/],
    ['el[`outerHTML`] = x', /by bracket/],
    ['Object.assign(el, { innerHTML: x })', /object literal/],
    ['Object.assign(el, { id, innerHTML })', /object literal/],
    ['frame.srcdoc = x', /srcdoc/],
    ["frame.setAttribute('srcdoc', x)", /srcdoc/],
    ["el.setAttribute('onclick', x)", /event handler/],
    ['el.setHTMLUnsafe(x)', /parsing HTML/],
    ['Document.parseHTMLUnsafe(x)', /parsing HTML/],
    ['range.createContextualFragment(x)', /parsing HTML/],
    ["el.insertAdjacentHTML('beforeend', x)", /insertAdjacentHTML/],
    ['eval(x)', /eval/],
    ['const url = "http://a"; el.innerHTML = x', /innerHTML/],
    ['const q = /["\']/; el.innerHTML = x; const r = "\'";', /innerHTML/],
    ['const half = a / 2; el.innerHTML = b / 2;', /innerHTML/],
  ],
  '.css': [
    ['a { color: lab(50% 40 59) }', /Chrome 111/],
    ['a { color: lch(50% 40 59) }', /Chrome 111/],
    ['a { color: oklab(50% 0 0) }', /Chrome 111/],
    ['a { color: oklch(50% 0 0) }', /Chrome 111/],
    ['a { color: color(display-p3 1 0 0) }', /Chrome 111/],
    ['a { color: color-mix(in srgb, red, blue) }', /Chrome 111/],
    ['a { color: light-dark(red, blue) }', /Chrome 123/],
    ['a { color: rgb(from red r g b) }', /Chrome 119/],
    ['a { grid-template-columns: subgrid }', /Chrome 117/],
    ['@starting-style { a { opacity: 0 } }', /Chrome 117/],
    ['a { text-wrap: balance }', /Chrome 114/],
    ['@scope (a) { b { color: red } }', /Chrome 118/],
    ['a:has(b) { color: red }', /approved design/],
    ['a { & b { color: red } }', /nesting/],
    ['a { &:hover { color: red } }', /nesting/],
    ['a { color: red; .b { color: blue } }', /nesting/],
    ['@media print { a { > b { color: blue } } }', /nesting/],
    ['a { @media print { color: blue } }', /nesting/],
  ],
  '.html': [
    ['<style>a { color: red }</style>', /<style>/],
    ['<p class="a" style="color: lab(50% 40 59)">x</p>', /style attribute/],
    ['<iframe srcdoc="x"></iframe>', /srcdoc/],
    ['<div popover id="a"></div>', /Chrome 114/],
    ['<button popovertarget="a">x</button>', /Chrome 114/],
    ['<script>run()</script>', /inline <script>/],
    ['<button onclick="run()">x</button>', /event handler/],
    ['<a href="javascript:run()">x</a>', /javascript:/],
  ],
};

const GOOD = {
  '.js': [
    'if (el.innerHTML === "") el.textContent = x;',
    'if (el.innerHTML == "" || el.innerHTML !== y) run();',
    'const html = open ? el.innerHTML : "";',
    '// el.innerHTML = x; rows.toSorted()\nrun();',
    '/* URL.canParse(u)\n eval(x) */ run();',
    'const re = /v+/g; const s = "/v"; const half = total / 2 / v;',
    "new RegExp('v', 'g'); show('a', 'v');",
    'const link = "https://nas/x"; el.textContent = link;',
    'if (typeof el.showPopover === "function") run();',
    "import { t } from './i18n.js';\nwith_(x);",
    'el.style.setProperty("--w", w + "px"); el.setAttribute("aria-label", x);',
    'Object.assign(state, { theme: choice });',
  ],
  '.css': [
    '/* a { color: lab(1 2 3); & b {} } */ a { color: red }',
    'a::before { content: "& { lab(" }',
    'a { background: url(img.svg?a=1&b=2); height: 100dvh }',
    '@media (max-width: 9px) { @supports (display: grid) { a, b > c { color: hwb(0 0% 0%) } } }',
    '@keyframes spin { from { opacity: 0 } 50% { opacity: 1 } }',
    '@font-face { font-family: X; src: url("x.woff2") } @layer base; a { --text-wrapper: 1; --lab: var(--color) }',
  ],
  '.html': [
    '<!-- <script>run()</script> <p style="x"> --><script type="module" src="js/app.js"></script>',
    '<div class="menu popover open" data-style="a" title="style = x"></div><link rel="stylesheet" href="css/a.css">',
  ],
};

test('a base commit that cannot be read fails the gate', () => {
  const gate = fileURLToPath(new URL('../../scripts/tooling/test-webui-compat.mjs', import.meta.url));
  const env = { ...process.env, WEBUI_STAGE_BASE_REF: '1111111111111111111111111111111111111111' };
  const run = spawnSync(process.execPath, [gate], { encoding: 'utf8', env });
  assert.notEqual(run.status, 0);
  assert.match(run.stderr, /webui_stage_base_unavailable/);
});

for (const ext of Object.keys(BAD)) {
  test(ext + ' samples', () => {
    for (const [source, reason] of BAD[ext]) {
      assert.match(checkSource(ext, source).reasons.join('; '), reason, source);
    }
    for (const source of GOOD[ext]) assert.deepEqual(checkSource(ext, source).reasons, [], source);
  });
}

test('stage 3a refuses a tree without one of the browser suites of stages 2 and 3a', () => {
  const root = mkdtempSync(join(tmpdir(), 'pw-stage-'));
  const git = (...args) => assert.equal(spawnSync('git', ['-C', root, '-c', 'user.name=t', '-c', 'user.email=t@example.invalid', '-c', 'core.hooksPath=', ...args]).status, 0, args[0]);
  try {
    mkdirSync(join(root, 'scripts/tooling'), { recursive: true });
    mkdirSync(join(root, 'client/src/PrintWork.Desktop/Resources'), { recursive: true });
    writeFileSync(join(root, 'scripts/tooling/ui-baselines.json'), '{"webui_stage":"3a"}');
    writeFileSync(join(root, 'client/src/PrintWork.Desktop/Resources/Strings.resx'), '<root/>');
    git('init', '-q');
    git('add', '-A');
    git('commit', '-q', '-m', 'base');
    const gate = fileURLToPath(new URL('../../scripts/tooling/test-webui-compat.mjs', import.meta.url));
    const run = spawnSync(process.execPath, [gate, '--root', root, '--base-ref', 'HEAD'], { encoding: 'utf8' });
    assert.equal(run.status, 1);
    const missing = ['orders-table', 'orders-edit', 'orders-batch', 'office-panels', 'office-states', 'office-layout',
      'office-actions', 'office-tray', 'office-keyboard', 'office-calendar', 'office-contrast', 'built-desktop']
      .filter((name) => !run.stderr.includes('stage 2: client/tests/WebUI/' + name + '.test.mjs'));
    const missing3a = ['kanban', 'reports-view', 'catalog-admin-view', 'archives-view', 'help-view', 'filter-bar', 'column-layout']
      .filter((name) => !run.stderr.includes('stage 3a: client/tests/WebUI/' + name + '.test.mjs'));
    assert.deepEqual([missing, missing3a], [[], []]);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test('a required case cannot leave the list or the tests without a replacement', () => {
  const repo = fileURLToPath(new URL('../../', import.meta.url));
  const root = mkdtempSync(join(tmpdir(), 'pw-cases-'));
  const git = (...args) => assert.equal(spawnSync('git', ['-C', root, '-c', 'user.name=t', '-c', 'user.email=t@example.invalid', '-c', 'core.hooksPath=', ...args]).status, 0, args[0]);
  const run = () => spawnSync(process.execPath, [join(repo, 'scripts/tooling/test-webui-compat.mjs'), '--root', root, '--base-ref', 'HEAD'], { encoding: 'utf8' });
  try {
    for (const path of ['scripts/tooling/ui-baselines.json', 'client/src/PrintWork.Desktop/WebUI', 'client/src/PrintWork.Desktop/Resources/Strings.resx',
      'client/tests/WebUI', 'client/tests/fixtures']) cpSync(join(repo, path), join(root, path), { recursive: true });
    git('init', '-q');
    git('add', '-A');
    git('commit', '-q', '-m', 'base');
    assert.equal(run().status, 0, run().stderr);

    const listPath = join(root, 'client/tests/WebUI/required-cases.json');
    const suitePath = join(root, 'client/tests/WebUI/gh-filter-ui.test.mjs');
    const fixturePath = join(root, 'client/tests/fixtures/gh-filter-orders-fixture.json');
    const [list, suite, fixture] = [listPath, suitePath, fixturePath].map((path) => readFileSync(path, 'utf8'));
    const without = (text, id) => JSON.stringify({ ...JSON.parse(text), cases: JSON.parse(text).cases.filter((c) => c.id !== id) });
    const refused = (pattern) => {
      const result = run();
      assert.equal(result.status, 1);
      assert.match(result.stderr, pattern);
    };

    // From the tests only.
    writeFileSync(suitePath, suite.replace('test("toggle-and-or"', 'test("other"'));
    refused(/Required case has no test: toggle-and-or/);
    writeFileSync(fixturePath, without(fixture, 'status-draft'));
    refused(/Required case has no test: query:status-draft/);
    // From the tests and from the list.
    writeFileSync(listPath, without(without(list, 'toggle-and-or'), 'query:status-draft'));
    refused(/removed without a replacement: query:status-draft[^]*removed without a replacement: toggle-and-or/);
    // Another case takes over.
    const next = JSON.parse(list);
    next.cases.find((c) => c.id === 'toggle-and-or').id = 'other';
    next.cases.find((c) => c.id === 'other').replaces = 'toggle-and-or';
    writeFileSync(listPath, JSON.stringify(next));
    writeFileSync(fixturePath, fixture);
    assert.equal(run().status, 0, run().stderr);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});
