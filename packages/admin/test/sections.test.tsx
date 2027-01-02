// Admin sections from extensions (ADR 0047, docs/spec/13-admin.md#extensions): one route serves every section, with
// the extension's own path and search; the panel, Find and the trail list the sections the person has; a section
// loads with its title in focus, then its own heading; a missing script, another API version and a throw get the
// failure page; an event handler's error keeps the page; unsaved work asks before leaving.
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { StrictMode, useEffect, useState, type ReactNode } from "react";
import { RouterProvider } from "@tanstack/react-router";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AdminExtension } from "@aronia-cms/admin-extensions";
import type { AdminExtensionConfig } from "../src/config.js";
import { da } from "../src/i18n/da.js";
import { de } from "../src/i18n/de.js";
import { en } from "../src/i18n/en.js";
import { fr } from "../src/i18n/fr.js";
import { nb } from "../src/i18n/nb.js";
import { sv } from "../src/i18n/sv.js";
import { ICON_NAMES } from "../src/components/icons.js";
import { ADMIN_OWN_ADDRESSES } from "../src/components/sections.js";
import { SectionNameContext } from "../src/extensions/sections/context.js";
import { EXTENSION_LOAD_TIMEOUT_MS, extensionLoader, resetExtensionsForTests } from "../src/extensions/loader.js";
import { DocumentPage, EntryLink, SectionLink, SectionTabs, useLeaveQuestion, useSectionNavigate } from "../src/extensions/runtime.js";
import { sectionPathOf, sectionSplat } from "../src/extensions/sections/runtime.js";
import { LOADING_SIGN_MS } from "../src/extensions/sections/SectionLoading.js";
import { memoryRouter } from "../src/router.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import type { SectionProps } from "@aronia-cms/admin-extensions";
import { accessOf, fakeHost, problem, renderAt, servicesFor, sizeWindow } from "./harness.js";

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

