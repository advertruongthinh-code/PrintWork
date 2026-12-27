// Shell bootstrap for the Office and the Workshop: static text, theme, account, sidebar (open / slim / shut), views by role, docks, shortcuts, lifecycle stream.
import { API, $, t, el, clear, call, ico, errorText, store, units, loadDropzone, loadCatalogs, connectEvents, removeRows, watchDay, endSession } from "../core/store.js";
import { initOverlayScrollbars } from "../core/overlay-scrollbars.js";
import { initTooltips, closePopover, popoverOpen, popTitle, popItem, popSep, showToast, requestConfirm } from "../core/confirm-modal.js";
import { openMenu, menuItem } from "../core/popover-menu.js";
import { saveLayout, saveLayoutNow, finishLayout, loadLayout, resetLayout, isCustomized } from "../core/ui-layout.js";
import { bindSplitter } from "../core/pane-splitter.js";
import { closeCalendar } from "../core/pw-calendar-widget.js";
import { openUnitsPopover, syncUnitsLabel } from "./orders-menus.js";
import { initOrders } from "./orders-view.js";
import { initDropzone } from "./dropzone-dock.js";
import { initCalendar } from "./calendar-view.js";
import { initInspector } from "./inspector-panel.js";
import { createStatusNotices } from "./status-notices.js";
import { setNotice } from "../core/notice-bar.js";

// The views that load on first use, by route id (data-tab in app.html). Each mount function takes app, as initOrders does, fills #tb-<id> and
// #view-<id>, and returns {render(sub)}: called each time the view opens, sub being the data-sub of the sidebar entry. A view follows the
// server with store.on(<lifecycle event name>, (data) => ...), and store.on("reconnected", ...) after a gap. Help is a dialog over the open view.
const LAZY_VIEWS = {
  kanban: () => import("./kanban-view.js").then((m) => m.initKanban),
  reports: () => import("./reports-view.js").then((m) => m.initReports),
  archives: () => import("./archives-view.js").then((m) => m.initArchives),
  catalog: () => import("./catalog-admin-view.js").then((m) => m.initCatalogAdmin),
  help: () => import("./help-view.js").then((m) => m.initHelp)
};
// Archives has the detail panel only inside an open package.
const hasInspectorNow = () => layout.tab !== "catalog" && (layout.tab !== "archives" || Boolean(views.archives && views.archives.packageOpen()));

const ROLE_KEYS = { manager: "Role_manager", coordinator: "Role_coordinator", operator: "Role_operator" };

function applyStaticText() {
  document.querySelectorAll("[data-i18n]").forEach((n) => { n.textContent = t(n.getAttribute("data-i18n")); });
  [["data-i18n-aria-label", "aria-label"], ["data-i18n-placeholder", "placeholder"], ["data-i18n-title", "title"]].forEach(([src, dst]) => {
    document.querySelectorAll("[" + src + "]").forEach((n) => n.setAttribute(dst, t(n.getAttribute(src))));
  });
  document.querySelectorAll("[data-i18n-tip]").forEach((n) => { n.dataset.tip = t(n.getAttribute("data-i18n-tip")); });
  document.querySelectorAll("[data-icon]").forEach((n) => {
    const size = Number(n.getAttribute("data-icon-size")) || 16;
    n.insertBefore(ico(n.getAttribute("data-icon"), size, Number(n.getAttribute("data-icon-stroke")) || undefined), n.firstChild);
  });
}

// Layout state with the mockup defaults.
const layout = {
  tab: "",
  sub: "",
  closedGroups: [], // tree groups of the sidebar: reports, catalog
  sidebarMode: "open",
  sidebarWidth: 248,
  inspectorDocked: true,
  inspectorFloatOpen: false,
  dropzoneDocked: false,
  dropzoneFloatOpen: false,
  dzBottomH: 164, // panelLayout.dzBottomH of the approved mockup
  rightDockW: 364
};

