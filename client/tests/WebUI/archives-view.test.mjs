// Tests for archives-view.js (Lat 3a, spec items 14-15):
// Capability gating (production waiting state when supported=false), isolated mock archive tabs with duplicate order ID 101,
// fixture archive filter cases, tab close/reopen, and permission loss.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";
import { lowContrast } from "./low-contrast.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

// Header labels and cell texts that end in an ellipsis or are clipped by their column.
const clipped = (table) => app.eval("Array.from(document.querySelectorAll('" + table + " th .th-label, " + table + " tbody td, " + table + " tbody input, " + table + " tbody .pw-cell-pick-val')).filter((n) => n.getClientRects().length && !n.classList.contains('gh-fill-spacer') && n.scrollWidth > n.clientWidth + 1).map((n) => n.textContent || n.value || n.placeholder)");
const lowText = (root) => app.eval("(" + lowContrast + ")(" + JSON.stringify(root) + ")");

const panel = () => app.eval("document.getElementById('rightPanel').textContent");

async function openArchives(q) {
  await app.open(Object.assign({ actor: "coord-1", rows: 20 }, q));
  await app.click('#mainNav .sb-sub-btn[data-tab="archives"]');
  await app.until(() => app.eval("Boolean(document.getElementById('archWaitingWrap'))"), "archives mounted");
}

test("real mode (supported: false) shows waiting state and never calls /local/api/archives/mock", async () => {
  await openArchives({ archives: "off" });
  await app.until(() => app.eval("!document.getElementById('archWaitingWrap').classList.contains('hidden')"), "waiting card");
  assert.equal(await app.eval("document.getElementById('archTabsBar').classList.contains('hidden')"), true);
  assert.equal(await app.eval("document.getElementById('archBodySplit').classList.contains('hidden')"), true);
  const writes = (await app.control({})).loads || [];
  assert.equal(writes.some((p) => p.includes("/archives/mock")), false);
});

test("two open mock archives with duplicate order ID 101 keep completely isolated rows, filters, details and events", async () => {
  await openArchives();
  await app.until(() => app.eval("document.querySelectorAll('#archListTbody tr[data-archive-id]').length === 2"), "2 archives listed");

  // Open arc-a and arc-b in separate tabs.
  await app.dblclick('#archListTbody tr[data-archive-id="arc-a"]');
  await app.until(() => app.eval("document.querySelectorAll('#archTbody tr[data-row-idx]').length === 2"), "arc-a rows");

  // Fixture case archive-a-duplicate-101: filter to "Goi A" and inspect order 101.
  await app.click("#archDetailSearch");
  await app.type('khach_hang:"G\u00f3i A"');
  await app.key("Enter");
  await app.until(async () => (await app.eval("document.getElementById('archDetailFilterBox').dataset.resultCount")) === "1", "arc-a filtered to 1");
  await app.click('#archTbody tr[data-row-idx="0"] td[data-col-key="customer"]');
  await app.until(async () => (await panel()).includes("PW-101"), "arc-a detail 101");
  const detailA = await panel();
  assert.ok(detailA.includes("Kh\u00e1ch G\u00f3i A"));
  // An event reads as in the order inspector: its name in Vietnamese, the reason, who and when.
  await app.click('#rightPanel [data-rp-tab="history"]');
  assert.match(await app.eval("document.querySelector('#rightPanel .rp-hist-item').textContent"), /^T\u1ea1o nh\u00e1p \(from A\) \u00b7 L\u00ea Thu H\u00e0 \u00b7 \d\d\/\d\d\/\d{4}/);

  // Switch back to list tab and open arc-b.
  await app.click('#archTabsBar [data-arch-tab="list"]');
  await app.dblclick('#archListTbody tr[data-archive-id="arc-b"]');
  await app.until(() => app.eval("document.querySelectorAll('#archTbody tr[data-row-idx]').length === 1"), "arc-b rows");

  // Fixture case archive-b-does-not-see-a: query for Goi A OR PW-102 yields 0 rows in arc-b.
  await app.click("#archDetailSearch");
  await app.type('khach_hang:"G\u00f3i A" OR ma_lenh:PW-102');
  await app.key("Enter");
  await app.until(async () => (await app.eval("document.getElementById('archDetailFilterBox').dataset.resultCount")) === "0", "arc-b sees none of A");

  // Clear filter -> fixture case archive-b-duplicate-101: inspect order 101 in arc-b.
  await app.click("#archDetailSearchClear");
  await app.click("#archDetailSearch");
  await app.type("ma_lenh:PW-101");
  await app.key("Enter");
  await app.until(async () => (await app.eval("document.getElementById('archDetailFilterBox').dataset.resultCount")) === "1", "arc-b PW-101");
  await app.click('#archTbody tr[data-row-idx="0"] td[data-col-key="customer"]');
  await app.until(async () => (await panel()).includes("PW-101"), "arc-b detail 101");
  const detailB = await panel();
  assert.ok(detailB.includes("Kh\u00e1ch G\u00f3i B"));

  // Switch back to arc-a tab -> its own filter, selection and detail (from A) are preserved!
  await app.click('#archTabsBar [data-arch-tab="arc-a"]');
  await app.until(async () => (await panel()).includes("Kh\u00e1ch G\u00f3i A"), "back to arc-a");
  assert.equal(await app.eval("document.getElementById('archDetailFilterBox').dataset.resultCount"), "1");

  // Close arc-a tab and reopen it -> its previous filter is cleared.
  await app.click('#archTabsBar [data-arch-close="arc-a"]');
  await app.until(() => app.eval("!document.querySelector('#archTabsBar [data-arch-tab=\"arc-a\"]')"), "arc-a closed");
  await app.click('#archTabsBar [data-arch-tab="list"]');
  await app.dblclick('#archListTbody tr[data-archive-id="arc-a"]');
  await app.until(() => app.eval("document.getElementById('archDetailFilterBox').dataset.resultCount === '2'"), "reopened arc-a fresh");
});

