// What an extension's section asks the admin about the person's choices (docs/spec/13-admin.md#extensions):
// the chosen site from useChosenSite, where edits go from useWorkingIn, and reading content again with
// useRefreshAdmin and useChangeCount, through the real SectionHost.
import { useQuery } from "@tanstack/react-query";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { useEffect, useRef, useState, type ReactNode } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AdminExtension, ChosenSite, EditorProps, SectionProps, WorkingIn } from "@aronia-cms/admin-extensions";
import { useSite, useWorkingIn as useAdminWorkingIn } from "../src/app.js";
import type { AdminExtensionConfig } from "../src/config.js";
import { FormSections } from "../src/editor/Form.js";
import { resetExtensionEditorsForTests, resetExtensionReportsForTests } from "../src/extensions/ExtensionFieldEditor.js";
import { extensionLoader, resetExtensionsForTests } from "../src/extensions/loader.js";
import { SectionNameContext } from "../src/extensions/sections/context.js";
import { useChangeCount, useChosenSite, useRefreshAdmin, useSectionNavigate, useWorkingIn } from "../src/extensions/runtime.js";
import { fakeHost, problem, renderAt, servicesFor, sizeWindow, type Call, type Handler } from "./harness.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { formHost, ScratchForm, type Scratch } from "../testing/editorStory.js";
import { changesets, ids, libraryHost } from "../testing/fixtures.js";
import { StoryRouter } from "../testing/StoryRouter.js";

const BASE = "/api/authoring/v1";
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;
const HOURS_ENTRY = ids.hours;

const CHOICES: AdminExtensionConfig = {
  name: "choices",
  api: 1,
  base: "/admin/static/ext/choices/",
  script: "index-choices.js",
  styles: [],
  editors: ["choices"],
  section: { titles: { en: "Choices", nb: "Valg" }, icon: "clock", operations: ["entries.find"] },
};

const originalImportScript = extensionLoader.importScript;
let workingRenders: WorkingIn[] = [];

function choicesModule(): AdminExtension {
  return {
    section: {
      component: function ChoicesSection({ path, search }: SectionProps) {
        const chosen = useChosenSite();
        const working = useWorkingIn();
        const adminWorking = useAdminWorkingIn();
        workingRenders.push(working);
        const count = useChangeCount();
        const refresh = useRefreshAdmin();
        const go = useSectionNavigate();
        const [asked, setAsked] = useState("");
        const reads = useRef(0);
        const observed = useQuery({ queryKey: ["changeset", "observed"], queryFn: async () => ++reads.current });
        // The address example of the README: another site drops an entry from the search, with no step in history.
        const before = useRef<string | null>(null);
        useEffect(() => {
          if (chosen.site === null) return;
          const was = before.current;
          before.current = chosen.site;
          if (was === null || was === chosen.site) return;
          const { entry, ...rest } = search;
          if (entry !== undefined) go(path, rest, { replace: true });
        }, [chosen.site, path, search, go]);
        const ask = (entry: string | null, name: string) => {
          void working.layerFor(entry).then(
            (layer) => setAsked(`${name}:${layer}`),
            (error: unknown) => setAsked(`${name}:error:${error instanceof Error ? error.message : String(error)}`),
          );
        };
        return (
          <div>
            <h1>Choices</h1>
            <output data-testid="chosen">{JSON.stringify({ ready: chosen.ready, site: chosen.site, allSites: chosen.allSites, sites: chosen.sites })}</output>
            <output data-testid="working">{JSON.stringify({ changeset: working.changeset, shownNew: working.layerShown(null), shownHours: working.layerShown(HOURS_ENTRY) })}</output>
            <output data-testid="count">{count}</output>
            <output data-testid="observed">{observed.data ?? ""}</output>
            <output data-testid="address">{JSON.stringify({ path, search })}</output>
            <output data-testid="asked">{asked}</output>
            <button type="button" data-testid="choose-main" onClick={() => chosen.choose("main")}>
              Choose main
            </button>
            <button type="button" data-testid="choose-events" onClick={() => chosen.choose("events")}>
              Choose events
            </button>
            <button type="button" data-testid="choose-unknown" onClick={() => chosen.choose("unknown")}>
              Choose unknown
            </button>
            <button type="button" data-testid="layer-new" onClick={() => ask(null, "new")}>
              Layer for new
            </button>
            <button type="button" data-testid="layer-hours" onClick={() => ask(HOURS_ENTRY, "hours")}>
              Layer for hours
            </button>
            <button type="button" data-testid="refresh" onClick={() => refresh("observed")}>
              Refresh
            </button>
            <button type="button" data-testid="work-in-april" onClick={() => void adminWorking.setChangeset(changesets.april)}>
              Work in April
            </button>
            <button type="button" data-testid="work-in-shared" onClick={() => void adminWorking.setChangeset(null)}>
              Work in the shared draft
            </button>
          </div>
        );
      },
    },
  };
}

