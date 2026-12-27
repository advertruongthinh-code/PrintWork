// The calendar's printer filter: seen in Month and Week, cleared by click or Delete, followed by the counters.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

const chip = () => app.eval("(() => { const n = document.getElementById('calPrinterChip'); return n && n.offsetParent ? n.textContent.trim() : null; })()");
const nums = (sel) => app.eval("Array.from(document.querySelectorAll(" + JSON.stringify(sel) + ")).map((n) => Number(n.textContent))");

test("a printer chosen in the calendar stays visible in both views and the counters follow it", async () => {
  await app.open({ rows: 2000 });
  await app.click('[data-tab="calendar"]');
  await app.until(() => app.eval("document.querySelectorAll('#calAgendaTbody tr[data-oid]').length > 1"), "month");
  assert.equal(await chip(), null);
  const printer = await app.eval("document.querySelector('#calAgendaTbody tr[data-oid] td:nth-child(4)').textContent");
  await app.click('[data-cal-mode="week"]');
  const all = await nums(".cal-st-cnt");
  await app.click('[data-cal-mode="month"]');
  await app.click('[data-cal-pr="' + printer + '"]');
  assert.ok((await chip()).includes(printer));
  const listed = await app.eval("document.querySelectorAll('#calAgendaTbody tr[data-oid]').length");
  assert.equal((await nums("#calDaySummary .sum-stat-val"))[0], listed);
  await app.click('[data-cal-mode="week"]');
  assert.ok((await chip()).includes(printer));
  const some = await nums(".cal-st-cnt");
  const cards = await app.eval("Array.from(document.querySelectorAll('#calWeekView .week-item .k-card-spec-primary')).map((n) => n.textContent)");
  assert.deepEqual(Array.from(new Set(cards)), [printer]);
  const sum = (list) => list.reduce((a, b) => a + b, 0);
  assert.ok(sum(some) < sum(all) && sum(some) <= cards.length);
  await app.click("#calPrinterChip");
  assert.equal(await chip(), null);
  assert.deepEqual(await nums(".cal-st-cnt"), all);
  // The same by keyboard.
  await app.click('[data-cal-mode="month"]');
  await app.click('[data-cal-pr="' + printer + '"]');
  await app.eval("(document.getElementById('calPrinterChip').focus(), true)");
  await app.key("Delete");
  assert.equal(await chip(), null);
  assert.equal(await app.eval("document.activeElement.id"), "calMonthBtn");
});

test("Week keeps its day, filters and scroll while the detail panel closes and another order opens it again", async () => {
  await app.open({ rows: 2000 });
  await app.click('[data-tab="calendar"]');
  await app.until(() => app.eval("document.querySelectorAll('#calAgendaTbody tr[data-oid]').length > 1"), "month");
  await app.click("#calAgendaTbody tr[data-oid]");
  await app.click('[data-cal-pr="' + (await app.eval("document.querySelector('#calAgendaTbody tr[data-oid] td:nth-child(4)').textContent")) + '"]');
  await app.click('[data-cal-mode="week"]');
  await app.click('[data-cal-st="done"]');
  const state = () => app.eval("[document.getElementById('calMonthLabel').textContent, document.getElementById('calPrinterChip').textContent, document.querySelector('.cal-st-btn.active').dataset.calSt, document.querySelector('[data-cal-mode].active').dataset.calMode, Array.from(document.querySelectorAll('.week-item')).map((n) => n.dataset.oid).join()]");
  const panelLeft = () => app.eval("(() => { const n = document.getElementById('rightPanel'); return n.matches('.floating:not(.floating-open)') ? null : Math.round(n.getBoundingClientRect().left); })()");
  const was = await state();
  const left = await panelLeft();
  const scrolled = await app.eval("(() => { const w = document.getElementById('calWeekView'); w.scrollLeft = 9999; return w.scrollLeft; })()");
  assert.ok(left > 0 && scrolled > 0);
  assert.equal(await panelLeft(), left); // only the seven days move
  await app.key(".", { ctrl: true });
  assert.equal(await panelLeft(), null);
  assert.deepEqual(await state(), was);
  const across = () => app.eval("document.getElementById('calWeekView').scrollLeft");
  const wider = await across(); // the board has the room of the panel now
  // An order of the last day that is only in sight because the day is scrolled.
  const id = await app.eval("(() => { const n = Array.from(document.querySelectorAll('.week-item')).pop(); n.closest('.week-col-body').scrollTop = 9999; return n.dataset.oid; })()");
  const down = () => app.eval("document.querySelector('.week-item[data-oid=\"" + id + "\"]').closest('.week-col-body').scrollTop");
  const depth = await down();
  await app.dblclick('.week-item[data-oid="' + id + '"]');
  const code = (await app.orders()).rows.find((r) => r.id === Number(id)).code;
  await app.until(() => app.eval("document.getElementById('rpHeaderTitle') && document.getElementById('rpHeaderTitle').textContent.includes('" + code + "')"), "opened again");
  assert.equal(await panelLeft(), left);
  assert.deepEqual(await state(), was);
  assert.deepEqual([await across(), await down()], [wider, depth]);
});

