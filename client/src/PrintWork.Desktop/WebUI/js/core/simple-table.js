// Small tables of Reports, Catalog and Archives: the Office header (corner select-all, drag, resize, auto-fit) with one funnel per column.
// Mockup: bindTableColInteractions, ensureDefaultTableAutoFit, openColumnFilterPopover. The view builds the body rows itself.
import { $, el, t, clear, store } from "./store.js";
import { closePopover, popoverOpen } from "./confirm-modal.js";
import { openMenu } from "./popover-menu.js";
import { saveLayout } from "./ui-layout.js";
import { createHeader } from "./table-header.js";

// Mockup evalExpr: a comparison on a number (num, else the text when it is one), * as wildcard, else "contains".
export function matchesExpr(text, expr, num) {
  const cmp = /^(>=|<=|>|<|=)\s*(-?\d+(?:[.,]\d+)?)$/.exec(expr);
  if (cmp && (num !== undefined || /^-?\d+(?:[.,]\d+)?$/.test(text))) {
    const a = num !== undefined ? num : Number(text.replace(",", "."));
    const b = Number(cmp[2].replace(",", "."));
    return cmp[1] === ">" ? a > b : cmp[1] === ">=" ? a >= b : cmp[1] === "<" ? a < b : cmp[1] === "<=" ? a <= b : a === b;
  }
  const low = text.toLowerCase();
  const parts = expr.toLowerCase().split("*");
  if (parts.length === 1) return low.includes(parts[0]);
  const last = parts.pop();
  let at = parts[0].length;
  if (!low.startsWith(parts[0])) return false;
  for (const p of parts.slice(1)) {
    const hit = low.indexOf(p, at);
    if (hit < 0) return false;
    at = hit + p.length;
  }
  return low.length - last.length >= at && low.endsWith(last);
}

const INERT = "thead, button, a, input, select, textarea, .new-record-row, .pw-empty-row";
// The key that closes a popover, a calendar or a dialog must not reach the tables under it, and those close before this file hears it.
let covered = false;
window.addEventListener("keydown", () => { covered = popoverOpen() || Boolean(document.querySelector("#pwWin11Cal.open, .pw-modal-backdrop:not(.hidden)")); }, true);

