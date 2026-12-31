// A reference field marked [RequiresTargetLanguage] and the publish refusal it can cause (issue #838): the picker
// gives a new target every language of the entry, a target made on its own chooses its languages, and a refused
// publish offers to add a missing language to the target in the same layer. The core decides rights; the admin reads
// them from the entries it gets.
import { createMemoryHistory, createRootRoute, createRoute, createRouter, Outlet, RouterProvider } from "@tanstack/react-router";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { useMemo } from "react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { AroniaError } from "@aronia-cms/client";
import { accessOf, axeViolations, fakeHost, problem, type Answer, type Call, type Json } from "./harness.js";
import { changesets } from "../testing/fixtures.js";
import { FakeAdmin, servicesFor, testQueryClient } from "../testing/fakeHost.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { formHost, ScratchForm, type Scratch } from "../testing/editorStory.js";
import { CreateStep } from "../src/editor/CreateEntry.js";
import { readForm } from "../src/model/form.js";
import { NewEntryDialog } from "../src/pages/content/NewEntry.js";
import { PublishProblems } from "../src/pages/changeset/PublishProblems.js";

beforeEach(() => {
  (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width: 1440, height: 900 });
});
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const BASE = "/api/authoring/v1";
const PAGE_ID = "0195f3b0-0000-7000-8000-0000000a0001";
const FORM_ID = "0195f3b0-0000-7000-8000-0000000a0002";
const CS = changesets.april;
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;
const queryOf = (call: Call) => new URL(call.path, "https://cms.example.com").searchParams;

const ola = { kind: "user", id: "ola@example.com", client: "aronia-admin", name: "Ola Nordmann" };
const operations = [
  "access.mine",
  "schema.get",
  "sites.list",
  "entries.find",
  "entries.search",
  "entries.get",
  "entries.create",
  "entries.update",
  "entries.addLocale",
  "drafts.lease",
  "drafts.releaseLease",
  "changesets.get",
  "changesets.list",
  "changesets.addEntry",
];

const formType: Json = {
  key: "form",
  kind: "entry",
  name: "Form",
  label: "Form",
  localized: true,
  titleField: "title",
  allowedSites: ["main"],
  fields: [
    { key: "title", kind: "text", label: "Title", required: true, localized: true },
    { key: "submitText", kind: "text", label: "Send button text", required: true, localized: true },
    { key: "successMessage", kind: "text", label: "Message after sending", nullable: true, localized: true },
  ],
};
const inputType: Json = {
  key: "formShortTextInput",
  kind: "component",
  name: "Short text",
  label: "Short text",
  fields: [{ key: "label", kind: "text", label: "Label", required: true }],
};
const pageType: Json = {
  key: "formPage",
  kind: "page",
  name: "Form page",
  label: "Form page",
  localized: true,
  titleField: "heading",
  route: { pattern: "{parent}/{slug}", tree: true },
  fields: [
    { key: "slug", kind: "slug", builtIn: true, required: true, nullable: false, localized: true },
    { key: "heading", kind: "text", label: "Heading", required: true, localized: true },
    { key: "form", kind: "ref", targets: ["form"], label: "Form", nullable: true, localized: true, requiresTargetLanguage: true },
  ],
};
const noteType: Json = {
  key: "note",
  kind: "entry",
  name: "Note",
  label: "Note",
  localized: true,
  titleField: "title",
  fields: [{ key: "title", kind: "text", label: "Title", required: true, localized: true }],
};
const targetManifest: Json = { types: [formType, inputType, pageType, noteType], objects: [], enums: [], labels: {} };

function formEntry(locales: readonly string[], locale = "en", rights?: { variant: string[]; invariant: string[]; matchedItems?: boolean }): Json {
  return {
    id: FORM_ID,
    type: "form",
    locale,
    sys: {
      site: "main",
      version: null,
      revision: 1,
      status: "unpublished",
      title: "Contact form",
      url: null,
      locales: [...locales],
      createdAt: "2026-11-29T09:00:00Z",
      updatedAt: "2026-11-29T09:00:00Z",
      publishedAt: null,
      firstPublishedAt: null,
      parent: null,
      leases: [],
      ...(rights ? { rights } : {}),
    },
    fields: { title: "Contact form", submitText: "Send", successMessage: "Thank you." },
  };
}

