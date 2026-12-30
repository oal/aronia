// What a review says and sends comes from one reading of the changeset, its diff: the entries it lists, which of them are ticked,
// the ones the Approve dialog names and the hash it sends. Also what it says of changes it couldn't read, where a refused
// decision shows, and where the focus and the view go.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { accessOf, axeViolations, fakeHost, problem, renderAt, sizeWindow, type Answer, type Call, type Json } from "./harness.js";

const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
const BASE = "/api/authoring/v1";
const AT = `/admin/changesets/${ID}`;
const idOf = (n: number) => `0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e1${n}`;

beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const review = (hash: string): Json => ({
  requested: { by: { kind: "user", id: "kari@example.com", client: null }, at: "2026-11-29T09:00:00Z", contentHash: hash, comment: null },
  approvals: [],
  rejected: null,
  approved: false,
  approvalStale: false,
  approvalPath: AT,
  history: [],
  authors: [],
});

interface Options {
  state?: string;
  answer?: (call: Call, path: string) => Answer | undefined;
}

/** A changeset of articles, by their number with a heading; an edit gives it a new hash, and one more revision. */
function host({ state = "in_review", answer }: Options = {}) {
  const held = new Map<number, { heading: string; revision: number }>([1, 2, 3].map((n) => [n, { heading: `New ${n}`, revision: 1 }]));
  let edits = 0;
  const hash = () => `sha256:${edits}`;
  /** What changesets.get answers: with `getStays`, as it was before the edits. */
  let kept: Json | null = null;
  const view = (): Json => ({
    id: ID, title: "Spring campaign", description: null, kind: "named", state, contentHash: hash(), version: 1, conflicts: 0, publishAt: null, publishedAt: null, updatedAt: "2026-11-29T09:00:00Z", sites: [],
    owner: { kind: "user", id: "kari@example.com", client: null, name: null },
    review: review(hash()),
    entries: [...held].map(([n, e]) => ({ id: idOf(n), type: "article", title: `Article ${n}`, created: false, parts: [{ locale: "en", revision: e.revision, changedFields: ["heading"], conflicts: [] }], changes: [] })),
  });
  const fake = fakeHost((call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    const own = answer?.(call, path);
    if (own) return own;
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ approve: true, operations: ["changesets.get", "changesets.approve", "changesets.reject", "changesets.publish", "changesets.requestReview", "entries.update", "entries.get"] }) };
    if (path === `${BASE}/changesets/${ID}`) return { status: 200, body: kept ?? view() };
    if (path === `${BASE}/changesets/${ID}/diff`) {
      const entries = [...held].map(([n, e]) => ({ entry: idOf(n), type: "article", title: `Article ${n}`, created: false, parts: [{ locale: "en", changes: [{ path: "heading", before: `Old ${n}`, after: e.heading, component: null }], conflicts: [] }], changes: [] }));
      return { status: 200, body: { changeset: ID, contentHash: hash(), state, review: review(hash()), entries, total: entries.length, next: null } };
    }
    if (path === `${BASE}/changesets/${ID}/validate`) return { status: 200, body: { valid: true, problem: null, contentHash: hash(), problems: [], problemCount: 0 } };
    if (path === `${BASE}/changesets/${ID}/approve`) return { status: 200, body: { id: ID, state: "approved" } };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: { types: [{ key: "article", name: "Article", fields: [{ key: "heading", kind: "text" }] }] } } };
    return undefined;
  });
  return Object.assign(fake, {
    /** Someone else's write; changesets.get goes on answering as before it when `getStays`. */
    edit: (change: (entries: typeof held) => void, { getStays = false } = {}) => {
      if (getStays) kept ??= view();
      change(held);
      edits++;
    },
  });
}

