// The compare route's list of an entry's changes in reading order and which view leads it (M24, issue #552).
import { describe, expect, it } from "vitest";
import type { JsonValue } from "@aronia-cms/client";
import { changesetDiff, changesets, ids } from "../testing/fixtures.js";
import { defaultCompareView, listEntryChanges, outlineBlocks, outlineWindow, type EntryLike } from "../src/model/changes.js";
import type { FormModel } from "../src/model/form.js";

const type = (fields: [string, string][]): FormModel =>
  ({
    types: new Map([["eventPage", { key: "eventPage", kind: "entry", fields: fields.map(([key, kind]) => ({ key, kind })) }]]),
    objects: new Map(),
    enums: new Map(),
    labels: {},
  }) as unknown as FormModel;

const fieldDefs = type([
  ["summary", "text"],
  ["starts", "instant"],
  ["body", "richText"],
  ["hero", "ref"],
  ["sections", "components"],
]);

const doc = (...blocks: JsonValue[]): JsonValue => ({ type: "doc", attrs: { schemaVersion: 1 }, content: blocks });
const p = (text: string): JsonValue => ({ type: "paragraph", content: [{ type: "text", text }] });
const component = (): JsonValue => ({ type: "component", attrs: { key: "q1", componentType: "quote", fields: { text: "Hi" } } });

function entry(over: Partial<EntryLike> = {}): EntryLike {
  return { type: "eventPage", created: false, parts: [{ locale: "en", changes: [{ path: "summary", before: "A", after: "B" }] }], changes: [], ...over };
}

