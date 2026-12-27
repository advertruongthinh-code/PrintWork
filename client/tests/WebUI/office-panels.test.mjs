// Office inspector, calendar and tray against the QA harness with real CDP input (spec items 12-13).
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { launchChrome, typeText, press, clickSelector } from "./cdp-client.mjs";
import { startHarness } from "./harness/start.mjs";

let harness;
let chrome;
let page;
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const q = (sel) => "document.querySelector(" + JSON.stringify(sel) + ")";

before(async () => {
  harness = await startHarness();
  chrome = await launchChrome(1440, 900);
  page = await chrome.newPage();
});
after(async () => {
  if (chrome) await chrome.close();
  if (harness) harness.stop();
});

async function waitFor(expr, label) {
  for (let i = 0; i < 240; i++) {
    const v = await page.eval(expr);
    if (v) return v;
    await sleep(25);
  }
  throw new Error("Timed out: " + label);
}
const control = (body) => fetch(harness.base + "/qa/control", { method: "POST", body: JSON.stringify(body) }).then((r) => r.json());
const writes = async () => (await control({})).writes;
async function boot(actor, theme) {
  await page.navigate(harness.base + "/office/office2000-" + (actor || "coord-1") + "/?theme=" + (theme || "light"));
  await waitFor("document.documentElement.dataset.pwBooted === '1' && document.querySelectorAll('#ordersTbody tr[data-row-idx]').length > 4", "boot");
}
const headText = () => page.eval(q("#rpHeaderTitle") + ".textContent");
const rowSel = (idx) => '#ordersTbody tr[data-row-idx="' + idx + '"] td[data-col-key="customer"]';
// Opens the first visible row with this status badge; returns {id, code}.
async function openRow(badge) {
  const r = await page.eval("(() => { const tr = Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).find((n) => n.querySelector('.badge-" + badge + "')); return { idx: tr.dataset.rowIdx, id: Number(tr.dataset.id), code: tr.querySelector('[data-col-key=\"code\"]').textContent.trim() }; })()");
  await clickSelector(page, rowSel(r.idx));
  await waitFor(q("#rpHeaderTitle") + ".textContent.includes(" + JSON.stringify(r.code) + ") && Boolean(" + q("#rpTabPanel") + ")", "detail " + r.code);
  return r;
}
async function setInput(id, text) {
  await page.eval("(" + q("#" + id) + ".scrollIntoView({ block: 'nearest' }), true)"); // the note can lie below the fold, where a click hits the footer
  await clickSelector(page, "#" + id);
  await page.eval(q("#" + id) + ".select()");
  await typeText(page, text);
}
const saveDisabled = () => page.eval(q("#rpSaveBtn") + ".disabled");
const dialogOpen = () => waitFor(q("#pwConfirmModal") + ".contains(document.activeElement)", "dialog");
async function saveWithReason() {
  await clickSelector(page, "#rpSaveBtn");
  await dialogOpen();
  await clickSelector(page, "#pwConfirmCard .confirm-btns .btn-primary");
}
const saved = () => waitFor("/^\u0110\u00e3 l\u01b0u /.test(" + q("#toastMsg") + ".textContent) && " + q("#rpSaveBtn") + ".disabled", "saved");

test("Save sends only the changed fields with revision and reason", async () => {
  await boot();
  const { id } = await openRow("ready");
  assert.equal(await saveDisabled(), true);
  await setInput("rpCustInput", "Khach moi");
  await setInput("rpQtyInput", "0");
  assert.equal(await page.eval(q("#rpSizeErr") + ".classList.contains('hidden')"), false);
  await clickSelector(page, "#rpSaveBtn");
  assert.equal((await writes()).length, 0);
  await setInput("rpQtyInput", "7");
  await saveWithReason();
  await saved();
  assert.equal(await page.eval(q("#rpCustInput") + ".value"), "Khach moi");
  const w = await writes();
  assert.equal(w.length, 1);
  assert.equal(w[0].method + " " + w[0].path, "PATCH /local/api/orders/" + id);
  assert.deepEqual(Object.keys(w[0].body).sort(), ["customer_name", "expected_revision", "quantity", "reason_code", "reason_text"]);
  assert.equal(w[0].body.quantity, 7);
  await waitFor("Array.from(document.querySelectorAll('#ordersTbody tr[data-id=\"" + id + "\"] td')).some((n) => n.textContent === 'Khach moi')", "table row refreshed");
});

test("Customer and note stop at the server's length limits, and a longer stored note is shown whole", async () => {
  await boot();
  const id = await page.eval("Number(document.querySelector('#ordersTbody .badge-draft').closest('tr').dataset.id)");
  await control({ order: { id, note: "n".repeat(2100) } });
  await openRow("draft");
  assert.equal(await page.eval(q("#rpNoteInput") + ".value.length"), 2100);
  await setInput("rpNoteInput", "n".repeat(2001));
  assert.equal(await page.eval(q("#rpNoteInput") + ".value.length"), 2000);
  await setInput("rpCustInput", "x".repeat(201));
  assert.equal(await page.eval(q("#rpCustInput") + ".value.length"), 200);
});

