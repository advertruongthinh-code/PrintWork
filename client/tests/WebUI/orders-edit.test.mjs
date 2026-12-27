// Inline edit on the QA harness: revision sent, 409 shown and never overwritten silently, typing kept across scroll and refresh.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";

const MATERIAL_UNFIT = "V\u1eadt li\u1ec7u n\u00e0y kh\u00f4ng t\u01b0\u01a1ng th\u00edch v\u1edbi m\u00e1y in \u0111\u00e3 ch\u1ecdn.";
const MATERIAL_REQUIRED = "L\u1ec7nh \u0111\u00e3 ph\u00e1t h\u00e0nh ph\u1ea3i c\u00f3 v\u1eadt li\u1ec7u in.";
const MATERIAL_RETIRED = "V\u1eadt li\u1ec7u n\u00e0y \u0111\u00e3 ng\u1eebng d\u00f9ng. H\u00e3y ch\u1ecdn v\u1eadt li\u1ec7u kh\u00e1c.";
let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

const cell = (id, col) => '#ordersTbody tr[data-id="' + id + '"] td[data-col-key="' + col + '"]';
const rowsBy = async (status) => (await app.orders()).rows.filter((r) => r.status === status);
// Not on Taimes T5: the harness gives that printer materials it cannot take.
const draftOnScreen = async () => {
  const ids = await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).slice(0, 17).map((tr) => Number(tr.dataset.id))");
  return (await rowsBy("draft")).find((r) => r.printer !== "Taimes T5" && ids.includes(r.id));
};
const writes = async () => (await app.control({})).writes.filter((w) => !w.path.endsWith("/exports/xlsx"));
const edit = async (id, col) => {
  await app.dblclick(cell(id, col));
  await app.until(() => app.eval("Boolean(document.querySelector('tr.row-editing') && document.querySelector('tr.row-editing').contains(document.activeElement))"), "edit row");
};
const retype = async (text) => { await app.key("a", { ctrl: true }); await app.type(text); };

test("a draft saves on Enter with the revision that was read, only the changed field", async () => {
  await app.open({ rows: 60 });
  const row = await draftOnScreen();
  await edit(row.id, "customer");
  assert.equal(await app.eval("document.activeElement.dataset.editField"), "customer");
  await retype("Khach moi");
  await app.key("Enter");
  await app.until(() => app.eval("document.querySelector('" + cell(row.id, "customer") + "').textContent === 'Khach moi'"), "saved text");
  assert.deepEqual((await writes()).map((w) => [w.method, w.body]), [["PATCH", { expected_revision: row.revision, reason_code: null, reason_text: null, customer_name: "Khach moi" }]]);
  assert.equal(await app.eval("document.activeElement.id"), "ordersTableWrap");
});

test("Escape drops the input, read-only columns carry the lock, done orders do not open", async () => {
  await app.open({ rows: 60 });
  const row = await draftOnScreen();
  await edit(row.id, "code"); // read-only cell: the edit starts at the customer instead
  assert.equal(await app.eval("document.activeElement.dataset.editField"), "customer");
  assert.equal(await app.eval("document.querySelectorAll('tr.row-editing td[data-col-key=\"code\"] input, tr.row-editing td[data-col-key=\"area\"] input').length"), 0);
  await retype("x");
  await app.key("Escape");
  assert.equal(await app.eval("document.querySelector('tr.row-editing')"), null);
  assert.equal(await app.eval("document.querySelector('" + cell(row.id, "customer") + "').textContent"), row.customer);
  assert.equal(await app.eval("document.querySelectorAll('#ordersThead .col-ro-ico').length"), 4); // code, version, area, seenAt
  await app.dblclick(cell((await rowsBy("done"))[0].id, "customer"));
  await new Promise((r) => setTimeout(r, 200));
  assert.equal(await app.eval("document.querySelector('tr.row-editing')"), null);
  assert.deepEqual(await writes(), []);
});

