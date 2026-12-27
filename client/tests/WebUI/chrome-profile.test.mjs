// The browser suites leave no Chrome profile in the temp folder, neither after a normal close nor after a run that was killed.
import { after, before, test } from "node:test";
import assert from "node:assert/strict";
import { spawn, spawnSync } from "node:child_process";
import { copyFileSync, mkdirSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { createProfile, launchChrome, removeProfile } from "./cdp-client.mjs";
import { launch } from "./harness/browser.mjs";

let temp;
const saved = {};
before(() => {
  temp = createProfile(); // carries the pid, so a later run removes it when this one is killed
  for (const name of ["TEMP", "TMP", "TMPDIR"]) { saved[name] = process.env[name]; process.env[name] = temp; }
});
after(() => {
  for (const name of Object.keys(saved)) { if (saved[name] === undefined) delete process.env[name]; else process.env[name] = saved[name]; }
  rmSync(temp, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 });
});
const profiles = () => readdirSync(temp).filter((name) => name.startsWith("pw-"));

test("closing either browser helper removes its profile", async () => {
  for (const start of [() => launchChrome(800, 600), () => launch()]) {
    const chrome = await start();
    const open = profiles();
    await chrome.close(); // before the checks: a Chrome left open would hang the file instead of failing it
    assert.equal(open.length, 1);
    assert.deepEqual(profiles(), []);
  }
});

test("a profile still held by a process is removed once it is let go", async () => {
  const dir = createProfile();
  // Windows does not delete the file of a running program, as it does not delete what a Chrome child process holds.
  const program = join(dir, "held.exe");
  copyFileSync(process.execPath, program);
  const holder = spawn(program, ["-e", "setTimeout(() => {}, 1500)"], { stdio: "ignore" });
  await new Promise((resolve, reject) => holder.once("spawn", resolve).once("error", reject));
  await removeProfile(dir);
  assert.deepEqual(profiles(), []);
});

test("a new run removes the profile of a killed run and no other folder", () => {
  const dead = spawnSync(process.execPath, ["-e", ""]).pid;
  const others = ["pw-cdp-AbCdEf", "pw-profile-" + process.pid + "-AbCdEf"];
  for (const name of [...others, "pw-profile-" + dead + "-AbCdEf"]) {
    mkdirSync(join(temp, name));
    writeFileSync(join(temp, name, "Local State"), "{}");
  }
  const own = createProfile();
  assert.deepEqual(profiles().sort(), [...others, own.slice(temp.length + 1)].sort());
});
