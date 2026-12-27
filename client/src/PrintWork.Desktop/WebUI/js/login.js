// Login window 440 x 454 (Lat 1): sign-in, inline server settings, certificate / deployment confirm and update gate.
// Mockup: docs/designs/mockups/printwork-client-v2-login-mockup.html. Spec: docs/designs/printwork-client-v2-webui.md section 5, items 9-10.
import { I18N } from "/local/i18n.js";
import { icon } from "../assets/lucide-icons.js";
import { createUpdateView, softUpdateFromHello } from "./views/update-view.js";

// Bridge endpoints served by NativeBridgeController. The dictionary is the static import of /local/i18n.js above.
const API = {
  routes: "/local/api/routes", // GET -> {revision, routes}; PUT {expected_revision, routes}
  login: "/local/api/auth/login", // POST {endpoint_id, step: probe | confirm_lan_cert | confirm_deployment | credentials}
  resume: "/local/api/auth/resume", // POST, remembered DPAPI session -> {status: authenticated | unauthenticated}
  settings: "/local/api/settings", // GET / PUT {workshop_unc_root, office_dropzone_unc_root, office_sanxuat_unc_root, theme_mode}
  updateStatus: "/local/api/update/status", // GET
  updateCheck: "/local/api/update/check", // POST
  updateStart: "/local/api/update/start", // POST
  updateExit: "/local/api/update/exit", // POST
  lifecycleStream: "/local/api/lifecycle/stream", // SSE, ?window=&document=
  lifecycleClose: "/local/api/lifecycle/close" // POST on pagehide
};

// Read once into module scope and drop from the DOM (spec section 1: never stored globally or in storage).
function readMeta(name) {
  const m = document.querySelector('meta[name="' + name + '"]');
  if (!m) return "";
  const v = m.getAttribute("content") || "";
  m.remove();
  return v;
}
const CSRF = readMeta("pw-csrf");
const WINDOW_ID = readMeta("pw-window");
const DOCUMENT_ID = readMeta("pw-document");

function t(key, ...args) {
  const s = Object.prototype.hasOwnProperty.call(I18N, key) ? String(I18N[key]) : key;
  return s.replace(/\{(\d+)\}/g, (m, i) => (args[i] === undefined || args[i] === null ? m : String(args[i])));
}

function bridgeHeaders() {
  return { "X-PrintWork-Local-Token": CSRF, "X-PrintWork-Window": WINDOW_ID, "X-PrintWork-Document": DOCUMENT_ID };
}

async function call(method, path, body) {
  const headers = bridgeHeaders();
  const init = { method, headers, credentials: "same-origin", cache: "no-store", redirect: "error" };
  if (body !== undefined) {
    headers["Content-Type"] = "application/json";
    init.body = JSON.stringify(body);
  }
  try {
    const res = await fetch(path, init);
    const data = await res.json().catch(() => ({}));
    return { ok: res.ok, status: res.status, data: data || {} };
  } catch (e) {
    return { ok: false, status: 0, data: {} };
  }
}

function errorText(res) {
  const d = res.data || {};
  if (res.status === 0) return t("Login_LocalHostUnreachable");
  if (d.message && Object.prototype.hasOwnProperty.call(I18N, d.message)) return t(d.message);
  const codeKey = "Err_" + d.error_code;
  if (d.error_code && Object.prototype.hasOwnProperty.call(I18N, codeKey)) return t(codeKey);
  return d.message || t("Err_internal_error");
}

const $ = (id) => document.getElementById(id);
const el = (tag, className, text) => {
  const n = document.createElement(tag);
  if (className) n.className = className;
  if (text !== undefined) n.textContent = text;
  return n;
};
// Text that CSS may shorten: the tooltip keeps the full value readable.
const clipped = (tag, className, text) => {
  const n = el(tag, className, text);
  n.title = text;
  return n;
};

const ui = {
  loginView: $("loginView"), settingsView: $("settingsView"), updateView: $("updateView"),
  setUpdBtn: $("setUpdBtn"), setUpdText: $("setUpdText"), settingsBtn: $("settingsBtn"), updatePill: $("updatePill"),
  form: $("loginForm"), username: $("usernameInput"), password: $("passwordInput"), pwToggle: $("pwToggle"),
  remember: $("rememberChk"), probeBtn: $("probeBtn"), routeShell: $("routeListShell"), routeList: $("routeList"),
  routeThumb: $("routeScrollThumb"), formMsg: $("formMsg"), submit: $("submitBtn"),
  adminSection: $("adminSection"), adminToggle: $("adminToggle"), adminDetails: $("adminDetails"),
  settingsBody: $("settingsBody"), settingsThumb: $("settingsScrollThumb"), epList: $("epList"), addEpBtn: $("addEpBtn"), epForm: $("epForm"),
  epName: $("epNameInput"), epUrl: $("epUrlInput"), epErr: $("epFormErr"), epCancel: $("epFormCancel"), epSave: $("epFormSave"),
  settingsMsg: $("settingsMsg"), saveSettings: $("saveSettingsBtn"), modal: $("pwModal"), modalCard: $("pwModalCard"),
  uncToggle: $("uncToggle"), uncFields: $("uncFields"),
  unc: { workshop_unc_root: $("uncWorkshopInput"), office_dropzone_unc_root: $("uncDropzoneInput"), office_sanxuat_unc_root: $("uncSanXuatInput") }
};

const state = {
  view: "login", theme: "auto", routes: [], revision: null, selectedId: null, pickedId: null, probing: false, busy: false,
  authenticated: false, draft: [], draftRevision: null, editingIndex: -1, settings: null,
  update: null, updateRequired: false, userStartedUpdate: false, currentVersion: null, softVersion: null,
  checkShown: false, updateFound: false, viewBeforeUpdate: "login"
};

// ---------- i18n, icons, theme ----------
function applyStaticText() {
  document.querySelectorAll("[data-i18n]").forEach((n) => { n.textContent = t(n.getAttribute("data-i18n")); });
  [["data-i18n-title", "title"], ["data-i18n-aria-label", "aria-label"], ["data-i18n-placeholder", "placeholder"]].forEach(([src, dst]) => {
    document.querySelectorAll("[" + src + "]").forEach((n) => n.setAttribute(dst, t(n.getAttribute(src))));
  });
  document.querySelectorAll("[data-icon]").forEach((n) => n.insertBefore(icon(n.getAttribute("data-icon")), n.firstChild));
  document.documentElement.classList.add("pw-ready");
}

