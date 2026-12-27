// Drives headless Chrome or Edge over the DevTools protocol for the Web UI tests. No npm package, no window on screen.
import { spawn } from "node:child_process";
import { existsSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));
const BROWSERS = [process.env.CHROME_PATH, "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe", "/usr/bin/google-chrome", "/usr/bin/chromium"];
const KEYS = { Escape: 27, Enter: 13, Tab: 9, " ": 32 };

// Resolves with the first capture group once a line of the stream matches.
function waitLine(child, stream, pattern) {
  return new Promise((resolve, reject) => {
    let seen = "";
    child.once("exit", (code) => reject(new Error("exited with " + code + ": " + seen)));
    stream.on("data", (chunk) => {
      seen += chunk;
      const m = pattern.exec(seen);
      if (m) resolve(m[1]);
    });
  });
}

export async function launch() {
  const exe = BROWSERS.find((p) => p && existsSync(p));
  if (!exe) throw new Error("Chrome or Edge is required; set CHROME_PATH");
  const server = spawn(process.execPath, [join(here, "serve.mjs"), "0"], { stdio: ["ignore", "pipe", "inherit"] });
  const profile = mkdtempSync(join(tmpdir(), "pw-webui-"));
  const chrome = spawn(exe, ["--headless=new", "--remote-debugging-port=0", "--user-data-dir=" + profile, "--no-first-run",
    "--no-default-browser-check", "--force-color-profile=srgb", "about:blank"], { stdio: ["ignore", "ignore", "pipe"] });
  const [origin, wsUrl] = await Promise.all([
    waitLine(server, server.stdout, /(http:\/\/127\.0\.0\.1:\d+)/), waitLine(chrome, chrome.stderr, /listening on (ws:\S+)/)]);
  const ws = new WebSocket(wsUrl);
  await new Promise((resolve, reject) => { ws.onopen = resolve; ws.onerror = reject; });
  let id = 0;
  const pending = new Map();
  ws.onmessage = (m) => {
    const d = JSON.parse(m.data);
    const p = pending.get(d.id);
    if (!p) return;
    pending.delete(d.id);
    if (d.error) p.reject(new Error(d.error.message)); else p.resolve(d.result);
  };
  const send = (method, params, sessionId) => new Promise((resolve, reject) => {
    pending.set(++id, { resolve, reject });
    ws.send(JSON.stringify({ id, method, params: params || {}, sessionId }));
  });

  async function open(scenario, { width = 440, height = 454, theme = "light", ready = "document.querySelector('.route-row')" } = {}) {
    const { targetId } = await send("Target.createTarget", { url: "about:blank" });
    const { sessionId } = await send("Target.attachToTarget", { targetId, flatten: true });
    const cdp = (method, params) => send(method, params, sessionId);
    const page = {
      // Runs a function in the page; arguments and result travel as JSON.
      async run(fn, ...args) {
        const r = await cdp("Runtime.evaluate", { expression: "(" + fn + ")(..." + JSON.stringify(args) + ")", awaitPromise: true, returnByValue: true });
        if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception.description);
        return r.result.value;
      },
      async until(expression) {
        for (let i = 0; i < 400; i++) {
          const r = await cdp("Runtime.evaluate", { expression: "!!(" + expression + ")", returnByValue: true });
          if (r.result.value === true) return;
          await new Promise((resolve) => setTimeout(resolve, 50));
        }
        throw new Error("Timed out: " + expression);
      },
      async key(key) {
        const e = { key, code: key === " " ? "Space" : key, windowsVirtualKeyCode: KEYS[key] };
        await cdp("Input.dispatchKeyEvent", Object.assign({ type: "keyDown", text: key === "Enter" ? "\r" : key === " " ? " " : undefined }, e));
        await cdp("Input.dispatchKeyEvent", Object.assign({ type: "keyUp" }, e));
      },
      type: (text) => cdp("Input.insertText", { text }),
      async shot(file) {
        const r = await cdp("Page.captureScreenshot", { format: "png" });
        if (file) writeFileSync(file, Buffer.from(r.data, "base64"));
        return r.data;
      },
      close: () => send("Target.closeTarget", { targetId })
    };
    await cdp("Emulation.setDeviceMetricsOverride", { width, height, deviceScaleFactor: 1, mobile: false });
    await cdp("Emulation.setFocusEmulationEnabled", { enabled: true });
    // Colours and positions are read right after a change: no transition may be running.
    await cdp("Emulation.setEmulatedMedia", { features: [{ name: "prefers-reduced-motion", value: "reduce" }] });
    await cdp("Page.navigate", { url: origin + "/ui/" + scenario + "/?theme=" + theme });
    await page.until(ready);
    // The update gate never loads the saved theme; elsewhere the click repeats what the settings reply sets.
    await page.run((name) => document.querySelector('[data-theme-choice="' + name + '"]').click(), theme);
    await page.until("document.documentElement.getAttribute('data-theme') === '" + theme + "'");
    return page;
  }

  async function close() {
    const exited = chrome.exitCode === null ? new Promise((resolve) => chrome.once("exit", resolve)) : null;
    send("Browser.close").catch(() => {}); // the socket may drop before the reply arrives, so only the exit is awaited
    await exited;
    ws.close();
    server.kill();
    try {
      rmSync(profile, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 });
    } catch (e) {
      // A browser child process can hold the profile a little longer; the folder sits in the temp folder.
    }
  }
  return { open, close };
}
