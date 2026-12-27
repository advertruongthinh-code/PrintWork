// Inline edit of one Orders row (mockup startInlineOrderEdit). The form starts from the order detail, every write carries the revision
// that was read, and a 409 shows both versions: nothing is overwritten until the user picks one.
import { API, $, t, el, ico, call, isStale, errorText, store, fmtDate, isoFromMs, dimFromMm, dimToMm, loadCatalogs } from "../core/store.js";
import { FIELDS, MAX_LENGTH, same, catalog, materialsFor, withPrinter, valuesOf, keepInput, changedKeys, problems, saveRequests, sendRequests } from "../core/order-fields.js";
import { setNotice } from "../core/notice-bar.js";
import { closePopover, showToast, requestConfirm } from "../core/confirm-modal.js";
import { openMenu } from "../core/popover-menu.js";
import { openCalendar, closeCalendar } from "../core/pw-calendar-widget.js";
import { activePrinters, printerLabel, performerOptions, openPicker } from "./orders-menus.js";

const VN_SEC = 7 * 3600;
const NO_DUE_TIME = 17 * 3600; // 05:00 PM, the mockup's default delivery time
const dueAt = (iso, before) => Date.UTC(+iso.slice(0, 4), +iso.slice(5, 7) - 1, +iso.slice(8, 10)) / 1000 - VN_SEC + (before === null ? NO_DUE_TIME : (before + VN_SEC) % 86400);
const dueIsoOf = (sec) => (sec === null ? "" : isoFromMs(sec * 1000));
const KEYS = Object.keys(FIELDS);
const columnOf = (key) => (key === "width" || key === "height" ? "dims" : key);

