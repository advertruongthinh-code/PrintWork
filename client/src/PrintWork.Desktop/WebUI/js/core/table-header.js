// Header row of the Office table: cached cells, column selection, drag-reorder of a contiguous block, resize, auto-fit.
import { el, ico, t } from "./store.js";
import { announce } from "./popover-menu.js";
import { animateFlip } from "./flip.js";

const MIN_W = 68;
const MAX_W = 780;
const GHOST_OPACITY = [1, 0.72, 0.46, 0.24, 0.10];
const GHOST_SCALE = [1, 0.96, 0.92, 0.88, 0.84];
// What follows the pointer while columns or cards are dragged: stacked labels that fade out.
export function dragGhost(labels) {
  const ghost = el("div", "dnd-col-ghost" + (labels.length >= 4 ? " has-fade-tail" : ""));
  labels.slice(0, GHOST_OPACITY.length).forEach((label, i) => {
    const card = el("span", "dnd-col-card", label);
    card.style.setProperty("z-index", String(GHOST_OPACITY.length - i));
    card.style.setProperty("opacity", String(GHOST_OPACITY[i]));
    card.style.setProperty("transform", "scale(" + GHOST_SCALE[i] + ")");
    ghost.appendChild(card);
  });
  return ghost;
}

// tb (from table-controller): {info(), sorts(), groupBy(), cursorCol(), rows(), changed(save), widths(), clearCursor()}
// o.simple: one funnel per column (simple-table.js) in place of the state buttons and the column menu; o.hideLocks: a table that is read-only as a whole.
export function createHeader(o, tb) {
  const colSel = new Set();
  let colAnchor = null;
  const cache = new Map(); // key -> {sig, th}
  const tr = el("tr");
  const fill = el("th", "gh-fill-col");
  fill.setAttribute("role", "presentation");
  tr.setAttribute("role", "row");
  tr.setAttribute("aria-rowindex", "1");
  tr.appendChild(fill);
  o.thead.appendChild(tr);

  const keys = () => tb.info().map((c) => c.key);
  const colOf = (key) => o.cols.find((c) => c.key === key);
  const locked = (key) => !o.hideLocks && o.readOnlyCols.has(key);

  function stateBtn(cls, attr, key, tip) {
    const b = el("button", cls);
    b.type = "button";
    b.tabIndex = -1; // the grid is one tab stop; every action is also in the column menu
    b.dataset[attr] = key;
    b.dataset.tip = tip;
    b.setAttribute("aria-label", tip);
    return b;
  }

  function buildTh(c, sortAt, filtered, grouped, isFirst) {
    const s = tb.sorts()[sortAt];
    const th = el("th");
    th.setAttribute("role", "columnheader");
    th.dataset.colKey = th.dataset.flipKey = c.key;
    const inner = el("div", "th-inner");
    const left = el("span", "th-head-left");
    if (locked(c.key)) {
      const ro = el("span", "col-ro-ico");
      ro.dataset.tip = t("Office_ReadOnlyColTip");
      ro.setAttribute("role", "img");
      ro.setAttribute("aria-label", t("Office_ReadOnlyCol"));
      ro.appendChild(ico("lock", 11.5, 2));
      left.appendChild(ro);
    }
    left.appendChild(el("span", "th-label", o.label(c)));
    const actions = el("span", "th-actions");
    const add = (b, icon) => { b.appendChild(icon); actions.appendChild(b); };
    if (o.simple) {
      const funnel = stateBtn("col-filter-btn" + (filtered ? " active" : ""), "cfCol", c.key, t("Filter_ColumnTip") + ": " + o.label(c));
      funnel.dataset.tip = t("Filter_ColumnTip");
      funnel.dataset.popTrigger = "1";
      funnel.tabIndex = 0;
      add(funnel, ico("funnel", 10));
    }
    if (c.frozen) add(stateBtn("gh-col-state-btn", "colUnfreeze", c.key, t("Office_FrozenTip")), ico("pin", 12, 1.9));
    if (filtered && !o.simple) add(stateBtn("gh-col-state-btn", "colFilterFocus", c.key, t("Office_FilteredTip")), ico("funnel", 12, 1.9));
    if (grouped) add(stateBtn("gh-col-state-btn", "colGroupClear", c.key, t("Office_GroupedTip")), ico("rows-2", 12, 1.9));
    if (s && !o.simple) {
      const st = stateBtn("gh-sort-toggle num", "sortFlip", c.key, t("Office_SortFlipTip", sortAt + 1, t(s.dir === "asc" ? "Office_Asc" : "Office_Desc")));
      add(st, ico(s.dir === "asc" ? "sort-asc" : "sort-desc", 13));
      st.appendChild(el("span", null, String(sortAt + 1)));
    }
    if (!o.simple) {
      const menu = stateBtn("col-filter-btn" + (s || filtered || grouped ? " active" : ""), "cfCol", c.key, t("Office_ColumnOptions"));
      menu.dataset.popTrigger = "1";
      menu.setAttribute("aria-haspopup", "menu");
      add(menu, ico("ellipsis", 14));
    }
    inner.appendChild(left);
    inner.appendChild(actions);
    th.appendChild(inner);
    const rz = el("span", "col-resizer");
    rz.dataset.colResize = c.key;
    th.appendChild(rz);
    if (isFirst) {
      const all = stateBtn("col-sel-all-btn", "colSelAll", "1", t("Office_SelectAllCols"));
      const tri = ico("", 14);
      const path = document.createElementNS("http://www.w3.org/2000/svg", "path");
      tri.setAttribute("viewBox", "0 0 14 14");
      path.setAttribute("d", "M1 1h12L1 13z");
      path.setAttribute("fill", "currentColor");
      path.setAttribute("stroke", "none");
      tri.appendChild(path);
      all.appendChild(tri);
      th.appendChild(all);
    }
    return th;
  }

  // Only header cells whose state changed are rebuilt; the row is re-ordered in place.
  function render() {
    const info = tb.info();
    const sorts = tb.sorts();
    const filtered = o.filteredKeys();
    const cursorCol = tb.cursorCol();
    let ref = tr.firstChild;
    info.forEach((c, i) => {
      const sortAt = sorts.findIndex((s) => s.key === c.key);
      const s = sorts[sortAt];
      const sig = [i === 0, c.frozen, sortAt, s && s.dir, filtered.has(c.key), tb.groupBy() === c.key, o.label(c)].join("|");
      let hit = cache.get(c.key);
      if (!hit || hit.sig !== sig) {
        const th = buildTh(c, sortAt, filtered.has(c.key), tb.groupBy() === c.key, i === 0);
        if (hit) {
          if (hit.th === ref) ref = hit.th.nextSibling;
          hit.th.remove();
        }
        hit = { sig, th };
        cache.set(c.key, hit);
      }
      const th = hit.th;
      const cls = "col-draggable " + c.base + (s && !o.simple ? " col-sorted" : "") + (filtered.has(c.key) && !o.simple ? " col-filtered" : "") + (tb.groupBy() === c.key ? " col-grouped" : "") + (cursorCol === c.key ? " cell-cursor" : "");
      if (th.className !== cls) th.className = cls;
      if (cursorCol === c.key) th.id = "ordersCursorCell"; else th.removeAttribute("id");
      th.setAttribute("aria-colindex", String(i + 1));
      th.setAttribute("aria-sort", s ? (s.dir === "asc" ? "ascending" : "descending") : "none");
      th.setAttribute("aria-selected", String(colSel.has(c.key)));
      const left = c.frozen ? c.left + "px" : "";
      if (th.style.left !== left) th.style.left = left;
      if (th === ref) ref = ref.nextSibling;
      else tr.insertBefore(th, ref);
    });
    while (ref && ref !== fill) {
      const next = ref.nextSibling;
      cache.delete(ref.dataset.colKey);
      ref.remove();
      ref = next;
    }
    const all = tr.querySelector(".col-sel-all-btn");
    if (all) {
      const on = info.length > 0 && info.every((c) => colSel.has(c.key));
      all.classList.toggle("active", on);
      all.dataset.tip = t(on ? "Office_DeselectAllCols" : "Office_SelectAllCols");
      all.setAttribute("aria-label", all.dataset.tip);
      all.setAttribute("aria-pressed", String(on));
    }
  }

  // ---------- Column selection ----------
  function selectCols(list, anchor) {
    colSel.clear();
    list.forEach((k) => colSel.add(k));
    if (anchor !== undefined) colAnchor = anchor;
    tb.changed(false);
  }
  function clickCol(key, e) {
    const vis = keys();
    if (e.shiftKey && vis.indexOf(colAnchor) >= 0) {
      const a = vis.indexOf(colAnchor);
      const b = vis.indexOf(key);
      const range = vis.slice(Math.min(a, b), Math.max(a, b) + 1);
      selectCols(e.ctrlKey || e.metaKey ? Array.from(colSel).concat(range) : range);
    } else if (e.ctrlKey || e.metaKey) {
      selectCols(colSel.has(key) ? Array.from(colSel).filter((k) => k !== key) : Array.from(colSel).concat([key]), key);
    } else selectCols(colSel.has(key) && colSel.size === 1 ? [] : [key], key);
  }
  function toggleAll() {
    const vis = keys();
    selectCols(vis.every((k) => colSel.has(k)) ? [] : vis, vis[0]);
  }

  // ---------- Reorder ----------
  // The contiguous selected run around key, limited to its frozen or scrolling zone. Returns visible indexes [l, r].
  function blockAt(key) {
    const info = tb.info();
    const at = info.findIndex((c) => c.key === key);
    let l = at;
    let r = at;
    if (colSel.has(key)) {
      const joins = (c) => c && colSel.has(c.key) && c.frozen === info[at].frozen;
      while (joins(info[l - 1])) l--;
      while (joins(info[r + 1])) r++;
    }
    return [l, r];
  }
  // slot: visible index the block lands before (length = after the last column).
  function dropAt(l, r, slot) {
    if (slot >= l && slot <= r + 1) return;
    const vis = keys();
    const moved = vis.slice(l, r + 1);
    const rest = o.cols.filter((c) => moved.indexOf(c.key) < 0);
    const at = slot < vis.length ? rest.findIndex((c) => c.key === vis[slot]) : rest.findIndex((c) => c.key === vis[vis.length - 1]) + 1;
    const block = moved.map(colOf);
    rest.splice(at, 0, ...block);
    o.cols.splice(0, o.cols.length, ...rest);
    tb.changed(true);
  }
  function canMove(key, dir) {
    const info = tb.info();
    const [l, r] = blockAt(key);
    const next = info[dir < 0 ? l - 1 : r + 1];
    return Boolean(next && next.frozen === info[l].frozen);
  }
  // Non-drag path (column menu, Ctrl+arrow): moves the column, or its selected block, by one place.
  function move(key, dir) {
    if (!canMove(key, dir)) return;
    const [l, r] = blockAt(key);
    dropAt(l, r, dir < 0 ? l - 1 : r + 2);
    announce(t("Office_ColMoved", o.label(colOf(key)), keys().indexOf(key) + 1, keys().length));
  }

  o.thead.addEventListener("pointerdown", (e) => {
    const th = e.target.closest("th[data-col-key]");
    if (!th || e.button !== 0 || e.target.closest("button, .col-resizer")) return;
    o.onBeforeChange();
    const key = th.dataset.colKey;
    const [l, r] = blockAt(key);
    const info = tb.info();
    const frozenCount = info.filter((c) => c.frozen).length;
    const lo = info[l].frozen ? 0 : frozenCount;
    const hi = info[l].frozen ? frozenCount : info.length;
    let ghost = null;
    let line = null;
    let slot = -1;
    const place = (x) => {
      const wr = o.wrap.getBoundingClientRect();
      let best = Infinity;
      let at = 0;
      for (let i = lo; i <= hi; i++) {
        if (i > l && i <= r) continue; // inside the dragged block
        const edge = i < info.length ? cache.get(info[i].key).th.getBoundingClientRect().left : cache.get(info[i - 1].key).th.getBoundingClientRect().right;
        if (Math.abs(x - edge) < best) { best = Math.abs(x - edge); slot = i; at = edge; }
      }
      line.style.setProperty("left", Math.max(0, at - wr.left + o.wrap.scrollLeft - 1.5) + "px");
    };
    const onMove = (ev) => {
      if (!ghost) {
        if (Math.hypot(ev.clientX - e.clientX, ev.clientY - e.clientY) < 5) return;
        document.body.classList.add("is-col-dragging");
        line = el("div", "col-drop-indicator");
        line.style.setProperty("height", Math.max(o.wrap.clientHeight, o.table.offsetHeight) + "px");
        o.wrap.appendChild(line);
        ghost = dragGhost(info.slice(l, r + 1).map(o.label));
        document.body.appendChild(ghost);
      }
      ghost.style.setProperty("left", ev.clientX + 12 + "px");
      ghost.style.setProperty("top", ev.clientY - 14 + "px");
      const wr = o.wrap.getBoundingClientRect();
      if (ev.clientX < wr.left + 32) o.wrap.scrollLeft -= 12;
      else if (ev.clientX > wr.right - 32) o.wrap.scrollLeft += 12;
      place(ev.clientX);
    };
    const stop = () => {
      document.removeEventListener("pointermove", onMove);
      document.removeEventListener("pointerup", onUp);
      document.removeEventListener("pointercancel", stop);
      document.removeEventListener("keydown", onKey, true);
      document.body.classList.remove("is-col-dragging");
      if (ghost) { ghost.remove(); line.remove(); }
    };
    const onUp = (ev) => {
      stop();
      if (ghost) animateFlip(tr, () => dropAt(l, r, slot));
      else clickCol(key, ev);
    };
    const onKey = (ev) => {
      if (ev.key !== "Escape") return;
      ev.preventDefault();
      ev.stopPropagation();
      stop();
    };
    document.addEventListener("pointermove", onMove);
    document.addEventListener("pointerup", onUp);
    document.addEventListener("pointercancel", stop);
    document.addEventListener("keydown", onKey, true);
  });

  // ---------- Resize ----------
  const resizeKeys = (key) => (colSel.has(key) ? keys().filter((k) => colSel.has(k)) : [key]);
  function resizeBy(key, dx) {
    resizeKeys(key).map(colOf).forEach((c) => { c.width = Math.max(MIN_W, Math.min(MAX_W, c.width + dx)); });
    tb.changed(true);
  }
  o.thead.addEventListener("mousedown", (e) => {
    const rz = e.target.closest("[data-col-resize]");
    if (!rz || e.button !== 0) return;
    e.preventDefault();
    o.onBeforeChange();
    const targets = resizeKeys(rz.dataset.colResize).map((k) => ({ c: colOf(k), w: colOf(k).width }));
    rz.classList.add("active");
    document.body.classList.add("is-col-resizing");
    const onMove = (ev) => {
      targets.forEach((x) => { x.c.width = Math.max(MIN_W, Math.round(x.w + ev.clientX - e.clientX)); });
      tb.changed(false);
    };
    const stop = () => {
      rz.classList.remove("active");
      document.body.classList.remove("is-col-resizing");
      document.removeEventListener("mousemove", onMove);
      document.removeEventListener("mouseup", onUp);
      document.removeEventListener("keydown", onKey, true);
    };
    const onUp = () => {
      stop();
      o.onLayout();
    };
    const onKey = (ev) => {
      if (ev.key !== "Escape") return;
      ev.preventDefault();
      ev.stopPropagation();
      stop();
      targets.forEach((x) => { x.c.width = x.w; });
      tb.changed(false);
    };
    document.addEventListener("mousemove", onMove);
    document.addEventListener("mouseup", onUp);
    document.addEventListener("keydown", onKey, true);
  });
  o.thead.addEventListener("dblclick", (e) => {
    const rz = e.target.closest("[data-col-resize]");
    if (!rz) return;
    autoFit(resizeKeys(rz.dataset.colResize));
    o.onLayout();
  });

  // Mockup autoFitTableColumn: header label + controls, or the widest rendered cell.
  let measureCtx = null;
  function textPx(text, font) {
    if (!measureCtx) measureCtx = document.createElement("canvas").getContext("2d");
    measureCtx.font = font;
    return Math.ceil(measureCtx.measureText(text).width);
  }
  const fontOf = (n) => { const s = getComputedStyle(n); return s.fontWeight + " " + s.fontSize + " " + s.fontFamily; };
  function autoFit(only) {
    const family = getComputedStyle(o.table).fontFamily;
    tb.info().forEach((c, i) => {
      if (only && only.indexOf(c.key) < 0) return;
      const th = cache.get(c.key).th;
      let w = textPx(o.label(c), "600 12.5px " + family) + (locked(c.key) ? 18 : 0) + th.querySelector(".th-actions").getBoundingClientRect().width + 36;
      tb.rows().forEach((row) => {
        const cell = row.children[i];
        const chips = cell.querySelectorAll(".finish-chip");
        const input = cell.querySelector("input");
        const pick = cell.querySelector(".pw-cell-pick-val");
        const around = (n) => cell.offsetWidth - n.clientWidth + 4; // paddings and icons beside the text
        const menuBtn = cell.querySelector(".cell-menu-btn");
        let cw = 24 + (chips.length - 1) * 4 + (menuBtn ? menuBtn.getBoundingClientRect().width + 10 : 0);
        if (chips.length) chips.forEach((ch) => { cw += ch.getBoundingClientRect().width; });
        else if (input) cw = textPx(input.value || input.placeholder, "400 12.5px " + getComputedStyle(input).fontFamily) + around(input) + 12;
        else if (pick) cw = textPx(pick.textContent, "400 12.5px " + family) + around(pick);
        else cw = textPx(cell.textContent, fontOf(cell)) + 28 + (cell.querySelector(".badge") ? 30 : 0) + (i === 0 ? 6 : 0);
        if (cw > w) w = cw;
      });
      colOf(c.key).width = Math.max(MIN_W, Math.min(MAX_W, Math.ceil(w)));
    });
    tb.changed(false);
  }

  return { render, colSel, selectCols, clickCol, toggleAll, move, canMove, resizeBy, autoFit, thOf: (key) => cache.get(key).th };
}
