// Monthly Reports view (Lat 3a, spec items 14-15): KPI strip, operator & printer area charts,
// 4-way split snapshot history, read-only GitHub-filtered live table, month finalize, CSV/XLSX exports.
import { $, t, el, ico, clear, call, errorText, store, fmtDateTime, fmtShort, time12, dueIso, areaNum, fmtArea, fmtAreaUnit, fmtDim, dimsMm, units, areaUnitText, badge, zoneLabel } from "../core/store.js";
import { createTable } from "../core/table-controller.js";
import { createSimpleTable } from "../core/simple-table.js";
import { glyph } from "../core/popover-menu.js";
import { openPopover, closePopover, popoverOpen, popItem, popSep, showToast, requestConfirm } from "../core/confirm-modal.js";
import { setNotice } from "../core/notice-bar.js";
import { bindSplitter, bindPaneDrag, syncSplit, sideBySide } from "../core/pane-splitter.js";
import { saveLayout as saveLayoutPart } from "../core/ui-layout.js";
import { openCalendar } from "../core/pw-calendar-widget.js";
import { createFilterBar, filterBarNode } from "./filter-bar.js";
import { openColumnMenu, openGroupMenu, openColumnPicker } from "./orders-menus.js";

const EP = {
  monthly: (ym) => "/local/api/reports/monthly?year_month=" + encodeURIComponent(ym),
  finalize: (ym) => "/local/api/reports/monthly/" + encodeURIComponent(ym) + "/finalize",
  snapshotXlsx: (id) => "/local/api/reports/monthly/" + encodeURIComponent(id) + "/xlsx",
  liveExport: "/local/api/reports/monthly/live/export",
  settings: "/local/api/admin/settings"
};

// Columns available on ReportSnapshotItem, in the order of the mockup. It has no finishes, so those are not offered.
const REPORT_COLS = [
  ["code", "Col_Code", 146, true, true],
  ["version", "Col_FileVersion", 84, true],
  ["customer", "Col_Customer", 164, true],
  ["status", "Col_Status", 122, true],
  ["printer", "Col_Printer", 128, true],
  ["material", "Col_Material", 154, true],
  ["performer", "Col_Performer", 118, true],
  ["area", "Kpi_TotalAreaShort", 120, true, false, true],
  ["due", "Office_Col_Due", 128, true],
  ["dims", "Col_Dimensions", 128, false],
  ["qty", "Detail_Quantity", 84, false, false, true],
  ["doneAt", "Col_DoneAt", 152, true],
  ["assignee", "Kanban_Assignee", 124, false],
  ["zone", "Col_LastNetworkZone", 140, true]
];
const RECHECK_MS = 5000;
const AUTO_CLOSE_MS = 45000; // the server looks for a month to close every 30 s
const READ_ONLY = new Set(REPORT_COLS.map((c) => c[0]));
const LABEL_KEY = Object.fromEntries(REPORT_COLS.map((c) => [c[0], c[1]]));
const colLabel = (key) => t(LABEL_KEY[key] || key);
const headLabel = (c) => (c.key === "area" ? t("Office_AreaColUnit", colLabel("area"), areaUnitText()) : colLabel(c.key));

// Pure chart grouping matching LiveReportExportService.BuildOperatorAreaStats / BuildPrinterAreaStats:
// trim ends, blank -> "-", group OrdinalIgnoreCase, sum integer mm2 before unit conversion, sort descending.
export function buildAreaStats(items, selector) {
  const buckets = new Map();
  (items || []).forEach((item) => {
    const raw = selector(item);
    const trimmed = raw === null || raw === undefined ? "" : String(raw).trim();
    const label = trimmed || "-";
    const key = label.toUpperCase();
    let entry = buckets.get(key);
    if (!entry) {
      entry = { name: label, area_mm2: 0, orders: 0 };
      buckets.set(key, entry);
    }
    entry.area_mm2 += Number(item.area_mm2) || 0;
    entry.orders += 1;
  });
  return Array.from(buckets.values())
    .map((b) => ({ name: b.name, area_mm2: b.area_mm2, area_m2: b.area_mm2 / 1000000, orders: b.orders }))
    .sort((a, b) => (b.area_mm2 !== a.area_mm2 ? b.area_mm2 - a.area_mm2 : a.name.localeCompare(b.name, "vi")));
}

// Owner decision 2026-12-25: reconciliation follows only the highest revision_no snapshot.
export function evaluateReconciliation(reports) {
  if (!Array.isArray(reports) || !reports.length) return "not_finalized";
  let latest = reports[0];
  for (let i = 1; i < reports.length; i++) {
    if (Number(reports[i].revision_no) > Number(latest.revision_no)) latest = reports[i];
  }
  return latest.has_post_finalize_changes ? "has_divergence" : "matched";
}

export function projectReportItem(item, includeZone) {
  const mm2 = item.area_mm2 === null || item.area_mm2 === undefined ? null : Number(item.area_mm2);
  const due = item.expected_delivery_at || null; // epoch seconds, unlike done_at; absent from an older server, like file_version
  const row = {
    id: item.order_id,
    code: item.order_code || "",
    version: item.file_version ? "V" + item.file_version : null,
    version_sort: item.file_version || null,
    due: due ? fmtDateTime(due * 1000) : null,
    due_sort: due,
    status: "done", // the report lists finished orders only
    customer: item.customer_name || null,
    printer: item.printer_name || item.printer_code || null,
    material: item.material_name || null,
    performer: item.performer_display_name || item.performer_username || null,
    performer_username: item.performer_username || null,
    assignee: item.assignee_display_name || item.assignee_username || null,
    assignee_username: item.assignee_username || null,
    area: mm2 === null ? null : (mm2 / 1000000).toFixed(2),
    area_sort: mm2,
    dims: item.width_mm && item.height_mm ? item.width_mm + " x " + item.height_mm + " mm" : null,
    qty: item.quantity === null || item.quantity === undefined ? null : Number(item.quantity),
    doneAt: item.done_at ? fmtDateTime(item.done_at) : null,
    doneAt_sort: item.done_at || null
  };
  if (includeZone) row.zone = item.last_network_zone || null;
  return row;
}

