// The export dialog of Orders and Reports (#223): ready-made and own templates, columns, rows, what locks the export, keyboard.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";
import { lowContrast } from "./low-contrast.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

const T = (key, ...args) => app.eval("import('/js/core/store.js').then((m) => m.t(..." + JSON.stringify([key, ...args]) + "))");
const list = (selector, read) => app.eval("Array.from(document.querySelectorAll(" + JSON.stringify(selector) + "), (n) => " + (read || "n.textContent") + ")");
const text = (selector) => app.eval("(document.querySelector(" + JSON.stringify(selector) + ") || {}).textContent");
const has = (selector) => app.eval("Boolean(document.querySelector(" + JSON.stringify(selector) + "))");
const isOpen = () => has("#xlModal:not(.hidden)");
const focused = () => app.eval("document.activeElement.dataset.fid || document.activeElement.id");
const heads = () => list("#xlPrev th", "n.dataset.k");
const ticked = () => list('#xlCols [aria-checked="true"]', "n.dataset.xlTick");
const current = () => app.eval("(document.querySelector('#xlTpls [aria-pressed=\"true\"]') || {dataset: {}}).dataset.xlTpl");
const count = () => app.eval("Number((/\\d+/.exec(document.querySelector('#xlInfo strong').textContent) || [NaN])[0])");
const inTable = (id) => app.eval("Number(document.getElementById('" + (id || "orders") + "FilterBox').dataset.resultCount)");
const chips = () => text("#ordersFilterChips");
const scopeLabel = () => text("#ordersScopeLabel");
const locked = () => app.eval("document.getElementById('xlGoBtn').disabled");
const why = () => text("#xlWhy");
const settled = () => app.until(async () => !(await has("#xlInfo[aria-busy='true']")), "rows loaded");
const writes = async (end) => (await app.control({})).writes.filter((w) => w.path.includes(end));
const toast = (value) => app.until(async () => (await text("#toastMsg")) === value, value);
const tpl = async (id) => { await app.click('#xlTpls [data-xl-tpl="' + id + '"]'); await settled(); };
const ids = (body) => body.rows.map((r) => r.id);

async function openExport(btn) {
  await app.until(async () => !(await isOpen()), "the dialog of the last export is closed");
  await app.click(btn || "#exportOrdersBtn");
  await app.until(isOpen, "dialog");
  await app.until(async () => !(await has("#xlMineLoading")), "own templates");
}
async function go(end) {
  const before2 = (await writes(end)).length;
  await app.click("#xlGoBtn");
  const all = await app.until(async () => { const w = await writes(end); return w.length > before2 ? w : null; }, "export request");
  return all[all.length - 1].body;
}
async function openReports(q) {
  await app.open(Object.assign({ actor: "coord-1", rows: 40 }, q));
  await app.click('#mainNav .sb-sub-btn[data-tab="reports"]');
  await app.until(() => has("#repItemsTableWrap[data-loaded-month]"), "reports loaded");
}
const OWN = (id, more) => Object.assign({ id: "00000000-0000-4000-8000-00000000000" + id, name: "Own " + id, screen: "orders", filter: "", scope: "current_quarter", sort: [], columns: ["code", "customer", "status", "qty"] }, more);
const at = (iso) => Date.parse(iso + "+07:00");
const due = (iso) => at(iso) / 1000;

// Orders on both sides of every limit of the four templates; today is 2026-12-16.
async function openBoundary() {
  await app.open({ rows: 13 });
  const all = (await app.orders()).rows.map((r) => r.id);
  const ready = { status: "pending", published_at: 1, ds918_status: "ready" };
  const sync = Object.assign({}, ready, { ds918_status: "syncing" });
  const draft = { status: "pending", published_at: null };
  const rows = {
    lateReady: { ...ready, expected_delivery_at: due("2026-12-15T23:59:00"), received_date: "2026-09-10" },
    todayReady: { ...ready, expected_delivery_at: due("2026-12-16T00:00:00") },
    lateSync: { ...sync, expected_delivery_at: due("2026-12-14T08:00:00") },
    lateDraft: { ...draft, expected_delivery_at: due("2026-12-15T08:00:00") },
    lastDay: { ...ready, expected_delivery_at: due("2026-12-23T23:59:00") },
    dayAfter: { ...ready, expected_delivery_at: due("2026-12-24T00:00:00") },
    noDue: { ...ready, expected_delivery_at: null, received_date: "2026-09-17" },
    soonDraft: { ...draft, expected_delivery_at: due("2026-12-19T10:00:00") },
    doneFirst: { status: "done", published_at: 1, expected_delivery_at: due("2026-12-16T10:00:00"), done_at: at("2026-12-01T00:00:00") },
    doneLast: { status: "done", published_at: 1, expected_delivery_at: null, done_at: at("2026-12-31T23:59:59") },
    doneBefore: { status: "done", published_at: 1, expected_delivery_at: due("2026-12-15T10:00:00"), done_at: at("2026-11-30T23:59:59") },
    cancelled: { status: "cancelled", published_at: 1, expected_delivery_at: due("2026-12-15T10:00:00"), done_at: null },
    cancelledSoon: { status: "cancelled", published_at: 1, expected_delivery_at: due("2026-12-17T10:00:00"), done_at: null }
  };
  const names = Object.keys(rows);
  for (let i = 0; i < names.length; i++) await app.control({ order: { id: all[i], ...rows[names[i]] } });
  return (body) => ids(body).map((id) => names[all.indexOf(id)]);
}

test("the four ready-made templates of Orders: orders, sequence, columns and period, with orders on every limit", async () => {
  const names = await openBoundary();
  const want = {
    waiting: [["lateReady", "todayReady", "lastDay", "dayAfter", "noDue"], ["code", "customer", "status", "printer", "material", "performer", "dims", "qty", "due"], "Office_Scope_Open"],
    overdue: [["lateSync", "lateReady"], ["code", "customer", "status", "due", "performer", "printer"], "Office_Scope_Open"],
    next7: [["todayReady", "soonDraft", "lastDay"], ["code", "customer", "status", "due", "performer", "qty"], "Office_Scope_Open"],
    done: [["doneFirst", "doneLast"], ["code", "customer", "status", "doneAt", "performer", "area"], "Office_Scope_Month"]
  };
  for (const [id, [orders, columns, scope]] of Object.entries(want)) {
    await openExport();
    await tpl(id);
    assert.equal(await count(), orders.length, id);
    assert.equal(await inTable(), orders.length, id);
    assert.deepEqual(await heads(), columns, id);
    assert.equal(await scopeLabel(), await T(scope), id);
    const body = await go("/exports/xlsx");
    assert.deepEqual([names(body), body.columns, body.scope, body.selected_ids], [orders, columns, "filtered", []], id);
    await toast(await T("Office_ExportedRows", orders.length));
    assert.equal(await isOpen(), false, id);
  }
  assert.deepEqual(app.errors, []);
});