test("going from a package to another keeps what was picked in each", async () => {
  await openArchives();
  const pick = async (code) => {
    const idx = await app.eval("Array.from(document.querySelectorAll('#archTbody tr[data-row-idx]')).findIndex((r) => r.textContent.includes('" + code + "'))");
    await app.click('#archTbody tr[data-row-idx="' + idx + '"] td[data-col-key="customer"]');
  };
  const picked = () => app.eval("[(document.querySelector('#rpHeaderTitle .rp-code.num') || {}).textContent || '', document.querySelectorAll('#archTbody tr.selected').length].join()");
  await app.until(() => app.eval("Boolean(document.querySelector('#archListTbody tr[data-archive-id]'))"), "list");
  await app.dblclick('#archListTbody tr[data-archive-id="arc-b"]');
  await app.until(() => app.eval("document.querySelectorAll('#archTbody tr[data-row-idx]').length === 1"), "arc-b rows");
  await pick("PW-101");
  await app.until(async () => (await picked()) === "PW-101,1", "picked in B");
  await app.click('#archTabsBar [data-arch-tab="list"]');
  await app.dblclick('#archListTbody tr[data-archive-id="arc-a"]');
  await app.until(() => app.eval("document.querySelectorAll('#archTbody tr[data-row-idx]').length === 2"), "arc-a rows");
  assert.equal(await picked(), ",0"); // both packages hold order 101
  await pick("PW-102"); // only A holds it
  await app.until(async () => (await picked()) === "PW-102,1", "picked in A");
  await app.click('#archTabsBar [data-arch-tab="arc-b"]');
  await app.until(() => app.eval("document.querySelectorAll('#archTbody tr[data-row-idx]').length === 1"), "back in B");
  assert.equal(await picked(), "PW-101,1");
});

test("403 permission loss clears archives and shows notice", async () => {
  await app.open({ actor: "coord-1", rows: 20 });
  await app.control({ faults: { archivesPerm: 403 } });
  await app.click('#mainNav .sb-sub-btn[data-tab="archives"]');
  await app.until(() => app.eval("Boolean(document.querySelector('[data-notice=\"archives-load\"]'))"), "archives 403 notice");
  assert.equal(await app.eval("document.getElementById('archTabsBar').classList.contains('hidden')"), true);
});

