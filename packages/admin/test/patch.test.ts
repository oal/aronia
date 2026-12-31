import type { JsonValue } from "@aronia-cms/client";
import { describe, expect, it } from "vitest";
import { applyAsPatch, EditBuffer, formatPath, getAt, identityOf, parsePath, pathOf, rebase, setAt, toPatch, type Change, type FieldShape, type Shape } from "../src/model/patch.js";
import { merge } from "../src/model/undo.js";

const fields = () => ({
  heading: "Hello",
  seo: { title: "Old title", description: null },
  sections: [
    { key: "a1", type: "hero", fields: { headline: "First" } },
    { key: "b2", type: "quote", fields: { text: "Second" } },
  ],
});

let counter = 0;
const keys = () => `key-${++counter}`;

describe("paths", () => {
  it("read and write fields, object fields and items by key", () => {
    expect(parsePath("sections[k:a1].headline")).toEqual([{ field: "sections" }, { key: "a1" }, { field: "headline" }]);
    expect(formatPath(parsePath("sections[k:a1].items[k:q-1].answer"))).toBe("sections[k:a1].items[k:q-1].answer");
    const f = fields();
    expect(getAt(f, "seo.title")).toBe("Old title");
    expect(getAt(f, "sections[k:b2].text")).toBe("Second");
    expect(getAt(f, "sections[k:zz].text")).toBeUndefined();
    const changed = setAt(f, "sections[k:a1].headline", "New");
    expect(getAt(changed, "sections[k:a1].headline")).toBe("New");
    expect(getAt(f, "sections[k:a1].headline")).toBe("First");
  });
});

describe("the edit buffer", () => {
  it("sends only the changed paths, with the revision it saw and one idempotency key per batch", () => {
    const buffer = new EditBuffer(fields(), 7, keys);
    buffer.set("heading", "Hi");
    buffer.set("heading", "Hi there");
    buffer.set("seo.title", "New title");
    const batch = buffer.take()!;
    expect(batch.baseRevision).toBe(7);
    expect(toPatch(batch.changes)).toEqual({ set: { heading: "Hi there", "seo.title": "New title" } });
    // The second value set before sending keeps what the first was based on.
    expect(batch.changes.find((c) => c.kind === "set" && c.path === "heading")).toMatchObject({ base: "Hello" });
    expect(buffer.retry()).toBe(batch);
    expect(buffer.take()).toBeNull();
  });

  it("leaves a text in the field the person writes in, and never a component they put where someone else put one", () => {
    const shape: Shape = { root: { type: "article" }, field: (_, key) => ({ kind: key === "factBox" ? "component" : "text", object: null }) };
    const buffer = new EditBuffer({ heading: "Hello", factBox: null }, 1, keys, shape);
    buffer.writingAt = () => true;
    buffer.set("heading", "Mine");
    buffer.set("factBox", { type: "factBox", fields: { title: "" } });
    const theirs = { type: "factBox", fields: { title: "Ingrid's facts" } };
    const conflicts = buffer.conflicted({ heading: "Theirs", factBox: theirs }, 2);
    expect(conflicts.map((c) => [c.path, c.stays === true]).sort()).toEqual([
      ["factBox", false],
      ["heading", true],
    ]);
    // The form shows theirs, which is what typing in it changes.
    expect(buffer.local()).toMatchObject({ heading: "Mine", factBox: theirs });
  });

  it("sends at most what one call takes, the rest in the batches after it, in order", () => {
    const buffer = new EditBuffer({ sections: [] }, 1, keys);
    const names = Array.from({ length: 1100 }, (_, i) => `n${i}`);
    buffer.pending = names.map((key, i): Change => ({ kind: "op", op: { op: "insert", path: "sections", value: { key, type: "hero", fields: {} }, ...(i > 0 ? { after: names[i - 1]! } : {}) } }));
    buffer.set("sections[k:n1099].headline", "Last");
    const shown = buffer.local();
    const sizes: number[] = [];
    for (let batch = buffer.take(); batch !== null; batch = buffer.take()) {
      sizes.push(batch.changes.length);
      buffer.succeeded(applyAsPatch(buffer.server, batch.changes), buffer.revision + 1);
      expect(buffer.local()).toEqual(shown);
    }
    expect(sizes).toEqual([1000, 100]);
    expect(buffer.server).toEqual(shown);
  });

  it("folds values set inside an unsent insert into the insert, and drops changes inside a removed item", () => {
    const buffer = new EditBuffer(fields(), 1, keys);
    buffer.op({ op: "insert", path: "sections", value: { key: "c3", type: "hero", fields: {} }, after: "b2" });
    buffer.set("sections[k:c3].headline", "Third");
    buffer.set("sections[k:a1].headline", "Changed");
    buffer.op({ op: "remove", path: "sections", key: "a1" });
    expect(buffer.local()["sections"]).toEqual([
      { key: "b2", type: "quote", fields: { text: "Second" } },
      { key: "c3", type: "hero", fields: { headline: "Third" } },
    ]);
    const patch = toPatch(buffer.take()!.changes);
    expect(patch.set).toBeUndefined();
    expect(patch.ops).toEqual([
      { op: "insert", path: "sections", value: { key: "c3", type: "hero", fields: { headline: "Third" } }, after: "b2" },
      { op: "remove", path: "sections", key: "a1" },
    ]);
  });

  it("removing an item that was only inserted here sends nothing for it", () => {
    const buffer = new EditBuffer(fields(), 1, keys);
    buffer.op({ op: "insert", path: "sections", value: { key: "c3", type: "hero", fields: {} } });
    buffer.op({ op: "move", path: "sections", key: "c3", before: "a1" });
    buffer.op({ op: "remove", path: "sections", key: "c3" });
    expect(buffer.dirty).toBe(false);
  });

  it("takes the server's answer as the new base and rebases values typed meanwhile", () => {
    const buffer = new EditBuffer(fields(), 1, keys);
    buffer.set("heading", "One");
    buffer.take();
    buffer.set("heading", "Two");
    buffer.succeeded({ ...fields(), heading: "One" }, 2);
    expect(buffer.revision).toBe(2);
    expect(buffer.pending).toEqual([{ kind: "set", path: "heading", value: "Two", base: "One" }]);
  });
});