describe("listEntryChanges", () => {
  const fixture = (changesetDiff(changesets.newsletter, {}) as { entries: unknown[] }).entries.find((e) => (e as { entry: string }).entry === ids.gardenTalk) as EntryLike;

  it("lists a rich-text entry's changed fields and blocks in reading order, with block fingerprints and fallbacks", () => {
    const changes = listEntryChanges(fixture, fieldDefs);
    expect(changes.map((c) => [c.kind, c.path, c.key])).toEqual([
      ["field", "summary", "p0:summary"],
      ["field", "starts", "p0:starts"],
      ["block", "body", "p0:body:b0"],
      ["block", "body", "p0:body:b2"],
      ["field", "summary", "p1:summary"],
    ]);
    const edited = changes[2]!;
    expect(edited.before).toEqual({ path: "body", text: "Bring your questions and a cutting or two. The talk is free.", occurrence: 0 });
    expect(edited.after).toEqual({
      path: "body",
      text: "Bring your questions and a cutting or two. The talk is free, and there is coffee from half past five.".slice(0, 64),
      occurrence: 0,
    });
    const added = changes[3]!;
    expect(added.before).toBeUndefined();
    expect(added.after).toEqual({ path: "body", text: "The courtyard is step-free; ask at the desk for a chair.", occurrence: 0 });
    // A block on one side only names the kept block before it on the other side to scroll to.
    expect(added.scrollBefore).toEqual({ path: "body", text: "Read about our opening hours before you come.", occurrence: 0 });
    expect(added.scrollAfter).toEqual(added.after);
    expect(added.scrollBefore?.occurrence).toBe(0);
    // The outline's blocks are only the ones each side has (the added block isn't borrowed onto Before), and the
    // current change is indexed per side only where that side has it.
    const outline = outlineBlocks(changes, "p0:body:b0");
    expect(outline.before).toHaveLength(1);
    expect(outline.after).toHaveLength(2);
    expect(outline.currentBefore).toBe(0);
    expect(outline.currentAfter).toBe(0);
    const addedOutline = outlineBlocks(changes, added.key);
    expect(addedOutline.before).toHaveLength(1);
    expect(addedOutline.after).toHaveLength(2);
    expect(addedOutline.currentBefore).toBeUndefined();
    expect(addedOutline.currentAfter).toBe(1);
    const summary = outlineBlocks(changes, "p0:summary");
    expect(summary.currentBefore).toBeUndefined();
    expect(summary.currentAfter).toBeUndefined();
  });

  it("doesn't borrow a block reference onto the other side to outline an unchanged equal block", () => {
    const note = p("Note");
    const a = p("A");
    const changes = listEntryChanges(
      { type: "eventPage", created: false, parts: [{ locale: "en", changes: [{ path: "body", before: doc(a, note), after: doc(note, a, note) }] }], changes: [] },
      fieldDefs,
    );
    const outline = outlineBlocks(changes, null);
    // Only the added leading Note changed; the unchanged A and Note before it are not outlined by a borrowed reference.
    expect(outline.before).toEqual([]);
    expect(outline.after).toEqual([{ path: "body", text: "Note", occurrence: 0 }]);
    const added = changes.find((c) => c.kind === "block" && c.after?.text === "Note" && c.before === undefined)!;
    expect(added.after).toEqual({ path: "body", text: "Note", occurrence: 0 });
    expect(added.before).toBeUndefined();
    const current = outlineBlocks(changes, added.key);
    expect(current.currentBefore).toBeUndefined();
    expect(current.currentAfter).toBe(0);
  });

  it("names a changed component inside rich text by its own address, alongside other changed blocks", () => {
    const component = (text: string): JsonValue => ({ type: "component", attrs: { key: "q1", componentType: "quote", fields: { text } } });
    const before = doc(p("One old sentence"), component("Quoted old"));
    const after = doc(p("One new sentence"), component("Quoted new"), p("Added later"));
    const changes = listEntryChanges(
      { type: "eventPage", created: false, parts: [{ locale: "en", changes: [{ path: "body", before, after }] }], changes: [] },
      fieldDefs,
    );
    const blockChanges = changes.filter((c) => c.kind === "block");
    expect(blockChanges.some((c) => c.before !== undefined && c.after !== undefined)).toBe(true);
    expect(blockChanges.some((c) => c.beforeComponent === "body[k:q1]")).toBe(true);
    expect(blockChanges.some((c) => c.afterComponent === "body[k:q1]")).toBe(true);
    const outline = outlineBlocks(changes, null);
    expect(outline.beforeComponents).toEqual(["body[k:q1]"]);
    expect(outline.afterComponents).toEqual(["body[k:q1]"]);
    expect(outline.before.length).toBeGreaterThan(0);
    expect(outline.after.length).toBeGreaterThan(0);
    const componentChange = blockChanges.find((c) => c.beforeComponent !== undefined)!;
    expect(outlineBlocks(changes, componentChange.key).currentComponentBefore).toBe("body[k:q1]");
  });

  it("windows outline blocks around the current one so it stays outlined past the overlay's cap", () => {
    const blocks = Array.from({ length: 80 }, (_, i) => p(`Block ${i} text`));
    const window = outlineWindow(blocks, 70, 64);
    expect(window.items).toHaveLength(64);
    expect(window.current).toBeDefined();
    expect(window.items[window.current!]).toEqual(blocks[70]);
    expect(outlineWindow(blocks, 5, 64).items[0]).toEqual(blocks[0]);
    expect(outlineWindow(blocks, 5, 64).current).toBe(5);
    expect(outlineWindow(blocks, undefined, 64).items).toHaveLength(64);
  });

  it("counts a changed link target in a block, a table row and a list item, and never as unchanged", () => {
    const txt = (text: string, href?: string): JsonValue => ({ type: "text", text, ...(href ? { marks: [{ type: "link", attrs: { kind: "external", href } }] } : {}) });
    const paragraph = (text: string, href: string): JsonValue => ({ type: "paragraph", content: [txt("Read the "), txt(text, href), txt(" first")] });
    const rich = doc(paragraph("guide", "https://example.org/old"));
    const listOf = (before: JsonValue): EntryLike => ({ type: "eventPage", created: false, parts: [{ locale: "en", changes: [{ path: "body", before, after: doc(paragraph("guide", "https://example.org/new")) }] }], changes: [] });
    const blockChanges = listEntryChanges(listOf(rich), fieldDefs);
    expect(blockChanges.map((c) => [c.kind, c.key])).toEqual([["block", "p0:body:b0"]]);

    const table = (href: string): JsonValue => ({
      type: "table",
      content: [{ type: "tableRow", content: [{ type: "tableCell", content: [paragraph("guide", href)] }] }],
    });
    const rowChanges = listEntryChanges(
      { type: "eventPage", created: false, parts: [{ locale: "en", changes: [{ path: "body", before: doc(table("https://example.org/old")), after: doc(table("https://example.org/new")) }] }], changes: [] },
      fieldDefs,
    );
    expect(rowChanges.map((c) => c.kind)).toEqual(["tableRow"]);
    expect(rowChanges[0]!.before).toBeDefined();
    expect(rowChanges[0]!.after).toBeDefined();

    const list = (href: string): JsonValue => ({
      type: "bulletList",
      content: [
        { type: "listItem", content: [{ type: "paragraph", content: [txt("Keep this first")] }] },
        { type: "listItem", content: [paragraph("guide", href)] },
      ],
    });
    const listChanges = listEntryChanges(
      { type: "eventPage", created: false, parts: [{ locale: "en", changes: [{ path: "body", before: doc(list("https://example.org/old")), after: doc(list("https://example.org/new")) }] }], changes: [] },
      fieldDefs,
    );
    // A paired list is one list change, not one per item.
    expect(listChanges.map((c) => c.kind)).toEqual(["block"]);
    expect(listChanges[0]!.before).toBeDefined();
    expect(listChanges[0]!.after).toBeDefined();
  });

  it("counts each changed table row as its own change", () => {
    const cell = (text: string): JsonValue => ({ type: "tableCell", content: [p(text)] });
    const table = (rows: string[][]): JsonValue => ({
      type: "table",
      content: rows.map((row) => ({ type: "tableRow", content: row.map(cell) })),
    });
    const before = doc(table([["Name", "Value"], ["Alpha", "One"], ["Beta", "Two"]]));
    const after = doc(table([["Name", "Value"], ["Alpha", "One changed"], ["Beta", "Two"]]));
    const changes = listEntryChanges(
      { type: "eventPage", created: false, parts: [{ locale: "en", changes: [{ path: "body", before, after }] }], changes: [] },
      fieldDefs,
    );
    expect(changes.map((c) => c.kind)).toEqual(["tableRow"]);
    expect(changes[0]!.key).toBe("p0:body:b0:r1");
    expect(changes[0]!.before).toEqual({ path: "body", text: "AlphaOne", occurrence: 0 });
    expect(changes[0]!.after).toEqual({ path: "body", text: "AlphaOne changed", occurrence: 0 });
  });
});

