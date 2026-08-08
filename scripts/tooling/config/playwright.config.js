const path = require('path');
const root = path.resolve(__dirname, '..', '..', '..');

process.env.PLAYWRIGHT_BROWSERS_PATH = process.env.PLAYWRIGHT_BROWSERS_PATH || path.join(root, '.tooling', 'runtime', 'playwright-browsers');

module.exports = {
  testDir: path.join(root, 'scripts', 'tooling', 'tests'),
  outputDir: path.join(root, '.tooling', 'cache', 'playwright-results'),
  timeout: 30000,
  workers: 1,
  reporter: 'line',
  use: { headless: true },
};
