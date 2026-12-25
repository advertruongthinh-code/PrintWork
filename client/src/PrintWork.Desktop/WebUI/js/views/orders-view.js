// "Lenh san xuat" view: 20-column windowed table, GitHub-style filter bar (gh-filter-engine.js), scope, columns, batch bar, export.
import { API, $, t, el, ico, clear, call, errorText, store, badge, isOverdue, loadOrders, scopeBounds, fmtDate, STATUS_META } from "../core/store.js";
import { createTable } from "../core/table-controller.js";
import { openPopover, closePopover, popoverOpen, popItem, popTitle, popSep, showToast, requestConfirm } from "../core/confirm-modal.js";
import { openCalendar } from "../core/pw-calendar-widget.js";
import { ORDER_FILTER_FIELDS, compile, serialize, normalizeVietnamese } from "../gh-filter-engine.js";

// Mockup DEFAULT_ORDERS_COLS (order, widths, default visibility).
const COLS = [
  ["code", "Col_Code", 122, true, true], ["version", "Col_FileVersion", 84, true], ["customer", "Col_Customer", 164, true],
  ["status", "Col_Status", 122, true], ["printer", "Col_Printer", 128, true], ["material", "Col_Material", 154, true],
  ["performer", "Col_Performer", 118, true], ["area", "Office_Col_Area", 120, true, false, true], ["due", "Office_Col_Due", 128, true],
  ["seenAt", "Office_Col_SeenAt", 144, true], ["zone", "Col_LastNetworkZone", 148, true], ["received", "Col_ReceivedDate", 102, false],
  ["doneAt", "Col_DoneAt", 152, false], ["dims", "Col_Dimensions", 128, false], ["qty", "Detail_Quantity", 86, false, false, true],
  ["finishes", "Col_PostProcesses", 156, false], ["assignee", "Office_Col_Assignee", 118, false], ["ds923", "Office_Col_Ds923", 118, false],
  ["ds918", "Office_Col_Ds918", 128, false], ["note", "Detail_Notes", 180, false]
];
const READ_ONLY = new Set(["code", "version", "area", "doneAt", "assignee", "ds923", "ds918", "seenAt", "zone"]);
const LABEL_KEY = Object.fromEntries(COLS.map((c) => [c[0], c[1]]));
export const colLabel = (key) => t(LABEL_KEY[key] || key);
const ZONE_KEYS = { office_lan: "Zone_office_lan", workshop_lan: "Zone_workshop_lan", external_internet: "Zone_external_internet" };
const NAS_KEYS = { in_dropzone: "Nas_in_dropzone", syncing: "Nas_syncing", ready: "Nas_ready", cleaned_or_missing: "Nas_cleaned_or_missing", probe_unavailable: "Nas_probe_unavailable" };
export const nasLabel = (v) => (v && NAS_KEYS[v] ? t(NAS_KEYS[v]) : v || "\u2014");
export const zoneLabel = (v) => (v && ZONE_KEYS[v] ? t(ZONE_KEYS[v]) : v || "\u2014");
const SCOPES = ["today", "current_week", "current_month", "current_quarter", "all_server"];
const SCOPE_KEYS = { today: "FilterOp_Today", current_week: "Office_Scope_Week", current_month: "Office_Scope_Month", current_quarter: "Office_Scope_Quarter", all_server: "Filter_All", custom: "Office_Scope_Custom" };
const ERR_KEYS = ["bad_escape", "bad_operator", "invalid_date", "invalid_number", "invalid_range", "invalid_value", "missing_value", "unclosed_quote", "unknown_field"];

// Raw per-field values for the suggestion list (WebOrderRow keeps display text under the column keys).
function fieldValues(row, colKey) {
  if (colKey === "version") return row.version_sort > 0 ? ["v" + row.version_sort] : ["0"];
  if (colKey === "finishes") return row.finishes || [];
  const v = row[colKey];
  return v === null || v === undefined || v === "" ? [] : [String(v)];
}
const valueLabel = (colKey, v) => (colKey === "status" && STATUS_META[v] ? t(STATUS_META[v].key) : colKey === "zone" ? zoneLabel(v) : colKey === "ds923" || colKey === "ds918" ? nasLabel(v) : v);

