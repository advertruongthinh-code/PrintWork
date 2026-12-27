// Tests for reports-view.js (Lat 3a, spec items 14-15): KPI strip, latest-snapshot reconciliation,
// area charts grouping/rounding, month switching race, empty month, two older snapshots, filtering, finalize & CSV/XLSX export.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";
import { lowContrast } from "./low-contrast.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

// Header labels and cell texts that end in an ellipsis or are clipped by their column.
const clipped = (table) => app.eval("Array.from(document.querySelectorAll('" + table + " th .th-label, " + table + " tbody td, " + table + " tbody input, " + table + " tbody .pw-cell-pick-val')).filter((n) => n.getClientRects().length && !n.classList.contains('gh-fill-spacer') && n.scrollWidth > n.clientWidth + 1).map((n) => n.textContent || n.value || n.placeholder)");
const lowText = (root) => app.eval("(" + lowContrast + ")(" + JSON.stringify(root) + ")");

async function openReports(q) {
  await app.open(Object.assign({ actor: "mgr-1", rows: 40 }, q));
  await app.click('#mainNav .sb-sub-btn[data-tab="reports"]');
  await app.until(() => app.eval("Boolean(document.getElementById('repItemsTableWrap') && document.getElementById('repItemsTableWrap').dataset.loadedMonth)"), "reports loaded");
}

// Through the dialog, whose request must be written before the next step.
const exportSnap = async (n) => {
  await app.click("#repExportSelectedSnapBtn");
  await app.until(() => app.eval("Boolean(document.querySelector('#xlGoBtn:not(:disabled)'))"), "ready");
  await app.click("#xlGoBtn");
  await app.until(async () => (await app.control({})).writes.filter((w) => w.path.endsWith("/xlsx")).length === n && (await dialogClosed()), "exported");
};
const dialogClosed = () => app.eval("document.getElementById('xlModal').classList.contains('hidden')");

const showCharts = () => app.click("#toggleRepChartsBtn"); // folded at first

test("pure chart grouping & reconciliation follow LiveReportExportService and owner latest-only rule", async () => {
  await openReports();
  const res = await app.eval(`(async () => {
    const m = await import('/js/views/reports-view.js');
    const items = [
      { performer_display_name: '  An  ', printer_name: 'Taimes T5', area_mm2: 1500001 },
      { performer_display_name: 'an', printer_name: 'taimes t5', area_mm2: 1499999 },
      { performer_display_name: '   ', printer_name: '', area_mm2: 500000 },
      { performer_display_name: null, printer_name: 'Mimaki JV100', area_mm2: 2000000 }
    ];
    return {
      ops: m.buildAreaStats(items, (i) => i.performer_display_name),
      prs: m.buildAreaStats(items, (i) => i.printer_name),
      recEmpty: m.evaluateReconciliation([]),
      recLatestOk: m.evaluateReconciliation([
        { revision_no: 1, has_post_finalize_changes: true },
        { revision_no: 2, has_post_finalize_changes: false }
      ]),
      recLatestDiv: m.evaluateReconciliation([
        { revision_no: 2, has_post_finalize_changes: false },
        { revision_no: 3, has_post_finalize_changes: true }
      ])
    };
  })()`);
  assert.deepEqual(res.ops.map((x) => [x.name, x.area_mm2, x.orders]), [["An", 3000000, 2], ["-", 2500000, 2]]);
  assert.deepEqual(res.prs.map((x) => [x.name, x.area_mm2, x.orders]), [["Taimes T5", 3000000, 2], ["Mimaki JV100", 2000000, 1], ["-", 500000, 1]]);
  assert.equal(res.recEmpty, "not_finalized");
  assert.equal(res.recLatestOk, "matched");
  assert.equal(res.recLatestDiv, "has_divergence");
});

test("KPI strip uses latest snapshot reconciliation (ignoring older divergent rev) and keeps totals when selecting rows", async () => {
  await openReports();
  await showCharts();
  const kpis = await app.eval(`({
    orders: document.querySelector('[data-kpi-val="kpiOrders"]').textContent,
    area: document.querySelector('[data-kpi-val="kpiArea"]').textContent,
    latest: document.querySelector('[data-kpi-val="kpiLatest"]').textContent,
    rec: document.querySelector('[data-kpi-val="kpiReconcile"]').textContent,
    recOk: document.querySelector('[data-kpi-val="kpiReconcile"]').classList.contains('is-ok'),
    opBuckets: Array.from(document.querySelectorAll('[data-chart="operator"] .rep-chart-row')).map((n) => n.dataset.bucket),
    prBuckets: Array.from(document.querySelectorAll('[data-chart="printer"] .rep-chart-row')).map((n) => n.dataset.bucket)
  })`);
  assert.equal(kpis.orders, "4");
  assert.equal(kpis.area, "23.90 m\u00b2");
  assert.equal(kpis.latest, "Rev 2 (Th\u1ee7 c\u00f4ng)");
  assert.equal(kpis.recOk, true);
  assert.deepEqual(kpis.opBuckets, ["Tr\u1ea7n B\u00ecnh", "Nguy\u1ec5n V\u0103n An"]);
  assert.deepEqual(kpis.prBuckets, ["UV Cu\u1ed9n", "Mimaki JV100"]);

  // Selecting 1 row must NOT alter KPI totals or charts.
  await app.click('#repItemsTbody tr[data-row-idx="0"] td[data-col-key="customer"]');
  assert.equal(await app.eval("document.getElementById('repExportBadge').textContent"), "1");
  assert.equal(await app.eval("document.querySelector('[data-kpi-val=\"kpiOrders\"]').textContent"), "4");
  assert.equal(await app.eval("document.querySelector('[data-kpi-val=\"kpiArea\"]').textContent"), "23.90 m\u00b2");
});

test("two older snapshots show separate IDs/totals and export by ID; two picked at once name none", async () => {
  await openReports();

  // Select Rev 1 (id 201) then Rev 2 (id 202) after live data changes.
  await app.control({ mutateReportLive: { year_month: "2026-12", addItem: {
    order_id: 99, order_code: "PW-099", customer_name: "New Live",
    assignee_username: "minh.pm", assignee_display_name: "Ph\u1ea1m Minh",
    performer_username: "an.nv", performer_display_name: "Nguy\u1ec5n V\u0103n An",
    printer_code: "MIMAKI", printer_name: "Mimaki JV100", material_name: "Decal PP",
    width_mm: 1000, height_mm: 1000, quantity: 1, area_mm2: 1000000,
    done_at: Date.parse("2026-12-16T11:00:00+07:00"), last_network_zone: "workshop_lan"
  } } });

  await app.click('#repSnapTbody tr[data-snap-id="201"]');
  const b1 = await app.eval("document.getElementById('repSnapBanner').textContent");
  assert.match(b1, /Rev 1/);
  await exportSnap(1);

  await app.click('#repSnapTbody tr[data-snap-id="202"]');
  const b2 = await app.eval("document.getElementById('repSnapBanner').textContent");
  assert.match(b2, /Rev 2/);
  await exportSnap(2);

  const writes = (await app.control({})).writes.filter((w) => w.path.endsWith("/xlsx"));
  assert.deepEqual(writes.map((w) => w.snapId), [201, 202]);

  await app.click('#repSnapTbody tr[data-snap-id="201"]', { ctrl: true });
  assert.equal(await app.eval("document.querySelectorAll('#repSnapTbody tr.selected').length"), 2);
  assert.equal(await app.eval("document.getElementById('repSnapBanner').getClientRects().length"), 0);
});

