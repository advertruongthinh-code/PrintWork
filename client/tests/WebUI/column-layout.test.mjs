// The saved column layout: what a cancelled drag, an early close, a reset, the role and the pinned columns do to it.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

const pause = (ms) => new Promise((r) => setTimeout(r, ms)); // past the 160 ms a save waits
const th = (key) => '#ordersThead th[data-col-key="' + key + '"]';
const cols = () => app.eval("Array.from(document.querySelectorAll('#ordersThead th[data-col-key]')).map((n) => [n.dataset.colKey, Math.round(n.getBoundingClientRect().width)])");
const keys = async () => (await cols()).map((c) => c[0]);
const saved = async () => (await fetch(app.base + "/local/api/ui-layout", { headers: { "X-PrintWork-Local-Token": "qa-csrf" } })).json();
const shownSaved = async () => (await saved()).tables.orders.columns.filter((c) => c.visible).map((c) => [c.key, c.width]);
// A save made by the page itself, as another table or another role would leave it.
const put = async (body) => assert.equal(await app.eval("import('/js/core/store.js').then((s) => s.call('PUT', s.API.uiLayout, " + JSON.stringify(body) + ")).then((r) => r.ok)"), true);
const countPuts = () => app.eval("(() => { const f = window.fetch; window.puts = 0; window.fetch = (u, o) => { if (o && o.method === 'PUT') window.puts++; return f(u, o); }; return true; })()");
const puts = () => app.eval("window.puts");
const grip = (key) => app.eval("(() => { const r = document.querySelector('" + th(key) + "').getBoundingClientRect(); return { x: r.right - 1, y: r.top + 20 }; })()");
const resize = async (key, dx) => { const at = await grip(key); await app.drag(at, { x: at.x + dx, y: at.y }); };
async function cancelled(from, to) {
  await app.mouse("mouseMoved", from);
  await app.mouse("mousePressed", from);
  await app.mouse("mouseMoved", { x: (from.x + to.x) / 2, y: (from.y + to.y) / 2 });
  await app.mouse("mouseMoved", to);
  const during = await cols();
  await app.key("Escape");
  await app.mouse("mouseReleased", to);
  return during;
}

test("a column move or resize dropped with Escape changes nothing and saves nothing", async () => {
  await app.open({ rows: 60 });
  const was = await cols();
  await countPuts();
  const to = await app.center(th("version") + " .th-label");
  await cancelled(await app.center(th("status") + " .th-label"), { x: to.x - 40, y: to.y });
  const at = await grip("customer");
  assert.notDeepEqual(await cancelled(at, { x: at.x + 60, y: at.y }), was); // the width follows the pointer until then
  await pause(300);
  assert.deepEqual(await cols(), was);
  assert.equal(await puts(), 0);
  assert.equal(await app.eval("document.querySelector('.is-col-resizing, .is-col-dragging, .col-resizer.active')"), null);
});

test("a row of the column picker dropped with Escape goes back and saves nothing", async () => {
  await app.open({ rows: 60 });
  const was = await cols();
  await countPuts();
  await app.click("#ordersColsBtn");
  const row = (key) => app.center('#sharedPopover [data-pcol-row="' + key + '"]');
  await cancelled(await row("status"), await row("due"));
  await pause(300);
  assert.deepEqual(await cols(), was);
  assert.equal(await puts(), 0);
  assert.equal(await app.eval("document.querySelector('.dnd-ghost')"), null);
});

test("Escape on a pressed row of the column picker closes it, and moving on starts no drag", async () => {
  await app.open({ rows: 60 });
  await app.click("#ordersColsBtn");
  const at = await app.center('#sharedPopover [data-pcol-row="status"]');
  await app.mouse("mouseMoved", at);
  await app.mouse("mousePressed", at);
  await app.key("Escape");
  assert.equal(await app.eval("document.getElementById('sharedPopover').classList.contains('open')"), false);
  await app.mouse("mouseMoved", { x: at.x, y: at.y + 60 });
  assert.equal(await app.eval("document.querySelector('.dnd-ghost')"), null);
  await app.mouse("mouseReleased", { x: at.x, y: at.y + 60 });
});