const darkQuery = window.matchMedia ? window.matchMedia("(prefers-color-scheme: dark)") : null;
function setTheme(choice) {
  state.theme = choice;
  document.querySelectorAll(".theme-seg [data-theme-choice]").forEach((b) => {
    const on = b.getAttribute("data-theme-choice") === choice;
    b.classList.toggle("active", on);
    b.setAttribute("aria-pressed", String(on));
  });
  const resolved = choice === "auto" ? (darkQuery && darkQuery.matches ? "dark" : "light") : choice;
  document.documentElement.setAttribute("data-theme", resolved);
}

async function loadSettings() {
  const res = await call("GET", API.settings);
  if (!res.ok || typeof res.data.theme_mode !== "string") return;
  state.settings = res.data;
  setTheme(res.data.theme_mode);
}

async function putSettings(next) {
  const res = await call("PUT", API.settings, next);
  if (res.ok && typeof res.data.theme_mode === "string") state.settings = res.data;
  return res;
}

function chooseTheme(choice) {
  setTheme(choice);
  // Theme is shared with the WPF windows through LocalConfigStore; keep the UNC roots as Core returned them.
  if (state.settings && state.settings.theme_mode !== choice) putSettings(Object.assign({}, state.settings, { theme_mode: choice }));
}

// ---------- views ----------
function setMsg(kind, text) {
  ui.formMsg.className = kind ? "form-err " + kind : "form-err";
  ui.formMsg.textContent = text || "";
}
function setSettingsMsg(kind, text) {
  ui.settingsMsg.className = kind ? "form-err " + kind : "form-err";
  ui.settingsMsg.textContent = text || "";
}

function showView(name) {
  state.view = name;
  ui.loginView.classList.toggle("hidden", name !== "login");
  ui.settingsView.classList.toggle("hidden", name !== "settings");
  ui.updateView.classList.toggle("hidden", name !== "update");
  ui.settingsBtn.classList.toggle("hidden", name === "update");
  const open = name === "settings";
  ui.settingsBtn.classList.toggle("active", open);
  ui.settingsBtn.setAttribute("aria-expanded", String(open));
  const label = t(open ? "Login_CloseServerSettings" : "Login_ServerSettings");
  ui.settingsBtn.title = label;
  ui.settingsBtn.setAttribute("aria-label", label);
  syncUpdatePill();
}

// ---------- routes ----------
const KIND = { online: "ok", pending_lan_cert: "warn", pending_deployment_confirm: "warn", lan_cert_mismatch: "err", deployment_mismatch: "err", offline: "err", probing: "probing" };
const KIND_ICON = { ok: "circle-check-big", warn: "shield-alert", err: "circle-x", probing: "rotate-cw" };
const STATUS_KEY = {
  probing: "Route_Probing", online: "Route_Ready", pending_lan_cert: "Route_CertPending",
  pending_deployment_confirm: "Route_DeploymentPending", lan_cert_mismatch: "Route_CertMismatch",
  deployment_mismatch: "Route_DeploymentMismatch", offline: "Route_Offline"
};
const hasLatency = (r) => typeof r.latency_ms === "number" && KIND[r.status] !== "err";

function hostOf(origin) {
  try { return new URL(origin).hostname; } catch (e) { return String(origin || ""); }
}
const visibleRoutes = () => state.routes.filter((r) => !r.hidden);
const selectedRoute = () => visibleRoutes().find((r) => r.endpoint_id === state.selectedId) || null;

function routeTitle(r) {
  const base = t(STATUS_KEY[r.status] || "Route_Offline");
  return hasLatency(r) ? base + " (" + r.latency_ms + " ms)" : base;
}

function renderRouteList() {
  ui.routeList.textContent = "";
  visibleRoutes().forEach((r) => {
    const selected = r.endpoint_id === state.selectedId;
    const kind = KIND[r.status] || "err";
    const btn = el("button", "route-row" + (selected ? " selected" : ""));
    btn.type = "button";
    btn.setAttribute("role", "option");
    btn.setAttribute("aria-selected", String(selected));
    btn.tabIndex = selected ? 0 : -1;
    const left = el("span", "route-left");
    left.append(clipped("span", "route-name", r.label), clipped("span", "route-host mono", hostOf(r.origin)));
    const right = el("span", "route-right num " + kind + (kind === "probing" ? " is-spinning" : ""));
    right.title = routeTitle(r);
    right.appendChild(icon(KIND_ICON[kind], 1.9));
    if (hasLatency(r)) right.appendChild(el("span", "", r.latency_ms + " ms"));
    btn.append(left, right);
    btn.addEventListener("click", () => {
      state.selectedId = state.pickedId = r.endpoint_id;
      renderRouteList();
      syncSubmitState();
      const sel = ui.routeList.querySelector('[aria-selected="true"]');
      if (sel) sel.focus();
    });
    btn.addEventListener("keydown", (e) => {
      const map = { ArrowDown: btn.nextElementSibling, ArrowUp: btn.previousElementSibling, Home: ui.routeList.firstElementChild, End: ui.routeList.lastElementChild };
      if (!(e.key in map)) return;
      e.preventDefault();
      if (map[e.key]) map[e.key].click();
    });
    ui.routeList.appendChild(btn);
  });
  renderAdminDetails(selectedRoute());
  syncRouteScrollbar();
}

// What an administrator compares when the server is wrong. Folded each time: everybody else needs only the sentence above it.
function renderAdminDetails(r) {
  const rows = !r ? [] : r.status === "deployment_mismatch"
    ? [[t("Cert_Server"), r.origin, true], [t("Deploy_ExpectedId"), r.expected_deployment_id, true], [t("Deploy_ObservedId"), r.observed_deployment_id, true]]
    : r.status === "lan_cert_mismatch" ? certRows(r) : [];
  ui.adminDetails.replaceChildren(...kvRows(rows));
  ui.form.classList.toggle("is-blocked", rows.length > 0);
  ui.adminSection.classList.toggle("hidden", !rows.length);
  showAdminDetails(false);
}
function showAdminDetails(open) {
  ui.adminToggle.setAttribute("aria-expanded", String(open));
  ui.adminDetails.classList.toggle("hidden", !open);
  if (open) ui.adminDetails.scrollIntoView({ block: "nearest" });
}

