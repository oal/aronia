// Change by change through a changeset: the change the person is on in the selected entry (`k` and `j`, past the last one into
// the next entry), kept in step with the text of the changes, which scrolls to the current one and says which one it is
// scrolled to. Holds no rule.
import { useCallback, useEffect, useRef, useState, type UIEvent } from "react";
import type { EntryChange } from "../../model/changes.js";

type Edge = "first" | "last" | null;

/** Whether any dialog is open: the review's keys stay quiet then, wherever focus is. */
function dialogOpen(): boolean {
  return document.querySelector('[role="dialog"], [role="alertdialog"], dialog[open], [aria-modal="true"]') !== null;
}

/** Listens for a letter pressed outside anything that takes text, a menu or a dialog. */
export function useLetterKeys(keys: Readonly<Record<string, () => void>>) {
  const latest = useRef(keys);
  latest.current = keys;
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      const act = latest.current[event.key.toLowerCase()];
      if (!act || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey || event.defaultPrevented || dialogOpen()) return;
      const at = event.target instanceof HTMLElement ? event.target : null;
      if (at !== null && (at.isContentEditable || at.closest("input:not([type=checkbox]), textarea, select, [role=dialog], [role=menu], [role=listbox], [role=tree]") !== null)) return;
      event.preventDefault();
      act();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, []);
}

export interface Steps {
  /** Where the current change is in the entry's list, or -1 for an entry without any. */
  index: number;
  current: EntryChange | null;
  /** Goes to a change of the selected entry. */
  go: (key: string) => void;
  /** An entry was picked, at its first or last change. */
  enter: (entry: string, edge: Edge) => void;
  /** The change before or after, in the neighbouring entry past the first or the last. */
  move: (delta: 1 | -1) => void;
  /** The text of the changes was scrolled: the change at its reading line is the current one. */
  onDiffScroll: (event: UIEvent<HTMLElement>) => void;
}

/** What the scroll effect follows: the entry, the change key and the person's own move. */
export interface StepFollow {
  entry: string;
  key: string | null;
  went: boolean;
  fromScroll: { current: boolean };
  /** The timer during which scroll events caused by the effect are ignored. */
  ignoring: { current: ReturnType<typeof setTimeout> | null };
}

export interface StepState extends Steps {
  follow: StepFollow;
}

/**
 * Where the person is among an entry's changes: the state alone, without the scrolling that shows it, so it can be read
 * before what depends on it (the review's page locale) is worked out. `asked`: the entry the address names. `start`: the
 * change to begin at (back from the editor). `onEntry` selects a neighbouring entry.
 */
export function useStepState({
  entry,
  asked,
  changes,
  start,
  neighbour,
  onEntry,
}: {
  entry: string;
  asked: string | null;
  changes: readonly EntryChange[];
  start: string | null;
  neighbour: (delta: 1 | -1) => string | null;
  onEntry: (entry: string, edge: Edge) => void;
}): StepState {
  const [state, setState] = useState<{ entry: string; key: string | null; edge: Edge; picked?: boolean }>({ entry, key: start, edge: null });
  const at: typeof state = state.entry === entry ? state : { entry, key: null, edge: null };
  const index = changes.length === 0 ? -1 : at.edge === "last" ? changes.length - 1 : at.edge === "first" ? 0 : Math.max(0, changes.findIndex((c) => c.key === at.key));
  const current = index >= 0 ? changes[index]! : null;
  // While the review is as it opened, what is at the top stays there: the message that came with it. Any entry the person goes
  // to begins at its first change.
  const opened = useRef(asked);
  const left = useRef(false);
  if (asked !== opened.current) left.current = true;
  const went = left.current || at.picked === true || at.key !== null || at.edge !== null;
  const key = current?.key ?? null;
  // A programmatic scroll that lands on its target is not the person's.
  const fromScroll = useRef(false);
  const ignoring = useRef<ReturnType<typeof setTimeout> | null>(null);
  useEffect(() => () => void (ignoring.current !== null && clearTimeout(ignoring.current)), []);

  const go = useCallback(
    (next: string) => {
      fromScroll.current = false;
      setState({ entry, key: next, edge: null });
    },
    [entry],
  );
  const enter = useCallback((next: string, edge: Edge) => {
    fromScroll.current = false;
    setState({ entry: next, key: null, edge, picked: true });
  }, []);
  const move = (delta: 1 | -1) => {
    const next = index < 0 ? undefined : changes[index + delta];
    if (next) return go(next.key);
    const beside = neighbour(delta);
    if (beside !== null) onEntry(beside, delta > 0 ? "first" : "last");
  };

  const onDiffScroll = (event: UIEvent<HTMLElement>) => {
    const box = event.currentTarget;
    const items = [...box.querySelectorAll<HTMLElement>("[data-change-key]")];
    if (items.length === 0 || ignoring.current !== null) return;
    const line = box.getBoundingClientRect().top + 32;
    let next = items[0]!.dataset["changeKey"] ?? null;
    for (const el of items) {
      const rect = el.getBoundingClientRect();
      if (rect.height > 0 && rect.top <= line) next = el.dataset["changeKey"] ?? null;
    }
    if (next === null || next === key) return;
    fromScroll.current = true;
    setState({ entry, key: next, edge: null });
  };

  return { index, current, go, enter, move, onDiffScroll, follow: { entry, key, went, fromScroll, ignoring } };
}

