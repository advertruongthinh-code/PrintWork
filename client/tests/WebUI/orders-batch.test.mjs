// Batch bar on the QA harness: what is sent, a result per row, and which orders stay selected.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

const rows = async () => (await app.orders()).rows;
const batches = async () => (await app.control({})).writes.filter((w) => w.path.includes("/batch/"));
const confirmDialog = async () => {
  await app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement)"), "confirm");
  await app.click("#pwConfirmCard .btn-primary, #pwConfirmCard .btn-danger");
};
const sentBatches = (n) => app.until(async () => { const b = await batches(); return b.length === n ? b : null; }, n + " batch requests");
const selected = () => app.eval("Number(document.getElementById('exportOrdersBadge').textContent)");
const toast = () => app.eval("document.getElementById('toastMsg').textContent");
// Filter to one status, then select everything shown.
const pick = async (status) => {
  if (await app.eval("!document.getElementById('ordersSearchClear').classList.contains('hidden')")) await app.click("#ordersSearchClear");
  await app.click("#ordersSearch");
  await app.type("trang_thai:" + status);
  await app.key("Enter");
  await app.eval("(document.getElementById('ordersTableWrap').focus(), true)");
  await app.key("ArrowDown");
  await app.key("a", { ctrl: true });
};
// The generated drafts have no operator, so the server would refuse to publish them.
const fillDrafts = async () => {
  await app.control({ fill_drafts: true, event: "local.refresh", data: { scope: "orders", generation: 40 } });
  await app.until(() => app.eval("import('/js/core/store.js').then(({ store }) => store.rows.some((r) => r.status === 'draft' && r.performer === 'An'))"), "drafts filled");
};
const state = async (action) => { await app.click("#ordBatchStateBtn"); await app.click('#sharedPopover [data-batch="' + action + '"]'); };

test("publish goes out in chunks of 50 and clears the selection", async () => {
  await app.open({ rows: 600 });
  await fillDrafts();
  await pick("draft");
  assert.equal(await selected(), 120);
  await app.click("#ordBatchPublishBtn"); // no question
  const sent = await sentBatches(3);
  assert.deepEqual(sent.map((w) => [w.path.split("/").pop(), w.body.items.length]), [["publish", 50], ["publish", 50], ["publish", 20]]);
  await app.until(async () => (await selected()) === 0, "selection cleared");
  assert.equal(await toast(), "\u0110\u00e3 ph\u00e1t h\u00e0nh 120 l\u1ec7nh");
  assert.equal((await rows()).filter((r) => r.status === "draft").length, 0);
});

test("complete: a 200 with a conflict inside keeps just that row selected and names it", async () => {
  await app.open({ rows: 200 });
  await pick("sync");
  const mine = (await rows()).filter((r) => r.status === "sync");
  await app.control({ order: { id: mine[3].id, note: "changed elsewhere" } });
  await state("complete");
  await confirmDialog();
  const [sent] = await sentBatches(1);
  assert.equal(sent.body.reason_code, "data_entry_correction");
  await app.until(() => app.eval("document.querySelectorAll('#sharedPopover [data-batch-result=\"failed\"]').length === 1"), "result list");
  assert.ok((await app.eval("document.querySelector('#sharedPopover [data-batch-result=\"failed\"]').textContent")).startsWith(mine[3].code));
  assert.equal(await app.eval("document.querySelectorAll('#sharedPopover [data-batch-result=\"ok\"]').length"), mine.length - 1);
  await app.until(async () => (await selected()) === 1, "one row left");
  assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr.selected')).map((tr) => Number(tr.dataset.id))"), [mine[3].id]);
});

test("a manager completes a batch at once", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  await pick("ready");
  await state("complete");
  const [sent] = await sentBatches(1);
  assert.deepEqual([sent.path.split("/").pop(), sent.body.reason_code], ["complete", null]);
  assert.equal(await app.eval("document.getElementById('pwConfirmModal').classList.contains('hidden')"), true);
  await app.until(async () => (await toast()) === "\u0110\u00e3 ho\u00e0n th\u00e0nh 12 l\u1ec7nh", "said");
});

