// Archives (ZIP) view (Lat 3a, spec items 14-15): capability-gated via GET /local/api/archives/capabilities.
// Production & plain --qa show a clean waiting state; --qa --mock loads GET /local/api/archives/mock with
// isolated per-archive tabs (separate rows, gh-filter-engine state, selection, and read-only detail/events).
import { $, t, el, ico, clear, call, errorText, store, badge, fmtDateTime, areaNum, fmtAreaUnit, fmtDim, dimsMm, units, areaUnitText, STATUS_META, nasLabel, zoneLabel } from "../core/store.js";
import { createTable } from "../core/table-controller.js";
import { createSimpleTable } from "../core/simple-table.js";
import { glyph } from "../core/popover-menu.js";
import { openPopover, closePopover, popItem, popSep, showToast, requestConfirm } from "../core/confirm-modal.js";
import { openCalendar } from "../core/pw-calendar-widget.js";
import { setNotice } from "../core/notice-bar.js";
import { saveLayout as saveLayoutPart } from "../core/ui-layout.js";
import { createFilterBar, filterBarNode } from "./filter-bar.js";
import { openColumnMenu, openGroupMenu, openColumnPicker } from "./orders-menus.js";
import { fmtMonth } from "./reports-view.js";

const EP = {
  capabilities: "/local/api/archives/capabilities",
  mock: "/local/api/archives/mock"
};