test("order and width set by hand are saved although the page closes at once, and come back", async () => {
  await app.open({ rows: 60 });
  await resize("customer", 47);
  const to = await app.center(th("version") + " .th-label");
  await app.drag(await app.center(th("status") + " .th-label"), { x: to.x - 40, y: to.y });
  const want = await cols();
  assert.deepEqual(want.slice(0, 3).map((c) => c[0]), ["code", "status", "version"]);
  // Leaves in the task of the last change, so the 160 ms cannot have passed.
  await app.eval("(() => { document.querySelector('[data-cf-col=\"customer\"]').click(); const items = document.querySelectorAll('#sharedPopover .gh-menu-item'); items[items.length - 4].click(); location.href = 'about:blank'; return true; })()");
  await app.until(async () => (await saved()).tables.orders && !(await shownSaved()).some((c) => c[0] === "customer"), "saved after the page went away");
  assert.deepEqual(await shownSaved(), want.filter((c) => c[0] !== "customer"));
  await app.open({ rows: 60, keepLayout: true });
  assert.deepEqual(await cols(), want.filter((c) => c[0] !== "customer"));
});

test("default columns replace a save still waiting and leave the other tables alone", async () => {
  const other = [{ key: "customer", width: 333, visible: true, frozen: false }, { key: "code", width: 111, visible: true, frozen: true }];
  await app.open({ rows: 60 });
  const defaults = ["code", "version", "customer", "status", "printer", "material", "performer", "area", "due", "seenAt"]; // the mockup's
  assert.deepEqual(await keys(), defaults);
  for (const table_id of ["report-items", "archive-orders"]) await put({ table_id, patch: { columns: other } });
  await countPuts();
  await app.click("#ordersColsBtn");
  await app.eval("(document.querySelector('#sharedPopover [data-pcol=\"material\"]').click(), Array.from(document.querySelectorAll('#sharedPopover .pop-item')).pop().click(), true)");
  await pause(300);
  assert.equal(await puts(), 1);
  assert.deepEqual(await keys(), defaults);
  const { tables } = await saved();
  assert.deepEqual(tables.orders.columns.filter((c) => c.visible).map((c) => c.key), defaults);
  assert.deepEqual([tables["report-items"].columns, tables["archive-orders"].columns], [other, other]);
  assert.deepEqual(app.errors, []);
});

test("the network zone is a column for managers only, and no saved layout hides the order code", async () => {
  const picker = async () => {
    await app.click("#ordersColsBtn");
    const list = await app.eval("Array.from(document.querySelectorAll('#sharedPopover [data-pcol]')).map((b) => [b.dataset.pcol, b.disabled])");
    await app.key("Escape");
    return list;
  };
  const TABLES = [["orders", "orders", "ordersThead"], ["report-items", "reports", "repItemsTable"], ["archive-orders", "archives", "archTable"]];
  const columns = ["zone", "customer", "code"].map((key) => ({ key, width: 150, visible: key !== "code", frozen: false }));
  for (const [actor, sees] of [["mgr-1", true], ["coord-1", false]]) {
    await app.open({ rows: 60, actor });
    const list = await picker();
    assert.equal(list.some((c) => c[0] === "zone"), sees, actor);
    assert.deepEqual(list.filter((c) => c[1]).map((c) => c[0]), ["code"], actor); // the only one that cannot be hidden
    await app.click('[data-cf-col="code"]');
    assert.equal(await app.eval("(() => { const l = document.querySelectorAll('#sharedPopover .gh-menu-item'); return l[l.length - 4].disabled; })()"), true);
    await app.key("Escape");
    for (const [table_id] of TABLES) await put({ table_id, patch: { columns } });
    await app.open({ rows: 60, actor, keepLayout: true });
    for (const [table_id, tab, root] of TABLES) {
      await app.click('#mainNav [data-tab="' + tab + '"]');
      const heads = await app.until(() => app.eval("(() => { const l = Array.from(document.querySelectorAll('#" + root + " th[data-col-key]')).map((n) => n.dataset.colKey); return l.length ? l : null; })()"), table_id);
      assert.deepEqual([heads.includes("code"), heads.includes("zone")], [true, sees], actor + " " + table_id);
    }
  }
});

