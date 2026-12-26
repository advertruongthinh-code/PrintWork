// Orders table on the QA harness with real CDP input: row window, columns, groups, selection, keyboard, funnel.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

const WRAP = "document.getElementById('ordersTableWrap')";
const visibleIds = () => app.eval("Array.from(document.querySelectorAll('#ordersTbody tr[data-row-idx]')).map((tr) => Number(tr.dataset.id))");
const selectedCount = () => app.eval("Number(document.getElementById('exportOrdersBadge').textContent)");
const heads = () => app.eval("Array.from(document.querySelectorAll('#ordersThead th[data-col-key]')).map((th) => th.dataset.colKey)");
const exportBody = async () => {
  await app.click("#exportOrdersBtn");
  const writes = await app.until(async () => { const w = (await app.control({})).writes.filter((x) => x.path.endsWith("/exports/xlsx")); return w.length ? w : null; }, "export request");
  return writes[writes.length - 1].body;
};

for (const n of [0, 199, 200, 201, 1999, 2000, 2001]) {
  test("row window with " + n + " orders: the export request equals the table", async () => {
    await app.open({ rows: n });
    const shown = Math.min(n, 2000);
    assert.equal(await app.eval("document.getElementById('ordersFilterBox').dataset.resultCount"), String(shown));
    assert.equal(await app.eval(WRAP + ".getAttribute('aria-rowcount')"), String(shown + 1));
    assert.ok((await visibleIds()).length <= 60);
    assert.equal(await app.eval(WRAP + ".scrollHeight"), await app.eval("Math.max(" + WRAP + ".clientHeight, 47 + " + (shown || 0) + " * 37 + (" + shown + " ? 0 : document.querySelector('.pw-empty-row').offsetHeight))"));
    if (n === 0) {
      assert.equal(await app.eval("Boolean(document.querySelector('.pw-empty-cell'))"), true);
      return;
    }
    if (n === 2001) {
      assert.equal(await app.eval("document.getElementById('exportOrdersBtn').disabled"), true); // cut off at 2,000: export stays locked
      return;
    }
    await app.key("Escape"); // the page opens with its first order selected
    await app.menu("customer", 0);
    await app.menu("area", 1);
    // Walk the whole table once and read every row off the screen.
    const walked = await app.eval(`(async () => {
      const w = ${WRAP}; const seen = new Map(); let last = -1;
      while (w.scrollTop !== last) {
        last = w.scrollTop;
        document.querySelectorAll('#ordersTbody tr[data-row-idx]').forEach((tr) => seen.set(Number(tr.dataset.rowIdx), [Number(tr.dataset.id), Number(tr.querySelector('[data-col-key="area"]').textContent)]));
        w.scrollTop += 500;
        await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)));
      }
      return Array.from(seen.keys()).sort((a, b) => a - b).map((i) => seen.get(i));
    })()`);
    const body = await exportBody();
    assert.equal(body.scope, "filtered");
    assert.deepEqual(walked.map((x) => x[0]), body.rows.map((r) => r.id));
    assert.equal(new Set(body.rows.map((r) => r.id)).size, shown);
    const source = new Map((await app.orders()).rows.map((r) => [r.id, r]));
    const sum = (list) => list.reduce((s, x) => s + x, 0);
    assert.equal(sum(walked.map((x) => Math.round(x[1] * 100))), sum(body.rows.map((r) => Math.round(source.get(r.id).area_sort / 10000))));
    body.rows.forEach((r) => assert.equal(r.revision, source.get(r.id).revision));
  });
}

test("sort levels add up, flip and clear", async () => {
  await app.open({ rows: 200 });
  await app.menu("printer", 0);
  await app.menu("area", 1);
  assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('#ordersThead [data-sort-flip]')).map((b) => b.dataset.sortFlip + b.textContent)"), ["printer1", "area2"]);
  const rows = new Map((await app.orders()).rows.map((r) => [r.id, r]));
  const order = (await exportBody()).rows.map((r) => rows.get(r.id));
  for (let i = 1; i < order.length; i++) {
    const c = order[i - 1].printer.localeCompare(order[i].printer, "vi");
    assert.ok(c < 0 || (c === 0 && order[i - 1].area_sort >= order[i].area_sort));
  }
  await app.click("#ordersClearSorts");
  assert.equal(await app.eval("document.querySelectorAll('#ordersThead [data-sort-flip]').length"), 0);
});