test("the heat map and its day tips count the same orders as the totals of the chosen printer", async () => {
  await app.open({ rows: 2000 });
  await app.click('[data-tab="calendar"]');
  await app.until(() => app.eval("document.querySelectorAll('#calAgendaTbody tr[data-oid]').length > 1"), "month");
  const days = () => app.eval("Array.from(document.querySelectorAll('#calDaysGrid .cal-day[data-iso]')).map((n) => ({ iso: n.dataset.iso, tip: n.dataset.tip, label: n.getAttribute('aria-label'), heat: (/heat-\\d/.exec(n.className) || [''])[0] }))");
  const all = await days();
  await app.click('[data-cal-pr="' + await app.eval("document.querySelector('#calAgendaTbody tr[data-oid] td:nth-child(4)').textContent") + '"]');
  const some = await days();
  assert.ok(some.some((d, i) => d.heat < all[i].heat));
  for (const day of some.filter((d, i) => d.tip !== all[i].tip).slice(0, 6)) {
    await app.click('.cal-day[data-iso="' + day.iso + '"]');
    const [orders, m2] = await app.eval("Array.from(document.querySelectorAll('#calDaySummary .sum-stat-val')).map((n) => parseFloat(n.textContent))");
    const [, tipOrders, tipM2] = /: (\d+) \D+([\d.]+) m/.exec(day.tip) || [null, "0", "0"];
    assert.deepEqual([Number(tipOrders), Number(tipM2).toFixed(1), day.label], [orders, m2.toFixed(1), day.tip], day.iso);
    assert.equal(day.heat, m2 <= 0 ? "" : m2 >= 90 ? "heat-4" : m2 >= 30 ? "heat-3" : m2 >= 15 ? "heat-2" : "heat-1", day.iso);
  }
});

// ---------- Selection, panes and keys as the mockup ----------
const openMonth = async (q) => {
  await app.open(Object.assign({ rows: 2000 }, q));
  // Orders starts with its first order open, and the calendar keeps an order that is already picked.
  await app.until(() => app.eval("Boolean(document.querySelector('#ordersTbody tr.selected'))"), "first order");
  await app.key("Escape");
  await app.until(() => app.eval("!document.querySelector('#ordersTbody tr.selected')"), "nothing picked");
  await app.click('[data-tab="calendar"]');
  await app.until(() => app.eval("document.querySelectorAll('#calAgendaTbody tr[data-oid]').length > 2 && document.querySelectorAll('#calAgendaTbody tr.selected').length === 1"), "month with its first order");
};
const oids = (sel) => app.eval("Array.from(document.querySelectorAll('#calAgendaTbody tr[data-oid]" + (sel || "") + "')).map((n) => n.dataset.oid)");
const panel = () => app.eval("(document.getElementById('rpHeaderTitle') || { textContent: '' }).textContent");
const daysOn = () => app.eval("Array.from(document.querySelectorAll('#calDaysGrid .cal-day.selected')).map((n) => n.dataset.iso)");
const days = () => app.eval("Array.from(document.querySelectorAll('#calDaysGrid [data-iso]')).map((n) => n.dataset.iso)");
const day = (iso) => '#calDaysGrid [data-iso="' + iso + '"]';
const calendarLayout = async () => (await (await fetch(app.base + "/local/api/ui-layout", { headers: { "X-PrintWork-Local-Token": "qa-csrf" } })).json()).calendar_layout;

