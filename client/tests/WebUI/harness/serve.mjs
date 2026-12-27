// Test-only mock of the Desktop loopback host for Web UI QA screenshots. Not shipped.
// Usage: node client/tests/WebUI/harness/serve.mjs [port, 0 = any]  then open http://127.0.0.1:<port>/ui/<scenario>/
// Scenarios: slow-routes (GET routes waits for /qa/release; /qa/hold starts holding in any scenario), mockup, lan-ok, lan-confirm, cert-mismatch, deployment-mismatch, server-replaced (only signing in shows the mismatch), public-root (Windows cannot verify the certificate), bad-folder (a stored SMB root is broken), soft-update, soft-update-down (the manifest cannot be read), soft-update-lost (not any more when the update starts), soft-update-long, late-required (only a check says so), update-required, required-down (the lock without a manifest), update-progress.
// Office (Lat 2): /office/<dataset>-<actor>/?theme=light|dark with dataset office2000 (OfficeQaDataset seed 20261225)
// or fixture (client/tests/fixtures/gh-filter-orders-fixture.json) and actor mgr-1 | coord-1 | op-1. Port 0 picks a free port.
// Same wire shapes as NativeBridgeController; the dictionary is read from the real Strings.resx.
import http from "node:http";
import { readFileSync, readdirSync, existsSync } from "node:fs";
import { join, extname, normalize, dirname } from "node:path";
import { fileURLToPath } from "node:url";
import { createHash } from "node:crypto";
import { PRINTER_MATERIALS, PRINTER_WIDTH_MM, writeOrder, writeBatch } from "./order-writes.mjs";
import * as workshop from "./workshop.mjs";
import { projectOrders } from "../../../src/PrintWork.Desktop/WebUI/js/gh-filter-engine.js";
import { projectOrder, generateOffice2000, detailFor, OFFICE_PRINTERS, OFFICE_MATERIALS, OFFICE_POST } from "./office-data.mjs";
import { createAdminMock, goodColumns } from "./admin-data.mjs";

const here = dirname(fileURLToPath(import.meta.url));
const repo = join(here, "..", "..", "..", "..");
const webui = join(repo, "client", "src", "PrintWork.Desktop", "WebUI");
const mockups = join(repo, "docs", "designs", "mockups");
const resx = readFileSync(join(repo, "client", "src", "PrintWork.Desktop", "Resources", "Strings.resx"), "utf8");
const XML_ENTITIES = { "&amp;": "&", "&lt;": "<", "&gt;": ">", "&quot;": '"', "&apos;": "'" };
// i18n-*-pending.json: texts of a lane that Strings.resx does not have yet.
const pending = readdirSync(here).filter((n) => /^i18n-.+-pending\.json$/.test(n)).map((n) => JSON.parse(readFileSync(join(here, n), "utf8")));
const dict = JSON.stringify(Object.assign({}, ...pending, Object.fromEntries(Array.from(
  resx.matchAll(/<data name="([^"]+)"[^>]*>\s*<value>([\s\S]*?)<\/value>/g),
  (m) => [m[1], m[2].replace(/&(amp|lt|gt|quot|apos);/g, (e) => XML_ENTITIES[e])]))));
// A missing or broken fixture stops the harness, so no screenshot is taken of a page without its data.
const fixturePath = process.env.PW_QA_FIXTURE || join(repo, "client", "tests", "fixtures", "gh-filter-orders-fixture.json");
if (!existsSync(fixturePath)) throw new Error("QA fixture is missing: " + fixturePath);
const fixtureBytes = readFileSync(fixturePath);
let fixture;
try { fixture = JSON.parse(fixtureBytes.toString("utf8")); } catch (e) { throw new Error("QA fixture is broken: " + e.message); }
if (fixture.schema_version !== 1 || !/^\d{4}-\d{2}-\d{2}$/.test(fixture.todayIso) || !["orders", "actors"].every((k) => Array.isArray(fixture[k]) && fixture[k].length)) {
  throw new Error("QA fixture is broken: schema_version, todayIso, orders or actors");
}
const office2000 = generateOffice2000();
const helpDocs = JSON.parse(readFileSync(join(repo, "client", "src", "PrintWork.Desktop", "Resources", "help-docs.json"), "utf8"));
const baseRoutes = JSON.parse(readFileSync(join(here, "routes-mock.json"), "utf8"));
const port = Number(process.argv[2] || 4917);
const CSP = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; object-src 'none'";
const MIME = { ".html": "text/html; charset=utf-8", ".css": "text/css; charset=utf-8", ".js": "application/javascript; charset=utf-8" };

let scenario = "lan-ok";
let routes = [];
let revision = 1;
let settings = null;
// Office state: source orders (OrderRecord shape), signed-in actor, tray files.
let office = { dataset: "office2000", actor: null, orders: [], today: "2026-12-16", dropzone: [], generation: 1, faults: {}, writes: [], loads: [], urgent: new Set(), saved: null };
const streams = new Set();
let early = null; // events that wait, as in LocalWebHost, while the Office page has no stream; null on the other pages
const layouts = new Map();
const loadedRows = new Map(); // load id -> the revision of each order it brought: an export names only those, as in Core
let loadNo = 0;
const templates = new Map(); // export templates per account, kept across page loads as the server does
let documentNo = 0; // one id per served page, so a late save of the page before is refused as the host does
let held = null; // while set, GET routes, sign-in, update/check and the end of update/start wait for it
let release = () => {};
function hold() { held = new Promise((resolve) => { release = () => { held = null; resolve(); }; }); }
const CERT = { subject: "CN=ds923.adver-tt.local", issuer: "CN=ADVER-TT-CA, DC=adver-tt, DC=local", not_before: "2026-01-05T00:00:00Z", not_after: "2027-01-05T00:00:00Z", fingerprint: "3fa91c0e7b2d4e8a9c11f05b6d2e7a3c84f0b1d29e6a7c5b3d8f2e4a6c9b1d07", previous_fingerprint: null };
const WRONG_ID = { status: "deployment_mismatch", latency_ms: null, expected_deployment_id: "77dd6a1d-342f-4ae7-a534-b27334063f13", observed_deployment_id: "fb96629e-184d-49ab-ac56-52d26d921e54" };
const PINNED = "9b74c9897bac770ffc029102a200c5de3a1f6e8d2c4b7a90e1f3d5c7b9a2e4f6";

