// The entry editor against the fake host: the generated form, autosave as patches, conflicts, leases, problems and
// nested lists. The editor holds no rules; these check what it sends and how it shows what the host answers.
import { errorText } from "../src/api.js";
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { accessOf, axeViolations, fakeHost, invalidEntry, renderAt, type Answer, type Call, type Handler, type Json } from "./harness.js";
import { applyAsPatch, type Change, type ListOp } from "../src/model/patch.js";

afterEach(() => {
  cleanup();
  sessionStorage.clear();
});

const BASE = "/api/authoring/v1";
const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;

const manifest: Json = {
  types: [
    {
      key: "article",
      name: "Article",
      label: "Article",
      kind: "page",
      localized: true,
      titleField: "heading",
      fields: [
        { key: "slug", kind: "slug", builtIn: true, required: true, localized: true, nullable: false },
        { key: "heading", kind: "text", label: "Heading", description: "Shown at the top.", required: true, localized: true, constraints: { maxLength: 120 } },
        { key: "summary", kind: "text", label: "Summary", localized: true, nullable: true, multiLine: true },
        { key: "body", kind: "richText", label: "Text", localized: true },
        { key: "publishedOn", kind: "date", label: "Published on", group: "Details", required: true },
        { key: "kind", kind: "enum", enum: "ArticleKind", label: "Kind", group: "Details", default: "story" },
        { key: "author", kind: "ref", targets: ["author"], label: "Author", group: "Details", nullable: true },
        { key: "internalNote", kind: "text", hidden: true },
        { key: "sections", kind: "components", components: ["hero", "quote"], label: "Sections", localized: true, default: [] },
        { key: "seo", kind: "object", object: "SeoMeta", label: "Search engines", group: "SEO", localized: true },
      ],
      computed: [{ key: "readingTime", kind: "number", label: "Reading time" }],
    },
    { key: "author", kind: "entry", name: "Author", titleField: "name", fields: [{ key: "name", kind: "text", required: true }] },
    { key: "hero", kind: "component", name: "Hero", label: "Hero", titleField: "headline", fields: [{ key: "headline", kind: "text", label: "Headline", required: true }] },
    { key: "quote", kind: "component", name: "Quote", label: "Quote", fields: [{ key: "text", kind: "text", label: "Quotation", multiLine: true }] },
  ],
  objects: [{ name: "SeoMeta", fields: [{ key: "title", kind: "text", label: "Title", nullable: true, constraints: { maxLength: 60 } }] }],
  enums: [{ name: "ArticleKind", values: ["story", "guide", "opinion"], labels: { story: "Story", guide: "Guide", opinion: "Opinion" } }],
  labels: { nb: { article: "Artikkel", "article.heading": "Overskrift", "group:Details": "Detaljer", "ArticleKind.guide": "Veiledning" } },
};

const startFields = (): { [key: string]: Json } => ({
  slug: "hello",
  heading: "Hello",
  summary: null,
  body: { type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text: "Some text." }] }] },
  publishedOn: "2026-11-01",
  kind: "story",
  author: null,
  internalNote: "secret",
  sections: [{ key: "a1", type: "hero", sys: { ref: null }, fields: { headline: "Welcome" } }],
  seo: { title: "Old title" },
  readingTime: 3,
});

const editorOperations = ["access.mine", "entries.find", "entries.get", "entries.search", "entries.update", "entries.create", "drafts.lease", "drafts.checkpoint", "schema.get", "sites.list", "uploads.create"];

const kari = { kind: "user", id: "kari@example.com", client: null };

