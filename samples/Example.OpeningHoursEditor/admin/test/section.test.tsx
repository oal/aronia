// The sample's section: an overview and the weekdays, each linking to the other, with the address's search values and every text in all six languages.
import { createElement, type ReactNode } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it, vi } from "vitest";

vi.mock("@aronia-cms/admin-extensions", () => ({
  useMessages: (catalogs: Record<string, Record<string, string>>) => (key: string) => catalogs["en"]?.[key] ?? key,
  SectionLink: ({ path, children, ...rest }: { path: readonly string[]; children?: ReactNode }) =>
    createElement("a", { href: `/admin/opening-hours${path.length > 0 ? `/${path.join("/")}` : ""}`, ...rest }, children),
}));

const { OpeningHoursSection } = await import("../src/Section.js");
const { messages } = await import("../src/messages.js");

describe("the opening hours section", () => {
  it("shows the overview and the weekdays, each linking to the other", () => {
    const overview = renderToStaticMarkup(createElement(OpeningHoursSection, { path: [], search: {} }));
    expect(overview).toContain("<h1>Opening hours</h1>");
    expect(overview).toContain('href="/admin/opening-hours/weekdays"');
    expect(overview).toContain("See weekdays");
    const weekdays = renderToStaticMarkup(createElement(OpeningHoursSection, { path: ["weekdays"], search: { day: "mon" } }));
    expect(weekdays).toContain("<h1>Weekdays</h1>");
    expect(weekdays).toContain('href="/admin/opening-hours"');
    expect(weekdays).toContain("Back to opening hours");
    expect(weekdays).toContain("mon");
  });

  it("shows a page for an unknown path with a way back", () => {
    const unknown = renderToStaticMarkup(createElement(OpeningHoursSection, { path: ["nope"], search: {} }));
    expect(unknown).toContain("<h1>Nothing here</h1>");
    expect(unknown).toContain('href="/admin/opening-hours"');
  });

  it("has the section's texts in all six languages", () => {
    expect(Object.keys(messages).sort()).toEqual(["da", "de", "en", "fr", "nb", "sv"]);
    for (const texts of Object.values(messages)) expect(Object.keys(texts)).toEqual(Object.keys(messages.en));
  });
});