test("A published order changes its printer on its own route, the rest follows on the new revision", async () => {
  await boot("mgr-1");
  await openRow("ready");
  await setInput("rpNoteInput", "ghi chu");
  await clickSelector(page, "#rpPrinterBtn");
  await waitFor("document.querySelectorAll('#sharedPopover .pop-item').length === 4", "printer list");
  await page.eval("Array.from(document.querySelectorAll('#sharedPopover .pop-item:not(.active)')).pop().click()");
  assert.equal(await page.eval("document.activeElement.id"), "rpPrinterBtn");
  await clickSelector(page, "#rpSaveBtn"); // a manager gives no reason
  await saved();
  const w = await writes();
  assert.deepEqual(w.map((x) => x.method + " " + x.path.replace(/\d+/, "N")), ["POST /local/api/orders/N/change-printer", "PATCH /local/api/orders/N"]);
  assert.equal(w[1].body.expected_revision, w[0].body.expected_revision + 1);
  assert.deepEqual(Object.keys(w[1].body).sort(), ["expected_revision", "notes"]);
});

// The first visible row with this badge, on a printer and material of the test's choice.
async function openRowWith(badge, order) {
  const id = await page.eval("Number(Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).find((n) => n.querySelector('.badge-" + badge + "')).dataset.id)");
  await control({ order: Object.assign({ id, width_mm: 1000 }, order) });
  await openRow(badge);
}
const pickOption = async (button, name) => {
  await clickSelector(page, "#" + button);
  await waitFor(q("#sharedPopover .pop-item"), "options");
  await page.eval("Array.from(document.querySelectorAll('#sharedPopover .pop-item')).find((n) => n.textContent.startsWith('" + name + "')).click()");
};
const material = () => page.eval("[" + q("#rpMaterialBtn .pw-ellipsis") + ".textContent, " + q("#rpMaterialBtn") + ".getAttribute('aria-invalid'), " + q("#rpMaterialErr") + ".textContent]");
const UNFIT = "V\u1eadt li\u1ec7u n\u00e0y kh\u00f4ng t\u01b0\u01a1ng th\u00edch v\u1edbi m\u00e1y in \u0111\u00e3 ch\u1ecdn.";

test("A material the new printer cannot take is emptied and marked, and nothing is saved until one is chosen", async () => {
  await boot("mgr-1");
  await openRowWith("ready", { printer_name: "Mimaki JV100", material_name: "Backlit" });
  await pickOption("rpPrinterBtn", "Roland VG3");
  assert.deepEqual(await material(), ["Backlit", "false", ""]);
  await pickOption("rpPrinterBtn", "Taimes T5");
  assert.deepEqual(await material(), ["", "true", UNFIT]);
  await clickSelector(page, "#rpSaveBtn");
  assert.equal(await page.eval("document.activeElement.id"), "rpMaterialBtn");
  assert.equal((await writes()).length, 0);
  await pickOption("rpMaterialBtn", "Canvas");
  assert.deepEqual(await material(), ["Canvas", "false", ""]);
  await clickSelector(page, "#rpSaveBtn");
  await saved();
  const w = await writes(); // together, so the server checks only the new pair
  assert.deepEqual(w.map((x) => [x.path.split("/").pop(), x.body.printer_id, x.body.material_id]), [["change-printer", 1, 4]]);
  assert.deepEqual(await material(), ["Canvas", "false", ""]);
});

test("A draft whose material was emptied is saved without it", async () => {
  await boot();
  await openRowWith("draft", { printer_name: "Mimaki JV100", material_name: "Backlit", received_date: "2026-12-16", expected_delivery_at: null });
  await pickOption("rpPrinterBtn", "Taimes T5");
  assert.deepEqual(await material(), ["", "false", ""]); // no error: it can be saved
  await clickSelector(page, "#rpSaveBtn");
  await saved();
  assert.deepEqual((await writes()).map((x) => [x.method, x.body.printer_id, x.body.material_id]), [["PATCH", 1, null]]);
  assert.deepEqual(await material(), ["", "false", ""]);
});

test("On an older server a printer and its material are saved one after the other, with the other fields", async () => {
  const last = (x) => (x.path.split("/").pop() === "change-printer" ? "printer" : "patch");
  for (const [printer, id, steps] of [
    ["Roland VG3", 3, [["printer", 3, 4], ["patch", undefined, 4], ["patch", undefined, undefined]]], // it takes the saved material: the new one is ignored
    ["Taimes T5", 1, [["printer", 1, 4], ["patch", undefined, 4], ["printer", 1, undefined], ["patch", undefined, undefined]]] // it does not: refused
  ]) {
    await boot("mgr-1");
    await openRowWith("ready", { printer_name: "Mimaki JV100", material_name: "Backlit" });
    await control({ faults: { old_server: true } });
    await pickOption("rpPrinterBtn", printer);
    await pickOption("rpMaterialBtn", "Canvas");
    await setInput("rpNoteInput", "x");
    await clickSelector(page, "#rpSaveBtn");
    await saved();
    const w = await writes();
    assert.deepEqual(w.map((x) => [last(x), x.body.printer_id, x.body.material_id]), steps, String(id));
    assert.equal(w[w.length - 1].body.notes, "x");
    assert.deepEqual([await page.eval(q("#rpPrinterBtn .pw-ellipsis") + ".textContent.startsWith('" + printer + "')"), (await material())[0]], [true, "Canvas"]);
  }
});

test("On an older server nothing is saved when the new printer has become too narrow", async () => {
  await boot("mgr-1");
  await openRowWith("ready", { printer_name: "Mimaki JV100", material_name: "Backlit", width_mm: 4000, length_mm: 5000 });
  await control({ faults: { old_server: true } });
  await page.eval("import('/js/core/store.js').then(({ store }) => { store.catalogs.printers.find((x) => x.id === 1).max_width_mm = 5000; return true; })"); // 3200 by now
  await pickOption("rpPrinterBtn", "Taimes T5");
  await pickOption("rpMaterialBtn", "Canvas");
  await clickSelector(page, "#rpSaveBtn");
  await waitFor("!" + q("#rpSaveBtn") + ".disabled && " + q("#toastMsg") + ".textContent === '" + UNFIT + "'", "refused");
  assert.deepEqual((await writes()).map((x) => [x.body.printer_id, x.body.material_id]), [[1, 4]]);
});

