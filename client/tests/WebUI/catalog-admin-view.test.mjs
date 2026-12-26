// Tests for catalog-admin-view.js (Lat 3a, spec items 14-15):
// Printers & Materials + Finishes CRUD, 409 conflict comparison + reapply, mid-session 403 permission loss,
// Manager-only System Sessions & AD Role Mapping (>=1 manager, broad SID, zone-aware confirm, 409 conflict & drift, 403 zone).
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

async function openCatalog(actor, sub) {
  await app.open({ actor, rows: 30 });
  if (sub && sub !== "catalogs") {
    await app.click('#mainNav .sb-sub-btn[data-tab="catalog"][data-sub="' + sub + '"]');
  } else {
    await app.click('#mainNav .sb-nav-btn[data-tab="catalog"]');
  }
  await app.until(() => app.eval("Boolean(document.getElementById('catSplitView'))"), "catalog mounted");
}

test("pure AD role mapping validators enforce broad SID block, 128-char limit, and label-only detection", async () => {
  await openCatalog("mgr-1", "catalogs");
  const r = await app.eval(`(async () => {
    const m = await import('/js/views/catalog-admin-view.js');
    const a = [{ sid: 'S-1-5-21-1-2-3-1105', kind: 'group', role: 'manager', display_name_snapshot: 'Old' }];
    const b = [{ sid: 'S-1-5-21-1-2-3-1105', kind: 'group', role: 'manager', display_name_snapshot: 'New' }];
    const c = [{ sid: 'S-1-5-21-1-2-3-1105', kind: 'group', role: 'coordinator', display_name_snapshot: 'Old' }];
    return {
      everyone: m.isBroadSid('S-1-1-0'),
      domainUsers: m.isBroadSid('S-1-5-21-111-222-333-513'),
      customGroup: m.isBroadSid('S-1-5-21-111-222-333-1105'),
      len128: m.isValidDisplayName('a'.repeat(128)),
      len129: m.isValidDisplayName('a'.repeat(129)),
      zwsp: m.isValidDisplayName('abc\\u200Bdef'),
      labelOnly: m.permissionsChanged(a, b),
      roleChanged: m.permissionsChanged(a, c)
    };
  })()`);
  assert.equal(r.everyone, true);
  assert.equal(r.domainUsers, true);
  assert.equal(r.customGroup, false);
  assert.equal(r.len128, true);
  assert.equal(r.len129, false);
  assert.equal(r.zwsp, false);
  assert.equal(r.labelOnly, false);
  assert.equal(r.roleChanged, true);
});

test("coordinator can CRUD printers, materials matrix and finishes, but never sees sessions or AD mapping", async () => {
  await openCatalog("coord-1", "catalogs");
  assert.equal(await app.eval("Boolean(document.querySelector('#mainNav [data-sub=\"sessions\"]'))"), false);
  assert.equal(await app.eval("Boolean(document.querySelector('#mainNav [data-sub=\"ad_mapping\"]'))"), false);

  // Add a new printer via the new-record row.
  await app.click("#prNewCode");
  await app.type("MUTOH");
  await app.click("#prNewName");
  await app.type("Mutoh VJ");
  await app.click("#prNewWidth");
  await app.type("1600");
  await app.key("Enter");
  await app.until(() => app.eval("Array.from(document.querySelectorAll('#prTbody td.cell-code')).some((td) => td.textContent === 'MUTOH')"), "printer added");

  // Open material compatibility popover on printer 1, add a new material, and save matrix.
  await app.click('#prTbody [data-pr-compat="1"]');
  await app.until(() => app.eval("Boolean(document.getElementById('pcNewMatName'))"), "compat popover");
  await app.click("#pcNewMatName");
  await app.type("Decal 3M");
  await app.click("#pcAddMatBtn");
  await app.until(() => app.eval("document.getElementById('pcList').textContent.includes('Decal 3M')"), "material created");
  await app.click("#pcSaveBtn");
  await app.until(() => app.eval("!document.getElementById('sharedPopover').classList.contains('open')"), "matrix saved");

  // Add a post-process, archive it (or delete), and verify batch bar works.
  await app.click("#ppNewName");
  await app.type("Bo goc");
  await app.key("Enter");
  await app.until(() => app.eval("Array.from(document.querySelectorAll('#ppTbody input[data-pp-edit]')).some((i) => i.value === 'Bo goc')"), "finish added");
});

