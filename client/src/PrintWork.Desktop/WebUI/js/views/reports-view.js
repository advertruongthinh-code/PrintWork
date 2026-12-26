// Monthly Reports view (Lat 3a, spec items 14-15): KPI strip, operator & printer area charts,
// 4-way split snapshot history, read-only GitHub-filtered live table, month finalize, CSV/XLSX exports.
import { $, t, el, ico, clear, call, errorText, store, fmtDate, fmtDateTime, areaNum, fmtAreaUnit, fmtDim, dimsMm, units, areaUnitText } from "../core/store.js";
import { createTable } from "../core/table-controller.js";
import { openPopover, closePopover, popoverOpen, popItem, popTitle, popSep, showToast, requestConfirm } from "../core/confirm-modal.js";
import { setNotice } from "../core/notice-bar.js";
import { saveLayout as saveLayoutPart } from "../core/ui-layout.js";
import { openCalendar } from "../core/pw-calendar-widget.js";
import { ORDER_FILTER_FIELDS, compile, serialize } from "../gh-filter-engine.js";
import { openFilterEditor } from "./orders-filter-editor.js";
import { openColumnMenu, openGroupMenu, openColumnPicker, norm } from "./orders-menus.js";
import { zoneLabel } from "./orders-view.js";

const EP = {
  monthly: (ym) => "/local/api/reports/monthly?year_month=" + encodeURIComponent(ym),
  finalize: (ym) => "/local/api/reports/monthly/" + encodeURIComponent(ym) + "/finalize",
  snapshotXlsx: (id) => "/local/api/reports/monthly/" + encodeURIComponent(id) + "/xlsx",
  liveExport: "/local/api/reports/monthly/live/export"
};

