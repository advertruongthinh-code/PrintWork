// States the user must not miss on the Office page: failed and partial loads, lost links, alerts, a new day, the end of the session.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { fileURLToPath } from "node:url";
import { openOffice } from "./office-page.mjs";

let app;
let drop = false; // the next request that Fetch.enable stops is lost, as when Windows has no socket for it; "all": every one until it is false again
before(async () => {
  app = await openOffice();
  app.page.on("Fetch.requestPaused", ({ requestId }) => {
    app.page.send(drop ? "Fetch.failRequest" : "Fetch.continueRequest", drop ? { requestId, errorReason: "ConnectionFailed" } : { requestId });
    if (drop !== "all") drop = false;
  });
});
after(async () => { if (app) await app.close(); });

const text = (sel) => app.eval("(() => { const n = document.querySelector(" + JSON.stringify(sel) + "); return n && n.offsetParent ? n.textContent : null; })()");
const notice = (key) => text('[data-notice="' + key + '"]');
const shows = (key) => app.until(() => notice(key), "notice " + key);
const gone = (key) => app.until(async () => (await notice(key)) === null, "no notice " + key);
const scope = async (id) => { await app.click("#ordersScopeBtn"); await app.click('#sharedPopover [data-scope="' + id + '"]'); };
const loadedScope = (id) => app.until(async () => (await app.eval("document.getElementById('ordersTableWrap').dataset.loadedScope")) === id, "scope " + id);
const count = () => app.eval("Number(document.getElementById('ordersFilterBox').dataset.resultCount)");
const filter = async (query, n) => {
  await app.click("#ordersSearch");
  await app.type(query);
  await app.key("Enter");
  await app.until(async () => (await count()) === n, query + " leaves " + n);
};
const exportOff = () => app.exportLocked();

// The button reloads the page: for a moment there is no documentElement.
for (const [name, path, lost, ready] of [
  ["office", "/office/office2000-coord-1/?rows=20", "*/js/views/shell.js", "document.documentElement && document.documentElement.dataset.pwBooted === '1'"],
  ["office", "/office/office2000-coord-1/?rows=20", "*/js/core/store.js", "document.documentElement && document.documentElement.dataset.pwBooted === '1'"],
  ["sign-in", "/ui/lan-ok/", "*/js/login.js", "document.getElementById('loginForm') && document.documentElement.classList.contains('pw-ready')"]
]) {
  test("the " + name + " page says so when " + lost + " is lost on the way, and its button loads it again", async () => {
    drop = true;
    await app.page.send("Fetch.enable", { patterns: [{ urlPattern: lost }] });
    try {
      await app.page.navigate(app.base + path);
      await app.until(() => text(".pw-empty-state[role=alert]"), "a word about the lost file");
      assert.equal(await app.eval("getComputedStyle(document.body).visibility"), "visible");
      await app.click(".pw-empty-state .btn");
      await app.until(() => app.eval("Boolean(" + ready + ")"), "the page after its reload");
    } finally { await app.page.send("Fetch.disable"); }
  });
}

for (const [name, path, ready] of [
  ["office", "/office/office2000-coord-1/?rows=20", "document.documentElement && document.documentElement.dataset.pwBooted === '1'"],
  ["sign-in", "/ui/lan-ok/", "document.getElementById('loginForm') && document.documentElement.classList.contains('pw-ready')"]
]) {
  test("the " + name + " page still says so when its texts are lost every time", async () => {
    drop = "all";
    await app.page.send("Fetch.enable", { patterns: [{ urlPattern: "*/local/i18n.js*" }] });
    try {
      await app.page.navigate(app.base + path);
      const said = await app.until(() => text(".pw-empty-state[role=alert]"), "a word about the lost file");
      assert.equal(said, "Ch\u01b0a m\u1edf \u0111\u01b0\u1ee3c m\u00e0n h\u00ecnh n\u00e0y. H\u00e3y n\u1ea1p l\u1ea1i trang.T\u1ea3i l\u1ea1i");
      drop = false;
      await app.click(".pw-empty-state .btn");
      await app.until(() => app.eval("Boolean(" + ready + ")"), "the page after its reload");
    } finally { drop = false; await app.page.send("Fetch.disable"); }
  });
}

