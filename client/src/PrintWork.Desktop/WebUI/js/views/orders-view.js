// "Lenh san xuat" view: 20-column windowed table, GitHub-style filter bar (gh-filter-engine.js), scope, columns, batch bar, export.
import { API, $, t, el, ico, clear, call, errorText, store, badge, isOverdue, loadOrders, scopeBounds, fmtDate, areaNum, fmtAreaUnit, fmtDim, dimsMm, units, areaUnitText, STATUS_META } from "../core/store.js";
import { createTable } from "../core/table-controller.js";
import { openPopover, closePopover, popoverOpen, popItem, popTitle, popSep, showToast } from "../core/confirm-modal.js";
import { setNotice, partialNotice } from "../core/notice-bar.js";
import { openMenu, announce } from "../core/popover-menu.js";
import { saveLayout as saveLayoutPart } from "../core/ui-layout.js";
import { openCalendar } from "../core/pw-calendar-widget.js";
import { ORDER_FILTER_FIELDS, compile, serialize } from "../gh-filter-engine.js";
import { createBatchBar } from "./orders-batch.js";
import { createRowEditor } from "./orders-edit.js";
import { openFilterEditor } from "./orders-filter-editor.js";
import { openColumnMenu, openGroupMenu, openColumnPicker, openUnitsPopover, syncUnitsLabel, norm } from "./orders-menus.js";

// Mockup DEFAULT_ORDERS_COLS (order, widths, default visibility).
const COLS = [
  ["code", "Col_Code", 122, true, true], ["version", "Col_FileVersion", 84, true], ["customer", "Col_Customer", 164, true],
  ["status", "Col_Status", 122, true], ["printer", "Col_Printer", 128, true], ["material", "Col_Material", 154, true],
  ["performer", "Col_Performer", 118, true], ["area", "Kpi_TotalAreaShort", 120, true, false, true], ["due", "Office_Col_Due", 128, true],
  ["seenAt", "Office_Col_SeenAt", 144, true], ["zone", "Col_LastNetworkZone", 148, true], ["received", "Col_ReceivedDate", 102, false],
  ["doneAt", "Col_DoneAt", 152, false], ["dims", "Col_Dimensions", 128, false], ["qty", "Detail_Quantity", 86, false, false, true],
  ["finishes", "Col_PostProcesses", 156, false], ["assignee", "Kanban_Assignee", 118, false], ["ds923", "Office_Col_Ds923", 118, false],
  ["ds918", "Office_Col_Ds918", 128, false], ["note", "Detail_Notes", 180, false]
];
const READ_ONLY = new Set(["code", "version", "area", "doneAt", "assignee", "ds923", "ds918", "seenAt", "zone"]);
const LABEL_KEY = Object.fromEntries(COLS.map((c) => [c[0], c[1]]));
export const colLabel = (key) => t(LABEL_KEY[key] || key);
// The header names the area unit; the filter bar and the menus use the plain column name.
const headLabel = (c) => (c.key === "area" ? t("Office_AreaColUnit", colLabel("area"), areaUnitText()) : colLabel(c.key));
const ZONE_KEYS = { office_lan: "Zone_office_lan", workshop_lan: "Zone_workshop_lan", external_internet: "Zone_external_internet" };
const NAS_KEYS = { in_dropzone: "Nas_in_dropzone", syncing: "Nas_syncing", ready: "Nas_ready", cleaned_or_missing: "Nas_cleaned_or_missing", probe_unavailable: "Nas_probe_unavailable" };
export const nasLabel = (v) => (v && NAS_KEYS[v] ? t(NAS_KEYS[v]) : v || "\u2014");
export const zoneLabel = (v) => (v && ZONE_KEYS[v] ? t(ZONE_KEYS[v]) : v || "\u2014");
const SCOPES = ["today", "current_week", "current_month", "current_quarter", "all_server"];
const SCOPE_KEYS = { today: "FilterOp_Today", current_week: "Office_Scope_Week", current_month: "Office_Scope_Month", current_quarter: "Office_Scope_Quarter", all_server: "Filter_All", custom: "Office_Scope_Custom" };
const ERR_KEYS = ["bad_escape", "bad_operator", "invalid_date", "invalid_number", "invalid_range", "invalid_value", "missing_value", "unclosed_quote", "unknown_field", "unquoted_paren"];

