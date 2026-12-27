// Export dialog of Orders and Reports (#223): templates on the left, columns in the middle, the orders of the file on the right.
// The table behind stays the one source of the rows: a template sets its filter, period and sort, and the file holds table.view.
import { API, $, t, el, ico, call, errorText } from "../core/store.js";
import { closePopover, popItem, requestConfirm, showToast } from "../core/confirm-modal.js";
import { openMenu, glyph } from "../core/popover-menu.js";
import { animateFlip } from "../core/flip.js";
import { serialize } from "../gh-filter-engine.js";
import { TEMPLATES, REQUIRED_COLUMNS, REPORT_COLUMNS } from "./export-templates.js";

const MAX_OWN = 50; // of the server, over both screens
const PREVIEW_ROWS = 14;
const LONG_NAME = 26; // characters that fit the list
const NO_FILTER_TEXT = { text: "", notApplied: false };

let d = null; // the open dialog
let ui = null; // its fixed nodes, built on first use
let pick = null; // {view, ids}: rows to select once their load is there; it outlives a dialog closed before that

export const exportOpen = () => Boolean(d);
// The person chose other rows or another period after the dialog closed: those count.
export function dropPick(view) {
  if (!d && pick && pick.view === view) pick = null;
}

// attrs: null, undefined and false leave the attribute out.
function mk(tag, className, attrs, ...kids) {
  const n = el(tag, className);
  Object.entries(attrs || {}).forEach(([k, v]) => { if (v !== null && v !== undefined && v !== false) n.setAttribute(k, v === true ? "" : v); });
  n.append(...kids.filter((k) => k !== null && k !== undefined));
  return n;
}
const button = (className, attrs, ...kids) => mk("button", className, Object.assign({ type: "button" }, attrs), ...kids);
// Replaces the content only when it changes, so a repaint takes neither the focus nor a half-typed Vietnamese word.
function put(host, key, build) {
  const k = JSON.stringify(key);
  if (host.pwKey === k) return;
  host.pwKey = k;
  host.replaceChildren(...build());
}
// A toast is outside the dialog, where a screen reader does not look while it is open.
function tell(message) {
  showToast(message);
  if (d) ui.live.textContent = message;
}
const quoted = (name) => "\u2068" + name + "\u2069"; // a name that turns the reading direction does so only between these two marks

// ---------- What is chosen ----------
const isSnap = () => d.src === "snap";
const isFixed = () => isSnap() && d.supported === false; // an older server ignores the columns of a closed month
const offered = () => (isSnap() ? REPORT_COLUMNS.snap : d.view.columns());
const required = () => (isFixed() ? offered() : REQUIRED_COLUMNS[d.view.screen]);
const ticked = () => d.cols.filter((c) => c.on).map((c) => c.key);
const ownOf = (id) => (d.own || []).find((x) => x.id === id);
const readyOf = (id) => TEMPLATES[d.view.screen].find((x) => x.id === id);
const chosen = () => readyOf(d.tpl) || ownOf(d.tpl) || null; // null: the entry "as the table"
const nameOf = (tpl) => (typeof tpl.name === "function" ? tpl.name() : tpl.name);
const isChanged = () => Boolean(chosen()) && !d.block && (d.gone.length > 0 || ticked().join() !== d.loaded);
const pickedRows = () => { const ids = new Set(d.view.table.selected); return d.view.table.view.filter((r) => ids.has(r.id)); };
const defaultRows = () => (d.tpl === "table" && pickedRows().length > 1 ? "picked" : "filtered"); // one row is only the one whose details are open
const snapSort = () => ((chosen() || {}).sort || []).filter((s) => REPORT_COLUMNS.snap.includes(s.key));

const tableState = () => {
  const { table, filter, period } = d.view;
  const { tokens, text, notApplied } = filter.state;
  // A refused chip edit is dropped with its field; only a refused text comes back with its error.
  return { sorts: table.sorts, group: table.groupBy, filter: { tokens, text, notApplied: notApplied && Boolean(text.trim()) }, period, picked: pick && pick.view === d.view ? pick.ids : Array.from(table.selected) };
};
function setTable(state) {
  const { table, filter } = d.view;
  d.quiet = true;
  table.setSorts(state.sorts); // first: it ends a row being edited, which would hold the new rows back
  table.setGroup(state.group);
  filter.restore(state.filter);
  d.view.setPeriod(state.period);
  d.now = state;
  pick = { view: d.view, ids: state.picked };
  d.quiet = false;
}
function settle(view) {
  const status = view.status();
  if (!pick || pick.view !== view || status.loading || status.failed) return;
  const shown = new Set(view.table.view.map((r) => r.id));
  const ids = pick.ids.filter((id) => shown.has(id));
  pick = null;
  if (!d || d.view !== view) {
    if (ids.length) view.select(ids);
    return;
  }
  d.quiet = true;
  view.select(ids);
  d.quiet = false;
  d.rows = defaultRows();
}

