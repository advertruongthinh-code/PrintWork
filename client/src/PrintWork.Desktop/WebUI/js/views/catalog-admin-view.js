// Catalog & System Admin view (Lat 3a, spec items 14-15):
// - Printers & Materials + Post-Processes split view (manager & coordinator), column filters, compatibility popover, batch bar, 409 compare
// - System Sessions (manager only): active sessions by zone, single/batch/all revoke
// - AD Role Mapping (manager only, office_lan): >=1 manager guard, broad SID guard, zone-aware confirm, 409 conflict compare & drift handling
import { $, t, el, ico, clear, call, errorText, store, fmtDateTime, loadCatalogs } from "../core/store.js";
import { openPopover, closePopover, popoverOpen, popItem, popTitle, popSep, showToast, requestConfirm } from "../core/confirm-modal.js";
import { setNotice } from "../core/notice-bar.js";
import { saveLayout as saveLayoutPart } from "../core/ui-layout.js";
import { norm } from "./orders-menus.js";
import { zoneLabel } from "./orders-view.js";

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
const isHardDelete = (a) => a === "hard_deleted" || a === "hard_delete" || a === "delete";
const delActionText = (a) => t(isHardDelete(a) ? "Admin_DeleteActionHard" : "Admin_DeleteActionArchive");

