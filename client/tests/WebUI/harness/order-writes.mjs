// Order write routes for the QA harness: the server rules the Office inspector depends on
// (server/src/db/orders.rs patch_order, change_printer, commit_replace_file, edit_done_at).
import { OFFICE_PRINTERS, OFFICE_MATERIALS, OFFICE_POST } from "./office-data.mjs";

// Every printer takes every material except Taimes T5 without the last two, so compatibility can be tested.
export const PRINTER_MATERIALS = OFFICE_PRINTERS.map((_, i) => ({ printer_id: i + 1, material_ids: OFFICE_MATERIALS.map((_m, j) => j + 1).filter((id) => i !== 0 || id <= 4), read_token: "qa-pm" + (i + 1) }));
export const PRINTER_WIDTH_MM = [3200, 1600, 3200, 5000];

const fail = (status, code) => ({ status, body: { error_code: code, message: "Err_" + code } });
const REASON_NEEDED = new Set(["edit", "change-printer", "replace-file", "done-at", "complete", "reopen", "cancel", "soft-delete"]);

// Batch routes: {succeeded, failed}; complete answers {results} with status completed, conflict or rejected (OfficeBridge.CompleteAsync),
// duplicate adds {batches, auth_required, last_error_code}. Null when the request itself is refused (server limit: 50 items, no repeats).
export function writeBatch(orders, route, body, role) {
  const items = body.items || [];
  if (!items.length || (route !== "duplicate" && items.length > 50) || new Set(items.map((i) => i.id)).size !== items.length) return null;
  const action = { "delete-drafts": "delete", "patch-fields": "edit" }[route] || route;
  const ok = [];
  const failed = [];
  items.forEach((item) => {
    const o = orders.find((x) => x.id === item.id);
    if (o && action === "duplicate" && item.expected_revision === (o.revision || 1)) {
      const id = Math.max(...orders.map((x) => x.id)) + 1;
      orders.unshift(Object.assign({}, o, { id, order_code: "PW-2026-" + String(id).padStart(6, "0"), status: "pending", published_at: null, file_version: 0, revision: 1, done_at: null, seen_at: null }));
      ok.push({ id, source_id: item.id });
      return;
    }
    // The batch change-printer route also takes drafts; the single one does not.
    const single = action === "change-printer" && o && !o.published_at ? "edit" : action === "duplicate" ? "edit" : action;
    const err = !o ? fail(404, "order_not_found") : (action === "delete") && o.published_at ? fail(422, "order_immutable_in_status") : writeOrder(o, single, Object.assign({}, body, item), role);
    if (err) failed.push({ id: item.id, code: o ? o.order_code : "", status_code: err.status, error_code: err.body.error_code, message: err.body.error_code });
    else ok.push({ id: o.id, code: o.order_code, revision: o.revision, status: o.status, file_version: o.file_version });
  });
  if (action === "duplicate") return { succeeded: ok, failed, batches: [], auth_required: false, last_error_code: null };
  if (action !== "complete") return { succeeded: ok, failed };
  return { results: items.map(({ id }) => {
    const f = failed.find((x) => x.id === id);
    const s = ok.find((x) => x.id === id);
    return { id, client_op_id: null, status: s ? "completed" : f.status_code === 409 ? "conflict" : "rejected", error_code: f ? f.error_code : null, current_revision: s ? s.revision : null, current_file_version: s ? s.file_version : null };
  }) };
}

