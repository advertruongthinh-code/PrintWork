// Batch bar on the QA harness: what is sent, a result per row, and only confirmed rows lose their selection.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

const rows = async () => (await app.orders()).rows;
const batches = async () => (await app.control({})).writes.filter((w) => w.path.includes("/batch/"));
const confirmDialog = async () => {
  await app.until(() => app.eval("!document.getElementById('pwConfirmModal').classList.contains('hidden')"), "confirm");
  await app.click("#pwConfirmCard .btn-primary, #pwConfirmCard .btn-danger");
};
const sentBatches = (n) => app.until(async () => { const b = await batches(); return b.length === n ? b : null; }, n + " batch requests");
const selected = () => app.eval("Number(document.getElementById('exportOrdersBadge').textContent)");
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
const state = async (action) => { await app.click("#ordBatchStateBtn"); await app.click('#sharedPopover [data-batch="' + action + '"]'); };

test("publish goes out in chunks of 50 and clears the selection", async () => {
  await app.open({ rows: 600 });
  await pick("draft");
  assert.equal(await selected(), 120);
  await app.click("#ordBatchPublishBtn");
  await confirmDialog();
  const sent = await sentBatches(3);
  assert.deepEqual(sent.map((w) => [w.path.split("/").pop(), w.body.items.length]), [["publish", 50], ["publish", 50], ["publish", 20]]);
  await app.until(async () => (await selected()) === 0, "selection cleared");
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
  assert.equal(sent.body.reason_code, "late_completion_cover");
  await app.until(() => app.eval("document.querySelectorAll('#sharedPopover [data-batch-result=\"failed\"]').length === 1"), "result list");
  assert.ok((await app.eval("document.querySelector('#sharedPopover [data-batch-result=\"failed\"]').textContent")).startsWith(mine[3].code));
  assert.equal(await app.eval("document.querySelectorAll('#sharedPopover [data-batch-result=\"ok\"]').length"), mine.length - 1);
  await app.until(async () => (await selected()) === 1, "one row left");
  assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr.selected')).map((tr) => Number(tr.dataset.id))"), [mine[3].id]);
});

test("no answer: nothing more is sent and the rows stay selected", async () => {
  await app.open({ rows: 600 });
  await pick("draft");
  await app.control({ faults: { batch: 2 } }); // the second batch request fails
  await app.click("#ordBatchPublishBtn");
  await confirmDialog();
  await app.until(() => app.eval("document.querySelectorAll('#sharedPopover [data-batch-result=\"pending\"]').length === 70"), "pending rows");
  assert.equal((await batches()).length, 2);
  assert.equal(await selected(), 70);
});

test("assign an operator by typing an account; change printer lists the active printers", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  await pick("draft");
  await app.click("#ordBatchPerformerBtn");
  await app.type("tho.moi");
  await app.key("Enter");
  const [sent] = await sentBatches(1);
  assert.equal(sent.path.split("/").pop(), "patch-fields");
  assert.deepEqual([sent.body.performer_username, sent.body.performer_display_name, sent.body.reason_code], ["tho.moi", "tho.moi", null]);
  await app.key("Escape");
  await pick("ready");
  await app.click("#ordBatchPrinterBtn");
  assert.equal(await app.eval("document.querySelectorAll('#sharedPopover [data-pick]').length"), 4);
  await app.click('#sharedPopover [data-pick="4"]');
  assert.equal((await sentBatches(2))[1].body.printer_id, 4);
});

test("duplicate, cancel, soft delete and delete drafts reach their own routes", async () => {
  await app.open({ rows: 60 });
  for (const [status, action, delta] of [["draft", "duplicate", 12], ["ready", "cancel", 0], ["done", "soft-delete", -12], ["draft", "delete-drafts", -24]]) {
    const count = (await rows()).length;
    const n = (await batches()).length;
    await pick(status);
    await state(action);
    await confirmDialog();
    const sent = await sentBatches(n + 1);
    assert.equal(sent[n].path.split("/").pop(), action);
    await app.until(async () => (await rows()).length === count + delta, action + " applied");
    await app.until(async () => (await selected()) === 0, action + " selection");
  }
});

test("operators get no batch bar", async () => {
  await app.open({ rows: 60, actor: "op-1" });
  await pick("ready");
  assert.equal(await app.eval("document.getElementById('ordersBatchActions').classList.contains('hidden')"), true);
});

test("a duplicate batch with an unknown outcome shows above the table until the user drops it", async () => {
  await app.open({ rows: 60 });
  const batch = { batch_op_id: "op-1", status: "uncertain", created_at_ms: Date.parse("2026-12-16T09:00:00+07:00"), source_order_ids: [1, 2], last_error: "deployment_mismatch", retry_count: 1 };
  await app.control({ duplicates: [batch, Object.assign({}, batch, { batch_op_id: "op-2", status: "pending" })], event: "local.refresh", data: { scope: "duplicates", generation: 5 } });
  await app.until(() => app.eval("document.querySelectorAll('[data-notice^=dup-]').length === 1"), "banner");
  await app.click('[data-notice^="dup-"] button');
  await confirmDialog();
  await app.until(() => app.eval("document.querySelectorAll('[data-notice^=dup-]').length === 0"), "banner gone");
});
