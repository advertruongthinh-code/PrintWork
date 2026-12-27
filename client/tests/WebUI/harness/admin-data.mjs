// Mock backend state & route handlers for Lat 3a Admin views (Reports, Catalog CRUD, Sessions, AD Role Mapping, Archives).
// Wire shapes follow client/tests/WebUI/harness/lat3a-contract.md sections 2-5.
import { createHash } from "node:crypto";
import { projectOrders } from "../../../src/PrintWork.Desktop/WebUI/js/gh-filter-engine.js";
import { OFFICE_PRINTERS, OFFICE_MATERIALS, OFFICE_POST } from "./office-data.mjs";
import { PRINTER_MATERIALS, PRINTER_WIDTH_MM } from "./order-writes.mjs";

const BROAD_EXACT = new Set(["S-1-1-0", "S-1-5-11", "S-1-5-32-545"]);
const BROAD_DOMAIN_RE = /^S-1-5-21-\d+-\d+-\d+-(513|514)$/i;
const sha = (s) => createHash("sha256").update(s).digest("hex");

// The column rules of the three export routes: known keys, each once, the required ones there, and the network zone for a manager only.
const FILE_COLUMNS = {
  orders: ["code", "customer", "status", "|", "version", "delivery", "printer", "material", "performer", "area", "due", "seenAt", "zone", "received", "doneAt", "dims", "qty", "finishes", "assignee", "ds923", "ds918", "note"],
  reports: ["code", "customer", "performer", "area", "doneAt", "|", "version", "printer", "material", "dims", "qty", "due", "assignee", "zone"],
  closed: ["code", "customer", "performer", "area", "doneAt", "|", "assignee", "printer", "material", "finishes", "dims", "qty", "version", "received", "due", "note"]
};
export function goodColumns(file, keys, role) {
  const all = FILE_COLUMNS[file];
  return Array.isArray(keys) && new Set(keys).size === keys.length && keys.every((k) => k !== "|" && all.includes(k) && (k !== "zone" || role === "manager")) &&
    all.slice(0, all.indexOf("|")).every((k) => keys.includes(k));
}
const goodSort = (list) => Array.isArray(list) && new Set(list.map((s) => s.key)).size === list.length && list.every((s) => FILE_COLUMNS.closed.includes(s.key) && s.key !== "|" && ["asc", "desc"].includes(s.dir));

function evalReconciliation(reports) {
  if (!reports.length) return "not_finalized";
  const latest = reports.reduce((b, r) => (r.revision_no > b.revision_no ? r : b), reports[0]);
  return latest.has_post_finalize_changes ? "has_divergence" : "matched";
}

function buildAreaBuckets(items, getter) {
  const map = new Map();
  items.forEach((i) => {
    const raw = getter(i);
    const name = raw && String(raw).trim() ? String(raw).trim() : "-";
    const key = name.toUpperCase();
    const cur = map.get(key) || { name, mm2: 0, orders: 0 };
    cur.mm2 += Number(i.area_mm2) || 0;
    cur.orders += 1;
    map.set(key, cur);
  });
  return Array.from(map.values())
    .sort((a, b) => b.mm2 - a.mm2)
    .map((b) => ({ name: b.name, area_m2: b.mm2 / 1e6, orders: b.orders }));
}