// The page helper asks for reduced motion, under which nothing slides.
const motion = (value) => app.page.send("Emulation.setEmulatedMedia", { features: [{ name: "prefers-reduced-motion", value }] });

test("a contiguous block of columns drags together, with stacked cards; Escape cancels", async () => {
  await motion("no-preference");
  await app.open({ rows: 200 });
  const before = await heads();
  await app.click('#ordersThead th[data-col-key="customer"] .th-label');
  await app.click('#ordersThead th[data-col-key="status"] .th-label', { shift: true });
  assert.equal(await app.eval("document.querySelectorAll('#ordersThead th.col-selected').length"), 2);
  const from = await app.center('#ordersThead th[data-col-key="status"] .th-label');
  const to = await app.center('#ordersThead th[data-col-key="version"] .th-label');
  await app.mouse("mousePressed", from);
  await app.mouse("mouseMoved", { x: to.x + 10, y: to.y });
  await app.mouse("mouseMoved", { x: to.x - 40, y: to.y });
  assert.equal(await app.eval("document.querySelectorAll('.dnd-col-ghost .dnd-col-card').length"), 2);
  await app.key("Escape");
  await app.mouse("mouseReleased", to);
  assert.deepEqual(await heads(), before);
  await app.mouse("mousePressed", from);
  await app.mouse("mouseMoved", { x: to.x + 10, y: to.y });
  await app.mouse("mouseMoved", { x: to.x - 40, y: to.y });
  await app.mouse("mouseReleased", { x: to.x - 40, y: to.y });
  assert.ok(await app.eval("document.getAnimations().some((a) => !(a instanceof CSSTransition) && a.effect.target.matches('#ordersThead th'))"), "the heads slide to their place");
  assert.deepEqual((await heads()).slice(0, 4), ["code", "customer", "status", "version"]);
  assert.equal(await app.eval("Boolean(document.querySelector('.dnd-col-ghost, .col-drop-indicator'))"), false);
  await motion("reduce");
});

test("select all columns, resize them together, move and freeze from the menu", async () => {
  await app.open({ rows: 200 });
  await app.click(".col-sel-all-btn");
  assert.equal(await app.eval("Array.from(document.querySelectorAll('#ordersThead th[data-col-key]')).every((th) => th.classList.contains('col-selected') && th.getAttribute('aria-selected') === 'true')"), true);
  const widths = () => app.eval("Array.from(document.querySelectorAll('#ordersThead th[data-col-key]')).map((th) => Math.round(th.getBoundingClientRect().width))");
  const was = await widths();
  const grip = await app.eval("(() => { const r = document.querySelector('th[data-col-key=\"version\"]').getBoundingClientRect(); return { x: r.right - 1, y: r.top + 20 }; })()");
  await app.drag(grip, { x: grip.x + 30, y: grip.y });
  assert.deepEqual(await widths(), was.map((w) => w + 30));
  await app.click(".col-sel-all-btn");
  await app.menuItem("version", "chevron-right");
  assert.deepEqual((await heads()).slice(0, 3), ["code", "customer", "version"]);
  await app.menuItem("printer", "pin");
  assert.deepEqual((await heads()).slice(0, 2), ["code", "printer"]);
  // Frozen cells stay put while the rest scrolls.
  await app.eval("(" + WRAP + ".scrollLeft = 400, new Promise((r) => requestAnimationFrame(() => r(true))))");
  assert.equal(await app.eval("Math.round(document.querySelector('#ordersTbody td[data-col-key=\"code\"]').getBoundingClientRect().left - " + WRAP + ".getBoundingClientRect().left)"), 0);
});

