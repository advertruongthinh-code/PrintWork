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
  await app.click("#dzList .dz-item");
  await app.click("#dzDeleteBtn"); // up to five files go at once
  await app.until(async () => (await names()).length === rest.length, "removed");
  await new Promise((r) => setTimeout(r, 1000)); // the slow answer has arrived
  assert.deepEqual(await names(), rest);
  assert.ok(first);
});

test("a draft from the tray is received today, so the default week shows it", async () => {
  await app.open({ rows: 60 });
  await app.click("#ordersScopeBtn");
  await app.click('#sharedPopover [data-scope="current_week"]');
  await app.until(() => app.eval("document.getElementById('ordersTableWrap').dataset.loadedScope === 'current_week'"), "week");
  const before = new Set((await app.orders()).rows.map((r) => r.id));
  await app.click("#newOrderBtn");
  const draft = await app.until(async () => (await app.orders()).rows.find((r) => !before.has(r.id)), "draft");
  await app.until(() => app.eval("Boolean(document.querySelector('#ordersTbody tr[data-id=\"" + draft.id + "\"]'))"), "its row in the week");
  assert.equal(draft.received_sort, await app.eval("import('/js/core/store.js').then((m) => m.store.todayIso)"));
});

test("a second click on the draft button while the first one runs creates nothing", async () => {
  await app.open({ rows: 60 });
  await app.control({ faults: { draft: { delay_ms: 500 } } });
  await app.eval("(document.getElementById('newOrderBtn').focus(), true)");
  await app.key("Enter");
  await app.click("#newOrderBtn");
  await app.until(async () => (await app.orders()).rows.length === 61, "one draft");
  await app.until(() => app.eval("document.getElementById('newOrderBtn').getAttribute('aria-busy') === null && document.getElementById('newOrderBadge').textContent === '0'"), "button back");
  assert.equal(await app.eval("document.activeElement.id"), "newOrderBtn"); // the keyboard stays where it was
  assert.equal((await app.control({})).writes.filter((w) => w.path.endsWith("/batch-draft")).length, 1);
});

// n files that can become drafts, then `attached` ones that cannot.
const fill = (n, attached = 0) => app.eval("import('/js/core/store.js').then((m) => (m.setTray(Array.from({ length: " + (n + attached) + " }, (_, i) => Object.assign({}, m.store.dropzone[0], { rel_path: '2026-12/F' + i + '.tif', state: i < " + n + " ? (i ? 'ready' : 'stale_gt_7d') : 'attached' }))), true))");
const all = async () => { await app.eval("(document.getElementById('dzList').focus(), true)"); await app.key("a", { ctrl: true }); };
const sent = async (end) => (await app.control({})).writes.filter((w) => w.path.endsWith(end));
const asked = () => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement)");
const toast = () => app.eval("document.getElementById('toastMsg').textContent");
const question = () => app.eval("document.getElementById('pwConfirmMsg').textContent");
const draftSizes = async () => (await sent("/batch-draft")).map((w) => w.body.dropzone_rel_paths.length);
const openTray = async () => { await app.open({ rows: 60 }); await app.click("#toggleDropzoneBtn"); };

test("only files that can become drafts are counted, asked about and sent", async () => {
  await openTray();
  await fill(0, 3);
  await all();
  await app.click("#newOrderBtn");
  await app.until(async () => (await toast()) === await app.eval("import('/js/core/store.js').then((m) => m.t('Msg_DropzoneNoSelectableFiles'))"), "told");
  assert.deepEqual(await draftSizes(), []);
  await fill(5, 3);
  await all();
  await app.click("#newOrderBtn"); // five: no question
  await app.until(async () => (await draftSizes()).length === 1, "five sent");
  await openTray();
  await fill(100, 3);
  await all();
  await app.click("#newOrderBtn");
  await app.until(asked, "question");
  assert.match(await question(), /\b100\b/);
  await app.click("#pwConfirmCard .btn-primary");
  await app.until(async () => (await draftSizes()).length === 1, "a hundred sent");
  assert.deepEqual(await draftSizes(), [100]);
});

