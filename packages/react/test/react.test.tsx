import { readdirSync, readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it } from "vitest";
import { presetOf, type AssetStub, type Component, type Entry, type ResolvedEntry } from "@aronia-cms/client";
import { toHtml, type RichText as RichTextValue } from "@aronia-cms/richtext";
import { defineTemplates, Image, PageTemplate, pageHead, PreviewProvider, RichText, useEditable, type TemplateProps } from "../src/index.js";

const root = join(dirname(fileURLToPath(import.meta.url)), "../../../tests/fixtures/richtext/valid");
const fixtures = readdirSync(root)
  .filter((f) => f.endsWith(".json"))
  .sort()
  .map((f) => [f, JSON.parse(readFileSync(join(root, f), "utf8")) as { doc: RichTextValue; html: string }] as const);

const read = JSON.parse(readFileSync(join(root, "../html/read.json"), "utf8")) as {
  cases: { description: string; doc: RichTextValue; links?: { locale: string; origins: Record<string, string> }; html: string }[];
};

/**
 * React writes void elements as `<br/>`, attribute names as their DOM properties (`colSpan`; HTML ignores case) and
 * escapes apostrophes in text; otherwise the markup must be toHtml's.
 */
function normalize(html: string): string {
  return html.replace(/<(br|hr)\/>/g, "<$1>").replace(/ (col|row)Span=/g, " $1span=").replace(/&#39;|&#x27;/g, "'");
}

describe("RichText", () => {
  it.each(fixtures)("renders %s exactly as toHtml does", (_, fixture) => {
    expect(normalize(renderToStaticMarkup(<RichText value={fixture.doc} />))).toBe(normalize(fixture.html));
    expect(normalize(toHtml(fixture.doc))).toBe(normalize(fixture.html));
  });

  it.each(read.cases)("as read: $description", ({ doc, links, html }) => {
    expect(normalize(renderToStaticMarkup(<RichText value={doc} {...(links ? { links } : {})} />)).replaceAll("&quot;", '"')).toBe(normalize(html).replaceAll("&quot;", '"'));
  });

  type Hero = Component<"hero", { headline: string }>;
  type Quote = Component<"quote", { text: string; attribution: string | null }>;
  const doc: RichTextValue<Hero | Quote> = {
    type: "doc",
    attrs: { schemaVersion: 1 },
    content: [
      { type: "paragraph", content: [{ type: "text", text: "See ", marks: [] }, { type: "text", text: "the guide", marks: [{ type: "link", attrs: { kind: "internal", ref: { id: "0195", type: "article", sys: { title: "Guide", url: "/en/guide" } } } }] }] },
      { type: "component", attrs: { key: "Q81m", componentType: "hero", fields: { headline: "Inline <hero>" } } },
      { type: "component", attrs: { key: "Z2", componentType: "quote", fields: { text: "Hi", attribution: null } } },
      { type: "paragraph", content: [{ type: "text", text: "bad", marks: [{ type: "link", attrs: { kind: "external", href: "javascript:alert(1)" } }] }] },
    ],
  };

  it("renders components through the typed registry, internal links by their URL, and unsafe links as text", () => {
    const html = renderToStaticMarkup(
      <RichText
        value={doc}
        className="body"
        components={{ hero: ({ fields }) => <h2 className="hero">{fields.headline}</h2>, quote: ({ fields, node }) => <blockquote data-key={node.attrs.key}>{fields.text}</blockquote> }}
        marks={{ bold: ({ children }) => <b>{children}</b> }}
      />,
    );
    expect(html).toBe(
      '<div class="body"><p>See <a href="/en/guide">the guide</a></p><h2 class="hero">Inline &lt;hero&gt;</h2><blockquote data-key="Z2">Hi</blockquote><p>bad</p></div>',
    );
  });

  it("passes newTab to a custom link renderer and writes target and rel by default", () => {
    const linked: RichTextValue = {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "paragraph", content: [{ type: "text", text: "Read more", marks: [{ type: "link", attrs: { kind: "external", href: "https://example.com", newTab: true } }] }] }],
    };
    expect(renderToStaticMarkup(<RichText value={linked} />)).toBe('<p><a href="https://example.com" target="_blank" rel="noopener">Read more</a></p>');
    const custom = renderToStaticMarkup(
      <RichText
        value={linked}
        marks={{
          link: ({ mark, children }) => (
            <>
              <a href={mark.attrs.kind === "external" ? mark.attrs.href : undefined}>{children}</a>
              {mark.attrs.newTab ? <span aria-hidden="true"> ↗</span> : null}
            </>
          ),
        }}
      />,
    );
    expect(custom).toBe('<p><a href="https://example.com">Read more</a><span aria-hidden="true"> ↗</span></p>');
  });

  it("requires a renderer for every component type the field allows", () => {
    // @ts-expect-error quote has no renderer
    void (<RichText value={doc} components={{ hero: () => null }} />);
    // @ts-expect-error components are required when the field allows some
    void (<RichText value={doc} />);
    const plain: RichTextValue = { type: "doc", attrs: { schemaVersion: 1 }, content: [] };
    expect(renderToStaticMarkup(<RichText value={plain} />)).toBe("");
    // A draft in preview may have no value for a required rich-text field.
    expect(renderToStaticMarkup(<RichText value={null} />)).toBe("");
    expect(renderToStaticMarkup(<RichText value={undefined} />)).toBe("");
  });
});

