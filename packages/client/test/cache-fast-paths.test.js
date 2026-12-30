import { describe, expect, it } from "vitest";
import { budgetTags, createTagCache, defaultCacheKey, pictureOf } from "../src/index.js";
describe("page cache fast paths", () => {
    it("builds the default key from the path and sorted non-tracking query only", () => {
        expect(defaultCacheKey(new URL("https://www.example.com/news"))).toBe("/news");
        expect(defaultCacheKey(new URL("https://www.example.com/news?utm_source=x&gclid=1"))).toBe("/news");
        expect(defaultCacheKey(new URL("https://www.example.com/news?b=2&a=1&utm_medium=y&fbclid=z"))).toBe("/news?a=1&b=2");
    });
    it("dedupes tags within the small-budget fast path and collapses over it", () => {
        expect(budgetTags(["e:1", "e:2", "e:1", "e:3"], [], 10)).toEqual(["e:1", "e:2", "e:3"]);
        expect(budgetTags(["e:1", "e:2", "e:1", "e:3"], [], 2)).toEqual(["e:1", "e:2"]);
    });
    it("parses a tag header with spaces and empty segments", async () => {
        const cache = createTagCache();
        let renders = 0;
        const render = async () => {
            renders++;
            return new Response(`v${renders}`, { headers: { "Cache-Tag": "e:1, , e:2" } });
        };
        const first = await cache.handle(new Request("https://www.example.com/news"), render);
        expect(first.headers.get("Cache-Tag")).toBe("e:1,e:2");
        const second = await cache.handle(new Request("https://www.example.com/news"), render);
        expect(renders).toBe(1);
        expect(second.headers.get("X-Aronia-Cache")).toBe("hit");
        expect(cache.purge(["e:2"])).toBe(1);
    });
    it("keeps a page by Vary with duplicate names", async () => {
        const cache = createTagCache();
        let renders = 0;
        const render = (request) => {
            renders++;
            return new Response(request.headers.get("accept-language") ?? "", { headers: { "Cache-Tag": "e:1", Vary: "Accept-Language, Accept-Language" } });
        };
        const ask = (language) => {
            const request = new Request("https://www.example.com/news", { headers: { "accept-language": language } });
            return cache.handle(request, () => Promise.resolve(render(request)));
        };
        expect(await (await ask("en")).text()).toBe("en");
        expect(await (await ask("nb")).text()).toBe("nb");
        expect(await (await ask("en")).text()).toBe("en");
        expect(renders).toBe(2);
    });
    it("pictures with no widths keep an empty srcset and still resolve", () => {
        const asset = { url: "/a.png", mediaType: "image/png", width: 1000, height: 500 };
        const picture = pictureOf(asset, { widths: [] });
        expect(picture?.transformable).toBe(true);
        expect(picture?.img.srcset).toBe("");
        expect(picture?.sources.every((source) => source.srcset === "")).toBe(true);
    });
});
//# sourceMappingURL=cache-fast-paths.test.js.map