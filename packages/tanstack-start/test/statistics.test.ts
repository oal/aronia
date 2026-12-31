// The statistics' part of the handler (docs/spec/10-platform.md#statistics): the collect endpoint, bots' fetches of cached pages too,
// and a page's entry header that never leaves.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createClient, createTagCache, ENTRY_HEADER, type Entry, type TagCache } from "@aronia-cms/client";

const headers = new Map<string, string>();
let cookie: string | undefined;
vi.mock("@tanstack/react-start/server", () => ({
  getRequest: () => new Request("https://www.example.com/"),
  getRequestHeader: (name: string) => (name === "cookie" ? cookie : undefined),
  getRequestUrl: () => new URL("https://www.example.com/"),
  getResponseHeader: (name: string) => headers.get(name),
  setResponseHeader: (name: string, value: string) => void headers.set(name, value),
  setResponseStatus: () => {},
}));
const { aroniaHandler, loadPage } = await import("../src/server.js");

interface Schema {
  types: { landingPage: Entry<"landingPage", { heading: string }> };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" } };
}

const id = "0195f0e0-0000-7000-8000-000000000001";
const gptBot = "Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko); compatible; GPTBot/1.4; +https://openai.com/gptbot";
const firefox = "Mozilla/5.0 (X11; Linux x86_64; rv:148.0) Gecko/20100101 Firefox/148.0";
const token = "arp_abcdefghijklmnop";
const problem = (status: number, code: string, reason: string) => Response.json({ code, reason, title: code, status, ...(reason === "restricted" ? { visibility: [["members"]] } : {}) }, { status });

const cms: typeof fetch = async (input) => {
  const url = new URL(new Request(input).url);
  if (url.pathname.endsWith("/preview")) return Response.json({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null });
  if (url.pathname.endsWith("/sites/main")) {
    return Response.json({ id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: "https://www.example.com", origins: { en: "https://www.example.com" }, indexable: true, meta: { cacheTags: [] } });
  }
  switch (url.searchParams.get("path")) {
    case "/":
      return Response.json({ kind: "entry", entry: { id, type: "landingPage", locale: "en", sys: { site: "main", title: "Home", url: "/", alternates: {} }, fields: { heading: "Home" } }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [], meta: { cacheTags: [`e:${id}`] } });
    case "/old":
      return Response.json({ kind: "redirect", location: "/", status: 301, meta: { cacheTags: ["r:main:en"] } });
    case "/members":
      return problem(401, "unauthenticated", "restricted");
    default:
      return problem(404, "not_found", "route");
  }
};
const client = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms });

/** The app as Start renders it: the page with every header its loader set, or the status its failure becomes. */
async function app(request: Request): Promise<Response> {
  headers.clear();
  cookie = request.headers.get("cookie") ?? undefined;
  const url = new URL(request.url);
  const json = url.pathname.startsWith("/_serverFn");
  let status = 200;
  try {
    await loadPage(client, json ? "/" : url.pathname, { baseUrl: "https://cms.example.com", fetch: cms });
  } catch (error) {
    const thrown = error as { isNotFound?: boolean; options?: { statusCode: number }; status?: number };
    status = thrown.isNotFound ? 404 : (thrown.options?.statusCode ?? thrown.status ?? 500);
  }
  if (url.searchParams.has("fails")) status = 500;
  return new Response(request.method === "HEAD" ? null : "page", { status, headers: { ...Object.fromEntries(headers), "content-type": json ? "application/json" : "text/html" } });
}

let sent: Record<string, unknown>[];
let authorization: string | null;
beforeEach(() => {
  sent = [];
  vi.useFakeTimers({ toFake: ["Date", "performance"] });
  vi.stubEnv("ARONIA_STATISTICS_TOKEN", "ars_secret");
  vi.stubGlobal("fetch", async (input: string, init: RequestInit) => {
    const request = new Request(input, init);
    if (!request.url.startsWith("https://cms.example.com/api/authoring/v1/statistics/collect")) return cms(input, init);
    authorization = request.headers.get("authorization");
    sent.push(...((await request.json()) as { events: Record<string, unknown>[] }).events);
    return new Response(null, { status: 204 });
  });
});
afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllEnvs();
  vi.unstubAllGlobals();
});

type Handler = ReturnType<typeof aroniaHandler>;
const ask = async (handler: Handler, path: string, init: RequestInit & { agent?: string } = {}) => {
  const request = new Request(`https://www.example.com${path}`, { ...init, headers: { "user-agent": init.agent ?? gptBot, ...(init.headers as Record<string, string>) } });
  const response = await handler(request, app);
  expect(response.headers.has(ENTRY_HEADER), `${init.method ?? "GET"} ${path}`).toBe(false);
  return response;
};
/** Has the handler send what waits: ten seconds later, at the next event. */
async function sendWaiting(handler: Handler) {
  await ask(handler, "/last");
  vi.advanceTimersByTime(10_000);
  await ask(handler, "/last");
  await vi.waitFor(() => expect(sent.at(-1)).toMatchObject({ path: "/last" }));
  return sent.splice(0).filter((event) => event["path"] !== "/last");
}
const fetched = { type: "fetch", site: "main", host: "www.example.com", userAgent: gptBot };

