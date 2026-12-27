// The operator's board on the QA harness: real pointer and key events, the offline queue, conflicts and alerts (spec item 15).
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";
import { lowContrast } from "./low-contrast.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

const text = (sel) => app.eval("(() => { const n = document.querySelector(" + JSON.stringify(sel) + "); return n && n.offsetParent ? n.textContent : null; })()");
const notice = (key) => text('[data-notice="' + key + '"]');
const shows = (key) => app.until(() => notice(key), "notice " + key);
const gone = (key) => app.until(async () => (await notice(key)) === null, "no notice " + key);
const cards = (lane) => app.eval("Array.from(document.querySelectorAll('[data-col=\"" + lane + "\"] .k-card')).map((n) => Number(n.dataset.oid))");
const card = (id) => '.k-card[data-oid="' + id + '"]';
const act = (id, name) => '[data-act="' + name + '"][data-id="' + id + '"]';
const tap = async (sel, mods) => { await app.eval("(document.querySelector(" + JSON.stringify(sel) + ").scrollIntoView({ block: 'center' }), new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(() => r(true)))))"); await app.click(sel, mods); };
const writes = async (end) => (await app.control({})).writes.filter((w) => w.path.endsWith(end));
const board = async (lane) => (await app.board()).rows.filter((r) => r.status === lane);
const tr = (key, ...args) => app.eval("import('/js/core/store.js').then((m) => m.t(..." + JSON.stringify([key, ...args]) + "))");
const nameOf = (r) => r.code + " \u2014 " + r.customer;
const question = () => app.until(() => app.eval("(() => { const n = document.getElementById('pwConfirmModal'); return n.contains(document.activeElement) && n.textContent; })()"), "question");
const toast = () => app.eval("document.getElementById('toastMsg').textContent");
const inLane = (id, lane) => app.until(async () => (await cards(lane)).includes(id), id + " in " + lane);
const confirmed = async () => {
  await app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement)"), "question");
  await app.click("#pwConfirmCard .confirm-btns .btn:last-child");
};
// Presses a card at its header and lets go over the middle of a column.
async function dragTo(id, lane) {
  const from = await app.center(card(id) + " .k-card-lead");
  await app.drag(from, await app.center('[data-col="' + lane + '"]'));
}
const wide = () => app.key(".", { ctrl: true }); // without the panel all four columns fit
// Every day of the month on screen, one after the other: the grid is drawn again after each click.
const eachDay = (ctrl) => app.eval("(() => { const n = document.querySelectorAll('.cal-day[data-iso]').length; for (let i = 0; i < n; i++) document.querySelectorAll('.cal-day[data-iso]')[i].dispatchEvent(new MouseEvent('click', { bubbles: true, ctrlKey: " + ctrl + " && i > 0 })); return true; })()");
const outcome = () => app.until(() => app.eval("(() => { const l = Array.from(document.querySelectorAll('[data-batch-result]')); return l.length ? l.map((n) => [n.dataset.batchResult, n.textContent]) : null; })()"), "result per order");

test("four columns with their orders; operators have the workshop screens only", async () => {
  await app.openBoard({ rows: 60 });
  for (const lane of ["sync", "ready", "done", "cancelled"]) {
    const want = (await board(lane)).map((r) => r.id).sort();
    assert.ok(want.length);
    assert.deepEqual((await cards(lane)).sort(), want, lane);
    assert.equal(await text('[data-col="' + lane + '"] .col-count'), String(want.length));
  }
  assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('#mainNav button')).map((b) => b.dataset.tab)"), ["calendar", "kanban"]);
  const loads = (await app.control({})).loads;
  assert.ok(!loads.some((l) => /order-statistics|dropzone/.test(l)));
  await app.key("d", { ctrl: true }); // the tray is not theirs
  assert.equal(await app.eval("document.getElementById('dropzoneDrawer').offsetParent"), null);
  assert.deepEqual(app.errors, []);
});

test("the board tells missing catalogs with a retry, and an operator can sign out", async () => {
  await app.openBoard({ rows: 60, catalogsDown: 1 });
  await shows("catalogs");
  await app.control({ catalogs_down: false });
  await app.click('[data-notice="catalogs"] button');
  await gone("catalogs");
  await app.click("#roleBtn");
  await app.eval("(Array.from(document.querySelectorAll('#sharedPopover .gh-menu-item')).pop().click(), true)");
  await app.until(() => app.eval("document.readyState === 'complete' && !document.getElementById('mainPane')"), "sign-in page");
  assert.deepEqual(app.errors, []);
});

test("grouping, sorting, folding and pins are applied and come back with the account", async () => {
  await app.openBoard({ rows: 60 });
  await wide();
  const rows = await board("ready");
  const byArea = (dir) => rows.slice().sort((a, b) => (a.area_sort - b.area_sort) * dir || a.id - b.id).map((r) => r.id);
  await app.click("#kanbanSortBtn");
  await app.eval("(document.querySelectorAll('#sharedPopover .pop-item')[2].click(), true)");
  assert.deepEqual(await cards("ready"), byArea(-1));
  await app.click("#kanbanSortDirBtn");
  assert.deepEqual(await cards("ready"), byArea(1));
  const last = byArea(1).pop();
  await tap(act(last, "pin"));
  assert.equal((await cards("ready"))[0], last);
  await app.click("#kanbanGroupBtn");
  await app.eval("(document.querySelectorAll('#sharedPopover .pop-item')[1].click(), true)");
  const names = new Set(rows.map((r) => r.printer));
  assert.equal(await app.eval("document.querySelectorAll('[data-col=\"ready\"] .kanban-group').length"), names.size);
  await app.click('[data-col="ready"] .kanban-group-hdr');
  assert.equal(await app.eval("document.querySelector('[data-col=\"ready\"] .kanban-group .kanban-group-body').childElementCount"), 0);
  await app.click('[data-fold="cancelled"]');
  await new Promise((r) => setTimeout(r, 300)); // debounce
  await app.openBoard({ rows: 60, keepLayout: true });
  assert.equal(await app.eval("document.querySelector('[data-col=\"cancelled\"]').classList.contains('collapsed') && document.querySelector('[data-col=\"ready\"] .kanban-group').classList.contains('collapsed')"), true);
  const saved = (await app.eval("fetch('/local/api/ui-layout', { headers: { 'X-PrintWork-Local-Token': 'qa-csrf' } }).then((r) => r.json())")).kanban;
  assert.deepEqual([saved.group_by, saved.sort_by, saved.sort_direction, saved.pinned_order_ids], ["printer", "area_m2", "asc", [last]]);
  // Three columns can fold, the last one stays.
  await app.click('[data-col="sync"] .kanban-col-head [data-fold]');
  await app.click('[data-col="done"] .kanban-col-head [data-fold]');
  assert.equal(await app.eval("document.querySelector('[data-col=\"ready\"] .kanban-col-head [data-fold]').disabled"), true);
  await app.click('[data-col="cancelled"] .kanban-col-slim');
  assert.equal(await app.eval("document.querySelector('[data-col=\"cancelled\"]').classList.contains('collapsed')"), false);
});

test("only the header drags, and only from Ready to Done", async () => {
  await app.openBoard({ rows: 60 });
  await wide();
  const [a, b] = await cards("ready");
  await app.drag(await app.center(card(a) + " .k-card-material"), await app.center('[data-col="done"]'));
  assert.equal((await writes("/complete")).length, 0);
  assert.equal(await app.eval("document.getElementById('pwConfirmModal').classList.contains('hidden')"), true);
  await dragTo(a, "cancelled");
  assert.ok(await toast());
  await dragTo((await cards("sync"))[0], "done"); // a card without its file does not move
  assert.equal((await writes("/complete")).length, 0);
  // Escape in the middle of a drag leaves everything as it was.
  const from = await app.center(card(b) + " .k-card-due-text");
  await app.mouse("mouseMoved", from);
  await app.mouse("mousePressed", from);
  await app.mouse("mouseMoved", await app.center('[data-col="done"]'));
  assert.equal(await app.eval("document.querySelector('[data-col=\"done\"]').classList.contains('drop-valid') && Boolean(document.querySelector('.dnd-col-ghost'))"), true);
  await app.key("Escape");
  await app.mouse("mouseReleased", from);
  assert.equal(await app.eval("document.querySelector('.dnd-col-ghost, .drop-valid')"), null);
  await dragTo(b, "done");
  await confirmed();
  await inLane(b, "done");
  assert.deepEqual((await writes("/complete")).map((w) => w.path), ["/local/api/orders/" + b + "/complete"]);
  assert.equal((await writes("/seen")).length, 0); // moving a card is not opening it
});

test("completing without a drag: the card's button, the keyboard and the batch bar", async () => {
  await app.openBoard({ rows: 120 });
  const ids = await cards("ready");
  await tap(act(ids[0], "done"));
  await confirmed();
  await inLane(ids[0], "done");
  // Arrows walk the column, Space collects cards, the bar completes them.
  await app.eval("document.querySelector('" + card(ids[1]) + "').focus()");
  await app.key(" ");
  await app.key("ArrowDown", { shift: true });
  await app.until(async () => /2/.test(await text("#kanbanBatchActions .orders-batch-count") || ""), "two picked");
  assert.equal(await app.eval("document.querySelector('" + act(ids[1], "done") + "').disabled"), true); // the bar has the button now
  await app.click("#kanbanBulkDoneBtn");
  await confirmed();
  await inLane(ids[2], "done");
  const sent = (await writes("/batch/complete"))[0].body.items;
  assert.deepEqual(sent.map((i) => i.id), [ids[1], ids[2]]);
  assert.ok(sent.every((i) => Number.isInteger(i.expected_revision)));
  // One card per column takes Tab, with its buttons.
  assert.equal(await app.eval("document.querySelectorAll('[data-col=\"ready\"] .k-card[tabindex=\"0\"]').length"), 1);
  await app.eval("document.querySelector('" + card(ids[3]) + "').focus()");
  const stops = [];
  for (let i = 0; i < 4; i++) { await app.key("Tab"); stops.push(await app.eval("document.activeElement.dataset.id + document.activeElement.dataset.act")); }
  assert.deepEqual(stops, ["pin", "mode", "file", "done"].map((a) => ids[3] + a));
  await app.key("Enter");
  await app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement)"), "question by keyboard");
  await app.key("Escape");
  await app.until(() => app.eval("document.activeElement.dataset.act === 'done'"), "focus back on the button");
});