describe("defaultCompareView", () => {
  it("opens text-only entries on Text and page where there is room, else Text; anything else opens on Pages", () => {
    // Only text and rich text (without components): Text and page on a wide screen, Text where there's no room or on a phone.
    const text = entry({
      parts: [
        {
          locale: "en",
          changes: [
            { path: "summary", before: "Old", after: "New" },
            { path: "body", before: doc(p("One")), after: doc(p("One"), p("Two")) },
          ],
        },
      ],
    });
    expect(defaultCompareView(text, fieldDefs, true, false)).toBe("both");
    expect(defaultCompareView(text, fieldDefs, false, false)).toBe("text");
    expect(defaultCompareView(text, fieldDefs, true, true)).toBe("text");
    // Anything else opens on Pages: a date, an image/reference, a component list, a created entry or a structural change.
    expect(defaultCompareView(entry({ parts: [{ locale: "en", changes: [{ path: "starts", before: "a", after: "b" }] }] }), fieldDefs, true, false)).toBe("pages");
    expect(defaultCompareView(entry({ parts: [{ locale: "en", changes: [{ path: "hero", before: null, after: { id: "0195f3b0-0000-7000-8000-0000000003a1" } }] }] }), fieldDefs, true, false)).toBe("pages");
    expect(defaultCompareView(entry({ parts: [{ locale: "en", changes: [{ path: "sections", before: null, after: [{ key: "a", type: "hero", fields: {} }] }] }] }), fieldDefs, true, false)).toBe("pages");
    expect(defaultCompareView(entry({ created: true }), fieldDefs, true, false)).toBe("pages");
    expect(defaultCompareView(entry({ parts: [], changes: [{ kind: "move", locale: null }] }), fieldDefs, true, false)).toBe("pages");
    expect(defaultCompareView(entry({ parts: [{ locale: "en", changes: [{ path: "body", before: doc(p("One")), after: doc(component()) }] }] }), fieldDefs, true, false)).toBe("pages");
    // An entry with no field changes at all opens on Pages.
    expect(defaultCompareView(entry({ parts: [] }), fieldDefs, true, false)).toBe("pages");
    expect(defaultCompareView(null, fieldDefs, true, false)).toBe("pages");
  });
});
