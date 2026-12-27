// The Office page as the built PrintWork.Desktop.exe serves it: real loopback host, bridge and Core on the embedded fixture.
// The other suites run on harness/serve.mjs, which can drift from the bridge; this one fails without the built exe, it never skips.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { inflateRawSync } from "node:zlib";
import { launch, startDesktop } from "./harness/browser.mjs";

const read = (path) => readFileSync(new URL(path, import.meta.url));
const fixtureBytes = read("../fixtures/gh-filter-orders-fixture.json");
const fixture = JSON.parse(fixtureBytes.toString("utf8"));
const required = JSON.parse(read("./required-cases.json").toString("utf8")).cases.map((c) => c.id);
const BOOTED = "document.documentElement.dataset.pwBooted === '1' && document.getElementById('ordersTableWrap').dataset.loadedScope";

let browser;
let page;
before(async () => { browser = await launch(() => startDesktop("coord-1")); });
after(async () => { if (browser) await browser.close(); });

const count = (n) => page.until("document.getElementById('ordersFilterBox').dataset.resultCount === '" + n + "'");
const rowIds = () => page.run(() => Array.from(document.querySelectorAll("#ordersTbody tr[data-row-idx]")).map((tr) => Number(tr.dataset.id)));
// The page's own client: same cookie, token and document as its buttons use.
const api = (method, path, body) => page.run(async (m, p, b) => (await import("/js/core/store.js")).call(m, "/local/api/" + p, b === null ? undefined : b), method, path, body === undefined ? null : body);
const saveFailed = () => page.run(async () => { const { t } = await import("/js/core/store.js"); return document.getElementById("toastMsg").textContent === t("Office_LayoutSaveFailed"); });
async function allOrders() {
  await page.click("#ordersScopeBtn");
  await page.click('#sharedPopover [data-scope="all_server"]');
  await page.until(BOOTED + " === 'all_server'");
}
async function filter(query) {
  if (await page.run(() => !document.getElementById("ordersSearchClear").classList.contains("hidden"))) await page.click("#ordersSearchClear");
  if (!query) return;
  await page.click("#ordersSearch");
  await page.type(query);
  await page.key("Enter");
}
// The bridge announces rows after a write: wait until the page shows its latest set, or a click can land on a bar being redrawn.
const settled = () => page.until("(async () => { const { store, call } = await import('/js/core/store.js'); const now = await call('GET', '/local/api/orders'); return now.data.generation === store.snapshotGeneration; })()");
// The rows of the first sheet, read from the zip by its central directory.
function sheetRows(path) {
  const zip = readFileSync(path);
  let at = zip.readUInt32LE(zip.lastIndexOf("PK\x05\x06") + 16);
  while (zip.readUInt32LE(at) === 0x02014b50) {
    const [size, nameLength, extra, comment, local] = [zip.readUInt32LE(at + 20), zip.readUInt16LE(at + 28), zip.readUInt16LE(at + 30), zip.readUInt16LE(at + 32), zip.readUInt32LE(at + 42)];
    if (zip.toString("utf8", at + 46, at + 46 + nameLength) === "xl/worksheets/sheet1.xml") {
      const start = local + 30 + zip.readUInt16LE(local + 26) + zip.readUInt16LE(local + 28);
      const xml = inflateRawSync(zip.subarray(start, start + size)).toString("utf8");
      return Array.from(xml.matchAll(/<row .*?<\/row>/gs), ([row]) => Array.from(row.matchAll(/<c [^>]*?(?:\/>|>(.*?)<\/c>)/gs), (c) => (c[1] || "").replace(/<[^>]*>/g, "")));
    }
    at += 46 + nameLength + extra + comment;
  }
  throw new Error("No sheet in " + path);
}
const expected = (id) => {
  assert.ok(required.includes("query:" + id), "not a required case: " + id);
  return fixture.cases.find((c) => c.id === id);
};

test("the boot address opens the Office page signed in, once", async () => {
  page = await browser.open(browser.host.bootUrl, { width: 1440, height: 900, ready: BOOTED });
  const actor = fixture.actors.find((a) => a.id === "coord-1");
  assert.equal(await page.run(() => document.getElementById("roleUserName").textContent), actor.display_name);
  const me = await api("GET", "auth/me");
  assert.deepEqual([me.status, me.data.user.username, me.data.user.role], [200, actor.username, actor.role]);
  assert.equal((await fetch(browser.host.bootUrl, { redirect: "manual" })).status, 403);
});