test("no answer: nothing more is sent and the rows stay selected", async () => {
  await app.open({ rows: 600 });
  await fillDrafts();
  await pick("draft");
  await app.control({ faults: { batch: 2 } }); // the second batch request fails
  await app.click("#ordBatchPublishBtn"); // no question
  await app.until(() => app.eval("document.querySelectorAll('#sharedPopover [data-batch-result=\"pending\"]').length === 70"), "pending rows");
  assert.equal((await batches()).length, 2);
  assert.equal(await selected(), 70);
});

test("assign an operator from the list; change printer lists the active printers", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  await fillDrafts();
  await pick("draft");
  await app.click("#ordBatchPerformerBtn");
  assert.equal(await app.eval("Boolean(document.querySelector('#sharedPopover input'))"), false); // a plain list, as in the mockup
  const pickedName = await app.eval("(() => { const b = document.querySelector('#sharedPopover [data-pick]'); return [b.dataset.pick, b.textContent]; })()");
  await app.click("#sharedPopover [data-pick]");
  await confirmDialog();
  const [sent] = await sentBatches(1);
  assert.equal(sent.path.split("/").pop(), "patch-fields");
  assert.deepEqual([sent.body.performer_username, sent.body.performer_display_name, sent.body.reason_code], [...pickedName, null]);
  await app.until(() => app.eval("document.getElementById('toastMsg').textContent !== ''"), "first batch done"); // an old pair does not stop the other fields, so no list
  await pick("ready");
  await app.until(() => app.eval("(() => { const b = document.getElementById('ordBatchPrinterBtn'); return Boolean(b) && !b.disabled; })()"), "bar of the second selection");
  await app.click("#ordBatchPrinterBtn");
  assert.equal(await app.eval("document.querySelectorAll('#sharedPopover [data-pick]').length"), 4);
  await app.click('#sharedPopover [data-pick="4"]');
  await confirmDialog();
  assert.equal((await sentBatches(2))[1].body.printer_id, 4);
});

test("a result that comes after the user went on leaves the focus and the typing alone", async () => {
  await app.open({ rows: 60 });
  await fillDrafts();
  await pick("draft");
  await app.control({ faults: { batch: 1 } }); // the only request fails, so there is a list to show
  let held = null;
  app.page.on("Fetch.requestPaused", (p) => { held = p.requestId; });
  await app.page.send("Fetch.enable", { patterns: [{ urlPattern: "*/batch/publish" }] });
  try {
    await app.click("#ordBatchPublishBtn");
    await app.until(() => held, "the request under way");
    await app.click("#ordersSearch");
    await app.type("khach");
    await app.page.send("Fetch.continueRequest", { requestId: held });
    await app.until(() => app.eval("document.querySelectorAll('#sharedPopover [data-batch-result]').length > 0"), "result list");
    await app.key("x"); // a real key: Input.insertText reaches the field also without the focus
    assert.deepEqual(await app.eval("[document.activeElement.id, document.getElementById('ordersSearch').value]"), ["ordersSearch", "khachx"]);
  } finally { await app.page.send("Fetch.disable"); }
});

test("a result that comes while the focus is on the table again leaves it there, and Ctrl+A selects every row", async () => {
  await app.open({ rows: 60 });
  await fillDrafts();
  await pick("draft");
  await app.control({ faults: { batch: 1 } }); // the only request fails, so there is a list to show
  let held = null;
  app.page.on("Fetch.requestPaused", (p) => { held = p.requestId; });
  await app.page.send("Fetch.enable", { patterns: [{ urlPattern: "*/batch/publish" }] });
  try {
    await app.click("#ordBatchPublishBtn");
    await app.until(() => held, "the request under way");
    await app.key("Escape");
    await app.click("#ordersSearchClear");
    await app.eval("(document.getElementById('ordersTableWrap').focus(), true)");
    await app.page.send("Fetch.continueRequest", { requestId: held });
    await app.until(() => app.eval("document.querySelectorAll('#sharedPopover [data-batch-result]').length > 0"), "result list");
    assert.equal(await app.eval("document.activeElement.id"), "ordersTableWrap");
    await app.key("a", { ctrl: true });
    assert.equal(await selected(), 60);
  } finally { await app.page.send("Fetch.disable"); }
});