const hero: AssetStub<"image"> = {
  id: "0195-image",
  type: "image",
  sys: { title: "Lake", url: null },
  url: "https://media.example.com/api/query/v1/assets/0195-image/lake.jpg?v=0123456789ab",
  mediaType: "image/jpeg",
  width: 800,
  height: 600,
  duration: null,
  createdAt: "2027-03-01T09:30:00Z",
  alt: "A lake at dawn",
  decorative: false,
  focalPoint: { x: 0.2, y: 0.5 },
  placeholder: null,
};
const schema = { presets: { card: { width: 640, height: 360, fit: "cover", formats: ["webp", "jpeg"] }, thumb: { width: 160, height: 160, fit: "cover", formats: ["webp"] } } } as const;

describe("Image", () => {
  it("renders a picture with AVIF and WebP sources, a JPEG fallback, width buckets up to the file's width, its size, alt and focal point", () => {
    const html = renderToStaticMarkup(<Image asset={hero} sizes="50vw" widths={[256, 640, 1200]} />);
    const url = hero.url!.replace(/&/g, "&amp;");
    expect(html).toBe(
      `<picture><source type="image/avif" srcSet="${url}&amp;w=256&amp;fmt=avif 256w, ${url}&amp;w=640&amp;fmt=avif 640w" sizes="50vw"/>` +
        `<source type="image/webp" srcSet="${url}&amp;w=256&amp;fmt=webp 256w, ${url}&amp;w=640&amp;fmt=webp 640w" sizes="50vw"/>` +
        `<img alt="A lake at dawn" width="800" height="600" loading="lazy" decoding="async" style="object-position:20% 50%" src="${url}&amp;w=640&amp;fmt=jpeg" ` +
        `srcSet="${url}&amp;w=256&amp;fmt=jpeg 256w, ${url}&amp;w=640&amp;fmt=jpeg 640w" sizes="50vw"/></picture>`,
    );
  });

  it("renders a decorative picture with an empty alt, even when the asset has alt text; an explicit alt still wins", () => {
    const decorative = renderToStaticMarkup(<Image asset={{ ...hero, decorative: true }} widths={[640]} />);
    expect(decorative).toContain('<img alt=""');
    expect(renderToStaticMarkup(<Image asset={{ ...hero, decorative: true }} alt="Shown" widths={[640]} />)).toContain('<img alt="Shown"');
    const svg = renderToStaticMarkup(<Image asset={{ ...hero, decorative: true, mediaType: "image/svg+xml" }} />);
    expect(svg).toContain('alt=""');
  });

  it("puts pictureClassName on the <picture> and className on the <img>; a plain <img> has no <picture>", () => {
    const html = renderToStaticMarkup(<Image asset={hero} className="img" pictureClassName="frame" widths={[640]} />);
    expect(html).toContain('<picture class="frame">');
    expect(html).toMatch(/<img [^>]*class="img"/);
    const svg = renderToStaticMarkup(<Image asset={{ ...hero, mediaType: "image/svg+xml" }} className="img" pictureClassName="frame" />);
    expect(svg).toBe(`<img class="img" alt="A lake at dawn" width="800" height="600" loading="lazy" decoding="async" style="object-position:20% 50%" src="${hero.url!.replace(/&/g, "&amp;")}"/>`);
  });

  it("offers AVIF with a preset only when the preset lists it", () => {
    const withAvif = { presets: { hero: { width: 1200, height: 600, fit: "cover", formats: ["avif", "webp", "jpeg"] } } } as const;
    const html = renderToStaticMarkup(<Image asset={hero} preset={presetOf(withAvif, "hero")} widths={[640]} />);
    expect(html).toContain('<source type="image/avif" srcSet="');
    expect(html).toContain("preset=hero&amp;w=640&amp;fmt=avif 640w");
    expect(renderToStaticMarkup(<Image asset={hero} preset={presetOf(schema, "card")} widths={[640]} />)).not.toContain("avif");
  });

  it("uses a preset's crop, size and formats", () => {
    const html = renderToStaticMarkup(<Image asset={hero} preset={presetOf(schema, "thumb")} widths={[64, 128, 256]} priority />);
    expect(html).toContain('width="160" height="160"');
    expect(html).toContain('loading="eager"');
    expect(html).toContain("preset=thumb&amp;w=128&amp;fmt=webp 128w");
    expect(html).not.toContain("<source");
    expect(html).not.toContain("fmt=jpeg");
    // @ts-expect-error an unknown preset is a compile error
    expect(() => presetOf(schema, "wide")).toThrow(TypeError);
  });

  it("renders other files as they are, and nothing without a file", () => {
    expect(renderToStaticMarkup(<Image asset={{ ...hero, mediaType: "image/svg+xml" }} alt="" />)).toBe(
      `<img alt="" width="800" height="600" loading="lazy" decoding="async" style="object-position:20% 50%" src="${hero.url!.replace(/&/g, "&amp;")}"/>`,
    );
    expect(renderToStaticMarkup(<Image asset={null} />)).toBe("");
  });
});