test("switching month while loading drops stale response, and empty month shows 0 totals and not finalized", async () => {
  await openReports();
  await showCharts();
  // Delay 2026-11 so clicking Prev twice (12 -> 11 -> 10) causes 2026-11 to arrive AFTER 2026-10.
  await app.control({ faults: { reportsByMonth: { "2026-11": { delay_ms: 450 } } } });
  await app.click("#repPrevBtn"); // requests 2026-11 (slow)
  await app.click("#repPrevBtn"); // requests 2026-10 (fast)
  await app.until(async () => (await app.eval("document.getElementById('repItemsTableWrap').dataset.loadedMonth")) === "2026-10", "2026-10 loaded");
  await new Promise((r) => setTimeout(r, 550)); // wait past 2026-11 delayed response
  assert.equal(await app.eval("document.getElementById('repItemsTableWrap').dataset.loadedMonth"), "2026-10");
  assert.equal(await app.eval("document.querySelector('[data-kpi-val=\"kpiOrders\"]').textContent"), "0");
  assert.equal(await app.eval("document.querySelector('[data-kpi-val=\"kpiArea\"]').textContent"), "0.00 m\u00b2");
  assert.equal(await app.eval("document.querySelector('[data-kpi-val=\"kpiReconcile\"]').classList.contains('is-muted')"), true);
  assert.equal(await app.eval("document.querySelectorAll('[data-chart] .rep-chart-empty').length"), 2);
  assert.equal(await app.eval("document.getElementById('repExportBtn').disabled"), true);

  // Move forward to 2026-11 (clear delay) and check trimmed/case-merged charts.
  await app.control({ faults: {} });
  await app.click("#repNextBtn");
  await app.until(async () => (await app.eval("document.getElementById('repItemsTableWrap').dataset.loadedMonth")) === "2026-11", "2026-11 loaded");
  const c11 = await app.eval(`({
    ops: Array.from(document.querySelectorAll('[data-chart="operator"] .rep-chart-row')).map((n) => n.dataset.bucket),
    prs: Array.from(document.querySelectorAll('[data-chart="printer"] .rep-chart-row')).map((n) => n.dataset.bucket),
    recWarn: document.querySelector('[data-kpi-val="kpiReconcile"]').classList.contains('is-warn')
  })`);
  assert.deepEqual(c11.ops, ["Nguy\u1ec5n V\u0103n An", "-"]);
  assert.deepEqual(c11.prs, ["Taimes T5"]);
  assert.equal(c11.recWarn, true);
});

test("filter live table, export filtered & selected CSV/XLSX, finalize month, split toggle, and coordinator hides zone", async () => {
  await openReports({ actor: "coord-1" });
  // Coordinator must not see zone column.
  assert.equal(await app.eval("Boolean(document.querySelector('#repItemsThead th[data-col-key=\"zone\"]'))"), false);

  // Filter to UV Cuon -> 2 items (ids 9 and 4), then export filtered CSV.
  await app.click("#repItemsSearch");
  await app.type("may_in:\"UV Cu\u1ed9n\"");
  await app.key("Enter");
  await app.until(async () => (await app.eval("document.getElementById('repItemsFilterBox').dataset.resultCount")) === "2", "filtered to 2");

  await app.click("#repExportBtn");
  await app.click('[data-fid="seg:fmt:csv"]');
  await app.click("#xlGoBtn");
  await app.until(async () => (await app.control({})).writes.some((w) => w.path === "/local/api/reports/monthly/live/export" && w.body.format === "csv") && (await dialogClosed()), "csv export");
  const csvWrite = (await app.control({})).writes.find((w) => w.path === "/local/api/reports/monthly/live/export" && w.body.format === "csv");
  assert.equal(csvWrite.body.scope, "filtered");
  assert.equal(csvWrite.body.order_ids.length, 2);
  assert.deepEqual(csvWrite.body.selected_ids, []);

  // Select 1 filtered row and export XLSX with scope=selection.
  await app.click('#repItemsTbody tr[data-row-idx="0"] td[data-col-key="customer"]');
  await app.click("#repExportBtn");
  await app.click('[data-fid="seg:rows:picked"]'); // one row is not taken for a selection by itself
  await app.click("#xlGoBtn");
  await app.until(async () => (await app.control({})).writes.some((w) => w.path === "/local/api/reports/monthly/live/export" && w.body.format === "xlsx") && (await dialogClosed()), "xlsx export");
  const xlsxWrite = (await app.control({})).writes.find((w) => w.path === "/local/api/reports/monthly/live/export" && w.body.format === "xlsx");
  assert.equal(xlsxWrite.body.scope, "selection");
  assert.equal(xlsxWrite.body.selected_ids.length, 1);

  // The button hides and shows the history pane.
  await app.click("#toggleRepSnapBtn");
  assert.equal(await app.eval("document.getElementById('repSnapPane').classList.contains('pw-pane-hidden')"), true);
  await app.click("#toggleRepSnapBtn");
  assert.equal(await app.eval("document.getElementById('repSnapPane').classList.contains('pw-pane-hidden')"), false);

  // Finalize creates Rev 3 and updates KPI.
  await app.click("#repFinalizeBtn");
  await app.until(() => app.eval("!document.getElementById('pwConfirmModal').classList.contains('hidden')"), "finalize modal");
  await app.click("#pwConfirmCard .btn-primary");
  await app.until(async () => (await app.eval("document.querySelector('[data-kpi-val=\"kpiLatest\"]').textContent")) === "Rev 3 (Th\u1ee7 c\u00f4ng)", "Rev 3 finalized");
});

test("mid-session 403 permission loss clears report rows and shows notice", async () => {
  await openReports();
  await app.control({ faults: { reportsPerm: 403 } });
  await app.click("#repPrevBtn");
  await app.until(() => app.eval("Boolean(document.querySelector('[data-notice=\"reports-load\"]'))"), "403 notice");
  assert.equal(await app.eval("document.querySelectorAll('#repItemsTbody tr[data-row-idx]').length"), 0);
});