test("the period of unfinished orders: any receiving day, neither finished nor cancelled, and red rows are the overdue template", async () => {
  await app.open({ rows: 200 });
  const all = (await app.orders()).rows;
  await app.click("#ordersScopeBtn");
  assert.deepEqual(await list("#sharedPopover [data-scope]", "n.dataset.scope"), ["today", "current_week", "current_month", "current_quarter", "open", "all_server"]);
  assert.match(await text('#sharedPopover [data-scope="open"]'), new RegExp(await T("Office_Scope_OpenDesc")));
  assert.equal(await text('#sharedPopover [data-scope="open"] .pop-item-count'), String(all.filter((r) => !["done", "cancelled"].includes(r.status)).length));
  await app.click('#sharedPopover [data-scope="open"]');
  await app.until(() => has('#ordersTableWrap[data-loaded-scope="open"]'), "unfinished orders");
  assert.equal(await inTable(), all.filter((r) => !["done", "cancelled"].includes(r.status)).length);
  // The other periods cannot be counted from a load without finished orders.
  await app.click("#ordersScopeBtn");
  assert.deepEqual(await list("#sharedPopover [data-scope]", "n.dataset.scope + (n.querySelector('.pop-item-count') ? '+' : '')"), ["today", "current_week", "current_month", "current_quarter", "open+", "all_server"]);
  await app.key("Escape");
  await openExport();
  await tpl("overdue");
  assert.equal(await count(), all.filter((r) => ["ready", "sync"].includes(r.status) && r.due_sort && r.due_sort < due("2026-12-16T00:00:00")).length);
  await app.key("Escape");
  assert.equal(await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).every((tr) => tr.querySelector('.cell-overdue'))"), true);
});

test("the three ready-made templates of Reports", async () => {
  await openReports();
  const want = {
    payroll: ["code", "customer", "performer", "area", "doneAt", "dims", "qty", "printer"],
    customers: ["code", "customer", "performer", "area", "doneAt", "material", "dims", "qty"],
    printers: ["code", "customer", "performer", "area", "doneAt", "printer", "material", "qty"]
  };
  const sorts = { payroll: ["performer", "doneAt_sort"], customers: ["customer", "doneAt_sort"], printers: ["printer", "material"] };
  const rows = await app.eval("Promise.all([import('/js/views/reports-view.js'), fetch('/local/api/reports/monthly?year_month=2026-12', { headers: { 'X-PrintWork-Local-Token': 'qa-csrf' } }).then((r) => r.json())]).then(([m, d]) => d.live_items.map((i) => m.projectReportItem(i)))");
  await app.control({ event: "local.refresh", data: { scope: "reports" } }); // the read above took the load id of the page
  await app.until(() => has("#repItemsTableWrap[data-loaded-month]"), "reports loaded again");
  for (const [id, columns] of Object.entries(want)) {
    await openExport("#repExportBtn");
    await tpl(id);
    assert.equal(await count(), 4);
    const body = await go("/live/export");
    assert.deepEqual([body.columns, body.format, body.scope], [columns, "xlsx", "filtered"]);
    const byId = new Map(rows.map((r) => [r.id, r]));
    const keyOf = (r) => sorts[id].map((k) => r[k]);
    const seq = body.order_ids.map((x) => keyOf(byId.get(x)));
    for (let i = 1; i < seq.length; i++) {
      const [a, b] = [seq[i - 1], seq[i]];
      const first = String(a[0]).localeCompare(String(b[0]), "vi");
      assert.ok(first < 0 || (first === 0 && (a[1] <= b[1] || String(a[1]).localeCompare(String(b[1]), "vi") <= 0)), id + " " + JSON.stringify(seq));
    }
  }
});

test("reports without a template: the shown columns and the required ones, never the status; CSV too", async () => {
  await openReports({ actor: "mgr-1" });
  await openExport("#repExportBtn");
  assert.deepEqual(await heads(), ["code", "version", "customer", "printer", "material", "performer", "area", "due", "doneAt", "zone"]);
  assert.equal(await has('#xlCols [data-xl-tick="status"]'), false);
  await app.click('#xlFoot [data-fid="seg:fmt:csv"]');
  assert.equal(await text("#xlGoBtn"), await T("Export_GoCsv"));
  const body = await go("/live/export");
  assert.deepEqual([body.format, body.columns.includes("zone"), body.order_ids.length], ["csv", true, 4]);
  await openReports({ actor: "coord-1" });
  await openExport("#repExportBtn");
  assert.equal((await heads()).includes("zone"), false);
  assert.equal(await has('#xlCols [data-xl-tick="zone"]'), false);
});

const pick = async (...rows) => {
  for (let i = 0; i < rows.length; i++) await app.click('#ordersTbody tr[data-row-idx="' + rows[i] + '"] td[data-col-key="customer"]', i ? { ctrl: true } : undefined);
};

test("one picked row exports the whole table unless asked, two export the two; the table comes back as it was", async () => {
  await app.open({ rows: 60 });
  await app.menu("customer", 0);
  await pick(1);
  assert.equal(await app.eval("document.getElementById('exportOrdersBadge').classList.contains('hidden')"), true); // one row only shows its details
  await openExport();
  assert.equal(await count(), 60);
  await app.click('#xlInfo [data-fid="seg:rows:picked"]');
  assert.equal(await count(), 1);
  const one = await go("/exports/xlsx");
  assert.deepEqual([one.scope, one.selected_ids.length, one.rows.length], ["selection", 1, 60]);
  await toast(await T("Office_ExportedPicked", 1));

  await pick(1, 3);
  const mine = await list("#ordersTbody tr.selected", "Number(n.dataset.id)");
  await openExport();
  assert.equal(await count(), 2);
  await tpl("overdue");
  assert.equal(await has('#xlInfo [data-xl-seg="rows"]'), false); // a template starts without picked rows
  assert.equal(await scopeLabel(), await T("Office_Scope_Open"));
  await tpl("table");
  assert.deepEqual([await count(), await chips(), await scopeLabel()], [2, "", await T("Office_Scope_AllServer")]);
  assert.deepEqual(await list("#ordersTbody tr.selected", "Number(n.dataset.id)"), mine);
  assert.equal(await app.eval("document.querySelector('th[data-col-key=\"customer\"]').getAttribute('aria-sort')"), "ascending");
  const two = await go("/exports/xlsx");
  assert.deepEqual([two.scope, two.selected_ids.slice().sort()], ["selection", mine.slice().sort()]);

  await openExport();
  await tpl("overdue");
  const shown = await count();
  await app.key("Escape");
  assert.deepEqual([await isOpen(), await inTable(), await scopeLabel(), await focused()], [false, shown, await T("Office_Scope_Open"), "exportOrdersBtn"]);
});

test("a required column stays, by mouse and by keyboard; other columns move and leave, and the saved template does not change", async () => {
  await app.open({ rows: 60 });
  await app.control({ templates: [OWN(1)] });
  await openExport();
  await tpl(OWN(1).id);
  await app.click('#xlCols [data-xl-tick="customer"]');
  await app.key(" ");
  assert.deepEqual(await ticked(), ["code", "customer", "status", "qty"]);
  assert.equal(await text("#xlLive"), await T("Export_MustSay", await T("Col_Customer")));
  await app.click('#xlCols [data-xl-tick="material"]');
  assert.deepEqual(await heads(), ["code", "customer", "status", "qty", "material"]);
  await app.key("ArrowUp", { alt: true });
  await app.key("ArrowUp", { alt: true });
  assert.deepEqual([await heads(), await focused()], [["code", "customer", "material", "status", "qty"], "col:material"]);
  assert.equal(await text("#xlLive"), await T("Export_ColPlace", await T("Col_Material"), 3, 5));
  await app.click('#xlCols [data-xl-col="qty"] [data-xl-move="-1"]');
  assert.deepEqual(await heads(), ["code", "customer", "material", "qty", "status"]);
  const grip = (key) => app.center('#xlCols [data-xl-col="' + key + '"] .col-pick-grip');
  await app.drag(await grip("qty"), await grip("code"));
  await app.until(async () => (await heads())[0] === "qty", "dragged to the top");
  const [from, to] = [await grip("status"), await grip("qty")];
  await app.mouse("mousePressed", from);
  await app.mouse("mouseMoved", { x: from.x, y: from.y - 20 });
  await app.mouse("mouseMoved", to);
  await app.key("Escape"); // gives the drag up, not the dialog
  await app.mouse("mouseReleased", to);
  assert.deepEqual([await heads(), await isOpen()], [["qty", "code", "customer", "material", "status"], true]);
  assert.equal(await has("#xlUpdateBtn"), true);
  assert.equal(await text('#xlTpls [data-xl-tpl="' + OWN(1).id + '"] .pop-tag'), await T("Export_Changed"));
  const body = await go("/exports/xlsx");
  assert.deepEqual(body.columns, ["qty", "code", "customer", "material", "status"]);
  assert.deepEqual(await writes("/export-templates/"), []);
  await openExport();
  await tpl(OWN(1).id);
  assert.deepEqual(await heads(), OWN(1).columns);
  await app.click('#xlCols [data-xl-tick="qty"]');
  await app.click("#xlUpdateBtn");
  await toast(await T("Export_Updated"));
  const [put] = await writes("/export-templates/");
  assert.deepEqual([put.method, put.path.slice(-36), put.body.columns, put.body.name, put.body.scope], ["PUT", OWN(1).id, ["code", "customer", "status"], "Own 1", "current_quarter"]);
  assert.equal(await has("#xlUpdateBtn"), false);
});

