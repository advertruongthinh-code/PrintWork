// "Chi tiet lenh": preview + SMB open on top, Info / History tabs below, editable fields, footer actions and Save.
// Each selection loads GET /local/api/orders/{id}; a response is applied only while id, session and request generation still
// match. Edits live in a draft over the loaded revision: a newer server revision is compared with it, never overwritten.
import { API, $, t, el, ico, clear, call, isStale, errorText, store, badge, fmtDate, fmtDateTime, fmtShort, fmtAreaUnit, units, dimFromMm, dimToMm, orderImageUrl, time12, isoFromMs, addDays, loadCatalogs, removeRows, isOverdue, nasLabel, zoneLabel } from "../core/store.js";
import { requestConfirm, askText, showToast, openPopover, closePopover, popItem, popTitle, popSep, REASON_LABEL } from "../core/confirm-modal.js";
import { openCalendar } from "../core/pw-calendar-widget.js";
import * as fields from "../core/order-fields.js";
import { printerLabel } from "./orders-menus.js";
import { exportOpen } from "./export-dialog.js";
import { deliveryBlock } from "./delivery.js";

const SVG = "http://www.w3.org/2000/svg";
function svgEl(tag, attrs) {
  const n = document.createElementNS(SVG, tag);
  Object.keys(attrs).forEach((k) => n.setAttribute(k, attrs[k]));
  return n;
}

// getAllowedOrderActions of the approved mockup (docs/domain.md roles).
function allowed(status, role) {
  const office = role === "manager" || role === "coordinator";
  const coord = role === "coordinator";
  if (status === "draft") return { publish: office, cancel: office, deleteDraft: office };
  if (status === "sync" || status === "ready") return { complete: office || status === "ready", completeReason: coord, cancel: office, cancelReason: coord, softDelete: office, delReason: coord };
  if (status === "done") return { reopen: office, reopenReason: coord, cancel: office, cancelReason: coord, softDelete: office, delReason: coord };
  if (status === "cancelled") return { softDelete: office, delReason: coord };
  return {};
}

// Literal keys so the compat gate can check each one against Strings.resx.
const EVENT_LABEL = {
  draft_created: () => t("Event_draft_created"),
  draft_duplicated: () => t("Event_draft_duplicated"),
  published: () => t("Event_published"),
  file_replaced: () => t("Event_file_replaced"),
  printer_changed: () => t("Event_printer_changed"),
  edited: () => t("Event_edited"),
  completed: () => t("Event_completed"),
  offline_complete_conflict: () => t("Event_offline_complete_conflict"),
  reopened: () => t("Event_reopened"),
  cancelled: () => t("Event_cancelled"),
  soft_deleted: () => t("Event_soft_deleted")
};
// One order event in words; the archives show the same line.
export function eventText(ev) {
  const label = EVENT_LABEL[ev.event_type] ? EVENT_LABEL[ev.event_type]() : ev.event_type;
  const reason = ev.reason_code ? " (" + (ev.reason_code === "custom" ? ev.reason_text || "" : REASON_LABEL[ev.reason_code] ? REASON_LABEL[ev.reason_code]() : ev.reason_code) + ")" : "";
  return (label === "Event_" + ev.event_type ? ev.event_type : label) + reason + " \u00b7 " + (ev.actor_display_name || ev.actor_username || "") + " \u00b7 " + fmtDateTime(ev.created_at);
}

// What the toast says after each action of the footer.
const DONE_TEXT = {
  publish: (code) => t("Office_DonePublish", code),
  complete: () => t("Kanban_CompletedToast", 1),
  reopen: (code) => t("Office_DoneReopen", code),
  cancel: (code) => t("Office_DoneCancel", code),
  delete: () => t("Office_DoneDelete"),
  "soft-delete": () => t("Office_DoneSoftDelete")
};

// ---------- Editable model ----------
const { same, catalog, nameOf, positive } = fields;