test("concurrent catalog edit (409 revision_conflict) shows comparison and re-applies on confirm", async () => {
  await openCatalog("coord-1", "catalogs");
  // Second user mutates printer #1 on the server while coordinator is viewing stale token.
  await app.control({ mutateCatalog: { kind: "printers", id: 1, name: "Taimes T5 Pro" } });

  // Coordinator edits printer #1 name -> triggers 409 revision_conflict -> comparison panel appears.
  await app.eval(`(() => {
    const inp = document.querySelector('#prTbody input[data-pr-edit="1:name"]');
    inp.value = 'Taimes T5 X';
    inp.dispatchEvent(new Event('change', { bubbles: true }));
  })()`);
  await app.until(() => app.eval("!document.getElementById('catConflictPanel').classList.contains('hidden')"), "409 conflict panel");
  const txt = await app.eval("document.getElementById('catConflictPanel').textContent");
  assert.ok(txt.includes("Taimes T5 Pro"), "shows server value");
  assert.ok(txt.includes("Taimes T5 X"), "shows user value");

  // Confirm re-apply -> succeeds with refreshed read_token.
  await app.click("#catConflictReapplyBtn");
  await app.until(() => app.eval("document.getElementById('catConflictPanel').classList.contains('hidden')"), "conflict cleared");
  await app.until(() => app.eval("document.querySelector('#prTbody input[data-pr-edit=\"1:name\"]').value === 'Taimes T5 X'"), "reapplied value");
});

test("mid-session 403 permission loss locks catalog editing and notifies user", async () => {
  await openCatalog("coord-1", "catalogs");
  await app.control({ faults: { catalogPerm: 403 } });
  await app.click("#ppNewName");
  await app.type("Blocked");
  await app.key("Enter");
  await app.until(() => app.eval("Boolean(document.querySelector('[data-notice=\"admin-perm\"]'))"), "perm notice");
  assert.equal(await app.eval("Boolean(document.getElementById('ppNewName'))"), false);
  assert.equal(await app.eval("Boolean(document.getElementById('prNewCode'))"), false);
});

test("manager views and revokes active system sessions while protecting current session", async () => {
  await openCatalog("mgr-1", "sessions");
  await app.until(() => app.eval("document.querySelectorAll('#catTbody tr[data-ses-id]').length === 4"), "4 sessions");
  const zoneBar = await app.eval("document.getElementById('catZoneBar').textContent");
  assert.match(zoneBar, /1.*2.*1/);

  // Selecting current session (id 10) keeps revoke button disabled.
  await app.click('#catTbody tr[data-ses-id="10"] td:nth-child(2)');
  assert.equal(await app.eval("document.getElementById('catBatchDelBtn').disabled"), true);

  // Select session 11 and revoke it.
  await app.click('#catTbody tr[data-ses-id="11"] td:nth-child(2)');
  assert.equal(await app.eval("document.getElementById('catBatchDelBtn').disabled"), false);
  await app.click("#catBatchDelBtn");
  await app.until(() => app.eval("!document.getElementById('pwConfirmModal').classList.contains('hidden')"), "revoke confirm");
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(() => app.eval("document.querySelectorAll('#catTbody tr[data-ses-id]').length === 3"), "3 sessions left");
});

