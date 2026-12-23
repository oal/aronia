// The compare route's list of an entry's changes in reading order and which view leads it (M24, issue #552).
import { describe, expect, it } from "vitest";
import type { JsonValue } from "@aronia-cms/client";
import { changesetDiff, changesets, ids } from "../testing/fixtures.js";
import { defaultCompareView, listEntryChanges, outlineBlocks, type EntryLike } from "../src/model/changes.js";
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
    // The outline's blocks are the changed ones per side, with the current index when one is current.
    const outline = outlineBlocks(changes, "p0:body:b0");
    expect(outline.before).toHaveLength(2);
    expect(outline.after).toHaveLength(2);
    expect(outline.current).toBe(0);
    expect(outlineBlocks(changes, "p0:summary").current).toBeUndefined();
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
