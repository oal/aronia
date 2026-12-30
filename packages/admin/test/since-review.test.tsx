// A changeset that comes to review again (docs/spec/13-admin.md#comparing-on-the-pages-m24): what changed since the last review, shown
// alone or marked among everything, from what `changesets.diff` says was read. What wasn't read is never passed over.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { listEntryChanges } from "../src/model/changes.js";
import { readForm } from "../src/model/form.js";
import type { EntryDiff } from "../src/pages/changeset/decision.js";
import { changedSince, sinceDiff, sinceMarks } from "../src/pages/review/since.js";
import { changesets, compareHost, ids, type CompareOptions } from "../testing/fixtures.js";
import { axeViolations, fakeHost, renderAt, sizeWindow, type Json } from "./harness.js";

const CS = changesets.newsletter;
const AT = `/admin/changesets/${CS}`;

beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

async function open(options: CompareOptions, search = "") {
  const fake = fakeHost(compareHost(CS, options));
  const view = renderAt(`${AT}${search}`, fake);
  await waitFor(() => expect(screen.getAllByTestId("compare-entry").length).toBeGreaterThan(0));
  return { fake, ...view };
}
const names = () => screen.getAllByTestId("compare-entry").map((e) => e.dataset["entry"]);

describe("a changeset reviewed before", () => {
  it("shows its reviewer only what changed since, from what they read, and everything on request with that marked", async () => {
    await open({ since: "mine" }, "?view=text");
    const note = await screen.findByTestId("review-since");
    expect(note.textContent).toContain("You sent this back");
    expect(note.textContent).toContain("2 entries have changed since then.");
    expect(note.textContent).toContain("Taken out since then: Contact us.");
    expect(names()).toEqual([ids.gardenTalk, ids.springHours]);
    expect(screen.getByTestId("compare-progress").textContent).toBe("Reviewed 0 of 2");
    const text = screen.getByTestId("compare-diff");
    // One paragraph of one field, word by word from what they read.
    expect(within(text).queryByText("Summary")).toBeNull();
    expect([...text.querySelectorAll("ins")].map((e) => e.textContent).join("")).toContain("from half past five");
    expect(text.querySelectorAll("[data-change-key]")).toHaveLength(1);
    expect(await axeViolations()).toEqual([]);

    fireEvent.click(screen.getByTestId("since-all"));
    await waitFor(() => expect(names()).toEqual([ids.gardenTalk, ids.springHours, ids.board]));
    const all = screen.getByTestId("compare-diff");
    expect(within(all).getAllByText("Summary").length).toBeGreaterThan(0);
    // Only the paragraph with the new sentence is marked, not the one the reviewer had read.
    const marked = [...all.querySelectorAll("[data-change-since]")];
    expect(marked).toHaveLength(1);
    expect(marked[0]!.textContent).toContain("half past five");
    expect(within(screen.getByTestId("compare-rail")).getByText("Changed since the review")).toBeTruthy();
    expect(within(screen.getByTestId("compare-rail")).getByText("Not reviewed before")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });

  it("shows everything to someone who didn't do that review, and where nothing was reviewed before", async () => {
    await open({ since: "other" });
    expect((await screen.findByTestId("review-since")).textContent).toContain("Nora Berg sent this back");
    expect(names()).toHaveLength(3);
    cleanup();
    await open({});
    expect(names()).toHaveLength(3);
    expect(screen.queryByTestId("review-since")).toBeNull();
  });

  it("shows an entry the address names though it hasn't changed, and says when nothing has", async () => {
    await open({ since: "mine" }, `?entry=${ids.board}`);
    expect(names()).toHaveLength(3);
    cleanup();
    await open({ since: "same" });
    expect((await screen.findByTestId("review-since")).textContent).toContain("Nothing has changed since then.");
    expect(screen.queryByTestId("since-changed")).toBeNull();
    expect(names()).toHaveLength(3);
  });

  it("names in Approve every entry without a tick, those unchanged since the person's own review apart", async () => {
    await open({ since: "mine", state: "in_review" });
    const inList = (id: string) => within(screen.getByTestId(id)).getAllByRole("listitem").map((e) => e.textContent);
    const approve = async () => {
      fireEvent.click((await screen.findAllByRole("button", { name: /^Approve/ }))[0]!);
      return screen.findByRole("dialog");
    };
    let dialog = await approve();
    expect(inList("approve-unticked")).toEqual(["Garden talk in April", "Spring opening hours"]);
    expect(inList("approve-unchanged")).toEqual(["Board members"]);
    expect(screen.getByTestId("approve-unchanged").textContent).toContain("unchanged since you sent it back");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());

    // A tick is the person's word, unchanged or not: it is named no more.
    fireEvent.click(screen.getByTestId("since-all"));
    await waitFor(() => expect(names()).toHaveLength(3));
    const board = screen.getAllByTestId("compare-entry").find((e) => e.dataset["entry"] === ids.board)!;
    fireEvent.click(within(board).getByRole("checkbox"));
    dialog = await approve();
    expect(screen.queryByTestId("approve-unchanged")).toBeNull();
    expect(inList("approve-unticked")).toEqual(["Garden talk in April", "Spring opening hours"]);
    cleanup();
    sessionStorage.clear();
    localStorage.clear();

    // Someone else's review isn't this person's: the entry is one of those without a tick.
    await open({ since: "other", state: "in_review" });
    await approve();
    expect(screen.queryByTestId("approve-unchanged")).toBeNull();
    expect(inList("approve-unticked")).toHaveLength(3);
  });

  it("sends back with the hash of what was read", async () => {
    const { fake } = await open({ state: "in_review" });
    fireEvent.click(await screen.findByRole("button", { name: /Send back/ }));
    const dialog = await screen.findByRole("dialog");
    fireEvent.change(within(dialog).getByRole("textbox"), { target: { value: "One sentence" } });
    await act(async () => void fireEvent.click(within(dialog).getByRole("button", { name: /Send back/ })));
    await waitFor(() => expect(fake.calls.find((c) => c.path.includes("/reject"))?.body).toEqual({ comment: "One sentence", contentHash: "c0ffee" }));
  });
});