// The saved part: field of ui-layout -> [layout field, accepts]. A missing or refused value keeps the default.
const between = (min, max) => (v) => Number.isFinite(v) && v >= min && v <= max;
const isFlag = (v) => typeof v === "boolean";
const SHELL_FIELDS = {
  sidebar_mode: ["sidebarMode", (v) => ["open", "slim", "shut"].indexOf(v) >= 0],
  sidebar_width: ["sidebarWidth", between(232, 360)],
  sidebar_closed_groups: ["closedGroups", Array.isArray],
  inspector_pinned: ["inspectorDocked", isFlag],
  inspector_width: ["rightDockW", between(300, 540)],
  dropzone_pinned: ["dropzoneDocked", isFlag],
  dropzone_height: ["dzBottomH", between(136, 4000)]
};
const SHELL_DEFAULTS = Object.assign({}, layout);
let savedShell = null; // JSON of the last applied or saved part; null until the account's layout is known
const shellPatch = () => { const of = Object.assign({}, layout, wide); return Object.fromEntries(Object.keys(SHELL_FIELDS).map((k) => [k, of[SHELL_FIELDS[k][0]]])); };
function applyShellLayout(data) {
  savedShell = null;
  wide = null;
  Object.keys(SHELL_FIELDS).forEach((k) => {
    const [field, accepts] = SHELL_FIELDS[k];
    layout[field] = accepts(data[k]) ? data[k] : SHELL_DEFAULTS[field];
  });
  if (["mm", "cm", "m"].indexOf(data.display_dim_unit) >= 0) units.dim = data.display_dim_unit;
  if (["m2", "cm2"].indexOf(data.display_area_unit) >= 0) units.area = data.display_area_unit;
  syncUnitsLabel();
  store.emit("units");
  syncSidebar();
  syncDocks();
  fitWidth();
  savedShell = JSON.stringify(shellPatch());
}
function saveShell() {
  const now = JSON.stringify(shellPatch());
  if (savedShell === null || now === savedShell) return;
  savedShell = now;
  saveLayout("shell", () => ({ patch: shellPatch() }));
}

const darkQuery = window.matchMedia ? window.matchMedia("(prefers-color-scheme: dark)") : null;
let settings = null;
let themeMode = "auto";
function setTheme(mode) {
  themeMode = mode;
  document.querySelectorAll("#themeSeg [data-theme-mode]").forEach((b) => {
    const on = b.dataset.themeMode === mode;
    b.classList.toggle("active", on);
    b.setAttribute("aria-pressed", String(on));
    const name = b.getAttribute("aria-label");
    b.dataset.tip = on ? t("Office_ThemeInUseFormat", name) : name;
  });
  const resolved = mode === "auto" ? (darkQuery && darkQuery.matches ? "dark" : "light") : mode;
  document.documentElement.setAttribute("data-theme", resolved);
}
if (darkQuery && darkQuery.addEventListener) darkQuery.addEventListener("change", () => { if (themeMode === "auto") setTheme("auto"); });

// Catalog has no toolbar (mockup syncSubbarHostVisibility): its strip shows only when it carries the button that reopens the sidebar.
const syncSubbar = () => $("subbarHost").classList.toggle("hidden", layout.tab === "catalog" && layout.sidebarMode !== "shut");
function syncSidebar() {
  const sb = $("pwSidebar");
  const mode = layout.sidebarMode;
  sb.classList.toggle("collapsed", mode !== "open");
  sb.classList.toggle("shut", mode === "shut");
  const w = mode === "shut" ? 0 : mode === "slim" ? 52 : layout.sidebarWidth;
  sb.style.setProperty("width", w + "px");
  $("sbReopenBtn").classList.toggle("hidden", mode !== "shut");
  syncSubbar();
  const tip = t(mode === "open" ? "Office_SidebarCollapse" : "Office_SidebarExpand");
  const btn = $("sidebarToggleBtn");
  btn.dataset.tip = tip;
  btn.setAttribute("aria-label", tip);
  const edge = $("sidebarEdge");
  edge.setAttribute("aria-valuenow", String(w));
  edge.classList.toggle("clamp-min", mode === "shut");
  edge.dataset.tip = t(mode === "open" ? "Office_Collapse" : "Office_Expand");
  syncNav();
  saveShell();
}
const toggleSidebar = () => { layout.sidebarMode = layout.sidebarMode === "open" ? "slim" : "open"; syncSidebar(); };