test("the agenda picks several orders: the panel and the batch bar follow, and Week or another tab takes the bar away", async () => {
  await openMonth();
  const ids = await oids();
  assert.deepEqual(await oids(".selected"), [ids[0]]);
  await app.click('#calAgendaTbody [data-oid="' + ids[1] + '"]', { ctrl: true });
  assert.deepEqual(await oids(".selected"), ids.slice(0, 2));
  await app.until(async () => /\b2\b/.test(await panel()), "panel of two");
  const bar = () => app.eval("document.getElementById('calBottomBar').offsetHeight > 0 && document.querySelectorAll('#calBatchActions button').length > 2");
  assert.equal(await bar(), true);
  await app.click('[data-cal-mode="week"]');
  assert.equal(await bar(), false);
  await app.click('[data-cal-mode="month"]');
  assert.equal(await bar(), true);
  await app.click('[data-tab="orders"]');
  await app.until(() => app.eval("document.querySelectorAll('#calBatchActions button').length === 0"), "bar emptied");
  await app.click('[data-tab="calendar"]');
  await app.until(bar, "bar back");
  await app.eval("(document.getElementById('agendaList').focus(), true)");
  await app.key("a", { ctrl: true });
  assert.equal((await oids(".selected")).length, ids.length);
  await app.key("Escape");
  assert.deepEqual(await oids(".selected"), []);
  assert.equal(await bar(), false);
});

test("the bar of the agenda deletes published orders that are not cancelled, an operator has no such bar", async () => {
  await openMonth({ actor: "mgr-1" });
  const all = (await app.orders()).rows;
  const ids = (await oids()).filter((id) => ["ready", "sync", "done"].includes(all.find((r) => String(r.id) === id).status)).slice(0, 2);
  assert.equal(ids.length, 2);
  await app.click('#calAgendaTbody [data-oid="' + ids[0] + '"]');
  await app.click('#calAgendaTbody [data-oid="' + ids[1] + '"]', { ctrl: true });
  await app.click("#calBatchActions #ordBatchStateBtn");
  await app.click('#sharedPopover [data-batch="soft-delete"]');
  await app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement)"), "question");
  assert.equal(await app.eval("document.getElementById('pwConfirmMsg').textContent"), await app.eval("import('/js/core/store.js').then((m) => m.t('Office_AskSoftDeleteManyOpenFormat', 2, 2))"));
  await app.click("#pwConfirmCard .btn-danger");
  const sent = await app.until(async () => (await app.control({})).writes.find((w) => w.path.endsWith("/batch/soft-delete")), "sent");
  assert.deepEqual([sent.body.cancel_first, sent.body.items.map((i) => String(i.id)).sort()], [true, ids.slice().sort()]);
  await app.until(async () => !(await oids()).some((id) => ids.includes(id)), "gone from the agenda");

  await app.openBoard({ rows: 400 });
  await app.click('[data-tab="calendar"]');
  await app.click('[data-cal-mode="month"]');
  const month = await days();
  await app.click(day(month[0]));
  await app.click(day(month[month.length - 1]), { shift: true });
  const mine = await app.until(async () => { const n = await oids(); return n.length > 1 && n; }, "agenda");
  await app.click('#calAgendaTbody [data-oid="' + mine[0] + '"]');
  await app.click('#calAgendaTbody [data-oid="' + mine[1] + '"]', { ctrl: true });
  assert.equal(await app.eval("document.querySelectorAll('#ordBatchStateBtn').length"), 0);
});

