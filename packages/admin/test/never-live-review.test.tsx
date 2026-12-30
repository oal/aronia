// The first view of a review for a page that was never on the site (docs/spec/13-admin.md#comparing-on-the-pages-m24): the new
// page alone, also where the page was written in the shared draft and moved into the changeset as approval was asked for.
import { cleanup, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, expect, it } from "vitest";
import { changesets, compareHost, ids } from "../testing/fixtures.js";
import { fakeHost, renderAt, sizeWindow, type Json } from "./harness.js";

beforeEach(() => sizeWindow(1440));
afterEach(() => {
  cleanup();
  sessionStorage.clear();
});

const BASE = "/api/authoring/v1";

function host(neverLive: boolean) {
  const base = compareHost(changesets.newsletter);
  return fakeHost(async (call) => {
    const url = new URL(call.path, "https://cms.example.com");
    if (neverLive && call.method === "GET" && url.pathname === `${BASE}/entries/${ids.gardenTalk}` && !url.searchParams.has("changeset")) {
      return { status: 200, body: { id: ids.gardenTalk, type: "eventPage", locale: "en", sys: { site: "main", version: null, revision: 3, status: "unpublished", title: null, url: null, locales: ["en"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-01T08:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] }, fields: {} } as Json };
    }
    return base(call);
  });
}

const view = () => screen.getByTestId("compare").dataset["view"];

it("is the new page alone where it was never live, though the changeset didn't make it", async () => {
  renderAt(`/admin/changesets/${changesets.newsletter}?entry=${ids.gardenTalk}`, host(true), { previewUrl: "https://preview.example.com/__aronia/preview?path=/#token={token}" });
  await waitFor(() => expect(view()).toBe("page"));
  expect((await screen.findByTestId("compare-new-page")).textContent).toContain("This page is new");
});

it("is before and after for a page that is live", async () => {
  renderAt(`/admin/changesets/${changesets.newsletter}?entry=${ids.gardenTalk}`, host(false), { previewUrl: "https://preview.example.com/__aronia/preview?path=/#token={token}" });
  await waitFor(() => expect(view()).toMatch(/pages|both/));
  expect(screen.queryByTestId("compare-new-page")).toBeNull();
});
