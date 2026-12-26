// Drives headless Chrome over the DevTools protocol for the Web UI tests. No npm package, no window on screen.
import { spawn } from "node:child_process";
import { existsSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve as fullPath } from "node:path";
import { fileURLToPath } from "node:url";
import { connect, resolveChrome } from "../cdp-client.mjs";

const here = dirname(fileURLToPath(import.meta.url));
const KEYS = { Escape: 27, Enter: 13, Tab: 9, " ": 32, ArrowDown: 40, a: 65, F1: 112 };
const EXE = "client/src/PrintWork.Desktop/bin/Release/net48/PrintWork.Desktop.exe";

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

// The Node harness: serves the page files of the repository with sample data.
async function startHarness() {
  const server = spawn(process.execPath, [join(here, "serve.mjs"), "0"], { stdio: ["ignore", "pipe", "inherit"] });
  return { origin: await waitLine(server, server.stdout, /(http:\/\/127\.0\.0\.1:\d+)/), stop: () => server.kill() };
}

// The built Desktop on its own mock data, without a window. bootUrl works once. PW_QA_PORTABLE_DIR tests an unpacked package instead.
export async function startDesktop(actor) {
  const exe = process.env.PW_QA_PORTABLE_DIR ? fullPath(process.env.PW_QA_PORTABLE_DIR, "PrintWork.Desktop.exe") : fullPath(here, "../../../..", EXE);
  if (!existsSync(exe)) throw new Error("Built Desktop not found, run: dotnet build client/PrintWork.sln --configuration Release (missing " + exe + ")");
  const temp = mkdtempSync(join(tmpdir(), "pw-desktop-")); // its data folder goes here, so killing it leaves nothing behind
  const app = spawn(exe, ["--qa", "--mock", "--headless", "--qa-actor=" + actor], { stdio: ["ignore", "pipe", "inherit"], env: { ...process.env, TEMP: temp, TMP: temp } });
  const bootUrl = await waitLine(app, app.stdout, /"boot_url":"([^"]+)"/);
  const stop = async () => {
    const exited = app.exitCode === null ? new Promise((resolve) => app.once("exit", resolve)) : null;
    app.kill();
    await exited;
    rmSync(temp, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 });
  };
  return { origin: new URL(bootUrl).origin, bootUrl, temp, stop };
}

export async function launch(start = startHarness) {
  const exe = resolveChrome();
  const profile = mkdtempSync(join(tmpdir(), "pw-webui-"));
  const chrome = spawn(exe, ["--headless=new", "--remote-debugging-port=0", "--user-data-dir=" + profile, "--no-first-run",
    "--no-default-browser-check", "--force-color-profile=srgb", "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1", "about:blank"], { stdio: ["ignore", "ignore", "pipe"] });
  let host;
  let wsUrl;
  try {
    [host, wsUrl] = await Promise.all([start(), waitLine(chrome, chrome.stderr, /listening on (ws:\S+)/)]);
  } catch (e) {
    chrome.kill();
    throw e;
  }
  const { port, pathname } = new URL(wsUrl);
  const { send, on, close: disconnect } = await connect(Number(port), pathname);
  const seen = new Map(); // sessionId -> {errors, requests} of a page on the built Desktop
  const record = (method, fn) => on(method, (params, sessionId) => { if (seen.has(sessionId)) fn(seen.get(sessionId), params); });
  record("Network.requestWillBeSent", (log, p) => log.requests.push(p.request.url));
  record("Runtime.exceptionThrown", (log, p) => log.errors.push((p.exceptionDetails.exception || {}).description || p.exceptionDetails.text));
  record("Runtime.consoleAPICalled", (log, p) => { if (p.type === "error") log.errors.push(p.args.map((a) => a.value || a.description).join(" ")); });
  record("Log.entryAdded", (log, p) => { if (p.entry.level === "error") log.errors.push(p.entry.text + " " + (p.entry.url || "")); });

  // scenario: a page of the harness, or the full address the host gave out.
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
          const r = await cdp("Runtime.evaluate", { expression: "Promise.resolve(" + expression + ").then(Boolean)", awaitPromise: true, returnByValue: true });
          if (r.result.value === true) return;
          await new Promise((resolve) => setTimeout(resolve, 50));
        }
        throw new Error("Timed out: " + expression);
      },
      async click(selector, count = 1) {
        await page.until("document.querySelector(" + JSON.stringify(selector) + ")");
        const at = await page.run((s) => { const r = document.querySelector(s).getBoundingClientRect(); return { x: r.left + r.width / 2, y: r.top + r.height / 2 }; }, selector);
        await cdp("Input.dispatchMouseEvent", { type: "mouseMoved", ...at });
        for (let n = 1; n <= count; n++) {
          for (const type of ["mousePressed", "mouseReleased"]) await cdp("Input.dispatchMouseEvent", { type, ...at, button: "left", clickCount: n });
        }
      },
      async drag(from, to) {
        const mouse = (type, at, buttons) => cdp("Input.dispatchMouseEvent", { type, ...at, button: "left", buttons, clickCount: type === "mouseMoved" ? 0 : 1 });
        await mouse("mousePressed", from, 1);
        await mouse("mouseMoved", { x: (from.x + to.x) / 2, y: (from.y + to.y) / 2 }, 1);
        await mouse("mouseMoved", to, 1);
        await mouse("mouseReleased", to, 0);
      },
      reload: () => cdp("Page.reload"),
      async key(key, ctrl) {
        const e = { key, code: key === " " ? "Space" : key, windowsVirtualKeyCode: KEYS[key], modifiers: ctrl ? 2 : 0 };
        await cdp("Input.dispatchKeyEvent", Object.assign({ type: ctrl ? "rawKeyDown" : "keyDown", text: key === "Enter" ? "\r" : key === " " ? " " : undefined }, e));
        await cdp("Input.dispatchKeyEvent", Object.assign({ type: "keyUp" }, e));
      },
      type: (text) => cdp("Input.insertText", { text }),
      scheme: (value) => cdp("Emulation.setEmulatedMedia", { features: [{ name: "prefers-reduced-motion", value: "reduce" }, { name: "prefers-color-scheme", value }] }),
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
    const external = scenario.startsWith("http");
    if (external) {
      seen.set(sessionId, page.log = { errors: [], requests: [] });
      for (const domain of ["Runtime", "Log", "Network"]) await cdp(domain + ".enable");
    }
    await cdp("Page.navigate", { url: external ? scenario : host.origin + "/ui/" + scenario + "/?theme=" + theme });
    await page.until(ready);
    if (external) return page;
    // The update gate never loads the saved theme; elsewhere the click repeats what the settings reply sets.
    await page.run((name) => document.querySelector('[data-theme-choice="' + name + '"]').click(), theme);
    await page.until("document.documentElement.getAttribute('data-theme') === '" + theme + "'");
    return page;
  }

  async function close() {
    const exited = chrome.exitCode === null ? new Promise((resolve) => chrome.once("exit", resolve)) : null;
    send("Browser.close").catch(() => {}); // the socket may drop before the reply arrives, so only the exit is awaited
    await exited;
    disconnect();
    await host.stop();
    try {
      rmSync(profile, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 });
    } catch (e) {
      // A browser child process can hold the profile a little longer; the folder sits in the temp folder.
    }
  }
  return { open, close, host };
}
