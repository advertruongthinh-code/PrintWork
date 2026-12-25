// "Chi tiet lenh": preview + SMB open on top, Info / History tabs below, footer actions with reason codes.
// Each selection loads GET /local/api/orders/{id}; a response is applied only while id, session and request generation still match.
import { API, $, t, el, ico, clear, call, errorText, store, badge, fmtDate, fmtDateTime, fmtAreaUnit, isOverdue } from "../core/store.js";
import { requestConfirm, showToast, REASON_LABEL } from "../core/confirm-modal.js";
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

export function initInspector(app) {
  let ids = [];
  let detail = null;
  let tab = "info";
  let reqGen = 0;
  let sessionGen = 0;
  const head = $("rpHeaderTitle");
  const body = $("rpContent");

  const rowById = (id) => store.rows.find((r) => r.id === id);

  function showFor(nextIds, opts) {
    const o = opts || {};
    ids = (nextIds || []).slice();
    if (ids.length === 1) {
      if (!detail || detail.order.id !== ids[0] || o.force) load(ids[0]);
      else render();
    } else {
      reqGen++;
      detail = null;
      render();
    }
  }

  async function load(id) {
    const gen = ++reqGen;
    const sess = sessionGen;
    detail = null;
    render();
    const res = await call("GET", API.order(id));
    if (gen !== reqGen || sess !== sessionGen || ids.length !== 1 || ids[0] !== id) return;
    if (res.ok && res.data.order) {
      detail = res.data;
      render();
      markSeen();
    } else {
      detail = null;
      if (res.status === 403 || res.status === 404) ids = [];
      else showToast(errorText(res));
      render();
    }
  }

  // Seen mark only when the assignee opens the detail of the version shown (spec item 12); hover or prefetch never writes.
  function markSeen() {
    const ord = detail.order;
    if (!store.user || ord.status !== "pending" || !ord.published_at || ord.seen_at) return;
    if (ord.performer_username !== store.user.username) return;
    call("POST", API.orderAction(ord.id, "seen"), { expected_file_version: ord.file_version });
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

  function preview(row, ord) {
    const box = el("div", "rp-preview-box");
    box.id = "rpPreviewBox";
    const ext = String(ord.file_rel_path || "x.tif").split(".").pop().toUpperCase();
    box.dataset.tip = t("Office_OpenFileExt", ext);
    const w = Number(ord.width_mm) || 1000;
    const h = Number(ord.height_mm) || 1000;
    const ratio = w / Math.max(1, h);
    const artW = ratio >= 1 ? Math.min(252, Math.max(132, 118 * Math.min(ratio, 2.2))) : Math.max(82, 112 * ratio);
    const artH = ratio >= 1 ? Math.max(66, Math.min(118, artW / ratio)) : 114;
    const svg = svgEl("svg", { width: "100%", height: "100%", viewBox: "0 0 320 152", preserveAspectRatio: "xMidYMid meet", class: "pw-block" });
    svg.appendChild(svgEl("rect", { x: 0, y: 0, width: 320, height: 152, fill: "var(--bg-subtle)" }));
    const g = svgEl("g", { transform: "translate(" + ((320 - artW) / 2).toFixed(1) + ", " + ((152 - artH) / 2).toFixed(1) + ")" });
    g.appendChild(svgEl("rect", { x: 0, y: 0, width: artW.toFixed(1), height: artH.toFixed(1), rx: 3, fill: "var(--bg-canvas)", stroke: "var(--border-control)", "stroke-width": 1 }));
    g.appendChild(svgEl("rect", { x: 6, y: 6, width: (artW - 12).toFixed(1), height: Math.max(18, artH - 12).toFixed(1), rx: 2, fill: "var(--sel-bg)", stroke: "var(--focus-blue)", "stroke-opacity": 0.35, "stroke-dasharray": "3 2" }));
    const t1 = svgEl("text", { x: (artW / 2).toFixed(1), y: (artH / 2 - 4).toFixed(1), "text-anchor": "middle", fill: "var(--ink-primary)", "font-size": 12, "font-weight": 650 });
    t1.textContent = String(row.customer || row.code).slice(0, 24);
    const t2 = svgEl("text", { x: (artW / 2).toFixed(1), y: (artH / 2 + 14).toFixed(1), "text-anchor": "middle", fill: "var(--ink-secondary)", "font-size": 11, "font-family": "var(--font-mono)" });
    t2.textContent = (row.dims || "") + (row.qty ? " \u00b7 SL " + row.qty : "");
    g.appendChild(t1);
    g.appendChild(t2);
    svg.appendChild(g);
    box.appendChild(svg);
    box.appendChild(el("span", "mono pw-ext-tag", ext));
    return box;
  }

  function fileBlock(row, ord) {
    const block = el("div", "rp-file-block");
    block.appendChild(preview(row, ord));
    const sync = el("div", "rp-sync-row");
    [["DS923+", row.ds923], ["DS918+", row.ds918]].forEach(([name, v]) => {
      const b = el("span", "badge " + (v === "ready" ? "badge-done" : v === "syncing" ? "badge-sync" : "badge-draft"));
      b.appendChild(el("span", "badge-dot"));
      b.appendChild(el("span", null, name + ": " + nasLabel(v)));
      sync.appendChild(b);
    });
    block.appendChild(sync);
    const fileRow = el("div", "rp-file-row");
    const path = el("span", "rp-path-input pw-path-static", ord.file_rel_path || "\u2014");
    path.title = ord.file_rel_path || "";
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
    open.addEventListener("click", () => smbOpen(ord));
    fileRow.appendChild(open);
    block.appendChild(fileRow);
    return block;
  }

  async function smbOpen(ord) {
    const res = await call("POST", API.smbOpen, { order_id: ord.id, file_version: ord.file_version });
    if (!res.ok) showToast(errorText(res));
  }

  function propRow(labelKey, value, cls) {
    const r = el("div", "prop-row");
    r.appendChild(el("span", "prop-label", t(labelKey)));
    r.appendChild(el("span", "prop-val-static " + (cls || ""), value));
    return r;
  }

  function infoBody(row, ord) {
    const b = el("div", "rp-body");
    const hero = el("div", "rp-hero-row");
    hero.appendChild(el("span", "pw-rp-hero", row.customer || ""));
    hero.appendChild(el("span", "num pw-rp-area", row.area ? row.area + " m\u00b2" : ""));
    b.appendChild(hero);
    b.appendChild(propRow("Office_Col_Due", row.due || t("DeliveryPicker_Unscheduled"), "num" + (isOverdue(row, store.todayIso) ? " pw-danger" : "")));
    b.appendChild(propRow("Col_ReceivedDate", ord.received_date ? fmtDate(ord.received_date) : "\u2014", "num pw-muted"));
    if (row.status === "done") b.appendChild(propRow("Col_DoneAt", row.doneAt || "\u2014", "num"));
    b.appendChild(el("div", "rp-section-sep"));
    b.appendChild(propRow("Col_Printer", row.printer || "\u2014"));
    b.appendChild(propRow("Col_Material", row.material || "\u2014"));
    b.appendChild(propRow("Office_DimsQty", (row.dims || "\u2014") + (row.qty ? " \u00b7 SL " + row.qty : ""), "num"));
    const pp = el("div", "prop-row pw-align-start");
    pp.appendChild(el("span", "prop-label pw-pt4", t("Col_PostProcesses")));
    const chips = el("div", "pp-chips");
    if (row.finishes && row.finishes.length) row.finishes.forEach((f) => { const c = el("button", "pp-chip active ro", f); c.type = "button"; c.disabled = true; chips.appendChild(c); });
    else chips.appendChild(el("span", "prop-val-static pw-muted", t("Office_None")));
    pp.appendChild(chips);
    b.appendChild(pp);
    b.appendChild(el("div", "rp-section-sep"));
    b.appendChild(propRow("Col_Performer", row.performer || "\u2014"));
    b.appendChild(propRow("Office_Col_Assignee", row.assignee || "\u2014", "pw-muted"));
    if (store.user && store.user.role === "manager") b.appendChild(propRow("Office_ZoneShort", zoneLabel(row.zone), "pw-zone"));
    const note = propRow("Detail_Notes", row.note || "\u2014", "pw-wrap");
    note.classList.add("pw-align-start");
    b.appendChild(note);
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

  function footer(row, ord) {
    const p = allowed(row.status, store.user ? store.user.role : "");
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
      const ok = await requestConfirm({ message: t("Office_ConfirmAction", t(labelKey), row.code), danger: opts.danger, reasonGroup: opts.group, requireReason: Boolean(opts.reason) });
      if (!ok) return;
      const res = action === "delete"
        ? await call("DELETE", API.orderDelete(ord.id) + "?expected_revision=" + encodeURIComponent(ord.revision))
        : await call("POST", API.orderAction(ord.id, action), { expected_revision: ord.revision, expected_file_version: ord.file_version, reason_code: ok.reason_code, reason_text: ok.reason_text });
      if (!res.ok) { showToast(errorText(res)); return; }
      showToast(t("Office_ActionDone", t(labelKey), row.code));
      app.views.orders.reload();
      showFor([ord.id], { force: true });
    };
    if (p.publish) mk("btn-primary", "send-16", "Btn_Publish", act("publish", "Btn_Publish", {}));
    if (p.complete) mk("btn-success-ghost sec", "check", "Btn_Complete", act("complete", "Btn_Complete", { group: "complete", reason: p.completeReason }));
    if (p.reopen) mk("sec", "reopen-16", "Btn_Reopen", act("reopen", "Btn_Reopen", { group: "reopen", reason: p.reopenReason }));
    if (p.cancel) mk("btn-danger-ghost sec", "cancel-16", "Btn_CancelOrder", act("cancel", "Btn_CancelOrder", { danger: true, group: "cancel_delete", reason: p.cancelReason }));
    if (p.deleteDraft) mkIcon("trash-16", "Office_DeleteDraft", act("delete", "Office_DeleteDraft", { danger: true }));
    if (p.softDelete) mkIcon("trash-16", "Btn_SoftDelete", act("soft-delete", "Btn_SoftDelete", { danger: true, group: "cancel_delete", reason: p.delReason }));
    line.appendChild(acts);
    f.appendChild(line);
    f.classList.toggle("hidden", !acts.childNodes.length);
    return f;
  }

  function render() {
    if (ids.length >= 2) { renderMulti(); return; }
    const row = ids.length === 1 ? rowById(ids[0]) : null;
    if (!row) { renderEmpty(); return; }
    clear(head);
    head.appendChild(el("span", "rp-code num", row.code));
    head.appendChild(el("span", "cell-ver num", row.version_sort > 0 ? "v" + row.version_sort : "\u2014"));
    head.appendChild(badge(row.status));
    clear(body);
    if (!detail) {
      body.appendChild(el("div", "pw-empty-state", t("Office_Loading")));
      return;
    }
    const ord = detail.order;
    body.appendChild(fileBlock(row, ord));
    const bar = el("div", "rp-tabs-bar");
    const list = el("div", "rp-tabs-list");
    list.setAttribute("role", "tablist");
    list.setAttribute("aria-label", t("Panel_DetailTitle"));
    [["info", "Office_TabInfo"], ["history", "Office_TabHistory"]].forEach(([k, labelKey]) => {
      const b = el("button", "rp-tab-btn" + (tab === k ? " active" : ""));
      b.type = "button";
      b.setAttribute("role", "tab");
      b.setAttribute("aria-selected", String(tab === k));
      if (tab === k) b.dataset.active = "";
      b.dataset.rpTab = k;
      b.appendChild(el("span", null, t(labelKey)));
      if (k === "history") b.appendChild(el("span", "rp-tab-cnt num", String((detail.file_versions || []).length + (detail.events || []).length)));
      b.addEventListener("click", () => { tab = k; render(); });
      list.appendChild(b);
    });
    bar.appendChild(list);
    body.appendChild(bar);
    body.appendChild(tab === "history" ? historyBody() : infoBody(row, ord));
    body.appendChild(footer(row, ord));
  }

  // Double-click pins the inspector (spec item 13).
  $("rightPanel").addEventListener("dblclick", (e) => { if (!e.target.closest("button, input, textarea")) app.pinInspector(); });
  store.on("rows", () => { if (ids.length) render(); });

  return {
    showFor,
    // Event touched these IDs (null = reconnect); refresh or drop the open detail.
    touched(changed, deleted) {
      if (ids.length !== 1) return;
      if (changed && changed.map(String).indexOf(String(ids[0])) < 0) return;
      if (deleted) { reqGen++; detail = null; ids = []; render(); return; }
      load(ids[0]);
    },
    resetSession() { sessionGen++; reqGen++; detail = null; ids = []; render(); }
  };
}
