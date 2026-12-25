// Captures the Lat 2 Office views at 1440x900, DPR 1, Light and Dark, with Page.captureScreenshot on one headless CDP session.
// Usage: node client/tests/WebUI/capture-office.mjs <out-dir> [--app-only]
// Files: webui-<view>-<theme>.png from the app on the QA harness and, without --app-only, mockup-<view>-<theme>.png.
import { mkdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { launchChrome, clickSelector, press, typeText } from "./cdp-client.mjs";
import { startHarness } from "./harness/start.mjs";

const out = process.argv[2];
if (!out) throw new Error("usage: capture-office.mjs <out-dir> [--app-only]");
mkdirSync(out, { recursive: true });
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const harness = await startHarness(); // rejects when the sample data is missing or broken
let chrome;
try {
  chrome = await launchChrome(1440, 900);
  const page = await chrome.newPage();
  const pageErrors = [];
  page.on("Runtime.exceptionThrown", (e) => pageErrors.push(e.exceptionDetails.exception ? e.exceptionDetails.exception.description : e.exceptionDetails.text));
  const waitFor = async (expr, label) => {
    for (let i = 0; i < 200; i++) {
      if (await page.eval(expr)) return;
      await sleep(25);
    }
    throw new Error("Timed out: " + label);
  };
  for (const theme of ["light", "dark"]) {
    for (const kind of process.argv.includes("--app-only") ? ["webui"] : ["webui", "mockup"]) {
      const shot = async (view, selector) => {
        await sleep(400);
        const opts = { format: "png" };
        if (selector) {
          const r = await page.eval("(() => { const b = document.querySelector(" + JSON.stringify(selector) + ").getBoundingClientRect(); return { x: b.left, y: b.top, width: b.width, height: b.height }; })()");
          opts.clip = Object.assign(r, { scale: 1 });
        }
        const { data } = await page.send("Page.captureScreenshot", opts);
        writeFileSync(join(out, kind + "-" + view + "-" + theme + ".png"), Buffer.from(data, "base64"));
      };
      if (kind === "webui") {
        await page.navigate(harness.base + "/office/office2000-coord-1/?theme=" + theme);
        await waitFor("document.documentElement.dataset.pwBooted === '1' && document.querySelectorAll('#ordersTbody tr[data-row-idx]').length > 0", "Orders rows");
        await clickSelector(page, "#ordersTbody tr[data-row-idx=\"0\"] td[data-col-key=\"customer\"]");
        await waitFor("Boolean(document.getElementById('rpTabPanel'))", "order detail");
      } else {
        await page.navigate(harness.base + "/mockups/printwork-client-v2-office-mockup.html");
        await clickSelector(page, "#themeSeg [data-theme-mode=\"" + theme + "\"]");
      }
      await shot("orders");
      await shot("inspector", "#rightPanel");
      await clickSelector(page, "#rpDueBtn");
      await shot("inspector-due");
      await press(page, "Escape");
      await clickSelector(page, "#rpHeaderTitle");
      await clickSelector(page, "#toggleDropzoneBtn");
      await shot("dropzone-dock");
      await clickSelector(page, "#toggleDropzoneBtn");
      await clickSelector(page, "[data-tab=\"calendar\"]");
      await clickSelector(page, "[data-cal-mode=\"month\"]"); // the mockup restores the last mode from storage
      await shot("calendar-month");
      await clickSelector(page, "[data-cal-mode=\"week\"]");
      await shot("calendar-week");
      if (kind !== "webui") continue;
      // Someone else changes the order while a note is being typed. The mockup has no such screen.
      await clickSelector(page, "#rpNoteInput");
      await typeText(page, " QA");
      const id = await page.eval("Number(document.querySelector('#ordersTbody tr[data-row-idx=\"0\"]').dataset.id)");
      await fetch(harness.base + "/qa/control", { method: "POST", body: JSON.stringify({ order: { id, customer_name: "QA", quantity: 9 }, event: "orders_changed", data: { order_ids: [id] } }) });
      await waitFor("Boolean(document.getElementById('rpConflict'))", "comparison");
      await shot("inspector-conflict", "#rightPanel");
    }
  }
  if (pageErrors.length) throw new Error("Page errors: " + pageErrors.join("\n"));
} finally {
  if (chrome) await chrome.close();
  harness.stop();
}