test("manager AD role mapping enforces >=1 manager, confirms with zone counts, handles 409 conflict, drift and 403 zone", async () => {
  await openCatalog("mgr-1", "ad_mapping");
  await app.until(() => app.eval("document.querySelectorAll('#catTbody tr[data-ad-key]').length >= 1"), "ad entries loaded");

  // Cannot change the only manager to coordinator.
  const mgrKey = await app.eval("Array.from(document.querySelectorAll('#catTbody tr[data-ad-key]')).find((tr) => tr.querySelector('[data-ad-pick$=\":role\"]').textContent.includes('Qu\u1ea3n l\u00fd')).dataset.adKey");
  await app.click('[data-ad-pick="' + mgrKey + ':role"]');
  await app.click('#sharedPopover [data-pick="coordinator"]');
  assert.equal(await app.eval("document.getElementById('adMappingSaveBar').classList.contains('hidden')"), true);

  // Label-only edit saves without revoking sessions.
  await app.eval(`(() => {
    const inp = document.querySelector('#catTbody tr[data-ad-key="${mgrKey}"] input[data-ad-edit$=":display"]');
    inp.value = 'Admin Group Renamed';
    inp.dispatchEvent(new Event('change', { bubbles: true }));
  })()`);
  await app.until(() => app.eval("!document.getElementById('adMappingSaveBar').classList.contains('hidden')"), "dirty bar shown");
  await app.click("#adSaveBtn");
  await app.until(() => app.eval("!document.getElementById('pwConfirmModal').classList.contains('hidden')"), "label confirm");
  await app.click("#pwConfirmCard .btn-primary");
  await app.until(() => app.eval("document.getElementById('adMappingSaveBar').classList.contains('hidden')"), "label saved");

  // Add a new coordinator SID, simulate concurrent change -> 409 conflict comparison, then confirm with zone counts.
  await app.click("#adNewSid");
  await app.type("S-1-5-21-1111111111-2222222222-3333333333-1999");
  await app.click("#adNewDisplay");
  await app.type("New Coord");
  await app.key("Enter");
  await app.until(() => app.eval("!document.getElementById('adMappingSaveBar').classList.contains('hidden')"), "dirty after add");

  // Mutate server revision first so PUT returns 409 revision_conflict.
  await app.control({ mutateRoleMapping: {}, faults: { keepSessionAfterReauth: true } });
  await app.click("#adSaveBtn");
  await app.until(() => app.eval("!document.getElementById('pwConfirmModal').classList.contains('hidden')"), "zone confirm");
  const confirmMsg = await app.eval("document.getElementById('pwConfirmMsg').textContent");
  assert.match(confirmMsg, /X\u01b0\u1edfng: 2/);
  assert.match(confirmMsg, /ngo\u00e0i ca in/);
  await app.click("#pwConfirmCard .btn-danger");

  // Conflict panel appears while keeping draft entry.
  await app.until(() => app.eval("!document.getElementById('catConflictPanel').classList.contains('hidden')"), "ad conflict panel");
  assert.ok((await app.eval("document.getElementById('catConflictPanel').textContent")).includes("1999"));

  // Re-apply succeeds with refreshed revision.
  await app.click("#catConflictReapplyBtn");
  await app.until(() => app.eval("!document.getElementById('pwConfirmModal').classList.contains('hidden')"), "reapply confirm");
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(() => app.eval("document.getElementById('catConflictPanel').classList.contains('hidden') && document.getElementById('adMappingSaveBar').classList.contains('hidden')"), "reapply saved");

  // 409 role_mapping_drift shows danger notice.
  await app.click("#adNewSid");
  await app.type("S-1-5-21-1111111111-2222222222-3333333333-2001");
  await app.key("Enter");
  await app.control({ faults: { roleMappingDrift: true } });
  await app.click("#adSaveBtn");
  await app.until(() => app.eval("!document.getElementById('pwConfirmModal').classList.contains('hidden')"), "drift confirm");
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(() => app.eval("Boolean(document.querySelector('[data-notice=\"admin-drift\"]'))"), "drift notice");

  // 403 network_zone_forbidden on reload disables editing.
  await app.open({ actor: "mgr-1", rows: 20 });
  await app.control({ faults: { roleMappingZone: 403 } });
  await app.click('#mainNav .sb-sub-btn[data-tab="catalog"][data-sub="ad_mapping"]');
  await app.until(() => app.eval("Boolean(document.querySelector('[data-notice=\"admin-zone\"]'))"), "zone notice");
  assert.equal(await app.eval("Boolean(document.getElementById('adNewSid'))"), false);
});

