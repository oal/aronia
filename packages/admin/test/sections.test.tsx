// Admin sections from extensions (ADR 0047, docs/spec/13-admin.md#extensions): one route serves every section, with
// the extension's own path and search; the panel, Find and the trail list the sections the person has; a section
// loads with its title in focus, then its own heading; a missing script, another API version and a throw get the
// failure page; an event handler's error keeps the page; unsaved work asks before leaving.
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { useEffect, useState, type ReactNode } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AdminExtension } from "@aronia-cms/admin-extensions";
import type { AdminExtensionConfig } from "../src/config.js";
import { da } from "../src/i18n/da.js";
import { de } from "../src/i18n/de.js";
import { en } from "../src/i18n/en.js";
import { fr } from "../src/i18n/fr.js";
import { nb } from "../src/i18n/nb.js";
import { sv } from "../src/i18n/sv.js";
import { ADMIN_OWN_ADDRESSES } from "../src/components/sections.js";
import { EXTENSION_LOAD_TIMEOUT_MS, extensionLoader, resetExtensionsForTests } from "../src/extensions/loader.js";
import { EntryLink, SectionLink, useLeaveQuestion, useSectionNavigate } from "../src/extensions/runtime.js";
import { sectionSplat } from "../src/extensions/sections/runtime.js";
import type { SectionProps } from "@aronia-cms/admin-extensions";
import { accessOf, fakeHost, renderAt, sizeWindow } from "./harness.js";

const HOURS: AdminExtensionConfig = {
  name: "hours",
  api: 1,
  base: "/admin/static/ext/hours/",
  script: "index-abc123.js",
  styles: [],
  editors: [],
  section: { titles: { en: "Hours", nb: "Timer" }, icon: "clock", operations: ["entries.find"] },
};

const PAYROLL: AdminExtensionConfig = {
  name: "payroll",
  api: 1,
  base: "/admin/static/ext/payroll/",
  script: "index-def456.js",
  styles: [],
  editors: [],
  section: { titles: { en: "Payroll" }, icon: "chart", operations: ["entries.find"] },
};

const HIDDEN: AdminExtensionConfig = {
  name: "secret",
  api: 1,
  base: "/admin/static/ext/secret/",
  script: "index-789abc.js",
  styles: [],
  editors: [],
  section: { titles: { en: "Secret" }, icon: "lock", operations: ["no.one.has.this"] },
};

const originalImportScript = extensionLoader.importScript;

function serves(module: AdminExtension | unknown, requested?: string[]): void {
  extensionLoader.importScript = async (url: string) => {
    requested?.push(url);
    return { default: module };
  };
}

/** A page whose script is named as the build this tab runs. */
function runs(build: string): void {
  document.querySelector("script")?.remove();
  document.head.insertAdjacentHTML("beforeend", `<script type="module" src="/admin/static/index-${build}.js"></script>`);
}

const htmlFor = (build: string) => `<!doctype html><meta name="aronia-config" content="{}" /><script type="module" crossorigin src="/admin/static/index-${build}.js"></script>`;

function sectionOf(component: (props: SectionProps) => ReactNode): AdminExtension {
  return { section: { component } };
}

beforeEach(() => {
  sizeWindow();
  resetExtensionsForTests();
  extensionLoader.importScript = originalImportScript;
});

