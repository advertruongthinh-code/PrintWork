// Popovers of the Orders table: column menu, group menu, column picker, display units, operator and catalog pickers.
import { $, t, el, ico, clear, store, units, areaUnitText } from "../core/store.js";
import { closePopover, popoverOpen, popItem, popTitle, popSep, showToast } from "../core/confirm-modal.js";
import { openMenu, menuItem, glyph } from "../core/popover-menu.js";
import { animateFlip } from "../core/flip.js";
import { ORDER_FILTER_FIELDS, normalizeVietnamese } from "../gh-filter-engine.js";

const GROUPABLE = new Set(["status", "version", "printer", "material", "performer", "assignee", "zone", "customer", "ds923", "ds918", "received"]);
export const norm = (s) => normalizeVietnamese(String(s || ""));

// ctx: {table, cols, label(col), openFilter(col, anchor), defaults()}
export function openColumnMenu(ctx, col, btn) {
  const { table } = ctx;
  if (btn.classList.contains("is-open")) { closePopover(); return; }
  const at = table.sorts.findIndex((s) => s.key === col.key);
  const dir = at >= 0 ? table.sorts[at].dir : null;
  const run = (fn) => () => { closePopover(); fn(); };
  const grouped = table.groupBy === col.key;
  const items = [
    menuItem("arrow-up", dir === "asc" ? t("Office_SortedAsc", at + 1) : t("Office_SortAsc"), { active: dir === "asc", clearable: true, onClick: run(() => table.setSort(col.key, "asc")) }),
    menuItem("arrow-down", dir === "desc" ? t("Office_SortedDesc", at + 1) : t("Office_SortDesc"), { active: dir === "desc", clearable: true, onClick: run(() => table.setSort(col.key, "desc")) }),
    popSep()
  ];
  if (ORDER_FILTER_FIELDS.some((f) => f.colKey === col.key)) items.push(menuItem("funnel", t("Office_FilterByValue"), { onClick: run(() => ctx.openFilter(col, btn)) }));
  if (GROUPABLE.has(col.key)) items.push(menuItem("rows-2", t(grouped ? "Office_GroupedByValue" : "Office_GroupByValue"), { active: grouped, clearable: true, onClick: run(() => table.setGroup(grouped ? null : col.key)) }));
  items.push(popSep(),
    menuItem("pin", t(col.frozen ? "Office_Unfreeze" : "Office_Freeze"), {
      active: col.frozen,
      onClick: run(() => {
        table.setFrozen(col.key, !col.frozen);
        showToast(t(col.frozen ? "Office_ColFrozen" : "Office_ColUnfrozen", ctx.label(col)));
      })
    }),
    menuItem("eye-off", t("Office_HideColumn"), { disabled: col.key === "code", onClick: run(() => ctx.setVisible(col, false)) }),
    menuItem("move-horizontal", t("Office_FitColumn"), { onClick: run(() => { table.autoFit([col.key]); ctx.saveLayout(); }) }),
    popSep(),
    menuItem("chevron-left", t("Office_MoveLeft"), { disabled: !table.canMoveCol(col.key, -1), onClick: run(() => table.moveCol(col.key, -1)) }),
    menuItem("chevron-right", t("Office_MoveRight"), { disabled: !table.canMoveCol(col.key, 1), onClick: run(() => table.moveCol(col.key, 1)) }));
  openMenu(btn, items, { minWidth: 220, label: ctx.label(col), returnTo: ctx.wrap });
}

export function openGroupMenu(ctx, group, btn) {
  const { table } = ctx;
  const run = (fn) => () => { closePopover(); fn(); };
  const folded = table.isCollapsed(group.label);
  openMenu(btn, [
    popTitle(t("Office_GroupTitle", group.label)),
    menuItem(null, t("Office_GroupSelectAll", group.rows.length), { onClick: run(() => table.select(group.rows.map((r) => r.id), group.rows[0].id)) }),
    menuItem(null, t(folded ? "Office_GroupExpandOne" : "Office_GroupCollapseOne"), { onClick: run(() => table.collapse([group.label], !folded)) }),
    menuItem(null, t("Office_GroupCollapseAll"), { onClick: run(() => table.collapse(null, true)) }),
    menuItem(null, t("Office_GroupExpandAll"), { onClick: run(() => table.collapse(null, false)) }),
    popSep(),
    menuItem(null, t("Office_Ungroup"), { onClick: run(() => table.setGroup(null)) })
  ], { label: t("Office_GroupMenu"), returnTo: ctx.wrap });
}

