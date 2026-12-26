// WCAG 1.4.3 on the rendered Office page: every text a person reads has at least 4.5:1, Light and Dark (owner decision 2026-12-25).
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { openOffice } from "./office-page.mjs";

let app;
before(async () => { app = await openOffice(); });
after(async () => { if (app) await app.close(); });

// Text on screen below 4.5:1 as "ratio class text". Disabled controls and hidden decoration do not count (WCAG 1.4.3). Text in
// --focus-blue and the counters on coloured dots are drawn as in the approved mockup and wait for the owner.
const weak = () => app.eval(`(() => {
  const parse = (c) => { const m = c.match(/[\\d.]+/g).map(Number); return { r: m[0], g: m[1], b: m[2], a: m.length > 3 ? m[3] : 1 }; };
  const over = (f, b) => ({ r: f.r * f.a + b.r * (1 - f.a), g: f.g * f.a + b.g * (1 - f.a), b: f.b * f.a + b.b * (1 - f.a), a: 1 });
  const lum = (c) => { const [r, g, b] = [c.r, c.g, c.b].map((v) => { v /= 255; return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4); }); return 0.2126 * r + 0.7152 * g + 0.0722 * b; };
  const behind = (n) => { const list = []; for (let p = n; p; p = p.parentElement) { const c = parse(getComputedStyle(p).backgroundColor); if (c.a) list.push(c); if (c.a === 1) break; } return list.reduceRight((b, c) => over(c, b), { r: 255, g: 255, b: 255, a: 1 }); };
  const probe = document.body.appendChild(document.createElement("i"));
  probe.style.setProperty("color", "var(--focus-blue)");
  const blue = getComputedStyle(probe).color;
  probe.remove();
  const found = new Map();
  const check = (n, color, text) => {
    const r = n.getBoundingClientRect();
    if (!text.trim() || !r.width || !r.height || getComputedStyle(n).visibility === "hidden" || n.closest("[aria-hidden=true], :disabled, .hidden, .brand, .ico-notif-badge") || color === blue) return;
    const bg = behind(n);
    const [a, b] = [lum(over(parse(color), bg)), lum(bg)].sort((x, y) => y - x);
    const ratio = (a + 0.05) / (b + 0.05);
    const key = (n.className || n.tagName) + " < " + (n.parentElement ? n.parentElement.className : "");
    if (ratio < 4.5 && !found.has(key)) found.set(key, ratio.toFixed(2) + " " + key + " | " + text.trim().slice(0, 30));
  };
  const walk = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
  while (walk.nextNode()) check(walk.currentNode.parentElement, getComputedStyle(walk.currentNode.parentElement).color, walk.currentNode.data);
  document.querySelectorAll("input[placeholder], textarea[placeholder]").forEach((n) => { if (!n.value) check(n, getComputedStyle(n, "::placeholder").color, n.placeholder); });
  return Array.from(found.values());
})()`);

for (const theme of ["light", "dark"]) {
  test("no weak text in the " + theme + " theme: table, detail, menus, tray, calendar, dialog", async () => {
    const all = [];
    const look = async (where) => { await new Promise((r) => setTimeout(r, 250)); (await weak()).forEach((w) => all.push(where + ": " + w)); };
    await app.open({ rows: 200, theme, actor: "mgr-1" });
    const list = (await app.orders()).rows;
    const openRow = async (status) => {
      if (await app.eval("!document.getElementById('ordersSearchClear').classList.contains('hidden')")) await app.click("#ordersSearchClear");
      const row = list.find((r) => r.status === status);
      await app.click("#ordersSearch");
      await app.type("ma_lenh:=" + row.code);
      await app.key("Enter");
      await app.click('#ordersTbody tr[data-id="' + row.id + '"] td[data-col-key="code"]');
      await app.until(() => app.eval("Boolean(document.getElementById('rpTabPanel')) && document.getElementById('rpHeaderTitle').textContent.includes('" + row.code + "')"), "detail");
    };
    await look("start");
    for (const status of ["ready", "done", "draft"]) { await openRow(status); await look(status); }
    await app.click("#rpTab-history");
    await look("history");
    await app.click('[data-act="delete"]');
    await app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement) && Boolean(document.querySelector('#pwConfirmCard .btn-danger'))"), "dialog");
    await look("dialog");
    await app.key("Escape");
    await app.click("#ordersSearchClear");
    for (const id of ["ordersScopeBtn", "ordersColsBtn", "unitsBtn", "roleBtn"]) { await app.click("#" + id); await look(id); await app.key("Escape"); }
    await app.click("#ordersSearch");
    await app.type("trang_thai:");
    await look("suggestions");
    await app.key("Escape");
    await app.menuItem("printer", "rows-2");
    await app.click("#toggleDropzoneBtn");
    await app.control({ event: "local.nas_status", data: { ds923: "offline" } });
    await app.eval("(document.getElementById('ordersTableWrap').focus(), true)");
    await app.key("ArrowDown");
    await app.key("a", { ctrl: true });
    await look("groups, tray, batch");
    await app.click('[data-tab="calendar"]');
    await app.until(() => app.eval("document.querySelectorAll('[data-cal-pr]').length > 0"), "month");
    await app.click("[data-cal-pr]");
    await look("month");
    await app.click('[data-cal-mode="week"]');
    await look("week");
    assert.deepEqual(all, []);
  });
}
