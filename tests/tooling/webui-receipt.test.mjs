// webui-receipt.mjs must refuse a run with anything skipped, empty, partial or red.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { problems } from '../../scripts/tooling/webui-receipt.mjs';

const UI = 'gh-filter-ui.test.mjs';
const files = [UI, 'orders-table.test.mjs'];
const required = ['fixture-sha256', 'query:a', 'toggle'];
const good = [['fixture-sha256: same bytes', UI], ['query:a (mgr-1)', UI], ['toggle', UI], ['sorts', 'orders-table.test.mjs']].map(([name, file]) => ({ name, file, status: 'pass' }));
const cases = [
  ['a full run', good, files, required, 0],
  ['no results at all', [], files, required, 5],
  ['no test files', good, [], required, 1],
  ['a file that ran nothing', good.slice(0, 3).concat({ name: 'C:\\w\\orders-table.test.mjs', file: 'orders-table.test.mjs', status: 'pass' }), files, required, 1],
  ['a required case left out', good.filter((r) => r.name !== 'toggle'), files, required, 1],
  ['a required case run twice', good.concat(good[2]), files, required, 1],
  ['only a longer id', good.map((r) => (r.name === 'query:a (mgr-1)' ? { ...r, name: 'query:ab (mgr-1)' } : r)), files, required, 1],
  ['an empty case list', good, files, [], 1],
  ...['skip', 'todo', 'fail'].map((status) => ['one test with ' + status, good.map((r, i) => (i === 3 ? { ...r, status } : r)), files, required, 1])
];
for (const [label, results, names, ids, count] of cases) {
  test(label, () => assert.equal(problems(results, names, ids).length, count));
}

test('the reporter records passes, skips and files without tests', () => {
  const dir = mkdtempSync(join(tmpdir(), 'pw-receipt-'));
  try {
    writeFileSync(join(dir, 'a.test.mjs'), "import { test } from 'node:test';\ntest('one', () => {});\ntest('two', { skip: true }, () => {});\n");
    writeFileSync(join(dir, 'b.test.mjs'), '');
    const env = { ...process.env };
    delete env.NODE_TEST_CONTEXT; // or the inner run reports to this one
    const out = join(dir, 'out.ndjson');
    const run = spawnSync(process.execPath, ['--test', '--test-reporter=' + new URL('../../scripts/tooling/webui-receipt.mjs', import.meta.url).href, '--test-reporter-destination=' + out,
      join(dir, 'a.test.mjs'), join(dir, 'b.test.mjs')], { env, encoding: 'utf8' });
    assert.equal(run.status, 0, run.stderr);
    const results = readFileSync(out, 'utf8').split('\n').filter(Boolean).map((l) => JSON.parse(l));
    assert.deepEqual(problems(results, ['a.test.mjs', 'b.test.mjs'], ['x']), ['skip: a.test.mjs: two', 'no test ran in b.test.mjs', 'required case ran 0 times: x']);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});