// The host resolves "auto" from Windows; here the page is left to do it.
const themed = (html) => (settings.theme_mode === "auto" ? html : html.replace("<html", '<html data-theme="' + settings.theme_mode + '"'));
const lossWords = '\n<meta name="pw-load-failed" content="' + JSON.parse(dict).Shell_ViewLoadFailed + '">\n<meta name="pw-reload" content="' + JSON.parse(dict).Office_Reload + '">';
const loginPage = () => themed(readFileSync(join(webui, "login.html"), "utf8")).replace("<head>", '<head>' + lossWords + '\n<meta name="pw-csrf" content="qa-csrf">\n<meta name="pw-window" content="0123456789abcdef0123456789abcdef">\n<meta name="pw-document" content="fedcba9876543210fedcba9876543210">');
let updating = {}; // where update/start got to, over the other status fields
function resetScenario(name, theme) {
  scenario = name;
  updating = {};
  early = null;
  release();
  if (name === "slow-routes") hold();
  routes = baseRoutes.map((r) => Object.assign({}, r));
  // "mockup" reproduces the mockup's four sample rows exactly, for pixel comparison only.
  if (name === "mockup") routes = routes.slice(0, 4).map((r) => Object.assign(r, { locked: false }));
  if (name === "lan-confirm") Object.assign(routes[0], { status: "pending_lan_cert", latency_ms: null });
  if (name === "cert-mismatch") Object.assign(routes[0], { status: "lan_cert_mismatch", latency_ms: null, certificate: Object.assign({}, CERT, { previous_fingerprint: PINNED }) });
  if (name === "deployment-mismatch") Object.assign(routes[0], WRONG_ID);
  if (name === "public-root") Object.assign(routes[0], { status: "offline", latency_ms: null, reason: "public_root" });
  if (name === "workshop-lost") Object.assign(routes[4], { status: "online", latency_ms: 9, hidden: false }); // gone at the sign-in, below
  revision = 1;
  settings = { workshop_unc_root: "\\\\192.168.1.10\\SanXuat", office_dropzone_unc_root: "\\\\10.0.0.10\\XuatFile", office_sanxuat_unc_root: "\\\\10.0.0.10\\SanXuat", theme_mode: theme };
  if (name === "bad-folder") settings.office_sanxuat_unc_root = "\\\\10.0.0.10";
}

// As Core: a manifest that cannot be read never lifts the lock, the error comes with it.
const noManifest = () => Object.assign({ latest_version: null, error_key: "Err_manifest_unavailable" },
  scenario === "required-down" || (office.update || {}).state === "required" ? { state: "required", min_supported_version: null, can_retry: true } : { state: "manifest_error", can_retry: false });
const softUpdate = () => scenario.startsWith("soft-update");
function updateStatus() {
  const base = { current_version: "0.8.0", latest_version: "0.9.2", min_supported_version: "0.7.0", progress_percent: 0, error_key: null, can_retry: false, can_exit: true };
  if (scenario === "soft-update-long") Object.assign(base, { current_version: "0.9.0-rc.11", latest_version: "0.9.0-rc.12" });
  if (softUpdate()) return Object.assign(base, { state: "optional_available" });
  if (scenario === "update-required" || scenario === "required-down") return Object.assign(base, { state: "required", min_supported_version: "0.9.0", can_retry: true });
  if (scenario === "update-progress") return Object.assign(base, { state: "preparing", min_supported_version: "0.9.0", progress_percent: 42, can_exit: false });
  return Object.assign(base, { state: "up_to_date", latest_version: "0.8.0" });
}

function send(res, status, body, type) {
  res.writeHead(status, { "Content-Type": type || "application/json; charset=utf-8", "Cache-Control": "no-store", "Content-Security-Policy": CSP, "X-Content-Type-Options": "nosniff" });
  res.end(typeof body === "string" || Buffer.isBuffer(body) ? body : JSON.stringify(body));
}

function readBody(req) {
  return new Promise((resolve) => {
    let s = "";
    req.on("data", (c) => { s += c; });
    req.on("end", () => { try { resolve(s ? JSON.parse(s) : {}); } catch (e) { resolve({}); } });
  });
}

const DAY = 86400000;
function resetOffice(dataset, actorId, theme, url) {
  updating = {};
  const actor = fixture.actors.find((a) => a.id === actorId) || fixture.actors[1];
  streams.clear(); // those of the page before
  office = {
    dataset,
    actor,
    orders: dataset === "fixture" ? fixture.orders.map((o) => Object.assign({}, o)) : office2000.map((o) => Object.assign({}, o)),
    today: dataset === "fixture" ? fixture.todayIso : "2026-12-16",
    generation: 1,
    faults: { catalogs: Boolean(url) && url.searchParams.has("catalogsDown"), settings: Boolean(url) && url.searchParams.has("settingsDown"), catalogs_delay_ms: Number(url && url.searchParams.get("catalogsDelay")) || 0 },
    duplicates: [],
    update: url && url.searchParams.has("update") ? { state: url.searchParams.get("update"), min_supported_version: "0.9.0", latest_version: "0.9.2", can_retry: true } : {},
    writes: [],
    loads: [],
    urgent: new Set(), // orders with an alert Core still holds
    saved: null, // offline: the copy of the orders on the machine
    dropzone: [
      { rel_path: "2026-12/AnKhang_Banner_Tet.tif", size_bytes: 48213504, modified_at: Date.parse("2026-12-16T08:15:00+07:00"), state: "ready", attached_order_code: null, added_at: Date.parse("2026-12-16T08:16:00+07:00"), added_by_display_name: actor.display_name, thumb_key: null },
      { rel_path: "2026-12/MinhDuc_Standee_02.pdf", size_bytes: 9123840, modified_at: Date.parse("2026-12-16T08:22:00+07:00"), state: "ready", attached_order_code: null, added_at: Date.parse("2026-12-16T08:23:00+07:00"), added_by_display_name: actor.display_name, thumb_key: null },
      { rel_path: "2026-11/OldFile_Poster_Cu.tif", size_bytes: 30408704, modified_at: Date.parse("2026-11-24T10:05:00+07:00"), state: "stale_gt_7d", attached_order_code: null, added_at: Date.parse("2026-11-24T10:06:00+07:00"), added_by_display_name: actor.display_name, thumb_key: null }
    ]
  };
  office.admin = createAdminMock(fixture, office, url);
  settings = { workshop_unc_root: "\\\\192.168.1.10\\SanXuat", office_dropzone_unc_root: "\\\\10.0.0.10\\XuatFile", office_sanxuat_unc_root: "\\\\10.0.0.10\\SanXuat", theme_mode: theme === "dark" ? "dark" : "light" };
}