// ctx: {table, label(colKey), isManager(), held(): a dialog covers the table, so no row may open, focusTable(), onSaved(id), onStale(id): the row on screen is behind the server}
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
    if (MAX_LENGTH[field]) i.maxLength = MAX_LENGTH[field];
    i.value = value;
    i.dataset.editField = field;
    i.setAttribute("aria-label", aria);
    i.addEventListener("input", () => onInput(i.value.trim()));
    return i;
  }
  const number = (field, value, aria, onInput) => {
    const i = input(field, value, aria, onInput);
    i.classList.add("num");
    i.inputMode = "decimal";
    return i;
  };
  function pick(field, open) {
    const label = ctx.label(field);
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
      text.textContent = FIELDS[field][1](cur.form);
      b.setAttribute("aria-label", label + ": " + text.textContent);
    };
    b.addEventListener("click", (e) => { e.stopPropagation(); open(b, label); });
    return b;
  }
  const resync = () => cur.tr.querySelectorAll(".pw-cell-pick").forEach((b) => b.pwSync());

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
    const label = ctx.label(field);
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
    qty: (label) => number("qty", cur.form.qty, label, (v) => { cur.form.qty = v; }),
    dims: () => {
      const box = el("div", "pw-edit-pair");
      ["width", "height"].forEach((key, i) => {
        if (i) box.appendChild(el("span", "pw-muted", "x"));
        box.appendChild(number(key, dimFromMm(cur.form[key]), t(FIELDS[key][0]), (v) => { cur.form[key] = dimToMm(v); }));
      });
      return box;
    },
    due: () => dateCell("due", () => dueIsoOf(cur.form.due), (iso) => { cur.form.due = iso ? dueAt(iso, cur.base.due) : null; }),
    received: () => dateCell("received", () => cur.form.received, (iso) => { cur.form.received = iso; }),
    printer: () => pick("printer", (b, label) => openPicker(b, activePrinters().map((p) => ({ value: p.id, label: printerLabel(p) })), {
      current: cur.form.printer, label,
      onPick: (x) => {
        Object.assign(cur.form, withPrinter(x.value, cur.form, cur.base));
        resync();
      }
    })),
    material: () => pick("material", (b, label) => openPicker(b, materialsFor(cur.form.printer).map((m) => ({ value: m.id, label: m.name })), {
      current: cur.form.material, label, onPick: (x) => { cur.form.material = x.value; resync(); }
    })),
    performer: () => pick("performer", (b, label) => openPicker(b, performerOptions(), {
      current: cur.form.performer, label, free: t("Office_OtherPerformer"), onPick: (x) => { Object.assign(cur.form, { performer: x.value, performerName: x.label }); resync(); }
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
  // The form of a failed save comes back in place; while another row is open, or a dialog, it waits in a line that names its order.
  function reopen(s, why) {
    if (cur || ctx.held()) keep(s, why); else begin(s);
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
    if (mine !== turn || ctx.held()) return;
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
  // Closes the form at once; a refused or failed save opens it again with the same input.
  let saving = 0;
  async function commit() {
    if (!cur) return;
    saving++;
    try { await save(close()); } finally { saving--; }
  }
  async function save(s, given) {
    const changed = changedKeys(KEYS, s.base, s.form);
    if (!changed.length) return;
    const bad = Object.entries(problems(s.published, s.base, s.form))[0];
    if (bad) {
      showToast(bad[1]);
      // After the click that ended the edit has done its own work on the table.
      setTimeout(() => reopen(Object.assign(s, { col: columnOf(bad[0]) }), bad[1]), 0);
      return;
    }
    let reason = given || { reason_code: null, reason_text: null };
    if (s.published && !ctx.isManager() && !reason.reason_code) {
      reason = await requestConfirm({ message: t("Office_SaveConfirm", s.code), reasonGroup: changed.indexOf("printer") >= 0 ? "change_printer" : "edit", requireReason: true });
      if (document.activeElement === document.body) ctx.focusTable(); // what had the focus was drawn anew under the question
      if (!reason) {
        reopen(s);
        return;
      }
    }
    await send(s, changed, reason);
  }
  // Takes d as the new base; the fields in mine keep the input.
  function rebase(s, d, mine) {
    const theirs = valuesOf(d);
    Object.assign(s, { revision: d.order.revision, base: theirs, published: Boolean(d.order.published_at), form: keepInput(theirs, s.form, mine) });
  }
  async function send(s, changed, reason) {
    let left = changed;
    const res = await sendRequests(saveRequests(s.id, s.published, s.base, s.form, changed), s.revision, reason, (d, keys) => {
      left = left.filter((k) => keys.indexOf(k) < 0);
      rebase(s, d, left);
    });
    if (left.length < changed.length) ctx.onSaved(s.id);
    if (res) await failed(s, left, reason, res, left.length < changed.length);
    else showToast(t("Office_RowSaved", s.code));
  }
  async function failed(s, changed, reason, res, partly) {
    if (res.status === 409 && res.data.error_code === "revision_conflict") { await conflict(s, changed, reason); return; }
    const why = partly && !res.ok ? t("Office_EditPartial", s.code, errorText(res)) : errorText(res);
    showToast(why);
    if (res.status === 403 || res.status === 404 || isStale(res)) ctx.onStale(s.id);
    else reopen(s, why);
  }

  // ---------- Conflict ----------
  async function conflict(s, changed, reason) {
    const res = await call("GET", API.order(s.id));
    if (!res.ok || res.data.order.status !== "pending") {
      const why = res.ok ? t("Err_order_immutable_in_status") : errorText(res);
      showToast(why);
      if (res.ok || res.status === 403 || res.status === 404) ctx.onStale(s.id);
      else reopen(s, why); // no answer: the input stays
      return;
    }
    const choice = await askConflict(s, changed, valuesOf(res.data));
    rebase(s, res.data, changed);
    // The newer version may be published by now: the input is checked again, and a reason asked for if none was given,
    // or if it was given for a printer that is no longer changed.
    const still = changedKeys(KEYS, s.base, s.form);
    if (choice === "mine" && still.length) { await save(s, changed.indexOf("printer") >= 0 && still.indexOf("printer") < 0 ? null : reason); return; }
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
      changed.forEach((f) => line(false, [t(FIELDS[f][0]), FIELDS[f][1](s.form), FIELDS[f][1](theirs)]));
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
    // Input that would be lost with the page: typed in the open row, on its way to the server, or waiting in a line above the table.
    unsaved: () => saving > 0 || Boolean(cur && !same(cur.form, cur.base)) || Boolean(document.querySelector('[data-notice^="unsaved-"]')),
    canEdit: (row) => store.user.role !== "operator" && (row.status === "draft" || row.status === "sync" || row.status === "ready")
  };
}
