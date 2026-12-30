import { useState } from "react";
import type { Choice, EditorSession } from "./session.js";

/** Deciding a conflict, which may first put a text in the history: whether it is under way, and why it couldn't. */
export function useChoice(session: EditorSession): { busy: boolean; error: unknown; choose: (path: string, choice: Choice) => void } {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const choose = (path: string, choice: Choice) => {
    setBusy(true);
    setError(null);
    session
      .choose(path, choice)
      .catch((err: unknown) => setError(err))
      .finally(() => setBusy(false));
  };
  return { busy, error, choose };
}
