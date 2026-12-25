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

// "action:server name" of the focused card button, else the element id.
const focused = (page) => page.run(() => {
  const a = document.activeElement;
  const card = a.closest(".ep-card");
  return card ? a.getAttribute("data-action") + ":" + card.querySelector(".ep-name").textContent : a.id || a.tagName;
});
const aria = (page, id) => page.run((i) => {
  const n = document.getElementById(i);
  const d = n.getAttribute("aria-describedby");
  return [n.getAttribute("aria-invalid"), d, d ? document.getElementById(d).textContent.length > 0 : false];
}, id);

test("focus stays on the server cards after save, cancel and delete", async () => {
  const page = await openSettings();
  await click(page, "#addEpBtn");
  await page.type("May moi");
  await page.key("Enter");
  await page.type("may-moi.local");
  await page.key("Enter");
  assert.equal(await focused(page), "edit:May moi");

  await page.key("Enter");
  assert.equal(await focused(page), "epNameInput");
  await click(page, "#epFormCancel");
  assert.equal(await focused(page), "edit:May moi");

  await click(page, "#addEpBtn");
  await page.key("Escape");
  assert.equal(await focused(page), "addEpBtn");

  await click(page, '.ep-card:nth-child(3) [data-action="delete"]'); // the next card is locked: nothing on it can take focus
  assert.equal(await focused(page), "addEpBtn");
  await click(page, '.ep-card:nth-child(1) [data-action="delete"]');
  assert.equal(await focused(page), "addEpBtn");
  await page.close();
});

test("bad address and SMB fields point to their message until they change", async () => {
  const page = await openSettings();
  await click(page, "#addEpBtn");
  await page.run(() => document.getElementById("epUrlInput").focus());
  await page.type("http://bad");
  await page.key("Enter");
  assert.deepEqual(await aria(page, "epUrlInput"), ["true", "epFormErr", true]);
  await page.type("x");
  assert.deepEqual(await aria(page, "epUrlInput"), [null, null, false]);
  await page.key("Escape");

  await page.run(() => { const n = document.getElementById("uncSanXuatInput"); n.focus(); n.select(); });
  await page.type("C:/SanXuat");
  await click(page, "#saveSettingsBtn");
  assert.deepEqual(await aria(page, "uncSanXuatInput"), ["true", "settingsMsg", true]);
  assert.equal(await focused(page), "uncSanXuatInput");
  await page.type("x");
  assert.deepEqual(await aria(page, "uncSanXuatInput"), [null, null, false]);
  await page.close();
});

test("starting an update keeps focus inside the update view", async () => {
  const page = await browser.open("update-required", { ready: "document.activeElement.classList.contains('btn-primary')" });
  await page.key("Enter");
  await page.until("document.querySelector('.upd-progress:not(.hidden)')");
  assert.equal(await focused(page), "updTitle");
  await page.close();
});

test("at 200 % zoom the login view scrolls to a full-height server list and the submit button", async () => {
  const page = await browser.open("lan-ok", { width: 220, height: 227 });
  const measure = (selector) => page.run((s) => {
    const n = document.querySelector(s);
    n.scrollIntoView({ block: "center" });
    const r = n.getBoundingClientRect();
    const hit = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
    return { height: r.height, reachable: r.top >= 47 && r.bottom <= innerHeight && !!hit && n.contains(hit) };
  }, selector);
  assert.deepEqual(await measure("#routeList"), { height: 114, reachable: true });
  assert.deepEqual(await measure("#submitBtn"), { height: 38, reachable: true });
  await page.close();

  const update = await browser.open("update-required", { width: 220, height: 227, ready: "document.querySelector('.upd-actions')" });
  assert.equal(await update.run(() => {
    document.querySelector("#updateView").scrollTop = 0;
    return document.querySelector(".upd-head").getBoundingClientRect().top >= 47;
  }), true);
  await update.close();

  // The normal window size needs no scrolling, so no scrollbar may appear.
  const normal = await browser.open("lan-ok");
  assert.equal(await normal.run(() => { const v = document.querySelector("#loginView"); return v.scrollHeight - v.clientHeight; }), 0);
  await normal.close();
});

const savedRoutes = async (page) => {
  await click(page, "#saveSettingsBtn");
  await page.until("document.getElementById('settingsView').classList.contains('hidden')");
  await page.until("!document.getElementById('submitBtn').disabled");
  return page.run(() => Array.from(document.querySelectorAll(".route-row"), (r) => r.querySelector(".route-name").textContent + " " + r.querySelector(".route-host").textContent));
};

test("servers can be added, edited and deleted, then saved together", async () => {
  const page = await openSettings();
  await click(page, "#addEpBtn");
  await page.type("May moi");
  await page.key("Enter");
  await page.type("may-moi.local");
  await page.key("Enter");
  await click(page, '.ep-card:nth-child(3) [data-action="edit"]');
  await page.run(() => document.getElementById("epNameInput").select());
  await page.type("VPN 2");
  await click(page, "#epFormSave");
  await click(page, '.ep-card:nth-child(5) [data-action="delete"]');
  const rows = await savedRoutes(page);
  assert.equal(rows.length, 4);
  assert.equal(rows[0], "May moi may-moi.local");
  assert.equal(rows[2], "VPN 2 100.88.10.10");
  assert.equal(rows.some((r) => r.includes("pw-bak")), false);
  await page.close();
});
