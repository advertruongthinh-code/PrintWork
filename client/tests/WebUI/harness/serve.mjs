// Test-only mock of the Desktop loopback host for Web UI QA screenshots. Not shipped.
// Usage: node client/tests/WebUI/harness/serve.mjs [port, 0 = any]  then open http://127.0.0.1:<port>/ui/<scenario>/
// Scenarios: slow-routes (GET routes waits for /qa/release; /qa/hold starts holding in any scenario), mockup, lan-ok, lan-confirm, cert-mismatch, soft-update, update-required, update-progress.
// Same wire shapes as NativeBridgeController; the dictionary is read from the real Strings.resx.
import http from "node:http";
import { readFileSync, existsSync } from "node:fs";
import { join, extname, normalize, dirname } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));
const repo = join(here, "..", "..", "..", "..");
const webui = join(repo, "client", "src", "PrintWork.Desktop", "WebUI");
const mockups = join(repo, "docs", "designs", "mockups");
const resx = readFileSync(join(repo, "client", "src", "PrintWork.Desktop", "Resources", "Strings.resx"), "utf8");
const XML_ENTITIES = { "&amp;": "&", "&lt;": "<", "&gt;": ">", "&quot;": '"', "&apos;": "'" };
const dict = JSON.stringify(Object.fromEntries(Array.from(
  resx.matchAll(/<data name="([^"]+)"[^>]*>\s*<value>([\s\S]*?)<\/value>/g),
  (m) => [m[1], m[2].replace(/&(amp|lt|gt|quot|apos);/g, (e) => XML_ENTITIES[e])])));
const baseRoutes = JSON.parse(readFileSync(join(here, "routes-mock.json"), "utf8"));
const port = Number(process.argv[2] || 4917);
const CSP = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; object-src 'none'";
const MIME = { ".html": "text/html; charset=utf-8", ".css": "text/css; charset=utf-8", ".js": "application/javascript; charset=utf-8" };

let scenario = "lan-ok";
let routes = [];
let revision = 1;
let settings = null;
let held = null; // while set, GET routes waits for it
let release = () => {};
function hold() { held = new Promise((resolve) => { release = () => { held = null; resolve(); }; }); }
const CERT = { subject: "CN=ds923.adver-tt.local", issuer: "CN=ADVER-TT-CA, DC=adver-tt, DC=local", not_before: "2026-01-05T00:00:00Z", not_after: "2027-01-05T00:00:00Z", fingerprint: "3fa91c0e7b2d4e8a9c11f05b6d2e7a3c84f0b1d29e6a7c5b3d8f2e4a6c9b1d07", previous_fingerprint: null };
const PINNED = "9b74c9897bac770ffc029102a200c5de3a1f6e8d2c4b7a90e1f3d5c7b9a2e4f6";

function resetScenario(name, theme) {
  scenario = name;
  release();
  if (name === "slow-routes") hold();
  routes = baseRoutes.map((r) => Object.assign({}, r));
  // "mockup" reproduces the mockup's four sample rows exactly, for pixel comparison only.
  if (name === "mockup") routes = routes.slice(0, 4).map((r) => Object.assign(r, { locked: false }));
  if (name === "lan-confirm") Object.assign(routes[0], { status: "pending_lan_cert", latency_ms: null });
  if (name === "cert-mismatch") Object.assign(routes[0], { status: "lan_cert_mismatch", latency_ms: null });
  revision = 1;
  settings = { workshop_unc_root: "\\\\192.168.1.10\\SanXuat", office_dropzone_unc_root: "\\\\10.0.0.10\\XuatFile", office_sanxuat_unc_root: "\\\\10.0.0.10\\SanXuat", theme_mode: theme };
}

function updateStatus() {
  const base = { current_version: "0.8.0", latest_version: "0.9.2", min_supported_version: "0.7.0", progress_percent: 0, error_key: null, can_retry: false, can_exit: true };
  if (scenario === "soft-update") return Object.assign(base, { state: "optional_available" });
  if (scenario === "update-required") return Object.assign(base, { state: "required", min_supported_version: "0.9.0", can_retry: true });
  if (scenario === "update-progress") return Object.assign(base, { state: "preparing", min_supported_version: "0.9.0", progress_percent: 42, can_exit: false });
  return Object.assign(base, { state: "up_to_date", latest_version: "0.8.0" });
}

function send(res, status, body, type) {
  res.writeHead(status, { "Content-Type": type || "application/json; charset=utf-8", "Cache-Control": "no-store", "Content-Security-Policy": CSP, "X-Content-Type-Options": "nosniff" });
  res.end(typeof body === "string" || Buffer.isBuffer(body) ? body : JSON.stringify(body));
}

function readBody(req) {
  return new Promise((resolve) => {
    let s = "";
    req.on("data", (c) => { s += c; });
    req.on("end", () => { try { resolve(s ? JSON.parse(s) : {}); } catch (e) { resolve({}); } });
  });
}

