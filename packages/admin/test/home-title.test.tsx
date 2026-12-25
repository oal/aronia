import { cleanup, screen } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { titleOf } from "../src/model/title.js";
import { ago, libraryHost, people } from "../testing/fixtures.js";
import { fakeHost, renderAt } from "./harness.js";

afterEach(cleanup);

describe("Home's recently edited", () => {
  it("names an entry whose title was cleared Untitled", async () => {
    const title = titleOf(
      { titleField: "title", assetKind: null, fields: [{ key: "title", kind: "text", retired: false, requiresPermission: null, visibility: null }] },
      { title: "  " },
    );
    const base = libraryHost();
    const id = "0195f3b0-0000-7000-8000-0000000000a1";
    const host = fakeHost((call) => {
      const url = new URL(call.path, "https://cms.example.com");
      if (url.pathname === "/api/authoring/v1/entries" && url.searchParams.get("editedBy") === "me") {
        return {
          status: 200,
          body: {
            items: [
              {
                id,
                type: "article",
                locale: "en",
                title,
                status: "published",
                site: "main",
                url: null,
                locales: ["en"],
                parent: null,
                updatedAt: ago(1),
                statuses: [{ locale: "en", status: "published" }],
                lastEdit: { at: ago(1), by: people.ola },
                leases: [],
              },
            ],
            next: null,
          },
        };
      }
      return base(call);
    });
    renderAt("/admin/", host);
    const link = await screen.findByRole("link", { name: "Untitled" });
    expect(link.getAttribute("href")).toBe(`/admin/entries/${id}?locale=en`);
  });
});