// Distinct filter values of one field with their row counts (raw keys, as the filter engine compares them).
function valueCounts(colKey) {
  const counts = new Map();
  store.rows.forEach((r) => {
    const v = colKey === "version" ? "v" + r.version_sort : r[colKey];
    (Array.isArray(v) ? v : [v]).forEach((x) => { if (x !== null && x !== undefined && x !== "") counts.set(String(x), (counts.get(String(x)) || 0) + 1); });
  });
  return counts;
}
const valueLabel = (colKey, v) => (colKey === "status" && STATUS_META[v] ? t(STATUS_META[v].key) : colKey === "zone" ? zoneLabel(v) : colKey === "ds923" || colKey === "ds918" ? nasLabel(v) : colKey === "version" && /^\d+$/.test(v) ? "v" + v : v);

export function initOrders(app) {
  const cols = COLS.map(([key, , width, visible, frozen, right]) => ({ key, width, visible, frozen: Boolean(frozen), right: Boolean(right) }));
  const isManager = () => store.user && store.user.role === "manager";
  const isOperator = () => store.user && store.user.role === "operator";
  if (!isManager()) cols.splice(cols.findIndex((c) => c.key === "zone"), 1);
  let tokens = [];
  let scope = "current_week";
  let custom = null;
  let shown = null; // {scope, custom} of the rows on screen
  let loadError = "";
  let selected = [];
  let acActions = [];
  let acIdx = -1;
  const input = $("ordersSearch");
  const box = $("ordersFilterBox");

  const wrap = $("ordersTableWrap");
  const statusKeys = Object.keys(STATUS_META);

  const table = createTable({
    wrap, table: $("ordersTable"), thead: $("ordersThead"), tbody: $("ordersTbody"), marquee: $("marqueeBox"), cols,
    rowId: (r) => r.id,
    label: headLabel,
    gridLabel: t("Tab_Orders"),
    filteredKeys: () => new Set(tokens.filter((tk) => tk.kind === "field").map((tk) => tk.colKey)),
    readOnlyCols: READ_ONLY,
    emptyText: () => loadError || t("Office_EmptyOrders"),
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
    onSelect: (ids, anchorId, live) => {
      selected = ids;
      batch.render(ids);
      syncExportBadge();
      if (!live) app.views.inspector.showFor(ids);
    },
    // Double click or Enter pins the detail and, where the order can still change, edits the row at that cell.
    onOpen: (row, colKey) => {
      app.pinInspector();
      app.views.inspector.showFor([row.id], { pinned: true });
      if (editor.canEdit(row)) editor.start(row, READ_ONLY.has(colKey) ? "customer" : colKey);
    },
    onHeaderMenu: (col, btn) => openColumnMenu(menus, col, btn),
    onColumnFilter: (col, btn) => openColumnFilter(col, btn),
    onGroupMenu: (group, btn) => openGroupMenu(menus, group, btn),
    onSort: syncBarButtons,
    onLayout: () => saveLayout(),
    onBeforeChange: () => editor.commit()
  });
  const editor = createRowEditor({
    table, label: colLabel, isManager,
    focusTable: () => wrap.focus({ preventScroll: true }),
    onSaved: (id) => app.views.inspector.touched([id]), // the row itself came with the answer
    onStale: (id) => { reload(); app.views.inspector.touched([id]); }
  });
  const batch = createBatchBar({ bar: $("ordersBatchActions"), table, wrap, reload, isManager, isOperator, locked: () => notApplied });
  const menus = {
    table, cols, wrap, label: (c) => colLabel(c.key),
    openFilter: (col, btn) => openColumnFilter(col, btn),
    saveLayout: () => saveLayout(),
    setVisible: (c, on) => {
      table.setVisible(c.key, on);
      setTokens(tokens); // free text searches the visible columns only
    },
    resetColumns: () => {
      defaultColumns();
      table.render();
      table.autoFit();
      setTokens(tokens);
      saveLayout();
    }
  };

  // ---------- Layout of the signed-in account (spec section 4): columns of this table, and the display units ----------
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
    if (["mm", "cm", "m"].indexOf(data.display_dim_unit) >= 0) units.dim = data.display_dim_unit;
    if (["m2", "cm2"].indexOf(data.display_area_unit) >= 0) units.area = data.display_area_unit;
    syncUnitsLabel();
    store.emit("units");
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
    setTokens(tokens); // free text searches the visible columns only
    fitOnce();
  }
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
      case "dims": return dimsMm(r) ? dimsMm(r).map(fmtDim).join("\u00d7") + " " + units.dim : r.dims || "";
      case "qty": return r.qty === null || r.qty === undefined ? "" : String(r.qty);
      case "finishes": return (r.finishes || []).join(", ");
      case "ds923": case "ds918": return nasLabel(r[key]);
      case "zone": return zoneLabel(r.zone);
      default: return r[key] || "";
    }
  }
  const CELL_CLASS = {
    code: "cell-code num", customer: "cell-primary", printer: "cell-secondary", material: "cell-secondary", performer: "cell-secondary", assignee: "cell-secondary",
    area: "num cell-primary", received: "num cell-muted", doneAt: "num cell-muted", seenAt: "num cell-muted", dims: "num cell-secondary", qty: "num cell-primary",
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
  // People search and see the labels; the engine maps them to the row's keys.
  const labels = {
    status: Object.fromEntries(statusKeys.map((k) => [k, t(STATUS_META[k].key)])),
    zone: Object.fromEntries(Object.keys(ZONE_KEYS).map((k) => [k, zoneLabel(k)])),
    ds923: Object.fromEntries(Object.keys(NAS_KEYS).map((k) => [k, nasLabel(k)])),
    ds918: Object.fromEntries(Object.keys(NAS_KEYS).map((k) => [k, nasLabel(k)]))
  };
  const compileOpts = () => ({ todayIso: store.todayIso, actor: store.user, labels, visibleFields: cols.filter((c) => c.visible).map((c) => c.key) });
  const compileFilter = (query) => compile(query, compileOpts());
  let compiled = compileFilter("");
  const matchAt = (i) => compiled.matches(store.rows[i]);
  function applyFilter(newRows) {
    if (newRows) table.setRows(store.rows, matchAt); else table.setMatch(matchAt);
    box.dataset.resultCount = String(table.view.length);
    syncExportBadge();
  }
  function setTokens(next) {
    tokens = next;
    compiled = compileFilter(serialize(tokens));
    renderChips();
    applyFilter(false);
  }

  function showFilterError(code, offset) {
    box.classList.add("is-error");
    box.dataset.errorCode = code;
    box.dataset.errorOffset = String(offset);
    const msg = t(ERR_KEYS.indexOf(code) >= 0 ? "Office_FilterErr_" + code : "Office_FilterErr_invalid_value");
    const line = el("div", "gh-filter-err");
    line.id = "ordersFilterError";
    line.setAttribute("role", "alert");
    line.appendChild(ico("ban", 13));
    line.appendChild(el("span", null, t("Office_FilterErrAt", msg, offset + 1)));
    openPopover(box, line, { minWidth: box.offsetWidth, markAnchor: false });
  }
  // From a refused query until it is fixed or dropped the table still shows the condition before it: nothing may leave on it.
  let notApplied = false;
  function setNotApplied(on) {
    if (on === notApplied) return;
    notApplied = on;
    setNotice("orders-filter", on ? { tab: "orders", danger: true, text: t("Office_FilterNotApplied") } : null);
    syncExportBadge();
    batch.render(selected);
  }
  function clearFilterError() {
    box.classList.remove("is-error");
    delete box.dataset.errorCode;
    delete box.dataset.errorOffset;
  }

  // Commits the typed text: whole query (chips + input) recompiles; error offset is reported within the input.
  function commitInput() {
    const typed = input.value.trim();
    if (!typed) { setNotApplied(false); closePopover(); return; }
    const head = serialize(tokens);
    const res = compileFilter(head ? head + " " + typed : typed);
    if (!res.ok) {
      const base = head ? head.length + 1 : 0;
      const raw = input.value;
      const lead = raw.length - raw.trimStart().length;
      showFilterError(res.code, Math.max(0, res.offset - base + lead));
      setNotApplied(true);
      return;
    }
    clearFilterError();
    setNotApplied(false);
    input.value = "";
    closePopover();
    setTokens(res.tokens);
  }

  function renderChips() {
    const host = clear($("ordersFilterChips"));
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
            // A typed key ("draft") reads as its label; the query keeps the key.
            const label = v.mode === "exact" ? valueLabel(tk.colKey, v.value) : v.mode === "contains" && labels[tk.colKey] && labels[tk.colKey][norm(v.value)];
            vals.appendChild(el("span", /^@/.test(shown) ? "gh-fchip-const" : null, label || shown));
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
          if (e.detail < 2) clickTimer = setTimeout(() => editFilter(tk.colKey, idx, chip, input), 190); // a double click edits the text instead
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
    $("ordersSearchClear").classList.toggle("hidden", !tokens.length && !input.value);
    syncBarButtons();
  }
  function syncBarButtons() {
    $("ordersClearSorts").classList.toggle("hidden", !table.sorts.length);
    clearGroup.classList.toggle("hidden", !table.groupBy);
  }
  function removeToken(idx) {
    const next = tokens.slice();
    next.splice(idx, 1);
    // Drop operators left dangling at the edges or doubled.
    const clean = next.filter((tk, i, arr) => tk.kind !== "op" || (i > 0 && i < arr.length - 1 && arr[i - 1].kind !== "op"));
    setTokens(clean);
  }

  // ---------- Suggestions (three modes of the mockup: no:/has:, field values, operators + fields) ----------
  const allowedFields = () => {
    const vis = new Set(cols.filter((c) => c.visible).map((c) => c.key));
    return ORDER_FILTER_FIELDS.filter((f) => vis.has(f.colKey) && (!f.managerOnly || isManager()));
  };
  function acRow(iconNode, label, syntax, act, trailing) {
    const b = el("button", "gh-ac-row");
    b.type = "button";
    b.dataset.acI = String(acActions.length);
    b.id = "ordersAc" + acActions.length;
    b.setAttribute("role", "option");
    b.tabIndex = -1; // the input keeps the focus and names the current row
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
  function dot(status) {
    const d = el("span", "gh-ac-dot");
    d.style.setProperty("background", "var(" + (STATUS_META[status] ? STATUS_META[status].ink : "--ink-muted") + ")");
    return d;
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
    const mVal = cur.match(/^(-?)([a-z0-9_]+):((?:(?:=?"[^"]*"|[^\s,]+)\s*,\s*)*)("[^"]*|[^\s",]*)$/i);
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
      const prev = new Set(prevRaw.split(",").map((x) => norm(x.replace(/["=]/g, "").trim())).filter(Boolean));
      // A name is picked whole: "Decal 30" must not bring "Decal 300", and brackets need the quotes. Keys and versions are whole already.
      const exact = (v) => (labels[f.colKey] || f.colKey === "version" ? v : "=\"" + v.replace(/[\\"]/g, "\\$&") + "\"");
      const pick = (v, space) => replace((neg ? "-" : "") + f.token + ":" + prevRaw + v + (space === false ? "" : " "));
      const presets = [];
      if (f.meRoles && store.user && f.meRoles.indexOf(store.user.role) >= 0) presets.push([ico("user-check", 15), t("Office_Me", store.user.display_name || store.user.username), "@me", () => pick("@me")]);
      if (f.valueType === "date") {
        presets.push([ico("calendar", 15), t("Office_TodayWithDate", fmtDate(store.todayIso)), "@today", () => pick("@today")]);
        presets.push([ico("calendar", 15), t("Office_Scope_Week"), "@week", () => pick("@week")]);
        presets.push([ico("calendar", 15), t("Office_Overdue"), "<@today", () => pick("<@today")]);
        presets.push([ico("move-horizontal", 15), t("FilterOp_Last7Days"), ">=@today-7", () => pick(">=@today-7")]);
        presets.push([ico("move-horizontal", 15), t("Office_Next7Days"), "@today..@today+7", () => pick("@today..@today+7")]);
      } else if (f.valueType === "number") {
        [[">10", "hash"], [">=15", "hash"], ["<10", "hash"], ["<=20", "hash"], ["10..30", "move-horizontal"]]
          .forEach(([sym, ic]) => presets.push([ico(ic, 15), sym, sym, () => pick(sym)]));
      } else if (f.valueType === "text") {
        presets.push([ico("text", 15), t("Office_Wildcard"), "*", () => pick("*", false)]);
      }
      if (!prev.size) {
        presets.push([ico("circle-slash", 15), t("Office_NoData"), "no:" + f.token, () => replace("no:" + f.token + " ")]);
        presets.push([ico("type", 15), t("Office_HasData"), "has:" + f.token, () => replace("has:" + f.token + " ")]);
      }
      const counts = f.showValueList ? valueCounts(f.colKey) : new Map();
      const vals = Array.from(counts.keys()).filter((v) => !prev.has(norm(v)) && (!partial || norm(v).includes(partial) || norm(valueLabel(f.colKey, v)).includes(partial)))
        .sort((a, b) => String(valueLabel(f.colKey, a)).localeCompare(String(valueLabel(f.colKey, b)), "vi"));
      const shownPresets = presets.filter((p) => !partial || norm(p[1]).includes(partial) || String(p[2]).toLowerCase().includes(partial));
      const title = popTitle((neg ? t("Office_Exclude") + " \u00b7 " : "") + colLabel(f.colKey));
      nodes.push(title);
      const valRows = vals.map((v) => acRow(f.colKey === "status" ? dot(v) : ico("f-" + f.colKey, 15), valueLabel(f.colKey, v), null, () => pick(exact(v)), counts.get(v)));
      const presetRows = shownPresets.map((p) => acRow(p[0], p[1], p[2], p[3]));
      if (presetRows.length && valRows.length) {
        const pinned = el("div", "gh-ac-pinned");
        presetRows.forEach((n) => pinned.appendChild(n));
        nodes.push(pinned, popSep());
      }
      const rows = presetRows.length && valRows.length ? valRows : presetRows.concat(valRows);
      if (rows.length) {
        const sc = el("div", "gh-ac-scroll " + (presetRows.length && valRows.length ? "pw-ac-180" : "pw-ac-240"));
        rows.forEach((n) => sc.appendChild(n));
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
    const pop = $("sharedPopover");
    openPopover(box, nodes, {
      markAnchor: false,
      onClose: () => {
        delete pop.dataset.popKind;
        pop.removeAttribute("role");
        pop.removeAttribute("aria-label");
        input.setAttribute("aria-expanded", "false");
        input.removeAttribute("aria-activedescendant");
      },
      place: (pop) => {
        const r = box.getBoundingClientRect();
        pop.style.setProperty("min-width", "296px");
        pop.style.setProperty("left", Math.max(8, Math.min(r.left, window.innerWidth - pop.offsetWidth - 8)) + "px");
        pop.style.setProperty("top", r.bottom + 4 + "px");
      }
    });
    pop.dataset.popKind = "filter-ac";
    pop.setAttribute("role", "listbox");
    pop.setAttribute("aria-label", t("Office_FilterPlaceholder"));
    input.setAttribute("aria-expanded", "true");
    announce(t("Office_SuggestCount", acActions.length));
  }
  function setAcFocus(i) {
    const rowsEls = $("sharedPopover").querySelectorAll(".gh-ac-row");
    if (!rowsEls.length) return;
    acIdx = (i + rowsEls.length) % rowsEls.length;
    rowsEls.forEach((n, k) => n.classList.toggle("is-focus", k === acIdx));
    rowsEls.forEach((n, k) => n.setAttribute("aria-selected", String(k === acIdx)));
    input.setAttribute("aria-activedescendant", rowsEls[acIdx].id);
    rowsEls[acIdx].scrollIntoView({ block: "nearest" });
  }
  const acOpen = () => popoverOpen() && $("sharedPopover").dataset.popKind === "filter-ac";

  input.addEventListener("focus", () => { if (!popoverOpen()) openSuggestions(); });
  input.addEventListener("input", () => {
    clearFilterError();
    if (!input.value) setNotApplied(false);
    $("ordersSearchClear").classList.toggle("hidden", !tokens.length && !input.value);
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
      } else if (acOpen()) closePopover(); // Tab goes on to the next control
    } else if (e.key === "Escape") {
      // Esc cancels the uncommitted text and hands focus back to the table.
      e.preventDefault();
      e.stopPropagation();
      input.value = "";
      clearFilterError();
      setNotApplied(false);
      closePopover();
      $("ordersSearchClear").classList.toggle("hidden", !tokens.length);
      $("ordersTableWrap").focus({ preventScroll: true });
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
  $("ordersSearchClear").addEventListener("click", (e) => {
    e.stopPropagation();
    input.value = "";
    clearFilterError();
    setNotApplied(false);
    closePopover();
    setTokens([]);
  });
  $("ordersClearSorts").addEventListener("click", (e) => { e.stopPropagation(); table.clearSorts(); });
  const clearGroup = el("button", "gh-bar-clear-btn hidden");
  clearGroup.type = "button";
  clearGroup.id = "ordersClearGroup";
  clearGroup.dataset.tip = t("Office_ClearGroup");
  clearGroup.setAttribute("aria-label", clearGroup.dataset.tip);
  clearGroup.appendChild(ico("list-x", 13));
  clearGroup.addEventListener("click", (e) => { e.stopPropagation(); table.setGroup(null); });
  $("ordersClearSorts").parentNode.insertBefore(clearGroup, $("ordersClearSorts"));
  $("ordersFilterExpandBtn").addEventListener("click", (e) => {
    e.stopPropagation();
    const on = !box.classList.contains("is-expanded");
    box.classList.toggle("is-expanded", on);
    e.currentTarget.classList.toggle("active", on);
    e.currentTarget.setAttribute("aria-expanded", String(on));
  });

  // ---------- Header menu, columns, scope ----------
  // The funnel edits the column's condition in the bar, or adds one; there is no second, hidden filter state.
  function openColumnFilter(col, anchor) {
    const at = tokens.findIndex((tk) => tk.kind === "field" && tk.colKey === col.key);
    editFilter(col.key, at, anchor, wrap);
  }
  function editFilter(colKey, at, anchor, returnTo) {
    const field = ORDER_FILTER_FIELDS.find((x) => x.colKey === colKey);
    openFilterEditor(anchor, {
      field, returnTo,
      label: colLabel(colKey),
      token: at >= 0 ? tokens[at] : null,
      values: Array.from(field.showValueList ? valueCounts(colKey) : [], ([value, count]) => ({ value, count, label: valueLabel(colKey, value) })).sort((a, b) => a.label.localeCompare(b.label, "vi")),
      compileOpts: compileOpts(),
      onApply: (tk) => setTokens(at >= 0 ? tokens.map((x, i) => (i === at ? tk : x)) : tokens.length ? tokens.concat([{ kind: "op", op: "AND" }, tk]) : [tk]),
      onRemove: () => removeToken(at)
    });
  }
  $("ordersColsBtn").setAttribute("aria-expanded", "false");
  $("ordersColsBtn").addEventListener("click", (e) => { e.stopPropagation(); openColumnPicker(menus, e.currentTarget); });

  $("unitsBtn").setAttribute("aria-expanded", "false");
  $("unitsBtn").addEventListener("click", (e) => {
    e.stopPropagation();
    openUnitsPopover(e.currentTarget, () => {
      table.render();
      store.emit("units");
      saveLayoutPart("units", () => ({ patch: { display_dim_unit: units.dim, display_area_unit: units.area } }));
    });
  });
  syncUnitsLabel();

  const scopeText = (p) => (p.scope === "custom" ? fmtDate(p.custom.from) + " \u2013 " + fmtDate(p.custom.through) : t(SCOPE_KEYS[p.scope]));
  function setScope(p) {
    ({ scope, custom } = p);
    $("ordersScopeLabel").textContent = scopeText(p);
  }
  $("ordersScopeBtn").addEventListener("click", (e) => {
    e.stopPropagation();
    const btn = e.currentTarget;
    if (btn.classList.contains("is-open")) { closePopover(); return; }
    const items = [popTitle(t("Office_Scope"))];
    SCOPES.forEach((s) => {
      const b = scopeBounds(s, store.todayIso, null);
      const item = popItem(t(SCOPE_KEYS[s]), {
        active: scope === s,
        desc: b ? (b[0] === b[1] ? fmtDate(b[0]) : fmtDate(b[0]) + " \u2013 " + fmtDate(b[1])) : t("Office_Scope_AllDesc"),
        onClick: () => { closePopover(); setScope({ scope: s, custom }); reload(); }
      });
      item.dataset.scope = s;
      items.push(item);
    });
    items.push(popSep(), popTitle(t("Office_Scope_Custom")));
    const range = custom || { from: scopeBounds("current_month", store.todayIso)[0], through: store.todayIso };
    const row = el("div", "pw-scope-range");
    const mk = (key, labelKey) => {
      const d = el("button", "pw-date-btn num", fmtDate(range[key]));
      d.type = "button";
      d.setAttribute("aria-label", t(labelKey));
      d.addEventListener("click", (ev) => {
        ev.stopPropagation();
        openCalendar(d, range[key], (iso) => { if (iso) { range[key] = iso; d.textContent = fmtDate(iso); } }, { todayIso: store.todayIso, focus: true });
      });
      return d;
    };
    row.appendChild(mk("from", "Statistics_FromDate"));
    row.appendChild(el("span", "cell-muted", "\u2013"));
    row.appendChild(mk("through", "Statistics_ThroughDate"));
    const apply = el("button", "btn btn-primary", t("Filter_Apply"));
    apply.type = "button";
    apply.addEventListener("click", (ev) => {
      ev.stopPropagation();
      if (range.from > range.through) { showToast(t("Office_RangeInvalid")); return; }
      closePopover();
      setScope({ scope: "custom", custom: { from: range.from, through: range.through } });
      reload();
    });
    row.appendChild(apply);
    items.push(row);
    openMenu(btn, items, { minWidth: 280, alignRight: true, role: "dialog", arrows: true, label: t("Office_Scope"), focus: ".pop-item.active" });
  });

  // ---------- Export ----------
  function syncExportBadge() {
    const n = selected.length;
    const badgeEl = $("exportOrdersBadge");
    badgeEl.textContent = String(n);
    badgeEl.classList.toggle("hidden", n <= 0);
    const btn = $("exportOrdersBtn");
    btn.disabled = notApplied || !store.loadId || !table.view.length;
    btn.dataset.tip = t(notApplied ? "Office_ExportFilterError" : store.loadId ? (table.view.length ? "Office_ExportTip" : "Office_ExportEmpty") : store.truncated ? "Office_ExportTruncated" : "Office_ExportUnsynced");
  }
  $("exportOrdersBtn").addEventListener("click", async () => {
    const view = table.view;
    const sel = new Set(selected);
    const res = await call("POST", API.exportXlsx, {
      load_id: store.loadId,
      scope: sel.size ? "selection" : "filtered",
      rows: view.map((r) => ({ id: r.id, revision: r.revision })),
      selected_ids: view.filter((r) => sel.has(r.id)).map((r) => r.id),
      columns: cols.filter((c) => c.visible).map((c) => c.key)
    });
    if (!res.ok) showToast(errorText(res));
    else if (res.data.saved) showToast(t("Office_ExportSaved"));
    if (res.status === 409) reload(); // stale_view: the table is behind Core
  });

  async function reload() {
    delete wrap.dataset.loadedScope;
    const want = { scope, custom };
    const loading = loadOrders(scope === "all_server" ? "all" : scope, custom);
    syncExportBadge();
    const res = await loading;
    if (!res) return;
    if (res.ok) {
      shown = want;
      wrap.dataset.loadedScope = scope; // read by the QA interaction suite
      setNotice("orders-load", null);
      return;
    }
    loadError = errorText(res);
    if (shown) setScope(shown); // the label always names the rows under it
    else table.render();
    syncExportBadge();
    setNotice("orders-load", {
      tab: "orders", danger: true, text: t("Office_LoadFailed", scopeText(want)),
      detail: loadError + (shown ? " " + t("Office_LoadKept", scopeText(shown)) : ""),
      actions: [[t("Update_Retry"), () => { setScope(want); reload(); }]]
    });
  }
  // The engine normalizes each cell on first use (50-95 ms for 2,000 rows), so that happens in idle slices, not under the first keystroke.
  function warmFilter() {
    const rows = store.rows;
    const probe = compileFilter("\"\u0001\"");
    let at = 0;
    const slice = (idle) => {
      if (rows !== store.rows) return;
      while (at < rows.length && idle.timeRemaining() > 2) probe.matches(rows[at++]);
      if (at < rows.length) requestIdleCallback(slice);
    };
    requestIdleCallback(slice);
  }
  store.on("rows", () => {
    loadError = "";
    partialNotice("orders", store, reload);
    applyFilter(true);
    batch.render(selected);
    warmFilter();
    fitOnce();
  });

  store.on("today", () => {
    compiled = compileFilter(serialize(tokens)); // @today and @week
    reload();
  });
  setScope({ scope, custom });
  renderChips();
  applyLayout(app.savedLayout);
  if (!isOperator()) batch.syncDuplicates();
  return {
    render: () => table.render(),
    reload,
    applyLayout,
    unsaved: editor.unsaved,
    duplicateOne: batch.duplicateOne,
    duplicatesReplayed: batch.replayed,
    selectedIds: () => selected.slice(),
    table
  };
}