function newDraft(fields) {
  const id = Math.max(...office.orders.map((o) => o.id)) + 1;
  const o = { id, order_code: "PW-2026-" + String(id).padStart(6, "0"), status: "pending", published_at: null, file_version: 0, revision: 1, assignee_username: office.actor.username, assignee_display_name: office.actor.display_name, ds923_status: "in_dropzone", ds918_status: "probe_unavailable", created_at: Date.parse(office.today + "T09:00:00+07:00"), ...fields };
  office.orders.unshift(o);
  return o;
}

// WebOrderListResponse for a set of source orders (Core caps at 2,000 unique IDs; load_id only when complete).
function listResponse(orders, all) {
  const truncated = orders.length > 2000;
  const rows = orders.slice(0, 2000).map((o) => {
    if (office.dataset !== "fixture") return projectOrder(o, office.actor.role === "manager");
    const row = Object.assign(projectOrders([o], fixture.catalogs)[0], { file_version: o.file_version, file_generation: null, path_source_type: o.path_source_type });
    if (office.actor.role !== "manager") delete row.zone;
    return row;
  });
  const unsynced = Boolean(office.faults.unsynced);
  const complete = !truncated && !unsynced;
  const loadId = complete ? (all ? "orders-" : "order-statistics-") + ++loadNo + "-" + office.generation : null;
  if (complete) loadedRows.set(loadId, new Map(rows.map((r) => [r.id, r.revision])));
  const names = office.faults.catalogs ? { catalogs_unavailable: true } : {};
  if (office.faults.catalogs) rows.forEach((r) => Object.assign(r, { printer: null, material: null, finishes: [] }));
  return { ...names, load_id: loadId, generation: office.generation, complete, truncated, unsynced, rows };
}
const push = (event, data) => {
  const text = "event: " + event + "\ndata: " + JSON.stringify(data || {}) + "\n\n";
  if (early && !Array.from(streams).some((s) => s.document === documentId())) early.push(text); else streams.forEach((s) => s.write(text));
};
const ALERT_KIND = { reopen: "order_reopened", cancel: "order_cancelled", "change-printer": "printer_changed", "replace-file": "file_replaced", "soft-delete": "order_cancelled" };
// Same order as OfficeBridge: new rows first (local.refresh per scope), then the server events in the shapes of
// server/src/routes/orders.rs: a batch names its orders in order_ids with a null order_id, a published order that is reopened,
// cancelled (also on its way to being deleted), moved or given a new file raises one alert each. Only a batch and a draft say order_deleted.
function announce(ids, action, batch) {
  office.generation++;
  if (office.faults.silent) return;
  (office.actor.role === "operator" ? ["workshop", "orders"] : ["order-statistics", "orders"]).forEach((scope) => push("local.refresh", { scope, generation: office.generation }));
  const say = (event, list) => { if (list.length) push(event, batch ? { order_id: null, order_ids: list, target_username: null } : { order_id: list[0] }); };
  const loud = ALERT_KIND[action] ? ids.filter((id) => { const o = office.orders.find((x) => x.id === id); return o.published_at && (action !== "soft-delete" || o.cancelled_first); }) : [];
  loud.forEach((id) => push("order_urgent_alert", { order_id: id, alert_kind: ALERT_KIND[action], event_id: id * 100 + office.generation, target_username: null }));
  if (["delete", "delete-drafts"].includes(action) || (batch && action === "soft-delete")) say("order_deleted", ids);
  if (!["delete", "delete-drafts"].includes(action)) say("orders_changed", action === "soft-delete" ? ids : ids.filter((id) => !loud.includes(id)));
}
const reply = (o) => Object.assign(detailFor(o), office.faults.catalogs ? { catalogs_unavailable: true } : {}, { row: listResponse([o]).rows[0] });
// Period rule of spec section 7: done by done_at day, other statuses by received_date (UTC+7).
function inPeriod(o, from, through) {
  const day = o.status === "done" && o.done_at ? new Date(o.done_at + 7 * 3600000).toISOString().slice(0, 10) : o.received_date;
  return Boolean(day) && day >= from && day <= through;
}

// PUT ui-layout as OfficeBridge.PutLayout reads it: keys it does not know are dropped, a patch with none it knows is refused.
const isNum = (v, lo, hi) => typeof v === "number" && v >= lo && v <= hi;
const SIDES = ["bottom", "right", "top", "left"];
const HIDDEN = ["none", "first", "second"];
const CARD_MODES = ["full", "compact", "header"];
const LAYOUT_KEYS = {
  display_dim_unit: (v) => ["mm", "cm", "m"].includes(v),
  display_area_unit: (v) => ["m2", "cm2"].includes(v),
  sidebar_mode: (v) => ["open", "slim", "shut"].includes(v),
  sidebar_width: (v) => isNum(v, 232, 360),
  inspector_pinned: (v) => typeof v === "boolean",
  inspector_width: (v) => isNum(v, 300, 540),
  dropzone_pinned: (v) => typeof v === "boolean",
  dropzone_height: (v) => isNum(v, 136, 4000),
  sidebar_closed_groups: (v) => Array.isArray(v) && v.length <= 2 && v.every((g) => ["reports", "catalog"].includes(g)),
  calendar_layout: (v) => ["month", "week"].includes(v.mode) && SIDES.includes(v.split_dir) && HIDDEN.includes(v.hidden) && (v.left_size === null || isNum(v.left_size, 120, 4000)),
  reports_layout: (v) => typeof v.snap_open === "boolean" && SIDES.includes(v.split_dir) && isNum(v.snap_size, 120, 4000) && ["undefined", "boolean"].includes(typeof v.charts_open), // missing: folded
  catalog_layout: (v) => SIDES.includes(v.split_dir) && HIDDEN.includes(v.hidden) && isNum(v.top_size, 5, 95),
  // the types of KanbanLayout in OfficeBridge.Workshop.cs, and the values of its two card fields
  kanban: (k) => ["group_by", "sort_by", "sort_direction"].every((x) => typeof k[x] === "string") && ["collapsed_columns", "collapsed_groups"].every((x) => k[x].every((v) => typeof v === "string")) && k.pinned_order_ids.every(Number.isInteger) &&
    CARD_MODES.includes(k.card_mode) && k.card_modes.length <= 200 && k.card_modes.every((m) => m.order_id > 0 && CARD_MODES.includes(m.mode))
};
const TABLE_IDS = ["orders", "calendar-agenda", "report-items", "report-snapshots", "archive-list", "archive-orders", "catalog-printers", "catalog-finishes", "sessions", "ad-mapping"];
const PANE_DEFAULTS = { sidebar_closed_groups: [], calendar_layout: { mode: "month", split_dir: "top", left_size: null, hidden: "none" }, reports_layout: { snap_open: true, split_dir: "bottom", snap_size: 192, charts_open: false }, catalog_layout: { split_dir: "top", top_size: 58, hidden: "none" } };

