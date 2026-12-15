// An editor session handed from one page of the admin to the next (docs/spec/13-admin.md#full-screen-m22-a): an edit made on
// the page in the full-screen preview that couldn't be saved goes on in the entry editor, held or in conflict as it was,
// so it is resolved there with what the editor has for it. It waits in memory, by entry, locale and layer, until the
// form of that part opens and takes it; nothing is lost on the way, so leaving the preview for it asks nothing. One the
// editor can't take after all (the entry couldn't be read, or the form opened in another layer) is shown there as text
// to copy or discard (`WaitingNotice`), and is gone once the person leaves.
import type { OpenForm } from "./leave.js";
import type { EditorSession, EditorTarget } from "./session.js";

const waiting = new Map<string, OpenForm>();

/** The part a session edits: an entry, its locale and the layer. There is one open session for each. */
export function partKey(target: EditorTarget): string {
  return `${target.entry}|${target.locale ?? ""}|${target.changeset ?? ""}`;
}

/** Leaves a session, with what it holds, for the next form of its part. Its giver no longer closes it. */
export function handOver(form: OpenForm): void {
  waiting.set(partKey(form.session.target), form);
}

/** The session waiting for a part, or null. It waits until it is `received`, so reading it twice is harmless. */
export function handedOver(target: EditorTarget): EditorSession | null {
  return waiting.get(partKey(target))?.session ?? null;
}

/** Whether a session waits to be taken. */
export function isWaiting(session: EditorSession): boolean {
  return waiting.get(partKey(session.target))?.session === session;
}

/** The form took its session: it is the form's to close now. Returns whether it was handed over. */
export function received(session: EditorSession): boolean {
  return isWaiting(session) && waiting.delete(partKey(session.target));
}

/** What waits for an entry in a part other than the one its form opened in (`open`; null when no form opened). */
export function waitingFor(entry: string, open: EditorTarget | null): OpenForm[] {
  return [...waiting.values()].filter(({ session }) => session.target.entry === entry && (open === null || partKey(session.target) !== partKey(open)));
}

/** The person let go of a session no form took: what it holds goes, and nothing more is sent. */
export function letGo(session: EditorSession): void {
  if (received(session)) session.abandon();
}
