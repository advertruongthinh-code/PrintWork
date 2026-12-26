// Workshop side of the QA harness: the operator's board, the offline queue and help, in the shapes of lat3a-contract.md.
// The queue follows WorkshopDeliveryService: an item is saved first, sent when the server answers, and stays as a conflict when refused.
import { projectOrder } from "./office-data.mjs";

const ownQueue = new Map(); // account -> items, kept across page loads as the file on the machine
const queueOf = (office) => { if (!ownQueue.has(office.actor.username)) ownQueue.set(office.actor.username, []); return ownQueue.get(office.actor.username); };
export const clearQueues = () => ownQueue.clear();

// The generated set names no performer before a file is ready; the server would not list those orders for an operator.
// cards: exactly that many orders on the board.
export function giveWork(office, cards) {
  let i = 0;
  office.orders.forEach((o) => { if (o.published_at && !o.performer_username && i++ % 3 === 0) Object.assign(o, { performer_username: office.actor.username, performer_display_name: office.actor.display_name }); });
  if (cards) visible(office).slice(cards).forEach((o) => { o.performer_username = "binh.tq"; });
}
// What this machine can see: the server's orders, or the copy saved when the connection broke.
export const visible = (office) => (office.saved || office.orders).filter((o) => o.published_at && o.performer_username === office.actor.username);
const laneOf = (o, row) => (o.status !== "pending" || !o.file_state ? row.status : o.file_state === "exists" ? "ready" : "sync");
const counts = (office) => {
  const q = queueOf(office);
  return { pending: q.filter((x) => x.state === "pending_sync").length, conflicts: q.filter((x) => x.state === "conflict").length };
};
export function rowsFor(office) {
  return visible(office).map((o) => { const row = projectOrder(o, false); row.status = laneOf(o, row); return row; });
}
export function board(office) {
  const q = queueOf(office);
  const mine = visible(office);
  const rows = rowsFor(office).map((row, i) => {
    const o = mine[i];
    const item = q.find((x) => x.order_id === o.id);
    return Object.assign(row, {
      updated_at: o.updated_at || o.published_at, file_state: o.file_state || null, urgent: office.urgent.has(o.id), can_complete: o.status === "pending" && !item,
      outbox: item ? { state: item.state, client_op_id: item.client_op_id, queued_at_ms: item.queued_at_ms, last_error: item.last_error } : null
    });
  });
  const offline = Boolean(office.saved);
  return {
    generation: office.generation, complete: !offline && !office.faults.unsynced, truncated: false, unsynced: offline || Boolean(office.faults.unsynced),
    offline, waiting_workshop_route: Boolean(office.faults.route), watcher: office.faults.watcher || "watching", rows, outbox: outboxInfo(office),
    hidden_alert_order_ids: Array.from(office.urgent).filter((id) => !rows.some((r) => r.id === id)), printers: Array.from(new Set(rows.map((r) => r.printer)))
  };
}
const outboxInfo = (office) => Object.assign(counts(office), { locked: office.faults.queue === "locked", suspended: false, legacy: Boolean(office.faults.legacy) });
export const outbox = (office) => Object.assign(outboxInfo(office), { items: queueOf(office).map((x) => Object.assign({ client_completed_at_ms: x.queued_at_ms, retry_count: 0 }, x)) });
export function dismiss(office, id) {
  const q = queueOf(office);
  const at = q.findIndex((x) => x.order_id === id && x.state === "conflict");
  if (at < 0) return false;
  q.splice(at, 1);
  office.urgent.delete(id);
  return true;
}

// The server's answer for one saved item: null when the order is done now, or the error code.
function send(office, item) {
  const o = office.orders.find((x) => x.id === item.order_id);
  if (!o) return "order_not_found";
  if (o.performer_username !== office.actor.username || office.faults.rights === o.id) return "forbidden_role";
  if (o.status !== "pending") return "offline_complete_conflict";
  if (o.file_version !== item.file_version) return "file_version_conflict";
  if ((o.revision || 1) !== item.revision) return "revision_conflict";
  Object.assign(o, { status: "done", done_at: Date.parse("2026-12-16T09:00:00+07:00"), updated_at: Date.parse("2026-12-16T09:00:00+07:00"), revision: (o.revision || 1) + 1 });
  return null;
}
function settle(office, item) {
  const code = send(office, item);
  const q = queueOf(office);
  if (code) Object.assign(item, { state: "conflict", last_error: code });
  else q.splice(q.indexOf(item), 1);
  return code;
}
export function complete(office, items) {
  return { results: items.map(({ id, expected_revision }) => {
    const o = visible(office).find((x) => x.id === id);
    const answer = (status, error_code, item) => ({ id, client_op_id: item ? item.client_op_id : null, status, error_code: error_code || null, current_revision: o ? o.revision : null, current_file_version: o ? o.file_version : null });
    if (!o) return answer("rejected", "order_not_found");
    if (office.faults.queue) return answer("rejected", office.faults.queue === "locked" ? "offline_outbox_locked" : "internal_error");
    const known = queueOf(office).find((x) => x.order_id === id);
    if (known) return answer(known.state === "conflict" ? "conflict" : "queued", known.last_error, known);
    const item = { order_id: id, order_code: o.order_code, state: "pending_sync", client_op_id: "op-" + id, queued_at_ms: Date.parse("2026-12-16T08:55:00+07:00"), last_error: null, revision: expected_revision, file_version: o.file_version };
    queueOf(office).push(item);
    if (office.saved) { item.last_error = "server_unreachable"; return answer("queued", null, item); } // as Core stores a failed send
    const code = settle(office, item);
    return code ? answer(/_conflict$/.test(code) ? "conflict" : "rejected", code, item) : answer("completed", null, item);
  }) };
}
// The connection is back: every waiting item goes out as it was saved. Returns the ids that turned into conflicts.
export function reconnect(office) {
  office.saved = null;
  const lost = queueOf(office).filter((x) => x.state === "pending_sync").filter((x) => settle(office, x)).map((x) => x.order_id);
  lost.forEach((id) => office.urgent.add(id));
  return lost;
}
export { counts };

const CHAPTER = { login: "login-connect", settings: "login-connect", "office-reports": "reports-area", "office-orders": "office-orders", "office-admin": "catalog-admin", "office-system": "system-access", workshop: "workshop-print" };
export function help(docs, screen, role) {
  const chapters = docs.chapters.filter((c) => !c.wpf_only && c.roles.includes(role)).map(({ id, title, screens, sections }) => ({ id, title, screens, sections }));
  return { initial_chapter_id: CHAPTER[screen] || "shortcuts-troubleshoot", chapters };
}