function initSidebar() {
  // The list fades at the edge it scrolls under (mockup syncSidebarScrollSeams).
  const nav = $("sbNav");
  const seams = () => {
    const more = nav.scrollHeight - nav.clientHeight;
    nav.dataset.scrolled = String(more > 1 && nav.scrollTop > 1);
    nav.dataset.footFree = String(more <= 1 || nav.scrollTop >= more - 2);
  };
  nav.addEventListener("scroll", seams, { passive: true });
  const sized = new ResizeObserver(seams);
  [nav, $("mainNav")].forEach((n) => sized.observe(n));
  $("sidebarEdge").setAttribute("aria-label", t("Office_SidebarCollapse"));
  $("sidebarToggleBtn").addEventListener("click", toggleSidebar);
  $("sbReopenBtn").addEventListener("click", () => { layout.sidebarMode = "open"; syncSidebar(); });
  const edge = $("sidebarEdge");
  // Detents of the approved mockup: open 232-360, slim 52, shut 0.
  const detent = (w) => {
    if (w >= 232) { layout.sidebarMode = "open"; layout.sidebarWidth = Math.min(360, Math.round(w)); }
    else if (w >= 127) { layout.sidebarMode = "open"; layout.sidebarWidth = 232; }
    else layout.sidebarMode = w >= 27 ? "slim" : "shut";
    edge.classList.toggle("clamp-max", w >= 360);
    syncSidebar();
  };
  edge.addEventListener("mousedown", (e) => {
    if (e.button !== 0) return;
    e.preventDefault();
    const sb = $("pwSidebar");
    const startX = e.clientX;
    const startW = layout.sidebarMode === "shut" ? 0 : layout.sidebarMode === "slim" ? 52 : layout.sidebarWidth;
    let moved = false;
    sb.classList.add("is-resizing");
    edge.classList.add("dragging");
    const move = (ev) => {
      if (!moved && Math.abs(ev.clientX - startX) >= 4) moved = true;
      if (moved) detent(startW + ev.clientX - startX);
    };
    const up = (ev) => {
      document.removeEventListener("mousemove", move);
      document.removeEventListener("mouseup", up);
      sb.classList.remove("is-resizing");
      edge.classList.remove("dragging", "clamp-max");
      if (moved) detent(startW + ev.clientX - startX); else toggleSidebar();
    };
    document.addEventListener("mousemove", move);
    document.addEventListener("mouseup", up);
  });
  edge.addEventListener("keydown", (e) => {
    const step = e.shiftKey ? 32 : 8;
    if (e.key === "ArrowRight") {
      if (layout.sidebarMode === "shut") layout.sidebarMode = "slim";
      else if (layout.sidebarMode === "slim") { layout.sidebarMode = "open"; layout.sidebarWidth = 232; }
      else layout.sidebarWidth = Math.min(360, layout.sidebarWidth + step);
    } else if (e.key === "ArrowLeft") {
      if (layout.sidebarMode === "open") {
        if (layout.sidebarWidth - step < 232) layout.sidebarMode = "slim"; else layout.sidebarWidth -= step;
      } else layout.sidebarMode = "shut";
    } else if (e.key === "Home") layout.sidebarMode = "shut";
    else if (e.key === "End") { layout.sidebarMode = "open"; layout.sidebarWidth = 360; }
    else return;
    e.preventDefault();
    syncSidebar();
  });
}

// The table keeps 180 px above the tray.
const trayMax = () => Math.max(160, $("view-orders").clientHeight - 180);

