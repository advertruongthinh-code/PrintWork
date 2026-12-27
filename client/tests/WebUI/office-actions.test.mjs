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
const dialog = () => app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement) && document.getElementById('pwConfirmMsg').textContent"), "dialog");

test("the panel offers soft delete for every published order and a cancelled draft, a draft its own delete", async () => {
  await app.open({ rows: 60 });
  const all = await rows();
  const draft = all.find((r) => r.status === "draft");
  await app.control({ order: { id: draft.id, status: "cancelled" }, event: "local.refresh", data: { scope: "orders", generation: 50 } });
  for (const [status, offered] of [["draft", ["delete"]], ["sync", ["soft-delete"]], ["ready", ["soft-delete"]], ["done", ["soft-delete"]], ["cancelled", ["soft-delete"]]]) {
    await openOrder(all.find((r) => r.status === status && r.id !== draft.id));
    assert.deepEqual((await footer()).filter((a) => a.endsWith("delete")), offered, status);
  }
  await openOrder(draft);
  assert.equal((await footer()).includes("soft-delete"), true, "cancelled draft");
  await app.click("#ordersSearchClear");
  await selectAll();
  await app.click("#ordBatchStateBtn");
  assert.equal(await app.eval("document.querySelector('#sharedPopover [data-batch=\"soft-delete\"] .pop-item-count').textContent"), String(all.filter((r) => r.status !== "draft").length + 1));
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

const ask = (key, ...args) => app.eval("import('/js/core/store.js').then((m) => m.t(" + [key, ...args].map((x) => JSON.stringify(x)).join(", ") + "))");
const toast = () => app.eval("document.getElementById('toastMsg').textContent");
const closed = () => app.eval("document.getElementById('pwConfirmModal').classList.contains('hidden')");
const deletes = async () => (await writes()).filter((w) => w.path.endsWith("/soft-delete"));
test("deleting says that an order not cancelled yet is cancelled first, and only then asks the server to do so", async () => {
  await app.open({ rows: 60 });
  const all = await rows();
  for (const [status, key, first] of [["ready", "Office_AskSoftDeleteOpenFormat", true], ["done", "Office_AskSoftDeleteOpenFormat", true], ["cancelled", "Office_AskSoftDeleteFormat", undefined]]) {
    const row = all.find((r) => r.status === status);
    await openOrder(row);
    await app.click('#rpFooter [data-act="soft-delete"]');
    assert.equal(await dialog(), await ask(key, row.code));
    assert.equal(await app.eval("Boolean(document.querySelector('#pwConfirmCard .confirm-reason-pick'))"), true, "the coordinator owes a reason");
    await app.click("#pwConfirmCard .btn-danger");
    await app.until(async () => !(await rows()).some((r) => r.id === row.id), status + " deleted");
    await app.until(() => app.eval("!document.getElementById('rpFooter')"), "panel empty");
    const { body } = (await deletes()).pop();
    assert.deepEqual([body.cancel_first, Boolean(body.reason_code)], [first, true], status);
  }
  // The server alerts whoever deleted it too: this page knows its own change.
  assert.equal(await app.eval("Boolean(document.querySelector('[data-notice=alerts]'))"), false);
});

test("an order that changes while the question is open is neither deleted on the old answer nor asked about by itself", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  const row = (await rows()).find((r) => r.status === "ready");
  await app.control({ order: { id: row.id, status: "cancelled" }, event: "local.refresh", data: { scope: "orders", generation: 50 } });
  await openOrder(row);
  await app.click('#rpFooter [data-act="soft-delete"]');
  assert.equal(await dialog(), await ask("Office_AskSoftDeleteFormat", row.code));
  await app.control({ order: { id: row.id, status: "pending" }, event: "orders_changed", data: { order_id: row.id } });
  await app.until(() => app.eval("Boolean(document.querySelector('#rpHeaderTitle .badge-ready'))"), "the panel follows");
  const { revision } = (await rows()).find((r) => r.id === row.id);
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(async () => (await toast()) === (await ask("Office_OrderChangedReview", row.code)), "told");
  assert.equal(await closed(), true);
  await app.click('#rpFooter [data-act="soft-delete"]');
  assert.equal(await dialog(), await ask("Office_AskSoftDeleteOpenFormat", row.code));
  assert.equal((await deletes()).length, 0);
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(async () => (await deletes()).length === 1, "sent");
  assert.deepEqual([(await deletes())[0].body.cancel_first, (await deletes())[0].body.expected_revision], [true, revision]);
});

const later = (ms) => new Promise((r) => setTimeout(r, ms));
for (const action of ["soft-delete", "cancel"]) {
  test("a double click or a double Enter never answers a question nobody has read: " + action, async () => {
    await app.open({ rows: 60, actor: "mgr-1" });
    const row = (await rows()).find((r) => r.status === "ready");
    const button = '#rpFooter [data-act="' + action + '"]';
    const sent = async () => (await writes()).filter((w) => w.path.endsWith("/" + action)).length;
    // The order changes while the question is open; the user double-clicks or double-presses the answer.
    for (const answer of [() => app.dblclick("#pwConfirmCard .btn-danger"), async () => { await app.key("Enter"); await later(120); await app.key("Enter"); }]) {
      await openOrder(row); // the second click falls on the table behind the question
      await later(600); // the Enter of the filter is not half of this answer
      await app.click(button);
      await dialog();
      const { revision } = (await rows()).find((r) => r.id === row.id);
      await app.control({ order: { id: row.id, note: "changed " + revision }, event: "orders_changed", data: { order_id: row.id } });
      await app.until(() => app.eval("document.getElementById('rpNoteInput').value === 'changed " + revision + "'"), "the panel follows");
      await answer();
      await later(300);
      assert.deepEqual([await sent(), await closed()], [0, true]);
    }
    await openOrder(row);
    await later(600);
    // Two presses on the button itself: the second one does not answer, a later one does.
    await app.eval("(document.querySelector('" + button + "').focus(), true)");
    await app.key("Enter");
    await dialog();
    await app.key("Enter");
    await later(600);
    assert.deepEqual([await sent(), await closed()], [0, false]);
    await app.key("Enter");
    await app.until(async () => (await sent()) === 1, "answered");
  });
}

test("a refused or unanswered deletion of an order that is gone empties the panel", async () => {
  for (const [status, error_code, action] of [[404, "order_not_found", "cancel"], [500, "internal_error", "soft-delete"]]) {
    await app.open({ rows: 60, actor: "mgr-1" });
    const row = (await rows()).find((r) => r.status === "ready");
    await openOrder(row);
    await app.control({ remove: row.id, faults: { save: { status, error_code, times: 1 } } });
    await app.click('#rpFooter [data-act="' + action + '"]');
    await dialog();
    await app.click("#pwConfirmCard .btn-danger");
    await app.until(() => app.eval("!document.getElementById('rpFooter')"), "panel empty after " + status);
  }
});

test("an order that stopped being cancelled unseen is refused, not deleted", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  const row = (await rows()).find((r) => r.status === "cancelled");
  await openOrder(row);
  await app.control({ order: { id: row.id, status: "done" } });
  await app.click('#rpFooter [data-act="soft-delete"]');
  await dialog();
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(() => app.eval("Boolean(document.querySelector('#rpHeaderTitle .badge-done'))"), "reloaded");
  assert.equal((await rows()).some((r) => r.id === row.id), true);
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

const errors = () => app.eval("Object.fromEntries(Array.from(document.querySelectorAll('#rpContent .prop-error:not(.hidden)')).map((n) => [n.id, n.textContent]))");
test("publishing a draft with gaps marks each one at its field and sends nothing", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  const row = (await rows()).find((r) => r.status === "draft" && r.printer !== "Mimaki JV100" && r.received);
  await app.control({ order: { id: row.id, customer_name: null, material_name: null, quantity: null } });
  await openOrder(row);
  assert.deepEqual(await errors(), {});
  await app.click('#rpFooter [data-act="publish"]');
  const marked = await errors();
  assert.deepEqual(Object.keys(marked).sort(), ["rpCustErr", "rpMaterialErr", "rpPerformerErr", "rpSizeErr"]);
  assert.equal(await app.eval("document.activeElement.id"), "rpCustInput");
  assert.equal(await app.eval("document.getElementById('pwConfirmModal').classList.contains('hidden')"), true);
  assert.deepEqual(await writes(), []);
  await app.type("Khach du");
  assert.equal("rpCustErr" in (await errors()), false); // a filled field loses its mark
  // Filled in and saved elsewhere: the same button now publishes, without a question.
  await app.control({ fill_drafts: true, order: { id: row.id, customer_name: "Khach du", material_name: "Canvas", quantity: 2 }, event: "orders_changed", data: { order_ids: [row.id] } });
  await app.until(async () => Object.keys(await errors()).length === 0, "no gaps left");
  assert.equal(await app.eval("document.querySelector('#rpFooter [data-act=publish]').dataset.tip"), "Ph\u00e1t h\u00e0nh xu\u1ed1ng x\u01b0\u1edfng");
  await app.click('#rpFooter [data-act="publish"]');
  await app.until(async () => (await writes()).some((w) => w.path.endsWith("/publish")), "published");
  assert.equal(await app.eval("document.getElementById('pwConfirmModal').classList.contains('hidden')"), true);
  await app.until(() => app.eval("document.getElementById('toastMsg').textContent === '\u0110\u00e3 ph\u00e1t h\u00e0nh " + row.code + "'"), "said");
});

test("a batch leaves incomplete drafts behind and names their gaps", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  await app.control({ fill_drafts: true });
  const drafts = (await rows()).filter((r) => r.status === "draft");
  await app.control({ order: { id: drafts[0].id, performer_username: null, performer_display_name: null, received_date: null } });
  await app.control({ order: { id: drafts[1].id, path_source_type: null }, event: "local.refresh", data: { scope: "orders", generation: 60 } });
  await app.until(() => app.eval("import('/js/core/store.js').then(({ store }) => store.rows.some((r) => r.status === 'draft' && r.performer === 'An'))"), "reloaded");
  await filter("trang_thai:draft");
  await selectAll();
  await app.until(() => app.eval("document.getElementById('exportOrdersBadge').textContent === '" + drafts.length + "'"), "selection");
  await app.click("#ordBatchPublishBtn"); // at once: the result names what stayed behind
  const lines = await app.until(() => app.eval("(() => { const n = document.querySelectorAll('#sharedPopover [data-batch-result=failed]'); return n.length ? Array.from(n).map((x) => x.textContent) : null; })()"), "result");
  assert.equal(lines.length, 2);
  assert.ok(lines.some((x) => x.startsWith(drafts[0].code) && x.includes("Ng\u00e0y nh\u1eadn") && x.includes("Th\u1ee3 in")));
  assert.ok(lines.some((x) => x.startsWith(drafts[1].code)));
  const sent = (await writes()).filter((w) => w.path.endsWith("/publish"));
  assert.deepEqual(sent.map((w) => w.body.items.length), [drafts.length - 2]);
  // Only incomplete ones left: nothing to confirm, nothing sent.
  await app.key("Escape");
  await app.click("#ordBatchPublishBtn");
  await app.until(() => app.eval("document.querySelectorAll('#sharedPopover [data-batch-result=failed]').length === 2"), "named again");
  assert.equal((await writes()).filter((w) => w.path.endsWith("/publish")).length, 1);
});