function shiftYm(ym, delta) {
  const dt = new Date(Date.UTC(Number(ym.slice(0, 4)), Number(ym.slice(5, 7)) - 1 + delta, 1));
  return dt.getUTCFullYear() + "-" + String(dt.getUTCMonth() + 1).padStart(2, "0");
}

// "12/2026", for sentences that already say the word for month.
export const fmtMonth = (ym) => ym.slice(5, 7) + "/" + ym.slice(0, 4);
function fmtMonthLabel(ym) {
  return t("Office_MonthYearFormat", Number(ym.slice(5, 7)), Number(ym.slice(0, 4)));
}

// Ensures the toolbar & view containers carry the exact mockup DOM IDs when app.html provides minimal shells.
function ensureDom() {
  const tb = $("tb-reports");
  if (tb && !$("repMonthlyToolbar")) {
    const bar = el("div", "rep-monthly-toolbar");
    bar.id = "repMonthlyToolbar";
    bar.appendChild(filterBarNode("repItems"));

    const grp = el("div", "toolbar-group");
    const nav = el("div", "date-nav-pill");
    const prev = el("button", "date-nav-step");
    prev.type = "button";
    prev.id = "repPrevBtn";
    prev.dataset.tip = t("Rep_PrevMonth");
    prev.setAttribute("aria-label", t("Rep_PrevMonth"));
    prev.appendChild(ico("chevron-left", 13));
    const mid = el("button", "date-nav-mid");
    mid.type = "button";
    mid.id = "repMonthBtn";
    const lead = el("span", "date-nav-mid-lead");
    const calIco = el("span", "pw-ink-secondary");
    calIco.appendChild(ico("calendar", 13));
    const lbl = el("span", "pw-ellipsis");
    lbl.id = "repMonthLabel";
    lead.appendChild(calIco);
    lead.appendChild(lbl);
    const chev = el("span", "pw-ink-muted");
    chev.appendChild(ico("chevron-down", 12));
    mid.appendChild(lead);
    mid.appendChild(chev);
    const next = el("button", "date-nav-step");
    next.type = "button";
    next.id = "repNextBtn";
    next.dataset.tip = t("Rep_NextMonth");
    next.setAttribute("aria-label", t("Rep_NextMonth"));
    next.appendChild(ico("chevron-right", 13));
    nav.appendChild(prev);
    nav.appendChild(mid);
    nav.appendChild(next);
    grp.appendChild(nav);

    const colsBtn = el("button", "btn-icon pw-btn-30");
    colsBtn.type = "button";
    colsBtn.id = "repItemsColsBtn";
    colsBtn.dataset.popTrigger = "1";
    colsBtn.dataset.tip = t("Office_VisibleColumns");
    colsBtn.setAttribute("aria-label", t("Office_VisibleColumns"));
    colsBtn.setAttribute("aria-expanded", "false");
    colsBtn.appendChild(ico("columns-3", 15));
    grp.appendChild(colsBtn);
    bar.appendChild(grp);
    tb.insertBefore(bar, tb.firstChild);
  }
  if (tb && !tb.querySelector("[data-inspector-toggle]")) {
    const tail = el("div", "toolbar-group");
    const tog = el("button", "btn-icon inspector-toggle-btn active");
    tog.type = "button";
    tog.dataset.inspectorToggle = "1";
    tog.dataset.kbd = "Ctrl+.";
    tog.dataset.tip = t("Office_UnpinInspector");
    tog.setAttribute("aria-label", t("Office_UnpinInspector"));
    tog.appendChild(ico("panel-right", 15));
    tail.appendChild(tog);
    tb.appendChild(tail);
  }

  const view = $("view-reports");
  if (view && !$("repMonthlyView")) {
    const mv = el("div", "rep-view-col");
    mv.id = "repMonthlyView";

    const kpi = el("div", "report-kpi-strip");
    kpi.id = "repKpiStrip";
    mv.appendChild(kpi);

    const charts = el("div", "rep-charts-strip");
    charts.id = "repChartsStrip";
    mv.appendChild(charts);

    const split = el("div", "rep-split-wrap");
    split.id = "repSplitWrap";

    const snapPane = el("div", "pw-split-pane pw-clip-host");
    snapPane.id = "repSnapPane";
    const snapHead = el("div", "pw-panel-head rep-pane-bar");
    snapHead.id = "repSnapHead";
    snapHead.appendChild(el("span", "cat-pane-title", t("Rep_HistoryTitle")));
    const auto = el("button", "pw-switch hidden");
    auto.type = "button";
    auto.id = "repAutoClose";
    auto.setAttribute("role", "switch");
    auto.dataset.tip = t("Rep_AutoClose");
    auto.append(el("span", null, t("Rep_AutoClose")), el("i"));
    snapHead.appendChild(auto);
    snapPane.appendChild(snapHead);
    const snapWrap = el("div", "table-wrap");
    snapWrap.id = "repSnapTableWrap";
    snapWrap.tabIndex = 0;
    const snapTbl = el("table", "pw-table");
    snapTbl.id = "repSnapshotsTable";
    const snapTh = el("thead");
    snapTh.id = "repSnapThead";
    const snapTb = el("tbody");
    snapTb.id = "repSnapTbody";
    snapTbl.appendChild(snapTh);
    snapTbl.appendChild(snapTb);
    snapWrap.appendChild(snapTbl);
    snapPane.appendChild(snapWrap);

    const spl = el("div", "pw-splitter");
    spl.id = "repSplitter";
    spl.tabIndex = 0;
    spl.setAttribute("role", "separator");

    const itemsPane = el("div", "pw-split-pane pw-clip-host rep-items-pane");
    itemsPane.id = "repItemsPane";
    const snapBanner = el("div", "rep-live-banner-snap hidden");
    snapBanner.id = "repSnapBanner";
    itemsPane.appendChild(snapBanner);
    const itemsWrap = el("div", "table-wrap");
    itemsWrap.id = "repItemsTableWrap";
    itemsWrap.tabIndex = 0;
    const itemsTbl = el("table", "pw-table");
    itemsTbl.id = "repItemsTable";
    const itemsTh = el("thead");
    itemsTh.id = "repItemsThead";
    const itemsTb = el("tbody");
    itemsTb.id = "repItemsTbody";
    itemsTbl.appendChild(itemsTh);
    itemsTbl.appendChild(itemsTb);
    itemsWrap.appendChild(itemsTbl);
    itemsPane.appendChild(itemsWrap);

    split.appendChild(snapPane);
    split.appendChild(spl);
    split.appendChild(itemsPane);
    mv.appendChild(split);

    const bot = el("div", "view-bottom-bar");
    bot.id = "repItemsBottomBar";
    const botGrp = el("div", "toolbar-group");
    botGrp.id = "repMonthlyActions";

    const snapBtn = el("button", "btn adaptive-btn btn-tb-neutral active");
    snapBtn.type = "button";
    snapBtn.id = "toggleRepSnapBtn";
    snapBtn.dataset.tip = t("Rep_SnapHideTip");
    snapBtn.setAttribute("aria-pressed", "true");
    const snapIcoWrap = el("span", "btn-ico ico-badge-wrap");
    snapIcoWrap.id = "repSnapIcoWrap";
    snapIcoWrap.appendChild(glyph("history", 15));
    const snapCnt = el("span", "ico-notif-badge badge-blue num hidden");
    snapCnt.id = "repSnapBtnCount";
    snapIcoWrap.appendChild(snapCnt);
    snapBtn.appendChild(snapIcoWrap);
    snapBtn.appendChild(el("span", "btn-txt", t("Rep_HistoryTitle")));

    const finBtn = el("button", "btn btn-primary adaptive-btn");
    finBtn.type = "button";
    finBtn.id = "repFinalizeBtn";
    finBtn.dataset.tip = t("Btn_FinalizeMonth");
    const finIco = el("span", "btn-ico");
    finIco.appendChild(ico("lock", 13));
    finBtn.appendChild(finIco);
    finBtn.appendChild(el("span", "btn-txt", t("Btn_FinalizeMonthShort")));

    const expBtn = el("button", "btn adaptive-btn btn-tb-neutral tone-excel btn-tb-rep-excel");
    expBtn.type = "button";
    expBtn.id = "repExportBtn";
    expBtn.dataset.popTrigger = "1";
    expBtn.dataset.tip = t("Rep_ExportBtn");
    const expIcoWrap = el("span", "btn-ico ico-badge-wrap");
    expIcoWrap.id = "repExportIcoWrap";
    expIcoWrap.appendChild(ico("file-spreadsheet", 16));
    const expCnt = el("span", "ico-notif-badge badge-excel num hidden");
    expCnt.id = "repExportBadge";
    expIcoWrap.appendChild(expCnt);
    expBtn.appendChild(expIcoWrap);
    expBtn.appendChild(el("span", "btn-txt", t("Rep_ExportBtn")));

    const chartsBtn = el("button", "btn adaptive-btn btn-tb-neutral");
    chartsBtn.type = "button";
    chartsBtn.id = "toggleRepChartsBtn";
    chartsBtn.setAttribute("aria-label", t("Report_ChartsTitle"));
    chartsBtn.setAttribute("aria-controls", "repChartsStrip");
    const chartsIco = el("span", "btn-ico");
    chartsIco.appendChild(ico("chart-column", 15));
    chartsBtn.appendChild(chartsIco);
    chartsBtn.appendChild(el("span", "btn-txt", t("Rep_ChartsBtn")));

    botGrp.appendChild(snapBtn);
    botGrp.appendChild(chartsBtn);
    botGrp.appendChild(finBtn);
    botGrp.appendChild(expBtn);
    bot.appendChild(botGrp);
    mv.appendChild(bot);
    view.insertBefore(mv, view.firstChild);
  }
}

