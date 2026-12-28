// Behaviour of login.html in a real headless browser against the mock host in harness/serve.mjs.
import { after, before, test } from "node:test";
import assert from "node:assert/strict";
import { launch } from "./harness/browser.mjs";
import { lowContrast as probe } from "./low-contrast.mjs";

let browser;
before(async () => { browser = await launch(); });
after(() => browser.close());

const click = (page, selector) => page.run((s) => { const n = document.querySelector(s); n.focus(); n.click(); }, selector);
const shown = (page, id) => page.run((i) => !document.getElementById(i).classList.contains("hidden"), id);

async function openSettings(options) {
  const page = await browser.open("lan-ok", options);
  await click(page, "#settingsBtn");
  return page;
}

test("Esc closes only the innermost layer of Settings and keeps the drafts", async () => {
  const page = await openSettings();
  await click(page, ".ep-card:nth-child(4) .danger");
  for (const field of ["#epNameInput", "#epUrlInput", "#epFormSave"]) {
    await click(page, '.ep-card:nth-child(2) [data-action="edit"]');
    await page.run((s) => document.querySelector(s).focus(), field);
    await page.key("Escape");
    assert.equal(await shown(page, "epForm"), false, field);
    assert.equal(await shown(page, "settingsView"), true, field);
    assert.equal(await page.run(() => document.querySelectorAll(".ep-card").length), 4, field);
  }
  await page.key("Escape");
  assert.equal(await shown(page, "settingsView"), false);
  await page.close();
});

// "action:server name" of the focused card button, else the element id.
const focused = (page) => page.run(() => {
  const a = document.activeElement;
  const card = a.closest(".ep-card");
  return card ? a.getAttribute("data-action") + ":" + card.querySelector(".ep-name").textContent : a.id || a.tagName;
});
const aria = (page, id) => page.run((i) => {
  const n = document.getElementById(i);
  const d = n.getAttribute("aria-describedby");
  return [n.getAttribute("aria-invalid"), d, d ? document.getElementById(d).textContent.length > 0 : false];
}, id);

test("focus stays on the server cards after save, cancel and delete", async () => {
  const page = await openSettings();
  await click(page, "#addEpBtn");
  await page.type("May moi");
  await page.key("Enter");
  await page.type("may-moi.local");
  await page.key("Enter");
  assert.equal(await focused(page), "edit:May moi");

  await page.key("Enter");
  assert.equal(await focused(page), "epNameInput");
  await click(page, "#epFormCancel");
  assert.equal(await focused(page), "edit:May moi");

  await click(page, "#addEpBtn");
  await page.key("Escape");
  assert.equal(await focused(page), "addEpBtn");

  await click(page, '.ep-card:nth-child(5) [data-action="edit"]');
  await page.key("Escape");
  const name = (await focused(page)).slice("edit:".length);
  await click(page, '.ep-card:nth-child(1) [data-action="delete"]'); // the next card is locked: its first usable button takes focus
  assert.equal(await focused(page), "down:" + await page.run(() => document.querySelector(".ep-name").textContent));
  await click(page, '.ep-card:nth-child(4) [data-action="edit"]');
  await page.key("Escape");
  assert.equal(await focused(page), "edit:" + name);
  await page.close();
});

test("bad address and SMB fields point to their message until they change", async () => {
  const page = await openSettings();
  await click(page, "#addEpBtn");
  await page.run(() => document.getElementById("epUrlInput").focus());
  await page.type("http://bad");
  await page.key("Enter");
  assert.deepEqual(await aria(page, "epUrlInput"), ["true", "epFormErr", true]);
  await page.type("x");
  assert.deepEqual(await aria(page, "epUrlInput"), [null, null, false]);
  await page.key("Escape");

  await click(page, "#uncToggle");
  await page.run(() => { const n = document.getElementById("uncSanXuatInput"); n.focus(); n.select(); });
  await page.type("C:/SanXuat");
  await click(page, "#saveSettingsBtn");
  assert.deepEqual(await aria(page, "uncSanXuatInput"), ["true", "settingsMsg", true]);
  assert.equal(await focused(page), "uncSanXuatInput");
  await page.type("x");
  assert.deepEqual(await aria(page, "uncSanXuatInput"), [null, null, false]);
  await page.close();
});

// [is the section open, are its fields on screen, does the body scroll]
const folders = (page) => page.run(() => {
  const body = document.getElementById("settingsBody");
  return [document.getElementById("uncToggle").getAttribute("aria-expanded"), document.getElementById("uncSanXuatInput").getClientRects().length > 0, body.scrollHeight > body.clientHeight];
});
const setRoot = (page, id, value) => page.run((i, v) => { const n = document.getElementById(i); n.value = v; n.dispatchEvent(new Event("input", { bubbles: true })); }, id, value);