test("a picked batch shrinks with what the operator clicks, folds away or leaves, and drags as a whole", async () => {
  await app.openBoard({ rows: 120 });
  await wide();
  const lane = (key) => app.eval("Math.round(document.querySelector('[data-col=\"" + key + "\"]').getBoundingClientRect().width)");
  assert.ok((await lane("ready")) >= 240);
  await app.click('[data-fold="cancelled"]');
  assert.equal(await lane("cancelled"), 38);
  const picked = () => app.eval("Array.from(document.querySelectorAll('.k-card.selected')).map((n) => Number(n.dataset.oid))");
  const pickTwo = async (a, b) => { await tap(card(a) + " .k-card-material"); await tap(card(b) + " .k-card-material", { ctrl: true }); assert.deepEqual((await picked()).sort(), [a, b].sort()); };
  const [a, b] = await cards("ready");
  await pickTwo(a, b);
  await tap(card(b) + " .k-card-material");
  assert.deepEqual(await picked(), [b]);
  await pickTwo(a, b);
  const other = (await cards("done"))[0];
  await tap(card(other) + " .k-card-material");
  assert.deepEqual(await picked(), [other]);
  assert.equal(await text("#kanbanBatchActions .orders-batch-count"), null);
  // Folding the group of one card leaves the other.
  await app.click("#kanbanGroupBtn");
  await app.eval("(document.querySelectorAll('#sharedPopover .pop-item')[1].click(), true)");
  const [first, second] = await app.eval("Array.from(document.querySelectorAll('[data-col=\"ready\"] .kanban-group')).slice(0, 2).map((g) => Number(g.querySelector('.k-card').dataset.oid))");
  await pickTwo(first, second);
  await tap('[data-col="ready"] .kanban-group-hdr');
  assert.deepEqual(await picked(), [second]);
  await tap('[data-col="ready"] .kanban-group-hdr');
  assert.deepEqual(await picked(), [second]); // unfolding does not pick it again
  // Pressing the header of a picked card takes the whole batch along.
  await pickTwo(first, second);
  await dragTo(second, "done");
  await confirmed();
  await inLane(first, "done");
  assert.deepEqual((await writes("/batch/complete"))[0].body.items.map((i) => i.id).sort(), [first, second].sort());
});

test("completing one order while another is opened leaves the panel on the one opened last", async () => {
  await app.openBoard({ rows: 60 });
  const [a, b] = await cards("ready");
  const code = (await app.board()).rows.find((r) => r.id === b).code;
  await app.control({ faults: { save: { delay_ms: 500 } } });
  await tap(act(a, "done"));
  await confirmed();
  await tap(card(b) + " .k-card-material");
  await inLane(a, "done");
  await new Promise((r) => setTimeout(r, 200)); // a late refresh of the panel
  assert.ok((await text("#rpHeaderTitle")).includes(code));
  assert.equal(await app.eval("document.querySelector('.k-card.selected').dataset.oid"), String(b));
});

test("pinned cards change places by drag and with Alt and the arrows", async () => {
  await app.openBoard({ rows: 120 });
  const ids = await cards("ready");
  for (const id of ids.slice(0, 3)) await tap(act(id, "pin"));
  const at = async (id) => (await cards("ready")).indexOf(id);
  const target = await app.center(card(ids[1]));
  await app.drag(await app.center(card(ids[0]) + " .k-card-due-text"), { x: target.x, y: target.bottom - 6 });
  assert.deepEqual((await cards("ready")).slice(0, 3), [ids[1], ids[0], ids[2]]);
  await app.eval("document.querySelector('" + card(ids[2]) + "').focus()");
  await app.key("ArrowUp", { alt: true });
  assert.equal(await at(ids[2]), 1);
  assert.equal(await app.eval("document.activeElement.dataset.oid"), String(ids[2]));
});

test("opening a card marks it seen; pointing, picking a day, a hidden panel and alerts do not", async () => {
  await app.openBoard({ rows: 400 });
  const unseen = (await board("ready")).filter((r) => !r.seenAt).map((r) => r.id);
  const seen = async () => (await writes("/seen")).map((w) => Number(w.path.split("/")[4]));
  await app.mouse("mouseMoved", await app.center(card(unseen[0])));
  await app.control({ urgent: [unseen[0]], event: "order_urgent_alert", data: { order_id: unseen[0], alert_kind: "file_replaced", event_id: 9 } });
  await shows("alerts");
  await app.click('[data-tab="calendar"]');
  await app.until(() => app.eval("Boolean(document.querySelector('.cal-day.today'))"), "calendar");
  await eachDay(false); // the panel follows the day
  await app.click('.cal-day[class*="heat-"]'); // the last one may have no orders
  await app.until(() => app.eval("Boolean(document.getElementById('rpTabPanel'))"), "detail of a day");
  await app.click('[data-tab="kanban"]');
  assert.deepEqual(await seen(), []);
  await app.key(".", { ctrl: true }); // panel away
  await tap(card(unseen[1]) + " .k-card-material");
  await new Promise((r) => setTimeout(r, 200));
  assert.deepEqual(await seen(), []);
  await app.key(".", { ctrl: true });
  await app.until(async () => (await seen()).length === 1, "seen once the panel shows");
  assert.deepEqual(await seen(), [unseen[1]]);
  assert.deepEqual((await writes("/seen"))[0].body, { expected_file_version: (await app.board()).rows.find((r) => r.id === unseen[1]).file_version });
  await tap(card(unseen[0]) + " .k-card-material");
  await app.until(async () => (await seen()).includes(unseen[0]), "seen");
  await gone("alerts"); // opened, so nothing is left to say
});

test("a workshop PC marks an order it has not shown yet, also when another one has, and never twice", async () => {
  await app.openBoard({ rows: 400 });
  const [here, other] = await board("ready");
  const mine = (seen_at) => ({ delivery_id: "d", delivery_seq: 1, file_version: 1, state: seen_at ? "seen" : "received", sent_at: 1, received_at: 1, seen_at, seen_queued_offline: false });
  await app.control({ order: { id: here.id, seen_at: null, my_delivery: mine(5) } });
  await app.control({ order: { id: other.id, seen_at: 5, my_delivery: mine(null) }, workshop: true });
  await tap(card(here.id) + " .k-card-material");
  await app.until(() => app.eval("document.getElementById('rpHeaderTitle').textContent.includes(" + JSON.stringify(here.code) + ")"), "first detail");
  await tap(card(other.id) + " .k-card-material");
  await app.until(async () => (await writes("/seen")).length > 0, "seen");
  assert.deepEqual((await writes("/seen")).map((w) => Number(w.path.split("/")[4])), [other.id]);
});

test("a mark names the delivery on screen: a newer one is read first and marked when the card is opened again", async () => {
  await app.openBoard({ rows: 400 });
  const { id } = (await board("ready"))[0];
  const wave = (delivery_id) => ({ delivery_id, delivery_seq: 1, file_version: 1, state: "received", sent_at: 1, received_at: 1, seen_at: null, seen_queued_offline: false });
  const marked = async () => (await writes("/seen")).map((w) => w.body.delivery_id);
  await app.key(".", { ctrl: true }); // panel away: the detail is read but not opened yet
  await app.control({ order: { id, my_delivery: wave("d1") } });
  await tap(card(id) + " .k-card-material");
  await app.until(async () => (await app.eval("document.getElementById('rpHeaderTitle').textContent")).length > 0, "detail");
  await app.control({ order: { id, my_delivery: wave("d2"), note: "second delivery" } }); // no event reaches this page
  await app.key(".", { ctrl: true });
  await app.until(async () => (await marked()).length === 1, "first mark");
  assert.deepEqual(await marked(), ["d1"]);
  await app.until(async () => /second delivery/.test(await app.eval("Array.from(document.querySelectorAll('#rpContent textarea, #rpContent input')).map((n) => n.value).join('|') + document.getElementById('rpContent').textContent")), "the newer detail");
  await tap(card(id) + " .k-card-material");
  await app.until(async () => (await marked()).length === 2, "second mark");
  assert.deepEqual(await marked(), ["d1", "d2"]);
});

test("a newer delivery that could not be read at once is asked for again by the next press on the same card", async () => {
  await app.openBoard({ rows: 400 });
  const r = (await board("ready"))[0];
  const wave = (delivery_id) => ({ delivery_id, delivery_seq: 1, file_version: 1, state: "received", sent_at: 1, received_at: 1, seen_at: null, seen_queued_offline: false });
  const marked = async () => (await writes("/seen")).map((w) => w.body.delivery_id);
  await app.key(".", { ctrl: true });
  await app.control({ order: { id: r.id, my_delivery: wave("d1") } });
  await openCard(r.id, r.code);
  await app.control({ order: { id: r.id, my_delivery: wave("d2") }, faults: { [r.id]: { status: 503, error_code: "server_unavailable" } } });
  await app.key(".", { ctrl: true });
  await app.until(async () => (await marked()).length === 1, "first mark");
  await new Promise((done) => setTimeout(done, 200)); // the re-read has failed
  await app.control({ faults: {} });
  await tap(card(r.id) + " .k-card-material");
  await app.until(async () => (await marked()).length === 2, "asked again");
  assert.deepEqual(await marked(), ["d1", "d1"]);
});

test("opening a finished order tells Core only while its alert is up", async () => {
  await app.openBoard({ rows: 60 });
  const [raised, quiet] = (await board("done")).map((r) => r.id);
  await app.control({ urgent: [raised], event: "order_urgent_alert", data: { order_id: raised, alert_kind: "file_replaced", event_id: 11 }, workshop: true });
  await app.until(() => app.eval("Boolean(document.querySelector('" + card(raised) + ".is-urgent'))"), "urgent card");
  await tap(card(quiet) + " .k-card-material");
  await tap(card(raised) + " .k-card-material");
  await app.until(async () => (await writes("/seen")).length > 0, "opened");
  assert.deepEqual((await writes("/seen")).map((w) => Number(w.path.split("/")[4])), [raised]);
});

test("opening a card says that its names are missing while the catalogs cannot be read", async () => {
  await app.openBoard({ rows: 60 });
  await app.control({ catalogs_down: true });
  assert.equal(await notice("catalogs"), null);
  await tap(card((await cards("ready"))[0]) + " .k-card-material");
  await shows("catalogs");
});

test("the panel is read-only for operators and does not repeat the buttons of the card", async () => {
  await app.openBoard({ rows: 60 });
  const id = (await cards("ready"))[0];
  await tap(card(id) + " .k-card-material");
  await app.until(() => app.eval("Boolean(document.getElementById('rpTabPanel'))"), "detail");
  assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('#rpContent input:not([readonly]), #rpContent textarea, #rpContent .prop-val-btn, #rpContent .pp-chip:not(.ro), #rpReplaceFileBtn, #rpSaveBtn, #rpOpenFileBtn, #rpFooter .btn')).map((n) => n.id || n.className)"), []);
  assert.ok((await app.eval("document.getElementById('rpPathInput').value")).startsWith("\\\\192.168.1.10\\SanXuat\\"));
  assert.match(await text(".rp-sync-row"), /DS918\+: \u0110\u00e3 \u0111\u1ed3ng b\u1ed9/);
  await app.click('[data-tab="calendar"]'); // no cards there: the panel has them
  await app.until(() => app.eval("Boolean(document.getElementById('rpOpenFileBtn')) && document.querySelectorAll('#rpFooter .btn').length === 1"), "buttons in the panel");
  assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('#rpFooter [data-act]')).map((b) => b.dataset.act)"), ["complete"]); // deleting is for the office
  await app.click("#rpFooter .btn");
  await confirmed();
  await app.until(async () => (await writes("/complete")).length === 1, "completed from the panel");
});