// Moves the tray between the bottom dock (pinned) and the floating hover-peek slot, and the inspector between the right dock and floating.
function syncDocks() {
  const ws = $("workspaceRoot");
  const dz = $("dropzoneDrawer");
  const rp = $("rightPanel");
  const bottomDock = $("ordersBottomDock");
  const bottomSpl = $("dzBottomSplitter");
  const rightDock = $("rightDock");
  const rightSpl = $("rightDockSplitter");
  const dzBtn = $("toggleDropzoneBtn");
  dzBtn.classList.toggle("active", layout.dropzoneDocked);
  dzBtn.dataset.tip = t(layout.dropzoneDocked ? "Office_UnpinDropzone" : "Office_PinDropzone");
  const hasInspector = hasInspectorNow();
  document.querySelectorAll(".toolbar [data-inspector-toggle]").forEach((b) => {
    const shown = layout.inspectorDocked || (Boolean(wide) && layout.inspectorFloatOpen);
    b.classList.toggle("active", shown);
    b.dataset.tip = t(layout.inspectorDocked ? "Office_UnpinInspector" : "Office_PinInspector");
    b.setAttribute("aria-label", b.dataset.tip);
    b.setAttribute("aria-pressed", String(shown));
  });
  dzBtn.setAttribute("aria-pressed", String(layout.dropzoneDocked));
  rightSpl.setAttribute("aria-valuenow", String(layout.rightDockW));
  bottomSpl.setAttribute("aria-valuenow", String(layout.dzBottomH));
  dz.classList.remove("floating", "floating-open", "slot-bottom", "is-horiz", "hidden");
  dz.style.removeProperty("height");
  dz.style.removeProperty("flex");
  if (layout.tab !== "orders") {
    if (dz.parentElement !== ws) ws.appendChild(dz);
    dz.classList.add("hidden");
    bottomDock.classList.add("hidden");
    bottomSpl.classList.add("hidden");
  } else if (layout.dropzoneDocked) {
    bottomDock.classList.remove("hidden");
    bottomDock.style.setProperty("height", layout.dzBottomH + "px");
    if (dz.parentElement !== bottomDock) bottomDock.appendChild(dz);
    bottomSpl.classList.remove("hidden");
    dz.classList.add("is-horiz");
    dz.style.setProperty("flex", "1 1 0");
  } else {
    bottomDock.classList.add("hidden");
    bottomSpl.classList.add("hidden");
    const view = $("view-orders");
    if (dz.parentElement !== view) view.appendChild(dz);
    dz.classList.add("floating", "slot-bottom", "is-horiz");
    dz.classList.toggle("floating-open", layout.dropzoneFloatOpen);
    dz.style.setProperty("height", layout.dzBottomH + "px");
  }
  rp.classList.remove("hidden", "floating", "floating-open");
  rp.style.removeProperty("width");
  rp.style.removeProperty("flex");
  if (!hasInspector) {
    [rightDock, rightSpl, rp].forEach((n) => n.classList.add("hidden"));
  } else if (layout.inspectorDocked) {
    rightDock.classList.remove("hidden");
    rightDock.style.setProperty("width", layout.rightDockW + "px");
    if (rp.parentElement !== rightDock) rightDock.appendChild(rp);
    rightSpl.classList.remove("hidden");
    rp.style.setProperty("flex", "1 1 0");
  } else {
    rightDock.classList.add("hidden");
    rightSpl.classList.add("hidden");
    if (rp.parentElement !== ws) ws.appendChild(rp);
    rp.classList.add("floating");
    rp.classList.toggle("floating-open", layout.inspectorFloatOpen);
    rp.style.setProperty("width", layout.rightDockW + "px");
  }
  if (views.inspector) views.inspector.shown();
  saveShell();
}

// Below 900 px (200 % zoom on a 1366 px screen) the docked detail and the open sidebar leave no room for the table: the sidebar
// goes slim and the detail lies over the table while it is open. The user's own layout comes back with the width and is not saved over.
const narrow = window.matchMedia("(max-width: 900px)");
let wide = null; // {sidebarMode, inspectorDocked, dropzoneDocked} while narrow
function fitWidth() {
  if (narrow.matches === Boolean(wide)) return;
  if (narrow.matches) {
    wide = { sidebarMode: layout.sidebarMode, inspectorDocked: layout.inspectorDocked, dropzoneDocked: layout.dropzoneDocked };
    Object.assign(layout, { sidebarMode: layout.sidebarMode === "open" ? "slim" : layout.sidebarMode, inspectorDocked: false, dropzoneDocked: false });
  } else {
    Object.assign(layout, wide);
    wide = null;
  }
  layout.inspectorFloatOpen = false;
  syncSidebar();
  syncDocks();
}
narrow.addEventListener("change", fitWidth);

function toggleInspectorDock() {
  if (wide) {
    layout.inspectorFloatOpen = !layout.inspectorFloatOpen;
    syncDocks();
    return;
  }
  layout.inspectorDocked = !layout.inspectorDocked;
  layout.inspectorFloatOpen = false;
  syncDocks();
}
function pinInspector() {
  layout.inspectorDocked = !wide;
  layout.inspectorFloatOpen = Boolean(wide);
  syncDocks();
}

