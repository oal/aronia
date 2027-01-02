// What is typed in a comment or a reply and not sent yet, kept in this tab for the person who typed it: a session that ends sends
// the page to sign in and back, and a reload drops what only the page held. Dropped when they sign out, or somebody else signs in.

const KEY = "aronia:comment-texts";

export function keepTyped(user: string | null, texts: ReadonlyMap<string, string>): void {
  if (user === null) return;
  try {
    if (texts.size === 0) sessionStorage.removeItem(KEY);
    else sessionStorage.setItem(KEY, JSON.stringify({ user, texts: [...texts] }));
  } catch {
    // Storage may be off or full: the text is still on the screen.
  }
}

export function readTyped(user: string | null): ReadonlyMap<string, string> {
  try {
    const kept = JSON.parse(sessionStorage.getItem(KEY) ?? "null") as { user?: unknown; texts?: unknown } | null;
    if (user === null || kept?.user !== user || !Array.isArray(kept.texts)) return new Map();
    return new Map(kept.texts.filter((pair): pair is [string, string] => Array.isArray(pair) && pair.length === 2 && pair.every((part) => typeof part === "string")));
  } catch {
    return new Map();
  }
}

export function forgetTyped(): void {
  try {
    sessionStorage.removeItem(KEY);
  } catch {
    // Without storage there is nothing to forget.
  }
}
