// What is typed in a control and isn't a value yet ("12x" in a number, a tag not added, half a position): nothing of it is
// in the draft, so whatever would take the control away asks first (a field open over the page, M23). A form that doesn't
// provide the registry asks nothing.
import { createContext, useCallback, useContext, useEffect, useRef } from "react";

/** Says a control holds something unfinished; returns what takes it back. */
export const UnfinishedContext = createContext<(() => () => void) | null>(null);

/** An editor's text isn't a value now (`on`), so it isn't saved. */
export function useUnfinished(on: boolean): void {
  const add = useContext(UnfinishedContext);
  useEffect(() => (on ? add?.() : undefined), [on, add]);
}

/**
 * An editor that keeps what is typed in a state of its own takes a newer value (`take`), whoever wrote it: the same field
 * may be open over the page, or changed by someone else. `value` is a text for the value, the same for the same one.
 */
export function useNewer(value: string, take: () => void): void {
  const last = useRef(value);
  const latest = useRef(take);
  latest.current = take;
  useEffect(() => {
    if (value === last.current) return;
    last.current = value;
    latest.current();
  }, [value]);
}

/** What a form's controls hold unfinished: `add` for the context, and whether anything inside `root` is unfinished now. */
export function useUnfinishedIn(root: () => Element | null): { add: () => () => void; any: () => boolean } {
  const count = useRef(0);
  const at = useRef(root);
  at.current = root;
  const add = useCallback(() => {
    count.current++;
    return () => void count.current--;
  }, []);
  // A date half filled in says so itself.
  const any = useCallback(() => count.current > 0 || [...(at.current()?.querySelectorAll("input") ?? [])].some((i) => i.validity?.badInput === true), []);
  return { add, any };
}
