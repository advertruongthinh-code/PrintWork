// Hover-only overlay scrollbars #pwOsbV / #pwOsbH with 0 px gutter (native bars hidden in CSS), ported from the Office mockup.
export function initOverlayScrollbars() {
  const bars = {
    v: { bar: document.getElementById("pwOsbV"), thumb: document.getElementById("pwOsbVThumb"), target: null },
    h: { bar: document.getElementById("pwOsbH"), thumb: document.getElementById("pwOsbHThumb"), target: null }
  };
  if (!bars.v.bar || !bars.h.bar) return;
  let dragging = null;

  const excluded = (n) => !n || n === document.documentElement || n === document.body || n.matches(".gh-filter-chips-scroll, [data-no-osb]");
  function findTargets(start) {
    let n = start && start.nodeType === 1 ? start : (start ? start.parentElement : null);
    let v = null;
    let h = null;
    while (n && n !== document.body && !(v && h)) {
      if (!excluded(n)) {
        const cs = getComputedStyle(n);
        if (!v && /(auto|scroll)/.test(cs.overflowY) && n.scrollHeight > n.clientHeight + 1) v = n;
        if (!h && /(auto|scroll)/.test(cs.overflowX) && n.scrollWidth > n.clientWidth + 1) h = n;
      }
      n = n.parentElement;
    }
    return { v, h };
  }

  function sync(axis) {
    const b = bars[axis];
    const x = b.target;
    const vert = axis === "v";
    const hide = () => { if (dragging !== axis) b.bar.classList.remove("visible"); };
    if (!x || !x.isConnected || (vert ? x.scrollHeight <= x.clientHeight + 1 : x.scrollWidth <= x.clientWidth + 1)) return hide();
    const r = x.getBoundingClientRect();
    if (r.width <= 0 || r.height <= 0) return hide();
    const both = bars.v.target === bars.h.target;
    let lead = 2;
    if (vert && x.classList.contains("table-wrap")) {
      const head = x.querySelector("thead");
      if (head && head.offsetHeight > 0) lead = head.offsetHeight + 2; // track starts under the sticky header
    }
    const start = (vert ? r.top : r.left) + lead;
    const track = Math.max(0, (vert ? r.bottom : r.right) - (both ? 8 : 2) - start);
    if (track < 24) return hide();
    const size = vert ? x.scrollHeight : x.scrollWidth;
    const client = vert ? x.clientHeight : x.clientWidth;
    const thumb = Math.max(24, Math.min(track, Math.round((client / size) * track)));
    const pos = Math.round(((vert ? x.scrollTop : x.scrollLeft) / Math.max(1, size - client)) * Math.max(0, track - thumb));
    const s = b.bar.style;
    s.setProperty(vert ? "left" : "top", Math.round((vert ? r.right : r.bottom) - 8) + "px");
    s.setProperty(vert ? "top" : "left", Math.round(start) + "px");
    s.setProperty(vert ? "height" : "width", Math.round(track) + "px");
    b.thumb.style.setProperty(vert ? "height" : "width", thumb + "px");
    b.thumb.style.setProperty("transform", vert ? "translateY(" + pos + "px)" : "translateX(" + pos + "px)");
    b.bar.classList.add("visible");
  }
  const syncAll = () => { sync("v"); sync("h"); };

  document.addEventListener("pointermove", (e) => {
    if (dragging) return;
    if (!(e.target.closest && e.target.closest("#pwOsbV, #pwOsbH"))) {
      const f = findTargets(e.target);
      bars.v.target = f.v;
      bars.h.target = f.h;
    }
    syncAll();
  }, { passive: true });
  document.addEventListener("scroll", (e) => {
    if (e.target === bars.v.target) sync("v");
    if (e.target === bars.h.target) sync("h");
  }, true);
  document.addEventListener("mouseleave", () => {
    if (dragging) return;
    bars.v.target = null;
    bars.h.target = null;
    syncAll();
  });

  ["v", "h"].forEach((axis) => {
    const b = bars[axis];
    const vert = axis === "v";
    b.bar.addEventListener("mousedown", (e) => e.stopPropagation());
    b.thumb.addEventListener("pointerdown", (e) => {
      const x = b.target;
      if (e.button !== 0 || !x) return;
      e.preventDefault();
      e.stopPropagation();
      const start = vert ? e.clientY : e.clientX;
      const startScroll = vert ? x.scrollTop : x.scrollLeft;
      const maxPos = Math.max(1, (vert ? b.bar.clientHeight - b.thumb.offsetHeight : b.bar.clientWidth - b.thumb.offsetWidth));
      const maxScroll = Math.max(1, vert ? x.scrollHeight - x.clientHeight : x.scrollWidth - x.clientWidth);
      dragging = axis;
      b.bar.classList.add("is-dragging");
      const move = (ev) => {
        const v = startScroll + (((vert ? ev.clientY : ev.clientX) - start) / maxPos) * maxScroll;
        if (vert) x.scrollTop = v; else x.scrollLeft = v;
        sync(axis);
      };
      const up = () => {
        dragging = null;
        b.bar.classList.remove("is-dragging");
        window.removeEventListener("pointermove", move);
        window.removeEventListener("pointerup", up);
        window.removeEventListener("pointercancel", up);
        syncAll();
      };
      window.addEventListener("pointermove", move);
      window.addEventListener("pointerup", up);
      window.addEventListener("pointercancel", up);
    });
  });
}