// Overlay scrollbar thumb (0 px gutter): the native bar is hidden in CSS.
function syncOverlay(scroller, thumb) {
  const ch = scroller.clientHeight, sh = scroller.scrollHeight;
  if (!ch || sh <= ch + 1) { thumb.classList.add("hidden"); return; }
  thumb.classList.remove("hidden");
  const trackH = Math.max(20, ch - 14);
  const thumbH = Math.max(22, Math.round((ch / sh) * trackH));
  const top = Math.round((scroller.scrollTop / (sh - ch)) * (trackH - thumbH));
  thumb.style.setProperty("height", thumbH + "px");
  thumb.style.setProperty("transform", "translate3d(0, " + top + "px, 0)");
}
const syncRouteScrollbar = () => syncOverlay(ui.routeList, ui.routeThumb);
const syncSettingsScrollbar = () => syncOverlay(ui.settingsBody, ui.settingsThumb);

function bindOverlay(scroller, host, sync) {
  let timer = null;
  scroller.addEventListener("scroll", () => {
    sync();
    host.classList.add("is-scrolling");
    clearTimeout(timer);
    timer = setTimeout(() => host.classList.remove("is-scrolling"), 650);
  });
}

// Why the last session of this tab ended (core/store.js endSession); shown until the user types.
const END_TEXT = {
  role_mapping_changed: () => t("Tray_RoleMappingReauth"),
  role_mapping_not_saved: () => t("Tray_RoleMappingNotSaved"),
  role_mapping_unknown: () => t("Tray_RoleMappingUnknown")
};
let endText = "";
function takeEndReason() {
  try {
    const reason = sessionStorage.getItem("pw-end-reason");
    sessionStorage.removeItem("pw-end-reason");
    if (Object.prototype.hasOwnProperty.call(END_TEXT, reason)) endText = END_TEXT[reason]();
  } catch (e) { /* storage is off: nothing to show */ }
}
// The reason a server is blocked stays while the user types: the button stays off as well.
const clearMsg = () => { endText = ""; if (!selectedRoute()) setMsg("", ""); syncSubmitState(); };

const WRONG_SERVER = ["deployment_mismatch", "lan_cert_mismatch"];
const BLOCKING = ["probing", "offline", ...WRONG_SERVER];
const offlineText = (r) => t(r && r.reason === "public_root" ? "Login_PublicRootRequired" : "Login_RouteUnreachable");
function syncControls() {
  const r = selectedRoute();
  ui.probeBtn.disabled = state.busy || state.probing;
  // Settings edits a copy of the server list: without a loaded list, saving would replace it.
  ui.settingsBtn.disabled = state.busy || !state.revision;
  ui.submit.disabled = state.authenticated || state.busy || !r || BLOCKING.includes(r.status);
}

function syncSubmitState() {
  syncControls();
  const r = selectedRoute();
  if (state.authenticated || !r) return;
  const status = r.status;
  // This runs on every key: writing the same text again makes a screen reader repeat it.
  const say = (kind, text) => { if (ui.formMsg.textContent !== text) setMsg(kind, text); };
  if (status === "pending_lan_cert") say("warn", t("Login_CertPendingHint"));
  else if (status === "pending_deployment_confirm") say("warn", t("Login_DeploymentPendingHint"));
  else if (WRONG_SERVER.includes(status)) say("error", t("Login_WrongServer"));
  else if (status === "offline") say("error", offlineText(r));
  else say(endText ? "warn" : "", endText);
}

async function loadRoutes() {
  const res = await call("GET", API.routes);
  if (!res.ok || !Array.isArray(res.data.routes)) {
    setMsg("error", errorText(res));
    return false;
  }
  state.revision = res.data.revision;
  state.routes = res.data.routes;
  const vis = visibleRoutes();
  if (!vis.some((r) => r.endpoint_id === state.selectedId)) state.selectedId = vis.length ? vis[0].endpoint_id : null;
  renderRouteList();
  syncSubmitState();
  return true;
}

async function probeAgain() {
  if (state.probing || state.busy) return;
  state.probing = true;
  ui.probeBtn.classList.add("is-spinning");
  const saved = state.routes;
  state.routes = saved.map((r) => Object.assign({}, r, { status: "probing" }));
  renderRouteList();
  syncSubmitState();
  const ok = await loadRoutes();
  state.probing = false;
  ui.probeBtn.classList.remove("is-spinning");
  if (!ok) { state.routes = saved; renderRouteList(); syncControls(); return; }
  syncSubmitState();
}

// ---------- modal ----------
function formatFingerprint(fp) {
  const hex = String(fp || "").replace(/[^0-9a-fA-F]/g, "").toUpperCase();
  // Zero-width space after each colon lets the line wrap only between byte pairs.
  return hex ? hex.match(/.{1,2}/g).join(":\u200b") : "";
}
function formatDate(s) {
  const d = new Date(s);
  return isNaN(d.getTime()) ? String(s || "") : d.toLocaleDateString("vi-VN");
}

// [label, value, mono] -> rows of a .kv-list; a row without a value is left out.
function kvRows(rows) {
  return rows.filter(([, value]) => value).map(([label, value, mono]) => {
    const row = el("div", "kv-row");
    row.append(el("dt", "", label), el("dd", mono ? "mono" : "", value));
    return row;
  });
}

