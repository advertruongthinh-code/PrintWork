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
  // The answer to the reset comes late: the save still waiting would then store the old columns after it.
  await app.eval("(() => { const f = window.fetch; window.fetch = async (u, o) => { const r = await f(u, o); if (o && o.method === 'DELETE') await new Promise((d) => setTimeout(d, 400)); return r; }; return true; })()");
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
  const logout = async () => { await app.click("#roleBtn"); await app.eval("(Array.from(document.querySelectorAll('#sharedPopover .gh-menu-item')).pop().click(), true)"); };
  await logout();
  await app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement)"), "question");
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

test("a pane pulled under half its smallest size is hidden, one pulled less snaps back, and a double click gives the normal size", async () => {
  await app.open({ rows: 60 });
  await app.click("#toggleDropzoneBtn");
  const size = (id, k) => app.eval("Math.round(document.getElementById('" + id + "').getBoundingClientRect()['" + k + "'])");
  const visible = (id) => app.eval("document.getElementById('" + id + "').classList.contains('visible')");
  for (const [bar, pane, k, min, normal, toggle] of [
    ["rightDockSplitter", "rightDock", "width", 300, 364, "#tb-orders [data-inspector-toggle]"], ["dzBottomSplitter", "ordersBottomDock", "height", 136, 164, "#toggleDropzoneBtn"]]) {
    const across = k === "width";
    // Leaves the button down with the pane at px.
    const pull = async (px) => {
      const at = await app.center("#" + bar);
      const by = (await size(pane, k)) - px;
      await app.mouse("mouseMoved", at);
      await app.mouse("mousePressed", at);
      const to = across ? { x: at.x + by, y: at.y } : { x: at.x, y: at.y + by };
      await app.mouse("mouseMoved", to);
      return to;
    };
    let at = await pull(min - 40);
    assert.equal(await size(pane, k), min - 40, pane + " follows the pointer under its smallest size");
    assert.equal(await visible("pwHideWash"), false);
    await app.mouse("mouseReleased", at);
    await app.until(async () => (await size(pane, k)) === min, pane + " snaps back");
    await app.dblclick("#" + bar);
    await app.until(async () => (await size(pane, k)) === normal, pane + " normal size");
    at = await pull(min / 2 - 10);
    assert.deepEqual([await visible("pwHideWash"), await visible("pwHidePill")], [true, true]);
    await app.mouse("mouseReleased", at);
    assert.equal(await visible("pwHideWash"), false);
    await app.until(async () => (await size(pane, k)) === 0, pane + " hidden");
    await app.click(toggle);
    assert.equal(await size(pane, k), normal, pane + " comes back with the size it had");
  }
  await app.eval("(document.getElementById('dzBottomSplitter').focus(), true)");
  await app.key("End");
  assert.equal(await size("ordersBottomDock", "height"), (await size("view-orders", "height")) - 180);
});

test("a slow save never lands after a newer one or after the reset", async () => {
  await app.open({ rows: 60 });
  const saved = () => app.eval("import('/js/core/store.js').then((m) => m.call('GET', m.API.uiLayout)).then((r) => r.data)");
  const pause = (ms) => new Promise((r) => setTimeout(r, ms));
  await app.control({ faults: { slow_layout: { delay_ms: 900 } } });
  await app.click("#sidebarToggleBtn");
  await pause(300); // the first save is on its way
  await app.click("#toggleDropzoneBtn");
  await pause(1400);
  assert.deepEqual([(await saved()).sidebar_mode, (await saved()).dropzone_pinned], ["slim", true]);
  await app.control({ faults: { slow_layout: { delay_ms: 900 } } });
  await app.click("#sidebarToggleBtn");
  await pause(300);
  await app.click("#roleBtn");
  await app.eval("(document.querySelectorAll('#sharedPopover .gh-menu-item')[0].click(), true)");
  await pause(1400);
  assert.equal((await saved()).sidebar_mode, undefined);
});