test("a template with a column that is gone, one this role may not see, or without a required one", async () => {
  await app.open({ actor: "coord-1", rows: 60 });
  await app.control({ templates: [OWN(1, { columns: ["code", "approver", "customer", "zone", "status"] }), OWN(2, { columns: ["qty", "code"] })] });
  await openExport();
  await tpl(OWN(1).id);
  assert.deepEqual(await heads(), ["code", "customer", "status"]);
  assert.ok((await list("#xlInfo .xl-warn")).includes(await T("Export_LostGone", "approver, " + await T("Col_LastNetworkZone"))));
  assert.deepEqual(await writes("/export-templates/"), []);
  await app.click("#xlUpdateBtn");
  await toast(await T("Export_Updated"));
  assert.deepEqual((await writes("/export-templates/"))[0].body.columns, ["code", "customer", "status"]);
  assert.deepEqual(await list("#xlInfo .xl-warn"), []);
  await tpl(OWN(2).id);
  assert.deepEqual(await heads(), ["qty", "code", "customer", "status"]);
  assert.equal(await has("#xlUpdateBtn"), false);
});

test("a column this data lacks is told, and updating the template keeps it", async () => {
  await openReports();
  await app.control({ templates: [OWN(1, { screen: "reports", scope: null, columns: ["code", "customer", "performer", "area", "doneAt", "finishes", "qty"] })] });
  await openExport("#repExportBtn");
  await tpl(OWN(1).id);
  assert.ok((await list("#xlInfo .xl-warn")).includes(await T("Export_LostHere", await T("Col_PostProcesses"))));
  await app.click('#xlCols [data-xl-tick="qty"]');
  await app.click("#xlUpdateBtn");
  await toast(await T("Export_Updated"));
  assert.deepEqual((await writes("/export-templates/"))[0].body.columns, ["code", "customer", "performer", "area", "doneAt", "finishes"]);
});

test("a filter that cannot be read or a period of a newer version is not applied, and no export leaves", async () => {
  await app.open({ actor: "coord-1", rows: 60 });
  await app.control({ templates: [OWN(1, { filter: "nguon:office_lan" }), OWN(2, { filter: "so_luong:>=abc" }), OWN(3, { scope: "next_month", filter: "trang_thai:ready" }), OWN(4, { filter: 'khach_hang:"' })] });
  await openExport();
  await tpl("waiting");
  const kept = [await chips(), await scopeLabel(), await inTable()];
  for (const [n, key] of [[1, "Export_BlockFilter"], [2, "Export_BlockFilter"], [3, "Export_BlockScope"], [4, "Export_BlockFilter"]]) {
    await tpl(OWN(n).id);
    assert.deepEqual([await chips(), await scopeLabel(), await inTable()], kept, "table of template " + n);
    assert.deepEqual([await locked(), await why(), await text("#xlInfo .xl-warn"), await text("#xlInfo strong")], [true, await T("Export_WhyBlocked"), await T(key), await T("Export_NotApplied")]);
    assert.equal(await app.eval("document.getElementById('xlSaveBtn').disabled"), true);
    assert.equal((await list("#xlPrev tbody tr")).length, 0);
    await app.click("#xlGoBtn");
  }
  assert.deepEqual(await writes("/exports/xlsx"), []);
  await tpl("table");
  assert.deepEqual([await count(), await locked(), await chips()], [60, false, ""]);
});

test("a renamed printer or customer gives no order, which locks the export and says why", async () => {
  await app.open({ rows: 60 });
  await app.control({ templates: [OWN(1, { filter: 'may_in:="Gone printer"' })] });
  await openExport();
  await tpl(OWN(1).id);
  assert.deepEqual([await count(), await locked(), await why()], [0, true, await T("Export_WhyNone")]);
  assert.equal(await text("#xlPrev .xl-prev-msg"), await T("Export_NoneTemplate", "\u2068Own 1\u2069"));
  assert.equal(await app.eval("document.getElementById('xlGoBtn').getAttribute('aria-describedby')"), "xlWhy");
});

test("own dates cannot be saved, a free word is explained, a mistyped filter locks the export until a template replaces it", async () => {
  await app.open({ rows: 60 });
  await app.click("#ordersScopeBtn");
  await app.click("#sharedPopover .pw-scope-range .btn-primary");
  await app.until(() => has('#ordersTableWrap[data-loaded-scope="custom"]'), "own dates");
  await openExport();
  assert.deepEqual([await app.eval("document.getElementById('xlSaveBtn').disabled"), await text("#xlSaveWhy")], [true, await T("Export_SaveWhyCustom")]);
  await tpl("waiting");
  assert.equal(await app.eval("document.getElementById('xlSaveBtn').disabled"), false);
  await tpl("table");
  assert.equal(await has("#xlSaveWhy"), true);
  await app.key("Escape");

  await app.open({ rows: 60 });
  await app.click("#ordersSearch");
  await app.type("Studio"); // not committed: opening the dialog takes it, so table and file agree
  await openExport();
  assert.ok((await list("#xlInfo .xl-note")).includes(await T("Export_FreeText", "Studio")));
  assert.equal(await count(), await inTable());
  assert.ok(await count() < 60);
  await app.key("Escape");

  await app.click("#ordersSearch");
  await app.type("so_luong:>=abc");
  await openExport();
  assert.deepEqual([await locked(), await why(), await has("#sharedPopover.open")], [true, await T("Office_ExportFilterError"), false]);
  await app.click("#xlGoBtn");
  await tpl("waiting");
  assert.deepEqual([await locked(), await app.eval("document.getElementById('ordersSearch').value")], [false, ""]);
  await tpl("table");
  assert.deepEqual([await locked(), await app.eval("document.getElementById('ordersSearch').value")], [true, "so_luong:>=abc"]);
  assert.deepEqual(await writes("/exports/xlsx"), []);
});

