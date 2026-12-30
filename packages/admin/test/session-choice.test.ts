// A conflict's choice: what isn't chosen is in the history before it goes, and nothing goes unseen or by a failure.
import { AroniaError, type JsonValue } from "@aronia-cms/client";
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { describe, expect, it } from "vitest";
import { EditorSession, type Choice, type Entry } from "../src/editor/session.js";
import type { JsonObject } from "../src/model/diff.js";

const KARI = "kari@example.com";
const OLA = "ola@example.com";
const p = (text: string) => ({ type: "paragraph", content: [{ type: "text", text }] });
const doc = (...content: JsonValue[]) => ({ type: "doc", content });

const problem = (status: number, code: "unavailable" | "conflict", reason: string) => new AroniaError({ title: code, status, code, reason, detail: code, hint: null, fix: null, errors: [] });

/** A host with one draft: `other` saves as someone else (or as oneself in another window). */
function site(fields: JsonObject) {
  const state = { fields, revision: 1, writer: OLA, checkpoints: [] as JsonObject[], fail: 0, before: null as null | (() => void), client: null as string | null, events: null as null | ((cursor: string | null) => { items: JsonObject[]; next: string | null }) };
  const read = (): Entry =>
    ({ id: "e1", type: "article", locale: "en", sys: { site: "main", revision: state.revision, status: "changed", title: null, updatedAt: "2026-12-01T10:00:00Z", leases: [] }, fields: structuredClone(state.fields) }) as unknown as Entry;
  const api = {
    call: async (operation: string, input: JsonObject) => {
      if (operation === "entries.get") return read();
      if (operation === "drafts.list") return { entry: "e1", items: [{ changeset: null, locale: "en", revision: state.revision, changedFields: Object.keys(state.fields), conflicts: 0, updatedBy: { kind: "user", id: state.writer, name: null, client: state.client }, updatedAt: "2026-12-01T10:00:00Z" }] };
      if (operation === "entries.events" && state.events) return state.events((input["cursor"] as string | undefined) ?? null);
      if (operation === "entries.events") return { items: [{ id: "x", type: "entry.draftSaved", changeset: null, actor: { kind: "user", id: state.writer, name: null, client: null }, at: "2026-12-01T10:00:00Z", payload: { fields: Object.keys(state.fields) } }], next: null };
      if (operation === "drafts.checkpoint") {
        state.before?.();
        if (state.fail-- > 0) throw problem(503, "unavailable", "unavailable");
        state.checkpoints.push(input);
        return { versions: [], dryRun: false };
      }
      if (input["baseRevision"] !== state.revision) throw problem(409, "conflict", "fieldConflict");
      state.fields = { ...state.fields, ...(input["set"] as JsonObject) };
      state.revision++;
      return { entry: read(), warnings: [] };
    },
  } as unknown as AuthoringClient;
  const session = new EditorSession(api, { entry: "e1", locale: "en", changeset: null }, read(), { delay: 1e9, me: OLA, lostNote: "Not chosen" });
  const other = (more: JsonObject, writer = KARI) => {
    state.fields = { ...state.fields, ...more };
    state.revision++;
    state.writer = writer;
  };
  return { state, session, other };
}

/** Ola types over what `writer` saved meanwhile. */
async function contested(writer = KARI) {
  const s = site({ summary: "Start" });
  s.session.set("summary", "Mine");
  s.other({ summary: "Theirs" }, writer);
  await s.session.flush();
  expect(s.session.conflictList().map((c) => c.path)).toEqual(["summary"]);
  expect(s.state.fields["summary"]).toBe("Theirs");
  return s;
}

const kept = (text: string) => ({ entry: "e1", locale: "en", target: "shared", set: { summary: text }, note: "Not chosen" });

