// F1 help: a dialog over the open view, on the chapter of that screen and role. The host serves the text from its own package, so it also
// works without a network (spec item 15).
import { API, $, t, el, ico, clear, call, errorText, store, normalizeSearch } from "../core/store.js";
import { closePopover } from "../core/confirm-modal.js";

const OFFICE_SCREEN = { orders: "office-orders", calendar: "office-orders", reports: "office-reports", archives: "office-reports", catalog: "office-admin" };

const screenKey = (role, { tab, sub }) => (role === "operator" ? "workshop" : tab === "catalog" && (sub === "sessions" || sub === "ad_mapping") ? "office-system" : OFFICE_SCREEN[tab]);

export function initHelp(app) {
  const modal = $("pwHelp");
  const card = $("pwHelpCard");
  let chapters = [];
  let current = "";
  let from = null;

  const head = el("div", "pw-help-head");
  const title = el("h2", "pw-help-title", t("Help_Title"));
  title.id = "helpTitle";
  head.appendChild(title);
  head.appendChild(el("span", "pw-help-hint", t("Help_ShortcutHint")));
  const shut = el("button", "btn-icon");
  shut.type = "button";
  shut.id = "helpClose";
  shut.dataset.tip = t("Btn_Close");
  shut.setAttribute("aria-label", t("Btn_Close"));
  shut.appendChild(ico("x", 15));
  head.appendChild(shut);

  const side = el("div", "pw-help-side");
  const box = el("div", "search-box");
  const glass = el("span", "pw-ink-muted");
  glass.appendChild(ico("search-16", 13, 1.6));
  const search = el("input");
  search.type = "text";
  search.id = "helpSearch";
  search.autocomplete = "off";
  search.placeholder = t("Help_SearchPlaceholder");
  search.setAttribute("aria-label", t("Help_SearchPlaceholder"));
  const wipe = el("button", "search-clear hidden");
  wipe.type = "button";
  wipe.id = "helpSearchClear";
  wipe.setAttribute("aria-label", t("Help_ClearSearch"));
  wipe.appendChild(ico("x-16", 12, 1.6));
  [glass, search, wipe].forEach((n) => box.appendChild(n));
  side.appendChild(box);
  const list = el("nav", "pw-help-list");
  list.setAttribute("aria-label", t("Help_ChaptersHeader"));
  side.appendChild(list);
  const page = el("article", "pw-help-page");
  page.id = "helpPage";
  page.tabIndex = 0; // scrolls by keyboard
  page.setAttribute("aria-live", "polite");
  const body = el("div", "pw-help-body");
  body.appendChild(side);
  body.appendChild(page);
  card.appendChild(head);
  card.appendChild(body);

  // As HelpContentService.Search: the matching sections of a chapter, or all of them when only its title matches.
  function found() {
    const q = normalizeSearch(search.value.trim());
    if (!q) return chapters;
    const has = (s) => normalizeSearch(s).includes(q);
    return chapters.map((c) => {
      const hits = c.sections.filter((s) => has(s.heading) || has(s.body) || (s.bullets || []).some(has));
      return Object.assign({}, c, { sections: hits.length || !has(c.title) ? hits : c.sections });
    }).filter((c) => c.sections.length);
  }
  function draw() {
    const hits = found();
    wipe.classList.toggle("hidden", !search.value);
    clear(list);
    clear(page);
    if (!hits.length) {
      page.appendChild(el("div", "pw-empty-state", t("Help_EmptySearch")));
      return;
    }
    const shown = hits.find((c) => c.id === current) || hits[0];
    hits.forEach((c) => {
      const b = el("button", "pop-item" + (c === shown ? " active" : ""), c.title);
      b.type = "button";
      b.dataset.chapter = c.id;
      if (c === shown) b.setAttribute("aria-current", "true");
      b.addEventListener("click", () => {
        current = c.id;
        draw();
        list.querySelector(".active").focus();
      });
      list.appendChild(b);
    });
    page.appendChild(el("h3", "pw-help-chapter", shown.title));
    shown.sections.forEach((s) => {
      page.appendChild(el("h4", "pw-help-heading", s.heading));
      if (s.body) page.appendChild(el("p", null, s.body));
      if (!s.bullets || !s.bullets.length) return;
      const ul = el("ul");
      s.bullets.forEach((x) => ul.appendChild(el("li", null, x)));
      page.appendChild(ul);
    });
    page.scrollTop = 0;
  }

  async function load() {
    clear(list);
    clear(page).appendChild(el("div", "pw-empty-state", t("Office_Loading")));
    const role = store.user.role;
    const res = await call("GET", API.help + "?screen=" + screenKey(role, app.layout) + "&role=" + role);
    if (res.ok) {
      chapters = res.data.chapters;
      current = res.data.initial_chapter_id;
      draw();
      return;
    }
    const state = el("div", "pw-empty-state", errorText(res));
    const again = el("button", "btn", t("Update_Retry"));
    again.type = "button";
    again.addEventListener("click", () => { search.focus(); load(); });
    state.appendChild(again);
    clear(page).appendChild(state);
  }

  function close() {
    modal.classList.add("hidden");
    const back = from && from.isConnected && from.offsetParent ? from : document.querySelector('#mainPane > section:not(.hidden) [tabindex="0"]');
    if (back) back.focus({ preventScroll: true });
  }
  shut.addEventListener("click", close);
  modal.addEventListener("mousedown", (e) => { if (e.target === modal) { e.preventDefault(); close(); } });
  search.addEventListener("input", draw);
  wipe.addEventListener("click", () => { search.value = ""; draw(); search.focus(); });
  modal.addEventListener("keydown", (e) => {
    if (e.key === "Escape") {
      e.preventDefault();
      e.stopPropagation();
      close();
    } else if (e.key === "Tab") { // the dialog is modal: focus cycles inside it
      const items = Array.from(modal.querySelectorAll('button, input, [tabindex="0"]')).filter((n) => n.offsetParent);
      const edge = e.shiftKey ? items[0] : items[items.length - 1];
      if (e.target !== edge) return;
      e.preventDefault();
      (e.shiftKey ? items[items.length - 1] : items[0]).focus();
    }
  });

  return {
    // opener: the control that had the focus before; it gets it back.
    render(opener) {
      const other = Array.from(document.querySelectorAll(".pw-modal-backdrop:not(.hidden)"));
      if (other.length) return; // already open, or a question is waiting for its answer
      closePopover();
      from = opener && opener.isConnected && opener !== document.body ? opener : document.activeElement;
      search.value = "";
      modal.classList.remove("hidden");
      search.focus();
      load();
    }
  };
}