function initDocks() {
  let rpTimer = 0;
  const openFloat = () => {
    if (layout.inspectorDocked || wide) return; // narrow: only the button opens and closes it
    clearTimeout(rpTimer);
    layout.inspectorFloatOpen = true;
    syncDocks();
  };
  const closeFloat = () => {
    if (layout.inspectorDocked || wide) return;
    clearTimeout(rpTimer);
    rpTimer = setTimeout(() => {
      const rp = $("rightPanel");
      if (rp.matches(":hover") || rp.contains(document.activeElement) || popoverOpen()) return;
      layout.inspectorFloatOpen = false;
      syncDocks();
    }, 240);
  };
  document.querySelectorAll("[data-inspector-toggle]").forEach((b) => {
    b.addEventListener("click", toggleInspectorDock);
    b.addEventListener("mouseenter", openFloat);
    b.addEventListener("mouseleave", closeFloat);
  });
  $("rightPanel").addEventListener("mouseenter", () => clearTimeout(rpTimer));
  $("rightPanel").addEventListener("mouseleave", closeFloat);
  // Hiding a pane unpins it: its toolbar button brings it back.
  const dock = (pane, side, field, pinned, hidden, min, max, normal) => ({
    side, pane, min, max, normal,
    get: () => Math.min(max, layout[field]), // a size saved in a larger window
    set: (v) => { layout[field] = v; pane.style.setProperty(side === "right" ? "width" : "height", v + "px"); },
    commit: syncDocks,
    hide: () => { layout[pinned] = false; syncDocks(); showToast(t(hidden)); }
  });
  bindSplitter($("rightDockSplitter"), t("Office_ResizeInspector"), () => dock($("rightDock"), "right", "rightDockW", "inspectorDocked", "Office_PaneHidden_Inspector",
    300, Math.min(540, Math.max(340, $("workspaceRoot").clientWidth - 340)), SHELL_DEFAULTS.rightDockW));
  bindSplitter($("dzBottomSplitter"), t("Office_ResizeDropzone"), () => dock($("ordersBottomDock"), "bottom", "dzBottomH", "dropzoneDocked", "Office_PaneHidden_Dropzone",
    136, trayMax(), SHELL_DEFAULTS.dzBottomH));
}

// ---------- Views ----------
const views = {};
const isOffice = () => store.user.role !== "operator";
const opening = {}; // route id -> the load under way
function openView(id, app) {
  if (!opening[id]) opening[id] = LAZY_VIEWS[id]().then((mount) => { views[id] = mount(app); return views[id]; });
  return opening[id];
}
// Closes the popover. Set when that asks about ticks of Catalog not saved: resolves to false when they are kept.
function closeAsking() {
  closePopover();
  return views.catalog && views.catalog.asking();
}
async function switchTab(app, tab, sub) {
  const asking = closeAsking();
  if (asking && !(await asking)) return;
  const from = layout.tab;
  layout.tab = tab;
  layout.sub = sub || "";
  document.querySelectorAll("#subbarHost > .toolbar").forEach((n) => n.classList.toggle("hidden", n.id !== "tb-" + tab));
  syncSubbar();
  document.querySelectorAll("#mainPane > section").forEach((n) => n.classList.toggle("hidden", n.id !== "view-" + tab));
  $("pwNotices").dataset.tab = tab;
  syncNav();
  syncDocks();
  // The inspector keeps the selected order across tabs; the calendar highlights the same one. What Reports and Archives show is of their own rows.
  if (from !== tab && ["reports", "archives"].includes(from) && !views.inspector.dirty()) views.inspector.showFor([]);
  try {
    const view = views[tab] || await openView(tab, app);
    if (layout.tab === tab) view.render(layout.sub);
    setNotice("view-load", null);
  } catch (e) {
    setNotice("view-load", { tab, danger: true, text: t("Shell_ViewLoadFailed"), actions: [[t("Office_Reload"), () => window.location.reload()]] });
    console.error(e);
  }
}

