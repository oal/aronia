// Pictures of pages on the changeset's page (M24-C, docs/spec/13-admin.md#comparing-on-the-pages-m24): static frames (no
// stream, no overlay), loaded only on screen and at most three pairs at once, each pair a link to the compare route.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { act, cleanup, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { FakeAdmin, fakeHost, servicesFor, testQueryClient, type Handler } from "../testing/fakeHost.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { PagePictures, PictureBudget, PictureBudgetProvider, PicturesNote } from "../src/pages/changeset/PagePictures.js";
import { PREVIEW_SUPPORT, supportKey } from "../src/editor/preview/support.js";

const PREVIEW = "https://www.example.com/__aronia/preview?path=/#token={token}";
const CHANGESET = "0195f3b0-0000-7000-8000-00000000c001";

const tokens: Handler = (call) =>
  call.path.startsWith("/api/authoring/v1/preview-tokens")
    ? { status: 201, body: { token: { id: "t1", kind: "preview", site: "main", expiresAt: new Date(Date.now() + 900_000).toISOString() }, secret: `arp_${(call.body as { published?: boolean; versions?: { side: string } }).versions?.side ?? "x"}` } }
    : undefined;

/** An IntersectionObserver that says every element it observes is on screen (happy-dom has no layout). */
class OnScreen {
  constructor(private readonly callback: IntersectionObserverCallback) {}
  observe(element: Element) {
    this.callback([{ isIntersecting: true, target: element } as IntersectionObserverEntry], this as unknown as IntersectionObserver);
  }
  disconnect() {}
  unobserve() {}
  takeRecords() {
    return [];
  }
}

beforeEach(() => {
  vi.stubGlobal("IntersectionObserver", OnScreen);
  // The site's overlay is known to keep frames apart; `the probe` below starts from nothing known.
  PREVIEW_SUPPORT.set(supportKey(PREVIEW, "main"), "compares");
});
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  PREVIEW_SUPPORT.clear();
});

describe("PictureBudget", () => {
  it("lets the first pairs on screen load, in the page's order, and gives a place up when a pair leaves", () => {
    const parent = document.createElement("div");
    const els = Array.from({ length: 5 }, () => parent.appendChild(document.createElement("div")));
    const budget = new PictureBudget(3);
    let heard = 0;
    budget.subscribe(() => heard++);
    // Seen in another order than the page's.
    for (const i of [4, 2, 0, 3, 1]) budget.set(`p${i}`, els[i]!);
    expect([...budget.live].sort()).toEqual(["p0", "p1", "p2"]);
    budget.set("p0", null);
    expect([...budget.live].sort()).toEqual(["p1", "p2", "p3"]);
    const before = heard;
    budget.set("p4", null);
    expect(heard).toBe(before);
  });
});

