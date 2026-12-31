// One render of a page for everyone who asks for it at once (docs/spec/07-frontend.md#the-page-cache).
import { afterEach, describe, expect, it, vi } from "vitest";
import { createClient, createTagCache, createTagCollector, forgetReads, type Entry, type TagCache } from "../src/index.js";
import { SITE_CACHE_MS } from "../src/client.js";

type Article = Entry<"article", { title: string }, "en">;
interface IssueSchema {
  types: { article: Article };
  pageTypes: "article";
  sites: { main: { locales: "en" } };
}

const PAGE = { "Cache-Tag": "e:1,r:main:en" };

afterEach(() => {
  vi.useRealTimers();
});

/** A render that is held until released, and counts its calls. `answer` gets the call's number from 1. */
function held(answer: (n: number) => Response = (n) => new Response(`v${n}`, { headers: PAGE }), holds: (n: number) => boolean = (n) => n === 1) {
  const gates = new Map<number, { release(): void; fail(error: unknown): void }>();
  const state = {
    renders: 0,
    release: (n = 1) => gates.get(n)!.release(),
    fail: (error: unknown, n = 1) => gates.get(n)!.fail(error),
    render: async (): Promise<Response> => {
      const n = ++state.renders;
      if (holds(n)) await new Promise<void>((release, fail) => gates.set(n, { release, fail }));
      return answer(n);
    },
  };
  return state;
}

/** Lets everything that can run, run: the cache does no I/O of its own. */
const settle = async () => {
  for (let i = 0; i < 50; i++) await Promise.resolve();
  await new Promise<void>((resolve) => setImmediate(resolve));
};

const ask = (cache: TagCache, render: () => Promise<Response>, url = "https://www.example.com/news", init: RequestInit = {}) =>
  cache.handle(new Request(url, init), render);

async function texts(responses: Promise<Response>[]): Promise<string[]> {
  return Promise.all((await Promise.all(responses)).map((r) => r.text()));
}

