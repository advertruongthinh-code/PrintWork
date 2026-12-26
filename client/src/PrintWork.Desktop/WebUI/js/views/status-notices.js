// Server link, urgent alerts and updates on the Office page (spec items 9, 12). Each one stays until it is over or the user acts on it.
import { API, $, t, call, errorText, lookUp, orderName, store, loadCatalogs } from "../core/store.js";
import { setNotice } from "../core/notice-bar.js";
import { showToast } from "../core/confirm-modal.js";
import { createUpdateView, softUpdateFromHello } from "./update-view.js";

const ALERT_TEXT = {
  file_replaced: () => t("Alert_file_replaced"),
  printer_changed: () => t("Alert_printer_changed"),
  order_cancelled: () => t("Alert_order_cancelled"),
  order_reopened: () => t("Alert_order_reopened"),
  offline_conflict: () => t("Alert_offline_conflict")
};
// The server also alerts the office that made the change, without naming it. An alert that fits a write of this page is held until
// the answer: it is dropped when the write went through, for up to 10 s after it, and shown when that order was refused.
const ALERT_OF_ACTION = { "replace-file": "file_replaced", "change-printer": "printer_changed", reopen: "order_reopened", cancel: "order_cancelled", "soft-delete": "order_cancelled" };
const OWN_MS = 10000;

