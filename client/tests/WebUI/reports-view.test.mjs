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
  assert.equal(kpis.latest, "Rev 2");
  assert.equal(kpis.recOk, true);
  assert.deepEqual(kpis.opBuckets, ["Tr\u1ea7n B\u00ecnh", "Nguy\u1ec5n V\u0103n An"]);
  assert.deepEqual(kpis.prBuckets, ["UV Cu\u1ed9n", "Mimaki JV100"]);

  // Selecting 1 row must NOT alter KPI totals or charts.
  await app.click('#repItemsTbody tr[data-row-idx="0"] td[data-col-key="customer"]');
  assert.equal(await app.eval("document.getElementById('repExportBadge').textContent"), "1");
  assert.equal(await app.eval("document.querySelector('[data-kpi-val=\"kpiOrders\"]').textContent"), "4");
  assert.equal(await app.eval("document.querySelector('[data-kpi-val=\"kpiArea\"]').textContent"), "23.90 m\u00b2");
});

test("two older snapshots show separate IDs/totals and export by ID without renaming live table", async () => {
  await openReports();
  const liveBefore = await app.eval("document.getElementById('repLiveLabel').textContent");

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
  assert.equal(await app.eval("document.getElementById('repLiveLabel').textContent"), liveBefore);
  await app.click("#repExportSelectedSnapBtn");

  await app.click('#repSnapTbody tr[data-snap-id="202"]');
  const b2 = await app.eval("document.getElementById('repSnapBanner').textContent");
  assert.match(b2, /Rev 2/);
  assert.equal(await app.eval("document.getElementById('repLiveLabel').textContent"), liveBefore);
  await app.click("#repExportSelectedSnapBtn");

  const writes = (await app.control({})).writes.filter((w) => w.path.endsWith("/xlsx"));
  assert.deepEqual(writes.map((w) => w.snapId), [201, 202]);
});

test("switching month while loading drops stale response, and empty month shows 0 totals and not finalized", async () => {
  await openReports();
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
  await app.eval("document.querySelectorAll('#sharedPopover .pop-item')[1].click()");
  await app.until(async () => (await app.control({})).writes.some((w) => w.path === "/local/api/reports/monthly/live/export" && w.body.format === "csv"), "csv export");
  const csvWrite = (await app.control({})).writes.find((w) => w.path === "/local/api/reports/monthly/live/export" && w.body.format === "csv");
  assert.equal(csvWrite.body.scope, "filtered");
  assert.equal(csvWrite.body.order_ids.length, 2);
  assert.deepEqual(csvWrite.body.selected_ids, []);

  // Select 1 filtered row and export XLSX with scope=selection.
  await app.click('#repItemsTbody tr[data-row-idx="0"] td[data-col-key="customer"]');
  await app.click("#repExportBtn");
  await app.eval("document.querySelectorAll('#sharedPopover .pop-item')[0].click()");
  await app.until(async () => (await app.control({})).writes.some((w) => w.path === "/local/api/reports/monthly/live/export" && w.body.format === "xlsx"), "xlsx export");
  const xlsxWrite = (await app.control({})).writes.find((w) => w.path === "/local/api/reports/monthly/live/export" && w.body.format === "xlsx");
  assert.equal(xlsxWrite.body.scope, "selection");
  assert.equal(xlsxWrite.body.selected_ids.length, 1);

  // Split orientation cycles 4 directions and toggle hides/shows snap pane.
  await app.click("#repSplitDirBtn");
  assert.equal(await app.eval("document.getElementById('repSplitWrap').dataset.splitDir"), "right");
  await app.click("#toggleRepSnapBtn");
  assert.equal(await app.eval("document.getElementById('repSnapPane').classList.contains('pw-pane-hidden')"), true);
  await app.click("#toggleRepSnapBtn");
  assert.equal(await app.eval("document.getElementById('repSnapPane').classList.contains('pw-pane-hidden')"), false);

  // Finalize creates Rev 3 and updates KPI.
  await app.click("#repFinalizeBtn");
  await app.until(() => app.eval("!document.getElementById('pwConfirmModal').classList.contains('hidden')"), "finalize modal");
  await app.click("#pwConfirmCard .btn-primary");
  await app.until(async () => (await app.eval("document.querySelector('[data-kpi-val=\"kpiLatest\"]').textContent")) === "Rev 3", "Rev 3 finalized");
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
  const r = await app.eval(`({
    live: document.getElementById('repLiveLabel').textContent,
    kpis: Array.from(document.querySelectorAll('#repKpiStrip .kpi-lbl')).map((n) => n.textContent),
    cols: Array.from(document.querySelectorAll('#repItemsTableWrap th[data-col-key]')).map((n) => n.dataset.colKey),
    badges: Array.from(document.querySelectorAll('#repItemsTableWrap tbody .badge')).map((n) => n.textContent.trim()),
    locks: document.querySelectorAll('#repItemsTableWrap .col-ro-ico').length,
    snap: Array.from(document.querySelectorAll('#repSnapThead .th-label')).map((n) => n.textContent),
    corner: Boolean(document.querySelector('#repSnapThead .col-sel-all-btn')),
    emptyTop: document.querySelector('#rpContent .pw-empty-state').getBoundingClientRect().top
  })`);
  assert.match(r.live, /th\u00e1ng 12\/2026/);
  assert.doesNotMatch(r.live, /th\u00e1ng Th\u00e1ng/);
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

test("the funnel of a snapshot column sorts and filters, and clears again", async () => {
  await openReports();
  const revs = () => app.eval("Array.from(document.querySelectorAll('#repSnapTbody tr[data-snap-id] td:first-child')).map((n) => n.textContent.trim())");
  assert.deepEqual(await revs(), ["Rev 2", "Rev 1"]);
  const funnel = '#repSnapThead th:first-child [data-cf-col]';
  await app.click(funnel);
  await app.click('#sharedPopover [data-cf="asc"]');
  await app.click('#sharedPopover [data-cf="apply"]');
  await app.until(async () => (await revs()).join() === "Rev 1,Rev 2", "ascending");
  await app.click(funnel);
  await app.click('#sharedPopover [data-cf="expr"]');
  await app.type("*2*");
  await app.click('#sharedPopover [data-cf="apply"]');
  await app.until(async () => (await revs()).join() === "Rev 2", "filtered");
  assert.equal(await app.eval("document.querySelector('" + funnel + "').classList.contains('active')"), true);
  await app.click(funnel);
  await app.click('#sharedPopover [data-cf="clear"]');
  await app.until(async () => (await revs()).length === 2, "cleared");
});

for (const theme of ["light", "dark"]) {
  test("all text of Reports reaches 4.5:1, " + theme, async () => {
    await openReports({ theme });
    assert.deepEqual(await lowText("#view-reports"), []);
    assert.deepEqual(await lowText("#tb-reports"), []);
    assert.deepEqual(await lowText("#rightPanel"), []);
  });
}
