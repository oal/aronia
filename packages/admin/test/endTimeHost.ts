// The host of an entry with a title, a summary and end times, whose publishes, requests and end times are remembered, for the tests of
// when an entry is taken off the site.
import { fireEvent, screen, waitFor, within } from "@testing-library/react";
import { expect } from "vitest";
import { ADMIN_CLIENT, accessOf, fakeHost, problem, renderAt, type Answer, type Call, type Json } from "./harness.js";

export const BASE = "/api/authoring/v1";
export const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e51";
export const HERE = "0195f3b0-1a2b-7c3d-8e4f-000000000e01";
export const CHILD = "0195f3b0-1a2b-7c3d-8e4f-000000000e02";
export const LATE = "2031-05-01T16:00:00Z";
export const EARLY = "2031-04-25T16:00:00Z";
export const urlOf = (call: Call) => new URL(call.path, "https://cms.example.com");
export const pathOf = (call: Call) => urlOf(call).pathname.slice(BASE.length);
export const isDry = (call: Call) => urlOf(call).searchParams.get("dryRun") === "true";
export const text = (key: string, label: string): Json => ({ key, kind: "text", label, localized: true, nullable: true });
export const manifest: Json = { types: [{ key: "article", name: "Article", label: "Article", kind: "page", localized: true, titleField: "heading", fields: [text("heading", "Heading"), text("summary", "Summary")] }] };
export const operations = [
  "access.mine", "entries.find", "entries.get", "entries.update", "entries.publish", "entries.setPublishUntil", "entries.unpublish", "drafts.list", "schema.get", "changesets.get", "changesets.list", "changesets.create",
  "changesets.addEntry", "changesets.requestReview", "changesets.schedule", "changesets.publish", "changesets.updateScheduled", "changesets.abandon",
];
export const ola = { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" };

export interface Options {
  status?: "published" | "changed" | "unpublished";
  locales?: string[];
  sys?: { [key: string]: Json };
  /** Answers before the host does. */
  first?: (call: Call) => Answer | undefined;
  operations?: string[];
  /** A changeset that is there from the start, with the entry's changes. */
  made?: { title: string; state: string; publishAt?: string };
  drafts?: Json[];
  /** What changesets change of it without a draft (an end time, a takedown). */
  changes?: Json[];
}

export function host({ status = "changed", locales = ["en"], sys = {}, first, operations: may = operations, made, drafts, changes = [] }: Options = {}) {
  const changeset = { title: made?.title ?? "", state: made?.state ?? "open", publishAt: made?.publishAt ?? null, entries: made ? [HERE] : ([] as string[]) };
  const ends: { [part: string]: string | null } = {};
  const view = (): Json => ({
    id: CS, title: changeset.title, description: null, kind: "named", state: changeset.state, owner: ola, publishAt: changeset.publishAt, version: 1, contentHash: "sha256:1", createdAt: "2026-11-29T09:00:00Z", updatedAt: "2026-11-29T09:00:00Z",
    publishedAt: null, reviewRequestedAt: null, failure: null, conflicts: 0, authors: [], warnings: [],
    entries: changeset.entries.map((e) => ({ id: e, type: "article", title: "Spring sale", created: false, parts: [{ locale: "en", revision: 3, changedFields: ["summary"], conflicts: [] }], changes: [] })),
    review: { requested: changeset.state === "in_review" ? { by: { ...ola, client: ADMIN_CLIENT }, at: "2026-11-29T09:05:00Z", contentHash: "sha256:1", comment: null } : null, approvals: [], rejected: null, approved: false, approvalStale: false, approvalPath: "", history: [], authors: [] },
  });
  const body = (locale: string | null): Json => ({
    id: HERE, type: "article", locale: locale ?? "en",
    sys: {
      site: "main", version: null, revision: 3, status, title: "Spring sale", url: "/spring-sale", locales, createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: status === "unpublished" ? null : "2026-11-02T08:00:00Z",
      firstPublishedAt: null, parent: null, leases: [], publishUntilEntry: ends["whole"] ?? null, publishUntilLocale: ends[locale ?? "en"] ?? null, ...sys,
    },
    fields: { heading: "Spring sale", summary: "Seeds" },
  });
  const token = (call: Call, value: string) => (isDry(call) ? { headers: { "aronia-confirm-token": value } } : {});
  const fake = fakeHost((call): Answer => {
    const own = first?.(call);
    if (own) return own;
    const path = pathOf(call);
    if (path === "/access") return { status: 200, body: accessOf({ operations: may }) };
    if (path === "/schema") return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === "/entries" && call.method === "GET") return { status: 200, body: { items: [], next: null } };
    if (path === "/changesets" && call.method === "POST") {
      changeset.title = String((call.body as { title: string }).title);
      return { status: 201, body: view() };
    }
    if (path === "/changesets") return { status: 200, body: { items: [], next: null } };
    if (path === `/changesets/${CS}/entries`) {
      if (!isDry(call)) changeset.entries.push(HERE);
      return { status: 200, body: view(), ...token(call, "move") };
    }
    for (const [step, state] of [["request-review", "in_review"], ["schedule", "scheduled"], ["publish", "published"]] as const)
      if (path === `/changesets/${CS}/${step}`) {
        if (!isDry(call)) Object.assign(changeset, { state, publishAt: (call.body as { publishAt?: string } | null)?.publishAt ?? null });
        return { status: 200, body: view(), ...token(call, step) };
      }
    if (path === `/changesets/${CS}`) return { status: 200, body: view() };
    if (path === `/entries/${CHILD}`) return { status: 200, body: { id: CHILD, type: "article", locale: "en", sys: { site: "main", status: "published", title: "Seeds for spring", revision: 1, locales: ["en"], leases: [] }, fields: {} } };
    if (path === `/entries/${HERE}/drafts`) return { status: 200, body: { entry: HERE, items: drafts ?? [{ changeset: null, locale: "en", revision: 3, changedFields: ["summary"], conflicts: 0, updatedBy: ola, updatedAt: "2026-11-29T09:00:00Z" }], changes } };
    if (path === `/entries/${HERE}/events`) return { status: 200, body: { items: [], next: null } };
    if (path === `/entries/${HERE}/leases`) return { status: 200, body: { entry: HERE, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (path === `/entries/${HERE}/publish-until`) {
      const { publishUntil, locales: some, changeset: into } = call.body as { publishUntil: string | null; locales?: string[]; changeset?: string };
      if (!isDry(call) && !into) for (const part of some ?? ["whole"]) ends[part] = publishUntil;
      return { status: 200, body: { entry: body("en"), draft: null, changes: [], warnings: [], unchanged: false }, ...token(call, "until") };
    }
    if (path === `/entries/${HERE}/publish`) {
      const until = (call.body as { publishUntil?: string }).publishUntil;
      const entry = body("en") as { sys: { [key: string]: Json } };
      return {
        status: 200,
        body: {
          entry: { ...entry, sys: { ...entry.sys, ...(until ? { publishUntilEntry: until } : {}) } } as Json, draft: null, unchanged: false, warnings: [], changes: [{ path: "summary", before: "Old", after: "New" }],
          published: { version: "v2", number: 2, routes: [{ site: "main", locale: "en", path: "/spring-sale" }], parts: [{ locale: "en", version: "v2", number: 2 }], locales: ["en"] },
        },
        ...token(call, "publish"),
      };
    }
    if (path === `/entries/${HERE}`) return { status: 200, body: body(urlOf(call).searchParams.get("locale")) };
    return undefined as unknown as Answer;
  });
  return { ...fake, changeset };
}
export type Fake = ReturnType<typeof host>;
export const sent = (fake: Fake, path: string, dry = false) => fake.calls.filter((c) => c.method === "POST" && pathOf(c) === path && isDry(c) === dry).map((c) => c.body);
export const enabled = async (testId: string) => {
  const at = await screen.findByTestId<HTMLButtonElement>(testId);
  await waitFor(() => expect(at.disabled).toBe(false));
  return at;
};
export const press = async (testId: string) => fireEvent.click(await enabled(testId));
export const day = (testId: string, date: string, time = "09:00") => {
  fireEvent.change(screen.getByTestId(`${testId}-date`), { target: { value: date } });
  fireEvent.change(screen.getByTestId(`${testId}-time`), { target: { value: time } });
};
export const iso = (date: string, time = "09:00") => new Date(`${date}T${time}:00`).toISOString();
export async function open(fake: Fake) {
  renderAt(`/admin/entries/${HERE}?locale=en&mode=edit`, fake);
  await press("editor-publish");
  await enabled("publish-confirm");
  return screen.getByTestId("publish-entry");
}
export const tickEnd = () => fireEvent.click(within(screen.getByTestId("end-fields")).getAllByRole("checkbox")[0]!);
export async function details(fake: Fake) {
  renderAt(`/admin/entries/${HERE}?locale=en&mode=edit`, fake);
  const drawer = await screen.findByTestId("editor-drawer-toggle").catch(() => null);
  if (screen.queryByRole("tab", { name: "Details" }) === null && drawer) fireEvent.click(drawer);
  fireEvent.click(await screen.findByRole("tab", { name: "Details" }));
}
export const below = problem(422, "validation", "liveChildren", "The page still has live children", "Unpublish them first.", { errors: [{ pointer: "/children/0", code: "liveChildren", message: "It is live.", target: CHILD, locale: "en" }] });
