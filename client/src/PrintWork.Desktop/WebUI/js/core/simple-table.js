// Small tables of Reports, Catalog and Archives: the Office header (corner select-all, drag, resize, auto-fit) with one funnel per column.
// Mockup: bindTableColInteractions, ensureDefaultTableAutoFit, openColumnFilterPopover. The view builds the body rows itself.
import { el, t, clear } from "./store.js";
import { closePopover } from "./confirm-modal.js";
import { openMenu } from "./popover-menu.js";
import { createHeader } from "./table-header.js";

// Mockup evalExpr: a comparison on a number, * as wildcard, else "contains".
export function matchesExpr(text, expr) {
  const cmp = /^(>=|<=|>|<|=)\s*(-?\d+(?:[.,]\d+)?)$/.exec(expr);
  if (cmp && /^-?\d+(?:[.,]\d+)?$/.test(text)) {
    const a = Number(text.replace(",", "."));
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

// o: {wrap, table, redraw()}. A column: {key, label, width, right, text(row), sort(row)?}; text is what the cell shows.
export function createSimpleTable(o) {
  const states = new Map(); // one per column set: #catTable shows Sessions and the AD mapping in turn
  let st = null;
  let all = [];
  const tbody = o.table.tBodies[0];
  const bodyRows = () => Array.from(tbody.rows).filter((r) => !r.classList.contains("pw-empty-row"));
  const dataRows = () => bodyRows().filter((r) => !r.classList.contains("new-record-row"));
  const colgroup = o.table.insertBefore(el("colgroup"), o.table.firstChild);

  const ho = {
    thead: o.table.tHead, wrap: o.wrap, table: o.table, cols: [], simple: true, readOnlyCols: new Set(),
    label: (c) => ho.cols.find((x) => x.key === c.key).label,
    filteredKeys: () => new Set(st.filters.keys()),
    onBeforeChange: closePopover,
    onLayout: () => {} // shortcut: widths and order last until the page reloads, save them once PUT ui-layout takes these table ids
  };
  const info = () => ho.cols.map((c, i) => {
    const on = (x) => Boolean(x) && header.colSel.has(x.key);
    const cls = [c.right ? "align-right" : "", on(c) ? "col-selected" : "", on(c) && !on(ho.cols[i - 1]) ? "col-sel-start" : "", on(c) && !on(ho.cols[i + 1]) ? "col-sel-end" : ""];
    return { key: c.key, frozen: false, width: c.width, left: 0, base: cls.filter(Boolean).join(" ") };
  });
  const header = createHeader(ho, {
    info, rows: bodyRows, changed: layout,
    sorts: () => (st.sort ? [st.sort] : []),
    groupBy: () => null,
    cursorCol: () => null
  });

  function layout() {
    header.render();
    const shown = info();
    while (colgroup.childNodes.length <= shown.length) colgroup.appendChild(el("col"));
    while (colgroup.childNodes.length > shown.length + 1) colgroup.lastChild.remove();
    let sum = 0;
    shown.forEach((c, i) => { colgroup.childNodes[i].style.width = c.width + "px"; sum += c.width; });
    const fill = Math.max(0, o.wrap.clientWidth - sum);
    colgroup.lastChild.style.width = fill + "px";
    o.table.style.width = sum + fill + "px";
    const rows = dataRows();
    bodyRows().forEach((tr) => {
      // The view writes cells in definition order; a moved column takes its cell along.
      if (!tr.pwCells) tr.pwCells = new Map(st.keys.map((k, i) => [k, tr.cells[i]]));
      shown.forEach((c, i) => {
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
    if (st.fitted || !o.wrap.clientWidth || !dataRows().length) return layout();
    st.fitted = true;
    layout();
    const least = new Map(ho.cols.map((c) => [c.key, c.width]));
    header.autoFit();
    ho.cols.forEach((c) => { c.width = Math.max(c.width, least.get(c.key)); }); // never narrower than the mockup's column
    layout();
  }
  new ResizeObserver(done).observe(o.wrap);

  // Sets the columns and returns the rows to show, filtered and sorted.
  function rows(cols, list) {
    const id = cols.map((c) => c.key).join();
    const was = st;
    st = states.get(id);
    if (!st) states.set(id, st = { keys: cols.map((c) => c.key), cols: cols.slice(), filters: new Map(), sort: null, fitted: false });
    else st.cols = st.cols.map((c) => Object.assign({}, cols.find((x) => x.key === c.key), { width: c.width })); // new texts, same order and widths
    if (was !== st) header.colSel.clear();
    ho.cols = st.cols;
    all = list;
    const out = list.filter((r) => cols.every((c) => {
      const f = st.filters.get(c.key);
      const text = f && c.text(r);
      return !f || ((!f.expr || matchesExpr(text, f.expr)) && (!f.values || f.values.has(text)));
    }));
    const by = st.sort && cols.find((c) => c.key === st.sort.key);
    if (by) {
      const val = by.sort || by.text;
      const dir = st.sort.dir === "asc" ? 1 : -1;
      out.sort((a, b) => (typeof val(a) === "number" ? val(a) - val(b) : val(a).localeCompare(val(b), "vi")) * dir);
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
