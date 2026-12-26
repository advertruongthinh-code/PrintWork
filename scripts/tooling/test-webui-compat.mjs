// Static Chrome 109 compatibility, CSP/XSS, i18n key, webui_stage and required-case gate.
// Usage: node scripts/tooling/test-webui-compat.mjs [--root <dir>] [--base-ref <git-ref>]

import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { checkSource } from './webui-compat-rules.mjs';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const STAGE_ORDER = ['0', '1', '2', '3a', '3b'];
const CASES = 'client/tests/WebUI/required-cases.json';

const REQUIRED_BY_STAGE = {
  '0': [
    'client/src/PrintWork.Desktop/WebUI/js/gh-filter-engine.js',
    'client/tests/fixtures/gh-filter-orders-fixture.json',
    'client/tests/WebUI/gh-filter-engine.test.mjs',
  ],
  '1': [
    'client/src/PrintWork.Desktop/WebUI/css/printwork-shared-ui.css',
    'client/src/PrintWork.Desktop/WebUI/login.html',
    'client/src/PrintWork.Desktop/WebUI/js/login.js',
    'client/src/PrintWork.Desktop/WebUI/js/views/update-view.js',
    'client/src/PrintWork.Desktop/WebUI/assets/lucide-icons.js',
  ],
  '2': [
    'client/src/PrintWork.Desktop/WebUI/app.html',
    'client/src/PrintWork.Desktop/WebUI/js/core/store.js',
    'client/src/PrintWork.Desktop/WebUI/js/core/table-controller.js',
    'client/tests/WebUI/gh-filter-ui.test.mjs',
    'client/tests/WebUI/orders-table.test.mjs',
    'client/tests/WebUI/orders-edit.test.mjs',
    'client/tests/WebUI/orders-batch.test.mjs',
    'client/tests/WebUI/office-panels.test.mjs',
    'client/tests/WebUI/office-states.test.mjs',
    'client/tests/WebUI/office-layout.test.mjs',
    'client/tests/WebUI/office-actions.test.mjs',
    'client/tests/WebUI/office-tray.test.mjs',
    'client/tests/WebUI/office-keyboard.test.mjs',
    'client/tests/WebUI/office-calendar.test.mjs',
    'client/tests/WebUI/office-contrast.test.mjs',
    'client/tests/WebUI/built-desktop.test.mjs',
    CASES,
  ],
  '3a': [
    'client/src/PrintWork.Desktop/WebUI/js/views/kanban-view.js',
    'client/src/PrintWork.Desktop/WebUI/js/views/reports-view.js',
    'client/src/PrintWork.Desktop/WebUI/js/views/catalog-admin-view.js',
    'client/src/PrintWork.Desktop/WebUI/js/views/help-view.js',
    'client/src/PrintWork.Desktop/WebUI/js/views/archives-view.js',
    'client/src/PrintWork.Desktop/WebUI/js/views/filter-bar.js',
    'client/tests/WebUI/kanban.test.mjs',
    'client/tests/WebUI/reports-view.test.mjs',
    'client/tests/WebUI/catalog-admin-view.test.mjs',
    'client/tests/WebUI/archives-view.test.mjs',
    'client/tests/WebUI/help-view.test.mjs',
    'client/tests/WebUI/filter-bar.test.mjs',
    'client/tests/WebUI/column-layout.test.mjs',
  ],
  '3b': [],
};

function parseArgs(argv) {
  let root = path.resolve(__dirname, '../..');
  let baseRef = process.env.WEBUI_STAGE_BASE_REF || '';
  for (let i = 2; i < argv.length; i++) {
    if (argv[i] === '--root' && argv[i + 1]) {
      root = path.resolve(argv[++i]);
    } else if (argv[i] === '--base-ref' && argv[i + 1]) {
      baseRef = argv[++i];
    }
  }
  return { root, baseRef };
}

function listFilesRecursive(dir) {
  if (!fs.existsSync(dir)) return [];
  const results = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      results.push(...listFilesRecursive(full));
    } else if (entry.isFile()) {
      results.push(full);
    }
  }
  return results;
}

function loadResxKeys(resxPath) {
  if (!fs.existsSync(resxPath)) {
    throw new Error('Missing Strings.resx at ' + resxPath);
  }
  const xml = fs.readFileSync(resxPath, 'utf8');
  const keys = new Set();
  const re = /<data\s+[^>]*name="([^"]+)"/g;
  let m;
  while ((m = re.exec(xml)) !== null) {
    keys.add(m[1]);
  }
  return keys;
}

function resolveBaseRef(root, baseRef) {
  if (baseRef) return baseRef;
  try {
    return execFileSync('git', ['-C', root, 'merge-base', 'HEAD', 'origin/main'], {
      encoding: 'utf8',
      stdio: ['ignore', 'pipe', 'pipe'],
    }).trim();
  } catch (err) {
    throw new Error('webui_stage_base_unavailable: cannot compute merge-base with origin/main');
  }
}

