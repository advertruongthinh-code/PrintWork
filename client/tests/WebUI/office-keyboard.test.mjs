// The Office page by keyboard and for a screen reader: menus, suggestions, tab order, focus after an action, names and states.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

const active = () => app.eval("document.activeElement.id || document.activeElement.textContent");
const attr = (sel, name) => app.eval("document.querySelector(" + JSON.stringify(sel) + ").getAttribute(" + JSON.stringify(name) + ")");
const focus = (id) => app.eval("(document.getElementById(" + JSON.stringify(id) + ").focus(), true)");

test("the period menu opens, moves and closes by keyboard and tells its state", async () => {
  await app.open({ rows: 60 });
  await focus("ordersScopeBtn");
  assert.equal(await attr("#ordersScopeBtn", "aria-expanded"), "false");
  await app.key("Enter");
  assert.equal(await attr("#ordersScopeBtn", "aria-expanded"), "true");
  assert.equal(await app.eval("document.getElementById('sharedPopover').contains(document.activeElement)"), true);
  const first = await active();
  await app.key("ArrowDown");
  assert.notEqual(await active(), first);
  await app.key("Escape");
  assert.equal(await active(), "ordersScopeBtn");
  assert.equal(await attr("#ordersScopeBtn", "aria-expanded"), "false");
});

test("the column funnel opens with the caret in its text field", async () => {
  await app.open({ rows: 60 });
  await app.menuItem("printer", "funnel");
  await new Promise((r) => setTimeout(r, 200)); // a late second focus would have come by now
  assert.equal(await app.eval("document.activeElement.classList.contains('cf-input')"), true);
});
test("the filter bar is a combobox: count told, active suggestion named, Tab closes the list", async () => {
  await app.open({ rows: 60 });
  await app.click("#ordersSearch");
  await app.type("trang_thai:");
  assert.deepEqual([await attr("#ordersSearch", "role"), await attr("#ordersSearch", "aria-expanded"), await attr("#sharedPopover", "role")], ["combobox", "true", "listbox"]);
  const n = await app.eval("document.querySelectorAll('#sharedPopover [role=option]').length");
  assert.ok((await app.eval("document.getElementById('pwAnnounce').textContent")).includes(String(n)));
  await app.key("ArrowDown");
  assert.equal(await app.eval("document.getElementById(document.getElementById('ordersSearch').getAttribute('aria-activedescendant')).classList.contains('is-focus')"), true);
  await app.eval("(document.getElementById('ordersSearch').dispatchEvent(new Event('input')), true)"); // the list again, nothing chosen
  await app.key("Tab");
  assert.equal(await app.eval("document.getElementById('sharedPopover').classList.contains('open')"), false);
  assert.equal(await attr("#ordersSearch", "aria-expanded"), "false");
  assert.notEqual(await active(), "ordersSearch");
  await app.click("#unitsBtn");
  assert.equal(await attr("#sharedPopover", "role"), "menu"); // the shared popover keeps nothing of the list
});

test("a hidden tray and a hidden detail panel are not in the tab order", async () => {
  await app.open({ rows: 60 });
  await app.key(".", { ctrl: true }); // floating and closed
  await app.until(() => app.eval("getComputedStyle(document.getElementById('rightPanel')).visibility === 'hidden'"), "detail hidden");
  assert.equal(await app.eval("getComputedStyle(document.getElementById('dropzoneDrawer')).visibility"), "hidden");
  await focus("dzList");
  assert.notEqual(await active(), "dzList");
  await app.click("#toggleDropzoneBtn");
  await focus("dzList");
  assert.equal(await active(), "dzList");
});

test("the table shows that it has the focus as soon as the keyboard reaches it", async () => {
  await app.open({ rows: 60 });
  await focus("ordersColsBtn");
  for (let i = 0; i < 12 && (await active()) !== "ordersTableWrap"; i++) await app.key("Tab");
  assert.equal(await active(), "ordersTableWrap");
  const ring = () => app.eval("(() => { const s = getComputedStyle(document.getElementById('ordersSplitArea'), '::after'); return s.content !== 'none' && parseFloat(s.outlineWidth) >= 2; })()");
  assert.equal(await ring(), true);
  await app.key("Tab");
  assert.equal(await ring(), false);
});

test("the focus stays where the work is after a Week filter and after closing an alert", async () => {
  await app.open({ rows: 200 });
  await app.click('[data-tab="calendar"]');
  await app.click('[data-cal-mode="week"]');
  await app.eval("(document.querySelector('[data-cal-st=\"done\"]').focus(), true)");
  await app.key("Enter");
  assert.equal(await app.eval("document.activeElement.dataset.calSt"), "done");
  assert.equal(await app.eval("document.activeElement.getAttribute('aria-pressed')"), "true");
  assert.equal(await attr('[data-cal-st="ready"]', "aria-pressed"), "false");
  for (const id of [1, 2]) await app.control({ event: "order_urgent_alert", data: { order_id: id, alert_kind: "offline_conflict", event_id: id } });
  const close = "document.querySelector('[data-notice=alerts] button:nth-of-type(2)')";
  await app.until(() => app.eval("document.querySelector('[data-notice=alerts]') && document.querySelector('[data-notice=alerts]').textContent.includes('1 c')"), "two alerts");
  await app.eval("(" + close + ".focus(), true)");
  await app.key("Enter");
  assert.equal(await app.eval("document.activeElement === " + close), true); // the next alert, same button
  await app.key("Enter");
  assert.equal(await app.eval("document.querySelector('[data-notice=alerts]') === null && document.activeElement !== document.body && document.activeElement.offsetParent !== null"), true);
});

test("calendar filters tell whether they are on, and each agenda filter button has its own name", async () => {
  await app.open({ rows: 200 });
  await app.click('[data-tab="calendar"]');
  await app.until(() => app.eval("document.querySelectorAll('[data-cal-pr]').length > 0 && document.querySelectorAll('#calAgendaThead [data-cf-col]').length === 6"), "month");
  assert.equal(await attr("[data-cal-pr]", "aria-pressed"), "false");
  await app.click("[data-cal-pr]");
  assert.equal(await attr("[data-cal-pr]", "aria-pressed"), "true");
  assert.equal(new Set(await app.eval("Array.from(document.querySelectorAll('#calAgendaThead [data-cf-col]')).map((b) => b.getAttribute('aria-label'))")).size, 6);
  await app.click('#calAgendaThead [data-cf-col="customer"]');
  await app.click('#sharedPopover [data-cf="asc"]');
  await app.click('#sharedPopover [data-cf="apply"]');
  assert.equal(await app.eval("document.querySelector('#calAgendaThead [data-cf-col=\"customer\"]').closest('th').getAttribute('aria-sort')"), "ascending");
});