describe("rebasing after a conflict", () => {
  it("settles a conflict inside an item with the item: removed here, or by someone else since", () => {
    const start = () => {
      const buffer = new EditBuffer(fields(), 1, keys);
      buffer.set("sections[k:a1].headline", "Mine");
      const now = setAt(fields(), "sections[k:a1].headline", "Theirs");
      expect(buffer.refresh(now, 2)).toHaveLength(1);
      return { buffer, now };
    };
    const here = start().buffer;
    here.op({ op: "remove", path: "sections", key: "a1" });
    expect([...here.conflicts]).toEqual([]);
    const { buffer, now } = start();
    buffer.refresh({ ...now, sections: (now["sections"] as never[]).slice(1) }, 3);
    expect(buffer.conflicts.get("sections[k:a1].headline")).toMatchObject({ mine: "Mine", gone: true });
    // Nothing can be written there any more: yours stays to be read, not sent into nothing.
    buffer.keepMine("sections[k:a1].headline");
    expect(buffer.pending).toEqual([]);
    expect(buffer.conflicts.size).toBe(1);
  });

  it("keeps where an item inserted here was moved to, and places nothing beside an insert taken out again", () => {
    const buffer = new EditBuffer(fields(), 1, keys);
    buffer.op({ op: "insert", path: "sections", value: { key: "c3", type: "hero", fields: {} } });
    buffer.op({ op: "move", path: "sections", key: "c3", before: "a1" });
    buffer.take();
    expect(buffer.conflicted({ ...fields(), heading: "Theirs" }, 2)).toEqual([]);
    expect((buffer.local()["sections"] as { key: string }[]).map((i) => i.key)).toEqual(["c3", "a1", "b2"]);
    const other = new EditBuffer(fields(), 1, keys);
    other.op({ op: "insert", path: "sections", value: { key: "c3", type: "hero", fields: {} }, after: "b2" });
    other.op({ op: "move", path: "sections", key: "a1", after: "c3" });
    other.op({ op: "remove", path: "sections", key: "c3" });
    expect(toPatch(other.take()!.changes).ops).toEqual([{ op: "move", path: "sections", key: "a1", after: "b2" }]);
  });

  it("names no item that isn't in the draft after one inserted here is taken out again, and keeps the order as shown", () => {
    const three = () => ({ sections: ["a", "b", "c"].map((key) => ({ key, type: "hero", fields: {} })) });
    const item = (key: string) => ({ key, type: "hero", fields: {} });
    const order = (buffer: EditBuffer) => (buffer.local()["sections"] as { key: string }[]).map((i) => i.key).join("");
    const list = { path: "sections" } as const;
    // Moved below it, and it is gone: nothing moved.
    let buffer = new EditBuffer(three(), 4, keys);
    buffer.op({ op: "insert", ...list, value: item("n"), after: "b" });
    buffer.op({ op: "move", ...list, key: "b", after: "n" });
    buffer.op({ op: "move", ...list, key: "b", before: "n" });
    expect(order(buffer)).toBe("abnc");
    buffer.op({ op: "remove", ...list, key: "n" });
    expect([order(buffer), buffer.pending]).toEqual(["abc", []]);
    // What it was placed beside is removed, and another put beside it.
    buffer.op({ op: "insert", ...list, value: item("n"), after: "b" });
    buffer.op({ op: "remove", ...list, key: "b" });
    buffer.op({ op: "insert", ...list, value: item("m"), after: "n" });
    buffer.op({ op: "remove", ...list, key: "n" });
    expect([order(buffer), toPatch(buffer.take()!.changes).ops]).toEqual(["amc", [{ op: "remove", ...list, key: "b" }, { op: "insert", ...list, value: item("m"), after: "a" }]]);
    // Put beside an item that was moved first, and then removed: it stays where that was moved to.
    buffer = new EditBuffer(three(), 4, keys);
    buffer.op({ op: "move", ...list, key: "a", after: "c" });
    buffer.op({ op: "insert", ...list, value: item("m"), after: "a" });
    buffer.op({ op: "remove", ...list, key: "a" });
    expect([order(buffer), toPatch(buffer.take()!.changes).ops]).toEqual(["bcm", [{ op: "insert", ...list, value: item("m"), after: "c" }, { op: "remove", ...list, key: "a" }]]);
  });

  it("names no item the core refused: what was placed beside it is placed beside the nearest there is, and it is held where it was moved to", () => {
    const item = (key: string) => ({ key, type: "hero", fields: {} });
    const refusal = { code: "validation", reason: null, message: "No" };
    const buffer = new EditBuffer({ sections: [item("a"), item("b")] }, 4, keys);
    buffer.op({ op: "insert", path: "sections", value: item("n"), after: "b" });
    buffer.op({ op: "remove", path: "sections", key: "b" });
    buffer.op({ op: "insert", path: "sections", value: item("m"), after: "n" });
    buffer.take();
    buffer.op({ op: "move", path: "sections", key: "n", before: "a" });
    buffer.refuse(new Set([0]), () => refusal);
    expect(toPatch(buffer.pending).ops).toEqual([{ op: "remove", path: "sections", key: "b" }, { op: "insert", path: "sections", value: item("m"), after: "a" }]);
    expect(buffer.held.map((h) => h.change)).toEqual([{ kind: "op", op: { op: "insert", path: "sections", value: item("n"), before: "a" } }]);
  });

  it("sends a value again when its path still holds what it was based on", () => {
    const changes: Change[] = [{ kind: "set", path: "sections[k:a1].headline", value: "Mine", base: "First" }];
    // Someone else changed the other component of the same list.
    const now = setAt(fields(), "sections[k:b2].text", "Theirs");
    const { resend, conflicts } = rebase(changes, now);
    expect(conflicts).toEqual([]);
    expect(resend).toEqual([{ kind: "set", path: "sections[k:a1].headline", value: "Mine", base: "First" }]);
  });

  it("shows both values when the path itself changed", () => {
    const changes: Change[] = [{ kind: "set", path: "heading", value: "Mine", base: "Hello" }];
    const { resend, conflicts } = rebase(changes, { ...fields(), heading: "Theirs" });
    expect(resend).toEqual([]);
    expect(conflicts).toEqual([{ path: "heading", mine: "Mine", theirs: "Theirs" }]);
  });

  it("keeps list operations whose keys are still there and drops the ones that went", () => {
    const changes: Change[] = [
      { kind: "op", op: { op: "move", path: "sections", key: "b2", before: "a1" } },
      { kind: "op", op: { op: "remove", path: "sections", key: "zz" } },
      { kind: "op", op: { op: "insert", path: "sections", value: { key: "c3", type: "hero", fields: {} }, after: "gone" } },
    ];
    const { resend, conflicts } = rebase(changes, fields());
    expect(conflicts).toEqual([]);
    expect(resend).toEqual([
      { kind: "op", op: { op: "move", path: "sections", key: "b2", before: "a1" } },
      { kind: "op", op: { op: "insert", path: "sections", value: { key: "c3", type: "hero", fields: {} } } },
    ]);
  });

  it("puts what still applies back first and returns the collisions with the latest value typed", () => {
    const buffer = new EditBuffer(fields(), 1, keys);
    buffer.set("heading", "Mine");
    buffer.set("seo.title", "My title");
    buffer.take();
    buffer.set("heading", "Mine, again");
    const conflicts = buffer.conflicted({ ...fields(), heading: "Theirs" }, 5);
    expect(conflicts).toEqual([{ path: "heading", mine: "Mine, again", theirs: "Theirs" }]);
    expect(buffer.revision).toBe(5);
    expect(buffer.pending).toEqual([{ kind: "set", path: "seo.title", value: "My title", base: "Old title" }]);
  });
});

