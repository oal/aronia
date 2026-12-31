// Undo of a matched-list removal where a save is slow, fails or was never made: it never says it worked when it didn't,
// and never puts an item back without the other languages' texts.
import type { JsonValue } from "@aronia-cms/client";
import { describe, expect, it } from "vitest";
import { sessionOptions } from "../src/editor/useFormValue.js";
import { EditorSession } from "../src/editor/session.js";
import type { JsonObject } from "../src/model/diff.js";
import { readForm } from "../src/model/form.js";
import { fakeHost, problem, servicesFor, type Answer, type Call } from "../testing/fakeHost.js";
import { matchedHost, matchedIds, matchedManifest, matchedWorld } from "../testing/matchedFixtures.js";

type Next = () => Promise<Answer>;

/** A session on the checklist, whose writes go through `gate`. */
async function start(gate: (call: Call, next: Next) => Promise<Answer> = (_, next) => next()) {
  const world = matchedWorld();
  const core = matchedHost(world);
  const fake = fakeHost(async (call) => (call.method === "PATCH" ? gate(call, async () => core(call)) : core(call)));
  const services = servicesFor(fake);
  const model = readForm(matchedManifest as Parameters<typeof readForm>[0], "en");
  const type = model.types.get("checklist")!;
  const entry = await services.api.call("entries.get", { entry: matchedIds.checklist, locale: "en" });
  const session = new EditorSession(services.api, { entry: matchedIds.checklist, locale: "en", changeset: null }, entry, { ...sessionOptions(model, type), delay: 1e9 });
  const remove = (key: string) => {
    session.trackRemoval(`items[k:${key}]`, session.valueAt(`items[k:${key}]`)!, "items", key);
    session.op({ op: "remove", path: "items", key });
  };
  const text = (locale: string, key: string): JsonValue | undefined =>
    ((world.fields[locale]!["items"] as JsonObject[]).find((i) => i["key"] === key)?.["fields"] as JsonObject | undefined)?.["text"];
  const both = (key: string) => [text("en", key), text("nb", key)];
  const writes = () => fake.calls.filter((c) => c.method === "PATCH");
  return { session, remove, both, writes };
}

/** A gate that holds the next write once `hold` is called, until `go` is. */
function slow() {
  let held: Promise<void> | null = null;
  let go = (): void => undefined;
  return {
    gate: async (_: Call, next: Next) => {
      const wait = held;
      held = null;
      if (wait !== null) await wait;
      return next();
    },
    hold: () => {
      held = new Promise((resolve) => (go = resolve));
    },
    go: () => go(),
  };
}

const down = (): never => {
  throw new TypeError("Failed to fetch");
};

describe("Undo of a removal while saves are slow or fail", () => {
  it("brings the texts back when the item was moved in a write still on its way as it was removed", async () => {
    const wait = slow();
    const { session, remove, both, writes } = await start(wait.gate);
    session.op({ op: "move", path: "items", key: "a2", before: "a1" });
    wait.hold();
    const moved = session.flush();
    await expect.poll(() => writes().length).toBe(1);
    remove("a2");
    wait.go();
    await moved;
    await session.flush();
    expect(await session.undoRemoval()).toEqual({ ok: true, missing: [] });
    expect(both("a2")).toEqual(["Tickets", "Billetter"]);
    session.dispose();
  });

  it("puts back an item that was added and removed before any save", async () => {
    const { session, remove, both } = await start();
    session.op({ op: "insert", path: "items", value: { key: "n1", type: "checklistItem", sys: { ref: null }, fields: { text: "Typed", shortName: "x" } } });
    remove("n1");
    expect((await session.undoRemoval()).ok).toBe(true);
    expect(session.valueAt("items[k:n1].text")).toBe("Typed");
    await session.flush();
    expect(both("n1")[0]).toBe("Typed");
    session.dispose();
  });

  it("goes on when the field closes while another save, or the removal itself, is on its way", async () => {
    for (const removalFirst of [true, false]) {
      const wait = slow();
      const { session, remove, both, writes } = await start(wait.gate);
      session.trackUndo(["items"]);
      remove("a2");
      if (removalFirst) {
        await session.flush();
        session.set("title", "Later");
      }
      const before = writes().length;
      wait.hold();
      const saving = session.flush();
      await expect.poll(() => writes().length).toBe(before + 1);
      const undone = session.undoRemoval();
      session.trackUndo(null);
      wait.go();
      await saving;
      expect((await undone).ok).toBe(true);
      expect(both("a2")).toEqual(["Tickets", "Billetter"]);
      session.dispose();
    }
  });

  it("says it failed while its own write can't be made, and works once it can", async () => {
    let answer: (() => Answer) | null = null;
    const { session, remove, both } = await start(async (_, next) => (answer === null ? next() : answer()));
    remove("a2");
    await session.flush();
    for (const failing of [down, () => problem(403, "refused", "missingPermission", "No.", "Ask.")]) {
      answer = failing;
      expect((await session.undoRemoval()).ok).toBe(false);
    }
    expect(both("a2")).toEqual([undefined, undefined]);
    answer = null;
    expect((await session.undoRemoval()).ok).toBe(true);
    expect(both("a2")).toEqual(["Tickets", "Billetter"]);
    session.dispose();
  });

  it("asks the host again when a proxy answered for a removal that landed", async () => {
    const answers = new Map<string, Answer>();
    const { session, remove, both } = await start(async (call, next) => {
      const key = call.idempotencyKey ?? "";
      const known = answers.get(key);
      if (known !== undefined) return known;
      const answer = await next();
      answers.set(key, answer);
      return answers.size === 1 ? { status: 502, body: null } : answer;
    });
    remove("a2");
    await session.flush();
    expect((await session.undoRemoval()).ok).toBe(true);
    expect(both("a2")).toEqual(["Tickets", "Billetter"]);
    session.dispose();
  });
});