/** What was written to the console, in one text. */
const written = (errors: { mock: { calls: unknown[][] } }) => errors.mock.calls.flat().map((part) => String(part instanceof Error ? part.message : part)).join(" ");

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
    expect(got?.search).toEqual({ tab: "handled", day: "mon", list: '["a","b"]', empty: "" });
  });

  it("gives the section the text an address has, whatever the router reads it as", async () => {
    let got: SectionProps | undefined;
    serves(sectionOf((props) => {
      got = props;
      return <h1>Typed</h1>;
    }));
    const { router } = renderAt("/admin/hours?page=2&open=true&none=null&braces={}&long=12345678901234567890&hex=12e5&zeros=007&decimal=1.50", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByRole("heading", { level: 1, name: "Typed" });
    expect(got?.search).toEqual({ page: "2", open: "true", none: "null", braces: "{}", long: "12345678901234567890", hex: "12e5", zeros: "007", decimal: "1.50" });
    // The router writes the address anew as it opens it: nothing may change there either.
    const address = new URLSearchParams(router.state.location.searchStr);
    expect(Object.fromEntries(address)).toEqual(got?.search);
  });

  it("writes a link's search as plain text, and reads the same back", async () => {
    const values = { page: "2", open: "true", none: "null", braces: "{}", list: '["a"]', quoted: '"2"', long: "12345678901234567890", hex: "12e5", words: "a b&c=d", empty: "" };
    let got: SectionProps | undefined;
    serves(sectionOf(function Links(props) {
      got = props;
      const go = useSectionNavigate();
      return (
        <div>
          <h1>Links</h1>
          <SectionLink path={["linked"]} search={values}>
            Linked
          </SectionLink>
          <button type="button" onClick={() => go(["gone"], values)}>
            Go
          </button>
        </div>
      );
    }));
    const { router } = renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    const link = await screen.findByRole("link", { name: "Linked" });
    expect(link.getAttribute("href")).toContain("?page=2&open=true&none=null&braces=%7B%7D&");
    fireEvent.click(link);
    await waitFor(() => expect(got?.path).toEqual(["linked"]));
    expect(got?.search).toEqual(values);
    fireEvent.click(screen.getByRole("button", { name: "Go" }));
    await waitFor(() => expect(got?.path).toEqual(["gone"]));
    expect(got?.search).toEqual(values);
    // And opened from the address alone, as a shared link is.
    const shared = `/admin${router.state.location.href}`;
    cleanup();
    got = undefined;
    renderAt(shared, fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByRole("heading", { level: 1, name: "Links" });
    expect((got as SectionProps | undefined)?.search).toEqual(values);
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
    expect(sectionPathOf("probe", "/admin/probe/50%25/x")).toEqual(["50%", "x"]);
    expect(sectionPathOf("probe", "/admin/probe/50%25")).toEqual(["50%"]);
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

  it("shows SectionLink's and EntryLink's tip on hover and focus, keeping one tab stop, their role and name, and navigates", async () => {
    for (const [label, to, make] of [
      ["Add a page", "/hours/linked", () => <SectionLink path={["linked"]} icon="plus" tip="Add a page" />],
      ["Edit the entry", "/entries/e-1", () => <EntryLink id="e-1" icon="pencil" tip="Edit the entry" />],
    ] as const) {
      serves(sectionOf(() => (
        <div>
          <h1>Links</h1>
          {make()}
        </div>
      )));
      const { router } = renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
      const link = await screen.findByRole("link", { name: label });
      expect(link.tagName).toBe("A");
      expect(link.tabIndex).toBe(0);
      expect(screen.getAllByRole("link", { name: label })).toHaveLength(1);

      fireEvent.pointerMove(link, { pointerType: "mouse" });
      fireEvent.pointerOver(link, { pointerType: "mouse" });
      expect((await screen.findByRole("tooltip", undefined, { timeout: 3000 })).textContent).toBe(label);
      fireEvent.pointerOut(link, { pointerType: "mouse" });
      await waitFor(() => expect(screen.queryByRole("tooltip")).toBeNull());

      fireEvent.keyDown(document.body, { key: "Tab" });
      act(() => link.focus());
      expect(document.activeElement).toBe(link);
      expect((await screen.findByRole("tooltip", undefined, { timeout: 3000 })).textContent).toBe(label);
      act(() => link.blur());
      await waitFor(() => expect(screen.queryByRole("tooltip")).toBeNull());

      fireEvent.click(link);
      await waitFor(() => expect(router.state.location.pathname).toBe(to));
      cleanup();
      resetExtensionsForTests();
    }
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
    // No sign that it loads at first: a script that is soon there would make it flash.
    expect(within(loading).queryByText("Loading…")).toBeNull();
    await within(loading).findByText("Loading…", undefined, { timeout: LOADING_SIGN_MS * 5 });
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
    expect(screen.getByTestId("section-failed-message").textContent).not.toContain("10 seconds");
    expect(written(errors)).toContain("10 seconds");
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
    expect(screen.getByTestId("section-failed-message").textContent).toContain("Couldn't load this section");
    expect(failed.textContent).not.toContain("module script");
    await waitFor(() => expect(document.activeElement).toBe(heading));
    expect(reload).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Reload" }));
    expect(reload).toHaveBeenCalledTimes(1);
    expect(written(errors)).toContain("Importing a module script failed.");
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
    expect(failed.textContent).toContain("Ask an administrator to update it.");
    expect(failed.textContent).not.toContain("API");
    expect(screen.queryByRole("button", { name: "Reload" })).toBeNull();
    await waitFor(() => expect(document.activeElement).toBe(within(failed).getByRole("heading", { level: 1, name: "Hours" })));
    expect(requested).toEqual([]);
    expect(written(errors)).toContain("API 2");
  });

  it("shows the failure page for a throw while drawing, and keeps the rest of the admin", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    serves(sectionOf(() => {
      throw new Error("draw broke");
    }));
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    const failed = await screen.findByTestId("section-failed");
    expect(failed.textContent).toContain("This section stopped working");
    expect(failed.textContent).not.toContain("draw broke");
    await waitFor(() => expect(document.activeElement).toBe(within(failed).getByRole("heading", { level: 1, name: "Hours" })));
    expect(screen.getByTestId("panel")).toBeTruthy();
    expect(written(errors)).toContain("draw broke");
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
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("heading", { level: 1, name: "Hours" })));
  });

  it("says that reloading doesn't help when the script has no section", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    serves({ editors: {} });
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    const failed = await screen.findByTestId("section-failed");
    expect(failed.textContent).toContain("It isn't set up correctly, and reloading won't help.");
    expect(screen.queryByRole("button", { name: "Reload" })).toBeNull();
    expect(written(errors)).toContain("has no section");
  });

  it("waits for a heading the section draws later, and gives it the focus", async () => {
    serves(sectionOf(function Late() {
      const [read, setRead] = useState(false);
      useEffect(() => {
        const timer = setTimeout(() => setRead(true), 150);
        return () => clearTimeout(timer);
      }, []);
      return read ? <h1>Read at last</h1> : <p>Reading</p>;
    }));
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    const heading = await screen.findByRole("heading", { level: 1, name: "Read at last" });
    await waitFor(() => expect(document.activeElement).toBe(heading));
  });

  /** A section whose page `broken` throws as it is drawn, and whose first page throws when asked to. */
  function Fragile({ path }: SectionProps) {
    const [broken, setBroken] = useState(false);
    if (broken || path[0] === "broken") throw new Error("draw broke");
    return (
      <div>
        <h1>Inside the section</h1>
        <button type="button" onClick={() => setBroken(true)}>
          Break
        </button>
      </div>
    );
  }

  it("gives the heading the focus that went with a section failing in use, whatever the person did while it loaded", async () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    let release: (value: unknown) => void = () => undefined;
    extensionLoader.importScript = () =>
      new Promise((resolve) => {
        release = resolve;
      });
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByTestId("section-loading");
    fireEvent.keyDown(document, { key: "Tab" });
    await act(async () => {
      release({ default: sectionOf(Fragile) });
    });
    const button = await screen.findByRole("button", { name: "Break" });
    button.focus();
    fireEvent.click(button);
    await screen.findByTestId("section-failed");
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("heading", { level: 1, name: "Hours" })));
    // The rest of the admin goes on.
    expect(within(screen.getByRole("navigation", { name: "More sections" })).getByRole("link", { name: "Hours" })).toBeTruthy();
  });

  it("leaves the focus where the person has it when the section fails", async () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    serves(sectionOf(Fragile));
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    const button = await screen.findByRole("button", { name: "Break" });
    const toggle = screen.getByTestId("panel-toggle");
    toggle.focus();
    fireEvent.click(button);
    await screen.findByTestId("section-failed");
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 200));
    });
    expect(document.activeElement).toBe(toggle);
  });

  it("offers the section's first page when another of its pages fails, and tries again there", async () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    serves(sectionOf(Fragile));
    const { router } = renderAt("/admin/hours/broken", fakeHost(() => undefined), { extensions: [HOURS] });
    const failed = await screen.findByTestId("section-failed");
    fireEvent.click(within(failed).getByRole("link", { name: "Go to Hours" }));
    const heading = await screen.findByRole("heading", { level: 1, name: "Inside the section" });
    expect(router.state.location.pathname).toBe("/hours");
    expect(screen.queryByTestId("section-failed")).toBeNull();
    await waitFor(() => expect(document.activeElement).toBe(heading));
    // Back to the page that failed: it is tried again, and has no way to a first page where it is the first.
    await act(async () => {
      await router.navigate({ to: "/$section/$", params: { section: "hours", _splat: "broken" } });
    });
    await screen.findByTestId("section-failed");
    cleanup();
    serves(sectionOf(Fragile));
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    fireEvent.click(await screen.findByRole("button", { name: "Break" }));
    await screen.findByTestId("section-failed");
    expect(screen.queryByTestId("section-start")).toBeNull();
  });

  it("has no switch for where edits go in a section, which says itself where its changes go", async () => {
    serves(sectionOf(() => <h1>Inside the section</h1>));
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByRole("heading", { level: 1, name: "Inside the section" });
    expect(screen.getByTestId("bar").hasAttribute("data-plain")).toBe(true);
    expect(document.title).toBe("Hours · Aronia");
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
    expect(written(errors)).toContain("click broke");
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
    const keys = Object.keys(en).filter((key) => key.startsWith("section.failed."));
    expect(keys).toHaveLength(7);
    for (const catalog of [en, nb, da, sv, de, fr] as readonly Record<string, unknown>[]) {
      // The reason is the console's: no placeholder for it, nor another technical word.
      for (const key of keys) expect(catalog[key]).toMatch(/^[^{}]+$/);
      expect(keys.map((key) => catalog[key]).join(" ")).not.toMatch(/API/);
    }
  });

  it("keeps the focus on the link that opened the leave question after staying, twenty times", async () => {
    for (let i = 0; i < 20; i++) {
      serves(sectionOf(function Unsaved() {
        useLeaveQuestion(true, { title: "Leave hours?", text: "Your changes are not saved.", stay: "Keep editing", leave: "Leave without saving" });
        return (
          <div>
            <h1>Unsaved page</h1>
            <SectionLink path={["other"]}>Other page</SectionLink>
          </div>
        );
      }));
      renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
      const link = await screen.findByRole("link", { name: "Other page" });
      link.focus();
      expect(document.activeElement).toBe(link);
      fireEvent.click(link);
      const dialog = await screen.findByTestId("section-leave-dialog");
      const stay = within(dialog).getByTestId("section-leave-stay");
      await waitFor(() => expect(document.activeElement).toBe(stay));
      fireEvent.click(stay);
      await waitFor(() => expect(screen.queryByTestId("section-leave-dialog")).toBeNull());
      await waitFor(() => expect(document.activeElement).toBe(link));
      cleanup();
      resetExtensionsForTests();
    }
  });
});