test("group-by keeps the current group's header on top while rows scroll under it", async () => {
  await app.open({ rows: 2000 });
  await app.menuItem("printer", "rows-2");
  const groups = await app.eval("document.querySelectorAll('.gh-group-row').length");
  assert.ok(groups >= 1);
  assert.equal(await app.eval(WRAP + ".getAttribute('aria-rowcount')"), String(2000 + 4 + 3 + 1));
  await app.scrollTo(30000);
  const stuck = await app.eval("(() => { const w = " + WRAP + ".getBoundingClientRect(); const n = document.elementFromPoint(w.left + 60, w.top + 47 + 20).closest('.gh-group-row'); return { title: n.querySelector('.gh-group-title').textContent, top: Math.round(n.firstChild.getBoundingClientRect().top - w.top) }; })()");
  assert.equal(stuck.top, 47);
  const row = await app.eval("(() => { const w = " + WRAP + ".getBoundingClientRect(); return document.elementFromPoint(w.left + 60, w.top + 200).closest('tr[data-row-idx]').querySelector('[data-col-key=\"printer\"]').textContent; })()");
  assert.equal(row, stuck.title);
  await app.clickAt({ x: (await app.center(WRAP, true)).left + 60, y: (await app.center(WRAP, true)).top + 67 });
  // Folding also scrolls up to the header, and the rows there are drawn on the next frame.
  assert.equal(await app.until(() => app.eval("(() => { const n = document.querySelector('.gh-group-row.collapsed .gh-group-title'); return n && n.textContent; })()"), "folded group"), stuck.title);
  assert.equal(await app.eval(WRAP + ".getAttribute('aria-rowcount')"), String(2000 + 4 + 3 + 1 - 500));
  assert.equal((await exportBody()).rows.length, 2000); // folding hides rows, it does not filter them
  await app.click("#ordersClearGroup");
  assert.equal(await app.eval("document.querySelectorAll('.gh-group-row').length"), 0);
});

test("shift and marquee selection count rows by index across the scrolled window", async () => {
  await app.open({ rows: 2000 });
  await app.click('#ordersTbody tr[data-row-idx="2"] td[data-col-key="customer"]');
  await app.scrollTo(37 * 1000);
  await app.click('#ordersTbody tr[data-row-idx="1003"] td[data-col-key="customer"]', { shift: true });
  assert.equal(await selectedCount(), 1002);
  await app.scrollTo(0);
  const a = await app.center('#ordersTbody tr[data-row-idx="4"] td[data-col-key="customer"]');
  const wrap = await app.center(WRAP, true);
  await app.mouse("mousePressed", a);
  await app.mouse("mouseMoved", { x: a.x + 30, y: a.y + 40 });
  assert.equal(await selectedCount(), 2);
  await app.mouse("mouseMoved", { x: a.x + 60, y: wrap.bottom - 4 });
  await app.until(() => app.eval(WRAP + ".scrollTop > 1500"), "auto scroll");
  await app.mouse("mouseReleased", { x: a.x + 60, y: wrap.bottom - 4 });
  const got = await exportBody();
  assert.equal(got.scope, "selection");
  assert.ok(got.selected_ids.length > 40);
  assert.deepEqual(got.selected_ids, got.rows.slice(4, 4 + got.selected_ids.length).map((r) => r.id));
  assert.equal(await app.eval("getComputedStyle(document.getElementById('marqueeBox')).display"), "none");
});

test("keyboard: grid cursor, range, header row, column move and select all", async () => {
  await app.open({ rows: 200 });
  await app.eval("(" + WRAP + ".focus(), true)");
  const active = () => app.eval("(() => { const n = document.getElementById(" + WRAP + ".getAttribute('aria-activedescendant')); return n ? [n.getAttribute('role'), n.dataset.colKey, n.closest('tr').dataset.rowIdx || 'head'].join(' ') : null; })()");
  await app.key("ArrowDown");
  assert.equal(await active(), "gridcell code 0");
  await app.key("ArrowDown", { shift: true });
  await app.key("ArrowDown", { shift: true });
  assert.equal(await selectedCount(), 3);
  await app.key("End", { ctrl: true });
  assert.equal(await active(), "gridcell code 199");
  await app.key("Home", { ctrl: true });
  await app.key("ArrowRight");
  await app.key("ArrowUp");
  assert.equal(await active(), "columnheader version head");
  await app.key("ArrowRight", { ctrl: true });
  assert.deepEqual((await heads()).slice(0, 3), ["code", "customer", "version"]);
  await app.key("Enter");
  assert.equal(await app.eval("document.getElementById('sharedPopover').getAttribute('role')"), "menu");
  assert.equal(await app.eval("document.activeElement.getAttribute('role')"), "menuitem");
  await app.key("Escape");
  assert.equal(await app.eval("document.activeElement.id"), "ordersTableWrap");
  await app.key("ArrowDown");
  await app.key("a", { ctrl: true });
  assert.equal(await selectedCount(), 200);
});