test("while another period loads the export is locked; the load id is the one of the click", async () => {
  await app.open({ rows: 60 });
  await openExport();
  await app.control({ faults: { load: { delay_ms: 700 } } });
  await app.click('#xlTpls [data-xl-tpl="waiting"]');
  assert.deepEqual([await locked(), await why(), await text("#xlInfo strong")], [true, await T("Export_WhyLoading"), await T("Office_Loading")]);
  await settled();
  await app.control({ faults: {} });
  const body = await go("/exports/xlsx");
  assert.match(body.load_id, /^order-statistics-/); // the dialog opened on "orders-"
});

test("the server moved on: the table is read again and every choice in the dialog stays", async () => {
  await app.open({ rows: 60 });
  await openExport();
  await tpl("overdue");
  await app.click('#xlCols [data-xl-tick="note"]');
  const before2 = await heads();
  await app.control({ faults: { export: { status: 409, error_code: "stale_view", times: 1 } } });
  const loads = (await app.control({})).loads.length;
  await go("/exports/xlsx");
  await app.until(async () => (await app.control({})).loads.length > loads, "read again");
  await settled();
  assert.deepEqual([await isOpen(), await current(), await heads(), await focused()], [true, "overdue", before2, "go"]);
  await go("/exports/xlsx");
  await app.until(async () => !(await isOpen()), "exported");
});

test("the save dialog of Windows was closed: the dialog stays, nothing is claimed", async () => {
  await app.open({ rows: 60 });
  await app.control({ faults: { export: { cancelled: true } } });
  await openExport();
  await go("/exports/xlsx");
  await app.until(async () => !(await locked()), "ready again");
  assert.deepEqual([await isOpen(), await focused(), await has("#pwToast.show")], [true, "go", false]);
});

test("more than 2,000 orders lock the export of the table, and a template with fewer opens it", async () => {
  await app.open({ rows: 2001 });
  await openExport();
  assert.deepEqual([await locked(), await why()], [true, await T("Office_ExportTruncated")]);
  await tpl("overdue");
  assert.equal(await locked(), false);
});

test("a period that does not load: the reason is told, nothing can be exported, picking the template again retries", async () => {
  await app.open({ rows: 60 });
  await openExport();
  await app.control({ faults: { load: { status: 503, error_code: "server_unreachable", times: 1 } } });
  await tpl("waiting");
  assert.equal(await locked(), true);
  assert.ok((await text("#xlInfo .xl-warn")).startsWith(await T("Office_LoadFailed", await T("Office_Scope_Open"))));
  await tpl("waiting");
  assert.deepEqual([await locked(), await scopeLabel()], [false, await T("Office_Scope_Open")]);
});

test("closed month: every order, chosen columns and the sort of the template, no filter; the reports button of the version opens it", async () => {
  await openReports();
  await app.click("#repItemsSearch");
  await app.type('may_in:"UV"');
  await app.key("Enter");
  await app.click('#repSnapTbody tr[data-snap-id="201"]');
  await app.click("#repExportSelectedSnapBtn");
  await app.until(isOpen, "dialog");
  await app.until(async () => !(await has("#xlMineLoading")), "own templates");
  assert.equal(await app.eval("document.querySelector('[data-fid=\"seg:src:snap\"]').getAttribute('aria-checked')"), "true");
  assert.deepEqual([(await heads()).length, await count(), await text('#xlTpls [data-xl-tpl="table"]')], [15, 3, await T("Export_TplAll")]);
  assert.ok((await list("#xlInfo p")).includes(await T("Export_SnapLive")));
  assert.equal(await has('#xlFoot [data-xl-seg="fmt"]'), false);
  await tpl("payroll");
  const body = await go("/201/xlsx");
  assert.deepEqual(body, { columns: ["code", "customer", "performer", "area", "doneAt", "dims", "qty", "printer"], sort: [{ key: "performer", dir: "asc" }, { key: "doneAt", dir: "asc" }] });
  await toast(await T("Office_ExportedRows", 3));
  // Two versions picked name none: the open table comes first, and the newest version is one click away.
  await app.click('#repSnapTbody tr[data-snap-id="202"]', { ctrl: true });
  await openExport("#repExportBtn");
  assert.equal(await app.eval("document.querySelector('[data-fid=\"seg:src:live\"]').getAttribute('aria-checked')"), "true");
  await app.click('[data-fid="seg:src:snap"]');
  assert.equal(await count(), 4);
});

test("closed month that is gone: the list is read again, and the focus returns to the button drawn anew", async () => {
  await openReports();
  await app.click('#repSnapTbody tr[data-snap-id="202"]');
  await app.eval("(document.getElementById('repExportSelectedSnapBtn').dataset.old = '1', true)");
  await openExport("#repExportSelectedSnapBtn");
  const loads = async () => (await app.control({})).loads.filter((x) => x.includes("/reports/")).length;
  const before = await loads();
  await app.control({ faults: { reportExport: { status: 404, error_code: "not_found" } } });
  await app.click("#xlGoBtn");
  await toast(await T("Err_not_found"));
  await app.until(async () => (await loads()) > before && !(await app.eval("(document.getElementById('repExportSelectedSnapBtn') || { dataset: { old: 1 } }).dataset.old")), "drawn anew");
  assert.equal(await isOpen(), true);
  await app.key("Escape");
  assert.equal(await app.eval("document.activeElement.id"), "repExportSelectedSnapBtn");
});

test("an older server: no own templates, and a closed month keeps all its columns", async () => {
  await openReports();
  await app.control({ faults: { old_templates: true } });
  await openExport("#repExportBtn");
  assert.equal((await list("#xlTpls h3")).includes(await T("Export_Mine")), false);
  assert.equal(await app.eval("document.getElementById('xlSave').getClientRects().length"), 0);
  await tpl("payroll");
  assert.equal((await heads()).length, 8);
  await app.click('[data-fid="seg:src:snap"]');
  assert.deepEqual([(await heads()).length, await current(), await app.eval("document.querySelector('[data-xl-tpl=\"payroll\"]').disabled")], [15, "table", true]);
  assert.ok((await text("#xlColsHead")).includes(await T("Export_ColsFixed")));
  await app.click('#xlCols [data-xl-tick="note"]');
  assert.equal((await heads()).length, 15);
  assert.deepEqual(await go("/202/xlsx"), {});
});

test("saving: name checks, a lost server keeps everything, the same id is sent again, and the template is there after a new sign-in", async () => {
  await app.open({ rows: 60 });
  assert.equal(await app.eval("isSecureContext && typeof crypto.randomUUID"), "function"); // http://127.0.0.1 counts as secure
  await openExport();
  await tpl("overdue");
  await app.click('#xlCols [data-xl-tick="qty"]');
  await app.click("#xlSaveBtn");
  assert.equal(await focused(), "name");
  const err = () => text("#xlSave .xl-err");
  await app.key("Enter");
  assert.equal(await err(), await T("Export_NameEmpty"));
  await app.type((await T("Export_TplWaiting")).toUpperCase());
  await app.key("Enter");
  assert.equal(await err(), await T("Export_NameReady"));
  await app.eval("(document.getElementById('xlName').select(), true)");
  await app.type('  <img src=x onerror="alert(1)"> \u0110\u1ec1  ');
  await app.control({ faults: { template_save: { status: 503, error_code: "server_unreachable" } } });
  await app.key("Enter");
  await app.until(async () => (await err()) === await T("Export_SaveLost"), "lost");
  assert.equal(await focused(), "name");
  await app.control({ faults: {} });
  await app.key("Enter");
  await toast(await T("Export_Saved"));
  const sent = await writes("/export-templates/");
  assert.equal(sent.length, 2);
  assert.equal(sent[0].path, sent[1].path);
  const name = '<img src=x onerror="alert(1)"> \u0110\u1ec1';
  assert.deepEqual(sent[1].body, { name, screen: "orders", filter: await app.eval("import('/js/views/export-templates.js').then((m) => m.TEMPLATES.orders.find((x) => x.id === 'overdue').filter)"),
    scope: "open", sort: [{ key: "due", dir: "asc" }], columns: ["code", "customer", "status", "due", "performer", "printer", "qty"] });
  const id = sent[1].path.slice(-36);
  assert.deepEqual([await current(), await focused(), await text('#xlTpls [data-xl-tpl="' + id + '"]'), await has("#xlModal img")], [id, "tpl:" + id, name, false]);

  // The same name again, whatever the case: refused, then the old one is replaced in place.
  await tpl("done");
  await app.click("#xlSaveBtn");
  await app.type(name.toLowerCase());
  await app.key("Enter");
  assert.equal(await err(), await T("Export_NameTwin"));
  await app.click("#xlReplaceBtn");
  await toast(await T("Export_Replaced"));
  const put = (await writes("/export-templates/")).pop();
  assert.deepEqual([put.path.slice(-36), put.body.scope, put.body.name], [id, "current_month", name]);

  await app.page.navigate(app.base + "/office/office2000-coord-1/?theme=light&rows=60&keepLayout=1");
  await app.until(() => has("#ordersTableWrap[data-loaded-scope]"), "boot");
  await openExport();
  await tpl(id);
  assert.deepEqual([await heads(), await scopeLabel()], [["code", "customer", "status", "doneAt", "performer", "area"], await T("Office_Scope_Month")]);
});