test("the badge and the tip of the draft button count only files that can become drafts", async () => {
  const shown = () => app.eval("[document.getElementById('newOrderBadge').textContent, document.getElementById('newOrderBadge').classList.contains('hidden'), document.getElementById('newOrderBtn').dataset.tip, document.getElementById('dzDeleteBtn').disabled]");
  await openTray();
  await fill(2, 3);
  await all();
  const [count, hidden, tip] = await shown();
  assert.deepEqual([count, hidden], ["2", false]);
  assert.match(tip, /2/);
  await fill(0, 3);
  await all();
  const none = await shown();
  assert.deepEqual([none[0], none[1], none[3]], ["0", true, false]); // they can still be removed
  assert.doesNotMatch(none[2], /\d/);
});

test("files that leave the tray while the question is open are not sent", async () => {
  await openTray();
  await fill(8);
  await all();
  await app.click("#newOrderBtn");
  await app.until(asked, "question");
  await fill(6, 2);
  await app.click("#pwConfirmCard .btn-primary");
  await app.until(async () => (await draftSizes()).length === 1, "sent");
  assert.deepEqual(await draftSizes(), [6]);
});

test("a removal that stops half way says how many files are already gone", async () => {
  await openTray();
  await fill(101);
  await app.control({ faults: { remove_after: 1 }, dropzone: await app.eval("import('/js/core/store.js').then((m) => m.store.dropzone)") });
  await all();
  await app.click("#dzDeleteBtn");
  await app.until(asked, "question");
  await app.click("#pwConfirmCard .btn-danger");
  const gone = "import('/js/core/store.js').then((m) => [m.t('Office_FilesRemoved', 100), m.t('Err_server_unavailable')])";
  await app.until(async () => (await sent("/files/remove")).length === 2, "two parts");
  const [removed, why] = await app.eval(gone);
  await app.until(async () => { const s = await toast(); return s.includes(removed) && s.includes(why); }, "both told");
});

test("a double click on the draft button leaves the question open", async () => {
  await openTray();
  await fill(6);
  await all();
  const at = await app.center("#newOrderBtn");
  await app.clickAt(at, undefined, 1);
  await app.until(asked, "question");
  await app.clickAt(at, undefined, 2);
  assert.equal(await asked(), true);
  await app.clickAt(at, undefined, 1); // a click of its own beside the card still closes it
  await app.until(async () => !(await asked()), "closed");
});

test("more than 5 files are asked about first, more than 100 make no drafts and are removed in parts", async () => {
  await openTray();
  await fill(6);
  await all();
  await app.click("#newOrderBtn");
  await app.until(asked, "question");
  await app.key("Escape");
  await app.until(async () => !(await asked()), "closed");
  assert.equal((await sent("/batch-draft")).length, 0);
  await fill(101);
  await all();
  await app.click("#newOrderBtn");
  await app.until(() => app.eval("document.getElementById('toastMsg').textContent.includes('101')"), "told");
  assert.equal(await asked(), false);
  assert.equal((await sent("/batch-draft")).length, 0);
  await app.click("#dzDeleteBtn");
  await app.until(asked, "question");
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(async () => (await sent("/files/remove")).length === 2, "two parts");
  assert.deepEqual((await sent("/files/remove")).map((w) => w.body.rel_paths.length), [100, 1]);
});

const picks = async () => (await app.control({})).writes.filter((w) => w.path.endsWith("/dropzone/pick")).length;
test("the tray header has a button for the file picker: by Tab, one request per Enter, the double click stays", async () => {
  await app.open({ rows: 60 });
  await app.click("#toggleDropzoneBtn");
  await app.control({ faults: { pick: { delay_ms: 400 } } });
  await app.eval("(document.getElementById('toggleDropzoneBtn').focus(), true)");
  for (let i = 0; i < 400 && (await app.eval("document.activeElement.id")) !== "dzPickBtn"; i++) await app.key("Tab", { shift: true });
  assert.equal(await app.eval("document.activeElement.id + '|' + document.activeElement.getAttribute('aria-label')"), "dzPickBtn|Ch\u1ecdn t\u1ec7p");
  await app.key("Enter");
  await app.key("Enter"); // the picker is still open
  await app.until(async () => (await picks()) === 1, "asked");
  await new Promise((r) => setTimeout(r, 600)); // answered
  assert.equal(await picks(), 1);
  assert.equal(await app.eval("document.activeElement.id"), "dzPickBtn");
  await pick();
  await app.until(async () => (await picks()) === 2, "double click");
});

