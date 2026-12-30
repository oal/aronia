import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { applyCacheLimit, cacheLifetimeSeconds, checkCacheLimit, createPageCacheLimit, createTagCache, LIMITED_HEADER, MAX_CACHE_LIMIT_SECONDS, PAGE_CACHE_LIMIT_HEADER, } from "../src/index.js";
const cases = JSON.parse(readFileSync(new URL("../../../tests/fixtures/cache/cases.json", import.meta.url), "utf8"));
describe("the page cache limit rule", () => {
    it.each(cases.limits)("limits: $name", ({ cacheControl, limitSeconds, expected }) => {
        expect(applyCacheLimit(cacheControl, limitSeconds)).toBe(expected);
    });
    it.each(cases.lifetimes)("lifetime: $name", ({ cacheControl, seconds }) => {
        expect(cacheLifetimeSeconds(cacheControl)).toBe(seconds);
    });
    it("takes zero, a negative number and under a second as don't cache, refuses what isn't finite and clamps a huge one", () => {
        for (const seconds of [0, -1, -60, 0.5])
            expect(checkCacheLimit(seconds)).toBe(0);
        for (const seconds of [Number.NaN, Number.POSITIVE_INFINITY, Number.NEGATIVE_INFINITY]) {
            expect(() => checkCacheLimit(seconds)).toThrow(RangeError);
        }
        expect(checkCacheLimit(1)).toBe(1);
        expect(checkCacheLimit(1.9)).toBe(1);
        expect(checkCacheLimit(999999999999)).toBe(MAX_CACHE_LIMIT_SECONDS);
    });
});
describe("a page's limit while it is made", () => {
    it("keeps the shortest limit whichever came first, and names who set it", () => {
        for (const order of [[3600, 600, 7200], [600, 3600], [7200, 600]]) {
            const limit = createPageCacheLimit({ development: true });
            const names = ["ArticleTemplate", "LatestArticles", "MainLayout"];
            order.forEach((seconds, i) => limit.atMost(seconds, names[i % names.length]));
            expect(limit.seconds).toBe(600);
            expect(limit.apply("public, max-age=0, s-maxage=31536000, stale-while-revalidate=60")).toBe("public, max-age=0, s-maxage=600, stale-while-revalidate=0");
            expect(limit.describe()).toBe(`600; set by ${names[order.indexOf(600)]}`);
        }
    });
    it("lists everyone who set the winning limit, and keeps private/no-store", () => {
        const limit = createPageCacheLimit({ development: true });
        limit.atMost(600, "ArticleTemplate");
        limit.atMost(600, "LatestArticles");
        expect(limit.describe()).toBe("600; set by ArticleTemplate, LatestArticles");
        expect(limit.apply("private, max-age=31536000")).toBe("private, max-age=31536000");
        expect(limit.apply("no-store")).toBe("no-store");
    });
    it("refuses a limit after the headers are sent in development and ignores it otherwise", () => {
        const dev = createPageCacheLimit({ development: true });
        const prod = createPageCacheLimit({ development: false });
        for (const limit of [dev, prod]) {
            limit.atMost(3600, "Page");
            limit.close();
        }
        expect(() => dev.atMost(60, "LateComponent")).toThrow(/after the response headers were sent/);
        expect(dev.seconds).toBe(3600);
        expect(() => prod.atMost(60, "LateComponent")).not.toThrow();
        expect(prod.seconds).toBe(3600);
    });
    it("applies no limit when nothing set one", () => {
        const limit = createPageCacheLimit({ development: true });
        expect(limit.seconds).toBeNull();
        expect(limit.describe()).toBeNull();
        expect(limit.apply("public, max-age=0, s-maxage=31536000, stale-while-revalidate=60")).toBe("public, max-age=0, s-maxage=31536000, stale-while-revalidate=60");
    });
    it("names the calling module when no name is given in development", () => {
        const limit = createPageCacheLimit({ development: true });
        limit.atMost(60);
        expect(limit.describe()).toMatch(/^60; set by test\/cache-limit\.test\.ts$/);
    });
});
describe("the tag cache follows a limited page's Cache-Control and reports Age", () => {
    const page = (headers, body = "page") => async () => new Response(body, { status: 200, headers: { "Cache-Tag": "e:1", [LIMITED_HEADER]: "3600", ...headers } });
    it("keeps a page no longer than its s-maxage, even with a longer ttl, and sends Age on a hit", async () => {
        let time = 0;
        const cache = createTagCache({ ttlMs: 60 * 60 * 1000, now: () => time });
        const request = new Request("https://www.example.com/news");
        const render = page({ "Cache-Control": "public, max-age=0, s-maxage=30, stale-while-revalidate=0" });
        expect((await cache.handle(request, render)).headers.get("X-Aronia-Cache")).toBe("miss");
        time = 10_000;
        const hit = await cache.handle(request, render);
        expect([hit.headers.get("X-Aronia-Cache"), hit.headers.get("Age")]).toEqual(["hit", "10"]);
        time = 29_000;
        expect((await cache.handle(request, render)).headers.get("X-Aronia-Cache")).toBe("hit");
        time = 30_000;
        const expired = await cache.handle(request, render);
        expect([expired.headers.get("X-Aronia-Cache"), expired.headers.get("Age")]).toEqual(["miss", null]);
    });
    it("keeps a limited page no longer than its limit, also with no Cache-Control or a longer one", async () => {
        let time = 0;
        const cache = createTagCache({ ttlMs: 60 * 60 * 1000, now: () => time });
        for (const [path, headers] of [["/own", {}], ["/long", { "Cache-Control": "public, s-maxage=600" }]]) {
            const render = page({ [LIMITED_HEADER]: "2", ...headers });
            const request = new Request(`https://www.example.com${path}`);
            time = 0;
            await cache.handle(request, render);
            time = 1_000;
            expect((await cache.handle(request, render)).headers.get("X-Aronia-Cache")).toBe("hit");
            time = 2_000;
            expect((await cache.handle(request, render)).headers.get("X-Aronia-Cache")).toBe("miss");
        }
    });
    it("counts the Age a limited page comes with against its limit", async () => {
        let time = 10_000;
        const cache = createTagCache({ now: () => time });
        const request = new Request("https://www.example.com/rewrites");
        const render = page({ [LIMITED_HEADER]: "5", Age: "3" });
        await cache.handle(request, render);
        time += 1_000;
        const hit = await cache.handle(request, render);
        expect([hit.headers.get("X-Aronia-Cache"), hit.headers.get("Age")]).toEqual(["hit", "4"]);
        time += 1_000;
        expect((await cache.handle(request, render)).headers.get("X-Aronia-Cache")).toBe("miss");
    });
    it("uses max-age when there is no s-maxage, keeps a limited page with max-age=0 alone, and never s-maxage=0", async () => {
        let time = 0;
        const cache = createTagCache({ ttlMs: 60 * 60 * 1000, now: () => time });
        const request = new Request("https://www.example.com/news");
        await cache.handle(request, page({ "Cache-Control": "public, max-age=60" }));
        time = 59_000;
        expect((await cache.handle(request, page({ "Cache-Control": "public, max-age=60" }))).headers.get("X-Aronia-Cache")).toBe("hit");
        time = 60_000;
        expect((await cache.handle(request, page({ "Cache-Control": "public, max-age=60" }))).headers.get("X-Aronia-Cache")).toBe("miss");
        const zero = createTagCache({ now: () => time });
        expect((await zero.handle(new Request("https://www.example.com/a"), page({ "Cache-Control": "public, max-age=0, s-maxage=0" }))).headers.get("X-Aronia-Cache")).toBeNull();
        expect(zero.size).toBe(0);
        // A site that has browsers ask again, with a limit of an hour, keeps its page cache.
        expect((await zero.handle(new Request("https://www.example.com/b"), page({ "Cache-Control": "public, max-age=0" }))).headers.get("X-Aronia-Cache")).toBe("miss");
        expect(zero.size).toBe(1);
    });
    it("keeps a page without a limit for the ttl, whatever its Cache-Control says, and adds no Age", async () => {
        let time = 0;
        const cache = createTagCache({ ttlMs: 60_000, now: () => time });
        const render = async () => new Response("page", { headers: { "Cache-Tag": "e:1", "Cache-Control": "public, max-age=0" } });
        const request = new Request("https://www.example.com/news");
        await cache.handle(request, render);
        time = 59_000;
        const hit = await cache.handle(request, render);
        expect([hit.headers.get("X-Aronia-Cache"), hit.headers.get("Age")]).toEqual(["hit", null]);
    });
    it("keeps the ttl as the upper limit when Cache-Control allows longer, and uses the ttl when none is set", async () => {
        let time = 0;
        const cache = createTagCache({ ttlMs: 20_000, now: () => time });
        const request = new Request("https://www.example.com/news");
        await cache.handle(request, page({ "Cache-Control": "public, max-age=0, s-maxage=600" }));
        time = 19_000;
        expect((await cache.handle(request, page({ "Cache-Control": "public, max-age=0, s-maxage=600" }))).headers.get("X-Aronia-Cache")).toBe("hit");
        time = 20_000;
        expect((await cache.handle(request, page({ "Cache-Control": "public, max-age=0, s-maxage=600" }))).headers.get("X-Aronia-Cache")).toBe("miss");
        const plain = createTagCache({ ttlMs: 20_000, now: () => time });
        await plain.handle(new Request("https://www.example.com/plain"), page({}));
        time += 10_000;
        expect((await plain.handle(new Request("https://www.example.com/plain"), page({}))).headers.get("X-Aronia-Cache")).toBe("hit");
        time += 10_000;
        expect((await plain.handle(new Request("https://www.example.com/plain"), page({}))).headers.get("X-Aronia-Cache")).toBe("miss");
    });
});
describe("the development header name", () => {
    it("is the one the adapters and Razor send", () => {
        expect(PAGE_CACHE_LIMIT_HEADER).toBe("X-Aronia-Cache-Limit");
    });
});
//# sourceMappingURL=cache-limit.test.js.map