// Resolves with the value of the pressed button, cfg.cancelValue on Esc / backdrop, or "expired" when the offer times out.
function openModal(cfg) {
  return new Promise((resolve) => {
    const opener = document.activeElement;
    const bar = el("div", "confirm-bar" + (cfg.tone ? " " + cfg.tone : ""));
    const title = el("div", "confirm-bar-msg", cfg.title);
    title.id = "pwModalTitle";
    bar.appendChild(title);
    if (cfg.text) bar.appendChild(el("p", "confirm-bar-text", cfg.text));
    if (cfg.rows && cfg.rows.length) {
      const dl = el("dl", "kv-list");
      dl.append(...kvRows(cfg.rows));
      bar.appendChild(dl);
    }
    const foot = el("div", "confirm-foot");
    const note = el("span", "confirm-note");
    const btns = el("div", "confirm-btns");
    cfg.buttons.forEach((b) => {
      const btn = el("button", "btn" + (b.primary ? " btn-primary" : ""), b.label);
      btn.type = "button";
      btn.addEventListener("click", () => close(b.value));
      btns.appendChild(btn);
    });
    foot.append(note, btns);
    bar.appendChild(foot);
    ui.modalCard.textContent = "";
    ui.modalCard.appendChild(bar);

    let timer = null;
    function close(value) {
      if (timer) clearInterval(timer);
      document.removeEventListener("keydown", onKey, true);
      ui.modal.onclick = null;
      ui.modal.classList.add("hidden");
      ui.modalCard.textContent = "";
      if (opener && typeof opener.focus === "function") opener.focus();
      resolve(value);
    }
    function onKey(e) {
      if (e.key === "Escape") { e.preventDefault(); e.stopPropagation(); close(cfg.cancelValue); return; }
      if (e.key !== "Tab") return;
      const items = Array.prototype.slice.call(ui.modalCard.querySelectorAll("button:not(:disabled)"));
      if (!items.length) return;
      const i = items.indexOf(document.activeElement);
      const next = e.shiftKey ? (i <= 0 ? items.length - 1 : i - 1) : (i === items.length - 1 ? 0 : i + 1);
      e.preventDefault();
      items[next].focus();
    }
    if (cfg.expiresMs > 0) {
      const end = Date.now() + cfg.expiresMs;
      const tick = () => {
        const s = Math.max(0, Math.ceil((end - Date.now()) / 1000));
        note.textContent = t("Cert_ExpiresFormat", s);
        if (s === 0) close("expired");
      };
      tick();
      timer = setInterval(tick, 1000);
    }
    document.addEventListener("keydown", onKey, true);
    ui.modal.onclick = (e) => { if (e.target === ui.modal) close(cfg.cancelValue); };
    ui.modal.classList.remove("hidden");
    btns.firstElementChild.focus();
  });
}

function confirmOffer(d) {
  const lan = d.status === "pending_lan_cert";
  return openModal({
    tone: "warn",
    title: t(lan ? "Cert_Title" : "Deploy_Title"),
    text: t(lan ? "Cert_IntroFormat" : "Deploy_IntroFormat", hostOf(d.origin)),
    rows: lan
      ? certRows(d)
      : [[t("Cert_Server"), d.origin, true], [t("Deploy_Id"), d.deployment_id || d.observed_deployment_id, true]],
    expiresMs: Number(d.expires_in_ms) || 0,
    cancelValue: false,
    buttons: [{ label: t("Cert_CancelEsc"), value: false }, { label: t(lan ? "Cert_Trust" : "Deploy_Confirm"), value: true, primary: true }]
  });
}

// d: a route or a probe with its certificate. Two fingerprints when the certificate is not the trusted one.
function certRows(d) {
  const cert = d.certificate || {};
  const validity = cert.not_before || cert.not_after ? formatDate(cert.not_before) + " - " + formatDate(cert.not_after) : "";
  return [[t("Cert_Server"), d.origin, true], [t("Cert_Subject"), cert.subject], [t("Cert_Issuer"), cert.issuer], [t("Cert_Validity"), validity],
    [t("Cert_PinnedFingerprint"), formatFingerprint(cert.previous_fingerprint), true],
    [t(cert.previous_fingerprint ? "Cert_ObservedFingerprint" : "Cert_Fingerprint"), formatFingerprint(cert.fingerprint), true]];
}

// ---------- sign-in ----------
function setBusy(on) {
  state.busy = on;
  syncSubmitState();
}

async function onAuthenticated() {
  state.authenticated = true;
  ui.password.value = "";
  await loadRoutes();
  const r = selectedRoute();
  setMsg("ok", r && hasLatency(r) ? t("Login_SuccessFormat", r.latency_ms) : t("Login_Success"));
  // The host owns the hand-off to the main window after a successful session.
}

async function onLoginError(res, say) {
  const code = res.data.error_code;
  if (res.status === 426 || code === "client_upgrade_required") { await refreshUpdateStatus(); return; }
  if (["stale_offer", "network_zone_forbidden", "deployment_mismatch"].includes(code)) await loadRoutes();
  say(code === "stale_offer" ? "warn" : "error", code === "stale_offer" ? t("Login_StaleOffer") : code === "deployment_mismatch" ? t("Login_WrongServer") : errorText(res));
}

async function runLogin(endpointId, username, password, remember) {
  // The list stays usable meanwhile: an answer about this server is not written under another one the user picked.
  // When its row left the list and the selection moved by itself, the sign-in still says how it ended.
  state.pickedId = endpointId;
  const say = (kind, text) => { if (state.pickedId === endpointId) setMsg(kind, text); };
  let res = await call("POST", API.login, { endpoint_id: endpointId, step: "probe" });
  let sentCredentials = false;
  for (let guard = 0; guard < 6; guard++) {
    if (!res.ok) return onLoginError(res, say);
    const d = res.data;
    if (d.status === "authenticated") return await onAuthenticated();
    if (d.status === "ready" && !sentCredentials) {
      sentCredentials = true;
      res = await call("POST", API.login, { endpoint_id: endpointId, step: "credentials", offer_id: d.offer_id, username, password, remember });
      continue;
    }
    if (d.status === "pending_lan_cert" || d.status === "pending_deployment_confirm") {
      const accept = await confirmOffer(d);
      if (accept === "expired") { await loadRoutes(); say("warn", t("Login_StaleOffer")); return; }
      const step = d.status === "pending_lan_cert" ? "confirm_lan_cert" : "confirm_deployment";
      res = await call("POST", API.login, { endpoint_id: endpointId, step, offer_id: d.offer_id, accept });
      if (!accept) { await loadRoutes(); return; }
      continue;
    }
    await loadRoutes();
    say("error", WRONG_SERVER.includes(d.status) ? t("Login_WrongServer") : offlineText(state.routes.find((r) => r.endpoint_id === endpointId)));
    return;
  }
  say("error", t("Err_internal_error"));
}

async function onSubmit(e) {
  e.preventDefault();
  if (state.busy || state.authenticated) return;
  const r = selectedRoute();
  if (!r || r.status === "offline") { setMsg("error", offlineText(r)); return; }
  const username = ui.username.value.trim();
  const password = ui.password.value;
  if (!username || !password.trim()) { setMsg("error", t("Login_NeedCredentials")); return; }
  setBusy(true);
  try {
    await runLogin(r.endpoint_id, username, password, ui.remember.checked);
  } finally {
    state.busy = false;
    syncControls();
    // The modal returns focus to the submit button, which was disabled while busy.
    if (document.activeElement === document.body && !ui.submit.disabled) ui.submit.focus();
  }
}

