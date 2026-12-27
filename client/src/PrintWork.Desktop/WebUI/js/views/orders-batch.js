// Batch actions on the right of the Orders bottom bar (mockup renderOrderBatchGroup): chunks of 50, a result per row.
// Publish and Complete run at once (a coordinator still gives a reason to complete); the others ask first.
// The orders stay selected. When some failed, only those and the ones without an answer do; copied and deleted ones never.
import { API, $, t, el, ico, clear, call, errorText, store, removeRows, fmtDateTime } from "../core/store.js";
import { missingToPublish } from "../core/order-fields.js";
import { setNotice } from "../core/notice-bar.js";
import { closePopover, showToast, requestConfirm, askText, popItem, popTitle, popSep } from "../core/confirm-modal.js";
import { openMenu, announce } from "../core/popover-menu.js";
import { activePrinters, printerLabel, performerOptions, openPicker } from "./orders-menus.js";

// What the toast says when nothing failed (mockup). The others keep their label and the counts.
const DONE_TEXT = {
  publish: (n) => t("Office_BatchDonePublish", n),
  complete: (n) => t("Kanban_CompletedToast", n),
  reopen: (n) => t("Office_BatchDoneReopen", n),
  cancel: (n) => t("Office_BatchDoneCancel", n),
  "delete-drafts": (n) => t("Office_BatchDoneDeleteDrafts", n),
  "patch-fields": (_n, fields) => t("Office_BatchDonePerformer", fields.performer_display_name),
  "change-printer": () => t("Office_BatchDonePrinter")
};
const MAX_ITEMS = 50; // MAX_ORDER_BATCH_ITEMS of the server; Core splits only the duplicate route itself

// id -> revision after a batch, for every bar: until its table has read it, a second click would send the same request again.
const changed = new Map();
store.on("session-end", () => changed.clear());

// One shape for the three replies: Map(id -> {state: "ok" | "failed" | "pending", code}).
function readOutcome(items, data) {
  const out = new Map(items.map((i) => [i.id, { state: "pending", code: data.last_error_code || null }]));
  const set = (id, state, code, revision) => { if (out.has(id)) out.set(id, { state, code: code || null, revision }); };
  (data.succeeded || []).forEach((x) => set(x.source_id || x.id, "ok", null, x.source_id ? undefined : x.revision));
  (data.failed || []).forEach((x) => set(x.id, "failed", x.error_code));
  (data.results || []).forEach((x) => set(x.id, x.status === "completed" ? "ok" : x.status === "queued" ? "pending" : "failed", x.error_code, x.current_revision));
  return out;
}

// One line per order that a batch touched. lines: [{code, state, cls, text}]; o: {anchor, returnTo, from: what had the focus when the batch began}
export function showOutcome(label, summary, lines, o) {
  const box = el("div", "orders-batch-result");
  box.appendChild(el("div", "pw-strong", summary));
  const body = el("div", "pw-pick-list");
  body.tabIndex = 0; // scrolls by keyboard
  body.setAttribute("role", "group");
  body.setAttribute("aria-label", summary);
  lines.forEach((x) => {
    const n = el("div", "orders-batch-line");
    n.dataset.batchResult = x.state;
    n.appendChild(el("span", "num pw-strong", x.code));
    n.appendChild(el("span", x.cls, x.text));
    body.appendChild(n);
  });
  box.appendChild(body);
  const title = t("Office_BatchResultTitle", label);
  // The answer may take a while: whoever went on to type or to pick rows keeps the focus and hears of the result.
  const moved = document.activeElement !== document.body && document.activeElement !== o.from;
  if (moved) announce(title + ". " + summary);
  openMenu(o.anchor, [popTitle(title), box, popSep(), popItem(t("Btn_Close"), { onClick: closePopover })],
    { role: "dialog", label: title, alignRight: true, minWidth: 340, markAnchor: false, returnTo: o.returnTo, focus: moved ? false : undefined });
}

