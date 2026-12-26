// "Lich giao" Month (heat grid, multi-day selection, summary, agenda) and Week (7 columns of cards) by expected_delivery_at.
import { API, $, t, el, ico, clear, call, errorText, store, badge, isOverdue, dueIso, addDays, mondayOf, fmtDate, fmtShort, fmtArea, time12, normalizeSearch, STATUS_META } from "../core/store.js";
import { openCalendar } from "../core/pw-calendar-widget.js";
import { setNotice, partialNotice } from "../core/notice-bar.js";

const DOW = ["Office_Dow_Mon", "Office_Dow_Tue", "Office_Dow_Wed", "Office_Dow_Thu", "Office_Dow_Fri", "Office_Dow_Sat", "Office_Dow_Sun"];
// Widths as the mockup's default auto-fit renders them at 1440 px.
const AGENDA = [["time", "Office_Col_Time", 90], ["code", "Col_Code", 108], ["customer", "Col_Customer", 196], ["printer", "Col_Printer", 109], ["status", "Col_Status", 136], ["area", "Col_AreaM2", 133, true]];
const AGENDA_SORT = { time: (r) => r.due_sort, code: (r) => r.code, customer: (r) => r.customer || "", printer: (r) => r.printer || "", status: (r) => Object.keys(STATUS_META).indexOf(r.status), area: (r) => r.area_sort || 0 };
const unprinted = (r) => r.status === "ready" || r.status === "sync";

