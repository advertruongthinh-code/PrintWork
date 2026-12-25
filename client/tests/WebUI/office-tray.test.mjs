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
