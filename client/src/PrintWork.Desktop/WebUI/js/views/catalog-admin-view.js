// Catalog & System Admin view (Lat 3a, spec items 14-15):
// - Printers & Materials + Post-Processes split view (manager & coordinator), column filters, compatibility popover, batch bar, 409 compare
// - System Sessions (manager only): active sessions by zone, single/batch/all revoke
// - AD Role Mapping (manager only, office_lan): >=1 manager guard, broad SID guard, zone-aware confirm, 409 conflict compare & drift handling
import { $, t, el, ico, clear, call, errorText, store, fmtDateTime, loadCatalogs, zoneLabel } from "../core/store.js";
import { createSimpleTable } from "../core/simple-table.js";
import { openPopover, closePopover, popoverOpen, popItem, showToast, requestConfirm } from "../core/confirm-modal.js";
import { setNotice } from "../core/notice-bar.js";
import { bindSplitter, bindPaneDrag, syncSplit, sideBySide, restoreChip } from "../core/pane-splitter.js";
import { saveLayout as saveLayoutPart } from "../core/ui-layout.js";
import { norm } from "./orders-menus.js";
import { glyph } from "../core/popover-menu.js";

const EP = {
  catalogCreate: (kind) => "/local/api/catalogs/" + kind,
  catalogItem: (kind, id) => "/local/api/catalogs/" + kind + "/" + encodeURIComponent(id),
  catalogDelete: (kind, id, tok, act) => "/local/api/catalogs/" + kind + "/" + encodeURIComponent(id) +
    "?expected_token=" + encodeURIComponent(tok) + "&expected_action=" + encodeURIComponent(act),
  printerMaterials: (id) => "/local/api/catalogs/printers/" + encodeURIComponent(id) + "/materials",
  sessions: "/local/api/admin/sessions",
  revokeSession: (id) => "/local/api/admin/sessions/" + encodeURIComponent(id) + "/revoke",
  batchRevoke: "/local/api/admin/sessions/batch-revoke",
  revokeAll: "/local/api/admin/sessions/revoke-all",
  roleMapping: "/local/api/admin/role-mapping"
};

const ROLE_KEYS = { manager: "Role_manager", coordinator: "Role_coordinator", operator: "Role_operator" };
const SID_RE = /^S-1-\d+(?:-\d+)+$/i;
const BROAD_EXACT = new Set(["S-1-1-0", "S-1-5-11", "S-1-5-32-545"]);
const BROAD_DOMAIN_RE = /^S-1-5-21-\d+-\d+-\d+-(513|514)$/i;
const CTRL_RE = /[\p{Cc}\p{Cf}]/u;

export function isBroadSid(sid) {
  const s = String(sid || "").trim().toUpperCase();
  return BROAD_EXACT.has(s) || BROAD_DOMAIN_RE.test(s);
}

export function isValidDisplayName(raw) {
  if (raw === null || raw === undefined || raw === "") return true;
  const s = String(raw);
  return Array.from(s).length <= 128 && !CTRL_RE.test(s);
}

// True when any SID, kind or role differs between saved and draft (label-only changes return false).
export function permissionsChanged(saved, draft) {
  const sig = (list) => (list || [])
    .map((e) => String(e.sid || "").trim().toUpperCase() + "|" + e.kind + "|" + e.role)
    .sort()
    .join("\n");
  return sig(saved) !== sig(draft);
}

const roleText = (r) => t(ROLE_KEYS[r] || r);
const kindText = (k) => t(k === "group" ? "Admin_AdKindGroup" : "Admin_AdKindUser");
const fmtExpiry = (ms) => fmtDateTime(ms).replace(/\/\d{4}/, ""); // a session ends within the day
const isHardDelete = (a) => a === "hard_deleted";
const SAVE_AGE_MS = 15 * 60 * 1000; // ROLE_MAPPING_PUT_MAX_SESSION_AGE_MS of the server
const delActionText = (a) => t(isHardDelete(a) ? "Admin_DeleteActionHard" : "Admin_DeleteActionArchive");

function ensureDom() {
  const view = $("view-catalog");
  if (!view) return;
  if (!$("catRestorePanes")) {
    const chips = el("div", "toolbar-group");
    chips.id = "catRestorePanes";
    $("tb-catalog").appendChild(chips);
  }
  if (!$("catConflictPanel")) {
    const cf = el("div", "pw-admin-conflict hidden");
    cf.id = "catConflictPanel";
    cf.setAttribute("role", "alert");
    view.insertBefore(cf, view.firstChild);
  }
  if (!$("catZoneBar")) {
    const zb = el("div", "pw-zone-bar hidden");
    zb.id = "catZoneBar";
    view.appendChild(zb);
  }
  if (!$("catSplitView")) {
    const split = el("div", "cat-split-wrap");
    split.id = "catSplitView";

    const prPane = el("div", "cat-split-pane pw-clip-host");
    prPane.id = "catPrintersPane";
    const prHead = el("div", "pw-panel-head cat-pane-bar");
    prHead.id = "catPrintersHead";
    prHead.appendChild(el("span", "cat-pane-title", t("Admin_PrintersMaterialsTitle")));
    prPane.appendChild(prHead);
    const prWrap = el("div", "table-wrap");
    prWrap.id = "prTableWrap";
    prWrap.tabIndex = 0;
    const prTbl = el("table", "pw-table");
    prTbl.id = "prTable";
    const prTh = el("thead");
    prTh.id = "prThead";
    const prTb = el("tbody");
    prTb.id = "prTbody";
    prTbl.appendChild(prTh);
    prTbl.appendChild(prTb);
    prWrap.appendChild(prTbl);
    prPane.appendChild(prWrap);
    const prBar = el("div", "batch-bar hidden");
    prBar.id = "prBatchBar";
    const prGrp = el("div", "toolbar-group orders-batch-group");
    const prCnt = el("span", "orders-batch-count num");
    prCnt.id = "prBatchCount";
    const prDel = el("button", "btn btn-danger-ghost", t("Admin_DeleteOrArchive"));
    prDel.type = "button";
    prDel.id = "prBatchDelBtn";
    const prRes = el("button", "btn hidden", t("Admin_Restore"));
    prRes.type = "button";
    prRes.id = "prBatchRestoreBtn";
    const prClr = el("button", "btn-icon");
    prClr.type = "button";
    prClr.id = "prBatchClearBtn";
    prClr.dataset.tip = t("Batch_ClearAll");
    prClr.setAttribute("aria-label", t("Batch_ClearAll"));
    prClr.appendChild(ico("x", 14, 2));
    prGrp.appendChild(prCnt);
    prGrp.appendChild(prDel);
    prGrp.appendChild(prRes);
    prGrp.appendChild(prClr);
    prBar.appendChild(prGrp);
    prPane.appendChild(prBar);

    const spl = el("div", "pw-splitter");
    spl.id = "catRowSplitter";
    spl.tabIndex = 0;
    spl.setAttribute("role", "separator");

    const ppPane = el("div", "cat-split-pane pw-clip-host");
    ppPane.id = "catFinishesPane";
    const ppHead = el("div", "pw-panel-head cat-pane-bar");
    ppHead.id = "catFinishesHead";
    ppHead.appendChild(el("span", "cat-pane-title", t("Admin_PostProcessesShort")));
    ppPane.appendChild(ppHead);
    const ppWrap = el("div", "table-wrap");
    ppWrap.id = "ppTableWrap";
    ppWrap.tabIndex = 0;
    const ppTbl = el("table", "pw-table");
    ppTbl.id = "ppTable";
    const ppTh = el("thead");
    ppTh.id = "ppThead";
    const ppTb = el("tbody");
    ppTb.id = "ppTbody";
    ppTbl.appendChild(ppTh);
    ppTbl.appendChild(ppTb);
    ppWrap.appendChild(ppTbl);
    ppPane.appendChild(ppWrap);
    const ppBar = el("div", "batch-bar hidden");
    ppBar.id = "ppBatchBar";
    const ppGrp = el("div", "toolbar-group orders-batch-group");
    const ppCnt = el("span", "orders-batch-count num");
    ppCnt.id = "ppBatchCount";
    const ppDel = el("button", "btn btn-danger-ghost", t("Admin_DeleteOrArchive"));
    ppDel.type = "button";
    ppDel.id = "ppBatchDelBtn";
    const ppRes = el("button", "btn hidden", t("Admin_Restore"));
    ppRes.type = "button";
    ppRes.id = "ppBatchRestoreBtn";
    const ppClr = el("button", "btn-icon");
    ppClr.type = "button";
    ppClr.id = "ppBatchClearBtn";
    ppClr.dataset.tip = t("Batch_ClearAll");
    ppClr.setAttribute("aria-label", t("Batch_ClearAll"));
    ppClr.appendChild(ico("x", 14, 2));
    ppGrp.appendChild(ppCnt);
    ppGrp.appendChild(ppDel);
    ppGrp.appendChild(ppRes);
    ppGrp.appendChild(ppClr);
    ppBar.appendChild(ppGrp);
    ppPane.appendChild(ppBar);

    split.appendChild(prPane);
    split.appendChild(spl);
    split.appendChild(ppPane);
    view.appendChild(split);
  }
  if (!$("catTableWrap")) {
    const wrap = el("div", "table-wrap hidden");
    wrap.id = "catTableWrap";
    wrap.tabIndex = 0;
    const tbl = el("table", "pw-table");
    tbl.id = "catTable";
    const th = el("thead");
    th.id = "catThead";
    const tb = el("tbody");
    tb.id = "catTbody";
    tbl.appendChild(th);
    tbl.appendChild(tb);
    wrap.appendChild(tbl);
    view.appendChild(wrap);
  }
  if (!$("catBatchBar")) {
    const bar = el("div", "batch-bar hidden");
    bar.id = "catBatchBar";
    const grp = el("div", "toolbar-group orders-batch-group");
    const cnt = el("span", "orders-batch-count num");
    cnt.id = "catBatchCount";
    const del = el("button", "btn btn-danger-ghost", t("Admin_DeleteOrArchive"));
    del.type = "button";
    del.id = "catBatchDelBtn";
    const clr = el("button", "btn-icon");
    clr.type = "button";
    clr.id = "catBatchClearBtn";
    clr.dataset.tip = t("Batch_ClearAll");
    clr.setAttribute("aria-label", t("Batch_ClearAll"));
    clr.appendChild(ico("x", 14, 2));
    grp.appendChild(cnt);
    grp.appendChild(del);
    grp.appendChild(clr);
    bar.appendChild(grp);
    view.appendChild(bar);
  }
  if (!$("adMappingSaveBar")) {
    const sb = el("div", "ad-save-bar hidden");
    sb.id = "adMappingSaveBar";
    view.appendChild(sb);
  }
}