export function initCalendar(app) {
  let mode = "month";
  let year = +store.todayIso.slice(0, 4);
  let month = +store.todayIso.slice(5, 7) - 1;
  let dates = new Set([store.todayIso]);
  let dateAnchor = store.todayIso;
  let printerFilter = null;
  let statusFilter = null;
  let query = "";
  let agendaSort = null; // {key, dir}
  // The calendar reads its own All set (by delivery day), independent of the table's statistics period (spec item 13).
  let rows = [];
  let loaded = false;
  let byDay = new Map();
  let loadGen = 0;
  let generation = null; // Core snapshot the rows came from
  const selected = () => app.views.inspector.currentIds();

  async function load() {
    const gen = ++loadGen;
    const res = await call("GET", API.orders);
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
    const agendaRows = counted.slice().sort((a, b) => a.due_sort - b.due_sort);
    if (agendaSort) {
      const f = AGENDA_SORT[agendaSort.key];
      const dir = agendaSort.dir === "asc" ? 1 : -1;
      agendaRows.sort((a, b) => { const x = f(a); const y = f(b); return (typeof x === "number" ? x - y : String(x).localeCompare(String(y), "vi")) * dir; });
    }
    const head = clear($("calAgendaThead"));
    const table = $("calAgendaTable");
    table.setAttribute("role", "grid"); // rows are selectable
    table.setAttribute("aria-label", datesLabel(sel));
    let cg = table.querySelector("colgroup");
    if (!cg) { cg = document.createElement("colgroup"); table.insertBefore(cg, table.firstChild); }
    clear(cg);
    const tr = el("tr");
    let sumW = 0;
    AGENDA.forEach(([key, labelKey, w, right]) => {
      const col = document.createElement("col");
      col.style.setProperty("width", w + "px");
      cg.appendChild(col);
      sumW += w;
      const th = el("th", right ? "align-right" : "");
      th.dataset.colKey = key;
      const inner = el("div", "th-inner");
      inner.appendChild(el("span", "th-label", t(labelKey)));
      const fb = el("button", "col-filter-btn" + (agendaSort && agendaSort.key === key ? " active" : ""));
      fb.type = "button";
      fb.dataset.agendaSort = key;
      fb.dataset.tip = t("Office_AgendaSort", t(labelKey));
      fb.setAttribute("aria-label", fb.dataset.tip);
      if (agendaSort && agendaSort.key === key) th.setAttribute("aria-sort", agendaSort.dir === "asc" ? "ascending" : "descending");
      fb.appendChild(ico(agendaSort && agendaSort.key === key ? (agendaSort.dir === "asc" ? "sort-asc" : "sort-desc") : "funnel", 13));
      inner.appendChild(fb);
      th.appendChild(inner);
      tr.appendChild(th);
    });
    const fillW = Math.max(0, $("agendaList").clientWidth - sumW);
    const fc = document.createElement("col");
    fc.style.setProperty("width", fillW + "px");
    cg.appendChild(fc);
    table.style.setProperty("width", sumW + fillW + "px");
    tr.appendChild(el("th", "gh-fill-col"));
    head.appendChild(tr);
    const body = clear($("calAgendaTbody"));
    if (!agendaRows.length) {
      const er = el("tr");
      const td = el("td", "pw-empty-cell", t(multi ? "Office_AgendaEmptyMulti" : "Office_AgendaEmpty"));
      td.colSpan = AGENDA.length + 1;
      er.appendChild(td);
      body.appendChild(er);
    }
    agendaRows.forEach((r) => {
      const on = selected().indexOf(r.id) >= 0;
      const row = el("tr", on ? "selected" : "");
      row.dataset.oid = String(r.id);
      row.tabIndex = 0;
      row.setAttribute("aria-selected", String(on));
      const timeText = (multi ? fmtShort(dueIso(r)) + " " : "") + time12(r.due_sort * 1000);
      row.appendChild(el("td", "num " + (isOverdue(r, store.todayIso) ? "cell-overdue" : "cell-secondary"), timeText));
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
  }

  function renderWeek() {
    const mon = mondayOf(sortedDates()[0] || store.todayIso);
    $("calMonthLabel").textContent = t("Office_MonthYearFormat", +mon.slice(5, 7), +mon.slice(0, 4));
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
          r.finishes.forEach((f) => fin.appendChild(el("span", "k-finish-badge", f)));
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
    const week = mode === "week";
    // Rebuilding the grid keeps the keyboard on the same day, order or filter.
    const at = document.activeElement;
    const mine = (n) => $("view-calendar").contains(n) || $("tb-calendar").contains(n);
    const key = at && mine(at) ? ["iso", "oid", "calPr", "calSt", "agendaSort"].filter((k) => at.dataset[k]).map((k) => "[data-" + k.replace(/[A-Z]/g, (c) => "-" + c.toLowerCase()) + '="' + at.dataset[k] + '"]')[0] : null;
    $("calSearchWrap").classList.toggle("hidden", !week);
    $("calStatusFilters").classList.toggle("hidden", !week);
    $("calMonthView").classList.toggle("hidden", week);
    $("calWeekView").classList.toggle("hidden", !week);
    document.querySelectorAll("#calModeSeg [data-cal-mode]").forEach((b) => {
      b.classList.toggle("active", b.dataset.calMode === mode);
      b.setAttribute("aria-pressed", String(b.dataset.calMode === mode));
    });
    $("calPrevBtn").dataset.tip = t(week ? "Office_PrevWeek" : "Calendar_PrevPeriod");
    $("calNextBtn").dataset.tip = t(week ? "Office_NextWeek" : "Calendar_NextPeriod");
    const chip = $("calPrinterChip");
    chip.classList.toggle("hidden", !printerFilter);
    $("calPrinterChipText").textContent = printerFilter ? t("Office_CalendarFilter", printerFilter) : "";
    chip.setAttribute("aria-label", printerFilter ? t("Office_CalendarFilterClear", printerFilter) : "");
    if (week) renderWeek(); else renderMonth();
    const back = key && Array.from(document.querySelectorAll(key)).find(mine);
    if (back) back.focus();
  }

  async function selectOrder(id, opts) {
    const was = selected().join();
    await app.views.inspector.showFor([id], opts);
    if (selected().join() !== was) render(); // a redraw on the second click would take the node away before its dblclick
  }
  function pinOrder(id) {
    app.pinInspector();
    selectOrder(id);
  }
  // Mockup: choosing days moves the inspector to their first order unless the shown one is among them.
  function followDates() {
    const dayRows = [];
    sortedDates().forEach((iso) => dayRows.push(...(byDay.get(iso) || [])));
    if (dayRows.length && !dayRows.some((r) => selected().indexOf(r.id) >= 0)) selectOrder(dayRows[0].id, { passive: true });
  }

  $("calDaysGrid").addEventListener("keydown", (e) => {
    const move = { ArrowLeft: -1, ArrowRight: 1, ArrowUp: -7, ArrowDown: 7 }[e.key];
    const iso = e.target.dataset.iso;
    if (!move || !iso) return;
    e.preventDefault();
    const to = addDays(iso, move);
    if (to.slice(0, 7) !== iso.slice(0, 7)) { step(move > 0 ? 1 : -1); }
    const b = $("calDaysGrid").querySelector('[data-iso="' + to + '"]');
    if (!b) return;
    $("calDaysGrid").querySelectorAll('[tabindex="0"]').forEach((n) => { n.tabIndex = -1; });
    b.tabIndex = 0;
    b.focus();
  });
  $("calDaysGrid").addEventListener("click", (e) => {
    const b = e.target.closest(".cal-day[data-iso]");
    if (!b) return;
    const iso = b.dataset.iso;
    if (e.shiftKey && dateAnchor) {
      const [a, z] = [dateAnchor, iso].sort();
      dates = new Set();
      for (let d = a; d <= z; d = addDays(d, 1)) dates.add(d);
    } else if (e.ctrlKey || e.metaKey) {
      if (dates.has(iso) && dates.size > 1) dates.delete(iso); else dates.add(iso);
      dateAnchor = iso;
    } else {
      dates = new Set([iso]);
      dateAnchor = iso;
    }
    render();
    followDates();
  });
  // Enter or Space on a focused order works like a click.
  $("view-calendar").addEventListener("keydown", (e) => {
    if ((e.key !== "Enter" && e.key !== " ") || !e.target.dataset.oid) return;
    e.preventDefault();
    selectOrder(Number(e.target.dataset.oid));
  });
  $("calDaySummary").addEventListener("click", (e) => {
    const b = e.target.closest("[data-cal-pr]");
    if (!b) return;
    printerFilter = printerFilter === b.dataset.calPr ? null : b.dataset.calPr;
    render();
  });
  function clearPrinter() {
    printerFilter = null;
    render();
    $("calMonthBtn").focus(); // the chip is gone
  }
  $("calPrinterChip").addEventListener("click", clearPrinter);
  $("calPrinterChip").addEventListener("keydown", (e) => { if (e.key === "Delete" || e.key === "Backspace") { e.preventDefault(); clearPrinter(); } });
  $("calAgendaThead").addEventListener("click", (e) => {
    const b = e.target.closest("[data-agenda-sort]");
    if (!b) return;
    const key = b.dataset.agendaSort;
    agendaSort = !agendaSort || agendaSort.key !== key ? { key, dir: "asc" } : agendaSort.dir === "asc" ? { key, dir: "desc" } : null;
    render();
  });
  $("calAgendaTbody").addEventListener("click", (e) => {
    const tr = e.target.closest("tr[data-oid]");
    if (tr) selectOrder(Number(tr.dataset.oid));
  });
  $("calAgendaTbody").addEventListener("dblclick", (e) => {
    const tr = e.target.closest("tr[data-oid]");
    if (tr) pinOrder(Number(tr.dataset.oid));
  });
  $("calWeekView").addEventListener("click", (e) => {
    const c = e.target.closest(".week-item[data-oid]");
    if (c) selectOrder(Number(c.dataset.oid));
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
  document.querySelectorAll("#calModeSeg [data-cal-mode]").forEach((b) => b.addEventListener("click", () => { mode = b.dataset.calMode; render(); }));
  const step = (n) => {
    if (mode === "week") {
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
  $("calMonthBtn").addEventListener("click", (e) => {
    e.stopPropagation();
    const ym = year + "-" + String(month + 1).padStart(2, "0");
    openCalendar(e.currentTarget, ym + "-01", (v) => {
      if (!v) return;
      year = +v.slice(0, 4);
      month = +v.slice(5, 7) - 1;
      if (mode === "week") { dates = new Set([v.length === 7 ? v + "-01" : v]); dateAnchor = sortedDates()[0]; }
      render();
    }, { todayIso: store.todayIso, mode: mode === "month" ? "month" : "day" });
  });
  const search = $("calSearch");
  search.addEventListener("input", () => {
    query = search.value;
    $("calSearchClear").classList.toggle("hidden", !query);
    render();
  });
  $("calSearchClear").addEventListener("click", () => { search.value = ""; query = ""; $("calSearchClear").classList.add("hidden"); render(); });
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
    render: () => { if (!loaded) load(); render(); },
    refresh
  };
}
