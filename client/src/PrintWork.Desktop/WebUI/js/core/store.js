// Office shell state, bridge calls, lifecycle events and safe DOM helpers (Lat 2).
// Spec: docs/designs/printwork-client-v2-webui.md items 12-13. Same header/token/error contract as login.js.
import { I18N } from "/local/i18n.js";
import { icon } from "../../assets/lucide-icons.js";

// Every Office endpoint the Web UI calls; NativeBridgeController implements exactly this block (item 12).
export const API = {
  logout: "/local/api/auth/logout", // POST -> 204
  me: "/local/api/auth/me", // GET -> {status, user: {username, display_name, role}, deployment_id}
  settings: "/local/api/settings", // GET / PUT {theme_mode, ...}
  // GET -> {display_dim_unit, display_area_unit, sidebar_mode: open|slim|shut, sidebar_width, inspector_pinned, inspector_width, dropzone_pinned,
  //   dropzone_height, sidebar_closed_groups: [reports|catalog], calendar_layout: {mode: month|week, split_dir, left_size (null: fits its content), hidden},
  //   reports_layout: {snap_open, split_dir, snap_size, charts_open}, catalog_layout: {split_dir, top_size (percent), hidden}, tables: {orders: {columns: [{key, width, visible, frozen}]}}} of the signed-in account;
  //   split_dir: top|bottom|left|right, the side of the first pane; hidden: none|first|second.
  // PUT {table_id?, patch} -> the same after the save. patch is {columns} with a table_id (LayoutTableIds of OfficeBridge), or any of the other fields without it.
  // DELETE -> defaults for every table, units kept.
  uiLayout: "/local/api/ui-layout",
  orderStatistics: "/local/api/order-statistics", // GET ?from=YYYY-MM-DD&through=YYYY-MM-DD, or ?open=1 for every unfinished order -> WebOrderListResponse {load_id, generation, complete, truncated, unsynced, catalogs_unavailable?, rows}
  orders: "/local/api/orders", // GET (scope All, 3 merged status streams) -> WebOrderListResponse {load_id, generation, complete, truncated, unsynced, rows}
  // GET -> {file_generation, order, post_process_ids, file_versions, events, nas_status}
  // DELETE ?expected_revision= -> 204 (draft only)
  // PATCH {expected_revision, customer_name?, performer_username?, performer_display_name?, received_date?, expected_delivery_at? (null clears),
  //        printer_id? (draft only), material_id?, width_mm?, height_mm?, quantity?, post_process_ids?, notes?, reason_code?, reason_text?} -> same as GET, plus row: the WebOrderRow after the save (so do the actions below)
  order: (id) => "/local/api/orders/" + encodeURIComponent(id),
  orderAction: (id, action) => "/local/api/orders/" + encodeURIComponent(id) + "/" + action, // POST publish|complete|reopen|cancel|soft-delete|change-printer {reason_code?, reason_text?, expected_revision, printer_id?}
  // POST {items: [{id, expected_revision}] (at most 50, duplicate: any number), reason_code?, reason_text?}
  //   publish | reopen | cancel | soft-delete | delete-drafts | change-printer {printer_id} | patch-fields {performer_username, performer_display_name}
  //     -> {succeeded: [{id}], failed: [{id, code, error_code}], unprocessed_ids?}
  //   duplicate {allow_repeat?} -> {succeeded: [{id, source_id}], failed, batches, auth_required, last_error_code};
  //     409 duplicate_in_progress {order_ids} while an earlier batch with these orders has no known result, unless allow_repeat is true
  //   complete -> {results: [{id, status: queued|completed|conflict|rejected, error_code, current_revision}]}
  batch: (action) => "/local/api/orders/batch/" + action,
  orderCreate: "/local/api/orders", // POST {received_date, any other draft field, file_rel_path?} -> same as GET of one order; no path: a draft without a file
  batchDraft: "/local/api/orders/batch-draft", // POST {dropzone_rel_paths, common} -> {items}, one draft per file, each with its row
  duplicatesPending: "/local/api/orders/batch/duplicate/pending", // GET -> {batches: [{batch_op_id, status: pending|uncertain, created_at_ms, source_order_ids, last_error}]}
  duplicatesAcknowledge: "/local/api/orders/batch/duplicate/acknowledge", // POST {batch_op_id} -> {batches}
  catalogs: "/local/api/catalogs", // GET -> {printers, materials, post_processes, printer_materials}
  dropzoneFiles: "/local/api/dropzone/files", // GET -> {items}
  dropzoneRemove: "/local/api/dropzone/files/remove", // POST {rel_paths} -> {items}
  dropzonePick: "/local/api/dropzone/pick", // POST -> {items} after the native OpenFileDialog
  smbOpen: "/local/api/smb/open", // POST {order_id, file_version} -> 204
  exportXlsx: "/local/api/exports/xlsx", // POST {load_id, scope, rows: [{id, revision}], selected_ids, columns} -> {saved}
  // GET -> {supported: false on a server without them, templates: [{id, name, screen: orders|reports, filter, scope (null: reports), sort: [{key, dir}], columns}]} of the account
  exportTemplates: "/local/api/export-templates",
  exportTemplate: (id) => "/local/api/export-templates/" + encodeURIComponent(id), // PUT {a template without id} | DELETE -> same as GET
  // Workshop, operator only. GET -> {generation, complete, truncated, unsynced, offline, waiting_workshop_route, watcher: idle|watching|faulted,
  //   rows: [WebOrderRow without zone, plus printer_id, material_id, updated_at, file_state, urgent, can_complete, outbox: {state, client_op_id, queued_at_ms, last_error} | null],
  //   outbox: {pending, conflicts, locked, suspended, legacy}, hidden_alert_order_ids, printers}
  workshopBoard: "/local/api/workshop/board",
  workshopOutbox: "/local/api/workshop/outbox", // GET -> {pending, conflicts, locked, suspended, legacy, items: [{order_id, order_code, state, client_completed_at_ms, last_error, ...}]}
  workshopDismiss: (id) => "/local/api/workshop/outbox/" + encodeURIComponent(id) + "/dismiss", // POST -> same as GET
  help: "/local/api/help", // GET ?screen=&role= -> {initial_chapter_id, chapters: [{id, title, screens, sections: [{heading, body, bullets}]}]}
  updateStatus: "/local/api/update/status", // GET -> {state, current_version, latest_version, min_supported_version, progress_percent, error_key, can_retry, can_exit}
  updateCheck: "/local/api/update/check", // POST -> same
  updateStart: "/local/api/update/start", // POST -> same
  updateExit: "/local/api/update/exit", // POST
  lifecycleStream: "/local/api/lifecycle/stream" // SSE ?window=&document=
};

