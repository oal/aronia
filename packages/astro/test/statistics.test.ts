// The statistics' part of the middleware (docs/spec/10-platform.md#statistics): the collect endpoint, bots' fetches of cached pages
// too, a missing page once though Astro renders it in two passes, and a page's entry header that never leaves.
import type { APIContext } from "astro";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createClient, createTagCache, ENTRY_HEADER, type Entry, type TagCache } from "@aronia-cms/client";
import { aroniaMiddleware, resolvePage, type AroniaLocals, type AroniaMiddlewareOptions } from "../src/index.js";

interface Schema {
  types: { landingPage: Entry<"landingPage", { heading: string }> };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" }; docs: { locales: "en" } };
}

const id = "0195f0e0-0000-7000-8000-000000000001";
const gptBot = "Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko); compatible; GPTBot/1.4; +https://openai.com/gptbot";
const firefox = "Mozilla/5.0 (X11; Linux x86_64; rv:148.0) Gecko/20100101 Firefox/148.0";
const token = "arp_abcdefghijklmnop";
const problem = (status: number, code: string, reason: string) => Response.json({ code, reason, title: code, status, ...(reason === "restricted" ? { visibility: [["members"]] } : {}) }, { status });
const site = (name: string, origin: string) => ({ id: name, locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin, origins: { en: origin }, indexable: true, meta: { cacheTags: [] } });
const sites = [site("main", "https://www.example.com"), site("docs", "https://docs.example.com")];

let sent: Record<string, unknown>[];
let collect: () => Promise<Response>;
let tagged: boolean;
const cms: typeof fetch = async (input, init) => {
  const request = new Request(input, init);
  const url = new URL(request.url);
  if (url.pathname === "/api/authoring/v1/statistics/collect") {
    sent.push(...((await request.json()) as { events: Record<string, unknown>[] }).events);
    return collect();
  }
  if (url.pathname.endsWith("/preview")) return Response.json({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null });
  if (url.pathname.endsWith("/sites")) return Response.json({ items: sites, meta: { cacheTags: [] } });
  const one = sites.find((s) => url.pathname.endsWith(`/sites/${s.id}`));
  if (one) return Response.json(one);
  switch (url.searchParams.get("path")) {
    case "/":
      return Response.json({ kind: "entry", entry: { id, type: "landingPage", locale: "en", sys: { site: "main", title: "Home", url: "/", alternates: {} }, fields: { heading: "Home" } }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [], meta: { cacheTags: tagged ? [`e:${id}`] : [] } });
    case "/old":
      return Response.json({ kind: "redirect", location: "/", status: 301, meta: { cacheTags: ["r:main:en"] } });
    case "/members":
      return problem(401, "unauthenticated", "restricted");
    default:
      return problem(404, "not_found", "route");
  }
};

type Middleware = ReturnType<typeof aroniaMiddleware>;
const run = async (middleware: Middleware, request: Request, page: (context: APIContext) => Promise<Response>, prerendered = false) => {
  const context = { request, url: new URL(request.url), locals: {}, isPrerendered: prerendered } as unknown as APIContext;
  const response = (await middleware(context, () => page(context))) as Response;
  expect(response.headers.has(ENTRY_HEADER), `${request.method} ${request.url}`).toBe(false);
  return response;
};

/** The site as Astro serves it: the catch-all, then for an empty 404 the 404 page, with the same request. */
async function ask(middleware: Middleware, path: string, init: RequestInit & { agent?: string; host?: string; prerendered404?: boolean } = {}) {
  const request = new Request(`https://${init.host ?? "www.example.com"}${path}`, { ...init, headers: { "user-agent": init.agent ?? gptBot, ...(init.headers as Record<string, string>) } });
  const html = (body: string, status = 200) => new Response(request.method === "HEAD" ? null : body, { status, headers: { "content-type": "text/html" } });
  const response = await run(middleware, request, async (context) => {
    const result = await resolvePage(context as unknown as { locals: { aronia?: AroniaLocals<Schema> }; url: URL; request: Request });
    if (result.kind === "restricted") return html("Sign in", 401);
    if (result.kind !== "page") return result.response;
    return html("page", new URL(request.url).searchParams.has("fails") ? 500 : 200);
  });
  if (response.status !== 404 || response.body !== null || init.prerendered404) return response;
  return run(middleware, request, async () => html("Not found", 404));
}

async function sendWaiting(middleware: Middleware) {
  await ask(middleware, "/last");
  vi.advanceTimersByTime(10_000);
  await ask(middleware, "/last");
  await vi.waitFor(() => expect(sent.at(-1)).toMatchObject({ path: "/last" }));
  return sent.splice(0).filter((event) => event["path"] !== "/last");
}
const fetched = { type: "fetch", site: "main", host: "www.example.com", userAgent: gptBot };

beforeEach(() => {
  sent = [];
  tagged = true;
  collect = async () => new Response(null, { status: 204 });
  vi.useFakeTimers({ toFake: ["Date", "performance"] });
  vi.stubEnv("ARONIA_STATISTICS_TOKEN", "ars_secret");
});
afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllEnvs();
});

