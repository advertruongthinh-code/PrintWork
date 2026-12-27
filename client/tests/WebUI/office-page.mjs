// One headless Chrome on the QA harness, with the pointer and keyboard helpers the Orders table suites share.
import { spawn } from "node:child_process";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { launchChrome } from "./cdp-client.mjs";

const here = dirname(fileURLToPath(import.meta.url));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const CODES = { Enter: 13, Escape: 27, Tab: 9, " ": 32, ArrowLeft: 37, ArrowUp: 38, ArrowRight: 39, ArrowDown: 40, Home: 36, End: 35, PageUp: 33, PageDown: 34, F1: 112, F2: 113, Delete: 46 };

export async function openOffice() {
  const harness = spawn(process.execPath, [join(here, "harness", "serve.mjs"), "0"], { stdio: ["ignore", "pipe", "inherit"] });
  const base = await new Promise((resolve, reject) => {
    harness.on("exit", (code) => reject(new Error("harness exited " + code)));
    harness.stdout.on("data", (b) => { const m = /http:\/\/127\.0\.0\.1:\d+/.exec(String(b)); if (m) resolve(m[0]); });
  });
  const chrome = await launchChrome(1440, 900).catch((e) => { harness.kill(); throw e; });
  const page = await chrome.newPage();
  // A click aims at where its target is now: no transition may be moving it (harness/browser.mjs does the same).
  await page.send("Emulation.setEmulatedMedia", { features: [{ name: "prefers-reduced-motion", value: "reduce" }] });
  const errors = [];
  page.on("Runtime.exceptionThrown", (p) => errors.push(p.exceptionDetails.exception ? p.exceptionDetails.exception.description : p.exceptionDetails.text));
  const bits = (m) => (m && m.alt ? 1 : 0) + (m && m.ctrl ? 2 : 0) + (m && m.shift ? 8 : 0);
  let held = false;

  const app = {
    page,
    eval: (js) => page.eval(js),
    async until(fn, label) {
      for (const end = Date.now() + 20000; ;) { // long: at low priority on a busy PC one step can stand still for seconds
        const v = await fn();
        if (v) return v;
        if (Date.now() > end) throw new Error("Timed out: " + label + (errors.length ? "\n" + errors.join("\n") : ""));
        await sleep(25);
      }
    },
    // q: {actor, rows, ...query}; ends on the scope "all" with every row loaded.
    async open(q) {
      const { actor, ...rest } = Object.assign({ actor: "coord-1", theme: "light" }, q);
      errors.length = 0;
      await page.navigate(base + "/office/office2000-" + actor + "/?" + new URLSearchParams(rest));
      const loaded = "document.documentElement.dataset.pwBooted === '1' && document.getElementById('ordersTableWrap').dataset.loadedScope";
      await app.until(() => app.eval(loaded), "boot");
      await app.click("#ordersScopeBtn");
      await app.click('#sharedPopover [data-scope="all_server"]');
      await app.until(async () => (await app.eval(loaded)) === "all_server", "scope all");
    },
    // The board of an operator with its cards on screen.
    async openBoard(q) {
      errors.length = 0;
      await page.navigate(base + "/office/office2000-op-1/?" + new URLSearchParams(Object.assign({ theme: "light" }, q)));
      await app.until(() => app.eval("document.documentElement.dataset.pwBooted === '1' && Boolean(document.querySelector('.k-card'))"), "board");
      await app.until(async () => (await app.control({})).streams, "event stream"); // an event pushed before it opens is lost
    },
    // The box of a selector, or of a JS expression when asExpression is set.
    center: (selector, asExpression) => app.until(() => page.eval("(() => { const n = " + (asExpression ? selector : "document.querySelector(" + JSON.stringify(selector) + ")") +
      "; if (!n) return null; const r = n.getBoundingClientRect(); return { x: r.left + r.width / 2, y: r.top + r.height / 2, left: r.left, top: r.top, bottom: r.bottom }; })()"), selector),
    async mouse(type, at, mods, count) {
      if (type === "mousePressed") held = true;
      await page.send("Input.dispatchMouseEvent", { type, x: at.x, y: at.y, button: held ? "left" : "none", buttons: held && type !== "mouseReleased" ? 1 : 0, clickCount: type === "mouseMoved" ? 0 : count || 1, modifiers: bits(mods) });
      if (type === "mouseReleased") held = false;
    },
    async clickAt(at, mods, count) {
      await app.mouse("mouseMoved", at, mods);
      await app.mouse("mousePressed", at, mods, count);
      await app.mouse("mouseReleased", at, mods, count);
    },
    click: async (selector, mods) => app.clickAt(await app.center(selector), mods),
    async dblclick(selector) {
      const at = await app.center(selector);
      await app.clickAt(at, null, 1);
      await app.clickAt(at, null, 2);
    },
    async drag(from, to) {
      await app.mouse("mouseMoved", from);
      await app.mouse("mousePressed", from);
      await app.mouse("mouseMoved", { x: (from.x + to.x) / 2, y: (from.y + to.y) / 2 });
      await app.mouse("mouseMoved", to);
      await app.mouse("mouseReleased", to);
    },
    async key(key, mods) {
      const k = { key, windowsVirtualKeyCode: CODES[key] || key.toUpperCase().charCodeAt(0), modifiers: bits(mods) };
      const text = key === "Enter" ? "\r" : key.length === 1 && !(mods && mods.ctrl) ? key : undefined;
      await page.send("Input.dispatchKeyEvent", Object.assign({ type: text ? "keyDown" : "rawKeyDown", text }, k));
      await page.send("Input.dispatchKeyEvent", Object.assign({ type: "keyUp" }, k));
    },
    type: (text) => page.send("Input.insertText", { text }),
    // Column menu entry by position (0 ascending, 1 descending) or by the order of its icon in the menu.
    async menu(col, index) {
      await app.eval("(document.querySelector('th[data-col-key=\"" + col + "\"]').scrollIntoView({ inline: 'center', block: 'nearest' }), new Promise((r) => requestAnimationFrame(() => r(true))))");
      await app.click('[data-cf-col="' + col + '"]');
      await app.eval("(document.querySelectorAll('#sharedPopover .gh-menu-item')[" + index + "].click(), true)");
    },
    menuItem(col, icon) {
      const at = { "arrow-up": 0, "arrow-down": 1, funnel: 2, "rows-2": 3 }[icon];
      const fromEnd = { pin: 5, "eye-off": 4, "move-horizontal": 3, "chevron-left": 2, "chevron-right": 1 }[icon];
      return app.menu(col, at !== undefined ? at : "document.querySelectorAll('#sharedPopover .gh-menu-item').length - " + fromEnd);
    },
    async scrollTo(y) {
      await app.eval("(document.getElementById('ordersTableWrap').scrollTop = " + y + ", new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(() => r(true)))))");
    },
    control: async (body) => (await fetch(base + "/qa/control", { method: "POST", body: JSON.stringify(body) })).json(),
    board: async () => (await fetch(base + "/local/api/workshop/board", { headers: { "X-PrintWork-Local-Token": "qa-csrf" } })).json(),
    orders: async () => (await fetch(base + "/local/api/orders", { headers: { "X-PrintWork-Local-Token": "qa-csrf" } })).json(),
    errors,
    base,
    async close() {
      await chrome.close();
      harness.kill();
    }
  };
  return app;
}