test("Reports reads as the approved mockup: month text, labels, status column, no locks, nothing cut off", async () => {
  await openReports();
  await app.click('#mainNav [data-tab="orders"]'); // the page opens with its first order in the panel
  await app.key("Escape");
  await app.click('#mainNav .sb-sub-btn[data-tab="reports"]');
  const r = await app.eval(`({
    live: document.getElementById('repLiveLabel'),
    kpis: Array.from(document.querySelectorAll('#repKpiStrip .kpi-lbl')).map((n) => n.textContent),
    cols: Array.from(document.querySelectorAll('#repItemsTableWrap th[data-col-key]')).map((n) => n.dataset.colKey),
    badges: Array.from(document.querySelectorAll('#repItemsTableWrap tbody .badge')).map((n) => n.textContent.trim()),
    locks: document.querySelectorAll('#repItemsTableWrap .col-ro-ico').length,
    snap: Array.from(document.querySelectorAll('#repSnapThead .th-label')).map((n) => n.textContent),
    corner: Boolean(document.querySelector('#repSnapThead .col-sel-all-btn')),
    emptyTop: document.querySelector('#rpContent .pw-empty-state').getBoundingClientRect().top
  })`);
  assert.equal(r.live, null);
  for (const k of ["\u0110\u01a1n ho\u00e0n th\u00e0nh", "T\u1ed5ng s\u1ea3n l\u01b0\u1ee3ng", "B\u1ea3n ch\u1ed1t m\u1edbi nh\u1ea5t", "\u0110\u1ed1i so\u00e1t"]) assert.ok(r.kpis.includes(k), k + " in " + r.kpis);
  assert.ok(r.cols.includes("status"));
  assert.equal(r.badges.length, 4);
  assert.equal(new Set(r.badges).size, 1);
  assert.equal(r.locks, 0);
  assert.deepEqual(r.snap.slice(0, 4), ["Phi\u00ean b\u1ea3n", "Ng\u00e0y ch\u1ed1t", "Ng\u01b0\u1eddi ch\u1ed1t", "S\u1ed1 \u0111\u01a1n"]);
  assert.equal(r.corner, true);
  assert.ok(r.emptyTop < 150, "the empty text sits near the top: " + r.emptyTop);
  assert.deepEqual(await clipped("#repSnapTable"), []);
});

const reportHeads = () => app.eval("Array.from(document.querySelectorAll('#repItemsThead th[data-col-key]')).map((n) => n.dataset.colKey)");
const reportCells = (key) => app.eval("Array.from(document.querySelectorAll('#repItemsTbody tr[data-row-idx] td[data-col-key=\"" + key + "\"]')).map((n) => n.textContent)");
async function reportMenu(key, index) {
  await app.eval("document.querySelector('#repItemsThead [data-cf-col=\"" + key + "\"]').scrollIntoView({ block: 'nearest', inline: 'center' })");
  await app.click('#repItemsThead [data-cf-col="' + key + '"]');
  await app.eval("document.querySelectorAll('#sharedPopover .gh-menu-item')[" + index + "].click()");
}
async function filterReport(query, count) {
  await app.click("#repItemsSearch");
  await app.type(query);
  await app.key("Enter");
  await app.until(async () => (await app.eval("document.getElementById('repItemsFilterBox').dataset.resultCount")) === String(count), query);
}

test("the report has file version and expected delivery where the mockup has them, and works on their values", async () => {
  await openReports();
  assert.deepEqual(await reportHeads(), ["code", "version", "customer", "status", "printer", "material", "performer", "area", "due", "doneAt", "zone"]);
  const label = (key) => app.eval("document.querySelector('#repItemsThead th[data-col-key=\"" + key + "\"] .th-label').textContent");
  assert.deepEqual([await label("version"), await label("due")], ["Phi\u00ean b\u1ea3n", "Giao d\u1ef1 ki\u1ebfn"]);
  assert.deepEqual(await reportCells("version"), ["v1", "v3", "v1", "v2"]);
  assert.deepEqual(await reportCells("due"), ["10/12 10:00 AM", "05/12 11:00 AM", "\u2014", "14/12 05:00 PM"]);

  // As texts v10 comes before v2 and 05/01 of the next year before 05/12. Half past midnight in Vietnam is still the day before in UTC.
  await app.control({ mutateReportLive: { year_month: "2026-12", addItem: {
    order_id: 99, order_code: "PW-099", customer_name: "K", printer_name: "Mimaki JV100", quantity: 1, area_mm2: 1000000,
    done_at: Date.parse("2026-12-16T11:00:00+07:00"), file_version: 10, expected_delivery_at: Date.parse("2027-01-05T00:30:00+07:00") / 1000
  } } });
  await refresh();
  await app.until(async () => (await reportCells("version")).includes("v10"), "the new row");
  await reportMenu("version", 1);
  assert.deepEqual(await reportCells("version"), ["v10", "v3", "v2", "v1", "v1"]);
  await app.click("#repItemsClearSorts");
  await reportMenu("due", 0);
  assert.deepEqual(await reportCells("due"), ["05/12 11:00 AM", "10/12 10:00 AM", "14/12 05:00 PM", "05/01 12:30 AM", "\u2014"]);
  await app.click("#repItemsClearSorts");

  for (const [query, ids] of [["phien_ban:v1", ["PW-2026-000015", "PW-2026-000005"]], ["giao_du_kien:2027-01-05", ["PW-099"]], ["giao_du_kien:>=2026-12-10", ["PW-099", "PW-2026-000015", "PW-2026-000004"]], ["no:giao_du_kien", ["PW-2026-000005"]]]) {
    await filterReport(query, ids.length);
    assert.deepEqual((await reportCells("code")).sort(), ids.slice().sort(), query);
    await app.click("#repItemsSearchClear");
  }
  await reportMenu("version", 3);
  assert.deepEqual((await app.eval("Array.from(document.querySelectorAll('#repItemsTbody .gh-group-title')).map((n) => n.textContent)")).sort(), ["v1", "v10", "v2", "v3"]);
});

test("a layout saved before the two columns existed still loads, and they can be hidden", async () => {
  const put = (columns) => app.eval("import('/js/core/store.js').then((s) => s.call('PUT', s.API.uiLayout, " + JSON.stringify({ table_id: "report-items", patch: { columns } }) + ")).then((r) => r.ok)");
  await openReports();
  assert.equal(await put(["code", "customer", "area"].map((key) => ({ key, width: 150, visible: key !== "customer", frozen: key === "code" }))), true);
  await openReports({ keepLayout: true });
  const heads = await reportHeads();
  assert.deepEqual(heads.slice(0, 2), ["code", "area"]);
  assert.ok(heads.includes("version") && heads.includes("due") && !heads.includes("customer"), heads.join());
  for (const key of ["version", "due"]) {
    await app.click("#repItemsColsBtn");
    await app.click('#sharedPopover [data-pcol="' + key + '"]');
    await app.key("Escape");
    assert.equal((await reportHeads()).includes(key), false, key);
  }
});

