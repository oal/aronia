// A write that changed other languages of an entry (a matched list's items carried by the core) tells the admin's
// other tabs and previews about the entry, so a tab showing one of those languages reads it again. It names the
// entry, the layer and the languages; nothing here decides what changed.
export interface LanguagesChanged {
  entry: string;
  changeset: string | null;
  locales: readonly string[];
  /** The tab that announced it: a tab ignores its own announcement. */
  tab?: string | null;
}

const CHANNEL = "aronia-admin-entry-languages";
const EVENT = "aronia:languages-changed";
/** This tab's id, for leaving out its own announcements. */
const TAB_ID = typeof crypto !== "undefined" && typeof crypto.randomUUID === "function" ? crypto.randomUUID() : `tab-${Date.now()}-${Math.random().toString(16).slice(2)}`;

interface ReadChange {
  entry: string;
  changeset: string | null;
  locales: string[];
  tab: string | null;
}

function readChange(value: unknown): ReadChange | null {
  if (typeof value !== "object" || value === null) return null;
  const raw = value as { entry?: unknown; changeset?: unknown; locales?: unknown; tab?: unknown };
  if (typeof raw.entry !== "string") return null;
  if (raw.changeset !== null && typeof raw.changeset !== "string") return null;
  if (!Array.isArray(raw.locales) || !raw.locales.every((locale) => typeof locale === "string")) return null;
  return {
    entry: raw.entry,
    changeset: raw.changeset,
    locales: raw.locales as string[],
    tab: typeof raw.tab === "string" ? raw.tab : null,
  };
}

/** Tells the other tabs which languages of an entry a write changed; this page already has its answer. */
export function announceLanguagesChanged(change: LanguagesChanged): void {
  if (change.locales.length === 0) return;
  try {
    const channel = typeof BroadcastChannel === "function" ? new BroadcastChannel(CHANNEL) : null;
    channel?.postMessage({ ...change, tab: TAB_ID });
    channel?.close();
  } catch {
    // Without BroadcastChannel the other tabs still read again when their draft is next read.
  }
}

/** Delivers a change to this page's listeners, as a message from another tab does (for tests). */
export function receiveLanguagesChanged(change: LanguagesChanged): void {
  window.dispatchEvent(new CustomEvent<LanguagesChanged>(EVENT, { detail: { ...change, tab: change.tab ?? "another-tab" } }));
}

/** Listens for another tab's announcement. Returns the way to stop. */
export function onLanguagesChanged(handler: (change: LanguagesChanged) => void): () => void {
  const onEvent = (event: Event) => {
    const change = readChange((event as CustomEvent<unknown>).detail);
    if (change !== null && change.tab !== TAB_ID) handler(change);
  };
  window.addEventListener(EVENT, onEvent);
  let channel: BroadcastChannel | null = null;
  try {
    if (typeof BroadcastChannel === "function") {
      channel = new BroadcastChannel(CHANNEL);
      channel.onmessage = (event: MessageEvent<unknown>) => {
        const change = readChange(event.data);
        if (change !== null && change.tab !== TAB_ID) handler(change);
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