describe("rebasing on every newer state (M12-A2)", () => {
  it("doesn't send a value typed while a batch was out over another person's save of the same field", () => {
    // Ola's batch changes the heading; while it is out he types a new SEO title. Kari saved the SEO title in between,
    // so the answer (a later revision) holds hers: Ola's title is a conflict, never sent over hers.
    const buffer = new EditBuffer(fields(), 1, keys);
    buffer.set("heading", "Ola's heading");
    buffer.take();
    buffer.set("seo.title", "Ola's title");
    const answer = { ...fields(), heading: "Ola's heading", seo: { title: "Kari's title", description: null } };
    const conflicts = buffer.succeeded(answer, 3);
    expect(conflicts).toEqual([{ path: "seo.title", mine: "Ola's title", theirs: "Kari's title" }]);
    expect(buffer.pending).toEqual([]);
    expect(buffer.take()).toBeNull();
  });

  it("does the same with a refresh, and keeps a value whose field nobody else changed", () => {
    const buffer = new EditBuffer(fields(), 1, keys);
    buffer.set("seo.title", "Ola's title");
    buffer.set("heading", "Ola's heading");
    const conflicts = buffer.refresh({ ...fields(), seo: { title: "Kari's title", description: null }, summary: "new" }, 2);
    expect(conflicts).toEqual([{ path: "seo.title", mine: "Ola's title", theirs: "Kari's title" }]);
    expect(buffer.revision).toBe(2);
    expect(toPatch(buffer.take()!.changes)).toEqual({ set: { heading: "Ola's heading" } });
  });

  it("ignores a refresh no newer than the state it has, and any refresh while a batch is out", () => {
    const buffer = new EditBuffer(fields(), 4, keys);
    buffer.refresh({ ...fields(), heading: "Old" }, 3);
    buffer.refresh({ ...fields(), heading: "Same revision" }, 4);
    expect(buffer.server["heading"]).toBe("Hello");
    buffer.set("summary", "x");
    buffer.take();
    buffer.refresh({ ...fields(), heading: "Newer" }, 6);
    expect(buffer.server["heading"]).toBe("Hello");
    // The answer is newer than the refresh would have been, and takes over.
    buffer.succeeded({ ...fields(), heading: "Newer", summary: "x" }, 7);
    expect(buffer.revision).toBe(7);
    expect(buffer.local()["heading"]).toBe("Newer");
  });

  it("makes a removal of an item someone else changed meanwhile a conflict", () => {
    const buffer = new EditBuffer(fields(), 1, keys);
    buffer.op({ op: "remove", path: "sections", key: "a1" });
    const now = setAt(fields(), "sections[k:a1].headline", "Kari's");
    const conflicts = buffer.refresh(now, 2);
    expect(conflicts).toMatchObject([{ path: "sections[k:a1]", op: { op: "remove", path: "sections", key: "a1" } }]);
    expect(buffer.take()).toBeNull();
    buffer.keepMine("sections[k:a1]");
    expect(toPatch(buffer.take()!.changes)).toEqual({ ops: [{ op: "remove", path: "sections", key: "a1" }] });
  });
});

describe("batches stay consistent", () => {
  it("drops a value resent after a conflict inside an item removed since", () => {
    const buffer = new EditBuffer(fields(), 1, keys);
    buffer.set("heading", "Mine");
    buffer.set("sections[k:a1].headline", "Changed");
    buffer.take();
    buffer.op({ op: "remove", path: "sections", key: "a1" });
    buffer.conflicted({ ...fields(), heading: "Theirs" }, 2);
    const patch = toPatch(buffer.take()!.changes);
    expect(patch.set).toBeUndefined();
    expect(patch.ops).toEqual([{ op: "remove", path: "sections", key: "a1" }]);
  });

  it("folds a list operation on a list set whole into the set", () => {
    const buffer = new EditBuffer(fields(), 1, keys);
    buffer.set("sections", [{ key: "a1", type: "hero", fields: { headline: "Only" } }]);
    buffer.op({ op: "insert", path: "sections", value: { key: "c3", type: "quote", fields: {} } });
    const patch = toPatch(buffer.take()!.changes);
    expect(patch.ops).toBeUndefined();
    expect(Object.keys(patch.set ?? {})).toEqual(["sections"]);
  });
});

describe("a refused batch", () => {
  it("holds the changes the refusal names, with their values still shown, and sends the rest", () => {
    const buffer = new EditBuffer(fields(), 1, keys);
    buffer.set("heading", "Fine");
    buffer.set("seo.title", "x".repeat(500));
    const batch = buffer.take()!;
    const index = batch.changes.findIndex((c) => c.kind === "set" && c.path === "seo.title");
    const held = buffer.refuse(new Set([index]), () => ({ code: "validation", reason: "fieldInvalid", message: "Too long." }));
    expect(held.map((h) => pathOf(h.change))).toEqual(["seo.title"]);
    expect(getAt(buffer.local(), "seo.title")).toBe("x".repeat(500));
    expect(toPatch(buffer.take()!.changes)).toEqual({ set: { heading: "Fine" } });
    // Typing at the refused place again replaces the held change.
    buffer.succeeded({ ...fields(), heading: "Fine" }, 2);
    buffer.set("seo.title", "Short");
    expect(buffer.held).toEqual([]);
    expect(toPatch(buffer.take()!.changes)).toEqual({ set: { "seo.title": "Short" } });
  });

  it("holds the whole batch when the refusal names no change, and discarding shows the saved values", () => {
    const buffer = new EditBuffer(fields(), 1, keys);
    buffer.set("heading", "A");
    buffer.take();
    buffer.refuse(new Set(), () => ({ code: "changesetNotOpen", reason: "changesetNotOpen", message: "Closed." }));
    expect(buffer.local()["heading"]).toBe("A");
    expect(buffer.unsaved).toBe(true);
    expect(buffer.take()).toBeNull();
    buffer.discardHeld();
    expect(buffer.local()["heading"]).toBe("Hello");
    expect(buffer.unsaved).toBe(false);
  });
});