test("a file that arrives moves the card and is said; an unreadable folder is not taken for a missing file", async () => {
  await app.openBoard({ rows: 60 });
  const [a, b] = await cards("sync");
  await app.control({ order: { id: a, file_state: "exists" }, workshop: true });
  await inLane(a, "ready");
  const code = (await app.board()).rows.find((r) => r.id === a).code;
  await app.until(async () => (await toast()).startsWith(code + ": File \u0111\u00e3 s\u1eb5n s\u00e0ng"), "said");
  await app.control({ order: { id: b, file_state: "timed_out" }, faults: { watcher: "faulted" }, workshop: true });
  await shows("kanban-watcher");
  await app.until(() => text(card(b) + " .k-card-queue"), "state on the card");
  await tap(act(a, "file"));
  assert.equal((await writes("/smb/open")).length, 1);
});

test("a new order is told until it is closed or opened; several are one line with a count", async () => {
  await app.openBoard({ rows: 400 });
  const rows = (await board("ready")).filter((r) => !r.seenAt).slice(0, 3);
  assert.equal(rows.length, 3);
  const give = async (r, who) => app.control({ order: { id: r.id, performer_username: who }, workshop: true });
  for (const r of rows) await give(r, "binh.tq");
  await app.until(async () => !(await cards("ready")).some((id) => rows.some((r) => r.id === id)), "taken away");
  assert.equal(await notice("new-orders"), null); // what was there at the start is no news, nor is an order that leaves
  await give(rows[0], "an.nv");
  assert.ok((await shows("new-orders")).includes(await tr("Kanban_NewOrder", nameOf(rows[0]))));
  // It stays through later loads and on the calendar.
  await app.control({ workshop: true });
  await app.click('[data-tab="calendar"]');
  await give(rows[1], "an.nv");
  const both = await tr("Kanban_NewOrders", 2);
  await app.until(async () => (await notice("new-orders") || "").includes(both), "two in one line");
  assert.ok(rows.slice(0, 2).every((r) => r.code) && (await notice("new-orders")).includes(nameOf(rows[0])) && (await notice("new-orders")).includes(nameOf(rows[1])));
  // Showing the card does not open the order.
  await app.click('[data-notice="new-orders"] button');
  const shown = Number(await app.until(() => app.eval("document.activeElement.dataset.oid"), "card in focus"));
  assert.ok(rows.slice(0, 2).some((r) => r.id === shown));
  await new Promise((r) => setTimeout(r, 200));
  assert.equal((await writes("/seen")).length, 0);
  assert.ok((await notice("new-orders")).includes(both));
  await app.key("Enter");
  const left = rows.slice(0, 2).find((r) => r.id !== shown);
  const one = await tr("Kanban_NewOrder", nameOf(left));
  await app.until(async () => (await notice("new-orders") || "").includes(one), "the opened order is off the line");
  await app.until(async () => (await writes("/seen")).length === 1, "seen");
  await app.click('[data-notice="new-orders"] button:last-child');
  await gone("new-orders");
  await give(rows[2], "an.nv");
  assert.ok((await shows("new-orders")).includes(await tr("Kanban_NewOrder", nameOf(rows[2])))); // closed ones do not come back
  await give(rows[2], "binh.tq");
  await gone("new-orders");
  assert.deepEqual(app.errors, []);
});

test("a new file version is told with code and customer until it is closed", async () => {
  await app.openBoard({ rows: 60 });
  const r = (await board("ready"))[0];
  await app.control({ order: { id: r.id, file_version: r.file_version + 1 }, urgent: [r.id], event: "order_urgent_alert", data: { order_id: r.id, alert_kind: "file_replaced", event_id: 21 }, workshop: true });
  assert.ok((await shows("alerts")).includes(nameOf(r) + ": " + await tr("Alert_file_replaced")));
  assert.equal(await notice("new-orders"), null); // one line for one change
  await app.click('[data-notice="alerts"] button:last-child');
  await gone("alerts");
  assert.equal((await writes("/seen")).length, 0);
});

test("the question names the one order it completes and counts several", async () => {
  await app.openBoard({ rows: 60 });
  const ids = await cards("ready");
  const r = (await board("ready")).find((x) => x.id === ids[0]);
  await tap(act(ids[0], "done"));
  assert.ok((await question()).includes(await tr("Kanban_CompleteOneConfirm", nameOf(r))));
  await app.key("Escape");
  await tap(card(ids[0]) + " .k-card-material");
  await tap(card(ids[1]) + " .k-card-material", { ctrl: true });
  await app.click("#kanbanBulkDoneBtn");
  assert.ok((await question()).includes(await tr("Kanban_CompleteConfirm", 2)));
  await app.key("Escape");
});

test("'do not ask again' skips the question of completing until it is asked for again or the page goes", async () => {
  await app.openBoard({ rows: 120 });
  await wide();
  const box = "#pwConfirmCard .confirm-suppress-row input";
  const again = () => app.eval("(() => { const b = document.getElementById('toastAskBtn'); return document.getElementById('pwToast').classList.contains('show') && b.offsetParent ? b.textContent : null; })()");
  const asking = () => app.eval("!document.getElementById('pwConfirmModal').classList.contains('hidden')");
  const ticked = () => app.eval("document.querySelector('" + box + "').checked");
  const ids = await cards("ready");
  await tap(act(ids[0], "done"));
  assert.ok((await question()).includes(await tr("Kanban_DontAsk")));
  assert.equal(await ticked(), false);
  await app.key("Tab");
  await app.key(" ");
  assert.equal(await ticked(), true);
  await app.key("Tab", { shift: true });
  assert.equal(await app.eval("document.activeElement === document.querySelector('#pwConfirmCard .btn-primary')"), true, "the focus stays in the dialog");
  await app.key("Escape"); // ticked but not confirmed: does not count
  await tap(act(ids[0], "done"));
  await question();
  assert.equal(await ticked(), false);
  await app.key("Tab");
  await app.key(" ");
  await app.key("Enter");
  await inLane(ids[0], "done");
  await app.until(again, "button in the toast");
  // One card, a drag and several cards: none asks, each still sends the revision.
  await tap(act(ids[1], "done"));
  await inLane(ids[1], "done");
  await dragTo(ids[2], "done");
  await inLane(ids[2], "done");
  await tap(card(ids[3]) + " .k-card-material");
  await tap(card(ids[4]) + " .k-card-material", { ctrl: true });
  await app.click("#kanbanBulkDoneBtn");
  await inLane(ids[4], "done");
  assert.equal(await asking(), false);
  const sent = await writes("/complete");
  assert.equal(sent.length, 4);
  assert.ok(sent.every((w) => (w.body.items || [w.body]).every((x) => Number.isInteger(x.expected_revision))));
  // The toast waits for the focus on its button; the button brings the question back.
  const onButton = () => app.eval("document.activeElement.id === 'toastAskBtn'");
  await app.eval("document.querySelector('" + card(ids[5]) + "').focus()");
  for (let i = 0; i < 20 && !(await onButton()); i++) { await app.key("Tab"); await new Promise((r) => setTimeout(r, 700)); }
  assert.equal(await onButton(), true, "a slow walk with Tab gets there");
  await new Promise((r) => setTimeout(r, 3800));
  assert.equal(await again(), await tr("Kanban_AskAgain"));
  await app.key("Enter");
  assert.equal(await toast(), await tr("Kanban_AskAgainDone"));
  assert.equal(await again(), null);
  assert.equal(await app.eval("document.getElementById('kanbanBoard').contains(document.activeElement)"), true, "the focus is not lost");
  await tap(act(ids[5], "done"));
  await question();
  await app.click(box);
  await confirmed();
  await inLane(ids[5], "done");
  await app.openBoard({ rows: 120 });
  await tap(act((await cards("ready"))[0], "done"));
  await question();
  await app.key("Escape");
});

// Holds a key: the repeats a keyboard sends until it is let go.
async function hold(key, code, text) {
  const k = { key, windowsVirtualKeyCode: code };
  await app.page.send("Input.dispatchKeyEvent", { type: "keyDown", text, ...k });
  for (let i = 0; i < 8; i++) { await new Promise((r) => setTimeout(r, 40)); await app.page.send("Input.dispatchKeyEvent", { type: "keyDown", text, autoRepeat: true, ...k }); }
  await app.page.send("Input.dispatchKeyEvent", { type: "keyUp", ...k });
}
test("a held Enter or Space opens the question and does not answer it", async () => {
  await app.openBoard({ rows: 60 });
  const id = (await cards("ready"))[0];
  for (const [key, code, text] of [["Enter", 13, "\r"], [" ", 32, " "]]) {
    await app.eval("(document.querySelector('" + card(id) + "').focus(), document.querySelector('" + act(id, "done") + "').focus(), true)");
    await hold(key, code, text);
    await question();
    await new Promise((r) => setTimeout(r, 200));
    assert.equal(await app.eval("document.getElementById('pwConfirmModal').classList.contains('hidden')"), false, "still asking");
    assert.equal((await writes("/complete")).length, 0);
    await app.key("Escape");
  }
  await tap(act(id, "done"));
  await question();
  await app.key("Enter");
  await inLane(id, "done");
});

test("without the question, cards pressed while another is on its way are all completed, each once, and every refusal is told", async () => {
  await app.openBoard({ rows: 120 });
  await wide();
  const ids = await cards("ready");
  const quietly = async (id) => { await tap(act(id, "done")); await question(); await app.click("#pwConfirmCard .confirm-suppress-row input"); await confirmed(); await inLane(id, "done"); };
  await quietly(ids[0]);
  await app.control({ faults: { save: { delay_ms: 900 } } });
  await tap(act(ids[1], "done"));
  await tap(act(ids[2], "done"));
  await app.eval("(document.querySelector('" + act(ids[1], "done") + "').click(), true)"); // on its way already
  await inLane(ids[1], "done");
  await inLane(ids[2], "done");
  const sent = async () => (await writes("/complete")).map((w) => Number(w.path.split("/")[4]));
  assert.deepEqual(await sent(), ids.slice(0, 3));
  // Completed, but the board has not been read again yet: the card takes no second press.
  await app.control({ faults: { save: null, load: { delay_ms: 900 } } });
  await tap(act(ids[3], "done"));
  await app.until(async () => (await sent()).length === 4, "sent");
  await new Promise((r) => setTimeout(r, 200));
  assert.deepEqual([(await cards("ready")).includes(ids[3]), await app.eval("document.querySelector('" + act(ids[3], "done") + "').disabled")], [true, true]);
  await inLane(ids[3], "done");
  assert.equal((await sent()).length, 4);
  // Two refusals answered one after the other stand in one list.
  await app.control({ faults: { silent: true, load: null, save: { delay_ms: 500 } }, order: { id: ids[4], revision: 99 } });
  await app.control({ order: { id: ids[5], revision: 99 } });
  await tap(act(ids[4], "done"));
  await tap(act(ids[5], "done"));
  await app.until(async () => (await outcome()).length === 2, "both refusals");
  assert.deepEqual((await outcome()).map((x) => x[0]), ["conflict", "conflict"]);
});

