// The Redirects view's words (docs/spec/13-admin.md#redirects): what the search box is asked, and how an address ends. What
// answers at an address, and which redirects there are, is the core's to say (redirects.check, redirects.list).
import type { AuthoringResult } from "@aronia-cms/client/authoring";

export type RedirectItem = AuthoringResult<"redirects.list">["items"][number];
export type AddressCheck = AuthoringResult<"redirects.check">;
export type AddressStep = AddressCheck["steps"][number];

export const REDIRECT_STATUSES = ["301", "302", "307", "308"] as const;
export type RedirectStatus = (typeof REDIRECT_STATUSES)[number];

/** Whether the search text reads as an address (a path or a full URL), which is looked up as well as searched for. */
export function readsAsAddress(text: string): boolean {
  return /^(\/|https?:\/\/[^/\s])/i.test(text.trim());
}

/** The path of an address pasted as a full URL, as a redirect's `from` has it; anything else as it was typed. */
export function pathOfAddress(text: string): string {
  const typed = text.trim();
  if (!/^https?:\/\//i.test(typed)) return typed;
  try {
    return new URL(typed).pathname;
  } catch {
    return typed;
  }
}

/** How many times a visitor is sent on. */
export function redirectsOn(check: AddressCheck): number {
  return check.steps.filter((s) => s.redirect?.location != null).length;
}
