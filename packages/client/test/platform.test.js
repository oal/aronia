import { describe, expect, expectTypeOf, it } from "vitest";
import { budgetTags, createTagCache, DEFAULT_WIDTHS, focalPosition, handleRevalidate, createRevalidateHandler, imageSize, imageSrcSet, imageUrl, presetOf, presetsOf, shareImageOf, signWebhook, verifyWebhook, WebhookVerificationError, } from "../src/index.js";
const hero = {
    id: "0195f0e0-0000-7000-8000-000000000001",
    type: "image",
    sys: { title: "Lake", url: null },
    url: "https://media.example.com/api/query/v1/assets/0195f0e0-0000-7000-8000-000000000001/lake.jpg?v=0123456789ab",
    mediaType: "image/jpeg",
    width: 1200,
    height: 800,
    alt: "A lake at dawn",
    focalPoint: { x: 0.25, y: 0.5 },
    placeholder: null,
};
describe("image URLs", () => {
    it("append transform parameters within the unsigned policy", () => {
        expect(imageUrl(hero, { width: 640, format: "webp" })).toBe(`${hero.url}&w=640&fmt=webp`);
        expect(imageUrl(hero, { preset: "card", width: 384, dpr: 2 })).toBe(`${hero.url}&preset=card&w=384&dpr=2`);
        expect(imageUrl(hero)).toBe(hero.url);
        expect(imageUrl({ ...hero, mediaType: "image/svg+xml" }, { width: 640 })).toBe(hero.url);
        expect(imageUrl({ ...hero, url: null })).toBeNull();
    });
    it("offer width buckets up to the image's width (the server never enlarges)", () => {
        expect(imageSrcSet(hero, { format: "webp", widths: [256, 640, 1200, 1600] })).toBe(`${hero.url}&w=256&fmt=webp 256w, ${hero.url}&w=640&fmt=webp 640w, ${hero.url}&w=1200&fmt=webp 1200w`);
        expect(imageSrcSet(hero, { preset: "card", presetInfo: { width: 640, height: 360 }, widths: [256, 640, 1200] })).toBe(`${hero.url}&preset=card&w=256 256w, ${hero.url}&preset=card&w=640 640w`);
        expect(imageSrcSet({ ...hero, mediaType: "video/mp4" })).toBeNull();
    });
    it("size presets and focal points", () => {
        expect(imageSize(hero, { width: 640, height: 360 })).toEqual({ width: 640, height: 360 });
        expect(imageSize({ ...hero, width: 320, height: 200 }, { width: 640, height: 360 })).toEqual({ width: 320, height: 180 });
        expect(imageSize(hero)).toEqual({ width: 1200, height: 800 });
        expect(focalPosition(hero.focalPoint)).toBe("25% 50%");
        expect(focalPosition(null)).toBeUndefined();
    });
    it("looks up presets whose model sets only one dimension", () => {
        // What codegen writes for presets without a height or width: both properties are present, null when unset.
        const schema = {
            presets: {
                content: { width: 1076, height: null, fit: "cover", formats: ["webp", "jpeg"] },
                banner: { width: null, height: 400, fit: "cover", formats: ["webp", "jpeg"] },
                card: { width: 640, height: 360, fit: "cover", formats: ["webp", "jpeg"] },
            },
        };
        expect(presetOf(schema, "content")).toEqual({ name: "content", width: 1076, height: null, fit: "cover", formats: ["webp", "jpeg"] });
        expect(presetOf(schema, "banner")).toEqual({ name: "banner", width: null, height: 400, fit: "cover", formats: ["webp", "jpeg"] });
        expectTypeOf(presetOf(schema, "content")).toEqualTypeOf();
        expectTypeOf(presetOf(schema, "banner")).toEqualTypeOf();
        expectTypeOf(presetOf(schema, "content").width).toEqualTypeOf();
        expectTypeOf(presetOf(schema, "content").height).toEqualTypeOf();
        const content = presetOf(schema, "content");
        expect(imageSize(hero, content)).toEqual({ width: 1076, height: 717 });
        // @ts-expect-error an unknown preset is a compile error
        expect(() => presetOf(schema, "wide")).toThrow(TypeError);
    });
    it("lists every preset by name, typed, with an unknown name a compile error", () => {
        const schema = {
            presets: {
                content: { width: 1076, height: null, fit: "cover", formats: ["webp", "jpeg"] },
                card: { width: 640, height: 360, fit: "cover", formats: ["webp", "jpeg"] },
            },
        };
        const presets = presetsOf(schema);
        expect(presets).toEqual({
            content: { name: "content", width: 1076, height: null, fit: "cover", formats: ["webp", "jpeg"] },
            card: { name: "card", width: 640, height: 360, fit: "cover", formats: ["webp", "jpeg"] },
        });
        expectTypeOf(presets.content).toEqualTypeOf();
        expectTypeOf(presets.card).toEqualTypeOf();
        // @ts-expect-error an unknown preset is a compile error
        void presets.wide;
    });
    it("makes a share image in JPEG or PNG with its alt text and size, from an asset and an optional preset", () => {
        const plain = shareImageOf(hero);
        expect(plain).toEqual({ url: `${hero.url}&w=1200&fmt=jpeg`, alt: "A lake at dawn", width: 1200, height: 800 });
        // Without a preset, the URL stays unsigned with a width bucket, and its size is the bucket scaled to the file.
        expect(DEFAULT_WIDTHS).toContain(1200);
        expect(shareImageOf({ ...hero, width: 800, height: 600 })).toEqual({
            url: `${hero.url}&w=750&fmt=jpeg`,
            alt: "A lake at dawn",
            width: 750,
            height: 562,
        });
        expect(shareImageOf(hero, { name: "card", width: 640, height: 360, fit: "cover", formats: ["webp", "jpeg"] })).toEqual({
            url: `${hero.url}&preset=card&fmt=jpeg`,
            alt: "A lake at dawn",
            width: 640,
            height: 360,
        });
        // A preset that lists PNG gives PNG, one without formats gives JPEG, and one that gives neither JPEG nor PNG gives none.
        expect(shareImageOf(hero, { name: "lossless", width: 640, height: 360, formats: ["png"] })?.url).toBe(`${hero.url}&preset=lossless&fmt=png`);
        expect(shareImageOf(hero, { name: "default", width: 640, height: 360 })?.url).toBe(`${hero.url}&preset=default&fmt=jpeg`);
        expect(shareImageOf(hero, { name: "web", width: 640, height: 360, formats: ["webp"] })).toBeNull();
        expect(shareImageOf(hero, { name: "modern", width: 640, height: 360, formats: ["avif", "webp"] })).toBeNull();
        // An SVG (or anything the host doesn't transform) gives none, as does an asset without a file.
        expect(shareImageOf({ ...hero, mediaType: "image/svg+xml" })).toBeNull();
        expect(shareImageOf({ ...hero, url: null })).toBeNull();
        expect(shareImageOf(null)).toBeNull();
    });
});
describe("revalidate webhooks", () => {
    const secret = "whsec_" + btoa("a-secret-of-thirty-two-bytes-ok!");
    const body = JSON.stringify({
        type: "aronia.revalidate",
        timestamp: "2027-03-01T09:30:00Z",
        data: { tags: ["e:1", "r:main:en"], event: { id: "x", type: "changeset.published", at: "2027-03-01T09:30:00Z" }, part: 1, parts: 1 },
    });
    async function request(timestamp, signature) {
        return new Request("https://www.example.com/__aronia/revalidate", {
            method: "POST",
            body,
            headers: { "webhook-id": "msg_1", "webhook-timestamp": String(timestamp), "webhook-signature": signature ?? (await signWebhook(secret, "msg_1", timestamp, body)) },
        });
    }
    it("verify the signature over the raw body and the timestamp window", async () => {
        const now = Math.floor(Date.now() / 1000);
        await expect(verifyWebhook((await request(now)).headers, body, { secret })).resolves.toBeUndefined();
        await expect(verifyWebhook((await request(now)).headers, body + " ", { secret })).rejects.toBeInstanceOf(WebhookVerificationError);
        await expect(verifyWebhook((await request(now - 600)).headers, body, { secret })).rejects.toThrow(/timestamp/);
        // Rotated secrets: any one of several signatures matches.
        const both = `v1,bm9wZQ== ${await signWebhook(secret, "msg_1", now, body)}`;
        await expect(verifyWebhook((await request(now, both)).headers, body, { secret })).resolves.toBeUndefined();
    });
    it("purge the payload's tags and answer 204, or 401 when it isn't signed", async () => {
        const purged = [];
        const now = Math.floor(Date.now() / 1000);
        const ok = await handleRevalidate(await request(now), { secret, purge: (tags) => void purged.push(...tags) });
        expect(ok.status).toBe(204);
        expect(purged).toEqual(["e:1", "r:main:en"]);
        const bad = await handleRevalidate(await request(now, "v1,AAAA"), { secret, purge: () => { } });
        expect(bad.status).toBe(401);
        expect((await handleRevalidate(new Request("https://www.example.com/x"), { secret, purge: () => { } })).status).toBe(405);
    });
    it("check the headers and timestamp before reading the body, and cap the body (413)", async () => {
        const now = Math.floor(Date.now() / 1000);
        let pulled = false;
        const stream = new ReadableStream({ pull: () => void (pulled = true) }, { highWaterMark: 0 });
        const stale = new Request("https://www.example.com/__aronia/revalidate", {
            method: "POST",
            body: stream,
            duplex: "half",
            headers: { "webhook-id": "msg_2", "webhook-timestamp": String(now - 3600), "webhook-signature": "v1,AAAA" },
        });
        expect((await handleRevalidate(stale, { secret, purge: () => { } })).status).toBe(401);
        expect(pulled).toBe(false);
        const big = "x".repeat(2048);
        const large = new Request("https://www.example.com/__aronia/revalidate", {
            method: "POST",
            body: big,
            headers: { "webhook-id": "msg_3", "webhook-timestamp": String(now), "webhook-signature": await signWebhook(secret, "msg_3", now, big) },
        });
        expect((await handleRevalidate(large, { secret, purge: () => { }, maxBodyBytes: 1024 })).status).toBe(413);
    });
    it("purge a message id once within the window (a replay is answered 204 without purging)", async () => {
        let purges = 0;
        const now = Math.floor(Date.now() / 1000);
        const handler = createRevalidateHandler({ secret, purge: () => void purges++ });
        expect((await handler(await request(now))).status).toBe(204);
        expect((await handler(await request(now))).status).toBe(204);
        expect(purges).toBe(1);
        // A failed purge isn't remembered, so the retry purges.
        let fail = true;
        const flaky = createRevalidateHandler({ secret, purge: () => { if (fail)
                throw new Error("CDN down"); purges++; } });
        await expect(flaky(await request(now))).rejects.toThrow("CDN down");
        fail = false;
        expect((await flaky(await request(now))).status).toBe(204);
        expect(purges).toBe(2);
    });
});
describe("the tag cache", () => {
    function page(tags, body, init = {}) {
        return async () => new Response(body, { status: 200, ...init, headers: { "Cache-Tag": tags, ...init.headers } });
    }
    it("caps tags over the budget to the sites' s: and x: tags, taking sites from the tags and the caller", () => {
        expect(budgetTags(["e:1", "r:main:en"], [], 5)).toEqual(["e:1", "r:main:en"]);
        expect(budgetTags(["e:1", "r:main:en", "l:docs:article:nb", "s:hosts", "x:other", "e:2"], [], 2)).toEqual([
            "s:main", "x:main", "s:docs", "x:docs", "s:hosts", "x:hosts", "s:other", "x:other",
        ]);
        expect(budgetTags(["e:1", "e:2", "e:3"], ["main"], 2)).toEqual(["s:main", "x:main"]);
        // No site known: keep the first tags rather than collapsing a non-empty set to nothing. A budget below 1 keeps one.
        expect(budgetTags(["e:1", "e:2"], [], 1)).toEqual(["e:1"]);
        expect(budgetTags(["e:1"], ["main"], 0)).toEqual(["e:1"]);
        expect(budgetTags(["e:1", "e:2"], [], 0)).toEqual(["e:1"]);
    });
    it("keeps an e:-only page over the budget purgeable, with the bound site or without one", async () => {
        const render = (version) => async () => new Response(`v${version.value}`, { status: 200, headers: { "Cache-Tag": "e:1,e:2" } });
        // Without a site the fallback keeps the first tags.
        const bare = createTagCache({ maxTags: 1 });
        const version = { value: 1 };
        const bareRequest = new Request("https://www.example.com/by-id");
        const first = await bare.handle(bareRequest, render(version));
        expect(first.headers.get("Cache-Tag")).toBe("e:1");
        expect(bare.size).toBe(1);
        expect(bare.purge(["e:1"])).toBe(1);
        version.value = 2;
        expect(await (await bare.handle(bareRequest, render(version))).text()).toBe("v2");
        // With the bound site (a hook here, as Astro passes its request's site) the page collapses to s: and x:.
        const bound = createTagCache({ maxTags: 1, site: (request) => (request.headers.has("x-site") ? "docs" : "main") });
        const boundRequest = new Request("https://www.example.com/by-id");
        const collapsed = await bound.handle(boundRequest, render(version));
        expect(collapsed.headers.get("Cache-Tag")).toBe("s:main,x:main");
        expect(bound.size).toBe(1);
        // The page's site comes from the tags it shipped with, so s:main drops it.
        expect(bound.purge(["s:main"])).toBe(1);
        const docs = await bound.handle(new Request("https://www.example.com/by-id", { headers: { "x-site": "docs" } }), render(version));
        expect(docs.headers.get("Cache-Tag")).toBe("s:docs,x:docs");
        expect(bound.purge(["x:docs"])).toBe(1);
    });
    it("keeps a large page's full tags indexed, caps its header, and purges by an underlying e: tag or the budget tag", async () => {
        const cache = createTagCache();
        const tags = ["r:main:en", ...Array.from({ length: 500 }, (_, i) => `e:${String(i).padStart(36, "0")}`)];
        let renders = 0;
        const render = async () => {
            renders++;
            return new Response(`v${renders}`, { status: 200, headers: { "Cache-Tag": tags.join(",") } });
        };
        const request = new Request("https://www.example.com/search");
        const first = await cache.handle(request, render);
        expect(first.headers.get("Cache-Tag")).toBe("s:main,x:main");
        expect((first.headers.get("Cache-Tag") ?? "").length).toBeLessThan(8 * 1024);
        expect(await first.text()).toBe("v1");
        // A kept page still drops when one of the e: tags it was indexed by is purged.
        expect(cache.size).toBe(1);
        expect(cache.purge(["e:0".padEnd(38, "0")])).toBe(1);
        expect(cache.size).toBe(0);
        expect(await (await cache.handle(request, render)).text()).toBe("v2");
        // The header's x: tag purges the collapsed page too.
        expect(cache.purge(["x:main"])).toBe(1);
        expect(cache.size).toBe(0);
    });
    it("serves a page until a purge names one of its tags", async () => {
        let renders = 0;
        const cache = createTagCache();
        const render = async () => {
            renders++;
            return page("e:1,r:main:en", `v${renders}`)();
        };
        const get = () => cache.handle(new Request("https://www.example.com/news"), render);
        expect(await (await get()).text()).toBe("v1");
        const hit = await get();
        expect(hit.headers.get("X-Aronia-Cache")).toBe("hit");
        expect(await hit.text()).toBe("v1");
        expect(cache.purge(["e:2"])).toBe(0);
        expect(cache.purge(["e:1"])).toBe(1);
        expect(await (await get()).text()).toBe("v2");
        expect(cache.purge(["s:main"])).toBe(1);
        expect(cache.size).toBe(0);
    });
    it("keeps each host's page apart when the page varies on Host (a site with a host per locale serves a different page at / on each)", async () => {
        const cache = createTagCache();
        const vary = { headers: { Vary: "Host" } };
        await cache.handle(new Request("https://www.example.com/"), page("e:1,r:hosts:en", "en", vary));
        const nb = await cache.handle(new Request("https://www.example.no/"), page("e:1,r:hosts:nb", "nb", vary));
        expect(await nb.text()).toBe("nb");
        expect(await (await cache.handle(new Request("https://WWW.example.com/"), page("e:1", "other"))).text()).toBe("en");
        expect(await (await cache.handle(new Request("https://www.example.no/"), page("e:1", "other"))).text()).toBe("nb");
        expect(cache.size).toBe(2);
    });
    it("serves a page that names its origin on that host only, so an alias renders its redirect; a host that renders the page is remembered", async () => {
        const cache = createTagCache();
        const origin = { headers: { "Aronia-Origin": "https://www.example.com" } };
        await cache.handle(new Request("https://www.example.com/news"), page("e:1", "page", origin));
        expect((await cache.handle(new Request("https://WWW.example.com/news"), page("e:1", "other", origin))).headers.get("X-Aronia-Cache")).toBe("hit");
        // An alias: the app answers with its redirect, never the kept page; the page stays.
        const alias = await cache.handle(new Request("https://example.com/news"), async () => new Response(null, { status: 308, headers: { Location: "https://www.example.com/news" } }));
        expect(alias.status).toBe(308);
        expect((await cache.handle(new Request("https://example.com/news"), async () => new Response(null, { status: 308 }))).status).toBe(308);
        // A probe host is served the kept page.
        expect((await cache.handle(new Request("http://10.0.0.5:3000/news"), page("e:1", "other"))).headers.get("X-Aronia-Cache")).toBe("hit");
        // A host that renders the page itself (a proxy that rewrites Host) renders once, then shares the kept page.
        let renders = 0;
        const upstream = async () => {
            renders++;
            return page("e:1", "page", origin)();
        };
        await cache.handle(new Request("http://web:3000/news"), upstream);
        expect((await cache.handle(new Request("http://web:3000/news"), upstream)).headers.get("X-Aronia-Cache")).toBe("hit");
        expect(renders).toBe(1);
        expect(cache.size).toBe(1);
    });
    it("leaves the host out of the key otherwise, so made-up Host headers share the path's page and can't fill its variants", async () => {
        const cache = createTagCache({ maxEntries: 4, maxVariantsPerPath: 2 });
        for (let i = 0; i < 10; i++) {
            await cache.handle(new Request(`https://x${i}.example.net/news`), page("e:1", "made-up"));
        }
        expect(cache.size).toBe(1);
        // The real host's request is served the one page (a site whose paths name the locale renders the same on any host).
        expect((await cache.handle(new Request("https://www.example.com/news"), page("e:1", "other"))).headers.get("X-Aronia-Cache")).toBe("hit");
        // A real query-string variant still has room.
        expect((await cache.handle(new Request("https://www.example.com/news?page=2"), page("e:1", "p2"))).headers.get("X-Aronia-Cache")).toBe("miss");
        expect(cache.size).toBe(2);
    });
    it("caps a path's variants across hosts that vary on Host; pages for hosts that are no origin come no-store and never take one", async () => {
        const cache = createTagCache({ maxEntries: 8, maxVariantsPerPath: 2 });
        const vary = { headers: { Vary: "Host" } };
        // The adapters render a host that is no origin of the site (a probe's IP, a made-up Host) no-store.
        for (let i = 0; i < 10; i++) {
            const random = await cache.handle(new Request(`https://x${i}.example.net/`), page("e:1", "en", { headers: { Vary: "Host", "Cache-Control": "no-store" } }));
            expect(random.headers.get("X-Aronia-Cache")).toBeNull();
        }
        expect(cache.size).toBe(0);
        await cache.handle(new Request("https://www.example.com/"), page("e:1", "en", vary));
        await cache.handle(new Request("https://www.example.no/"), page("e:2", "nb", vary));
        expect(cache.size).toBe(2);
        expect((await cache.handle(new Request("https://www.example.com/"), page("e:1", "other"))).headers.get("X-Aronia-Cache")).toBe("hit");
        expect(await (await cache.handle(new Request("https://www.example.no/"), page("e:2", "other"))).text()).toBe("nb");
    });
    it("never keeps private, untagged, failed or cookie-setting responses, nor bypassed requests", async () => {
        const cache = createTagCache({ bypass: (r) => r.headers.has("cookie") });
        await cache.handle(new Request("https://www.example.com/a"), page("e:1", "x", { headers: { "Cache-Control": "private, no-store" } }));
        await cache.handle(new Request("https://www.example.com/b"), async () => new Response("x"));
        await cache.handle(new Request("https://www.example.com/c"), page("e:1", "x", { status: 404 }));
        await cache.handle(new Request("https://www.example.com/d"), page("e:1", "x", { headers: { "Set-Cookie": "a=b" } }));
        await cache.handle(new Request("https://www.example.com/e", { headers: { cookie: "aronia_preview=arp_x" } }), page("e:1", "x"));
        expect(cache.size).toBe(0);
    });
    it("expires pages after the ttl", async () => {
        let time = 0;
        const cache = createTagCache({ ttlMs: 1000, now: () => time });
        await cache.handle(new Request("https://www.example.com/a"), page("e:1", "x"));
        time = 2000;
        const again = await cache.handle(new Request("https://www.example.com/a"), page("e:1", "y"));
        expect(await again.text()).toBe("y");
    });
    it("never stores a HEAD, and answers a HEAD from a stored GET without a body", async () => {
        const cache = createTagCache();
        const head = await cache.handle(new Request("https://www.example.com/a", { method: "HEAD" }), async () => new Response(null, { headers: { "Cache-Tag": "e:1" } }));
        expect(head.headers.get("X-Aronia-Cache")).toBeNull();
        expect(cache.size).toBe(0);
        const get = await cache.handle(new Request("https://www.example.com/a"), page("e:1", "the page"));
        expect(await get.text()).toBe("the page");
        const headHit = await cache.handle(new Request("https://www.example.com/a", { method: "HEAD" }), page("e:1", "other"));
        expect(headHit.headers.get("X-Aronia-Cache")).toBe("hit");
        expect(await headHit.text()).toBe("");
        expect(await (await cache.handle(new Request("https://www.example.com/a"), page("e:1", "other"))).text()).toBe("the page");
    });
    it("is bounded by bytes, drops tracking parameters, caps query variants per path, and honours Vary", async () => {
        const cache = createTagCache({ maxBytes: 4000, maxVariantsPerPath: 2 });
        const kb = "x".repeat(900);
        for (const path of ["/a", "/b", "/c", "/d", "/e"])
            await cache.handle(new Request(`https://www.example.com${path}`), page("e:1", kb));
        expect(cache.bytes).toBeLessThanOrEqual(4000);
        expect(cache.size).toBe(4);
        await cache.handle(new Request("https://www.example.com/q?b=2&a=1"), page("e:2", "q"));
        const sorted = await cache.handle(new Request("https://www.example.com/q?a=1&b=2&utm_source=mail"), page("e:2", "other"));
        expect(sorted.headers.get("X-Aronia-Cache")).toBe("hit");
        await cache.handle(new Request("https://www.example.com/q?a=2"), page("e:2", "q2"));
        const third = await cache.handle(new Request("https://www.example.com/q?a=3"), page("e:2", "q3"));
        expect(third.headers.get("X-Aronia-Cache")).toBe("miss");
        // It took the place of the one used longest ago.
        expect((await cache.handle(new Request("https://www.example.com/q?a=3"), page("e:2", "other"))).headers.get("X-Aronia-Cache")).toBe("hit");
        expect((await cache.handle(new Request("https://www.example.com/q?a=2"), page("e:2", "other"))).headers.get("X-Aronia-Cache")).toBe("hit");
        expect((await cache.handle(new Request("https://www.example.com/q?a=1&b=2"), page("e:2", "q"))).headers.get("X-Aronia-Cache")).toBe("miss");
        const varied = createTagCache();
        const render = (lang) => page("e:3", lang, { headers: { Vary: "Accept-Language" } });
        await varied.handle(new Request("https://www.example.com/v", { headers: { "accept-language": "en" } }), render("en"));
        const nb = await varied.handle(new Request("https://www.example.com/v", { headers: { "accept-language": "nb" } }), render("nb"));
        expect(await nb.text()).toBe("nb");
        const en = await varied.handle(new Request("https://www.example.com/v", { headers: { "accept-language": "en" } }), render("xx"));
        expect(await en.text()).toBe("en");
        await varied.handle(new Request("https://www.example.com/star"), page("e:3", "s", { headers: { Vary: "*" } }));
        expect(varied.size).toBe(2);
    });
    it("keeps the address without a query, whatever queries were asked for before or after it", async () => {
        const cache = createTagCache();
        const ask = async (address) => (await cache.handle(new Request(`https://www.example.com${address}`), page("e:1", address))).headers.get("X-Aronia-Cache");
        for (let i = 0; i < 12; i++)
            expect(await ask(`/p?q=${i}`)).toBe("miss");
        expect(cache.size).toBe(8);
        expect(await ask("/p")).toBe("miss");
        expect(await ask("/p?utm_source=mail")).toBe("hit");
        // The query used longest ago makes room, not the one kept first.
        expect(await ask("/p?q=5")).toBe("hit");
        for (let i = 20; i < 26; i++)
            await ask(`/p?q=${i}`);
        expect(await ask("/p?q=5")).toBe("hit");
        expect(await ask("/p")).toBe("hit");
        expect(cache.size).toBe(8);
        // Rendered at the same time, they still take no more than their room.
        await Promise.all(Array.from({ length: 20 }, (_, i) => ask(`/together?q=${i}`)));
        expect(cache.size).toBe(16);
    });
    it("drops a path's expired variants before one still fresh, and never an address without a query for one with", async () => {
        let time = 0;
        const cache = createTagCache({ ttlMs: 1000, maxVariantsPerPath: 2, now: () => time });
        const ask = async (address, lang = "en") => (await cache.handle(new Request(`https://www.example.com${address}`, { headers: { "accept-language": lang } }), page("e:1", address, { headers: { Vary: "Accept-Language" } }))).headers.get("X-Aronia-Cache");
        await ask("/p");
        time = 600;
        await ask("/p?q=1");
        time = 1100;
        expect(await ask("/p?q=2")).toBe("miss");
        expect(await ask("/p?q=1")).toBe("hit");
        await ask("/p");
        await ask("/p", "nb");
        expect(await ask("/p?q=3")).toBe("miss");
        expect(await ask("/p?q=3")).toBe("miss");
        expect([await ask("/p"), await ask("/p", "nb")]).toEqual(["hit", "hit"]);
        expect(cache.size).toBe(2);
    });
    it("does not keep a page whose tag was purged while it rendered, and still sends its response", async () => {
        const cache = createTagCache();
        let release;
        const rendered = new Promise((resolve) => (release = resolve));
        const pending = cache.handle(new Request("https://www.example.com/racing"), () => rendered);
        expect(cache.purge(["e:1"])).toBe(0);
        release(new Response("old", { status: 200, headers: { "Cache-Tag": "e:1" } }));
        const response = await pending;
        expect(response.headers.get("X-Aronia-Cache")).toBe("miss");
        expect(await response.text()).toBe("old");
        expect(cache.size).toBe(0);
        // The next render begins after the purge, so it is kept.
        const fresh = await cache.handle(new Request("https://www.example.com/racing"), page("e:1", "new"));
        expect(await fresh.text()).toBe("new");
        expect(cache.size).toBe(1);
    });
    it("does not keep a page whose tag was purged while its body was being read", async () => {
        const cache = createTagCache();
        let controller;
        const stream = new ReadableStream({
            start(c) {
                controller = c;
            },
        });
        const pending = cache.handle(new Request("https://www.example.com/body"), async () => new Response(stream, { status: 200, headers: { "Cache-Tag": "e:1" } }));
        await new Promise((resolve) => setTimeout(resolve, 0));
        expect(cache.purge(["e:1"])).toBe(0);
        controller.enqueue(new TextEncoder().encode("old"));
        controller.close();
        const response = await pending;
        expect(await response.text()).toBe("old");
        expect(cache.size).toBe(0);
    });
    it("refuses a page whose site was purged while it rendered, or whose site isn't known, but keeps one of another site or tag", async () => {
        async function racing(tags, purged, options = {}) {
            const cache = createTagCache(options);
            let release;
            const gate = new Promise((resolve) => (release = resolve));
            const pending = cache.handle(new Request("https://www.example.com/racing"), async () => {
                await gate;
                return new Response("old", { status: 200, headers: { "Cache-Tag": tags } });
            });
            cache.purge(purged);
            release();
            expect(await (await pending).text()).toBe("old");
            return cache;
        }
        expect((await racing("r:main:en", ["s:main"])).size).toBe(0);
        expect((await racing("r:docs:en", ["s:docs"])).size).toBe(0);
        expect((await racing("r:main:en", ["s:docs"])).size).toBe(1);
        expect((await racing("e:1", ["s:main"])).size).toBe(0);
        expect((await racing("e:1", ["e:2"])).size).toBe(1);
        expect((await racing("r:main:en", ["e:2"])).size).toBe(1);
    });
    it("applies x: and capped-tag purges to a page being rendered as purge() does to stored ones", async () => {
        async function racing(tags, purged, options = {}) {
            const cache = createTagCache(options);
            let release;
            const gate = new Promise((resolve) => (release = resolve));
            const pending = cache.handle(new Request("https://www.example.com/racing"), async () => {
                await gate;
                return new Response("old", { status: 200, headers: { "Cache-Tag": tags } });
            });
            cache.purge(purged);
            release();
            await pending;
            return cache;
        }
        // Over the budget with a bound site, the page ships s:main and x:main, so both purge it.
        expect((await racing("e:1,e:2", ["x:main"], { maxTags: 1, site: "main" })).size).toBe(0);
        expect((await racing("e:1,e:2", ["s:main"], { maxTags: 1, site: "main" })).size).toBe(0);
        // Not capped: an x: tag the page doesn't carry doesn't stop keeping it; one it carries does.
        expect((await racing("e:1", ["x:main"])).size).toBe(1);
        expect((await racing("e:1,x:main", ["x:main"])).size).toBe(0);
    });
    it("keeps concurrent renders apart, storing one that began after a purge", async () => {
        const cache = createTagCache();
        const releases = [];
        const deferred = (path, tags, body) => {
            let release;
            const gate = new Promise((resolve) => (release = resolve));
            releases.push(release);
            return cache.handle(new Request(`https://www.example.com/${path}`), async () => {
                await gate;
                return new Response(body, { status: 200, headers: { "Cache-Tag": tags } });
            });
        };
        const a = deferred("a", "e:1", "a");
        const b = deferred("b", "e:2", "b");
        cache.purge(["e:1"]);
        const c = deferred("c", "e:1", "c");
        for (const release of releases)
            release();
        expect(await (await a).text()).toBe("a");
        expect(await (await b).text()).toBe("b");
        expect(await (await c).text()).toBe("c");
        expect(cache.size).toBe(2);
        expect((await cache.handle(new Request("https://www.example.com/a"), page("e:1", "other"))).headers.get("X-Aronia-Cache")).toBe("miss");
        expect((await cache.handle(new Request("https://www.example.com/b"), page("e:2", "other"))).headers.get("X-Aronia-Cache")).toBe("hit");
        expect((await cache.handle(new Request("https://www.example.com/c"), page("e:1", "other"))).headers.get("X-Aronia-Cache")).toBe("hit");
    });
    it("takes a render that throws out of the renders under way", async () => {
        const cache = createTagCache();
        await expect(cache.handle(new Request("https://www.example.com/throws"), async () => {
            cache.purge(["e:1"]);
            throw new Error("boom");
        })).rejects.toThrow("boom");
        // With no render under way this purge isn't remembered, so the next one doesn't overflow.
        cache.purge(Array.from({ length: 15_000 }, (_, i) => `p:${i}`));
        let release;
        const gate = new Promise((resolve) => (release = resolve));
        const pending = cache.handle(new Request("https://www.example.com/throws"), async () => {
            await gate;
            return new Response("new", { status: 200, headers: { "Cache-Tag": "e:1" } });
        });
        cache.purge(Array.from({ length: 15_000 }, (_, i) => `q:${i}`));
        release();
        expect(await (await pending).text()).toBe("new");
        expect(cache.size).toBe(1);
    });
    it("bounds remembered purges when a render never ends, refusing its stale page but keeping one begun after the purge", async () => {
        const cache = createTagCache();
        let release;
        const hung = cache.handle(new Request("https://www.example.com/hung"), async () => {
            await new Promise((resolve) => (release = resolve));
            return new Response("old", { status: 200, headers: { "Cache-Tag": "e:fresh" } });
        });
        cache.purge(Array.from({ length: 20_001 }, (_, i) => `p:${i}`));
        const fresh = await cache.handle(new Request("https://www.example.com/fresh"), page("e:fresh", "new"));
        expect(await fresh.text()).toBe("new");
        expect(cache.size).toBe(1);
        release();
        expect(await (await hung).text()).toBe("old");
        expect(cache.size).toBe(1);
        expect((await cache.handle(new Request("https://www.example.com/fresh"), page("e:fresh", "other"))).headers.get("X-Aronia-Cache")).toBe("hit");
    });
    it("forgets purges once no render is under way", async () => {
        const cache = createTagCache();
        let releaseA;
        const a = cache.handle(new Request("https://www.example.com/a"), async () => {
            await new Promise((resolve) => (releaseA = resolve));
            return new Response("a", { status: 200, headers: { "Cache-Tag": "e:a" } });
        });
        cache.purge(Array.from({ length: 15_000 }, (_, i) => `p:${i}`));
        releaseA();
        await a;
        expect(cache.size).toBe(1);
        let releaseB;
        const b = cache.handle(new Request("https://www.example.com/b"), async () => {
            await new Promise((resolve) => (releaseB = resolve));
            return new Response("b", { status: 200, headers: { "Cache-Tag": "e:b" } });
        });
        cache.purge(Array.from({ length: 15_000 }, (_, i) => `q:${i}`));
        releaseB();
        await b;
        // Were the first phase's purges still remembered, this purge would overflow and refuse b too.
        expect(cache.size).toBe(2);
    });
});
//# sourceMappingURL=platform.test.js.map