test("in the smallest window the toast with its button leaves the bar below to the pointer", async () => {
  await app.openBoard({ rows: 120 });
  await app.page.send("Emulation.setDeviceMetricsOverride", { width: 1024, height: 640, deviceScaleFactor: 1, mobile: false });
  try {
    const ids = await cards("ready");
    await tap(card(ids[1]) + " .k-card-material");
    await tap(card(ids[2]) + " .k-card-material", { ctrl: true });
    await app.eval("import('/js/core/confirm-modal.js').then((m) => { window.again = 0; m.showToast('x'.repeat(40), () => { window.again++; }); return true; })");
    const box = (sel) => app.eval("(() => { const r = document.querySelector('" + sel + "').getBoundingClientRect(); return { top: r.top, bottom: r.bottom }; })()");
    assert.ok((await box("#pwToast")).bottom <= (await box("#kanbanBottomBar")).top);
    const hit = (sel) => app.eval("(() => { const n = document.querySelector('" + sel + "'), r = n.getBoundingClientRect(); return n.contains(document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2)); })()");
    assert.deepEqual([await hit("#kanbanBulkDoneBtn"), await hit("#toastAskBtn"), await hit("#toastMsg")], [true, true, false]);
    await app.click("#toastAskBtn");
    assert.equal(await app.eval("window.again"), 1);
  } finally {
    await app.page.send("Emulation.clearDeviceMetricsOverride");
  }
});

test("without the question a double click completes one card; a conflict is still told", async () => {
  await app.openBoard({ rows: 120 });
  await wide();
  const ids = await cards("ready");
  await tap(act(ids[0], "done"));
  await question();
  await app.click("#pwConfirmCard .confirm-suppress-row input");
  await confirmed();
  await inLane(ids[0], "done");
  const at = await app.center(act(ids[1], "done"));
  await app.clickAt(at, null, 1);
  await inLane(ids[1], "done");
  await app.clickAt(await app.center(act(ids[2], "done")), null, 2);
  await new Promise((r) => setTimeout(r, 300));
  assert.equal((await writes("/complete")).length, 2);
  await app.control({ faults: { silent: true }, order: { id: ids[2], revision: 99 } });
  await tap(act(ids[2], "done"));
  assert.equal((await outcome())[0][0], "conflict");
});

test("a waiting card says it goes out by itself; an order cancelled meanwhile says so, other conflicts keep their reason", async () => {
  await app.openBoard({ rows: 60 });
  const [a, b] = await cards("ready");
  await app.control({ offline: true });
  await shows("nas");
  for (const id of [a, b]) {
    await tap(act(id, "done"));
    await confirmed();
    await app.until(() => text(card(id) + " .k-card-queue"), "waiting");
  }
  const line = async (id) => (await text(card(id) + " .k-card-queue")).replace(await text(card(id) + " .k-card-queue .badge"), "");
  assert.equal(await line(a), await tr("Kanban_WillSend"));
  await app.click('[data-notice="outbox"] button');
  assert.ok((await app.until(() => text('[data-queue="' + a + '"]'), "queue")).includes(await tr("Kanban_WillSend")));
  await app.key("Escape");
  const r = (await app.board()).rows.find((x) => x.id === b);
  await app.control({ order: { id: a, status: "cancelled" } });
  await app.control({ order: { id: b, file_version: r.file_version + 1 } });
  await app.control({ offline: false });
  await inLane(a, "cancelled");
  await tap(card(a) + " .k-card-material"); // brings the column on screen
  assert.equal(await line(a), await tr("Kanban_CancelledByOffice"));
  assert.equal(await line(b), await tr("Err_file_version_conflict"));
  await app.click('[data-notice="outbox"] button');
  assert.ok((await app.until(() => text('[data-queue="' + a + '"] .pw-danger'), "queue")).includes(await tr("Kanban_CancelledByOffice")));
  assert.equal(await text('[data-queue="' + b + '"] .pw-danger'), await tr("Err_file_version_conflict"));
});

test("an alert the filter hides is still announced and can be brought back", async () => {
  await app.openBoard({ rows: 120 });
  const rows = await board("ready");
  const r = rows.find((x) => !x.seenAt) || rows[0];
  await app.click("#kanbanSearch");
  await app.type("khong-co-lenh-nay");
  await app.until(async () => (await cards("ready")).length === 0, "filtered");
  await app.control({ urgent: [r.id], event: "order_urgent_alert", data: { order_id: r.id, alert_kind: "file_replaced", event_id: 5 } });
  assert.match(await shows("kanban-hidden"), /1/);
  assert.ok((await shows("alerts")).includes(r.code));
  await app.click('[data-notice="kanban-hidden"] button');
  await app.until(async () => (await app.eval("document.activeElement.dataset.oid")) === String(r.id), "card in focus");
  assert.equal(await notice("kanban-hidden"), null);
  assert.equal(await app.eval("document.querySelector('" + card(r.id) + "').classList.contains('is-urgent')"), true);
  assert.equal((await writes("/seen")).length, 0); // brought back is not opened
  // Folded columns hide it as well.
  await app.click('[data-col="ready"] .kanban-col-head [data-fold]');
  await shows("kanban-hidden");
  await app.click('[data-notice="kanban-hidden"] button');
  await app.key("Enter");
  await app.until(async () => !(await app.eval("document.querySelector('" + card(r.id) + "').classList.contains('is-urgent')")), "dealt with");
  // An order that is no longer on the list.
  const [there, deleted] = (await board("ready")).filter((x) => x.id !== r.id);
  await app.control({ urgent: [deleted.id], remove: deleted.id, workshop: true });
  assert.ok((await shows("kanban-gone")).includes(deleted.code));
  const only = async (key) => app.until(async () => (await app.eval("Array.from(document.querySelectorAll('[data-notice=kanban-gone] button')).map((b) => b.textContent).join()")) === (await tr(key)), key);
  await only("Btn_Close"); // deleted: nothing to look at
  await app.click('[data-notice="kanban-gone"] button');
  assert.equal(await notice("kanban-gone"), null);
  await app.control({ urgent: [there.id], order: { id: there.id, performer_username: "someone.else" }, faults: { [there.id]: { status: 503, error_code: "server_unavailable" } }, workshop: true }); // no answer about it
  assert.ok((await shows("kanban-gone")).includes(there.code));
  await only("HiddenAlert_ViewNow");
});

test("offline: a dragged card waits, survives closing the app and goes out when the server answers", async () => {
  await app.openBoard({ rows: 60 });
  const id = (await cards("ready"))[0];
  await app.control({ offline: true });
  await shows("nas");
  await dragTo(id, "done");
  await confirmed();
  await app.until(() => text(card(id) + " .badge-sync"), "waiting mark");
  assert.ok((await cards("ready")).includes(id)); // not done before the server says so
  assert.equal(await app.eval("document.querySelector('" + act(id, "done") + "')"), null);
  assert.match(await shows("outbox"), /1/);
  // Closed and opened again.
  await app.page.navigate(app.base + "/office/office2000-op-1/?theme=light&rows=60&keepLayout=1");
  await app.until(() => text(card(id) + " .badge-sync"), "still waiting");
  // Signing out with orders waiting asks first.
  await app.click("#roleBtn");
  await app.eval("(Array.from(document.querySelectorAll('#sharedPopover .gh-menu-item')).pop().click(), true)");
  await app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement)"), "question");
  await app.key("Escape");
  await app.control({ offline: false });
  await inLane(id, "done");
  await gone("outbox");
  await gone("nas");
  await app.until(async () => /1/.test(await toast()), "said how many went out");
});

test("a new file version before the resend is a conflict, never done", async () => {
  await app.openBoard({ rows: 60 });
  const id = (await cards("ready"))[0];
  await app.control({ offline: true });
  await app.until(() => notice("nas"), "offline");
  await tap(act(id, "done"));
  await confirmed();
  await app.until(() => text(card(id) + " .badge-sync"), "waiting");
  const before = (await app.board()).rows.find((r) => r.id === id);
  await app.control({ order: { id, file_version: before.file_version + 1 } });
  await app.control({ offline: false });
  await app.until(() => text(card(id) + " .k-card-queue.is-conflict"), "conflict on the card");
  assert.ok((await cards("ready")).includes(id));
  assert.equal((await cards("done")).includes(id), false);
  await shows("alerts");
  assert.match(await shows("outbox"), /1/);
  // The list names it; only the operator takes it away.
  await app.click('[data-notice="outbox"] button');
  await app.until(() => text('[data-queue="' + id + '"] .pw-danger'), "reason in the list");
  await app.click('[data-queue="' + id + '"] .btn:last-child');
  await confirmed();
  await gone("outbox");
  await app.until(() => app.eval("Boolean(document.querySelector('" + act(id, "done") + "'))"), "can be completed again");
  assert.equal((await writes("/dismiss")).length, 1);
});

test("a mixed batch names each order; lost rights leave the card", async () => {
  await app.openBoard({ rows: 120 });
  const ids = (await cards("ready")).slice(0, 3);
  await tap(card(ids[0]) + " .k-card-material");
  await tap(card(ids[1]) + " .k-card-material", { ctrl: true });
  await tap(card(ids[2]) + " .k-card-material", { ctrl: true });
  const r = (await app.board()).rows.find((x) => x.id === ids[1]);
  await app.control({ faults: { rights: ids[2], silent: true }, order: { id: ids[1], file_version: r.file_version + 1 } }); // the page does not know yet
  await app.click("#kanbanBulkDoneBtn");
  await confirmed();
  const lines = await outcome();
  assert.deepEqual(lines.map((l) => l[0]).sort(), ["completed", "conflict", "rejected"].map((s) => (s === "completed" ? "ok" : s)).sort());
  await inLane(ids[0], "done");
  assert.ok((await cards("ready")).includes(ids[1]) && (await cards("ready")).includes(ids[2]));
  assert.deepEqual((await app.board()).outbox.conflicts, 2);
});

test("a queue that cannot be saved keeps the card and says why; a locked one closes completing", async () => {
  await app.openBoard({ rows: 60 });
  const id = (await cards("ready"))[0];
  await app.control({ faults: { queue: "write" } });
  await tap(act(id, "done"));
  await confirmed();
  assert.equal((await outcome())[0][0], "rejected");
  await app.key("Escape");
  assert.ok((await cards("ready")).includes(id));
  const closed = (want) => app.until(async () => (await app.eval("document.querySelector('" + act(id, "done") + "').disabled")) === want, "completing closed: " + want);
  await closed(false);
  await app.control({ faults: { queue: "locked" }, workshop: true });
  await shows("outbox-locked");
  await closed(true);
  // No answer at all: nothing is claimed.
  await app.control({ faults: { save: { status: 503, error_code: "server_unavailable" } }, workshop: true });
  await gone("outbox-locked");
  await tap(act(id, "done"));
  await confirmed();
  assert.equal((await outcome())[0][0], "pending");
});

test("a refused board takes the orders away; a failed one can be read again", async () => {
  await app.openBoard({ rows: 60 });
  await app.control({ faults: { load: { status: 503, error_code: "server_unavailable", times: 1 } }, workshop: true });
  await shows("kanban-load");
  assert.ok((await cards("ready")).length);
  await app.click('[data-notice="kanban-load"] button');
  await gone("kanban-load");
  await app.control({ faults: { load: { status: 403, error_code: "forbidden_role", times: 1 } }, workshop: true });
  await shows("kanban-load");
  assert.equal(await app.eval("document.querySelectorAll('.k-card').length"), 0);
});