afterEach(() => {
  cleanup();
  resetExtensionsForTests();
  extensionLoader.importScript = originalImportScript;
  document.querySelector("script")?.remove();
  sessionStorage.clear();
  localStorage.clear();
  vi.useRealTimers();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe("a section's address", () => {
  it("gives the extension the decoded path segments and string search parameters", async () => {
    let got: SectionProps | undefined;
    serves(sectionOf((props) => {
      got = props;
      return <h1>Deep</h1>;
    }));
    renderAt("/admin/hours/my%20page/spam?tab=handled&day=mon&list=a&list=b&empty=", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByRole("heading", { level: 1, name: "Deep" });
    expect(got?.path).toEqual(["my page", "spam"]);
    expect(got?.search).toEqual({ tab: "handled", day: "mon", empty: "" });
  });

  it("keeps the section mounted when the path or the search changes", async () => {
    let mounts = 0;
    serves(sectionOf(function Pages({ path, search }) {
      useEffect(() => {
        mounts++;
      }, []);
      const go = useSectionNavigate();
      return (
        <div>
          <h1>{path[0] ?? "Root"}</h1>
          <SectionLink path={["second"]} search={{ tab: "b" }}>
            Second
          </SectionLink>
          <button type="button" onClick={() => go(["third"], { q: "x" })}>
            Third
          </button>
          <span data-testid="search">{JSON.stringify(search)}</span>
        </div>
      );
    }));
    const { router } = renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByRole("heading", { level: 1, name: "Root" });
    fireEvent.click(screen.getByRole("link", { name: "Second" }));
    await screen.findByRole("heading", { level: 1, name: "second" });
    expect(router.state.location.pathname).toBe("/hours/second");
    expect(screen.getByTestId("search").textContent).toBe('{"tab":"b"}');
    expect(mounts).toBe(1);
    fireEvent.click(screen.getByRole("button", { name: "Third" }));
    await screen.findByRole("heading", { level: 1, name: "third" });
    expect(router.state.location.pathname).toBe("/hours/third");
    expect(screen.getByTestId("search").textContent).toBe('{"q":"x"}');
    expect(mounts).toBe(1);
  });

  it("refuses a section path that would leave the section", () => {
    expect(() => sectionSplat(["..", "content"])).toThrow(/leave the extension's own section/);
    expect(() => sectionSplat(["a/b"])).toThrow(/leave the extension's own section/);
    expect(sectionSplat(["a", "b c"])).toBe("a/b c");
  });

  it("opens an entry with EntryLink", async () => {
    serves(sectionOf(() => (
      <div>
        <h1>Hours</h1>
        <EntryLink id="e-1" locale="nb" changeset="cs-1">
          Open the entry
        </EntryLink>
      </div>
    )));
    const { router } = renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    const link = await screen.findByRole("link", { name: "Open the entry" });
    expect(link.getAttribute("href")).toBe("/admin/entries/e-1?locale=nb&changeset=cs-1");
    fireEvent.click(link);
    await waitFor(() => expect(router.state.location.pathname).toBe("/entries/e-1"));
    expect(router.state.location.search).toEqual({ locale: "nb", changeset: "cs-1" });
  });
});

describe("choosing a section", () => {
  it("shows the not found page for an unknown section, or one whose operations the person lacks", async () => {
    serves(sectionOf(() => <h1>Secret page</h1>));
    renderAt("/admin/nothing", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByRole("heading", { level: 1, name: "Page not found" });
    cleanup();
    resetExtensionsForTests();
    renderAt("/admin/secret", fakeHost(() => undefined), { extensions: [HIDDEN] });
    await screen.findByRole("heading", { level: 1, name: "Page not found" });
    expect(screen.queryByRole("heading", { name: "Secret page" })).toBeNull();
  });

  it("adds registered sections to the panel and Find in order before Statistics, only for those the person has", async () => {
    serves(sectionOf(() => <h1>Hours page</h1>));
    const fullAccess = accessOf({
      permissions: ["content.read", "content.write", "content.publish", "content.visibility", "changesets.approve", "tokens.manage", "users.manage", "webhooks.manage"],
      operations: ["access.mine", "changesets.approve", "changesets.get", "changesets.list", "changesets.reject", "entries.find", "schema.get", "sites.list", "users.setPreferences", "statistics.findings"],
    });
    const host = fakeHost((call) => (call.path === "/api/authoring/v1/access" ? { status: 200, body: fullAccess } : undefined));
    renderAt("/admin/hours", host, { extensions: [HOURS, PAYROLL, HIDDEN] });
    await screen.findByRole("heading", { level: 1, name: "Hours page" });
    const foot = screen.getByRole("navigation", { name: "More sections" });
    const labels = within(foot).getAllByRole("link").map((link) => link.textContent);
    expect(labels).toEqual(["Hours", "Payroll", "Statistics", "People", "System"]);
    expect(within(foot).queryByRole("link", { name: "Secret" })).toBeNull();
    // The trail names the section while the page has no trail of its own.
    expect(within(screen.getByTestId("breadcrumbs")).getByText("Hours")).toBeTruthy();
    // Ctrl-K offers the same sections.
    fireEvent.keyDown(document.body, { key: "k", ctrlKey: true });
    const palette = await screen.findByTestId("palette");
    await waitFor(() => expect(within(palette).getByRole("option", { name: "Go to Hours" })).toBeTruthy());
    expect(within(palette).getByRole("option", { name: "Go to Payroll" })).toBeTruthy();
    expect(within(palette).queryByRole("option", { name: "Go to Secret" })).toBeNull();
  });

  it("uses the section's title in the admin's language, with English where it has no text", async () => {
    serves(sectionOf(() => <h1>Hours page</h1>));
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS], browserLanguages: ["nb-NO"] });
    await screen.findByRole("heading", { level: 1, name: "Hours page" });
    const foot = screen.getByRole("navigation", { name: "Flere seksjoner" });
    expect(within(foot).getByRole("link", { name: "Timer" })).toBeTruthy();
  });
});

describe("loading, focus and failure", () => {
  it("focuses the loading page's title, then the extension's heading, unless the person moved the focus", async () => {
    let release: (value: unknown) => void = () => undefined;
    extensionLoader.importScript = () =>
      new Promise((resolve) => {
        release = resolve;
      });
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    const loading = await screen.findByTestId("section-loading");
    const loadingHeading = within(loading).getByRole("heading", { level: 1, name: "Hours" });
    await waitFor(() => expect(document.activeElement).toBe(loadingHeading));
    expect(document.title).toBe("Hours · Aronia");
    await act(async () => {
      release({ default: sectionOf(() => <h1>Inside the section</h1>) });
    });
    const heading = await screen.findByRole("heading", { level: 1, name: "Inside the section" });
    await waitFor(() => expect(document.activeElement).toBe(heading));
    expect(screen.queryByTestId("section-loading")).toBeNull();

    // Now the person moves focus while the next section's script loads: its heading must not take it.
    cleanup();
    resetExtensionsForTests();
    extensionLoader.importScript = () =>
      new Promise((resolve) => {
        release = resolve;
      });
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByTestId("section-loading");
    const toggle = screen.getByTestId("panel-toggle");
    fireEvent.keyDown(document, { key: "Tab" });
    toggle.focus();
    await act(async () => {
      release({ default: sectionOf(() => <h1>Inside the section</h1>) });
    });
    await screen.findByRole("heading", { level: 1, name: "Inside the section" });
    expect(document.activeElement).toBe(toggle);
  });

  it("gives up after 10 seconds and shows the failure page", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    extensionLoader.importScript = () => new Promise(() => undefined);
    vi.useFakeTimers({ shouldAdvanceTime: true });
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByTestId("section-loading");
    await act(async () => {
      await vi.advanceTimersByTimeAsync(EXTENSION_LOAD_TIMEOUT_MS);
    });
    await screen.findByTestId("section-failed");
    expect(screen.getByTestId("section-failed-message").textContent).toContain("10 seconds");
    expect(errors.mock.calls.flat().map((part) => (part instanceof Error ? part.message : String(part))).join(" ")).toContain("10 seconds");
  });

  it("shows the failure page with Reload and focus when the script can't load", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    const reload = vi.fn<() => void>();
    vi.spyOn(window.location, "reload").mockImplementation(reload);
    extensionLoader.importScript = async () => {
      throw new TypeError("Importing a module script failed.");
    };
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    const failed = await screen.findByTestId("section-failed");
    const heading = within(failed).getByRole("heading", { level: 1, name: "Hours" });
    expect(screen.getByTestId("section-failed-message").textContent).toContain("Importing a module script failed.");
    await waitFor(() => expect(document.activeElement).toBe(heading));
    expect(reload).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Reload" }));
    expect(reload).toHaveBeenCalledTimes(1);
    expect(errors.mock.calls.flat().map((part) => String(part instanceof Error ? part.message : part)).join(" ")).toContain("Admin extension 'hours'");
  });

  it("reloads the admin once per build for a missing script after an upgrade, never in a loop", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    runs("old");
    vi.stubGlobal("fetch", vi.fn(async () => new Response(htmlFor("new"))));
    const reload = vi.fn<() => void>();
    vi.spyOn(window.location, "reload").mockImplementation(reload);
    extensionLoader.importScript = async () => {
      throw new TypeError("Importing a module script failed.");
    };
    const first = renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    await waitFor(() => expect(reload).toHaveBeenCalledTimes(1));
    first.unmount();
    resetExtensionsForTests();
    // A reload that came back to the same old build: the same tab must not go round again.
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByTestId("section-failed");
    expect(reload).toHaveBeenCalledTimes(1);
    expect(screen.getByRole("button", { name: "Reload" })).toBeTruthy();
    expect(errors).toHaveBeenCalled();
  });

  it("shows a failure page without Reload for another API version", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    const requested: string[] = [];
    serves(sectionOf(() => <h1>Not built for this admin</h1>), requested);
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [{ ...HOURS, api: 2 }] });
    const failed = await screen.findByTestId("section-failed");
    expect(within(failed).getByRole("heading", { level: 1, name: "Hours" })).toBeTruthy();
    expect(screen.getByTestId("section-failed-message").textContent).toContain("API 2");
    expect(screen.getByTestId("section-failed-message").textContent).toContain("API 1");
    expect(screen.queryByRole("button", { name: "Reload" })).toBeNull();
    await waitFor(() => expect(document.activeElement).toBe(within(failed).getByRole("heading", { level: 1, name: "Hours" })));
    expect(requested).toEqual([]);
    expect(errors.mock.calls.flat().map((part) => String(part instanceof Error ? part.message : part)).join(" ")).toContain("API 2");
  });

  it("shows the failure page for a throw while drawing, and keeps the rest of the admin", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    serves(sectionOf(() => {
      throw new Error("draw broke");
    }));
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    const failed = await screen.findByTestId("section-failed");
    expect(screen.getByTestId("section-failed-message").textContent).toContain("draw broke");
    await waitFor(() => expect(document.activeElement).toBe(within(failed).getByRole("heading", { level: 1, name: "Hours" })));
    expect(screen.getByTestId("panel")).toBeTruthy();
    expect(errors.mock.calls.flat().map((part) => String(part instanceof Error ? part.message : part)).join(" ")).toContain("draw broke");
  });

  it("shows the failure page for a throw in an effect", async () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    serves(sectionOf(() => {
      useEffect(() => {
        throw new Error("effect broke");
      }, []);
      return <h1>Inside the section</h1>;
    }));
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByTestId("section-failed");
    expect(screen.getByTestId("section-failed-message").textContent).toContain("effect broke");
    expect(document.activeElement).toBe(screen.getByRole("heading", { level: 1, name: "Hours" }));
  });

  it("keeps the page and what was typed when an event handler throws", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    serves(sectionOf(function Typed() {
      const [text, setText] = useState("");
      return (
        <div>
          <h1>Inside the section</h1>
          <input aria-label="Note" value={text} onChange={(event) => setText(event.target.value)} />
          <button
            type="button"
            onClick={() => {
              throw new Error("click broke");
            }}
          >
            Break
          </button>
        </div>
      );
    }));
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByRole("heading", { level: 1, name: "Inside the section" });
    const input = screen.getByRole<HTMLInputElement>("textbox", { name: "Note" });
    fireEvent.change(input, { target: { value: "Keep this text" } });
    fireEvent.click(screen.getByRole("button", { name: "Break" }));
    expect(screen.queryByTestId("section-failed")).toBeNull();
    expect(screen.getByRole("heading", { level: 1, name: "Inside the section" })).toBeTruthy();
    expect(screen.getByRole<HTMLInputElement>("textbox", { name: "Note" }).value).toBe("Keep this text");
    expect(errors.mock.calls.flat().map((part) => String(part instanceof Error ? part.message : part)).join(" ")).toContain("click broke");
  });
});