export function createAdminMock(fixture, office, url) {
  const mkCatalog = () => {
    const src = office.dataset === "fixture" ? fixture.catalogs : null;
    if (src) {
      const pmMap = new Map();
      (src.printer_materials || []).forEach((pm) => {
        const cur = pmMap.get(pm.printer_id) || { printer_id: pm.printer_id, material_ids: [], read_token: pm.read_token || ("tok-pm-" + pm.printer_id + "-1") };
        if (Array.isArray(pm.material_ids)) pm.material_ids.forEach((id) => { if (!cur.material_ids.includes(id)) cur.material_ids.push(id); });
        else if (pm.material_id !== undefined && !cur.material_ids.includes(pm.material_id)) cur.material_ids.push(pm.material_id);
        pmMap.set(pm.printer_id, cur);
      });
      return {
        printers: src.printers.map((p) => Object.assign({ read_token: "tok-p-" + p.id + "-1", delete_action: "archived", active: true }, p)),
        materials: src.materials.map((m) => Object.assign({ read_token: "tok-m-" + m.id + "-1", delete_action: "archived", active: true }, m)),
        post_processes: src.post_processes.map((pp) => Object.assign({ read_token: "tok-pp-" + pp.id + "-1", delete_action: "archived", active: true }, pp)),
        printer_materials: Array.from(pmMap.values())
      };
    }
    const mk = (list, pref, codes) => list.map((name, i) => ({
      id: i + 1,
      code: codes ? codes[i] : undefined,
      name,
      max_width_mm: codes ? PRINTER_WIDTH_MM[i] : undefined,
      active: true,
      sort_order: i + 1,
      read_token: pref + "-" + (i + 1) + "-1",
      delete_action: i === list.length - 1 ? "hard_deleted" : "archived"
    }));
    return {
      printers: mk(OFFICE_PRINTERS, "tok-p", ["TAIMES", "MIMAKI", "ROLAND", "HPLATEX"]),
      materials: mk(OFFICE_MATERIALS, "tok-m"),
      post_processes: mk(OFFICE_POST, "tok-pp"),
      printer_materials: PRINTER_MATERIALS.map((pm) => ({ printer_id: pm.printer_id, material_ids: pm.material_ids.slice(), read_token: "tok-pm-" + pm.printer_id + "-1" }))
    };
  };

  // Monthly reports: 2026-12 has live items + 2 snapshots (Rev 1 divergent, Rev 2 matched — tests owner's latest-only rule),
  // Rev 1 closed by the server and Rev 2 by hand. 2026-11 has 2 divergent snapshots, Rev 2 as an older server sends it (no kind, no count) and Rev 1 of a kind
  // the client does not know, + 2 items without file_version and expected_delivery_at, as an older server sends them, 2026-10 is empty (0 items, 0 snapshots).
  const decItems = (fixture.monthly && fixture.monthly.live_items ? fixture.monthly.live_items : []).map((x) => {
    const o = fixture.orders.find((y) => y.id === x.order_id);
    const listed = office.orders.find((y) => y.id === x.order_id);
    // Same code as in the order list, which the detail panel shows. Orders of the fixture dataset call it code.
    return Object.assign({ file_version: o.file_version, expected_delivery_at: o.expected_delivery_at }, x, { order_code: listed.order_code || listed.code });
  });
  const decArea = decItems.reduce((s, i) => s + (Number(i.area_mm2) || 0), 0);
  const months = {
    "2026-12": {
      live_items: decItems,
      reports: [
        {
          id: 202, year_month: "2026-12", revision_no: 2,
          created_by_username: "minh.pm", created_by_display_name: "Ph\u1ea1m Minh",
          total_orders: decItems.length, total_area_mm2: decArea,
          has_post_finalize_changes: false, kind: "manual", changed_orders: 0, created_at: Date.parse("2026-12-16T08:30:00+07:00"),
          network_zone: "office_lan"
        },
        {
          id: 201, year_month: "2026-12", revision_no: 1,
          created_by_username: "system:auto", created_by_display_name: "H\u1ec7 th\u1ed1ng",
          total_orders: Math.max(0, decItems.length - 1), total_area_mm2: Math.max(0, decArea - 2000000),
          has_post_finalize_changes: true, kind: "auto", changed_orders: 1, created_at: Date.parse("2026-12-12T17:10:00+07:00")
        }
      ]
    },
    "2026-11": {
      live_items: [
        {
          order_id: 901, order_code: "PW-901", customer_name: "Cty Th\u00e1ng 11",
          assignee_username: "ha.lt", assignee_display_name: "L\u00ea Thu H\u00e0",
          performer_username: "an.nv", performer_display_name: "  Nguy\u1ec5n V\u0103n An ",
          printer_code: "TAIMES", printer_name: "Taimes T5",
          material_name: "B\u1ea1t Hiflex",
          width_mm: 2000, height_mm: 1500, quantity: 2, area_mm2: 6000000,
          done_at: Date.parse("2026-11-20T14:00:00+07:00"), last_network_zone: "workshop_lan"
        },
        {
          order_id: 902, order_code: "PW-902", customer_name: "Kh\u00e1ch Kh\u00f4ng T\u00ean Th\u1ee3",
          assignee_username: "minh.pm", assignee_display_name: "Ph\u1ea1m Minh",
          performer_username: "", performer_display_name: "   ",
          printer_code: "TAIMES", printer_name: "taimes t5",
          material_name: "Decal PP",
          width_mm: 1000, height_mm: 500, quantity: 1, area_mm2: 500000,
          done_at: Date.parse("2026-11-25T16:30:00+07:00"), last_network_zone: "office_lan"
        }
      ],
      reports: [
        {
          id: 199, year_month: "2026-11", revision_no: 2,
          created_by_username: "minh.pm", created_by_display_name: "Ph\u1ea1m Minh",
          total_orders: 1, total_area_mm2: 6000000,
          has_post_finalize_changes: true, created_at: Date.parse("2026-11-28T17:00:00+07:00"),
          network_zone: "office_lan"
        },
        {
          id: 198, year_month: "2026-11", revision_no: 1,
          created_by_username: "minh.pm", created_by_display_name: "Ph\u1ea1m Minh",
          total_orders: 1, total_area_mm2: 6000000,
          has_post_finalize_changes: true, kind: "constructor", changed_orders: 3, created_at: Date.parse("2026-11-27T17:00:00+07:00"),
          network_zone: "office_lan"
        }
      ]
    },
    "2026-10": { live_items: [], reports: [] },
    // Changed before migration 0010 counted: a known kind without a number.
    "2026-08": {
      live_items: [],
      reports: [{
        id: 197, year_month: "2026-08", revision_no: 1, created_by_username: "minh.pm", created_by_display_name: "Ph\u1ea1m Minh",
        total_orders: 1, total_area_mm2: 6000000, has_post_finalize_changes: true, kind: "manual", created_at: Date.parse("2026-09-01T08:00:00+07:00"),
        network_zone: "office_lan"
      }]
    }
  };

  const nowMs = Date.now();
  const sessions = [
    {
      id: 10, username: "minh.pm", display_name: "Ph\u1ea1m Minh", role_code: "manager",
      device_id: "DESKTOP-MGR-01", created_at: nowMs - 5 * 60 * 1000,
      expires_at: nowMs + 8 * 3600 * 1000, revoked_at: null, revoked_by: null,
      created_network_zone: "office_lan", last_network_zone: "office_lan"
    },
    {
      id: 11, username: "ha.lt", display_name: "L\u00ea Thu H\u00e0", role_code: "coordinator",
      device_id: "PC-COORD-02", created_at: nowMs - 110 * 60 * 1000,
      expires_at: nowMs + 370 * 60 * 1000, revoked_at: null, revoked_by: null,
      created_network_zone: "office_lan", last_network_zone: "external_internet"
    },
    {
      id: 12, username: "an.nv", display_name: "Nguy\u1ec5n V\u0103n An", role_code: "operator",
      device_id: "RIP-WIN7-01", created_at: nowMs - 135 * 60 * 1000,
      expires_at: nowMs + 345 * 60 * 1000, revoked_at: null, revoked_by: null,
      created_network_zone: "workshop_lan", last_network_zone: "workshop_lan"
    },
    {
      id: 13, username: "binh.tv", display_name: "Tr\u1ea7n B\u00ecnh", role_code: "operator",
      device_id: "RIP-WIN7-02", created_at: nowMs - 130 * 60 * 1000,
      expires_at: nowMs + 350 * 60 * 1000, revoked_at: null, revoked_by: null,
      created_network_zone: "workshop_lan", last_network_zone: "workshop_lan"
    },
    // The server lists ended sessions too, until its daily purge.
    {
      id: 14, username: "ha.lt", display_name: "L\u00ea Thu H\u00e0", role_code: "coordinator",
      device_id: "PC-COORD-OLD", created_at: nowMs - 200 * 60 * 1000,
      expires_at: nowMs + 280 * 60 * 1000, revoked_at: nowMs - 60 * 60 * 1000, revoked_by: "minh.pm",
      created_network_zone: "office_lan", last_network_zone: "office_lan"
    },
    {
      id: 15, username: "an.nv", display_name: "Nguy\u1ec5n V\u0103n An", role_code: "operator",
      device_id: "RIP-WIN7-OLD", created_at: nowMs - 600 * 60 * 1000,
      expires_at: nowMs - 120 * 60 * 1000, revoked_at: null, revoked_by: null,
      created_network_zone: "workshop_lan", last_network_zone: "workshop_lan"
    }
  ];

  const baseEntries = (fixture.role_mapping && fixture.role_mapping.entries ? fixture.role_mapping.entries : [
    { sid: "S-1-5-21-1111111111-2222222222-3333333333-1105", kind: "group", role: "manager", display_name_snapshot: "Administration Dept." },
    { sid: "S-1-5-21-1111111111-2222222222-3333333333-1106", kind: "group", role: "coordinator", display_name_snapshot: "Coordinators" },
    { sid: "S-1-5-21-1111111111-2222222222-3333333333-1107", kind: "group", role: "operator", display_name_snapshot: "Workshop Operators" }
  ]).map((e) => Object.assign({}, e));

  const permHash = (entries) => sha(entries.map((e) => e.sid + "|" + e.kind + "|" + e.role).sort().join("\n"));
  let rmEntries = baseEntries;
  let rmRev = sha(JSON.stringify(rmEntries));
  let rmHash = permHash(rmEntries);
  let rmUpdated = "2026-12-16T01:00:00Z";

  const archivesList = (fixture.archives || []).map((a, idx) => {
    const projected = projectOrders(a.orders || [], fixture.catalogs);
    const totalArea = (a.orders || []).reduce((s, o) => s + (Number(o.area_mm2) || 0), 0);
    return {
      archive_id: a.archive_id,
      file: idx === 0 ? "archive-2026-08_2026-09.zip" : "archive-2026-06_2026-07.zip",
      range: idx === 0 ? "08/2026 \u2013 09/2026" : "06/2026 \u2013 07/2026",
      created_at: Date.parse(idx === 0 ? "2026-10-05T09:00:00+07:00" : "2026-08-05T09:00:00+07:00"),
      created_by: "Ph\u1ea1m Minh",
      area_mm2: totalArea,
      rows: projected,
      details: a.details || {}
    };
  });

  const state = {
    catalogs: mkCatalog(),
    tokSeq: 2,
    nextCatId: 50,
    months,
    reportLoadSeq: 1,
    activeReportLoadId: null,
    activeReportMonth: null,
    activeReportSnapIds: new Set(),
    nextSnapId: 300,
    settings: { file_retention_days: 30, monthly_auto_close: false, network_zone: "office_lan" },
    sessions,
    currentSessionId: 10,
    archivesSupported: !(url && url.searchParams.get("archives") === "off"),
    archives: archivesList,
    roleMapping: () => ({ schema_version: 1, updated_utc: rmUpdated, revision: rmRev, hash: rmHash, entries: rmEntries })
  };

  const live = () => state.sessions.filter((s) => !s.revoked_at && s.expires_at > Date.now());
  const revoke = (s) => Object.assign(s, { revoked_at: Date.now(), revoked_by: office.actor.username });

  function zonesCount() {
    const counts = { office_lan: 0, workshop_lan: 0, external_internet: 0 };
    live().forEach((s) => {
      const z = s.last_network_zone || s.created_network_zone;
      if (Object.prototype.hasOwnProperty.call(counts, z)) counts[z]++;
    });
    return counts;
  }

  function control(c) {
    if (c.archivesSupported !== undefined) state.archivesSupported = Boolean(c.archivesSupported);
    if (c.mutateCatalog) {
      const { kind, id, name, max_width_mm, delete_action, material_ids, active } = c.mutateCatalog;
      if (kind === "printer_materials") {
        const pm = state.catalogs.printer_materials.find((x) => x.printer_id === id);
        if (pm) {
          if (Array.isArray(material_ids)) pm.material_ids = material_ids.slice();
          pm.read_token = "tok-pm-" + id + "-" + (state.tokSeq++);
        }
      } else {
        const list = state.catalogs[kind === "post-processes" ? "post_processes" : kind] || [];
        const item = list.find((x) => x.id === id);
        if (item) {
          if (name !== undefined) item.name = name;
          if (max_width_mm !== undefined) item.max_width_mm = max_width_mm;
          if (active !== undefined) item.active = active;
          if (delete_action !== undefined) item.delete_action = delete_action;
          item.read_token = "tok-" + kind + "-" + id + "-" + (state.tokSeq++);
        }
      }
    }
    if (c.sessionAgeMin !== undefined) state.sessions.find((s) => s.id === state.currentSessionId).created_at = Date.now() - c.sessionAgeMin * 60000;
    if (c.mutateRoleMapping) {
      if (Array.isArray(c.mutateRoleMapping.entries)) rmEntries = c.mutateRoleMapping.entries.map((e) => Object.assign({}, e));
      rmRev = sha(JSON.stringify(rmEntries) + "-" + (state.tokSeq++));
      rmHash = permHash(rmEntries);
    }
    if (c.mutateReportLive) {
      const { year_month, addItem } = c.mutateReportLive;
      if (!state.months[year_month]) state.months[year_month] = { live_items: [], reports: [] };
      if (addItem) state.months[year_month].live_items.unshift(addItem);
      state.months[year_month].reports.forEach((r) => { r.has_post_finalize_changes = true; if (r.changed_orders !== undefined) r.changed_orders += 1; });
    }
  }

  async function handle(req, res, path, reqUrl, send, readBody, push) {
    const role = office.actor ? office.actor.role : "coordinator";
    const isMgr = role === "manager";
    const isOff = role === "manager" || role === "coordinator";

    // ----- Reports -----
    if (path === "/local/api/reports/monthly" && req.method === "GET") {
      if (!isOff || office.faults.reportsPerm === 403) return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
      const ym = reqUrl.searchParams.get("year_month") || "2026-12";
      office.loads.push(path + reqUrl.search);
      const rf = (office.faults.reportsByMonth && office.faults.reportsByMonth[ym]) || office.faults.reports;
      if (rf && rf.delay_ms) await new Promise((r) => setTimeout(r, rf.delay_ms));
      if (rf && rf.status && (rf.times === undefined || rf.times-- > 0)) return send(res, rf.status, { error_code: rf.error_code, message: "Err_" + rf.error_code });
      const m = state.months[ym] || { live_items: [], reports: [] };
      const items = m.live_items.map((x) => {
        const copy = Object.assign({}, x);
        if (!isMgr) delete copy.last_network_zone;
        return copy;
      });
      const reps = m.reports.map((r) => {
        const copy = Object.assign({}, r);
        if (!isMgr) delete copy.network_zone;
        return copy;
      });
      const lid = office.faults.reportsUnsettled ? null : "rep-" + (state.reportLoadSeq++); // null: orders kept changing during the load
      state.activeReportLoadId = lid;
      state.activeReportMonth = ym;
      state.activeReportSnapIds = new Set(reps.map((r) => r.id));
      return send(res, 200, {
        load_id: lid,
        year_month: ym,
        reconciliation: evalReconciliation(reps),
        live_total_orders: items.length,
        live_total_area_mm2: items.reduce((s, i) => s + (Number(i.area_mm2) || 0), 0),
        live_items: items,
        reports: reps,
        performer_area: buildAreaBuckets(items, (i) => i.performer_display_name),
        printer_area: buildAreaBuckets(items, (i) => i.printer_name)
      });
    }

    const finMatch = /^\/local\/api\/reports\/monthly\/(\d{4}-\d{2})\/finalize$/.exec(path);
    if (finMatch && req.method === "POST") {
      if (!isOff) return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
      const ym = finMatch[1];
      office.writes.push({ method: "POST", path });
      const ff = office.faults.finalize; // {delay_ms, status, error_code, saved, late_ms}: saved says the server wrote it before the link dropped, late_ms that it did so later
      if (ff && ff.delay_ms) await new Promise((r) => setTimeout(r, ff.delay_ms));
      if (ff && ff.status && !ff.saved && !ff.late_ms) return send(res, ff.status, { error_code: ff.error_code, message: "Err_" + ff.error_code });
      if (!state.months[ym]) state.months[ym] = { live_items: [], reports: [] };
      const m = state.months[ym];
      const nextRev = m.reports.reduce((mx, r) => Math.max(mx, r.revision_no), 0) + 1;
      const report = {
        id: state.nextSnapId++,
        year_month: ym,
        revision_no: nextRev,
        created_by_username: office.actor.username,
        created_by_display_name: office.actor.display_name,
        total_orders: m.live_items.length,
        total_area_mm2: m.live_items.reduce((s, i) => s + (Number(i.area_mm2) || 0), 0),
        has_post_finalize_changes: false,
        kind: "manual",
        changed_orders: 0,
        created_at: Date.parse(office.today + "T10:00:00+07:00"),
        network_zone: isMgr ? "office_lan" : undefined
      };
      if (ff && ff.late_ms) setTimeout(() => m.reports.unshift(report), ff.late_ms);
      else m.reports.unshift(report);
      state.activeReportLoadId = null;
      if (ff && ff.status) return send(res, ff.status, { error_code: ff.error_code, message: "Err_" + ff.error_code });
      return send(res, 201, { report, items: m.live_items.map(({ file_version, expected_delivery_at, ...rest }) => rest) }); // a closed month keeps neither
    }

    const snapExp = /^\/local\/api\/reports\/monthly\/(\d+)\/xlsx$/.exec(path);
    if (snapExp && req.method === "POST") {
      if (!isOff) return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
      const snapId = Number(snapExp[1]);
      const body = await readBody(req);
      office.writes.push({ method: "POST", path, snapId, body });
      if ((body.columns && !goodColumns("closed", body.columns, role)) || (body.sort && !goodSort(body.sort)) || JSON.stringify(body).length > 1024) return send(res, 400, { error_code: "validation_failed", message: "Err_validation_failed" });
      const ef = office.faults.reportExport;
      if (ef) return send(res, ef.status, { error_code: ef.error_code, message: "Err_" + ef.error_code });
      if (!state.activeReportSnapIds.has(snapId)) return send(res, 404, { error_code: "not_found", message: "Err_not_found" });
      return send(res, 200, { saved: true });
    }

    if (path === "/local/api/reports/monthly/live/export" && req.method === "POST") {
      if (!isOff) return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
      const body = await readBody(req);
      office.writes.push({ method: "POST", path, body });
      if (!body.load_id || body.load_id !== state.activeReportLoadId) return send(res, 409, { error_code: "stale_view", message: "Err_stale_view" });
      const ef = office.faults.reportExport;
      if (ef) return send(res, ef.status, { error_code: ef.error_code, message: "Err_" + ef.error_code });
      if ((body.format !== "csv" && body.format !== "xlsx") || (body.columns && !goodColumns("reports", body.columns, role))) return send(res, 400, { error_code: "validation_failed", message: "Err_validation_failed" });
      return send(res, 200, { saved: true });
    }

    // ----- Catalogs -----
    if (path === "/local/api/catalogs" && req.method === "GET" && !office.faults.catalogs) {
      return send(res, 200, state.catalogs);
    }

    const pmRoute = /^\/local\/api\/catalogs\/printers\/(\d+)\/materials$/.exec(path);
    if (pmRoute && req.method === "PUT") {
      if (!isOff || office.faults.catalogPerm === 403) return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
      const pid = Number(pmRoute[1]);
      const body = await readBody(req);
      office.writes.push({ method: "PUT", path, body });
      let pm = state.catalogs.printer_materials.find((x) => x.printer_id === pid);
      if (!pm) {
        pm = { printer_id: pid, material_ids: [], read_token: "" };
        state.catalogs.printer_materials.push(pm);
      }
      if (pm.read_token && body.expected_token !== pm.read_token) return send(res, 409, { error_code: "revision_conflict", message: "Err_revision_conflict" });
      pm.material_ids = Array.isArray(body.material_ids) ? body.material_ids.slice() : [];
      pm.read_token = "tok-pm-" + pid + "-" + (state.tokSeq++);
      push("catalog.updated", {});
      return send(res, 200, { read_token: pm.read_token, material_ids: pm.material_ids });
    }

    const catCreate = /^\/local\/api\/catalogs\/(printers|materials|post-processes)$/.exec(path);
    if (catCreate && req.method === "POST") {
      if (!isOff || office.faults.catalogPerm === 403) return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
      const kind = catCreate[1];
      const list = state.catalogs[kind === "post-processes" ? "post_processes" : kind];
      const body = await readBody(req);
      office.writes.push({ method: "POST", path, body });
      if (!body.name || !String(body.name).trim()) return send(res, 400, { error_code: "validation_failed", message: "Err_validation_failed" });
      const id = state.nextCatId++;
      const item = {
        id,
        name: String(body.name).trim(),
        active: true,
        sort_order: body.sort_order || list.length + 1,
        read_token: "tok-" + kind + "-" + id + "-" + (state.tokSeq++),
        delete_action: "hard_deleted"
      };
      if (kind === "printers") {
        item.code = String(body.code || "").trim().toUpperCase();
        item.max_width_mm = Number(body.max_width_mm) || 3200;
        state.catalogs.printer_materials.push({ printer_id: id, material_ids: [], read_token: "tok-pm-" + id + "-" + (state.tokSeq++) });
      }
      list.push(item);
      push("catalog.updated", {});
      return send(res, 201, item);
    }

    const catItem = /^\/local\/api\/catalogs\/(printers|materials|post-processes)\/(\d+)$/.exec(path);
    if (catItem && (req.method === "PATCH" || req.method === "DELETE")) {
      if (office.faults.catalogDelay) await new Promise((r) => setTimeout(r, office.faults.catalogDelay));
      while (office.faults.catalogHold) await new Promise((r) => setTimeout(r, 20)); // until the test sets other faults
      if (!isOff || office.faults.catalogPerm === 403) return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
      const kind = catItem[1];
      const id = Number(catItem[2]);
      const list = state.catalogs[kind === "post-processes" ? "post_processes" : kind];
      const item = list.find((x) => x.id === id);
      if (!item) return send(res, 404, { error_code: "catalog_item_not_found", message: "Err_catalog_item_not_found" });
      if (req.method === "PATCH") {
        const body = await readBody(req);
        office.writes.push({ method: "PATCH", path, body });
        if (body.expected_token !== item.read_token) return send(res, 409, { error_code: "revision_conflict", message: "Err_revision_conflict" });
        if (office.faults.catalogRefuse) return send(res, 400, { error_code: "validation_failed", message: "Err_validation_failed" });
        if (body.name !== undefined) item.name = String(body.name).trim();
        if (body.max_width_mm !== undefined) item.max_width_mm = Number(body.max_width_mm);
        if (body.active !== undefined) item.active = Boolean(body.active);
        if (body.sort_order !== undefined) item.sort_order = Number(body.sort_order);
        item.read_token = "tok-" + kind + "-" + id + "-" + (state.tokSeq++);
        push("catalog.updated", {});
        return send(res, 200, item);
      }
      const expTok = reqUrl.searchParams.get("expected_token");
      const expAct = reqUrl.searchParams.get("expected_action");
      office.writes.push({ method: "DELETE", path, expTok, expAct });
      // faults.catalogDeleteFailsFrom: this delete and the later ones fail, counted from 1
      if (office.faults.catalogDeleteFailsFrom && --office.faults.catalogDeleteFailsFrom <= 0) return send(res, 503, { error_code: "server_unavailable", message: "Err_server_unavailable" });
      if (expTok !== item.read_token || expAct !== item.delete_action) return send(res, 409, { error_code: "revision_conflict", message: "Err_revision_conflict" });
      if (expAct === "hard_deleted") list.splice(list.indexOf(item), 1);
      else {
        item.active = false;
        item.read_token = "tok-" + kind + "-" + id + "-" + (state.tokSeq++);
      }
      push("catalog.updated", {});
      return send(res, 200, { action: expAct, id });
    }

    // ----- Admin Sessions (manager only) -----
    // faults.adminSettings: {status, error_code} for the read; oldServer: it does not know the switch. faults.autoClose, for the change:
    // {status, error_code, delay_ms, saved}, saved says the server wrote it before the link dropped.
    if (path === "/local/api/admin/settings") {
      if (!isMgr) return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
      const gf = office.faults.adminSettings || {};
      if (req.method === "PUT") {
        const body = await readBody(req);
        office.writes.push({ method: "PUT", path, body });
        const pf = office.faults.autoClose || {};
        if (pf.delay_ms) await new Promise((r) => setTimeout(r, pf.delay_ms));
        if (!pf.status || pf.saved) Object.assign(state.settings, body);
        if (pf.status) return send(res, pf.status, { error_code: pf.error_code, message: "Err_" + pf.error_code });
      } else {
        office.loads.push(path);
        if (gf.status) return send(res, gf.status, { error_code: gf.error_code, message: "Err_" + gf.error_code });
      }
      const { monthly_auto_close, ...old } = state.settings;
      return send(res, 200, gf.oldServer ? old : state.settings);
    }

    if (path === "/local/api/admin/sessions" && req.method === "GET") {
      if (!isMgr || office.faults.adminPerm === 403) return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
      return send(res, 200, { items: state.sessions, current_session_id: state.currentSessionId, active_by_zone: zonesCount() });
    }
    const revOne = /^\/local\/api\/admin\/sessions\/(\d+)\/revoke$/.exec(path);
    if (revOne && req.method === "POST") {
      if (!isMgr) return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
      const sid = Number(revOne[1]);
      office.writes.push({ method: "POST", path });
      const found = state.sessions.find((s) => s.id === sid);
      if (!found) return send(res, 404, { error_code: "catalog_item_not_found", message: "Err_catalog_item_not_found" });
      revoke(found);
      return send(res, 204, "");
    }
    if (path === "/local/api/admin/sessions/batch-revoke" && req.method === "POST") {
      if (!isMgr) return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
      const body = await readBody(req);
      office.writes.push({ method: "POST", path, body });
      const ids = Array.isArray(body.session_ids) ? body.session_ids : [];
      const succeeded = [];
      const failed = [];
      ids.forEach((sid) => {
        const found = state.sessions.find((s) => s.id === sid);
        if (found && !(office.faults.revokeGone || []).includes(sid)) {
          succeeded.push({ session_id: sid, outcome: found.revoked_at ? "already_revoked" : "revoked" });
          revoke(found);
        } else failed.push({ session_id: sid, status_code: 404 });
      });
      return send(res, 200, { succeeded, failed });
    }
    if (path === "/local/api/admin/sessions/revoke-all" && req.method === "POST") {
      if (!isMgr) return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
      office.writes.push({ method: "POST", path });
      const open = state.sessions.filter((s) => !s.revoked_at);
      const n = open.length;
      open.forEach(revoke); // the manager's own session too, as the server does
      office.signedOut = true;
      setTimeout(() => push("session_revoked", {}), 20);
      return send(res, 200, { revoked_count: n });
    }

    // ----- Admin Role Mapping (manager + office_lan only) -----
    if (path === "/local/api/admin/role-mapping" && req.method === "GET") {
      if (!isMgr || office.faults.adminPerm === 403) return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
      const zone = office.faults.roleMappingZone;
      if (office.faults.roleMappingDelay) await new Promise((r) => setTimeout(r, office.faults.roleMappingDelay));
      if (zone === 403) return send(res, 403, { error_code: "network_zone_forbidden", message: "Err_network_zone_forbidden" });
      return send(res, 200, Object.assign(state.roleMapping(), office.faults.roleMappingRevokesAll ? {} : { revokes_changed_only: true }));
    }
    if (path === "/local/api/admin/role-mapping" && req.method === "PUT") {
      if (!isMgr || office.faults.adminPerm === 403) return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
      if (office.faults.roleMappingZone === 403) return send(res, 403, { error_code: "network_zone_forbidden", message: "Err_network_zone_forbidden" });
      const body = await readBody(req);
      office.writes.push({ method: "PUT", path, body });
      if (office.faults.roleMappingDrift) return send(res, 409, { error_code: "role_mapping_drift", message: "Err_role_mapping_drift" });
      // Any save, labels included, from a login older than 15 minutes ends that session before anything is written.
      if (Date.now() - state.sessions.find((s) => s.id === state.currentSessionId).created_at > 15 * 60000) {
        office.signedOut = true;
        setTimeout(() => push("session_revoked", { reason: "role_mapping_not_saved" }), 20);
        return send(res, 401, { error_code: "session_revoked", message: "Err_session_revoked" });
      }
      if (body.expected_revision !== rmRev) return send(res, 409, { error_code: "revision_conflict", message: "Err_revision_conflict" });
      const next = Array.isArray(body.entries) ? body.entries : [];
      if (!next.some((e) => e.role === "manager")) return send(res, 400, { error_code: "validation_failed", message: "Err_validation_failed" });
      for (const e of next) {
        const up = String(e.sid || "").trim().toUpperCase();
        if (BROAD_EXACT.has(up) || BROAD_DOMAIN_RE.test(up)) return send(res, 400, { error_code: "validation_failed", message: "Err_validation_failed" });
      }
      const nextHash = permHash(next);
      // An older server (faults.roleMappingRevokesAll) signs everyone out. The present one keeps the saver and whoever keeps their role;
      // the sessions here have no SIDs, so a changed entry stands for everyone of its old role.
      const changed = nextHash !== rmHash;
      const reauth = changed && Boolean(office.faults.roleMappingRevokesAll);
      const lost = rmEntries.filter((o) => !next.some((e) => permHash([e]) === permHash([o]))).map((o) => o.role);
      const hit = reauth ? state.sessions.filter((s) => !s.revoked_at)
        : live().filter((s) => s.id !== state.currentSessionId && lost.includes(s.role_code));
      rmEntries = next.map((e) => ({ sid: e.sid, kind: e.kind, role: e.role, display_name_snapshot: e.display_name_snapshot || null }));
      rmRev = sha(JSON.stringify(rmEntries) + "-" + (state.tokSeq++));
      rmHash = nextHash;
      rmUpdated = "2026-12-16T03:00:00Z";
      if (!reauth || !office.faults.keepSessionAfterReauth) hit.forEach(revoke);
      if (reauth && !office.faults.keepSessionAfterReauth) {
        office.signedOut = true;
        setTimeout(() => push("session_revoked", { reason: "role_mapping_changed" }), 20);
      }
      return send(res, 200, Object.assign(state.roleMapping(), { reauth_required: reauth, sessions_revoked: hit.length }));
    }

    // ----- Archives (manager & coordinator) -----
    if (path.startsWith("/local/api/archives/")) {
      if (!isOff || office.faults.archivesPerm === 403) return send(res, 403, { error_code: "forbidden_role", message: "Err_forbidden_role" });
      if (path === "/local/api/archives/capabilities" && req.method === "GET") {
        return send(res, 200, { supported: state.archivesSupported });
      }
      if (path === "/local/api/archives/mock" && req.method === "GET") {
        if (!state.archivesSupported) return send(res, 404, { error_code: "not_found", message: "Err_not_found" });
        const out = state.archives.map((a) => ({
          archive_id: a.archive_id,
          file: a.file,
          range: a.range,
          created_at: a.created_at,
          created_by: a.created_by,
          area_mm2: a.area_mm2,
          rows: a.rows.map((r) => {
            const copy = Object.assign({}, r);
            if (!isMgr) delete copy.zone;
            return copy;
          }),
          details: a.details
        }));
        return send(res, 200, { archives: out });
      }
      return send(res, 404, { error_code: "not_found", message: "Err_not_found" });
    }

    return null;
  }

  return { handle, control };
}
