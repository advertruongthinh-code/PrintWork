// "Xuong in": the board of the signed-in operator. Four columns, grouping, sorting, pins, completing by drag, button or keyboard, the offline
// queue and its conflicts, and alerts the filter would hide (spec item 15). A card is done only once the server said so.
import { API, $, t, el, ico, clear, call, errorText, store, loadBoard, lookUp, badge, isOverdue, dueIso, fmtShort, fmtDateTime, time12, fmtAreaUnit, fmtDim, dimsMm, units, orderName, finishText, normalizeSearch } from "../core/store.js";
import { requestConfirm, showToast, closePopover, popItem, popTitle, popSep } from "../core/confirm-modal.js";
import { openMenu, announce } from "../core/popover-menu.js";
import { setNotice, partialNotice } from "../core/notice-bar.js";
import { saveLayout } from "../core/ui-layout.js";
import { dragGhost } from "../core/table-header.js";
import { animateFlip } from "../core/flip.js";
import { onEscape } from "../core/clear-key.js";
import { showOutcome } from "./orders-batch.js";

const LANES = ["sync", "ready", "done", "cancelled"];
const LANE_TITLE = { sync: () => t("Kanban_Sync"), ready: () => t("Kanban_Ready"), done: () => t("Kanban_Done"), cancelled: () => t("Kanban_Cancelled") };
// docs/domain.md: the two words for the state of the file at the workshop.
const FILE_TEXT = { sync: () => t("Kanban_FileWaiting"), ready: () => t("Kanban_FileReady") };
const GROUPS = {
  none: [() => t("Kanban_GroupNone"), () => t("Kanban_NoGroup")],
  printer: [() => t("Kanban_GroupPrinter"), () => t("Calendar_ByPrinter")],
  material: [() => t("Kanban_GroupMaterial"), () => t("Kanban_ByMaterial")],
  customer: [() => t("Kanban_GroupCustomer"), () => t("Kanban_ByCustomer")]
};
const SORTS = {
  updated_at: [() => t("Kanban_SortUpdated"), () => t("Kanban_ByUpdated"), (r) => r.updated_at],
  delivery_at: [() => t("Kanban_SortDelivery"), () => t("Office_Col_Due"), (r) => r.due_sort],
  area_m2: [() => t("Kanban_SortArea"), () => t("Office_Col_Area"), (r) => r.area_sort || 0]
};
const MODE_NAME = { full: () => t("Kanban_CardFull"), compact: () => t("Kanban_CardCompact"), header: () => t("Kanban_CardHeader") };
const NEXT_MODE = { full: "compact", compact: "header", header: "full" }; // the arrow of a card
const DEFAULTS = { group_by: "none", sort_by: "updated_at", sort_direction: "desc", collapsed_columns: [], collapsed_groups: [], pinned_order_ids: [], card_mode: "full", card_modes: [] };
const MAX_ITEMS = 50; // per request, as the server
const MAX_SAVED = 200; // pins, folded groups or cards of their own kind that Core keeps; the oldest go first
const DRAG_PX = 5;
const NEAR_PX = 600;

const searchText = new WeakMap(); // row -> normalized text
function textOf(r) {
  if (!searchText.has(r)) searchText.set(r, normalizeSearch([r.code, r.customer, r.printer, r.material].join(" ")));
  return searchText.get(r);
}
// last_error of a queue item is a server code or a sentence.
function reasonText(e) {
  if (!e) return "";
  return /^[a-z_]+$/.test(e) ? errorText({ status: 409, data: { error_code: e } }) : e;
}

