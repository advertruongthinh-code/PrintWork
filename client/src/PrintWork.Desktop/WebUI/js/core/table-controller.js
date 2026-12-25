// Windowed GitHub-style table: colgroup + gh-fill-col, frozen columns, multi-sort, resize, row selection.
// Renders only the rows around the viewport (spec section 7: <= 2,000 rows, P95 <= 16 ms per interaction).
import { el, ico, clear, t } from "./store.js";

const ROW_H = 37; // .pw-table tbody tr height in printwork-office.css
const OVERSCAN = 4;
const COLLATOR = new Intl.Collator("vi"); // localeCompare(.., "vi") per comparison costs ~150 ms on 2,000 rows

export function createTable(o) {
  // o: {wrap, table, thead, tbody, cols (array, mutated in place), rowId, cell(row, col, td), sortValue(row, key),
  //     label(col), readOnlyCols (Set), onSelect(ids, anchorId), onOpen(row), onHeaderMenu(col, btn), onLayout(), emptyText}
  const sel = new Set();
  let anchor = null;
  let rows = [];
  let view = [];
  let sorts = [];
  let raf = 0;
  const visCols = () => o.cols.filter((c) => c.visible);

  function mark(name, fn) {
    performance.mark(name + ":start");
    fn();
    performance.mark(name + ":end");
    performance.measure(name, name + ":start", name + ":end");
  }

  function sortView() {
    view = rows.slice();
    if (!sorts.length) return;
    const blank = (x) => x === null || x === undefined || x === "";
    // Strings are collated once per distinct value, then compared as ranks (2,000 rows have few distinct values).
    const keyed = sorts.map((s) => {
      const raw = view.map((r) => o.sortValue(r, s.key));
      if (!raw.some((x) => typeof x === "string" && x !== "")) return raw;
      const uniq = Array.from(new Set(raw.filter((x) => !blank(x)).map(String))).sort(COLLATOR.compare);
      const rank = new Map(uniq.map((v, i) => [v, i]));
      return raw.map((x) => (blank(x) ? null : rank.get(String(x))));
    });
    const idx = view.map((_, i) => i);
    idx.sort((a, b) => {
      for (let k = 0; k < sorts.length; k++) {
        const x = keyed[k][a];
        const y = keyed[k][b];
        if (x === y) continue;
        if (blank(x)) return 1; // blanks last in both directions
        if (blank(y)) return -1;
        const c = x - y;
        if (c !== 0) return sorts[k].dir === "asc" ? c : -c;
      }
      return o.rowId(view[a]) - o.rowId(view[b]);
    });
    view = idx.map((i) => view[i]);
  }

  function frozenOffsets(cols) {
    let left = 0;
    let last = null;
    const map = new Map();
    cols.forEach((c) => {
      if (c.frozen) {
        map.set(c.key, left);
        left += c.width;
        last = c.key;
      }
    });
    return { map, last };
  }

  function syncWidths(cols) {
    let cg = o.table.querySelector("colgroup");
    if (!cg) {
      cg = document.createElement("colgroup");
      o.table.insertBefore(cg, o.table.firstChild);
    }
    clear(cg);
    let sum = 0;
    cols.forEach((c) => {
      const col = document.createElement("col");
      col.style.setProperty("width", c.width + "px");
      cg.appendChild(col);
      sum += c.width;
    });
    const fill = Math.max(0, o.wrap.clientWidth - sum);
    const fc = document.createElement("col");
    fc.style.setProperty("width", fill + "px");
    cg.appendChild(fc);
    o.table.style.setProperty("width", sum + fill + "px");
  }

  function renderHead() {
    const cols = visCols();
    syncWidths(cols);
    const { map, last } = frozenOffsets(cols);
    const tr = el("tr");
    cols.forEach((c) => {
      const si = sorts.findIndex((s) => s.key === c.key);
      const th = el("th", [c.right ? "align-right" : "", si >= 0 ? "col-sorted" : "", c.frozen ? "col-frozen" : "", c.key === last ? "col-frozen-edge" : ""].join(" ").trim());
      th.dataset.colKey = c.key;
      th.style.setProperty("width", c.width + "px");
      if (c.frozen) th.style.setProperty("left", map.get(c.key) + "px");
      const inner = el("div", "th-inner");
      const left = el("span", "th-head-left");
      if (o.readOnlyCols && o.readOnlyCols.has(c.key)) {
        const ro = el("span", "col-ro-ico");
        ro.dataset.tip = t("Office_ReadOnlyColTip");
        ro.setAttribute("aria-label", t("Office_ReadOnlyCol"));
        ro.appendChild(ico("lock", 11.5, 2));
        left.appendChild(ro);
      }
      left.appendChild(el("span", "th-label", o.label(c)));
      const actions = el("span", "th-actions");
      if (c.frozen) {
        const pin = el("button", "gh-col-state-btn");
        pin.type = "button";
        pin.dataset.colUnfreeze = c.key;
        pin.dataset.tip = t("Office_FrozenTip");
        pin.appendChild(ico("pin", 12, 1.9));
        actions.appendChild(pin);
      }
      if (si >= 0) {
        const st = el("button", "gh-sort-toggle num");
        st.type = "button";
        st.dataset.sortFlip = c.key;
        st.appendChild(ico(sorts[si].dir === "asc" ? "sort-asc" : "sort-desc", 13));
        st.appendChild(el("span", null, String(si + 1)));
        actions.appendChild(st);
      }
      const menu = el("button", "col-filter-btn" + (si >= 0 ? " active" : ""));
      menu.type = "button";
      menu.dataset.cfCol = c.key;
      menu.dataset.popTrigger = "1";
      menu.dataset.tip = t("Office_ColumnOptions");
      menu.setAttribute("aria-label", t("Office_ColumnOptions"));
      menu.appendChild(ico("ellipsis", 14));
      actions.appendChild(menu);
      inner.appendChild(left);
      inner.appendChild(actions);
      th.appendChild(inner);
      const rz = el("span", "col-resizer");
      rz.dataset.colResize = c.key;
      th.appendChild(rz);
      tr.appendChild(th);
    });
    tr.appendChild(el("th", "gh-fill-col"));
    clear(o.thead).appendChild(tr);
  }

  function spacer(h, span) {
    const tr = el("tr", "pw-vspacer");
    const td = el("td");
    td.colSpan = span;
    td.style.setProperty("height", h + "px");
    tr.appendChild(td);
    return tr;
  }

  function renderBody() {
    mark("pw-table-render", () => {
      const cols = visCols();
      const span = cols.length + 1;
      const frag = document.createDocumentFragment();
      if (!view.length) {
        const tr = el("tr");
        const td = el("td", "pw-empty-cell", o.emptyText());
        td.colSpan = span;
        tr.appendChild(td);
        frag.appendChild(tr);
      } else {
        const { map, last } = frozenOffsets(cols);
        const first = Math.max(0, Math.floor(o.wrap.scrollTop / ROW_H) - OVERSCAN);
        const count = Math.ceil(o.wrap.clientHeight / ROW_H) + OVERSCAN * 2;
        const end = Math.min(view.length, first + count);
        if (first > 0) frag.appendChild(spacer(first * ROW_H, span));
        for (let i = first; i < end; i++) {
          const r = view[i];
          const id = o.rowId(r);
          const tr = el("tr", sel.has(id) ? "selected" : "");
          tr.dataset.rowIdx = String(i);
          tr.dataset.id = String(id);
          cols.forEach((c) => {
            const td = el("td", [c.right ? "align-right" : "", c.frozen ? "col-frozen" : "", c.key === last ? "col-frozen-edge" : ""].join(" ").trim());
            td.dataset.colKey = c.key;
            if (c.frozen) td.style.setProperty("left", map.get(c.key) + "px");
            o.cell(r, c, td);
            tr.appendChild(td);
          });
          tr.appendChild(el("td", "gh-fill-spacer"));
          frag.appendChild(tr);
        }
        if (end < view.length) frag.appendChild(spacer((view.length - end) * ROW_H, span));
      }
      clear(o.tbody).appendChild(frag);
    });
  }

  // Default auto-fit of the mockup (autoFitTableColumn): header label + controls, or the widest rendered cell.
  let measureCtx = null;
  function textPx(text, font) {
    if (!measureCtx) measureCtx = document.createElement("canvas").getContext("2d");
    measureCtx.font = font;
    return Math.ceil(measureCtx.measureText(text).width);
  }
  function autoFit() {
    const family = getComputedStyle(o.table).fontFamily;
    const rowsEls = Array.from(o.tbody.querySelectorAll("tr[data-row-idx]"));
    o.thead.querySelectorAll("th[data-col-key]").forEach((th) => {
      const c = o.cols.find((x) => x.key === th.dataset.colKey);
      if (!c) return;
      const act = th.querySelector(".th-actions");
      const label = th.querySelector(".th-label");
      let w = textPx(label ? label.textContent : "", "600 12.5px " + family) + (th.querySelector(".col-ro-ico") ? 18 : 0) + (act ? act.getBoundingClientRect().width + 10 : 10) + 26;
      rowsEls.forEach((tr) => {
        const cell = tr.querySelector('td[data-col-key="' + c.key + '"]');
        if (!cell) return;
        const chips = cell.querySelectorAll(".finish-chip");
        let cw;
        if (chips.length) {
          cw = 24 + (chips.length - 1) * 4;
          chips.forEach((ch) => { cw += ch.getBoundingClientRect().width; });
        } else {
          const code = cell.querySelector(".cell-code");
          cw = textPx(cell.textContent.replace(/\s+/g, " ").trim(), (code ? "650" : "500") + " 13px " + family) + 28 + (cell.querySelector(".badge") ? 30 : 0) + (c === o.cols[0] ? 6 : 0);
        }
        if (cw > w) w = cw;
      });
      c.width = Math.max(68, Math.min(780, Math.ceil(w)));
    });
    renderHead();
    renderBody();
  }

  function select(ids, anchorId) {
    sel.clear();
    ids.forEach((id) => sel.add(id));
    if (anchorId !== undefined) anchor = anchorId;
    // Selection only flips classes on the rendered window; no body rebuild.
    o.tbody.querySelectorAll("tr[data-row-idx]").forEach((tr) => tr.classList.toggle("selected", sel.has(o.rowId(view[Number(tr.dataset.rowIdx)]))));
    o.onSelect(Array.from(sel), anchor);
  }

  function indexOfId(id) {
    for (let i = 0; i < view.length; i++) if (o.rowId(view[i]) === id) return i;
    return -1;
  }

  o.wrap.addEventListener("scroll", () => {
    if (!raf) raf = requestAnimationFrame(() => { raf = 0; renderBody(); });
  }, { passive: true });

  o.tbody.addEventListener("mousedown", (e) => {
    const tr = e.target.closest("tr[data-row-idx]");
    if (!tr || e.button !== 0) return;
    const i = Number(tr.dataset.rowIdx);
    const id = o.rowId(view[i]);
    if (e.shiftKey && anchor !== null && indexOfId(anchor) >= 0) {
      const a = indexOfId(anchor);
      const ids = view.slice(Math.min(a, i), Math.max(a, i) + 1).map(o.rowId);
      select(ids);
    } else if (e.ctrlKey || e.metaKey) {
      const next = new Set(sel);
      if (next.has(id)) next.delete(id); else next.add(id);
      select(Array.from(next), id);
    } else {
      select([id], id);
    }
    o.wrap.focus({ preventScroll: true });
  });
  o.tbody.addEventListener("dblclick", (e) => {
    const tr = e.target.closest("tr[data-row-idx]");
    if (tr) o.onOpen(view[Number(tr.dataset.rowIdx)]);
  });
  o.wrap.addEventListener("keydown", (e) => {
    if (e.key !== "ArrowDown" && e.key !== "ArrowUp" && e.key !== "Enter") return;
    if (e.target !== o.wrap || !view.length) return;
    e.preventDefault();
    const cur = anchor === null ? -1 : indexOfId(anchor);
    if (e.key === "Enter") {
      if (cur >= 0) o.onOpen(view[cur]);
      return;
    }
    const next = Math.max(0, Math.min(view.length - 1, cur + (e.key === "ArrowDown" ? 1 : -1)));
    const top = next * ROW_H;
    const headH = o.thead.offsetHeight;
    if (top < o.wrap.scrollTop) o.wrap.scrollTop = top;
    else if (top + ROW_H > o.wrap.scrollTop + o.wrap.clientHeight - headH) o.wrap.scrollTop = top + ROW_H - o.wrap.clientHeight + headH;
    select([o.rowId(view[next])], o.rowId(view[next]));
  });

  o.thead.addEventListener("click", (e) => {
    const unfreeze = e.target.closest("[data-col-unfreeze]");
    const flip = e.target.closest("[data-sort-flip]");
    const menu = e.target.closest("[data-cf-col]");
    if (unfreeze) {
      const c = o.cols.find((x) => x.key === unfreeze.dataset.colUnfreeze);
      if (c) c.frozen = false;
      api.render();
      o.onLayout();
    } else if (flip) {
      const s = sorts.find((x) => x.key === flip.dataset.sortFlip);
      if (s) s.dir = s.dir === "asc" ? "desc" : "asc";
      api.resort();
    } else if (menu) {
      o.onHeaderMenu(o.cols.find((x) => x.key === menu.dataset.cfCol), menu);
    }
  });
  o.thead.addEventListener("dblclick", (e) => { if (e.target.closest("[data-col-resize]")) { autoFit(); o.onLayout(); } });
  o.thead.addEventListener("mousedown", (e) => {
    const rz = e.target.closest("[data-col-resize]");
    if (!rz) return;
    e.preventDefault();
    const c = o.cols.find((x) => x.key === rz.dataset.colResize);
    const startX = e.clientX;
    const startW = c.width;
    rz.classList.add("active");
    const move = (ev) => {
      c.width = Math.max(56, Math.round(startW + ev.clientX - startX));
      renderHead();
      renderBody();
    };
    const up = () => {
      document.removeEventListener("mousemove", move);
      document.removeEventListener("mouseup", up);
      o.onLayout();
    };
    document.addEventListener("mousemove", move);
    document.addEventListener("mouseup", up);
  });

  if (typeof ResizeObserver === "function") {
    new ResizeObserver(() => { syncWidths(visCols()); renderBody(); }).observe(o.wrap);
  }

  const api = {
    setRows(next) {
      mark("pw-table-sort", () => {
        rows = next;
        sortView();
      });
      const live = new Set(view.map(o.rowId));
      let dropped = false;
      sel.forEach((id) => { if (!live.has(id)) { sel.delete(id); dropped = true; } });
      renderBody();
      if (dropped) o.onSelect(Array.from(sel), anchor);
    },
    render() {
      renderHead();
      renderBody();
    },
    resort() {
      mark("pw-table-sort", sortView);
      api.render();
    },
    setSort(key, dir, additive) {
      const others = additive ? sorts.filter((s) => s.key !== key) : [];
      sorts = dir ? others.concat([{ key, dir }]) : others;
      api.resort();
    },
    clearSorts() {
      sorts = [];
      api.resort();
    },
    autoFit,
    get sorts() { return sorts.slice(); },
    get view() { return view; },
    get selected() { return Array.from(sel); },
    select,
    scrollToId(id) {
      const i = indexOfId(id);
      if (i >= 0) o.wrap.scrollTop = Math.max(0, i * ROW_H - o.wrap.clientHeight / 2);
    }
  };
  return api;
}
