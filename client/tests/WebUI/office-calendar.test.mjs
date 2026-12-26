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
