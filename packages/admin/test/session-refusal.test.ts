// A refusal's index-based pointers placed on the change they name: the core counts items in the draft with the batch
// applied (ops first, then values, outer paths first), so an item inserted before another shifts its position.
import { AroniaError, type JsonValue } from "@aronia-cms/client";
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { describe, expect, it } from "vitest";
import { EditorSession, type Entry } from "../src/editor/session.js";
import { pointerToPath } from "../src/model/problems.js";
import { readForm } from "../src/model/form.js";
import { pathOf, type Shape } from "../src/model/patch.js";

const manifest: JsonValue = {
  types: [
    { key: "article", fields: [{ key: "heading", kind: "text" }, { key: "sections", kind: "components", components: ["hero"] }] },
    { key: "hero", kind: "component", fields: [{ key: "headline", kind: "text" }] },
  ],
};
const model = readForm(manifest, "en");
const article = model.types.get("article")!;

const entry = (revision: number): Entry =>
  ({
    id: "e1",
    type: "article",
    locale: null,
    sys: { site: "main", revision, status: "changed", title: null, updatedAt: "2026-12-01T10:00:00Z", leases: [] },
    fields: { heading: "H", sections: [{ key: "s1", type: "hero", sys: { ref: null }, fields: { headline: "First" } }] },
  }) as unknown as Entry;

describe("a refusal named by an index-based pointer", () => {
  it("holds the inserted item it names, not the item that was at that position before the batch", async () => {
    const api = {
      call: (operation: string, input: { ops?: unknown[] }) => {
        if (operation === "entries.get") return Promise.resolve(entry(3));
        if (operation === "entries.events") return Promise.resolve({ items: [], next: null });
        if (!input.ops) {
          const saved = entry(4);
          saved.fields = { heading: "H", sections: [{ key: "s1", type: "hero", sys: { ref: null }, fields: { headline: "Fine" } }] };
          return Promise.resolve({ entry: saved, warnings: [] });
        }
        // The insert went before s1: the core's pointer counts it at position 0.
        return Promise.reject(
          new AroniaError({ title: "Invalid", status: 400, code: "validation", reason: "fieldInvalid", detail: "Invalid", hint: null, fix: null, errors: [{ pointer: "/fields/sections/0/fields/headline", code: "fieldInvalid", message: "'headline' is too long" }] }),
        );
      },
    } as unknown as AuthoringClient;
    const session = new EditorSession(api, { entry: "e1", locale: null, changeset: null }, entry(3), {
      delay: 1e9,
      locate: (pointer, values) => pointerToPath(model, article.fields, values, pointer),
    });
    session.op({ op: "insert", path: "sections", value: { key: "n1", type: "hero", fields: { headline: "Far too long" } }, before: "s1" });
    session.set("sections[k:s1].headline", "Fine");
    await session.flush();
    const held = session.heldAt();
    expect(held.map((h) => pathOf(h.change))).toEqual(["sections[k:n1]"]);
    expect(held[0]!.refusal.message).toBe("'headline' is too long");
    expect(session.valueAt("sections[k:s1].headline")).toBe("Fine");
    expect(session.dirty).toBe(false);
    session.dispose();
  });
});

describe("a save's warnings", () => {
  it("are about the items of the draft it answered, whatever was put before them while it was saving", async () => {
    const warning = { code: "fieldInvalid", path: "/fields/sections/0/fields/headline", message: "'headline' is too long" };
    let answer: (value: unknown) => void = () => {};
    const api = {
      call: () => new Promise((resolve) => (answer = resolve)),
    } as unknown as AuthoringClient;
    const session = new EditorSession(api, { entry: "e1", locale: null, changeset: null }, entry(3), {
      delay: 1e9,
      locate: (pointer, values) => pointerToPath(model, article.fields, values, pointer),
    });
    session.set("heading", "Again");
    void session.flush();
    session.op({ op: "insert", path: "sections", value: { key: "n1", type: "hero", fields: { headline: "New" } }, before: "s1" });
    answer({ entry: entry(4), warnings: [warning, { code: "leasedBy", path: null, message: "Kari is editing" }] });
    await expect.poll(() => session.warnings.length).toBe(2);
    expect((session.values["sections"] as { key: string }[]).map((i) => i.key)).toEqual(["n1", "s1"]);
    expect(session.placedWarnings).toEqual([{ path: "sections[k:s1].headline", warning }]);
    session.dispose();
  });
});