test("a refused filter says it is not applied and locks export and batch actions until it is fixed or dropped", async () => {
  await app.open({ rows: 60 });
  await filter("trang_thai:ready");
  await selectAll();
  const locked = () => app.eval("[document.getElementById('exportOrdersBtn').disabled, document.getElementById('ordBatchStateBtn').disabled, Boolean(document.querySelector('[data-notice=\"orders-filter\"]'))]");
  assert.deepEqual(await locked(), [false, false, false]);
  const bad = async () => { await app.click("#ordersSearch"); await app.type("dien_tich:abc"); await app.key("Enter"); };
  await bad();
  assert.deepEqual(await locked(), [true, true, true]);
  assert.equal(await app.eval("document.getElementById('ordersFilterBox').dataset.resultCount"), "12"); // the condition before it
  await app.type("d");
  assert.deepEqual(await locked(), [true, true, true]); // typing on is not a fix yet
  await app.key("Escape");
  assert.deepEqual(await locked(), [false, false, false]);
  await bad();
  await app.key("a", { ctrl: true });
  await app.type("dien_tich:>0");
  await app.key("Enter");
  assert.deepEqual(await locked(), [false, false, false]);
});

test("one order is duplicated from its panel through the batch route, with the repeat question", async () => {
  await app.open({ rows: 60 });
  const row = (await rows()).find((r) => r.status === "done");
  await openOrder(row);
  const duplicate = async () => {
    await app.click('#rpFooter [data-act="duplicate"]');
    assert.ok((await dialog()).includes(row.code));
    await app.click("#pwConfirmCard .btn-primary");
  };
  await duplicate();
  await app.until(async () => (await rows()).length === 61, "copy");
  const sent = (await writes()).filter((w) => w.method === "POST");
  assert.deepEqual(sent.map((w) => [w.path.split("/orders/")[1], w.body.items]), [["batch/duplicate", [{ id: row.id, expected_revision: row.revision }]]]);
  const copy = (await rows()).reduce((a, b) => (a.id > b.id ? a : b));
  await app.until(() => app.eval("document.getElementById('rpHeaderTitle').textContent.includes('" + copy.code + "')"), "the panel opens the copy, as for every new draft");
  await openOrder(row);
  await app.control({ duplicates: [{ batch_op_id: "op-9", status: "pending", created_at_ms: Date.parse("2026-12-16T09:00:00+07:00"), source_order_ids: [row.id], last_error: null, retry_count: 0 }] });
  await duplicate();
  await app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement) && Boolean(document.querySelector('#pwConfirmCard .btn-danger'))"), "repeat question");
  await app.key("Escape");
  assert.equal((await rows()).length, 61);
});

