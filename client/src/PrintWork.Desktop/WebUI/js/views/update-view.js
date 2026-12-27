// Update gate (HTTP 426) and update progress view. Shared by login.html now and app.html later.
// Status schema follows GET /local/api/update/status (docs/designs/printwork-client-v2-webui.md item 9).
import { icon } from "../../assets/lucide-icons.js";

const SEMVER = /^v?(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$/;

// SemVer 2.0 precedence. Returns -1, 0, 1, or null when either side is not a version.
export function compareVersions(a, b) {
  const ma = SEMVER.exec(String(a || "").trim());
  const mb = SEMVER.exec(String(b || "").trim());
  if (!ma || !mb) return null;
  for (let i = 1; i <= 3; i++) {
    const d = Number(ma[i]) - Number(mb[i]);
    if (d !== 0) return d < 0 ? -1 : 1;
  }
  const pa = ma[4], pb = mb[4];
  if (!pa && !pb) return 0;
  if (!pa) return 1;
  if (!pb) return -1;
  const xa = pa.split("."), xb = pb.split(".");
  for (let i = 0; i < Math.max(xa.length, xb.length); i++) {
    if (xa[i] === undefined) return -1;
    if (xb[i] === undefined) return 1;
    const na = /^\d+$/.test(xa[i]), nb = /^\d+$/.test(xb[i]);
    if (na && nb) {
      const d = Number(xa[i]) - Number(xb[i]);
      if (d !== 0) return d < 0 ? -1 : 1;
    } else if (na !== nb) {
      return na ? -1 : 1;
    } else if (xa[i] !== xb[i]) {
      return xa[i] < xb[i] ? -1 : 1;
    }
  }
  return 0;
}

// server.hello only drives the soft notice; the mandatory lock stays with Core (HTTP 426).
export function softUpdateFromHello(currentVersion, hello) {
  if (!hello) return null;
  const newer = compareVersions(hello.latest_version, currentVersion) === 1;
  const supported = compareVersions(currentVersion, hello.min_supported_version) !== -1;
  return newer && supported ? hello.latest_version : null;
}

const BUSY_STATES = ["checking", "preparing", "ready_to_handoff", "handing_off"];
const PROGRESS_STATES = ["preparing", "ready_to_handoff", "handing_off"];
const STATE_LABEL = {
  required: "Update_Ready",
  checking: "Update_Checking",
  preparing: "Update_Preparing",
  ready_to_handoff: "Update_ReadyToHandoff",
  handing_off: "Update_HandingOff"
};

function el(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

export function createUpdateView(root, { t, onStart, onExit, onCheck }) {
  root.textContent = "";
  const head = el("div", "upd-head");
  const badge = el("span", "upd-icon");
  badge.appendChild(icon("circle-arrow-up"));
  const title = el("div", "upd-title");
  title.id = "updTitle";
  title.tabIndex = -1;
  head.append(badge, title);
  const text = el("p", "upd-text");
  const kv = el("dl", "kv-list");
  const progressLabel = el("div", "upd-progress-label");
  const progressText = el("span");
  const progressPct = el("span", "num");
  progressLabel.append(progressText, progressPct);
  const progress = el("div", "upd-progress");
  progress.setAttribute("role", "progressbar");
  progress.setAttribute("aria-valuemin", "0");
  progress.setAttribute("aria-valuemax", "100");
  progress.setAttribute("aria-labelledby", "updTitle");
  const fill = el("div", "upd-progress-fill");
  progress.appendChild(fill);
  const msg = el("div", "form-err");
  msg.setAttribute("role", "alert");
  msg.setAttribute("aria-live", "polite");
  const actions = el("div", "upd-actions");
  const exitBtn = el("button", "btn", t("Update_Exit"));
  exitBtn.type = "button";
  const primaryBtn = el("button", "btn btn-primary");
  primaryBtn.type = "button";
  actions.append(exitBtn, primaryBtn);
  root.append(head, text, kv, progressLabel, progress, msg, actions);
  root.setAttribute("aria-labelledby", "updTitle");

  let current = null;
  exitBtn.addEventListener("click", () => onExit());
  primaryBtn.addEventListener("click", () => (current && current.state === "manifest_error" ? onCheck() : onStart()));

  function row(labelKey, value) {
    if (!value) return;
    const r = el("div", "kv-row");
    r.append(el("dt", "", t(labelKey)), el("dd", "num", value));
    kv.appendChild(r);
  }

  function focus() {
    (!primaryBtn.disabled ? primaryBtn : !exitBtn.disabled ? exitBtn : title).focus();
  }

  function render(status, required) {
    const focused = root.contains(document.activeElement) ? document.activeElement : null;
    current = status;
    const state = status.state;
    title.textContent = t(required ? "Update_GateTitle" : "Update_AvailableTitle");
    text.textContent = required ? t("Update_GateMessage") : t("Login_SoftUpdateBanner", status.latest_version || "");
    kv.textContent = "";
    row("Update_CurrentVersion", status.current_version);
    row("Update_MinVersion", status.min_supported_version);
    row("Update_LatestVersion", status.latest_version);

    const showProgress = PROGRESS_STATES.includes(state);
    // Core stays on "required" when the manifest cannot be read under the lock; the error says so.
    const failed = state === "failed" || state === "manifest_error" || (state === "required" && Boolean(status.error_key));
    const label = failed ? null : STATE_LABEL[state];
    const pct = state === "preparing" ? Math.max(0, Math.min(100, Number(status.progress_percent) || 0)) : 100;
    progressLabel.classList.toggle("hidden", !label);
    progress.classList.toggle("hidden", !showProgress);
    progressText.textContent = label ? t(label) : "";
    progressPct.textContent = showProgress ? pct + "%" : "";
    fill.style.setProperty("width", pct + "%");
    progress.setAttribute("aria-valuenow", String(pct));

    msg.className = failed ? "form-err error" : "form-err";
    msg.textContent = failed ? t(status.error_key || "Update_Failed") : "";

    primaryBtn.textContent = t(failed ? "Update_Retry" : "Login_UpdateNow");
    primaryBtn.disabled = BUSY_STATES.includes(state) || (failed && status.can_retry !== true);
    exitBtn.disabled = status.can_exit !== true;
    // A focused button that turns disabled would drop focus to the page body. The title keeps it while the update runs: on Exit a second Enter would close the program.
    if (focused && (focused === title || focused.disabled)) {
      if (BUSY_STATES.includes(state)) title.focus(); else focus();
    }
  }

  return { render, focus };
}
