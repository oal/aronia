import type { ResolvedEntry, RouteItem, Site } from "@aronia-cms/client";
import { PageTemplate } from "@aronia-cms/tanstack-start";
import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it } from "vitest";
import type { Article, LandingPage, MenuItem, Schema } from "../src/aronia.gen";
import { SiteFooter, SiteHeader } from "../src/components/Chrome";
import { isCurrent, menuLinks } from "../src/navigation";
import { headOf, sitemapRoutes } from "../src/seo";
import { templates } from "../src/templates";
import { SectionNavContext } from "../src/templates/LandingPage";

const stub = (id: string, title: string, url: string | null) => ({ id, type: "landingPage", sys: { title, url } });

function item(key: string, label: string, link: MenuItem["fields"]["link"], items: MenuItem[] = []): MenuItem {
  return { key, type: "menuItem", sys: { ref: null }, fields: { label, link, items } };
}
const internal = (id: string, url: string | null) => ({ kind: "internal" as const, ref: stub(id, "Page", url), anchor: null, query: null, url });
const external = (href: string) => ({ kind: "external" as const, href, url: href });

const footer = [
  item("company", "Halvard", null, [item("about", "Om oss", internal("a", "/nb/om-oss")), item("draft", "Kladd", internal("d", null))]),
  item("empty", "Tom", null, [item("gone", "Borte", internal("g", null))]),
  item("help", "Hjelp", external("https://help.example.com/")),
];

describe("menus", () => {
  it("keep linked items and headings over linked children, and drop what links nowhere", () => {
    const links = menuLinks(footer);
    expect(links.map((l) => l.key)).toEqual(["company", "help"]);
    expect(links[0]).toMatchObject({ label: "Halvard", href: null, external: false });
    expect(links[0]!.children.map((c) => [c.label, c.href])).toEqual([["Om oss", "/nb/om-oss"]]);
    expect(links[1]).toMatchObject({ href: "https://help.example.com/", external: true, children: [] });
  });

  it("mark the current page and the pages below it, never the front page for every page", () => {
    const [journal, home, help] = menuLinks([
      item("j", "Journal", internal("j", "/journal")),
      item("h", "Home", internal("h", "/")),
      item("x", "Help", external("https://help.example.com/")),
    ]);
    expect(isCurrent(journal!, "/journal")).toBe(true);
    expect(isCurrent(journal!, "/journal/2026/a-post")).toBe(true);
    expect(isCurrent(journal!, "/journalism")).toBe(false);
    expect(isCurrent(home!, "/")).toBe(true);
    expect(isCurrent(home!, "/journal")).toBe(false);
    expect(isCurrent(help!, "/")).toBe(false);
  });

  it("render the main menu in the header and the footer menu's groups as columns, in the page's language", () => {
    const chrome = { site: "main" as const, main: menuLinks([item("help", "Hjelp", external("https://help.example.com/"))]), footer: menuLinks(footer), journal: null };
    const header = renderToStaticMarkup(<SiteHeader chrome={chrome} locale="nb" path="/nb" alternates={{}} />);
    expect(header).toContain('<nav class="main-nav" aria-label="Hovedmeny"><ul><li><a href="https://help.example.com/">Hjelp</a></li></ul></nav>');
    const html = renderToStaticMarkup(<SiteFooter chrome={chrome} locale="nb" />);
    expect(html).toContain(
      '<div class="footer-group"><h2 id="footer-company">Halvard</h2><ul aria-labelledby="footer-company"><li><a href="/nb/om-oss">Om oss</a></li></ul></div>',
    );
    expect(html).toContain('<ul class="footer-group"><li><a href="https://help.example.com/">Hjelp</a></li></ul>');
    expect(html).not.toContain("Kladd");
  });

  it("name the help centre in its wordmark and footer, and the shop on the main site", () => {
    const docs = renderToStaticMarkup(<SiteHeader chrome={{ site: "docs", main: [], footer: [], journal: null }} locale="nb" path="/nb" alternates={{}} />);
    expect(docs).toContain('<span class="wordmark-sub">Hjelp</span>');
    expect(renderToStaticMarkup(<SiteFooter chrome={{ site: "docs", main: [], footer: [], journal: null }} locale="en" />)).toContain("Guides to washing, mending");
    expect(renderToStaticMarkup(<SiteHeader chrome={{ site: "main", main: [], footer: [], journal: null }} locale="en" path="/" alternates={{}} />)).toContain(
      '<span class="wordmark-sub">Outdoor</span>',
    );
  });

  it("render a main menu item without a link but with children as a disclosure holding its links", () => {
    const main = menuLinks([
      item("journal", "Journal", internal("j", "/journal")),
      item("about", "About", null, [item("team", "Team", internal("t", "/about/team")), item("draft", "Draft", internal("d", null))]),
      item("empty", "Empty", null, [item("gone", "Gone", internal("g", null))]),
    ]);
    const header = renderToStaticMarkup(<SiteHeader chrome={{ site: "main", main, footer: [], journal: null }} locale="en" path="/about/team" alternates={{}} />);
    expect(header).toContain(
      '<li class="main-nav-group"><details><summary>About</summary><ul><li><a href="/about/team" aria-current="page">Team</a></li></ul></details></li>',
    );
    expect(header).toContain('<li><a href="/journal">Journal</a></li>');
    expect(header).not.toContain("Draft");
    expect(header).not.toContain("Empty");
  });
});

