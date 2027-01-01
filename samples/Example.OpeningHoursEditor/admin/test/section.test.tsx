// The sample's section: its pages link to each other, and its search says which days show.
import { createElement, type ReactNode } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it, vi } from "vitest";

vi.mock("@aronia-cms/admin-extensions", () => ({
  useAdminLanguage: () => "en",
  useMessages: (catalogs: Record<string, Record<string, string>>) => (key: string) => catalogs["en"]?.[key] ?? key,
  SectionLink: ({ path, search = {}, children }: { path: readonly string[]; search?: Record<string, string>; children?: ReactNode }) =>
    createElement("a", { href: `/${path.join("/")}?${new URLSearchParams(search).toString()}` }, children),
}));

const { OpeningHoursSection } = await import("../src/Section.js");

const page = (path: readonly string[], search: Record<string, string> = {}) => renderToStaticMarkup(createElement(OpeningHoursSection, { path, search }));

describe("the opening hours section", () => {
  it("links its first page to the usual week, and back", () => {
    expect(page([])).toContain("Opening hours</h1>");
    expect(page([])).toContain('href="/week?"');
    expect(page(["week"])).toContain("The usual week</h1>");
    expect(page(["week"])).toContain('href="/?"');
  });

  it("shows every day, or the open ones where the address says so", () => {
    expect(page(["week"])).toMatch(/Friday.*9:00\sAM to 5:00\sPM.*Saturday.*Closed/u);
    expect(page(["week"])).toContain('href="/week?open=true"');
    expect(page(["week"], { open: "true" })).toContain("Friday");
    expect(page(["week"], { open: "true" })).not.toContain("Saturday");
  });

  it("says that an address isn't there, with a way back", () => {
    for (const path of [["nope"], ["week", "more"]]) {
      expect(page(path)).toContain("Page not found</h1>");
      expect(page(path)).toContain('href="/?"');
    }
  });
});