test("orders completed in the agenda stay selected, with the actions of their new state", async () => {
  await openMonth({ actor: "mgr-1" });
  const all = (await app.orders()).rows;
  const ids = (await oids()).filter((id) => ["ready", "sync"].includes(all.find((r) => String(r.id) === id).status)).slice(0, 2);
  await app.click('#calAgendaTbody [data-oid="' + ids[0] + '"]');
  await app.click('#calAgendaTbody [data-oid="' + ids[1] + '"]', { ctrl: true });
  await app.click("#calBatchActions #ordBatchStateBtn");
  await app.click('#sharedPopover [data-batch="complete"]');
  await app.until(() => app.eval("Boolean(document.querySelector('#calBatchActions #ordBatchPrinterBtn')) && document.getElementById('ordBatchPrinterBtn').disabled && !document.getElementById('ordBatchStateBtn').disabled"), "bar of completed orders");
  assert.deepEqual((await oids(".selected")).sort(), ids.slice().sort());
  await app.click("#calBatchActions #ordBatchStateBtn");
  assert.deepEqual(await app.eval("['complete', 'reopen'].map((a) => Boolean(document.querySelector('#sharedPopover [data-batch=' + a + ']')))"), [false, true]);
});

test("a press on the calendar leaves no listener behind", async () => {
  await openMonth();
  const count = async () => {
    const { result } = await app.page.send("Runtime.evaluate", { expression: "document" });
    const { listeners } = await app.page.send("DOMDebugger.getEventListeners", { objectId: result.objectId });
    return listeners.filter((l) => l.type === "pointerup" || l.type === "pointercancel").length;
  };
  const before = await count();
  const [first, second] = await days();
  for (const iso of [first, second, first]) await app.click(day(iso));
  assert.equal(await count(), before);
});

test("days are chosen by drag box, range and arrows, and the selection moves to their orders", async () => {
  await openMonth();
  const all = await days();
  const row = all.slice(7, 10);
  const from = await app.center(day(row[0]));
  await app.drag(from, await app.center(day(row[2])));
  assert.ok((await daysOn()).length >= 2);
  const dragged = await daysOn();
  assert.ok(row.every((d) => dragged.includes(d)));
  await app.click(day(all[3]));
  assert.deepEqual(await daysOn(), [all[3]]);
  await app.click(day(all[6]), { shift: true });
  assert.deepEqual(await daysOn(), all.slice(3, 7));
  await app.click(day(all[3]));
  await app.key("ArrowRight");
  assert.deepEqual(await daysOn(), [all[4]]);
  await app.key("ArrowRight", { shift: true });
  assert.deepEqual(await daysOn(), all.slice(4, 6));
  assert.equal(await app.eval("document.activeElement.dataset.iso"), all[5]);
  await app.key("a", { ctrl: true });
  assert.equal((await daysOn()).length, all.length);
  await app.click(day(all[0]));
  await app.click(day(all[2]), { ctrl: true });
  const short = (d) => d.slice(8) + "/" + d.slice(5, 7);
  assert.ok((await app.eval("document.getElementById('calAgendaTable').getAttribute('aria-label')")).includes("(" + short(all[0]) + ", " + short(all[2]) + ")"));
});

test("Escape empties the panel in Week too, but not when it closes a popover", async () => {
  await openMonth();
  const shown = () => app.eval("[Boolean(document.getElementById('rpTabPanel')), document.querySelectorAll('.week-item.selected').length]");
  await app.click('[data-cal-mode="week"]');
  assert.deepEqual(await shown(), [true, 1]);
  await app.click("#calMonthBtn");
  await app.key("Escape");
  assert.deepEqual(await shown(), [true, 1]);
  await app.key("Escape");
  assert.deepEqual(await shown(), [false, 0]);
});

