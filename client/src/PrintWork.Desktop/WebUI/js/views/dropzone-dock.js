// "Khay nhap file in": 164 px bottom tray, pinned or hover-peek, multi-select, remove, batch draft from selection.
import { API, $, t, el, clear, call, errorText, store, setTray, loadDropzone, isoFromMs, time12, fmtShort } from "../core/store.js";
import { showToast, requestConfirm } from "../core/confirm-modal.js";
import { setNotice } from "../core/notice-bar.js";
import { animateFlip } from "../core/flip.js";

const STATE_LABEL = {
  ready: () => t("Dropzone_ready"),
  writing: () => t("Dropzone_writing"),
  attached: () => t("Dropzone_attached"),
  stale_gt_7d: () => t("Dropzone_stale_gt_7d"),
  missing: () => t("Dropzone_missing")
};

const MAX_FILES = 100; // per request, as the server

// Why Core or the server kept a picked file out of the tray.
const REFUSED = {
  directory_not_allowed: () => t("Office_PickWhy_directory_not_allowed"),
  outside_xuat_file: () => t("Office_PickWhy_outside_xuat_file"),
  forbidden_system_segment: () => t("Office_PickWhy_forbidden_system_segment"),
  unsupported_extension: () => t("Office_PickWhy_unsupported_extension"),
  not_found: () => t("Office_PickWhy_not_found")
};

