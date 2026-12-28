// Going to a field of the open form by its path (Go to field, a region clicked on the page, a link that names a field):
// the collapsed items it is in open, its row is scrolled to, marked and focused. A row still hidden or not drawn yet (the
// drawer opening, a rich-text editor's chunk) is looked for again for a moment.
import { putCaret, type CaretPlace } from "./caretPlace.js";
import { focusTarget } from "./focusTarget.js";
import { idFor } from "./Form.js";
import { REVEAL_EVENT } from "./lists.js";
import { parentPath } from "./preview/link.js";

/** A field's row in the entry's form (not in a field open over the page), or a list item's card, if it is there. */
function rowOf(path: string): HTMLElement | null {
  const at = CSS.escape(path);
  return document.querySelector<HTMLElement>(`form.editor-form [data-path="${at}"]`) ?? document.querySelector<HTMLElement>(`form.editor-form [data-item-path="${at}"]`) ?? document.getElementById(idFor(path));
}

/**
 * Marks the field (or list item) reached from the preview or the Problems tab (the violet edge, `[data-target]`) until focus
 * or a click goes somewhere outside it.
 */
export function markTarget(row: HTMLElement) {
  for (const other of document.querySelectorAll(".form-field[data-target], .item-card[data-target]")) other.removeAttribute("data-target");
  row.setAttribute("data-target", "");
  const clear = (event: Event) => {
    if (event.target instanceof Node && row.contains(event.target)) return;
    row.removeAttribute("data-target");
    document.removeEventListener("focusin", clear, true);
    document.removeEventListener("pointerdown", clear, true);
  };
  // After this turn: the focus this reveal moves isn't a move away.
  setTimeout(() => {
    document.addEventListener("focusin", clear, true);
    document.addEventListener("pointerdown", clear, true);
  });
}

/** Moves focus to a field (and scrolls it into view), and marks it. */
function focusRow(row: HTMLElement, caret?: CaretPlace) {
  const focus = () => {
    row.scrollIntoView({ block: "center" });
    markTarget(row);
    const target = focusTarget(row);
    target.focus();
    if (caret) putCaret(target, caret);
  };
  // Shown already: focused at once. Otherwise (collapsed list items around it, which open first, or the form's tab
  // being switched to) once the change is drawn.
  if (row.closest("[hidden]") === null) {
    focus();
    return;
  }
  for (let body = row.closest<HTMLElement>(".item-body[hidden]"); body; body = body.parentElement?.closest<HTMLElement>(".item-body[hidden]") ?? null) {
    body.closest(".item-card")?.querySelector<HTMLButtonElement>(":scope > .item-head .item-toggle")?.click();
  }
  requestAnimationFrame(focus);
}

/** The reveal still looking for its field. */
let revealing: ReturnType<typeof setTimeout> | undefined;

/**
 * Focuses the field at a path: the field itself once it is drawn (a rich-text component's fields come with its editor's
 * chunk, so a missing row is looked for again for a moment), else the closest field it sits in. The last one asked for
 * counts: one still looking gives up. `caret`: where in its text the person clicked on the page.
 */
export function revealPath(path: string, caret?: CaretPlace, attempt = 0) {
  clearTimeout(revealing);
  // Open the collapsed items it is in; their bodies are hidden until they render open.
  document.dispatchEvent(new CustomEvent(REVEAL_EVENT, { detail: path }));
  const found = rowOf(path);
  const row = found && !found.closest("[hidden], [inert]") ? found : null;
  if (row) {
    focusRow(row, caret);
    return;
  }
  if (attempt < 15) {
    revealing = setTimeout(() => revealPath(path, caret, attempt + 1), 100);
    return;
  }
  for (let up = parentPath(path); up !== null; up = parentPath(up)) {
    const found = rowOf(up);
    if (found) {
      focusRow(found);
      return;
    }
  }
}