test("the funnel lists values, filters exactly, edits its own condition and reports a bad number", async () => {
  await app.open({ rows: 200 });
  const count = () => app.eval("Number(document.getElementById('ordersFilterBox').dataset.resultCount)");
  await app.menuItem("printer", "funnel");
  assert.equal(await app.eval("document.querySelectorAll('#sharedPopover [data-ce-chk]').length"), 4);
  await app.click('#sharedPopover [data-ce-chk="Roland VG3"]');
  await app.click("#sharedPopover .btn-primary");
  assert.equal(await count(), 50);
  assert.equal(await app.eval("document.querySelectorAll('th.col-filtered [data-col-filter-focus]').length"), 1);
  await app.click('[data-col-filter-focus="printer"]');
  assert.equal(await app.eval("document.querySelector('#sharedPopover [data-ce-chk=\"Roland VG3\"]').checked"), true);
  await app.click('#sharedPopover [data-ce="mod:neg"]');
  await app.click("#sharedPopover .btn-primary");
  assert.equal(await count(), 150);
  assert.equal(await app.eval("document.querySelectorAll('#ordersFilterChips [data-chip-idx]').length"), 1);
  await app.menuItem("area", "funnel");
  await app.click("#sharedPopover .cf-input");
  await app.type("abc");
  await app.key("Enter");
  assert.equal(await app.eval("Boolean(document.querySelector('#sharedPopover [role=\"alert\"]:not(.hidden)'))"), true);
  assert.equal(await count(), 150);
});

test("a chip names the stored value of a field by its label and keeps the key in the query", async () => {
  await app.open({ rows: 200, actor: "mgr-1" });
  await app.click("#ordersColsBtn"); // the two NAS columns are hidden at first
  for (const key of ["ds923", "ds918"]) await app.click('#sharedPopover [data-pcol="' + key + '"]');
  await app.key("Escape");
  const chip = () => app.eval("document.querySelector('#ordersFilterChips .gh-fchip-vals').textContent");
  for (const [query, label] of [["trang_thai:draft", "Nh\u00e1p"], ["trang_thai:draft,done", "Nh\u00e1p,Ho\u00e0n th\u00e0nh"], ["nguon:office_lan", null], ["dong_bo_ds918:syncing", null], ["tep_ds923:ready", null]]) {
    await app.click("#ordersSearch");
    await app.type(query);
    await app.key("Enter");
    const key = query.split(":")[1];
    const shown = await app.until(chip, "chip of " + query);
    if (label) assert.equal(shown, label);
    assert.ok(!shown.includes(key), query + " shows " + shown);
    assert.equal(await app.eval("document.querySelectorAll('#ordersFilterChips .gh-fchip-vals .gh-ac-dot').length"), query.startsWith("trang_thai") ? key.split(",").length : 0);
    await app.dblclick("#ordersFilterChips .gh-fchip");
    assert.equal(await app.eval("document.querySelector('.gh-fchip-inline-edit').value"), query);
    await app.key("Escape");
    await app.click("#ordersSearchClear");
  }
});

test("units change the text of the area and dimension cells, not the order or the export", async () => {
  await app.open({ rows: 200 });
  await app.menu("area", 1);
  const area = () => app.eval("document.querySelector('#ordersTbody [data-col-key=\"area\"]').textContent");
  const m2 = Number(await area());
  const ids = await visibleIds();
  await app.click("#unitsBtn");
  await app.click('#sharedPopover [data-unit="cm2"]');
  assert.equal(await area(), (m2 * 10000).toFixed(1));
  assert.deepEqual(await visibleIds(), ids);
  await app.click('#sharedPopover [data-unit="m2"]');
  await app.key("Escape");
  assert.equal(await app.eval("document.activeElement.id"), "unitsBtn");
});

