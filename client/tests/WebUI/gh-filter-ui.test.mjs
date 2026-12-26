// Interaction suite for the Orders filter bar (spec section 7, Lat 2): real CDP input events against the QA harness,
// compared with gh-filter-orders-fixture.json. Every id of required-cases.json must run and pass.
// Browser: PW_QA_CHROME (falls back to a standard Chrome install); a missing browser fails the suite, it is never skipped.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { launchChrome, typeText, press, clickSelector } from "./cdp-client.mjs";

const here = dirname(fileURLToPath(import.meta.url));
const repo = join(here, "..", "..", "..");
const fixtureBytes = readFileSync(join(repo, "client", "tests", "fixtures", "gh-filter-orders-fixture.json"));
const fixture = JSON.parse(fixtureBytes.toString("utf8"));
const required = JSON.parse(readFileSync(join(here, "required-cases.json"), "utf8"));
const expectedIds = (id) => fixture.cases.find((c) => c.id === id).expected_ids;
// The archive view arrives in Lat 3, and operators have no Orders view; those cases run in gh-filter-engine.test.mjs.
const uiCases = fixture.cases.filter((c) => c.view === "orders" && c.actor !== "op-1");
const allIds = fixture.orders.map((o) => o.id);

let harness;
let base;
let chrome;
let page;
let pageActor = null;
const passed = new Set();
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

before(async () => {
  harness = spawn(process.execPath, [join(here, "harness", "serve.mjs"), "0"], { stdio: ["ignore", "pipe", "inherit"] });
  base = await new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error("harness did not start")), 10000);
    harness.stdout.on("data", (b) => {
      const m = /http:\/\/127\.0\.0\.1:(\d+)\//.exec(String(b));
      if (m) { clearTimeout(timer); resolve("http://127.0.0.1:" + m[1]); }
    });
    harness.on("exit", (code) => reject(new Error("harness exited " + code)));
  });
  chrome = await launchChrome(1440, 900);
  page = await chrome.newPage();
});

after(async () => {
  if (chrome) await chrome.close();
  if (harness) harness.kill();
});

async function waitFor(expr, label, timeoutMs) {
  const end = Date.now() + (timeoutMs || 8000);
  for (;;) {
    const v = await page.eval(expr);
    if (v) return v;
    if (Date.now() > end) throw new Error("Timed out: " + label);
    await sleep(25);
  }
}

// Opens the actor's Orders view on the whole fixture (scope "all") with an empty filter.
async function openActor(actor, todayIso) {
  const session = actor + "@" + (todayIso || fixture.todayIso);
  if (pageActor !== session) {
    await page.navigate(base + "/office/fixture-" + actor + "/?theme=light&today=" + (todayIso || fixture.todayIso));
    await waitFor("document.documentElement.dataset.pwBooted === '1' && Boolean(document.getElementById('ordersTableWrap').dataset.loadedScope)", "boot");
    await clickSelector(page, "#ordersScopeBtn");
    await waitFor("Boolean(document.querySelector('#sharedPopover [data-scope=\"all_server\"]'))", "scope popover");
    await clickSelector(page, "#sharedPopover [data-scope=\"all_server\"]");
    await waitFor("document.getElementById('ordersTableWrap').dataset.loadedScope === 'all_server'", "scope all");
    // Free text searches visible columns, and the fixture expects all of them.
    await clickSelector(page, "#ordersColsBtn");
    await page.eval("(document.querySelectorAll('#sharedPopover [data-pcol][aria-pressed=\"false\"]').forEach((b) => document.querySelector('#sharedPopover [data-pcol=\"' + b.dataset.pcol + '\"]').click()), true)");
    await press(page, "Escape");
    pageActor = session;
  }
  await focusInput();
  await press(page, "Escape");
  if (await page.eval("!document.getElementById('ordersSearchClear').classList.contains('hidden')")) await clickSelector(page, "#ordersSearchClear");
  await waitFor("document.querySelectorAll('#ordersFilterChips [data-chip-idx]').length === 0 && document.getElementById('ordersFilterBox').dataset.resultCount === '" + allIds.length + "'", "filter reset");
}

