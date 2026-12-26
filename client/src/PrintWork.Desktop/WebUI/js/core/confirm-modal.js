// Shared overlay layer of the Office shell: #sharedPopover, #pwConfirmModal with REASON_GROUPS, toast and tooltip.
import { $, el, ico, clear, t } from "./store.js";

// Reason codes per action, docs/domain.md (same groups and order as the approved mockup: the first one is preselected).
// Literal keys so the compat gate can check each one against Strings.resx.
export const REASON_LABEL = {
  manager_override: () => t("Reason_manager_override"),
  customer_file_updated: () => t("Reason_customer_file_updated"),
  print_defect_reprint: () => t("Reason_print_defect_reprint"),
  printer_maintenance_switch: () => t("Reason_printer_maintenance_switch"),
  printer_load_balance: () => t("Reason_printer_load_balance"),
  customer_cancelled: () => t("Reason_customer_cancelled"),
  duplicate_order: () => t("Reason_duplicate_order"),
  data_entry_correction: () => t("Reason_data_entry_correction"),
  late_completion_cover: () => t("Reason_late_completion_cover"),
  custom: () => t("Reason_custom")
};
const reasonText = (code) => (REASON_LABEL[code] ? REASON_LABEL[code]() : code);
export const REASON_GROUPS = {
  edit: ["customer_file_updated", "print_defect_reprint", "printer_maintenance_switch", "printer_load_balance", "data_entry_correction"],
  replace_file: ["customer_file_updated", "print_defect_reprint", "data_entry_correction"],
  change_printer: ["printer_maintenance_switch", "printer_load_balance", "data_entry_correction"],
  complete: ["data_entry_correction", "late_completion_cover"],
  reopen: ["customer_file_updated", "print_defect_reprint", "data_entry_correction"],
  cancel_delete: ["data_entry_correction", "customer_cancelled", "duplicate_order"]
};
export const hasValidCustomReason = (text) => (String(text || "").trim().match(/[\p{L}\p{N}]/gu) || []).length >= 5;

// ---------- Popover ----------
let popAnchor = null;
let popOnClose = null;
let popFocus = 0;
export function closePopover() {
  const pop = $("sharedPopover");
  if (!pop || !pop.classList.contains("open")) return;
  clearTimeout(popFocus); // on a busy PC it would fire into the next popover and take the caret from the field being typed in
  pop.classList.remove("open");
  clear(pop);
  pop.style.removeProperty("width");
  pop.style.removeProperty("min-width");
  if (popAnchor) popAnchor.classList.remove("is-open", "active");
  popAnchor = null;
  const cb = popOnClose;
  popOnClose = null;
  if (cb) cb();
}
const focusables = (root) => Array.from(root.querySelectorAll("button, input, select, textarea")).filter((n) => !n.disabled && n.offsetParent !== null);
// Keyboard inside a popover: arrows move between items, Esc returns to the control that opened it.
document.addEventListener("keydown", (e) => {
  const pop = $("sharedPopover");
  if (!pop || !pop.classList.contains("open") || !pop.contains(e.target)) return;
  if (e.key === "Escape") {
    const anchor = popAnchor;
    e.preventDefault();
    e.stopPropagation();
    closePopover();
    if (anchor && anchor.isConnected) anchor.focus();
  } else if ((e.key === "ArrowDown" || e.key === "ArrowUp") && e.target.tagName === "BUTTON") {
    const items = focusables(pop).filter((n) => n.tagName === "BUTTON");
    const next = items[(items.indexOf(e.target) + (e.key === "ArrowDown" ? 1 : -1) + items.length) % items.length];
    e.preventDefault();
    next.focus();
  }
});
// content: Node or Node[]; place(pop) may reposition after layout; focus: true moves focus to the active item.
export function openPopover(anchor, content, opts) {
  const o = opts || {};
  closePopover();
  const pop = $("sharedPopover");
  (Array.isArray(content) ? content : [content]).forEach((n) => pop.appendChild(n));
  if (o.minWidth) pop.style.setProperty("min-width", o.minWidth + "px");
  pop.classList.add("open");
  popAnchor = anchor;
  popOnClose = o.onClose || null;
  // On a busy PC the timer can fire after the user already went to a field of the popover.
  if (o.focus) popFocus = setTimeout(() => { if (pop.contains(document.activeElement)) return; const n = pop.querySelector(".pop-item.active") || focusables(pop)[0]; if (n) n.focus(); }, 0);
  if (anchor && o.markAnchor !== false) anchor.classList.add("is-open");
  if (o.place) {
    o.place(pop);
    return pop;
  }
  const r = anchor.getBoundingClientRect();
  const pw = pop.offsetWidth || 220;
  const ph = pop.offsetHeight || 200;
  let left = o.alignRight ? r.right - pw : r.left;
  let top = r.bottom + 6;
  left = Math.max(8, Math.min(left, window.innerWidth - pw - 8));
  if (top + ph > window.innerHeight - 8) top = Math.max(8, r.top - ph - 6);
  pop.style.setProperty("left", left + "px");
  pop.style.setProperty("top", top + "px");
  return pop;
}
export const popoverOpen = () => $("sharedPopover").classList.contains("open");
export function popTitle(text) {
  return el("div", "pop-title", text);
}
export function popItem(label, opts) {
  const o = opts || {};
  const b = el("button", "pop-item" + (o.active ? " active" : ""));
  b.type = "button";
  if (o.active) b.setAttribute("aria-current", "true");
  const left = el("span", o.desc ? "pop-item-stack" : null);
  left.appendChild(el("span", null, label));
  if (o.desc) left.appendChild(el("span", "pop-item-desc", o.desc));
  b.appendChild(left);
  if (o.count !== undefined) b.appendChild(el("span", "num pop-item-count", String(o.count)));
  if (o.onClick) b.addEventListener("click", (e) => { e.stopPropagation(); o.onClick(); });
  return b;
}
export const popSep = () => el("div", "pop-sep");