test("the customer stops at the server's length limit", async () => {
  await app.open({ rows: 60 });
  await edit((await draftOnScreen()).id, "customer");
  await retype("x".repeat(201));
  assert.equal(await app.eval("document.activeElement.value.length"), 200);
  await app.key("Escape");
});

test("409: both versions are shown; the server's stays unless the user keeps theirs", async () => {
  for (const choice of ["server", "mine", "back"]) {
    await app.open({ rows: 60 });
    const row = await draftOnScreen();
    await edit(row.id, "customer");
    await retype("Cua toi");
    await app.control({ order: { id: row.id, customer_name: "Cua nguoi khac", note: "ghi chu moi" } });
    await app.key("Enter");
    const shown = await app.until(async () => { const x = await app.eval("Array.from(document.querySelectorAll('#ordersConflict td')).map((n) => n.textContent)"); return x.length ? x : null; }, "conflict rows");
    assert.deepEqual(shown, ["Cua toi", "Cua nguoi khac"]);
    assert.equal((await writes()).length, 1);
    assert.equal(await app.eval("document.activeElement.dataset.conflict"), "server");
    if (choice === "back") {
      await app.key("Escape");
      await app.until(() => app.eval("document.activeElement.dataset.editField === 'customer'"), "form again");
      assert.equal(await app.eval("document.activeElement.value"), "Cua toi");
      assert.equal((await writes()).length, 1);
      continue;
    }
    await app.click('#ordersConflict [data-conflict="' + choice + '"]');
    const want = choice === "mine" ? "Cua toi" : "Cua nguoi khac";
    await app.until(() => app.eval("document.querySelector('" + cell(row.id, "customer") + "').textContent === '" + want + "'"), want);
    const sent = await writes();
    assert.equal(sent.length, choice === "mine" ? 2 : 1);
    if (choice === "mine") {
      assert.equal(sent[1].body.expected_revision, row.revision + 1);
      assert.equal("notes" in sent[1].body, false); // the other user's note is not touched
    }
  }
});

test("a published order needs a reason, and its printer goes through change-printer", async () => {
  await app.open({ rows: 60 });
  const row = (await rowsBy("sync")).find((r) => r.printer !== "Roland VG3");
  await edit(row.id, "customer");
  await retype("Khach B");
  await app.click('tr.row-editing [data-edit-field="printer"]');
  assert.ok((await app.eval("document.getElementById('sharedPopover').textContent")).includes("Taimes T5 (3.2m)"));
  await app.click('#sharedPopover [data-pick="3"]');
  assert.equal(await app.eval("document.querySelector('tr.row-editing [data-edit-field=\"printer\"]').textContent"), "Roland VG3");
  await app.click('tr.row-editing [data-edit-field="customer"]');
  await app.key("Enter");
  await app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement)"), "reason dialog");
  assert.equal((await writes()).length, 0);
  await app.click("#pwConfirmCard .btn-primary");
  const sent = await app.until(async () => { const w = await writes(); return w.length === 2 ? w : null; }, "two writes");
  assert.deepEqual(sent.map((w) => [w.method, w.path.split("/").pop(), w.body.expected_revision, w.body.reason_code]), [
    ["POST", "change-printer", row.revision, "printer_maintenance_switch"], ["PATCH", String(row.id), row.revision + 1, "printer_maintenance_switch"]
  ]); // the new printer takes the saved material and size, so it goes first
  assert.equal(sent[0].body.printer_id, 3);
  assert.equal("printer_id" in sent[1].body, false);
});

