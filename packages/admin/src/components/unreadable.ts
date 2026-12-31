// Whether a date or time input holds text the browser can't read (31 April, half a date): it gives the page an empty
// value, so the field itself has to say so. The message waits until the field is left, and its room is taken while it is
// being typed. `badInput` is true for a half-typed value too, which is why leaving is what asks.
import { useEffect, useRef, useState, type FocusEvent, type SyntheticEvent } from "react";

export interface Unreadable {
  /** It was left holding something that can't be read: the message shows. */
  bad: boolean;
  /** It may show the message: its room is kept from then on. */
  held: boolean;
  on: {
    onInput: (e: SyntheticEvent<HTMLInputElement>) => void;
    onKeyUp: (e: SyntheticEvent<HTMLInputElement>) => void;
    onBlur: (e: FocusEvent<HTMLInputElement>) => void;
  };
}

/** Tracks text an input can't read; `value` is the value the input is given. */
export function useUnreadable(value: string): Unreadable {
  const last = useRef(false);
  const [held, setHeld] = useState(false);
  const [left, setLeft] = useState(false);
  // Undo, a restore or a new start gave it a value.
  useEffect(() => {
    if (value !== "") {
      last.current = false;
      setLeft(false);
    }
  }, [value]);
  const see = (e: SyntheticEvent<HTMLInputElement>) => {
    last.current = e.currentTarget.validity.badInput;
    if (last.current) setHeld(true);
    else setLeft(false);
  };
  // Firefox empties the text as the field is left, so what was last seen counts too.
  const onBlur = (e: FocusEvent<HTMLInputElement>) => setLeft(e.currentTarget.value === "" && (last.current || e.currentTarget.validity.badInput));
  return { bad: left && value === "", held, on: { onInput: see, onKeyUp: see, onBlur } };
}
