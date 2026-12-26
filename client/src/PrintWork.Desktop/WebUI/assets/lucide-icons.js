// Lucide icons bundled locally (no CDN). Only the icons the Web UI uses.
// Lucide is ISC licensed: Copyright (c) for portions of Lucide are held by Cole Bemis 2013-2022
// as part of Feather (MIT). All other copyright (c) for Lucide are held by Lucide Contributors 2022.
// Permission to use, copy, modify, and/or distribute this software for any purpose with or without
// fee is hereby granted, provided that the above copyright notice and this permission notice appear in all copies.

const NS = "http://www.w3.org/2000/svg";

const ICONS = {
  archive: [
    ["rect", { x: "2", y: "3", width: "20", height: "5", rx: "1" }], ["path", { d: "M4 8v11a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8" }],
    ["path", { d: "M10 12h4" }]
  ],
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
  // Exact SVG children of the approved Office mockup (docs/designs/mockups/printwork-client-v2-office-mockup.html), Lat 2.
  // f-<colKey>: filter field icons from ORDER_FILTER_FIELDS of the same mockup.
  "panel-left": [["rect", { width: "18", height: "18", x: "3", y: "3", rx: "2" }], ["path", { d: "M9 3v18" }]],
  "ruler": [["path", { d: "M21.3 15.3a2.4 2.4 0 0 1 0 3.4l-2.6 2.6a2.4 2.4 0 0 1-3.4 0L2.7 8.7a2.41 2.41 0 0 1 0-3.4l2.6-2.6a2.41 2.41 0 0 1 3.4 0Z" }], ["path", { d: "m14.5 12.5 2-2" }], ["path", { d: "m11.5 9.5 2-2" }], ["path", { d: "m8.5 6.5 2-2" }], ["path", { d: "m17.5 15.5 2-2" }]],
  "clipboard-list": [["rect", { width: "8", height: "4", x: "8", y: "2", rx: "1", ry: "1" }], ["path", { d: "M16 4h2a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2h2" }], ["path", { d: "M12 11h4" }], ["path", { d: "M12 16h4" }], ["path", { d: "M8 11h.01" }], ["path", { d: "M8 16h.01" }]],
  "calendar": [["path", { d: "M8 2v4" }], ["path", { d: "M16 2v4" }], ["rect", { width: "18", height: "18", x: "3", y: "4", rx: "2" }], ["path", { d: "M3 10h18" }]],
  "list-x": [["rect", { width: "18", height: "6", x: "3", y: "4", rx: "1" }], ["path", { d: "M18 14 14 18" }], ["path", { d: "m14 14 4 4" }]],
  "arrow-up-down": [["path", { d: "m3 8 4-4 4 4" }], ["path", { d: "M7 4v16" }], ["path", { d: "m13 16 4 4 4-4" }], ["path", { d: "M17 20V4" }]],
  "funnel-x": [["path", { d: "M13.013 3H2l8 9.46V19l4 2v-8.54l.9-1.055" }], ["path", { d: "m22 3-5 5" }], ["path", { d: "m17 3 5 5" }]],
  "maximize-2": [["polyline", { points: "15 3 21 3 21 9" }], ["polyline", { points: "9 21 3 21 3 15" }], ["line", { x1: "21", x2: "14", y1: "3", y2: "10" }], ["line", { x1: "3", x2: "10", y1: "21", y2: "14" }]],
  "minimize-2": [["polyline", { points: "4 14 10 14 10 20" }], ["polyline", { points: "20 10 14 10 14 4" }], ["line", { x1: "14", x2: "21", y1: "10", y2: "3" }], ["line", { x1: "3", x2: "10", y1: "21", y2: "14" }]],
  "columns-3": [["rect", { width: "18", height: "18", x: "3", y: "3", rx: "2" }], ["path", { d: "M9 3v18" }], ["path", { d: "M15 3v18" }]],
  "panel-right": [["rect", { width: "18", height: "18", x: "3", y: "3", rx: "2" }], ["path", { d: "M15 3v18" }]],
  "chevron-left": [["path", { d: "m15 18-6-6 6-6" }]],
  "chevron-right": [["path", { d: "m9 18 6-6-6-6" }]],
  "file-up": [["path", { d: "M15 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7Z" }], ["path", { d: "M14 2v4a2 2 0 0 0 2 2h4" }], ["path", { d: "M12 12v6" }], ["path", { d: "m15 15-3-3-3 3" }]],
  "file-plus": [["path", { d: "M15 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7Z" }], ["path", { d: "M14 2v4a2 2 0 0 0 2 2h4" }], ["path", { d: "M9 15h6" }], ["path", { d: "M12 12v6" }]],
  "file-spreadsheet": [["path", { d: "M15 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7Z" }], ["path", { d: "M14 2v4a2 2 0 0 0 2 2h4" }], ["path", { d: "M8 13h2" }], ["path", { d: "M14 13h2" }], ["path", { d: "M8 17h2" }], ["path", { d: "M14 17h2" }]],
  "trash": [["path", { d: "M3 6h18" }], ["path", { d: "M19 6v14c0 1-1 2-2 2H7c-1 0-2-1-2-2V6" }], ["path", { d: "M8 6V4c0-1 1-2 2-2h4c1 0 2 1 2 2v2" }]],
  "external-link": [["path", { d: "M15 3h6v6" }], ["path", { d: "M10 14 21 3" }], ["path", { d: "M18 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h6" }]],
  "funnel": [["polygon", { points: "22 3 2 3 10 12.46 10 19 14 21 14 12.46 22 3" }]],
  "hash": [["line", { x1: "4", x2: "20", y1: "9", y2: "9" }], ["line", { x1: "4", x2: "20", y1: "15", y2: "15" }], ["line", { x1: "10", x2: "8", y1: "3", y2: "21" }], ["line", { x1: "16", x2: "14", y1: "3", y2: "21" }]],
  "move-horizontal": [["path", { d: "m18 8 4 4-4 4" }], ["path", { d: "M2 12h20" }], ["path", { d: "m6 8-4 4 4 4" }]],
  "ban": [["circle", { cx: "12", cy: "12", r: "9" }], ["path", { d: "m4.9 4.9 14.2 14.2" }]],
  "type": [["path", { d: "M4 7V4h16v3" }], ["path", { d: "M9 20h6" }], ["path", { d: "M12 4v16" }]],
  "user-check": [["path", { d: "M16 21v-2a4 4 0 0 0-4-4H6a4 4 0 0 0-4 4v2" }], ["circle", { cx: "9", cy: "7", r: "4" }], ["path", { d: "m16 11 2 2 4-4" }]],
  "calendar-days": [["rect", { width: "18", height: "18", x: "3", y: "4", rx: "2" }], ["path", { d: "M16 2v4" }], ["path", { d: "M8 2v4" }], ["path", { d: "M3 10h18" }]],
  "text": [["path", { d: "M17 10H3" }], ["path", { d: "M21 6H3" }], ["path", { d: "M21 14H3" }], ["path", { d: "M17 18H3" }]],
  "circle-plus": [["circle", { cx: "12", cy: "12", r: "9" }], ["path", { d: "M8 12h8" }], ["path", { d: "M12 8v8" }]],
  "circle-slash": [["circle", { cx: "12", cy: "12", r: "9" }], ["path", { d: "m9 15 6-6" }]],
  "circle-minus": [["circle", { cx: "12", cy: "12", r: "9" }], ["path", { d: "M8 12h8" }]],
  "ellipsis": [["circle", { cx: "12", cy: "12", r: "1.25" }], ["circle", { cx: "19", cy: "12", r: "1.25" }], ["circle", { cx: "5", cy: "12", r: "1.25" }]],
  "rows-2": [["rect", { width: "18", height: "6", x: "3", y: "4", rx: "1" }], ["rect", { width: "18", height: "6", x: "3", y: "14", rx: "1" }]],
  "pin": [["path", { d: "M12 17v5" }], ["path", { d: "M9 10.76a2 2 0 0 1-1.11 1.79l-1.78.9A2 2 0 0 0 5 15.24V16a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-.76a2 2 0 0 0-1.11-1.79l-1.78-.9A2 2 0 0 1 15 10.76V7a1 1 0 0 1 1-1 2 2 0 0 0 0-4H8a2 2 0 0 0 0 4 1 1 0 0 1 1 1z" }]],
  "lock": [["rect", { width: "18", height: "11", x: "3", y: "11", rx: "2", ry: "2" }], ["path", { d: "M7 11V7a5 5 0 0 1 10 0v4" }]],
  "sort-asc": [["path", { d: "m3 8 4-4 4 4" }], ["path", { d: "M7 4v16" }], ["path", { d: "M11 12h4" }], ["path", { d: "M11 16h7" }], ["path", { d: "M11 20h10" }]],
  "sort-desc": [["path", { d: "m3 16 4 4 4-4" }], ["path", { d: "M7 20V4" }], ["path", { d: "M11 4h10" }], ["path", { d: "M11 8h7" }], ["path", { d: "M11 12h4" }]],
  "f-status": [["circle", { cx: "12", cy: "12", r: "9" }], ["circle", { cx: "12", cy: "12", r: "3" }]],
  "f-printer": [["path", { d: "M6 18H4a2 2 0 0 1-2-2v-5a2 2 0 0 1 2-2h16a2 2 0 0 1 2 2v5a2 2 0 0 1-2 2h-2" }], ["path", { d: "M6 9V3a1 1 0 0 1 1-1h10a1 1 0 0 1 1 1v6" }], ["rect", { x: "6", y: "14", width: "12", height: "8", rx: "1" }]],
  "f-material": [["path", { d: "m12.83 2.18a2 2 0 0 0-1.66 0L2.6 6.08a1 1 0 0 0 0 1.83l8.58 3.91a2 2 0 0 0 1.66 0l8.58-3.9a1 1 0 0 0 0-1.83Z" }], ["path", { d: "m2 12 8.58 3.91a2 2 0 0 0 1.66 0L21 12" }], ["path", { d: "m2 17 8.58 3.91a2 2 0 0 0 1.66 0L21 17" }]],
  "f-performer": [["path", { d: "M19 21v-2a4 4 0 0 0-4-4H9a4 4 0 0 0-4 4v2" }], ["circle", { cx: "12", cy: "7", r: "4" }]],
  "f-assignee": [["path", { d: "M16 21v-2a4 4 0 0 0-4-4H6a4 4 0 0 0-4 4v2" }], ["circle", { cx: "9", cy: "7", r: "4" }], ["path", { d: "m16 11 2 2 4-4" }]],
  "f-customer": [["path", { d: "M16 21v-2a4 4 0 0 0-4-4H6a4 4 0 0 0-4 4v2" }], ["circle", { cx: "9", cy: "7", r: "4" }], ["path", { d: "M22 21v-2a4 4 0 0 0-3-3.87" }], ["path", { d: "M16 3.13a4 4 0 0 1 0 7.75" }]],
  "f-code": [["line", { x1: "4", x2: "20", y1: "9", y2: "9" }], ["line", { x1: "4", x2: "20", y1: "15", y2: "15" }], ["line", { x1: "10", x2: "8", y1: "3", y2: "21" }], ["line", { x1: "16", x2: "14", y1: "3", y2: "21" }]],
  "f-version": [["path", { d: "M12 2H2v10l9.29 9.29c.94.94 2.48.94 3.42 0l6.58-6.58c.94-.94.94-2.48 0-3.42L12 2Z" }], ["path", { d: "M7 7h.01" }]],
  "f-area": [["polyline", { points: "15 3 21 3 21 9" }], ["polyline", { points: "9 21 3 21 3 15" }], ["line", { x1: "21", x2: "14", y1: "3", y2: "10" }], ["line", { x1: "3", x2: "10", y1: "21", y2: "14" }]],
  "f-qty": [["rect", { width: "8", height: "8", x: "3", y: "3", rx: "1" }], ["rect", { width: "8", height: "8", x: "13", y: "3", rx: "1" }], ["rect", { width: "8", height: "8", x: "3", y: "13", rx: "1" }], ["rect", { width: "8", height: "8", x: "13", y: "13", rx: "1" }]],
  "f-dims": [["path", { d: "M21 6H3" }], ["path", { d: "M10 12H3" }], ["path", { d: "M10 18H3" }], ["path", { d: "M17 10v10" }], ["path", { d: "m14 17 3 3 3-3" }]],
  "f-finishes": [["path", { d: "m14.7 6.3 3 3" }], ["path", { d: "M20 2a2.83 2.83 0 0 1 2 4l-9.5 9.5L8 17l1.5-4.5Z" }]],
  "f-received": [["rect", { width: "18", height: "18", x: "3", y: "4", rx: "2" }], ["path", { d: "M16 2v4" }], ["path", { d: "M8 2v4" }], ["path", { d: "M3 10h18" }]],
  "f-due": [["path", { d: "M8 2v4" }], ["path", { d: "M16 2v4" }], ["rect", { width: "18", height: "18", x: "3", y: "4", rx: "2" }], ["path", { d: "M3 10h18" }], ["path", { d: "m9 16 2 2 4-4" }]],
  "f-doneAt": [["path", { d: "M22 11.08V12a10 10 0 1 1-5.93-9.14" }], ["path", { d: "m9 11 3 3L22 4" }]],
  "f-ds923": [["rect", { width: "20", height: "8", x: "2", y: "2", rx: "2" }], ["rect", { width: "20", height: "8", x: "2", y: "14", rx: "2" }], ["line", { x1: "6", x2: "6.01", y1: "6", y2: "6" }], ["line", { x1: "6", x2: "6.01", y1: "18", y2: "18" }]],
  "f-ds918": [["path", { d: "M21 12a9 9 0 0 0-9-9 9.75 9.75 0 0 0-6.74 2.74L3 8" }], ["path", { d: "M3 3v5h5" }], ["path", { d: "M3 12a9 9 0 0 0 9 9 9.75 9.75 0 0 0 6.74-2.74L21 16" }], ["path", { d: "M16 16h5v5" }]],
  "f-seenAt": [["path", { d: "M2 12s3-7 10-7 10 7 10 7-3 7-10 7-10-7-10-7Z" }], ["circle", { cx: "12", cy: "12", r: "3" }]],
  "f-note": [["path", { d: "M14.5 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7.5L14.5 2Z" }], ["path", { d: "M14 2v6h6" }]],
  "f-zone": [["circle", { cx: "12", cy: "12", r: "10" }], ["path", { d: "M12 2a14.5 14.5 0 0 0 0 20 14.5 14.5 0 0 0 0-20" }], ["path", { d: "M2 12h20" }]],
  "save": [["path", { d: "M15.2 3a2 2 0 0 1 1.4.6l3.8 3.8a2 2 0 0 1 .6 1.4V19a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2z" }], ["path", { d: "M17 21v-7a1 1 0 0 0-1-1H8a1 1 0 0 0-1 1v7" }], ["path", { d: "M7 3v4a1 1 0 0 0 1 1h7" }]],
  "chevron-down": [["path", { d: "m6 9 6 6 6-6" }]],
  // 16 x 16 glyphs drawn inline by the same mockup (batch bar, inspector footer, week search).
  "send-16": { viewBox: "0 0 16 16", children: [["path", { d: "M2 8l11-5-3.5 11-2.5-4L2 8z" }]] },
  "user-16": { viewBox: "0 0 16 16", children: [["circle", { cx: "8", cy: "5.5", r: "2.5" }], ["path", { d: "M3 13.5c.8-2.5 2.7-3.5 5-3.5s4.2 1 5 3.5" }]] },
  "pen-16": { viewBox: "0 0 16 16", children: [["path", { d: "M11.5 2.5l2 2L5 13H3v-2l8.5-8.5z" }]] },
  "list-16": { viewBox: "0 0 16 16", children: [["path", { d: "M3 4.5h10M3 8h10M3 11.5h6" }]] },
  "reopen-16": { viewBox: "0 0 16 16", children: [["path", { d: "M3 8a5 5 0 1 1 1.5 3.5M3 4.5V8h3.5" }]] },
  "cancel-16": { viewBox: "0 0 16 16", children: [["path", { d: "M4 4l8 8M12 4l-8 8" }]] },
  "trash-16": { viewBox: "0 0 16 16", children: [["path", { d: "M3 4.5h10M6 4.5V3h4v1.5M5 4.5l.6 8.5h4.8l.6-8.5" }]] },
  "upload-16": { viewBox: "0 0 16 16", children: [["path", { d: "M8 10V3M5 5.5L8 2.5l3 3M2.5 11.5v2h11v-2" }]] },
  "search-16": { viewBox: "0 0 16 16", children: [["circle", { cx: "7", cy: "7", r: "4.5" }], ["path", { d: "M10.5 10.5L14 14" }]] },
  "x-16": { viewBox: "0 0 16 16", children: [["path", { d: "M4 4l8 8M12 4l-8 8" }]] },
  // Not drawn in the mockup and no local Lucide source in the repo: kept from the lane D draft, not verified.
  "eye-off": [
    ["path", { d: "M10.733 5.076a10.744 10.744 0 0 1 11.205 6.575 1 1 0 0 1 0 .696 10.747 10.747 0 0 1-1.444 2.49" }],
    ["path", { d: "M14.084 14.158a3 3 0 0 1-4.242-4.242" }],
    ["path", { d: "M17.479 17.499a10.75 10.75 0 0 1-15.417-5.151 1 1 0 0 1 0-.696 10.75 10.75 0 0 1 4.446-5.143" }],
    ["path", { d: "m2 2 20 20" }]
  ],
  "copy": [["rect", { width: "14", height: "14", x: "8", y: "8", rx: "2", ry: "2" }], ["path", { d: "M4 16c-1.1 0-2-.9-2-2V4c0-1.1.9-2 2-2h10c1.1 0 2 .9 2 2" }]],
  "rotate-ccw": [["path", { d: "M3 12a9 9 0 1 0 9-9 9.75 9.75 0 0 0-6.74 2.74L3 8" }], ["path", { d: "M3 3v5h5" }]],
  "log-out": [["path", { d: "m16 17 5-5-5-5" }], ["path", { d: "M21 12H9" }], ["path", { d: "M9 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h4" }]],
  "circle-arrow-up": [["circle", { cx: "12", cy: "12", r: "10" }], ["path", { d: "m16 12-4-4-4 4" }], ["path", { d: "M12 16V8" }]],
  // Lat 3a, from the same mockup: Workshop and Reports in the sidebar, the sort direction, the column chevron and the pin of the board.
  "square-kanban": [["rect", { width: "18", height: "18", x: "3", y: "3", rx: "2" }], ["path", { d: "M8 7v7" }], ["path", { d: "M12 7v4" }], ["path", { d: "M16 7v9" }]],
  "chart-column": [["path", { d: "M3 3v18h18" }], ["path", { d: "M18 17V9" }], ["path", { d: "M13 17V5" }], ["path", { d: "M8 17v-3" }]],
  "down-16": { viewBox: "0 0 16 16", children: [["path", { d: "M8 3v10M4.5 9.5L8 13l3.5-3.5" }]] },
  "up-16": { viewBox: "0 0 16 16", children: [["path", { d: "M8 13V3M4.5 6.5L8 3l3.5 3.5" }]] },
  "chevron-left-16": { viewBox: "0 0 16 16", children: [["path", { d: "M10 3.5L5.5 8 10 12.5" }]] },
  "pin-16": { viewBox: "0 0 16 16", children: [["path", { d: "M5.5 2.5h5l-.8 4.2 2 2v1.3H8.6V14l-.6.8-.6-.8V10H4.3V8.7l2-2-.8-4.2z" }]] },
  "circle-help": [["circle", { cx: "12", cy: "12", r: "10" }], ["path", { d: "M9.09 9a3 3 0 0 1 5.83 1c0 2-3 3-3 3" }], ["path", { d: "M12 17h.01" }]]
};

// Returns a new decorative <svg>; stroke width follows the approved mockup (1.8, status icons 1.9).
export function icon(name, strokeWidth) {
  const svg = document.createElementNS(NS, "svg");
  const attrs = {
    viewBox: "0 0 24 24", fill: "none", stroke: "currentColor", "stroke-width": String(strokeWidth || 1.8),
    "stroke-linecap": "round", "stroke-linejoin": "round", "aria-hidden": "true", focusable: "false"
  };
  const def = ICONS[name] || [];
  if (def.viewBox) attrs.viewBox = def.viewBox;
  Object.keys(attrs).forEach((k) => svg.setAttribute(k, attrs[k]));
  (def.children || def).forEach(([tag, a]) => {
    const el = document.createElementNS(NS, tag);
    Object.keys(a).forEach((k) => el.setAttribute(k, a[k]));
    svg.appendChild(el);
  });
  return svg;
}

export const ICON_NAMES = Object.keys(ICONS);
