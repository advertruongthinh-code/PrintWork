// ui-smoke.ps1 -WebUi must fail, not hang or keep old pictures, when its sample data is missing or broken.
import { test } from "node:test";
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { existsSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const script = join(dirname(fileURLToPath(import.meta.url)), "..", "..", "scripts", "tooling", "ui-smoke.ps1");
const cases = [
  ["missing", null, /QA fixture is missing/],
  ["not JSON", "{ \"orders\": [", /QA fixture is broken/],
  ["without orders", JSON.stringify({ schema_version: 1, todayIso: "2026-12-16", actors: [{ id: "coord-1" }], orders: [] }), /QA fixture is broken/],
];
for (const [name, content, message] of cases) {
  test("fixture " + name, () => {
    const dir = mkdtempSync(join(tmpdir(), "pw-smoke-"));
    try {
      const fixture = join(dir, "fixture.json");
      if (content !== null) writeFileSync(fixture, content);
      const run = spawnSync("pwsh", ["-NoProfile", "-File", script, "-WebUi", "-OutDir", dir], { encoding: "utf8", timeout: 60000, env: Object.assign({}, process.env, { PW_QA_FIXTURE: fixture }) });
      assert.equal(run.error, undefined);
      assert.notEqual(run.status, 0);
      assert.match(run.stdout + run.stderr, message);
      assert.equal(existsSync(join(dir, "webui-orders-light.png")), false);
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });
}
