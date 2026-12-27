// Delivery to the workshop (ADR #211): how far an order came at the workshop, as pills in the table and as a block in the detail panel.
// "Received" is what the PC says; only "seen" stands for a person.
import { t, el, fmtDateTime } from "../core/store.js";

const STATES = {
  waiting_device: ["badge-sync", "Delivery_StateWaitingDevice"],
  sent: ["badge-draft", "Delivery_StateSent"],
  received: ["badge-ready", "Delivery_StateReceivedMachine"],
  seen: ["badge-done", "Delivery_StateSeen"]
};
export const DELIVERY_ORDER = Object.keys(STATES);
const WAVE_REASONS = {
  file_replaced: "Delivery_WaveReasonFileReplaced", printer_changed: "Delivery_WaveReasonPrinterChanged", reopened: "Delivery_WaveReasonReopened",
  spec_changed: "Delivery_WaveReasonSpecChanged", reassigned: "Delivery_WaveReasonReassigned"
};

const stateOf = (state) => STATES[state] || STATES.sent;
export const summaryText = (s) => (s.aggregate_state === "received" ? t("Delivery_StateReceivedMachineCount", s.received_device_count, s.target_device_count) : t(stateOf(s.aggregate_state)[1]));

function pills(state, text, offline, cls) {
  const box = el("span", (cls ? cls + " " : "") + "dv-pills");
  const b = el("span", "badge " + stateOf(state)[0]);
  b.appendChild(el("span", "badge-dot"));
  b.appendChild(el("span", null, text));
  box.appendChild(b);
  if (offline && state === "seen") {
    const late = el("span", "badge badge-draft");
    late.appendChild(el("span", null, t("Delivery_SeenQueuedOffline")));
    box.appendChild(late);
  }
  return box;
}
export const summaryPills = (s, cls) => pills(s.aggregate_state, summaryText(s), s.seen_queued_offline, cls);

function line(label, value) {
  const r = el("div", "prop-row");
  r.appendChild(el("span", "prop-label", label));
  r.appendChild(value);
  return r;
}
const NOTES = { waiting_device: (who) => t("Delivery_WaitingNote", who), received: () => t("Delivery_ReceivedMachineNote"), seen: (who, s) => (s.seen_queued_offline ? t("Delivery_SeenOfflineNote") : "") };

// The block of an office detail; null when the server tells nothing about deliveries or has none for this order.
export function deliveryBlock(detail) {
  const s = detail.delivery_summary;
  if (!s) return null;
  const ord = detail.order;
  const waiting = s.aggregate_state === "waiting_device";
  const who = (user) => (user === ord.performer_username && ord.performer_display_name) || user;
  const box = el("section", "rp-delivery");
  box.setAttribute("aria-label", t("Col_Delivery"));
  box.appendChild(line(t("Col_Delivery"), summaryPills(s, "prop-val-static")));
  const note = NOTES[s.aggregate_state] && NOTES[s.aggregate_state](who(ord.performer_username), s);
  if (note) box.appendChild(el("div", "dv-note", note));
  if (s.sent_at) {
    const at = fmtDateTime(s.sent_at);
    box.appendChild(line(t(waiting ? "Delivery_WaitingSinceLabel" : "Delivery_SentAtLabel"), el("span", "prop-val-static num", s.delivery_seq > 1 ? t("Delivery_SentAtWave", at, s.delivery_seq) : at)));
  }
  if (s.delivery_seq > 1) box.appendChild(el("div", "dv-note", t(WAVE_REASONS[s.wave_reason] || "Delivery_WaveReasonGeneric")));

  const list = el("div", "rp-hist-list");
  list.setAttribute("role", "list");
  list.setAttribute("aria-label", t("Delivery_DevicesAriaLabel"));
  const item = (text) => {
    const n = el("div", "rp-hist-item", text);
    n.setAttribute("role", "listitem");
    list.appendChild(n);
    return n;
  };
  (detail.deliveries || []).forEach((d) => {
    const n = item();
    const head = el("div", "dv-line");
    const pc = el("span", "dv-pc", d.device_id);
    pc.title = d.device_id;
    head.appendChild(pc);
    head.appendChild(pills(d.state, t(stateOf(d.state)[1]), d.seen_queued_offline));
    n.appendChild(head);
    const text = d.state === "seen" ? t("Delivery_DeviceSeenAt", who(d.performer_username), fmtDateTime(d.seen_at))
      : d.state === "received" ? t("Delivery_DeviceReceivedAt", fmtDateTime(d.received_at))
      : t(ord.status === "done" ? "Delivery_DeviceDoneNoNeed" : "Delivery_DeviceNotReceived");
    n.appendChild(el("div", "dv-sub num", text));
  });
  // Seen before the upgrade or from a PC without a usable name: the PCs above keep their own state.
  if (s.aggregate_state === "seen" && !s.seen_device_count) {
    const n = item(t("Delivery_LegacySeenAt", fmtDateTime(ord.seen_at)));
    n.classList.add("num");
    n.appendChild(el("div", "dv-sub", t("Delivery_SeenDeviceUnknown")));
  }
  if (list.childNodes.length) box.appendChild(list);
  return box;
}