// ---------- Navigation: entries by role, and the tree of Reports and Catalog ----------
const isOpen = (b) => b.dataset.tab === layout.tab && (b.dataset.sub || "") === layout.sub;
const subButtons = (group) => Array.from(group.querySelectorAll(".sb-sub-btn"));
function limitNavToRole() {
  document.querySelectorAll("#mainNav [data-roles]").forEach((n) => { if (n.dataset.roles.split(" ").indexOf(store.user.role) < 0) n.remove(); });
  document.querySelectorAll("#mainNav .sb-tree-group").forEach((g) => g.classList.toggle("is-leaf", subButtons(g).length < 2));
  $("mainNav").classList.remove("hidden");
}
function syncNav() {
  const mark = (b, on) => {
    b.classList.toggle("active", on);
    if (on) b.setAttribute("aria-current", "page"); else b.removeAttribute("aria-current");
  };
  document.querySelectorAll("#mainNav > .sb-nav-btn").forEach((b) => mark(b, isOpen(b)));
  document.querySelectorAll("#mainNav .sb-tree-group").forEach((g) => {
    const open = layout.closedGroups.indexOf(g.dataset.treeGroup) < 0;
    const subs = subButtons(g);
    const current = subs.find(isOpen);
    const showsSubs = open && layout.sidebarMode === "open" && !g.classList.contains("is-leaf");
    const main = g.querySelector(".sb-nav-btn");
    subs.forEach((b) => mark(b, b === current && showsSubs));
    mark(main, Boolean(current) && !showsSubs);
    main.classList.toggle("has-active-child", Boolean(current) && showsSubs);
    g.dataset.expanded = String(open);
    const chev = g.querySelector(".sb-tree-chev");
    chev.dataset.tip = t(open ? "Office_Collapse" : "Office_Expand");
    chev.setAttribute("aria-expanded", String(open));
    chev.setAttribute("aria-label", chev.dataset.tip + ": " + main.dataset.tip);
  });
}
function setGroup(name, open) {
  layout.closedGroups = layout.closedGroups.filter((g) => g !== name).concat(open ? [] : [name]);
  syncNav();
  saveShell();
}
function initNav(app) {
  limitNavToRole();
  $("mainNav").addEventListener("click", (e) => {
    const b = e.target.closest("button");
    if (!b) return;
    const group = b.closest(".sb-tree-group");
    if (b.classList.contains("sb-tree-chev")) {
      setGroup(group.dataset.treeGroup, layout.closedGroups.indexOf(group.dataset.treeGroup) >= 0);
      return;
    }
    const isGroup = group && b.classList.contains("sb-nav-btn");
    const target = isGroup ? subButtons(group).find(isOpen) || subButtons(group)[0] : b;
    const slim = isGroup && layout.sidebarMode === "slim" && !group.classList.contains("is-leaf");
    if (isGroup && !slim) setGroup(group.dataset.treeGroup, true);
    switchTab(app, target.dataset.tab, target.dataset.sub);
    // The slim sidebar has no room for the tree: its entries open as a menu.
    if (slim) {
      openMenu(b, [popTitle(b.dataset.tip)].concat(subButtons(group).map((x) => {
        const item = popItem(x.dataset.tip, { active: isOpen(x), onClick: () => { closePopover(); switchTab(app, x.dataset.tab, x.dataset.sub); } });
        if (isOpen(x)) item.appendChild(ico("check", 13, 2));
        return item;
      })), { minWidth: 222, label: b.dataset.tip });
    }
  });
}

// The page lives at /ui/{window_id}/; Core serves the sign-in page there once the session is gone. "/" is a 404.
// The old page is emptied first: it stays on screen when the host does not answer.
store.on("session-end", () => {
  const reopen = () => window.location.replace(window.location.pathname);
  const again = el("button", "btn", t("Office_Reload"));
  again.type = "button";
  again.addEventListener("click", reopen);
  const note = el("div", "pw-empty-state", t("Err_session_expired"));
  note.appendChild(again);
  clear(document.body).appendChild(note);
  reopen();
});

async function loadIdentity() {
  const me = await call("GET", API.me);
  if (!me.ok || !me.data.user) {
    // Start-up ends here: without a line that stays, the window would be empty without a word.
    setNotice("identity", { danger: true, text: t("Shell_ViewLoadFailed"), detail: errorText(me), actions: [[t("Office_Reload"), () => window.location.reload()]] });
    return false;
  }
  store.user = me.data.user;
  const name = store.user.display_name || store.user.username || "";
  $("roleUserName").textContent = name;
  $("roleLabel").textContent = t(ROLE_KEYS[store.user.role] || "Role_coordinator");
  $("roleAvatar").textContent = name.split(/\s+/).filter(Boolean).slice(-2).map((w) => w[0]).join("").toUpperCase();
  return true;
}