describe("a refused value in an item that was moved", () => {
  const sections = (keys: string[]) => keys.map((key) => ({ key, type: "hero", sys: { ref: null }, fields: { headline: key } }));
  const draft = (revision: number, keys: string[]): Entry => ({ ...entry(revision), fields: { heading: "H", sections: sections(keys) } }) as unknown as Entry;

  it("is held alone: the moves go on, and the list keeps the order it shows", async () => {
    const sent: { ops?: unknown[]; set?: unknown }[] = [];
    const api = {
      call: (operation: string, input: { ops?: unknown[]; set?: unknown }) => {
        if (operation === "entries.get") return Promise.resolve(draft(3, ["s3", "s1", "s2"]));
        if (operation === "entries.events") return Promise.resolve({ items: [], next: null });
        sent.push(input);
        if (!input.set) return Promise.resolve({ entry: draft(4, ["s1", "s2", "s3"]), warnings: [] });
        return Promise.reject(
          new AroniaError({ title: "Invalid", status: 400, code: "validation", reason: "fieldInvalid", detail: "Invalid", hint: null, fix: null, errors: [{ pointer: "/fields/sections/0/fields/headline", code: "fieldInvalid", message: "'headline' is too long" }] }),
        );
      },
    } as unknown as AuthoringClient;
    const session = new EditorSession(api, { entry: "e1", locale: null, changeset: null }, draft(3, ["s3", "s1", "s2"]), {
      delay: 1e9,
      locate: (pointer, values) => pointerToPath(model, article.fields, values, pointer),
    });
    const order = () => (session.values["sections"] as { key: string }[]).map((i) => i.key);
    const moves = [
      { op: "move", path: "sections", key: "s1", before: "s3" },
      { op: "move", path: "sections", key: "s2", after: "s1" },
    ] as const;
    for (const move of moves) session.op(move);
    session.set("sections[k:s1].headline", "Far too long");
    const shown: string[][] = [];
    session.subscribe(() => shown.push(order()));
    await session.flush();
    expect(new Set(shown.map((keys) => keys.join()))).toEqual(new Set(["s1,s2,s3"]));
    expect(session.heldAt().map((h) => pathOf(h.change))).toEqual(["sections[k:s1].headline"]);
    expect(sent.map((s) => s.ops)).toEqual([moves, moves]);
    expect(session.valueAt("sections[k:s1].headline")).toBe("Far too long");
    session.dispose();
  });
});

describe("changes that come to nothing", () => {
  it("are saved as they are: an item put in and taken out again before it was sent", async () => {
    const session = new EditorSession({ call: () => Promise.reject(new Error("nothing to send")) } as unknown as AuthoringClient, { entry: "e1", locale: null, changeset: null }, entry(3), { delay: 1e9 });
    session.op({ op: "insert", path: "sections", value: { key: "n1", type: "hero", fields: {} }, after: "s1" });
    session.op({ op: "move", path: "sections", key: "s1", after: "n1" });
    session.op({ op: "remove", path: "sections", key: "n1" });
    await session.flush();
    expect([session.state, session.unsaved]).toEqual(["saved", false]);
    session.dispose();
  });
});

