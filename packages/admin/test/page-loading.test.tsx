// A page's script is loaded before the router changes the page (13, Pages that load when opened): a fast script never
// shows a loading state or waits on React's 300 ms fallback throttle; a slow line shows loading after PAGE_PENDING_MS;
// and a pointer warms the script without running the upgrade check.
import { act, cleanup, fireEvent, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { PAGE_PENDING_MS } from "../src/lazyPage.js";
import { formIds, formsHost } from "../testing/formsFixtures.js";
import { redirectsHost } from "../testing/redirectFixtures.js";
import { fakeHost, renderAt, sizeWindow } from "./harness.js";

const slow = vi.hoisted(() => {
  let release!: () => void;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  const state = { imports: 0 };
  return { gate, state, release: () => release() };
});

const fast = vi.hoisted(() => {
  let release!: () => void;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  const state = { imports: 0 };
  return { gate, state, release: () => release() };
});

const direct = vi.hoisted(() => {
  let release!: () => void;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  const state = { imports: 0 };
  return { gate, state, release: () => release() };
});

const redirects = vi.hoisted(() => {
  let release!: () => void;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  const state = { imports: 0 };
  return { gate, state, release: () => release() };
});

vi.mock("../src/pages/forms/FormsList.js", async () => {
  slow.state.imports++;
  await slow.gate;
  const { createElement } = await import("react");
  return { FormsListPage: () => createElement("h1", null, "Slow forms") };
});

vi.mock("../src/pages/forms/FormPage.js", async () => {
  fast.state.imports++;
  await fast.gate;
  const { createElement } = await import("react");
  const { Outlet } = await import("@tanstack/react-router");
  return {
    FormLayout: () => createElement(Outlet),
    FormInboxTab: () => createElement("h1", null, "Fast form"),
    FormSpamTab: () => null,
    FormRecipientsTab: () => null,
  };
});

vi.mock("../src/pages/assets/AssetLibrary.js", async () => {
  direct.state.imports++;
  await direct.gate;
  const { createElement } = await import("react");
  return { AssetLibraryPage: () => createElement("h1", null, "Direct assets") };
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

async function flush(times = 5) {
  for (let i = 0; i < times; i++) {
    await act(async () => {
      await Promise.resolve();
    });
  }
}

describe("opening a page that loads on first use", () => {
  it("warms the script on pointer, keeps the page until it is there, shows loading only after the limit, then shows the page", async () => {
    renderAt("/admin/changesets", fakeHost(formsHost()));
    await screen.findByRole("heading", { level: 1, name: "Requests" });
    const link = screen.getByRole("link", { name: "Forms" });
    expect(slow.state.imports).toBe(0);
    vi.useFakeTimers();
    fireEvent.mouseOver(link);
    await flush();
    expect(slow.state.imports).toBe(1);
    expect(screen.getByRole("heading", { level: 1, name: "Requests" })).toBeTruthy();
    expect(screen.queryByText("Loading…")).toBeNull();

    fireEvent.click(link);
    await flush();
    act(() => {
      vi.advanceTimersByTime(PAGE_PENDING_MS - 1);
    });
    await flush();
    // The page before stays while the script is on its way and the limit isn't reached.
    expect(screen.getByRole("heading", { level: 1, name: "Requests" })).toBeTruthy();
    expect(screen.queryByText("Loading…")).toBeNull();

    act(() => {
      vi.advanceTimersByTime(1);
    });
    await flush();
    expect(screen.getByText("Loading…")).toBeTruthy();

    slow.release();
    await flush(10);
    const heading = screen.getByRole("heading", { level: 1, name: "Slow forms" });
    expect(heading).toBeTruthy();
    expect(screen.queryByText("Loading…")).toBeNull();
    expect(document.activeElement).toBe(heading);
  });

  it("shows a fast page on a programmatic navigation without waiting for timers, and focuses its heading", async () => {
    const { router } = renderAt("/admin/changesets", fakeHost(formsHost()));
    await screen.findByRole("heading", { level: 1, name: "Requests" });
    vi.useFakeTimers();
    act(() => {
      void router.navigate({ to: "/forms/$form", params: { form: formIds.contact }, search: {} });
    });
    await flush();
    expect(fast.state.imports).toBe(1);
    expect(screen.getByRole("heading", { level: 1, name: "Requests" })).toBeTruthy();
    expect(screen.queryByText("Loading…")).toBeNull();

    fast.release();
    await flush(10);
    const heading = screen.getByRole("heading", { level: 1, name: "Fast form" });
    expect(heading).toBeTruthy();
    expect(screen.queryByText("Loading…")).toBeNull();
    // No timer ran: the page did not wait out Suspense's fallback delay.
    expect(document.activeElement).toBe(heading);
  });

  it("loads a page opened at its address before showing it, without waiting for timers", async () => {
    vi.useFakeTimers();
    renderAt("/admin/assets", fakeHost(formsHost()));
    await flush(10);
    expect(direct.state.imports).toBe(1);
    expect(screen.queryByRole("heading", { level: 1, name: "Direct assets" })).toBeNull();
    expect(screen.queryByText("Loading…")).toBeNull();
    direct.release();
    await flush(10);
    expect(screen.getByRole("heading", { level: 1, name: "Direct assets" })).toBeTruthy();
  });

  it("doesn't load the redirects view for a non-redirect type opened at its address", async () => {
    renderAt("/admin/content/types/article", fakeHost(redirectsHost()));
    await screen.findByRole("heading", { level: 1, name: "Article" });
    expect(redirects.state.imports).toBe(0);
  });

  it("doesn't load the redirects view when a known model opens a non-redirect type", async () => {
    const { router } = renderAt("/admin/content", fakeHost(redirectsHost()));
    await screen.findByRole("link", { name: "Redirect" });
    act(() => {
      void router.navigate({ to: "/content/types/$type", params: { type: "article" }, search: {} });
    });
    await screen.findByRole("heading", { level: 1, name: "Article" });
    expect(redirects.state.imports).toBe(0);
  });

  it("warms and preloads the redirects view, keeps the page until its script is there, shows loading at the limit and focuses its heading", async () => {
    renderAt("/admin/content", fakeHost(redirectsHost()));
    const link = await screen.findByRole("link", { name: "Redirect" });
    expect(redirects.state.imports).toBe(0);
    vi.useFakeTimers();
    fireEvent.pointerOver(link);
    await flush();
    expect(redirects.state.imports).toBe(1);
    const before = screen.getByRole("heading", { level: 1 });
    fireEvent.click(link);
    await flush();
    act(() => {
      vi.advanceTimersByTime(PAGE_PENDING_MS - 1);
    });
    await flush();
    // The page before stays while the redirects script is on its way and the limit isn't reached.
    expect(screen.getByRole("heading", { level: 1 })).toBe(before);
    expect(screen.queryByText("Loading…")).toBeNull();

    act(() => {
      vi.advanceTimersByTime(1);
    });
    await flush();
    expect(screen.getByText("Loading…")).toBeTruthy();

    redirects.release();
    await flush(10);
    const heading = screen.getByRole("heading", { level: 1, name: "Slow redirects" });
    expect(heading).toBeTruthy();
    expect(screen.queryByText("Loading…")).toBeNull();
    expect(document.activeElement).toBe(heading);
  });
});
