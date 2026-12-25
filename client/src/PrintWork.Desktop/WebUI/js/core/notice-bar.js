// Lines between the toolbar and the view for states the user must not miss: lost links, partial data, alerts, unsaved input.
import { $, el, t } from "./store.js";

<<<<<<< HEAD
// One line per key; null takes it away. o: {text, detail, tab (route id of the only view that shows it, default all), danger, actions: [[label, onClick], ...]}
=======
// The host is only 30vh high: what cannot wait stands first.
const FIRST = ["alerts", "stream", "nas"];
const rank = (key) => (FIRST.indexOf(key) < 0 ? FIRST.length : FIRST.indexOf(key));

// One line per key; null takes it away. o: {text, detail, tab ("orders" or "calendar", default both), danger, actions: [[label, onClick], ...]}
>>>>>>> feat/client-v2-lat3a
export function setNotice(key, o) {
  const host = $("pwNotices");
  const old = host.querySelector('[data-notice="' + key + '"]');
  if (!o) {
    if (!old) return;
    const hadFocus = old.contains(document.activeElement);
    old.remove();
    const next = hadFocus && document.querySelector('#mainPane > section:not(.hidden) [tabindex="0"]');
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
  if (old) old.replaceWith(line);
  else host.insertBefore(line, Array.from(host.children).find((n) => rank(n.dataset.notice) > rank(key)) || null);
}

// A set that was cut off or is out of step with the server must not pass for all of it. set: {complete, truncated}
export function partialNotice(tab, set, reload) {
  const text = tab === "calendar" ? t(set.truncated ? "Office_CalendarTruncated" : "Office_CalendarUnsynced") : t(set.truncated ? "Office_DataTruncated" : "Office_DataUnsynced");
  setNotice(tab + "-partial", set.complete ? null : { tab, text, actions: [[t("Office_Reload"), reload]] });
}
