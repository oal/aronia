// Where the focus goes in a field's row: the editor's form (from the preview, the Problems tab) and the field open over
// the full-screen preview (M23) land in the same place.

/** Whether `element` sits in a field nested inside `row` (a form field between them). */
function nestedIn(row: HTMLElement, element: HTMLElement): boolean {
  for (let at = element.parentElement; at !== null && at !== row; at = at.parentElement) {
    if (at.classList.contains("form-field")) return true;
  }
  return false;
}

/**
 * Where focusing a field lands: rich text on its text (not its toolbar); a field whose editor is a group (a list,
 * references, a choice, sections) on the group itself, named by its label, so the next Tab enters its first control
 * (its first control could be a Move button); a list item's card on its toggle, which its own problems describe; else its
 * first control that takes focus.
 */
export function focusTarget(row: HTMLElement): HTMLElement {
  if (row.classList.contains("item-card")) return row.querySelector<HTMLElement>(":scope > .item-head .item-toggle") ?? row;
  // The field's own rich text, never one of a nested field's (a list item's text): a list lands on its group.
  const prose = [...row.querySelectorAll<HTMLElement>(".ProseMirror[contenteditable='true']")].find((p) => !nestedIn(row, p));
  if (prose) return prose;
  const group = row.querySelector<HTMLElement>(":scope > .field-group, :scope > .translation-pair .field-group");
  if (group) {
    group.tabIndex = -1;
    return group;
  }
  return (
    row.querySelector<HTMLElement>(
      ":is(input:not([type=hidden]):not([hidden]), textarea, select, button, a[href], [tabindex='0']):not([disabled]):not([aria-disabled='true'])",
    ) ?? row
  );
}
