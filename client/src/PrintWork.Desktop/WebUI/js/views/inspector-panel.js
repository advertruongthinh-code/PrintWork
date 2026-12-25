// "Chi tiet lenh": preview + SMB open on top, Info / History tabs below, editable fields, footer actions and Save.
// Each selection loads GET /local/api/orders/{id}; a response is applied only while id, session and request generation still
// match. Edits live in a draft over the loaded revision: a newer server revision is compared with it, never overwritten.
import { API, $, t, el, ico, clear, call, errorText, store, badge, fmtDate, fmtDateTime, fmtShort, fmtAreaUnit, units, dimFromMm, dimToMm, orderImageUrl, time12, isoFromMs, addDays, loadCatalogs, isOverdue } from "../core/store.js";
import { requestConfirm, showToast, openPopover, closePopover, popItem, popTitle, popSep, REASON_LABEL } from "../core/confirm-modal.js";
import { openCalendar } from "../core/pw-calendar-widget.js";
import { nasLabel, zoneLabel } from "./orders-view.js";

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

// ---------- Editable model ----------
const catalog = (kind) => (store.catalogs && Array.isArray(store.catalogs[kind]) ? store.catalogs[kind] : []);
const itemOf = (kind, id) => catalog(kind).find((x) => x.id === id);
const nameOf = (kind, id) => { const it = itemOf(kind, id); return it ? it.name : "#" + id; };
const materialsOf = (printerId) => { const m = catalog("printer_materials").find((x) => x.printer_id === printerId); return m && Array.isArray(m.material_ids) ? m.material_ids : []; };