describe("renders shared by requests at once", () => {
  it("renders once for everyone who asks at once, and answers the others from the cache", async () => {
    const cache = createTagCache();
    const page = held();
    const all = Array.from({ length: 64 }, () => ask(cache, page.render));
    await settle();
    expect(page.renders).toBe(1);
    page.release();
    const responses = await Promise.all(all);
    expect(page.renders).toBe(1);
    expect(responses.map((r) => r.headers.get("X-Aronia-Cache"))).toEqual(["miss", ...Array(63).fill("hit")]);
    expect(await Promise.all(responses.map((r) => r.text()))).toEqual(Array(64).fill("v1"));
  });

  it("serves the same kept page twice with identical bodies", async () => {
    const cache = createTagCache();
    const body = Uint8Array.from({ length: 64 * 1024 }, (_, i) => i % 251);
    let renders = 0;
    const render = async () => {
      renders++;
      return new Response(body, { headers: PAGE });
    };
    expect(new Uint8Array(await (await ask(cache, render)).arrayBuffer())).toEqual(body);
    const first = await ask(cache, render);
    const second = await ask(cache, render);
    expect(renders).toBe(1);
    expect(first.headers.get("X-Aronia-Cache")).toBe("hit");
    expect(second.headers.get("X-Aronia-Cache")).toBe("hit");
    expect(new Uint8Array(await first.arrayBuffer())).toEqual(body);
    expect(new Uint8Array(await second.arrayBuffer())).toEqual(body);
  });

  it("shares only at the same host and key, and never a HEAD or a bypass", async () => {
    const cache = createTagCache({ bypass: (r) => r.headers.has("cookie") });
    const page = held(undefined, () => true);
    const all = [
      ask(cache, page.render),
      ask(cache, page.render, "https://www.example.com/other"),
      ask(cache, page.render, "https://www.example.com/news?page=2"),
      ask(cache, page.render, "https://old.example.com/news"),
      ask(cache, page.render, "https://www.example.com/news", { method: "HEAD" }),
      ask(cache, page.render, "https://www.example.com/news", { headers: { cookie: "preview=1" } }),
    ];
    await settle();
    expect(page.renders).toBe(6);
    for (let n = 1; n <= 6; n++) page.release(n);
    await Promise.all(all);
  });

  it("waits for a tracked URL's render of the same page", async () => {
    const cache = createTagCache();
    const page = held();
    const first = ask(cache, page.render);
    const campaign = ask(cache, page.render, "https://www.example.com/news?utm_source=mail");
    await settle();
    page.release();
    expect(await texts([first, campaign])).toEqual(["v1", "v1"]);
  });

  it("shares each variant's render once it knows what a page varies on", async () => {
    const cache = createTagCache();
    const nb = { headers: { "accept-language": "nb" } };
    const en = { headers: { "accept-language": "en" } };
    let renders = 0;
    const render = (request: Request) => {
      renders++;
      return new Response(request.headers.get("accept-language"), { headers: { ...PAGE, Vary: "Accept-Language" } });
    };
    const all = [en, nb, en, nb, en].map((init) => cache.handle(new Request("https://www.example.com/v", init), render));
    expect(await texts(all)).toEqual(["en", "nb", "en", "nb", "en"]);
    expect(renders).toBe(2);
  });

  it("gives nobody a render that began before a purge", async () => {
    const cache = createTagCache();
    let version = "old";
    const gate = held((n) => new Response(n === 1 ? "old" : version, { headers: PAGE }));
    const first = ask(cache, gate.render);
    const before = [1, 2, 3].map(() => ask(cache, gate.render));
    await settle();
    version = "new";
    cache.purge(["e:1"]);
    const after = ask(cache, gate.render);
    await settle();
    gate.release();
    expect(await (await first).text()).toBe("old");
    expect(await texts([...before, after])).toEqual(["new", "new", "new", "new"]);
    // The stale render's place was taken by one for all of them.
    expect(gate.renders).toBe(2);
    expect(cache.size).toBe(1);
  });

  it.each([
    ["a private page", { headers: { ...PAGE, "Cache-Control": "private" } }],
    ["a no-store page", { headers: { ...PAGE, "Cache-Control": "no-store" } }],
    ["a cookie", { headers: { ...PAGE, "Set-Cookie": "session=1" } }],
    ["an error", { status: 500, headers: PAGE }],
    ["no tags", {}],
    // Five bytes, over a quarter of the cache.
    ["a body over the limit", { headers: PAGE }, 8],
  ] as [string, ResponseInit, number?][])("never gives a waiter %s, and doesn't make the next ones wait", async (_name, init, maxBytes) => {
    const cache = createTagCache(maxBytes === undefined ? {} : { maxBytes });
    const page = held((n) => new Response(`for ${n}`, init));
    const all = [1, 2, 3, 4].map(() => ask(cache, page.render));
    await settle();
    expect(page.renders).toBe(1);
    page.release();
    expect(await texts(all)).toEqual(["for 1", "for 2", "for 3", "for 4"]);
    expect(page.renders).toBe(4);

    // The next burst renders side by side: all are under way before any ends.
    const next = held(undefined, () => true);
    const burst = [1, 2, 3].map(() => ask(cache, next.render));
    await settle();
    expect(next.renders).toBe(3);
    for (let n = 1; n <= 3; n++) next.release(n);
    await Promise.all(burst);
  });

  it("releases those waiting for an uncacheable page before its body is read", async () => {
    const cache = createTagCache();
    let renders = 0;
    const render = async () => {
      const n = ++renders;
      // The first response's body never ends.
      return new Response(n === 1 ? new ReadableStream() : "mine", { headers: { ...PAGE, "Cache-Control": "private" } });
    };
    const first = ask(cache, render);
    const second = ask(cache, render);
    await first;
    expect(await (await second).text()).toBe("mine");
  });

  it("waits again after a page is kept where one couldn't be", async () => {
    const cache = createTagCache();
    await ask(cache, async () => new Response("no", { status: 404, headers: PAGE }));
    await ask(cache, async () => new Response("yes", { headers: PAGE }));
    cache.purge(["e:1"]);
    const page = held();
    const all = [1, 2].map(() => ask(cache, page.render));
    await settle();
    expect(page.renders).toBe(1);
    page.release();
    await Promise.all(all);
  });

  it("goes on without a render that fails, each rendering its own", async () => {
    const cache = createTagCache();
    const page = held();
    const first = ask(cache, page.render);
    const others = [1, 2, 3].map(() => ask(cache, page.render));
    await settle();
    const failed = expect(first).rejects.toThrow("the template failed");
    page.fail(new Error("the template failed"));
    await failed;
    expect((await texts(others)).sort()).toEqual(["v2", "v3", "v4"]);
  });

  it("lets one of the others take over when the first visitor leaves", async () => {
    const cache = createTagCache();
    const leaving = new AbortController();
    const page = held();
    const first = ask(cache, page.render, undefined, { signal: leaving.signal });
    const others = [1, 2, 3].map(() => ask(cache, page.render));
    await settle();
    const failed = expect(first).rejects.toThrow();
    leaving.abort();
    page.fail(leaving.signal.reason);
    await failed;
    expect(await texts(others)).toEqual(["v2", "v2", "v2"]);
    expect(page.renders).toBe(2);
  });

  it("has nobody wait for more than two renders that keep nothing", async () => {
    const cache = createTagCache();
    const page = held(undefined, () => true);
    const all = [1, 2, 3, 4].map(() => ask(cache, page.render));
    await settle();
    // A render that began before a purge keeps nothing, so one of those waiting takes it over.
    cache.purge(["e:1"]);
    page.release(1);
    await settle();
    expect(page.renders).toBe(2);
    cache.purge(["e:1"]);
    page.release(2);
    await settle();
    // The two left have waited twice: neither waits for the other.
    expect(page.renders).toBe(4);
    page.release(3);
    page.release(4);
    await Promise.all(all);
  });

  it("has nobody wait where nothing is ever answered from the cache", async () => {
    const cache = createTagCache({ ttlMs: 0 });
    const page = held(undefined, () => true);
    const all = [1, 2, 3].map(() => ask(cache, page.render));
    await settle();
    expect(page.renders).toBe(3);
    for (let n = 1; n <= 3; n++) page.release(n);
    await Promise.all(all);
  });

  it("doesn't refuse a page for what was rendered for a visitor who left", async () => {
    const cache = createTagCache();
    const leaving = new AbortController();
    // The first visitor's render ends with an error page rather than throwing.
    const page = held((n) => new Response(`v${n}`, n === 1 ? { status: 500, headers: PAGE } : { headers: PAGE }));
    const first = ask(cache, page.render, undefined, { signal: leaving.signal });
    const others = [1, 2, 3].map(() => ask(cache, page.render));
    await settle();
    leaving.abort();
    page.release();
    await first;
    expect(await texts(others)).toEqual(["v2", "v2", "v2"]);
    expect(page.renders).toBe(2);
  });

  it("doesn't keep what was rendered for a visitor who left", async () => {
    const cache = createTagCache();
    const leaving = new AbortController();
    // The app swallows the canceled read, and answers 200 without what it would have shown.
    const page = held((n) => new Response(n === 1 ? "partial" : `v${n}`, { headers: PAGE }));
    const first = ask(cache, page.render, undefined, { signal: leaving.signal });
    const others = [1, 2, 3].map(() => ask(cache, page.render));
    await settle();
    leaving.abort();
    page.release();
    await first;
    expect(await texts(others)).toEqual(["v2", "v2", "v2"]);
    expect(await texts([ask(cache, page.render)])).toEqual(["v2"]);
    expect(page.renders).toBe(2);
  });

  it("goes on without a slow render, and lets a later request take its place", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout", "Date"] });
    const cache = createTagCache();
    const page = held(undefined, (n) => n <= 4);
    const first = ask(cache, page.render);
    const others = [1, 2, 3].map(() => ask(cache, page.render));
    await vi.advanceTimersByTimeAsync(1_999);
    expect(page.renders).toBe(1);
    await vi.advanceTimersByTimeAsync(1);
    expect(page.renders).toBe(4);
    const later = ask(cache, page.render);
    expect(await (await later).text()).toBe("v5");
    for (let n = 1; n <= 4; n++) page.release(n);
    await Promise.all([first, ...others]);
  });

  it("[timing] stops a request's wait for another's render at its deadline, and lets it render its own", async () => {
    const cache = createTagCache();
    const page = held(undefined, () => true);
    const first = ask(cache, page.render);
    await settle();
    const started = Date.now();
    const mine = await cache.handle(new Request("https://www.example.com/news"), async () => new Response("mine", { headers: PAGE }), { deadline: Date.now() + 40 });
    expect(Date.now() - started).toBeLessThan(1000);
    expect(await mine.text()).toBe("mine");
    // The first render is still held; it is not failed or aborted by the second request's deadline.
    expect(page.renders).toBe(1);
    page.release(1);
    expect(await (await first).text()).toBe("v1");
  });

  it("shares a render of a new address after many addresses that couldn't be kept", async () => {
    const cache = createTagCache({ maxEntries: 2 });
    for (let i = 0; i < 10_000; i++) await ask(cache, async () => new Response(null, { status: 404 }), `https://www.example.com/${i}`);
    const page = held(undefined, () => true);
    const all = [1, 2].map(() => ask(cache, page.render, "https://www.example.com/fresh"));
    await settle();
    expect(page.renders).toBe(1);
    page.release(1);
    await settle();
    await Promise.all(all);
  });
});

