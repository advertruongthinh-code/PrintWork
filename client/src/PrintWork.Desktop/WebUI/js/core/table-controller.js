// Windowed GitHub-style table (spec section 7): multi-sort, group-by, frozen columns, selection, marquee, keyboard grid, one edit row.
// Rows on screen are patched in place: a cell is written only when its text or class changed (P95 <= 16 ms on 2,000 rows).
import { el, t } from "./store.js";
import { createHeader } from "./table-header.js";

// Heights of .pw-table tr, .gh-group-row, .gh-group-gap and thead th in printwork-office.css.
const ROW_H = 37;
const GROUP_H = 42;
const GAP_H = 12;
const HEAD_H = 47;
const OVERSCAN = 4;
const COLLATOR = new Intl.Collator("vi");
const GAP = {};
class Group {
  constructor(label) {
    this.label = label;
    this.rows = [];
  }
}
const isRow = (item) => item !== GAP && !(item instanceof Group);
const blank = (x) => x === null || x === undefined || x === "";

export function createTable(o) {
  // o: {wrap, table, thead, tbody, marquee, cols (array, mutated in place), rowId, cell(row, col) -> {t, c} or {k, c, make(td)},
  //     sortValue(row, key), groupLabel(row, key), groupNode(group, key, collapsed) -> Node, label(col), readOnlyCols, filteredKeys(),
  //     onSelect(ids, anchorId, live, gone: rows left the table, nobody chose), onOpen(row, colKey), onHeaderMenu(col, btn), onColumnFilter(col, btn), onGroupMenu(group, btn),
  //     onSort(), onLayout(), onBeforeChange(), onEditKey(e), emptyText, gridLabel}
  const sel = new Set();
  let anchor = null;
  let inHead = false; // the header row still shows the cursor
  const cursor = { id: null, col: null }; // id: row id, "head" or a Group
  let source = [];
  let matchAt = () => true;
  let ranks = new Map(); // column key -> Float64Array of sort ranks for source; -1 = blank
  let order = [];
  let sorts = [];
  let groupKey = null;
  const collapsed = new Set();
  let groups = [];
  let view = []; // every filtered row in display order, collapsed groups included
  let items = []; // what the body shows: rows, Group headers, GAP
  let tops = null; // item offsets when grouped; ungrouped rows sit at i * ROW_H
  let cols = [];
  let colsVer = 0; // changes when cells must be rebuilt (columns added, removed or re-ordered)
  let edit = null; // {id, ent, late}
  let size = { w: 0, h: 0 };
  let scrollTop = 0;
  let raf = 0;

  function mark(name, fn) {
    performance.mark(name + ":start");
    fn();
    performance.mark(name + ":end");
    performance.measure(name, name + ":start", name + ":end");
  }

  // ---------- Data: sort ranks, order, groups ----------
  // Strings are collated once per distinct value and load, then every sort compares numbers.
  function rank(key) {
    let r = ranks.get(key);
    if (r) return r;
    const raw = source.map((row) => o.sortValue(row, key));
    let at = null;
    if (raw.some((x) => typeof x === "string" && x !== "")) {
      at = new Map(Array.from(new Set(raw.filter((x) => !blank(x)).map(String))).sort(COLLATOR.compare).map((v, i) => [v, i]));
    }
    r = Float64Array.from(raw, (x) => (blank(x) ? -1 : at ? at.get(String(x)) : Number(x)));
    ranks.set(key, r);
    return r;
  }
  function warmRanks() {
    const mine = ranks;
    const todo = o.cols.filter((c) => c.visible).map((c) => c.key);
    const step = () => {
      if (mine !== ranks || !todo.length) return;
      rank(todo.shift());
      requestIdleCallback(step);
    };
    requestIdleCallback(step);
  }
  function sortSource() {
    order = source.map((_, i) => i);
    if (!sorts.length) return;
    const by = sorts.map((s) => rank(s.key));
    const sign = sorts.map((s) => (s.dir === "asc" ? 1 : -1));
    order.sort((a, b) => {
      for (let k = 0; k < by.length; k++) {
        const x = by[k][a];
        const y = by[k][b];
        if (x === y) continue;
        if (x < 0) return 1; // blanks last in both directions
        if (y < 0) return -1;
        return (x - y) * sign[k];
      }
      return o.rowId(source[a]) - o.rowId(source[b]);
    });
  }
  function layoutItems() {
    view = [];
    for (let i = 0; i < order.length; i++) if (matchAt(order[i])) view.push(source[order[i]]);
    groups = [];
    tops = null;
    items = view;
    if (groupKey && view.length) {
      const byLabel = new Map();
      view.forEach((row) => {
        const label = o.groupLabel(row, groupKey);
        let g = byLabel.get(label);
        if (!g) {
          g = new Group(label);
          byLabel.set(label, g);
          groups.push(g);
        }
        g.rows.push(row);
      });
      view = [];
      items = [];
      groups.forEach((g) => {
        if (items.length) items.push(GAP);
        items.push(g);
        g.rows.forEach((row) => view.push(row));
        if (!collapsed.has(g.label)) g.rows.forEach((row) => items.push(row));
      });
      tops = [0];
      items.forEach((it, i) => tops.push(tops[i] + (it === GAP ? GAP_H : it instanceof Group ? GROUP_H : ROW_H)));
    }
    o.wrap.classList.toggle("is-grouped", groups.length > 0);
    o.wrap.setAttribute("aria-rowcount", String(items.length + 1));
  }
  const top = (i) => (tops ? tops[i] : i * ROW_H);
  function indexAt(y) {
    if (!tops) return Math.max(0, Math.min(items.length - 1, Math.floor(y / ROW_H)));
    let lo = 0;
    let hi = items.length - 1;
    while (lo < hi) {
      const mid = (lo + hi + 1) >> 1;
      if (tops[mid] <= y) lo = mid; else hi = mid - 1;
    }
    return lo;
  }
  const indexOfId = (id) => (id === null ? -1 : items.findIndex((it) => isRow(it) && o.rowId(it) === id));

  // ---------- Columns ----------
  const header = createHeader(o, {
    info: () => cols,
    sorts: () => sorts,
    groupBy: () => groupKey,
    cursorCol: () => (cursor.id === "head" ? cursor.col : null),
    rows: () => live.filter((e) => e.row).map((e) => e.tr),
    changed: (save) => {
      renderAll();
      if (save) o.onLayout();
    }
  });
  const colgroup = el("colgroup");
  const fillCol = el("col");
  colgroup.appendChild(fillCol);
  o.table.insertBefore(colgroup, o.table.firstChild);
  const px = (node, prop, value) => { if (node.style[prop] !== value) node.style[prop] = value; };

  function syncCols() {
    const frozenFirst = o.cols.filter((c) => c.frozen).concat(o.cols.filter((c) => !c.frozen));
    o.cols.splice(0, o.cols.length, ...frozenFirst);
    const prev = cols.map((c) => c.key).join();
    let left = 0;
    cols = o.cols.filter((c) => c.visible).map((c, i, vis) => {
      const picked = (x) => Boolean(x) && header.colSel.has(x.key);
      const cls = [c.right ? "align-right" : "", c.frozen ? "col-frozen" : "", c.frozen && !(vis[i + 1] && vis[i + 1].frozen) ? "col-frozen-edge" : "",
        picked(c) ? "col-selected" : "", picked(c) && !picked(vis[i - 1]) ? "col-sel-start" : "", picked(c) && !picked(vis[i + 1]) ? "col-sel-end" : ""];
      const out = { key: c.key, frozen: Boolean(c.frozen), width: c.width, left, base: cls.filter(Boolean).join(" ") };
      left += c.width;
      return out;
    });
    if (cols.map((c) => c.key).join() !== prev) colsVer++;
    o.wrap.setAttribute("aria-colcount", String(cols.length));
    syncWidths();
  }
  function syncWidths() {
    while (colgroup.childNodes.length - 1 < cols.length) colgroup.insertBefore(el("col"), fillCol);
    while (colgroup.childNodes.length - 1 > cols.length) colgroup.firstChild.remove();
    let sum = 0;
    cols.forEach((c, i) => {
      px(colgroup.childNodes[i], "width", c.width + "px");
      sum += c.width;
    });
    const fill = Math.max(0, size.w - sum);
    px(fillCol, "width", fill + "px");
    px(o.table, "width", sum + fill + "px");
  }

  // ---------- Body window ----------
  let live = []; // rendered items [{i, item, row, ver, tr, tds}], contiguous and in DOM order
  let pinned = null; // {group, tr}: header of the group being scrolled when it left the window, kept so it can stay sticky
  const spacer = () => {
    const tr = el("tr", "pw-vspacer");
    tr.setAttribute("role", "presentation");
    const td = el("td");
    td.setAttribute("role", "presentation");
    tr.appendChild(td);
    o.tbody.appendChild(tr);
    return { tr, td };
  };
  const above = spacer();
  const below = spacer();
  const empty = el("tr", "pw-empty-row");
  empty.appendChild(el("td", "pw-empty-cell"));

  function paint(ent, item, i) {
    const id = o.rowId(item);
    const tr = ent.tr;
    const next = items[i + 1];
    const isLast = next === undefined || !isRow(next);
    const onCursor = cursor.id === id;
    if (ent.i !== i) {
      tr.setAttribute("data-row-idx", String(i));
      tr.setAttribute("aria-rowindex", String(i + 2));
    }
    if (ent.id !== id) tr.setAttribute("data-id", String(id));
    ent.i = i;
    ent.id = id;
    ent.item = item;
    markSelected(ent);
    cols.forEach((c, k) => {
      const td = ent.tds[k];
      const hot = onCursor && cursor.col === c.key;
      const custom = edit && edit.ent === ent && td.pwEdit;
      const d = custom ? { c: "" } : o.cell(item, c);
      const cls = c.base + (d.c ? " " + d.c : "") + (isLast && header.colSel.has(c.key) ? " col-sel-bottom" : "") + (hot ? " cell-cursor" : "");
      if (td.pwCls !== cls) td.className = td.pwCls = cls;
      if (td.pwHot !== hot) {
        td.pwHot = hot;
        if (hot) td.id = "ordersCursorCell"; else td.removeAttribute("id");
      }
      px(td, "left", c.frozen ? c.left + "px" : "");
      if (custom) return;
      const key = d.make ? d.k : "t" + d.t;
      if (td.pwKey === key) return;
      const plain = !d.make && td.pwKey !== undefined && td.pwKey[0] === "t";
      td.pwKey = key;
      if (plain) td.firstChild.data = d.t;
      else {
        td.textContent = d.make ? "" : d.t;
        if (d.make) d.make(td);
        else if (!td.firstChild) td.appendChild(document.createTextNode(""));
      }
    });
  }
  function markSelected(ent) {
    const on = sel.has(ent.id);
    if (ent.on === on) return;
    ent.on = on;
    ent.tr.classList.toggle("selected", on);
    ent.tr.setAttribute("aria-selected", String(on));
  }
  function newRow() {
    const tr = el("tr");
    tr.setAttribute("role", "row");
    const tds = cols.map((c, k) => {
      const td = el("td");
      td.dataset.colKey = c.key;
      td.setAttribute("role", "gridcell");
      td.setAttribute("aria-colindex", String(k + 1));
      if (o.readOnlyCols.has(c.key)) td.setAttribute("aria-readonly", "true");
      tr.appendChild(td);
      return td;
    });
    const fill = el("td", "gh-fill-spacer");
    fill.setAttribute("role", "presentation");
    tr.appendChild(fill);
    return { tr, tds, row: true, ver: colsVer };
  }
  function newOther(item, i) {
    const tr = el("tr", item === GAP ? "gh-group-gap" : "gh-group-row" + (collapsed.has(item.label) ? " collapsed" : ""));
    const td = el("td");
    td.colSpan = cols.length + 1;
    tr.appendChild(td);
    if (item === GAP) {
      tr.setAttribute("role", "presentation");
      td.setAttribute("role", "presentation");
    } else {
      tr.setAttribute("role", "row");
      tr.setAttribute("aria-rowindex", String(i + 2));
      tr.setAttribute("aria-expanded", String(!collapsed.has(item.label)));
      td.setAttribute("role", "gridcell");
      if (cursor.id instanceof Group && cursor.id.label === item.label) {
        td.className = "cell-cursor";
        td.id = "ordersCursorCell";
      }
      td.appendChild(o.groupNode(item, groupKey, collapsed.has(item.label)));
      tr.pwGroup = item;
    }
    return { tr, item, i, row: false };
  }
  const isEditItem = (item) => edit !== null && isRow(item) && o.rowId(item) === edit.id;
  // spare: a row that left the window; its cells are patched instead of rebuilt.
  function mount(i, spare) {
    const item = items[i];
    if (!isRow(item)) return newOther(item, i);
    const ent = isEditItem(item) ? edit.ent : (spare.pop() || newRow());
    paint(ent, item, i);
    return ent;
  }
  function unmount(ent) {
    const hadFocus = edit && ent === edit.ent && ent.tr.contains(document.activeElement);
    ent.tr.remove();
    if (hadFocus) o.wrap.focus({ preventScroll: true }); // the next key brings the edit row back (see onKey)
  }

  // sliding: the items did not change, so rows still in the window stay where they are.
  function renderBody(sliding) {
    mark("pw-table-render", () => {
      const total = top(items.length);
      const bodyH = Math.max(0, size.h - HEAD_H);
      const y = Math.max(0, Math.min(scrollTop, total - bodyH));
      const first = items.length ? Math.max(0, indexAt(y) - OVERSCAN) : 0;
      const end = items.length ? Math.min(items.length, indexAt(y + bodyH) + 1 + OVERSCAN) : 0;
      const slides = sliding && live.length > 0 && live[0].i < end && live[live.length - 1].i >= first;
      if (slides) {
        const spare = [];
        const gone = [];
        const drop = (ent) => (ent.row && ent.ver === colsVer && !isEditItem(ent.item) ? spare : gone).push(ent);
        while (live[0].i < first) drop(live.shift());
        while (live[live.length - 1].i >= end) drop(live.pop());
        gone.forEach(unmount);
        for (let i = live[0].i - 1; i >= first; i--) {
          const ent = mount(i, spare);
          o.tbody.insertBefore(ent.tr, live[0].tr);
          live.unshift(ent);
        }
        for (let i = live[live.length - 1].i + 1; i < end; i++) {
          const ent = mount(i, spare);
          o.tbody.insertBefore(ent.tr, below.tr);
          live.push(ent);
        }
        spare.forEach(unmount);
      } else {
        const old = live;
        live = [];
        for (let i = first; i < end; i++) {
          const was = old[i - first];
          if (was && was.row && was.ver === colsVer && isRow(items[i]) && !isEditItem(items[i]) && !(edit && was === edit.ent)) {
            paint(was, items[i], i);
            live.push(was);
            continue;
          }
          const ent = mount(i, []);
          if (!was || was !== ent) o.tbody.insertBefore(ent.tr, was && was.tr.parentNode ? was.tr : below.tr);
          live.push(ent);
        }
        const kept = new Set(live);
        old.forEach((ent) => { if (!kept.has(ent)) unmount(ent); });
      }
      if (items.length) empty.remove();
      else {
        empty.firstChild.colSpan = cols.length + 1;
        empty.firstChild.textContent = o.emptyText();
        o.tbody.insertBefore(empty, below.tr);
      }
      let lead = null;
      if (tops && items.length) for (let i = indexAt(y); i >= 0 && !lead; i--) if (items[i] instanceof Group) lead = { group: items[i], i };
      if (pinned && (!lead || lead.i >= first || pinned.group !== lead.group || pinned.ver !== colsVer || pinned.hot !== cursor.id)) {
        pinned.tr.remove();
        pinned = null;
      }
      if (lead && lead.i < first && !pinned) {
        pinned = { group: lead.group, tr: newOther(lead.group, lead.i).tr, ver: colsVer, hot: cursor.id };
        o.tbody.insertBefore(pinned.tr, above.tr);
      }
      above.td.colSpan = below.td.colSpan = cols.length + 1;
      px(above.td, "height", top(first) - (pinned ? GROUP_H : 0) + "px");
      px(below.td, "height", total - top(end) + "px");
      if (o.tbody.querySelector("#ordersCursorCell") || cursor.id === "head") o.wrap.setAttribute("aria-activedescendant", "ordersCursorCell");
      else o.wrap.removeAttribute("aria-activedescendant");
    });
  }
  function renderAll() {
    syncCols();
    header.render();
    renderBody(false);
  }

  // Drops selected rows that the filter or the load no longer shows, so no action can reach a row off the list.
  function afterItems() {
    if (!sel.size) return;
    const shown = new Set(view.map(o.rowId));
    const before = sel.size;
    sel.forEach((id) => { if (!shown.has(id)) sel.delete(id); });
    if (sel.size !== before) o.onSelect(Array.from(sel), anchor, false, true);
  }

  // ---------- Selection ----------
  function select(ids, anchorId, liveDrag) {
    sel.clear();
    ids.forEach((id) => sel.add(id));
    if (anchorId !== undefined) anchor = anchorId;
    live.forEach((ent) => { if (ent.row) markSelected(ent); });
    o.onSelect(Array.from(sel), anchor, Boolean(liveDrag));
  }
  const selectAll = () => select(items.filter(isRow).map(o.rowId), anchor); // the rows of a folded group are not in sight
  const idsBetween = (a, b) => items.slice(Math.min(a, b), Math.max(a, b) + 1).filter(isRow).map(o.rowId);
  const toggled = (id) => (sel.has(id) ? Array.from(sel).filter((x) => x !== id) : Array.from(sel).concat([id]));
  function clearCols() {
    if (!header.colSel.size) return;
    header.colSel.clear();
    renderAll();
  }

  function toggleGroup(label) {
    o.onBeforeChange();
    if (collapsed.has(label)) collapsed.delete(label); else collapsed.add(label);
    layoutItems();
    renderBody(false);
    // Folding the group under the sticky header must not jump past the groups after it.
    const y = top(items.findIndex((it) => it instanceof Group && it.label === label));
    if (y < scrollTop) setScroll(y);
  }

  const INERT = "button, a, input, select, textarea, .gh-group-gap, tr.row-editing";
  o.wrap.addEventListener("mousedown", (e) => {
    if (e.button !== 0 || o.thead.contains(e.target) || e.target.closest(INERT)) return;
    if (e.target.closest(".gh-group-row")) return;
    o.wrap.classList.remove("kbd-nav");
    clearCols();
    const tr = e.target.closest("tr[data-row-idx]");
    if (tr) {
      const i = Number(tr.dataset.rowIdx);
      const id = o.rowId(items[i]);
      const td = e.target.closest("td[data-col-key]");
      const from = indexOfId(anchor);
      const wasGroup = cursor.id instanceof Group;
      cursor.id = id;
      if (td) cursor.col = td.dataset.colKey;
      if (e.shiftKey && from >= 0) select(e.ctrlKey || e.metaKey ? Array.from(new Set(Array.from(sel).concat(idsBetween(from, i)))) : idsBetween(from, i));
      else if (e.ctrlKey || e.metaKey) select(toggled(id), id);
      else select([id], id);
      if (wasGroup) renderBody(false);
      paintCursor();
    } else select([], null);
    o.wrap.focus({ preventScroll: true });
    startMarquee(e);
  });
  // Cursor marks live in cell classes; repaint just the rows on screen.
  function paintCursor() {
    live.forEach((ent) => { if (ent.row) paint(ent, ent.item, ent.i); });
    if (inHead || cursor.id === "head") header.render();
    inHead = cursor.id === "head";
    if (o.tbody.querySelector("#ordersCursorCell") || cursor.id === "head") o.wrap.setAttribute("aria-activedescendant", "ordersCursorCell");
  }

  // The marquee works on item offsets, not on DOM rows, so it stays right while the window scrolls under it.
  function startMarquee(e) {
    const rect = o.wrap.getBoundingClientRect();
    const y0 = e.clientY - rect.top + o.wrap.scrollTop - HEAD_H;
    let x = e.clientX;
    let y = e.clientY;
    let timer = 0;
    let shown = "";
    const update = () => {
      const st = o.wrap.scrollTop;
      const y1 = Math.max(HEAD_H, Math.min(rect.height, y - rect.top)) + st - HEAD_H;
      const lo = Math.min(y0, y1);
      const hi = Math.max(y0, y1);
      const boxTop = Math.max(rect.top + HEAD_H, lo - st + HEAD_H + rect.top);
      px(o.marquee, "display", "block");
      px(o.marquee, "left", Math.max(rect.left, Math.min(e.clientX, x)) + "px");
      px(o.marquee, "width", Math.abs(Math.max(rect.left, Math.min(rect.right, x)) - e.clientX) + "px");
      px(o.marquee, "top", boxTop + "px");
      px(o.marquee, "height", Math.max(0, Math.min(rect.bottom, hi - st + HEAD_H + rect.top) - boxTop) + "px");
      const none = !items.length || lo >= top(items.length);
      const a = none ? 0 : indexAt(lo);
      const b = none ? -1 : indexAt(hi);
      if (shown === a + ":" + b) return;
      shown = a + ":" + b;
      const ids = none ? [] : idsBetween(a, b);
      select(ids, y1 >= y0 ? ids[0] : ids[ids.length - 1], true);
    };
    const autoScroll = () => {
      const dy = y < rect.top + HEAD_H + 16 ? -14 : y > rect.bottom - 16 ? 14 : 0;
      if (dy) {
        o.wrap.scrollTop += dy;
        update();
      }
      timer = requestAnimationFrame(autoScroll);
    };
    const onMove = (ev) => {
      if (!timer && Math.hypot(ev.clientX - e.clientX, ev.clientY - e.clientY) < 6) return;
      x = ev.clientX;
      y = ev.clientY;
      update();
      if (!timer) timer = requestAnimationFrame(autoScroll);
    };
    const onUp = () => {
      document.removeEventListener("mousemove", onMove);
      document.removeEventListener("mouseup", onUp);
      if (!timer) return;
      cancelAnimationFrame(timer);
      px(o.marquee, "display", "none");
      o.onSelect(Array.from(sel), anchor, false);
    };
    document.addEventListener("mousemove", onMove);
    document.addEventListener("mouseup", onUp);
  }

  o.tbody.addEventListener("dblclick", (e) => {
    if (e.target.closest(INERT)) return;
    const tr = e.target.closest("tr[data-row-idx]");
    const td = e.target.closest("td[data-col-key]");
    if (tr) o.onOpen(items[Number(tr.dataset.rowIdx)], td ? td.dataset.colKey : null);
  });
  o.tbody.addEventListener("click", (e) => {
    const tr = e.target.closest(".gh-group-row");
    if (!tr) return;
    const menu = e.target.closest("[data-grp-menu]");
    if (menu) o.onGroupMenu(tr.pwGroup, menu);
    else toggleGroup(tr.pwGroup.label);
  });

  // ---------- Keyboard grid: the table is one tab stop; aria-activedescendant names the current cell ----------
  function cursorIndex() {
    if (cursor.id === "head") return -1;
    if (cursor.id instanceof Group) return items.findIndex((it) => it instanceof Group && it.label === cursor.id.label);
    return indexOfId(cursor.id);
  }
  function reveal(i) {
    if (i >= 0) {
      const lead = tops && isRow(items[i]) ? GROUP_H : 0;
      const bodyH = size.h - HEAD_H;
      if (top(i) - lead < scrollTop) setScroll(top(i) - lead);
      else if (top(i + 1) > scrollTop + bodyH) setScroll(top(i + 1) - bodyH);
    }
    const c = cols.find((x) => x.key === cursor.col);
    if (!c || c.frozen) return;
    const frozenW = cols.filter((x) => x.frozen).reduce((s, x) => s + x.width, 0);
    if (c.left - frozenW < o.wrap.scrollLeft) o.wrap.scrollLeft = c.left - frozenW;
    else if (c.left + c.width > o.wrap.scrollLeft + size.w) o.wrap.scrollLeft = Math.min(c.left - frozenW, c.left + c.width - size.w);
  }
  function setScroll(y) {
    o.wrap.scrollTop = y;
    scrollTop = o.wrap.scrollTop;
  }
  function moveCursor(i, dir, e) {
    const prev = cursorIndex();
    let at = Math.max(-1, Math.min(items.length - 1, i));
    if (items[at] === GAP) at += dir;
    const item = items[at];
    cursor.id = at < 0 ? "head" : item instanceof Group ? item : o.rowId(item);
    reveal(at);
    renderBody(!(item instanceof Group) && !(items[prev] instanceof Group));
    if (at >= 0 && isRow(item) && !e.ctrlKey && !e.metaKey) {
      const from = indexOfId(anchor);
      if (e.shiftKey && from >= 0) select(idsBetween(from, at));
      else select([cursor.id], cursor.id);
    }
    paintCursor();
  }
  function moveColCursor(dir) {
    const k = cols.findIndex((c) => c.key === cursor.col);
    cursor.col = cols[Math.max(0, Math.min(cols.length - 1, k + dir))].key;
    reveal(-1);
    paintCursor();
  }
  function headKey(e) {
    const key = cursor.col;
    const mod = e.ctrlKey || e.metaKey;
    const dir = e.key === "ArrowLeft" ? -1 : e.key === "ArrowRight" ? 1 : 0;
    if (dir && mod && e.shiftKey) header.resizeBy(key, dir * 8);
    else if (dir && mod) {
      header.move(key, dir);
      reveal(-1);
    } else if (dir && e.shiftKey) {
      if (!header.colSel.size) header.clickCol(key, {});
      moveColCursor(dir);
      header.clickCol(cursor.col, { shiftKey: true });
    } else if (e.key === " ") header.clickCol(key, { ctrlKey: true });
    else if (mod && e.key.toLowerCase() === "a") header.toggleAll();
    else if (e.key === "Enter") o.onHeaderMenu(o.cols.find((c) => c.key === key), header.thOf(key).querySelector("[data-cf-col]"));
    else return false;
    return true;
  }
  function onKey(e) {
    if (e.target !== o.wrap || e.altKey) return;
    if (edit) {
      const i = indexOfId(edit.id);
      if (e.key === "Tab" || i < 0) return;
      e.preventDefault();
      reveal(i);
      renderBody(true);
      const f = edit.ent.tr.querySelector("input, button");
      if (f) f.focus();
      return;
    }
    if (!cols.length) return;
    if (!cols.some((c) => c.key === cursor.col)) cursor.col = cols[0].key;
    const at = cursorIndex();
    const item = items[at];
    const page = Math.max(1, Math.floor((size.h - HEAD_H) / ROW_H) - 1);
    const mod = e.ctrlKey || e.metaKey;
    if (cursor.id === "head" && headKey(e)) { /* handled */ }
    else if (e.key === "ArrowDown") moveCursor(cursor.id === null ? 0 : at + 1, 1, e);
    else if (e.key === "ArrowUp") moveCursor(cursor.id === null ? 0 : at - 1, -1, e);
    else if (e.key === "PageDown") moveCursor(at + page, 1, e);
    else if (e.key === "PageUp") moveCursor(Math.max(0, at - page), 1, e);
    else if (e.key === "Home" && mod) moveCursor(0, 1, { shiftKey: e.shiftKey });
    else if (e.key === "End" && mod) moveCursor(items.length - 1, -1, { shiftKey: e.shiftKey });
    else if (e.key === "Home") moveColCursor(-cols.length);
    else if (e.key === "End") moveColCursor(cols.length);
    else if (item instanceof Group && (e.key === "Enter" || e.key === " " || e.key === (collapsed.has(item.label) ? "ArrowRight" : "ArrowLeft"))) toggleGroup(item.label);
    else if (item instanceof Group && e.key === "F2") {
      const ent = live.find((x) => x.item === item) || pinned;
      if (ent) o.onGroupMenu(item, ent.tr.querySelector("[data-grp-menu]"));
    } else if (e.key === "ArrowLeft") moveColCursor(-1);
    else if (e.key === "ArrowRight") moveColCursor(1);
    else if (e.key === " " && item) select(mod ? toggled(cursor.id) : [cursor.id], cursor.id);
    else if (mod && e.key.toLowerCase() === "a") selectAll();
    else if ((e.key === "Enter" || e.key === "F2") && item && isRow(item)) o.onOpen(item, cursor.col);
    else if (e.key === "Escape" && (sel.size || header.colSel.size)) {
      clearCols();
      select([], null);
    } else return;
    o.wrap.classList.add("kbd-nav"); // the cell cursor shows for keyboard users only
    e.preventDefault();
  }
  o.wrap.addEventListener("keydown", onKey);
  // The ring sits on the box around the table: inside it the sticky header and columns would cover it.
  // A mouse click hands the focus over by script, and coming from a text field that still counts as :focus-visible.
  const ring = o.wrap.parentNode.classList;
  let byMouse = false;
  document.addEventListener("mousedown", () => { byMouse = true; ring.remove("kbd-focus"); }, true);
  document.addEventListener("keydown", () => { byMouse = false; }, true);
  o.wrap.addEventListener("focus", () => ring.toggle("kbd-focus", !byMouse && o.wrap.matches(":focus-visible")));
  o.wrap.addEventListener("blur", () => ring.remove("kbd-focus"));
  // The keyboard comes back from the filter field: the current cell shows it, not a frame around the table. An empty table has only the frame.
  function focusCell() {
    if (cursorIndex() < 0) {
      const row = items.find((it) => isRow(it) && sel.has(o.rowId(it))) || items.find(isRow);
      cursor.id = row ? o.rowId(row) : null;
    }
    if (!cols.some((c) => c.key === cursor.col)) cursor.col = cols.length ? cols[0].key : null;
    const shown = cursor.id !== null && cursor.col !== null;
    if (shown) {
      reveal(cursorIndex());
      renderBody(true);
      paintCursor();
    }
    o.wrap.classList.toggle("kbd-nav", shown);
    o.wrap.focus({ preventScroll: true });
    if (shown) ring.remove("kbd-focus");
  }

  o.thead.addEventListener("click", (e) => {
    const b = e.target.closest("button");
    if (!b) return;
    const d = b.dataset;
    const col = (key) => o.cols.find((c) => c.key === key);
    if (d.colSelAll) header.toggleAll();
    else if (d.colUnfreeze) api.setFrozen(d.colUnfreeze, false);
    else if (d.colFilterFocus) o.onColumnFilter(col(d.colFilterFocus), b);
    else if (d.colGroupClear) api.setGroup(null);
    else if (d.sortFlip) api.setSort(d.sortFlip, sorts.find((s) => s.key === d.sortFlip).dir === "asc" ? "desc" : "asc");
    else if (d.cfCol) o.onHeaderMenu(col(d.cfCol), b);
  });

  o.wrap.addEventListener("scroll", () => {
    if (!raf) raf = requestAnimationFrame(() => {
      raf = 0;
      scrollTop = o.wrap.scrollTop;
      renderBody(true);
    });
  }, { passive: true });
  new ResizeObserver(() => {
    size = { w: o.wrap.clientWidth, h: o.wrap.clientHeight };
    syncWidths();
    renderBody(true);
  }).observe(o.wrap);

  o.table.setAttribute("role", "presentation");
  o.thead.setAttribute("role", "rowgroup");
  o.tbody.setAttribute("role", "rowgroup");
  o.wrap.setAttribute("role", "grid");
  o.wrap.setAttribute("aria-multiselectable", "true");
  o.wrap.setAttribute("aria-label", o.gridLabel);
  const help = el("div", "pw-sr-only", t("Office_GridHelp"));
  help.id = "ordersGridHelp";
  o.wrap.parentNode.appendChild(help);
  o.wrap.setAttribute("aria-describedby", help.id);

  function resort() {
    mark("pw-table-sort", () => {
      sortSource();
      layoutItems();
    });
    header.render();
    renderBody(false);
    o.onSort();
  }

  const api = {
    // New load or a changed row set. While a row is being edited the rows wait, so typing is never overwritten.
    setRows(rows, match) {
      if (edit) {
        edit.late = [rows, match];
        return;
      }
      source = rows;
      matchAt = match;
      ranks = new Map();
      mark("pw-table-sort", () => {
        sortSource();
        layoutItems();
      });
      renderBody(false);
      afterItems();
      warmRanks();
    },
    setMatch(match) {
      if (edit) {
        edit.late = [edit.late ? edit.late[0] : source, match];
        return;
      }
      matchAt = match;
      mark("pw-table-sort", layoutItems);
      header.render(); // funnel marks
      renderBody(false);
      afterItems();
    },
    render() {
      o.onBeforeChange();
      if (o.wrap.clientHeight) size = { w: o.wrap.clientWidth, h: o.wrap.clientHeight };
      renderAll();
    },
    // Mockup setOrderSort: a new column is added as the last sort level, the same direction again removes it.
    setSort(key, dir) {
      o.onBeforeChange();
      const at = sorts.findIndex((s) => s.key === key);
      if (at < 0) sorts.push({ key, dir });
      else if (sorts[at].dir === dir) sorts.splice(at, 1);
      else sorts[at].dir = dir;
      resort();
    },
    clearSorts: () => api.setSorts([]),
    setSorts(list) {
      o.onBeforeChange();
      sorts = list.map((s) => ({ key: s.key, dir: s.dir }));
      resort();
    },
    setGroup(key) {
      o.onBeforeChange();
      groupKey = key;
      collapsed.clear();
      resort();
    },
    collapse(labels, on) {
      o.onBeforeChange();
      (labels || groups.map((g) => g.label)).forEach((l) => { if (on) collapsed.add(l); else collapsed.delete(l); });
      layoutItems();
      renderBody(false);
    },
    isCollapsed: (label) => collapsed.has(label),
    setFrozen(key, on) {
      o.onBeforeChange();
      o.cols.find((c) => c.key === key).frozen = on;
      renderAll();
      o.onLayout();
    },
    setVisible(key, on) {
      o.onBeforeChange();
      o.cols.find((c) => c.key === key).visible = on;
      header.colSel.delete(key);
      renderAll();
      o.onLayout();
    },
    moveCol: header.move,
    canMoveCol: header.canMove,
    autoFit: header.autoFit,
    // Swaps one row for its edit form. editor(colKey) returns the control of an editable cell, or null to keep the value.
    beginEdit(id, editor) {
      const i = indexOfId(id);
      if (i < 0) return null;
      reveal(i);
      const ent = newRow();
      ent.tr.className = "row-editing";
      cols.forEach((c, k) => {
        const node = editor(c.key);
        if (!node) return;
        ent.tds[k].pwEdit = true;
        ent.tds[k].appendChild(node);
      });
      edit = { id, ent, late: null };
      renderBody(false);
      return ent.tr;
    },
    endEdit() {
      if (!edit) return;
      const { late, ent } = edit;
      const hadFocus = ent.tr.contains(document.activeElement);
      edit = null;
      live = live.filter((e) => e !== ent);
      ent.tr.remove();
      renderBody(false);
      if (hadFocus) o.wrap.focus({ preventScroll: true });
      if (late) api.setRows(late[0], late[1]);
    },
    get sorts() { return sorts.slice(); },
    get groupBy() { return groupKey; },
    get view() { return view; },
    get late() { return Boolean(edit && edit.late); }, // newer rows wait for the end of the edit
    get selected() { return Array.from(sel); },
    select,
    selectAll,
    clearCols,
    focusCell,
    scrollToId(id) {
      const i = indexOfId(id);
      if (i >= 0) setScroll(Math.max(0, top(i) - size.h / 2));
    }
  };
  return api;
}
