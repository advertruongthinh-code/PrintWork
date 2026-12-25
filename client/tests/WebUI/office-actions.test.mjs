// What the detail panel and the batch bar offer, and what they check before a request leaves.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

const rows = async () => (await app.orders()).rows;
const writes = async () => (await app.control({})).writes;
const filter = async (query) => {
  if (await app.eval("!document.getElementById('ordersSearchClear').classList.contains('hidden')")) await app.click("#ordersSearchClear");
  await app.click("#ordersSearch");
  await app.type(query);
  await app.key("Enter");
};
const selectAll = async () => {
  await app.eval("(document.getElementById('ordersTableWrap').focus(), true)");
  await app.key("ArrowDown");
  await app.key("a", { ctrl: true });
};
const openOrder = async (row) => {
  await filter("ma_lenh:=" + row.code);
  await app.click('#ordersTbody tr[data-id="' + row.id + '"] td[data-col-key="customer"]');
  await app.until(() => app.eval("Boolean(document.getElementById('rpTabPanel')) && document.getElementById('rpHeaderTitle').textContent.includes('" + row.code + "')"), "detail " + row.code);
};
const footer = () => app.eval("Array.from(document.querySelectorAll('#rpFooter [data-act]')).map((b) => b.dataset.act)");
const dialog = () => app.until(() => app.eval("!document.getElementById('pwConfirmModal').classList.contains('hidden') && document.getElementById('pwConfirmMsg').textContent"), "dialog");

test("soft delete is offered for cancelled orders only, cancelled drafts included", async () => {
  await app.open({ rows: 60 });
  const all = await rows();
  const draft = all.find((r) => r.status === "draft");
  await app.control({ order: { id: draft.id, status: "cancelled" }, event: "local.refresh", data: { scope: "orders", generation: 50 } });
  for (const [status, offered] of [["sync", false], ["ready", false], ["done", false], ["cancelled", true]]) {
    await openOrder(all.find((r) => r.status === status));
    assert.equal((await footer()).includes("soft-delete"), offered, status);
  }
  await openOrder(draft);
  assert.equal((await footer()).includes("soft-delete"), true, "cancelled draft");
  await app.click("#ordersSearchClear");
  await selectAll();
  await app.click("#ordBatchStateBtn");
  assert.equal(await app.eval("document.querySelector('#sharedPopover [data-batch=\"soft-delete\"] .pop-item-count').textContent"), String(all.filter((r) => r.status === "cancelled").length + 1));
  await app.key("Escape");
  // The server wants a reason for every soft delete, a cancelled draft included.
  await filter("ma_lenh:=" + draft.code + " OR ma_lenh:=" + all.find((r) => r.status === "cancelled").code);
  await selectAll();
  await app.click("#ordBatchStateBtn");
  await app.click('#sharedPopover [data-batch="soft-delete"]');
  await dialog();
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(async () => (await rows()).length === 58, "both deleted");
});

test("an action refused because the status moved on reloads the order", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  const row = (await rows()).find((r) => r.status === "ready");
  await openOrder(row);
  await app.control({ faults: { save: { status: 422, error_code: "order_immutable_in_status", times: 1 } }, order: { id: row.id, status: "done" } });
  await app.click('#rpFooter [data-act="cancel"]');
  await dialog();
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(() => app.eval("Boolean(document.querySelector('#rpHeaderTitle .badge-done'))"), "reloaded");
});