describe("Undo in a field open over the page, once theirs is shown in a conflict", () => {
  const withBox = (revision: number, fields: { [key: string]: JsonValue }): Entry =>
    ({ ...entry(revision), fields: { heading: "H", box: { key: "b1", type: "hero", sys: { ref: null }, fields } } }) as unknown as Entry;
  const kinds: { [type: string]: { [field: string]: string } } = { article: { heading: "text", box: "component" }, hero: { headline: "text", note: "text" } };
  const shape: Shape = {
    root: { type: "article" },
    field: (scope, key) => {
      const kind = "type" in scope ? kinds[scope.type]?.[key] : undefined;
      return kind ? { kind, object: null } : undefined;
    },
  };
  const open = (answers: (() => Promise<unknown>)[]) =>
    new EditorSession({ call: (operation: string) => (operation === "entries.events" ? Promise.resolve({ items: [], next: null }) : answers.shift()!()) } as unknown as AuthoringClient,
      { entry: "e1", locale: null, changeset: null }, withBox(3, { headline: "Box", note: "N" }), { delay: 1e9, shape });

  it("takes back a text the core saved in another form than it was typed in", async () => {
    const session = open([() => Promise.resolve({ entry: withBox(4, { headline: "A", note: "N" }), warnings: [] })]);
    session.trackUndo(["box"]);
    session.set("box.headline", " A ");
    await session.flush();
    session.set("box", null);
    session.refreshed(withBox(5, { headline: "A", note: "Kari's" }));
    expect(session.conflictList().map((c) => c.path)).toEqual(["box"]);
    session.undo();
    expect([session.valueAt("box.headline"), session.valueAt("box.note")]).toEqual(["Box", "Kari's"]);
    session.dispose();
  });

  it("goes back to a text typed before the field was opened as the core saved it", async () => {
    const session = open([() => Promise.resolve({ entry: withBox(4, { headline: "A", note: "N" }), warnings: [] })]);
    session.set("box.headline", " A ");
    session.trackUndo(["box"]);
    await session.flush();
    session.set("box", null);
    session.refreshed(withBox(5, { headline: "A", note: "Kari's" }));
    session.undo();
    expect([session.valueAt("box.headline"), session.valueAt("box.note")]).toEqual(["A", "Kari's"]);
    session.dispose();
  });

  it("documents the guard: does nothing when there is nothing of the person's in the field to take back", () => {
    const session = open([]);
    session.trackUndo(["box"]);
    session.set("heading", "A");
    expect(session.canUndo).toBe(false);
    expect(session.undo()).toEqual([]);
    expect(session.valueAt("heading")).toBe("A");
    session.dispose();
  });

  it("does not offer Undo for a move made before the field opened", () => {
    const draft = {
      ...entry(3),
      fields: {
        heading: "H",
        sections: [
          { key: "s1", type: "hero", sys: { ref: null }, fields: { headline: "One" } },
          { key: "s2", type: "hero", sys: { ref: null }, fields: { headline: "Two" } },
        ],
      },
    } as unknown as Entry;
    const shape: Shape = {
      root: { type: "article" },
      field: (_, key) => (key === "sections" ? { kind: "components", object: null } : key === "headline" ? { kind: "text", object: null } : undefined),
    };
    const session = new EditorSession({ call: () => Promise.reject(new Error("nothing to send")) } as unknown as AuthoringClient,
      { entry: "e1", locale: null, changeset: null }, draft, { delay: 1e9, shape });
    session.op({ op: "move", path: "sections", key: "s2", before: "s1" });
    const pending = session.buffer.pending;
    session.trackUndo(["sections"]);
    expect(session.canUndo).toBe(false);
    expect(session.undo()).toEqual([]);
    expect(session.buffer.pending).toEqual(pending);
    session.dispose();
  });

  it("offers Undo for an unsent change typed back to the value the field opened with, and drops it", () => {
    const session = open([]);
    session.trackUndo(["box"]);
    session.set("box.headline", "Box");
    expect(session.canUndo).toBe(true);
    expect(session.undo()).toEqual([]);
    expect(session.buffer.pending).toEqual([]);
    expect(session.canUndo).toBe(false);
    session.dispose();
  });

  it("takes back a write on its way when the person typed the colleague's value, and leaves no conflict (#1120)", async () => {
    const draft = (revision: number, heading: string): Entry =>
      ({ ...entry(revision), fields: { heading, box: { key: "b1", type: "hero", sys: { ref: null }, fields: { headline: "Box", note: "N" } } } }) as unknown as Entry;
    let update: { reject: (error: unknown) => void } | null = null;
    let read: ((entry: Entry) => void) | null = null;
    const updates: unknown[] = [];
    const api = {
      call: (operation: string, input?: unknown) => {
        if (operation === "entries.events") return Promise.resolve({ items: [], next: null });
        if (operation === "entries.get") return new Promise<Entry>((resolve) => (read = resolve));
        if (operation === "entries.update") {
          updates.push(input);
          return new Promise((_, reject) => (update = { reject }));
        }
        return Promise.reject(new Error(`unexpected ${operation}`));
      },
    };
    const session = new EditorSession(api as unknown as AuthoringClient, { entry: "e1", locale: null, changeset: null }, draft(3, "Hello"), { delay: 1e9, shape });
    session.trackUndo(["heading"]);
    // A colleague saved "A" here, and the person typed "A" too.
    session.refreshed(draft(5, "A"));
    session.set("heading", "A");
    expect(session.canUndo).toBe(true);
    const flushed = session.flush();
    expect(updates).toHaveLength(1);
    expect(session.undo()).toEqual([]);
    expect(session.canUndo).toBe(false);
    // The write conflicts with the colleague's next save, "K1".
    update!.reject(new AroniaError({ title: "Conflict", status: 409, code: "conflict", reason: "fieldConflict", detail: "conflict/fieldConflict", hint: null, fix: null, errors: [] }));
    await expect.poll(() => read !== null).toBe(true);
    read!(draft(7, "K1"));
    await flushed;
    expect(session.conflictList()).toEqual([]);
    expect(session.valueAt("heading")).toBe("K1");
    expect(session.unsaved).toBe(false);
    expect(updates).toHaveLength(1);
    session.dispose();
  });

  it("doesn't write a value typed before the field was opened and refused after", async () => {
    const refused = () => Promise.reject(new AroniaError({ title: "Invalid", status: 400, code: "validation", reason: "fieldInvalid", detail: "Invalid", hint: null, fix: null, errors: [] }));
    const session = open([refused, () => Promise.resolve(withBox(3, { headline: "Box", note: "N" }))]);
    session.set("box.headline", "Far too long");
    session.trackUndo(["box"]);
    await session.flush();
    expect(session.heldAt().map((h) => pathOf(h.change))).toEqual(["box.headline"]);
    session.set("box", null);
    session.refreshed(withBox(4, { headline: "Box", note: "Kari's" }));
    session.undo();
    expect(session.buffer.pending.map((c) => JSON.stringify(c)).filter((c) => c.includes("Far too long"))).toEqual([]);
    expect(session.valueAt("box.note")).toBe("Kari's");
    session.dispose();
  });
});
