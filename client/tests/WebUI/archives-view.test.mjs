// Tests for archives-view.js (Lat 3a, spec items 14-15):
// Capability gating (production waiting state when supported=false), isolated mock archive tabs with duplicate order ID 101,
// fixture archive filter cases, tab close/reopen, and permission loss.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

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
  await app.until(() => app.eval("document.getElementById('archDetailPane').dataset.orderId === '101'"), "arc-a detail 101");
  const detailA = await app.eval("document.getElementById('archDetailBody').textContent");
  assert.ok(detailA.includes("Kh\u00e1ch G\u00f3i A"));
  assert.ok(detailA.includes("from A"));
  assert.ok(!detailA.includes("from B"));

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
  await app.until(() => app.eval("document.getElementById('archDetailPane').dataset.archiveId === 'arc-b'"), "arc-b detail 101");
  const detailB = await app.eval("document.getElementById('archDetailBody').textContent");
  assert.ok(detailB.includes("Kh\u00e1ch G\u00f3i B"));
  assert.ok(detailB.includes("from B"));
  assert.ok(!detailB.includes("from A"));

  // Switch back to arc-a tab -> its own filter, selection and detail (from A) are preserved!
  await app.click('#archTabsBar [data-arch-tab="arc-a"]');
  await app.until(() => app.eval("document.getElementById('archDetailPane').dataset.archiveId === 'arc-a'"), "back to arc-a");
  assert.equal(await app.eval("document.getElementById('archDetailFilterBox').dataset.resultCount"), "1");
  assert.ok((await app.eval("document.getElementById('archDetailBody').textContent")).includes("from A"));

  // Close arc-a tab and reopen it -> its previous filter is cleared.
  await app.click('#archTabsBar [data-arch-close="arc-a"]');
  await app.until(() => app.eval("!document.querySelector('#archTabsBar [data-arch-tab=\"arc-a\"]')"), "arc-a closed");
  await app.click('#archTabsBar [data-arch-tab="list"]');
  await app.dblclick('#archListTbody tr[data-archive-id="arc-a"]');
  await app.until(() => app.eval("document.getElementById('archDetailFilterBox').dataset.resultCount === '2'"), "reopened arc-a fresh");
});

test("403 permission loss clears archives and shows notice", async () => {
  await app.open({ actor: "coord-1", rows: 20 });
  await app.control({ faults: { archivesPerm: 403 } });
  await app.click('#mainNav .sb-sub-btn[data-tab="archives"]');
  await app.until(() => app.eval("Boolean(document.querySelector('[data-notice=\"archives-load\"]'))"), "archives 403 notice");
  assert.equal(await app.eval("document.getElementById('archTabsBar').classList.contains('hidden')"), true);
});