test("the network folders are folded each time Settings opens, and then nothing scrolls", async () => {
  const page = await browser.open("mockup");
  for (const step of ["first", "again"]) {
    await click(page, "#settingsBtn");
    assert.deepEqual(await folders(page), ["false", false, false], step);
    assert.equal(await shown(page, "settingsScrollThumb"), false, step);
    await page.run(() => document.getElementById("uncToggle").focus());
    await page.key("Enter");
    assert.deepEqual(await folders(page), ["true", true, true], step);
    assert.equal(await shown(page, "settingsScrollThumb"), true, step);
    assert.ok(await page.run(() => document.getElementById("uncWorkshopInput").getBoundingClientRect().bottom <= document.getElementById("settingsBody").getBoundingClientRect().bottom), "all three fields are in sight");
    if (step === "again") {
      await page.key(" ");
      assert.deepEqual(await folders(page), ["false", false, false]);
    }
    await click(page, "#settingsBtn");
  }
  await page.close();
});

test("a folder typed and then folded away is still saved", async () => {
  const page = await openSettings();
  await click(page, "#uncToggle");
  await setRoot(page, "uncDropzoneInput", "\\\\10.0.0.10\\XuatFile2");
  await click(page, "#uncToggle");
  await click(page, "#saveSettingsBtn");
  await page.until("document.getElementById('settingsView').classList.contains('hidden')");
  await click(page, "#settingsBtn"); // filled from the answer of the save
  assert.equal(await page.run(() => document.getElementById("uncDropzoneInput").value), "\\\\10.0.0.10\\XuatFile2");
  await page.close();
});

test("a folded folder that is wrong opens the section at its field", async () => {
  const page = await openSettings();
  await click(page, "#uncToggle");
  await setRoot(page, "uncDropzoneInput", "C:/XuatFile");
  await click(page, "#uncToggle");
  await click(page, "#saveSettingsBtn");
  assert.deepEqual((await folders(page)).slice(0, 2), ["true", true]);
  assert.equal(await focused(page), "uncDropzoneInput");
  assert.deepEqual(await aria(page, "uncDropzoneInput"), ["true", "settingsMsg", true]);

  // Core refuses a host it does not know, without naming the field; the other changed folder is fine.
  await setRoot(page, "uncWorkshopInput", "\\\\192.168.1.10\\SanXuat2");
  await setRoot(page, "uncDropzoneInput", "\\\\may-la\\XuatFile");
  await click(page, "#uncToggle");
  await click(page, "#saveSettingsBtn");
  await page.until("document.getElementById('uncToggle').getAttribute('aria-expanded') === 'true'");
  assert.equal(await focused(page), "uncDropzoneInput");
  assert.deepEqual(await aria(page, "uncDropzoneInput"), ["true", "settingsMsg", true]);
  assert.deepEqual(await aria(page, "uncWorkshopInput"), [null, null, false]);
  await page.close();
});

test("a stored folder that is already wrong opens the section with Settings", async () => {
  const page = await browser.open("bad-folder");
  await click(page, "#settingsBtn");
  assert.deepEqual((await folders(page)).slice(0, 2), ["true", true]);
  assert.equal(await focused(page), "uncSanXuatInput");
  await page.close();
});

test("starting an update keeps focus inside the update view", async () => {
  const page = await browser.open("update-required", { ready: "document.activeElement.classList.contains('btn-primary')" });
  await page.key("Enter");
  await page.until("document.querySelector('.upd-progress:not(.hidden)')");
  assert.equal(await focused(page), "updTitle");
  await page.close();
});

test("an optional update without a manifest returns to the login form and says why", async () => {
  const page = await browser.open("soft-update-down");
  await page.until("!document.getElementById('updatePill').classList.contains('hidden')");
  await click(page, "#updatePill");
  await page.until("!document.getElementById('pwModal').classList.contains('hidden')");
  await click(page, "#pwModalCard .btn-primary");
  await page.until("document.getElementById('formMsg').classList.contains('error') && document.getElementById('formMsg').textContent");
  assert.equal(await page.run(() => document.getElementById("updateView").offsetParent), null);
  await page.close();
});

const footer = (page) => page.run(() => {
  const b = document.getElementById("setUpdBtn"), x = document.getElementById("setUpdText");
  return [b.textContent, b.disabled, x.textContent, x.className.split(" ")[1] || ""];
});
const CHECK = "Ki\u1ec3m tra c\u1eadp nh\u1eadt", NOW = "C\u1eadp nh\u1eadt ngay";
const qa = (page, path, body) => page.run(async (p, b) => { const r = await fetch(p, b ? { method: "POST", body: b } : {}); return r.status === 204 ? null : r.json(); }, path, body ? JSON.stringify(body) : null);
const checked = (page) => page.until("!document.getElementById('setUpdBtn').disabled");