test("the exe carries the fixture of this repository", async () => {
  assert.equal((await api("GET", "qa/fixture")).data.sha256, createHash("sha256").update(fixtureBytes).digest("hex"));
});

test("the table shows every order and one filter gives its stored result", async () => {
  await allOrders();
  await count(fixture.orders.length);
  assert.deepEqual(await rowIds(), fixture.orders.map((o) => o.id));
  const c = expected("status-ready");
  await filter(c.query);
  await count(c.expected_ids.length);
  assert.deepEqual(await rowIds(), c.expected_ids);
});

test("nothing to export: the dialog locks its button and the bridge refuses the request", async () => {
  await filter("khong-co-lenh-nay");
  await count(0);
  await page.click("#exportOrdersBtn");
  assert.equal(await page.run(() => document.getElementById("xlGoBtn").disabled), true);
  await page.key("Escape");
  const { data } = await api("GET", "orders");
  const res = await api("POST", "exports/xlsx", { load_id: data.load_id, scope: "filtered", rows: [], selected_ids: [], columns: ["code"] });
  assert.deepEqual([res.status, res.data.error_code], [400, "validation_failed"]);
  await filter("");
});

test("the export dialog writes a real file of the filtered orders, and a template is saved, read back and deleted", async () => {
  const c = expected("status-ready");
  await filter(c.query);
  await count(c.expected_ids.length);
  const open = async () => { await page.click("#exportOrdersBtn"); await page.until("document.querySelector('#xlTpls [data-xl-tpl]') && !document.getElementById('xlMineLoading')"); };
  const isClosed = "document.getElementById('xlModal').classList.contains('hidden')";
  await open();
  await page.click('[data-xl-tick="qty"]'); // not a column of the table as it stands
  await page.click("#xlSaveBtn");
  await page.type("Mau that");
  await page.key("Enter");
  await page.until("!document.getElementById('xlName') && document.querySelector('[data-xl-more]')");
  const saved = (await api("GET", "export-templates")).data;
  assert.deepEqual([saved.supported, saved.templates.length], [true, 1]);
  const [own] = saved.templates;
  assert.deepEqual([own.name, own.screen, own.scope, own.filter], ["Mau that", "orders", "all_server", c.query]);
  assert.ok(own.columns.includes("qty"));

  const heads = await page.run(() => Array.from(document.querySelectorAll("#xlPrev th"), (n) => n.textContent));
  await page.click("#xlGoBtn");
  await page.until(isClosed);
  const files = readdirSync(browser.host.temp, { recursive: true }).filter((f) => f.endsWith(".xlsx"));
  assert.equal(files.length, 1);
  const rows = sheetRows(join(browser.host.temp, files[0]));
  assert.deepEqual(rows[0], heads);
  assert.equal(heads.length, own.columns.length);
  assert.deepEqual(rows.slice(1).map((r) => r[own.columns.indexOf("code")]), c.expected_ids.map((id) => fixture.orders.find((o) => o.id === id).code));

  await filter("");
  await count(fixture.orders.length);
  await open();
  await page.click('[data-xl-tpl="' + own.id + '"]'); // brings its filter back
  await count(c.expected_ids.length);
  await page.click('[data-xl-more="' + own.id + '"]');
  await page.click("#sharedPopover .pw-ico-danger");
  await page.click("#pwConfirmCard .btn-danger");
  await page.until("!document.querySelector('[data-xl-more]')");
  assert.deepEqual((await api("GET", "export-templates")).data.templates, []);
  await page.click('[data-xl-tpl="table"]');
  await page.key("Escape");
  await page.until(isClosed);
  await filter("");
  await count(fixture.orders.length);
});