test("rename and delete from the row menu, by keyboard; Escape closes one thing at a time", async () => {
  await app.open({ rows: 60 });
  await app.control({ templates: [OWN(1), OWN(2)] });
  await openExport();
  assert.equal(await focused(), "tpl:table");
  for (let i = 0; i < 5; i++) await app.key("ArrowDown");
  assert.equal(await focused(), "tpl:" + OWN(1).id);
  await app.key("ArrowRight");
  assert.equal(await focused(), "more:" + OWN(1).id);
  await app.key("Enter");
  await app.key("Escape");
  assert.deepEqual([await has("#sharedPopover.open"), await isOpen(), await focused()], [false, true, "more:" + OWN(1).id]);
  await app.key("Enter");
  await app.key("Enter"); // the first item: rename
  assert.equal(await app.eval("document.getElementById('xlName').value"), "Own 1");
  await app.key("Escape");
  assert.deepEqual([await has("#xlName"), await isOpen(), await focused()], [false, true, "more:" + OWN(1).id]);
  await app.key("Enter");
  await app.key("Enter");
  await app.type("own 2");
  await app.key("Enter");
  assert.equal(await text("#xlSave .xl-err"), await T("Export_NameTwinRename"));
  assert.equal(await has("#xlReplaceBtn"), false);
  await app.eval("(document.getElementById('xlName').select(), true)");
  await app.type("Renamed");
  await app.key("Enter");
  await toast(await T("Export_Renamed"));
  const put = (await writes("/export-templates/")).pop();
  assert.deepEqual([put.body.name, put.body.columns, put.path.slice(-36)], ["Renamed", OWN(1).columns, OWN(1).id]);
  assert.equal(await focused(), "more:" + OWN(1).id);

  await tpl(OWN(1).id);
  const askDelete = async () => {
    await app.click('[data-fid="more:' + OWN(1).id + '"]');
    await app.key("ArrowDown");
    await app.key("Enter");
    await app.until(() => has("#pwConfirmModal:not(.hidden) .btn-danger"), "question");
    await app.until(() => app.eval("document.getElementById('pwConfirmCard').contains(document.activeElement)"), "question focused");
  };
  await askDelete();
  assert.equal(await text("#pwConfirmMsg"), await T("Export_DeleteAsk", "\u2068Renamed\u2069"));
  assert.equal(await app.eval("(() => { const r = document.getElementById('pwConfirmCard').getBoundingClientRect(); return document.getElementById('pwConfirmCard').contains(document.elementFromPoint(r.left + 40, r.top + 30)); })()"), true); // above the dialog
  await app.key("Escape");
  assert.deepEqual([await isOpen(), await focused(), (await writes("/export-templates/")).filter((w) => w.method === "DELETE").length], [true, "more:" + OWN(1).id, 0]);
  await askDelete();
  await app.click("#pwConfirmCard .btn-danger");
  await toast(await T("Export_Deleted"));
  await settled();
  assert.deepEqual([await current(), await focused(), await has('[data-xl-tpl="' + OWN(1).id + '"]'), await scopeLabel()], ["table", "tpl:table", false, await T("Office_Scope_AllServer")]);
});

test("fifty templates are the limit, and a list that does not load can be asked for again", async () => {
  await app.open({ rows: 60 });
  const many = Array.from({ length: 50 }, (_, i) => OWN(0, { id: "00000000-0000-4000-8000-0000000001" + String(i).padStart(2, "0"), name: "N" + i, screen: i % 2 ? "orders" : "reports" }));
  await app.control({ templates: many, faults: { templates: { status: 503, error_code: "server_unreachable" } } });
  await openExport();
  assert.ok((await text("#xlTpls .xl-empty")).startsWith(await T("Export_MineFailed")));
  assert.equal(await app.eval("document.getElementById('xlSaveBtn').disabled"), true);
  await tpl("waiting"); // the ready-made ones still work
  assert.equal(await locked(), false);
  await app.control({ faults: {} });
  await app.click('[data-fid="reload"]');
  await app.until(async () => (await list("#xlTpls [data-xl-more]")).length === 25, "own templates of this table");
  await app.click("#xlSaveBtn");
  await app.type("One more");
  await app.key("Enter");
  assert.equal(await text("#xlSave .xl-err"), await T("Export_TooMany", 50));
  assert.deepEqual(await writes("/export-templates/"), []);
});

test("keyboard: the focus stays inside, the shortcuts of the page rest, radio groups turn with the arrows", async () => {
  await app.open({ rows: 60 });
  await pick(1, 3);
  const sidebar = await app.eval("document.getElementById('pwSidebar').className");
  await app.eval("(document.getElementById('exportOrdersBtn').focus(), true)");
  await app.key("Enter");
  await app.until(isOpen, "dialog");
  await app.until(async () => !(await has("#xlMineLoading")), "own templates"); // their arrival redraws the list under the Tab key
  assert.equal(await focused(), "tpl:table");
  await app.key("b", { ctrl: true });
  await app.key("a", { ctrl: true });
  assert.deepEqual([await app.eval("document.getElementById('pwSidebar').className"), (await list("#ordersTbody tr.selected")).length], [sidebar, 2]);
  const inside = () => app.eval("document.getElementById('xlCard').contains(document.activeElement)");
  const seen = new Set();
  for (let i = 0; i < 12; i++) { await app.key("Tab"); assert.equal(await inside(), true); seen.add(await focused()); }
  for (const stop of ["seg:rows:picked", "col:code", "save", "go", "cancel", "xlPrev", "tpl:table"]) assert.ok(seen.has(stop), stop + " in " + Array.from(seen).join(" "));
  await app.eval("(document.getElementById('xlCard').focus(), true)");
  await app.key("Tab", { shift: true });
  assert.equal(await focused(), "go");
  await app.eval("(document.querySelector('[data-fid=\"seg:rows:picked\"]').focus(), true)");
  await app.key("ArrowLeft");
  assert.deepEqual([await focused(), await count()], ["seg:rows:filtered", 60]);
  await app.key("Escape");
  assert.deepEqual([await isOpen(), await focused()], [false, "exportOrdersBtn"]);
  // A double click on the button opens the dialog, and its second half does not close it.
  await app.dblclick("#exportOrdersBtn");
  assert.equal(await isOpen(), true);
  await app.clickAt({ x: 20, y: 450 });
  assert.equal(await isOpen(), false);
});

