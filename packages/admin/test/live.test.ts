// The live stream without a screen (docs/spec/13-admin.md#live-updates): what an event says, how the connection is kept open, how
// a browser's tabs share it, and which queries a hint makes out of date.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { staleComments } from "../src/comments/live.js";
import { connect, SILENT_MS, WAITS_MS, type LiveState } from "../src/live/connection.js";
import { parseHint, type LiveHint } from "../src/live/events.js";
import { staleAfter, touchesForm } from "../src/live/invalidate.js";
import { follow } from "../src/live/leader.js";
import { eventSplitter } from "../src/live/sse.js";
import { SignInRequired } from "../src/session.js";

const ENTRY = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
const change = (type: string, more: Partial<LiveHint> = {}): LiveHint => ({ kind: "change", type, entry: ENTRY, locale: null, changeset: null, fields: [], ...more }) as LiveHint;

describe("the event stream", () => {
  it("gives each event the last id, whatever pieces it comes in, and skips comments", () => {
    const text = 'id: 7\r\nevent: ready\r\ndata: {"changed":false}\r\n\r\n: keep-alive\n\nevent: claim\ndata: {"a":1}\n\nid: 9\nevent: change\ndata: {}\n\n';
    for (const size of [1, 3, 1000]) {
      const got: [string, string, string | null][] = [];
      const splitter = eventSplitter((...event) => got.push(event));
      for (let at = 0; at < text.length; at += size) splitter.push(text.slice(at, at + size));
      splitter.end();
      expect(got).toEqual([["ready", '{"changed":false}', "7"], ["claim", '{"a":1}', "7"], ["change", "{}", "9"]]);
    }
  });

  it("reads the hints the host sends, and nothing it doesn't know", () => {
    expect(parseHint("ready", '{"changed":true}')).toEqual({ kind: "ready", changed: true });
    expect(parseHint("change", JSON.stringify({ id: 4, type: "entry.draftSaved", entry: ENTRY, locale: "en", fields: ["heading", 3], actor: null, changeset: CS, at: "2026-12-01T10:00:00Z" }))).toEqual({ kind: "change", type: "entry.draftSaved", entry: ENTRY, locale: "en", changeset: CS, fields: ["heading"] });
    expect(parseHint("claim", JSON.stringify({ entry: ENTRY, locale: null, changeset: null, field: "heading" }))).toEqual({ kind: "claim", entry: ENTRY, locale: null, changeset: null, field: "heading" });
    expect(parseHint("presence", JSON.stringify({ entry: ENTRY, locale: "en", changeset: null, field: null }))).toEqual({ kind: "presence", entry: ENTRY, locale: "en", changeset: null, field: null });
    expect(parseHint("reset", "{}")).toEqual({ kind: "reset" });
    expect(parseHint("expired", '{"reason":"tokenExpired"}')).toEqual({ kind: "expired" });
    for (const [name, data] of [["claim", "{}"], ["change", "{}"], ["other", "{}"], ["ready", "not json"], ["ready", "[]"]] as const) expect(parseHint(name, data)).toBeNull();
  });
});

describe("what a hint makes out of date", () => {
  it("reads the lists seldom while somebody types, and the entry's history at once", () => {
    const stale = staleAfter([change("entry.draftSaved", { changeset: CS } as Partial<LiveHint>), change("entry.draftSaved")]);
    expect([stale.all, stale.changed]).toEqual([false, []]);
    expect(stale.now).toEqual([["events"], ["history", ENTRY], ["changeset", CS]]);
    expect(stale.soon).toEqual([["entries"], ["content"]]);
  });

  it("leaves the comments to themselves, which are read for what can change those shown", () => {
    expect(staleAfter([change("comment.created"), change("comment.replied")])).toEqual({ all: false, changed: [], now: [["events"]], soon: [] });
    const read = (hint: LiveHint, changeset: string | null = null) => [...staleComments([hint], { entries: [ENTRY.toUpperCase()], changeset })];
    const at = (part: object) => part as Partial<LiveHint>;
    expect(read(change("comment.resolved", at({ entry: null })))).toEqual(["site", "page"]);
    expect(read(change("entry.deleted", at({ entry: CS })))).toEqual(["site", "page"]);
    expect(read(change("entry.published", at({ changeset: CS })))).toEqual(["page"]);
    expect([read(change("entry.draftSaved")), read(change("entry.draftSaved"), CS), read(change("entry.draftSaved", at({ changeset: CS })), CS)]).toEqual([["page"], [], ["page"]]);
    for (const type of ["changeset.published", "changeset.abandoned", "changeset.entryRemoved"]) expect(read(change(type, at({ entry: null, changeset: CS })))).toEqual(["site", "page"]);
    for (const none of [change("entry.published", at({ entry: CS })), change("changeset.approved", at({ entry: null, changeset: CS })), { kind: "ready", changed: false } as LiveHint]) expect(read(none)).toEqual([]);
  });

  it("reads what a published change shows in as after a change here", () => {
    expect(staleAfter([change("entry.published"), change("changeset.approved", { entry: null, changeset: CS } as Partial<LiveHint>)]).changed).toEqual([null, CS]);
  });

  it("reads presence alone when somebody comes or goes, and nothing for a claim: the form reads that", () => {
    const at = { entry: ENTRY, locale: null, changeset: null, field: null };
    expect(staleAfter([{ kind: "presence", ...at }, { kind: "claim", ...at }])).toEqual({ all: false, changed: [], now: [["presence"]], soon: [] });
  });

  it("reads everything when something was missed, and presence whenever the stream comes back", () => {
    expect(staleAfter([{ kind: "reset" }]).all).toBe(true);
    expect(staleAfter([{ kind: "ready", changed: true }]).all).toBe(true);
    expect(staleAfter([{ kind: "ready", changed: false }]).all).toBe(false);
    // Presence and claims have no events to replay: every ready reads presence again, and open forms read the entry again.
    expect(staleAfter([{ kind: "ready", changed: false }]).now).toEqual([["presence"]]);
    expect(staleAfter([{ kind: "ready", changed: true }]).all).toBe(true);
  });
});