test("the Office never marks an order as seen, not even one assigned to the reader", async () => {
  await app.open({ rows: 60 });
  const me = await app.eval("import('/js/core/store.js').then(({ store }) => store.user.username)");
  const row = (await rows()).find((r) => r.status === "ready");
  await app.control({ order: { id: row.id, performer_username: me, seen_at: null } });
  await openOrder(row);
  await new Promise((r) => setTimeout(r, 200)); // a request would leave right after the detail
  assert.deepEqual(await writes(), []);
});

test("batch operator and printer changes are confirmed for every role, with the count and the new value", async () => {
  for (const actor of ["mgr-1", "coord-1"]) {
    await app.open({ rows: 60, actor });
    await filter("trang_thai:draft"); // a coordinator gives no reason for drafts, and was not asked at all
    await selectAll();
    for (const [button, choose, value, route] of [["ordBatchPerformerBtn", () => app.click("#sharedPopover [data-pick]"), "L\u00ea V\u0103n C\u01b0\u1eddng", "patch-fields"],
      ["ordBatchPrinterBtn", () => app.click('#sharedPopover [data-pick="4"]'), "HP Latex 365", "change-printer"]]) {
      await app.click("#" + button);
      await choose();
      const asked = await dialog();
      assert.ok(asked.includes("12") && asked.includes(value), actor + ": " + asked);
      await app.key("Escape");
      assert.equal((await writes()).some((w) => w.path.endsWith(route)), false);
      await app.click("#" + button);
      await choose();
      await dialog();
      await app.click("#pwConfirmCard .btn-primary");
      await app.until(async () => (await writes()).some((w) => w.path.endsWith(route)), route);
      // Taimes T5 cannot take two of the materials, so the server refuses those rows and they are listed.
      await app.until(() => app.eval("document.querySelectorAll('#sharedPopover [data-batch-result]').length > 0 || document.getElementById('exportOrdersBadge').textContent === '0'"), "result");
      await app.key("Escape");
      await selectAll();
    }
  }
});