export function initReports(app) {
  ensureDom();
  if (!$("repMonthlyView") || !$("repItemsTableWrap")) return { render: () => {}, reload: () => {}, applyLayout: () => {} };

  const isManager = () => Boolean(store.user && store.user.role === "manager");
  const cols = REPORT_COLS.map(([key, , width, visible, frozen, right]) => ({ key, width, visible, frozen: Boolean(frozen), right: Boolean(right) }));
  if (!isManager()) {
    const zi = cols.findIndex((c) => c.key === "zone");
    if (zi >= 0) cols.splice(zi, 1);
  }

  let yearMonth = store.todayIso.slice(0, 7);
  let shownMonth = yearMonth;
  let loadGen = 0;
  let loadId = null;
  let loading = false;
  let again = false; // the month changed on the server while it was loading
  let known = false; // the shown month was read; without that it has no figures
  const finalizing = new Set(); // months with a finalize request running
  const unsure = new Map(); // month -> {before: its newest revision before a finalize whose answer was lost, missedAt: first read without a newer one}
  const newestRev = () => (reports.length ? Number(reports[0].revision_no) : 0);
  let loadError = "";
  const emptyText = (key) => t(known ? key : loadError ? "Rep_NotLoaded" : "Office_Loading");
  let liveItemsRaw = [];
  let rows = [];
  let reports = [];
  let liveTotalOrders = 0;
  let liveTotalAreaMm2 = 0;
  let reconciliation = "not_finalized";
  const snapSel = new Set();
  let selectedIds = [];
  const layoutState = { snapOpen: true, splitDir: "bottom", snapSize: 192, chartsOpen: false };

  const wrap = $("repItemsTableWrap");

  // ---------- Live Items Table (read-only) ----------
  function cellText(r, key) {
    switch (key) {
      case "version": return r.version_sort ? "v" + r.version_sort : "";
      case "due": return r.due_sort ? fmtShort(dueIso(r)) + " " + time12(r.due_sort * 1000) : "";
      case "area": return r.area_sort === null || r.area_sort === undefined ? "" : areaNum(r.area_sort);
      case "dims": return dimsMm(r) ? dimsMm(r).map(fmtDim).join("\u00d7") + " " + units.dim : r.dims || "";
      case "qty": return r.qty === null || r.qty === undefined ? "" : String(r.qty);
      case "status": return t("Status_done");
      case "zone": return zoneLabel(r.zone);
      default: return r[key] || "";
    }
  }
  const CELL_CLASS = {
    code: "cell-code num", version: "num cell-secondary", due: "num cell-muted", customer: "cell-primary", printer: "cell-secondary", material: "cell-secondary",
    performer: "cell-secondary", assignee: "cell-secondary", area: "num cell-primary",
    doneAt: "num cell-muted", dims: "num cell-secondary", qty: "num cell-primary", zone: "cell-secondary"
  };
  const DASHED = new Set(["version", "due", "printer", "material", "performer", "assignee", "doneAt", "dims"]);

  function cellOf(r, c) {
    if (c.key === "status") return { k: "s" + r.status, make: (td) => td.appendChild(badge(r.status)) };
    const text = cellText(r, c.key);
    return { t: text || (DASHED.has(c.key) ? "\u2014" : ""), c: CELL_CLASS[c.key] };
  }

  function groupNode(group, _key, folded) {
    const gbox = el("div", "gh-group-sticky");
    const mk = (attr, iconName, tip) => {
      const b = el("button", "btn-icon pw-grp-btn");
      b.type = "button";
      b.tabIndex = -1;
      b.dataset[attr] = "1";
      b.dataset.tip = tip;
      b.setAttribute("aria-label", tip + ": " + group.label);
      b.appendChild(ico(iconName, 14));
      gbox.appendChild(b);
      return b;
    };
    const chev = mk("grpToggle", "chevron-down", t(folded ? "Office_GroupExpand" : "Office_GroupCollapse"));
    chev.firstChild.classList.add("gh-group-chev");
    gbox.appendChild(el("span", "gh-group-title", group.label));
    gbox.appendChild(el("span", "gh-group-count num", String(group.rows.length)));
    gbox.appendChild(el("span", "gh-group-desc num", fmtAreaUnit(group.rows.reduce((s, r) => s + (r.area_sort || 0), 0))));
    mk("grpMenu", "ellipsis", t("Office_GroupMenu")).dataset.popTrigger = "1";
    return gbox;
  }

  const table = createTable({
    wrap, table: $("repItemsTable"), thead: $("repItemsThead"), tbody: $("repItemsTbody"), marquee: $("marqueeBox"), cols,
    rowId: (r) => r.id,
    label: headLabel,
    gridLabel: t("Tab_Reports"),
    filteredKeys: () => filter.filteredKeys(),
    readOnlyCols: READ_ONLY,
    hideLocks: true,
    emptyText: () => loadError || t("Office_EmptyOrders"),
    sortValue: (r, key) => {
      if (key === "area") return r.area_sort;
      if (key === "version") return r.version_sort;
      if (key === "due") return r.due_sort;
      if (key === "doneAt") return r.doneAt_sort;
      if (key === "qty") return r.qty;
      if (key === "dims") return dimsMm(r) ? dimsMm(r)[0] * dimsMm(r)[1] : null;
      return r[key] === undefined ? null : r[key];
    },
    cell: cellOf,
    groupLabel: (r, key) => cellText(r, key) || t("Filter_BlankItem"),
    groupNode,
    onSelect: (ids, _anchor, live) => {
      selectedIds = ids;
      syncActionButtons();
      if (!live && app.layout.tab === "reports") app.views.inspector.showFor(ids, { rows }); // rows also leave a hidden table
    },
    onOpen: (row) => {
      if (app && app.pinInspector) app.pinInspector();
      if (app && app.views && app.views.inspector) app.views.inspector.showFor([row.id], { rows, pinned: true });
    },
    onHeaderMenu: (col, btn) => openColumnMenu(menus, col, btn),
    onColumnFilter: (col, btn) => filter.openColumnFilter(col, btn),
    onGroupMenu: (group, btn) => openGroupMenu(menus, group, btn),
    onSort: () => filter.syncBarButtons(),
    onLayout: () => saveTableLayout(),
    onBeforeChange: () => {}
  });

  const menus = {
    table, cols, wrap, label: (c) => colLabel(c.key),
    openFilter: (col, btn) => filter.openColumnFilter(col, btn),
    saveLayout: () => saveTableLayout(),
    setVisible: (c, on) => { table.setVisible(c.key, on); filter.refresh(); },
    resetColumns: () => {
      defaultColumns();
      table.render();
      table.autoFit();
      filter.refresh();
      saveTableLayout();
    }
  };

  function defaultColumns() {
    cols.sort((a, b) => REPORT_COLS.findIndex((x) => x[0] === a.key) - REPORT_COLS.findIndex((x) => x[0] === b.key));
    cols.forEach((c) => {
      const d = REPORT_COLS.find((x) => x[0] === c.key);
      c.visible = d[3];
      c.width = d[2];
      c.frozen = Boolean(d[4]);
    });
  }
  function saveTableLayout() {
    fitted = true;
    saveLayoutPart("report-items", () => ({
      table_id: "report-items",
      patch: { columns: cols.map((c) => ({ key: c.key, width: c.width, visible: c.visible, frozen: c.frozen })) }
    }));
  }
  function saveReportsPaneLayout() {
    saveLayoutPart("reports-layout", () => ({
      patch: { reports_layout: { snap_open: layoutState.snapOpen, split_dir: layoutState.splitDir, snap_size: layoutState.snapSize, charts_open: layoutState.chartsOpen } }
    }));
  }
  function applyLayout(data) {
    if (!data) return;
    defaultColumns();
    fitted = false;
    const saved = data.tables && data.tables["report-items"] && data.tables["report-items"].columns;
    if (Array.isArray(saved) && saved.length) {
      const at = new Map(saved.map((c, i) => [c.key, i]));
      cols.sort((a, z) => (at.has(a.key) ? at.get(a.key) : 99) - (at.has(z.key) ? at.get(z.key) : 99));
      cols.forEach((c) => {
        const s = saved[at.get(c.key)];
        if (s) Object.assign(c, { width: Number(s.width) || c.width, visible: s.visible === true || c.key === "code", frozen: s.frozen === true });
      });
    }
    const rl = data.reports_layout;
    if (rl) Object.assign(layoutState, { snapOpen: rl.snap_open, splitDir: rl.split_dir, snapSize: rl.snap_size, chartsOpen: rl.charts_open === true });
    renderCharts();
    if (Array.isArray(saved) && saved.length) fitted = true;
    syncSplitLayout();
    table.render();
    filter.refresh();
    fitOnce();
  }
  let fitted = false; // like the Orders table: content widths once, unless the user saved their own
  function fitOnce() {
    if (fitted || !rows.length || wrap.offsetParent === null) return;
    fitted = true;
    table.autoFit();
  }

  // ---------- GitHub Filter Bar ----------
  const filter = createFilterBar({
    id: "repItems", tab: "reports", table, wrap, cols, label: colLabel, rows: () => rows,
    notApplied: t("Rep_FilterNotApplied"),
    onFilter: syncActionButtons,
    onNotApplied: syncActionButtons
  });
  if ($("repItemsColsBtn")) {
    $("repItemsColsBtn").addEventListener("click", (e) => { e.stopPropagation(); openColumnPicker(menus, e.currentTarget); });
  }

  // ---------- KPI Strip & Two Area Charts ----------
  function renderKpis() {
    const strip = clear($("repKpiStrip"));
    const latest = reports.length
      ? reports.reduce((best, r) => (Number(r.revision_no) > Number(best.revision_no) ? r : best), reports[0])
      : null;
    const recState = reports.length ? evaluateReconciliation(reports) : (reconciliation || "not_finalized");
    const recText = latest ? recOf(latest) : t("Rep_NoSnapshotReconcile");
    const recCls = recState === "not_finalized" ? "kpi-val is-muted"
      : recState === "has_divergence" ? "kpi-val is-warn"
        : "kpi-val is-ok";
    const cards = [
      ["kpiOrders", t("Rep_KpiDone"), String(liveTotalOrders), "kpi-val num"],
      ["kpiArea", t("Rep_KpiArea"), fmtAreaUnit(liveTotalAreaMm2), "kpi-val num"],
      ["kpiLatest", t("Rep_KpiLatest"), latest ? revNo(latest) : t("Kpi_NoSnapshot"), "kpi-val" + (latest ? " num" : " is-muted")],
      ["kpiReconcile", t("Rep_Reconcile"), recText, recCls]
    ];
    if (!known) cards.forEach((c) => { c[2] = "\u2014"; c[3] = "kpi-val is-muted"; });
    cards.forEach(([id, lbl, val, cls]) => {
      const card = el("div", "kpi-box");
      card.dataset.kpi = id;
      card.appendChild(el("div", "kpi-lbl", lbl));
      const v = el("div", cls, val);
      v.dataset.kpiVal = id;
      card.appendChild(v);
      strip.appendChild(card);
    });
  }

  function renderChartCard(host, titleKey, stats, isPrinter, testId) {
    const card = el("div", "rep-chart-card");
    card.dataset.chart = testId;
    card.appendChild(el("div", "rep-chart-title", t(titleKey)));
    if (!stats.length) {
      card.appendChild(el("div", "rep-chart-empty", emptyText("Report_ChartEmpty")));
      host.appendChild(card);
      return;
    }
    const maxMm2 = stats[0].area_mm2 || 1;
    const list = el("div", "rep-chart-list");
    stats.forEach((b) => {
      const row = el("div", "rep-chart-row");
      row.dataset.bucket = b.name;
      const name = el("span", "rep-chart-name", b.name);
      name.title = b.name;
      const track = el("div", "rep-chart-track");
      const fill = el("div", "rep-chart-fill" + (isPrinter ? " is-printer" : ""));
      const pct = Math.max(2, Math.min(100, Math.round((b.area_mm2 / maxMm2) * 100)));
      fill.style.setProperty("width", pct + "%");
      track.appendChild(fill);
      const val = el("span", "rep-chart-val num", fmtAreaUnit(b.area_mm2) + " \u00b7 " + t("Rep_ChartOrdersCount", b.orders));
      row.appendChild(name);
      row.appendChild(track);
      row.appendChild(val);
      list.appendChild(row);
    });
    card.appendChild(list);
    host.appendChild(card);
  }

  function renderCharts() {
    const open = layoutState.chartsOpen;
    const strip = clear($("repChartsStrip"));
    strip.classList.toggle("hidden", !open);
    const btn = $("toggleRepChartsBtn");
    btn.classList.toggle("active", open);
    btn.setAttribute("aria-expanded", String(open));
    btn.dataset.tip = t(open ? "Rep_ChartsHideTip" : "Rep_ChartsShowTip");
    if (!open) return;
    const opStats = buildAreaStats(liveItemsRaw, (i) => i.performer_display_name);
    const prStats = buildAreaStats(liveItemsRaw, (i) => i.printer_name);
    renderChartCard(strip, "Report_ChartByOperator", opStats, false, "operator");
    renderChartCard(strip, "Report_ChartByPrinter", prStats, true, "printer");
  }

  // ---------- Snapshots Table & Split ----------
  // An older server sends no kind and no count.
  const revNo = (r) => t(r.kind === "manual" ? "Rep_RevManual" : r.kind === "auto" ? "Rep_RevAuto" : "Rep_RevFormat", r.revision_no);
  const recOf = (r) => (!r.has_post_finalize_changes ? t("Rep_ReconcileOk") : r.changed_orders ? t("Rep_ChangedOrders", r.changed_orders) : t("Rep_ChangedAfterClose"));
  const changedOrders = (r) => (r.has_post_finalize_changes ? Number(r.changed_orders) || 0.5 : 0); // changed, but not known by how many: after the matching ones
  function snapCols() {
    return [
      { key: "rev", label: t("Rep_ColRevision"), width: 150, text: revNo, sort: (r) => Number(r.revision_no), num: true },
      { key: "createdAt", label: t("Rep_ColCreatedAt"), width: 155, text: (r) => fmtDateTime(r.created_at), sort: (r) => Number(r.created_at) },
      { key: "by", label: t("Report_CreatedBy"), width: 150, text: (r) => r.created_by_display_name || r.created_by_username || "" },
      { key: "orders", label: t("Rep_ColOrders"), width: 88, right: true, text: (r) => String(r.total_orders), sort: (r) => Number(r.total_orders) },
      { key: "area", label: t("Rep_TotalAreaCol", areaUnitText()), width: 116, right: true, text: (r) => areaNum(r.total_area_mm2), sort: (r) => Number(r.total_area_mm2) },
      { key: "div", label: t("Rep_Reconcile"), width: 140, text: recOf, sort: changedOrders, num: true }
    ];
  }
  const snapTable = createSimpleTable({
    app, tableId: "report-snapshots", wrap: $("repSnapTableWrap"), table: $("repSnapshotsTable"), redraw: () => renderSnapshots(),
    select: { set: snapSel, id: (r) => r.id, changed: () => { renderSnapBanner(); syncActionButtons(); } }
  });

  function renderSnapshots() {
    const sCols = snapCols();
    const list = snapTable.rows(sCols, reports);
    const tbody = clear($("repSnapTbody"));
    if (!list.length) {
      const tr = el("tr", "pw-empty-row");
      const td = el("td", "pw-empty-cell", emptyText(reports.length ? "Rep_SnapEmpty" : "Rep_SnapNone"));
      td.colSpan = sCols.length + 1;
      tr.appendChild(td);
      tbody.appendChild(tr);
    } else {
      list.forEach((r) => {
        const tr = el("tr");
        tr.dataset.snapId = String(r.id);
        sCols.forEach((c) => {
          const td = el("td", c.right ? "align-right num" : "");
          if (c.key === "rev") {
            td.className = "cell-primary num";
            td.textContent = c.text(r);
          } else if (c.key === "createdAt") {
            td.className = "num cell-secondary";
            td.textContent = c.text(r);
          } else if (c.key === "div") {
            const b = el("span", "badge " + (r.has_post_finalize_changes ? "badge-sync" : "badge-done"));
            b.appendChild(el("span", "badge-dot"));
            b.appendChild(el("span", null, c.text(r)));
            td.appendChild(b);
          } else {
            td.textContent = c.text(r);
          }
          tr.appendChild(td);
        });
        tr.appendChild(el("td", "gh-fill-spacer"));
        tbody.appendChild(tr);
      });
    }
    snapTable.done();

    const cnt = $("repSnapBtnCount");
    if (cnt) {
      cnt.textContent = String(reports.length);
      cnt.classList.toggle("hidden", reports.length <= 0);
    }
    renderSnapBanner();
  }

  // The banner and the export speak of one closing; with several picked they have none.
  const selectedSnapshot = () => (snapSel.size === 1 && reports.find((r) => snapSel.has(r.id))) || null;

  function renderSnapBanner() {
    const sb = $("repSnapBanner");
    if (!sb) return;
    const snap = selectedSnapshot();
    clear(sb);
    sb.classList.toggle("hidden", !snap);
    if (!snap) return;
    sb.dataset.selectedSnapId = String(snap.id);
    sb.appendChild(el("span", null, t("Rep_SelectedSnapBanner", snap.revision_no, fmtDateTime(snap.created_at), snap.total_orders, fmtAreaUnit(snap.total_area_mm2))));
    const exp = el("button", "btn pw-btn-26", t("Rep_ExportSnapXlsx", snap.revision_no));
    exp.type = "button";
    exp.id = "repExportSelectedSnapBtn";
    exp.addEventListener("click", () => exportSnapshot(snap));
    sb.appendChild(exp);
  }

  function syncSplitLayout() {
    const split = $("repSplitWrap");
    const pane = $("repSnapPane");
    const spl = $("repSplitter");
    const btn = $("toggleRepSnapBtn");
    if (!split || !pane || !spl) return;
    syncSplit(split, spl, layoutState.splitDir);
    split.dataset.splitDir = layoutState.splitDir;
    pane.classList.toggle("pw-pane-hidden", !layoutState.snapOpen);
    spl.classList.toggle("pw-pane-hidden", !layoutState.snapOpen);
    pane.style.setProperty("flex", "0 1 " + layoutState.snapSize + "px");
    if (btn) {
      btn.classList.toggle("active", layoutState.snapOpen);
      btn.setAttribute("aria-pressed", String(layoutState.snapOpen));
      btn.dataset.tip = t(layoutState.snapOpen ? "Rep_SnapHideTip" : "Rep_SnapShowTip");
    }
  }

  const snapNormal = () => (sideBySide(layoutState.splitDir) ? 380 : 192);
  function initSplitControls() {
    const toggleSnaps = () => {
      layoutState.snapOpen = !layoutState.snapOpen;
      syncSplitLayout();
      saveReportsPaneLayout();
    };
    if ($("toggleRepSnapBtn")) $("toggleRepSnapBtn").addEventListener("click", toggleSnaps);
    $("toggleRepChartsBtn").addEventListener("click", () => {
      layoutState.chartsOpen = !layoutState.chartsOpen;
      renderCharts();
      saveReportsPaneLayout();
    });
    bindSplitter($("repSplitter"), t("Office_ResizeSnapshots"), () => {
      const wide = sideBySide(layoutState.splitDir);
      const room = $("repSplitWrap")[wide ? "clientWidth" : "clientHeight"] - 1;
      const min = wide ? 280 : 144;
      const max = Math.max(min + 40, room - (wide ? 360 : 220));
      return {
        side: layoutState.splitDir, pane: $("repSnapPane"), min, max, normal: snapNormal(),
        get: () => Math.min(max, layoutState.snapSize), // a size saved in a larger window
        set: (v) => { layoutState.snapSize = v; syncSplitLayout(); },
        commit: saveReportsPaneLayout,
        hide: () => { toggleSnaps(); showToast(t("Office_PaneHidden_Snapshots")); }
      };
    });
    bindPaneDrag($("repSnapHead"), $("repSplitWrap"), true, (dir) => {
      const turned = sideBySide(dir) !== sideBySide(layoutState.splitDir);
      layoutState.splitDir = dir;
      if (turned) layoutState.snapSize = snapNormal(); // the size belongs to the other axis
      syncSplitLayout();
      saveReportsPaneLayout();
    });
  }

  // ---------- Actions: Finalize & Export ----------
  const thisMonth = () => store.todayIso.slice(0, 7);
  const pickedIds = () => {
    const picked = new Set(selectedIds);
    return table.view.map((r) => r.id).filter((id) => picked.has(id));
  };
  function syncActionButtons() {
    const expBadge = $("repExportBadge");
    if (expBadge) {
      expBadge.textContent = String(selectedIds.length);
      expBadge.classList.toggle("hidden", selectedIds.length <= 0);
    }
    const canLive = Boolean(loadId) && !loading && table.view.length > 0 && !filter.notApplied;
    const snapTarget = selectedSnapshot() || (reports.length ? reports[0] : null);
    if ($("repExportBtn")) $("repExportBtn").disabled = !canLive && !snapTarget;
    if ($("repFinalizeBtn")) $("repFinalizeBtn").classList.toggle("hidden", shownMonth > thisMonth());
    if ($("repFinalizeBtn")) $("repFinalizeBtn").disabled = loading || !loadId || finalizing.has(shownMonth) || unsure.has(shownMonth);
  }

  async function exportLive(format) {
    if (!loadId || !table.view.length || filter.notApplied) {
      showToast(t(filter.notApplied ? "Office_ExportFilterError" : "Office_ExportEmpty"));
      return;
    }
    const orderIds = table.view.map((r) => r.id);
    const selInOrder = pickedIds();
    const scope = selInOrder.length ? "selection" : "filtered";
    const res = await call("POST", EP.liveExport, {
      format,
      load_id: loadId,
      scope,
      order_ids: orderIds,
      selected_ids: selInOrder
    });
    if (!res.ok) {
      showToast(errorText(res));
      if (res.status === 409) reload();
      return;
    }
    if (res.data && res.data.saved) showToast(t(format === "csv" ? "Rep_ExportCsvSaved" : "Office_ExportSaved"));
  }

  async function exportSnapshot(snap) {
    if (!snap) return;
    const res = await call("POST", EP.snapshotXlsx(snap.id));
    if (!res.ok) {
      showToast(errorText(res));
      if (res.status === 404 || res.status === 409) reload();
      return;
    }
    if (res.data && res.data.saved) showToast(t("Office_ExportSaved"));
  }

  if ($("repExportBtn")) {
    $("repExportBtn").addEventListener("click", (e) => {
      e.stopPropagation();
      if (popoverOpen() && e.currentTarget.classList.contains("is-open")) { closePopover(); return; }
      const canLive = Boolean(loadId) && !loading && table.view.length > 0 && !filter.notApplied;
      const snap = selectedSnapshot() || (reports.length ? reports[0] : null);
      const picked = pickedIds().length;
      const xlsxItem = popItem(t(picked ? "Rep_ExportPickedXlsx" : "Rep_ExportLiveXlsx", picked), { onClick: () => { closePopover(); exportLive("xlsx"); } });
      const csvItem = popItem(t(picked ? "Rep_ExportPickedCsv" : "Rep_ExportLiveCsv", picked), { onClick: () => { closePopover(); exportLive("csv"); } });
      xlsxItem.disabled = !canLive;
      csvItem.disabled = !canLive;
      const items = [xlsxItem, csvItem];
      if (snap) {
        items.push(popSep(), popItem(t("Rep_ExportSnapXlsx", snap.revision_no), {
          onClick: () => { closePopover(); exportSnapshot(snap); }
        }));
      }
      openPopover(e.currentTarget, items, { minWidth: 248, focus: true });
    });
  }

  if ($("repFinalizeBtn")) {
    $("repFinalizeBtn").addEventListener("click", async () => {
      const targetYm = shownMonth;
      const message = [t("Rep_FinalizeConfirm", fmtMonth(targetYm), liveTotalOrders, fmtArea(liveTotalAreaMm2))];
      if (!liveTotalOrders) message.push(t("Rep_FinalizeEmpty"));
      if (targetYm === thisMonth()) message.push(t("Rep_FinalizeNotOver"));
      const ok = await requestConfirm({ message: message.join(" "), danger: false });
      if (!ok || finalizing.has(targetYm) || unsure.has(targetYm)) return;
      const before = newestRev();
      const key = "reports-finalize-" + targetYm;
      finalizing.add(targetYm);
      setNotice(key, null);
      syncActionButtons();
      const res = await call("POST", EP.finalize(targetYm));
      finalizing.delete(targetYm);
      if (res.status === 0 || res.status >= 500) {
        // The server may have written it: locked until the month is read again (settleFinalize), never sent again by itself.
        unsure.set(targetYm, { before, missedAt: 0 });
        setNotice(key, {
          tab: "reports", danger: true, text: t("Rep_FinalizeUnknown"),
          actions: [[t("Office_Reload"), () => switchMonth(targetYm)]]
        });
      } else if (!res.ok) showToast(errorText(res));
      else showToast(t("Rep_FinalizeDone", fmtMonth(targetYm), res.data && res.data.report ? res.data.report.revision_no : ""));
      reload();
    });
  }

  // The month was just read: its newest revision answers what a lost reply left open. The request may reach the server after that
  // read, so "not written" needs a second one, begun RECHECK_MS later.
  function settleFinalize(readAt) {
    const open = unsure.get(shownMonth);
    if (!open) return;
    const key = "reports-finalize-" + shownMonth;
    const written = newestRev() > open.before;
    if (!written && (!open.missedAt || readAt - open.missedAt < RECHECK_MS)) {
      const ym = shownMonth;
      if (!open.missedAt) setTimeout(() => { if (shownMonth === ym) changed(); }, RECHECK_MS + 50);
      open.missedAt = open.missedAt || performance.now();
      return;
    }
    unsure.delete(shownMonth);
    setNotice(key, written ? null : {
      tab: "reports", danger: true, text: t("Rep_FinalizeNotWritten", fmtMonth(shownMonth)),
      actions: [[t("Btn_Close"), () => setNotice(key, null)]]
    });
    if (written) showToast(t("Rep_FinalizeDone", fmtMonth(shownMonth), newestRev()));
  }

  // ---------- Automatic closing: the switch in the head of the history ----------
  let autoClose = null; // null: not read, or a server without it; then there is no switch
  let autoBusy = false;
  let autoRead = 0;
  function syncAutoClose() {
    const sw = $("repAutoClose");
    sw.classList.toggle("hidden", autoClose === null);
    sw.setAttribute("aria-checked", String(autoClose === true));
    sw.setAttribute("aria-disabled", String(autoBusy));
  }
  async function readAutoClose() {
    const turn = ++autoRead;
    const res = await call("GET", EP.settings);
    if (turn !== autoRead) return;
    autoClose = res.ok && typeof res.data.monthly_auto_close === "boolean" ? res.data.monthly_auto_close : null;
    syncAutoClose();
  }
  async function saveAutoClose(on) {
    autoRead++; // a read begun before the change must not undo it
    syncAutoClose();
    const res = await call("PUT", EP.settings, { monthly_auto_close: on });
    const lost = res.status === 0 || res.status >= 500;
    if (res.ok) autoClose = on;
    else if (lost) await readAutoClose();
    if (!res.ok && autoClose !== on) showToast(errorText(res));
    // No event tells of a closing by the server, and a request whose answer was lost may still arrive.
    if (lost || (res.ok && on)) setTimeout(changed, AUTO_CLOSE_MS);
  }
  $("repAutoClose").addEventListener("click", async () => {
    if (autoBusy) return;
    autoBusy = true;
    const on = !autoClose;
    if (!on || await requestConfirm({ message: t("Rep_AutoCloseConfirm"), okLabel: t("Rep_AutoCloseOk") })) await saveAutoClose(on);
    autoBusy = false;
    syncAutoClose();
  });

  // ---------- Month Navigation & Load ----------
  function setMonthLabel(ym) {
    if ($("repMonthLabel")) $("repMonthLabel").textContent = fmtMonthLabel(ym);
  }
  function switchMonth(nextYm) {
    yearMonth = nextYm;
    setMonthLabel(yearMonth);
    snapSel.clear();
    reload();
  }
  if ($("repPrevBtn")) $("repPrevBtn").addEventListener("click", () => switchMonth(shiftYm(yearMonth, -1)));
  if ($("repNextBtn")) $("repNextBtn").addEventListener("click", () => switchMonth(shiftYm(yearMonth, 1)));
  if ($("repMonthBtn")) {
    $("repMonthBtn").addEventListener("click", (e) => {
      e.stopPropagation();
      openCalendar(e.currentTarget, yearMonth, (ym) => { if (ym) switchMonth(ym); }, {
        todayIso: store.todayIso, mode: "month", focus: true,
        quickLabel: t("FilterOp_ThisMonth"), onQuick: () => switchMonth(thisMonth())
      });
    });
  }

  async function reload() {
    const wantYm = yearMonth;
    const gen = ++loadGen;
    const readAt = performance.now();
    loading = true;
    again = false;
    loadId = null;
    delete wrap.dataset.loadedMonth;
    syncActionButtons();
    if (isManager() && !autoBusy) readAutoClose();

    let res = await call("GET", EP.monthly(wantYm));
    if (gen === loadGen && res.status === 409 && res.data.error_code === "stale_view") {
      res = await call("GET", EP.monthly(wantYm));
    }
    if (gen !== loadGen) return; // superseded by a newer month switch
    loading = false;

    if (!res.ok) {
      loadError = errorText(res);
      if (res.status === 403 || wantYm !== shownMonth || !known) {
        shownMonth = wantYm;
        known = false;
        liveItemsRaw = [];
        rows = [];
        reports = [];
        liveTotalOrders = 0;
        liveTotalAreaMm2 = 0;
        reconciliation = "not_finalized";
        renderAll();
      }
      setNotice("reports-load", {
        tab: "reports", danger: true, text: t("Rep_LoadFailed", fmtMonth(wantYm)), detail: loadError,
        actions: [[t("Update_Retry"), reload]]
      });
      syncActionButtons();
      if (again) reload();
      return;
    }

    setNotice("reports-load", null);
    loadError = "";
    known = true;
    const d = res.data || {};
    shownMonth = d.year_month || wantYm;
    setMonthLabel(shownMonth);
    loadId = d.load_id || null;
    liveItemsRaw = Array.isArray(d.live_items) ? d.live_items : [];
    rows = liveItemsRaw.map((item) => projectReportItem(item, isManager()));
    reports = Array.isArray(d.reports) ? d.reports.slice().sort((a, b) => Number(b.revision_no) - Number(a.revision_no)) : [];
    liveTotalOrders = Number(d.live_total_orders !== undefined ? d.live_total_orders : liveItemsRaw.length) || 0;
    liveTotalAreaMm2 = Number(d.live_total_area_mm2 !== undefined ? d.live_total_area_mm2 : liveItemsRaw.reduce((s, i) => s + (Number(i.area_mm2) || 0), 0)) || 0;
    reconciliation = reports.length ? evaluateReconciliation(reports) : (d.reconciliation || "not_finalized");
    wrap.dataset.loadedMonth = shownMonth;
    settleFinalize(readAt);
    renderAll();
    if (again) reload();
  }

  function renderAll() {
    renderKpis();
    renderCharts();
    renderSnapshots();
    filter.apply(true);
    fitOnce();
    syncActionButtons();
  }

  const inspBtn = $("tb-reports") && $("tb-reports").querySelector("[data-inspector-toggle]");
  if (inspBtn && app && app.layout && app.syncDocks) {
    inspBtn.addEventListener("click", () => app.toggleInspectorDock());
  }
  store.on("units", () => {
    renderKpis();
    renderCharts();
    renderSnapshots();
    table.render();
  });
  store.on("layout", applyLayout);
  store.on("today", syncActionButtons);
  const changed = () => { if (loading) again = true; else if (loadGen) reload(); }; // loadGen 0: never opened
  store.on("local.refresh", (d) => { if (d && d.scope === "reports") changed(); });
  store.on("reconnected", changed);
  store.on("session-end", () => {
    loadGen++;
    loadId = null;
    liveItemsRaw = [];
    rows = [];
    reports = [];
  });

  initSplitControls();
  setMonthLabel(yearMonth);
  syncSplitLayout();
  renderCharts();
  if (app && app.savedLayout) applyLayout(app.savedLayout);

  return {
    render: () => {
      syncSplitLayout();
      table.render();
      fitOnce(); // the layout may have been reset on another view
      app.views.inspector.showFor(selectedIds, { rows }); // never the order of another tab
      if (!wrap.dataset.loadedMonth && !loading) reload();
    },
    reload,
    applyLayout,
    setMonth: switchMonth,
    table
  };
}
