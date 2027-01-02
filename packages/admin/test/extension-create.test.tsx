// The admin's create dialogs for an admin extension's section (docs/spec/13-admin.md#extensions): useNewEntry and
// useNewRedirect through the real SectionHost. It checks when each gives null, which types they offer, the values
// they hand on, the layers, cancelling, the core's refusal, what happens after the entry is made, and closing while a
// create runs.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { RouterProvider } from "@tanstack/react-router";
import { StrictMode, useEffect, useRef, useState, type ReactNode } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AdminExtension, MadeEntry, NewEntryValues, NewRedirectValues, OpenNewEntry, OpenNewRedirect, SectionProps } from "@aronia-cms/admin-extensions";
import type { AdminExtensionConfig } from "../src/config.js";
import { resetExtensionEditorsForTests, resetExtensionReportsForTests } from "../src/extensions/ExtensionFieldEditor.js";
import { extensionLoader, resetExtensionsForTests } from "../src/extensions/loader.js";
import { useLeaveQuestion, useNewEntry, useNewRedirect, useSectionNavigate } from "../src/extensions/runtime.js";
import { memoryRouter } from "../src/router.js";
import { changesets, ids, manifest } from "../testing/fixtures.js";
import { redirectTypeDef, statisticsHost, type StatisticsOptions } from "../testing/statisticsFixtures.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { fakeHost, problem, renderAt, sizeWindow, servicesFor, type Answer, type Call, type Handler, type Json } from "./harness.js";

const BASE = "/api/authoring/v1";
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;
const MADE_ID = "0195f3b0-0000-7000-8000-00000000c0de";

const MADE: AdminExtensionConfig = {
  name: "made",
  api: 1,
  base: "/admin/static/ext/made/",
  script: "index-made.js",
  styles: [],
  editors: [],
  section: { titles: { en: "Made", nb: "Laget" }, icon: "clock", operations: ["entries.find"] },
};

const LEAVE_TEXTS = { title: "Leave the section?", text: "The dialog will close.", stay: "Stay", leave: "Leave" };

interface Hooks {
  article: OpenNewEntry | null;
  pages: OpenNewEntry | null;
  many: OpenNewEntry | null;
  landing: OpenNewEntry | null;
  inert: OpenNewEntry | null;
  custom: OpenNewEntry | null;
  redirect: OpenNewRedirect | null;
}

interface Outcome {
  name: string;
  settled: boolean;
  value?: MadeEntry | null;
  error?: unknown;
}

let hooks: Hooks = { article: null, pages: null, many: null, landing: null, inert: null, custom: null, redirect: null };
let renders: Hooks[] = [];
let outcomes: Outcome[] = [];
let customTypes: readonly string[] = ["article"];
let opensOnNewPath: false | "entry" | "redirect" = false;
let opensOnMount: false | "entry" | "redirect" = false;

function open(name: string, run: (() => Promise<MadeEntry | null>) | null): void {
  if (run === null) {
    outcomes.push({ name, settled: true, value: null });
    return;
  }
  const record: Outcome = { name, settled: false };
  outcomes.push(record);
  run().then(
    (value) => {
      record.settled = true;
      record.value = value;
    },
    (error: unknown) => {
      record.settled = true;
      record.error = error;
    },
  );
}

const outcome = (name: string): Outcome | undefined => outcomes.find((record) => record.name === name);

function CreateSection({ path }: SectionProps): ReactNode {
  const article = useNewEntry(["article"]);
  const pages = useNewEntry("pages");
  const many = useNewEntry(["article", "landingPage", "hero", "image", "siteSettings", "tag"]);
  const landing = useNewEntry(["landingPage"]);
  const inert = useNewEntry(["hero", "image", "siteSettings"]);
  const custom = useNewEntry(customTypes);
  const redirect = useNewRedirect();
  const go = useSectionNavigate();
  const [shown, setShown] = useState(true);
  const [unsaved, setUnsaved] = useState(false);
  const openedOnNewPath = useRef(false);
  useLeaveQuestion(unsaved, LEAVE_TEXTS);
  hooks = { article, pages, many, landing, inert, custom, redirect };
  renders.push(hooks);
  useEffect(() => {
    if (opensOnMount === false || openedOnNewPath.current) return;
    if (opensOnMount === "entry" && landing !== null) {
      openedOnNewPath.current = true;
      open("from-mount", () => landing({ heading: "New page on mount", title: "Opening hours" }));
    } else if (opensOnMount === "redirect" && redirect !== null) {
      openedOnNewPath.current = true;
      open("from-mount", () => redirect({ path: "/after", locale: "en", suggestion: { id: ids.hours, type: "landingPage", title: "Opening hours" } }));
    }
  }, [landing, redirect]);
  useEffect(() => {
    if (opensOnNewPath === false || openedOnNewPath.current || path[0] !== "other") return;
    if (opensOnNewPath === "entry" && landing !== null) {
      openedOnNewPath.current = true;
      open("from-other", () => landing({ heading: "New page on the other path", title: "Opening hours" }));
    } else if (opensOnNewPath === "redirect" && redirect !== null) {
      openedOnNewPath.current = true;
      open("from-other", () => redirect({ path: "/after", locale: "en", suggestion: { id: ids.gardenTalk, type: "eventPage", title: "Garden talk in April" } }));
    }
  }, [path, landing, redirect]);
  return (
    <div>
      <h1>Make something</h1>
      <output data-testid="offered">
        {JSON.stringify({
          article: article !== null,
          pages: pages !== null,
          many: many !== null,
          landing: landing !== null,
          inert: inert !== null,
          custom: custom !== null,
          redirect: redirect !== null,
        })}
      </output>
      {shown ? (
        <div data-testid="caller">
          <button type="button" data-testid="open-article" onClick={() => open("article", article === null ? null : () => article({ heading: "New article for the library", title: "Reading list" }))}>
            New article
          </button>
          <button type="button" data-testid="open-pages" onClick={() => open("pages", pages === null ? null : () => pages({ heading: "New page for the library", title: "Opening hours", locale: "nb" }))}>
            New page
          </button>
          <button type="button" data-testid="open-many" onClick={() => open("many", many === null ? null : () => many({ heading: "New entry for the library" }))}>
            New entry
          </button>
          <button type="button" data-testid="open-redirect" onClick={() => open("redirect", redirect === null ? null : () => redirect({ path: "/hours", locale: "en" }))}>
            New redirect
          </button>
          <button type="button" data-testid="hide-caller" onClick={() => setShown(false)}>
            Hide caller
          </button>
        </div>
      ) : null}
      <button type="button" data-testid="go-other" onClick={() => go(["other"], {})}>
        Other page
      </button>
      <button type="button" data-testid="mark-unsaved" onClick={() => setUnsaved(true)}>
        Unsaved
      </button>
    </div>
  );
}

function madeEntry(type: string, locale: string | null = type === "redirect" ? null : "en"): Json {
  return {
    id: MADE_ID,
    type,
    locale,
    sys: {
      site: type === "article" || type === "tag" ? null : "main",
      version: null,
      revision: 1,
      status: "unpublished",
      title: "Reading list",
      url: null,
      locales: locale === null ? [] : [locale],
      createdAt: "2026-11-29T10:00:00Z",
      updatedAt: "2026-11-29T10:00:00Z",
      publishedAt: null,
      firstPublishedAt: null,
      parent: null,
      leases: [],
    },
    fields: type === "tag" ? { label: "Reading list" } : { title: "Reading list" },
  };
}

