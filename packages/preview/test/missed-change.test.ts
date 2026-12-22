// @vitest-environment happy-dom
// A change saved while the page reloads (docs/spec/07-frontend.md#a-change-the-stream-missed): the stream sends only what
// happens after it opened, so the bridge tells it where the page is, and its `ready` says whether there was anything since.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { holdRefreshes, startPreviewBridge } from "../src/index.js";

class FakeSource {
  static last: FakeSource;
  listeners = new Map<string, (event: unknown) => void>();
  /** Where the stream is: the page's cursor (`since`), then the last id it sent, as a browser's reconnect names it. */
  at: string | null;
  constructor(url: string) {
    FakeSource.last = this;
    this.at = new URL(url, "https://www.example.com").searchParams.get("since");
  }
  addEventListener(name: string, listener: (event: unknown) => void) {
    this.listeners.set(name, listener);
  }
  close() {}
  /** The CMS sends an event at its cursor; `ready` says whether there is anything since where the stream is. Numbers stand for the opaque cursors. */
  send(name: string, cursor: number) {
    const changed = this.at !== null && cursor > Number(this.at);
    this.at = String(cursor);
    this.listeners.get(name)!({ data: JSON.stringify({ position: cursor, ...(name === "ready" ? { changed } : {}) }), lastEventId: this.at });
  }
  /** An older CMS's event: no id, and nothing about what changed. */
  sendOld(name: string) {
    this.listeners.get(name)!({ data: JSON.stringify({ position: 99 }), lastEventId: "" });
  }
}

let stops: (() => void)[] = [];
let refreshes = 0;

/** A page rendered at a cursor, with its bridge; the one before it in the frame is gone, as after a reload. */
function load(cursor?: number): FakeSource {
  for (const stop of stops) stop();
  stops = [startPreviewBridge({ cursor: cursor?.toString(), refresh: () => void refreshes++, debounceMs: 10, EventSource: FakeSource as unknown as typeof EventSource })];
  return FakeSource.last;
}

/** How many refreshes ran once the bridge has settled. */
function settled(): number {
  vi.advanceTimersByTime(1000);
  const count = refreshes;
  refreshes = 0;
  return count;
}

beforeEach(() => {
  vi.useFakeTimers();
  sessionStorage.clear();
  refreshes = 0;
});

afterEach(() => {
  for (const stop of stops) stop();
  stops = [];
  vi.restoreAllMocks();
  vi.useRealTimers();
});

