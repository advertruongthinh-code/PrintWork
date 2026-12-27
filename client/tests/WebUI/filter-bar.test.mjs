// The one filter bar (views/filter-bar.js) behaves the same over its three tables: Orders, Reports, an open archive.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

const tab = (name) => app.click('#mainNav .sb-sub-btn[data-tab="' + name + '"]');
const openArchive = async (id) => {
  await app.dblclick('#archListTbody tr[data-archive-id="' + id + '"]');
  await app.until(() => app.eval("Boolean(document.querySelector('#archTbody tr[data-row-idx]'))"), id);
};
// As a manager, who alone also has the network zone column.
const VIEWS = [
  { name: "orders", id: "orders", wrap: "ordersTableWrap", printer: "Taimes T5", open: () => app.open({ rows: 60, actor: "mgr-1" }) },
  { name: "reports", id: "repItems", wrap: "repItemsTableWrap", printer: "UV Cu\u1ed9n", open: async () => {
    await app.open({ rows: 40, actor: "mgr-1" });
    await tab("reports");
    await app.until(() => app.eval("Boolean(document.querySelector('#repItemsTbody tr[data-row-idx]'))"), "report rows");
  } },
  { name: "archives", id: "archDetail", wrap: "archTableWrap", printer: "UV Cu\u1ed9n", open: async () => {
    await app.open({ rows: 20, actor: "mgr-1" });
    await tab("archives");
    await openArchive("arc-a");
  } }
];
const attr = (id, name) => app.eval("document.getElementById(" + JSON.stringify(id) + ").getAttribute(" + JSON.stringify(name) + ")");
const active = () => app.eval("document.activeElement.id");
const count = (v) => app.eval("document.getElementById('" + v.id + "FilterBox').dataset.resultCount");
const value = (v) => app.eval("document.getElementById('" + v.id + "Search').value");
const refused = (v) => app.eval("Boolean(document.querySelector('[data-notice=\"" + v.name + "-filter\"]'))");
const type = async (v, text) => { await app.click("#" + v.id + "Search"); await app.type(text); };

for (const v of VIEWS) {
  test(v.name + ": Esc in the field gives the keyboard to the current cell, with no frame around the table", async () => {
    await v.open();
    await type(v, "khach");
    await app.key("Escape");
    const look = () => app.eval("(() => { const w = document.activeElement; const c = w.querySelector('.cell-cursor'); const s = (n) => getComputedStyle(n).boxShadow; const r = c && c.getBoundingClientRect(); const b = w.getBoundingClientRect(); return [w.id, s(w), w.parentNode.classList.contains('kbd-focus'), Boolean(c) && s(c) !== 'none' && r.top >= b.top && r.bottom <= b.bottom && r.left >= b.left - 1]; })()");
    assert.deepEqual(await look(), [v.wrap, "none", false, true]);
    // No row to stand on: only then the frame says where the keyboard is.
    await type(v, "khach_hang:zzz");
    await app.key("Enter");
    await app.type("x");
    await app.key("Escape");
    const [id, shadow, framed] = await look();
    assert.deepEqual([await count(v), id, shadow !== "none" || framed], ["0", v.wrap, true]);
    await app.click("#" + v.id + "SearchClear");
  });
  test(v.name + ": suggestions are a combobox run from the keyboard, a picked name filters whole", async () => {
    await v.open();
    const all = await count(v);
    await type(v, "may_in:" + v.printer.slice(0, 2));
    assert.deepEqual([await attr(v.id + "Search", "role"), await attr(v.id + "Search", "aria-expanded"), await attr("sharedPopover", "role")], ["combobox", "true", "listbox"]);
    await app.key("ArrowDown");
    assert.deepEqual(await app.eval("(() => { const n = document.getElementById(document.getElementById('" + v.id + "Search').getAttribute('aria-activedescendant')); return [n.classList.contains('is-focus'), n.getAttribute('aria-selected')]; })()"), [true, "true"]);
    await app.key("Enter");
    assert.equal(await value(v), 'may_in:="' + v.printer + '" ');
    await app.key("Enter");
    assert.ok(Number(await count(v)) > 0 && Number(await count(v)) < Number(all));
    // The chip opens its editor and Esc gives the focus back to the bar.
    await app.click("#" + v.id + "FilterChips .gh-fchip-col");
    await app.until(() => app.eval("document.getElementById('sharedPopover').getAttribute('role') === 'dialog'"), "editor");
    await app.key("Escape");
    assert.equal(await active(), v.id + "Search");
    await app.click("#" + v.id + "SearchClear");
    assert.equal(await count(v), all);
  });

  test(v.name + ": Tab takes the suggestion for the word being typed, then moves on", async () => {
    await v.open();
    await type(v, "may");
    await app.key("Tab");
    assert.deepEqual([await value(v), await active()], ["may_in:", v.id + "Search"]);
    await app.eval("(document.getElementById('" + v.id + "Search').value = '', true)");
    await app.key("Backspace"); // nothing typed: the list shows everything and Tab leaves the field
    await app.key("Home");
    assert.equal(await attr(v.id + "Search", "aria-expanded"), "true");
    await app.key("Tab");
    assert.deepEqual([await attr(v.id + "Search", "aria-expanded"), await app.eval("document.getElementById('sharedPopover').classList.contains('open')")], ["false", false]);
    assert.notEqual(await active(), v.id + "Search");
  });

  test(v.name + ": Tab completes a value, it never swaps a typed condition for another one", async () => {
    await v.open();
    const tabbed = async (text) => {
      await app.eval("(document.getElementById('" + v.id + "Search').value = '', true)");
      await type(v, text);
      await app.key("Tab");
      return value(v);
    };
    for (const text of ["dien_tich:>5", "dien_tich:5", "dien_tich:1..5", "-dien_tich:>5", "khach_hang:li", "khong_co:2", "vat_lieu:zzz"]) assert.equal(await tabbed(text), text);
    assert.equal(await tabbed("may_in:" + v.printer.slice(0, 2)), 'may_in:="' + v.printer + '" ');
    assert.equal(await tabbed("dien_tich:>="), "dien_tich:>=15 ");
  });

  test(v.name + ": a refused query names the error and stays not applied until it is fixed or dropped", async () => {
    await v.open();
    await type(v, 'may_in:"' + v.printer + '"');
    await app.key("Enter");
    const before2 = await count(v);
    assert.ok(Number(before2) > 0);
    const bad = async () => { await type(v, "dien_tich:abc"); await app.key("Enter"); };
    await bad();
    assert.equal(await app.eval("document.getElementById('" + v.id + "FilterBox').dataset.errorCode"), "invalid_number");
    assert.equal(await attr(v.id + "FilterError", "role"), "alert");
    assert.deepEqual([await refused(v), await count(v)], [true, before2]);
    assert.equal(await app.eval("document.getElementById('sharedPopover').getBoundingClientRect().top >= document.getElementById('" + v.id + "FilterBox').getBoundingClientRect().bottom"), true); // the query stays readable
    await app.type("d");
    assert.equal(await refused(v), true); // typing on is not a fix yet
    await app.key("Escape");
    assert.deepEqual([await refused(v), await value(v), await active()], [false, "", v.wrap]);
    await bad();
    await app.key("a", { ctrl: true });
    await app.type("dien_tich:>0");
    await app.key("Enter");
    assert.deepEqual([await refused(v), await value(v)], [false, ""]);
  });
}