test("the page says so when it cannot read who is signed in, its button loads it again, and app.state() names the lost request", async () => {
  drop = true;
  await app.page.send("Fetch.enable", { patterns: [{ urlPattern: "*/local/api/auth/me" }] });
  try {
    await app.page.navigate(app.base + "/office/office2000-coord-1/?rows=20");
    await shows("identity");
    const state = await app.state();
    assert.match(state, /"visible":true,"booted":false,"loadedScope":null,"notices":\["[^"]+/);
    assert.match(state, /"GET \/local\/api\/auth\/me: net::ERR_CONNECTION_FAILED"/);
    await app.click('[data-notice="identity"] .btn');
    await app.until(() => app.eval("Boolean(document.documentElement && document.documentElement.dataset.pwBooted === '1')"), "the page after its reload");
  } finally { drop = false; await app.page.send("Fetch.disable"); }
});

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
  await app.until(exportOff, "locked while it loads");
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

const push = (event, data) => app.control({ event, data });
const click = (key, nth) => app.click('[data-notice="' + key + '"] button:nth-of-type(' + nth + ')');
const inspector = () => text("#rpHeaderTitle");

test("urgent alerts wait in one line until opened or closed; the change of this page raises none", async () => {
  await app.open({ rows: 200 });
  const ready = (await app.orders()).rows.filter((r) => r.status === "ready");
  await push("order_urgent_alert", { order_id: ready[0].id, alert_kind: "offline_conflict", event_id: 5 });
  await push("order_urgent_alert", { order_id: ready[1].id, alert_kind: "order_cancelled", event_id: 6 });
  await app.until(async () => (await notice("alerts") || "").includes(ready[1].code), "newest alert");
  await click("alerts", 1);
  await app.until(async () => (await inspector() || "").includes(ready[1].code), "order opened");
  assert.ok((await notice("alerts")).includes(ready[0].code));
  await click("alerts", 2);
  await gone("alerts");
  // Cancel the open order here. The server tells every office about it, once per change; here only after the answer.
  await app.control({ faults: { silent: true } });
  await app.click("#rpFooter .btn-danger-ghost");
  await app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement)"), "confirm");
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(() => app.eval("import('/js/core/store.js').then((m) => m.store.rows.find((r) => r.id === " + ready[1].id + ").status === 'cancelled')"), "cancel answered");
  await push("order_urgent_alert", { order_id: ready[1].id, alert_kind: "order_cancelled", event_id: 7 });
  await push("order_urgent_alert", { order_id: ready[2].id, alert_kind: "printer_changed", event_id: 8 });
  assert.ok((await shows("alerts")).includes(ready[2].code));
  await click("alerts", 2);
  assert.equal(await notice("alerts"), null); // none waited behind it
});

test("a lost NAS shows until it is back; an optional update can be put off", async () => {
  await app.open({ rows: 60 });
  await push("local.nas_status", { ds923: "offline", ds918: "unknown" });
  assert.match(await shows("nas"), /DS923\+/);
  const offline = await notice("nas");
  await push("local.nas_status", { ds923: "offline", ds918: "unknown", error: "deployment_mismatch" });
  await app.until(async () => { const now = await notice("nas"); return now && now !== offline; }, "wrong server group named");
  assert.equal((await notice("nas")).includes("DS923+"), false);
  await push("local.nas_status", { ds923: "online", ds918: "unknown", error: null });
  await gone("nas");
  await push("server.hello", { latest_version: "0.7.9", min_supported_version: "0.7.0" });
  await push("server.hello", { latest_version: "0.9.2", min_supported_version: "0.7.0" });
  assert.match(await shows("update"), /0\.9\.2/);
  await click("update", 2);
  await gone("update");
  await push("local.update_status", { state: "optional_available", current_version: "0.8.0", latest_version: "0.9.3" });
  assert.match(await shows("update"), /0\.9\.3/);
  // Update now: without a manifest it says so and stays; with one the gate shows the progress.
  await app.control({ faults: { manifest: true } });
  await click("update", 1);
  await app.until(() => app.eval("document.getElementById('pwToast').classList.contains('show')"), "manifest error told");
  assert.equal(await text("#pwUpdateGate .upd-title"), null);
  assert.match(await notice("update"), /0\.9\.3/);
  await app.control({ faults: {} });
  await click("update", 1);
  await app.until(async () => /42%/.test(await text("#pwUpdateView")), "progress");
});