const SAID = { cancel: "\u0110\u00e3 h\u1ee7y 12 l\u1ec7nh", "delete-drafts": "\u0110\u00e3 x\u00f3a 24 l\u1ec7nh nh\u00e1p" };
test("duplicate, cancel, soft delete and delete drafts reach their own routes", async () => {
  await app.open({ rows: 60 });
  for (const [status, action, delta] of [["draft", "duplicate", 12], ["ready", "cancel", 0], ["cancelled", "soft-delete", -24], ["draft", "delete-drafts", -24]]) {
    const count = (await rows()).length;
    const n = (await batches()).length;
    await pick(status);
    await state(action);
    await confirmDialog();
    const sent = await sentBatches(n + 1);
    assert.equal(sent[n].path.split("/").pop(), action);
    await app.until(async () => (await rows()).length === count + delta, action + " applied");
    if (SAID[action]) await app.until(async () => (await toast()) === SAID[action], action + " said");
    await app.until(async () => (await selected()) === 0, action + " selection");
  }
});

const T = (key, ...args) => app.eval("import('/js/core/store.js').then((m) => m.t(" + [key, ...args].map((x) => JSON.stringify(x)).join() + "))");
const question = () => app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement) && document.getElementById('pwConfirmMsg').textContent"), "question");
const failedLines = () => app.eval("Array.from(document.querySelectorAll('#sharedPopover [data-batch-result=failed]'), (n) => [n.firstChild.textContent, n.lastChild.textContent])");

test("published orders of every status are deleted together, the question counts the ones to cancel, drafts are held back by name", async () => {
  await app.open({ rows: 60 });
  const all = await rows();
  const drafts = all.filter((r) => r.status === "draft");
  const uncancelled = all.filter((r) => r.status !== "draft" && r.status !== "cancelled").length;
  await app.eval("(document.getElementById('ordersTableWrap').focus(), true)");
  await app.key("a", { ctrl: true });
  await app.click("#ordBatchStateBtn");
  assert.equal(await app.eval("document.querySelector('#sharedPopover [data-batch=\"soft-delete\"] .pop-item-count').textContent"), String(60 - drafts.length));
  await app.click('#sharedPopover [data-batch="soft-delete"]');
  assert.equal(await question(), (await T("Office_AskSoftDeleteManyOpenFormat", 60 - drafts.length, uncancelled)) + " " + (await T("Office_DeleteDraftsSkipped", drafts.length)));
  assert.equal(await app.eval("Boolean(document.querySelector('#pwConfirmCard .confirm-reason-pick'))"), true); // a coordinator owes a reason
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(async () => (await failedLines()).length === drafts.length, "held drafts named");
  const [sent] = await sentBatches(1);
  assert.deepEqual([sent.path.split("/").pop(), sent.body.cancel_first, Boolean(sent.body.reason_code)], ["soft-delete", true, true]);
  assert.equal(sent.body.items.some((i) => drafts.some((d) => d.id === i.id)), false);
  assert.deepEqual((await failedLines()).sort(), (await Promise.all(drafts.map(async (d) => [d.code, await T("Office_DeleteDraftHeld")]))).sort());
  assert.deepEqual((await rows()).map((r) => r.id).sort(), drafts.map((r) => r.id).sort());
  await app.until(async () => (await selected()) === drafts.length, "the drafts stay selected");
  // The server alerts whoever deleted them too: this page knows its own change.
  await new Promise((r) => setTimeout(r, 300));
  assert.equal(await app.eval("Boolean(document.querySelector('[data-notice=alerts]'))"), false);
  // Drafts alone have only their own delete.
  await app.key("Escape");
  await app.click("#ordBatchStateBtn");
  assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('#sharedPopover [data-batch$=delete], #sharedPopover [data-batch=delete-drafts]'), (n) => n.dataset.batch)"), ["delete-drafts"]);
});

test("a batch of cancelled orders is deleted without asking the server to cancel anything", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  await pick("cancelled");
  await state("soft-delete");
  assert.equal(await question(), await T("Office_AskSoftDeleteManyFormat", 12));
  await app.click("#pwConfirmCard .btn-danger");
  assert.equal("cancel_first" in (await sentBatches(1))[0].body, false);
});