test("an inline edit against a changed order shows both versions and keeps the choice", async () => {
  const row = (await api("GET", "orders")).data.rows.find((r) => r.status === "draft");
  const cell = '#ordersTbody tr[data-id="' + row.id + '"] td[data-col-key="customer"]';
  await page.click(cell, 2);
  await page.until("document.activeElement.dataset.editField === 'customer'");
  await page.key("a", true);
  await page.type("Cua toi");
  const other = await api("PATCH", "orders/" + row.id, { expected_revision: row.revision, customer_name: "Cua nguoi khac" });
  assert.equal(other.status, 200);
  await page.key("Enter");
  await page.until("document.querySelectorAll('#ordersConflict td').length");
  assert.deepEqual(await page.run(() => Array.from(document.querySelectorAll("#ordersConflict td")).map((n) => n.textContent)), ["Cua toi", "Cua nguoi khac"]);
  await page.click('#ordersConflict [data-conflict="mine"]');
  await page.until("!document.getElementById('ordersConflict')");
  await page.until("document.querySelector('" + cell + "').textContent === 'Cua toi'");
  const saved = (await api("GET", "orders/" + row.id)).data.order;
  assert.deepEqual([saved.customer_name, saved.revision], ["Cua toi", row.revision + 2]);
  await settled();
});

test("a batch publishes the selected drafts and clears the selection", async () => {
  const c = expected("status-draft");
  // The fixture's drafts have gaps, and the page only sends complete ones.
  for (const id of c.expected_ids) {
    const { order } = (await api("GET", "orders/" + id)).data;
    const fill = { performer_username: "an.nv", performer_display_name: "An", received_date: order.received_date || fixture.todayIso };
    assert.equal((await api("PATCH", "orders/" + id, Object.assign({ expected_revision: order.revision }, fill))).status, 200);
  }
  await settled();
  await filter(c.query);
  await count(c.expected_ids.length);
  await page.run(() => document.getElementById("ordersTableWrap").focus());
  await page.key("ArrowDown");
  await page.key("a", true);
  await page.until("document.getElementById('exportOrdersBadge').textContent === '" + c.expected_ids.length + "'");
  await page.click("#ordBatchPublishBtn"); // no question
  await page.until("document.getElementById('exportOrdersBadge').textContent === '0'");
  const { rows } = (await api("GET", "orders")).data;
  assert.deepEqual(c.expected_ids.map((id) => rows.find((r) => r.id === id).version_sort), c.expected_ids.map(() => 1));
  await filter("");
});

test("the panel offers soft delete for every published order, and without cancel_first the bridge refuses one that is not cancelled", async () => {
  const { rows } = (await api("GET", "orders")).data;
  for (const status of ["ready", "done", "cancelled"]) {
    const row = rows.find((r) => r.status === status);
    await filter("ma_lenh:=" + row.code);
    await page.click('#ordersTbody tr[data-id="' + row.id + '"] td[data-col-key="code"]');
    await page.until("document.getElementById('rpFooter') && document.getElementById('rpHeaderTitle').textContent.includes('" + row.code + "')");
    assert.equal(await page.run(() => Boolean(document.querySelector('#rpFooter [data-act="soft-delete"]'))), true, status);
    if (status === "cancelled") continue;
    const res = await api("POST", "orders/" + row.id + "/soft-delete", { expected_revision: row.revision, reason_code: "duplicate_order", reason_text: null });
    assert.deepEqual([res.ok, res.data.error_code], [false, "order_immutable_in_status"]);
  }
  await filter("");
});

test("the layout is saved by the bridge and comes back after a reload", async () => {
  await page.click("#sidebarToggleBtn");
  await page.click("#toggleDropzoneBtn");
  const want = { sidebar_mode: "slim", dropzone_pinned: true };
  for (let i = 0; i < 40; i++) {
    const { data } = await api("GET", "ui-layout");
    if (Object.keys(want).every((k) => data[k] === want[k])) break;
    await new Promise((r) => setTimeout(r, 50));
  }
  assert.equal(await saveFailed(), false);
  await page.run(() => { document.documentElement.dataset.old = "1"; });
  await page.reload();
  await page.until("!document.documentElement.dataset.old && " + BOOTED);
  const { data } = await api("GET", "ui-layout");
  assert.deepEqual([data.sidebar_mode, data.dropzone_pinned], ["slim", true]);
  assert.equal(await page.run(() => document.getElementById("pwSidebar").classList.contains("collapsed")), true);
  await page.until("document.getElementById('ordersBottomDock').getBoundingClientRect().height === " + data.dropzone_height);
});

