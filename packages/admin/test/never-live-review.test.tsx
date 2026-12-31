// The first view of a review for a page that was never on the site (docs/spec/13-admin.md#comparing-on-the-pages-m24): the new
// page alone, also where the page was written in the shared draft and moved into the changeset as approval was asked for;
// and the page of a translation the request adds, read in that locale.
import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, expect, it } from "vitest";
import { changesets, compareHost, ids } from "../testing/fixtures.js";
import { PREVIEW_SUPPORT, supportKey } from "../src/editor/preview/support.js";
import { fakeHost, renderAt, sizeWindow, type Call, type Handler, type Json } from "./harness.js";

const BASE = "/api/authoring/v1";
const PREVIEW = "https://preview.example.com/__aronia/preview?path=/#token={token}";
const NB_PATH = "/nb/hagekveld-i-april";

beforeEach(() => {
  sizeWindow(1440);
  PREVIEW_SUPPORT.set(supportKey(PREVIEW, "main"), "compares");
});
afterEach(() => {
  cleanup();
  PREVIEW_SUPPORT.clear();
  sessionStorage.clear();
});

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

function gardenEntry(locale: "en" | "nb", inChangeset: boolean): Json {
  const nb = locale === "nb";
  const url = nb ? null : "/garden-talk-in-april";
  return {
    id: ids.gardenTalk,
    type: "eventPage",
    locale,
    sys: {
      site: "main",
      version: null,
      revision: 3,
      status: nb ? (inChangeset ? "changed" : "unpublished") : inChangeset ? "changed" : "published",
      title: nb ? "Hagekveld i april" : "Garden talk in April",
      url: inChangeset ? (nb ? null : url) : url,
      address: inChangeset ? (nb ? NB_PATH : url) : null,
      locales: ["en", "nb"],
      createdAt: "2026-11-01T08:00:00Z",
      updatedAt: "2026-11-01T08:00:00Z",
      publishedAt: nb ? null : "2026-11-01T08:00:00Z",
      firstPublishedAt: nb ? null : "2026-11-01T08:00:00Z",
      parent: ids.home,
      leases: [],
    },
    fields: { title: nb ? "Hagekveld i april" : "Garden talk in April" },
  } as Json;
}

/** A request changing only these parts of Garden talk: `published` says what the published read answers for nb. */
function translationHost(parts: Json[], published: "fallback" | "unpublished" = "fallback"): Handler {
  const base = compareHost(changesets.newsletter);
  return async (call) => {
    const url = new URL(call.path, "https://cms.example.com");
    if (url.pathname === `${BASE}/changesets/${changesets.newsletter}/diff`) {
      const answer = await base(call);
      if (answer && "body" in answer && answer.status === 200) {
        const body = answer.body as { entries?: { entry?: string }[] };
        return {
          ...answer,
          body: {
            ...body,
            entries: (body.entries ?? []).filter((e) => e.entry === ids.gardenTalk).map((e) => ({ ...e, created: false, changes: [], parts })),
          },
        };
      }
    }
    if (call.method === "GET" && url.pathname === `${BASE}/entries/${ids.gardenTalk}`) {
      const locale = url.searchParams.get("locale");
      const inChangeset = url.searchParams.has("changeset");
      if (locale === "nb") {
        if (inChangeset) return { status: 200, body: gardenEntry("nb", true) };
        return { status: 200, body: published === "fallback" ? gardenEntry("en", false) : gardenEntry("nb", false) };
      }
      if (locale === "en") return { status: 200, body: gardenEntry("en", inChangeset) };
    }
    return base(call);
  };
}

function placeReads(calls: readonly Call[]): { locale: string | null; inChangeset: boolean }[] {
  return calls
    .filter((call) => call.method === "GET" && new URL(call.path, "https://cms.example.com").pathname === `${BASE}/entries/${ids.gardenTalk}`)
    .map((call) => {
      const url = new URL(call.path, "https://cms.example.com");
      return { locale: url.searchParams.get("locale"), inChangeset: url.searchParams.has("changeset") };
    });
}

async function pathShown(side: "before" | "after"): Promise<string | null> {
  const box = await screen.findByTestId(`compare-frame-${side}`);
  const iframe = await within(box).findByTestId<HTMLIFrameElement>("preview-frame");
  return new URL(iframe.src).searchParams.get("path");
}

it("is the new page alone where it was never live, though the changeset didn't make it", async () => {
  renderAt(`/admin/changesets/${changesets.newsletter}?entry=${ids.gardenTalk}`, host(true), { previewUrl: "https://preview.example.com/__aronia/preview?path=/#token={token}" });
  await waitFor(() => expect(view()).toBe("page"));
  expect((await screen.findByTestId("compare-new-page")).textContent).toContain("New page");
});

