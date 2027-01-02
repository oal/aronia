// The change count an extension's section reads with useChangeCount (docs/spec/13-admin.md#extensions): it rises
// after a change, on the live events that show content or a changeset changed, but not on typing, presence or focus;
// and it keeps going while nothing shows it, without drawing the app's root again.
import { QueryClientProvider, onlineManager, useQuery } from "@tanstack/react-query";
import { act, cleanup, render, screen, waitFor } from "@testing-library/react";
import { Profiler, useRef, useState, type ReactNode } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { AppProvider, AppRoot } from "../src/app.js";
import { refreshAfterChange, useChangeCount } from "../src/components/refresh.js";
import { COLLECT_MS, LISTS_MS, useLiveState } from "../src/live/LiveProvider.js";
import { fakeHost, servicesFor, type Call, type Handler, type Json } from "./harness.js";
import { FakeAdmin, testQueryClient, type TurnStep } from "../testing/fakeHost.js";
import { ids, libraryHost } from "../testing/fixtures.js";

const BASE = "/api/authoring/v1";
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;

interface Feed {
  steps: TurnStep[];
  release: () => void;
}

/** A live stream with its first `ready`, then one gate per event. */
function liveFeed(events: readonly { event: string; data: Json }[]): Feed {
  const gates: (() => void)[] = [];
  const steps: TurnStep[] = [{ event: "ready", id: "1", data: { changed: false } }];
  for (const item of events) {
    let release: () => void = () => undefined;
    const wait = new Promise<void>((resolve) => {
      release = resolve;
    });
    steps.push({ wait }, item);
    gates.push(release);
  }
  steps.push({ wait: new Promise(() => undefined) });
  return {
    steps,
    release: () => {
      const release = gates.shift();
      if (release === undefined) throw new Error("No live event is waiting.");
      release();
    },
  };
}

function hostWithLive(feed: Feed): Handler {
  const base = libraryHost({ twoSites: true });
  return (call) => (pathOf(call) === `${BASE}/live` ? { status: 200, events: feed.steps } : base(call));
}

const change = (type: string, changeset: string | null = null): Json => ({
  id: 5,
  type,
  entry: ids.hours,
  locale: "en",
  changeset,
  fields: [],
  actor: null,
  at: "2026-12-01T10:00:00Z",
});

const presence = (): Json => ({ entry: ids.hours, locale: null, changeset: null, field: null });

function CountProbe(): ReactNode {
  const count = useChangeCount();
  const live = useLiveState();
  return (
    <>
      <output data-testid="count">{count}</output>
      <output data-testid="live">{live}</output>
    </>
  );
}

function renderProbe(host: Handler, live = true) {
  const queries = testQueryClient();
  return {
    queries,
    ...render(
      <FakeAdmin services={servicesFor(fakeHost(host), { live })} queries={queries}>
        <CountProbe />
      </FakeAdmin>,
    ),
  };
}

function WatchedProbe(): ReactNode {
  const count = useChangeCount();
  const live = useLiveState();
  const entries = useRef(0);
  const presenceReads = useRef(0);
  const controlReads = useRef(0);
  const entriesQuery = useQuery({ queryKey: ["entries", "probe"], queryFn: async () => ++entries.current });
  const presenceQuery = useQuery({ queryKey: ["presence", "probe"], queryFn: async () => ++presenceReads.current });
  const controlQuery = useQuery({ queryKey: ["control", "probe"], queryFn: async () => ++controlReads.current, staleTime: 0 });
  return (
    <>
      <output data-testid="count">{count}</output>
      <output data-testid="live">{live}</output>
      <output data-testid="entries">{entriesQuery.data ?? 0}</output>
      <output data-testid="presence-reads">{presenceQuery.data ?? 0}</output>
      <output data-testid="control-reads">{controlQuery.data ?? 0}</output>
    </>
  );
}

beforeEach(() => {
  sessionStorage.clear();
  localStorage.clear();
});

afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
  onlineManager.setOnline(true);
  vi.useRealTimers();
  vi.restoreAllMocks();
});