const progress = () => screen.getByTestId("compare-progress").textContent;
const names = () => screen.getAllByTestId("compare-entry").map((e) => e.dataset["entry"]);
async function tickAll() {
  await waitFor(() => expect(screen.getAllByTestId("compare-entry")).toHaveLength(3));
  for (const box of within(screen.getByTestId("compare-rail")).getAllByRole("checkbox")) fireEvent.click(box);
  await waitFor(() => expect(progress()).toBe("Reviewed 3 of 3"));
}
/** Leaves the review for another page and comes back, what was read a moment ago still kept. */
async function awayAndBack(router: ReturnType<typeof renderAt>["router"], meanwhile: () => void) {
  await act(() => router.navigate({ to: "/settings" }));
  await waitFor(() => expect(screen.queryByTestId("compare")).toBeNull());
  meanwhile();
  act(() => router.history.back());
  await screen.findByTestId("compare");
}
async function openApprove() {
  await waitFor(() => expect(screen.getByTestId<HTMLButtonElement>("compare-approve").disabled).toBe(false));
  fireEvent.click(screen.getByTestId("compare-approve"));
  return screen.findByRole("dialog");
}

describe("one reading of the changeset", () => {
  it.each([false, true])("takes the tick off an entry edited meanwhile, names it before approving, and sends that reading's hash (changesets.get behind: %s)", async (getStays) => {
    const fake = host();
    const { router } = renderAt(AT, fake);
    await tickAll();
    await awayAndBack(router, () => fake.edit((entries) => entries.set(2, { heading: "Newer 2", revision: 2 }), { getStays }));
    fireEvent.click(await screen.findByRole("button", { name: "I've reviewed the latest changes" }));
    expect(progress()).toBe("Reviewed 2 of 3");
    const dialog = await openApprove();
    expect(within(dialog).getByTestId("approve-unticked").textContent).toContain("Article 2");
    expect(within(dialog).getByTestId("approve-unticked").textContent).not.toContain("Article 1");
    fireEvent.click(within(dialog).getByTestId("compare-approve-submit"));
    await waitFor(() => expect(fake.calls.find((c) => c.path.endsWith("/approve"))?.body).toEqual({ contentHash: "sha256:1" }));
  });

  it.each([false, true])("lists an entry added meanwhile unticked, and not one taken out (changesets.get behind: %s)", async (getStays) => {
    const fake = host();
    const { router } = renderAt(AT, fake);
    await tickAll();
    await awayAndBack(router, () =>
      fake.edit((entries) => {
        entries.delete(1);
        entries.set(4, { heading: "New 4", revision: 1 });
      }, { getStays }),
    );
    fireEvent.click(await screen.findByRole("button", { name: "I've reviewed the latest changes" }));
    expect(names()).toEqual([idOf(2), idOf(3), idOf(4)]);
    expect(progress()).toBe("Reviewed 2 of 3");
    const listed = within(await openApprove()).getByTestId("approve-unticked").textContent;
    expect(listed).toContain("Article 4");
    expect(listed).not.toContain("Article 1");
  });

  it("reads the changeset again when its changes are newer than it", async () => {
    const fake = host();
    const { router } = renderAt(AT, fake);
    await tickAll();
    const gets = () => fake.calls.filter((c) => c.path === `${BASE}/changesets/${ID}`).length;
    const before = gets();
    await awayAndBack(router, () => fake.edit((entries) => entries.set(2, { heading: "Newer 2", revision: 2 })));
    await waitFor(() => expect(gets()).toBe(before + 1));
  });
});