// Column picker: show or hide, freeze, drag to re-order inside the frozen or scrolling zone (Ctrl+arrow does the same by keyboard).
export function openColumnPicker(ctx, anchor) {
  if (popoverOpen() && anchor.classList.contains("is-open")) { closePopover(); return; }
  const list = el("div", "pw-col-list");
  let dragged = false;
  const swap = (key, target, after) => {
    const from = ctx.cols.findIndex((c) => c.key === key);
    const to = ctx.cols.findIndex((c) => c.key === target);
    if (from < 0 || to < 0 || from === to || Boolean(ctx.cols[from].frozen) !== Boolean(ctx.cols[to].frozen)) return false;
    const [moved] = ctx.cols.splice(from, 1);
    const at = ctx.cols.findIndex((c) => c.key === target) + (after ? 1 : 0);
    ctx.cols.splice(at, 0, moved);
    return at !== from;
  };
  const apply = () => {
    ctx.table.render();
    ctx.saveLayout();
  };
  function draw(focusKey, dragKey) {
    clear(list);
    ctx.cols.forEach((c, i) => {
      if (i && !c.frozen && ctx.cols[i - 1].frozen) list.appendChild(popSep());
      const row = el("div", "col-pick-row" + (c.key === dragKey ? " dnd-placeholder" : ""));
      row.dataset.pcolRow = row.dataset.flipKey = c.key;
      const grip = el("span", "col-pick-grip");
      grip.dataset.tip = t("Office_DragReorder");
      grip.appendChild(glyph("grip", 13, 3));
      const tg = el("button", "col-pick-toggle");
      tg.type = "button";
      tg.dataset.pcol = c.key;
      tg.disabled = c.key === "code";
      tg.setAttribute("aria-pressed", String(c.visible));
      const box = el("span", "pw-check-box" + (c.visible ? " on" : ""));
      if (c.visible) box.appendChild(ico("check", 11, 2));
      tg.appendChild(box);
      tg.appendChild(el("span", "pw-ellipsis", ctx.label(c)));
      tg.addEventListener("click", () => {
        if (dragged) return;
        ctx.setVisible(c, !c.visible);
        draw(c.key);
      });
      tg.addEventListener("keydown", (e) => {
        const dir = e.key === "ArrowUp" ? -1 : e.key === "ArrowDown" ? 1 : 0;
        if (!dir || !e.ctrlKey) return;
        e.preventDefault();
        e.stopPropagation();
        const next = ctx.cols[ctx.cols.indexOf(c) + dir];
        if (next && swap(c.key, next.key, dir > 0)) {
          apply();
          draw(c.key);
        }
      });
      const pin = el("button", "btn-icon pw-pin-btn" + (c.frozen ? " active" : ""));
      pin.type = "button";
      pin.setAttribute("aria-pressed", String(Boolean(c.frozen)));
      pin.setAttribute("aria-label", t(c.frozen ? "Office_Unfreeze" : "Office_Freeze") + ": " + ctx.label(c));
      pin.appendChild(ico("pin", 12));
      pin.addEventListener("click", () => {
        ctx.table.setFrozen(c.key, !c.frozen);
        draw(c.key);
      });
      row.appendChild(grip);
      row.appendChild(tg);
      row.appendChild(pin);
      list.appendChild(row);
    });
    const back = focusKey && list.querySelector('[data-pcol="' + focusKey + '"]');
    if (back) back.focus({ preventScroll: true });
  }
  list.addEventListener("pointerdown", (e) => {
    const row = e.target.closest(".col-pick-row");
    if (!row || e.button !== 0 || e.target.closest(".pw-pin-btn")) return;
    const key = row.dataset.pcolRow;
    const r = row.getBoundingClientRect();
    let ghost = null;
    dragged = false;
    const move = (ev) => {
      if (!ghost) {
        if (Math.hypot(ev.clientX - e.clientX, ev.clientY - e.clientY) < 4) return;
        dragged = true;
        ghost = row.cloneNode(true);
        ghost.className = "col-pick-row dnd-ghost";
        ghost.style.setProperty("width", r.width + "px");
        ghost.style.setProperty("left", r.left + "px");
        document.body.appendChild(ghost);
        draw(null, key);
      }
      ghost.style.setProperty("top", ev.clientY - (e.clientY - r.top) + "px");
      const over = Array.from(list.querySelectorAll(".col-pick-row")).find((n) => {
        const b = n.getBoundingClientRect();
        return ev.clientY >= b.top && ev.clientY <= b.bottom && !n.getAnimations().some((a) => !(a instanceof CSSTransition)); // a sliding row would swap straight back
      });
      if (!over || over.dataset.pcolRow === key) return;
      const b = over.getBoundingClientRect();
      if (swap(key, over.dataset.pcolRow, ev.clientY >= b.top + b.height / 2)) {
        ctx.table.render();
        animateFlip(list, () => draw(null, key));
      }
    };
    const before = ctx.cols.slice();
    const end = (keep) => {
      document.removeEventListener("pointermove", move);
      document.removeEventListener("pointerup", up);
      document.removeEventListener("pointercancel", cancel);
      document.removeEventListener("keydown", onKey, true);
      if (!ghost) return;
      ghost.remove();
      if (keep) ctx.saveLayout();
      else {
        ctx.cols.splice(0, ctx.cols.length, ...before);
        ctx.table.render();
      }
      draw(key);
      setTimeout(() => { dragged = false; }, 0); // after the click that ends the drag
    };
    const up = () => end(true);
    const cancel = () => end(false);
    const onKey = (ev) => {
      if (ev.key !== "Escape") return;
      if (!ghost) { cancel(); return; } // no drag yet: Escape closes the picker, and a later move starts nothing
      ev.preventDefault();
      ev.stopPropagation();
      cancel();
    };
    document.addEventListener("pointermove", move);
    document.addEventListener("pointerup", up);
    document.addEventListener("pointercancel", cancel);
    document.addEventListener("keydown", onKey, true);
  });
  draw();
  openMenu(anchor, [popTitle(t("Office_VisibleColumns")), list, popSep(), popItem(t("Office_ResetColumns"), { onClick: () => { ctx.resetColumns(); draw("code"); } })],
    { minWidth: 264, alignRight: true, role: "dialog", label: t("Office_VisibleColumns") });
}