test("an older server without the two fields leaves dashes and no false version to pick", async () => {
  await openReports();
  await app.click("#repPrevBtn"); // the harness answers this month as an older server
  await app.until(async () => (await loadedMonth()) === "2026-11", "November");
  assert.deepEqual([await reportCells("version"), await reportCells("due")], [["\u2014", "\u2014"], ["\u2014", "\u2014"]]);
  assert.equal(await app.eval("document.querySelectorAll('[data-notice]').length"), 0);
  await reportMenu("version", 2);
  assert.doesNotMatch(await app.eval("document.getElementById('sharedPopover').textContent"), /v(null|undefined|0)/i);
  await app.key("Escape");

  // Next to rows that have both, a row without them counts as empty: last in either order, found by no:, in the group of blanks.
  await app.control({ mutateReportLive: { year_month: "2026-12", addItem: { order_id: 98, order_code: "PW-098", quantity: 1, area_mm2: 1000000, done_at: Date.parse("2026-12-16T11:00:00+07:00") } } });
  await app.click("#repNextBtn");
  await app.until(async () => (await reportCells("code")).length === 5, "December");
  for (const key of ["version", "due"]) {
    for (const dir of [0, 1]) {
      await reportMenu(key, dir);
      assert.equal((await reportCells(key)).pop(), "\u2014", key + dir);
      await app.click("#repItemsClearSorts");
    }
  }
  for (const [query, codes] of [["no:phien_ban", ["PW-098"]], ["has:phien_ban", ["PW-2026-000004", "PW-2026-000005", "PW-2026-000009", "PW-2026-000015"]], ["no:giao_du_kien", ["PW-098", "PW-2026-000005"]], ["giao_du_kien:<2027-01-01", ["PW-2026-000004", "PW-2026-000009", "PW-2026-000015"]]]) {
    await filterReport(query, codes.length);
    assert.deepEqual((await reportCells("code")).sort(), codes, query);
    await app.click("#repItemsSearchClear");
  }
  await reportMenu("version", 3);
  assert.deepEqual((await app.eval("Array.from(document.querySelectorAll('#repItemsTbody .gh-group-count')).map((n) => n.textContent)")).sort(), ["1", "1", "1", "2"]);
});

test("the funnel of a snapshot column sorts and filters, and clears again", async () => {
  await openReports();
  const revs = () => app.eval("Array.from(document.querySelectorAll('#repSnapTbody tr[data-snap-id] td:first-child')).map((n) => n.textContent.trim())");
  assert.deepEqual(await revs(), ["Rev 2 (Th\u1ee7 c\u00f4ng)", "Rev 1 (T\u1ef1 \u0111\u1ed9ng)"]);
  const funnel = '#repSnapThead th:first-child [data-cf-col]';
  await app.click(funnel);
  await app.click('#sharedPopover [data-cf="asc"]');
  await app.click('#sharedPopover [data-cf="apply"]');
  await app.until(async () => (await revs()).join() === "Rev 1 (T\u1ef1 \u0111\u1ed9ng),Rev 2 (Th\u1ee7 c\u00f4ng)", "ascending");
  await app.click(funnel);
  await app.click('#sharedPopover [data-cf="expr"]');
  await app.type("*2*");
  await app.click('#sharedPopover [data-cf="apply"]');
  await app.until(async () => (await revs()).join() === "Rev 2 (Th\u1ee7 c\u00f4ng)", "filtered");
  assert.equal(await app.eval("document.querySelector('" + funnel + "').classList.contains('active')"), true);
  await app.click(funnel);
  await app.click('#sharedPopover [data-cf="clear"]');
  await app.until(async () => (await revs()).length === 2, "cleared");
});

test("the closing history says who closed each version and how many orders changed since; an older server and an unknown kind keep the plain texts", async () => {
  await openReports();
  const rows = () => app.eval("Array.from(document.querySelectorAll('#repSnapTbody tr[data-snap-id]')).map((tr) => ['rev', 'by', 'div'].map((k) => tr.cells[Array.from(document.querySelectorAll('#repSnapThead th[data-col-key]')).findIndex((h) => h.dataset.colKey === k)].textContent))");
  const count = () => app.eval("(document.getElementById('repSnapBtnCount').getClientRects().length ? document.getElementById('repSnapBtnCount').textContent : '')");
  const funnel = async (key, steps, done = "apply") => {
    await app.eval("document.querySelector('#repSnapThead [data-cf-col=\"" + key + "\"]').scrollIntoView()");
    await app.click('#repSnapThead [data-cf-col="' + key + '"]');
    if (steps) await steps();
    await app.click('#sharedPopover [data-cf="' + done + '"]');
  };
  const compare = (key, expr) => funnel(key, async () => { await app.click('#sharedPopover [data-cf="expr"]'); await app.key("a", { ctrl: true }); await app.type(expr); });
  const ok = "Kh\u1edbp ho\u00e0n to\u00e0n";
  const minh = "Ph\u1ea1m Minh";
  const manual = ["Rev 2 (Th\u1ee7 c\u00f4ng)", minh, ok];
  const auto = ["Rev 1 (T\u1ef1 \u0111\u1ed9ng)", "H\u1ec7 th\u1ed1ng", "L\u1ec7ch 1 \u0111\u01a1n sau ch\u1ed1t"];
  assert.deepEqual(await rows(), [manual, auto]);
  assert.equal(await count(), "2");
  assert.equal(await kpi("kpiReconcile"), ok);

  // Comparisons read the numbers behind the texts.
  await compare("div", ">0");
  assert.deepEqual(await rows(), [auto]);
  await compare("div", "=0");
  assert.deepEqual(await rows(), [manual]);
  await funnel("div", null, "clear");
  await compare("rev", ">=2");
  assert.deepEqual(await rows(), [manual]);

  await app.control({ mutateReportLive: { year_month: "2026-12" } });
  await refresh();
  await app.until(async () => (await kpi("kpiReconcile")) === "L\u1ec7ch 1 \u0111\u01a1n sau ch\u1ed1t", "the card counts too");

  await openReports();
  await app.click("#repPrevBtn");
  await app.until(async () => (await loadedMonth()) === "2026-11", "November");
  const old = ["Rev 2", minh, "C\u00f3 thay \u0111\u1ed5i sau ch\u1ed1t"];
  const unknown = ["Rev 1", minh, "L\u1ec7ch 3 \u0111\u01a1n sau ch\u1ed1t"];
  assert.deepEqual(await rows(), [old, unknown]);
  assert.deepEqual([await kpi("kpiLatest"), await kpi("kpiReconcile")], [old[0], old[2]]);
  await funnel("div", () => app.click('#sharedPopover [data-cf="desc"]'));
  assert.deepEqual(await rows(), [unknown, old]);
  await app.click("#repPrevBtn");
  await app.until(async () => (await loadedMonth()) === "2026-10", "October");
  assert.equal(await count(), "");
  await app.click("#repPrevBtn");
  await app.click("#repPrevBtn");
  await app.until(async () => (await loadedMonth()) === "2026-08", "August");
  assert.deepEqual(await rows(), [["Rev 1 (Th\u1ee7 c\u00f4ng)", minh, old[2]]]);
});

const notice = (key) => app.eval("(document.querySelector('[data-notice=\"" + key + "\"]') || {}).textContent || ''");
const posts = async () => (await app.control({})).writes.filter((w) => w.path.endsWith("/finalize")).length;
const monthLoads = async () => (await app.control({})).loads.filter((p) => p.includes("/reports/monthly")).length;
const refresh = (more) => app.control(Object.assign({ event: "local.refresh", data: { scope: "reports" } }, more));
const kpi = (id) => app.eval("document.querySelector('[data-kpi-val=\"" + id + "\"]').textContent");
const locked = () => app.eval("document.getElementById('repFinalizeBtn').disabled");
const loadedMonth = () => app.eval("document.getElementById('repItemsTableWrap').dataset.loadedMonth || ''");
async function finalize() {
  await app.click("#repFinalizeBtn");
  await app.until(() => app.eval("!document.getElementById('pwConfirmModal').classList.contains('hidden')"), "finalize modal");
  await app.click("#pwConfirmCard .btn-primary");
}