test("an order cancelled in the question and reopened meanwhile is kept and named, the rest is deleted", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  await pick("ready,cancelled");
  const [reopened] = (await rows()).filter((r) => r.status === "cancelled");
  await state("soft-delete");
  assert.equal(await question(), await T("Office_AskSoftDeleteManyOpenFormat", 24, 12));
  await app.control({ order: { id: reopened.id, status: "pending" }, event: "local.refresh", data: { scope: "orders", generation: 77 } });
  await app.until(() => app.eval("import('/js/core/store.js').then((m) => m.store.rows.find((r) => r.id === " + reopened.id + ").status !== 'cancelled')"), "the table knows");
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(async () => (await failedLines()).length === 1, "one refused");
  const [sent] = await sentBatches(1);
  assert.deepEqual([sent.body.cancel_first, sent.body.items.find((i) => i.id === reopened.id).expected_revision], [true, reopened.revision]);
  assert.deepEqual(await failedLines(), [[reopened.code, await T("Err_revision_conflict")]]);
  assert.equal((await rows()).length, 37);
  assert.equal((await rows()).some((r) => r.id === reopened.id), true);
});

test("a selection made while a batch runs is kept, only the confirmed orders leave it", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  const row = (i) => "#ordersTbody tr[data-row-idx='" + i + "']";
  const ids = () => app.eval("Array.from(document.querySelectorAll('#ordersTbody tr.selected'), (n) => Number(n.dataset.id))");
  const at = (i) => app.eval("Number(document.querySelector(\"" + row(i) + "\").dataset.id)");
  const hold = () => app.eval("(() => { const run = window.fetch; window.fetch = async (url, o) => { if (String(url).includes('/batch/')) { window.fetch = run; await new Promise((r) => { window.release = r; }); } return run(url, o); }; return true; })()");
  await app.click(row(0));
  await app.click(row(1), { ctrl: true });
  await app.click(row(2), { ctrl: true });
  const [first, other] = [await at(0), await at(5)];
  await hold();
  await state("duplicate");
  await confirmDialog();
  await app.until(() => app.eval("Boolean(window.release)"), "running");
  await app.click(row(5));
  await app.click(row(0), { ctrl: true });
  assert.deepEqual((await ids()).sort(), [first, other].sort());
  await app.eval("(window.release(), true)");
  await app.until(async () => (await rows()).length === 63, "duplicated");
  await app.until(async () => (await ids()).join() === String(other), "the new choice stays, without the confirmed order");
});

const picked = () => app.eval("Array.from(document.querySelectorAll('#ordersTbody tr.selected'), (n) => Number(n.dataset.id)).sort((a, b) => a - b)");
const pickIds = async (ids) => { for (let i = 0; i < ids.length; i++) await app.click('#ordersTbody tr[data-id="' + ids[i] + '"] td[data-col-key="customer"]', { ctrl: i > 0 }); };
const barOff = () => app.eval("['Publish', 'Performer', 'Printer', 'State'].map((k) => document.getElementById('ordBatch' + k + 'Btn').disabled)");

test("completed orders stay selected, and nothing can be sent again before the table has their new state", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  const shown = await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]'), (n) => Number(n.dataset.id)).slice(0, 12)");
  const two = (await rows()).filter((r) => r.status === "ready" && shown.includes(r.id)).slice(0, 2).map((r) => r.id).sort((a, b) => a - b);
  assert.equal(two.length, 2);
  await pickIds(two);
  // Every read of the orders waits, so the table still shows the old state.
  await app.eval("(() => { const run = window.fetch; const gate = new Promise((r) => { window.release = r; }); window.fetch = async (url, o) => { if (/api\\/(orders|order-statistics)(\\?|$)/.test(String(url))) await gate; return run(url, o); }; return true; })()");
  await state("complete");
  await app.until(async () => (await toast()) === "\u0110\u00e3 ho\u00e0n th\u00e0nh 2 l\u1ec7nh", "said");
  assert.deepEqual([await picked(), await barOff()], [two, [true, true, true, true]]);
  const box = await app.eval("(() => { const r = document.getElementById('ordBatchStateBtn').getBoundingClientRect(); return { x: r.left + r.width / 2, y: r.top + r.height / 2 }; })()");
  await app.mouse("mouseMoved", { x: box.x, y: box.y - 200 });
  await app.mouse("mouseMoved", box);
  await app.until(async () => app.eval("(() => { const n = document.getElementById('pwTooltip'); return n.style.display === 'block' && n.textContent === " + JSON.stringify(await T("Office_Loading")) + "; })()"), "the greyed button says why");
  await app.eval("(window.release(), true)");
  await app.until(async () => (await barOff())[3] === false, "the new state");
  assert.deepEqual([await picked(), await barOff()], [two, [true, true, true, false]]); // a completed order is reopened first
  await app.click("#ordBatchStateBtn");
  assert.deepEqual(await app.eval("['complete', 'reopen'].map((a) => Boolean(document.querySelector('#sharedPopover [data-batch=' + a + ']')))"), [false, true]);
  assert.equal(await app.eval("document.querySelectorAll('#sharedPopover .pop-item-count').length"), 0); // a count only where some orders are left out
  assert.equal(await app.eval("document.querySelectorAll('#rpContent .badge-done').length"), 2);
  assert.equal((await batches()).length, 1);
});