test("columns and units come back for the same account, and only for it", async () => {
  await app.open({ rows: 200, actor: "mgr-1" });
  await app.menuItem("status", "chevron-left");
  await app.menuItem("material", "eye-off");
  await app.menuItem("printer", "pin");
  await app.click("#unitsBtn");
  await app.click('#sharedPopover [data-unit="cm2"]');
  await app.key("Escape");
  const want = await heads();
  const widths = () => app.eval("Array.from(document.querySelectorAll('#ordersThead th[data-col-key]')).map((th) => Math.round(th.getBoundingClientRect().width))");
  const wide = await widths();
  assert.ok(want.includes("zone"));
  await new Promise((r) => setTimeout(r, 250)); // debounce
  await app.open({ rows: 200, actor: "mgr-1", keepLayout: true });
  assert.deepEqual(await heads(), want);
  assert.deepEqual(await widths(), wide);
  assert.ok((await app.eval("document.querySelector('th[data-col-key=\"area\"] .th-label').textContent")).includes("cm\u00b2"));
  await app.open({ rows: 200, actor: "coord-1", keepLayout: true });
  assert.deepEqual((await heads()).slice(0, 4), ["code", "version", "customer", "status"]);
});

test("the detail follows the unit choice and still edits in mm", async () => {
  await app.open({ rows: 200, actor: "mgr-1" });
  const row = (await app.orders()).rows.find((r) => r.status === "ready" && r.printer === "HP Latex 365");
  await app.click("#ordersSearch");
  await app.type("ma_lenh:" + row.code);
  await app.key("Enter");
  await app.click('#ordersTbody tr[data-id="' + row.id + '"] td[data-col-key="customer"]');
  const mm = Number(await app.until(() => app.eval("document.getElementById('rpWInput') && document.getElementById('rpWInput').value"), "detail"));
  await app.click("#unitsBtn");
  await app.click('#sharedPopover [data-unit="cm"]');
  await app.key("Escape");
  assert.equal(Number(await app.eval("document.getElementById('rpWInput').value")), mm / 10);
  assert.equal(await app.eval("document.querySelector('.dim-unit-static').textContent"), "cm");
  await app.click("#rpWInput");
  await app.key("a", { ctrl: true });
  await app.type("123.5");
  await app.click("#rpSaveBtn");
  const sent = await app.until(async () => (await app.control({})).writes.find((w) => w.method === "PATCH"), "saved");
  assert.equal(sent.body.width_mm, 1235);
});

test("the server's image covers the drawing; without one the drawing stays", async () => {
  await app.open({ rows: 200 });
  const ids = (await app.orders()).rows.filter((r) => r.status === "ready").slice(0, 2).map((r) => r.id);
  await app.control({ order: { id: ids[0], thumb_key: "k1" } });
  await app.control({ order: { id: ids[1], thumb_key: "broken" } });
  await app.click("#ordersSearch");
  await app.type("trang_thai:ready");
  await app.key("Enter");
  await app.click('#ordersTbody tr[data-id="' + ids[0] + '"] td[data-col-key="customer"]');
  await app.until(() => app.eval("Boolean(document.querySelector('#rpPreviewBox .rp-preview-img:not(.hidden)'))"), "image");
  await app.click('#ordersTbody tr[data-id="' + ids[1] + '"] td[data-col-key="customer"]');
  await app.until(async () => (await app.control({})).writes.some((w) => w.path.includes("v=broken")), "image request");
  assert.equal(await app.eval("Boolean(document.querySelector('#rpPreviewBox svg')) && !document.querySelector('#rpPreviewBox .rp-preview-img:not(.hidden)')"), true);
});

test("a picked suggestion filters by exactly that value, brackets and longer names included", async () => {
  await app.open({ rows: 60 });
  const ids = (await app.orders()).rows.slice(0, 3).map((r) => r.id);
  for (const [i, printer] of [[0, "HP(2)"], [1, "Decal 30"], [2, "Decal 300"]]) await app.control({ order: { id: ids[i], printer_name: printer }, event: "local.refresh", data: { scope: "orders", generation: 30 + i } });
  await app.until(() => app.eval("import('/js/core/store.js').then(({ store }) => store.rows.some((r) => r.printer === 'Decal 300'))"), "reloaded");
  const chosen = async (typed, label) => {
    await app.click("#ordersSearch");
    await app.type("may_in:" + typed);
    await app.until(() => app.eval("Array.from(document.querySelectorAll('#sharedPopover .gh-ac-row')).some((n) => n.textContent.startsWith(" + JSON.stringify(label) + "))"), label);
    await app.eval("(Array.from(document.querySelectorAll('#sharedPopover .gh-ac-row')).find((n) => n.querySelector('.gh-ac-left').textContent === " + JSON.stringify(label) + ").click(), true)");
    await app.key("Enter");
    const shown = await visibleIds();
    assert.equal(await app.eval("document.getElementById('ordersFilterBox').dataset.errorCode || null"), null);
    await app.click("#ordersSearchClear");
    return shown;
  };
  assert.deepEqual(await chosen("HP(", "HP(2)"), [ids[0]]);
  assert.deepEqual(await chosen("Dec", "Decal 30"), [ids[1]]);
});