const about: LandingPage = {
  id: "0195f3a2-0000-7000-8000-000000000010",
  type: "landingPage",
  locale: "en",
  sys: {
    site: "main",
    version: "0195f3b0-0000-7000-8000-000000000010",
    status: "published",
    title: "Our workshop",
    url: "/about/workshop",
    alternates: { nb: "/nb/om-oss/verkstedet" },
    createdAt: "2027-03-01T09:00:00Z",
    updatedAt: "2027-03-01T09:00:00Z",
    publishedAt: "2027-03-01T09:30:00Z",
    firstPublishedAt: "2027-03-01T09:30:00Z",
    parent: "0195f3a2-0000-7000-8000-000000000011",
    requestedLocale: "en",
  },
  fields: { slug: "workshop", heading: "Our workshop", summary: null, body: { type: "doc", attrs: { schemaVersion: 1 }, content: [] }, form: null, openingHours: null },
};
const workshop: ResolvedEntry<LandingPage> = {
  kind: "entry",
  entry: about,
  route: { site: "main", locale: "en", path: "/about/workshop" },
  breadcrumbs: [
    { id: "0195f3a2-0000-7000-8000-000000000001", type: "landingPage", sys: { title: "Halvard Outdoor", url: "/" } },
    { id: "0195f3a2-0000-7000-8000-000000000011", type: "landingPage", sys: { title: "About Halvard", url: "/about" } },
  ],
};

describe("the section navigation", () => {
  it("lists the section's pages from the tree beside a page below the front page, the current one marked", () => {
    const nav = {
      root: { id: "0195f3a2-0000-7000-8000-000000000011", title: "About Halvard", href: "/about" },
      pages: [
        { id: about.id, title: "Our workshop", href: "/about/workshop" },
        { id: "0195f3a2-0000-7000-8000-000000000012", title: "Careers", href: "/about/careers" },
      ],
    };
    const html = renderToStaticMarkup(
      <SectionNavContext.Provider value={nav}>
        <PageTemplate<Schema> templates={templates} page={workshop} />
      </SectionNavContext.Provider>,
    );
    expect(html).toContain('<div class="page-layout has-aside">');
    expect(html).toContain(
      '<nav class="section-nav" aria-labelledby="section-nav-title"><p class="eyebrow">In this section</p><h2 id="section-nav-title"><a href="/about">About Halvard</a></h2><ul><li><a href="/about/workshop" aria-current="page">Our workshop</a></li><li><a href="/about/careers">Careers</a></li></ul></nav>',
    );
    // Without pages below the section there is no navigation.
    expect(renderToStaticMarkup(<PageTemplate<Schema> templates={templates} page={workshop} />)).not.toContain("section-nav");
  });
});

const indexable: Site = {
  id: "main",
  locales: ["en", "nb"],
  defaultLocale: "en",
  urlStrategy: "localePrefixExceptDefault",
  origin: "https://www.example.com",
  origins: { en: "https://www.example.com", nb: "https://www.example.com" },
  indexable: true,
};

function article(noIndex: boolean): ResolvedEntry<Article> {
  return {
    kind: "entry",
    route: { site: "main", locale: "en", path: "/journal/2027/x" },
    breadcrumbs: [],
    entry: {
      id: "0195f3a2-0000-7000-8000-000000000020",
      type: "article",
      locale: "en",
      sys: { ...about.sys, title: "X", url: "/journal/2027/x", alternates: { nb: "/nb/journalen/2027/x" } },
      fields: {
        slug: "x",
        heading: "X",
        summary: "A summary",
        body: { type: "doc", attrs: { schemaVersion: 1 }, content: [] },
        publishedOn: "2027-03-02",
        kind: "story",
        author: null,
        hero: null,
        video: null,
        audio: null,
        tags: [],
        sections: [],
        factBox: null,
        seo: { title: null, description: null, noIndex },
      },
    },
  };
}

describe("search engines", () => {
  it("are told noindex for an article an editor hid, in preview, and on a site that isn't indexable", () => {
    const robots = (head: ReturnType<typeof headOf>) => head.meta.some((m) => "name" in m && m.name === "robots" && m.content === "noindex");
    expect(robots(headOf(article(false), { preview: null, site: indexable }))).toBe(false);
    expect(robots(headOf(article(true), { preview: null, site: indexable }))).toBe(true);
    expect(robots(headOf(article(false), { preview: { site: "main" } as never, site: indexable }))).toBe(true);
    expect(robots(headOf(article(false), { preview: null, site: { ...indexable, indexable: false } }))).toBe(true);
    // Canonical and hreflang links are absolute on the site's origin.
    expect(headOf(article(false), { preview: null, site: indexable }).links).toEqual([
      { rel: "canonical", href: "https://www.example.com/journal/2027/x" },
      { rel: "alternate", hrefLang: "en", href: "https://www.example.com/journal/2027/x" },
      { rel: "alternate", hrefLang: "nb", href: "https://www.example.com/nb/journalen/2027/x" },
    ]);
  });

  it("get a sitemap without the variants an editor hid, nor alternates pointing at them", () => {
    const route = (id: string, locale: string, path: string, alternates: Record<string, string>): RouteItem => ({
      id,
      locale,
      path,
      type: "article",
      lastModified: "2027-03-02T10:00:00Z",
      alternates,
    });
    const routes = [
      route("a", "en", "/a", { nb: "/nb/a" }),
      route("a", "nb", "/nb/a", { en: "/a" }),
      route("b", "en", "/b", {}),
    ];
    expect(sitemapRoutes(routes, new Set(["a:nb", "b:en"]))).toEqual([route("a", "en", "/a", {})]);
  });
});