function ensureDom() {
  const view = $("view-catalog");
  if (!view) return;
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

    const prPane = el("div", "cat-split-pane pw-clip-host cat-pane-printers");
    prPane.id = "catPrintersPane";
    const prHead = el("div", "pw-panel-head cat-pane-bar");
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

    const spl = el("div", "pw-splitter pw-splitter-h");
    spl.id = "catRowSplitter";
    spl.tabIndex = 0;
    spl.setAttribute("role", "separator");
    spl.setAttribute("aria-orientation", "horizontal");

    const ppPane = el("div", "cat-split-pane pw-clip-host cat-pane-finishes");
    ppPane.id = "catFinishesPane";
    const ppHead = el("div", "pw-panel-head cat-pane-bar");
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
  let splitRatio = 0.58;

  // Catalog table filter/sort/selection state
  const prFilters = {};
  let prSort = null;
  const prSel = new Set();
  const ppFilters = {};
  let ppSort = null;
  const ppSel = new Set();

  // Sessions & AD Mapping state
  let sessions = [];
  let currentSessionId = null;
  let activeByZone = { office_lan: 0, workshop_lan: 0, external_internet: 0 };
  let sessionsLoaded = false;
  let sesGen = 0;

  let adRevision = "";
  let adSaved = [];
  let adDraft = [];
  let adDirty = false;
  let adLoaded = false;
  let adZoneBlocked = false;
  let adDriftBlocked = false;
  let adGen = 0;
  let adNewKind = "group";
  let adNewRole = "coordinator";
  let nextRowKey = 1;

  const catFilters = {};
  let catSort = null;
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
    if (res.data && res.data.error_code === "network_zone_forbidden" && subTab === "ad_mapping") {
      adZoneBlocked = true;
      setNotice("admin-zone", { tab: "catalog", danger: true, text: t("Admin_AdOfficeLanRequired") });
      render();
      return true;
    }
    permLost = true;
    prSel.clear();
    ppSel.clear();
    catSel.clear();
    conflictState = null;
    closePopover();
    setNotice("admin-perm", { tab: "catalog", danger: true, text: t("Admin_CatalogPermLost") });
    render();
    return true;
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

  // ---------- Shared Column Filter & Sort Popover ----------
  function openSimpleColFilter(btn, label, allRows, key, filtersObj, sortRef, getVal, onRedraw) {
    const vals = Array.from(new Set(allRows.map((r) => getVal(r, key)))).sort((a, b) => a.localeCompare(b, "vi"));
    const cur = filtersObj[key] || null;
    const curSort = sortRef.get();
    const nodes = [
      popTitle(label),
      popItem(t("Office_SortAsc"), { active: curSort && curSort.key === key && curSort.dir === "asc", onClick: () => { sortRef.set({ key, dir: "asc" }); closePopover(); onRedraw(); } }),
      popItem(t("Office_SortDesc"), { active: curSort && curSort.key === key && curSort.dir === "desc", onClick: () => { sortRef.set({ key, dir: "desc" }); closePopover(); onRedraw(); } }),
      popSep()
    ];
    vals.forEach((v) => {
      nodes.push(popItem(v || t("Filter_BlankItem"), {
        active: cur === v,
        onClick: () => {
          if (cur === v) delete filtersObj[key];
          else filtersObj[key] = v;
          closePopover();
          onRedraw();
        }
      }));
    });
    if (cur !== null || (curSort && curSort.key === key)) {
      nodes.push(popSep(), popItem(t("Filter_Clear"), {
        onClick: () => {
          delete filtersObj[key];
          if (curSort && curSort.key === key) sortRef.set(null);
          closePopover();
          onRedraw();
        }
      }));
    }
    openPopover(btn, nodes, { minWidth: 204, focus: true });
  }

  function filterAndSort(list, filtersObj, sortObj, getVal, numericKeys) {
    let out = list.filter((r) => Object.keys(filtersObj).every((k) => getVal(r, k) === filtersObj[k]));
    if (sortObj) {
      const dir = sortObj.dir === "asc" ? 1 : -1;
      const isNum = numericKeys && numericKeys.has(sortObj.key);
      out = out.slice().sort((a, b) => {
        const va = getVal(a, sortObj.key);
        const vb = getVal(b, sortObj.key);
        return (isNum ? Number(va) - Number(vb) : va.localeCompare(vb, "vi")) * dir;
      });
    }
    return out;
  }

  function renderSimpleThead(thead, cols, filtersObj, sortRef, allRows, getVal, onRedraw) {
    clear(thead);
    const tr = el("tr");
    const curSort = sortRef.get();
    cols.forEach((c) => {
      const th = el("th", c.right ? "align-right" : "");
      th.style.setProperty("width", c.width + "px");
      const inner = el("div", "th-inner");
      inner.appendChild(el("span", "th-label", c.label));
      const fb = el("button", "col-filter-btn" + (filtersObj[c.key] || (curSort && curSort.key === c.key) ? " active" : ""));
      fb.type = "button";
      fb.dataset.popTrigger = "1";
      fb.dataset.catFilterCol = c.key;
      fb.setAttribute("aria-label", t("Filter_ColumnTitle", c.label));
      fb.appendChild(ico("funnel", 12));
      fb.addEventListener("click", (e) => {
        e.stopPropagation();
        openSimpleColFilter(fb, c.label, allRows, c.key, filtersObj, sortRef, getVal, onRedraw);
      });
      inner.appendChild(fb);
      th.appendChild(inner);
      tr.appendChild(th);
    });
    tr.appendChild(el("th", "gh-fill-col"));
    thead.appendChild(tr);
  }

  function toggleRowSelect(selSet, id, e, onRedraw) {
    if (e.target.closest("input, button")) return;
    if (e.ctrlKey || e.metaKey) {
      if (selSet.has(id)) selSet.delete(id); else selSet.add(id);
    } else if (selSet.size === 1 && selSet.has(id)) {
      selSet.clear();
    } else {
      selSet.clear();
      selSet.add(id);
    }
    onRedraw();
  }

  // ---------- Printer-Material Compatibility Popover ----------
  function openCompatPopover(anchor, printer) {
    if (!printer) return;
    const editable = canEditCatalog();
    let matEntry = matrixOf(printer.id);
    let draftIds = new Set(matEntry.material_ids || []);
    let searchQ = "";
    let showInactive = false;
    let dirty = false;
    let editingMatId = null;

    const wrap = el("div", "pw-compat-pop");

    async function saveMatrix(forcedIds) {
      const matIds = Array.from(forcedIds || draftIds).sort((a, b) => a - b);
      const token = matrixOf(printer.id).read_token;
      const res = await call("PUT", EP.printerMaterials(printer.id), { material_ids: matIds, expected_token: token });
      if (handlePermError(res)) return;
      if (res.status === 409) {
        await loadCatalogs();
        const latest = matrixOf(printer.id);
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
      if (!res.ok) { showToast(errorText(res)); return; }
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
      showToast(t("Admin_MaterialUpdated", newName));
      editingMatId = null;
      draw();
      renderPrintersPane();
    }

    async function toggleMaterialActive(mat) {
      if (mat.active) {
        const res = await call("DELETE", EP.catalogDelete("materials", mat.id, mat.read_token, mat.delete_action || "archived"));
        if (handlePermError(res)) return;
        if (res.status === 409) {
          await loadCatalogs();
          const fresh = materials().find((x) => x.id === mat.id);
          closePopover();
          showConflict({
            title: t("Admin_CatalogConflict"),
            rows: [[mat.name, fresh ? delActionText(fresh.delete_action) : "\u2014", delActionText(mat.delete_action)]],
            onReapply: () => { if (fresh) toggleMaterialActive(fresh); },
            onDiscard: () => renderPrintersPane()
          });
          return;
        }
        if (!res.ok) { showToast(errorText(res)); return; }
      } else {
        const res = await call("PATCH", EP.catalogItem("materials", mat.id), { expected_token: mat.read_token, active: true });
        if (handlePermError(res)) return;
        if (res.status === 409) {
          await loadCatalogs();
          const fresh = materials().find((x) => x.id === mat.id);
          closePopover();
          showConflict({
            title: t("Admin_CatalogConflict"),
            rows: [[mat.name, fresh && fresh.active ? t("Admin_StateOn") : t("Admin_StateOff"), t("Admin_StateOn")]],
            onReapply: () => { if (fresh && !fresh.active) toggleMaterialActive(fresh); },
            onDiscard: () => renderPrintersPane()
          });
          return;
        }
        if (!res.ok) { showToast(errorText(res)); return; }
      }
      await loadCatalogs();
      draw();
      renderPrintersPane();
    }

    function draw() {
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

      const incLbl = el("label", "cf-val-row");
      const incChk = el("input");
      incChk.type = "checkbox";
      incChk.id = "pcShowInactive";
      incChk.checked = showInactive;
      incChk.addEventListener("change", () => { showInactive = incChk.checked; draw(); });
      incLbl.appendChild(incChk);
      incLbl.appendChild(el("span", null, t("Admin_ShowInactive")));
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
            inp.type = "text";
            inp.value = m.name;
            inp.setAttribute("aria-label", t("Admin_EditMaterialName"));
            const sv = el("button", "btn btn-primary pw-btn-24", t("Btn_SaveShort"));
            sv.type = "button";
            sv.id = "pcRenameSave";
            const commit = () => {
              const nm = inp.value.trim();
              if (nm && nm !== m.name) renameMaterial(m, nm);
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
            dirty = true;
            if ($("pcSaveBtn")) $("pcSaveBtn").disabled = false;
          });
          lbl.appendChild(cb);
          lbl.appendChild(el("span", "pw-compat-name", m.name + (m.active === false ? t("Admin_ArchivedSuffix") : "")));
          r.appendChild(lbl);
          if (editable) {
            const acts = el("span", "pw-compat-acts");
            const eb = el("button", "btn-icon pw-compat-btn-xs");
            eb.type = "button";
            eb.dataset.pcEdit = String(m.id);
            eb.setAttribute("aria-label", t("Admin_Rename") + " " + m.name);
            eb.appendChild(ico("square-pen", 12));
            eb.addEventListener("click", (e) => {
              e.stopPropagation();
              editingMatId = m.id;
              draw();
              if ($("pcRenameInp")) { $("pcRenameInp").focus(); $("pcRenameInp").select(); }
            });
            const tb = el("button", "btn-icon pw-compat-btn-xs");
            tb.type = "button";
            tb.dataset.pcToggle = String(m.id);
            tb.setAttribute("aria-label", t(m.active !== false ? "Admin_DeleteOrArchive" : "Admin_Restore") + " " + m.name);
            tb.appendChild(ico(m.active !== false ? "circle-minus" : "rotate-ccw", 12));
            tb.addEventListener("click", (e) => { e.stopPropagation(); toggleMaterialActive(m); });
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
        addInp.placeholder = t("Admin_MaterialPlaceholder");
        addInp.setAttribute("aria-label", t("Admin_MaterialPlaceholder"));
        const addBtn = el("button", "btn pw-btn-26", t("Admin_AddItem"));
        addBtn.type = "button";
        addBtn.id = "pcAddMatBtn";
        const doAdd = async () => {
          const nm = addInp.value.trim();
          if (!nm) return;
          const res = await call("POST", EP.catalogCreate("materials"), { name: nm, sort_order: materials().length + 1 });
          if (handlePermError(res)) return;
          if (!res.ok) { showToast(errorText(res)); return; }
          await loadCatalogs();
          if (res.data && res.data.id) draftIds.add(res.data.id);
          dirty = true;
          showToast(t("Admin_MaterialAdded", nm));
          draw();
        };
        addBtn.addEventListener("click", (e) => { e.stopPropagation(); doAdd(); });
        addInp.addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); doAdd(); } });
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
        saveBtn.disabled = !dirty;
        saveBtn.addEventListener("click", () => saveMatrix());
        foot.appendChild(saveBtn);
      }
      wrap.appendChild(foot);
    }

    draw();
    openPopover(anchor, wrap, { minWidth: 368, focus: true });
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
  }

  async function patchPostProcess(pp, patch) {
    const res = await call("PATCH", EP.catalogItem("post-processes", pp.id), Object.assign({ expected_token: pp.read_token }, patch));
    if (handlePermError(res)) return;
    if (res.status === 409) {
      await loadCatalogs();
      const fresh = postProcesses().find((x) => x.id === pp.id);
      renderFinishesPane();
      const diffRows = [];
      if (patch.name !== undefined) diffRows.push([t("Admin_PostProcessesShort"), fresh ? fresh.name : "\u2014", patch.name]);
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
  }

  async function deleteCatalogItems(kind, items, selSet, redraw) {
    if (!items.length) return;
    const anyHard = items.some((x) => isHardDelete(x.delete_action));
    const msg = items.length === 1
      ? t(anyHard ? "Admin_DeleteHardConfirm" : "Admin_DeleteArchiveConfirm")
      : t("Office_BatchConfirm", t("Admin_DeleteOrArchive"), items.length);
    const ok = await requestConfirm({ message: msg, danger: true });
    if (!ok) return;
    let done = 0;
    for (const item of items) {
      const act = item.delete_action || "archived";
      const res = await call("DELETE", EP.catalogDelete(kind, item.id, item.read_token, act));
      if (handlePermError(res)) return;
      if (res.status === 409) {
        await loadCatalogs();
        const list = kind === "printers" ? printers() : postProcesses();
        const fresh = list.find((x) => x.id === item.id);
        redraw();
        showConflict({
          title: t("Admin_CatalogConflict"),
          rows: [[item.name, fresh ? delActionText(fresh.delete_action) : "\u2014", delActionText(act)]],
          onReapply: () => { if (fresh) deleteCatalogItems(kind, [fresh], selSet, redraw); },
          onDiscard: () => redraw()
        });
        return;
      }
      if (!res.ok) { showToast(errorText(res)); break; }
      done++;
      selSet.delete(item.id);
    }
    await loadCatalogs();
    redraw();
    if (done) showToast(t("Admin_BatchDone", done));
  }

  async function restoreCatalogItems(kind, items, selSet, redraw) {
    let done = 0;
    for (const item of items) {
      const res = await call("PATCH", EP.catalogItem(kind, item.id), { expected_token: item.read_token, active: true });
      if (handlePermError(res)) return;
      if (res.status === 409) {
        await loadCatalogs();
        const list = kind === "printers" ? printers() : postProcesses();
        const fresh = list.find((x) => x.id === item.id);
        redraw();
        showConflict({
          title: t("Admin_CatalogConflict"),
          rows: [[item.name, fresh && fresh.active ? t("Admin_StateOn") : t("Admin_StateOff"), t("Admin_StateOn")]],
          onReapply: () => { if (fresh && !fresh.active) restoreCatalogItems(kind, [fresh], selSet, redraw); },
          onDiscard: () => redraw()
        });
        return;
      }
      if (!res.ok) { showToast(errorText(res)); break; }
      done++;
      selSet.delete(item.id);
    }
    await loadCatalogs();
    redraw();
    if (done) showToast(t("Admin_RestoredDone", done));
  }

  // ---------- Render Printers & Finishes Panes ----------
  function renderPrintersPane() {
    const editable = canEditCatalog();
    const cols = [
      { key: "p_code", label: t("Admin_PrinterCode"), width: 120 },
      { key: "p_name", label: t("Admin_PrinterName"), width: 200 },
      { key: "p_width", label: t("Admin_PrinterMaxWidth"), width: 132, right: true },
      { key: "p_status", label: t("Admin_StatusCol"), width: 118 },
      { key: "p_mats", label: t("Admin_CompatibleMaterials"), width: 290 }
    ];
    const all = printers();
    const getVal = (p, k) => {
      if (k === "p_code") return p.code || "";
      if (k === "p_name") return p.name || "";
      if (k === "p_width") return String(p.max_width_mm || 0);
      if (k === "p_status") return p.active !== false ? t("Admin_StateOn") : t("Admin_StateOff");
      return materialsForPrinter(p.id).map((m) => m.name).join(", ");
    };
    const sortRef = { get: () => prSort, set: (v) => { prSort = v; } };
    renderSimpleThead($("prThead"), cols, prFilters, sortRef, all, getVal, renderPrintersPane);
    const rows = filterAndSort(all, prFilters, prSort, getVal, new Set(["p_width"]));

    const tbody = clear($("prTbody"));
    if (!rows.length) {
      const tr = el("tr", "pw-empty-row");
      const td = el("td", "pw-empty-cell", t("Admin_EmptyPrinters"));
      td.colSpan = cols.length + 1;
      tr.appendChild(td);
      tbody.appendChild(tr);
    } else {
      rows.forEach((p) => {
        const tr = el("tr", prSel.has(p.id) ? "selected" : "");
        tr.dataset.prId = String(p.id);
        tr.setAttribute("aria-selected", String(prSel.has(p.id)));
        tr.addEventListener("click", (e) => toggleRowSelect(prSel, p.id, e, renderPrintersPane));

        // Code is immutable after creation (CatalogUpdate has name, max_width_mm, active, sort_order)
        tr.appendChild(el("td", "cell-code mono", p.code || ""));

        const tdName = el("td");
        if (editable) {
          const inp = el("input", "inline-cell-input");
          inp.type = "text";
          inp.value = p.name || "";
          inp.dataset.prEdit = p.id + ":name";
          inp.setAttribute("aria-label", t("Admin_PrinterName") + " " + p.code);
          inp.addEventListener("change", () => {
            const v = inp.value.trim();
            if (!v || v === p.name) { inp.value = p.name || ""; return; }
            patchPrinter(p, { name: v });
          });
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
          inp.addEventListener("change", () => {
            const n = parseInt(inp.value, 10);
            if (!Number.isFinite(n) || n < 100 || n === p.max_width_mm) { inp.value = String(p.max_width_mm || 0); return; }
            patchPrinter(p, { max_width_mm: n });
          });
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
      inCode.setAttribute("aria-label", t("Admin_PrinterCode"));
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
      inW.placeholder = "3200";
      inW.setAttribute("aria-label", t("Admin_PrinterMaxWidth"));
      tdW.appendChild(inW);

      const submitNew = async () => {
        const code = inCode.value.trim().toUpperCase();
        const name = inName.value.trim();
        const w = parseInt(inW.value, 10) || 3200;
        if (!code || !name) { showToast(t("Admin_PrinterRequired")); return; }
        const res = await call("POST", EP.catalogCreate("printers"), { code, name, max_width_mm: w, sort_order: all.length + 1 });
        if (handlePermError(res)) return;
        if (!res.ok) { showToast(errorText(res)); return; }
        await loadCatalogs();
        renderPrintersPane();
        showToast(t("Admin_PrinterAdded", name));
      };
      [inCode, inName, inW].forEach((inp) => inp.addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); submitNew(); } }));

      trNew.appendChild(tdCode);
      trNew.appendChild(tdName);
      trNew.appendChild(tdW);
      trNew.appendChild(el("td", "cell-muted", t("Admin_StateOn")));
      trNew.appendChild(el("td", "cell-muted", "\u2014"));
      trNew.appendChild(el("td", "gh-fill-spacer"));
      tbody.appendChild(trNew);
    }

    const selList = all.filter((p) => prSel.has(p.id));
    $("prBatchBar").classList.toggle("hidden", !editable || !selList.length);
    if ($("prBatchCount")) $("prBatchCount").textContent = selList.length ? t("Batch_SelectedCountFormat", selList.length) : "";
    if ($("prBatchRestoreBtn")) $("prBatchRestoreBtn").classList.toggle("hidden", !editable || !selList.some((p) => p.active === false));
  }

  function renderFinishesPane() {
    const editable = canEditCatalog();
    const cols = [
      { key: "f_name", label: t("Admin_PostProcessesShort"), width: 320 },
      { key: "f_status", label: t("Admin_StatusCol"), width: 130 }
    ];
    const all = postProcesses();
    const getVal = (f, k) => (k === "f_name" ? f.name || "" : (f.active !== false ? t("Admin_StateOn") : t("Admin_StateOff")));
    const sortRef = { get: () => ppSort, set: (v) => { ppSort = v; } };
    renderSimpleThead($("ppThead"), cols, ppFilters, sortRef, all, getVal, renderFinishesPane);
    const rows = filterAndSort(all, ppFilters, ppSort, getVal);

    const tbody = clear($("ppTbody"));
    if (!rows.length) {
      const tr = el("tr", "pw-empty-row");
      const td = el("td", "pw-empty-cell", t("Admin_EmptyPostProcesses"));
      td.colSpan = cols.length + 1;
      tr.appendChild(td);
      tbody.appendChild(tr);
    } else {
      rows.forEach((f) => {
        const tr = el("tr", ppSel.has(f.id) ? "selected" : "");
        tr.dataset.ppId = String(f.id);
        tr.setAttribute("aria-selected", String(ppSel.has(f.id)));
        tr.addEventListener("click", (e) => toggleRowSelect(ppSel, f.id, e, renderFinishesPane));

        const tdName = el("td");
        if (editable) {
          const inp = el("input", "inline-cell-input");
          inp.type = "text";
          inp.value = f.name || "";
          inp.dataset.ppEdit = String(f.id);
          inp.setAttribute("aria-label", t("Admin_PostProcessesShort") + " " + f.name);
          inp.addEventListener("change", () => {
            const v = inp.value.trim();
            if (!v || v === f.name) { inp.value = f.name || ""; return; }
            patchPostProcess(f, { name: v });
          });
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
      inp.setAttribute("aria-label", t("Admin_PostProcessesShort"));
      inp.addEventListener("keydown", async (e) => {
        if (e.key !== "Enter") return;
        e.preventDefault();
        const nm = inp.value.trim();
        if (!nm) return;
        const res = await call("POST", EP.catalogCreate("post-processes"), { name: nm, sort_order: all.length + 1 });
        if (handlePermError(res)) return;
        if (!res.ok) { showToast(errorText(res)); return; }
        await loadCatalogs();
        renderFinishesPane();
        showToast(t("Admin_PostProcessAdded", nm));
      });
      tdName.appendChild(inp);
      trNew.appendChild(tdName);
      trNew.appendChild(el("td", "cell-muted", t("Admin_StateOn")));
      trNew.appendChild(el("td", "gh-fill-spacer"));
      tbody.appendChild(trNew);
    }

    const selList = all.filter((f) => ppSel.has(f.id));
    $("ppBatchBar").classList.toggle("hidden", !editable || !selList.length);
    if ($("ppBatchCount")) $("ppBatchCount").textContent = selList.length ? t("Batch_SelectedCountFormat", selList.length) : "";
    if ($("ppBatchRestoreBtn")) $("ppBatchRestoreBtn").classList.toggle("hidden", !editable || !selList.some((f) => f.active === false));
  }

  // ---------- System Sessions (Manager Only) ----------
  async function loadSessions() {
    if (!isManager()) return;
    const gen = ++sesGen;
    const res = await call("GET", EP.sessions);
    if (gen !== sesGen) return;
    if (handlePermError(res)) return;
    if (!res.ok) { showToast(errorText(res)); return; }
    sessions = Array.isArray(res.data.items) ? res.data.items : [];
    currentSessionId = res.data.current_session_id !== undefined ? res.data.current_session_id : null;
    activeByZone = res.data.active_by_zone || { office_lan: 0, workshop_lan: 0, external_internet: 0 };
    sessionsLoaded = true;
    catSel.forEach((id) => { if (!sessions.some((s) => s.id === id)) catSel.delete(id); });
    if (subTab === "sessions") renderSessions();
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
      { key: "s0", label: t("Admin_SessionAccount"), width: 200 },
      { key: "s1", label: t("Admin_SessionRole"), width: 145 },
      { key: "s2", label: t("Admin_SessionDevice"), width: 145 },
      { key: "s3", label: t("Col_CreatedNetworkZone"), width: 132 },
      { key: "s4", label: t("Col_LastActivityNetworkZone"), width: 132 },
      { key: "s5", label: t("Admin_SessionExpiresAt"), width: 150 }
    ];
    const getVal = (s, k) => {
      if (k === "s0") return (s.display_name || "") + " (" + (s.username || "") + ")";
      if (k === "s1") return roleText(s.role_code);
      if (k === "s2") return s.device_id || "";
      if (k === "s3") return zoneLabel(s.created_network_zone);
      if (k === "s4") return zoneLabel(s.last_network_zone);
      return fmtDateTime(s.expires_at);
    };
    const sortRef = { get: () => catSort, set: (v) => { catSort = v; } };
    renderSimpleThead($("catThead"), cols, catFilters, sortRef, sessions, getVal, renderSessions);
    const rows = filterAndSort(sessions, catFilters, catSort, getVal);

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
        const tr = el("tr", catSel.has(s.id) ? "selected" : "");
        tr.dataset.sesId = String(s.id);
        tr.setAttribute("aria-selected", String(catSel.has(s.id)));
        tr.addEventListener("click", (e) => toggleRowSelect(catSel, s.id, e, renderSessions));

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
        tr.appendChild(el("td", "num cell-muted", fmtDateTime(s.expires_at)));
        tr.appendChild(el("td", "gh-fill-spacer"));
        tbody.appendChild(tr);
      });
    }

    const revocable = sessions.filter((s) => catSel.has(s.id) && s.id !== currentSessionId);
    $("catBatchBar").classList.toggle("hidden", !catSel.size);
    if ($("catBatchCount")) $("catBatchCount").textContent = catSel.size ? t("Batch_SelectedCountFormat", catSel.size) : "";
    if ($("catBatchDelBtn")) {
      $("catBatchDelBtn").textContent = t("Admin_RevokeSession");
      $("catBatchDelBtn").disabled = !revocable.length;
      $("catBatchDelBtn").title = revocable.length ? "" : t("Admin_SessionCannotRevokeSelf");
    }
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

  async function loadRoleMapping(preserveDraft) {
    if (!isManager()) return;
    const gen = ++adGen;
    const [res, sesRes] = await Promise.all([call("GET", EP.roleMapping), call("GET", EP.sessions)]);
    if (gen !== adGen) return;
    if (handlePermError(res)) return;
    if (!res.ok) { showToast(errorText(res)); return; }
    adZoneBlocked = false;
    adDriftBlocked = false;
    setNotice("admin-zone", null);
    setNotice("admin-drift", null);
    if (sesRes.ok && sesRes.data) {
      activeByZone = sesRes.data.active_by_zone || activeByZone;
      const curId = sesRes.data.current_session_id;
      const cur = (sesRes.data.items || []).find((s) => s.id === curId);
      const stale = Boolean(cur && cur.created_at && Date.now() - Number(cur.created_at) > 15 * 60 * 1000);
      setNotice("admin-session-age", stale ? { tab: "catalog", text: t("Admin_AdSessionAgeWarn") } : null);
    }
    adRevision = res.data.revision || "";
    adSaved = hydrateEntries(res.data.entries || []);
    if (!preserveDraft) {
      adDraft = hydrateEntries(res.data.entries || []);
      adDirty = false;
    }
    adLoaded = true;
    if (subTab === "ad_mapping") renderAdMapping();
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
    let confirmMsg = t("Admin_AdSaveConfirmLabelOnly");
    if (permDelta) {
      const sesRes = await call("GET", EP.sessions);
      const zones = (sesRes.ok && sesRes.data && sesRes.data.active_by_zone) || activeByZone;
      activeByZone = zones;
      confirmMsg = t("Admin_AdSaveConfirmZones", zones.office_lan || 0, zones.workshop_lan || 0, zones.external_internet || 0);
    }
    const ok = await requestConfirm({ message: confirmMsg, danger: permDelta });
    if (!ok) return;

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
        onReapply: () => saveRoleMapping(),
        onDiscard: () => { adDraft = hydrateEntries(stripKeys(adSaved)); adDirty = false; renderAdMapping(); }
      });
      return;
    }
    if (!res.ok) { showToast(errorText(res)); return; }

    adRevision = res.data.revision || adRevision;
    adSaved = hydrateEntries(res.data.entries || []);
    adDraft = hydrateEntries(res.data.entries || []);
    adDirty = false;
    clearConflict();
    // When reauth_required is true, the host/SSE delivers a single session_revoked transition; do not toast or retry.
    if (!res.data.reauth_required) showToast(t("Admin_AdSavedLabelOnly"));
    renderAdMapping();
  }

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

  function renderAdMapping() {
    $("catZoneBar").classList.add("hidden");
    if (!isManager()) { renderManagerOnly(); return; }
    const disabled = adZoneBlocked || adDriftBlocked || permLost;
    const cols = [
      { key: "a0", label: t("Admin_AdSidCol"), width: 255 },
      { key: "a1", label: t("Admin_AdKindCol"), width: 122 },
      { key: "a2", label: t("Admin_AdRoleCol"), width: 168 },
      { key: "a3", label: t("Admin_AdDisplayCol"), width: 235 }
    ];
    const getVal = (m, k) => (k === "a0" ? m.sid : k === "a1" ? kindText(m.kind) : k === "a2" ? roleText(m.role) : m.display_name_snapshot || "");
    const sortRef = { get: () => catSort, set: (v) => { catSort = v; } };
    renderSimpleThead($("catThead"), cols, catFilters, sortRef, adDraft, getVal, renderAdMapping);
    const rows = filterAndSort(adDraft, catFilters, catSort, getVal);

    const kindOpts = [{ value: "group", label: t("Admin_AdKindGroup") }, { value: "user", label: t("Admin_AdKindUser") }];
    const roleOpts = [{ value: "manager", label: t("Role_manager") }, { value: "coordinator", label: t("Role_coordinator") }, { value: "operator", label: t("Role_operator") }];

    const tbody = clear($("catTbody"));
    if (!rows.length && disabled) {
      const tr = el("tr", "pw-empty-row");
      const td = el("td", "pw-empty-cell", t(adZoneBlocked ? "Admin_AdOfficeLanRequired" : "Admin_AdEmpty"));
      td.colSpan = cols.length + 1;
      tr.appendChild(td);
      tbody.appendChild(tr);
    } else {
      rows.forEach((m) => {
        const tr = el("tr", catSel.has(m._k) ? "selected" : "");
        tr.dataset.adKey = m._k;
        tr.setAttribute("aria-selected", String(catSel.has(m._k)));
        tr.addEventListener("click", (e) => toggleRowSelect(catSel, m._k, e, renderAdMapping));

        const tdSid = el("td");
        const inSid = el("input", "inline-cell-input mono");
        inSid.type = "text";
        inSid.value = m.sid;
        inSid.disabled = disabled;
        inSid.dataset.adEdit = m._k + ":sid";
        inSid.setAttribute("aria-label", t("Admin_AdSidCol"));
        inSid.addEventListener("change", () => {
          const v = inSid.value.trim();
          if (!SID_RE.test(v)) { showToast(t("Admin_AdInvalidSid")); inSid.value = m.sid; return; }
          if (adDraft.some((x) => x !== m && x.sid.toUpperCase() === v.toUpperCase())) { showToast(t("Admin_AdDuplicateSid")); inSid.value = m.sid; return; }
          if (isBroadSid(v)) { showToast(t("Admin_AdBroadSid", v)); inSid.value = m.sid; return; }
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
            if (val === m.kind) return;
            m.kind = val;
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
            if (val === m.role) return;
            if (m.role === "manager" && val !== "manager" && adDraft.filter((x) => x.role === "manager").length <= 1) {
              showToast(t("Admin_AdNeedManager"));
              return;
            }
            m.role = val;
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
        inDisp.disabled = disabled;
        inDisp.dataset.adEdit = m._k + ":display";
        inDisp.setAttribute("aria-label", t("Admin_AdDisplayCol"));
        inDisp.addEventListener("change", () => {
          const v = inDisp.value.trim();
          if (!isValidDisplayName(v)) { showToast(t("Admin_AdDisplayTooLong")); inDisp.value = m.display_name_snapshot || ""; return; }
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
      const kSpan = el("span", null, kindText(adNewKind));
      const kv = el("span", "pw-cell-pick-val");
      kv.appendChild(kSpan);
      const ki = el("span", "pw-cell-pick-ico");
      ki.appendChild(ico("chevron-down", 12));
      pkK.appendChild(kv);
      pkK.appendChild(ki);
      pkK.addEventListener("click", (e) => {
        e.stopPropagation();
        openAdPick(pkK, kindOpts, adNewKind, (v, l) => { adNewKind = v; kSpan.textContent = l; });
      });
      tdKind.appendChild(pkK);

      const tdRole = el("td");
      const pkR = el("button", "pw-cell-pick");
      pkR.type = "button";
      pkR.id = "adNewRole";
      pkR.dataset.popTrigger = "1";
      pkR.setAttribute("aria-label", t("Admin_AdRoleCol"));
      const rSpan = el("span", null, roleText(adNewRole));
      const rv = el("span", "pw-cell-pick-val");
      rv.appendChild(rSpan);
      const ri = el("span", "pw-cell-pick-ico");
      ri.appendChild(ico("chevron-down", 12));
      pkR.appendChild(rv);
      pkR.appendChild(ri);
      pkR.addEventListener("click", (e) => {
        e.stopPropagation();
        openAdPick(pkR, roleOpts, adNewRole, (v, l) => { adNewRole = v; rSpan.textContent = l; });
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

    $("catBatchBar").classList.toggle("hidden", disabled || !catSel.size);
    if ($("catBatchCount")) $("catBatchCount").textContent = catSel.size ? t("Batch_SelectedCountFormat", catSel.size) : "";
    if ($("catBatchDelBtn")) {
      $("catBatchDelBtn").textContent = t("Admin_DeleteOrArchive");
      $("catBatchDelBtn").disabled = false;
      $("catBatchDelBtn").title = "";
    }
    renderAdSaveBar();
  }

  function renderAdSaveBar() {
    const bar = $("adMappingSaveBar");
    if (!bar) return;
    const show = subTab === "ad_mapping" && isManager() && !adZoneBlocked && !adDriftBlocked && adDirty;
    bar.classList.toggle("hidden", !show);
    clear(bar);
    if (!show) return;
    bar.appendChild(el("span", "ad-save-hint", t("Admin_AdUnsavedHint")));
    const grp = el("div", "toolbar-group");
    const disc = el("button", "btn", t("Admin_AdDiscard"));
    disc.type = "button";
    disc.id = "adDiscardBtn";
    disc.addEventListener("click", () => {
      adDraft = hydrateEntries(stripKeys(adSaved));
      adDirty = false;
      clearConflict();
      renderAdMapping();
    });
    const save = el("button", "btn btn-primary", t("Admin_AdSave"));
    save.type = "button";
    save.id = "adSaveBtn";
    save.addEventListener("click", saveRoleMapping);
    grp.appendChild(disc);
    grp.appendChild(save);
    bar.appendChild(grp);
  }

  function renderManagerOnly() {
    clear($("catThead"));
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
  $("prBatchRestoreBtn").addEventListener("click", () => restoreCatalogItems("printers", printers().filter((p) => prSel.has(p.id) && p.active === false), prSel, renderPrintersPane));
  $("prBatchClearBtn").addEventListener("click", () => { prSel.clear(); renderPrintersPane(); });

  $("ppBatchDelBtn").addEventListener("click", () => deleteCatalogItems("post-processes", postProcesses().filter((f) => ppSel.has(f.id)), ppSel, renderFinishesPane));
  $("ppBatchRestoreBtn").addEventListener("click", () => restoreCatalogItems("post-processes", postProcesses().filter((f) => ppSel.has(f.id) && f.active === false), ppSel, renderFinishesPane));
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
        showToast(t("Admin_SessionRevokedCount", 1));
      } else {
        const res = await call("POST", EP.batchRevoke, { session_ids: rev.map((s) => s.id) });
        if (handlePermError(res)) return;
        if (!res.ok) { showToast(errorText(res)); return; }
        const n = (res.data && Array.isArray(res.data.succeeded)) ? res.data.succeeded.length : rev.length;
        catSel.clear();
        showToast(t("Admin_SessionRevokedCount", n));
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
    const wrap = $("catSplitView");
    const pr = $("catPrintersPane");
    if (!wrap || !pr) return;
    pr.style.setProperty("flex", String(splitRatio) + " 1 0");
    const pp = $("catFinishesPane");
    if (pp) pp.style.setProperty("flex", String(Math.max(0.1, 1 - splitRatio)) + " 1 0");
  }
  function initCatSplitter() {
    const spl = $("catRowSplitter");
    const wrap = $("catSplitView");
    if (!spl || !wrap) return;
    const applyRatio = (r) => {
      splitRatio = Math.max(0.2, Math.min(0.8, Number(r.toFixed(3))));
      syncCatSplit();
      saveLayoutPart("catalog-layout", () => ({ patch: { catalog_layout: { split_dir: "vertical", top_size: Math.round(splitRatio * 100) } } }));
    };
    spl.addEventListener("keydown", (e) => {
      const step = e.shiftKey ? 0.08 : 0.03;
      if (e.key === "ArrowDown") applyRatio(splitRatio + step);
      else if (e.key === "ArrowUp") applyRatio(splitRatio - step);
      else if (e.key === "Home") applyRatio(0.2);
      else if (e.key === "End") applyRatio(0.8);
      else return;
      e.preventDefault();
    });
    spl.addEventListener("mousedown", (e) => {
      if (e.button !== 0) return;
      e.preventDefault();
      const total = wrap.clientHeight || 500;
      const startY = e.clientY;
      const startPx = splitRatio * total;
      spl.classList.add("dragging");
      const move = (ev) => applyRatio((startPx + (ev.clientY - startY)) / total);
      const up = () => {
        spl.classList.remove("dragging");
        document.removeEventListener("mousemove", move);
        document.removeEventListener("mouseup", up);
      };
      document.addEventListener("mousemove", move);
      document.addEventListener("mouseup", up);
    });
  }

  function render() {
    const isSplit = subTab === "catalogs";
    $("catSplitView").classList.toggle("hidden", !isSplit);
    $("catTableWrap").classList.toggle("hidden", isSplit);
    if (isSplit) {
      $("catZoneBar").classList.add("hidden");
      $("catBatchBar").classList.add("hidden");
      $("adMappingSaveBar").classList.add("hidden");
      syncCatSplit();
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
    Object.keys(catFilters).forEach((k) => delete catFilters[k]);
    catSort = null;
    clearConflict();
    if (subTab !== "ad_mapping") setNotice("admin-session-age", null);
    if (subTab === "catalogs") {
      if (!store.catalogs) loadCatalogs().then(render); else render();
    } else if (subTab === "sessions") {
      render();
      if (isManager()) loadSessions();
    } else if (subTab === "ad_mapping") {
      render();
      if (isManager()) loadRoleMapping(adDirty);
    }
  }

  function applyLayout(data) {
    const cl = data && data.catalog_layout;
    if (cl && Number.isFinite(cl.top_size) && cl.top_size >= 20 && cl.top_size <= 80) {
      splitRatio = cl.top_size / 100;
      syncCatSplit();
    }
  }

  store.on("catalog.updated", () => {
    if (subTab === "catalogs") loadCatalogs().then(render);
  });
  store.on("layout", applyLayout);
  store.on("reconnected", () => {
    if (subTab === "catalogs") loadCatalogs().then(render);
    else if (subTab === "sessions" && sessionsLoaded) loadSessions();
    else if (subTab === "ad_mapping" && adLoaded) loadRoleMapping(adDirty);
  });
  store.on("session-end", () => {
    sesGen++;
    adGen++;
    sessions = [];
    adSaved = [];
    adDraft = [];
    adDirty = false;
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
      else if (!store.catalogs && subTab === "catalogs") loadCatalogs().then(render);
      else if (subTab === "sessions" && !sessionsLoaded && isManager()) { render(); loadSessions(); }
      else if (subTab === "ad_mapping" && !adLoaded && isManager()) { render(); loadRoleMapping(adDirty); }
      else render();
    },
    setSubTab,
    reload: async () => {
      if (subTab === "catalogs") { await loadCatalogs(); render(); }
      else if (subTab === "sessions") await loadSessions();
      else if (subTab === "ad_mapping") await loadRoleMapping(adDirty);
    },
    onCatalogUpdated: async () => {
      await loadCatalogs();
      if (subTab === "catalogs") render();
    },
    applyLayout,
    dirty: () => adDirty
  };
}