test("a required update covers the page, at the start and in the middle of work", async () => {
  await app.open({ rows: 60 });
  await app.control({ update: { state: "required", min_supported_version: "0.9.0", can_retry: true }, faults: { load: { status: 426, error_code: "client_upgrade_required", times: 1 } } });
  await scope("today");
  await app.until(() => text("#pwUpdateGate .upd-title"), "gate");
  assert.equal(await app.eval("document.querySelector('.app-shell').inert && document.getElementById('pwUpdateGate').contains(document.activeElement)"), true);
  await push("local.update_status", { state: "preparing", progress_percent: 42, can_exit: false });
  await app.until(async () => /42%/.test(await text("#pwUpdateView")), "progress");
  await app.page.navigate(app.base + "/office/office2000-coord-1/?theme=light&update=required");
  await app.until(() => text("#pwUpdateGate .upd-title"), "gate at the start");
  await push("local.update_status", { state: "preparing", progress_percent: 7, can_exit: false });
  await app.until(async () => /7%/.test(await text("#pwUpdateView")), "progress at the start");
});

test("today moves at midnight UTC+7, and when the window shows again after sleep", async () => {
  const { identifier } = await app.page.send("Page.addScriptToEvaluateOnNewDocument", {
    source: "{ const real = Date.now; window.qaShift = Date.parse('2026-12-16T23:59:54+07:00') - real(); Date.now = () => real() + window.qaShift; }"
  });
  try {
    await app.open({ rows: 200, clock: 1 });
    await scope("today");
    const asked = (day) => app.until(async () => (await app.control({})).loads.pop().endsWith("?from=" + day + "&through=" + day), "orders of " + day);
    await asked("2026-12-17");
    await app.eval("(window.qaShift += 2 * 86400000, document.dispatchEvent(new Event('visibilitychange')), true)");
    await asked("2026-12-19");
    await app.click('[data-tab="calendar"]');
    assert.equal(await app.until(() => app.eval("document.querySelector('.cal-day.today.selected') && document.querySelector('.cal-day.today.selected').dataset.iso"), "calendar day"), "2026-12-19");
  } finally {
    await app.page.send("Page.removeScriptToEvaluateOnNewDocument", { identifier });
  }
});

test("a refused session or a taken-over window empties the page even when the sign-in page does not come", async () => {
  for (const [status, error_code] of [[401, "session_expired"], [401, "session_revoked"], [409, "stale_window"]]) {
    await app.open({ rows: 60 });
    const row = (await app.orders()).rows[0];
    await app.click('#ordersTbody tr[data-row-idx="0"] td[data-col-key="customer"]');
    await app.until(async () => (await inspector() || "").includes(row.code), "detail");
    await app.control({ faults: { load: { status, error_code, times: 1 } }, signed_out: true, event: "local.refresh", data: { scope: "orders", generation: 77 } });
    const left = await app.until(() => text("body > .pw-empty-state"), error_code + " emptied");
    assert.equal(await app.eval("document.body.textContent"), left); // the note is all that is left
    assert.equal(left.includes(row.code), false);
    await app.click("body > .pw-empty-state .btn");
    await app.until(() => app.eval("document.readyState === 'complete' && Boolean(document.querySelector('input[type=password]'))"), error_code + " sign-in page");
  }
});