function showSection(
  handler: Handler,
  options: { path?: string; workIn?: string; site?: string; browserLanguages?: readonly string[] } = {},
) {
  if (options.workIn !== undefined) sessionStorage.setItem("aronia:working-in", options.workIn);
  if (options.site !== undefined) sessionStorage.setItem("aronia:site", options.site);
  extensionLoader.importScript = async () => ({ default: choicesModule() });
  return renderAt(options.path ?? "/admin/choices", fakeHost(handler), {
    extensions: [CHOICES],
    ...(options.browserLanguages ? { browserLanguages: options.browserLanguages } : {}),
  });
}

const readChosen = (): ChosenSite => JSON.parse(screen.getByTestId("chosen").textContent ?? "{}") as ChosenSite;
const readWorking = (): { changeset: string | null; shownNew: string | null; shownHours: string | null } =>
  JSON.parse(screen.getByTestId("working").textContent ?? "{}") as { changeset: string | null; shownNew: string | null; shownHours: string | null };
const readAddress = (): { path: string[]; search: Record<string, string> } => JSON.parse(screen.getByTestId("address").textContent ?? "{}") as { path: string[]; search: Record<string, string> };

async function chooseInSwitcher(name: string): Promise<void> {
  const switcher = screen.getAllByTestId("site-switcher")[0]!;
  fireEvent.click(within(switcher).getByRole("button"));
  fireEvent.click(await screen.findByRole("option", { name }));
}

beforeEach(() => {
  sizeWindow();
  resetExtensionsForTests();
  resetExtensionEditorsForTests();
  resetExtensionReportsForTests();
  extensionLoader.importScript = originalImportScript;
  workingRenders = [];
});

afterEach(() => {
  cleanup();
  resetExtensionsForTests();
  resetExtensionEditorsForTests();
  resetExtensionReportsForTests();
  extensionLoader.importScript = originalImportScript;
  workingRenders = [];
  sessionStorage.clear();
  localStorage.clear();
  vi.restoreAllMocks();
});