test("the picker button fits in the tray at 100, 150 and 200 % zoom", async () => {
  try {
    for (const [width, height] of [[1366, 768], [911, 512], [683, 384]]) {
      await app.page.send("Emulation.setDeviceMetricsOverride", { width, height, deviceScaleFactor: 1, mobile: false });
      await app.open({ rows: 60 });
      await app.mouse("mouseMoved", await app.center("#toggleDropzoneBtn")); // the floating tray
      await app.until(() => app.eval(`(() => {
        const box = (id) => document.getElementById(id).getBoundingClientRect();
        const [b, title, del] = [box("dzPickBtn"), box("dzCount"), box("dzDeleteBtn")];
        return title.right <= b.left && b.right <= del.left && del.right <= innerWidth && b.width >= 24 && b.height >= 24
          && document.getElementById("dzPickBtn").contains(document.elementFromPoint(b.left + b.width / 2, b.top + b.height / 2));
      })()`), "in reach at " + width);
    }
  } finally {
    await app.page.send("Emulation.setDeviceMetricsOverride", { width: 1440, height: 900, deviceScaleFactor: 1, mobile: false });
  }
});

test("files this window added are picked, told and shown on the button; six or more are asked about before they go", async () => {
  await openTray();
  await app.key("Escape");
  const had = (await names()).length;
  const old = await app.eval("import('/js/core/store.js').then((m) => m.store.dropzone)");
  const fresh = Array.from({ length: 5 }, (_, i) => Object.assign({}, old[0], { rel_path: "2026-12/moi-" + i + ".tif", state: "ready" }));
  await app.control({ dropzone: fresh.concat(old), picked: { added: fresh.map((f) => f.rel_path) } });
  await app.click("#dzPickBtn");
  await app.until(async () => (await names()).length === had + 5, "new files");
  assert.equal(await toast(), await app.eval("import('/js/core/store.js').then((m) => m.t('Office_FilesReceived', 5))"));
  assert.equal(await app.eval("document.getElementById('toggleDropzoneBtn').classList.contains('dz-drop-success')"), true);
  const picked = () => app.eval("Array.from(document.querySelectorAll('#dzList .dz-item.selected'), (n) => n.dataset.dz)");
  assert.deepEqual(await picked(), fresh.map((f) => f.rel_path));
  await app.until(() => app.eval("!document.getElementById('toggleDropzoneBtn').classList.contains('dz-drop-success')"), "the mark goes");
  await app.click('#dzList .dz-item[data-dz="' + old[0].rel_path + '"]', { ctrl: true });
  await app.click("#dzDeleteBtn");
  await app.until(asked, "six are asked about");
  await app.key("Escape");
  await app.click('#dzList .dz-item[data-dz="' + old[0].rel_path + '"]', { ctrl: true });
  await app.click("#dzDeleteBtn");
  await app.until(async () => (await names()).length === had, "five go at once");
});

test("a file another account puts in the shared tray is drawn, not picked; a drop on this window is", async () => {
  await openTray();
  await app.key("Escape");
  const old = await app.eval("import('/js/core/store.js').then((m) => m.store.dropzone)");
  const file = (name) => Object.assign({}, old[0], { rel_path: "2026-12/" + name + ".tif", state: "ready" });
  const picked = () => app.eval("Array.from(document.querySelectorAll('#dzList .dz-item.selected'), (n) => n.dataset.dz)");
  const theirs = [file("theirs")].concat(old);
  await app.control({ dropzone: theirs, event: "local.refresh", data: { scope: "dropzone", generation: 70 } });
  await app.until(async () => (await names()).length === theirs.length, "drawn");
  assert.deepEqual([await picked(), await app.eval("document.getElementById('dzDeleteBtn').disabled"), await app.eval("document.getElementById('toggleDropzoneBtn').classList.contains('dz-drop-success')")], [[], true, false]);
  // Core tells the page which files its own drop added; the refresh that follows is for everybody.
  const both = [file("mine")].concat(theirs);
  await app.control({ dropzone: both, event: "local.tray_added", data: { added: ["2026-12/mine.tif"], items: both } });
  await app.until(async () => (await picked()).length === 1, "picked");
  await app.control({ event: "local.refresh", data: { scope: "dropzone", generation: 71 } });
  assert.deepEqual(await picked(), ["2026-12/mine.tif"]);
  assert.equal(await toast(), await app.eval("import('/js/core/store.js').then((m) => m.t('Office_FilesReceived', 1))"));
});