describe("leaving unsaved work", () => {
  it("asks in the admin's dialog before navigating, not for a search change alone, and asks on closing the tab", async () => {
    let mounts = 0;
    serves(sectionOf(function Unsaved({ search }: SectionProps) {
      const [dirty, setDirty] = useState(false);
      useEffect(() => {
        mounts++;
      }, []);
      useLeaveQuestion(dirty, { title: "Leave hours?", text: "Your changes are not saved.", stay: "Keep editing", leave: "Leave without saving" });
      return (
        <div>
          <h1>Unsaved page</h1>
          <button type="button" onClick={() => setDirty(true)}>
            Type something
          </button>
          <SectionLink path={[]} search={{ tab: "second" }}>
            Other tab
          </SectionLink>
          <span data-testid="search">{JSON.stringify(search)}</span>
        </div>
      );
    }));
    const { router } = renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByRole("heading", { level: 1, name: "Unsaved page" });
    const clean = new Event("beforeunload", { cancelable: true });
    window.dispatchEvent(clean);
    expect(clean.defaultPrevented).toBe(false);
    fireEvent.click(screen.getByRole("button", { name: "Type something" }));
    await waitFor(() => {
      const event = new Event("beforeunload", { cancelable: true });
      window.dispatchEvent(event);
      expect(event.defaultPrevented).toBe(true);
    });
    // A change of search alone does not ask.
    fireEvent.click(screen.getByRole("link", { name: "Other tab" }));
    await waitFor(() => expect(screen.getByTestId("search").textContent).toBe('{"tab":"second"}'));
    expect(screen.queryByRole("alertdialog")).toBeNull();
    expect(mounts).toBe(1);
    // Another path asks.
    await act(async () => {
      void router.navigate({ to: "/settings" });
    });
    const dialog = await screen.findByTestId("section-leave-dialog");
    expect(within(dialog).getByText("Leave hours?")).toBeTruthy();
    expect(within(dialog).getByText("Your changes are not saved.")).toBeTruthy();
    expect(router.state.location.pathname).toBe("/hours");
    fireEvent.click(within(dialog).getByRole("button", { name: "Keep editing" }));
    await waitFor(() => expect(screen.queryByTestId("section-leave-dialog")).toBeNull());
    expect(router.state.location.pathname).toBe("/hours");
    // Leaving goes on to the next page.
    await act(async () => {
      void router.navigate({ to: "/settings" });
    });
    const again = await screen.findByTestId("section-leave-dialog");
    fireEvent.click(within(again).getByRole("button", { name: "Leave without saving" }));
    await waitFor(() => expect(router.state.location.pathname).toBe("/settings"));
    expect(mounts).toBe(1);
  });

  it("has the section's texts in all six languages", () => {
    for (const catalog of [en, nb, da, sv, de, fr]) {
      expect(catalog["section.reload"].length).toBeGreaterThan(0);
      expect(catalog["section.failed.load"]).toContain("{reason}");
      expect(catalog["section.failed.render"]).toContain("{reason}");
      expect(catalog["section.failed.version"]).toContain("{api}");
      expect(catalog["section.failed.version"]).toContain("{supported}");
      expect(catalog["section.failed.missing"].length).toBeGreaterThan(0);
    }
  });
});

describe("the admin's own addresses", () => {
  it("matches the shared fixture, every top-level route in the router, and the static folder", () => {
    const here = dirname(fileURLToPath(import.meta.url));
    const fixture = JSON.parse(readFileSync(join(here, "../../../tests/fixtures/admin-sections/addresses.json"), "utf8")) as { reserved: string[] };
    expect(ADMIN_OWN_ADDRESSES).toEqual(fixture.reserved);
    const router = readFileSync(join(here, "../src/router.tsx"), "utf8");
    const rootRoutes = [...router.matchAll(/getParentRoute: \(\) => root,\s*path: "\/([^"/$]+)/g)].map((match) => match[1]);
    expect(new Set(rootRoutes)).toEqual(new Set(ADMIN_OWN_ADDRESSES.filter((name) => name !== "static")));
    expect(readFileSync(join(here, "../vite.config.ts"), "utf8")).toContain('assetsDir: "static"');
  });
});