describe("useChosenSite", () => {
  it("is not ready while the sites are read, then names all readable sites", async () => {
    let release: () => void = () => undefined;
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    const base = libraryHost({ twoSites: true });
    const host: Handler = async (call) => {
      if (pathOf(call) === `${BASE}/sites`) await held;
      return base(call);
    };
    showSection(host, { site: "events" });
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    expect(readChosen()).toEqual({ ready: false, site: null, allSites: false, sites: [] });
    await act(async () => release());
    await waitFor(() => expect(readChosen().ready).toBe(true));
    expect(readChosen()).toEqual({
      ready: true,
      site: "events",
      allSites: false,
      sites: [
        { id: "main", label: "Library" },
        { id: "events", label: "Events" },
      ],
    });
  });

  it("shows All sites when several sites are readable and none is chosen", async () => {
    showSection(libraryHost({ twoSites: true }));
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readChosen().ready).toBe(true));
    expect(readChosen()).toEqual({
      ready: true,
      site: null,
      allSites: true,
      sites: [
        { id: "main", label: "Library" },
        { id: "events", label: "Events" },
      ],
    });
  });

  it("shows the one site when the host serves one", async () => {
    showSection(libraryHost());
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readChosen().ready).toBe(true));
    expect(readChosen()).toEqual({ ready: true, site: "main", allSites: false, sites: [{ id: "main", label: "Library" }] });
  });

  it("names a chosen site and keeps only the sites the person reads", async () => {
    showSection(libraryHost({ twoSites: true, oneSiteAccess: true }));
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readChosen().ready).toBe(true));
    expect(readChosen()).toEqual({ ready: true, site: "main", allSites: false, sites: [{ id: "main", label: "Library" }] });
  });

  it("labels the sites in the admin's language", async () => {
    showSection(libraryHost({ twoSites: true }), { site: "events", browserLanguages: ["nb-NO"] });
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readChosen().ready).toBe(true));
    expect(readChosen()).toEqual({
      ready: true,
      site: "events",
      allSites: false,
      sites: [
        { id: "main", label: "Biblioteket" },
        { id: "events", label: "Arrangementer" },
      ],
    });
  });

  it("moves the switcher when choosing a site, and ignores an unknown id with a console error", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    showSection(libraryHost({ twoSites: true }), { site: "main" });
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readChosen().ready).toBe(true));
    expect(readChosen().site).toBe("main");
    fireEvent.click(screen.getByTestId("choose-events"));
    await waitFor(() => expect(readChosen().site).toBe("events"));
    expect(readChosen().allSites).toBe(false);
    expect(sessionStorage.getItem("aronia:site")).toBe("events");
    expect(screen.getAllByTestId("site-switcher")[0]!.textContent).toContain("Events");

    const before = readChosen();
    fireEvent.click(screen.getByTestId("choose-unknown"));
    expect(readChosen()).toEqual(before);
    expect(sessionStorage.getItem("aronia:site")).toBe("events");
    expect(errors.mock.calls.flat().map((part) => String(part)).join(" ")).toContain("unknown");
  });

  it("is not ready while access.mine is read, even when the site is known", async () => {
    let release: () => void = () => undefined;
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    const base = libraryHost({ twoSites: true });
    const host: Handler = async (call) => {
      if (pathOf(call) === `${BASE}/access`) await held;
      return base(call);
    };
    sessionStorage.setItem("aronia:site", "main");
    renderProbe(host);
    await waitFor(() => expect(readAdminSite()).toEqual({ ready: true, site: "main", allSites: false }));
    expect(readChosen()).toEqual({ ready: false, site: null, allSites: false, sites: [] });
    await act(async () => release());
    await waitFor(() => expect(readChosen().ready).toBe(true));
    expect(readChosen()).toEqual({
      ready: true,
      site: "main",
      allSites: false,
      sites: [
        { id: "main", label: "Library" },
        { id: "events", label: "Events" },
      ],
    });
  });

  it("gives no site when the chosen site is one the person can't read", async () => {
    showSection(libraryHost({ twoSites: true, oneSiteAccess: true }), { site: "events" });
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readChosen().ready).toBe(true));
    expect(readChosen()).toEqual({ ready: true, site: null, allSites: false, sites: [{ id: "main", label: "Library" }] });
  });

  it("is ready with no sites and the admin's site when access.mine failed", async () => {
    const base = libraryHost({ twoSites: true });
    const host: Handler = (call) =>
      pathOf(call) === `${BASE}/access` ? problem(503, "unavailable", "unavailable", "The CMS isn't available.", "Try again in a moment.") : base(call);
    renderProbe(host);
    await waitFor(() => expect(readChosen().ready).toBe(true));
    expect(readChosen()).toEqual({ ready: true, site: "main", allSites: false, sites: [] });
    expect(readAdminSite()).toEqual({ ready: true, site: "main", allSites: false });
  });

  it("is ready with no sites when sites.list failed", async () => {
    const base = libraryHost({ twoSites: true });
    const host: Handler = (call) =>
      pathOf(call) === `${BASE}/sites` ? problem(503, "unavailable", "unavailable", "The CMS isn't available.", "Try again in a moment.") : base(call);
    showSection(host);
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readChosen().ready).toBe(true));
    expect(readChosen()).toEqual({ ready: true, site: null, allSites: false, sites: [] });
  });

  it("is ready with no site when the host serves no site", async () => {
    const base = libraryHost({ twoSites: true });
    const host: Handler = (call) => (pathOf(call) === `${BASE}/sites` ? { status: 200, body: { items: [] } } : base(call));
    showSection(host);
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readChosen().ready).toBe(true));
    expect(readChosen()).toEqual({ ready: true, site: null, allSites: false, sites: [] });
  });
});