// Account menu of the mockup, without its role switch, which is a demo.
function openAccountMenu(btn, app) {
  if (btn.classList.contains("is-open")) { closePopover(); return; }
  const who = el("div", "pop-item active");
  const name = el("span", "pop-item-stack");
  name.appendChild(el("span", null, $("roleUserName").textContent));
  name.appendChild(el("span", "pop-user-sub", $("roleLabel").textContent));
  who.appendChild(name);
  who.appendChild(ico("check", 13, 2));
  const user = $("roleUserName").textContent;
  const custom = isCustomized();
  const layoutTitle = popTitle(t("Office_LayoutTitle"));
  layoutTitle.classList.add("has-tag");
  layoutTitle.appendChild(el("span", "pop-tag" + (custom ? "" : " is-plain"), t(custom ? "Office_LayoutCustom" : "Office_LayoutDefault")));
  const keep = async () => {
    closePopover();
    showToast(await saveLayoutNow() ? t("Office_LayoutSavedFormat", user) : t("Office_LayoutSaveFailed"));
  };
  const save = menuItem("save", t("Office_LayoutSave"), { onClick: keep });
  save.appendChild(el("span", "pop-user-sub", store.user.username));
  const reset = async () => {
    closePopover();
    const res = await resetLayout();
    if (!res.ok) { showToast(errorText(res)); return; }
    app.savedLayout = res.data; // for the views not opened yet
    applyShellLayout(res.data);
    store.emit("layout", res.data);
    showToast(t("Office_LayoutResetDone", user));
  };
  const logout = async () => {
    const asking = closeAsking();
    if (asking && !(await asking)) return;
    if ((app.views.inspector.dirty() || ["orders", "catalog"].some((id) => app.views[id] && app.views[id].unsaved())) && !(await requestConfirm({ message: t("Office_LogoutDirty"), danger: true }))) return;
    if (app.views.kanban && app.views.kanban.pending() && !(await requestConfirm({ message: t("Msg_LogoutPendingOutboxConfirm"), danger: true }))) return;
    await finishLayout();
    const res = await call("POST", API.logout);
    if (res.ok) endSession(); else showToast(errorText(res));
  };
  openMenu(btn, [popTitle(t("Office_AccountTitle")), who, popSep(), layoutTitle, save,
    menuItem("rotate-ccw", t("Office_LayoutReset"), { onClick: reset }), popSep(),
    menuItem("circle-help", t("Help_ButtonTooltip"), { onClick: () => { closePopover(); app.openHelp(); } }), menuItem("log-out", t("Btn_Logout"), { onClick: logout })],
  { minWidth: 268, label: t("Office_AccountMenu") });
}

// In Chrome --app= a file dropped on the page would open in place of the app.
["dragover", "drop"].forEach((n) => window.addEventListener(n, (e) => e.preventDefault()));

