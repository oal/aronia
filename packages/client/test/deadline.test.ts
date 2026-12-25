// Timeouts, retries and the total deadline of a read (docs/spec/07-frontend.md#per-framework):
// timeoutMs and retries limit each attempt; a client's deadlineMs or withDeadline limits the read as a whole.
import { describe, expect, it, vi } from "vitest";
import { createClient, createTagCollector, isAroniaError, type Entry } from "../src/index.js";

type Page = Entry<"landingPage", { heading: string }, "en">;
interface Schema {
  types: { landingPage: Page };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" } };
}
const schema = { hash: "sha256:abc", sites: { main: { locales: ["en"], defaultLocale: "en" } } } as const;
const resolved = {
  kind: "entry",
  entry: { id: "0195", type: "landingPage", locale: "en", sys: { site: "main", version: "1", status: "published", title: "Home", url: "/", alternates: {}, requestedLocale: "en" }, fields: { heading: "Home" } },
  route: { site: "main", locale: "en", path: "/" },
  breadcrumbs: [],
  meta: { cacheTags: [] },
};
const site = { id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: "https://www.example.com", indexable: true, meta: { cacheTags: [] } };
const json = (body: object) => new Response(JSON.stringify(body), { status: 200, headers: { "content-type": "application/json" } });

const sleep = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms));

/** A fetch that never answers and counts its calls. */
function never() {
  const calls: string[] = [];
  const impl = ((input: RequestInfo | URL) => {
    calls.push(String(input));
    return new Promise<Response>(() => {});
  }) as typeof fetch;
  return { impl, calls };
}

/** A fetch that answers from `answer` after `ms`, counting its calls. */
function slow(ms: number, answer: (url: string) => object = () => resolved) {
  const calls: string[] = [];
  const impl = (async (input: RequestInfo | URL) => {
    const url = String(input);
    calls.push(url);
    await sleep(ms);
    return json(url.includes("/sites/main") && !url.includes("/resolve") ? site : answer(url));
  }) as typeof fetch;
  return { impl, calls };
}

