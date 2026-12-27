// Office data for the QA harness: projects OrderRecord-shaped orders into the Core WebOrderRow shape
// (client/src/PrintWork.Core/Contracts/WebOrderModels.cs, WebOrderProjector.cs) and generates the deterministic
// office-2000 set mirroring OfficeQaDataset.Generate (seed 20261225, anchor 2026-12-16).
const VN_MS = 7 * 3600 * 1000;
const pad = (n) => String(n).padStart(2, "0");

function vn(ms) {
  const d = new Date(ms + VN_MS);
  return { y: d.getUTCFullYear(), m: d.getUTCMonth() + 1, d: d.getUTCDate(), h: d.getUTCHours(), mi: d.getUTCMinutes() };
}
// "dd/MM/yyyy hh:mm tt", InvariantCulture, as ClientXlsxExporter.FormatExpectedDelivery12h.
export function fmt12(ms) {
  const p = vn(ms);
  const h = p.h % 12 === 0 ? 12 : p.h % 12;
  return pad(p.d) + "/" + pad(p.m) + "/" + p.y + " " + pad(h) + ":" + pad(p.mi) + " " + (p.h < 12 ? "AM" : "PM");
}
const blank = (v) => (v === null || v === undefined || String(v).trim() === "" ? null : v);

// Status group as gh-filter-engine deriveStatusGroup reads the fixture (ds918 "synced") and as WebOrderProjector
// reads the server (ds918 "ready").
function statusGroup(o) {
  if (o.status === "done" || o.status === "cancelled") return o.status;
  if (o.published_at === null || o.published_at === undefined) return "draft";
  return o.ds918_status === "synced" || o.ds918_status === "ready" || o.ds918_synced === true ? "ready" : "sync";
}

export function projectOrder(o, includeZone) {
  const draft = o.published_at === null || o.published_at === undefined || !(o.file_version >= 1);
  const rec = blank(o.received_date);
  const width = o.width_mm;
  const height = o.length_mm !== undefined ? o.length_mm : o.height_mm;
  const row = {
    id: o.id,
    revision: o.revision || 1,
    file_version: o.file_version || 0,
    file_generation: o.file_generation || null,
    path_source_type: o.path_source_type === undefined ? "dropzone" : o.path_source_type,
    code: o.order_code || o.code,
    version: draft ? null : "V" + o.file_version,
    version_sort: draft ? 0 : o.file_version,
    customer: blank(o.customer_name),
    status: statusGroup(o),
    printer: blank(o.printer_name),
    material: blank(o.material_name),
    performer: blank(o.performer_display_name) || blank(o.performer_username),
    area: o.area_mm2 === null || o.area_mm2 === undefined ? null : (o.area_mm2 / 1e6).toFixed(2),
    area_sort: o.area_mm2 === undefined ? null : o.area_mm2,
    due: o.expected_delivery_at ? fmt12(o.expected_delivery_at * 1000) : null,
    due_sort: o.expected_delivery_at || null,
    seenAt: o.seen_at ? fmt12(o.seen_at) : null,
    seenAt_sort: o.seen_at || null,
    received: rec ? rec.slice(8, 10) + "/" + rec.slice(5, 7) + "/" + rec.slice(0, 4) : null,
    received_sort: rec,
    doneAt: o.done_at ? fmt12(o.done_at) : null,
    doneAt_sort: o.done_at || null,
    dims: width && height ? width + " x " + height + " mm" : null,
    qty: o.quantity === undefined ? null : o.quantity,
    finishes: Array.isArray(o.post_process_names) ? o.post_process_names.slice() : [],
    assignee: blank(o.assignee_display_name) || blank(o.assignee_username),
    ds923: o.status === "pending" && !o.published_at && o.path_source_type === null ? "awaiting_file" : o.ds923_status || "",
    ds918: o.published_at ? o.ds918_status || "" : "in_dropzone",
    note: blank(o.note),
    delivery: o.delivery_summary ? o.delivery_summary.aggregate_state : null,
    delivery_summary: o.delivery_summary || null,
    delivery_seq: o.delivery_seq === undefined ? null : o.delivery_seq,
    performer_username: o.performer_username || null,
    assignee_username: o.assignee_username || ""
  };
  if (includeZone) row.zone = o.last_network_zone || null;
  return row;
}

// SplitMix64 identical to OfficeQaDataset.SplitMix64.
function splitMix(seed) {
  let state = BigInt(seed);
  const M = (1n << 64n) - 1n;
  return (max) => {
    state = (state + 0x9E3779B97F4A7C15n) & M;
    let z = state;
    z = ((z ^ (z >> 30n)) * 0xBF58476D1CE4E5B9n) & M;
    z = ((z ^ (z >> 27n)) * 0x94D049BB133111EBn) & M;
    z ^= z >> 31n;
    return Number(z % BigInt(max));
  };
}

