// The tray "Khay nhap file in": refused files, late answers and double clicks.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

const pick = () => app.eval("(document.getElementById('dzList').dispatchEvent(new MouseEvent('dblclick', { bubbles: true })), true)");
const notice = () => app.eval("document.querySelector('[data-notice=tray]') && document.querySelector('[data-notice=tray]').textContent");

test("files the picker could not add are named with the reason", async () => {
  await app.open({ rows: 60 });
  await app.control({ picked: { rejected: [{ rel_path: "ban_ve.docx", reason: "unsupported_extension" }, { rel_path: "2026-12/Mat.tif", reason: "not_found" }, { rel_path: "La.tif", reason: "something_new" }] } });
  await pick();
  const text = await app.until(notice, "refused files");
  assert.match(text, /ban_ve\.docx: \S/);
  assert.match(text, /Mat\.tif: \S/);
  assert.match(text, /La\.tif: \S/);
  await app.control({ picked: { rejected: [] } });
  await pick();
  await app.until(async () => (await notice()) === null, "all accepted");
});

const names = () => app.eval("Array.from(document.querySelectorAll('#dzList .dz-item')).map((n) => n.dataset.dz)");
test("an old tray answer does not bring a removed file back", async () => {
  await app.open({ rows: 60 });
  await app.click("#toggleDropzoneBtn");
  const [first, ...rest] = await names();
  await app.control({ faults: { tray: { delay_ms: 900 } }, event: "local.refresh", data: { scope: "dropzone", generation: 7 } });
  await new Promise((r) => setTimeout(r, 100)); // the slow read is on its way
  await app.control({ faults: { silent: true } });
  await app.click("#dzDeleteBtn");
  await app.until(() => app.eval("Boolean(document.querySelector('#pwConfirmCard .btn-danger'))"), "question");
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(async () => (await names()).length === rest.length, "removed");
  await new Promise((r) => setTimeout(r, 1000)); // the slow answer has arrived
  assert.deepEqual(await names(), rest);
  assert.ok(first);
});

test("a second click on the draft button while the first one runs creates nothing", async () => {
  await app.open({ rows: 60 });
  await app.control({ faults: { draft: { delay_ms: 500 } } });
  await app.click("#newOrderBtn");
  await app.click("#newOrderBtn");
  await app.until(async () => (await app.orders()).rows.length === 61, "one draft");
  await app.until(() => app.eval("!document.getElementById('newOrderBtn').disabled"), "button back");
  assert.equal((await app.control({})).writes.filter((w) => w.path.endsWith("/batch-draft")).length, 1);
});