test("reports: live export stays locked while a query is not applied, also while typing on", async () => {
  await VIEWS[1].open();
  const live = async () => {
    await app.click("#repExportBtn");
    const on = await app.eval("Array.from(document.querySelectorAll('#sharedPopover .pop-item')).slice(0, 2).map((n) => !n.disabled)");
    await app.key("Escape");
    return on;
  };
  assert.deepEqual(await live(), [true, true]);
  await type(VIEWS[1], "dien_tich:abc");
  await app.key("Enter");
  await app.type("d");
  assert.deepEqual(await live(), [false, false]);
});

test("a menu shut before it took the focus does not take it from the filter field afterwards", async () => {
  await VIEWS[1].open();
  // In one task, so the focus timer of the menu is always still waiting when the field opens its suggestions.
  const now = await app.eval("(() => { const b = document.getElementById('repExportBtn'); b.click(); b.click(); document.getElementById('repItemsSearch').focus(); return new Promise((r) => setTimeout(() => r([document.activeElement.id, document.getElementById('repItemsSearch').getAttribute('aria-expanded')]), 0)); })()");
  assert.deepEqual(now, ["repItemsSearch", "true"]);
});

test("archives: a refused query belongs to its package, the list and the other package do not show it", async () => {
  const v = VIEWS[2];
  await v.open();
  await type(v, "dien_tich:abc");
  await app.key("Enter");
  assert.equal(await refused(v), true);
  await app.click('#archTabsBar [data-arch-tab="list"]');
  assert.equal(await refused(v), false);
  await openArchive("arc-b");
  assert.deepEqual([await refused(v), await value(v)], [false, ""]);
  await app.click('#archTabsBar [data-arch-tab="arc-a"]');
  assert.deepEqual([await refused(v), await value(v)], [true, "dien_tich:abc"]);
});

