// @vitest-environment happy-dom
// Field hints in preview (docs/spec/07-frontend.md#field-hints): the markup the shared fixture pins, the component's
// scope in a shared component, and nothing outside preview or without a hint (published HTML unchanged).
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import type { ReactNode } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it } from "vitest";
import type { Component, Entry } from "@aronia-cms/client";
import { componentEdit, type FieldHintMap } from "@aronia-cms/preview";
import { FieldHint, PreviewProvider } from "../src/index.js";

interface Fixtures {
  entry: { id: string; locale: string };
  cases: { name: string; path: string; hint: FieldHintMap[string]; attributes: Record<string, string>; text: string }[];
}
const root = join(dirname(fileURLToPath(import.meta.url)), "../../..");
const fixtures = JSON.parse(readFileSync(join(root, "tests/fixtures/hints/render.json"), "utf8")) as Fixtures;
type Article = Entry<"article", { heading: string | null; hero: string | null }, "en">;
const entry = (hints: FieldHintMap | null): Article =>
  ({ id: fixtures.entry.id, type: "article", locale: "en", sys: { ...({ hints } as object) }, fields: { heading: null, hero: null } }) as unknown as Article;
const session = { kind: "preview" as const, site: "main", changesets: [], shared: true, expiresAt: null };
const preview = (node: ReactNode) => renderToStaticMarkup(<PreviewProvider session={session}>{node}</PreviewProvider>);
const attributesOf = (html: string, name: string) => new RegExp(`${name}="([^"]*)"`).exec(html)?.[1] ?? null;

describe("FieldHint", () => {
  it.each(fixtures.cases)("renders $name from sys.hints, like the other adapters", ({ path, hint, attributes, text }) => {
    const hints = { [`${fixtures.entry.id}:${path}`]: hint };
    const html = preview(<FieldHint of={entry(hints)} field={path as "heading" | "hero"} />);
    for (const name of ["class", "data-aronia", "data-kind", "role", "aria-label"] as const) {
      expect(attributesOf(html, name), name).toBe(attributes[name]);
    }
    expect(html).toContain("data-aronia-hint");
    expect(html).toContain(`>${text}</span>`);
    expect(html).not.toContain("style=");
    expect(html).not.toContain("<script");
  });

  it("renders nothing outside preview or for a field the read has no hint for", () => {
    const hints = { [`${fixtures.entry.id}:heading`]: fixtures.cases[0]!.hint };
    expect(renderToStaticMarkup(<FieldHint of={entry(hints)} field="heading" />)).toBe("");
    expect(preview(<FieldHint of={entry(null)} field="heading" />)).toBe("");
    expect(preview(<FieldHint of={entry(hints)} field="hero" />)).toBe("");
  });

  it("addresses a component edit in the shared component's own entry and carries the page's hint map", () => {
    type Quote = Component<"quote", { text: string | null }>;
    type Page = Entry<"article", { box: Quote | null }, "en">;
    const label = { label: "Quotation", placeholder: "Say it", kind: "text" as const };
    const page = { id: "page", type: "article", locale: "en", sys: { hints: { "shared:text": label, "other:ignored": label } }, fields: { box: { key: "q", type: "quote", sys: { ref: "shared", locale: "nb" }, fields: { text: null } } } } as unknown as Page;
    const edit = componentEdit(page, "box", null, page.fields.box!.sys, true);
    const html = preview(<FieldHint of={edit} field="text" />);
    expect(attributesOf(html, "data-aronia")).toBe("shared:nb:text");
    expect(html).toContain('aria-label="Quotation: Say it"');
    expect(html).not.toContain("style=");
  });
});
