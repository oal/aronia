// A write that changed other languages of an entry (a matched list's items carried by the core) tells the admin's
// other tabs and previews about the entry, so a tab showing one of those languages reads it again. It names the
// entry, the layer and the languages; nothing here decides what changed.
export interface LanguagesChanged {
  entry: string;
  changeset: string | null;
  locales: readonly string[];
}

const CHANNEL = "aronia-admin-entry-languages";
const EVENT = "aronia:languages-changed";

function readChange(value: unknown): LanguagesChanged | null {
  if (typeof value !== "object" || value === null) return null;
  const raw = value as { entry?: unknown; changeset?: unknown; locales?: unknown };
  if (typeof raw.entry !== "string") return null;
  if (raw.changeset !== null && typeof raw.changeset !== "string") return null;
  if (!Array.isArray(raw.locales) || !raw.locales.every((locale) => typeof locale === "string")) return null;
  return { entry: raw.entry, changeset: raw.changeset, locales: raw.locales as string[] };
}

/** Tells the other tabs which languages of an entry a write changed; this page already has its answer. */
export function announceLanguagesChanged(change: LanguagesChanged): void {
  if (change.locales.length === 0) return;
  try {
    const channel = typeof BroadcastChannel === "function" ? new BroadcastChannel(CHANNEL) : null;
    channel?.postMessage(change);
    channel?.close();
  } catch {
    // Without BroadcastChannel the other tabs still read again when their draft is next read.
  }
}

/** Delivers a change to this page's listeners, as a message from another tab does (for tests). */
export function receiveLanguagesChanged(change: LanguagesChanged): void {
  window.dispatchEvent(new CustomEvent<LanguagesChanged>(EVENT, { detail: change }));
}

/** Listens for another tab's or this page's announcement. Returns the way to stop. */
export function onLanguagesChanged(handler: (change: LanguagesChanged) => void): () => void {
  const onEvent = (event: Event) => {
    const change = readChange((event as CustomEvent<unknown>).detail);
    if (change !== null) handler(change);
  };
  window.addEventListener(EVENT, onEvent);
  let channel: BroadcastChannel | null = null;
  try {
    if (typeof BroadcastChannel === "function") {
      channel = new BroadcastChannel(CHANNEL);
      channel.onmessage = (event: MessageEvent<unknown>) => {
        const change = readChange(event.data);
        if (change !== null) handler(change);
      };
    }
  } catch {
    channel = null;
  }
  return () => {
    window.removeEventListener(EVENT, onEvent);
    channel?.close();
  };
}
