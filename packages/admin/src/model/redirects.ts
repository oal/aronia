// The Redirects view's words (docs/spec/13-admin.md#redirects): what the search box is asked, and how an address ends. What
// answers at an address, and which redirects there are, is the core's to say (redirects.check, redirects.list).
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";

export type RedirectItem = AuthoringResult<"redirects.list">["items"][number];
export type AddressCheck = AuthoringResult<"redirects.check">;
export type AddressStep = AddressCheck["steps"][number];

export const REDIRECT_STATUSES = ["301", "302", "307", "308", "410"] as const;
export type RedirectStatus = (typeof REDIRECT_STATUSES)[number];

/** Whether the search text reads as an address (a path or a full URL), which is looked up as well as searched for. */
export function readsAsAddress(text: string): boolean {
  return /^(\/|https?:\/\/[^/\s])/i.test(text.trim());
}

/**
 * Asks the core where an address leads. A full URL's host says its locale, so `locale` goes along only with a path, or
 * when the core can't tell: a host per locale, and no origins configured.
 */
export async function checkAddress(api: AuthoringClient, input: { site: string; address: string; changeset?: string }, locale: string | null | undefined): Promise<AddressCheck> {
  const named = locale ? { ...input, locale } : input;
  if (!isFullUrl(input.address)) return await api.call("redirects.check", named);
  try {
    return await api.call("redirects.check", input);
  } catch (error) {
    if (!locale || !isAroniaError(error) || error.reason !== "missingLocale") throw error;
    return await api.call("redirects.check", named);
  }
}

/** Whether an address is a full URL, whose host says which site it is on. */
export function isFullUrl(text: string): boolean {
  return /^https?:\/\//i.test(text.trim());
}

/** An address as a redirect's `from`: a full URL without its host, anything else as it was typed. A query or fragment stays, for the core to answer. */
export function pathOfAddress(text: string): string {
  const typed = text.trim();
  if (!isFullUrl(typed)) return typed;
  try {
    const url = new URL(typed);
    return url.pathname + url.search + url.hash;
  } catch {
    return typed;
  }
}

/** How many times a visitor is sent on. */
export function redirectsOn(check: AddressCheck): number {
  return check.steps.filter((s) => s.redirect?.location != null).length;
}

/**
 * A counted address as a redirect's `from`, which is read as written in a URL: the path is counted decoded, so a `?` or `#` in it
 * is a character, and a `%` too, but in one that couldn't be decoded, which is counted as it was asked for. A `*` is one too (a
 * redirect from `/a/*` would be from everything below), and white space at the end is encoded, or the field would lose it.
 */
export function writtenPath(path: string): string {
  let decoded = true;
  try {
    decodeURIComponent(path);
  } catch {
    decoded = false;
  }
  return (decoded ? path.replaceAll("%", "%25") : path).replaceAll("?", "%3F").replaceAll("#", "%23").replaceAll("*", "%2A").replace(/\s+$/u, encodeURIComponent);
}