function apply(id) {
  const { view } = d;
  d.tpl = id;
  const tpl = chosen();
  const read = tpl && !isSnap() ? view.filter.compile(tpl.filter) : null;
  // A template that cannot be applied leaves the table alone and locks the export: never everything for want of a filter.
  d.block = !read ? "" : tpl.scope && !view.knows(tpl.scope) ? t("Export_BlockScope") : read.ok ? "" : t("Export_BlockFilter");
  if (!d.block) {
    const state = !read ? d.before : {
      sorts: tpl.sort.filter((s) => view.known.includes(s.key)), group: null, filter: { tokens: read.tokens, ...NO_FILTER_TEXT },
      period: view.period && { scope: tpl.scope || d.before.period.scope, custom: d.before.period.custom }, picked: []
    };
    if (state !== d.now || view.status().failed) setTable(state); else d.rows = defaultRows();
  }
  const all = offered();
  const want = tpl ? tpl.columns : isSnap() ? all : view.shown();
  const known = view.known.concat(isSnap() ? all : []);
  d.gone = tpl ? want.filter((k) => !known.includes(k)) : [];
  d.lacking = tpl ? want.filter((k) => known.includes(k) && !all.includes(k)) : [];
  const has = want.filter((k) => all.includes(k));
  const miss = required().filter((k) => !has.includes(k));
  const on = readyOf(id) ? miss.concat(has) : has.concat(miss);
  d.cols = on.concat(all.filter((k) => !on.includes(k))).map((key) => ({ key, on: on.includes(key) }));
  d.loaded = on.join();
  d.focusCol = on[0];
  d.form = null;
  d.err = "";
  ui.cols.scrollTop = 0;
  ui.prev.scrollLeft = 0;
  paint();
}

// ---------- Drawing ----------
const segment = (name, label, items, cur) => mk("div", "seg-group", { role: "radiogroup", "aria-label": label }, ...items.map(([v, text]) => button("seg-btn num" + (v === cur ? " active" : ""),
  { role: "radio", "aria-checked": String(v === cur), tabindex: v === cur ? 0 : -1, "data-xl-seg": name, "data-val": v, "data-fid": "seg:" + name + ":" + v }, text)));

function templateRow(id, name, own) {
  const cur = d.tpl === id;
  return mk("div", "xl-tpl", null,
    button("pop-item" + (cur ? " active" : ""), { "aria-pressed": String(cur), tabindex: cur ? 0 : -1, "data-xl-tpl": id, "data-fid": "tpl:" + id, disabled: isFixed() && id !== "table", "data-tip": name.length > LONG_NAME && name },
      el("span", null, name), cur && isChanged() ? el("span", "pop-tag", t("Export_Changed")) : null),
    own ? button("btn-icon", { tabindex: cur ? 0 : -1, "data-xl-more": id, "data-fid": "more:" + id, "data-pop-trigger": "1", "aria-haspopup": "true", "aria-label": t("Export_More", name) }, ico("ellipsis", 15)) : null);
}
function paintTemplates() {
  const own = d.own && d.own.map((x) => [x.id, x.name]);
  put(ui.tpls, [d.tpl, isChanged(), isFixed(), isSnap(), d.supported, d.listFailed, own], () => {
    const head = (key) => el("h3", "xl-h xl-group", t(key));
    const list = [head("Export_Templates"), templateRow("table", t(isSnap() ? "Export_TplAll" : "Export_TplTable")), head("Export_Ready")]
      .concat(TEMPLATES[d.view.screen].map((x) => templateRow(x.id, nameOf(x))));
    if (d.supported === false) return list;
    list.push(head("Export_Mine"));
    if (d.listFailed) list.push(mk("p", "xl-empty", null, t("Export_MineFailed"), el("br"), button("btn", { "data-fid": "reload" }, t("Update_Retry"))));
    else if (!own) list.push(mk("p", "xl-empty", { id: "xlMineLoading" }, t("Office_Loading")));
    else if (!own.length) list.push(el("p", "xl-empty", t("Export_MineEmpty")));
    else own.forEach(([id, name]) => list.push(templateRow(id, name, true)));
    return list;
  });
}