describe("the pictures", () => {
  function show(count: number) {
    const host = fakeHost(tokens);
    return render(
      <FakeAdmin services={servicesFor(host, { previewUrl: PREVIEW })} queries={testQueryClient()}>
        <StoryRouter path={`/changesets/${CHANGESET}`}>
          <PictureBudgetProvider>
            <PicturesNote />
            {Array.from({ length: count }, (_, i) => (
              <PagePictures key={i} changeset={CHANGESET} entry={`e${i}`} title={`Entry ${i}`} published place={{ site: "main", locale: "en", before: `/before-${i}`, after: i === 0 ? null : `/after-${i}` }} />
            ))}
          </PictureBudgetProvider>
        </StoryRouter>
      </FakeAdmin>,
    );
  }

  it("loads static frames for at most three pairs, each side on its own slot and version overlay", async () => {
    const { container } = show(5);
    await waitFor(() => expect(container.querySelectorAll('[data-testid="page-picture-before"]')).toHaveLength(3));
    expect(container.querySelectorAll('[data-testid="page-pictures"][data-live]')).toHaveLength(3);
    const before = container.querySelector('[data-testid="page-picture-before"]') as HTMLIFrameElement;
    expect(before.src).toContain("static=1");
    expect(before.src).toContain("token=arp_before");
    expect(before.src).toMatch(/slot=[A-Za-z0-9]{12}b(&|$)/);
    // The admin's origin, so its overlay says once that it is there (and whether it keeps frames apart).
    expect(before.src).toContain(`admin=${encodeURIComponent(window.location.origin)}`);
    expect(new URL(before.src).searchParams.get("path")).toBe("/before-0");
    // The first entry has no page after it: that side says so, without a frame.
    expect(container.querySelectorAll('[data-testid="page-picture-after"]')).toHaveLength(2);
    expect(screen.getAllByText("No page here")).toHaveLength(1);
    const after = container.querySelector('[data-testid="page-picture-after"]') as HTMLIFrameElement;
    expect(after.src).toContain("token=arp_after");
    expect(after.src).toMatch(/slot=[A-Za-z0-9]{12}a(&|$)/);
    // The pair opens the compare route at its entry.
    const link = screen.getByRole("link", { name: /^Compare Entry 1 on its page, \/after-1 Before/ });
    expect(link.getAttribute("href")).toBe(`/admin/changesets/${CHANGESET}/compare?entry=e1`);
  });

  it("shows nothing for an entry without a page on either side", () => {
    const host = fakeHost(tokens);
    const { container } = render(
      <FakeAdmin services={servicesFor(host, { previewUrl: PREVIEW })} queries={testQueryClient()}>
        <StoryRouter>
          <PictureBudgetProvider>
            <PagePictures changeset={CHANGESET} entry="e" title="Entry" published place={null} />
          </PictureBudgetProvider>
        </StoryRouter>
      </FakeAdmin>,
    );
    expect(container.querySelector('[data-testid="page-pictures"]')).toBeNull();
  });

  it("pictures each page at its own site's preview address, and none on a site without one here", async () => {
    const EVENTS = "https://events.example.org/__aronia/preview?path=/#token={token}";
    PREVIEW_SUPPORT.set(supportKey(EVENTS, "events"), "compares");
    const site = (id: string, preview: string | null) => ({ id, locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, preview });
    const host = fakeHost((call) => (call.path === "/api/authoring/v1/sites" ? { status: 200, body: { items: [site("main", PREVIEW), site("events", EVENTS), site("docs", null)] } } : tokens(call)));
    const { container } = render(
      <FakeAdmin services={servicesFor(host)} queries={testQueryClient()}>
        <StoryRouter>
          <PictureBudgetProvider>
            <PagePictures changeset={CHANGESET} entry="a" title="Agenda" published place={{ site: "events", locale: "en", before: "/agenda", after: "/agenda" }} />
            <PagePictures changeset={CHANGESET} entry="d" title="Start" published place={{ site: "docs", locale: "en", before: "/start", after: "/start" }} />
          </PictureBudgetProvider>
        </StoryRouter>
      </FakeAdmin>,
    );
    await waitFor(() => expect(container.querySelectorAll("iframe.page-picture-frame")).toHaveLength(2));
    for (const frame of container.querySelectorAll<HTMLIFrameElement>("iframe.page-picture-frame")) expect(new URL(frame.src).origin).toBe("https://events.example.org");
    expect(container.querySelectorAll('[data-testid="page-pictures"]')).toHaveLength(1);
    expect(host.calls.filter((c) => c.path.startsWith("/api/authoring/v1/preview-tokens")).every((c) => (c.body as { site: string }).site === "events")).toBe(true);
  });

  it("pictures the page that shows an entry without one of its own, labelled with its title", async () => {
    const host = fakeHost(tokens);
    const { container } = render(
      <FakeAdmin services={servicesFor(host, { previewUrl: PREVIEW })} queries={testQueryClient()}>
        <StoryRouter>
          <PictureBudgetProvider>
            <PagePictures changeset={CHANGESET} entry="author" title="Ada" published place={null} shownOn={{ entry: "home", title: "Home", site: "main", locale: "en", path: "/en" }} />
          </PictureBudgetProvider>
        </StoryRouter>
      </FakeAdmin>,
    );
    expect((await screen.findByTestId("pictures-shown-on")).textContent).toBe("Shown on: Home");
    await waitFor(() => expect(container.querySelectorAll("iframe.page-picture-frame")).toHaveLength(2));
    for (const frame of container.querySelectorAll<HTMLIFrameElement>("iframe.page-picture-frame")) expect(new URL(frame.src).searchParams.get("path")).toBe("/en");
    // An open changeset's entry whose own place reads as none: the same page, before as published and after in the changeset.
    cleanup();
    const open = fakeHost((call) => (call.path.startsWith("/api/authoring/v1/entries/author") ? { status: 200, body: { id: "author", locale: null, sys: { site: "main", url: null, status: "published" } } } : tokens(call)));
    const { container: second } = render(
      <FakeAdmin services={servicesFor(open, { previewUrl: PREVIEW })} queries={testQueryClient()}>
        <StoryRouter>
          <PictureBudgetProvider>
            <PagePictures changeset={CHANGESET} entry="author" title="Ada" published={false} shownOn={{ entry: "home", title: null, site: "main", locale: "en", path: "/en" }} />
          </PictureBudgetProvider>
        </StoryRouter>
      </FakeAdmin>,
    );
    expect((await screen.findByTestId("pictures-shown-on")).textContent).toBe("Shown on: Untitled");
    await waitFor(() => expect(second.querySelectorAll("iframe.page-picture-frame")).toHaveLength(2));
    const kinds = open.calls.filter((c) => c.path.startsWith("/api/authoring/v1/preview-tokens")).map((c) => c.body as { published?: boolean; changesets?: string[] });
    expect(kinds.some((k) => k.published === true)).toBe(true);
    expect(kinds.some((k) => k.changesets?.includes(CHANGESET))).toBe(true);
  });

  describe("the probe", () => {
    beforeEach(() => PREVIEW_SUPPORT.clear());
    const frames = (container: HTMLElement) => [...container.querySelectorAll<HTMLIFrameElement>("iframe.page-picture-frame")];
    /** The site's overlay in a frame says it is ready, with these features. */
    function say(frame: HTMLIFrameElement, features: string[]) {
      const site = { postMessage: vi.fn() };
      Object.defineProperty(frame, "contentWindow", { configurable: true, get: () => site });
      act(() => void window.dispatchEvent(new MessageEvent("message", { data: { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/", features }, origin: "https://www.example.com", source: site as unknown as Window })));
    }

    it("loads one frame of the site until its overlay says it keeps frames apart, then the rest", async () => {
      const { container } = show(3);
      await waitFor(() => expect(frames(container)).toHaveLength(1));
      const probe = frames(container)[0]!;
      expect(probe.dataset["testid"]).toBe("page-picture-before");
      expect(new URL(probe.src).searchParams.get("path")).toBe("/before-0");
      say(probe, ["compare", "static"]);
      // Three pairs, the first without a page after it.
      await waitFor(() => expect(frames(container)).toHaveLength(5));
      expect(screen.queryByTestId("pictures-older")).toBeNull();
    });

    it("gives the pictures up for a note where the overlay is older", async () => {
      const { container } = show(3);
      await waitFor(() => expect(frames(container)).toHaveLength(1));
      say(frames(container)[0]!, ["stega", "patch", "edit", "point"]);
      expect(await screen.findByTestId("pictures-older")).toBeTruthy();
      expect(frames(container)).toHaveLength(0);
      expect(container.querySelector('[data-testid="page-pictures"]')).toBeNull();
    });
  });
});