function pageScratch(locales: readonly string[], changeset: string | null = null, locale = "en"): Scratch {
  return {
    localized: true,
    locale,
    fields: [{ key: "form", kind: "ref", targets: ["form"], label: "Form", nullable: true, localized: true, requiresTargetLanguage: true }],
    types: [formType, inputType],
    values: { form: null },
    sys: { locales: [...locales] },
    ...(changeset ? { changeset } : {}),
  };
}

function createHost(scratch: Scratch, options: { failLocales?: readonly string[]; holdCreate?: boolean } = {}) {
  let primary = "en";
  let locales: string[] = [];
  let made = false;
  let held: (() => void) | null = null;
  const waiting = options.holdCreate
    ? new Promise<Answer>((resolve) => {
        held = () => resolve({ status: 201, body: { entry: formEntry(locales, primary) } });
      })
    : null;
  const handler = formHost(scratch, (call) => {
    const path = pathOf(call);
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations }) };
    if (path === `${BASE}/entries` && call.method === "POST") {
      const body = call.body as { locale?: string };
      primary = body.locale ?? "en";
      locales = [primary];
      made = true;
      if (waiting !== null) return waiting;
      return { status: 201, body: { entry: formEntry(locales, primary) } };
    }
    if (path === `${BASE}/entries/${FORM_ID}/locales` && call.method === "POST") {
      const body = call.body as { locale: string };
      if (options.failLocales?.includes(body.locale)) {
        return problem(403, "refused", "missingPermission", "You can't add this language.", "Ask for access.");
      }
      locales = [...locales, body.locale];
      return { status: 201, body: { entry: formEntry(locales, primary) } };
    }
    if (made && path === `${BASE}/entries/${FORM_ID}` && call.method === "GET") return { status: 200, body: formEntry(locales, primary) };
    if (made && path === `${BASE}/entries/${FORM_ID}` && call.method === "PATCH") return { status: 200, body: { entry: formEntry(locales, primary), warnings: [] } };
    if (made && path === `${BASE}/entries/${FORM_ID}/leases`) {
      return { status: 200, body: { entry: FORM_ID, locale: primary, changeset: null, held: true, lease: { locale: primary, layer: null, actor: ola, name: ola.name, since: "2026-11-29T09:00:00Z", expiresAt: "2026-11-29T09:02:00Z" }, takenOver: false, renewAfter: 30 } };
    }
    if (made && path === `${BASE}/entries/${FORM_ID}/leases/release`) return { status: 200, body: { released: true } };
    if (made && path === `${BASE}/entries/${FORM_ID}/events`) return { status: 200, body: { items: [], next: null } };
    return undefined;
  });
  const releaseCreate = held === null ? undefined : () => held!();
  return { fake: fakeHost(handler), releaseCreate };
}

async function openCreate(scratch: Scratch, options: { failLocales?: readonly string[]; holdCreate?: boolean } = {}) {
  const host = createHost(scratch, options);
  render(
    <FakeAdmin services={servicesFor(host.fake)} queries={testQueryClient()}>
      <StoryRouter path="/entries/sample">
        <ScratchForm scratch={scratch} />
      </StoryRouter>
    </FakeAdmin>,
  );
  const row = (await screen.findByText("Form")).closest("[data-path]") as HTMLElement;
  fireEvent.click(within(row).getByRole("button", { name: /Choose/ }));
  const picker = await screen.findByTestId("entry-picker");
  fireEvent.click(await within(picker).findByRole("button", { name: "Create new…" }));
  return { fake: host.fake, releaseCreate: host.releaseCreate, picker, step: await within(picker).findByTestId("create-step") };
}

const creates = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => c.method === "POST" && pathOf(c) === `${BASE}/entries`);
const localeAdds = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => c.method === "POST" && pathOf(c) === `${BASE}/entries/${FORM_ID}/locales`);

