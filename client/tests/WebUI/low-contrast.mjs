// Every visible text below 4.5:1 (WCAG 1.4.3) as "ratio text"; disabled controls are exempt. Runs inside the page, so it uses nothing from this file.
export function lowContrast(selector) {
  const rgba = (c) => { const v = c.match(/[\d.]+/g).map(Number); return v.length === 3 ? [...v, 1] : v; };
  const over = (top, under, alpha) => [0, 1, 2].map((i) => top[i] * alpha + under[i] * (1 - alpha));
  const luminance = (c) => {
    const [r, g, b] = c.map((v) => { v /= 255; return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4); });
    return 0.2126 * r + 0.7152 * g + 0.0722 * b;
  };
  const low = [];
  function check(n, color, text) {
    if (n.closest(":disabled") || n.closest(".hidden") || !n.getClientRects().length) return;
    let bg = [255, 255, 255], opacity = 1;
    for (const a of (function chain(e) { return e ? [...chain(e.parentElement), e] : []; })(n)) {
      const style = getComputedStyle(a), layer = rgba(style.backgroundColor);
      bg = over(layer, bg, layer[3]);
      opacity *= Number(style.opacity);
    }
    const fg = rgba(color), l = [luminance(over(fg, bg, fg[3] * opacity)), luminance(bg)].sort((x, y) => y - x);
    const ratio = (l[0] + 0.05) / (l[1] + 0.05);
    if (fg[3] > 0 && ratio < 4.5) low.push(ratio.toFixed(2) + " " + text);
  }
  const scope = document.querySelector(selector);
  const walker = document.createTreeWalker(scope, NodeFilter.SHOW_TEXT);
  let seen = 0;
  while (walker.nextNode()) {
    const text = walker.currentNode.data.trim(), n = walker.currentNode.parentElement;
    if (text) { seen++; check(n, getComputedStyle(n).color, text); }
  }
  scope.querySelectorAll("input").forEach((n) => {
    if (n.placeholder) check(n, getComputedStyle(n, "::placeholder").color, n.placeholder);
    check(n, getComputedStyle(n).color, n.id);
  });
  return seen ? low : ["no text found"];
}
