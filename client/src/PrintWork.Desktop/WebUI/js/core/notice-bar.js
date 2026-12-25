// Lines between the toolbar and the view for states the user must not miss: lost links, partial data, alerts, unsaved input.
import { $, el } from "./store.js";

// One line per key; null takes it away. o: {text, detail, tab ("orders" or "calendar", default both), danger, actions: [[label, onClick], ...]}
export function setNotice(key, o) {
  const host = $("pwNotices");
  const old = host.querySelector('[data-notice="' + key + '"]');
  if (!o) {
    if (!old) return;
    const hadFocus = old.contains(document.activeElement);
    old.remove();
    if (hadFocus) $("ordersTableWrap").focus({ preventScroll: true });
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
  if (old) old.replaceWith(line); else host.appendChild(line);
}