async function focusInput() {
  await clickSelector(page, "#ordersSearch");
  await waitFor("document.activeElement && document.activeElement.id === 'ordersSearch'", "input focus");
}

async function commit(query) {
  await focusInput();
  await typeText(page, query);
  await press(page, "Enter");
}

const rowIds = () => page.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).map((tr) => Number(tr.dataset.id))");
const state = () => page.eval("(() => { const b = document.getElementById('ordersFilterBox'); return { code: b.dataset.errorCode || null, offset: b.dataset.errorOffset === undefined ? null : Number(b.dataset.errorOffset), chips: document.querySelectorAll('#ordersFilterChips [data-chip-idx]').length, input: document.getElementById('ordersSearch').value }; })()");

async function expectRows(ids, label) {
  await waitFor("document.getElementById('ordersFilterBox').dataset.resultCount === '" + ids.length + "'", label + " count " + ids.length);
  assert.deepEqual(await rowIds(), ids, label);
}

test("fixture-sha256: the harness serves the same fixture bytes", async () => {
  await openActor("mgr-1"); // the QA endpoint exists only in the mock Office session
  const body = await (await fetch(base + "/local/api/qa/fixture", { headers: { "X-PrintWork-Local-Token": "qa-csrf" } })).json();
  assert.equal(body.sha256, createHash("sha256").update(fixtureBytes).digest("hex"));
  passed.add("fixture-sha256");
});

for (const c of uiCases) {
  test("query:" + c.id + " (" + c.actor + ")", async () => {
    await openActor(c.actor, c.todayIso);
    if (c.query) await commit(c.query);
    if (c.expected_error) {
      await waitFor("Boolean(document.getElementById('ordersFilterBox').dataset.errorCode)", c.id + " error");
      const s = await state();
      assert.equal(s.code, c.expected_error, c.id + " error code");
      assert.equal(s.offset, c.offset, c.id + " error offset");
      assert.equal(await page.eval("Boolean(document.getElementById('ordersFilterError'))"), true, c.id + " error line");
    } else {
      await expectRows(c.expected_ids, c.id);
      assert.equal((await state()).code, null);
    }
    passed.add("query:" + c.id);
  });
}

test("suggest-field-and-value-by-keyboard", async () => {
  await openActor("coord-1");
  await focusInput();
  await typeText(page, "trang");
  await waitFor("document.getElementById('sharedPopover').dataset.popKind === 'filter-ac' && document.querySelectorAll('#sharedPopover .gh-ac-row').length > 0", "field suggestions");
  await press(page, "ArrowDown");
  await press(page, "Enter");
  assert.equal((await state()).input, "trang_thai:");
  await typeText(page, "dra");
  await waitFor("document.querySelectorAll('#sharedPopover .gh-ac-row').length === 1", "value suggestion");
  await press(page, "ArrowDown");
  await press(page, "Enter");
  assert.equal((await state()).input, "trang_thai:draft ");
  await press(page, "Enter");
  await expectRows(expectedIds("status-draft"), "suggested draft");
  assert.equal((await state()).chips, 1);
  passed.add("suggest-field-and-value-by-keyboard");
});