test("A pair that only the catalog on screen allows is refused as a whole, never saved by half", async () => {
  await boot("mgr-1");
  await openRowWith("ready", { printer_name: "Mimaki JV100", material_name: "Canvas" });
  await page.eval("import('/js/core/store.js').then(({ store }) => { store.catalogs.printer_materials.find((x) => x.printer_id === 1).material_ids = [5]; return true; })");
  await pickOption("rpPrinterBtn", "Taimes T5");
  await pickOption("rpMaterialBtn", "Backlit");
  await clickSelector(page, "#rpSaveBtn");
  await waitFor("!" + q("#rpSaveBtn") + ".disabled && " + q("#toastMsg") + ".textContent === '" + UNFIT + "'", "refused");
  assert.deepEqual((await writes()).map((x) => [x.body.printer_id, x.body.material_id]), [[1, 5]]);
});

test("Publishing a draft whose material was emptied is refused until one is chosen", async () => {
  await boot();
  await openRowWith("draft", { printer_name: "Mimaki JV100", material_name: "Backlit", received_date: "2026-12-16", expected_delivery_at: null, performer_username: "qa.op1", performer_display_name: "Tho in 1" });
  await pickOption("rpPrinterBtn", "Taimes T5");
  await clickSelector(page, '#rpFooter [data-act="publish"]');
  assert.deepEqual(await material(), ["", "true", "C\u1ea7n c\u00f3 V\u1eadt li\u1ec7u in tr\u01b0\u1edbc khi ph\u00e1t h\u00e0nh."]);
  assert.equal(await page.eval("document.activeElement.id"), "rpMaterialBtn");
  assert.equal((await writes()).length, 0);
  await pickOption("rpMaterialBtn", "Canvas");
  await clickSelector(page, '#rpFooter [data-act="publish"]');
  const w = await (async () => { for (let i = 0; i < 100; i++) { const x = await writes(); if (x.length === 2) return x; await sleep(25); } throw new Error("Timed out: published"); })();
  assert.deepEqual([w[0].body.printer_id, w[0].body.material_id, w[1].path.split("/").pop()], [1, 4, "publish"]);
});

test("A late answer for A never replaces B", async () => {
  await boot();
  const rows = await page.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).slice(0, 2).map((tr) => ({ id: tr.dataset.id, code: tr.querySelector('[data-col-key=\"code\"]').textContent.trim() }))");
  await control({ faults: { [rows[0].id]: { delay_ms: 500 } } });
  await clickSelector(page, rowSel(0));
  await clickSelector(page, rowSel(1));
  await waitFor("Boolean(" + q("#rpTabPanel") + ")", "B loaded");
  await sleep(700);
  assert.ok((await headText()).includes(rows[1].code));
});

test("A server change while editing is compared and never overwritten", async () => {
  await boot();
  const { id } = await openRow("sync");
  await setInput("rpNoteInput", "sua cua toi");
  await control({ order: { id, customer_name: "Khach tu may khac" }, event: "orders_changed", data: { order_ids: [id] } });
  await waitFor("Boolean(" + q("#rpConflict") + ")", "comparison");
  const shown = await page.eval(q("#rpConflict") + ".textContent");
  assert.ok(shown.includes("sua cua toi") && shown.includes("Khach tu may khac"));
  assert.equal(await saveDisabled(), true);
  assert.equal(await page.eval("document.activeElement.id"), "rpConflict");
  await clickSelector(page, "#rpKeepMine");
  assert.deepEqual(await page.eval("[" + q("#rpCustInput") + ".value, " + q("#rpNoteInput") + ".value]"), ["Khach tu may khac", "sua cua toi"]);
  await saveWithReason();
  await saved();
  const w = await writes();
  assert.equal(w.length, 1);
  assert.equal(w[0].body.notes, "sua cua toi");
  assert.equal("customer_name" in w[0].body, false);
});

test("A change that only the poll brings is compared with unsaved input as well", async () => {
  await boot();
  const { id } = await openRow("sync");
  await setInput("rpNoteInput", "sua cua toi");
  const poll = { event: "local.refresh", data: { scope: "order-statistics", generation: 987654 } };
  await control({ order: { id, ds918_status: "syncing" }, ...poll }); // nothing the form shows: no question
  await sleep(300);
  assert.equal(await page.eval("Boolean(" + q("#rpConflict") + ")"), false);
  assert.equal(await page.eval(q("#rpNoteInput") + ".value"), "sua cua toi");
  await control({ order: { id, customer_name: "Khach tu may khac" }, ...poll });
  await waitFor("Boolean(" + q("#rpConflict") + ")", "comparison");
  await clickSelector(page, "#rpKeepMine");
  assert.deepEqual(await page.eval("[" + q("#rpCustInput") + ".value, " + q("#rpNoteInput") + ".value]"), ["Khach tu may khac", "sua cua toi"]);
});

test("A 409 on save shows the comparison; taking the server version drops the edit", async () => {
  await boot("mgr-1");
  const { id } = await openRow("ready");
  await setInput("rpNoteInput", "ban cu");
  await control({ order: { id, note: "ban may chu" } });
  await clickSelector(page, "#rpSaveBtn");
  await waitFor("Boolean(" + q("#rpConflict") + ")", "comparison");
  await clickSelector(page, "#rpUseServer");
  assert.equal(await page.eval(q("#rpNoteInput") + ".value"), "ban may chu");
  assert.equal(await saveDisabled(), true);
});

