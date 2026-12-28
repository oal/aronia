import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { DIFF_PAGE_SIZE } from "../src/pages/ChangesetReview.js";
import { fakeHost, renderAt, type Answer, type Json } from "./harness.js";

afterEach(() => {
  cleanup();
  sessionStorage.clear();
});

const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
const BASE = "/api/authoring/v1";

const review = (hash: string): Json => ({
  requested: { by: { kind: "user", id: "kari@example.com", client: null }, at: "2026-11-29T09:00:00Z", contentHash: hash, comment: null },
  approvals: [],
  rejected: null,
  approved: false,
  approvalStale: false,
  approvalPath: `/admin/changesets/${ID}`,
  history: [],
  authors: [],
});

const entry = (n: number, changes: Json[] = [{ path: "heading", before: `Old ${n}`, after: `New ${n}`, component: null }]): Json => ({
  entry: `0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e1${n}`,
  type: "article",
  title: `Article ${n}`,
  created: false,
  parts: [{ locale: "en", changes, conflicts: [] }],
  changes: [],
});

const page = (entries: Json[], total: number, next: string | null, hash = "sha256:one"): Answer => ({
  status: 200,
  body: { changeset: ID, contentHash: hash, state: "in_review", review: review(hash), entries, total, next },
});

const schema: Answer = {
  status: 200,
  body: {
    hash: "h",
    applied: true,
    appliedHash: "h",
    manifest: {
      types: [
        { key: "article", name: "Article", fields: [{ key: "heading", kind: "text" }, { key: "sections", kind: "components" }] },
        { key: "hero", name: "Hero", fields: [{ key: "headline", kind: "text" }] },
        { key: "faq", name: "FAQ", fields: [{ key: "title", kind: "text" }] },
      ],
    },
  },
};

/** A host whose diff has pages: `pages(cursor)` answers each (it may hold one back with a promise). */
function host(pages: (cursor: string | null) => Answer | Promise<Answer>) {
  return fakeHost((call) => {
    const url = new URL(call.path, "https://cms.example.com");
    switch (url.pathname) {
      case `${BASE}/changesets/${ID}`:
        return { status: 200, body: { id: ID, title: "Spring campaign", description: null, kind: "standard", state: "in_review", contentHash: "sha256:one", version: 1, conflicts: 0, publishAt: null, publishedAt: null, owner: { kind: "user", id: "kari@example.com", client: null, name: null }, entries: [], review: review("sha256:one") } };
      case `${BASE}/changesets/${ID}/diff`:
        return pages(url.searchParams.get("cursor"));
      case `${BASE}/changesets/${ID}/validate`:
        return { status: 200, body: { valid: true, problem: null, contentHash: "sha256:one" } };
      case `${BASE}/schema`:
        return schema;
      case `${BASE}/changesets/${ID}/approve`:
        return { status: 200, body: { id: ID, state: "approved" } };
      default:
        return undefined;
    }
  });
}

