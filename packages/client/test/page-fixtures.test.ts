import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { alternateLinks, canonicalUrl, openGraph, pictureOf, robots, shareImageOf, sitemap, urlOf, type NamedPreset, type RouteItem } from "../src/index.js";

// Image URLs and the head's URLs, which Aronia.Razor has in C# too: both run tests/fixtures/images/cases.json and
// tests/fixtures/seo/cases.json (FixtureTests in tests/Aronia.Razor.Tests).
const read = <T>(path: string) => JSON.parse(readFileSync(new URL(`../../../tests/fixtures/${path}/cases.json`, import.meta.url), "utf8")) as T;

interface ImageCase {
  name: string;
  file: { url?: string; mediaType?: string; width?: number; height?: number; alt?: string; decorative?: boolean; focalPoint?: { x: number; y: number } };
  options: { sizes?: string; preset?: NamedPreset; widths: number[]; alt?: string; priority?: boolean };
  picture: unknown;
}

interface ShareImageCase {
  name: string;
  file: ImageCase["file"];
  preset?: NamedPreset;
  image: unknown;
}

interface SeoCases {
  site: { origin: string | null; origins: Record<string, string> };
  pages: {
    name: string;
    entry: { locale: string; sys: { url: string | null; locale: string | null; alternates: Record<string, string> } };
    route: { path: string; canonical?: string; canonicalLocale?: string };
    origins: boolean;
    given?: string;
    xDefault?: string;
    canonical: string;
    alternates: { hreflang: string; href: string }[];
  }[];
  links: { name: string; url: string | null; locale: string | null; from: string; to: string | null }[];
  routes: RouteItem[];
  openGraph: {
    name: string;
    head: {
      title?: string | null;
      description?: string | null;
      type?: string | null;
      url?: string | null;
      siteName?: string | null;
      shareTitle?: string | null;
      image?: { url: string; alt?: string; width?: number; height?: number } | null;
      defaultImage?: { url: string; alt?: string; width?: number; height?: number } | null;
      origin?: string | null;
    };
    expected: ({ property: string; content: string } | { name: string; content: string })[];
  }[];
  sitemap: string;
  sitemapNb: string;
  robots: { indexable: string; not: string };
}

describe("the shared image cases", () => {
  it.each(read<{ cases: ImageCase[] }>("images").cases)("$name", ({ file, options, picture }) => expect(JSON.parse(JSON.stringify(pictureOf(file, options)))).toEqual(picture));
  it.each(read<{ shareImages: ShareImageCase[] }>("images").shareImages)("share image: $name", ({ file, preset, image }) => expect(shareImageOf(file, preset)).toEqual(image));
});

describe("the shared head cases", () => {
  const seo = read<SeoCases>("seo");
  const none = { origin: null, origins: {} };
  it.each(seo.pages)("$name", ({ entry, route, origins, given, xDefault, canonical, alternates }) => {
    const site = origins ? seo.site : none;
    expect(canonicalUrl({ entry, route }, { site, canonical: given })).toBe(canonical);
    expect(alternateLinks(entry, { site, ...(xDefault ? { xDefault } : {}) })).toEqual(alternates);
  });
  it.each(seo.openGraph)("open graph: $name", ({ head, expected }) => expect(openGraph(head)).toEqual(expected));
  it.each(seo.links)("links: $name", ({ url, locale, from, to }) => expect(urlOf({ url, locale }, { site: seo.site, locale: from })).toBe(to));
  it("writes the same sitemap and robots.txt", () => {
    expect(sitemap(seo.routes, { site: seo.site })).toBe(seo.sitemap);
    expect(sitemap(seo.routes, { site: seo.site, locale: "nb" })).toBe(seo.sitemapNb);
    expect(robots({ ...seo.site, indexable: true }, { sitemap: "/sitemap.xml", locale: "en" })).toBe(seo.robots.indexable);
    expect(robots({ ...seo.site, indexable: false })).toBe(seo.robots.not);
  });
});
