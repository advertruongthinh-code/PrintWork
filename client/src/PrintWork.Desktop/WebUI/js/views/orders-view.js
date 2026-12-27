// "Lenh san xuat" view: 21-column windowed table, GitHub-style filter bar (gh-filter-engine.js), scope, columns, batch bar, export.
import { API, $, t, el, ico, clear, call, errorText, store, addRows, badge, isOverdue, loadOrders, scopeBounds, dueIso, isoFromMs, time12, fmtDate, fmtShort, areaNum, fmtAreaUnit, fmtDim, dimsMm, units, areaUnitText, STATUS_META, nasLabel, zoneLabel } from "../core/store.js";
import { createTable } from "../core/table-controller.js";
import { closePopover, popoverOpen, popItem, popSep } from "../core/confirm-modal.js";
import { setNotice, partialNotice } from "../core/notice-bar.js";
import { openMenu } from "../core/popover-menu.js";
import { saveLayout as saveLayoutPart } from "../core/ui-layout.js";
import { openCalendar } from "../core/pw-calendar-widget.js";
import { createBatchBar } from "./orders-batch.js";
import { createRowEditor } from "./orders-edit.js";
import { createFilterBar } from "./filter-bar.js";
import { DELIVERY_ORDER, summaryPills, summaryText } from "./delivery.js";
import { openColumnMenu, openGroupMenu, openColumnPicker } from "./orders-menus.js";
import { openExport, refreshExport, exportOpen, focusExport, dropPick } from "./export-dialog.js";