// app: {pinInspector(), views}
export function createStatusNotices(app) {
  // ---------- Link to the NAS ----------
  let nasNow = {};
  let cached = false; // the board on screen is the copy saved on this machine
  function nas(d) {
    nasNow = d;
    const off = [["DS923+", d.ds923], ["DS918+", d.ds918]].filter((x) => x[1] === "offline").map((x) => x[0]);
    const lost = off.length ? t("Office_NasOffline", off.join(", ")) : "";
    const working = store.user && store.user.role === "operator" && (cached || d.ds923 === "offline"); // the workshop goes on without DS923+
    // Another server group is no lost line: waiting does not help, so it goes before both offline texts.
    const wrong = d.error ? errorText({ status: 409, data: { error_code: d.error } }) : "";
    setNotice("nas", wrong ? { danger: true, text: wrong } : working ? { danger: true, text: t("Offline_BannerTitle"), detail: d.ds918 === "offline" ? lost : "" } : lost ? { danger: true, text: lost } : null);
  }
  const offline = (on) => { cached = on; nas(nasNow); };

  // ---------- Stream from the host on this machine ----------
  const link = (up) => setNotice("stream", up ? null : { danger: true, text: t("Office_StreamLost") });

  // ---------- Names from the catalogs ----------
  store.on("catalogs", (known) => {
    store.namesMissing = !known;
    setNotice("catalogs", known ? null : { text: t("Office_CatalogsDown"), actions: [[t("Update_Retry"), retryCatalogs]] });
  });
  async function retryCatalogs() {
    const res = await loadCatalogs();
    if (!res.ok) { showToast(errorText(res)); return; }
    (app.views.orders || app.views.kanban).reload();
    app.views.calendar.refresh();
    app.views.inspector.touched(null);
  }

  // ---------- Urgent alerts: one line, the newest first ----------
  let alerts = []; // {id, kind, name, asked, exists}
  const own = new Map(); // "kind:order id" -> {until, held}, from sending the change to its alert
  store.on("write", (w) => {
    const m = /^\/local\/api\/orders\/(\d+|batch)\/([a-z-]+)$/.exec(w.path);
    const kind = m && ALERT_OF_ACTION[m[2]];
    if (!kind) return;
    const refused = w.done ? (w.data.failed || []).map((f) => f.id) : [];
    (m[1] === "batch" ? w.body.items.map((i) => i.id) : [Number(m[1])]).forEach((id) => {
      const key = kind + ":" + id;
      if (!w.done && !w.failed) { own.set(key, { until: Infinity, held: false }); return; }
      const held = Boolean(own.get(key)) && own.get(key).held;
      own.delete(key);
      if (w.failed || refused.indexOf(id) >= 0) {
        if (held) alert(id, kind);
      } else if (!held) own.set(key, { until: Date.now() + OWN_MS, held: false });
    });
  });
  function alert(id, kind) {
    const mark = own.get(kind + ":" + id);
    if (mark && mark.until === Infinity) { mark.held = true; return; }
    own.delete(kind + ":" + id);
    if ((mark && Date.now() < mark.until) || !ALERT_TEXT[kind]) return;
    const row = store.rows.find((r) => r.id === id); // now: an order that was deleted has none at the next redraw
    alerts = [{ id, kind, name: row ? orderName(row) : "", exists: true }].concat(alerts.filter((a) => a.id !== id || a.kind !== kind));
    renderAlerts();
  }
  async function look(a) {
    a.asked = true;
    const { exists, name } = await lookUp(a.id);
    a.name = name || a.name;
    a.exists = a.exists && exists;
    renderAlerts();
  }
  ["orders_changed", "order_deleted"].forEach((evt) => store.on(evt, (d) => {
    const changed = [].concat(d.order_ids || d.order_id);
    alerts.filter((a) => a.asked && changed.indexOf(a.id) >= 0).forEach(look);
  }));
  store.on("opened", (o) => { alerts = alerts.filter((a) => a.id !== o.id); renderAlerts(); });
  function renderAlerts() {
    if (!alerts.length) { setNotice("alerts", null); return; }
    const { id, kind, name, asked, exists } = alerts[0];
    if (!asked) look(alerts[0]);
    const next = () => { alerts.shift(); renderAlerts(); };
    setNotice("alerts", {
      danger: true, text: (name ? name + ": " : "") + ALERT_TEXT[kind](),
      detail: alerts.length > 1 ? t("Office_AlertMore", alerts.length - 1) : "",
      actions: (exists ? [[t("HiddenAlert_ViewNow"), () => { next(); app.pinInspector(); app.views.inspector.showFor([id]); }]] : []).concat([[t("Btn_Close"), next]])
    });
  }

  // ---------- Updates: a line for an optional one, the gate for a required or running one ----------
  let version = "";
  let required = false;
  let started = false;
  let last = null;
  const gate = $("pwUpdateGate");
  const view = createUpdateView($("pwUpdateView"), { t, onStart: () => act(API.updateStart), onExit: () => act(API.updateExit), onCheck: () => act(API.updateCheck) });
  function offer(latest) {
    setNotice("update", latest ? { text: t("Login_SoftUpdateBanner", latest), actions: [[t("Login_UpdateNow"), () => act(API.updateStart)], [t("Update_Later"), () => offer(null)]] } : null);
  }
  function update(s) {
    if (typeof s.state !== "string") return;
    last = s;
    version = s.current_version || version;
    if (s.state === "required") required = true;
    const open = required || ["preparing", "ready_to_handoff", "handing_off"].indexOf(s.state) >= 0 || (started && s.state === "checking");
    const was = !gate.classList.contains("hidden");
    gate.classList.toggle("hidden", !open);
    document.querySelector(".app-shell").inert = open;
    if (open) {
      view.render(s, required);
      if (!was) view.focus();
      return;
    }
    if (started && (s.state === "failed" || s.state === "manifest_error")) showToast(t(s.error_key || "Update_Failed"));
    started = false;
    if (s.state === "optional_available") offer(s.latest_version);
    else if (s.state === "up_to_date") offer(null);
  }
  async function act(path) {
    if (path === API.updateStart) started = true;
    const res = await call("POST", path);
    if (res.ok) { update(res.data); return; }
    if (gate.classList.contains("hidden")) { started = false; showToast(errorText(res)); return; }
    view.render(Object.assign({}, last, { state: "failed", error_key: res.data.message || "Login_LocalHostUnreachable", can_retry: true }), required);
  }
  async function readUpdate() {
    const res = await call("GET", API.updateStatus);
    if (res.ok) update(res.data);
  }
  store.on("upgrade-required", readUpdate);

  return { nas, offline, link, alert, update, readUpdate, locked: () => required, hello: (d) => { const latest = softUpdateFromHello(version, d); if (latest) offer(latest); } };
}