test("the tray and its button turn blue while files are held over the window", async () => {
  await openTray();
  const blue = () => app.eval("['toggleDropzoneBtn', 'dropzoneDrawer'].map((id) => { const n = document.getElementById(id); return [n.classList.contains('dz-drop-hover'), getComputedStyle(n).boxShadow.includes('0.24')]; })");
  const is = (on) => app.until(async () => (await blue()).flat().every((x) => x === on), on ? "blue" : "plain");
  await is(false);
  await app.control({ event: "local.tray_drag", data: { over: true } });
  await is(true);
  await app.control({ event: "local.tray_drag", data: { over: false } }); // left, dropped or Esc
  await is(false);
});

test("a box drawn over the tray redraws it only when the pick changes", async () => {
  await openTray();
  await fill(6);
  const at = await app.eval("(() => { const r = document.getElementById('dzItem0').getBoundingClientRect(); return { x: r.left + 10, y: r.top + 10 }; })()");
  await app.mouse("mousePressed", at);
  await app.mouse("mouseMoved", { x: at.x + 8, y: at.y });
  await app.eval("(window.card = document.getElementById('dzItem0'), true)");
  await app.mouse("mouseMoved", { x: at.x + 12, y: at.y + 4 });
  assert.equal(await app.eval("window.card === document.getElementById('dzItem0')"), true);
  await app.mouse("mouseReleased", { x: at.x + 12, y: at.y + 4 });
});

test("a box drawn over the tray picks picks the files it touches; an empty spot picks none", async () => {
  await openTray();
  await fill(6);
  const box = (i) => app.eval("(() => { const r = document.getElementById('dzItem" + i + "').getBoundingClientRect(); return { x: r.left + 10, y: r.top + 10 }; })()");
  const count = () => app.eval("document.querySelectorAll('#dzList .dz-item.selected').length");
  const [a, b] = [await box(0), await box(2)];
  await app.mouse("mousePressed", a);
  await app.mouse("mouseMoved", { x: a.x + 3, y: a.y });
  assert.equal(await count(), 1); // under 6 px it is still a click
  await app.mouse("mouseMoved", { x: b.x, y: a.y + 5 });
  assert.equal(await count(), 3);
  assert.equal(await app.eval("getComputedStyle(document.getElementById('marqueeBox')).display"), "block");
  await app.mouse("mouseReleased", { x: b.x, y: a.y + 5 });
  assert.equal(await app.eval("getComputedStyle(document.getElementById('marqueeBox')).display"), "none");
  await fill(1);
  const list = await app.center("#dzList");
  await app.clickAt(list); // one card leaves the middle free
  assert.equal(await count(), 0);
});

test("new drafts are selected in the table and open in the detail panel", async () => {
  await openTray();
  await fill(1);
  await all();
  await app.click("#newOrderBtn");
  const draft = await app.until(async () => { const r = (await app.orders()).rows; return r.length === 61 && r.reduce((x, y) => (y.id > x.id ? y : x)); }, "draft");
  await app.until(() => app.eval("(() => { const s = document.querySelectorAll('#ordersTbody tr.selected'); return s.length === 1 && s[0].dataset.id === '" + draft.id + "'; })()"), "selected");
  await app.until(async () => (await app.eval("document.getElementById('rightPanel').textContent")).includes(draft.code), "open");
});