const DIM_KEYS = { mm: () => t("Office_Unit_mm"), cm: () => t("Office_Unit_cm"), m: () => t("Office_Unit_m") };
export function syncUnitsLabel() {
  const btn = $("unitsBtn");
  btn.dataset.tip = t("Office_UnitsTip", units.dim, areaUnitText());
  btn.setAttribute("aria-label", btn.dataset.tip);
}
export function openUnitsPopover(anchor, onChange) {
  if (popoverOpen() && anchor.classList.contains("is-open")) { closePopover(); return; }
  const pick = (kind, value) => () => {
    units[kind] = value;
    syncUnitsLabel();
    onChange();
    closePopover();
    openUnitsPopover(anchor, onChange); // stays open, as in the mockup
    $("sharedPopover").querySelector('[data-unit="' + value + '"]').focus();
  };
  const row = (kind, value, label) => {
    const b = popItem(label, { active: units[kind] === value, onClick: pick(kind, value) });
    b.dataset.unit = value;
    b.setAttribute("role", "menuitemradio");
    b.setAttribute("aria-checked", String(units[kind] === value));
    if (units[kind] === value) b.appendChild(ico("check", 13, 2));
    return b;
  };
  openMenu(anchor, [
    popTitle(t("Office_DimUnit")), ...["mm", "cm", "m"].map((k) => row("dim", k, DIM_KEYS[k]())), popSep(),
    popTitle(t("Office_AreaUnit")), row("area", "cm2", "cm\u00b2"), row("area", "m2", "m\u00b2")
  ], { label: anchor.dataset.tip });
}

// ---------- Pickers shared by the inline editor and the batch bar ----------
// options: [{value, label}]; onPick(option). free: also accept typed text, passed as {value, label}.
export function openPicker(anchor, options, o) {
  if (anchor.classList.contains("is-open")) { closePopover(); return; }
  const list = el("div", "pw-pick-list");
  const draw = (q) => {
    clear(list);
    const hits = options.filter((x) => !q || norm(x.label + " " + x.value).includes(norm(q)));
    hits.forEach((x) => {
      const b = popItem(x.label, { active: String(x.value) === String(o.current), onClick: () => { closePopover(); o.onPick(x); } });
      b.dataset.pick = String(x.value);
      if (String(x.value) === String(o.current)) b.appendChild(ico("check", 13, 2));
      list.appendChild(b);
    });
    if (!hits.length && !q) list.appendChild(el("div", "pw-ac-hint", t("Office_NoValues")));
  };
  draw("");
  const nodes = [list];
  if (o.free) {
    const input = el("input", "cf-input");
    input.type = "text";
    input.placeholder = o.free;
    input.setAttribute("aria-label", o.free);
    input.addEventListener("input", () => draw(input.value.trim()));
    input.addEventListener("keydown", (e) => {
      const text = input.value.trim();
      if (e.key !== "Enter" || !text) return;
      e.preventDefault();
      e.stopPropagation();
      const hit = options.find((x) => norm(x.value) === norm(text) || norm(x.label) === norm(text));
      closePopover();
      o.onPick(hit || { value: text, label: text });
    });
    nodes.unshift(input);
  }
  openMenu(anchor, nodes, { minWidth: Math.max(152, Math.round(anchor.offsetWidth)), alignRight: o.alignRight, label: o.label, role: o.free ? "dialog" : "menu", arrows: true, focus: o.free ? "input" : ".active" });
}

// No route lists operators, so the choices are the operators of the loaded orders. Only the row editor also takes a typed AD account.
// more: rows of a view beside the table, whose operators the loaded period may lack.
export function performerOptions(more = []) {
  const seen = new Map();
  store.rows.concat(more).forEach((r) => { if (r.performer_username && !seen.has(r.performer_username)) seen.set(r.performer_username, r.performer || r.performer_username); });
  return Array.from(seen, ([value, label]) => ({ value, label })).sort((a, b) => a.label.localeCompare(b.label, "vi"));
}
export const activePrinters = () => ((store.catalogs && store.catalogs.printers) || []).filter((p) => p.active !== false);
export const printerLabel = (p) => (p.max_width_mm ? p.name + " (" + p.max_width_mm / 1000 + "m)" : p.name);
