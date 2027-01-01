// A page whose script can't be loaded (docs/spec/13-admin.md#pages-that-load-when-opened): a tab left open across an
// upgrade, whose old files are gone, and a host that doesn't answer.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { Component, Suspense, type ReactNode } from "react";
import { type Mock, afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { assistantConfig, assistantHost } from "../testing/assistantFixtures.js";
import { holdReload, lazyPage, PAGE_PENDING_MS, PageLoadError } from "../src/lazyPage.js";
import { axeViolations, fakeHost, renderAt, sizeWindow } from "./harness.js";

vi.mock("../src/pages/People.js", () => {
  throw new TypeError("Failed to fetch dynamically imported module");
});

const page = (build: string) => `<!doctype html><meta name="aronia-config" content="{}" /><script type="module" crossorigin src="/admin/static/index-${build}.js"></script>`;
const serves = (build: string) => vi.fn(async () => new Response(page(build)));

let reload: Mock<() => void>;

/** Tells what its children threw, and shows nothing in their place. */
class ErrorBoundary extends Component<{ onError: (error: unknown) => void; children: ReactNode }, { failed: boolean }> {
  override state = { failed: false };
  static getDerivedStateFromError() {
    return { failed: true };
  }
  override componentDidCatch(error: unknown) {
    this.props.onError(error);
  }
  override render() {
    return this.state.failed ? null : this.props.children;
  }
}

/** The build this tab runs, as its page names it. */
function runs(build: string) {
  document.querySelector("script")?.remove();
  // As text it is named and never fetched.
  document.head.insertAdjacentHTML("beforeend", `<script type="module" src="/admin/static/index-${build}.js"></script>`);
}

beforeEach(() => {
  reload = vi.fn<() => void>();
  vi.spyOn(window.location, "reload").mockImplementation(reload);
  runs("old");
});
// The panel stands open beside the page.
beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  document.querySelector("script")?.remove();
  sessionStorage.clear();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

/** Opens a page whose script is gone; what came of it: the error, or nothing while the reload is on its way. */
async function open(load: () => Promise<never> = () => Promise.reject(new TypeError("Importing a module script failed."))): Promise<unknown> {
  let error: unknown = null;
  const Page = lazyPage(load);
  vi.spyOn(console, "error").mockImplementation(() => undefined);
  const { unmount } = render(
    <ErrorBoundary onError={(e) => (error = e)}>
      <Suspense fallback="Loading">
        <Page />
      </Suspense>
    </ErrorBoundary>,
  );
  const reloads = reload.mock.calls.length;
  await waitFor(() => expect(error !== null || reload.mock.calls.length > reloads).toBe(true));
  unmount();
  return error;
}

describe("a page whose script is gone", () => {
  it("reloads when the host serves another build, once for each build", async () => {
    vi.stubGlobal("fetch", serves("new"));
    expect(await open()).toBeNull();
    expect(reload).toHaveBeenCalledTimes(1);
    // The reload came back to the old build (hosts of both versions answer): it says so rather than going round.
    expect(await open()).toBeInstanceOf(PageLoadError);
    expect(reload).toHaveBeenCalledTimes(1);
    // The next upgrade, in the same tab.
    runs("new");
    vi.stubGlobal("fetch", serves("newer"));
    expect(await open()).toBeNull();
    expect(reload).toHaveBeenCalledTimes(2);
  });

  it.each([
    ["the host serves the build the tab runs", serves("old")],
    ["the host can't be reached", vi.fn(async () => Promise.reject(new TypeError("Failed to fetch")))],
    ["the host is starting", vi.fn(async () => new Response("Starting", { status: 503 }))],
    ["a proxy answers with a page of its own", vi.fn(async () => new Response("<!doctype html>Down for maintenance"))],
  ])("doesn't reload when %s", async (_, answer) => {
    vi.stubGlobal("fetch", answer);
    expect(await open()).toBeInstanceOf(PageLoadError);
    expect(reload).not.toHaveBeenCalled();
    // Nothing was used up: the upgrade that comes after still reloads.
    vi.stubGlobal("fetch", serves("new"));
    expect(await open()).toBeNull();
    expect(reload).toHaveBeenCalledTimes(1);
  });

  it("doesn't reload while something would be lost, nor under a person who went on to another page", async () => {
    vi.stubGlobal("fetch", serves("new"));
    const release = holdReload();
    expect(await open()).toBeInstanceOf(PageLoadError);
    release();
    const before = window.location.href;
    vi.stubGlobal("fetch", vi.fn(async () => {
      window.history.replaceState(null, "", "/admin/entries/elsewhere");
      return new Response(page("new"));
    }));
    expect(await open()).toBeInstanceOf(PageLoadError);
    window.history.replaceState(null, "", before);
    // Gone on while the script itself was awaited.
    vi.stubGlobal("fetch", serves("new"));
    const slow = async () => {
      window.history.replaceState(null, "", "/admin/entries/elsewhere");
      throw new TypeError("Importing a module script failed.");
    };
    expect(await open(slow)).toBeInstanceOf(PageLoadError);
    window.history.replaceState(null, "", before);
    expect(reload).not.toHaveBeenCalled();
  });

  it("says so in the page's place, with a button that reloads", async () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    vi.stubGlobal("fetch", serves("old"));
    renderAt("/admin/people", fakeHost(assistantHost()));
    const notice = await screen.findByTestId("page-not-loaded");
    expect(notice.textContent).toContain("Couldn't load this page");
    // The frame stays around it, so the rest of the admin is a click away.
    expect(notice.closest("main")).not.toBeNull();
    expect(await axeViolations()).toEqual([]);
    expect(reload).not.toHaveBeenCalled();
    fireEvent.click(within(notice).getByRole("button", { name: "Reload" }));
    expect(reload).toHaveBeenCalledTimes(1);
  });

  it("doesn't reload under text that hasn't been sent to the assistant", async () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    vi.stubGlobal("fetch", serves("new"));
    const { router } = renderAt("/admin/", fakeHost(assistantHost()), { assistant: assistantConfig });
    fireEvent.click(await screen.findByTestId("panel-tab-assistant"));
    fireEvent.change(await screen.findByTestId("assistant-box"), { target: { value: "Shorten the introduction" } });
    act(() => void router.navigate({ to: "/people" }));
    await screen.findByTestId("page-not-loaded");
    expect(reload).not.toHaveBeenCalled();
    expect(screen.getByTestId<HTMLTextAreaElement>("assistant-box").value).toBe("Shorten the introduction");
  });
});

