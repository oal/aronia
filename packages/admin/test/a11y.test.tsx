// axe-core on every page of the admin, against the fake host (colour contrast is checked in the browser run,
// scripts/admin-e2e.mjs, since happy-dom computes no colours).
import { cleanup, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { axeViolations, fakeHost, renderAt, type Answer, type Call, type Json } from "./harness.js";

afterEach(cleanup);

const BASE = "/api/authoring/v1";
const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;

const summary = (title: string, extra: { [key: string]: Json } = {}): Json => ({
  id: ID,
  title,
  kind: "named",
  state: "in_review",
  owner: { kind: "user", id: "kari@example.com", client: null },
  publishAt: null,
  version: 1,
  createdAt: "2026-11-29T08:00:00Z",
  updatedAt: "2026-11-29T09:00:00Z",
  publishedAt: null,
  reviewRequestedAt: "2026-11-29T09:00:00Z",
  ...extra,
});

const review: Json = {
  requested: { by: { kind: "user", id: "kari@example.com", client: null }, at: "2026-11-29T09:00:00Z", contentHash: "sha256:one", comment: null },
  approvals: [],
  rejected: null,
  approved: false,
  approvalStale: false,
  approvalPath: `/admin/changesets/${ID}`,
  history: [{ kind: "requested", by: { kind: "user", id: "kari@example.com", client: null }, at: "2026-11-29T09:00:00Z", contentHash: "sha256:one", method: null, comment: "Please check" }],
  authors: [{ kind: "user", id: "kari@example.com", agent: false, firstAt: "2026-11-29T08:00:00Z" }],
};

/** A host with something on every page. */
function host() {
  return fakeHost((call): Answer => {
    switch (pathOf(call)) {
      case `${BASE}/changesets`:
        return { status: 200, body: { items: [summary("Autumn newsletter"), summary("Assistant's edits", { kind: "agent", state: "open" })], next: null } };
      case `${BASE}/entries`:
        return {
          status: 200,
          body: { items: [{ id: "e1", type: "article", locale: "en", title: "Planning a spring garden", status: "published", site: "main", url: "/g", locales: ["en"], parent: null, updatedAt: "2026-11-29T09:00:00Z" }], next: null },
        };
      case `${BASE}/schema`:
        return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: { types: [{ key: "article", name: "Article", fields: [{ key: "heading", kind: "text", label: "Heading" }] }] } } };
      case `${BASE}/changesets/${ID}`:
        return {
          status: 200,
          body: {
            ...(summary("Autumn newsletter") as { [key: string]: Json }),
            description: "Copy for the autumn issue.",
            contentHash: "sha256:one",
            version: 2,
            conflicts: 1,
            publishedAt: null,
            entries: [
              { id: "e1", type: "article", title: "Planning a spring garden", created: false, parts: [{ locale: "en", revision: 2, changedFields: ["heading"], conflicts: [{ path: "heading" }] }], changes: [] },
              { id: "e2", type: "article", title: "Bulbs for autumn", created: true, parts: [{ locale: "en", revision: 1, changedFields: [], conflicts: [] }], changes: [{ kind: "create", locale: null }] },
            ],
            review,
          },
        };
      case `${BASE}/changesets/${ID}/diff`:
        return {
          status: 200,
          body: {
            changeset: ID,
            contentHash: "sha256:one",
            state: "in_review",
            review,
            total: 1,
            next: null,
            entries: [{ entry: "e1", type: "article", title: "Planning a spring garden", created: false, parts: [{ locale: "en", changes: [{ path: "heading", before: "Old", after: "New" }], conflicts: [] }], changes: [] }],
          },
        };
      case `${BASE}/changesets/${ID}/validate`:
        return { status: 200, body: { valid: true, problem: null, contentHash: "sha256:one" } };
      case `${BASE}/schema/plan`:
        return {
          status: 200,
          body: {
            planHash: "p1",
            upToDate: false,
            approved: false,
            plan: { fromHash: "a", toHash: "b", steps: [{ description: "Remove the field 'teaser' from article", destructive: true, consumerSafe: false, expandCompatible: false, supported: true, affectedCount: 2, affected: ["e1", "e2"] }] },
          },
        };
      case `${BASE}/passkeys`:
        return { status: 200, body: { items: [{ id: "pk1", name: "Laptop", createdAt: "2026-11-01T10:00:00Z", lastUsedAt: null, backedUp: true, transports: [] }], signIn: { passkeys: 1, password: false, providers: [] } } };
      case `${BASE}/connections`:
        return {
          status: 200,
          body: {
            items: [
              {
                id: "c1",
                user: "ola@example.com",
                clientId: "https://claude.example.com/client.json",
                client: "Claude",
                kind: "metadata",
                scopes: ["content:read"],
                audience: "mcp",
                createdAt: "2026-11-01T10:00:00Z",
                expiresAt: "2026-12-01T10:00:00Z",
                revokedAt: null,
                lastUsedAt: null,
              },
            ],
            next: null,
          },
        };
      default:
        return undefined;
    }
  });
}

const pages: [string, string, string][] = [
  ["Home", "/admin/", "Planning a spring garden"],
  ["the changeset list", "/admin/changesets", "Autumn newsletter"],
  ["a changeset's review page", `/admin/changesets/${ID}`, "Ready to publish — no errors found."],
  ["a schema plan", "/admin/schema/plans/p1", "Remove the field 'teaser' from article"],
  ["the media library", "/admin/assets", "This model has no asset types."],
  ["Settings", "/admin/settings", "Browser default"],
  ["Passkeys", "/admin/settings/passkeys", "Laptop"],
  ["Connections", "/admin/settings/connections", "claude.example.com"],
  ["Sites", "/admin/settings/sites", "Not configured"],
  ["an unknown page", "/admin/nowhere", "Page not found"],
];

describe("accessibility (axe)", () => {
  it("sees violations under happy-dom (so a clean page means something)", async () => {
    render(
      <main>
        <img src="x.png" />
        <button type="button" />
        <ul>
          <div>x</div>
        </ul>
      </main>,
    );
    const found = (await axeViolations()).map((v) => v.split(" ")[0]);
    expect(found).toEqual(expect.arrayContaining(["button-name", "image-alt", "list"]));
    cleanup();
  });

  for (const [name, path, ready] of pages) {
    for (const lang of ["en", "nb"] as const) {
      it(`finds no violations on ${name} (${lang})`, async () => {
        renderAt(path, host(), { browserLanguages: [lang] });
        if (lang === "en") await screen.findAllByText(ready);
        else await screen.findByRole("main");
        await new Promise((r) => setTimeout(r, 30));
        expect(await axeViolations()).toEqual([]);
      });
    }
  }
});