test("an open package follows the mockup: details beside the filter bar, hidden and shown by the pin button", async () => {
  await openArchives();
  await app.until(() => app.eval("document.querySelectorAll('#archListTbody tr[data-archive-id]').length === 2"), "2 archives listed");
  assert.deepEqual(await clipped("#archListTable"), []);
  assert.equal(await app.eval("document.getElementById('archInspectorToggle').getClientRects().length"), 0);
  await app.dblclick('#archListTbody tr[data-archive-id="arc-a"]');
  await app.until(() => app.eval("document.querySelectorAll('#archTbody tr[data-row-idx]').length === 2"), "arc-a rows");
  assert.equal(await app.eval("document.querySelectorAll('#archTable .col-ro-ico').length"), 0);
  await app.click('#archTbody tr[data-row-idx="0"] td[data-col-key="customer"]');
  await app.until(() => app.eval("document.querySelector('#rpHeaderTitle .badge') !== null"), "order header");
  assert.match(await panel(), /4000 \u00d7 1500 mm/);
  assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('#rightPanel input:not([readonly]), #rightPanel textarea, #rightPanel .rp-footer .btn')).filter((n) => n.getClientRects().length).map((n) => n.outerHTML)"), []); // nothing changes a package
  const shown = () => app.eval("document.getElementById('rightPanel').getClientRects().length");
  assert.equal(await shown(), 1);
  await app.click("#archInspectorToggle");
  assert.equal(await app.eval("document.getElementById('rightDock').getClientRects().length"), 0);
  await app.key(".", { ctrl: true });
  assert.equal(await shown(), 1);
  // Several rows: the sums come from the rows of the package, not from Orders.
  await app.click('#archTbody tr[data-row-idx="0"] td[data-col-key="customer"]');
  await app.key("a", { ctrl: true });
  await app.until(async () => /14\.40 m\u00b2.*PW-101.*PW-102/.test(await panel()), "summary of the two rows");
  await app.click('#archTabsBar [data-arch-tab="list"]');
  assert.equal(await shown(), 0);
});

test("months are packed from the bottom bar: presets, overlap, months by hand and the new package on top", async () => {
  await openArchives();
  await app.until(() => app.eval("document.querySelectorAll('#archListTbody tr[data-archive-id]').length === 2"), "2 archives listed");
  const range = () => app.eval("document.getElementById('archRangeLabel').textContent");
  const said = () => app.eval("document.getElementById('toastMsg').textContent");
  assert.equal(await range(), "10/2026 \u2013 11/2026");
  await app.click("#archRangeBtn");
  const presets = await app.eval("Array.from(document.querySelectorAll('#sharedPopover .pop-item')).map((n) => Array.from(n.querySelectorAll('span')).filter((x) => !x.children.length).map((x) => x.textContent).join('|'))");
  assert.deepEqual(presets, [
    "Th\u00e1ng tr\u01b0\u1edbc|11/2026|1 th\u00e1ng",
    "2 th\u00e1ng g\u1ea7n nh\u1ea5t|10/2026 \u2013 11/2026|2 th\u00e1ng",
    "Qu\u00fd tr\u01b0\u1edbc|Qu\u00fd 3/2026 \u00b7 07/2026 \u2013 09/2026|\u0110\u00e3 \u0111\u00f3ng",
    "6 th\u00e1ng tr\u01b0\u1edbc|06/2026 \u2013 11/2026|\u0110\u00e3 \u0111\u00f3ng",
    "N\u0103m tr\u01b0\u1edbc|01/2025 \u2013 12/2025|12 th\u00e1ng"
  ]);
  await app.click("#sharedPopover .pop-item:nth-of-type(3)");
  assert.equal(await range(), "07/2026 \u2013 09/2026");
  await app.click("#archCreateBtn");
  assert.match(await app.until(said, "overlap"), /archive-2026-08_2026-09\.zip/);

  // Two months picked by hand: the wrong way round they are swapped, the running month cannot be picked.
  await app.click("#archRangeBtn");
  await app.click("#archCustomTo");
  assert.equal(await app.eval("document.querySelectorAll('#pwWin11Cal .w11-my-btn:disabled').length"), 1); // December
  await app.click("#pwWin11Cal .w11-my-btn:nth-child(10)");
  assert.equal(await app.eval("document.getElementById('archCustomTo').textContent"), "10/2026");
  await app.click("#archCustomFrom");
  await app.click("#pwWin11Cal .w11-foot-btn"); // the last closed month
  assert.equal(await app.eval("document.getElementById('archCustomFrom').textContent"), "11/2026");
  await app.click("#archRangeCustomApply");
  assert.equal(await range(), "10/2026 \u2013 11/2026");

  await app.click("#archCreateBtn");
  await app.until(() => app.eval("!document.getElementById('pwConfirmModal').classList.contains('hidden')"), "question");
  assert.match(await app.eval("document.getElementById('pwConfirmMsg').textContent"), /10\/2026 \u2013 11\/2026/);
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(() => app.eval("document.querySelectorAll('#archListTbody tr[data-archive-id]').length === 3"), "third package");
  assert.match(await app.eval("document.querySelector('#archListTbody tr').textContent"), /archive-2026-10_2026-11\.zip/);
});

