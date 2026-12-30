// Timeouts, retries and the total deadline of a read (docs/spec/07-frontend.md#per-framework):
// timeoutMs and retries limit each attempt; a client's deadlineMs or withDeadline limits the read as a whole.
import { describe, expect, it, vi } from "vitest";
import { createClient, createTagCollector, isAroniaError } from "../src/index.js";
const schema = { hash: "sha256:abc", sites: { main: { locales: ["en"], defaultLocale: "en" } } };
const resolved = {
    kind: "entry",
    entry: { id: "0195", type: "landingPage", locale: "en", sys: { site: "main", version: "1", status: "published", title: "Home", url: "/", alternates: {}, requestedLocale: "en" }, fields: { heading: "Home" } },
    route: { site: "main", locale: "en", path: "/" },
    breadcrumbs: [],
    meta: { cacheTags: [] },
};
const site = { id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: "https://www.example.com", indexable: true, meta: { cacheTags: [] } };
const json = (body) => new Response(JSON.stringify(body), { status: 200, headers: { "content-type": "application/json" } });
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
/** A fetch that never answers and counts its calls. */
function never() {
    const calls = [];
    const impl = ((input) => {
        calls.push(String(input));
        return new Promise(() => { });
    });
    return { impl, calls };
}
/** A fetch that answers from `answer` after `ms`, counting its calls. */
function slow(ms, answer = () => resolved) {
    const calls = [];
    const impl = (async (input) => {
        const url = String(input);
        calls.push(url);
        await sleep(ms);
        return json(url.includes("/sites/main") && !url.includes("/resolve") ? site : answer(url));
    });
    return { impl, calls };
}
describe("a read's time limits", () => {
    it("[timing] a fetch that never answers is one attempt, the reason timeout, and no retry", async () => {
        const { impl, calls } = never();
        const cms = createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 60, retries: 3 });
        const started = Date.now();
        const error = await cms.resolve("/").catch((e) => e);
        const elapsed = Date.now() - started;
        expect(calls).toHaveLength(1);
        expect(isAroniaError(error, "unavailable")).toBe(true);
        expect(error).toMatchObject({ status: 0, code: "unavailable", reason: "timeout" });
        expect(elapsed).toBeGreaterThanOrEqual(40);
        expect(elapsed).toBeLessThan(2000);
    });
    it("[timing] deadlineMs bounds all attempts and gives the reason deadline", async () => {
        const { impl, calls } = never();
        const cms = createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 5000, retries: 3, deadlineMs: 60 });
        const started = Date.now();
        const error = await cms.resolve("/").catch((e) => e);
        const elapsed = Date.now() - started;
        expect(calls).toHaveLength(1);
        expect(isAroniaError(error, "unavailable")).toBe(true);
        expect(error).toMatchObject({ status: 0, code: "unavailable", reason: "deadline" });
        expect(elapsed).toBeGreaterThanOrEqual(40);
        expect(elapsed).toBeLessThan(2000);
    });
    it("a late read fails at once instead of starting", async () => {
        const { impl, calls } = slow(10);
        const cms = createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl }).withDeadline(Date.now() + 20);
        await sleep(40);
        const started = Date.now();
        const error = await cms.resolve("/").catch((e) => e);
        expect(Date.now() - started).toBeLessThan(50);
        expect(calls).toEqual([]);
        expect(error).toMatchObject({ status: 0, code: "unavailable", reason: "deadline" });
    });
    it("[timing] withDeadline is shared by every client made from it, and null removes it", async () => {
        const { impl, calls } = never();
        const root = createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 5000 });
        const deadline = Date.now() + 50;
        const limited = root.withDeadline(deadline);
        for (const client of [limited, limited.withTags(createTagCollector()), limited.withToken("arr_x"), limited.withVisitor(null), limited.forSite("main")]) {
            const error = await client.resolve("/").catch((e) => e);
            expect(error).toMatchObject({ code: "unavailable", reason: "deadline" });
        }
        expect(calls).toHaveLength(1);
        const working = slow(5);
        const free = createClient({ baseUrl: "http://cms.example.com", schema, fetch: working.impl }).withDeadline(Date.now() + 5000).withDeadline(null);
        expect((await free.resolve("/")).kind).toBe("entry");
    });
    it("[timing] a visitor's expired deadline doesn't fail another visitor's shared read", async () => {
        const { impl, calls } = slow(80);
        const root = createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 5000 });
        const hurried = root.withDeadline(Date.now() + 30);
        const [first, second] = await Promise.allSettled([hurried.resolve("/"), root.resolve("/")]);
        expect(calls).toHaveLength(1);
        expect(first.status).toBe("rejected");
        expect(first.reason).toMatchObject({ code: "unavailable", reason: "deadline" });
        if (second.status !== "fulfilled")
            throw second.reason;
        expect(second.value.kind).toBe("entry");
    });
    it("[timing] a visitor's expired deadline doesn't fail another visitor's shared site() read", async () => {
        const { impl, calls } = slow(80);
        const root = createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 5000 });
        const hurried = root.withDeadline(Date.now() + 30);
        const [first, second] = await Promise.allSettled([hurried.site(), root.site()]);
        expect(calls).toHaveLength(1);
        expect(first.status).toBe("rejected");
        expect(first.reason).toMatchObject({ code: "unavailable", reason: "deadline" });
        if (second.status !== "fulfilled")
            throw second.reason;
        expect(second.value.id).toBe("main");
        // The late answer filled the entry for the next caller.
        expect((await root.site()).id).toBe("main");
        expect(calls).toHaveLength(1);
    });
    it("[timing] a body that never finishes is unavailable/timeout, and unavailable/deadline when the deadline ends it", async () => {
        const body = () => {
            const calls = [];
            const impl = ((input) => {
                calls.push(String(input));
                const stream = new ReadableStream({ start() {
                        // Never ends: the body read waits for the attempt's timeout.
                    } });
                return Promise.resolve(new Response(stream, { status: 200, headers: { "content-type": "application/json" } }));
            });
            return { impl, calls };
        };
        const timedOut = body();
        const first = createClient({ baseUrl: "http://cms.example.com", schema, fetch: timedOut.impl, timeoutMs: 60, retries: 2 });
        const started = Date.now();
        const error = await first.resolve("/").catch((e) => e);
        expect(timedOut.calls).toHaveLength(1);
        expect(error).toMatchObject({ status: 0, code: "unavailable", reason: "timeout" });
        expect(Date.now() - started).toBeLessThan(2000);
        const limited = body();
        const second = createClient({ baseUrl: "http://cms.example.com", schema, fetch: limited.impl, timeoutMs: 5000, deadlineMs: 60 });
        const deadlineError = await second.resolve("/").catch((e) => e);
        expect(limited.calls).toHaveLength(1);
        expect(deadlineError).toMatchObject({ status: 0, code: "unavailable", reason: "deadline" });
    });
    it("[timing] a 502, 503, 504 or a dropped connection is still retried within the deadline", async () => {
        let round = 0;
        const answers = [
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
            return answers[round - 1]();
        });
        const cms = createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl, retries: 4, deadlineMs: 5000 });
        const page = await cms.resolve("/");
        expect(page.kind).toBe("entry");
        expect(round).toBe(5);
    });
    it("deadlineMs is not sent as a query parameter, and must be a number of milliseconds", async () => {
        const { impl, calls } = slow(1);
        const cms = createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl });
        await cms.resolve("/", { deadlineMs: 5000 });
        expect(calls[0]).not.toContain("deadline");
        expect(() => createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl, deadlineMs: -1 })).toThrow(TypeError);
        expect(() => cms.withDeadline(Number.NaN)).toThrow(TypeError);
    });
    it("[timing] a caller that gives up stops new callers joining its shared read, while those already waiting keep it", async () => {
        let calls = 0;
        const gates = [];
        const impl = (async () => {
            calls++;
            await new Promise((resolve) => gates.push(resolve));
            return json(resolved);
        });
        const root = createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 5000 });
        const hurried = root.withDeadline(Date.now() + 40);
        const first = hurried.resolve("/").then(() => null, (e) => e);
        const second = root.resolve("/");
        expect(calls).toBe(1);
        const firstError = await first;
        expect(firstError).toMatchObject({ code: "unavailable", reason: "deadline" });
        // A new caller starts a read of its own instead of joining the abandoned one.
        const third = root.resolve("/");
        await sleep(0);
        expect(calls).toBe(2);
        gates[0]();
        expect((await second).kind).toBe("entry");
        gates[1]();
        expect((await third).kind).toBe("entry");
    });
    it("[timing] a caller that gives up stops new callers joining its shared site() answer, while those already waiting keep it", async () => {
        let calls = 0;
        const gates = [];
        const impl = (async (input) => {
            const url = String(input);
            calls++;
            await new Promise((resolve) => gates.push(resolve));
            return json(url.includes("/resolve") ? resolved : site);
        });
        const root = createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 5000 });
        const hurried = root.withDeadline(Date.now() + 40);
        const first = hurried.site().then(() => null, (e) => e);
        const second = root.site();
        expect(calls).toBe(1);
        const firstError = await first;
        expect(firstError).toMatchObject({ code: "unavailable", reason: "deadline" });
        const third = root.site();
        await sleep(0);
        expect(calls).toBe(2);
        gates[0]();
        expect((await second).id).toBe("main");
        gates[1]();
        expect((await third).id).toBe("main");
    });
    it("[timing] giving up on a site() refresh answers with the last good answer, never drops it, and a late answer fills the entry", async () => {
        vi.useFakeTimers({ toFake: ["Date"] });
        try {
            let calls = 0;
            let mode = "ok";
            let release = null;
            const impl = (async () => {
                calls++;
                if (mode === "hang") {
                    return await new Promise((resolve) => {
                        release = () => resolve(json({ ...site, origin: "https://v2.example.com" }));
                    });
                }
                if (mode === "fail")
                    return new Response("", { status: 503 });
                return json({ ...site, origin: "https://v1.example.com" });
            });
            const root = createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 5000, retries: 0 });
            expect((await root.site()).origin).toBe("https://v1.example.com");
            expect(calls).toBe(1);
            vi.setSystemTime(Date.now() + 61_000);
            mode = "hang";
            const limited = root.withDeadline(Date.now() + 40);
            // The review's case 1: three views while the refresh hangs, all get the last good answer.
            expect((await limited.site()).origin).toBe("https://v1.example.com");
            expect((await limited.site()).origin).toBe("https://v1.example.com");
            expect((await limited.site()).origin).toBe("https://v1.example.com");
            expect(calls).toBe(2);
            // The late refresh answer fills the entry: the next view gets it without another request.
            release();
            await sleep(10);
            expect((await root.site()).origin).toBe("https://v2.example.com");
            expect(calls).toBe(2);
            // The review's case 2: a refresh that answers 503 still answers with the last good answer.
            vi.setSystemTime(Date.now() + 61_000);
            mode = "fail";
            expect((await root.site()).origin).toBe("https://v2.example.com");
            expect(calls).toBe(3);
        }
        finally {
            vi.useRealTimers();
        }
    });
    it("[timing] a site() refresh always slower than the limit still answers with the last good answer, from one request", async () => {
        vi.useFakeTimers({ toFake: ["Date"] });
        try {
            let calls = 0;
            let version = 1;
            const slowSite = (async () => {
                calls++;
                await sleep(150);
                return json({ ...site, origin: `https://v${version}.example.com` });
            });
            const root = createClient({ baseUrl: "http://cms.example.com", schema, fetch: slowSite, timeoutMs: 5000 });
            expect((await root.site()).origin).toBe("https://v1.example.com");
            expect(calls).toBe(1);
            vi.setSystemTime(Date.now() + 61_000);
            version = 2;
            const limited = root.withDeadline(Date.now() + 50);
            // The review's case 3: four views with a 50 ms limit over a 150 ms refresh: all answer, one refresh.
            for (let view = 0; view < 4; view++) {
                const answer = await limited.site();
                expect(["https://v1.example.com", "https://v2.example.com"]).toContain(answer.origin);
            }
            expect(calls).toBe(2);
            await sleep(120);
            // The late answer filled the entry for the next view.
            expect((await root.site()).origin).toBe("https://v2.example.com");
            expect(calls).toBe(2);
        }
        finally {
            vi.useRealTimers();
        }
    });
    it("[timing] a sites() list slower than the limit still gives site() the last good answer", async () => {
        vi.useFakeTimers({ toFake: ["Date"] });
        try {
            let calls = 0;
            let version = 1;
            const listCms = (async (input) => {
                const url = String(input);
                calls++;
                await sleep(150);
                if (url.endsWith("/api/query/v1/sites"))
                    return json({ items: [{ ...site, origin: `https://v${version}.example.com` }], meta: { cacheTags: [] } });
                return json({ ...site, origin: `https://v${version}.example.com` });
            });
            const root = createClient({ baseUrl: "http://cms.example.com", schema, fetch: listCms, timeoutMs: 5000 });
            // Fills the kept sites() list, which site() answers from.
            expect((await root.sites()).items[0].id).toBe("main");
            expect(calls).toBe(1);
            vi.setSystemTime(Date.now() + 61_000);
            version = 2;
            const limited = root.withDeadline(Date.now() + 50);
            for (let view = 0; view < 4; view++) {
                const answer = view === 0 ? (await limited.sites()).items[0] : await limited.site();
                expect(["https://v1.example.com", "https://v2.example.com"]).toContain(answer.origin);
            }
            // Only the warm-up and the one slow list request: never a resolve of /sites/main.
            expect(calls).toBe(2);
        }
        finally {
            vi.useRealTimers();
        }
    });
    it("[timing] the default 10 s limit and 10 s attempt timeout answer with the last good site() answer", async () => {
        vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout", "Date"] });
        try {
            let calls = 0;
            let hang = false;
            const impl = (async () => {
                calls++;
                if (hang) {
                    return await new Promise((resolve) => {
                        // The host would answer after the page's limit.
                        setTimeout(() => resolve(json({ ...site, origin: "https://v2.example.com" })), 15_000);
                    });
                }
                return json({ ...site, origin: "https://v1.example.com" });
            });
            const root = createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl });
            expect((await root.site()).origin).toBe("https://v1.example.com");
            vi.setSystemTime(Date.now() + 61_000);
            hang = true;
            // The page's deadline starts before the site() read does, as in a real page.
            const view = root.withDeadline(Date.now() + 10_000).site();
            await vi.advanceTimersByTimeAsync(10_000);
            expect((await view).origin).toBe("https://v1.example.com");
            expect(calls).toBe(2);
        }
        finally {
            vi.useRealTimers();
        }
    });
    it("[timing] a late first answer fills the entry a newer, still waiting read made, and the newer answer replaces it", async () => {
        const gates = [];
        const impl = (() => new Promise((resolve) => gates.push((origin) => resolve(json({ ...site, origin })))));
        const root = createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 5000 });
        const limited = () => root.withDeadline(Date.now() + 30).site();
        // A CMS slower than the limit and no answer yet: two views give up, each on a read of its own, a third waits.
        await expect(limited()).rejects.toMatchObject({ reason: "deadline" });
        await expect(limited()).rejects.toMatchObject({ reason: "deadline" });
        const third = root.withDeadline(Date.now() + 200).site();
        await sleep(0);
        expect(gates).toHaveLength(3);
        // The second read answers late: the third view, still waiting at its limit, and every new one get that answer.
        gates[1]("https://second.example.com");
        await sleep(0);
        expect((await root.site()).origin).toBe("https://second.example.com");
        // The first read answers later still, but it is older than what is kept.
        gates[0]("https://first.example.com");
        await sleep(0);
        expect((await root.site()).origin).toBe("https://second.example.com");
        expect((await third).origin).toBe("https://second.example.com");
        // The newest read's answer replaces it.
        gates[2]("https://third.example.com");
        await sleep(0);
        expect((await root.site()).origin).toBe("https://third.example.com");
        expect(gates).toHaveLength(3);
    });
    it("site() answers with its own last good answer when a sites() list in flight takes the whole limit", async () => {
        vi.useFakeTimers({ toFake: ["Date"] });
        try {
            const impl = ((input) => String(input).endsWith("/sites") ? new Promise(() => { }) : Promise.resolve(json(site)));
            const root = createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 5000 });
            expect((await root.site()).id).toBe("main");
            vi.setSystemTime(Date.now() + 61_000);
            const list = root.sites().catch(() => { });
            const view = root.withDeadline(Date.now() + 30).site();
            await sleep(5);
            vi.setSystemTime(Date.now() + 30);
            expect((await view).id).toBe("main");
            void list;
        }
        finally {
            vi.useRealTimers();
        }
    });
    it("[timing] a late answer does not replace a newer entry", async () => {
        const gates = [];
        const impl = (async () => {
            return await new Promise((resolve) => {
                gates.push(() => resolve(json({ ...site, origin: `https://v${gates.length}.example.com` })));
            });
        });
        const root = createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl, timeoutMs: 5000 });
        // The first (cold) refresh is abandoned at its limit: no good answer, so the entry is dropped.
        const first = root.withDeadline(Date.now() + 30).site().catch((e) => e);
        expect(await first).toMatchObject({ reason: "deadline" });
        // A second caller starts a newer read for the same entry.
        const second = root.site();
        await sleep(0);
        expect(gates).toHaveLength(2);
        // The older read answers late: it must not fill the entry the newer one is making.
        gates[0]();
        await sleep(10);
        gates[1]();
        expect((await second).origin).toBe("https://v2.example.com");
        // The next read gets the newer answer from the entry, with no third request.
        expect((await root.site()).origin).toBe("https://v2.example.com");
        expect(gates).toHaveLength(2);
    });
    it("[timing] 0 means no limit on a client, a call and withDeadline", async () => {
        const { impl, calls } = slow(5);
        const client = createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl, deadlineMs: 0 });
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
                createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl, deadlineMs: 1e10 }),
                createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl }).withDeadline(Date.now() + 1e10),
            ]) {
                expect((await client.resolve("/", { deadlineMs: 1e10 })).kind).toBe("entry");
            }
            expect(calls.length).toBe(2);
            expect(warn.mock.calls.map((args) => String(args[0])).filter((idea) => idea.includes("TimeoutOverflowWarning"))).toEqual([]);
        }
        finally {
            warn.mockRestore();
        }
    });
    it("[timing] a change feed is not limited by the client's deadline, unless the call asks for one", async () => {
        const impl = (async (input) => {
            const url = String(input);
            await sleep(url.includes("/feed") ? 80 : 5000);
            if (url.includes("/feed"))
                return json({ items: [], next: "1", more: false, meta: { cacheTags: [] } });
            return json(resolved);
        });
        const cms = createClient({ baseUrl: "http://cms.example.com", schema, fetch: impl, deadlineMs: 40, timeoutMs: 5000 });
        const feed = await cms.feed();
        expect(feed.items).toEqual([]);
        const page = await cms.resolve("/").catch((e) => e);
        expect(page).toMatchObject({ code: "unavailable", reason: "deadline" });
        const limited = await cms.feed({ deadlineMs: 20 }).catch((e) => e);
        expect(limited).toMatchObject({ code: "unavailable", reason: "deadline" });
    });
});
//# sourceMappingURL=deadline.test.js.map