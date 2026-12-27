// The GitHub-style filter bar of the three order tables (orders, report-items, archive orders): chips, typed query, suggestions, funnel, errors.
// Parsing and matching stay in gh-filter-engine.js.
import { $, t, el, ico, clear, store, fmtShort, STATUS_META, NAS_KEYS, ZONE_KEYS, nasLabel, zoneLabel } from "../core/store.js";
import { openPopover, closePopover, popoverOpen, popTitle, popSep } from "../core/confirm-modal.js";
import { setNotice } from "../core/notice-bar.js";
import { announce } from "../core/popover-menu.js";
import { ORDER_FILTER_FIELDS, compile, serialize } from "../gh-filter-engine.js";
import { openFilterEditor } from "./orders-filter-editor.js";
import { norm } from "./orders-menus.js";

const ERR_KEYS = ["bad_escape", "bad_operator", "invalid_date", "invalid_number", "invalid_range", "invalid_value", "missing_value", "unclosed_quote", "unknown_field", "unquoted_paren"];
const valueLabel = (colKey, v) => (colKey === "status" && STATUS_META[v] ? t(STATUS_META[v].key) : colKey === "zone" ? zoneLabel(v) : colKey === "ds923" || colKey === "ds918" ? nasLabel(colKey, v) : colKey === "version" && /^\d+$/.test(v) ? "v" + v : v);

const NUMBER_PRESETS = [[">10", () => t("Office_Num_gt10")], [">=15", () => t("Office_Num_ge15")], ["<10", () => t("Office_Num_lt10")], ["<=20", () => t("Office_Num_le20")],
  ["=2", () => t("Office_Num_eq2")], ["10..30", () => t("Office_Num_10to30")], ["*..15", () => t("Office_Num_to15")], ["20..*", () => t("Office_Num_from20")]];
const OPERATORS = [
  { sym: "AND", icon: "circle-plus", label: () => t("Office_OpAnd"), joins: true },
  { sym: "OR", icon: "circle-slash", label: () => t("Office_OpOr"), joins: true },
  { sym: "-", icon: "circle-minus", label: () => t("Office_Exclude") },
  { sym: "no:", icon: "ban", label: () => t("Office_NoData") },
  { sym: "has:", icon: "type", label: () => t("Office_HasData") }
];

// The markup app.html has for Orders, for the views that build their own toolbar.
export function filterBarNode(id) {
  const box = el("div", "gh-filter-box");
  box.id = id + "FilterBox";
  box.dataset.popTrigger = "1";
  const scroll = el("div", "gh-filter-chips-scroll");
  scroll.id = id + "FilterChipsScroll";
  const chips = el("span", "pw-contents");
  chips.id = id + "FilterChips";
  const input = el("input", "gh-filter-chip-input");
  input.id = id + "Search";
  input.type = "text";
  input.autocomplete = "off";
  input.spellcheck = false;
  [["role", "combobox"], ["aria-autocomplete", "list"], ["aria-expanded", "false"], ["aria-controls", "sharedPopover"], ["aria-label", t("Office_FilterPlaceholder")]].forEach(([k, v]) => input.setAttribute(k, v));
  scroll.appendChild(chips);
  scroll.appendChild(input);
  box.appendChild(scroll);
  const acts = el("div", "gh-bar-actions");
  [["ClearGroup", "list-x", t("Office_ClearGroup")], ["ClearSorts", "arrow-up-down", t("Office_ClearSorts")], ["SearchClear", "funnel-x", t("Office_ClearFilters")], ["FilterExpandBtn", "maximize-2", t("Office_ExpandFilter")]].forEach(([name, icon, tip]) => {
    const b = el("button", "gh-bar-clear-btn " + (name === "FilterExpandBtn" ? "gh-bar-expand-btn" : "hidden"));
    b.type = "button";
    b.id = id + name;
    b.dataset.tip = tip;
    b.setAttribute("aria-label", tip);
    b.appendChild(ico(icon, 13));
    acts.appendChild(b);
  });
  acts.lastChild.setAttribute("aria-expanded", "false");
  box.appendChild(acts);
  return box;
}