test("a month cannot be finalized twice while its first request runs, whatever reloads the page", async () => {
  await openReports();
  await app.control({ faults: { finalize: { delay_ms: 900 } } });
  await finalize();
  await app.until(async () => (await posts()) === 1, "request sent");
  const before = await monthLoads();
  await refresh();
  await app.until(async () => (await monthLoads()) > before && (await loadedMonth()) === "2026-12", "reloaded during the request");
  assert.equal(await kpi("kpiLatest"), "Rev 2 (Th\u1ee7 c\u00f4ng)");
  assert.equal(await locked(), true);
  await app.click("#repPrevBtn");
  await app.until(async () => (await loadedMonth()) === "2026-11", "another month");
  assert.equal(await locked(), false); // the lock is this month's only
  await app.click("#repNextBtn");
  await app.until(async () => (await kpi("kpiLatest")) === "Rev 3 (Th\u1ee7 c\u00f4ng)" && !(await locked()), "done");
  assert.equal(await posts(), 1);
});

for (const saved of [true, false]) {
  test("a dropped answer to a finalize is unknown until the list is read again; the server " + (saved ? "had" : "had not") + " written it", async () => {
    await openReports();
    const down = { status: 502, error_code: "server_unreachable" };
    await app.control({ faults: { finalize: Object.assign({ saved }, down), reportsByMonth: { "2026-12": down } } });
    await finalize();
    await app.until(async () => (await notice("reports-finalize-2026-12")).includes("M\u1ea5t k\u1ebft n\u1ed1i"), "unknown notice");
    await app.until(() => notice("reports-load"), "re-read failed");
    assert.equal(await locked(), true);
    await app.control({ faults: {} });
    await refresh();
    await app.until(async () => (await loadedMonth()) === "2026-12" && !(await locked()), "re-read");
    assert.equal(await kpi("kpiLatest"), saved ? "Rev 3 (Th\u1ee7 c\u00f4ng)" : "Rev 2 (Th\u1ee7 c\u00f4ng)");
    assert.equal((await notice("reports-finalize-2026-12")).includes("ch\u01b0a c\u00f3 b\u1ea3n ch\u1ed1t m\u1edbi"), !saved);
    assert.equal(await posts(), 1);
  });
}

test("a finalize the server writes only after the first re-read is still found, and never called not written", async () => {
  await openReports();
  await app.control({ faults: { finalize: { status: 502, error_code: "server_unreachable", late_ms: 1500 } } });
  const before = await monthLoads();
  await finalize();
  await app.until(async () => (await monthLoads()) > before && (await loadedMonth()) === "2026-12", "first re-read");
  assert.equal(await locked(), true);
  assert.match(await notice("reports-finalize-2026-12"), /M\u1ea5t k\u1ebft n\u1ed1i/);
  await app.until(async () => (await kpi("kpiLatest")) === "Rev 3 (Th\u1ee7 c\u00f4ng)" && !(await locked()), "found by the second read");
  assert.equal(await notice("reports-finalize-2026-12"), "");
  assert.equal(await posts(), 1);
});

test("order events during a month load bring one more load after it", async () => {
  await openReports();
  const before = await monthLoads();
  await refresh({ faults: { reports: { delay_ms: 400 } } });
  await app.until(async () => (await monthLoads()) === before + 1, "load runs");
  await refresh();
  await refresh();
  await app.until(async () => (await monthLoads()) === before + 2, "one more load");
  await app.until(async () => (await loadedMonth()) === "2026-12", "settled");
  await new Promise((r) => setTimeout(r, 500));
  assert.equal(await monthLoads(), before + 2);
});

test("a month whose orders kept changing shows its rows, keeps export and finalize off, and settles on the next refresh", async () => {
  await openReports();
  await refresh({ faults: { reportsUnsettled: true } });
  await app.until(async () => (await loadedMonth()) === "2026-12" && (await locked()), "unsettled");
  assert.equal(await app.eval("document.querySelectorAll('#repItemsTbody tr[data-row-idx]').length"), 4);
  await app.click("#repExportBtn");
  const canGo = () => app.eval("!document.getElementById('xlGoBtn').disabled");
  assert.equal(await canGo(), false);
  await app.click('[data-fid="seg:src:snap"]');
  assert.equal(await canGo(), true); // a closed month does not move
  await app.key("Escape");
  await refresh({ faults: {} });
  await app.until(async () => !(await locked()), "settled");
});

test("a month that cannot be read does not stand under the figures of the month before, and is tried again on an event and a reconnect", async () => {
  const down = { reports: { status: 502, error_code: "server_unreachable" } };
  for (const again of [() => refresh({ faults: {} }), () => app.control({ faults: {}, drop_streams: true })]) {
    await openReports();
    await app.control({ faults: down });
    await app.click("#repPrevBtn");
    await app.until(() => notice("reports-load"), "load notice");
    assert.equal(await app.eval("document.querySelectorAll('#repItemsTbody tr[data-row-idx], #repSnapTbody tr[data-snap-id]').length"), 0);
    for (const id of ["kpiOrders", "kpiArea", "kpiLatest", "kpiReconcile"]) assert.equal(await kpi(id), "\u2014", id);
    await again();
    await app.until(async () => (await loadedMonth()) === "2026-11", "tried again");
    assert.equal(await notice("reports-load"), "");
  }
});

test("a first month that cannot be read shows dashes, not an empty strip", async () => {
  await app.open({ actor: "mgr-1", rows: 40 });
  await app.control({ faults: { reports: { status: 502, error_code: "server_unreachable" } } });
  await app.click('#mainNav .sb-sub-btn[data-tab="reports"]');
  await app.until(() => notice("reports-load"), "load notice");
  assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('#repKpiStrip [data-kpi-val]')).map((n) => n.textContent)"), Array(4).fill("\u2014"));
  await app.control({ faults: {} });
  await refresh();
  await app.until(async () => (await loadedMonth()) === "2026-12" && (await kpi("kpiOrders")) === "4", "read at last");
});

test("the panes of Reports and Catalog are saved in the shape the bridge takes and come back", async () => {
  await openReports();
  const saved = async () => (await fetch(app.base + "/local/api/ui-layout", { headers: { "X-PrintWork-Local-Token": "qa-csrf" } })).json();
  const center = await app.center("#repSnapHead");
  const wrap = await app.eval("(() => { const r = document.getElementById('repSplitWrap').getBoundingClientRect(); return { r: r.right, b: r.bottom, y: r.top + r.height / 2, x: r.left + r.width / 2 }; })()");
  await app.drag(center, { x: wrap.r - 10, y: wrap.y });
  await app.until(async () => (await saved()).reports_layout.split_dir === "right", "reports saved");
  assert.equal((await saved()).reports_layout.snap_size, 380); // the usual size of the new axis
  assert.match(await app.eval("document.getElementById('toastMsg').textContent"), /./);

  // Dragged under half its smallest size the history hides; its button brings it back with the size it had.
  const bar = await app.center("#repSplitter");
  await app.drag(bar, { x: wrap.r - 60, y: bar.y });
  await app.until(async () => (await saved()).reports_layout.snap_open === false, "history hidden");
  await app.click("#toggleRepSnapBtn");
  assert.equal(await app.eval("Math.round(document.getElementById('repSnapPane').getBoundingClientRect().width)"), 380);
  assert.deepEqual(Object.keys((await saved()).reports_layout).sort(), ["charts_open", "snap_open", "snap_size", "split_dir"]);
  await app.click('#mainNav .sb-nav-btn[data-tab="catalog"]');
  await app.until(() => app.eval("Boolean(document.getElementById('catRowSplitter'))"), "catalog");
  await app.eval("(document.getElementById('catRowSplitter').focus(), true)");
  await app.key("Home");
  await app.until(async () => (await saved()).catalog_layout.top_size > 5 && (await saved()).catalog_layout.top_size < 50, "catalog saved");
  assert.equal(await app.eval("Math.round(document.getElementById('catPrintersPane').getBoundingClientRect().height)"), 152);
  assert.equal((await saved()).reports_layout.split_dir, "right");
  await openReports({ keepLayout: 1 });
  assert.equal(await app.eval("document.getElementById('repSplitWrap').dataset.splitDir"), "right");
});