test("an alert that comes while the page still loads, or between two streams, is shown once", async () => {
  await app.page.navigate(app.base + "/office/office2000-coord-1/?theme=light&rows=60&catalogsDelay=1500");
  await app.until(async () => (await app.control({})).loads.some((l) => l.startsWith("/local/api/order-statistics")), "orders read");
  const [a, b] = (await app.orders()).rows;
  const named = (r) => app.until(async () => ((await notice("alerts")) || "").includes(r.code), "the alert of " + r.code); // the line comes first, the name of the order after it
  const alert = (r) => push("order_urgent_alert", { order_id: r.id, alert_kind: "printer_changed", event_id: r.id });
  await alert(a);
  assert.equal(await app.eval("document.documentElement.dataset.pwBooted || null"), null); // it came before the page listens
  await named(a);
  await click("alerts", 2);
  assert.equal(await notice("alerts"), null); // none waited behind it
  await app.control({ faults: { stream: 1 }, drop_streams: true });
  await shows("stream");
  await alert(b);
  await gone("stream");
  await named(b);
});

test("a broken event stream shows until it is back, also when the host refused it once", async () => {
  await app.open({ rows: 60 });
  await app.control({ faults: { stream: 1 }, drop_streams: true });
  await shows("stream");
  await gone("stream");
});

test("a batch delete event takes its orders out of the table and closes the open one", async () => {
  await app.open({ rows: 60 });
  await app.click('#ordersTbody tr[data-row-idx="0"] td[data-col-key="customer"]');
  await app.until(() => app.eval("Boolean(document.getElementById('rpTabPanel'))"), "detail");
  const ids = await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).slice(0, 2).map((tr) => Number(tr.dataset.id))");
  await push("order_deleted", { order_id: null, order_ids: ids, target_username: null });
  await app.until(async () => (await count()) === 58, "rows gone");
  assert.equal(await app.eval("Boolean(document.getElementById('rpTabPanel'))"), false);
});

test("an empty table cannot be exported", async () => {
  await app.open({ rows: 60 });
  assert.equal(await exportOff(), false);
  await filter("khong-co-lenh-nay", 0);
  assert.equal(await exportOff(), true);
});

test("the second half of a double click or a double Enter does not answer the next question", async () => {
  await app.open({ rows: 60 });
  const inDialog = (m) => app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement) && document.getElementById('pwConfirmMsg').textContent === '" + m + "'"), "question " + m);
  for (const answer of [() => app.dblclick("#pwConfirmCard .btn-primary"), async () => { await app.key("Enter"); await inDialog("hai"); await app.key("Enter"); }]) {
    await app.eval("(import('/js/core/confirm-modal.js').then((m) => ['mot', 'hai'].forEach((x) => m.requestConfirm({ message: x }))), true)");
    await inDialog("mot");
    await answer();
    await new Promise((r) => setTimeout(r, 200));
    await inDialog("hai");
    await app.key("Escape");
    await app.until(() => app.eval("document.getElementById('pwConfirmModal').classList.contains('hidden')"), "closed");
  }
});

test("an alert keeps the name of an order that was deleted and then offers no way to open it", async () => {
  await app.open({ rows: 60 });
  const { rows } = await app.orders();
  const [r, other] = rows.filter((x) => x.status === "ready");
  const buttons = () => app.eval("document.querySelectorAll('[data-notice=alerts] button').length");
  const gone = async (row, event, data) => { await app.control({ remove: row.id }); await push(event, data); await push("local.refresh", { scope: "orders", generation: 70 + row.id }); };
  // Deleted directly by another office: the alert comes with the deletion.
  await gone(r, "order_urgent_alert", { order_id: r.id, alert_kind: "order_cancelled", event_id: 21 });
  await app.until(async () => (await buttons()) === 1, "no way to open it");
  assert.ok((await notice("alerts")).includes(r.code + " \u2014 " + r.customer));
  await click("alerts", 1);
  await app.until(async () => (await notice("alerts")) === null, "closed");
  // Deleted while its alert waits; an order nobody here has loaded has no internal number in its line.
  await push("order_urgent_alert", { order_id: other.id, alert_kind: "file_replaced", event_id: 22 });
  await app.until(async () => (await buttons()) === 2, "still there");
  await gone(other, "orders_changed", { order_id: other.id });
  await app.until(async () => (await buttons()) === 1, "gone meanwhile");
  assert.ok((await notice("alerts")).includes(other.code));
  await push("order_urgent_alert", { order_id: 999999, alert_kind: "order_cancelled", event_id: 23 });
  await app.until(async () => (await notice("alerts")).includes(await app.eval("import('/js/core/store.js').then((m) => m.t('Office_AlertMore', 1))")), "newest first");
  assert.equal((await notice("alerts")).includes("999999"), false);
});