test("columns are hidden, moved and put back from the picker by keyboard alone", async () => {
  await app.open({ rows: 60 });
  const defaults = await keys();
  await app.eval("(document.getElementById('ordersColsBtn').focus(), true)");
  await app.key("Enter");
  const focused = () => app.eval("document.activeElement.dataset.pcol || document.activeElement.textContent");
  await app.until(() => app.eval("document.getElementById('sharedPopover').contains(document.activeElement)"), "focus in the picker");
  await app.key("Tab"); // past the pin of the order code, which cannot be hidden
  assert.equal(await focused(), "version");
  await app.key("Enter");
  assert.deepEqual(await keys(), defaults.filter((k) => k !== "version"));
  await app.key("Enter");
  await app.key("ArrowDown", { ctrl: true });
  assert.deepEqual((await keys()).slice(0, 3), ["code", "customer", "version"]);
  assert.equal(await focused(), "version");
  for (let i = 0; i < 4; i++) await app.key("Tab", { shift: true }); // over the first control round to the last: default columns
  await app.key("Enter");
  assert.deepEqual(await keys(), defaults);
  await app.key("Escape");
  assert.equal(await app.eval("document.activeElement.id"), "ordersColsBtn");
});

test("the row being edited keeps its pinned cell in place and uncovered while the table scrolls sideways", async () => {
  await app.open({ rows: 60 });
  await app.menuItem("customer", "pin");
  const ids = await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).slice(0, 17).map((tr) => Number(tr.dataset.id))");
  const row = (await app.orders()).rows.find((r) => r.status === "draft" && ids.includes(r.id));
  await app.dblclick('#ordersTbody tr[data-id="' + row.id + '"] td[data-col-key="customer"]');
  // Left edge of the pinned input, and what a click on it and on the pinned head would reach.
  const probe = () => app.eval(`(() => {
    const input = document.querySelector('tr.row-editing [data-edit-field="customer"]');
    if (!input) return null;
    const r = input.getBoundingClientRect();
    const hits = [0.1, 0.5, 0.9].map((f) => document.elementFromPoint(r.left + r.width * f, r.top + r.height / 2) === input);
    return { left: Math.round(r.left), head: Math.round(document.querySelector('${th("customer")}').getBoundingClientRect().left), hits };
  })()`);
  const was = await app.until(probe, "edit row");
  await app.eval("(document.getElementById('ordersTableWrap').scrollLeft = 260, new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(() => r(true)))))");
  assert.ok(await app.eval("document.getElementById('ordersTableWrap').scrollLeft") > 100);
  assert.deepEqual(await probe(), was);
  assert.deepEqual(was.hits, [true, true, true]);
});

test("the new row of Catalog follows its columns when they are moved and resized", async () => {
  await app.open({ rows: 60 });
  await app.click('#mainNav [data-tab="catalog"]');
  const NEW = { p_code: "prNewCode", p_name: "prNewName" };
  const at = (key) => app.eval("(() => { const h = Array.from(document.querySelectorAll('th[data-col-key=\"" + key + "\"]')).find((n) => n.closest('table').querySelector('#prNewCode')); const c = document.getElementById('" + NEW[key] + "').closest('td').getBoundingClientRect(); const r = h.getBoundingClientRect(); return { x: r.left + 24, y: r.top + 16, right: r.right, box: [r.left, r.right].map(Math.round), cell: [c.left, c.right].map(Math.round) }; })()");
  await app.until(() => app.eval("Boolean(document.querySelector('#prNewCode'))"), "catalog");
  const [code, name] = [await at("p_code"), await at("p_name")];
  assert.ok(code.box[0] < name.box[0]);
  await app.drag(name, { x: code.x - 20, y: code.y });
  await app.eval("Promise.all(document.getAnimations().map((a) => a.finished)).then(() => true)"); // the heads slide
  const moved = await at("p_name");
  assert.ok(moved.box[0] < (await at("p_code")).box[0]);
  await app.drag({ x: moved.right - 1, y: moved.y }, { x: moved.right + 39, y: moved.y });
  assert.equal((await at("p_name")).box[1] - moved.box[1], 40);
  for (const key of ["p_code", "p_name"]) { const n = await at(key); assert.deepEqual(n.cell, n.box, key); }
});