test("a long column draws its next cards while it scrolls, and End reaches the last one", async () => {
  await app.openBoard({ rows: 2000, cards: 500 });
  const total = Number(await text('[data-col="ready"] .col-count'));
  const drawn = (await cards("ready")).length;
  assert.ok(total > 100 && drawn < total);
  await app.eval("(document.querySelector('[data-col=\"ready\"] .kanban-col-body').scrollTop = 1e6, true)");
  await app.until(async () => (await cards("ready")).length > drawn, "more cards");
  await app.eval("document.querySelector('[data-col=\"ready\"] .k-card[tabindex=\"0\"]').focus()");
  await app.key("End");
  assert.equal((await cards("ready")).length, total);
  const ids = await cards("ready");
  assert.equal(Number(await app.eval("document.activeElement.dataset.oid")), ids[total - 1]);
  // The whole column in one go: 50 orders per request, every order once.
  await tap(card(ids[0]) + " .k-card-material");
  await tap(card(ids[total - 1]) + " .k-card-material", { shift: true });
  await app.click("#kanbanBulkDoneBtn");
  await confirmed();
  await app.until(async () => (await text('[data-col="ready"] .col-count')) === "0", "all done");
  const sent = (await writes("/batch/complete")).map((w) => w.body.items.map((i) => i.id));
  assert.ok(sent.every((x) => x.length <= 50));
  assert.deepEqual(sent.flat(), ids);
});

test("the workshop calendar shows the same orders by month and week", async () => {
  await app.openBoard({ rows: 400 });
  await app.click('[data-tab="calendar"]');
  await app.until(() => app.eval("Boolean(document.querySelector('.cal-day.today'))"), "month");
  const own = new Set((await app.board()).rows.map((r) => r.id));
  await eachDay(true);
  const listed = await app.until(() => app.eval("(() => { const l = Array.from(document.querySelectorAll('#calAgendaTbody tr[data-oid]')).map((n) => Number(n.dataset.oid)); return l.length ? l : null; })()"), "agenda");
  assert.ok(listed.every((id) => own.has(id)));
  await app.click('[data-cal-mode="week"]');
  assert.equal(await app.eval("document.querySelectorAll('.week-col').length"), 7);
  await app.control({ offline: true });
  await shows("calendar-partial");
  assert.deepEqual(app.errors, []);
});

test("the board opens with its first card shown but not seen, and Escape empties the panel from anywhere", async () => {
  await app.openBoard({ rows: 60 });
  const selected = () => app.eval("Array.from(document.querySelectorAll('.k-card.selected')).map((n) => n.dataset.oid)");
  await app.until(async () => (await selected()).length === 1, "first card");
  assert.deepEqual(await selected(), [await app.eval("document.querySelector('.k-card').dataset.oid")]);
  assert.equal((await writes("/seen")).length, 0);
  await app.eval("(document.getElementById('kanbanSortBtn').focus(), true)");
  await app.key("Escape");
  await app.until(async () => (await selected()).length === 0 && (await app.eval("document.getElementById('rpTabPanel') === null")), "emptied");
});

test("a pinned card slides to its new place, and a wrong drop says why in the mockup's words", async () => {
  await app.openBoard({ rows: 60 });
  await wide();
  const ids = await cards("ready");
  await dragTo(ids[0], "cancelled");
  assert.equal(await toast(), "Kh\u00f4ng th\u1ec3 chuy\u1ec3n sang c\u1ed9t n\u00e0y theo quy tr\u00ecnh x\u01b0\u1edfng");
  const last = ids[Math.min(3, ids.length - 1)];
  await app.eval("(() => { const run = Element.prototype.animate; window.slid = []; Element.prototype.animate = function (...a) { if (this.dataset.flipKey) window.slid.push(this.dataset.flipKey); return run.apply(this, a); }; return true; })()");
  const motion = (value) => app.page.send("Emulation.setEmulatedMedia", { features: [{ name: "prefers-reduced-motion", value }] });
  await tap(act(last, "pin")); // the pages of the suites ask for reduced motion
  assert.deepEqual(await app.eval("window.slid"), []);
  try {
    await motion("no-preference");
    await tap(act(last, "pin"));
    assert.ok((await app.eval("window.slid")).includes(String(last)));
  } finally {
    await motion("reduce");
  }
});

test("the card shown on opening joins no batch, and pressing it marks it seen", async () => {
  await app.openBoard({ rows: 400 });
  await app.click('[data-fold="sync"]'); // the board opens on the Ready column next time
  await app.until(async () => (await cards("sync")).length === 0, "folded");
  await new Promise((r) => setTimeout(r, 700)); // the layout is saved a moment later
  const again = async () => {
    await app.page.navigate(app.base + "/office/office2000-op-1/?theme=light&rows=400&keepLayout=1");
    await app.until(() => app.eval("document.querySelectorAll('.k-card.selected').length === 1"), "first card shown");
  };
  await again();
  const [shown, a, b] = await cards("ready");
  assert.equal(await app.eval("document.querySelector('.k-card.selected').dataset.oid"), String(shown));
  await tap(card(a) + " .k-card-material", { ctrl: true });
  await tap(card(b) + " .k-card-material", { ctrl: true });
  await app.click("#kanbanBulkDoneBtn");
  await confirmed();
  await inLane(b, "done");
  assert.deepEqual((await writes("/complete")).flatMap((w) => w.body.items.map((x) => x.id)).sort(), [a, b].sort());
  await again();
  await app.control({ urgent: [shown], event: "order_urgent_alert", data: { order_id: shown, alert_kind: "file_replaced", event_id: 21 }, workshop: true }); // Core waits for it to be opened
  await app.until(() => app.eval("Boolean(document.querySelector('" + card(shown) + ".is-urgent'))"), "urgent card");
  assert.equal((await writes("/seen")).length, 0);
  await tap(card(shown) + " .k-card-material");
  await app.until(async () => (await writes("/seen")).length === 1, "seen");
});

// ---------- Three kinds of card ----------
const KINDS = ["full", "compact", "header"];
const kindBtn = (kind) => '#kanbanCardModeSeg [data-card-mode="' + kind + '"]';
const kindOf = (id) => app.eval("document.querySelector('" + card(id) + "').dataset.mode");
const kindsOnBoard = () => app.eval("Array.from(new Set(Array.from(document.querySelectorAll('.k-card'), (n) => n.dataset.mode))).sort()");
const savedKinds = () => app.eval("import('/js/core/store.js').then((m) => m.call('GET', m.API.uiLayout)).then((r) => { const k = r.data.kanban || {}; return [k.card_mode, k.card_modes || []]; })");
const reopen = async (rows) => {
  await app.page.navigate(app.base + "/office/office2000-op-1/?theme=light&keepLayout=1&rows=" + rows);
  await app.until(() => app.eval("document.documentElement.dataset.pwBooted === '1' && Boolean(document.querySelector('.k-card'))"), "board again");
};
// The parts of one card that take room, in the order of the page.
const partsOf = (id) => app.eval("Array.from(document.querySelectorAll('" + card(id) + " :is(.k-card-due-text, .k-card-area, .k-card-name, .k-card-spec-primary, .k-card-material, .k-card-specs-line, .k-card-finishes, .k-card-cust, .k-card-queue, button)')).filter((n) => n.getClientRects().length).map((n) => n.dataset.act || n.classList[0])");
const LONG = { customer_name: "C\u00f4ng ty TNHH Th\u01b0\u01a1ng m\u1ea1i D\u1ecbch v\u1ee5 Qu\u1ea3ng c\u00e1o Truy\u1ec1n th\u00f4ng " + "W".repeat(40), printer_name: "Roland VersaSTUDIO BN2-20A " + "M".repeat(40), material_name: "Decal trong Avery Dennison MPI 1105 Supercast " + "G".repeat(40) };
const LATE = { expected_delivery_at: 1700000000 };

test("each kind shows its own parts; the name read aloud and the filter stay the same", async () => {
  await app.openBoard({ rows: 120 });
  const [id] = await cards("ready");
  await app.control({ order: { id, customer_name: "An Khang", post_process_names: ["Bo g\u00f3c"] }, workshop: true });
  await app.until(async () => (await text(card(id) + " .k-card-cust")) === "An Khang", "changed order");
  const row = (await app.board()).rows.find((r) => r.id === id);
  const spoken = await app.eval("document.querySelector('" + card(id) + "').getAttribute('aria-label')");
  assert.ok([row.code, "An Khang", row.printer, row.material].every((x) => spoken.includes(x)), spoken);
  const want = {
    full: ["k-card-due-text", "k-card-area", "pin", "mode", "k-card-spec-primary", "k-card-material", "k-card-specs-line", "k-card-finishes", "k-card-cust", "file", "done"],
    compact: ["k-card-name", "pin", "mode", "k-card-spec-primary", "k-card-material", "k-card-specs-line", "file", "done"],
    header: ["k-card-name", "pin", "mode"]
  };
  assert.deepEqual(await kindsOnBoard(), ["full"], "no saved kind");
  for (const kind of KINDS) {
    await app.click(kindBtn(kind));
    assert.deepEqual(await kindsOnBoard(), [kind]);
    assert.deepEqual(await partsOf(id), want[kind], kind);
    assert.equal(await app.eval("document.querySelector('" + card(id) + "').getAttribute('aria-label')"), spoken);
    assert.equal(await app.eval("document.querySelector('" + kindBtn(kind) + "').getAttribute('aria-checked')"), "true");
    await app.click("#kanbanSearch");
    await app.type(row.code);
    await app.until(async () => (await cards("ready")).join() === String(id), "found by its code");
    await app.key("Escape");
    await app.until(async () => (await cards("ready")).length > 1, "all cards again");
  }
  assert.equal(await text(card(id) + " .k-card-name"), "An Khang");
  assert.deepEqual(app.errors, []);
});

test("a late card stays red in every kind, also while it is selected, in Light and Dark", async () => {
  for (const theme of ["light", "dark"]) {
    await app.openBoard({ rows: 120, theme });
    const [id, other] = await cards("ready");
    await app.control({ order: { id, ...LATE }, workshop: true });
    await app.until(() => app.eval("Boolean(document.querySelector('" + card(id) + " .k-card-header.overdue'))"), "late");
    const danger = await app.eval("(() => { const n = document.querySelector('" + card(id) + " .k-card-header'); const c = getComputedStyle(n).color; return c; })()");
    await tap(card(other) + " .k-card-lead");
    const red = await app.eval("getComputedStyle(document.querySelector('" + card(id) + " .k-card-header')).color");
    assert.ok((await app.eval("document.querySelector('" + card(id) + "').getAttribute('aria-label')")).includes(await tr("Office_Overdue")), "said aloud");
    assert.equal((await app.eval("document.querySelector('" + card(other) + "').getAttribute('aria-label')")).includes(await tr("Office_Overdue")), false);
    const blue = await app.eval("getComputedStyle(document.querySelector('" + card(other) + " .k-card-header')).color");
    assert.notEqual(red, blue);
    assert.equal(danger, red);
    await tap(card(id) + " .k-card-lead");
    assert.equal(await app.eval("document.querySelector('" + card(id) + "').classList.contains('selected')"), true);
    for (const kind of KINDS) {
      await app.click(kindBtn(kind));
      const seen = await app.eval("Array.from(document.querySelectorAll('" + card(id) + " .k-card-lead > span')).filter((n) => n.getClientRects().length).map((n) => getComputedStyle(n).color)");
      assert.ok(seen.length && seen.every((c) => c === red), theme + " " + kind + " " + seen);
      assert.deepEqual(await app.eval("(" + lowContrast + ")('#kanbanBoard')"), [], theme + " " + kind);
      assert.deepEqual(await app.eval("(" + lowContrast + ")('#tb-kanban')"), [], theme + " " + kind);
    }
  }
});

