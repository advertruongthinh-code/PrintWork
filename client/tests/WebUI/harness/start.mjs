// Starts serve.mjs on a free port, and waits for the first word of any program the tests start.
import { spawn } from "node:child_process";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

// Resolves with the first capture group once the output matches. Rejects at once when the program exits, and stops one that says nothing:
// left running it would keep the test file from ending. The limit is long because a busy PC can take 10 s to start a program.
export function waitLine(child, stream, pattern, limitMs = 60000) {
  return new Promise((resolve, reject) => {
    let seen = "";
    const timer = setTimeout(() => { child.kill(); reject(new Error("not started after " + limitMs + " ms: " + seen)); }, limitMs);
    child.once("exit", (code) => { clearTimeout(timer); reject(new Error("exited with " + code + ": " + seen)); });
    stream.on("data", (chunk) => {
      seen += chunk;
      const m = pattern.exec(seen);
      if (m) { clearTimeout(timer); resolve(m[1]); }
    });
  });
}

export async function startHarness(env) {
  const script = join(dirname(fileURLToPath(import.meta.url)), "serve.mjs");
  const proc = spawn(process.execPath, [script, "0"], { stdio: ["ignore", "pipe", "inherit"], env: Object.assign({}, process.env, env) });
  return { base: await waitLine(proc, proc.stdout, /(http:\/\/127\.0\.0\.1:\d+)\//), stop: () => proc.kill() };
}
