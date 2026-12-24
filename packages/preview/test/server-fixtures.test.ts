import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { addressLocale, exitPreview, enterPreview, bootstrapScript, isSameOriginPost, normalizeOrigin, previewSlotFrom, previewTokenOfRequest, readsPreviewSelector, redirectOfRequest, requestedPreviewLocale, requestedPreviewSlot, safeRedirectPath, type RequestSite } from "../src/server.js";

// The rules of preview's server half, which Aronia.Razor has in C# too: both run tests/fixtures/preview/cases.json
// (FixtureTests in tests/Aronia.Razor.Tests).
interface Cases {
  bootstrapScript: { secure: string; insecure: string };
  origins: { value: string; origin: string | null }[];
  redirectPaths: { value: string; path: string }[];
  requests: { name: string; url: string; headers: Record<string, string>; slot: string | null; locale: string | null; slotRead: string | null; token: string | null }[];
  posts: { name: string; url: string; headers: Record<string, string>; sameOrigin: boolean }[];
  enter: { name: string; cookies: string | null; form: Record<string, string>; hostAdmin: string | null; expiresAt: string | null; secure: boolean; location: string; setCookies: string[] }[];
  exit: { query: string; fetchSite: string | null; secure: boolean; location: string | null; setCookies: string[] }[];
  redirects: { name: string; location: string; redirectLocale: string | null; locale: string | null; preview: boolean; origins: Record<string, string>; to: string }[];
  addressLocales: { name: string; site: RequestSite; url: string; path: string; headers: Record<string, string>; preview: boolean; locale: string | null }[];
}

const cases = JSON.parse(readFileSync(new URL("../../../tests/fixtures/preview/cases.json", import.meta.url), "utf8")) as Cases;

describe("preview's shared cases", () => {
  it("writes the same bootstrap script", () => {
    expect(bootstrapScript()).toBe(cases.bootstrapScript.secure);
    expect(bootstrapScript(undefined, false)).toBe(cases.bootstrapScript.insecure);
  });
  it.each(cases.origins)("reads the origin $value", ({ value, origin }) => expect(normalizeOrigin(value)).toBe(origin));
  it.each(cases.redirectPaths)("redirects to $value as $path", ({ value, path }) => expect(safeRedirectPath(value)).toBe(path));
  it.each(cases.requests)("reads a request: $name", ({ url, headers, slot, locale, slotRead, token }) => {
    const request = { url, headers: new Headers(headers) } as unknown as Request;
    expect(requestedPreviewSlot(request)).toBe(slot);
    expect(requestedPreviewLocale(request)).toBe(locale);
    expect(previewSlotFrom(headers["Cookie"], requestedPreviewSlot(request), readsPreviewSelector(request))).toBe(slotRead);
    expect(previewTokenOfRequest(request)).toBe(token);
  });
  it.each(cases.posts)("takes a post only from its own site: $name", ({ url, headers, sameOrigin }) =>
    expect(isSameOriginPost({ url, headers: new Headers(headers) } as unknown as Request)).toBe(sameOrigin));
  it.each(cases.enter)("enters: $name", async ({ cookies, form, hostAdmin, expiresAt, secure, location, setCookies }) => {
    const session = { kind: "preview", site: "main", changesets: [], shared: true, expiresAt, adminOrigin: hostAdmin };
    const request = new Request("https://www.example.com/__aronia/preview", { method: "POST", body: new URLSearchParams(form) });
    // Node's Request drops Cookie, which a browser's script may not set either.
    Object.defineProperty(request, "headers", { value: new Headers({ "Content-Type": "application/x-www-form-urlencoded" }) });
    const get = request.headers.get.bind(request.headers);
    request.headers.get = (name) => (name.toLowerCase() === "cookie" ? cookies : get(name));
    const response = await enterPreview(request, { baseUrl: "https://cms.example.com", secureCookie: secure, fetch: () => Promise.resolve(Response.json(session)) });
    expect(response.status).toBe(303);
    expect(response.headers.get("location")).toBe(location);
    expect(response.headers.getSetCookie()).toEqual(setCookies);
  });
  it.each(cases.exit)("exits: $query ($fetchSite)", ({ query, fetchSite, secure, location, setCookies }) => {
    const request = { url: `https://www.example.com/__aronia/preview/exit${query}`, headers: new Headers(fetchSite ? { "sec-fetch-site": fetchSite } : {}) } as unknown as Request;
    const response = exitPreview(request, { secureCookie: secure });
    expect(response.status).toBe(location === null ? 403 : 303);
    expect(response.headers.get("location")).toBe(location);
    expect(response.headers.getSetCookie()).toEqual(setCookies);
  });
  it.each(cases.redirects)("redirects a page: $name", ({ location, redirectLocale, locale, preview, origins, to }) =>
    expect(redirectOfRequest({ location, ...(redirectLocale ? { locale: redirectLocale } : {}) }, { origin: null, origins }, locale ?? undefined, preview)).toBe(to));
  it.each(cases.addressLocales)("reads the address's locale: $name", ({ site, url, path, headers, preview, locale }) =>
    expect(addressLocale(site, { url, headers: new Headers(headers) }, { path, preview })).toBe(locale));
});
