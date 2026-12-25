// "Khay nhap file in": 156 px bottom tray, pinned or hover-peek, multi-select, remove, batch draft from selection.
import { API, $, t, el, clear, call, errorText, store, loadDropzone, isoFromMs, time12, fmtShort } from "../core/store.js";
import { showToast, requestConfirm } from "../core/confirm-modal.js";

const STATE_LABEL = {
  ready: () => t("Dropzone_ready"),
  writing: () => t("Dropzone_writing"),
  attached: () => t("Dropzone_attached"),
  stale_gt_7d: () => t("Dropzone_stale_gt_7d"),
  missing: () => t("Dropzone_missing")
};

export function initDropzone(app) {
  const { layout, syncDocks } = app;
  const sel = new Set();
  let anchor = null;
  let hideTimer = 0;
  const drawer = $("dropzoneDrawer");
  const btn = $("toggleDropzoneBtn");

  const baseName = (p) => String(p || "").split(/[\\/]/).pop();

  function render() {
    const items = store.dropzone;
    const live = new Set(items.map((f) => f.rel_path));
    sel.forEach((p) => { if (!live.has(p)) sel.delete(p); });
    $("dzCount").textContent = String(items.length);
    const badgeEl = $("dzBtnCount");
    badgeEl.textContent = String(items.length);
    badgeEl.classList.toggle("hidden", items.length <= 0);
    $("dzIcoWrap").classList.toggle("has-badge", items.length > 0);
    const nb = $("newOrderBadge");
    nb.textContent = String(sel.size);
    nb.classList.toggle("hidden", sel.size <= 0);
    $("newOrderIcoWrap").classList.toggle("has-badge", sel.size > 0);
    $("dzDeleteBtn").disabled = sel.size === 0;
    $("newOrderBtn").dataset.tip = sel.size ? t("Office_CreateDraftsFromTray", sel.size) : t("Office_CreateDraftTip");
    const list = clear($("dzList"));
    if (!items.length) {
      list.appendChild(el("div", "dz-empty pw-dz-empty", t("Office_EmptyTray")));
      return;
    }
    items.forEach((f) => {
      const item = el("div", "dz-item" + (sel.has(f.rel_path) ? " selected" : ""));
      item.dataset.dz = f.rel_path;
      item.title = f.rel_path;
      item.appendChild(el("div", "pw-dz-name", baseName(f.rel_path)));
      const meta = el("div", "pw-dz-meta");
      meta.appendChild(el("span", null, (STATE_LABEL[f.state] || STATE_LABEL.ready)()));
      // Mockup: time for files from today, dd/MM otherwise.
      meta.appendChild(el("span", "num", f.modified_at ? (isoFromMs(f.modified_at) === store.todayIso ? time12(f.modified_at) : fmtShort(isoFromMs(f.modified_at))) : ""));
      item.appendChild(meta);
      list.appendChild(item);
    });
  }

  $("dzList").addEventListener("mousedown", (e) => {
    const item = e.target.closest(".dz-item");
    if (!item || e.button !== 0) return;
    const id = item.dataset.dz;
    const order = store.dropzone.map((f) => f.rel_path);
    if (e.shiftKey && anchor && order.indexOf(anchor) >= 0) {
      const a = order.indexOf(anchor);
      const b = order.indexOf(id);
      sel.clear();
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
  drawer.addEventListener("keydown", (e) => {
    if (e.key === "Delete") { e.preventDefault(); removeSelected(); }
    else if (e.key === "a" && e.ctrlKey) { e.preventDefault(); store.dropzone.forEach((f) => sel.add(f.rel_path)); render(); }
  });

  async function removeSelected() {
    if (!sel.size) return;
    const paths = Array.from(sel);
    const ok = await requestConfirm({ message: t("Office_RemoveFilesConfirm", paths.length), danger: true });
    if (!ok) return;
    const res = await call("POST", API.dropzoneRemove, { rel_paths: paths });
    if (!res.ok) { showToast(errorText(res)); return; }
    sel.clear();
    if (Array.isArray(res.data.items)) { store.dropzone = res.data.items; render(); } else await loadDropzone();
    showToast(t("Office_FilesRemoved", paths.length));
  }
  $("dzDeleteBtn").addEventListener("click", removeSelected);

  // Native OpenFileDialog through Core (spec section 4); WebView2 drops arrive from the host with full UNC paths.
  async function pick() {
    const res = await call("POST", API.dropzonePick);
    if (!res.ok) { if (res.status !== 204) showToast(errorText(res)); return; }
    if (Array.isArray(res.data.items)) { store.dropzone = res.data.items; render(); }
  }
  $("dzList").addEventListener("dblclick", (e) => { if (!e.target.closest(".dz-item")) pick(); });

  $("newOrderBtn").addEventListener("click", async () => {
    if (!sel.size) { showToast(t("Office_SelectTrayFiles")); return; }
    const paths = Array.from(sel);
    const res = await call("POST", API.batchDraft, { rel_paths: paths });
    if (!res.ok) { showToast(errorText(res)); return; }
    sel.clear();
    await loadDropzone();
    app.views.orders.reload();
    showToast(t("Office_DraftsCreated", paths.length));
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
  render();
  return { render, toggleDock, selected: () => Array.from(sel) };
}
