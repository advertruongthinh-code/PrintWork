// Starts serve.mjs on a free port. Rejects with the harness's own message when it stops before listening.
import { spawn } from "node:child_process";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

export function startHarness(env) {
  const script = join(dirname(fileURLToPath(import.meta.url)), "serve.mjs");
  const proc = spawn(process.execPath, [script, "0"], { stdio: ["ignore", "pipe", "pipe"], env: Object.assign({}, process.env, env) });
  let err = "";
  proc.stderr.on("data", (b) => { err += b; });
  return new Promise((resolve, reject) => {
    proc.on("close", (code) => reject(new Error("harness exited " + code + ": " + err)));
    proc.stdout.on("data", (b) => {
      const m = /http:\/\/127\.0\.0\.1:(\d+)\//.exec(String(b));
      if (m) resolve({ base: "http://127.0.0.1:" + m[1], stop: () => proc.kill() });
    });
  });
}
