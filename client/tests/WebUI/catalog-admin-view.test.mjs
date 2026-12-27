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

async function openCatalog(actor, sub, q) {
  await app.open(Object.assign({ actor, rows: 30 }, q));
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
  const { loads, writes } = await app.control({});
  assert.deepEqual(loads.concat(writes.map((w) => w.path)).filter((p) => p.includes("/admin/")), []);
});

test("concurrent catalog edit (409 revision_conflict) shows comparison and re-applies on confirm", async () => {
  await openCatalog("coord-1", "catalogs");
  // Second user mutates printer #1 on the server while coordinator is viewing stale token.
  await app.control({ mutateCatalog: { kind: "printers", id: 1, name: "Taimes T5 Pro" } });

  // Coordinator edits printer #1 name -> triggers 409 revision_conflict -> comparison panel appears.
  await app.eval(`(() => {
    const inp = document.querySelector('#prTbody input[data-pr-edit="1:name"]');
    inp.focus();
    inp.value = 'Taimes T5 X';
    inp.blur();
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
  await app.until(() => app.eval("document.querySelectorAll('#catTbody tr[data-ses-id]').length === 5"), "5 sessions");
  const zoneBar = await app.eval("document.getElementById('catZoneBar').textContent");
  assert.match(zoneBar, /1.*2.*1/);

  const cells = await app.eval("Array.from(document.querySelectorAll('#catTbody tr[data-ses-id=\"11\"] td')).map((n) => n.textContent)");
  assert.ok(cells.includes("Internet"), cells.join());
  assert.match(cells[5], /^\d\d\/\d\d \d\d:\d\d [AP]M$/);

  // Selecting current session (id 10) keeps revoke button disabled.
  await app.click('#catTbody tr[data-ses-id="10"] td:nth-child(2)');
  assert.equal(await app.eval("document.getElementById('catBatchDelBtn').disabled"), true);

  // Select session 11 and revoke it.
  await app.click('#catTbody tr[data-ses-id="11"] td:nth-child(2)');
  assert.equal(await app.eval("document.getElementById('catBatchDelBtn').disabled"), false);
  await app.click("#catBatchDelBtn");
  await app.until(() => app.eval("!document.getElementById('pwConfirmModal').classList.contains('hidden')"), "revoke confirm");
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(() => app.eval("document.querySelectorAll('#catTbody tr[data-ses-id]').length === 4"), "4 sessions left");
  assert.match(await app.eval("document.getElementById('toastMsg').textContent"), /PC-COORD-02/); // the PC, not a count of one
});

test("manager AD role mapping enforces >=1 manager, confirms with zone counts, handles 409 conflict, drift and 403 zone", async () => {
  await openCatalog("mgr-1", "catalogs");
  await app.control({ faults: { roleMappingRevokesAll: true } }); // a server from before revokes_changed_only
  await app.click('#mainNav .sb-sub-btn[data-sub="ad_mapping"]');
  await app.until(() => app.eval("document.querySelectorAll('#catTbody tr[data-ad-key]').length >= 1"), "ad entries loaded");

  // Cannot change the only manager to coordinator.
  const mgrKey = await app.eval("Array.from(document.querySelectorAll('#catTbody tr[data-ad-key]')).find((tr) => tr.querySelector('[data-ad-pick$=\":role\"]').textContent.includes('Qu\u1ea3n l\u00fd')).dataset.adKey");
  await app.click('[data-ad-pick="' + mgrKey + ':role"]');
  await app.click('#sharedPopover [data-pick="coordinator"]');
  assert.equal(await app.eval("document.getElementById('adMappingSaveBar').classList.contains('hidden')"), true);

  // Label-only edit saves without revoking sessions.
  await app.eval(`(() => {
    const inp = document.querySelector('#catTbody tr[data-ad-key="${mgrKey}"] input[data-ad-edit$=":display"]');
    inp.focus();
    inp.value = 'Admin Group Renamed';
    inp.blur();
  })()`);
  await app.until(() => app.eval("!document.getElementById('adMappingSaveBar').classList.contains('hidden')"), "dirty bar shown");
  await app.click("#adSaveBtn");
  await app.until(() => app.eval("!document.getElementById('pwConfirmModal').classList.contains('hidden')"), "label confirm");
  await app.click("#pwConfirmCard .btn-primary");
  await app.until(() => app.eval("document.getElementById('adMappingSaveBar').classList.contains('hidden')"), "label saved");
  assert.match(await toast(), /t\u00ean hi\u1ec3n th\u1ecb/);

  // Add a new coordinator SID, simulate concurrent change -> 409 conflict comparison, then confirm with zone counts.
  await app.click("#adNewSid");
  await app.type("S-1-5-21-1111111111-2222222222-3333333333-1999");
  await app.click("#adNewDisplay");
  await app.type("New Coord");
  await app.key("Enter");
  await app.until(() => app.eval("!document.getElementById('adMappingSaveBar').classList.contains('hidden')"), "dirty after add");

  // Mutate server revision first so PUT returns 409 revision_conflict.
  await app.control({ mutateRoleMapping: {}, faults: { roleMappingRevokesAll: true, keepSessionAfterReauth: true } });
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

test("undoing AD changes says so and leaves nothing to save", async () => {
  await openCatalog("mgr-1", "ad_mapping");
  await app.until(() => app.eval("Boolean(document.querySelector('#catTbody tr[data-ad-key]'))"), "AD rows");
  await app.click("#catTbody tr[data-ad-key] [data-ad-pick$=':kind']");
  await app.click("#sharedPopover .pop-item:not(.active)");
  await app.click("#adDiscardBtn");
  assert.match(await app.eval("document.getElementById('toastMsg').textContent"), /ho\u00e0n t\u00e1c/);
  assert.equal(await app.eval("document.getElementById('adMappingSaveBar').classList.contains('hidden')"), true);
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

const notice = (key) => app.eval("(document.querySelector('[data-notice=\"" + key + "\"]') || {}).textContent || ''");
const sent = async (method, part) => (await app.control({})).writes.filter((w) => w.method === method && w.path.includes(part));
const confirmText = () => app.until(() => app.eval("document.getElementById('pwConfirmModal').classList.contains('hidden') ? '' : document.getElementById('pwConfirmMsg').textContent"), "confirm");
const toast = () => app.eval("(document.getElementById('toastMsg') || {}).textContent || ''");
const panel = () => app.eval("(() => { const p = document.getElementById('catConflictPanel'); return p.classList.contains('hidden') ? '' : p.textContent; })()");
async function openCompat(actor) {
  await openCatalog(actor || "coord-1", "catalogs");
  await app.click('#prTbody [data-pr-compat="1"]');
  await app.until(() => app.eval("Boolean(document.getElementById('pcNewMatName'))"), "compat popover");
  return app.eval("Array.from(document.querySelectorAll('[data-pc-chk]')).reduce((o, c) => { o[c.checked ? 'on' : 'off'].push(Number(c.dataset.pcChk)); return o; }, { on: [], off: [] })");
}

test("saving the materials of a printer another user changed meanwhile asks first", async () => {
  const { on, off } = await openCompat();
  await app.click('[data-pc-chk="' + off[0] + '"]');
  await app.control({ mutateCatalog: { kind: "printer_materials", id: 1, material_ids: on.concat(off[1]) }, event: "catalog.updated" });
  await app.until(() => app.eval("document.querySelectorAll('#prTbody tr[data-pr-id=\"1\"] .finish-chip').length === " + (on.length + 1)), "the change of the other user arrived");
  await app.click("#pcSaveBtn");
  await app.until(panel, "comparison");
  assert.equal((await sent("PUT", "/materials")).length, 1);
  await app.click("#catConflictReapplyBtn");
  await app.until(async () => (await sent("PUT", "/materials")).length === 2, "reapplied"); // the panel closes before it is sent
  assert.equal(await panel(), "");
  assert.deepEqual((await sent("PUT", "/materials"))[1].body.material_ids, on.concat(off[0]).sort((a, b) => a - b));
});

test("a material added in the popover keeps both the ticks not saved yet and the change of another user", async () => {
  const { on, off } = await openCompat();
  await app.click('[data-pc-chk="' + off[0] + '"]');
  await app.control({ mutateCatalog: { kind: "printer_materials", id: 1, material_ids: on.concat(off[1]) } });
  await app.click("#pcNewMatName");
  await app.type("Decal 3M");
  await app.click("#pcAddMatBtn");
  await app.until(() => app.eval("document.getElementById('pcList').textContent.includes('Decal 3M')"), "material created");
  await app.click("#pcSaveBtn");
  const put = await app.until(async () => (await sent("PUT", "/materials"))[0], "saved");
  assert.deepEqual(put.body.material_ids.slice(0, -1), on.concat(off[0], off[1]).sort((a, b) => a - b));
  assert.equal(await panel(), "");
});

test("closing the popover of materials without saving keeps the printer as it was, and a material added there stays", async () => {
  const { off } = await openCompat();
  const cell = () => app.eval("document.querySelector('[data-pr-compat=\"1\"]').textContent");
  const was = await cell();
  await app.click('[data-pc-chk="' + off[0] + '"]');
  await app.click("#pcNewMatName");
  await app.type("Decal 3M");
  await app.click("#pcAddMatBtn");
  await app.until(() => app.eval("document.getElementById('pcList').textContent.includes('Decal 3M')"), "material created");
  await app.click("#pcCancelBtn");
  await confirmText();
  await app.click("#pwConfirmCard .btn-danger");
  assert.equal(await cell(), was);
  assert.equal((await sent("PUT", "/materials")).length, 0);
  await app.click('[data-pr-compat="1"]');
  await app.until(() => app.eval("Boolean(document.getElementById('pcList'))"), "open again");
  assert.deepEqual(await app.eval("[document.querySelector('[data-pc-chk=\"" + off[0] + "\"]').checked, document.getElementById('pcList').textContent.includes('Decal 3M')]"), [false, true]);
});

test("ticks not saved are asked about however the popover closes, and stay when the answer is no", async () => {
  const { off } = await openCompat("mgr-1");
  const tick = '[data-pc-chk="' + off[0] + '"]';
  const open = () => app.eval("document.getElementById('sharedPopover').classList.contains('open')");
  const tab = () => app.eval("document.querySelector('#mainPane > section:not(.hidden)').id");
  const kept = () => app.until(() => app.eval("Boolean(document.querySelector('#sharedPopover.open [data-pc-chk]')) && document.querySelector('" + tick + "').checked"), "popover back with its tick");
  const asks = async () => assert.match(await confirmText(), /t\u01b0\u01a1ng th\u00edch ch\u01b0a l\u01b0u/);
  const no = "#pwConfirmCard .btn:not(.btn-danger)";
  await app.click(tick);
  await app.click(tick); // back as it was: nothing to lose
  await app.key("Escape");
  assert.deepEqual([await open(), await app.eval("document.getElementById('pwConfirmModal').classList.contains('hidden')")], [false, true]);
  await app.click('[data-pr-compat="1"]');
  await app.click(tick);
  await app.key("Escape");
  await asks();
  await app.click(no);
  await kept();
  await app.click("#prTbody tr[data-pr-id=\"3\"] td.cell-code"); // outside
  await asks();
  await app.clickAt({ x: 5, y: 5 }); // beside the dialog: also a no
  await kept();
  for (const to of ['[data-tab="orders"]', '[data-sub="sessions"]']) {
    await app.click("#mainNav " + to);
    await asks();
    await app.click(no);
    await kept();
    assert.deepEqual([await tab(), await app.eval("Boolean(document.querySelector('#prTbody tr[data-pr-id]').offsetParent)")], ["view-catalog", true]);
  }
  // Sign out by keyboard, both steps before the question is drawn: one question, and a no ends it.
  await app.eval("(document.getElementById('roleBtn').click(), Array.from(document.querySelectorAll('#sharedPopover .gh-menu-item')).pop().click(), true)");
  await asks();
  await app.click(no);
  await kept();
  assert.equal((await sent("POST", "/auth/logout")).length, 0);
  // Yes: the click that asked still does its work.
  await app.click('#mainNav [data-tab="orders"]');
  await asks();
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(async () => (await tab()) === "view-orders", "Orders");
  assert.equal(await open(), false);
  assert.equal((await sent("PUT", "/materials")).length, 0);
});

test("the ticks of a printer stay when saving them fails after the popover was closed", async () => {
  const { off } = await openCompat();
  await app.click('[data-pc-chk="' + off[0] + '"]');
  await app.eval("(() => { const f = window.fetch; window.fetch = (u, o) => (o && o.method === 'PUT' && String(u).includes('/materials') ? new Promise((r) => setTimeout(() => r(new Response('{}', { status: 500 })), 400)) : f(u, o)); return true; })()");
  await app.click("#pcSaveBtn");
  await app.key("Escape");
  assert.equal(await app.eval("document.getElementById('sharedPopover').classList.contains('open') || !document.getElementById('pwConfirmModal').classList.contains('hidden')"), false);
  await app.until(() => app.eval("Boolean(document.querySelector('#sharedPopover.open [data-pc-chk=\"" + off[0] + "\"]')) && document.querySelector('[data-pc-chk=\"" + off[0] + "\"]').checked"), "popover back with its tick");
});

test("the minus of a material retires it at once, without deleting it, and the popover keeps its ticks", async () => {
  const { off } = await openCompat();
  const hard = await app.eval("Math.max(...Array.from(document.querySelectorAll('[data-pc-chk]')).map((c) => Number(c.dataset.pcChk)))");
  const other = off.find((id) => id !== hard);
  await app.click('[data-pc-chk="' + other + '"]');
  await app.click('[data-pc-toggle="' + hard + '"]');
  await app.until(async () => (await sent("PATCH", "/materials/")).length === 1, "retired");
  assert.equal((await sent("PATCH", "/materials/"))[0].body.active, false);
  assert.equal((await sent("DELETE", "/materials/")).length, 0);
  await app.until(async () => /ng\u1eebng d\u00f9ng/.test(await app.eval("document.getElementById('toastMsg').textContent")), "said");
  assert.equal(await app.eval("document.getElementById('pwConfirmModal').classList.contains('hidden')"), true);
  assert.equal(await app.eval("document.querySelector('#sharedPopover.open [data-pc-chk=\"" + other + "\"]').checked && !document.getElementById('pcSaveBtn').disabled"), true);
});

test("the panes of Catalog move by their header, hide by the bar and come back by a chip, sidebar open", async () => {
  await openCatalog("mgr-1", "catalogs");
  const wrap = await app.eval("(() => { const r = document.getElementById('catSplitView').getBoundingClientRect(); return { l: r.left, t: r.top, w: r.width, h: r.height, b: r.bottom }; })()");
  const shown = (id) => app.eval("document.getElementById('" + id + "').getClientRects().length");
  const bar = () => app.center("#catRowSplitter");
  let from = await bar();
  await app.drag(from, { x: from.x, y: wrap.b - 20 });
  await app.until(async () => (await shown("catFinishesPane")) === 0, "finishes hidden");
  assert.equal(await shown("catRowSplitter"), 0);
  assert.equal(await app.eval("document.getElementById('catPrintersPane').offsetHeight - document.getElementById('catSplitView').offsetHeight"), 0);
  await app.click("#catRestorePanes .pw-restore-chip"); // the strip above is there although the sidebar is open
  assert.equal(await shown("catFinishesPane"), 1);
  assert.equal(await app.eval("document.getElementById('subbarHost').getClientRects().length"), 0);
  from = await bar();
  await app.drag(from, { x: from.x, y: wrap.t + 20 });
  await app.until(async () => (await shown("catPrintersPane")) === 0, "printers hidden");
  await app.click('#mainNav .sb-sub-btn[data-sub="sessions"]');
  assert.equal(await shown("subbarHost"), 0);
  await app.click('#mainNav .sb-sub-btn[data-sub="catalogs"]');
  await app.click("#catRestorePanes .pw-restore-chip");
  // The header of the second pane dropped on the left puts the first one on the right.
  const head = await app.center("#catFinishesHead");
  await app.drag({ x: head.x + 150, y: head.y }, { x: wrap.l + 10, y: wrap.t + wrap.h / 2 });
  await app.until(() => app.eval("document.getElementById('catFinishesPane').getBoundingClientRect().right <= document.getElementById('catPrintersPane').getBoundingClientRect().left + 2"), "side by side");
});

test("a delete whose action changed on the server names both actions", async () => {
  await openCatalog("coord-1", "catalogs");
  await app.click('#prTbody tr[data-pr-id="4"] td:first-child');
  await app.control({ mutateCatalog: { kind: "printers", id: 4, delete_action: "archived" } });
  await app.click("#prBatchDelBtn");
  await confirmText();
  await app.click("#pwConfirmCard .btn-danger");
  assert.match(await app.until(panel, "comparison"), /X\u00f3a h\u1eb3n" sang "L\u01b0u tr\u1eef/);
});

test("revoked sessions are not offered, one past its expiry stays because this PC's clock may be wrong, and a batch revoke names the ones that failed", async () => {
  await openCatalog("mgr-1", "sessions");
  const ids = () => app.eval("Array.from(document.querySelectorAll('#catTbody tr[data-ses-id]')).map((r) => Number(r.dataset.sesId)).sort()");
  await app.until(async () => (await ids()).length, "sessions");
  assert.deepEqual(await ids(), [10, 11, 12, 13, 15]);
  await app.control({ faults: { revokeGone: [12] } });
  await app.click('#catTbody tr[data-ses-id="11"] td:nth-child(2)');
  await app.click('#catTbody tr[data-ses-id="12"] td:nth-child(2)', { ctrl: true });
  await app.click("#catBatchDelBtn");
  await confirmText();
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(async () => (await ids()).length === 4, "one revoked");
  assert.match(await notice("admin-revoke"), /Nguy\u1ec5n V\u0103n An \(RIP-WIN7-01\)/);
});

test("a late refusal of the AD tab does not lock the catalog, and a lock ends with the next good read", async () => {
  await openCatalog("mgr-1", "catalogs");
  await app.control({ faults: { roleMappingZone: 403, roleMappingDelay: 300 } });
  await app.click('#mainNav .sb-sub-btn[data-sub="ad_mapping"]');
  await app.click('#mainNav .sb-sub-btn[data-sub="catalogs"]');
  await new Promise((r) => setTimeout(r, 600));
  assert.equal(await app.eval("Boolean(document.getElementById('prNewCode'))"), true);
  assert.equal(await notice("admin-perm") + await notice("admin-zone"), "");
  await app.control({ faults: { catalogPerm: 403 } });
  await app.click("#ppNewName");
  await app.type("Blocked");
  await app.key("Enter");
  await app.until(() => notice("admin-perm"), "locked");
  await app.control({ faults: {} });
  await app.click('[data-notice="admin-perm"] button');
  await app.until(() => app.eval("Boolean(document.getElementById('prNewCode'))"), "editing again");
  assert.equal(await notice("admin-perm"), "");
});

test("a half-typed new row keeps its text, caret and focus when another user's save redraws the catalog", async () => {
  await openCatalog("coord-1", "catalogs");
  await app.click("#ppNewName");
  await app.type("Bo goc");
  await app.click("#prNewCode");
  await app.type("MUT");
  await app.click("#prNewWidth");
  await app.type("1600");
  await app.click("#prNewName");
  await app.type("Mutoh");
  await app.key("ArrowLeft");
  await app.control({ mutateCatalog: { kind: "printers", id: 1, name: "Renamed" }, event: "catalog.updated" });
  await app.until(() => app.eval("document.querySelector('[data-pr-edit=\"1:name\"]').value === 'Renamed'"), "redrawn");
  await app.type("X");
  assert.deepEqual(await app.eval("['prNewCode', 'prNewName', 'ppNewName'].map((id) => document.getElementById(id).value)"), ["MUT", "MutoXh", "Bo goc"]);
  await app.key("Enter");
  await app.until(() => app.eval("Array.from(document.querySelectorAll('#prTbody td.cell-code')).some((td) => td.textContent === 'MUT')"), "added");
  assert.equal(await app.eval("document.getElementById('prNewCode').value + document.getElementById('prNewName').value"), "");
});

// Puts the caret in an inline input with its text selected, so typing replaces it.
async function into(sel) {
  await app.click(sel);
  await app.eval("(document.querySelector(" + JSON.stringify(sel) + ").select(), true)");
}
const typed = (sel) => app.eval("(() => { const n = document.querySelector(" + JSON.stringify(sel) + "); return n === document.activeElement ? n.value : 'no focus: ' + n.value; })()");
// The page has the newer catalog in hand, and a redraw had its chance.
async function known(kind, id, name) {
  await app.until(() => app.eval("import('/js/core/store.js').then((m) => m.store.catalogs." + kind + ".find((x) => x.id === " + id + ").name === " + JSON.stringify(name) + ")"), "newer catalog read");
  await new Promise((r) => setTimeout(r, 150));
}
const tokenOf = (kind, id) => app.eval("import('/js/core/store.js').then((m) => m.store.catalogs." + kind + ".find((x) => x.id === " + id + ").read_token)");
const NAME1 = '[data-pr-edit="1:name"]';
const NAME2 = '[data-pr-edit="2:name"]';
const WIDTH1 = '[data-pr-edit="1:max_width_mm"]';

for (const c of [
  { why: "another user's save", at: WIDTH1, half: "160", rest: "0", path: "/printers/1", body: { max_width_mm: 1600 }, kind: "printers",
    meanwhile: () => app.control({ mutateCatalog: { kind: "printers", id: 1, name: "Renamed" }, event: "catalog.updated" }), seen: ["printers", 1, "Renamed"] },
  { why: "a reconnect", at: '[data-pp-edit="1"]', half: "Hal", rest: "f moon", path: "/post-processes/1", body: { name: "Half moon" }, kind: "post_processes",
    meanwhile: () => app.control({ mutateCatalog: { kind: "post-processes", id: 2, name: "Renamed" }, drop_streams: true }), seen: ["post_processes", 2, "Renamed"] }
]) {
  test("half-typed text of an existing row is neither saved nor lost by " + c.why, async () => {
    await openCatalog("coord-1", "catalogs");
    await into(c.at);
    await app.type(c.half);
    await c.meanwhile();
    await known(...c.seen);
    assert.equal(await typed(c.at), c.half);
    assert.equal((await sent("PATCH", "/catalogs/")).length, 0);
    const token = await tokenOf(c.kind, 1);
    await app.type(c.rest);
    await app.key("Enter");
    await app.until(async () => (await sent("PATCH", c.path)).length, "saved");
    await app.click("#prNewCode"); // leaving saves nothing more, and brings the postponed redraw
    await app.until(() => app.eval("Array.from(document.querySelectorAll('#catSplitView tbody input')).some((n) => n.value === 'Renamed')"), "redrawn");
    assert.deepEqual((await sent("PATCH", "/catalogs/")).map((w) => w.body), [Object.assign({ expected_token: token }, c.body)]);
    assert.equal(await panel(), "");
  });
}

test("the reply to one row's save leaves the next row's half-typed text alone", async () => {
  await openCatalog("coord-1", "catalogs");
  await app.control({ faults: { catalogDelay: 400 } });
  await into(NAME1);
  await app.type("Taimes new");
  await into(NAME2); // saves row 1
  await app.type("Mim");
  await known("printers", 1, "Taimes new");
  assert.equal(await typed(NAME2), "Mim");
  await app.type("aki new");
  await app.key("Enter");
  await known("printers", 2, "Mimaki new");
  assert.deepEqual((await sent("PATCH", "/catalogs/")).map((w) => w.body.name), ["Taimes new", "Mimaki new"]);
  assert.equal(await panel(), "");
});

test("a second edit in the same row is no conflict, but a value another user changed under the caret is", async () => {
  await openCatalog("coord-1", "catalogs");
  await into(NAME1);
  await app.type("One");
  await app.key("Enter");
  await known("printers", 1, "One");
  await app.type(" two");
  await app.key("Enter");
  await known("printers", 1, "One two");
  await into(WIDTH1);
  await app.type("1700");
  await app.key("Enter");
  await app.until(async () => (await sent("PATCH", "/printers/1")).length === 3, "third save");
  await new Promise((r) => setTimeout(r, 200));
  assert.equal(await panel(), "");
  await into(NAME1);
  await app.type("Mine");
  await app.control({ mutateCatalog: { kind: "printers", id: 1, name: "Theirs" }, event: "catalog.updated" });
  await known("printers", 1, "Theirs");
  await app.key("Enter");
  assert.match(await app.until(panel, "comparison"), /Theirs.*Mine/);
});

test("two cells of a row changed faster than the server answers are both saved", async () => {
  await openCatalog("coord-1", "catalogs");
  await app.control({ faults: { catalogDelay: 400 } });
  await into(NAME1);
  await app.type("Fast");
  await into(WIDTH1); // saves the name
  await app.type("1700");
  await app.key("Enter");
  await app.until(async () => (await sent("PATCH", "/printers/1")).length === 2, "both sent");
  await known("printers", 1, "Fast");
  await app.until(async () => (await panel()) || app.eval("import('/js/core/store.js').then((m) => m.store.catalogs.printers[0].max_width_mm === 1700)"), "width answered");
  assert.equal(await panel(), "");
});

// Another browser tab comes to the front, and the page back again.
async function away() {
  await app.page.send("Page.bringToFront"); // Chrome 109 opens the page without the focus of the window, and then leaving it is no blur
  const { targetId } = await app.page.send("Target.createTarget", { url: "about:blank" });
  try {
    await app.page.send("Target.activateTarget", { targetId });
    await app.until(() => app.eval("!document.hasFocus()"), "window left");
    await new Promise((r) => setTimeout(r, 200));
  } finally { // a tab left in front would slow every later test: the page would stay hidden
    await app.page.send("Page.bringToFront");
    await app.page.send("Target.closeTarget", { targetId });
  }
  await app.until(() => app.eval("document.hasFocus()"), "window back");
}

test("leaving the window in the middle of typing saves nothing; finishing the text and leaving the cell saves it once", async () => {
  await openCatalog("coord-1", "catalogs");
  await into(WIDTH1);
  await app.type("160");
  await away();
  assert.equal((await sent("PATCH", "/catalogs/")).length, 0);
  assert.equal(await typed(WIDTH1), "160");
  await app.type("0");
  await app.click("#prNewCode");
  await app.until(async () => (await sent("PATCH", "/catalogs/")).length, "saved");
  await into(NAME1);
  await app.type("Once");
  await app.key("Enter");
  await away(); // Enter saved it already
  await app.click("#prNewCode");
  await known("printers", 1, "Once");
  assert.deepEqual((await sent("PATCH", "/catalogs/")).map((w) => w.body.max_width_mm || w.body.name), [1600, "Once"]);
});

test("a refused save puts the stored value back, unless the user types on", async () => {
  await openCatalog("coord-1", "catalogs");
  await app.control({ faults: { catalogRefuse: true, catalogDelay: 300 } });
  const was = await app.eval("document.querySelector('" + NAME1 + "').value");
  await into(NAME1);
  await app.type("Refused");
  await app.key("Enter");
  await app.until(async () => (await typed(NAME1)) === was, "stored value back");
  await into(NAME1);
  await app.type("Refused"); // the same text again is a new try
  await app.key("Enter");
  await app.until(async () => (await sent("PATCH", "/printers/1")).length === 2, "sent again");
  await app.until(async () => (await typed(NAME1)) === was, "stored value back again");
  await app.control({ faults: { catalogRefuse: true, catalogHold: true } }); // no answer before the typing is done
  await into(NAME1);
  await app.type("Refused");
  await app.key("Enter");
  await app.type(" but typing on");
  await app.control({ faults: { catalogRefuse: true } });
  await app.until(async () => (await sent("PATCH", "/printers/1")).length === 3, "sent a third time");
  await new Promise((r) => setTimeout(r, 300));
  assert.equal(await typed(NAME1), "Refused but typing on");
});

test("signing out asks while a catalog save is on its way or AD edits are unsaved", async () => {
  const logout = async () => { await app.click("#roleBtn"); await app.eval("(Array.from(document.querySelectorAll('#sharedPopover .gh-menu-item')).pop().click(), true)"); };
  await openCatalog("coord-1", "catalogs");
  await app.control({ faults: { catalogDelay: 1500 } });
  await into(NAME1);
  await app.type("On its way");
  await logout(); // the click on the menu leaves the cell
  assert.match(await confirmText(), /ch\u01b0a l\u01b0u/);
  await app.key("Escape");
  await known("printers", 1, "On its way");
  await openAd();
  await into(adDisplay(1));
  await app.type("Mine");
  await logout();
  assert.match(await confirmText(), /ch\u01b0a l\u01b0u/);
  await app.key("Escape");
  assert.equal((await sent("POST", "/auth/logout")).length, 0);
});

test("signing out while several printers are being deleted or restored asks first", async () => {
  await openCatalog("coord-1", "catalogs");
  await app.control({ faults: { catalogDelay: 700 } });
  const batch = async (method, button, confirm) => {
    const before = (await sent(method, "/printers/")).length;
    await app.click('#prTbody tr[data-pr-id="1"] td.cell-code');
    await app.click('#prTbody tr[data-pr-id="2"] td.cell-code', { ctrl: true });
    await app.click(button);
    if (confirm) { await confirmText(); await app.click("#pwConfirmCard .btn-danger"); }
    await app.eval("(document.getElementById('roleBtn').click(), Array.from(document.querySelectorAll('#sharedPopover .gh-menu-item')).pop().click(), true)");
    assert.match(await confirmText(), /\u0111\u0103ng xu\u1ea5t/);
    await app.click("#pwConfirmCard .btn:not(.btn-danger)");
    await app.until(async () => (await sent(method, "/printers/")).length === before + 2, "both " + method);
  };
  await batch("DELETE", "#prBatchDelBtn", true);
  await app.until(() => app.eval("document.getElementById('prBatchBar').classList.contains('hidden') && document.querySelectorAll('#prTbody tr[data-pr-id=\"1\"] .badge-draft, #prTbody tr[data-pr-id=\"2\"] .badge-draft').length === 2"), "both stored away, the batch over");
  await batch("PATCH", "#prBatchRestoreBtn", false);
  assert.equal((await sent("POST", "/auth/logout")).length, 0);
});

test("Escape in a cell of a printer or a finish puts the value back and sends nothing", async () => {
  await openCatalog("coord-1", "catalogs");
  await app.eval("(window.__esc = 0, document.addEventListener('keydown', (e) => { if (e.key === 'Escape') window.__esc++; }), true)");
  for (const at of [NAME1, WIDTH1, "[data-pp-edit]"]) {
    const was = await app.eval("document.querySelector('" + at + "').value");
    await into(at);
    await app.type("999");
    await app.key("Escape");
    assert.equal(await typed(at), was);
    await app.click("#prNewCode");
  }
  await new Promise((r) => setTimeout(r, 300));
  assert.equal((await sent("PATCH", "/catalogs/")).length, 0);
  assert.equal(await app.eval("window.__esc"), 0);
});

test("signing out asks about a half-typed new printer or finish", async () => {
  await openCatalog("coord-1", "catalogs");
  for (const id of ["prNewCode", "prNewWidth", "ppNewName"]) {
    await app.click("#" + id);
    await app.type("12");
    await app.eval("(document.getElementById('roleBtn').click(), Array.from(document.querySelectorAll('#sharedPopover .gh-menu-item')).pop().click(), true)");
    assert.match(await confirmText(), /\u0111\u0103ng xu\u1ea5t/);
    await app.click("#pwConfirmCard .btn:not(.btn-danger)");
    await app.eval("(document.getElementById('" + id + "').value = '', true)");
  }
  assert.equal((await sent("POST", "/auth/logout")).length, 0);
});

test("a printer width outside 100 to 100000 mm is refused with the reason at the field, new or edited", async () => {
  await openCatalog("coord-1", "catalogs");
  const why = (at) => app.eval("(() => { const n = document.querySelector('" + at + "'); const m = document.getElementById(n.getAttribute('aria-describedby') || '-'); return m && m.getClientRects().length && m.scrollWidth <= m.clientWidth ? n.getAttribute('aria-invalid') + ' ' + m.textContent : ''; })()");
  await app.click("#prNewCode");
  await app.type("MUTOH");
  await app.click("#prNewName");
  await app.type("Mutoh VJ");
  for (const w of ["", "50", "100001"]) {
    await app.eval("(document.getElementById('prNewWidth').value = '', true)");
    await app.click("#prNewWidth");
    if (w) await app.type(w);
    assert.equal(await why("#prNewWidth"), ""); // typing takes the message away
    await app.key("Enter");
    assert.match(await why("#prNewWidth"), /^true .*100 .*100000 mm/, "width " + w);
  }
  assert.equal((await sent("POST", "/printers")).length, 0);
  const was = await app.eval("document.querySelector('" + WIDTH1 + "').value");
  for (const w of ["50", "100001"]) {
    await into(WIDTH1);
    await app.type(w);
    await app.click("#prNewName"); // leaving the cell
    await app.until(() => why(WIDTH1), "reason at the cell");
    assert.equal(await app.eval("document.querySelector('" + WIDTH1 + "').value"), was);
  }
  assert.equal((await sent("PATCH", "/printers/")).length, 0);
  assert.deepEqual(await lowText("#prTableWrap"), []);
});

test("revoking all sessions says that this one ends too, and lands on the sign-in page", async () => {
  await openCatalog("mgr-1", "sessions");
  await app.click("#sesRevokeAllBtn");
  assert.match(await confirmText(), /phi\u00ean c\u1ee7a b\u1ea1n/);
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(() => app.eval("document.readyState === 'complete' && Boolean(document.getElementById('loginForm')) && !document.getElementById('mainNav')"), "sign-in page");
});

test("a postponed redraw does not eat the click that ends the typing", async () => {
  await openCatalog("coord-1", "catalogs");
  await app.click(NAME1);
  await app.control({ mutateCatalog: { kind: "printers", id: 2, name: "Renamed" }, event: "catalog.updated" });
  await known("printers", 2, "Renamed");
  await app.click('#prTbody tr[data-pr-id="3"] td.cell-code');
  await app.until(() => app.eval("document.querySelector('" + NAME2 + "').value === 'Renamed' && document.querySelector('tr[data-pr-id=\"3\"]').classList.contains('selected')"), "row picked and redrawn");
});

test("losing the right to edit redraws at once and does not save the half-typed text", async () => {
  await openCatalog("coord-1", "catalogs");
  await app.control({ faults: { catalogPerm: 403, catalogDelay: 400 } });
  await into(NAME1);
  await app.type("One");
  await into(NAME2); // refused
  await app.type("Half");
  await app.until(() => notice("admin-perm"), "locked");
  await app.until(() => app.eval("!document.querySelector('" + NAME2 + "')"), "read-only");
  await app.control({ faults: {} }); // a save sent by the redraw would now go through
  await new Promise((r) => setTimeout(r, 500));
  assert.equal(await app.eval("fetch('/local/api/catalogs', { headers: { 'X-PrintWork-Local-Token': 'qa-csrf' } }).then((r) => r.json()).then((d) => d.printers.some((p) => p.name === 'Half'))"), false);
});

const adDisplay = (n) => '#catTbody tr[data-ad-key]:nth-child(' + n + ') input[data-ad-edit$=":display"]';
const adRows = () => app.until(() => app.eval("Boolean(document.querySelector('#catTbody tr[data-ad-key]'))"), "AD rows");
async function openAd() {
  await openCatalog("mgr-1", "catalogs");
  await app.control({ mutateRoleMapping: { entries: ["manager", "coordinator", "operator"].map((role, i) => ({ sid: "S-1-5-21-1111111111-2222222222-3333333333-110" + (5 + i), kind: "group", role, display_name_snapshot: "Group " + i })) } });
  await app.click('#mainNav .sb-sub-btn[data-sub="ad_mapping"]');
  await adRows();
}
// Another manager relabels the last entry, then the link drops and comes back.
async function adChangedMeanwhile() {
  const entries = await app.eval("fetch('/local/api/admin/role-mapping', { headers: { 'X-PrintWork-Local-Token': 'qa-csrf' } }).then((r) => r.json()).then((d) => d.entries)");
  entries[entries.length - 1].display_name_snapshot = "Theirs";
  await app.control({ mutateRoleMapping: { entries }, drop_streams: true });
  return entries.length;
}
const readAgain = () => app.until(() => app.eval("performance.getEntriesByType('resource').filter((r) => r.name.includes('/admin/role-mapping')).length >= 3"), "mapping read again").then(() => new Promise((r) => setTimeout(r, 200)));

const saveAd = async () => { await app.click("#adSaveBtn"); return confirmText(); };
const pickRole = async (row, role) => {
  await app.click("#catTbody tr[data-ad-key]:nth-child(" + row + ') [data-ad-pick$=":role"]');
  await app.click('#sharedPopover [data-pick="' + role + '"]');
};

test("a server that signs out only the people a save changes: the question says so, the answer counts them and the saver stays", async () => {
  await openAd();
  await pickRole(2, "operator");
  assert.match(await app.eval("document.getElementById('adMappingSaveBar').textContent"), /Ch\u1ec9 ng\u01b0\u1eddi b\u1ecb \u0111\u1ed5i quy\u1ec1n/);
  const asked = await saveAd();
  assert.match(asked, /Ch\u1ec9 ng\u01b0\u1eddi b\u1ecb \u0111\u1ed5i quy\u1ec1n ph\u1ea3i \u0111\u0103ng nh\u1eadp l\u1ea1i, k\u1ec3 c\u1ea3 \u1edf x\u01b0\u1edfng, n\u00ean l\u01b0u ngo\u00e0i ca in\./);
  assert.doesNotMatch(asked, /\d/); // no count of sessions that all stay
  assert.match(asked, /nh\u00f3m trong AD gi\u1eef quy\u1ec1n c\u0169.*Thu h\u1ed3i phi\u00ean/); // the server knows the groups of the sign-in only
  await app.click("#pwConfirmCard .btn-danger");
  assert.match(await app.until(async () => /\d/.test(await toast()) && toast(), "said"), /: 1\.$/); // one open session of a coordinator
  assert.doesNotMatch(await toast(), /t\u00ean hi\u1ec3n th\u1ecb/);

  // A new entry changes nobody who is signed in.
  await app.click("#adNewSid");
  await app.type("S-1-5-21-1111111111-2222222222-3333333333-1999");
  await app.key("Enter");
  await saveAd();
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(async () => /: 0\.$/.test(await toast()), "zero said");
  await new Promise((r) => setTimeout(r, 200)); // the sign-out of an older server would have arrived
  assert.equal(await app.eval("Boolean(document.querySelector('#catTbody tr[data-ad-key]'))"), true);

  // Names only: the words of before.
  await into(adDisplay(1));
  await app.type("Mine");
  await app.key("Enter");
  assert.match(await saveAd(), /t\u00ean hi\u1ec3n th\u1ecb/);
  await app.click("#pwConfirmCard .btn-primary");
  await app.until(async () => /t\u00ean hi\u1ec3n th\u1ecb/.test(await toast()), "labels said");
});

test("an older server still warns about every session and signs the saver out", async () => {
  await openCatalog("mgr-1", "catalogs");
  await app.control({ faults: { roleMappingRevokesAll: true } });
  await app.click('#mainNav .sb-sub-btn[data-sub="ad_mapping"]');
  await adRows();
  await app.click("#adNewSid");
  await app.type("S-1-5-21-1111111111-2222222222-3333333333-1999");
  await app.key("Enter");
  assert.match(await app.eval("document.getElementById('adMappingSaveBar').textContent"), /c\u00e1c phi\u00ean \u0111ang m\u1edf/);
  assert.match(await saveAd(), /X\u01b0\u1edfng: 2/);
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(() => app.eval("!document.querySelector('#catTbody tr[data-ad-key]')"), "signed out");
  assert.doesNotMatch(await toast(), /\u00e1nh x\u1ea1 AD/);
});

test("a half-typed AD label survives a reconnect, and saving it over another manager's change asks first", async () => {
  await openAd();
  await into(adDisplay(1));
  await app.type("Mi");
  await adChangedMeanwhile();
  await readAgain();
  assert.equal(await typed(adDisplay(1)), "Mi");
  await app.type("ne");
  await app.key("Enter");
  await app.click("#adSaveBtn");
  await confirmText();
  await app.click("#pwConfirmCard .confirm-btns .btn:last-child");
  const compared = await app.until(panel, "comparison");
  assert.match(compared, /Mine/);
  assert.match(compared, /Theirs/);
});

test("an AD label left as it was takes the mapping read meanwhile, and a role picked meanwhile is kept", async () => {
  await openAd();
  await app.click(adDisplay(1));
  const last = await adChangedMeanwhile();
  await readAgain();
  await app.click("#adNewSid");
  await app.until(() => app.eval("document.querySelector('" + adDisplay(last) + "').value === 'Theirs'"), "newer mapping shown");
  assert.equal(await app.eval("document.getElementById('adMappingSaveBar').classList.contains('hidden')"), true);
  const role = '#catTbody tr[data-ad-key]:nth-child(' + last + ') [data-ad-pick$=":role"]';
  const before = await app.eval("document.querySelector('" + role + "').textContent");
  await app.click(role);
  await app.eval("import('/js/core/store.js').then((m) => { m.store.emit('reconnected'); return true; })");
  await new Promise((r) => setTimeout(r, 300));
  const pick = before.includes("\u0110i\u1ec1u ph\u1ed1i") ? "operator" : "coordinator";
  await app.eval("(document.querySelector('#sharedPopover [data-pick=\"" + pick + "\"]').click(), true)");
  await app.until(async () => (await app.eval("document.querySelector('" + role + "').textContent")) !== before, "picked role shown");
});

test("a field picked before the popover of materials has settled keeps the focus", async () => {
  await openCatalog("coord-1", "catalogs");
  await app.eval("(document.querySelector('#prTbody [data-pr-compat=\"1\"]').click(), document.getElementById('pcNewMatName').focus(), true)");
  await new Promise((r) => setTimeout(r, 100));
  assert.equal(await app.eval("document.activeElement.id"), "pcNewMatName");
});

test("a new material half typed in the popover survives the reply to a rename", async () => {
  await openCompat();
  await app.control({ faults: { catalogDelay: 400 } });
  await app.click('[data-pc-edit="1"]');
  await app.type("Renamed film");
  await app.key("Enter");
  await app.click("#pcNewMatName");
  await app.type("Canv");
  await app.until(() => app.eval("Array.from(document.querySelectorAll('#pcList .pw-compat-name')).some((n) => n.textContent === 'Renamed film')"), "renamed");
  assert.equal(await typed("#pcNewMatName"), "Canv");
});

test("no row can be added before the AD mapping has arrived", async () => {
  await openCatalog("mgr-1", "catalogs");
  await app.control({ faults: { roleMappingDelay: 600 } });
  await app.click('#mainNav .sb-sub-btn[data-sub="ad_mapping"]');
  assert.equal(await app.eval("Boolean(document.getElementById('adNewSid'))"), false);
  await app.until(() => app.eval("Boolean(document.getElementById('adNewSid'))"), "the mapping and its new row");
  assert.ok(await app.eval("document.querySelectorAll('#catTbody tr[data-ad-key]').length") > 0);
});

test("saving the AD mapping from a login older than 15 minutes keeps the draft and sends nothing", async () => {
  await openCatalog("mgr-1", "ad_mapping");
  await app.click("#adNewSid");
  await app.type("S-1-5-21-1111111111-2222222222-3333333333-1999");
  await app.key("Enter");
  await app.control({ sessionAgeMin: 16 });
  await app.click("#adSaveBtn");
  assert.match(await app.until(() => notice("admin-session-age"), "age notice"), /15 ph\u00fat/);
  assert.equal((await sent("PUT", "/role-mapping")).length, 0);
  assert.equal(await app.eval("document.getElementById('pwConfirmModal').classList.contains('hidden') && !document.getElementById('adMappingSaveBar').classList.contains('hidden')"), true);
});

test("rows a column filter hides leave the selection, and deleting several names the ones that go for good", async () => {
  await openCatalog("coord-1", "catalogs");
  await app.click('#prTbody tr[data-pr-id="1"] td:first-child');
  await app.click('#prTbody tr[data-pr-id="4"] td:first-child', { ctrl: true });
  await app.click("#prBatchDelBtn");
  const msg = await confirmText();
  const names = await app.eval("[1, 4].map((id) => document.querySelector('[data-pr-edit=\"' + id + ':name\"]').value)");
  assert.ok(msg.includes(names[1]) && !msg.includes(names[0]), msg);
  await app.click("#pwConfirmCard .btn:not(.btn-danger)");
  await app.click('#prThead [data-cf-col="p_code"]');
  await app.click('#sharedPopover [data-cf="expr"]');
  await app.type("HPLATEX");
  await app.key("Enter");
  await app.until(() => app.eval("document.querySelectorAll('#prTbody tr[data-pr-id]').length === 1"), "filtered");
  assert.match(await app.eval("document.getElementById('prBatchCount').textContent"), /1$/);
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

// ---------- Small tables: selection and saved columns ----------
const picked = (tbody) => app.eval("Array.from(document.querySelectorAll('#" + tbody + " tr.selected')).map((tr) => Number(tr.dataset.prId || tr.dataset.ppId || tr.dataset.sesId))");
// The status cell of a printer row: a place to press that is no input and no button.
const cell = (id) => app.center('#prTbody tr[data-pr-id="' + id + '"] .badge');

test("rows of a small table are picked as in the mockup: one, a range, all, by dragging, and none", async () => {
  await openCatalog("coord-1", "catalogs");
  await app.clickAt(await cell(2));
  await app.clickAt(await cell(2));
  assert.deepEqual(await picked("prTbody"), [2]); // a second click keeps the row
  await app.clickAt(await cell(4), { shift: true });
  assert.deepEqual(await picked("prTbody"), [2, 3, 4]);
  await app.clickAt(await cell(3), { ctrl: true });
  assert.deepEqual(await picked("prTbody"), [2, 4]);
  await app.clickAt(await cell(1));
  assert.deepEqual(await picked("prTbody"), [1]);

  await app.key("a", { ctrl: true });
  assert.deepEqual(await picked("prTbody"), [1, 2, 3, 4]);
  assert.equal(await app.eval("document.getElementById('prBatchCount').textContent"), await app.eval("import('/js/core/store.js').then((s) => s.t('Batch_SelectedCountFormat', 4))"));
  await app.key("Escape");
  assert.deepEqual(await picked("prTbody"), []);
  assert.equal(await app.eval("document.getElementById('prBatchBar').classList.contains('hidden')"), true);

  await app.clickAt(await app.center('#ppTbody tr[data-pp-id="1"] .badge')); // Ctrl+A belongs to the table that has the focus
  await app.key("a", { ctrl: true });
  assert.deepEqual(await picked("prTbody"), []);
  assert.ok((await picked("ppTbody")).length > 1);
  const empty = await app.eval("(() => { const r = document.getElementById('ppTableWrap').getBoundingClientRect(); return { x: r.right - 40, y: r.bottom - 12 }; })()");
  await app.clickAt(empty);
  assert.deepEqual(await picked("ppTbody"), []);

  const from = await cell(1);
  const to = await cell(3);
  await app.drag(from, { x: to.x + 60, y: to.y });
  assert.deepEqual(await picked("prTbody"), [1, 2, 3]);
  assert.equal(await app.eval("getComputedStyle(document.getElementById('marqueeBox')).display"), "none");
  assert.deepEqual(app.errors, []);
});

test("Escape and Ctrl+A leave the rows alone while something is typed or a popover is open", async () => {
  await openCatalog("coord-1", "catalogs");
  await app.clickAt(await cell(2));
  await app.click("#ppNewName");
  await app.key("a", { ctrl: true });
  await app.key("Escape");
  assert.deepEqual(await picked("prTbody"), [2]);
  await app.click('#prTbody [data-pr-compat="1"]');
  await app.eval("(document.activeElement.blur(), true)");
  await app.key("Escape"); // closes the popover only
  assert.equal(await app.eval("document.getElementById('sharedPopover').classList.contains('open')"), false);
  assert.deepEqual(await picked("prTbody"), [2]);
});

test("order and widths of the small tables are kept per table and go back with the layout reset", async () => {
  await openCatalog("mgr-1", "sessions");
  await app.until(() => app.eval("document.querySelectorAll('#catTbody tr[data-ses-id]').length > 0"), "sessions");
  const heads = () => app.eval("Array.from(document.querySelectorAll('#catThead th[data-col-key]')).map((n) => [n.dataset.colKey, Math.round(n.getBoundingClientRect().width)])");
  const was = await heads();
  const grip = await app.eval("(() => { const r = document.querySelector('#catThead th[data-col-key=\"s2\"]').getBoundingClientRect(); return { x: r.right - 1, y: r.top + 20 }; })()");
  await app.drag(grip, { x: grip.x + 70, y: grip.y });
  const stored = (test) => app.eval("import('/js/core/store.js').then((m) => m.call('GET', m.API.uiLayout)).then((r) => ((r.data.tables.sessions || {}).columns || [])" + test + ")");
  await app.until(() => stored(".some((c) => c.key === 's2' && c.width === " + (was.find((c) => c[0] === "s2")[1] + 70) + ")"), "width stored"); // or its late save would carry the order too
  const label = await app.center('#catThead th[data-col-key="s1"] .th-label');
  await app.drag(await app.center('#catThead th[data-col-key="s3"] .th-label'), { x: label.x - 30, y: label.y });
  const now = await heads();
  assert.deepEqual(now.map((c) => c[0]), ["s0", "s3", "s1", "s2", "s4", "s5"]);
  assert.equal(now.find((c) => c[0] === "s2")[1], was.find((c) => c[0] === "s2")[1] + 70);
  await app.until(() => stored(".map((c) => c.key).join().startsWith('s0,s3')"), "order stored");

  await openCatalog("mgr-1", "sessions", { keepLayout: 1 });
  await app.until(() => app.eval("document.querySelectorAll('#catTbody tr[data-ses-id]').length > 0"), "sessions");
  assert.deepEqual(await heads(), now);
  await app.click('#mainNav .sb-sub-btn[data-tab="catalog"][data-sub="ad_mapping"]'); // the same table element, another table
  await app.until(() => app.eval("document.querySelectorAll('#catTbody tr[data-ad-key]').length > 0"), "mapping");
  assert.deepEqual((await heads()).map((c) => c[0]), ["a0", "a1", "a2", "a3"]);

  await app.click('#mainNav .sb-sub-btn[data-tab="catalog"][data-sub="sessions"]');
  await app.click("#roleBtn");
  await app.eval("(document.querySelectorAll('#sharedPopover .gh-menu-item')[1].click(), true)");
  await app.until(async () => (await heads()).map((c) => c[0]).join() === "s0,s1,s2,s3,s4,s5", "default order");
  assert.deepEqual(await heads(), was);
});

test("a printer with many materials keeps the funnel of that column on screen", async () => {
  await openCatalog("coord-1", "catalogs");
  await app.control({ mutateCatalog: { kind: "printer_materials", id: 1, material_ids: [1, 2, 3, 4, 5, 6, 7, 8, 9, 10] } });
  await openCatalog("coord-1", "catalogs");
  await app.until(() => app.eval("document.querySelectorAll('#prTbody tr[data-pr-id=\"1\"] .finish-chip').length > 3"), "chips");
  const box = await app.eval("(() => { const f = document.querySelector('#prThead [data-cf-col=\"p_mats\"]').getBoundingClientRect(); return [f.right, document.getElementById('prTableWrap').getBoundingClientRect().right, document.querySelector('#prTbody tr[data-pr-id=\"1\"] .cell-chips-main').dataset.tip.split(', ').length]; })()");
  assert.ok(box[0] <= box[1], box.join());
  assert.ok(box[2] > 3);
});

test("a double click writes once: retiring and renaming a material, restoring, a new printer, a new finish, the matrix", async () => {
  await openCompat();
  await app.control({ faults: { catalogDelay: 150 } });
  await app.dblclick('#pcList [data-pc-toggle]');
  await app.until(() => app.eval("document.getElementById('toastMsg').textContent.length > 0"), "retired");
  await new Promise((r) => setTimeout(r, 400)); // a second write would have been answered
  assert.equal((await sent("PATCH", "/materials/")).length, 1);
  assert.equal(await panel(), "");

  await app.click("[data-pc-edit]");
  await app.eval("(document.getElementById('pcRenameInp').value = 'Decal X', true)");
  await app.eval("(document.getElementById('pcRenameSave').click(), document.getElementById('pcRenameSave').click(), true)");
  await app.until(() => app.eval("document.getElementById('pcList').textContent.includes('Decal X')"), "renamed");
  await new Promise((r) => setTimeout(r, 400));
  assert.equal((await sent("PATCH", "/materials/")).length, 2);
  await app.click("#pcList [data-pc-chk]");
  await app.eval("(document.getElementById('pcSaveBtn').click(), document.getElementById('pcSaveBtn').click(), true)");
  await app.until(() => app.eval("!document.getElementById('sharedPopover').classList.contains('open')"), "matrix saved");
  await new Promise((r) => setTimeout(r, 200));
  assert.equal((await sent("PUT", "/materials")).length, 1);
  assert.equal(await panel(), "");

  const twice = (id) => app.eval("['a', 'b'].forEach(() => document.getElementById('" + id + "').dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true })))");
  await app.eval("(document.getElementById('prNewCode').value = 'TWICE', document.getElementById('prNewName').value = 'Twice', document.getElementById('prNewWidth').value = '1600', true)");
  await twice("prNewWidth");
  await app.eval("(document.getElementById('ppNewName').value = 'Twice', true)");
  await twice("ppNewName");
  await app.until(async () => (await sent("POST", "/catalogs/")).length >= 2, "both added");
  await new Promise((r) => setTimeout(r, 400));
  assert.equal((await sent("POST", "/catalogs/printers")).length, 1);
  assert.equal((await sent("POST", "/catalogs/post-processes")).length, 1);

  // A retired printer is restored with one request.
  await app.control({ mutateCatalog: { kind: "printers", id: 2, active: false }, event: "catalog.updated" });
  await app.click('#prTbody tr[data-pr-id="2"] td:first-child');
  await app.until(() => app.eval("document.getElementById('prBatchRestoreBtn').getClientRects().length > 0"), "retired by another user, picked");
  await app.eval("(document.getElementById('prBatchRestoreBtn').click(), document.getElementById('prBatchRestoreBtn').click(), true)");
  await app.until(async () => (await sent("PATCH", "/printers/2")).length > 0, "restored");
  await new Promise((r) => setTimeout(r, 400));
  assert.equal((await sent("PATCH", "/printers/2")).length, 1);
  assert.equal(await panel(), "");
});

test("the second half of a double click does not retire the material that moved up", async () => {
  await openCompat(); // the answer comes between the two clicks
  const names = () => app.eval("Array.from(document.querySelectorAll('#pcList [data-pc-toggle]')).map((n) => n.dataset.pcToggle)");
  const was = await names();
  const at = await app.center('#pcList [data-pc-toggle]');
  await app.clickAt(at, null, 1);
  await app.until(async () => (await names()).length === was.length - 1, "retired and gone from the list");
  await app.clickAt(at, null, 2);
  await new Promise((r) => setTimeout(r, 200));
  assert.deepEqual(await names(), was.slice(1));
});

test("a double click on Save of the AD mapping asks once, and Save works again after each way out", async () => {
  await openCatalog("mgr-1", "ad_mapping");
  await app.click("#adNewSid");
  await app.type("S-1-5-21-1111111111-2222222222-3333333333-1999");
  await app.key("Enter");
  await app.eval("(document.getElementById('adSaveBtn').click(), document.getElementById('adSaveBtn').click(), true)");
  await confirmText();
  await app.click("#pwConfirmCard .btn:not(.btn-danger)");
  await new Promise((r) => setTimeout(r, 200)); // the second question would open now
  assert.equal(await app.eval("document.getElementById('pwConfirmModal').classList.contains('hidden')"), true);
  await app.control({ faults: { roleMappingDrift: true } });
  await app.click("#adSaveBtn");
  await confirmText();
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(async () => (await sent("PUT", "/role-mapping")).length === 1, "sent after the cancelled one");
});

test("one row of each small table takes Tab, arrows go to the others, Space and Enter pick", async () => {
  await openCatalog("mgr-1", "catalogs");
  const stops = (body) => app.eval("Array.from(document.querySelectorAll('#" + body + " tr:not(.new-record-row)')).map((n) => n.tabIndex)");
  const focused = () => app.eval("document.activeElement.tagName + ' ' + (document.activeElement.sectionRowIndex)");
  for (const [body, sub] of [["prTbody"], ["ppTbody"], ["catTbody", "sessions"], ["catTbody", "ad_mapping"]]) {
    if (sub) await app.click('#mainNav .sb-sub-btn[data-sub="' + sub + '"]');
    const attr = sub === "sessions" ? "[data-ses-id]" : sub ? "[data-ad-key]" : "";
    await app.until(() => app.eval("document.querySelectorAll('#" + body + " tr" + attr + "').length > 0"), body);
    const all = await stops(body);
    assert.deepEqual(all, all.map((x, i) => (i ? -1 : 0)), body + " " + sub);
    await app.eval("(document.querySelector('#" + body + " tr').focus(), true)");
    await app.key("End");
    assert.equal(await focused(), "TR " + (all.length - 1));
    assert.deepEqual(await stops(body), all.map((x, i) => (i === all.length - 1 ? 0 : -1)));
    await app.key("Home");
    assert.equal(await focused(), "TR 0");
    if (all.length > 1) { await app.key("ArrowDown"); assert.equal(await focused(), "TR 1"); await app.key("ArrowUp"); }
    await app.key(" ");
    assert.equal(await app.eval("document.querySelectorAll('#" + body + " tr[aria-selected=\"true\"]').length"), 1);
    await app.key(" ");
    assert.equal(await app.eval("document.querySelectorAll('#" + body + " tr[aria-selected=\"true\"]').length"), 0);
    await app.key("Enter");
    assert.equal(await app.eval("document.querySelectorAll('#" + body + " tr[aria-selected=\"true\"]').length"), 1);
  }
});

test("a batch that stops half way says what was done and why it stopped", async () => {
  await openCatalog("coord-1", "catalogs");
  await app.click('#ppTbody tr:nth-child(1) td:last-child');
  await app.click('#ppTbody tr:nth-child(2) td:last-child', { ctrl: true });
  await app.control({ faults: { catalogDeleteFailsFrom: 2 } });
  await app.click("#ppBatchDelBtn");
  await confirmText();
  await app.click("#pwConfirmCard .btn-danger");
  await app.until(async () => (await sent("DELETE", "/post-processes")).length === 2, "both sent");
  const said = await app.until(async () => { const x = await app.eval("document.getElementById('toastMsg').textContent"); return x.includes("1 m\u1ee5c") && x; }, "result");
  assert.ok(said.length > "\u0110\u00e3 x\u1eed l\u00fd 1 m\u1ee5c danh m\u1ee5c. ".length, said);
});
