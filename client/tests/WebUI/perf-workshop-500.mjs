// P95 per interaction on a Workshop board of 500 cards (spec: P95 <= 16 ms over 30 samples), as perf-office-2000.mjs measures the table.
// Each sample times the synchronous handler plus a forced style/layout.
// Usage: node client/tests/WebUI/perf-workshop-500.mjs   (exit 1 when the board has fewer than 500 cards or any P95 exceeds 16 ms)
import { openOffice } from "./office-page.mjs";

const app = await openOffice();
let failed = false;
try {
  await app.openBoard({ rows: 2000, cards: 500 });
  const count = await app.eval("Array.from(document.querySelectorAll('.kanban-col-head .col-count')).reduce((s, n) => s + Number(n.textContent), 0)");
  if (count !== 500) { failed = true; console.log("expected 500 cards"); }
  const out = await app.eval(`(async () => {
    const N = 30;
    const frame = () => new Promise((r) => requestAnimationFrame(() => setTimeout(r, 0)));
    const out = {};
    const timed = async (name, fn) => {
      const s = performance.now();
      fn();
      const js = performance.now() - s;
      void document.body.offsetHeight;
      (out[name] = out[name] || []).push([performance.now() - s, js]);
      await frame();
    };
    const $ = (id) => document.getElementById(id);
    const search = $("kanbanSearch");
    const type = (q) => { search.value = q; search.dispatchEvent(new Event("input", { bubbles: true })); };
    const menu = (btn, i) => { $(btn).click(); return document.querySelectorAll("#sharedPopover .pop-item")[i]; };
    const words = ["mimaki", "decal", "canvas", "ha", "hp latex", "roland"];
    for (let i = 0; i < N; i++) {
      await timed("filter", () => type(words[i % words.length]));
      await timed("clear", () => type(""));
    }
    for (let i = 0; i < N; i++) await timed("sort", () => $("kanbanSortDirBtn").click());
    for (let i = 0; i < N; i++) { const item = menu("kanbanGroupBtn", i % 2 ? 0 : 1 + (i >> 1) % 3); await timed("group", () => item.click()); }
    menu("kanbanGroupBtn", 0).click();
    await frame();
    const cards = Array.from(document.querySelectorAll("[data-col=ready] .k-card"));
    for (let i = 0; i < N; i++) await timed("select", () => cards[(i * 3) % cards.length].dispatchEvent(new MouseEvent("click", { bubbles: true, ctrlKey: i % 4 === 3 })));
    for (let i = 0; i < N; i++) await timed("fold", () => document.querySelector("[data-col=done] [data-fold]" + (i % 2 ? ".kanban-col-slim" : "")).click());
    const body = document.querySelector("[data-col=ready] .kanban-col-body");
    for (let i = 0; i < N; i++) await timed("scroll", () => { body.scrollTop = (i * 977) % Math.max(1, body.scrollHeight - body.clientHeight); });
    // Down to the end, where the next cards of the column are drawn, then once more over the whole column.
    const all = Number(document.querySelector("[data-col=ready] .col-count").textContent);
    for (let i = 0; i < N; i++) await timed("grow", () => { if (body.childElementCount === all) $("kanbanSortDirBtn").click(); body.scrollTop = body.scrollHeight; body.dispatchEvent(new Event("scroll")); });
    // The kind of the whole board, first with that column drawn to its end, then with a page of each column.
    // The board settles in between, as for a person: cards near the view are drawn some frames later.
    const settle = async () => { for (let f = 0; f < 6; f++) await frame(); };
    const kind = (i) => document.querySelectorAll("#kanbanCardModeSeg button")[(i + 1) % 3].click();
    while (body.childElementCount < all) { body.scrollTop = body.scrollHeight; body.dispatchEvent(new Event("scroll")); await frame(); }
    body.scrollTop = body.scrollHeight / 2;
    body.dispatchEvent(new Event("scroll"));
    await frame();
    for (let i = 0; i < N; i++) { await settle(); await timed("kindall", () => kind(i)); }
    if (body.childElementCount !== all) throw new Error("kindall was measured on a part of the column");
    $("kanbanSortDirBtn").click();
    await frame();
    for (let i = 0; i < N; i++) { await settle(); await timed("kind", () => kind(i)); }
    // A column scrolled down with a part of its cards drawn: the change draws the ones it will need.
    for (let i = 0; i < N; i++) {
      $("kanbanSortDirBtn").click();
      for (let y = 500; y <= 3500; y += 500) { await frame(); body.scrollTop = y; }
      await settle();
      await timed("deep", () => kind(i));
    }
    return out;
  })()`);
  const p95 = (a) => a.slice().sort((x, y) => x - y)[Math.ceil(0.95 * a.length) - 1];
  console.log("cards=" + count + " samples=30 headless");
  for (const [name, samples] of Object.entries(out)) {
    const all = samples.map((s) => s[0]);
    const p = p95(all);
    if (p > 16) failed = true;
    console.log(name.padEnd(7) + " P95 " + p.toFixed(2) + " ms  max " + Math.max(...all).toFixed(2) + " ms (handler only P95 " + p95(samples.map((s) => s[1])).toFixed(2) + " ms)" + (p > 16 ? "  OVER BUDGET" : ""));
  }
} finally {
  await app.close();
}
process.exit(failed ? 1 : 0);
