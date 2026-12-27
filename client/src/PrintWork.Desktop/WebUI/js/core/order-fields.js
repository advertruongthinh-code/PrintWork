// The editable order, shared by the inline row and the detail panel: values read from a detail, the server's limits on them
// and the requests that save a change. Sizes and quantity are text in mm and pieces, due is epoch seconds.
import { API, t, call, loadCatalogs, store, isoFromMs, fmtDate, fmtDateTime, dimFromMm } from "./store.js";
import { showToast } from "./confirm-modal.js";

const text = (v) => (v === null || v === undefined ? "" : String(v));
export const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);
export const catalog = (kind) => (store.catalogs && store.catalogs[kind]) || [];
export const nameOf = (kind, id) => { const it = catalog(kind).find((x) => x.id === id); return it ? it.name : ""; }; // "" also while the catalogs cannot be read
export function fits(printerId, materialId) {
  const m = catalog("printer_materials").find((x) => x.printer_id === printerId);
  return !m || !m.material_ids || m.material_ids.indexOf(materialId) >= 0;
}
export const materialsFor = (printerId) => catalog("materials").filter((m) => m.active !== false && fits(printerId, m.id));
const retired = (materialId) => catalog("materials").some((m) => m.id === materialId && m.active === false);
const whyEmptied = (materialId) => t(retired(materialId) ? "Office_MaterialRetired" : "Err_material_incompatible");
// A material the new printer cannot take, or one out of use, is emptied, never replaced: the user chooses again.
// The printer the form already has changes nothing, and the saved one brings the saved material back: the server accepts an old pair as it is.
export function withPrinter(printerId, form, base) {
  if (printerId === form.printer) return {};
  const kept = materialsFor(printerId).some((m) => m.id === form.material);
  const material = kept ? form.material : printerId === base.printer ? base.material : null;
  if (form.material && !material) showToast(whyEmptied(form.material));
  return { printer: printerId, material };
}

export function valuesOf(d) {
  const o = d.order;
  return {
    customer: text(o.customer_name), due: o.expected_delivery_at === undefined ? null : o.expected_delivery_at, received: text(o.received_date),
    printer: o.printer_id || null, material: o.material_id || null, width: text(o.width_mm), height: text(o.height_mm), qty: text(o.quantity),
    finishes: (d.post_process_ids || []).slice().sort((a, b) => a - b),
    performer: text(o.performer_username), performerName: text(o.performer_display_name), note: text(o.notes)
  };
}
// The user's input for these fields over newer server values; the others follow the server.
export function keepInput(theirs, form, keys) {
  const out = Object.assign({}, theirs);
  keys.forEach((k) => { out[k] = form[k]; });
  if (keys.indexOf("performer") >= 0) out.performerName = form.performerName;
  return out;
}

// The server's limits on text (check_text_limits); it counts characters, so it takes all that an input takes.
export const MAX_LENGTH = { customer: 200, note: 2000 };
// key -> [label, text for people]
export const FIELDS = {
  customer: ["Col_Customer", (v) => v.customer],
  due: ["Office_Col_Due", (v) => (v.due === null ? t("DeliveryPicker_Unscheduled") : fmtDateTime(v.due * 1000))],
  received: ["Col_ReceivedDate", (v) => fmtDate(v.received)],
  printer: ["Col_Printer", (v) => nameOf("printers", v.printer)],
  material: ["Office_Material", (v) => nameOf("materials", v.material)],
  width: ["Detail_Width", (v) => dimFromMm(v.width)],
  height: ["Detail_Height", (v) => dimFromMm(v.height)],
  qty: ["Detail_Quantity", (v) => v.qty],
  finishes: ["Col_PostProcesses", (v) => v.finishes.map((id) => nameOf("post_processes", id)).filter(Boolean).join(", ")],
  performer: ["Col_Performer", (v) => v.performerName || v.performer],
  note: ["Detail_Notes", (v) => v.note]
};
export const changedKeys = (keys, base, form) => keys.filter((k) => !same(form[k], base[k]));

export const positive = (v) => /^[1-9]\d{0,8}$/.test(v);
const narrowOf = (v) => Math.min(Number(v.width), Number(v.height));
// Field -> message, for what the server would refuse or quietly not save.
export function problems(published, base, form) {
  const p = {};
  const moved = (k) => !same(form[k], base[k]);
  if (!form.customer.trim() && (published || base.customer)) p.customer = t("Office_CustomerRequired");
  if (form.due !== null && form.received && isoFromMs(form.due * 1000) < form.received) p.due = t("Office_DueBeforeReceived");
  // The server keeps the old value for a missing number, so an emptied field must not look saved.
  ["width", "height", "qty"].forEach((k) => { if (!positive(form[k]) && (published || moved(k))) p[k] = t("Office_SizeInvalid"); });
  // Only a draft may be without one. It is just missing when none was saved, or when the saved one is fine with this printer (after a conflict).
  if (!form.material && published) p.material = !base.material || (fits(form.printer, base.material) && !retired(base.material)) ? t("Office_MaterialRequired") : whyEmptied(base.material);
  const pr = catalog("printers").find((x) => x.id === form.printer);
  const narrow = narrowOf(form);
  if (!p.width && !p.height && pr && pr.max_width_mm && narrow > pr.max_width_mm) p.width = t("Office_WidthExceeds", narrow, pr.name, pr.max_width_mm);
  // As the server: an old pair stays until one side of it changes.
  if ((moved("printer") || moved("material")) && form.printer && form.material && !fits(form.printer, form.material)) p.material = t("Err_material_incompatible");
  return p;
}