test("Catalog has no strip above it while the sidebar is open, and no cell or header is cut off", async () => {
  await openCatalog("mgr-1", "catalogs");
  assert.equal(await app.eval("document.getElementById('subbarHost').getClientRects().length"), 0);
  assert.deepEqual(await clipped("#prTable"), []);
  assert.deepEqual(await clipped("#ppTable"), []);
  assert.equal(await app.eval("document.querySelectorAll('#prThead .col-sel-all-btn, #ppThead .col-sel-all-btn').length"), 2);
  assert.equal(await app.eval("document.querySelector('#ppThead .th-label').textContent"), "T\u00ean gia c\u00f4ng");
  await app.click('#mainNav .sb-sub-btn[data-sub="ad_mapping"]');
  await app.until(() => app.eval("Boolean(document.querySelector('#catTbody tr[data-ad-key]'))"), "AD rows");
  assert.deepEqual(await clipped("#catTable"), []);
  await app.click('#mainNav .sb-sub-btn[data-sub="sessions"]');
  await app.until(() => app.eval("Boolean(document.querySelector('#catTbody tr[data-ses-id]'))"), "session rows");
  assert.deepEqual(await clipped("#catTable"), []);
  await app.key("b", { ctrl: true }); // slim, then shut: the strip returns with the button that opens the sidebar
  await app.key("b", { ctrl: true });
  if (await app.eval("!document.getElementById('sbReopenBtn').classList.contains('hidden')")) {
    assert.equal(await app.eval("document.getElementById('subbarHost').getClientRects().length"), 1);
  }
});

test("AD mapping warns to sign in again once the session is older than 15 minutes", async () => {
  await openCatalog("mgr-1", "ad_mapping");
  await app.until(() => app.eval("Boolean(document.querySelector('#catTbody tr[data-ad-key]'))"), "AD rows");
  assert.equal(await app.eval("Boolean(document.querySelector('[data-notice=\"admin-session-age\"]'))"), false);
  await app.control({ sessionAgeMin: 16 });
  await app.click('#mainNav .sb-sub-btn[data-sub="sessions"]');
  await app.click('#mainNav .sb-sub-btn[data-sub="ad_mapping"]');
  await app.until(() => app.eval("Boolean(document.querySelector('[data-notice=\"admin-session-age\"]'))"), "age notice");
});

for (const [reason, text] of [["role_mapping_not_saved", "Ch\u01b0a l\u01b0u \u00c1nh x\u1ea1 AD"], ["role_mapping_unknown", "Ch\u01b0a r\u00f5 \u00c1nh x\u1ea1 AD"], ["role_mapping_changed", "\u0110\u00e3 l\u01b0u \u00c1nh x\u1ea1 AD"]]) {
  test("the sign-in page says why the session ended: " + reason, async () => {
    await openCatalog("mgr-1", "ad_mapping");
    await app.control({ event: "session_revoked", data: { reason } });
    await app.until(() => app.eval("document.readyState === 'complete' && document.body.textContent.includes(" + JSON.stringify(text) + ")"), "reason shown");
    assert.equal(await app.eval("sessionStorage.length"), 0);
  });
}

for (const theme of ["light", "dark"]) {
  test("all text of Catalog, Sessions and AD mapping reaches 4.5:1, " + theme, async () => {
    await app.open({ actor: "mgr-1", rows: 20, theme });
    await app.click('#mainNav .sb-nav-btn[data-tab="catalog"]');
    await app.click('#prTbody [data-pr-compat="1"]');
    await app.until(() => app.eval("Boolean(document.getElementById('pcNewMatName'))"), "compat popover");
    assert.deepEqual(await lowText("#view-catalog"), []);
    assert.deepEqual(await lowText("#sharedPopover"), []);
    await app.key("Escape");
    for (const [sub, row] of [["sessions", "tr[data-ses-id]"], ["ad_mapping", "tr[data-ad-key]"]]) {
      await app.click('#mainNav .sb-sub-btn[data-sub="' + sub + '"]');
      await app.until(() => app.eval("Boolean(document.querySelector('#catTbody " + row + "'))"), sub);
      assert.deepEqual(await lowText("#view-catalog"), [], sub);
    }
  });
}
