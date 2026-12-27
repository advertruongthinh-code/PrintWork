// Minimal Chrome DevTools Protocol client for Web UI tests: node:net + node:crypto WebSocket (RFC 6455), no npm packages.
import net from "node:net";
import crypto from "node:crypto";
import { spawn } from "node:child_process";
import { mkdtempSync, readdirSync, readFileSync, existsSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

const STD_PATHS = [
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
  "/usr/bin/google-chrome",
  "/usr/bin/chromium",
  "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
];

// PW_QA_CHROME is the contract (spec section 7); a standard install is the local fallback.
export function resolveChrome() {
  if (process.env.PW_QA_CHROME) {
    if (!existsSync(process.env.PW_QA_CHROME)) throw new Error("PW_QA_CHROME does not exist: " + process.env.PW_QA_CHROME);
    return process.env.PW_QA_CHROME;
  }
  const found = STD_PATHS.find((p) => existsSync(p));
  if (!found) throw new Error("Set PW_QA_CHROME to a Chrome executable (no standard install found).");
  return found;
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function isRunning(pid) {
  try { process.kill(pid, 0); return true; } catch (e) { return e.code !== "ESRCH"; }
}

// A run that is killed cannot clean up, so the next one removes the profiles whose owner, named by its pid, is gone.
export function createProfile() {
  for (const name of readdirSync(tmpdir())) {
    const owner = /^pw-profile-(\d+)-/.exec(name);
    if (!owner || isRunning(Number(owner[1]))) continue;
    try { rmSync(join(tmpdir(), name), { recursive: true, force: true }); } catch (e) { /* its Chrome is still going down: the next run takes it */ }
  }
  return mkdtempSync(join(tmpdir(), "pw-profile-" + process.pid + "-"));
}

// On a busy machine the child processes of Chrome hold the profile for many seconds after the browser process is gone.
export async function removeProfile(dir) {
  for (const end = Date.now() + 30000; existsSync(dir) && Date.now() < end; await sleep(100)) {
    try { rmSync(dir, { recursive: true, force: true }); } catch (e) { /* still held */ }
  }
}

export async function launchChrome(width, height) {
  const exe = resolveChrome();
  const dir = createProfile();
  const proc = spawn(exe, [
    "--headless=new", "--remote-debugging-port=0", "--user-data-dir=" + dir, "--no-first-run", "--no-default-browser-check",
    "--disable-gpu", "--hide-scrollbars",
    // Each fresh profile calls Google (updates, translate): some 90 sockets a run, and Windows then has none left for a page (error 10055).
    "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1", "--window-size=" + width + "," + height, "about:blank"
  ], { stdio: "ignore" });
  const portFile = join(dir, "DevToolsActivePort");
  let lines = [];
  for (const end = Date.now() + 60000; !lines[1] && proc.exitCode === null && Date.now() < end;) { // long: a busy PC takes its time
    await sleep(50);
    try { lines = readFileSync(portFile, "utf8").split(/\r?\n/); } catch (e) { /* not there yet, or busy: Chrome is writing it */ }
  }
  // A browser left running would keep the test file from ending, and its error from being told.
  const failed = async (e) => { proc.kill(); await removeProfile(dir); throw e; };
  if (!lines[1]) await failed(new Error("Chrome did not write DevToolsActivePort, exit code " + proc.exitCode));
  const port = Number(lines[0]);
  const browser = await connect(port, lines[1]).catch(failed);
  return {
    browser,
    async newPage(url) {
      const { targetId } = await browser.send("Target.createTarget", { url: "about:blank" });
      const page = await connect(port, "/devtools/page/" + targetId);
      await page.send("Page.enable");
      await page.send("Runtime.enable");
      await page.send("Emulation.setDeviceMetricsOverride", { width, height, deviceScaleFactor: 1, mobile: false });
      if (url) await page.navigate(url);
      return page;
    },
    async close() {
      try { await browser.send("Browser.close"); } catch (e) { /* already gone */ }
      browser.close();
      for (let i = 0; i < 40 && proc.exitCode === null; i++) await sleep(50);
      if (proc.exitCode === null) proc.kill();
      await removeProfile(dir);
    }
  };
}

export function connect(port, path) {
  return new Promise((resolve, reject) => {
    const sock = net.connect(port, "127.0.0.1");
    const key = crypto.randomBytes(16).toString("base64");
    let buf = Buffer.alloc(0);
    let open = false;
    let nextId = 1;
    const pending = new Map();
    const listeners = new Map();
    let fragments = [];
    const client = {
      send(method, params, sessionId) {
        if (sock.destroyed) return Promise.reject(new Error(method + ": DevTools connection closed"));
        const id = nextId++;
        writeFrame(sock, Buffer.from(JSON.stringify({ id, method, params: params || {}, sessionId })));
        return new Promise((res, rej) => pending.set(id, { res, rej, method }));
      },
      on(method, fn) {
        if (!listeners.has(method)) listeners.set(method, []);
        listeners.get(method).push(fn);
      },
      once(method, timeoutMs) {
        return new Promise((res, rej) => {
          const timer = setTimeout(() => rej(new Error("Timeout waiting for " + method)), timeoutMs || 10000);
          const fn = (p) => {
            clearTimeout(timer);
            const list = listeners.get(method) || [];
            list.splice(list.indexOf(fn), 1);
            res(p);
          };
          client.on(method, fn);
        });
      },
      // Over a blank page: a late reply (409 stale_window) makes the old document replace itself, which aborts the way to the new one.
      async navigate(url) {
        for (const to of ["about:blank", url]) {
          const loaded = client.once("Page.loadEventFired", 15000);
          const { errorText } = await client.send("Page.navigate", { url: to });
          if (errorText) throw new Error("Page.navigate " + to + ": " + errorText);
          await loaded;
        }
      },
      async eval(expression) {
        const r = await client.send("Runtime.evaluate", { expression, awaitPromise: true, returnByValue: true });
        if (r.exceptionDetails) throw new Error("Page error: " + (r.exceptionDetails.exception ? r.exceptionDetails.exception.description : r.exceptionDetails.text));
        return r.result.value;
      },
      close() { sock.end(); }
    };
    sock.on("connect", () => {
      sock.write("GET " + path + " HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: " + key + "\r\nSec-WebSocket-Version: 13\r\n\r\n");
    });
    const lost = (e) => { if (!open) reject(e); pending.forEach((p) => p.rej(e)); pending.clear(); };
    sock.on("error", lost);
    sock.on("close", () => lost(new Error("DevTools connection closed" + (open ? "" : " before it was up")))); // without it a test would wait for ever
    sock.on("data", (chunk) => {
      buf = Buffer.concat([buf, chunk]);
      if (!open) {
        const end = buf.indexOf("\r\n\r\n");
        if (end < 0) return;
        const head = buf.slice(0, end).toString("latin1");
        const accept = crypto.createHash("sha1").update(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").digest("base64");
        if (!/^HTTP\/1\.1 101/.test(head) || head.indexOf(accept) < 0) { reject(new Error("WebSocket handshake failed: " + head.split("\r\n")[0])); sock.destroy(); return; }
        open = true;
        buf = buf.slice(end + 4);
        resolve(client);
      }
      for (;;) {
        if (buf.length < 2) return;
        const fin = (buf[0] & 0x80) !== 0;
        const op = buf[0] & 0x0f;
        let len = buf[1] & 0x7f;
        let off = 2;
        if (len === 126) { if (buf.length < 4) return; len = buf.readUInt16BE(2); off = 4; }
        else if (len === 127) { if (buf.length < 10) return; len = Number(buf.readBigUInt64BE(2)); off = 10; }
        if (buf.length < off + len) return;
        const payload = buf.slice(off, off + len);
        buf = buf.slice(off + len);
        if (op === 0x8) { sock.end(); return; }
        if (op === 0x9) { writeFrame(sock, payload, 0xA); continue; }
        if (op === 0x1 || op === 0x0) {
          fragments.push(payload);
          if (!fin) continue;
          const msg = JSON.parse(Buffer.concat(fragments).toString("utf8"));
          fragments = [];
          if (msg.id && pending.has(msg.id)) {
            const p = pending.get(msg.id);
            pending.delete(msg.id);
            if (msg.error) p.rej(new Error(p.method + ": " + msg.error.message)); else p.res(msg.result);
          } else if (msg.method) (listeners.get(msg.method) || []).slice().forEach((fn) => fn(msg.params, msg.sessionId));
        }
      }
    });
  });
}

// Client frames are always masked (RFC 6455 section 5.3).
function writeFrame(sock, payload, opcode) {
  const mask = crypto.randomBytes(4);
  const len = payload.length;
  const head = len < 126 ? Buffer.alloc(2) : len < 65536 ? Buffer.alloc(4) : Buffer.alloc(10);
  head[0] = 0x80 | (opcode || 0x1);
  if (len < 126) head[1] = 0x80 | len;
  else if (len < 65536) { head[1] = 0x80 | 126; head.writeUInt16BE(len, 2); }
  else { head[1] = 0x80 | 127; head.writeBigUInt64BE(BigInt(len), 2); }
  const masked = Buffer.alloc(len);
  for (let i = 0; i < len; i++) masked[i] = payload[i] ^ mask[i & 3];
  sock.write(Buffer.concat([head, mask, masked]));
}

// Real input events, not filter function calls (spec section 7).
export async function typeText(page, text) {
  await page.send("Input.insertText", { text });
}
const KEYS = {
  Enter: { key: "Enter", code: "Enter", windowsVirtualKeyCode: 13, text: "\r" },
  Escape: { key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 },
  Backspace: { key: "Backspace", code: "Backspace", windowsVirtualKeyCode: 8 },
  ArrowDown: { key: "ArrowDown", code: "ArrowDown", windowsVirtualKeyCode: 40 },
  ArrowUp: { key: "ArrowUp", code: "ArrowUp", windowsVirtualKeyCode: 38 },
  Tab: { key: "Tab", code: "Tab", windowsVirtualKeyCode: 9 }
};
export async function press(page, name) {
  const k = KEYS[name];
  await page.send("Input.dispatchKeyEvent", Object.assign({ type: k.text ? "keyDown" : "rawKeyDown" }, k));
  await page.send("Input.dispatchKeyEvent", Object.assign({ type: "keyUp" }, k, { text: undefined }));
}
export async function clickSelector(page, selector) {
  const box = await page.eval("(() => { const n = document.querySelector(" + JSON.stringify(selector) + "); if (!n) return null; const r = n.getBoundingClientRect(); return { x: r.left + r.width / 2, y: r.top + r.height / 2 }; })()");
  if (!box) throw new Error("No element for " + selector);
  for (const type of ["mouseMoved", "mousePressed", "mouseReleased"]) {
    await page.send("Input.dispatchMouseEvent", { type, x: box.x, y: box.y, button: "left", clickCount: type === "mouseMoved" ? 0 : 1 });
  }
}
