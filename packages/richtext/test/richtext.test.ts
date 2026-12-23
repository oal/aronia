import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { fromMarkdown, toMarkdown, emptyRichText, isEmptyRichText, isSafeHref, toHtml, toPlainText, type RichText } from "../src/index.js";

const doc: RichText = {
  type: "doc",
  attrs: { schemaVersion: 1 },
  content: [
    { type: "heading", attrs: { level: 2, id: "intro" }, content: [{ type: "text", text: "Intro" }] },
    {
      type: "paragraph",
      content: [
        { type: "text", text: "Read " },
        {
          type: "text",
          text: "the guide",
          marks: [{ type: "bold" }, { type: "link", attrs: { kind: "external", href: "https://example.com/guide" } }],
        },
        { type: "hardBreak" },
        { type: "text", text: "a < b & c" },
      ],
    },
    {
      type: "bulletList",
      content: [
        { type: "listItem", content: [{ type: "paragraph", content: [{ type: "text", text: "One" }] }] },
        { type: "listItem", content: [{ type: "paragraph", content: [{ type: "text", text: "Two" }] }] },
      ],
    },
    { type: "orderedList", attrs: { start: 3 }, content: [{ type: "listItem", content: [{ type: "paragraph", content: [{ type: "text", text: "Three" }] }] }] },
    { type: "blockquote", content: [{ type: "paragraph", content: [{ type: "text", text: "Quoted", marks: [{ type: "italic" }] }] }] },
    { type: "codeBlock", attrs: { language: "ts" }, content: [{ type: "text", text: "const a = '<b>';" }] },
    { type: "horizontalRule" },
    {
      type: "table",
      content: [
        {
          type: "tableRow",
          content: [
            { type: "tableHeader", content: [{ type: "paragraph", content: [{ type: "text", text: "Name" }] }] },
            { type: "tableHeader", attrs: { colspan: 2 }, content: [{ type: "paragraph", content: [{ type: "text", text: "Value" }] }] },
          ],
        },
        {
          type: "tableRow",
          content: [
            { type: "tableCell", content: [{ type: "paragraph", content: [{ type: "text", text: "a" }] }] },
            { type: "tableCell", content: [{ type: "paragraph", content: [{ type: "text", text: "1" }] }] },
          ],
        },
      ],
    },
  ],
};

describe("toHtml", () => {
  it("renders every node and mark", () => {
    expect(toHtml(doc)).toBe(
      '<h2 id="intro">Intro</h2>' +
        '<p>Read <strong><a href="https://example.com/guide">the guide</a></strong><br>a &lt; b &amp; c</p>' +
        "<ul><li><p>One</p></li><li><p>Two</p></li></ul>" +
        '<ol start="3"><li><p>Three</p></li></ol>' +
        "<blockquote><p><em>Quoted</em></p></blockquote>" +
        '<pre><code class="language-ts">const a = \'&lt;b&gt;\';</code></pre>' +
        "<hr>" +
        '<table><tbody><tr><th><p>Name</p></th><th colspan="2"><p>Value</p></th></tr><tr><td><p>a</p></td><td><p>1</p></td></tr></tbody></table>',
    );
  });

  it("escapes attribute values", () => {
    const html = toHtml({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [
        {
          type: "paragraph",
          content: [{ type: "text", text: "x", marks: [{ type: "link", attrs: { kind: "external", href: '/a?b="c"&d', title: "<t>" } }] }],
        },
      ],
    });
    expect(html).toBe('<p><a href="/a?b=&quot;c&quot;&amp;d" title="&lt;t&gt;">x</a></p>');
  });

  it("renders a link with an unsafe scheme as text", () => {
    const html = toHtml({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "paragraph", content: [{ type: "text", text: "x", marks: [{ type: "link", attrs: { kind: "external", href: "javascript:alert(1)" } }] }] }],
    });
    expect(html).toBe("<p>x</p>");
  });

  it("renders internal links by their resolved URL", () => {
    const html = toHtml({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [
        {
          type: "paragraph",
          content: [
            { type: "text", text: "live", marks: [{ type: "link", attrs: { kind: "internal", ref: { id: "1", type: "article", sys: { url: "/guide" } } } }] },
            { type: "text", text: " gone", marks: [{ type: "link", attrs: { kind: "internal", ref: { id: "2", type: "article", sys: { url: null } } } }] },
          ],
        },
      ],
    });
    expect(html).toBe('<p><a href="/guide">live</a> gone</p>');
  });

  it("puts an internal link into another locale on that locale's origin with links (a host per locale)", () => {
    const doc: RichText = {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [
        {
          type: "paragraph",
          content: [
            { type: "text", text: "en", marks: [{ type: "link", attrs: { kind: "internal", ref: { id: "1", type: "article", sys: { url: "/guide", locale: "en" } } } }] },
            { type: "text", text: " nb", marks: [{ type: "link", attrs: { kind: "internal", ref: { id: "2", type: "article", sys: { url: "/veiledning", locale: "nb" } } } }] },
          ],
        },
      ],
    };
    const links = { locale: "nb", origins: { en: "https://www.example.com", nb: "https://www.example.no" } };
    expect(toHtml(doc, { links })).toBe('<p><a href="https://www.example.com/guide">en</a><a href="/veiledning"> nb</a></p>');
    // Without links, or with every locale on one origin, the URL as returned.
    expect(toHtml(doc)).toBe('<p><a href="/guide">en</a><a href="/veiledning"> nb</a></p>');
    expect(toHtml(doc, { links: { locale: "nb", origins: { en: "https://www.example.com", nb: "https://www.example.com" } } })).toBe(
      '<p><a href="/guide">en</a><a href="/veiledning"> nb</a></p>',
    );
  });

  it("renders embedded components through the given renderers", () => {
    type Hero = { type: "hero"; fields: { headline: string } };
    const withHero: RichText<Hero> = {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "component", attrs: { key: "Q81m", componentType: "hero", fields: { headline: "Hi" } } }],
    };
    expect(toHtml(withHero)).toBe("");
    expect(toHtml(withHero, { components: { hero: (n) => `<section>${n.attrs.fields.headline}</section>` } })).toBe("<section>Hi</section>");
    // A shared one past what an entry's read expands comes without fields.
    const left = { ...withHero, content: [{ type: "component", attrs: { key: "Q81m", componentType: "hero", ref: "shared" } }] } as unknown as RichText<Hero>;
    expect(toHtml(left, { components: { hero: (n) => `<section>${n.attrs.fields.headline}</section>` } })).toBe("");
  });

  it("renders the empty document as nothing", () => {
    expect(toHtml(emptyRichText())).toBe("");
    expect(isEmptyRichText(emptyRichText())).toBe(true);
    expect(isEmptyRichText(doc)).toBe(false);
  });
});