function checkStageProgression(root, currentStage, baseRef) {
  const curIdx = STAGE_ORDER.indexOf(currentStage);
  if (curIdx < 0) {
    throw new Error('Invalid webui_stage "' + currentStage + '"; expected one of ' + STAGE_ORDER.join(', '));
  }
  const effectiveBase = resolveBaseRef(root, baseRef);
  if (!effectiveBase) {
    throw new Error('webui_stage_base_unavailable: empty base ref');
  }
  let rawBase;
  try {
    rawBase = execFileSync('git', ['-C', root, 'show', effectiveBase + ':scripts/tooling/ui-baselines.json'], {
      encoding: 'utf8',
      stdio: ['ignore', 'pipe', 'pipe'],
    });
  } catch (err) {
    throw new Error('webui_stage_base_unavailable: cannot read ui-baselines.json from ' + effectiveBase);
  }
  const baseManifest = JSON.parse(rawBase);
  if (baseManifest.webui_stage === undefined) return effectiveBase;
  const baseIdx = STAGE_ORDER.indexOf(String(baseManifest.webui_stage));
  if (baseIdx < 0) {
    throw new Error('Invalid base webui_stage "' + String(baseManifest.webui_stage) + '"');
  }
  if (curIdx < baseIdx) {
    throw new Error('webui_stage regression: ' + String(baseManifest.webui_stage) + ' -> ' + currentStage);
  }
  return effectiveBase;
}

// Returns what is wrong: a case of the base commit that left the list, or a listed case that no test runs.
// A replaced case stays named in "replaces" of the case that took over.
function checkRequiredCases(root, base) {
  const full = path.join(root, CASES);
  if (!fs.existsSync(full)) return []; // reported with the required files of the stage
  const { cases, fixture } = JSON.parse(fs.readFileSync(full, 'utf8'));
  const git = (...args) => execFileSync('git', ['-C', root, ...args], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
  const inBase = git('ls-tree', '--full-tree', '--name-only', base, '--', CASES) !== '';
  const before = inBase ? JSON.parse(git('show', base + ':' + CASES)).cases : [];
  const kept = new Set(cases.flatMap((c) => [c.id, c.replaces]));
  const errors = before.filter((c) => !kept.has(c.id)).map((c) => 'Required case removed without a replacement: ' + c.id);

  // gh-filter-ui.test.mjs makes one "query:<id>" test per Orders query of the fixture and names the others in its source.
  const source = fs.readFileSync(path.join(root, 'client/tests/WebUI/gh-filter-ui.test.mjs'), 'utf8');
  const queries = new Set(JSON.parse(fs.readFileSync(path.join(root, fixture), 'utf8')).cases
    .filter((c) => c.view === 'orders' && c.actor !== 'op-1').map((c) => 'query:' + c.id));
  const named = new Set([...source.matchAll(/^test\("([^":]+)/gm)].map((m) => m[1]));
  return errors.concat(cases.filter((c) => !(c.kind === 'query' ? queries : named).has(c.id)).map((c) => 'Required case has no test: ' + c.id));
}

function main() {
  const { root, baseRef } = parseArgs(process.argv);
  const manifestPath = path.join(root, 'scripts/tooling/ui-baselines.json');
  if (!fs.existsSync(manifestPath)) {
    throw new Error('Missing scripts/tooling/ui-baselines.json');
  }
  const manifest = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
  const stage = typeof manifest.webui_stage === 'string' ? manifest.webui_stage : '';
  const base = checkStageProgression(root, stage, baseRef);

  const stageIdx = STAGE_ORDER.indexOf(stage);
  const errors = checkRequiredCases(root, base);

  // Required files for stages 0..currentStage.
  for (let i = 0; i <= stageIdx; i++) {
    const st = STAGE_ORDER[i];
    for (const rel of REQUIRED_BY_STAGE[st] || []) {
      const full = path.join(root, rel);
      if (!fs.existsSync(full)) {
        errors.push('Missing required file for webui_stage ' + st + ': ' + rel);
      }
    }
  }

  const resxKeys = loadResxKeys(path.join(root, 'client/src/PrintWork.Desktop/Resources/Strings.resx'));
  const webUiRoot = path.join(root, 'client/src/PrintWork.Desktop/WebUI');
  const webUiFiles = listFilesRecursive(webUiRoot);
  let scanned = 0;

  for (const full of webUiFiles) {
    const ext = path.extname(full).toLowerCase();
    if (!['.js', '.mjs', '.css', '.html'].includes(ext)) continue;
    scanned++;
    const rel = path.relative(root, full).replace(/\\/g, '/');
    const { code: text, reasons } = checkSource(ext, fs.readFileSync(full, 'utf8'));
    errors.push(...reasons.map((reason) => rel + ': ' + reason));

    if (ext === '.js' || ext === '.mjs') {
      const tRe = /\bt\(\s*['"]([^'"]+)['"]/g;
      let m;
      while ((m = tRe.exec(text)) !== null) {
        if (!resxKeys.has(m[1])) {
          errors.push(rel + ': unknown i18n key in t(): ' + m[1]);
        }
      }
    }
    if (ext === '.html') {
      const dRe = /\bdata-i18n="([^"]+)"/g;
      let m;
      while ((m = dRe.exec(text)) !== null) {
        if (!resxKeys.has(m[1])) {
          errors.push(rel + ': unknown i18n key in data-i18n: ' + m[1]);
        }
      }
    }
  }

  if (errors.length > 0) {
    for (const e of errors) console.error('FAIL:', e);
    process.exit(1);
  }
  console.log('PASS test-webui-compat (stage=' + stage + ', scanned=' + scanned + ' files, resx=' + resxKeys.size + ' keys)');
}

main();