const created = async () => (await app.control({})).writes.filter((w) => w.method === "POST" && w.path === "/local/api/orders");
// No file picked in the tray, then the button.
const emptyDraft = async (actor = "coord-1") => {
  await app.open({ rows: 60, actor });
  await app.eval("document.getElementById('newOrderBtn').focus()");
  await app.until(() => app.eval("document.getElementById('newOrderBadge').textContent === '1'"), "preselected file");
  await app.eval("(document.getElementById('dropzoneDrawer').classList.contains('hidden') || !document.getElementById('dzList').offsetParent) && document.getElementById('toggleDropzoneBtn').click()");
  await app.eval("(document.getElementById('dzList').focus(), true)");
  await app.key("Escape");
  await app.until(() => app.eval("document.getElementById('newOrderBadge').classList.contains('hidden')"), "nothing picked");
};
const newest = () => app.until(async () => { const r = (await app.orders()).rows; return r.length === 61 && r.reduce((a, b) => (a.id > b.id ? a : b)); }, "the draft");

test("with no file picked the button makes one empty draft, selected and open", async () => {
  await emptyDraft();
  const tip = () => app.eval("document.getElementById('newOrderBtn').dataset.tip");
  assert.equal(await tip(), "T\u1ea1o l\u1ec7nh nh\u00e1p m\u1edbi");
  await app.click("#newOrderBtn");
  const draft = await newest();
  assert.deepEqual((await created()).map((w) => w.body), [{ received_date: await app.eval("import('/js/core/store.js').then((m) => m.store.todayIso)") }]);
  assert.equal((await sent("/batch-draft")).length, 0);
  assert.equal(draft.path_source_type, null);
  await app.until(() => app.eval("document.getElementById('rpHeaderTitle').textContent.includes('" + draft.code + "') && Boolean(document.getElementById('rpPathInput'))"), "its details");
  assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr.selected')).map((tr) => Number(tr.dataset.id))"), [draft.id]);
  // Nothing of a file that is not there: no type tag, no image, no way to open it.
  assert.deepEqual(await app.eval("[document.querySelectorAll('#rpPreviewBox .pw-ext-tag, #rpPreviewBox img').length, document.getElementById('rpPreviewBox').dataset.tip || '', document.getElementById('rpPathInput').value, document.getElementById('rpOpenFileBtn').disabled]"), [0, "", "", true]);
  await app.click("#rpPreviewBox");
  assert.equal((await sent("/smb/open")).length, 0);
});

test("a double click or a held Enter makes one draft, from files as well", async () => {
  await emptyDraft();
  const at = await app.center("#newOrderBtn");
  await app.clickAt(at, undefined, 1);
  await newest();
  await app.until(() => app.eval("document.getElementById('newOrderBtn').getAttribute('aria-busy') === null"), "answered");
  await app.clickAt(at, undefined, 2);
  await app.eval("document.getElementById('newOrderBtn').focus()");
  assert.equal(await app.eval("document.getElementById('newOrderBtn').dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', repeat: true, bubbles: true, cancelable: true }))"), false);
  await app.open({ rows: 60 });
  await app.until(() => app.eval("document.getElementById('newOrderBadge').textContent === '1'"), "preselected file");
  await app.clickAt(await app.center("#newOrderBtn"), undefined, 1);
  await app.until(async () => (await app.orders()).rows.length === 61, "draft of the file");
  await app.until(() => app.eval("document.getElementById('newOrderBadge').classList.contains('hidden')"), "tray let go");
  await app.clickAt(await app.center("#newOrderBtn"), undefined, 2);
  await new Promise((r) => setTimeout(r, 200));
  assert.equal((await created()).length, 0);
  assert.equal((await app.orders()).rows.length, 61);
});

