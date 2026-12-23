import { describe, expect, it } from "vitest";
import type { ComponentLike, RichText } from "../src/index.js";

// Type-level mirrors of the invalid null-attribute fixtures in tests/fixtures/richtext/invalid: what the validator
// rejects doesn't typecheck either. `tsc --noEmit` (part of `pnpm test`) fails if an @ts-expect-error stops erroring.
describe("rich-text types", () => {
  it("reject null for optional numbers and link titles and anchors, and unknown link attributes", () => {
    const docs: RichText[] = [
      // @ts-expect-error start is omitted, never null
      { type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "orderedList", attrs: { start: null }, content: [] }] },
      {
        type: "doc",
        attrs: { schemaVersion: 1 },
        content: [
          {
            type: "paragraph",
            // @ts-expect-error a link without a title omits it
            content: [{ type: "text", text: "x", marks: [{ type: "link", attrs: { kind: "external", href: "/", title: null } }] }],
          },
          {
            type: "paragraph",
            content: [
              {
                type: "text",
                text: "x",
                marks: [
                  {
                    type: "link",
                    attrs: {
                      kind: "internal",
                      ref: { id: "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", type: "article", sys: { title: "T", url: null } },
                      // @ts-expect-error an empty anchor is omitted, never null
                      anchor: null,
                    },
                  },
                ],
              },
            ],
          },
          {
            type: "paragraph",
            content: [
              {
                type: "text",
                text: "x",
                marks: [
                  {
                    type: "link",
                    attrs: {
                      kind: "external",
                      href: "https://example.com",
                      newTab: true,
                      // @ts-expect-error a link has no target: newTab is the attribute
                      target: "_blank",
                    },
                  },
                ],
              },
            ],
          },
        ],
      },
    ];
    expect(docs).toHaveLength(2);
  });

  it("allow null where TipTap writes it: heading id, code block language, cell colwidth", () => {
    const doc: RichText = {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [
        { type: "heading", attrs: { level: 2, id: null } },
        { type: "codeBlock", attrs: { language: null } },
        { type: "table", content: [{ type: "tableRow", content: [{ type: "tableCell", attrs: { colwidth: null }, content: [] }] }] },
      ],
    };
    expect(doc.content).toHaveLength(3);
  });

  it("let a field restricted to some blocks go where any rich text is accepted, and not the reverse", () => {
    // A [RichText(Allow = Paragraph | Lists)] field, passed to a renderer that takes any document (RichText.astro's value).
    const restricted: RichText<never, "paragraph" | "bulletList"> = { type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph" }] };
    const anyDoc: RichText<ComponentLike> = restricted;
    const plain: RichText = restricted;
    // @ts-expect-error a heading isn't one of the restricted field's blocks
    const narrowed: RichText<never, "paragraph"> = { type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "heading", attrs: { level: 2 } }] };
    // @ts-expect-error any document isn't a restricted one
    const back: RichText<never, "paragraph"> = plain;
    expect([anyDoc, narrowed, back]).toHaveLength(3);
  });
});