// Limits of one export template, as server/src/routes/export_templates.rs.
const KEY = /^[A-Za-z0-9_]{1,32}$/;
const plainText = (v, max) => typeof v === "string" && v.length <= max && !/\p{Cc}/u.test(v);
const uniqueKeys = (list) => Array.isArray(list) && list.length <= 32 && list.every((k) => KEY.test(k)) && new Set(list).size === list.length;
const goodTemplate = (b) => plainText(b.name, 200) && b.name.trim().length >= 1 && b.name.trim().length <= 60 && KEY.test(b.screen) && plainText(b.filter, 2000) &&
  (b.scope === null || KEY.test(b.scope)) && Array.isArray(b.sort) && uniqueKeys(b.sort.map((s) => s.key)) && b.sort.every((s) => ["asc", "desc"].includes(s.dir)) &&
  uniqueKeys(b.columns) && b.columns.length >= 1;

const documentId = () => String(documentNo).padStart(32, "0");
async function officeApi(req, res, path, url) {
  const role = office.actor ? office.actor.role : "coordinator";
  if (path === "/local/api/auth/me") return send(res, 200, { status: "authenticated", user: { username: office.actor.username, display_name: office.actor.display_name, role }, deployment_id: "0b1e7f7a-6a3d-4c55-9a51-2f8f0c3d9e11" });
  if (path === "/local/api/auth/logout") {
    office.writes.push({ method: req.method, path });
    office.signedOut = true;
    return send(res, 204, "");
  }
  if (path === "/local/api/qa/fixture") return send(res, 200, { sha256: createHash("sha256").update(fixtureBytes).digest("hex"), dataset: office.dataset, today: office.today });
  // faults.load: {status, error_code, times, delay_ms} for the two list routes; faults.unsynced marks their answers.
  if (path === "/local/api/order-statistics" || (path === "/local/api/orders" && req.method === "GET")) {
    office.loads.push(path + url.search);
    const load = office.faults.load;
    if (load && load.delay_ms) await new Promise((r) => setTimeout(r, load.delay_ms));
    if (load && load.status && load.times-- > 0) return send(res, load.status, { error_code: load.error_code, message: "Err_" + load.error_code });
  }
  if (path === "/local/api/order-statistics") {
    if (url.search === "?open=1") return send(res, 200, listResponse(office.orders.filter((o) => o.status === "pending")));
    const from = url.searchParams.get("from");
    const through = url.searchParams.get("through");
    if (!/^\d{4}-\d{2}-\d{2}$/.test(from || "") || !/^\d{4}-\d{2}-\d{2}$/.test(through || "") || from > through) return send(res, 400, { error_code: "validation_failed", message: "Err_validation_failed" });
    return send(res, 200, listResponse(office.orders.filter((o) => inPeriod(o, from, through))));
  }
  if (role === "operator") {
    const handled = await workshopApi(req, res, path);
    if (handled !== null) return handled;
  }
  if (path === "/local/api/help") {
    if (url.searchParams.get("role") !== role) return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
    if (office.faults.help) return send(res, 500, { error_code: "internal_error", message: "Err_internal_error" });
    office.loads.push(path + url.search);
    return send(res, 200, workshop.help(helpDocs, url.searchParams.get("screen"), role));
  }
  // faults.stale: so many loads still answer from before the newest order, as Core does right after a create.
  if (path === "/local/api/orders" && req.method === "GET") return send(res, 200, listResponse(office.faults.stale > 0 && office.faults.stale-- ? office.orders.slice(1) : office.orders, true));
  if (path === "/local/api/ui-layout") {
    const account = office.actor.username; // a slow save can end after the sign-out
    // Kept per account across page loads, as LocalConfigStore does.
    let saved = layouts.get(account) || { display_dim_unit: "mm", display_area_unit: "m2", ...PANE_DEFAULTS, tables: {} };
    if (req.method === "PUT") {
      const body = await readBody(req);
      const patch = body.patch || {};
      const known = Object.keys(patch).filter((k) => LAYOUT_KEYS[k]);
      if (body.table_id ? !TABLE_IDS.includes(body.table_id) || !Array.isArray(patch.columns) || patch.kanban : patch.columns || !known.length || !known.every((k) => LAYOUT_KEYS[k](patch[k]))) {
        return send(res, 400, { error_code: "validation_failed", message: "Err_validation_failed" });
      }
      const slow = office.faults.slow_layout; // the first save only, as on a busy PC
      if (slow) { delete office.faults.slow_layout; await new Promise((r) => setTimeout(r, slow.delay_ms)); }
      // Checked after every wait: a save that hung must not land in the page, and the test, that came next.
      if (req.headers["x-printwork-document"] !== documentId()) return send(res, 409, { error_code: "stale_window", message: "Err_stale_window" });
      saved = layouts.get(account) || saved; // another save may have ended meanwhile
      if (body.table_id) saved.tables[body.table_id] = patch; else known.forEach((k) => { saved[k] = patch[k]; });
      layouts.set(account, saved);
    } else if (req.method === "DELETE") {
      const kept = { display_dim_unit: saved.display_dim_unit, display_area_unit: saved.display_area_unit, ...PANE_DEFAULTS, tables: {} };
      layouts.set(office.actor.username, kept);
      return send(res, 200, kept);
    }
    return send(res, 200, saved);
  }
  if (path === "/local/api/catalogs" && office.faults.catalogs_delay_ms) await new Promise((r) => setTimeout(r, office.faults.catalogs_delay_ms));
  if (office.admin) {
    const adminHandled = await office.admin.handle(req, res, path, url, send, readBody, push);
    if (adminHandled !== null) return adminHandled;
  }
  if (path === "/local/api/catalogs") {
    if (office.faults.catalogs) return send(res, 503, { error_code: "server_unavailable", message: "Err_server_unavailable" });
    const names = office.dataset === "fixture" ? null : { printers: OFFICE_PRINTERS, materials: OFFICE_MATERIALS, post_processes: OFFICE_POST };
    if (!names) return send(res, 200, fixture.catalogs);
    const mk = (list, p) => list.map((name, i) => ({ id: i + 1, name, active: true, read_token: p + (i + 1), delete_action: "archived" }));
    return send(res, 200, { printers: mk(names.printers, "qa-p").map((p, i) => Object.assign(p, { max_width_mm: PRINTER_WIDTH_MM[i] })), materials: mk(names.materials, "qa-m"), post_processes: mk(names.post_processes, "qa-pp"), printer_materials: PRINTER_MATERIALS });
  }
  if (path === "/local/api/dropzone/files" && req.method === "GET") {
    const items = office.dropzone; // read before the delay, so a delayed answer is really an old one
    if (office.faults.tray) await new Promise((r) => setTimeout(r, office.faults.tray.delay_ms));
    return send(res, 200, { items });
  }
  if (path === "/local/api/dropzone/files/remove") {
    const body = await readBody(req);
    office.writes.push({ method: req.method, path, body });
    if (office.faults.remove_after !== undefined && office.faults.remove_after-- <= 0) return send(res, 503, { error_code: "server_unavailable", message: "Err_server_unavailable" });
    const drop = new Set(Array.isArray(body.rel_paths) ? body.rel_paths : []);
    const removed = office.dropzone.filter((f) => drop.has(f.rel_path) && f.state !== "attached").map((f) => f.rel_path);
    office.dropzone = office.dropzone.filter((f) => !removed.includes(f.rel_path));
    push("local.refresh", { scope: "dropzone", generation: ++office.generation });
    return send(res, 200, { removed, skipped_attached: Array.from(drop).filter((p) => !removed.includes(p)), items: office.dropzone });
  }
  if (path === "/local/api/dropzone/pick") {
    office.writes.push({ method: req.method, path, body: null });
    if (office.faults.pick) await new Promise((r) => setTimeout(r, office.faults.pick.delay_ms));
    return office.picked ? send(res, 200, Object.assign({ added: [], already_present: [], items: office.dropzone }, office.picked)) : send(res, 204, "");
  }
  if (path === "/local/api/smb/open") {
    office.writes.push({ method: req.method, path, body: await readBody(req) });
    return send(res, 204, "");
  }
  if (path === "/local/api/exports/xlsx") {
    const body = await readBody(req);
    office.writes.push({ method: req.method, path, body });
    const fault = office.faults.export; // {status, error_code, times} or {cancelled: true}: the save dialog of Windows was closed
    if (fault && fault.status && fault.times-- > 0) return send(res, fault.status, { error_code: fault.error_code, message: "Err_" + fault.error_code });
    if (!String(body.load_id).endsWith("-" + office.generation)) return send(res, 409, { error_code: "stale_view", message: "Err_stale_view" });
    if (!goodColumns("orders", body.columns, role) || !Array.isArray(body.rows) || !body.rows.length) return send(res, 400, { error_code: "validation_failed", message: "Err_validation_failed" });
    const held = loadedRows.get(body.load_id);
    if (!held || body.rows.some((r) => !held.has(r.id))) return send(res, 400, { error_code: "validation_failed", message: "Err_validation_failed" });
    if (body.rows.some((r) => held.get(r.id) !== r.revision)) return send(res, 409, { error_code: "stale_view", message: "Err_stale_view" });
    return send(res, 200, { saved: !(fault && fault.cancelled) });
  }
  // faults.templates and faults.template_save: {status, error_code, delay_ms}, stored: the save is written and only its answer is lost.
  // faults.old_templates: a server without them.
  const template = /^\/local\/api\/export-templates(?:\/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}))?$/i.exec(path);
  if (template) {
    if (role === "operator") return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
    const body = await readBody(req);
    if (req.method !== "GET") office.writes.push({ method: req.method, path, body });
    const fault = office.faults[req.method === "GET" ? "templates" : "template_save"];
    if (fault && fault.delay_ms) await new Promise((r) => setTimeout(r, fault.delay_ms));
    const refuse = () => send(res, fault.status, { error_code: fault.error_code, message: "Err_" + fault.error_code });
    if (fault && fault.status && !fault.stored) return refuse();
    if (office.faults.old_templates) return send(res, 200, { supported: false, templates: [] });
    const account = office.actor.username;
    const list = templates.get(account) || [];
    if (req.method !== "GET") {
      const at = list.findIndex((x) => x.id === template[1].toLowerCase());
      if (req.method === "DELETE") templates.set(account, list.filter((x, i) => i !== at));
      else {
        if (!goodTemplate(body) || (at < 0 && list.length >= 50)) return send(res, 400, { error_code: "validation_failed", message: "Err_validation_failed" });
        const kept = Object.assign({ id: template[1].toLowerCase() }, body, { name: body.name.trim() });
        templates.set(account, at < 0 ? list.concat([kept]) : list.map((x, i) => (i === at ? kept : x)));
      }
    }
    if (fault && fault.stored) return refuse();
    return send(res, 200, { supported: true, templates: templates.get(account) || [] });
  }
  if (path === "/local/api/orders" && req.method === "POST") {
    const body = await readBody(req);
    office.writes.push({ method: req.method, path, body });
    if (office.faults.draft) await new Promise((r) => setTimeout(r, office.faults.draft.delay_ms));
    const o = newDraft({ received_date: body.received_date || null, path_source_type: null });
    announce([o.id], "draft", true);
    return send(res, 201, reply(o));
  }
  if (path === "/local/api/orders/batch-draft") {
    const body = await readBody(req);
    office.writes.push({ method: req.method, path, body });
    if (office.faults.draft) await new Promise((r) => setTimeout(r, office.faults.draft.delay_ms));
    if (!Array.isArray(body.dropzone_rel_paths) || !body.common) return send(res, 400, { error_code: "validation_failed", message: "Err_validation_failed" });
    const items = body.dropzone_rel_paths.map((rel) => {
      const o = newDraft({ received_date: body.common.received_date || null, dropzone_rel_path: rel });
      Object.assign(office.dropzone.find((f) => f.rel_path === rel) || {}, { state: "attached", attached_order_code: o.order_code });
      return reply(o);
    });
    announce(items.map((d) => d.order.id), "draft", true);
    return send(res, 201, { items });
  }
  if (office.faults.unreadable && path.includes("/batch/duplicate")) return send(res, 500, { error_code: "duplicate_pending_unreadable", message: "Err_duplicate_pending_unreadable" });
  if (path.startsWith("/local/api/orders/batch/duplicate/")) {
    if (req.method === "POST") {
      const { batch_op_id: id } = await readBody(req);
      office.duplicates = office.duplicates.filter((b) => b.batch_op_id !== id);
    }
    return send(res, 200, { batches: office.duplicates || [] });
  }
  const batch = /^\/local\/api\/orders\/batch\/(publish|complete|reopen|cancel|soft-delete|delete-drafts|change-printer|patch-fields|duplicate)$/.exec(path);
  if (batch) {
    const body = await readBody(req);
    office.writes.push({ method: req.method, path, body });
    if (office.faults.batch && office.faults.batch-- === 1) return send(res, 503, { error_code: "server_unavailable", message: "Err_server_unavailable" });
    const waiting = new Set((office.duplicates || []).flatMap((b) => b.source_order_ids));
    const again = batch[1] === "duplicate" && !body.allow_repeat ? body.items.map((i) => i.id).filter((id) => waiting.has(id)) : [];
    if (again.length) return send(res, 409, { error_code: "duplicate_in_progress", message: "Err_duplicate_in_progress", order_ids: again });
    const out = writeBatch(office.orders, batch[1], body, role);
    if (!out) return send(res, 400, { error_code: "validation_failed", message: "Err_validation_failed" });
    announce((out.succeeded || out.results.filter((r) => r.status === "completed")).map((x) => x.id), batch[1], true);
    office.orders = office.orders.filter((o) => !o.deleted);
    return send(res, 200, out);
  }
  const seen = role === "operator" && /^\/local\/api\/orders\/(\d+)\/seen$/.exec(path);
  if (seen) {
    const o = office.orders.find((x) => x.id === Number(seen[1]));
    const body = await readBody(req);
    office.writes.push({ method: req.method, path, body });
    const mine = o.my_delivery || {};
    const stale = mine.delivery_id !== body.delivery_id; // another delivery than the one on screen
    if (!stale) {
      office.urgent.delete(o.id);
      o.seen_at = mine.seen_at = Date.parse(office.today + "T09:00:00+07:00");
    }
    return send(res, 200, { order_id: o.id, file_version: o.file_version, seen_at: o.seen_at, revision: o.revision, ignored_stale: stale });
  }
  const detail = /^\/local\/api\/orders\/(\d+)(?:\/([a-z-]+))?$/.exec(path);
  if (detail && req.method !== "GET") {
    const o = office.orders.find((x) => x.id === Number(detail[1]));
    const body = await readBody(req);
    office.writes.push({ method: req.method, path, body });
    if (detail[2] === "seen") return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" }); // operators only, as the server
    const save = office.faults.save; // {status, error_code, times, delay_ms} for single-order writes
    if (save && save.delay_ms) await new Promise((r) => setTimeout(r, save.delay_ms));
    if (save && save.status && save.times-- > 0) return send(res, save.status, { error_code: save.error_code, message: "Err_" + save.error_code });
    if (!o) return send(res, 404, { error_code: "order_not_found", message: "Err_order_not_found" });
    if (detail[2] === "complete") {
      const out = writeBatch(office.orders, "complete", Object.assign({ items: [{ id: o.id, expected_revision: body.expected_revision }] }, { reason_code: body.reason_code, reason_text: body.reason_text }), role);
      if (out.results[0].status === "completed") announce([o.id], "complete", true);
      return send(res, 200, out);
    }
    if (req.method === "DELETE") body.expected_revision = Number(url.searchParams.get("expected_revision"));
    const failed = writeOrder(o, req.method === "DELETE" ? "delete" : detail[2] || "edit", body, role, office.faults.old_server);
    if (failed) return send(res, failed.status, failed.body);
    announce([o.id], req.method === "DELETE" ? "delete" : detail[2] || "edit", false);
    if (o.deleted) office.orders.splice(office.orders.indexOf(o), 1);
    return o.deleted ? send(res, 204, "") : send(res, 200, reply(o));
  }
  if (detail && !detail[2] && req.method === "GET") {
    const fault = office.faults[detail[1]] || {};
    // The body is fixed before the delay, so a delayed answer is really an old one.
    const found = office.orders.find((x) => x.id === Number(detail[1]));
    const o = found && JSON.parse(JSON.stringify(found));
    if (fault.delay_ms) await new Promise((r) => setTimeout(r, fault.delay_ms));
    if (fault.status) return send(res, fault.status, { error_code: fault.error_code, message: "Err_" + fault.error_code });
    return o ? send(res, 200, reply(o)) : send(res, 404, { error_code: "not_found", message: "Err_not_found" });
  }
  return null;
}