function SiteProbe(): ReactNode {
  const chosen = useChosenSite();
  const admin = useSite();
  return (
    <>
      <output data-testid="chosen">{JSON.stringify({ ready: chosen.ready, site: chosen.site, allSites: chosen.allSites, sites: chosen.sites })}</output>
      <output data-testid="admin-site">{JSON.stringify({ ready: admin.ready, site: admin.site, allSites: admin.allSites })}</output>
    </>
  );
}

function readAdminSite(): { ready: boolean; site: string | null; allSites: boolean } {
  return JSON.parse(screen.getByTestId("admin-site").textContent ?? "{}") as { ready: boolean; site: string | null; allSites: boolean };
}

function renderProbe(handler: Handler) {
  return render(
    <FakeAdmin services={servicesFor(fakeHost(handler), { browserLanguages: ["en-US"] })} queries={testQueryClient()}>
      <SectionNameContext.Provider value="choices">
        <SiteProbe />
      </SectionNameContext.Provider>
    </FakeAdmin>,
  );
}

describe("address changes and replace", () => {
  it("drops entry from the search when the site changes, keeps the rest and adds no step to history", async () => {
    const { router } = showSection(libraryHost({ twoSites: true }), { site: "main", path: "/admin/choices/where?entry=e1&days=30" });
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readChosen().ready).toBe(true));
    const steps = router.history.length;
    fireEvent.click(screen.getByTestId("choose-events"));
    await waitFor(() => expect(readAddress().search).toEqual({ days: "30" }));
    expect(readAddress().path).toEqual(["where"]);
    expect(router.history.length).toBe(steps);
  });

  it("drops entry when the site goes through All sites, and keeps it when the site comes back", async () => {
    const { router } = showSection(libraryHost({ twoSites: true }), { site: "main", path: "/admin/choices/where?entry=e1&days=30" });
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readChosen().ready).toBe(true));
    const steps = router.history.length;
    await chooseInSwitcher("All sites");
    await waitFor(() => expect(readChosen().allSites).toBe(true));
    expect(readAddress().search).toEqual({ entry: "e1", days: "30" });
    fireEvent.click(screen.getByTestId("choose-events"));
    await waitFor(() => expect(readAddress().search).toEqual({ days: "30" }));
    expect(router.history.length).toBe(steps);
  });

  it("keeps entry on main, All sites, main", async () => {
    const { router } = showSection(libraryHost({ twoSites: true }), { site: "main", path: "/admin/choices/where?entry=e1&days=30" });
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readChosen().ready).toBe(true));
    const steps = router.history.length;
    await chooseInSwitcher("All sites");
    await waitFor(() => expect(readChosen().allSites).toBe(true));
    fireEvent.click(screen.getByTestId("choose-main"));
    await waitFor(() => expect(readChosen().site).toBe("main"));
    expect(readAddress().search).toEqual({ entry: "e1", days: "30" });
    expect(router.history.length).toBe(steps);
  });
});

