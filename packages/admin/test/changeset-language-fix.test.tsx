// A matched list's incomplete language stops a request (#827). The changeset's page reads the core's `fix`
// (changesets.removeEntry with `parts`) and offers to take that language out; pressing it runs the operation as given.
import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { accessOf, axeViolations, fakeHost, renderAt, type Answer, type Call, type Json } from "./harness.js";

const BASE = "/api/authoring/v1";
const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e51";
const ENTRY = "0195f3b0-0000-7000-8000-0000000f0001";
const ola = { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" };
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;
const isDry = (call: Call) => new URL(call.path, "https://cms.example.com").searchParams.get("dryRun") === "true";

const manifest: Json = {
  types: [{ key: "checklist", name: "Checklist", label: "Checklist", kind: "entry", localized: true, titleField: "title", fields: [{ key: "title", kind: "text", label: "Title", localized: true }, { key: "items", kind: "components", label: "Items", localized: true, matched: true, components: ["checklistItem"] }] }],
  objects: [],
  enums: [],
  labels: {},
};

function view(entryInIt: boolean): { [key: string]: Json } {
  const review: Json = { requested: null, approvals: [], rejected: null, approved: false, approvalStale: false, approvalPath: `/admin/changesets/${CS}`, history: [], authors: [] };
  return {
    id: CS,
    title: "Spring request",
    description: null,
    kind: "named",
    state: "open",
    owner: ola,
    publishAt: null,
    wantedPublishAt: null,
    version: 3,
    contentHash: "sha256:one",
    createdAt: "2026-11-29T08:00:00Z",
    updatedAt: "2026-11-29T09:00:00Z",
    publishedAt: null,
    failure: null,
    entries: entryInIt ? [{ id: ENTRY, type: "checklist", title: "Packing list", created: false, parts: [{ locale: "nb", revision: 4, changedFields: ["items"], conflicts: [] }], changes: [] }] : [],
    conflicts: 0,
    sites: ["main"],
    review,
  };
}

function host(withFix = true) {
  let takenOut = false;
  const removeCalls: Call[] = [];
  const validation = (): Json => {
    if (takenOut) return { valid: true, problem: null, contentHash: "sha256:two", problems: [], problemCount: 0, warnings: [] };
    const problem: Json = {
      title: "The entry can't be published",
      status: 422,
      code: "validation",
      reason: "requiredMissing",
      detail: "'text' is required to publish in 'nb'.",
      hint: "Set the fields listed in 'errors' on the draft, then publish again.",
      fix: withFix ? { operation: "changesets.removeEntry", input: { changeset: CS, entry: ENTRY, parts: ["nb"] } } : null,
      errors: [{ pointer: "/fields/items/0/fields/text", code: "requiredMissing", message: "'text' is required to publish in 'nb'.", entry: ENTRY, locale: "nb" }],
    };
    return { valid: false, contentHash: "sha256:one", problem, problems: [{ entry: ENTRY, problem }], problemCount: 1, warnings: [] };
  };
  const fake = fakeHost((call): Answer => {
    const path = pathOf(call);
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations: ["access.mine", "schema.get", "sites.list", "changesets.get", "changesets.diff", "changesets.validate", "changesets.removeEntry", "entries.get"] }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === `${BASE}/changesets/${CS}`) return { status: 200, body: view(!takenOut) };
    if (path === `${BASE}/changesets/${CS}/diff`) {
      return {
        status: 200,
        body: {
          changeset: CS,
          contentHash: takenOut ? "sha256:two" : "sha256:one",
          state: "open",
          review: view(true)["review"]!,
          total: takenOut ? 0 : 1,
          next: null,
          entries: takenOut ? [] : [{ entry: ENTRY, type: "checklist", title: "Packing list", created: false, parts: [{ locale: "nb", changes: [{ path: "items", before: [], after: [{ key: "a1" }] }], conflicts: [] }], changes: [] }],
        },
      };
    }
    if (path === `${BASE}/changesets/${CS}/validate`) return { status: 200, body: validation() };
    if (path === `${BASE}/changesets/${CS}/entries/${ENTRY}/remove`) {
      removeCalls.push(call);
      if (isDry(call)) return { status: 200, headers: { "aronia-confirm-token": "ct_remove" }, body: view(!takenOut) };
      takenOut = true;
      return { status: 200, body: view(false) };
    }
    if (path === `${BASE}/entries/${ENTRY}`) return { status: 200, body: { id: ENTRY, type: "checklist", locale: "nb", sys: { title: "Packing list", url: null, parent: null }, fields: {} } };
    return undefined;
  });
  return { fake, removeCalls };
}

beforeEach(() => (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width: 1440, height: 900 }));
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

describe("taking an incomplete language out of a request", () => {
  it("offers the core's fix on the changeset page, and runs changesets.removeEntry with the fix's parts after its dry run", async () => {
    const { fake, removeCalls } = host();
    renderAt(`/admin/changesets/${CS}`, fake);
    const list = await screen.findByTestId("validation-problems");
    const button = await within(list).findByTestId("problem-fix-button");
    expect(button.textContent).toBe("Take Norwegian Bokmål out of the request");
    // The language by its name, never its code, and in the page's own words.
    expect(list.textContent).toContain("Norwegian Bokmål");
    expect(list.textContent).not.toContain("'nb'");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(button);
    await waitFor(() => expect(removeCalls.filter((c) => !isDry(c))).toHaveLength(1));
    expect(removeCalls.filter((c) => isDry(c))).toHaveLength(1);
    expect(removeCalls.map((c) => c.body)).toEqual([{ parts: ["nb"], move: true }, { parts: ["nb"], move: true }]);
    expect(removeCalls[0]!.confirmToken).toBeNull();
    expect(removeCalls[1]!.confirmToken).toBe("ct_remove");
    // The page reads the changeset again: the incomplete language is gone and it is valid.
    await waitFor(() => expect(screen.queryByTestId("validation-problems")).toBeNull());
    expect(screen.getByText("No problems found.")).toBeTruthy();
  });

  it("shows no fix when the core gives none", async () => {
    const { fake } = host(false);
    renderAt(`/admin/changesets/${CS}`, fake);
    await screen.findByTestId("validation-problems");
    expect(screen.queryByTestId("problem-fix-button")).toBeNull();
  });
});
