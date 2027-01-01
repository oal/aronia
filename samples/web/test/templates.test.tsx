import type { ResolvedEntry, Site } from "@aronia-cms/client";
import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it } from "vitest";
import type { Article, DocPage, FormEntry, LandingPage, Schema } from "../src/aronia.gen";
import { headOf } from "../src/seo";
import { templates } from "../src/templates";
import { ContactFormContext } from "../src/templates/LandingPage";
import { LatestArticles } from "../src/templates/NewsPage";
import type { LatestArticle } from "../src/server/articles";
import { formatDate } from "../src/templates/ArticlePage";
import { ArticleCard } from "../src/components/ArticleCard";
import { PageTemplate, pageHead } from "@aronia-cms/tanstack-start";

const article: Article = {
  id: "0195f3a2-0000-7000-8000-000000000002",
  type: "article",
  locale: "en",
  sys: {
    site: "main",
    version: "0195f3b0-0000-7000-8000-000000000001",
    status: "published",
    title: "Layers <and> shells",
    url: "/journal/2027/layers-and-shells",
    alternates: {},
    createdAt: "2027-03-01T09:00:00Z",
    updatedAt: "2027-03-01T09:00:00Z",
    publishedAt: "2027-03-01T09:30:00Z",
    firstPublishedAt: "2027-03-01T09:30:00Z",
    parent: "0195f3a2-0000-7000-8000-000000000001",
    requestedLocale: "en",
  },
  fields: {
    slug: "layers-and-shells",
    heading: "Layers <and> shells",
    summary: null,
    body: {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [
        { type: "paragraph", content: [{ type: "text", text: "Body & soul", marks: [{ type: "italic" }] }] },
        { type: "component", attrs: { key: "Pq01", componentType: "quote", fields: { text: "Said <so>", attribution: null } } },
      ],
    },
    publishedOn: "2027-03-02",
    kind: "guide",
    author: { id: "0195f3a2-0000-7000-8000-000000000003", type: "author", sys: { title: "Ingrid", url: null } },
    hero: null,
    video: null,
    audio: null,
    tags: [{ id: "0195f3a2-0000-7000-8000-000000000004", type: "tag", sys: { title: "Hiking", url: null } }],
    sections: [
      {
        key: "7Hq2",
        type: "hero",
        sys: { ref: null },
        fields: {
          headline: "Built in layers",
          text: null,
          callToAction: { kind: "external", href: "https://help.example.com/layering", url: "https://help.example.com/layering" },
        },
      },
      { key: "Mx91", type: "quote", sys: { ref: null }, fields: { text: "Dry all day.", attribution: "A tester" } },
    ],
    factBox: {
      key: "facts",
      type: "factBox",
      sys: { ref: null },
      fields: {
        title: "At a glance",
        facts: [{ key: "f1", fields: { text: "Three layers" } }],
        source: { name: "The test team", link: null },
        note: { type: "doc", attrs: { schemaVersion: 1 }, content: [] },
      },
    },
    seo: { title: null, description: null, noIndex: false },
  },
};

const page: ResolvedEntry<Article> = {
  kind: "entry",
  entry: article,
  route: { site: "main", locale: "en", path: "/journal/2027/layers-and-shells" },
  breadcrumbs: [{ id: "0195f3a2-0000-7000-8000-000000000001", type: "article", sys: { title: "Home", url: "/" } }],
};

const draftArticle = (fields: Record<string, unknown>): ResolvedEntry<Article> => ({
  ...page,
  entry: { ...article, fields: { ...article.fields, ...fields } as Article["fields"] },
});

const guide: DocPage = {
  id: "0195f3a2-0000-7000-8000-000000000020",
  type: "docPage",
  locale: "nb",
  sys: { ...article.sys, site: "docs", title: "Vask", url: "/nb/stell/vask", parent: "0195f3a2-0000-7000-8000-000000000021", requestedLocale: "nb" },
  fields: {
    slug: "vask",
    heading: "Vask <av> skalljakker",
    summary: "Kort",
    body: { type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text: "Uten tøymykner." }] }] },
    // The same shared entries an article names.
    author: article.fields.author,
    tags: article.fields.tags,
  },
};