type Article = Entry<"article", { heading: string; sections: Component<"hero", { headline: string }>[] }, "en">;
type LandingPage = Entry<"landingPage", { heading: string }, "en">;
interface Schema {
  types: { article: Article; landingPage: LandingPage };
  pageTypes: "article" | "landingPage";
  sites: { main: { locales: "en" } };
}

const sys = { site: "main", version: "1", status: "published" as const, title: "Hello", url: "/hello", alternates: {}, createdAt: "", updatedAt: "", publishedAt: "", firstPublishedAt: "", parent: null, requestedLocale: "en" as const };
const article: Article = { id: "0195-a", type: "article", locale: "en", sys, fields: { heading: "Hello", sections: [{ key: "7Hq2", type: "hero", sys: { ref: null }, fields: { headline: "Hi" } }] } };

function ArticlePage({ entry }: TemplateProps<Schema, "article">) {
  const editable = useEditable();
  const section = entry.fields.sections[0]!;
  return (
    <article>
      <h1 {...editable(entry, "heading")}>{entry.fields.heading}</h1>
      <h2 {...editable.component(entry, "sections", section, "headline")}>{section.fields.headline}</h2>
    </article>
  );
}
ArticlePage.head = (entry: Article) => ({ description: `About ${entry.fields.heading}` });

describe("templates and editable", () => {
  const templates = defineTemplates<Schema>()({ article: ArticlePage, landingPage: ({ entry }) => <h1>{entry.fields.heading}</h1> });
  const page: ResolvedEntry<Article | LandingPage> = { kind: "entry", entry: article, route: { site: "main", locale: "en", path: "/hello" }, breadcrumbs: [] };

  it("renders the template for the entry's type, with editable attributes only in preview", () => {
    expect(renderToStaticMarkup(<PageTemplate<Schema> templates={templates} page={page} />)).toBe("<article><h1>Hello</h1><h2>Hi</h2></article>");
    const session = { kind: "preview" as const, site: "main", changesets: [], shared: true, expiresAt: null };
    expect(renderToStaticMarkup(<PreviewProvider session={session}><PageTemplate<Schema> templates={templates} page={page} /></PreviewProvider>)).toBe(
      '<article><h1 data-aronia="0195-a:en:heading">Hello</h1><h2 data-aronia="0195-a:en:sections[k:7Hq2].headline">Hi</h2></article>',
    );
    expect(pageHead<Schema>(templates, page)).toEqual({ title: "Hello", description: "About Hello" });
  });

  it("passes the template's componentJsonLd on", () => {
    const WithComponents = Object.assign(({ entry }: TemplateProps<Schema, "article">) => <h1>{entry.fields.heading}</h1>, {
      componentJsonLd: (entry: Article) => ({ "@type": "VideoObject", name: entry.fields.heading }),
    });
    const withComponents = defineTemplates<Schema>()({ article: WithComponents, landingPage: ({ entry }) => <h1>{entry.fields.heading}</h1> });
    const head = pageHead<Schema>(withComponents, page);
    expect(head.componentJsonLd).toBeTypeOf("function");
    expect(
      head.componentJsonLd!({
        url: "https://www.example.com/hello",
        ids: { page: "https://www.example.com/hello", website: "https://www.example.com/#website", organization: "https://www.example.com/#organization", breadcrumbs: "https://www.example.com/hello#breadcrumbs" },
        absolute: (path) => path ?? null,
      }),
    ).toEqual({ "@type": "VideoObject", name: "Hello" });
  });

  it("makes a missing page type a type error unless there is a fallback", () => {
    // @ts-expect-error landingPage has no template
    defineTemplates<Schema>()({ article: ArticlePage });
    const withFallback = defineTemplates<Schema>()({ article: ArticlePage, fallback: ({ entry }) => <p>{entry.type}</p> });
    const landing: ResolvedEntry<Article | LandingPage> = { ...page, entry: { ...article, type: "landingPage", fields: { heading: "Land" } } };
    expect(renderToStaticMarkup(<PageTemplate<Schema> templates={withFallback} page={landing} />)).toBe("<p>landingPage</p>");
    // A type named as something every object has is one without a template like any other.
    const named = { ...landing, entry: { ...landing.entry, type: "constructor" } } as unknown as typeof landing;
    expect(renderToStaticMarkup(<PageTemplate<Schema> templates={withFallback} page={named} />)).toBe("<p>constructor</p>");
  });
});