test("a draft without a file is not published and says so; a path typed later attaches one", async () => {
  await emptyDraft("mgr-1");
  await app.click("#newOrderBtn");
  const draft = await newest();
  await app.until(() => app.eval("document.getElementById('rpHeaderTitle').textContent.includes('" + draft.code + "') && Boolean(document.getElementById('rpPathInput'))"), "its details");
  const missing = "T\u1ec7p in";
  await app.click('#rpFooter [data-act="publish"]');
  await app.until(() => app.eval("document.getElementById('rpPathErr').textContent.includes('t\u1ec7p in')"), "the panel names the file");
  assert.equal((await sent("/publish")).length, 0);
  await app.click("#rpPathInput");
  await app.type("2026-12-16/khach.tif");
  await app.key("Enter");
  await app.click("#rpSaveBtn");
  await app.until(async () => (await sent("/orders/" + draft.id)).some((w) => w.body.manual_file_rel_path === "2026-12-16/khach.tif"), "path sent");
  await app.until(async () => (await app.orders()).rows.find((r) => r.id === draft.id).path_source_type === "manual", "attached");
  // In a batch: the one with a path lacks other fields, the new one the file as well.
  await app.click("#newOrderBtn");
  const second = await app.until(async () => { const r = (await app.orders()).rows; return r.length === 62 && r.reduce((a, b) => (a.id > b.id ? a : b)); }, "second draft");
  await app.until(() => app.eval("document.querySelectorAll('#ordersTbody tr.selected[data-id=\"" + second.id + "\"]').length === 1"), "selected");
  await app.click('#ordersTbody tr[data-id="' + draft.id + '"] td:nth-child(2)', { ctrl: true });
  await app.click("#ordBatchPublishBtn");
  const told = await app.until(async () => { const l = await app.eval("Array.from(document.querySelectorAll('#sharedPopover [data-batch-result=\"failed\"]'), (n) => n.textContent)"); return l.length === 2 && l; }, "the batch says why");
  assert.deepEqual([draft, second].map((d) => told.find((x) => x.includes(d.code)).includes(missing)), [false, true]);
  assert.equal((await sent("/publish")).length, 0);
});

test("a draft without a file is duplicated and deleted like any other", async () => {
  await emptyDraft("mgr-1");
  await app.click("#newOrderBtn");
  const draft = await newest();
  await app.until(() => app.eval("document.getElementById('rpHeaderTitle').textContent.includes('" + draft.code + "') && Boolean(document.querySelector('#rpFooter [data-act=\"delete\"]'))"), "its details");
  await app.click('#rpFooter [data-act="duplicate"]');
  await app.until(asked, "question");
  await app.click("#pwConfirmCard .btn-primary");
  const copy = await app.until(async () => { const r = (await app.orders()).rows; return r.length === 62 && r.reduce((a, b) => (a.id > b.id ? a : b)); }, "copy");
  await app.until(async () => (await title()).includes(copy.code), "the copy is selected"); // like every new draft
  await app.click('#ordersTbody tr[data-id="' + draft.id + '"]');
  await app.until(() => app.eval("document.getElementById('rpHeaderTitle').textContent.includes('" + draft.code + "') && Boolean(document.querySelector('#rpFooter [data-act=\"delete\"]'))"), "the first one again");
  await app.click('#rpFooter [data-act="delete"]');
  await app.until(asked, "question");
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(async () => !(await app.orders()).rows.some((r) => r.id === draft.id), "deleted");
});

const title = () => app.eval("document.getElementById('rpHeaderTitle').textContent");
test("a draft the filter hides is told by its code and opens in the detail panel", async () => {
  await emptyDraft();
  await app.click("#ordersSearch");
  await app.type("trang_thai:done");
  await app.key("Enter");
  await app.click("#newOrderBtn");
  const draft = await newest();
  await app.until(async () => (await title()).includes(draft.code), "its details");
  assert.equal(await toast(), "\u0110\u00e3 t\u1ea1o l\u1ec7nh nh\u00e1p " + draft.code);
  assert.equal(await app.eval("document.querySelectorAll('#ordersTbody tr.selected').length"), 0);
  // The ask ends with that load: the filter going away later does not take the panel back to the draft.
  await app.click("#ordersSearchClear");
  await app.click("#ordersTbody tr[data-id]:not([data-id='" + draft.id + "'])");
  const other = await app.eval("document.querySelector('#ordersTbody tr.selected .cell-code').textContent");
  await app.until(async () => (await title()).includes(other), "another order");
  await app.control({ event: "local.refresh", data: { scope: "orders", generation: 900 } });
  await new Promise((r) => setTimeout(r, 300));
  assert.ok((await title()).includes(other));
});