test("trouble is told in every kind; a conflict keeps both buttons on a compact card, also when the order was cancelled", async () => {
  await app.openBoard({ rows: 60 });
  const [a, b] = await cards("ready");
  await app.control({ offline: true });
  await shows("nas");
  await app.click(kindBtn("compact"));
  await tap(act(a, "done"));
  assert.ok((await question()).includes(nameOf((await app.board()).rows.find((r) => r.id === a))));
  await confirmed();
  await app.until(() => text(card(a) + " .k-card-queue"), "waiting");
  await tap(act(b, "done"));
  await confirmed();
  await app.until(() => text(card(b) + " .k-card-queue"), "waiting too");
  await app.click(kindBtn("header"));
  assert.deepEqual(await partsOf(a), ["k-card-name", "pin", "mode", "k-card-queue"]);
  assert.ok((await text(card(a) + " .k-card-queue")).includes(await tr("Kanban_WillSend")));
  await app.control({ order: { id: a, status: "cancelled" } });
  await app.control({ offline: false });
  await inLane(a, "cancelled");
  await inLane(b, "done");
  assert.ok((await text(card(a) + " .k-card-queue.is-conflict")).includes(await tr("Kanban_CancelledByOffice")));
  assert.deepEqual(await partsOf(a), ["k-card-name", "pin", "mode", "k-card-queue"]);
  for (const kind of ["compact", "full"]) {
    await app.click(kindBtn(kind));
    assert.ok(await text(card(a) + " .k-card-queue.is-conflict"), kind);
    assert.deepEqual((await partsOf(a)).slice(-2), ["file", "dismiss"], kind);
  }
});

test("the arrow takes one card a kind further and does nothing else, also without the question", async () => {
  await app.openBoard({ rows: 120 });
  const ids = await cards("ready");
  await tap(act(ids[0], "done"));
  await question();
  await app.click("#pwConfirmCard .confirm-suppress-row input");
  await confirmed();
  await inLane(ids[0], "done"); // from here on nothing asks
  const [, a, b] = ids;
  await app.control({ urgent: [a], event: "order_urgent_alert", data: { order_id: a, alert_kind: "file_replaced", event_id: 31 }, workshop: true });
  await app.until(() => app.eval("Boolean(document.querySelector('" + card(a) + ".is-urgent'))"), "urgent");
  const state = () => app.eval("[Array.from(document.querySelectorAll('.k-card.selected'), (n) => n.dataset.oid), document.querySelectorAll('.kanban-col.collapsed').length, document.querySelectorAll('.k-card.is-urgent').length, document.getElementById('pwConfirmModal').classList.contains('hidden')]");
  const before = await state();
  const code = (await app.board()).rows.find((r) => r.id === a).code;
  const name = { full: "Kanban_CardFull", compact: "Kanban_CardCompact", header: "Kanban_CardHeader" };
  for (const [now, next] of [["full", "compact"], ["compact", "header"], ["header", "full"], ["full", "compact"]]) {
    assert.equal(await kindOf(a), now);
    const said = await tr("Kanban_CardModeTo", await tr(name[next]), code);
    assert.deepEqual(await app.eval("(() => { const n = document.querySelector('" + act(a, "mode") + "'); return [n.dataset.tip, n.getAttribute('aria-label')]; })()"), [said, said]);
    await tap(act(a, "mode"));
    assert.equal(await kindOf(a), next);
    assert.equal(await kindOf(b), "full", "the others keep theirs");
    assert.equal(await app.eval("document.activeElement === document.querySelector('" + act(a, "mode") + "')"), true, "the focus stays");
  }
  await app.key("Enter");
  assert.equal(await kindOf(a), "header");
  await app.dblclick(act(a, "mode")); // full, then compact
  assert.equal(await kindOf(a), "compact");
  await new Promise((r) => setTimeout(r, 700));
  assert.deepEqual(await state(), before);
  assert.equal((await writes("/complete")).length, 1);
  assert.equal((await writes("/seen")).length, 0);
  assert.deepEqual(await savedKinds(), ["full", [{ order_id: a, mode: "compact" }]]);
});

test("the button of the board clears the kinds of single cards; both come back with the account and reset with the layout", async () => {
  await app.openBoard({ rows: 60 });
  const tag = async () => { await app.click("#roleBtn"); const s = await app.eval("document.querySelector('#sharedPopover .pop-tag').textContent"); await app.key("Escape"); return s; };
  const [plain, custom] = [await tr("Office_LayoutDefault"), await tr("Office_LayoutCustom")];
  const [a, b] = await cards("ready");
  await tap(act(a, "mode"));
  await tap(act(a, "mode"));
  assert.equal(await tag(), plain, "the kind of one card is no layout");
  await app.click(kindBtn("full")); // the kind the board has already
  assert.deepEqual(await kindsOnBoard(), ["full"]);
  await app.click(kindBtn("header"));
  assert.equal(await tag(), custom);
  await tap(act(b, "mode"));
  await app.until(async () => JSON.stringify(await savedKinds()) === JSON.stringify(["header", [{ order_id: b, mode: "full" }]]), "saved");
  await reopen(60);
  assert.deepEqual([await kindOf(a), await kindOf(b)], ["header", "full"]);
  assert.equal(await app.eval("document.querySelector('#kanbanCardModeSeg [aria-checked=true]').dataset.cardMode"), "header");
  // An order that leaves the board and comes back keeps its kind; a new one takes the kind of the board.
  await app.control({ order: { id: b, performer_username: "binh.tq" }, workshop: true });
  await app.until(async () => !(await cards("ready")).includes(b), "gone");
  await app.control({ order: { id: b, performer_username: "an.nv" }, workshop: true });
  await inLane(b, "ready");
  assert.equal(await kindOf(b), "full");
  await tap(act(b, "mode"));
  await tap(act(b, "mode")); // the kind of the board again: nothing of its own is left
  await app.until(async () => JSON.stringify(await savedKinds()) === JSON.stringify(["header", []]), "nothing of its own");
  await tap(act(b, "mode"));
  await app.click("#roleBtn");
  await app.eval("(document.querySelectorAll('#sharedPopover .gh-menu-item')[1].click(), true)");
  await app.until(async () => (await kindsOnBoard()).join() === "full", "reset");
  assert.equal(await tag(), plain);
});

test("the 201st card with a kind of its own takes the place of the oldest", async () => {
  await app.openBoard({ rows: 60 });
  const [a] = await cards("ready");
  const own = Array.from({ length: 200 }, (_, i) => ({ order_id: 900001 + i, mode: "header" }));
  const kanban = { group_by: "none", sort_by: "updated_at", sort_direction: "desc", collapsed_columns: [], collapsed_groups: [], pinned_order_ids: [], card_mode: "full", card_modes: own };
  assert.equal(await app.eval("import('/js/core/store.js').then((m) => m.call('PUT', m.API.uiLayout, " + JSON.stringify({ patch: { kanban } }) + ")).then((r) => r.ok)"), true);
  await reopen(60);
  await tap(act(a, "mode"));
  const saved = await app.until(async () => { const s = await savedKinds(); return s[1].some((m) => m.order_id === a) && s[1]; }, "saved");
  assert.deepEqual([saved.length, saved[0].order_id, saved[199]], [200, 900002, { order_id: a, mode: "compact" }]);
});

test("changing the whole board keeps the first card in view of each column, the focus and the place of the cards", async () => {
  await app.openBoard({ rows: 2000, cards: 500 });
  await wide();
  const lanesDown = ["ready", "done"];
  const box = (lane) => "document.querySelector('[data-col=\"" + lane + "\"] .kanban-col-body')";
  const settle = () => app.eval("new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(() => r(true))))");
  for (const lane of lanesDown) { await app.eval("(" + box(lane) + ".scrollTop = 900, true)"); await settle(); await settle(); }
  await app.page.send("Emulation.setEmulatedMedia", { features: [{ name: "prefers-reduced-motion", value: "no-preference" }] });
  try {
    await app.eval("(() => { const run = Element.prototype.animate; window.slid = 0; Element.prototype.animate = function (...a) { if (this.dataset.flipKey) window.slid++; return run.apply(this, a); }; return true; })()");
    for (const kind of ["compact", "header", "full", "header"]) {
      const first = await app.eval("[" + lanesDown.map(box) + "].map((b) => { const top = b.getBoundingClientRect().top; return Array.from(b.querySelectorAll('.k-card')).find((n) => n.getBoundingClientRect().bottom > top).dataset.oid; })");
      await app.click(kindBtn(kind));
      await settle();
      const inView = await app.eval("[" + lanesDown.map(box) + "].map((b, i) => { const r = b.getBoundingClientRect(), c = b.querySelector('.k-card[data-oid=\"' + " + JSON.stringify(first) + "[i] + '\"]').getBoundingClientRect(); return c.bottom > r.top && c.top < r.bottom; })");
      assert.deepEqual(inView, [true, true], kind);
      assert.equal(await app.eval("document.activeElement.dataset.cardMode"), kind);
    }
    assert.equal(await app.eval("window.slid"), 0);
  } finally {
    await app.page.send("Emulation.setEmulatedMedia", { features: [{ name: "prefers-reduced-motion", value: "reduce" }] });
  }
  // The arrows of the keyboard choose as well, and one button of the group takes Tab.
  await app.key("ArrowRight");
  assert.deepEqual([await app.eval("document.activeElement.dataset.cardMode"), await kindsOnBoard()], ["full", ["full"]]);
  await app.key("ArrowLeft");
  assert.deepEqual([await app.eval("document.activeElement.dataset.cardMode"), await kindsOnBoard()], ["header", ["header"]]);
  assert.equal(await app.eval("document.querySelectorAll('#kanbanCardModeSeg [tabindex=\"0\"]').length"), 1);
  await app.until(() => app.eval("!document.querySelector('.is-far')"), "far cards are drawn again");
  // A column of headers is filled down to its end.
  assert.equal(await app.eval("(() => { const b = " + box("ready") + "; return b.scrollHeight > b.clientHeight; })()"), true);
});

