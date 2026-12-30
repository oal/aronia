import { readFileSync } from "node:fs";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createCollector, looksAutomated } from "../src/collector.js";
import { ENTRY_HEADER, SITE_HEADER } from "../src/index.js";
const bots = JSON.parse(readFileSync(new URL("../../../tests/fixtures/statistics/bots.json", import.meta.url), "utf8"));
const secret = "ars_a-secret-nobody-may-see";
const entry = "0195f0e0-0000-7000-8000-000000000001";
const gptBot = bots.find((b) => b.userAgent.includes("GPTBot")).userAgent;
const firefox = bots.find((b) => b.userAgent.includes("Firefox")).userAgent;
const publicUrl = new URL("https://www.example.com/__aronia/collect");
const view = { type: "view", entry, locale: "en", entrance: true, referrer: "www.google.com", source: null };
let sent;
let answer;
let token;
const cms = async (input, init) => {
    const request = new Request(input, init);
    sent.push({ url: request.url, headers: request.headers, events: (await request.json()).events });
    return answer();
};
const make = () => createCollector({ url: () => "https://cms.example.com", token: () => token, fetch: cms });
function post(body, headers = {}, init = {}) {
    return new Request(publicUrl, {
        method: "POST",
        headers: { "content-type": "application/json", "sec-fetch-site": "same-origin", "user-agent": firefox, ...headers },
        body: typeof body === "string" ? body : JSON.stringify(body),
        ...init,
    });
}
const context = { publicUrl, site: async () => "main", preview: false };
const html = (headers = {}, status = 200) => new Response("<p>", { status, headers: { "content-type": "text/html; charset=utf-8", ...headers } });
const pageContext = { publicUrl: new URL("https://www.example.com/about?x=1"), site: null, preview: false };
const get = (headers = {}, method = "GET") => new Request(pageContext.publicUrl, { method, headers: { "user-agent": gptBot, ...headers } });
let warn;
beforeEach(() => {
    sent = [];
    answer = async () => new Response(null, { status: 204 });
    token = secret;
    warn = vi.spyOn(console, "warn").mockImplementation(() => { });
});
afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
});
describe("looksAutomated", () => {
    it.each(bots)("$automated: $userAgent", ({ userAgent, automated }) => expect(looksAutomated(userAgent)).toBe(automated));
    it("is false without a user agent", () => expect(looksAutomated(null)).toBe(false));
});
describe("POST /__aronia/collect", () => {
    it("leaves other paths alone", async () => {
        expect(await make().handle(new Request("https://www.example.com/"), { ...context, publicUrl: new URL("https://www.example.com/") })).toBeNull();
    });
    it("takes each of the browser's events, with the site and host beside its fields", async () => {
        const collector = make();
        const events = [
            view,
            { type: "view", entry, locale: "nb-NO", entrance: false, referrer: null, source: null },
            { type: "search", term: "parental leave", locale: "en", results: 5, click: null },
            { type: "search", term: "leave", locale: "en", results: 0, click: entry },
            { type: "searchClick", term: "leave", locale: "en", entry },
            { type: "missing", path: "/old-address" },
        ];
        for (const event of events) {
            const response = (await collector.handle(post(event), context));
            expect([response.status, response.headers.get("cache-control"), response.body]).toEqual([204, "no-store", null]);
        }
        await collector.flush();
        expect(sent).toHaveLength(1);
        expect(sent[0].url).toBe("https://cms.example.com/api/authoring/v1/statistics/collect");
        expect(sent[0].headers.get("authorization")).toBe(`Bearer ${secret}`);
        expect(sent[0].events).toEqual(events.map((event) => ({ ...event, site: "main", host: "www.example.com" })));
    });
    it("refuses what it must", async () => {
        const collector = make();
        const status = async (request) => (await collector.handle(request, context)).status;
        const without = ({ [Object.keys(view)[1]]: _, ...rest }) => rest;
        for (const body of [
            "", "{", "null", "[]", '"view"', "{}",
            { type: "fetch", path: "/", userAgent: gptBot },
            { type: "constructor" }, { type: "__proto__" },
            without(view),
            { ...view, extra: 1 },
            { ...view, entry: "home" },
            { ...view, entrance: "true" },
            { ...view, locale: "" },
            { ...view, locale: "e".repeat(36) },
            { ...view, referrer: "a".repeat(254) },
            { ...view, source: "a".repeat(101) },
            { type: "search", term: "a".repeat(201), locale: "en", results: 1, click: null },
            { type: "search", term: "a", locale: "en", results: -1, click: null },
            { type: "search", term: "a", locale: "en", results: 1.5, click: null },
            { type: "search", term: "a", locale: "en", results: 1_000_001, click: null },
            { type: "search", term: "a", locale: "en", results: 1 },
            { type: "missing", path: "old" },
            { type: "missing", path: "/" + "a".repeat(1024) },
            // Half a surrogate pair: the CMS would refuse the batch it is in.
            '{ "type": "missing", "path": "/\\ud800" }',
        ]) {
            expect(await status(post(body)), JSON.stringify(body)).toBe(400);
        }
        expect(await status(post(view, {}, { body: new Uint8Array([0x22, 0xff, 0x22]) }))).toBe(400);
        expect(await status(post(view, { "content-type": "text/plain" }))).toBe(415);
        expect(await status(post(" ".repeat(4097)))).toBe(413);
        // Without a length, as it is read.
        const stream = new ReadableStream({ pull: (c) => c.enqueue(new Uint8Array(1000).fill(0x20)) });
        expect(await status(post(view, {}, { body: stream, duplex: "half" }))).toBe(413);
        const wrongMethod = (await collector.handle(new Request(publicUrl), context));
        expect([wrongMethod.status, wrongMethod.headers.get("allow"), wrongMethod.headers.get("cache-control")]).toEqual([405, "POST", "no-store"]);
        await collector.flush();
        expect(sent).toEqual([]);
    });
    it("takes posts from the site's own pages only", async () => {
        const collector = make();
        const status = async (headers) => {
            const request = new Request(publicUrl, { method: "POST", headers: { "content-type": "application/json", ...headers }, body: JSON.stringify(view) });
            const response = (await collector.handle(request, context));
            expect([...response.headers.keys()].filter((name) => name.startsWith("access-control"))).toEqual([]);
            return response.status;
        };
        expect(await status({ "sec-fetch-site": "same-origin" })).toBe(204);
        for (const site of ["same-site", "cross-site", "none"])
            expect(await status({ "sec-fetch-site": site, origin: "https://www.example.com" })).toBe(403);
        expect(await status({ origin: "https://www.example.com" })).toBe(204);
        // Behind a proxy the scheme can be another; the port can't.
        expect(await status({ origin: "http://www.example.com" })).toBe(204);
        for (const origin of ["https://example.com", "https://www.example.com:8443", "null", ""])
            expect(await status({ origin }), origin).toBe(403);
        expect(await status({})).toBe(403);
    });
    it("answers the same and keeps nothing without a token, in a preview and for bots", async () => {
        const collector = make();
        expect((await collector.handle(post(view), { ...context, preview: true })).status).toBe(204);
        expect((await collector.handle(post(view, { "user-agent": gptBot }), context)).status).toBe(204);
        token = undefined;
        expect((await collector.handle(post(view), context)).status).toBe(204);
        token = secret;
        await collector.flush();
        expect(sent).toEqual([]);
    });
    it("doesn't wait for the site, and sends null for one it can't get", async () => {
        vi.useFakeTimers();
        const collector = make();
        expect((await collector.handle(post(view), { ...context, site: () => new Promise(() => { }) })).status).toBe(204);
        expect((await collector.handle(post(view), { ...context, site: () => Promise.reject(new Error("down")) })).status).toBe(204);
        const flushed = collector.flush();
        await vi.advanceTimersByTimeAsync(2000);
        await flushed;
        expect(sent.flatMap((s) => s.events).map((e) => e["site"])).toEqual([null, null]);
    });
});
describe("a page's response", () => {
    it("counts a bot's fetch of an entry or of a missing address", async () => {
        const collector = make();
        collector.page(get(), html({ [ENTRY_HEADER]: `${entry};en`, [SITE_HEADER]: "docs" }), { ...pageContext, site: "main" });
        collector.page(get(), new Response(null, { status: 304, headers: { [ENTRY_HEADER]: `${entry};en` } }), { ...pageContext, site: "main" });
        collector.page(get({ "user-agent": gptBot + "x".repeat(600) }), html({}, 404), pageContext);
        await collector.flush();
        expect(sent[0].events).toEqual([
            { type: "fetch", site: "docs", host: "www.example.com", userAgent: gptBot, entry, locale: "en" },
            { type: "fetch", site: "main", host: "www.example.com", userAgent: gptBot, entry, locale: "en" },
            { type: "fetch", site: null, host: "www.example.com", userAgent: (gptBot + "x".repeat(600)).slice(0, 512), path: "/about" },
        ]);
    });
    it("counts nothing else", async () => {
        const collector = make();
        const page = () => html({ [ENTRY_HEADER]: `${entry};en` });
        collector.page(get({ "user-agent": firefox }), page(), pageContext);
        collector.page(get({}, "HEAD"), page(), pageContext);
        collector.page(get({ "sec-purpose": "prefetch;prerender" }), page(), pageContext);
        collector.page(get({ purpose: "prefetch" }), page(), pageContext);
        collector.page(get(), page(), { ...pageContext, preview: true });
        collector.page(get(), html(), pageContext);
        // A client-side navigation's data, which carries the page's headers too.
        collector.page(get(), Response.json({}, { headers: { [ENTRY_HEADER]: `${entry};en` } }), pageContext);
        for (const status of [301, 401, 403, 500, 503])
            collector.page(get(), html({ [ENTRY_HEADER]: `${entry};en` }, status), pageContext);
        collector.page(get(), new Response("no", { status: 404, headers: { "content-type": "text/plain" } }), pageContext);
        collector.page(get(), html({}, 404), { ...pageContext, publicUrl: new URL("https://www.example.com/" + "a".repeat(1024)) });
        token = undefined;
        collector.page(get(), page(), pageContext);
        token = secret;
        await collector.flush();
        expect(sent).toEqual([]);
    });
});
describe("sending", () => {
    const bot = (collector, times = 1) => {
        for (let i = 0; i < times; i++)
            collector.page(get(), html({ [ENTRY_HEADER]: `${entry};en` }), pageContext);
    };
    it("goes when 100 wait, or 10 seconds after the first", async () => {
        vi.useFakeTimers();
        const collector = make();
        bot(collector, 99);
        await vi.advanceTimersByTimeAsync(9999);
        expect(sent).toHaveLength(0);
        await vi.advanceTimersByTimeAsync(1);
        expect(sent.map((s) => s.events.length)).toEqual([99]);
        bot(collector, 100);
        await vi.advanceTimersByTimeAsync(0);
        expect(sent.map((s) => s.events.length)).toEqual([99, 100]);
    });
    it("looks at the clock at each event, where timers stop between requests", async () => {
        vi.useFakeTimers({ toFake: ["Date", "performance"] });
        vi.spyOn(globalThis, "setTimeout").mockReturnValue(0);
        const collector = make();
        bot(collector);
        vi.advanceTimersByTime(10_000);
        bot(collector);
        vi.mocked(setTimeout).mockRestore();
        await collector.flush();
        expect(sent.map((s) => s.events.length)).toEqual([2]);
    });
    it("goes on sending, pausing and warning when the clock is set back or far ahead", async () => {
        vi.useFakeTimers();
        const timers = vi.spyOn(globalThis, "setTimeout");
        const collector = make();
        const start = Date.now();
        bot(collector);
        vi.setSystemTime(start - 3_600_000);
        await vi.advanceTimersByTimeAsync(5000);
        bot(collector);
        await vi.advanceTimersByTimeAsync(5000);
        expect(sent.map((s) => s.events.length)).toEqual([2]);
        // A year back, a wait worked out from the clock would be more than a timer takes, and be none at all.
        bot(collector);
        vi.setSystemTime(start - 365 * 86_400_000);
        await vi.advanceTimersByTimeAsync(1000);
        bot(collector);
        await vi.advanceTimersByTimeAsync(9000);
        expect(sent.map((s) => s.events.length)).toEqual([2, 2]);
        expect(Math.max(...timers.mock.calls.map(([, wait]) => wait ?? 0))).toBeLessThanOrEqual(10_000);
        // Refused: five minutes by the time that passes, not by the clock's.
        answer = async () => new Response("no", { status: 401 });
        bot(collector, 100);
        await vi.advanceTimersByTimeAsync(0);
        vi.setSystemTime(start - 730 * 86_400_000);
        answer = async () => new Response(null, { status: 204 });
        await vi.advanceTimersByTimeAsync(5 * 60_000);
        bot(collector, 100);
        await vi.advanceTimersByTimeAsync(0);
        expect(sent.map((s) => s.events.length)).toEqual([2, 2, 100, 100]);
        expect(warn).toHaveBeenCalledTimes(1);
        answer = async () => new Response("no", { status: 500 });
        await vi.advanceTimersByTimeAsync(5 * 60_000);
        bot(collector, 100);
        await vi.advanceTimersByTimeAsync(0);
        expect(warn).toHaveBeenCalledTimes(2);
    });
    it("keeps a batch under the CMS's limit, however long its events are", async () => {
        const collector = make();
        for (let i = 0; i < 99; i++)
            await collector.handle(post({ type: "missing", path: "/" + "ł".repeat(1023) }), context);
        await collector.flush();
        expect(sent.reduce((n, s) => n + s.events.length, 0)).toBe(99);
        for (const { events } of sent)
            expect(new TextEncoder().encode(JSON.stringify({ events })).length).toBeLessThanOrEqual(262_144);
    });
    it("drops a batch the CMS doesn't take, waits for nothing, asks one at a time and warns once, without the token", async () => {
        vi.useFakeTimers();
        let open = 0;
        let most = 0;
        const answers = [
            () => Promise.resolve(new Response("no", { status: 500 })),
            () => Promise.reject(new TypeError(`Invalid header value: Bearer ${secret}`)),
            // Never an answer: let go of after two seconds.
            () => new Promise(() => setTimeout(() => open--, 1999)),
            () => new Promise((resolve) => setTimeout(() => resolve(new Response(null, { status: 204 })), 1500)),
        ];
        const pick = answers.values();
        answer = async () => {
            most = Math.max(most, ++open);
            return pick.next().value().finally(() => open--);
        };
        const collector = make();
        const before = performance.now();
        bot(collector, 400);
        expect(performance.now() - before).toBeLessThan(200);
        await vi.advanceTimersByTimeAsync(10_000);
        expect(sent.map((s) => s.events.length)).toEqual([100, 100, 100, 100]);
        expect(most).toBe(1);
        expect(warn).toHaveBeenCalledTimes(1);
        expect(String(warn.mock.calls)).toContain("status 500");
        expect(JSON.stringify(warn.mock.calls)).not.toContain(secret);
        await vi.advanceTimersByTimeAsync(10 * 60_000);
        answer = () => Promise.reject(new TypeError(`Bearer ${secret}`));
        bot(collector);
        await vi.advanceTimersByTimeAsync(10_000);
        expect(warn).toHaveBeenCalledTimes(2);
        expect(JSON.stringify(warn.mock.calls)).not.toContain(secret);
    });
    it("keeps at most 1 000 while the CMS is slow", async () => {
        let release = () => { };
        answer = () => new Promise((resolve) => (release = () => resolve(new Response(null, { status: 204 }))));
        const collector = make();
        bot(collector, 2000);
        await vi.waitFor(() => expect(sent).toHaveLength(1));
        answer = async () => new Response(null, { status: 204 });
        release();
        await collector.flush();
        expect(sent.reduce((n, s) => n + s.events.length, 0)).toBe(1100);
    });
    it.each([401, 403])("stops for five minutes after a %i", async (status) => {
        vi.useFakeTimers();
        answer = async () => new Response("no", { status });
        const collector = make();
        bot(collector, 250);
        await vi.advanceTimersByTimeAsync(0);
        bot(collector, 250);
        await vi.advanceTimersByTimeAsync(4 * 60_000);
        expect(sent).toHaveLength(1);
        expect((await collector.handle(post(view), context)).status).toBe(204);
        answer = async () => new Response(null, { status: 204 });
        await vi.advanceTimersByTimeAsync(60_000);
        bot(collector);
        await vi.advanceTimersByTimeAsync(10_000);
        expect(sent.map((s) => s.events.length)).toEqual([100, 1]);
    });
});
//# sourceMappingURL=collector.test.js.map