export function initKanban(app) {
  const board = $("kanbanBoard");
  const modeBtns = Array.from($("kanbanCardModeSeg").children);
  const prefs = {}; // the kanban part of ui-layout
  let query = "";
  let failed = "";
  let queue = { pending: 0, conflicts: 0, locked: false, legacy: false };
  let selected = new Set();
  let preset = false;
  let anchor = null;
  let before = null; // Map(id -> {status, queued}) of the load before
  const busy = new Map(); // order id -> null while its completion is on the way, then the completed revision until the board shows the change
  let told = null; // {ok, lines} of the result list last shown
  let quiet = false; // "do not ask again" was ticked: until this page goes, which signing out also does
  const names = new Map(); // order id -> its name on the board, kept after it left
  const looked = new Map(); // order id with an alert that left the board -> {exists, name}
  const opened = new Map(); // order id -> revision whose detail the operator opened: its alert is dealt with
  const raised = new Set(); // alerts that arrived since the last load
  let fresh = []; // ids of orders that arrived while this page is open, until opened, over or closed by the operator
  const cards = new Map(); // order id -> {sig, node, code}
  const limit = {}; // lane -> number of cards drawn
  const scrolled = new Set(); // lanes away from their top; setting scrollTop costs a layout even when it is 0
  // Cards drawn per column at first, more than fill it: with the gap a card takes 100 px, one that is only its header 45. The next ones follow while it scrolls.
  const page = () => Math.max(12, Math.ceil(window.innerHeight / (prefs.card_mode === "header" || prefs.card_modes.some((m) => m.mode === "header") ? 45 : 100)));
  const firstPage = () => {
    LANES.forEach((key) => { limit[key] = 0; }); // render draws a page
    scrolled.forEach((key) => { lanes[key].body.scrollTop = 0; });
    scrolled.clear();
  };
  const stop = {}; // lane -> id of the card that takes the Tab key

  const byId = (id) => store.rows.find((r) => r.id === id);
  const isPinned = (id) => prefs.pinned_order_ids.indexOf(id) >= 0;
  const modeOf = (id) => (prefs.card_modes.find((m) => m.order_id === id) || { mode: prefs.card_mode }).mode;
  const canComplete = (r) => Boolean(r) && r.status === "ready" && r.can_complete === true && !queue.locked && !busy.has(r.id);
  const isUrgent = (r) => raised.has(r.id) || (r.urgent === true && opened.get(r.id) !== r.revision);
  const picks = () => {
    const open = app.views.inspector.currentIds();
    return open.length === 1 ? new Set(selected).add(open[0]) : selected;
  };

  // ---------- Layout of the account ----------
  function applyLayout(data) {
    const k = data.kanban || {};
    Object.keys(DEFAULTS).forEach((key) => { prefs[key] = Array.isArray(DEFAULTS[key]) ? (Array.isArray(k[key]) ? k[key].slice() : []) : k[key] || DEFAULTS[key]; });
    if (!GROUPS[prefs.group_by]) prefs.group_by = DEFAULTS.group_by;
    if (!SORTS[prefs.sort_by]) prefs.sort_by = DEFAULTS.sort_by;
    if (!MODE_NAME[prefs.card_mode]) prefs.card_mode = DEFAULTS.card_mode;
    if (LANES.every((x) => prefs.collapsed_columns.indexOf(x) >= 0)) prefs.collapsed_columns = LANES.filter((x) => x !== "ready");
    syncToolbar();
  }
  const save = () => saveLayout("kanban", () => ({ patch: { kanban: Object.assign({}, prefs) } }));
  function toggle(key, value) {
    const list = prefs[key];
    prefs[key] = list.indexOf(value) >= 0 ? list.filter((x) => x !== value) : list.concat(value).slice(-MAX_SAVED);
    if (key === "pinned_order_ids") animateFlip(board, render); else render();
    save();
  }
  // The arrow of one card: that card alone goes one kind further.
  function stepCard(id) {
    const mode = NEXT_MODE[modeOf(id)];
    const rest = prefs.card_modes.filter((m) => m.order_id !== id);
    prefs.card_modes = mode === prefs.card_mode ? rest : rest.concat({ order_id: id, mode }).slice(-MAX_SAVED);
    render();
    save();
  }
  // Every card of the board, also those with a kind of their own. The first card in view of each column stays in view.
  let keeping = null; // the change that still holds its columns in place; a hand on the wheel, the pointer or the keys ends it
  ["wheel", "pointerdown", "keydown"].forEach((type) => window.addEventListener(type, () => { keeping = null; }, { capture: true, passive: true }));
  function setCardMode(mode) {
    const cardsIn = (key) => Array.from(lanes[key].body.querySelectorAll(".k-card"));
    const kept = Array.from(scrolled, (key) => {
      const top = lanes[key].body.getBoundingClientRect().top;
      const list = cardsIn(key);
      const at = list.findIndex((n) => n.getBoundingClientRect().bottom > top);
      return at >= 0 && { key, at, id: Number(list[at].dataset.oid), y: Math.max(0, list[at].getBoundingClientRect().top - top) };
    }).filter(Boolean);
    prefs.card_mode = mode;
    prefs.card_modes = [];
    syncToolbar();
    let more = LANES.some((key) => limit[key] < page());
    kept.forEach(({ key, at }) => { // enough below the first card now: cards drawn by the scrolling would move it
      const need = Math.min(laneRows[key].length, at + 2 * page());
      if (limit[key] < need) { limit[key] = need; more = true; }
    });
    if (more) render(); else cards.forEach(showMode); // the same cards in the same places
    // A board of headers has over a hundred cards near the view: those that leave it are laid out after the first paint.
    LANES.forEach((key) => {
      const first = kept.find((k) => k.key === key);
      cardsIn(key).forEach((n, i) => n.classList.toggle("is-far", Math.abs(i - (first ? first.at : 0)) > page()));
    });
    const keep = () => kept.forEach(({ key, id, y }) => {
      const box = lanes[key].body, c = cards.get(id);
      if (c && box.contains(c.node)) box.scrollTop += c.node.getBoundingClientRect().top - box.getBoundingClientRect().top - y;
    });
    keep();
    keeping = keep;
    // Cards above the first one get their real height some frames later, each time it is put back.
    const later = (frame) => requestAnimationFrame(() => {
      if (frame === 2) cards.forEach((c) => c.node.classList.remove("is-far"));
      if (keeping === keep) keep();
      if (frame < 6) later(frame + 1);
    });
    later(1);
    save();
  }
  function syncToolbar() {
    const asc = prefs.sort_direction === "asc";
    $("kanbanGroupLabel").textContent = GROUPS[prefs.group_by][0]();
    $("kanbanSortLabel").textContent = SORTS[prefs.sort_by][0]();
    const dir = $("kanbanSortDirBtn");
    clear(dir).appendChild(ico(asc ? "up-16" : "down-16", 14, 1.6));
    dir.dataset.tip = t("Kanban_OrderTip", t(asc ? "Kanban_Ascending" : "Kanban_Descending"));
    dir.setAttribute("aria-label", t("Kanban_SortDirection") + ". " + dir.dataset.tip);
    modeBtns.forEach((b) => {
      const on = b.dataset.cardMode === prefs.card_mode;
      b.classList.toggle("active", on);
      b.setAttribute("aria-checked", String(on));
      b.tabIndex = on ? 0 : -1;
    });
  }

  // ---------- Columns ----------
  const lanes = {};
  LANES.forEach((key) => {
    const col = el("div", "kanban-col");
    col.dataset.col = key;
    col.setAttribute("role", "group");
    const head = el("div", "kanban-col-head");
    const title = el("div", "kanban-col-title");
    const name = el("span", null, LANE_TITLE[key]());
    if (FILE_TEXT[key]) name.dataset.tip = FILE_TEXT[key]();
    const count = el("span", "col-count num");
    title.appendChild(name);
    title.appendChild(count);
    head.appendChild(title);
    const fold = el("button", "btn-icon");
    fold.type = "button";
    fold.dataset.fold = key;
    fold.appendChild(ico("chevron-left-16", 13, 1.6));
    head.appendChild(fold);
    const body = el("div", "kanban-col-body");
    const slim = el("button", "kanban-col-slim");
    slim.type = "button";
    slim.dataset.fold = key;
    slim.dataset.tip = t("Kanban_ExpandLane");
    const slimCount = el("span", "col-count num");
    slim.appendChild(slimCount);
    slim.appendChild(el("span", "kanban-collapsed-label", LANE_TITLE[key]()));
    [head, body, slim].forEach((n) => col.appendChild(n));
    board.appendChild(col);
    lanes[key] = { col, count, fold, body, slimCount, slim };
  });
  const help = el("div", "pw-sr-only", t("Kanban_KeyHelp"));
  help.id = "kanbanKeyHelp";
  board.parentNode.appendChild(help);
  board.setAttribute("role", "group");
  board.setAttribute("aria-label", t("Workshop_Title"));
  board.setAttribute("aria-describedby", help.id);

  // ---------- Cards ----------
  function button(cls, act, id, iconName, label, stroke) {
    const b = el("button", cls);
    b.type = "button";
    b.dataset.act = act;
    b.dataset.id = String(id);
    b.tabIndex = -1;
    b.appendChild(ico(iconName, 14, stroke));
    if (label) b.appendChild(el("span", null, label));
    return b;
  }
  function buildCard(r) {
    const pinned = isPinned(r.id);
    const urgent = isUrgent(r);
    const outbox = r.outbox || null;
    const due = r.due_sort ? fmtShort(dueIso(r)) + " " + time12(r.due_sort * 1000) : t("Kanban_NoDue");
    const mm = dimsMm(r);
    const dims = (mm ? mm.map(fmtDim).join("\u00d7") + " " + units.dim : r.dims || "\u2014") + " \u00d7 " + (r.qty || 0);
    const card = el("div", "k-card" + (urgent ? " is-urgent" : ""));
    card.dataset.oid = card.dataset.flipKey = String(r.id);
    card.tabIndex = -1;
    card.setAttribute("role", "group");
    if (canComplete(r) || pinned) card.dataset.drag = "1";
    const head = el("div", "k-card-header" + (isOverdue(r, store.todayIso) ? " overdue" : ""));
    const lead = el("div", "k-card-lead");
    lead.appendChild(el("span", "k-card-due-text num", due));
    lead.appendChild(el("span", "k-card-area num", fmtAreaUnit(r.area_sort)));
    lead.appendChild(el("span", "k-card-name", r.customer || "\u2014"));
    head.appendChild(lead);
    const right = el("div", "k-card-header-right");
    const pin = button("pin-btn" + (pinned ? " pinned" : ""), "pin", r.id, "pin-16");
    pin.dataset.tip = t(pinned ? "Kanban_Unpin" : "Kanban_Pin");
    pin.setAttribute("aria-label", pin.dataset.tip + ": " + r.code);
    pin.setAttribute("aria-pressed", String(pinned));
    right.appendChild(pin);
    right.appendChild(button("mode-btn", "mode", r.id, "chevron-down", null, 2));
    head.appendChild(right);
    card.appendChild(head);

    const body = el("div", "k-card-body");
    const prod = el("div", "k-card-prod");
    prod.appendChild(el("div", "k-card-spec-primary", r.printer || "\u2014"));
    prod.appendChild(el("div", "k-card-material", r.material || "\u2014"));
    const line = el("div", "k-card-specs-line");
    line.appendChild(el("span", "num", dims));
    prod.appendChild(line);
    if (r.finishes && r.finishes.length) {
      const fin = el("div", "k-card-finishes");
      r.finishes.forEach((f) => fin.appendChild(el("span", "k-finish-badge", finishText(f))));
      prod.appendChild(fin);
    }
    body.appendChild(prod);
    const ref = el("div", "k-card-ref");
    ref.appendChild(el("span", "k-card-cust", r.customer || ""));
    body.appendChild(ref);

    const state = outbox ? t(outbox.state === "conflict" ? "Status_offline_conflict" : "Status_offline_queued") : "";
    if (outbox) {
      const row = el("div", "k-card-queue" + (outbox.state === "conflict" ? " is-conflict" : ""));
      row.appendChild(el("span", "badge " + (outbox.state === "conflict" ? "badge-cancelled" : "badge-sync"), state));
      const why = queueText(r.id, outbox);
      if (why) row.appendChild(el("span", null, why));
      body.appendChild(row);
    } else if (r.status === "sync" && ["timed_out", "invalid_path", "unverified"].indexOf(r.file_state) >= 0) {
      body.appendChild(el("div", "k-card-queue", t("Nas_probe_unavailable")));
    }
    if (r.status === "ready" || outbox) {
      const acts = el("div", "k-card-actions");
      const open = button("btn", "file", r.id, "external-link", t("Btn_OpenFile"));
      open.setAttribute("aria-label", t("Btn_OpenFile") + ": " + r.code);
      acts.appendChild(open);
      if (outbox && outbox.state === "conflict") {
        const ok = button("btn", "dismiss", r.id, "check", t("Kanban_DismissShort"));
        ok.setAttribute("aria-label", t("Btn_DismissConflict") + ": " + r.code);
        ok.dataset.tip = t("Btn_DismissConflict");
        acts.appendChild(ok);
      } else if (!outbox) {
        const done = button("btn btn-success-ghost", "done", r.id, "check", t("Btn_Complete"));
        done.setAttribute("aria-label", t("Btn_Complete") + ": " + r.code);
        acts.appendChild(done);
      }
      body.appendChild(acts);
    }
    card.appendChild(body);
    card.setAttribute("aria-label", [r.code, r.customer, r.printer, r.material, dims, fmtAreaUnit(r.area_sort), due, isOverdue(r, store.todayIso) ? t("Office_Overdue") : "",
      FILE_TEXT[r.status] ? FILE_TEXT[r.status]() : LANE_TITLE[r.status](), state, urgent ? t("Filter_Alert") : ""].filter(Boolean).join(", "));
    return card;
  }
  // The kind is an attribute: the style sheet hides what a compact card or a header leaves out, so no card is built again.
  function showMode(c, id) {
    const mode = modeOf(id);
    if (c.node.dataset.mode === mode) return;
    c.node.dataset.mode = mode;
    const arrow = c.node.querySelector(".mode-btn");
    arrow.dataset.tip = t("Kanban_CardModeTo", MODE_NAME[NEXT_MODE[mode]](), c.code);
    arrow.setAttribute("aria-label", arrow.dataset.tip);
  }
  // Cards are kept while what they show stays the same: filtering, sorting and selecting only move nodes.
  function cardOf(r) {
    const o = r.outbox;
    const sig = [r.status, r.revision, r.code, r.customer, r.printer, r.material, r.dims, r.qty, r.area_sort, r.due_sort, (r.finishes || []).join(), r.file_state,
      o ? o.state + o.last_error : "", canComplete(r), isUrgent(r), isPinned(r.id), units.dim, units.area, store.todayIso].join("\n");
    let c = cards.get(r.id);
    if (!c || c.sig !== sig) {
      c = { sig, node: buildCard(r), code: r.code };
      cards.set(r.id, c);
    }
    showMode(c, r.id);
    return c.node;
  }

  // ---------- Render ----------
  const groupKey = (lane, name) => lane + ":" + prefs.group_by + ":" + name.toUpperCase(); // as the WPF board, which shares the setting
  function sorted(rows) {
    const value = SORTS[prefs.sort_by][2];
    const dir = prefs.sort_direction === "asc" ? 1 : -1;
    const pinAt = new Map(prefs.pinned_order_ids.map((id, i) => [id, i]));
    const at = (r) => (pinAt.has(r.id) ? pinAt.get(r.id) : Infinity);
    return rows.sort((a, b) => {
      const [pa, pb] = [at(a), at(b)];
      if (pa !== pb) return pa - pb;
      const [x, y] = [value(a), value(b)];
      if (x === y) return a.id - b.id;
      if (x === null || x === undefined) return 1; // without a value: last in both directions
      if (y === null || y === undefined) return -1;
      return (x - y) * dir;
    });
  }
  // room: how many cards may still be drawn in this column.
  function groupNode(lane, name, list, room) {
    const key = groupKey(lane, name);
    const folded = prefs.collapsed_groups.indexOf(key) >= 0;
    const g = el("div", "kanban-group" + (folded ? " collapsed" : ""));
    const h = el("button", "kanban-group-hdr");
    h.type = "button";
    h.dataset.group = key;
    h.setAttribute("aria-expanded", String(!folded));
    const left = el("span", "kanban-group-left");
    const chev = ico("chevron-down", 13);
    chev.classList.add("kanban-group-chevron");
    left.appendChild(chev);
    left.appendChild(el("span", "pw-ellipsis kanban-group-name", name));
    left.appendChild(el("span", "kanban-group-count num", "\u00b7 " + list.length));
    h.appendChild(left);
    h.appendChild(el("span", "kanban-group-meta num", fmtAreaUnit(list.reduce((s, r) => s + (r.area_sort || 0), 0))));
    g.appendChild(h);
    const body = el("div", "kanban-group-body");
    if (!folded) list.slice(0, room).forEach((r) => body.appendChild(cardOf(r)));
    g.appendChild(body);
    return { node: g, shown: folded ? [] : list };
  }

  let laneRows = {}; // lane -> rows of the open groups in order, drawn or a scroll away
  function render() {
    if (app.layout.tab !== "kanban") return; // drawn when the tab opens
    const at = board.contains(document.activeElement) ? document.activeElement : null;
    const focus = at && { id: at.dataset.oid || at.dataset.id, act: at.dataset.act, group: at.dataset.group, lane: at.closest(".kanban-col") && at.closest(".kanban-col").dataset.col };
    const q = normalizeSearch(query.trim());
    const open = LANES.filter((x) => prefs.collapsed_columns.indexOf(x) < 0).length;
    laneRows = {};
    LANES.forEach((key) => { limit[key] = Math.max(limit[key], page()); });
    LANES.forEach((key) => {
      const ui = lanes[key];
      const folded = prefs.collapsed_columns.indexOf(key) >= 0;
      const rows = store.rows.filter((r) => r.status === key && (!q || textOf(r).includes(q)));
      ui.col.classList.toggle("collapsed", folded);
      ui.col.setAttribute("aria-label", LANE_TITLE[key]() + ", " + rows.length);
      ui.count.textContent = ui.slimCount.textContent = String(rows.length);
      ui.fold.disabled = open <= 1;
      ui.fold.dataset.tip = t(open <= 1 ? "Kanban_LastLane" : "Kanban_CollapseLane");
      ui.fold.setAttribute("aria-label", t("Kanban_CollapseLane") + ": " + LANE_TITLE[key]());
      laneRows[key] = [];
      if (folded) { clear(ui.body); return; }
      const list = sorted(rows);
      let nodes;
      if (!list.length) nodes = [el("div", "kanban-empty", failed || (before ? t("Office_EmptyOrders") : t("Office_Loading")))];
      else if (prefs.group_by === "none") {
        nodes = list.slice(0, limit[key]).map(cardOf);
        laneRows[key] = list;
      } else {
        const groups = new Map(); // names that differ only in case are one group
        list.forEach((r) => {
          const name = r[prefs.group_by] || t("Filter_BlankItem");
          const k = name.toUpperCase();
          if (!groups.has(k)) groups.set(k, { name, rows: [] });
          groups.get(k).rows.push(r);
        });
        nodes = [];
        groups.forEach((g) => {
          const room = limit[key] - laneRows[key].length;
          const made = room > 0 ? groupNode(key, g.name, g.rows, room) : { shown: prefs.collapsed_groups.indexOf(groupKey(key, g.name)) >= 0 ? [] : g.rows };
          laneRows[key].push(...made.shown);
          if (made.node) nodes.push(made.node);
        });
      }
      const old = ui.body.childNodes;
      if (nodes.length !== old.length || nodes.some((n, i) => n !== old[i])) ui.body.replaceChildren(...nodes);
    });
    const alive = new Set(store.rows.map((r) => r.id));
    cards.forEach((c, id) => { if (!alive.has(id)) cards.delete(id); });
    const shown = new Set(LANES.flatMap((key) => laneRows[key].map((r) => r.id)));
    selected.forEach((id) => { if (!shown.has(id)) selected.delete(id); }); // never act on a card that is not on screen
    if (selected.size && new Set(Array.from(selected, (id) => byId(id).status)).size > 1) selected.clear(); // a selection stays in one column
    renderSelection();
    LANES.forEach((key) => {
      const drawn = laneRows[key].slice(0, limit[key]);
      setStop(key, drawn.some((r) => r.id === stop[key]) ? stop[key] : drawn.length ? drawn[0].id : null);
    });
    renderHidden(shown);
    const first = laneRows[LANES.find((key) => laneRows[key].length)];
    if (first && !preset) { // the board opens with its first card shown; the order does not count as seen for that
      preset = true;
      if (!app.views.inspector.currentIds().length) app.views.inspector.showFor([first[0].id], { passive: true }).then(renderSelection); // not in `selected`: it joins no batch
    }
    if (focus && !(at.isConnected && document.activeElement === at)) restoreFocus(focus);
  }
  function restoreFocus(f) {
    const pick = (sel) => { const n = board.querySelector(sel); return n && !n.disabled && n.offsetParent ? n : null; };
    const n = (f.act && pick('[data-act="' + f.act + '"][data-id="' + f.id + '"]')) || (f.id && pick('.k-card[data-oid="' + f.id + '"]')) ||
      (f.group && pick('[data-group="' + CSS.escape(f.group) + '"]')) || (f.lane && pick('[data-col="' + f.lane + '"] .k-card[tabindex="0"]')) || (f.lane && pick('[data-col="' + f.lane + '"] [data-fold]'));
    (n || board).focus({ preventScroll: true });
  }
  // One card per column takes the Tab key, with its buttons; the arrows move between cards.
  function setStop(lane, id) {
    const set = (x, v) => { const c = cards.get(x); if (c) [c.node].concat(Array.from(c.node.querySelectorAll("button"))).forEach((n) => { n.tabIndex = v; }); };
    if (stop[lane] !== id) set(stop[lane], -1);
    stop[lane] = id;
    set(id, 0);
  }
  // Draws the column at least as far as this card and returns its node.
  function drawTo(r) {
    const at = laneRows[r.status].indexOf(r);
    if (at >= limit[r.status]) { limit[r.status] = at + page(); render(); }
    return cards.get(r.id).node;
  }
  LANES.forEach((key) => lanes[key].body.addEventListener("scroll", (e) => {
    const b = e.currentTarget;
    scrolled.add(key);
    if (laneRows[key].length <= limit[key] || b.scrollTop + b.clientHeight < b.scrollHeight - NEAR_PX) return;
    limit[key] += page();
    render();
  }));
  window.addEventListener("resize", () => { // a taller column must still fill
    if (LANES.some((key) => limit[key] < page())) render();
  });
  function renderSelection() {
    const on = picks();
    cards.forEach((c, id) => {
      const done = c.node.querySelector('[data-act="done"]');
      if (done) done.disabled = !canComplete(byId(id)) || (selected.size > 1 && selected.has(id)); // several picked: the bar below completes them
      if (c.node.classList.contains("selected") === on.has(id)) return;
      c.node.classList.toggle("selected", on.has(id));
      if (on.has(id)) c.node.setAttribute("aria-current", "true"); else c.node.removeAttribute("aria-current");
    });
    renderBatchBar();
  }
  function renderBatchBar() {
    const list = Array.from(selected, byId).filter((r) => r && r.status === "ready");
    const show = list.length >= 2;
    $("kanbanBottomBar").classList.toggle("hidden", !show);
    const grp = $("kanbanBatchActions");
    const hadFocus = grp.contains(document.activeElement);
    clear(grp);
    if (!show) { if (hadFocus) board.focus({ preventScroll: true }); return; }
    const count = el("span", "orders-batch-count num", t("Batch_SelectedCountFormat", list.length));
    count.setAttribute("role", "status");
    grp.appendChild(count);
    const done = el("button", "btn btn-success-ghost adaptive-btn");
    done.type = "button";
    done.id = "kanbanBulkDoneBtn";
    done.dataset.tip = t("Kanban_CompleteTip", list.length);
    done.setAttribute("aria-label", done.dataset.tip);
    const i = el("span", "btn-ico");
    i.appendChild(ico("check", 14));
    done.appendChild(i);
    done.appendChild(el("span", "btn-txt", t("Btn_Complete")));
    done.disabled = !list.some(canComplete);
    done.addEventListener("click", () => complete(list.map((r) => r.id)));
    grp.appendChild(done);
    const none = el("button", "btn-icon");
    none.type = "button";
    none.id = "kanbanBatchClearBtn";
    none.dataset.tip = t("Office_BatchClearTip", list.length);
    none.setAttribute("aria-label", none.dataset.tip);
    none.appendChild(ico("x", 14, 2));
    none.addEventListener("click", () => select([], null));
    grp.appendChild(none);
  }

  // ---------- Selection and detail ----------
  function select(ids, from) {
    selected = new Set(ids);
    anchor = from;
    app.views.inspector.showFor(ids).then(renderSelection); // the operator may be asked about unsaved input first
    renderSelection();
  }
  function pick(id, e) {
    const lane = byId(id).status;
    const list = laneRows[lane].map((r) => r.id);
    const same = Array.from(selected).every((x) => list.indexOf(x) >= 0);
    if (e.shiftKey && same && list.indexOf(anchor) >= 0) {
      const [a, b] = [list.indexOf(anchor), list.indexOf(id)].sort((x, y) => x - y);
      select((e.ctrlKey ? Array.from(selected) : []).concat(list.slice(a, b + 1)), anchor);
    } else if ((e.ctrlKey || e.metaKey) && same) {
      select(selected.has(id) ? Array.from(selected).filter((x) => x !== id) : Array.from(selected).concat(id), id);
    } else select([id], id);
  }
  function openPinned(id) {
    app.pinInspector();
    select([id], id);
  }
  async function openFile(id) {
    const r = byId(id);
    const res = await call("POST", API.smbOpen, { order_id: r.id, file_version: r.file_version });
    if (!res.ok) showToast(errorText(res));
  }

  // Why a completion is still in the queue. An order the office cancelled leaves nothing to try again.
  function queueText(id, { state, last_error: e }) {
    if (state === "conflict") return (byId(id) || {}).status === "cancelled" ? t("Kanban_CancelledByOffice") : reasonText(e);
    return !e || /^server_un/.test(e) ? t("Kanban_WillSend") : reasonText(e);
  }

  // ---------- Complete ----------
  // The rows are taken as they are when the operator is asked: Core compares the revision with what the server has by then.
  async function complete(ids) {
    let list = ids.map(byId).filter(canComplete);
    if (!list.length) return;
    const from = document.activeElement;
    if (!quiet) {
      const answer = await requestConfirm({ message: list.length === 1 ? t("Kanban_CompleteOneConfirm", orderName(list[0])) : t("Kanban_CompleteConfirm", list.length), suppress: true });
      if (!answer) return;
      quiet = quiet || answer.suppress;
      list = list.filter((r) => !busy.has(r.id));
      if (!list.length) return;
    }
    list.forEach((r) => busy.set(r.id, null)); // others may be on their way: Core takes them one after the other
    render();
    const got = new Map();
    let noAnswer = null;
    for (let i = 0; i < list.length && noAnswer === null; i += MAX_ITEMS) {
      const part = list.slice(i, i + MAX_ITEMS);
      const res = list.length === 1
        ? await call("POST", API.orderAction(part[0].id, "complete"), { expected_revision: part[0].revision })
        : await call("POST", API.batch("complete"), { items: part.map((r) => ({ id: r.id, expected_revision: r.revision })) });
      if (res.ok) (res.data.results || []).forEach((x) => got.set(x.id, x));
      else noAnswer = errorText(res);
    }
    const statusOf = (r) => (got.get(r.id) || { status: "pending" }).status;
    const settled = list.filter((r) => ["completed", "queued"].indexOf(statusOf(r)) >= 0);
    list.forEach((r) => busy.delete(r.id));
    settled.forEach((r) => { busy.set(r.id, r.revision); selected.delete(r.id); });
    if (settled.length === list.length) {
      const queued = list.some((r) => statusOf(r) === "queued");
      showToast(queued ? t("Msg_OfflineCompleteQueued") : t("Kanban_CompletedToast", list.length), quiet ? askAgain : null);
    } else {
      const line = {
        completed: () => ["ok", "pw-muted", t("Office_BatchResultOk")],
        queued: () => ["queued", "pw-muted", t("Status_offline_queued")],
        pending: () => ["pending", "pw-muted", t("Office_BatchResultPending") + (noAnswer ? " (" + noAnswer + ")" : "")]
      };
      const rank = ["conflict", "rejected", "pending", "queued", "completed"];
      const lines = list.slice().sort((a, b) => rank.indexOf(statusOf(a)) - rank.indexOf(statusOf(b))).map((r) => {
        const [state, cls, text] = line[statusOf(r)] ? line[statusOf(r)]() : [statusOf(r), "pw-danger", reasonText(got.get(r.id).error_code || "internal_error")];
        return { code: r.code, state, cls, text };
      });
      // The result of another completion still on screen is kept, not replaced.
      const open = $("sharedPopover").querySelector(".orders-batch-result") ? told : { ok: 0, lines: [] };
      told = { ok: settled.length + open.ok, lines: lines.concat(open.lines) };
      showOutcome(t("Btn_Complete"), t("Msg_BatchSummaryFormat", told.ok, told.lines.length - told.ok), told.lines, { anchor: $("subbarHost"), returnTo: board, from });
    }
    await reload();
    app.views.inspector.touched(list.map((r) => r.id));
  }

  function askAgain() {
    quiet = false;
    board.querySelector('.k-card[tabindex="0"], [data-fold]').focus({ preventScroll: true }); // the button goes away under the focus
    showToast(t("Kanban_AskAgainDone"));
  }

  // ---------- Offline queue ----------
  function renderQueue() {
    setNotice("outbox-locked", queue.locked ? { danger: true, text: t("Err_offline_outbox_locked") } : null);
    setNotice("outbox-legacy", queue.legacy ? { danger: true, text: t("Offline_LegacyOutbox") } : null);
    setNotice("outbox", queue.pending || queue.conflicts ? {
      danger: queue.conflicts > 0, text: t("Offline_BannerPendingSync", queue.pending, queue.conflicts),
      detail: queue.conflicts ? t("Offline_ConflictBanner", queue.conflicts) : "", actions: [[t("Kanban_ViewQueue"), openQueue]]
    } : null);
  }
  async function openQueue() {
    const res = await call("GET", API.workshopOutbox);
    if (!res.ok) { showToast(errorText(res)); return; }
    const box = el("div", "pw-queue");
    box.tabIndex = 0; // scrolls by keyboard
    box.setAttribute("role", "group");
    box.setAttribute("aria-label", t("Kanban_QueueTitle"));
    res.data.items.forEach((x) => {
      const conflict = x.state === "conflict";
      const line = el("div", "pw-queue-line");
      line.dataset.queue = String(x.order_id);
      const text = el("div", "pw-grow");
      const top = el("div", "pw-queue-top");
      top.appendChild(el("span", "num pw-strong", x.order_code));
      top.appendChild(el("span", "badge " + (conflict ? "badge-cancelled" : "badge-sync"), t(conflict ? "Status_offline_conflict" : "Status_offline_queued")));
      text.appendChild(top);
      text.appendChild(el("div", "num pw-muted", fmtDateTime(x.client_completed_at_ms)));
      const why = queueText(x.order_id, x);
      if (why) text.appendChild(el("div", conflict ? "pw-danger" : "pw-muted", why));
      line.appendChild(text);
      if (byId(x.order_id)) {
        const see = el("button", "btn", t("HiddenAlert_ViewNow"));
        see.type = "button";
        see.setAttribute("aria-label", see.textContent + ": " + x.order_code);
        see.addEventListener("click", () => { closePopover(); app.pinInspector(); app.views.inspector.showFor([x.order_id]); });
        line.appendChild(see);
      }
      if (conflict) {
        const ok = el("button", "btn", t("Btn_DismissConflict"));
        ok.type = "button";
        ok.setAttribute("aria-label", ok.textContent + ": " + x.order_code);
        ok.addEventListener("click", () => dismiss(x.order_id, x.order_code));
        line.appendChild(ok);
      }
      box.appendChild(line);
    });
    if (!res.data.items.length) box.appendChild(el("div", "kanban-empty", t("Kanban_QueueEmpty")));
    openMenu($("subbarHost"), [popTitle(t("Kanban_QueueTitle")), box, popSep(), popItem(t("Btn_Close"), { onClick: closePopover })],
      { role: "dialog", label: t("Kanban_QueueTitle"), alignRight: true, minWidth: 420, markAnchor: false, returnTo: board });
  }
  async function dismiss(id, code) {
    if (!(await requestConfirm({ message: t("Kanban_DismissConfirm", code), danger: true }))) return;
    const res = await call("POST", API.workshopDismiss(id));
    if (!res.ok) showToast(errorText(res));
    opened.set(id, (byId(id) || {}).revision);
    raised.delete(id);
    reload();
  }

  // ---------- Alerts the filter hides ----------
  function renderHidden(shown) {
    const hidden = store.rows.filter((r) => isUrgent(r) && !shown.has(r.id));
    const gone = ((store.lastLoad && store.lastLoad.hidden_alert_order_ids) || []).filter((id) => !opened.has(id) && !byId(id));
    setNotice("kanban-hidden", hidden.length ? { tab: "kanban", danger: true, text: t("HiddenAlert_BannerFormat", hidden.length), actions: [[t("HiddenAlert_ViewNow"), () => reveal(hidden[0])]] } : null);
    gone.filter((id) => !looked.has(id)).forEach((id) => {
      looked.set(id, { exists: true });
      lookUp(id).then((r) => { looked.set(id, r); render(); });
    });
    const there = gone.filter((id) => looked.get(id).exists);
    const done = (list) => { list.forEach((id) => opened.set(id, null)); render(); };
    setNotice("kanban-gone", gone.length ? {
      danger: true, text: t("Kanban_AlertNotListed", gone.length), detail: firstOf(gone.map((id) => names.get(id) || looked.get(id).name).filter(Boolean)),
      actions: there.length ? [[t("HiddenAlert_ViewNow"), () => { app.pinInspector(); app.views.inspector.showFor([there[0]]); done([there[0]]); }]] : [[t("Btn_Close"), () => done(gone)]]
    } : null);
  }
  function renderNew() {
    const list = store.rows.filter((r) => fresh.indexOf(r.id) >= 0 && isWaiting(r));
    fresh = list.map((r) => r.id);
    setNotice("new-orders", list.length ? {
      text: list.length === 1 ? t("Kanban_NewOrder", orderName(list[0])) : t("Kanban_NewOrders", list.length), detail: list.length === 1 ? "" : firstOf(list.map(orderName)),
      actions: [[t("HiddenAlert_ViewNow"), async () => { await app.openTab("kanban"); if (byId(list[0].id)) reveal(byId(list[0].id)); }], [t("Btn_Close"), () => { fresh = []; renderNew(); }]]
    } : null);
  }
  // Brings the card on screen. The order counts as seen only when the operator opens its detail.
  function reveal(r) {
    const has = r[prefs.group_by] || t("Filter_BlankItem");
    prefs.collapsed_columns = prefs.collapsed_columns.filter((x) => x !== r.status);
    prefs.collapsed_groups = prefs.collapsed_groups.filter((x) => x !== groupKey(r.status, has));
    setQuery("");
    save();
    const node = drawTo(laneRows[r.status].find((x) => x.id === r.id));
    setStop(r.status, r.id);
    node.scrollIntoView({ block: "center", inline: "nearest" });
    node.focus({ preventScroll: true });
  }

  // ---------- Loading ----------
  async function reload() {
    const res = await loadBoard();
    if (!res || res.ok) return; // the rows event has drawn it
    failed = errorText(res);
    setNotice("kanban-load", { tab: "kanban", danger: true, text: t("Kanban_LoadFailed"), detail: failed, actions: [[t("Update_Retry"), reload]] });
    if (res.status === 403) { store.rows = []; store.emit("rows"); } else render(); // rights gone: what was on screen is no longer theirs
  }
  store.on("rows", () => {
    store.rows.forEach((r) => names.set(r.id, orderName(r)));
    busy.forEach((revision, id) => {
      const r = byId(id);
      if (revision !== null && !(r && r.status === "ready" && r.can_complete === true && r.revision === revision)) busy.delete(id);
    });
    const meta = store.lastLoad;
    if (meta && meta !== seenLoad) {
      seenLoad = meta;
      failed = "";
      raised.clear();
      queue = Object.assign({}, queue, meta.outbox);
      app.status.offline(meta.offline === true);
      setNotice("kanban-load", null);
      setNotice("kanban-route", meta.waiting_workshop_route ? { danger: true, text: t("Err_network_zone_forbidden_waiting") } : null);
      setNotice("kanban-watcher", meta.watcher === "faulted" ? { tab: "kanban", text: t("Kanban_WatcherFaulted") } : null);
      partialNotice("kanban", meta.offline || meta.waiting_workshop_route ? { complete: true } : meta, reload); // the line about the connection already says it
      renderQueue();
      tellChanges();
    }
    renderNew();
    render();
  });
  let seenLoad = null;
  const isWaiting = (r) => r.status === "sync" || r.status === "ready";
  const firstOf = (names) => names.slice(0, 3).join(", ") + (names.length > 3 ? " +" + (names.length - 3) : "");
  function tellChanges() {
    const was = before;
    before = new Map(store.rows.map((r) => [r.id, { status: r.status, queued: Boolean(r.outbox) && r.outbox.state === "pending_sync" }]));
    if (!was) return;
    const old = (r) => was.get(r.id) || {};
    const sent = store.rows.filter((r) => old(r).queued && r.status === "done" && !r.outbox);
    const ready = store.rows.filter((r) => old(r).status === "sync" && r.status === "ready");
    fresh = fresh.concat(store.rows.filter((r) => !was.has(r.id)).map((r) => r.id));
    const say = [sent.length ? t("Msg_OfflineSynced", sent.length) : "", ready.length ? firstOf(ready.map((r) => r.code)) + ": " + t("Kanban_FileReady") : ""].filter(Boolean).join(" ");
    if (say) showToast(say);
    app.views.inspector.touched(store.rows.filter((r) => old(r).status && old(r).status !== r.status).map((r) => r.id));
  }
  store.on("local.outbox", (d) => { queue = Object.assign({}, queue, { pending: d.pending || 0, conflicts: d.conflicts || 0 }); renderQueue(); });
  store.on("order_urgent_alert", (d) => {
    opened.delete(d.order_id);
    raised.add(d.order_id);
    looked.delete(d.order_id);
    render();
  });
  store.on("opened", (o) => {
    opened.set(o.id, o.revision);
    raised.delete(o.id);
    fresh = fresh.filter((id) => id !== o.id);
    renderNew();
    render();
  });
  ["units", "today"].forEach((evt) => store.on(evt, render));
  store.on("layout", (data) => { applyLayout(data); render(); });

  // ---------- Pointer and keyboard ----------
  let dragged = false; // the click after a drag is not a click
  board.addEventListener("click", (e) => {
    if (dragged) { dragged = false; return; }
    const fold = e.target.closest("[data-fold]");
    if (fold) {
      const key = fold.dataset.fold;
      toggle("collapsed_columns", key);
      const next = prefs.collapsed_columns.indexOf(key) >= 0 ? lanes[key].slim : lanes[key].fold;
      next.focus({ preventScroll: true });
      return;
    }
    const group = e.target.closest("[data-group]");
    if (group) { toggle("collapsed_groups", group.dataset.group); return; }
    const act = e.target.closest("[data-act]");
    if (act) {
      const id = Number(act.dataset.id);
      if (act.dataset.act === "pin") toggle("pinned_order_ids", id);
      else if (act.dataset.act === "file") openFile(id);
      else if (act.dataset.act === "dismiss") dismiss(id, byId(id).code);
      else if (act.dataset.act === "mode") stepCard(id);
      else if (act.dataset.act === "done" && (!quiet || e.detail < 2)) complete([id]); // the second half of a double click may land on the next card, which nobody is asked about
      return;
    }
    const card = e.target.closest(".k-card");
    if (card) pick(Number(card.dataset.oid), e);
  });
  board.addEventListener("dblclick", (e) => {
    const card = e.target.closest(".k-card");
    if (card && !e.target.closest("button")) openPinned(Number(card.dataset.oid));
  });
  board.addEventListener("focusin", (e) => {
    const card = e.target.closest(".k-card");
    const r = card && byId(Number(card.dataset.oid));
    if (r) setStop(r.status, r.id);
  });
  board.addEventListener("keydown", (e) => {
    if (!e.target.classList.contains("k-card")) return;
    const r = byId(Number(e.target.dataset.oid));
    const list = laneRows[r.status];
    const at = list.indexOf(r);
    const go = (x) => { if (x) { const n = drawTo(x); setStop(x.status, x.id); n.focus(); } return x; };
    if (e.key === "Enter") openPinned(r.id);
    else if (e.key === " ") pick(r.id, { ctrlKey: true });
    else if (e.key === "ArrowUp" || e.key === "ArrowDown") {
      const step = e.key === "ArrowUp" ? -1 : 1;
      const next = list[at + step];
      if (e.altKey) movePin(r, next, step > 0);
      else if (go(next) && e.shiftKey) {
        if (anchor === null || !selected.has(anchor)) anchor = r.id;
        pick(next.id, { shiftKey: true });
      }
    } else if (e.key === "Home") go(list[0]);
    else if (e.key === "End") go(list[list.length - 1]);
    else if (e.key === "ArrowLeft" || e.key === "ArrowRight") {
      const step = e.key === "ArrowLeft" ? -1 : 1;
      let i = LANES.indexOf(r.status) + step;
      while (LANES[i] && !laneRows[LANES[i]].length) i += step;
      if (LANES[i]) go(byId(stop[LANES[i]]));
    } else return;
    e.preventDefault();
  });
  onEscape(() => { if (app.layout.tab === "kanban" && app.views.inspector.currentIds().length) select([], null); });
  // Two pinned cards of one column change places.
  function movePin(r, target, after) {
    if (!target || !isPinned(r.id) || !isPinned(target.id) || r.status !== target.status) return;
    const rest = prefs.pinned_order_ids.filter((x) => x !== r.id);
    rest.splice(rest.indexOf(target.id) + (after ? 1 : 0), 0, r.id);
    prefs.pinned_order_ids = rest;
    animateFlip(board, render);
    save();
    announce(t("Kanban_PinMoved"));
  }

  // Only the header starts a drag, so the text of a card can be pressed without moving it.
  board.addEventListener("pointerdown", (e) => {
    dragged = false;
    const head = e.target.closest(".k-card[data-drag] .k-card-header");
    if (!head || e.button !== 0 || e.target.closest("button")) return;
    const card = head.parentNode;
    const id = Number(card.dataset.oid);
    const ids = selected.has(id) ? Array.from(selected) : [id];
    const lane = byId(id).status;
    let ghost = null;
    let drop = null; // {lane} or {pin, after}
    const mark = () => board.querySelectorAll(".drop-valid, .drop-invalid, .pin-drop-before, .pin-drop-after").forEach((n) => n.classList.remove("drop-valid", "drop-invalid", "pin-drop-before", "pin-drop-after"));
    const move = (ev) => {
      if (!ghost) {
        if (Math.hypot(ev.clientX - e.clientX, ev.clientY - e.clientY) < DRAG_PX) return;
        ghost = dragGhost(ids.length > 1 ? ids.map((x) => byId(x).code) : [orderName(byId(id))]);
        document.body.appendChild(ghost);
        document.body.classList.add("is-card-dragging");
        card.classList.add("dragging");
      }
      ghost.style.setProperty("left", ev.clientX + 12 + "px");
      ghost.style.setProperty("top", ev.clientY - 14 + "px");
      mark();
      drop = null;
      const under = document.elementFromPoint(ev.clientX, ev.clientY);
      const col = under && under.closest(".kanban-col");
      if (!col || !board.contains(col)) return;
      const over = under.closest(".k-card");
      const target = over && byId(Number(over.dataset.oid));
      if (ids.length === 1 && isPinned(id) && target && target.id !== id && target.status === lane && isPinned(target.id)) {
        const box = over.getBoundingClientRect();
        drop = { pin: target, after: ev.clientY >= box.top + box.height / 2 };
        over.classList.add(drop.after ? "pin-drop-after" : "pin-drop-before");
        return;
      }
      if (col.dataset.col === lane) return;
      drop = { lane: col.dataset.col };
      col.classList.add(lane === "ready" && drop.lane === "done" ? "drop-valid" : "drop-invalid");
    };
    const end = () => {
      document.removeEventListener("pointermove", move);
      document.removeEventListener("pointerup", up);
      document.removeEventListener("pointercancel", end);
      document.removeEventListener("keydown", key, true);
      document.body.classList.remove("is-card-dragging");
      card.classList.remove("dragging");
      mark();
      if (ghost) { ghost.remove(); dragged = true; setTimeout(() => { dragged = false; }, 0); }
    };
    const up = () => {
      const to = drop;
      end();
      if (!to) return;
      if (to.pin) movePin(byId(id), to.pin, to.after);
      else if (lane === "ready" && to.lane === "done") complete(ids);
      else showToast(t("Kanban_InvalidDrop"));
    };
    const key = (ev) => {
      if (ev.key !== "Escape") return;
      ev.preventDefault();
      ev.stopPropagation();
      end();
    };
    document.addEventListener("pointermove", move);
    document.addEventListener("pointerup", up);
    document.addEventListener("pointercancel", end);
    document.addEventListener("keydown", key, true);
  });

  // ---------- Toolbar ----------
  const radio = (label, on, onClick) => {
    const b = popItem(label, { active: on, onClick: () => { closePopover(); onClick(); syncToolbar(); firstPage(); render(); save(); } });
    b.setAttribute("role", "menuitemradio");
    b.setAttribute("aria-checked", String(on));
    return b;
  };
  const menu = (btnId, make) => $(btnId).addEventListener("click", (e) => {
    const b = e.currentTarget;
    if (b.classList.contains("is-open")) { closePopover(); return; }
    openMenu(b, make(), { label: b.dataset.tip, focus: ".active" });
  });
  menu("kanbanGroupBtn", () => Object.keys(GROUPS).map((k) => radio(GROUPS[k][1](), prefs.group_by === k, () => { prefs.group_by = k; })));
  menu("kanbanSortBtn", () => Object.keys(SORTS).map((k) => radio(SORTS[k][1](), prefs.sort_by === k, () => { prefs.sort_by = k; prefs.sort_direction = k === "delivery_at" ? "asc" : "desc"; })));
  $("kanbanSortDirBtn").addEventListener("click", () => { prefs.sort_direction = prefs.sort_direction === "asc" ? "desc" : "asc"; syncToolbar(); firstPage(); render(); save(); });
  $("kanbanCardModeSeg").addEventListener("click", (e) => { const b = e.target.closest("[data-card-mode]"); if (b) setCardMode(b.dataset.cardMode); });
  $("kanbanCardModeSeg").addEventListener("keydown", (e) => {
    const step = { ArrowRight: 1, ArrowDown: 1, ArrowLeft: -1, ArrowUp: -1 }[e.key];
    if (!step) return;
    e.preventDefault();
    const b = modeBtns[(modeBtns.indexOf(e.target) + step + modeBtns.length) % modeBtns.length];
    b.focus();
    setCardMode(b.dataset.cardMode);
  });
  const search = $("kanbanSearch");
  function setQuery(q) {
    query = q;
    if (search.value !== q) search.value = q;
    $("kanbanSearchClear").classList.toggle("hidden", !q);
    firstPage();
    render();
  }
  search.addEventListener("input", () => setQuery(search.value));
  search.addEventListener("keydown", (e) => { if (e.key === "Escape" && query) { e.preventDefault(); setQuery(""); } });
  $("kanbanSearchClear").addEventListener("click", () => { setQuery(""); search.focus(); });

  firstPage();
  applyLayout(app.savedLayout);
  return { render, reload, complete, canComplete: (id) => canComplete(byId(id)), pending: () => queue.pending };
}
