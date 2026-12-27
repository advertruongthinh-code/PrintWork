// Lines between the toolbar and the view for states the user must not miss: lost links, partial data, alerts, unsaved input.
import { $, el, t } from "./store.js";

// The host is only 30vh high: what cannot wait stands first.
const FIRST = ["alerts", "kanban-hidden", "new-orders", "stream", "nas", "outbox-locked"];
const rank = (key) => (FIRST.indexOf(key) < 0 ? FIRST.length : FIRST.indexOf(key));

// One line per key; null takes it away. o: {text, detail, tab (route id of the only view that shows it, default all), danger, actions: [[label, onClick], ...]}
export function setNotice(key, o) {
  const host = $("pwNotices");
  const old = host.querySelector('[data-notice="' + key + '"]');
  if (!o) {
    if (!old) return;
    const hadFocus = old.contains(document.activeElement);
    old.remove();
    // On to the next line, or to the view that is open.
    const next = hadFocus && [host.querySelector("button"), document.querySelector('#mainPane > section:not(.hidden) [tabindex="0"]'), $("calMonthBtn")].find((n) => n && n.offsetParent);
    if (next) next.focus({ preventScroll: true });
    return;
  }
  const line = el("div", "pw-notice" + (o.danger ? " is-danger" : ""));
  line.dataset.notice = key;
  if (o.tab) line.dataset.for = o.tab;
  const text = el("div", "pw-grow");
  text.appendChild(el("div", null, o.text));
  if (o.detail) text.appendChild(el("div", "pw-muted", o.detail));
  line.appendChild(text);
  (o.actions || []).forEach(([label, onClick]) => {
    const b = el("button", "btn", label);
    b.type = "button";
    b.addEventListener("click", onClick);
    line.appendChild(b);
  });
  const at = old ? Array.from(old.querySelectorAll("button")).indexOf(document.activeElement) : -1;
  if (old) old.replaceWith(line);
  else host.insertBefore(line, Array.from(host.children).find((n) => rank(n.dataset.notice) > rank(key)) || null);
  if (at >= 0 && line.querySelectorAll("button")[at]) line.querySelectorAll("button")[at].focus({ preventScroll: true });
}

// A set that was cut off or is out of step with the server must not pass for all of it. set: {complete, truncated}
export function partialNotice(tab, set, reload) {
  const text = tab === "calendar" ? t(set.truncated ? "Office_CalendarTruncated" : "Office_CalendarUnsynced") : t(set.truncated ? "Office_DataTruncated" : "Office_DataUnsynced");
  setNotice(tab + "-partial", set.complete ? null : { tab, text, actions: [[t("Office_Reload"), reload]] });
}