test("typing survives a refresh and scrolling out of the window; a click outside saves", async () => {
  await app.open({ rows: 200, actor: "mgr-1" }); // no reason dialog for a manager
  const ids = await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).slice(0, 17).map((tr) => Number(tr.dataset.id))");
  const row = (await app.orders()).rows.find((r) => ids.includes(r.id) && r.printer !== "Taimes T5" && ["draft", "sync", "ready"].includes(r.status));
  await edit(row.id, "customer");
  await retype("Dang go");
  await app.control({ order: { id: (await rowsBy("done"))[0].id, customer_name: "Khac" }, event: "local.refresh", data: { scope: "orders", generation: 99 } });
  await new Promise((r) => setTimeout(r, 300));
  assert.equal(await app.eval("document.activeElement.value"), "Dang go");
  await app.scrollTo(5000);
  assert.equal(await app.eval("document.querySelector('tr.row-editing')"), null);
  await app.key("ArrowDown"); // any key brings the row back
  assert.equal(await app.eval("document.querySelector('tr.row-editing [data-edit-field=\"customer\"]').value"), "Dang go");
  await app.click("#ordersClearSorts, #appMainCol .orders-bottom-bar");
  await app.until(async () => (await writes()).length === 1, "saved by the click");
});

test("rows that wait for the end of an edit are not replaced by the older ones when the filter is applied again", async () => {
  await app.open({ rows: 60 });
  const row = await draftOnScreen();
  const other = (await app.orders()).rows.find((r) => r.status === "done");
  await edit(row.id, "customer");
  await app.control({ order: { id: other.id, customer_name: "Khac" }, event: "local.refresh", data: { scope: "orders", generation: 99 } });
  await app.until(() => app.eval("import('/js/core/store.js').then(({ store }) => store.rows.some((r) => r.id === " + other.id + " && r.customer === 'Khac'))"), "read again");
  await app.eval("(() => { const n = document.getElementById('ordersSearch'); n.value = '" + other.code + "'; n.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter' })); return true; })()");
  await app.key("Escape");
  const seen = await app.until(async () => { const x = await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-id=\"" + other.id + "\"] td[data-col-key=\"customer\"]'), (n) => n.textContent)"); return x.length ? x : null; }, "the other row");
  assert.deepEqual(seen, ["Khac"]);
});

test("a wrong size is refused before any request and the form stays", async () => {
  await app.open({ rows: 60 });
  await app.click("#ordersColsBtn");
  await app.click('#sharedPopover [data-pcol="qty"]');
  await app.key("Escape");
  const row = await draftOnScreen();
  await app.eval("(document.querySelector('th[data-col-key=\"qty\"]').scrollIntoView({ inline: 'center', block: 'nearest' }), true)");
  await edit(row.id, "qty");
  await retype("0");
  await app.key("Enter");
  await app.until(() => app.eval("Boolean(document.activeElement) && document.activeElement.dataset.editField === 'qty'"), "form kept");
  assert.equal(await app.eval("document.getElementById('pwToast').classList.contains('show')"), true);
  assert.deepEqual(await writes(), []);
});

test("a save that fails after another row was opened keeps its input and offers it again by order code", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  const ids = await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).slice(0, 14).map((tr) => Number(tr.dataset.id))");
  const [a, b] = (await app.orders()).rows.filter((r) => ["draft", "sync", "ready"].includes(r.status) && ["Roland VG3", "HP Latex 365"].includes(r.printer) && ids.includes(r.id));
  const line = "document.querySelector('[data-notice=unsaved-" + a.id + "]')";
  await edit(a.id, "customer");
  await retype("Khach giu lai");
  await app.control({ faults: { save: { status: 503, error_code: "server_unavailable", times: 1, delay_ms: 700 } } });
  await app.dblclick(cell(b.id, "customer"));
  await app.until(() => app.eval("Boolean(document.querySelector('tr.row-editing [data-edit-field=customer]')) && document.querySelector('tr.row-editing').textContent.includes('" + b.code + "')"), "second row open");
  await app.until(() => app.eval("Boolean(" + line + ")"), "unsaved line");
  assert.ok((await app.eval(line + ".textContent")).includes(a.code));
  assert.ok((await app.eval("document.querySelector('tr.row-editing').textContent")).includes(b.code)); // the open form is left alone
  await app.click("[data-notice=unsaved-" + a.id + "] button");
  await app.until(() => app.eval("document.activeElement.dataset.editField === 'customer' && document.activeElement.value === 'Khach giu lai'"), "input is back");
  await app.key("Enter");
  await app.until(() => app.eval("document.querySelector('" + cell(a.id, "customer") + "').textContent === 'Khach giu lai'"), "saved");
  assert.equal(await app.eval("Boolean(" + line + ")"), false);
});