test("a batch question says what happens, and the operator question tells of published orders", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  await filter("trang_thai:ready");
  await selectAll();
  await app.click("#ordBatchPerformerBtn");
  await app.click("#sharedPopover [data-pick]");
  assert.match(await dialog(), /\(g\u1ed3m l\u1ec7nh \u0111\u00e3 ph\u00e1t h\u00e0nh\)\?$/);
  await app.key("Escape");
  await filter("trang_thai:draft");
  await selectAll();
  await app.click("#ordBatchPerformerBtn");
  await app.click("#sharedPopover [data-pick]");
  assert.doesNotMatch(await dialog(), /\(/);
});

test("every button of the order fits in the panel with its whole text", async () => {
  await app.open({ rows: 60 });
  const all = await rows();
  for (const status of ["draft", "sync", "ready", "done", "cancelled"]) {
    await openOrder(all.find((r) => r.status === status));
    for (const width of [364, 349, 348, 300]) { // default, the last with texts, the first with icons, the narrowest
      const cut = await app.eval(`(() => {
        document.getElementById("rightDock").style.setProperty("width", "${width}px");
        const edge = document.getElementById("rpFooter").getBoundingClientRect();
        return Array.from(document.querySelectorAll("#rpFooter button")).filter((b) => {
          const r = b.getBoundingClientRect();
          const text = b.querySelector(".btn-txt");
          return r.right > edge.right || r.left < edge.left || (text && text.scrollWidth > text.clientWidth);
        }).map((b) => b.dataset.act || b.id);
      })()`);
      assert.deepEqual(cut, [], status + " at " + width);
    }
  }
});

