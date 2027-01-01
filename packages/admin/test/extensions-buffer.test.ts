// What a form does with the whole value an extension's editor gives back (ADR 0046,
// docs/spec/13-admin.md#extensions): it is sent, claimed, compared and undone as the field's value, while writes
// inside the field fold into it.
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { describe, expect, it, vi } from "vitest";
import { applyAsPatch, EditBuffer, toPatch, type Change, type Shape } from "../src/model/patch.js";
import { writesTo } from "../src/model/undo.js";
import { EditorSession, type Entry } from "../src/editor/session.js";

const shape: Shape = {
  root: { type: "sample" },
  field: (scope, key) => {
    if ("type" in scope && scope.type === "sample" && key === "schedule") return { kind: "object", object: "WeekSchedule" };
    if ("object" in scope && scope.object === "WeekSchedule") return { kind: "text", object: null };
    return undefined;
  },
};

let counter = 0;
const keys = () => `key-${++counter}`;
const start = () => ({ schedule: { monday: "09:00", tuesday: "10:00" }, heading: "Hello" });

describe("whole-object values from an extension's editor", () => {
  it("sends the whole value at the field's path, with the keys it dropped gone", () => {
    const buffer = new EditBuffer(start(), 4, keys, shape);
    buffer.set("schedule", { monday: "08:00" });
    expect(buffer.local()).toEqual({ schedule: { monday: "08:00" }, heading: "Hello" });
    expect(toPatch(buffer.take()!.changes)).toEqual({ set: { schedule: { monday: "08:00" } } });
  });

  it("folds a write inside the field into the whole value, and a later whole value replaces writes inside it", () => {
    const inside = new EditBuffer(start(), 4, keys, shape);
    inside.set("schedule", { monday: "08:00" });
    inside.set("schedule.tuesday", "11:00");
    expect(toPatch(inside.take()!.changes)).toEqual({ set: { schedule: { monday: "08:00", tuesday: "11:00" } } });

    const whole = new EditBuffer(start(), 4, keys, shape);
    whole.set("schedule.tuesday", "11:00");
    whole.set("schedule", { monday: "08:00" });
    expect(toPatch(whole.take()!.changes)).toEqual({ set: { schedule: { monday: "08:00" } } });
  });

  it("makes Undo's difference of a whole object into the nested writes that put the old value back", () => {
    const was = { monday: "09:00", tuesday: "10:00" };
    const now = { monday: "08:00" };
    expect(writesTo(shape, "schedule", now, was)).toEqual([
      { kind: "set", path: "schedule.monday", value: "09:00", unset: false },
      { kind: "set", path: "schedule.tuesday", value: "10:00", unset: false },
    ]);
    const changes: Change[] = writesTo(shape, "schedule", now, was).map((write) =>
      write.kind === "op"
        ? { kind: "op", op: write.op, base: undefined }
        : { kind: write.unset ? "unset" : "set", path: write.path, value: write.value, base: undefined },
    );
    const changed = applyAsPatch({ schedule: now }, changes, shape);
    expect(changed).toEqual({ schedule: was });
  });

  it("shows someone else's change inside the object as a conflict at the field, not a silent overwrite", () => {
    const buffer = new EditBuffer(start(), 4, keys, shape);
    buffer.set("schedule", { monday: "08:00" });
    buffer.take();
    const theirs = { monday: "09:00", tuesday: "11:00" };
    const conflicts = buffer.conflicted({ schedule: theirs, heading: "Hello" }, 5);
    expect(conflicts).toEqual([{ path: "schedule", mine: { monday: "08:00" }, theirs }]);
    expect(buffer.local()["schedule"]).toEqual(theirs);
    expect(buffer.pending).toEqual([]);
    expect(buffer.conflicts.has("schedule")).toBe(true);
  });

  it("takes no whole value in a top field someone else has claimed, and still takes one in another field", () => {
    const fields = start();
    const entry: Entry = {
      id: "0195f3b0-0000-7000-8000-0000000005a1",
      type: "sample",
      locale: null,
      sys: {
        site: "main",
        version: null,
        revision: 4,
        status: "changed",
        title: "Sample",
        url: null,
        locales: [],
        createdAt: "2026-11-01T08:00:00Z",
        updatedAt: "2026-11-29T09:00:00Z",
        publishedAt: null,
        firstPublishedAt: null,
        parent: null,
        leases: [],
      },
      fields,
    };
    const api = { call: vi.fn() } as unknown as AuthoringClient;
    const session = new EditorSession(api, { entry: entry.id, locale: null, changeset: null }, entry, { shape });
    session.setClaimed(
      new Map([
        [
          "schedule",
          {
            actor: { kind: "user", id: "anna@example.com", client: "aronia-admin" },
            name: "Anna",
            locale: null,
            layer: null,
            field: "schedule",
            since: "2026-11-29T09:00:00Z",
            expiresAt: "2099-12-01T10:00:00Z",
          },
        ],
      ]),
    );
    session.set("schedule", { monday: "08:00" });
    expect(session.valueAt("schedule")).toEqual(fields["schedule"]);
    expect(session.buffer.pending).toEqual([]);
    session.set("heading", "Mine");
    expect(session.buffer.pending).toEqual([{ kind: "set", path: "heading", value: "Mine", base: "Hello" }]);
    session.dispose();
  });
});
