// P95 per interaction on the 2,000-order QA dataset (spec: P95 <= 16 ms over 30 samples, performance.mark/measure).
// Each sample times the synchronous handler plus a forced style/layout; scroll uses the table's own pw-table-render measure.
// Usage: node client/tests/WebUI/perf-office-2000.mjs   (exit 1 when any P95 exceeds 16 ms)
import { spawn } from "node:child_process";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { launchChrome } from "./cdp-client.mjs";

const here = dirname(fileURLToPath(import.meta.url));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const harness = spawn(process.execPath, [join(here, "harness", "serve.mjs"), "0"], { stdio: ["ignore", "pipe", "inherit"] });
const base = await new Promise((resolve) => harness.stdout.on("data", (b) => {
  const m = /http:\/\/127\.0\.0\.1:(\d+)\//.exec(String(b));
  if (m) resolve("http://127.0.0.1:" + m[1]);
}));
const chrome = await launchChrome(1440, 900);
let failed = false;
try {
  const page = await chrome.newPage();
  await page.navigate(base + "/office/office2000-coord-1/?theme=light");
  for (let i = 0; i < 400 && !(await page.eval("document.documentElement.dataset.pwBooted === '1' && Boolean(document.getElementById('ordersTableWrap').dataset.loadedScope)")); i++) await sleep(25);
  // The whole 2,000-row set: scope "all".
  await page.eval("(document.getElementById('ordersScopeBtn').click(), document.querySelector('#sharedPopover [data-scope=\"all_server\"]').click(), true)");
  for (let i = 0; i < 400 && (await page.eval("document.getElementById('ordersTableWrap').dataset.loadedScope")) !== "all_server"; i++) await sleep(25);
  const rows = await page.eval("document.getElementById('ordersFilterBox').dataset.resultCount");
  const result = await page.eval(`(async () => {
    const N = 30;
    const frame = () => new Promise((r) => requestAnimationFrame(() => setTimeout(r, 0)));
    const split = {};
    const timed = (name, fn) => {
      performance.mark(name + ":s");
      fn();
      performance.mark(name + ":js");
      void document.body.offsetHeight;
      performance.mark(name + ":e");
      const js = performance.measure(name + ":js", name + ":s", name + ":js").duration;
      const all = performance.measure(name, name + ":s", name + ":e").duration;
      (split[name] = split[name] || []).push([js, all - js]);
      return all;
    };
    const input = document.getElementById("ordersSearch");
    const wrap = document.getElementById("ordersTableWrap");
    const out = { filter: [], clear: [], sort: [], sort5: [], scroll: [], select: [] };
    const queries = ["trang_thai:ready", "may_in:\\"Mimaki JV100\\"", "dien_tich:>5", "khach_hang:*Ha*", "-trang_thai:cancelled", "giao_du_kien:>=@today"];
    for (let i = 0; i < N; i++) {
      input.value = queries[i % queries.length];
      out.filter.push(timed("perf-filter", () => input.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", bubbles: true, cancelable: true }))));
      await frame();
      out.clear.push(timed("perf-clear", () => document.getElementById("ordersSearchClear").click()));
      await frame();
    }
    const keys = ["customer", "area", "due", "printer", "code"];
    const sortBy = (key, dir) => {
      document.querySelector('[data-cf-col="' + key + '"]').click();
      return document.querySelectorAll("#sharedPopover .gh-menu-item")[dir];
    };
    for (let i = 0; i < N; i++) {
      const item = sortBy(keys[i % keys.length], i % 2);
      out.sort.push(timed("perf-sort", () => item.click()));
      await frame();
      document.getElementById("ordersClearSorts").click();
      await frame();
    }
    // Worst case: all five levels active, each sample flips one of them.
    for (const key of keys) { sortBy(key, 0).click(); await frame(); }
    for (let i = 0; i < N; i++) {
      const flip = document.querySelectorAll("#ordersThead [data-sort-flip]")[i % 5];
      out.sort5.push(timed("perf-sort5", () => flip.click()));
      await frame();
    }
    document.getElementById("ordersClearSorts").click();
    await frame();
    wrap.scrollTop = 0;
    await frame();
    for (let i = 0; i < N; i++) {
      wrap.scrollTop = ((i * 977) % 60000);
      await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)));
      const m = performance.getEntriesByName("pw-table-render", "measure");
      out.scroll.push(m[m.length - 1].duration);
    }
    for (let i = 0; i < N; i++) {
      const trs = document.querySelectorAll("#ordersTbody tr[data-row-idx]");
      const tr = trs[(i * 3) % trs.length];
      out.select.push(timed("perf-select", () => tr.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, button: 0, ctrlKey: i % 4 === 3 }))));
      await frame();
    }
    out.split = split;
    return out;
  })()`);
  const split = result.split;
  delete result.split;
  const p95 = (a) => { const s = a.slice().sort((x, y) => x - y); return s[Math.ceil(0.95 * s.length) - 1]; };
  console.log("rows=" + rows + " samples=30 headless (Chrome " + (await chrome.browser.send("Browser.getVersion")).product + ")");
  for (const [k, v] of Object.entries(result)) {
    const p = p95(v);
    if (p > 16) failed = true;
    const sp = split["perf-" + k];
    const jsP95 = sp ? " (handler only P95 " + p95(sp.map((x) => x[0])).toFixed(2) + " ms)" : " (pw-table-render)";
    console.log(k.padEnd(7) + " P95 " + p.toFixed(2) + " ms  max " + Math.max.apply(null, v).toFixed(2) + " ms" + jsP95 + (p > 16 ? "  OVER BUDGET" : ""));
  }
} finally {
  await chrome.close();
  harness.kill();
}
process.exit(failed ? 1 : 0);
