import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";

const server = process.argv[2];
if (!server) throw new Error("Expected the Sol Advisor MCP server path.");

const pluginData = mkdtempSync(join(tmpdir(), "printwork-sol-advisor-"));
try {
  const child = Bun.spawn([process.execPath, resolve(server)], {
    env: { ...process.env, PLUGIN_DATA: pluginData },
    stdin: "pipe",
    stdout: "pipe",
    stderr: "pipe",
  });
  const requests = [
    { jsonrpc: "2.0", id: 1, method: "initialize", params: {} },
    { jsonrpc: "2.0", id: 2, method: "tools/list", params: {} },
    { jsonrpc: "2.0", id: 3, method: "tools/call", params: { name: "get_setup_status", arguments: {} } },
  ];
  child.stdin.write(requests.map((request) => JSON.stringify(request)).join("\n") + "\n");
  child.stdin.end();

  const [stdout, stderr, exitCode] = await Promise.all([
    new Response(child.stdout).text(),
    new Response(child.stderr).text(),
    child.exited,
  ]);
  if (exitCode !== 0) throw new Error(`Sol Advisor MCP exited with ${exitCode}: ${stderr}`);

  const responses = stdout.trim().split(/\r?\n/).filter(Boolean).map((line) => JSON.parse(line));
  if (responses.length !== 3) throw new Error(`Expected 3 MCP responses, received ${responses.length}.`);
  if (responses[0]?.result?.serverInfo?.version !== "0.5.0") throw new Error("Unexpected MCP initialize response.");
  if (responses[1]?.result?.tools?.length !== 8) throw new Error("Sol Advisor did not expose all 8 MCP tools.");
  if (responses[2]?.result?.structuredContent?.status !== "missing") {
    throw new Error(`Fresh setup status was not missing: ${JSON.stringify(responses[2])}`);
  }
  console.log("PASS Sol Advisor Windows MCP smoke test");
} finally {
  rmSync(pluginData, { recursive: true, force: true });
}