const CUSTOMERS = ["C\u00f4ng ty TNHH \u0110\u1ea1i Nam", "Cty An Ph\u00e1t", "Shop Minh \u0110\u1ee9c", "Nh\u00e0 s\u00e1ch H\u1ed3ng H\u1ebfn", "Qu\u00e1n c\u00e0 ph\u00ea S\u00e1ng", "Tr\u01b0\u1eddng THPT L\u00ea L\u1ee5a",
  "Ng\u00e2n h\u00e0ng Vi\u1ec7t \u00d3", "Si\u00eau th\u1ecb B\u00ecnh Minh", "Kh\u00e1ch s\u1ea1n S\u00f4ng H\u1ebfu", "Studio \u00c1nh D\u01b0\u01a1ng", "Ph\u00f2ng kh\u00e1m Thi\u1ec7n T\u00e2m", "Nh\u00e0 h\u00e0ng Bi\u1ec3n \u0110\u00f4ng"];
const ASSIGNEES = [["ha.lt", "L\u00ea Thu H\u00e0"], ["minh.pm", "Ph\u1ea1m Minh"], ["lan.nt", "Nguy\u1ec5n Th\u1ecb Lan"]];
const PERFORMERS = [["an.nv", "Nguy\u1ec5n V\u0103n An"], ["binh.tq", "Tr\u1ea7n Qu\u1ed1c B\u00ecnh"], ["cuong.lv", "L\u00ea V\u0103n C\u01b0\u1eddng"]];
const GROUPS = ["draft", "sync", "ready", "done", "cancelled"];
const ZONES = ["office_lan", "workshop_lan", "external_internet"];
export const OFFICE_PRINTERS = ["Taimes T5", "Mimaki JV100", "Roland VG3", "HP Latex 365"];
export const OFFICE_MATERIALS = ["B\u1ea1t Hiflex", "Decal PP", "Decal trong", "Canvas", "Backlit", "Gi\u1ea5y \u1ea3nh"];
export const OFFICE_POST = ["\u0110\u1ee5c khoen", "C\u00e1n m\u1edd", "C\u00e1n b\u00f3ng", "B\u1ebf demi"];

// Same draw order as OfficeQaDataset.Generate so both sides agree on values.
export function generateOffice2000(seed = 20261225, anchorIso = "2026-12-16", count = 2000) {
  const next = splitMix(seed);
  const anchorMs = Date.parse(anchorIso + "T00:00:00+07:00");
  const out = [];
  for (let i = 0; i < count; i++) {
    const printer = OFFICE_PRINTERS[i % 4];
    const material = OFFICE_MATERIALS[Math.floor(i / 4) % 6];
    const group = GROUPS[i % 5];
    const dayBack = next(365);
    const receivedMs = anchorMs - dayBack * 86400000;
    const recIso = new Date(receivedMs + VN_MS).toISOString().slice(0, 10);
    const createdAt = receivedMs + next(10 * 3600) * 1000 + i;
    const [aUser, aName] = ASSIGNEES[next(3)];
    const width = 500 + next(30) * 100;
    const height = 500 + next(20) * 100;
    const qty = 1 + next(5);
    const draft = group === "draft";
    const noReceived = draft && next(10) === 0;
    const customer = CUSTOMERS[next(12)];
    const due = next(10) === 0 ? null : Math.floor((receivedMs + (1 + next(10)) * 86400000 + 17 * 3600000) / 1000);
    const pathSource = next(4) === 0 ? "manual" : "dropzone";
    const fileVersion = draft ? 0 : 1 + next(3);
    const note = next(3) === 0 ? "QA note " + (i + 1) : null;
    const post = next(2) === 0 ? [] : [OFFICE_POST[next(4)]];
    const revision = 1 + next(6);
    const zone = ZONES[next(3)];
    const o = {
      id: i + 1,
      order_code: "PW-" + recIso.slice(0, 4) + "-" + String(i + 1).padStart(6, "0"),
      customer_name: customer,
      assignee_username: aUser,
      assignee_display_name: aName,
      received_date: noReceived ? null : recIso,
      expected_delivery_at: due,
      printer_name: printer,
      material_name: material,
      width_mm: width,
      length_mm: height,
      quantity: qty,
      area_mm2: width * height * qty,
      path_source_type: pathSource,
      file_version: fileVersion,
      status: group === "done" || group === "cancelled" ? group : "pending",
      published_at: draft ? null : createdAt + 600000,
      note,
      post_process_names: post,
      revision,
      created_at: createdAt,
      last_network_zone: zone,
      file_generation: draft ? null : "qa-gen-" + (i + 1)
    };
    if (group !== "draft" && group !== "sync") {
      const [pUser, pName] = PERFORMERS[next(3)];
      o.performer_username = pUser;
      o.performer_display_name = pName;
    }
    if (group === "done") o.done_at = Math.min(receivedMs + (1 + next(5)) * 86400000, anchorMs + 86399000);
    if (!draft && group !== "cancelled" && next(2) === 0) o.seen_at = o.published_at + 1800000;
    const nas = { draft: ["in_dropzone", "probe_unavailable"], sync: ["ready", "syncing"], cancelled: ["cleaned_or_missing", "cleaned_or_missing"] }[group] || ["ready", "ready"];
    o.ds923_status = nas[0];
    o.ds918_status = nas[1];
    out.push(o);
  }
  out.sort((a, b) => (a.created_at !== b.created_at ? b.created_at - a.created_at : b.id - a.id));
  return out;
}