test("a second question waits for the answer to the first", async () => {
  await app.open({ rows: 60 });
  await app.eval("(window.qaAnswers = [], import('/js/core/confirm-modal.js').then((m) => ['mot', 'hai'].forEach((x) => m.requestConfirm({ message: x }).then((a) => window.qaAnswers.push([x, Boolean(a)])))), true)");
  const asks = (m) => app.until(async () => (await text("#pwConfirmMsg")) === m, "question " + m);
  await asks("mot");
  await app.click("#pwConfirmCard .btn-primary");
  await asks("hai");
  await app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement)"), "focus in the dialog");
  await app.key("Escape");
  await app.until(() => app.eval("window.qaAnswers.length === 2"), "both answered");
  assert.deepEqual(await app.eval("window.qaAnswers"), [["mot", true], ["hai", false]]);
});

test("the host can make the Office and the sign-in page load again", async () => {
  await app.open({ rows: 60 });
  const reloaded = async (label) => {
    await app.eval("(window.qaOld = true, true)");
    await push("local.window", { state: "open" });
    await push("local.window", { state: "reload" });
    await app.until(() => app.eval("!window.qaOld && document.readyState === 'complete'"), label);
  };
  await reloaded("office page");
  await app.page.navigate(app.base + "/ui/lan-ok/");
  await reloaded("sign-in page");
});

test("an urgent alert stays in sight above every other line on a small window", async () => {
  await app.page.send("Emulation.setDeviceMetricsOverride", { width: 1008, height: 601, deviceScaleFactor: 1, mobile: false });
  try {
    await app.open({ rows: 60 });
    const waiting = Array.from({ length: 12 }, (_, i) => ({ batch_op_id: "op-" + i, status: "pending", created_at_ms: Date.parse("2026-12-16T09:00:00+07:00"), source_order_ids: [i + 1], last_error: "server_unreachable", retry_count: 1 }));
    await app.control({ duplicates: waiting.concat(["a", "b", "c", "d"].map((x, i) => Object.assign({}, waiting[0], { batch_op_id: "op-" + x, status: "uncertain", source_order_ids: [20 + i] }))), event: "duplicates", data: { succeeded: [], failed: [], last_error: "server_unreachable" } });
    await app.until(() => app.eval("document.querySelectorAll('[data-notice^=dup-]').length === 5"), "one line for all waiting batches, one per uncertain batch");
    assert.match(await notice("dup-pending"), /12/);
    await push("local.nas_status", { ds923: "offline", ds918: "unknown" });
    await push("order_urgent_alert", { order_id: 5, alert_kind: "offline_conflict", event_id: 5 });
    await shows("alerts");
    assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('#pwNotices [data-notice]')).slice(0, 2).map((n) => n.dataset.notice)"), ["alerts", "nas"]);
    assert.equal(await app.eval("(() => { const n = document.querySelector('[data-notice=alerts]'); const r = n.getBoundingClientRect(); return [r.top + 2, r.bottom - 2].every((y) => n.contains(document.elementFromPoint(r.left + 20, y))); })()"), true);
  } finally {
    await app.page.send("Emulation.clearDeviceMetricsOverride");
  }
});