describe("useWorkingIn", () => {
  it("works in the shared draft when no changeset is open", async () => {
    showSection(libraryHost());
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readWorking()).toEqual({ changeset: null, shownNew: null, shownHours: null }));
    fireEvent.click(screen.getByTestId("layer-new"));
    await waitFor(() => expect(screen.getByTestId("asked").textContent).toBe("new:null"));
    fireEvent.click(screen.getByTestId("layer-hours"));
    await waitFor(() => expect(screen.getByTestId("asked").textContent).toBe("hours:null"));
  });

  it("names an open changeset and sends every write to it", async () => {
    showSection(libraryHost(), { workIn: changesets.april });
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readWorking()).toEqual({ changeset: changesets.april, shownNew: changesets.april, shownHours: changesets.april }));
    fireEvent.click(screen.getByTestId("layer-new"));
    await waitFor(() => expect(screen.getByTestId("asked").textContent).toBe(`new:${changesets.april}`));
    fireEvent.click(screen.getByTestId("layer-hours"));
    await waitFor(() => expect(screen.getByTestId("asked").textContent).toBe(`hours:${changesets.april}`));
  });

  it("gives the shared draft for a new entry in a changeset in review, and its id for an entry in it", async () => {
    showSection(libraryHost(), { workIn: changesets.newsletter });
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readWorking()).toEqual({ changeset: changesets.newsletter, shownNew: null, shownHours: changesets.newsletter }));
    fireEvent.click(screen.getByTestId("layer-new"));
    await waitFor(() => expect(screen.getByTestId("asked").textContent).toBe("new:null"));
    fireEvent.click(screen.getByTestId("layer-hours"));
    await waitFor(() => expect(screen.getByTestId("asked").textContent).toBe(`hours:${changesets.newsletter}`));
  });

  it("names a changeset sent since it was last read in layerShown, and gives the shared draft from layerFor", async () => {
    const base = libraryHost();
    let sent = false;
    const host: Handler = (call) => {
      const answer = base(call);
      if (!sent || pathOf(call) !== `${BASE}/changesets/${changesets.april}` || call.method !== "GET") return answer;
      return {
        status: 200,
        body: {
          id: changesets.april,
          title: "April program",
          description: null,
          kind: "named",
          state: "in_review",
          owner: { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" },
          publishAt: null,
          version: 3,
          contentHash: "c0ffee",
          createdAt: "2026-12-01T00:00:00Z",
          updatedAt: "2026-12-01T00:00:00Z",
          publishedAt: null,
          reviewRequestedAt: "2026-12-02T00:00:00Z",
          authors: [],
          entries: [],
          sites: ["main"],
        },
      };
    };
    showSection(host, { workIn: changesets.april });
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readWorking()).toEqual({ changeset: changesets.april, shownNew: changesets.april, shownHours: changesets.april }));
    sent = true;
    fireEvent.click(screen.getByTestId("layer-new"));
    await waitFor(() => expect(screen.getByTestId("asked").textContent).toBe("new:null"));
  });

  it("rejects layerFor when changesets.get fails", async () => {
    const base = libraryHost();
    let fail = false;
    const host: Handler = (call) =>
      fail && pathOf(call) === `${BASE}/changesets/${changesets.april}` && call.method === "GET"
        ? problem(503, "unavailable", "unavailable", "The CMS isn't available.", "Try again in a moment.")
        : base(call);
    showSection(host, { workIn: changesets.april });
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readWorking().changeset).toBe(changesets.april));
    fail = true;
    fireEvent.click(screen.getByTestId("layer-new"));
    await waitFor(() => expect(screen.getByTestId("asked").textContent).toMatch(/^new:error:/));
  });

  it("keeps the whole answer and both functions when only the change count rises", async () => {
    const { queries } = showSection(libraryHost(), { workIn: changesets.april });
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readWorking()).toEqual({ changeset: changesets.april, shownNew: changesets.april, shownHours: changesets.april }));
    const before = workingRenders.at(-1)!;
    const countBefore = Number(screen.getByTestId("count").textContent);
    const from = workingRenders.length;
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["content", "change-count"] });
    });
    await waitFor(() => expect(Number(screen.getByTestId("count").textContent)).toBeGreaterThan(countBefore));
    const after = workingRenders.slice(from);
    expect(after.length).toBeGreaterThan(0);
    for (const seen of after) {
      expect(seen).toBe(before);
      expect(seen.layerFor).toBe(before.layerFor);
      expect(seen.layerShown).toBe(before.layerShown);
    }
  });

  it("reads the tab's current changeset through the same layerFor function before and after a switch", async () => {
    showSection(libraryHost());
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(readWorking()).toEqual({ changeset: null, shownNew: null, shownHours: null }));
    const before = workingRenders.at(-1)!;
    const layerFor = before.layerFor;
    let shared: string | null = "unset";
    await act(async () => {
      shared = await layerFor(null);
    });
    expect(shared).toBeNull();

    fireEvent.click(screen.getByTestId("work-in-april"));
    await waitFor(() => expect(readWorking().changeset).toBe(changesets.april));
    const after = workingRenders.at(-1)!;
    expect(after).not.toBe(before);
    expect(after.changeset).toBe(changesets.april);
    expect(after.layerShown).not.toBe(before.layerShown);
    expect(after.layerFor).toBe(layerFor);

    let april: string | null = "unset";
    await act(async () => {
      april = await layerFor(null);
    });
    expect(april).toBe(changesets.april);
  });
});