// Order detail for GET /local/api/orders/{id} (OrderDetailResponse shape, ApiModels.cs).
const idOf = (list, name) => list.indexOf(name) + 1 || null;
export function detailFor(o) {
  const postIds = o.post_process_ids || (o.post_process_names || []).map((name) => idOf(OFFICE_POST, name)).filter(Boolean);
  const versions = [];
  for (let v = 1; v <= (o.file_version || 0); v++) {
    versions.push({
      id: o.id * 10 + v, order_id: o.id, version_no: v, path_source_type: o.path_source_type || "dropzone",
      file_name: (o.order_code || o.code) + "_v" + v + ".tif",
      file_rel_path: o.file_rel_path || (o.received_date || "2026-12-16") + "/" + (o.order_code || o.code) + "_v" + v + ".tif",
      published_at: (o.published_at || 0) + (v - 1) * 3600000, published_by_display_name: o.assignee_display_name || null,
      thumb_key: null, last_network_zone: o.last_network_zone || null
    });
  }
  const events = [{ id: o.id * 100 + 1, order_id: o.id, event_type: "draft_created", actor_username: o.assignee_username || "", actor_display_name: o.assignee_display_name || "", reason_code: null, reason_text: null, before_json: null, after_json: null, created_at: o.created_at || o.published_at || 1797000000000, network_zone: "office_lan" }];
  if (o.published_at) events.push({ id: o.id * 100 + 2, order_id: o.id, event_type: "published", actor_username: o.assignee_username || "", actor_display_name: o.assignee_display_name || "", reason_code: null, reason_text: null, before_json: null, after_json: null, created_at: o.published_at, network_zone: "office_lan" });
  if (o.done_at) events.push({ id: o.id * 100 + 3, order_id: o.id, event_type: "completed", actor_username: o.performer_username || "", actor_display_name: o.performer_display_name || "", reason_code: null, reason_text: null, before_json: null, after_json: null, created_at: o.done_at, network_zone: "workshop_lan" });
  return {
    file_generation: o.file_generation || null,
    order: {
      id: o.id, code: o.order_code || o.code, revision: o.revision || 1, status: o.status, customer_name: o.customer_name || null,
      assignee_username: o.assignee_username || "", assignee_display_name: o.assignee_display_name || null,
      performer_username: o.performer_username || null, performer_display_name: o.performer_display_name || null,
      received_date: o.received_date || null, expected_delivery_at: o.expected_delivery_at || null,
      printer_id: idOf(OFFICE_PRINTERS, o.printer_name), material_id: idOf(OFFICE_MATERIALS, o.material_name),
      printer_name: o.printer_name || null, material_name: o.material_name || null,
      width_mm: o.width_mm || null, height_mm: o.length_mm || o.height_mm || null, dim_unit: "mm", quantity: o.quantity || null,
      area_mm2: o.area_mm2 || null, notes: o.note || null, file_version: o.file_version || 0,
      file_rel_path: versions.length ? versions[versions.length - 1].file_rel_path : o.file_rel_path || null,
      dropzone_rel_path: versions.length || o.file_rel_path || o.path_source_type === null ? null : o.dropzone_rel_path || "2026-12/" + (o.order_code || o.code) + ".tif",
      path_source_type: o.path_source_type === undefined ? "dropzone" : o.path_source_type, thumb_key: o.thumb_key || null, published_at: o.published_at || null,
      delivery_seq: o.delivery_seq === undefined ? null : o.delivery_seq, last_dispatched_at: o.last_dispatched_at || null,
      done_at: o.done_at || null, seen_at: o.seen_at || null, last_network_zone: o.last_network_zone || null,
      post_process_ids: postIds
    },
    post_process_ids: postIds,
    file_versions: versions,
    events,
    nas_status: { ds923: o.ds923_status || "", ds918: o.ds918_status || "" },
    delivery_summary: o.delivery_summary || null,
    my_delivery: o.my_delivery || null,
    deliveries: o.deliveries || []
  };
}