function entryBody(fields: { [key: string]: Json }, revision: number, sys: { [key: string]: Json } = {}): Json {
  return {
    id: ID,
    type: "article",
    locale: "en",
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

const leaseOf = (actor: Json, name: string): Json => ({ locale: "en", layer: null, actor, name, since: "2026-11-29T09:00:00Z", expiresAt: "2026-11-29T09:02:00Z" });
const mine = { kind: "user", id: "ola@example.com", client: null };

interface Options {
  /** Answers entries.update (after recording it); default: applies the patch's `set` to the fields. */
  update?: (call: Call, n: number) => Answer | Promise<Answer>;
  /** Answers drafts.lease; default: held by Ola. */
  lease?: (call: Call) => Answer;
  /** What entries.get answers (for re-reads). */
  read?: () => Json;
  more?: Handler;
  access?: { [key: string]: Json };
}

function host(options: Options = {}) {
  let fields = startFields();
  let revision = 3;
  let updates = 0;
  return fakeHost(async (call) => {
    const more = await options.more?.(call);
    if (more) return more;
    const path = pathOf(call);
    if (path === `${BASE}/access`) return { status: 200, body: accessOf(options.access ?? { operations: [...editorOperations] }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === `${BASE}/entries/${ID}` && call.method === "GET") return { status: 200, body: options.read ? options.read() : entryBody(fields, revision) };
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
      updates++;
      if (options.update) {
        const answer = await options.update(call, updates);
        if (answer) return answer;
      }
      const body = call.body as { set?: { [key: string]: Json }; unset?: string[]; ops?: ListOp[] };
      const changes: Change[] = [
        ...(body.ops ?? []).map((op): Change => ({ kind: "op", op })),
        ...Object.entries(body.set ?? {}).map(([path, value]): Change => ({ kind: "set", path, value, base: undefined })),
        ...(body.unset ?? []).map((path): Change => ({ kind: "unset", path, value: null, base: undefined })),
      ];
      fields = applyAsPatch(fields, changes);
      revision++;
      return { status: 200, body: { entry: entryBody(fields, revision), warnings: [] } };
    }
    if (path === `${BASE}/entries/${ID}/leases`) {
      return options.lease?.(call) ?? { status: 200, body: { entry: ID, locale: "en", changeset: null, held: true, lease: leaseOf(mine, "Ola Nordmann"), takenOver: false, renewAfter: 30 } };
    }
    if (path === `${BASE}/entries/${ID}/leases/release`) return { status: 200, body: { released: true } };
    if (path === `${BASE}/entries/${ID}/events`) return { status: 200, body: { items: [], next: null } };
    if (path === `${BASE}/entries/${ID}/checkpoints`) return { status: 201, body: { entry: ID, versions: [] } };
    return undefined;
  });
}

const updates = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => c.method === "PATCH" && pathOf(c) === `${BASE}/entries/${ID}`);

async function open(fake: ReturnType<typeof fakeHost>, path = `/admin/entries/${ID}?locale=en`, languages?: string[]) {
  renderAt(path, fake, languages ? { browserLanguages: languages } : {});
  return screen.findByRole("textbox", { name: /Heading|Overskrift/ });
}

describe("the entry editor's form", () => {
  it("is generated from the model: labels, groups, hints, shared and read-only fields, nothing hidden", async () => {
    const fake = host();
    const heading = await open(fake);
    expect(heading).toHaveProperty("value", "Hello");
    expect(screen.getByRole("heading", { level: 1, name: "Hello" })).toBeTruthy();
    // Sections by group, in the order of each group's first field.
    const titles = screen.getAllByRole("heading", { level: 2 }).map((h) => h.textContent);
    expect(titles.slice(0, 3)).toEqual(["Content", "Details", "SEO"]);
    expect(screen.getByText("Max 120 characters")).toBeTruthy();
    // Invariant fields of a localized type say they are shared.
    // A shared field shows a globe (its words for screen readers), a required one an asterisk; a legend explains both.
    const publishedOn = screen.getByLabelText("Published on");
    const publishedRow = publishedOn.closest("[data-path]") as HTMLElement;
    expect(within(publishedRow).getByTestId("field-shared").getAttribute("title")).toBe("Shared across languages");
    expect(publishedOn.getAttribute("aria-describedby")?.split(" ").map((id) => document.getElementById(id)?.textContent)).toContain("Shared across languages");
    expect(screen.getByRole("textbox", { name: "Heading" }).getAttribute("aria-describedby")?.split(" ").map((id) => document.getElementById(id)?.textContent)).toContain("Required");
    expect(within(screen.getByRole("textbox", { name: "Heading" }).closest("[data-path]") as HTMLElement).getByText("*")).toBeTruthy();
    expect(document.querySelector(".form-legend")?.textContent).toBe("* Required Shared across languages");
    expect(screen.queryByText("Optional")).toBeNull();
    // In the site's first language, a shared field has no focus hint.
    expect(publishedRow.querySelector(".field-shared-text")).toBeNull();
    expect(screen.queryByText("secret")).toBeNull();
    // Computed and rich text are shown, not edited.
    expect(screen.getByLabelText("Reading time")).toHaveProperty("readOnly", true);
    expect(screen.getByText("Some text.")).toBeTruthy();
    expect(screen.getByRole("radio", { name: "Story" })).toHaveProperty("checked", true);
    expect(screen.getByRole("textbox", { name: "Headline" })).toHaveProperty("value", "Welcome");
    expect(screen.getByRole("textbox", { name: "Title" })).toHaveProperty("value", "Old title");
    expect(await axeViolations()).toEqual([]);
  });

  it("shows everything inside a retired field read-only, with nothing marked as required", async () => {
    // Only the retired list, the retired object and what is in them.
    const retired = JSON.parse(JSON.stringify(manifest)) as { types: { key: string; fields: { [key: string]: Json }[] }[]; objects: { fields: { [key: string]: Json }[] }[] };
    const article = retired.types.find((ty) => ty.key === "article")!;
    article.fields = article.fields
      .filter((f) => ["heading", "sections", "seo"].includes(f["key"] as string))
      .map((f) => (f["key"] === "heading" ? { ...f, required: false } : { ...f, retired: true, required: true }));
    retired.objects[0]!.fields[0]!["required"] = true;
    const fake = host({
      more: (call) => (pathOf(call) === `${BASE}/schema` ? { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: retired as unknown as Json } } : undefined),
    });
    await open(fake);
    for (const name of ["Headline", "Title"]) expect(screen.getByRole("textbox", { name })).toHaveProperty("readOnly", true);
    expect(screen.getByRole("textbox", { name: "Heading" })).toHaveProperty("readOnly", false);
    expect(document.querySelector(".field-required-mark")).toBeNull();
    expect(document.querySelector(".form-legend")?.textContent ?? "").not.toContain("Required");
    expect(await axeViolations()).toEqual([]);
  });

  it("shows the model's labels in Norwegian", async () => {
    const fake = host();
    await open(fake, `/admin/entries/${ID}?locale=en`, ["nb-NO"]);
    expect(screen.getByRole("heading", { level: 2, name: "Detaljer" })).toBeTruthy();
    expect(screen.getByRole("radio", { name: "Veiledning" })).toBeTruthy();
    expect(screen.getAllByText("Delt på tvers av språk", { selector: ".field-shared .visually-hidden" }).length).toBeGreaterThan(0);
    expect(await axeViolations()).toEqual([]);
  });

  it("shows a computed value's display name, translation, description, group and order, and hides a [Hidden] one", async () => {
    const model = JSON.parse(JSON.stringify(manifest)) as {
      types: { key: string; computed?: { [key: string]: Json }[] }[];
      labels: { nb: { [key: string]: Json } };
    };
    const article = model.types.find((t) => t.key === "article")!;
    article.computed = [
      { key: "plainCount", kind: "number", label: "Plain count" },
      { key: "readingTime", kind: "number", label: "Reading time", description: "Counted from the text.", group: "Details", order: 1 },
      { key: "secretScore", kind: "number", label: "Secret score", hidden: true },
    ];
    model.labels.nb["article.readingTime"] = "Lesetid";
    model.labels.nb["article.readingTime:description"] = "Telles ut fra teksten.";
    model.labels.nb["article.secretScore"] = "Hemmelig poeng";
    const withModel = (call: Call): Answer | undefined =>
      pathOf(call) === `${BASE}/schema` ? { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: model as unknown as Json } } : undefined;

    // English: the label, description and group are the model's; Order = 1 puts it first in its group, and the group first.
    const english = host({ more: withModel });
    await open(english);
    const readingTime = screen.getByLabelText("Reading time");
    expect(readingTime).toHaveProperty("readOnly", true);
    expect(readingTime.closest("[data-path]")!.getAttribute("data-path")).toBe("readingTime");
    expect(screen.getByText("Counted from the text.")).toBeTruthy();
    const titles = screen.getAllByRole("heading", { level: 2 }).map((h) => h.textContent);
    expect(titles.slice(0, 3)).toEqual(["Details", "Content", "SEO"]);
    expect(screen.queryByText("Secret score")).toBeNull();
    expect(screen.queryByText("Secret score".toLowerCase())).toBeNull();
    expect(await axeViolations()).toEqual([]);

    // Norwegian: the labels file's translation replaces the model's default, for the label and the description.
    cleanup();
    const norwegian = host({ more: withModel });
    await open(norwegian, `/admin/entries/${ID}?locale=en`, ["nb-NO"]);
    expect(screen.getByLabelText("Lesetid")).toHaveProperty("readOnly", true);
    expect(screen.getByText("Telles ut fra teksten.")).toBeTruthy();
    expect(screen.queryByText("Hemmelig poeng")).toBeNull();
    expect(screen.queryByText("Secret score")).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  it("says on a shared field that a change reaches every language when editing a language other than the site's first", async () => {
    const fake = host({ read: () => ({ ...(entryBody(startFields(), 3) as { [key: string]: Json }), locale: "nb" }) });
    await open(fake, `/admin/entries/${ID}?locale=nb`);
    const publishedOn = screen.getByLabelText("Published on");
    const row = publishedOn.closest("[data-path]") as HTMLElement;
    // Once the site's languages are read (its first is English): the short words sit beside the globe in the field's
    // head, and the full sentence is the globe's title and the field's description. The layout is held by
    // firstClickFlow in the browser.
    const shared = "Shared across languages — edits here update every language.";
    await waitFor(() => expect(row.querySelector(".field-shared-text")?.textContent).toBe("Shared across languages"));
    expect(within(row).getByTestId("field-shared").getAttribute("title")).toBe(shared);
    expect(row.querySelector(".field-shared .visually-hidden")?.textContent).toBe(shared);
    expect(publishedOn.getAttribute("aria-describedby")?.split(" ").map((id) => document.getElementById(id)?.textContent)).toContain(shared);
    // Only shared fields carry it.
    expect((screen.getByRole("textbox", { name: "Heading" }).closest("[data-path]") as HTMLElement).querySelector(".field-shared-text")).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  it("names a referenced entry that isn't published by its draft title (stubs carry published titles only)", async () => {
    const AUTHOR = "01a24817-08d9-7964-bd5d-d2bfa23f89f6";
    const fields = { ...startFields(), author: { id: AUTHOR, type: "author", sys: { title: null, url: null } } };
    const fake = host({
      read: () => entryBody(fields, 3),
      more: (call) =>
        pathOf(call) === `${BASE}/entries/${AUTHOR}`
          ? { status: 200, body: { ...(entryBody({ name: "Ingrid Berg" }, 1, { title: "Ingrid Berg", site: null }) as object), id: AUTHOR, type: "author", locale: null } }
          : undefined,
    });
    await open(fake);
    expect(await screen.findByText("Ingrid Berg", { selector: ".ref-title" })).toBeTruthy();
    // The author type isn't localized: read without a locale.
    const read = fake.calls.find((c) => pathOf(c) === `${BASE}/entries/${AUTHOR}`)!;
    expect(read.path).not.toContain("locale=");
  });

  it("makes the fields the actor can't change read-only", async () => {
    const fake = host({ access: { sites: [{ site: "main", types: [{ type: "article", permissions: ["content.read", "content.write"], publishDirectly: true, publishApproval: null, readOnlyFields: ["heading"] }] }], operations: editorOperations } });
    const heading = await open(fake);
    await waitFor(() => expect(heading).toHaveProperty("readOnly", true));
    expect(screen.getByText("You don't have permission to edit this field")).toBeTruthy();
    expect(screen.getByRole("textbox", { name: "Summary" })).toHaveProperty("readOnly", false);
  });

  it("is read-only outside the actor's grant limits, says why, and takes no lease (M21-B)", async () => {
    const fake = host({ read: () => entryBody(startFields(), 3, { rights: { variant: [], invariant: [] } }) });
    const heading = await open(fake);
    await waitFor(() => expect(heading).toHaveProperty("readOnly", true));
    expect((await screen.findByTestId("editor-outside-limits")).textContent).toContain("Outside your editing scope");
    expect(screen.getByRole("textbox", { name: "Summary" })).toHaveProperty("readOnly", true);
    expect(fake.calls.some((c) => pathOf(c) === `${BASE}/entries/${ID}/leases`)).toBe(false);
    expect(await axeViolations()).toEqual([]);
  });

  it("keeps the shared fields read-only for a grant limited to locales (M21-B)", async () => {
    const fake = host({ read: () => entryBody(startFields(), 3, { rights: { variant: ["content.write"], invariant: [] } }) });
    const heading = await open(fake);
    expect(heading).toHaveProperty("readOnly", false);
    expect(screen.queryByTestId("editor-outside-limits")).toBeNull();
    // Published on is shared by every language: the translator's grant doesn't cover it.
    await waitFor(() => expect((screen.getByLabelText("Published on").closest("[data-path]") as HTMLElement).textContent).toContain("You don't have permission to edit this field"));
  });
});

describe("autosave", () => {
  it("writes a typed change about a second later as a patch of its path, with the revision and an idempotency key", async () => {
    const fake = host();
    const heading = await open(fake);
    fireEvent.change(heading, { target: { value: "Hello there" } });
    expect(screen.getByTestId("save-state").dataset["state"]).toBe("saving");
    await waitFor(() => expect(updates(fake)).toHaveLength(1), { timeout: 3000 });
    const [call] = updates(fake);
    expect(call!.body).toEqual({ locale: "en", target: "shared", set: { heading: "Hello there" }, baseRevision: 3 });
    expect(call!.idempotencyKey).toMatch(/[0-9a-f-]{36}/);
    await waitFor(() => expect(screen.getByTestId("save-state").dataset["state"]).toBe("saved"));
  });

  it("writes at once on blur, and nested values by their path", async () => {
    const fake = host();
    await open(fake);
    const title = screen.getByRole("textbox", { name: "Title" });
    fireEvent.change(title, { target: { value: "New title" } });
    const headline = screen.getByRole("textbox", { name: "Headline" });
    fireEvent.change(headline, { target: { value: "Hi" } });
    fireEvent.blur(headline);
    await waitFor(() => expect(updates(fake)).toHaveLength(1));
    expect(updates(fake)[0]!.body).toMatchObject({ set: { "seo.title": "New title", "sections[k:a1].headline": "Hi" } });
  });

  it("follows the title with the slug while the entry is new and the slug wasn't changed by hand", async () => {
    const fields = { ...startFields(), slug: "hello" };
    const fake = host({ read: () => entryBody(fields, 3, { firstPublishedAt: null, publishedAt: null, status: "unpublished" }) });
    const heading = await open(fake);
    expect(screen.getByText("Generated from the title until you edit it.")).toBeTruthy();
    fireEvent.change(heading, { target: { value: "Blåbær på søndag" } });
    fireEvent.blur(heading);
    await waitFor(() => expect(updates(fake)).toHaveLength(1));
    expect(updates(fake)[0]!.body).toMatchObject({ set: { heading: "Blåbær på søndag", slug: "blabaer-pa-sondag" } });
  });

  it("accepts underscores and repeated hyphens in a slug, and tells the author about a dot or upper case before saving it", async () => {
    const fake = host();
    await open(fake);
    const slug = screen.getByRole<HTMLInputElement>("textbox", { name: "Slug" });
    fireEvent.change(slug, { target: { value: "Spring.garden" } });
    expect(screen.getByRole("alert").textContent).toContain("Use lowercase letters, digits, hyphens (-), and underscores (_), starting and ending with a letter or digit. Changes save once valid.");
    fireEvent.blur(slug);
    expect(updates(fake)).toHaveLength(0);
    fireEvent.change(slug, { target: { value: "reports_2023--q4" } });
    expect(screen.queryByRole("alert")).toBeNull();
    fireEvent.blur(slug);
    await waitFor(() => expect(updates(fake)).toHaveLength(1));
    expect(updates(fake)[0]!.body).toMatchObject({ set: { slug: "reports_2023--q4" } });
  });

  it("says nothing about a slug that is only half typed until the author leaves it", async () => {
    const fake = host();
    await open(fake);
    const slug = screen.getByRole<HTMLInputElement>("textbox", { name: "Slug" });
    fireEvent.focus(slug);
    fireEvent.change(slug, { target: { value: "hello-" } });
    expect(screen.queryByRole("alert")).toBeNull();
    // The message's room is there already, so leaving the field moves nothing (#757). Hidden text isn't read out.
    expect(slug.closest(".slug-editor")?.querySelector(".field-local-error-held")?.textContent).toContain("Use lowercase letters");
    fireEvent.blur(slug);
    expect(screen.getByRole("alert").textContent).toContain("Use lowercase letters");
    expect(updates(fake)).toHaveLength(0);
  });

  it("says a bad slug in Norwegian too", async () => {
    const fake = host();
    await open(fake, `/admin/entries/${ID}?locale=en`, ["nb-NO"]);
    const slug = await screen.findByRole("textbox", { name: "Slug" });
    fireEvent.change(slug, { target: { value: "Spring.garden" } });
    expect(screen.getByRole("alert").textContent).toContain("Bruk små bokstaver, tall, bindestreker (-) og understreker (_), og start og slutt med en bokstav eller et tall. Endringer lagres når verdien er gyldig.");
  });

  it("says Not saved when the connection fails, and Try again sends the same batch with the same key", async () => {
    const fake = host({ update: (_call, n) => (n === 1 ? { status: 503, body: { code: "unavailable", title: "Unavailable", status: 503 } } : undefined) });
    const heading = await open(fake);
    fireEvent.change(heading, { target: { value: "Again" } });
    fireEvent.blur(heading);
    await screen.findByText("Unsaved");
    await act(async () => fireEvent.click(screen.getByRole("button", { name: "Try again" })));
    await waitFor(() => expect(updates(fake)).toHaveLength(2));
    const [first, second] = updates(fake);
    expect(second!.idempotencyKey).toBe(first!.idempotencyKey);
    expect(second!.body).toEqual(first!.body);
    await waitFor(() => expect(screen.getByTestId("save-state").dataset["state"]).toBe("saved"));
  });
});

const conflict: Answer = { status: 409, body: { type: "about:blank", title: "Conflict", status: 409, code: "conflict", reason: "fieldConflict", detail: "A field changed.", errors: [] } };

describe("conflicts", () => {
  it("sends the patch again when its paths still hold what it was based on", async () => {
    let reads = 0;
    const read = { ...startFields(), summary: "Kari's summary" };
    const fake = host({
      update: (_call, n) => (n === 1 ? conflict : undefined),
      read: () => (reads++ === 0 ? entryBody(startFields(), 3) : entryBody(read, 9)),
    });
    await open(fake);
    const title = screen.getByRole("textbox", { name: "Title" });
    fireEvent.change(title, { target: { value: "My title" } });
    fireEvent.blur(title);
    await waitFor(() => expect(updates(fake)).toHaveLength(2));
    expect(updates(fake)[1]!.body).toMatchObject({ set: { "seo.title": "My title" }, baseRevision: 9 });
    expect(screen.queryByTestId("field-conflict")).toBeNull();
  });

  it("shows both values on the field when someone else changed it, and Keep mine writes yours again", async () => {
    const theirs = { ...startFields(), heading: "Kari's heading" };
    let reads = 0;
    const fake = host({
      update: (_call, n) => (n === 1 ? conflict : undefined),
      read: () => (reads++ === 0 ? entryBody(startFields(), 3) : entryBody(theirs, 9)),
      more: (call) =>
        pathOf(call) === `${BASE}/entries/${ID}/events`
          ? { status: 200, body: { items: [{ id: "e1", type: "entry.draftSaved", changeset: null, actor: { ...kari, name: "Kari Nordmann" }, at: "2026-11-29T09:01:00Z", payload: { fields: ["heading"] } }], next: null } }
          : undefined,
    });
    const heading = await open(fake);
    fireEvent.change(heading, { target: { value: "My heading" } });
    fireEvent.blur(heading);
    const box = await screen.findByTestId("field-conflict");
    expect(within(box).getByText("Kari Nordmann edited this while you were working.")).toBeTruthy();
    expect(within(box).getByText("Kari's heading")).toBeTruthy();
    expect(within(box).getByText("My heading")).toBeTruthy();
    expect(updates(fake)).toHaveLength(1);
    fireEvent.click(within(box).getByRole("button", { name: "Keep mine" }));
    fireEvent.blur(heading);
    await waitFor(() => expect(updates(fake)).toHaveLength(2));
    expect(updates(fake)[1]!.body).toMatchObject({ set: { heading: "My heading" }, baseRevision: 9 });
    expect(await axeViolations()).toEqual([]);
  });

  it("Take theirs drops yours and shows the saved value", async () => {
    const theirs = { ...startFields(), heading: "Kari's heading" };
    let reads = 0;
    const fake = host({ update: (_call, n) => (n === 1 ? conflict : undefined), read: () => (reads++ === 0 ? entryBody(startFields(), 3) : entryBody(theirs, 9)) });
    const heading = await open(fake);
    fireEvent.change(heading, { target: { value: "My heading" } });
    fireEvent.blur(heading);
    const box = await screen.findByTestId("field-conflict");
    expect(within(box).getByText("Someone else edited this while you were working.")).toBeTruthy();
    fireEvent.click(within(box).getByRole("button", { name: "Use theirs" }));
    await waitFor(() => expect(screen.queryByTestId("field-conflict")).toBeNull());
    expect(heading).toHaveProperty("value", "Kari's heading");
    expect(updates(fake)).toHaveLength(1);
  });
});

describe("edit leases", () => {
  it("someone else's lease: the form is read-only, says who, and Take over takes it", async () => {
    let taken = false;
    const fake = host({
      read: () => entryBody(startFields(), 3, { leases: [leaseOf(taken ? mine : kari, "Kari Nordmann")] }),
      lease: (call) =>
        (taken ||= (call.body as { takeOver?: boolean }).takeOver === true)
          ? { status: 200, body: { entry: ID, locale: "en", changeset: null, held: true, lease: leaseOf(mine, "Ola Nordmann"), takenOver: false, renewAfter: 30 } }
          : { status: 200, body: { entry: ID, locale: "en", changeset: null, held: false, lease: leaseOf(kari, "Kari Nordmann"), takenOver: false, renewAfter: 30 } },
    });
    const heading = await open(fake);
    const notice = await screen.findByTestId("lease-other");
    expect(within(notice).getByText("Kari Nordmann is editing this")).toBeTruthy();
    expect(heading).toHaveProperty("readOnly", true);
    expect(await axeViolations()).toEqual([]);
    await act(async () => fireEvent.click(within(notice).getByRole("button", { name: "Take over" })));
    await waitFor(() => expect(screen.queryByTestId("lease-other")).toBeNull());
    await waitFor(() => expect(heading).toHaveProperty("readOnly", false), { timeout: 9000 });
    const takes = fake.calls.filter((c) => pathOf(c) === `${BASE}/entries/${ID}/leases`);
    expect(takes.map((c) => c.body)).toContainEqual({ locale: "en", target: "shared", takeOver: true });
    // It is given up once it is taken: from here on each field is claimed as it is written in.
    await waitFor(() => expect(fake.calls.filter((c) => pathOf(c) === `${BASE}/entries/${ID}/leases/release`).map((c) => c.body)).toEqual([{ locale: "en", target: "shared" }]));
  });

  it("taken over: read-only until taken back", async () => {
    let taken = false;
    const fake = host({ lease: () => (taken ? { status: 200, body: { entry: ID, locale: "en", changeset: null, held: false, lease: leaseOf(kari, "Kari Nordmann"), takenOver: true, renewAfter: 30 } } : undefined) });
    const heading = await open(fake);
    act(() => heading.focus());
    fireEvent.change(heading, { target: { value: "Mine" } });
    await waitFor(() => expect(updates(fake)).toHaveLength(1), { timeout: 3000 });
    taken = true;
    act(() => void window.dispatchEvent(new Event("online")));
    const notice = await screen.findByTestId("lease-taken");
    expect(within(notice).getByText("Kari Nordmann took over editing")).toBeTruthy();
    expect(within(notice).getByRole("button", { name: "Take back" })).toBeTruthy();
    // The field the person is in takes text until they leave it.
    expect(heading).toHaveProperty("readOnly", false);
    act(() => heading.blur());
    await waitFor(() => expect(heading).toHaveProperty("readOnly", true));
  });

  it("asks for nothing until something is written, and gives the field up when the form closes", async () => {
    const fake = host();
    const heading = await open(fake);
    const sent = (end: string) => fake.calls.filter((c) => pathOf(c) === `${BASE}/entries/${ID}/${end}`).map((c) => c.body);
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(sent("leases")).toEqual([]);
    act(() => heading.focus());
    fireEvent.change(heading, { target: { value: "Mine" } });
    await waitFor(() => expect(sent("leases")).toEqual([{ locale: "en", target: "shared", field: "heading" }]));
    cleanup();
    await waitFor(() => expect(sent("leases/release")).toEqual([{ locale: "en", target: "shared", field: "heading" }]));
  });

  it("names the others who have it open", async () => {
    const fake = host({ read: () => entryBody(startFields(), 3, { leases: [leaseOf(mine, "Ola Nordmann"), leaseOf({ kind: "user", id: "kari@example.com", client: "claude" }, "Kari Nordmann")] }) });
    await open(fake);
    expect(screen.getByTestId("editor-others").textContent).toContain("Kari Nordmann, through an agent (claude)");
    expect(screen.getByTestId("open-now").textContent).toBe("Kari Nordmann, through an agent (claude)");
  });
});

describe("the problems panel", () => {
  it("checks the draft and lists each problem, on its field and linked to it", async () => {
    const fake = host({
      more: (call) =>
        pathOf(call) === `${BASE}/entries/${ID}/validate`
          ? invalidEntry(ID, {
            type: "about:blank",
            title: "Not valid",
            status: 422,
            code: "validation",
            reason: "invalidContent",
            errors: [
              { pointer: "/fields/sections/0/fields/headline", code: "requiredMissing", message: "'headline' is required to publish", entry: ID, locale: "en" },
              { pointer: "/fields/heading", code: "requiredMissing", message: "'heading' is required to publish", entry: ID, locale: "nb" },
              { pointer: "/fields/name", code: "requiredMissing", message: "Another entry's problem", entry: "0195f3b0-0000-7000-8000-000000000000" },
            ],
          })
          : undefined,
    });
    await open(fake);
    // Check for problems is in the header's "…" menu (and on the Problems tab): it opens the Problems tab.
    fireEvent.click(screen.getByRole("button", { name: "More actions" }));
    await act(async () => fireEvent.click(await screen.findByRole("menuitem", { name: "Check for problems" })));
    const panel = await screen.findByTestId("problems-panel");
    expect(screen.getByRole("tab", { name: /Problems/ }).getAttribute("aria-selected")).toBe("true");
    await within(panel).findByText("“Headline” is required before publishing.");
    expect(within(panel).queryByText("Another entry's problem")).toBeNull();
    expect(within(panel).getByText("Norwegian Bokmål")).toBeTruthy();
    expect(fake.calls.some((c) => pathOf(c) === `${BASE}/entries/${ID}/publish`)).toBe(false);
    // On its field, in this locale only.
    const row = document.querySelector('[data-path="sections[k:a1].headline"]') as HTMLElement;
    expect(within(row).getByText("“Headline” is required before publishing.")).toBeTruthy();
    expect(document.querySelector('[data-path="heading"] .field-problem')).toBeNull();
    // The bar's action counts them, and goes back to the Problems tab.
    fireEvent.click(screen.getByTestId("editor-drawer-close"));
    expect(screen.getByTestId("editor-drawer").hidden).toBe(true);
    fireEvent.click(screen.getByRole("button", { name: "2 to fix" }));
    expect(screen.getByRole("tab", { name: /Problems/ }).getAttribute("aria-selected")).toBe("true");
    fireEvent.click(within(panel).getAllByRole("button", { name: "Go to field" })[0]!);
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("textbox", { name: "Headline" })));
    expect(await axeViolations()).toEqual([]);
  });
});

describe("a problem once its field is changed", () => {
  const PUBLISHED = `${BASE}/entries/${ID}/validate`;

  it("is gone from the field at once, and the core is asked again after the save", async () => {
    let asked = 0;
    let missing = true;
    const fake = host({
      access: { operations: [...editorOperations, "entries.publish"] },
      read: () => entryBody({ ...startFields(), heading: "" }, 3),
      more: (call) => {
        if (pathOf(call) !== PUBLISHED) return undefined;
        asked++;
        return missing ? invalidEntry(ID, { type: "about:blank", title: "Not valid", status: 422, code: "validation", reason: "requiredMissing", errors: [{ pointer: "/fields/heading", code: "requiredMissing", message: "'heading' is required to publish", entry: ID }] }) : undefined;
      },
    });
    const heading = await open(fake);
    fireEvent.click(screen.getByRole("button", { name: "More actions" }));
    await act(async () => fireEvent.click(await screen.findByRole("menuitem", { name: "Check for problems" })));
    const says = "“Heading” is required before publishing.";
    const row = () => document.querySelector('[data-path="heading"]') as HTMLElement;
    await within(row()).findByText(says);
    expect(asked).toBe(1);
    // Still what the core finds after a change that doesn't mend it.
    fireEvent.change(heading, { target: { value: " " } });
    expect(within(row()).queryByText(says)).toBeNull();
    fireEvent.blur(heading);
    await within(row()).findByText(says);
    expect(asked).toBe(2);
    missing = false;
    fireEvent.change(heading, { target: { value: "Welcome" } });
    expect(within(row()).queryByText(says)).toBeNull();
    fireEvent.blur(heading);
    await waitFor(() => expect(asked).toBe(3));
    expect(screen.queryByText(says)).toBeNull();
  });

  const missingHeading = () => invalidEntry(ID, { type: "about:blank", title: "Not valid", status: 422, code: "validation", reason: "requiredMissing", errors: [{ pointer: "/fields/heading", code: "requiredMissing", message: "'heading' is required to publish", entry: ID }] });
  const says = "“Heading” is required before publishing.";
  const rowText = () => document.querySelector('[data-path="heading"]')!.textContent ?? "";

  /** The editor with an empty heading, checked once; `answer` gives what each check says, from the first. */
  async function checked(answer: (n: number) => Answer | Promise<Answer>) {
    let asked = 0;
    const fake = host({
      access: { operations: [...editorOperations, "entries.publish"] },
      read: () => entryBody({ ...startFields(), heading: "" }, 3),
      more: (call) => (pathOf(call) === PUBLISHED ? answer(++asked) : undefined),
    });
    const heading = await open(fake);
    fireEvent.click(screen.getByRole("button", { name: "More actions" }));
    await act(async () => fireEvent.click(await screen.findByRole("menuitem", { name: "Check for problems" })));
    const panel = await screen.findByTestId("problems-panel");
    await within(panel).findByText(says);
    return { heading, panel, asked: () => asked };
  }

  it("is being checked until the core answers, which alone says that there are none", async () => {
    let answer: (a: Answer) => void = () => {};
    const { heading, panel, asked } = await checked((n) => (n === 1 ? missingHeading() : new Promise((r) => (answer = r))));
    fireEvent.change(heading, { target: { value: "Welcome" } });
    expect(within(panel).getByText("Checking…")).toBeTruthy();
    expect(within(panel).queryByText("No problems found.")).toBeNull();
    fireEvent.blur(heading);
    await waitFor(() => expect(asked()).toBe(2));
    expect(within(panel).getByText("Checking…")).toBeTruthy();
    expect(within(panel).queryByText("No problems found.")).toBeNull();
    await act(async () => answer({ status: 200, body: { valid: true, problem: null, problems: [], warnings: [] } }));
    await within(panel).findByText("No problems found.");
    expect(within(panel).queryByText("Checking…")).toBeNull();
  });

  it("says when the change couldn't be checked, and tries again when asked to", async () => {
    const { heading, panel, asked } = await checked((n) => (n === 2 ? { status: 503, body: { type: "about:blank", title: "Unavailable", status: 503, code: "unavailable" } } : missingHeading()));
    fireEvent.change(heading, { target: { value: " " } });
    fireEvent.blur(heading);
    const failed = await within(panel).findByTestId("problems-recheck-failed");
    expect(failed.textContent).toContain("Couldn't check your change.");
    expect(within(panel).queryByText("No problems found.")).toBeNull();
    expect(within(panel).queryByText("Checking…")).toBeNull();
    const before = asked();
    fireEvent.click(within(failed).getByRole("button", { name: "Try again" }));
    await within(panel).findByText(says);
    expect(asked()).toBe(before + 1);
    expect(within(panel).queryByTestId("problems-recheck-failed")).toBeNull();
  });

  it("is about the value the core was sent, not one typed before the answer came", async () => {
    let answer: (a: Answer) => void = () => {};
    const { heading, panel, asked } = await checked((n) => (n === 1 ? missingHeading() : n === 2 ? new Promise((r) => (answer = r)) : { status: 200, body: { valid: true, problem: null, problems: [], warnings: [] } }));
    fireEvent.change(heading, { target: { value: " " } });
    fireEvent.blur(heading);
    await waitFor(() => expect(asked()).toBe(2));
    fireEvent.change(heading, { target: { value: "Welcome" } });
    await act(async () => answer(missingHeading()));
    expect(rowText()).not.toContain(says);
    fireEvent.blur(heading);
    await waitFor(() => expect(asked()).toBe(3));
    await within(panel).findByText("No problems found.");
    expect(rowText()).not.toContain(says);
  });

  it("keeps a reason of its own", async () => {
    const field = { key: "to", label: "To" };
    const i18n = { lang: "en" as const, t: ((key: string, values?: { field?: string }) => `${key}:${values?.field}`) as never };
    const required = (message: string) => errorText({ code: "requiredMissing", message }, i18n, field);
    expect(required("'to' is required to publish")).toBe("problem.field.required:To");
    expect(required("'to' is required to publish a redirect that isn't 410 (gone).")).toBe("problem.field.name:To is required to publish a redirect that isn't 410 (gone).");
  });

  it("is named by its label in Norwegian too", async () => {
    const fake = host({
      access: { operations: [...editorOperations, "entries.publish"] },
      more: (call) => (pathOf(call) === PUBLISHED ? invalidEntry(ID, { type: "about:blank", title: "Not valid", status: 422, code: "validation", reason: "requiredMissing", errors: [{ pointer: "/fields/heading", code: "requiredMissing", message: "'heading' is required to publish", entry: ID }] }) : undefined),
    });
    await open(fake, undefined, ["nb-NO"]);
    fireEvent.click(screen.getByRole("button", { name: "Flere handlinger" }));
    await act(async () => fireEvent.click(await screen.findByRole("menuitem", { name: "Se etter problemer" })));
    expect((await screen.findAllByText(/^«[^»]+» må fylles ut/)).length).toBeGreaterThan(0);
    expect(document.body.textContent).not.toContain("'heading'");
  });
});

describe("a problem with a list item itself", () => {
  const said = "'sections' doesn't allow the component type 'hero'";
  /** With the field's label for its key. */
  const says = "“Sections” doesn't allow the component type 'hero'";
  const more = "'sections' has 3 more values it doesn't allow";

  it("is on the item's card from the save's warnings, collapsed or not, beside the list's own", async () => {
    const warnings: Json = [
      { code: "fieldInvalid", path: "/fields/sections/0/type", message: `${said} (enforced when publishing)` },
      { code: "fieldInvalid", path: "/fields/sections", message: "'sections' has 9 items; the maximum is 8 (enforced when publishing)" },
      { code: "fieldInvalid", path: "/fields/sections", message: `${more} (enforced when publishing)` },
    ];
    const fake = host({ update: () => ({ status: 200, body: { entry: entryBody({ ...startFields(), heading: "Again" }, 4), warnings } }) });
    const heading = await open(fake);
    fireEvent.change(heading, { target: { value: "Again" } });
    fireEvent.blur(heading);
    const card = document.querySelector('[data-item-path="sections[k:a1]"]') as HTMLElement;
    await within(card).findByText(new RegExp(says));
    const toggle = within(card).getByRole("button", { name: "Collapse Hero: Welcome" });
    expect(document.getElementById(toggle.getAttribute("aria-describedby")!)?.textContent).toContain(says);
    fireEvent.click(toggle);
    expect(within(card).getByText(new RegExp(says)).closest("[hidden]")).toBeNull();
    const own = document.querySelectorAll('[data-path="sections"] > .field-problems > li');
    expect([...own].map((li) => li.textContent)).toEqual([expect.stringContaining("the maximum is 8"), expect.stringContaining("“Sections” has 3 more values it doesn't allow")]);
    expect(await axeViolations()).toEqual([]);
  });

  describe("stays with its item until the next save answers", () => {
    const item = (key: string, headline: string): Json => ({ key, type: "hero", sys: { ref: null }, fields: { headline } });
    const cardAt = (key: string) => document.querySelector(`[data-item-path="sections[k:${key}]"]`) as HTMLElement;
    const invalid = () => [...document.querySelectorAll(".item-card-invalid")].map((c) => c.getAttribute("data-item-path"));
    const first: Json = { code: "fieldInvalid", path: "/fields/sections/0/type", message: said };

    /** The editor after a save whose warning is about the first of three items; the saves after it answer as `next` does. */
    async function warned(next: () => Answer | Promise<Answer>) {
      const start = { ...startFields(), sections: [item("a1", "One"), item("a2", "Two"), item("a3", "Three")] };
      const saved = entryBody({ ...start, heading: "Again" }, 4);
      let read = entryBody(start, 3);
      const fake = host({
        read: () => read,
        update: (_, n) => {
          if (n > 1) return next();
          read = saved;
          return { status: 200, body: { entry: saved, warnings: [first] } };
        },
      });
      const heading = await open(fake);
      fireEvent.change(heading, { target: { value: "Again" } });
      fireEvent.blur(heading);
      await within(cardAt("a1")).findByText(says);
      return { fake, saves: () => updates(fake).length };
    }
    const never = () => new Promise<Answer>(() => {});

    it("when the item is removed: no other takes it over", async () => {
      await warned(never);
      fireEvent.click(screen.getByRole("button", { name: "Remove Hero: One" }));
      await waitFor(() => expect(cardAt("a1")).toBeNull());
      expect(invalid()).toEqual([]);
      expect(screen.queryByText(says)).toBeNull();
    });

    it("when the item is moved", async () => {
      await warned(never);
      fireEvent.click(screen.getByRole("button", { name: "Move Hero: One down" }));
      await waitFor(() => expect(document.querySelectorAll("[data-item-path]")[1]).toBe(cardAt("a1")));
      expect(invalid()).toEqual(["sections[k:a1]"]);
    });

    it("when another is put in before it", async () => {
      await warned(never);
      fireEvent.click(screen.getByRole("button", { name: "More actions for Hero: One" }));
      const above = await screen.findByRole("menuitem", { name: "Add above" });
      fireEvent.keyDown(above, { key: "ArrowRight" });
      fireEvent.click(above);
      fireEvent.click(await screen.findByRole("menuitem", { name: "Quote" }));
      await waitFor(() => expect(document.querySelectorAll("[data-item-path]")).toHaveLength(4));
      expect(invalid()).toEqual(["sections[k:a1]"]);
    });

    it("when the next save fails", async () => {
      const { saves } = await warned(() => ({ status: 503, body: { type: "about:blank", title: "Unavailable", status: 503, code: "unavailable" } }));
      fireEvent.click(screen.getByRole("button", { name: "Move Hero: One down" }));
      fireEvent.blur(screen.getByRole("textbox", { name: /Heading/ }));
      await waitFor(() => expect(saves()).toBeGreaterThan(1));
      await screen.findByText("Unsaved");
      expect(invalid()).toEqual(["sections[k:a1]"]);
      fireEvent.click(screen.getByRole("button", { name: "Remove Hero: One" }));
      await waitFor(() => expect(cardAt("a1")).toBeNull());
      expect(invalid()).toEqual([]);
    });
  });

  it("is where Go to field goes, from the Problems tab", async () => {
    const fake = host({
      access: { operations: [...editorOperations, "entries.publish"] },
      more: (call) =>
        pathOf(call) === `${BASE}/entries/${ID}/validate`
          ? invalidEntry(ID, { type: "about:blank", title: "The entry can't be published", status: 422, code: "validation", reason: "fieldInvalid", errors: [{ pointer: "/fields/sections/0/type", code: "fieldInvalid", message: said, entry: ID }] })
          : undefined,
    });
    await open(fake);
    fireEvent.click(screen.getByRole("button", { name: "Collapse Hero: Welcome" }));
    fireEvent.click(screen.getByRole("button", { name: "More actions" }));
    await act(async () => fireEvent.click(await screen.findByRole("menuitem", { name: "Check for problems" })));
    const panel = await screen.findByTestId("problems-panel");
    await within(panel).findByText(says);
    fireEvent.click(within(panel).getByRole("button", { name: "Go to field" }));
    const card = document.querySelector('[data-item-path="sections[k:a1]"]') as HTMLElement;
    await waitFor(() => expect(document.activeElement).toBe(within(card).getByRole("button", { name: "Collapse Hero: Welcome" })));
    expect(card.hasAttribute("data-target")).toBe(true);
    expect(within(card).getByText(says)).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });
});

describe("component lists", () => {
  it("adds from the allowed types, moves and removes items as list operations by key", async () => {
    const fake = host();
    await open(fake);
    fireEvent.click(screen.getByRole("button", { name: "Add to Sections" }));
    fireEvent.click(await screen.findByRole("menuitem", { name: "Quote" }));
    const quotation = await screen.findByRole("textbox", { name: "Quotation" });
    fireEvent.change(quotation, { target: { value: "To be." } });
    fireEvent.click(screen.getByRole("button", { name: "Move Quote: To be. up" }));
    expect(await screen.findByText("Moved Quote: To be. to position 1 of 2.")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Remove Hero: Welcome" }));
    fireEvent.blur(quotation);
    // The timer may have sent the first operations already: what matters is every one, in order.
    type Op = { op: string; key?: string; value?: { key: string; type: string; fields: Json } };
    const allOps = () => updates(fake).flatMap((c) => (c.body as { ops?: Op[] }).ops ?? []);
    await waitFor(() => expect(allOps().some((o) => o.op === "remove")).toBe(true));
    const body = { ops: allOps() };
    const inserted = body.ops[0]!;
    expect(inserted).toMatchObject({ op: "insert", path: "sections", after: "a1", value: { type: "quote" } });
    // With the insert, or after it where the timer sent the empty item first.
    expect(JSON.stringify(updates(fake).map((c) => c.body))).toContain('"To be."');
    expect(inserted.value!.key).toMatch(/^[A-Za-z0-9]{8}$/);
    expect(body.ops.slice(1)).toEqual([
      { op: "move", path: "sections", key: inserted.value!.key, before: "a1" },
      { op: "remove", path: "sections", key: "a1" },
    ]);
  });

  it("adds an item above or below any other, from the item's menu (by type) and from the insert point above it", async () => {
    const fake = host();
    await open(fake);
    fireEvent.click(screen.getByRole("button", { name: "More actions for Hero: Welcome" }));
    const above = await screen.findByRole("menuitem", { name: "Add above" });
    expect(screen.getByRole("menuitem", { name: "Add below" })).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
    fireEvent.keyDown(above, { key: "ArrowRight" });
    fireEvent.click(above);
    fireEvent.click(await screen.findByRole("menuitem", { name: "Quote" }));
    const quotation = await screen.findByRole("textbox", { name: "Quotation" });
    // The new item is first, and its first field has focus.
    await waitFor(() => expect(document.activeElement).toBe(quotation));
    const titles = () => [...document.querySelectorAll('[data-path="sections"] .item-title strong')].map((n) => n.textContent);
    expect(titles()).toEqual(["Quote", "Hero"]);

    // The pointer's insert point above Hero: out of the tab order and the accessibility tree, a menu of the types.
    const hero = document.querySelector<HTMLElement>('[data-item-path="sections[k:a1]"]')!;
    const point = hero.querySelector<HTMLButtonElement>("[data-insert-point]")!;
    expect(point.tabIndex).toBe(-1);
    expect(point.closest("[aria-hidden='true']")).toBeTruthy();
    fireEvent.click(point);
    fireEvent.click(await screen.findByRole("menuitem", { name: "Hero" }));

    fireEvent.blur(quotation);
    type Op = { op: string; before?: string; after?: string; value?: { key: string; type: string } };
    const allOps = () => updates(fake).flatMap((c) => (c.body as { ops?: Op[] }).ops ?? []);
    await waitFor(() => expect(allOps().filter((o) => o.op === "insert")).toHaveLength(2));
    const [first, second] = allOps().filter((o) => o.op === "insert");
    expect(first).toMatchObject({ op: "insert", path: "sections", before: "a1", value: { type: "quote" } });
    expect(first).not.toHaveProperty("after");
    expect(second).toMatchObject({ op: "insert", path: "sections", before: "a1", value: { type: "hero" } });
  });

  it("collapses an item from its header", async () => {
    const fake = host();
    await open(fake);
    const toggle = screen.getByRole("button", { name: "Collapse Hero: Welcome" });
    expect(toggle.getAttribute("aria-expanded")).toBe("true");
    fireEvent.click(toggle);
    expect(screen.getByRole("button", { name: "Expand Hero: Welcome" }).getAttribute("aria-expanded")).toBe("false");
    expect(screen.queryByRole("textbox", { name: "Headline" })).toBeNull();
  });

  it("collapses and expands every item at once, from a control shown once a list has two", async () => {
    // No save is answered: an answer without the added item would take it out of the list on a slow run.
    const fake = host({ update: () => new Promise<Answer>(() => {}) });
    await open(fake);
    expect(screen.queryByRole("button", { name: "Collapse all" })).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "Add to Sections" }));
    fireEvent.click(await screen.findByRole("menuitem", { name: "Quote" }));
    await screen.findByRole("textbox", { name: "Quotation" });

    fireEvent.click(screen.getByRole("button", { name: "Collapse all" }));
    expect(screen.queryByRole("textbox", { name: "Headline" })).toBeNull();
    expect(screen.queryByRole("textbox", { name: "Quotation" })).toBeNull();
    expect(await screen.findByText("Collapsed all 2 items.")).toBeTruthy();

    // One item opened by hand: the control still expands the rest.
    fireEvent.click(screen.getByRole("button", { name: "Expand Hero: Welcome" }));
    expect(screen.getByRole("textbox", { name: "Headline" })).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Collapse all" }));
    fireEvent.click(screen.getByRole("button", { name: "Expand all" }));
    expect(screen.getByRole("textbox", { name: "Headline" })).toBeTruthy();
    expect(screen.getByRole("textbox", { name: "Quotation" })).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });
});