document.addEventListener("mousedown", (e) => {
  const pop = $("sharedPopover");
  if (!pop || !pop.classList.contains("open")) return;
  if (pop.contains(e.target) || (popAnchor && popAnchor.contains(e.target))) return;
  if (e.target.closest && e.target.closest("#pwWin11Cal")) return;
  closePopover();
});

// ---------- Toast ----------
let toastTimer = 0;
function toastFor(ms) {
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { if ($("pwToast").matches(":hover, :focus-within")) toastFor(400); else $("pwToast").classList.remove("show"); }, ms);
}
// Whoever walks to its button with Tab gets the time to arrive.
document.addEventListener("keydown", (e) => { if (e.key === "Tab" && $("pwToast").matches(".show.has-btn")) toastFor(3200); });
// askAgain: puts the button "ask again" in the toast, which then stays while the pointer or the focus is on it.
export function showToast(msg, askAgain) {
  const box = $("pwToast");
  const btn = $("toastAskBtn");
  $("toastMsg").textContent = msg;
  btn.onclick = askAgain || null;
  btn.classList.toggle("hidden", !askAgain);
  box.classList.toggle("has-btn", Boolean(askAgain));
  box.classList.add("show");
  toastFor(3200);
}

// ---------- Tooltip (data-tip, data-kbd) ----------
export function initTooltips() {
  const tip = $("pwTooltip");
  let target = null;
  const hide = () => { target = null; tip.style.setProperty("display", "none"); };
  // An open menu or calendar silences the tips of everything outside it, and the open sidebar those of a label that shows in full.
  const silent = (n) => {
    if (!n || !n.dataset.tip || !n.offsetWidth) return true;
    if ([$("sharedPopover"), $("pwWin11Cal")].some((p) => p.classList.contains("open") && !p.contains(n))) return true;
    const label = n.closest("#mainNav") && !$("pwSidebar").classList.contains("collapsed") && n.querySelector(".sb-txt");
    return Boolean(label) && label.scrollWidth <= label.clientWidth + 1;
  };
  const show = (n) => {
    if (silent(n)) { hide(); return; }
    target = n;
    clear(tip).appendChild(document.createTextNode(n.dataset.tip));
    if (n.dataset.kbd) tip.appendChild(el("kbd", null, n.dataset.kbd));
    tip.style.setProperty("display", "block");
    const r = n.getBoundingClientRect();
    const w = tip.offsetWidth;
    tip.style.setProperty("left", Math.max(8, Math.min(window.innerWidth - w - 8, r.left + r.width / 2 - w / 2)) + "px");
    tip.style.setProperty("top", (r.bottom + 6 + tip.offsetHeight > window.innerHeight - 8 ? r.top - tip.offsetHeight - 6 : r.bottom + 6) + "px");
  };
  const refresh = () => show(Array.from(document.querySelectorAll("[data-tip]:hover")).pop());
  document.addEventListener("mouseover", (e) => show(e.target.closest ? e.target.closest("[data-tip]") : null));
  document.documentElement.addEventListener("mouseleave", hide);
  window.addEventListener("blur", hide);
  document.addEventListener("scroll", hide, true);
  document.addEventListener("click", () => { if (target) requestAnimationFrame(refresh); }, true); // capture: menu buttons stop the click
  // Ctrl+B and late answers change the tip under a pointer that stands still.
  new MutationObserver((list) => { if (target && list.some((m) => m.target === target)) show(target); }).observe(document.body, { attributes: true, subtree: true, attributeFilter: ["data-tip"] });
}