describe("a page that loads on first use", () => {
  const flush = async (times = 3) => {
    for (let i = 0; i < times; i++) {
      await act(async () => {
        await Promise.resolve();
      });
    }
  };

  it("shows a page whose script arrives quickly without waiting for a timer or a Suspense fallback", async () => {
    vi.useFakeTimers();
    try {
      let release!: () => void;
      const script = new Promise<void>((resolve) => (release = resolve));
      const Page = lazyPage(async () => {
        await script;
        return { default: () => <h1>Opened</h1> };
      });
      render(
        <Suspense fallback={<p>Waiting</p>}>
          <Page />
        </Suspense>,
      );
      // Nothing is shown yet, and no fallback was committed (so React's 300 ms fallback throttle never starts).
      expect(screen.queryByText("Waiting")).toBeNull();
      release();
      await flush();
      expect(screen.getByRole("heading", { level: 1, name: "Opened" })).toBeTruthy();
      expect(screen.queryByText("Waiting")).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it("shows the fallback after PAGE_PENDING_MS when the script is slow, and the page when it arrives", async () => {
    vi.useFakeTimers();
    try {
      let release!: () => void;
      const script = new Promise<void>((resolve) => (release = resolve));
      const Page = lazyPage(
        async () => {
          await script;
          return { default: () => <h1>Opened</h1> };
        },
        () => <p>Still loading</p>,
      );
      render(<Page />);
      expect(screen.queryByText("Still loading")).toBeNull();
      act(() => {
        vi.advanceTimersByTime(PAGE_PENDING_MS - 1);
      });
      expect(screen.queryByText("Still loading")).toBeNull();
      act(() => {
        vi.advanceTimersByTime(1);
      });
      expect(screen.getByText("Still loading")).toBeTruthy();
      release();
      await flush();
      expect(screen.getByRole("heading", { level: 1, name: "Opened" })).toBeTruthy();
      expect(screen.queryByText("Still loading")).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it("warms the script without the upgrade check, and a failed warm is tried again on preload", async () => {
    const fetch = vi.fn();
    vi.stubGlobal("fetch", fetch);
    let tries = 0;
    const Page = lazyPage(async () => {
      tries++;
      if (tries === 1) throw new TypeError("Importing a module script failed.");
      return { default: () => <h1>Opened</h1> };
    });
    Page.warm();
    await flush();
    expect(tries).toBe(1);
    expect(fetch).not.toHaveBeenCalled();
    expect(reload).not.toHaveBeenCalled();
    // A pointer moving on the link again doesn't ask the missing script over and over.
    Page.warm();
    await flush();
    expect(tries).toBe(1);
    await Page.preload();
    expect(tries).toBe(2);
    expect(fetch).not.toHaveBeenCalled();
    expect(reload).not.toHaveBeenCalled();
    render(<Page />);
    expect(screen.getByRole("heading", { level: 1, name: "Opened" })).toBeTruthy();
  });

  it("preload rejects with PageLoadError when the host still serves this build", async () => {
    vi.stubGlobal("fetch", serves("old"));
    const Page = lazyPage(() => Promise.reject(new TypeError("Importing a module script failed.")));
    await expect(Page.preload()).rejects.toBeInstanceOf(PageLoadError);
    expect(reload).not.toHaveBeenCalled();
  });
});
