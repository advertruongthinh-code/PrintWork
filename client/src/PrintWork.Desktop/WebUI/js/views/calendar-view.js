// "Lich giao" Month (heat grid, multi-day selection, summary, agenda) and Week (7 columns of cards) by expected_delivery_at.
import { API, $, t, el, ico, clear, call, errorText, store, badge, isOverdue, dueIso, addDays, mondayOf, fmtDate, fmtShort, fmtArea, time12, finishText, normalizeSearch, STATUS_META } from "../core/store.js";
import { openCalendar } from "../core/pw-calendar-widget.js";
import { setNotice, partialNotice } from "../core/notice-bar.js";
import { showToast } from "../core/confirm-modal.js";
import { createSimpleTable } from "../core/simple-table.js";
import { bindSplitter, bindPaneDrag, syncSplit, sideBySide, restoreChip } from "../core/pane-splitter.js";
import { saveLayout } from "../core/ui-layout.js";
import { onEscape } from "../core/clear-key.js";
import { createBatchBar } from "./orders-batch.js";

const DOW = ["Office_Dow_Mon", "Office_Dow_Tue", "Office_Dow_Wed", "Office_Dow_Thu", "Office_Dow_Fri", "Office_Dow_Sat", "Office_Dow_Sun"];
// Widths as the mockup's default auto-fit renders them at 1440 px.
const AGENDA = [["time", "Office_Col_Time", 90], ["code", "Col_Code", 108], ["customer", "Col_Customer", 196], ["printer", "Col_Printer", 109], ["status", "Col_Status", 136], ["area", "Col_AreaM2", 133, true]];
const unprinted = (r) => r.status === "ready" || r.status === "sync";

