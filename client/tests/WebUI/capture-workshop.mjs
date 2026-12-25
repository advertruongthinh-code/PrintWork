// Captures the Workshop screens at 1440x900, DPR 1, Light and Dark, from the app on the QA harness and from the approved mockup.
// Usage: node client/tests/WebUI/capture-workshop.mjs <out-dir>   Files: webui-<view>-<theme>.png and mockup-<view>-<theme>.png
import { mkdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { openOffice } from "./office-page.mjs";

const out = process.argv[2];
if (!out) throw new Error("usage: capture-workshop.mjs <out-dir>");
mkdirSync(out, { recursive: true });
const app = await openOffice();
try {
  for (const theme of ["light", "dark"]) {
    for (const kind of ["webui", "mockup"]) {
      const shot = async (view) => {
        await new Promise((r) => setTimeout(r, 400));
        const { data } = await app.page.send("Page.captureScreenshot", { format: "png" });
        writeFileSync(join(out, kind + "-" + view + "-" + theme + ".png"), Buffer.from(data, "base64"));
      };
      const pickMenu = async (btn, i) => { await app.click(btn); await app.eval("(document.querySelectorAll('#sharedPopover .pop-item, .popover.open .pop-item')[" + i + "].click(), true)"); };
      if (kind === "webui") await app.openBoard({ rows: 400, theme });
      else {
        const url = app.base + "/mockups/printwork-client-v2-office-mockup.html";
        await app.eval("(localStorage.clear(), true)"); // the mockup keeps the folded columns of the theme before
        await app.page.navigate(url);
        await app.click('#themeSeg [data-theme-mode="' + theme + '"]');
        await app.click("#roleBtn");
        await app.click('[data-role="operator"]');
        await app.until(() => app.eval("Boolean(document.querySelector('.k-card'))"), "mockup board");
      }
      await app.click('[data-col="ready"] .k-card .k-card-material');
      if (kind === "webui") await app.until(() => app.eval("Boolean(document.getElementById('rpTabPanel'))"), "detail");
      await shot("board");
      await pickMenu("#kanbanGroupBtn", 1);
      await app.click('[data-col="ready"] .k-card .k-card-material');
      await app.eval("(document.querySelectorAll('[data-col=\"ready\"] .k-card .k-card-material')[1].dispatchEvent(new MouseEvent('click', { bubbles: true, ctrlKey: true })), true)");
      await shot("board-grouped-batch");
      await app.key(".", { ctrl: true });
      if (kind === "webui") await app.click('[data-col="sync"] .kanban-col-head [data-fold]'); else await app.click('[data-collapse="sync"]');
      await app.click("#kanbanSortBtn");
      await shot("board-wide-folded-sort");
      await app.key("Escape");
      await app.key(".", { ctrl: true });
      await app.click('[data-tab="calendar"]');
      await app.click('[data-cal-mode="month"]');
      await shot("calendar-month");
      await app.click('[data-cal-mode="week"]');
      await shot("calendar-week");
      if (kind === "mockup") continue;
      // States without a mockup of their own: waiting, conflict, hidden alert, folder not watched; and F1.
      await app.openBoard({ rows: 400, theme });
      const ids = (await app.board()).rows.filter((r) => r.status === "ready").sort((a, b) => b.updated_at - a.updated_at);
      await app.control({ offline: true });
      for (const r of ids.slice(0, 2)) {
        await app.click('[data-act="done"][data-id="' + r.id + '"]');
        await app.until(() => app.eval("document.getElementById('pwConfirmModal').contains(document.activeElement)"), "question");
        if (r === ids[0]) await shot("confirm");
        await app.key("Enter");
        await app.until(() => app.eval("Boolean(document.querySelector('.k-card[data-oid=\"" + r.id + "\"] .k-card-queue'))"), "waiting");
      }
      await shot("offline");
      await app.control({ order: { id: ids[0].id, file_version: ids[0].file_version + 1 } });
      await app.control({ offline: false });
      await app.until(() => app.eval("Boolean(document.querySelector('.k-card-queue.is-conflict'))"), "conflict");
      await shot("conflict");
      await app.click('[data-notice="outbox"] button');
      await shot("queue");
      await app.key("Escape");
      await app.key("F1");
      await app.until(() => app.eval("Boolean(document.querySelector('.pw-help-list .active'))"), "help");
      await shot("help");
    }
  }
  if (app.errors.length) throw new Error("Page errors: " + app.errors.join("\n"));
} finally {
  await app.close();
}