test("a file of the tray becomes a draft in the default view and is filled in and published from the panel alone", async () => {
  assert.equal(await page.run(() => document.getElementById("ordersTableWrap").dataset.loadedScope), "current_week");
  const before = (await api("GET", "orders")).data.rows.map((r) => r.id);
  await page.run(() => document.getElementById("newOrderBtn").focus());
  await page.key("Enter");
  await page.until("(async () => (await (await import('/js/core/store.js')).call('GET', '/local/api/orders')).data.rows.length === " + (before.length + 1) + ")()");
  const id = (await api("GET", "orders")).data.rows.find((r) => !before.includes(r.id)).id;
  const row = '#ordersTbody tr[data-id="' + id + '"]';
  await page.click(row + ' td[data-col-key="code"]');
  await page.until("document.getElementById('rpReceivedBtn')");
  await page.click('#rpFooter [data-act="publish"]'); // refused: the gaps are marked, the received date is not one of them
  assert.deepEqual(await page.run(() => Array.from(document.querySelectorAll("#rpContent .prop-error:not(.hidden)")).map((n) => n.id)), ["rpCustErr", "rpPrinterErr", "rpMaterialErr", "rpSizeErr", "rpPerformerErr"]);
  for (const [field, text] of [["rpCustInput", "Khach tu khay"], ["rpWInput", "500"], ["rpHInput", "700"], ["rpQtyInput", "2"]]) {
    await page.click("#" + field);
    await page.type(text);
  }
  const chosen = (button) => page.until("document.activeElement.id === '" + button + "' && document.activeElement.querySelector('.pw-ellipsis').textContent !== ''");
  await page.click("#rpPrinterBtn");
  await page.click("#sharedPopover .pop-item");
  await chosen("rpPrinterBtn");
  await page.click("#rpMaterialBtn");
  await page.click("#sharedPopover .pop-item");
  await chosen("rpMaterialBtn");
  await page.click("#rpPerformerBtn");
  await page.click("#sharedPopover .pop-item");
  await chosen("rpPerformerBtn");
  const performer = await page.run(() => document.querySelector("#rpPerformerBtn .pw-ellipsis").textContent);
  await page.click('#rpFooter [data-act="publish"]'); // complete now: nothing is asked
  await page.until("(async () => (await (await import('/js/core/store.js')).call('GET', '/local/api/orders/" + id + "')).data.order.published_at)()");
  const { order } = (await api("GET", "orders/" + id)).data;
  assert.deepEqual([order.received_date, order.customer_name, order.width_mm, order.height_mm, order.quantity, order.performer_display_name, order.file_version], [fixture.todayIso, "Khach tu khay", 500, 700, 2, performer, 1]);
  await page.until("(() => { const n = document.querySelector('" + row + " td[data-col-key=version]'); return n && n.textContent === 'v1'; })()"); // still in the week

  // Published by mistake: deleted from the panel without cancelling it first.
  await page.click('#rpFooter [data-act="soft-delete"]');
  await page.until("document.getElementById('pwConfirmModal').contains(document.activeElement)");
  await page.click("#pwConfirmCard .btn-danger");
  await page.until("!document.querySelector('" + row + "')");
  assert.equal((await api("GET", "orders/" + id)).status, 404);
});

test("signing out shows the sign-in page and closes the bridge", async () => {
  await page.click("#roleBtn");
  // By its text: the menu gained the help entry in Lat 3a.
  await page.run(async () => {
    const { t } = await import("/js/core/store.js");
    Array.from(document.querySelectorAll("#sharedPopover .gh-menu-item")).find((b) => b.textContent.includes(t("Btn_Logout"))).click();
  });
  await page.until("document.readyState === 'complete' && document.querySelector('.route-row') && !document.getElementById('ordersTable')");
  // Even with the tokens of a freshly served page there is no session behind the Office routes.
  const res = await page.run(async () => {
    const doc = new DOMParser().parseFromString(await (await fetch(location.pathname)).text(), "text/html");
    const meta = (name) => doc.querySelector('meta[name="' + name + '"]').content;
    const reply = await fetch("/local/api/orders", { headers: { "X-PrintWork-Local-Token": meta("pw-csrf"), "X-PrintWork-Window": meta("pw-window"), "X-PrintWork-Document": meta("pw-document") } });
    return [reply.status, (await reply.json()).error_code];
  });
  assert.deepEqual(res, [401, "session_expired"]);
});