interface Options extends StatisticsOptions {
  onCreate?: (call: Call) => Answer | Promise<Answer> | undefined;
  onRead?: (call: Call) => Answer | undefined;
  onCall?: (call: Call) => Answer | Promise<Answer> | undefined;
  manifestOf?: Json;
}

function serve(options: Options = {}): Handler {
  const base = statisticsHost(options);
  return async (call) => {
    const path = pathOf(call);
    if (options.onCall !== undefined) {
      const answer = await options.onCall(call);
      if (answer !== undefined) return answer;
    }
    if (options.manifestOf !== undefined && path === `${BASE}/schema`) {
      return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: options.manifestOf } };
    }
    if (path === `${BASE}/entries` && call.method === "POST" && options.onCreate !== undefined) {
      const answer = await options.onCreate(call);
      if (answer !== undefined) return answer;
    }
    if (path === `${BASE}/entries/${MADE_ID}` && call.method === "GET" && options.onRead !== undefined) {
      const answer = options.onRead(call);
      if (answer !== undefined) return answer;
    }
    return base(call);
  };
}

function answers(entry: Json): Pick<Options, "onCreate" | "onRead"> {
  return {
    onCreate: () => ({ status: 201, body: { entry } }),
    onRead: () => ({ status: 200, body: entry }),
  };
}

function show(handler: Handler, options: { site?: string; workIn?: string; path?: string; strict?: boolean } = {}) {
  if (options.site !== undefined) sessionStorage.setItem("aronia:site", options.site);
  if (options.workIn !== undefined) sessionStorage.setItem("aronia:working-in", options.workIn);
  extensionLoader.importScript = async () => ({ default: { section: { component: CreateSection } } satisfies AdminExtension });
  const host = fakeHost(handler);
  const path = options.path ?? "/admin/made";
  if (options.strict !== true) return { host, ...renderAt(path, host, { extensions: [MADE] }) };
  const services = servicesFor(host, { extensions: [MADE] });
  const router = memoryRouter(path);
  const queries = testQueryClient();
  const result = render(
    <StrictMode>
      <FakeAdmin services={services} queries={queries}>
        <RouterProvider router={router} />
      </FakeAdmin>
    </StrictMode>,
  );
  return { host, ...result, services, queries, router };
}

function readOffered(): { article: boolean; pages: boolean; many: boolean; landing: boolean; inert: boolean; custom: boolean; redirect: boolean } {
  return JSON.parse(screen.getByTestId("offered").textContent ?? "{}") as { article: boolean; pages: boolean; many: boolean; landing: boolean; inert: boolean; custom: boolean; redirect: boolean };
}

function withoutAccessOperation(operation: string): (call: Call) => Promise<Answer | undefined> {
  const source = statisticsHost();
  return async (call) => {
    if (pathOf(call) !== `${BASE}/access`) return undefined;
    const answer = await source(call);
    if (answer === undefined || !("body" in answer) || answer.body === null) return answer;
    const body = answer.body as { [key: string]: Json };
    return { status: 200, body: { ...body, operations: (body["operations"] as string[]).filter((name) => name !== operation) } };
  };
}

async function start(name: string, values: NewEntryValues | NewRedirectValues): Promise<void> {
  await act(async () => {
    if (name === "redirect") open(name, hooks.redirect === null ? null : () => hooks.redirect!(values as NewRedirectValues));
    else if (name === "custom") open(name, hooks.custom === null ? null : () => hooks.custom!(values as NewEntryValues));
    else open(name, hooks.article === null ? null : () => hooks.article!(values as NewEntryValues));
  });
}

async function settled(name: string): Promise<Outcome> {
  await waitFor(() => expect(outcome(name)?.settled).toBe(true));
  return outcome(name)!;
}

beforeEach(() => {
  sizeWindow();
  resetExtensionsForTests();
  resetExtensionEditorsForTests();
  resetExtensionReportsForTests();
  hooks = { article: null, pages: null, many: null, landing: null, inert: null, custom: null, redirect: null };
  renders = [];
  outcomes = [];
  customTypes = ["article"];
  opensOnNewPath = false;
  opensOnMount = false;
});

afterEach(() => {
  cleanup();
  resetExtensionsForTests();
  resetExtensionEditorsForTests();
  resetExtensionReportsForTests();
  vi.restoreAllMocks();
  sessionStorage.clear();
  localStorage.clear();
});

describe("when the hooks give null", () => {
  it("gives null until access, the model and the site are known, then functions", async () => {
    let release: () => void = () => undefined;
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    const base = serve(answers(madeEntry("article")));
    show(async (call) => {
      if (pathOf(call) === `${BASE}/schema`) await held;
      return base(call);
    });
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    expect(readOffered()).toEqual({ article: false, pages: false, many: false, landing: false, inert: false, custom: false, redirect: false });
    await act(async () => release());
    await waitFor(() => expect(readOffered()).toEqual({ article: true, pages: true, many: true, landing: true, inert: false, custom: true, redirect: true }));
  });

  it("gives null for both when the person may not create entries", async () => {
    show(serve({ ...answers(madeEntry("article")), onCall: withoutAccessOperation("entries.create") }));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered()).toEqual({ article: false, pages: false, many: false, landing: false, inert: false, custom: false, redirect: false }));
  });

  it("gives null under All sites", async () => {
    show(serve({ ...answers(madeEntry("article")), twoSites: true }));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered()).toEqual({ article: false, pages: false, many: false, landing: false, inert: false, custom: false, redirect: false }));
  });

  it("offers no component, asset, singleton or unknown type, and names an unknown one in the console", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    customTypes = ["hero", "image", "siteSettings"];
    show(serve(answers(madeEntry("article"))));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    expect(readOffered().inert).toBe(false);
    expect(readOffered().custom).toBe(false);
    expect(errors).not.toHaveBeenCalled();
    cleanup();
    resetExtensionsForTests();
    customTypes = ["article", "notAType"];
    show(serve(answers(madeEntry("article"))));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().custom).toBe(true));
    expect(errors.mock.calls.flat().map((part) => String(part)).join(" ")).toContain("notAType");
  });

  it("leaves out redirect types from a list of types, since useNewRedirect makes them", async () => {
    customTypes = ["redirect"];
    show(serve(answers(madeEntry("redirect", null))));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().redirect).toBe(true));
    expect(readOffered().custom).toBe(false);
  });

  it("leaves out a type that is not allowed in the chosen site", async () => {
    const types = (manifest as { types: Json[] }).types.map((type) => (type !== null && typeof type === "object" && !Array.isArray(type) && type["key"] === "landingPage" ? { ...type, allowedSites: ["events"] } : type));
    show(serve({ ...answers(madeEntry("article")), manifestOf: { ...(manifest as { [key: string]: Json }), types: [...types, redirectTypeDef] } }));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    expect(readOffered().landing).toBe(false);
    expect(readOffered().pages).toBe(true);
  });

  it("is null for a redirect when the model has no redirect type, while an entry still works", async () => {
    show(serve({ manifestOf: manifest }));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    expect(readOffered().redirect).toBe(false);
  });

  it("follows a limited grant: only what may be made is offered", async () => {
    const source = statisticsHost({ limitedTo: { type: "article" } });
    const onCall = (call: Call): Answer | undefined => {
      if (pathOf(call) !== `${BASE}/access`) return undefined;
      const answer = source(call) as { status: number; body: { [key: string]: Json } };
      const sites = answer.body["sites"] as { site: string; types: Json[] }[];
      const row: Json = { type: "redirect", permissions: [], publishDirectly: true, publishApproval: null, readOnlyFields: [], limited: [], create: { anywhere: false, under: [] } };
      return { status: 200, body: { ...answer.body, sites: sites.map((site) => ({ ...site, types: [...site.types, row] })) } };
    };
    show(serve({ ...answers(madeEntry("article")), limitedTo: { type: "article" }, onCall }));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    expect(readOffered()).toEqual({ article: true, pages: false, many: true, landing: false, inert: false, custom: true, redirect: false });
    fireEvent.click(screen.getByTestId("open-many"));
    const dialog = await screen.findByTestId("new-entry-dialog");
    expect(within(dialog).queryAllByRole("radio")).toEqual([]);
    expect(within(dialog).getByText("New Article.")).toBeTruthy();
  });

  it.each([
    ["useNewEntry", () => useNewEntry("pages")],
    ["useNewRedirect", () => useNewRedirect()],
  ])("throws %s outside a section", async (name, use) => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    function Outside(): ReactNode {
      use();
      return null;
    }
    expect(() => render(<Outside />)).toThrow(`${name} can only be used inside an admin section.`);
  });
});