function saveNote(n) {
  const what = t(isSnap() ? "Export_NoteSnap" : d.view.period ? "Export_NoteOrders" : "Export_NoteReports", n);
  return what + (d.rows === "picked" && !isSnap() ? t("Export_NotePicked") : "") + ". " + t("Export_NoteMine");
}
function paintSave(status) {
  const f = d.form;
  const ownDates = !isSnap() && Boolean(d.view.period) && d.view.period.scope === "custom";
  const canUpdate = Boolean(ownOf(d.tpl)) && isChanged();
  const off = !d.own || Boolean(d.block) || ownDates || (!isSnap() && Boolean(d.view.filter.notApplied || status.failed));
  const note = f && f.mode === "new" ? saveNote(ticked().length) : "";
  ui.save.classList.toggle("hidden", d.supported === false);
  put(ui.save, [f && [f.mode, f.id, f.twin], d.err, d.busy, note, canUpdate, off, ownDates], () => {
    if (f) {
      f.input.setAttribute("aria-invalid", String(Boolean(d.err)));
      return [
        mk("label", null, { for: "xlName" }, t(f.mode === "new" ? "Export_NameNew" : "Export_NameRename")), f.input,
        d.err || note ? mk("p", d.err ? "xl-err" : null, { id: "xlSaveNote", role: d.err && "alert" }, d.err || note) : null,
        f.twin ? button("btn", { id: "xlReplaceBtn", "data-fid": "replace" }, t("Export_Replace")) : null,
        mk("div", "xl-save-btns", null, button("btn", { "data-fid": "formcancel" }, t("Export_FormCancel")),
          button("btn btn-primary", { "data-fid": "formok", disabled: d.busy }, t(d.busy ? "Export_Saving" : f.mode === "new" ? "Export_FormSave" : "Export_Rename")))
      ].filter(Boolean);
    }
    return [
      d.err ? mk("p", "xl-err", { role: "alert" }, d.err) : null,
      canUpdate ? button("btn", { id: "xlUpdateBtn", "data-fid": "update", disabled: d.busy }, t(d.busy ? "Export_Saving" : "Export_Update")) : null,
      button("btn", { id: "xlSaveBtn", "data-fid": "save", disabled: off, "aria-describedby": ownDates && "xlSaveWhy" }, t("Export_Save")),
      ownDates ? mk("p", null, { id: "xlSaveWhy" }, t("Export_SaveWhyCustom")) : null
    ].filter(Boolean);
  });
}

const lock = () => ico("lock", 11.5);
function columnRow(c, at, last) {
  const label = d.view.label(c.key);
  const must = required().includes(c.key);
  const step = (dir, icon, key) => button("btn-icon", { tabindex: -1, "data-xl-move": dir, disabled: at === (dir < 0 ? 0 : last), "aria-label": t(key, label) }, glyph(icon, 13));
  return mk("div", "col-pick-row xl-col" + (must ? " is-locked" : "") + (c.on ? "" : " is-off") + (c.key === d.drag ? " dnd-placeholder" : ""), { "data-xl-col": c.key, "data-flip-key": c.key },
    mk("span", "col-pick-grip", { "aria-hidden": "true" }, glyph("grip", 13, 3.8)),
    button("col-pick-toggle", { role: "checkbox", "aria-checked": String(c.on), "aria-disabled": must && "true", "aria-label": must ? t("Export_MustName", label) : label, "aria-keyshortcuts": "Alt+ArrowUp Alt+ArrowDown",
      tabindex: c.key === d.focusCol ? 0 : -1, "data-xl-tick": c.key, "data-fid": "col:" + c.key },
    mk("span", "xl-box", null, c.on ? ico("check", 13, 2) : null), el("span", null, label), must && !isFixed() ? mk("span", "xl-lock", null, lock(), " " + t("Export_Must")) : null),
    c.on && !isFixed() ? mk("span", "xl-move", null, step(-1, "chevron-up", "Export_ColUp"), step(1, "chevron-down", "Export_ColDown")) : null);
}
function paintColumns() {
  const on = ticked();
  put(ui.colsHead, [on.length, d.cols.length, isFixed()], () => {
    const [before, after] = t("Export_ColsHint").split("{0}");
    return [mk("div", null, null, el("h3", "xl-h", t("Export_Cols")), el("span", "xl-h num", on.length + "/" + d.cols.length)),
      isFixed() ? el("p", null, t("Export_ColsFixed")) : mk("p", null, null, before, lock(), after)];
  });
  put(ui.cols, [d.cols.map((c) => [c, d.view.label(c.key)]), d.focusCol, d.drag, isFixed(), required()], () => d.cols.map((c) => columnRow(c, on.indexOf(c.key), on.length - 1)));
}

const sentence = (parts) => parts.filter(Boolean).join(". ") + ".";
const sortWords = (sorts) => (sorts.length ? t("Export_SortBy", sorts.map((s) => (s.dir === "desc" ? t("Export_SortDesc", d.view.label(s.key)) : d.view.label(s.key))).join(", ")) : "");
const RIGHT = new Set(["area", "qty"]);