describe("choosing in a conflict", () => {
  it.each<[Choice, string, JsonObject[]]>([
    // The core keeps someone else's draft as it is written over.
    ["mine", "Mine", []],
    ["theirs", "Theirs", [kept("Mine")]],
    ["both", "Theirs\n\nMine", []],
  ])("%s leaves %j, with the other in the history", async (choice, text, checkpoints) => {
    const { state, session } = await contested();
    expect(await session.choose("summary", choice)).toBe(true);
    await session.flush();
    expect(state.fields["summary"]).toBe(text);
    expect(state.checkpoints).toEqual(checkpoints);
    expect(session.conflictList()).toEqual([]);
    session.dispose();
  });

  it("keeps the draft first when it is one's own from another window, which the core counts as written on", async () => {
    const { state, session } = await contested(OLA);
    await session.choose("summary", "mine");
    expect(state.checkpoints).toEqual([{ entry: "e1", locale: "en", target: "shared", note: "Not chosen" }]);
    session.dispose();
  });

  const event = (id: string, locale: string | null, field = "summary") => ({ id, type: "entry.draftSaved", changeset: null, actor: { kind: "user", id, name: null, client: null }, at: "2026-12-01T10:00:00Z", payload: { fields: [field], locale } });

  it("puts nobody's words in the chooser's name, where the events don't show who wrote them", async () => {
    const { state, session, other } = site({ summary: "Start" });
    state.events = () => ({ items: [], next: null });
    session.set("summary", "Mine");
    other({ summary: "Theirs" });
    await session.flush();
    expect(session.conflictList()).toMatchObject([{ path: "summary", by: null }]);
    expect(await session.choose("summary", "mine")).toBe(true);
    // The core keeps the draft in its writer's name as it is written over.
    expect(state.checkpoints).toEqual([]);
    session.dispose();
  });

  it("leaves what an agent wrote for the person to the core, which keeps it as the agent's", async () => {
    const { state, session } = await contested(OLA);
    session.isMe = (actor) => actor.id === OLA && !actor.client;
    state.client = "https://claude.ai/oauth";
    await session.choose("summary", "mine");
    expect(state.checkpoints).toEqual([]);
    session.dispose();
  });

  it("names who wrote them from as many events as it takes, in this language", async () => {
    const { state, session, other } = site({ summary: "Start" });
    state.events = (cursor) => (cursor === null ? { items: [event("anna@example.com", "nb"), event("anna@example.com", "en", "heading")], next: "2" } : { items: [event(KARI, "en")], next: null });
    session.set("summary", "Mine");
    other({ summary: "Theirs" });
    await session.flush();
    await new Promise((resolve) => setTimeout(resolve));
    expect(session.conflictList()).toMatchObject([{ path: "summary", by: { id: KARI } }]);
    session.dispose();
  });

  it("keeps a newer text too, when the one before it couldn't be kept", async () => {
    const { state, session } = await contested();
    state.fail = 1;
    await expect(session.choose("summary", "theirs")).rejects.toBeInstanceOf(AroniaError);
    session.set("summary", "Mine, and more");
    expect(await session.choose("summary", "theirs")).toBe(true);
    expect(state.checkpoints).toEqual([kept("Mine"), kept("Mine, and more")]);
    session.dispose();
  });

  it("changes nothing when the text couldn't be kept, and goes on when the same is chosen again", async () => {
    const { state, session } = await contested();
    state.fail = 1;
    await expect(session.choose("summary", "theirs")).rejects.toBeInstanceOf(AroniaError);
    expect(session.conflictList().map((c) => c.mine)).toEqual(["Mine"]);
    expect(await session.choose("summary", "theirs")).toBe(true);
    expect(session.valueAt("summary")).toBe("Theirs");
    session.dispose();
  });

  it("asks again when the text changed while the other was being kept", async () => {
    const { state, session } = await contested();
    state.before = () => session.set("summary", "Mine, and more");
    expect(await session.choose("summary", "theirs")).toBe(false);
    expect(session.valueAt("summary")).toBe("Mine, and more");
    expect(session.conflictList()).toHaveLength(1);
    session.dispose();
  });
});

describe("a formatted text two people wrote in", () => {
  it("joins changes in different paragraphs, and asks nothing", async () => {
    const { state, session, other } = site({ body: doc(p("One"), p("Two"), p("Three")) });
    session.set("body", doc(p("One, mine"), p("Two"), p("Three")));
    other({ body: doc(p("One"), p("Two"), p("Three, theirs"), p("Four, theirs")) });
    await session.flush();
    expect(session.conflictList()).toEqual([]);
    expect(state.fields["body"]).toEqual(doc(p("One, mine"), p("Two"), p("Three, theirs"), p("Four, theirs")));
    session.dispose();
  });

  it("keeps both of a paragraph both changed, theirs first, beside what each changed elsewhere", async () => {
    const { state, session, other } = site({ body: doc(p("One"), p("Two"), p("Three")) });
    session.set("body", doc(p("One, mine"), p("Two, mine"), p("Three")));
    other({ body: doc(p("One"), p("Two, theirs"), p("Three, theirs")) });
    await session.flush();
    expect(session.conflictList().map((c) => c.path)).toEqual(["body"]);
    await session.choose("body", "both");
    await session.flush();
    expect(state.fields["body"]).toEqual(doc(p("One, mine"), p("Two, theirs"), p("Two, mine"), p("Three, theirs")));
    session.dispose();
  });

  it("takes an emptied text as empty, and writes no text without paragraphs", async () => {
    const { state, session, other } = site({ body: doc(p("One")) });
    session.set("body", doc(p("One, mine")));
    other({ body: null });
    await session.flush();
    await session.choose("body", "theirs");
    await session.flush();
    expect(state.fields["body"]).toBeNull();
    expect(state.revision).toBe(2);
    session.dispose();
  });

  it.each<[Choice, JsonObject]>([
    ["mine", doc(p("A1"), p("B"), p("C2"))],
    ["theirs", doc(p("A1"), p("B"), p("Ct"))],
    ["both", doc(p("A1"), p("B"), p("Ct"), p("C2"))],
  ])("%s keeps what was on its way in another paragraph, also before it is saved", async (choice, text) => {
    const { state, session, other } = site({ body: doc(p("A"), p("B"), p("C")) });
    session.set("body", doc(p("A1"), p("B"), p("C")));
    const { buffer } = session;
    buffer.take();
    session.set("body", doc(p("A1"), p("B"), p("C2")));
    other({ body: doc(p("A"), p("B"), p("Ct")) });
    buffer.conflicted(structuredClone(state.fields), state.revision);
    expect(session.conflictList().map((c) => c.path)).toEqual(["body"]);
    expect(await session.choose("body", choice)).toBe(true);
    await session.flush();
    expect(state.fields["body"]).toEqual(text);
    session.dispose();
  });
});
