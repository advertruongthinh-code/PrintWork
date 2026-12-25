// States the user must not miss on the Office page: failed and partial loads, lost links, alerts, a new day, the end of the session.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

const text = (sel) => app.eval("(() => { const n = document.querySelector(" + JSON.stringify(sel) + "); return n && n.offsetParent ? n.textContent : null; })()");
const notice = (key) => text('[data-notice="' + key + '"]');
const shows = (key) => app.until(() => notice(key), "notice " + key);
const gone = (key) => app.until(async () => (await notice(key)) === null, "no notice " + key);
const scope = async (id) => { await app.click("#ordersScopeBtn"); await app.click('#sharedPopover [data-scope="' + id + '"]'); };
const loadedScope = (id) => app.until(async () => (await app.eval("document.getElementById('ordersTableWrap').dataset.loadedScope")) === id, "scope " + id);
const count = () => app.eval("Number(document.getElementById('ordersFilterBox').dataset.resultCount)");
const exportOff = () => app.eval("document.getElementById('exportOrdersBtn').disabled");

test("a failed period change keeps the old label over the old rows, locks the export and can be retried", async () => {
  await app.open({ rows: 200 });
  const label = await text("#ordersScopeLabel");
  await app.control({ faults: { load: { status: 503, error_code: "server_unavailable", times: 1 } } });
  await scope("current_month");
  await shows("orders-load");
  assert.equal(await text("#ordersScopeLabel"), label);
  assert.equal(await count(), 200);
  assert.equal(await exportOff(), true);
  await app.click('[data-notice="orders-load"] button');
  await loadedScope("current_month");
  assert.notEqual(await text("#ordersScopeLabel"), label);
  assert.ok((await count()) < 200);
  assert.equal(await exportOff(), false);
  assert.equal(await notice("orders-load"), null);
});

test("while another period loads, the rows of the old one cannot be exported", async () => {
  await app.open({ rows: 200 });
  await app.control({ faults: { load: { delay_ms: 600 } } });
  await scope("current_month");
  assert.equal(await exportOff(), true);
  await loadedScope("current_month");
  assert.equal(await exportOff(), false);
});

test("stale_view is read again once, then reported", async () => {
  await app.open({ rows: 200 });
  const before = (await app.control({ faults: { load: { status: 409, error_code: "stale_view", times: 1 } } })).loads.length;
  await scope("current_month");
  await loadedScope("current_month");
  assert.equal((await app.control({ faults: { load: { status: 409, error_code: "stale_view", times: 9 } } })).loads.length, before + 2);
  await scope("current_quarter");
  await shows("orders-load");
  assert.equal((await app.control({ faults: {} })).loads.length, before + 4);
});

test("a set cut off at 2,000 orders or out of step says so above the table and the calendar", async () => {
  await app.open({ rows: 2001 });
  await shows("orders-partial");
  const cut = await notice("orders-partial");
  assert.equal(await notice("calendar-partial"), null);
  await app.click('[data-tab="calendar"]');
  await shows("calendar-partial");
  assert.equal(await notice("orders-partial"), null); // one bar: only the line of the open tab
  assert.ok(await text("#calIncomplete"));
  await app.open({ rows: 200 });
  assert.equal(await notice("orders-partial"), null);
  await app.control({ faults: { unsynced: true }, event: "local.refresh", data: { scope: "orders", generation: 50 } });
  await shows("orders-partial");
  assert.notEqual(await notice("orders-partial"), cut);
  await app.click('[data-tab="calendar"]');
  await shows("calendar-partial");
  await app.control({ faults: {} });
  await app.click('[data-notice="calendar-partial"] button');
  await gone("calendar-partial");
  assert.equal(await text("#calIncomplete"), null);
  await app.click('[data-tab="orders"]');
  await app.click('[data-notice="orders-partial"] button');
  await gone("orders-partial");
});
