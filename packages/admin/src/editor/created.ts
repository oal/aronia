// Entries made in this tab and not opened yet: the first time one opens, it opens in Edit (docs/spec/13-admin.md#modes),
// whichever page made it, with the caret in its first empty place.
import { askForCaret } from "./caret.js";

const made = new Set<string>();

export function noteCreated(entry: string): void {
  made.add(entry);
  askForCaret(entry, "empty");
}

/** Whether the entry was just made here; asked once, as it opens. */
export function takeCreated(entry: string): boolean {
  return made.delete(entry);
}