/**
 * Keeps the text of the changes scrolled to the current change. `container` is what they scroll in; `shown` changes when
 * the text shows anew.
 */
export function useStepScroll(follow: StepFollow, container: () => HTMLElement | null, shown: string): void {
  const latest = useRef(container);
  latest.current = container;

  const { entry, key, went, fromScroll, ignoring } = follow;
  useEffect(() => {
    const scrolled = fromScroll.current;
    fromScroll.current = false;
    const box = latest.current();
    if (scrolled || !went || box === null) return;
    if (key === null) {
      // No change to go to: the text begins at its top.
      if (shown.startsWith("text")) box.scrollTop = 0;
      return;
    }
    const el = [...box.querySelectorAll<HTMLElement>("[data-change-key]")].find((node) => node.dataset["changeKey"] === key);
    if (!el) return;
    // A field's first change keeps the field's label in sight; a later one of it may scroll to the top.
    let target = el;
    const field = el.closest<HTMLElement>(".field-diff");
    if (field !== null && field !== el && field.querySelector<HTMLElement>("[data-change-key]") === el) target = field.querySelector<HTMLElement>(".field-name") ?? el;
    const view = box.getBoundingClientRect();
    // The panel's foot stays over what scrolls behind it.
    const bottom = view.bottom - (box.querySelector<HTMLElement>(".review-foot")?.offsetHeight ?? 0);
    const inView = (rect: DOMRect) => rect.height > 0 && rect.top >= view.top - 1 && rect.bottom <= bottom + 1;
    if (inView(el.getBoundingClientRect()) && (target === el || inView(target.getBoundingClientRect()))) return;
    const max = Math.max(0, box.scrollHeight - box.clientHeight);
    const next = Math.max(0, Math.min(Math.round(box.scrollTop + target.getBoundingClientRect().top - view.top - 12), max));
    if (Math.abs(box.scrollTop - next) < 1) return;
    // The scroll events this causes are ignored, and no more: a change near the end can't reach the reading line, so
    // reading them as the person's would go back to the one before.
    if (ignoring.current !== null) clearTimeout(ignoring.current);
    ignoring.current = setTimeout(() => (ignoring.current = null), 120);
    box.scrollTop = next;
  }, [entry, key, shown, went, fromScroll]);
}

/**
 * The full steps hook: `asked`: the entry the address names. `start`: the change to begin at (back from the editor). `onEntry`
 * selects a neighbouring entry. `container` is what the changes' text scrolls in; `shown` changes when the text shows anew.
 */
export function useSteps({
  entry,
  asked,
  changes,
  start,
  neighbour,
  onEntry,
  container,
  shown,
}: {
  entry: string;
  asked: string | null;
  changes: readonly EntryChange[];
  start: string | null;
  neighbour: (delta: 1 | -1) => string | null;
  onEntry: (entry: string, edge: Edge) => void;
  container: () => HTMLElement | null;
  shown: string;
}): Steps {
  const state = useStepState({ entry, asked, changes, start, neighbour, onEntry });
  useStepScroll(state.follow, container, shown);
  return { index: state.index, current: state.current, go: state.go, enter: state.enter, move: state.move, onDiffScroll: state.onDiffScroll };
}
