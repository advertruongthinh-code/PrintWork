// F1 help by screen and role, its search, and the shell around it: entries by role, the tree, the gate and the end of the session for operators.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

const text = (sel) => app.eval("(() => { const n = document.querySelector(" + JSON.stringify(sel) + "); return n && n.offsetParent ? n.textContent : null; })()");
const chapter = () => app.eval("(document.querySelector('.pw-help-list .active') || { dataset: {} }).dataset.chapter || null");
const chapters = () => app.eval("Array.from(document.querySelectorAll('[data-chapter]')).map((n) => n.dataset.chapter)");
const isOpen = () => app.eval("!document.getElementById('pwHelp').classList.contains('hidden')");
const f1 = async () => { await app.key("F1"); await app.until(chapter, "help"); };
const focus = () => app.eval("document.activeElement.id");

test("F1 opens the chapter of the workshop; Escape gives the focus back", async () => {
  await app.openBoard({ rows: 60 });
  await app.click("#kanbanSearch");
  await f1();
  assert.equal(await chapter(), "workshop-print");
  assert.deepEqual(await chapters(), ["login-connect", "workshop-print", "shortcuts-troubleshoot"]);
  assert.equal(await focus(), "helpSearch");
  await app.key("Escape");
  assert.equal(await isOpen(), false);
  assert.equal(await focus(), "kanbanSearch");
  // The same from the account menu, by mouse.
  await app.click("#roleBtn");
  await app.eval("(document.querySelectorAll('#sharedPopover .gh-menu-item')[1].click(), true)");
  await app.until(chapter, "help from the menu");
  await app.click("#helpClose");
  assert.equal(await focus(), "roleBtn");
});

test("Office screens open their own chapter, without the operator's", async () => {
  await app.open({ rows: 60 });
  await f1();
  assert.equal(await chapter(), "office-orders");
  assert.ok(!(await chapters()).includes("workshop-print"));
  await app.key("Escape");
  assert.ok((await app.control({})).loads.some((l) => l.endsWith("/help?screen=office-orders&role=coordinator")));
});

test("Admin screens open their own chapter; only a manager reads the one on sessions and AD mapping", async () => {
  const onScreen = async (tab, sub) => {
    await app.click('#mainNav [data-tab="' + tab + '"]' + (sub ? '[data-sub="' + sub + '"]' : ":not([data-sub])"));
    await f1();
    const open = await chapter();
    await app.key("Escape");
    return open;
  };
  await app.open({ rows: 60, actor: "mgr-1" });
  assert.equal(await onScreen("archives"), "reports-area");
  assert.equal(await onScreen("catalog", "catalogs"), "catalog-admin");
  assert.equal(await onScreen("catalog", "sessions"), "system-access");
  assert.equal(await onScreen("catalog", "ad_mapping"), "system-access");
  await app.open({ rows: 60 });
  assert.equal(await onScreen("catalog"), "catalog-admin");
  await f1();
  assert.equal((await chapters()).includes("system-access"), false);
  await app.type("ma tran");
  assert.deepEqual(await chapters(), ["catalog-admin"]);
  await app.key("Escape");
});

test("search ignores accents, says when nothing matches, and works while the server is away", async () => {
  await app.openBoard({ rows: 60 });
  await app.control({ offline: true });
  await f1();
  const all = await chapters();
  await app.type("ngoai tuyen");
  assert.deepEqual(await chapters(), ["workshop-print"]);
  assert.equal(await app.eval("document.querySelectorAll('.pw-help-heading').length"), 1);
  await app.type(" khong co");
  assert.ok(await text("#helpPage .pw-empty-state"));
  assert.deepEqual(await chapters(), []);
  await app.click("#helpSearchClear");
  assert.deepEqual(await chapters(), all);
  assert.equal(await focus(), "helpSearch");
  // Tab stays inside.
  for (let i = 0; i < 8; i++) { await app.key("Tab"); assert.equal(await app.eval("document.getElementById('pwHelp').contains(document.activeElement)"), true); }
  await app.key("Escape");
  // A host that does not answer is said, with a way to try again.
  await app.control({ faults: { help: true } });
  await app.key("F1");
  await app.until(() => text("#helpPage .btn"), "failed");
  await app.control({ faults: {} });
  await app.click("#helpPage .btn");
  await app.until(chapter, "help after a retry");
});

test("sidebar entries follow the role; the tree folds and becomes a menu in the slim bar", async () => {
  const entries = () => app.eval("Array.from(document.querySelectorAll('#mainNav [data-tab]')).filter((n) => n.offsetParent).map((n) => n.dataset.tab + (n.dataset.sub ? ':' + n.dataset.sub : ''))");
  await app.open({ rows: 60, actor: "mgr-1" });
  assert.deepEqual(await entries(), ["orders", "calendar", "reports", "reports", "archives", "catalog", "catalog:catalogs", "catalog:sessions", "catalog:ad_mapping"]);
  await app.eval("(document.querySelector('[data-tree-group=\"reports\"] .sb-tree-chev').click(), true)");
  assert.equal((await entries()).includes("archives"), false);
  await app.key("b", { ctrl: true });
  await app.until(async () => (await app.eval("document.getElementById('pwSidebar').offsetWidth")) === 52, "slim");
  await app.click('[data-tree-group="catalog"] .sb-nav-btn');
  await app.until(() => app.eval("document.querySelectorAll('#sharedPopover .gh-menu-item').length === 3"), "menu of the group");
  await app.open({ rows: 60 });
  assert.deepEqual(await entries(), ["orders", "calendar", "reports", "reports", "archives", "catalog"]);
});

test("a required update covers the board, and the end of the session empties it", async () => {
  await app.openBoard({ rows: 60 });
  await app.control({ update: { state: "required", min_supported_version: "0.9.0", can_retry: true }, faults: { load: { status: 426, error_code: "client_upgrade_required", times: 1 } }, workshop: true });
  await app.until(() => text("#pwUpdateGate .upd-title"), "gate");
  await app.key("F1"); // nothing opens over the gate
  assert.equal(await isOpen(), false);
  await app.openBoard({ rows: 60 });
  await app.control({ faults: { stream: 1 }, drop_streams: true });
  await app.until(() => text('[data-notice="stream"]'), "lost stream");
  await app.until(async () => (await text('[data-notice="stream"]')) === null, "stream back");
  const code = (await app.board()).rows[0].customer;
  await app.control({ signed_out: true, event: "session_revoked" });
  const left = await app.until(() => text("body > .pw-empty-state"), "emptied");
  assert.equal(await app.eval("document.body.textContent"), left);
  assert.equal(left.includes(code), false);
});