test("the version check in Settings goes through its five states and asks the chosen server", async () => {
  const results = {
    "lan-ok": [CHECK, false, "0.8.0 l\u00e0 b\u1ea3n m\u1edbi nh\u1ea5t", "ok"],
    "soft-update": [NOW, false, "C\u00f3 b\u1ea3n m\u1edbi 0.9.2", ""],
    "soft-update-down": [CHECK, false, "Ch\u01b0a ki\u1ec3m tra \u0111\u01b0\u1ee3c", "err"]
  };
  for (const [scenario, result] of Object.entries(results)) {
    const page = await browser.open(scenario);
    const before = (await qa(page, "/qa/control", {})).writes.length;
    await page.run(() => document.querySelectorAll(".route-row")[1].click());
    await click(page, "#settingsBtn");
    assert.deepEqual(await footer(page), [CHECK, false, "B\u1ea3n \u0111ang d\u00f9ng: 0.8.0", ""]);
    await qa(page, "/qa/hold");
    await click(page, "#setUpdBtn");
    assert.deepEqual(await footer(page), [CHECK, true, "\u0110ang ki\u1ec3m tra...", ""]);
    await qa(page, "/qa/release");
    await checked(page);
    assert.deepEqual(await footer(page), result, scenario);
    assert.equal(await focused(page), "setUpdBtn", scenario);
    assert.equal(await shown(page, "updatePill"), scenario === "soft-update-down", scenario); // a found version stands in the footer
    const writes = (await qa(page, "/qa/control", {})).writes.slice(before);
    assert.deepEqual(writes.map((w) => [w.path.split("/").pop(), Object.keys(w.body)]), [["check", ["endpoint_id"]]]); // nothing is installed
    assert.equal(writes[0].body.endpoint_id, await page.run(async () => (await (await fetch("/local/api/routes", { headers: { "X-PrintWork-Local-Token": "qa-csrf" } })).json()).routes.filter((r) => !r.hidden)[1].endpoint_id));
    await page.key("Tab");
    assert.equal(await focused(page), "saveSettingsBtn");
    await page.close();
  }
});

test("a check keeps the unsaved settings, and so does an update that could not start", async () => {
  const page = await browser.open("soft-update-lost");
  await click(page, "#settingsBtn");
  await click(page, ".ep-card:nth-child(4) .danger");
  const names = () => page.run(() => Array.from(document.querySelectorAll(".ep-name"), (n) => n.textContent));
  const draft = await names();
  await click(page, "#setUpdBtn");
  await checked(page);
  assert.deepEqual(await names(), draft);
  await click(page, "#setUpdBtn");
  await page.until("document.querySelector('#setUpdText.err')");
  assert.equal(await shown(page, "settingsView"), true);
  assert.deepEqual(await names(), draft);
  assert.equal(await focused(page), "setUpdBtn");
  await page.close();
});

test("a check that finds a required update opens its own screen", async () => {
  const page = await browser.open("late-required");
  await click(page, "#settingsBtn");
  await click(page, "#setUpdBtn");
  await page.until("!document.getElementById('updateView').classList.contains('hidden')");
  await page.close();
});

test("a required update whose manifest cannot be read says so and can be tried again", async () => {
  const page = await browser.open("required-down", { ready: "document.activeElement.classList.contains('btn-primary')" });
  const gate = () => page.run(() => {
    const q = (s) => document.querySelector("#updateView " + s);
    return [q(".form-err").textContent, Boolean(q(".upd-progress-label").offsetParent), q(".btn-primary").textContent, q(".btn-primary").disabled];
  });
  const ready = await gate();
  assert.deepEqual([ready[0], ready[1], ready[3]], ["", true, false]);
  for (let i = 0; i < 2; i++) {
    await qa(page, "/qa/hold");
    await click(page, "#updateView .btn-primary");
    await page.until("!document.querySelector('#updateView .form-err').textContent && document.querySelector('#updateView .btn-primary').disabled");
    await qa(page, "/qa/release");
    await page.until("document.querySelector('#updateView .form-err').textContent");
    assert.deepEqual(await gate(), ["Ch\u01b0a \u0111\u1ecdc \u0111\u01b0\u1ee3c th\u00f4ng tin phi\u00ean b\u1ea3n t\u1eeb m\u00e1y ch\u1ee7.", false, "Th\u1eed l\u1ea1i", false]);
  }
  await page.close();
});

test("Enter tries a failed required update again and never reaches Exit", async () => {
  const page = await browser.open("required-down", { ready: "document.activeElement.classList.contains('btn-primary')" });
  await page.run(() => { window.took = []; document.addEventListener("focusin", (e) => window.took.push(e.target.id || (e.target.classList.contains("btn-primary") ? "primary" : "exit"))); });
  for (let i = 1; i <= 2; i++) {
    await page.key("Enter");
    await page.until(`window.took.filter((x) => x !== "updTitle").length === ${i}`);
    await page.until("document.querySelector('#updateView .form-err').textContent");
  }
  assert.deepEqual(await page.run(() => window.took), ["updTitle", "primary", "updTitle", "primary"]);
  await page.close();
});

test("a message in the footer of Settings takes the place of the version text only", async () => {
  for (const size of [undefined, { width: 220, height: 227 }]) {
    const page = await browser.open("bad-folder", size);
    await click(page, "#settingsBtn");
    await click(page, "#saveSettingsBtn");
    await page.until("document.getElementById('settingsMsg').textContent");
    const at = await page.run(() => ["setUpdBtn", "settingsMsg", "saveSettingsBtn", "setUpdText"].map((id) => {
      const n = document.getElementById(id), r = n.getBoundingClientRect();
      return { shown: Boolean(n.offsetParent), left: r.left, right: r.right, top: r.top, bottom: r.bottom, cut: n.scrollWidth > n.clientWidth || n.scrollHeight > n.clientHeight + 1 };
    }));
    assert.deepEqual(at.map((b) => b.shown), [true, true, true, false], JSON.stringify(at));
    at.slice(0, 3).forEach((b, i, all) => {
      assert.ok(!b.cut && b.left >= 0 && b.right <= (size ? 220 : 440), JSON.stringify(at));
      assert.ok(!i || all[i - 1].right <= b.left || all[i - 1].bottom <= b.top, JSON.stringify(at)); // side by side or below
    });
    await click(page, "#setUpdBtn");
    await page.until("document.querySelector('#setUpdText.ok')");
    assert.equal(await shown(page, "settingsView") && await page.run(() => Boolean(document.getElementById("setUpdText").offsetParent)), true);
    await page.close();
  }
});