// Columns available on ReportSnapshotItem (spec section 7 & 15; seenAt hidden/absent, zone manager-only).
const REPORT_COLS = [
  ["code", "Col_Code", 146, true, true],
  ["customer", "Col_Customer", 168, true],
  ["printer", "Col_Printer", 132, true],
  ["material", "Col_Material", 154, true],
  ["performer", "Col_Performer", 128, true],
  ["area", "Kpi_TotalAreaShort", 140, true, false, true],
  ["dims", "Col_Dimensions", 128, true],
  ["qty", "Detail_Quantity", 84, true, false, true],
  ["finishes", "Col_PostProcesses", 150, false],
  ["doneAt", "Col_DoneAt", 152, true],
  ["assignee", "Kanban_Assignee", 124, false],
  ["zone", "Col_LastNetworkZone", 140, true]
];
const READ_ONLY = new Set(REPORT_COLS.map((c) => c[0]));
const LABEL_KEY = Object.fromEntries(REPORT_COLS.map((c) => [c[0], c[1]]));
const colLabel = (key) => t(LABEL_KEY[key] || key);
const headLabel = (c) => (c.key === "area" ? t("Office_AreaColUnit", colLabel("area"), areaUnitText()) : colLabel(c.key));
const ZONE_KEYS = { office_lan: "Zone_office_lan", workshop_lan: "Zone_workshop_lan", external_internet: "Zone_external_internet" };
const ERR_KEYS = ["bad_escape", "bad_operator", "invalid_date", "invalid_number", "invalid_range", "invalid_value", "missing_value", "unclosed_quote", "unknown_field", "unquoted_paren"];
const SPLIT_DIRS = ["bottom", "right", "top", "left"];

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
  const finishes = Array.isArray(item.post_process_names)
    ? item.post_process_names.filter(Boolean)
    : typeof item.post_process_names === "string" && item.post_process_names.trim()
      ? item.post_process_names.split(",").map((s) => s.trim()).filter(Boolean)
      : [];
  const mm2 = item.area_mm2 === null || item.area_mm2 === undefined ? null : Number(item.area_mm2);
  const row = {
    id: item.order_id,
    code: item.order_code || "",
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
    finishes,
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

function fmtMonthLabel(ym) {
  return t("Office_MonthYearFormat", Number(ym.slice(5, 7)), Number(ym.slice(0, 4)));
}

// Ensures the toolbar & view containers carry the exact mockup DOM IDs when app.html provides minimal shells.
function ensureDom() {
  const tb = $("tb-reports");
  if (tb && !$("repMonthlyToolbar")) {
    const bar = el("div", "rep-monthly-toolbar");
    bar.id = "repMonthlyToolbar";
    const fbox = el("div", "gh-filter-box");
    fbox.id = "repItemsFilterBox";
    fbox.dataset.popTrigger = "1";
    const scroll = el("div", "gh-filter-chips-scroll");
    scroll.id = "repItemsFilterChipsScroll";
    const chips = el("span", "pw-contents");
    chips.id = "repItemsFilterChips";
    const inp = el("input", "gh-filter-chip-input");
    inp.id = "repItemsSearch";
    inp.type = "text";
    inp.autocomplete = "off";
    inp.spellcheck = false;
    inp.placeholder = t("Office_FilterPlaceholder");
    inp.setAttribute("aria-label", t("Office_FilterPlaceholder"));
    scroll.appendChild(chips);
    scroll.appendChild(inp);
    const acts = el("div", "gh-bar-actions");
    const mkBarBtn = (id, iconName, tipKey, extraCls, hidden) => {
      const b = el("button", "gh-bar-clear-btn" + (extraCls ? " " + extraCls : "") + (hidden ? " hidden" : ""));
      b.type = "button";
      b.id = id;
      b.dataset.tip = t(tipKey);
      b.setAttribute("aria-label", t(tipKey));
      b.appendChild(ico(iconName, 13));
      return b;
    };
    acts.appendChild(mkBarBtn("repItemsClearGroup", "list-x", "Office_ClearGroup", "", true));
    acts.appendChild(mkBarBtn("repItemsClearSorts", "arrow-up-down", "Office_ClearSorts", "", true));
    acts.appendChild(mkBarBtn("repItemsSearchClear", "funnel-x", "Office_ClearFilters", "", true));
    const expBtn = mkBarBtn("repItemsFilterExpandBtn", "maximize-2", "Office_ExpandFilter", "gh-bar-expand-btn", false);
    expBtn.setAttribute("aria-expanded", "false");
    acts.appendChild(expBtn);
    fbox.appendChild(scroll);
    fbox.appendChild(acts);
    bar.appendChild(fbox);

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

    const snapPane = el("div", "pw-split-pane pw-clip-host rep-snap-pane");
    snapPane.id = "repSnapPane";
    const snapHead = el("div", "pw-panel-head rep-pane-bar");
    snapHead.appendChild(el("span", "cat-pane-title", t("Report_SnapshotsList")));
    const splitBtn = el("button", "btn-icon");
    splitBtn.type = "button";
    splitBtn.id = "repSplitDirBtn";
    splitBtn.dataset.tip = t("Rep_SplitOrientation");
    splitBtn.setAttribute("aria-label", t("Rep_SplitOrientation"));
    splitBtn.appendChild(ico("rows-2", 14));
    snapHead.appendChild(splitBtn);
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

    const spl = el("div", "pw-splitter pw-splitter-h");
    spl.id = "repSplitter";
    spl.tabIndex = 0;
    spl.setAttribute("role", "separator");
    spl.setAttribute("aria-orientation", "horizontal");

    const itemsPane = el("div", "pw-split-pane pw-clip-host rep-items-pane");
    itemsPane.id = "repItemsPane";
    const liveBanner = el("div", "rep-live-banner");
    liveBanner.id = "repLiveLabel";
    itemsPane.appendChild(liveBanner);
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
    snapIcoWrap.appendChild(ico("rotate-ccw", 15));
    const snapCnt = el("span", "ico-notif-badge badge-blue num hidden");
    snapCnt.id = "repSnapBtnCount";
    snapIcoWrap.appendChild(snapCnt);
    snapBtn.appendChild(snapIcoWrap);
    snapBtn.appendChild(el("span", "btn-txt", t("Report_SnapshotsList")));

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

    botGrp.appendChild(snapBtn);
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
  let loadError = "";
  let liveItemsRaw = [];
  let rows = [];
  let reports = [];
  let liveTotalOrders = 0;
  let liveTotalAreaMm2 = 0;
  let reconciliation = "not_finalized";
  let selectedSnapId = null;
  let selectedIds = [];
  let tokens = [];
  let filterError = false;
  let acActions = [];
  let acIdx = -1;
  let snapSort = null;
  let snapFilters = {};
  const layoutState = { snapOpen: true, splitDir: "bottom", snapSize: 184 };

  const input = $("repItemsSearch");
  const box = $("repItemsFilterBox");
  const wrap = $("repItemsTableWrap");

  // ---------- Live Items Table (read-only) ----------
  function cellText(r, key) {
    switch (key) {
      case "area": return r.area_sort === null || r.area_sort === undefined ? "" : areaNum(r.area_sort);
      case "dims": return dimsMm(r) ? dimsMm(r).map(fmtDim).join("\u00d7") + " " + units.dim : r.dims || "";
      case "qty": return r.qty === null || r.qty === undefined ? "" : String(r.qty);
      case "finishes": return (r.finishes || []).join(", ");
      case "zone": return zoneLabel(r.zone);
      default: return r[key] || "";
    }
  }
  const CELL_CLASS = {
    code: "cell-code num", customer: "cell-primary", printer: "cell-secondary", material: "cell-secondary",
    performer: "cell-secondary", assignee: "cell-secondary", area: "num cell-primary",
    doneAt: "num cell-muted", dims: "num cell-secondary", qty: "num cell-primary", zone: "cell-secondary"
  };
  const DASHED = new Set(["printer", "material", "performer", "assignee", "doneAt", "dims"]);

  function cellOf(r, c) {
    if (c.key === "finishes" && r.finishes && r.finishes.length) {
      return {
        k: "f" + r.finishes.join("\n"),
        make: (td) => {
          const chips = el("div", "finish-chips-cell");
          r.finishes.forEach((f) => chips.appendChild(el("span", "finish-chip", f)));
          td.appendChild(chips);
        }
      };
    }
    if (c.key === "finishes") return { t: "\u2014", c: "cell-muted" };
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
    filteredKeys: () => new Set(tokens.filter((tk) => tk.kind === "field").map((tk) => tk.colKey)),
    readOnlyCols: READ_ONLY,
    emptyText: () => loadError || t("Office_EmptyOrders"),
    sortValue: (r, key) => {
      if (key === "area") return r.area_sort;
      if (key === "doneAt") return r.doneAt_sort;
      if (key === "qty") return r.qty;
      if (key === "finishes") return (r.finishes || []).join(", ");
      if (key === "dims") return dimsMm(r) ? dimsMm(r)[0] * dimsMm(r)[1] : null;
      return r[key] === undefined ? null : r[key];
    },
    cell: cellOf,
    groupLabel: (r, key) => cellText(r, key) || t("Filter_BlankItem"),
    groupNode,
    onSelect: (ids, _anchor, live) => {
      selectedIds = ids;
      syncActionButtons();
      if (!live && app && app.views && app.views.inspector) app.views.inspector.showFor(ids);
    },
    onOpen: (row) => {
      if (app && app.pinInspector) app.pinInspector();
      if (app && app.views && app.views.inspector) app.views.inspector.showFor([row.id], { pinned: true });
    },
    onHeaderMenu: (col, btn) => openColumnMenu(menus, col, btn),
    onColumnFilter: (col, btn) => openColumnFilter(col, btn),
    onGroupMenu: (group, btn) => openGroupMenu(menus, group, btn),
    onSort: syncBarButtons,
    onLayout: () => saveTableLayout(),
    onBeforeChange: () => {}
  });

  const menus = {
    table, cols, wrap, label: (c) => colLabel(c.key),
    openFilter: (col, btn) => openColumnFilter(col, btn),
    saveLayout: () => saveTableLayout(),
    setVisible: (c, on) => { table.setVisible(c.key, on); setTokens(tokens); },
    resetColumns: () => {
      defaultColumns();
      table.render();
      table.autoFit();
      setTokens(tokens);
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
    saveLayoutPart("report-items", () => ({
      table_id: "report-items",
      patch: { columns: cols.map((c) => ({ key: c.key, width: c.width, visible: c.visible, frozen: c.frozen })) }
    }));
  }
  function saveReportsPaneLayout() {
    saveLayoutPart("reports-layout", () => ({
      patch: { reports_layout: { snap_open: layoutState.snapOpen, split_dir: layoutState.splitDir, snap_size: layoutState.snapSize } }
    }));
  }
  function applyLayout(data) {
    if (!data) return;
    defaultColumns();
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
    if (rl && typeof rl === "object") {
      if (typeof rl.snap_open === "boolean") layoutState.snapOpen = rl.snap_open;
      if (SPLIT_DIRS.indexOf(rl.split_dir) >= 0) layoutState.splitDir = rl.split_dir;
      if (Number.isFinite(rl.snap_size) && rl.snap_size >= 120 && rl.snap_size <= 640) layoutState.snapSize = Math.round(rl.snap_size);
    }
    syncSplitLayout();
    table.render();
    setTokens(tokens);
  }

  // ---------- GitHub Filter Bar ----------
  const allowedKeys = () => cols.map((c) => c.key);
  const visibleKeys = () => cols.filter((c) => c.visible).map((c) => c.key);
  const labels = { zone: Object.fromEntries(Object.keys(ZONE_KEYS).map((k) => [k, zoneLabel(k)])) };
  const compileOpts = () => ({
    todayIso: store.todayIso,
    actor: store.user,
    labels,
    allowedFields: allowedKeys(),
    visibleFields: visibleKeys()
  });
  let compiled = compile("", compileOpts());
  const matchAt = (i) => compiled.matches(rows[i]);

  function applyFilter(newRows) {
    if (newRows) table.setRows(rows, matchAt);
    else table.setMatch(matchAt);
    box.dataset.resultCount = String(table.view.length);
    syncActionButtons();
  }
  function setTokens(next) {
    tokens = next;
    compiled = compile(serialize(tokens), compileOpts());
    renderChips();
    applyFilter(false);
  }
  function valueCounts(colKey) {
    const counts = new Map();
    rows.forEach((r) => {
      const v = r[colKey];
      (Array.isArray(v) ? v : [v]).forEach((x) => {
        if (x !== null && x !== undefined && x !== "") counts.set(String(x), (counts.get(String(x)) || 0) + 1);
      });
    });
    return counts;
  }
  const valueLabel = (colKey, v) => (colKey === "zone" ? zoneLabel(v) : v);

  function showFilterError(code, offset) {
    filterError = true;
    box.classList.add("is-error");
    box.dataset.errorCode = code;
    box.dataset.errorOffset = String(offset);
    syncActionButtons();
    const msg = t(ERR_KEYS.indexOf(code) >= 0 ? "Office_FilterErr_" + code : "Office_FilterErr_invalid_value");
    const line = el("div", "gh-filter-err");
    line.id = "repItemsFilterError";
    line.setAttribute("role", "alert");
    line.appendChild(ico("ban", 13));
    line.appendChild(el("span", null, t("Office_FilterErrAt", msg, offset + 1)));
    openPopover(box, line, { minWidth: box.offsetWidth, markAnchor: false });
  }
  function clearFilterError() {
    filterError = false;
    box.classList.remove("is-error");
    delete box.dataset.errorCode;
    delete box.dataset.errorOffset;
    syncActionButtons();
  }
  function commitInput() {
    const typed = input.value.trim();
    if (!typed) { closePopover(); return; }
    const head = serialize(tokens);
    const res = compile(head ? head + " " + typed : typed, compileOpts());
    if (!res.ok) {
      const base = head ? head.length + 1 : 0;
      const lead = input.value.length - input.value.trimStart().length;
      showFilterError(res.code, Math.max(0, res.offset - base + lead));
      return;
    }
    clearFilterError();
    input.value = "";
    closePopover();
    setTokens(res.tokens);
  }
  function removeToken(idx) {
    const next = tokens.slice();
    next.splice(idx, 1);
    const clean = next.filter((tk, i, arr) => tk.kind !== "op" || (i > 0 && i < arr.length - 1 && arr[i - 1].kind !== "op"));
    setTokens(clean);
  }
  function syncBarButtons() {
    if ($("repItemsClearSorts")) $("repItemsClearSorts").classList.toggle("hidden", !table.sorts.length);
    if ($("repItemsClearGroup")) $("repItemsClearGroup").classList.toggle("hidden", !table.groupBy);
  }
  function renderChips() {
    const host = clear($("repItemsFilterChips"));
    tokens.forEach((tk, idx) => {
      if (tk.kind === "op") {
        const b = el("button", "gh-fchip-op", tk.op);
        b.type = "button";
        b.dataset.tip = t("Office_ToggleAndOr");
        b.addEventListener("click", (e) => {
          e.stopPropagation();
          const next = tokens.slice();
          next[idx] = Object.assign({}, tk, { op: tk.op === "AND" ? "OR" : "AND" });
          setTokens(next);
        });
        host.appendChild(b);
        return;
      }
      const chip = el("span", tk.kind === "plain" ? "gh-fchip-text" : "gh-fchip");
      chip.dataset.chipIdx = String(idx);
      if (tk.kind === "plain") chip.appendChild(el("span", null, "\"" + tk.value + "\""));
      else {
        if (tk.mod) chip.appendChild(el("span", "gh-fchip-mod mod-" + tk.mod, t(tk.mod === "neg" ? "Office_Exclude" : tk.mod === "no" ? "Office_NoData" : "Office_HasData")));
        const colEl = el("span", "gh-fchip-col");
        colEl.appendChild(ico("f-" + tk.colKey, 11));
        colEl.appendChild(el("span", null, colLabel(tk.colKey)));
        chip.appendChild(colEl);
        const op = tk.values.length && tk.values[0].op && tk.values[0].op !== "=" && tk.values[0].op !== ".." ? tk.values[0].op : "";
        if (op) chip.appendChild(el("span", "gh-fchip-expr", op));
        if (tk.values.length) {
          const vals = el("span", "gh-fchip-vals");
          tk.values.forEach((v, i) => {
            if (i) vals.appendChild(el("span", "gh-fchip-sep", ","));
            const text = serialize([{ kind: "field", mod: "", fieldToken: "", valueType: tk.valueType, values: [v] }]).slice(1);
            const shown = op && text.indexOf(op) === 0 ? text.slice(op.length) : text;
            vals.appendChild(el("span", /^@/.test(shown) ? "gh-fchip-const" : null, v.mode === "exact" ? valueLabel(tk.colKey, v.value) : shown));
          });
          chip.appendChild(vals);
        }
      }
      const x = el("button", "gh-fchip-x");
      x.type = "button";
      x.dataset.tip = t("Office_RemoveCondition");
      x.setAttribute("aria-label", t("Office_RemoveCondition"));
      x.appendChild(ico("x", 11, 2));
      x.addEventListener("click", (e) => { e.stopPropagation(); removeToken(idx); });
      chip.appendChild(x);
      let clickTimer = 0;
      if (tk.kind === "field") {
        chip.dataset.tip = t("Office_ChipTip");
        chip.addEventListener("click", (e) => {
          e.stopPropagation();
          clearTimeout(clickTimer);
          if (e.detail < 2) clickTimer = setTimeout(() => editFilter(tk.colKey, idx, chip, input), 190);
        });
      }
      chip.addEventListener("dblclick", (e) => {
        e.stopPropagation();
        clearTimeout(clickTimer);
        input.value = serialize([tk]) + (input.value ? " " + input.value : "");
        removeToken(idx);
        input.focus();
      });
      host.appendChild(chip);
    });
    input.placeholder = t(tokens.length ? "Office_FilterAddPlaceholder" : "Office_FilterPlaceholder");
    if ($("repItemsSearchClear")) $("repItemsSearchClear").classList.toggle("hidden", !tokens.length && !input.value);
    syncBarButtons();
  }

  const allowedFields = () => {
    const vis = new Set(visibleKeys());
    return ORDER_FILTER_FIELDS.filter((f) => vis.has(f.colKey) && (!f.managerOnly || isManager()));
  };
  function acRow(iconNode, label, syntax, act, trailing) {
    const b = el("button", "gh-ac-row");
    b.type = "button";
    b.dataset.acI = String(acActions.length);
    acActions.push(act);
    const left = el("span", "gh-ac-left");
    if (iconNode) left.appendChild(iconNode);
    left.appendChild(el("span", null, label));
    b.appendChild(left);
    if (syntax) b.appendChild(el("span", "ce-mode-var", syntax));
    if (trailing !== undefined) b.appendChild(el("span", "num pop-item-count", String(trailing)));
    b.addEventListener("mousedown", (e) => e.preventDefault());
    b.addEventListener("click", (e) => { e.stopPropagation(); act(); });
    return b;
  }
  function openSuggestions() {
    const raw = input.value;
    const caret = input.selectionStart === null ? raw.length : input.selectionStart;
    const before = raw.slice(0, caret);
    let start = 0;
    let q = false;
    for (let i = 0; i < before.length; i++) {
      if (before[i] === "\"") q = !q;
      else if (!q && /\s/.test(before[i])) start = i + 1;
    }
    const cur = before.slice(start);
    const prefix = raw.slice(0, start);
    const suffix = raw.slice(caret);
    const replace = (text) => {
      input.value = prefix + text + suffix;
      const pos = start + text.length;
      input.setSelectionRange(pos, pos);
      input.focus();
      openSuggestions();
    };
    const fields = allowedFields();
    acActions = [];
    acIdx = -1;
    const nodes = [];
    const mSpec = cur.match(/^(no|has):(\S*)$/i);
    const mVal = cur.match(/^(-?)([a-z0-9_]+):((?:(?:"[^"]*"|[^\s,]+)\s*,\s*)*)("[^"]*|[^\s",]*)$/i);
    if (mSpec) {
      const mod = mSpec[1].toLowerCase();
      const p = norm(mSpec[2]);
      nodes.push(popTitle(t(mod === "no" ? "Office_NoData" : "Office_HasData")));
      const list = el("div", "gh-ac-scroll pw-ac-260");
      fields.filter((f) => !p || norm(colLabel(f.colKey)).includes(p) || f.token.includes(p))
        .forEach((f) => list.appendChild(acRow(ico("f-" + f.colKey, 15), colLabel(f.colKey), mod + ":" + f.token, () => replace(mod + ":" + f.token + " "))));
      nodes.push(list);
    } else if (mVal && fields.some((f) => f.token === mVal[2].toLowerCase())) {
      const neg = mVal[1] === "-";
      const f = fields.find((x) => x.token === mVal[2].toLowerCase());
      const prevRaw = mVal[3] || "";
      const partial = norm((mVal[4] || "").replace(/^"/, ""));
      const prev = new Set(prevRaw.split(",").map((x) => norm(x.replace(/"/g, "").trim())).filter(Boolean));
      const quote = (v) => (/[\s,"]/.test(v) ? "\"" + v.replace(/"/g, "\\\"") + "\"" : v);
      const pick = (v, space) => replace((neg ? "-" : "") + f.token + ":" + prevRaw + quote(v) + (space === false ? "" : " "));
      const presets = [];
      if (f.meRoles && store.user && f.meRoles.indexOf(store.user.role) >= 0) presets.push([ico("user-check", 15), t("Office_Me", store.user.display_name || store.user.username), "@me", () => pick("@me")]);
      if (f.valueType === "date") {
        presets.push([ico("calendar", 15), t("Office_TodayWithDate", fmtDate(store.todayIso)), "@today", () => pick("@today")]);
        presets.push([ico("calendar", 15), t("Office_Scope_Week"), "@week", () => pick("@week")]);
        presets.push([ico("move-horizontal", 15), t("FilterOp_Last7Days"), ">=@today-7", () => pick(">=@today-7")]);
      } else if (f.valueType === "number") {
        [[">5", "hash"], [">=10", "hash"], ["<10", "hash"], ["5..20", "move-horizontal"]]
          .forEach(([sym, ic]) => presets.push([ico(ic, 15), sym, sym, () => pick(sym)]));
      } else if (f.valueType === "text") {
        presets.push([ico("text", 15), t("Office_Wildcard"), "*", () => pick("*", false)]);
      }
      if (!prev.size) {
        presets.push([ico("circle-slash", 15), t("Office_NoData"), "no:" + f.token, () => replace("no:" + f.token + " ")]);
        presets.push([ico("type", 15), t("Office_HasData"), "has:" + f.token, () => replace("has:" + f.token + " ")]);
      }
      const counts = f.showValueList ? valueCounts(f.colKey) : new Map();
      const vals = Array.from(counts.keys())
        .filter((v) => !prev.has(norm(v)) && (!partial || norm(v).includes(partial) || norm(valueLabel(f.colKey, v)).includes(partial)))
        .sort((a, b) => String(valueLabel(f.colKey, a)).localeCompare(String(valueLabel(f.colKey, b)), "vi"));
      const shownPresets = presets.filter((p) => !partial || norm(p[1]).includes(partial) || String(p[2]).toLowerCase().includes(partial));
      nodes.push(popTitle((neg ? t("Office_Exclude") + " \u00b7 " : "") + colLabel(f.colKey)));
      const valRows = vals.map((v) => acRow(ico("f-" + f.colKey, 15), valueLabel(f.colKey, v), null, () => pick(v), counts.get(v)));
      const presetRows = shownPresets.map((p) => acRow(p[0], p[1], p[2], p[3]));
      if (presetRows.length && valRows.length) {
        const pinned = el("div", "gh-ac-pinned");
        presetRows.forEach((n) => pinned.appendChild(n));
        nodes.push(pinned, popSep());
      }
      const listRows = presetRows.length && valRows.length ? valRows : presetRows.concat(valRows);
      if (listRows.length) {
        const sc = el("div", "gh-ac-scroll " + (presetRows.length && valRows.length ? "pw-ac-180" : "pw-ac-240"));
        listRows.forEach((n) => sc.appendChild(n));
        nodes.push(sc);
      } else nodes.push(el("div", "pw-ac-hint", t("Office_EnterToFilter", mVal[4] || "")));
    } else {
      const m = cur.match(/^(-?)([^\s:]*)$/);
      const neg = Boolean(m && m[1]);
      const p = norm(m ? m[2] : "");
      const prevWord = prefix.trim().split(/\s+/).pop().toUpperCase();
      const hasPrev = (tokens.length && tokens[tokens.length - 1].kind !== "op" && !prefix.trim()) || (prefix.trim() && prevWord !== "AND" && prevWord !== "OR");
      if (!neg && !p) {
        const ops = el("div", "gh-ac-pinned");
        if (hasPrev) {
          ops.appendChild(acRow(ico("circle-plus", 15), t("Office_OpAnd"), "AND", () => replace("AND ")));
          ops.appendChild(acRow(ico("circle-slash", 15), t("Office_OpOr"), "OR", () => replace("OR ")));
        }
        ops.appendChild(acRow(ico("circle-minus", 15), t("Office_Exclude"), "-", () => replace("-")));
        ops.appendChild(acRow(ico("ban", 15), t("Office_NoData"), "no:", () => replace("no:")));
        ops.appendChild(acRow(ico("type", 15), t("Office_HasData"), "has:", () => replace("has:")));
        nodes.push(ops, popSep());
      }
      const sc = el("div", "gh-ac-scroll pw-ac-240");
      fields.filter((f) => !p || norm(colLabel(f.colKey)).includes(p) || f.token.includes(p))
        .forEach((f) => sc.appendChild(acRow(ico("f-" + f.colKey, 15), colLabel(f.colKey), (neg ? "-" : "") + f.token + ":", () => replace((neg ? "-" : "") + f.token + ":"))));
      if (sc.childNodes.length) nodes.push(sc);
      else if (cur) nodes.push(el("div", "pw-ac-hint", t("Office_EnterToFilter", cur)));
    }
    openPopover(box, nodes, {
      markAnchor: false,
      place: (pop) => {
        const r = box.getBoundingClientRect();
        pop.style.setProperty("min-width", "296px");
        pop.style.setProperty("left", Math.max(8, Math.min(r.left, window.innerWidth - pop.offsetWidth - 8)) + "px");
        pop.style.setProperty("top", r.bottom + 4 + "px");
      }
    });
    $("sharedPopover").dataset.popKind = "rep-filter-ac";
  }
  const acOpen = () => popoverOpen() && $("sharedPopover").dataset.popKind === "rep-filter-ac";
  function setAcFocus(i) {
    const rowsEls = $("sharedPopover").querySelectorAll(".gh-ac-row");
    if (!rowsEls.length) return;
    acIdx = (i + rowsEls.length) % rowsEls.length;
    rowsEls.forEach((n, k) => n.classList.toggle("is-focus", k === acIdx));
    rowsEls[acIdx].scrollIntoView({ block: "nearest" });
  }
  function openColumnFilter(col, anchor) {
    const at = tokens.findIndex((tk) => tk.kind === "field" && tk.colKey === col.key);
    editFilter(col.key, at, anchor, wrap);
  }
  function editFilter(colKey, at, anchor, returnTo) {
    const field = ORDER_FILTER_FIELDS.find((x) => x.colKey === colKey);
    if (!field) return;
    openFilterEditor(anchor, {
      field, returnTo,
      label: colLabel(colKey),
      token: at >= 0 ? tokens[at] : null,
      values: Array.from(field.showValueList ? valueCounts(colKey) : [], ([value, count]) => ({ value, count, label: valueLabel(colKey, value) }))
        .sort((a, b) => a.label.localeCompare(b.label, "vi")),
      compileOpts: compileOpts(),
      onApply: (tk) => setTokens(at >= 0 ? tokens.map((x, i) => (i === at ? tk : x)) : tokens.length ? tokens.concat([{ kind: "op", op: "AND" }, tk]) : [tk]),
      onRemove: () => removeToken(at)
    });
  }

  input.addEventListener("focus", () => { if (!popoverOpen()) openSuggestions(); });
  input.addEventListener("input", () => {
    clearFilterError();
    if ($("repItemsSearchClear")) $("repItemsSearchClear").classList.toggle("hidden", !tokens.length && !input.value);
    openSuggestions();
  });
  input.addEventListener("keydown", (e) => {
    if (e.key === "ArrowDown" || e.key === "ArrowUp") {
      e.preventDefault();
      if (!acOpen()) openSuggestions();
      setAcFocus(acIdx + (e.key === "ArrowDown" ? 1 : -1));
    } else if (e.key === "Enter" || e.key === "Tab") {
      if (acOpen() && acIdx >= 0) {
        e.preventDefault();
        const rowEl = $("sharedPopover").querySelectorAll(".gh-ac-row")[acIdx];
        acActions[Number(rowEl.dataset.acI)]();
      } else if (e.key === "Enter") {
        e.preventDefault();
        commitInput();
      }
    } else if (e.key === "Escape") {
      e.preventDefault();
      e.stopPropagation();
      input.value = "";
      clearFilterError();
      closePopover();
      if ($("repItemsSearchClear")) $("repItemsSearchClear").classList.toggle("hidden", !tokens.length);
      wrap.focus({ preventScroll: true });
    } else if (e.key === "Backspace" && !input.value && tokens.length) {
      e.preventDefault();
      removeToken(tokens.length - 1);
    }
  });
  box.addEventListener("mousedown", (e) => {
    if (e.target === input || e.target.closest(".gh-bar-actions") || e.target.closest(".gh-fchip-x, .gh-fchip-op, .gh-fchip")) return;
    e.preventDefault();
    input.focus();
    openSuggestions();
  });
  if ($("repItemsSearchClear")) $("repItemsSearchClear").addEventListener("click", (e) => { e.stopPropagation(); input.value = ""; clearFilterError(); closePopover(); setTokens([]); });
  if ($("repItemsClearSorts")) $("repItemsClearSorts").addEventListener("click", (e) => { e.stopPropagation(); table.clearSorts(); });
  if ($("repItemsClearGroup")) $("repItemsClearGroup").addEventListener("click", (e) => { e.stopPropagation(); table.setGroup(null); });
  if ($("repItemsFilterExpandBtn")) {
    $("repItemsFilterExpandBtn").addEventListener("click", (e) => {
      e.stopPropagation();
      const on = !box.classList.contains("is-expanded");
      box.classList.toggle("is-expanded", on);
      e.currentTarget.classList.toggle("active", on);
      e.currentTarget.setAttribute("aria-expanded", String(on));
    });
  }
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
    const recText = recState === "not_finalized" ? t("Rep_NoSnapshotReconcile")
      : recState === "has_divergence" ? t("Kpi_HasDivergence")
        : t("Kpi_SyncedOk");
    const recCls = recState === "not_finalized" ? "kpi-val is-muted"
      : recState === "has_divergence" ? "kpi-val is-warn"
        : "kpi-val is-ok";
    const cards = [
      ["kpiOrders", t("Kpi_DoneOrders"), String(liveTotalOrders), "kpi-val num"],
      ["kpiArea", t("Office_TotalArea"), fmtAreaUnit(liveTotalAreaMm2), "kpi-val num"],
      ["kpiLatest", t("Kpi_LatestReport"), latest ? t("Rep_RevFormat", latest.revision_no) : t("Kpi_NoSnapshot"), "kpi-val" + (latest ? " num" : " is-muted")],
      ["kpiReconcile", t("Kpi_Reconciliation"), recText, recCls]
    ];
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
      card.appendChild(el("div", "rep-chart-empty", t("Report_ChartEmpty")));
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
    const strip = $("repChartsStrip");
    if (!strip) return;
    clear(strip);
    const opStats = buildAreaStats(liveItemsRaw, (i) => i.performer_display_name);
    const prStats = buildAreaStats(liveItemsRaw, (i) => i.printer_name);
    renderChartCard(strip, "Report_ChartByOperator", opStats, false, "operator");
    renderChartCard(strip, "Report_ChartByPrinter", prStats, true, "printer");
  }

  // ---------- Snapshots Table & Split ----------
  function snapCols() {
    const list = [
      { key: "rev", label: t("Report_Revision"), width: 118 },
      { key: "createdAt", label: t("Report_CreatedAt"), width: 155 },
      { key: "by", label: t("Report_CreatedBy"), width: 150 },
      { key: "orders", label: t("Col_OrderCount"), width: 86, right: true },
      { key: "area", label: t("Rep_TotalAreaCol", areaUnitText()), width: 120, right: true },
      { key: "div", label: t("Kpi_Reconciliation"), width: 140 }
    ];
    if (isManager()) list.push({ key: "zone", label: t("Col_FinalizeNetworkZone"), width: 132 });
    return list;
  }
  function snapValue(r, key) {
    if (key === "rev") return t("Rep_RevFormat", r.revision_no);
    if (key === "createdAt") return fmtDateTime(r.created_at);
    if (key === "by") return r.created_by_display_name || r.created_by_username || "";
    if (key === "orders") return String(r.total_orders);
    if (key === "area") return areaNum(r.total_area_mm2);
    if (key === "zone") return zoneLabel(r.network_zone);
    return r.has_post_finalize_changes ? t("Kpi_HasDivergence") : t("Kpi_SyncedOk");
  }
  function openSnapColFilter(btn, col) {
    const vals = Array.from(new Set(reports.map((r) => snapValue(r, col.key)))).sort((a, b) => a.localeCompare(b, "vi"));
    const cur = snapFilters[col.key] || null;
    const nodes = [
      popTitle(col.label),
      popItem(t("Office_SortAsc"), { active: snapSort && snapSort.key === col.key && snapSort.dir === "asc", onClick: () => { snapSort = { key: col.key, dir: "asc" }; closePopover(); renderSnapshots(); } }),
      popItem(t("Office_SortDesc"), { active: snapSort && snapSort.key === col.key && snapSort.dir === "desc", onClick: () => { snapSort = { key: col.key, dir: "desc" }; closePopover(); renderSnapshots(); } }),
      popSep()
    ];
    vals.forEach((v) => {
      nodes.push(popItem(v || t("Filter_BlankItem"), {
        active: cur === v,
        onClick: () => {
          if (cur === v) delete snapFilters[col.key];
          else snapFilters[col.key] = v;
          closePopover();
          renderSnapshots();
        }
      }));
    });
    if (cur !== null || (snapSort && snapSort.key === col.key)) {
      nodes.push(popSep(), popItem(t("Filter_Clear"), {
        onClick: () => {
          delete snapFilters[col.key];
          if (snapSort && snapSort.key === col.key) snapSort = null;
          closePopover();
          renderSnapshots();
        }
      }));
    }
    openPopover(btn, nodes, { minWidth: 200, focus: true });
  }

  function renderSnapshots() {
    const sCols = snapCols();
    const thead = clear($("repSnapThead"));
    const trHead = el("tr");
    sCols.forEach((c) => {
      const th = el("th", c.right ? "align-right" : "");
      th.style.setProperty("width", c.width + "px");
      const inner = el("div", "th-inner");
      inner.appendChild(el("span", "th-label", c.label));
      const fb = el("button", "col-filter-btn" + (snapFilters[c.key] || (snapSort && snapSort.key === c.key) ? " active" : ""));
      fb.type = "button";
      fb.dataset.popTrigger = "1";
      fb.setAttribute("aria-label", t("Filter_ColumnTitle", c.label));
      fb.appendChild(ico("funnel", 12));
      fb.addEventListener("click", (e) => { e.stopPropagation(); openSnapColFilter(fb, c); });
      inner.appendChild(fb);
      th.appendChild(inner);
      trHead.appendChild(th);
    });
    trHead.appendChild(el("th", "gh-fill-col"));
    thead.appendChild(trHead);

    let list = reports.filter((r) => Object.keys(snapFilters).every((k) => snapValue(r, k) === snapFilters[k]));
    if (snapSort) {
      const dir = snapSort.dir === "asc" ? 1 : -1;
      list = list.slice().sort((a, b) => {
        if (snapSort.key === "rev") return (Number(a.revision_no) - Number(b.revision_no)) * dir;
        if (snapSort.key === "createdAt") return (Number(a.created_at) - Number(b.created_at)) * dir;
        if (snapSort.key === "orders") return (Number(a.total_orders) - Number(b.total_orders)) * dir;
        if (snapSort.key === "area") return (Number(a.total_area_mm2) - Number(b.total_area_mm2)) * dir;
        return snapValue(a, snapSort.key).localeCompare(snapValue(b, snapSort.key), "vi") * dir;
      });
    }

    const tbody = clear($("repSnapTbody"));
    if (!list.length) {
      const tr = el("tr", "pw-empty-row");
      const td = el("td", "pw-empty-cell", t("Rep_SnapEmpty"));
      td.colSpan = sCols.length + 1;
      tr.appendChild(td);
      tbody.appendChild(tr);
    } else {
      list.forEach((r) => {
        const isSel = selectedSnapId === r.id;
        const tr = el("tr", isSel ? "selected" : "");
        tr.dataset.snapId = String(r.id);
        tr.tabIndex = 0;
        tr.setAttribute("aria-selected", String(isSel));
        sCols.forEach((c) => {
          const td = el("td", c.right ? "align-right num" : "");
          if (c.key === "rev") {
            td.className = "cell-primary num";
            td.textContent = snapValue(r, c.key);
          } else if (c.key === "createdAt") {
            td.className = "num cell-secondary";
            td.textContent = snapValue(r, c.key);
          } else if (c.key === "div") {
            const b = el("span", "badge " + (r.has_post_finalize_changes ? "badge-sync" : "badge-done"));
            b.appendChild(el("span", "badge-dot"));
            b.appendChild(el("span", null, snapValue(r, c.key)));
            td.appendChild(b);
          } else {
            td.textContent = snapValue(r, c.key);
          }
          tr.appendChild(td);
        });
        tr.appendChild(el("td", "gh-fill-spacer"));
        const choose = () => {
          selectedSnapId = selectedSnapId === r.id ? null : r.id;
          renderSnapshots();
          renderLiveBanners();
          syncActionButtons();
        };
        tr.addEventListener("click", choose);
        tr.addEventListener("keydown", (e) => {
          if (e.key === "Enter" || e.key === " ") { e.preventDefault(); choose(); }
        });
        tbody.appendChild(tr);
      });
    }

    const cnt = $("repSnapBtnCount");
    if (cnt) {
      cnt.textContent = String(reports.length);
      cnt.classList.toggle("hidden", reports.length <= 0);
    }
    renderLiveBanners();
  }

  function selectedSnapshot() {
    if (selectedSnapId !== null) {
      const hit = reports.find((r) => r.id === selectedSnapId);
      if (hit) return hit;
    }
    return null;
  }

  // Always labels the live table as live current-month data (never renamed to an older snapshot).
  function renderLiveBanners() {
    const liveLbl = $("repLiveLabel");
    if (liveLbl) liveLbl.textContent = t("Rep_LiveTableLabel", fmtMonthLabel(shownMonth));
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
    const horiz = layoutState.splitDir === "left" || layoutState.splitDir === "right";
    const rev = layoutState.splitDir === "bottom" || layoutState.splitDir === "right";
    split.classList.toggle("is-horizontal", horiz);
    split.classList.toggle("is-reversed", rev);
    split.dataset.splitDir = layoutState.splitDir;
    spl.classList.toggle("pw-splitter-v", horiz);
    spl.classList.toggle("pw-splitter-h", !horiz);
    spl.setAttribute("aria-orientation", horiz ? "vertical" : "horizontal");
    pane.classList.toggle("pw-pane-hidden", !layoutState.snapOpen);
    spl.classList.toggle("pw-pane-hidden", !layoutState.snapOpen);
    pane.style.setProperty("flex", "0 0 " + layoutState.snapSize + "px");
    if (btn) {
      btn.classList.toggle("active", layoutState.snapOpen);
      btn.setAttribute("aria-pressed", String(layoutState.snapOpen));
      btn.dataset.tip = t(layoutState.snapOpen ? "Rep_SnapHideTip" : "Rep_SnapShowTip");
    }
  }

  function initSplitControls() {
    if ($("toggleRepSnapBtn")) {
      $("toggleRepSnapBtn").addEventListener("click", () => {
        layoutState.snapOpen = !layoutState.snapOpen;
        syncSplitLayout();
        saveReportsPaneLayout();
      });
    }
    if ($("repSplitDirBtn")) {
      $("repSplitDirBtn").addEventListener("click", () => {
        const next = SPLIT_DIRS[(SPLIT_DIRS.indexOf(layoutState.splitDir) + 1) % SPLIT_DIRS.length];
        layoutState.splitDir = next;
        syncSplitLayout();
        saveReportsPaneLayout();
      });
    }
    const spl = $("repSplitter");
    if (!spl) return;
    const applySize = (v) => {
      layoutState.snapSize = Math.max(120, Math.min(540, Math.round(v)));
      syncSplitLayout();
      saveReportsPaneLayout();
    };
    spl.addEventListener("keydown", (e) => {
      const horiz = layoutState.splitDir === "left" || layoutState.splitDir === "right";
      const rev = layoutState.splitDir === "bottom" || layoutState.splitDir === "right";
      const sign = rev ? -1 : 1;
      const step = (e.shiftKey ? 32 : 8) * sign;
      if (e.key === (horiz ? "ArrowRight" : "ArrowDown")) applySize(layoutState.snapSize + step);
      else if (e.key === (horiz ? "ArrowLeft" : "ArrowUp")) applySize(layoutState.snapSize - step);
      else if (e.key === "Home") applySize(120);
      else if (e.key === "End") applySize(540);
      else return;
      e.preventDefault();
    });
    spl.addEventListener("mousedown", (e) => {
      if (e.button !== 0) return;
      e.preventDefault();
      const horiz = layoutState.splitDir === "left" || layoutState.splitDir === "right";
      const rev = layoutState.splitDir === "bottom" || layoutState.splitDir === "right";
      const sign = rev ? -1 : 1;
      const start = horiz ? e.clientX : e.clientY;
      const base = layoutState.snapSize;
      spl.classList.add("dragging");
      const move = (ev) => applySize(base + sign * ((horiz ? ev.clientX : ev.clientY) - start));
      const up = () => {
        spl.classList.remove("dragging");
        document.removeEventListener("mousemove", move);
        document.removeEventListener("mouseup", up);
      };
      document.addEventListener("mousemove", move);
      document.addEventListener("mouseup", up);
    });
  }

  // ---------- Actions: Finalize & Export ----------
  function syncActionButtons() {
    const expBadge = $("repExportBadge");
    if (expBadge) {
      expBadge.textContent = String(selectedIds.length);
      expBadge.classList.toggle("hidden", selectedIds.length <= 0);
    }
    const canLive = Boolean(loadId) && !loading && table.view.length > 0 && !filterError;
    const snapTarget = selectedSnapshot() || (reports.length ? reports[0] : null);
    if ($("repExportBtn")) $("repExportBtn").disabled = !canLive && !snapTarget;
    if ($("repFinalizeBtn")) $("repFinalizeBtn").disabled = loading || !loadId;
  }

  async function exportLive(format) {
    if (!loadId || !table.view.length || filterError) {
      showToast(t("Office_ExportEmpty"));
      return;
    }
    const orderIds = table.view.map((r) => r.id);
    const selSet = new Set(selectedIds);
    const selInOrder = orderIds.filter((id) => selSet.has(id));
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
      const canLive = Boolean(loadId) && !loading && table.view.length > 0 && !filterError;
      const snap = selectedSnapshot() || (reports.length ? reports[0] : null);
      const xlsxItem = popItem(t("Rep_ExportLiveXlsx"), { onClick: () => { closePopover(); exportLive("xlsx"); } });
      const csvItem = popItem(t("Rep_ExportLiveCsv"), { onClick: () => { closePopover(); exportLive("csv"); } });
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
      const ok = await requestConfirm({ message: t("Report_FinalizeConfirm", fmtMonthLabel(targetYm)), danger: false });
      if (!ok) return;
      loadId = null;
      syncActionButtons();
      const res = await call("POST", EP.finalize(targetYm));
      if (res.status === 0) {
        setNotice("reports-finalize", {
          tab: "reports", danger: true, text: t("Rep_FinalizeUnknown"),
          actions: [[t("Office_Reload"), () => { setNotice("reports-finalize", null); reload(); }]]
        });
        reload();
        return;
      }
      if (!res.ok) {
        showToast(errorText(res));
        reload();
        return;
      }
      setNotice("reports-finalize", null);
      const rev = res.data && res.data.report ? res.data.report.revision_no : "";
      showToast(t("Rep_FinalizeDone", fmtMonthLabel(targetYm), rev));
      reload();
    });
  }

  // ---------- Month Navigation & Load ----------
  function setMonthLabel(ym) {
    if ($("repMonthLabel")) $("repMonthLabel").textContent = fmtMonthLabel(ym);
  }
  function switchMonth(nextYm) {
    yearMonth = nextYm;
    setMonthLabel(yearMonth);
    selectedSnapId = null;
    reload();
  }
  if ($("repPrevBtn")) $("repPrevBtn").addEventListener("click", () => switchMonth(shiftYm(yearMonth, -1)));
  if ($("repNextBtn")) $("repNextBtn").addEventListener("click", () => switchMonth(shiftYm(yearMonth, 1)));
  if ($("repMonthBtn")) {
    $("repMonthBtn").addEventListener("click", (e) => {
      e.stopPropagation();
      openCalendar(e.currentTarget, yearMonth, (ym) => { if (ym) switchMonth(ym); }, { todayIso: store.todayIso, mode: "month", focus: true });
    });
  }

  async function reload() {
    const wantYm = yearMonth;
    const gen = ++loadGen;
    loading = true;
    loadId = null;
    delete wrap.dataset.loadedMonth;
    syncActionButtons();

    let res = await call("GET", EP.monthly(wantYm));
    if (gen === loadGen && res.status === 409 && res.data.error_code === "stale_view") {
      res = await call("GET", EP.monthly(wantYm));
    }
    if (gen !== loadGen) return; // superseded by a newer month switch
    loading = false;

    if (!res.ok) {
      loadError = errorText(res);
      if (res.status === 403) {
        liveItemsRaw = [];
        rows = [];
        reports = [];
        liveTotalOrders = 0;
        liveTotalAreaMm2 = 0;
        reconciliation = "not_finalized";
        selectedSnapId = null;
        renderAll();
      }
      setNotice("reports-load", {
        tab: "reports", danger: true, text: t("Rep_LoadFailed", fmtMonthLabel(wantYm)), detail: loadError,
        actions: [[t("Update_Retry"), reload]]
      });
      syncActionButtons();
      return;
    }

    setNotice("reports-load", null);
    loadError = "";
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
    if (selectedSnapId !== null && !reports.some((r) => r.id === selectedSnapId)) selectedSnapId = null;
    wrap.dataset.loadedMonth = shownMonth;
    renderAll();
  }

  function renderAll() {
    renderKpis();
    renderCharts();
    renderSnapshots();
    applyFilter(true);
    syncActionButtons();
  }

  const inspBtn = $("tb-reports") && $("tb-reports").querySelector("[data-inspector-toggle]");
  if (inspBtn && app && app.layout && app.syncDocks) {
    inspBtn.addEventListener("click", () => {
      app.layout.inspectorDocked = !app.layout.inspectorDocked;
      app.layout.inspectorFloatOpen = false;
      app.syncDocks();
    });
  }
  store.on("units", () => {
    renderKpis();
    renderCharts();
    renderSnapshots();
    table.render();
  });
  store.on("layout", applyLayout);
  store.on("local.refresh", (d) => { if (d && d.scope === "reports" && wrap.dataset.loadedMonth) reload(); });
  store.on("reconnected", () => { if (wrap.dataset.loadedMonth) reload(); });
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
  renderChips();
  if (app && app.savedLayout) applyLayout(app.savedLayout);

  return {
    render: () => {
      syncSplitLayout();
      table.render();
      if (!wrap.dataset.loadedMonth && !loading) reload();
    },
    reload,
    applyLayout,
    setMonth: switchMonth,
    table
  };
}
