// Account menu and the saved layout of the Office shell.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

const heads = () => app.eval("Array.from(document.querySelectorAll('#ordersThead th[data-col-key]')).map((th) => th.dataset.colKey)");

test("the account menu names the user and puts the default layout back for good", async () => {
  await app.open({ rows: 60 });
  const defaults = await heads();
  await app.menuItem("material", "eye-off");
  assert.notDeepEqual(await heads(), defaults);
  await app.click("#roleBtn");
  assert.ok((await app.eval("document.getElementById('sharedPopover').textContent")).includes(await app.eval("document.getElementById('roleUserName').textContent")));
  await app.eval("(document.querySelectorAll('#sharedPopover .gh-menu-item')[0].click(), true)"); // inside the 160 ms before the save
  await app.until(async () => (await heads()).length === defaults.length, "default columns");
  await new Promise((r) => setTimeout(r, 300));
  await app.open({ rows: 60, keepLayout: true });
  assert.deepEqual(await heads(), defaults);
});

test("signing out asks about unsaved input, tells Core and leaves the page", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  const row = (await app.orders()).rows.find((r) => r.status === "draft");
  await app.click('#ordersTbody tr[data-id="' + row.id + '"] td[data-col-key="customer"]');
  await app.click("#rpCustInput");
  await app.type("chua luu");
  const logout = async () => { await app.click("#roleBtn"); await app.eval("(document.querySelectorAll('#sharedPopover .gh-menu-item')[1].click(), true)"); };
  await logout();
  await app.until(() => app.eval("!document.getElementById('pwConfirmModal').classList.contains('hidden')"), "question");
  await app.key("Escape");
  assert.equal((await app.control({})).writes.length, 0);
  await logout();
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(() => app.eval("document.readyState === 'complete' && !document.getElementById('ordersTable')"), "sign-in page");
  assert.ok((await app.control({})).writes.some((w) => w.path.endsWith("/auth/logout")));
});