test("a long version number leaves Save settings whole, also at 200 % zoom", async () => {
  for (const size of [undefined, { width: 220, height: 227 }]) {
    const page = await browser.open("soft-update-long", size);
    await click(page, "#settingsBtn");
    await click(page, "#setUpdBtn");
    await checked(page);
    const at = await page.run(() => {
      const box = (id) => { const r = document.getElementById(id).getBoundingClientRect(); return [r.left, r.right, r.top, r.bottom]; };
      const save = document.getElementById("saveSettingsBtn"), text = document.getElementById("setUpdText");
      return { save: box("saveSettingsBtn"), text: box("setUpdText"), whole: save.scrollWidth <= save.clientWidth, cut: text.scrollWidth > text.clientWidth, width: innerWidth };
    });
    assert.ok(at.whole && !at.cut && at.save[1] <= at.width && at.text[1] <= at.width, JSON.stringify(at));
    assert.ok(at.text[1] <= at.save[0] || at.text[3] <= at.save[2], JSON.stringify(at));
    await page.close();
  }
});

// What the sign-in page says and allows about the selected server.
const verdict = (page) => page.run(async () => {
  const { I18N } = await import("/local/i18n.js");
  const [msg, view, toggle, details] = ["formMsg", "loginView", "adminToggle", "adminDetails"].map((id) => document.getElementById(id));
  return {
    says: Object.keys(I18N).find((k) => /^(Login|Err_network)_/.test(k) && I18N[k] === msg.textContent) || msg.textContent,
    cut: msg.scrollWidth > msg.clientWidth, blocked: document.getElementById("submitBtn").disabled, scrolls: view.scrollHeight > view.clientHeight,
    offered: !!toggle.getClientRects().length, open: toggle.getAttribute("aria-expanded") === "true", details: details.getClientRects().length ? details.textContent : ""
  };
});
const WRONG = { says: "Login_WrongServer", cut: false, blocked: true, scrolls: false, offered: true, open: false, details: "" };

test("a wrong server blocks signing in with one sentence and folds the details for the administrator", async () => {
  const hex = (s) => s.replace(/[^0-9a-f]/gi, "").toLowerCase();
  for (const [scenario, details] of [
    ["deployment-mismatch", ["https://10.0.0.10:8443", "77dd6a1d-342f-4ae7-a534-b27334063f13", "fb96629e-184d-49ab-ac56-52d26d921e54"]],
    ["cert-mismatch", ["https://10.0.0.10:8443", "CN=ds923.adver-tt.local", "CN=ADVER-TT-CA", "9b74c9897bac770ffc029102a200c5de3a1f6e8d2c4b7a90e1f3d5c7b9a2e4f6", "3fa91c0e7b2d4e8a9c11f05b6d2e7a3c84f0b1d29e6a7c5b3d8f2e4a6c9b1d07"]]
  ]) {
    const page = await browser.open(scenario);
    await page.until("document.getElementById('formMsg').textContent");
    assert.deepEqual(await verdict(page), WRONG, scenario);
    await page.run(() => document.getElementById("usernameInput").focus());
    await page.type("qa");
    assert.deepEqual(await verdict(page), WRONG, scenario + ": typing leaves the sentence");

    await page.run(() => document.getElementById("adminToggle").focus());
    await page.key("Enter");
    const open = await verdict(page);
    assert.equal(open.open, true, scenario);
    for (const value of details) assert.ok(open.details.includes(value) || hex(open.details).includes(value), scenario + ": " + value);

    await click(page, ".route-row:nth-child(3)");
    assert.deepEqual(await verdict(page), { says: "", cut: false, blocked: false, scrolls: false, offered: false, open: false, details: "" }, scenario + ": another server");
    await click(page, ".route-row:nth-child(1)");
    assert.deepEqual(await verdict(page), WRONG, scenario + ": folded again");
    await page.close();
  }
});

test("a server replaced after the list was read is blocked the same way, without a dialog", async () => {
  const page = await browser.open("server-replaced");
  await page.run(() => { document.getElementById("usernameInput").value = "qa"; document.getElementById("passwordInput").value = "qa"; });
  await click(page, "#submitBtn");
  await page.until("document.getElementById('formMsg').textContent");
  assert.deepEqual(await verdict(page), WRONG);
  assert.equal(await shown(page, "pwModal"), false);
  await page.close();
});

