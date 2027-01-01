// A cold direct URL to a redirects type loads the redirects view before showing it (13, Pages that load when opened),
// while the page before opening stays until the loading limit.
import { act, cleanup, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { PAGE_PENDING_MS } from "../src/lazyPage.js";
import { redirectsHost } from "../testing/redirectFixtures.js";
import { fakeHost, renderAt, sizeWindow } from "./harness.js";

const redirects = vi.hoisted(() => {
  let release!: () => void;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  const state = { imports: 0 };
  return { gate, state, release: () => release() };
});

vi.mock("../src/pages/content/Redirects.js", async () => {
  redirects.state.imports++;
  await redirects.gate;
  const { createElement } = await import("react");
  return { Redirects: () => createElement("h1", null, "Slow redirects") };
});

beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  vi.useRealTimers();
  sessionStorage.clear();
  localStorage.clear();
});

async function flush(times = 10) {
  for (let i = 0; i < times; i++) {
    await act(async () => {
      await Promise.resolve();
    });
  }
}

describe("a redirects type opened at its address", () => {
  it("preloads the redirects view, keeps the loading limit and shows the page", async () => {
    vi.useFakeTimers();
    renderAt("/admin/content/types/redirect", fakeHost(redirectsHost()));
    await flush();
    expect(redirects.state.imports).toBe(1);
    expect(screen.queryByRole("heading", { level: 1, name: "Slow redirects" })).toBeNull();
    expect(screen.queryByText("Loading…")).toBeNull();

    act(() => {
      vi.advanceTimersByTime(PAGE_PENDING_MS - 1);
    });
    await flush();
    expect(screen.queryByText("Loading…")).toBeNull();

    act(() => {
      vi.advanceTimersByTime(1);
    });
    await flush();
    expect(screen.getByText("Loading…")).toBeTruthy();

    redirects.release();
    await flush();
    expect(screen.getByRole("heading", { level: 1, name: "Slow redirects" })).toBeTruthy();
    expect(screen.queryByText("Loading…")).toBeNull();
  });
});