describe("toPlainText", () => {
  it("flattens blocks, lists and tables", () => {
    expect(toPlainText(doc)).toBe(
      ["Intro", "Read the guide\na < b & c", "One\nTwo", "Three", "Quoted", "const a = '<b>';", "Name\tValue\na\t1"].join("\n\n"),
    );
  });
});

// tests/fixtures/links, which the core's tests run too (LinkFixtureTests).
const links = JSON.parse(readFileSync(join(dirname(fileURLToPath(import.meta.url)), "../../../tests/fixtures/links/cases.json"), "utf8")) as {
  cases: { href: string; safe: boolean }[];
};

describe("isSafeHref", () => {
  it.each(links.cases.map((c) => [JSON.stringify(c.href), c] as const))("%s", (_, { href, safe }) => {
    expect(isSafeHref(href)).toBe(safe);
  });
});

describe("embedded components", () => {
  it("render with the renderers given, never with what every object has", () => {
    const doc = (componentType: string) =>
      ({ type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "component", attrs: { key: "a", componentType, fields: { text: "x" } } }] }) as unknown as RichText<{ type: "quote"; fields: { text: string } }>;
    const components = { quote: () => "<q>x</q>" };
    expect(toHtml(doc("quote"), { components })).toBe("<q>x</q>");
    for (const type of ["constructor", "toString", "valueOf", "__proto__", "hero"]) expect(toHtml(doc(type), { components })).toBe("");
  });
});

describe("toMarkdown", () => {
  it("renders components through the hook, and internal links by URL or as aronia: refs", () => {
    type Hero = { type: "hero"; fields: { headline: string } };
    const doc: RichText<Hero> = {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [
        {
          type: "paragraph",
          content: [
            {
              type: "text",
              text: "the guide",
              marks: [{ type: "link", attrs: { kind: "internal", ref: { id: "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", type: "article", sys: { url: "/en/guide" } } } }],
            },
          ],
        },
        { type: "component", attrs: { key: "k1", componentType: "hero", fields: { headline: "Big" } } },
      ],
    };
    expect(toMarkdown(doc)).toBe("[the guide](/en/guide)\n\n:::hero{#k1 headline=Big}\n:::");
    expect(toMarkdown(doc, { internalLinks: "ref", component: (node) => `> ${node.attrs.fields.headline}` })).toBe(
      "[the guide](aronia:0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90)\n\n> Big",
    );
  });

  it("writes a component as a directive when Markdown can say it, its one document field as the body", () => {
    type Card = { type: "card"; fields: { title: string | null; body: RichText; tags?: string[] } };
    const body: RichText = { type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text: "Hi" }] }] };
    const doc: RichText<Card> = {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [
        { type: "component", attrs: { key: "a", componentType: "card", fields: { title: "Two words", body } } },
        { type: "component", attrs: { key: "b", componentType: "card", fields: { title: null, body, tags: ["x"] } } },
        { type: "component", attrs: { key: "c", componentType: "card", fields: { title: "x", body }, ref: "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" } },
      ],
    };
    // A list field, or a shared component, can't be said: they are left out.
    expect(toMarkdown(doc)).toBe(':::card{#a title="Two words"}\nHi\n:::');
  });

  it("drops a link's newTab and says so when asked", () => {
    const doc: RichText = {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "paragraph", content: [{ type: "text", text: "Read", marks: [{ type: "link", attrs: { kind: "external", href: "https://example.com", newTab: true } }] }] }],
    };
    const warnings: string[] = [];
    expect(toMarkdown(doc, { warnings })).toBe("[Read](https://example.com)");
    expect(warnings).toEqual(["newTab"]);
  });

  it("drops what Markdown can't express and keeps the text", () => {
    const doc: RichText = {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "paragraph", content: [{ type: "text", text: "H", marks: [{ type: "underline" }] }, { type: "text", text: "2", marks: [{ type: "subscript" }] }, { type: "text", text: "O" }] }],
    };
    expect(toMarkdown(doc)).toBe("H2O");
  });

  it("escapes text so it reads back as itself", () => {
    const text = "1. not a list *nor* [a link](x) or `code` | ~~ <b> \\ _x_ snake_case";
    const doc: RichText = { type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text }] }] };
    expect(fromMarkdown(toMarkdown(doc)).doc).toEqual(doc);
  });
});
