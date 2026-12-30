// Two changes of one rich text joined (`joinText.ts`), and what the buffer makes of them: changes in different blocks go
// together, the same block is a choice, and no side's words go without one.
import fc from "fast-check";
import type { JsonValue } from "@aronia-cms/client";
import { describe, expect, it } from "vitest";
import { EditBuffer, bothOf } from "../src/model/patch.js";
import { joinTexts, type Side } from "../src/model/joinText.js";
import { merge } from "../src/model/undo.js";
import type { JsonObject } from "../src/model/diff.js";

const p = (text: string): JsonObject => ({ type: "paragraph", content: [{ type: "text", text }] });
const doc = (...blocks: (string | JsonObject)[]): JsonObject => ({ type: "doc", attrs: { schemaVersion: 1 }, content: blocks.map((b) => (typeof b === "string" ? p(b) : b)) });
const list = (...items: JsonObject[][]): JsonObject => ({ type: "bulletList", content: items.map((content) => ({ type: "listItem", content })) });
const component = (key: string, title: string): JsonObject => ({ type: "component", attrs: { key, componentType: "quote", fields: { title } } });
const words = (value: JsonValue): string[] => (JSON.stringify(value).match(/"text":"[^"]*"/g) ?? []).map((t) => t.slice(8, -1));
const join = (base: JsonValue, ours: JsonValue, theirs: JsonValue) => joinTexts(base, ours, theirs, () => "fresh")!;

describe("changes in different blocks", () => {
  it.each<[string, JsonObject, JsonObject, JsonObject, string[]]>([
    ["two paragraphs", doc("a", "b", "c"), doc("a1", "b", "c"), doc("a", "b", "c1"), ["a1", "b", "c1"]],
    ["two beside each other", doc("a", "b"), doc("a1", "b"), doc("a", "b1"), ["a1", "b1"]],
    ["one written after the paragraph the other changed", doc("a"), doc("a", "new"), doc("a1"), ["a1", "new"]],
    ["one written before it", doc("a", "b"), doc("a", "new", "b"), doc("a", "b1"), ["a", "new", "b1"]],
    ["one taken out, another changed", doc("a", "b", "c"), doc("a", "c"), doc("a", "b", "c1"), ["a", "c1"]],
    ["the same change by both", doc("a", "b"), doc("a1", "b"), doc("a1", "b1"), ["a1", "b1"]],
    ["two items of a list", doc(list([p("a")], [p("b")])), doc(list([p("a1")], [p("b")])), doc(list([p("a")], [p("b1")])), ["a1", "b1"]],
  ])("join: %s", (_, base, ours, theirs, expected) => {
    const joined = join(base, ours, theirs);
    expect(joined.certain).toBe(true);
    for (const side of ["mine", "theirs", "both"] as const) expect(words(joined.pick(side))).toEqual(expected);
  });
});

describe("the same block changed by both", () => {
  const picks = (base: JsonValue, ours: JsonValue, theirs: JsonValue) => {
    const joined = join(base, ours, theirs);
    expect(joined.certain).toBe(false);
    return (["mine", "theirs", "both"] as const).map((side: Side) => words(joined.pick(side)));
  };

  it("is a choice for that block, with what each changed elsewhere in every answer", () => {
    expect(picks(doc("a", "b", "c", "d"), doc("a1", "b", "cM", "d"), doc("a", "b", "cT", "d1"))).toEqual([
      ["a1", "b", "cM", "d1"],
      ["a1", "b", "cT", "d1"],
      ["a1", "b", "cT", "cM", "d1"],
    ]);
    expect(words(join(doc("a", "c"), doc("a", "cM"), doc("a", "cT")).contested.mine)).toEqual(["cM"]);
  });

  it("is a choice where both wrote something new at the same place, also in an empty field", () => {
    expect(picks(doc("a"), doc("a", "mine"), doc("a", "theirs"))).toEqual([["a", "mine"], ["a", "theirs"], ["a", "theirs", "mine"]]);
    expect(picks(null, doc("mine"), doc("theirs"))).toEqual([["mine"], ["theirs"], ["theirs", "mine"]]);
  });

  it("is a choice where one took out what the other changed", () => {
    expect(picks(doc("a", "b"), doc("a"), doc("a", "b1"))).toEqual([["a"], ["a", "b1"], ["a", "b1"]]);
  });

  it("gives a component that is kept twice a key of its own", () => {
    const joined = join(doc(component("k", "a")), doc(component("k", "mine")), doc(component("k", "theirs")));
    expect(joined.pick("both")).toEqual(doc(component("k", "theirs"), component("fresh", "mine")));
    expect(joined.pick("mine")).toEqual(doc(component("k", "mine")));
  });

  it("is the whole text where a component moved on one side and changed on the other", () => {
    const joined = join(doc(component("k", "a"), "b"), doc("b", component("k", "a")), doc(component("k", "a1"), "b"));
    expect(joined.certain).toBe(false);
    expect(joined.pick("mine")).toEqual(doc("b", component("k", "a")));
    expect(joined.pick("theirs")).toEqual(doc(component("k", "a1"), "b"));
  });

  it("isn't for other values", () => {
    expect(joinTexts("a", "b", "c")).toBeNull();
    expect(joinTexts(null, null, null)).toBeNull();
  });
});

describe("whatever both wrote", () => {
  const blocks = fc.array(fc.constantFrom("a", "b", "c", "d", "e", "f"), { maxLength: 7 });
  /** A side: blocks taken out, changed, or put in, each new text its own. */
  const side = (name: string) => fc.array(fc.record({ at: fc.nat(7), act: fc.constantFrom("change", "insert", "remove") }), { maxLength: 4 }).map((acts) => (base: string[]) => {
    const out = [...base];
    acts.forEach(({ at, act }, i) => {
      const where = Math.min(at, out.length);
      if (act === "insert") out.splice(where, 0, `${name}${i}`);
      else if (where < out.length) out.splice(where, 1, ...(act === "change" ? [`${name}${i}`] : []));
    });
    return out;
  });

  it("keeping both loses no words of either, and each side keeps all of its own", () => {
    fc.assert(
      fc.property(blocks, side("m"), side("t"), (base, mine, theirs) => {
        const [m, t] = [mine(base), theirs(base)];
        const joined = join(doc(...base), doc(...m), doc(...t));
        const has = (s: Side, own: string[], mark: string) => {
          const there = words(joined.pick(s));
          for (const word of own.filter((w) => w.startsWith(mark))) expect(there).toContain(word);
        };
        has("both", m, "m");
        has("both", t, "t");
        has("mine", m, "m");
        has("theirs", t, "t");
        // Whoever is asked first, the same is certain.
        expect(join(doc(...base), doc(...t), doc(...m)).certain).toBe(joined.certain);
        if (joined.certain) expect(joined.pick("mine")).toEqual(joined.pick("theirs"));
      }),
      { numRuns: 500 },
    );
  });

  it("with one side unchanged, it is the other", () => {
    fc.assert(fc.property(blocks, side("m"), (base, mine) => {
      const m = doc(...mine(base));
      expect(join(doc(...base), m, doc(...base)).pick("both")).toEqual(m);
      expect(join(doc(...base), doc(...base), m).pick("both")).toEqual(m);
    }));
  });
});

describe("a form with an unsent change", () => {
  const typed = (base: JsonObject, mine: JsonObject) => {
    const buffer = new EditBuffer({ body: base }, 1, () => "key");
    buffer.set("body", mine);
    return buffer;
  };

  it("sends both changes when they are in different paragraphs", () => {
    const buffer = typed(doc("a", "b"), doc("a1", "b"));
    expect(buffer.refresh({ body: doc("a", "b1") }, 2)).toEqual([]);
    expect(words(buffer.local()["body"]!)).toEqual(["a1", "b1"]);
    expect(buffer.take()!.changes).toMatchObject([{ path: "body", value: doc("a1", "b1") }]);
  });

  it("keeps the words that were on their way when typing went on over them", () => {
    const buffer = typed(doc("a", "b"), doc("aM", "b"));
    buffer.take();
    buffer.set("body", doc("aM", "bM"));
    expect(buffer.conflicted({ body: doc("aT", "b") }, 2)).toHaveLength(1);
    buffer.keepBoth("body");
    expect(words(buffer.local()["body"]!)).toEqual(["aT", "aM", "bM"]);
  });

  it.each<[("keepMine" | "takeTheirs" | "keepBoth"), string[]]>([
    ["keepMine", ["aM", "b1"]],
    ["takeTheirs", ["aT", "b1"]],
    ["keepBoth", ["aT", "aM", "b1"]],
  ])("%s decides only the paragraph both changed", (choice, expected) => {
    const buffer = typed(doc("a", "b"), doc("aM", "b"));
    buffer.refresh({ body: doc("aT", "b1") }, 2);
    buffer[choice]("body");
    expect(words(buffer.local()["body"]!)).toEqual(expected);
    expect(buffer.conflicts.size).toBe(0);
  });

  it("sends your other paragraphs with theirs", () => {
    const buffer = typed(doc("a", "b"), doc("aM", "bM"));
    buffer.refresh({ body: doc("aT", "b") }, 2);
    buffer.takeTheirs("body");
    expect(buffer.pending).toMatchObject([{ path: "body", value: doc("aT", "bM") }]);
  });

  it("keeps both of a plain text, one after the other", () => {
    expect(bothOf({ path: "summary", mine: "Mine.", theirs: "Theirs.\n" })).toBe("Theirs.\n\nMine.");
    expect(bothOf({ path: "summary", mine: "", theirs: "Theirs." })).toBeNull();
    expect(bothOf({ path: "size", mine: 1, theirs: 2 })).toBeNull();
  });
});

it("undoing one's own paragraph leaves another's in the same text", () => {
  // Shown: both changes; without the person's: only theirs.
  expect(words(merge(undefined, "body", doc("a1", "b"), doc("a", "b"), doc("a1", "b1"), "theirs") as JsonValue)).toEqual(["a", "b1"]);
});
