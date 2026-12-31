// A writer's and an editor's first week: where they are led next. Each case is a wrong turn someone took.
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { changesetHost, changesetView, changesets, compareHost, editorHost, ids, libraryHost, manifest, people } from "../testing/fixtures.js";
import { returnedOf } from "../src/model/review.js";
import { siteAddress } from "../src/model/site.js";
import { ownTextFor } from "../src/editor/PictureText.js";
import { readForm } from "../src/model/form.js";
import { accessOf, axeViolations, fakeHost, problem, renderAt, sizeWindow, type Call, type Handler, type Json } from "./harness.js";

beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
});

const BASE = "/api/authoring/v1";
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;
type Obj = { [key: string]: Json };
const bodyOf = (handler: Handler, path: string) => (handler({ method: "GET", path } as Call) as unknown as { body: Obj }).body;

describe("New under the page a collection is listed at", () => {
  const mounted: Json = {
    ...(manifest as Obj),
    types: ((manifest as Obj)["types"] as Obj[]).map((t) =>
      t["key"] === "article"
        ? { ...t, route: { pattern: "{mount:siteSettings:journal}/{slug}", tree: false, tokens: ["mount:siteSettings:journal", "slug"] } }
        : t["key"] === "siteSettings"
          ? { ...t, fields: [...(t["fields"] as Json[]), { key: "journal", kind: "ref", targets: ["landingPage"], label: "Journal" }] }
          : t,
    ),
  };
  const library = libraryHost();
  const handler: Handler = (call) => {
    const path = pathOf(call);
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: mounted } };
    if (path === `${BASE}/access`) {
      const access = bodyOf(library, call.path);
      return { status: 200, body: { ...access, operations: [...(access["operations"] as string[]), "entries.singleton"] } };
    }
    if (path.includes("/singletons/siteSettings") || path.includes("/singleton")) {
      return { status: 200, body: { id: ids.staffRoom, type: "siteSettings", locale: null, sys: { site: "main", version: 1, revision: 1, status: "published", title: "Site settings", url: null, locales: [], leases: [] }, fields: { journal: { id: ids.hours, type: "landingPage" } } } };
    }
    return library(call);
  };
  const row = (name: string) => screen.findByRole("row", { name: new RegExp(`^${name}`) });
  const offered = (dialog: HTMLElement) => within(dialog).getAllByRole("radio").map((r) => r.closest("label")?.textContent ?? r.getAttribute("aria-label") ?? "");

  it("offers its types first with +, and the page types after", async () => {
    renderAt("/admin/content", fakeHost(handler));
    const hours = await row("Opening hours");
    await act(() => new Promise((r) => setTimeout(r, 50)));
    fireEvent.click(within(hours).getByRole("button", { name: /^New under/ }));
    const dialog = await screen.findByTestId("new-entry-dialog");
    await within(dialog).findAllByRole("radio");
    expect(offered(dialog)[0]).toContain("Article");
    expect(offered(dialog).some((o) => o.includes("Landing page"))).toBe(true);
  });

  it("offers every type the person may make with New, articles with the pages", async () => {
    renderAt("/admin/content", fakeHost(handler));
    await row("Opening hours");
    fireEvent.click(await screen.findByTestId("new-page"));
    const dialog = await screen.findByTestId("new-entry-dialog");
    await within(dialog).findAllByRole("radio");
    for (const label of ["Article", "Landing page", "Event", "Author", "Tag"]) expect(offered(dialog).some((o) => o.includes(label)), label).toBe(true);
    expect(offered(dialog).some((o) => o.includes("Site settings") || o.includes("Image"))).toBe(false);
  });
});