const T = (key, ...args) => app.eval("import('/js/core/store.js').then((m) => m.t(" + [key, ...args].map((x) => JSON.stringify(x)).join() + "))");
const todayIso = () => app.eval("import('/js/core/store.js').then((m) => m.store.todayIso)");

test("the page opens with its first order selected and in the detail panel, once", async () => {
  await app.page.navigate(app.base + "/office/office2000-coord-1/?theme=light&rows=200");
  const first = await app.until(() => app.eval("(() => { const n = document.querySelector('#ordersTbody tr.selected'); return n && n.dataset.rowIdx + ':' + n.querySelector('.cell-code').textContent; })()"), "first row");
  assert.match(first, /^0:/);
  await app.until(async () => (await app.eval("document.getElementById('rightPanel').textContent")).includes(first.slice(2)), "its detail");
  assert.equal(await selectedCount(), 1);
  await app.key("Escape");
  await app.click("#ordersScopeBtn");
  await app.click('#sharedPopover [data-scope="all_server"]');
  await app.until(() => app.eval(WRAP + ".dataset.loadedScope === 'all_server'"), "all");
  assert.equal(await selectedCount(), 0); // another period picks nothing by itself
});

test("the period menu counts what it holds, names each period short and takes two dates in any order", async () => {
  await app.open({ rows: 200 });
  const label = () => app.eval("document.getElementById('ordersScopeLabel').textContent");
  assert.equal(await label(), await T("Office_Scope_AllServer"));
  await app.click("#ordersScopeBtn");
  await app.until(() => app.eval("getComputedStyle(document.getElementById('pwTooltip')).display === 'none'"), "the tip is not over the menu");
  const items = await app.eval("Array.from(document.querySelectorAll('#sharedPopover [data-scope]'), (n) => [n.dataset.scope, (n.querySelector('.pop-item-desc') || {}).textContent || '', Number(n.querySelector('.pop-item-count').textContent)])");
  const today = await todayIso(); // 2026-12-16
  assert.deepEqual(items.map((x) => [x[0], x[1]]), [["today", "16/12/2026"], ["current_week", "14/12 \u2013 20/12"], ["current_month", "01/12 \u2013 31/12/2026"],
    ["current_quarter", await T("Office_QuarterFormat", 4, 2026)], ["all_server", ""]]);
  const day = (ms) => new Date(ms + 7 * 3600e3).toISOString().slice(0, 10);
  const rows = (await app.orders()).rows.map((r) => (r.status === "done" ? r.doneAt_sort && day(r.doneAt_sort) : r.received_sort));
  assert.deepEqual([items[0][2], items[1][2], items[4][2]], [rows.filter((d) => d === today).length, rows.filter((d) => d && d >= "2026-12-14" && d <= "2026-12-20").length, 200]);
  await app.click('#sharedPopover [data-scope="current_week"]');
  await app.until(() => app.eval(WRAP + ".dataset.loadedScope === 'current_week'"), "week");
  assert.equal(await app.eval("document.getElementById('ordersFilterBox').dataset.resultCount"), String(items[1][2])); // the count was right
  await app.click("#ordersScopeBtn");
  // A period that is not on screen as a whole has no count to show.
  assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('#sharedPopover [data-scope]'), (n) => Boolean(n.querySelector('.pop-item-count')))"), [true, true, false, false, false]);
  assert.deepEqual(await app.eval("Array.from(document.querySelectorAll('#sharedPopover .pw-date-btn'), (n) => n.textContent)"), ["14/12/2026", "20/12/2026"]);
  // From after through: the two dates change places.
  await app.click("#sharedPopover .pw-date-btn");
  await app.eval("(Array.from(document.querySelectorAll('#pwWin11Cal button')).find((b) => b.textContent.trim() === '25').click(), true)");
  assert.equal(await app.eval("document.querySelector('#sharedPopover .pw-date-btn').textContent"), "25/12/2026");
  await app.click("#sharedPopover .pw-scope-range .btn-primary");
  await app.until(() => app.eval(WRAP + ".dataset.loadedScope === 'custom'"), "custom");
  assert.equal(await label(), "20/12\u201325/12");
});