// What the file will hold, and why it cannot be made now.
function content(status) {
  if (isSnap()) return { rows: [], n: Number(d.snap.total_orders), area: Number(d.snap.total_area_mm2) || 0, why: "" };
  const { failed } = status;
  const off = d.block || failed || status.loading;
  const rows = off ? [] : d.rows === "picked" ? pickedRows() : d.view.table.view;
  return {
    rows, n: rows.length, area: rows.reduce((sum, r) => sum + (r.area_sort || 0), 0), off, bad: d.block || failed,
    why: d.block ? t("Export_WhyBlocked") : failed ? t("Export_WhyFailed") : status.loading ? t("Export_WhyLoading") : status.locked || (rows.length ? "" : t("Export_WhyNone"))
  };
}
function paintRows(status, c) {
  const { view } = d;
  const p = (className, text) => el("p", className, text);
  const lines = [];
  const warnings = [];
  if (isSnap()) lines.push(p("xl-note", t("Export_SnapAll") + (snapSort().length ? " " + sortWords(snapSort()) + "." : "")), p(null, t("Export_SnapLive")));
  else if (c.bad) warnings.push(p("xl-warn", c.bad));
  else lines.push(p(null, sentence([view.when(), view.filter.words(), sortWords(view.table.sorts)])));
  const word = !isSnap() && !c.off && view.filter.state.tokens.filter((x) => x.kind === "plain").map((x) => x.value).join(" ");
  if (word) lines.push(p("xl-note", t("Export_FreeText", word)));
  if (d.gone.length) warnings.push(p("xl-warn", t("Export_LostGone", d.gone.map(view.label).join(", "))));
  if (d.lacking.length) warnings.push(p("xl-warn", t("Export_LostHere", d.lacking.map(view.label).join(", "))));
  const picked = isSnap() || c.off ? 0 : pickedRows().length;
  const headline = mk("div", "xl-count", null,
    mk("div", "num", null, el("strong", null, d.block ? t("Export_NotApplied") : c.bad ? t("Rep_NotLoaded") : c.off ? t("Office_Loading") : t("Export_Count", c.n)), c.off ? null : el("span", null, view.area(c.area))),
    picked || (d.rows === "picked" && !c.off && !isSnap()) ? segment("rows", t("Export_RowsKind"), [["filtered", t("Export_RowsFiltered", view.table.view.length)], ["picked", t("Export_RowsPicked", picked)]], d.rows) : null);
  ui.info.setAttribute("aria-busy", String(!isSnap() && status.loading));
  put(ui.info, [headline, ...lines, ...warnings].map((n) => n.outerHTML), () => { // the key is only compared, never parsed
    ui.said.replaceChildren(...lines);
    return lines.length ? [headline, ui.said, ...warnings] : [headline, ...warnings];
  });
  ui.said.tabIndex = ui.said.scrollHeight > ui.said.clientHeight ? 0 : -1; // a stop for the keyboard only when there is something to scroll

  const on = ticked();
  const none = !isSnap() && !c.off && !c.n;
  ui.prevHead.textContent = isSnap() || none || c.off ? t("Export_PrevCols") : c.n > PREVIEW_ROWS ? t("Export_PrevFirst", PREVIEW_ROWS) : t("Export_Prev");
  const cell = (tag, key, text, attrs) => mk(tag, RIGHT.has(key) ? "align-right num" : null, attrs, text);
  const tpl = chosen();
  const msg = isSnap() ? t("Export_SnapNoPreview", c.n) : d.block ? t("Export_BlockTip") : c.bad || (c.off ? t("Export_LoadingRows") : none ? (tpl ? t("Export_NoneTemplate", quoted(nameOf(tpl))) : t("Export_NoneTable")) : "");
  ui.prev.replaceChildren(mk("table", "xl-prev", null,
    mk("thead", null, null, mk("tr", null, null, ...on.map((k) => cell("th", k, view.label(k), { scope: "col", "data-k": k })))),
    mk("tbody", null, null, ...c.rows.slice(0, PREVIEW_ROWS).map((r) => mk("tr", null, null, ...on.map((k) => cell("td", k, view.text(r, k)))))))
  , ...(msg ? [el("div", "xl-prev-msg", msg)] : []));
}

function paint() {
  if (!d || d.quiet) return;
  settle(d.view);
  const active = document.activeElement;
  const fid = ui.card.contains(active) && active !== ui.card ? active.dataset.fid : d.lostFocus;
  const { view } = d;
  const status = view.status();
  const c = content(status);
  ui.title.textContent = view.title();
  put(ui.src, [d.src, d.snap && d.snap.revision_no], () => (d.snap ? [segment("src", t("Export_Source"), [["live", t("Export_SourceLive")], ["snap", t("Export_SourceSnap", t("Rep_RevFormat", d.snap.revision_no))]], d.src)] : []));
  paintTemplates();
  paintSave(status);
  paintColumns();
  paintRows(status, c);
  const csv = Boolean(view.csv) && !isSnap();
  put(ui.foot, [c.why, csv, d.format, d.sending], () => [
    mk("p", "xl-why", { id: "xlWhy" }, c.why), csv ? segment("fmt", t("Export_Format"), [["xlsx", "Excel"], ["csv", "CSV"]], d.format) : null,
    button("btn pw-btn-w92", { "data-fid": "cancel" }, t("Export_CloseEsc")),
    button("btn btn-primary pw-btn-w124", { id: "xlGoBtn", "data-fid": "go", disabled: Boolean(c.why) || d.sending, "aria-describedby": c.why && "xlWhy" }, t(csv && d.format === "csv" ? "Export_GoCsv" : "Btn_ExportExcelShort"))
  ].filter(Boolean));
  const news = [c.bad || (c.off ? "" : t("Export_Count", c.n) + "."), c.why].filter(Boolean).join(" ");
  if (news !== d.news) ui.live.textContent = d.news = news;
  // Only a control that was redrawn or locked under the focus gives it back; a menu or question over the dialog keeps its own.
  if (fid && (document.activeElement === document.body || document.activeElement === ui.card)) focusOn(fid);
}
function focusOn(fid) {
  const n = Array.from(ui.card.querySelectorAll("[data-fid]")).find((x) => x.dataset.fid === fid);
  const ready = n && !n.disabled;
  d.lostFocus = ready ? null : fid; // a locked button takes it again when it opens
  (ready ? n : ui.card).focus({ preventScroll: !fid.startsWith("col:") });
}