describe("after scheduling", () => {
  it("goes back to the shared draft, says so in a line, and links to the scheduled changeset", async () => {
    sessionStorage.setItem("aronia:working-in", changesets.newsletter);
    const base = changesetHost(changesets.newsletter, { state: "approved", approved: true });
    let scheduled = false;
    const fake = fakeHost((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/changesets/${changesets.newsletter}/schedule` && !call.path.includes("dryRun=true")) {
        scheduled = true;
        return { status: 200, body: { changeset: { ...changesetView(changesets.newsletter, { state: "scheduled" }), publishAt: "2030-12-02T08:00:00Z" }, warnings: [] } };
      }
      if (path === `${BASE}/changesets/${changesets.newsletter}` && scheduled) return { status: 200, body: { ...changesetView(changesets.newsletter, { state: "scheduled" }), publishAt: "2030-12-02T08:00:00Z" } };
      return base(call);
    });
    renderAt(`/admin/changesets/${changesets.newsletter}`, fake);
    fireEvent.click(await screen.findByTestId("manage-schedule"));
    const dialog = await screen.findByTestId("schedule-dialog");
    fireEvent.change(within(dialog).getByTestId("schedule-date"), { target: { value: "2030-12-02" } });
    await waitFor(() => expect((within(dialog).getByTestId("schedule-confirm") as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(within(dialog).getByTestId("schedule-confirm"));
    const note = await screen.findByTestId("working-left");
    expect(note.dataset["state"]).toBe("scheduled");
    expect(note.textContent).toContain("What you write next goes to the draft.");
    expect(within(note).getByRole("link").getAttribute("href")).toContain(changesets.newsletter);
    expect(sessionStorage.getItem("aronia:working-in")).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });
});

describe("work that was sent back", () => {
  const back = { by: people.nora, at: "2026-12-02T09:00:00Z", contentHash: "h", comment: "Shorter." };
  const asked = (at: string) => ({ by: people.ola, at, contentHash: "h", comment: null });

  it("is so until it is asked about again", () => {
    expect(returnedOf({ state: "open", review: { requested: asked("2026-12-01T09:00:00Z"), rejected: back } })?.comment).toBe("Shorter.");
    expect(returnedOf({ state: "open", review: { requested: asked("2026-12-03T09:00:00Z"), rejected: back } })).toBeNull();
    expect(returnedOf({ state: "in_review", review: { requested: asked("2026-12-01T09:00:00Z"), rejected: back } })).toBeNull();
    expect(returnedOf({ state: "open", review: { requested: null, rejected: null } })).toBeNull();
  });

  it("stands first in Today, with the comment, and opens where it is written", async () => {
    renderAt("/admin/changesets", fakeHost(libraryHost({ withEditor: true })));
    fireEvent.click(await screen.findByRole("tab", { name: /^Today/ }));
    const row = await screen.findByTestId("today-returned");
    expect(row.textContent).toContain("Say which days the corner is staffed, then it is ready.");
    const regions = screen.getAllByRole("region").map((r) => r.textContent ?? "").filter((t) => /^(Sent back|Waiting for you|With an editor)/.test(t));
    expect(regions[0]).toMatch(/^Sent back to you/);
    const href = new URL(row.getAttribute("href")!, "https://cms.example.com");
    expect(href.pathname).toBe(`/admin/entries/${ids.hours}`);
    expect(href.searchParams.get("changeset")).toBe(changesets.children);
    expect(href.searchParams.get("mode")).toBe("edit");
  });

  it("opens its review where all it does is delete", async () => {
    const base = libraryHost({ withEditor: true });
    const fake = fakeHost((call) => {
      if (pathOf(call) !== `${BASE}/changesets/${changesets.children}`) return base(call);
      const view = bodyOf(base, call.path);
      return { status: 200, body: { ...view, entries: (view["entries"] as Obj[]).map((e) => ({ ...e, changes: [{ kind: "delete" }] })) } };
    });
    renderAt("/admin/changesets", fake);
    fireEvent.click(await screen.findByRole("tab", { name: /^Today/ }));
    const row = (await screen.findByText(/Say which days the corner is staffed/)).closest("a")!;
    expect(new URL(row.href, "https://cms.example.com").pathname).toBe(`/admin/changesets/${changesets.children}`);
  });

  it("keeps the comment in sight in the editor, whose main action asks again", async () => {
    sessionStorage.setItem("aronia:working-in", changesets.april);
    const view = changesetView(changesets.april, { rejected: true });
    const base = editorHost({ changeset: changesets.april });
    let sent: Json = null;
    const fake = fakeHost((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/access`) {
        const access = bodyOf(base, call.path);
        return { status: 200, body: accessOf({ operations: [...(access["operations"] as string[]).filter((o) => !/publish|approve/.test(o)), "changesets.get", "changesets.requestReview"], approve: false }) };
      }
      if (path === `${BASE}/changesets/${changesets.april}` && call.method === "GET") return { status: 200, body: view };
      if (path === `${BASE}/changesets/${changesets.april}/request-review`) {
        sent = call.body as Json;
        return { status: 200, body: { ...view, state: "in_review" } };
      }
      return base(call);
    });
    renderAt(`/admin/entries/${ids.gardenTalk}?locale=en&changeset=${changesets.april}&mode=edit`, fake);
    const note = await screen.findByTestId("approval-note");
    expect(note.dataset["state"]).toBe("returned");
    expect(within(note).getByTestId("approval-comment").textContent).toBe("The opening hours for Easter are missing.");
    const main = await screen.findByRole("button", { name: /^Ask for approval again/ });
    await act(async () => fireEvent.click(main));
    const dialog = await screen.findByRole("dialog");
    await waitFor(() => expect(document.activeElement?.tagName).toBe("TEXTAREA"));
    fireEvent.change(document.activeElement!, { target: { value: "Easter is in." } });
    expect(await axeViolations()).toEqual([]);
    await act(async () => fireEvent.click(within(dialog).getAllByRole("button", { name: /Ask|Request/ }).at(-1)!));
    await waitFor(() => expect(sent).toMatchObject({ comment: "Easter is in." }));
  });
});

