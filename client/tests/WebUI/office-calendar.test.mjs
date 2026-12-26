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
