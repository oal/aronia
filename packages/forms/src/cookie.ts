// The sent cookie and the query parameter of the page after a 303 (docs/spec/14-forms.md#the-page-cache-and-the-message).
// The cookie names only the form and its place on the page, lasts a minute and never holds a message or an answer.

/** The cookie that tells a page a form was sent: its value is `<formId>:<instance>`. */
export const SENT_COOKIE = "aronia_form_sent";
export const SENT_COOKIE_MAX_AGE = 60;
/** The query parameter on the page a sent form goes back to: a new random value per post. */
export const SENT_QUERY = "aronia_form";

/** The cookie's value for a form and its place on the page. */
export function sentCookieValue(formId: string, instance: string | number = 0): string {
  return `${formId}:${normalizeInstance(instance)}`;
}

/** The Set-Cookie header for a sent form. Secure when the site is on HTTPS. */
export function sentCookieHeader(formId: string, instance: string | number = 0, secure = false): string {
  return `${SENT_COOKIE}=${sentCookieValue(formId, instance)}; Max-Age=${SENT_COOKIE_MAX_AGE}; Path=/; HttpOnly; SameSite=Lax${secure ? "; Secure" : ""}`;
}

/** The cookies of a Cookie header, by name (the last of a name wins, as a browser sends them oldest first). */
export function cookiesOf(header: string | null | undefined): Map<string, string> {
  const cookies = new Map<string, string>();
  for (const part of (header ?? "").split(";")) {
    const eq = part.indexOf("=");
    if (eq <= 0) continue;
    const name = part.slice(0, eq).trim();
    let value = part.slice(eq + 1).trim();
    try {
      value = decodeURIComponent(value);
    } catch {
      // Not percent-encoded: keep it as it is.
    }
    cookies.set(name, value);
  }
  return cookies;
}

/** Whether the request carries the sent cookie at all. */
export function hasSentCookie(cookieHeader: string | null | undefined): boolean {
  return cookiesOf(cookieHeader).has(SENT_COOKIE);
}

/** Whether the request's sent cookie names this form and this copy of it. */
export function sentCookieMatches(cookieHeader: string | null | undefined, formId: string, instance: string | number = 0): boolean {
  return cookiesOf(cookieHeader).get(SENT_COOKIE) === sentCookieValue(formId, instance);
}

/** Whether the address carries the form's query parameter. */
export function hasSentQuery(search: string | URLSearchParams | URL | null | undefined): boolean {
  if (search === null || search === undefined) return false;
  if (search instanceof URL) return search.searchParams.has(SENT_QUERY);
  if (search instanceof URLSearchParams) return search.has(SENT_QUERY);
  return new URLSearchParams(search.startsWith("?") ? search.slice(1) : search).has(SENT_QUERY);
}

/** Whether a request must not be answered from the page cache: it has the sent cookie or the form's query parameter. */
export function bypassesFormCache(cookieHeader: string | null | undefined, search: string | URLSearchParams | URL | null | undefined): boolean {
  return hasSentCookie(cookieHeader) || hasSentQuery(search);
}

/**
 * Whether the sent message is shown: the request has both the sent cookie of this form and its copy and the
 * `aronia_form` query parameter. The message is never taken from the address alone.
 */
export function showsSentMessage(cookieHeader: string | null | undefined, search: string | URLSearchParams | URL | null | undefined, formId: string, instance: string | number = 0): boolean {
  return hasSentQuery(search) && sentCookieMatches(cookieHeader, formId, instance);
}

/** Normalizes an instance as the posted body does: absent or empty is `0`, else one to three digits without leading zeroes. */
export function normalizeInstance(instance: string | number | null | undefined): string {
  if (instance === null || instance === undefined || instance === "") return "0";
  const text = String(instance);
  if (!/^\d{1,3}$/.test(text)) return "0";
  return String(Number(text));
}

/** A fresh value for the `aronia_form` query parameter: 32 lowercase hex characters. */
export function newSentQueryValue(): string {
  const bytes = new Uint8Array(16);
  if (globalThis.crypto !== undefined && typeof globalThis.crypto.getRandomValues === "function") globalThis.crypto.getRandomValues(bytes);
  else for (let i = 0; i < bytes.length; i++) bytes[i] = Math.floor(Math.random() * 256);
  return Array.from(bytes, (b) => b.toString(16).padStart(2, "0")).join("");
}