describe("the New entry dialog", () => {
  it("opens with the heading, title and locale, makes the article and opens it", async () => {
    const { host } = show(serve(answers(madeEntry("article", "nb"))));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    await start("custom", { heading: "New article for the library", title: "Reading list", locale: "nb" });
    const dialog = await screen.findByRole("dialog", { name: "New article for the library" });
    expect(within(dialog).getByRole<HTMLInputElement>("textbox", { name: "Title" }).value).toBe("Reading list");
    expect(within(dialog).getByText("New Article.")).toBeTruthy();
    expect(within(dialog).getByText("Created as an unpublished draft.")).toBeTruthy();
    expect(await screen.findByTestId("create-step")).toBeTruthy();
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    expect(await settled("custom")).toMatchObject({ value: { id: MADE_ID, type: "article", locale: "nb", changeset: null } });
    const create = host.calls.find((call) => pathOf(call) === `${BASE}/entries` && call.method === "POST");
    expect(create?.body).toEqual({ type: "article", locale: "nb", target: "shared", fields: { title: "Reading list" } });
  });

  it("offers only the page types for 'pages'", async () => {
    show(serve(answers(madeEntry("landingPage", "nb"))));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().pages).toBe(true));
    fireEvent.click(screen.getByTestId("open-pages"));
    const dialog = await screen.findByRole("dialog", { name: "New page for the library" });
    expect(within(dialog).getAllByRole("radio").map((radio) => radio.closest("label")?.querySelector(".radio-label")?.textContent)).toEqual(["Event", "Landing page", "News list", "News story"]);
  });

  it("uses the site's default language when the one asked for is not the site's", async () => {
    show(serve(answers(madeEntry("article", "en"))));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    await start("custom", { heading: "New article for the library", title: "Reading list", locale: "fr" });
    const dialog = await screen.findByRole("dialog", { name: "New article for the library" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    expect(await settled("custom")).toMatchObject({ value: { locale: "en" } });
  });

  it.each([
    ["the shared draft", undefined, "target", "shared", null],
    ["an open changeset", changesets.april, "changeset", changesets.april, changesets.april],
    ["a sent changeset", changesets.newsletter, "target", "shared", null],
  ] as const)("writes to %s and says where it goes", async (_name, workIn, field, value, madeChangeset) => {
    const { host } = show(serve(answers(madeEntry("article", "en"))), workIn === undefined ? {} : { workIn });
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    fireEvent.click(screen.getByTestId("open-article"));
    const dialog = await screen.findByRole("dialog", { name: "New article for the library" });
    expect(within(dialog).getByText(workIn === changesets.april ? "Created in the active request." : "Created as an unpublished draft.")).toBeTruthy();
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    expect(await settled("article")).toMatchObject({ value: { id: MADE_ID, type: "article", locale: "en", changeset: madeChangeset } });
    const create = host.calls.find((call) => pathOf(call) === `${BASE}/entries` && call.method === "POST");
    expect(create?.body).toMatchObject({ type: "article", locale: "en", [field]: value, fields: { title: "Reading list" } });
    if (field === "changeset") expect(create?.body).not.toHaveProperty("target");
    else expect(create?.body).not.toHaveProperty("changeset");
  });
});

