// Inline edit of one Orders row (mockup startInlineOrderEdit). The form starts from the order detail, every write carries the revision
// that was read, and a 409 shows both versions: nothing is overwritten until the user picks one.
import { API, $, t, el, ico, call, errorText, store, fmtDate, isoFromMs, fmtDim, mmPerDim, loadCatalogs } from "../core/store.js";
import { setNotice } from "../core/notice-bar.js";
import { closePopover, showToast, requestConfirm } from "../core/confirm-modal.js";
import { openMenu } from "../core/popover-menu.js";
import { openCalendar, closeCalendar } from "../core/pw-calendar-widget.js";
import { activePrinters, printerLabel, performerOptions, openPicker } from "./orders-menus.js";

const VN_SEC = 7 * 3600;
const NO_DUE_TIME = 17 * 3600; // 05:00 PM, the mockup's default delivery time
const dueAt = (iso, before) => Date.UTC(+iso.slice(0, 4), +iso.slice(5, 7) - 1, +iso.slice(8, 10)) / 1000 - VN_SEC + (before === null ? NO_DUE_TIME : (before + VN_SEC) % 86400);
const dueIsoOf = (sec) => (sec === null ? "" : isoFromMs(sec * 1000));
const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);
const catalog = (kind) => (store.catalogs && store.catalogs[kind]) || [];
const nameOf = (kind, id) => { const x = catalog(kind).find((c) => c.id === id); return x ? x.name : ""; };

// Editable values in API units (mm, epoch seconds, catalog ids).
function valuesOf(d) {
  const o = d.order;
  return {
    customer: o.customer_name || "", printer: o.printer_id, material: o.material_id,
    performer: { username: o.performer_username || "", name: o.performer_display_name || o.performer_username || "" },
    size: [o.width_mm, o.height_mm], qty: o.quantity, due: o.expected_delivery_at, received: o.received_date || "",
    finishes: (d.post_process_ids || []).slice().sort((a, b) => a - b), note: o.notes || ""
  };
}
// field -> [column, API fields, text for the cell and the comparison]
const FIELDS = {
  customer: ["customer", (v) => ({ customer_name: v }), (v) => v],
  printer: ["printer", (v) => ({ printer_id: v }), (v) => nameOf("printers", v)],
  material: ["material", (v) => ({ material_id: v }), (v) => nameOf("materials", v)],
  performer: ["performer", (v) => ({ performer_username: v.username, performer_display_name: v.name }), (v) => v.name],
  size: ["dims", (v) => ({ width_mm: v[0], height_mm: v[1] }), (v) => v.map((x) => (x === null ? "" : fmtDim(x))).join("\u00d7")],
  qty: ["qty", (v) => ({ quantity: v }), (v) => (v === null ? "" : String(v))],
  due: ["due", (v) => ({ expected_delivery_at: v }), (v) => fmtDate(dueIsoOf(v))],
  received: ["received", (v) => ({ received_date: v }), (v) => fmtDate(v)],
  finishes: ["finishes", (v) => ({ post_process_ids: v }), (v) => v.map((id) => nameOf("post_processes", id)).join(", ")],
  note: ["note", (v) => ({ notes: v }), (v) => v]
};

