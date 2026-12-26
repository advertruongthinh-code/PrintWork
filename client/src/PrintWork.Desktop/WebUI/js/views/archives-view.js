// Archives (ZIP) view (Lat 3a, spec items 14-15): capability-gated via GET /local/api/archives/capabilities.
// Production & plain --qa show a clean waiting state; --qa --mock loads GET /local/api/archives/mock with
// isolated per-archive tabs (separate rows, gh-filter-engine state, selection, and read-only detail/events).
import { $, t, el, ico, clear, call, errorText, store, badge, fmtDate, fmtDateTime, areaNum, fmtAreaUnit, fmtDim, dimsMm, units, areaUnitText, STATUS_META } from "../core/store.js";
import { createTable } from "../core/table-controller.js";
import { createSimpleTable } from "../core/simple-table.js";
import { glyph } from "../core/popover-menu.js";
import { openPopover, closePopover, popoverOpen, popTitle, popSep } from "../core/confirm-modal.js";
import { setNotice } from "../core/notice-bar.js";
import { saveLayout as saveLayoutPart } from "../core/ui-layout.js";
import { ORDER_FILTER_FIELDS, compile, serialize } from "../gh-filter-engine.js";
import { openFilterEditor } from "./orders-filter-editor.js";
import { openColumnMenu, openGroupMenu, openColumnPicker, norm } from "./orders-menus.js";
import { nasLabel, zoneLabel } from "./orders-view.js";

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
const ZONE_KEYS = { office_lan: "Zone_office_lan", workshop_lan: "Zone_workshop_lan", external_internet: "Zone_external_internet" };
const NAS_KEYS = { in_dropzone: "Nas_in_dropzone", syncing: "Nas_syncing", ready: "Nas_ready", cleaned_or_missing: "Nas_cleaned_or_missing", probe_unavailable: "Nas_probe_unavailable" };
const ERR_KEYS = ["bad_escape", "bad_operator", "invalid_date", "invalid_number", "invalid_range", "invalid_value", "missing_value", "unclosed_quote", "unknown_field", "unquoted_paren"];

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

  const main = el("div", "rep-view-col arch-main-col"); // the filter bar and the tables, left of the details
  if (!$("archDetailQueryBar")) {
    const qb = el("div", "pw-panel-head rep-pane-bar has-query-bar arch-detail-bar hidden");
    qb.id = "archDetailQueryBar";
    const fbox = el("div", "gh-filter-box");
    fbox.id = "archDetailFilterBox";
    fbox.dataset.popTrigger = "1";
    const scroll = el("div", "gh-filter-chips-scroll");
    scroll.id = "archDetailFilterChipsScroll";
    const chips = el("span", "pw-contents");
    chips.id = "archDetailFilterChips";
    const inp = el("input", "gh-filter-chip-input");
    inp.id = "archDetailSearch";
    inp.type = "text";
    inp.autocomplete = "off";
    inp.spellcheck = false;
    inp.placeholder = t("Office_FilterPlaceholder");
    inp.setAttribute("aria-label", t("Office_FilterPlaceholder"));
    scroll.appendChild(chips);
    scroll.appendChild(inp);
    const acts = el("div", "gh-bar-actions");
    const mk = (id, iconName, tipKey, extra, hidden) => {
      const b = el("button", "gh-bar-clear-btn" + (extra ? " " + extra : "") + (hidden ? " hidden" : ""));
      b.type = "button";
      b.id = id;
      b.dataset.tip = t(tipKey);
      b.setAttribute("aria-label", t(tipKey));
      b.appendChild(ico(iconName, 13));
      return b;
    };
    acts.appendChild(mk("archDetailClearGroup", "list-x", "Office_ClearGroup", "", true));
    acts.appendChild(mk("archDetailClearSorts", "arrow-up-down", "Office_ClearSorts", "", true));
    acts.appendChild(mk("archDetailSearchClear", "funnel-x", "Office_ClearFilters", "", true));
    const expBtn = mk("archDetailFilterExpandBtn", "maximize-2", "Office_ExpandFilter", "gh-bar-expand-btn", false);
    expBtn.setAttribute("aria-expanded", "false");
    acts.appendChild(expBtn);
    fbox.appendChild(scroll);
    fbox.appendChild(acts);
    qb.appendChild(fbox);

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
  }

  if (!$("archBodySplit")) {
    const split = el("div", "arch-detail-split");
    split.id = "archBodySplit";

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

    const detailPane = el("aside", "arch-detail-pane hidden");
    detailPane.id = "archDetailPane";
    detailPane.setAttribute("aria-label", t("Panel_DetailTitle"));
    const dHead = el("div", "pw-panel-head");
    const dTitle = el("span", "rp-title-wrap");
    dTitle.id = "archDetailTitle";
    dHead.appendChild(dTitle);
    detailPane.appendChild(dHead);
    const dBody = el("div", "arch-detail-body");
    dBody.id = "archDetailBody";
    detailPane.appendChild(dBody);

    main.appendChild(listWrap);
    main.appendChild(wrap);
    split.appendChild(main);
    split.appendChild(detailPane);
    host.appendChild(split);
  }

  if (!$("archListBottomBar")) {
    const bar = el("div", "view-bottom-bar hidden");
    bar.id = "archListBottomBar";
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
  let archives = []; // [{ archive_id, file, range, created_at, created_by, count, area_mm2, sha, rows, details }]
  let openIds = [];
  let activeId = null; // null = list tab, string = open archive_id
  const tabStates = new Map(); // archive_id -> { tokens, input, selectedIds, detailId }
  const listSel = new Set();

  let tokens = [];
  let selectedIds = [];
  let activeDetailId = null;
  let acActions = [];
  let acIdx = -1;

  const input = $("archDetailSearch");
  const box = $("archDetailFilterBox");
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
      case "ds923": case "ds918": return nasLabel(r[key]);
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
    filteredKeys: () => new Set(tokens.filter((tk) => tk.kind === "field").map((tk) => tk.colKey)),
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
    onSelect: (ids) => {
      selectedIds = ids;
      activeDetailId = ids.length === 1 ? ids[0] : null;
      saveActiveTabState();
      renderArchiveDetail();
    },
    onOpen: (row) => {
      activeDetailId = row.id;
      saveActiveTabState();
      renderArchiveDetail();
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
    cols.sort((a, b) => ARCH_ORDER_COLS.findIndex((x) => x[0] === a.key) - ARCH_ORDER_COLS.findIndex((x) => x[0] === b.key));
    cols.forEach((c) => {
      const d = ARCH_ORDER_COLS.find((x) => x[0] === c.key);
      c.visible = d[3];
      c.width = d[2];
      c.frozen = Boolean(d[4]);
    });
  }
  function saveTableLayout() {
    saveLayoutPart("archive-orders", () => ({
      table_id: "archive-orders",
      patch: { columns: cols.map((c) => ({ key: c.key, width: c.width, visible: c.visible, frozen: c.frozen })) }
    }));
  }
  function applyLayout(data) {
    if (!data) return;
    defaultColumns();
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
    setTokens(tokens);
  }
  let fitted = false; // like the Orders table: content widths once, unless the user saved their own

  // ---------- Per-Tab State Isolation ----------
  function saveActiveTabState() {
    if (!activeId) return;
    tabStates.set(activeId, {
      tokens: JSON.parse(JSON.stringify(tokens)),
      input: input.value || "",
      selectedIds: selectedIds.slice(),
      detailId: activeDetailId
    });
  }
  // Packages may hold the same order numbers: the selection of the one left behind must not reach the next, nor its saved state be emptied.
  function leaveTab() {
    saveActiveTabState();
    activeId = null;
    table.select([], null);
  }
  function restoreTabState(id) {
    const saved = tabStates.get(id);
    tokens = saved ? JSON.parse(JSON.stringify(saved.tokens || [])) : [];
    input.value = saved ? (saved.input || "") : "";
    selectedIds = saved ? (saved.selectedIds || []).slice() : [];
    activeDetailId = saved ? (saved.detailId !== undefined ? saved.detailId : null) : null;
    clearFilterError();
    compiled = compile(serialize(tokens), compileOpts());
    renderChips();
    table.setRows(currentRows(), matchAt);
    table.select(selectedIds, selectedIds[0] || null);
    box.dataset.resultCount = String(table.view.length);
  }

  // ---------- Filter Bar ----------
  const labels = {
    status: Object.fromEntries(statusKeys.map((k) => [k, t(STATUS_META[k].key)])),
    zone: Object.fromEntries(Object.keys(ZONE_KEYS).map((k) => [k, zoneLabel(k)])),
    ds923: Object.fromEntries(Object.keys(NAS_KEYS).map((k) => [k, nasLabel(k)])),
    ds918: Object.fromEntries(Object.keys(NAS_KEYS).map((k) => [k, nasLabel(k)]))
  };
  const compileOpts = () => ({
    todayIso: store.todayIso,
    actor: store.user,
    labels,
    visibleFields: cols.filter((c) => c.visible).map((c) => c.key)
  });
  let compiled = compile("", compileOpts());
  const matchAt = (i) => compiled.matches(currentRows()[i]);

  function applyFilter(newRows) {
    if (newRows) table.setRows(currentRows(), matchAt);
    else table.setMatch(matchAt);
    box.dataset.resultCount = String(table.view.length);
  }
  function setTokens(next) {
    tokens = next;
    compiled = compile(serialize(tokens), compileOpts());
    saveActiveTabState();
    renderChips();
    applyFilter(false);
  }
  function valueCounts(colKey) {
    const counts = new Map();
    currentRows().forEach((r) => {
      const v = colKey === "version" ? "v" + r.version_sort : r[colKey];
      (Array.isArray(v) ? v : [v]).forEach((x) => {
        if (x !== null && x !== undefined && x !== "") counts.set(String(x), (counts.get(String(x)) || 0) + 1);
      });
    });
    return counts;
  }
  const valueLabel = (colKey, v) => (colKey === "status" && STATUS_META[v] ? t(STATUS_META[v].key)
    : colKey === "zone" ? zoneLabel(v)
      : colKey === "ds923" || colKey === "ds918" ? nasLabel(v)
        : colKey === "version" && /^\d+$/.test(v) ? "v" + v : v);

  function showFilterError(code, offset) {
    box.classList.add("is-error");
    box.dataset.errorCode = code;
    box.dataset.errorOffset = String(offset);
    const msg = t(ERR_KEYS.indexOf(code) >= 0 ? "Office_FilterErr_" + code : "Office_FilterErr_invalid_value");
    const line = el("div", "gh-filter-err");
    line.id = "archDetailFilterError";
    line.setAttribute("role", "alert");
    line.appendChild(ico("ban", 13));
    line.appendChild(el("span", null, t("Office_FilterErrAt", msg, offset + 1)));
    openPopover(box, line, { minWidth: box.offsetWidth, markAnchor: false });
  }
  function clearFilterError() {
    box.classList.remove("is-error");
    delete box.dataset.errorCode;
    delete box.dataset.errorOffset;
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
    setTokens(next.filter((tk, i, arr) => tk.kind !== "op" || (i > 0 && i < arr.length - 1 && arr[i - 1].kind !== "op")));
  }
  function syncBarButtons() {
    if ($("archDetailClearSorts")) $("archDetailClearSorts").classList.toggle("hidden", !table.sorts.length);
    if ($("archDetailClearGroup")) $("archDetailClearGroup").classList.toggle("hidden", !table.groupBy);
  }
  function renderChips() {
    const hostChips = clear($("archDetailFilterChips"));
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
        hostChips.appendChild(b);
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
      hostChips.appendChild(chip);
    });
    input.placeholder = t(tokens.length ? "Office_FilterAddPlaceholder" : "Office_FilterPlaceholder");
    if ($("archDetailSearchClear")) $("archDetailSearchClear").classList.toggle("hidden", !tokens.length && !input.value);
    syncBarButtons();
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
    const vis = new Set(cols.filter((c) => c.visible).map((c) => c.key));
    const fields = ORDER_FILTER_FIELDS.filter((f) => vis.has(f.colKey) && (!f.managerOnly || isManager()));
    acActions = [];
    acIdx = -1;
    const acRow = (iconNode, label, syntax, act) => {
      const b = el("button", "gh-ac-row");
      b.type = "button";
      b.dataset.acI = String(acActions.length);
      acActions.push(act);
      const left = el("span", "gh-ac-left");
      if (iconNode) left.appendChild(iconNode);
      left.appendChild(el("span", null, label));
      b.appendChild(left);
      if (syntax) b.appendChild(el("span", "ce-mode-var", syntax));
      b.addEventListener("mousedown", (e) => e.preventDefault());
      b.addEventListener("click", (e) => { e.stopPropagation(); act(); });
      return b;
    };
    const m = cur.match(/^(-?)([^\s:]*)$/);
    const neg = Boolean(m && m[1]);
    const p = norm(m ? m[2] : "");
    const nodes = [];
    const sc = el("div", "gh-ac-scroll pw-ac-240");
    fields.filter((f) => !p || norm(colLabel(f.colKey)).includes(p) || f.token.includes(p))
      .forEach((f) => sc.appendChild(acRow(ico("f-" + f.colKey, 15), colLabel(f.colKey), (neg ? "-" : "") + f.token + ":", () => replace((neg ? "-" : "") + f.token + ":"))));
    if (sc.childNodes.length) nodes.push(sc);
    else if (cur) nodes.push(el("div", "pw-ac-hint", t("Office_EnterToFilter", cur)));
    if (!nodes.length) return;
    openPopover(box, nodes, {
      markAnchor: false,
      place: (pop) => {
        const r = box.getBoundingClientRect();
        pop.style.setProperty("min-width", "296px");
        pop.style.setProperty("left", Math.max(8, Math.min(r.left, window.innerWidth - pop.offsetWidth - 8)) + "px");
        pop.style.setProperty("top", r.bottom + 4 + "px");
      }
    });
    $("sharedPopover").dataset.popKind = "arch-filter-ac";
  }
  const acOpen = () => popoverOpen() && $("sharedPopover").dataset.popKind === "arch-filter-ac";
  function setAcFocus(i) {
    const rowsEls = $("sharedPopover").querySelectorAll(".gh-ac-row");
    if (!rowsEls.length) return;
    acIdx = (i + rowsEls.length) % rowsEls.length;
    rowsEls.forEach((n, k) => n.classList.toggle("is-focus", k === acIdx));
    rowsEls[acIdx].scrollIntoView({ block: "nearest" });
  }

  input.addEventListener("input", () => {
    clearFilterError();
    saveActiveTabState();
    if ($("archDetailSearchClear")) $("archDetailSearchClear").classList.toggle("hidden", !tokens.length && !input.value);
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
      saveActiveTabState();
      if ($("archDetailSearchClear")) $("archDetailSearchClear").classList.toggle("hidden", !tokens.length);
      wrap.focus({ preventScroll: true });
    } else if (e.key === "Backspace" && !input.value && tokens.length) {
      e.preventDefault();
      removeToken(tokens.length - 1);
    }
  });
  if ($("archDetailSearchClear")) $("archDetailSearchClear").addEventListener("click", (e) => { e.stopPropagation(); input.value = ""; clearFilterError(); closePopover(); setTokens([]); });
  if ($("archDetailClearSorts")) $("archDetailClearSorts").addEventListener("click", (e) => { e.stopPropagation(); table.clearSorts(); });
  if ($("archDetailClearGroup")) $("archDetailClearGroup").addEventListener("click", (e) => { e.stopPropagation(); table.setGroup(null); });
  if ($("archDetailFilterExpandBtn")) {
    $("archDetailFilterExpandBtn").addEventListener("click", (e) => {
      e.stopPropagation();
      const on = !box.classList.contains("is-expanded");
      box.classList.toggle("is-expanded", on);
      e.currentTarget.classList.toggle("active", on);
      e.currentTarget.setAttribute("aria-expanded", String(on));
    });
  }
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
  const listTable = createSimpleTable({ wrap: $("archListTableWrap"), table: $("archListTable"), redraw: () => renderArchiveList() });
  function renderArchiveList() {
    const colsDef = [
      { key: "file", label: t("Arch_ColFile"), width: 225, text: (a) => a.file },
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
        const isSel = listSel.has(a.archive_id);
        const tr = el("tr", isSel ? "selected" : "");
        tr.dataset.archiveId = a.archive_id;
        tr.tabIndex = 0;
        tr.setAttribute("aria-selected", String(isSel));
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

        tr.addEventListener("click", (e) => {
          if (e.ctrlKey || e.metaKey) {
            if (listSel.has(a.archive_id)) listSel.delete(a.archive_id); else listSel.add(a.archive_id);
          } else {
            listSel.clear();
            listSel.add(a.archive_id);
          }
          renderArchiveList();
        });
        tr.addEventListener("dblclick", () => openArchiveTab(a.archive_id, true));
        tr.addEventListener("keydown", (e) => {
          if (e.key === "Enter") { e.preventDefault(); openArchiveTab(a.archive_id, true); }
        });
        tb.appendChild(tr);
      });
    }
    listTable.done();

    const bar = $("archListBottomBar");
    const batch = $("archBatchActions");
    const showBatch = listSel.size > 0;
    bar.classList.toggle("hidden", !showBatch);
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

  function renderArchiveDetail() {
    const pane = $("archDetailPane");
    const ar = activeArchive();
    if (!pane) return;
    pane.classList.toggle("hidden", !ar || !app.layout.inspectorDocked);
    pane.style.setProperty("width", app.layout.rightDockW + "px");
    if (!ar) return;
    const titleHost = clear($("archDetailTitle"));
    const bodyHost = clear($("archDetailBody"));
    const detail = activeDetailId !== null && ar.details ? ar.details[String(activeDetailId)] : null;
    if (!detail || !detail.order) {
      delete pane.dataset.archiveId;
      delete pane.dataset.orderId;
      titleHost.appendChild(el("span", "rp-code pw-rp-muted", t("Panel_DetailTitle")));
      bodyHost.appendChild(el("div", "pw-empty-state pw-empty-top", t("Office_InspectorEmpty")));
      return;
    }
    const ord = detail.order;
    pane.dataset.archiveId = ar.archive_id;
    pane.dataset.orderId = String(ord.id);
    const row = ar.rows.find((r) => String(r.id) === String(ord.id)) || {};
    titleHost.appendChild(el("span", "rp-code num", ord.code));
    titleHost.appendChild(el("span", "cell-ver num", "v" + ord.file_version));
    titleHost.appendChild(badge(ord.status));

    // The rows of the inspector's read-only form, in its order.
    const addProp = (lblKey, val, cls) => {
      const r = el("div", "prop-row");
      r.appendChild(el("span", "prop-label", t(lblKey)));
      r.appendChild(typeof val === "object" && val ? val : el("span", "prop-val-static" + (cls ? " " + cls : ""), val || "\u2014"));
      bodyHost.appendChild(r);
    };
    const sep = () => bodyHost.appendChild(el("div", "rp-section-sep"));
    const hero = el("div", "rp-hero-row");
    hero.appendChild(el("span", "pw-rp-hero", ord.customer_name));
    hero.appendChild(el("span", "num pw-rp-area", ord.area_mm2 != null ? fmtAreaUnit(ord.area_mm2) : "\u2014"));
    bodyHost.appendChild(hero);
    addProp("Office_Col_Due", ord.expected_delivery_at ? fmtDateTime(ord.expected_delivery_at * 1000) : "", "num");
    addProp("Col_ReceivedDate", ord.received_date ? fmtDate(ord.received_date) : "", "num");
    addProp("Status_done", ord.done_at ? fmtDateTime(ord.done_at) : "", "num");
    sep();
    addProp("Col_Printer", ord.printer_name || ord.printer_code);
    addProp("Office_Material", ord.material_name);
    addProp("Office_DimsQty", ord.width_mm && ord.height_mm ? fmtDim(ord.width_mm) + " \u00d7 " + fmtDim(ord.height_mm) + " " + units.dim + " \u00b7 " + t("Col_Quantity") + " " + ord.quantity : "", "num");
    const chips = el("div", "pp-chips");
    (row.finishes || []).forEach((name) => chips.appendChild(el("span", "pp-chip active ro", name)));
    addProp("Col_PostProcesses", chips.childNodes.length ? chips : "");
    sep();
    addProp("Col_Performer", ord.performer_display_name || ord.performer_username);
    addProp("Kanban_Assignee", ord.assignee_display_name || ord.assignee_username);
    if (isManager() && ord.last_network_zone) addProp("Office_ZoneShort", zoneLabel(ord.last_network_zone));
    addProp("Detail_Notes", ord.notes, "pw-wrap");

    const events = Array.isArray(detail.events) ? detail.events : [];
    const sec = el("div", "rp-hist-section");
    sec.appendChild(el("div", "rp-hist-sec-title", t("Arch_DetailEvents", events.length)));
    const list = el("div", "rp-hist-list");
    if (!events.length) {
      list.appendChild(el("div", "rp-hist-empty", t("Office_HistNoEvents")));
    } else {
      events.forEach((ev) => {
        const txt = [ev.event_type, ev.actor_display_name || ev.actor_username, ev.reason_text || ev.reason_code].filter(Boolean).join(" \u00b7 ");
        list.appendChild(el("div", "rp-hist-item", txt));
      });
    }
    sec.appendChild(list);
    bodyHost.appendChild(sec);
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
    if (ar) {
      $("archListBottomBar").classList.add("hidden");
      table.render();
      if (!fitted) { fitted = true; table.autoFit(); }
      renderArchiveDetail();
    } else {
      $("archDetailPane").classList.add("hidden");
      renderArchiveList();
    }
  }

  async function load() {
    const gen = ++loadGen;
    const cap = await call("GET", EP.capabilities);
    if (gen !== loadGen) return;
    if (!cap.ok) {
      supported = false;
      archives = [];
      openIds = [];
      activeId = null;
      tabStates.clear();
      setNotice("archives-load", { tab: "archives", danger: true, text: errorText(cap) });
      render();
      return;
    }
    setNotice("archives-load", null);
    if (!cap.data || cap.data.supported !== true) {
      supported = false;
      archives = [];
      openIds = [];
      activeId = null;
      tabStates.clear();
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
        details: a.details || {}
      };
    });
    render();
  }

  $("archInspectorToggle").addEventListener("click", () => {
    app.layout.inspectorDocked = !app.layout.inspectorDocked;
    app.syncDocks();
    render();
  });
  app.syncDocks(); // gives the new toggle its tip and state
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
    applyLayout,
    table
  };
}
