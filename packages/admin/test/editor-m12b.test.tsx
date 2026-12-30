// M12-B in the entry editor against the fake host: locales and Add locale, translation mode and Copy, the history with
// a version on the stage and Bring back, Discard, conflict markers, the picker's Create new, and the working-in switch. The editor holds no
// rules; these check what it sends (dry runs first, confirm tokens, base revisions) and how it shows what comes back.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { focusManager } from "@tanstack/react-query";
import { afterEach, describe, expect, it } from "vitest";
import { accessOf, axeViolations, fakeHost, keepDrawer, openDrawer, renderAt, type Answer, type Call, type Json } from "./harness.js";

afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const BASE = "/api/authoring/v1";
const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
const CS = "0195f3b0-0000-7000-8000-00000000c501";
const url = (call: Call) => new URL(call.path, "https://cms.example.com");
const pathOf = (call: Call) => url(call).pathname;

const manifest: Json = {
  types: [
    {
      key: "article",
      name: "Article",
      label: "Article",
      kind: "page",
      localized: true,
      titleField: "heading",
      route: { pattern: "/{slug}" },
      fields: [
        { key: "slug", kind: "slug", builtIn: true, required: true, localized: true, nullable: false },
        { key: "heading", kind: "text", label: "Heading", required: true, localized: true },
        { key: "summary", kind: "text", label: "Summary", localized: true, nullable: true },
        { key: "publishedOn", kind: "date", label: "Published on", required: true },
        { key: "author", kind: "ref", targets: ["author"], label: "Author", nullable: true },
        { key: "related", kind: "ref", targets: ["page"], label: "Related page", nullable: true },
        { key: "sections", kind: "components", components: ["hero"], label: "Sections", localized: true, default: [] },
      ],
    },
    { key: "author", kind: "entry", name: "Author", titleField: "name", fields: [{ key: "name", kind: "text", label: "Name", required: true }, { key: "bio", kind: "text", label: "Bio", nullable: true }] },
    {
      key: "page",
      kind: "page",
      name: "Page",
      label: "Page",
      titleField: "title",
      route: { pattern: "{parent}/{slug}", tree: true },
      fields: [
        { key: "slug", kind: "slug", builtIn: true, required: true, nullable: false },
        { key: "title", kind: "text", label: "Title", required: true },
      ],
    },
    { key: "hero", kind: "component", name: "Hero", label: "Hero", titleField: "headline", fields: [{ key: "headline", kind: "text", label: "Headline", required: true }] },
  ],
  objects: [],
  enums: [],
  labels: {},
};

type Fields = { [key: string]: Json };

const enFields = (): Fields => ({
  slug: "hello",
  heading: "Hello",
  summary: "In English",
  publishedOn: "2026-11-01",
  author: null,
  related: null,
  sections: [{ key: "a1", type: "hero", sys: { ref: null }, fields: { headline: "Welcome" } }],
});
const nbFields = (): Fields => ({
  slug: "hei",
  heading: "Hei",
  summary: "På norsk",
  publishedOn: "2026-11-01",
  author: null,
  related: null,
  sections: [{ key: "a1", type: "hero", sys: { ref: null }, fields: { headline: "Velkommen" } }],
});

const operations = [
  "access.mine",
  "changesets.create",
  "changesets.get",
  "changesets.list",
  "drafts.checkpoint",
  "drafts.discard",
  "drafts.lease",
  "drafts.resolveConflicts",
  "entries.addLocale",
  "entries.create",
  "entries.diff",
  "entries.events",
  "entries.find",
  "entries.get",
  "entries.getVersion",
  "entries.restoreVersion",
  "entries.search",
  "entries.update",
  "entries.versions",
  "schema.get",
  "sites.list",
];

const mine = { kind: "user", id: "ola@example.com", client: null };

function entryBody(locale: string, fields: Fields, revision: number, sys: { [key: string]: Json } = {}): Json {
  return {
    id: ID,
    type: "article",
    locale,
    sys: {
      site: "main",
      version: null,
      revision,
      status: "changed",
      title: typeof fields["heading"] === "string" ? fields["heading"] : null,
      url: "/hello",
      locales: ["en", "nb"],
      createdAt: "2026-11-01T08:00:00Z",
      updatedAt: "2026-11-29T09:00:00Z",
      publishedAt: "2026-11-02T08:00:00Z",
      firstPublishedAt: "2026-11-02T08:00:00Z",
      parent: null,
      leases: [],
      ...sys,
    },
    fields,
  };
}

interface State {
  fields: { [locale: string]: Fields };
  revision: number;
  locales: string[];
  sys: { [key: string]: Json };
  /** The client access.mine names (the admin's session client); null for a plain token. */
  client: string | null;
}

type MoreHandler = (call: Call, state: State) => Answer | Promise<Answer>;

function host(more?: MoreHandler, setup?: (state: State) => void) {
  const state: State = { fields: { en: enFields(), nb: nbFields() }, revision: 3, locales: ["en", "nb"], sys: {}, client: null };
  setup?.(state);
  const read = (locale: string) => entryBody(locale, state.fields[locale]!, state.revision, { locales: state.locales, ...state.sys });
  const fake = fakeHost(async (call) => {
    const answer = await more?.(call, state);
    if (answer) return answer;
    const path = pathOf(call);
    const locale = url(call).searchParams.get("locale") ?? "en";
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations: [...operations], actor: { kind: "user", id: "ola@example.com", name: "Ola Nordmann", client: state.client, agent: false } }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === `${BASE}/entries/${ID}` && call.method === "GET") {
      if (!state.locales.includes(locale)) return { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "variant", detail: "No such variant." } };
      return { status: 200, body: read(locale) };
    }
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
      const body = call.body as { set?: Fields; locale?: string };
      const at = body.locale ?? "en";
      state.fields[at] = { ...state.fields[at]!, ...(body.set ?? {}) };
      state.revision++;
      return { status: 200, body: { entry: read(at), warnings: [] } };
    }
    if (path === `${BASE}/entries/${ID}/leases`) {
      return { status: 200, body: { entry: ID, locale, changeset: null, held: true, lease: { locale, layer: null, actor: mine, name: "Ola Nordmann", since: "2026-11-29T09:00:00Z", expiresAt: "2026-11-29T09:02:00Z" }, takenOver: false, renewAfter: 30 } };
    }
    if (path === `${BASE}/entries/${ID}/leases/release`) return { status: 200, body: { released: true } };
    if (path === `${BASE}/entries/${ID}/events`) return { status: 200, body: { items: [], next: null } };
    return undefined;
  });
  return { fake, state };
}

type Host = ReturnType<typeof host>;

async function open({ fake }: Host, path = `/admin/entries/${ID}?locale=en`, languages?: string[]) {
  renderAt(path, fake, languages ? { browserLanguages: languages } : {});
  return screen.findByRole("textbox", { name: /^Heading/ });
}

const calls = ({ fake }: Host, method: string, path: string) => fake.calls.filter((c) => c.method === method && pathOf(c) === path);
const patches = (h: Host) => calls(h, "PATCH", `${BASE}/entries/${ID}`);

describe("locales", () => {
  it("lists the site's locales with each variant's status, and Add locale copies one in, then opens it", async () => {
    const h = host(
      ((call, state) => {
        if (pathOf(call) === `${BASE}/entries/${ID}/locales` && call.method === "POST") {
          state.locales = ["en", "nb"];
          state.fields["nb"] = { ...state.fields["en"]! };
          state.revision++;
          return { status: 201, body: { entry: entryBody("nb", state.fields["nb"]!, state.revision, { locales: state.locales }) } };
        }
        return undefined;
      }),
      (state) => {
        state.locales = ["en"];
      },
    );
    await open(h);
    fireEvent.click(screen.getByRole("button", { name: /^Language: English/ }));
    const menu = await screen.findByRole("menu");
    expect(within(menu).getByRole("menuitem", { name: /^English/ })).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(menu).getByRole("menuitem", { name: /^Add Norwegian/ }));
    const dialog = await screen.findByTestId("add-locale");
    expect(within(dialog).getByRole("radio", { name: /A copy of English/ })).toHaveProperty("checked", true);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByRole("button", { name: /^Add Norwegian/ }));
    await waitFor(() => expect(calls(h, "POST", `${BASE}/entries/${ID}/locales`)).toHaveLength(1));
    expect(calls(h, "POST", `${BASE}/entries/${ID}/locales`)[0]!.body).toMatchObject({ locale: "nb", from: "en", target: "shared" });
    // The form opens in the new locale.
    await waitFor(() => expect(h.fake.calls.some((c) => pathOf(c) === `${BASE}/entries/${ID}` && c.method === "GET" && url(c).searchParams.get("locale") === "nb")).toBe(true));
  });
});

describe("translation mode", () => {
  it("offers languages and translation mode for a type where only some fields are localized", async () => {
    // Like the sample's author: the type isn't [Localized], some of its fields are.
    const partial = { ...(manifest as { types: { [key: string]: Json }[] }), types: (manifest as { types: { [key: string]: Json }[] }).types.map((t) => (t["key"] === "article" ? { ...t, localized: false } : t)) };
    const h = host((call) => (pathOf(call) === `${BASE}/schema` ? { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: partial as Json } } : undefined));
    await open(h, `/admin/entries/${ID}?locale=nb`);
    expect(screen.getByTestId("locale-switcher")).toBeTruthy();
    expect(screen.getByRole("textbox", { name: /^Heading/ })).toHaveProperty("value", "Hei");
    fireEvent.click(screen.getByRole("radio", { name: "Translate" }));
    await waitFor(() => expect(screen.getAllByTestId("translation-aside").map((a) => a.dataset["path"])).toContain("summary"));
  });

  it("shows the other locale beside each localized field (nested ones by key), never beside shared fields, and Copy writes a patch", async () => {
    const h = host();
    await open(h, `/admin/entries/${ID}?locale=nb`);
    fireEvent.click(screen.getByRole("radio", { name: "Translate" }));
    // The site's default locale is the other one by default.
    await waitFor(() => expect(screen.getAllByTestId("translation-aside").length).toBeGreaterThan(0));
    const asides = screen.getAllByTestId("translation-aside");
    const paths = asides.map((a) => a.dataset["path"]);
    expect(paths).toContain("heading");
    expect(paths).toContain("summary");
    expect(paths.some((p) => p?.includes("headline"))).toBe(true);
    expect(paths).not.toContain("publishedOn");
    const summary = asides.find((a) => a.dataset["path"] === "summary")!;
    expect(await within(summary).findByText("In English")).toBeTruthy();
    expect(summary.getAttribute("lang")).toBe("en");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(summary).getByRole("button", { name: /Copy/ }));
    await waitFor(() => expect(patches(h)).toHaveLength(1));
    expect(patches(h)[0]!.body).toMatchObject({ locale: "nb", set: { summary: "In English" } });
    expect(screen.getByRole("textbox", { name: /^Summary/ })).toHaveProperty("value", "In English");
    // The choice lasts in this tab.
    expect(sessionStorage.getItem("aronia:translation")).toBe("en");
  });
});