test("the table shows delivery as a short day with its hour, and the received day short", async () => {
  await app.open({ rows: 60 });
  await app.click("#ordersColsBtn");
  await app.click('#sharedPopover [data-pcol="received"]');
  await app.key("Escape");
  const cells = (key) => app.eval("Array.from(document.querySelectorAll('#ordersTbody td[data-col-key=\"" + key + "\"]'), (n) => n.textContent).filter((x) => x && x !== '\u2014')");
  const [due, received] = [await cells("due"), await cells("received")];
  assert.ok(due.length && due.every((x) => /^\d\d\/\d\d \d\d:\d\d [AP]M$/.test(x)), due[0]);
  assert.ok(received.length && received.every((x) => /^\d\d\/\d\d$/.test(x)), received[0]);
});

test("the detail panel follows the box while it is drawn", async () => {
  await app.open({ rows: 60 });
  await app.key("Escape");
  const a = await app.center('#ordersTbody tr[data-row-idx="3"] td[data-col-key="customer"]');
  await app.mouse("mousePressed", a);
  await app.mouse("mouseMoved", { x: a.x + 30, y: a.y + 78 });
  await app.until(async () => (await app.eval("document.getElementById('rightPanel').textContent")).includes(await T("Batch_SelectedCountFormat", 3)), "three in the panel before the button is let go");
  await app.mouse("mouseReleased", { x: a.x + 30, y: a.y + 78 });
});

test("the list of columns slides while a row is dragged", async () => {
  await motion("no-preference");
  await app.open({ rows: 60 });
  await app.click("#ordersColsBtn");
  const row = (key) => app.center('#sharedPopover [data-pcol-row="' + key + '"]');
  const [from, to] = [await row("status"), await row("customer")];
  await app.mouse("mousePressed", from);
  await app.mouse("mouseMoved", { x: from.x, y: from.y - 8 });
  await app.mouse("mouseMoved", { x: to.x, y: to.top + 3 });
  assert.ok(await app.eval("document.getAnimations().some((a) => !(a instanceof CSSTransition) && a.effect.target.matches('.col-pick-row'))"));
  await app.mouse("mouseReleased", { x: to.x, y: to.top + 3 });
  assert.deepEqual((await heads()).slice(0, 4), ["code", "version", "status", "customer"]);
  await motion("reduce");
});

test("an export says how many orders it holds", async () => {
  await app.open({ rows: 60 });
  await app.eval("(() => { const f = window.fetch; window.fetch = (u, o) => (String(u).includes('exports/xlsx') ? Promise.resolve(new Response('{\"saved\":true}', { status: 200, headers: { 'Content-Type': 'application/json' } })) : f(u, o)); return true; })()");
  const toast = (text) => app.until(async () => (await app.eval("document.getElementById('toastMsg').textContent")) === text, text);
  await app.key("Escape");
  await app.click("#exportOrdersBtn");
  await toast(await T("Office_ExportedRows", 60));
  await app.click('#ordersTbody tr[data-row-idx="1"] td[data-col-key="customer"]');
  await app.click('#ordersTbody tr[data-row-idx="3"] td[data-col-key="customer"]', { shift: true });
  await app.click("#exportOrdersBtn");
  await toast(await T("Office_ExportedPicked", 3));
});