// Read once into module scope and drop from the DOM (spec section 1).
function readMeta(name) {
  if (typeof document === "undefined") return "";
  const m = document.querySelector('meta[name="' + name + '"]');
  if (!m) return "";
  const v = m.getAttribute("content") || "";
  m.remove();
  return v;
}
const CSRF = readMeta("pw-csrf");
const WINDOW_ID = readMeta("pw-window");
const DOCUMENT_ID = readMeta("pw-document");

export function t(key, ...args) {
  const s = Object.prototype.hasOwnProperty.call(I18N, key) ? String(I18N[key]) : key;
  return s.replace(/\{(\d+)\}/g, (m, i) => (args[i] === undefined || args[i] === null ? m : String(args[i])));
}
const hasKey = (key) => Object.prototype.hasOwnProperty.call(I18N, key);

// img elements send no headers, so the window and document go in the query (spec section 1). v is the image key of the server.
export const orderImageUrl = (id, key) => "/local/api/orders/" + encodeURIComponent(id) + "/thumbnail?view=detail&v=" + encodeURIComponent(key) +
  "&window=" + encodeURIComponent(WINDOW_ID) + "&document=" + encodeURIComponent(DOCUMENT_ID);

// Once the session is over nothing may land on the page again: rows go, and every open or later call stays unanswered.
let ended = false;
// reason: a code of session_revoked (never a secret); the sign-in page of this tab shows it once.
export function endSession(reason) {
  if (ended) return;
  ended = true;
  if (reason) try { sessionStorage.setItem("pw-end-reason", reason); } catch (e) { /* the tray balloon still tells */ }
  Object.assign(store, { rows: [], lastLoad: null, dropzone: [], catalogs: null, loadId: null, user: null });
  store.emit("session-end");
}
const never = new Promise(() => {});