// 20-column schema matching Orders, with seenAt hidden by default (spec section 7) and zone manager-only.
const ARCH_ORDER_COLS = [
  ["code", "Col_Code", 146, true, true], ["version", "Col_FileVersion", 108, true], ["customer", "Col_Customer", 164, true],
  ["status", "Col_Status", 122, true], ["printer", "Col_Printer", 128, true], ["material", "Col_Material", 154, true],
  ["performer", "Col_Performer", 118, true], ["area", "Kpi_TotalAreaShort", 140, true, false, true], ["due", "Office_Col_Due", 128, true],
  ["seenAt", "Office_Col_SeenAt", 144, false], ["zone", "Col_LastNetworkZone", 148, true], ["received", "Col_ReceivedDate", 102, false],
  ["doneAt", "Col_DoneAt", 152, false], ["dims", "Col_Dimensions", 128, false], ["qty", "Detail_Quantity", 86, false, false, true],
  ["finishes", "Col_PostProcesses", 156, false], ["assignee", "Kanban_Assignee", 118, false], ["ds923", "Office_Col_Ds923", 118, false],
  ["ds918", "Office_Col_Ds918", 128, false], ["note", "Detail_Notes", 180, false]
];
const READ_ONLY = new Set(ARCH_ORDER_COLS.map((c) => c[0]));
const LABEL_KEY = Object.fromEntries(ARCH_ORDER_COLS.map((c) => [c[0], c[1]]));
const colLabel = (key) => t(LABEL_KEY[key] || key);
const headLabel = (c) => (c.key === "area" ? t("Office_AreaColUnit", colLabel("area"), areaUnitText()) : colLabel(c.key));
const shiftMonth = (ym, by) => new Date(Date.UTC(+ym.slice(0, 4), +ym.slice(5) - 1 + by, 1)).toISOString().slice(0, 7);
const monthsIn = (from, to) => (+to.slice(0, 4) - +from.slice(0, 4)) * 12 + (+to.slice(5) - +from.slice(5)) + 1;
const rangeText = (from, to) => (from === to ? fmtMonth(from) : fmtMonth(from) + " \u2013 " + fmtMonth(to));
function ensureDom() {
  const tb = $("tb-archives") || $("tb-reports");
  if (tb && !$("archTabsBar")) {
    const bar = el("div", "arch-tabs-bar hidden");
    bar.id = "archTabsBar";
    bar.setAttribute("role", "tablist");
    bar.setAttribute("aria-label", t("Arch_TabsAria"));
    tb.appendChild(bar);
    const tog = el("button", "btn-icon inspector-toggle-btn hidden");
    tog.type = "button";
    tog.id = "archInspectorToggle";
    tog.dataset.inspectorToggle = "1"; // syncDocks of the shell keeps its tip and state
    tog.dataset.kbd = "Ctrl+.";
    tog.appendChild(ico("panel-right", 15));
    tb.appendChild(tog);
  }

  let host = $("repArchiveView") || $("view-archives");
  if (!host && $("view-reports")) {
    host = el("div", "rep-view-col hidden");
    host.id = "repArchiveView";
    $("view-reports").appendChild(host);
  }
  if (!host) return null;

  if (!$("archWaitingWrap")) {
    const w = el("div", "arch-waiting-wrap hidden");
    w.id = "archWaitingWrap";
    const card = el("div", "arch-waiting-card");
    const title = el("div", "arch-waiting-title");
    title.appendChild(ico("lock", 16));
    title.appendChild(el("span", null, t("Arch_WaitingTitle")));
    card.appendChild(title);
    card.appendChild(el("div", "arch-waiting-body", t("Arch_WaitingBody")));
    w.appendChild(card);
    host.appendChild(w);
  }

  if (!$("archBodySplit")) {
    const main = el("div", "rep-view-col");
    main.id = "archBodySplit";
    const qb = el("div", "pw-panel-head rep-pane-bar has-query-bar arch-detail-bar hidden");
    qb.id = "archDetailQueryBar";
    qb.appendChild(filterBarNode("archDetail"));

    const colsBtn = el("button", "btn-icon pw-btn-30");
    colsBtn.type = "button";
    colsBtn.id = "archDetailColsBtn";
    colsBtn.dataset.popTrigger = "1";
    colsBtn.dataset.tip = t("Office_VisibleColumns");
    colsBtn.setAttribute("aria-label", t("Office_VisibleColumns"));
    colsBtn.setAttribute("aria-expanded", "false");
    colsBtn.appendChild(ico("columns-3", 15));
    qb.appendChild(colsBtn);
    main.appendChild(qb);

    const listWrap = el("div", "table-wrap");
    listWrap.id = "archListTableWrap";
    listWrap.tabIndex = 0;
    const listTbl = el("table", "pw-table");
    listTbl.id = "archListTable";
    const listTh = el("thead");
    listTh.id = "archListThead";
    const listTb = el("tbody");
    listTb.id = "archListTbody";
    listTbl.appendChild(listTh);
    listTbl.appendChild(listTb);
    listWrap.appendChild(listTbl);

    const wrap = el("div", "table-wrap hidden");
    wrap.id = "archTableWrap";
    wrap.tabIndex = 0;
    const tbl = el("table", "pw-table");
    tbl.id = "archTable";
    const th = el("thead");
    th.id = "archThead";
    const tb = el("tbody");
    tb.id = "archTbody";
    tbl.appendChild(th);
    tbl.appendChild(tb);
    wrap.appendChild(tbl);

    main.appendChild(listWrap);
    main.appendChild(wrap);
    host.appendChild(main);
  }

  if (!$("archListBottomBar")) {
    const bar = el("div", "view-bottom-bar hidden");
    bar.id = "archListBottomBar";
    const actions = el("div", "toolbar-group");
    actions.id = "archActions";
    const range = el("button", "btn arch-range-btn");
    range.type = "button";
    range.id = "archRangeBtn";
    range.dataset.popTrigger = "1";
    range.dataset.tip = t("Arch_RangeTip");
    const rangeBox = el("span", "arch-range-text");
    rangeBox.appendChild(ico("calendar", 13));
    const rangeLabel = el("span", "num");
    rangeLabel.id = "archRangeLabel";
    rangeBox.appendChild(rangeLabel);
    range.appendChild(rangeBox);
    range.appendChild(ico("chevron-down", 12));
    actions.appendChild(range);
    const create = el("button", "btn btn-primary adaptive-btn");
    create.type = "button";
    create.id = "archCreateBtn";
    create.dataset.tip = t("Arch_Pack");
    create.setAttribute("aria-label", create.dataset.tip);
    const createIco = el("span", "btn-ico");
    createIco.appendChild(ico("archive", 13));
    create.appendChild(createIco);
    create.appendChild(el("span", "btn-txt", t("Arch_Pack")));
    actions.appendChild(create);
    bar.appendChild(actions);
    const batch = el("div", "toolbar-group orders-batch-group hidden");
    batch.id = "archBatchActions";
    bar.appendChild(batch);
    host.appendChild(bar);
  }
  return host;
}