describe("creating a [RequiresTargetLanguage] target from a reference", () => {
  it.each([
    { name: "shared drafts", changeset: null, layer: { target: "shared" } },
    { name: "a changeset", changeset: CS, layer: { changeset: CS } },
  ])("says which language it gets with a one-language entry, and adds none, in $name", async ({ changeset, layer }) => {
    const { fake, step } = await openCreate(pageScratch(["en"], changeset));
    expect(within(step).getByTestId("create-languages").textContent).toBe("It gets these languages: English.");
    fireEvent.change(within(step).getByRole("textbox", { name: "Title" }), { target: { value: "Contact form" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await screen.findByTestId("create-form");
    expect(creates(fake)[0]!.body).toMatchObject({ type: "form", site: "main", locale: "en", ...layer, fields: { title: "Contact form" } });
    expect(localeAdds(fake)).toHaveLength(0);
  });

  it.each([
    { name: "shared drafts", changeset: null, layer: { target: "shared" } },
    { name: "a changeset", changeset: CS, layer: { changeset: CS } },
  ])("creates in the edited language, then adds the others empty, in $name", async ({ changeset, layer }) => {
    const { fake, step } = await openCreate(pageScratch(["en", "nb"], changeset));
    expect(within(step).getByTestId("create-languages").textContent).toBe("It gets these languages: English and Norwegian Bokmål.");
    fireEvent.change(within(step).getByRole("textbox", { name: "Title" }), { target: { value: "Contact form" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await screen.findByTestId("create-form");
    expect(creates(fake)[0]!.body).toMatchObject({ type: "form", site: "main", locale: "en", ...layer, fields: { title: "Contact form" } });
    expect(creates(fake)[0]!.body).not.toHaveProperty(changeset ? "target" : "changeset");
    expect(localeAdds(fake).map((c) => c.body)).toEqual([{ locale: "nb", ...layer }]);
    expect(localeAdds(fake)[0]!.body).not.toHaveProperty("from");
    expect(localeAdds(fake)[0]!.body).not.toHaveProperty("fields");
  });

  it("makes the language being edited first, and adds the page's other languages after it", async () => {
    const { fake, step } = await openCreate(pageScratch(["en", "nb"], null, "nb"));
    expect(within(step).getByTestId("create-languages").textContent).toBe("It gets these languages: Norwegian Bokmål and English.");
    fireEvent.change(within(step).getByRole("textbox", { name: "Title" }), { target: { value: "Kontaktskjema" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await screen.findByTestId("create-form");
    expect(creates(fake)[0]!.body).toMatchObject({ type: "form", site: "main", locale: "nb", target: "shared" });
    expect(localeAdds(fake).map((c) => c.body)).toEqual([{ locale: "en", target: "shared" }]);
  });

  it.each([
    { name: "shared drafts", changeset: null, layer: { target: "shared" } },
    { name: "a changeset", changeset: CS, layer: { changeset: CS } },
  ])("still picks the new entry when a language can't be added, naming it, in $name", async ({ changeset, layer }) => {
    const { fake, step } = await openCreate(pageScratch(["en", "nb"], changeset), { failLocales: ["nb"] });
    fireEvent.change(within(step).getByRole("textbox", { name: "Title" }), { target: { value: "Contact form" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    const form = await screen.findByTestId("create-form");
    expect(within(form).getByTestId("create-missing-languages").textContent).toContain("Norwegian Bokmål");
    expect(localeAdds(fake).map((c) => c.body)).toEqual([{ locale: "nb", ...layer }]);
    fireEvent.click(within(form).getByRole("button", { name: "Done" }));
    await waitFor(() => expect(screen.queryByTestId("entry-picker")).toBeNull());
    const notice = await screen.findByTestId("ref-missing-languages");
    expect(notice.textContent).toContain("Norwegian Bokmål");
    await waitFor(() => expect(fake.calls.some((c) => c.method === "PATCH" && pathOf(c) === `${BASE}/entries/0195f3b0-0000-7000-8000-0000000005a1` && JSON.stringify(c.body).includes(FORM_ID))).toBe(true));
  });

  it("doesn't close the picker while the entry and its languages are being made, until there is an answer", async () => {
    const { fake, step, releaseCreate } = await openCreate(pageScratch(["en", "nb"]), { holdCreate: true });
    fireEvent.change(within(step).getByRole("textbox", { name: "Title" }), { target: { value: "Contact form" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(fake.calls.some((c) => c.method === "POST" && pathOf(c) === `${BASE}/entries`)).toBe(true));
    fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(screen.getByTestId("entry-picker")).toBeTruthy();
    releaseCreate!();
    await screen.findByTestId("create-form");
    fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(screen.getByTestId("entry-picker")).toBeTruthy();
  });
});

function ownCreateHost(options: { sites?: Json } = {}) {
  const fake = fakeHost((call): Answer | undefined => {
    const path = pathOf(call);
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations }) };
    if (path === `${BASE}/sites` && options.sites !== undefined) return { status: 200, body: { items: options.sites } };
    if (path === `${BASE}/entries` && call.method === "POST") return { status: 201, body: { entry: formEntry(["en"], "en") } };
    if (path === `${BASE}/entries/${FORM_ID}` && call.method === "GET") return { status: 200, body: formEntry(["en"], "en") };
    if (path === `${BASE}/entries/${FORM_ID}/locales` && call.method === "POST") return { status: 201, body: { entry: formEntry(["en", "nb"], "en") } };
    if (path === `${BASE}/entries/${FORM_ID}/leases`) return { status: 200, body: { entry: FORM_ID, locale: "en", changeset: null, held: true, lease: { locale: "en", layer: null, actor: ola, name: ola.name, since: "2026-11-29T09:00:00Z", expiresAt: "2026-11-29T09:02:00Z" }, takenOver: false, renewAfter: 30 } };
    if (path === `${BASE}/entries/${FORM_ID}/leases/release`) return { status: 200, body: { released: true } };
    if (path === `${BASE}/entries/${FORM_ID}/events`) return { status: 200, body: { items: [], next: null } };
    return undefined;
  });
  return fake;
}

function showOwnCreate(typeKey: string, manifest: Json = targetManifest, options: { sites?: Json; scopeSite?: string | null } = {}) {
  const model = readForm(manifest, "en");
  const fake = ownCreateHost(options);
  let created: { entry: string; missing: readonly string[] } | null = null;
  render(
    <FakeAdmin services={servicesFor(fake)} queries={testQueryClient()}>
      <StoryRouter path="/content">
        <CreateStep
          types={[model.types.get(typeKey)!]}
          scope={{ model, site: options.scopeSite === undefined ? "main" : options.scopeSite, changeset: null, locale: "en" }}
          onBack={() => undefined}
          onCreated={(entry, _type, _changeset, missing) => (created = { entry: entry.id, missing })}
        />
      </StoryRouter>
    </FakeAdmin>,
  );
  return { fake, created: () => created };
}

describe("creating a target on its own", () => {
  it("offers the site's languages with the default chosen from the start, and adds the ones ticked", async () => {
    const { fake, created } = showOwnCreate("form");
    const step = await screen.findByTestId("create-step");
    expect(within(step).getByRole("checkbox", { name: "English" })).toHaveProperty("checked", true);
    expect(within(step).getByRole("checkbox", { name: "Norwegian Bokmål" })).toHaveProperty("checked", false);
    fireEvent.click(within(step).getByRole("checkbox", { name: "Norwegian Bokmål" }));
    fireEvent.change(within(step).getByRole("textbox", { name: "Title" }), { target: { value: "Contact form" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(created()).not.toBeNull());
    expect(creates(fake)[0]!.body).toMatchObject({ type: "form", site: "main", locale: "en", target: "shared", fields: { title: "Contact form" } });
    expect(localeAdds(fake).map((c) => c.body)).toEqual([{ locale: "nb", target: "shared" }]);
    expect(created()!.missing).toEqual([]);
  });

  it.each([
    { name: "a site with one language", typeKey: "form", sites: [{ id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: null, aliases: [], indexable: false }] },
    { name: "a type no marked field can refer to", typeKey: "note", sites: undefined },
  ])("shows no language choice for $name, and creates as before", async ({ typeKey, sites }) => {
    const { fake, created } = showOwnCreate(typeKey, targetManifest, sites === undefined ? {} : { sites });
    const step = await screen.findByTestId("create-step");
    expect(within(step).queryByRole("checkbox")).toBeNull();
    expect(within(step).queryByTestId("create-languages")).toBeNull();
    fireEvent.change(within(step).getByRole("textbox", { name: "Title" }), { target: { value: "Note" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(created()).not.toBeNull());
    expect(creates(fake)[0]!.body).toEqual({ type: typeKey, ...(typeKey === "form" ? { site: "main" } : {}), locale: "en", target: "shared", fields: { title: "Note" } });
    expect(localeAdds(fake)).toHaveLength(0);
  });

  it("limits the languages to the site chosen in the dialog", async () => {
    const multiSite = JSON.parse(JSON.stringify(targetManifest)) as { types: { key: string; allowedSites?: string[] }[] };
    multiSite.types.find((ty) => ty.key === "form")!.allowedSites = ["main", "docs"];
    const sites: Json = [
      { id: "main", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Main" },
      { id: "docs", locales: ["en", "sv"], defaultLocale: "sv", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Docs" },
    ];
    const { fake, created } = showOwnCreate("form", multiSite as unknown as Json, { sites, scopeSite: null });
    const step = await screen.findByTestId("create-step");
    fireEvent.click(within(step).getByRole("checkbox", { name: "Norwegian Bokmål" }));
    fireEvent.change(within(step).getByRole("textbox", { name: "Title" }), { target: { value: "Contact form" } });
    fireEvent.click(within(step).getByRole("button", { name: /Site/ }));
    fireEvent.click(await screen.findByRole("option", { name: "Docs" }));
    await waitFor(() => expect(within(step).queryByRole("checkbox", { name: "Norwegian Bokmål" })).toBeNull());
    expect(within(step).getByRole("checkbox", { name: "Swedish" })).toHaveProperty("checked", true);
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(created()).not.toBeNull());
    expect(creates(fake)[0]!.body).toMatchObject({ type: "form", site: "docs", locale: "sv", target: "shared", fields: { title: "Contact form" } });
    expect(localeAdds(fake)).toHaveLength(0);
  });
});

describe("the New entry dialog", () => {
  it("shows a language that couldn't be added and still opens the entry", async () => {
    const model = readForm(targetManifest, "en");
    const fake = fakeHost((call): Answer | undefined => {
      const path = pathOf(call);
      if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations }) };
      if (path === `${BASE}/entries` && call.method === "POST") return { status: 201, body: { entry: formEntry(["en"], "en") } };
      if (path === `${BASE}/entries/${FORM_ID}/locales` && call.method === "POST") return problem(403, "refused", "missingPermission", "You can't add this language.", "Ask for access.");
      if (path === `${BASE}/entries/${FORM_ID}` && call.method === "GET") return { status: 200, body: formEntry(["en"], "en") };
      return undefined;
    });
    let pathname = () => "";
    function Page() {
      const [built] = useMemo(() => {
        const root = createRootRoute({ component: () => <Outlet /> });
        const any = createRoute({
          getParentRoute: () => root,
          path: "$",
          component: () => (
            <NewEntryDialog
              isOpen
              onClose={() => undefined}
              types={[model.types.get("form")!]}
              scope={{ model, site: "main", changeset: null, locale: "en" }}
              heading="New form"
            />
          ),
        });
        return [createRouter({ routeTree: root.addChildren([any]), basepath: "/admin", history: createMemoryHistory({ initialEntries: ["/admin/content/types/form"] }) })] as const;
      }, []);
      pathname = () => built.state.location.pathname;
      return <RouterProvider router={built} />;
    }
    render(
      <FakeAdmin services={servicesFor(fake)} queries={testQueryClient()}>
        <Page />
      </FakeAdmin>,
    );
    const dialog = await screen.findByTestId("new-entry-dialog");
    fireEvent.click(within(dialog).getByRole("checkbox", { name: "Norwegian Bokmål" }));
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Title" }), { target: { value: "Contact form" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    const warning = await within(dialog).findByTestId("create-missing-languages");
    expect(warning.textContent).toContain("Norwegian Bokmål");
    expect(pathname()).toBe("/content/types/form");
    fireEvent.click(within(dialog).getByRole("button", { name: "Open it" }));
    await waitFor(() => expect(pathname()).toBe(`/entries/${FORM_ID}`));
  });
});

const refusal = () =>
  new AroniaError({
    title: "The entry can't be published",
    status: 422,
    code: "validation",
    reason: "targetLanguageMissing",
    detail: `'/fields/form' of '${PAGE_ID}' points to '${FORM_ID}', which has no 'nb' variant.`,
    hint: "Add the language to the referenced entry with entries.addLocale. The variant doesn't have to be published.",
    fix: { operation: "entries.addLocale", input: { entry: FORM_ID, locale: "nb" } },
    errors: [{ pointer: "/fields/form", code: "targetLanguageMissing", message: `'/fields/form' points to '${FORM_ID}', which has no 'nb' variant`, entry: PAGE_ID, locale: "nb", target: FORM_ID }],
  });

function refusalHost(options: { rights?: { variant: string[]; invariant: string[]; matchedItems?: boolean } } = {}) {
  const fake = fakeHost((call): Answer | undefined => {
    const path = pathOf(call);
    const locale = queryOf(call).get("locale");
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: targetManifest } };
    if (path === `${BASE}/entries/${PAGE_ID}`) {
      return {
        status: 200,
        body: {
          id: PAGE_ID, type: "formPage", locale: locale ?? "en",
          sys: { site: "main", version: null, revision: 2, status: "changed", title: "Contact page", url: "/contact", locales: ["en", "nb"], createdAt: "2026-11-29T09:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] },
          fields: { title: "Contact" },
        },
      };
    }
    if (path === `${BASE}/entries/${FORM_ID}`) return { status: 200, body: formEntry(["en"], locale ?? "en", options.rights) };
    if (path === `${BASE}/entries/${FORM_ID}/locales` && call.method === "POST") {
      return { status: 201, body: { entry: formEntry(["en", "nb"], "en", options.rights) } };
    }
    return undefined;
  });
  return fake;
}

function problemsRouter(error: AroniaError, changeset: string | null) {
  const root = createRootRoute({ component: () => <Outlet /> });
  const any = createRoute({ getParentRoute: () => root, path: "$", component: () => <PublishProblems error={error} changeset={changeset} /> });
  return createRouter({ routeTree: root.addChildren([any]), basepath: "/admin", history: createMemoryHistory({ initialEntries: [`/admin/entries/${PAGE_ID}`] }) });
}

function renderProblems(handler: ReturnType<typeof fakeHost>, changeset: string | null = null, browserLanguages: readonly string[] = ["en-US"]) {
  const created = { current: problemsRouter(refusal(), changeset) };
  render(
    <FakeAdmin services={servicesFor(handler, { browserLanguages })} queries={testQueryClient()}>
      <RouterProvider router={created.current} />
    </FakeAdmin>,
  );
  return { router: () => created.current };
}

describe("adding a missing language from the publish refusal", () => {
  it("offers a button for the target, adds the language in the shared draft, and offers to open it there", async () => {
    const fake = refusalHost();
    const { router } = renderProblems(fake);
    const button = await screen.findByRole("button", { name: "Add Norwegian Bokmål to Contact form" });
    expect(screen.getByText("A language is missing")).toBeTruthy();
    expect(screen.getByText("Contact form has no text in Norwegian Bokmål yet.")).toBeTruthy();
    expect(screen.getByText("Add the language, then publish.")).toBeTruthy();
    expect(screen.queryByText("Needs Contact form in Norwegian Bokmål.")).toBeNull();
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(button);
    await waitFor(() => expect(fake.calls.filter((c) => pathOf(c) === `${BASE}/entries/${FORM_ID}/locales`)).toHaveLength(1));
    expect(fake.calls.find((c) => pathOf(c) === `${BASE}/entries/${FORM_ID}/locales`)!.body).toEqual({ locale: "nb", target: "shared" });
    const notice = await screen.findByTestId(`language-added-${FORM_ID}-nb`);
    expect(notice.getAttribute("role")).toBe("status");
    expect(notice.textContent).toContain("Norwegian Bokmål was added to Contact form.");
    const open = within(notice).getByRole("button", { name: "Open Contact form in Norwegian Bokmål" });
    await waitFor(() => expect(document.activeElement).toBe(open));
    fireEvent.click(open);
    await waitFor(() => expect(router()!.state.location.pathname).toBe(`/entries/${FORM_ID}`));
    expect(queryOf({ path: `${router()!.state.location.pathname}${router()!.state.location.searchStr}`, body: null, method: "GET", authorization: null, idempotencyKey: null, file: null, confirmToken: null }).get("locale")).toBe("nb");
  });

  it("adds in the changeset when the refusal is from a changeset, naming the target and language", async () => {
    const fake = refusalHost();
    renderProblems(fake, CS);
    fireEvent.click(await screen.findByRole("button", { name: "Add Norwegian Bokmål to Contact form" }));
    await waitFor(() => expect(fake.calls.filter((c) => pathOf(c) === `${BASE}/entries/${FORM_ID}/locales`)).toHaveLength(1));
    expect(fake.calls.find((c) => pathOf(c) === `${BASE}/entries/${FORM_ID}/locales`)!.body).toEqual({ locale: "nb", changeset: CS });
    expect(fake.calls.some((c) => pathOf(c) === `${BASE}/entries/${FORM_ID}` && queryOf(c).get("changeset") === CS)).toBe(true);
  });

  it("offers a button for each target and locale in one refusal", async () => {
    const second = "0195f3b0-0000-7000-8000-0000000a0003";
    const both = new AroniaError({
      title: "The entry can't be published",
      status: 422,
      code: "validation",
      reason: "targetLanguageMissing",
      detail: "Two targets lack a language.",
      hint: "Add the languages.",
      fix: null,
      errors: [
        { pointer: "/fields/form", code: "targetLanguageMissing", message: "No nb.", entry: PAGE_ID, locale: "nb", target: FORM_ID },
        { pointer: "/fields/form", code: "targetLanguageMissing", message: "No nb.", entry: PAGE_ID, locale: "nb", target: second },
      ],
    });
    const fake = fakeHost((call): Answer | undefined => {
      const path = pathOf(call);
      if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations }) };
      if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: targetManifest } };
      if (path === `${BASE}/entries/${PAGE_ID}`) return { status: 200, body: { id: PAGE_ID, type: "formPage", locale: "en", sys: { site: "main", title: "Contact page", locales: ["en", "nb", "sv"] }, fields: {} } };
      if (path === `${BASE}/entries/${FORM_ID}`) return { status: 200, body: formEntry(["en"], "en") };
      if (path === `${BASE}/entries/${second}`) return { status: 200, body: { id: second, type: "form", locale: "en", sys: { site: "main", title: "Sign up", locales: ["en"], rights: { variant: ["content.write"], invariant: [], matchedItems: false } }, fields: {} } };
      return undefined;
    });
    function Page() {
      const [built] = useMemo(() => {
        const root = createRootRoute({ component: () => <Outlet /> });
        const any = createRoute({ getParentRoute: () => root, path: "$", component: () => <PublishProblems error={both} changeset={null} /> });
        return [createRouter({ routeTree: root.addChildren([any]), basepath: "/admin", history: createMemoryHistory({ initialEntries: [`/admin/entries/${PAGE_ID}`] }) })] as const;
      }, []);
      return <RouterProvider router={built} />;
    }
    render(
      <FakeAdmin services={servicesFor(fake)} queries={testQueryClient()}>
        <Page />
      </FakeAdmin>,
    );
    const first = await screen.findByRole("button", { name: "Add Norwegian Bokmål to Contact form" });
    const secondButton = await screen.findByRole("button", { name: "Add Norwegian Bokmål to Sign up" });
    expect(first).toBeTruthy();
    expect(secondButton).toBeTruthy();
    expect(first.getAttribute("data-testid")).toBe(`add-language-${FORM_ID}-nb`);
    expect(secondButton.getAttribute("data-testid")).toBe(`add-language-${second}-nb`);
  });

  it("names the target and the language in Norwegian too", async () => {
    renderProblems(refusalHost(), null, ["nb-NO"]);
    expect(await screen.findByRole("button", { name: "Legg til norsk bokmål i Contact form" })).toBeTruthy();
    expect(screen.getByText("Det mangler et språk")).toBeTruthy();
    expect(screen.getByText("Contact form har ikke tekst på norsk bokmål ennå.")).toBeTruthy();
    expect(screen.getByText("Legg til språket, og publiser.")).toBeTruthy();
  });

  it("shows why and no button when the entry's rights don't cover changing it in that language", async () => {
    const fake = refusalHost({ rights: { variant: [], invariant: [], matchedItems: false } });
    renderProblems(fake);
    const why = await screen.findByTestId(`add-language-no-permission-${FORM_ID}-nb`);
    expect(why.textContent).toBe("You can't add Norwegian Bokmål to Contact form: your access doesn't cover it.");
    expect(screen.queryByRole("button", { name: /Add Norwegian/ })).toBeNull();
    // The rule comes from the target entry's rights, read in the missing language.
    expect(fake.calls.some((c) => pathOf(c) === `${BASE}/entries/${FORM_ID}` && queryOf(c).get("locale") === "nb")).toBe(true);
    expect(fake.calls.filter((c) => pathOf(c) === `${BASE}/entries/${FORM_ID}/locales`)).toHaveLength(0);
    expect(await axeViolations()).toEqual([]);
  });
});

describe("a target's languages at the edges", () => {
  it("gives a target of an entry without languages of its own all the site's languages", async () => {
    const scratch: Scratch = { ...pageScratch([]), localized: false };
    const { fake, step } = await openCreate(scratch);
    fireEvent.change(within(step).getByRole("textbox", { name: "Title" }), { target: { value: "Contact form" } });
    expect((within(step).getByRole("button", { name: "Create" }) as HTMLButtonElement).disabled).toBe(false);
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await screen.findByTestId("create-form");
    expect(localeAdds(fake).map((c) => c.body)).toEqual([{ locale: "nb", target: "shared" }]);
  });
  it("keeps Back off while the entry is being made", async () => {
    const { step } = await openCreate(pageScratch(["en", "nb"]), { holdCreate: true });
    fireEvent.change(within(step).getByRole("textbox", { name: "Title" }), { target: { value: "Contact form" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    expect((within(step).getByRole("button", { name: /Back/ }) as HTMLButtonElement).disabled).toBe(true);
  });
  it("has no button for a language the target's site doesn't have", async () => {
    const fake = fakeHost(async (call): Promise<Answer | undefined> => {
      const path = pathOf(call);
      if (path === `${BASE}/sites`) return { status: 200, body: { items: [{ id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: null, aliases: [], indexable: false }] } };
      if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations }) };
      if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: targetManifest } };
      if (path === `${BASE}/entries/${FORM_ID}`) return { status: 200, body: formEntry(["en"], "en") };
      if (path === `${BASE}/entries/${PAGE_ID}`) return { status: 200, body: { id: PAGE_ID, type: "formPage", locale: "en", sys: { site: "docs", title: "Contact page", locales: ["en", "nb"] }, fields: {} } };
      return undefined;
    });
    renderProblems(fake);
    await screen.findByText("Contact form has no text in Norwegian Bokmål yet.");
    await new Promise((r) => setTimeout(r, 200));
    expect(screen.queryByRole("button", { name: /Add Norwegian/ })).toBeNull();
    expect(screen.getByTestId(`add-language-not-on-site-${FORM_ID}-nb`)).toBeTruthy();
  });
  it("adds the language in the shared draft when the changeset has nothing of the target, and says it is empty", async () => {
    const fake = fakeHost(async (call): Promise<Answer | undefined> => {
      const path = pathOf(call);
      if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations }) };
      if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: targetManifest } };
      if (path === `${BASE}/entries/${FORM_ID}/locales`) return { status: 201, body: { entry: formEntry(["en", "nb"], "nb") } };
      if (path === `${BASE}/entries/${FORM_ID}`) return { status: 200, body: formEntry(queryOf(call).has("changeset") ? [] : ["en"], "nb") };
      if (path === `${BASE}/entries/${PAGE_ID}`) return { status: 200, body: { id: PAGE_ID, type: "formPage", locale: "en", sys: { site: "main", title: "Contact page", locales: ["en", "nb"] }, fields: {} } };
      return undefined;
    });
    renderProblems(fake, CS);
    fireEvent.click(await screen.findByRole("button", { name: "Add Norwegian Bokmål to Contact form" }));
    const notice = await screen.findByTestId(`language-added-${FORM_ID}-nb`);
    expect(notice.textContent).toContain("It has no text there yet.");
    expect(localeAdds(fake).map((c) => c.body)).toEqual([{ locale: "nb", target: "shared" }]);
  });
});