test("Complete answers 200 with a conflict inside and is not reported as done", async () => {
  await boot("mgr-1");
  const { id } = await openRow("ready");
  await control({ order: { id, note: "vua doi" } });
  await clickSelector(page, "#rpFooter .btn-success-ghost"); // the manager owes no reason, so nothing is asked
  await waitFor(q("#rpNoteInput") + ".value === 'vua doi'", "reloaded");
  assert.equal(await page.eval("Boolean(" + q("#rpHeaderTitle .badge-ready") + ")"), true);
  await clickSelector(page, "#rpFooter .btn-success-ghost");
  await waitFor("Boolean(" + q("#rpHeaderTitle .badge-done") + ")", "completed");
  assert.equal(await page.eval(q("#pwConfirmModal") + ".classList.contains('hidden')"), true);
  assert.equal(await page.eval(q("#toastMsg") + ".textContent"), "\u0110\u00e3 ho\u00e0n th\u00e0nh 1 l\u1ec7nh");
});

test("The coordinator gives a reason to complete and none to publish", async () => {
  await boot("coord-1");
  await openRow("ready");
  await clickSelector(page, "#rpFooter [data-act=complete]");
  await dialogOpen();
  assert.equal(await page.eval("Boolean(" + q("#pwConfirmCard .confirm-reason-select, #pwConfirmCard [aria-haspopup]") + ")"), true);
  await press(page, "Escape");
  assert.equal((await writes()).length, 0);
  await control({ fill_drafts: true });
  await openRow("draft");
  await clickSelector(page, "#rpFooter [data-act=publish]");
  await waitFor(q("#toastMsg") + ".textContent.includes('PW-')", "published");
  assert.equal(await page.eval(q("#pwConfirmModal") + ".classList.contains('hidden')"), true);
  assert.deepEqual((await writes()).map((w) => w.path.split("/").pop()), ["publish"]);
});

test("An order that changes while the question is open is shown, and the user presses the action again", async () => {
  await boot("coord-1");
  const { id } = await openRow("ready");
  await clickSelector(page, "#rpFooter [data-act=cancel]");
  await dialogOpen();
  await control({ order: { id, customer_name: "Khach moi" }, event: "orders_changed", data: { order_ids: [id] } });
  await waitFor(q("#rpCustInput") + ".value === 'Khach moi'", "new state shown");
  await press(page, "Enter");
  await sleep(200);
  assert.deepEqual(await writes(), []);
  assert.equal(await page.eval(q("#pwConfirmModal") + ".classList.contains('hidden')"), true);
  await clickSelector(page, "#rpFooter [data-act=cancel]");
  await dialogOpen();
  await sleep(500); // sooner it would be the second half of a double Enter
  await press(page, "Enter");
  await waitFor("Boolean(" + q("#rpHeaderTitle .badge-cancelled") + ")", "cancelled");
  assert.equal((await writes()).length, 1);
});

test("The panel speaks the mockup's words: file state, v0 of a draft, completion time, operators by name", async () => {
  await boot("mgr-1");
  await openRow("ready");
  const badges = await page.eval(q("#rpContent .rp-sync-row") + ".textContent");
  assert.match(badges, /DS918\+: \u0110\u00e3 \u0111\u1ed3ng b\u1ed9/);
  await clickSelector(page, "#rpPerformerBtn");
  assert.deepEqual(await page.eval("[document.querySelectorAll('#sharedPopover .pop-item').length > 0, document.querySelectorAll('#sharedPopover input').length]"), [true, 0]);
  await press(page, "Escape");
  await openRow("draft");
  assert.equal(await page.eval(q("#rpHeaderTitle .cell-ver") + ".textContent"), "v0");
  await openRow("done");
  assert.equal(await page.eval(q("#rpDoneAtBtnLbl") + ".textContent"), "Ho\u00e0n th\u00e0nh");
  assert.equal(await page.eval("Boolean(" + q("#rpTabPanel .prop-row-stack .prop-val-static") + ")"), true);
});

test("The end of a NAS copy is not a conflict and keeps the caret", async () => {
  await boot();
  const { id } = await openRow("sync");
  await setInput("rpNoteInput", "dang go");
  await control({ order: { id, ds918_status: "ready" }, event: "orders_changed", data: { order_ids: [id] } });
  await waitFor("Boolean(" + q("#rpHeaderTitle .badge-ready") + ")", "ready badge");
  assert.equal(await page.eval("Boolean(" + q("#rpConflict") + ")"), false);
  assert.deepEqual(await page.eval("[" + q("#rpNoteInput") + ".value, document.activeElement.id, document.activeElement.selectionStart]"), ["dang go", "rpNoteInput", 7]);
});

