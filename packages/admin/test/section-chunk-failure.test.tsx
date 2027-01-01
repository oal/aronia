// A section's host chunk that can't load (docs/spec/13-admin.md#pages-that-load-when-opened): the admin's own page
// that says so, with Reload, and the rest of the admin stays.
import { cleanup, fireEvent, screen, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AdminExtensionConfig } from "../src/config.js";
import { resetExtensionsForTests } from "../src/extensions/loader.js";
import { fakeHost, renderAt, sizeWindow } from "./harness.js";

vi.mock("../src/extensions/sections/SectionHost.js", () => {
  throw new TypeError("Importing a module script failed.");
});

const HOURS: AdminExtensionConfig = {
  name: "hours",
  api: 1,
  base: "/admin/static/ext/hours/",
  script: "index-abc123.js",
  styles: [],
  editors: [],
  section: { titles: { en: "Hours" }, icon: "clock", operations: ["entries.find"] },
};

const page = (build: string) => `<!doctype html><meta name="aronia-config" content="{}" /><script type="module" crossorigin src="/admin/static/index-${build}.js"></script>`;

beforeEach(() => {
  sizeWindow();
  resetExtensionsForTests();
  document.querySelector("script")?.remove();
  document.head.insertAdjacentHTML("beforeend", `<script type="module" src="/admin/static/index-old.js"></script>`);
});

afterEach(() => {
  cleanup();
  resetExtensionsForTests();
  document.querySelector("script")?.remove();
  sessionStorage.clear();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe("a section whose host chunk can't load", () => {
  it("shows the admin's page with Reload, which reloads", async () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    const reload = vi.fn<() => void>();
    vi.spyOn(window.location, "reload").mockImplementation(reload);
    vi.stubGlobal("fetch", vi.fn(async () => new Response(page("old"))));
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    const notice = await screen.findByTestId("page-not-loaded");
    expect(within(notice).getByRole("heading", { level: 1, name: "Couldn't load this page" })).toBeTruthy();
    expect(notice.closest("main")).not.toBeNull();
    expect(reload).not.toHaveBeenCalled();
    fireEvent.click(within(notice).getByRole("button", { name: "Reload" }));
    expect(reload).toHaveBeenCalledTimes(1);
  });
});