describe("closing and keeping open", () => {
  it("closes with its Back button without making anything, resolves null and puts the focus on the section's heading when the opener is gone", async () => {
    const { host } = show(serve(answers(madeEntry("article"))));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    const opener = screen.getByTestId("open-article");
    opener.focus();
    expect(document.activeElement).toBe(opener);
    fireEvent.click(opener);
    const dialog = await screen.findByRole("dialog", { name: "New article for the library" });
    fireEvent.click(screen.getByTestId("hide-caller"));
    expect(screen.queryByTestId("caller")).toBeNull();
    fireEvent.click(within(dialog).getByRole("button", { name: "Back" }));
    expect(await settled("article")).toMatchObject({ value: null });
    await waitFor(() => expect(screen.queryByTestId("new-entry-dialog")).toBeNull());
    expect(host.calls.some((call) => pathOf(call) === `${BASE}/entries` && call.method === "POST")).toBe(false);
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("heading", { level: 1, name: "Make something" })));
  });

  it("shows the core's refusal in the dialog with the title kept, and resolves null when closed", async () => {
    const { host } = show(
      serve({
        onCreate: () => problem(409, "conflict", "alreadyExists", "An article titled 'Reading list' exists.", "Choose another title."),
      }),
    );
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    fireEvent.click(screen.getByTestId("open-article"));
    const dialog = await screen.findByRole("dialog", { name: "New article for the library" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    expect(await within(dialog).findByText(/An article titled 'Reading list' exists\./)).toBeTruthy();
    expect(within(dialog).getByRole<HTMLInputElement>("textbox", { name: "Title" }).value).toBe("Reading list");
    expect(host.calls.some((call) => pathOf(call) === `${BASE}/entries` && call.method === "POST")).toBe(true);
    fireEvent.click(within(dialog).getByRole("button", { name: "Back" }));
    expect(await settled("article")).toMatchObject({ value: null });
    await waitFor(() => expect(screen.queryByTestId("new-entry-dialog")).toBeNull());
    expect(outcome("article")?.error).toBeUndefined();
  });

  it.each(["Back", "Escape", "outside"] as const)("works again after a failed create: %s closes it", async (how) => {
    show(serve({ onCreate: () => problem(409, "conflict", "alreadyExists", "An article titled 'Reading list' exists.", "Choose another title.") }));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    fireEvent.click(screen.getByTestId("open-article"));
    const dialog = await screen.findByRole("dialog", { name: "New article for the library" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    await within(dialog).findByText(/An article titled 'Reading list' exists\./);
    if (how === "Back") fireEvent.click(within(dialog).getByRole("button", { name: "Back" }));
    else if (how === "Escape") fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });
    else pressOutside();
    expect(await settled("article")).toMatchObject({ value: null });
    await waitFor(() => expect(screen.queryByTestId("new-entry-dialog")).toBeNull());
  });

  it("gives the entry made when reading it failed, and doesn't navigate", async () => {
    const entry = madeEntry("article", "en");
    const { router } = show(
      serve({
        onCreate: () => ({ status: 201, body: { entry } }),
        onRead: () => problem(500, "internal", "internal", "The entry couldn't be read.", "Try again."),
      }),
    );
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    fireEvent.click(screen.getByTestId("open-article"));
    const dialog = await screen.findByRole("dialog", { name: "New article for the library" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    expect(await within(dialog).findByText(/The entry couldn't be read\./)).toBeTruthy();
    expect(within(dialog).getByRole("button", { name: "Open" })).toBeTruthy();
    expect(outcome("article")?.settled).toBe(false);
    fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });
    expect(await settled("article")).toMatchObject({ value: { id: MADE_ID, type: "article", locale: "en", changeset: null } });
    await waitFor(() => expect(screen.queryByTestId("new-entry-dialog")).toBeNull());
    expect(router.state.location.pathname).toBe("/made");
  });

  it("puts the focus on Open when Enter in the title is followed by a failed read, and then Escape closes it", async () => {
    const entry = madeEntry("article", "en");
    show(
      serve({
        onCreate: () => ({ status: 201, body: { entry } }),
        onRead: () => problem(500, "internal", "internal", "The entry couldn't be read.", "Try again."),
      }),
    );
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    fireEvent.click(screen.getByTestId("open-article"));
    const dialog = await screen.findByRole("dialog", { name: "New article for the library" });
    const title = within(dialog).getByRole("textbox", { name: "Title" });
    title.focus();
    expect(document.activeElement).toBe(title);
    fireEvent.submit(title.closest("form")!);
    expect(await within(dialog).findByText(/The entry couldn't be read\./)).toBeTruthy();
    const submit = within(dialog).getByRole("button", { name: "Open" });
    expect(document.activeElement).toBe(submit);
    fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    expect(await settled("article")).toMatchObject({ value: { id: MADE_ID, type: "article", locale: "en", changeset: null } });
    await waitFor(() => expect(screen.queryByTestId("new-entry-dialog")).toBeNull());
  });

  it("gives the entry made when a language couldn't be added, keeps the notice without refreshing until closed, and doesn't navigate", async () => {
    const entry = madeEntry("tag", "en");
    customTypes = ["tag"];
    const types = (manifest as { types: Json[] }).types.map((type) =>
      type !== null && typeof type === "object" && !Array.isArray(type) && type["key"] === "article"
        ? {
            ...type,
            fields: [...((type["fields"] as Json[]) ?? []), { key: "tag", kind: "ref", targets: ["tag"], label: "Tag", nullable: true, localized: true, requiresTargetLanguage: true }],
          }
        : type,
    );
    const { router, queries } = show(
      serve({
        manifestOf: { ...(manifest as { [key: string]: Json }), types: [...types, redirectTypeDef] },
        onCreate: () => ({ status: 201, body: { entry } }),
        onRead: () => ({ status: 200, body: entry }),
        onCall: (call) =>
          pathOf(call) === `${BASE}/entries/${MADE_ID}/locales`
            ? problem(403, "refused", "missingPermission", "You can't add this language.", "Ask for access.")
            : undefined,
      }),
    );
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().custom).toBe(true));
    await waitFor(() => expect(queries.getQueryData(["content", "change-count"])).toBeTypeOf("number"));
    const before = queries.getQueryData<number>(["content", "change-count"])!;
    await start("custom", { heading: "New tag for the library", title: "Reading list", locale: "en" });
    const dialog = await screen.findByRole("dialog", { name: "New tag for the library" });
    fireEvent.click(within(dialog).getByRole("checkbox", { name: "Norwegian Bokmål" }));
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    expect((await within(dialog).findByTestId("create-missing-languages")).textContent).toContain("Norwegian Bokmål");
    expect(outcome("custom")?.settled).toBe(false);
    expect(queries.getQueryData<number>(["content", "change-count"])).toBe(before);
    fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });
    expect(await settled("custom")).toMatchObject({ value: { id: MADE_ID, type: "tag", locale: "en", changeset: null } });
    await waitFor(() => expect(queries.getQueryData<number>(["content", "change-count"])).toBe(before + 1));
    await waitFor(() => expect(screen.queryByTestId("new-entry-dialog")).toBeNull());
    expect(router.state.location.pathname).toBe("/made");
  });

  it("stays open on Escape, a press outside and Cancel while creating, then opens what was made", async () => {
    const entry = madeEntry("article", "en");
    let release: () => void = () => undefined;
    const held = new Promise<Answer>((resolve) => {
      release = () => resolve({ status: 201, body: { entry } });
    });
    const { host, router } = show(
      serve({
        onCreate: () => held,
        onRead: () => ({ status: 200, body: entry }),
      }),
    );
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    fireEvent.click(screen.getByTestId("open-article"));
    const dialog = await screen.findByRole("dialog", { name: "New article for the library" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(within(dialog).getByRole("button", { name: "Back" }).hasAttribute("disabled")).toBe(true));
    // A second press or Enter while creating sends no second create. Create shows it is working and stays enabled.
    expect(within(dialog).getByRole("button", { name: "Create" }).hasAttribute("disabled")).toBe(false);
    expect(within(dialog).getByRole("button", { name: "Create" }).querySelector(".spinner")).not.toBeNull();
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    fireEvent.submit(within(dialog).getByTestId("create-step"));
    fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });
    pressOutside();
    expect(screen.getByTestId("new-entry-dialog")).toBeTruthy();
    expect(outcome("article")?.settled).toBe(false);
    await act(async () => release());
    expect(await settled("article")).toMatchObject({ value: { id: MADE_ID, type: "article", locale: "en", changeset: null } });
    await waitFor(() => expect(screen.queryByTestId("new-entry-dialog")).toBeNull());
    await waitFor(() => expect(router.state.location.pathname).toBe(`/entries/${MADE_ID}`));
    expect(host.calls.filter((call) => pathOf(call) === `${BASE}/entries` && call.method === "POST")).toHaveLength(1);
  });

  it("stays open when the caller goes away during a create, and opens what was made", async () => {
    const entry = madeEntry("article", "en");
    let release: () => void = () => undefined;
    const held = new Promise<Answer>((resolve) => {
      release = () => resolve({ status: 201, body: { entry } });
    });
    const { router } = show(
      serve({
        onCreate: () => held,
        onRead: () => ({ status: 200, body: entry }),
      }),
    );
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    fireEvent.click(screen.getByTestId("open-article"));
    const dialog = await screen.findByRole("dialog", { name: "New article for the library" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(within(dialog).getByRole("button", { name: "Back" }).hasAttribute("disabled")).toBe(true));
    fireEvent.click(screen.getByTestId("hide-caller"));
    expect(screen.queryByTestId("caller")).toBeNull();
    expect(screen.getByTestId("new-entry-dialog")).toBeTruthy();
    await act(async () => release());
    expect(await settled("article")).toMatchObject({ value: { id: MADE_ID, type: "article", locale: "en", changeset: null } });
    await waitFor(() => expect(router.state.location.pathname).toBe(`/entries/${MADE_ID}`));
  });

  it("closes when the section's path changes during a create, waits for it and gives the entry made", async () => {
    const entry = madeEntry("article", "en");
    let release: () => void = () => undefined;
    const held = new Promise<Answer>((resolve) => {
      release = () => resolve({ status: 201, body: { entry } });
    });
    const { router } = show(
      serve({
        onCreate: () => held,
        onRead: () => ({ status: 200, body: entry }),
      }),
    );
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    fireEvent.click(screen.getByTestId("open-article"));
    const dialog = await screen.findByRole("dialog", { name: "New article for the library" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(within(dialog).getByRole("button", { name: "Back" }).hasAttribute("disabled")).toBe(true));
    fireEvent.click(screen.getByTestId("go-other"));
    await waitFor(() => expect(screen.queryByTestId("new-entry-dialog")).toBeNull());
    expect(outcome("article")?.settled).toBe(false);
    await act(async () => release());
    expect(await settled("article")).toMatchObject({ value: { id: MADE_ID, type: "article", locale: "en", changeset: null } });
    expect(router.state.location.pathname).toBe("/made/other");
  });

  it("waits for a create when the section is left, and doesn't navigate to the entry", async () => {
    const entry = madeEntry("article", "en");
    let release: () => void = () => undefined;
    const held = new Promise<Answer>((resolve) => {
      release = () => resolve({ status: 201, body: { entry } });
    });
    const { router } = show(
      serve({
        onCreate: () => held,
        onRead: () => ({ status: 200, body: entry }),
      }),
    );
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    fireEvent.click(screen.getByTestId("open-article"));
    const dialog = await screen.findByRole("dialog", { name: "New article for the library" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(within(dialog).getByRole("button", { name: "Back" }).hasAttribute("disabled")).toBe(true));
    await act(async () => {
      await router.navigate({ to: "/content" });
    });
    await waitFor(() => expect(screen.queryByTestId("new-entry-dialog")).toBeNull());
    expect(outcome("article")?.settled).toBe(false);
    await act(async () => release());
    expect(await settled("article")).toMatchObject({ value: { id: MADE_ID, type: "article", locale: "en", changeset: null } });
    await waitFor(() => expect(router.state.location.pathname).toBe("/content"));
  });

  it("asks the leave question when the section is left with unsaved work, and keeps the dialog on stay", async () => {
    const { router } = show(serve(answers(madeEntry("article"))));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    fireEvent.click(screen.getByTestId("mark-unsaved"));
    fireEvent.click(screen.getByTestId("open-article"));
    const dialog = await screen.findByRole("dialog", { name: "New article for the library" });
    await act(async () => {
      void router.navigate({ to: "/content" });
    });
    const leave = await screen.findByTestId("section-leave-dialog");
    expect(within(leave).getByText("Leave the section?")).toBeTruthy();
    fireEvent.click(within(leave).getByTestId("section-leave-stay"));
    await waitFor(() => expect(screen.queryByTestId("section-leave-dialog")).toBeNull());
    expect(screen.getByTestId("new-entry-dialog")).toBeTruthy();
    expect(outcome("article")?.settled).toBe(false);
    await act(async () => {
      void router.navigate({ to: "/content" });
    });
    const again = await screen.findByTestId("section-leave-dialog");
    fireEvent.click(within(again).getByTestId("section-leave-go"));
    expect(await settled("article")).toMatchObject({ value: null });
    await waitFor(() => expect(screen.queryByTestId("new-entry-dialog")).toBeNull());
    await waitFor(() => expect(router.state.location.pathname).toBe("/content"));
  });

  it("makes a redirect under unsaved work, stays on the page, and opens another dialog after Stay", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    const entry = madeEntry("redirect", null);
    const { router } = show(serve(answers(entry)));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().redirect).toBe(true));
    fireEvent.click(screen.getByTestId("mark-unsaved"));
    await start("redirect", {
      path: "/hours",
      locale: "en",
      suggestion: { id: ids.hours, type: "landingPage", title: "Opening hours" },
    });
    const dialog = await screen.findByTestId("redirect-dialog");
    fireEvent.click(within(dialog).getByRole("button", { name: "Create redirect" }));
    const leave = await screen.findByTestId("section-leave-dialog");
    fireEvent.click(within(leave).getByTestId("section-leave-stay"));
    await waitFor(() => expect(screen.queryByTestId("section-leave-dialog")).toBeNull());
    expect(router.state.location.pathname).toBe("/made");
    expect(await settled("redirect")).toMatchObject({ value: { id: MADE_ID, type: "redirect", locale: null, changeset: null } });
    await start("article", { heading: "New article for the library", title: "Reading list" });
    expect(await screen.findByTestId("new-entry-dialog")).toBeTruthy();
    expect(errors.mock.calls.flat().map((part) => String(part)).join(" ")).not.toContain("another create dialog is already open.");
    fireEvent.click(within(screen.getByTestId("new-entry-dialog")).getByRole("button", { name: "Back" }));
    expect(await settled("article")).toMatchObject({ value: null });
  });

  it("opens a dialog made in an effect by a new path's page, as it mounts", async () => {
    opensOnNewPath = "entry";
    show(serve(answers(madeEntry("landingPage", "en"))));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().landing).toBe(true));
    fireEvent.click(screen.getByTestId("go-other"));
    const dialog = await screen.findByRole("dialog", { name: "New page on the other path" });
    expect(screen.getByTestId("new-entry-dialog")).toBeTruthy();
    fireEvent.click(within(dialog).getByRole("button", { name: "Back" }));
    expect(await settled("from-other")).toMatchObject({ value: null });
    await waitFor(() => expect(screen.queryByTestId("new-entry-dialog")).toBeNull());
  });

  it.each(["entry", "redirect"] as const)("gives a dialog a new path opens in an effect its own state, not the last dialog's: %s", async (kind) => {
    opensOnNewPath = kind;
    const made = kind === "entry" ? madeEntry("landingPage", "en") : madeEntry("redirect", null);
    show(serve(answers(made)));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(kind === "entry" ? readOffered().landing : readOffered().redirect).toBe(true));
    if (kind === "entry") {
      await start("landing", { heading: "Old page", title: "Old title", locale: "en" });
      const dialog = await screen.findByRole("dialog", { name: "Old page" });
      expect(within(dialog).getByRole<HTMLInputElement>("textbox", { name: "Title" }).value).toBe("Old title");
      fireEvent.click(screen.getByTestId("go-other"));
      const next = await screen.findByRole("dialog", { name: "New page on the other path" });
      expect(within(next).getByRole<HTMLInputElement>("textbox", { name: "Title" }).value).toBe("Opening hours");
      expect(within(next).queryByDisplayValue("Old title")).toBeNull();
      fireEvent.click(within(next).getByRole("button", { name: "Back" }));
    } else {
      await start("redirect", { path: "/before", locale: "en", suggestion: { id: ids.hours, type: "landingPage", title: "Opening hours" } });
      const dialog = await screen.findByTestId("redirect-dialog");
      expect(within(dialog).getByTestId("redirect-from").textContent).toBe("/before");
      expect(within(dialog).getByTestId("redirect-to").textContent).toContain("Opening hours");
      fireEvent.click(screen.getByTestId("go-other"));
      await waitFor(() => expect(within(screen.getByTestId("redirect-dialog")).getByTestId("redirect-from").textContent).toBe("/after"));
      const next = screen.getByTestId("redirect-dialog");
      expect(within(next).getByTestId("redirect-to").textContent).toContain("Garden talk in April");
      expect(within(next).queryByText("Opening hours")).toBeNull();
      fireEvent.click(within(next).getByRole("button", { name: "Cancel" }));
    }
    expect(await settled("from-other")).toMatchObject({ value: null });
    await waitFor(() => expect(screen.queryByTestId(kind === "entry" ? "new-entry-dialog" : "redirect-dialog")).toBeNull());
  });

  it.each(["entry", "redirect"] as const)("lets a dialog opened in an effect on mount be closed under StrictMode: %s", async (kind) => {
    opensOnMount = kind;
    const made = kind === "entry" ? madeEntry("landingPage", "en") : madeEntry("redirect", null);
    show(serve(answers(made)), { strict: true });
    const dialog = await screen.findByTestId(kind === "entry" ? "new-entry-dialog" : "redirect-dialog");
    fireEvent.click(within(dialog).getByRole("button", { name: kind === "entry" ? "Back" : "Cancel" }));
    expect(await settled("from-mount")).toMatchObject({ value: null });
    await waitFor(() => expect(screen.queryByTestId(kind === "entry" ? "new-entry-dialog" : "redirect-dialog")).toBeNull());
  });

  it.each(["entry", "redirect"] as const)("opens what was made under StrictMode: %s", async (kind) => {
    const entry = kind === "entry" ? madeEntry("article", "en") : madeEntry("redirect", null);
    const { router } = show(serve(answers(entry)), { strict: true });
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(kind === "entry" ? readOffered().article : readOffered().redirect).toBe(true));
    if (kind === "entry") await start("custom", { heading: "New article for the library", title: "Reading list" });
    else await start("redirect", { path: "/hours", locale: "en", suggestion: { id: ids.hours, type: "landingPage", title: "Opening hours" } });
    const dialog = await screen.findByTestId(kind === "entry" ? "new-entry-dialog" : "redirect-dialog");
    fireEvent.click(within(dialog).getByRole("button", { name: kind === "entry" ? "Create" : "Create redirect" }));
    expect(await settled(kind === "entry" ? "custom" : "redirect")).toMatchObject({ value: { id: MADE_ID, type: kind === "entry" ? "article" : "redirect" } });
    await waitFor(() => expect(router.state.location.pathname).toBe(`/entries/${MADE_ID}`));
  });

  it("keeps the error open without refreshing, then refreshes content once when it closes", async () => {
    const entry = madeEntry("article", "en");
    const { queries } = show(
      serve({
        onCreate: () => ({ status: 201, body: { entry } }),
        onRead: () => problem(500, "internal", "internal", "The entry couldn't be read.", "Try again."),
      }),
    );
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    await waitFor(() => expect(queries.getQueryData(["content", "change-count"])).toBeTypeOf("number"));
    const before = queries.getQueryData<number>(["content", "change-count"])!;
    fireEvent.click(screen.getByTestId("open-article"));
    const dialog = await screen.findByRole("dialog", { name: "New article for the library" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    expect(await within(dialog).findByText(/The entry couldn't be read\./)).toBeTruthy();
    expect(screen.getByTestId("new-entry-dialog")).toBeTruthy();
    expect(queries.getQueryData<number>(["content", "change-count"])).toBe(before);
    fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });
    expect(await settled("article")).toMatchObject({ value: { id: MADE_ID, type: "article", locale: "en", changeset: null } });
    await waitFor(() => expect(queries.getQueryData<number>(["content", "change-count"])).toBe(before + 1));
    await waitFor(() => expect(screen.queryByTestId("new-entry-dialog")).toBeNull());
  });

  it("refreshes content once when it goes away during a create and the entry is made later", async () => {
    const entry = madeEntry("article", "en");
    let release: () => void = () => undefined;
    const held = new Promise<Answer>((resolve) => {
      release = () => resolve({ status: 201, body: { entry } });
    });
    const { queries } = show(
      serve({
        onCreate: () => held,
        onRead: () => ({ status: 200, body: entry }),
      }),
    );
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    await waitFor(() => expect(queries.getQueryData(["content", "change-count"])).toBeTypeOf("number"));
    const before = queries.getQueryData<number>(["content", "change-count"])!;
    const invalidate = vi.spyOn(queries, "invalidateQueries");
    fireEvent.click(screen.getByTestId("open-article"));
    const dialog = await screen.findByRole("dialog", { name: "New article for the library" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(within(dialog).getByRole("button", { name: "Back" }).hasAttribute("disabled")).toBe(true));
    fireEvent.click(screen.getByTestId("go-other"));
    await waitFor(() => expect(screen.queryByTestId("new-entry-dialog")).toBeNull());
    expect(invalidate.mock.calls.filter(([filters]) => filters?.queryKey?.[0] === "content")).toHaveLength(0);
    await act(async () => release());
    expect(await settled("article")).toMatchObject({ value: { id: MADE_ID, type: "article", locale: "en", changeset: null } });
    await waitFor(() => expect(invalidate.mock.calls.filter(([filters]) => filters?.queryKey?.[0] === "content")).toHaveLength(1));
    await waitFor(() => expect(queries.getQueryData<number>(["content", "change-count"])).toBe(before + 1));
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    expect(invalidate.mock.calls.filter(([filters]) => filters?.queryKey?.[0] === "content")).toHaveLength(1);
  });
});

describe("the New redirect dialog", () => {
  it("takes the values, asks no further, sends the written path and opens the redirect", async () => {
    const entry = madeEntry("redirect", null);
    const { host } = show(
      serve({
        ...answers(entry),
        onRead: () => ({ status: 200, body: entry }),
      }),
    );
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().redirect).toBe(true));
    await start("redirect", {
      path: "/a?b#c*%41",
      locale: "en",
      suggestion: { id: ids.hours, type: "landingPage", title: "Opening hours", note: "Closest page preselected. Choose another if needed." },
    });
    const dialog = await screen.findByTestId("redirect-dialog");
    expect(within(dialog).getByTestId("redirect-from").textContent).toBe("/a?b#c*%41");
    expect(within(dialog).getByTestId("redirect-to").textContent).toContain("Opening hours");
    expect(within(dialog).getByText("Closest page preselected. Choose another if needed.")).toBeTruthy();
    fireEvent.click(within(dialog).getByRole("button", { name: "Create redirect" }));
    expect(await settled("redirect")).toMatchObject({ value: { id: MADE_ID, type: "redirect", locale: null, changeset: null } });
    const create = host.calls.find((call) => pathOf(call) === `${BASE}/entries` && call.method === "POST");
    expect(create?.body).toEqual({
      type: "redirect",
      site: "main",
      target: "shared",
      fields: {
        from: "/a%3Fb%23c%2A%2541",
        to: { kind: "internal", ref: { id: ids.hours, type: "landingPage" }, anchor: null, query: null },
        fromLocale: "en",
      },
    });
  });

  it("drops the note when another page is chosen, and shows the language when it isn't the site's usual one", async () => {
    const entry = madeEntry("redirect", null);
    const { host } = show(
      serve({
        ...answers(entry),
        onCall: (call) => {
          const url = new URL(call.path, "https://cms.example.com");
          if (url.pathname === `${BASE}/entries` && call.method === "GET" && url.searchParams.get("sort") === "-updatedAt") {
            return {
              status: 200,
              body: {
                items: [{ id: ids.gardenTalk, type: "eventPage", locale: "en", title: "Garden talk in April", status: "published", site: "main", url: null, locales: ["en", "nb"], parent: ids.home, updatedAt: "2026-11-29T09:00:00Z", statuses: [{ locale: "en", status: "published" }] }],
                next: null,
              },
            };
          }
          return undefined;
        },
      }),
    );
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().redirect).toBe(true));
    await start("redirect", {
      path: "/hours",
      locale: "nb",
      suggestion: { id: ids.hours, type: "landingPage", title: "Opening hours", note: "Closest page preselected. Choose another if needed." },
    });
    const dialog = await screen.findByTestId("redirect-dialog");
    expect(within(dialog).getByText("Norwegian Bokmål")).toBeTruthy();
    expect(within(dialog).getByText("Closest page preselected. Choose another if needed.")).toBeTruthy();
    fireEvent.click(within(dialog).getByRole("button", { name: "Change" }));
    fireEvent.click(await within(await screen.findByTestId("entry-picker")).findByText("Garden talk in April"));
    await waitFor(() => expect(within(dialog).getByTestId("redirect-to").textContent).toContain("Garden talk in April"));
    expect(within(dialog).queryByText("Closest page preselected. Choose another if needed.")).toBeNull();
    fireEvent.click(within(dialog).getByRole("button", { name: "Create redirect" }));
    expect(await settled("redirect")).toMatchObject({ value: { id: MADE_ID, type: "redirect", locale: null, changeset: null } });
    const create = host.calls.find((call) => pathOf(call) === `${BASE}/entries` && call.method === "POST");
    expect(create?.body).toMatchObject({ fields: { from: "/hours", fromLocale: "nb", to: { kind: "internal", ref: { id: ids.gardenTalk, type: "eventPage" } } } });
  });

  it("drops a suggestion whose type has no page on the site, and says so in the console", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    show(serve(answers(madeEntry("redirect", null))));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().redirect).toBe(true));
    await start("redirect", {
      path: "/hours",
      suggestion: { id: ids.hours, type: "article", title: "Opening hours", note: "Closest page preselected." },
    });
    const dialog = await screen.findByTestId("redirect-dialog");
    expect(within(dialog).queryByTestId("redirect-to")).toBeNull();
    expect(within(dialog).getByRole<HTMLButtonElement>("button", { name: "Create redirect" }).disabled).toBe(true);
    expect(errors.mock.calls.flat().map((part) => String(part)).join(" ")).toContain("'article' is not a page");
  });

  it("keeps a suggestion whose type is a singleton with a route, as the dialog's own picker offers it", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    const types = [
      ...(manifest as { types: Json[] }).types,
      redirectTypeDef,
      {
        key: "singletonPage",
        kind: "entry",
        name: "Singleton page",
        label: "Singleton page",
        singleton: true,
        titleField: "title",
        route: { pattern: "/singleton" },
        fields: [{ key: "title", kind: "text", label: "Title" }],
      },
    ];
    show(serve({ ...answers(madeEntry("redirect", null)), manifestOf: { ...(manifest as { [key: string]: Json }), types } }));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().redirect).toBe(true));
    await start("redirect", {
      path: "/hours",
      suggestion: { id: ids.hours, type: "singletonPage", title: "The one page" },
    });
    const dialog = await screen.findByTestId("redirect-dialog");
    expect(within(dialog).getByTestId("redirect-to").textContent).toContain("The one page");
    expect(errors).not.toHaveBeenCalled();
  });

  it("rejects a path without its slash with a TypeError, and opens no dialog", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    show(serve(answers(madeEntry("redirect", null))));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().redirect).toBe(true));
    await start("redirect", { path: "hours" });
    const result = await settled("redirect");
    expect(result.error).toBeInstanceOf(TypeError);
    expect((result.error as TypeError).message).toContain("must start with '/'");
    expect(screen.queryByTestId("redirect-dialog")).toBeNull();
    expect(errors).not.toHaveBeenCalled();
  });

  it.each([
    ["the shared draft", undefined, "target", "shared", null],
    ["an open changeset", changesets.april, "changeset", changesets.april, changesets.april],
    ["a sent changeset", changesets.newsletter, "target", "shared", null],
  ] as const)("writes a redirect to %s and says where it goes", async (_name, workIn, field, value, madeChangeset) => {
    const entry = madeEntry("redirect", null);
    const { host } = show(serve(answers(entry)), workIn === undefined ? {} : { workIn });
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().redirect).toBe(true));
    await start("redirect", {
      path: "/hours",
      locale: "en",
      suggestion: { id: ids.hours, type: "landingPage", title: "Opening hours" },
    });
    const dialog = await screen.findByTestId("redirect-dialog");
    expect(within(dialog).getByText(new RegExp(workIn === changesets.april ? "^Created in the active request\\." : "^Created as an unpublished draft\\."))).toBeTruthy();
    fireEvent.click(within(dialog).getByRole("button", { name: "Create redirect" }));
    expect(await settled("redirect")).toMatchObject({ value: { id: MADE_ID, type: "redirect", locale: null, changeset: madeChangeset } });
    const create = host.calls.find((call) => pathOf(call) === `${BASE}/entries` && call.method === "POST");
    expect(create?.body).toMatchObject({ type: "redirect", site: "main", [field]: value });
    if (field === "changeset") expect(create?.body).not.toHaveProperty("target");
    else expect(create?.body).not.toHaveProperty("changeset");
  });

  it("stays open on Escape, a press outside and its disabled Cancel while creating, then closes after a failure", async () => {
    let release: () => void = () => undefined;
    const held = new Promise<Answer>((resolve) => {
      release = () => resolve(problem(409, "conflict", "redirectExists", "A redirect from /hours exists already.", "Choose another page or address."));
    });
    const { host } = show(serve({ onCreate: () => held }));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().redirect).toBe(true));
    await start("redirect", {
      path: "/hours",
      locale: "en",
      suggestion: { id: ids.hours, type: "landingPage", title: "Opening hours" },
    });
    const dialog = await screen.findByTestId("redirect-dialog");
    fireEvent.click(within(dialog).getByRole("button", { name: "Create redirect" }));
    await waitFor(() => expect(within(dialog).getByRole<HTMLButtonElement>("button", { name: "Cancel" }).disabled).toBe(true));
    // A second press or Enter while creating sends no second create.
    expect(within(dialog).getByRole("button", { name: "Create redirect" }).hasAttribute("disabled")).toBe(false);
    fireEvent.click(within(dialog).getByRole("button", { name: "Create redirect" }));
    fireEvent.submit(within(dialog).getByRole("button", { name: "Create redirect" }).closest("form")!);
    fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });
    pressOutside();
    expect(screen.getByTestId("redirect-dialog")).toBeTruthy();
    expect(outcome("redirect")?.settled).toBe(false);
    await act(async () => release());
    expect(await within(dialog).findByText(/A redirect from \/hours exists already\./)).toBeTruthy();
    expect(host.calls.filter((call) => pathOf(call) === `${BASE}/entries` && call.method === "POST")).toHaveLength(1);
    expect(within(dialog).getByRole<HTMLButtonElement>("button", { name: "Cancel" }).disabled).toBe(false);
    fireEvent.click(within(dialog).getByRole("button", { name: "Cancel" }));
    expect(await settled("redirect")).toMatchObject({ value: null });
    await waitFor(() => expect(screen.queryByTestId("redirect-dialog")).toBeNull());
  });

  it.each(["path", "leave"] as const)("closes when the section's %s changes during a redirect's create, waits, and doesn't navigate", async (how) => {
    const entry = madeEntry("redirect", null);
    let release: () => void = () => undefined;
    const held = new Promise<Answer>((resolve) => {
      release = () => resolve({ status: 201, body: { entry } });
    });
    const { router } = show(serve({ onCreate: () => held, onRead: () => ({ status: 200, body: entry }) }));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().redirect).toBe(true));
    await start("redirect", {
      path: "/hours",
      locale: "en",
      suggestion: { id: ids.hours, type: "landingPage", title: "Opening hours" },
    });
    const dialog = await screen.findByTestId("redirect-dialog");
    fireEvent.click(within(dialog).getByRole("button", { name: "Create redirect" }));
    await waitFor(() => expect(within(dialog).getByRole<HTMLButtonElement>("button", { name: "Cancel" }).disabled).toBe(true));
    if (how === "path") fireEvent.click(screen.getByTestId("go-other"));
    else
      await act(async () => {
        await router.navigate({ to: "/content" });
      });
    await waitFor(() => expect(screen.queryByTestId("redirect-dialog")).toBeNull());
    expect(outcome("redirect")?.settled).toBe(false);
    await act(async () => release());
    expect(await settled("redirect")).toMatchObject({ value: { id: MADE_ID, type: "redirect", locale: null, changeset: null } });
    expect(router.state.location.pathname).toBe(how === "path" ? "/made/other" : "/content");
  });

  it("shows the core's refusal in the dialog and lets the person change the page or close", async () => {
    const entry = madeEntry("redirect", null);
    const { host } = show(
      serve({
        onCreate: () => problem(409, "conflict", "redirectExists", "A redirect from /hours exists already.", "Choose another page or address."),
        onRead: () => ({ status: 200, body: entry }),
      }),
    );
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().redirect).toBe(true));
    await start("redirect", {
      path: "/hours",
      locale: "en",
      suggestion: { id: ids.hours, type: "landingPage", title: "Opening hours" },
    });
    const dialog = await screen.findByTestId("redirect-dialog");
    fireEvent.click(within(dialog).getByRole("button", { name: "Create redirect" }));
    expect(await within(dialog).findByText(/A redirect from \/hours exists already\./)).toBeTruthy();
    expect(within(dialog).getByTestId("redirect-to").textContent).toContain("Opening hours");
    expect(host.calls.some((call) => pathOf(call) === `${BASE}/entries` && call.method === "POST")).toBe(true);
    fireEvent.click(within(dialog).getByRole("button", { name: "Cancel" }));
    expect(await settled("redirect")).toMatchObject({ value: null });
    await waitFor(() => expect(screen.queryByTestId("redirect-dialog")).toBeNull());
  });
});