describe("Undo over a batch on its way (#280)", () => {
  const list = (s1: string) => ({ sections: [{ key: "s1", type: "hero", fields: { headline: s1 } }, { key: "s2", type: "hero", fields: { headline: "Two" } }] });
  const path = "sections[k:s1].headline";
  const shape: Shape = { root: { type: "article" }, field: (_, key) => ({ kind: key === "sections" ? "components" : "text", object: null }) };
  /** "Saved" is in the draft and "Sent" on its way when Undo goes back to "First"; the item is moved after. */
  const undone = (open: string) => {
    const buffer = new EditBuffer(list("Saved"), 4, keys, shape);
    buffer.set(path, "Sent");
    buffer.take();
    buffer.undo([open], list("First"), new Set(), () => [{ kind: "set", path, value: "First", unset: false }]);
    buffer.op({ op: "move", path: "sections", key: "s1", after: "s2" });
    return buffer;
  };

  it("asks nothing about what Undo wrote in an item the person moved since, where someone else's stays", () => {
    const buffer = undone("sections");
    expect(buffer.conflicted(list("Kari's"), 5)).toEqual([]);
    expect(getAt(buffer.local(), path)).toBe("Kari's");
    expect((buffer.local()["sections"] as { key: string }[]).map((i) => i.key)).toEqual(["s2", "s1"]);
    expect(Object.keys(toPatch(buffer.take()!.changes))).toEqual(["ops"]);
  });

  it("asks nothing about an item Undo took out inside one the person moved since", () => {
    const nested: Shape = { root: { type: "article" }, field: (_, key) => ({ kind: key === "sections" ? "components" : key === "facts" ? "objects" : "text", object: key === "facts" ? "Fact" : null }) };
    const draft = (...facts: string[]) => ({
      sections: [{ key: "s1", type: "box", fields: { headline: "One", facts: facts.map((text) => ({ key: "f1", fields: { text } })) } }, { key: "s2", type: "box", fields: { headline: "Two", facts: [] } }],
    });
    const buffer = new EditBuffer(draft("Saved"), 4, keys, nested);
    buffer.set(path, "Sent");
    buffer.take();
    buffer.undo(["sections"], draft(), new Set(), () => [{ kind: "set", path, value: "One", unset: false }, { kind: "op", op: { op: "remove", path: "sections[k:s1].facts", key: "f1" } }]);
    buffer.op({ op: "move", path: "sections", key: "s1", after: "s2" });
    expect(buffer.conflicted(draft("Kari's"), 5)).toEqual([]);
  });

  it("asks about a text typed there after Undo, though the draft held the same", () => {
    const buffer = undone(path);
    buffer.set(path, "Saved");
    expect(buffer.conflicted(list("Kari's"), 5)).toEqual([{ path, mine: "Saved", theirs: "Kari's" }]);
  });
});

describe("Undo in a component on its way (#937)", () => {
  const shape: Shape = {
    root: { type: "article" },
    field: (scope, key) => {
      const table: Record<string, Record<string, FieldShape>> = {
        article: { box: { kind: "component", object: null } },
        factBox: { title: { kind: "text", object: null }, facts: { kind: "objects", object: "Fact" } },
        "object:Fact": { text: { kind: "text", object: null } },
      };
      return table["type" in scope ? scope.type : `object:${scope.object}`]?.[key];
    },
  };
  const box = (title: string, ...facts: string[]) => ({
    key: "b1",
    type: "factBox",
    fields: { title, facts: facts.map((key) => ({ key, fields: { text: key } })) },
  });
  const move = { kind: "op" as const, op: { op: "move" as const, path: "box.facts", key: "kari1", before: "f1" } };

  it("keeps the move made after Undo and asks nothing about the component", () => {
    const atOpen = box("Box", "f1", "kari1");
    const buffer = new EditBuffer({ box: atOpen }, 5, keys, shape);
    buffer.set("box", null);
    buffer.take();
    buffer.undo(["box"], { box: atOpen }, new Set(), () => [{ kind: "set", path: "box", value: atOpen, unset: false }]);
    buffer.op(move.op);
    expect(buffer.conflicted({ box: box("K1", "f1", "kari1") }, 7)).toEqual([]);
    expect(buffer.pending).toEqual([move]);
    expect(buffer.local()).toEqual({ box: box("K1", "kari1", "f1") });
  });

  it("asks nothing about a title saved before the removal, then moved", () => {
    const buffer = new EditBuffer({ box: box("Box", "f1", "kari1") }, 5, keys, shape);
    buffer.set("box.title", "A");
    buffer.take();
    const saved = box("A", "f1", "kari1");
    buffer.succeeded({ box: saved }, 6);
    buffer.set("box", null);
    buffer.take();
    buffer.undo(["box"], { box: saved }, new Set(), () => [{ kind: "set", path: "box", value: saved, unset: false }]);
    buffer.op(move.op);
    expect(buffer.conflicted({ box: box("K1", "f1", "kari1") }, 7)).toEqual([]);
    expect(buffer.pending).toEqual([move]);
    expect(buffer.local()).toEqual({ box: box("K1", "kari1", "f1") });
  });

  it("asks about a title typed after Undo at that field, not the whole component", () => {
    const atOpen = box("Box", "f1", "kari1");
    const buffer = new EditBuffer({ box: atOpen }, 5, keys, shape);
    buffer.set("box", null);
    buffer.take();
    buffer.undo(["box"], { box: atOpen }, new Set(), () => [{ kind: "set", path: "box", value: atOpen, unset: false }]);
    buffer.set("box.title", "A");
    expect(buffer.conflicted({ box: box("K1", "f1", "kari1") }, 7)).toEqual([{ path: "box.title", mine: "A", theirs: "K1" }]);
    expect(buffer.conflicts.has("box")).toBe(false);
    expect(buffer.pending).toEqual([]);
  });
});