// o: {wrap, table, redraw(), app, tableId, select}. A column: {key, label, width, right, room, text(row), sort(row)?, num}; text is what the
// cell shows, num says that a comparison in the filter reads sort(row) and not the text, room says that the first auto-fit gives it no more than the space the others leave.
// tableId (or a function giving it) is the ui-layout table that keeps the order and widths.
// select: {set, id(row), changed(), open(row)?, main}. The rows get class and aria here; the view writes them in the order rows() gave.
// main: Ctrl+A picks this table's rows also when no table has the focus.
export function createSimpleTable(o) {
  const states = new Map(); // one per column set: #catTable shows Sessions and the AD mapping in turn
  let st = null;
  let all = [];
  let shown = [];
  let saved = o.app && o.app.savedLayout;
  const tbody = o.table.tBodies[0];
  const bodyRows = () => Array.from(tbody.rows).filter((r) => !r.classList.contains("pw-empty-row"));
  const dataRows = () => bodyRows().filter((r) => !r.classList.contains("new-record-row"));
  const colgroup = o.table.insertBefore(el("colgroup"), o.table.firstChild);

  const ho = {
    thead: o.table.tHead, wrap: o.wrap, table: o.table, cols: [], simple: true, readOnlyCols: new Set(),
    label: (c) => ho.cols.find((x) => x.key === c.key).label,
    filteredKeys: () => new Set(st.filters.keys()),
    onBeforeChange: closePopover,
    onLayout: () => {
      const s = st; // the other column set may be on screen when the save goes out
      if (s.tableId) saveLayout(s.tableId, () => ({ table_id: s.tableId, patch: { columns: s.cols.map((c) => ({ key: c.key, width: c.width, visible: true, frozen: false })) } }));
    }
  };
  const info = () => ho.cols.map((c, i) => {
    const on = (x) => Boolean(x) && header.colSel.has(x.key);
    const cls = [c.right ? "align-right" : "", on(c) ? "col-selected" : "", on(c) && !on(ho.cols[i - 1]) ? "col-sel-start" : "", on(c) && !on(ho.cols[i + 1]) ? "col-sel-end" : ""];
    return { key: c.key, frozen: false, width: c.width, left: 0, base: cls.filter(Boolean).join(" ") };
  });
  const header = createHeader(ho, {
    info, rows: bodyRows, changed: (save) => { layout(); if (save) ho.onLayout(); },
    sorts: () => (st.sort ? [st.sort] : []),
    groupBy: () => null,
    cursorCol: () => null
  });

  function layout() {
    header.render();
    const cols = info();
    while (colgroup.childNodes.length <= cols.length) colgroup.appendChild(el("col"));
    while (colgroup.childNodes.length > cols.length + 1) colgroup.lastChild.remove();
    let sum = 0;
    cols.forEach((c, i) => { colgroup.childNodes[i].style.width = c.width + "px"; sum += c.width; });
    const fill = Math.max(0, o.wrap.clientWidth - sum);
    colgroup.lastChild.style.width = fill + "px";
    o.table.style.width = sum + fill + "px";
    const rows = dataRows();
    bodyRows().forEach((tr) => {
      // The view writes cells in definition order; a moved column takes its cell along.
      if (!tr.pwCells) tr.pwCells = new Map(st.keys.map((k, i) => [k, tr.cells[i]]));
      cols.forEach((c, i) => {
        const td = tr.pwCells.get(c.key);
        if (tr.cells[i] !== td) tr.insertBefore(td, tr.cells[i]);
        const picked = !tr.classList.contains("new-record-row") && header.colSel.has(c.key);
        td.classList.toggle("col-selected", picked);
        td.classList.toggle("col-sel-start", picked && c.base.includes("col-sel-start"));
        td.classList.toggle("col-sel-end", picked && c.base.includes("col-sel-end"));
        td.classList.toggle("col-sel-bottom", picked && tr === rows[rows.length - 1]);
      });
    });
  }
  // Call after the body is built. The first time rows are on screen every column takes the width of its content.
  function done() {
    if (!st) return;
    paint();
    if (st.fitted || !o.wrap.clientWidth || !dataRows().length) return layout();
    st.fitted = true;
    layout();
    const least = new Map(ho.cols.map((c) => [c.key, c.width]));
    header.autoFit();
    ho.cols.forEach((c) => { c.width = Math.max(c.width, least.get(c.key)); }); // never narrower than the mockup's column
    const wide = ho.cols.find((c) => c.room);
    if (wide) wide.width = Math.max(least.get(wide.key), Math.min(wide.width, o.wrap.clientWidth - ho.cols.reduce((sum, c) => sum + (c === wide ? 0 : c.width), 0)));
    layout();
  }
  new ResizeObserver(done).observe(o.wrap);

  function takeSaved(s) {
    const table = saved && saved.tables && saved.tables[s.tableId];
    const at = new Map((table ? table.columns : []).map((c, i) => [c.key, i]));
    const place = (c) => (at.has(c.key) ? at.get(c.key) : at.size);
    s.fitted = at.size > 0;
    s.cols = s.defs.map((c) => Object.assign({}, c, { width: (at.has(c.key) && Number(table.columns[at.get(c.key)].width)) || c.width })).sort((a, b) => place(a) - place(b));
  }
  store.on("layout", (data) => {
    saved = data;
    states.forEach(takeSaved);
    if (!st) return;
    ho.cols = st.cols;
    done();
  });

  // ---------- Row selection (mockup bindTableMultiSelect) ----------
  const pick = o.select;
  let anchor = null;
  let stop = null; // the row Tab reaches; the arrow keys go to the others
  function paint() {
    if (!pick) return;
    const at = Math.max(0, shown.findIndex((r) => pick.id(r) === stop));
    dataRows().forEach((tr, i) => {
      tr.tabIndex = i === at ? 0 : -1;
      const on = pick.set.has(pick.id(shown[i]));
      tr.classList.toggle("selected", on);
      tr.setAttribute("aria-selected", String(on));
    });
  }
  function choose(ids) {
    if (ids.length === pick.set.size && ids.every((id) => pick.set.has(id))) return;
    pick.set.clear();
    ids.forEach((id) => pick.set.add(id));
    paint();
    pick.changed();
  }
  const toggle = (id) => choose(pick.set.has(id) ? Array.from(pick.set).filter((x) => x !== id) : Array.from(pick.set).concat([id]));

  function startMarquee(e) {
    const box = $("marqueeBox");
    let active = false;
    const onMove = (ev) => {
      if (!active && Math.hypot(ev.clientX - e.clientX, ev.clientY - e.clientY) < 6) return;
      active = true;
      const [left, right] = [e.clientX, ev.clientX].sort((a, b) => a - b);
      const [top, bottom] = [e.clientY, ev.clientY].sort((a, b) => a - b);
      Object.entries({ display: "block", left: left + "px", top: top + "px", width: right - left + "px", height: bottom - top + "px" }).forEach(([k, v]) => box.style.setProperty(k, v));
      const hit = [];
      dataRows().forEach((tr, i) => {
        const r = tr.getBoundingClientRect();
        if (r.right >= left && r.left <= right && r.bottom >= top && r.top <= bottom) hit.push(pick.id(shown[i]));
      });
      choose(hit);
    };
    const onUp = () => {
      document.removeEventListener("mousemove", onMove);
      document.removeEventListener("mouseup", onUp);
      box.style.setProperty("display", "none");
    };
    document.addEventListener("mousemove", onMove);
    document.addEventListener("mouseup", onUp);
  }

  if (pick) {
    const rowAt = (target) => shown[dataRows().indexOf(target.closest("tr"))];
    o.wrap.addEventListener("mousedown", (e) => {
      if (e.button !== 0 || e.target.closest(INERT)) return;
      const row = rowAt(e.target);
      if (!row) choose([]);
      else {
        const id = pick.id(row);
        const ids = shown.map(pick.id);
        const from = ids.indexOf(anchor);
        const more = e.ctrlKey || e.metaKey;
        if (e.shiftKey && from >= 0) {
          const to = ids.indexOf(id);
          const range = ids.slice(Math.min(from, to), Math.max(from, to) + 1);
          choose(more ? Array.from(new Set(Array.from(pick.set).concat(range))) : range);
        } else {
          anchor = id;
          if (more) toggle(id); else choose([id]);
        }
      }
      startMarquee(e);
    });
    o.wrap.addEventListener("dblclick", (e) => {
      const row = pick.open && !e.target.closest(INERT) && rowAt(e.target);
      if (row) pick.open(row);
    });
    tbody.addEventListener("focusin", (e) => {
      const row = e.target.tagName === "TR" && rowAt(e.target);
      if (row) { stop = pick.id(row); paint(); }
    });
    tbody.addEventListener("keydown", (e) => {
      const row = e.target.tagName === "TR" && rowAt(e.target);
      const step = { ArrowDown: 1, ArrowUp: -1, Home: -Infinity, End: Infinity }[e.key];
      if (row && step) {
        e.preventDefault();
        const list = dataRows();
        list[Math.max(0, Math.min(list.length - 1, list.indexOf(e.target) + step))].focus();
        return;
      }
      if (!row || (e.key !== "Enter" && e.key !== " ")) return;
      e.preventDefault();
      anchor = pick.id(row);
      if (e.key === " ") toggle(anchor);
      else if (pick.open) pick.open(row);
      else choose([anchor]);
    });
    document.addEventListener("keydown", (e) => {
      if (covered || e.defaultPrevented || !st || o.wrap.offsetParent === null || e.target.closest("input, textarea, select")) return;
      if (e.key === "Escape") {
        header.selectCols([]);
        choose([]);
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "a") {
        const at = e.target.closest(".table-wrap");
        if (at ? at !== o.wrap : !pick.main) return;
        e.preventDefault();
        choose(shown.map(pick.id));
      }
    });
  }

  // Sets the columns and returns the rows to show, filtered and sorted.
  function rows(cols, list) {
    const id = cols.map((c) => c.key).join();
    const was = st;
    st = states.get(id);
    if (!st) {
      states.set(id, st = { keys: cols.map((c) => c.key), defs: cols, filters: new Map(), sort: null, tableId: typeof o.tableId === "function" ? o.tableId() : o.tableId });
      takeSaved(st);
    } else st.cols = st.cols.map((c) => Object.assign({}, cols.find((x) => x.key === c.key), { width: c.width })); // new texts, same order and widths
    if (was !== st) header.colSel.clear();
    ho.cols = st.cols;
    st.defs = cols;
    all = list;
    const out = list.filter((r) => cols.every((c) => {
      const f = st.filters.get(c.key);
      const text = f && c.text(r);
      return !f || ((!f.expr || matchesExpr(text, f.expr, c.num && c.sort(r))) && (!f.values || f.values.has(text)));
    }));
    const by = st.sort && cols.find((c) => c.key === st.sort.key);
    if (by) {
      const val = by.sort || by.text;
      const dir = st.sort.dir === "asc" ? 1 : -1;
      out.sort((a, b) => (typeof val(a) === "number" ? val(a) - val(b) : val(a).localeCompare(val(b), "vi")) * dir);
    }
    shown = out;
    if (pick) { // an action must not reach a row the column filters hide
      const ids = new Set(out.map(pick.id));
      pick.set.forEach((x) => { if (!ids.has(x)) pick.set.delete(x); });
    }
    return out;
  }

  function openFilter(key, anchor) {
    const col = ho.cols.find((c) => c.key === key);
    const cur = st.filters.get(key) || {};
    const counts = new Map();
    all.forEach((r) => { const v = col.text(r); counts.set(v, (counts.get(v) || 0) + 1); });
    const values = Array.from(counts.keys()).sort((a, b) => a.localeCompare(b, "vi"));
    const picked = new Set(cur.values ? values.filter((v) => cur.values.has(v)) : values);
    let dir = st.sort && st.sort.key === key ? st.sort.dir : null;

    const btn = (id, label, act) => {
      const b = el("button", "btn pw-btn-26", label);
      b.type = "button";
      b.dataset.cf = id;
      b.addEventListener("click", (e) => { e.stopPropagation(); act(); });
      return b;
    };
    const input = (id, value, label) => {
      const i = el("input", "cf-input");
      i.type = "text";
      i.dataset.cf = id;
      i.value = value;
      i.placeholder = label;
      i.setAttribute("aria-label", label);
      return i;
    };
    const check = (label, on, act) => {
      const row = el("label", "cf-val-row");
      const box = el("input");
      box.type = "checkbox";
      box.checked = on;
      box.addEventListener("change", () => act(box.checked));
      row.appendChild(box);
      row.appendChild(el("span", "pw-ellipsis pw-grow", label));
      return row;
    };
    const finish = (filter, nextDir) => {
      if (filter) st.filters.set(key, filter); else st.filters.delete(key);
      if (nextDir) st.sort = { key, dir: nextDir };
      else if (st.sort && st.sort.key === key) st.sort = null;
      closePopover();
      o.redraw();
      ho.thead.querySelector('[data-cf-col="' + key + '"]').focus({ preventScroll: true }); // the funnel was rebuilt
    };
    const apply = () => {
      const text = expr.value.trim();
      const some = picked.size < values.length;
      finish(text || some ? { expr: text, values: some ? picked : null } : null, dir);
    };

    const asc = btn("asc", t("Filter_SortAscending"), () => { dir = dir === "asc" ? null : "asc"; syncSort(); });
    const desc = btn("desc", t("Filter_SortDescending"), () => { dir = dir === "desc" ? null : "desc"; syncSort(); });
    const syncSort = () => [[asc, "asc"], [desc, "desc"]].forEach(([b, d]) => {
      b.classList.toggle("btn-primary", dir === d);
      b.setAttribute("aria-pressed", String(dir === d));
    });
    syncSort();
    const expr = input("expr", cur.expr || "", t("Filter_ExpressionPlaceholder"));
    expr.addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); apply(); } });
    const search = input("search", "", t("Filter_SearchValues"));
    const list = el("div", "cf-list");
    const everything = check(t("Filter_SelectAll"), picked.size === values.length, (on) => {
      picked.clear();
      if (on) values.forEach((v) => picked.add(v));
      drawList();
    });
    everything.classList.add("cf-all");
    function drawList() {
      const q = search.value.trim().toLowerCase();
      clear(list);
      values.filter((v) => (v || t("Filter_BlankItem")).toLowerCase().includes(q)).forEach((v) => {
        const row = check(v || t("Filter_BlankItem"), picked.has(v), (on) => {
          if (on) picked.add(v); else picked.delete(v);
          everything.firstChild.checked = picked.size === values.length;
        });
        row.appendChild(el("span", "num pw-ink-secondary", "(" + counts.get(v) + ")"));
        list.appendChild(row);
      });
    }
    drawList();
    search.addEventListener("input", drawList);

    const body = el("div", "cf-wrap");
    const title = t("Filter_ColumnTitle", col.label);
    body.appendChild(el("div", "pop-title cf-title", title));
    const sortRow = el("div", "cf-sort-row");
    sortRow.append(asc, desc);
    const foot = el("div", "cf-foot");
    const right = el("span", "cf-foot-end");
    const ok = btn("apply", t("Filter_Apply"), apply);
    ok.classList.add("btn-primary");
    right.append(btn("cancel", t("Btn_Cancel"), closePopover), ok);
    foot.append(btn("clear", t("Filter_ClearColumn"), () => finish(null, null)), right);
    body.append(sortRow, expr, search, everything, list, foot);
    openMenu(anchor, body, { role: "dialog", label: title, focus: ".cf-input" });
  }

  ho.thead.addEventListener("click", (e) => {
    const b = e.target.closest("button");
    if (!b) return;
    e.stopPropagation();
    if (b.dataset.colSelAll) header.toggleAll();
    else if (b.dataset.cfCol) openFilter(b.dataset.cfCol, b);
  });
  tbody.addEventListener("mousedown", () => { if (header.colSel.size) header.selectCols([]); });

  return { rows, done };
}
