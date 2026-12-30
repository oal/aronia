import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { alternateLinks, canonicalUrl, pictureOf, robots, shareImageOf, sitemap, urlOf } from "../src/index.js";
// Image URLs and the head's URLs, which Aronia.Razor has in C# too: both run tests/fixtures/images/cases.json and
// tests/fixtures/seo/cases.json (FixtureTests in tests/Aronia.Razor.Tests).
const read = (path) => JSON.parse(readFileSync(new URL(`../../../tests/fixtures/${path}/cases.json`, import.meta.url), "utf8"));
describe("the shared image cases", () => {
    it.each(read("images").cases)("$name", ({ file, options, picture }) => expect(JSON.parse(JSON.stringify(pictureOf(file, options)))).toEqual(picture));
    it.each(read("images").shareImages)("share image: $name", ({ file, preset, image }) => expect(shareImageOf(file, preset)).toEqual(image));
});
describe("the shared head cases", () => {
    const seo = read("seo");
    const none = { origin: null, origins: {} };
    it.each(seo.pages)("$name", ({ entry, route, origins, given, xDefault, canonical, alternates }) => {
        const site = origins ? seo.site : none;
        expect(canonicalUrl({ entry, route }, { site, canonical: given })).toBe(canonical);
        expect(alternateLinks(entry, { site, ...(xDefault ? { xDefault } : {}) })).toEqual(alternates);
    });
    it.each(seo.links)("links: $name", ({ url, locale, from, to }) => expect(urlOf({ url, locale }, { site: seo.site, locale: from })).toBe(to));
    it("writes the same sitemap and robots.txt", () => {
        expect(sitemap(seo.routes, { site: seo.site })).toBe(seo.sitemap);
        expect(sitemap(seo.routes, { site: seo.site, locale: "nb" })).toBe(seo.sitemapNb);
        expect(robots({ ...seo.site, indexable: true }, { sitemap: "/sitemap.xml", locale: "en" })).toBe(seo.robots.indexable);
        expect(robots({ ...seo.site, indexable: false })).toBe(seo.robots.not);
    });
});
//# sourceMappingURL=page-fixtures.test.js.map