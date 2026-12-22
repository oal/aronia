import { notFound, redirect } from "@tanstack/react-router";
import { AroniaError, createClient, isAroniaError, isRestrictedError } from "@aronia-cms/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

// Start writes an error a loader throws into the page's HTML, so what a failed read throws never names the CMS's address.
const state = vi.hoisted(() => ({ development: false, cookie: undefined as string | undefined, status: 200 }));
vi.mock("@aronia-cms/client", async (importOriginal) => ({ ...(await importOriginal<object>()), isDevelopment: () => state.development }));
vi.mock("@tanstack/react-start/server", () => ({
  getRequest: () => new Request("https://www.example.com/"),
  getRequestHeader: (name: string) => (name === "cookie" ? state.cookie : undefined),
  getRequestUrl: () => new URL("https://www.example.com/"),
  getResponseHeader: () => undefined,
  setResponseHeader: () => undefined,
  setResponseStatus: (code: number) => void (state.status = code),
}));
const { loadPage, withRequest } = await import("../src/server.js");

const host = "cms.internal.example.com";
const baseUrl = `http://${host}:5999`;

/** What Node's fetch throws when nothing listens. */
const refused = () => new TypeError("fetch failed", { cause: new Error(`connect ECONNREFUSED ${host}:5999`) });
const unreachable: typeof fetch = () => Promise.reject(refused());
const answers = (status: number, body: object | string): typeof fetch => async () =>
  new Response(typeof body === "string" ? body : JSON.stringify(body), { status, headers: { "content-type": "application/problem+json" } });

const load = (fetch: typeof globalThis.fetch) =>
  loadPage(createClient({ baseUrl, site: "main", fetch, retries: 0 }), "/", { baseUrl, fetch }).then(() => expect.unreachable(), (error: unknown) => error);
const throwing = (error: unknown) =>
  withRequest(createClient({ baseUrl, site: "main", fetch: unreachable }), () => Promise.reject(error), { baseUrl }).then(() => expect.unreachable(), (e: unknown) => e);

/** Every string reachable from a value: own properties (message, stack and cause included) and the prototype's name. */
function textOf(value: unknown, seen = new Set<unknown>()): string {
  if (typeof value !== "object" || value === null) return String(value);
  if (seen.has(value)) return "";
  seen.add(value);
  return [...(value instanceof Error ? [String(value)] : []), ...Reflect.ownKeys(value).map((key) => `${String(key)}: ${textOf(Reflect.get(value, key), seen)}`)].join("\n");
}

describe("an error a page's read throws", () => {
  const log = vi.spyOn(console, "error");

  beforeEach(() => {
    Object.assign(state, { development: false, cookie: undefined, status: 200 });
    vi.spyOn(console, "warn").mockImplementation(() => undefined);
    log.mockReset().mockImplementation(() => undefined);
  });
  afterEach(() => vi.mocked(console.warn).mockReset());

  it.each([
    ["an unreachable CMS", unreachable, { status: 0, code: "unavailable", reason: "unreachable" }],
    ["a 500 that isn't JSON", answers(500, `<h1>${baseUrl} failed</h1>`), { status: 500, code: "internal", reason: null }],
    ["a 200 that isn't JSON", answers(200, "<h1>Hello</h1>"), { status: 200, code: "internal", reason: "badResponse" }],
    [
      "a problem",
      answers(503, {
        title: `${host} is down`,
        code: "unavailable",
        reason: "databaseUnavailable",
        detail: `${baseUrl}/api is down`,
        hint: `Look at ${baseUrl}`,
        fix: { operation: "x", input: { url: baseUrl } },
        errors: [{ pointer: "/", code: "x", message: baseUrl }],
        instance: baseUrl,
        upstream: baseUrl,
        traceId: "trace-1",
      }),
      { status: 503, code: "unavailable", reason: "databaseUnavailable", traceId: "trace-1" },
    ],
  ])("keeps the status, code and reason of %s, not the address, and logs the original", async (_, fetch, kept) => {
    const error = await load(fetch);
    expect(textOf(error)).not.toContain(host);
    expect(isAroniaError(error, kept.code as "unavailable")).toBe(true);
    expect(error).toMatchObject(kept);
    expect(log).toHaveBeenCalledTimes(1);
    const original = log.mock.calls[0]!.at(-1);
    expect(original).toBeInstanceOf(AroniaError);
    expect(original).not.toBe(error);
    expect(original).toMatchObject(kept);
  });

  it("holds for the preview check, whose fetch fails as it is", async () => {
    state.cookie = "aronia_preview=arp_abcdefghijklmnop";
    const error = await load(unreachable);
    expect(error).toBeInstanceOf(Error);
    expect(textOf(error)).not.toContain(host);
    expect(textOf(log.mock.calls[0]!.at(-1))).toContain(host);
    expect(await load(answers(500, { detail: baseUrl, code: "internal", reason: "x" }))).toMatchObject({ status: 500, code: "internal", reason: "x", detail: null });
  });

  it("holds for a failed fetch and an error naming the host in the app's own reads; its other errors pass as they are", async () => {
    for (const named of [refused(), new Error(`GET ${baseUrl}/x failed`), new Error(`getaddrinfo ENOTFOUND ${host}`)]) expect(textOf(await throwing(named))).not.toContain(host);
    expect(log).toHaveBeenCalledTimes(3);
    for (const own of [new Error("template failed"), new Error(`my${host} is another name`), new RangeError("no such page"), redirect({ href: "/" }), notFound(), "text"]) expect(await throwing(own)).toBe(own);
    expect(log).toHaveBeenCalledTimes(3);
  });

  it.each([
    [400, "usage", "badCursor"],
    [404, "not_found", "entry"],
  ])("replaces a %i a visitor's address can cause too, with one line in the log", async (status, code, reason) => {
    const error = await throwing(new AroniaError({ title: "Refused", status, code: code as "usage", reason, detail: `${baseUrl} says no`, hint: null, fix: null, errors: [] }));
    expect(textOf(error)).not.toContain(host);
    expect(error).toMatchObject({ status, code, reason });
    expect(log).not.toHaveBeenCalled();
    expect(vi.mocked(console.warn).mock.calls).toEqual([[`Aronia: the CMS refused a read (${reason}): ${baseUrl} says no`]]);
  });

  it.each([
    [401, "unauthenticated", false],
    [403, "refused", true],
  ])("leaves a restricted page's %i as it is, unlogged", async (status, code, signedIn) => {
    const error = await load(answers(status, { title: "Restricted", detail: "What is at '/' is restricted.", code, reason: "restricted", visibility: [["members"]] }));
    expect(isRestrictedError(error)).toBe(true);
    expect(error).toMatchObject({ status, code, reason: "restricted", signedIn, visibility: [["members"]], message: "What is at '/' is restricted." });
    expect(state.status).toBe(status);
    expect(log).not.toHaveBeenCalled();
  });

  it("is the original in development, for the error page to show", async () => {
    state.development = true;
    expect(textOf(await load(unreachable))).toContain(host);
    expect(log).not.toHaveBeenCalled();
  });
});
