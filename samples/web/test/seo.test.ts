import { beforeEach, describe, expect, it, vi } from "vitest";

// /sitemap.xml and /robots.txt outside Start, through the real client over a CMS that answers from here.
const cms = vi.hoisted(() => {
  const state = { origin: "https://www.example.com" as string | null, fails: false };
  globalThis.fetch = async (input) => {
    if (state.fails) return new Response(null, { status: 503 });
    const { pathname } = new URL(input instanceof Request ? input.url : input);
    const meta = { cacheTags: [`${pathname}`] };
    if (/\/sites\/docs$/.test(pathname)) {
      return Response.json({ id: "docs", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: state.origin, origins: state.origin === null ? {} : { en: state.origin }, indexable: true, meta });
    }
    return Response.json({ items: [{ id: "a", locale: "en", path: "/guide", lastModified: "2026-01-01T00:00:00Z", alternates: { en: "/guide" } }], next: null, meta });
  };
  return state;
});
vi.mock("@aronia-cms/tanstack-start/server", () => ({ clientForRequest: async (client: { forSite: (site: string) => unknown }) => client.forSite("docs") }));

import { robotsResponse, sitemapResponse } from "../src/server/seo";

describe.each([["the sitemap", sitemapResponse], ["robots.txt", robotsResponse]])("%s", (_, answer) => {
  // A new origin per test: the client keeps the site a minute.
  beforeEach(() => vi.useFakeTimers({ now: Date.now() + 120_000, toFake: ["Date", "performance"] }));

  it("is kept per host where the site has an origin", async () => {
    cms.origin = "https://docs.example.org";
    const response = await answer(new Request("https://made-up.example.net/x"));
    expect(response.headers.get("Vary")).toBe("Host");
    expect(response.headers.get("Cache-Control")).toContain("s-maxage=3600");
    expect(await response.text()).not.toContain("made-up.example.net");
  });

  it("is never kept where its URLs are on the host asked for", async () => {
    cms.origin = null;
    const response = await answer(new Request("https://made-up.example.net/x"));
    expect(await response.text()).toContain("https://made-up.example.net/");
    expect(response.headers.get("Cache-Control")).toBe("no-store");
  });
});