for (const theme of ["light", "dark"]) {
  test("all text of Archives reaches 4.5:1, " + theme, async () => {
    await openArchives({ theme });
    await app.until(() => app.eval("document.querySelectorAll('#archListTbody tr[data-archive-id]').length === 2"), "2 archives listed");
    assert.deepEqual(await lowText("#view-archives"), []);
    await app.dblclick('#archListTbody tr[data-archive-id="arc-a"]');
    await app.until(() => app.eval("document.querySelectorAll('#archTbody tr[data-row-idx]').length === 2"), "arc-a rows");
    assert.deepEqual(await lowText("#view-archives"), []);
    await app.click('#archTbody tr[data-row-idx="0"] td[data-col-key="customer"]');
    await app.until(() => app.eval("document.querySelector('#rpHeaderTitle .badge') !== null"), "order header");
    assert.deepEqual(await lowText("#view-archives"), []);
    await openArchives({ theme, archives: "off" });
    assert.deepEqual(await lowText("#view-archives"), []);
  });
}

test("a layout reset puts the fitted widths of an open package back", async () => {
  await openArchives();
  await app.dblclick('#archListTbody tr[data-archive-id="arc-a"]');
  await app.until(() => app.eval("document.querySelectorAll('#archTbody tr[data-row-idx]').length === 2"), "arc-a rows");
  const widths = () => app.eval("Array.from(document.querySelectorAll('#archThead th[data-col-key]')).map((n) => Math.round(n.getBoundingClientRect().width))");
  const was = await widths();
  await app.eval("import('/js/core/store.js').then((m) => { m.store.emit('layout', { tables: {} }); return true; })");
  assert.deepEqual(await widths(), was);
});

test("when a new month begins the last closed month and the default range move along, a range picked by hand stays", async () => {
  await openArchives();
  await app.until(() => app.eval("document.querySelectorAll('#archListTbody tr[data-archive-id]').length === 2"), "2 archives listed");
  const range = () => app.eval("document.getElementById('archRangeLabel').textContent");
  const day = (iso) => app.eval("import('/js/core/store.js').then((m) => { m.store.todayIso = '" + iso + "'; m.store.emit('today', ''); return true; })");
  assert.equal(await range(), "10/2026 \u2013 11/2026");
  await day("2027-01-01");
  assert.equal(await range(), "11/2026 \u2013 12/2026");
  await app.click("#archRangeBtn");
  assert.match(await app.eval("document.querySelector('#sharedPopover .pop-item').textContent"), /12\/2026/);
  await app.click("#sharedPopover .pop-item"); // the last month
  await day("2027-02-01");
  assert.equal(await range(), "12/2026");
});

test("in a narrow window the detail button of a package opens the panel over the table", async () => {
  await openArchives();
  await app.page.send("Emulation.setDeviceMetricsOverride", { width: 860, height: 700, deviceScaleFactor: 1, mobile: false });
  try {
    await app.dblclick('#archListTbody tr[data-archive-id="arc-a"]');
    await app.until(() => app.eval("document.querySelectorAll('#archTbody tr[data-row-idx]').length === 2"), "arc-a rows");
    const shown = () => app.eval("document.getElementById('rightPanel').classList.contains('floating-open')");
    assert.equal(await shown(), false);
    await app.click("#archInspectorToggle");
    await app.until(shown, "panel open");
  } finally { await app.page.send("Emulation.clearDeviceMetricsOverride"); }
});