test("the saved row shows at once, from the answer of the save", async () => {
  await app.open({ rows: 60 });
  const row = await draftOnScreen();
  await edit(row.id, "customer");
  await retype("Hien ngay");
  await app.control({ faults: { silent: true, load: { delay_ms: 3000 } } }); // no event, and the list answers late
  await app.key("Enter");
  await app.until(async () => (await writes()).length === 1, "saved");
  await new Promise((r) => setTimeout(r, 300));
  assert.equal(await app.eval("document.querySelector('" + cell(row.id, "customer") + "').textContent"), "Hien ngay");
  assert.equal(await app.exportLocked(), true); // until Core announces the new snapshot
});

const CATALOGS = {
  printers: [{ id: 1, name: "P1", max_width_mm: 1600 }, { id: 2, name: "P2", max_width_mm: 3200 }],
  materials: [{ id: 1, name: "M1" }, { id: 5, name: "M5" }],
  printer_materials: [{ printer_id: 1, material_ids: [1] }, { printer_id: 2, material_ids: [1, 5] }]
};
test("a printer that someone else has already changed to the same one leaves only the material to send, by PATCH", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  const ids = await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).slice(0, 17).map((tr) => Number(tr.dataset.id))");
  const row = (await rowsBy("ready")).find((r) => ids.includes(r.id));
  await app.control({ order: { id: row.id, printer_name: "Mimaki JV100", material_name: "Backlit", width_mm: 1000 } });
  await edit(row.id, "printer");
  for (const [field, id] of [["printer", 3], ["material", 2]]) {
    await app.click('tr.row-editing [data-edit-field="' + field + '"]');
    await app.click('#sharedPopover [data-pick="' + id + '"]');
  }
  await app.control({ order: { id: row.id, printer_name: "Roland VG3" } });
  await app.click('tr.row-editing [data-edit-field="customer"]');
  await app.key("Enter");
  await app.until(() => app.eval("Boolean(document.getElementById('ordersConflict'))"), "conflict asked");
  await app.click('#ordersConflict [data-conflict="mine"]');
  const sent = await app.until(async () => { const w = await writes(); return w.length === 2 ? w : null; }, "both writes");
  assert.deepEqual(sent.map((w) => [w.method, w.path.split("/").pop(), w.body.printer_id, w.body.material_id]), [["POST", "change-printer", 3, 2], ["PATCH", String(row.id), undefined, 2]]);
});
test("printer and material change together, before or after the size as the server accepts, and both editors share the limits", async () => {
  await app.open({ rows: 60 });
  const out = await app.eval(`(async () => {
    const f = await import("/js/core/order-fields.js");
    const { store } = await import("/js/core/store.js");
    store.catalogs = ${JSON.stringify(CATALOGS)};
    const base = f.valuesOf({ order: { customer_name: "A", printer_id: 1, material_id: 1, width_mm: 1500, height_mm: 900, quantity: 2, received_date: "2026-12-16" }, post_process_ids: [] });
    const routes = (from, change) => { const form = Object.assign({}, from, change); return f.saveRequests(7, true, from, form, f.changedKeys(Object.keys(f.FIELDS), from, form)).map((r) => [r[1].split("/").pop(), r[2], r[3]]); };
    const wide = Object.assign({}, base, { printer: 2, width: "2000", height: "1900" });
    const draft = (from, change) => Object.keys(f.problems(false, from, Object.assign({}, from, change)));
    const unfit = Object.assign({}, base, { material: 5 });
    return {
      both: routes(base, { printer: 2, material: 5 }),
      materialOnly: [routes(base, { material: 5 }), f.saveRequests(7, true, base, Object.assign({}, base, { material: 5 }), ["printer", "material"]).map((r) => r[0])],
      noneSaved: f.problems(true, Object.assign({}, base, { material: null }), Object.assign({}, base, { material: null, note: "x" })).material,
      emptied: [Object.keys(f.problems(true, base, Object.assign({}, base, { material: null }))), draft(base, { material: null })],
      oldPair: [draft(unfit, { note: "x" }), draft(unfit, { printer: 2 }), draft(base, { material: 5 })],
      retired: ((store.catalogs.materials[0].active = false), f.publishProblems(base, Object.assign({ path: "a" }, base, { performer: "p" })).material),
      sizeFirst: routes(wide, { printer: 1, width: "1500" }), // the new printer cannot take the old size
      bad: Object.keys(f.problems(true, base, Object.assign({}, base, { customer: " ", qty: "0", due: Date.parse("2026-12-15T10:00:00+07:00") / 1000, material: 5 }))),
      stale: ((pair) => Boolean(f.publishProblems(pair, pair).material))(Object.assign({}, base, { material: 5 })) // nobody touched it, the catalog changed
    };
  })()`);
  assert.deepEqual(out, {
    both: [["change-printer", { printer_id: 2, material_id: 5 }, ["printer", "material"]]],
    materialOnly: [[["7", { material_id: 5 }, ["material"]]], ["PATCH"]], // also with a printer that is the saved one again
    noneSaved: MATERIAL_REQUIRED, // nothing is unfit when nothing was saved
    emptied: [["material"], []], // only a draft may be without one
    oldPair: [[], [], ["material"]], // a pair nobody touched is no reason to hold the other fields
    retired: MATERIAL_RETIRED,
    sizeFirst: [["7", { width_mm: 1500 }, ["width"]], ["change-printer", { printer_id: 1 }, ["printer"]]],
    bad: ["customer", "due", "qty", "material"], stale: true
  });
});