test("fitting a column to its content measures each cell in its own font", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  await app.click('#mainNav .sb-sub-btn[data-tab="archives"]');
  const cell = "#archListTbody td.mono";
  await app.until(() => app.eval("Boolean(document.querySelector('" + cell + "'))"), "archive list");
  await app.eval("(document.querySelector('" + cell + "').textContent = 'W'.repeat(3) + 'i'.repeat(30), true)"); // narrow letters only in the normal font
  await app.dblclick("#" + await app.eval("document.querySelector('" + cell + "').closest('table').id") + " [data-col-resize]");
  assert.deepEqual(await app.eval("(() => { const n = document.querySelector('" + cell + "'); return [n.scrollWidth <= n.clientWidth, n.offsetWidth < 400]; })()"), [true, true]);
});

test("the delivery column is offered, hidden at first, once the server knows deliveries; an older one shows nothing new", async () => {
  const picker = async () => {
    await app.click("#ordersColsBtn");
    const list = await app.eval("Array.from(document.querySelectorAll('#sharedPopover [data-pcol]')).map((b) => [b.dataset.pcol, b.getAttribute('aria-pressed')])");
    await app.key("Escape");
    return list;
  };
  await app.open({ rows: 60 });
  assert.equal((await picker()).some((c) => c[0] === "delivery"), false);

  const rows = (await app.orders()).rows;
  const [a, b, c] = rows.filter((r) => r.status === "ready").map((r) => r.id);
  const sum = (aggregate_state, more) => Object.assign({ delivery_seq: 1, sent_at: 1, target_device_count: 2, received_device_count: 1, seen_device_count: 0, first_received_at: 2, first_seen_at: null, seen_queued_offline: false, aggregate_state, wave_reason: null }, more);
  await app.control({ order: { id: a, delivery_seq: 1, delivery_summary: sum("received") } });
  await app.control({ order: { id: b, delivery_seq: 1, delivery_summary: sum("seen", { seen_queued_offline: true, seen_device_count: 1 }) } });
  await app.control({ order: { id: c, delivery_seq: 0 }, event: "local.refresh", data: { scope: "orders", generation: 50 } });
  await app.until(async () => (await picker()).some((x) => x[0] === "delivery"), "column offered");
  const list = await picker();
  assert.deepEqual(list[list.findIndex((x) => x[0] === "status") + 1], ["delivery", "false"]);
  assert.equal((await keys()).includes("delivery"), false);

  await app.click("#ordersColsBtn");
  await app.eval("(document.querySelector('#sharedPopover [data-pcol=\"delivery\"]').click(), true)");
  await app.key("Escape");
  const cell = (id) => app.until(() => app.eval("(() => { const n = document.querySelector('#ordersTbody tr[data-id=\"" + id + "\"] [data-col-key=\"delivery\"]'); return n && [n.textContent, Array.from(n.querySelectorAll('.badge')).map((x) => x.className)]; })()"), "cell " + id);
  const tr = (key, ...args) => app.eval("import('/js/core/store.js').then((m) => m.t(..." + JSON.stringify([key, ...args]) + "))");
  assert.deepEqual(await cell(a), [await tr("Delivery_StateReceivedMachineCount", 1, 2), ["badge badge-ready"]]);
  assert.deepEqual(await cell(b), [(await tr("Delivery_StateSeen")) + (await tr("Delivery_SeenQueuedOffline")), ["badge badge-done", "badge badge-draft"]]);
  assert.deepEqual(await cell(c), ["\u2014", []]);

  // The advanced filter knows no such field, so the column menu does not offer it.
  await app.eval("(document.querySelector('th[data-col-key=\"delivery\"]').scrollIntoView({ inline: 'center' }), true)");
  await app.click('[data-cf-col="delivery"]');
  const filterLabel = await tr("Office_FilterByValue");
  assert.equal(await app.eval("document.getElementById('sharedPopover').textContent.includes(" + JSON.stringify(filterLabel) + ")"), false);
  await app.key("Escape");
  await app.menu("delivery", 1);
  await app.until(async () => (await app.eval("document.querySelector('#ordersTbody tr[data-row-idx]').dataset.id")) === String(b), "seen first");
  assert.deepEqual(app.errors, []);
});