/** A Query API whose first answer is held until released, and whose content changes at the publish. */
function controlledApi() {
  let content = "old";
  let requests = 0;
  let release!: () => void;
  let started!: () => void;
  const firstStarted = new Promise<void>((resolve) => (started = resolve));
  const firstGate = new Promise<void>((resolve) => (release = resolve));
  const fetchImpl = (async () => {
    const n = ++requests;
    const title = content;
    if (n === 1) {
      started();
      await firstGate;
    }
    return new Response(JSON.stringify({ items: [{ id: "1", fields: { title } }], meta: { cacheTags: ["e:1"] } }), {
      headers: { "Content-Type": "application/json" },
    });
  }) as typeof fetch;
  return {
    fetch: fetchImpl,
    firstStarted,
    release: () => release(),
    get requests() {
      return requests;
    },
    set content(value: string) {
      content = value;
    },
  };
}

const siteAnswer = (origin: string) => ({
  id: "main",
  locales: ["en"],
  defaultLocale: "en",
  urlStrategy: "singleLocale",
  origin,
  origins: { en: origin },
  indexable: true,
  meta: { cacheTags: [] },
});

const unavailable = { title: "Unavailable", status: 503, code: "internal", reason: "unavailable", detail: null, hint: null, fix: null, errors: [] };