for (const v of VIEWS.slice(0, 2)) {
  test(v.name + ": the bar grows with the opened filter box, and shuts again", async () => {
    await v.open();
    const at = () => app.eval("(() => { const box = document.getElementById('" + v.id + "FilterBox'); const bar = box.closest('.toolbar, .rep-pane-bar'); const [a, b] = [box.getBoundingClientRect(), bar.getBoundingClientRect()]; const x = document.getElementById('" + v.id + "FilterExpandBtn'); return { bar: Math.round(b.height), fits: a.top >= b.top && a.bottom <= b.bottom, tip: x.dataset.tip, open: x.getAttribute('aria-expanded') }; })()");
    const shut = await at();
    await type(v, "dien_tich:>0 may_in:* vat_lieu:* khach_hang:* ma_lenh:* trang_thai:draft,ready,done,sync,cancelled");
    await app.key("Enter");
    await app.click("#" + v.id + "FilterExpandBtn");
    const open = await at();
    assert.ok(open.bar > shut.bar + 20 && open.fits, JSON.stringify(open));
    assert.deepEqual([open.open, await active()], ["true", v.id + "Search"]);
    assert.notEqual(open.tip, shut.tip);
    await app.key("Escape");
    await app.click("#" + v.id + "FilterExpandBtn");
    assert.deepEqual(await at(), shut);
  });
}

const rowsOf = () => app.eval("Array.from(document.querySelectorAll('#sharedPopover .gh-ac-row'), (n) => n.textContent)");
test("two conditions side by side show the AND between them, which turns into OR", async () => {
  const v = VIEWS[0];
  await v.open();
  await type(v, "trang_thai:draft trang_thai:ready");
  await app.key("Enter");
  const op = "#ordersFilterChips .gh-fchip-op";
  assert.equal(await app.eval("document.querySelector('" + op + "').textContent"), "AND");
  assert.equal(await count(v), "0");
  await app.click(op);
  assert.equal(await app.eval("document.querySelector('" + op + "').textContent"), "OR");
  assert.ok(Number(await count(v)) > 0);
  await app.click("#ordersFilterChips .gh-fchip-x"); // the operator leaves with its chip
  assert.equal(await app.eval("document.querySelectorAll('" + op + "').length"), 0);
});

test("suggestions open under the word being typed, with the numbers in words and a way to the form", async () => {
  const v = VIEWS[0];
  await v.open();
  const left = () => app.eval("Math.round(document.getElementById('sharedPopover').getBoundingClientRect().left)");
  await app.click("#ordersSearch");
  const start = await left();
  await app.type("may_in:* dien_tich:");
  assert.ok((await left()) > start + 60, "moved with the caret");
  const rows = await rowsOf();
  assert.equal(rows.length, 10); // no:, has: and eight presets
  assert.ok(rows.some((x) => x.endsWith("*..15")) && rows.some((x) => x.endsWith("20..*")));
  await app.key("Home"); // the list follows the caret
  assert.ok((await left()) <= start + 1);
  await app.click("#ordersSearchClear");
  await app.type("dien_tich:");
  await app.click("#sharedPopover .ce-op-pill");
  assert.equal(await app.eval("document.getElementById('sharedPopover').getAttribute('role')"), "dialog");
  assert.equal(await value(v), "");
});

test("the chip of no: says it in the two words of the mockup", async () => {
  await VIEWS[0].open();
  await type(VIEWS[0], "no:may_in");
  await app.key("Enter");
  assert.equal(await app.eval("document.querySelector('#ordersFilterChips .mod-no').textContent"), "Kh\u00f4ng c\u00f3");
  await app.click("#ordersSearchClear");
});