// WebOrderProjector.StatusGroup.
function statusOf(d) {
  const o = d.order;
  if (o.status === "done" || o.status === "cancelled") return o.status;
  if (o.published_at === null || o.published_at === undefined) return "draft";
  return d.nas_status && d.nas_status.ds918 === "ready" ? "ready" : "sync";
}
const uncJoin = (root, rel) => (rel ? String(root || "").replace(/\\+$/, "") + "\\" + rel.replace(/\//g, "\\") : "");
const text = (v) => (v === null || v === undefined ? "" : String(v));
const moment = (ms) => fmtDate(isoFromMs(ms)) + " " + time12(ms);

// [draft key, label key, display]. status and version are compared but never edited here.
const FIELDS = [
  ["status", "Col_Status", (v) => badge(v).textContent],
  ["version", "Col_FileVersion", (v) => "v" + v],
  ["customer", "Col_Customer", (v) => v],
  ["due", "Office_Col_Due", (v) => (v === null ? t("DeliveryPicker_Unscheduled") : moment(v * 1000))],
  ["doneAt", "Col_DoneAt", (v) => (v === null ? "" : moment(v))],
  ["printer", "Col_Printer", (v) => (v ? nameOf("printers", v) : "")],
  ["material", "Office_Material", (v) => (v ? nameOf("materials", v) : "")],
  ["width", "Detail_Width", (v) => dimFromMm(v)],
  ["height", "Detail_Height", (v) => dimFromMm(v)],
  ["qty", "Detail_Quantity", (v) => v],
  ["finishes", "Col_PostProcesses", (v) => v.map((id) => nameOf("post_processes", id)).join(", ")],
  ["performer", "Col_Performer", (v, d) => d.performerName || v],
  ["note", "Detail_Notes", (v) => v],
  ["path", "Office_FilePath", (v) => v]
];
const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);
// The NAS copy finishing (sync to ready) is not somebody else's edit.
const stage = (v) => (v === "ready" ? "sync" : v);
const differs = (k, a, b) => (k === "status" ? stage(a.status) !== stage(b.status) : !same(a[k], b[k]));
const positive = (v) => /^[1-9]\d{0,8}$/.test(v);
const TIMES = [540, 615, 870, 975, 1020]; // quick picks of the mockup, minutes after midnight
const minutesOf = (ms) => { const d = new Date(ms + 7 * 3600000); return d.getUTCHours() * 60 + d.getUTCMinutes(); };
const atVn = (iso, minutes) => Date.parse(iso + "T00:00:00+07:00") + minutes * 60000;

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
  let tab = "info";
  let reqGen = 0;
  let sessionGen = 0;
  const head = $("rpHeaderTitle");
  const body = $("rpContent");

  const rowById = (id) => store.rows.find((r) => r.id === id);
  const roots = () => app.uncRoots || {};
  const role = () => (store.user ? store.user.role : "");
  const isOffice = () => role() === "manager" || role() === "coordinator";
  const dirtyKeys = () => (draft ? FIELDS.map((f) => f[0]).filter((k) => !same(draft[k], base[k])) : []);
  // Server rule (patch_order): only pending orders take field edits; a done order only takes its completion time.
  const canEdit = (d) => isOffice() && d.order.status === "pending";

  function uncOf(o) {
    const r = roots();
    if (o.file_rel_path) return uncJoin(role() === "operator" ? r.workshop_unc_root : r.office_sanxuat_unc_root, o.file_rel_path);
    return uncJoin(r.office_dropzone_unc_root, o.dropzone_rel_path);
  }
  function toDraft(d) {
    const o = d.order;
    return {
      status: statusOf(d), version: o.file_version || 0, customer: text(o.customer_name),
      due: o.expected_delivery_at === undefined ? null : o.expected_delivery_at, doneAt: o.done_at || null,
      printer: o.printer_id || null, material: o.material_id || null,
      width: text(o.width_mm), height: text(o.height_mm), qty: text(o.quantity),
      finishes: (d.post_process_ids || []).slice().sort((a, b) => a - b),
      performer: text(o.performer_username), performerName: text(o.performer_display_name),
      note: text(o.notes), path: uncOf(o)
    };
  }
  // Takes d as the new base and keeps the user's unsaved fields, except the ones just saved.
  function adopt(d, saved) {
    const keep = dirtyKeys().filter((k) => !saved || saved.indexOf(k) < 0);
    const mine = draft;
    detail = d;
    base = toDraft(d);
    draft = toDraft(d);
    keep.forEach((k) => { draft[k] = mine[k]; });
    if (keep.indexOf("performer") >= 0) draft.performerName = mine.performerName;
    conflict = null;
  }
  function discard() {
    reqGen++;
    detail = base = draft = conflict = failure = null;
  }

  async function showFor(nextIds, opts) {
    let next = (nextIds || []).slice();
    if (!(opts && opts.force) && same(next, ids) && (detail || !next.length)) { render(); return; }
    if (dirtyKeys().length && !same(next, ids)) {
      if (asking) return;
      asking = true;
      const sess = sessionGen;
      const ok = await requestConfirm({ message: t("Office_DiscardConfirm"), danger: true });
      asking = false;
      if (!ok || sess !== sessionGen) return;
    }
    discard();
    ids = next;
    if (ids.length === 1) load(ids[0]); else render();
  }

  // One GET bound to the selected ID, the session and the request; null when any of them moved on.
  async function fetchDetail(id) {
    const gen = ++reqGen;
    const sess = sessionGen;
    const res = await call("GET", API.order(id));
    if (gen !== reqGen || sess !== sessionGen || ids.length !== 1 || ids[0] !== id) return null;
    if (res.ok && res.data.order) return res.data;
    if (res.status === 401) app.endSession();
    else if (res.status === 403 || res.status === 404) gone(errorText(res));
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
    const theirs = toDraft(d);
    const changedThere = FIELDS.some((f) => differs(f[0], theirs, base));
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
    if (!store.user || ord.status !== "pending" || !ord.published_at || ord.seen_at) return;
    if (ord.performer_username !== store.user.username) return;
    const res = await call("POST", API.orderAction(ord.id, "seen"), { expected_file_version: ord.file_version });
    if (res.ok && detail && detail.order === ord) refresh();
  }

  function renderEmpty() {
    clear(head).appendChild(el("span", "rp-code pw-rp-muted", t("Panel_DetailTitle")));
    clear(body).appendChild(el("div", "pw-empty-state", t("Office_InspectorEmpty")));
  }

  function renderMulti() {
    const list = ids.map(rowById).filter(Boolean);
    clear(head).appendChild(el("span", "rp-code num", t("Office_SelectedOrders", list.length)));
    const b = el("div", "rp-body");
    const stats = el("div", "sum-stats");
    [["Calendar_TotalOrders", String(list.length)], ["Office_TotalArea", fmtAreaUnit(list.reduce((s, r) => s + (r.area_sort || 0), 0))]].forEach(([k, v]) => {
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
    if (!ord.thumb_key || ord.file_version < 1) return;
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
    box.dataset.tip = t("Office_OpenFileExt", ext);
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
    box.appendChild(el("span", "mono pw-ext-tag", ext));
    if (detail.order.file_version >= 1) box.addEventListener("click", smbOpen); // mouse shortcut of #rpOpenFileBtn
    return box;
  }
  const dimsText = () => (draft.width && draft.height ? dimFromMm(draft.width) + " \u00d7 " + dimFromMm(draft.height) + " " + units.dim : "\u2014") + (draft.qty ? " \u00b7 " + t("Col_Quantity") + " " + draft.qty : "");
  const areaText = () => (positive(draft.width) && positive(draft.height) && positive(draft.qty) ? fmtAreaUnit(draft.width * draft.height * draft.qty) : "");

  function fileBlock(ro) {
    const ord = detail.order;
    const nas = detail.nas_status || {};
    const block = el("div", "rp-file-block");
    block.appendChild(preview((ord.file_rel_path || ord.dropzone_rel_path || "x.tif").split(".").pop().toUpperCase()));
    const sync = el("div", "rp-sync-row");
    [["DS923+", nas.ds923], ["DS918+", nas.ds918]].forEach(([name, v]) => {
      const b = el("span", "badge " + (v === "ready" ? "badge-done" : v === "syncing" ? "badge-sync" : "badge-draft"));
      b.appendChild(el("span", "badge-dot"));
      b.appendChild(el("span", null, name + ": " + nasLabel(v)));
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
    open.disabled = !(ord.file_version >= 1);
    open.addEventListener("click", smbOpen);
    fileRow.appendChild(open);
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
    b.appendChild(el("span", "pw-ellipsis", value || "\u2014"));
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

  async function openPrinters(btn) {
    if (!store.catalogs) await loadCatalogs();
    const items = catalog("printers").filter((p) => p.active !== false || p.id === draft.printer).map((p) => popItem(p.name + (p.max_width_mm ? " (" + p.max_width_mm / 1000 + "m)" : ""), {
      active: p.id === draft.printer,
      onClick: () => {
        const ok = materialsOf(p.id);
        const first = catalog("materials").find((m) => m.active !== false && ok.indexOf(m.id) >= 0);
        choose("rpPrinterBtn", { printer: p.id, material: first && ok.indexOf(draft.material) < 0 ? first.id : draft.material });
      }
    }));
    openPopover(btn, scroller(items.length ? items : [popTitle(t("Office_None"))]), { focus: true, minWidth: btn.offsetWidth });
  }
  async function openMaterials(btn) {
    if (!store.catalogs) await loadCatalogs();
    const ok = draft.printer ? materialsOf(draft.printer) : catalog("materials").map((m) => m.id);
    const items = catalog("materials").filter((m) => m.active !== false && ok.indexOf(m.id) >= 0).map((m) => popItem(m.name, { active: m.id === draft.material, onClick: () => choose("rpMaterialBtn", { material: m.id }) }));
    openPopover(btn, scroller(items.length ? items : [popTitle(t("Office_None"))]), { focus: true, minWidth: btn.offsetWidth });
  }
  // shortcut: operators known from the loaded orders plus free entry, until a bridge route lists AD operators.
  function openPerformers(btn) {
    const known = new Map();
    store.rows.forEach((r) => { if (r.performer_username) known.set(r.performer_username, r.performer || r.performer_username); });
    if (base.performer) known.set(base.performer, base.performerName || base.performer);
    const items = Array.from(known).sort((a, b) => a[1].localeCompare(b[1], "vi")).map(([user, name]) => popItem(name, { active: user === draft.performer, onClick: () => choose("rpPerformerBtn", { performer: user, performerName: name }) }));
    const input = el("input", "confirm-reason-input");
    input.type = "text";
    input.id = "rpPerformerUser";
    input.autocomplete = "off";
    input.addEventListener("keydown", (e) => {
      const user = input.value.trim();
      if (e.key === "Enter" && user) { e.preventDefault(); choose("rpPerformerBtn", { performer: user, performerName: known.get(user) || user }); }
    });
    const label = el("label", "pop-title pw-block", t("Detail_PerformerUsername"));
    label.htmlFor = input.id;
    const form = el("div", "pw-pop-form");
    form.appendChild(label);
    form.appendChild(input);
    openPopover(btn, items.length ? [scroller(items), popSep(), form] : form, { focus: true, minWidth: btn.offsetWidth });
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

    const received = ord.received_date || null;
    const late = isOverdue({ status: draft.status, due_sort: draft.due }, store.todayIso) ? " pw-danger" : "";
    const dueText = draft.due === null ? t("DeliveryPicker_Unscheduled") : moment(draft.due * 1000);
    const firstDay = received && received > store.todayIso ? received : store.todayIso;
    b.appendChild(row(t("Office_Col_Due"), ro ? fixed(dueText, "num" + late) : pick("rpDueBtn", dueText, (btn) => openMoment(btn, draft.due === null ? null : draft.due * 1000, (ms) => ({ due: ms === null ? null : ms / 1000 }), { from: firstDay, fallback: firstDay, clear: true }), "num" + late)));
    b.appendChild(errorRow("rpDueErr"));
    b.appendChild(row(t("Col_ReceivedDate"), fixed(received && fmtDate(received), "num pw-muted")));
    if (draft.status === "done") {
      const doneText = draft.doneAt ? moment(draft.doneAt) : "";
      b.appendChild(row(t("Col_DoneAt"), !isOffice() || conflict ? fixed(doneText, "num") : pick("rpDoneAtBtn", doneText, (btn) => openMoment(btn, draft.doneAt, (ms) => ({ doneAt: ms }), { from: addDays(store.todayIso, -4), fallback: store.todayIso }), "num")));
      b.appendChild(errorRow("rpDoneErr"));
    }
    b.appendChild(el("div", "rp-section-sep"));
    const printer = draft.printer ? nameOf("printers", draft.printer) : "";
    const material = draft.material ? nameOf("materials", draft.material) : "";
    b.appendChild(row(t("Col_Printer"), ro ? fixed(printer) : pick("rpPrinterBtn", printer, openPrinters)));
    b.appendChild(row(t("Office_Material"), ro ? fixed(material) : pick("rpMaterialBtn", material, openMaterials)));
    if (ro) b.appendChild(row(t("Office_DimsQty"), fixed(dimsText(), "num")));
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
    const known = catalog("post_processes").filter((p) => draft.finishes.indexOf(p.id) >= 0 || (!ro && p.active !== false)).map((p) => p.id);
    known.concat(draft.finishes.filter((id) => known.indexOf(id) < 0)).forEach((id) => {
      const on = draft.finishes.indexOf(id) >= 0;
      if (ro) { chips.appendChild(el("span", "pp-chip active ro", nameOf("post_processes", id))); return; }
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
    b.appendChild(section("Office_HistEvents", events, "Office_HistNoEvents", (ev) => {
      const label = EVENT_LABEL[ev.event_type] ? EVENT_LABEL[ev.event_type]() : ev.event_type;
      const reason = ev.reason_code ? " (" + (ev.reason_code === "custom" ? ev.reason_text || "" : REASON_LABEL[ev.reason_code] ? REASON_LABEL[ev.reason_code]() : ev.reason_code) + ")" : "";
      return (label === "Event_" + ev.event_type ? ev.event_type : label) + reason + " \u00b7 " + (ev.actor_display_name || ev.actor_username || "") + " \u00b7 " + fmtDateTime(ev.created_at);
    }));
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
    FIELDS.filter((f) => differs(f[0], draft, theirs)).forEach(([k, labelKey, show]) => {
      const tr = el("tr");
      const th = el("th", null, t(labelKey));
      th.scope = "row";
      tr.appendChild(th);
      tr.appendChild(el("td", same(draft[k], base[k]) ? "pw-muted" : "pw-strong", show(draft[k], draft) || "\u2014"));
      tr.appendChild(el("td", same(theirs[k], base[k]) ? "pw-muted" : "pw-strong", show(theirs[k], theirs) || "\u2014"));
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
  function problems() {
    const p = { due: "", done: "", size: "", path: "" };
    const received = detail.order.received_date;
    const sizes = [draft.width, draft.height, draft.qty];
    const published = draft.status !== "draft";
    if (draft.due !== null && received && isoFromMs(draft.due * 1000) < received) p.due = t("Office_DueBeforeReceived");
    if (!same(draft.doneAt, base.doneAt) && (draft.doneAt > Date.now() || (received && isoFromMs(draft.doneAt) < received))) p.done = t("Detail_DoneAtOutOfRange");
    const pr = itemOf("printers", draft.printer);
    const narrow = Math.min(Number(draft.width), Number(draft.height));
    // The server keeps the old value for a missing number, so an emptied field must not look saved.
    if (["width", "height", "qty"].some((k, i) => !positive(sizes[i]) && (published || !same(draft[k], base[k])))) p.size = t("Office_SizeInvalid");
    else if (pr && pr.max_width_mm && narrow > pr.max_width_mm) p.size = t("Office_WidthExceeds", narrow, pr.name, pr.max_width_mm);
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
  const PATCH = {
    customer: () => ({ customer_name: draft.customer.trim() }),
    due: () => ({ expected_delivery_at: draft.due }),
    printer: () => ({ printer_id: draft.printer }),
    material: () => ({ material_id: draft.material }),
    width: () => ({ width_mm: Number(draft.width) }),
    height: () => ({ height_mm: Number(draft.height) }),
    qty: () => ({ quantity: Number(draft.qty) }),
    finishes: () => ({ post_process_ids: draft.finishes }),
    performer: () => ({ performer_username: draft.performer, performer_display_name: draft.performerName || draft.performer }),
    note: () => ({ notes: draft.note }),
    path: () => ({ manual_file_rel_path: relPath() })
  };
  // Requests for the changed fields: [method, url, body, draft keys]. A published order changes its printer on its own route.
  function requests(keys) {
    const id = detail.order.id;
    const published = draft.status !== "draft";
    const out = [];
    const patchKeys = keys.filter((k) => PATCH[k] && !(published && k === "printer"));
    if (patchKeys.length) out.push(["PATCH", API.order(id), Object.assign({}, ...patchKeys.map((k) => PATCH[k]())), patchKeys]);
    if (published && keys.indexOf("printer") >= 0) {
      const pr = itemOf("printers", draft.printer) || {};
      const fitsNow = materialsOf(draft.printer).indexOf(base.material) >= 0 && !(pr.max_width_mm && Math.min(Number(base.width), Number(base.height)) > pr.max_width_mm);
      // The server checks printer, material and size after each request, so the printer goes first only if it takes the saved values.
      out[fitsNow ? "unshift" : "push"](["POST", API.orderAction(id, "change-printer"), { printer_id: draft.printer }, ["printer"]]);
    }
    if (keys.indexOf("doneAt") >= 0) out.push(["PATCH", API.orderAction(id, "done-at"), { done_at: draft.doneAt }, ["doneAt"]]);
    return out;
  }
  async function save() {
    const keys = dirtyKeys();
    if (!keys.length || saving || conflict) return false;
    const p = problems();
    const first = p.path || p.due || p.done || p.size;
    if (first) { showToast(first); return false; }
    if (!draft.customer.trim() && (base.customer || draft.status !== "draft")) {
      showToast(t("Office_CustomerRequired"));
      if ($("rpCustInput")) $("rpCustInput").focus();
      return false;
    }
    const id = detail.order.id;
    const code = detail.order.code;
    let reason = {};
    if (draft.status !== "draft" && role() === "coordinator") {
      // done-at takes a written reason only (server EditDoneAtRequest).
      const group = keys.indexOf("doneAt") >= 0 ? "done_at" : keys.indexOf("printer") >= 0 ? "change_printer" : "edit";
      const sess = sessionGen;
      const ok = await requestConfirm({ message: t("Office_SaveConfirm", code), requireReason: true, reasonGroup: group });
      if (!ok || sess !== sessionGen || conflict || !detail || detail.order.id !== id) return false;
      reason = group === "done_at" ? { reason_text: ok.reason_text } : ok;
    }
    const failed = await write(requests(dirtyKeys()), reason);
    if (!failed) showToast(t("Office_Saved", code));
    return !failed;
  }
  // Sends the requests in order, each on the revision the previous one returned. Returns the failed response or null.
  async function write(list, reason) {
    const id = detail.order.id;
    const sess = sessionGen;
    const gen = ++reqGen; // an older GET must not land on top of the write
    const here = () => gen === reqGen && sess === sessionGen && detail && detail.order.id === id;
    let revision = detail.order.revision;
    let failed = null;
    saving = true;
    syncState();
    for (const [method, url, payload, keys] of list) {
      const res = await call(method, url, Object.assign({ expected_revision: revision }, payload, reason));
      if (!res.ok) { failed = res; break; }
      if (!res.data.order) { missedEvent = true; break; }
      revision = res.data.order.revision;
      if (here()) adopt(res.data, keys);
    }
    saving = false;
    const again = missedEvent;
    missedEvent = false;
    if (!here()) return failed;
    render();
    if (failed && failed.status === 401) app.endSession();
    else if (failed && (failed.status === 403 || failed.status === 404)) refresh(); // the reload tells whether it is still ours to see
    else if (again || (failed && failed.status === 409)) await refresh();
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

  function footer() {
    const ord = detail.order;
    const p = allowed(draft.status, role());
    const f = el("div", "rp-footer");
    f.id = "rpFooter";
    const line = el("div", "rp-footer-row");
    const acts = el("div", "rp-footer-actions");
    const mk = (cls, iconName, labelKey, fn) => {
      const b = el("button", "btn adaptive-btn w-footer-act " + cls);
      b.type = "button";
      b.dataset.tip = t(labelKey);
      const bi = el("span", "btn-ico");
      bi.appendChild(ico(iconName, 13, 1.6));
      b.appendChild(bi);
      b.appendChild(el("span", "btn-txt", t(labelKey)));
      b.addEventListener("click", fn);
      acts.appendChild(b);
    };
    const mkIcon = (iconName, labelKey, fn) => {
      const b = el("button", "btn-icon pw-ico-danger pw-ring");
      b.type = "button";
      b.dataset.tip = t(labelKey);
      b.setAttribute("aria-label", t(labelKey));
      b.appendChild(ico(iconName, 13, 1.6));
      b.addEventListener("click", fn);
      acts.appendChild(b);
    };
    const act = (action, labelKey, opts) => async () => {
      const ok = await requestConfirm({ message: t("Office_ConfirmAction", t(labelKey), ord.code), danger: opts.danger, reasonGroup: opts.group, requireReason: Boolean(opts.reason) });
      if (!ok || !detail || detail.order.id !== ord.id) return;
      // Publishing sends the order to the workshop, so unsaved edits go in first.
      if (action === "publish" && dirtyKeys().length && !(await save())) return;
      const now = detail.order;
      const res = action === "delete"
        ? await call("DELETE", API.orderDelete(now.id) + "?expected_revision=" + encodeURIComponent(now.revision))
        : await call("POST", API.orderAction(now.id, action), { expected_revision: now.revision, expected_file_version: now.file_version, reason_code: ok.reason_code, reason_text: ok.reason_text });
      // Complete goes through the batch route: 200 with one result, also for a conflict or a refusal.
      const one = res.ok && Array.isArray(res.data.results) ? res.data.results[0] : null;
      if (!res.ok || (one && one.status !== "completed")) {
        showToast(errorText(one ? { status: 409, data: { error_code: one.error_code } } : res));
        if (one || res.status === 409) refresh();
        return;
      }
      showToast(t("Office_ActionDone", t(labelKey), now.code));
      if (!detail || detail.order.id !== now.id) return;
      if (action === "delete" || action === "soft-delete") gone(); else refresh();
    };
    if (p.publish) mk("btn-primary", "send-16", "Btn_Publish", act("publish", "Btn_Publish", {}));
    if (p.complete) mk("btn-success-ghost sec", "check", "Btn_Complete", act("complete", "Btn_Complete", { group: "complete", reason: p.completeReason }));
    if (p.reopen) mk("sec", "reopen-16", "Btn_Reopen", act("reopen", "Btn_Reopen", { group: "reopen", reason: p.reopenReason }));
    if (p.cancel) mk("btn-danger-ghost sec", "cancel-16", "Btn_CancelOrder", act("cancel", "Btn_CancelOrder", { danger: true, group: "cancel_delete", reason: p.cancelReason }));
    if (p.deleteDraft) mkIcon("trash-16", "Office_DeleteDraft", act("delete", "Office_DeleteDraft", { danger: true }));
    if (p.softDelete) mkIcon("trash-16", "Btn_SoftDelete", act("soft-delete", "Btn_SoftDelete", { danger: true, group: "cancel_delete", reason: p.delReason }));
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
    const p = problems();
    [["rpPathErr", p.path], ["rpDueErr", p.due], ["rpDoneErr", p.done], ["rpSizeErr", p.size]].forEach(([id, msg]) => {
      const n = $(id);
      if (!n) return;
      if (n.textContent !== msg) n.textContent = msg;
      n.classList.toggle("hidden", !msg);
    });
  }

  function renderDetail() {
    const ro = !canEdit(detail) || Boolean(conflict);
    clear(head);
    head.appendChild(el("span", "rp-code num", detail.order.code));
    head.appendChild(el("span", "cell-ver num", draft.version > 0 ? "v" + draft.version : "\u2014"));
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
  store.on("rows", () => { if (ids.length > 1) render(); });
  ["units", "today"].forEach((evt) => store.on(evt, () => { if (ids.length) render(); }));
  render();

  return {
    showFor,
    dirty: () => dirtyKeys().length > 0,
    currentIds: () => ids.slice(),
    // Event touched these IDs (null = reconnect); refresh or drop the open detail.
    touched(changed, deleted) {
      if (ids.length !== 1) return;
      if (changed && changed.map(String).indexOf(String(ids[0])) < 0) return;
      if (deleted) gone(t("Office_OrderRemoved")); else refresh();
    },
    resetSession() { sessionGen++; gone(); }
  };
}