const draftGuide = (fields: Record<string, unknown>): ResolvedEntry<DocPage> => ({
  kind: "entry",
  entry: { ...guide, fields: { ...guide.fields, ...fields } as DocPage["fields"] },
  route: { site: "docs", locale: "nb", path: "/nb/stell/vask" },
  breadcrumbs: [{ id: "h", type: "landingPage", sys: { title: "Halvard Hjelp", url: "/nb" } }],
});

const site = { origin: "https://www.example.com", origins: {}, indexable: true } as unknown as Site;

const articleNode = (entry: ResolvedEntry<Article>) =>
  headOf(entry, { preview: null, site }).meta.flatMap((m) => ("script:ld+json" in m ? m["script:ld+json"]["@graph"] : [])).find((node) => node["@type"] === "Article");

const front: ResolvedEntry<LandingPage> = {
  kind: "entry",
  route: { site: "main", locale: "en", path: "/" },
  breadcrumbs: [],
  entry: {
    id: "0195f3a2-0000-7000-8000-000000000030",
    type: "landingPage",
    locale: "en",
    sys: { ...article.sys, title: "Halvard Outdoor", url: "/" },
    fields: { slug: "home", heading: "Halvard Outdoor", summary: null, body: { type: "doc", attrs: { schemaVersion: 1 }, content: [] }, form: null, openingHours: null },
  },
};

const draftFront = (fields: Record<string, unknown>): ResolvedEntry<LandingPage> => ({
  ...front,
  entry: { ...front.entry, fields: { ...front.entry.fields, ...fields } as LandingPage["fields"] },
});