export async function call(method, path, body) {
  if (ended) return never;
  const headers = { "X-PrintWork-Local-Token": CSRF, "X-PrintWork-Window": WINDOW_ID, "X-PrintWork-Document": DOCUMENT_ID };
  const init = { method, headers, credentials: "same-origin", cache: "no-store", redirect: "error" };
  if (body !== undefined) {
    headers["Content-Type"] = "application/json";
    init.body = JSON.stringify(body);
    init.keepalive = method === "PUT"; // a layout save must outlive a window that closes right after the drag
  }
  if (method !== "GET") store.emit("write", { path, body }); // before the request: its event may arrive ahead of the answer
  let out = { ok: false, status: 0, data: {} };
  try {
    const res = await fetch(path, init);
    const data = res.status === 204 ? {} : await res.json().catch(() => ({}));
    out = { ok: res.ok, status: res.status, data: data || {} };
  } catch (e) { /* status 0: the host did not answer */ }
  // Signed out, or another document holds this window: Core serves the page that belongs here now.
  // A role mapping refused with 401 was not saved; that answer may arrive before the event that says so.
  const refused = out.status === 401 && method === "PUT" && path === "/local/api/admin/role-mapping";
  if (out.status === 401 || out.data.error_code === "stale_window") endSession(refused ? "role_mapping_not_saved" : "");
  if (ended) return never;
  if (method !== "GET") store.emit("write", { path, body, done: out.ok, failed: !out.ok, data: out.data });
  if (method !== "GET" && out.data.row) applyRow(out.data.row);
  if (out.data.catalogs_unavailable) store.emit("catalogs", false);
  if (out.status === 426) store.emit("upgrade-required");
  return out;
}

// The order moved on since it was read: what is on screen has to be read again.
export const isStale = (res) => res.status === 409 || (res.data || {}).error_code === "order_immutable_in_status";

export function errorText(res) {
  const d = res.data || {};
  if (res.status === 0) return t("Login_LocalHostUnreachable");
  if (d.message && hasKey(d.message)) return t(d.message);
  // Server error codes are open-ended; only codes with an Err_ string are shown.
  const errKey = "Err_" + d.error_code;
  if (d.error_code && hasKey(errKey)) return t(errKey);
  return t("Err_internal_error");
}

// Whether an order that is not among the loaded rows is still there for this user, and its name. Without an answer it counts as there.
export async function lookUp(id) {
  const res = await call("GET", API.order(id));
  return { exists: res.status !== 403 && res.status !== 404, name: res.ok && res.data.row ? orderName(res.data.row) : "" };
}

// ---------- DOM helpers (textContent only, never innerHTML with data) ----------
export const $ = (id) => document.getElementById(id);
export function el(tag, className, text) {
  const n = document.createElement(tag);
  if (className) n.className = className;
  if (text !== undefined && text !== null) n.textContent = text;
  return n;
}
export function ico(name, size, strokeWidth) {
  const s = icon(name, strokeWidth);
  s.setAttribute("width", String(size || 16));
  s.setAttribute("height", String(size || 16));
  return s;
}
export function clear(node) {
  while (node.firstChild) node.removeChild(node.firstChild);
  return node;
}