describe.each<[string, () => TagCache | null]>([["without a page cache", () => null], ["with a page cache", () => createTagCache()]])("the handler %s", (_, cache) => {
  const make = (options = {}) => aroniaHandler({ baseUrl: "https://cms.example.com", cache: cache(), ...options });

  it("counts a bot's fetches, the second from the cache too, and strips the header from every answer", async () => {
    const handler = make();
    const first = await ask(handler, "/");
    expect(headers.get(ENTRY_HEADER)).toBe(`${id};en`);
    const second = await ask(handler, "/");
    if (first.headers.get("X-Aronia-Cache")) expect(second.headers.get("X-Aronia-Cache")).toBe("hit");
    expect((await ask(handler, "/gone")).status).toBe(404);
    expect(await sendWaiting(handler)).toEqual([{ ...fetched, entry: id, locale: "en" }, { ...fetched, entry: id, locale: "en" }, { ...fetched, path: "/gone" }]);
    expect(authorization).toBe("Bearer ars_secret");
  });

  it("takes an error out of shared caches though its reads made the page public, and leaves a redirect and a not-found as they were", async () => {
    const handler = make();
    const caching = async (path: string) => (await ask(handler, path)).headers.get("Cache-Control");
    expect(await caching("/?fails")).toBe("no-store");
    expect(await caching("/")).toContain("s-maxage");
    expect(await caching("/old")).toContain("s-maxage");
    expect(await caching("/gone")).toContain("s-maxage");
    expect(await caching("/members")).toBe("private, no-store");
  });

  it("counts no person, HEAD, prefetch, preview, redirect, refusal, error or navigation's data", async () => {
    const handler = make();
    await ask(handler, "/", { agent: firefox });
    await ask(handler, "/", { method: "HEAD" });
    await ask(handler, "/", { headers: { "sec-purpose": "prefetch" } });
    await ask(handler, "/", { headers: { cookie: `aronia_preview=${token}` } });
    expect((await ask(handler, "/old")).status).toBe(301);
    expect((await ask(handler, "/members")).status).toBe(401);
    expect((await ask(handler, "/?fails")).status).toBe(500);
    await ask(handler, "/_serverFn/page");
    expect(await sendWaiting(handler)).toEqual([]);
  });

  it("takes the browser's events at /__aronia/collect, before the app and the cache", async () => {
    const handler = make();
    const post = (init: RequestInit = {}) => ask(handler, "/__aronia/collect", { method: "POST", agent: firefox, body: '{"type":"missing","path":"/x"}', ...init, headers: { "content-type": "application/json", "sec-fetch-site": "same-origin", ...(init.headers as Record<string, string>) } });
    expect((await post()).status).toBe(204);
    expect((await post({ headers: { cookie: `aronia_preview=${token}` } })).status).toBe(204);
    expect((await post({ headers: { "sec-fetch-site": "cross-site" } })).status).toBe(403);
    expect((await ask(handler, "/__aronia/collect")).status).toBe(405);
    await vi.waitFor(async () => expect(await sendWaiting(handler)).toEqual([{ type: "missing", path: "/x", site: null, host: "www.example.com" }]));
  });

  it("leaves it all out with statistics: false, header and route too", async () => {
    const handler = make({ statistics: false });
    await ask(handler, "/");
    await ask(handler, "/");
    expect((await ask(handler, "/__aronia/collect", { method: "POST", body: "{}" })).status).toBe(404);
    vi.advanceTimersByTime(60_000);
    await ask(handler, "/");
    expect(sent).toEqual([]);
  });

  it("sends nothing without a token", async () => {
    vi.stubEnv("ARONIA_STATISTICS_TOKEN", "");
    const handler = make();
    await ask(handler, "/");
    vi.advanceTimersByTime(60_000);
    await ask(handler, "/");
    await new Promise((resolve) => setTimeout(resolve, 5));
    expect(sent).toEqual([]);
  });

  it("answers as fast and as well while the CMS hangs or fails", async () => {
    for (const answer of [() => new Promise<Response>(() => {}), () => Promise.reject(new Error("down")), async () => new Response("no", { status: 401 })]) {
      const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
      vi.stubGlobal("fetch", (input: string, init: RequestInit) => (String(input).includes("/statistics/collect") ? answer() : cms(input, init)));
      const handler = make();
      const before = performance.now();
      for (let i = 0; i < 150; i++) expect((await ask(handler, "/")).status).toBe(200);
      expect(performance.now() - before).toBeLessThan(1500);
      expect(JSON.stringify(warn.mock.calls)).not.toContain("ars_");
      warn.mockRestore();
    }
  });
});