describe("Undo in a field open over changes from before (#1089)", () => {
  const shape: Shape = {
    root: { type: "article" },
    field: (_, key) => ({ kind: key === "sections" ? "components" : "text", object: null }),
  };
  const sections = [
    { key: "s1", type: "hero", fields: { headline: "H1" } },
    { key: "s2", type: "hero", fields: { headline: "Q1" } },
    { key: "s3", type: "hero", fields: { headline: "H3" } },
  ];

  it("doesn't offer to take back a move made before the field opened", () => {
    const buffer = new EditBuffer({ heading: "Hello", sections }, 1, keys, shape);
    buffer.op({ op: "move", path: "sections", key: "s2", before: "s1" });
    const move = buffer.pending[0]!;
    const was = buffer.local();
    const before = new Set([pathOf(move)]);
    expect(buffer.takesBack([pathOf(move)], was, before)).toBe(false);
    expect(buffer.takesBack(["sections"], was, before)).toBe(false);
  });

  it("offers to take back a change on its way, and not again after Undo took it back (#1120)", () => {
    const buffer = new EditBuffer({ heading: "A" }, 5, keys, shape);
    buffer.set("heading", "A");
    buffer.take();
    const was = { heading: "A" };
    expect(buffer.takesBack(["heading"], was, new Set())).toBe(true);
    buffer.undo(["heading"], was, new Set(), () => []);
    expect(buffer.takesBack(["heading"], was, new Set())).toBe(false);
    buffer.set("heading", "B");
    expect(buffer.takesBack(["heading"], was, new Set())).toBe(true);
  });

  it("asks nothing about a taken-back write when the draft holds a colleague's newer value (#1120)", () => {
    const buffer = new EditBuffer({ heading: "A" }, 5, keys, shape);
    buffer.set("heading", "A");
    buffer.take();
    buffer.undo(["heading"], { heading: "A" }, new Set(), () => []);
    expect(buffer.conflicted({ heading: "K1" }, 7)).toEqual([]);
    expect(buffer.local()["heading"]).toBe("K1");
    expect(buffer.unsaved).toBe(false);
  });

  it("leaves the undo record of an in-flight batch alone when Undo has nothing at its path", () => {
    const start = { heading: "Hello", sections };
    const buffer = new EditBuffer(start, 4, keys, shape);
    buffer.op({ op: "remove", path: "sections", key: "s2" });
    buffer.take();
    buffer.undo(["sections"], start, new Set(), () => [{ kind: "op", op: { op: "insert", path: "sections", value: sections[1]!, after: "s1" } }]);
    buffer.set("sections[k:s2].headline", "A");
    buffer.undo(["heading"], { heading: "Hello" }, new Set(["sections[k:s2]"]), () => []);
    const theirs = { heading: "Hello", sections: sections.map((s) => (s.key === "s2" ? { ...s, fields: { headline: "K1" } } : s)) };
    expect(buffer.conflicted(theirs, 6)).toEqual([{ path: "sections[k:s2].headline", mine: "A", theirs: "K1" }]);
  });
});

describe("a single component", () => {
  const shape: Shape = {
    root: { type: "article" },
    field: (scope, key) => {
      const table: Record<string, Record<string, FieldShape>> = {
        article: { box: { kind: "component", object: null } },
        factBox: { title: { kind: "text", object: null }, facts: { kind: "objects", object: "Fact" } },
        "object:Fact": { text: { kind: "text", object: null } },
      };
      return table["type" in scope ? scope.type : `object:${scope.object}`]?.[key];
    },
  };
  const boxed = () => ({ box: { key: "b1", type: "factBox", fields: { title: "Box", facts: [{ key: "f1", fields: { text: "One" } }] } } });

  it("keeps its fields under `fields`, addressed by path", () => {
    expect(getAt(boxed(), "box.title", shape)).toBe("Box");
    expect(getAt(boxed(), "box.facts[k:f1].text", shape)).toBe("One");
    const changed = setAt(boxed(), "box.facts[k:f1].text", "Uno", shape);
    expect(changed).toEqual({ box: { key: "b1", type: "factBox", fields: { title: "Box", facts: [{ key: "f1", fields: { text: "Uno" } }] } } });
  });

  it("sends nested values and list operations by path, not the component whole", () => {
    const buffer = new EditBuffer(boxed(), 1, keys, shape);
    buffer.set("box.title", "New");
    buffer.op({ op: "insert", path: "box.facts", value: { key: "f2", fields: { text: "Two" } }, after: "f1" });
    expect(toPatch(buffer.take()!.changes)).toEqual({
      set: { "box.title": "New" },
      ops: [{ op: "insert", path: "box.facts", value: { key: "f2", fields: { text: "Two" } }, after: "f1" }],
    });
  });
});

// Two cases the property test finds only after thousands of runs, pinned here as examples.
describe("the edit buffer's bases", () => {
  it("bases a value set whole over the form's own changes inside it on the draft, when those changes won't land", () => {
    const buffer = new EditBuffer(fields(), 1, keys);
    buffer.set("heading", "BAD");
    buffer.set("seo.title", "In flight");
    buffer.take();
    // Set whole while the batch is out: based on the draft with the batch (its title in it).
    buffer.set("seo", { title: "Whole", description: null });
    expect(buffer.pending[0]).toMatchObject({ path: "seo", base: { title: "In flight", description: null } });
    // The heading is refused; the title goes back to be sent, and the whole value drops it (it is inside): the whole
    // value is then based on what the draft holds, not on a title that never landed.
    buffer.refuse(new Set([0]), () => ({ code: "validation", reason: "fieldInvalid", message: "No" }));
    expect(buffer.pending).toEqual([{ kind: "set", path: "seo", value: { title: "Whole", description: null }, base: { title: "Old title", description: null } }]);
  });

  it("bases a removal over the form's own changes inside the item on the draft's item", () => {
    const buffer = new EditBuffer(fields(), 1, keys);
    buffer.set("heading", "BAD");
    buffer.set("sections[k:a1].headline", "In flight");
    buffer.take();
    buffer.op({ op: "remove", path: "sections", key: "a1" });
    buffer.refuse(new Set([0]), () => ({ code: "validation", reason: "fieldInvalid", message: "No" }));
    expect(buffer.pending).toEqual([{ kind: "op", op: { op: "remove", path: "sections", key: "a1" }, base: { key: "a1", type: "hero", fields: { headline: "First" } } }]);
  });

  it("ignores a newer read while a batch is out (its answer is newer still), so nothing typed meanwhile meets the batch's own value as a conflict", () => {
    const buffer = new EditBuffer(fields(), 1, keys);
    buffer.set("heading", "A");
    buffer.take();
    buffer.set("heading", "B");
    // Kari saved the summary meanwhile; the read doesn't have the batch's heading yet.
    expect(buffer.refresh({ ...fields(), summary: "Kari's" }, 2)).toEqual([]);
    expect(buffer.revision).toBe(1);
    expect(buffer.server).toEqual(fields());
    expect(buffer.conflicts.size).toBe(0);
    expect(buffer.succeeded({ ...fields(), summary: "Kari's", heading: "A" }, 3)).toEqual([]);
    expect(buffer.pending).toEqual([{ kind: "set", path: "heading", value: "B", base: "A" }]);
  });
});