export function initOrders(app) {
  const cols = COLS.map(([key, , width, visible, frozen, right]) => ({ key, width, visible, frozen: Boolean(frozen), right: Boolean(right) }));
  const isManager = () => store.user && store.user.role === "manager";
  const isOperator = () => store.user && store.user.role === "operator";
  if (!isManager()) cols.splice(cols.findIndex((c) => c.key === "zone"), 1);
  let tokens = [];
  let scope = "current_week";
  let custom = null;
  let selected = [];
  let acActions = [];
  let acIdx = -1;
  const input = $("ordersSearch");
  const box = $("ordersFilterBox");

  const table = createTable({
    wrap: $("ordersTableWrap"), table: $("ordersTable"), thead: $("ordersThead"), tbody: $("ordersTbody"), cols,
    rowId: (r) => r.id,
    label: (c) => colLabel(c.key),
    readOnlyCols: READ_ONLY,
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
      if (key === "status") return Object.keys(STATUS_META).indexOf(r.status);
      return r[key] === undefined ? null : r[key];
    },
    cell: renderCell,
    onSelect: (ids) => {
      selected = ids;
      renderBatchBar();
      syncExportBadge();
      app.views.inspector.showFor(ids);
    },
    onOpen: (row) => { app.pinInspector(); app.views.inspector.showFor([row.id], { pinned: true }); },
    onHeaderMenu: openHeaderMenu,
    onLayout: () => {}
  });

  function renderCell(r, c, td) {
    const muted = (text, cls) => { td.className += " " + (cls || "cell-muted"); td.textContent = text; };
    switch (c.key) {
      case "code": td.appendChild(el("span", "cell-code num", r.code)); break;
      case "version": td.className += " num " + (r.version_sort > 0 ? "cell-secondary" : "cell-muted"); td.textContent = r.version_sort > 0 ? "v" + r.version_sort : "\u2014"; break;
      case "customer": muted(r.customer || "", "cell-primary"); break;
      case "status": td.appendChild(badge(r.status)); break;
      case "printer": case "material": case "performer": case "assignee": muted(r[c.key] || "\u2014", "cell-secondary"); break;
      case "area": muted(r.area || "", "num cell-primary"); break;
      case "due": muted(r.due || "", "num " + (isOverdue(r, store.todayIso) ? "cell-overdue" : "cell-muted")); break;
      case "received": muted(r.received || "\u2014", "num cell-muted"); break;
      case "doneAt": muted(r.doneAt || "\u2014", "num cell-muted"); break;
      case "seenAt": muted(r.seenAt || "\u2014", "num cell-muted"); break;
      case "dims": muted(r.dims || "\u2014", "num cell-secondary"); break;
      case "qty": muted(r.qty === null || r.qty === undefined ? "" : String(r.qty), "num cell-primary"); break;
      case "finishes":
        if (r.finishes && r.finishes.length) {
          const box2 = el("div", "finish-chips-cell");
          r.finishes.forEach((f) => box2.appendChild(el("span", "finish-chip", f)));
          td.appendChild(box2);
        } else td.appendChild(el("span", "cell-muted", "\u2014"));
        break;
      case "ds923": case "ds918": muted(nasLabel(r[c.key]), "cell-secondary"); break;
      case "zone": muted(zoneLabel(r.zone), "cell-secondary"); break;
      case "note": muted(r.note || "\u2014"); break;
      default: break;
    }
  }

  // ---------- Filtering ----------
  const compileOpts = () => ({
    todayIso: store.todayIso,
    actor: store.user,
    visibleFields: cols.filter((c) => c.visible).map((c) => c.key)
  });
  // The single gh-filter-engine call site: compile options plus the WebOrderRow projection (store.filterRows,
  // built by store.toFilterRow). Rewire here once the engine projects WebOrderRow itself.
  function compileFilter(query) {
    const res = compile(query, compileOpts());
    if (!res.ok) return res;
    return { ok: true, tokens: res.tokens, matchAt: (i) => res.matches(store.filterRows[i]) };
  }
  // Recompiles the committed chips; a set that no longer compiles (e.g. a column was hidden) shows all rows.
  function recompile() {
    compiled = compileFilter(serialize(tokens));
    if (!compiled.ok) compiled = compileFilter("");
  }
  let compiled = compileFilter("");
  function applyFilter() {
    performance.mark("pw-filter:start");
    const src = store.rows;
    const out = [];
    for (let i = 0; i < src.length; i++) if (compiled.matchAt(i)) out.push(src[i]);
    performance.mark("pw-filter:end");
    performance.measure("pw-filter", "pw-filter:start", "pw-filter:end");
    table.setRows(out);
    box.dataset.resultCount = String(out.length);
    syncExportBadge();
  }
  function setTokens(next) {
    tokens = next;
    recompile();
    renderChips();
    applyFilter();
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
  function clearFilterError() {
    box.classList.remove("is-error");
    delete box.dataset.errorCode;
    delete box.dataset.errorOffset;
  }

  // Commits the typed text: whole query (chips + input) recompiles; error offset is reported within the input.
  function commitInput() {
    const typed = input.value.trim();
    if (!typed) { closePopover(); return; }
    const head = serialize(tokens);
    const res = compileFilter(head ? head + " " + typed : typed);
    if (!res.ok) {
      const base = head ? head.length + 1 : 0;
      const raw = input.value;
      const lead = raw.length - raw.trimStart().length;
      showFilterError(res.code, Math.max(0, res.offset - base + lead));
      return;
    }
    clearFilterError();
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
            vals.appendChild(el("span", /^@/.test(shown) ? "gh-fchip-const" : null, tk.colKey === "status" ? valueLabel("status", v.value) : shown));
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
      chip.addEventListener("dblclick", (e) => {
        e.stopPropagation();
        input.value = serialize([tk]) + (input.value ? " " + input.value : "");
        removeToken(idx);
        input.focus();
      });
      host.appendChild(chip);
    });
    input.placeholder = t(tokens.length ? "Office_FilterAddPlaceholder" : "Office_FilterPlaceholder");
    $("ordersSearchClear").classList.toggle("hidden", !tokens.length && !input.value);
    $("ordersClearSorts").classList.toggle("hidden", !table.sorts.length);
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
  const norm = (s) => normalizeVietnamese(String(s || "")).toLowerCase();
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
        presets.push([ico("calendar", 15), t("Office_Overdue"), "<@today", () => pick("<@today")]);
        presets.push([ico("move-horizontal", 15), t("Office_Last7Days"), ">=@today-7", () => pick(">=@today-7")]);
        presets.push([ico("move-horizontal", 15), t("Office_Next7Days"), "@today..@today+7", () => pick("@today..@today+7")]);
      } else if (f.valueType === "number") {
        [[">10", "hash"], [">=15", "hash"], ["<10", "hash"], ["<=20", "hash"], ["10..30", "move-horizontal"], ["20..*", "move-horizontal"]]
          .forEach(([sym, ic]) => presets.push([ico(ic, 15), sym, sym, () => pick(sym)]));
      } else if (f.valueType === "text") {
        presets.push([ico("text", 15), t("Office_Wildcard"), "*", () => pick("*", false)]);
      }
      if (!prev.size) {
        presets.push([ico("circle-slash", 15), t("Office_NoData"), "no:" + f.token, () => replace("no:" + f.token + " ")]);
        presets.push([ico("type", 15), t("Office_HasData"), "has:" + f.token, () => replace("has:" + f.token + " ")]);
      }
      const counts = new Map();
      if (f.showValueList) store.rows.forEach((r) => fieldValues(r, f.colKey).forEach((v) => counts.set(v, (counts.get(v) || 0) + 1)));
      const vals = Array.from(counts.keys()).filter((v) => !prev.has(norm(v)) && (!partial || norm(v).includes(partial) || norm(valueLabel(f.colKey, v)).includes(partial)))
        .sort((a, b) => String(valueLabel(f.colKey, a)).localeCompare(String(valueLabel(f.colKey, b)), "vi"));
      const shownPresets = presets.filter((p) => !partial || norm(p[1]).includes(partial) || String(p[2]).toLowerCase().includes(partial));
      const title = popTitle((neg ? t("Office_Exclude") + " \u00b7 " : "") + colLabel(f.colKey));
      nodes.push(title);
      const valRows = vals.map((v) => acRow(f.colKey === "status" ? dot(v) : ico("f-" + f.colKey, 15), valueLabel(f.colKey, v), null, () => pick(v), counts.get(v)));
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
    openPopover(box, nodes, {
      markAnchor: false,
      place: (pop) => {
        const r = box.getBoundingClientRect();
        pop.style.setProperty("min-width", "296px");
        pop.style.setProperty("left", Math.max(8, Math.min(r.left, window.innerWidth - pop.offsetWidth - 8)) + "px");
        pop.style.setProperty("top", r.bottom + 4 + "px");
      }
    });
    $("sharedPopover").dataset.popKind = "filter-ac";
  }
  function setAcFocus(i) {
    const rowsEls = $("sharedPopover").querySelectorAll(".gh-ac-row");
    if (!rowsEls.length) return;
    acIdx = (i + rowsEls.length) % rowsEls.length;
    rowsEls.forEach((n, k) => n.classList.toggle("is-focus", k === acIdx));
    rowsEls[acIdx].scrollIntoView({ block: "nearest" });
  }
  const acOpen = () => popoverOpen() && $("sharedPopover").dataset.popKind === "filter-ac";

  input.addEventListener("focus", () => { if (!popoverOpen()) openSuggestions(); });
  input.addEventListener("input", () => {
    clearFilterError();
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
      }
    } else if (e.key === "Escape") {
      // Esc cancels the uncommitted text and hands focus back to the table.
      e.preventDefault();
      e.stopPropagation();
      input.value = "";
      clearFilterError();
      closePopover();
      $("ordersSearchClear").classList.toggle("hidden", !tokens.length);
      $("ordersTableWrap").focus({ preventScroll: true });
    } else if (e.key === "Backspace" && !input.value && tokens.length) {
      e.preventDefault();
      removeToken(tokens.length - 1);
    }
  });
  box.addEventListener("mousedown", (e) => {
    if (e.target === input || e.target.closest(".gh-bar-actions") || e.target.closest(".gh-fchip-x, .gh-fchip-op")) return;
    e.preventDefault();
    input.focus();
    openSuggestions();
  });
  $("ordersSearchClear").addEventListener("click", (e) => {
    e.stopPropagation();
    input.value = "";
    clearFilterError();
    closePopover();
    setTokens([]);
  });
  $("ordersClearSorts").addEventListener("click", (e) => { e.stopPropagation(); table.clearSorts(); renderChips(); });
  $("ordersFilterExpandBtn").addEventListener("click", (e) => {
    e.stopPropagation();
    const on = !box.classList.contains("is-expanded");
    box.classList.toggle("is-expanded", on);
    e.currentTarget.classList.toggle("active", on);
    e.currentTarget.setAttribute("aria-expanded", String(on));
  });

  // ---------- Header menu, columns, scope ----------
  function openHeaderMenu(col, btn) {
    const sorted = table.sorts.find((s) => s.key === col.key);
    const items = [
      popItem(t("Filter_SortAscending"), { active: sorted && sorted.dir === "asc", onClick: () => { closePopover(); table.setSort(col.key, "asc", false); renderChips(); } }),
      popItem(t("Filter_SortDescending"), { active: sorted && sorted.dir === "desc", onClick: () => { closePopover(); table.setSort(col.key, "desc", false); renderChips(); } }),
      popItem(t("Office_AddSort"), { onClick: () => { closePopover(); table.setSort(col.key, "asc", true); renderChips(); } }),
      popSep(),
      popItem(t(col.frozen ? "Office_Unfreeze" : "Office_Freeze"), { onClick: () => { closePopover(); col.frozen = !col.frozen; table.render(); } }),
      popItem(t("Office_HideColumn"), { onClick: () => { closePopover(); col.visible = false; table.render(); } })
    ];
    const f = ORDER_FILTER_FIELDS.find((x) => x.colKey === col.key);
    if (f && (!f.managerOnly || isManager())) {
      items.push(popItem(t("Filter_OpenColumn"), { onClick: () => { closePopover(); input.value = f.token + ":"; input.focus(); openSuggestions(); } }));
    }
    openPopover(btn, items, { minWidth: 200 });
  }

  $("ordersColsBtn").addEventListener("click", (e) => {
    e.stopPropagation();
    if (popoverOpen()) { closePopover(); return; }
    const build = () => {
      const list = [popTitle(t("Office_VisibleColumns"))];
      cols.forEach((c) => {
        const b = popItem(colLabel(c.key), {
          onClick: () => {
            if (c.key === "code") return;
            c.visible = !c.visible;
            table.render();
            recompile();
            applyFilter();
            openPopover($("ordersColsBtn"), build(), { minWidth: 220, alignRight: true });
          }
        });
        b.disabled = c.key === "code";
        const chk = el("span", "pw-col-check");
        if (c.visible) chk.appendChild(ico("check", 13, 2));
        b.insertBefore(chk, b.firstChild);
        list.push(b);
      });
      list.push(popSep(), popItem(t("Filter_ResetDefaultColumns"), {
        onClick: () => {
          cols.forEach((c) => { const d = COLS.find((x) => x[0] === c.key); c.visible = d[3]; c.width = d[2]; c.frozen = Boolean(d[4]); });
          table.render();
          closePopover();
        }
      }));
      return list;
    };
    openPopover(e.currentTarget, build(), { minWidth: 220, alignRight: true });
  });

  function syncScopeLabel() {
    $("ordersScopeLabel").textContent = scope === "custom" && custom ? fmtDate(custom.from) + " \u2013 " + fmtDate(custom.through) : t(SCOPE_KEYS[scope]);
  }
  $("ordersScopeBtn").addEventListener("click", (e) => {
    e.stopPropagation();
    if (popoverOpen()) { closePopover(); return; }
    const btn = e.currentTarget;
    const items = [popTitle(t("Office_Scope"))];
    SCOPES.forEach((s) => {
      const b = scopeBounds(s, store.todayIso, null);
      const item = popItem(t(SCOPE_KEYS[s]), {
        active: scope === s,
        desc: b ? (b[0] === b[1] ? fmtDate(b[0]) : fmtDate(b[0]) + " \u2013 " + fmtDate(b[1])) : t("Office_Scope_AllDesc"),
        onClick: () => { closePopover(); scope = s; syncScopeLabel(); reload(); }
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
        openCalendar(d, range[key], (iso) => { if (iso) { range[key] = iso; d.textContent = fmtDate(iso); } }, { todayIso: store.todayIso });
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
      custom = { from: range.from, through: range.through };
      scope = "custom";
      closePopover();
      syncScopeLabel();
      reload();
    });
    row.appendChild(apply);
    items.push(row);
    openPopover(btn, items, { minWidth: 280, alignRight: true });
  });

  // ---------- Batch bar, export ----------
  function renderBatchBar() {
    const bar = clear($("ordersBatchActions"));
    const show = selected.length >= 2 && !isOperator();
    bar.classList.toggle("hidden", !show);
    if (!show) return;
    const rows = selected.map((id) => store.rows.find((r) => r.id === id)).filter(Boolean);
    bar.appendChild(el("span", "orders-batch-count num", t("Batch_SelectedCountFormat", rows.length)));
    const mk = (cls, iconName, labelKey, fn, disabled) => {
      const b = el("button", "btn " + cls);
      b.type = "button";
      b.appendChild(ico(iconName, 14, 1.6));
      b.appendChild(el("span", null, t(labelKey)));
      b.disabled = Boolean(disabled);
      b.addEventListener("click", fn);
      bar.appendChild(b);
      return b;
    };
    const drafts = rows.filter((r) => r.status === "draft");
    mk("btn-primary", "send-16", "Batch_Publish", () => runBatch("publish", drafts, null), !drafts.length);
    mk("", "list-16", "Office_BatchStatus", (e) => {
      e.stopPropagation();
      const live = rows.filter((r) => r.status === "sync" || r.status === "ready");
      const open = rows.filter((r) => r.status !== "cancelled");
      openPopover(e.currentTarget, [
        popItem(t("Btn_Complete"), { onClick: () => { closePopover(); runBatch("complete", live, "complete"); } }),
        popItem(t("Btn_CancelOrder"), { onClick: () => { closePopover(); runBatch("cancel", open, "cancel_delete"); } }),
        popItem(t("Btn_SoftDelete"), { onClick: () => { closePopover(); runBatch("soft-delete", rows.filter((r) => r.status !== "draft"), "cancel_delete"); } })
      ], { minWidth: 180 });
    });
    const x = el("button", "btn-icon");
    x.type = "button";
    x.dataset.tip = t("Statistics_ClearSelection");
    x.setAttribute("aria-label", t("Statistics_ClearSelection"));
    x.appendChild(ico("x-16", 14, 1.6));
    x.addEventListener("click", () => table.select([]));
    bar.appendChild(x);
  }

  async function runBatch(action, rows, reasonGroup) {
    if (!rows.length) return;
    const ok = await requestConfirm({
      message: t("Office_BatchConfirm", t(action === "publish" ? "Batch_Publish" : action === "complete" ? "Btn_Complete" : action === "cancel" ? "Btn_CancelOrder" : "Btn_SoftDelete"), rows.length),
      danger: action === "cancel" || action === "soft-delete",
      reasonGroup,
      requireReason: Boolean(reasonGroup)
    });
    if (!ok) return;
    const res = await call("POST", API.batch(action), {
      items: rows.map((r) => ({ id: r.id, expected_revision: r.revision })),
      reason_code: ok.reason_code,
      reason_text: ok.reason_text
    });
    if (!res.ok) { showToast(errorText(res)); return; }
    const results = Array.isArray(res.data.results) ? res.data.results : [];
    const okCount = results.filter((r) => r.status === "completed" || r.status === "ok" || r.status === "queued").length;
    showToast(t("Msg_BatchSummaryFormat", okCount, results.length - okCount));
    reload();
  }

  function syncExportBadge() {
    const n = selected.length;
    const badgeEl = $("exportOrdersBadge");
    badgeEl.textContent = String(n);
    badgeEl.classList.toggle("hidden", n <= 0);
    const btn = $("exportOrdersBtn");
    btn.disabled = !store.loadId;
    btn.dataset.tip = t(store.loadId ? "Office_ExportTip" : store.truncated ? "Office_ExportTruncated" : "Office_ExportUnsynced");
  }
  $("exportOrdersBtn").addEventListener("click", async () => {
    if (!store.loadId) return;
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
  });

  async function reload() {
    const wrap = $("ordersTableWrap");
    delete wrap.dataset.loadedScope;
    const res = await loadOrders(scope === "all_server" ? "all" : scope, custom);
    if (res && !res.ok) showToast(errorText(res));
    else if (res) wrap.dataset.loadedScope = scope; // read by the QA interaction suite
    return res;
  }
  let fitted = false;
  store.on("rows", () => {
    recompile();
    applyFilter();
    if (!fitted && store.rows.length && $("ordersTableWrap").offsetParent !== null) {
      fitted = true;
      table.autoFit();
    }
  });

  syncScopeLabel();
  renderChips();
  table.render();
  return {
    render: () => table.render(),
    reload,
    selectedIds: () => selected.slice(),
    table
  };
}