export function initDropzone(app) {
  const { layout, syncDocks } = app;
  const sel = new Set();
  let anchor = null;
  let preselected = false;
  let hideTimer = 0;
  const drawer = $("dropzoneDrawer");
  const btn = $("toggleDropzoneBtn");

  const baseName = (p) => String(p || "").split(/[\\/]/).pop();

  // The server refuses the whole batch for one file that cannot become a draft.
  const usable = () => store.dropzone.filter((f) => sel.has(f.rel_path) && (f.state === "ready" || f.state === "stale_gt_7d")).map((f) => f.rel_path);
  function render() {
    const items = store.dropzone;
    const live = new Set(items.map((f) => f.rel_path));
    sel.forEach((p) => { if (!live.has(p)) sel.delete(p); });
    // The mockup opens with the first ready file selected; only the first load does this.
    if (!preselected && items.length) {
      preselected = true;
      const first = items.find((f) => f.state === "ready");
      if (first && !sel.size) { sel.add(first.rel_path); anchor = first.rel_path; }
    }
    $("dzCount").textContent = String(items.length);
    const badgeEl = $("dzBtnCount");
    badgeEl.textContent = String(items.length);
    badgeEl.classList.toggle("hidden", items.length <= 0);
    $("dzIcoWrap").classList.toggle("has-badge", items.length > 0);
    const nb = $("newOrderBadge");
    const drafts = usable().length;
    nb.textContent = String(drafts);
    nb.classList.toggle("hidden", !drafts);
    $("newOrderIcoWrap").classList.toggle("has-badge", drafts > 0);
    $("dzDeleteBtn").disabled = sel.size === 0;
    $("newOrderBtn").dataset.tip = drafts ? t("Office_CreateDraftsFromTray", drafts) : t("Office_CreateDraftTip");
    const list = clear($("dzList"));
    list.removeAttribute("aria-activedescendant");
    if (!items.length) {
      list.appendChild(el("div", "dz-empty pw-dz-empty", t("Office_EmptyTray")));
      return;
    }
    items.forEach((f, i) => {
      const item = el("div", "dz-item" + (sel.has(f.rel_path) ? " selected" : ""));
      item.dataset.dz = item.dataset.flipKey = f.rel_path;
      item.title = f.rel_path;
      item.id = "dzItem" + i;
      item.setAttribute("role", "option");
      item.setAttribute("aria-selected", String(sel.has(f.rel_path)));
      if (f.rel_path === anchor) { item.classList.add("is-anchor"); list.setAttribute("aria-activedescendant", item.id); }
      item.appendChild(el("div", "pw-dz-name", baseName(f.rel_path)));
      const meta = el("div", "pw-dz-meta");
      meta.appendChild(el("span", null, (STATE_LABEL[f.state] || STATE_LABEL.ready)()));
      // Mockup: time for files from today, dd/MM otherwise.
      meta.appendChild(el("span", "num", f.modified_at ? (isoFromMs(f.modified_at) === store.todayIso ? time12(f.modified_at) : fmtShort(isoFromMs(f.modified_at))) : ""));
      item.appendChild(meta);
      list.appendChild(item);
    });
  }

  // The answer to the dialog or to a drop on this window: its files are picked and told. The tray is shared, so files of others are only drawn.
  function received({ added = [], items }) {
    if (!added.length) { setTray(items); return; }
    animateFlip(listEl, () => {
      added.forEach((p) => sel.add(p));
      setTray(items);
    });
    btn.classList.add("dz-drop-success");
    setTimeout(() => btn.classList.remove("dz-drop-success"), 700);
    showToast(t("Office_FilesReceived", added.length));
  }

  // Dragging a box over the tray picks the files it touches (mockup: from 6 px on).
  function startMarquee(e) {
    const box = $("marqueeBox");
    let active = false;
    const onMove = (ev) => {
      if (!active && Math.hypot(ev.clientX - e.clientX, ev.clientY - e.clientY) < 6) return;
      active = true;
      const [x, y] = [Math.min(e.clientX, ev.clientX), Math.min(e.clientY, ev.clientY)];
      const [w, h] = [Math.abs(ev.clientX - e.clientX), Math.abs(ev.clientY - e.clientY)];
      Object.entries({ display: "block", left: x + "px", top: y + "px", width: w + "px", height: h + "px" }).forEach(([k, v]) => box.style.setProperty(k, v));
      const hit = Array.from(listEl.querySelectorAll(".dz-item")).filter((n) => {
        const r = n.getBoundingClientRect();
        return r.right >= x && r.left <= x + w && r.bottom >= y && r.top <= y + h;
      }).map((n) => n.dataset.dz);
      if (hit.length === sel.size && hit.every((p) => sel.has(p))) return;
      sel.clear();
      hit.forEach((p) => sel.add(p));
      render();
    };
    const onUp = () => {
      document.removeEventListener("mousemove", onMove);
      document.removeEventListener("mouseup", onUp);
      if (active) box.style.setProperty("display", "none");
    };
    document.addEventListener("mousemove", onMove);
    document.addEventListener("mouseup", onUp);
  }

  $("dzList").addEventListener("mousedown", (e) => {
    const item = e.target.closest(".dz-item");
    if (e.button !== 0) return;
    startMarquee(e);
    if (!item) { sel.clear(); render(); return; }
    const id = item.dataset.dz;
    const order = store.dropzone.map((f) => f.rel_path);
    if (e.shiftKey && anchor && order.indexOf(anchor) >= 0) {
      const a = order.indexOf(anchor);
      const b = order.indexOf(id);
      if (!e.ctrlKey && !e.metaKey) sel.clear();
      order.slice(Math.min(a, b), Math.max(a, b) + 1).forEach((p) => sel.add(p));
    } else if (e.ctrlKey || e.metaKey) {
      if (sel.has(id)) sel.delete(id); else sel.add(id);
      anchor = id;
    } else {
      sel.clear();
      sel.add(id);
      anchor = id;
    }
    render();
  });
  // The list is one tab stop: arrows move, Shift extends, Space toggles, Ctrl+A selects all, Esc clears, Del removes.
  const listEl = $("dzList");
  listEl.tabIndex = 0;
  listEl.setAttribute("role", "listbox");
  listEl.setAttribute("aria-multiselectable", "true");
  listEl.setAttribute("aria-label", t("Office_DropzoneTitle"));
  drawer.removeAttribute("tabindex");
  drawer.setAttribute("aria-label", t("Office_DropzoneTitle"));
  drawer.addEventListener("keydown", (e) => {
    const order = store.dropzone.map((f) => f.rel_path);
    const by = { ArrowRight: 1, ArrowDown: 1, ArrowLeft: -1, ArrowUp: -1 }[e.key];
    if (e.key === "Delete") removeSelected();
    else if (e.target !== listEl) return;
    else if (e.key.toLowerCase() === "a" && (e.ctrlKey || e.metaKey)) { order.forEach((p) => sel.add(p)); render(); }
    else if (e.key === "Escape") { sel.clear(); render(); }
    else if (e.key === " " && anchor) { if (sel.has(anchor)) sel.delete(anchor); else sel.add(anchor); render(); }
    else if (by && order.length) {
      anchor = order[Math.max(0, Math.min(order.length - 1, order.indexOf(anchor) + by))];
      if (!e.shiftKey) sel.clear();
      sel.add(anchor);
      render();
      const n = listEl.querySelector(".is-anchor");
      if (n) n.scrollIntoView({ block: "nearest" });
    } else return;
    e.preventDefault();
    e.stopPropagation();
  });

  async function removeSelected() {
    if (!sel.size) return;
    const paths = Array.from(sel);
    if (paths.length > 5 && !(await requestConfirm({ message: t("Office_RemoveFilesConfirm", paths.length), danger: true }))) return;
    let removed = 0;
    for (let i = 0; i < paths.length; i += MAX_FILES) {
      const part = paths.slice(i, i + MAX_FILES);
      const res = await call("POST", API.dropzoneRemove, { rel_paths: part });
      if (!res.ok) { showToast((removed ? t("Office_FilesRemoved", removed) + ". " : "") + errorText(res)); return; }
      part.forEach((p) => sel.delete(p));
      if (Array.isArray(res.data.items)) setTray(res.data.items); else await loadDropzone();
      // Files attached to a draft stay in the tray (skipped_attached).
      removed += Array.isArray(res.data.removed) ? res.data.removed.length : part.length;
    }
    showToast(removed ? t("Office_FilesRemoved", removed) : t("Dropzone_attached"));
  }
  $("dzDeleteBtn").addEventListener("click", removeSelected);

  // Native OpenFileDialog through Core (spec section 4); WebView2 drops arrive from the host with full UNC paths.
  let picking = false; // the dialog is open: a second one would stack behind it
  async function pick() {
    if (picking) return;
    picking = true;
    const res = await call("POST", API.dropzonePick);
    picking = false;
    if (!res.ok) { showToast(errorText(res)); return; }
    if (Array.isArray(res.data.items)) received(res.data);
    const refused = res.data.rejected || [];
    setNotice("tray", refused.length ? {
      tab: "orders", danger: true, text: t("Office_PickRejected", refused.length),
      detail: refused.map((f) => baseName(f.rel_path) + ": " + (REFUSED[f.reason] || (() => t("Office_PickWhy_invalid_path")))()).join(" \u00b7 "),
      actions: [[t("Btn_Close"), () => setNotice("tray", null)]]
    } : null);
  }
  $("dzPickBtn").addEventListener("click", pick);
  $("dzList").addEventListener("dblclick", (e) => { if (!e.target.closest(".dz-item")) pick(); });

  const draftBtn = $("newOrderBtn");
  let drafting = false; // a second click would ask for the same drafts again; a disabled button would drop the keyboard focus
  // The first click empties the pick, so the rest of a double click or a held Enter would add empty drafts.
  draftBtn.addEventListener("keydown", (e) => { if (e.repeat) e.preventDefault(); });
  draftBtn.addEventListener("click", async (e) => {
    if (drafting || e.detail > 1) return;
    const empty = !sel.size;
    let paths = usable();
    if (paths.length > MAX_FILES) { showToast(t("Dropzone_BatchLimitExceeded", paths.length)); return; }
    if (paths.length > 5) {
      if (!(await requestConfirm({ message: t("Dropzone_ConfirmBulkCreateFormat", paths.length) }))) return;
      const now = usable(); // the tray may have changed while the question was open
      paths = paths.filter((p) => now.includes(p));
    }
    if (!empty && !paths.length) { showToast(t("Msg_DropzoneNoSelectableFiles")); return; }
    drafting = true;
    draftBtn.setAttribute("aria-busy", "true");
    // Without a received date the draft is in no period, so the default week would not show it.
    const common = { received_date: store.todayIso };
    const res = await (empty ? call("POST", API.orderCreate, common) : call("POST", API.batchDraft, { dropzone_rel_paths: paths, common }));
    drafting = false;
    draftBtn.removeAttribute("aria-busy");
    if (!res.ok) { showToast(errorText(res)); return; }
    if (empty) {
      showToast(t("Office_DraftCreated", res.data.order.code));
      app.views.orders.showNew([res.data.row]);
      return;
    }
    sel.clear();
    app.views.orders.showNew(res.data.items.map((d) => d.row));
    await loadDropzone();
    showToast(t("Office_DraftsCreated", res.data.items.length));
  });

  function openFloat() {
    if (layout.dropzoneDocked || layout.tab !== "orders") return;
    clearTimeout(hideTimer);
    layout.dropzoneFloatOpen = true;
    syncDocks();
  }
  function scheduleClose() {
    if (layout.dropzoneDocked) return;
    clearTimeout(hideTimer);
    hideTimer = setTimeout(() => {
      if (drawer.matches(":hover") || btn.matches(":hover") || drawer.contains(document.activeElement)) return;
      layout.dropzoneFloatOpen = false;
      syncDocks();
    }, 240);
  }
  function toggleDock() {
    clearTimeout(hideTimer);
    layout.dropzoneDocked = !layout.dropzoneDocked;
    layout.dropzoneFloatOpen = false;
    syncDocks();
  }
  btn.addEventListener("click", toggleDock);
  btn.addEventListener("mouseenter", openFloat);
  btn.addEventListener("mouseleave", scheduleClose);
  drawer.addEventListener("mouseenter", () => { if (!layout.dropzoneDocked) clearTimeout(hideTimer); });
  drawer.addEventListener("mouseleave", scheduleClose);

  store.on("dropzone", render);
  store.on("local.tray_added", received);
  // Files dragged from outside: a drop anywhere on the window lands here, so both show it (mockup dz-drop-hover).
  const dragOver = (on) => [btn, drawer].forEach((n) => n.classList.toggle("dz-drop-hover", on));
  store.on("local.tray_drag", (d) => dragOver(d.over));
  store.on("reconnected", () => dragOver(false)); // the end of the drag may have been missed
  store.on("today", render);
  render();
  return { render, toggleDock, selected: () => Array.from(sel), clear: () => { if (sel.size) { sel.clear(); render(); } } };
}