describe("a change the stream missed", () => {
  it("refreshes once when the stream starts later than the page, and not when it doesn't", () => {
    load(10).send("ready", 10);
    expect(settled()).toBe(0);
    load(10).send("ready", 11);
    expect(settled()).toBe(1);
    // The page as reloaded.
    load(11).send("ready", 11);
    expect(settled()).toBe(0);
    // No event at all before the first one.
    load(0).send("ready", 12);
    expect(settled()).toBe(1);
  });

  it("is one refresh with the changes that follow at once", () => {
    const source = load(10);
    source.send("ready", 11);
    source.send("change", 12);
    expect(settled()).toBe(1);
  });

  it("stays calm on a page that is behind again after reloading", () => {
    load(10).send("ready", 11);
    expect(settled()).toBe(1);
    for (let i = 0; i < 5; i++) {
      load(10).send("ready", 11);
      expect(settled()).toBe(0);
    }
    // Also when its stream drops and opens again and again.
    FakeSource.last.send("ready", 11);
    FakeSource.last.send("ready", 11);
    expect(settled()).toBe(0);
    // The next write is a new reason, once.
    FakeSource.last.send("change", 12);
    expect(settled()).toBe(1);
    load(10).send("ready", 12);
    expect(settled()).toBe(0);
  });

  it("reloads at most once per write through a series of autosaves, and ends current", () => {
    let latest = 100;
    let cursor = latest;
    let reloads = 0;
    // Every reload is overtaken by another autosave before its stream opens.
    for (; latest < 120; ) {
      const source = load(cursor);
      source.send("ready", ++latest);
      const count = settled();
      expect(count).toBe(1);
      reloads += count;
      cursor = latest;
    }
    expect(reloads).toBe(20);
    load(cursor).send("ready", latest);
    expect(settled()).toBe(0);
  });

  it("refreshes when a dropped stream comes back later than it left, also without a page cursor", () => {
    for (const cursor of [10, undefined]) {
      sessionStorage.clear();
      const source = load(cursor);
      source.send("ready", 10);
      source.send("change", 11);
      expect(settled()).toBe(1);
      source.send("ready", 11);
      expect(settled()).toBe(0);
      source.send("ready", 12);
      expect(settled()).toBe(1);
      source.send("ready", 12);
      expect(settled()).toBe(0);
    }
  });

  it("refreshes again for the next write on a page that comes back as it was", () => {
    load(10).send("ready", 11);
    expect(settled()).toBe(1);
    // From a cache, and written once more before its stream opened.
    load(10).send("ready", 12);
    expect(settled()).toBe(1);
    load(10).send("ready", 12);
    expect(settled()).toBe(0);
  });

  it("refreshes a page once where so many transactions run that two reads have the same cursor", () => {
    // The host left some of them out, so it says "changed" for the same cursor again.
    const again = () => FakeSource.last.listeners.get("ready")!({ data: JSON.stringify({ position: 9, changed: FakeSource.last.at !== null }), lastEventId: "10" });
    load(10);
    again();
    expect(settled()).toBe(1);
    for (let i = 0; i < 3; i++) {
      load(10);
      again();
      expect(settled()).toBe(0);
    }
  });

  it("names the page's cursor in the stream's address", () => {
    const urls: string[] = [];
    class Recording extends FakeSource {
      constructor(url: string) {
        super(url);
        urls.push(url);
      }
    }
    startPreviewBridge({ cursor: "1240-5-2", refresh: () => {}, EventSource: Recording as unknown as typeof EventSource })();
    startPreviewBridge({ refresh: () => {}, EventSource: Recording as unknown as typeof EventSource })();
    expect(urls).toEqual(["/__aronia/preview/stream?since=1240-5-2", "/__aronia/preview/stream"]);
  });

  it("does as before with an older CMS: no cursor on the page, or none in the stream", () => {
    load().send("ready", 11);
    expect(settled()).toBe(0);
    for (const cursor of [10, undefined]) {
      const source = load(cursor);
      source.sendOld("ready");
      expect(settled()).toBe(0);
      source.sendOld("change");
      expect(settled()).toBe(1);
    }
  });

  it("isn't lost when the page is left before the refresh ran", () => {
    // The old page heard of 11, but a link took the frame to a page rendered at 10 before it refreshed.
    load(9).send("ready", 11);
    load(10).send("ready", 11);
    expect(settled()).toBe(1);
  });

  it("waits while a region is edited in place", () => {
    const release = holdRefreshes(document);
    load(10).send("ready", 11);
    expect(settled()).toBe(0);
    release();
    expect(settled()).toBe(1);
  });

  it("counts for each frame of a tab on its own", () => {
    const slot = (name: string) => sessionStorage.setItem("aronia:preview", JSON.stringify({ slot: name, secure: false }));
    slot("SlotA1234");
    load(10).send("ready", 11);
    expect(settled()).toBe(1);
    slot("SlotB5678");
    load(10).send("ready", 11);
    expect(settled()).toBe(1);
  });

  it("doesn't reload where it couldn't remember having done so", () => {
    vi.spyOn(window, "sessionStorage", "get").mockImplementation(() => {
      throw new Error("blocked");
    });
    const source = load(10);
    source.send("ready", 11);
    expect(settled()).toBe(0);
    source.send("change", 12);
    expect(settled()).toBe(1);
  });
});