describe("what an open form reads again for", () => {
  const form = { entry: ENTRY, locale: "en", changeset: null };
  const says = (type: string, at: Partial<LiveHint> = {}) => touchesForm(change(type, at), form);

  it("is a draft in its own layer and language, or one every language shares", () => {
    for (const type of ["entry.draftSaved", "entry.draftDiscarded", "entry.draftRebased"]) {
      expect([says(type), says(type, { locale: "en" }), says(type, { locale: "nb" }), says(type, { changeset: CS })]).toEqual([true, true, false, false]);
      expect(touchesForm(change(type, { changeset: CS, locale: "en" }), { ...form, changeset: CS })).toBe(true);
    }
  });

  it("is anything else that happened to the entry, whichever changeset or language it came from", () => {
    for (const type of ["entry.published", "entry.unpublished", "entry.deleted", "entry.moved", "entry.variantCreated", "changeset.entryRemoved"]) {
      expect([says(type), says(type, { locale: "nb" }), says(type, { changeset: CS })]).toEqual([true, true, true]);
      expect(touchesForm(change(type), { ...form, changeset: CS })).toBe(true);
      expect(says(type, { entry: CS })).toBe(false);
    }
  });

  it("is no claim, presence or missed event: those are asked about on their own", () => {
    expect(touchesForm({ kind: "claim", ...form, field: null }, form)).toBe(false);
    expect(touchesForm({ kind: "reset" }, form)).toBe(false);
  });
});