// ctx: {bar, table, wrap, reload(), isManager(), locked()}, for duplicateOne() showNew(rows), and for a view with its own rows: rows() (default store.rows),
// anchor (node the result list opens at, default the Orders bottom bar), left (node that turns compact beside the bar, default none)
export function createBatchBar(ctx) {
  const { bar, table } = ctx;
  const allRows = () => (ctx.rows ? ctx.rows() : store.rows);
  let busy = false;
  let rows = [];
  const behind = () => rows.some((r) => r.revision < changed.get(r.id));

  const published = (r) => r.version_sort > 0;
  const open = (r) => r.status === "sync" || r.status === "ready";
  const editable = (r) => r.status === "draft" || open(r); // the server refuses edits to done and cancelled orders
  const codeText = (code) => errorText({ status: 400, data: { error_code: code } });

  // One request. Orders of a duplicate batch without a known result are only sent again after an explicit yes.
  async function post(action, items, body) {
    const send = (extra) => call("POST", API.batch(action), Object.assign({ items }, body, extra));
    const res = await send();
    if (res.data.error_code !== "duplicate_in_progress") return res;
    const ids = res.data.order_ids || [];
    return (await requestConfirm({ message: t("Batch_DuplicateRepeatConfirm", ids.length) + " (" + codesOf(ids) + ")", danger: true })) ? send({ allow_repeat: true }) : res;
  }
  // From the detail panel: the batch route too, because it cannot create the copy twice. order: {id, code, revision}
  async function duplicateOne(order) {
    const res = await post("duplicate", [{ id: order.id, expected_revision: order.revision }]);
    syncDuplicates();
    if (!res.ok) { showToast(errorText(res)); return; }
    const { state, code } = readOutcome([order], res.data).get(order.id);
    showToast(state === "ok" ? t("Office_ActionDone", t("Batch_Duplicate"), order.code) : order.code + ": " + (state === "failed" ? codeText(code) : t("Office_DupWaiting")));
    if (state !== "ok") return;
    const copy = await call("GET", API.order(res.data.succeeded[0].id)); // the batch answers with ids only
    if (copy.ok) ctx.showNew([copy.data.row]);
  }

  async function run(action, label, picked, o) {
    if (busy || !picked.length) return;
    const from = document.activeElement;
    // A menu opened before a reload still holds the old rows: send the revisions now on screen.
    const now = new Map(allRows().map((r) => [r.id, r]));
    const all = picked.map((r) => now.get(r.id) || r);
    // The server refuses a draft with an empty required field without naming it, so those are named here and stay behind.
    const outcome = new Map();
    if (action === "publish") all.forEach((r) => { const m = missingToPublish(r); if (m.length) outcome.set(r.id, { state: "failed", text: t("Office_PublishMissing", m.join(", ")) }); });
    // A draft has its own delete; the server refuses it here even with cancel_first.
    if (action === "soft-delete") all.filter((r) => r.status === "draft").forEach((r) => outcome.set(r.id, { state: "failed", text: t("Office_DeleteDraftHeld") }));
    const skipped = outcome.size;
    const list = all.filter((r) => !outcome.has(r.id));
    const done = DONE_TEXT[action] && DONE_TEXT[action](all.length, o.fields);
    if (!list.length) { report(label, all, outcome, null, from, done); return; }
    const uncancelled = action === "soft-delete" ? list.filter((r) => r.status !== "cancelled").length : 0;
    const needsReason = Boolean(o.group) && !ctx.isManager() && (action === "soft-delete" || list.some(published));
    let reason = { reason_code: null, reason_text: null };
    if (o.ask || needsReason) {
      reason = await requestConfirm({ message: (o.message || askText(action, list.length, uncancelled)) + (skipped ? " " + t(action === "publish" ? "Office_PublishSkipped" : "Office_DeleteDraftsSkipped", skipped) : ""), danger: o.danger, reasonGroup: o.group, requireReason: needsReason });
      if (!reason) return;
    }
    busy = true;
    const had = new Set(table.selected);
    render(table.selected);
    const items = list.map((r) => ({ id: r.id, expected_revision: r.revision }));
    items.forEach((i) => outcome.set(i.id, { state: "pending" }));
    const step = action === "duplicate" ? items.length : MAX_ITEMS;
    let stopText = null;
    for (let at = 0; at < items.length && stopText === null; at += step) {
      if (bar.firstChild) bar.firstChild.textContent = t("Office_BatchRunning", at, items.length);
      const part = items.slice(at, at + step);
      const res = await post(action, part, Object.assign({}, reason, o.fields, uncancelled ? { cancel_first: true } : null)); // only after the question said so
      if (res.ok) readOutcome(part, res.data).forEach((v, id) => { outcome.set(id, v); if (v.state === "ok" && v.revision) changed.set(id, v.revision); });
      else {
        stopText = errorText(res);
        // 4xx: refused as a whole. No answer or 5xx: unknown, so the rows stay pending and nothing more is sent.
        if (res.status >= 400 && res.status < 500) part.forEach((i) => outcome.set(i.id, { state: "failed", text: stopText }));
      }
    }
    if (action === "duplicate") syncDuplicates();
    busy = false;
    const partly = Array.from(outcome.values()).some((x) => x.state !== "ok");
    if (partly || ["duplicate", "delete-drafts", "soft-delete"].includes(action)) {
      // The user may have picked others meanwhile: those stay.
      table.select(table.selected.filter((id) => (outcome.has(id) ? outcome.get(id).state !== "ok" : !partly || !had.has(id))));
    }
    if (action === "delete-drafts" || action === "soft-delete") removeRows(all.map((r) => r.id).filter((id) => outcome.get(id).state === "ok"));
    render(rows.map((r) => r.id));
    report(label, all, outcome, stopText, from, done);
    ctx.reload();
  }

  function report(label, list, outcome, stopText, from, done) {
    const of = (state) => list.filter((r) => outcome.get(r.id).state === state);
    const [ok, failed, pending] = [of("ok"), of("failed"), of("pending")];
    const summary = t("Msg_BatchSummaryFormat", ok.length, failed.length);
    if (!failed.length && !pending.length) { showToast(done || label + ". " + summary); return; }
    const lines = [];
    const line = (r, cls, text) => lines.push({ code: r.code, state: outcome.get(r.id).state, cls, text });
    failed.forEach((r) => { const x = outcome.get(r.id); line(r, "pw-danger", x.text || codeText(x.code)); });
    pending.forEach((r) => {
      const why = outcome.get(r.id).code ? codeText(outcome.get(r.id).code) : stopText;
      line(r, "pw-muted", t("Office_BatchResultPending") + (why ? " (" + why + ")" : ""));
    });
    ok.forEach((r) => line(r, "pw-muted", t("Office_BatchResultOk")));
    showOutcome(label, summary, lines, { anchor: ctx.anchor || $("ordersBottomBar"), returnTo: ctx.wrap, from });
  }

  function statusMenu(btn) {
    if (btn.classList.contains("is-open")) { closePopover(); return; }
    const item = (label, list, action, o) => {
      if (!list.length) return null;
      const n = o.count || list.length;
      const b = popItem(label, { count: n < rows.length ? n : undefined, onClick: () => { closePopover(); run(action, label, list, Object.assign({ ask: true }, o)); } });
      b.dataset.batch = action;
      b.disabled = action === "duplicate" && unreadable;
      if (o.danger) b.classList.add("pw-ico-danger");
      return b;
    };
    const deletable = rows.filter((r) => r.status !== "draft");
    openMenu(btn, [
      item(t("Btn_Complete"), rows.filter(open), "complete", { group: "complete", ask: false }),
      item(t("Btn_Reopen"), rows.filter((r) => r.status === "done"), "reopen", { group: "reopen" }),
      item(t("Batch_Duplicate"), rows, "duplicate", {}),
      popSep(),
      item(t("Btn_CancelOrder"), rows.filter((r) => r.status !== "cancelled"), "cancel", { group: "cancel_delete", danger: true }),
      item(t("Office_BatchDeleteDrafts"), rows.filter((r) => r.status === "draft"), "delete-drafts", { danger: true }),
      item(t("Btn_SoftDelete"), deletable.length ? rows : [], "soft-delete", { group: "cancel_delete", danger: true, count: deletable.length })
    ].filter(Boolean), { minWidth: 200, alignRight: true, label: t("Office_BatchStatusTip") });
  }

  let drawn = "";
  function render(ids) {
    const picked = new Set(ids);
    rows = picked.size >= 2 ? allRows().filter((r) => picked.has(r.id)) : [];
    const show = rows.length >= 2;
    // A reload that changes nothing here must not replace a button under the pointer; run() looks the revisions up again.
    const now = JSON.stringify([rows.map((r) => [r.id, r.status]), busy, behind(), ctx.locked()]);
    if (show && now === drawn) return;
    drawn = show ? now : "";
    bar.classList.toggle("hidden", !show);
    if (ctx.left) ctx.left.classList.toggle("is-compact-for-batch", show);
    const focused = bar.contains(document.activeElement) ? document.activeElement.id : "";
    clear(bar);
    if (!show) return;
    const count = el("span", "orders-batch-count num", t("Batch_SelectedCountFormat", rows.length));
    count.setAttribute("role", "status");
    bar.appendChild(count);
    const mk = (id, cls, iconName, label, tip, list, act, popup) => {
      const b = el("button", "btn adaptive-btn" + cls);
      b.type = "button";
      b.id = id;
      b.dataset.tip = !busy && behind() ? t("Office_Loading") : tip;
      b.setAttribute("aria-label", label);
      if (popup) {
        b.dataset.popTrigger = "1";
        b.setAttribute("aria-haspopup", "true");
        b.setAttribute("aria-expanded", "false");
      }
      const icon = el("span", "btn-ico");
      icon.appendChild(ico(iconName, 14, 1.6));
      b.appendChild(icon);
      b.appendChild(el("span", "btn-txt", label));
      b.disabled = busy || behind() || !list.length || ctx.locked();
      b.addEventListener("click", (e) => { e.stopPropagation(); act(b); });
      bar.appendChild(b);
    };
    const drafts = rows.filter((r) => r.status === "draft");
    const live = rows.filter(editable);
    mk("ordBatchPublishBtn", " btn-primary", "send-16", t("Btn_Publish"), t("Office_BatchPublishTip"), drafts, () => run("publish", t("Btn_Publish"), drafts, {}));
    mk("ordBatchPerformerBtn", "", "user-16", t("Office_BatchPerformer"), t("Office_BatchPerformerTip"), live, (b) => openPicker(b, performerOptions(ctx.rows && ctx.rows()), {
      alignRight: true, label: t("Office_BatchPerformerTip"),
      onPick: (x) => run("patch-fields", t("Office_BatchPerformer"), live, {
        ask: true, group: "edit", message: t(live.some(published) ? "Office_BatchPerformerPublishedConfirm" : "Office_BatchPerformerConfirm", x.label, live.length), fields: { performer_username: x.value, performer_display_name: x.label }
      })
    }), true);
    mk("ordBatchPrinterBtn", "", "pen-16", t("Batch_ChangePrinter"), t("Office_BatchPrinterTip"), live, (b) => openPicker(b, activePrinters().map((p) => ({ value: p.id, label: printerLabel(p), name: p.name })), {
      alignRight: true, label: t("Office_BatchPrinterTip"),
      onPick: (x) => run("change-printer", t("Batch_ChangePrinter"), live, {
        ask: true, group: "change_printer", message: t("Office_BatchChangePrinterConfirm", x.name, live.length), fields: { printer_id: x.value }
      })
    }), true);
    mk("ordBatchStateBtn", "", "list-16", t("Col_Status"), t("Office_BatchStatusTip"), rows, statusMenu, true);
    const x = el("button", "btn-icon");
    x.type = "button";
    x.id = "ordBatchClearBtn";
    x.disabled = busy;
    x.dataset.tip = t("Office_BatchClearTip", rows.length);
    x.setAttribute("aria-label", x.dataset.tip);
    x.appendChild(ico("x", 14, 2));
    x.addEventListener("click", () => { table.select([], null); ctx.wrap.focus({ preventScroll: true }); });
    bar.appendChild(x);
    if (focused) bar.querySelector("#" + focused).focus(); // another view may show the same bar
  }

  // Duplicate batches without a known result (spec item 13). pending: Core sends the same bytes again after the next reconnect.
  // uncertain: Core stopped, the user checks the list and drops the batch.
  let unreadable = false; // Core cannot read its list, so it refuses to duplicate anything
  async function syncDuplicates() {
    const res = await call("GET", API.duplicatesPending);
    unreadable = res.data.error_code === "duplicate_pending_unreadable";
    setNotice("dup-unreadable", unreadable ? { tab: "orders", danger: true, text: errorText(res), actions: [[t("Update_Retry"), syncDuplicates]] } : null);
    if (!res.ok) return null;
    showDuplicates(res.data.batches);
    return res.data.batches;
  }
  // Core sent waiting batches again: {succeeded, failed, last_error}. A batch that failed for now stays in the list with its reason.
  async function replayed(d) {
    const [ok, failed] = [d.succeeded || [], d.failed || []];
    const before = waiting;
    const left = await syncDuplicates();
    const refused = !failed.length && d.last_error && left && (!left.length || left.length < before); // the whole batch was dropped
    if (failed.length || refused) {
      setNotice("dup-result", {
        tab: "orders", danger: true, text: refused ? t("Office_DupRefused") : t("Office_DupReplayed", ok.length, failed.length),
        detail: refused ? codeText(d.last_error) : failed.map((f) => (f.code || codesOf([f.id])) + ": " + codeText(f.error_code)).join(" \u00b7 "),
        actions: [[t("Btn_Close"), () => setNotice("dup-result", null)]]
      });
    } else if (ok.length) showToast(t("Office_DupReplayed", ok.length, 0));
  }
  function codesOf(ids) {
    const codes = new Map(allRows().map((r) => [r.id, r.code]));
    return ids.slice(0, 5).map((id) => codes.get(id) || "#" + id).join(", ") + (ids.length > 5 ? " +" + (ids.length - 5) : "");
  }
  let waiting = 0; // batches in the list, pending and uncertain
  let dupKeys = [];
  const detailOf = (list) => [fmtDateTime(Math.min(...list.map((b) => b.created_at_ms))), codesOf(list.flatMap((b) => b.source_order_ids || []))]
    .concat(Array.from(new Set(list.map((b) => b.last_error).filter(Boolean)), codeText)).join(" \u00b7 ");
  // The pending ones need nothing from the user, so they share a line; each uncertain one is checked on its own.
  function showDuplicates(batches) {
    waiting = batches.length;
    const open = batches.filter((b) => b.status === "uncertain").map((b) => "dup-" + b.batch_op_id);
    dupKeys.filter((key) => open.indexOf(key) < 0).forEach((key) => setNotice(key, null));
    const pending = batches.filter((b) => b.status !== "uncertain");
    setNotice("dup-pending", pending.length ? { tab: "orders", text: t("Office_DupPending", pending.length), detail: detailOf(pending) } : null);
    dupKeys = batches.filter((b) => b.status === "uncertain").map((b) => {
      setNotice("dup-" + b.batch_op_id, {
        tab: "orders", danger: true, text: t("Msg_DuplicatePendingUncertain"), detail: detailOf([b]),
        actions: [[t("Batch_AcknowledgeUncertainDup"), async () => {
          if (!(await requestConfirm({ message: t("Batch_AcknowledgeUncertainDup") + "?" }))) return;
          const res = await call("POST", API.duplicatesAcknowledge, { batch_op_id: b.batch_op_id });
          if (res.ok) showDuplicates(res.data.batches);
          else { showToast(errorText(res)); syncDuplicates(); }
        }]]
      });
      return "dup-" + b.batch_op_id;
    });
  }

  return { render, syncDuplicates, replayed, duplicateOne };
}