test("what comes back about one server is not written under another one picked meanwhile", async () => {
  for (const [scenario, password] of [["server-replaced", "qa"], ["lan-ok", "wrong"]]) {
    const page = await browser.open(scenario);
    await page.run((p) => { document.getElementById("usernameInput").value = "qa"; document.getElementById("passwordInput").value = p; }, password);
    await qa(page, "/qa/hold");
    await click(page, "#submitBtn");
    await click(page, ".route-row:nth-child(3)");
    await qa(page, "/qa/release");
    await page.until("!document.getElementById('submitBtn').disabled");
    assert.deepEqual(await verdict(page), { says: "", cut: false, blocked: false, scrolls: false, offered: false, open: false, details: "" }, scenario);
    await page.close();
  }
});

test("a print operator outside the workshop network is told which server to choose", async () => {
  for (const size of [undefined, { width: 220, height: 227 }]) {
    const page = await browser.open("lan-ok", size);
    await page.run(() => { document.getElementById("usernameInput").value = "qa.workshop"; document.getElementById("passwordInput").value = "qa"; });
    await click(page, "#submitBtn");
    await page.until("document.getElementById('formMsg').textContent && !document.getElementById('submitBtn').disabled");
    const said = await verdict(page);
    assert.equal(said.says, "Err_network_zone_forbidden_login");
    assert.equal(said.cut, false);
    if (!size) assert.equal(said.scrolls, false);
    await page.close();
  }
});

test("a server that leaves the list during its own sign-in does not end that sign-in in silence", async () => {
  const page = await browser.open("workshop-lost");
  await page.run(() => { document.getElementById("usernameInput").value = "qa"; document.getElementById("passwordInput").value = "qa"; });
  await click(page, ".route-row:nth-child(5)");
  await click(page, "#submitBtn");
  await page.until("document.querySelectorAll('.route-row').length === 4 && !document.getElementById('submitBtn').disabled");
  assert.equal((await verdict(page)).says, "Login_RouteUnreachable");
  await page.close();
});

test("typing does not write the same sentence again for a screen reader to repeat", async () => {
  const page = await browser.open("deployment-mismatch");
  await page.until("document.getElementById('formMsg').textContent");
  await page.run(() => {
    window.rewritten = 0;
    new MutationObserver((list) => { window.rewritten += list.length; }).observe(document.getElementById("formMsg"), { childList: true, characterData: true, subtree: true });
    document.getElementById("usernameInput").focus();
  });
  await page.type("in01");
  assert.deepEqual(await verdict(page), WRONG);
  assert.equal(await page.run(() => window.rewritten), 0);
  await page.close();
});

test("a certificate Windows cannot verify is named instead of a server that does not answer", async () => {
  const page = await browser.open("public-root");
  await page.until("document.getElementById('formMsg').textContent");
  assert.deepEqual(await verdict(page), Object.assign({}, WRONG, { says: "Login_PublicRootRequired", offered: false }));
  await page.close();
});

test("at 200 % zoom the login view scrolls to a full-height server list and the submit button", async () => {
  const page = await browser.open("lan-ok", { width: 220, height: 227 });
  const measure = (selector) => page.run((s) => {
    const n = document.querySelector(s);
    n.scrollIntoView({ block: "center" });
    const r = n.getBoundingClientRect();
    const hit = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
    return { height: r.height, reachable: r.top >= 47 && r.bottom <= innerHeight && !!hit && n.contains(hit) };
  }, selector);
  assert.deepEqual(await measure("#routeList"), { height: 114, reachable: true });
  assert.deepEqual(await measure("#submitBtn"), { height: 38, reachable: true });
  await page.close();

  const update = await browser.open("update-required", { width: 220, height: 227, ready: "document.querySelector('.upd-actions')" });
  assert.equal(await update.run(() => {
    document.querySelector("#updateView").scrollTop = 0;
    return document.querySelector(".upd-head").getBoundingClientRect().top >= 47;
  }), true);
  await update.close();

  // The normal window size needs no scrolling, so no scrollbar may appear.
  const normal = await browser.open("lan-ok");
  assert.equal(await normal.run(() => { const v = document.querySelector("#loginView"); return v.scrollHeight - v.clientHeight; }), 0);
  await normal.close();
});

const savedRoutes = async (page) => {
  await qa(page, "/qa/hold"); // Settings closes on the old list, which the sign-in screen shows until the new one arrives
  await click(page, "#saveSettingsBtn");
  await page.until("document.getElementById('settingsView').classList.contains('hidden')");
  await page.run(() => { document.querySelector(".route-row").id = "oldRow"; });
  await qa(page, "/qa/release");
  await page.until("!document.getElementById('oldRow')");
  await page.until("!document.getElementById('submitBtn').disabled");
  return page.run(() => Array.from(document.querySelectorAll(".route-row"), (r) => r.querySelector(".route-name").textContent + " " + r.querySelector(".route-host").textContent));
};