// Gives the keyboard back to the dialog; false when none is open.
export function focusExport() {
  if (d) focusOn("tpl:" + d.tpl);
  return Boolean(d);
}

// ---------- Own templates ----------
const hasList = (res) => res.ok && Array.isArray(res.data.templates);
function take(data) {
  d.supported = data.supported !== false;
  d.all = data.templates;
  d.own = d.all.filter((x) => x.screen === d.view.screen);
  d.listFailed = false;
}
async function loadOwn() {
  const mine = d;
  Object.assign(d, { own: null, listFailed: false });
  paint();
  const res = await call("GET", API.exportTemplates);
  if (d !== mine) return res;
  if (hasList(res)) take(res.data); else d.listFailed = true;
  if (isFixed()) apply("table"); else paint();
  return res;
}
// body absent: delete. True when the server has it.
async function send(id, body) {
  const mine = d;
  if (d.busy) return false;
  Object.assign(d, { busy: true, err: "" });
  paint();
  const res = await call(body ? "PUT" : "DELETE", API.exportTemplate(id), body);
  if (d !== mine) return false;
  d.busy = false;
  if (hasList(res) && res.data.supported !== false) { take(res.data); return true; }
  const why = res.ok && res.data.supported === false ? t("Export_SaveUnsupported") : body && [0, 502, 503, 504].includes(res.status) ? t("Export_SaveLost") : errorText(res);
  if (body) d.err = why;
  paint();
  if (!body) tell(why);
  if (d.form) d.form.input.focus();
  return false;
}
// old: the template this replaces with its own changes; columns this data lacks stay in it.
function draft(old) {
  const { view } = d;
  // Side by side already means AND; the word would push a long filter over the 2,000 characters of the server.
  const tokens = view.filter.state.tokens.filter((x) => x.kind !== "op" || x.op !== "AND");
  const from = isSnap() ? chosen() || { filter: "", scope: null, sort: [] } : { filter: serialize(tokens), scope: view.period ? view.period.scope : null, sort: view.table.sorts };
  return { screen: view.screen, filter: from.filter, scope: from.scope, sort: from.sort, columns: ticked().concat(old ? d.lacking : []) };
}
const withoutId = ({ id, ...rest }) => rest;
function adopt(id, message) {
  Object.assign(d, { form: null, tpl: id, loaded: ticked().join(), gone: [] });
  paint();
  focusOn("tpl:" + id);
  tell(message);
}
async function update() {
  const old = ownOf(d.tpl);
  if (await send(old.id, { ...withoutId(old), ...draft(old) })) adopt(old.id, t("Export_Updated"));
}
function openForm(mode, id) {
  const input = mk("input", "confirm-reason-input", { id: "xlName", "data-fid": "name", type: "text", maxlength: 60, autocomplete: "off", "aria-describedby": "xlSaveNote" });
  input.value = mode === "rename" ? ownOf(id).name : "";
  // The id is made here and kept until the list has it, so a save whose answer was lost makes no second template when it is sent again.
  if (!d.newId || d.all.some((x) => x.id === d.newId)) d.newId = crypto.randomUUID();
  Object.assign(d, { err: "", form: { mode, id: id || d.newId, input, twin: false } });
  paint();
  input.focus();
  input.select();
}
function closeForm() {
  const f = d.form;
  Object.assign(d, { form: null, err: "" });
  paint();
  focusOn(f.mode === "rename" ? "more:" + f.id : "save");
}
const NOTHING_TO_SEE = /^[\p{Z}\p{C}\p{Default_Ignorable_Code_Point}\u2800]*$/u; // U+2800: the Braille cell without dots
async function submitForm(replace) {
  const f = d.form;
  if (d.busy) return;
  const name = f.input.value.trim().replace(/\s+/g, " ");
  const same = (x) => nameOf(x).toLocaleLowerCase("vi") === name.toLocaleLowerCase("vi");
  const twin = d.own.find((x) => same(x) && x.id !== f.id);
  const isNew = f.mode === "new";
  f.twin = Boolean(twin) && isNew;
  const refusal = NOTHING_TO_SEE.test(name) ? "Export_NameEmpty" : TEMPLATES[d.view.screen].some(same) ? "Export_NameReady" : twin && !replace ? (isNew ? "Export_NameTwin" : "Export_NameTwinRename")
    : isNew && !twin && d.all.length >= MAX_OWN ? "Export_TooMany" : "";
  if (refusal) {
    d.err = t(refusal, MAX_OWN);
    paint();
    f.input.focus();
    return;
  }
  if (!isNew) {
    if (!await send(f.id, { ...withoutId(ownOf(f.id)), name })) return;
    d.form = null;
    paint();
    focusOn("more:" + f.id);
    tell(t("Export_Renamed"));
    return;
  }
  const id = twin ? twin.id : f.id;
  if (!await send(id, { name: twin ? twin.name : name, ...draft(null) })) return;
  adopt(id, t(twin ? "Export_Replaced" : "Export_Saved"));
  if (!twin) ui.tpls.scrollTop = ui.tpls.scrollHeight;
}
async function remove(id) {
  if (!await requestConfirm({ message: t("Export_DeleteAsk", quoted(ownOf(id).name)), okLabel: t("Export_Delete"), danger: true }) || !d || !await send(id)) return;
  if (d.tpl === id) apply("table"); else paint();
  focusOn("tpl:" + d.tpl);
  tell(t("Export_Deleted"));
}
function openMore(btn) {
  if (btn.classList.contains("is-open")) { closePopover(); return; }
  const id = btn.dataset.xlMore;
  const item = (key, act) => popItem(t(key), { onClick: () => { closePopover(); act(); } });
  const del = item("Export_Delete", () => remove(id));
  del.classList.add("pw-ico-danger");
  openMenu(btn, [item("Export_Rename", () => openForm("rename", id)), del], { alignRight: true, label: btn.getAttribute("aria-label") });
}

