import { describe, expect, expectTypeOf, it } from "vitest";
// A real authoring read of the test model's article, kept by the .NET integration tests
// (CompleteModelTests.An_authoring_read_matches_the_shared_draft_fixture).
import wire from "../../../tests/fixtures/authoring/article-draft.json" with { type: "json" };
// The fixture, typed: it compiles only if Draft<Article> admits every null the server sends at depth.
const draft = {
    id: "00000000-0000-7000-8000-000000000001",
    type: "article",
    locale: "en",
    sys: {
        site: "docs",
        version: null,
        revision: 1,
        status: "unpublished",
        title: "Child",
        url: null,
        address: "/en/child",
        alternates: {},
        locales: ["en"],
        createdAt: "2027-03-01T09:00:00Z",
        updatedAt: "2027-03-01T09:00:00Z",
        publishedAt: null,
        firstPublishedAt: null,
        parent: "00000000-0000-7000-8000-000000000002",
        leases: [],
        conflicts: [],
        visibility: ["public"],
        effectiveVisibility: [],
        publishUntil: null,
        publishUntilEntry: null,
        publishUntilLocale: null,
        publishUntilFailed: null,
        publishUntilChanged: null,
        visibilityChanged: false,
    },
    fields: {
        slug: "child",
        heading: "Child",
        summary: null,
        body: { type: "doc", attrs: { schemaVersion: 1 }, content: [] },
        publishedOn: "2027-03-01",
        author: { id: "00000000-0000-7000-8000-000000000003", type: "author", sys: { title: "Kari", url: null, locale: null } },
        tags: [],
        related: null,
        hero: null,
        sections: [
            // A shared component whose entry isn't published comes back without fields.
            { key: "s1", type: "hero", sys: { ref: "00000000-0000-7000-8000-000000000004" }, fields: null },
            // An embedded component missing a required field.
            { key: "e1", type: "hero", sys: { ref: null }, fields: { raw: null, kicker: null, headline: null, background: null, callToAction: null } },
        ],
        seo: { title: null, noIndex: false, robots: null },
        social: null,
        feature: null,
        callToAction: null,
        memberNote: null,
        memberPick: null,
        editorNote: null,
        memberFile: null,
        memberNoteLine: null,
        editorNoteLine: null,
        seoLine: null,
    },
};
describe("Draft<E>", () => {
    it("types a real authoring read", () => {
        expect(draft).toEqual(wire);
    });
    it("keeps lists as lists and leaves whole values alone", () => {
        expectTypeOf().toEqualTypeOf();
        expectTypeOf().toEqualTypeOf();
        expectTypeOf().toEqualTypeOf();
        expectTypeOf().toEqualTypeOf();
    });
});
//# sourceMappingURL=draft.test.js.map