// The page's own dictionary, so no wording is repeated here.
const say = (key, ...args) => app.eval("import('/js/core/store.js').then((m) => m.t(..." + JSON.stringify([key, ...args]) + "))");
const offered = () => app.eval("Boolean(document.getElementById('repFinalizeBtn').offsetParent)");
const toMonth = async (button, ym) => { await app.click(button); await app.until(async () => (await loadedMonth()) === ym, ym); };
const question = async () => {
  await app.click("#repFinalizeBtn");
  const text = await app.until(() => app.eval("document.getElementById('pwConfirmModal').classList.contains('hidden') ? '' : document.getElementById('pwConfirmMsg').textContent"), "question");
  await app.click("#pwConfirmCard .confirm-btns .btn"); // the first one cancels
  return text;
};

test("finalize is not offered for a month to come; its question gives the figures and warns of an empty or unfinished month", async () => {
  await openReports();
  const now = await question();
  assert.equal(now, [await say("Rep_FinalizeConfirm", "12/2026", 4, "23.90"), await say("Rep_FinalizeNotOver")].join(" "));
  assert.match(now, /12\/2026.* 4 .*23\.90/);
  await toMonth("#repNextBtn", "2027-01");
  assert.equal(await offered(), false);
  await toMonth("#repPrevBtn", "2026-12");
  assert.equal(await offered(), true);
  await toMonth("#repPrevBtn", "2026-11");
  const past = await question();
  assert.ok(past.includes("11/2026"));
  assert.ok(!past.includes(await say("Rep_FinalizeNotOver")) && !past.includes(await say("Rep_FinalizeEmpty")), past);
  await toMonth("#repPrevBtn", "2026-10");
  assert.equal(await question(), [await say("Rep_FinalizeConfirm", "10/2026", 0, "0.00"), await say("Rep_FinalizeEmpty")].join(" "));
  assert.equal(await posts(), 0);
});

test("the export dialog names the selected rows and exports them only when asked", async () => {
  await openReports();
  const choices = async () => {
    await app.click("#repExportBtn");
    const out = await app.eval("Array.from(document.querySelectorAll('[data-xl-seg=rows]')).map((n) => [n.textContent, n.getAttribute('aria-checked')])");
    await app.key("Escape");
    return out;
  };
  assert.deepEqual(await choices(), []);
  await app.click('#repItemsTbody tr[data-row-idx="0"] td[data-col-key="customer"]');
  assert.deepEqual(await choices(), [[await say("Export_RowsFiltered", 4), "true"], [await say("Export_RowsPicked", 1), "false"]]);
});

test("a month that cannot be read says so in the charts and the history, not that it is empty", async () => {
  await openReports();
  await showCharts();
  await app.control({ faults: { reports: { status: 502, error_code: "server_unreachable" } } });
  await app.click("#repPrevBtn");
  await app.until(() => notice("reports-load"), "load notice");
  const missing = await say("Rep_NotLoaded");
  assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('.rep-chart-empty, #repSnapTbody .pw-empty-cell')).map((n) => n.textContent)"), [missing, missing, missing]);
});

test("a file that cannot be written is not called an Excel file: it may be the CSV", async () => {
  await openReports();
  await app.control({ faults: { reportExport: { status: 500, error_code: "export_write_failed" } } });
  await app.click("#repExportBtn");
  await app.click('[data-fid="seg:fmt:csv"]');
  await app.click("#xlGoBtn");
  const said = await app.until(() => app.eval("document.getElementById('pwToast').classList.contains('show') && document.getElementById('toastMsg').textContent"), "toast");
  assert.equal(said, await say("Err_export_write_failed"));
  assert.doesNotMatch(said, /Excel/);
});

for (const theme of ["light", "dark"]) {
  test("all text of Reports reaches 4.5:1, " + theme, async () => {
    await openReports({ theme });
    assert.deepEqual(await lowText("#view-reports"), []);
    assert.deepEqual(await lowText("#tb-reports"), []);
    assert.deepEqual(await lowText("#rightPanel"), []);
  });
}

test("the month picker goes back to the running month with one press", async () => {
  await openReports();
  await toMonth("#repPrevBtn", "2026-11");
  await app.click("#repMonthBtn");
  assert.match(await app.eval("document.querySelector('#pwWin11Cal .w11-foot-btn').textContent"), /Th\u00e1ng n\u00e0y/);
  await toMonth("#pwWin11Cal .w11-foot-btn", "2026-12");
});

test("a layout reset puts the fitted widths back, also while another view is open", async () => {
  await openReports();
  const widths = () => app.eval("Array.from(document.querySelectorAll('#repItemsThead th[data-col-key]')).map((n) => Math.round(n.getBoundingClientRect().width))");
  const reset = () => app.eval("import('/js/core/store.js').then((m) => { m.store.emit('layout', { tables: {} }); return true; })");
  const was = await widths();
  await reset();
  assert.deepEqual(await widths(), was);
  await app.click('#mainNav .sb-sub-btn[data-tab="archives"]');
  await reset();
  await app.click('#mainNav .sb-sub-btn[data-tab="reports"]');
  assert.deepEqual(await widths(), was);
});