test("orders completed in one tab cannot be sent again from the other before it has their new state", async () => {
  await app.open({ rows: 200, actor: "mgr-1" });
  await app.click('[data-tab="calendar"]');
  const due = await app.until(async () => { const n = await app.eval("Array.from(document.querySelectorAll('#calAgendaTbody tr[data-oid]'), (n) => Number(n.dataset.oid))"); return n.length > 1 && n; }, "agenda");
  const two = (await rows()).filter((r) => ["ready", "sync"].includes(r.status) && due.includes(r.id)).slice(0, 2);
  assert.equal(two.length, 2);
  await app.click('[data-tab="orders"]');
  await app.click("#ordersSearch");
  await app.type("ma_lenh:" + two.map((r) => r.code).join());
  await app.key("Enter");
  await app.eval("(document.getElementById('ordersTableWrap').focus(), true)");
  await app.key("ArrowDown");
  await app.key("a", { ctrl: true });
  await app.until(async () => (await selected()) === 2, "both selected");
  await app.eval("(() => { const run = window.fetch; const gate = new Promise((r) => { window.release = r; }); window.fetch = async (url, o) => { if (/api\\/(orders|order-statistics)(\\?|$)/.test(String(url))) await gate; return run(url, o); }; return true; })()");
  await state("complete");
  await app.until(async () => (await toast()) === "\u0110\u00e3 ho\u00e0n th\u00e0nh 2 l\u1ec7nh", "said");
  await app.click('[data-tab="calendar"]');
  const off = () => app.eval("(() => { const b = document.querySelector('#calBatchActions #ordBatchStateBtn'); return b && String(b.disabled); })()");
  assert.equal(await app.until(off, "bar of the agenda"), "true");
  await app.eval("(window.release(), true)");
  await app.until(async () => (await off()) === "false", "the new state");
});

test("when some orders fail only those stay selected", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  const shown = await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]'), (n) => Number(n.dataset.id)).slice(0, 12)");
  const of = async (status) => (await rows()).filter((r) => r.status === status && shown.includes(r.id)).map((r) => r.id);
  const ready = (await of("ready")).slice(0, 2);
  await pickIds([...ready, (await of("draft"))[0]]); // the draft takes no part in it
  await app.control({ order: { id: ready[1], note: "changed elsewhere" } });
  await state("complete");
  await app.until(async () => (await failedLines()).length === 1, "one refused");
  await app.until(async () => (await picked()).join() === String(ready[1]), "the failed one alone");
});

const dup = (n) => "document.querySelectorAll('[data-notice^=dup-op]').length === " + n;
const batchOf = (id, status, ids, last_error) => ({ batch_op_id: id, status, created_at_ms: Date.parse("2026-12-16T09:00:00+07:00"), source_order_ids: ids, last_error: last_error || null, retry_count: 1 });

test("duplicate batches without a result show above the table; only an uncertain one can be dropped", async () => {
  await app.open({ rows: 60 });
  await app.control({ duplicates: [batchOf("op-1", "uncertain", [1, 2], "deployment_mismatch"), batchOf("op-2", "pending", [3])], event: "duplicates", data: { succeeded: [], failed: [], last_error: "server_unreachable" } });
  await app.until(() => app.eval(dup(1) + " && Boolean(document.querySelector('[data-notice=dup-pending]'))"), "banner");
  assert.equal(await app.eval("Boolean(document.querySelector('[data-notice=dup-result]'))"), false); // still waiting, not refused
  assert.equal(await app.eval("document.querySelectorAll('[data-notice=dup-pending] button').length"), 0);
  await app.click("[data-notice=dup-op-1] button");
  await confirmDialog();
  await app.until(() => app.eval(dup(0)), "dropped");
  assert.equal(await app.eval("Boolean(document.querySelector('[data-notice=dup-pending]'))"), true);
});