describe("going with useSectionNavigate", () => {
  function SaveThenGo({ after }: { after: "sync" | "await" }) {
    const [dirty, setDirty] = useState(true);
    const go = useSectionNavigate();
    useLeaveQuestion(dirty, { title: "Leave hours?", text: "Your changes are not saved.", stay: "Keep editing", leave: "Leave without saving" });
    return (
      <div>
        <h1>Unsaved page</h1>
        <button
          type="button"
          onClick={() => {
            if (after === "sync") {
              setDirty(false);
              go(["saved"]);
              return;
            }
            void (async () => {
              await Promise.resolve();
              setDirty(false);
              go(["saved"]);
            })();
          }}
        >
          Save
        </button>
      </div>
    );
  }

  it("goes after saving without the leave question, six times each for a synchronous handler and one after an await", async () => {
    for (const after of ["sync", "await"] as const) {
      for (let i = 0; i < 6; i++) {
        serves(sectionOf(() => <SaveThenGo after={after} />));
        const { router } = renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
        await screen.findByRole("heading", { level: 1, name: "Unsaved page" });
        fireEvent.click(screen.getByRole("button", { name: "Save" }));
        await waitFor(() => expect(router.state.location.pathname).toBe("/hours/saved"));
        expect(screen.queryByTestId("section-leave-dialog")).toBeNull();
        cleanup();
        resetExtensionsForTests();
      }
    }
  });

  it("goes on when only the dialog that called it unmounts: before, after, and after an await", async () => {
    function Dialog({ mode, onClose }: { mode: "before" | "after" | "await"; onClose: () => void }) {
      const go = useSectionNavigate();
      return (
        <button
          type="button"
          onClick={() => {
            if (mode === "before") {
              go(["before"]);
              onClose();
            } else if (mode === "after") {
              onClose();
              go(["after"]);
            } else {
              onClose();
              void (async () => {
                await Promise.resolve();
                go(["await"]);
              })();
            }
          }}
        >
          Delete
        </button>
      );
    }
    for (const mode of ["before", "after", "await"] as const) {
      serves(sectionOf(function WithDialog() {
        const [open, setOpen] = useState(true);
        return (
          <div>
            <h1>Unsaved page</h1>
            {open ? <Dialog mode={mode} onClose={() => setOpen(false)} /> : <p>Dialog closed</p>}
          </div>
        );
      }));
      const { router } = renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
      fireEvent.click(await screen.findByRole("button", { name: "Delete" }));
      await screen.findByText("Dialog closed");
      await waitFor(() => expect(router.state.location.pathname).toBe(`/hours/${mode}`));
      cleanup();
      resetExtensionsForTests();
    }
  });

  it("saves and goes once without the leave question, also in StrictMode", async () => {
    serves(sectionOf(function SaveThenGo() {
      const [dirty, setDirty] = useState(true);
      const go = useSectionNavigate();
      useLeaveQuestion(dirty, { title: "Leave hours?", text: "Your changes are not saved.", stay: "Keep editing", leave: "Leave without saving" });
      return (
        <div>
          <h1>Unsaved page</h1>
          <button
            type="button"
            onClick={() => {
              setDirty(false);
              go(["saved"]);
            }}
          >
            Save
          </button>
        </div>
      );
    }));
    const services = servicesFor(fakeHost(() => undefined), { extensions: [HOURS] });
    const router = memoryRouter("/admin/hours");
    render(
      <StrictMode>
        <FakeAdmin services={services} queries={testQueryClient()}>
          <RouterProvider router={router} />
        </FakeAdmin>
      </StrictMode>,
    );
    await screen.findByRole("heading", { level: 1, name: "Unsaved page" });
    const navigate = vi.spyOn(router, "navigate");
    fireEvent.click(screen.getByRole("button", { name: "Save" }));
    await waitFor(() => expect(router.state.location.pathname).toBe("/hours/saved"));
    expect(screen.queryByTestId("section-leave-dialog")).toBeNull();
    expect(navigate).toHaveBeenCalledTimes(1);
  });

  it("keeps one leave question when called again while it is open, and Leave goes to the newest target", async () => {
    serves(sectionOf(function Unsaved() {
      useLeaveQuestion(true, { title: "Leave hours?", text: "Your changes are not saved.", stay: "Keep editing", leave: "Leave without saving" });
      const go = useSectionNavigate();
      return (
        <div>
          <h1>Unsaved page</h1>
          <button type="button" onClick={() => go(["first"])}>
            First
          </button>
          <button type="button" onClick={() => go(["second"])}>
            Second
          </button>
        </div>
      );
    }));
    const { router } = renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByRole("heading", { level: 1, name: "Unsaved page" });
    fireEvent.click(screen.getByRole("button", { name: "First" }));
    const dialog = await screen.findByTestId("section-leave-dialog");
    expect(screen.getAllByTestId("section-leave-dialog")).toHaveLength(1);
    fireEvent.click(screen.getByRole("button", { name: "Second" }));
    await act(async () => {
      await Promise.resolve();
    });
    expect(screen.getAllByTestId("section-leave-dialog")).toHaveLength(1);
    expect(router.state.location.pathname).toBe("/hours");
    fireEvent.click(within(dialog).getByTestId("section-leave-go"));
    await waitFor(() => expect(router.state.location.pathname).toBe("/hours/second"));
    await waitFor(() => expect(screen.queryByTestId("section-leave-dialog")).toBeNull());
  });

  it("still asks when the page is unsaved, six times over", async () => {
    for (let i = 0; i < 6; i++) {
      serves(sectionOf(function Unsaved() {
        useLeaveQuestion(true, { title: "Leave hours?", text: "Your changes are not saved.", stay: "Keep editing", leave: "Leave without saving" });
        const go = useSectionNavigate();
        return (
          <div>
            <h1>Unsaved page</h1>
            <button type="button" onClick={() => go(["saved"])}>
              Go
            </button>
          </div>
        );
      }));
      const { router } = renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
      await screen.findByRole("heading", { level: 1, name: "Unsaved page" });
      fireEvent.click(screen.getByRole("button", { name: "Go" }));
      const dialog = await screen.findByTestId("section-leave-dialog");
      expect(router.state.location.pathname).toBe("/hours");
      fireEvent.click(within(dialog).getByTestId("section-leave-stay"));
      await waitFor(() => expect(screen.queryByTestId("section-leave-dialog")).toBeNull());
      cleanup();
      resetExtensionsForTests();
    }
  });

  it("goes to the last target when called twice in a row", async () => {
    const seen: string[] = [];
    serves(sectionOf(function Twice({ path }: SectionProps) {
      useEffect(() => {
        if (path[0] !== undefined) seen.push(path[0]);
      }, [path]);
      const go = useSectionNavigate();
      return (
        <div>
          <h1>Root</h1>
          <button
            type="button"
            onClick={() => {
              go(["first"]);
              go(["second"]);
            }}
          >
            Twice
          </button>
        </div>
      );
    }));
    const { router } = renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByRole("heading", { level: 1, name: "Root" });
    fireEvent.click(screen.getByRole("button", { name: "Twice" }));
    await waitFor(() => expect(router.state.location.pathname).toBe("/hours/second"));
    expect(seen).toEqual(["second"]);
  });

  it("doesn't navigate when the section unmounts before the navigation runs", async () => {
    serves(sectionOf(function Leaving() {
      const go = useSectionNavigate();
      return (
        <div>
          <h1>Root</h1>
          <button type="button" onClick={() => go(["gone"])}>
            Go
          </button>
        </div>
      );
    }));
    const { router, unmount } = renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByRole("heading", { level: 1, name: "Root" });
    fireEvent.click(screen.getByRole("button", { name: "Go" }));
    unmount();
    await act(async () => {
      await Promise.resolve();
    });
    expect(router.state.location.pathname).toBe("/hours");
  });

  it("goes once per call, also in StrictMode and for the same target twice in a row", async () => {
    serves(sectionOf(function Same() {
      const go = useSectionNavigate();
      return (
        <div>
          <h1>Root</h1>
          <button type="button" onClick={() => go(["same"])}>
            Same
          </button>
        </div>
      );
    }));
    const services = servicesFor(fakeHost(() => undefined), { extensions: [HOURS] });
    const router = memoryRouter("/admin/hours");
    render(
      <StrictMode>
        <FakeAdmin services={services} queries={testQueryClient()}>
          <RouterProvider router={router} />
        </FakeAdmin>
      </StrictMode>,
    );
    await screen.findByRole("heading", { level: 1, name: "Root" });
    const navigate = vi.spyOn(router, "navigate");
    fireEvent.click(screen.getByRole("button", { name: "Same" }));
    await waitFor(() => expect(router.state.location.pathname).toBe("/hours/same"));
    expect(navigate).toHaveBeenCalledTimes(1);
    fireEvent.click(screen.getByRole("button", { name: "Same" }));
    await waitFor(() => expect(navigate).toHaveBeenCalledTimes(2));
  });

  it("doesn't go again when the section changes after it went", async () => {
    function Go() {
      const go = useSectionNavigate();
      return (
        <button type="button" onClick={() => go(["same"])}>
          Go
        </button>
      );
    }
    serves(sectionOf(function Switching() {
      const [name, setName] = useState("hours");
      return (
        <SectionNameContext.Provider value={name}>
          <h1>Root</h1>
          <Go />
          <button type="button" onClick={() => setName("payroll")}>
            Switch
          </button>
        </SectionNameContext.Provider>
      );
    }));
    const { router } = renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByRole("heading", { level: 1, name: "Root" });
    const navigate = vi.spyOn(router, "navigate");
    fireEvent.click(screen.getByRole("button", { name: "Go" }));
    await waitFor(() => expect(router.state.location.pathname).toBe("/hours/same"));
    expect(navigate).toHaveBeenCalledTimes(1);
    fireEvent.click(screen.getByRole("button", { name: "Switch" }));
    await act(async () => {
      await Promise.resolve();
    });
    expect(navigate).toHaveBeenCalledTimes(1);
    expect(router.state.location.pathname).toBe("/hours/same");
  });
});