const heading = () => app.eval("document.getElementById('rpHeaderTitle').textContent");
const panelText = () => app.eval("document.getElementById('rpContent').textContent");
const EMPTY = "Ch\u1ecdn m\u1ed9t l\u1ec7nh \u0111\u1ec3 xem chi ti\u1ebft.";
test("the detail panel shows only orders picked in the report, and the other screens never those", async () => {
  await app.open({ actor: "mgr-1", rows: 40 });
  await app.click("#ordersTbody tr[data-row-idx='2'] td[data-col-key='customer']");
  const order = await app.eval("document.querySelector('#ordersTbody tr.selected .cell-code').textContent");
  await app.until(async () => (await heading()).includes(order), "an order");
  await app.click('#mainNav .sb-sub-btn[data-tab="reports"]');
  await app.until(() => app.eval("document.querySelectorAll('#repItemsTbody tr[data-row-idx]').length > 0"), "report");
  assert.equal(await panelText(), EMPTY);
  await app.click("#repItemsTbody tr[data-row-idx='0']");
  const code = await app.eval("document.querySelector('#repItemsTbody tr.selected .cell-code').textContent");
  // The row and the detail must have the same code; otherwise the heading shows the row's only while the detail loads.
  assert.ok((await app.orders()).rows.some((r) => r.code === code), code + " in the order list");
  await app.until(async () => (await heading()).includes(code), "the report row");
  await app.click('#mainNav [data-tab="calendar"]');
  await app.until(async () => !(await heading()).includes(code), "not in the calendar");
  await app.click('#mainNav [data-tab="orders"]');
  await app.until(async () => (await heading()).includes(order), "the order of the table");
  await app.click('#mainNav .sb-sub-btn[data-tab="reports"]');
  await app.until(async () => (await heading()).includes(code), "the report row again");
  // Nothing selected in Orders: the report row does not follow there either.
  await app.click('#mainNav [data-tab="orders"]');
  await app.until(async () => (await heading()).includes(order), "back");
  await app.key("Escape");
  await app.click('#mainNav .sb-sub-btn[data-tab="reports"]');
  await app.until(async () => (await heading()).includes(code), "the report row once more");
  await app.click('#mainNav [data-tab="orders"]');
  await app.until(async () => (await panelText()) === EMPTY, "empty in Orders");
});

test("Reports asks before it drops unsaved input of an order; refused, the input is still there", async () => {
  const edited = "Kh\u00e1ch s\u1eeda d\u1edf";
  await app.open({ actor: "mgr-1", rows: 40 });
  await app.click("#ordersTbody tr[data-id='" + (await app.orders()).rows.find((r) => r.status === "draft").id + "'] td[data-col-key='customer']");
  await app.until(() => app.eval("Boolean(document.getElementById('rpCustInput'))"), "editable");
  await app.eval("(document.getElementById('rpCustInput').select(), true)");
  await app.type(edited);
  const question = () => app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement)"), "question");
  await app.click('#mainNav .sb-sub-btn[data-tab="reports"]');
  await question();
  await app.key("Escape");
  await app.click('#mainNav [data-tab="orders"]');
  await app.until(() => app.eval("document.getElementById('rpCustInput') && document.getElementById('rpCustInput').value === '" + edited + "'"), "kept");
  await app.click('#mainNav .sb-sub-btn[data-tab="reports"]');
  await question();
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(async () => (await panelText()) === EMPTY, "dropped");
});

test("the whole reconciliation fits its box at 1366 x 768, and a month never closed says so", async () => {
  await openReports();
  await app.page.send("Emulation.setDeviceMetricsOverride", { width: 1366, height: 768, deviceScaleFactor: 1, mobile: false });
  try {
    for (let i = 0; i < 3; i++) await app.click("#repPrevBtn");
    await app.until(async () => (await kpi("kpiReconcile")) === "Ch\u01b0a ch\u1ed1t \u00b7 ch\u01b0a \u0111\u1ed1i so\u00e1t", "not closed");
    assert.equal(await app.eval("Array.from(document.querySelectorAll('#repKpiStrip .kpi-val')).every((n) => n.scrollWidth <= n.clientWidth)"), true);
    assert.equal(await app.eval("document.querySelector('#repSnapTbody .pw-empty-cell').textContent"), "Ch\u01b0a c\u00f3 b\u1ea3n ch\u1ed1t n\u00e0o.");
  } finally { await app.page.send("Emulation.clearDeviceMetricsOverride"); }
});

test("in a narrow window the detail button of Reports opens the panel over the table", async () => {
  await openReports();
  await app.page.send("Emulation.setDeviceMetricsOverride", { width: 860, height: 700, deviceScaleFactor: 1, mobile: false });
  try {
    const shown = () => app.eval("document.getElementById('rightPanel').classList.contains('floating-open')");
    await app.until(() => app.eval("document.getElementById('rightPanel').classList.contains('floating')"), "narrow");
    assert.equal(await shown(), false);
    await app.click("#tb-reports [data-inspector-toggle]");
    await app.until(shown, "panel open");
    await app.click("#tb-reports [data-inspector-toggle]");
    await app.until(async () => !(await shown()), "panel closed");
  } finally { await app.page.send("Emulation.clearDeviceMetricsOverride"); }
});

test("the charts are folded at first, a button opens them, a reload keeps that and a layout reset folds them again", async () => {
  await openReports();
  const state = () => app.eval("(() => { const b = document.getElementById('toggleRepChartsBtn'); const s = document.getElementById(b.getAttribute('aria-controls')); return [b.getAttribute('aria-expanded'), s.getClientRects().length, s.children.length]; })()");
  const gap = () => app.eval("Math.round(document.getElementById('repSplitWrap').getBoundingClientRect().top - document.getElementById('repKpiStrip').getBoundingClientRect().bottom)");
  const customized = async () => { await app.click("#roleBtn"); const plain = await app.eval("document.querySelector('#sharedPopover .pop-tag').classList.contains('is-plain')"); await app.key("Escape"); return !plain; };
  assert.deepEqual(await state(), ["false", 0, 0]);
  assert.equal(await gap(), 0); // the table is right under the four cards
  assert.equal(await customized(), false);

  await app.eval("(document.getElementById('toggleRepChartsBtn').focus(), true)");
  await app.key("Enter");
  assert.deepEqual(await state(), ["true", 1, 2]);
  assert.ok(await gap() > 0);
  assert.equal(await customized(), true);
  await app.until(() => app.eval("import('/js/core/store.js').then((m) => m.call('GET', m.API.uiLayout)).then((r) => r.data.reports_layout.charts_open)"), "stored");

  await openReports({ keepLayout: 1 });
  assert.deepEqual(await state(), ["true", 1, 2]);
  assert.equal(await app.eval("document.querySelectorAll('[data-chart=\"operator\"] .rep-chart-row').length"), 2);
  await app.click("#roleBtn");
  await app.eval("(document.querySelectorAll('#sharedPopover .gh-menu-item')[1].click(), true)");
  await app.until(async () => (await state())[0] === "false", "folded by the reset");
  assert.deepEqual(await state(), ["false", 0, 0]);
  assert.equal(await customized(), false);
});

test("at 1024 x 640 the buttons under the report table stay on one row and on screen", async () => {
  await app.page.send("Emulation.setDeviceMetricsOverride", { width: 1024, height: 640, deviceScaleFactor: 1, mobile: false });
  try {
    await openReports();
    const box = await app.eval("Array.from(document.querySelectorAll('#repMonthlyActions .btn')).filter((n) => n.offsetParent).map((n) => { const r = n.getBoundingClientRect(); return [r.top, r.right <= document.getElementById('repItemsBottomBar').getBoundingClientRect().right]; })");
    assert.equal(box.length, 4);
    assert.deepEqual(box.map((b) => b[1]), [true, true, true, true]);
    assert.equal(new Set(box.map((b) => b[0])).size, 1);
  } finally { await app.page.send("Emulation.clearDeviceMetricsOverride"); }
});

