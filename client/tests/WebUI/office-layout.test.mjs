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
  await app.eval("(document.querySelectorAll('#sharedPopover .gh-menu-item')[1].click(), true)"); // inside the 160 ms before the save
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
  await app.eval("(document.querySelectorAll('#sharedPopover .gh-menu-item')[1].click(), true)");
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
  await app.eval("(document.querySelectorAll('#sharedPopover .gh-menu-item')[1].click(), true)");
  await pause(1400);
  assert.equal((await saved()).sidebar_mode, undefined);
});

test("signing out waits for a layout save under way, but not for one that hangs", async () => {
  const mode = () => app.eval("import('/js/core/store.js').then((m) => m.call('GET', m.API.uiLayout)).then((r) => r.data.sidebar_mode)");
  const logout = () => app.eval("(document.getElementById('roleBtn').click(), Array.from(document.querySelectorAll('#sharedPopover .gh-menu-item')).pop().click(), true)");
  const gone = () => app.until(async () => (await app.control({})).writes.some((w) => w.path.endsWith("/auth/logout")), "signed out");
  // The harness gives the sign-in page to the next load after a sign-out: that must be this page leaving, not the one a test opens.
  const left = () => app.until(() => app.eval("document.readyState === 'complete' && Boolean(document.getElementById('loginForm'))"), "sign-in page");
  const pause = (ms) => new Promise((r) => setTimeout(r, ms));
  await app.open({ rows: 60 });
  await app.control({ faults: { slow_layout: { delay_ms: 700 } } });
  await app.click("#sidebarToggleBtn");
  await pause(300); // "slim" is on its way
  await app.eval("(document.getElementById('sidebarToggleBtn').click(), true)");
  await logout();
  await gone();
  await left();
  await pause(900);
  await app.open({ rows: 60, keepLayout: true });
  assert.notEqual(await mode(), "slim");
  await app.control({ faults: { slow_layout: { delay_ms: 7000 } } });
  await app.eval("(document.getElementById('sidebarToggleBtn').click(), true)");
  const from = Date.now();
  await logout();
  await gone();
  assert.ok(Date.now() - from < 4000, "signed out after " + (Date.now() - from) + " ms");
  await left();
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

const text = (key, ...args) => app.eval("import('/js/core/store.js').then((m) => m.t(" + [key, ...args].map((a) => JSON.stringify(a)).join(", ") + "))");
const has = (selector) => app.eval("Boolean(document.querySelector(" + JSON.stringify(selector) + "))");

test("the account menu tells a changed layout from the default one and stores it at once, also after a failed save", async () => {
  await app.open({ rows: 60 });
  const tag = async () => { await app.click("#roleBtn"); const s = await app.eval("document.querySelector('#sharedPopover .pop-tag').textContent"); await app.key("Escape"); return s; };
  const [plain, custom] = [await text("Office_LayoutDefault"), await text("Office_LayoutCustom")];
  assert.equal(await tag(), plain);
  // The save of the group is refused once: the menu entry sends it again.
  await app.eval("(() => { const f = window.fetch; window.fetch = (u, o) => { if (!o || o.method !== 'PUT') return f(u, o); window.fetch = f; window.refused = true; return Promise.resolve(new Response('{}', { status: 500 })); }; return true; })()");
  await app.click('[data-tree-group="reports"] .sb-tree-chev');
  await app.until(() => app.eval("window.refused === true"), "first save refused");
  assert.equal(await tag(), custom);
  await app.click("#roleBtn");
  assert.equal(await app.eval("document.querySelector('#sharedPopover .gh-menu-item .pop-user-sub').textContent"), await app.eval("import('/js/core/store.js').then((m) => m.store.user.username)"));
  await app.eval("(document.querySelectorAll('#sharedPopover .gh-menu-item')[0].click(), true)");
  const saved = await text("Office_LayoutSavedFormat", await app.eval("document.getElementById('roleUserName').textContent"));
  await app.until(async () => (await app.eval("document.getElementById('toastMsg').textContent")) === saved, "told");
  await app.open({ rows: 60, keepLayout: true });
  assert.equal(await app.eval("document.querySelector('[data-tree-group=\"reports\"]').dataset.expanded"), "false", "the group stays closed");
  await app.click("#roleBtn");
  await app.eval("(document.querySelectorAll('#sharedPopover .gh-menu-item')[1].click(), true)");
  await app.until(() => app.eval("document.querySelector('[data-tree-group=\"reports\"]').dataset.expanded === 'true'"), "open again after the reset");
  assert.equal(await tag(), plain);
});

test("after a reset a view opened for the first time has the default layout too, its tables included", async () => {
  await app.open({ rows: 60 });
  const put = (body) => app.eval("import('/js/core/store.js').then((m) => m.call('PUT', m.API.uiLayout, " + JSON.stringify(body) + ")).then((r) => r.ok)");
  assert.equal(await put({ patch: { reports_layout: { snap_open: true, split_dir: "right", snap_size: 333 } } }), true);
  assert.equal(await put({ table_id: "report-snapshots", patch: { columns: [{ key: "rev", width: 311, visible: true, frozen: false }] } }), true);
  await app.open({ rows: 60, keepLayout: true });
  await app.click("#roleBtn");
  await app.eval("(document.querySelectorAll('#sharedPopover .gh-menu-item')[1].click(), true)");
  const done = await text("Office_LayoutResetDone", await app.eval("document.getElementById('roleUserName').textContent"));
  await app.until(async () => (await app.eval("document.getElementById('toastMsg').textContent")) === done, "reset");
  await app.click('#mainNav .sb-sub-btn[data-tab="reports"]');
  await app.until(() => has("#repSnapPane"), "reports open");
  await app.until(() => app.eval("document.querySelectorAll('#repSnapshotsTable col').length > 0"), "columns");
  const seen = await app.eval("[document.getElementById('repSnapPane').offsetWidth, document.getElementById('repSnapPane').offsetHeight, Array.from(document.querySelectorAll('#repSnapshotsTable col')).map((c) => c.style.width)]");
  assert.ok(seen[0] > seen[1], "the pane is back below: " + JSON.stringify(seen));
  assert.equal(seen[2].includes("311px"), false);
});

test("tips show at once, not over a label in full view nor beside an open menu, and follow a click", async () => {
  await app.open({ rows: 60 });
  const tip = () => app.eval("(() => { const n = document.getElementById('pwTooltip'); return n.style.display === 'block' ? n.textContent : ''; })()");
  const over = async (selector) => { await app.mouse("mouseMoved", { x: 700, y: 500 }); await app.mouse("mouseMoved", await app.center(selector)); return tip(); };
  const dark = '#themeSeg [data-theme-mode="dark"]';
  const shows = async (selector, tipText) => app.until(async () => (await over(selector)) === tipText, "tip " + tipText); // a late scroll of the loading page hides a tip
  await shows(dark, await text("Theme_Dark"));
  await app.click(dark);
  const inUse = await text("Office_ThemeInUseFormat", await text("Theme_Dark"));
  await app.until(async () => (await tip()) === inUse, "tip after the click");
  assert.equal(await over('#mainNav [data-tab="calendar"]'), "");
  await app.click("#sidebarToggleBtn");
  await shows('#mainNav [data-tab="calendar"]', await text("Tab_Calendar"));
  await app.click("#ordersScopeBtn");
  assert.equal(await over("#ordersColsBtn"), "", "a menu is open");
  await app.key("Escape");
  assert.notEqual(await over("#ordersColsBtn"), "");
});

test("the slim menu fills the open entry and keeps a closed group closed; the list fades only where it scrolls on", async () => {
  await app.open({ rows: 60 });
  const group = '[data-tree-group="reports"]';
  await app.click(group + " .sb-tree-chev");
  await app.click("#sidebarToggleBtn");
  await app.click(group + " .sb-nav-btn");
  await app.until(() => has("#sharedPopover .pop-item.active svg"), "open entry marked");
  assert.equal(await app.eval("document.querySelector('" + group + "').dataset.expanded"), "false");
  await app.key("Escape");
  await app.click("#sidebarToggleBtn");
  const fades = () => app.eval("(() => { const d = document.getElementById('sbNav').dataset; return d.scrolled + ' ' + d.footFree; })()");
  await app.until(async () => (await fades()) === "false true", "all of it fits");
  await app.page.send("Emulation.setDeviceMetricsOverride", { width: 1440, height: 240, deviceScaleFactor: 1, mobile: false });
  await app.until(async () => (await fades()) === "false false", "more below");
  await app.eval("(document.getElementById('sbNav').scrollTop = 9999, true)");
  await app.until(async () => (await fades()) === "true true", "at the end");
  await app.page.send("Emulation.clearDeviceMetricsOverride");
});

test("Enter confirms from the reason field, the first reason is the one of the mockup, and a short reason is refused", async () => {
  await app.open({ rows: 60 });
  const ask = (cfg) => app.eval("import('/js/core/confirm-modal.js').then((m) => { window.answer = undefined; m.requestConfirm(" + JSON.stringify(cfg) + ").then((r) => { window.answer = r; }); return true; })");
  const focused = () => app.until(() => app.eval("document.activeElement.classList.contains('confirm-reason-pick')"), "reason field focused");
  const enter = async () => { await new Promise((r) => setTimeout(r, 500)); await app.key("Enter"); }; // sooner it would be the second half of the Enter before
  for (const [reasonGroup, first] of [["cancel_delete", "data_entry_correction"], ["reopen", "customer_file_updated"], ["complete", "data_entry_correction"]]) {
    await ask({ message: "?", requireReason: true, reasonGroup });
    await focused();
    await enter();
    await app.until(() => app.eval("window.answer !== undefined"), "answered");
    assert.equal(await app.eval("window.answer.reason_code"), first);
  }
  await ask({ message: "?", requireReason: true, reasonGroup: "complete" });
  await focused();
  await app.click("#pwConfirmCard .confirm-reason-pick");
  assert.equal(await has("#sharedPopover .pop-item.active svg"), true, "the chosen reason carries a check");
  await app.eval("(Array.from(document.querySelectorAll('#sharedPopover .pop-item')).pop().click(), true)");
  await app.type("...");
  await enter();
  assert.equal(await has("#pwConfirmCard .confirm-reason-err:not(.hidden)"), true);
  await app.key("Escape");
  const asks = await app.eval("import('/js/core/confirm-modal.js').then((m) => [m.askText('cancel', 'PW-1'), m.askText('cancel', 3), m.askText('complete', 'PW-1'), m.askText('soft-delete', 3), m.askText('soft-delete', 3, 2)])");
  assert.deepEqual(asks, [await text("Office_AskCancelFormat", "PW-1"), await text("Office_AskCancelManyFormat", 3), await text("Office_AskCompleteFormat", 1), await text("Office_AskSoftDeleteManyFormat", 3), await text("Office_AskSoftDeleteManyOpenFormat", 3, 2)]);
});

test("the month picker starts on the chosen month, has a way back to now and locks later months", async () => {
  await app.open({ rows: 60 });
  await app.eval("import('/js/core/pw-calendar-widget.js').then((m) => { window.picked = []; window.openMonths = (o) => m.openCalendar(document.getElementById('unitsBtn'), '2026-03', (v) => window.picked.push(v), Object.assign({ todayIso: '2026-05-20', mode: 'month', focus: true }, o)); return true; })");
  await app.eval("(window.openMonths({ maxMonth: '2026-04', quickLabel: 'Now', onQuick: () => window.picked.push('now') }), true)");
  assert.equal(await app.eval("document.activeElement.textContent"), "T3");
  assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('#pwWin11Cal .w11-my-btn')).map((b) => b.disabled).indexOf(true)"), 4);
  await app.click("#pwWin11Cal .w11-title-btn");
  assert.equal(await app.eval("document.querySelector('#pwWin11Cal .w11-my-btn.is-selected').textContent"), "2026");
  await app.click("#pwWin11Cal .w11-foot-btn");
  assert.deepEqual([await app.eval("window.picked"), await has("#pwWin11Cal.open")], [["now"], false]);
  await app.eval("(window.openMonths({}), true)");
  assert.equal(await has("#pwWin11Cal .w11-foot"), false);
  await app.key("Escape");
});

test("the arrow of the account button is muted, as in the mockup", async () => {
  await app.open({ rows: 60 });
  assert.equal(await app.eval("(() => { const n = document.querySelector('#roleBtn .sb-user-chev'); const muted = document.createElement('i'); muted.style.setProperty('color', 'var(--ink-muted)'); n.appendChild(muted); const same = getComputedStyle(n).color === getComputedStyle(muted).color; muted.remove(); return same; })()"), true);
});

test("a toast stays 3.2 seconds", async () => {
  await app.open({ rows: 60 });
  const ms = await app.eval("(async () => { const { showToast } = await import('/js/core/confirm-modal.js'); const box = document.getElementById('pwToast'); const from = performance.now(); showToast('x'); while (box.classList.contains('show')) await new Promise((r) => setTimeout(r, 20)); return performance.now() - from; })()");
  assert.ok(ms > 3100 && ms < 4200, String(ms));
});
