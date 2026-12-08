import type { ResolvedEntry } from "@aronia-cms/client";
import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it } from "vitest";
import type { Article, Schema } from "../src/aronia.gen";
import { templates } from "../src/templates";
import { formatDate } from "../src/templates/ArticlePage";
import { PageTemplate, pageHead } from "@aronia-cms/tanstack-start";

const article: Article = {
  id: "0195f3a2-0000-7000-8000-000000000002",
  type: "article",
  locale: "en",
  sys: {
    site: "main",
    version: "0195f3b0-0000-7000-8000-000000000001",
    status: "published",
    title: "Hello <world>",
    url: "/hello-world",
    alternates: {},
    createdAt: "2027-03-01T09:00:00Z",
    updatedAt: "2027-03-01T09:00:00Z",
    publishedAt: "2027-03-01T09:30:00Z",
    firstPublishedAt: "2027-03-01T09:30:00Z",
    parent: "0195f3a2-0000-7000-8000-000000000001",
    requestedLocale: "en",
  },
  fields: {
    slug: "hello-world",
    heading: "Hello <world>",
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
    author: { id: "0195f3a2-0000-7000-8000-000000000003", type: "author", sys: { title: "Kari", url: null } },
    hero: null,
    tags: [{ id: "0195f3a2-0000-7000-8000-000000000004", type: "tag", sys: { title: "Guides", url: null } }],
    sections: [
      {
        key: "7Hq2",
        type: "hero",
        sys: { ref: null },
        fields: {
          headline: "Welcome",
          text: null,
          callToAction: { kind: "external", href: "https://docs.example.org/start", url: "https://docs.example.org/start" },
        },
      },
      { key: "Mx91", type: "quote", sys: { ref: null }, fields: { text: "Fewer surprises.", attribution: "An editor" } },
    ],
    factBox: null,
    seo: { title: null, description: null, noIndex: false },
  },
};

const page: ResolvedEntry<Article> = {
  kind: "entry",
  entry: article,
  route: { site: "main", locale: "en", path: "/hello-world" },
  breadcrumbs: [{ id: "0195f3a2-0000-7000-8000-000000000001", type: "article", sys: { title: "Home", url: "/" } }],
};

describe("the template registry", () => {
  it("renders the article template for an article, escaping its content", () => {
    const html = renderToStaticMarkup(<PageTemplate<Schema> templates={templates} page={page} />);
    expect(html).toContain("<h1>Hello &lt;world&gt;</h1>");
    expect(html).toContain('<time dateTime="2027-03-02">2 March 2027</time>');
    expect(html).toContain('<div class="body"><p><em>Body &amp; soul</em></p><blockquote class="pull-quote"><p>Said &lt;so&gt;</p></blockquote></div>');
    expect(html).toContain('<p class="kind kind-guide">guide</p>');
    expect(html).toContain('<a href="/">Home</a>');
    // A null summary renders nothing.
    expect(html).not.toContain('class="summary"');
    expect(html).toContain('<span class="author"> by Kari</span>');
    expect(html).toContain('<section class="hero"><h2>Welcome</h2><a href="https://docs.example.org/start">https://docs.example.org/start</a></section>');
    expect(html).toContain('<blockquote class="quote"><p>Fewer surprises.</p><footer>An editor</footer></blockquote>');
    expect(html).toContain("<li>Guides</li>");
  });

  it("derives head data from the template, over the entry's title", () => {
    expect(pageHead<Schema>(templates, page)).toEqual({ title: "Hello <world>", description: "Body & soul" });
    const withSeo = { ...page, entry: { ...article, fields: { ...article.fields, seo: { title: "Search", description: "Meta", noIndex: false } } } };
    expect(pageHead<Schema>(templates, withSeo)).toEqual({ title: "Search", description: "Meta" });
    const withSummary = { ...page, entry: { ...article, fields: { ...article.fields, summary: "Short" } } };
    expect(pageHead<Schema>(templates, withSummary).description).toBe("Short");
  });

  it("formats dates without shifting them across time zones", () => {
    expect(formatDate("2027-01-01")).toBe("1 January 2027");
  });
});
