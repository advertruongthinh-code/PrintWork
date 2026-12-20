// AGENTS.md [V]: every guard refusal or reminder has a written rule in docs/hooks.md (card #178), so an agent can read
// why it was blocked before it tries again.
import assert from "node:assert/strict";
import { readdirSync, readFileSync } from "node:fs";
import { test } from "node:test";
import { CONFIG, MESSAGES } from "../../scripts/tooling/pre-tool-guard.mjs";

const doc = readFileSync("docs/hooks.md", "utf8");
const hooksDir = "scripts/tooling/hooks";
// Message literals written straight in the guard modules (PrintWork rules, HK11, HK16, HK23 advice).
const literals = readdirSync(hooksDir).filter((f) => f.endsWith(".mjs"))
  .flatMap((f) => [...readFileSync(`${hooksDir}/${f}`, "utf8").matchAll(/["'`]((?:Blocked|Reminder|Warning) [^"'`$\\]+)/g)].map((m) => m[1]));
// HK20 is off in guard-config.json, so its message never shows in PrintWork.
const off = (text) => /^Blocked HK20\b/.test(text) && CONFIG.modules?.HK20 === false;
const messages = [...Object.values(MESSAGES), ...literals].map(String).filter((m) => !off(m));

test("every guard message has its opening words in docs/hooks.md", () => {
  assert.ok(messages.length > 30, `only ${messages.length} messages found`);
  for (const m of messages) {
    const prefix = m.slice(0, 45).trimEnd();
    assert.ok(doc.includes(prefix), `docs/hooks.md has no rule for: ${prefix}`);
  }
});

test("every rule code a message names has its own section in docs/hooks.md", () => {
  const codes = new Set(messages.flatMap((m) => [...m.matchAll(/\b(HK|PW)(\d+)\b/g)].map((x) => x[0])));
  assert.ok(codes.size > 5);
  for (const code of codes) assert.match(doc, new RegExp(`^## ${code}:`, "m"), `no "## ${code}:" section`);
});

test("docs/hooks.md says what happens when the guard fails or is missing", () => {
  assert.match(doc, /^## Khi hook lỗi hoặc vắng$/m);
});