describe("the template registry", () => {
  it("renders a help centre guide with its shared author and tags, in its locale", () => {
    const html = renderToStaticMarkup(
      <PageTemplate<Schema>
        templates={templates}
        page={{ kind: "entry", entry: guide, route: { site: "docs", locale: "nb", path: "/nb/stell/vask" }, breadcrumbs: [{ id: "h", type: "landingPage", sys: { title: "Halvard Hjelp", url: "/nb" } }] }}
      />,
    );
    expect(html).toContain("<h1>Vask &lt;av&gt; skalljakker</h1>");
    expect(html).toContain('<nav class="breadcrumbs" aria-label="Brødsmuler"><ol><li><a href="/nb">Halvard Hjelp</a></li></ol></nav>');
    expect(html).toContain('<span class="author">av Ingrid</span>');
    expect(html).toContain('<ul class="tags" aria-label="Emneord"><li>Hiking</li></ul>');
    expect(pageHead<Schema>(templates, { kind: "entry", entry: guide, route: { site: "docs", locale: "nb", path: "/nb/stell/vask" }, breadcrumbs: [] }).description).toBe("Kort");
  });

  it("renders the article template for an article, escaping its content", () => {
    const html = renderToStaticMarkup(<PageTemplate<Schema> templates={templates} page={page} />);
    expect(html).toContain("<h1>Layers &lt;and&gt; shells</h1>");
    expect(html).toContain('<time dateTime="2027-03-02">2 March 2027</time>');
    expect(html).toContain('<div class="body prose"><p><em>Body &amp; soul</em></p><blockquote class="pull-quote"><p>Said &lt;so&gt;</p></blockquote></div>');
    expect(html).toContain('<p class="eyebrow kind kind-guide">Guide</p>');
    expect(html).toContain('<a href="/">Home</a>');
    // A null summary renders nothing.
    expect(html).not.toContain('class="summary"');
    expect(html).toContain('<span class="author">by Ingrid</span>');
    expect(html).toContain('<aside class="fact-box" aria-labelledby="facts-facts"><h2 id="facts-facts">At a glance</h2><ul><li>Three layers</li></ul><p class="fact-source">Source: The test team</p></aside>');
    expect(html).toContain('<section class="hero"><h2>Built in layers</h2><a class="button" href="https://help.example.com/layering">https://help.example.com/layering</a></section>');
    expect(html).toContain('<blockquote class="quote"><p>Dry all day.</p><footer>A tester</footer></blockquote>');
    expect(html).toContain("<li>Hiking</li>");
  });

  it("writes the front end's own words in the page's locale", () => {
    const nb = { ...page, entry: { ...article, locale: "nb" as const } };
    const html = renderToStaticMarkup(<PageTemplate<Schema> templates={templates} page={nb} />);
    expect(html).toContain('<p class="eyebrow kind kind-guide">Veiledning</p>');
    expect(html).toContain('<span class="author">av Ingrid</span>');
    expect(html).toContain('<time dateTime="2027-03-02">2. mars 2027</time>');
    expect(html).toContain('<p class="fact-source">Kilde: The test team</p>');
  });

  it("derives head data from the template, over the entry's title", () => {
    expect(pageHead<Schema>(templates, page)).toMatchObject({ title: "Layers <and> shells", description: "Body & soul" });
    const withSeo = { ...page, entry: { ...article, fields: { ...article.fields, seo: { title: "Search", description: "Meta", noIndex: false } } } };
    expect(pageHead<Schema>(templates, withSeo)).toMatchObject({ title: "Search", description: "Meta" });
    const withSummary = { ...page, entry: { ...article, fields: { ...article.fields, summary: "Short" } } };
    expect(pageHead<Schema>(templates, withSummary).description).toBe("Short");
  });

  it("describes the article in the structured data, without what it doesn't have", () => {
    const graph = headOf(page, { preview: null, site }).meta.flatMap((m) => ("script:ld+json" in m ? m["script:ld+json"]["@graph"] : []));
    const url = "https://www.example.com/journal/2027/layers-and-shells";
    expect(graph.find((node) => node["@type"] === "Article")).toEqual({
      "@type": "Article",
      "@id": `${url}#article`,
      headline: "Layers <and> shells",
      datePublished: "2027-03-02",
      dateModified: "2027-03-01T09:30:00Z",
      author: { "@type": "Person", name: "Ingrid" },
      keywords: ["Hiking"],
      inLanguage: "en",
      mainEntityOfPage: { "@id": url },
    });
  });

  it("renders an article draft without a date, leaving out the time and datePublished", () => {
    const draft = draftArticle({ publishedOn: null });
    const html = renderToStaticMarkup(<PageTemplate<Schema> templates={templates} page={draft} />);
    expect(html).toContain("<h1>Layers &lt;and&gt; shells</h1>");
    expect(html).toContain('<span class="author">by Ingrid</span>');
    expect(html).not.toContain("<time");
    expect(articleNode(draft)).not.toHaveProperty("datePublished");
  });

  it("renders the front page when a listed article draft has no date", () => {
    const draft = draftArticle({ publishedOn: null }).entry as unknown as LatestArticle;
    const html = renderToStaticMarkup(
      <LatestArticles.Provider value={[draft]}>
        <PageTemplate<Schema> templates={templates} page={front} />
      </LatestArticles.Provider>,
    );
    expect(html).toContain('<h1 class="front-name">Halvard Outdoor</h1>');
    expect(html).toContain("Layers &lt;and&gt; shells");
    expect(html).not.toContain("<time");
  });

  it.each([
    ["heading", null],
    ["summary", null],
    ["kind", null],
    ["body", null],
    ["hero", null],
    ["author", null],
    ["tags", null],
    ["sections", null],
  ])("renders an article draft whose %s is missing", (field, value) => {
    const draft = draftArticle({ [field]: value });
    const html = renderToStaticMarkup(<PageTemplate<Schema> templates={templates} page={draft} />);
    expect(html).toContain('<article class="article">');
    expect(html).toContain("<h1>");
    expect(pageHead<Schema>(templates, draft)).toBeTruthy();
  });

  it.each([
    ["heading", null],
    ["summary", null],
    ["kind", null],
    ["hero", null],
  ])("renders an article card whose %s is missing", (field, value) => {
    const draft = draftArticle({ [field]: value }).entry as unknown as LatestArticle;
    expect(renderToStaticMarkup(<ArticleCard article={draft} />)).toContain('<article class="card">');
  });

  it.each([
    ["heading", null],
    ["summary", null],
    ["body", null],
    ["author", null],
    ["tags", null],
  ])("renders a guide draft whose %s is missing", (field, value) => {
    const draft = draftGuide({ [field]: value });
    const html = renderToStaticMarkup(<PageTemplate<Schema> templates={templates} page={draft} />);
    expect(html).toContain('<article class="text-page">');
    expect(pageHead<Schema>(templates, draft)).toBeTruthy();
  });

  it.each([
    ["heading", null],
    ["summary", null],
    ["body", null],
  ])("renders a landing page draft whose %s is missing", (field, value) => {
    const draft = draftFront({ [field]: value });
    const html = renderToStaticMarkup(<PageTemplate<Schema> templates={templates} page={draft} />);
    expect(html).toContain('<div class="front">');
    expect(pageHead<Schema>(templates, draft)).toBeTruthy();
  });

  it("draws the contact page's form, and nothing for a form that isn't live", () => {
    const contact: ResolvedEntry<LandingPage> = {
      ...front,
      route: { site: "main", locale: "en", path: "/contact" },
      breadcrumbs: [{ id: "home", type: "landingPage", sys: { title: "Halvard Outdoor", url: "/" } }],
      entry: {
        ...front.entry,
        sys: { ...front.entry.sys, url: "/contact", title: "Contact us" },
        fields: { ...front.entry.fields, slug: "contact", heading: "Contact us", form: { id: "0195f3a2-0000-7000-8000-000000000050", type: "form", sys: { title: "Contact us", url: null, locale: null } } },
      },
    };
    const form = {
      id: "0195f3a2-0000-7000-8000-000000000050",
      type: "form",
      locale: "en",
      sys: { ...article.sys, title: "Contact us", url: null },
      fields: {
        title: "Contact us",
        submitText: "Send",
        successMessage: "Thank you for your message.",
        successPage: null,
        retentionDays: null,
        inputs: [
          { key: "name", type: "formShortTextInput", sys: { ref: null }, fields: { label: "Your name", helpText: null, required: true, name: "name", minLength: null, maxLength: null } },
        ],
      },
    } as unknown as FormEntry;
    const live = renderToStaticMarkup(
      <ContactFormContext.Provider value={{ form, state: null, instance: "0" }}>
        <PageTemplate<Schema> templates={templates} page={contact} />
      </ContactFormContext.Provider>,
    );
    expect(live).toContain('<section class="contact" aria-labelledby="contact-form-heading">');
    expect(live).toContain("<h2 id=\"contact-form-heading\">Write to us</h2>");
    expect(live).toContain("aronia-form-form");
    expect(live).toContain('name="answers[name]"');
    expect(live).toContain("Your name");
    const stub = renderToStaticMarkup(
      <ContactFormContext.Provider value={{ form: null, state: null, instance: "0" }}>
        <PageTemplate<Schema> templates={templates} page={contact} />
      </ContactFormContext.Provider>,
    );
    expect(stub).not.toContain("aronia-form-form");
    expect(stub).toContain("<h1>Contact us</h1>");
  });

  it("formats dates without shifting them across time zones", () => {
    expect(formatDate("2027-01-01")).toBe("1 January 2027");
    expect(formatDate("2027-01-01", "nb")).toBe("1. januar 2027");
  });
});