const KEPT = "M\u00e1y ch\u1ee7 ch\u01b0a l\u01b0u thay \u0111\u1ed5i v\u1eadt li\u1ec7u. L\u1ec7nh v\u1eabn gi\u1eef v\u1eadt li\u1ec7u c\u0169.";
const text = (field) => app.eval("document.querySelector('tr.row-editing [data-edit-field=\"" + field + "\"]').textContent");
const choose = async (field, id) => { await app.click('tr.row-editing [data-edit-field="' + field + '"]'); await app.click('#sharedPopover [data-pick="' + id + '"]'); };
const enter = async () => { await app.click('tr.row-editing [data-edit-field="customer"]'); await app.key("Enter"); };
const keepMine = async () => {
  await app.until(() => app.eval("Boolean(document.getElementById('ordersConflict'))"), "conflict asked");
  await app.click('#ordersConflict [data-conflict="mine"]');
};
const asked = () => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement)");

for (const actor of ["mgr-1", "coord-1"]) for (const other of [false, true]) {
  test("a draft published meanwhile is not saved without a material: " + actor + (other ? ", on its old printer" : ", on the same new printer"), async () => {
    await app.open({ rows: 60, actor });
    const row = await draftOnScreen();
    await app.control({ order: { id: row.id, printer_name: "Mimaki JV100", material_name: "Backlit", width_mm: 1000 } });
    await edit(row.id, "printer");
    await choose("printer", 1);
    await app.control({ order: Object.assign({ id: row.id, published_at: Date.parse("2026-12-16T09:00:00+07:00"), file_version: 1 }, other ? {} : { printer_name: "Taimes T5", material_name: "Canvas" }) });
    await enter();
    await keepMine();
    await app.until(() => app.eval("Boolean(document.activeElement) && document.activeElement.dataset.editField === 'material'"), "led to the material");
    assert.equal((await writes()).length, 1); // the one that met the newer version
    // The other person's pair is fine, so the reason is only that the material is missing.
    assert.equal(await app.eval("document.getElementById('toastMsg').textContent"), other ? MATERIAL_UNFIT : MATERIAL_REQUIRED);
    await choose("material", 2);
    await enter();
    if (actor === "coord-1") {
      await app.until(asked, "reason, as the order is published now");
      await app.click("#pwConfirmCard .btn-primary");
    }
    const sent = await app.until(async () => { const w = await writes(); return w.length === 2 ? w[1] : null; }, "saved");
    assert.deepEqual([sent.method, sent.body.printer_id, sent.body.material_id, Boolean(sent.body.reason_code)], [...(other ? ["POST", 1] : ["PATCH", undefined]), 2, actor === "coord-1"]);
  });
}
test("a reason that was given is not asked again after a conflict", async () => {
  await app.open({ rows: 60 });
  const ids = await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).slice(0, 17).map((tr) => Number(tr.dataset.id))");
  const row = (await rowsBy("ready")).find((r) => ids.includes(r.id));
  await app.control({ order: { id: row.id, printer_name: "Mimaki JV100", width_mm: 1000, received_date: "2026-12-16", expected_delivery_at: null } });
  await edit(row.id, "customer");
  await retype("Khach C");
  await app.control({ order: { id: row.id, note: "x" } });
  await app.key("Enter");
  await app.until(asked, "reason");
  await app.click("#pwConfirmCard .btn-primary");
  await keepMine();
  const sent = await app.until(async () => { const w = await writes(); return w.length === 2 ? w : null; }, "sent again");
  assert.ok(sent[0].body.reason_code);
  assert.equal(sent[1].body.reason_code, sent[0].body.reason_code);
});
test("a reason for the printer is not reused when a conflict leaves only the other fields", async () => {
  await app.open({ rows: 60 });
  const ids = await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).slice(0, 17).map((tr) => Number(tr.dataset.id))");
  const row = (await rowsBy("ready")).find((r) => ids.includes(r.id));
  await app.control({ order: { id: row.id, printer_name: "Mimaki JV100", width_mm: 1000, received_date: "2026-12-16", expected_delivery_at: null } });
  await edit(row.id, "customer");
  await retype("Khach D");
  await choose("printer", 3);
  await app.control({ order: { id: row.id, printer_name: "Roland VG3" } });
  await enter();
  await app.until(asked, "reason for the printer");
  await app.click("#pwConfirmCard .btn-primary");
  await keepMine();
  await app.until(asked, "reason for the edit");
  assert.equal((await writes()).length, 1);
  await app.click("#pwConfirmCard .btn-primary");
  const sent = await app.until(async () => { const w = await writes(); return w.length === 2 ? w : null; }, "sent again");
  assert.deepEqual([sent[1].method, sent[1].body.customer_name, "printer_id" in sent[1].body], ["PATCH", "Khach D", false]);
  assert.ok(sent[1].body.reason_code);
  assert.notEqual(sent[1].body.reason_code, sent[0].body.reason_code);
});
test("a conflict whose newer version cannot be read keeps the typed text, unless the order is gone", async () => {
  for (const [status, error_code, kept] of [[503, "server_unavailable", true], [404, "order_not_found", false]]) {
    await app.open({ rows: 60 });
    const row = await draftOnScreen();
    await edit(row.id, "customer");
    await retype("Da go");
    await app.control({ order: { id: row.id, note: "x" }, faults: { [row.id]: { status, error_code } } });
    await app.key("Enter");
    await app.until(() => app.eval("document.getElementById('toastMsg').textContent !== ''"), "said");
    await new Promise((r) => setTimeout(r, 200));
    assert.equal(await app.eval("(document.querySelector('tr.row-editing [data-edit-field=\"customer\"]') || {}).value || null"), kept ? "Da go" : null);
  }
});
test("a new printer keeps a material it takes and empties one it does not, and a draft is saved with it empty", async () => {
  await app.open({ rows: 60 });
  const row = await draftOnScreen();
  await app.control({ order: { id: row.id, printer_name: "Mimaki JV100", material_name: "Backlit", width_mm: 1000 } });
  await edit(row.id, "printer");
  await choose("printer", 3);
  assert.equal(await text("material"), "Backlit");
  await choose("printer", 1); // Taimes T5 cannot take it
  assert.equal(await text("material"), "");
  assert.equal(await app.eval("document.getElementById('toastMsg').textContent"), MATERIAL_UNFIT);
  await choose("printer", 2); // the saved printer brings the saved material back
  assert.equal(await text("material"), "Backlit");
  await choose("printer", 1);
  await app.click('tr.row-editing [data-edit-field="customer"]');
  await app.key("Enter");
  const sent = await app.until(async () => { const w = await writes(); return w.length ? w : null; }, "saved");
  assert.deepEqual(sent.map((w) => [w.method, w.body.printer_id, w.body.material_id]), [["PATCH", 1, null]]);
  const saved = (await rowsBy("draft")).find((r) => r.id === row.id);
  assert.deepEqual([saved.printer, saved.material], ["Taimes T5", null]);
});
test("an older server keeps the material: the row shows it and says the change was not saved", async () => {
  await app.open({ rows: 60 });
  const row = await draftOnScreen();
  await app.control({ faults: { old_server: true }, order: { id: row.id, printer_name: "Mimaki JV100", material_name: "Backlit", width_mm: 1000 } });
  await edit(row.id, "printer");
  // The catalog on screen is behind: the server takes the pair, so an old one has no reason to refuse it.
  await app.eval("import('/js/core/store.js').then(({ store }) => { store.catalogs.printer_materials.find((x) => x.printer_id === 3).material_ids = [1, 2]; return true; })");
  await choose("printer", 3);
  await app.click('tr.row-editing [data-edit-field="customer"]');
  await app.key("Enter");
  await app.until(async () => (await app.eval("document.getElementById('toastMsg').textContent")) === KEPT, "said");
  assert.deepEqual((await writes()).map((w) => w.body.material_id), [null]);
  await app.until(async () => (await app.eval("(document.querySelector('tr.row-editing [data-edit-field=\"material\"]') || {}).textContent")) === "Backlit", "what the server holds");
});

