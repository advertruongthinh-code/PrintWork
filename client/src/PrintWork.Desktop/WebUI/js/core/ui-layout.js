// Saves of the signed-in account's layout (spec section 4): one delayed PUT per part, sent early when the page goes away.
import { API, t, call } from "./store.js";
import { showToast } from "./confirm-modal.js";

const waiting = new Map(); // part -> {timer, body}
const lost = new Map(); // part -> body of a save that failed
let saving = Promise.resolve(); // one save at a time: the bridge answers in parallel, so an older one could land last

// The layout on screen, as the bridge would answer it, against the defaults of UiPreferences (LocalConfigStore.cs). Units, pinned cards and the kind of one card are no layout.
const DEFAULTS = {
  sidebar_mode: "open", sidebar_width: 248, sidebar_closed_groups: [], inspector_pinned: true, inspector_width: 364, dropzone_pinned: false, dropzone_height: 164,
  calendar_layout: { mode: "month", split_dir: "top", left_size: null, hidden: "none" },
  reports_layout: { snap_open: true, split_dir: "bottom", snap_size: 192, charts_open: false },
  catalog_layout: { split_dir: "top", top_size: 58, hidden: "none" },
  kanban: { group_by: "none", sort_by: "updated_at", sort_direction: "desc", collapsed_columns: [], card_mode: "full" }
};
let shown = {};
const differs = (now, normal) => Object.keys(normal).some((k) => now[k] !== undefined && (normal[k] && normal[k].constructor === Object ? differs(now[k], normal[k]) : JSON.stringify(now[k]) !== JSON.stringify(normal[k])));
// shortcut: columns put back by hand still count as customized, compare with each table's defaults when that matters.
export const isCustomized = () => differs(shown, DEFAULTS) || Object.keys(shown.tables || {}).length > 0;
export async function loadLayout() {
  const res = await call("GET", API.uiLayout);
  if (res.ok) shown = Object.assign({}, res.data, { tables: Object.assign({}, res.data.tables) });
  return res;
}

async function send(part) {
  if (!waiting.has(part)) return;
  const { timer, body } = waiting.get(part);
  clearTimeout(timer);
  waiting.delete(part);
  const res = await call("PUT", API.uiLayout, body());
  if (res.ok) { lost.delete(part); return; }
  if (!lost.size) showToast(t("Office_LayoutSaveFailed")); // once: the next drag would only repeat it
  lost.set(part, body);
}
export function saveLayout(part, body) {
  const { table_id, patch } = body();
  if (table_id) shown.tables = Object.assign({}, shown.tables, { [table_id]: patch }); else Object.assign(shown, patch);
  if (waiting.has(part)) clearTimeout(waiting.get(part).timer);
  waiting.set(part, { timer: setTimeout(() => { saving = saving.then(() => send(part)); }, 160), body });
}
export const flushLayout = () => Promise.all(Array.from(waiting.keys(), send));
window.addEventListener("pagehide", flushLayout);
// "Save the layout now" of the account menu: whatever waits or failed before. True when all of it is stored.
export async function saveLayoutNow() {
  lost.forEach((body, part) => { if (!waiting.has(part)) waiting.set(part, { timer: 0, body }); });
  await (saving = saving.then(flushLayout));
  return !lost.size;
}
// Signing out: a save under way lands before the last one, but one that hangs holds neither step longer than a second.
export async function finishLayout() {
  const second = () => new Promise((r) => setTimeout(r, 1000));
  await Promise.race([saving, second()]);
  await Promise.race([flushLayout(), second()]);
}

// Defaults for every part; a save still waiting would bring the old layout back.
export function resetLayout() {
  waiting.forEach((w) => clearTimeout(w.timer));
  waiting.clear();
  return (saving = saving.then(async () => {
    const res = await call("DELETE", API.uiLayout);
    if (res.ok) { lost.clear(); shown = Object.assign({}, res.data, { tables: {} }); }
    return res;
  }));
}