test("servers can be added, edited and deleted, then saved together", async () => {
  const page = await openSettings();
  await click(page, "#addEpBtn");
  await page.type("May moi");
  await page.key("Enter");
  await page.type("may-moi.local");
  await page.key("Enter");
  await click(page, '.ep-card:nth-child(3) [data-action="edit"]');
  await page.run(() => document.getElementById("epNameInput").select());
  await page.type("VPN 2");
  await click(page, "#epFormSave");
  await click(page, '.ep-card:nth-child(5) [data-action="delete"]');
  const rows = await savedRoutes(page);
  assert.equal(rows.length, 4);
  assert.equal(rows[0], "May moi may-moi.local");
  assert.equal(rows[2], "VPN 2 100.88.10.10");
  assert.equal(rows.some((r) => r.includes("pw-bak")), false);
  await page.close();
});

test("signing in asks for both fields, says a wrong password and sends the remember choice", async () => {
  const page = await browser.open("lan-ok");
  // Bodies of the sign-in requests; the page leaves this harness unchanged when it succeeds.
  await page.run(() => { const f = window.fetch; window.sent = []; window.fetch = (u, o) => { if (String(u).endsWith("/auth/login")) window.sent.push(JSON.parse(o.body)); return f(u, o); }; });
  const message = () => page.run(() => document.getElementById("formMsg").textContent);
  const word = (key) => page.run(async (k) => (await import("/local/i18n.js")).I18N[k], key);
  await click(page, "#usernameInput");
  await page.type("an.nv");
  await page.key("Enter");
  assert.equal(await message(), await word("Login_NeedCredentials"));
  assert.deepEqual(await page.run(() => window.sent), []);
  await click(page, "#passwordInput");
  await page.type("wrong");
  await page.key("Enter");
  const refused = await word("Err_ad_invalid_credentials");
  await page.until("document.getElementById('formMsg').textContent === " + JSON.stringify(refused));
  await page.run(() => document.getElementById("passwordInput").select());
  await page.type("dung-mat-khau");
  await click(page, "#rememberChk");
  await page.key("Enter");
  await page.until("window.sent.filter((b) => b.step === 'credentials').length === 2");
  assert.deepEqual(await page.run(() => window.sent.filter((b) => b.step === "credentials").map((b) => [b.username, b.password, b.remember])), [["an.nv", "wrong", true], ["an.nv", "dung-mat-khau", false]]);
  await page.until("document.getElementById('submitBtn').disabled");
  await page.close();
});

test("closing Settings without saving drops the added server and changes nothing", async () => {
  const page = await openSettings();
  const rows = () => page.run(() => Array.from(document.querySelectorAll(".route-row .route-name"), (n) => n.textContent));
  const cards = () => page.run(() => document.querySelectorAll(".ep-card").length);
  const was = [await rows(), await cards()];
  await click(page, "#addEpBtn");
  await page.type("May nhap");
  await page.key("Enter");
  await page.type("may-nhap.local");
  await page.key("Enter");
  assert.equal(await cards(), was[1] + 1);
  await page.key("Escape");
  assert.deepEqual(await rows(), was[0]);
  await click(page, "#settingsBtn");
  assert.equal(await cards(), was[1]);
  await page.close();
});

test("the automatic theme follows Windows, also while the page is open", async () => {
  const page = await browser.open("lan-ok");
  assert.deepEqual(await page.run(() => Array.from(document.querySelectorAll("[data-theme-choice]"), (n) => n.dataset.themeChoice).sort()), ["auto", "dark", "light"]);
  await click(page, '[data-theme-choice="auto"]');
  for (const scheme of ["dark", "light"]) {
    await page.scheme(scheme);
    await page.until("document.documentElement.dataset.theme === '" + scheme + "'");
  }
  await page.close();
});

test("the page starts in the theme the host sent, before any settings are read", async () => {
  // The update gate never reads the settings, so only the served page can say dark here.
  const page = await browser.open("update-required", { theme: "dark", ready: "document.querySelector('.upd-actions')" });
  await page.scheme("light");
  await page.run(() => { delete document.documentElement.dataset.theme; });
  await page.reload();
  await page.until("document.documentElement.dataset.theme && document.querySelector('.upd-actions')");
  assert.equal(await page.run(() => document.documentElement.dataset.theme), "dark");
  await page.close();
});

test("the page cannot be zoomed, and other Ctrl keys and the plain wheel keep working", async () => {
  const page = await browser.open("lan-ok");
  assert.deepEqual(await page.run(() => {
    const blocked = (e) => !document.getElementById("usernameInput").dispatchEvent(e);
    const key = (k, ctrlKey) => blocked(new KeyboardEvent("keydown", { key: k, ctrlKey, bubbles: true, cancelable: true }));
    const wheel = (ctrlKey) => blocked(new WheelEvent("wheel", { deltaY: -100, ctrlKey, bubbles: true, cancelable: true }));
    return { zoom: [wheel(true), ...["+", "=", "-", "_", "0"].map((k) => key(k, true))], rest: [wheel(false), key("a", true), key("v", true), key("0", false), key("-", false)] };
  }), { zoom: [true, true, true, true, true, true], rest: [false, false, false, false, false] });
  await page.close();
});

