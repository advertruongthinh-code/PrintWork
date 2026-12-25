import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync, readdirSync, statSync } from "node:fs";
import { join, dirname, extname } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));
const desktop = join(here, "..", "..", "src", "PrintWork.Desktop");
const resx = readFileSync(join(desktop, "Resources", "Strings.resx"), "utf8");
const keys = new Set(Array.from(resx.matchAll(/<data name="([^"]+)"/g), (m) => m[1]));

// Any literal that starts like a Strings.resx key counts, so keys kept in tables are checked too.
const literal = new RegExp("[\"']((?:" + Array.from(new Set(Array.from(keys, (k) => k.split("_")[0]))).join("|") + ")_[A-Za-z0-9_]*[A-Za-z0-9])[\"']", "g");

function files(dir) {
  return readdirSync(dir).flatMap((name) => {
    const p = join(dir, name);
    return statSync(p).isDirectory() ? files(p) : [".js", ".html"].includes(extname(p)) ? [p] : [];
  });
}

test("every Strings.resx key the Web UI names exists", () => {
  const missing = [];
  for (const file of files(join(desktop, "WebUI"))) {
    const text = readFileSync(file, "utf8");
    const used = extname(file) === ".html"
      ? Array.from(text.matchAll(/data-i18n(?:-[a-z-]+)?="([A-Za-z0-9_]+)"/g), (m) => m[1])
      : Array.from(text.matchAll(literal), (m) => m[1]);
    for (const key of used) if (!keys.has(key)) missing.push(file.slice(desktop.length + 1) + ": " + key);
  }
  assert.deepEqual(missing, []);
});