test("a retired material stays while the printer stays, and goes with its own words when the printer changes", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  const ids = await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).slice(0, 17).map((tr) => Number(tr.dataset.id))");
  const row = (await rowsBy("ready")).find((r) => ids.includes(r.id));
  await app.control({ order: { id: row.id, printer_name: "Mimaki JV100", material_name: "Backlit", width_mm: 1000 } });
  await edit(row.id, "printer");
  await app.eval("import('/js/core/store.js').then(({ store }) => { store.catalogs.materials.find((m) => m.name === 'Backlit').active = false; return true; })");
  const material = () => app.eval("document.querySelector('tr.row-editing [data-edit-field=\"material\"]').textContent");
  const printer = async (id) => { await app.click('tr.row-editing [data-edit-field="printer"]'); await app.click('#sharedPopover [data-pick="' + id + '"]'); };
  await printer(2); // the one it has
  assert.equal(await material(), "Backlit");
  await printer(3); // takes it, but the material is out of use
  assert.equal(await material(), "");
  const toast = () => app.eval("document.getElementById('toastMsg').textContent");
  assert.equal(await toast(), MATERIAL_RETIRED);
  await app.eval("(document.getElementById('toastMsg').textContent = '', true)");
  await app.click('tr.row-editing [data-edit-field="customer"]');
  await app.key("Enter");
  await app.until(async () => (await toast()) === MATERIAL_RETIRED, "the same reason when the save is held");
  assert.deepEqual(await writes(), []);
});

test("a draft that never had a material is saved without one when its printer changes", async () => {
  await app.open({ rows: 60 });
  const row = await draftOnScreen();
  await app.control({ order: { id: row.id, printer_name: "Roland VG3", material_name: null } });
  await edit(row.id, "printer");
  await app.click('tr.row-editing [data-edit-field="printer"]');
  await app.click('#sharedPopover [data-pick="1"]');
  await app.click('tr.row-editing [data-edit-field="customer"]');
  await app.key("Enter");
  const sent = await app.until(async () => { const w = await writes(); return w.length ? w : null; }, "saved");
  assert.equal(sent[0].body.printer_id, 1);
  assert.equal("material_id" in sent[0].body, false);
});