describe("what can't be read or is refused", () => {
  it("says the changes of an entry couldn't be read, never that it has none, and reads them on request", async () => {
    let broken = true;
    const fake = host({
      answer: (call, path) => {
        if (path !== `${BASE}/changesets/${ID}/diff`) return undefined;
        const n = call.path.includes("cursor=") ? 2 : 1;
        if (n === 2 && broken) return problem(500, "internal", "unexpected", "The host failed.", "Try again.");
        const entry = { entry: idOf(n), type: "article", title: `Article ${n}`, created: false, parts: [{ locale: "en", changes: [{ path: "heading", before: `Old ${n}`, after: `New ${n}`, component: null }], conflicts: [] }], changes: [] };
        return { status: 200, body: { changeset: ID, contentHash: "sha256:0", state: "in_review", review: review("sha256:0"), entries: [entry], total: 2, next: n === 1 ? "c2" : null } };
      },
    });
    renderAt(`${AT}?entry=${idOf(2)}`, fake);
    const unread = await screen.findAllByTestId("review-unread");
    expect(unread[0]!.textContent).toContain("The changes couldn't be read.");
    expect(screen.queryByText("No field changes.")).toBeNull();
    expect(document.querySelector(`[data-entry="${idOf(2)}"] input`)!.hasAttribute("disabled")).toBe(true);
    expect(screen.getByTestId<HTMLButtonElement>("compare-approve").disabled).toBe(true);
    expect(await axeViolations()).toEqual([]);
    broken = false;
    fireEvent.click(within(unread[0]!).getByRole("button", { name: "Try again" }));
    await waitFor(() => expect(document.querySelector('[data-field="heading"]')?.textContent).toContain("New 2"));
    expect(screen.queryByTestId("review-unread")).toBeNull();
  });

  it("shows a refused Send back in its dialog, and not when it opens again", async () => {
    const fake = host({ answer: (_call, path) => (path.endsWith("/reject") ? problem(409, "conflict", "changesetNotOpen", "The changeset isn't under review any more.", "Read it again.") : undefined) });
    renderAt(AT, fake);
    const press = async () => {
      await waitFor(() => expect(screen.getByTestId<HTMLButtonElement>("compare-reject").disabled).toBe(false));
      fireEvent.click(screen.getByTestId("compare-reject"));
      return screen.findByRole("dialog");
    };
    const dialog = await press();
    fireEvent.change(within(dialog).getByRole("textbox"), { target: { value: "The heading is wrong." } });
    fireEvent.click(within(dialog).getByTestId("compare-reject-submit"));
    expect((await within(dialog).findByRole("alert")).textContent).toContain("isn't under review any more");
    expect(within(dialog).getByRole<HTMLTextAreaElement>("textbox").value).toBe("The heading is wrong.");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(within(await press()).queryByRole("alert")).toBeNull();
  });
});

describe("where the person is", () => {
  it.each([900, 390])("moves the focus to the stage when a pick closes the panel over the page (%i px)", async (width) => {
    sizeWindow(width);
    renderAt(AT, host());
    fireEvent.click(await screen.findByTestId("review-open-panel"));
    const pick = within(screen.getByTestId("compare-rail")).getAllByTestId("compare-entry-pick")[1]!;
    await waitFor(() => expect(screen.getByTestId("panel").hidden).toBe(false));
    pick.focus();
    fireEvent.click(pick);
    await waitFor(() => expect(screen.getByTestId("panel").hidden).toBe(true));
    await waitFor(() => expect(document.activeElement?.id).toBe("main"));
  });

  it("keeps the view open for every entry when the person didn't choose one, after Edit and back", async () => {
    const { router } = renderAt(AT, host());
    await screen.findByTestId("compare-diff");
    fireEvent.click(await screen.findByTestId("review-edit"));
    await waitFor(() => expect(router.state.location.pathname).toBe(`/entries/${idOf(1)}`));
    act(() => router.history.back());
    await waitFor(() => expect(router.state.location.pathname).toBe(`/changesets/${ID}`));
    expect(router.state.location.search).toMatchObject({ entry: idOf(1) });
    expect(router.state.location.search).not.toHaveProperty("view");
  });
});

describe("whether publishing needs an approval", () => {
  it.each(["open", "in_review"])("isn't asked when a changeset opens (%s), but when the person goes for Publish", async (state) => {
    const fake = host({ state, answer: (_call, path) => (path.endsWith("/publish") ? problem(403, "refused", "approvalRequired", "This changeset needs an approval before it publishes.", "Request a review.") : undefined) });
    const asked = () => fake.calls.filter((c) => c.path.includes("/publish")).length;
    renderAt(AT, fake);
    await waitFor(() => expect(screen.getAllByTestId("compare-entry")).toHaveLength(3));
    await screen.findByText("No problems found.");
    expect(asked()).toBe(0);
    if (state === "in_review") fireEvent.click(screen.getByTestId("review-more"));
    fireEvent.click(await screen.findByTestId("manage-publish"));
    expect((await screen.findByTestId("publish-approval")).textContent).toContain("needs an approval");
    expect(asked()).toBe(1);
  });
});