async function boot() {
  applyStaticText();
  const s = await call("GET", API.settings);
  if (s.ok && typeof s.data.theme_mode === "string") {
    settings = s.data;
    setTheme(s.data.theme_mode);
  } else setTheme(document.documentElement.dataset.theme || "auto"); // the host sent the saved one
  document.documentElement.classList.add("pw-ready");
  document.querySelectorAll("#themeSeg [data-theme-mode]").forEach((b) => b.addEventListener("click", () => {
    const mode = b.dataset.themeMode;
    setTheme(mode);
    // Theme is shared with the WPF windows through LocalConfigStore; keep the UNC roots as Core returned them.
    if (settings && settings.theme_mode !== mode) {
      settings = Object.assign({}, settings, { theme_mode: mode });
      call("PUT", API.settings, settings);
    }
  }));
  initSidebar();
  syncSidebar();
  initTooltips();
  initOverlayScrollbars();
  const app = { layout, syncDocks, pinInspector, toggleInspectorDock, views, uncRoots: settings };
  app.openTab = (tab, sub) => switchTab(app, tab, sub);
  app.openHelp = async () => {
    const from = document.activeElement; // the module may still be loading when the focus moves
    try { (await openView("help", app)).render(from); } catch (e) { showToast(t("Shell_ViewLoadFailed")); }
  };
  const status = app.status = createStatusNotices(app);
  await status.readUpdate();
  if (status.locked()) { // Core refuses every business call; only the update may go on
    connectEvents({ events: { "local.update_status": status.update }, link: status.link, reconnected: status.readUpdate });
    return;
  }
  const [signedIn, saved] = await Promise.all([loadIdentity(), loadLayout()]);
  if (!signedIn) return;
  app.savedLayout = saved.data;

  const office = isOffice();
  initNav(app);
  views.inspector = initInspector(app);
  if (office) {
    views.dropzone = initDropzone(app);
    views.orders = initOrders(app);
  }
  views.calendar = initCalendar(app);
  initDocks();
  $("roleBtn").addEventListener("click", (e) => openAccountMenu(e.currentTarget, app));
  $("unitsBtn").setAttribute("aria-expanded", "false");
  $("unitsBtn").addEventListener("click", (e) => {
    e.stopPropagation();
    openUnitsPopover(e.currentTarget, () => {
      store.emit("units");
      saveLayout("units", () => ({ patch: { display_dim_unit: units.dim, display_area_unit: units.area } }));
    });
  });
  applyShellLayout(app.savedLayout);
  const home = office ? "orders" : "kanban"; // the view that loads store.rows
  await switchTab(app, home);

  document.addEventListener("keydown", (e) => {
    const k = e.key.toLowerCase();
    if (e.ctrlKey && k === "b") { e.preventDefault(); toggleSidebar(); }
    else if (e.ctrlKey && k === "d" && layout.tab === "orders") { e.preventDefault(); views.dropzone.toggleDock(); }
    else if (e.ctrlKey && k === ".") {
      e.preventDefault();
      if (hasInspectorNow()) toggleInspectorDock();
    }
    else if (e.key === "F1") { e.preventDefault(); app.openHelp(); }
    else if (e.key === "Escape" && !e.defaultPrevented && (popoverOpen() || $("pwWin11Cal").classList.contains("open"))) {
      e.preventDefault(); // one step per key: the selection of the view stays
      closePopover();
      closeCalendar();
    }
  });

  const reloadRows = () => views[home] && views[home].reload(); // absent when its module did not load
  const reloadTray = () => office && loadDropzone();
  await Promise.all([loadCatalogs(), reloadTray(), reloadRows()]);
  // Core announces new rows as local.refresh {scope, generation}, one scope per loaded set: the table reads "orders" when it
  // shows all periods and "order-statistics" otherwise, the calendar always reads "orders" and the board of an operator "workshop".
  const refresh = {
    orders: (d) => { if (office) reloadTable("orders", d.generation); views.calendar.refresh(d.generation); },
    workshop: (d) => { if (d.generation !== store.snapshotGeneration) reloadRows(); },
    "order-statistics": (d) => reloadTable("order-statistics", d.generation),
    dropzone: reloadTray
  };
  const reloadTable = (scope, generation) => {
    const loaded = $("ordersTableWrap").dataset.loadedScope; // absent while a load runs: read again to be safe
    if (loaded && scope !== (loaded === "all_server" ? "orders" : "order-statistics")) return;
    if (generation !== store.snapshotGeneration) reloadRows();
  };
  const idsOf = (d) => (Array.isArray(d.order_ids) ? d.order_ids : d.order_id ? [d.order_id] : []); // a batch sends order_ids and a null order_id
  const events = {
    orders_changed: (d) => {
      const ids = idsOf(d);
      if (ids.length) views.inspector.touched(ids);
      else if (!d.target_username) reloadTray();
    },
    order_deleted: (d) => { removeRows(idsOf(d)); views.inspector.touched(idsOf(d), true); },
    order_urgent_alert: (d) => { status.alert(d.order_id, d.alert_kind); views.inspector.touched([d.order_id]); },
    "local.window": (d) => { if (d.state === "reload") window.location.replace(window.location.pathname); }, // app mode: Core serves another page here now
    "local.refresh": (d) => { if (refresh[d.scope]) refresh[d.scope](d); },
    duplicates: (d) => { if (office) views.orders.duplicatesReplayed(d); },
    "local.outbox": () => {},
    "local.tray_added": () => {},
    "local.tray_drag": () => {},
    "local.nas_status": status.nas,
    "local.update_status": status.update,
    "server.hello": status.hello,
    "catalog.updated": () => loadCatalogs(),
    session_revoked: (d) => endSession(d.reason)
  };
  connectEvents({
    // The shell first, then every view that listens.
    events: Object.fromEntries(Object.keys(events).map((name) => [name, (d) => { events[name](d); store.emit(name, d); }])),
    link: status.link,
    reconnected: () => { loadCatalogs(); reloadRows(); views.calendar.refresh(); reloadTray(); views.inspector.touched(null); store.emit("reconnected"); }
  });
  watchDay();
  document.documentElement.dataset.pwBooted = "1";
}

boot();