describe("the hooks' functions", () => {
  it("keep the same function while the site and the offered types stay the same", async () => {
    show(serve({ ...answers(madeEntry("article")), twoSites: true }), { site: "main" });
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    const first = renders.at(-1)!;
    customTypes = ["article"];
    fireEvent.click(screen.getByTestId("hide-caller"));
    const second = renders.at(-1)!;
    expect(second).not.toBe(first);
    expect(second.article).toBe(first.article);
    expect(second.pages).toBe(first.pages);
    expect(second.custom).toBe(first.custom);
    expect(second.redirect).toBe(first.redirect);

    const switcher = screen.getAllByTestId("site-switcher")[0]!;
    fireEvent.click(within(switcher).getByRole("button"));
    fireEvent.click(await screen.findByRole("option", { name: "Events" }));
    await waitFor(() => expect(renders.at(-1)!.article).not.toBe(first.article));
    expect(renders.at(-1)!.redirect).not.toBe(first.redirect);
  });

  it("gives null on a second call while a dialog is open, and says so in the console", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    show(serve(answers(madeEntry("article"))));
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().custom).toBe(true));
    await start("article", { heading: "New article for the library", title: "Reading list" });
    await screen.findByRole("dialog", { name: "New article for the library" });
    await start("custom", { heading: "Another article", title: "Another" });
    expect(await settled("custom")).toMatchObject({ value: null });
    await start("redirect", { path: "/hours" });
    expect(await settled("redirect")).toMatchObject({ value: null });
    const said = errors.mock.calls.flat().map((part) => String(part)).join(" ");
    expect(said).toContain("useNewEntry: another create dialog is already open.");
    expect(said).toContain("useNewRedirect: another create dialog is already open.");
    fireEvent.click(within(screen.getByTestId("new-entry-dialog")).getByRole("button", { name: "Back" }));
    expect(await settled("article")).toMatchObject({ value: null });
  });

  it("gives null and says so when a kept function is called after the person loses the right to create", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    const fallback = serve(answers(madeEntry("article")));
    const source = statisticsHost();
    let deny = false;
    const handler: Handler = async (call) => {
      if (deny && pathOf(call) === `${BASE}/access`) {
        const answer = await source(call);
        if (answer !== undefined && "body" in answer && answer.body !== null) {
          const body = answer.body as { [key: string]: Json };
          return { status: 200, body: { ...body, operations: (body["operations"] as string[]).filter((name) => name !== "entries.create") } };
        }
      }
      return fallback(call);
    };
    const { queries } = show(handler);
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().redirect).toBe(true));
    const keptArticle = hooks.article!;
    const keptRedirect = hooks.redirect!;
    deny = true;
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["access"] });
    });
    await waitFor(() => expect(readOffered()).toEqual({ article: false, pages: false, many: false, landing: false, inert: false, custom: false, redirect: false }));
    await act(async () => {
      open("kept-article", () => keptArticle({ heading: "New article for the library", title: "Reading list" }));
      open("kept-redirect", () => keptRedirect({ path: "/hours" }));
    });
    expect(await settled("kept-article")).toMatchObject({ value: null });
    expect(await settled("kept-redirect")).toMatchObject({ value: null });
    const said = errors.mock.calls.flat().map((part) => String(part)).join(" ");
    expect(said).toContain("useNewEntry: the person can no longer create any of these types.");
    expect(said).toContain("useNewRedirect: the person can no longer create a redirect here.");
    expect(screen.queryByTestId("new-entry-dialog")).toBeNull();
    expect(screen.queryByTestId("redirect-dialog")).toBeNull();
  });

  it("gives null and says so when a kept function's type is no longer allowed in the chosen site", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    const types = (manifest as { types: Json[] }).types.map((type) =>
      type !== null && typeof type === "object" && !Array.isArray(type) && type["key"] === "article" ? { ...type, allowedSites: ["main"] } : type,
    );
    show(serve({ ...answers(madeEntry("article")), twoSites: true, manifestOf: { ...(manifest as { [key: string]: Json }), types: [...types, redirectTypeDef] } }), { site: "main" });
    await screen.findByRole("heading", { level: 1, name: "Make something" });
    await waitFor(() => expect(readOffered().article).toBe(true));
    const kept = hooks.article!;
    const switcher = screen.getAllByTestId("site-switcher")[0]!;
    fireEvent.click(within(switcher).getByRole("button"));
    fireEvent.click(await screen.findByRole("option", { name: "Events" }));
    await waitFor(() => expect(readOffered().article).toBe(false));
    await act(async () => {
      open("kept", () => kept({ heading: "New article for the library", title: "Reading list" }));
    });
    expect(await settled("kept")).toMatchObject({ value: null });
    expect(errors.mock.calls.flat().map((part) => String(part)).join(" ")).toContain("useNewEntry: the person can no longer create any of these types.");
    expect(screen.queryByTestId("new-entry-dialog")).toBeNull();
  });
});

function pressOutside(): void {
  const overlay = document.querySelector(".modal-overlay");
  if (overlay === null) throw new Error("There is no modal overlay to press.");
  const init = { button: 0, pointerId: 1, pointerType: "mouse", detail: 1 };
  fireEvent.pointerDown(overlay, init);
  fireEvent.mouseDown(overlay, init);
  fireEvent.pointerUp(overlay, init);
  fireEvent.mouseUp(overlay, init);
  fireEvent.click(overlay, init);
}