test("an old draft without a received date gets one in the panel, under the rules of the other fields", async () => {
  await app.open({ rows: 60 });
  const all = await rows();
  const row = all.find((r) => r.status === "draft" && r.printer !== "Mimaki JV100");
  await app.control({ fill_drafts: true });
  await app.control({ order: { id: row.id, received_date: null, expected_delivery_at: null, printer_name: "HP Latex 365", material_name: "Canvas" } });
  await openOrder(row);
  await app.click('#rpFooter [data-act="publish"]');
  assert.deepEqual(Object.keys(await errors()), ["rpReceivedErr"]);
  assert.equal(await app.eval("document.activeElement.id"), "rpReceivedBtn");
  await app.key("Enter");
  await app.until(() => app.eval("document.getElementById('pwWin11Cal').contains(document.activeElement)"), "calendar");
  await app.key("Enter"); // the day it opens on is today
  await app.until(() => app.eval("document.activeElement.id === 'rpReceivedBtn'"), "picked");
  assert.deepEqual(await errors(), {});
  // Somebody else saved the order meanwhile: both versions are shown, and mine goes in on the new revision.
  await app.control({ order: { id: row.id, note: "ghi chu moi" } });
  await app.click("#rpSaveBtn");
  await app.until(() => app.eval("Boolean(document.getElementById('rpKeepMine'))"), "conflict");
  await app.click("#rpKeepMine");
  await app.click("#rpSaveBtn");
  const today = await app.eval("import('/js/core/store.js').then((m) => m.store.todayIso)");
  await app.until(async () => (await rows()).find((r) => r.id === row.id).received_sort === today, "saved");
  const sent = (await writes()).filter((w) => w.method === "PATCH");
  assert.deepEqual(sent.map((w) => w.body.received_date), [today, today]);
  assert.ok(sent[1].body.expected_revision > sent[0].body.expected_revision);
  assert.equal("notes" in sent[1].body, false);
  // Closed orders show the date only.
  await openOrder(all.find((r) => r.status === "done"));
  assert.equal(await app.eval("document.getElementById('rpReceivedBtn')"), null);
});
