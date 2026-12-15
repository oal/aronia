// An editor session handed from one page of the admin to the next (docs/spec/13-admin.md#full-screen-m22-a): an edit made on
// the page in the full-screen preview that couldn't be saved goes on in the entry editor, held or in conflict as it was,
// so it is resolved there with what the editor has for it. It waits in memory, by entry, locale and layer, until the
// form of that part opens and takes it; nothing is lost on the way, so leaving the preview for it asks nothing. One that
// isn't taken (the editor couldn't read the entry) waits for the next form, or preview, of the same part.
import type { EditorSession, EditorTarget } from "./session.js";

const waiting = new Map<string, EditorSession>();

/** The part a session edits: an entry, its locale and the layer. There is one open session for each. */
export function partKey(target: EditorTarget): string {
  return `${target.entry}|${target.locale ?? ""}|${target.changeset ?? ""}`;
}

/** Leaves a session, with what it holds, for the next form of its part. Its giver no longer closes it. */
export function handOver(session: EditorSession): void {
  waiting.set(partKey(session.target), session);
}

/** The session waiting for a part, or null. It waits until it is `received`, so reading it twice is harmless. */
export function handedOver(target: EditorTarget): EditorSession | null {
  return waiting.get(partKey(target)) ?? null;
}

/** Whether a session waits to be taken. */
export function isWaiting(session: EditorSession): boolean {
  return waiting.get(partKey(session.target)) === session;
}

/** The form took its session: it is the form's to close now. Returns whether it was handed over. */
export function received(session: EditorSession): boolean {
  return isWaiting(session) && waiting.delete(partKey(session.target));
}