describe("access that can't be read", () => {
  it("shows the problem with a way to try again instead of the not found page", async () => {
    let down = true;
    const host = fakeHost((call) => {
      if (down && call.path === "/api/authoring/v1/access") {
        return problem(503, "unavailable", "unavailable", "The CMS isn't available.", "Try again in a moment.");
      }
      return undefined;
    });
    serves(sectionOf(() => <h1>Inside the section</h1>));
    renderAt("/admin/hours", host, { extensions: [HOURS] });
    const failed = await screen.findByTestId("section-access-failed");
    expect(within(failed).queryByRole("heading", { level: 1, name: "Page not found" })).toBeNull();
    expect(within(failed).getByRole("alert")).toBeTruthy();
    down = false;
    fireEvent.click(within(failed).getByTestId("section-access-retry"));
    await screen.findByRole("heading", { level: 1, name: "Inside the section" });
  });
});

describe("a section's tabs and trail", () => {
  it("marks the current tab from the address, and a tab change remounts nothing", async () => {
    let mounts = 0;
    serves(sectionOf(function Pages({ path }: SectionProps) {
      useEffect(() => {
        mounts++;
      }, []);
      const page = path[0] === "week" ? (path[1] === "detail" ? "Week detail" : "Week") : "Overview";
      return (
        <DocumentPage title={page}>
          <SectionTabs
            label="Hours sections"
            tabs={[
              { label: "Overview", path: [], testId: "tab-overview" },
              { label: "Week", path: ["week"], testId: "tab-week" },
              { label: "Week detail", path: ["week", "detail"], testId: "tab-detail" },
            ]}
          />
          <p>Page body</p>
        </DocumentPage>
      );
    }));
    const { router } = renderAt("/admin/hours/week/detail?filter=open", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByRole("heading", { level: 1, name: "Week detail" });
    const tabs = screen.getByRole("navigation", { name: "Hours sections" });
    expect(within(tabs).getByTestId("tab-detail").getAttribute("aria-current")).toBe("page");
    expect(tabs.querySelectorAll('[aria-current="page"]')).toHaveLength(1);
    expect(within(tabs).getByTestId("tab-week").getAttribute("href")).toBe("/admin/hours/week");
    fireEvent.click(within(tabs).getByTestId("tab-week"));
    await screen.findByRole("heading", { level: 1, name: "Week" });
    expect(router.state.location.pathname).toBe("/hours/week");
    expect(screen.getByRole("navigation", { name: "Hours sections" }).querySelectorAll('[aria-current="page"]')).toHaveLength(1);
    expect(mounts).toBe(1);
  });

  it("marks the tab below a percent-encoded segment from the section's decoded path", async () => {
    for (const at of ["/admin/hours/50%25/x", "/admin/hours/50%25"]) {
      serves(sectionOf(() => (
        <DocumentPage title="Page">
          <SectionTabs
            label="Hours sections"
            tabs={[
              { label: "Root", path: [], testId: "tab-root" },
              { label: "Half", path: ["50%"], testId: "tab-half" },
            ]}
          />
        </DocumentPage>
      )));
      renderAt(at, fakeHost(() => undefined), { extensions: [HOURS] });
      const tabs = await screen.findByRole("navigation", { name: "Hours sections" });
      expect(within(tabs).getByTestId("tab-half").getAttribute("aria-current")).toBe("page");
      expect(within(tabs).getByTestId("tab-root").getAttribute("aria-current")).toBeNull();
      cleanup();
      resetExtensionsForTests();
    }
  });

  it("puts the section's title first in the trail, linked to its first page, and leaves a step without a path as words", async () => {
    serves(sectionOf(() => (
      <DocumentPage title="Detail" trail={[{ label: "Week", path: ["week"] }, { label: "Notes" }]}>
        <p>Page body</p>
      </DocumentPage>
    )));
    renderAt("/admin/hours/week/detail", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByRole("heading", { level: 1, name: "Detail" });
    const crumbs = screen.getByTestId("breadcrumbs");
    expect(within(crumbs).getByRole("link", { name: "Hours" }).getAttribute("href")).toBe("/admin/hours");
    expect(within(crumbs).getByRole("link", { name: "Week" }).getAttribute("href")).toBe("/admin/hours/week");
    expect(within(crumbs).getByText("Notes")).toBeTruthy();
    expect(within(crumbs).queryByRole("link", { name: "Notes" })).toBeNull();
    expect(within(crumbs).getByText("Detail").getAttribute("aria-current")).toBe("page");
  });

  it("does not show the section's title twice on its first page", async () => {
    serves(sectionOf(() => (
      <DocumentPage title="Hours">
        <p>Page body</p>
      </DocumentPage>
    )));
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByRole("heading", { level: 1, name: "Hours" });
    const crumbs = screen.getByTestId("breadcrumbs");
    expect(crumbs.textContent).toBe("Hours");
    expect(within(crumbs).queryByRole("link")).toBeNull();
  });

  it("asks before leaving unsaved work on a tab", async () => {
    let mounts = 0;
    serves(sectionOf(function Unsaved({ path }: SectionProps) {
      useEffect(() => {
        mounts++;
      }, []);
      useLeaveQuestion(true, { title: "Leave hours?", text: "Your changes are not saved.", stay: "Keep editing", leave: "Leave without saving" });
      return (
        <DocumentPage title={path[0] === "week" ? "Week" : "Overview"}>
          <SectionTabs
            label="Hours sections"
            tabs={[
              { label: "Overview", path: [] },
              { label: "Week", path: ["week"] },
            ]}
          />
        </DocumentPage>
      );
    }));
    const { router } = renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    await screen.findByRole("heading", { level: 1, name: "Overview" });
    const tabs = screen.getByRole("navigation", { name: "Hours sections" });
    fireEvent.click(within(tabs).getByRole("link", { name: "Week" }));
    const dialog = await screen.findByTestId("section-leave-dialog");
    expect(within(dialog).getByText("Leave hours?")).toBeTruthy();
    expect(router.state.location.pathname).toBe("/hours");
    fireEvent.click(within(dialog).getByRole("button", { name: "Keep editing" }));
    await waitFor(() => expect(screen.queryByTestId("section-leave-dialog")).toBeNull());
    fireEvent.click(within(tabs).getByRole("link", { name: "Week" }));
    const again = await screen.findByTestId("section-leave-dialog");
    fireEvent.click(within(again).getByRole("button", { name: "Leave without saving" }));
    await waitFor(() => expect(router.state.location.pathname).toBe("/hours/week"));
    expect(mounts).toBe(1);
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

  it("has every shared section icon in the admin's icons", () => {
    const here = dirname(fileURLToPath(import.meta.url));
    const fixture = JSON.parse(readFileSync(join(here, "../../../tests/fixtures/admin-sections/icons.json"), "utf8")) as { icons: string[] };
    expect(fixture.icons.filter((name) => !(ICON_NAMES as readonly string[]).includes(name))).toEqual([]);
  });
});
