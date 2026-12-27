// Proof that the Web UI browser tests really ran: a node:test reporter writes one JSON line per test, then the check compares them.
// verify.ps1: node --test --test-reporter=<this file> --test-reporter-destination=<results> <test files>
//             node scripts/tooling/webui-receipt.mjs <results> <test files>   (exit 1 when anything is missing, skipped or red)
import { readFileSync } from 'node:fs';
import { basename, dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

export default async function* reporter(source) {
  for await (const { type, data } of source) {
    if (type !== 'test:pass' && type !== 'test:fail') continue;
    const status = type === 'test:fail' ? 'fail' : data.skip !== undefined ? 'skip' : data.todo !== undefined ? 'todo' : 'pass';
    yield JSON.stringify({ name: data.name, file: basename(data.file || ''), status }) + '\n';
  }
}

// results: [{name, file, status}], files: test file names, required: case ids. Returns what is wrong, empty when the run counts.
export function problems(results, files, required) {
  const out = results.filter((r) => r.status !== 'pass').map((r) => `${r.status}: ${r.file}: ${r.name}`);
  // node reports a file without tests as one passing test named after the file.
  const tests = results.filter((r) => !r.name.endsWith('.test.mjs'));
  if (!files.length) out.push('no test files');
  files.filter((f) => !tests.some((r) => r.file === f)).forEach((f) => out.push(`no test ran in ${f}`));
  if (!required.length) out.push('required-cases.json lists no case');
  // Case tests are named "<id>", "<id>: text" or "<id> (actor)".
  required.forEach((id) => {
    const n = tests.filter((r) => r.file === 'gh-filter-ui.test.mjs' && (r.name === id || r.name.startsWith(id + ': ') || r.name.startsWith(id + ' ('))).length;
    if (n !== 1) out.push(`required case ran ${n} times: ${id}`);
  });
  return out;
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
  const [resultsPath, ...paths] = process.argv.slice(2);
  const results = readFileSync(resultsPath, 'utf8').split('\n').filter(Boolean).map((l) => JSON.parse(l));
  const casesPath = join(dirname(fileURLToPath(import.meta.url)), '../../client/tests/WebUI/required-cases.json');
  const required = JSON.parse(readFileSync(casesPath, 'utf8')).cases.map((c) => c.id);
  const bad = problems(results, paths.map((p) => basename(p)), required);
  bad.forEach((b) => console.error('FAIL: ' + b));
  if (bad.length) process.exit(1);
  console.log(`PASS webui-receipt (${results.length} tests, ${required.length} required cases)`);
}
