// Shared overlay layer of the Office shell: #sharedPopover, #pwConfirmModal with REASON_GROUPS, toast and tooltip.
import { $, el, ico, clear, t } from "./store.js";

// Reason codes per action, docs/domain.md (same groups as the approved mockup).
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
  complete: ["late_completion_cover", "data_entry_correction"],
  reopen: ["print_defect_reprint", "customer_file_updated", "data_entry_correction"],
  cancel_delete: ["customer_cancelled", "duplicate_order", "data_entry_correction"]
};
export const hasValidCustomReason = (text) => (String(text || "").trim().match(/[\p{L}\p{N}]/gu) || []).length >= 5;

// ---------- Popover ----------
let popAnchor = null;
let popOnClose = null;
export function closePopover() {
  const pop = $("sharedPopover");
  if (!pop || !pop.classList.contains("open")) return;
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
  if (o.focus) setTimeout(() => { if (pop.contains(document.activeElement)) return; const n = pop.querySelector(".pop-item.active") || focusables(pop)[0]; if (n) n.focus(); }, 0);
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
export function showToast(msg) {
  const box = $("pwToast");
  $("toastMsg").textContent = msg;
  box.classList.add("show");
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => box.classList.remove("show"), 2600);
}

// ---------- Tooltip (data-tip, data-kbd) ----------
export function initTooltips() {
  const tip = $("pwTooltip");
  let timer = 0;
  let target = null;
  const hide = () => { clearTimeout(timer); target = null; tip.style.setProperty("display", "none"); };
  document.addEventListener("mouseover", (e) => {
    const n = e.target.closest ? e.target.closest("[data-tip]") : null;
    if (n === target) return;
    hide();
    if (!n || n.closest(".popover")) return;
    target = n;
    timer = setTimeout(() => {
      clear(tip);
      tip.appendChild(document.createTextNode(n.dataset.tip));
      if (n.dataset.kbd) tip.appendChild(el("kbd", null, n.dataset.kbd));
      tip.style.setProperty("display", "block");
      const r = n.getBoundingClientRect();
      const w = tip.offsetWidth;
      tip.style.setProperty("left", Math.max(6, Math.min(window.innerWidth - w - 6, r.left + r.width / 2 - w / 2)) + "px");
      tip.style.setProperty("top", (r.bottom + 6 + tip.offsetHeight > window.innerHeight ? r.top - tip.offsetHeight - 6 : r.bottom + 6) + "px");
    }, 450);
  });
  document.addEventListener("mousedown", hide, true);
  document.addEventListener("scroll", hide, true);
}

// ---------- Confirm modal ----------
// cfg: {message, danger, reasonGroup, requireReason}. Resolves {reason_code, reason_text} or null when cancelled.
// One dialog at a time: a second question waits for the answer to the first.
let asked = Promise.resolve();
export function requestConfirm(cfg) {
  asked = asked.then(() => ask(cfg));
  return asked;
}
function ask(cfg) {
  return new Promise((resolve) => {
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
        })), { minWidth: pickBtn.offsetWidth, focus: true });
      });
      bar.appendChild(pickBtn);
      bar.appendChild(input);
      bar.appendChild(err);
    }
    const btns = el("div", "confirm-btns");
    const esc = el("button", "btn pw-btn-w92", t("Cert_CancelEsc"));
    esc.type = "button";
    const ok = el("button", "btn pw-btn-w124 " + (cfg.danger ? "btn-danger" : "btn-primary"), t("Office_ConfirmEnter"));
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
      if (!cfg.requireReason) return done({ reason_code: null, reason_text: null });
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
    ok.addEventListener("click", submit);
    esc.addEventListener("click", () => done(null));
    bar.addEventListener("keydown", (e) => {
      if (e.key === "Enter" && e.target !== esc && e.target !== pickBtn) { e.preventDefault(); submit(); }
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