const VERSIONS: Json = {
  items: [
    { id: "v-2", number: 2, locale: "en", kind: "checkpoint", reason: "autosave", note: null, changeset: null, actor: { kind: "user", id: "kari@example.com", client: null, name: "Kari Nordmann" }, createdAt: "2026-11-28T09:00:00Z", parents: ["v-1"], current: false },
    { id: "v-1", number: 1, locale: "en", kind: "published", reason: null, note: "First cut", changeset: null, actor: { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" }, createdAt: "2026-11-02T08:00:00Z", parents: [], current: true },
  ],
  next: null,
};

describe("history", () => {
  it("lists versions with who and why; one pressed takes the stage with what differs, and is brought back after a dry run", async () => {
    let restored = false;
    const h = host(
      ((call, state) => {
        const path = pathOf(call);
        if (path === `${BASE}/entries/${ID}/versions`) return { status: 200, body: VERSIONS };
        if (path === `${BASE}/entries/${ID}/versions/v-1/restore`) {
          const dry = url(call).searchParams.get("dryRun") === "true";
          const before = String(state.fields["en"]!["summary"]);
          if (!dry) {
            restored = true;
            state.fields["en"] = { ...state.fields["en"]!, summary: "Old summary" };
            state.revision++;
          }
          const same = before === "Old summary";
          return { status: 200, body: { entry: entryBody("en", state.fields["en"]!, state.revision), unchanged: same, changes: same ? [] : [{ path: "summary", before, after: "Old summary" }], warnings: [] }, headers: dry ? { "aronia-confirm-token": "ct-restore" } : {} };
        }
        return undefined;
      }),
    );
    await open(h);
    await openDrawer("history");
    const drawer = await screen.findByTestId("history");
    const list = await within(drawer).findByTestId("history-versions");
    expect(within(list).getByText(/Kari Nordmann/)).toBeTruthy();
    expect(within(list).getByText(/First cut/)).toBeTruthy();
    fireEvent.click(within(list).getAllByTestId("history-pick")[1]!);
    const text = await screen.findByTestId("version-text");
    expect(await within(text).findByText("Old summary")).toBeTruthy();
    expect(screen.getByTestId("version-note").textContent).toContain("Ola Nordmann");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(await screen.findByTestId("version-bring-back"));
    await waitFor(() => expect(restored).toBe(true));
    const real = h.fake.calls.filter((c) => pathOf(c).endsWith("/restore") && url(c).searchParams.get("dryRun") !== "true");
    expect(real).toHaveLength(1);
    expect(real[0]!.body).toMatchObject({ target: "shared", baseRevision: 3 });
    expect(real[0]!.confirmToken).toBe("ct-restore");
    // The form reads the draft again and shows what came back, and the version leaves the stage.
    await waitFor(() => expect(screen.getByRole("textbox", { name: /^Summary/ })).toHaveProperty("value", "Old summary"));
    expect(screen.queryByTestId("version-stage")).toBeNull();
    expect(screen.getByTestId("toast").textContent).toContain("is back in the draft");
  });
});

describe("history in a changeset", () => {
  it("names an entry only the changeset has", async () => {
    const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9ec1";
    const AUTHOR = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9ea1";
    const h = host(((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/changesets/${CS}`) return { status: 200, body: { id: CS, title: "Spring", description: null, kind: "manual", state: "open", contentHash: "h", version: 1, conflicts: 0, publishAt: null, publishedAt: null, owner: { kind: "user", id: "ola@example.com", client: null, name: null }, entries: [] } };
      if (path === `${BASE}/entries/${ID}/versions`) return { status: 200, body: VERSIONS };
      if (path === `${BASE}/entries/${ID}/diff`) {
        return { status: 200, body: { entry: ID, type: "article", from: "v-1", to: "draft", parts: [{ locale: "en", before: true, after: true, changes: [{ path: "author", before: null, after: { id: AUTHOR, type: "author" } }] }] } };
      }
      if (path === `${BASE}/entries/${AUTHOR}` && url(call).searchParams.get("changeset") === CS) return { status: 200, body: { id: AUTHOR, type: "author", locale: null, sys: { title: "Ingrid Berg", url: null, site: null }, fields: {} } };
      return undefined;
    }));
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    await openDrawer("history");
    fireEvent.click((await screen.findAllByTestId("history-pick"))[1]!);
    // Restoring isn't answered here, so the differences are entries.diff's.
    expect(await within(await screen.findByTestId("version-text")).findByText("Ingrid Berg")).toBeTruthy();
    // The entry wasn't created in the changeset: its versions are asked by id alone, so shared versions aren't filtered out.
    expect(calls(h, "GET", `${BASE}/entries/${ID}/versions`).map((c) => url(c).searchParams.get("changeset"))).toEqual([null]);
  });

  it("finds an entry created in the changeset by asking again with it after not_found, and pages in the layer that answered", async () => {
    const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9ec2";
    const asked: { changeset: string | null; cursor: string | null }[] = [];
    const notFound = { status: 404, body: { type: "urn:aronia:problem:not_found", title: "Not found", status: 404, code: "not_found", reason: "entry", detail: "There is no entry.", hint: null, fix: null, errors: [] } };
    const h = host((call) => {
      const path = pathOf(call);
      // The cached changeset view doesn't know about the entry that was just created in it: the drawer must not rely
      // on it.
      if (path === `${BASE}/changesets/${CS}`) return { status: 200, body: { id: CS, title: "Spring", description: null, kind: "named", state: "open", contentHash: "h", version: 1, conflicts: 0, publishAt: null, publishedAt: null, owner: { kind: "user", id: "ola@example.com", client: null, name: null }, entries: [] } };
      if (path === `${BASE}/entries/${ID}/versions`) {
        const changeset = url(call).searchParams.get("changeset");
        const cursor = url(call).searchParams.get("cursor");
        asked.push({ changeset, cursor });
        // The entry exists only in the changeset's layer.
        if (changeset !== CS) return notFound;
        if (cursor === "cursor-2") {
          return {
            status: 200,
            body: {
              items: [{ id: "v-0", number: 0, locale: "en", kind: "checkpoint", reason: "save", note: null, changeset: null, actor: { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" }, createdAt: "2026-11-01T08:00:00Z", parents: [], current: false }],
              next: null,
            },
          };
        }
        return { status: 200, body: { items: (VERSIONS as { items: Json[] }).items, next: "cursor-2" } };
      }
      if (path === `${BASE}/entries/${ID}/diff`) return { status: 200, body: { entry: ID, type: "article", from: "published", to: "draft", parts: [] } };
      return undefined;
    });
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    await openDrawer("history");
    const drawer = await screen.findByTestId("history");
    const list = await within(drawer).findByTestId("history-versions");
    await waitFor(() => expect(within(list).getAllByRole("listitem")).toHaveLength(2));
    // The first question is by id alone; only its not_found was followed by the changeset.
    expect(asked).toEqual([
      { changeset: null, cursor: null },
      { changeset: CS, cursor: null },
    ]);
    expect(within(drawer).queryByText("There is no entry.")).toBeNull();
    // The next page stays in the layer that answered the first one.
    fireEvent.click(within(drawer).getByRole("button", { name: "Show more" }));
    await waitFor(() => expect(within(list).getAllByRole("listitem")).toHaveLength(3));
    expect(asked).toEqual([
      { changeset: null, cursor: null },
      { changeset: CS, cursor: null },
      { changeset: CS, cursor: "cursor-2" },
    ]);
  });

  it("asks by id again when the first page is refetched, so a changeset published while the drawer is open shows the entry's versions", async () => {
    const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9ec4";
    const asked: { changeset: string | null; cursor: string | null }[] = [];
    let published = false;
    const notFound = { status: 404, body: { type: "urn:aronia:problem:not_found", title: "Not found", status: 404, code: "not_found", reason: "entry", detail: "There is no entry.", hint: null, fix: null, errors: [] } };
    const h = host((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/changesets/${CS}`) return { status: 200, body: { id: CS, title: "Spring", description: null, kind: "named", state: "open", contentHash: "h", version: 1, conflicts: 0, publishAt: null, publishedAt: null, owner: { kind: "user", id: "ola@example.com", client: null, name: null }, entries: [] } };
      if (path === `${BASE}/entries/${ID}/versions`) {
        const changeset = url(call).searchParams.get("changeset");
        const cursor = url(call).searchParams.get("cursor");
        asked.push({ changeset, cursor });
        if (changeset === null) return published ? { status: 200, body: VERSIONS } : notFound;
        // Once published, the changeset's own checkpoint filter holds nothing for this entry.
        return published ? { status: 200, body: { items: [], next: null } } : { status: 200, body: VERSIONS };
      }
      if (path === `${BASE}/entries/${ID}/diff`) return { status: 200, body: { entry: ID, type: "article", from: "published", to: "draft", parts: [] } };
      return undefined;
    });
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    await openDrawer("history");
    const drawer = await screen.findByTestId("history");
    const list = await within(drawer).findByTestId("history-versions");
    await waitFor(() => expect(within(list).getAllByRole("listitem")).toHaveLength(2));
    expect(asked).toEqual([
      { changeset: null, cursor: null },
      { changeset: CS, cursor: null },
    ]);
    // The changeset is published while the drawer is open; the window coming back refetches the first page.
    published = true;
    act(() => focusManager.setFocused(true));
    await waitFor(() => expect(asked).toEqual([
      { changeset: null, cursor: null },
      { changeset: CS, cursor: null },
      { changeset: null, cursor: null },
    ]));
    await waitFor(() => expect(within(list).getAllByRole("listitem")).toHaveLength(2));
    expect(within(drawer).queryByText("No versions yet")).toBeNull();
  });

  it("asks entries.versions by id alone when the entry exists outside the changeset, even if the changeset says it created it", async () => {
    const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9ec3";
    const asked: (string | null)[] = [];
    const h = host((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/changesets/${CS}`) {
        return { status: 200, body: { id: CS, title: "Spring", description: null, kind: "named", state: "published", contentHash: "h", version: 1, conflicts: 0, publishAt: null, publishedAt: "2026-11-29T09:00:00Z", owner: { kind: "user", id: "ola@example.com", client: null, name: null }, entries: [{ id: ID, type: "article", title: "Hello", created: true, parts: [], changes: [] }] } };
      }
      if (path === `${BASE}/entries/${ID}/versions`) {
        asked.push(url(call).searchParams.get("changeset"));
        return { status: 200, body: VERSIONS };
      }
      if (path === `${BASE}/entries/${ID}/diff`) return { status: 200, body: { entry: ID, type: "article", from: "published", to: "draft", parts: [] } };
      return undefined;
    });
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    await openDrawer("history");
    const list = await within(await screen.findByTestId("history")).findByTestId("history-versions");
    await waitFor(() => expect(within(list).getAllByRole("listitem")).toHaveLength(2));
    // The entry is found by id alone, so the changeset's checkpoint filter never hides its shared versions.
    expect(asked).toEqual([null]);
  });
});

describe("discard", () => {
  it("shows what a dry run says is lost for the chosen locale, honours the confirmation, and reads again", async () => {
    let discarded = false;
    const h = host(
      ((call, state) => {
        if (pathOf(call) === `${BASE}/entries/${ID}/drafts/discard`) {
          const dry = url(call).searchParams.get("dryRun") === "true";
          if (!dry) {
            discarded = true;
            state.fields["en"] = { ...state.fields["en"]!, summary: "Published summary" };
            state.revision++;
          }
          return {
            status: 200,
            body: { entry: ID, target: { kind: "shared" }, parts: [{ locale: "en", changedFields: ["summary", "heading"], conflicts: 0, checkpoint: null }] },
            headers: dry ? { "aronia-confirm-token": "ct-discard" } : {},
          };
        }
        return undefined;
      }),
    );
    await open(h);
    fireEvent.click(screen.getByRole("button", { name: "More actions" }));
    fireEvent.click(await screen.findByRole("menuitem", { name: "Discard draft…" }));
    const dialog = await screen.findByTestId("discard-dialog");
    expect(within(dialog).getByRole("radio", { name: /Only English/ })).toHaveProperty("checked", true);
    const parts = await within(dialog).findByTestId("discard-parts");
    expect(parts.textContent).toContain("Summary");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByRole("button", { name: "Discard" }));
    await waitFor(() => expect(discarded).toBe(true));
    const all = calls(h, "POST", `${BASE}/entries/${ID}/drafts/discard`);
    expect(all[0]!.path).toContain("dryRun=true");
    expect(all[1]!.body).toMatchObject({ target: "shared", locale: "en" });
    await waitFor(() => expect(screen.getByRole("textbox", { name: /^Summary/ })).toHaveProperty("value", "Published summary"));
  });
});

describe("conflict markers", () => {
  it("says that the other value came from a changeset the entry was taken out of", async () => {
    const marker = { field: "summary", base: null, published: null, theirs: "From the campaign", mine: "In English", at: "2026-11-29T08:00:00Z", locale: "en", changeset: "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e51" };
    await open(host(() => undefined, (state) => {
      state.sys = { conflicts: [marker] };
    }));
    expect((await screen.findByTestId("markers-notice")).textContent).toContain("1 field has two edits to choose between");
    const box = await screen.findByTestId("field-marker");
    expect(box.textContent).toContain("also edited in a changeset");
    expect(box.textContent).not.toContain("ublished");
    expect(within(box).getByText("From the campaign")).toBeTruthy();
    expect(within(box).getByRole("button", { name: "Take the changeset's" })).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });

  it("asks about a changeset's edit and a published one to the same field in turn", async () => {
    const changeset = { field: "summary", base: null, published: null, theirs: "From the campaign", mine: "In English", at: "2026-11-29T08:00:00Z", locale: "en", changeset: "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e51" };
    const published = { field: "summary", base: null, published: "v-3", theirs: "Published by Kari", mine: "In English", at: "2026-11-29T09:00:00Z", locale: "en" };
    const h = host(
      ((call, state) => {
        if (pathOf(call) !== `${BASE}/entries/${ID}/conflicts`) return undefined;
        state.sys = { conflicts: [published] };
        state.revision++;
        return { status: 200, body: { entry: entryBody("en", state.fields["en"]!, state.revision), resolved: ["summary"] } };
      }),
      (state) => {
        state.sys = { conflicts: [changeset, published] };
      },
    );
    await open(h);
    expect((await screen.findByTestId("markers-notice")).textContent).toContain("1 field has two edits");
    const box = await screen.findByTestId("field-marker");
    expect(within(box).getByText("From the campaign")).toBeTruthy();
    expect(within(box).queryByText("Published by Kari")).toBeNull();
    fireEvent.click(within(box).getByRole("button", { name: "Keep mine" }));
    await waitFor(() => expect(within(screen.getByTestId("field-marker")).getByText("Published by Kari")).toBeTruthy());
  });

  it("shows base, published and this draft on the field, and resolves it with drafts.resolveConflicts", async () => {
    const marker = { field: "summary", base: "v-1", published: "v-3", theirs: "Published by Kari", mine: "In English", at: "2026-11-29T08:00:00Z", locale: "en" };
    const h = host(
      ((call, state) => {
        const path = pathOf(call);
        if (path === `${BASE}/entries/${ID}/versions/v-1`) return { status: 200, body: { id: "v-1", number: 1, locale: "en", kind: "published", fields: { summary: "The base" } } };
        if (path === `${BASE}/entries/${ID}/conflicts`) {
          state.sys = { conflicts: [] };
          state.fields["en"] = { ...state.fields["en"]!, summary: "Published by Kari" };
          state.revision++;
          return { status: 200, body: { entry: entryBody("en", state.fields["en"]!, state.revision), resolved: ["summary"] } };
        }
        return undefined;
      }),
      (state) => {
        state.sys = { conflicts: [marker] };
      },
    );
    await open(h);
    expect(await screen.findByTestId("markers-notice")).toBeTruthy();
    const box = await screen.findByTestId("field-marker");
    expect(within(box).getByText("Published by Kari")).toBeTruthy();
    expect(await within(box).findByText("The base")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(box).getByRole("button", { name: "Take theirs" }));
    await waitFor(() => expect(calls(h, "POST", `${BASE}/entries/${ID}/conflicts`)).toHaveLength(1));
    expect(calls(h, "POST", `${BASE}/entries/${ID}/conflicts`)[0]!.body).toMatchObject({ locale: "en", resolutions: [{ field: "summary", take: "theirs" }], baseRevision: 3 });
    await waitFor(() => expect(screen.queryByTestId("field-marker")).toBeNull());
    expect(screen.getByRole("textbox", { name: /^Summary/ })).toHaveProperty("value", "Published by Kari");
  });
});

describe("the picker's Create new", () => {
  const AUTHOR = "01a24817-08d9-7964-bd5d-d2bfa23f89f6";
  it("creates an entry where edits go, fills it in with the editor's form, and picks it when done", async () => {
    let name = "Ingrid";
    const author = () => ({ id: AUTHOR, type: "author", locale: null, sys: { ...(entryBody("en", {}, 1) as { sys: object }).sys, site: null, title: name, locales: [] }, fields: { name } });
    const h = host(
      ((call) => {
        const path = pathOf(call);
        if (path === `${BASE}/entries` && call.method === "POST") return { status: 201, body: { entry: author() } };
        if (path === `${BASE}/entries/${AUTHOR}` && call.method === "GET") return { status: 200, body: author() };
        if (path === `${BASE}/entries/${AUTHOR}` && call.method === "PATCH") {
          name = ((call.body as { set: { name: string } }).set.name);
          return { status: 200, body: { entry: author(), warnings: [] } };
        }
        return undefined;
      }),
    );
    await open(h);
    const field = screen.getByText("Author").closest("[data-path]") as HTMLElement;
    fireEvent.click(within(field).getByRole("button", { name: /Choose/ }));
    const picker = await screen.findByTestId("entry-picker");
    fireEvent.click(within(picker).getByRole("button", { name: "Create new…" }));
    const step = await within(picker).findByTestId("create-step");
    expect(await axeViolations()).toEqual([]);
    fireEvent.change(within(step).getByRole("textbox", { name: "Name" }), { target: { value: "Ingrid" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    const form = await within(picker).findByTestId("create-form");
    const created = calls(h, "POST", `${BASE}/entries`)[0]!;
    expect(created.body).toMatchObject({ type: "author", target: "shared", fields: { name: "Ingrid" } });
    expect(created.body).not.toHaveProperty("site");
    const nameBox = within(form).getByRole("textbox", { name: /^Name/ });
    fireEvent.change(nameBox, { target: { value: "Ingrid Berg" } });
    expect(await axeViolations()).toEqual([]);
    await act(async () => fireEvent.click(within(form).getByRole("button", { name: "Done" })));
    await waitFor(() => expect(screen.queryByTestId("entry-picker")).toBeNull());
    expect(calls(h, "PATCH", `${BASE}/entries/${AUTHOR}`)[0]!.body).toMatchObject({ set: { name: "Ingrid Berg" } });
    // Picked: the article's author is the new entry.
    await waitFor(() => expect(patches(h).some((p) => JSON.stringify(p.body).includes(AUTHOR))).toBe(true));
  });

  it("shows the starting content the core filled in on the created entry", async () => {
    const AUTHOR = "01a24817-08d9-7964-bd5d-d2bfa23f89f8";
    const created = {
      id: AUTHOR,
      type: "author",
      locale: null,
      sys: { ...(entryBody("en", {}, 1) as { sys: object }).sys, site: null, title: "Ingrid", locales: [] },
      fields: { name: "Ingrid", bio: "Starting bio" },
    };
    const h = host(((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/entries` && call.method === "POST") return { status: 201, body: { entry: created } };
      if (path === `${BASE}/entries/${AUTHOR}` && call.method === "GET") return { status: 200, body: created };
      return undefined;
    }));
    await open(h);
    const field = screen.getByText("Author").closest("[data-path]") as HTMLElement;
    fireEvent.click(within(field).getByRole("button", { name: /Choose/ }));
    const picker = await screen.findByTestId("entry-picker");
    fireEvent.click(within(picker).getByRole("button", { name: "Create new…" }));
    const step = await within(picker).findByTestId("create-step");
    fireEvent.change(within(step).getByRole("textbox", { name: "Name" }), { target: { value: "Ingrid" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    const form = await within(picker).findByTestId("create-form");
    expect(within(form).getByRole("textbox", { name: /^Bio/ })).toHaveProperty("value", "Starting bio");
  });

  it("places a tree page under a parent the manifest's tree rules allow, with the slug following the title", async () => {
    const HOME = "01a24817-08d9-7964-bd5d-d2bfa23f8000";
    const h = host(
      ((call) => {
        const path = pathOf(call);
        if (path === `${BASE}/entries` && call.method === "GET" && url(call).searchParams.getAll("type").includes("page") && !url(call).searchParams.has("q")) {
          return { status: 200, body: { items: [{ id: HOME, type: "page", title: "Home", status: "published", locales: [], url: "/", site: "main", updatedAt: "2026-11-01T08:00:00Z" }], next: null } };
        }
        if (path === `${BASE}/entries` && call.method === "POST") return { status: 400, body: { type: "about:blank", title: "Stop", status: 400, code: "badInput", reason: "badInput", detail: "Stopped here." } };
        return undefined;
      }),
    );
    await open(h);
    const field = screen.getByText("Related page").closest("[data-path]") as HTMLElement;
    fireEvent.click(within(field).getByRole("button", { name: /Choose/ }));
    const picker = await screen.findByTestId("entry-picker");
    fireEvent.click(await within(picker).findByRole("button", { name: "Create new…" }));
    const step = await within(picker).findByTestId("create-step");
    fireEvent.change(within(step).getByRole("textbox", { name: "Title" }), { target: { value: "About us" } });
    const slug = within(step).getByRole("textbox", { name: "Address name" });
    expect(slug).toHaveProperty("value", "about-us");
    fireEvent.change(slug, { target: { value: "About.us" } });
    expect(within(step).getByText(/Use lowercase letters, digits, hyphens \(-\) and underscores \(_\), starting and ending with a letter or digit\./)).toBeTruthy();
    expect(within(step).getByRole<HTMLButtonElement>("button", { name: "Create" }).disabled).toBe(true);
    fireEvent.change(slug, { target: { value: "about_us--2" } });
    expect(within(step).queryByText(/Use lowercase letters/)).toBeNull();
    await waitFor(() => expect(step.textContent).toContain("Home"));
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(calls(h, "POST", `${BASE}/entries`)).toHaveLength(1));
    expect(calls(h, "POST", `${BASE}/entries`)[0]!.body).toMatchObject({ type: "page", site: "main", parent: HOME, fields: { title: "About us", slug: "about_us--2" } });
    // A refusal shows as it comes, in the dialog.
    expect(await within(picker).findByText(/Stopped here\./)).toBeTruthy();
  });
});

describe("the picker's Create new, made safe", () => {
  const AUTHOR = "01a24817-08d9-7964-bd5d-d2bfa23f89f7";
  const author = (name: string) => ({ id: AUTHOR, type: "author", locale: null, sys: { ...(entryBody("en", {}, 1) as { sys: object }).sys, site: null, title: name, locales: [] }, fields: { name } });
  const openCreate = async (h: Host, field: string) => {
    await open(h);
    const row = screen.getByText(field).closest("[data-path]") as HTMLElement;
    fireEvent.click(within(row).getByRole("button", { name: /Choose/ }));
    const picker = await screen.findByTestId("entry-picker");
    fireEvent.click(await within(picker).findByRole("button", { name: "Create new…" }));
    return { picker, step: await within(picker).findByTestId("create-step") };
  };

  it("sends one idempotency key per attempt, again on a retry, and only reads the entry once it is made", async () => {
    let posts = 0;
    let gets = 0;
    const h = host(((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/entries` && call.method === "POST") {
        posts++;
        // The first answer is lost on the way.
        return posts === 1 ? { status: 503, body: { type: "about:blank", title: "Unavailable", status: 503, code: "unavailable", reason: "unavailable", detail: "Try again." } } : { status: 201, body: { entry: author("Ingrid") } };
      }
      if (path === `${BASE}/entries/${AUTHOR}` && call.method === "GET") {
        gets++;
        return gets === 1 ? { status: 503, body: { type: "about:blank", title: "Unavailable", status: 503, code: "unavailable", reason: "unavailable", detail: "Read failed." } } : { status: 200, body: author("Ingrid") };
      }
      return undefined;
    }));
    const { picker, step } = await openCreate(h, "Author");
    fireEvent.change(within(step).getByRole("textbox", { name: "Name" }), { target: { value: "Ingrid" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    expect(await within(step).findByText(/Try again\./)).toBeTruthy();
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    // Made, but the read failed: trying again only reads it.
    expect(await within(step).findByText(/Read failed\./)).toBeTruthy();
    const made = calls(h, "POST", `${BASE}/entries`);
    expect(made).toHaveLength(2);
    expect(made[0]!.idempotencyKey).toBeTruthy();
    expect(made[1]!.idempotencyKey).toBe(made[0]!.idempotencyKey);
    fireEvent.click(within(step).getByRole("button", { name: "Open it" }));
    expect(await within(picker).findByTestId("create-form")).toBeTruthy();
    expect(calls(h, "POST", `${BASE}/entries`)).toHaveLength(2);
  });

  it("takes the new entry's lease and holds a refused value in its form, with Done kept until it is dealt with", async () => {
    const h = host(((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/entries` && call.method === "POST") return { status: 201, body: { entry: author("Ingrid") } };
      if (path === `${BASE}/entries/${AUTHOR}` && call.method === "GET") return { status: 200, body: author("Ingrid") };
      if (path === `${BASE}/entries/${AUTHOR}` && call.method === "PATCH") {
        return { status: 400, body: { type: "about:blank", title: "Invalid", status: 400, code: "validation", reason: "fieldInvalid", detail: "Invalid.", errors: [{ pointer: "/set/name", code: "fieldInvalid", message: "'name' is too long" }] } };
      }
      if (path === `${BASE}/entries/${AUTHOR}/leases`) {
        return { status: 200, body: { entry: AUTHOR, locale: null, changeset: null, held: true, lease: { locale: null, layer: null, actor: mine, name: "Ola Nordmann", since: "2026-11-29T09:00:00Z", expiresAt: "2026-11-29T09:02:00Z" }, takenOver: false, renewAfter: 30 } };
      }
      return undefined;
    }));
    const { picker, step } = await openCreate(h, "Author");
    fireEvent.change(within(step).getByRole("textbox", { name: "Name" }), { target: { value: "Ingrid" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    const form = await within(picker).findByTestId("create-form");
    await waitFor(() => expect(calls(h, "POST", `${BASE}/entries/${AUTHOR}/leases`).length + calls(h, "PUT", `${BASE}/entries/${AUTHOR}/leases`).length).toBeGreaterThan(0));
    fireEvent.change(within(form).getByRole("textbox", { name: /^Name/ }), { target: { value: "A name far too long" } });
    await act(async () => fireEvent.click(within(form).getByRole("button", { name: "Done" })));
    const notice = await within(form).findByTestId("unsaved-changes");
    expect(notice.textContent).toContain("“Name” is too long");
    expect(screen.getByTestId("entry-picker")).toBeTruthy();
    expect(within(form).getByRole("textbox", { name: /^Name/ })).toHaveProperty("value", "A name far too long");
    expect(await axeViolations()).toEqual([]);
  });

  it("finds a tree page's parent by searching the allowed parent types", async () => {
    const HOME = "01a24817-08d9-7964-bd5d-d2bfa23f8000";
    const ABOUT = "01a24817-08d9-7964-bd5d-d2bfa23f8001";
    const h = host(((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/entries` && call.method === "GET" && url(call).searchParams.getAll("type").includes("page")) {
        return { status: 200, body: { items: [{ id: HOME, type: "page", title: "Home", status: "published", locales: [], url: "/", site: "main", updatedAt: "2026-11-01T08:00:00Z" }], next: null } };
      }
      if (path === `${BASE}/entries/search`) {
        expect(url(call).searchParams.get("q")).toBe("Abo");
        expect(url(call).searchParams.getAll("type")).toEqual(["page"]);
        return { status: 200, body: { items: [{ entry: { id: ABOUT, type: "page", title: "About us", status: "published", locales: [], url: "/about", site: "main", updatedAt: "2026-11-01T08:00:00Z" }, score: 1, highlights: [] }], next: null } };
      }
      if (path === `${BASE}/entries` && call.method === "POST") return { status: 400, body: { type: "about:blank", title: "Stop", status: 400, code: "badInput", reason: "badInput", detail: "Stopped here." } };
      return undefined;
    }));
    const { picker, step } = await openCreate(h, "Related page");
    fireEvent.change(within(step).getByRole("textbox", { name: "Title" }), { target: { value: "Team" } });
    // The latest page is chosen until the person picks.
    await waitFor(() => expect(within(step).getByRole("radio", { name: /Home/ })).toHaveProperty("checked", true));
    fireEvent.change(within(step).getByRole("searchbox", { name: "Find the page to put it under" }), { target: { value: "Abo" } });
    fireEvent.click(await within(step).findByRole("radio", { name: /About us/ }, { timeout: 2000 }));
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(calls(h, "POST", `${BASE}/entries`)).toHaveLength(1));
    expect(calls(h, "POST", `${BASE}/entries`)[0]!.body).toMatchObject({ type: "page", parent: ABOUT, fields: { title: "Team", slug: "team" } });
    expect(await within(picker).findByText(/Stopped here\./)).toBeTruthy();
  });
});

describe("creating references to types limited to sites", () => {
  const MADE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e90";
  const siteItems: Json = [
    { id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Main", labels: { en: "Main", nb: "Hoved" } },
    { id: "docs", locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Docs", labels: { en: "Docs", nb: "Dokumentasjon" } },
  ];
  const sitesManifest: Json = {
    ...manifest,
    types: [
      ...(manifest["types"] as Json[]).map((t) => {
        const type = t as { [key: string]: Json };
        if (type["key"] === "author") return { ...type, allowedSites: ["main", "docs"] };
        if (type["key"] === "article")
          return { ...type, fields: [...(type["fields"] as Json[]), { key: "guide", kind: "ref", targets: ["guide"], label: "Guide", nullable: true }] };
        return t;
      }),
      { key: "quote", kind: "entry", name: "Quote", label: "Quote", titleField: "text", allowedSites: ["main", "docs"], fields: [{ key: "text", kind: "text", label: "Text", required: true }] },
      { key: "guide", kind: "entry", name: "Guide", label: "Guide", titleField: "text", allowedSites: ["docs"], fields: [{ key: "text", kind: "text", label: "Text", required: true }] },
      {
        key: "holder",
        kind: "entry",
        name: "Holder",
        label: "Holder",
        titleField: "name",
        fields: [
          { key: "name", kind: "text", label: "Name", required: true },
          { key: "optionalQuote", kind: "ref", targets: ["quote"], label: "Optional quote", nullable: true },
          { key: "requiredQuote", kind: "ref", targets: ["quote"], label: "Required quote", required: true, nullable: false },
          { key: "hiddenQuote", kind: "ref", targets: ["hidden"], label: "Hidden quote", nullable: true },
        ],
      },
      { key: "hidden", kind: "entry", name: "Hidden", label: "Hidden", titleField: "text", allowedSites: ["hidden"], fields: [{ key: "text", kind: "text", label: "Text", required: true }] },
      {
        key: "sharedNote",
        kind: "entry",
        name: "Shared note",
        label: "Shared note",
        localized: true,
        titleField: "title",
        fields: [
          { key: "title", kind: "text", label: "Title", required: true, localized: true },
          { key: "related", kind: "ref", targets: ["localizedPage"], label: "Related page", nullable: true },
        ],
      },
      {
        key: "localizedPage",
        kind: "page",
        name: "Localized page",
        label: "Localized page",
        localized: true,
        titleField: "title",
        route: { pattern: "/guides/{slug}" },
        fields: [
          { key: "slug", kind: "slug", builtIn: true, required: true, nullable: false, localized: true },
          { key: "title", kind: "text", label: "Title", required: true, localized: true },
        ],
      },
    ],
  };
  const holderEntry = (): Json => ({
    id: ID,
    type: "holder",
    locale: null,
    sys: {
      site: null,
      version: null,
      revision: 1,
      status: "changed",
      title: "Holder",
      url: null,
      locales: [],
      createdAt: "2026-11-01T08:00:00Z",
      updatedAt: "2026-11-29T09:00:00Z",
      publishedAt: null,
      firstPublishedAt: null,
      parent: null,
      leases: [],
    },
    fields: { name: "Holder", optionalQuote: null, requiredQuote: null },
  });

  function sitesHost(entry: Json, options: { sites?: Json[]; manifest?: Json; sitesReady?: Promise<Json[]> } = {}) {
    let made: { type: string; site: string | null; fields: Fields } | null = null;
    const madeEntry = (): Json => ({
      id: MADE,
      type: made!.type,
      locale: null,
      sys: {
        site: made!.site,
        version: null,
        revision: 1,
        status: "unpublished",
        title: (made!.fields["name"] ?? made!.fields["text"] ?? null) as Json,
        url: null,
        locales: [],
        createdAt: "2026-11-29T10:00:00Z",
        updatedAt: "2026-11-29T10:00:00Z",
        publishedAt: null,
        firstPublishedAt: null,
        parent: null,
        leases: [],
      },
      fields: made!.fields,
    });
    return fakeHost((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations: [...operations] }) };
      if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: options.manifest ?? sitesManifest } };
      if (path === `${BASE}/sites`) return Promise.resolve(options.sitesReady ?? options.sites ?? siteItems).then((items) => ({ status: 200, body: { items } }));
      if (path === `${BASE}/entries/${ID}` && call.method === "GET") return { status: 200, body: entry };
      if (path === `${BASE}/entries` && call.method === "POST") {
        const body = call.body as { type: string; site?: string; fields: Fields };
        made = { type: body.type, site: body.site ?? null, fields: body.fields };
        return { status: 201, body: { entry: madeEntry() } };
      }
      if (path === `${BASE}/entries/${MADE}` && call.method === "GET" && made) return { status: 200, body: madeEntry() };
      if (path === `${BASE}/entries/${MADE}/leases`) {
        return { status: 200, body: { entry: MADE, locale: null, changeset: null, held: true, lease: { locale: null, layer: null, actor: mine, name: "Ola Nordmann", since: "2026-11-29T09:00:00Z", expiresAt: "2026-11-29T09:02:00Z" }, takenOver: false, renewAfter: 30 } };
      }
      if (path === `${BASE}/entries/${MADE}/leases/release`) return { status: 200, body: { released: true } };
      if (path === `${BASE}/entries/${MADE}/events`) return { status: 200, body: { items: [], next: null } };
      return undefined;
    });
  }

  const choose = (label: string) => {
    const row = screen.getByText(label).closest("[data-path]") as HTMLElement;
    fireEvent.click(within(row).getByRole("button", { name: /Choose/ }));
  };

  it("sends the open entry's site when creating a type with [AllowedIn]", async () => {
    const h = sitesHost(entryBody("en", enFields(), 3));
    renderAt(`/admin/entries/${ID}?locale=en`, h);
    await screen.findByRole("textbox", { name: /^Heading/ });
    choose("Author");
    const picker = await screen.findByTestId("entry-picker");
    fireEvent.click(within(picker).getByRole("button", { name: "Create new…" }));
    const step = await within(picker).findByTestId("create-step");
    expect(within(step).queryByRole("button", { name: /Site/ })).toBeNull();
    fireEvent.change(within(step).getByRole("textbox", { name: "Name" }), { target: { value: "Ingrid" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")?.body).toMatchObject({ type: "author", site: "main", target: "shared", fields: { name: "Ingrid" } }));
  });

  it("doesn't offer Create new for a type not allowed in the open entry's site", async () => {
    const h = sitesHost(entryBody("en", enFields(), 3));
    renderAt(`/admin/entries/${ID}?locale=en`, h);
    await screen.findByRole("textbox", { name: /^Heading/ });
    choose("Guide");
    const picker = await screen.findByTestId("entry-picker");
    expect(within(picker).queryByRole("button", { name: "Create new…" })).toBeNull();
  });

  it("lets a shared entry's optional reference create a site's type, asking for the site", async () => {
    const h = sitesHost(holderEntry());
    renderAt(`/admin/entries/${ID}`, h);
    await screen.findByRole("textbox", { name: /^Name/ });
    choose("Optional quote");
    const picker = await screen.findByTestId("entry-picker");
    fireEvent.click(within(picker).getByRole("button", { name: "Create new…" }));
    const step = await within(picker).findByTestId("create-step");
    fireEvent.click(within(step).getByRole("button", { name: /Site/ }));
    fireEvent.click(await screen.findByRole("option", { name: "Docs" }));
    fireEvent.change(within(step).getByRole("textbox", { name: "Text" }), { target: { value: "From a shared entry" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() =>
      expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")?.body).toMatchObject({ type: "quote", site: "docs", target: "shared", fields: { text: "From a shared entry" } }),
    );
  });

  it("doesn't offer a shared entry's required reference anything it can't refer to", async () => {
    const h = sitesHost(holderEntry());
    renderAt(`/admin/entries/${ID}`, h);
    await screen.findByRole("textbox", { name: /^Name/ });
    choose("Required quote");
    const picker = await screen.findByTestId("entry-picker");
    expect(within(picker).queryByRole("button", { name: "Create new…" })).toBeNull();
  });

  it("doesn't offer Create new for a type with no visible allowed site", async () => {
    const h = sitesHost(holderEntry());
    renderAt(`/admin/entries/${ID}`, h);
    await screen.findByRole("textbox", { name: /^Name/ });
    choose("Hidden quote");
    const picker = await screen.findByTestId("entry-picker");
    expect(within(picker).queryByRole("button", { name: "Create new…" })).toBeNull();
  });

  it("keeps the open entry's site while the site list loads", async () => {
    // The site list is still pending: the open article's own site is enough to offer and send it.
    let resolveSites: (items: Json[]) => void = () => undefined;
    const sitesReady = new Promise<Json[]>((resolve) => {
      resolveSites = resolve;
    });
    const h = sitesHost(entryBody("en", enFields(), 3), { sitesReady });
    // What has the stage isn't known without the sites: the fields are in the drawer meanwhile.
    keepDrawer();
    renderAt(`/admin/entries/${ID}?locale=en`, h);
    await screen.findByRole("textbox", { name: /^Heading/ });
    choose("Author");
    const picker = await screen.findByTestId("entry-picker");
    fireEvent.click(within(picker).getByRole("button", { name: "Create new…" }));
    const step = await within(picker).findByTestId("create-step");
    expect(within(step).queryByRole("button", { name: /Site/ })).toBeNull();
    fireEvent.change(within(step).getByRole("textbox", { name: "Name" }), { target: { value: "Ingrid" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() =>
      expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")?.body).toMatchObject({
        type: "author",
        site: "main",
        target: "shared",
        fields: { name: "Ingrid" },
      }),
    );
    await act(async () => {
      resolveSites(siteItems);
    });
  });

  const thirdSite: Json = {
    id: "third",
    locales: ["en"],
    defaultLocale: "en",
    urlStrategy: "localePrefixExceptDefault",
    origin: null,
    aliases: [],
    indexable: false,
    label: "Third",
    labels: { en: "Third" },
  };

  for (const [name, served] of [
    ["only docs", [siteItems[1]!]],
    ["docs and third", [siteItems[1]!, thirdSite]],
  ] as const) {
    it(`doesn't offer Create new for an [AllowedIn] type in an entry of main when sites.list is ${name}`, async () => {
      const h = sitesHost(entryBody("en", enFields(), 3), { sites: [...served] });
      renderAt(`/admin/entries/${ID}?locale=en`, h);
      await screen.findByRole("textbox", { name: /^Heading/ });
      choose("Author");
      const picker = await screen.findByTestId("entry-picker");
      expect(within(picker).queryByRole("button", { name: "Create new…" })).toBeNull();
    });

    it(`doesn't offer Create new for a page in an entry of main when sites.list is ${name}`, async () => {
      const h = sitesHost(entryBody("en", enFields(), 3), { sites: [...served] });
      renderAt(`/admin/entries/${ID}?locale=en`, h);
      await screen.findByRole("textbox", { name: /^Heading/ });
      choose("Related page");
      const picker = await screen.findByTestId("entry-picker");
      expect(within(picker).queryByRole("button", { name: "Create new…" })).toBeNull();
    });
  }

  it("never falls back to another site when the site list changes under an open create dialog", async () => {
    let resolveSites: (items: Json[]) => void = () => undefined;
    const sitesReady = new Promise<Json[]>((resolve) => {
      resolveSites = resolve;
    });
    const h = sitesHost(entryBody("en", enFields(), 3), { sitesReady });
    // What has the stage isn't known without the sites: the fields are in the drawer meanwhile.
    keepDrawer();
    renderAt(`/admin/entries/${ID}?locale=en`, h);
    await screen.findByRole("textbox", { name: /^Heading/ });
    choose("Author");
    const picker = await screen.findByTestId("entry-picker");
    fireEvent.click(within(picker).getByRole("button", { name: "Create new…" }));
    const step = await within(picker).findByTestId("create-step");
    expect(within(step).queryByRole("button", { name: /Site/ })).toBeNull();
    // The site list now loads without main: the type is no longer offered and never falls back to docs.
    await act(async () => {
      resolveSites([siteItems[1]!]);
    });
    await waitFor(() => expect(within(picker).queryByRole("button", { name: "Create" })).toBeNull());
    expect(within(picker).queryByRole("button", { name: /Site/ })).toBeNull();
    expect(h.calls.some((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")).toBe(false);
  });

  it("keeps the form's locale when the created site has it", async () => {
    const sharedNote: Json = {
      id: ID,
      type: "sharedNote",
      locale: "nb",
      sys: {
        site: null,
        version: null,
        revision: 1,
        status: "changed",
        title: "Merknad",
        url: null,
        locales: ["en", "nb"],
        createdAt: "2026-11-01T08:00:00Z",
        updatedAt: "2026-11-29T09:00:00Z",
        publishedAt: null,
        firstPublishedAt: null,
        parent: null,
        leases: [],
      },
      fields: { title: "Merknad", related: null },
    };
    const oneSite: Json = [
      { id: "main", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Main", labels: { en: "Main" } },
    ];
    const h = sitesHost(sharedNote, { sites: oneSite });
    renderAt(`/admin/entries/${ID}?locale=nb`, h);
    await screen.findByRole("textbox", { name: /^Title/ });
    choose("Related page");
    const picker = await screen.findByTestId("entry-picker");
    fireEvent.click(within(picker).getByRole("button", { name: "Create new…" }));
    const step = await within(picker).findByTestId("create-step");
    expect(within(step).queryByRole("button", { name: /Site/ })).toBeNull();
    fireEvent.change(within(step).getByRole("textbox", { name: "Title" }), { target: { value: "Guide" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() =>
      expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")?.body).toMatchObject({
        type: "localizedPage",
        site: "main",
        locale: "nb",
        target: "shared",
        fields: { title: "Guide", slug: "guide" },
      }),
    );
  });
});

describe("working in a changeset", () => {
  const changeset: Json = { id: CS, title: "Spring campaign", description: null, state: "open", kind: "manual", owner: { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" }, createdAt: "2026-11-29T08:00:00Z", updatedAt: "2026-11-29T08:00:00Z", entries: [], changes: 0 };
  // The frame shows where edits go (M16-B): the working-in switch is filled in the changeset colour and names it, and
  // its menu's Shared draft goes back; a changeset that stops taking edits says so under it, with the way back.
  const inChangeset = () => screen.queryByTestId("working-in")?.dataset["changeset"] === CS;
  const backToShared = async () => {
    fireEvent.click(screen.getByTestId("working-in"));
    fireEvent.click(await screen.findByRole("menuitemradio", { name: /^Shared draft/ }));
  };
  it("says other entries have problems and links to the changeset when this entry has none", async () => {
    const other = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e66";
    const h = host(((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/changesets/${CS}`) return { status: 200, body: changeset };
      if (path === `${BASE}/changesets/${CS}/validate`) {
        return {
          status: 200,
          body: {
            valid: false,
            contentHash: "h",
            problem: { type: "about:blank", title: "The entry can't be published", status: 422, code: "validation", reason: "requiredMissing", detail: "Another entry is missing its name.", hint: null, errors: [] },
            problems: [
              {
                entry: other,
                problem: { type: "about:blank", title: "The entry can't be published", status: 422, code: "validation", reason: "requiredMissing", detail: "Another entry is missing its name.", hint: null, errors: [{ pointer: "/fields/name", code: "requiredMissing", message: "'name' is required to publish", entry: other }] },
              },
            ],
            problemCount: 1,
          },
        };
      }
      return undefined;
    }));
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    fireEvent.click(screen.getByRole("button", { name: "More actions" }));
    await act(async () => fireEvent.click(await screen.findByRole("menuitem", { name: "Check for problems" })));
    const panel = await screen.findByTestId("problems-panel");
    expect(await within(panel).findByText("Other entries in this changeset have problems.")).toBeTruthy();
    expect(within(panel).queryByText("No problems found.")).toBeNull();
    expect(within(panel).getByTestId("problems-elsewhere-link").getAttribute("href")).toBe(`/admin/changesets/${CS}`);
  });

  it("names what it refers to that won't be on the site, and doesn't say that nothing was found", async () => {
    const picture = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e67";
    const lost = (entry: string): Json => ({ code: "refNotLive", path: "/fields/summary", message: "It won't be live.", entry, target: picture, locales: ["en"], count: null, entries: null });
    const h = host(((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/changesets/${CS}`) return { status: 200, body: changeset };
      if (path === `${BASE}/changesets/${CS}/validate`) return { status: 200, body: { valid: true, contentHash: "h", problem: null, problems: [], problemCount: 0, warnings: [lost(ID), lost(picture)] } };
      if (path === `${BASE}/entries/${picture}`) return { status: 200, body: { id: picture, type: "image", locale: null, sys: { title: "ridge.jpg" }, fields: {} } };
      return undefined;
    }));
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    fireEvent.click(screen.getByRole("button", { name: "More actions" }));
    await act(async () => fireEvent.click(await screen.findByRole("menuitem", { name: "Check for problems" })));
    const notice = await within(await screen.findByTestId("problems-panel")).findByTestId("not-live");
    await waitFor(() => expect(notice.textContent).toContain("ridge.jpg"));
    expect(notice.querySelectorAll("li")).toHaveLength(1);
    expect(screen.queryByText("No problems found.")).toBeNull();
  });

  it("takes this entry's problems from every problem of the changeset, not only the first one", async () => {
    const other = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e66";
    const h = host(((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/changesets/${CS}`) return { status: 200, body: changeset };
      if (path === `${BASE}/changesets/${CS}/validate`) {
        return {
          status: 200,
          body: {
            valid: false,
            contentHash: "h",
            problem: { type: "about:blank", title: "The entry can't be published", status: 422, code: "validation", reason: "requiredMissing", detail: "Another entry is missing its name.", hint: null, errors: [] },
            problems: [
              {
                entry: other,
                problem: { type: "about:blank", title: "The entry can't be published", status: 422, code: "validation", reason: "requiredMissing", detail: "Another entry is missing its name.", hint: null, errors: [{ pointer: "/fields/name", code: "requiredMissing", message: "'name' is required to publish", entry: other }] },
              },
              {
                entry: ID,
                problem: { type: "about:blank", title: "The entry can't be published", status: 422, code: "validation", reason: "fieldInvalid", detail: "Heading is wrong.", hint: null, errors: [{ pointer: "/fields/heading", code: "fieldInvalid", message: "'heading' is wrong", entry: ID, locale: "en" }] },
              },
            ],
            problemCount: 2,
          },
        };
      }
      return undefined;
    }));
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    fireEvent.click(screen.getByRole("button", { name: "More actions" }));
    await act(async () => fireEvent.click(await screen.findByRole("menuitem", { name: "Check for problems" })));
    const panel = await screen.findByTestId("problems-panel");
    expect(await within(panel).findByText("“Heading” is wrong")).toBeTruthy();
    expect(within(panel).queryByText("Another entry is missing its name.")).toBeNull();
    expect(within(panel).queryByText("No problems found.")).toBeNull();
  });

  it("shows a problem about this entry as a whole with its own reason, not a made-up field error", async () => {
    const other = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e66";
    const h = host(((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/changesets/${CS}`) return { status: 200, body: changeset };
      if (path === `${BASE}/changesets/${CS}/validate`) {
        return {
          status: 200,
          body: {
            valid: false,
            contentHash: "h",
            problem: { type: "about:blank", title: "The entry can't be published", status: 422, code: "validation", reason: "entryDeleted", detail: "This entry is deleted.", hint: "Restore it first.", errors: [] },
            problems: [
              {
                entry: other,
                problem: { type: "about:blank", title: "The entry can't be published", status: 422, code: "validation", reason: "requiredMissing", detail: "Another entry is missing its name.", hint: null, errors: [] },
              },
              {
                entry: ID,
                problem: { type: "about:blank", title: "The entry can't be published", status: 422, code: "validation", reason: "entryDeleted", detail: "This entry is deleted.", hint: "Restore it first.", errors: [] },
              },
            ],
            problemCount: 2,
          },
        };
      }
      return undefined;
    }));
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    fireEvent.click(screen.getByRole("button", { name: "More actions" }));
    await act(async () => fireEvent.click(await screen.findByRole("menuitem", { name: "Check for problems" })));
    const panel = await screen.findByTestId("problems-panel");
    expect(await within(panel).findByText("This entry is deleted.")).toBeTruthy();
    expect(within(panel).getByText("Restore it first.")).toBeTruthy();
    const item = panel.querySelector(".problem-item");
    expect(item?.getAttribute("data-code")).toBe("entryDeleted");
    expect(item?.querySelector(".problem-where")?.textContent).not.toContain("Go to field");
    expect(within(panel).queryByText("Other entries in this changeset have problems.")).toBeNull();
  });

  it("shows a loop this page is in with its pages as links, in the page's words", async () => {
    const other = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e66";
    const loop: Json = {
      title: "The changeset's moves make a loop of pages",
      code: "validation",
      reason: "treeCycle",
      detail: `The changeset puts '${ID}' under '${other}'`,
      hint: "In the changeset, move one of these pages out of the loop.",
      errors: [{ pointer: "/parent", code: "treeCycle", message: "The parent is in the page's subtree", entry: ID }],
      extensions: { pages: [{ entry: ID, type: "article", title: "This page" }, { entry: other, type: "article", title: "The other page" }], acrossLayers: true },
    };
    const h = host(((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/changesets/${CS}`) return { status: 200, body: changeset };
      if (path === `${BASE}/changesets/${CS}/validate`) return { status: 200, body: { valid: false, contentHash: "h", problem: loop, problems: [{ entry: ID, problem: loop }], problemCount: 1 } };
      return undefined;
    }));
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    fireEvent.click(screen.getByRole("button", { name: "More actions" }));
    await act(async () => fireEvent.click(await screen.findByRole("menuitem", { name: "Check for problems" })));
    const panel = await screen.findByTestId("problems-panel");
    expect((await within(panel).findByRole("link", { name: "The other page" })).getAttribute("href")).toBe(`/admin/entries/${other}?changeset=${CS}`);
    expect(within(panel).getByText("Circular page hierarchy")).toBeTruthy();
    expect(panel.querySelector(".problem-item")?.getAttribute("data-code")).toBe("treeCycle");
    expect(panel.textContent).not.toContain("The changeset puts");
  });

  it("creates a changeset from the header, frames the page in it, opens the editor there (?changeset=), and switches back", async () => {
    const h = host(
      ((call) => {
        const path = pathOf(call);
        if (path === `${BASE}/changesets` && call.method === "POST") return { status: 201, body: changeset };
        if (path === `${BASE}/changesets/${CS}`) return { status: 200, body: changeset };
        if (path === `${BASE}/changesets` && call.method === "GET") return { status: 200, body: { items: [changeset], next: null } };
        return undefined;
      }),
    );
    await open(h);
    fireEvent.click(screen.getByTestId("working-in"));
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(await screen.findByRole("menuitem", { name: "New changeset…" }));
    const dialog = await screen.findByTestId("new-changeset");
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Title" }), { target: { value: "Spring campaign" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create and work in it" }));
    await waitFor(() => expect(inChangeset()).toBe(true));
    await waitFor(() => expect(screen.getByTestId("working-in").textContent).toContain("Edits go to Spring campaign"));
    // The banner's words stay for screen readers, as the switch's description.
    const described = document.getElementById(screen.getByTestId("working-in").getAttribute("aria-describedby")!);
    expect(described?.textContent).toContain("Spring campaign");
    expect(calls(h, "POST", `${BASE}/changesets`)[0]!.body).toMatchObject({ title: "Spring campaign" });
    expect(sessionStorage.getItem("aronia:working-in")).toBe(CS);
    // The editor reads the entry in the changeset.
    await waitFor(() => expect(h.fake.calls.some((c) => pathOf(c) === `${BASE}/entries/${ID}` && url(c).searchParams.get("changeset") === CS)).toBe(true));
    await screen.findByRole("textbox", { name: /^Heading/ });
    expect(await axeViolations()).toEqual([]);
    await backToShared();
    await waitFor(() => expect(inChangeset()).toBe(false));
    expect(screen.getByTestId("working-in").dataset["layer"]).toBe("shared");
    expect(sessionStorage.getItem("aronia:working-in")).toBeNull();
  });

  it("asks before switching away from a refused value: keep editing, copy, or discard and switch", async () => {
    let shared = true;
    const h = host(((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/changesets/${CS}`) return { status: 200, body: changeset };
      // Made in the changeset: there is no shared draft for its text to go on in (carry-on.test.tsx has the others).
      if (path === `${BASE}/entries/${ID}` && call.method === "GET" && shared && url(call).searchParams.get("changeset") !== CS) return { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "entry", detail: "There is no such entry." } };
      if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
        return { status: 409, body: { type: "about:blank", title: "Not open", status: 409, code: "conflict", reason: "changesetNotOpen", detail: "The changeset isn't open." } };
      }
      return undefined;
    }));
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    const heading = screen.getByRole("textbox", { name: /^Heading/ });
    fireEvent.change(heading, { target: { value: "Typed in the changeset" } });
    fireEvent.blur(heading);
    await screen.findByTestId("unsaved-changes");
    // The frame says plainly that the changeset no longer takes edits.
    await waitFor(() => expect(screen.getByTestId("working-in").dataset["closed"]).toBe("true"));
    expect(screen.getByTestId("working-closed").textContent).toContain("no longer takes edits");
    // Said as an alert; the frame drops the changeset's indigo for the attention edge.
    expect(screen.getByTestId("working-closed").getAttribute("role")).toBe("alert");
    expect(document.querySelector(".app")?.getAttribute("data-layer")).toBe("closed");
    fireEvent.click(within(screen.getByTestId("working-closed")).getByRole("button", { name: "Back to the shared draft" }));
    const dialog = await screen.findByTestId("leave-dialog");
    expect(dialog.dataset["kind"]).toBe("switch");
    expect(within(dialog).getByTestId("leave-unsaved").textContent).toContain("Heading");
    expect(await axeViolations()).toEqual([]);
    // Copy: to the clipboard, or (without one) shown to copy by hand.
    fireEvent.click(within(dialog).getByRole("button", { name: "Copy what isn't saved" }));
    await waitFor(() => expect(within(dialog).queryByText("Copied what isn't saved.") ?? within(dialog).queryByRole("textbox")).toBeTruthy());
    const manual = within(dialog).queryByRole("textbox");
    if (manual) expect((manual as HTMLTextAreaElement).value).toContain("Heading: Typed in the changeset");
    // Keep editing: still in the changeset, the value still in the form.
    fireEvent.click(within(dialog).getByRole("button", { name: "Keep editing" }));
    await waitFor(() => expect(screen.queryByTestId("leave-dialog")).toBeNull());
    expect(sessionStorage.getItem("aronia:working-in")).toBe(CS);
    expect(screen.getByRole("textbox", { name: /^Heading/ })).toHaveProperty("value", "Typed in the changeset");
    // Discard and switch: the form opens in the shared draft.
    shared = false;
    await backToShared();
    fireEvent.click(within(await screen.findByTestId("leave-dialog")).getByRole("button", { name: "Discard and switch" }));
    await waitFor(() => expect(inChangeset()).toBe(false));
    expect(sessionStorage.getItem("aronia:working-in")).toBeNull();
    expect(await screen.findByRole("textbox", { name: /^Heading/ })).toHaveProperty("value", "Hello");
  });

  it("writes what was typed before switching, and asks when that write meets someone else's change", async () => {
    const h = host(((call, state) => {
      const path = pathOf(call);
      if (path === `${BASE}/changesets/${CS}`) return { status: 200, body: changeset };
      if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
        // Kari saved the heading meanwhile.
        state.fields["en"] = { ...state.fields["en"]!, heading: "Kari's heading" };
        state.revision = 4;
        return { status: 409, body: { type: "about:blank", title: "Conflict", status: 409, code: "conflict", reason: "fieldConflict", detail: "Changed meanwhile.", errors: [{ pointer: "/set/heading", code: "fieldConflict", message: "changed" }] } };
      }
      return undefined;
    }));
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    fireEvent.change(screen.getByRole("textbox", { name: /^Heading/ }), { target: { value: "Mine" } });
    // Switching at once: the write goes first, and its conflict is shown before anything closes.
    await waitFor(() => expect(inChangeset()).toBe(true));
    await backToShared();
    const dialog = await screen.findByTestId("leave-dialog");
    expect(patches(h)).toHaveLength(1);
    expect(within(dialog).getByTestId("leave-unsaved").textContent).toContain("Heading");
    fireEvent.click(within(dialog).getByRole("button", { name: "Keep editing" }));
    await waitFor(() => expect(screen.queryByTestId("leave-dialog")).toBeNull());
    expect(sessionStorage.getItem("aronia:working-in")).toBe(CS);
    expect(screen.getAllByText("Kari's heading").length).toBeGreaterThan(0);
  });

  it("switches without asking when everything is saved", async () => {
    const h = host(((call) => (pathOf(call) === `${BASE}/changesets/${CS}` ? { status: 200, body: changeset } : undefined)));
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    fireEvent.change(screen.getByRole("textbox", { name: /^Heading/ }), { target: { value: "Saved first" } });
    await waitFor(() => expect(inChangeset()).toBe(true));
    await backToShared();
    await waitFor(() => expect(inChangeset()).toBe(false));
    expect(screen.queryByTestId("leave-dialog")).toBeNull();
    expect(patches(h)[0]!.body).toMatchObject({ changeset: CS, set: { heading: "Saved first" } });
  });

  it("opens the changeset's page from the switch's menu", async () => {
    const h = host(((call) => (pathOf(call) === `${BASE}/changesets/${CS}` ? { status: 200, body: changeset } : undefined)));
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    await waitFor(() => expect(screen.getByTestId("working-in").textContent).toContain("Spring campaign"));
    expect(document.querySelector(".app")?.getAttribute("data-layer")).toBe("changeset");
    fireEvent.click(screen.getByTestId("working-in"));
    fireEvent.click(await screen.findByRole("menuitem", { name: "Open Spring campaign" }));
    // The changeset's page: its breadcrumbs lead back to Changesets.
    await waitFor(() => expect(within(screen.getByTestId("breadcrumbs")).getByRole("link", { name: "Changesets" })).toBeTruthy());
  });

  it("shows someone who may only read where the tab is, with only the way back to the shared draft", async () => {
    const readOnly = ["access.mine", "changesets.get", "entries.find", "entries.get", "schema.get", "sites.list"];
    const h = host(((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations: readOnly }) };
      if (path === `${BASE}/changesets/${CS}`) return { status: 200, body: changeset };
      return undefined;
    }));
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    const button = await screen.findByTestId("working-in");
    await waitFor(() => expect(button.textContent).toContain("Edits go to Spring campaign"));
    expect(button.dataset["reduced"]).toBe("true");
    expect(document.getElementById(button.getAttribute("aria-describedby")!)?.textContent).toContain("Spring campaign");
    fireEvent.click(button);
    const menu = await screen.findByRole("menu");
    expect([...menu.querySelectorAll("[role^='menuitem']")].map((m) => m.textContent)).toEqual([expect.stringMatching(/^Shared draft/)]);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(menu).getByRole("menuitemradio", { name: /^Shared draft/ }));
    await waitFor(() => expect(sessionStorage.getItem("aronia:working-in")).toBeNull());
    await waitFor(() => expect(screen.queryByTestId("working-in")).toBeNull());
    expect(h.fake.calls.some((c) => pathOf(c) === `${BASE}/changesets` && c.method === "GET")).toBe(false);
  });

  // A finished changeset (published or abandoned) isn't taken up again when the admin starts or follows an address:
  // the tab goes back to the shared draft and says so once. Any other state stays.
  const finished = (state: string) => ({ ...(changeset as { [key: string]: Json }), state });
  const readsIn = (h: Host, layer: string) => h.fake.calls.some((c) => pathOf(c) === `${BASE}/entries/${ID}` && c.method === "GET" && url(c).searchParams.get("changeset") === layer);

  it("starts in the shared draft when the tab's changeset was published meanwhile, and says so once", async () => {
    sessionStorage.setItem("aronia:working-in", CS);
    // The changeset is never shown as closed on the way: no alert, no closed switch, at any commit.
    let flashed = false;
    const closedShown = () => document.querySelector("[data-testid='working-closed'], [data-closed='true']") !== null;
    const watch = new MutationObserver(() => {
      flashed ||= closedShown();
    });
    watch.observe(document.body, { subtree: true, childList: true, attributes: true });
    const h = host(((call) => (pathOf(call) === `${BASE}/changesets/${CS}` ? { status: 200, body: finished("published") } : undefined)));
    await open(h);
    const notice = await screen.findByTestId("working-left");
    watch.disconnect();
    expect(flashed).toBe(false);
    // One read of the changeset decides.
    expect(h.fake.calls.filter((c) => pathOf(c) === `${BASE}/changesets/${CS}`)).toHaveLength(1);
    // Said in a live region that was there before the notice.
    expect(screen.getByTestId("working-left-region").getAttribute("role")).toBe("status");
    expect(screen.getByTestId("working-left-region").contains(notice)).toBe(true);
    expect(notice.textContent).toContain("Spring campaign has been published.");
    expect(notice.textContent).toContain("What you write next goes to the shared draft.");
    expect(within(notice).getByRole("link", { name: "Spring campaign" }).getAttribute("href")).toBe(`/admin/changesets/${CS}`);
    expect(sessionStorage.getItem("aronia:working-in")).toBeNull();
    expect(inChangeset()).toBe(false);
    expect(screen.queryByTestId("working-closed")).toBeNull();
    // The form is the shared draft's; the finished changeset's was never read.
    expect(readsIn(h, CS)).toBe(false);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(notice).getByRole("button", { name: "Close notice" }));
    await waitFor(() => expect(screen.queryByTestId("working-left")).toBeNull());
    expect(screen.getByTestId("working-left-region")).toBeTruthy();
  });

  // The core takes a changeset id in any form a GUID has and answers it in canonical (lowercase) form.
  const anyCase = (state: string) => (call: Call) => (pathOf(call).toLowerCase() === `${BASE}/changesets/${CS}` ? { status: 200, body: finished(state) } : undefined);

  it("opens an address with the changeset's id in capitals: an open one is worked in", async () => {
    const h = host(anyCase("open"));
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS.toUpperCase()}`);
    await waitFor(() => expect(readsIn(h, CS.toUpperCase())).toBe(true));
    expect(screen.queryByTestId("working-left")).toBeNull();
  });

  it("opens an address with the changeset's id in capitals: a published one is left", async () => {
    const h = host(anyCase("published"));
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS.toUpperCase()}`);
    expect((await screen.findByTestId("working-left")).textContent).toContain("has been published.");
    expect(sessionStorage.getItem("aronia:working-in")).toBeNull();
    expect(readsIn(h, CS.toUpperCase())).toBe(false);
  });

  it("opens an address into an abandoned changeset in the shared draft, saying what happened to it", async () => {
    const h = host(((call) => (pathOf(call) === `${BASE}/changesets/${CS}` ? { status: 200, body: finished("abandoned") } : undefined)));
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    expect((await screen.findByTestId("working-left")).textContent).toContain("Spring campaign has been abandoned.");
    expect(sessionStorage.getItem("aronia:working-in")).toBeNull();
    expect(readsIn(h, CS)).toBe(false);
    expect(await screen.findByRole("textbox", { name: /^Heading/ })).toHaveProperty("value", "Hello");
  });

  it("leaves a restored changeset it can't read for the shared draft, without a notice naming it", async () => {
    sessionStorage.setItem("aronia:working-in", CS);
    const h = host((call) => (pathOf(call) === `${BASE}/changesets/${CS}` ? { status: 404, body: { type: "urn:aronia:problem:not_found", title: "Not found", status: 404, code: "not_found", reason: "changeset", detail: "There is no changeset.", hint: null, fix: null, errors: [] } } : undefined));
    await open(h);
    await waitFor(() => expect(sessionStorage.getItem("aronia:working-in")).toBeNull());
    expect(inChangeset()).toBe(false);
    expect(screen.queryByTestId("working-left")).toBeNull();
    expect(screen.queryByTestId("working-closed")).toBeNull();
  });

  it("keeps a restored changeset that is in review or scheduled for an entry in it: the frame says it takes no edits, nothing switches", async () => {
    sessionStorage.setItem("aronia:working-in", CS);
    const h = host(((call) => (pathOf(call) === `${BASE}/changesets/${CS}` ? { status: 200, body: { ...finished("scheduled"), entries: [{ id: ID, type: "article", title: "Hello", created: false, parts: [], changes: [] }] } } : undefined)));
    await open(h);
    await waitFor(() => expect(screen.getByTestId("working-in").dataset["closed"]).toBe("true"));
    expect(inChangeset()).toBe(true);
    expect(screen.getByTestId("working-closed").textContent).toContain("is scheduled");
    expect(screen.queryByTestId("working-left")).toBeNull();
    expect(sessionStorage.getItem("aronia:working-in")).toBe(CS);
    await waitFor(() => expect(readsIn(h, CS)).toBe(true));
  });

  it("follows a link into a changeset: the tab works in it", async () => {
    const h = host(((call) => (pathOf(call) === `${BASE}/changesets/${CS}` ? { status: 200, body: changeset } : undefined)));
    await open(h, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    await waitFor(() => expect(inChangeset()).toBe(true));
    expect(sessionStorage.getItem("aronia:working-in")).toBe(CS);
  });
});

describe("who has the entry open", () => {
  it("shows people working through the admin as themselves, and only other apps as through an agent", async () => {
    const lease = (id: string, name: string, client: string | null): Json => ({ locale: "en", layer: null, actor: { kind: "user", id, client }, name, since: "2026-11-29T09:00:00Z", expiresAt: "2026-11-29T09:02:00Z" });
    const h = host(undefined, (state) => {
      state.client = "aronia-admin";
      state.sys = { leases: [lease("ola@example.com", "Ola Nordmann", "aronia-admin"), lease("kari@example.com", "Kari Nordmann", "aronia-admin"), lease("per@example.com", "Per Hansen", "Claude")] };
    });
    await open(h);
    const others = await screen.findByTestId("editor-others");
    expect(others.textContent).toContain("Kari Nordmann");
    expect(others.textContent).not.toContain("Kari Nordmann (through");
    expect(others.textContent).toMatch(/Per Hansen \(through an agent\)|Per Hansen, through/);
    expect(others.textContent).not.toContain("Ola Nordmann");
  });
});