export function initCalendar(app) {
  const pane = { mode: "month", split_dir: "top", left_size: null, hidden: "none" }; // calendar_layout; first pane: the month, second: the agenda
  let year = +store.todayIso.slice(0, 4);
  let month = +store.todayIso.slice(5, 7) - 1;
  let dates = new Set([store.todayIso]);
  let dateAnchor = store.todayIso;
  let printerFilter = null;
  let statusFilter = null;
  let query = "";
  // The calendar reads its own All set (by delivery day), independent of the table's statistics period (spec item 13).
  let rows = [];
  let loaded = false;
  let byDay = new Map();
  let loadGen = 0;
  let generation = null; // Core snapshot the rows came from
  let opening = false;
  const selected = () => app.views.inspector.currentIds();
  const picked = new Set(); // the selected orders the agenda shows; its table changes it in place

  let released = null; // while a mouse button is down on the calendar: the end of that press, after its click
  $("view-calendar").addEventListener("pointerdown", () => {
    released = new Promise((r) => {
      const ends = ["pointerup", "pointercancel"];
      const end = () => {
        ends.forEach((n) => document.removeEventListener(n, end, true));
        setTimeout(() => { released = null; r(); });
      };
      ends.forEach((n) => document.addEventListener(n, end, true));
    });
  }, true);

  async function load() {
    const gen = ++loadGen;
    const res = await call("GET", API.orders);
    await released; // drawn under a press, the new days would lose its click
    if (gen !== loadGen) return;
    if (!res.ok) {
      setNotice("calendar-load", { tab: "calendar", danger: true, text: t("Office_CalendarLoadFailed"), detail: errorText(res), actions: [[t("Update_Retry"), load]] });
      return;
    }
    setNotice("calendar-load", null);
    partialNotice("calendar", res.data, load);
    $("calIncomplete").classList.toggle("hidden", res.data.complete);
    rows = Array.isArray(res.data.rows) ? res.data.rows : [];
    generation = res.data.generation;
    byDay = new Map();
    rows.forEach((r) => {
      const d = dueIso(r);
      if (!d) return;
      if (!byDay.has(d)) byDay.set(d, []);
      byDay.get(d).push(r);
    });
    byDay.forEach((list) => list.sort((a, b) => a.due_sort - b.due_sort));
    loaded = true;
    render();
    if (selected().length > 1) show(selected().filter((id) => rows.some((r) => r.id === id)), { passive: true });
    app.views.inspector.rowsRead(rows, "calendar");
    selectFirst();
  }

  function heat(mm2) {
    const m2 = mm2 / 1e6;
    if (m2 <= 0) return "";
    return m2 >= 90 ? "heat-4" : m2 >= 30 ? "heat-3" : m2 >= 15 ? "heat-2" : "heat-1";
  }
  const ofPrinter = (r) => !printerFilter || r.printer === printerFilter;
  const sortedDates = () => Array.from(dates).sort();
  function datesLabel(list) {
    if (list.length === 1) return fmtDate(list[0]);
    const contiguous = list.every((d, i) => i === 0 || addDays(list[i - 1], 1) === d);
    if (contiguous) return t("Office_DateRangeDays", fmtShort(list[0]), fmtDate(list[list.length - 1]), list.length);
    if (list.length <= 3) return t("Office_DatesFewFormat", list.length, list.map(fmtShort).join(", "));
    return t("Office_DatesSelected", list.length, fmtShort(list[0]), fmtShort(list[list.length - 1]));
  }

  function renderMonth() {
    $("calMonthLabel").textContent = t("Office_MonthYearFormat", month + 1, year);
    const grid = clear($("calDaysGrid"));
    const offset = (new Date(Date.UTC(year, month, 1)).getUTCDay() + 6) % 7;
    const days = new Date(Date.UTC(year, month + 1, 0)).getUTCDate();
    for (let i = 0; i < offset; i++) {
      const b = el("button", "cal-day empty");
      b.tabIndex = -1;
      b.setAttribute("aria-hidden", "true");
      grid.appendChild(b);
    }
    for (let d = 1; d <= days; d++) {
      const iso = year + "-" + String(month + 1).padStart(2, "0") + "-" + String(d).padStart(2, "0");
      const list = (byDay.get(iso) || []).filter(ofPrinter);
      const mm2 = list.filter(unprinted).reduce((s, r) => s + (r.area_sort || 0), 0);
      const on = dates.has(iso);
      const b = el("button", ["cal-day", heat(mm2), iso === store.todayIso ? "today" : "", on ? "selected" : ""].join(" ").trim(), String(d));
      b.type = "button";
      b.dataset.iso = iso;
      b.setAttribute("aria-pressed", String(on));
      b.dataset.tip = list.length ? t("Office_DayTip", fmtDate(iso), list.length, fmtArea(mm2)) : t("Office_DayTipEmpty", fmtDate(iso));
      b.setAttribute("aria-label", b.dataset.tip);
      if (iso === store.todayIso) b.setAttribute("aria-current", "date");
      b.tabIndex = iso === (dateAnchor.slice(0, 7) === iso.slice(0, 7) ? dateAnchor : iso.slice(0, 8) + "01") ? 0 : -1;
      grid.appendChild(b);
    }
    const sel = sortedDates();
    const dayRows = [];
    sel.forEach((iso) => (byDay.get(iso) || []).forEach((r) => dayRows.push(r)));
    // The days and the totals follow the chosen printer like the list below them; the printer list keeps every printer to choose from.
    const counted = dayRows.filter(ofPrinter);
    const total = counted.length;
    const open = dayRows.filter(unprinted);
    const unprintedM2 = counted.filter(unprinted).reduce((s, r) => s + (r.area_sort || 0), 0);
    const pct = total ? Math.round((counted.filter((r) => r.status === "done").length / total) * 100) : 0;

    const sum = clear($("calDaySummary"));
    const c1 = el("div", "day-sum-col");
    c1.appendChild(el("div", "day-sum-title num", datesLabel(sel)));
    const stats = el("div", "sum-stats");
    [["Calendar_TotalOrders", String(total)], ["Calendar_UnprintedArea", (unprintedM2 / 1e6).toFixed(1) + " m\u00b2"]].forEach(([k, v]) => {
      const bx = el("div", "sum-stat-box");
      bx.appendChild(el("div", "sum-stat-label", t(k)));
      bx.appendChild(el("div", "sum-stat-val num", v));
      stats.appendChild(bx);
    });
    c1.appendChild(stats);
    const prog = el("div");
    const pl = el("div", "pw-progress-label");
    pl.appendChild(el("span", null, t("Calendar_Progress")));
    pl.appendChild(el("span", "num", pct + "%"));
    prog.appendChild(pl);
    const track = el("div", "progress-track");
    const fill = el("div", "progress-fill");
    fill.style.setProperty("width", pct + "%");
    track.appendChild(fill);
    prog.appendChild(track);
    c1.appendChild(prog);
    const c2 = el("div", "day-sum-col");
    c2.appendChild(el("div", "sum-section-title", t("Office_PrinterUnprinted")));
    const fl = el("div", "filter-list");
    const printers = (store.catalogs && Array.isArray(store.catalogs.printers) ? store.catalogs.printers.filter((p) => p.active !== false).map((p) => p.name) : [])
      .concat(rows.map((r) => r.printer).filter(Boolean));
    Array.from(new Set(printers)).forEach((name) => {
      const m2p = open.filter((r) => r.printer === name).reduce((s, r) => s + (r.area_sort || 0), 0);
      const b = el("button", "filter-row" + (printerFilter === name ? " active" : ""));
      b.type = "button";
      b.dataset.calPr = name;
      b.setAttribute("aria-pressed", String(printerFilter === name));
      b.appendChild(el("span", "filter-row-left", name));
      b.appendChild(el("span", "filter-row-right num", fmtArea(m2p) + " m\u00b2"));
      fl.appendChild(b);
    });
    c2.appendChild(fl);
    sum.appendChild(c1);
    sum.appendChild(c2);

    const multi = sel.length > 1;
    const timeText = (r) => (multi ? fmtShort(dueIso(r)) + " " : "") + time12(r.due_sort * 1000);
    const text = { time: timeText, code: (r) => r.code, customer: (r) => r.customer || "", printer: (r) => r.printer || "", status: (r) => t(STATUS_META[r.status].key), area: (r) => r.area || "" };
    const sort = { time: (r) => r.due_sort, status: (r) => Object.keys(STATUS_META).indexOf(r.status), area: (r) => r.area_sort || 0 };
    $("calAgendaTable").setAttribute("aria-label", datesLabel(sel));
    picked.clear();
    selected().forEach((id) => picked.add(id));
    const agendaRows = agenda.rows(AGENDA.map(([key, labelKey, width, right]) => ({ key, label: t(labelKey), width, right, text: text[key], sort: sort[key] })), counted.slice().sort((a, b) => a.due_sort - b.due_sort));
    const body = clear($("calAgendaTbody"));
    if (!agendaRows.length) {
      const er = el("tr", "pw-empty-row");
      const td = el("td", "pw-empty-cell", t(multi ? "Office_AgendaEmptyMulti" : "Office_AgendaEmpty"));
      td.colSpan = AGENDA.length + 1;
      er.appendChild(td);
      body.appendChild(er);
    }
    agendaRows.forEach((r) => {
      const row = el("tr");
      row.dataset.oid = String(r.id);
      row.tabIndex = 0;
      row.appendChild(el("td", "num " + (isOverdue(r, store.todayIso) ? "cell-overdue" : "cell-secondary"), timeText(r)));
      row.appendChild(el("td", "cell-code num", r.code));
      row.appendChild(el("td", "cell-primary", r.customer || ""));
      row.appendChild(el("td", "cell-secondary", r.printer || ""));
      const st = el("td");
      st.appendChild(badge(r.status));
      row.appendChild(st);
      row.appendChild(el("td", "align-right num cell-primary", r.area ? r.area + " m\u00b2" : ""));
      row.appendChild(el("td", "gh-fill-spacer"));
      body.appendChild(row);
    });
    agenda.done();
  }

  function renderWeek() {
    const named = sortedDates()[0] || store.todayIso; // a week over two months goes by the chosen day
    const mon = mondayOf(named);
    $("calMonthLabel").textContent = t("Office_MonthYearFormat", +named.slice(5, 7), +named.slice(0, 4));
    const week = [];
    for (let i = 0; i < 7; i++) week.push(addDays(mon, i));
    const q = normalizeSearch(query.trim());
    const listed = (r) => ofPrinter(r) && (!q || normalizeSearch([r.code, r.customer, r.material, r.printer, r.performer, t(STATUS_META[r.status].key)].join(" ")).includes(q));
    const all = [];
    week.forEach((d) => (byDay.get(d) || []).filter(listed).forEach((r) => all.push(r)));
    const bar = clear($("calStatusFilters"));
    ["ready", "sync", "done", "cancelled"].forEach((st) => {
      const b = el("button", "cal-st-btn" + (statusFilter === st ? " active" : ""));
      b.type = "button";
      b.dataset.calSt = st;
      b.setAttribute("aria-pressed", String(statusFilter === st));
      b.dataset.tip = t("Office_FilterStatus", t(STATUS_META[st].key));
      const d = el("span", "badge-dot");
      d.style.setProperty("background", "var(" + STATUS_META[st].ink + ")");
      b.appendChild(d);
      b.appendChild(el("span", "cal-st-lbl", t(STATUS_META[st].key)));
      b.appendChild(el("span", "cal-st-cnt num", String(all.filter((r) => r.status === st).length)));
      bar.appendChild(b);
    });
    const grid = $("calWeekView");
    // Opening an order draws the week again: the board and its days stay where they were scrolled to.
    const at = grid.dataset.week === mon ? [grid].concat(Array.from(grid.querySelectorAll(".week-col-body"))).map((n) => [n.scrollLeft, n.scrollTop]) : [];
    grid.dataset.week = mon;
    clear(grid);
    week.forEach((iso, i) => {
      const items = (byDay.get(iso) || []).filter((r) => (!statusFilter || r.status === statusFilter) && listed(r));
      const col = el("div", "week-col");
      const head = el("div", "week-col-head" + (iso === store.todayIso ? " today" : ""));
      head.appendChild(el("span", null, t(DOW[i]) + " \u00b7 " + fmtShort(iso)));
      head.appendChild(el("span", "col-count num", String(items.length)));
      col.appendChild(head);
      const body = el("div", "week-col-body");
      items.forEach((r) => {
        const on = selected().indexOf(r.id) >= 0;
        const card = el("div", "week-item" + (on ? " selected" : ""));
        card.dataset.oid = String(r.id);
        card.tabIndex = 0;
        card.setAttribute("role", "button");
        card.setAttribute("aria-pressed", String(on));
        card.setAttribute("aria-label", [r.code, r.customer, time12(r.due_sort * 1000), t(STATUS_META[r.status].key)].filter(Boolean).join(", "));
        const top = el("div", "week-item-top");
        top.appendChild(el("span", "num" + (isOverdue(r, store.todayIso) ? " overdue" : ""), time12(r.due_sort * 1000)));
        top.appendChild(badge(r.status));
        card.appendChild(top);
        const prod = el("div", "k-card-prod");
        prod.appendChild(el("div", "k-card-spec-primary", r.printer || ""));
        prod.appendChild(el("div", "k-card-material", r.material || ""));
        const line = el("div", "k-card-specs-line");
        line.appendChild(el("span", "num", (r.dims || "").replace(" x ", "\u00d7") + (r.qty ? " \u00d7 " + r.qty : "")));
        line.appendChild(el("span", "week-item-area num", (r.area || "") + " m\u00b2"));
        prod.appendChild(line);
        if (r.finishes && r.finishes.length) {
          const fin = el("div", "k-card-finishes");
          r.finishes.forEach((f) => fin.appendChild(el("span", "k-finish-badge", finishText(f))));
          prod.appendChild(fin);
        }
        card.appendChild(prod);
        const meta = el("div", "week-item-meta");
        meta.appendChild(el("span", "k-card-cust", r.customer || ""));
        card.appendChild(meta);
        body.appendChild(card);
      });
      col.appendChild(body);
      grid.appendChild(col);
    });
    if (at.length) [grid].concat(Array.from(grid.querySelectorAll(".week-col-body"))).forEach((n, i) => { [n.scrollLeft, n.scrollTop] = at[i]; });
  }

  function render() {
    const week = pane.mode === "week";
    // Rebuilding the grid keeps the keyboard on the same day, order or filter.
    const at = document.activeElement;
    const mine = (n) => $("view-calendar").contains(n) || $("tb-calendar").contains(n);
    const key = at && mine(at) ? ["iso", "oid", "calPr", "calSt"].filter((k) => at.dataset[k]).map((k) => "[data-" + k.replace(/[A-Z]/g, (c) => "-" + c.toLowerCase()) + '="' + CSS.escape(at.dataset[k]) + '"]')[0] : null;
    $("calSearchWrap").classList.toggle("hidden", !week);
    $("calStatusFilters").classList.toggle("hidden", !week);
    $("calMonthView").classList.toggle("hidden", week);
    $("calWeekView").classList.toggle("hidden", !week);
    document.querySelectorAll("#calModeSeg [data-cal-mode]").forEach((b) => {
      b.classList.toggle("active", b.dataset.calMode === pane.mode);
      b.setAttribute("aria-pressed", String(b.dataset.calMode === pane.mode));
    });
    $("calPrevBtn").dataset.tip = t(week ? "Office_PrevWeek" : "Calendar_PrevPeriod");
    $("calNextBtn").dataset.tip = t(week ? "Office_NextWeek" : "Calendar_NextPeriod");
    const chip = $("calPrinterChip");
    chip.classList.toggle("hidden", !printerFilter);
    $("calPrinterChipText").textContent = printerFilter ? t("Office_CalendarFilter", printerFilter) : "";
    chip.setAttribute("aria-label", printerFilter ? t("Office_CalendarFilterClear", printerFilter) : "");
    if (week) renderWeek(); else renderMonth();
    syncBatch();
    const back = key && Array.from(document.querySelectorAll(key)).find(mine);
    if (back) back.focus();
  }

  // Shows these orders in the inspector and marks them here; the user may keep an order with unsaved input instead.
  // A load or a batch may end after the calendar was left: the selection belongs to another tab then.
  async function show(ids, opts) {
    if (app.layout.tab !== "calendar") return;
    const was = selected().join();
    await app.views.inspector.showFor(ids, Object.assign({ rows }, opts));
    if (selected().join() !== was) render(); // a redraw on the second click would take the card away before its dblclick
  }
  function pinOrder(id) {
    app.pinInspector();
    show([id]);
  }
  // Mockup syncCalOrdersSelectionForDates: orders on other days are dropped, then the first order of the days takes their place.
  function followDates() {
    const list = sortedDates().flatMap((iso) => byDay.get(iso) || []).filter(ofPrinter).map((r) => r.id);
    const keep = selected().filter((id) => list.indexOf(id) >= 0);
    show(keep.length ? keep : list.slice(0, 1), { passive: true });
  }
  // Opening the tab with nothing selected starts at the first order of the day.
  function selectFirst() {
    if (opening && !selected().length) followDates();
    opening = false;
  }
  // A filter that hides some of the selected orders takes them out of the selection.
  function refilter() {
    render();
    if (picked.size && picked.size < selected().length) show(Array.from(picked), { passive: true });
  }

  // ---------- Agenda: table, selection, batch actions ----------
  const agenda = createSimpleTable({
    wrap: $("agendaList"), table: $("calAgendaTable"), redraw: refilter, app, tableId: "calendar-agenda",
    select: {
      set: picked, id: (r) => r.id, main: true, open: (r) => pinOrder(r.id),
      // The rows stay: a redraw on the first press would take the row away before its dblclick.
      async changed() {
        syncBatch();
        await app.views.inspector.showFor(Array.from(picked), { rows });
        if (picked.size !== selected().length || selected().some((id) => !picked.has(id))) render();
      }
    }
  });
  $("calAgendaTable").setAttribute("role", "grid"); // rows are selectable
  // The first order of a day is selected without being opened: cleared before the table hears the press, the same row is news to changed().
  $("agendaList").addEventListener("mousedown", (e) => {
    if (e.button === 0 && !e.ctrlKey && !e.metaKey && !e.shiftKey && e.target.closest("tr[data-oid]")) picked.clear();
  }, true);
  const batch = createBatchBar({
    bar: $("calBatchActions"), table: { get selected() { return Array.from(picked); }, select: (ids) => show(ids) }, wrap: $("agendaList"),
    rows: () => rows, anchor: $("calModeSeg"), reload: load, isManager: () => store.user.role === "manager", locked: () => false
  });
  function syncBatch() {
    const on = app.layout.tab === "calendar" && pane.mode === "month" && store.user.role !== "operator" && picked.size > 1;
    batch.render(on ? Array.from(picked) : []);
    $("calBottomBar").classList.toggle("hidden", !on);
  }
  new ResizeObserver(syncBatch).observe($("view-calendar")); // leaving the tab empties the bar: Orders has the same button ids

  // ---------- Days: click, drag box, keyboard ----------
  const grid = $("calDaysGrid");
  const daysShown = () => Array.from(grid.querySelectorAll("[data-iso]"), (n) => n.dataset.iso);
  function pickDays(list) {
    dates = new Set(list);
    render();
    followDates();
  }
  // From the anchor to iso, inside the month on screen.
  function rangeTo(iso) {
    const shown = daysShown();
    if (shown.indexOf(dateAnchor) < 0) dateAnchor = iso;
    const [a, z] = [dateAnchor, iso].sort();
    return shown.filter((d) => d >= a && d <= z);
  }
  const toggled = (list) => { const out = new Set(dates); list.forEach((d) => { if (!out.delete(d)) out.add(d); }); return out; };
  let dragged = false; // until the next press: a timer would run after a quick click that waits on a busy page
  grid.addEventListener("click", (e) => {
    const b = e.target.closest(".cal-day[data-iso]");
    if (!b || (dragged && e.detail)) return; // the click that ends the drag is not one; a key press (detail 0) always is
    const iso = b.dataset.iso;
    const more = e.ctrlKey || e.metaKey;
    if (e.shiftKey) { pickDays((more ? Array.from(dates) : []).concat(rangeTo(iso))); return; }
    dateAnchor = iso;
    const next = more ? toggled([iso]) : [iso];
    pickDays(next.size === 0 ? dates : next); // at least one day stays
  });
  grid.parentNode.addEventListener("mousedown", (e) => {
    if (e.button !== 0) return;
    dragged = false;
    const box = $("marqueeBox");
    const base = dates;
    let active = false;
    let hits = [];
    const move = (ev) => {
      if (!active && Math.hypot(ev.clientX - e.clientX, ev.clientY - e.clientY) < 6) return;
      active = true;
      const [left, right] = [e.clientX, ev.clientX].sort((a, b) => a - b);
      const [top, bottom] = [e.clientY, ev.clientY].sort((a, b) => a - b);
      Object.entries({ display: "block", left: left + "px", top: top + "px", width: right - left + "px", height: bottom - top + "px" }).forEach(([k, v]) => box.style.setProperty(k, v));
      hits = Array.from(grid.querySelectorAll("[data-iso]")).filter((n) => {
        const r = n.getBoundingClientRect();
        return r.right >= left && r.left <= right && r.bottom >= top && r.top <= bottom;
      }).map((n) => n.dataset.iso);
      const was = dates;
      dates = base;
      const next = e.ctrlKey || e.metaKey ? toggled(hits) : new Set((e.shiftKey ? Array.from(base) : []).concat(hits));
      dates = was;
      if (next.size && (next.size !== was.size || Array.from(next).some((d) => !was.has(d)))) pickDays(next);
    };
    const up = () => {
      document.removeEventListener("mousemove", move);
      document.removeEventListener("mouseup", up);
      box.style.setProperty("display", "none");
      if (!active) return;
      if (hits.length) dateAnchor = hits[hits.length - 1];
      dragged = true;
    };
    document.addEventListener("mousemove", move);
    document.addEventListener("mouseup", up);
  });
  grid.addEventListener("keydown", (e) => {
    const shown = daysShown();
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "a") {
      e.preventDefault();
      dateAnchor = shown[0];
      pickDays(shown);
      return;
    }
    const move = { ArrowLeft: -1, ArrowRight: 1, ArrowUp: -7, ArrowDown: 7 }[e.key];
    const at = shown.indexOf(e.target.dataset.iso);
    if (!move || at < 0) return;
    e.preventDefault();
    const to = shown[Math.max(0, Math.min(shown.length - 1, at + move))];
    if (!e.shiftKey) dateAnchor = to;
    pickDays(rangeTo(to));
    grid.querySelector('[data-iso="' + to + '"]').focus();
  });
  // With one of the orders in the agenda its table hears Escape itself.
  onEscape(() => { if ((pane.mode === "week" || pane.hidden === "second" || !picked.size) && selected().length) show([]); });
  // Enter or Space on a focused card works like a click; the agenda's table has its own keys.
  $("calWeekView").addEventListener("keydown", (e) => {
    if ((e.key !== "Enter" && e.key !== " ") || !e.target.dataset.oid) return;
    e.preventDefault();
    show([Number(e.target.dataset.oid)]);
  });
  $("calDaySummary").addEventListener("click", (e) => {
    const b = e.target.closest("[data-cal-pr]");
    if (!b) return;
    printerFilter = printerFilter === b.dataset.calPr ? null : b.dataset.calPr;
    refilter();
  });
  function clearPrinter() {
    printerFilter = null;
    render();
    $("calMonthBtn").focus(); // the chip is gone
  }
  $("calPrinterChip").addEventListener("click", clearPrinter);
  $("calPrinterChip").addEventListener("keydown", (e) => { if (e.key === "Delete" || e.key === "Backspace") { e.preventDefault(); clearPrinter(); } });
  $("calWeekView").addEventListener("click", (e) => {
    const c = e.target.closest(".week-item[data-oid]");
    if (c) show([Number(c.dataset.oid)]);
  });
  $("calWeekView").addEventListener("dblclick", (e) => {
    const c = e.target.closest(".week-item[data-oid]");
    if (c) pinOrder(Number(c.dataset.oid));
  });
  $("calStatusFilters").addEventListener("click", (e) => {
    const b = e.target.closest("[data-cal-st]");
    if (!b) return;
    statusFilter = statusFilter === b.dataset.calSt ? null : b.dataset.calSt;
    render();
  });
  document.querySelectorAll("#calModeSeg [data-cal-mode]").forEach((b) => b.addEventListener("click", () => {
    pane.mode = b.dataset.calMode;
    render();
    syncPanes();
    savePanes();
  }));
  const step = (n) => {
    if (pane.mode === "week") {
      const d = addDays(sortedDates()[0] || store.todayIso, n * 7);
      dates = new Set([d]);
      dateAnchor = d;
      year = +d.slice(0, 4);
      month = +d.slice(5, 7) - 1;
    } else {
      const dt = new Date(Date.UTC(year, month + n, 1));
      year = dt.getUTCFullYear();
      month = dt.getUTCMonth();
    }
    render();
  };
  $("calPrevBtn").addEventListener("click", () => step(-1));
  $("calNextBtn").addEventListener("click", () => step(1));
  function goToday() {
    dateAnchor = store.todayIso;
    year = +dateAnchor.slice(0, 4);
    month = +dateAnchor.slice(5, 7) - 1;
    pickDays([dateAnchor]);
  }
  $("calMonthBtn").addEventListener("click", (e) => {
    e.stopPropagation();
    const ym = year + "-" + String(month + 1).padStart(2, "0");
    openCalendar(e.currentTarget, ym + "-01", (v) => {
      year = +v.slice(0, 4);
      month = +v.slice(5, 7) - 1;
      if (pane.mode === "week") { dateAnchor = v + "-01"; dates = new Set([dateAnchor]); }
      render();
    }, { todayIso: store.todayIso, mode: "month", quickLabel: t(pane.mode === "month" ? "Calendar_Today" : "Office_ThisWeek"), onQuick: goToday });
  });
  const search = $("calSearch");
  search.addEventListener("input", () => {
    query = search.value;
    $("calSearchClear").classList.toggle("hidden", !query);
    render();
  });
  $("calSearchClear").addEventListener("click", () => { search.value = ""; query = ""; $("calSearchClear").classList.add("hidden"); render(); });

  // ---------- Panes: size, side, hidden (mockup syncTabSplitLayouts) ----------
  const [view, left, bar] = [$("calMonthView"), $("calLeft"), $("calSplitter")];
  const savePanes = () => saveLayout("calendar", () => ({ patch: { calendar_layout: Object.assign({}, pane) } }));
  const axis = () => (sideBySide(pane.split_dir) ? "width" : "height");
  function syncPanes() {
    syncSplit(view, bar, pane.split_dir);
    ["width", "height"].forEach((k) => left.style.removeProperty(k)); // without a size the stylesheet's own applies
    if (pane.left_size && pane.hidden === "none") left.style.setProperty(axis(), pane.left_size + "px");
    [[left, "first"], [$("calAgenda"), "second"]].forEach(([n, which]) => {
      n.classList.toggle("pw-pane-hidden", pane.hidden === which);
      n.classList.toggle("pw-pane-expanded", pane.hidden !== which && pane.hidden !== "none");
    });
    bar.classList.toggle("hidden", pane.hidden !== "none");
    const chips = clear($("calRestorePanes"));
    if (pane.mode === "week" || pane.hidden === "none") return;
    chips.appendChild(restoreChip(t(pane.hidden === "first" ? "Office_PaneShow_Calendar" : "Office_PaneShow_CalendarAgenda"), () => {
      pane.hidden = "none";
      syncPanes();
      savePanes();
      bar.focus(); // the chip is gone
    }));
  }
  function hidePane(which) {
    pane.hidden = which;
    syncPanes();
    savePanes();
    showToast(t(which === "first" ? "Office_PaneHidden_Calendar" : "Office_PaneHidden_CalendarAgenda"));
  }
  // The height that shows the whole month and the whole summary beside it (mockup getCalFitHeight).
  function fitHeight() {
    const px = (n, k) => parseFloat(getComputedStyle(n)[k]) || 0;
    const tall = (n) => px(n, "paddingTop") + px(n, "paddingBottom");
    const month = grid.parentNode;
    const names = grid.previousElementSibling;
    const summary = $("calDaySummary");
    return Math.ceil(Math.max(120, tall(month) + names.offsetHeight + px(names, "marginBottom") + grid.offsetHeight,
      tall(summary) + Math.max(...Array.from(summary.querySelectorAll(".day-sum-col"), (n) => n.offsetHeight))));
  }
  bindSplitter(bar, t("Office_ResizeCalendar"), () => {
    const across = sideBySide(pane.split_dir);
    const total = Math.max(260, Math.round(view.getBoundingClientRect()[axis()] - 1));
    const [min, far] = across ? [260, 320] : [180, 168];
    const max = Math.max(min + 40, total - far);
    return {
      side: pane.split_dir, pane: left, min, max, normal: across ? 316 : Math.min(max, fitHeight()),
      get: () => Math.round(left.getBoundingClientRect()[axis()]),
      set: (v) => { pane.left_size = v; left.style.setProperty(axis(), v + "px"); },
      commit: savePanes,
      hide: () => hidePane("first"),
      other: { pane: $("calAgenda"), min: far, total, hide: () => hidePane("second") }
    };
  });
  bindPaneDrag(left, view, true, (dir) => {
    if (sideBySide(dir) !== sideBySide(pane.split_dir)) pane.left_size = null; // a width is no height
    pane.split_dir = dir;
    syncPanes();
    savePanes();
  });
  function applyLayout(saved) {
    Object.assign(pane, saved && saved.calendar_layout);
    syncPanes();
  }
  applyLayout(app.savedLayout);
  store.on("layout", (saved) => { applyLayout(saved); if (app.layout.tab === "calendar") render(); });

  // Off screen the set is only marked stale; opening the tab loads it again.
  function refresh(next) {
    if (!loaded || (next !== undefined && next === generation)) return;
    if (app.layout.tab === "calendar") load(); else loaded = false;
  }

  store.on("today", (was) => {
    if (dates.size === 1 && dates.has(was)) { // still on "today": follow it
      dates = new Set([store.todayIso]);
      dateAnchor = store.todayIso;
      year = +dateAnchor.slice(0, 4);
      month = +dateAnchor.slice(5, 7) - 1;
    }
    refresh();
    if (app.layout.tab === "calendar") render();
  });

  return {
    render: () => {
      opening = true;
      if (!loaded) load();
      render();
      if (loaded) selectFirst();
    },
    refresh
  };
}