describe("the connection", () => {
  beforeEach(() => void vi.useFakeTimers());
  afterEach(() => void vi.useRealTimers());

  /** A stream the test writes to. */
  function stream(signal: AbortSignal) {
    let to!: ReadableStreamDefaultController<Uint8Array>;
    const body = new ReadableStream<Uint8Array>({ start: (c) => void (to = c) });
    signal.addEventListener("abort", () => to.error(new DOMException("Aborted", "AbortError")));
    return { response: new Response(body), say: (text: string) => to.enqueue(new TextEncoder().encode(text)), end: () => to.close() };
  }
  const tick = (ms = 0) => vi.advanceTimersByTimeAsync(ms);

  function start(refuse: () => Error | null = () => null) {
    const opened: { from: string | null; stream: ReturnType<typeof stream> }[] = [];
    const tries: (string | null)[] = [];
    const states: LiveState[] = [];
    const hints: LiveHint[] = [];
    const renew = vi.fn(() => Promise.resolve());
    const stop = connect({
      open: async (from, signal) => {
        tries.push(from);
        const error = refuse();
        if (error) throw error;
        const next = stream(signal);
        opened.push({ from, stream: next });
        return next.response;
      },
      renew,
      onHint: (hint) => hints.push(hint),
      onState: (state) => states.push(state),
    });
    return { opened, tries, states, hints, renew, stop };
  }

  it("is live from `ready`, and goes on from the last event after it broke", async () => {
    const c = start();
    await tick();
    expect(c.states).toEqual(["connecting"]);
    c.opened[0]!.stream.say('id: 5\nevent: ready\ndata: {"changed":false}\n\n');
    await tick();
    expect(c.states).toEqual(["connecting", "live"]);
    c.opened[0]!.stream.say("id: 8\nevent: reset\ndata: {}\n\n");
    c.opened[0]!.stream.end();
    await tick();
    expect(c.states.at(-1)).toBe("down");
    await tick(WAITS_MS[0]);
    expect(c.tries).toEqual([null, "8"]);
    expect(c.hints.map((h) => h.kind)).toEqual(["ready", "reset"]);
    c.stop();
  });

  it("waits longer after each failure, and tries at once when the network is back", async () => {
    const c = start(() => new TypeError("Failed to fetch"));
    await tick();
    for (const [n, wait] of WAITS_MS.entries()) {
      await tick(wait - 1);
      expect(c.tries).toHaveLength(n + 1);
      await tick(1);
      expect(c.tries).toHaveLength(n + 2);
    }
    window.dispatchEvent(new Event("online"));
    await tick();
    expect(c.tries).toHaveLength(WAITS_MS.length + 2);
    c.stop();
    await tick(120_000);
    expect(c.tries).toHaveLength(WAITS_MS.length + 2);
  });

  it("asks for a new token once the old one ended", async () => {
    const c = start();
    await tick();
    c.opened[0]!.stream.say('event: expired\ndata: {"reason":"tokenExpired"}\n\n');
    c.opened[0]!.stream.end();
    await tick();
    expect(c.renew).toHaveBeenCalledTimes(1);
    await tick(WAITS_MS[0]);
    expect(c.tries).toHaveLength(2);
    c.stop();
  });

  it("takes a connection that says nothing for dead, not one with comments only", async () => {
    const c = start();
    await tick();
    c.opened[0]!.stream.say('event: ready\ndata: {"changed":false}\n\n');
    for (let n = 0; n < 5; n++) {
      await tick(SILENT_MS - 1000);
      c.opened[0]!.stream.say(": keep-alive\n\n");
      await tick();
    }
    expect(c.states.at(-1)).toBe("live");
    await tick(SILENT_MS);
    expect(c.states.at(-1)).toBe("down");
    c.stop();
  });

  it("stops where the person has to sign in", async () => {
    const c = start(() => new SignInRequired());
    await tick(120_000);
    expect(c.tries).toHaveLength(1);
    c.stop();
  });
});

describe("a browser's tabs", () => {
  /** The lock of one browser: the first who asks has it until it lets go. */
  function locks() {
    let queue: Promise<unknown> = Promise.resolve();
    return {
      request: (_name: string, { signal }: { signal: AbortSignal }, run: () => Promise<void> | undefined) => {
        const mine = queue.then(() => {
          if (signal.aborted) throw new DOMException("Aborted", "AbortError");
          return run();
        });
        queue = mine.catch(() => undefined);
        return mine;
      },
    };
  }
  const later = () => new Promise((r) => setTimeout(r, 20));
  afterEach(() => void vi.unstubAllGlobals());

  it("have one stream, whose hints reach all of them, and the next tab goes on when the first closes", async () => {
    vi.stubGlobal("navigator", { locks: locks() });
    const streams: { since: string | null; hint: (hint: LiveHint, id: string | null) => void; state: (state: LiveState) => void; closed: boolean }[] = [];
    const tab = () => {
      const heard: string[] = [];
      const states: LiveState[] = [];
      const stop = follow({
        user: "ola@example.com",
        connect: (since, hint, state) => {
          const stream = { since, hint, state, closed: false };
          streams.push(stream);
          return () => void (stream.closed = true);
        },
        onHint: (hint) => heard.push(hint.kind),
        onState: (state) => states.push(state),
      });
      return { heard, states, stop };
    };
    const first = tab();
    await later();
    streams[0]!.state("live");
    streams[0]!.hint({ kind: "ready", changed: false }, "3");
    const second = tab();
    await later();
    expect(streams).toHaveLength(1);
    expect(second.states.at(-1)).toBe("live");
    streams[0]!.hint({ kind: "reset" }, "4");
    await later();
    expect([first.heard, second.heard]).toEqual([["ready", "reset"], ["reset"]]);
    first.stop();
    await later();
    expect(streams[0]!.closed).toBe(true);
    expect(streams.slice(1).map((s) => s.since)).toEqual(["4"]);
    second.stop();
    expect(streams[1]!.closed).toBe(true);
  });

  it("have one each where the browser has no locks", () => {
    vi.stubGlobal("navigator", { locks: null });
    const connects = vi.fn(() => () => undefined);
    const options = { user: "ola@example.com", connect: connects, onHint: () => undefined, onState: () => undefined };
    const stops = [follow(options), follow(options)];
    expect(connects).toHaveBeenCalledTimes(2);
    for (const stop of stops) stop();
  });
});
