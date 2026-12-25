// Captures the Lat 2 Office views (app on the QA harness and the approved mockup) in Light and Dark at 1440x900, DPR 1,
// with Page.captureScreenshot on one CDP session. Usage: node client/tests/WebUI/capture-office.mjs <out-dir>
import { spawn } from "node:child_process";
import { mkdirSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { launchChrome, clickSelector } from "./cdp-client.mjs";

const here = dirname(fileURLToPath(import.meta.url));
const out = process.argv[2];
if (!out) throw new Error("usage: capture-office.mjs <out-dir>");
mkdirSync(out, { recursive: true });
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const harness = spawn(process.execPath, [join(here, "harness", "serve.mjs"), "0"], { stdio: ["ignore", "pipe", "inherit"] });
const base = await new Promise((resolve) => harness.stdout.on("data", (b) => {
  const m = /http:\/\/127\.0\.0\.1:(\d+)\//.exec(String(b));
  if (m) resolve("http://127.0.0.1:" + m[1]);
}));
const chrome = await launchChrome(1440, 900);
try {
  const page = await chrome.newPage();
  const shot = async (name, selector) => {
    await sleep(400);
    const opts = { format: "png" };
    if (selector) {
      const r = await page.eval("(() => { const b = document.querySelector(" + JSON.stringify(selector) + ").getBoundingClientRect(); return { x: b.left, y: b.top, width: b.width, height: b.height }; })()");
      opts.clip = Object.assign(r, { scale: 1 });
    }
    const { data } = await page.send("Page.captureScreenshot", opts);
    writeFileSync(join(out, name + ".png"), Buffer.from(data, "base64"));
  };
  for (const theme of ["light", "dark"]) {
    for (const kind of ["app", "mockup"]) {
      if (kind === "app") {
        await page.navigate(base + "/office/office2000-coord-1/?theme=" + theme);
        for (let i = 0; i < 200 && !(await page.eval("document.documentElement.dataset.pwBooted === '1' && document.querySelectorAll('#ordersTbody tr[data-row-idx]').length > 0")); i++) await sleep(25);
        await clickSelector(page, "#ordersTbody tr[data-row-idx=\"0\"] td[data-col-key=\"customer\"]");
      } else {
        await page.navigate(base + "/mockups/printwork-client-v2-office-mockup.html");
        await clickSelector(page, "#themeSeg [data-theme-mode=\"" + theme + "\"]");
      }
      const p = kind + "-" + theme + "-";
      await shot(p + "orders");
      await shot(p + "inspector", "#rightPanel");
      await clickSelector(page, "#toggleDropzoneBtn");
      await shot(p + "dropzone-dock");
      await clickSelector(page, "#toggleDropzoneBtn");
      await clickSelector(page, "[data-tab=\"calendar\"]");
      await clickSelector(page, "[data-cal-mode=\"month\"]"); // the mockup restores the last mode from storage
      await shot(p + "calendar-month");
      await clickSelector(page, "[data-cal-mode=\"week\"]");
      await shot(p + "calendar-week");
    }
  }
} finally {
  await chrome.close();
  harness.kill();
}
