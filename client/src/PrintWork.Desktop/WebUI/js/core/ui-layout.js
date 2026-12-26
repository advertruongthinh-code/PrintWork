// Saves of the signed-in account's layout (spec section 4): one delayed PUT per part, sent early when the page goes away.
import { API, t, call } from "./store.js";
import { showToast } from "./confirm-modal.js";

const waiting = new Map(); // part -> {timer, body}
let failed = false;
let saving = Promise.resolve(); // one save at a time: the bridge answers in parallel, so an older one could land last

async function send(part) {
  if (!waiting.has(part)) return;
  const { timer, body } = waiting.get(part);
  clearTimeout(timer);
  waiting.delete(part);
  const res = await call("PUT", API.uiLayout, body());
  if (!res.ok && !failed) showToast(t("Office_LayoutSaveFailed")); // once: the next drag would only repeat it
  failed = !res.ok;
}
export function saveLayout(part, body) {
  if (waiting.has(part)) clearTimeout(waiting.get(part).timer);
  waiting.set(part, { timer: setTimeout(() => { saving = saving.then(() => send(part)); }, 160), body });
}
export const flushLayout = () => Promise.all(Array.from(waiting.keys(), send));
window.addEventListener("pagehide", flushLayout);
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
  return (saving = saving.then(() => call("DELETE", API.uiLayout)));
}