describe("useRefreshAdmin and useChangeCount", () => {
  it("raises the change count and reads an observed changeset query again", async () => {
    showSection(libraryHost(), { workIn: changesets.april });
    await screen.findByRole("heading", { level: 1, name: "Choices" });
    await waitFor(() => expect(screen.getByTestId("observed").textContent).toBe("1"));
    const before = Number(screen.getByTestId("count").textContent);
    fireEvent.click(screen.getByTestId("refresh"));
    await waitFor(() => expect(Number(screen.getByTestId("count").textContent)).toBeGreaterThan(before));
    await waitFor(() => expect(screen.getByTestId("observed").textContent).toBe("2"));
  });
});

describe("the hooks in a field editor", () => {
  const scratch: Scratch = {
    fields: [{ key: "week", kind: "text", label: "Week", editor: "choices/choices", nullable: true }],
    values: { week: "2026-W01" },
  };

  function showEditor(component: (props: EditorProps) => ReactNode) {
    const host = fakeHost(formHost(scratch));
    extensionLoader.importScript = async () => ({ default: { editors: { choices: { component } } } });
    return render(
      <FakeAdmin services={servicesFor(host, { extensions: [CHOICES] })} queries={testQueryClient()}>
        <StoryRouter path="/entries/sample">
          <ScratchForm scratch={scratch}>
            {(view) => (
              <form className="editor-form" aria-label="Sample" onSubmit={(event) => event.preventDefault()}>
                <FormSections fields={view.type.fields} owner={{ type: "sample" }} />
              </form>
            )}
          </ScratchForm>
        </StoryRouter>
      </FakeAdmin>,
    );
  }

  it.each([
    ["useChosenSite", () => useChosenSite()],
    ["useWorkingIn", () => useWorkingIn()],
    ["useRefreshAdmin", () => useRefreshAdmin()],
  ])("falls back to the built-in editor and names %s outside a section", async (name, use) => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    showEditor(() => {
      use();
      return <div data-testid="ext-editor">should not draw</div>;
    });
    expect(await screen.findByTestId("extension-fallback")).toBeTruthy();
    expect(screen.queryByTestId("ext-editor")).toBeNull();
    expect(screen.getByRole("textbox", { name: "Week" })).toBeTruthy();
    const said = errors.mock.calls.flat().map((part) => (part instanceof Error ? part.message : String(part))).join(" ");
    expect(said).toContain(`${name} can only be used inside an admin section.`);
  });

  it("lets useChangeCount work in a field editor", async () => {
    showEditor(() => {
      const count = useChangeCount();
      return <div data-testid="ext-count">{count}</div>;
    });
    const shown = await screen.findByTestId("ext-count");
    expect(shown.textContent).toMatch(/^\d+$/);
    expect(screen.queryByTestId("extension-fallback")).toBeNull();
  });
});