it("is before and after for a page that is live", async () => {
  renderAt(`/admin/changesets/${changesets.newsletter}?entry=${ids.gardenTalk}`, host(false), { previewUrl: "https://preview.example.com/__aronia/preview?path=/#token={token}" });
  await waitFor(() => expect(view()).toMatch(/pages|both/));
  expect(screen.queryByTestId("compare-new-page")).toBeNull();
});

it("reads a request that only adds a translation in that language, and shows the translation as a new page", async () => {
  const fake = fakeHost(translationHost([{ locale: "nb", changes: [{ path: "summary", before: "Ta med spørsmålene dine om våronna.", after: "Ta med spørsmålene dine om våronna: gartneren svarer." }], conflicts: [] }]));
  renderAt(`/admin/changesets/${changesets.newsletter}?entry=${ids.gardenTalk}`, fake, { previewUrl: PREVIEW });
  await waitFor(() => expect(view()).toBe("page"));
  expect((await screen.findByTestId("compare-new-page")).textContent).toContain("New page");
  const reads = placeReads(fake.calls);
  expect(reads.filter((r) => r.inChangeset).length).toBeGreaterThan(0);
  expect(reads.filter((r) => !r.inChangeset).length).toBeGreaterThan(0);
  expect(reads.map((r) => r.locale)).toEqual(reads.map(() => "nb"));
  // The published read fell back to English; that is not this locale's live page.
  expect(screen.getByTestId("compare-placeholder-before")).toBeTruthy();
  expect(await pathShown("after")).toBe(NB_PATH);
});

it("shows a locale that has never been published as new even when the host answers in that locale", async () => {
  const fake = fakeHost(translationHost([{ locale: "nb", changes: [{ path: "summary", before: "Ta med spørsmålene dine om våronna.", after: "Ta med spørsmålene dine om våronna: gartneren svarer." }], conflicts: [] }], "unpublished"));
  renderAt(`/admin/changesets/${changesets.newsletter}?entry=${ids.gardenTalk}`, fake, { previewUrl: PREVIEW });
  await waitFor(() => expect(view()).toBe("page"));
  expect((await screen.findByTestId("compare-new-page")).textContent).toContain("New page");
  expect(placeReads(fake.calls).map((r) => r.locale)).toEqual(placeReads(fake.calls).map(() => "nb"));
  expect(screen.getByTestId("compare-placeholder-before")).toBeTruthy();
  expect(await pathShown("after")).toBe(NB_PATH);
});

it("follows the locale of the change the reviewer is on in a multi-language request", async () => {
  const fake = fakeHost(
    translationHost([
      { locale: "en", changes: [{ path: "summary", before: "Bring your questions about spring planting.", after: "Bring your questions about spring planting: our gardener answers them." }], conflicts: [] },
      { locale: "nb", changes: [{ path: "summary", before: "Ta med spørsmålene dine om våronna.", after: "Ta med spørsmålene dine om våronna: gartneren svarer." }], conflicts: [] },
    ]),
  );
  renderAt(`/admin/changesets/${changesets.newsletter}?entry=${ids.gardenTalk}&view=pages`, fake, { previewUrl: PREVIEW });
  await waitFor(() => expect(screen.getByTestId("compare-change-progress").textContent).toBe("Change 1 of 2"));
  await waitFor(async () => expect(await pathShown("after")).toBe("/garden-talk-in-april"));
  await waitFor(() => expect(placeReads(fake.calls).filter((r) => r.locale === "en").length).toBeGreaterThanOrEqual(2));
  expect(placeReads(fake.calls).map((r) => r.locale)).toEqual(placeReads(fake.calls).map(() => "en"));
  fireEvent.keyDown(window, { key: "j" });
  await waitFor(() => expect(screen.getByTestId("compare-change-progress").textContent).toBe("Change 2 of 2"));
  await waitFor(async () => expect(await pathShown("after")).toBe(NB_PATH));
  await waitFor(() => expect(placeReads(fake.calls).filter((r) => r.locale === "nb").length).toBeGreaterThanOrEqual(2));
  const nbReads = placeReads(fake.calls).filter((r) => r.locale === "nb");
  expect(nbReads.some((r) => r.inChangeset)).toBe(true);
  expect(nbReads.some((r) => !r.inChangeset)).toBe(true);
  expect(screen.getByTestId("compare-placeholder-before")).toBeTruthy();
  // Going back follows the English change again.
  fireEvent.keyDown(window, { key: "k" });
  await waitFor(() => expect(screen.getByTestId("compare-change-progress").textContent).toBe("Change 1 of 2"));
  await waitFor(async () => expect(await pathShown("after")).toBe("/garden-talk-in-april"));
});