// ---------- Confirm modal ----------
// The question before an action. what: the code of one order, or how many orders of a batch.
// open, for soft-delete: whether that order, or how many of the batch, are not cancelled yet and so are cancelled first.
const ASK_ONE = {
  complete: () => t("Office_AskCompleteFormat", 1),
  reopen: (code) => t("Office_AskReopenFormat", code),
  cancel: (code) => t("Office_AskCancelFormat", code),
  delete: (code) => t("Office_AskDeleteDraftFormat", code),
  "soft-delete": (code, open) => (open ? t("Office_AskSoftDeleteOpenFormat", code) : t("Office_AskSoftDeleteFormat", code)),
  duplicate: (code) => t("Office_AskDuplicateFormat", code)
};
const ASK_BATCH = {
  complete: (n) => t("Office_AskCompleteFormat", n),
  reopen: (n) => t("Office_AskReopenManyFormat", n),
  cancel: (n) => t("Office_AskCancelManyFormat", n),
  "delete-drafts": (n) => t("Office_AskDeleteDraftsFormat", n),
  "soft-delete": (n, open) => (open ? t("Office_AskSoftDeleteManyOpenFormat", n, open) : t("Office_AskSoftDeleteManyFormat", n)),
  duplicate: (n) => t("Office_AskDuplicateManyFormat", n)
};
export const askText = (action, what, open) => (typeof what === "number" ? ASK_BATCH : ASK_ONE)[action](what, open);

