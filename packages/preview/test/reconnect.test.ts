// @vitest-environment happy-dom
// A stream the browser gave up on (docs/spec/07-frontend.md#a-stream-that-ended): it closes for good on an answer that
// isn't a stream, so the bridge asks why and opens a new one, unless the answer is final.
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { startPreviewBridge } from "../src/index.js";

class FakeSource {
  static opened: FakeSource[] = [];
  readyState = 0;
  listeners = new Map<string, (event: unknown) => void>();
  constructor(readonly url: string) {
    FakeSource.opened.push(this);
  }
  addEventListener(name: string, listener: (event: unknown) => void) {
    this.listeners.set(name, listener);
  }
  close() {
    this.readyState = 2;
  }
  ready(position: number) {
    this.readyState = 1;
    this.listeners.get("ready")!({ data: JSON.stringify({ position }) });
  }
  /** The connection dropped: the browser opens it again itself. */
  drop() {
    this.readyState = 0;
    this.listeners.get("error")!({});
  }
  /** The answer wasn't a stream: the browser is done. */
  refuse() {
    this.readyState = 2;
    this.listeners.get("error")!({});
  }
}

let answer: () => Response;
let asked: { url: string; signal: AbortSignal }[] = [];
let refreshes = 0;
let expirations = 0;
let stop = () => {};

const start = () => {
  stop = startPreviewBridge({ position: 10, refresh: () => void refreshes++, onExpired: () => void expirations++, debounceMs: 10, EventSource: FakeSource as unknown as typeof EventSource });
  return FakeSource.opened[0]!;
};
const last = () => FakeSource.opened.at(-1)!;
const status = (code: number) => () => new Response("", { status: code });
/** Lets the bridge hear the address's answer, without time passing. */
const answered = () => vi.advanceTimersByTimeAsync(0);

beforeEach(() => {
  vi.useFakeTimers();
  sessionStorage.clear();
  FakeSource.opened = [];
  asked = [];
  refreshes = expirations = 0;
  answer = status(502);
  vi.stubGlobal("fetch", async (url: string, init: RequestInit) => {
    asked.push({ url, signal: init.signal! });
    return answer();
  });
});

afterEach(() => {
  stop();
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

it("opens a new stream after an outage, and shows what was saved meanwhile", async () => {
  const first = start();
  first.ready(10);
  first.drop();
  await vi.advanceTimersByTimeAsync(60_000);
  expect([asked.length, FakeSource.opened.length]).toEqual([0, 1]);
  first.refuse();
  await vi.advanceTimersByTimeAsync(2000);
  expect(FakeSource.opened).toHaveLength(2);
  expect(last().url).toBe(first.url);
  last().ready(11);
  await vi.advanceTimersByTimeAsync(1000);
  expect(refreshes).toBe(1);
});

it("waits longer each time while the CMS is away, up to 30 seconds, and starts over once it was back", async () => {
  start().ready(10);
  const waits: number[] = [];
  const fail = async () => {
    const before = FakeSource.opened.length;
    last().refuse();
    await answered();
    let waited = 0;
    while (FakeSource.opened.length === before) {
      await vi.advanceTimersByTimeAsync(1000);
      waited += 1000;
    }
    waits.push(waited);
  };
  for (let i = 0; i < 7; i++) await fail();
  expect(waits).toEqual([2000, 4000, 8000, 16_000, 30_000, 30_000, 30_000]);
  last().ready(10);
  await fail();
  expect(waits.at(-1)).toBe(2000);
});

it.each([
  ["nothing answers", () => { throw new TypeError("Failed to fetch"); }],
  ["too many streams", status(429)],
  ["it is back already", () => new Response("event: ready\n\n", { headers: { "Content-Type": "text/event-stream; charset=utf-8" } })],
])("tries again on a page whose stream never started when %s", async (_, given) => {
  answer = given;
  start().refuse();
  await vi.advanceTimersByTimeAsync(2000);
  expect(FakeSource.opened).toHaveLength(2);
  // The question doesn't hold a stream open.
  expect(asked[0]!.signal.aborted).toBe(true);
});

it("ends preview, and tries no more, when the token stopped working meanwhile", async () => {
  answer = status(401);
  const source = start();
  source.ready(10);
  source.refuse();
  await vi.advanceTimersByTimeAsync(600_000);
  expect([expirations, FakeSource.opened.length, asked.length]).toEqual([1, 1, 1]);
});

it.each([
  ["401", status(401)],
  ["404", status(404)],
  ["a page", () => new Response("<!doctype html>", { headers: { "Content-Type": "text/html" } })],
])("stops where there is no preview: %s before any stream started", async (_, given) => {
  answer = given;
  start().refuse();
  await vi.advanceTimersByTimeAsync(600_000);
  expect([expirations, FakeSource.opened.length, asked.length]).toEqual([0, 1, 1]);
});

it("takes a 404 as an outage once a stream had started", async () => {
  answer = status(404);
  start().ready(10);
  last().refuse();
  await vi.advanceTimersByTimeAsync(2000);
  expect(FakeSource.opened).toHaveLength(2);
});

it("opens nothing after it was stopped, while asking or while waiting", async () => {
  start().refuse();
  stop();
  await vi.advanceTimersByTimeAsync(600_000);
  expect(FakeSource.opened).toHaveLength(1);
  FakeSource.opened = [];
  start().refuse();
  await answered();
  stop();
  await vi.advanceTimersByTimeAsync(600_000);
  expect(FakeSource.opened).toHaveLength(1);
});
