// Batch routes of the QA harness with the reply shapes of OfficeBridge: {succeeded, failed}, complete -> {results}, duplicate -> {..., batches}.
import { writeOrder } from "./order-writes.mjs";

const SINGLE = { publish: "publish", complete: "complete", reopen: "reopen", cancel: "cancel", "change-printer": "change-printer", "patch-fields": "edit" };

export function runBatch(orders, action, body, role) {
  const items = Array.isArray(body.items) ? body.items : [];
  if (!items.length || (action !== "duplicate" && items.length > 50) || new Set(items.map((i) => i.id)).size !== items.length) {
    return { status: 400, body: { error_code: "validation_failed", message: "Err_validation_failed" } };
  }
  const succeeded = [];
  const failed = [];
  items.forEach((item) => {
    const o = orders.find((x) => x.id === item.id);
    const refuse = (code, status) => failed.push({ id: item.id, code: o ? o.order_code : null, status_code: status || 409, error_code: code });
    if (!o) return refuse("order_not_found", 404);
    if (action === "duplicate" || action === "soft-delete" || action === "delete-drafts") {
      if (item.expected_revision !== (o.revision || 1)) return refuse("revision_conflict");
      if (action === "duplicate") {
        const id = Math.max(...orders.map((x) => x.id)) + 1;
        orders.unshift(Object.assign({}, o, { id, order_code: "PW-2026-" + String(id).padStart(6, "0"), status: "pending", published_at: null, file_version: 0, revision: 1, done_at: null, seen_at: null }));
        return succeeded.push({ id, source_id: item.id });
      }
      if ((action === "delete-drafts") !== !o.published_at) return refuse("order_immutable_in_status");
      orders.splice(orders.indexOf(o), 1);
      return succeeded.push({ id: item.id });
    }
    const { items: _, ...fields } = body;
    // batch/change-printer also takes drafts; the single route does not.
    const single = action === "change-printer" && !o.published_at ? "edit" : SINGLE[action];
    const bad = writeOrder(o, single, Object.assign({}, fields, { expected_revision: item.expected_revision }), role);
    return bad ? refuse(bad.body.error_code, bad.status) : succeeded.push({ id: item.id });
  });
  if (action === "complete") {
    const result = (x, status) => ({ id: x.id, client_op_id: null, status, error_code: x.error_code || null });
    return { status: 200, body: { results: succeeded.map((x) => result(x, "completed")).concat(failed.map((x) => result(x, x.status_code === 409 ? "conflict" : "rejected"))) } };
  }
  return { status: 200, body: action === "duplicate" ? { succeeded, failed, batches: [], auth_required: false, last_error_code: null } : { succeeded, failed } };
}