test("a colleague's alert is shown for an order this page was refused to change", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  const ready = (await app.orders()).rows.filter((r) => r.status === "ready");
  await filter("trang_thai:ready", ready.length);
  await app.eval("(document.getElementById('ordersTableWrap').focus(), true)");
  await app.key("ArrowDown");
  await app.key("a", { ctrl: true });
  await app.control({ order: { id: ready[1].id, note: "changed elsewhere" } });
  await app.click("#ordBatchStateBtn");
  await app.click('#sharedPopover [data-batch="cancel"]');
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(() => app.eval("document.querySelectorAll('#sharedPopover [data-batch-result=failed]').length === 1"), "one refused");
  assert.equal(await notice("alerts"), null); // the cancels of this page raise none
  await push("order_urgent_alert", { order_id: ready[1].id, alert_kind: "order_cancelled", event_id: 9 });
  assert.ok((await shows("alerts")).includes(ready[1].code));

  // The event overtakes the refusal of a single cancel.
  await app.open({ rows: 60, actor: "mgr-1" });
  await filter("ma_lenh:" + ready[2].code, 1);
  await app.click('#ordersTbody tr[data-id="' + ready[2].id + '"] td[data-col-key="customer"]');
  await app.click("#rpFooter .btn-danger-ghost");
  await app.control({ faults: { save: { status: 409, error_code: "revision_conflict", times: 1, delay_ms: 600 } } });
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(async () => (await app.control({})).writes.some((w) => w.path.endsWith("/cancel")), "cancel sent");
  await push("order_urgent_alert", { order_id: ready[2].id, alert_kind: "order_cancelled", event_id: 10 });
  assert.ok((await shows("alerts")).includes(ready[2].code));
});

test("a file dropped on the page is ignored: neither the Office nor the sign-in page gives way to it", async () => {
  const file = fileURLToPath(import.meta.url);
  const drop = async () => {
    await app.eval("(window.qaHere = true, window.qaOver = 0, window.addEventListener('dragover', () => { window.qaOver++; }), window.addEventListener('drop', (e) => { window.qaDrop = e.defaultPrevented; }), true)");
    const data = { items: [], files: [file], dragOperationsMask: 1 };
    const send = (type) => app.page.send("Input.dispatchDragEvent", { type, x: 600, y: 300, data });
    await send("dragEnter");
    // As a real drag does: Chrome turns a drop into a leave until the page has answered a dragover.
    await app.until(async () => { await send("dragOver"); return app.eval("window.qaOver > 1"); }, "the drag is over the page");
    await send("drop");
    await app.until(() => app.eval("window.qaDrop !== undefined"), "the drop reached the page");
    assert.deepEqual(await app.eval("[window.qaHere === true, window.qaDrop, location.protocol]"), [true, true, "http:"]);
  };
  await app.open({ rows: 60 });
  await drop();
  await app.page.navigate(app.base + "/ui/lan-ok/");
  await app.until(() => app.eval("document.readyState === 'complete'"), "sign-in page");
  await drop();
});

test("missing catalogs are told once with a retry, and no number stands in for a name", async () => {
  await app.open({ rows: 60, catalogsDown: 1 });
  await shows("catalogs");
  await app.click('#ordersTbody tr[data-row-idx="0"] td[data-col-key="customer"]');
  await app.until(() => app.eval("Boolean(document.getElementById('rpTabPanel'))"), "detail");
  assert.doesNotMatch(await text("#rpTabPanel"), /#\d/);
  assert.equal(await app.eval("document.querySelectorAll('[data-notice=catalogs]').length"), 1);
  await click("catalogs", 1);
  await app.until(() => app.eval("document.getElementById('pwToast').classList.contains('show')"), "still down");
  assert.ok(await notice("catalogs"));
  await app.control({ catalogs_down: false });
  await click("catalogs", 1);
  await gone("catalogs");
  await app.until(() => app.eval("document.querySelector('#ordersTbody tr[data-row-idx=\"0\"] td[data-col-key=\"printer\"]').textContent !== ''"), "names back in the table");
  await app.until(() => app.eval("/Taimes|Mimaki|Roland|HP/.test(document.getElementById('rpTabPanel').textContent)"), "names back in the detail");
});

test("when the settings cannot be read, the page keeps the theme the host sent", async () => {
  await app.page.send("Emulation.setEmulatedMedia", { features: [{ name: "prefers-color-scheme", value: "light" }] });
  await app.open({ theme: "dark", settingsDown: "1" });
  assert.equal(await app.eval("document.documentElement.dataset.theme"), "dark");
  await app.page.send("Emulation.setEmulatedMedia", { features: [] });
});
