// The caret where the writing goes on (docs/spec/13-admin.md#write-mode): what opens an entry to write in it ("Carry on
// writing", a page just made) asks for it, and the form puts it there once it can be written in. It is asked for once, and
// given up as soon as the person does something else, so nothing that loads later takes the focus.
import { useEffect, useSyncExternalStore } from "react";
import type { WritingPlace } from "../model/writing.js";
import { focusInto, writable } from "./write/focus.js";

export type CaretWish = "end" | "empty";

let wish: { entry: string; where: CaretWish } | null = null;
const listeners = new Set<() => void>();
let stopWatching: (() => void) | null = null;

function set(next: typeof wish) {
  wish = next;
  for (const tell of [...listeners]) tell();
}

/** Runs `stop` at the person's next press or key; what it gives back stops waiting for that. */
function onceTheyAct(stop: () => void): () => void {
  const act = () => {
    end();
    stop();
  };
  const begin = setTimeout(() => {
    // After this turn: the press or the key that asked isn't something else.
    document.addEventListener("pointerdown", act, true);
    document.addEventListener("keydown", act, true);
  });
  const end = () => {
    clearTimeout(begin);
    document.removeEventListener("pointerdown", act, true);
    document.removeEventListener("keydown", act, true);
  };
  return end;
}

/** Asks for the caret in an entry, the next time its form can be written in: at the end of its text, or in its first empty place. */
export function askForCaret(entry: string, where: CaretWish): void {
  stopWatching?.();
  stopWatching = onceTheyAct(() => set(null));
  set({ entry, where });
}

function take(): void {
  stopWatching?.();
  stopWatching = null;
  set(null);
}

/** Puts the caret where it was asked for, once `ready` (the form is there and takes edits). `go` is told of the place. */
export function useCaretWish(entry: string, ready: boolean, go: (where: CaretWish) => void): void {
  const where = useSyncExternalStore(
    (tell) => {
      listeners.add(tell);
      return () => listeners.delete(tell);
    },
    () => (wish?.entry === entry ? wish.where : null),
  );
  useEffect(() => {
    if (!ready || where === null) return;
    take();
    go(where);
  }, [ready, where, go]);
}

const TRIES_MS = 5000;

/** Focuses a place of the open form at its start or end, once it is drawn (a text's editor comes with its own chunk), unless the person does something first. */
export function writeAt(place: WritingPlace, reveal: (path: string) => void): void {
  let given = false;
  const stop = onceTheyAct(() => {
    given = true;
  });
  reveal(place.path);
  const until = Date.now() + TRIES_MS;
  const look = () => {
    if (given) return;
    const row = document.querySelector<HTMLElement>(`.editor-form [data-path="${CSS.escape(place.path)}"]`);
    const el = row && !row.closest("[hidden], [inert]") ? (place.rich ? row.querySelector<HTMLElement>('.ProseMirror[contenteditable="true"]') : writable(row)) : null;
    if (row && el) {
      stop();
      focusInto(row, place.at);
      if (!place.rich) el.scrollIntoView?.({ block: "nearest" });
    } else if (Date.now() < until) requestAnimationFrame(look);
    else stop();
  };
  look();
}