async function api(req, res, path) {
  if (req.headers["x-printwork-local-token"] !== "qa-csrf") return send(res, 403, { error_code: "local_origin_rejected", message: "" });
  if (path === "/local/api/update/status") return send(res, 200, updateStatus());
  if (path === "/local/api/update/start") return send(res, 200, Object.assign(updateStatus(), { state: "preparing", progress_percent: 42, can_exit: false }));
  if (path === "/local/api/update/check" || path === "/local/api/update/exit") return send(res, 200, updateStatus());
  if (path === "/local/api/auth/resume") return send(res, 200, { status: "unauthenticated" });
  if (path === "/local/api/settings" && req.method === "GET") return send(res, 200, settings);
  if (path === "/local/api/settings" && req.method === "PUT") {
    const body = await readBody(req);
    if (!["light", "dark", "auto"].includes(body.theme_mode)) return send(res, 400, { error_code: "validation_failed", message: "Err_validation_failed" });
    settings = body;
    return send(res, 200, settings);
  }
  if (path === "/local/api/routes" && req.method === "GET") { await held; return send(res, 200, { revision: "r" + revision, routes }); }
  if (path === "/local/api/routes" && req.method === "PUT") {
    const body = await readBody(req);
    if (body.expected_revision !== "r" + revision) return send(res, 409, { error_code: "stale_routes", message: "" });
    routes = body.routes.map((r) => Object.assign({ locked: false, status: "online", latency_ms: 30 }, routes.find((x) => x.endpoint_id === r.endpoint_id) || {}, r));
    revision++;
    return send(res, 200, { revision: "r" + revision, routes });
  }
  if (path === "/local/api/auth/login") {
    const body = await readBody(req);
    const route = routes.find((r) => r.endpoint_id === body.endpoint_id);
    if (!route) return send(res, 404, { error_code: "not_found", message: "" });
    if (body.step === "probe") {
      if (route.status === "pending_lan_cert") return send(res, 200, { status: "pending_lan_cert", origin: route.origin, certificate: CERT, offer_id: "offer-cert", expires_in_ms: 30000 });
      if (route.status === "lan_cert_mismatch") return send(res, 200, { status: "lan_cert_mismatch", origin: route.origin, certificate: Object.assign({}, CERT, { previous_fingerprint: PINNED }) });
      return send(res, 200, { status: "ready", origin: route.origin, offer_id: "offer-ready", expires_in_ms: 30000 });
    }
    if (body.step === "confirm_lan_cert") {
      if (body.accept) Object.assign(route, { status: "online" });
      return send(res, 200, body.accept ? { status: "ready", origin: route.origin, offer_id: "offer-ready", expires_in_ms: 30000 } : { status: "cancelled" });
    }
    if (body.step === "credentials") {
      if (body.password === "wrong") return send(res, 401, { error_code: "ad_invalid_credentials", message: "Err_ad_invalid_credentials" });
      return send(res, 200, { status: "authenticated", user: { username: body.username, display_name: body.username, role: "coordinator" }, deployment_id: "0b1e7f7a-6a3d-4c55-9a51-2f8f0c3d9e11" });
    }
    return send(res, 400, { error_code: "validation_failed", message: "" });
  }
  if (path === "/local/api/lifecycle/close") return send(res, 204, "");
  return send(res, 404, { error_code: "not_found", message: "" });
}

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, "http://127.0.0.1");
  const path = url.pathname;
  if (path === "/local/i18n.js") return send(res, 200, "export const I18N = " + dict + ";\n", MIME[".js"]);
  if (path === "/local/api/lifecycle/stream") {
    res.writeHead(200, { "Content-Type": "text/event-stream", "Cache-Control": "no-store" });
    res.write(": open\n\n");
    if (scenario === "soft-update") res.write("event: server.hello\ndata: " + JSON.stringify({ latest_version: "0.9.2", min_supported_version: "0.7.0" }) + "\n\n");
    const hb = setInterval(() => res.write(": hb\n\n"), 15000);
    req.on("close", () => clearInterval(hb));
    return;
  }
  if (path === "/qa/hold" || path === "/qa/release") { if (path === "/qa/hold") hold(); else release(); return send(res, 204, ""); }
  if (path.startsWith("/local/api/")) return api(req, res, path);
  const ui = /^\/ui\/([a-z-]+)\/$/.exec(path);
  if (ui) {
    resetScenario(ui[1], url.searchParams.get("theme") || "light");
    const html = readFileSync(join(webui, "login.html"), "utf8").replace("<head>", '<head>\n<meta name="pw-csrf" content="qa-csrf">\n<meta name="pw-window" content="0123456789abcdef0123456789abcdef">\n<meta name="pw-document" content="fedcba9876543210fedcba9876543210">');
    return send(res, 200, html, MIME[".html"]);
  }
  if (path.startsWith("/mockups/")) {
    const file = normalize(join(mockups, path.slice("/mockups/".length)));
    if (!file.startsWith(mockups) || !existsSync(file)) return send(res, 404, "", "text/plain");
    res.writeHead(200, { "Content-Type": MIME[extname(file)] || "application/octet-stream" });
    return res.end(readFileSync(file));
  }
  const file = normalize(join(webui, path));
  if (!file.startsWith(webui) || !MIME[extname(file)] || !existsSync(file)) return send(res, 404, "", "text/plain");
  return send(res, 200, readFileSync(file), MIME[extname(file)]);
}).listen(port, "127.0.0.1", () => console.log("http://127.0.0.1:" + server.address().port + "/ui/lan-ok/"));
