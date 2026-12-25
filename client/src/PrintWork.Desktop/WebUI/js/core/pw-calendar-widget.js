// Windows 11 style date / month flyout #pwWin11Cal (Office mockup). Days -> months -> years drill-up.
import { $, el, ico, clear, t } from "./store.js";

const WEEKDAY_KEYS = ["Office_Dow_Mon", "Office_Dow_Tue", "Office_Dow_Wed", "Office_Dow_Thu", "Office_Dow_Fri", "Office_Dow_Sat", "Office_Dow_Sun"];
const pad = (n) => String(n).padStart(2, "0");
let activeAnchor = null;

export function closeCalendar() {
  const cal = $("pwWin11Cal");
  if (!cal) return;
  cal.classList.remove("open");
  clear(cal);
  if (activeAnchor) activeAnchor.classList.remove("active");
  activeAnchor = null;
}

// opts: {todayIso, mode: "day" | "month"}; onPick(iso) for days, onPick("YYYY-MM") for months.
export function openCalendar(anchor, value, onPick, opts) {
  const cal = $("pwWin11Cal");
  if (activeAnchor === anchor) { closeCalendar(); return; }
  closeCalendar();
  const today = opts.todayIso;
  const monthMode = opts.mode === "month";
  const seed = value || today;
  let viewY = +seed.slice(0, 4);
  let viewM = +seed.slice(5, 7) - 1;
  let mode = monthMode ? "months" : "days";
  activeAnchor = anchor;
  anchor.classList.add("active");

  const pick = (v) => { closeCalendar(); onPick(v); };
  const btn = (cls, text, fn) => {
    const b = el("button", cls, text);
    b.type = "button";
    b.addEventListener("click", (e) => { e.stopPropagation(); fn(); });
    return b;
  };
  function step(d) {
    if (mode === "days") {
      const dt = new Date(Date.UTC(viewY, viewM + d, 1));
      viewY = dt.getUTCFullYear();
      viewM = dt.getUTCMonth();
    } else viewY += mode === "months" ? d : d * 10;
    render();
  }
  function render() {
    clear(cal);
    const dec = Math.floor(viewY / 10) * 10;
    const head = el("div", "w11-head");
    const title = btn("w11-title-btn", mode === "days" ? t("Office_MonthYearFormat", viewM + 1, viewY) : mode === "months" ? String(viewY) : dec + " - " + (dec + 9), () => {
      mode = mode === "days" ? "months" : "years";
      render();
    });
    if (mode !== "years") title.appendChild(ico("chevron-down", 11, 2));
    const nav = el("div", "w11-nav-grp");
    const prev = btn("w11-nav-btn", null, () => step(-1));
    prev.setAttribute("aria-label", t("Calendar_PrevPeriod"));
    prev.appendChild(ico("chevron-left", 13));
    const next = btn("w11-nav-btn", null, () => step(1));
    next.setAttribute("aria-label", t("Calendar_NextPeriod"));
    next.appendChild(ico("chevron-right", 13));
    nav.appendChild(prev);
    nav.appendChild(next);
    head.appendChild(title);
    head.appendChild(nav);
    cal.appendChild(head);
    if (mode === "days") {
      const dow = el("div", "w11-dow");
      WEEKDAY_KEYS.forEach((k) => dow.appendChild(el("span", null, t(k))));
      cal.appendChild(dow);
      const grid = el("div", "w11-grid-days");
      const offset = (new Date(Date.UTC(viewY, viewM, 1)).getUTCDay() + 6) % 7;
      for (let i = 0; i < 42; i++) {
        const dt = new Date(Date.UTC(viewY, viewM, 1 - offset + i));
        const iso = dt.toISOString().slice(0, 10);
        const cls = "w11-day" + (dt.getUTCMonth() !== viewM ? " other-month" : "") + (iso === today ? " is-today" : "") + (iso === value ? " is-selected" : "");
        grid.appendChild(btn(cls, String(dt.getUTCDate()), () => pick(iso)));
      }
      cal.appendChild(grid);
    } else {
      const grid = el("div", "w11-grid-my");
      if (mode === "months") {
        for (let m = 0; m < 12; m++) {
          const ym = viewY + "-" + pad(m + 1);
          const cls = "w11-my-btn" + (ym === today.slice(0, 7) ? " is-current" : "") + (value && ym === value.slice(0, 7) ? " is-selected" : "");
          grid.appendChild(btn(cls, t("Office_MonthShortFormat", m + 1), () => {
            if (monthMode) return pick(ym);
            viewM = m;
            mode = "days";
            return render();
          }));
        }
      } else {
        for (let y = dec - 1; y <= dec + 10; y++) {
          const cls = "w11-my-btn" + (y < dec || y > dec + 9 ? " other-month" : "") + (String(y) === today.slice(0, 4) ? " is-current" : "");
          grid.appendChild(btn(cls, String(y), () => { viewY = y; mode = "months"; render(); }));
        }
      }
      cal.appendChild(grid);
    }
    if (!monthMode) {
      const foot = el("div", "w11-foot is-single");
      foot.appendChild(btn("w11-foot-btn", t("Calendar_Today"), () => pick(today)));
      cal.appendChild(foot);
    }
  }
  cal.onwheel = (e) => { e.preventDefault(); step(e.deltaY > 0 ? 1 : -1); };
  cal.classList.add("open");
  render();
  const r = anchor.getBoundingClientRect();
  const cw = cal.offsetWidth || 256;
  const ch = cal.offsetHeight || 292;
  const top = r.bottom + 6 + ch > window.innerHeight - 8 ? Math.max(8, r.top - ch - 6) : r.bottom + 6;
  cal.style.setProperty("left", Math.max(8, Math.min(r.left, window.innerWidth - cw - 8)) + "px");
  cal.style.setProperty("top", top + "px");
}

document.addEventListener("mousedown", (e) => {
  const cal = $("pwWin11Cal");
  if (cal && cal.classList.contains("open") && !cal.contains(e.target) && !(activeAnchor && activeAnchor.contains(e.target))) closeCalendar();
});