// ---------- Automatic closing ----------
const auto = () => app.eval("(() => { const n = document.getElementById('repAutoClose'); return n && n.getClientRects().length ? n.getAttribute('aria-checked') : null; })()");
const settingsReads = async () => (await app.control({})).loads.filter((p) => p.endsWith("/admin/settings")).length;
const settingsWrites = async () => (await app.control({})).writes.filter((w) => w.path.endsWith("/admin/settings")).map((w) => w.body);
const asking = () => app.eval("!document.getElementById('pwConfirmModal').classList.contains('hidden')");
const said = () => app.until(() => app.eval("document.getElementById('pwToast').classList.contains('show') && document.getElementById('toastMsg').textContent"), "toast");
const switchOn = async () => { await app.click("#repAutoClose"); await app.until(asking, "question"); await app.click("#pwConfirmCard .btn-primary"); };

test("the manager switches automatic closing on after one question and off without one; the new version is read once", async () => {
  await openReports();
  await app.until(async () => (await auto()) === "false", "switch, off");
  assert.deepEqual(await app.eval("(() => { const n = document.getElementById('repAutoClose'); return [n.getAttribute('role'), n.textContent, Boolean(n.closest('#repSnapHead'))]; })()"),
    ["switch", "T\u1ef1 ch\u1ed1t 23:59 ng\u00e0y 1 h\u1eb1ng th\u00e1ng", true]);
  await app.eval("(() => { const real = window.setTimeout; window.pwLate = []; window.setTimeout = (fn, ms, ...a) => (ms === 45000 ? window.pwLate.push(fn) : real(fn, ms, ...a)); return 1; })()");

  await app.eval("document.getElementById('repAutoClose').focus()");
  await app.key(" ");
  await app.until(asking, "question");
  assert.equal(await app.eval("document.getElementById('pwConfirmMsg').textContent"), await say("Rep_AutoCloseConfirm"));
  assert.equal(await app.eval("document.querySelector('#pwConfirmCard .btn-primary').textContent"), "B\u1eadt");
  await app.key("Escape");
  assert.equal(await auto(), "false");
  assert.deepEqual(await settingsWrites(), []);
  assert.equal(await app.eval("document.activeElement.id"), "repAutoClose");

  await app.control({ faults: { autoClose: { delay_ms: 2000 } } }); // the second click must land while it saves, also on a busy PC
  await switchOn();
  await app.until(() => app.eval("document.getElementById('repAutoClose').getAttribute('aria-disabled') === 'true'"), "saving");
  await app.click("#repAutoClose");
  await app.until(async () => (await auto()) === "true", "on");
  assert.equal(await asking(), false);
  assert.deepEqual(await settingsWrites(), [{ monthly_auto_close: true }]);

  assert.equal(await app.eval("window.pwLate.length"), 1);
  const before = await monthLoads();
  await app.eval("window.pwLate[0]()");
  await app.until(async () => (await monthLoads()) === before + 1 && (await loadedMonth()) === "2026-12", "read once more");

  await app.click("#repAutoClose");
  await app.until(async () => (await auto()) === "false", "off");
  assert.equal(await asking(), false);
  assert.deepEqual(await settingsWrites(), [{ monthly_auto_close: true }, { monthly_auto_close: false }]);
  assert.equal(await app.eval("window.pwLate.length"), 1);
});

test("no switch and no request for a coordinator; no switch from an older server or without an answer, until a later read has one", async () => {
  await openReports({ actor: "coord-1" });
  assert.equal(await auto(), null);
  assert.equal(await settingsReads(), 0);

  await openReports();
  await app.until(async () => (await auto()) === "false", "switch");
  for (const adminSettings of [{ oldServer: true }, { status: 502, error_code: "server_unreachable" }]) {
    await app.control({ faults: { adminSettings } });
    await refresh();
    await app.until(async () => (await auto()) === null, "no switch");
    await app.control({ faults: {} });
    await refresh();
    await app.until(async () => (await auto()) === "false", "back");
  }
});

test("a change that is refused keeps the old state and says why; a lost answer is settled by reading again", async () => {
  await openReports();
  await app.until(async () => (await auto()) === "false", "switch");
  await app.control({ faults: { autoClose: { status: 403, error_code: "network_zone_forbidden" } } });
  await switchOn();
  assert.equal(await said(), await say("Err_network_zone_forbidden"));
  assert.equal(await auto(), "false");

  const lost = { status: 502, error_code: "server_unreachable" };
  await app.control({ faults: { autoClose: lost } });
  await switchOn();
  await app.until(async () => (await app.eval("document.getElementById('toastMsg').textContent")) === await say("Err_server_unreachable"), "says why");
  assert.equal(await auto(), "false");

  await app.control({ faults: { autoClose: Object.assign({ saved: true }, lost) } });
  await switchOn();
  await app.until(async () => (await auto()) === "true", "it was written");
});

for (const theme of ["light", "dark"]) {
  test("the switch keeps 3:1 off and on, and its bar holds in a narrow pane, " + theme, async () => {
    await openReports({ theme });
    await app.until(async () => (await auto()) === "false", "switch");
    // Over the bar, whose colour is opaque: the track against the bar, and the knob against the track.
    const ratios = () => app.eval(`(() => {
      const rgba = (c) => { const v = c.match(/[\\d.]+/g).map(Number); return v.length === 3 ? [...v, 1] : v; };
      const over = (top, under) => [0, 1, 2].map((i) => top[i] * top[3] + under[i] * (1 - top[3]));
      const lum = (c) => { const [r, g, b] = c.map((v) => { v /= 255; return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4); }); return 0.2126 * r + 0.7152 * g + 0.0722 * b; };
      const ratio = (a, b) => { const l = [lum(a), lum(b)].sort((x, y) => y - x); return (l[0] + 0.05) / (l[1] + 0.05); };
      const track = document.querySelector("#repAutoClose > i");
      const bar = rgba(getComputedStyle(document.getElementById("repSnapHead")).backgroundColor);
      const t = over(rgba(getComputedStyle(track).backgroundColor), bar);
      return [ratio(t, bar), ratio(rgba(getComputedStyle(track, "::after").backgroundColor), t)];
    })()`);
    assert.ok((await ratios()).every((r) => r >= 3), "off " + await ratios());
    await switchOn();
    await app.until(async () => (await auto()) === "true", "on");
    assert.ok((await ratios()).every((r) => r >= 3), "on " + await ratios());
    assert.deepEqual(await lowText("#repSnapHead"), []);

    const fits = (width) => app.eval(`(() => {
      const pane = document.getElementById("repSnapPane");
      pane.style.setProperty("flex", "0 0 ${width}px"); pane.style.setProperty("width", "${width}px");
      const box = (n) => n.getBoundingClientRect(), head = document.getElementById("repSnapHead");
      const title = head.querySelector(".cat-pane-title"), text = head.querySelector("#repAutoClose > span"), track = head.querySelector("#repAutoClose > i");
      return { height: box(head).height, inside: box(track).right <= box(head).right - 11 && box(track).width === 32, apart: box(title).right <= box(text).left, title: title.scrollWidth <= title.clientWidth, cut: text.scrollWidth > text.clientWidth };
    })()`);
    await app.eval("document.getElementById('repSplitWrap').style.setProperty('flex-direction', 'row')");
    assert.deepEqual(await fits(280), { height: 47, inside: true, apart: true, title: true, cut: true });
    assert.deepEqual(await fits(600), { height: 47, inside: true, apart: true, title: true, cut: false });
  });
}