test("the file states of a draft read as in the mockup in the table, the filter and the panel, and the codes still filter", async () => {
  const v = VIEWS[0];
  const NOT_RELEASED = "Ch\u01b0a ph\u00e1t h\u00e0nh";
  const IN_TRAY = "Trong khay nh\u1eadp";
  await v.open();
  const columns = ["code", "customer", "ds923", "ds918"].map((key) => ({ key, width: 150, visible: true, frozen: false }));
  await app.eval("import('/js/core/store.js').then((m) => m.call('PUT', m.API.uiLayout, " + JSON.stringify({ table_id: "orders", patch: { columns } }) + ")).then((r) => r.ok)");
  await app.open({ rows: 60, actor: "mgr-1", keepLayout: true });
  const rows = (await app.orders()).rows;
  const drafts = rows.filter((r) => r.status === "draft");
  assert.ok(drafts.length > 1 && drafts.length < rows.length);
  for (const [token, words] of [["tep_ds923", IN_TRAY], ["dong_bo_ds918", NOT_RELEASED]]) {
    await type(v, token + ":");
    assert.ok((await rowsOf()).some((x) => x.includes(words)), token + " suggests its words");
    await app.click("#ordersSearchClear");
  }
  // The code and the words both find every draft and nothing else.
  for (const text of ["dong_bo_ds918:in_dropzone", 'dong_bo_ds918:"' + NOT_RELEASED + '"', "tep_ds923:in_dropzone", 'tep_ds923:"' + IN_TRAY + '"']) {
    await type(v, text);
    await app.key("Enter");
    await app.until(async () => (await count(v)) === String(drafts.length), text);
    assert.match(await app.eval("document.getElementById('ordersFilterChips').textContent"), new RegExp(text.includes("918") ? NOT_RELEASED : IN_TRAY));
    const cells = await app.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).map((tr) => ['ds923', 'ds918'].map((k) => tr.querySelector('td[data-col-key=' + k + ']').textContent).join('|'))");
    assert.deepEqual([...new Set(cells)], [IN_TRAY + "|" + NOT_RELEASED]);
    await app.click("#ordersSearchClear");
  }
  await type(v, "dong_bo_ds918:probe_unavailable");
  await app.key("Enter");
  await app.until(async () => (await count(v)) === "0", "no draft counts as contact lost");
  await app.click("#ordersSearchClear");
  await type(v, "ma_lenh:=" + drafts[0].code);
  await app.key("Enter");
  await app.click('#ordersTbody tr[data-id="' + drafts[0].id + '"] td[data-col-key="customer"]');
  await app.until(() => app.eval("document.getElementById('rpHeaderTitle').textContent.includes('" + drafts[0].code + "') && Boolean(document.querySelector('.rp-sync-row'))"), "detail");
  assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('.rp-sync-row .badge')).map((n) => n.textContent)"), ["DS923+: " + IN_TRAY, "DS918+: " + NOT_RELEASED]);
  await app.click("#ordersSearchClear");
});

test("the form of a condition stays open after Apply, and the next Apply changes the same condition", async () => {
  const v = VIEWS[0];
  await v.open();
  await app.menuItem("printer", "funnel");
  const chips = () => app.eval("Array.from(document.querySelectorAll('#ordersFilterChips [data-chip-idx]'), (n) => n.textContent)");
  const apply = '#sharedPopover [data-ce="apply"]';
  await app.click('#sharedPopover [data-ce-chk="Roland VG3"]');
  await app.click(apply);
  assert.deepEqual([(await chips()).length, await app.eval("document.activeElement.dataset.ce")], [1, "apply"]);
  await app.click('#sharedPopover [data-ce-chk="Taimes T5"]');
  await app.click(apply);
  const two = await chips();
  assert.ok(two.length === 1 && two[0].includes("Roland VG3") && two[0].includes("Taimes T5"), two.join());
  for (const x of ["Roland VG3", "Taimes T5"]) await app.click('#sharedPopover [data-ce-chk="' + x + '"]');
  await app.click(apply); // nothing left to filter by
  assert.deepEqual([await chips(), await app.eval("document.getElementById('sharedPopover').classList.contains('open')")], [[], true]);
});

test("orders: Tab leaves the condition of a hidden column as typed", async () => {
  await VIEWS[0].open();
  const hidden = await app.eval("import('/js/gh-filter-engine.js').then((m) => { const on = new Set(Array.from(document.querySelectorAll('#ordersThead th[data-col-key]'), (n) => n.dataset.colKey)); return m.ORDER_FILTER_FIELDS.filter((f) => !on.has(f.colKey)).map((f) => f.token); })");
  assert.ok(hidden.includes("so_luong") && hidden.includes("ngay_nhan") && hidden.includes("ghi_chu"));
  for (const text of ["so_luong:2", "ngay_nhan:2026-12-16", "ghi_chu:gap"]) {
    await app.eval("(document.getElementById('ordersSearch').value = '', true)");
    await type(VIEWS[0], text);
    await app.key("Tab");
    assert.equal(await value(VIEWS[0]), text);
  }
});

test("orders: a refused chip formula replaced by the form of the column does not keep the bar locked", async () => {
  const v = VIEWS[0];
  await v.open();
  await type(v, "dien_tich:>0");
  await app.key("Enter");
  await app.dblclick("#ordersFilterChips .gh-fchip");
  await app.key("a", { ctrl: true });
  await app.type("dien_tich:abc");
  await app.key("Enter");
  assert.equal(await refused(v), true);
  // Any other change of the conditions redraws the chips over the open formula.
  await app.eval("import('/js/core/store.js').then((m) => { m.store.emit('today'); return true; })");
  await app.until(() => app.eval("!document.querySelector('.gh-fchip-inline-edit')"), "chips");
  await app.until(() => app.eval("Boolean(document.getElementById('ordersTableWrap').dataset.loadedScope)"), "loaded");
  assert.deepEqual([await refused(v), await app.eval("document.getElementById('ordersFilterBox').classList.contains('is-error')"), await app.eval("document.getElementById('exportOrdersBtn').disabled")], [false, false, false]);
});