// ---------- The first card in view while the whole board changes ----------
const readyBox = "document.querySelector('[data-col=\"ready\"] .kanban-col-body')";
const frames = (n) => app.eval("(async () => { for (let i = 0; i < " + n + "; i++) await new Promise((r) => requestAnimationFrame(r)); return true; })()");
// Nothing moved for ten frames: the cards that came late are drawn and measured.
const settled = () => app.until(() => app.eval("(async () => { const b = " + readyBox + ", now = () => b.scrollTop + ' ' + b.scrollHeight + ' ' + document.querySelectorAll('.is-far').length, was = now(); for (let i = 0; i < 10; i++) { await new Promise((r) => requestAnimationFrame(r)); if (now() !== was) return false; } return !document.querySelector('.is-far'); })()"), "settled");
const wheel = async (px) => {
  const at = await app.center('[data-col="ready"] .kanban-col-body');
  for (let left = px; left > 0; left -= 500) { await app.page.send("Input.dispatchMouseEvent", { type: "mouseWheel", x: at.x, y: at.y, deltaX: 0, deltaY: Math.min(500, left) }); await frames(3); }
  await settled();
};
const firstInView = () => app.eval("(() => { const b = " + readyBox + ", top = b.getBoundingClientRect().top; return Number(Array.from(b.querySelectorAll('.k-card')).find((n) => n.getBoundingClientRect().bottom > top).dataset.oid); })()");
// How far a card is out of the view of its column: 0 while some of it shows, below 0 above the view.
const outBy = (id) => app.eval("(() => { const r = " + readyBox + ".getBoundingClientRect(), c = document.querySelector('" + card(id) + "').getBoundingClientRect(); return c.bottom <= r.top ? Math.round(c.bottom - r.top) - 1 : c.top >= r.bottom ? Math.round(c.top - r.bottom) + 1 : 0; })()");
// Holds the frames of the page, so that something can happen between the click and the cards drawn later.
const holdFrames = () => app.eval("(() => { const run = window.requestAnimationFrame; window.held = []; window.requestAnimationFrame = (f) => window.held.push(f); window.freeFrames = () => { window.requestAnimationFrame = run; window.held.forEach((f) => run(f)); }; return true; })()");
const freeFrames = () => app.eval("(window.freeFrames(), true)");

test("the first card in view stays in view at any depth, from every kind to every other", async () => {
  await app.openBoard({ rows: 2000, cards: 500 });
  await wide();
  const lost = [];
  for (const depth of [1500, 3500, 7000]) for (const from of KINDS) for (const to of KINDS.filter((k) => k !== from)) {
    await app.click(kindBtn(from));
    for (let i = 0; i < 2; i++) await app.click("#kanbanSortDirBtn"); // back to the top with one page drawn, as on opening
    await settled();
    await wheel(depth);
    const id = await firstInView();
    await app.click(kindBtn(to));
    await settled();
    const by = await outBy(id);
    if (by) lost.push(from + " to " + to + " at " + depth + ": " + by + " px");
  }
  assert.deepEqual(lost, []);
});

test("what happens before the late cards are drawn: a new order, a changed first card, and the operator's own scroll wins", async () => {
  await app.openBoard({ rows: 2000, cards: 500 });
  await wide();
  const board = (await app.board()).rows;
  const spare = 2000 - 7; // a ready order of the generated set or not, made one below
  assert.equal(board.some((r) => r.id === spare), false);
  await wheel(7000);
  const id = await firstInView();
  await holdFrames();
  await app.click(kindBtn("header"));
  assert.ok(await app.eval("document.querySelectorAll('.is-far').length > 0"), "cards wait for their frame");
  await app.control({ order: { id: spare, performer_username: "an.nv", status: "pending", published_at: 1, file_version: 1, file_state: "exists", updated_at: 4e12 } });
  await app.control({ order: { id, customer_name: "Doi Ten" }, workshop: true });
  await inLane(spare, "ready");
  await app.until(async () => (await app.eval("document.querySelector('" + card(id) + " .k-card-name').textContent")) === "Doi Ten", "changed card");
  await freeFrames();
  await settled();
  assert.equal(await outBy(id), 0);
  assert.deepEqual(await kindsOnBoard(), ["header"]);
  assert.equal((await cards("ready"))[0], spare);
  await app.eval("(" + readyBox + ".scrollTop = 0, true)");
  await settled();
  assert.deepEqual(await partsOf(spare), ["k-card-name", "pin", "mode"]);
  // The first card leaves the board meanwhile: the column stays where it is.
  await wheel(1500);
  const gone = await firstInView();
  await holdFrames();
  await app.click(kindBtn("compact"));
  const there = await app.eval(readyBox + ".scrollTop");
  await app.control({ order: { id: gone, performer_username: "binh.tq" }, workshop: true });
  await app.until(async () => !(await cards("ready")).includes(gone), "gone");
  await freeFrames();
  await settled();
  assert.ok(Math.abs((await app.eval(readyBox + ".scrollTop")) - there) < 400, "no jump");
  // The wheel turns before the late frames.
  await holdFrames();
  await app.click(kindBtn("full"));
  const from = await app.eval(readyBox + ".scrollTop");
  const at = await app.center('[data-col="ready"] .kanban-col-body');
  await app.page.send("Input.dispatchMouseEvent", { type: "mouseWheel", x: at.x, y: at.y, deltaX: 0, deltaY: 1500 });
  // All of it: Chrome 109 scrolls the wheel over many frames, and a card read on the way may leave the view by the rest.
  await app.until(async () => (await app.eval(readyBox + ".scrollTop")) > from + 1499, "wheel");
  const own = await firstInView();
  await freeFrames();
  await settled();
  assert.equal(await outBy(own), 0);
  assert.ok((await app.eval(readyBox + ".scrollTop")) > from + 1000, "not taken back");
});

test("cards are dragged by their header in every kind", async () => {
  await app.openBoard({ rows: 120 });
  await wide();
  for (const kind of KINDS) {
    await app.click(kindBtn(kind));
    const id = (await cards("ready"))[0];
    await dragTo(id, "done");
    await confirmed();
    await inLane(id, "done");
    assert.equal(await kindOf(id), kind);
  }
  assert.equal((await writes("/complete")).length, 3);
});

test("long names and cm\u00b2 lose nothing in a column of 240 px, in every kind", async () => {
  await app.openBoard({ rows: 60 });
  await app.page.send("Emulation.setDeviceMetricsOverride", { width: 1366, height: 768, deviceScaleFactor: 1, mobile: false });
  try {
    await app.click("#unitsBtn");
    await app.click('#sharedPopover [data-unit="cm2"]');
    await app.key("Escape");
    const [id] = await cards("ready");
    await app.control({ order: { id, ...LONG, ...LATE, area_mm2: 160e6 }, workshop: true });
    await app.until(async () => (await text(card(id) + " .k-card-cust")) === LONG.customer_name, "long names");
    assert.match(await text(card(id) + " .k-card-area"), /^1600000\.0 cm/);
    assert.equal(await app.eval("document.querySelector('[data-col=\"ready\"]').offsetWidth"), 240);
    for (const kind of KINDS) {
      await app.click(kindBtn(kind));
      const cut = await app.eval("(() => { const c = document.querySelector('" + card(id) + "'), box = c.getBoundingClientRect(); c.scrollIntoView({ block: 'nearest' });" +
        " const parts = Array.from(c.querySelectorAll('span, button, .k-card-prod > div')).filter((n) => n.getClientRects().length && !n.closest('svg'));" +
        " const hit = (a, b) => { a = a.getBoundingClientRect(); b = b.getBoundingClientRect(); return a.left < b.right - 0.5 && b.left < a.right - 0.5 && a.top < b.bottom - 0.5 && b.top < a.bottom - 0.5; };" +
        " const head = Array.from(c.querySelectorAll('.k-card-lead > span, .k-card-header button')).filter((n) => n.getClientRects().length);" +
        " return [parts.filter((n) => { const r = n.getBoundingClientRect(); return n.scrollWidth > n.clientWidth + 1 && getComputedStyle(n).display !== 'inline' || r.right > box.right || r.left < box.left; }).map((n) => n.className + ':' + n.textContent)," +
        " head.flatMap((a, i) => head.slice(i + 1).filter((b) => hit(a, b)).map((b) => a.className + ' over ' + b.className))]; })()");
      assert.deepEqual(cut, [[], []], kind);
    }
  } finally {
    await app.page.send("Emulation.clearDeviceMetricsOverride");
  }
});

test("the medium text is for the cards of the board; the week calendar keeps its sizes", async () => {
  await app.openBoard({ rows: 400 });
  const sizes = (root) => app.eval("Object.fromEntries(['.k-card-spec-primary', '.k-card-material', '.k-card-specs-line', '.k-finish-badge'].map((s) => [s, getComputedStyle(document.querySelector('" + root + " ' + s)).fontSize]))");
  assert.deepEqual(await sizes(".k-card"), { ".k-card-spec-primary": "14.5px", ".k-card-material": "14px", ".k-card-specs-line": "14px", ".k-finish-badge": "12.5px" });
  assert.deepEqual(await app.eval("['.kanban-col-title', '.k-card-ref', '.k-card-header', '.k-card-actions .btn'].map((s) => getComputedStyle(document.querySelector(s)).fontSize)"), ["13.5px", "13.5px", "12.5px", "13.5px"]);
  assert.deepEqual(await app.eval("['.pin-btn', '.mode-btn', '.k-card-actions .btn'].map((s) => document.querySelector(s).offsetHeight)"), [24, 24, 36]);
  for (const r of (await app.board()).rows) await app.control({ order: { id: r.id, post_process_names: ["Bo g\u00f3c"] } });
  await app.control({ workshop: true });
  await app.click('[data-tab="calendar"]');
  await app.click('[data-cal-mode="week"]');
  await app.until(() => app.eval("Boolean(document.querySelector('.week-item .k-finish-badge'))"), "week");
  assert.deepEqual(await sizes(".week-item"), { ".k-card-spec-primary": "12.5px", ".k-card-material": "12px", ".k-card-specs-line": "12px", ".k-finish-badge": "11px" });
  assert.equal(await app.eval("getComputedStyle(document.querySelector('.week-item .k-card-spec-primary')).whiteSpace"), "nowrap");
});

test("the toolbar fits the smallest window beside the widest sidebar with every label whole", async () => {
  await app.openBoard({ rows: 60 });
  await app.page.send("Emulation.setDeviceMetricsOverride", { width: 1024, height: 640, deviceScaleFactor: 1, mobile: false });
  try {
    assert.equal(await app.eval("import('/js/core/store.js').then((m) => m.call('PUT', m.API.uiLayout, { patch: { sidebar_width: 360 } })).then((r) => r.ok)"), true);
    await reopen(60);
    assert.ok(await app.eval("document.getElementById('tb-kanban').offsetWidth <= 664"));
    await app.click("#kanbanGroupBtn");
    await app.eval("(document.querySelectorAll('#sharedPopover .pop-item')[3].click(), true)"); // the longest name
    await app.click("#kanbanSortBtn");
    await app.eval("(document.querySelectorAll('#sharedPopover .pop-item')[1].click(), true)");
    const over = await app.eval("(() => { const bar = document.getElementById('tb-kanban'), right = bar.getBoundingClientRect().right; return Array.from(bar.querySelectorAll('button, .search-box, #kanbanGroupLabel, #kanbanSortLabel')).filter((n) => n.getClientRects().length && (n.getBoundingClientRect().right > right || n.scrollWidth > n.clientWidth + 1)).map((n) => n.id || n.className); })()");
    assert.deepEqual(over, []);
  } finally {
    await app.page.send("Emulation.clearDeviceMetricsOverride");
  }
});

