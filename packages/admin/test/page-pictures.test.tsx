// Pictures of pages on the changeset's page (M24-C, docs/spec/13-admin.md#comparing-on-the-pages-m24): static frames (no
// stream, no overlay), loaded only on screen and at most three pairs at once, each pair a link to the compare route.
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { FakeAdmin, fakeHost, servicesFor, testQueryClient, type Handler } from "../testing/fakeHost.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { PagePictures, PictureBudget, PictureBudgetProvider } from "../src/pages/changeset/PagePictures.js";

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

beforeEach(() => vi.stubGlobal("IntersectionObserver", OnScreen));
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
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
    expect(before.src).toMatch(/slot=[A-Za-z0-9]+pb(&|$)/);
    expect(before.src).not.toContain("admin=");
    expect(new URL(before.src).searchParams.get("path")).toBe("/before-0");
    // The first entry has no page after it: that side says so, without a frame.
    expect(container.querySelectorAll('[data-testid="page-picture-after"]')).toHaveLength(2);
    expect(screen.getAllByText("No page here")).toHaveLength(1);
    const after = container.querySelector('[data-testid="page-picture-after"]') as HTMLIFrameElement;
    expect(after.src).toContain("token=arp_after");
    expect(after.src).toMatch(/slot=[A-Za-z0-9]+pa(&|$)/);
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
});