test("Settings opens only once the server list has loaded, and saving then keeps every server", async () => {
  const page = await browser.open("slow-routes", { ready: "document.documentElement.classList.contains('pw-ready')" });
  assert.equal(await page.run(() => document.getElementById("settingsBtn").disabled), true);
  assert.equal(await page.run(() => document.getElementById("submitBtn").disabled), true); // no server verified yet
  await click(page, "#settingsBtn");
  assert.equal(await shown(page, "settingsView"), false);
  await page.run(() => fetch("/qa/release").then(() => null));
  await page.until("!document.getElementById('settingsBtn').disabled && !document.getElementById('submitBtn').disabled");
  const before = await page.run(() => document.querySelectorAll(".route-row").length);
  await click(page, "#settingsBtn");
  assert.equal((await savedRoutes(page)).length, before);
  await page.close();
});

test("a server list that changed after Settings opened makes the save stale instead of overwriting it", async () => {
  const page = await browser.open("lan-ok");
  await page.run(() => fetch("/qa/hold").then(() => null));
  await click(page, "#probeBtn");
  await click(page, "#settingsBtn");
  // Another window adds a server, then the held list arrives with the newer revision.
  await page.run(async () => {
    const headers = { "X-PrintWork-Local-Token": "qa-csrf", "Content-Type": "application/json" };
    const routes = [{ endpoint_id: "other", label: "Other window", origin: "https://other.local:8443" }];
    await fetch("/local/api/routes", { method: "PUT", headers, body: JSON.stringify({ expected_revision: "r1", routes }) });
    await fetch("/qa/release");
  });
  await page.until("!document.getElementById('probeBtn').disabled");
  await click(page, "#saveSettingsBtn");
  await page.until("document.getElementById('settingsMsg').textContent");
  assert.equal(await shown(page, "settingsView"), true);
  assert.deepEqual(await page.run(() => Array.from(document.querySelectorAll(".ep-name"), (n) => n.textContent)), ["Other window"]);
  await page.close();
});

for (const [width, height] of [[440, 454], [220, 227]]) {
  test("a 63-character server name stops before the status icon at " + width + " px and stays readable", async () => {
    const page = await openSettings({ width, height });
    const name = "M".repeat(63);
    await click(page, '.ep-card:nth-child(2) [data-action="edit"]');
    await page.run(() => document.getElementById("epNameInput").select());
    await page.type(name);
    await click(page, "#epFormSave");
    assert.equal(await page.run(() => document.querySelector(".ep-card:nth-child(2) .ep-name").title), name);
    await savedRoutes(page);
    const row = await page.run(() => {
      const r = document.querySelector(".route-row:nth-child(2)"), n = r.querySelector(".route-name");
      return { gap: r.querySelector(".route-right").getBoundingClientRect().left - n.getBoundingClientRect().right, title: n.title, text: r.textContent };
    });
    assert.ok(row.gap >= 0, "gap " + row.gap);
    assert.equal(row.title, name);
    assert.ok(row.text.includes(name));
    await page.close();
  });
}

test("at 200 % zoom dialogs, messages and the top bar are not cut", async () => {
  const small = { width: 220, height: 227 };
  // Selectors whose content is wider than their box, or that leave the window; hidden ones count as missing.
  const cut = (page, ...selectors) => page.run((list) => list.filter((s) => {
    const n = document.querySelector(s);
    if (!n || !n.getClientRects().length) return true;
    const r = n.getBoundingClientRect();
    return n.scrollWidth > n.clientWidth || r.left < 0 || r.right > innerWidth;
  }), selectors);

  const login = await browser.open("lan-confirm", small);
  await login.until("document.getElementById('formMsg').textContent"); // the certificate hint
  assert.deepEqual(await cut(login, "#formMsg", ".topbar", ".theme-seg"), []);
  // The host gives way first: a name that fits on its own is not shortened by a fraction of a pixel.
  // scrollWidth rounds that fraction away, so compare with the measured text.
  assert.deepEqual(await login.run(() => Array.from(document.querySelectorAll(".route-name")).filter((n) => {
    const text = document.createRange(), style = getComputedStyle(n);
    text.selectNodeContents(n);
    return n.getBoundingClientRect().width - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight) < text.getBoundingClientRect().width;
  }).map((n) => n.textContent)), []);
  await login.run(() => { document.getElementById("usernameInput").value = "qa"; document.getElementById("passwordInput").value = "qa"; });
  await click(login, "#submitBtn");
  await login.until("document.querySelector('.confirm-note') && document.querySelector('.confirm-note').textContent");
  assert.deepEqual(await cut(login, "#pwModalCard", ".confirm-foot", ".confirm-btns", ".confirm-btns .btn-primary"), []);
  await login.close();

  for (const scenario of ["cert-mismatch", "deployment-mismatch"]) {
    const wrong = await browser.open(scenario, small);
    await click(wrong, "#adminToggle");
    assert.deepEqual(await cut(wrong, "#formMsg", "#adminToggle", "#adminDetails"), [], scenario);
    await wrong.close();
  }

  const settings = await openSettings(small);
  await click(settings, "#addEpBtn");
  await settings.run(() => document.getElementById("epUrlInput").focus());
  await settings.type("a b");
  await settings.key("Enter");
  assert.deepEqual(await cut(settings, "#epFormErr"), []);
  await settings.key("Escape");
  await settings.run(() => { document.getElementById("uncSanXuatInput").value = "x"; });
  await click(settings, "#saveSettingsBtn");
  assert.deepEqual(await cut(settings, "#settingsMsg", ".settings-footer", "#saveSettingsBtn"), []);
  await settings.close();

  const update = await browser.open("soft-update", small);
  await update.until("!document.getElementById('updatePill').classList.contains('hidden')");
  assert.deepEqual(await cut(update, ".topbar", ".theme-seg"), []);
  assert.ok(await update.run(() => {
    const [logo, pill] = [".brand-wordmark", "#updatePill"].map((s) => document.querySelector(s).getBoundingClientRect());
    return document.getElementById("updatePill").textContent.length > 0 && (logo.right <= pill.left || logo.bottom <= pill.top);
  }));
  await update.close();
});