// ---------- Lat 3a: the board of an operator and the screens of a manager, each on an exe of its own ----------
async function as(actor, ready, run) {
  const own = await launch(() => startDesktop(actor));
  try {
    const at = await own.open(own.host.bootUrl, { width: 1440, height: 900, ready });
    await run(at, own.host);
  } finally {
    await own.close();
  }
}
// Help is part of the program: it must open without asking anything outside this PC, and nothing may have failed until then.
async function helpOpens(at, host, chapter) {
  await at.key("F1");
  await at.until("document.querySelector('.pw-help-list .active') && document.getElementById('helpPage').textContent.length > 200");
  assert.equal(await at.run(() => document.querySelector(".pw-help-list .active").dataset.chapter), chapter);
  await at.key("Escape");
  assert.deepEqual(at.log.requests.filter((u) => /^(https?|wss?):/.test(u) && new URL(u).origin !== host.origin), []);
  assert.ok(at.log.requests.some((u) => u.includes("/local/api/help")));
  assert.deepEqual(at.log.errors, []);
}

test("an operator sees the workshop board, completes one order and opens the help", async () => {
  await as("op-1", "document.documentElement.dataset.pwBooted === '1' && document.querySelector('[data-col=\"ready\"] .k-card')", async (at, host) => {
    const { done, id } = await at.run(() => ({
      done: document.querySelectorAll('[data-col="done"] .k-card').length,
      id: document.querySelector('[data-col="ready"] [data-act="done"]:not(:disabled)').dataset.id
    }));
    await at.run((i) => document.querySelector('.k-card[data-oid="' + i + '"]').scrollIntoView({ block: "center" }), id);
    await at.click('[data-act="done"][data-id="' + id + '"]');
    await at.click("#pwConfirmCard .confirm-btns .btn:last-child");
    await at.until("document.querySelector('[data-col=\"done\"] .k-card[data-oid=\"" + id + "\"]')");
    assert.equal(await at.run(() => document.querySelectorAll('[data-col="done"] .k-card').length), done + 1);
    const order = await at.run(async (i) => (await (await import("/js/core/store.js")).call("GET", "/local/api/orders/" + i)).data.order, id);
    assert.ok(order.done_at);
    await helpOpens(at, host, "workshop-print");
  });
});

test("a manager finds Reports, Catalog, AD mapping, Sessions and Archives filled, and a column moved right before closing is on disk", async () => {
  await as("mgr-1", BOOTED, async (at, host) => {
    for (const [tab, sub, row] of [["reports", null, "#repItemsTbody tr[data-row-idx]"], ["catalog", null, "#prTbody tr[data-pr-id]"], ["catalog", "ad_mapping", "tr[data-ad-key]"],
      ["catalog", "sessions", "tr[data-ses-id]"], ["archives", null, "#archListTbody tr:not(.pw-empty-row)"]]) {
      await at.click('#mainNav [data-tab="' + tab + '"]' + (sub ? '[data-sub="' + sub + '"]' : ""));
      await at.until("Array.from(document.querySelectorAll(" + JSON.stringify(row) + ")).some((n) => n.offsetParent && n.textContent.trim())");
    }
    await at.click('#mainNav [data-tab="orders"]');
    await helpOpens(at, host, "office-orders");
    const heads = () => at.run(() => Array.from(document.querySelectorAll("#ordersThead th[data-col-key]"), (n) => n.dataset.colKey));
    const label = (key) => at.run((k) => { const r = document.querySelector('#ordersThead th[data-col-key="' + k + '"] .th-label').getBoundingClientRect(); return { x: r.left + r.width / 2, y: r.top + r.height / 2 }; }, key);
    const to = await label("version");
    await at.drag(await label("status"), { x: to.x - 40, y: to.y });
    const want = await heads();
    assert.deepEqual(want.slice(0, 3), ["code", "status", "version"]);
    await at.close(); // no pause: the save still waits its 160 ms
    const files = () => readdirSync(host.temp, { recursive: true }).filter((f) => /ui_prefs_[^\\/]+\.json$/.test(f));
    const onDisk = () => files().map((f) => JSON.parse(readFileSync(join(host.temp, f), "utf8")).tables).find((x) => x && x.orders);
    for (let i = 0; i < 60 && !onDisk(); i++) await new Promise((r) => setTimeout(r, 50));
    assert.deepEqual(onDisk().orders.columns.filter((c) => c.visible).map((c) => c.key), want);
  });
});