// ---------- Formatting (UTC+7, mockup formats) ----------
const VN_MS = 7 * 3600 * 1000;
const pad = (n) => String(n).padStart(2, "0");
function vnParts(ms) {
  const d = new Date(ms + VN_MS);
  return { y: d.getUTCFullYear(), m: d.getUTCMonth() + 1, d: d.getUTCDate(), h: d.getUTCHours(), mi: d.getUTCMinutes() };
}
export function isoFromMs(ms) {
  const p = vnParts(ms);
  return p.y + "-" + pad(p.m) + "-" + pad(p.d);
}
export function time12(ms) {
  const p = vnParts(ms);
  const h = p.h % 12 === 0 ? 12 : p.h % 12;
  return pad(h) + ":" + pad(p.mi) + (p.h < 12 ? " AM" : " PM");
}
export const fmtDate = (iso) => (iso ? iso.slice(8, 10) + "/" + iso.slice(5, 7) + "/" + iso.slice(0, 4) : "");
export const fmtShort = (iso) => (iso ? iso.slice(8, 10) + "/" + iso.slice(5, 7) : "");
export const fmtDateTime = (ms) => (ms === null || ms === undefined ? "" : fmtDate(isoFromMs(ms)) + " " + time12(ms));
// Core sends "#id" for a finish whose name it does not know.
export const finishText = (f) => (/^#\d+$/.test(f) ? t("Office_FinishUnnamed") : f);
export const orderName = (row) => [row.code, row.customer].filter(Boolean).join(" \u2014 ");
export const normalizeSearch = (s) => String(s || "").normalize("NFD").replace(/\p{Mn}/gu, "").replace(/\u0111/g, "d").replace(/\u0110/g, "D").toLowerCase();
// Display units of the signed-in user (units popover). They change text only: sort, filter and export keep mm and mm2.
export const units = { dim: "mm", area: "m2" };
export const areaUnitText = () => (units.area === "cm2" ? "cm\u00b2" : "m\u00b2");
export const fmtArea = (mm2) => ((Number(mm2) || 0) / 1000000).toFixed(2); // always m2
export const areaNum = (mm2) => (units.area === "cm2" ? ((Number(mm2) || 0) / 100).toFixed(1) : fmtArea(mm2));
export const fmtAreaUnit = (mm2) => areaNum(mm2) + " " + areaUnitText();
const MM_PER = { mm: 1, cm: 10, m: 1000 };
export const fmtDim = (mm) => String(Number((mm / MM_PER[units.dim]).toFixed(units.dim === "m" ? 3 : units.dim === "cm" ? 1 : 0)));
// Editable text in the display unit <-> text in mm; anything that is not a number passes through for the validation to name.
export const dimFromMm = (mm) => (String(mm).trim() === "" || !Number.isFinite(Number(mm)) ? String(mm) : fmtDim(Number(mm)));
export const dimToMm = (shown) => {
  const v = shown.trim().replace(",", ".");
  return v === "" || !Number.isFinite(Number(v)) ? shown : String(Number((Number(v) * MM_PER[units.dim]).toFixed(6)));
};
// Core writes dims as "W x H unit" in the unit the order was entered in; null when it cannot be read.
export function dimsMm(row) {
  const m = /^\s*([\d.]+)\s*x\s*([\d.]+)\s*(mm|cm|m)?\s*$/.exec(row.dims || "");
  return m ? [m[1], m[2]].map((v) => Math.round(Number(v) * MM_PER[m[3] || "mm"])) : null;
}
export function addDays(iso, n) {
  return new Date(Date.UTC(+iso.slice(0, 4), +iso.slice(5, 7) - 1, +iso.slice(8, 10) + n)).toISOString().slice(0, 10);
}
export function mondayOf(iso) {
  const dow = new Date(iso + "T00:00:00Z").getUTCDay();
  return addDays(iso, -((dow + 6) % 7));
}
// due_sort is expected_delivery_at in seconds (spec section 7).
export const dueIso = (row) => (row.due_sort === null || row.due_sort === undefined ? null : isoFromMs(row.due_sort * 1000));

// ---------- Central state ----------
// Without a prototype: a filter may ask any of these for "constructor".
export const STATUS_META = {
  __proto__: null,
  draft: { key: "Status_draft", cls: "badge-draft", ink: "--st-draft-ink" },
  sync: { key: "Status_pending_sync", cls: "badge-sync", ink: "--st-sync-ink" },
  ready: { key: "Kanban_Ready", cls: "badge-ready", ink: "--st-ready-ink" },
  done: { key: "Status_done", cls: "badge-done", ink: "--st-done-ink" },
  cancelled: { key: "Status_cancelled", cls: "badge-cancelled", ink: "--st-cancel-ink" }
};
export const ZONE_KEYS = { __proto__: null, office_lan: "Zone_office_lan", workshop_lan: "Zone_workshop_lan", external_internet: "Zone_external_internet" };
export const NAS_KEYS = { __proto__: null, awaiting_file: "Nas_awaiting_file", in_dropzone: "Nas_in_dropzone", syncing: "Nas_syncing", ready: "Nas_ready", cleaned_or_missing: "Nas_cleaned_or_missing", probe_unavailable: "Nas_probe_unavailable" };
// On DS918+ in_dropzone stands for "never released", the state of every draft.
export const nasLabel = (colKey, v) => (colKey === "ds918" && v === "in_dropzone" ? t("Nas_not_published") : v && NAS_KEYS[v] ? t(NAS_KEYS[v]) : v || "\u2014");
export const zoneLabel = (v) => (v && ZONE_KEYS[v] ? t(ZONE_KEYS[v]) : v || "\u2014");
export function badge(status) {
  const m = STATUS_META[status] || STATUS_META.draft;
  const b = el("span", "badge " + m.cls);
  b.appendChild(el("span", "badge-dot"));
  b.appendChild(el("span", null, t(m.key)));
  return b;
}
export const isOverdue = (row, todayIso) => (row.status === "ready" || row.status === "sync") && dueIso(row) !== null && dueIso(row) < todayIso;

const listeners = new Map();
const QA_DAY = readMeta("pw-today"); // fixed day for the QA harness only
export const store = {
  user: null, // {username, display_name, role}
  todayIso: QA_DAY || isoFromMs(Date.now()),
  rows: [], // WebOrderRow[] of the current load (Core WebOrderListResponse.rows)
  snapshotGeneration: null,
  loadId: null,
  lastLoad: null, // the whole answer the rows came with
  complete: false,
  truncated: false,
  generation: 0,
  catalogs: null,
  namesMissing: false, // Core could not read the catalogs: rows and details may lack printer, material and finish names
  dropzone: [],
  on(evt, fn) {
    if (!listeners.has(evt)) listeners.set(evt, []);
    listeners.get(evt).push(fn);
  },
  emit(evt, arg) {
    (listeners.get(evt) || []).forEach((fn) => fn(arg));
  }
};

// Moves todayIso at midnight UTC+7, and when the page shows again: a timer may be late after sleep. Emits "today" with the day before.
export function watchDay() {
  if (QA_DAY) return;
  let timer = 0;
  const check = () => {
    clearTimeout(timer);
    const now = Date.now();
    timer = setTimeout(check, 86400000 - ((now + VN_MS) % 86400000) + 50);
    const was = store.todayIso;
    store.todayIso = isoFromMs(now);
    if (store.todayIso !== was) store.emit("today", was);
  };
  document.addEventListener("visibilitychange", () => { if (!document.hidden) check(); });
  check();
}

// Period scope -> [from, through] (inclusive, UTC+7); null for "all" (merged status streams) and "open" (unfinished orders of any day).
export function scopeBounds(scope, todayIso, custom) {
  if (scope === "today") return [todayIso, todayIso];
  if (scope === "current_week") return [mondayOf(todayIso), addDays(mondayOf(todayIso), 6)];
  const y = +todayIso.slice(0, 4);
  const m = +todayIso.slice(5, 7);
  if (scope === "current_month") return [todayIso.slice(0, 8) + "01", new Date(Date.UTC(y, m, 0)).toISOString().slice(0, 10)];
  if (scope === "current_quarter") {
    const q0 = Math.floor((m - 1) / 3) * 3;
    return [y + "-" + pad(q0 + 1) + "-01", new Date(Date.UTC(y, q0 + 3, 0)).toISOString().slice(0, 10)];
  }
  if (scope === "custom" && custom) return [custom.from, custom.through];
  return null;
}

// One load per request generation; a stale response (older generation) is dropped.
// Core (OrderSnapshotStore) owns single-row refresh and the 500 ms / 5 s reload coalescing; the Web only re-reads its snapshot.
let lastScope = { scope: "current_week", custom: null };
export async function loadOrders(scope, custom) {
  const next = { scope, custom: custom || null };
  // The rows on screen belong to the period before: no export under the new label.
  if (JSON.stringify(next) !== JSON.stringify(lastScope)) store.loadId = null;
  lastScope = next;
  const b = scopeBounds(scope, store.todayIso, custom);
  return loadRows(b ? API.orderStatistics + "?from=" + b[0] + "&through=" + b[1] : scope === "open" ? API.orderStatistics + "?open=1" : API.orders);
}
export const loadBoard = () => loadRows(API.workshopBoard);
async function loadRows(path) {
  const gen = ++store.generation;
  let res = await call("GET", path);
  // Another change overtook this load in Core: the next read normally gets the result.
  if (gen === store.generation && res.status === 409 && res.data.error_code === "stale_view") res = await call("GET", path);
  if (gen !== store.generation) return null;
  if (!res.ok) {
    store.loadId = null;
    return res;
  }
  const rows = Array.isArray(res.data.rows) ? res.data.rows : [];
  ahead = ahead.filter((r) => !rows.some((x) => x.id === r.id));
  store.rows = ahead.filter(inScope).concat(rows);
  store.lastLoad = res.data;
  store.snapshotGeneration = typeof res.data.generation === "number" ? res.data.generation : null;
  store.loadId = res.data.load_id || null;
  store.complete = res.data.complete === true;
  store.truncated = res.data.truncated === true;
  if (!res.data.catalogs_unavailable) store.emit("catalogs", true);
  store.emit("rows");
  return res;
}

// Drafts this page just made: Core reads them a moment later, and a load answered before that must not take them away again.
let ahead = [];
store.on("reconnected", () => { ahead = []; }); // one deleted meanwhile was not told
const inScope = (r) => { const b = scopeBounds(lastScope.scope, store.todayIso, lastScope.custom); return !b || (r.received_sort >= b[0] && r.received_sort <= b[1]); };
// All three leave the export locked until Core announces the snapshot that has the change.
export function addRows(rows) {
  const made = rows.filter((r) => !store.rows.some((x) => x.id === r.id));
  if (!made.length) return;
  ahead = made.concat(ahead);
  store.rows = made.filter(inScope).concat(store.rows);
  store.loadId = null;
  store.emit("rows");
}
export function removeRows(ids) {
  ahead = ahead.filter((r) => ids.indexOf(r.id) < 0);
  const left = store.rows.filter((r) => ids.indexOf(r.id) < 0);
  if (left.length === store.rows.length) return;
  store.rows = left;
  store.loadId = null;
  store.emit("rows");
}
// The row a save returned: shown at once, unless Core already announced this revision or a newer one.
function applyRow(row) {
  const old = store.rows.find((r) => r.id === row.id);
  if (!old || old.revision >= row.revision) return;
  const swap = (r) => (r === old ? row : r);
  store.rows = store.rows.map(swap);
  ahead = ahead.map(swap);
  store.loadId = null;
  store.emit("rows");
}

// An answer that was asked for before the tray last changed is dropped, or it would bring a removed file back.
let trayGen = 0;
export function setTray(items) {
  trayGen++;
  store.dropzone = items;
  store.emit("dropzone");
}
export async function loadDropzone() {
  const gen = ++trayGen;
  const res = await call("GET", API.dropzoneFiles);
  if (gen === trayGen && res.ok && Array.isArray(res.data.items)) setTray(res.data.items);
  return res;
}

export async function loadCatalogs() {
  const res = await call("GET", API.catalogs);
  if (res.ok) {
    store.catalogs = res.data;
    store.emit("catalogs", true);
  }
  return res;
}

// Lifecycle stream (spec item 12). Core already re-read the touched IDs or coalesced the full reload before it
// publishes local.refresh {scope, generation}; the Web re-reads the snapshot and refreshes an open detail.
// handlers: {events: {name: (data) => ...}, link(up), reconnected()}
export function connectEvents(handlers) {
  const q = "?window=" + encodeURIComponent(WINDOW_ID) + "&document=" + encodeURIComponent(DOCUMENT_ID);
  const parse = (e) => {
    try { return JSON.parse(e.data || "{}") || {}; } catch (err) { return {}; }
  };
  let es = null;
  let wasOpen = false;
  const open = () => {
    if (ended) return;
    es = new EventSource(API.lifecycleStream + q);
    Object.keys(handlers.events).forEach((name) => es.addEventListener(name, (e) => handlers.events[name](parse(e))));
    es.onopen = () => {
      handlers.link(true);
      if (wasOpen) handlers.reconnected();
      wasOpen = true;
    };
    es.onerror = () => {
      if (ended) return;
      handlers.link(false);
      if (es.readyState !== EventSource.CLOSED) return; // the browser retries by itself
      // Refused by the host, so the browser gave up: the call tells whether the session is over, otherwise try again.
      call("GET", API.me).then(() => setTimeout(open, 3000));
    };
  };
  store.on("session-end", () => es.close());
  open();
}