// ---------- Findings of the review ----------
const live = () => text("#xlLive");
const inside = () => app.eval("document.getElementById('xlCard').contains(document.activeElement)");
const editing = () => has("tr.row-editing");
const rowsOf = async (status) => (await app.orders()).rows.filter((r) => r.status === status).map((r) => r.id);
const noticeOf = (id) => '[data-notice="unsaved-' + id + '"]';
const setPeriod = async (scope) => {
  await app.click("#ordersScopeBtn");
  await app.click('#sharedPopover [data-scope="' + scope + '"]');
  await app.until(() => has('#ordersTableWrap[data-loaded-scope="' + scope + '"]'), scope);
};
// Opens the first order of a status on screen for editing and returns its id; its customer is selected.
// not: printers to pass over, the harness gives them sizes and materials they cannot take.
async function editRow(status, not) {
  const id = await app.eval("Number(Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).find((tr) => /badge-" + status + "/.test(tr.innerHTML) && !/" + (not || "Taimes T5") + "/.test(tr.textContent)).dataset.id)");
  await app.dblclick('#ordersTbody tr[data-id="' + id + '"] td[data-col-key="customer"]');
  await app.until(() => app.eval("document.activeElement.dataset.editField === 'customer'"), "edit row");
  await app.key("a", { ctrl: true });
  return id;
}

test("a row edit that is refused does not stay open behind the dialog: the count, the table and the file are one", async () => {
  for (const by of ["mouse", "Enter"]) {
    await app.open({ rows: 60 });
    const want = (await rowsOf("ready")).sort();
    await setPeriod("current_month"); // holds only some of the waiting orders
    assert.ok((await inTable()) < 60);
    const id = await editRow("ready");
    await app.key("Delete");
    await openExport();
    await app.until(() => has(noticeOf(id)), "the typed text waits in a line");
    assert.deepEqual([await editing(), await inside()], [false, true], by);
    await tpl("waiting");
    assert.deepEqual([await count(), await inTable(), await inside()], [want.length, want.length, true], by);
    const sent = (await writes("/exports/xlsx")).length;
    if (by === "mouse") await app.click("#xlGoBtn");
    else {
      await app.eval("(document.getElementById('xlGoBtn').focus(), true)");
      await app.key("Enter");
    }
    const all = await app.until(async () => { const w = await writes("/exports/xlsx"); return w.length > sent ? w : null; }, "export request");
    assert.deepEqual(ids(all.pop().body).sort(), want, by);
    await toast(await T("Office_ExportedRows", want.length));
    await app.click(noticeOf(id) + " button");
    await app.until(() => app.eval("document.activeElement.dataset.editField === 'customer' && document.activeElement.value === ''"), "the input is back");
  }
});

test("a save refused while the dialog is open, a detail that arrives late and a conflict: nothing opens or takes the focus behind it", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  const id = await editRow("draft");
  await app.type("Khach giu lai");
  await app.control({ faults: { save: { status: 503, error_code: "server_unavailable", times: 1, delay_ms: 700 } } });
  await openExport();
  await app.until(() => has(noticeOf(id)), "the typed text waits in a line");
  assert.deepEqual([await editing(), await isOpen(), await inside()], [false, true, true]);
  await app.key("Escape");
  await app.click(noticeOf(id) + " button");
  await app.until(() => app.eval("document.activeElement.value === 'Khach giu lai'"), "the input is back");
  await app.key("Escape");

  await app.control({ faults: { [id]: { delay_ms: 400 } } });
  await app.dblclick('#ordersTbody tr[data-id="' + id + '"] td[data-col-key="customer"]');
  await openExport();
  await new Promise((r) => setTimeout(r, 700));
  assert.deepEqual([await editing(), await inside()], [false, true]);
  await app.key("Escape");

  await app.control({ faults: {} });
  await editRow("draft");
  await app.type("Cua toi");
  await app.control({ order: { id, customer_name: "Cua nguoi khac" }, faults: { save: { delay_ms: 500 } } });
  await openExport();
  await app.until(() => has("#ordersConflict"), "conflict asked");
  await app.key("Escape");
  await app.until(() => has(noticeOf(id)), "the typed text waits in a line");
  assert.deepEqual([await editing(), await isOpen(), await inside()], [false, true, true]);

  // A coordinator is asked for a reason, above the dialog that the keyboard opened.
  await app.open({ rows: 60 });
  const ready = await editRow("(ready|sync)", "Taimes T5|Mimaki JV100");
  await app.type("Khach B");
  await app.eval("(document.getElementById('exportOrdersBtn').focus(), true)");
  await app.key("Enter");
  await app.until(() => has("#pwConfirmModal:not(.hidden)"), "reason asked");
  await app.until(async () => !(await has("#xlMineLoading")), "own templates");
  await app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement)"), "question focused");
  await app.key("Escape");
  await app.until(() => has(noticeOf(ready)), "the typed text waits in a line");
  assert.deepEqual([await editing(), await isOpen(), await inside()], [false, true, true]);
});

test("a way back that does not load: no picked rows that are not there, the right reason, and picking it again loads it", async () => {
  await app.open({ rows: 60 });
  await pick(1, 3);
  const mine = await list("#ordersTbody tr.selected", "Number(n.dataset.id)");
  await openExport();
  await tpl("waiting");
  await app.control({ faults: { load: { status: 503, error_code: "server_unreachable", times: 1 } } });
  await tpl("table");
  const drawn = await list("#ordersTbody tr.selected", "Number(n.dataset.id)");
  assert.equal(await text("#exportOrdersBadge"), String(drawn.length));
  assert.ok((await text("#xlInfo .xl-warn")).startsWith(await T("Office_LoadFailed", await T("Office_Scope_AllServer"))));
  assert.deepEqual([await locked(), await why(), await text("#xlInfo strong")], [true, await T("Export_WhyFailed"), await T("Rep_NotLoaded")]);
  await tpl("table");
  assert.deepEqual([await count(), await locked(), await scopeLabel()], [2, false, await T("Office_Scope_AllServer")]);
  assert.deepEqual(await list("#ordersTbody tr.selected", "Number(n.dataset.id)"), mine);
});

test("rows picked after a template did not load are the ones the next dialog starts with", async () => {
  await app.open({ rows: 60 });
  await openExport();
  await app.control({ faults: { load: { status: 503, error_code: "server_unreachable", times: 1 } } });
  await tpl("waiting");
  await app.key("Escape");
  await pick(1, 3); // on the rows that stayed
  await openExport();
  await tpl("table");
  assert.equal(await count(), 2);
});

test("Reports: a month that is not read again is told, and picking the template again reads it", async () => {
  await openReports();
  await openExport("#repExportBtn");
  await tpl("payroll");
  await app.control({ faults: { reports: { status: 503, error_code: "server_unreachable", times: 1 } }, event: "local.refresh", data: { scope: "reports" } });
  await app.until(async () => (await why()) === await T("Export_WhyFailed"), "the reason");
  assert.ok((await text("#xlInfo .xl-warn")).startsWith(await T("Rep_LoadFailed", "12/2026")));
  await tpl("payroll");
  assert.deepEqual([await count(), await locked()], [4, false]);
});