// ---------- Names in the read-only panel ----------
// The values of the panel by their label; the finishes as a list.
const valuesOf = async () => {
  const keys = ["Col_Printer", "Office_Material", "Col_PostProcesses"];
  const labels = await Promise.all(keys.map((k) => tr(k)));
  return app.eval("(" + ((names) => {
    const rows = Array.from(document.querySelectorAll("#rpTabPanel .prop-row"));
    const of = (label) => rows.find((r) => r.firstChild.textContent === label);
    return { printer: of(names[0]).lastChild.textContent, material: of(names[1]).lastChild.textContent, finishes: Array.from(of(names[2]).lastChild.children).map((n) => n.textContent) };
  }) + ")(" + JSON.stringify(labels) + ")");
};
const openCard = async (id, code) => {
  await tap(card(id) + " .k-card-lead");
  await app.until(() => app.eval("Boolean(document.getElementById('rpTabPanel')) && document.getElementById('rpHeaderTitle').textContent.includes(" + JSON.stringify(code) + ")"), "detail");
};
const catalogsHere = () => app.eval("import('/js/core/store.js').then((m) => Boolean(m.store.catalogs))");
const withFinishes = async () => (await board("ready")).find((r) => r.finishes.length > 0 && r.printer && r.material);
const ownNames = (r) => ({ printer: r.printer, material: r.material, finishes: r.finishes });
const sorted = (v) => Object.assign(v, { finishes: v.finishes.slice().sort() });

test("an operator reads printer, material and finishes from the order while the catalogs are late", async () => {
  await app.page.navigate((await app.eval("location.origin")) + "/office/office2000-op-1/?rows=60&theme=light&catalogsDelay=2500");
  await app.until(() => app.eval("Boolean(document.querySelector('.k-card'))"), "cards");
  const r = await withFinishes();
  await openCard(r.id, r.code);
  assert.equal(await catalogsHere(), false, "the catalogs came too early for this test");
  assert.deepEqual(sorted(await valuesOf()), sorted(ownNames(r)));
  await app.until(catalogsHere, "catalogs");
  assert.deepEqual(sorted(await valuesOf()), sorted(ownNames(r)));
  assert.deepEqual(app.errors, []);
});

test("a retired material, printer or finish that this page does not know keeps its name; a nameless finish is never none", async () => {
  await app.openBoard({ rows: 60 });
  const r = await withFinishes();
  await app.eval("import('/js/core/store.js').then(({ store }) => { ['printers', 'materials', 'post_processes'].forEach((k) => { store.catalogs[k] = []; }); return true; })");
  await openCard(r.id, r.code);
  assert.deepEqual(sorted(await valuesOf()), sorted(ownNames(r)));
  const unknown = await tr("Office_FinishUnnamed");
  await app.control({ order: { id: r.id, post_process_ids: [98, 99], post_process_names: ["Can mo", "#99"] }, event: "orders_changed", data: { order_ids: [r.id] } });
  await app.until(async () => (await valuesOf()).finishes.includes("Can mo"), "new finishes");
  assert.deepEqual((await valuesOf()).finishes, ["Can mo", unknown]);
  await app.control({ order: { id: r.id, post_process_ids: [99], post_process_names: ["#99"] }, event: "orders_changed", data: { order_ids: [r.id] } });
  await app.until(async () => (await valuesOf()).finishes.length === 1, "one finish");
  assert.deepEqual((await valuesOf()).finishes, [unknown]);
  await app.control({ order: { id: r.id, post_process_ids: [], post_process_names: [] }, event: "orders_changed", data: { order_ids: [r.id] } });
  const none = await tr("Office_None");
  await app.until(async () => (await valuesOf()).finishes[0] === none, "really none");
});

// Without the event stream Core only says that there are new rows.
test("while Core only polls, an open panel follows every change of the order and none counts as seen", async () => {
  await app.openBoard({ rows: 60 });
  const r = await withFinishes();
  await app.control({ order: { id: r.id, seen_at: null } });
  await openCard(r.id, r.code);
  await app.until(async () => (await writes("/seen")).length === 1, "seen");
  const panel = () => app.eval("Array.from(document.querySelectorAll('#rpTabPanel input, #rpTabPanel textarea')).map((n) => n.value).join('|') + document.getElementById('rpTabPanel').textContent");
  const wave = { delivery_id: "d9", delivery_seq: 9, file_version: r.file_version, state: "received", sent_at: 1, received_at: 1, seen_at: null, seen_queued_offline: false };
  for (const [change, shown] of [[{ printer_name: "May khac" }, "May khac"], [{ material_name: "Vat lieu khac" }, "Vat lieu khac"], [{ quantity: 7531 }, "7531"],
    [{ post_process_ids: [98], post_process_names: ["Can mo"] }, "Can mo"], [{ my_delivery: wave, note: "dot giao moi" }, "dot giao moi"]]) {
    await app.control({ order: Object.assign({ id: r.id }, change), workshop: true });
    await app.until(async () => (await panel()).includes(shown), shown);
  }
  await app.click('[data-tab="calendar"]'); // another view is not another opening, the card is
  await app.until(() => app.eval("Boolean(document.querySelector('.cal-day.today'))"), "calendar");
  await app.click('[data-tab="kanban"]');
  assert.equal((await writes("/seen")).length, 1);
  await tap(card(r.id) + " .k-card-lead");
  await app.until(async () => (await writes("/seen")).length === 2, "opened again");
  assert.equal((await writes("/seen"))[1].body.delivery_id, "d9");
  // The calendar reads rows of its own.
  await app.click('[data-tab="calendar"]');
  await app.until(() => app.eval("Boolean(document.querySelector('.cal-day.today'))"), "calendar");
  const open = await app.eval("import('/js/core/store.js').then(async ({ call, API }) => { const rows = (await call('GET', API.orders)).data.rows; return rows.find((x) => document.getElementById('rpHeaderTitle').textContent.includes(x.code)).id; })");
  await app.eval("import('/js/core/store.js').then(({ store }) => { store.rows = []; return true; })"); // an order the board does not hold
  const before = (await writes("/seen")).length;
  await app.control({ order: { id: open, note: "tu lich" }, event: "local.refresh", data: { scope: "orders", generation: 987654 } });
  await app.until(async () => (await panel()).includes("tu lich"), "calendar follows");
  assert.equal((await writes("/seen")).length, before);
});

const reads = (id) => app.eval("performance.getEntriesByType('resource').filter((e) => e.name.endsWith('/local/api/orders/" + id + "')).length");

test("while Core only polls, an order given to somebody else leaves the panel, also when the first look failed", async () => {
  await app.openBoard({ rows: 60 });
  const r = (await board("ready"))[0];
  await openCard(r.id, r.code);
  const before = await reads(r.id);
  await app.control({ order: { id: r.id, performer_username: "khac" }, faults: { [r.id]: { status: 503, error_code: "server_unavailable" } }, workshop: true });
  await app.until(async () => (await reads(r.id)) > before, "first look");
  assert.equal(await app.eval("Boolean(document.getElementById('rpTabPanel'))"), true);
  await app.control({ faults: { [r.id]: { status: 403, error_code: "forbidden_role" } }, workshop: true });
  await app.until(() => app.eval("!document.getElementById('rpTabPanel')"), "panel lets go");
});

test("an open order that the board never had is not read again with every load of the board", async () => {
  await app.openBoard({ rows: 60 });
  const all = (await board("ready")).map((r) => r.id);
  await app.openBoard({ rows: 60, cards: 5 });
  const held = (await app.board()).rows.map((r) => r.id);
  const id = all.find((x) => !held.includes(x));
  const today = await app.eval("import('/js/core/store.js').then(({ store }) => Date.parse(store.todayIso + 'T15:00:00+07:00') / 1000)");
  await app.control({ order: { id, performer_username: (await app.board()).rows[0].performer_username, expected_delivery_at: today, seen_at: null } }); // the board does not hear of it, the calendar reads later
  await app.click('[data-tab="calendar"]');
  await app.click('#calAgendaTbody [data-oid="' + id + '"]');
  await app.until(() => app.eval("Boolean(document.getElementById('rpTabPanel'))"), "detail");
  await app.until(async () => (await writes("/seen")).length === 1, "seen");
  await new Promise((r) => setTimeout(r, 200)); // the panel reads once more after its mark
  await app.control({ order: { id, performer_username: "khac" } });
  const before = await reads(id);
  const loads = async () => (await app.control({})).loads.filter((l) => l.endsWith("/workshop/board")).length;
  for (const generation of [987654, 987655]) {
    const was = await loads();
    await app.control({ event: "local.refresh", data: { scope: "workshop", generation } });
    await app.until(async () => (await loads()) > was, "board");
    await new Promise((r) => setTimeout(r, 200));
  }
  assert.equal(await reads(id), before);
});

test("a finish without a name is said in words on its card, as in the panel", async () => {
  await app.openBoard({ rows: 60 });
  const r = await withFinishes();
  const at = (await app.eval("import('/js/core/store.js').then(({ store }) => Date.parse(store.todayIso + 'T15:00:00+07:00') / 1000)"));
  await app.control({ order: { id: r.id, post_process_ids: [98, 99], post_process_names: ["Can mo", "#99"], expected_delivery_at: at }, workshop: true });
  const names = ["Can mo", await tr("Office_FinishUnnamed")];
  const badges = (sel) => app.eval("Array.from(document.querySelectorAll(" + JSON.stringify(sel + " .k-finish-badge") + ")).map((n) => n.textContent)");
  await app.until(async () => (await badges(card(r.id))).includes("Can mo"), "card");
  assert.deepEqual(await badges(card(r.id)), names);
});

test("the catalogs are read again after a reconnect, and the open panel shows what they brought", async () => {
  await app.openBoard({ rows: 60 });
  const r = await withFinishes();
  await app.control({ order: { id: r.id, post_process_ids: [1], post_process_names: ["#1"] }, workshop: true });
  const name = await app.eval("import('/js/core/store.js').then(({ store }) => { const n = store.catalogs.post_processes.find((x) => x.id === 1).name; store.catalogs.post_processes = []; return n; })");
  await openCard(r.id, r.code);
  assert.deepEqual((await valuesOf()).finishes, [await tr("Office_FinishUnnamed")]);
  await app.control({ drop_streams: true });
  await app.until(async () => (await valuesOf()).finishes[0] === name, "name after the reconnect");
});

test("an operator gets none of the checks of the office", async () => {
  await app.openBoard({ rows: 60 });
  const r = await withFinishes();
  await app.control({ order: { id: r.id, width_mm: 9000, height_mm: 9000, length_mm: 9000, received_date: "2026-12-16", expected_delivery_at: Date.parse("2026-12-10T10:00:00+07:00") / 1000 }, workshop: true });
  await openCard(r.id, r.code);
  assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('#rpContent .pw-err, #rpContent [id$=Err]')).filter((n) => n.textContent).map((n) => n.id)"), []);
});
