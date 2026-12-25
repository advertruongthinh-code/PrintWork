// Behaviour of login.html in a real headless browser against the mock host in harness/serve.mjs.
import { after, before, test } from "node:test";
import assert from "node:assert/strict";
import { launch } from "./harness/browser.mjs";

let browser;
before(async () => { browser = await launch(); });
after(() => browser.close());

const click = (page, selector) => page.run((s) => { const n = document.querySelector(s); n.focus(); n.click(); }, selector);
const shown = (page, id) => page.run((i) => !document.getElementById(i).classList.contains("hidden"), id);

async function openSettings(options) {
  const page = await browser.open("lan-ok", options);
  await click(page, "#settingsBtn");
  return page;
}

test("Esc closes only the innermost layer of Settings and keeps the drafts", async () => {
  const page = await openSettings();
  await click(page, ".ep-card:nth-child(4) .danger");
  for (const field of ["#epNameInput", "#epUrlInput", "#epFormSave"]) {
    await click(page, ".ep-card:nth-child(2) .btn-mini-icon:not(.danger)");
    await page.run((s) => document.querySelector(s).focus(), field);
    await page.key("Escape");
    assert.equal(await shown(page, "epForm"), false, field);
    assert.equal(await shown(page, "settingsView"), true, field);
    assert.equal(await page.run(() => document.querySelectorAll(".ep-card").length), 4, field);
  }
  await page.key("Escape");
  assert.equal(await shown(page, "settingsView"), false);
  await page.close();
});