describe("a sent value typed over since", () => {
  const met = (typed: () => EditBuffer, theirs: string) => typed().conflicted({ ...fields(), heading: theirs }, 2);
  const over = (value: string) => () => {
    const buffer = new EditBuffer(fields(), 1, keys);
    buffer.set("heading", "C");
    buffer.take();
    buffer.set("heading", value);
    return buffer;
  };
  it("is no question when the latest one is what the draft holds (#296)", () => {
    expect(met(over("A"), "A")).toEqual([]);
  });
  it("is one, with the latest one as yours, when the draft holds another", () => {
    expect(met(over("A"), "B")).toEqual([{ path: "heading", mine: "A", theirs: "B" }]);
    // Typed back to what it held before is typed too.
    expect(met(over("Hello"), "B")).toEqual([{ path: "heading", mine: "Hello", theirs: "B" }]);
  });
  it("is one when nothing was typed over it", () => {
    const buffer = new EditBuffer(fields(), 1, keys);
    buffer.set("heading", "C");
    buffer.take();
    buffer.set("summary", "A");
    expect(buffer.conflicted({ ...fields(), heading: "A" }, 2)).toEqual([{ path: "heading", mine: "C", theirs: "A" }]);
  });
});

describe("refused items beside each other", () => {
  it("stay so when the item before them is moved, sent and answered", () => {
    const item = (key: string) => ({ key, type: "hero", fields: { headline: key } });
    const order = (f: { [key: string]: unknown }) => (f["sections"] as { key: string }[]).map((i) => i.key);
    const buffer = new EditBuffer({ sections: ["s1", "s2", "s3"].map(item) }, 1, keys);
    buffer.op({ op: "insert", path: "sections", value: item("h1"), after: "s1" });
    buffer.op({ op: "insert", path: "sections", value: item("h2"), after: "h1" });
    buffer.take();
    buffer.refuse(new Set([0, 1]), () => ({ code: "validation", reason: "fieldInvalid", message: "No" }));
    buffer.op({ op: "move", path: "sections", key: "s1", after: "s3" });
    const shown = order(buffer.local());
    buffer.take();
    expect(order(buffer.local())).toEqual(shown);
    buffer.succeeded({ sections: ["s2", "s3", "s1"].map(item) }, 2);
    expect(order(buffer.local())).toEqual(shown);
  });
});

describe("a list's order around what the core refused (#297)", () => {
  const list = { path: "sections" };
  const item = (key: string) => ({ key, type: "hero", fields: { headline: key } });
  const three = { heading: "Hello", sections: ["s1", "s2", "s3"].map(item) };
  const order = (f: { [key: string]: unknown }) => (f["sections"] as { key: string }[]).map((i) => i.key).join();
  const refusal = () => ({ code: "validation", reason: null, message: "No" });
  const make = () => new EditBuffer(three, 1, keys);
  /** h put in after s1 and refused. */
  const withItem = () => {
    const buffer = make();
    buffer.op({ op: "insert", ...list, value: item("h"), after: "s1" });
    buffer.take();
    buffer.refuse(new Set([0]), refusal);
    return buffer;
  };
  /** s3 moved to the front, and refused. */
  const withMove = () => {
    const buffer = make();
    buffer.op({ op: "move", ...list, key: "s3", before: "s1" });
    buffer.take();
    buffer.refuse(new Set([0]), refusal);
    return buffer;
  };

  it("is kept when the save after a refused item is refused, or meets a conflict", () => {
    for (const named of [new Set([1]), new Set<number>()]) {
      const buffer = withItem();
      buffer.op({ op: "move", ...list, key: "s3", after: "s1" });
      buffer.set("heading", "A");
      expect(order(buffer.local())).toBe("s1,s3,h,s2");
      buffer.take();
      expect(order(buffer.local())).toBe("s1,s3,h,s2");
      buffer.refuse(named, refusal);
      expect(order(buffer.local())).toBe("s1,s3,h,s2");
    }
    const buffer = withItem();
    buffer.op({ op: "move", ...list, key: "s3", after: "s1" });
    buffer.set("heading", "A");
    buffer.take();
    expect(buffer.conflicted({ ...three, heading: "Kari's" }, 2)).toHaveLength(1);
    expect(order(buffer.local())).toBe("s1,s3,h,s2");
    // Sent again and written, too; and tried again, the item goes where it is shown.
    buffer.take();
    buffer.succeeded({ heading: "Kari's", sections: ["s1", "s3", "s2"].map(item) }, 3);
    expect(order(buffer.local())).toBe("s1,s3,h,s2");
    buffer.releaseHeld();
    expect(toPatch(buffer.take()!.changes).ops).toEqual([{ op: "insert", ...list, value: item("h"), after: "s3" }]);
  });

  it("is kept beside a refused move: an item put in beside the moved one goes beside the nearest the draft has there", () => {
    const buffer = withMove();
    buffer.op({ op: "insert", ...list, value: item("n"), after: "s3" });
    expect(order(buffer.local())).toBe("s3,n,s1,s2");
    expect(toPatch(buffer.take()!.changes).ops).toEqual([{ op: "insert", ...list, value: item("n"), before: "s1" }]);
    expect(order(buffer.local())).toBe("s3,n,s1,s2");
    buffer.succeeded({ heading: "Hello", sections: ["n", "s1", "s2", "s3"].map(item) }, 2);
    expect(order(buffer.local())).toBe("s3,n,s1,s2");
    buffer.discardHeld();
    expect(order(buffer.local())).toBe("n,s1,s2,s3");
  });

  it("is kept when everything sent is refused, with a move refused before placed beside an item put in since", () => {
    const buffer = make();
    buffer.op({ op: "move", ...list, key: "s1", after: "s3" });
    buffer.take();
    buffer.refuse(new Set(), refusal);
    buffer.op({ op: "insert", ...list, value: item("n"), after: "s3" });
    buffer.op({ op: "remove", ...list, key: "s3" });
    buffer.take();
    buffer.refuse(new Set(), refusal);
    expect(order(buffer.local())).toBe("s2,n,s1");
    // Nothing of it goes when the draft is read again.
    buffer.refresh({ ...three, heading: "Kari's" }, 2);
    expect(order(buffer.local())).toBe("s2,n,s1");
    expect(buffer.held).toHaveLength(3);
  });

  it("is kept when an item whose move is refused was moved again since, and another placed beside it in between", () => {
    const buffer = make();
    buffer.op({ op: "move", ...list, key: "s1", after: "s3" });
    buffer.op({ op: "insert", ...list, value: item("n"), after: "s1" });
    buffer.take();
    buffer.op({ op: "move", ...list, key: "s1", before: "s3" });
    expect(order(buffer.local())).toBe("s2,s1,s3,n");
    buffer.refuse(new Set([0]), refusal);
    expect([order(buffer.local()), buffer.held]).toEqual(["s2,s1,s3,n", []]);
    // Moved where it already was but for the refused move, which didn't take it there: this one does.
    const again = make();
    again.op({ op: "move", ...list, key: "s2", before: "s1" });
    again.op({ op: "move", ...list, key: "s3", after: "s2" });
    again.take();
    again.op({ op: "move", ...list, key: "s2", before: "s3" });
    again.refuse(new Set(), refusal);
    expect(order(again.local())).toBe("s2,s3,s1");
  });

  it("is kept for the others when one of several refused items goes", () => {
    const buffer = make();
    buffer.op({ op: "insert", ...list, value: item("h1"), after: "s1" });
    buffer.op({ op: "insert", ...list, value: item("h2"), after: "h1" });
    buffer.take();
    buffer.refuse(new Set(), refusal);
    buffer.discardHeld("sections[k:h1]");
    expect(order(buffer.local())).toBe("s1,h2,s2,s3");
  });
});

