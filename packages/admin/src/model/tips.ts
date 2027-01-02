// The editor's tips a person has seen (docs/spec/13-admin.md#tips), kept in this browser per signed-in user
// (`aronia:tips:{user}`). They name no content, so signing out keeps them, as it keeps the panel's.

export type Tip = "edit" | "publish" | "request";

/** Every tip, the one that is shown first first. */
export const TIPS: readonly Tip[] = ["publish", "request", "edit"];

export const tipsKey = (user: string | null) => `aronia:tips:${user ?? "-"}`;

/** What the browser wouldn't keep, until the page loads again. */
const unkept = new Map<string, readonly Tip[]>();

/** The tips the person has seen (none the first time). */
export function readTips(user: string | null): readonly Tip[] {
  const here = unkept.get(tipsKey(user));
  if (here !== undefined) return here;
  try {
    const kept: unknown = JSON.parse(localStorage.getItem(tipsKey(user)) ?? "[]");
    return Array.isArray(kept) ? TIPS.filter((tip) => kept.includes(tip)) : [];
  } catch {
    return [];
  }
}

export function writeTips(user: string | null, seen: readonly Tip[]): void {
  try {
    localStorage.setItem(tipsKey(user), JSON.stringify(seen));
    unkept.delete(tipsKey(user));
  } catch {
    unkept.set(tipsKey(user), seen);
  }
}