describe("a read's time limits", () => {
  it("[timing] a fetch that never answers is one attempt, the reason timeout, and no retry", async () => {
    const { impl, calls } = never();
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 60, retries: 3 });
    const started = Date.now();
    const error = await cms.resolve("/").catch((e: unknown) => e);
    const elapsed = Date.now() - started;
    expect(calls).toHaveLength(1);
    expect(isAroniaError(error, "unavailable")).toBe(true);
    expect(error).toMatchObject({ status: 0, code: "unavailable", reason: "timeout" });
    expect(elapsed).toBeGreaterThanOrEqual(40);
    expect(elapsed).toBeLessThan(2000);
  });

  it("[timing] deadlineMs bounds all attempts and gives the reason deadline", async () => {
    const { impl, calls } = never();
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 5000, retries: 3, deadlineMs: 60 });
    const started = Date.now();
    const error = await cms.resolve("/").catch((e: unknown) => e);
    const elapsed = Date.now() - started;
    expect(calls).toHaveLength(1);
    expect(isAroniaError(error, "unavailable")).toBe(true);
    expect(error).toMatchObject({ status: 0, code: "unavailable", reason: "deadline" });
    expect(elapsed).toBeGreaterThanOrEqual(40);
    expect(elapsed).toBeLessThan(2000);
  });

  it("a late read fails at once instead of starting", async () => {
    const { impl, calls } = slow(10);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl }).withDeadline(Date.now() + 20);
    await sleep(40);
    const started = Date.now();
    const error = await cms.resolve("/").catch((e: unknown) => e);
    expect(Date.now() - started).toBeLessThan(50);
    expect(calls).toEqual([]);
    expect(error).toMatchObject({ status: 0, code: "unavailable", reason: "deadline" });
  });

  it("[timing] withDeadline is shared by every client made from it, and null removes it", async () => {
    const { impl, calls } = never();
    const root = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 5000 });
    const deadline = Date.now() + 50;
    const limited = root.withDeadline(deadline);
    for (const client of [limited, limited.withTags(createTagCollector()), limited.withToken("arr_x"), limited.withVisitor(null), limited.forSite("main")]) {
      const error = await client.resolve("/").catch((e: unknown) => e);
      expect(error).toMatchObject({ code: "unavailable", reason: "deadline" });
    }
    expect(calls).toHaveLength(1);

    const working = slow(5);
    const free = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: working.impl }).withDeadline(Date.now() + 5000).withDeadline(null);
    expect((await free.resolve("/")).kind).toBe("entry");
  });

  it("[timing] a visitor's expired deadline doesn't fail another visitor's shared read", async () => {
    const { impl, calls } = slow(80);
    const root = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 5000 });
    const hurried = root.withDeadline(Date.now() + 30);
    const [first, second] = await Promise.allSettled([hurried.resolve("/"), root.resolve("/")]);
    expect(calls).toHaveLength(1);
    expect(first.status).toBe("rejected");
    expect((first as PromiseRejectedResult).reason).toMatchObject({ code: "unavailable", reason: "deadline" });
    if (second.status !== "fulfilled") throw second.reason;
    expect(second.value.kind).toBe("entry");
  });

  it("[timing] a visitor's expired deadline doesn't fail another visitor's shared site() read, and a later caller starts a new one", async () => {
    const { impl, calls } = slow(80);
    const root = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 5000 });
    const hurried = root.withDeadline(Date.now() + 30);
    const [first, second] = await Promise.allSettled([hurried.site(), root.site()]);
    expect(calls).toHaveLength(1);
    expect(first.status).toBe("rejected");
    expect((first as PromiseRejectedResult).reason).toMatchObject({ code: "unavailable", reason: "deadline" });
    if (second.status !== "fulfilled") throw second.reason;
    expect(second.value.id).toBe("main");
    // The abandoned answer is no longer joined by new callers: this one asks the host again.
    expect((await root.site()).id).toBe("main");
    expect(calls).toHaveLength(2);
  });

  it("[timing] a body that never finishes is unavailable/timeout, and unavailable/deadline when the deadline ends it", async () => {
    const body = () => {
      const calls: string[] = [];
      const impl = ((input: RequestInfo | URL) => {
        calls.push(String(input));
        const stream = new ReadableStream<Uint8Array>({ start() {
          // Never ends: the body read waits for the attempt's timeout.
        } });
        return Promise.resolve(new Response(stream, { status: 200, headers: { "content-type": "application/json" } }));
      }) as typeof fetch;
      return { impl, calls };
    };
    const timedOut = body();
    const first = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: timedOut.impl, timeoutMs: 60, retries: 2 });
    const started = Date.now();
    const error = await first.resolve("/").catch((e: unknown) => e);
    expect(timedOut.calls).toHaveLength(1);
    expect(error).toMatchObject({ status: 0, code: "unavailable", reason: "timeout" });
    expect(Date.now() - started).toBeLessThan(2000);

    const limited = body();
    const second = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: limited.impl, timeoutMs: 5000, deadlineMs: 60 });
    const deadlineError = await second.resolve("/").catch((e: unknown) => e);
    expect(limited.calls).toHaveLength(1);
    expect(deadlineError).toMatchObject({ status: 0, code: "unavailable", reason: "deadline" });
  });

  it("[timing] a 502, 503, 504 or a dropped connection is still retried within the deadline", async () => {
    let round = 0;
    const answers: (() => Response | Promise<Response>)[] = [
      () => new Response("", { status: 502 }),
      () => new Response("", { status: 504 }),
      () => {
        throw new TypeError("fetch failed");
      },
      () => new Response("", { status: 503 }),
      () => json(resolved),
    ];
    const impl = (async () => {
      round++;
      return answers[round - 1]!();
    }) as typeof fetch;
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, retries: 4, deadlineMs: 5000 });
    const page = await cms.resolve("/");
    expect(page.kind).toBe("entry");
    expect(round).toBe(5);
  });

  it("deadlineMs is not sent as a query parameter, and must be a number of milliseconds", async () => {
    const { impl, calls } = slow(1);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });
    await cms.resolve("/", { deadlineMs: 5000 });
    expect(calls[0]).not.toContain("deadline");
    expect(() => createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, deadlineMs: -1 })).toThrow(TypeError);
    expect(() => cms.withDeadline(Number.NaN)).toThrow(TypeError);
  });

  it("[timing] a caller that gives up stops new callers joining its shared read, while those already waiting keep it", async () => {
    let calls = 0;
    const gates: (() => void)[] = [];
    const impl = (async () => {
      calls++;
      await new Promise<void>((resolve) => gates.push(resolve));
      return json(resolved);
    }) as typeof fetch;
    const root = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 5000 });
    const hurried = root.withDeadline(Date.now() + 40);
    const first = hurried.resolve("/").then(() => null, (e: unknown) => e);
    const second = root.resolve("/");
    expect(calls).toBe(1);
    const firstError = await first;
    expect(firstError).toMatchObject({ code: "unavailable", reason: "deadline" });
    // A new caller starts a read of its own instead of joining the abandoned one.
    const third = root.resolve("/");
    await sleep(0);
    expect(calls).toBe(2);
    gates[0]!();
    expect((await second).kind).toBe("entry");
    gates[1]!();
    expect((await third).kind).toBe("entry");
  });

  it("[timing] a caller that gives up stops new callers joining its shared site() answer, while those already waiting keep it", async () => {
    let calls = 0;
    const gates: (() => void)[] = [];
    const impl = (async (input: RequestInfo | URL) => {
      const url = String(input);
      calls++;
      await new Promise<void>((resolve) => gates.push(resolve));
      return json(url.includes("/resolve") ? resolved : site);
    }) as typeof fetch;
    const root = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 5000 });
    const hurried = root.withDeadline(Date.now() + 40);
    const first = hurried.site().then(() => null, (e: unknown) => e);
    const second = root.site();
    expect(calls).toBe(1);
    const firstError = await first;
    expect(firstError).toMatchObject({ code: "unavailable", reason: "deadline" });
    const third = root.site();
    await sleep(0);
    expect(calls).toBe(2);
    gates[0]!();
    expect((await second).id).toBe("main");
    gates[1]!();
    expect((await third).id).toBe("main");
  });

  it("[timing] 0 means no limit on a client, a call and withDeadline", async () => {
    const { impl, calls } = slow(5);
    const client = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, deadlineMs: 0 });
    await client.resolve("/", { deadlineMs: 0 });
    await client.withDeadline(0).resolve("/", { deadlineMs: 0 });
    expect((await client.withDeadline(0).resolve("/")).kind).toBe("entry");
    expect(calls.length).toBe(3);
  });

  it("[timing] a limit too large for a timer is capped and does not make reads fail at once", async () => {
    const warn = vi.spyOn(process, "emitWarning");
    try {
      const { impl, calls } = slow(5);
      for (const client of [
        createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, deadlineMs: 1e10 }),
        createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl }).withDeadline(Date.now() + 1e10),
      ]) {
        expect((await client.resolve("/", { deadlineMs: 1e10 })).kind).toBe("entry");
      }
      expect(calls.length).toBe(2);
      expect(warn.mock.calls.map((args) => String(args[0])).filter((idea) => idea.includes("TimeoutOverflowWarning"))).toEqual([]);
    } finally {
      warn.mockRestore();
    }
  });

  it("[timing] a change feed is not limited by the client's deadline, unless the call asks for one", async () => {
    const impl = (async (input: RequestInfo | URL) => {
      const url = String(input);
      await sleep(url.includes("/feed") ? 80 : 5000);
      if (url.includes("/feed")) return json({ items: [], next: "1", more: false, meta: { cacheTags: [] } });
      return json(resolved);
    }) as typeof fetch;
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, deadlineMs: 40, timeoutMs: 5000 });
    const feed = await cms.feed();
    expect(feed.items).toEqual([]);
    const page = await cms.resolve("/").catch((e: unknown) => e);
    expect(page).toMatchObject({ code: "unavailable", reason: "deadline" });
    const limited = await cms.feed({ deadlineMs: 20 }).catch((e: unknown) => e);
    expect(limited).toMatchObject({ code: "unavailable", reason: "deadline" });
  });
});