test("edit-chip-by-double-click", async () => {
  await openActor("coord-1");
  await commit("trang_thai:draft");
  await expectRows(expectedIds("status-draft"), "draft");
  await page.eval("(document.querySelector('#ordersFilterChips [data-chip-idx]').dispatchEvent(new MouseEvent('dblclick', { bubbles: true })), true)");
  const inline = () => page.eval("(() => { const i = document.querySelector('#ordersFilterChips .gh-fchip-inline-edit'); return i && [i.value, document.activeElement === i]; })()");
  const edit = () => page.eval("(document.querySelector('#ordersFilterChips [data-chip-idx]').dispatchEvent(new MouseEvent('dblclick', { bubbles: true })), true)");
  assert.deepEqual(await inline(), ["trang_thai:draft", true]);
  assert.equal((await state()).input, "");
  // The formula is selected, so typing replaces it; a mistake stays open and says why.
  await typeText(page, "trang_thai:");
  await press(page, "Enter");
  assert.deepEqual([await inline(), (await state()).code], [["trang_thai:", true], "missing_value"]);
  await typeText(page, "done");
  await press(page, "Enter");
  await expectRows(expectedIds("status-done"), "edited to done");
  assert.deepEqual([await inline(), (await state()).code], [null, null]);
  await edit();
  await typeText(page, "trang_thai:ready");
  await press(page, "Escape");
  await expectRows(expectedIds("status-done"), "Esc keeps the chip");
  assert.equal(await page.eval("document.activeElement.id"), "ordersSearch");
  await edit();
  await page.eval("(document.querySelector('.gh-fchip-inline-edit').value = '', true)");
  await press(page, "Enter");
  await waitFor("document.querySelectorAll('#ordersFilterChips [data-chip-idx]').length === 0", "an empty formula drops the chip");
  passed.add("edit-chip-by-double-click");
});

test("toggle-and-or", async () => {
  await openActor("coord-1");
  await commit("trang_thai:draft OR trang_thai:done");
  const either = expectedIds("status-draft").concat(expectedIds("status-done"));
  await expectRows(allIds.filter((id) => either.indexOf(id) >= 0), "draft OR done");
  await clickSelector(page, "#ordersFilterChips .gh-fchip-op");
  await waitFor("document.querySelector('#ordersFilterChips .gh-fchip-op').textContent === 'AND'", "operator AND");
  await expectRows([], "draft AND done");
  passed.add("toggle-and-or");
});

test("backspace-removes-last-chip", async () => {
  await openActor("coord-1");
  await commit("trang_thai:cancelled");
  await expectRows(expectedIds("status-cancelled"), "cancelled");
  await press(page, "Backspace");
  await expectRows(allIds, "chip removed");
  assert.equal((await state()).chips, 0);
  passed.add("backspace-removes-last-chip");
});

test("esc-cancels-and-returns-focus", async () => {
  await openActor("coord-1");
  await commit("trang_thai:ready");
  await expectRows(expectedIds("status-ready"), "ready");
  await focusInput();
  await typeText(page, "khach");
  await waitFor("document.getElementById('sharedPopover').dataset.popKind === 'filter-ac' && document.getElementById('sharedPopover').classList.contains('open')", "suggestions open");
  await press(page, "Escape");
  const s = await state();
  assert.equal(s.input, "");
  assert.equal(s.chips, 1);
  assert.equal(await page.eval("document.activeElement.id"), "ordersTableWrap");
  assert.equal(await page.eval("document.getElementById('sharedPopover').classList.contains('open')"), false);
  await expectRows(expectedIds("status-ready"), "ready kept");
  passed.add("esc-cancels-and-returns-focus");
});

test("error-then-recover", async () => {
  await openActor("coord-1");
  await commit("dien_tich:abc");
  await waitFor("document.getElementById('ordersFilterBox').dataset.errorCode === 'invalid_number'", "error shown");
  assert.equal((await state()).offset, 10);
  await press(page, "Escape");
  assert.equal(await page.eval("document.getElementById('ordersFilterBox').classList.contains('is-error')"), false);
  await commit("trang_thai:sync");
  await expectRows(expectedIds("status-sync"), "recovered");
  passed.add("error-then-recover");
});

test("required-cases.json ids equal the executed and passed ids", () => {
  const want = required.cases.map((c) => c.id).sort();
  for (const c of uiCases) assert.ok(want.indexOf("query:" + c.id) >= 0, "required-cases.json misses query:" + c.id);
  assert.deepEqual(Array.from(passed).sort(), want);
});