const tellWorkshop = () => {
  push("local.outbox", workshop.counts(office));
  office.generation++;
  if (!office.faults.silent) ["workshop", "orders"].forEach((scope) => push("local.refresh", { scope, generation: office.generation }));
};
async function workshopApi(req, res, path) {
  if (/^\/local\/api\/(order-statistics|dropzone|reports|admin|archives)/.test(path)) return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
  if (path === "/local/api/workshop/board") {
    office.loads.push(path);
    const load = office.faults.load;
    if (load && load.delay_ms) await new Promise((r) => setTimeout(r, load.delay_ms));
    if (load && load.status && load.times-- > 0) return send(res, load.status, { error_code: load.error_code, message: "Err_" + load.error_code });
    return send(res, 200, Object.assign(workshop.board(office), { catalogs_unavailable: office.faults.catalogs }));
  }
  if (path === "/local/api/workshop/outbox") return send(res, 200, workshop.outbox(office));
  const gone = /^\/local\/api\/workshop\/outbox\/(\d+)\/dismiss$/.exec(path);
  if (gone) {
    office.writes.push({ method: req.method, path });
    if (!workshop.dismiss(office, Number(gone[1]))) return send(res, 404, { error_code: "not_found", message: "Err_not_found" });
    tellWorkshop();
    return send(res, 200, workshop.outbox(office));
  }
  if (path === "/local/api/orders" && req.method === "GET") {
    const rows = workshop.rowsFor(office);
    return send(res, 200, { load_id: office.saved ? null : "orders-" + office.generation, generation: office.generation, complete: !office.saved, truncated: false, unsynced: Boolean(office.saved), rows });
  }
  const done = /^\/local\/api\/orders\/(batch|\d+)\/complete$/.exec(path);
  if (done) {
    const body = await readBody(req);
    office.writes.push({ method: req.method, path, body });
    const save = office.faults.save;
    if (save && save.delay_ms) await new Promise((r) => setTimeout(r, save.delay_ms));
    if (save && save.status) return send(res, save.status, { error_code: save.error_code, message: "Err_" + save.error_code });
    const items = done[1] === "batch" ? body.items : [{ id: Number(done[1]), expected_revision: body.expected_revision }];
    if (!Array.isArray(items) || !items.length || items.length > 50) return send(res, 400, { error_code: "validation_failed", message: "Err_validation_failed" });
    const out = workshop.complete(office, items);
    tellWorkshop();
    return send(res, 200, out);
  }
  const one = /^\/local\/api\/orders\/(\d+)$/.exec(path);
  if (one && req.method === "GET" && !office.faults[one[1]]) {
    const o = workshop.visible(office).find((x) => x.id === Number(one[1]));
    return o ? send(res, 200, Object.assign(detailFor(o), { row: projectOrder(o, false) }, office.saved ? { offline: true } : {}, office.faults.catalogs ? { catalogs_unavailable: true } : {})) : send(res, 404, { error_code: "order_not_found", message: "Err_order_not_found" });
  }
  return null;
}

