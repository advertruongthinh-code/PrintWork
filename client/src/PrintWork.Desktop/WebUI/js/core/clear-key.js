// Escape on a view clears what is selected there, unless the key closes something on top of the view or belongs to a field (mockup).
import { popoverOpen } from "./confirm-modal.js";

export function onEscape(clear) {
  let covered = false; // read before the popover, calendar or dialog under the key closes itself
  window.addEventListener("keydown", () => { covered = popoverOpen() || Boolean(document.querySelector("#pwWin11Cal.open, .pw-modal-backdrop:not(.hidden)")); }, true);
  document.addEventListener("keydown", (e) => {
    if (e.key === "Escape" && !covered && !e.defaultPrevented && !e.target.closest("input, textarea, select")) clear();
  });
}
