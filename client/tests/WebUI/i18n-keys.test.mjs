import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync, readdirSync, statSync } from "node:fs";
import { join, dirname, extname } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));
const desktop = join(here, "..", "..", "src", "PrintWork.Desktop");
const resx = readFileSync(join(desktop, "Resources", "Strings.resx"), "utf8");
const keys = new Set(Array.from(resx.matchAll(/<data name="([^"]+)"/g), (m) => m[1]));
// Texts of a lane that Strings.resx does not have yet; the harness loads the same files.
const harness = join(here, "harness");
readdirSync(harness).filter((n) => /^i18n-.+-pending\.json$/.test(n)).forEach((n) => Object.keys(JSON.parse(readFileSync(join(harness, n), "utf8"))).forEach((k) => keys.add(k)));

// Any literal that starts like a Strings.resx key counts, so keys kept in tables are checked too.
const literal = new RegExp("[\"']((?:" + Array.from(new Set(Array.from(keys, (k) => k.split("_")[0]))).join("|") + ")_[A-Za-z0-9_]*[A-Za-z0-9])[\"']", "g");

function files(dir) {
  return readdirSync(dir).flatMap((name) => {
    const p = join(dir, name);
    return statSync(p).isDirectory() ? files(p) : [".js", ".html"].includes(extname(p)) ? [p] : [];
  });
}

test("short toasts end without a full stop, as in the mockup", () => {
  const value = (key) => new RegExp('<data name="' + key + '"[^>]*>\\s*<value>([^<]*)</value>').exec(resx)[1];
  const short = ["Admin_AdAddedRow", "Admin_AdDiscarded", "Admin_AdInvalidSid", "Admin_AdNeedManager", "Admin_AdRemovedRows", "Admin_MaterialAdded", "Admin_MaterialUpdated", "Admin_MaterialRestored", "Admin_MaterialRetired",
    "Admin_MatrixSaved", "Admin_PostProcessAdded", "Admin_PostProcessUpdated", "Admin_PrinterAdded", "Admin_PrinterRequired", "Admin_PrinterUpdated", "Admin_SessionCannotRevokeSelf", "Admin_SessionRevokedCount",
    "Admin_SessionRevokedOne", "Arch_Overlap", "Arch_PackDone", "Rep_FinalizeDone"];
  assert.deepEqual(short.filter((key) => value(key).endsWith(".")), []);
});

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