// ---------- server settings ----------
function isLanHost(host) {
  const h = String(host || "").toLowerCase();
  if (h === "localhost" || h.endsWith(".local")) return true;
  if (/^(10\.|192\.168\.|127\.|100\.)/.test(h)) return true;
  const m = /^172\.(\d+)\./.exec(h);
  return !!m && Number(m[1]) >= 16 && Number(m[1]) <= 31;
}

// Client-side hint only; Core validates again on PUT (400 on bad input).
function normalizeOrigin(raw, editingIndex) {
  const val = String(raw || "").trim();
  if (!val) return { error: "Settings_UrlRequired" };
  if (/\s/.test(val)) return { error: "Settings_UrlNoSpaces" };
  const hasScheme = /^[a-zA-Z][a-zA-Z0-9+.-]*:\/\//.test(val);
  if (hasScheme && !/^https:\/\//i.test(val)) return { error: "Settings_UrlHttpsOnly" };
  const candidate = hasScheme ? val : "https://" + val;
  let parsed;
  try { parsed = new URL(candidate); } catch (e) { return { error: "Settings_UrlInvalid" }; }
  if (parsed.protocol !== "https:" || parsed.username || parsed.password || !parsed.hostname) return { error: "Settings_UrlInvalid" };
  if (parsed.port) {
    const p = Number(parsed.port);
    if (!Number.isInteger(p) || p < 1 || p > 65535) return { error: "Settings_UrlBadPort" };
  }
  const host = parsed.hostname;
  let validHost = false;
  if (host.toLowerCase() === "localhost") validHost = true;
  else if (/^\d{1,3}(\.\d{1,3}){3}$/.test(host)) validHost = host.split(".").every((n) => Number(n) <= 255);
  else if (/^[a-zA-Z0-9-]+(\.[a-zA-Z0-9-]+)+$/.test(host)) validHost = host.split(".").every((s) => s.length > 0 && !s.startsWith("-") && !s.endsWith("-"));
  if (!validHost) return { error: "Settings_UrlInvalid" };
  const authority = candidate.slice(8).split(/[/?#]/)[0];
  let port = parsed.port;
  if (!/:\d+$/.test(authority) && isLanHost(host)) port = "8443";
  const origin = "https://" + host + (port && port !== "443" ? ":" + port : "");
  const lower = origin.toLowerCase();
  if (state.draft.some((r, i) => i !== editingIndex && String(r.origin).replace(/\/+$/, "").toLowerCase() === lower)) return { error: "Settings_UrlDuplicate" };
  return { error: null, origin, host };
}

function deriveName(host) {
  const h = host.toLowerCase();
  return /^\d{1,3}(\.\d{1,3}){3}$/.test(host) || h === "localhost" || h.endsWith(".local") ? t("Settings_DerivedNasNameFormat", host) : host;
}

function newEndpointId() {
  const bytes = new Uint8Array(8);
  crypto.getRandomValues(bytes);
  return "custom-" + Array.prototype.map.call(bytes, (b) => ("0" + b.toString(16)).slice(-2)).join("");
}

// Ties a bad field to its message for screen readers; no message id clears it.
function markInvalid(input, messageId) {
  if (messageId) { input.setAttribute("aria-invalid", "true"); input.setAttribute("aria-describedby", messageId); }
  else { input.removeAttribute("aria-invalid"); input.removeAttribute("aria-describedby"); }
}
function markUnc(input, invalid) {
  input.classList.toggle("is-invalid", invalid);
  markInvalid(input, invalid ? "settingsMsg" : null);
}

function clearEpError() {
  markInvalid(ui.epUrl, null);
  ui.epForm.classList.remove("has-error");
  ui.epErr.classList.add("hidden");
  ui.epErr.textContent = "";
}

// The list is rebuilt on every change: put focus back on the card, or on Add when the card has no usable button.
function focusCard(index, action) {
  const card = ui.epList.children[index];
  const button = card && (card.querySelector('[data-action="' + action + '"]:not(:disabled)') || card.querySelector("button:not(:disabled)"));
  (button || ui.addEpBtn).focus();
}

function closeEpForm() {
  const index = state.editingIndex;
  state.editingIndex = -1;
  clearEpError();
  ui.epForm.classList.add("hidden");
  renderSettingsList();
  focusCard(index, "edit");
}

function fillUncInputs() {
  Object.keys(ui.unc).forEach((k) => {
    ui.unc[k].value = state.settings ? state.settings[k] || "" : "";
    markUnc(ui.unc[k], false);
  });
}

function showUncFields(open) {
  ui.uncToggle.setAttribute("aria-expanded", String(open));
  ui.uncFields.classList.toggle("hidden", !open);
  if (open) ui.uncFields.scrollIntoView({ block: "nearest" }); // they open below the server list, out of sight
  syncSettingsScrollbar();
}

// A problem in the folded section is never hidden: open it at the field.
function showUncProblem(input, text) {
  markUnc(input, true);
  setSettingsMsg("error", text);
  showUncFields(true);
  input.focus();
}

// Client-side hint only; Core checks the UNC form again on PUT /local/api/settings.
const UNC_ROOT = /^\\\\[^\\/:*?"<>|\s]+\\[^\\/:*?"<>|]+(\\[^\\/:*?"<>|]+)*\\?$/;

function checkUnc() {
  const bad = Object.values(ui.unc).filter((input) => {
    const value = input.value.trim();
    const invalid = !UNC_ROOT.test(value) || value.indexOf("..") >= 0;
    markUnc(input, invalid);
    return invalid;
  });
  if (bad.length) showUncProblem(bad[0], t("Settings_UncInvalid"));
  return !bad.length;
}

// Core refuses all three roots with one code. It always takes the hosts already stored, so a new host is the likely cause.
function refusedUnc() {
  const stored = Object.keys(ui.unc).map((k) => (state.settings || {})[k] || "");
  const host = (root) => root.trim().toLowerCase().split("\\")[2];
  const changed = Object.keys(ui.unc).filter((k, i) => ui.unc[k].value.trim() !== stored[i]).map((k) => ui.unc[k]);
  return changed.find((input) => !stored.some((root) => host(root) === host(input.value))) || changed[0];
}

function openSettings() {
  state.draft = state.routes.map((r) => ({ endpoint_id: r.endpoint_id, label: r.label, origin: r.origin, locked: !!r.locked }));
  state.draftRevision = state.revision; // a list that arrives later must make the save stale, not pass for this draft
  fillUncInputs();
  state.editingIndex = -1;
  clearEpError();
  setSettingsMsg("", "");
  state.checkShown = false;
  showCheck({});
  ui.epForm.classList.add("hidden");
  showView("settings");
  renderSettingsList();
  showUncFields(false);
  checkUnc();
}

function closeSettings() {
  showView("login");
  ui.settingsBtn.focus();
  renderRouteList();
  syncSubmitState();
}

function miniButton(action, iconName, label, extraClass, disabled) {
  const b = el("button", "btn-mini-icon" + (extraClass ? " " + extraClass : ""));
  b.type = "button";
  b.setAttribute("data-action", action);
  b.title = label;
  b.setAttribute("aria-label", label);
  b.disabled = disabled;
  b.appendChild(icon(iconName));
  return b;
}

function renderSettingsList() {
  if (ui.epForm.parentNode !== ui.settingsBody) ui.settingsBody.insertBefore(ui.epForm, ui.epList);
  ui.epList.textContent = "";
  const editingInPlace = state.editingIndex >= 0 && !ui.epForm.classList.contains("hidden");
  state.draft.forEach((r, idx) => {
    if (editingInPlace && state.editingIndex === idx) { ui.epList.appendChild(ui.epForm); return; }
    const card = el("div", "ep-card");
    const meta = el("div", "ep-meta");
    meta.append(clipped("div", "ep-name", r.label), clipped("div", "ep-url mono", r.origin));
    const actions = el("div", "ep-actions");
    const edit = miniButton("edit", "square-pen", t(r.locked ? "Settings_Locked" : "Settings_EditServer"), "", r.locked);
    const del = miniButton("delete", "trash-2", t(r.locked ? "Settings_Locked" : "Settings_DeleteServer"), "danger", r.locked || state.draft.length <= 1);
    // Keyboard and single-click way to do what dragging the card does; like dragging, off while a card is being edited.
    const up = miniButton("up", "chevron-down", t("Settings_MoveUpFormat", r.label), "", editingInPlace || idx === 0);
    const down = miniButton("down", "chevron-down", t("Settings_MoveDownFormat", r.label), "", editingInPlace || idx === state.draft.length - 1);
    [[up, idx - 1, "up"], [down, idx + 1, "down"]].forEach(([button, target, action]) => button.addEventListener("click", () => {
      state.draft.splice(target, 0, state.draft.splice(idx, 1)[0]);
      renderSettingsList();
      focusCard(target, action);
    }));
    edit.addEventListener("click", () => {
      state.editingIndex = idx;
      ui.epName.value = r.label;
      ui.epUrl.value = r.origin;
      clearEpError();
      ui.epForm.classList.remove("hidden");
      renderSettingsList();
      ui.epName.focus();
    });
    del.addEventListener("click", () => {
      if (state.draft.length <= 1) return;
      if (state.editingIndex === idx) { state.editingIndex = -1; clearEpError(); ui.epForm.classList.add("hidden"); }
      else if (state.editingIndex > idx) state.editingIndex -= 1;
      state.draft.splice(idx, 1);
      renderSettingsList();
      focusCard(Math.min(idx, state.draft.length - 1), "delete");
    });
    actions.append(up, down, edit, del);
    card.append(meta, actions);
    card.addEventListener("pointerdown", (ev) => {
      if (state.editingIndex >= 0 || ev.button !== 0 || ev.target.closest(".ep-actions")) return;
      startCardDrag(ev, card);
    });
    ui.epList.appendChild(card);
  });
  syncSettingsScrollbar();
}

function startCardDrag(downEv, cardEl) {
  let active = false, ghost = null, startRect = null, offsetY = 0;
  const startY = downEv.clientY, startX = downEv.clientX;
  const setY = (node, y, scale) => node.style.setProperty("transform", "translate3d(0, " + y + "px, 0)" + (scale ? " scale(" + scale + ")" : ""));

  function onMove(ev) {
    const dy = ev.clientY - startY, dx = ev.clientX - startX;
    if (!active) {
      if (Math.abs(dy) < 4 && Math.abs(dx) < 4) return;
      active = true;
      startRect = cardEl.getBoundingClientRect();
      offsetY = ev.clientY - startRect.top;
      ghost = cardEl.cloneNode(true);
      ghost.className = "ep-card ep-card-ghost";
      ghost.style.setProperty("left", startRect.left + "px");
      ghost.style.setProperty("top", startRect.top + "px");
      ghost.style.setProperty("width", startRect.width + "px");
      ghost.style.setProperty("height", startRect.height + "px");
      document.body.appendChild(ghost);
      cardEl.classList.add("is-placeholder");
    }
    setY(ghost, dy, 1.02);
    const centerY = ev.clientY - offsetY + startRect.height / 2;
    let cards = Array.prototype.slice.call(ui.epList.children);
    const from = cards.indexOf(cardEl);
    let target = from;
    cards.forEach((c, i) => {
      if (i === from) return;
      const rc = c.getBoundingClientRect(), mid = rc.top + rc.height / 2;
      if (i < from && centerY < mid) target = Math.min(target, i);
      else if (i > from && centerY > mid) target = Math.max(target, i);
    });
    if (target === from) return;
    const before = new Map();
    cards.forEach((c) => { if (c !== cardEl) before.set(c, c.getBoundingClientRect().top); });
    state.draft.splice(target, 0, state.draft.splice(from, 1)[0]);
    ui.epList.insertBefore(cardEl, target < from ? cards[target] : cards[target].nextSibling);
    cards = Array.prototype.slice.call(ui.epList.children);
    cards.forEach((c) => {
      if (c === cardEl) return;
      const shift = before.get(c) - c.getBoundingClientRect().top;
      if (!shift) return;
      c.style.setProperty("transition", "none");
      setY(c, shift);
      void c.offsetHeight;
      c.style.setProperty("transition", "transform 180ms cubic-bezier(0.32, 0.72, 0, 1)");
      setY(c, 0);
    });
  }

  function onUp() {
    window.removeEventListener("pointermove", onMove);
    window.removeEventListener("pointerup", onUp);
    window.removeEventListener("pointercancel", onUp);
    if (!active || !ghost) return;
    const snapY = cardEl.getBoundingClientRect().top - startRect.top;
    ghost.style.setProperty("transition", "transform 150ms cubic-bezier(0.32, 0.72, 0, 1), box-shadow 150ms ease");
    setY(ghost, snapY, 1);
    const g = ghost;
    ghost = null;
    setTimeout(() => { g.remove(); renderSettingsList(); }, 155);
  }

  window.addEventListener("pointermove", onMove);
  window.addEventListener("pointerup", onUp);
  window.addEventListener("pointercancel", onUp);
}

function saveEpForm() {
  const check = normalizeOrigin(ui.epUrl.value, state.editingIndex);
  if (check.error) {
    ui.epForm.classList.add("has-error");
    ui.epErr.textContent = t(check.error);
    ui.epErr.classList.remove("hidden");
    markInvalid(ui.epUrl, "epFormErr");
    ui.epUrl.focus();
    return;
  }
  const label = ui.epName.value.trim() || deriveName(check.host);
  if (state.editingIndex >= 0) Object.assign(state.draft[state.editingIndex], { label, origin: check.origin });
  else { state.draft.unshift({ endpoint_id: newEndpointId(), label, origin: check.origin, locked: false }); state.editingIndex = 0; }
  closeEpForm();
}

async function saveSettings() {
  if (!state.draft.length || !checkUnc()) return;
  const unc = {};
  Object.keys(ui.unc).forEach((k) => { unc[k] = ui.unc[k].value.trim(); });
  ui.saveSettings.disabled = true;
  const res = await call("PUT", API.routes, {
    expected_revision: state.draftRevision,
    routes: state.draft.map((r) => ({ endpoint_id: r.endpoint_id, label: r.label, origin: r.origin }))
  });
  if (res.ok) state.draftRevision = res.data.revision; // the draft is what was just saved, should the folders fail below
  const saved = res.ok ? await putSettings(Object.assign(unc, { theme_mode: state.theme })) : null;
  ui.saveSettings.disabled = false;
  ui.saveSettings.focus();
  if (res.ok && saved && saved.ok) {
    closeSettings();
    await loadRoutes();
    return;
  }
  if (saved && !saved.ok) {
    await loadRoutes();
    const refused = saved.status === 400 && refusedUnc();
    if (refused) showUncProblem(refused, errorText(saved));
    else setSettingsMsg("error", errorText(saved));
    return;
  }
  if (res.data.error_code === "stale_routes" && await loadRoutes()) {
    openSettings();
    setSettingsMsg("warn", t("Settings_StaleRoutes"));
    return;
  }
  setSettingsMsg("error", errorText(res));
}

// ---------- update ----------
let updateView = null;
const IN_FLIGHT = ["preparing", "ready_to_handoff", "handing_off"];

function syncUpdatePill() {
  const told = state.view === "settings" && state.updateFound; // the footer says it already
  ui.updatePill.classList.toggle("hidden", !state.softVersion || state.updateRequired || state.view === "update" || told);
}

function applyUpdateStatus(s) {
  if (!s || typeof s.state !== "string") return;
  state.update = s;
  if (typeof s.current_version === "string") state.currentVersion = s.current_version;
  if (s.state === "required") state.updateRequired = true;
  if (s.state === "optional_available") state.softVersion = s.latest_version || null;
  if (s.state === "up_to_date") state.softVersion = null;
  const gate = state.updateRequired || IN_FLIGHT.includes(s.state) || (state.userStartedUpdate && s.state === "checking");
  if (gate) {
    if (state.view !== "update") { state.viewBeforeUpdate = state.view; showView("update"); updateView.render(s, state.updateRequired); updateView.focus(); }
    else updateView.render(s, state.updateRequired);
    return;
  }
  const back = state.view === "update";
  if (back) showView(state.viewBeforeUpdate);
  const inSettings = state.view === "settings"; // its unsaved changes are still there
  if (back && !inSettings) { syncSubmitState(); ui.username.focus(); }
  const inFooter = inSettings && state.checkShown && s.state === "manifest_error"; // showCheck says it
  if (state.userStartedUpdate && !inFooter && (s.state === "failed" || s.state === "manifest_error")) (inSettings ? setSettingsMsg : setMsg)("error", t(s.error_key || "Update_Failed"));
  if (state.checkShown) showCheck(s);
  if (back && inSettings) ui.setUpdBtn.focus();
  state.userStartedUpdate = false;
  syncUpdatePill();
}

// The line beside the button in Settings: the running version until a check is asked for, then its result.
function showCheck(s) {
  const found = state.checkShown && s.state === "optional_available";
  const checking = state.checkShown && s.state === "checking";
  const [key, tone, version] = !state.checkShown ? ["Settings_CurrentVersion", "", state.currentVersion]
    : checking ? ["Settings_CheckingVersion", ""]
    : found ? ["Settings_NewVersion", "", s.latest_version]
    : s.state === "up_to_date" ? ["Settings_LatestVersion", "ok", s.current_version] : ["Settings_CheckFailed", "err"];
  state.updateFound = found;
  ui.setUpdBtn.textContent = t(found ? "Login_UpdateNow" : "Btn_CheckUpdate");
  ui.setUpdBtn.disabled = checking;
  ui.setUpdText.className = "set-upd-text" + (tone ? " " + tone : "");
  ui.setUpdText.textContent = ui.setUpdText.title = t(key, version || "");
  syncUpdatePill();
}

async function checkFromSettings() {
  if (state.updateFound) { updateAction(API.updateStart); return; }
  state.checkShown = true;
  setSettingsMsg("", ""); // it stands where the result goes
  showCheck({ state: "checking" });
  const res = await call("POST", API.updateCheck, chosenRoute());
  if (res.ok) applyUpdateStatus(res.data); else showCheck({ state: "manifest_error" });
  if (document.activeElement === document.body) ui.setUpdBtn.focus(); // it was disabled meanwhile
}

// Core asks the server chosen in this window and no other; a required update may come from any confirmed one.
const chosenRoute = () => (state.selectedId && !state.updateRequired ? { endpoint_id: state.selectedId } : undefined);

async function refreshUpdateStatus() {
  const res = await call("GET", API.updateStatus);
  if (res.ok) applyUpdateStatus(res.data);
  return res.ok;
}

async function updateAction(path) {
  if (path === API.updateStart) state.userStartedUpdate = true;
  const res = await call("POST", path, path === API.updateExit ? undefined : chosenRoute());
  if (res.ok && res.data && typeof res.data.state === "string") { applyUpdateStatus(res.data); return; }
  if (res.ok) { await refreshUpdateStatus(); return; }
  if (state.view === "update" && state.update) {
    updateView.render(Object.assign({}, state.update, { state: "failed", error_key: res.status === 0 ? "Login_LocalHostUnreachable" : (res.data.message || "Update_Failed"), can_retry: true }), state.updateRequired);
  } else {
    state.userStartedUpdate = false;
    setMsg("error", errorText(res));
  }
}

async function offerSoftUpdate() {
  const go = await openModal({
    title: t("Update_AvailableTitle"),
    text: t("Login_SoftUpdateBanner", state.softVersion),
    rows: [[t("Update_CurrentVersion"), state.currentVersion], [t("Update_LatestVersion"), state.softVersion]],
    cancelValue: false,
    buttons: [{ label: t("Update_Later"), value: false }, { label: t("Login_UpdateNow"), value: true, primary: true }]
  });
  if (go === true) await updateAction(API.updateStart);
}

// ---------- lifecycle ----------
function parseJson(text) {
  try { return JSON.parse(text); } catch (e) { return null; }
}

function openLifecycle() {
  const q = "?window=" + encodeURIComponent(WINDOW_ID) + "&document=" + encodeURIComponent(DOCUMENT_ID);
  const es = new EventSource(API.lifecycleStream + q);
  // App mode (Win7) cannot be steered by the host: it asks the page to load what belongs here now.
  es.addEventListener("local.window", (e) => { if ((parseJson(e.data) || {}).state === "reload") location.replace(location.pathname); });
  es.addEventListener("local.update_status", (e) => applyUpdateStatus(parseJson(e.data)));
  es.addEventListener("server.hello", (e) => {
    const v = softUpdateFromHello(state.currentVersion, parseJson(e.data));
    if (v) { state.softVersion = v; syncUpdatePill(); }
  });
  window.addEventListener("pagehide", () => {
    es.close();
    const headers = bridgeHeaders();
    headers["Content-Type"] = "application/json";
    // Secondary signal only: may arrive late or never (spec section 2).
    fetch(API.lifecycleClose, { method: "POST", keepalive: true, credentials: "same-origin", headers, body: "{}" }).catch(() => {});
  });
}

// ---------- wiring ----------
function bind() {
  document.querySelectorAll(".theme-seg [data-theme-choice]").forEach((b) => b.addEventListener("click", () => chooseTheme(b.getAttribute("data-theme-choice"))));
  if (darkQuery) darkQuery.addEventListener("change", () => { if (state.theme === "auto") setTheme("auto"); });
  ui.settingsBtn.addEventListener("click", () => (state.view === "settings" ? closeSettings() : openSettings()));
  document.addEventListener("keydown", (e) => {
    // One handler closes only the innermost layer; dialogs stop the key before it gets here.
    if (e.key !== "Escape" || state.view !== "settings") return;
    if (ui.epForm.classList.contains("hidden")) closeSettings(); else closeEpForm();
  });
  ui.form.addEventListener("submit", onSubmit);
  ui.probeBtn.addEventListener("click", probeAgain);
  ui.adminToggle.addEventListener("click", () => showAdminDetails(ui.adminToggle.getAttribute("aria-expanded") !== "true"));
  ui.username.addEventListener("input", clearMsg);
  ui.password.addEventListener("input", clearMsg);
  ui.pwToggle.addEventListener("click", () => {
    const show = ui.password.type === "password";
    ui.password.type = show ? "text" : "password";
    const label = t(show ? "Login_HidePassword" : "Login_ShowPassword");
    ui.pwToggle.title = label;
    ui.pwToggle.setAttribute("aria-label", label);
    ui.pwToggle.setAttribute("aria-pressed", String(show));
    ui.pwToggle.replaceChild(icon(show ? "eye-off" : "eye"), ui.pwToggle.firstChild);
  });
  bindOverlay(ui.routeList, ui.routeShell, syncRouteScrollbar);
  bindOverlay(ui.settingsBody, ui.settingsView, syncSettingsScrollbar);
  ui.addEpBtn.addEventListener("click", () => {
    state.editingIndex = -1;
    ui.epName.value = "";
    ui.epUrl.value = "";
    clearEpError();
    ui.epForm.classList.remove("hidden");
    renderSettingsList();
    ui.settingsBody.scrollTop = 0;
    ui.epName.focus();
  });
  ui.uncToggle.addEventListener("click", () => showUncFields(ui.uncToggle.getAttribute("aria-expanded") !== "true"));
  ui.epCancel.addEventListener("click", closeEpForm);
  ui.epSave.addEventListener("click", saveEpForm);
  ui.epName.addEventListener("input", clearEpError);
  ui.epUrl.addEventListener("input", clearEpError);
  Object.keys(ui.unc).forEach((k) => ui.unc[k].addEventListener("input", () => markUnc(ui.unc[k], false)));
  ui.epName.addEventListener("keydown", (e) => {
    if (e.key === "Enter") { e.preventDefault(); if (ui.epUrl.value.trim()) saveEpForm(); else ui.epUrl.focus(); }
  });
  ui.epUrl.addEventListener("keydown", (e) => {
    if (e.key === "Enter") { e.preventDefault(); saveEpForm(); }
  });
  ui.setUpdBtn.addEventListener("click", checkFromSettings);
  ui.saveSettings.addEventListener("click", saveSettings);
  ui.updatePill.addEventListener("click", offerSoftUpdate);
  updateView = createUpdateView(ui.updateView, {
    t,
    onStart: () => updateAction(API.updateStart),
    onExit: () => updateAction(API.updateExit),
    onCheck: () => updateAction(API.updateCheck)
  });
}

// The window has a fixed size and Chrome --app= has no switch against zoom: a zoomed page would be cut off.
window.addEventListener("wheel", (e) => { if (e.ctrlKey) e.preventDefault(); }, { passive: false });
window.addEventListener("keydown", (e) => { if (e.ctrlKey && "+=-_0".includes(e.key)) e.preventDefault(); });

// In Chrome --app= a file dropped on the page would open in place of the app.
["dragover", "drop"].forEach((n) => window.addEventListener(n, (e) => e.preventDefault()));

async function init() {
  applyStaticText();
  setTheme(document.documentElement.dataset.theme || "auto"); // the host sent the saved one
  bind();
  takeEndReason();
  syncSubmitState();
  openLifecycle();
  await refreshUpdateStatus();
  if (state.updateRequired) return;
  await loadSettings();
  const resumed = await call("POST", API.resume);
  if (resumed.status === 426) { await refreshUpdateStatus(); return; }
  if (resumed.ok && resumed.data.status === "authenticated") await onAuthenticated();
  else await loadRoutes();
}

init();
