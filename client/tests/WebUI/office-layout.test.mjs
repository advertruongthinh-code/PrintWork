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

test("sidebar, detail panel and tray come back at the size they were left, and reset to the defaults", async () => {
  await app.open({ rows: 60 });
  const sizes = () => app.eval("['pwSidebar', 'rightDock', 'ordersBottomDock'].map((id) => { const r = document.getElementById(id).getBoundingClientRect(); return Math.round(id === 'ordersBottomDock' ? r.height : r.width); })");
  const settled = async () => { let was; await app.until(async () => { const now = JSON.stringify(await sizes()); const same = now === was; was = now; return same; }, "sizes settled"); return sizes(); };
  const defaults = await settled();
  const drag = async (id, dx, dy) => { const at = await app.center("#" + id); await app.drag(at, { x: at.x + dx, y: at.y + dy }); };
  await drag("sidebarEdge", 60, 0);
  await drag("rightDockSplitter", -50, 0);
  await app.click("#toggleDropzoneBtn");
  await drag("dzBottomSplitter", 0, -40);
  const left = await settled();
  assert.deepEqual(left, [308, defaults[1] + 50, 204]);
  await new Promise((r) => setTimeout(r, 250)); // debounce
  await app.open({ rows: 60, keepLayout: true });
  assert.deepEqual(await settled(), left);
  await app.click("#roleBtn");
  await app.eval("(document.querySelectorAll('#sharedPopover .gh-menu-item')[0].click(), true)");
  await app.until(async () => JSON.stringify(await sizes()) === JSON.stringify(defaults), "defaults");
});

test("signing out also asks while a row is being edited or an unsaved row waits", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  const logout = async () => { await app.eval("(document.getElementById('roleBtn').click(), document.querySelectorAll('#sharedPopover .gh-menu-item')[1].click(), true)"); };
  const asked = () => app.until(() => app.eval("!document.getElementById('pwConfirmModal').classList.contains('hidden') && document.getElementById('pwConfirmModal').contains(document.activeElement)"), "question");
  const ids = await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).slice(0, 14).map((tr) => Number(tr.dataset.id))");
  const row = (await app.orders()).rows.find((r) => ["draft", "sync", "ready"].includes(r.status) && ["Roland VG3", "HP Latex 365"].includes(r.printer) && ids.includes(r.id));
  await app.dblclick('#ordersTbody tr[data-id="' + row.id + '"] td[data-col-key="customer"]');
  await app.until(() => app.eval("document.activeElement.dataset.editField === 'customer'"), "row open");
  await app.type("dang go");
  await logout(); // by keyboard: nothing was clicked outside the row
  await asked();
  await app.key("Escape");
  // A save that failed leaves the input behind as a line.
  await app.eval("import('/js/core/notice-bar.js').then((m) => m.setNotice('unsaved-1', { text: 'x' }))");
  await app.eval("(document.querySelector('tr.row-editing input').focus(), true)");
  await app.key("Escape");
  await logout();
  await asked();
  await app.key("Escape");
  assert.equal((await app.control({})).writes.some((w) => w.path.endsWith("/auth/logout")), false);
});