test("the month pane docks on another side, hides, comes back, and the layout is saved", async () => {
  await openMonth();
  assert.equal(await app.eval("document.getElementById('calSplitter').getAttribute('aria-orientation')"), "horizontal");
  await app.eval("(document.getElementById('calSplitter').focus(), true)");
  const height = () => app.eval("Math.round(document.getElementById('calLeft').getBoundingClientRect().height)");
  const was = await height();
  await app.key("ArrowDown");
  assert.ok((await height()) > was);
  // By its summary, which is no control, to the left edge of the view.
  const box = await app.eval("(() => { const s = document.getElementById('calDaySummary').getBoundingClientRect(); const v = document.getElementById('calMonthView').getBoundingClientRect(); return { x: s.right - 6, y: s.bottom - 6, left: v.left + 12, mid: v.top + v.height / 2 }; })()");
  await app.drag({ x: box.x, y: box.y }, { x: box.left, y: box.mid });
  await app.until(() => app.eval("document.getElementById('calMonthView').className === 'cal-layout is-horizontal'"), "docked left");
  assert.equal(await app.eval("document.getElementById('calLeft').offsetWidth"), 316);
  await app.until(async () => (await calendarLayout()).split_dir === "left", "saved side");
  // Dragged shut, then back by the chip.
  const bar = await app.center("#calSplitter");
  await app.drag(bar, { x: box.left - 8, y: bar.y });
  const chipThere = () => app.eval("document.querySelectorAll('#calRestorePanes button').length === 1");
  await app.until(chipThere, "month hidden");
  assert.equal(await app.eval("document.getElementById('calLeft').offsetWidth"), 0);
  await app.until(async () => (await calendarLayout()).hidden === "first", "saved hidden");
  await app.click("#calRestorePanes button");
  assert.ok(await app.eval("document.getElementById('calLeft').offsetWidth > 200 && document.querySelectorAll('#calRestorePanes button').length === 0"));
  await app.click('[data-cal-mode="week"]');
  await app.until(async () => (await calendarLayout()).mode === "week", "saved mode");
});

test("the month picker brings the calendar back to today, in Week to this week", async () => {
  await openMonth();
  const label = () => app.eval("document.getElementById('calMonthLabel').textContent");
  const now = await label();
  await app.click("#calNextBtn");
  assert.notEqual(await label(), now);
  await app.click("#calMonthBtn");
  await app.click("#pwWin11Cal .w11-foot-btn");
  assert.equal(await label(), now);
  assert.deepEqual(await daysOn(), [await app.eval("document.querySelector('#calDaysGrid .today').dataset.iso")]);
  await app.click('[data-cal-mode="week"]');
  const week = await label();
  await app.click("#calPrevBtn");
  await app.click("#calMonthBtn");
  assert.equal(await app.eval("document.querySelector('#pwWin11Cal .w11-foot-btn').textContent"), "Tu\u1ea7n n\u00e0y");
  await app.click("#pwWin11Cal .w11-foot-btn");
  assert.equal(await label(), week);
  // A month opens the week of its first day.
  await app.click("#calMonthBtn");
  await app.click("#pwWin11Cal .w11-my-btn:not(.is-selected)");
  assert.ok((await app.eval("Array.from(document.querySelectorAll('#calWeekView .week-col-hdr, #calWeekView .week-col'), (n) => n.textContent).join(' ')")).includes("01/01"));
});

test("Escape empties the panel in Month when the order shown is not in the agenda", async () => {
  await openMonth();
  await app.click("#calAgendaTbody tr[data-oid]");
  const other = await app.eval("(() => { const own = document.querySelector('#calAgendaTbody tr.selected').cells[3].textContent; return Array.from(document.querySelectorAll('[data-cal-pr]')).find((n) => n.dataset.calPr !== own).dataset.calPr; })()");
  await app.click('[data-cal-pr="' + other + '"]');
  const shown = () => app.eval("[Boolean(document.getElementById('rpTabPanel')), document.querySelectorAll('#calAgendaTbody tr.selected').length]");
  assert.deepEqual(await shown(), [true, 0]);
  await app.key("Escape");
  assert.deepEqual(await shown(), [false, 0]);
});