describe("what Undo goes back to", () => {
  it("takes someone else's change in an item the person added without a refused text beside it", () => {
    const shape: Shape = { root: { type: "article" }, field: (_, key) => ({ kind: key === "sections" ? "components" : "text", object: null }) };
    const item = (headline: string, note: string) => [{ key: "n1", type: "hero", fields: { headline, note } }];
    expect(merge(shape, "sections", item("BAD", "T"), [], item("BAD", "Kari's"), "theirs", false, item("A", "Kari's"))).toEqual(item("A", "Kari's"));
  });
});

describe("references compared by identity", () => {
  const stub = (title: string) => ({ id: "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", type: "author", sys: { title, url: null } });
  const shared = (headline: string) => ({ key: "s3", type: "hero", sys: { ref: "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e02" }, fields: { headline } });
  it("treats a stub whose entry was published again, and a shared component whose entry changed, as the same value", () => {
    expect(identityOf(stub("Ann"))).toEqual(identityOf(stub("Ann Berg")));
    expect(identityOf(shared("Old"))).toEqual(identityOf(shared("New")));
    expect(identityOf({ key: "e1", type: "hero", fields: { headline: "X" } })).toEqual(identityOf({ key: "e1", type: "hero", sys: { ref: null }, fields: { headline: "X" } }));
    expect(identityOf({ key: "e1", type: "hero", sys: { ref: null }, fields: { headline: "X" } })).not.toEqual(identityOf({ key: "e1", type: "hero", sys: { ref: null }, fields: { headline: "Y" } }));
    expect(identityOf({ kind: "internal", ref: stub("A"), anchor: null, query: null, url: "/a" })).toEqual(identityOf({ kind: "internal", ref: { id: stub("A").id }, anchor: null, query: null, url: "/b" }));
    expect(identityOf({ type: "link", attrs: { kind: "internal", ref: stub("A"), anchor: "x", url: "/a#x" } })).toEqual(
      identityOf({ type: "link", attrs: { kind: "internal", ref: { id: stub("A").id }, anchor: "x", url: "/b#x" } }),
    );
    // A plain object whose keys happen to be a link's isn't one: its url is content.
    expect(identityOf({ kind: "internal", url: "a" })).not.toEqual(identityOf({ kind: "internal", url: "b" }));
    expect(identityOf({ kind: "external", url: "a" })).not.toEqual(identityOf({ kind: "external", url: "b" }));
  });

  it("compares { id, type } with a read stub only at reference and asset fields", () => {
    const shape: Shape = {
      root: { type: "article" },
      field: (_, key) => ({ kind: key === "author" ? "ref" : key === "tags" ? "refs" : key === "data" ? "object" : "text", object: key === "data" ? "meta" : null }),
    };
    const picked = { id: "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e09", type: "author" };
    const read = { ...picked, sys: { title: "Ann", url: null } };
    // A reference field: a picked { id, type } still applies on the read stub.
    const ref = new EditBuffer({ author: { id: "A1", type: "author" }, tags: [] as JsonValue[] }, 1, keys, shape);
    ref.set("author", picked);
    ref.take();
    expect(ref.conflicted({ author: read, tags: [] }, 2)).toEqual([]);
    // A list of references too.
    const tags = new EditBuffer({ author: { id: "A1", type: "author" }, tags: [] as JsonValue[] }, 1, keys, shape);
    tags.set("tags", [picked]);
    tags.take();
    expect(tags.conflicted({ author: { id: "A1", type: "author" }, tags: [read] }, 2)).toEqual([]);
    // A plain object field whose value has id and type is content: it applies while unchanged, and conflicts when the other writer changed it.
    const data = new EditBuffer({ author: { id: "A1", type: "author" }, tags: [] as JsonValue[], data: { id: "a", type: "x" } }, 1, keys, shape);
    data.set("data", { id: "a", type: "mine" });
    data.take();
    expect(data.conflicted({ author: { id: "A1", type: "author" }, tags: [], data: { id: "a", type: "x" } }, 2)).toEqual([]);
    const clash = new EditBuffer({ author: { id: "A1", type: "author" }, tags: [] as JsonValue[], data: { id: "a", type: "x" } }, 1, keys, shape);
    clash.set("data", { id: "a", type: "mine" });
    clash.take();
    expect(clash.conflicted({ author: { id: "A1", type: "author" }, tags: [], data: { id: "a", type: "karis" } }, 2).map((c) => c.path)).toEqual(["data"]);
  });

  it("keeps a reference chosen while the referenced entry was published, and a removal of a shared component whose entry changed", () => {
    const start = { heading: "H", author: stub("Ann"), sections: [shared("Old")] };
    const buffer = new EditBuffer(start, 1, keys);
    buffer.set("author", { id: "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e09", type: "author" });
    buffer.op({ op: "remove", path: "sections", key: "s3" });
    buffer.set("heading", "Mine");
    buffer.take();
    // Someone else saved; the read has the author's new title and the shared component's new fields.
    expect(buffer.conflicted({ heading: "H", summary: "Kari's", author: stub("Ann Berg"), sections: [shared("New")] }, 2)).toEqual([]);
    expect(toPatch(buffer.take()!.changes)).toEqual({ set: { author: { id: "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e09", type: "author" }, heading: "Mine" }, ops: [{ op: "remove", path: "sections", key: "s3" }] });
  });
});

