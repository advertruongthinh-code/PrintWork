// Column funnel of the mockup (openFilterChipEditor): include / exclude / empty / not empty, then a value list, number, date or text form.
// It only builds filter tokens; parsing, matching and chips stay in gh-filter-engine.js and filter-bar.js.
import { t, el, ico, clear, store, fmtDate, addDays, STATUS_META } from "../core/store.js";
import { closePopover } from "../core/confirm-modal.js";
import { openMenu } from "../core/popover-menu.js";
import { openCalendar } from "../core/pw-calendar-widget.js";
import { compile, serialize } from "../gh-filter-engine.js";
import { norm } from "./orders-menus.js";

const ISO = /^\d{4}-\d{2}-\d{2}$/;
const MODES = [["", "circle-check-big", "=", () => t("Office_Include")], ["neg", "circle-minus", "-", () => t("Office_Exclude")],
  ["no", "ban", "no:", () => t("Office_NoData")], ["has", "type", "has:", () => t("Office_HasData")]];
const DATE_OPS = [["=", "calendar", () => t("Office_Op_exact")], [">", "chevron-right", () => t("Office_Op_after")], ["<", "chevron-left", () => t("Office_Op_before")], ["..", "move-horizontal", () => t("Office_InRange")]];
const TEXT_OPS = [["contains", "text", () => t("FilterOp_Contains")], ["starts", "chevron-right", () => t("Office_Op_starts")], ["ends", "chevron-left", () => t("Office_Op_ends")], ["exact", "check", () => t("Office_Op_exact")]];
const DATE_CONSTS = [["=", "@today", "calendar", () => t("FilterOp_Today")], ["=", "@week", "calendar", () => t("Office_Scope_Week")], ["<", "@today", "chevron-left", () => t("Office_Overdue")],
  [">=", "@today-7", "chevron-right", () => t("FilterOp_Last7Days")], ["..", "@today..@today+7", "move-horizontal", () => t("Office_Next7Days")]];
const ERR = { invalid_number: () => t("Office_FilterErr_invalid_number"), invalid_range: () => t("Office_FilterErr_invalid_range") };