async function api(req, res, path, url) {
  if (req.headers["x-printwork-local-token"] !== "qa-csrf") return send(res, 403, { error_code: "local_origin_rejected", message: "" });
  if (office.actor) {
    const handled = await officeApi(req, res, path, url);
    if (handled !== null) return handled;
  }
  if (path === "/local/api/update/status") return send(res, 200, Object.assign(updateStatus(), office.update, updating));
  if (path === "/local/api/update/start") {
    // As Core: the manifest is read first, the result comes as events.
    office.writes.push({ method: req.method, path, body: await readBody(req) });
    const tell = (s) => { updating = s; push("local.update_status", Object.assign(updateStatus(), office.update, s)); };
    tell({ state: "checking", can_retry: false });
    setTimeout(async () => { await held; tell(["soft-update-down", "soft-update-lost", "required-down"].includes(scenario) || office.faults.manifest
      ? noManifest()
      : { state: "preparing", progress_percent: 42, can_retry: false, can_exit: false }); }, 100);
    return send(res, 200, Object.assign(updateStatus(), office.update, updating));
  }
  if (path === "/local/api/update/check") {
    office.writes.push({ method: req.method, path, body: await readBody(req) });
    push("local.update_status", Object.assign(updateStatus(), { state: "checking" }));
    if (held) await held;
    const result = Object.assign(updateStatus(), scenario === "soft-update-down" ? noManifest()
      : scenario === "late-required" ? { state: "required", latest_version: "0.9.2", min_supported_version: "0.9.0", can_retry: true } : {});
    push("local.update_status", result);
    return send(res, 200, result);
  }
  if (path === "/local/api/update/exit") return send(res, 200, updateStatus());
  if (path === "/local/api/auth/resume") return send(res, 200, { status: "unauthenticated" });
  if (path === "/local/api/settings" && office.faults.settings) return send(res, 503, { error_code: "server_unavailable", message: "Err_server_unavailable" });
  if (path === "/local/api/settings" && req.method === "GET") return send(res, 200, settings);
  if (path === "/local/api/settings" && req.method === "PUT") {
    const body = await readBody(req);
    if (!["light", "dark", "auto"].includes(body.theme_mode)) return send(res, 400, { error_code: "validation_failed", message: "Err_validation_failed" });
    // As Core does: a root must stay on a NAS host it already knows.
    const roots = (s) => [s.workshop_unc_root, s.office_dropzone_unc_root, s.office_sanxuat_unc_root].map((r) => r.split("\\")[2]);
    if (roots(body).some((h) => !["10.0.0.10", "192.168.1.10", ...roots(settings)].includes(h))) return send(res, 400, { error_code: "validation_failed", message: "Err_validation_failed" });
    settings = body;
    return send(res, 200, settings);
  }
  if (path === "/local/api/routes" && req.method === "GET") { await held; return send(res, 200, { revision: "r" + revision, routes }); }
  if (path === "/local/api/routes" && req.method === "PUT") {
    const body = await readBody(req);
    if (body.expected_revision !== "r" + revision) return send(res, 409, { error_code: "stale_routes", message: "" });
    routes = body.routes.map((r) => Object.assign({ locked: false, status: "online", latency_ms: 30 }, routes.find((x) => x.endpoint_id === r.endpoint_id) || {}, r));
    revision++;
    return send(res, 200, { revision: "r" + revision, routes });
  }
  if (path === "/local/api/auth/login") {
    const body = await readBody(req);
    await held;
    const route = routes.find((r) => r.endpoint_id === body.endpoint_id);
    if (!route) return send(res, 404, { error_code: "not_found", message: "" });
    if (body.step === "probe") {
      if (route.status === "pending_lan_cert") return send(res, 200, { status: "pending_lan_cert", origin: route.origin, certificate: CERT, offer_id: "offer-cert", expires_in_ms: 30000 });
      if (scenario === "workshop-lost") {
        Object.assign(route, { status: "offline", latency_ms: null, hidden: true });
        return send(res, 200, { status: "offline", origin: route.origin });
      }
      if (scenario === "server-replaced") {
        Object.assign(route, WRONG_ID);
        return send(res, 200, { status: "deployment_mismatch", origin: route.origin });
      }
      return send(res, 200, { status: "ready", origin: route.origin, offer_id: "offer-ready", expires_in_ms: 30000 });
    }
    if (body.step === "confirm_lan_cert") {
      if (body.accept) Object.assign(route, { status: "online" });
      return send(res, 200, body.accept ? { status: "ready", origin: route.origin, offer_id: "offer-ready", expires_in_ms: 30000 } : { status: "cancelled" });
    }
    if (body.step === "credentials") {
      if (body.password === "wrong") return send(res, 401, { error_code: "ad_invalid_credentials", message: "Err_ad_invalid_credentials" });
      if (body.username === "qa.workshop" && route.endpoint_id !== "lan-workshop") return send(res, 403, { error_code: "network_zone_forbidden", message: "Err_network_zone_forbidden" });
      return send(res, 200, { status: "authenticated", user: { username: body.username, display_name: body.username, role: "coordinator" }, deployment_id: "0b1e7f7a-6a3d-4c55-9a51-2f8f0c3d9e11" });
    }
    return send(res, 400, { error_code: "validation_failed", message: "" });
  }
  if (path === "/local/api/lifecycle/close") return send(res, 204, "");
  return send(res, 404, { error_code: "not_found", message: "" });
}

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, "http://127.0.0.1");
  const path = url.pathname;
  if (path === "/local/i18n.js") return send(res, 200, "export const I18N = " + dict + ";\n", MIME[".js"]);
  if (path === "/local/api/lifecycle/stream") {
    if (office.faults.stream-- > 0) return send(res, 503, { error_code: "server_unavailable" }); // the browser gives up on this one
    res.writeHead(200, { "Content-Type": "text/event-stream", "Cache-Control": "no-store" });
    res.write(": open\n\n");
    if (softUpdate()) res.write("event: server.hello\ndata: " + JSON.stringify({ latest_version: "0.9.2", min_supported_version: "0.7.0" }) + "\n\n");
    const hb = setInterval(() => res.write(": hb\n\n"), 15000);
    res.document = url.searchParams.get("document");
    streams.add(res);
    if (early && res.document === documentId()) {
      early.forEach((text) => res.write(text));
      early = [];
    }
    req.on("close", () => { clearInterval(hb); streams.delete(res); });
    return;
  }
  if (path === "/qa/hold" || path === "/qa/release") { if (path === "/qa/hold") hold(); else release(); return send(res, 204, ""); }
  // Test driver only: {order: {id, ...fields}} edits an order as another user, {faults: {id: {status, error_code, delay_ms}}}
  // shapes detail responses, {event, data} pushes a lifecycle event. Answers with the writes received so far.
  if (path === "/qa/control") {
    const c = await readBody(req);
    if (c.order) {
      const o = office.orders.find((x) => x.id === c.order.id);
      Object.assign(o, c.order, { revision: (o.revision || 1) + 1 });
    }
    if (c.remove) office.orders = office.orders.filter((o) => o.id !== c.remove); // deleted by another user
    if (c.catalogs_down !== undefined) office.faults.catalogs = c.catalogs_down;
    if (c.fill_drafts) office.orders.filter((o) => !o.published_at).forEach((o) => { // ready to publish; the generated drafts have no operator
      Object.assign(o, { performer_username: "an.nv", performer_display_name: "An", received_date: o.received_date || office.today });
    });
    if (c.faults) office.faults = c.faults;
    if (c.urgent) office.urgent = new Set(c.urgent); // ids
    if (c.offline === true) office.saved = JSON.parse(JSON.stringify(office.orders));
    if (c.offline !== undefined) {
      const lost = c.offline ? [] : workshop.reconnect(office);
      push("local.nas_status", { ds923: c.offline ? "offline" : "online", ds918: "online" });
      lost.forEach((id) => push("order_urgent_alert", { order_id: id, alert_kind: "offline_conflict", event_id: id * 100, target_username: office.actor.username }));
      tellWorkshop();
    }
    if (c.workshop) tellWorkshop(); // the server or the file watcher changed something
    if (c.update) office.update = c.update; // fields over GET update/status
    if (c.dropzone) office.dropzone = c.dropzone;
    if (c.picked) office.picked = c.picked; // {rejected: [{rel_path, reason}]}: what the file dialog leads to
    if (c.templates) templates.set(office.actor.username, c.templates);
    if (c.duplicates) office.duplicates = c.duplicates;
    if (c.event === "session_revoked") office.signedOut = true;
    if (c.signed_out) Object.assign(office, { signedOut: true, noPage: true }); // the first load after it brings nothing
    if (c.drop_streams) streams.forEach((s) => s.destroy());
    if (office.admin) office.admin.control(c);
    if (c.event) push(c.event, c.data);
    return send(res, 200, { writes: office.writes, loads: office.loads, streams: streams.size });
  }
  // img requests: the identity is in the query. A 1x1 PNG stands for the server's image.
  const image = /^\/local\/api\/orders\/(\d+)\/thumbnail$/.exec(path);
  if (image) {
    office.writes.push({ method: "GET", path: path + url.search });
    if (url.searchParams.get("document") !== documentId() || url.searchParams.get("v") === "broken") return send(res, 503, { error_code: "thumbnail_unavailable", message: "" });
    return send(res, 200, Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==", "base64"), "image/png");
  }
  if (path.startsWith("/local/api/")) return api(req, res, path, url);
  const off = /^\/office\/(office2000|fixture)-([a-z]+-\d)\/$/.exec(path);
  if (off && office.signedOut) {
    if (office.noPage) {
      office.noPage = false;
      return send(res, 204, ""); // the browser keeps the old document on screen
    }
    office.signedOut = false;
    office.actor = null;
    resetScenario("lan-ok", url.searchParams.get("theme") || "light");
    return send(res, 200, loginPage(), MIME[".html"]);
  }
  if (off) {
    resetOffice(off[1], off[2], url.searchParams.get("theme"), url);
    documentNo++;
    early = [];
    if (!url.searchParams.has("keepLayout")) { layouts.clear(); templates.clear(); workshop.clearQueues(); }
    if (url.searchParams.has("rows")) office.orders = generateOffice2000(undefined, undefined, Number(url.searchParams.get("rows")));
    if (office.actor.role === "operator") workshop.giveWork(office, Number(url.searchParams.get("cards")));
    if (/^\d{4}-\d{2}-\d{2}$/.test(url.searchParams.get("today") || "")) office.today = url.searchParams.get("today");
    const html = themed(readFileSync(join(webui, "app.html"), "utf8")).replace("<head>", '<head>' + lossWords + '\n<meta name="pw-csrf" content="qa-csrf">\n<meta name="pw-window" content="0123456789abcdef0123456789abcdef">\n<meta name="pw-document" content="' + documentId() + '">' + (url.searchParams.has("clock") ? "" : '\n<meta name="pw-today" content="' + office.today + '">'));
    return send(res, 200, html, MIME[".html"]);
  }
  const ui = /^\/ui\/([a-z-]+)\/$/.exec(path);
  if (ui) {
    office.actor = null;
    resetScenario(ui[1], url.searchParams.get("theme") || "light");
    return send(res, 200, loginPage(), MIME[".html"]);
  }
  if (path.startsWith("/mockups/")) {
    const file = normalize(join(mockups, path.slice("/mockups/".length)));
    if (!file.startsWith(mockups) || !existsSync(file)) return send(res, 404, "", "text/plain");
    res.writeHead(200, { "Content-Type": MIME[extname(file)] || "application/octet-stream" });
    return res.end(readFileSync(file));
  }
  const file = normalize(join(webui, path));
  if (!file.startsWith(webui) || !MIME[extname(file)] || !existsSync(file)) return send(res, 404, "", "text/plain");
  return send(res, 200, readFileSync(file), MIME[extname(file)]);
});
server.listen(port, "127.0.0.1", () => console.log("http://127.0.0.1:" + server.address().port + "/ui/lan-ok/"));
