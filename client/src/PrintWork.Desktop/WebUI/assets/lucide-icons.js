// Lucide icons bundled locally (no CDN). Only the icons the Web UI uses.
// Lucide is ISC licensed: Copyright (c) for portions of Lucide are held by Cole Bemis 2013-2022
// as part of Feather (MIT). All other copyright (c) for Lucide are held by Lucide Contributors 2022.
// Permission to use, copy, modify, and/or distribute this software for any purpose with or without
// fee is hereby granted, provided that the above copyright notice and this permission notice appear in all copies.

const NS = "http://www.w3.org/2000/svg";

const ICONS = {
  // Exact SVG children of the approved login mockup (docs/designs/mockups/printwork-client-v2-login-mockup.html).
  "sliders-vertical": [
    ["line", { x1: "4", y1: "21", x2: "4", y2: "14" }], ["line", { x1: "4", y1: "10", x2: "4", y2: "3" }],
    ["line", { x1: "12", y1: "21", x2: "12", y2: "12" }], ["line", { x1: "12", y1: "8", x2: "12", y2: "3" }],
    ["line", { x1: "20", y1: "21", x2: "20", y2: "16" }], ["line", { x1: "20", y1: "12", x2: "20", y2: "3" }],
    ["line", { x1: "1", y1: "14", x2: "7", y2: "14" }], ["line", { x1: "9", y1: "8", x2: "15", y2: "8" }],
    ["line", { x1: "17", y1: "16", x2: "23", y2: "16" }]
  ],
  sun: [
    ["circle", { cx: "12", cy: "12", r: "4" }], ["line", { x1: "12", y1: "2", x2: "12", y2: "4" }],
    ["line", { x1: "12", y1: "20", x2: "12", y2: "22" }], ["line", { x1: "4.93", y1: "4.93", x2: "6.34", y2: "6.34" }],
    ["line", { x1: "17.66", y1: "17.66", x2: "19.07", y2: "19.07" }], ["line", { x1: "2", y1: "12", x2: "4", y2: "12" }],
    ["line", { x1: "20", y1: "12", x2: "22", y2: "12" }], ["line", { x1: "6.34", y1: "17.66", x2: "4.93", y2: "19.07" }],
    ["line", { x1: "19.07", y1: "4.93", x2: "17.66", y2: "6.34" }]
  ],
  moon: [["path", { d: "M21 12.79A9 9 0 1 1 11.21 3 7 7 0 0 0 21 12.79z" }]],
  monitor: [
    ["rect", { x: "2", y: "3", width: "20", height: "14", rx: "2", ry: "2" }],
    ["line", { x1: "8", y1: "21", x2: "16", y2: "21" }], ["line", { x1: "12", y1: "17", x2: "12", y2: "21" }]
  ],
  eye: [["path", { d: "M1 12s4-8 11-8 11 8 11 8-4 8-11 8-11-8-11-8z" }], ["circle", { cx: "12", cy: "12", r: "3" }]],
  "rotate-cw": [["polyline", { points: "23 4 23 10 17 10" }], ["path", { d: "M20.49 15a9 9 0 1 1-2.12-9.36L23 10" }]],
  // From the approved Office mockup; "up" is the same icon turned by CSS.
  "chevron-down": [["path", { d: "m6 9 6 6 6-6" }]],
  plus: [["line", { x1: "12", y1: "5", x2: "12", y2: "19" }], ["line", { x1: "5", y1: "12", x2: "19", y2: "12" }]],
  x: [["line", { x1: "18", y1: "6", x2: "6", y2: "18" }], ["line", { x1: "6", y1: "6", x2: "18", y2: "18" }]],
  check: [["polyline", { points: "20 6 9 17 4 12" }]],
  "circle-check-big": [["path", { d: "M22 11.08V12a10 10 0 1 1-5.93-9.14" }], ["polyline", { points: "22 4 12 14.01 9 11.01" }]],
  "shield-alert": [
    ["path", { d: "M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z" }], ["line", { x1: "12", y1: "8", x2: "12", y2: "12" }],
    ["line", { x1: "12", y1: "16", x2: "12.01", y2: "16" }]
  ],
  "circle-x": [
    ["circle", { cx: "12", cy: "12", r: "10" }], ["line", { x1: "15", y1: "9", x2: "9", y2: "15" }],
    ["line", { x1: "9", y1: "9", x2: "15", y2: "15" }]
  ],
  "square-pen": [
    ["path", { d: "M11 4H4a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2v-7" }],
    ["path", { d: "M18.5 2.5a2.121 2.121 0 0 1 3 3L12 15l-4 1 1-4 9.5-9.5z" }]
  ],
  "trash-2": [
    ["polyline", { points: "3 6 5 6 21 6" }], ["path", { d: "M19 6l-1 14a2 2 0 0 1-2 2H8a2 2 0 0 1-2-2L5 6" }],
    ["path", { d: "M10 11v6" }], ["path", { d: "M14 11v6" }]
  ],
  // Not drawn in the mockup and no local Lucide source in the repo: kept from the lane D draft, not verified.
  "eye-off": [
    ["path", { d: "M10.733 5.076a10.744 10.744 0 0 1 11.205 6.575 1 1 0 0 1 0 .696 10.747 10.747 0 0 1-1.444 2.49" }],
    ["path", { d: "M14.084 14.158a3 3 0 0 1-4.242-4.242" }],
    ["path", { d: "M17.479 17.499a10.75 10.75 0 0 1-15.417-5.151 1 1 0 0 1 0-.696 10.75 10.75 0 0 1 4.446-5.143" }],
    ["path", { d: "m2 2 20 20" }]
  ],
  "circle-arrow-up": [["circle", { cx: "12", cy: "12", r: "10" }], ["path", { d: "m16 12-4-4-4 4" }], ["path", { d: "M12 16V8" }]]
};

// Returns a new decorative <svg>; stroke width follows the approved mockup (1.8, status icons 1.9).
export function icon(name, strokeWidth) {
  const svg = document.createElementNS(NS, "svg");
  const attrs = {
    viewBox: "0 0 24 24", fill: "none", stroke: "currentColor", "stroke-width": String(strokeWidth || 1.8),
    "stroke-linecap": "round", "stroke-linejoin": "round", "aria-hidden": "true", focusable: "false"
  };
  Object.keys(attrs).forEach((k) => svg.setAttribute(k, attrs[k]));
  (ICONS[name] || []).forEach(([tag, a]) => {
    const el = document.createElementNS(NS, tag);
    Object.keys(a).forEach((k) => el.setAttribute(k, a[k]));
    svg.appendChild(el);
  });
  return svg;
}

export const ICON_NAMES = Object.keys(ICONS);