const answerJson = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { "Content-Type": status === 200 ? "application/json" : "application/problem+json" } });

const originOf = (value: unknown): string | undefined => {
  const result = value as { origin?: string; items?: { origin: string }[] };
  return result.items?.[0]?.origin ?? result.origin;
};

/** Pages cached with a client that reads through the controlled API. `publish` does what an adapter's revalidate does. */
function cachedPages(api: ReturnType<typeof controlledApi>, cache: TagCache) {
  const cms = createClient<IssueSchema>({ baseUrl: "http://cms.example.com", site: "main", fetch: api.fetch });
  return {
    cms,
    get(path: string) {
      return cache.handle(new Request(`https://www.example.com${path}`), async () => {
        const tags = createTagCollector();
        const list = await cms.withTags(tags).entries("article");
        return new Response(list.items[0]!.fields.title, { headers: { "Cache-Tag": tags.tags.join(",") } });
      });
    },
    publish() {
      cms.forgetReads();
      cache.purge(["e:1"]);
    },
  };
}

describe("a publish while a read is under way", () => {
  it("reads again for another page that makes the same read", async () => {
    const api = controlledApi();
    const pages = cachedPages(api, createTagCache());
    const a = pages.get("/a");
    await api.firstStarted;
    api.content = "new";
    pages.publish();
    const b = pages.get("/b");
    await settle();
    api.release();
    expect(await texts([a, b])).toEqual(["old", "new"]);
    const later = await pages.get("/b");
    expect(await later.text()).toBe("new");
    expect(later.headers.get("X-Aronia-Cache")).toBe("hit");
    expect(api.requests).toBe(2);
  });

  it("reads again for the same page when the old read ends within the wait", async () => {
    const api = controlledApi();
    const pages = cachedPages(api, createTagCache());
    const a = pages.get("/a");
    await api.firstStarted;
    api.content = "new";
    pages.publish();
    const b = pages.get("/a");
    await settle();
    api.release();
    expect(await texts([a, b])).toEqual(["old", "new"]);
    const later = await pages.get("/a");
    expect(await later.text()).toBe("new");
    expect(later.headers.get("X-Aronia-Cache")).toBe("hit");
    expect(api.requests).toBe(2);
  });

  it("reads again for the same page when the old read outlasts the wait", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout", "Date"] });
    const api = controlledApi();
    const pages = cachedPages(api, createTagCache());
    const a = pages.get("/a");
    await api.firstStarted;
    api.content = "new";
    pages.publish();
    const b = pages.get("/a");
    await vi.advanceTimersByTimeAsync(2_000);
    api.release();
    expect(await texts([a, b])).toEqual(["old", "new"]);
    const later = await pages.get("/a");
    expect(await later.text()).toBe("new");
    expect(later.headers.get("X-Aronia-Cache")).toBe("hit");
    expect(api.requests).toBe(2);
  });

  it("answers those already waiting on a forgotten read, and a late old read doesn't remove a newer one", async () => {
    let requests = 0;
    const gates = new Map<number, () => void>();
    const ready = new Map<number, () => void>();
    const started = [1, 2].map((n) => new Promise<void>((resolve) => ready.set(n, resolve)));
    const fetchImpl = (async () => {
      const n = ++requests;
      const title = n === 1 ? "old" : "new";
      ready.get(n)?.();
      await new Promise<void>((resolve) => gates.set(n, resolve));
      return new Response(JSON.stringify({ items: [{ id: "1", fields: { title } }], meta: { cacheTags: ["e:1"] } }), {
        headers: { "Content-Type": "application/json" },
      });
    }) as typeof fetch;
    const cms = createClient<IssueSchema>({ baseUrl: "http://cms.example.com", site: "main", fetch: fetchImpl });
    const first = cms.entries("article");
    const alsoFirst = cms.entries("article");
    await started[0]!;
    expect(requests).toBe(1);
    cms.forgetReads();
    const fresh = cms.entries("article");
    await started[1]!;
    expect(requests).toBe(2);
    gates.get(1)!();
    expect((await first).items[0]!.fields.title).toBe("old");
    expect((await alsoFirst).items[0]!.fields.title).toBe("old");
    const joined = cms.entries("article");
    expect(requests).toBe(2);
    gates.get(2)!();
    expect((await fresh).items[0]!.fields.title).toBe("new");
    expect((await joined).items[0]!.fields.title).toBe("new");
    expect(requests).toBe(2);
  });

  it("forgets reads under way in every client made by createClient", async () => {
    let requests = 0;
    const gates = new Map<number, () => void>();
    let bothStarted!: () => void;
    const started = new Promise<void>((resolve) => (bothStarted = resolve));
    const fetchImpl = (async () => {
      const n = ++requests;
      if (n === 2) bothStarted();
      if (n <= 2) await new Promise<void>((resolve) => gates.set(n, resolve));
      const title = n <= 2 ? "old" : "new";
      return new Response(JSON.stringify({ items: [{ id: "1", fields: { title } }], meta: { cacheTags: ["e:1"] } }), {
        headers: { "Content-Type": "application/json" },
      });
    }) as typeof fetch;
    const first = createClient<IssueSchema>({ baseUrl: "http://cms.example.com", site: "main", fetch: fetchImpl });
    const second = createClient<IssueSchema>({ baseUrl: "http://cms.example.com", site: "main", fetch: fetchImpl });
    const one = first.entries("article");
    const two = second.entries("article");
    await started;
    expect(requests).toBe(2);
    forgetReads();
    const freshOne = first.entries("article");
    const freshTwo = second.entries("article");
    await settle();
    expect(requests).toBe(4);
    gates.get(1)!();
    gates.get(2)!();
    expect((await one).items[0]!.fields.title).toBe("old");
    expect((await two).items[0]!.fields.title).toBe("old");
    expect((await freshOne).items[0]!.fields.title).toBe("new");
    expect((await freshTwo).items[0]!.fields.title).toBe("new");
  });

  it("makes a kept site answer stale, and a late old read doesn't put it back", async () => {
    let requests = 0;
    let release!: () => void;
    let started!: () => void;
    const firstStarted = new Promise<void>((resolve) => (started = resolve));
    const firstGate = new Promise<void>((resolve) => (release = resolve));
    const fetchImpl = (async () => {
      const n = ++requests;
      if (n === 1) {
        started();
        await firstGate;
      }
      const origin = n === 1 ? "https://old.example.com" : "https://new.example.com";
      return new Response(
        JSON.stringify({ id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin, origins: {}, indexable: true, meta: { cacheTags: [] } }),
        { headers: { "Content-Type": "application/json" } },
      );
    }) as typeof fetch;
    const cms = createClient<IssueSchema>({ baseUrl: "http://cms.example.com", site: "main", fetch: fetchImpl });
    const old = cms.site();
    await firstStarted;
    cms.forgetReads();
    const fresh = cms.site();
    release();
    expect((await old).origin).toBe("https://old.example.com");
    expect((await fresh).origin).toBe("https://new.example.com");
    expect((await cms.site()).origin).toBe("https://new.example.com");
    expect(requests).toBe(2);
  });

  it("keeps the last good site answer when the read after forgetReads fails", async () => {
    let now = 1_000_000;
    const clock = vi.spyOn(Date, "now").mockImplementation(() => now);
    try {
      const site = (origin: string) => ({ id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin, origins: {}, indexable: true, meta: { cacheTags: [] } });
      const failure = { title: "Unavailable", status: 503, code: "internal", reason: "unavailable", detail: null, hint: null, fix: null, errors: [] };
      let requests = 0;
      const fetchSites = (async () => {
        const n = ++requests;
        return new Response(
          JSON.stringify(n === 1 ? site("https://old.example.com") : failure),
          { status: n === 1 ? 200 : 503, headers: { "Content-Type": n === 1 ? "application/json" : "application/problem+json" } },
        );
      }) as typeof fetch;
      const cms = createClient<IssueSchema>({ baseUrl: "http://cms.example.com", site: "main", fetch: fetchSites, retries: 0 });
      expect((await cms.site()).origin).toBe("https://old.example.com");
      cms.forgetReads();
      now += 1_000;
      expect((await cms.site()).origin).toBe("https://old.example.com");
      expect(requests).toBe(2);
    } finally {
      clock.mockRestore();
    }
  });

  it("keeps the last good site answer when the read after forgetReads is too slow", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout", "Date"] });
    const site = (origin: string) => ({ id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin, origins: {}, indexable: true, meta: { cacheTags: [] } });
    let requests = 0;
    let release!: () => void;
    let started!: () => void;
    const slowStarted = new Promise<void>((resolve) => (started = resolve));
    const slowGate = new Promise<void>((resolve) => (release = resolve));
    const fetchImpl = (async () => {
      const n = ++requests;
      if (n === 2) {
        started();
        await slowGate;
      }
      const origin = n === 1 ? "https://old.example.com" : "https://new.example.com";
      return new Response(JSON.stringify(site(origin)), { headers: { "Content-Type": "application/json" } });
    }) as typeof fetch;
    const cms = createClient<IssueSchema>({ baseUrl: "http://cms.example.com", site: "main", fetch: fetchImpl });
    expect((await cms.site()).origin).toBe("https://old.example.com");
    cms.forgetReads();
    const slow = cms.withDeadline(Date.now() + 100).site();
    await slowStarted;
    await vi.advanceTimersByTimeAsync(100);
    expect((await slow).origin).toBe("https://old.example.com");
    release();
    expect(requests).toBe(2);
  });

  it("lets a read from before forgetReads answer its callers without replacing a newer good answer", async () => {
    const site = (origin: string) => ({ id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin, origins: {}, indexable: true, meta: { cacheTags: [] } });
    let requests = 0;
    let release!: () => void;
    let started!: () => void;
    const refreshStarted = new Promise<void>((resolve) => (started = resolve));
    const refreshGate = new Promise<void>((resolve) => (release = resolve));
    const fetchImpl = (async () => {
      const n = ++requests;
      if (n === 2) {
        started();
        await refreshGate;
      }
      const origin = n === 1 ? "https://v1.example.com" : n === 2 ? "https://v2.example.com" : "https://v3.example.com";
      return new Response(JSON.stringify(site(origin)), { headers: { "Content-Type": "application/json" } });
    }) as typeof fetch;
    const cms = createClient<IssueSchema>({ baseUrl: "http://cms.example.com", site: "main", fetch: fetchImpl });
    let now = 1_000_000;
    const clock = vi.spyOn(Date, "now").mockImplementation(() => now);
    try {
      expect((await cms.site()).origin).toBe("https://v1.example.com");
      now += SITE_CACHE_MS + 1;
      const refresh = cms.site();
      await refreshStarted;
      cms.forgetReads();
      expect((await cms.site()).origin).toBe("https://v3.example.com");
      release();
      expect((await refresh).origin).toBe("https://v2.example.com");
      expect((await cms.site()).origin).toBe("https://v3.example.com");
      expect(requests).toBe(3);
    } finally {
      clock.mockRestore();
    }
  });

  it("works without WeakRef or FinalizationRegistry, with the client's own forgetReads", async () => {
    vi.stubGlobal("WeakRef", undefined);
    vi.stubGlobal("FinalizationRegistry", undefined);
    try {
      const api = controlledApi();
      const cms = createClient<IssueSchema>({ baseUrl: "http://cms.example.com", site: "main", fetch: api.fetch });
      const first = cms.entries("article");
      await api.firstStarted;
      expect(() => forgetReads()).not.toThrow();
      const second = cms.entries("article");
      await settle();
      expect(api.requests).toBe(1);
      api.content = "new";
      cms.forgetReads();
      const third = cms.entries("article");
      await settle();
      expect(api.requests).toBe(2);
      api.release();
      expect((await first).items[0]!.fields.title).toBe("old");
      expect((await second).items[0]!.fields.title).toBe("old");
      expect((await third).items[0]!.fields.title).toBe("new");
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it("calls another copy's forget() and keeps going when one throws", async () => {
    const api = controlledApi();
    const cms = createClient<IssueSchema>({ baseUrl: "http://cms.example.com", site: "main", fetch: api.fetch });
    const registry = (globalThis as unknown as Record<symbol, { clients: Set<WeakRef<{ forget(): void }>> }>)[Symbol.for("@aronia-cms/client/reads")]!;
    const called: string[] = [];
    const throwing = { forget: () => { called.push("throwing"); throw new Error("another version"); } };
    const working = { forget: () => { called.push("working"); } };
    const throwingRef = new WeakRef(throwing);
    const workingRef = new WeakRef(working);
    registry.clients.add(throwingRef);
    registry.clients.add(workingRef);
    try {
      const first = cms.entries("article");
      await api.firstStarted;
      expect(() => forgetReads()).not.toThrow();
      expect(called).toEqual(["throwing", "working"]);
      api.content = "new";
      const second = cms.entries("article");
      await settle();
      expect(api.requests).toBe(2);
      api.release();
      expect((await first).items[0]!.fields.title).toBe("old");
      expect((await second).items[0]!.fields.title).toBe("new");
    } finally {
      registry.clients.delete(throwingRef);
      registry.clients.delete(workingRef);
    }
  });

  it.each(["site", "sites"] as const)("keeps a forgotten %s entry stale when its waiting caller gives up", async (kind) => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout", "Date"] });
    vi.setSystemTime(1_000_000);
    const answer = (origin: string) => (kind === "site" ? siteAnswer(origin) : { items: [siteAnswer(origin)], meta: { cacheTags: [] } });
    let requests = 0;
    let release!: () => void;
    let started!: () => void;
    const refreshStarted = new Promise<void>((resolve) => (started = resolve));
    const refreshGate = new Promise<void>((resolve) => (release = resolve));
    const fetchImpl = (async () => {
      const n = ++requests;
      if (n === 2) {
        started();
        await refreshGate;
      }
      const origin = n === 1 ? "https://v1.example.com" : n === 2 ? "https://v2.example.com" : "https://v3.example.com";
      return answerJson(answer(origin));
    }) as typeof fetch;
    const cms = createClient<IssueSchema>({ baseUrl: "http://cms.example.com", site: "main", fetch: fetchImpl });
    const read = () => (kind === "site" ? cms.site() : cms.sites());
    expect(originOf(await read())).toBe("https://v1.example.com");
    await vi.advanceTimersByTimeAsync(SITE_CACHE_MS + 1);
    const waiting = cms.withDeadline(Date.now() + 100);
    const refresh = kind === "site" ? waiting.site() : waiting.sites();
    await refreshStarted;
    cms.forgetReads();
    await vi.advanceTimersByTimeAsync(100);
    expect(originOf(await refresh)).toBe("https://v1.example.com");
    expect(originOf(await read())).toBe("https://v3.example.com");
    expect(requests).toBe(3);
    release();
    await settle();
    expect(originOf(await read())).toBe("https://v3.example.com");
  });

  it.each([
    ["site", false],
    ["sites", false],
    ["site", true],
    ["sites", true],
  ] as const)("doesn't count a %s() read from before forgetReads as fresh after its only caller gave up (a newer read fails first: %s)", async (kind, newerFails) => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout", "Date"] });
    const answer = (origin: string) => (kind === "site" ? siteAnswer(origin) : { items: [siteAnswer(origin)], meta: { cacheTags: [] } });
    let requests = 0;
    let release!: () => void;
    let started!: () => void;
    const firstStarted = new Promise<void>((resolve) => (started = resolve));
    const firstGate = new Promise<void>((resolve) => (release = resolve));
    const fetchImpl = (async () => {
      const n = ++requests;
      if (n === 1) {
        started();
        await firstGate;
        return answerJson(answer("https://v1.example.com"));
      }
      return newerFails ? answerJson(unavailable, 503) : answerJson(answer("https://v2.example.com"));
    }) as typeof fetch;
    const cms = createClient<IssueSchema>({ baseUrl: "http://cms.example.com", site: "main", fetch: fetchImpl, retries: 0 });
    const read = (client = cms) => (kind === "site" ? client.site() : client.sites());
    const first = read(cms.withDeadline(Date.now() + 50) as typeof cms);
    const gaveUp = expect(first).rejects.toThrow();
    await firstStarted;
    await vi.advanceTimersByTimeAsync(50);
    await gaveUp;
    cms.forgetReads();
    if (newerFails) await expect(read()).rejects.toThrow();
    const before = requests;
    release();
    await settle();
    // The next caller asks the host. Only when that fails does the old answer stand in.
    expect(originOf(await read())).toBe(newerFails ? "https://v1.example.com" : "https://v2.example.com");
    expect(requests).toBe(before + 1);
  });

  it("uses an expired kept sites() answer as site()'s last good answer", async () => {
    let requests = 0;
    const fetchImpl = (async () => {
      const n = ++requests;
      if (n === 1) return answerJson({ items: [siteAnswer("https://old.example.com")], meta: { cacheTags: [] } });
      return answerJson(unavailable, 503);
    }) as typeof fetch;
    const cms = createClient<IssueSchema>({ baseUrl: "http://cms.example.com", site: "main", fetch: fetchImpl, retries: 0 });
    expect((await cms.sites()).items[0]!.origin).toBe("https://old.example.com");
    expect((await cms.site()).origin).toBe("https://old.example.com");
    cms.forgetReads();
    expect((await cms.site()).origin).toBe("https://old.example.com");
    expect(requests).toBe(2);
  });

  it.each(["site", "sites"] as const)("keeps an in-progress %s() read from before forgetReads as an expired good answer", async (kind) => {
    const answer = (origin: string) => (kind === "site" ? siteAnswer(origin) : { items: [siteAnswer(origin)], meta: { cacheTags: [] } });
    let requests = 0;
    let release!: () => void;
    let started!: () => void;
    const firstStarted = new Promise<void>((resolve) => (started = resolve));
    const firstGate = new Promise<void>((resolve) => (release = resolve));
    const fetchImpl = (async () => {
      const n = ++requests;
      if (n === 1) {
        started();
        await firstGate;
      }
      if (n === 2) return answerJson(unavailable, 503);
      return answerJson(answer("https://v1.example.com"));
    }) as typeof fetch;
    const cms = createClient<IssueSchema>({ baseUrl: "http://cms.example.com", site: "main", fetch: fetchImpl, retries: 0 });
    const read = () => (kind === "site" ? cms.site() : cms.sites());
    const first = read();
    await firstStarted;
    cms.forgetReads();
    release();
    expect(originOf(await first)).toBe("https://v1.example.com");
    expect(originOf(await read())).toBe("https://v1.example.com");
    expect(requests).toBe(2);
  });
});