describe("published work", () => {
  it("has its address on the site, and none where the environment names no site", () => {
    const sites = [{ id: "main", origin: "https://library.example.com" }, { id: "events", origin: null }];
    expect(siteAddress(sites, { site: "main", locale: "en", path: "/garden-talk" })).toBe("https://library.example.com/garden-talk");
    expect(siteAddress(sites, { site: "events", locale: "en", path: "/" })).toBeNull();
    expect(siteAddress(sites, { site: "main", locale: "en", path: null })).toBeNull();
  });

  it("is a press away in the entry's menu while it is live, in a tab of its own", async () => {
    renderAt(`/admin/entries/${ids.gardenTalk}?locale=en&mode=edit`, fakeHost(editorHost()));
    fireEvent.click(await screen.findByTestId("editor-more"));
    const item = await screen.findByRole("menuitem", { name: "See it on the site" });
    expect(item.getAttribute("href")).toMatch(/^https:\/\/library\.example\.com\//);
    expect(item.getAttribute("target")).toBe("_blank");
  });
});

describe("a picture's description", () => {
  const model = readForm({
    types: [
      { key: "scene", kind: "page", name: "Scene", fields: [{ key: "hero", kind: "asset", targets: ["image"] }, { key: "heroAlt", kind: "text" }, { key: "map", kind: "asset", targets: ["image"] }] },
    ],
    objects: [],
    enums: [],
  } as Json, "en");

  it("knows the field that is this use's own text", () => {
    const [hero, , map] = model.types.get("scene")!.fields;
    expect(ownTextFor(model, { type: "scene" }, hero!)?.key).toBe("heroAlt");
    expect(ownTextFor(model, { type: "scene" }, map!)).toBeNull();
  });

  it("is written beside the picture, to the picture, and says it goes everywhere the picture is used", async () => {
    const image = "0195f3b0-0000-7000-8000-0000000003a1";
    const base = editorHost();
    const writes: Call[] = [];
    let alt = "Apple trees";
    const picture = (): Json => ({ id: image, type: "image", locale: null, sys: { site: null, version: null, revision: 2, status: "published", title: alt, url: null, locales: [], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-02T08:00:00Z", publishedAt: "2026-11-02T08:00:00Z", firstPublishedAt: null, parent: null, leases: [] }, fields: { alt } });
    const fake = fakeHost((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/access`) {
        const access = bodyOf(base, call.path);
        return { status: 200, body: { ...access, operations: [...(access["operations"] as string[]), "entries.whereUsed"] } };
      }
      if (path === `${BASE}/entries/${image}/references`) return { status: 200, body: { items: [ids.home, ids.about, ids.home].map((id) => ({ from: { id, type: "landingPage", title: "Home", locale: "en" }, path: "image" })), next: null } };
      if (path === `${BASE}/entries/${image}` && call.method === "PATCH") {
        writes.push(call);
        alt = ((call.body as Obj)["set"] as Obj)["alt"] as string;
        return { status: 200, body: { entry: picture(), warnings: [] } };
      }
      if (path === `${BASE}/entries/${image}`) return { status: 200, body: picture() };
      if (path === `${BASE}/entries/${ids.gardenTalk}` && call.method === "GET") {
        const body = bodyOf(base, call.path);
        return { status: 200, body: { ...body, fields: { ...(body["fields"] as Obj), image: { id: image, type: "image", sys: { title: alt } } } } };
      }
      return base(call);
    });
    renderAt(`/admin/entries/${ids.gardenTalk}?locale=en&mode=edit`, fake);
    const box = await screen.findByTestId("picture-text");
    const text = within(box).getByRole("textbox", { name: "Describe the picture for people who can't see it" }) as HTMLTextAreaElement;
    expect(text.value).toBe("Apple trees");
    await waitFor(() => expect(box.textContent).toContain("used in 2 places"));
    fireEvent.change(text, { target: { value: "Apple trees in bloom" } });
    fireEvent.blur(text);
    await waitFor(() => expect(writes.map((w) => w.body)).toEqual([{ locale: null, set: { alt: "Apple trees in bloom" }, target: "shared", baseRevision: 2 }]));
    expect(await axeViolations()).toEqual([]);
  });

  it("can be marked decorative beside its description, writing to the picture", async () => {
    const image = "0195f3b0-0000-7000-8000-0000000003a1";
    const base = editorHost();
    const writes: Call[] = [];
    let fields: Obj = { alt: "Apple trees", decorative: false };
    const picture = (): Json => ({ id: image, type: "image", locale: null, sys: { site: null, version: null, revision: 2, status: "published", title: "Apple trees", url: null, locales: [], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-02T08:00:00Z", publishedAt: "2026-11-02T08:00:00Z", firstPublishedAt: null, parent: null, leases: [] }, fields });
    const fake = fakeHost((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/entries/${image}` && call.method === "PATCH") {
        writes.push(call);
        fields = { ...fields, ...((call.body as Obj)["set"] as Obj) };
        return { status: 200, body: { entry: picture(), warnings: [] } };
      }
      if (path === `${BASE}/entries/${image}`) return { status: 200, body: picture() };
      if (path === `${BASE}/entries/${ids.gardenTalk}` && call.method === "GET") {
        const body = bodyOf(base, call.path);
        return { status: 200, body: { ...body, fields: { ...(body["fields"] as Obj), image: { id: image, type: "image", sys: { title: "Apple trees" } } } } };
      }
      return base(call);
    });
    renderAt(`/admin/entries/${ids.gardenTalk}?locale=en&mode=edit`, fake);
    const box = await screen.findByTestId("picture-text");
    const decorative = within(box).getByRole("checkbox", { name: "Decorative picture" }) as HTMLInputElement;
    expect(decorative.checked).toBe(false);
    fireEvent.click(decorative);
    await waitFor(() => expect(writes.map((w) => w.body)).toEqual([{ locale: null, set: { decorative: true }, target: "shared", baseRevision: 2 }]));
    expect(within(box).getByRole("textbox", { name: "Describe the picture for people who can't see it" })).toBeTruthy();
    expect(decorative.checked).toBe(true);
    expect(await axeViolations()).toEqual([]);
  });
});

describe("a picture's description is saved as the form's own text is", () => {
  const image = "0195f3b0-0000-7000-8000-0000000003a1";

  /** The editor of a page with a picture whose `alt` is a text of its own in each language. */
  function host(texts: { [locale: string]: string } = { en: "Apple trees" }, more?: (call: Call, state: { writes: readonly Call[]; revision: number }) => ReturnType<Handler> | undefined) {
    const base = editorHost();
    const localized: Json = {
      ...(manifest as Obj),
      types: ((manifest as Obj)["types"] as Obj[]).map((t) => (t["key"] === "image" ? { ...t, localized: true, fields: (t["fields"] as Obj[]).map((f) => (f["key"] === "alt" ? { ...f, localized: true } : f)) } : t)),
    };
    const state = { texts: { ...texts }, revision: 2, down: false, writes: [] as Call[], leases: 0 };
    const picture = (locale: string): Json => ({
      id: image, type: "image", locale,
      sys: { site: null, version: null, revision: state.revision, status: state.writes.length > 0 ? "changed" : "published", title: "Apple trees", url: null, locales: Object.keys(state.texts), createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-02T08:00:00Z", publishedAt: "2026-11-02T08:00:00Z", firstPublishedAt: null, parent: null, leases: [] },
      fields: { alt: state.texts[locale] ?? null },
    });
    const wrote = (locale: string, call: Call): Json => {
      state.revision++;
      state.writes.push(call);
      return { entry: picture(locale), draft: null, warnings: [] };
    };
    const fake = fakeHost((call) => {
      const own = more?.(call, state);
      if (own) return own;
      const path = pathOf(call);
      const locale = new URL(call.path, "https://cms.example.com").searchParams.get("locale") ?? "en";
      if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: localized } };
      if (path.startsWith(`${BASE}/entries/${image}`) && call.method !== "GET" && state.down) throw new TypeError("Failed to fetch");
      if (path === `${BASE}/entries/${image}/leases`) {
        state.leases++;
        return { status: 200, body: { entry: image, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
      }
      if (path === `${BASE}/entries/${image}/events`) return { status: 200, body: { items: [], next: null } };
      if (path === `${BASE}/entries/${image}/locales`) {
        const { locale: added, fields } = call.body as { locale: string; fields: { alt: string } };
        if (state.texts[added] !== undefined) return problem(409, "conflict", "variantExists", `The entry already has a '${added}' variant.`, "Write to it with entries.update.");
        state.texts[added] = fields.alt;
        return { status: 201, body: wrote(added, call) };
      }
      if (path === `${BASE}/entries/${image}` && call.method === "PATCH") {
        const { locale: to, set, baseRevision } = call.body as { locale: string; set: { alt: string }; baseRevision: number };
        if (baseRevision !== state.revision) return problem(409, "conflict", "fieldConflict", "The field changed since.", "Read it again.");
        state.texts[to] = set.alt;
        return { status: 200, body: wrote(to, call) };
      }
      if (path === `${BASE}/entries/${image}`) return { status: 200, body: picture(locale) };
      if (path === `${BASE}/entries/${ids.gardenTalk}` && call.method === "GET") {
        const body = bodyOf(base, call.path);
        return { status: 200, body: { ...body, fields: { ...(body["fields"] as Obj), image: { id: image, type: "image", sys: { title: "Apple trees" } } } } };
      }
      return base(call);
    });
    return { fake, state };
  }
  const box = async () => within(await screen.findByTestId("picture-text")).getByRole("textbox") as HTMLTextAreaElement;
  const write = async (text: string) => {
    const at = await box();
    fireEvent.focus(at);
    fireEvent.change(at, { target: { value: text } });
    fireEvent.blur(at);
  };
  const bar = () => screen.getByTestId("save-state").dataset["state"];

  it("makes the language it lacks once, and writes to it after that", async () => {
    const { fake, state } = host();
    renderAt(`/admin/entries/${ids.gardenTalk}?locale=nb&mode=edit`, fake);
    await write("Epletrær");
    await waitFor(() => expect(state.texts["nb"]).toBe("Epletrær"));
    await waitFor(() => expect(bar()).toBe("saved"));
    await write("Epletrær i blomst");
    await waitFor(() => expect(state.texts["nb"]).toBe("Epletrær i blomst"));
    expect(state.writes.map((w) => `${w.method} ${pathOf(w).slice(BASE.length)}`)).toEqual([`POST /entries/${image}/locales`, `PATCH /entries/${image}`]);
    expect(state.texts["en"]).toBe("Apple trees");
    expect(state.leases).toBeGreaterThan(0);
    await waitFor(() => expect(bar()).toBe("saved"));
  });

  describe("in a language it has no description in", () => {
    /** The page and its picture are live, but for the picture's shared drafts. */
    const live = (locale: string, texts: { [locale: string]: string }, drafts: Json[] = []) => {
      const { fake } = host(texts, (call, state) => {
        const path = pathOf(call);
        const at = new URL(call.path, "https://cms.example.com").searchParams.get("locale") ?? "en";
        if (path === `${BASE}/access`) {
          const mine = bodyOf(editorHost(), call.path);
          return { status: 200, body: { ...mine, operations: [...(mine["operations"] as string[]), "drafts.list"] } };
        }
        if (path === `${BASE}/entries/${image}/drafts`) return { status: 200, body: { entry: image, items: drafts, changes: [] } };
        if (call.method !== "GET" || (path !== `${BASE}/entries/${image}` && path !== `${BASE}/entries/${ids.gardenTalk}`)) return undefined;
        if (path === `${BASE}/entries/${image}`) return { status: 200, body: { id: image, type: "image", locale: at, sys: { site: null, version: null, revision: state.revision, status: texts[at] === undefined ? "unpublished" : "published", title: "Apple trees", url: null, locales: Object.keys(texts), createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-02T08:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] }, fields: { alt: texts[at] ?? null } } };
        const body = bodyOf(editorHost(), call.path);
        return { status: 200, body: { ...body, sys: { ...(body["sys"] as Obj), status: "published", hasDraftChanges: false }, fields: { ...(body["fields"] as Obj), image: { id: image, type: "image", sys: { title: "Apple trees" } } } } };
      });
      renderAt(`/admin/entries/${ids.gardenTalk}?locale=${locale}&mode=edit`, fake);
    };
    const draft = (over: Obj): Json => ({ changeset: null, locale: null, revision: 2, changedFields: ["blob"], conflicts: 0, updatedBy: people.ola, updatedAt: "2026-11-02T08:00:00Z", ...over });

    it("isn't an edit when all of it is on the site", async () => {
      live("nb", { en: "Apple trees" }, [draft({ changedFields: [] }), draft({ changeset: { id: "c", title: "Spring", kind: "named", state: "open", owner: people.ola } })]);
      const text = await box();
      await screen.findByTestId("editor-nothing");
      await new Promise((r) => setTimeout(r, 100));
      expect(screen.queryByTestId("editor-publish")).toBeNull();
      fireEvent.change(text, { target: { value: "Epletrær" } });
      expect(await screen.findByTestId("editor-publish")).toBeTruthy();
    });

    it.each([
      ["was never published", [draft({}), draft({ locale: "en", changedFields: ["alt"] })]],
      ["has another focal point since", [draft({ changedFields: ["focalPoint"] })]],
    ])("is an edit when it %s", async (_, drafts) => {
      live("nb", { en: "Apple trees" }, drafts);
      await box();
      expect(await screen.findByTestId("editor-publish")).toBeTruthy();
    });
  });

  it.each([true, false])("goes out with the page that uses the picture, unless the edit is someone else's (own: %s)", async (own) => {
    const { fake, state } = host(undefined, (call, state) => {
      const path = pathOf(call);
      if (path === `${BASE}/access`) {
        const mine = bodyOf(editorHost(), call.path);
        return { status: 200, body: { ...mine, operations: [...(mine["operations"] as string[]), "drafts.list"] } };
      }
      if (path === `${BASE}/entries/${image}/drafts`) {
        const by = own ? people.ola : people.nora;
        return { status: 200, body: { entry: image, items: state.writes.length > 0 ? [{ changeset: null, locale: "en", revision: state.revision, changedFields: ["alt"], conflicts: 0, updatedBy: by, updatedAt: "2026-11-02T08:00:00Z" }] : [], changes: [] } };
      }
      // Asked of each entry on its own: the fake host puts the answers together (publishTogether).
      const [, published] = /\/entries\/([^/]+)\/publish$/.exec(path) ?? [];
      if (published === ids.gardenTalk || published === image) {
        const changes = [{ path: published === image ? "alt" : "title", before: null, after: "New" }];
        return { status: 200, headers: { "aronia-confirm-token": "ct" }, body: { entry: null, changes, warnings: [], published: { version: "v2", number: 2, locales: ["en"], parts: [], routes: [] } } };
      }
      return undefined;
    });
    renderAt(`/admin/entries/${ids.gardenTalk}?locale=en&mode=edit`, fake);
    await write("Apple trees in bloom");
    await waitFor(() => expect(state.texts["en"]).toBe("Apple trees in bloom"));
    await waitFor(() => expect(bar()).toBe("saved"));
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    const row = () => within(dialog).queryAllByTestId("publish-row").find((r) => r.dataset["entry"] === image);
    const confirm = () => within(dialog).getByTestId("publish-confirm") as HTMLButtonElement;
    const published = () => fake.calls.filter((c) => c.path === `${BASE}/entries/${ids.gardenTalk}/publish`).map((c) => (c.body as { with: string[] }).with);
    if (own) {
      await waitFor(() => expect(row()?.querySelector("input")?.checked).toBe(true));
      expect(row()!.textContent).toContain("Picture in");
    }
    await waitFor(() => expect(confirm().disabled).toBe(false));
    if (!own) expect(row()).toBeUndefined();
    // Its page works with the description it has on the site, so nothing is missing.
    expect(within(dialog).queryByTestId("not-live")).toBeNull();
    fireEvent.click(confirm());
    await waitFor(() => expect(published()).toEqual([own ? [image] : []]));
  });

  it("can be published from a page with no edits of its own", async () => {
    const { fake, state } = host(undefined, (call) => {
      if (pathOf(call) !== `${BASE}/entries/${ids.gardenTalk}` || call.method !== "GET") return undefined;
      const body = bodyOf(editorHost(), call.path);
      return { status: 200, body: { ...body, sys: { ...(body["sys"] as Obj), status: "published" }, fields: { ...(body["fields"] as Obj), image: { id: image, type: "image", sys: { title: "Apple trees" } } } } };
    });
    renderAt(`/admin/entries/${ids.gardenTalk}?locale=en&mode=edit`, fake);
    await box();
    expect(screen.queryByTestId("editor-publish")).toBeNull();
    await write("Apple trees in bloom");
    await waitFor(() => expect(state.texts["en"]).toBe("Apple trees in bloom"));
    await waitFor(() => expect((screen.getByTestId("editor-publish") as HTMLButtonElement).disabled).toBe(false));
  });

  it("goes on in a language someone else made first, showing both texts", async () => {
    const { fake, state } = host();
    renderAt(`/admin/entries/${ids.gardenTalk}?locale=nb&mode=edit`, fake);
    const at = await box();
    fireEvent.focus(at);
    await act(() => new Promise((r) => setTimeout(r, 30)));
    state.texts["nb"] = "Trær";
    state.revision++;
    await write("Epletrær");
    const conflict = await within(await screen.findByTestId("picture-text")).findByTestId("field-conflict");
    expect(conflict.textContent).toContain("Trær");
    expect(state.texts["nb"]).toBe("Trær");
  });

  it("isn't saved without a connection: the bar says so, leaving asks, and it is sent when the connection is back", async () => {
    const { fake, state } = host();
    renderAt(`/admin/entries/${ids.gardenTalk}?locale=en&mode=edit`, fake);
    await box();
    state.down = true;
    await write("Apple trees in bloom");
    await waitFor(() => expect(bar()).toBe("unsaved"));
    expect((await screen.findByTestId("editor-offline")).textContent).toContain("sent again by itself");
    fireEvent.click(screen.getAllByRole("link").find((l) => l.getAttribute("href")?.endsWith("/admin/content"))!);
    const leave = await screen.findByTestId("leave-dialog");
    expect(within(leave).getByTestId("leave-unsaved").textContent).toContain("Not saved");
    fireEvent.click(within(leave).getByRole("button", { name: "Keep editing" }));
    await waitFor(() => expect(screen.queryByTestId("leave-dialog")).toBeNull());
    state.down = false;
    window.dispatchEvent(new Event("online"));
    await waitFor(() => expect(state.texts["en"]).toBe("Apple trees in bloom"));
    await waitFor(() => expect(bar()).toBe("saved"));
    expect(screen.queryByTestId("editor-offline")).toBeNull();
  });

  it("shows someone else's text beside one's own, and writes over neither before a choice", async () => {
    const { fake, state } = host();
    renderAt(`/admin/entries/${ids.gardenTalk}?locale=en&mode=edit`, fake);
    fireEvent.focus(await box());
    await act(() => new Promise((r) => setTimeout(r, 30)));
    state.texts["en"] = "Pear trees";
    state.revision++;
    await write("Apple trees in bloom");
    const conflict = await within(await screen.findByTestId("picture-text")).findByTestId("field-conflict");
    expect(conflict.textContent).toContain("Pear trees");
    expect(state.texts["en"]).toBe("Pear trees");
    await waitFor(() => expect(bar()).toBe("attention"));
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(conflict).getByRole("button", { name: /^Keep (yours|mine)/i }));
    await waitFor(() => expect(state.texts["en"]).toBe("Apple trees in bloom"), { timeout: 3000 });
    await waitFor(() => expect(bar()).toBe("saved"));
  });
});

describe("a request published from the editor", () => {
  it("says where the page is on the site", async () => {
    sessionStorage.setItem("aronia:working-in", changesets.april);
    const inside = editorHost({ changeset: changesets.april });
    const outside = editorHost();
    const view = changesetView(changesets.april, { approved: true });
    let done = false;
    const fake = fakeHost(async (call) => {
      const path = pathOf(call);
      const { searchParams } = new URL(call.path, "https://cms.example.com");
      if (path === `${BASE}/access`) {
        const access = bodyOf(inside, call.path);
        return { status: 200, body: { ...access, operations: [...(access["operations"] as string[]), "changesets.get", "changesets.publish"] } };
      }
      if (path === `${BASE}/changesets/${changesets.april}/publish`) {
        const dry = searchParams.get("dryRun") === "true";
        done ||= !dry;
        const entry: Json = { entry: ids.gardenTalk, type: "eventPage", published: [{ locale: "en", version: "v2", number: 2 }], unpublished: [], lifecycle: "active", routes: [{ site: "main", locale: "en", path: "/garden-talk" }] };
        return { status: 200, headers: { "aronia-confirm-token": "ct" }, body: { changeset: { ...view, state: done ? "published" : view["state"]! }, entries: [entry], dryRun: dry, warnings: [] } };
      }
      if (path === `${BASE}/changesets/${changesets.april}`) return { status: 200, body: { ...view, state: done ? "published" : view["state"]! } };
      // The shared draft takes a while to read.
      if (done && path === `${BASE}/entries/${ids.gardenTalk}`) await new Promise((r) => setTimeout(r, 200));
      return (searchParams.has("changeset") ? inside : outside)(call);
    });
    renderAt(`/admin/entries/${ids.gardenTalk}?locale=en&changeset=${changesets.april}&mode=edit`, fake);
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-changeset");
    fireEvent.click(await within(dialog).findByTestId("publish-confirm"));
    const toast = await screen.findByTestId("toast");
    expect(within(toast).getByRole("link", { name: "See it on the site" }).getAttribute("href")).toBe("https://library.example.com/garden-talk");
  });
});

describe("a changed file in a review", () => {
  it("has its facts beside the picture", () => {
    const style = document.createElement("style");
    style.textContent = readFileSync(join(import.meta.dirname, "../src/styles.css"), "utf8");
    document.head.append(style);
    const made = ["diff-file", "diff-asset"].map((name) => {
      const el = document.createElement("div");
      el.className = name;
      document.body.append(el);
      return el;
    });
    for (const el of made) {
      expect(getComputedStyle(el).display, el.className).toBe("flex");
      expect(getComputedStyle(el).flexWrap, el.className).toBe("wrap");
      el.remove();
    }
    style.remove();
  });
});

describe("a review on a phone", () => {
  it("shows the writer's message and Send back over the page", async () => {
    sizeWindow(390, 844);
    renderAt(`/admin/changesets/${changesets.newsletter}`, fakeHost(compareHost(changesets.newsletter)));
    const send = await screen.findByTestId("review-send-back");
    expect(send.closest('[data-testid="review-message"]')!.textContent).toMatch(/asked for approval/);
    fireEvent.click(send);
    await screen.findByRole("dialog");
    await waitFor(() => expect(document.activeElement?.tagName).toBe("TEXTAREA"));
  });
});

describe("no connection", () => {
  it("says why what is typed isn't saved, and that it is tried again; a host that answers with an error doesn't", async () => {
    const base = editorHost();
    let down: "network" | "host" = "network";
    const fake = fakeHost((call) => {
      if (call.method !== "PATCH") return base(call);
      if (down === "network") throw new TypeError("Failed to fetch");
      return problem(500, "internal", "", "It broke.", "Try again.");
    });
    renderAt(`/admin/entries/${ids.gardenTalk}?locale=en&mode=edit`, fake);
    const type = async (value: string) => {
      const title = await screen.findByRole("textbox", { name: /^Title/ });
      fireEvent.change(title, { target: { value } });
      fireEvent.blur(title);
    };
    await type("Garden talk in May");
    const note = await screen.findByTestId("editor-offline");
    expect(note.textContent).toContain("No connection");
    expect(note.textContent).toContain("sent again by itself");
    down = "host";
    await type("Garden talk in June");
    await waitFor(() => expect(screen.queryByTestId("editor-offline")).toBeNull());
  });
});
