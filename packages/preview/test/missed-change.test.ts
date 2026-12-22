// @vitest-environment happy-dom
// A change saved while the page reloads (docs/spec/07-frontend.md#a-change-the-stream-missed): the stream sends only what
// happens after it opened, so the bridge compares where it starts with where the page was rendered.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { holdRefreshes, startPreviewBridge } from "../src/index.js";

class FakeSource {
  static last: FakeSource;
  listeners = new Map<string, (event: unknown) => void>();
  constructor() {
    FakeSource.last = this;
  }
  addEventListener(name: string, listener: (event: unknown) => void) {
    this.listeners.set(name, listener);
  }
  close() {}
  send(name: string, position?: number) {
    this.listeners.get(name)!({ data: JSON.stringify(position === undefined ? {} : { position }) });
  }
}

let stops: (() => void)[] = [];
let refreshes = 0;

/** A page rendered at a position, with its bridge; the one before it in the frame is gone, as after a reload. */
function load(position?: number): FakeSource {
  for (const stop of stops) stop();
  stops = [startPreviewBridge({ position, refresh: () => void refreshes++, debounceMs: 10, EventSource: FakeSource as unknown as typeof EventSource })];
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
    let position = latest;
    let reloads = 0;
    // Every reload is overtaken by another autosave before its stream opens.
    for (; latest < 120; ) {
      const source = load(position);
      source.send("ready", ++latest);
      const count = settled();
      expect(count).toBe(1);
      reloads += count;
      position = latest;
    }
    expect(reloads).toBe(20);
    load(position).send("ready", latest);
    expect(settled()).toBe(0);
  });

  it("refreshes when a dropped stream comes back later than it left, also without a page position", () => {
    for (const position of [10, undefined]) {
      sessionStorage.clear();
      const source = load(position);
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

  it("does as before with an older CMS: no position on the page, or none in the stream", () => {
    load().send("ready", 11);
    expect(settled()).toBe(0);
    const source = load(10);
    source.send("ready");
    expect(settled()).toBe(0);
    source.send("change");
    expect(settled()).toBe(1);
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