test("a draft made while a refused row edit is open still opens in the detail panel", async () => {
  await emptyDraft("mgr-1");
  await app.click("#ordersSearch");
  await app.type("trang_thai:ready");
  await app.key("Enter");
  await app.dblclick('#ordersTbody tr[data-id] td[data-col-key="customer"]');
  await app.until(() => app.eval("document.activeElement.dataset.editField === 'customer'"), "editing");
  await app.key("a", { ctrl: true });
  await app.type(" "); // a published order needs its customer
  await app.click("#newOrderBtn");
  const draft = await newest();
  await app.until(async () => (await title()).includes(draft.code), "its details");
  assert.equal(await app.eval("Boolean(document.querySelector('#ordersTbody tr.row-editing'))"), true);
});

test("a draft without a file waits for one, in the table, the filter and the detail panel", async () => {
  await emptyDraft();
  await app.click("#newOrderBtn");
  const draft = await newest();
  const waits = "Ch\u1edd t\u1ec7p";
  await app.until(async () => (await title()).includes(draft.code), "its details");
  await app.until(() => app.eval("((document.querySelector('.rp-sync-row') || {}).textContent || '').includes('DS923+: " + waits + "')"), "in the panel");
  await app.click("#ordersSearch");
  await app.type('tep_ds923:"' + waits + '"');
  await app.key("Enter");
  assert.equal(await app.eval("document.getElementById('ordersFilterBox').dataset.resultCount"), "1");
});

const pickedCodes = () => app.eval("Array.from(document.querySelectorAll('#ordersTbody tr.selected .cell-code'), (n) => n.textContent)");
const codesShown = () => app.eval("import('/js/core/store.js').then((m) => m.store.rows.map((r) => r.code))");
// A load; stale: answered from before the newest order, as Core does right after a create.
const load = async (stale) => {
  const n = await app.eval("import('/js/core/store.js').then((m) => (window.seenLoad = m.store.lastLoad, m.store.generation))");
  await app.control({ faults: { silent: true, stale: stale ? 1 : 0 }, event: "local.refresh", data: { scope: "orders", generation: 900 + n } });
  await app.until(() => app.eval("import('/js/core/store.js').then((m) => m.store.lastLoad !== window.seenLoad)"), "loaded");
};

test("a new draft has its selected row at once, through a load from before it, and only once after", async () => {
  await emptyDraft();
  await app.control({ faults: { silent: true } }); // no event and so no load: the row comes from the answer alone
  await app.click("#newOrderBtn");
  await app.until(async () => (await pickedCodes()).join() === "PW-2026-000061", "its row");
  await app.until(async () => (await title()).includes("PW-2026-000061"), "its details");
  for (const stale of [true, false]) {
    await load(stale);
    assert.deepEqual([(await codesShown()).filter((c) => c === "PW-2026-000061").length, (await codesShown()).length, await pickedCodes()], [1, 61, ["PW-2026-000061"]]);
  }
  // Once Core knows the draft, a load without it means it is gone.
  await load(true);
  assert.equal((await codesShown()).length, 60);
});

test("drafts of files and the copy of an order have their rows at once too; another choice of the user stays", async () => {
  await openTray();
  await fill(2);
  await all();
  await app.control({ faults: { silent: true } });
  await app.click("#newOrderBtn");
  await app.until(async () => (await pickedCodes()).sort().join() === "PW-2026-000061,PW-2026-000062", "both rows");
  await app.click("#ordersTbody tr[data-row-idx='4']");
  const [other] = await pickedCodes();
  await load(true);
  assert.deepEqual([await pickedCodes(), (await codesShown()).length], [[other], 62]);
  await app.until(async () => (await title()).includes(other), "the order to copy");
  await app.click('#rpFooter [data-act="duplicate"]');
  await app.until(asked, "question");
  await app.click("#pwConfirmCard .btn-primary");
  await app.until(async () => (await pickedCodes()).join() === "PW-2026-000063", "the copy");
  await app.until(async () => (await title()).includes("PW-2026-000063"), "its details");
});

test("a new draft outside the period opens in the panel and stays out of the table", async () => {
  await emptyDraft();
  await app.control({ faults: { silent: true } });
  await app.eval("import('/js/core/store.js').then((m) => m.loadOrders('custom', { from: '2026-01-01', through: '2026-01-02' })).then(() => true)");
  await app.click("#newOrderBtn");
  await app.until(async () => (await title()).includes("PW-2026-000061"), "its details");
  assert.deepEqual([await codesShown(), await pickedCodes()], [[], []]);
});

