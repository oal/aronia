// Which queries to read again for what the live stream said. Pure: LiveProvider does the reading.
import type { LiveHint } from "./events.js";

export type Key = readonly string[];

export interface Stale {
  /** Everything on the screen: something was missed. */
  all: boolean;
  /** What a published change or a changeset's shows in, for these changesets (null: the shared draft), as after a change here (`refreshAfterChange`). */
  changed: readonly (string | null)[];
  /** Read again at once. */
  now: readonly Key[];
  /** Read again at most every few seconds: a colleague who types saves every second. */
  soon: readonly Key[];
}

/** A draft that was saved changes what its entry's own screens show; the lists show little of it. */
const DRAFT_SAVES: ReadonlySet<string> = new Set(["entry.draftSaved", "entry.checkpointSaved"]);

/** What is out of date after these hints. */
export function staleAfter(hints: readonly LiveHint[]): Stale {
  const changed = new Set<string | null>();
  const now = new Map<string, Key>();
  const soon = new Map<string, Key>();
  const add = (to: Map<string, Key>, ...key: Key) => to.set(key.join("|"), key);
  let all = false;
  for (const hint of hints) {
    if (hint.kind === "reset" || (hint.kind === "ready" && hint.changed)) all = true;
    else if (hint.kind === "presence" || hint.kind === "ready") add(now, "presence");
    else if (hint.kind === "change") {
      add(now, "events");
      if (DRAFT_SAVES.has(hint.type)) {
        if (hint.entry !== null) add(now, "history", hint.entry);
        if (hint.changeset !== null) add(now, "changeset", hint.changeset);
        add(soon, "entries");
        add(soon, "content");
      } else if (hint.type.startsWith("entry.") || hint.type.startsWith("changeset.")) {
        changed.add(hint.changeset);
        if (hint.entry !== null) add(now, "history", hint.entry);
      }
    }
  }
  return { all, changed: [...changed], now: [...now.values()], soon: [...soon.values()] };
}