describe.each<[string, () => TagCache | null]>([["without a page cache", () => null], ["with a page cache", () => createTagCache()]])("the middleware %s", (_, cache) => {
  const make = (options: AroniaMiddlewareOptions = {}, of: "main" | null = "main") =>
    aroniaMiddleware(createClient<Schema>({ baseUrl: "https://cms.example.com", fetch: cms, ...(of ? { site: of } : {}) } as never), { baseUrl: "https://cms.example.com", fetch: cms, cache: cache(), ...options });

  it("counts a bot's fetches, the second from the cache too, and strips the header from every answer", async () => {
    const middleware = make();
    const first = await ask(middleware, "/");
    const second = await ask(middleware, "/");
    if (first.headers.get("X-Aronia-Cache")) expect(second.headers.get("X-Aronia-Cache")).toBe("hit");
    expect(await sendWaiting(middleware)).toEqual([{ ...fetched, entry: id, locale: "en" }, { ...fetched, entry: id, locale: "en" }]);
  });

  it("counts a page without cache tags too", async () => {
    tagged = false;
    const middleware = make();
    await ask(middleware, "/");
    expect(await sendWaiting(middleware)).toEqual([{ ...fetched, entry: id, locale: "en" }]);
  });

  it("counts a missing page once, prerendered or not", async () => {
    const middleware = make();
    expect((await ask(middleware, "/gone")).status).toBe(404);
    await ask(middleware, "/gone/too", { prerendered404: true });
    expect(await sendWaiting(middleware)).toEqual([{ ...fetched, path: "/gone" }, { ...fetched, path: "/gone/too" }]);
  });

  it("counts no person, HEAD, prefetch, preview, redirect, refusal or error", async () => {
    const middleware = make();
    await ask(middleware, "/", { agent: firefox });
    await ask(middleware, "/", { method: "HEAD" });
    await ask(middleware, "/", { headers: { "sec-purpose": "prefetch" } });
    await ask(middleware, "/", { headers: { cookie: `aronia_preview=${token}` } });
    expect((await ask(middleware, "/old")).status).toBe(301);
    expect((await ask(middleware, "/members")).status).toBe(401);
    expect((await ask(middleware, "/?fails")).status).toBe(500);
    expect(await sendWaiting(middleware)).toEqual([]);
  });

  it("takes the browser's events at /__aronia/collect, on the site of the request's host", async () => {
    const middleware = make({}, null);
    const post = (headers: Record<string, string> = {}, host = "docs.example.com") =>
      ask(middleware, "/__aronia/collect", { method: "POST", agent: firefox, host, body: '{"type":"missing","path":"/x"}', headers: { "content-type": "application/json", "sec-fetch-site": "same-origin", ...headers } });
    expect((await post()).status).toBe(204);
    expect((await post({ cookie: `aronia_preview=${token}` })).status).toBe(204);
    expect((await post({ "sec-fetch-site": "same-site" })).status).toBe(403);
    expect((await ask(middleware, "/__aronia/collect")).status).toBe(405);
    await vi.waitFor(async () => expect(await sendWaiting(middleware)).toEqual([{ type: "missing", path: "/x", site: "docs", host: "docs.example.com" }]));
    // Asked with the public host's name when Astro's own URL is the machine's.
    expect((await ask(middleware, "/__aronia/collect", { method: "POST", agent: firefox, host: "localhost:4321", body: '{"type":"missing","path":"/y"}', headers: { host: "docs.example.com", origin: "https://docs.example.com", "content-type": "application/json" } })).status).toBe(204);
    await vi.waitFor(async () => expect(await sendWaiting(middleware)).toEqual([{ type: "missing", path: "/y", site: "docs", host: "docs.example.com" }]));
  });

  it("leaves it all out with statistics: false, and for a prerendered page", async () => {
    const middleware = make({ statistics: false });
    await ask(middleware, "/");
    await ask(middleware, "/");
    expect((await ask(middleware, "/__aronia/collect", { method: "POST", body: "{}", prerendered404: true })).status).toBe(404);
    vi.advanceTimersByTime(60_000);
    await ask(middleware, "/");
    const counting = make();
    await run(counting, new Request("https://www.example.com/", { headers: { "user-agent": gptBot } }), async () => new Response("static", { headers: { "content-type": "text/html" } }), true);
    expect(await sendWaiting(counting)).toEqual([]);
  });

  it("answers as fast and as well while the CMS hangs or fails", async () => {
    for (const answer of [() => new Promise<Response>(() => {}), () => Promise.reject(new Error("down")), async () => new Response("no", { status: 401 })]) {
      const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
      collect = answer;
      const middleware = make();
      const before = performance.now();
      for (let i = 0; i < 150; i++) expect((await ask(middleware, "/")).status).toBe(200);
      expect(performance.now() - before).toBeLessThan(1500);
      expect(JSON.stringify(warn.mock.calls)).not.toContain("ars_");
      warn.mockRestore();
    }
  });
});