test("the move buttons reorder servers from the keyboard, keep focus and are saved", async () => {
  const page = await openSettings();
  const names = () => page.run(() => Array.from(document.querySelectorAll(".ep-name"), (n) => n.textContent));
  const [first, second, ...rest] = await names();
  const state = (action, n) => page.run((a, i) => {
    const b = document.querySelector(".ep-card:nth-child(" + i + ') [data-action="' + a + '"]');
    return [b.disabled, b.getAttribute("aria-label")];
  }, action, n);
  assert.equal((await state("up", 1))[0], true);
  assert.equal((await state("down", 5))[0], true);
  const [disabled, label] = await state("down", 1);
  assert.equal(disabled, false);
  assert.ok(label.includes(first), label);

  await page.run(() => document.querySelector('.ep-card:nth-child(2) [data-action="down"]').focus());
  await page.key("Enter");
  assert.deepEqual(await names(), [first, rest[0], second, ...rest.slice(1)]);
  assert.equal(await focused(page), "down:" + second);
  await page.key(" ");
  await page.key("Enter");
  assert.deepEqual(await names(), [first, ...rest, second]);
  assert.equal(await focused(page), "up:" + second); // at the end "down" is disabled, focus stays on the card
  const rows = await savedRoutes(page);
  assert.ok(rows[rows.length - 1].startsWith(second), rows.join());
  await page.close();
});

test("dragging a server card still reorders", async () => {
  const page = await openSettings();
  const order = await page.run(async () => {
    const card = document.querySelector(".ep-card"), r = card.getBoundingClientRect();
    const fire = (type, y) => (type === "pointerdown" ? card : window).dispatchEvent(new PointerEvent(type, { bubbles: true, button: 0, clientX: r.left + 20, clientY: y }));
    fire("pointerdown", r.top + 10);
    fire("pointermove", r.top + 20);
    fire("pointermove", r.top + 10 + r.height + 30);
    fire("pointerup", r.top + 10 + r.height + 30);
    const moved = card.querySelector(".ep-name").textContent;
    await new Promise((resolve) => setTimeout(resolve, 300));
    return Array.from(document.querySelectorAll(".ep-name"), (n) => n.textContent).indexOf(moved);
  });
  assert.equal(order, 1);
  await page.close();
});

const lowContrast = (page, root) => page.run(probe, root);

for (const theme of ["light", "dark"]) {
  test("all text on Login, Settings and the dialogs reaches 4.5:1, " + theme, async () => {
    const login = await browser.open("lan-ok", { theme });
    assert.deepEqual(await lowContrast(login, "body"), []);
    await login.run(() => document.querySelectorAll(".route-right").forEach((n) => { n.className = "route-right num probing"; }));
    assert.deepEqual(await lowContrast(login, "#routeList"), []);
    await click(login, "#settingsBtn");
    await click(login, "#uncToggle");
    await click(login, "#addEpBtn");
    assert.deepEqual(await lowContrast(login, "body"), []);
    await login.run(() => document.getElementById("epUrlInput").focus());
    await login.type("http://bad");
    await login.key("Enter");
    assert.deepEqual(await lowContrast(login, "body"), []);
    await login.close();

    for (const scenario of ["cert-mismatch", "deployment-mismatch"]) {
      const page = await browser.open(scenario, { theme });
      await click(page, "#adminToggle");
      assert.deepEqual(await lowContrast(page, "body"), [], scenario);
      await page.close();
    }
    for (const scenario of ["lan-confirm", "soft-update"]) {
      const page = await browser.open(scenario, { theme });
      if (scenario === "soft-update") {
        await page.until("!document.getElementById('updatePill').classList.contains('hidden')");
        assert.deepEqual(await lowContrast(page, "body"), []);
        await click(page, "#updatePill");
      } else {
        await page.run(() => { document.getElementById("usernameInput").value = "qa"; document.getElementById("passwordInput").value = "qa"; });
        await click(page, "#submitBtn");
      }
      await page.until("!document.getElementById('pwModal').classList.contains('hidden')");
      assert.deepEqual(await lowContrast(page, "#pwModalCard"), [], scenario);
      await page.close();
    }
    for (const scenario of ["update-required", "update-progress"]) {
      const page = await browser.open(scenario, { theme, ready: "document.querySelector('.upd-actions')" });
      assert.deepEqual(await lowContrast(page, "body"), [], scenario);
      await page.close();
    }
  });
}