// ---------- Columns ----------
function showColumn(key) {
  const th = ui.prev.querySelector('th[data-k="' + key + '"]');
  if (th) ui.prev.scrollLeft = Math.max(0, th.offsetLeft - ui.prev.clientWidth + th.offsetWidth + 24);
}
function tick(key) {
  if (required().includes(key)) { ui.live.textContent = t("Export_MustSay", d.view.label(key)); return; }
  const c = d.cols.find((x) => x.key === key);
  c.on = !c.on;
  d.focusCol = key;
  paint();
  showColumn(key);
}
function placeAt(key, to) {
  const from = d.cols.findIndex((c) => c.key === key);
  d.cols.splice(to, 0, ...d.cols.splice(from, 1));
}
function move(key, step) {
  if (isFixed()) return;
  const from = d.cols.findIndex((c) => c.key === key);
  let to = from + step;
  while (d.cols[to] && !d.cols[to].on) to += step; // columns that are not ticked have no place in the file
  if (!d.cols[from].on || !d.cols[to]) return;
  placeAt(key, to);
  d.focusCol = key;
  paint();
  showColumn(key);
  ui.live.textContent = t("Export_ColPlace", d.view.label(key), ticked().indexOf(key) + 1, ticked().length);
}
let dragged = false; // until after the click that ends the drag
function startDrag(e) {
  const row = e.target.closest(".xl-col");
  if (!row || e.button !== 0 || isFixed() || e.target.closest("[data-xl-move]")) return;
  const key = row.dataset.xlCol;
  const r = row.getBoundingClientRect();
  const before = d.cols.slice();
  let ghost = null;
  const onMove = (ev) => {
    if (!ghost) {
      if (Math.hypot(ev.clientX - e.clientX, ev.clientY - e.clientY) < 4) return;
      dragged = true;
      ghost = row.cloneNode(true);
      ghost.classList.add("dnd-ghost");
      ghost.style.setProperty("width", r.width + "px");
      ghost.style.setProperty("left", r.left + "px");
      document.body.appendChild(ghost);
      d.drag = key;
      paint();
    }
    ghost.style.setProperty("top", ev.clientY - (e.clientY - r.top) + "px");
    const box = ui.cols.getBoundingClientRect();
    if (ev.clientY < box.top + 20) ui.cols.scrollTop -= 12;
    else if (ev.clientY > box.bottom - 20) ui.cols.scrollTop += 12;
    const over = Array.from(ui.cols.children).find((n) => {
      const b = n.getBoundingClientRect();
      return ev.clientY >= b.top && ev.clientY < b.bottom && !n.getAnimations().some((a) => !(a instanceof CSSTransition)); // a sliding row would swap straight back
    });
    if (!over || over.dataset.xlCol === key) return;
    placeAt(key, d.cols.findIndex((c) => c.key === over.dataset.xlCol));
    animateFlip(ui.cols, paint);
  };
  const end = (keep) => {
    document.removeEventListener("pointermove", onMove);
    document.removeEventListener("pointerup", up);
    document.removeEventListener("pointercancel", cancel);
    document.removeEventListener("keydown", onKey, true);
    if (!ghost) return;
    ghost.remove();
    setTimeout(() => { dragged = false; }, 0);
    if (!d) return;
    if (!keep) d.cols = before;
    Object.assign(d, { drag: null, focusCol: key });
    paint();
    focusOn("col:" + key);
  };
  const up = () => end(true);
  const cancel = () => end(false);
  const onKey = (ev) => {
    if (ev.key !== "Escape") return;
    if (ghost) { ev.preventDefault(); ev.stopPropagation(); }
    cancel();
  };
  document.addEventListener("pointermove", onMove);
  document.addEventListener("pointerup", up);
  document.addEventListener("pointercancel", cancel);
  document.addEventListener("keydown", onKey, true);
}