// Returns null when done, or an error response. o is changed in place.
// old: a server from before "a null material empties a draft" and "change-printer takes a material"; it ignores both.
export function writeOrder(o, action, body, role, old) {
  if (role === "operator" && action !== "complete") return fail(403, "forbidden_role");
  if (body.expected_revision !== (o.revision || 1)) return fail(409, "revision_conflict");
  const published = Boolean(o.published_at);
  if ((published || action === "soft-delete") && role === "coordinator" && REASON_NEEDED.has(action) && !body.reason_code && !body.reason_text) return fail(400, "reason_required");
  const pending = o.status === "pending";
  const fits = (printer, material) => !printer || !material || PRINTER_MATERIALS[printer - 1].material_ids.includes(material);
  const printerId = OFFICE_PRINTERS.indexOf(o.printer_name) + 1;
  const materialId = OFFICE_MATERIALS.indexOf(o.material_name) + 1;
  const emptied = body.material_id === null && !old;
  // The server checks the pair only when one side of it changes.
  const unfit = (material) => (body.printer_id || printerId) !== printerId || material !== materialId ? !fits(body.printer_id || printerId, material) : false;
  if (action === "edit") {
    if (!pending) return fail(422, "order_immutable_in_status");
    if (published && body.printer_id !== undefined) return fail(422, "printer_change_forbidden_after_publish");
    if (published && emptied) return fail(400, "validation_failed");
    if (unfit(emptied ? 0 : body.material_id || materialId)) return fail(422, "material_incompatible");
    const map = { customer_name: "customer_name", received_date: "received_date", expected_delivery_at: "expected_delivery_at", width_mm: "width_mm", height_mm: "length_mm", quantity: "quantity", notes: "note", performer_username: "performer_username", performer_display_name: "performer_display_name", manual_file_rel_path: "file_rel_path" };
    Object.keys(map).forEach((k) => { if (body[k] !== undefined) o[map[k]] = body[k]; });
    if (body.manual_file_rel_path) o.path_source_type = "manual";
    if (body.printer_id) o.printer_name = OFFICE_PRINTERS[body.printer_id - 1];
    if (body.material_id || emptied) o.material_name = OFFICE_MATERIALS[body.material_id - 1] || null;
    if (body.post_process_ids) o.post_process_names = body.post_process_ids.map((id) => OFFICE_POST[id - 1]);
    o.area_mm2 = o.width_mm * o.length_mm * o.quantity;
  } else if (action === "change-printer") {
    if (!pending || !published) return fail(422, "order_immutable_in_status");
    const next = (!old && body.material_id) || materialId;
    if (body.printer_id === printerId && next !== materialId) return fail(400, "validation_failed"); // a material alone goes through PATCH
    if (unfit(next)) return fail(422, "material_incompatible");
    o.printer_name = OFFICE_PRINTERS[body.printer_id - 1];
    o.material_name = OFFICE_MATERIALS[next - 1] || null;
  } else if (action === "replace-file") {
    if (!pending || !published) return fail(422, "order_immutable_in_status");
    o.file_version++;
  } else if (action === "done-at") {
    if (o.status !== "done") return fail(422, "order_immutable_in_status");
    o.done_at = body.done_at;
  } else if (action === "publish") {
    // has_required_order_fields and the file of server/src/db/orders.rs
    if (!o.customer_name || !o.performer_username || !o.received_date || !o.printer_name || !o.material_name || !o.width_mm || !o.length_mm || !o.quantity || o.path_source_type === null) return fail(400, "validation_failed");
    Object.assign(o, { published_at: Date.parse("2026-12-16T09:00:00+07:00"), file_version: 1, ds923_status: "ready", ds918_status: "syncing" });
  } else if (action === "complete") {
    Object.assign(o, { status: "done", done_at: Date.parse("2026-12-16T09:00:00+07:00") });
  } else if (action === "soft-delete" || action === "delete") {
    if (action === "soft-delete" && o.status !== "cancelled") {
      if (!published || body.cancel_first !== true) return fail(422, "order_immutable_in_status");
      o.cancelled_first = true;
      o.revision = (o.revision || 1) + 1; // cancelled, then deleted
    }
    o.deleted = true;
  } else if (action === "reopen") o.status = "pending";
  else if (action === "cancel") o.status = "cancelled";
  else return fail(404, "not_found");
  o.revision = (o.revision || 1) + 1;
  return null;
}
