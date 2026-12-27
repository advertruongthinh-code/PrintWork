// Keyboard and screen-reader layer over #sharedPopover: menu roles, arrow keys, focus in and focus back. Plus small shared UI bits.
import { $, el, ico } from "./store.js";
import { openPopover, closePopover } from "./confirm-modal.js";

const NS = "http://www.w3.org/2000/svg";
// Glyphs of the Office mockup that assets/lucide-icons.js does not carry.
const GLYPHS = {
  "arrow-up": ["m5 12 7-7 7 7", "M12 19V5"],
  "arrow-down": ["M12 5v14", "m19 12-7 7-7-7"],
  "chevron-up": ["m18 15-6-6-6 6"],
  pencil: ["M17 3a2.85 2.83 0 1 1 4 4L7.5 20.5 2 22l1.5-5.5Z"],
  history: ["M3 12a9 9 0 1 0 9-9 9.75 9.75 0 0 0-6.74 2.74L3 8", "M3 3v5h5", "M12 7v5l4 2"],
  briefcase: ["M16 20V4a2 2 0 0 0-2-2h-4a2 2 0 0 0-2 2v16", "M4 6h16a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2z"],
  grip: ["M9 5h.01", "M9 12h.01", "M9 19h.01", "M15 5h.01", "M15 12h.01", "M15 19h.01"]
};
export function glyph(name, size, strokeWidth) {
  const s = ico(GLYPHS[name] ? "" : name, size, strokeWidth);
  (GLYPHS[name] || []).forEach((d) => {
    const p = document.createElementNS(NS, "path");
    p.setAttribute("d", d);
    s.appendChild(p);
  });
  return s;
}

// GitHub-style menu row (.gh-menu-item). o: {active, clearable, disabled, checked, danger, onClick}
export function menuItem(iconName, label, o) {
  const b = el("button", "gh-menu-item" + (o.active ? " is-active" : "") + (o.danger ? " pw-ico-danger" : ""));
  b.type = "button";
  const left = el("span", "gh-menu-left");
  if (iconName) left.appendChild(glyph(iconName, 15));
  left.appendChild(el("span", null, label));
  b.appendChild(left);
  if (o.active && o.clearable) b.appendChild(ico("x", 11, 2));
  if (o.checked !== undefined) {
    b.setAttribute("role", "menuitemradio");
    b.setAttribute("aria-checked", String(o.checked));
    if (o.checked) b.appendChild(ico("check", 13, 2));
  }
  b.disabled = Boolean(o.disabled);
  b.addEventListener("click", (e) => { e.stopPropagation(); o.onClick(); });
  return b;
}

// opts: openPopover options plus {role: "menu" | "dialog", arrows (dialog with a list), label, returnTo, focus (selector; false leaves it where it is)}. Closing hands focus back to returnTo (default: anchor).
export function openMenu(anchor, nodes, opts) {
  const o = opts || {};
  const role = o.role || "menu";
  const pop = $("sharedPopover");
  const onKey = (e) => {
    if (e.key === "Escape") {
      e.preventDefault();
      e.stopPropagation();
      closePopover();
      return;
    }
    const list = Array.from(pop.querySelectorAll("button:not(:disabled), input")).filter((n) => n.offsetParent);
    const at = list.indexOf(document.activeElement);
    if (!list.length) return;
    if (e.key === "Tab") {
      const edge = at === (e.shiftKey ? 0 : list.length - 1);
      if (role !== "menu" && !edge) return;
      e.preventDefault();
      if (role === "menu") closePopover();
      else list[e.shiftKey ? list.length - 1 : 0].focus();
      return;
    }
    if (role !== "menu" && !o.arrows) return;
    const typing = document.activeElement instanceof HTMLInputElement;
    const next = e.key === "ArrowDown" ? at + 1 : e.key === "ArrowUp" ? at - 1 : typing ? null : e.key === "Home" ? 0 : e.key === "End" ? list.length - 1 : null;
    if (next === null) return;
    e.preventDefault();
    e.stopPropagation();
    list[(next + list.length) % list.length].focus();
  };
  openPopover(anchor, nodes, Object.assign({}, o, {
    focus: false, // set below, at once: a second, later focus would take the caret back from a fast typist
    onClose: () => {
      pop.removeEventListener("keydown", onKey);
      pop.removeAttribute("role");
      pop.removeAttribute("aria-label");
      if (anchor.hasAttribute("aria-expanded")) anchor.setAttribute("aria-expanded", "false");
      const back = o.returnTo || anchor;
      if (document.activeElement === document.body && back.isConnected) back.focus({ preventScroll: true });
      if (o.onClose) o.onClose();
    }
  }));
  pop.setAttribute("role", role);
  if (o.label) pop.setAttribute("aria-label", o.label);
  if (role === "menu") pop.querySelectorAll("button:not([role])").forEach((b) => b.setAttribute("role", "menuitem"));
  if (anchor.hasAttribute("aria-expanded")) anchor.setAttribute("aria-expanded", "true");
  pop.addEventListener("keydown", onKey);
  const first = o.focus !== false && ((o.focus && pop.querySelector(o.focus)) || pop.querySelector("button:not(:disabled), input"));
  if (first) first.focus({ preventScroll: true });
  return pop;
}

// Polite live region for results of keyboard actions that change nothing under the focus.
export function announce(text) {
  let n = $("pwAnnounce");
  if (!n) {
    n = el("div", "pw-sr-only");
    n.id = "pwAnnounce";
    n.setAttribute("role", "status");
    document.body.appendChild(n);
  }
  n.textContent = text;
}