// o: {field, label, token (existing or null), values [{value, label, count}], compileOpts, onApply(token), onRemove(), returnTo}
export function openFilterEditor(anchor, o) {
  const { field } = o;
  const was = o.token && o.token.values && o.token.values[0];
  let mod = o.token ? o.token.mod : "";
  let me = Boolean(was) && o.token.values.some((v) => v.mode === "me");
  const picked = new Set();
  if (was && field.valueType === "enum") {
    // The engine decides which listed values the current condition covers, whatever syntax it was typed in.
    const now = compile(serialize([Object.assign({}, o.token, { mod: "" })]), o.compileOpts);
    const rowOf = (v) => (field.colKey === "version" ? { version_sort: Number(v.slice(1)) } : { [field.colKey]: field.colKey === "finishes" ? [v] : v });
    if (now.ok) o.values.forEach((v) => { if (now.matches(rowOf(v.value))) picked.add(v.value); });
  }
  let op = was ? was.op || was.mode : field.valueType === "number" ? ">" : field.valueType === "date" ? "=" : "contains";
  let raw = was ? String(was.value) : "";
  if (op === "glob") op = "contains";
  const body = el("div", "cf-wrap pw-ce-wrap");

  const pressed = (cls, on, act) => {
    const b = el("button", cls + (on ? " active" : ""));
    b.type = "button";
    b.setAttribute("aria-pressed", String(on));
    b.addEventListener("click", (e) => { e.stopPropagation(); act(); });
    return b;
  };
  const pills = (list) => {
    const line = el("div", "pw-ce-ops");
    list.forEach(([id, icon, label]) => {
      const b = pressed("ce-op-pill", op === id, () => { op = id; draw("op:" + id); });
      b.dataset.ce = "op:" + id;
      if (icon) b.appendChild(ico(icon, 12));
      b.appendChild(el("span", null, label()));
      line.appendChild(b);
    });
    return line;
  };
  const modeRow = (id, icon, label, symbol, on, act) => {
    const b = pressed("ce-mode-row", on, () => { act(); draw(id); });
    b.dataset.ce = id;
    const left = el("span", "ce-mode-left");
    left.appendChild(ico(icon, 13));
    left.appendChild(el("span", null, label));
    b.appendChild(left);
    b.appendChild(el("span", "ce-mode-var", symbol));
    return b;
  };
  const textBox = (value, placeholder, onInput) => {
    const i = el("input", "cf-input" + (field.valueType === "number" ? " num" : ""));
    i.type = "text";
    i.value = value;
    i.placeholder = placeholder;
    i.setAttribute("aria-label", placeholder);
    i.addEventListener("input", () => onInput(i.value.trim()));
    i.addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); apply(); } });
    return i;
  };

  function enumForm() {
    if (field.meRoles && field.meRoles.indexOf(store.user.role) >= 0) {
      body.appendChild(modeRow("me", "user-check", t("Office_Me", store.user.display_name || store.user.username), "@me", me, () => { me = !me; }));
    }
    const list = el("div", "cf-list");
    list.setAttribute("role", "group");
    list.setAttribute("aria-label", o.label);
    o.values.forEach((v) => {
      const row = el("label", "cf-val-row");
      const box = el("input");
      box.type = "checkbox";
      box.dataset.ceChk = v.value;
      box.checked = picked.has(v.value);
      box.addEventListener("change", () => { if (box.checked) picked.add(v.value); else picked.delete(v.value); });
      row.appendChild(box);
      if (field.colKey === "status") {
        const dot = el("span", "gh-ac-dot");
        dot.style.setProperty("background", "var(" + STATUS_META[v.value].ink + ")");
        row.appendChild(dot);
      }
      row.appendChild(el("span", "pw-ellipsis pw-grow", v.label));
      row.appendChild(el("span", "num pw-muted", "(" + v.count + ")"));
      list.appendChild(row);
    });
    if (!o.values.length) list.appendChild(el("div", "pw-ac-hint", t("Office_NoValues")));
    body.appendChild(textBox("", t("Filter_SearchValues"), (q) => {
      Array.from(list.children).forEach((n) => n.classList.toggle("hidden", Boolean(q) && !norm(n.textContent).includes(norm(q))));
    }));
    body.appendChild(list);
  }
  function numberForm() {
    body.appendChild(pills([">", ">=", "<", "<=", "="].map((x) => [x, null, () => x]).concat([["..", "move-horizontal", () => t("Office_InRange")]])));
    const pair = raw.split("..").concat("").slice(0, 2);
    if (op !== "..") {
      raw = pair[0];
      body.appendChild(textBox(raw, t("Office_ValuePlaceholder"), (v) => { raw = v; }));
      return;
    }
    raw = pair.join("..");
    const line = el("div", "pw-ce-range");
    line.appendChild(textBox(pair[0], t("Office_From"), (v) => { pair[0] = v; raw = pair.join(".."); }));
    line.appendChild(el("span", "pw-muted", ".."));
    line.appendChild(textBox(pair[1], t("Office_To"), (v) => { pair[1] = v; raw = pair.join(".."); }));
    body.appendChild(line);
  }
  function dateForm() {
    body.appendChild(pills(DATE_OPS));
    const range = op === "..";
    const parts = raw.split("..");
    const pair = [ISO.test(parts[0]) ? parts[0] : store.todayIso, ISO.test(parts[1] || "") ? parts[1] : addDays(store.todayIso, 7)];
    if (!raw || range !== parts.length > 1) raw = range ? pair.join("..") : pair[0];
    const list = el("div", "ce-mode-list");
    DATE_CONSTS.forEach(([cop, value, icon, label]) => {
      const symbol = (cop === "=" || cop === ".." ? "" : cop) + value;
      list.appendChild(modeRow(symbol, icon, label(), symbol, raw === value && (op === cop || value === "@week"), () => { op = cop; raw = value; }));
    });
    body.appendChild(list);
    const line = el("div", range ? "pw-ce-dates" : null);
    (range ? [0, 1] : [0]).forEach((i) => {
      const b = el("button", "pw-date-btn num", fmtDate(pair[i]));
      b.type = "button";
      b.dataset.ce = "date" + i;
      b.setAttribute("aria-label", t(i ? "Office_To" : "Office_From") + " " + fmtDate(pair[i]));
      b.addEventListener("click", (e) => {
        e.stopPropagation();
        openCalendar(b, pair[i], (iso) => {
          pair[i] = iso;
          raw = range ? pair.join("..") : iso;
          draw("date" + i);
        }, { todayIso: store.todayIso, focus: true });
      });
      line.appendChild(b);
    });
    body.appendChild(line);
  }

  function build() {
    const token = (values) => ({ kind: "field", mod, fieldToken: field.token, colKey: field.colKey, valueType: field.valueType, values });
    if (mod === "no" || mod === "has") return token([]);
    if (field.valueType === "enum") {
      const values = o.values.filter((v) => picked.has(v.value)).map((v) => ({ mode: "exact", value: v.value }));
      return token(me ? [{ mode: "me", value: "@me" }].concat(values) : values);
    }
    if (!raw || raw === "..") return token([]);
    if (field.valueType === "text") return token([raw.indexOf("*") >= 0 && op === "contains" ? { mode: "glob", parts: raw.split("*") } : { mode: op, value: raw }]);
    if (op === ".." && field.valueType === "number") {
      const [a, b] = raw.split("..");
      if (!a || !b) return token([a ? { op: ">=", value: a } : { op: "<=", value: b }]); // an open end is a plain comparison
    }
    return token([{ op, value: raw }]);
  }
  function apply() {
    const next = build();
    // The form stays open to go on from here (mockup); the focus stays on its button.
    if (mod !== "no" && mod !== "has" && !next.values.length) {
      if (o.token) o.onRemove();
      o.token = null;
      draw("apply");
      return;
    }
    // Through the engine's own parser, so an impossible value is reported and never applied.
    const res = compile(serialize([next]), o.compileOpts);
    if (!res.ok) {
      err.textContent = (ERR[res.code] || (() => t("Office_FilterErr_invalid_value")))();
      err.classList.remove("hidden");
      return;
    }
    o.onApply(res.tokens[0]);
    o.token = res.tokens[0];
    draw("apply");
  }

  const err = el("div", "confirm-reason-err hidden");
  err.setAttribute("role", "alert");
  // focusId: the control that caused the redraw keeps the focus.
  function draw(focusId) {
    clear(body);
    err.classList.add("hidden");
    const head = el("div", "pop-title pw-ce-head");
    const title = el("span", "ce-head-title");
    title.appendChild(ico("f-" + field.colKey, 14));
    title.appendChild(el("span", null, t("Office_FilterTitle", o.label)));
    head.appendChild(title);
    head.appendChild(el("span", "ce-mode-var", field.token));
    body.appendChild(head);
    const modes = el("div", "ce-mode-list");
    MODES.forEach(([id, icon, symbol, label]) => modes.appendChild(modeRow("mod:" + id, icon, label(), symbol, mod === id, () => { mod = id; })));
    body.appendChild(modes);
    if (mod === "no" || mod === "has") body.appendChild(el("div", "pw-ce-note", t(mod === "no" ? "Office_FindNo" : "Office_FindHas", o.label)));
    else if (field.valueType === "enum") enumForm();
    else if (field.valueType === "number") numberForm();
    else if (field.valueType === "date") dateForm();
    else {
      body.appendChild(pills(TEXT_OPS));
      body.appendChild(textBox(raw, t("Office_TextPlaceholder"), (v) => { raw = v; }));
    }
    body.appendChild(err);
    const foot = el("div", "pw-ce-foot");
    const mk = (cls, icon, label, act) => {
      const b = el("button", "btn pw-btn-26 " + cls);
      b.type = "button";
      if (act === apply) b.dataset.ce = "apply";
      b.appendChild(ico(icon, 12, 2));
      b.appendChild(el("span", null, label));
      b.addEventListener("click", (e) => { e.stopPropagation(); act(); });
      return b;
    };
    foot.appendChild(o.token ? mk("btn-danger-ghost", "trash", t("Office_Remove"), () => { closePopover(); o.onRemove(); }) : el("span"));
    const right = el("span", "pw-ce-right");
    right.appendChild(mk("", "x", t("Btn_Close"), closePopover));
    right.appendChild(mk("btn-primary", "check", t("Filter_Apply"), apply));
    foot.appendChild(right);
    body.appendChild(foot);
    const back = focusId && Array.from(body.querySelectorAll("[data-ce]")).find((n) => n.dataset.ce === focusId);
    if (back) back.focus();
  }
  draw();
  openMenu(anchor, body, { role: "dialog", label: t("Office_FilterTitle", o.label), returnTo: o.returnTo, focus: ".cf-input" });
}