describe("saving alongside someone else (M12-A2)", () => {
  it("doesn't overwrite a field someone saved while a batch was out: what was typed meanwhile is a conflict", async () => {
    let answer: (a: Answer) => void = () => {};
    const kariFields = { ...startFields(), heading: "Ola's heading", summary: "Kari's summary" };
    const fake = host({
      update: (_call, n) => (n === 1 ? new Promise<Answer>((resolve) => (answer = resolve)) : undefined),
    });
    const heading = await open(fake);
    fireEvent.change(heading, { target: { value: "Ola's heading" } });
    fireEvent.blur(heading);
    await waitFor(() => expect(updates(fake)).toHaveLength(1));
    // While the batch is out, Ola types the summary, and Kari saves the summary.
    const summary = screen.getByRole("textbox", { name: "Summary" });
    fireEvent.change(summary, { target: { value: "Ola's summary" } });
    await act(async () => answer({ status: 200, body: { entry: entryBody(kariFields, 5), warnings: [] } }));
    const box = await screen.findByTestId("field-conflict");
    expect(within(box).getByText("Kari's summary")).toBeTruthy();
    expect(within(box).getByText("Ola's summary")).toBeTruthy();
    fireEvent.blur(summary);
    await new Promise((r) => setTimeout(r, 50));
    expect(updates(fake)).toHaveLength(1);
  });

  it("keeps a refused value in its field with what the core said, saves the rest, and Discard shows the saved value", async () => {
    const fake = host({
      update: (_call, n) =>
        n === 1
          ? { status: 422, body: { type: "about:blank", title: "Not valid", status: 422, code: "validation", reason: "fieldInvalid", detail: "A value isn't valid.", errors: [{ pointer: "/set/seo.title", code: "fieldInvalid", message: "At most 60 characters." }] } }
          : undefined,
    });
    const heading = await open(fake);
    fireEvent.change(heading, { target: { value: "Fine" } });
    const title = screen.getByRole("textbox", { name: "Title" });
    fireEvent.change(title, { target: { value: "x".repeat(70) } });
    fireEvent.blur(title);
    const refused = await screen.findByTestId("field-refused");
    expect(refused.closest("[data-path]")!.getAttribute("data-path")).toBe("seo.title");
    expect(within(refused).getByText("At most 60 characters.")).toBeTruthy();
    expect(title).toHaveProperty("value", "x".repeat(70));
    await waitFor(() => expect(updates(fake)).toHaveLength(2));
    expect(updates(fake)[1]!.body).toMatchObject({ set: { heading: "Fine" } });
    expect((updates(fake)[1]!.body as { set: object }).set).not.toHaveProperty("seo.title");
    expect(screen.getByTestId("save-state").dataset["state"]).toBe("attention");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(refused).getByRole("button", { name: "Discard yours" }));
    await waitFor(() => expect(screen.queryByTestId("field-refused")).toBeNull());
    expect(title).toHaveProperty("value", "Old title");
  });

  it("holds the whole batch when the refusal names no field (a closed changeset), and says so", async () => {
    const closed: Answer = { status: 409, body: { type: "about:blank", title: "Conflict", status: 409, code: "conflict", reason: "changesetNotOpen", detail: "The request takes no writes.", errors: [] } };
    const fake = host({ update: () => closed });
    const heading = await open(fake);
    fireEvent.change(heading, { target: { value: "Typed" } });
    fireEvent.blur(heading);
    const notice = await screen.findByTestId("unsaved-changes");
    expect(within(notice).getByText(/The request takes no writes\./)).toBeTruthy();
    expect(heading).toHaveProperty("value", "Typed");
    expect(updates(fake)).toHaveLength(1);
  });

  it("reads the draft again after Take over", async () => {
    let taken = false;
    const fake = host({
      lease: (call) => {
        if ((call.body as { takeOver?: boolean }).takeOver) taken = true;
        return taken
          ? { status: 200, body: { entry: ID, locale: "en", changeset: null, held: true, lease: leaseOf(mine, "Ola Nordmann"), takenOver: false, renewAfter: 30 } }
          : { status: 200, body: { entry: ID, locale: "en", changeset: null, held: false, lease: leaseOf(kari, "Kari Nordmann"), takenOver: false, renewAfter: 30 } };
      },
      read: () => entryBody(taken ? { ...startFields(), heading: "Kari's last words" } : startFields(), taken ? 8 : 3, { leases: taken ? [] : [leaseOf(kari, "Kari Nordmann")] }),
    });
    const heading = await open(fake);
    const notice = await screen.findByTestId("lease-other");
    await act(async () => fireEvent.click(within(notice).getByRole("button", { name: "Take over" })));
    await waitFor(() => expect(heading).toHaveProperty("value", "Kari's last words"));
  });
});

describe("removing a list item", () => {
  it("moves focus to the next item, the previous one, or the Add button", async () => {
    // The save stays out, so the form shows only what was typed.
    const fake = host({ update: () => new Promise<Answer>(() => {}) });
    await open(fake);
    fireEvent.click(screen.getByRole("button", { name: "Add to Sections" }));
    fireEvent.click(await screen.findByRole("menuitem", { name: "Quote" }));
    await screen.findByRole("textbox", { name: "Quotation" });
    fireEvent.click(screen.getByRole("button", { name: "Remove Hero: Welcome" }));
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("button", { name: /^Collapse Quote/ })));
    fireEvent.click(screen.getByRole("button", { name: /^Remove Quote/ }));
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("button", { name: "Add to Sections" })));
  });
});
