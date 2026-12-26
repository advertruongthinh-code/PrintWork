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

  test(v.name + ": Tab closes the suggestions and moves on", async () => {
    await v.open();
    await type(v, "may");
    await app.key("Tab");
    assert.deepEqual([await attr(v.id + "Search", "aria-expanded"), await app.eval("document.getElementById('sharedPopover').classList.contains('open')")], ["false", false]);
    assert.notEqual(await active(), v.id + "Search");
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
