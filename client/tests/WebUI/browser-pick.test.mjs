// The browser is the one PW_QA_CHROME names (spec section 7), and Node 20 has no global WebSocket to lean on.
import { test } from "node:test";
import assert from "node:assert/strict";
import { launchChrome } from "./cdp-client.mjs";
import { launch } from "./harness/browser.mjs";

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
