// Classic script ahead of the page's module script: when one file of the module graph is lost on the way (Windows out of sockets,
// error 10055), no module runs and the window would stay empty without a word.
window.addEventListener("error", (e) => {
  if (!(e.target instanceof HTMLScriptElement)) return;
  const words = (name) => document.querySelector('meta[name="' + name + '"]').content; // sent with the page: i18n.js can be the lost file
  const note = document.createElement("div");
  note.className = "pw-empty-state";
  note.setAttribute("role", "alert");
  const again = document.createElement("button");
  again.type = "button";
  again.className = "btn";
  again.textContent = words("pw-reload");
  again.addEventListener("click", () => window.location.reload());
  note.append(words("pw-load-failed"), again);
  document.body.replaceChildren(note);
  document.documentElement.classList.add("pw-ready");
}, true);
