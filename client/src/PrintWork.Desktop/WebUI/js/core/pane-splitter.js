// Bars between panes and pane headers that move their pane, as in the mockup (bindClaudeSplitter, INTERIOR_SPLIT_PANELS).
import { $, el, t } from "./store.js";
import { showToast } from "./confirm-modal.js";

// A split_dir is the side of the first pane: "left" and "right" put the panes side by side, "bottom" and "right" put the first one last.
export const sideBySide = (dir) => dir === "left" || dir === "right";
export const firstIsLast = (dir) => dir === "bottom" || dir === "right";
const OPPOSITE = { top: "bottom", bottom: "top", left: "right", right: "left" };

export function syncSplit(wrap, bar, dir) {
  const across = sideBySide(dir);
  wrap.classList.toggle("is-horizontal", across);
  wrap.classList.toggle("is-reversed", firstIsLast(dir));
  bar.classList.toggle("pw-splitter-v", across);
  bar.classList.toggle("pw-splitter-h", !across);
  bar.setAttribute("aria-orientation", across ? "vertical" : "horizontal");
}

export function restoreChip(label, show) {
  const b = el("button", "pw-restore-chip", label);
  b.type = "button";
  b.addEventListener("click", show);
  return b;
}

function clip(pane, axis, atStart, visible, min) {
  pane.classList.add("is-clipping", "is-clipping-" + axis);
  pane.classList.toggle("clip-start", atStart);
  pane.style.setProperty("--clip-min", min + "px");
  pane.style.setProperty("--clip-shift", (atStart ? visible - min : 0) + "px");
}
function unclip(pane) {
  if (!pane) return;
  pane.classList.remove("is-clipping", "is-clipping-x", "is-clipping-y", "clip-start");
  pane.style.removeProperty("--clip-min");
  pane.style.removeProperty("--clip-shift");
}

// The red wash over the pane about to be hidden, and the pill on it: at the pointer beside a vertical bar, else in the middle of the pane.
function showWash(pane, side, pointerY) {
  const r = pane.getBoundingClientRect();
  const wash = $("pwHideWash");
  const pill = $("pwHidePill");
  ["left", "top", "width", "height"].forEach((k) => wash.style.setProperty(k, Math.round(r[k]) + "px"));
  wash.classList.add("visible");
  const across = sideBySide(side);
  pill.textContent = t("Office_PaneHide");
  pill.classList.toggle("is-horiz", !across);
  pill.classList.add("visible");
  const w = pill.offsetWidth;
  const inside = (v, lo, hi) => Math.max(lo, Math.min(hi, Math.round(v)));
  const x = !across ? inside(r.left + r.width / 2, w / 2 + 8, window.innerWidth - w / 2 - 8)
    : inside(side === "right" ? r.left + 14 : r.right - w - 14, 8, window.innerWidth - w - 8);
  const inset = Math.max(18, r.height / 2);
  const y = across ? pointerY : side === "bottom" ? r.top + inset : r.bottom - inset;
  pill.style.setProperty("left", x + "px");
  pill.style.setProperty("top", inside(y, 20, window.innerHeight - 20) + "px");
}
function hideWash() {
  $("pwHideWash").classList.remove("visible");
  $("pwHidePill").classList.remove("visible", "is-horiz");
}

