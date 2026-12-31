// Where the focus goes when what had it is gone: a button that was pressed and isn't there once it is done.

const LOOK_MS = 50;
const TRIES = 20;

/** Gives the focus to what `to` finds, once it is nowhere. Answers how to stop looking. */
export function whenFocusIsLost(to: () => HTMLElement | null | undefined): () => void {
  let tries = 0;
  let timer: ReturnType<typeof setTimeout> | undefined;
  // Twice in a row nowhere: a closing dialog gives the focus back a moment after it is gone.
  let lost = false;
  const look = () => {
    const nowhere = document.activeElement === null || document.activeElement === document.body;
    if (nowhere && lost) return void to()?.focus();
    lost = nowhere;
    if (tries++ < TRIES) timer = setTimeout(look, LOOK_MS);
  };
  look();
  return () => clearTimeout(timer);
}