test("Leaving an edited order asks first", async () => {
  await boot();
  const a = await openRow("ready");
  await setInput("rpNoteInput", "chua luu");
  await openOther(a.id);
  await dialogOpen();
  await press(page, "Escape");
  assert.ok((await headText()).includes(a.code));
  assert.equal(await page.eval(q("#rpNoteInput") + ".value"), "chua luu");
});
async function openOther(id) {
  await clickSelector(page, rowSel(await page.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).find((tr) => Number(tr.dataset.id) !== " + id + ").dataset.rowIdx")));
}

test("Details are cleared on delete, 403, 404 and revoke", async () => {
  const empty = "!" + q("#rpTabPanel") + " && Boolean(" + q("#rpContent .pw-empty-state") + ")";
  await boot();
  let o = await openRow("ready");
  await control({ event: "order_deleted", data: { order_id: o.id } });
  await waitFor(empty, "deleted");
  for (const [status, error_code] of [[403, "forbidden_role"], [404, "order_not_found"]]) {
    await boot();
    o = await openRow("ready");
    await setInput("rpNoteInput", "chua luu");
    await control({ faults: { [o.id]: { status, error_code } }, event: "orders_changed", data: { order_ids: [o.id] } });
    await waitFor(empty, String(status));
  }
  await boot();
  await openRow("ready");
  const path = await page.eval("location.pathname");
  await control({ event: "session_revoked" });
  await waitFor("document.readyState === 'complete' && !" + q("#rightPanel"), "sign-in page");
  assert.equal(await page.eval("location.pathname"), path);
});

test("Read-only fields follow the role and the status", async () => {
  const controls = () => page.eval("Array.from(document.querySelectorAll('#rpContent input:not([readonly]), #rpContent textarea, #rpContent .prop-val-btn, #rpContent .pp-chip:not(.ro), #rpReplaceFileBtn')).map((n) => n.id)");
  const zone = () => page.eval(q("#rpTabPanel") + ".textContent.includes('Ngu\u1ed3n thao t\u00e1c')");
  await boot("coord-1");
  await openRow("draft");
  assert.ok((await controls()).includes("rpPathInput"));
  await openRow("cancelled");
  assert.deepEqual(await controls(), []);
  await openRow("done");
  assert.deepEqual(await controls(), ["rpDoneAtBtn"]);
  await openRow("ready");
  assert.equal(await zone(), false);
  const path = await page.eval("[" + q("#rpPathInput") + ".value, " + q("#rpPathInput") + ".readOnly]");
  assert.match(path[0], /^\\\\10\.0\.0\.10\\SanXuat\\2026-12-\d\d\\PW-2026-\d{6}_v\d\.tif$/);
  assert.equal(path[1], true);
  await boot("mgr-1");
  await openRow("ready");
  assert.equal(await zone(), true);
});

// The panel as a second screen uses it: the same module over the page's own nodes, with the rows and the loader of that screen.
const asCaller = (js) => page.eval("(async () => { const { initInspector } = await import('/js/views/inspector-panel.js'); const { store, call } = await import('/js/core/store.js');"
  + " const app = { layout: { tab: 'orders', inspectorDocked: true }, uncRoots: {}, views: {}, pinInspector() {} }; const panel = initInspector(app);"
  + " const texts = (sel) => Array.from(document.querySelectorAll(sel)).map((n) => n.textContent);" + js + " })()");

test("Several orders are counted from the rows of the calling screen", async () => {
  await boot("mgr-1");
  const r = await asCaller("const rows = [1, 2, 3, 4].map((n) => ({ id: 900000 + n, code: 'R' + n, status: 'done', area_sort: 1500000 }));"
    + " await panel.showFor(rows.map((x) => x.id), { rows }); return [texts('#rpHeaderTitle')[0], texts('#rpContent .sum-stat-val'), texts('#rpContent .pw-rp-multi-row').length, texts('#rpContent .sum-stat-label')[0]];");
  assert.match(r[0], /4/);
  assert.equal(r[1][0], "4");
  assert.match(r[1][1], /^6/);
  assert.equal(r[2], 4);
  assert.equal(r[3], "S\u1ed1 l\u1ec7nh");
});

test("An order of an archive package is shown read-only from the package alone", async () => {
  await boot("mgr-1");
  const { id } = await openRow("ready");
  const r = await asCaller("const res = await call('GET', '/local/api/orders/" + id + "'); const data = JSON.parse(JSON.stringify(res.data));"
    + " Object.assign(data.order, { printer_name: 'May cu', material_name: 'Vat lieu cu', customer_name: 'Khach goi' });"
    + " const asked = []; const load = async (x) => { asked.push(x); return { ok: true, data }; }; const rows = [{ id: " + id + ", code: data.order.code, finishes: ['Can cu'] }];"
    + " await panel.showFor([" + id + "], { rows, load }); await new Promise((d) => setTimeout(d, 50)); panel.touched(null);"
    + " return { asked, text: texts('#rpTabPanel')[0], controls: document.querySelectorAll('#rpContent input:not([readonly]), #rpContent textarea, #rpContent .prop-val-btn, #rpReplaceFileBtn, #rpOpenFileBtn:not([disabled])').length,"
    + " footer: document.getElementById('rpFooter').classList.contains('hidden'), tabs: document.querySelectorAll('#rpContent [data-rp-tab]').length };");
  assert.deepEqual(r.asked, [id]);
  for (const word of ["Khach goi", "May cu", "Vat lieu cu", "Can cu"]) assert.ok(r.text.includes(word), word);
  assert.deepEqual([r.controls, r.footer, r.tabs], [0, true, 2]);
});

test("Reports and archives show an order without anything that changes it", async () => {
  await boot("mgr-1");
  const { id } = await openRow("done");
  assert.equal(await page.eval(q("#rpFooter") + ".classList.contains('hidden')"), false);
  const r = await asCaller("app.layout.tab = 'reports'; await panel.showFor([" + id + "]); await new Promise((d) => setTimeout(d, 200));"
    + " return [document.getElementById('rpFooter').classList.contains('hidden'), Boolean(document.getElementById('rpDoneAtBtn')), document.getElementById('rpOpenFileBtn').disabled];");
  assert.deepEqual(r, [true, false, false]);
  // A live order that stayed on screen because its unsaved input was kept.
  const kept = await asCaller("await panel.showFor([" + id + "]); await new Promise((d) => setTimeout(d, 200)); app.layout.tab = 'archives'; panel.shown(); return [document.getElementById('rpFooter').classList.contains('hidden'), Boolean(document.getElementById('rpDoneAtBtn'))];");
  assert.deepEqual(kept, [true, false]);
});

test("The delivery date is set by keyboard and sent as UTC+7 seconds", async () => {
  const inPopover = () => waitFor(q("#sharedPopover") + ".contains(document.activeElement)", "focus in the popover");
  await boot("mgr-1");
  await openRow("ready");
  await page.eval(q("#rpDueBtn") + ".focus()");
  await press(page, "Enter");
  await inPopover();
  await press(page, "Escape");
  assert.equal(await page.eval("document.activeElement.id"), "rpDueBtn");
  await press(page, "Enter");
  await inPopover();
  await page.eval("(() => { const s = document.querySelectorAll('.pw-moment-sel'); s[0].value = '12'; s[1].value = '0'; s[2].value = '0'; " + q(".pw-moment-ok") + ".focus(); })()");
  await press(page, "Enter");
  const shown = await page.eval(q("#rpDueBtn") + ".textContent");
  assert.match(shown, /12:00 AM$/);
  await clickSelector(page, "#rpSaveBtn");
  await saved();
  const [d, m, y] = shown.slice(0, 10).split("/");
  assert.equal((await writes())[0].body.expected_delivery_at, Date.parse(y + "-" + m + "-" + d + "T00:00:00+07:00") / 1000);
  // Taken away again: the last entry of the popover.
  await clickSelector(page, "#rpDueBtn");
  await inPopover();
  await page.eval("(Array.from(document.querySelectorAll('#sharedPopover .pop-item')).pop().click(), true)");
  await clickSelector(page, "#rpSaveBtn");
  await waitFor("fetch('/qa/control', { method: 'POST', body: '{}' }).then((r) => r.json()).then((r) => r.writes.filter((w) => w.method === 'PATCH').length === 2)", "second save");
  assert.equal((await writes()).filter((w) => w.method === "PATCH")[1].body.expected_delivery_at, null);
});

test("Calendar keeps the selected order and places orders on their UTC+7 day", async () => {
  await boot();
  const { id, code } = await openRow("ready");
  const at = (iso) => Date.parse(iso) / 1000;
  const other = await page.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).slice(0, 8).map((tr) => Number(tr.dataset.id)).filter((x) => x !== " + id + ").slice(0, 3)");
  await control({ order: { id, expected_delivery_at: at("2027-03-10T00:00:00+07:00") } });
  await control({ order: { id: other[0], expected_delivery_at: at("2027-03-10T23:59:59+07:00") } });
  await control({ order: { id: other[1], expected_delivery_at: at("2027-03-11T00:00:00+07:00") } });
  await control({ order: { id: other[2], expected_delivery_at: null } });
  await clickSelector(page, '[data-tab="calendar"]');
  assert.ok((await headText()).includes(code));
  await waitFor("document.querySelectorAll('#calAgendaTbody tr[data-oid]').length > 0", "calendar loaded");
  for (let i = 0; i < 3; i++) await clickSelector(page, "#calNextBtn");
  const idsOn = async (iso) => {
    await clickSelector(page, '#calDaysGrid [data-iso="' + iso + '"]');
    return page.eval("Array.from(document.querySelectorAll('#calAgendaTbody tr[data-oid]')).map((n) => Number(n.dataset.oid))");
  };
  assert.deepEqual(await idsOn("2027-03-10"), [id, other[0]]);
  assert.equal(await page.eval(q("#calAgendaTbody tr.selected") + ".dataset.oid"), String(id));
  assert.deepEqual(await idsOn("2027-03-09"), []);
  await waitFor("!" + q("#rpTabPanel"), "a day without orders empties the panel");
  assert.deepEqual(await idsOn("2027-03-11"), [other[1]]);
  await waitFor("Boolean(" + q("#calAgendaTbody tr.selected") + ")", "first order of the day selected");
  // Arrow keys stop at the month edge.
  await clickSelector(page, '#calDaysGrid [data-iso="2027-03-30"]');
  await press(page, "ArrowDown");
  assert.equal(await page.eval("document.activeElement.dataset.iso"), "2027-03-31");
  // No delivery date: on no day, and still open in the inspector when it was selected in the table.
  await clickSelector(page, '[data-tab="orders"]');
  await clickSelector(page, rowSel(await page.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).find((tr) => Number(tr.dataset.id) === " + other[2] + ").dataset.rowIdx")));
  await waitFor(q("#rpTabPanel") + " && /Ch\u01b0a \u0111\u1eb7t/.test(" + q("#rpTabPanel") + ".textContent)", "no date");
  await clickSelector(page, '[data-tab="calendar"]');
  assert.equal(await page.eval("Boolean(" + q("#rpTabPanel") + ")"), true);
  assert.equal(await page.eval("document.querySelectorAll('#view-calendar .selected[data-oid]').length"), 0);
});

test("The tray opens at the mockup height with its first ready file selected and drafts from it", async () => {
  await boot();
  await clickSelector(page, "#toggleDropzoneBtn");
  assert.equal(await page.eval(q("#ordersBottomDock") + ".offsetHeight"), 164);
  const sel = () => page.eval("Array.from(document.querySelectorAll('#dzList .dz-item')).map((n) => n.getAttribute('aria-selected')).join()");
  assert.equal(await sel(), "true,false,false");
  await page.eval(q("#dzList") + ".focus()");
  await press(page, "ArrowDown");
  assert.equal(await sel(), "false,true,false");
  await press(page, "Escape");
  assert.equal(await sel(), "false,false,false");
  await press(page, "ArrowDown");
  await clickSelector(page, "#newOrderBtn");
  await waitFor(q("#dzList") + ".textContent.includes('\u0110\u00e3 g\u1eafn nh\u00e1p')", "file attached");
  const w = await writes();
  assert.deepEqual(w[0].body, { dropzone_rel_paths: ["2026-11/OldFile_Poster_Cu.tif"], common: { received_date: await page.eval("import('/js/core/store.js').then((m) => m.store.todayIso)") } });
  await waitFor("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).some((tr) => tr.dataset.id === '2001')", "draft in the table");
});

test("Every control in the panels has a name", async () => {
  const unnamed = () => page.eval("Array.from(document.querySelectorAll('#rightPanel *, #view-calendar *, #dropzoneDrawer *')).filter((n) => /^(BUTTON|INPUT|TEXTAREA|SELECT)$/.test(n.tagName) && n.offsetParent && !n.closest('[aria-hidden]') && !n.textContent.trim() && !n.getAttribute('aria-label') && !(n.labels && n.labels.length)).map((n) => n.id || n.className)");
  await boot("mgr-1");
  await openRow("ready");
  await clickSelector(page, "#toggleDropzoneBtn");
  assert.deepEqual(await unnamed(), []);
  await clickSelector(page, '[data-tab="calendar"]');
  assert.deepEqual(await unnamed(), []);
  await clickSelector(page, '[data-cal-mode="week"]');
  await waitFor("Boolean(" + q("#calWeekView .week-item") + ")", "week cards");
  await page.eval(q("#calWeekView .week-item") + ".focus()");
  await press(page, "Enter");
  await waitFor("document.activeElement.classList.contains('week-item') && document.activeElement.getAttribute('aria-pressed') === 'true'", "card opened by keyboard");
});

test("the detail tells how far an order came at the workshop, PC by PC, and nothing with an older server", async () => {
  await boot("coord-1");
  const row = await openRow("ready");
  assert.equal(await page.eval("Boolean(" + q(".rp-delivery") + ")"), false);

  const tr = (key, ...args) => page.eval("import('/js/core/store.js').then((m) => m.t(..." + JSON.stringify([key, ...args]) + "))");
  const when = (ms) => page.eval("import('/js/core/store.js').then((m) => m.fmtDateTime(" + ms + "))");
  const T = Date.parse("2026-12-02T08:10:00+07:00");
  const pc = (device_id, state, more) => Object.assign({ device_id, state, sent_at: T, received_at: state === "sent" ? null : T, seen_at: state === "seen" ? T + 60000 : null, seen_queued_offline: false, performer_username: "an.nv" }, more);
  const order = { id: row.id, performer_username: "an.nv", performer_display_name: "An" };
  // Texts of the block, line by line; the badges by class.
  const block = () => page.eval("(() => { const n = " + q(".rp-delivery") + "; if (!n) return null; const l = Array.from(n.querySelectorAll('.prop-label, .prop-val-static, .dv-note, .dv-pc, .dv-sub, .rp-hist-item:not(:has(.dv-line))')); return { lines: l.map((x) => x.textContent), badges: Array.from(n.querySelectorAll('.badge')).map((x) => x.className.replace('badge badge-', '')), items: n.querySelectorAll('[role=\"list\"] > [role=\"listitem\"]').length }; })()");
  let was = null;
  async function show(state, summary, deliveries, more) {
    await control({ order: Object.assign({}, order, { seen_at: null, delivery_seq: 1 }, more, { deliveries, delivery_summary: summary && Object.assign({ delivery_seq: 1, sent_at: T, target_device_count: deliveries.length, received_device_count: 0, seen_device_count: 0, first_received_at: null, first_seen_at: null, seen_queued_offline: false, aggregate_state: state, wave_reason: null }, summary) }), event: "orders_changed", data: { order_ids: [row.id] } });
    const before = JSON.stringify(was);
    for (let i = 0; i < 240; i++) {
      const now = await block();
      if (JSON.stringify(now) !== before) return (was = now);
      await sleep(25);
    }
    throw new Error("The block did not change for " + state);
  }
  const head = await tr("Col_Delivery");
  const sent = await tr("Delivery_StateSent");
  const received = await tr("Delivery_StateReceivedMachine");
  const seen = await tr("Delivery_StateSeen");
  const late = await tr("Delivery_SeenQueuedOffline");

  let b = await show("waiting_device", {}, []);
  assert.deepEqual(b, { lines: [head, await tr("Delivery_StateWaitingDevice"), await tr("Delivery_WaitingNote", "An"), await tr("Delivery_WaitingSinceLabel"), await when(T)], badges: ["sync"], items: 0 });

  b = await show("sent", {}, [pc("PC-1", "sent")]);
  assert.deepEqual(b.lines, [head, sent, await tr("Delivery_SentAtLabel"), await when(T), "PC-1", await tr("Delivery_DeviceNotReceived")]);

  b = await show("received", { received_device_count: 1, delivery_seq: 2, wave_reason: "file_replaced" }, [pc("PC-1", "received"), pc("PC-2", "sent")], { delivery_seq: 2 });
  assert.deepEqual(b.lines, [head, await tr("Delivery_StateReceivedMachineCount", 1, 2), await tr("Delivery_ReceivedMachineNote"), await tr("Delivery_SentAtLabel"),
    await tr("Delivery_SentAtWave", await when(T), 2), await tr("Delivery_WaveReasonFileReplaced"),
    "PC-1", await tr("Delivery_DeviceReceivedAt", await when(T)), "PC-2", await tr("Delivery_DeviceNotReceived")]);
  assert.deepEqual([b.badges, b.items], [["ready", "ready", "draft"], 2]);

  b = await show("seen", { seen_device_count: 1, received_device_count: 1, seen_queued_offline: true, delivery_seq: 3, wave_reason: null }, [pc("PC-1", "seen", { seen_queued_offline: true })], { seen_at: T + 60000 });
  assert.deepEqual(b.lines, [head, seen + late, await tr("Delivery_SeenOfflineNote"), await tr("Delivery_SentAtLabel"), await tr("Delivery_SentAtWave", await when(T), 3), await tr("Delivery_WaveReasonGeneric"),
    "PC-1", await tr("Delivery_DeviceSeenAt", "An", await when(T + 60000))]);
  assert.deepEqual(b.badges, ["done", "draft", "done", "draft"]);

  // Seen before the upgrade, or from a PC without a usable name: the PCs keep their own state.
  const unknown = await tr("Delivery_SeenDeviceUnknown");
  b = await show("seen", {}, [pc("PC-1", "received")], { seen_at: T });
  assert.deepEqual(b.lines.slice(-4), ["PC-1", await tr("Delivery_DeviceReceivedAt", await when(T)), (await tr("Delivery_LegacySeenAt", await when(T))) + unknown, unknown]);
  b = await show("seen", {}, [], { seen_at: T });
  assert.equal(b.items, 1);

  b = await show("received", { received_device_count: 1 }, [pc("PC-1", "received"), pc("PC-2", "sent")], { status: "done", done_at: T });
  assert.equal(b.lines[b.lines.length - 1], await tr("Delivery_DeviceDoneNoNeed"));

  assert.equal(await show("", null, [], { status: "pending", done_at: null }), null); // the server has nothing to tell, as for a cancelled order
});

test("The office panel shows the names of the order while the catalogs are late, without a false error, and keeps the input", async () => {
  await page.navigate(harness.base + "/office/office2000-coord-1/?theme=light&catalogsDelay=2500");
  await waitFor("document.querySelectorAll('#ordersTbody tr[data-row-idx]').length > 4", "rows");
  await openRow("ready");
  const here = "import('/js/core/store.js').then((m) => Boolean(m.store.catalogs))";
  const shown = () => page.eval("[" + q("#rpPrinterBtn") + ".textContent, " + q("#rpMaterialBtn") + ".textContent]");
  const chips = () => page.eval("Array.from(document.querySelectorAll('#rpFinishes .pp-chip.active')).map((n) => n.textContent).sort()");
  const errors = () => page.eval("Array.from(document.querySelectorAll('#rpContent [id$=Err]')).filter((n) => n.textContent).map((n) => n.id)");
  await setInput("rpCustInput", "Khach moi");
  const early = [await shown(), await chips(), await errors()];
  assert.equal(await page.eval(here), false, "the catalogs came too early for this test");
  // The printer list waits for the catalogs, which draw the panel again under it.
  await clickSelector(page, "#rpPrinterBtn");
  await waitFor(here, "catalogs");
  await waitFor("Boolean(document.querySelector('#rpFinishes button'))", "drawn with the catalogs");
  assert.match(early[0].join(), /^(Taimes|Mimaki|Roland|HP)[^\u2014]*,[^\u2014]+$/);
  assert.deepEqual([await shown(), await chips(), await errors()], early);
  assert.deepEqual(early[2], []);
  assert.equal(await page.eval(q("#rpCustInput") + ".value"), "Khach moi");
  await waitFor("Array.from(document.querySelectorAll('#sharedPopover [role=menuitem], #sharedPopover button')).some((n) => /Mimaki/.test(n.textContent))", "printers");
  const gap = await page.eval("(() => { const b = " + q("#rpPrinterBtn") + ".getBoundingClientRect(); const p = document.getElementById('sharedPopover').getBoundingClientRect(); return Math.min(Math.abs(p.top - b.bottom), Math.abs(b.top - p.bottom)); })()");
  assert.ok(gap < 20, "the list is " + gap + " px away from its button");
  await press(page, "Escape");
});

test("The comparison after a server change names both printers while this page knows neither", async () => {
  await boot();
  const { id } = await openRow("ready");
  await setInput("rpQtyInput", "7");
  await page.eval("import('/js/core/store.js').then(({ store }) => { store.catalogs.printers = []; return true; })");
  const names = await page.eval("import('/js/core/store.js').then(({ store }) => Array.from(new Set(store.rows.map((r) => r.printer).filter(Boolean))))");
  const mine = await page.eval("import('/js/core/store.js').then(({ store }) => store.rows.find((r) => r.id === " + Number(id) + ").printer)");
  const theirs = names.find((n) => n !== mine);
  await control({ order: { id: Number(id), printer_name: theirs }, event: "orders_changed", data: { order_ids: [Number(id)] } });
  await waitFor("Boolean(" + q("#rpConflict") + ")", "comparison");
  const cells = await page.eval("Array.from(document.querySelectorAll('#rpConflict tbody tr')).map((r) => Array.from(r.querySelectorAll('td')).map((c) => c.textContent))");
  assert.ok(cells.some((c) => c[0] === mine && c[1] === theirs), JSON.stringify(cells));
});
