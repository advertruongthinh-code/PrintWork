// Static Chrome 109 compatibility, CSP/XSS, i18n key, and webui_stage gate.
// Usage: node scripts/tooling/test-webui-compat.mjs [--root <dir>] [--base-ref <git-ref>]

import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const STAGE_ORDER = ['0', '1', '2', '3a', '3b'];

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
    'client/tests/WebUI/required-cases.json',
  ],
  '3a': [
    'client/src/PrintWork.Desktop/WebUI/js/views/kanban-view.js',
    'client/src/PrintWork.Desktop/WebUI/js/views/reports-view.js',
    'client/src/PrintWork.Desktop/WebUI/js/views/catalog-admin-view.js',
    'client/src/PrintWork.Desktop/WebUI/js/views/help-view.js',
  ],
  '3b': [],
};

const JS_FORBIDDEN = [
  { re: /\bObject\.groupBy\s*\(/, reason: 'Object.groupBy is unavailable in Chrome 109' },
  { re: /\bMap\.groupBy\s*\(/, reason: 'Map.groupBy is unavailable in Chrome 109' },
  { re: /\bPromise\.withResolvers\s*\(/, reason: 'Promise.withResolvers is unavailable in Chrome 109' },
  { re: /\.(?:toSorted|toReversed|toSpliced|findLast|findLastIndex)\s*\(/, reason: 'ES2023 Array method is unavailable in Chrome 109' },
  { re: /\.(?:union|intersection|difference|symmetricDifference)\s*\(/, reason: 'ES2025 Set method is unavailable in Chrome 109' },
  { re: /\bnew\s+RegExp\s*\([^)]*,\s*['"][^'"]*v[^'"]*['"]\s*\)/, reason: 'RegExp /v flag is unavailable in Chrome 109' },
  { re: /\.innerHTML\s*(?:\+?=)/, reason: 'dynamic innerHTML assignment is forbidden (use textContent/DOM APIs)' },
  { re: /\[\s*['"]innerHTML['"]\s*\]\s*(?:\+?=)/, reason: 'bracket innerHTML assignment is forbidden (use textContent/DOM APIs)' },
  { re: /\.outerHTML\s*(?:\+?=)/, reason: 'dynamic outerHTML assignment is forbidden' },
  { re: /\.insertAdjacentHTML\s*\(/, reason: 'insertAdjacentHTML is forbidden' },
  { re: /\bdocument\.write(?:ln)?\s*\(/, reason: 'document.write is forbidden' },
  { re: /\beval\s*\(/, reason: 'eval is forbidden under CSP' },
  { re: /\bnew\s+Function\s*\(/, reason: 'Function constructor is forbidden under CSP' },
];

const CSS_FORBIDDEN = [
  { re: /:has\s*\(/, reason: 'CSS :has() requires Chrome 105+ with incomplete support; avoid in Chrome 109 WebUI' },
  { re: /\b\d+(?:\.\d+)?[dls]v[hw]\b/, reason: 'dvh/svh/lvh viewport units are unavailable or unstable in Chrome 109' },
  { re: /^\s*&(?:\s|\.|#|:|\[)/m, reason: 'native CSS nesting is unavailable in Chrome 109' },
  { re: /\bcolor-mix\s*\(/i, reason: 'color-mix() is unavailable in Chrome 109' },
  { re: /\boklch\s*\(/i, reason: 'oklch() is unavailable in Chrome 109' },
  { re: /\b(?:rgb|hsl|hwb|lab|lch|oklab|oklch)\(\s*from\s+/i, reason: 'CSS relative color syntax is unavailable in Chrome 109' },
  { re: /@scope\b/i, reason: '@scope is unavailable in Chrome 109' },
  { re: /\bscrollbar-gutter\s*:\s*stable\b/i, reason: 'scrollbar-gutter: stable has layout regressions on older Chromium' },
];

const HTML_FORBIDDEN = [
  { re: /<script(?![^>]*\s+src\s*=)[^>]*>/i, reason: 'inline <script> is forbidden under CSP' },
  { re: /(?<![-\w])on[a-z]+\s*=/i, reason: 'inline event handler attribute is forbidden under CSP' },
  { re: /javascript\s*:/i, reason: 'javascript: URL is forbidden under CSP' },
];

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
  if (baseManifest.webui_stage === undefined) return;
  const baseIdx = STAGE_ORDER.indexOf(String(baseManifest.webui_stage));
  if (baseIdx < 0) {
    throw new Error('Invalid base webui_stage "' + String(baseManifest.webui_stage) + '"');
  }
  if (curIdx < baseIdx) {
    throw new Error('webui_stage regression: ' + String(baseManifest.webui_stage) + ' -> ' + currentStage);
  }
}

function main() {
  const { root, baseRef } = parseArgs(process.argv);
  const manifestPath = path.join(root, 'scripts/tooling/ui-baselines.json');
  if (!fs.existsSync(manifestPath)) {
    throw new Error('Missing scripts/tooling/ui-baselines.json');
  }
  const manifest = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
  const stage = typeof manifest.webui_stage === 'string' ? manifest.webui_stage : '';
  checkStageProgression(root, stage, baseRef);

  const stageIdx = STAGE_ORDER.indexOf(stage);
  const errors = [];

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
    const text = fs.readFileSync(full, 'utf8');

    const rules = ext === '.css' ? CSS_FORBIDDEN : (ext === '.html' ? HTML_FORBIDDEN : JS_FORBIDDEN);
    for (const rule of rules) {
      if (rule.re.test(text)) {
        errors.push(rel + ': ' + rule.reason);
      }
    }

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