test("the dialog closed while the table is still on its way back: the picked rows come back with it, unless others were picked meanwhile", async () => {
  for (const other of [false, true]) {
    await app.open({ rows: 60 });
    await pick(1, 3);
    const mine = await list("#ordersTbody tr.selected", "Number(n.dataset.id)");
    await openExport();
    await tpl("waiting");
    await app.control({ faults: { load: { delay_ms: 900 } } });
    await app.click('#xlTpls [data-xl-tpl="table"]');
    await app.key("Escape");
    if (other) await pick(0);
    const now = await list("#ordersTbody tr.selected", "Number(n.dataset.id)");
    await app.until(() => has('#ordersTableWrap[data-loaded-scope="all_server"]'), "the table is back");
    const after2 = await app.eval("Number(document.getElementById('exportOrdersBadge').textContent)");
    if (other) assert.deepEqual([now.length, after2], [1, 1]);
    else assert.deepEqual([after2, await list("#ordersTbody tr.selected", "Number(n.dataset.id)")], [2, mine]);
  }
});

test("a selection or a period chosen after the dialog closed ends the way back: the old rows do not return", async () => {
  for (const [way, act] of [["failed", "row"], ["failed", "period"], ["slow", "row"]]) {
    await app.open({ rows: 60 });
    await pick(1, 3);
    await openExport();
    await tpl("waiting");
    await app.control({ faults: { load: way === "slow" ? { delay_ms: 1500, times: 1 } : { status: 503, error_code: "server_unreachable", times: 1 } } });
    await app.click('#xlTpls [data-xl-tpl="table"]');
    if (way === "failed") await settled();
    await app.key("Escape");
    if (act === "row") {
      await pick(0);
      await app.key("Escape");
      assert.deepEqual(await list("#ordersTbody tr.selected"), [], way);
    }
    if (way === "failed") await setPeriod("all_server");
    else await app.until(() => has('#ordersTableWrap[data-loaded-scope="all_server"]'), "the table is back");
    assert.deepEqual([await text("#exportOrdersBadge"), await list("#ordersTbody tr.selected", "n.dataset.id")], ["0", []], way + ", " + act);
  }

  await openReports();
  const row = (i, o) => app.click('#repItemsTbody tr[data-row-idx="' + i + '"] td[data-col-key="customer"]', o);
  await row(0);
  await row(1, { ctrl: true });
  await openExport("#repExportBtn");
  await tpl("payroll");
  await app.control({ faults: { reports: { status: 503, error_code: "server_unreachable", times: 2 } }, event: "local.refresh", data: { scope: "reports" } });
  await app.until(async () => (await why()) === await T("Export_WhyFailed"), "the reason");
  await tpl("table");
  await app.key("Escape");
  await row(2);
  await row(2, { ctrl: true });
  await app.click('[data-notice="reports-load"] button');
  await app.until(() => has("#repItemsTableWrap[data-loaded-month]"), "reports loaded again");
  assert.deepEqual(await list("#repItemsTbody tr.selected", "n.dataset.id"), []);
});

test("a row that changes after a failed load: picking the template again still loads", async () => {
  await app.open({ rows: 60 });
  await app.control({ faults: { load: { status: 503, error_code: "server_unreachable", times: 2 } } });
  await app.click("#ordersScopeBtn");
  await app.click('#sharedPopover [data-scope="current_month"]');
  await app.until(() => has('[data-notice="orders-load"]'), "load failed");
  await openExport(); // tries again, in vain
  await settled();
  await app.eval("import('/js/core/store.js').then(({ store, removeRows }) => { removeRows([store.rows[0].id]); return true; })");
  assert.deepEqual([await locked(), await why()], [true, await T("Export_WhyFailed")]);
  await tpl("table");
  assert.deepEqual([await count(), await locked()], [60, false]);
});

test("closed month: the dialog closed while the export waits for the templates says nothing, unless they did not come", async () => {
  for (const status of [undefined, 503]) {
    await openReports();
    await app.click('#repSnapTbody tr[data-snap-id="201"]');
    await app.control({ faults: { templates: { delay_ms: 600, status, error_code: status && "server_unreachable" } } });
    await app.click("#repExportBtn");
    await app.until(isOpen, "dialog");
    await app.click("#xlGoBtn");
    await app.key("Escape");
    assert.equal(await isOpen(), false);
    await new Promise((r) => setTimeout(r, 1500));
    assert.equal(Boolean(await text("#toastMsg")), Boolean(status));
    assert.deepEqual(await writes("/xlsx"), []);
  }
});

test("unsaved input in the detail panel: no question over the dialog, and the input stays", async () => {
  await app.open({ rows: 60 });
  const id = await app.eval("Number(document.querySelector('#ordersTbody tr[data-row-idx] .badge-draft').closest('tr').dataset.id)");
  await app.click('#ordersTbody tr[data-id="' + id + '"] td[data-col-key="customer"]');
  await app.until(() => has("#rpCustInput"), "detail");
  await app.click("#rpCustInput");
  await app.key("a", { ctrl: true });
  await app.type("Dang go");
  await openExport();
  await tpl("waiting"); // without the draft
  assert.equal(await count(), (await rowsOf("ready")).length);
  await new Promise((r) => setTimeout(r, 200));
  const state = async () => [await has("#pwConfirmModal:not(.hidden)"), await app.eval("document.getElementById('rpCustInput').value")];
  assert.deepEqual([...await state(), await inside()], [false, "Dang go", true]);
  await app.key("Escape");
  assert.deepEqual(await state(), [false, "Dang go"]);
  await app.click('#ordersTbody tr[data-row-idx="0"] td[data-col-key="customer"]'); // another order: now it is asked
  await app.until(() => has("#pwConfirmModal:not(.hidden)"), "question");
  await app.key("Escape");
});

test("a save that was stored but not answered: saving that name again makes no second template, and the next one is new", async () => {
  await app.open({ rows: 60 });
  await openExport();
  const names = () => list("#xlTpls [data-xl-more]", "n.previousSibling.textContent");
  const save = async (name) => { await app.click("#xlSaveBtn"); await app.type(name); await app.key("Enter"); };
  await app.control({ faults: { template_save: { status: 503, error_code: "server_unreachable", stored: true } } });
  await save("Mau A");
  await app.until(async () => (await text("#xlSave .xl-err")) === await T("Export_SaveLost"), "lost");
  await app.key("Escape");
  await app.control({ faults: {} });
  await save("Mau A");
  await toast(await T("Export_Saved"));
  assert.deepEqual(await names(), ["Mau A"]);
  await save("Mau B");
  await app.until(async () => (await names()).length === 2, "the next template");
  assert.deepEqual(await names(), ["Mau A", "Mau B"]);
});

test("a save or a delete is only told as done when the server has templates; an error of the server is not a lost connection", async () => {
  await app.open({ rows: 60 });
  await app.control({ templates: [OWN(1)] });
  await openExport();
  await app.click("#xlSaveBtn");
  await app.type("Mine");
  const err = (value) => app.until(async () => (await text("#xlSave .xl-err")) === value, value);
  await app.control({ faults: { old_templates: true } });
  await app.key("Enter");
  await err(await T("Export_SaveUnsupported"));
  await app.control({ faults: { template_save: { status: 500, error_code: "internal_error" } } });
  await app.key("Enter");
  await err(await T("Err_internal_error"));
  await app.control({ faults: { template_save: { status: 200 } } }); // an answer without the list
  await app.key("Enter");
  await app.until(async () => !(await app.eval("document.querySelector('[data-fid=\"formok\"]').disabled")), "answered");
  await err(await T("Err_internal_error"));
  assert.equal(await app.eval("document.getElementById('xlName').value"), "Mine");
  await app.key("Escape");
  await app.control({ faults: { old_templates: true } });
  await app.click('[data-fid="more:' + OWN(1).id + '"]');
  await app.key("ArrowDown");
  await app.key("Enter");
  await app.until(() => has("#pwConfirmModal:not(.hidden) .btn-danger"), "question");
  await app.click("#pwConfirmCard .btn-danger");
  await toast(await T("Export_SaveUnsupported"));
  assert.equal(await has('[data-xl-tpl="' + OWN(1).id + '"]'), true);
});