test("a finish without a name is said in words on the cards of a week", async () => {
  await app.open({ rows: 400 });
  const { id, at } = await app.eval("import('/js/core/store.js').then(({ store }) => ({ id: store.rows.find((r) => r.status === 'ready').id, at: Date.parse(store.todayIso + 'T15:00:00+07:00') / 1000 }))");
  await app.control({ order: { id, post_process_names: ["Can mo", "#99"], expected_delivery_at: at } });
  await app.click('[data-tab="calendar"]');
  await app.click('[data-cal-mode="week"]');
  await app.until(() => app.eval("document.querySelectorAll('#calWeekView .week-item').length > 0"), "week");
  const badges = await app.eval("import('/js/core/store.js').then(({ t }) => { const all = Array.from(document.querySelectorAll('#calWeekView .k-card-finishes')).map((n) => Array.from(n.children).map((c) => c.textContent)); return { mine: all.find((f) => f[0] === 'Can mo'), word: t('Office_FinishUnnamed') }; })");
  assert.deepEqual(badges.mine, ["Can mo", badges.word]);
});

test("pressing the order a day shows by itself counts as opening it", async () => {
  await app.open({ rows: 400, actor: "coord-1" });
  await app.openBoard({ rows: 400 });
  const at = await app.eval("import('/js/core/store.js').then(async ({ store, call, API, dueIso }) => { const rows = (await call('GET', API.orders)).data.rows.filter((r) => dueIso(r)).sort((a, b) => a.due_sort - b.due_sort);"
    + " const firsts = new Map(); rows.forEach((r) => { if (!firsts.has(dueIso(r))) firsts.set(dueIso(r), r); });"
    + " const hit = Array.from(firsts).find(([d, r]) => d.slice(0, 7) === store.todayIso.slice(0, 7) && d !== store.todayIso && ['ready', 'sync'].includes(r.status) && !r.seenAt && r.performer_username === store.user.username); return hit && { iso: hit[0], id: hit[1].id }; })");
  assert.ok(at, "a day of this month starts with an unseen order");
  const seen = async () => (await app.control({})).writes.filter((w) => w.path.endsWith("/seen")).map((w) => w.path.split("/")[4]);
  await app.click('[data-tab="calendar"]');
  await app.click(day(at.iso));
  await app.until(async () => (await oids(".selected")).join() === String(at.id), "first order shown");
  assert.deepEqual(await seen(), []);
  await app.click('#calAgendaTbody [data-oid="' + at.id + '"]');
  await app.until(async () => (await seen()).join() === String(at.id), "seen");
});

test("a press on a day counts when the orders arrive before the button is let go", async () => {
  await app.open({ rows: 400 });
  await app.eval("(() => { const run = window.fetch; window.fetch = async (url, o) => { const res = await run(url, o); if (/api\\/orders$/.test(String(url))) await new Promise((r) => { window.letGo = r; }); return res; }; return true; })()");
  await app.click('[data-tab="calendar"]');
  await app.until(() => app.eval("Boolean(window.letGo)"), "orders asked for");
  const iso = (await days()).find((d) => d !== "2026-12-16");
  const at = await app.center(day(iso));
  await app.mouse("mouseMoved", at);
  await app.mouse("mousePressed", at);
  await app.eval("(window.letGo(), new Promise((r) => setTimeout(() => r(true), 100)))");
  await app.mouse("mouseReleased", at);
  await app.until(() => app.eval("document.querySelectorAll('#calDaysGrid [class*=heat-]').length > 0"), "orders drawn");
  assert.deepEqual(await daysOn(), [iso]);
});