test("duplicating orders of a waiting batch needs a second, explicit yes", async () => {
  await app.open({ rows: 60 });
  await fillDrafts();
  await pick("draft");
  const n = (await rows()).length;
  await app.control({ duplicates: [batchOf("op-1", "pending", [(await rows()).find((r) => r.status === "draft").id])] });
  const message = () => app.eval("document.getElementById('pwConfirmMsg') && document.getElementById('pwConfirmMsg').textContent");
  for (const yes of [false, true]) {
    const before = (await batches()).length;
    await state("duplicate");
    const first = await app.until(message, "first question");
    await app.click("#pwConfirmCard .btn-primary");
    await app.until(async () => { const m = await message(); return m && m !== first && app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement)"); }, "second question");
    assert.equal((await batches()).length, before + 1);
    if (!yes) {
      await app.key("Escape");
      await app.until(() => app.eval("document.querySelectorAll('#sharedPopover [data-batch-result=failed]').length === 12"), "refused");
      assert.equal((await rows()).length, n);
      await app.key("Escape");
      continue;
    }
    await app.click("#pwConfirmCard .btn-danger");
    const sent = await sentBatches(before + 2);
    assert.deepEqual(sent.slice(-2).map((w) => w.body.allow_repeat), [undefined, true]);
    await app.until(async () => (await rows()).length === n + 12, "duplicated");
  }
});

test("a replayed batch names the orders that failed and why; a refused one gives its reason", async () => {
  await app.open({ rows: 60 });
  const result = () => app.eval("document.querySelector('[data-notice=dup-result]') && document.querySelector('[data-notice=dup-result]').textContent");
  await app.control({ event: "duplicates", data: { succeeded: [{ id: 90, source_id: 1 }], failed: [{ id: 2, code: "PW-2026-000002", error_code: "revision_conflict" }], last_error: null } });
  assert.match(await app.until(result, "failed replay"), /PW-2026-000002: \S/);
  await app.click("[data-notice=dup-result] button");
  assert.equal(await result(), null);
  await app.control({ event: "duplicates", data: { succeeded: [], failed: [], last_error: "batch_payload_mismatch" } });
  await app.until(result, "refused batch");
});

test("after a reload the batch bar sends the revisions now on screen", async () => {
  await app.open({ rows: 60 });
  await fillDrafts();
  await pick("draft");
  const one = (await rows()).find((r) => r.status === "draft");
  await app.control({ order: { id: one.id, customer_name: "Khach moi doi" }, event: "local.refresh", data: { scope: "orders", generation: 99 } });
  await app.until(() => app.eval("document.getElementById('ordersTbody').textContent.includes('Khach moi doi')"), "reloaded");
  await app.click("#ordBatchPublishBtn"); // no question
  const [sent] = await sentBatches(1);
  assert.equal(sent.body.items.find((i) => i.id === one.id).expected_revision, one.revision + 1);
  await app.until(async () => (await selected()) === 0, "all published");
});

test("an unreadable list of waiting batches is shown and keeps duplicating closed until it reads again", async () => {
  await app.open({ rows: 60 });
  await app.control({ faults: { unreadable: true }, event: "duplicates", data: { succeeded: [], failed: [], last_error: "duplicate_pending_unreadable" } });
  await app.until(() => app.eval("Boolean(document.querySelector('[data-notice=dup-unreadable]'))"), "unreadable");
  await fillDrafts();
  await pick("draft");
  const closed = async () => { await app.click("#ordBatchStateBtn"); const off = await app.eval("document.querySelector('#sharedPopover [data-batch=duplicate]').disabled"); await app.key("Escape"); return off; };
  assert.equal(await closed(), true);
  await app.control({ faults: {} });
  await app.click("[data-notice=dup-unreadable] button");
  await app.until(() => app.eval("!document.querySelector('[data-notice=dup-unreadable]')"), "readable");
  assert.equal(await closed(), false);
});

test("a reload leaves the buttons of the batch bar in place", async () => {
  await app.open({ rows: 60 });
  await pick("ready");
  await app.eval("(window.qaButton = document.getElementById('ordBatchStateBtn'), true)");
  await app.control({ order: { id: (await rows()).find((r) => r.status === "ready").id, customer_name: "Khach moi doi" }, event: "local.refresh", data: { scope: "orders", generation: 91 } });
  await app.until(() => app.eval("document.getElementById('ordersTbody').textContent.includes('Khach moi doi')"), "reloaded");
  assert.equal(await app.eval("window.qaButton === document.getElementById('ordBatchStateBtn')"), true);
});

test("another view can bring its own rows, result anchor and no compact group", async () => {
  await app.open({ rows: 20 });
  await app.eval(`(async () => {
    const { createBatchBar } = await import("/js/views/orders-batch.js");
    const { store } = await import("/js/core/store.js");
    const host = document.createElement("div");
    host.innerHTML = '<div id="otherBar"></div><div id="otherAnchor"></div>';
    document.body.appendChild(host);
    const [bar, anchor] = host.children;
    Object.entries({ position: "fixed", left: "400px", top: "60px", width: "60px", height: "20px" }).forEach(([k, v]) => anchor.style.setProperty(k, v)); // the page's CSP drops style attributes
    // A row the Orders table does not hold, and a draft that cannot be published, so the result list opens without a request.
    const base = Object.assign({}, store.rows[0], { status: "draft", customer: "" });
    const rows = [Object.assign({}, base, { id: 990001, code: "PW-OTHER-1" }), Object.assign({}, base, { id: 990002, code: "PW-OTHER-2" })];
    const table = { selected: [990001, 990002], select() {} };
    const other = createBatchBar({ bar, anchor, rows: () => rows, table, wrap: anchor, reload() {}, isManager: () => true, locked: () => false });
    other.render(table.selected);
    bar.querySelector("#ordBatchPublishBtn").click();
    return true;
  })()`);
  await app.until(() => app.eval("document.querySelectorAll('#sharedPopover [data-batch-result=\"failed\"]').length === 2"), "result list");
  const got = await app.eval(`(() => {
    const pop = document.getElementById("sharedPopover").getBoundingClientRect();
    return { codes: Array.from(document.querySelectorAll("#sharedPopover [data-batch-result] .num"), (n) => n.textContent), top: Math.round(pop.top),
      compact: document.getElementById("ordersLeftActions").classList.contains("is-compact-for-batch") };
  })()`);
  assert.deepEqual(got.codes, ["PW-OTHER-1", "PW-OTHER-2"]);
  assert.ok(got.top < 200, "opens at its own anchor: " + got.top);
  assert.equal(got.compact, false);
});

test("leaving Orders empties its batch bar, so the calendar's buttons are the only ones, and coming back draws it again", async () => {
  await app.open({ rows: 200, actor: "mgr-1" });
  await pick("draft");
  const n = await selected();
  assert.ok(n > 1);
  await app.click('[data-tab="calendar"]');
  await app.until(() => app.eval("document.querySelectorAll('#calAgendaTbody tr[data-oid]').length > 1"), "month");
  await app.until(() => app.eval("document.querySelectorAll('#ordersBatchActions button').length === 0"), "bar emptied");
  await app.eval("(document.getElementById('agendaList').focus(), true)");
  await app.key("a", { ctrl: true });
  await app.until(() => app.eval("document.querySelectorAll('#calBatchActions button').length > 2"), "calendar bar");
  assert.equal(await app.eval("document.querySelectorAll('#ordBatchPerformerBtn').length"), 1);
  await app.click('[data-tab="orders"]');
  await app.until(() => app.eval("document.querySelectorAll('#ordersBatchActions button').length > 2"), "bar back");
  assert.equal(await selected(), n);
});

test("the operators offered for a batch include one known only to the view that owns the bar", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  const offered = await app.eval(`(async () => {
    const { createBatchBar } = await import("/js/views/orders-batch.js");
    const { store } = await import("/js/core/store.js");
    const rows = store.rows.filter((r) => r.status === "draft").slice(0, 2).map((r) => Object.assign({}, r));
    Object.assign(rows[0], { performer_username: "only.here", performer: "Only Here" });
    const bar = document.body.appendChild(document.createElement("div"));
    createBatchBar({ bar, table: { selected: [], select() {} }, wrap: document.body, rows: () => rows, reload() {}, isManager: () => true, locked: () => false }).render(rows.map((r) => r.id));
    bar.querySelector("#ordBatchPerformerBtn").click();
    const known = store.rows.find((r) => r.performer_username).performer;
    return [["Only Here", known].map((x) => document.getElementById("sharedPopover").textContent.includes(x)), store.rows.some((r) => r.performer_username === "only.here")];
  })()`);
  assert.deepEqual(offered, [[true, true], false]);
});