// ctx: {table, label(colKey), isManager(), focusTable(), onSaved(id), onStale(id): the row on screen is behind the server}
export function createRowEditor(ctx) {
  let cur = null; // {id, code, published, revision, base, form, col, tr}
  let turn = 0;

  // ---------- Controls ----------
  function control(cls, field, aria) {
    const b = el("button", cls);
    b.type = "button";
    b.dataset.editField = field;
    b.setAttribute("aria-label", aria);
    return b;
  }
  function input(field, value, aria, onInput) {
    const i = el("input", "inline-edit-inp");
    i.type = "text";
    i.value = value;
    i.dataset.editField = field;
    i.setAttribute("aria-label", aria);
    i.addEventListener("input", () => onInput(i.value.trim()));
    return i;
  }
  const number = (field, value, aria, scale, onInput) => {
    const i = input(field, value, aria, (v) => onInput(v ? Number(v.replace(",", ".")) * scale : null));
    i.classList.add("num");
    i.inputMode = "decimal";
    return i;
  };
  function pick(field, open) {
    const label = ctx.label(FIELDS[field][0]);
    const b = control("pw-cell-pick is-edit", field, label);
    b.setAttribute("aria-haspopup", "true");
    const text = el("span");
    const val = el("span", "pw-cell-pick-val");
    val.appendChild(text);
    const chev = el("span", "pw-cell-pick-ico");
    chev.appendChild(ico("chevron-down", 12));
    b.appendChild(val);
    b.appendChild(chev);
    b.pwSync = () => {
      text.textContent = FIELDS[field][2](cur.form[field]);
      b.setAttribute("aria-label", label + ": " + text.textContent);
    };
    b.addEventListener("click", (e) => { e.stopPropagation(); open(b, label); });
    return b;
  }
  const resync = () => cur.tr.querySelectorAll(".pw-cell-pick").forEach((b) => b.pwSync());
  const fits = (printerId, materialId) => {
    const m = catalog("printer_materials").find((x) => x.printer_id === printerId);
    return !m || !m.material_ids || m.material_ids.indexOf(materialId) >= 0;
  };
  const materialsFor = (printerId) => catalog("materials").filter((m) => m.active !== false && fits(printerId, m.id));

  function openFinishes(anchor, label) {
    const list = el("div", "pw-pick-list");
    catalog("post_processes").filter((p) => p.active !== false || cur.form.finishes.indexOf(p.id) >= 0).forEach((p) => {
      const row = el("label", "cf-val-row");
      const box = el("input");
      box.type = "checkbox";
      box.dataset.pick = String(p.id);
      box.checked = cur.form.finishes.indexOf(p.id) >= 0;
      box.addEventListener("change", () => {
        cur.form.finishes = cur.form.finishes.filter((x) => x !== p.id).concat(box.checked ? [p.id] : []).sort((a, b) => a - b);
        resync();
      });
      row.appendChild(box);
      row.appendChild(el("span", null, p.name));
      list.appendChild(row);
    });
    openMenu(anchor, list, { role: "dialog", arrows: true, label });
  }
  function dateCell(field, isoOf, set) {
    const label = ctx.label(FIELDS[field][0]);
    const b = control("pw-date-btn num", field, label);
    const text = el("span");
    b.appendChild(text);
    b.appendChild(ico("calendar", 12));
    const sync = () => {
      text.textContent = fmtDate(isoOf());
      b.setAttribute("aria-label", label + ": " + text.textContent);
    };
    sync();
    b.addEventListener("click", (e) => {
      e.stopPropagation();
      openCalendar(b, isoOf() || store.todayIso, (iso) => {
        if (!cur) return;
        set(iso);
        sync();
        b.focus();
      }, { todayIso: store.todayIso, focus: true });
    });
    if (field !== "due") return b;
    const box = el("div", "pw-edit-pair");
    const x = control("btn-icon pw-grp-btn", "dueClear", t("Office_ClearDate"));
    x.appendChild(ico("x", 11, 2));
    x.addEventListener("click", (e) => { e.stopPropagation(); set(""); sync(); });
    box.appendChild(b);
    box.appendChild(x);
    return box;
  }
  const EDITORS = {
    customer: (label) => input("customer", cur.form.customer, label, (v) => { cur.form.customer = v; }),
    note: (label) => input("note", cur.form.note, label, (v) => { cur.form.note = v; }),
    qty: (label) => number("qty", FIELDS.qty[2](cur.form.qty), label, 1, (v) => { cur.form.qty = v; }),
    dims: () => {
      const box = el("div", "pw-edit-pair");
      [t("Detail_Width"), t("Detail_Height")].forEach((label, i) => {
        if (i) box.appendChild(el("span", "pw-muted", "x"));
        const mm = cur.form.size[i];
        box.appendChild(number("size" + i, mm === null ? "" : fmtDim(mm), label, mmPerDim(), (v) => {
          cur.form.size = cur.form.size.map((old, k) => (k === i ? (v === null ? null : Math.round(v)) : old));
        }));
      });
      return box;
    },
    due: () => dateCell("due", () => dueIsoOf(cur.form.due), (iso) => { cur.form.due = iso ? dueAt(iso, cur.base.due) : null; }),
    received: () => dateCell("received", () => cur.form.received, (iso) => { cur.form.received = iso; }),
    printer: () => pick("printer", (b, label) => openPicker(b, activePrinters().map((p) => ({ value: p.id, label: printerLabel(p) })), {
      current: cur.form.printer, label,
      onPick: (x) => {
        cur.form.printer = x.value;
        // As in the mockup: a material the new printer cannot take is replaced, in plain sight, by the first one it can.
        const ok = materialsFor(x.value);
        if (ok.length && !ok.some((m) => m.id === cur.form.material)) cur.form.material = ok[0].id;
        resync();
      }
    })),
    material: () => pick("material", (b, label) => openPicker(b, materialsFor(cur.form.printer).map((m) => ({ value: m.id, label: m.name })), {
      current: cur.form.material, label, onPick: (x) => { cur.form.material = x.value; resync(); }
    })),
    performer: () => pick("performer", (b, label) => openPicker(b, performerOptions(), {
      current: cur.form.performer.username, label, free: t("Office_OtherPerformer"), onPick: (x) => { cur.form.performer = { username: x.value, name: x.label }; resync(); }
    })),
    finishes: () => pick("finishes", openFinishes)
  };

  // ---------- Open and close ----------
  function begin(state) {
    turn++;
    cur = state;
    cur.tr = ctx.table.beginEdit(cur.id, (colKey) => (EDITORS[colKey] ? EDITORS[colKey](ctx.label(colKey)) : null));
    if (!cur.tr) { // filtered out or deleted meanwhile
      cur = null;
      if (!same(state.form, state.base)) keep(state);
      return;
    }
    resync();
    cur.tr.addEventListener("keydown", (e) => {
      if (e.key === "Escape") cancel();
      else if (e.key === "Enter" && (e.target.tagName !== "BUTTON" || e.ctrlKey)) commit();
      else return;
      e.preventDefault();
      e.stopPropagation();
    });
    const cell = cur.tr.querySelector('td[data-col-key="' + cur.col + '"]');
    const first = (cell && cell.querySelector("input, button")) || cur.tr.querySelector("input, button");
    if (first) {
      first.focus({ preventScroll: true });
      if (first.select) first.select();
    }
  }
  // The form of a failed save comes back in place; while another row is open it waits in a line that names its order.
  function reopen(s, why) {
    if (cur) keep(s, why); else begin(s);
  }
  function keep(s, why) {
    const key = "unsaved-" + s.id;
    const act = (fn) => () => { setNotice(key, null); fn(); };
    setNotice(key, {
      tab: "orders", danger: true, text: t("Office_UnsavedRow", s.code), detail: why,
      actions: [[t("Office_ReopenEdit"), act(() => { commit(); begin(s); })], [t("Office_DropInput"), act(() => {})]]
    });
  }
  async function start(row, colKey) {
    if (cur && cur.id === row.id) return;
    commit();
    const mine = ++turn;
    if (!store.catalogs) await loadCatalogs();
    const res = await call("GET", API.order(row.id));
    if (mine !== turn) return;
    if (!res.ok) { showToast(errorText(res)); return; }
    const o = res.data.order;
    if (o.status !== "pending") { showToast(t("Err_order_immutable_in_status")); return; }
    begin({ id: row.id, code: row.code, published: Boolean(o.published_at), revision: o.revision, base: valuesOf(res.data), form: valuesOf(res.data), col: colKey });
  }
  function close() {
    const was = cur;
    cur = null;
    turn++;
    closePopover();
    closeCalendar();
    ctx.table.endEdit();
    return was;
  }
  function cancel() {
    if (cur) close();
  }

  // ---------- Save ----------
  function problem(s, changed) {
    const f = s.form;
    const bad = (n) => !Number.isInteger(n) || n <= 0;
    if (s.published && !f.customer) return ["customer", t("Office_CustomerRequired")];
    if (changed.indexOf("size") >= 0 && f.size.some(bad)) return ["size", t("Office_SizeInvalid")];
    if (changed.indexOf("qty") >= 0 && bad(f.qty)) return ["qty", t("Office_SizeInvalid")];
    if (f.due !== null && f.received && dueIsoOf(f.due) < f.received) return ["due", t("Office_DueBeforeReceived")];
    const p = catalog("printers").find((x) => x.id === f.printer);
    const narrow = Math.min(f.size[0], f.size[1]);
    if (p && p.max_width_mm && narrow > p.max_width_mm) return ["size", t("Office_WidthExceeds", narrow, p.name, p.max_width_mm)];
    // As the server: a published order keeps an old pair until one side of it changes.
    const pairMatters = !s.published || changed.indexOf("printer") >= 0 || changed.indexOf("material") >= 0;
    if (pairMatters && f.printer && f.material && !fits(f.printer, f.material)) return ["material", t("Err_material_incompatible")];
    return null;
  }
  // Closes the form at once; a refused or failed save opens it again with the same input.
  async function commit() {
    if (!cur) return;
    const s = close();
    const changed = Object.keys(FIELDS).filter((f) => !same(s.form[f], s.base[f]));
    if (!changed.length) return;
    const bad = problem(s, changed);
    if (bad) {
      showToast(bad[1]);
      // After the click that ended the edit has done its own work on the table.
      setTimeout(() => reopen(Object.assign(s, { col: FIELDS[bad[0]][0] }), bad[1]), 0);
      return;
    }
    let reason = { reason_code: null, reason_text: null };
    if (s.published && !ctx.isManager()) {
      reason = await requestConfirm({ message: t("Office_SaveConfirm", s.code), reasonGroup: changed.indexOf("printer") >= 0 ? "change_printer" : "edit", requireReason: true });
      if (!reason) {
        reopen(s);
        return;
      }
    }
    await send(s, changed, reason);
  }
  async function send(s, changed, reason) {
    // The server takes a printer change on a published order only through change-printer.
    const printerApart = s.published && changed.indexOf("printer") >= 0;
    const fields = changed.filter((f) => !(printerApart && f === "printer"));
    let revision = s.revision;
    if (fields.length) {
      const res = await call("PATCH", API.order(s.id), Object.assign({ expected_revision: revision }, reason, ...fields.map((f) => FIELDS[f][1](s.form[f]))));
      if (!res.ok) { failed(s, changed, reason, res); return; }
      revision = res.data.order.revision;
    }
    if (printerApart) {
      const res = await call("POST", API.orderAction(s.id, "change-printer"), Object.assign({ expected_revision: revision, printer_id: s.form.printer }, reason));
      if (!res.ok && !fields.length) { failed(s, changed, reason, res); return; }
      if (!res.ok) {
        showToast(t("Office_EditPartial", s.code, errorText(res)));
        ctx.onSaved(s.id);
        return;
      }
    }
    showToast(t("Office_Saved", s.code));
    ctx.onSaved(s.id);
  }
  function failed(s, changed, reason, res) {
    if (res.status === 409 && res.data.error_code === "revision_conflict") { conflict(s, changed, reason); return; }
    const why = errorText(res);
    showToast(why);
    if (res.status === 403 || res.status === 404 || res.status === 409) ctx.onStale(s.id);
    else reopen(s, why);
  }

  // ---------- Conflict ----------
  async function conflict(s, changed, reason) {
    const res = await call("GET", API.order(s.id));
    if (!res.ok || res.data.order.status !== "pending") {
      showToast(res.ok ? t("Err_order_immutable_in_status") : errorText(res));
      ctx.onStale(s.id);
      return;
    }
    const theirs = valuesOf(res.data);
    const choice = await askConflict(s, changed, theirs);
    Object.assign(s, { revision: res.data.order.revision, base: theirs, published: Boolean(res.data.order.published_at) });
    // Fields this user did not touch always follow the server.
    s.form = Object.assign({}, theirs, Object.fromEntries(changed.map((f) => [f, s.form[f]])));
    if (choice === "mine") { await send(s, changed, reason); return; }
    if (choice === "back") reopen(s);
    ctx.onStale(s.id);
  }
  function askConflict(s, changed, theirs) {
    return new Promise((resolve) => {
      const modal = el("div", "pw-modal-backdrop");
      modal.id = "ordersConflict";
      modal.setAttribute("role", "alertdialog");
      modal.setAttribute("aria-modal", "true");
      modal.setAttribute("aria-labelledby", "ordersConflictTitle");
      const bar = el("div", "confirm-bar");
      const title = el("div", "confirm-bar-msg", s.code + ": " + t("Office_ConflictTitle"));
      title.id = "ordersConflictTitle";
      bar.appendChild(title);
      const table = el("table", "orders-conflict-table");
      const line = (header, cells) => {
        const tr = el("tr");
        cells.forEach((text, i) => {
          const n = el(header || i === 0 ? "th" : "td", null, text || "\u2014");
          if (header || i === 0) n.scope = header ? "col" : "row";
          tr.appendChild(n);
        });
        table.appendChild(tr);
      };
      line(true, [t("Office_ConflictField"), t("Office_ConflictMine"), t("Cert_Server")]);
      changed.forEach((f) => line(false, [ctx.label(FIELDS[f][0]), FIELDS[f][2](s.form[f]), FIELDS[f][2](theirs[f])]));
      bar.appendChild(table);
      const btns = el("div", "confirm-btns");
      const done = (choice) => {
        modal.remove();
        ctx.focusTable();
        resolve(choice);
      };
      [["back", "", t("Office_EditMore")], ["mine", "btn-danger-ghost", t("Office_KeepMine")], ["server", "btn-primary", t("Office_UseServer")]].forEach(([id, cls, label]) => {
        const b = el("button", "btn " + cls, label);
        b.type = "button";
        b.dataset.conflict = id;
        b.addEventListener("click", () => done(id));
        btns.appendChild(b);
      });
      bar.appendChild(btns);
      const card = el("div", "pw-modal-card");
      card.appendChild(bar);
      modal.appendChild(card);
      modal.addEventListener("keydown", (e) => {
        const list = Array.from(btns.children);
        const at = list.indexOf(document.activeElement);
        if (e.key === "Escape") done("back");
        else if (e.key === "Tab") list[(at + (e.shiftKey ? -1 : 1) + list.length) % list.length].focus();
        else return;
        e.preventDefault();
        e.stopPropagation();
      });
      document.body.appendChild(modal);
      btns.lastChild.focus(); // Enter keeps the server's version
    });
  }

  // A click anywhere outside the row saves it, as in the mockup.
  document.addEventListener("mousedown", (e) => {
    if (!cur || cur.tr.contains(e.target)) return;
    if (["sharedPopover", "pwWin11Cal", "pwConfirmModal"].some((id) => $(id).contains(e.target))) return;
    commit();
  }, true);

  return {
    start, commit, cancel,
    canEdit: (row) => store.user.role !== "operator" && (row.status === "draft" || row.status === "sync" || row.status === "ready")
  };
}