// Mockup DEFAULT_ORDERS_COLS (order, widths, default visibility).
const COLS = [
  ["code", "Col_Code", 122, true, true], ["version", "Col_FileVersion", 84, true], ["customer", "Col_Customer", 164, true],
  ["status", "Col_Status", 122, true], ["delivery", "Col_Delivery", 168, false], ["printer", "Col_Printer", 128, true], ["material", "Col_Material", 154, true],
  ["performer", "Col_Performer", 118, true], ["area", "Kpi_TotalAreaShort", 120, true, false, true], ["due", "Office_Col_Due", 128, true],
  ["seenAt", "Office_Col_SeenAt", 144, true], ["zone", "Col_LastNetworkZone", 148, true], ["received", "Col_ReceivedDate", 102, false],
  ["doneAt", "Col_DoneAt", 152, false], ["dims", "Col_Dimensions", 128, false], ["qty", "Detail_Quantity", 86, false, false, true],
  ["finishes", "Col_PostProcesses", 156, false], ["assignee", "Kanban_Assignee", 118, false], ["ds923", "Office_Col_Ds923", 118, false],
  ["ds918", "Office_Col_Ds918", 128, false], ["note", "Detail_Notes", 180, false]
];
const READ_ONLY = new Set(["code", "version", "area", "doneAt", "assignee", "ds923", "ds918", "seenAt", "delivery", "zone"]);
const LABEL_KEY = { __proto__: null, ...Object.fromEntries(COLS.map((c) => [c[0], c[1]])) }; // a template may name any key, also "constructor"
const colLabel = (key) => t(LABEL_KEY[key] || key);
// The header names the area unit; the filter bar and the menus use the plain column name.
const headLabel = (c) => (c.key === "area" ? t("Office_AreaColUnit", colLabel("area"), areaUnitText()) : colLabel(c.key));
const SCOPES = ["today", "current_week", "current_month", "current_quarter", "open", "all_server"];
const SCOPE_KEYS = { today: "FilterOp_Today", current_week: "Office_Scope_Week", current_month: "Office_Scope_Month", current_quarter: "Office_Scope_Quarter", open: "Office_Scope_Open", all_server: "Filter_All" };
export function initOrders(app) {
  const cols = COLS.map(([key, , width, visible, frozen, right]) => ({ key, width, visible, frozen: Boolean(frozen), right: Boolean(right) }));
  const isManager = () => store.user && store.user.role === "manager";
  if (!isManager()) cols.splice(cols.findIndex((c) => c.key === "zone"), 1);
  let scope = "current_week";
  let custom = null;
  let shown = null; // {scope, custom} of the rows on screen
  let failure = null; // {text, why}: the last load brought nothing; only a load that comes clears it
  let loading = false;
  let selected = [];

  const wrap = $("ordersTableWrap");
  const statusKeys = Object.keys(STATUS_META);

  const table = createTable({
    wrap, table: $("ordersTable"), thead: $("ordersThead"), tbody: $("ordersTbody"), marquee: $("marqueeBox"), cols,
    rowId: (r) => r.id,
    label: headLabel,
    gridLabel: t("Tab_Orders"),
    filteredKeys: () => filter.filteredKeys(),
    readOnlyCols: READ_ONLY,
    emptyText: () => (failure && !shown ? failure.why : t("Office_EmptyOrders")),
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
      if (key === "delivery") return r.delivery ? DELIVERY_ORDER.indexOf(r.delivery) : null;
      if (key === "dims") return dimsMm(r) ? dimsMm(r)[0] * dimsMm(r)[1] : null;
      return r[key] === undefined ? null : r[key];
    },
    cell: cellOf,
    groupLabel: (r, key) => cellText(r, key) || t("Filter_BlankItem"),
    groupNode,
    onSelect: (ids, anchorId, live, gone) => {
      if (!gone) dropPick(exportView);
      selected = ids;
      syncBatch();
      syncExportBadge();
      // Rows also leave a hidden table: the panel belongs to the open tab. No question in the middle of a drag either.
      if (app.layout.tab === "orders" && (!live || !app.views.inspector.dirty())) app.views.inspector.showFor(ids);
    },
    // Double click or Enter pins the detail and, where the order can still change, edits the row at that cell.
    onOpen: (row, colKey) => {
      app.pinInspector();
      app.views.inspector.showFor([row.id], { pinned: true });
      if (editor.canEdit(row)) editor.start(row, READ_ONLY.has(colKey) ? "customer" : colKey);
    },
    onHeaderMenu: (col, btn) => openColumnMenu(menus, col, btn),
    onColumnFilter: (col, btn) => filter.openColumnFilter(col, btn),
    onGroupMenu: (group, btn) => openGroupMenu(menus, group, btn),
    onSort: () => filter.syncBarButtons(),
    onLayout: () => saveLayout(),
    onBeforeChange: () => editor.commit()
  });
  const editor = createRowEditor({
    table, label: colLabel, isManager,
    held: exportOpen,
    focusTable: () => { if (!focusExport()) wrap.focus({ preventScroll: true }); },
    onSaved: (id) => app.views.inspector.touched([id]), // the row itself came with the answer
    onStale: (id) => { reload(); app.views.inspector.touched([id]); }
  });
  const batch = createBatchBar({ bar: $("ordersBatchActions"), left: $("ordersLeftActions"), table, wrap, reload, showNew, isManager, locked: () => filter.notApplied });
  const syncBatch = () => batch.render(app.layout.tab === "orders" ? selected : []);
  new ResizeObserver(syncBatch).observe($("view-orders")); // leaving the tab empties the bar: Calendar has the same button ids
  const menus = {
    table, cols, wrap, label: (c) => colLabel(c.key),
    openFilter: (col, btn) => filter.openColumnFilter(col, btn),
    saveLayout: () => saveLayout(),
    setVisible: (c, on) => {
      table.setVisible(c.key, on);
      filter.refresh(); // free text searches the visible columns only
    },
    resetColumns: () => {
      defaultColumns();
      table.render();
      table.autoFit();
      filter.refresh();
      saveLayout();
    }
  };

  // ---------- Layout of the signed-in account (spec section 4): columns of this table ----------
  function defaultColumns() {
    cols.sort((a, b) => COLS.findIndex((x) => x[0] === a.key) - COLS.findIndex((x) => x[0] === b.key));
    cols.forEach((c) => { const d = COLS.find((x) => x[0] === c.key); c.visible = d[3]; c.width = d[2]; c.frozen = Boolean(d[4]); });
  }
  function saveLayout() {
    fitted = true; // the user's widths win over the default auto-fit
    saveLayoutPart("orders", () => ({ table_id: "orders", patch: { columns: cols.map((c) => ({ key: c.key, width: c.width, visible: c.visible, frozen: c.frozen })) } }));
  }
  // data: the reply of ui-layout; columns without a saved entry keep the defaults.
  function applyLayout(data) {
    defaultColumns();
    fitted = false;
    const saved = data.tables && data.tables.orders && data.tables.orders.columns;
    if (Array.isArray(saved) && saved.length) {
      // Only columns this role may see exist in cols, so a manager's saved zone column never reaches anyone else.
      const at = new Map(saved.map((c, i) => [c.key, i]));
      cols.sort((a, z) => (at.has(a.key) ? at.get(a.key) : 99) - (at.has(z.key) ? at.get(z.key) : 99));
      cols.forEach((c) => {
        const s = saved[at.get(c.key)];
        if (s) Object.assign(c, { width: Number(s.width) || c.width, visible: s.visible === true || c.key === "code", frozen: s.frozen === true });
      });
      fitted = true;
    }
    table.render();
    filter.refresh(); // free text searches the visible columns only
    fitOnce();
  }
  // An older server tells nothing about deliveries: the column is then not offered at all.
  let away = null; // {col, at}: the column while it is out of the list
  function offerDelivery() {
    if (!store.rows.length) return;
    const at = cols.findIndex((c) => c.key === "delivery");
    const known = store.rows.some((r) => typeof r.delivery_seq === "number");
    if (known === (at >= 0)) return;
    if (known) cols.splice(away.at, 0, away.col);
    else away = { col: cols.splice(at, 1)[0], at };
    table.render();
  }
  store.on("rows", offerDelivery);
  let fitted = false;
  function fitOnce() {
    if (fitted || !store.rows.length || wrap.offsetParent === null) return;
    fitted = true;
    table.autoFit();
  }

  function cellText(r, key) {
    switch (key) {
      case "version": return r.version_sort > 0 ? "v" + r.version_sort : "\u2014";
      case "status": return t(STATUS_META[r.status].key);
      case "area": return r.area_sort === null || r.area_sort === undefined ? "" : areaNum(r.area_sort);
      case "due": return r.due_sort ? fmtShort(dueIso(r)) + " " + time12(r.due_sort * 1000) : "";
      case "received": return fmtShort(r.received_sort);
      case "dims": return dimsMm(r) ? dimsMm(r).map(fmtDim).join("\u00d7") + " " + units.dim : r.dims || "";
      case "qty": return r.qty === null || r.qty === undefined ? "" : String(r.qty);
      case "finishes": return (r.finishes || []).join(", ");
      case "ds923": case "ds918": return nasLabel(key, r[key]);
      case "zone": return zoneLabel(r.zone);
      default: return r[key] || "";
    }
  }
  const CELL_CLASS = {
    code: "cell-code num", customer: "cell-primary", printer: "cell-secondary", material: "cell-secondary", performer: "cell-secondary", assignee: "cell-secondary",
    area: "num cell-primary", received: "num cell-muted", doneAt: "num cell-muted", seenAt: "num cell-muted", dims: "num cell-secondary", qty: "num cell-primary",
    ds923: "cell-secondary", ds918: "cell-secondary", zone: "cell-secondary", note: "cell-muted", delivery: "cell-muted"
  };
  const DASHED = new Set(["assignee", "received", "doneAt", "seenAt", "delivery", "dims", "note"]);
  function cellOf(r, c) {
    if (c.key === "status") return { k: "s" + r.status, make: (td) => td.appendChild(badge(r.status)) };
    if (c.key === "delivery" && r.delivery) return { k: "d" + JSON.stringify(r.delivery_summary), make: (td) => td.appendChild(summaryPills(r.delivery_summary)) };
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
    const text = cellText(r, c.key);
    if (c.key === "finishes") return { t: "\u2014", c: "cell-muted" };
    if (c.key === "version") return { t: text, c: "num " + (r.version_sort > 0 ? "cell-secondary" : "cell-muted") };
    if (c.key === "due") return { t: text, c: "num " + (isOverdue(r, store.todayIso) ? "cell-overdue" : "cell-muted") };
    return { t: text || (DASHED.has(c.key) ? "\u2014" : ""), c: CELL_CLASS[c.key] };
  }

  function groupNode(group, key, folded) {
    const box2 = el("div", "gh-group-sticky");
    const mk = (attr, iconName, tip) => {
      const b = el("button", "btn-icon pw-grp-btn");
      b.type = "button";
      b.tabIndex = -1; // reached with the grid's arrow keys; Enter folds, F2 opens the group menu
      b.dataset[attr] = "1";
      b.dataset.tip = tip;
      b.setAttribute("aria-label", tip + ": " + group.label);
      b.appendChild(ico(iconName, 14));
      box2.appendChild(b);
      return b;
    };
    const chev = mk("grpToggle", "chevron-down", t(folded ? "Office_GroupExpand" : "Office_GroupCollapse"));
    chev.firstChild.classList.add("gh-group-chev");
    const ring = el("span", "gh-group-ring");
    const st = key === "status" ? STATUS_META[group.rows[0].status].ink : null;
    ring.style.setProperty("border-color", "var(" + (st || "--focus-blue") + ")");
    ring.style.setProperty("background", "var(" + (st ? st.replace("-ink", "-bg") : "--sel-bg") + ")");
    box2.appendChild(ring);
    box2.appendChild(el("span", "gh-group-title", group.label));
    box2.appendChild(el("span", "gh-group-count num", String(group.rows.length)));
    box2.appendChild(el("span", "gh-group-desc num", fmtAreaUnit(group.rows.reduce((sum, r) => sum + (r.area_sort || 0), 0))));
    mk("grpMenu", "ellipsis", t("Office_GroupMenu")).dataset.popTrigger = "1";
    return box2;
  }

  // ---------- Filtering ----------
  const filter = createFilterBar({
    id: "orders", tab: "orders", table, wrap, cols, label: colLabel, rows: () => store.rows,
    notApplied: t("Office_FilterNotApplied"),
    onFilter: syncExportBadge,
    onNotApplied: () => { syncExportBadge(); syncBatch(); }
  });
  $("ordersColsBtn").setAttribute("aria-expanded", "false");
  $("ordersColsBtn").addEventListener("click", (e) => { e.stopPropagation(); openColumnPicker(menus, e.currentTarget); });

  const scopeText = (p) => (p.scope === "custom" ? fmtShort(p.custom.from) + "\u2013" + fmtShort(p.custom.through) : t(p.scope === "all_server" ? "Office_Scope_AllServer" : SCOPE_KEYS[p.scope]));
  const scopeDesc = (s, b) => (s === "today" ? fmtDate(b[0]) : s === "current_quarter" ? t("Office_QuarterFormat", Math.ceil(+b[0].slice(5, 7) / 3), b[0].slice(0, 4))
    : fmtShort(b[0]) + " \u2013 " + (s === "current_month" ? fmtDate : fmtShort)(b[1]));
  // shortcut: counted from the rows on screen, so only for periods inside the loaded one; every period needs a count from the server.
  function scopeCount(s, b) {
    if (!store.loadId || !shown) return undefined;
    if (s === shown.scope && !b) return store.rows.length;
    if (shown.scope === "open") return undefined; // its rows lack the finished orders of every period
    if (s === "open") return shown.scope === "all_server" ? store.rows.filter((r) => r.status !== "done" && r.status !== "cancelled").length : undefined;
    const held = scopeBounds(shown.scope, store.todayIso, shown.custom);
    if (!b) return undefined;
    if (held && (b[0] < held[0] || b[1] > held[1])) return undefined;
    return store.rows.filter((r) => { const d = r.status === "done" ? r.doneAt_sort && isoFromMs(r.doneAt_sort) : r.received_sort; return d && d >= b[0] && d <= b[1]; }).length;
  }
  let range = null; // the two dates of the menu: the last period with bounds
  function setScope(p) {
    ({ scope, custom } = p);
    $("ordersScopeLabel").textContent = scopeText(p);
  }
  function chooseScope(p) {
    dropPick(exportView);
    setScope(p);
    reload();
  }
  $("ordersScopeBtn").addEventListener("click", (e) => {
    e.stopPropagation();
    const btn = e.currentTarget;
    if (btn.classList.contains("is-open")) { closePopover(); return; }
    const items = [];
    SCOPES.forEach((s) => {
      const b = scopeBounds(s, store.todayIso, null);
      const item = popItem(t(SCOPE_KEYS[s]), {
        active: scope === s,
        desc: s === "open" ? t("Office_Scope_OpenDesc") : b && scopeDesc(s, b),
        count: scopeCount(s, b),
        onClick: () => { closePopover(); chooseScope({ scope: s, custom }); }
      });
      item.dataset.scope = s;
      items.push(item);
    });
    const now = scopeBounds(scope, store.todayIso, custom);
    if (now) range = { from: now[0], through: now[1] };
    const mk = (key, labelKey) => {
      const d = el("button", "pw-date-btn num");
      d.type = "button";
      const text = el("span", null, fmtDate(range[key]));
      d.appendChild(text);
      d.appendChild(ico("calendar", 13));
      const name = () => d.setAttribute("aria-label", t(labelKey) + ": " + fmtDate(range[key]));
      name();
      d.addEventListener("click", (ev) => {
        ev.stopPropagation();
        openCalendar(d, range[key], (iso) => { if (iso) { range[key] = iso; text.textContent = fmtDate(iso); name(); } }, { todayIso: store.todayIso, focus: true });
      });
      return d;
    };
    const form = el("div", "pw-scope-range");
    form.appendChild(mk("from", "Statistics_FromDate"));
    form.appendChild(mk("through", "Statistics_ThroughDate"));
    const apply = el("button", "btn btn-primary", t("Filter_Apply"));
    apply.type = "button";
    apply.addEventListener("click", (ev) => {
      ev.stopPropagation();
      closePopover();
      const [from, through] = [range.from, range.through].sort();
      chooseScope({ scope: "custom", custom: { from, through } });
    });
    form.appendChild(apply);
    items.push(popSep(), form);
    openMenu(btn, items, { minWidth: 276, alignRight: true, role: "dialog", arrows: true, label: t("Office_Scope"), focus: ".pop-item.active" });
  });

  // ---------- Export ----------
  function syncExportBadge() {
    const n = selected.length;
    const badgeEl = $("exportOrdersBadge");
    badgeEl.textContent = String(n);
    badgeEl.classList.toggle("hidden", n < 2); // one row is only the one whose details are open
    $("exportOrdersBtn").dataset.tip = exportLock() || t(table.view.length ? "Office_ExportTip" : "Office_ExportEmpty");
    refreshExport(exportView);
  }
  const exportLock = () => (filter.notApplied ? t("Office_ExportFilterError") : store.loadId ? "" : t(store.truncated ? "Office_ExportTruncated" : "Office_ExportUnsynced"));
  const exportView = {
    screen: "orders", table, filter,
    known: COLS.map((c) => c[0]).filter((key) => key !== "zone" || isManager()),
    columns: () => exportView.known.filter((key) => cols.some((c) => c.key === key)),
    shown: () => cols.filter((c) => c.visible).map((c) => c.key),
    label: (key) => headLabel({ key }),
    text: (r, key) => (key === "delivery" ? r.delivery && summaryText(r.delivery_summary) : cellText(r, key)) || "",
    area: fmtAreaUnit,
    title: () => t("Export_TitleOrders"),
    when: () => (scope === "open" ? t("Export_WhenOpen") : scope === "all_server" ? t("Export_WhenAll") : scope === "custom" ? t("Export_WhenDays", fmtShort(custom.from), fmtShort(custom.through)) : t(SCOPE_KEYS[scope])),
    get period() { return { scope, custom }; },
    setPeriod(p) {
      if (p.scope === scope && (scope !== "custom" || p.custom === custom) && !failure) return;
      setScope(p);
      reload();
    },
    knows: (s) => SCOPES.includes(s),
    select: (ids) => table.select(ids, ids.length ? ids[0] : null),
    status: () => ({ loading, failed: failure && !loading ? failure.text : "", locked: exportLock() || (table.late ? t("Office_ExportUnsynced") : "") }),
    reload,
    send: ({ ids, columns }) => call("POST", API.exportXlsx, {
      load_id: store.loadId, scope: ids.length ? "selection" : "filtered", rows: table.view.map((r) => ({ id: r.id, revision: r.revision })), selected_ids: ids, columns
    })
  };
  $("exportOrdersBtn").addEventListener("click", (e) => {
    editor.commit(); // before the dialog reads the table: an open row holds the new rows back
    openExport(exportView, e.currentTarget);
  });

  async function reload() {
    delete wrap.dataset.loadedScope;
    const want = { scope, custom };
    loading = true;
    const answer = loadOrders(scope === "all_server" ? "all" : scope, custom);
    syncExportBadge();
    const res = await answer;
    if (!res) return; // a newer load runs
    loading = false;
    if (res.ok) {
      shown = want;
      wrap.dataset.loadedScope = scope; // read by the QA interaction suite
      setNotice("orders-load", null);
      afterLoad(true);
      syncExportBadge();
      return;
    }
    afterLoad(false);
    const text = t("Office_LoadFailed", scopeText(want));
    failure = { text: text + " " + errorText(res), why: errorText(res) };
    if (shown) setScope(shown); // the label always names the rows under it
    else table.render();
    syncExportBadge();
    setNotice("orders-load", {
      tab: "orders", danger: true, text,
      detail: failure.why + (shown ? " " + t("Office_LoadKept", scopeText(shown)) : ""),
      actions: [[t("Update_Retry"), () => { setScope(want); reload(); }]]
    });
  }
  // The engine normalizes each cell on first use (50-95 ms for 2,000 rows), so that happens in idle slices, not under the first keystroke.
  function warmFilter() {
    const rows = store.rows;
    const probe = filter.compile("\"\u0001\"");
    let at = 0;
    const slice = (idle) => {
      if (rows !== store.rows) return;
      while (at < rows.length && idle.timeRemaining() > 2) probe.matches(rows[at++]);
      if (at < rows.length) requestIdleCallback(slice);
    };
    requestIdleCallback(slice);
  }
  // The first list opens with its first order in the detail panel. The panel is shared: another tab keeps its own order in it.
  let opened = false;
  function afterLoad(ok) {
    const first = ok && !opened;
    opened = opened || ok;
    if (first && app.layout.tab === "orders" && table.view.length && !selected.length) table.select([table.view[0].id], table.view[0].id);
  }
  // A new draft is selected from the reply that made it. It opens in the panel even when the filter, the period or a row still
  // being edited keeps it out of the table.
  function showNew(rows) {
    opened = true;
    addRows(rows);
    if (app.layout.tab !== "orders") return;
    const shownDrafts = table.view.map((r) => r.id).filter((id) => rows.some((r) => r.id === id));
    if (shownDrafts.length) { table.select(shownDrafts, shownDrafts[0]); return; }
    table.select([], null, true); // as in a drag: only the next line asks about unsaved input
    app.views.inspector.showFor([rows[0].id]);
  }
  // Ctrl+A and Esc work from anywhere on the tab (mockup), except where they already mean something: text fields, menus, dialogs.
  document.addEventListener("keydown", (e) => {
    const all = (e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "a";
    if (app.layout.tab !== "orders" || (!all && e.key !== "Escape") || (e.defaultPrevented && e.target !== wrap)) return;
    if (e.target.closest("input, textarea, select") || popoverOpen() || document.querySelector("#pwWin11Cal.open, .pw-modal-backdrop:not(.hidden)")) return;
    if (all && !e.defaultPrevented) {
      e.preventDefault();
      table.selectAll();
    } else if (!all) {
      table.clearCols();
      if (selected.length) table.select([], null);
      app.views.dropzone.clear();
    }
  });
  store.on("rows", () => {
    if (loading) failure = null; // a row changed here brings no load
    partialNotice("orders", store, reload);
    filter.apply(true);
    syncBatch();
    warmFilter();
    fitOnce();
  });

  store.on("today", reload);
  store.on("units", () => table.render());
  store.on("layout", applyLayout);
  setScope({ scope, custom });
  applyLayout(app.savedLayout);
  batch.syncDuplicates();
  return {
    render() {
      table.render();
      if (selected.length) app.views.inspector.showFor(selected); // another tab may have shown its own order meanwhile
    },
    reload,
    applyLayout,
    unsaved: editor.unsaved,
    duplicateOne: batch.duplicateOne,
    duplicatesReplayed: batch.replayed,
    showNew,
    selectedIds: () => selected.slice(),
    table
  };
}