// ---------- Export ----------
async function go() {
  const mine = d;
  const { view, snap } = d;
  const closed = isSnap();
  if (d.sending) return;
  d.sending = true;
  paint();
  const stop = (res) => { // res: the answer to blame, or null
    if (d === mine) {
      d.sending = false;
      paint();
    }
    if (res) tell(errorText(res));
  };
  // Whether the server knows the columns of a closed month is only told with the templates.
  if (closed && d.supported === undefined) {
    const res = await loadOwn();
    if (d !== mine || !mine.supported) { stop(hasList(res) ? null : res); return; } // all columns after all: show them before anything is saved
  }
  const ids = !closed && d.rows === "picked" ? pickedRows().map((r) => r.id) : [];
  const n = closed ? Number(snap.total_orders) : ids.length || view.table.view.length;
  const res = closed ? await view.sendSnap(snap, d.supported === false ? undefined : { columns: ticked(), sort: snapSort() })
    : await view.send({ format: d.format, ids, columns: ticked() });
  if (!res.ok) {
    if (res.status === 409 || (closed && res.status === 404)) view.reload(); // the page is behind Core
    stop(res);
    return;
  }
  if (!res.data.saved) { stop(null); return; } // the save dialog of Windows was closed
  if (d === mine) close();
  showToast(t(ids.length ? "Office_ExportedPicked" : "Office_ExportedRows", n));
}

// ---------- One place for clicks, one for keys ----------
const ACTIONS = { save: () => openForm("new"), update, formok: () => submitForm(false), replace: () => submitForm(true), formcancel: closeForm, reload: () => { focusOn("tpl:" + d.tpl); loadOwn(); }, cancel: () => close(), close: () => close(), go };
const SEGMENTS = { rows: "rows", fmt: "format", src: "src" };
function onClick(e) {
  const b = e.target.closest("button");
  if (!b || dragged) return;
  const a = b.dataset;
  if (a.xlTpl) apply(a.xlTpl);
  else if (a.xlMore) openMore(b);
  else if (a.xlTick) tick(a.xlTick);
  else if (a.xlMove) move(b.closest("[data-xl-col]").dataset.xlCol, Number(a.xlMove));
  else if (a.xlSeg) {
    if (d[SEGMENTS[a.xlSeg]] === a.val) return;
    d[SEGMENTS[a.xlSeg]] = a.val;
    if (a.xlSeg === "src") apply(isFixed() ? "table" : d.tpl); else paint();
  } else ACTIONS[a.fid]();
}
function onKeydown(e) {
  if (e.key !== "F1") e.stopPropagation(); // the shortcuts of the page behind rest
  const n = e.target;
  const mod = e.ctrlKey || e.metaKey;
  const key = e.key.toLowerCase();
  const step = e.key === "ArrowDown" ? 1 : e.key === "ArrowUp" ? -1 : 0;
  if (e.key === "Escape") {
    e.preventDefault();
    if (d.form) closeForm(); else close();
  } else if (mod && (["b", "d", "."].includes(key) || (key === "a" && n !== (d.form || {}).input))) e.preventDefault();
  else if (e.key === "Enter" && d.form && n === d.form.input) {
    if (e.isComposing) return;
    e.preventDefault();
    if (!e.repeat) submitForm(false);
  } else if (e.key === "Tab") {
    const all = Array.from(ui.card.querySelectorAll("button, input, [tabindex]")).filter((x) => !x.disabled && x.tabIndex >= 0 && x.offsetParent);
    const edge = e.shiftKey ? n === all[0] || n === ui.card : n === all[all.length - 1];
    if (!edge) return;
    e.preventDefault();
    all[e.shiftKey ? all.length - 1 : 0].focus();
  } else if (n.closest('[role="radiogroup"]') && e.key.startsWith("Arrow")) {
    e.preventDefault();
    const all = Array.from(n.parentNode.children);
    const next = all[(all.indexOf(n) + (e.key === "ArrowRight" || step === 1 ? 1 : -1) + all.length) % all.length];
    const { fid } = next.dataset;
    next.click();
    focusOn(fid);
  } else if (n.closest(".xl-tpl")) {
    const line = n.closest(".xl-tpl");
    const all = Array.from(ui.tpls.querySelectorAll("[data-xl-tpl]:not(:disabled)"));
    const more = line.querySelector("[data-xl-more]");
    const next = step ? all[all.indexOf(line.firstChild) + step] : e.key === "ArrowRight" ? more : e.key === "ArrowLeft" ? line.firstChild : null;
    if (!step && !next) return;
    e.preventDefault();
    if (next) next.focus();
  } else if (step && n.dataset.xlTick) {
    e.preventDefault();
    if (e.altKey) { move(n.dataset.xlTick, step); return; }
    const next = d.cols[d.cols.findIndex((c) => c.key === n.dataset.xlTick) + step];
    if (!next) return;
    d.focusCol = next.key;
    paint();
    focusOn("col:" + next.key);
  }
}

