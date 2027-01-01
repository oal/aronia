// Structured data (docs/spec/07-frontend.md#structured-data) against the shared fixtures, which the Razor front end's
// graph (JsonLdGraph) runs too.
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { jsonLd, jsonLdText, type AnyEntry, type JsonLdInput, type JsonLdNode, type JsonLdOptions, type ResolvedEntry } from "../src/index.js";

interface Fixtures {
  cases: {
    name: string;
    page: ResolvedEntry<AnyEntry>;
    options: JsonLdOptions;
    pieces?: (JsonLdInput | null)[];
    componentPieces?: (JsonLdInput | readonly (JsonLdInput | null | undefined)[] | null)[];
    absolute?: [string | null, string | null][];
    graph: JsonLdNode[] | null;
  }[];
  text: string[];
}

const file = join(dirname(fileURLToPath(import.meta.url)), "../../../tests/fixtures/jsonld/cases.json");
const fixtures = JSON.parse(readFileSync(file, "utf8")) as Fixtures;

describe("jsonLd", () => {
  it.each(fixtures.cases.map((c) => [c.name, c] as const))("%s", (_, c) => {
    const asked: [string | null, string | null][] = [];
    const graph = jsonLd(c.page, {
      ...c.options,
      pieces: ({ absolute }) => {
        for (const [path] of c.absolute ?? []) asked.push([path, absolute(path)]);
        return c.pieces ?? null;
      },
      componentPieces: (c.componentPieces ?? []).map((part) => () => part),
    });
    expect(graph?.["@graph"] ?? null).toEqual(c.graph);
    expect(asked).toEqual(c.absolute ?? []);
  });

  it("names the organization to templates by the id the site gave it, and takes one node or none", () => {
    const { page, options } = fixtures.cases[0]!;
    const graph = jsonLd(page, {
      ...options,
      organization: { "@type": "Organization", "@id": "https://example.org/#us", name: "Example" },
      pieces: ({ ids }) => ({ "@type": "Article", headline: "x", publisher: { "@id": ids.organization } }),
    });
    expect(graph?.["@graph"].at(-1)).toMatchObject({ "@type": "Article", publisher: { "@id": "https://example.org/#us" } });
    expect(jsonLd(page, { ...options, pieces: () => undefined })?.["@graph"]).toHaveLength(2);
  });

  it("makes the organization's relative URLs absolute without changing the options", () => {
    const { page, options } = fixtures.cases[0]!;
    const organization = { "@type": "Organization", name: "Example AS", url: "/about", logo: "brand/logo.png", image: "/brand/image.jpg" } as const;
    const graph = jsonLd(page, { ...options, organization });
    expect(graph?.["@graph"][0]).toMatchObject({
      url: "https://www.example.com/about",
      logo: "https://www.example.com/brand/logo.png",
      image: "https://www.example.com/brand/image.jpg",
    });
    expect(organization).toEqual({ "@type": "Organization", name: "Example AS", url: "/about", logo: "brand/logo.png", image: "/brand/image.jpg" });
  });
});

describe("jsonLdText", () => {
  it.each(fixtures.text)("keeps %j inside its script", (value) => {
    const graph = { "@context": "https://schema.org" as const, "@graph": [{ "@type": "Thing", name: value }] };
    const text = jsonLdText(graph);
    expect(text).not.toMatch(/[<>&\u2028\u2029]/);
    expect(JSON.parse(text)).toEqual(graph);
  });
});