test("a list of the wrong shape is a list that did not load", async () => {
  await app.open({ rows: 60 });
  await app.control({ templates: [OWN(1)], faults: { templates: { status: 200 } } });
  await openExport();
  assert.ok((await text("#xlTpls .xl-empty")).startsWith(await T("Export_MineFailed")));
  await app.control({ faults: {} });
  await app.click('[data-fid="reload"]');
  await app.until(() => has('[data-xl-tpl="' + OWN(1).id + '"]'), "own templates");
});

test("a screen reader hears the new count, what locks the export and why it failed", async () => {
  await app.open({ rows: 60 });
  await openExport();
  await tpl("waiting");
  assert.equal(await live(), (await T("Export_Count", (await rowsOf("ready")).length)) + ".");
  await app.click("#xlSaveBtn"); // draws again, says nothing again
  await app.key("Escape");
  await app.control({ faults: { export: { status: 503, error_code: "server_unavailable", times: 1 } } });
  await go("/exports/xlsx");
  await app.until(async () => (await live()) === await T("Err_server_unavailable"), "the error");
  await app.key("Escape");
  await app.click("#ordersSearch");
  await app.type("khong-co-lenh-nay");
  await app.key("Enter");
  await openExport();
  assert.equal(await live(), (await T("Export_Count", 0)) + ". " + await T("Export_WhyNone"));
});

test("Reports: the total is in square metres, as the column and the file are", async () => {
  await openReports();
  await openExport("#repExportBtn");
  const total = await text("#xlInfo strong + span");
  assert.match(total, /^[\d.]+ m\u00b2$/);
  await app.key("Escape");
  await app.click("#unitsBtn");
  await app.click('#sharedPopover [data-unit="cm2"]');
  await app.key("Escape");
  await openExport("#repExportBtn");
  assert.equal(await text("#xlInfo strong + span"), total);
});

test("names every object of the page has are only unknown names", async () => {
  const odd = ["constructor", "__proto__"];
  const columns = ["code", "customer", "status"].concat(odd);
  const filters = ["trang_thai:constructor", "trang_thai:=constructor", "tep_ds923:=constructor", "trang_thai:__proto__"];
  const own = filters.map((filter, i) => OWN(i + 1, { columns, filter, sort: [{ key: "constructor", dir: "asc" }] }));
  await app.open({ rows: 60 });
  await app.control({ templates: own.concat([OWN(9, { screen: "reports", scope: null, columns: ["code", "customer", "performer", "area", "doneAt"].concat(odd) })]) });
  await openExport();
  for (const x of own) {
    await tpl(x.id);
    assert.deepEqual([await current(), await heads()], [x.id, ["code", "customer", "status"]], x.filter);
    assert.ok((await list("#xlInfo .xl-warn")).includes(await T("Export_LostGone", odd.join(", "))), x.filter);
    assert.match(await text("#xlInfo p"), /: (constructor|__proto__)/, x.filter);
  }
  await app.key("Escape");
  await app.click('#mainNav .sb-sub-btn[data-tab="reports"]');
  await app.until(() => has("#repItemsTableWrap[data-loaded-month]"), "reports loaded");
  await openExport("#repExportBtn");
  await tpl(OWN(9).id);
  assert.deepEqual([await current(), await has("#xlInfo .xl-warn")], [OWN(9).id, true]);
  assert.deepEqual(app.errors, []);
});

test("a filter of a thousand words scrolls in its own box; the warning, the preview and the buttons stay in sight", async () => {
  await app.open({ rows: 60 });
  await app.control({ templates: [OWN(1, { columns: ["code", "customer", "status", "old_one"], filter: Array.from({ length: 1000 }, (_, i) => "w" + i).join(" ") })] });
  await openExport();
  await tpl(OWN(1).id);
  const seen = await app.eval("['#xlInfo .xl-warn', '#xlPrev', '#xlGoBtn'].map((s) => { const n = document.querySelector(s).getBoundingClientRect(); const c = document.querySelector(s).closest('.xl-pane, .xl-card').getBoundingClientRect(); return n.height > 0 && n.top >= c.top && n.bottom <= c.bottom; })");
  assert.deepEqual(seen, [true, true, true]);
  assert.ok(await app.eval("document.getElementById('xlPrev').clientHeight >= 100"));
  // The box is reached and scrolled with the keyboard.
  assert.equal(await app.eval("(() => { const n = document.querySelector('#xlInfo [tabindex=\"0\"]'); n.focus(); return document.activeElement === n && n.scrollHeight > n.clientHeight; })()"), true);
  await tpl("waiting");
  assert.equal(await has('#xlInfo [tabindex="0"]:not(button)'), false);

  // Written without AND it nearly fills the 2,000 characters of the server; the page puts the word between all conditions.
  const filter = Array(1000).fill("a").join(" ");
  await app.key("Escape");
  await app.control({ templates: [OWN(1, { filter })] });
  await openExport();
  await tpl(OWN(1).id);
  await app.eval("import('/js/core/store.js').then(({ store }) => { store.emit('today'); return true; })");
  await settled();
  await app.click('#xlCols [data-xl-tick="qty"]');
  await app.click("#xlUpdateBtn");
  await toast(await T("Export_Updated"));
  assert.equal((await writes("/export-templates/")).pop().body.filter, filter);
});

test("template names: one with nothing to see is refused, and a name that turns the reading direction stays in its place", async () => {
  await app.open({ rows: 60 });
  await app.control({ templates: [OWN(1, { name: "abc\u202edef" })] });
  await openExport();
  assert.equal(await app.eval("getComputedStyle(document.querySelector('[data-xl-tpl=\"" + OWN(1).id + "\"] span')).unicodeBidi"), "isolate");
  await app.click("#xlSaveBtn");
  for (const name of ["\u200b\u2060", "\u3164", "\u2800\u00ad"]) {
    await app.eval("(document.getElementById('xlName').select(), true)");
    await app.type(name);
    await app.key("Enter");
    assert.equal(await text("#xlSave .xl-err"), await T("Export_NameEmpty"), escape(name));
  }
  assert.deepEqual(await writes("/export-templates/"), []);
});

test("text contrast of every state, light and dark", async () => {
  for (const theme of ["light", "dark"]) {
    await app.open({ rows: 60, theme });
    await app.control({ templates: [OWN(1, { columns: ["code", "customer", "status", "approver"] }), OWN(2, { filter: "nguon:x" })] });
    await openExport();
    for (const id of ["overdue", OWN(1).id, OWN(2).id]) {
      await tpl(id);
      assert.deepEqual(await app.eval("(" + lowContrast + ")('#xlCard')"), [], theme + " " + id);
    }
    await tpl("waiting");
    await app.click("#xlSaveBtn");
    await app.key("Enter");
    assert.deepEqual(await app.eval("(" + lowContrast + ")('#xlCard')"), [], theme + " form");
  }
  assert.deepEqual(app.errors, []);
});