// WebOrderProjector.StatusGroup.
function statusOf(d) {
  const o = d.order;
  if (o.status === "done" || o.status === "cancelled") return o.status;
  if (o.published_at === null || o.published_at === undefined) return "draft";
  return d.nas_status && d.nas_status.ds918 === "ready" ? "ready" : "sync";
}
const uncJoin = (root, rel) => (rel ? String(root || "").replace(/\\+$/, "") + "\\" + rel.replace(/\//g, "\\") : "");
const text = (v) => (v === null || v === undefined ? "" : String(v));

// status and version are compared but never edited here.
const FIELDS = Object.assign({
  status: ["Col_Status", (v) => badge(v.status).textContent],
  version: ["Col_FileVersion", (v) => "v" + v.version]
}, fields.FIELDS, {
  doneAt: ["Col_DoneAt", (v) => (v.doneAt === null ? "" : fmtDateTime(v.doneAt))],
  path: ["Office_FilePath", (v) => v.path]
});
const KEYS = Object.keys(FIELDS);
// The NAS copy finishing (sync to ready) is not somebody else's edit.
const stage = (v) => (v === "ready" ? "sync" : v);
const differs = (k, a, b) => (k === "status" ? stage(a.status) !== stage(b.status) : !same(a[k], b[k]));
const TIMES = [540, 615, 870, 975, 1020]; // quick picks of the mockup, minutes after midnight
const minutesOf = (ms) => { const d = new Date(ms + 7 * 3600000); return d.getUTCHours() * 60 + d.getUTCMinutes(); };
const atVn = (iso, minutes) => Date.parse(iso + "T00:00:00+07:00") + minutes * 60000;

// [message row, problem, control]
const MARKS = [["rpPathErr", "path", "rpPathInput"], ["rpCustErr", "customer", "rpCustInput"], ["rpDueErr", "due", "rpDueBtn"], ["rpReceivedErr", "received", "rpReceivedBtn"], ["rpDoneErr", "done", "rpDoneAtBtn"],
  ["rpPrinterErr", "printer", "rpPrinterBtn"], ["rpMaterialErr", "material", "rpMaterialBtn"], ["rpSizeErr", "size", "rpWInput"], ["rpPerformerErr", "performer", "rpPerformerBtn"]];

export function initInspector(app) {
  let ids = [];
  let detail = null; // OrderDetailResponse the draft is based on
  let base = null;
  let draft = null;
  let conflict = null; // newer OrderDetailResponse waiting for the user's choice
  let failure = null;
  let saving = false;
  let missedEvent = false;
  let asking = false;
  let toPublish = false; // Publish was refused for missing fields: they stay marked until they are filled
  let tab = "info";
  let reqGen = 0;
  let passive = false;
  let source = {}; // {rows, load} of the screen that asked, see showFor
  let marking = null; // the order object whose seen mark was sent
  // The board shows Open file and Complete on the card itself, so the panel next to it does not repeat them.
  const onCard = () => role() === "operator" && app.layout.tab === "kanban" && draft.status === "ready";
  let shownOn = ""; // the view and the visibility the panel was last drawn for
  const onScreen = () => app.layout.inspectorDocked || app.layout.inspectorFloatOpen;
  const head = $("rpHeaderTitle");
  const body = $("rpContent");

  const rowById = (id) => (source.rows || store.rows).find((r) => r.id === id);
  const boardRow = (id) => store.rows.find((r) => r.id === id);
  const roots = () => app.uncRoots || {};
  const role = () => (store.user ? store.user.role : "");
  const isOffice = () => role() === "manager" || role() === "coordinator";
  const dirtyKeys = () => (draft ? fields.changedKeys(KEYS, base, draft) : []);
  // Server rule (patch_order): only pending orders take field edits; a done order only takes its completion time.
  const canEdit = (d) => !locked() && isOffice() && d.order.status === "pending";
  // Reports and archives show orders, also a live one kept on screen for its unsaved input; nothing is changed from there.
  const locked = () => Boolean(source.load) || app.layout.tab === "reports" || app.layout.tab === "archives";

  function uncOf(o) {
    const r = roots();
    if (o.file_rel_path) return uncJoin(role() === "operator" ? r.workshop_unc_root : r.office_sanxuat_unc_root, o.file_rel_path);
    return uncJoin(r.office_dropzone_unc_root, o.dropzone_rel_path);
  }
  // At the workshop the board knows from its own check whether the file is there.
  function laneOf(d) {
    const row = role() === "operator" && d.order.status === "pending" ? boardRow(d.order.id) || d.row : null;
    return row ? row.status : statusOf(d);
  }
  function toDraft(d) {
    const o = d.order;
    return Object.assign(fields.valuesOf(d), { status: laneOf(d), version: o.file_version || 0, doneAt: o.done_at || null, path: uncOf(o) });
  }
  // Takes d as the new base and keeps the user's unsaved fields, except the ones just saved.
  function adopt(d, saved) {
    const keep = dirtyKeys().filter((k) => !saved || saved.indexOf(k) < 0);
    detail = d;
    base = toDraft(d);
    draft = fields.keepInput(base, draft, keep);
    conflict = null;
  }
  function discard() {
    reqGen++;
    detail = base = draft = conflict = failure = null;
    toPublish = false;
  }

  // opts.passive: shown as a side effect of something else, which does not count as opening the order.
  // opts.rows: the rows of the calling screen, for several orders at once. Without it the rows of Orders.
  // opts.load(id) -> {ok, data} as GET API.order(id): an order of an archive package, read-only. Pass the same function for the same package.
  async function showFor(nextIds, opts) {
    let next = (nextIds || []).slice();
    const from = { rows: opts && opts.rows, load: opts && opts.load };
    const sideEffect = Boolean(opts && opts.passive);
    const stays = same(next, ids) && from.load === source.load;
    if (!(opts && opts.force) && stays && (detail || !next.length)) {
      source = from;
      if (!sideEffect) passive = false;
      render();
      if (detail) markSeen();
      return;
    }
    if (dirtyKeys().length && !stays) {
      if (asking || exportOpen()) return; // over the export dialog nothing is asked: the order and its input stay here
      asking = true;
      const ok = await requestConfirm({ message: t("Office_DiscardConfirm"), danger: true });
      asking = false;
      if (!ok) return;
    }
    discard();
    ids = next;
    source = from;
    passive = sideEffect;
    if (ids.length === 1) load(ids[0]); else render();
  }

  // One GET bound to the selected ID and the request; null when either moved on. A closed session never answers (store.js).
  async function fetchDetail(id) {
    const gen = ++reqGen;
    const res = await (source.load ? source.load(id) : call("GET", API.order(id)));
    if (gen !== reqGen || ids.length !== 1 || ids[0] !== id) return null;
    if (res.ok && res.data.order) { left = null; return res.data; }
    if (res.status === 403 || res.status === 404) gone(errorText(res));
    else if (detail) showToast(errorText(res));
    else { failure = errorText(res); render(); }
    return null;
  }
  async function load(id) {
    render();
    const d = await fetchDetail(id);
    if (!d) return;
    failure = null;
    adopt(d);
    render();
    markSeen();
  }
  // The order on screen may have changed on the server.
  async function refresh() {
    if (saving) { missedEvent = true; return; }
    if (!detail) { if (ids.length === 1) load(ids[0]); return; }
    const d = await fetchDetail(ids[0]);
    if (!d || d.order.revision < (conflict || detail).order.revision) return;
    if (d.order.revision !== detail.order.revision) passive = true; // it came by itself: seen only once the user opens the order again
    const theirs = toDraft(d);
    const changedThere = KEYS.some((k) => differs(k, theirs, base));
    const mineLeft = dirtyKeys().filter((k) => !same(draft[k], theirs[k]));
    if (mineLeft.length && changedThere) {
      conflict = d;
      const hadFocus = body.contains(document.activeElement);
      render();
      if (hadFocus && $("rpConflict")) $("rpConflict").focus();
      return;
    }
    adopt(d);
    render();
  }
  // Without the event stream only the rows tell that the open order changed. Every write raises its revision, a new delivery too.
  // An order that left the rows (from: which set) may be somebody else's now: asked until the server has answered.
  const lastRows = {};
  let left = null;
  function rowsRead(rows, from) {
    const before = lastRows[from] || [];
    lastRows[from] = rows;
    if (ids.length !== 1 || !detail || source.load) return;
    const open = (x) => x.id === ids[0];
    const r = rows.find(open);
    if (!r && before.some(open)) left = ids[0];
    if (r ? r.revision > (conflict || detail).order.revision : left === ids[0]) refresh();
  }
  function gone(message) {
    discard();
    ids = [];
    closePopover();
    render();
    if (message) showToast(message);
  }

  // Seen mark only when the assignee opens the detail of the version shown (spec item 12); hover or prefetch never writes.
  async function markSeen() {
    const ord = detail.order;
    if (!store.user || !onScreen() || passive || source.load) return;
    store.emit("opened", ord); // whatever waited for the user to open this order is dealt with
    if (marking === ord || !ord.published_at) return;
    const seen = detail.my_delivery ? detail.my_delivery.seen_at : ord.seen_at; // each workshop PC has its own mark
    if ((ord.status !== "pending" || seen) && !(boardRow(ord.id) || {}).urgent) return; // over or seen before; with an alert Core still wants to know that it was opened
    if (role() !== "operator" || ord.performer_username !== store.user.username) return;
    marking = ord;
    const res = await call("POST", API.orderAction(ord.id, "seen"),
      Object.assign({ expected_file_version: ord.file_version }, detail.my_delivery && { delivery_id: detail.my_delivery.delivery_id }));
    if (!res.ok || res.data.ignored_stale) marking = null; // no confirmation, so the next time it is opened tries again
    if (res.ok && detail && detail.order === ord) refresh();
  }

  function renderEmpty() {
    clear(head).appendChild(el("span", "rp-code pw-rp-muted", t("Panel_DetailTitle")));
    clear(body).appendChild(el("div", "pw-empty-state pw-empty-top", t("Office_InspectorEmpty")));
  }

  function renderMulti() {
    const list = ids.map(rowById).filter(Boolean);
    clear(head).appendChild(el("span", "rp-code num", t("Office_SelectedOrders", list.length)));
    const b = el("div", "rp-body");
    const stats = el("div", "sum-stats");
    [["Col_OrderCount", String(list.length)], ["Office_TotalArea", fmtAreaUnit(list.reduce((s, r) => s + (r.area_sort || 0), 0))]].forEach(([k, v]) => {
      const bx = el("div", "sum-stat-box");
      bx.appendChild(el("div", "sum-stat-label", t(k)));
      bx.appendChild(el("div", "sum-stat-val num", v));
      stats.appendChild(bx);
    });
    b.appendChild(stats);
    b.appendChild(el("div", "rp-section-sep"));
    list.forEach((r) => {
      const line = el("div", "pw-rp-multi-row");
      line.appendChild(el("span", "num pw-strong", r.code));
      line.appendChild(badge(r.status));
      b.appendChild(line);
    });
    clear(body).appendChild(b);
  }

  // The server's image of the current file covers the drawing once it has loaded; until then, or without one, the drawing stays.
  let shot = null; // {url, img, retried}: kept across renders, so typing in a field does not load it again
  function picture(box) {
    const ord = detail.order;
    if (!ord.thumb_key || ord.file_version < 1 || source.load) return; // a package holds no images
    const url = orderImageUrl(ord.id, ord.thumb_key);
    if (!shot || shot.url !== url) {
      const img = el("img", "rp-preview-img hidden");
      img.alt = ""; // the code, customer and size next to it say the same
      const mine = { url, img, retried: false };
      shot = mine;
      img.addEventListener("load", () => img.classList.remove("hidden"));
      img.addEventListener("error", () => {
        if (mine.retried) return;
        mine.retried = true; // one more try after the 2 s the bridge asks for when its queue is full
        setTimeout(() => { if (shot === mine) img.src = url; }, 2000);
      });
      img.src = url;
    }
    box.appendChild(shot.img);
  }
  function preview(ext) {
    const box = el("div", "rp-preview-box");
    box.id = "rpPreviewBox";
    if (ext) box.dataset.tip = t("Office_OpenFileExt", ext);
    const w = Number(draft.width) || 1000;
    const h = Number(draft.height) || 1000;
    const ratio = w / Math.max(1, h);
    const artW = ratio >= 1 ? Math.min(252, Math.max(132, 118 * Math.min(ratio, 2.2))) : Math.max(82, 112 * ratio);
    const artH = ratio >= 1 ? Math.max(66, Math.min(118, artW / ratio)) : 114;
    // The drawing repeats the customer, size and quantity shown as text below.
    const svg = svgEl("svg", { width: "100%", height: "100%", viewBox: "0 0 320 152", preserveAspectRatio: "xMidYMid meet", class: "pw-block", "aria-hidden": "true" });
    svg.appendChild(svgEl("rect", { x: 0, y: 0, width: 320, height: 152, fill: "var(--bg-subtle)" }));
    const g = svgEl("g", { transform: "translate(" + ((320 - artW) / 2).toFixed(1) + ", " + ((152 - artH) / 2).toFixed(1) + ")" });
    const [W, H, W1, H1] = [artW, artH, artW + 1, artH + 1].map((n) => n.toFixed(1));
    g.appendChild(svgEl("rect", { x: 0, y: 0, width: W, height: H, rx: 3, fill: "var(--bg-canvas)", stroke: "var(--border-control)", "stroke-width": 1 }));
    g.appendChild(svgEl("rect", { x: 6, y: 6, width: (artW - 12).toFixed(1), height: Math.max(18, artH - 12).toFixed(1), rx: 2, fill: "var(--sel-bg)", stroke: "var(--focus-blue)", "stroke-opacity": 0.35, "stroke-dasharray": "3 2" }));
    g.appendChild(svgEl("path", { d: "M-6 0h5M0 -6v5 M" + W1 + " 0h5M" + W + " -6v5 M-6 " + H + "h5M0 " + H1 + "v5 M" + W1 + " " + H + "h5M" + W + " " + H1 + "v5", stroke: "var(--ink-muted)", "stroke-width": 1 }));
    const t1 = svgEl("text", { x: (artW / 2).toFixed(1), y: (artH / 2 - 4).toFixed(1), "text-anchor": "middle", fill: "var(--ink-primary)", "font-size": 12, "font-weight": 650 });
    t1.textContent = (draft.customer || detail.order.code).slice(0, 24);
    const t2 = svgEl("text", { x: (artW / 2).toFixed(1), y: (artH / 2 + 14).toFixed(1), "text-anchor": "middle", fill: "var(--ink-secondary)", "font-size": 11, "font-family": "var(--font-mono)" });
    t2.textContent = dimsText();
    g.appendChild(t1);
    g.appendChild(t2);
    svg.appendChild(g);
    box.appendChild(svg);
    picture(box);
    if (ext) box.appendChild(el("span", "mono pw-ext-tag", ext));
    if (canOpen()) box.addEventListener("click", smbOpen); // mouse shortcut of #rpOpenFileBtn
    return box;
  }
  const dimsText = () => [draft.width && draft.height && dimFromMm(draft.width) + " \u00d7 " + dimFromMm(draft.height) + " " + units.dim, draft.qty && t("Col_Quantity") + " " + draft.qty].filter(Boolean).join(" \u00b7 ");
  const areaText = () => fmtAreaUnit(positive(draft.width) && positive(draft.height) && positive(draft.qty) ? draft.width * draft.height * draft.qty : 0);

  // The server no longer knows an archived order, so its file cannot be opened from here.
  // A draft has no version yet, but its file in the tray opens; the bridge checks the path.
  const canOpen = () => Boolean(detail.order.file_rel_path || detail.order.dropzone_rel_path) && !source.load;
  function fileBlock(ro) {
    const ord = detail.order;
    const nas = detail.nas_status || {};
    const block = el("div", "rp-file-block");
    block.appendChild(preview((ord.file_rel_path || ord.dropzone_rel_path || ".").split(".").pop().toUpperCase()));
    const sync = el("div", "rp-sync-row");
    const atWorkshop = role() === "operator" && (draft.status === "ready" || draft.status === "sync"); // the board's own check
    const ds918 = atWorkshop ? (draft.status === "ready" ? "ready" : "syncing") : ord.published_at ? nas.ds918 : "in_dropzone";
    [["DS923+", "ds923", !ord.path_source_type && draft.status === "draft" ? "awaiting_file" : nas.ds923, t("Kanban_Ds923Ready")], ["DS918+", "ds918", ds918, t("Kanban_Ds918Ready")]].forEach(([name, key, v, there]) => {
      const b = el("span", "badge " + (v === "ready" ? "badge-done" : v === "syncing" || (key === "ds918" && v === "in_dropzone") ? "badge-sync" : "badge-draft"));
      b.appendChild(el("span", "badge-dot"));
      b.appendChild(el("span", null, v === "ready" ? there : name + ": " + nasLabel(key, v)));
      sync.appendChild(b);
    });
    block.appendChild(sync);
    const fileRow = el("div", "rp-file-row");
    const path = field("input", "rp-path-input", "rpPathInput", "path", t("Office_FilePath"));
    path.title = draft.path;
    path.readOnly = ro || draft.status !== "draft";
    fileRow.appendChild(path);
    const open = el("button", "btn adaptive-btn w-open-file");
    open.id = "rpOpenFileBtn";
    open.type = "button";
    open.dataset.tip = t("Btn_OpenFile");
    const oi = el("span", "btn-ico");
    oi.appendChild(ico("external-link", 14));
    open.appendChild(oi);
    open.appendChild(el("span", "btn-txt", t("Btn_OpenFile")));
    open.disabled = !canOpen();
    open.addEventListener("click", smbOpen);
    if (!onCard()) fileRow.appendChild(open);
    if (!ro && ord.file_version >= 1) {
      const rep = el("button", "btn-icon");
      rep.id = "rpReplaceFileBtn";
      rep.type = "button";
      rep.dataset.tip = t("Btn_ReplaceFile");
      rep.setAttribute("aria-label", t("Btn_ReplaceFile"));
      rep.setAttribute("aria-haspopup", "true");
      rep.appendChild(ico("upload-16", 14, 1.5));
      rep.addEventListener("click", () => pickReplacement(rep));
      fileRow.appendChild(rep);
    }
    block.appendChild(fileRow);
    block.appendChild(errorRow("rpPathErr", "pw-err-flush"));
    return block;
  }

  async function smbOpen() {
    const res = await call("POST", API.smbOpen, { order_id: detail.order.id, file_version: detail.order.file_version });
    if (!res.ok) showToast(errorText(res));
  }

  // ---------- Fields ----------
  // codec {show, read}: the draft keeps API units while the control shows the display unit.
  function field(tag, cls, id, key, label, codec) {
    const n = el(tag, cls);
    n.id = id;
    if (tag === "input") n.type = "text";
    if (fields.MAX_LENGTH[key]) n.maxLength = fields.MAX_LENGTH[key];
    n.value = codec ? codec.show(draft[key]) : draft[key];
    if (label) n.setAttribute("aria-label", label);
    n.addEventListener("input", () => { draft[key] = codec ? codec.read(n.value) : n.value; syncState(); });
    return n;
  }
  function errorRow(id, cls) {
    const n = el("div", "prop-error hidden" + (cls ? " " + cls : ""));
    n.id = id;
    n.setAttribute("role", "alert");
    return n;
  }
  function row(label, control, cls) {
    const r = el("div", "prop-row" + (cls ? " " + cls : ""));
    const l = el(/^(INPUT|TEXTAREA)$/.test(control.tagName) ? "label" : "span", "prop-label", label);
    if (control.id) {
      l.id = control.id + "Lbl";
      if (l.tagName === "LABEL") l.htmlFor = control.id;
      else if (control.tagName === "BUTTON") control.setAttribute("aria-labelledby", l.id + " " + control.id);
    }
    r.appendChild(l);
    r.appendChild(control);
    return r;
  }
  const fixed = (value, cls) => el("span", "prop-val-static" + (cls ? " " + cls : ""), value || "\u2014");
  function pick(id, value, onOpen, cls) {
    const b = el("button", "prop-val-btn" + (cls ? " " + cls : ""));
    b.type = "button";
    b.id = id;
    b.dataset.popTrigger = "1";
    b.setAttribute("aria-haspopup", "true");
    b.appendChild(el("span", "pw-ellipsis", value));
    const ch = el("span", "pw-ink-muted");
    ch.appendChild(ico("chevron-down", 12));
    b.appendChild(ch);
    b.addEventListener("click", () => onOpen(b));
    return b;
  }
  // Applies a popover choice, then returns focus to the rebuilt control.
  function choose(id, patch) {
    closePopover();
    if (!draft) return;
    Object.assign(draft, patch);
    render();
    if ($(id)) $(id).focus();
  }
  const scroller = (items) => { const s = el("div", "pw-pop-scroll"); items.forEach((n) => s.appendChild(n)); return s; };

  // Reading the catalogs draws the panel again: the list then opens at the new button, if there still is one.
  async function withCatalogs(btn) {
    if (store.catalogs) return btn;
    const id = ids[0];
    await loadCatalogs();
    return ids[0] === id ? $(btn.id) : null;
  }
  async function openPrinters(from) {
    const btn = await withCatalogs(from);
    if (!btn) return;
    const items = catalog("printers").filter((p) => p.active !== false || p.id === draft.printer).map((p) => popItem(printerLabel(p), {
      active: p.id === draft.printer,
      onClick: () => choose("rpPrinterBtn", fields.withPrinter(p.id, draft, base))
    }));
    openPopover(btn, scroller(items.length ? items : [popTitle(t("Office_None"))]), { focus: true, minWidth: btn.offsetWidth });
  }
  async function openMaterials(from) {
    const btn = await withCatalogs(from);
    if (!btn) return;
    const items = fields.materialsFor(draft.printer).map((m) => popItem(m.name, { active: m.id === draft.material, onClick: () => choose("rpMaterialBtn", { material: m.id }) }));
    openPopover(btn, scroller(items.length ? items : [popTitle(t("Office_None"))]), { focus: true, minWidth: btn.offsetWidth });
  }
  // shortcut: operators known from the loaded orders, any AD account typed in only while none is known; until a bridge route lists AD operators.
  function openPerformers(btn) {
    const known = new Map();
    (source.rows || store.rows).forEach((r) => { if (r.performer_username) known.set(r.performer_username, r.performer || r.performer_username); });
    if (base.performer) known.set(base.performer, base.performerName || base.performer);
    const items = Array.from(known).sort((a, b) => a[1].localeCompare(b[1], "vi")).map(([user, name]) => popItem(name, { active: user === draft.performer, onClick: () => choose("rpPerformerBtn", { performer: user, performerName: name }) }));
    if (items.length) { openPopover(btn, scroller(items), { focus: true, minWidth: btn.offsetWidth }); return; }
    const input = el("input", "confirm-reason-input");
    input.type = "text";
    input.id = "rpPerformerUser";
    input.autocomplete = "off";
    input.addEventListener("keydown", (e) => {
      const user = input.value.trim();
      if (e.key === "Enter" && user) { e.preventDefault(); choose("rpPerformerBtn", { performer: user, performerName: user }); }
    });
    const label = el("label", "pop-title pw-block", t("Detail_PerformerUsername"));
    label.htmlFor = input.id;
    const form = el("div", "pw-pop-form");
    form.appendChild(label);
    form.appendChild(input);
    openPopover(btn, form, { focus: true, minWidth: btn.offsetWidth });
  }

  // Date and 12-hour time in one popover: the mockup's quick picks, any other day on the calendar, exact time below.
  // opts: {from: first quick day, fallback: day used when no value is set, clear: true to offer removing the value}
  function openMoment(btn, ms, set, opts) {
    const id = btn.id;
    let iso = ms === null ? opts.fallback : isoFromMs(ms);
    let minutes = ms === null ? 1020 : minutesOf(ms);
    const commit = () => choose(id, set(atVn(iso, minutes)));
    const days = [0, 1, 2, 3, 4].map((n) => addDays(opts.from, n));
    if (ms !== null && days.indexOf(iso) < 0) days.push(iso);
    days.sort();
    const times = ms === null || TIMES.indexOf(minutes) >= 0 ? TIMES : [minutes].concat(TIMES).sort((a, b) => a - b);
    const grid = el("div", "pw-moment-grid");
    const c1 = el("div");
    c1.appendChild(popTitle(t("Office_DueDate")));
    days.forEach((d) => c1.appendChild(popItem(fmtShort(d), { active: ms !== null && d === iso, onClick: () => { iso = d; commit(); } })));
    c1.appendChild(popItem(t("Office_OtherDate"), { onClick: () => {
      closePopover();
      openCalendar($(id), ms === null ? null : iso, (v) => { iso = v; commit(); }, { todayIso: store.todayIso, focus: true });
    } }));
    const c2 = el("div");
    c2.appendChild(popTitle(t("Office_DueTime")));
    times.forEach((m) => c2.appendChild(popItem(time12(atVn(iso, m)), { active: ms !== null && m === minutes, onClick: () => { minutes = m; commit(); } })));
    grid.appendChild(c1);
    grid.appendChild(c2);
    const exact = el("div", "pw-moment-exact");
    const sel = (label, options, value) => {
      const s = el("select", "pw-moment-sel num");
      s.setAttribute("aria-label", label);
      options.forEach(([v, txt]) => { const o = el("option", null, txt); o.value = String(v); s.appendChild(o); });
      s.value = String(value);
      exact.appendChild(s);
      return s;
    };
    const two = (n) => String(n).padStart(2, "0");
    const hour = sel(t("DeliveryPicker_Hour"), Array.from({ length: 12 }, (_, i) => [i + 1, two(i + 1)]), Math.floor(minutes / 60) % 12 || 12);
    const minute = sel(t("DeliveryPicker_Minute"), Array.from({ length: 60 }, (_, i) => [i, two(i)]), minutes % 60);
    const half = sel(t("DeliveryPicker_Period"), [[0, "AM"], [720, "PM"]], minutes >= 720 ? 720 : 0);
    const apply = el("button", "btn pw-moment-ok", t("Btn_ApplyFilter"));
    apply.type = "button";
    apply.addEventListener("click", () => { minutes = (Number(hour.value) % 12) * 60 + Number(minute.value) + Number(half.value); commit(); });
    exact.appendChild(apply);
    const nodes = [grid, popSep(), exact];
    if (opts.clear && ms !== null) nodes.push(popSep(), popItem(t("DeliveryPicker_Clear"), { onClick: () => choose(id, set(null)) }));
    openPopover(btn, nodes, { focus: true, alignRight: true });
  }

  // The order carries the names of its own printer and material; the catalogs of this page can be late or old. What cannot be edited
  // is told as the order has it (a package: as it was then), an editable field as the catalogs do.
  const OWN_NAME = { printers: ["printer_id", "printer_name", "printer_code"], materials: ["material_id", "material_name"] };
  function nameFor(kind, id, ownFirst) {
    const [idKey, ...keys] = OWN_NAME[kind];
    const d = [detail, conflict].find((x) => x && (x.order[idKey] || null) === id);
    const own = d ? keys.map((k) => d.order[k]).find(Boolean) || "" : "";
    return ownFirst ? own || nameOf(kind, id) : nameOf(kind, id) || own;
  }
  // Core names the finishes in its row, in the order of the ids, and writes "#id" for one it does not know.
  function finishName(id) {
    const at = (detail.post_process_ids || []).indexOf(id);
    const own = (at >= 0 && detail.row && detail.row.finishes[at]) || "";
    return (own !== "#" + id && own) || nameOf("post_processes", id) || t("Office_FinishUnnamed");
  }

  function infoBody(ro) {
    const ord = detail.order;
    const b = el("div", "rp-body");
    const hero = el("div", "rp-hero-row");
    if (ro) hero.appendChild(el("span", "pw-rp-hero", draft.customer));
    else {
      const c = field("input", "rp-hero-cust", "rpCustInput", "customer", t("Col_Customer"));
      c.placeholder = t("Office_CustomerPlaceholder");
      hero.appendChild(c);
    }
    const area = el("span", "num pw-rp-area", areaText());
    area.id = "rpAreaReadout";
    hero.appendChild(area);
    b.appendChild(hero);
    b.appendChild(errorRow("rpCustErr", "pw-err-flush"));
    const delivery = isOffice() && !source.load ? deliveryBlock(detail) : null;
    if (delivery) {
      b.appendChild(delivery);
      b.appendChild(el("div", "rp-section-sep"));
    }

    const late = isOverdue({ status: draft.status, due_sort: draft.due }, store.todayIso) ? " pw-danger" : "";
    const dueText = draft.due === null ? t("DeliveryPicker_Unscheduled") : fmtDateTime(draft.due * 1000);
    const firstDay = draft.received > store.todayIso ? draft.received : store.todayIso;
    b.appendChild(row(t("Office_Col_Due"), ro ? fixed(dueText, "num" + late) : pick("rpDueBtn", dueText, (btn) => openMoment(btn, draft.due === null ? null : draft.due * 1000, (ms) => ({ due: ms === null ? null : ms / 1000 }), { from: firstDay, fallback: firstDay, clear: true }), "num" + late)));
    b.appendChild(errorRow("rpDueErr"));
    b.appendChild(row(t("Col_ReceivedDate"), ro ? fixed(fmtDate(draft.received), "num pw-muted") : pick("rpReceivedBtn", fmtDate(draft.received), (btn) => {
      closePopover();
      openCalendar(btn, draft.received || null, (iso) => choose("rpReceivedBtn", { received: iso }), { todayIso: store.todayIso, focus: true });
    }, "num")));
    b.appendChild(errorRow("rpReceivedErr"));
    if (draft.status === "done") {
      const doneText = draft.doneAt ? fmtDateTime(draft.doneAt) : "";
      b.appendChild(row(t("Status_done"), !isOffice() || conflict || locked() ? fixed(doneText, "num") : pick("rpDoneAtBtn", doneText, (btn) => openMoment(btn, draft.doneAt, (ms) => ({ doneAt: ms }), { from: addDays(store.todayIso, -4), fallback: store.todayIso }), "num")));
      b.appendChild(errorRow("rpDoneErr"));
    }
    b.appendChild(el("div", "rp-section-sep"));
    const printer = nameFor("printers", draft.printer, ro);
    const material = nameFor("materials", draft.material, ro);
    b.appendChild(row(t("Col_Printer"), ro ? fixed(printer) : pick("rpPrinterBtn", printer, openPrinters)));
    b.appendChild(errorRow("rpPrinterErr"));
    b.appendChild(row(t("Office_Material"), ro ? fixed(material) : pick("rpMaterialBtn", material, openMaterials)));
    b.appendChild(errorRow("rpMaterialErr"));
    if (ro) b.appendChild(row(t("Office_DimsQty"), fixed(dimsText(), "num"), "prop-row-stack"));
    else {
      const grid = el("div", "dim-grid");
      [["rpWInput", "width", "Detail_Width"], ["rpHInput", "height", "Detail_Height"], null, ["rpQtyInput", "qty", "Detail_Quantity"]].forEach((d) => {
        if (!d) { grid.appendChild(el("span", "dim-unit-static num", units.dim)); return; }
        const isQty = d[1] === "qty";
        const n = field("input", "dim-input num", d[0], d[1], t(d[2]), isQty ? null : { show: dimFromMm, read: dimToMm });
        n.type = "number";
        n.min = isQty || units.dim === "mm" ? "1" : "0";
        n.step = isQty || units.dim === "mm" ? "1" : "any";
        n.setAttribute("aria-describedby", "rpSizeErr");
        grid.appendChild(n);
      });
      b.appendChild(row(t("Office_DimsQty"), grid, "prop-row-stack"));
    }
    b.appendChild(errorRow("rpSizeErr"));
    const chips = el("div", "pp-chips");
    chips.id = "rpFinishes";
    chips.setAttribute("role", "group");
    chips.setAttribute("aria-label", t("Col_PostProcesses"));
    if (source.load) ((rowById(ord.id) || {}).finishes || []).forEach((name) => chips.appendChild(el("span", "pp-chip active ro", name)));
    const listed = source.load ? [] : catalog("post_processes").filter((p) => draft.finishes.indexOf(p.id) >= 0 || (!ro && p.active !== false)).map((p) => p.id);
    const unlisted = source.load ? [] : draft.finishes.filter((id) => listed.indexOf(id) < 0); // of the order, but not in the catalogs of this page
    listed.concat(unlisted).forEach((id) => {
      const on = draft.finishes.indexOf(id) >= 0;
      if (ro || unlisted.indexOf(id) >= 0) { chips.appendChild(el("span", "pp-chip active ro", finishName(id))); return; }
      const c = el("button", "pp-chip" + (on ? " active" : ""), nameOf("post_processes", id));
      c.type = "button";
      c.id = "rpPp" + id;
      c.setAttribute("aria-pressed", String(on));
      c.addEventListener("click", () => choose(c.id, { finishes: (on ? draft.finishes.filter((x) => x !== id) : draft.finishes.concat(id)).sort((x, y) => x - y) }));
      chips.appendChild(c);
    });
    if (!chips.childNodes.length) chips.appendChild(fixed(t("Office_None"), "pw-muted"));
    const pp = row(t("Col_PostProcesses"), chips, "pw-align-start");
    pp.firstChild.classList.add("pw-pt4");
    b.appendChild(pp);
    b.appendChild(el("div", "rp-section-sep"));
    const performer = draft.performerName || draft.performer;
    b.appendChild(row(t("Col_Performer"), ro ? fixed(performer) : pick("rpPerformerBtn", performer, openPerformers)));
    b.appendChild(errorRow("rpPerformerErr"));
    b.appendChild(row(t("Kanban_Assignee"), fixed(ord.assignee_display_name || ord.assignee_username, "pw-muted")));
    if (role() === "manager") b.appendChild(row(t("Office_ZoneShort"), fixed(zoneLabel(ord.last_network_zone), "pw-zone")));
    let note = fixed(draft.note, "pw-wrap");
    if (!ro) {
      note = field("textarea", "rp-note", "rpNoteInput", "note");
      note.placeholder = t("Office_NotePlaceholder");
    }
    const nr = row(t("Detail_Notes"), note, "pw-align-start");
    nr.firstChild.classList.add("pw-pt5");
    b.appendChild(nr);
    return b;
  }

  function historyBody() {
    const b = el("div", "rp-body");
    const section = (titleKey, items, emptyKey, text) => {
      const s = el("div", "rp-hist-section");
      s.appendChild(el("div", "rp-hist-sec-title", t(titleKey, items.length)));
      const list = el("div", "rp-hist-list");
      if (!items.length) list.appendChild(el("div", "rp-hist-empty", t(emptyKey)));
      items.forEach((it) => list.appendChild(el("div", "rp-hist-item", text(it))));
      s.appendChild(list);
      return s;
    };
    const versions = (detail.file_versions || []).slice().sort((a, b2) => b2.version_no - a.version_no);
    const events = (detail.events || []).slice().sort((a, b2) => b2.created_at - a.created_at);
    b.appendChild(section("Office_HistVersions", versions, "Office_HistNoVersions", (v) => "v" + v.version_no + " \u00b7 " + (v.file_name || "") + " \u00b7 " + fmtDateTime(v.published_at)));
    b.appendChild(el("div", "rp-section-sep"));
    b.appendChild(section("Office_HistEvents", events, "Office_HistNoEvents", eventText));
    return b;
  }

  // ---------- Conflict ----------
  function conflictBox() {
    const theirs = toDraft(conflict);
    const box = el("div", "pw-conflict");
    box.id = "rpConflict";
    box.tabIndex = -1;
    box.setAttribute("role", "alert");
    box.appendChild(el("div", "pw-conflict-title", t("Office_ConflictTitle")));
    const table = el("table", "pw-conflict-table");
    const hr = el("tr");
    ["Office_ConflictField", "Office_ConflictMine", "Cert_Server"].forEach((k) => { const th = el("th", null, t(k)); th.scope = "col"; hr.appendChild(th); });
    const thead = el("thead");
    thead.appendChild(hr);
    table.appendChild(thead);
    const tb = el("tbody");
    KEYS.filter((k) => differs(k, draft, theirs)).forEach((k) => {
      const [labelKey, plain] = FIELDS[k];
      const kind = { printer: "printers", material: "materials" }[k];
      const show = kind ? (v) => nameFor(kind, v[k], true) : plain;
      const tr = el("tr");
      const th = el("th", null, t(labelKey));
      th.scope = "row";
      tr.appendChild(th);
      tr.appendChild(el("td", same(draft[k], base[k]) ? "pw-muted" : "pw-strong", show(draft) || "\u2014"));
      tr.appendChild(el("td", same(theirs[k], base[k]) ? "pw-muted" : "pw-strong", show(theirs) || "\u2014"));
      tb.appendChild(tr);
    });
    table.appendChild(tb);
    box.appendChild(table);
    const btns = el("div", "confirm-btns");
    const mk = (id, cls, labelKey, fn) => {
      const b = el("button", "btn " + cls, t(labelKey));
      b.type = "button";
      b.id = id;
      b.addEventListener("click", () => { fn(); render(); $("rightPanel").querySelector("[data-rp-tab].active").focus(); });
      btns.appendChild(b);
    };
    mk("rpUseServer", "", "Office_UseServer", () => { const d = conflict; discard(); adopt(d); });
    // Unsaved fields can only move to the new revision while the server still accepts edits.
    if (canEdit(conflict)) mk("rpKeepMine", "btn-primary", "Office_KeepMine", () => adopt(conflict));
    box.appendChild(btns);
    return box;
  }

  // ---------- Save ----------
  function problems(publishing) {
    const p = publishing ? fields.publishProblems(base, draft) : fields.problems(draft.status !== "draft", base, draft);
    p.size = p.width || p.height || p.qty;
    const received = detail.order.received_date;
    if (!same(draft.doneAt, base.doneAt) && (draft.doneAt > Date.now() || (received && isoFromMs(draft.doneAt) < received))) p.done = t("Detail_DoneAtOutOfRange");
    if (!same(draft.path, base.path) && relPath() === null) p.path = t("Office_PathOutsideRoot", text(roots().office_sanxuat_unc_root));
    return p;
  }
  // The typed path as the server stores it: relative to the SanXuat root, null when it points elsewhere.
  function relPath() {
    const root = text(roots().office_sanxuat_unc_root).replace(/\\+$/, "") + "\\";
    const p = draft.path.trim().replace(/\//g, "\\");
    if (p.toLowerCase().indexOf(root.toLowerCase()) === 0) return p.slice(root.length).replace(/\\/g, "/") || null;
    return !p || p[0] === "\\" || p[1] === ":" ? null : p.replace(/\\/g, "/");
  }
  async function save() {
    const keys = dirtyKeys();
    if (!keys.length || saving || conflict) return false;
    const p = problems();
    const first = p.path || p.due || p.done || p.size;
    if (first) { showToast(first); return false; }
    if (p.customer || p.material) {
      showToast(p.customer || p.material);
      const control = $(p.customer ? "rpCustInput" : "rpMaterialBtn");
      if (control) control.focus();
      return false;
    }
    const id = detail.order.id;
    const code = detail.order.code;
    let reason = {};
    if (draft.status !== "draft" && role() === "coordinator") {
      // done-at takes a written reason only (server EditDoneAtRequest).
      const group = keys.indexOf("doneAt") >= 0 ? "done_at" : keys.indexOf("printer") >= 0 ? "change_printer" : "edit";
      const ok = await requestConfirm({ message: t("Office_SaveConfirm", code), requireReason: true, reasonGroup: group });
      if (!ok || conflict || !detail || detail.order.id !== id) return false;
      reason = group === "done_at" ? { reason_text: ok.reason_text } : ok;
    }
    const form = Object.assign({ relPath: relPath() }, draft);
    const failed = await write(fields.saveRequests(id, draft.status !== "draft", base, form, dirtyKeys()), reason);
    if (!failed) showToast(t("Office_Saved", code));
    return !failed;
  }
  // Sends the requests in order, each on the revision the previous one returned. Returns the failed response or null.
  async function write(list, reason) {
    const id = detail.order.id;
    const gen = ++reqGen; // an older GET must not land on top of the write
    const here = () => gen === reqGen && detail && detail.order.id === id;
    saving = true;
    syncState();
    const failed = await fields.sendRequests(list, detail.order.revision, reason, (d, keys) => { if (here()) adopt(d, keys); });
    saving = false;
    const again = missedEvent;
    missedEvent = false;
    if (!here()) return failed;
    render();
    if (failed && (failed.status === 403 || failed.status === 404)) refresh(); // the reload tells whether it is still ours to see
    else if (again || (failed && isStale(failed))) await refresh();
    if (failed && !conflict) showToast(errorText(failed));
    return failed;
  }

  function pickReplacement(btn) {
    const files = store.dropzone.filter((f) => f.state === "ready" || f.state === "stale_gt_7d");
    const chosen = app.views.dropzone.selected();
    const items = files.map((f) => popItem(f.rel_path.split(/[\\/]/).pop(), {
      active: chosen.length === 1 && chosen[0] === f.rel_path,
      onClick: async () => {
        closePopover();
        const ord = detail.order;
        let reason = {};
        if (role() === "coordinator") {
          reason = await requestConfirm({ message: t("Office_ReplaceConfirm", ord.code), requireReason: true, reasonGroup: "replace_file" });
          if (!reason || !detail || detail.order.id !== ord.id) return;
        }
        const failed = await write([["POST", API.orderAction(ord.id, "replace-file"), { dropzone_rel_path: f.rel_path }, []]], reason);
        if (!failed && detail) showToast(t("Office_FileReplaced", ord.code, detail.order.file_version));
      }
    }));
    openPopover(btn, [popTitle(t(files.length ? "Dialog_SelectReadyFile" : "Office_EmptyTray"))].concat(items.length ? scroller(items) : []), { focus: true, alignRight: true });
  }

  // Every missing field is marked at its place and the first one gets the focus; nothing is sent.
  function readyToPublish() {
    toPublish = true;
    tab = "info";
    render();
    const bad = MARKS.find(([id]) => $(id) && $(id).textContent);
    toPublish = Boolean(bad);
    if (!bad) return true;
    showToast(t("Office_PublishIncomplete", detail.order.code));
    if ($(bad[2])) $(bad[2]).focus();
    return false;
  }

  function footer() {
    const ord = detail.order;
    const p = allowed(draft.status, role());
    const f = el("div", "rp-footer");
    f.id = "rpFooter";
    if (locked()) { f.classList.add("hidden"); return f; }
    const line = el("div", "rp-footer-row");
    const acts = el("div", "rp-footer-actions");
    const mk = (cls, iconName, labelKey, action, opts) => {
      const b = el("button", "btn adaptive-btn w-footer-act " + cls);
      b.type = "button";
      b.dataset.act = action;
      b.dataset.tip = t(opts.tip || labelKey);
      const bi = el("span", "btn-ico");
      bi.appendChild(ico(iconName, 13, 1.6));
      b.appendChild(bi);
      b.appendChild(el("span", "btn-txt", t(labelKey)));
      b.addEventListener("click", opts.run || act(action, opts));
      acts.appendChild(b);
    };
    const mkIcon = (iconName, labelKey, action, opts) => {
      const b = el("button", "btn-icon pw-ring" + (opts.danger ? " pw-ico-danger" : ""));
      b.type = "button";
      b.dataset.act = action;
      b.dataset.tip = t(opts.tip || labelKey);
      b.setAttribute("aria-label", b.dataset.tip);
      b.appendChild(ico(iconName, 13, 1.6));
      b.addEventListener("click", act(action, opts));
      acts.appendChild(b);
    };
    const act = (action, opts) => async () => {
      if (action === "publish" && !readyToPublish()) return;
      const cancelFirst = action === "soft-delete" && ord.status !== "cancelled"; // only what the question said is agreed to
      // Owner's rule: publishing never asks, completing asks only who owes a reason. The rest asks everyone.
      const ok = action === "publish" || (action === "complete" && !opts.reason) ? {} : await requestConfirm({ message: askText(action, ord.code, cancelFirst), danger: opts.danger, reasonGroup: opts.group, requireReason: Boolean(opts.reason) });
      if (!ok || !detail || detail.order.id !== ord.id) return;
      if (detail.order.revision !== ord.revision) { // the answer was about an older state, and a new question here could be answered unread
        showToast(t("Office_OrderChangedReview", ord.code));
        return;
      }
      // The workshop and the copy get what is on screen, so unsaved edits go in first.
      if ((action === "publish" || action === "duplicate") && dirtyKeys().length && !(await save())) return;
      const now = detail.order;
      if (action === "duplicate") { app.views.orders.duplicateOne(now); return; }
      const res = action === "delete"
        ? await call("DELETE", API.order(now.id) + "?expected_revision=" + encodeURIComponent(now.revision))
        : await call("POST", API.orderAction(now.id, action), { expected_revision: now.revision, expected_file_version: now.file_version, reason_code: ok.reason_code, reason_text: ok.reason_text, cancel_first: cancelFirst || undefined });
      // Complete goes through the batch route: 200 with one result, also for a conflict or a refusal.
      const one = res.ok && Array.isArray(res.data.results) ? res.data.results[0] : null;
      if (!res.ok || (one && one.status !== "completed")) {
        showToast(errorText(one ? { status: 409, data: { error_code: one.error_code } } : res));
        refresh(); // changed or deleted by someone else, or done here although the answer got lost
        return;
      }
      showToast(DONE_TEXT[action](now.code));
      const deleted = action === "delete" || action === "soft-delete";
      if (detail && detail.order.id === now.id) { if (deleted) gone(); else refresh(); }
      if (deleted) removeRows([now.id]); // while Core only polls, no event says so
    };
    if (p.publish) mk("btn-primary", "send-16", "Btn_Publish", "publish", { tip: "Office_TipPublish" });
    if (role() === "operator") {
      acts.classList.add("is-wide");
      if (!onCard() && app.views.kanban && app.views.kanban.canComplete(ord.id)) mk("btn-success-ghost sec", "check", "Btn_Complete", "complete", { tip: "Office_TipComplete", run: () => app.views.kanban.complete([ord.id]) });
    } else if (p.complete) mk("btn-success-ghost sec", "check", "Btn_Complete", "complete", { group: "complete", reason: p.completeReason });
    if (p.reopen) mk("sec", "reopen-16", "Btn_Reopen", "reopen", { tip: "Office_TipReopen", group: "reopen", reason: p.reopenReason });
    if (p.cancel) mk("btn-danger-ghost sec", "cancel-16", "Btn_CancelOrder", "cancel", { danger: true, group: "cancel_delete", reason: p.cancelReason });
    if (isOffice()) mkIcon("copy", "Batch_Duplicate", "duplicate", {});
    if (p.deleteDraft) mkIcon("trash-16", "Office_DeleteDraft", "delete", { danger: true });
    if (p.softDelete) mkIcon("trash-16", "Btn_SoftDelete", "soft-delete", { tip: "Office_TipSoftDelete", danger: true, group: "cancel_delete", reason: p.delReason });
    line.appendChild(acts);
    if (canEdit(detail) || (isOffice() && draft.status === "done")) {
      const s = el("button", "btn adaptive-btn w-footer-save");
      s.id = "rpSaveBtn";
      s.type = "button";
      s.dataset.tip = t("Btn_SaveOrder");
      const si = el("span", "btn-ico");
      si.appendChild(ico("save", 13, 1.8));
      s.appendChild(si);
      s.appendChild(el("span", "btn-txt", t("Btn_SaveShort")));
      s.addEventListener("click", save);
      line.appendChild(s);
    }
    f.appendChild(line);
    f.classList.toggle("hidden", !line.querySelector("button"));
    return f;
  }

  // What follows the draft without rebuilding the inputs: Save, the area and the messages under the fields.
  function syncState() {
    if (!draft) return;
    const s = $("rpSaveBtn");
    if (s) {
      const on = dirtyKeys().length > 0 && !conflict;
      s.classList.toggle("btn-primary", on);
      s.disabled = !on || saving;
    }
    if ($("rpAreaReadout")) $("rpAreaReadout").textContent = areaText();
    const p = isOffice() ? problems(toPublish && draft.status === "draft") : {}; // an operator cannot do anything about them
    if (!toPublish) { // told by the toast of Save, except a material the new printer has emptied
      p.customer = "";
      if (draft.material) p.material = "";
    }
    MARKS.forEach(([id, key, control]) => {
      const msg = p[key] || "";
      const n = $(id);
      if (!n) return;
      if (n.textContent !== msg) n.textContent = msg;
      n.classList.toggle("hidden", !msg);
      const c = $(control);
      if (!c) return;
      c.setAttribute("aria-invalid", String(Boolean(msg)));
      c.setAttribute("aria-describedby", id);
    });
  }

  function renderDetail() {
    const ro = !canEdit(detail) || Boolean(conflict);
    clear(head);
    head.appendChild(el("span", "rp-code num", detail.order.code));
    head.appendChild(el("span", "cell-ver num", "v" + draft.version));
    head.appendChild(badge(draft.status));
    body.appendChild(fileBlock(ro));
    const bar = el("div", "rp-tabs-bar");
    const list = el("div", "rp-tabs-list");
    list.setAttribute("role", "tablist");
    list.setAttribute("aria-label", t("Panel_DetailTitle"));
    const open = (k) => { tab = k; render(); $("rpTab-" + k).focus(); };
    [["info", "Office_TabInfo"], ["history", "Office_TabHistory"]].forEach(([k, labelKey]) => {
      const b = el("button", "rp-tab-btn" + (tab === k ? " active" : ""));
      b.type = "button";
      b.id = "rpTab-" + k;
      b.setAttribute("role", "tab");
      b.setAttribute("aria-selected", String(tab === k));
      b.setAttribute("aria-controls", "rpTabPanel");
      b.tabIndex = tab === k ? 0 : -1;
      if (tab === k) b.dataset.active = "";
      b.dataset.rpTab = k;
      b.appendChild(el("span", null, t(labelKey)));
      if (k === "history") b.appendChild(el("span", "rp-tab-cnt num", String((detail.file_versions || []).length + (detail.events || []).length)));
      b.addEventListener("click", () => open(k));
      list.appendChild(b);
    });
    list.addEventListener("keydown", (e) => {
      if (e.key === "ArrowLeft" || e.key === "ArrowRight") { e.preventDefault(); open(tab === "info" ? "history" : "info"); }
    });
    bar.appendChild(list);
    body.appendChild(bar);
    const panel = tab === "history" ? historyBody() : infoBody(ro);
    panel.id = "rpTabPanel";
    panel.setAttribute("role", "tabpanel");
    panel.setAttribute("aria-labelledby", "rpTab-" + tab);
    panel.tabIndex = 0; // scrollable with the keyboard
    if (conflict) panel.insertBefore(conflictBox(), panel.firstChild);
    body.appendChild(panel);
    body.appendChild(footer());
    syncState();
  }

  function render() {
    if (ids.length >= 2) { renderMulti(); return; }
    if (!ids.length) { renderEmpty(); return; }
    // Rebuilding the panel must not take the caret or the scroll position away.
    const at = body.contains(document.activeElement) ? document.activeElement : null;
    const caret = at && at.id ? { id: at.id, start: at.type === "text" || at.tagName === "TEXTAREA" ? at.selectionStart : null, end: at.selectionEnd } : null;
    const top = $("rpTabPanel") ? $("rpTabPanel").scrollTop : 0;
    clear(body);
    if (!detail) {
      const known = rowById(ids[0]);
      clear(head).appendChild(el("span", "rp-code num", known ? known.code : t("Panel_DetailTitle")));
      const state = el("div", "pw-empty-state", failure || t("Office_Loading"));
      if (failure) {
        const again = el("button", "btn", t("Btn_Refresh"));
        again.type = "button";
        again.addEventListener("click", () => { failure = null; load(ids[0]); });
        state.appendChild(again);
      }
      body.appendChild(state);
      return;
    }
    renderDetail();
    $("rpTabPanel").scrollTop = top;
    const n = caret && $(caret.id);
    if (n) {
      n.focus();
      if (caret.start !== null && n.setSelectionRange) n.setSelectionRange(caret.start, caret.end);
    }
  }

  // Double-click pins the inspector (spec item 13).
  $("rightPanel").addEventListener("dblclick", (e) => { if (!e.target.closest("button, input, textarea")) app.pinInspector(); });
  store.on("rows", () => { if (ids.length > 1) render(); rowsRead(store.rows, "board"); });
  ["units", "today"].forEach((evt) => store.on(evt, () => { if (ids.length) render(); }));
  let drawnFrom = store.catalogs;
  store.on("catalogs", () => { // also told with every load of the rows
    if (store.catalogs === drawnFrom) return;
    drawnFrom = store.catalogs;
    if (ids.length) render();
  });
  render();

  return {
    showFor,
    shown() {
      const now = app.layout.tab + ":" + onScreen();
      if (now === shownOn) return;
      shownOn = now;
      if (!detail) return;
      render(); // what can be done with the order depends on the view
      markSeen();
    },
    rowsRead, // the calendar loads rows of its own
    dirty: () => dirtyKeys().length > 0,
    currentIds: () => ids.slice(),
    // Event touched these IDs (null = reconnect); refresh or drop the open detail.
    touched(changed, deleted) {
      if (source.load) return;
      if (deleted && ids.length > 1) {
        const left = ids.filter((id) => changed.map(String).indexOf(String(id)) < 0);
        if (left.length < ids.length) showFor(left, { rows: source.rows, passive: true });
        return;
      }
      if (ids.length !== 1) return;
      if (changed && changed.map(String).indexOf(String(ids[0])) < 0) return;
      if (deleted) gone(t("Office_OrderRemoved")); else refresh();
    }
  };
}
