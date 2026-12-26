// Classic script ahead of the page's module script: when one file of the module graph is lost on the way (Windows out of sockets,
// error 10055), no module runs and the window would stay empty without a word.
window.addEventListener("error", async (e) => {
  if (!(e.target instanceof HTMLScriptElement)) return;
  const { I18N } = await import("/local/i18n.js?again"); // an address of its own: the module map keeps the one that failed
  const note = document.createElement("div");
  note.className = "pw-empty-state";
  note.setAttribute("role", "alert");
  const again = document.createElement("button");
  again.type = "button";
  again.className = "btn";
  again.textContent = I18N.Office_Reload;
  again.addEventListener("click", () => window.location.reload());
  note.append(I18N.Shell_ViewLoadFailed, again);
  document.body.replaceChildren(note);
  document.documentElement.classList.add("pw-ready");
}, true);