export function initCatalogAdmin(app) {
  ensureDom();
  if (!$("view-catalog")) return { render: () => {}, setSubTab: () => {}, reload: () => {}, applyLayout: () => {} };

  const isManager = () => Boolean(store.user && store.user.role === "manager");
  const isOffice = () => Boolean(store.user && (store.user.role === "manager" || store.user.role === "coordinator"));

  let subTab = "catalogs"; // "catalogs" | "sessions" | "ad_mapping"
  let permLost = false;
  const split = { splitDir: "top", ratio: 0.58, hidden: "none" }; // hidden: none | first (printers) | second (finishes)

  const prSel = new Set();
  const ppSel = new Set();

  // Sessions & AD Mapping state
  let sessions = [];
  let currentSessionId = null;
  let activeByZone = { office_lan: 0, workshop_lan: 0, external_internet: 0 };
  let sessionsLoaded = false;
  let sesGen = 0;
  let signedInAt = 0; // of this session, as the last read of the list said

  let adRevision = "";
  let adSaved = [];
  let adDraft = [];
  let adDirty = false;
  let adNewer = null; // a mapping read since, taken at the next redraw without unsaved edits
  let adLoaded = false;
  let adChangedOnly = false; // the server signs out only the people a save changes; one without the field signs out everyone
  let adZoneBlocked = false;
  let adDriftBlocked = false;
  let adGen = 0;
  let adNewKind = "group";
  let adNewRole = "coordinator";
  let nextRowKey = 1;

  const catSel = new Set();

  // Active 409 conflict comparison state: { title, rows: [[field, serverVal, mineVal]], onReapply, onDiscard }
  let conflictState = null;

  const canEditCatalog = () => isOffice() && !permLost;
  const printers = () => (store.catalogs && store.catalogs.printers) || [];
  const materials = () => (store.catalogs && store.catalogs.materials) || [];
  const postProcesses = () => (store.catalogs && store.catalogs.post_processes) || [];
  const matrixEntries = () => (store.catalogs && store.catalogs.printer_materials) || [];

  function matrixOf(printerId) {
    return matrixEntries().find((x) => x.printer_id === printerId) || { printer_id: printerId, material_ids: [], read_token: "" };
  }
  function materialsForPrinter(printerId) {
    const ids = new Set(matrixOf(printerId).material_ids || []);
    return materials().filter((m) => ids.has(m.id));
  }

  function handlePermError(res) {
    if (res.status !== 403) return false;
    if (res.data && res.data.error_code === "network_zone_forbidden") { // only the AD routes ask for the office network
      adZoneBlocked = true;
      if (subTab === "ad_mapping") {
        setNotice("admin-zone", { tab: "catalog", danger: true, text: t("Admin_AdOfficeLanRequired") });
        render();
      }
      return true;
    }
    permLost = true;
    prSel.clear();
    ppSel.clear();
    catSel.clear();
    conflictState = null;
    closePopover();
    setNotice("admin-perm", { tab: "catalog", danger: true, text: t("Admin_CatalogPermLost"), actions: [[t("Office_Reload"), reload]] });
    render();
    return true;
  }
  function permBack() {
    permLost = false;
    setNotice("admin-perm", null);
  }
  async function readCatalogs() {
    const res = await loadCatalogs();
    if (res.ok) permBack();
    render();
  }

  // ---------- 409 Conflict Comparison Panel ----------
  function showConflict(cfg) {
    conflictState = cfg;
    renderConflict();
  }
  function clearConflict() {
    conflictState = null;
    renderConflict();
  }
  function renderConflict() {
    const panel = $("catConflictPanel");
    if (!panel) return;
    clear(panel);
    panel.classList.toggle("hidden", !conflictState);
    if (!conflictState) return;
    panel.appendChild(el("div", "pw-conflict-title", conflictState.title));
    const tbl = el("table", "pw-conflict-table");
    const th = el("thead");
    const hr = el("tr");
    hr.appendChild(el("th", null, t("Office_ConflictField")));
    hr.appendChild(el("th", null, t("Admin_ConflictServerVal")));
    hr.appendChild(el("th", null, t("Office_ConflictMine")));
    th.appendChild(hr);
    tbl.appendChild(th);
    const tb = el("tbody");
    (conflictState.rows || []).forEach(([field, srv, mine]) => {
      const tr = el("tr");
      tr.appendChild(el("td", "pw-strong", field));
      tr.appendChild(el("td", null, srv));
      tr.appendChild(el("td", null, mine));
      tb.appendChild(tr);
    });
    tbl.appendChild(tb);
    panel.appendChild(tbl);
    const acts = el("div", "pw-admin-conflict-acts");
    const discard = el("button", "btn", t("Office_UseServer"));
    discard.type = "button";
    discard.id = "catConflictDiscardBtn";
    discard.addEventListener("click", () => {
      const cb = conflictState && conflictState.onDiscard;
      clearConflict();
      if (cb) cb();
    });
    const reapply = el("button", "btn btn-primary", t("Admin_ConflictReapply"));
    reapply.type = "button";
    reapply.id = "catConflictReapplyBtn";
    reapply.addEventListener("click", () => {
      const cb = conflictState && conflictState.onReapply;
      clearConflict();
      if (cb) cb();
    });
    acts.appendChild(discard);
    acts.appendChild(reapply);
    panel.appendChild(acts);
  }

  // ---------- Tables ----------
  const byId = (x) => x.id;
  const prTable = createSimpleTable({
    app, tableId: "catalog-printers", wrap: $("prTableWrap"), table: $("prTable"), redraw: () => renderPrintersPane(),
    select: { set: prSel, id: byId, changed: () => syncBatch("pr", printers(), prSel), main: true }
  });
  const ppTable = createSimpleTable({
    app, tableId: "catalog-finishes", wrap: $("ppTableWrap"), table: $("ppTable"), redraw: () => renderFinishesPane(),
    select: { set: ppSel, id: byId, changed: () => syncBatch("pp", postProcesses(), ppSel) }
  });
  const catTable = createSimpleTable({
    app, tableId: () => (subTab === "sessions" ? "sessions" : "ad-mapping"), wrap: $("catTableWrap"), table: $("catTable"),
    redraw: () => (subTab === "sessions" ? renderSessions() : renderAdMapping()),
    select: { set: catSel, id: (x) => x._k || x.id, changed: () => syncCatBatch(), main: true }
  });
  const stateText = (x) => t(x.active !== false ? "Admin_StateOn" : "Admin_StateOff");
  function mutedCell(text) {
    const td = el("td");
    td.appendChild(el("span", "cell-muted", text));
    return td;
  }

  function syncBatch(pane, all, sel) {
    const picked = all.filter((x) => sel.has(x.id));
    $(pane + "BatchBar").classList.toggle("hidden", !canEditCatalog() || !picked.length);
    $(pane + "BatchCount").textContent = picked.length ? t("Batch_SelectedCountFormat", picked.length) : "";
    $(pane + "BatchRestoreBtn").classList.toggle("hidden", !picked.some((x) => x.active === false));
  }
  // A redraw (another user's save, a reconnect) must not take what stands half typed in the new-record row.
  function keepTyped(ids, draw) {
    const was = ids.map($).filter(Boolean).map((n) => ({ id: n.id, item: n.dataset.item, value: n.value, focus: n === document.activeElement, from: n.selectionStart, to: n.selectionEnd }));
    draw();
    was.forEach((w) => {
      const n = $(w.id);
      if (!n || n.dataset.item !== w.item) return;
      n.value = w.value;
      if (!w.focus) return;
      n.focus({ preventScroll: true });
      if (w.from !== null) n.setSelectionRange(w.from, w.to); // null: a number field has no caret to read
    });
  }

  // Taking a focused input off the page makes it lose focus, which would save a half-typed value. So a table waits with its
  // redraw while one of its rows is typed in, or the mouse is down (a redraw between press and release loses the click).
  const late = new Map(); // tbody id -> its redraw
  let held = false;
  let drawing = false;
  const typingIn = (id) => Boolean(document.activeElement && document.activeElement.closest("#" + id + " tr:not(.new-record-row) .inline-cell-input"));
  function redraw(id, ids, editable, draw) {
    if (editable() && (held || typingIn(id))) { late.set(id, () => redraw(id, ids, editable, draw)); return; }
    late.delete(id);
    drawing = true;
    try { keepTyped(ids, draw); } finally { drawing = false; }
  }
  const drawLate = () => setTimeout(() => Array.from(late.values()).forEach((again) => again())); // after the click of the same release
  document.addEventListener("pointerdown", () => { held = true; }, true);
  ["pointerup", "pointercancel"].forEach((n) => document.addEventListener(n, () => { held = false; drawLate(); }, true));
  $("view-catalog").addEventListener("focusout", drawLate);

  // Runs with a cell's new text on Enter or on leaving the cell. Not on change: Chrome fires that also when the window loses
  // focus in the middle of typing. defaultValue holds the text last handled, so the same one is not taken twice.
  function onCommit(inp, run) {
    inp.defaultValue = inp.value;
    const take = () => {
      if (drawing || inp.value === inp.defaultValue) return;
      inp.defaultValue = inp.value;
      run(inp.value);
    };
    inp.addEventListener("keydown", (e) => {
      if (e.key === "Enter") take();
      else if (e.key === "Escape") { e.preventDefault(); e.stopPropagation(); inp.value = inp.defaultValue; }
    });
    inp.addEventListener("focusout", () => { if (document.hasFocus()) take(); });
  }
  const putBack = (inp, value) => { inp.value = inp.defaultValue = String(value); };
  // The reason under a cell whose text was refused, until something is typed there.
  function refuse(inp, text) {
    if (inp.hasAttribute("aria-invalid")) return;
    const err = el("div", "cell-err", text);
    err.id = "err-" + (inp.id || inp.dataset.prEdit);
    err.setAttribute("role", "alert");
    inp.setAttribute("aria-invalid", "true");
    inp.setAttribute("aria-describedby", err.id);
    inp.after(err);
    inp.addEventListener("input", () => {
      err.remove();
      inp.removeAttribute("aria-invalid");
      inp.removeAttribute("aria-describedby");
    }, { once: true });
  }

  // An inline cell of an existing row. find(id): the row as the store has it now, since the drawn one may be older;
  // read(text): the value, or null for one that is not allowed, with why() as the reason shown; save(row, patch) resolves to true once written.
  let saves = Promise.resolve(); // one after the other: the next save of a row needs the token the previous one leaves
  let saving = 0;
  function inlineCell(inp, row, key, find, read, save, why) {
    let seen = row;
    const commit = async (text) => {
      const now = find(row.id);
      // Another user changed this very value under the caret: the token it was read with brings the comparison.
      const from = now && now[key] === seen[key] ? now : seen;
      const v = read(text);
      const same = v === null || v === from[key];
      if (!same && await save(from, { [key]: v })) { seen = Object.assign({}, from, { [key]: v }); return; }
      if (inp.value !== text) return; // the user types on
      if (!same) seen = find(row.id) || from; // refused: the cell shows what is stored
      putBack(inp, seen[key]);
      if (v === null && why) refuse(inp, why());
    };
    onCommit(inp, (text) => {
      saving++;
      saves = saves.then(() => commit(text)).catch(() => {}).then(() => { saving--; }); // a failed one must not stop the rest
    });
  }
  const nameOf = (text) => text.trim() || null;

  // The second press of a double click carries the token the first one has just used up: the server would call it a conflict.
  const running = new Set();
  async function once(key, write) {
    if (running.has(key)) return;
    running.add(key);
    try { await write(); } finally { running.delete(key); }
  }
  // Of a new printer and of an edited one. The server takes up to 100000 (domain.rs, MAX_WIDTH_MM).
  const widthOf = (text) => { const n = Number(text); return Number.isInteger(n) && n >= 100 && n <= 100000 ? n : null; };
  const widthWhy = () => t("Admin_PrinterWidthInvalid");

  // ---------- Printer-Material Compatibility Popover ----------
  let asking = null; // while the ticks a closed popover left unsaved are asked about: resolves to true when they are dropped
  // kept: {base, token, draft, showInactive} of the popover a confirm dialog closed.
  function openCompatPopover(anchor, printer, kept) {
    if (!printer) return;
    const editable = canEditCatalog();
    const start = matrixOf(printer.id);
    // The token stays with the draft made from it, so a save over another user's change gets the 409 and its comparison.
    let base = kept ? kept.base : new Set(start.material_ids);
    let token = kept ? kept.token : start.read_token;
    const draftIds = kept ? kept.draft : new Set(base);
    let searchQ = "";
    let showInactive = Boolean(kept && kept.showInactive);
    let settled = false; // the ticks are being saved, or the popover comes back by itself: closing it asks nothing
    const dirty = () => draftIds.size !== base.size || Array.from(draftIds).some((id) => !base.has(id));
    let editingMatId = null;

    const wrap = el("div", "pw-compat-pop");

    // After the event under way: the press that closed a dialog would close the popover again.
    const reopen = () => setTimeout(() => {
      const at = document.querySelector('[data-pr-compat="' + printer.id + '"]');
      if (at) openCompatPopover(at, printer, { base, token, draft: draftIds, showInactive });
    });
    function askDrop() {
      if (settled || !dirty() || !canEditCatalog()) return;
      // Closed by a mouse press: the question waits for its click, so that a click on another view still counts.
      const released = held ? new Promise((r) => ["pointerup", "pointercancel"].forEach((n) => document.addEventListener(n, () => setTimeout(r), { once: true, capture: true }))) : Promise.resolve();
      asking = released.then(() => requestConfirm({ message: t("Admin_UnsavedCompatConfirm"), danger: true })).then((yes) => {
        asking = null;
        if (!yes) reopen();
        return Boolean(yes);
      });
    }

    // After this popover's own write: the ticks not saved yet move onto the materials the server has now.
    function rebase() {
      const now = matrixOf(printer.id);
      const next = new Set(now.material_ids);
      base.forEach((id) => { if (!draftIds.has(id)) next.delete(id); });
      draftIds.forEach((id) => { if (!base.has(id) && materials().some((m) => m.id === id)) next.add(id); });
      base = new Set(now.material_ids);
      token = now.read_token;
      draftIds.clear();
      next.forEach((id) => draftIds.add(id));
    }

    async function saveMatrix(forcedIds) {
      const matIds = Array.from(forcedIds || draftIds).sort((a, b) => a - b);
      settled = true;
      const res = await call("PUT", EP.printerMaterials(printer.id), { material_ids: matIds, expected_token: token });
      if (handlePermError(res)) return;
      if (res.status === 409) {
        await loadCatalogs();
        const latest = matrixOf(printer.id);
        token = latest.read_token;
        const latestNames = materials().filter((m) => (latest.material_ids || []).indexOf(m.id) >= 0).map((m) => m.name).join(", ") || "\u2014";
        const mineNames = materials().filter((m) => matIds.indexOf(m.id) >= 0).map((m) => m.name).join(", ") || "\u2014";
        closePopover();
        renderPrintersPane();
        showConflict({
          title: t("Admin_CatalogConflict"),
          rows: [[printer.name + " \u00b7 " + t("Admin_CompatibleMaterials"), latestNames, mineNames]],
          onReapply: () => saveMatrix(matIds),
          onDiscard: () => renderPrintersPane()
        });
        return;
      }
      if (!res.ok) {
        showToast(errorText(res));
        settled = false;
        if (!wrap.isConnected) reopen(); // closed meanwhile
        return;
      }
      await loadCatalogs();
      closePopover();
      renderPrintersPane();
      showToast(t("Admin_MatrixSaved", printer.name));
    }

    async function renameMaterial(mat, newName) {
      const res = await call("PATCH", EP.catalogItem("materials", mat.id), { expected_token: mat.read_token, name: newName });
      if (handlePermError(res)) return;
      if (res.status === 409) {
        await loadCatalogs();
        const fresh = materials().find((x) => x.id === mat.id);
        closePopover();
        renderPrintersPane();
        showConflict({
          title: t("Admin_CatalogConflict"),
          rows: [[t("Admin_EditMaterialName"), fresh ? fresh.name : "\u2014", newName]],
          onReapply: () => { if (fresh) renameMaterial(fresh, newName); },
          onDiscard: () => renderPrintersPane()
        });
        return;
      }
      if (!res.ok) { showToast(errorText(res)); return; }
      await loadCatalogs();
      rebase();
      showToast(t("Admin_MaterialUpdated", newName));
      if (editingMatId === mat.id) editingMatId = null;
      draw();
      renderPrintersPane();
    }

    // The server keeps the material, so nothing is asked: the same button brings it back.
    async function toggleMaterialActive(mat) {
      const on = !mat.active;
      const state = (active) => t(active ? "Admin_StateOn" : "Admin_StateOff");
      const res = await call("PATCH", EP.catalogItem("materials", mat.id), { expected_token: mat.read_token, active: on });
      if (handlePermError(res)) return;
      if (res.status === 409) {
        await loadCatalogs();
        const fresh = materials().find((x) => x.id === mat.id);
        closePopover();
        showConflict({
          title: t("Admin_CatalogConflict"),
          rows: [[mat.name, fresh ? state(fresh.active) : "\u2014", state(on)]],
          onReapply: () => { if (fresh && fresh.active !== on) toggleMaterialActive(fresh); },
          onDiscard: () => renderPrintersPane()
        });
        return;
      }
      if (!res.ok) { showToast(errorText(res)); return; }
      showToast(t(on ? "Admin_MaterialRestored" : "Admin_MaterialRetired", mat.name));
      await loadCatalogs();
      rebase();
      draw();
      renderPrintersPane();
    }

    const draw = () => keepTyped(["pcNewMatName", "pcRenameInp"], drawPop);
    function drawPop() {
      clear(wrap);
      const head = el("div", "pw-compat-head");
      head.appendChild(el("span", "pw-compat-title", t("Admin_CompatibleMaterials")));
      head.appendChild(el("span", "pw-compat-printer mono", printer.name));
      wrap.appendChild(head);

      const search = el("input", "cf-input");
      search.id = "pcSearch";
      search.type = "text";
      search.value = searchQ;
      search.placeholder = t("Admin_MaterialSearch");
      search.setAttribute("aria-label", t("Admin_MaterialSearch"));
      search.addEventListener("input", () => {
        searchQ = search.value;
        const pos = search.selectionStart;
        draw();
        const s = $("pcSearch");
        if (s) { s.focus(); if (pos !== null) s.setSelectionRange(pos, pos); }
      });
      wrap.appendChild(search);

      const incLbl = el("label", "cf-val-row pw-compat-inactive");
      const incChk = el("input");
      incChk.type = "checkbox";
      incChk.id = "pcShowInactive";
      incChk.checked = showInactive;
      incChk.addEventListener("change", () => { showInactive = incChk.checked; draw(); });
      incLbl.appendChild(incChk);
      incLbl.appendChild(el("span", null, t("Admin_ShowRetired")));
      wrap.appendChild(incLbl);

      const qn = norm(searchQ);
      const listItems = materials().filter((m) => (showInactive || m.active !== false) && (!qn || norm(m.name).includes(qn)));
      const list = el("div", "pw-compat-list");
      list.id = "pcList";
      if (!listItems.length) {
        list.appendChild(el("div", "pw-ac-hint", t("Admin_EmptyMaterials")));
      } else {
        listItems.forEach((m) => {
          if (editingMatId === m.id && editable) {
            const r = el("div", "pw-compat-row");
            const inp = el("input", "cf-input pw-compat-rename-inp");
            inp.id = "pcRenameInp";
            inp.dataset.item = String(m.id);
            inp.type = "text";
            inp.value = m.name;
            inp.setAttribute("aria-label", t("Admin_EditMaterialName"));
            const sv = el("button", "btn btn-primary pw-btn-24", t("Btn_SaveShort"));
            sv.type = "button";
            sv.id = "pcRenameSave";
            const commit = () => {
              const nm = inp.value.trim();
              if (nm && nm !== m.name) once("material " + m.id, () => renameMaterial(m, nm));
              else { editingMatId = null; draw(); }
            };
            sv.addEventListener("click", (e) => { e.stopPropagation(); commit(); });
            inp.addEventListener("keydown", (e) => {
              if (e.key === "Enter") { e.preventDefault(); commit(); }
              else if (e.key === "Escape") { e.stopPropagation(); editingMatId = null; draw(); }
            });
            r.appendChild(inp);
            r.appendChild(sv);
            list.appendChild(r);
            return;
          }
          const r = el("div", "pw-compat-row");
          const lbl = el("label", "pw-compat-label");
          const cb = el("input");
          cb.type = "checkbox";
          cb.dataset.pcChk = String(m.id);
          cb.checked = draftIds.has(m.id);
          cb.disabled = !editable;
          cb.addEventListener("change", () => {
            if (cb.checked) draftIds.add(m.id); else draftIds.delete(m.id);
            if ($("pcSaveBtn")) $("pcSaveBtn").disabled = !dirty();
          });
          lbl.appendChild(cb);
          const name = el("span", "pw-compat-name", m.name);
          if (m.active === false) name.appendChild(el("span", "pw-ink-secondary pw-badge-gap", t("Admin_RetiredSuffix")));
          lbl.appendChild(name);
          r.appendChild(lbl);
          if (editable) {
            const acts = el("span", "pw-compat-acts");
            const eb = el("button", "btn-icon pw-compat-btn-xs");
            eb.type = "button";
            eb.dataset.pcEdit = String(m.id);
            eb.setAttribute("aria-label", t("Admin_Rename") + " " + m.name);
            eb.appendChild(glyph("pencil", 12));
            eb.addEventListener("click", (e) => {
              e.stopPropagation();
              editingMatId = m.id;
              draw();
              if ($("pcRenameInp")) { $("pcRenameInp").focus(); $("pcRenameInp").select(); }
            });
            const tb = el("button", "btn-icon pw-compat-btn-xs");
            tb.type = "button";
            tb.dataset.pcToggle = String(m.id);
            tb.setAttribute("aria-label", t(m.active !== false ? "Admin_StateOff" : "Admin_Restore") + " " + m.name);
            tb.appendChild(ico(m.active !== false ? "circle-minus" : "rotate-ccw", 12));
            tb.addEventListener("click", (e) => {
              e.stopPropagation();
              if (e.detail < 2) once("material " + m.id, () => toggleMaterialActive(m)); // a retired material leaves the list: the second half of a double click lands on the next one
            });
            acts.appendChild(eb);
            acts.appendChild(tb);
            r.appendChild(acts);
          }
          list.appendChild(r);
        });
      }
      wrap.appendChild(list);

      if (editable) {
        const addRow = el("div", "pw-compat-add");
        const addInp = el("input", "cf-input pw-grow");
        addInp.id = "pcNewMatName";
        addInp.type = "text";
        addInp.placeholder = t("Admin_NewMaterial");
        addInp.setAttribute("aria-label", t("Admin_NewMaterial"));
        const addBtn = el("button", "btn pw-compat-add-btn", t("Admin_AddMaterial"));
        addBtn.type = "button";
        addBtn.id = "pcAddMatBtn";
        const doAdd = async () => {
          const nm = addInp.value.trim();
          if (!nm) return;
          const res = await call("POST", EP.catalogCreate("materials"), { name: nm, sort_order: materials().length + 1 });
          if (handlePermError(res)) return;
          if (!res.ok) { showToast(errorText(res)); return; }
          await loadCatalogs();
          rebase();
          if (res.data && res.data.id) draftIds.add(res.data.id);
          addInp.value = "";
          showToast(t("Admin_MaterialAdded", nm));
          draw();
        };
        addBtn.addEventListener("click", (e) => { e.stopPropagation(); once("new material", doAdd); });
        addInp.addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); once("new material", doAdd); } });
        addRow.appendChild(addInp);
        addRow.appendChild(addBtn);
        wrap.appendChild(addRow);
      }

      const foot = el("div", "pw-compat-foot");
      const closeBtn = el("button", "btn pw-btn-26", t("Btn_Close"));
      closeBtn.type = "button";
      closeBtn.id = "pcCancelBtn";
      closeBtn.addEventListener("click", closePopover);
      foot.appendChild(closeBtn);
      if (editable) {
        const saveBtn = el("button", "btn btn-primary pw-btn-26", t("Btn_SaveShort"));
        saveBtn.type = "button";
        saveBtn.id = "pcSaveBtn";
        saveBtn.disabled = !dirty();
        saveBtn.addEventListener("click", () => once("matrix", () => saveMatrix()));
        foot.appendChild(saveBtn);
      }
      wrap.appendChild(foot);
    }

    draw();
    openPopover(anchor, wrap, { minWidth: 368, focus: true, onClose: askDrop });
  }

  // ---------- Catalog Mutations with 409 Conflict Comparison ----------
  async function patchPrinter(printer, patch) {
    const res = await call("PATCH", EP.catalogItem("printers", printer.id), Object.assign({ expected_token: printer.read_token }, patch));
    if (handlePermError(res)) return;
    if (res.status === 409) {
      await loadCatalogs();
      const fresh = printers().find((x) => x.id === printer.id);
      renderPrintersPane();
      const diffRows = [];
      if (patch.name !== undefined) diffRows.push([t("Admin_PrinterName"), fresh ? fresh.name : "\u2014", patch.name]);
      if (patch.max_width_mm !== undefined) diffRows.push([t("Admin_PrinterMaxWidth"), fresh ? String(fresh.max_width_mm) : "\u2014", String(patch.max_width_mm)]);
      if (patch.active !== undefined) diffRows.push([t("Admin_StatusCol"), fresh && fresh.active ? t("Admin_StateOn") : t("Admin_StateOff"), patch.active ? t("Admin_StateOn") : t("Admin_StateOff")]);
      showConflict({
        title: t("Admin_CatalogConflict"),
        rows: diffRows,
        onReapply: () => { if (fresh) patchPrinter(fresh, patch); },
        onDiscard: () => renderPrintersPane()
      });
      return;
    }
    if (!res.ok) { showToast(errorText(res)); renderPrintersPane(); return; }
    await loadCatalogs();
    renderPrintersPane();
    showToast(t("Admin_PrinterUpdated", (res.data && res.data.name) || printer.name));
    return true;
  }

  async function patchPostProcess(pp, patch) {
    const res = await call("PATCH", EP.catalogItem("post-processes", pp.id), Object.assign({ expected_token: pp.read_token }, patch));
    if (handlePermError(res)) return;
    if (res.status === 409) {
      await loadCatalogs();
      const fresh = postProcesses().find((x) => x.id === pp.id);
      renderFinishesPane();
      const diffRows = [];
      if (patch.name !== undefined) diffRows.push([t("Admin_FinishName"), fresh ? fresh.name : "\u2014", patch.name]);
      if (patch.active !== undefined) diffRows.push([t("Admin_StatusCol"), fresh && fresh.active ? t("Admin_StateOn") : t("Admin_StateOff"), patch.active ? t("Admin_StateOn") : t("Admin_StateOff")]);
      showConflict({
        title: t("Admin_CatalogConflict"),
        rows: diffRows,
        onReapply: () => { if (fresh) patchPostProcess(fresh, patch); },
        onDiscard: () => renderFinishesPane()
      });
      return;
    }
    if (!res.ok) { showToast(errorText(res)); renderFinishesPane(); return; }
    await loadCatalogs();
    renderFinishesPane();
    showToast(t("Admin_PostProcessUpdated", (res.data && res.data.name) || pp.name));
    return true;
  }

  // One toast: a second one would take the place of the error.
  const sayDone = (...parts) => { if (parts.some(Boolean)) showToast(parts.filter(Boolean).join(" ")); };
  const itemsOf = (kind) => (kind === "printers" ? printers() : kind === "materials" ? materials() : postProcesses());
  async function deleteCatalogItems(kind, items, selSet, redraw) {
    if (!items.length) return 0;
    const hard = items.filter((x) => isHardDelete(x.delete_action)).map((x) => x.name);
    const msg = items.length === 1
      ? items[0].name + ": " + t(hard.length ? "Admin_DeleteHardConfirm" : "Admin_DeleteArchiveConfirm")
      : t("Admin_DeleteManyConfirm", items.length) + (hard.length ? " " + t("Admin_DeleteManyHard", hard.join(", ")) : "");
    const ok = await requestConfirm({ message: msg, danger: true });
    let done = 0;
    let failed = "";
    if (!ok) return done;
    saving++; // signing out now would leave the rest undone
    try {
      for (const item of items) {
        const act = item.delete_action || "archived";
        const res = await call("DELETE", EP.catalogDelete(kind, item.id, item.read_token, act));
        if (handlePermError(res)) return done;
        if (res.status === 409) {
          await loadCatalogs();
          const fresh = itemsOf(kind).find((x) => x.id === item.id);
          redraw();
          showConflict({
            title: fresh && fresh.delete_action !== act ? t("Admin_ConflictActionChanged", delActionText(act), delActionText(fresh.delete_action)) : t("Admin_CatalogConflict"),
            rows: [[item.name, fresh ? delActionText(fresh.delete_action) : "\u2014", delActionText(act)]],
            onReapply: () => { if (fresh) deleteCatalogItems(kind, [fresh], selSet, redraw); },
            onDiscard: () => redraw()
          });
          return done;
        }
        if (!res.ok) { failed = errorText(res); break; }
        done++;
        selSet.delete(item.id);
      }
    } finally { saving--; }
    await loadCatalogs();
    redraw();
    sayDone(done && t("Admin_BatchDone", done), failed);
    return done;
  }

  async function restoreCatalogItems(kind, items, selSet, redraw) {
    let done = 0;
    let failed = "";
    saving++; // signing out now would leave the rest undone
    try {
      for (const item of items) {
        const res = await call("PATCH", EP.catalogItem(kind, item.id), { expected_token: item.read_token, active: true });
        if (handlePermError(res)) return;
        if (res.status === 409) {
          await loadCatalogs();
          const fresh = itemsOf(kind).find((x) => x.id === item.id);
          redraw();
          showConflict({
            title: t("Admin_CatalogConflict"),
            rows: [[item.name, fresh && fresh.active ? t("Admin_StateOn") : t("Admin_StateOff"), t("Admin_StateOn")]],
            onReapply: () => { if (fresh && !fresh.active) restoreCatalogItems(kind, [fresh], selSet, redraw); },
            onDiscard: () => redraw()
          });
          return;
        }
        if (!res.ok) { failed = errorText(res); break; }
        done++;
        selSet.delete(item.id);
      }
    } finally { saving--; }
    await loadCatalogs();
    redraw();
    sayDone(done && t("Admin_RestoredDone", done), failed);
  }

  // ---------- Render Printers & Finishes Panes ----------
  const findPrinter = (id) => printers().find((x) => x.id === id);
  const renderPrintersPane = () => redraw("prTbody", ["prNewCode", "prNewName", "prNewWidth"], canEditCatalog, drawPrinters);
  function drawPrinters() {
    const editable = canEditCatalog();
    const cols = [
      { key: "p_code", label: t("Admin_PrinterCodeCol"), width: 116, text: (p) => p.code || "" },
      { key: "p_name", label: t("Admin_PrinterName"), width: 200, text: (p) => p.name || "" },
      { key: "p_width", label: t("Admin_PrinterMaxWidth"), width: 132, right: true, text: (p) => String(p.max_width_mm || 0), sort: (p) => Number(p.max_width_mm) || 0 },
      { key: "p_status", label: t("Admin_StatusCol"), width: 116, text: stateText },
      { key: "p_mats", label: t("Admin_CompatibleMaterials"), width: 290, room: true, text: (p) => materialsForPrinter(p.id).map((m) => m.name).join(", ") }
    ];
    const all = printers();
    const rows = prTable.rows(cols, all);

    const tbody = clear($("prTbody"));
    if (!rows.length) {
      const tr = el("tr", "pw-empty-row");
      const td = el("td", "pw-empty-cell", t("Admin_EmptyPrinters"));
      td.colSpan = cols.length + 1;
      tr.appendChild(td);
      tbody.appendChild(tr);
    } else {
      rows.forEach((p) => {
        const tr = el("tr");
        tr.dataset.prId = String(p.id);

        // Code is immutable after creation (CatalogUpdate has name, max_width_mm, active, sort_order)
        tr.appendChild(el("td", "cell-code mono", p.code || ""));

        const tdName = el("td");
        if (editable) {
          const inp = el("input", "inline-cell-input");
          inp.type = "text";
          inp.value = p.name || "";
          inp.dataset.prEdit = p.id + ":name";
          inp.setAttribute("aria-label", t("Admin_PrinterName") + " " + p.code);
          inlineCell(inp, p, "name", findPrinter, nameOf, patchPrinter);
          tdName.appendChild(inp);
        } else {
          tdName.className = "cell-primary";
          tdName.textContent = p.name || "";
        }
        tr.appendChild(tdName);

        const tdW = el("td", "align-right num");
        if (editable) {
          const inp = el("input", "inline-cell-input num align-right");
          inp.type = "number";
          inp.min = "100";
          inp.value = String(p.max_width_mm || 0);
          inp.dataset.prEdit = p.id + ":max_width_mm";
          inp.setAttribute("aria-label", t("Admin_PrinterMaxWidth") + " " + p.name);
          inlineCell(inp, p, "max_width_mm", findPrinter, widthOf, patchPrinter, widthWhy);
          tdW.appendChild(inp);
        } else {
          tdW.className = "align-right num cell-secondary";
          tdW.textContent = String(p.max_width_mm || 0);
        }
        tr.appendChild(tdW);

        const tdSt = el("td");
        const stBadge = el("span", "badge " + (p.active !== false ? "badge-done" : "badge-draft"));
        stBadge.appendChild(el("span", "badge-dot"));
        stBadge.appendChild(el("span", null, p.active !== false ? t("Admin_StateOn") : t("Admin_StateOff")));
        tdSt.appendChild(stBadge);
        tr.appendChild(tdSt);

        const tdMats = el("td");
        const wrap = el("div", "cell-chips-wrap");
        const btn = el("button", "cell-menu-btn");
        btn.type = "button";
        btn.dataset.prCompat = String(p.id);
        btn.dataset.popTrigger = "1";
        btn.dataset.tip = t("Admin_PickCompatibleMaterials");
        btn.setAttribute("aria-label", t("Admin_PickCompatibleMaterials") + " " + p.name);
        btn.appendChild(ico("chevron-down", 12));
        btn.addEventListener("click", (e) => { e.stopPropagation(); openCompatPopover(btn, p); });
        wrap.appendChild(btn);
        const main = el("div", "cell-chips-main");
        const mats = materialsForPrinter(p.id);
        main.dataset.tip = mats.map((m) => m.name).join(", ") || t("Admin_NoCompatibleMaterials");
        if (mats.length) {
          const chips = el("div", "finish-chips-cell");
          mats.forEach((m) => chips.appendChild(el("span", "finish-chip", m.name)));
          main.appendChild(chips);
        } else {
          main.appendChild(el("span", "cell-muted", t("Admin_NoCompatibleMaterials")));
        }
        wrap.appendChild(main);
        tdMats.appendChild(wrap);
        tr.appendChild(tdMats);
        tr.appendChild(el("td", "gh-fill-spacer"));
        tbody.appendChild(tr);
      });
    }

    if (editable) {
      const trNew = el("tr", "new-record-row");
      const tdCode = el("td");
      const inCode = el("input", "inline-cell-input mono");
      inCode.id = "prNewCode";
      inCode.type = "text";
      inCode.placeholder = t("Admin_NewPrinterCode");
      inCode.setAttribute("aria-label", t("Admin_PrinterCodeCol"));
      tdCode.appendChild(inCode);

      const tdName = el("td");
      const inName = el("input", "inline-cell-input");
      inName.id = "prNewName";
      inName.type = "text";
      inName.placeholder = t("Admin_NewPrinterName");
      inName.setAttribute("aria-label", t("Admin_PrinterName"));
      tdName.appendChild(inName);

      const tdW = el("td");
      const inW = el("input", "inline-cell-input num align-right");
      inW.id = "prNewWidth";
      inW.type = "number";
      inW.min = "100";
      inW.placeholder = t("Admin_PrinterWidthPlaceholder");
      inW.setAttribute("aria-label", t("Admin_PrinterMaxWidth"));
      tdW.appendChild(inW);

      const submitNew = async () => {
        const code = inCode.value.trim().toUpperCase();
        const name = inName.value.trim();
        const w = widthOf(inW.value);
        if (!code || !name) { showToast(t("Admin_PrinterRequired")); return; }
        if (w === null) { refuse(inW, widthWhy()); inW.focus(); return; }
        const res = await call("POST", EP.catalogCreate("printers"), { code, name, max_width_mm: w, sort_order: all.length + 1 });
        if (handlePermError(res)) return;
        if (!res.ok) { showToast(errorText(res)); return; }
        ["prNewCode", "prNewName", "prNewWidth"].forEach((id) => { if ($(id)) $(id).value = ""; });
        await loadCatalogs();
        renderPrintersPane();
        showToast(t("Admin_PrinterAdded", name));
      };
      [inCode, inName, inW].forEach((inp) => inp.addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); once("new printer", submitNew); } }));

      trNew.appendChild(tdCode);
      trNew.appendChild(tdName);
      trNew.appendChild(tdW);
      trNew.appendChild(mutedCell(t("Admin_StateOn")));
      trNew.appendChild(mutedCell("\u2014"));
      trNew.appendChild(el("td", "gh-fill-spacer"));
      tbody.appendChild(trNew);
    }

    prTable.done();

    syncBatch("pr", all, prSel);
  }

  const renderFinishesPane = () => redraw("ppTbody", ["ppNewName"], canEditCatalog, drawFinishes);
  function drawFinishes() {
    const editable = canEditCatalog();
    const cols = [
      { key: "f_name", label: t("Admin_FinishName"), width: 320, text: (f) => f.name || "" },
      { key: "f_status", label: t("Admin_StatusCol"), width: 130, text: stateText }
    ];
    const all = postProcesses();
    const rows = ppTable.rows(cols, all);

    const tbody = clear($("ppTbody"));
    if (!rows.length) {
      const tr = el("tr", "pw-empty-row");
      const td = el("td", "pw-empty-cell", t("Admin_EmptyPostProcesses"));
      td.colSpan = cols.length + 1;
      tr.appendChild(td);
      tbody.appendChild(tr);
    } else {
      rows.forEach((f) => {
        const tr = el("tr");
        tr.dataset.ppId = String(f.id);

        const tdName = el("td");
        if (editable) {
          const inp = el("input", "inline-cell-input");
          inp.type = "text";
          inp.value = f.name || "";
          inp.dataset.ppEdit = String(f.id);
          inp.setAttribute("aria-label", t("Admin_FinishName") + " " + f.name);
          inlineCell(inp, f, "name", (id) => postProcesses().find((x) => x.id === id), nameOf, patchPostProcess);
          tdName.appendChild(inp);
        } else {
          tdName.className = "cell-primary";
          tdName.textContent = f.name || "";
        }
        tr.appendChild(tdName);

        const tdSt = el("td");
        const b = el("span", "badge " + (f.active !== false ? "badge-done" : "badge-draft"));
        b.appendChild(el("span", "badge-dot"));
        b.appendChild(el("span", null, f.active !== false ? t("Admin_StateOn") : t("Admin_StateOff")));
        tdSt.appendChild(b);
        tr.appendChild(tdSt);
        tr.appendChild(el("td", "gh-fill-spacer"));
        tbody.appendChild(tr);
      });
    }

    if (editable) {
      const trNew = el("tr", "new-record-row");
      const tdName = el("td");
      const inp = el("input", "inline-cell-input");
      inp.id = "ppNewName";
      inp.type = "text";
      inp.placeholder = t("Admin_NewPostProcess");
      inp.setAttribute("aria-label", t("Admin_FinishName"));
      const submitNew = async () => {
        const nm = inp.value.trim();
        if (!nm) return;
        const res = await call("POST", EP.catalogCreate("post-processes"), { name: nm, sort_order: all.length + 1 });
        if (handlePermError(res)) return;
        if (!res.ok) { showToast(errorText(res)); return; }
        if ($("ppNewName")) $("ppNewName").value = "";
        await loadCatalogs();
        renderFinishesPane();
        showToast(t("Admin_PostProcessAdded", nm));
      };
      inp.addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); once("new finish", submitNew); } });
      tdName.appendChild(inp);
      trNew.appendChild(tdName);
      trNew.appendChild(mutedCell(t("Admin_StateOn")));
      trNew.appendChild(el("td", "gh-fill-spacer"));
      tbody.appendChild(trNew);
    }

    ppTable.done();

    syncBatch("pp", all, ppSel);
  }

  // ---------- System Sessions (Manager Only) ----------
  async function loadSessions() {
    if (!isManager()) return;
    const gen = ++sesGen;
    const res = await call("GET", EP.sessions);
    if (gen !== sesGen || subTab !== "sessions") return;
    if (handlePermError(res)) return;
    if (!res.ok) { showToast(errorText(res)); return; }
    permBack();
    sessions = Array.isArray(res.data.items) ? res.data.items : [];
    currentSessionId = res.data.current_session_id !== undefined ? res.data.current_session_id : null;
    activeByZone = res.data.active_by_zone || { office_lan: 0, workshop_lan: 0, external_internet: 0 };
    sessionsLoaded = true;
    renderSessions();
  }

  function renderSessions() {
    const zb = $("catZoneBar");
    clear(zb);
    if (!isManager()) {
      zb.classList.add("hidden");
      renderManagerOnly();
      return;
    }
    zb.classList.remove("hidden");
    zb.appendChild(el("span", "num", t("Admin_SessionsByZone", activeByZone.office_lan || 0, activeByZone.workshop_lan || 0, activeByZone.external_internet || 0)));
    const revAll = el("button", "btn btn-danger-ghost pw-btn-26", t("Admin_RevokeAllSessions"));
    revAll.type = "button";
    revAll.id = "sesRevokeAllBtn";
    revAll.addEventListener("click", async () => {
      const ok = await requestConfirm({ message: t("Admin_SessionRevokeAllConfirm"), danger: true });
      if (!ok) return;
      const res = await call("POST", EP.revokeAll);
      if (handlePermError(res)) return;
      if (!res.ok) { showToast(errorText(res)); return; }
      showToast(t("Admin_SessionRevokedCount", res.data.revoked_count || 0));
      loadSessions();
    });
    zb.appendChild(revAll);

    const cols = [
      { key: "s0", label: t("Admin_SessionAccount"), width: 185, text: (s) => (s.display_name || "") + " (" + (s.username || "") + ")" },
      { key: "s1", label: t("Admin_SessionRole"), width: 145, text: (s) => roleText(s.role_code) },
      { key: "s2", label: t("Admin_SessionDevice"), width: 145, text: (s) => s.device_id || "" },
      { key: "s3", label: t("Col_CreatedNetworkZone"), width: 130, text: (s) => zoneLabel(s.created_network_zone) },
      { key: "s4", label: t("Admin_SessionLastZone"), width: 130, text: (s) => zoneLabel(s.last_network_zone) },
      { key: "s5", label: t("Admin_SessionExpiresAt"), width: 120, text: (s) => fmtExpiry(s.expires_at), sort: (s) => Number(s.expires_at) }
    ];
    const rows = catTable.rows(cols, sessions.filter((s) => !s.revoked_at)); // one past its expiry stays: this PC's clock may be ahead, and a hidden session cannot be revoked

    const tbody = clear($("catTbody"));
    if (!rows.length) {
      const tr = el("tr", "pw-empty-row");
      const td = el("td", "pw-empty-cell", t("Admin_SessionsEmpty"));
      td.colSpan = cols.length + 1;
      tr.appendChild(td);
      tbody.appendChild(tr);
    } else {
      rows.forEach((s) => {
        const isCurrent = currentSessionId !== null && s.id === currentSessionId;
        const tr = el("tr");
        tr.dataset.sesId = String(s.id);

        const td0 = el("td", "cell-primary");
        td0.appendChild(document.createTextNode(s.display_name || s.username || ""));
        td0.appendChild(el("span", "mono cell-muted pw-sub-mono", "(" + (s.username || "") + ")"));
        if (isCurrent) td0.appendChild(el("span", "badge badge-ready pw-badge-gap", t("Admin_SessionCurrentBadge")));
        tr.appendChild(td0);
        tr.appendChild(el("td", null, roleText(s.role_code)));
        tr.appendChild(el("td", "mono cell-secondary", s.device_id || "\u2014"));
        tr.appendChild(el("td", null, zoneLabel(s.created_network_zone)));
        const changedZone = s.last_network_zone && s.created_network_zone && s.last_network_zone !== s.created_network_zone;
        tr.appendChild(el("td", changedZone ? "cell-overdue" : "cell-secondary", zoneLabel(s.last_network_zone)));
        tr.appendChild(el("td", "num cell-muted", fmtExpiry(s.expires_at)));
        tr.appendChild(el("td", "gh-fill-spacer"));
        tbody.appendChild(tr);
      });
    }

    catTable.done();
    syncCatBatch();
  }
  function syncCatBatch() {
    const own = subTab === "sessions" && !sessions.some((s) => catSel.has(s.id) && s.id !== currentSessionId); // only this session is picked
    $("catBatchBar").classList.toggle("hidden", !catSel.size || (subTab === "ad_mapping" && adLocked()));
    $("catBatchCount").textContent = catSel.size ? t("Batch_SelectedCountFormat", catSel.size) : "";
    $("catBatchDelBtn").textContent = t(subTab === "sessions" ? "Admin_RevokeSession" : "Admin_DeleteOrArchive");
    $("catBatchDelBtn").disabled = own;
    $("catBatchDelBtn").title = own ? t("Admin_SessionCannotRevokeSelf") : "";
  }

  // ---------- AD Role Mapping (Manager Only, office_lan) ----------
  function hydrateEntries(entries) {
    return (entries || []).map((e) => ({
      _k: "ad" + (nextRowKey++),
      sid: e.sid || "",
      kind: e.kind || "group",
      role: e.role || "operator",
      display_name_snapshot: e.display_name_snapshot || ""
    }));
  }
  function stripKeys(list) {
    return list.map((e) => ({
      sid: String(e.sid || "").trim(),
      kind: e.kind,
      role: e.role,
      display_name_snapshot: String(e.display_name_snapshot || "").trim() || null
    }));
  }

  function noteSession(res) {
    if (!res.ok || !res.data) return;
    activeByZone = res.data.active_by_zone || activeByZone;
    const cur = (res.data.items || []).find((s) => s.id === res.data.current_session_id);
    if (cur) signedInAt = Number(cur.created_at) || 0;
  }
  // shortcut: trusts the clock of this PC, compare with server time if a PC is ever minutes off
  const tooOldToSave = () => signedInAt > 0 && Date.now() - signedInAt > SAVE_AGE_MS;
  // The server ends such a session before it writes, and the draft would go with it.
  function refuseOldSave() {
    if (!tooOldToSave()) return false;
    setNotice("admin-session-age", { tab: "catalog", danger: true, text: t("Admin_AdSessionTooOld") });
    return true;
  }

  // While edits are unsaved the draft keeps the revision it was made from, so saving it over a newer mapping gets the 409 and its comparison.
  function takeNewerMapping() {
    if (!adNewer || adDirty) return;
    adRevision = adNewer.revision || "";
    adSaved = hydrateEntries(adNewer.entries);
    adDraft = hydrateEntries(adNewer.entries);
    adNewer = null;
  }

  // rebase: the draft moves onto the mapping the server has now.
  async function loadRoleMapping(rebase) {
    if (!isManager()) return;
    const gen = ++adGen;
    const [res, sesRes] = await Promise.all([call("GET", EP.roleMapping), call("GET", EP.sessions)]);
    if (gen !== adGen || subTab !== "ad_mapping") return;
    if (handlePermError(res)) return;
    if (!res.ok) { showToast(errorText(res)); return; }
    permBack();
    adZoneBlocked = false;
    adDriftBlocked = false;
    setNotice("admin-zone", null);
    setNotice("admin-drift", null);
    adChangedOnly = res.data.revokes_changed_only === true;
    noteSession(sesRes);
    setNotice("admin-session-age", tooOldToSave() ? { tab: "catalog", text: t("Admin_AdSessionAgeWarn") } : null);
    if (rebase) {
      adRevision = res.data.revision || "";
      adSaved = hydrateEntries(res.data.entries);
      adNewer = null;
    } else adNewer = res.data;
    adLoaded = true;
    renderAdMapping();
  }

  function validateAdDraft() {
    if (!adDraft.some((e) => e.role === "manager")) return t("Admin_AdNeedManager");
    const seen = new Set();
    const savedMap = new Map(adSaved.map((e) => [String(e.sid || "").trim().toUpperCase(), e]));
    for (const e of adDraft) {
      const sid = String(e.sid || "").trim();
      if (!SID_RE.test(sid)) return t("Admin_AdInvalidSid");
      const up = sid.toUpperCase();
      if (seen.has(up)) return t("Admin_AdDuplicateSid");
      seen.add(up);
      const prev = savedMap.get(up);
      if (isBroadSid(sid) && (!prev || prev.role !== e.role || prev.kind !== e.kind)) return t("Admin_AdBroadSid", sid);
      if (!isValidDisplayName(e.display_name_snapshot)) return t("Admin_AdDisplayTooLong");
    }
    return null;
  }

  async function saveRoleMapping() {
    const err = validateAdDraft();
    if (err) { showToast(err); return; }
    const permDelta = permissionsChanged(adSaved, adDraft);
    noteSession(await call("GET", EP.sessions));
    if (refuseOldSave()) return;
    const ok = await requestConfirm({
      message: !permDelta ? t("Admin_AdSaveConfirmLabelOnly")
        : adChangedOnly ? t("Admin_AdSaveConfirmChangedOnly")
          : t("Admin_AdSaveConfirmZones", activeByZone.office_lan || 0, activeByZone.workshop_lan || 0, activeByZone.external_internet || 0),
      danger: permDelta
    });
    if (!ok || refuseOldSave()) return; // the dialog may have stood open past the limit

    const payload = { schema_version: 1, expected_revision: adRevision, entries: stripKeys(adDraft) };
    const res = await call("PUT", EP.roleMapping, payload);
    if (handlePermError(res)) return;
    if (res.status === 401) return; // Host emits one session_revoked event (role_mapping_not_saved); do not double-toast.
    if (res.status === 0 || res.status >= 500) {
      setNotice("admin-net", { tab: "catalog", danger: true, text: t("Admin_AdNetworkUnknown") });
      return;
    }
    if (res.status === 409 && res.data && res.data.error_code === "role_mapping_drift") {
      adDriftBlocked = true;
      setNotice("admin-drift", { tab: "catalog", danger: true, text: t("Err_role_mapping_drift") });
      renderAdMapping();
      return;
    }
    if (res.status === 409) {
      // Reload latest server mapping while preserving user's draft edits for comparison.
      await loadRoleMapping(true);
      const diffRows = [];
      const srvMap = new Map(adSaved.map((e) => [e.sid.toUpperCase(), e]));
      const mineMap = new Map(adDraft.map((e) => [e.sid.toUpperCase(), e]));
      const allSids = Array.from(new Set([...srvMap.keys(), ...mineMap.keys()])).sort();
      allSids.forEach((k) => {
        const s = srvMap.get(k);
        const m = mineMap.get(k);
        const fmt = (x) => (x ? kindText(x.kind) + " \u00b7 " + roleText(x.role) + (x.display_name_snapshot ? " (" + x.display_name_snapshot + ")" : "") : "\u2014");
        if (fmt(s) !== fmt(m)) diffRows.push([(s || m).sid, fmt(s), fmt(m)]);
      });
      showConflict({
        title: t("Admin_AdConflictTitle"),
        rows: diffRows.length ? diffRows : [[t("Admin_AdMappingTitle"), adRevision.slice(0, 12), t("Office_ConflictMine")]],
        onReapply: () => once("ad mapping", saveRoleMapping),
        onDiscard: () => { adDraft = hydrateEntries(stripKeys(adSaved)); adDirty = false; renderAdMapping(); }
      });
      return;
    }
    if (!res.ok) { showToast(errorText(res)); return; }

    adDirty = JSON.stringify(stripKeys(adDraft)) !== JSON.stringify(payload.entries); // edited on while the save ran
    if (adDirty) {
      adRevision = res.data.revision || adRevision;
      adSaved = hydrateEntries(res.data.entries);
      adNewer = null;
    } else adNewer = res.data;
    clearConflict();
    // When reauth_required is true, the host/SSE delivers a single session_revoked transition; do not toast or retry.
    if (!res.data.reauth_required) showToast(permDelta || res.data.sessions_revoked > 0 ? t("Admin_AdSavedRights", res.data.sessions_revoked || 0) : t("Admin_AdSavedLabelOnly"));
    renderAdMapping();
  }

  const inDraft = (m) => adDraft.find((x) => x.sid === m.sid); // a mapping read while the menu was open replaced the rows
  function openAdPick(anchor, options, current, onPick) {
    if (popoverOpen() && anchor.classList.contains("is-open")) { closePopover(); return; }
    const nodes = options.map((opt) => {
      const b = popItem(opt.label, { active: opt.value === current, onClick: () => { closePopover(); onPick(opt.value, opt.label); } });
      b.dataset.pick = opt.value;
      if (opt.value === current) b.appendChild(ico("check", 13, 2));
      return b;
    });
    openPopover(anchor, nodes, { minWidth: Math.max(150, anchor.offsetWidth), focus: true });
  }

  const adLocked = () => adZoneBlocked || adDriftBlocked || permLost;
  const renderAdMapping = () => redraw("catTbody", ["adNewSid", "adNewDisplay"], () => !adLocked(), drawAdMapping);
  function drawAdMapping() {
    if (subTab !== "ad_mapping") return; // the Sessions tab shares this table
    takeNewerMapping();
    $("catZoneBar").classList.add("hidden");
    if (!isManager()) { renderManagerOnly(); return; }
    const disabled = adLocked() || !adLoaded; // a row added to a mapping not read yet would keep the real one out
    const cols = [
      { key: "a0", label: t("Admin_AdSidCol"), width: 255, text: (m) => m.sid },
      { key: "a1", label: t("Admin_AdKindCol"), width: 122, text: (m) => kindText(m.kind) },
      { key: "a2", label: t("Admin_AdRoleCol"), width: 168, text: (m) => roleText(m.role) },
      { key: "a3", label: t("Admin_AdDisplayCol"), width: 235, text: (m) => m.display_name_snapshot || "" }
    ];
    const rows = catTable.rows(cols, adDraft);

    const kindOpts = [{ value: "group", label: t("Admin_AdKindGroup") }, { value: "user", label: t("Admin_AdKindUser") }];
    const roleOpts = [{ value: "manager", label: t("Role_manager") }, { value: "coordinator", label: t("Role_coordinator") }, { value: "operator", label: t("Role_operator") }];

    const tbody = clear($("catTbody"));
    if (!rows.length && adLocked()) {
      const tr = el("tr", "pw-empty-row");
      const td = el("td", "pw-empty-cell", t(adZoneBlocked ? "Admin_AdOfficeLanRequired" : "Admin_AdEmpty"));
      td.colSpan = cols.length + 1;
      tr.appendChild(td);
      tbody.appendChild(tr);
    } else {
      rows.forEach((m) => {
        const tr = el("tr");
        tr.dataset.adKey = m._k;

        const tdSid = el("td");
        const inSid = el("input", "inline-cell-input mono");
        inSid.type = "text";
        inSid.value = m.sid;
        inSid.placeholder = "S-1-5-21-...";
        inSid.disabled = disabled;
        inSid.dataset.adEdit = m._k + ":sid";
        inSid.setAttribute("aria-label", t("Admin_AdSidCol"));
        onCommit(inSid, (text) => {
          const v = text.trim();
          if (!SID_RE.test(v)) { showToast(t("Admin_AdInvalidSid")); putBack(inSid, m.sid); return; }
          if (adDraft.some((x) => x !== m && x.sid.toUpperCase() === v.toUpperCase())) { showToast(t("Admin_AdDuplicateSid")); putBack(inSid, m.sid); return; }
          if (isBroadSid(v)) { showToast(t("Admin_AdBroadSid", v)); putBack(inSid, m.sid); return; }
          if (v === m.sid) return;
          m.sid = v;
          adDirty = true;
          renderAdSaveBar();
        });
        tdSid.appendChild(inSid);
        tr.appendChild(tdSid);

        const tdKind = el("td");
        const pkKind = el("button", "pw-cell-pick");
        pkKind.type = "button";
        pkKind.disabled = disabled;
        pkKind.dataset.adPick = m._k + ":kind";
        pkKind.dataset.popTrigger = "1";
        pkKind.setAttribute("aria-label", t("Admin_AdKindCol") + " " + m.sid);
        const kv = el("span", "pw-cell-pick-val");
        kv.appendChild(el("span", null, kindText(m.kind)));
        const ki = el("span", "pw-cell-pick-ico");
        ki.appendChild(ico("chevron-down", 12));
        pkKind.appendChild(kv);
        pkKind.appendChild(ki);
        pkKind.addEventListener("click", (e) => {
          e.stopPropagation();
          openAdPick(pkKind, kindOpts, m.kind, (val) => {
            const row = inDraft(m);
            if (!row || val === row.kind) return;
            row.kind = val;
            adDirty = true;
            renderAdMapping();
          });
        });
        tdKind.appendChild(pkKind);
        tr.appendChild(tdKind);

        const tdRole = el("td");
        const pkRole = el("button", "pw-cell-pick");
        pkRole.type = "button";
        pkRole.disabled = disabled;
        pkRole.dataset.adPick = m._k + ":role";
        pkRole.dataset.popTrigger = "1";
        pkRole.setAttribute("aria-label", t("Admin_AdRoleCol") + " " + m.sid);
        const rv = el("span", "pw-cell-pick-val");
        rv.appendChild(el("span", null, roleText(m.role)));
        const ri = el("span", "pw-cell-pick-ico");
        ri.appendChild(ico("chevron-down", 12));
        pkRole.appendChild(rv);
        pkRole.appendChild(ri);
        pkRole.addEventListener("click", (e) => {
          e.stopPropagation();
          openAdPick(pkRole, roleOpts, m.role, (val) => {
            const row = inDraft(m);
            if (!row || val === row.role) return;
            if (row.role === "manager" && val !== "manager" && adDraft.filter((x) => x.role === "manager").length <= 1) {
              showToast(t("Admin_AdNeedManager"));
              return;
            }
            row.role = val;
            adDirty = true;
            renderAdMapping();
          });
        });
        tdRole.appendChild(pkRole);
        tr.appendChild(tdRole);

        const tdDisp = el("td");
        const inDisp = el("input", "inline-cell-input");
        inDisp.type = "text";
        inDisp.value = m.display_name_snapshot || "";
        inDisp.placeholder = "ADVER-TT\\...";
        inDisp.disabled = disabled;
        inDisp.dataset.adEdit = m._k + ":display";
        inDisp.setAttribute("aria-label", t("Admin_AdDisplayCol"));
        onCommit(inDisp, (text) => {
          const v = text.trim();
          if (!isValidDisplayName(v)) { showToast(t("Admin_AdDisplayTooLong")); putBack(inDisp, m.display_name_snapshot || ""); return; }
          if (v === (m.display_name_snapshot || "")) return;
          m.display_name_snapshot = v;
          adDirty = true;
          renderAdSaveBar();
        });
        tdDisp.appendChild(inDisp);
        tr.appendChild(tdDisp);
        tr.appendChild(el("td", "gh-fill-spacer"));
        tbody.appendChild(tr);
      });
    }

    if (!disabled) {
      const trNew = el("tr", "new-record-row");
      const tdSid = el("td");
      const inSid = el("input", "inline-cell-input mono");
      inSid.id = "adNewSid";
      inSid.type = "text";
      inSid.placeholder = t("Admin_AdNewSidPlaceholder");
      inSid.setAttribute("aria-label", t("Admin_AdSidCol"));
      tdSid.appendChild(inSid);

      const tdKind = el("td");
      const pkK = el("button", "pw-cell-pick");
      pkK.type = "button";
      pkK.id = "adNewKind";
      pkK.dataset.popTrigger = "1";
      pkK.setAttribute("aria-label", t("Admin_AdKindCol"));
      const kv = el("span", "pw-cell-pick-val");
      kv.appendChild(el("span", null, kindText(adNewKind)));
      const ki = el("span", "pw-cell-pick-ico");
      ki.appendChild(ico("chevron-down", 12));
      pkK.appendChild(kv);
      pkK.appendChild(ki);
      pkK.addEventListener("click", (e) => {
        e.stopPropagation();
        openAdPick(pkK, kindOpts, adNewKind, (v, l) => { adNewKind = v; document.querySelector("#adNewKind .pw-cell-pick-val > span").textContent = l; });
      });
      tdKind.appendChild(pkK);

      const tdRole = el("td");
      const pkR = el("button", "pw-cell-pick");
      pkR.type = "button";
      pkR.id = "adNewRole";
      pkR.dataset.popTrigger = "1";
      pkR.setAttribute("aria-label", t("Admin_AdRoleCol"));
      const rv = el("span", "pw-cell-pick-val");
      rv.appendChild(el("span", null, roleText(adNewRole)));
      const ri = el("span", "pw-cell-pick-ico");
      ri.appendChild(ico("chevron-down", 12));
      pkR.appendChild(rv);
      pkR.appendChild(ri);
      pkR.addEventListener("click", (e) => {
        e.stopPropagation();
        openAdPick(pkR, roleOpts, adNewRole, (v, l) => { adNewRole = v; document.querySelector("#adNewRole .pw-cell-pick-val > span").textContent = l; });
      });
      tdRole.appendChild(pkR);

      const tdDisp = el("td");
      const inDisp = el("input", "inline-cell-input");
      inDisp.id = "adNewDisplay";
      inDisp.type = "text";
      inDisp.placeholder = t("Admin_AdNewDisplayPlaceholder");
      inDisp.setAttribute("aria-label", t("Admin_AdDisplayCol"));
      tdDisp.appendChild(inDisp);

      const submitAd = () => {
        const sid = inSid.value.trim();
        const disp = inDisp.value.trim();
        if (!sid) return;
        if (!SID_RE.test(sid)) { showToast(t("Admin_AdInvalidSid")); return; }
        if (adDraft.some((x) => x.sid.toUpperCase() === sid.toUpperCase())) { showToast(t("Admin_AdDuplicateSid")); return; }
        if (isBroadSid(sid)) { showToast(t("Admin_AdBroadSid", sid)); return; }
        if (!isValidDisplayName(disp)) { showToast(t("Admin_AdDisplayTooLong")); return; }
        adDraft.push({ _k: "ad" + (nextRowKey++), sid, kind: adNewKind, role: adNewRole, display_name_snapshot: disp });
        inSid.value = "";
        inDisp.value = "";
        adNewKind = "group";
        adNewRole = "coordinator";
        adDirty = true;
        showToast(t("Admin_AdAddedRow", sid));
        renderAdMapping();
      };
      [inSid, inDisp].forEach((inp) => inp.addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); submitAd(); } }));

      trNew.appendChild(tdSid);
      trNew.appendChild(tdKind);
      trNew.appendChild(tdRole);
      trNew.appendChild(tdDisp);
      trNew.appendChild(el("td", "gh-fill-spacer"));
      tbody.appendChild(trNew);
    }

    catTable.done();
    syncCatBatch();
    renderAdSaveBar();
  }

  function renderAdSaveBar() {
    const bar = $("adMappingSaveBar");
    if (!bar) return;
    const show = subTab === "ad_mapping" && isManager() && !adZoneBlocked && !adDriftBlocked && adDirty;
    bar.classList.toggle("hidden", !show);
    clear(bar);
    if (!show) return;
    const hint = el("span", "ad-save-hint");
    const file = "role-mapping.json";
    t(adChangedOnly ? "Admin_AdUnsavedHintChangedOnly" : "Admin_AdUnsavedHint").split(file).forEach((part, i) => {
      if (i) hint.appendChild(el("span", "mono", file));
      hint.appendChild(document.createTextNode(part));
    });
    bar.appendChild(hint);
    const grp = el("div", "toolbar-group");
    const disc = el("button", "btn", t("Admin_AdDiscard"));
    disc.type = "button";
    disc.id = "adDiscardBtn";
    disc.addEventListener("click", () => {
      adDraft = hydrateEntries(stripKeys(adSaved));
      adDirty = false;
      clearConflict();
      renderAdMapping();
      showToast(t("Admin_AdDiscarded"));
    });
    const save = el("button", "btn btn-primary", t("Admin_AdSave"));
    save.type = "button";
    save.id = "adSaveBtn";
    save.addEventListener("click", () => once("ad mapping", saveRoleMapping));
    grp.appendChild(disc);
    grp.appendChild(save);
    bar.appendChild(grp);
  }

  function renderManagerOnly() {
    $("catThead").classList.add("hidden");
    const tb = clear($("catTbody"));
    const tr = el("tr", "pw-empty-row");
    const td = el("td", "pw-empty-cell", t("Admin_ManagerOnly"));
    td.colSpan = 1;
    tr.appendChild(td);
    tb.appendChild(tr);
    $("catBatchBar").classList.add("hidden");
    $("adMappingSaveBar").classList.add("hidden");
  }

  // ---------- Batch Bar Handlers ----------
  $("prBatchDelBtn").addEventListener("click", () => deleteCatalogItems("printers", printers().filter((p) => prSel.has(p.id)), prSel, renderPrintersPane));
  $("prBatchRestoreBtn").addEventListener("click", () => once("restore printers", () => restoreCatalogItems("printers", printers().filter((p) => prSel.has(p.id) && p.active === false), prSel, renderPrintersPane)));
  $("prBatchClearBtn").addEventListener("click", () => { prSel.clear(); renderPrintersPane(); });

  $("ppBatchDelBtn").addEventListener("click", () => deleteCatalogItems("post-processes", postProcesses().filter((f) => ppSel.has(f.id)), ppSel, renderFinishesPane));
  $("ppBatchRestoreBtn").addEventListener("click", () => once("restore finishes", () => restoreCatalogItems("post-processes", postProcesses().filter((f) => ppSel.has(f.id) && f.active === false), ppSel, renderFinishesPane)));
  $("ppBatchClearBtn").addEventListener("click", () => { ppSel.clear(); renderFinishesPane(); });

  $("catBatchClearBtn").addEventListener("click", () => { catSel.clear(); render(); });
  $("catBatchDelBtn").addEventListener("click", async () => {
    if (subTab === "sessions") {
      const rev = sessions.filter((s) => catSel.has(s.id) && s.id !== currentSessionId);
      if (!rev.length) { showToast(t("Admin_SessionCannotRevokeSelf")); return; }
      const msg = rev.length === 1
        ? t("Admin_SessionRevokeConfirmOne", rev[0].display_name || rev[0].username, rev[0].device_id || "")
        : t("Admin_SessionRevokeConfirmMany", rev.length);
      const ok = await requestConfirm({ message: msg, danger: true });
      if (!ok) return;
      if (rev.length === 1) {
        const res = await call("POST", EP.revokeSession(rev[0].id));
        if (handlePermError(res)) return;
        if (!res.ok) { showToast(errorText(res)); return; }
        catSel.delete(rev[0].id);
        showToast(t("Admin_SessionRevokedOne", rev[0].device_id || rev[0].username));
      } else {
        const res = await call("POST", EP.batchRevoke, { session_ids: rev.map((s) => s.id) });
        if (handlePermError(res)) return;
        if (!res.ok) { showToast(errorText(res)); return; }
        catSel.clear();
        const failed = new Set(res.data.failed.map((f) => f.session_id));
        const names = rev.filter((s) => failed.has(s.id)).map((s) => (s.display_name || s.username) + " (" + (s.device_id || "\u2014") + ")");
        setNotice("admin-revoke", names.length ? {
          tab: "catalog", danger: true, text: t("Admin_SessionRevokeFailed", names.length, names.join(", ")),
          actions: [[t("Btn_Close"), () => setNotice("admin-revoke", null)]]
        } : null);
        showToast(t("Admin_SessionRevokedCount", res.data.succeeded.length));
      }
      loadSessions();
      return;
    }
    if (subTab === "ad_mapping") {
      const remainingMgrs = adDraft.filter((e) => e.role === "manager" && !catSel.has(e._k)).length;
      if (remainingMgrs < 1) { showToast(t("Admin_AdNeedManager")); return; }
      const count = catSel.size;
      adDraft = adDraft.filter((e) => !catSel.has(e._k));
      catSel.clear();
      adDirty = true;
      showToast(t("Admin_AdRemovedRows", count));
      renderAdMapping();
    }
  });

  // ---------- Split Resizer ----------
  function syncCatSplit() {
    const { splitDir, hidden } = split;
    const both = hidden === "none";
    syncSplit($("catSplitView"), $("catRowSplitter"), splitDir);
    $("catRowSplitter").classList.toggle("hidden", !both);
    [["catPrintersPane", "first"], ["catFinishesPane", "second"]].forEach(([id, which]) => {
      $(id).classList.toggle("pw-pane-hidden", hidden === which);
      $(id).classList.toggle("pw-pane-expanded", !both && hidden !== which);
    });
    $("catPrintersPane").style.setProperty("flex", "0 1 " + split.ratio * 100 + "%");
    $("catFinishesPane").style.setProperty("flex", "1 1 0");
    const chips = clear($("catRestorePanes"));
    if (!both && subTab === "catalogs") chips.appendChild(restoreChip(t(hidden === "first" ? "Office_PaneShow_Printers" : "Office_PaneShow_Finishes"), () => showPanes("none")));
    $("subbarHost").classList.toggle("has-restore-chip", chips.hasChildNodes()); // only the catalog tab hides that strip
  }
  const saveCatSplit = () => saveLayoutPart("catalog-layout", () => ({ patch: { catalog_layout: { split_dir: split.splitDir, hidden: split.hidden, top_size: Math.max(5, Math.min(95, split.ratio * 100)) } } }));
  function showPanes(hidden) {
    split.hidden = hidden;
    syncCatSplit();
    saveCatSplit();
  }
  function initCatSplitter() {
    const wrap = $("catSplitView");
    const hide = (which, said) => () => { showPanes(which); showToast(t(said)); };
    bindSplitter($("catRowSplitter"), t("Office_ResizePrinters"), () => {
      const wide = sideBySide(split.splitDir);
      const total = Math.max(220, wrap[wide ? "clientWidth" : "clientHeight"] - 1);
      const min = wide ? 280 : 152;
      return {
        side: split.splitDir, pane: $("catPrintersPane"), min, max: Math.max(min + 40, total - min), normal: Math.round(total * 0.58),
        get: () => Math.round(split.ratio * total),
        set: (v) => { split.ratio = v / total; syncCatSplit(); },
        commit: saveCatSplit,
        hide: hide("first", "Office_PaneHidden_Printers"),
        other: { pane: $("catFinishesPane"), min, total, hide: hide("second", "Office_PaneHidden_Finishes") }
      };
    });
    const move = (dir) => { split.splitDir = dir; syncCatSplit(); saveCatSplit(); };
    bindPaneDrag($("catPrintersHead"), wrap, true, move);
    bindPaneDrag($("catFinishesHead"), wrap, false, move);
  }

  function render() {
    const isSplit = subTab === "catalogs";
    syncCatSplit();
    $("catSplitView").classList.toggle("hidden", !isSplit);
    $("catTableWrap").classList.toggle("hidden", isSplit);
    if (isSplit) {
      $("catZoneBar").classList.add("hidden");
      $("catBatchBar").classList.add("hidden");
      $("adMappingSaveBar").classList.add("hidden");
      renderPrintersPane();
      renderFinishesPane();
    } else if (subTab === "sessions") {
      $("adMappingSaveBar").classList.add("hidden");
      renderSessions();
    } else if (subTab === "ad_mapping") {
      renderAdMapping();
    }
    renderConflict();
  }

  function setSubTab(next) {
    subTab = next || "catalogs";
    catSel.clear();
    clearConflict();
    if (subTab !== "ad_mapping") ["admin-session-age", "admin-zone", "admin-drift"].forEach((k) => setNotice(k, null));
    if (subTab !== "sessions") setNotice("admin-revoke", null);
    if (subTab === "catalogs") {
      if (!store.catalogs || permLost) readCatalogs(); else render();
    } else if (subTab === "sessions") {
      render();
      if (isManager()) loadSessions();
    } else if (subTab === "ad_mapping") {
      render();
      if (isManager()) loadRoleMapping();
    }
  }

  function reload() {
    if (subTab === "catalogs") return readCatalogs();
    return subTab === "sessions" ? loadSessions() : loadRoleMapping();
  }

  function applyLayout(data) {
    const cl = data && data.catalog_layout;
    if (!cl) return;
    Object.assign(split, { splitDir: cl.split_dir, ratio: cl.top_size / 100, hidden: cl.hidden });
    syncCatSplit();
  }

  store.on("catalog.updated", () => {
    if (subTab === "catalogs") readCatalogs();
  });
  store.on("layout", applyLayout);
  store.on("reconnected", () => {
    if (subTab === "catalogs") readCatalogs();
    else if (subTab === "sessions" && sessionsLoaded) loadSessions();
    else if (subTab === "ad_mapping" && adLoaded) loadRoleMapping();
  });
  store.on("session-end", () => {
    sesGen++;
    adGen++;
    sessions = [];
    adSaved = [];
    adDraft = [];
    adDirty = false;
    adNewer = null;
    prSel.clear();
    ppSel.clear();
    catSel.clear();
    conflictState = null;
  });

  initCatSplitter();
  syncCatSplit();
  if (app && app.savedLayout) applyLayout(app.savedLayout);

  return {
    render: (sub) => {
      if (sub) setSubTab(sub);
      else if (!store.catalogs && subTab === "catalogs") readCatalogs();
      else if (subTab === "sessions" && !sessionsLoaded && isManager()) { render(); loadSessions(); }
      else if (subTab === "ad_mapping" && !adLoaded && isManager()) { render(); loadRoleMapping(); }
      else render();
    },
    setSubTab,
    reload,
    applyLayout,
    unsaved: () => saving > 0 || adDirty || Array.from($("view-catalog").querySelectorAll(".new-record-row input")).some((n) => n.value.trim()),
    asking: () => asking
  };
}
