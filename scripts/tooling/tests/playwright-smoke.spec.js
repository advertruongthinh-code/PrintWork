const { test, expect, chromium, firefox, webkit } = require('@playwright/test');

for (const [name, browserType] of Object.entries({ chromium, firefox, webkit })) {
  test(`${name} launches from the pinned project cache`, async () => {
    const browser = await browserType.launch({ headless: true });
    const page = await browser.newPage();
    await page.setContent('<main data-tooling="printwork">ready</main>');
    await expect(page.locator('main')).toHaveText('ready');
    await browser.close();
  });
}