test("orders deleted in the agenda leave the panel, also when another tab was opened before the answer", async () => {
  await openMonth({ actor: "mgr-1" });
  const all = (await app.orders()).rows;
  const ids = (await oids()).filter((id) => all.find((r) => String(r.id) === id).status !== "draft").slice(0, 2);
  await app.click('#calAgendaTbody [data-oid="' + ids[0] + '"]');
  await app.click('#calAgendaTbody [data-oid="' + ids[1] + '"]', { ctrl: true });
  await app.until(async () => /\b2\b/.test(await panel()), "panel of two");
  await app.eval("(() => { const run = window.fetch; window.fetch = async (url, o) => { if (/soft-delete$/.test(String(url))) await new Promise((r) => { window.release = r; }); return run(url, o); }; return true; })()");
  await app.click("#calBatchActions #ordBatchStateBtn");
  await app.click('#sharedPopover [data-batch="soft-delete"]');
  await app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement)"), "question");
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(() => app.eval("Boolean(window.release)"), "on its way");
  await app.click('[data-tab="archives"]');
  await app.eval("(window.release(), true)");
  await app.until(async () => (await app.orders()).rows.length === all.length - 2, "deleted");
  await app.click('[data-tab="orders"]');
  await app.until(async () => !/\b2\b/.test(await panel()), "panel lets go");
});

test("a calendar that finishes loading after it was left leaves the other tab's detail alone", async () => {
  await app.open({ rows: 200 });
  await app.eval("(() => { const run = window.fetch; window.fetch = async (url, o) => { const res = await run(url, o); if (/\\/local\\/api\\/orders(\\?|$)/.test(String(url))) await new Promise((r) => { window.release = r; }); return res; }; return true; })()");
  await app.click('[data-tab="calendar"]');
  await app.until(() => app.eval("Boolean(window.release)"), "loading");
  await app.click('[data-tab="orders"]');
  await app.key("Escape");
  await app.eval("(window.release(), new Promise((r) => setTimeout(() => r(true), 400)))");
  assert.ok(await app.eval("document.querySelectorAll('#calAgendaTbody tr[data-oid]').length > 0"));
  assert.equal(await app.eval("document.getElementById('rpTabPanel')"), null);
});

test("the week is named after the chosen day", async () => {
  await openMonth();
  await app.click('[data-cal-mode="week"]');
  await app.click("#calMonthBtn");
  await app.click("#pwWin11Cal .w11-my-btn:nth-child(7)");
  assert.match(await app.eval("document.getElementById('calMonthLabel').textContent"), /7\/2026$/); // its first day is a Wednesday
});

test("a printer name may hold a quote", async () => {
  await openMonth();
  const id = Number((await oids())[0]);
  await app.control({ order: { id, printer_name: 'Roland 64" A' }, event: "local.refresh", data: { scope: "orders", generation: 99 } });
  const chipThere = () => app.eval("Array.from(document.querySelectorAll('[data-cal-pr]')).some((n) => n.dataset.calPr.includes('\"'))");
  await app.until(chipThere, "printer with a quote");
  await app.eval("(Array.from(document.querySelectorAll('[data-cal-pr]')).find((n) => n.dataset.calPr.includes('\"')).focus(), true)");
  await app.key("Enter");
  assert.deepEqual(await oids(), [String(id)]);
  assert.ok((await chip()).includes('64"'));
  assert.ok((await app.eval("document.activeElement.dataset.calPr || ''")).includes('"')); // focus stays on the same printer
  assert.deepEqual(app.errors, []);
});

test("a click right after a drag over the days counts, also while the page is busy", async () => {
  await openMonth();
  const all = await days();
  const [from, to, next] = [await app.center(day(all[7])), await app.center(day(all[9])), await app.center(day(all[3]))];
  await app.mouse("mouseMoved", from);
  await app.mouse("mousePressed", from);
  await app.mouse("mouseMoved", to);
  assert.deepEqual(await daysOn(), all.slice(7, 10));
  // The page works for a while when the button goes up, so the next press is waiting before any timer runs.
  await app.eval("(window.addEventListener('mouseup', () => { for (const end = performance.now() + 400; performance.now() < end;); }, { once: true }), true)");
  await Promise.all([app.mouse("mouseReleased", to), app.mouse("mousePressed", next), app.mouse("mouseReleased", next)]);
  assert.deepEqual(await daysOn(), [all[3]]);
  // A day pressed by keyboard after a drag counts as well.
  await app.drag(from, to);
  await app.eval("(document.querySelector('" + day(all[4]) + "').focus(), true)");
  await app.key("Enter");
  assert.deepEqual(await daysOn(), [all[4]]);
});