// What the server wants before it publishes: every one of these filled in, and a file. path: the file of the order as text.
export function publishProblems(base, form) {
  const p = problems(true, base, form);
  if (retired(form.material) || !fits(form.printer, form.material)) p.material = whyEmptied(form.material); // also a pair nobody touched: the catalog may have changed
  ["performer", "received", "printer", "material"].forEach((k) => { if (!form[k]) p[k] = t("Office_PublishRequired", t(FIELDS[k][0])); });
  if (!form.path) p.path = t("Office_PublishFile");
  return p;
}
// The same for a table row, which has no numbers to check: the labels of what is missing.
export const missingToPublish = (row) => [[row.customer, "customer"], [row.performer_username, "performer"], [row.received_sort, "received"], [row.printer || store.namesMissing, "printer"], [row.material || store.namesMissing, "material"], [row.dims, "size"], [row.qty, "qty"], [row.path_source_type, "path"]]
  .filter((x) => !x[0]).map((x) => t(x[1] === "size" ? "Col_Dimensions" : x[1] === "path" ? "Office_PrintFile" : FIELDS[x[1]][0]));

const PATCH = {
  customer: (v) => ({ customer_name: v.customer.trim() }),
  due: (v) => ({ expected_delivery_at: v.due }),
  received: (v) => ({ received_date: v.received }),
  printer: (v) => ({ printer_id: v.printer }),
  material: (v) => ({ material_id: v.material }),
  width: (v) => ({ width_mm: Number(v.width) }),
  height: (v) => ({ height_mm: Number(v.height) }),
  qty: (v) => ({ quantity: Number(v.qty) }),
  finishes: (v) => ({ post_process_ids: v.finishes }),
  performer: (v) => ({ performer_username: v.performer, performer_display_name: v.performerName || v.performer }),
  note: (v) => ({ notes: v.note }),
  path: (v) => ({ manual_file_rel_path: v.relPath })
};
// [method, url, body, keys] in the order the server accepts. A published order changes its printer on its own route,
// with a new material in the same request, so that the server checks only the new pair. That one carries what an older server needs instead.
export function saveRequests(id, published, base, form, keys) {
  // The printer may be the saved one again, changed by someone else; the server refuses a material alone on this route.
  if (published && form.printer === base.printer) keys = keys.filter((k) => k !== "printer");
  const apart = published && keys.indexOf("printer") >= 0 ? keys.filter((k) => k === "printer" || k === "material") : [];
  const out = [];
  const fields = keys.filter((k) => PATCH[k] && apart.indexOf(k) < 0);
  const request = (method, url, ks) => [method, url, Object.assign({}, ...ks.map((k) => PATCH[k](form))), ks];
  const change = (ks) => request("POST", API.orderAction(id, "change-printer"), ks);
  if (fields.length) out.push(request("PATCH", API.order(id), fields));
  if (apart.length) {
    const pr = catalog("printers").find((x) => x.id === form.printer) || {};
    // The server checks the size after each request, so the printer goes first only if it takes the saved one.
    const tooWide = pr.max_width_mm && narrowOf(base) > pr.max_width_mm;
    const both = change(apart);
    if (apart.length > 1) both.push({ saved: base.material, narrow: narrowOf(tooWide ? form : base), steps: [request("PATCH", API.order(id), ["material"]), change(["printer"])] });
    out[tooWide ? "push" : "unshift"](both);
  }
  if (keys.indexOf("doneAt") >= 0) out.push(["PATCH", API.orderAction(id, "done-at"), { done_at: form.doneAt }, ["doneAt"]]);
  return out;
}
// One after the other, each on the revision the one before returned; onSaved(detail, keys) after each. The refused answer, or null.
// An older server keeps the saved material without a word. After a printer change the material then goes on its own;
// an emptied one cannot be saved there, and that answer comes back at the end as a change that was not saved.
export async function sendRequests(list, revision, reason, onSaved) {
  const queue = list.slice();
  let at = revision;
  let kept = null;
  while (queue.length) {
    const [method, url, body, keys, older] = queue.shift();
    const res = await call(method, url, Object.assign({ expected_revision: at }, body, reason));
    if (!res.ok) {
      if (!older || !(await refusedByOlder(res, body, older))) return res;
      queue.unshift(...older.steps);
      continue;
    }
    at = res.data.order.revision;
    const held = body.material_id !== undefined && (res.data.order.material_id || null) !== body.material_id;
    if (held && older) queue.unshift(older.steps[0]);
    else if (held) kept = Object.assign({}, res, { data: { message: "Office_MaterialKept" } });
    onSaved(res.data, held && older ? ["printer"] : keys);
  }
  return kept;
}
// Whether the refusal was about the saved material, which only an older server checks. server.hello does not carry the server's
// version and VERSION is the same before and after the change, so the catalog is read again. A current server refuses only a pair that is not in it, and two steps would then save half of the change.
// The older server looks at the pair before the size, so the size is compared here too: the second step must not fail.
async function refusedByOlder(res, body, { saved, narrow }) {
  if ((res.data || {}).error_code !== "material_incompatible" || !(await loadCatalogs()).ok) return false;
  const pair = catalog("printer_materials").find((x) => x.printer_id === body.printer_id);
  const pr = catalog("printers").find((x) => x.id === body.printer_id) || {};
  return Boolean(pair) && !(pr.max_width_mm && narrow > pr.max_width_mm) && pair.material_ids.indexOf(body.material_id) >= 0 && pair.material_ids.indexOf(saved) < 0;
}
