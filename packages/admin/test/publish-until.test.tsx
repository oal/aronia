// What the admin says of an entry's end time (docs/spec/03-content-model.md#publish-until): in a review, in the publish dialog
// and in the entry's details.
import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { createI18n } from "../src/i18n/i18n.js";
import { defaultCompareView, listEntryChanges } from "../src/model/changes.js";
import { changeKey } from "../src/model/diff.js";
import { endTimes } from "../src/model/publishUntil.js";
import type { EntryDiff } from "../src/pages/changeset/decision.js";
import { entryFingerprint } from "../src/pages/compare/reviewed.js";
import { sinceDiff } from "../src/pages/review/since.js";
import { changesets, compareHost } from "../testing/fixtures.js";
import { axeViolations, fakeHost, renderAt, sizeWindow } from "./harness.js";

const EARLY = "2027-04-25T16:00:00Z";
const LATE = "2027-05-01T16:00:00Z";
const diff = (after: string | null, around = true): EntryDiff =>
  ({
    entry: "a", type: "article", title: "A", created: false, visibility: null, parts: [{ locale: "en", changes: [{ path: "heading", before: "A", after: "B" }], conflicts: [] }],
    changes: [{ kind: "publishUntil", locale: null }], publishUntil: { parts: [{ locale: null, before: null, after }] }, since: { read: true, around, parts: [] },
  }) as unknown as EntryDiff;

beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

describe("an end time in a review", () => {
  it("is one change with its times, and never the operation's own word", async () => {
    renderAt(`/admin/changesets/${changesets.newsletter}?view=text`, fakeHost(compareHost(changesets.newsletter, { endTimes: true })));
    const row = await waitFor(() => within(screen.getByTestId("compare-diff")).getByTestId("review-publish-until"));
    const i18n = createI18n("en");
    const [whole, norwegian] = [...row.querySelectorAll("p")].map((p) => p.textContent);
    expect(whole).toContain(`It is taken off the site ${i18n.dateTime(LATE)}, not ${i18n.dateTime("2027-04-20T16:00:00Z")}.`);
    expect(norwegian).toContain("(Norwegian");
    expect(norwegian).toContain(`It is taken off the site ${i18n.dateTime(EARLY)}.`);
    const rail = screen.getByTestId("compare-rail");
    expect(within(rail).getAllByTestId("review-change").filter((c) => c.textContent === "End time changed")).toHaveLength(1);
    expect(document.body.textContent).not.toContain("publishUntil");
    expect(await axeViolations()).toEqual([]);
  });

  it("is taken out of the request by setting it back to what it is outside it", async () => {
    const base = compareHost(changesets.newsletter, { endTimes: true });
    const fake = fakeHost((call) => {
      const url = new URL(call.path, "https://cms.example.com");
      if (url.pathname.endsWith("/publish-until")) return { status: 200, ...(url.searchParams.get("dryRun") ? { headers: { "aronia-confirm-token": "ct" } } : {}), body: {} };
      return base(call);
    });
    renderAt(`/admin/changesets/${changesets.newsletter}?view=text`, fake);
    const diff = await screen.findByTestId("compare-diff");
    fireEvent.click((await within(diff).findAllByTestId("end-take-out"))[0]!);
    const dialog = await screen.findByRole("alertdialog");
    expect(dialog.textContent).toContain("as planned before");
    fireEvent.click(within(dialog).getByRole("button", { name: "Take it out" }));
    await waitFor(() => expect(fake.calls.filter((c) => c.path.includes("/publish-until")).map((c) => c.body)).toEqual([1, 2].map(() => ({ publishUntil: "2027-04-20T16:00:00Z", changeset: changesets.newsletter }))));
  });

  it("loses its tick when the time changes, and opens on the pages", () => {
    expect(changeKey("publishUntil")).toBe("change.publishUntil");
    expect(entryFingerprint(diff(EARLY))).not.toBe(entryFingerprint(diff(LATE)));
    expect(listEntryChanges(diff(EARLY)).map((c) => c.kind)).toEqual(["publishUntil", "field"]);
    expect(defaultCompareView(diff(EARLY), undefined, true, false)).toBe("pages");
  });

  it("is among what changed since the review only when something around the drafts did", () => {
    expect(listEntryChanges(sinceDiff(diff(EARLY))).map((c) => c.kind)).toEqual(["publishUntil"]);
    expect(listEntryChanges(sinceDiff(diff(EARLY, false)))).toEqual([]);
  });
});

describe("which end times count", () => {
  it("names a language's own only when it is sooner than the entry's", () => {
    expect(endTimes({ publishUntilEntry: LATE, publishUntilLocale: EARLY }, "nb")).toEqual([{ locale: "nb", at: EARLY }, { locale: null, at: LATE }]);
    expect(endTimes({ publishUntilEntry: EARLY, publishUntilLocale: LATE }, "nb")).toEqual([{ locale: null, at: EARLY }]);
    expect(endTimes({ publishUntilLocale: EARLY }, "nb")).toEqual([{ locale: "nb", at: EARLY }]);
    expect(endTimes({}, "nb")).toEqual([]);
    expect(endTimes(null, null)).toEqual([]);
  });
});
