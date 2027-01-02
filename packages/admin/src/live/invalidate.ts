// Which queries to read again for what the live stream said. Pure: LiveProvider does the reading.
import { sameId } from "../model/review.js";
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

/** What changes one layer's draft in one language, and nothing else of the entry. */
const DRAFT_ONLY: ReadonlySet<string> = new Set([...DRAFT_SAVES, "entry.draftDiscarded", "entry.draftRebased"]);

/**
 * Whether an open form shows something this changed. A change to a draft is its own layer's and language's. Anything else (published,
 * taken off the site, moved, a language added) shows in every layer and language: without a draft of its own a form shows what is
 * published, and its header has the entry's state and languages.
 */
export function touchesForm(hint: LiveHint, form: { entry: string; locale: string | null; changeset: string | null }): boolean {
  if (hint.kind !== "change" || !sameId(hint.entry, form.entry)) return false;
  return !DRAFT_ONLY.has(hint.type) || (sameId(hint.changeset, form.changeset) && (hint.locale === null || form.locale === null || hint.locale === form.locale));
}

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
        // Whether the text a comment is about is still there.
        add(soon, "comments");
      } else if (hint.type.startsWith("entry.") || hint.type.startsWith("changeset.")) {
        changed.add(hint.changeset);
        if (hint.entry !== null) add(now, "history", hint.entry);
        // Publishing or abandoning a changeset settles the comments fixed in it, and a deleted entry takes its own along.
        add(now, "comments");
      } else if (hint.type.startsWith("comment.")) add(now, "comments");
    }
  }
  return { all, changed: [...changed], now: [...now.values()], soon: [...soon.values()] };
}