describe("which changes are new", () => {
  const model = readForm({ types: [{ key: "article", name: "Article", kind: "page", localized: true, fields: [{ key: "heading", kind: "text", localized: true }, { key: "body", kind: "richText", localized: true }] }], objects: [], enums: [], labels: {} } as unknown as Parameters<typeof readForm>[0], "en");
  const doc = (...texts: string[]): Json => ({ type: "doc", content: texts.map((text) => ({ type: "paragraph", content: [{ type: "text", text }] })) });
  const entry = (changes: Json[], since: Json): EntryDiff => ({ entry: "a", type: "article", title: "A", created: false, parts: [{ locale: "en", changes, conflicts: [] }], changes: [], visibility: null, since }) as unknown as EntryDiff;
  const since = (changes: Json[], more: { [key: string]: Json } = {}): Json => ({ read: true, around: false, parts: changes.length > 0 ? [{ locale: "en", read: true, changes }] : [], ...more });

  it("counts what isn't known to have been read as changed", () => {
    expect(changedSince({} as EntryDiff)).toBe(true);
    expect(changedSince(entry([], since([], { read: false })))).toBe(true);
    expect(changedSince(entry([], since([], { around: true })))).toBe(true);
    expect(changedSince(entry([], since([])))).toBe(false);
    expect(sinceDiff(entry([{ path: "heading", before: "A", after: "B" }], since([], { read: false }))).parts[0]!.changes).toHaveLength(1);
  });

  it("marks the whole field where the place can't be told, and names one that is as published again", () => {
    const e = entry(
      [{ path: "body", before: doc("One"), after: doc("One", "Two") }],
      // A paragraph the reviewer read and that is gone was never published, so no change shows it.
      since([{ path: "body", before: doc("One", "Gone", "Two"), after: doc("One", "Two") }, { path: "heading", before: "Tried", after: "Old" }]),
    );
    const changes = listEntryChanges(e, model);
    expect(changes).toHaveLength(1);
    const marks = sinceMarks(e, changes, model);
    expect([...marks.keys]).toEqual([changes[0]!.key]);
    expect(marks.back).toEqual(["heading"]);
  });

  it("makes each field of a new entry one change", () => {
    const e = { ...entry([{ path: "heading", before: null, after: "New" }, { path: "body", before: null, after: doc("One", "Two") }], null), created: true };
    expect(listEntryChanges(e, model).map((c) => c.kind)).toEqual(["field", "field"]);
  });
});
