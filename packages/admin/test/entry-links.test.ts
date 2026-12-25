// The `@` menu's rules (docs/spec/13-admin.md#the--menu): where it may open, what it searches, and what a chosen
// entry becomes: the same search as the entry picker (entries.search with a query, else entries.find), in the field's
// site and layer, and an ordinary internal link mark.
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { describe, expect, it } from "vitest";
import { entryLinkAttrs, entryLinkQueryAllowed, entryLinkText, ENTRY_LINK_MAX_QUERY, searchEntryLinks } from "../src/editor/richtext/entryLinks.js";

const entry = (id: string, type: string, title: string | null, url: string | null) => ({ id, type, title, url });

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

  it("names an untitled entry Untitled as the link's text, and makes an ordinary internal link", () => {
    expect(entryLinkText({ title: "Garden talk" }, "Untitled")).toBe("Garden talk");
    expect(entryLinkText({ title: null }, "Untitled")).toBe("Untitled");
    expect(entryLinkAttrs(entry("e1", "article", null, null))).toEqual({
      kind: "internal",
      ref: { id: "e1", type: "article", sys: { title: null, url: null } },
    });
    expect(entryLinkAttrs(entry("e2", "eventPage", "Spring", "/spring"))).toEqual({
      kind: "internal",
      ref: { id: "e2", type: "eventPage", sys: { title: "Spring", url: "/spring" } },
    });
  });

  it("lists recent entries with entries.find for an empty query and searches with entries.search for a query, in the field's site and layer", async () => {
    const calls: { op: string; input: unknown }[] = [];
    const api = {
      call: async (op: string, input: unknown) => {
        calls.push({ op, input });
        if (op === "entries.search") {
          return { items: [{ entry: entry("e1", "article", "Garden talk in April", "/talk"), score: 1, highlights: [] }], next: null };
        }
        return { items: [entry("e2", "landingPage", null, null), entry("e3", "landingPage", "Opening hours", null)], next: null };
      },
    } as unknown as AuthoringClient;

    const found = await searchEntryLinks(api, { types: ["article", "landingPage"], site: "main", changeset: "cs1" }, "");
    expect(calls[0]).toEqual({ op: "entries.find", input: { type: ["article", "landingPage"], changeset: "cs1", site: "main", sort: "-updatedAt", limit: 20 } });
    expect(found).toEqual([entry("e2", "landingPage", null, null), entry("e3", "landingPage", "Opening hours", null)]);

    const searched = await searchEntryLinks(api, { types: ["article", "landingPage"], site: "main", changeset: "cs1" }, "  Garden talk  ");
    expect(calls[1]).toEqual({ op: "entries.search", input: { q: "Garden talk", type: ["article", "landingPage"], changeset: "cs1", site: "main", limit: 20 } });
    expect(searched).toEqual([entry("e1", "article", "Garden talk in April", "/talk")]);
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
