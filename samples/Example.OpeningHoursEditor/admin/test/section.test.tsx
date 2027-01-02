// The sample's section: its tabs link its pages, and its search says which days show.
import { createElement, type ReactNode } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it, vi } from "vitest";

interface Tab {
  label: string;
  path?: readonly string[];
  search?: Record<string, string>;
}

const href = (path: readonly string[], search: Record<string, string> = {}) => `/${path.join("/")}?${new URLSearchParams(search).toString()}`;

vi.mock("@aronia-cms/admin-extensions", () => ({
  useAdminLanguage: () => "en",
  useFormats: () => ({ day: () => "1 Jan" }),
  useMessages: (catalogs: Record<string, Record<string, string>>) => (key: string) => catalogs["en"]?.[key] ?? key,
  SectionLink: ({ path, search = {}, children }: { path: readonly string[]; search?: Record<string, string>; children?: ReactNode }) =>
    createElement("a", { href: href(path, search) }, children),
  SectionTabs: ({ label, tabs }: { label: string; tabs: readonly Tab[] }) =>
    createElement(
      "nav",
      { "aria-label": label },
      tabs.map((tab, index) => createElement("a", { key: index, href: href(tab.path ?? [], tab.search) }, tab.label)),
    ),
  DocumentPage: ({ title, description, children }: { title: string; description?: ReactNode; children?: ReactNode }) =>
    createElement("article", null, createElement("h1", null, title), description ? createElement("p", null, description) : null, children),
}));

const { OpeningHoursSection } = await import("../src/Section.js");

const page = (path: readonly string[], search: Record<string, string> = {}) => renderToStaticMarkup(createElement(OpeningHoursSection, { path, search }));

describe("the opening hours section", () => {
  it("has tabs to its first page and to the usual week", () => {
    expect(page([])).toContain("Opening hours</h1>");
    expect(page([])).toContain('href="/?"');
    expect(page([])).toContain('href="/week?"');
    expect(page([])).toContain("1 Jan:");
    expect(page(["week"])).toContain("The usual week</h1>");
    expect(page(["week"])).toContain('aria-label="Opening hours"');
  });

  it("shows every day, or the open ones where the address says so", () => {
    expect(page(["week"])).toMatch(/Friday.*9:00\sAM to 5:00\sPM.*Saturday.*Closed/u);
    expect(page(["week"])).toContain('href="/week?open=true"');
    expect(page(["week"], { open: "true" })).toContain("Friday");
    expect(page(["week"], { open: "true" })).not.toContain("Saturday");
  });

  it("says that an address isn't there", () => {
    for (const path of [["nope"], ["week", "more"]]) {
      expect(page(path)).toContain("Page not found</h1>");
      expect(page(path)).toContain("Opening hours has no page at this address.");
      expect(page(path)).toContain('href="/week?"');
    }
  });
});
