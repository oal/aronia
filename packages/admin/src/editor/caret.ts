// The caret where the writing goes on (docs/spec/13-admin.md#write-mode): what opens an entry to write in it ("Carry on
// writing", a page just made) asks for it, and the form puts it there once it can be written in. It is asked for once. The
// first thing the person does, an entry that opens differently than asked, and a few seconds end it for good, so nothing
// that loads later takes the focus or moves the page.
import { useEffect, useSyncExternalStore } from "react";
import type { WritingPlace } from "../model/writing.js";
import { focusInto, writable } from "./write/focus.js";

export type CaretWish = "end" | "empty";

interface Wish {
  entry: string;
  where: CaretWish;
  /** Where it opened first: the entry in a language and a mode. */
  opened: string | null;
  /** The form took it, and is putting the caret there. */
  taken: boolean;
  timer: ReturnType<typeof setTimeout> | undefined;
  /** A reveal scrolls the page itself until then. */
  scrolling: boolean;
  unwatch: () => void;
}

/** How long an entry may take to open, and how long its text may take once it is open. */
const OPENS_MS = 20_000;
const DRAWN_MS = 5_000;

let wish: Wish | null = null;
const listeners = new Set<() => void>();

function tell() {
  for (const listener of [...listeners]) listener();
}

function drop(): void {
  if (wish === null) return;
  clearTimeout(wish.timer);
  wish.unwatch();
  wish = null;
  tell();
}

/** Runs `act` at anything the person does: a press, a key, a scroll, going into the page's frame, to another tab or window. */
function watchPerson(act: () => void): () => void {
  const onScroll = (event: Event) => {
    // Back at the top is how an entry opens; a stage scrolled further is the person's doing.
    if (wish?.scrolling === false && event.target instanceof Element && event.target.matches(".editor-stage, .editor-drawer, .editor-drawer *") && event.target.scrollTop > 0) act();
  };
  const onHidden = () => {
    if (document.visibilityState === "hidden") act();
  };
  const presses = ["pointerdown", "keydown", "wheel", "touchstart", "touchmove"] as const;
  // After this turn: the press or the key that asked isn't something else.
  const begin = setTimeout(() => {
    for (const name of presses) document.addEventListener(name, act, { capture: true, passive: true });
    document.addEventListener("scroll", onScroll, true);
    document.addEventListener("visibilitychange", onHidden);
    // The focus going into a frame is a blur of this window, as going to another window is.
    window.addEventListener("blur", act);
  });
  return () => {
    clearTimeout(begin);
    for (const name of presses) document.removeEventListener(name, act, true);
    document.removeEventListener("scroll", onScroll, true);
    document.removeEventListener("visibilitychange", onHidden);
    window.removeEventListener("blur", act);
  };
}

/** Asks for the caret in an entry as it opens: at the end of its text, or in its first empty place. */
export function askForCaret(entry: string, where: CaretWish): void {
  drop();
  wish = { entry, where, opened: null, taken: false, timer: setTimeout(drop, OPENS_MS), scrolling: false, unwatch: watchPerson(drop) };
  tell();
}

/**
 * Puts the caret where it was asked for, once the form can take it. `opened` names what is open (the entry, its language and
 * mode): another one ends the wish. `state`: "no" ends it too (it can only be read, or something else has the person's
 * attention), "wait" while that isn't known. `go` is told of the place.
 */
export function useCaretWish(entry: string, opened: string, state: "wait" | "ready" | "no", go: (where: CaretWish) => void): void {
  const where = useSyncExternalStore(
    (listener) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    () => (wish?.entry === entry ? wish.where : null),
  );
  // Another entry opened than the one it was asked for.
  useEffect(() => {
    if (wish !== null && wish.entry !== entry) drop();
  }, [entry]);
  useEffect(() => {
    if (where === null || wish === null) return;
    if (state === "no" || (wish.opened !== null && wish.opened !== opened)) {
      drop();
      return;
    }
    if (wish.opened === null) {
      wish.opened = opened;
      clearTimeout(wish.timer);
      wish.timer = setTimeout(drop, DRAWN_MS);
    }
    if (state !== "ready" || wish.taken) return;
    wish.taken = true;
    go(where);
  }, [where, opened, state, go]);
}

/** Focuses a place of the open form at its start or end, once it is drawn (a text's editor comes with its own chunk), for as long as it is wished for. */
export function writeAt(place: WritingPlace | null, reveal: (path: string) => void): void {
  const mine = wish;
  if (mine === null) return;
  if (place === null) {
    drop();
    return;
  }
  mine.scrolling = true;
  reveal(place.path);
  requestAnimationFrame(() => requestAnimationFrame(() => (mine.scrolling = false)));
  const look = () => {
    if (wish !== mine) return;
    const row = document.querySelector<HTMLElement>(`.editor-form [data-path="${CSS.escape(place.path)}"]`);
    const el = row && !row.closest("[hidden], [inert]") ? (place.rich ? row.querySelector<HTMLElement>('.ProseMirror[contenteditable="true"]') : writable(row)) : null;
    if (!row || !el) {
      requestAnimationFrame(look);
      return;
    }
    drop();
    focusInto(row, place.at);
    if (!place.rich) el.scrollIntoView?.({ block: "nearest" });
  };
  look();
}