// getCfg() is read at each gesture; null while the bar has nothing to size.
//   side: where the sized pane stands (left | right | top | bottom); pane: that pane
//   min, max, normal: its sizes in px, normal being the one a double click gives back; get(), set(px)
//   set only draws: it also gets sizes under min while the pointer is down. commit() keeps the last one.
//   hide(): hides the pane; without it the bar stops at min
//   other: {pane, min, total, hide()}, the pane on the far side, when it can be hidden too; total is the room of both
export function bindSplitter(bar, label, getCfg) {
  bar.setAttribute("aria-label", label);
  const said = (cfg) => {
    bar.setAttribute("aria-valuemin", String(Math.round(cfg.min)));
    bar.setAttribute("aria-valuemax", String(Math.round(cfg.max)));
    bar.setAttribute("aria-valuenow", String(Math.round(cfg.get())));
  };
  const put = (cfg, v) => {
    cfg.set(Math.max(cfg.min, Math.min(cfg.max, Math.round(v))));
    cfg.commit();
    said(cfg);
  };
  bar.addEventListener("focus", () => { const cfg = getCfg(); if (cfg) said(cfg); });

  bar.addEventListener("mousedown", (e) => {
    const cfg = e.button === 0 && getCfg();
    if (!cfg) return;
    e.preventDefault();
    const axis = sideBySide(cfg.side) ? "x" : "y";
    const at = (ev) => (axis === "x" ? ev.clientX : ev.clientY);
    const sign = firstIsLast(cfg.side) ? -1 : 1;
    const from = at(e);
    const base = cfg.get();
    const far = cfg.other;
    let cut = null; // the pane under its smallest size: {pane, hide, back}
    let hiding = false;
    bar.classList.add("dragging");
    document.body.style.setProperty("user-select", "none");

    const move = (ev) => {
      const raw = Math.round(base + sign * (at(ev) - from));
      [cfg.pane, far && far.pane].forEach(unclip);
      cut = null;
      hiding = false;
      if (raw < cfg.min && cfg.hide) {
        const left = Math.max(0, raw);
        cfg.set(left);
        clip(cfg.pane, axis, sign > 0, left, cfg.min);
        cut = { pane: cfg.pane, hide: cfg.hide, back: cfg.min };
        hiding = left <= cfg.min / 2;
        if (hiding) showWash(cfg.pane, cfg.side, ev.clientY);
      } else if (raw > cfg.max && far) {
        const left = Math.max(0, far.total - raw);
        cfg.set(far.total - left);
        clip(far.pane, axis, sign < 0, left, far.min);
        cut = { pane: far.pane, hide: far.hide, back: cfg.max };
        hiding = left <= far.min / 2;
        if (hiding) showWash(far.pane, OPPOSITE[cfg.side], ev.clientY);
      } else {
        cfg.set(Math.max(cfg.min, Math.min(cfg.max, raw)));
      }
      bar.classList.toggle("clamp-min", !cfg.hide && raw <= cfg.min);
      bar.classList.toggle("clamp-max", !far && raw >= cfg.max);
      bar.classList.toggle("is-hiding", hiding);
      if (!hiding) hideWash();
    };
    const up = () => {
      document.removeEventListener("mousemove", move);
      document.removeEventListener("mouseup", up);
      bar.classList.remove("dragging", "is-hiding", "clamp-min", "clamp-max");
      document.body.style.removeProperty("user-select");
      hideWash();
      [cfg.pane, far && far.pane].forEach(unclip);
      if (hiding) {
        cfg.set(Math.max(cfg.min, Math.min(cfg.max, base))); // the size it comes back with
        cut.hide();
        return;
      }
      if (cut) {
        const { pane, back } = cut;
        pane.classList.add("is-snap-back");
        setTimeout(() => pane.classList.remove("is-snap-back"), 180);
        cfg.set(back);
      }
      cfg.commit();
      said(cfg);
    };
    document.addEventListener("mousemove", move);
    document.addEventListener("mouseup", up);
  });

  bar.addEventListener("dblclick", (e) => {
    const cfg = getCfg();
    if (!cfg) return;
    e.preventDefault();
    put(cfg, cfg.normal);
  });

  bar.addEventListener("keydown", (e) => {
    const cfg = getCfg();
    if (!cfg) return;
    const across = sideBySide(cfg.side);
    const step = (e.shiftKey ? 32 : 8) * (firstIsLast(cfg.side) ? -1 : 1);
    if (e.key === (across ? "ArrowRight" : "ArrowDown")) put(cfg, cfg.get() + step);
    else if (e.key === (across ? "ArrowLeft" : "ArrowUp")) put(cfg, cfg.get() - step);
    else if (e.key === "Home") put(cfg, cfg.min);
    else if (e.key === "End") put(cfg, cfg.max);
    else return;
    e.preventDefault();
  });
}

const NOT_A_GRIP = "button, input, select, a, label, .seg-group, .search-box, .gh-filter-box, .cal-grid-wrap, td, th";
// Dragging grip to a side of wrap moves its pane there. isFirst: the grip belongs to the first pane; move(dir) gets the new split_dir.
export function bindPaneDrag(grip, wrap, isFirst, move) {
  grip.dataset.panelDrag = "";
  grip.addEventListener("mousedown", (e) => {
    if (e.button !== 0 || e.target.closest(NOT_A_GRIP)) return;
    const over = $("pwDropOverlay");
    let active = false;
    let side = null;
    const pick = (x, y) => {
      const r = wrap.getBoundingClientRect();
      if (x < r.left - 24 || x > r.right + 24 || y < r.top - 24 || y > r.bottom + 24) return null;
      const near = { top: (y - r.top) / r.height, bottom: (r.bottom - y) / r.height, left: (x - r.left) / r.width, right: (r.right - x) / r.width };
      const best = Object.keys(near).reduce((a, b) => (near[b] < near[a] ? b : a));
      const w = sideBySide(best) ? r.width * 0.45 : r.width;
      const h = sideBySide(best) ? r.height : r.height * 0.45;
      const box = { left: best === "right" ? r.right - w : r.left, top: best === "bottom" ? r.bottom - h : r.top, width: w, height: h };
      Object.keys(box).forEach((k) => over.style.setProperty(k, Math.round(box[k]) + "px"));
      return best;
    };
    const onMove = (ev) => {
      if (!active && Math.hypot(ev.clientX - e.clientX, ev.clientY - e.clientY) < 10) return;
      active = true;
      document.body.style.setProperty("user-select", "none");
      side = pick(ev.clientX, ev.clientY);
      over.classList.toggle("visible", Boolean(side));
    };
    const stop = () => {
      document.removeEventListener("mousemove", onMove);
      document.removeEventListener("mouseup", onUp);
      document.removeEventListener("keydown", onKey, true);
      over.classList.remove("visible");
      document.body.style.removeProperty("user-select");
    };
    const onUp = () => {
      stop();
      if (!side) return;
      move(isFirst ? side : OPPOSITE[side]);
      showToast(t("Office_PaneMoved"));
    };
    const onKey = (ev) => {
      if (ev.key !== "Escape" || !active) return;
      ev.preventDefault();
      ev.stopPropagation();
      stop();
    };
    document.addEventListener("mousemove", onMove);
    document.addEventListener("mouseup", onUp);
    document.addEventListener("keydown", onKey, true);
  });
}