// o: {id: prefix of the element ids, tab, table, wrap, cols, label(colKey), rows(), notApplied: text of the notice, onFilter(), onNotApplied()}
export function createFilterBar(o) {
  const { table, wrap, cols } = o;
  const part = (name) => $(o.id + name);
  const box = part("FilterBox");
  const input = part("Search");
  let tokens = [];
  let acActions = [];
  let acIdx = -1;
  let acTab = 0; // the row Tab takes, -1 when none completes the typed word

  // Distinct filter values of one field with their row counts (raw keys, as the filter engine compares them).
  function valueCounts(colKey) {
    const counts = new Map();
    o.rows().forEach((r) => {
      const v = colKey === "version" && r.version_sort !== null ? "v" + r.version_sort : r[colKey];
      (Array.isArray(v) ? v : [v]).forEach((x) => { if (x !== null && x !== undefined && x !== "") counts.set(String(x), (counts.get(String(x)) || 0) + 1); });
    });
    return counts;
  }
  // People search and see the labels; the engine maps them to the row's keys.
  const map = (keys, label) => ({ __proto__: null, ...Object.fromEntries(Object.keys(keys).map((k) => [k, label(k)])) }); // "constructor" is a value like any other
  const labels = {
    status: map(STATUS_META, (k) => t(STATUS_META[k].key)),
    zone: map(ZONE_KEYS, zoneLabel),
    ds923: map(NAS_KEYS, (k) => nasLabel("ds923", k)),
    ds918: map(NAS_KEYS, (k) => nasLabel("ds918", k))
  };
  // Every column of the table can be asked for; free text searches the visible ones only.
  const compileOpts = () => ({ todayIso: store.todayIso, actor: store.user, labels, allowedFields: cols.map((c) => c.key), visibleFields: cols.filter((c) => c.visible).map((c) => c.key) });
  const compileFilter = (query) => compile(query, compileOpts());
  let compiled = compileFilter("");
  const matchAt = (i) => compiled.matches(o.rows()[i]);
  function applyFilter(newRows) {
    if (newRows) table.setRows(o.rows(), matchAt); else table.setMatch(matchAt);
    box.dataset.resultCount = String(table.view.length);
    o.onFilter();
  }
  // Two conditions side by side mean AND; the pill between them says so and turns it into OR.
  const joined = (list) => list.flatMap((tk, i) => (i && tk.kind !== "op" && list[i - 1].kind !== "op" ? [{ kind: "op", op: "AND" }, tk] : [tk]));
  function setTokens(next) {
    tokens = joined(next);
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
    line.id = o.id + "FilterError";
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
    setNotice(o.tab + "-filter", on ? { tab: o.tab, danger: true, text: o.notApplied } : null);
    o.onNotApplied();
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
      setNotApplied(true); // first: its notice can push the bar down, and the error opens under the bar
      showFilterError(res.code, Math.max(0, res.offset - base + lead));
      return;
    }
    clearFilterError();
    setNotApplied(false);
    input.value = "";
    closePopover();
    setTokens(res.tokens);
  }

  // Double click on a chip: its formula in place of the chip. Enter or leaving it saves, Esc puts the chip back, an empty formula drops it.
  let chipInput = null; // {field, was: the bar was not applied before it opened}
  function editChipText(idx, chip) {
    closePopover();
    const field = el("input", "gh-fchip-inline-edit");
    field.type = "text";
    field.spellcheck = false;
    field.value = serialize([tokens[idx]]);
    field.setAttribute("aria-label", t("Office_ChipTextTip"));
    field.style.setProperty("width", Math.max(150, Math.min(340, chip.getBoundingClientRect().width + 44)) + "px");
    chipInput = { field, was: notApplied };
    chip.replaceWith(field);
    field.focus();
    field.select();
    const done = (save, byKey) => {
      if (!chipInput || chipInput.field !== field) return;
      const text = field.value.trim();
      const res = save && text ? compileFilter(text) : null;
      if (res && !res.ok) {
        setNotApplied(true);
        showFilterError(res.code, res.offset);
        return;
      }
      closeChipInput();
      closePopover();
      if (!save) renderChips();
      else if (!text) removeToken(idx);
      else setTokens(tokens.slice(0, idx).concat(res.tokens, tokens.slice(idx + 1)));
      if (byKey) { input.focus(); closePopover(); }
    };
    ["mousedown", "click", "dblclick"].forEach((n) => field.addEventListener(n, (e) => e.stopPropagation()));
    field.addEventListener("input", () => { clearFilterError(); closePopover(); });
    field.addEventListener("keydown", (e) => {
      if (e.key !== "Enter" && e.key !== "Escape") return;
      e.preventDefault();
      e.stopPropagation();
      done(e.key === "Enter", true);
    });
    field.addEventListener("blur", () => done(true, false));
  }

  // The refusal of the formula ends with its field, also when another change redraws the chips over it.
  function closeChipInput() {
    if (!chipInput) return;
    const { was } = chipInput;
    chipInput = null;
    clearFilterError();
    setNotApplied(was);
    if ($(o.id + "FilterError")) closePopover();
  }

  // A typed key ("draft") reads as its label; the query keeps the key.
  function valueText(tk, v) {
    const op = v.op && v.op !== "=" && v.op !== ".." ? v.op : "";
    const text = serialize([{ kind: "field", mod: "", fieldToken: "", valueType: tk.valueType, values: [v] }]).slice(1);
    const shown = op && text.indexOf(op) === 0 ? text.slice(op.length) : text;
    return { shown, label: v.mode === "exact" ? valueLabel(tk.colKey, v.value) : v.mode === "contains" && ((labels[tk.colKey] && labels[tk.colKey][norm(v.value)]) || v.value) };
  }
  // The conditions as a sentence, for the export dialog.
  function tokenWords(tk) {
    if (tk.kind === "plain") return t("Export_WordText", tk.value);
    const name = o.label(tk.colKey);
    if (tk.mod === "no") return t("Export_WordNo", name);
    if (tk.mod === "has") return t("Export_WordHas", name);
    const values = tk.values.map((v) => {
      const { shown, label } = valueText(tk, v);
      const next = /^@today\.\.@today\+(\d+)$/i.exec(shown);
      const said = next ? t("Export_WordNextDays", next[1]) : { __proto__: null, "@me": t("Export_WordMe"), "@week": t("Export_WordWeek"), "@today": t("Export_WordToday") }[shown.toLowerCase()] || label || shown;
      const side = tk.valueType === "date" && { "<": "Export_WordBefore", ">": "Export_WordAfter" }[v.op];
      return side ? t(side, said) : (v.op && v.op !== "=" && v.op !== ".." ? v.op + " " : "") + said;
    }).join(", ");
    if (tk.mod === "neg") return t("Export_WordNot", name, values);
    return tk.valueType === "date" && /^[<>]$/.test(tk.values[0].op || "") ? name + " " + values : name + ": " + values;
  }
  const words = () => tokens.reduce((text, tk, i) => (tk.kind === "op" ? text : text + (!i ? "" : tokens[i - 1].op === "OR" ? " " + t("Export_WordOr") + " " : "; ") + tokenWords(tk)), "");

  function renderChips() {
    closeChipInput(); // before the clear: taking the focused field away fires its blur
    const host = clear(part("FilterChips"));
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
      if (tk.kind === "plain") {
        chip.dataset.tip = t("Office_ChipTextTip");
        chip.appendChild(el("span", null, "\"" + tk.value + "\""));
      } else {
        if (tk.mod) chip.appendChild(el("span", "gh-fchip-mod mod-" + tk.mod, t(tk.mod === "neg" ? "Office_Exclude" : tk.mod === "no" ? "Office_None" : "Office_HasData")));
        const colEl = el("span", "gh-fchip-col");
        colEl.appendChild(ico("f-" + tk.colKey, 11));
        colEl.appendChild(el("span", null, o.label(tk.colKey)));
        chip.appendChild(colEl);
        const op = tk.values.length && tk.values[0].op && tk.values[0].op !== "=" && tk.values[0].op !== ".." ? tk.values[0].op : "";
        if (op) chip.appendChild(el("span", "gh-fchip-expr", op));
        if (tk.values.length) {
          const vals = el("span", "gh-fchip-vals");
          tk.values.forEach((v, i) => {
            if (i) vals.appendChild(el("span", "gh-fchip-sep", ","));
            const { shown, label } = valueText(tk, v);
            if (tk.colKey === "status") vals.appendChild(dot(Object.keys(labels.status).find((k) => norm(k) === norm(v.value) || norm(labels.status[k]) === norm(v.value))));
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
        editChipText(idx, chip);
      });
      host.appendChild(chip);
    });
    input.placeholder = t(tokens.length ? "Office_FilterAddPlaceholder" : "Office_FilterPlaceholder");
    part("SearchClear").classList.toggle("hidden", !tokens.length && !input.value);
    syncBarButtons();
  }
  function syncBarButtons() {
    part("ClearSorts").classList.toggle("hidden", !table.sorts.length);
    part("ClearGroup").classList.toggle("hidden", !table.groupBy);
  }
  function removeToken(idx) {
    const next = tokens.slice();
    next.splice(idx, 1);
    // Drop operators left dangling at the edges or doubled.
    const clean = next.filter((tk, i, arr) => tk.kind !== "op" || (i > 0 && i < arr.length - 1 && arr[i - 1].kind !== "op"));
    setTokens(clean);
  }

  // ---------- Suggestions (three modes of the mockup: no:/has:, field values, operators + fields) ----------
  // cols holds only the columns the role may see.
  const allowedFields = () => {
    const vis = new Set(cols.filter((c) => c.visible).map((c) => c.key));
    return ORDER_FILTER_FIELDS.filter((f) => vis.has(f.colKey));
  };
  function acRow(iconNode, label, syntax, act, trailing) {
    const b = el("button", "gh-ac-row");
    b.type = "button";
    b.dataset.acI = String(acActions.length);
    b.id = o.id + "Ac" + acActions.length;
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
  const measure = document.createElement("canvas").getContext("2d");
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
    acTab = 0;
    const nodes = [];
    let from = start; // the list opens under this character
    const mSpec = cur.match(/^(no|has):(\S*)$/i);
    const mVal = cur.match(/^(-?)([a-z0-9_]+):((?:(?:=?"[^"]*"|[^\s,]+)\s*,\s*)*)("[^"]*|[^\s",]*)$/i);
    if (mSpec) {
      const mod = mSpec[1].toLowerCase();
      const p = norm(mSpec[2]);
      nodes.push(popTitle(t(mod === "no" ? "Office_NoData" : "Office_HasData")));
      const list = el("div", "gh-ac-scroll pw-ac-260");
      fields.filter((f) => !p || norm(o.label(f.colKey)).includes(p) || f.token.includes(p))
        .forEach((f) => list.appendChild(acRow(ico("f-" + f.colKey, 15), o.label(f.colKey), mod + ":" + f.token, () => replace(mod + ":" + f.token + " "))));
      nodes.push(list);
    } else if (mVal && fields.some((f) => f.token === mVal[2].toLowerCase())) {
      const neg = mVal[1] === "-";
      const f = fields.find((x) => x.token === mVal[2].toLowerCase());
      const prevRaw = mVal[3] || "";
      from += mVal[1].length + f.token.length + 1;
      const partial = norm((mVal[4] || "").replace(/^"/, ""));
      const prev = new Set(prevRaw.split(",").map((x) => norm(x.replace(/["=]/g, "").trim())).filter(Boolean));
      // A name is picked whole: "Decal 30" must not bring "Decal 300", and brackets need the quotes. Keys and versions are whole already.
      const exact = (v) => (labels[f.colKey] || f.colKey === "version" ? v : "=\"" + v.replace(/[\\"]/g, "\\$&") + "\"");
      const pick = (v, space) => replace((neg ? "-" : "") + f.token + ":" + prevRaw + v + (space === false ? "" : " "));
      const presets = [];
      if (f.meRoles && store.user && f.meRoles.indexOf(store.user.role) >= 0) presets.push([ico("user-check", 15), t("Office_Me", store.user.display_name || store.user.username), "@me", () => pick("@me")]);
      if (f.valueType === "date") {
        presets.push([ico("calendar", 15), t("Office_TodayWithDate", fmtShort(store.todayIso)), "@today", () => pick("@today")]);
        presets.push([ico("calendar", 15), t("Office_Scope_Week"), "@week", () => pick("@week")]);
        presets.push([ico("calendar", 15), t("Office_Overdue"), "<@today", () => pick("<@today")]);
        presets.push([ico("move-horizontal", 15), t("FilterOp_Last7Days"), ">=@today-7", () => pick(">=@today-7")]);
        presets.push([ico("move-horizontal", 15), t("Office_Next7Days"), "@today..+7", () => pick("@today..@today+7")]);
      } else if (f.valueType === "number") {
        NUMBER_PRESETS.forEach(([sym, label]) => presets.push([ico(sym.includes("..") ? "move-horizontal" : "hash", 15), label(), sym, () => pick(sym)]));
      } else if (f.valueType === "text") {
        presets.push([ico("text", 15), t("Office_Wildcard"), "*", () => pick("*", false)]);
      }
      const spec = prev.size ? [] : [
        [ico("ban", 15), t("Office_NoData"), "no:" + f.token, () => replace("no:" + f.token + " ")],
        [ico("type", 15), t("Office_HasData"), "has:" + f.token, () => replace("has:" + f.token + " ")]
      ];
      if (f.valueType !== "number") presets.push(...spec);
      const counts = f.showValueList ? valueCounts(f.colKey) : new Map();
      const vals = Array.from(counts.keys()).filter((v) => !prev.has(norm(v)) && (!partial || norm(v).includes(partial) || norm(valueLabel(f.colKey, v)).includes(partial)))
        .sort((a, b) => String(valueLabel(f.colKey, a)).localeCompare(String(valueLabel(f.colKey, b)), "vi"));
      const shownPresets = presets.filter((p) => !partial || norm(p[1]).includes(partial) || String(p[2]).toLowerCase().includes(partial));
      const title = popTitle((neg ? t("Office_Exclude") + " \u00b7 " : "") + o.label(f.colKey));
      title.classList.add("pw-ac-head");
      const visual = el("button", "ce-op-pill", t(f.valueType === "date" ? "Office_PickOnCalendar" : f.showValueList ? "Office_PickSeveral" : "Office_PickCustom"));
      visual.type = "button";
      visual.tabIndex = -1; // the funnel of the column opens the same form from the keyboard
      visual.addEventListener("mousedown", (e) => e.preventDefault());
      visual.addEventListener("click", (e) => {
        e.stopPropagation();
        input.value = "";
        editFilter(f.colKey, tokens.findIndex((tk) => tk.kind === "field" && tk.colKey === f.colKey), box, input);
      });
      title.appendChild(visual);
      nodes.push(title);
      const specRows = f.valueType === "number" ? spec.map((p) => acRow(p[0], p[1], p[2], p[3])) : [];
      const valRows = vals.map((v) => acRow(f.colKey === "status" ? dot(v) : ico("f-" + f.colKey, 15), valueLabel(f.colKey, v), null, () => pick(exact(v)), counts.get(v)));
      const presetRows = shownPresets.map((p) => acRow(p[0], p[1], p[2], p[3]));
      const top = f.valueType === "number" ? specRows : valRows.length ? presetRows : [];
      const rows = f.valueType === "number" || !valRows.length ? presetRows : valRows;
      if (top.length) {
        const pinned = el("div", "gh-ac-pinned");
        top.forEach((n) => pinned.appendChild(n));
        nodes.push(pinned);
        if (rows.length) nodes.push(popSep());
      }
      if (partial) {
        // A typed value is only completed: a whole condition like >5 stays, and none becomes no: or has:.
        const whole = partial[0] !== "@" && compileFilter(cur).ok;
        const preset = whole ? -1 : shownPresets.findIndex((p) => !spec.includes(p) && (p[2].startsWith(partial) || norm(p[1]).includes(partial)));
        acTab = top.concat(rows).indexOf(valRows[0] || presetRows[preset]);
      }
      if (rows.length) {
        const sc = el("div", "gh-ac-scroll " + (top.length ? "pw-ac-180" : "pw-ac-240"));
        rows.forEach((n) => sc.appendChild(n));
        nodes.push(sc);
      } else if (!top.length) nodes.push(el("div", "pw-ac-hint", t("Office_EnterToFilter", mVal[4] || "")));
    } else {
      const m = cur.match(/^(-?)([^\s:]*)$/);
      const neg = Boolean(m && m[1]);
      const p = norm(m ? m[2] : "");
      const prevWord = prefix.trim().split(/\s+/).pop().toUpperCase();
      const hasPrev = (tokens.length && tokens[tokens.length - 1].kind !== "op" && !prefix.trim()) || (prefix.trim() && prevWord !== "AND" && prevWord !== "OR");
      // Anything else, like the value of a hidden column, is not the start of a field name.
      const found = !m ? [] : fields.filter((f) => !p || norm(o.label(f.colKey)).includes(p) || f.token.includes(p));
      const typed = norm(cur);
      const ops = neg ? [] : OPERATORS.filter((x) => (hasPrev || !x.joins) && (!typed || norm(x.label()).includes(typed) || norm(x.sym).includes(typed)));
      if (neg) nodes.push(popTitle(t("Office_Exclude")));
      if (ops.length) {
        const pinned = el("div", "gh-ac-pinned");
        ops.forEach((x) => pinned.appendChild(acRow(ico(x.icon, 15), x.label(), x.sym, () => replace(x.sym + (x.joins ? " " : "")))));
        nodes.push(pinned);
        if (found.length) nodes.push(popSep());
      }
      const sc = el("div", "gh-ac-scroll " + (ops.length ? "pw-ac-220" : "pw-ac-260"));
      found.forEach((f) => sc.appendChild(acRow(ico("f-" + f.colKey, 15), o.label(f.colKey), (neg ? "-" : "") + f.token + ":", () => replace((neg ? "-" : "") + f.token + ":"))));
      if (sc.childNodes.length) nodes.push(sc);
      else if (cur && !ops.length) nodes.push(el("div", "pw-ac-hint", t("Office_EnterToFilter", cur)));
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
        const css = getComputedStyle(input);
        measure.font = css.fontWeight + " " + css.fontSize + " " + css.fontFamily;
        const x = input.getBoundingClientRect().left + Math.max(0, measure.measureText(raw.slice(0, from)).width - input.scrollLeft);
        pop.style.setProperty("width", "296px");
        pop.style.setProperty("left", Math.max(8, Math.min(x, window.innerWidth - 304)) + "px");
        const h = pop.offsetHeight;
        pop.style.setProperty("top", (r.bottom + 4 + h > window.innerHeight - 8 && r.top - h - 4 >= 8 ? r.top - h - 4 : r.bottom + 4) + "px");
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
  input.addEventListener("click", () => { if (!box.classList.contains("is-error")) openSuggestions(); });
  input.addEventListener("keyup", (e) => { if (["ArrowLeft", "ArrowRight", "Home", "End"].includes(e.key)) openSuggestions(); });
  input.addEventListener("input", () => {
    clearFilterError();
    if (!input.value) setNotApplied(false);
    part("SearchClear").classList.toggle("hidden", !tokens.length && !input.value);
    openSuggestions();
  });
  input.addEventListener("keydown", (e) => {
    if (e.key === "ArrowDown" || e.key === "ArrowUp") {
      e.preventDefault();
      if (!acOpen()) openSuggestions();
      setAcFocus(acIdx + (e.key === "ArrowDown" ? 1 : -1));
    } else if (e.key === "Enter" || e.key === "Tab") {
      // Tab takes the first suggestion that completes the typed word; with none it goes on, or the field would hold the keyboard.
      if (e.key === "Tab" && !e.shiftKey && acIdx < 0 && acTab >= 0 && acOpen() && /\S$/.test(input.value.slice(0, input.selectionStart))) setAcFocus(acTab);
      if (acOpen() && acIdx >= 0 && !e.shiftKey) {
        e.preventDefault();
        const rowEl = $("sharedPopover").querySelectorAll(".gh-ac-row")[acIdx];
        acActions[Number(rowEl.dataset.acI)]();
      } else if (e.key === "Enter") {
        e.preventDefault();
        commitInput();
      } else if (acOpen()) closePopover();
    } else if (e.key === "Escape") {
      // Esc cancels the uncommitted text and hands focus back to the table.
      e.preventDefault();
      e.stopPropagation();
      input.value = "";
      clearFilterError();
      setNotApplied(false);
      closePopover();
      part("SearchClear").classList.toggle("hidden", !tokens.length);
      table.focusCell();
    } else if (e.key === "Backspace" && !input.value && tokens.length) {
      e.preventDefault();
      removeToken(tokens.length - 1);
      openSuggestions();
    }
  });
  box.addEventListener("mousedown", (e) => {
    if (e.target === input || e.target.closest(".gh-bar-actions") || e.target.closest(".gh-fchip-x, .gh-fchip-op, .gh-fchip, .gh-fchip-text, .gh-fchip-inline-edit")) return;
    e.preventDefault();
    input.focus();
    openSuggestions();
  });
  part("SearchClear").addEventListener("click", (e) => {
    e.stopPropagation();
    input.value = "";
    clearFilterError();
    setNotApplied(false);
    closePopover();
    setTokens([]);
  });
  part("ClearSorts").addEventListener("click", (e) => { e.stopPropagation(); table.clearSorts(); });
  part("ClearGroup").addEventListener("click", (e) => { e.stopPropagation(); table.setGroup(null); });
  part("FilterExpandBtn").addEventListener("click", (e) => {
    e.stopPropagation();
    const on = !box.classList.contains("is-expanded");
    const b = e.currentTarget;
    box.classList.toggle("is-expanded", on);
    box.closest(".toolbar, .rep-pane-bar").classList.toggle("has-expanded-filter", on); // the bar grows with the box
    b.classList.toggle("active", on);
    b.setAttribute("aria-expanded", String(on));
    b.dataset.tip = t(on ? "Office_CollapseFilter" : "Office_ExpandFilter");
    b.setAttribute("aria-label", b.dataset.tip);
    clear(b).appendChild(ico(on ? "minimize-2" : "maximize-2", 13));
    if (!on) return;
    input.focus();
    openSuggestions();
  });

  // The funnel edits the column's condition in the bar, or adds one; there is no second, hidden filter state.
  function openColumnFilter(col, anchor) {
    const at = tokens.findIndex((tk) => tk.kind === "field" && tk.colKey === col.key);
    editFilter(col.key, at, anchor, wrap);
  }
  function editFilter(colKey, at, anchor, returnTo) {
    const field = ORDER_FILTER_FIELDS.find((x) => x.colKey === colKey);
    openFilterEditor(anchor, {
      field, returnTo,
      label: o.label(colKey),
      token: at >= 0 ? tokens[at] : null,
      values: Array.from(field.showValueList ? valueCounts(colKey) : [], ([value, count]) => ({ value, count, label: valueLabel(colKey, value) })).sort((a, b) => a.label.localeCompare(b.label, "vi")),
      compileOpts: compileOpts(),
      onApply: (tk) => {
        setTokens(at >= 0 ? tokens.map((x, i) => (i === at ? tk : x)) : tokens.concat([tk]));
        if (at < 0) at = tokens.length - 1; // the form stays open: the next Apply changes this condition
      },
      onRemove: () => { removeToken(at); at = -1; }
    });
  }
  store.on("today", () => setTokens(tokens)); // @today and @week
  renderChips();
  return {
    // The typed text and conditions, for a view that shows several tables in turn; restore() without one empties the bar.
    get state() { return { tokens, text: input.value, notApplied }; },
    restore(s) {
      tokens = s ? s.tokens : [];
      input.value = s ? s.text : "";
      closeChipInput();
      clearFilterError();
      setNotApplied(Boolean(s && s.notApplied));
      compiled = compileFilter(serialize(tokens));
      renderChips();
      applyFilter(true);
    },
    get notApplied() { return notApplied; },
    filteredKeys: () => new Set(tokens.filter((tk) => tk.kind === "field").map((tk) => tk.colKey)),
    compile: compileFilter,
    commit: commitInput, // the typed text, as Enter does
    words,
    apply: applyFilter,
    refresh: () => setTokens(tokens), // the visible columns changed
    openColumnFilter,
    syncBarButtons
  };
}