describe("the changeset review page's diff pages", () => {
  it("reads every page in turn and offers Approve only once all of them are shown", async () => {
    let release: () => void = () => {};
    const held = new Promise<void>((resolve) => (release = resolve));
    const fake = host(async (cursor) => {
      if (cursor === null) return page([entry(1), entry(2)], 3, "c2");
      await held;
      return page([entry(3)], 3, null);
    });
    renderAt(`/admin/changesets/${ID}`, fake);

    // The first page is shown while the rest loads; Approve waits.
    expect((await screen.findAllByText("Article 1")).length).toBeGreaterThan(0);
    expect((await screen.findByTestId("diff-progress")).textContent).toContain("2 of 3 entries");
    expect(screen.getByTestId<HTMLButtonElement>("compare-approve").disabled).toBe(true);

    release();
    expect(await screen.findByText("Article 3")).toBeTruthy();
    await waitFor(() => expect(screen.getByTestId<HTMLButtonElement>("compare-approve").disabled).toBe(false));
    expect(screen.queryByTestId("diff-progress")).toBeNull();
    expect(screen.getByTestId("compare-progress").textContent).toBe("Reviewed 0 of 3");

    const reads = fake.calls.filter((c) => c.path.startsWith(`${BASE}/changesets/${ID}/diff`)).map((c) => new URL(c.path, "https://cms.example.com").searchParams);
    expect(reads.map((q) => [q.get("limit"), q.get("cursor")])).toEqual([
      [String(DIFF_PAGE_SIZE), null],
      [String(DIFF_PAGE_SIZE), "c2"],
    ]);
    fireEvent.click(screen.getByTestId("compare-approve"));
    fireEvent.click(await screen.findByTestId("compare-approve-submit"));
    await waitFor(() => expect(fake.calls.find((c) => c.path.endsWith("/approve"))?.body).toEqual({ contentHash: "sha256:one" }));
  });

  it("reads it again from the start when the content changed between two pages", async () => {
    let edited = false;
    const fake = host((cursor) => {
      if (cursor === null) return page([entry(1)], 2, "c2", edited ? "sha256:two" : "sha256:one");
      // The second page sees an edit made after the first was read.
      edited = true;
      return page([entry(2)], 2, null, "sha256:two");
    });
    renderAt(`/admin/changesets/${ID}`, fake);
    expect(await screen.findByText("Article 2")).toBeTruthy();
    await waitFor(() => expect(screen.getByTestId<HTMLButtonElement>("compare-approve").disabled).toBe(false));
    // The fingerprint is behind a disclosure, shortened, with the whole one in its title.
    expect(screen.getByTestId("content-hash").querySelector("code")?.getAttribute("title")).toBe("sha256:two");
    expect(fake.calls.filter((c) => c.path.startsWith(`${BASE}/changesets/${ID}/diff`)).length).toBeGreaterThanOrEqual(3);
    fireEvent.click(screen.getByTestId("compare-approve"));
    fireEvent.click(await screen.findByTestId("compare-approve-submit"));
    await waitFor(() => expect(fake.calls.find((c) => c.path.endsWith("/approve"))?.body).toEqual({ contentHash: "sha256:two" }));
  });

  it("shows a component list per component: added, removed, changed inside, and its new order", async () => {
    const fake = host(() =>
      page(
        [
          entry(1, [
            { path: "sections[k:b]", before: { key: "b", type: "hero", fields: { headline: "Gone hero" } }, after: null, component: "hero" },
            { path: "sections[k:a].headline", before: "Old headline", after: "New headline", component: "hero" },
            { path: "sections[k:d]", before: null, after: { key: "d", type: "faq", fields: { title: "Fresh FAQ" } }, component: "faq" },
            {
              path: "sections#order",
              before: [{ key: "a", type: "hero" }, { key: "b", type: "hero" }, { key: "e", type: "hero" }, { key: "c", type: "hero" }],
              after: [{ key: "c", type: "hero" }, { key: "a", type: "hero" }, { key: "e", type: "hero" }, { key: "d", type: "faq" }],
              component: null,
            },
          ]),
        ],
        1,
        null,
      ),
    );
    renderAt(`/admin/changesets/${ID}`, fake);
    const removed = await waitFor(() => {
      const found = document.querySelector('[data-item="sections[k:b]"]');
      if (!found) throw new Error("not rendered yet");
      return found as HTMLElement;
    });
    expect(within(removed).getByText("Removed")).toBeTruthy();
    expect(within(removed).getAllByText("Hero").length).toBeGreaterThan(0);
    expect(within(removed).getAllByText("Gone hero").length).toBeGreaterThan(0);

    const changed = document.querySelector('[data-item="sections[k:a]"]') as HTMLElement;
    expect(within(changed).getByText("Changed")).toBeTruthy();
    const headline = changed.querySelector('[data-field="headline"]') as HTMLElement;
    expect(within(headline).getByText("Old headline")).toBeTruthy();
    expect(within(headline).getByText("New headline")).toBeTruthy();

    const added = document.querySelector('[data-item="sections[k:d]"]') as HTMLElement;
    expect(within(added).getByText("Added")).toBeTruthy();
    expect(within(added).getAllByText("FAQ").length).toBeGreaterThan(0);

    const order = document.querySelector('[data-order="sections"]') as HTMLElement;
    const after = within(order).getByLabelText("Order after");
    expect([...after.querySelectorAll("li")].map((li) => li.className)).toEqual(["order-moved", "order-same", "order-same", "order-added"]);
    expect(within(after).getByText("Moved")).toBeTruthy();
    expect(within(order).getByText("Reordered")).toBeTruthy();
  });

  it("shows an item inserted in the middle of a list at its place, not as a reorder", async () => {
    const fake = host(() =>
      page(
        [
          entry(1, [
            { path: "sections[k:n]", before: null, after: { key: "n", type: "hero", fields: { headline: "New hero" } }, component: "hero" },
            {
              path: "sections#order",
              before: [{ key: "a", type: "hero" }, { key: "b", type: "hero" }],
              after: [{ key: "n", type: "hero" }, { key: "a", type: "hero" }, { key: "b", type: "hero" }],
              component: null,
            },
          ]),
        ],
        1,
        null,
      ),
    );
    renderAt(`/admin/changesets/${ID}`, fake);
    const order = await waitFor(() => {
      const found = document.querySelector('[data-order="sections"]');
      if (!found) throw new Error("not rendered yet");
      return found as HTMLElement;
    });
    expect(within(order).getByText("Inserted in place")).toBeTruthy();
    expect(within(order).queryByText("Reordered")).toBeNull();
    const after = within(order).getByLabelText("Order after");
    expect([...after.querySelectorAll("li")].map((li) => li.className)).toEqual(["order-added", "order-same", "order-same"]);
    expect(within(after).getByText("New")).toBeTruthy();
  });

  it("names people by their display names and labels fields readably when the model gives no label", async () => {
    const named: Json = {
      ...(review("sha256:one") as { [key: string]: Json }),
      authors: [
        { kind: "user", id: "0195f3b0-1a2b-7c3d-8e4f-000000000001", name: "Kari Nordmann", client: null, agent: false, firstAt: "2026-11-29T08:00:00Z" },
        { kind: "user", id: "0195f3b0-1a2b-7c3d-8e4f-000000000002", name: "Per Hansen", client: "Claude", agent: true, firstAt: "2026-11-29T08:30:00Z" },
        // A service with an agent token acting for itself is the agent: named as it is, not "through an agent".
        { kind: "service", id: "service:0195f3b0-1a2b-7c3d-8e4f-000000000003", name: "Writing assistant", client: "Writing assistant", agent: true, firstAt: "2026-11-29T08:40:00Z" },
      ],
      history: [{ kind: "requested", by: { kind: "user", id: "0195f3b0-1a2b-7c3d-8e4f-000000000001", name: "Kari Nordmann", client: null }, at: "2026-11-29T09:00:00Z", method: null, comment: null }],
    };
    const fake = host(() => ({
      status: 200,
      body: {
        changeset: ID,
        contentHash: "sha256:one",
        state: "in_review",
        review: named,
        entries: [entry(1, [
          { path: "slug", before: "spring", after: "spring-sale", component: null },
          { path: "publishedAt", before: null, after: "2026-12-01", component: null },
          { path: "heading", before: "Old", after: "New", component: null },
        ])],
        total: 1,
        next: null,
      },
    }));
    renderAt(`/admin/changesets/${ID}`, fake);
    expect(await screen.findByText("Written by Kari Nordmann, Per Hansen (through an agent), and Writing assistant.")).toBeTruthy();
    expect(document.querySelector("ol.history")?.textContent).toContain("by Kari Nordmann");
    expect(screen.queryByText(/0195f3b0-1a2b-7c3d-8e4f-00000000000/)).toBeNull();
    const label = (field: string) => document.querySelector(`[data-field="${field}"] .field-name`)?.firstChild?.textContent?.trim();
    await waitFor(() => expect(label("slug")).toBe("Address name"));
    expect(label("publishedAt")).toBe("Published at");
    expect(label("heading")).toBe("Heading");
    cleanup();

    renderAt(`/admin/changesets/${ID}`, fake, { browserLanguages: ["nb"] });
    await waitFor(() => expect(label("slug")).toBe("Adressenavn"));
  });
});