test("a new draft that this page deletes stays away, though no event says so and no load ever had it", async () => {
  await emptyDraft("mgr-1");
  await app.control({ faults: { silent: true } });
  const period = (args) => app.eval("import('/js/core/store.js').then((m) => m.loadOrders(" + args + ")).then(() => true)");
  await period("'custom', { from: '2026-01-01', through: '2026-01-02' }");
  await app.click("#newOrderBtn");
  await app.until(() => app.eval("document.getElementById('rpHeaderTitle').textContent.includes('PW-2026-000061') && Boolean(document.querySelector('#rpFooter [data-act=\"delete\"]'))"), "its details");
  await app.click('#rpFooter [data-act="delete"]');
  await app.until(asked, "question");
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(async () => (await app.orders()).rows.length === 60, "deleted");
  await app.until(async () => !(await title()).includes("PW-2026-000061"), "the panel lets go");
  await period("'all_server'");
  assert.equal((await codesShown()).includes("PW-2026-000061"), false);

  // The same from the batch bar.
  await app.click("#newOrderBtn");
  await app.until(async () => (await pickedCodes()).length === 1 && (await codesShown()).length === 61, "another draft");
  const [made] = await pickedCodes();
  const other = (await app.orders()).rows.find((r) => r.status === "draft" && r.code !== made);
  await app.eval("import('/js/core/store.js').then((m) => { window.seenLoad = m.store.lastLoad; return true; })");
  await app.click('#ordersTbody tr[data-id="' + other.id + '"] td:nth-child(2)', { ctrl: true });
  await app.click("#ordBatchStateBtn");
  await app.click('#sharedPopover [data-batch="delete-drafts"]');
  await app.until(asked, "question");
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(() => app.eval("import('/js/core/store.js').then((m) => m.store.lastLoad !== window.seenLoad)"), "loaded");
  assert.equal((await codesShown()).length, 59);
});

test("an empty draft has empty fields and no area yet", async () => {
  await emptyDraft();
  await app.click("#newOrderBtn");
  await app.until(async () => (await title()).includes("PW-2026-000061") && app.eval("Boolean(document.getElementById('rpPrinterBtn'))"), "its details");
  assert.deepEqual(await app.eval("[...['rpPrinterBtn', 'rpMaterialBtn', 'rpPerformerBtn', 'rpAreaReadout'].map((id) => document.getElementById(id).textContent), document.querySelector('#rpPreviewBox svg').textContent.includes('\u2014')]"), ["", "", "", "0.00 m\u00b2", false]);
  // Told by name: an empty button is still named by its label.
  assert.match(await app.eval("document.getElementById('rpPrinterBtn').getAttribute('aria-labelledby')"), /rpPrinterBtnLbl/);
  assert.deepEqual(await app.eval("['printer', 'material', 'performer'].map((k) => document.querySelector('#ordersTbody tr.selected td[data-col-key=' + k + ']').textContent)"), ["", "", ""]);
});

const openTrayDraft = async () => {
  await app.open({ rows: 60 });
  const draft = (await app.orders()).rows.find((r) => r.status === "draft");
  await app.click('#ordersTbody tr[data-id="' + draft.id + '"] td[data-col-key="customer"]');
  await app.until(async () => (await title()).includes(draft.code) && app.eval("Boolean(document.getElementById('rpOpenFileBtn'))"), "its details");
  return draft;
};

test("the DS918+ badge of a draft is amber", async () => {
  await openTrayDraft();
  assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('.rp-sync-row .badge'), (n) => n.className)"), ["badge badge-draft", "badge badge-sync"]);
});

test("a draft with its file in the tray opens it", async () => {
  const draft = await openTrayDraft();
  assert.equal(await app.eval("document.getElementById('rpOpenFileBtn').disabled"), false);
  await app.click("#rpOpenFileBtn");
  await app.click("#rpPreviewBox");
  await app.until(async () => (await sent("/smb/open")).length === 2, "both ask for the file");
  assert.deepEqual((await sent("/smb/open")).map((w) => w.body), Array(2).fill({ order_id: draft.id, file_version: 0 }));
});
