import { test } from "node:test";
import assert from "node:assert/strict";
import { compareVersions, softUpdateFromHello } from "../../src/PrintWork.Desktop/WebUI/js/views/update-view.js";

test("compareVersions follows SemVer precedence including pre-releases", () => {
  assert.equal(compareVersions("0.9.0", "0.8.9"), 1);
  assert.equal(compareVersions("0.8.0", "0.8.0"), 0);
  assert.equal(compareVersions("0.10.0", "0.9.0"), 1);
  assert.equal(compareVersions("0.8.0-rc.2", "0.8.0"), -1);
  assert.equal(compareVersions("0.8.0-rc.10", "0.8.0-rc.2"), 1);
  assert.equal(compareVersions("0.8.0-rc.1", "0.8.0-rc"), 1);
  assert.equal(compareVersions("0.8.0-beta", "0.8.0-alpha"), 1);
  assert.equal(compareVersions("0.8.0-1", "0.8.0-alpha"), -1);
  assert.equal(compareVersions("v0.8.0+build.5", "0.8.0"), 0);
  assert.equal(compareVersions("latest", "0.8.0"), null);
  assert.equal(compareVersions(undefined, "0.8.0"), null);
});

test("softUpdateFromHello reports only newer, still-supported versions", () => {
  assert.equal(softUpdateFromHello("0.8.0", { latest_version: "0.9.0", min_supported_version: "0.7.0" }), "0.9.0");
  assert.equal(softUpdateFromHello("0.9.0", { latest_version: "0.9.0", min_supported_version: "0.7.0" }), null);
  // Below the minimum is the mandatory path (HTTP 426), not a soft notice.
  assert.equal(softUpdateFromHello("0.6.0", { latest_version: "0.9.0", min_supported_version: "0.7.0" }), null);
  assert.equal(softUpdateFromHello(null, { latest_version: "0.9.0", min_supported_version: "0.7.0" }), null);
  assert.equal(softUpdateFromHello("0.8.0", null), null);
  assert.equal(softUpdateFromHello("0.8.0", { latest_version: "bad", min_supported_version: "0.7.0" }), null);
});