function build() {
  const modal = $("xlModal");
  const card = $("xlCard");
  const closeBtn = button("btn-icon", { "data-fid": "close", "data-tip": t("Btn_Close"), "data-kbd": "Esc", "aria-label": t("Btn_Close") }, ico("x", 15));
  ui = {
    modal, card, title: mk("h2", "xl-title", { id: "xlTitle" }), src: el("span", "pw-contents"),
    tpls: mk("div", "xl-scroll", { id: "xlTpls" }), save: mk("div", "xl-save", { id: "xlSave" }),
    colsHead: mk("div", "xl-cols-head", { id: "xlColsHead" }), cols: mk("div", "xl-scroll", { id: "xlCols", role: "group", "aria-label": t("Export_Cols") }),
    info: mk("div", "xl-info", { id: "xlInfo" }), said: mk("div", "xl-said", { "data-fid": "said", role: "group", "aria-label": t("Export_Rows") }), prevHead: mk("h3", "xl-h xl-prev-h", { id: "xlPrevH" }),
    prev: mk("div", "xl-prev-wrap", { id: "xlPrev", tabindex: 0, role: "region", "aria-labelledby": "xlPrevH" }),
    foot: mk("div", "xl-foot", { id: "xlFoot" }), live: mk("div", "pw-sr-only", { id: "xlLive", "aria-live": "polite" }) // inside the modal: readers ignore what is outside
  };
  const pane = (key, ...kids) => mk("section", "xl-pane", { "aria-label": t(key) }, ...kids);
  card.append(mk("div", "xl-head", null, ui.title, ui.src, closeBtn),
    mk("div", "xl-body", null, pane("Export_Templates", ui.tpls, ui.save), pane("Export_Cols", ui.colsHead, ui.cols), pane("Export_Rows", ui.info, ui.prevHead, ui.prev)), ui.foot, ui.live);
  ui.cols.addEventListener("pointerdown", startDrag);
  card.addEventListener("click", onClick);
  card.addEventListener("keydown", onKeydown);
  modal.addEventListener("mousedown", (e) => {
    if (e.target !== modal) return;
    if (e.detail > 1) e.preventDefault(); // the second half of the double click that opened the dialog: keep the focus too
    else close();
  });
}

function close() {
  const { opener } = d;
  closePopover();
  ui.modal.classList.add("hidden");
  d = null;
  const back = $(opener.id); // a reload may have drawn a new button
  if (back) back.focus();
}

// view: {screen, table, filter, csv: CSV is offered, known: every column key this user may name, columns(): those of the file, shown(): those on screen,
//   label(key), text(row, key), area(mm2): the total with its unit, title(), when(): the period in words, period: {scope, custom} or absent, setPeriod(p): reads again after a failed load, knows(scope), select(ids),
//   status(): {loading, failed: why the last load brought nothing, locked: why these rows cannot leave}, reload(),
//   send({format, ids: picked rows or [], columns}) and sendSnap(snap, {columns, sort}) -> the answer of call()}
// snap: the closed version offered next to the open table; onSnap: start on it.
export function openExport(view, opener, snap, onSnap) {
  if (d) return;
  if (!ui) build();
  if (view.filter.state.text.trim()) view.filter.commit(); // what is typed counts, and a refusal of it locks the export
  closePopover();
  d = { view, opener, snap: snap || null, src: onSnap ? "snap" : "live", tpl: "table", rows: "filtered", format: "xlsx", cols: [], gone: [], lacking: [], block: "", err: "", own: null, form: null, drag: null };
  if (pick && !pick.ids.length) pick = null; // of a template that did not load: the rows still selected count
  d.before = d.now = tableState();
  ui.modal.classList.remove("hidden");
  apply("table");
  focusOn("tpl:table");
  loadOwn();
}
// The table of this view changed: its rows, its load or its selection.
export function refreshExport(view) {
  if (d && d.view === view) paint(); else settle(view);
}