test("an order that comes into an empty period later is not opened, least of all over another tab", async () => {
  await app.page.navigate(app.base + "/office/office2000-coord-1/?theme=light&rows=60&today=2027-06-09");
  await app.until(() => app.eval("document.documentElement.dataset.pwBooted === '1' && document.getElementById('ordersTableWrap').dataset.loadedScope === 'current_week'"), "empty week");
  assert.equal(await app.eval("document.querySelectorAll('#ordersTbody tr[data-id]').length"), 0);
  await app.click('[data-tab="calendar"]');
  const arrive = async (id, generation) => {
    await app.control({ order: { id, received_date: "2027-06-09", status: "pending", done_at: null }, event: "local.refresh", data: { scope: "order-statistics", generation } });
    await app.until(() => app.eval("import('/js/core/store.js').then((m) => m.store.rows.some((r) => r.id === " + id + "))"), "arrived");
    await new Promise((r) => setTimeout(r, 200));
  };
  const open = () => app.eval("import('/js/core/store.js').then(() => [document.querySelectorAll('#ordersTbody tr.selected').length, document.getElementById('rpHeaderTitle') ? document.getElementById('rpHeaderTitle').textContent.includes('PW-') : false])");
  await arrive((await app.orders()).rows[0].id, 800);
  assert.deepEqual(await open(), [0, false]);
  await app.click('[data-tab="orders"]');
  await arrive((await app.orders()).rows[1].id, 801);
  assert.deepEqual(await open(), [0, false]);
});

test("Ctrl+A takes the rows in sight, the same from the grid and from a toolbar button", async () => {
  await app.open({ rows: 60 });
  await app.menuItem("printer", "rows-2");
  await app.click(".gh-group-row .gh-group-title");
  await app.until(() => app.eval("Boolean(document.querySelector('.gh-group-row.collapsed'))"), "folded group");
  const pickedFrom = async (id) => {
    await app.eval("(document.getElementById('" + id + "').focus(), true)");
    await app.key("Escape");
    await app.key("a", { ctrl: true });
    return app.eval("Number(document.getElementById('exportOrdersBadge').textContent)");
  };
  const seen = await pickedFrom("ordersTableWrap");
  assert.ok(seen > 0 && seen < 60);
  assert.equal(await pickedFrom("ordersColsBtn"), seen);
});

test("the hidden Orders table leaves the panel of another tab alone, and the panel follows it again when it opens", async () => {
  await app.open({ rows: 2000 });
  const shown = () => app.eval("(document.getElementById('rpHeaderTitle') || { textContent: '' }).textContent");
  const pick = async (i) => {
    await app.click("#ordersTbody tr[data-row-idx='" + i + "']");
    const [id, code] = await app.eval("(() => { const n = document.querySelector('#ordersTbody tr.selected'); return [Number(n.dataset.id), n.querySelector('.cell-code').textContent]; })()");
    await app.until(async () => (await shown()).includes(code), "in the panel");
    return { id, code };
  };
  const openOther = async (not) => {
    await app.click('[data-tab="calendar"]');
    await app.until(() => app.eval("document.querySelectorAll('#calAgendaTbody tr[data-oid]').length > 2"), "agenda"); // 2,000 rows: today has some
    const oid = await app.eval("Array.from(document.querySelectorAll('#calAgendaTbody tr[data-oid]'), (n) => n.dataset.oid).find((x) => x !== '" + not + "')");
    await app.click('#calAgendaTbody tr[data-oid="' + oid + '"]');
    const { code } = (await app.orders()).rows.find((r) => String(r.id) === oid);
    await app.until(async () => (await shown()).includes(code) && app.eval("Boolean(document.getElementById('rpNoteInput'))"), "the other order");
    return code;
  };
  const a = await pick(3);
  const b = await openOther(a.id);
  await app.click("#rpNoteInput");
  await app.type("Ghi chu dang go");
  await app.control({ event: "order_deleted", data: { order_id: a.id } });
  await app.until(() => app.eval("import('/js/core/store.js').then((m) => !m.store.rows.some((r) => r.id === " + a.id + "))"), "gone from the table");
  await new Promise((r) => setTimeout(r, 200));
  assert.equal(await app.eval("document.getElementById('pwConfirmModal').classList.contains('hidden')"), true);
  assert.ok((await shown()).includes(b));

  await app.open({ rows: 2000 });
  const c = await pick(4);
  await openOther(c.id);
  await app.click('[data-tab="orders"]');
  await app.until(async () => (await shown()).includes(c.code), "the panel is back on the selected row");
});
