// Rows, cards and headers slide to their new place after a redraw (mockup animateFlip). A node keeps its place under data-flip-key.
const still = window.matchMedia("(prefers-reduced-motion: reduce)");

export function animateFlip(box, change) {
  if (still.matches) { change(); return; }
  const nodes = () => box.querySelectorAll("[data-flip-key]");
  const before = new Map(Array.from(nodes(), (n) => [n.dataset.flipKey, n.getBoundingClientRect()]));
  change();
  nodes().forEach((n) => {
    const from = before.get(n.dataset.flipKey);
    if (!from) return;
    const to = n.getBoundingClientRect();
    const x = from.left - to.left;
    const y = from.top - to.top;
    if (x || y) n.animate([{ transform: "translate(" + x + "px, " + y + "px)" }, { transform: "none" }], { duration: 165, easing: "cubic-bezier(0.32, 0.72, 0, 1)" });
  });
}