export function initArchives(app) {
  const host = ensureDom();
  if (!host) return { render: () => {}, reload: () => {}, applyLayout: () => {} };

  const isManager = () => Boolean(store.user && store.user.role === "manager");
  const cols = ARCH_ORDER_COLS.map(([key, , width, visible, frozen, right]) => ({ key, width, visible, frozen: Boolean(frozen), right: Boolean(right) }));
  if (!isManager()) {
    const zi = cols.findIndex((c) => c.key === "zone");
    if (zi >= 0) cols.splice(zi, 1);
  }

  let supported = null; // null = not checked yet, false = waiting state, true = mock enabled
  let loadGen = 0;
  let archives = []; // [{ archive_id, file, range, created_at, created_by, area_mm2, sha, rows, load }]
  let openIds = [];
  let activeId = null; // null = list tab, string = open archive_id
  const tabStates = new Map(); // archive_id -> { filter, selectedIds }
  const listSel = new Set();

  let selectedIds = [];
  const closedMonth = () => shiftMonth(store.todayIso.slice(0, 7), -1); // the running month stays open
  let lastClosable = closedMonth();
  const packRange = { from: shiftMonth(lastClosable, -1), to: lastClosable };

  const wrap = $("archTableWrap");
  const statusKeys = Object.keys(STATUS_META);

  const activeArchive = () => (activeId ? archives.find((a) => a.archive_id === activeId) || null : null);
  const currentRows = () => (activeArchive() ? activeArchive().rows : []);

  function cellText(r, key) {
    switch (key) {
      case "version": return r.version_sort > 0 ? "v" + r.version_sort : "\u2014";
      case "status": return STATUS_META[r.status] ? t(STATUS_META[r.status].key) : r.status || "";
      case "area": return r.area_sort === null || r.area_sort === undefined ? "" : areaNum(r.area_sort);
      case "dims": return dimsMm(r) ? dimsMm(r).map(fmtDim).join("\u00d7") + " " + units.dim : r.dims || "";
      case "qty": return r.qty === null || r.qty === undefined ? "" : String(r.qty);
      case "finishes": return (r.finishes || []).join(", ");
      case "ds923": case "ds918": return nasLabel(key, r[key]);
      case "zone": return zoneLabel(r.zone);
      default: return r[key] || "";
    }
  }
  const CELL_CLASS = {
    code: "cell-code num", customer: "cell-primary", printer: "cell-secondary", material: "cell-secondary",
    performer: "cell-secondary", assignee: "cell-secondary", area: "num cell-primary", received: "num cell-muted",
    doneAt: "num cell-muted", seenAt: "num cell-muted", dims: "num cell-secondary", qty: "num cell-primary",
    ds923: "cell-secondary", ds918: "cell-secondary", zone: "cell-secondary", note: "cell-muted"
  };
  const DASHED = new Set(["printer", "material", "performer", "assignee", "received", "doneAt", "seenAt", "dims", "note"]);

  function cellOf(r, c) {
    if (c.key === "status") return { k: "s" + r.status, make: (td) => td.appendChild(badge(r.status)) };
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
    if (c.key === "version") return { t: text, c: "num " + (r.version_sort > 0 ? "cell-secondary" : "cell-muted") };
    return { t: text || (DASHED.has(c.key) ? "\u2014" : ""), c: CELL_CLASS[c.key] };
  }

  function groupNode(group, key, folded) {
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
    wrap, table: $("archTable"), thead: $("archThead"), tbody: $("archTbody"), marquee: $("marqueeBox"), cols,
    rowId: (r) => r.id,
    label: headLabel,
    gridLabel: t("Arch_ListTab"),
    filteredKeys: () => filter.filteredKeys(),
    readOnlyCols: READ_ONLY,
    hideLocks: true,
    emptyText: () => t("Office_EmptyOrders"),
    sortValue: (r, key) => {
      if (key === "area") return r.area_sort;
      if (key === "due") return r.due_sort;
      if (key === "doneAt") return r.doneAt_sort;
      if (key === "seenAt") return r.seenAt_sort;
      if (key === "received") return r.received_sort;
      if (key === "version") return r.version_sort;
      if (key === "qty") return r.qty;
      if (key === "finishes") return (r.finishes || []).join(", ");
      if (key === "status") return statusKeys.indexOf(r.status);
      if (key === "dims") return dimsMm(r) ? dimsMm(r)[0] * dimsMm(r)[1] : null;
      return r[key] === undefined ? null : r[key];
    },
    cell: cellOf,
    groupLabel: (r, key) => cellText(r, key) || t("Filter_BlankItem"),
    groupNode,
    onSelect: (ids, _anchor, live) => {
      selectedIds = ids;
      saveActiveTabState();
      if (!live) showDetail();
    },
    onOpen: () => app.pinInspector(), // the first click of the two selected the row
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
    cols.sort((a, b) => ARCH_ORDER_COLS.findIndex((x) => x[0] === a.key) - ARCH_ORDER_COLS.findIndex((x) => x[0] === b.key));
    cols.forEach((c) => {
      const d = ARCH_ORDER_COLS.find((x) => x[0] === c.key);
      c.visible = d[3];
      c.width = d[2];
      c.frozen = Boolean(d[4]);
    });
  }
  function saveTableLayout() {
    fitted = true;
    saveLayoutPart("archive-orders", () => ({
      table_id: "archive-orders",
      patch: { columns: cols.map((c) => ({ key: c.key, width: c.width, visible: c.visible, frozen: c.frozen })) }
    }));
  }
  function applyLayout(data) {
    if (!data) return;
    defaultColumns();
    fitted = false;
    const saved = data.tables && data.tables["archive-orders"] && data.tables["archive-orders"].columns;
    if (Array.isArray(saved) && saved.length) {
      const at = new Map(saved.map((c, i) => [c.key, i]));
      cols.sort((a, z) => (at.has(a.key) ? at.get(a.key) : 99) - (at.has(z.key) ? at.get(z.key) : 99));
      cols.forEach((c) => {
        const s = saved[at.get(c.key)];
        if (s) Object.assign(c, { width: Number(s.width) || c.width, visible: s.visible === true || c.key === "code", frozen: s.frozen === true });
      });
    }
    if (Array.isArray(saved) && saved.length) fitted = true;
    table.render();
    filter.refresh();
    fitOnce();
  }
  let fitted = false; // like the Orders table: content widths once, unless the user saved their own
  function fitOnce() {
    if (fitted || !activeId || wrap.offsetParent === null) return;
    fitted = true;
    table.autoFit();
  }

  // ---------- Per-Tab State Isolation ----------
  function saveActiveTabState() {
    if (!activeId) return;
    tabStates.set(activeId, {
      filter: filter.state,
      selectedIds: selectedIds.slice()
    });
  }
  // Packages may hold the same order numbers: the selection of the one left behind must not reach the next, nor its saved state be emptied.
  function leaveTab() {
    saveActiveTabState();
    activeId = null;
    table.select([], null);
    filter.restore();
  }
  function restoreTabState(id) {
    const saved = tabStates.get(id);
    selectedIds = saved ? (saved.selectedIds || []).slice() : [];
    filter.restore(saved && saved.filter);
    table.select(selectedIds, selectedIds[0] || null);
  }

  // ---------- Filter Bar ----------
  const filter = createFilterBar({
    id: "archDetail", tab: "archives", table, wrap, cols, label: colLabel, rows: currentRows,
    notApplied: t("Arch_FilterNotApplied"),
    onFilter: () => {},
    onNotApplied: () => {}
  });
  if ($("archDetailColsBtn")) {
    $("archDetailColsBtn").addEventListener("click", (e) => { e.stopPropagation(); openColumnPicker(menus, e.currentTarget); });
  }

  // ---------- Tabs Bar ----------
  function openArchiveTab(id, activate) {
    if (!archives.some((a) => a.archive_id === id)) return;
    closePopover();
    if (openIds.indexOf(id) < 0) openIds.push(id);
    if (activate !== false) {
      leaveTab();
      activeId = id;
      restoreTabState(id);
    }
    render();
  }
  function switchArchiveTab(idOrNull) {
    closePopover();
    if (activeId === idOrNull) return;
    leaveTab();
    activeId = idOrNull;
    if (activeId) restoreTabState(activeId);
    render();
  }
  function closeArchiveTab(id) {
    closePopover();
    const idx = openIds.indexOf(id);
    if (idx < 0) return;
    openIds.splice(idx, 1);
    if (activeId === id) {
      leaveTab();
      activeId = openIds.length ? (openIds[Math.min(idx, openIds.length - 1)] || null) : null;
      if (activeId) restoreTabState(activeId);
    }
    tabStates.delete(id);
    render();
  }

  function renderTabsBar() {
    const bar = $("archTabsBar");
    if (!bar) return;
    const show = supported === true;
    bar.classList.toggle("hidden", !show);
    clear(bar);
    if (!show) return;

    const listAct = activeId === null;
    const listBtn = el("button", "arch-tab is-list-tab" + (listAct ? " active" : ""));
    listBtn.type = "button";
    listBtn.setAttribute("role", "tab");
    listBtn.setAttribute("aria-selected", String(listAct));
    listBtn.dataset.archTab = "list";
    listBtn.dataset.tip = t("Arch_ListTabTip");
    const li = el("span", "arch-tab-ico");
    li.appendChild(glyph("briefcase", 15));
    listBtn.appendChild(li);
    listBtn.appendChild(el("span", "arch-tab-label", t("Arch_ListTab")));
    listBtn.addEventListener("click", () => switchArchiveTab(null));
    bar.appendChild(listBtn);

    openIds.forEach((id) => {
      const ar = archives.find((x) => x.archive_id === id);
      if (!ar) return;
      const isAct = activeId === id;
      const tab = el("div", "arch-tab is-closable" + (isAct ? " active" : ""));
      tab.setAttribute("role", "tab");
      tab.tabIndex = 0;
      tab.setAttribute("aria-selected", String(isAct));
      tab.dataset.archTab = id;

      const ro = el("span", "arch-tab-ro");
      ro.dataset.tip = t("Arch_ReadOnlyTip");
      ro.setAttribute("aria-label", t("Arch_ReadOnlyTip"));
      ro.appendChild(ico("lock", 13.5, 2));
      tab.appendChild(ro);

      tab.appendChild(el("span", "arch-tab-label mono", ar.file));

      const closeBtn = el("button", "arch-tab-close");
      closeBtn.type = "button";
      closeBtn.dataset.archClose = id;
      closeBtn.dataset.tip = t("Arch_CloseTab");
      closeBtn.setAttribute("aria-label", t("Arch_CloseTab") + " " + ar.file);
      closeBtn.appendChild(ico("x", 13, 2));
      closeBtn.addEventListener("click", (e) => { e.stopPropagation(); closeArchiveTab(id); });
      tab.appendChild(closeBtn);

      tab.addEventListener("click", () => switchArchiveTab(id));
      tab.addEventListener("auxclick", (e) => { if (e.button === 1) { e.preventDefault(); closeArchiveTab(id); } });
      tab.addEventListener("keydown", (e) => {
        if (e.target.closest("[data-arch-close]")) return;
        if (e.key === "Enter" || e.key === " ") { e.preventDefault(); switchArchiveTab(id); }
      });
      bar.appendChild(tab);
    });
  }

  // ---------- Archive List & Isolated Read-Only Detail ----------
  const listTable = createSimpleTable({
    app, tableId: "archive-list", wrap: $("archListTableWrap"), table: $("archListTable"), redraw: () => renderArchiveList(),
    select: { set: listSel, id: (a) => a.archive_id, changed: () => renderListBar(), open: (a) => openArchiveTab(a.archive_id, true), main: true }
  });
  function renderArchiveList() {
    const colsDef = [
      { key: "file", label: t("Arch_ColFile"), width: 236, text: (a) => a.file },
      { key: "range", label: t("Arch_ColRange"), width: 136, text: (a) => a.range },
      { key: "createdAt", label: t("Arch_ColCreatedAt"), width: 156, text: (a) => (a.created_at ? fmtDateTime(a.created_at) : ""), sort: (a) => Number(a.created_at) },
      { key: "by", label: t("Arch_ColBy"), width: 150, text: (a) => a.created_by },
      { key: "count", label: t("Col_OrderCount"), width: 82, right: true, text: (a) => String(a.rows.length), sort: (a) => a.rows.length },
      { key: "area", label: t("Rep_TotalAreaCol", areaUnitText()), width: 112, right: true, text: (a) => areaNum(a.area_mm2), sort: (a) => a.area_mm2 },
      { key: "sha", label: t("Arch_ColSha"), width: 94, text: (a) => a.sha }
    ];
    const list = listTable.rows(colsDef, archives);
    const tb = clear($("archListTbody"));
    if (!list.length) {
      const tr = el("tr", "pw-empty-row");
      const td = el("td", "pw-empty-cell", t("Arch_EmptyList"));
      td.colSpan = colsDef.length + 1;
      tr.appendChild(td);
      tb.appendChild(tr);
    } else {
      list.forEach((a) => {
        const tr = el("tr");
        tr.dataset.archiveId = a.archive_id;
        tr.appendChild(el("td", "mono cell-primary", a.file));
        tr.appendChild(el("td", "num", a.range));
        tr.appendChild(el("td", "num cell-secondary", a.created_at ? fmtDateTime(a.created_at) : "\u2014"));
        tr.appendChild(el("td", null, a.created_by || "\u2014"));
        tr.appendChild(el("td", "align-right num", String(a.rows.length)));
        tr.appendChild(el("td", "align-right num", areaNum(a.area_mm2)));
        const tdSha = el("td");
        const b = el("span", "badge badge-done");
        b.appendChild(el("span", "badge-dot"));
        b.appendChild(el("span", null, a.sha || t("Arch_ShaValid")));
        tdSha.appendChild(b);
        tr.appendChild(tdSha);
        tr.appendChild(el("td", "gh-fill-spacer"));

        tb.appendChild(tr);
      });
    }
    listTable.done();
    renderListBar();
  }
  function renderListBar() {
    const batch = $("archBatchActions");
    const showBatch = listSel.size > 0;
    $("archActions").classList.toggle("is-compact-for-batch", showBatch);
    batch.classList.toggle("hidden", !showBatch);
    clear(batch);
    if (showBatch) {
      batch.appendChild(el("span", "orders-batch-count num", t("Batch_SelectedCountFormat", listSel.size)));
      const openBtn = el("button", "btn btn-primary", t("Arch_OpenSelected"));
      openBtn.type = "button";
      openBtn.id = "archBatchOpenBtn";
      openBtn.addEventListener("click", () => {
        const ids = Array.from(listSel);
        ids.forEach((id, i) => openArchiveTab(id, i === 0));
      });
      const clrBtn = el("button", "btn-icon");
      clrBtn.type = "button";
      clrBtn.id = "archBatchClearBtn";
      clrBtn.dataset.tip = t("Batch_ClearAll");
      clrBtn.setAttribute("aria-label", t("Batch_ClearAll"));
      clrBtn.appendChild(ico("x", 14, 2));
      clrBtn.addEventListener("click", () => { listSel.clear(); renderArchiveList(); });
      batch.appendChild(openBtn);
      batch.appendChild(clrBtn);
    }
  }

  // ---------- Packing a range of closed months (only where the capability is on) ----------
  const packedIn = (from, to) => archives.find((a) => {
    const months = (a.range.match(/\d{2}\/\d{4}/g) || []).map((m) => m.slice(3) + "-" + m.slice(0, 2));
    return months.length && to >= months[0] && from <= months[months.length - 1];
  });
  function setRange(from, to) {
    Object.assign(packRange, { from, to });
    $("archRangeLabel").textContent = rangeText(from, to);
  }
  setRange(packRange.from, packRange.to);
  store.on("today", () => {
    const kept = packRange.to !== lastClosable || packRange.from !== shiftMonth(lastClosable, -1); // picked by hand
    lastClosable = closedMonth();
    if (!kept) setRange(shiftMonth(lastClosable, -1), lastClosable);
  });

  function monthButton(id, labelKey, value) {
    const b = el("button", "pw-date-btn num");
    b.type = "button";
    b.id = id;
    b.setAttribute("aria-label", t(labelKey));
    const text = el("span");
    b.appendChild(text);
    b.appendChild(ico("calendar", 13));
    const put = (ym) => { b.dataset.monthVal = ym; text.textContent = fmtMonth(ym); };
    put(value);
    b.addEventListener("click", (e) => {
      e.stopPropagation();
      openCalendar(b, b.dataset.monthVal, put, {
        todayIso: store.todayIso, mode: "month", focus: true, maxMonth: lastClosable,
        quickLabel: t("FilterOp_LastMonth"), onQuick: () => put(lastClosable)
      });
    });
    return b;
  }
  function openRange(anchor) {
    if (anchor.classList.contains("is-open")) { closePopover(); return; }
    const quarter = Math.ceil(+lastClosable.slice(5) / 3) - 1 || 4; // the one before the quarter of the last closed month
    const quarterYear = +lastClosable.slice(0, 4) - (quarter === 4 ? 1 : 0);
    const quarterFrom = quarterYear + "-" + String(quarter * 3 - 2).padStart(2, "0");
    const lastYear = +store.todayIso.slice(0, 4) - 1;
    const items = [
      ["FilterOp_LastMonth", lastClosable, lastClosable],
      ["Arch_Range2Months", shiftMonth(lastClosable, -1), lastClosable],
      ["Arch_RangeQuarter", quarterFrom, shiftMonth(quarterFrom, 2)],
      ["Arch_Range6Months", shiftMonth(lastClosable, -5), lastClosable],
      ["Arch_RangeYear", lastYear + "-01", lastYear + "-12"]
    ].map(([key, from, to]) => popItem(t(key), {
      active: packRange.from === from && packRange.to === to,
      desc: (key === "Arch_RangeQuarter" ? t("Arch_QuarterFormat", quarter, quarterYear) + " \u00b7 " : "") + rangeText(from, to),
      count: packedIn(from, to) ? t("Arch_Packed") : t("Arch_MonthsFormat", monthsIn(from, to)),
      onClick: () => { closePopover(); setRange(from, to); }
    }));
    const form = el("div", "arch-range-form");
    const from = monthButton("archCustomFrom", "Arch_FromMonth", packRange.from);
    const to = monthButton("archCustomTo", "Arch_ToMonth", packRange.to);
    const apply = el("button", "btn btn-primary pw-btn-26", t("Arch_Apply"));
    apply.type = "button";
    apply.id = "archRangeCustomApply";
    apply.addEventListener("click", () => {
      const [first, last] = [from.dataset.monthVal, to.dataset.monthVal].sort();
      closePopover();
      setRange(first, last);
    });
    [from, to, apply].forEach((n) => form.appendChild(n));
    openPopover(anchor, items.concat(popSep(), form), { minWidth: 286, focus: true });
  }
  async function pack() {
    const { from, to } = packRange;
    const taken = packedIn(from, to);
    if (taken) { showToast(t("Arch_Overlap", taken.file)); return; }
    if (!(await requestConfirm({ message: t("Arch_PackConfirm", rangeText(from, to)), danger: true }))) return;
    // shortcut: the mock keeps the new package in this page only; the server call comes with its archive API
    archives.unshift({
      archive_id: from + "_" + to, file: "archive-" + from + "_" + to + ".zip", range: rangeText(from, to), created_at: Date.now(),
      created_by: store.user.display_name, area_mm2: 0, sha: t("Arch_ShaValid"), rows: [], load: async () => ({ ok: true, data: {} })
    });
    showToast(t("Arch_PackDone"));
    render();
  }
  $("archRangeBtn").addEventListener("click", (e) => openRange(e.currentTarget));
  $("archCreateBtn").addEventListener("click", pack);

  // Selecting shows the order in the panel of the shell, read-only, from the package's own copy.
  function showDetail() {
    const ar = activeArchive();
    app.views.inspector.showFor(ar ? selectedIds : [], ar ? { rows: ar.rows, load: ar.load } : undefined);
  }

  function render() {
    const waiting = supported === false;
    $("archWaitingWrap").classList.toggle("hidden", !waiting);
    $("archBodySplit").classList.toggle("hidden", supported !== true);
    renderTabsBar();
    if (supported !== true) {
      $("archInspectorToggle").classList.add("hidden");
      $("archDetailQueryBar").classList.add("hidden");
      $("archListBottomBar").classList.add("hidden");
      return;
    }
    const ar = activeArchive();
    $("archInspectorToggle").classList.toggle("hidden", !ar);
    $("archDetailQueryBar").classList.toggle("hidden", !ar);
    $("archListTableWrap").classList.toggle("hidden", Boolean(ar));
    $("archTableWrap").classList.toggle("hidden", !ar);
    $("archListBottomBar").classList.toggle("hidden", Boolean(ar));
    app.syncDocks(); // the panel is there only inside a package
    if (ar) {
      table.render();
      fitOnce();
      showDetail();
    } else {
      renderArchiveList();
    }
  }

  function dropAll() {
    if (activeId) leaveTab();
    archives = [];
    openIds = [];
    tabStates.clear();
  }
  async function load() {
    const gen = ++loadGen;
    const cap = await call("GET", EP.capabilities);
    if (gen !== loadGen) return;
    if (!cap.ok) {
      supported = false;
      dropAll();
      setNotice("archives-load", { tab: "archives", danger: true, text: errorText(cap) });
      render();
      return;
    }
    setNotice("archives-load", null);
    if (!cap.data || cap.data.supported !== true) {
      supported = false;
      dropAll();
      render();
      return;
    }
    const mockRes = await call("GET", EP.mock);
    if (gen !== loadGen) return;
    if (!mockRes.ok) {
      supported = false;
      setNotice("archives-load", { tab: "archives", danger: true, text: t("Arch_LoadFailed"), detail: errorText(mockRes), actions: [[t("Update_Retry"), load]] });
      render();
      return;
    }
    supported = true;
    const rawList = Array.isArray(mockRes.data && mockRes.data.archives) ? mockRes.data.archives : [];
    archives = rawList.map((a) => {
      const aRows = Array.isArray(a.rows) ? a.rows.map((r) => {
        const copy = Object.assign({}, r);
        if (!isManager()) delete copy.zone;
        return copy;
      }) : [];
      const details = a.details || {};
      const areaMm2 = a.area_mm2 !== undefined ? Number(a.area_mm2) : aRows.reduce((s, r) => s + (Number(r.area_sort) || 0), 0);
      return {
        archive_id: a.archive_id,
        file: a.file || ("archive-" + a.archive_id + ".zip"),
        range: a.range || a.archive_id,
        created_at: a.created_at || null,
        created_by: a.created_by || "",
        area_mm2: areaMm2,
        sha: a.sha || t("Arch_ShaValid"),
        rows: aRows,
        load: async (id) => ({ ok: true, data: details[String(id)] || {} })
      };
    });
    render();
  }

  $("archInspectorToggle").addEventListener("click", () => app.toggleInspectorDock());
  store.on("units", () => {
    if (supported === true) render();
  });
  store.on("layout", applyLayout);
  store.on("session-end", () => {
    loadGen++;
    supported = null;
    archives = [];
    openIds = [];
    activeId = null;
    tabStates.clear();
    listSel.clear();
  });

  if (app && app.savedLayout) applyLayout(app.savedLayout);

  return {
    render: () => {
      if (supported === null) load();
      else render();
    },
    reload: load,
    openArchiveTab,
    switchArchiveTab,
    closeArchiveTab,
    packageOpen: () => activeId !== null,
    applyLayout,
    table
  };
}