// cfg: {message, okLabel, danger, reasonGroup, requireReason, suppress}. Resolves {reason_code, reason_text} or null when cancelled;
// with suppress also {suppress}: "do not ask again" was ticked.
// One dialog at a time: a second question waits for the answer to the first.
let asked = Promise.resolve();
const DOUBLE_MS = 500;
let lastEnter = -DOUBLE_MS;
document.addEventListener("keydown", (e) => { if (e.key === "Enter") lastEnter = e.timeStamp; }, true);
export function requestConfirm(cfg) {
  asked = asked.then(() => ask(cfg));
  return asked;
}
function ask(cfg) {
  return new Promise((resolve) => {
    const before = lastEnter; // may be the first half of a double Enter, whose second half has not read this question
    closePopover();
    const modal = $("pwConfirmModal");
    const card = clear($("pwConfirmCard"));
    const bar = el("div", "confirm-bar" + (cfg.danger ? " danger" : ""));
    bar.tabIndex = -1;
    const msg = el("div", "confirm-bar-msg", cfg.message);
    msg.id = "pwConfirmMsg";
    bar.appendChild(msg);
    const codes = REASON_GROUPS[cfg.reasonGroup] || [];
    let picked = codes[0] || "custom";
    let pickBtn = null;
    let input = null;
    let err = null;
    if (cfg.requireReason) {
      pickBtn = el("button", "pw-cell-pick confirm-reason-pick");
      pickBtn.type = "button";
      pickBtn.dataset.popTrigger = "1";
      pickBtn.setAttribute("aria-haspopup", "true");
      pickBtn.setAttribute("aria-label", t("Dialog_ReasonCode"));
      pickBtn.setAttribute("aria-describedby", "pwConfirmReason");
      const val = el("span", "pw-cell-pick-val");
      const valText = el("span", null, reasonText(picked));
      valText.id = "pwConfirmReason";
      val.appendChild(valText);
      const chev = el("span", "pw-cell-pick-ico");
      chev.appendChild(ico("chevron-down", 12));
      pickBtn.appendChild(val);
      pickBtn.appendChild(chev);
      input = el("input", "confirm-reason-input" + (picked === "custom" ? "" : " hidden"));
      input.type = "text";
      input.placeholder = t("InlineConfirm_ReasonPlaceholder");
      input.setAttribute("aria-label", t("Dialog_ReasonText"));
      err = el("div", "confirm-reason-err hidden", t("Dialog_ReasonRequired"));
      err.setAttribute("role", "alert");
      pickBtn.addEventListener("click", (e) => {
        e.stopPropagation();
        if (popoverOpen()) { closePopover(); return; }
        openPopover(pickBtn, codes.concat(["custom"]).map((code) => popItem(reasonText(code), {
          active: code === picked,
          onClick: () => {
            picked = code;
            valText.textContent = reasonText(code);
            input.classList.toggle("hidden", code !== "custom");
            closePopover();
            (code === "custom" ? input : pickBtn).focus();
          }
        })), { minWidth: pickBtn.offsetWidth, focus: true }).querySelector(".pop-item.active").appendChild(ico("check", 13, 2));
      });
      bar.appendChild(pickBtn);
      bar.appendChild(input);
      bar.appendChild(err);
    }
    let quiet = null;
    if (cfg.suppress) {
      const row = el("div", "confirm-suppress-row");
      const label = el("label", "confirm-check-label");
      quiet = el("input");
      quiet.type = "checkbox";
      label.appendChild(quiet);
      label.appendChild(el("span", null, t("Kanban_DontAsk")));
      row.appendChild(label);
      bar.appendChild(row);
    }
    const btns = el("div", "confirm-btns");
    const esc = el("button", "btn pw-btn-w92", t("Cert_CancelEsc"));
    esc.type = "button";
    const ok = el("button", "btn pw-btn-w124 " + (cfg.danger ? "btn-danger" : "btn-primary"), cfg.okLabel || t("Office_ConfirmEnter"));
    ok.type = "button";
    btns.appendChild(esc);
    btns.appendChild(ok);
    bar.appendChild(btns);
    card.appendChild(bar);
    modal.classList.remove("hidden");
    const prevFocus = document.activeElement;
    const done = (result) => {
      closePopover();
      modal.classList.add("hidden");
      clear(card);
      modal.removeEventListener("mousedown", onBackdrop);
      if (prevFocus && prevFocus.isConnected && prevFocus.focus) prevFocus.focus();
      resolve(result);
    };
    const submit = () => {
      if (!cfg.requireReason) return done({ reason_code: null, reason_text: null, suppress: Boolean(quiet && quiet.checked) });
      if (picked !== "custom") return done({ reason_code: picked, reason_text: null });
      if (!hasValidCustomReason(input.value)) {
        err.classList.remove("hidden");
        input.classList.add("is-invalid");
        input.focus();
        return undefined;
      }
      return done({ reason_code: "custom", reason_text: input.value.trim() });
    };
    const onBackdrop = (e) => {
      if (e.target !== modal) return;
      if (e.detail > 1) e.preventDefault(); // the second half of the double click that opened the question: keep the focus too
      else done(null);
    };
    modal.addEventListener("mousedown", onBackdrop);
    ok.addEventListener("click", (e) => { if (e.detail < 2) submit(); }); // the second half of a double click has not read it either
    esc.addEventListener("click", () => done(null));
    bar.addEventListener("keydown", (e) => {
      if (e.key === "Enter" && (e.repeat || e.timeStamp - before < DOUBLE_MS)) e.preventDefault(); // still held, or pressed twice, on the button that opened the question: not an answer
      else if (e.key === "Enter" && e.target !== esc) { e.preventDefault(); submit(); }
      else if (e.key === "Escape") {
        e.preventDefault();
        e.stopPropagation();
        if (popoverOpen()) closePopover(); else done(null);
      } else if (e.key === "Tab") {
        // The dialog is modal: focus cycles inside it.
        const items = focusables(bar);
        const last = items[items.length - 1];
        if (e.shiftKey && (e.target === items[0] || e.target === bar)) { e.preventDefault(); last.focus(); }
        else if (!e.shiftKey && e.target === last) { e.preventDefault(); items[0].focus(); }
      }
    });
    setTimeout(() => (pickBtn || bar).focus(), 0);
  });
}