test("signing out waits for a layout save under way, but not for one that hangs", async () => {
  const mode = () => app.eval("import('/js/core/store.js').then((m) => m.call('GET', m.API.uiLayout)).then((r) => r.data.sidebar_mode)");
  const logout = () => app.eval("(document.getElementById('roleBtn').click(), Array.from(document.querySelectorAll('#sharedPopover .gh-menu-item')).pop().click(), true)");
  const gone = () => app.until(async () => (await app.control({})).writes.some((w) => w.path.endsWith("/auth/logout")), "signed out");
  const pause = (ms) => new Promise((r) => setTimeout(r, ms));
  await app.open({ rows: 60 });
  await app.control({ faults: { slow_layout: { delay_ms: 700 } } });
  await app.click("#sidebarToggleBtn");
  await pause(300); // "slim" is on its way
  await app.eval("(document.getElementById('sidebarToggleBtn').click(), true)");
  await logout();
  await gone();
  await pause(900);
  await app.open({ rows: 60, keepLayout: true });
  assert.notEqual(await mode(), "slim");
  await app.control({ faults: { slow_layout: { delay_ms: 7000 } } });
  await app.eval("(document.getElementById('sidebarToggleBtn').click(), true)");
  const from = Date.now();
  await logout();
  await gone();
  assert.ok(Date.now() - from < 4000, "signed out after " + (Date.now() - from) + " ms");
});

test("signing out also asks while a row is being edited or an unsaved row waits", async () => {
  await app.open({ rows: 60, actor: "mgr-1" });
  const logout = async () => { await app.eval("(document.getElementById('roleBtn').click(), Array.from(document.querySelectorAll('#sharedPopover .gh-menu-item')).pop().click(), true)"); };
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

test("at 200 % zoom on a 1366 px screen Save and Open file stay in reach, and the wide layout comes back", async () => {
  const size = (width, height) => app.page.send("Emulation.setDeviceMetricsOverride", { width, height, deviceScaleFactor: 1, mobile: false });
  const reach = (id) => app.eval("(() => { const n = document.getElementById(" + JSON.stringify(id) + "); if (!n) return false; const r = n.getBoundingClientRect(); return r.right <= innerWidth && r.bottom <= innerHeight && r.width > 0 && n.contains(document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2)); })()");
  try {
    await app.open({ rows: 60 });
    const docked = () => app.eval("[document.getElementById('pwSidebar').getBoundingClientRect().width, document.getElementById('rightDock').offsetWidth]");
    const before = await docked();
    await size(683, 384);
    await app.until(() => app.eval("document.getElementById('ordersTableWrap').clientWidth > 500"), "room for the table");
    const row = (await app.orders()).rows.find((r) => r.status === "ready");
    await app.click("#ordersSearch");
    await app.type("ma_lenh:=" + row.code);
    await app.key("Enter");
    await app.click('#ordersTbody tr[data-id="' + row.id + '"] td[data-col-key="code"]');
    await app.click("#tb-orders [data-inspector-toggle]");
    await app.until(async () => (await reach("rpSaveBtn")) && (await reach("rpOpenFileBtn")), "both buttons");
    assert.ok(await app.eval("document.getElementById('rpTabPanel').clientHeight >= 90"));
    await app.click("#rpCustInput");
    await app.type("x");
    assert.equal(await reach("rpSaveBtn"), true);
    await app.key(".", { ctrl: true });
    await app.until(async () => !(await reach("rpSaveBtn")), "closed again");
    await new Promise((r) => setTimeout(r, 250)); // a save of the layout would have left by now
    await size(1440, 900);
    await app.until(async () => JSON.stringify(await docked()) === JSON.stringify(before), "wide layout");
    await app.open({ rows: 60, keepLayout: true });
    await app.until(async () => JSON.stringify(await docked()) === JSON.stringify(before), "saved layout untouched");
  } finally {
    await app.page.send("Emulation.clearDeviceMetricsOverride");
  }
});
