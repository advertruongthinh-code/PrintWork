// The browser is the one PW_QA_CHROME names (spec section 7), and Node 20 has no global WebSocket to lean on.
import { test } from "node:test";
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { launchChrome } from "./cdp-client.mjs";
import { launch } from "./harness/browser.mjs";
import { waitLine } from "./harness/start.mjs";

test("both ways to start a browser refuse a PW_QA_CHROME that does not exist", async () => {
  const saved = process.env.PW_QA_CHROME;
  process.env.PW_QA_CHROME = "C:/no/such/chrome.exe";
  try {
    for (const start of [() => launch(), () => launchChrome(800, 600)]) {
      // A picker that ignores the variable opens a browser: close it, so the run ends red instead of hanging.
      await assert.rejects(start().then((opened) => opened.close()), /PW_QA_CHROME does not exist/);
    }
  } finally {
    if (saved === undefined) delete process.env.PW_QA_CHROME; else process.env.PW_QA_CHROME = saved;
  }
});

test("the harness connects without the global WebSocket", async () => {
  const saved = globalThis.WebSocket;
  delete globalThis.WebSocket;
  try {
    const browser = await launch();
    await browser.close();
  } finally {
    if (saved) globalThis.WebSocket = saved;
  }
});

test("a program that ends or says nothing at its start fails the start", async () => {
  const run = (js, limitMs) => {
    const child = spawn(process.execPath, ["-e", js], { stdio: ["ignore", "pipe", "ignore"] });
    return { child, line: waitLine(child, child.stdout, /(ready)/, limitMs) };
  };
  await assert.rejects(run("process.exit(3)").line, /exited with 3/);
  const { child, line } = run("setInterval(() => {}, 1000)", 300);
  const gone = new Promise((r) => child.once("exit", r));
  await assert.rejects(line, /not started after 300 ms/);
  await gone; // left running it would keep this file from ending
});

test("a command to a browser that is gone fails instead of waiting for ever", async () => {
  const chrome = await launchChrome(800, 600);
  const page = await chrome.newPage().finally(() => chrome.close());
  const late = new Promise((r) => { setTimeout(r, 5000, "still waiting"); });
  await assert.rejects(Promise.race([page.send("Runtime.evaluate", { expression: "1" }), late]), /DevTools connection closed/);
});
