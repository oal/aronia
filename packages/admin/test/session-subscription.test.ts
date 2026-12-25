// What `EditorSession.subscribeValue` tells a row: only paths touched by a change, ancestors and descendants alike,
// and every path when the whole draft is replaced. The path-less `subscribe` still hears every change.
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { describe, expect, it } from "vitest";
import { EditorSession, type Entry } from "../src/editor/session.js";
import type { JsonObject } from "../src/model/diff.js";

const entry = (fields: JsonObject, revision = 1): Entry =>
  ({
    id: "e1",
    type: "article",
    locale: null,
    sys: { site: "main", revision, status: "changed", title: "Hello", url: null, updatedAt: "2026-12-01T10:00:00Z", leases: [] },
    fields,
  }) as unknown as Entry;

const api = {
  call: () => new Promise(() => undefined),
} as unknown as AuthoringClient;

const start = (): JsonObject => ({
  heading: "Hello",
  summary: "Sum",
  sections: [{ key: "s1", type: "hero", fields: { headline: "First" } }],
});

describe("EditorSession.subscribeValue", () => {
  it("tells a path when its value, an ancestor's or a descendant's changes, and not an unrelated path", () => {
    const session = new EditorSession(api, { entry: "e1", locale: null, changeset: null }, entry(start()), { delay: 1e9 });
    const heard: string[] = [];
    const off = [
      session.subscribeValue("heading", () => heard.push("heading")),
      session.subscribeValue("summary", () => heard.push("summary")),
      session.subscribeValue("sections", () => heard.push("sections")),
      session.subscribeValue("sections[k:s1].headline", () => heard.push("nested")),
    ];
    let changes = 0;
    session.subscribe(() => changes++);

    session.set("summary", "Changed");
    expect(heard).toEqual(["summary"]);
    expect(changes).toBe(1);

    heard.length = 0;
    session.set("sections[k:s1].headline", "New");
    expect(new Set(heard)).toEqual(new Set(["sections", "nested"]));

    heard.length = 0;
    session.op({ op: "insert", path: "sections", value: { key: "s2", type: "hero", fields: { headline: "Second" } } });
    expect(new Set(heard)).toEqual(new Set(["sections", "nested"]));

    // A change that names no path tells every path's reader (a save's answer may have changed any of them).
    heard.length = 0;
    session.setReadOnly(true);
    expect(new Set(heard)).toEqual(new Set(["heading", "summary", "sections", "nested"]));
    expect(changes).toBe(4);

    // A newer draft replaces what may be anywhere: every path hears it.
    session.refreshed(entry({ ...start(), heading: "Kari's" }, 2));
    expect(new Set(heard)).toEqual(new Set(["heading", "summary", "sections", "nested"]));

    heard.length = 0;
    for (const stop of off) stop();
    session.set("heading", "Nobody listens");
    expect(heard).toEqual([]);
    session.dispose();
  });

  it("tells every path a multi-field change touches, once for the form", () => {
    const session = new EditorSession(api, { entry: "e1", locale: null, changeset: null }, entry(start()), { delay: 1e9 });
    const heard: string[] = [];
    session.subscribeValue("heading", () => heard.push("heading"));
    session.subscribeValue("summary", () => heard.push("summary"));
    session.subscribeValue("sections", () => heard.push("sections"));
    let changes = 0;
    session.subscribe(() => changes++);
    session.setMany([{ path: "heading", value: "Title" }, { path: "summary", value: "From the title" }]);
    expect(new Set(heard)).toEqual(new Set(["heading", "summary"]));
    expect(changes).toBe(1);
    expect(session.valueAt("heading")).toBe("Title");
    expect(session.valueAt("summary")).toBe("From the title");
    expect(session.valueAt("sections")).toEqual(start()["sections"]);
    session.dispose();
  });

  it("tells the whole path for a list operation and its ancestors", () => {
    const session = new EditorSession(api, { entry: "e1", locale: null, changeset: null }, entry(start()), { delay: 1e9 });
    const heard: string[] = [];
    session.subscribeValue("sections", () => heard.push("sections"));
    session.subscribeValue("sections[k:s1].headline", () => heard.push("nested"));
    session.subscribeValue("heading", () => heard.push("heading"));
    session.op({ op: "move", path: "sections", key: "s1" });
    expect(new Set(heard)).toEqual(new Set(["sections", "nested"]));
    session.dispose();
  });

  it("tells every path when a save's answer replaces the draft", async () => {
    let resolve: (value: unknown) => void = () => undefined;
    const client = {
      call: (operation: string) => {
        if (operation === "entries.events") return Promise.resolve({ items: [], next: null });
        return new Promise((done) => {
          resolve = done;
        });
      },
    } as unknown as AuthoringClient;
    const session = new EditorSession(client, { entry: "e1", locale: null, changeset: null }, entry(start()), { delay: 1e9 });
    const heard: string[] = [];
    session.subscribeValue("sections", () => heard.push("sections"));
    session.subscribeValue("heading", () => heard.push("heading"));
    session.op({ op: "insert", path: "sections", value: { key: "n1", type: "hero", fields: { headline: "A" } }, after: "s1" });
    heard.length = 0;
    void session.flush();
    // The answer expands the embedded item with sys: { ref: null }.
    resolve({
      entry: entry(
        { ...start(), sections: [{ key: "s1", type: "hero", sys: { ref: null }, fields: { headline: "First" } }, { key: "n1", type: "hero", sys: { ref: null }, fields: { headline: "A" } }] },
        4,
      ),
      warnings: [],
    });
    await new Promise((done) => setTimeout(done, 0));
    expect(new Set(heard)).toEqual(new Set(["sections", "heading"]));
    session.dispose();
  });
});
