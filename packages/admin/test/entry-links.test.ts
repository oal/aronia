// The `@` menu's rules (docs/spec/13-admin.md#the--menu): where it may open, what it searches, and what a chosen
// entry becomes: the same search as the entry picker (entries.search with a query, else entries.find), in the field's
// site and layer, and an ordinary internal link mark.
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { Schema } from "@tiptap/pm/model";
import { describe, expect, it } from "vitest";
import { entryLinkAttrs, entryLinkLabel, entryLinkPrefixAllowed, entryLinkQueryAllowed, entryLinkText, ENTRY_LINK_MAX_QUERY, searchEntryLinks } from "../src/editor/richtext/entryLinks.js";

const entry = (id: string, type: string, title: string | null, url: string | null, layer: string | null = null) => ({ id, type, title, url, layer });

const schema = new Schema({
  nodes: {
    doc: { content: "block+" },
    paragraph: { group: "block", content: "inline*", marks: "_" },
    text: { group: "inline" },
  },
  marks: {
    bold: {},
  },
});

describe("@ menu rules", () => {
  it("keeps the menu open for spaces in a title and closes it for overlong queries or a slash after a space", () => {
    expect(entryLinkQueryAllowed("")).toBe(true);
    expect(entryLinkQueryAllowed("Ingrid Berg")).toBe(true);
    expect(entryLinkQueryAllowed("Ingrid ")).toBe(true);
    expect(entryLinkQueryAllowed("x".repeat(ENTRY_LINK_MAX_QUERY))).toBe(true);
    expect(entryLinkQueryAllowed("x".repeat(ENTRY_LINK_MAX_QUERY + 1))).toBe(false);
    expect(entryLinkQueryAllowed(" /")).toBe(false);
    expect(entryLinkQueryAllowed("a /")).toBe(false);
    expect(entryLinkQueryAllowed("a/b")).toBe(true);
  });

  it("labels an untitled entry Untitled, and picks the link text: title, else typed query, else address", () => {
    expect(entryLinkLabel({ title: "Garden talk" }, "Untitled")).toBe("Garden talk");
    expect(entryLinkLabel({ title: null }, "Untitled")).toBe("Untitled");
    expect(entryLinkLabel({ title: "   " }, "Untitled")).toBe("Untitled");
    expect(entryLinkText("Garden talk", "ga", "/garden-talk")).toBe("Garden talk");
    expect(entryLinkText(null, "  ga  ", "/garden-talk")).toBe("ga");
    expect(entryLinkText(null, "", "/garden-talk")).toBe("/garden-talk");
    expect(entryLinkText(null, "", null)).toBeNull();
    expect(entryLinkText("  ", "", "")).toBeNull();
  });

  it("makes an ordinary internal link, with the title the choosing resolved", () => {
    expect(entryLinkAttrs(entry("e1", "article", null, null), null)).toEqual({
      kind: "internal",
      ref: { id: "e1", type: "article", sys: { title: null, url: null } },
    });
    expect(entryLinkAttrs(entry("e2", "eventPage", "Spring", "/spring"), "Våren")).toEqual({
      kind: "internal",
      ref: { id: "e2", type: "eventPage", sys: { title: "Våren", url: "/spring" } },
    });
  });

  it("allows @ after a space, opening bracket or quote, also after a formatted run, and not mid-word", () => {
    const doc = schema.node("doc", null, [
      schema.node("paragraph", null, [schema.text("Name", [schema.marks.bold.create()]), schema.text("@example.com")]),
      schema.node("paragraph", null, [schema.text("Name", [schema.marks.bold.create()]), schema.text(" @example.com")]),
      schema.node("paragraph", null, [schema.text("(@")]),
      schema.node("paragraph", null, [schema.text("«@")]),
      schema.node("paragraph", null, [schema.text("@")]),
    ]);
    const paragraphs = doc.content;
    const at = (index: number) => {
      let pos = 0;
      for (let i = 0; i < index; i++) pos += paragraphs.child(i).nodeSize;
      const text = paragraphs.child(index).textContent;
      return pos + 1 + text.lastIndexOf("@");
    };
    expect(entryLinkPrefixAllowed(doc, at(0))).toBe(false);
    expect(entryLinkPrefixAllowed(doc, at(1))).toBe(true);
    expect(entryLinkPrefixAllowed(doc, at(2))).toBe(true);
    expect(entryLinkPrefixAllowed(doc, at(3))).toBe(true);
    expect(entryLinkPrefixAllowed(doc, at(4))).toBe(true);
  });

  it("lists recent entries with entries.find for an empty query and searches with entries.search for a query, in the field's site and layer, with the signal", async () => {
    const calls: { op: string; input: unknown; options: unknown }[] = [];
    // As the core lists them: published or not, at the address the layer has them at.
    const listed = ({ url, ...rest }: ReturnType<typeof entry>) => ({ ...rest, url: null, address: url });
    const api = {
      call: async (op: string, input: unknown, options?: unknown) => {
        calls.push({ op, input, options });
        if (op === "entries.search") {
          return { items: [{ entry: listed(entry("e1", "article", "Garden talk in April", "/talk", "shared")), score: 1, highlights: [] }], next: null };
        }
        return { items: [listed(entry("e2", "landingPage", null, null)), listed(entry("e3", "landingPage", "Opening hours", null))], next: null };
      },
    } as unknown as AuthoringClient;
    const controller = new AbortController();

    const found = await searchEntryLinks(api, { types: ["article", "landingPage"], site: "main", changeset: "cs1" }, "", controller.signal);
    expect(calls[0]).toEqual({
      op: "entries.find",
      input: { type: ["article", "landingPage"], changeset: "cs1", site: "main", sort: "-updatedAt", limit: 20 },
      options: { signal: controller.signal },
    });
    expect(found).toEqual([entry("e2", "landingPage", null, null), entry("e3", "landingPage", "Opening hours", null)]);

    const searched = await searchEntryLinks(api, { types: ["article", "landingPage"], site: "main", changeset: "cs1" }, "  Garden talk  ", controller.signal);
    expect(calls[1]).toEqual({
      op: "entries.search",
      input: { q: "Garden talk", type: ["article", "landingPage"], changeset: "cs1", site: "main", limit: 20 },
      options: { signal: controller.signal },
    });
    expect(searched).toEqual([entry("e1", "article", "Garden talk in April", "/talk", "shared")]);
  });

  it("leaves out the type filter when links may point at every type", async () => {
    const calls: unknown[] = [];
    const api = {
      call: async (op: string, input: unknown) => {
        calls.push([op, input]);
        return { items: [], next: null };
      },
    } as unknown as AuthoringClient;
    await searchEntryLinks(api, { types: [], site: null, changeset: null }, "");
    expect(calls[0]).toEqual(["entries.find", { sort: "-updatedAt", limit: 20 }]);
  });
});