describe("what isn't saved, made on another draft", () => {
  const list = (...keys: string[]) => keys.map((key) => ({ key, type: "hero", fields: { headline: key } }));
  const over = (buffer: EditBuffer, fields: { [key: string]: JsonValue }) => {
    const conflicts = buffer.takeUp(JSON.parse(JSON.stringify(buffer.unsavedChanges())) as Change[], fields, 1);
    return { conflicts, shown: buffer.local() };
  };

  it("goes on with what was sent, typed since, and refused, whatever the revision", () => {
    const buffer = new EditBuffer({ heading: "A", summary: "S", sections: list("a", "b") }, 40, () => "n");
    buffer.set("summary", "Refused");
    buffer.take();
    buffer.refuse(new Set(), () => ({ code: "conflict", reason: "changesetNotOpen", message: "Closed." }));
    buffer.set("heading", "Sent");
    buffer.op({ op: "insert", path: "sections", value: list("new")[0]!, after: "a" });
    buffer.take();
    buffer.set("heading", "Typed since");
    buffer.set("sections[k:new].headline", "In the new one");
    const shown = buffer.local();
    const { conflicts, shown: there } = over(buffer, { heading: "A", summary: "S", sections: list("a", "b") });
    expect(conflicts).toEqual([]);
    expect(there).toEqual(shown);
    expect(buffer.revision).toBe(1);
    expect(buffer.held).toEqual([]);
    expect(buffer.inflight).toBeNull();
  });

  it("makes an item once when it was saved after all", () => {
    const buffer = new EditBuffer({ sections: list("a") }, 4, () => "n");
    buffer.op({ op: "insert", path: "sections", value: list("new")[0]!, after: "a" });
    buffer.take();
    const { shown } = over(buffer, { sections: list("a", "new") });
    expect(shown).toEqual({ sections: list("a", "new") });
    expect(buffer.unsaved).toBe(false);
  });

  it("asks again about a choice that wasn't made, unless the draft holds the person's text", () => {
    const waiting = () => {
      const buffer = new EditBuffer({ heading: "Start" }, 4, () => "n");
      buffer.set("heading", "Mine");
      buffer.refresh({ heading: "Theirs" }, 5);
      expect(buffer.conflicts.size).toBe(1);
      return buffer;
    };
    expect(over(waiting(), { heading: "Theirs" }).conflicts).toMatchObject([{ path: "heading", mine: "Mine", theirs: "Theirs" }]);
    expect(over(waiting(), { heading: "Mine" }).conflicts).toEqual([]);
  });
});

describe("text kept over a reload", () => {
  const insert = { op: "insert" as const, path: "sections", value: { key: "n", type: "quote", fields: { text: "A" } } };
  /** A component put in and on its way, and typed on in; then the page is loaded again over the draft as it is. */
  const reloaded = (text: string | null) => {
    const before = new EditBuffer(fields(), 1, keys);
    before.op(insert);
    before.take();
    before.set("sections[k:n].text", "A, and more");
    const kept = JSON.parse(JSON.stringify(before.unsavedChanges())) as Change[];
    const now = text === null ? fields() : { ...fields(), sections: [...fields().sections, { key: "n", type: "quote", fields: { text } }] };
    const after = new EditBuffer(now, 2, keys);
    return { after, conflicts: after.takeUp(kept, now, 2) };
  };

  it("has the words typed in a new component, when it was saved and its answer never came", () => {
    const { after, conflicts } = reloaded("A");
    expect(conflicts).toEqual([]);
    expect(getAt(after.local(), "sections[k:n].text")).toBe("A, and more");
    expect(toPatch(after.take()!.changes)).toEqual({ set: { "sections[k:n].text": "A, and more" } });
  });

  it("asks where someone else wrote in it since", () => {
    const { after, conflicts } = reloaded("Theirs");
    expect(conflicts).toMatchObject([{ path: "sections[k:n].text", mine: "A, and more", theirs: "Theirs" }]);
    expect(after.pending).toEqual([]);
  });

  it("puts it in with all its words, when it wasn't saved", () => {
    const { after, conflicts } = reloaded(null);
    expect(conflicts).toEqual([]);
    expect(toPatch(after.take()!.changes)).toEqual({ ops: [{ ...insert, value: { ...insert.value, fields: { text: "A, and more" } } }] });
  });

  it("goes on from a value that was saved and its answer never came", () => {
    const before = new EditBuffer(fields(), 1, keys);
    before.set("heading", "Hi");
    before.take();
    before.set("heading", "Hi there");
    const now = { ...fields(), heading: "Hi" };
    const after = new EditBuffer(now, 2, keys);
    expect(after.takeUp(before.unsavedChanges(), now, 2)).toEqual([]);
    expect(toPatch(after.take()!.changes)).toEqual({ set: { heading: "Hi there" } });
  });
});
