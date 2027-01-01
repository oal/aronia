// A section's host is a chunk of its own (docs/spec/13-admin.md#pages-that-load-when-opened, ADR 0047): while the
// chunk is slow, the section's title is shown and has the focus; a person who moves the focus keeps it. Opened from the
// menu here, by its address in section-chunk.test.tsx: a chunk loads once per file.
import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AdminExtension } from "@aronia-cms/admin-extensions";
import type { AdminExtensionConfig } from "../src/config.js";
import { extensionLoader, resetExtensionsForTests } from "../src/extensions/loader.js";
import { fakeHost, renderAt, sizeWindow } from "./harness.js";

const slow = vi.hoisted(() => {
  let release!: () => void;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  const state = { imports: 0 };
  return { gate, state, release: () => release() };
});

vi.mock("../src/extensions/sections/SectionHost.js", async () => {
  slow.state.imports++;
  await slow.gate;
  const actual = await vi.importActual<typeof import("../src/extensions/sections/SectionHost.js")>("../src/extensions/sections/SectionHost.js");
  return actual;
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

const originalImportScript = extensionLoader.importScript;

beforeEach(() => {
  sizeWindow();
  resetExtensionsForTests();
  extensionLoader.importScript = async (): Promise<{ default: AdminExtension }> => ({
    default: { section: { component: () => <h1>Inside the section</h1> } },
  });
});

afterEach(() => {
  cleanup();
  resetExtensionsForTests();
  extensionLoader.importScript = originalImportScript;
});

describe("a section opened from the menu while its host chunk is slow", () => {
  it("shows the section's title with the focus, then the section, and keeps focus the person moved", async () => {
    renderAt("/admin/settings", fakeHost(() => undefined), { extensions: [HOURS] });
    const foot = await screen.findByRole("navigation", { name: "More sections" });
    const link = within(foot).getByRole("link", { name: "Hours" });
    link.focus();
    fireEvent.click(link);
    const loading = await screen.findByTestId("section-loading", undefined, { timeout: 4000 });
    expect(slow.state.imports).toBe(1);
    const title = screen.getByRole("heading", { level: 1, name: "Hours" });
    expect(loading.contains(title)).toBe(true);
    await waitFor(() => expect(document.activeElement).toBe(title));

    const toggle = screen.getByTestId("panel-toggle");
    toggle.focus();
    slow.release();
    await screen.findByRole("heading", { level: 1, name: "Inside the section" });
    expect(screen.queryByTestId("section-loading")).toBeNull();
    expect(document.activeElement).toBe(toggle);
  });
});