describe("the change count", () => {
  it("rises after refreshAfterChange and after invalidating content", async () => {
    const { queries } = renderProbe(libraryHost(), false);
    await waitFor(() => expect(screen.getByTestId("count").textContent).toBe(String(queries.getQueryData(["content", "change-count"]))));
    const start = Number(screen.getByTestId("count").textContent);
    await act(async () => {
      await refreshAfterChange(queries, null);
    });
    await waitFor(() => expect(Number(screen.getByTestId("count").textContent)).toBe(start + 1));
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["content"] });
    });
    await waitFor(() => expect(Number(screen.getByTestId("count").textContent)).toBe(start + 2));
  });

  it("rises on the live events entry.published, changeset.approved, reset and ready with changed", async () => {
    const feed = liveFeed([
      { event: "change", data: change("entry.published") },
      { event: "change", data: change("changeset.approved", "0195f3b0-1a2b-7c3d-8e4f-00000000c001") },
      { event: "reset", data: {} },
      { event: "ready", data: { changed: true } },
    ]);
    renderProbe(hostWithLive(feed));
    await waitFor(() => expect(screen.getByTestId("live").textContent).toBe("live"));
    let now = Number(screen.getByTestId("count").textContent);
    for (let i = 0; i < 4; i++) {
      const before = now;
      await act(async () => {
        feed.release();
        await Promise.resolve();
      });
      await waitFor(() => expect(Number(screen.getByTestId("count").textContent)).toBeGreaterThan(before));
      now = Number(screen.getByTestId("count").textContent);
    }
  });

  it("stays on entry.draftSaved past LISTS_MS, presence and coming back to the tab", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "setTimeout", "clearTimeout"], shouldAdvanceTime: true });
    try {
      const feed = liveFeed([
        { event: "change", data: change("entry.draftSaved", "0195f3b0-1a2b-7c3d-8e4f-00000000c001") },
        { event: "presence", data: presence() },
      ]);
      render(
        <FakeAdmin services={servicesFor(fakeHost(hostWithLive(feed)), { live: true })} queries={testQueryClient()}>
          <WatchedProbe />
        </FakeAdmin>,
      );
      await waitFor(() => expect(screen.getByTestId("live").textContent).toBe("live"));
      // `ready` reads presence again, a moment after it comes.
      await waitFor(() => expect(screen.getByTestId("presence-reads").textContent).toBe("2"));
      await waitFor(() => expect(screen.getByTestId("entries").textContent).toBe("1"));
      await waitFor(() => expect(screen.getByTestId("control-reads").textContent).toBe("1"));
      const count = () => Number(screen.getByTestId("count").textContent);
      const before = count();

      await act(async () => {
        feed.release();
        await vi.advanceTimersByTimeAsync(COLLECT_MS + 10);
      });
      expect(count()).toBe(before);
      await act(async () => {
        await vi.advanceTimersByTimeAsync(LISTS_MS + 10);
      });
      await waitFor(() => expect(screen.getByTestId("entries").textContent).toBe("2"));
      expect(count()).toBe(before);

      await act(async () => {
        feed.release();
        await vi.advanceTimersByTimeAsync(COLLECT_MS + 10);
      });
      await waitFor(() => expect(screen.getByTestId("presence-reads").textContent).toBe("3"));
      expect(count()).toBe(before);

      await act(async () => {
        window.dispatchEvent(new Event("visibilitychange"));
        await vi.advanceTimersByTimeAsync(10);
      });
      await waitFor(() => expect(screen.getByTestId("control-reads").textContent).toBe("2"));
      expect(count()).toBe(before);
    } finally {
      vi.useRealTimers();
    }
  });

  it("rises while offline", async () => {
    const queries = testQueryClient();
    render(
      <FakeAdmin services={servicesFor(fakeHost(libraryHost()), { live: false })} queries={queries}>
        <CountProbe />
      </FakeAdmin>,
    );
    await waitFor(() => expect(screen.getByTestId("count").textContent).toBe(String(queries.getQueryData(["content", "change-count"]))));
    const start = Number(screen.getByTestId("count").textContent);
    onlineManager.setOnline(false);
    try {
      await act(async () => {
        await refreshAfterChange(queries, null);
      });
      await waitFor(() => expect(Number(screen.getByTestId("count").textContent)).toBe(start + 1));
    } finally {
      onlineManager.setOnline(true);
    }
  });

  it("has the new number on its first render after a change with nothing showing it", async () => {
    const queries = testQueryClient();
    const seen: string[] = [];
    function FirstShow(): ReactNode {
      const count = useChangeCount();
      if (seen.length === 0) seen.push(String(count));
      return <output data-testid="count">{count}</output>;
    }
    function Closed(): ReactNode {
      const [show, setShow] = useState(false);
      return (
        <>
          <button type="button" data-testid="show" onClick={() => setShow(true)}>
            Show
          </button>
          {show ? <FirstShow /> : null}
        </>
      );
    }
    render(
      <FakeAdmin services={servicesFor(fakeHost(libraryHost()), { live: false })} queries={queries}>
        <Closed />
      </FakeAdmin>,
    );
    await waitFor(() => expect(queries.getQueryData(["content", "change-count"])).toBeDefined());
    const before = queries.getQueryData<number>(["content", "change-count"])!;
    await act(async () => {
      await refreshAfterChange(queries, null);
    });
    expect(queries.getQueryData<number>(["content", "change-count"])).toBe(before + 1);
    await act(async () => {
      screen.getByTestId("show").click();
    });
    expect(seen[0]).toBe(String(before + 1));
    expect(screen.getByTestId("count").textContent).toBe(String(before + 1));
  });

  it("does not draw AppRoot again when the count rises", async () => {
    const queries = testQueryClient();
    const commits: string[] = [];
    render(
      <AppProvider services={servicesFor(fakeHost(libraryHost({ twoSites: true })), { live: false })}>
        <QueryClientProvider client={queries}>
          <Profiler id="app" onRender={(_id, phase) => commits.push(phase)}>
            <AppRoot>
              <div data-testid="static-child" />
            </AppRoot>
          </Profiler>
        </QueryClientProvider>
      </AppProvider>,
    );
    await waitFor(() => expect(queries.getQueryData(["access"])).toBeDefined());
    await waitFor(() => expect(queries.getQueryData(["sites"])).toBeDefined());
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 20));
    });
    const before = commits.length;
    const countBefore = queries.getQueryData<number>(["content", "change-count"])!;
    await act(async () => {
      await refreshAfterChange(queries, null);
    });
    expect(queries.getQueryData<number>(["content", "change-count"])).toBe(countBefore + 1);
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 20));
    });
    expect(commits.length).toBe(before);
  });
});
