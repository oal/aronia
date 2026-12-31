// What a key press in the entry editor renders, and that a row not rendered again still shows everything that changes
// from elsewhere. Counts renders of the editors (through the registry), never time.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { RouterProvider } from "@tanstack/react-router";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import type { JsonValue } from "@aronia-cms/client";
import { accessOf, fakeHost, invalidEntry, keepDrawer, openDrawer, renderAt, type Answer, type Call, type Json, type RenderOptions } from "./harness.js";
import { FakeAdmin, servicesFor, testQueryClient } from "../testing/fakeHost.js";
import { memoryRouter } from "../src/router.js";
import { editorRegistry } from "../src/editor/useFormValue.js";
import { BooleanEditor, TextEditor } from "../src/editor/fields.js";
import type { FieldEditorProps } from "../src/editor/registry.js";
import { applyAsPatch, type Change, type ListOp } from "../src/model/patch.js";
import { REFRESH_MS } from "../src/editor/session.js";
import { REVEAL_EVENT } from "../src/editor/lists.js";

// Counts item cards too: a list item's re-render is a cost of its own even when its memoised field rows bail.
const itemRenders = vi.hoisted(() => ({ byPath: new Map<string, number>(), total: 0 }));
vi.mock("../src/editor/ItemCard.js", async (importOriginal) => {
  const mod = await importOriginal<typeof import("../src/editor/ItemCard.js")>();
  return {
    ...mod,
    ItemCard: (props: Parameters<typeof mod.ItemCard>[0]) => {
      itemRenders.total++;
      itemRenders.byPath.set(props.path, (itemRenders.byPath.get(props.path) ?? 0) + 1);
      return mod.ItemCard(props);
    },
  };
});

function viewport(width: number) {
  (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width, height: 900 });
}

beforeEach(() => viewport(1440));

afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
  vi.restoreAllMocks();
});

const BASE = "/api/authoring/v1";
const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;
const queryOf = (call: Call) => new URL(call.path, "https://cms.example.com").searchParams;

/** Every render of a field editor, by its field path, since the last reset. */
const renders = new Map<string, number>();
let totalRenders = 0;

function count(p: FieldEditorProps) {
  totalRenders++;
  renders.set(p.path, (renders.get(p.path) ?? 0) + 1);
}

function CountingText(p: FieldEditorProps) {
  count(p);
  return <TextEditor {...p} />;
}

function CountingBoolean(p: FieldEditorProps) {
  count(p);
  return <BooleanEditor {...p} />;
}

beforeAll(() => {
  editorRegistry().register({ kind: "text", component: CountingText, patches: true, onPage: true });
  editorRegistry().register({ kind: "boolean", component: CountingBoolean });
});

function resetRenders() {
  renders.clear();
  totalRenders = 0;
  itemRenders.byPath.clear();
  itemRenders.total = 0;
}

const manifest: Json = {
  types: [
    {
      key: "directory",
      name: "Directory",
      label: "Directory",
      kind: "page",
      localized: true,
      titleField: "heading",
      route: { pattern: "/{slug}" },
      fields: [
        { key: "slug", kind: "slug", builtIn: true, required: true, localized: true, nullable: false },
        { key: "heading", kind: "text", label: "Heading", required: true, localized: true },
        { key: "summary", kind: "text", label: "Summary", localized: true, nullable: true },
        { key: "sections", kind: "components", components: ["linkSection"], label: "Sections", localized: true, default: [] },
      ],
    },
    {
      key: "linkSection",
      kind: "component",
      name: "Link section",
      label: "Link section",
      titleField: "title",
      fields: [
        { key: "title", kind: "text", label: "Title", required: true, localized: true },
        { key: "num", kind: "number", format: "int32", label: "Num", nullable: true },
        { key: "raw", kind: "json", label: "Raw", nullable: true },
        { key: "tags", kind: "list", item: { kind: "text" }, label: "Tags", default: [] },
        { key: "to", kind: "link", label: "To", nullable: true },
        { key: "place", kind: "geo", label: "Place", nullable: true },
        { key: "links", kind: "objects", object: "LinkItem", label: "Links", localized: true, default: [] },
      ],
    },
  ],
  objects: [
    {
      name: "LinkItem",
      fields: [
        { key: "label", kind: "text", label: "Label", required: true },
        { key: "address", kind: "text", label: "Address", nullable: true },
        { key: "description", kind: "text", label: "Description", nullable: true },
        { key: "note", kind: "text", label: "Note", nullable: true },
        { key: "featured", kind: "boolean", label: "Featured" },
      ],
    },
  ],
  enums: [],
  labels: {
    nb: {
      directory: "Katalog",
      "directory.heading": "Overskrift",
      "directory.summary": "Sammendrag",
      "directory.sections": "Seksjoner",
      "linkSection.title": "Tittel",
      "linkSection.links": "Lenker",
      "LinkItem.label": "Etikett",
    },
  },
};

function directoryFields(sections: number, links: number, lang: "en" | "nb" = "en") {
  return {
    slug: lang === "nb" ? "katalog" : "directory",
    heading: lang === "nb" ? "Katalog" : "Directory",
    summary: lang === "nb" ? "Norsk sammendrag" : "An English summary",
    sections: Array.from({ length: sections }, (_, s) => ({
      key: `s${s}`,
      type: "linkSection",
      sys: { ref: null },
      fields: {
        title: `${lang === "nb" ? "Seksjon" : "Section"} ${s}`,
        links: Array.from({ length: links }, (_, l) => ({
          key: `s${s}l${l}`,
          fields: { label: `Link ${l}`, address: `https://example.com/${l}`, description: "Text", note: "Note", featured: false },
        })),
      },
    })),
  };
}

const operations = [
  "access.mine",
  "entries.get",
  "entries.update",
  "drafts.lease",
  "schema.get",
  "sites.list",
  "entries.events",
  "entries.publish",
  "entries.find",
  "entries.search",
  "preview.createToken",
];

const ola = { kind: "user", id: "ola@example.com", client: null };
const kari = { kind: "user", id: "kari@example.com", client: null };

function leaseOf(actor: { kind: string; id: string; client: null }, name: string, locale: string | null): Json {
  return { locale, layer: null, actor, name, since: "2026-11-29T09:00:00Z", expiresAt: "2026-11-29T09:02:00Z" };
}

type Fields = { [key: string]: Json };

interface HostState {
  fields: { [locale: string]: Fields };
  revision: number;
  lease: "mine" | "other" | "takenOver";
  sys: { [key: string]: Json };
  warnings: Json[];
  readOnlyFields: string[];
}

interface HostOptions {
  manifest?: Json;
  type?: string;
  localized?: boolean;
  en?: Fields;
  nb?: Fields;
  lease?: "mine" | "other" | "takenOver";
  readOnlyFields?: string[];
  access?: { [key: string]: Json };
  operations?: string[];
  update?: (call: Call, n: number, state: HostState, apply: () => void) => Answer | undefined | Promise<Answer | undefined>;
  more?: (call: Call, state: HostState) => Answer | undefined | Promise<Answer | undefined>;
}

function entryBody(type: string, locale: string | null, fields: Fields, revision: number, sys: { [key: string]: Json } = {}): Json {
  return {
    id: ID,
    type,
    locale,
    sys: {
      site: "main",
      version: null,
      revision,
      status: "changed",
      title: typeof fields["heading"] === "string" ? fields["heading"] : null,
      url: "/directory",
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

function host(options: HostOptions = {}) {
  const type = options.type ?? "directory";
  const localized = options.localized ?? true;
  const state: HostState = {
    fields: { en: options.en ?? directoryFields(2, 2), nb: options.nb ?? directoryFields(2, 2, "nb") },
    revision: 3,
    lease: options.lease ?? "mine",
    sys: {},
    warnings: [],
    readOnlyFields: options.readOnlyFields ?? [],
  };
  let updates = 0;
  const apply = (call: Call, locale: string | null) => {
    const body = call.body as { set?: Fields; unset?: string[]; ops?: ListOp[] };
    const at = locale ?? "en";
    const changes: Change[] = [
      ...Object.entries(body.set ?? {}).map(([path, value]): Change => ({ kind: "set", path, value, base: undefined })),
      ...(body.ops ?? []).map((op): Change => ({ kind: "op", op })),
    ];
    state.fields[at] = applyAsPatch(state.fields[at]!, changes) as Fields;
  };
  const fake = fakeHost(async (call) => {
    const more = await options.more?.(call, state);
    if (more) return more;
    const path = pathOf(call);
    const locale = localized ? (queryOf(call).get("locale") ?? "en") : null;
    if (path === `${BASE}/access`) {
      const body = accessOf({ operations: [...operations, ...(options.operations ?? [])], ...(options.access ?? {}) }) as { [key: string]: Json };
      if (state.readOnlyFields.length > 0) {
        body["sites"] = [{ site: "main", types: [{ type, permissions: ["content.read", "content.write", "content.publish"], publishDirectly: true, publishApproval: null, readOnlyFields: state.readOnlyFields }] }];
      }
      return { status: 200, body };
    }
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: options.manifest ?? manifest } };
    if (path === `${BASE}/entries/${ID}` && call.method === "GET") return { status: 200, body: entryBody(type, locale, state.fields[locale ?? "en"]!, state.revision, state.sys) };
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
      updates++;
      const answer = await options.update?.(call, updates, state, () => apply(call, locale));
      if (answer) return answer;
      apply(call, locale);
      state.revision++;
      return { status: 200, body: { entry: entryBody(type, locale, state.fields[locale ?? "en"]!, state.revision, state.sys), warnings: state.warnings } };
    }
    if (path === `${BASE}/entries/${ID}/leases`) {
      const takeOver = (call.body as { takeOver?: boolean } | null)?.takeOver === true;
      if (takeOver) state.lease = "mine";
      if (state.lease === "mine") return { status: 200, body: { entry: ID, locale, changeset: null, held: true, lease: leaseOf(ola, "Ola Nordmann", locale), takenOver: false, renewAfter: 30 } };
      if (state.lease === "takenOver") return { status: 200, body: { entry: ID, locale, changeset: null, held: false, lease: leaseOf(kari, "Kari Nordmann", locale), takenOver: true, renewAfter: 30 } };
      return { status: 200, body: { entry: ID, locale, changeset: null, held: false, lease: leaseOf(kari, "Kari Nordmann", locale), takenOver: false, renewAfter: 30 } };
    }
    if (path === `${BASE}/entries/${ID}/leases/release`) return { status: 200, body: { released: true } };
    if (path === `${BASE}/entries/${ID}/events`) return { status: 200, body: { items: [], next: null } };
    if (path === `${BASE}/preview-tokens`) {
      return {
        status: 201,
        body: {
          token: { id: "t1", kind: "preview", name: "Preview", display: "arp_abc…", user: null, client: null, agent: false, scopes: [], roles: [], site: "main", createdAt: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:15:00Z", lastUsedAt: null, revokedAt: null },
          secret: "arp_abcdefghijklmnop",
        },
      };
    }
    return undefined;
  });
  return { fake, state, updates: () => updates };
}

type Host = ReturnType<typeof host>;

const patches = (h: Host) => h.fake.calls.filter((c) => c.method === "PATCH" && pathOf(c) === `${BASE}/entries/${ID}`);

async function open(h: Host, path = `/admin/entries/${ID}?locale=en`, options: RenderOptions = {}) {
  renderAt(path, h.fake, options);
  const heading = await screen.findByRole("textbox", { name: /^(Heading|Overskrift)/ });
  // What is read beside the entry (its other languages) is in: a render counted after this is the key press's.
  await act(() => new Promise((r) => setTimeout(r, 50)));
  return heading;
}

/** The interval timers the editor started to read the draft again, run by hand. */
let intervals: Map<unknown, () => void>;
beforeEach(() => {
  intervals = new Map();
  const set = globalThis.setInterval;
  const clear = globalThis.clearInterval;
  vi.spyOn(globalThis, "setInterval").mockImplementation(((fn: () => void, ms?: number) => {
    const id = set(fn, ms);
    if (ms === REFRESH_MS) intervals.set(id, fn);
    return id;
  }) as typeof setInterval);
  vi.spyOn(globalThis, "clearInterval").mockImplementation(((id: Parameters<typeof clear>[0]) => {
    intervals.delete(id);
    clear(id);
  }) as typeof clearInterval);
});

const tick = () =>
  act(async () => {
    for (const fn of intervals.values()) fn();
    await Promise.resolve();
  });

const row = (path: string) => document.querySelector(`[data-path="${CSS.escape(path)}"]`) as HTMLElement;

describe("typing in the entry editor renders what it changes", () => {
  it("renders one row for a key press in a form of 500 fields", async () => {
    const defs = Array.from({ length: 500 }, (_, i) => ({ key: `f${i}`, kind: "text", label: `Field ${i}` }));
    const manifest500: Json = {
      types: [{ key: "many", name: "Many", label: "Many", kind: "page", localized: false, titleField: "f0", fields: [{ key: "slug", kind: "slug", builtIn: true, required: true, localized: false, nullable: false }, ...defs] }],
      objects: [],
      enums: [],
      labels: {},
    };
    const fields: Fields = { slug: "many" };
    for (let i = 0; i < 500; i++) fields[`f${i}`] = `Value ${i}`;
    const h = host({ manifest: manifest500, type: "many", localized: false, en: fields });
    renderAt(`/admin/entries/${ID}`, h.fake);
    await screen.findByRole("textbox", { name: "Field 0" });
    resetRenders();
    fireEvent.change(screen.getByRole("textbox", { name: "Field 10" }), { target: { value: "Changed" } });
    expect(totalRenders).toBe(1);
    expect(renders.get("f10")).toBe(1);
    resetRenders();
    fireEvent.change(screen.getByRole("textbox", { name: "Field 400" }), { target: { value: "Changed again" } });
    expect(totalRenders).toBe(1);
    expect(renders.get("f400")).toBe(1);
    // It counts renders, so the time only stops a hang; drawing 500 rows takes seconds on a busy machine.
  }, 30_000);

  it("renders one row for a key press in a top field of a list form, and none of the other items", async () => {
    const h = host({ en: directoryFields(5, 5), nb: directoryFields(5, 5, "nb") });
    const heading = await open(h);
    resetRenders();
    fireEvent.change(heading, { target: { value: "Directory!" } });
    expect(renders.get("heading")).toBe(1);
    expect(totalRenders).toBe(1);
    expect(itemRenders.total).toBe(0);
  });

  it("renders one row for a key press in a nested list item, and none of the other items", async () => {
    const h = host({ en: directoryFields(5, 5), nb: directoryFields(5, 5, "nb") });
    await open(h);
    resetRenders();
    fireEvent.change(screen.getAllByRole("textbox", { name: "Label" })[0]!, { target: { value: "Link 0!" } });
    expect(renders.get("sections[k:s0].links[k:s0l0].label")).toBe(1);
    expect(totalRenders).toBe(1);
    // Only the section and the link item around the changed field render; the other 4 sections and 24 links don't.
    expect(itemRenders.total).toBe(2);
    expect(itemRenders.byPath.get("sections[k:s0]")).toBe(1);
    expect(itemRenders.byPath.get("sections[k:s0].links[k:s0l0]")).toBe(1);
    expect(itemRenders.byPath.size).toBe(2);
  });

  it("renders one item for a key press in a section's own field, and none of its links", async () => {
    const h = host({ en: directoryFields(5, 5), nb: directoryFields(5, 5, "nb") });
    await open(h);
    resetRenders();
    fireEvent.change(screen.getAllByRole("textbox", { name: "Title" })[3]!, { target: { value: "Section 3!" } });
    expect(renders.get("sections[k:s3].title")).toBe(1);
    expect(totalRenders).toBe(1);
    expect(itemRenders.total).toBe(1);
    expect(itemRenders.byPath.get("sections[k:s3]")).toBe(1);
  });

  it("keeps a folded item's fields mounted and hidden, renders no row while typing elsewhere, and expands one revealed by path", async () => {
    const h = host({ en: directoryFields(3, 3), nb: directoryFields(3, 3, "nb") });
    await open(h);
    expect(screen.getAllByRole("textbox", { name: "Label" })).toHaveLength(9);
    fireEvent.click(screen.getAllByRole("button", { name: "Collapse all" })[0]!);
    // Hidden from the accessibility tree and the page, still mounted (their editors keep their state).
    expect(screen.queryAllByRole("textbox", { name: "Label" })).toHaveLength(0);
    expect(screen.queryAllByRole("textbox", { name: "Title" })).toHaveLength(0);
    expect(document.querySelectorAll('[data-path$=".label"] input')).toHaveLength(9);
    // Typing elsewhere doesn't render any collapsed item's row.
    resetRenders();
    fireEvent.change(screen.getByRole("textbox", { name: "Heading" }), { target: { value: "Directory!" } });
    expect(totalRenders).toBe(1);
    expect(itemRenders.total).toBe(0);
    // A reveal opens the item around a field inside one.
    act(() => {
      document.dispatchEvent(new CustomEvent(REVEAL_EVENT, { detail: "sections[k:s1].links[k:s1l2].label" }));
    });
    const input = await waitFor(() => {
      const found = document.querySelector('[data-path="sections[k:s1].links[k:s1l2].label"] input') as HTMLInputElement | null;
      expect(found).toBeTruthy();
      return found!;
    });
    expect(input.value).toBe("Link 2");
    expect(screen.getAllByRole("textbox", { name: "Label" })).toHaveLength(3);
  });

  it("reveals and focuses a field inside collapsed items from the preview, and marks a row when the page edits it", async () => {
    const ORIGIN = "https://www.example.com";
    const h = host();
    keepDrawer();
    renderAt(`/admin/entries/${ID}?locale=en&mode=edit`, h.fake, { previewUrl: `${ORIGIN}/__aronia/preview?path=/#token={token}` });
    await screen.findByRole("textbox", { name: /^Heading/ });
    const iframe = await screen.findByTestId<HTMLIFrameElement>("preview-frame");
    const site = { postMessage: vi.fn() };
    Object.defineProperty(iframe, "contentWindow", { configurable: true, get: () => site });
    const fromSite = (data: Json) =>
      act(() => {
        iframe.focus();
        window.dispatchEvent(new MessageEvent("message", { data: { version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", ...(data as object) }, origin: ORIGIN, source: site as unknown as Window }));
      });
    fromSite({ type: "aronia:ready", path: "/directory", features: ["stega", "patch", "edit"] });
    // Collapse the sections; a focus from the preview opens both levels and focuses the nested field.
    fireEvent.click(screen.getAllByRole("button", { name: "Collapse all" })[0]!);
    expect(screen.queryAllByRole("textbox", { name: "Label" })).toHaveLength(0);
    fromSite({ type: "aronia:focus", path: "sections[k:s0].links[k:s0l1].label", rect: { x: 0, y: 0, width: 10, height: 10 } });
    const target = '[data-path="sections[k:s0].links[k:s0l1].label"]';
    await waitFor(() => expect(document.activeElement).toBe(document.querySelector(`${target} input`)));
    expect(document.querySelector(target)!.hasAttribute("data-target")).toBe(true);
    // An edit open in the page marks its row even while another row holds the typing.
    resetRenders();
    fireEvent.change(screen.getByRole("textbox", { name: "Heading" }), { target: { value: "Directory!" } });
    expect(renders.get("sections[k:s0].links[k:s0l1].label")).toBeUndefined();
    fromSite({ type: "aronia:edit", path: "sections[k:s0].links[k:s0l1].label", value: "Link 1", phase: "start" });
    await waitFor(() => expect(document.querySelector(target)!.hasAttribute("data-on-page")).toBe(true));
    expect(renders.get("sections[k:s0].links[k:s0l1].label")).toBeGreaterThanOrEqual(1);
  });

  it("reveals and focuses a field inside collapsed items from the Problems tab", async () => {
    const h = host({
      operations: ["entries.publish"],
      more: (call) =>
        pathOf(call) === `${BASE}/entries/${ID}/validate` && call.method === "POST"
          ? invalidEntry(ID, { type: "about:blank", title: "The entry can't be published", status: 422, code: "validation", reason: "fieldInvalid", errors: [{ pointer: "/fields/sections/0/fields/links/1/fields/label", code: "fieldInvalid", message: "'label' is required to publish", entry: ID }] })
          : undefined,
    });
    await open(h);
    fireEvent.click(screen.getByRole("button", { name: "More actions" }));
    await act(async () => fireEvent.click(await screen.findByRole("menuitem", { name: "Check for problems" })));
    const panel = await screen.findByTestId("problems-panel");
    await within(panel).findByText("“Label” is required to publish");
    fireEvent.click(screen.getAllByRole("button", { name: "Collapse all" })[0]!);
    expect(screen.queryAllByRole("textbox", { name: "Label" })).toHaveLength(0);
    fireEvent.click(screen.getByRole("tab", { name: /Problems/ }));
    fireEvent.click(within(panel).getByRole("button", { name: "Go to field" }));
    await waitFor(() => expect(document.activeElement).toBe(document.querySelector('[data-path="sections[k:s0].links[k:s0l1].label"] input')));
    // Both the section and its link item opened.
    expect(screen.getByRole("button", { name: "Collapse Link section: Section 0" }).getAttribute("aria-expanded")).toBe("true");
    expect(screen.getByRole("button", { name: "Collapse Item 2: Link 1" }).getAttribute("aria-expanded")).toBe("true");
  });
});

const fold = (name: RegExp) => fireEvent.click(screen.getAllByRole("button", { name })[0]!);
const input = (path: string) => row(path).querySelector("input:not([type=radio]), textarea") as HTMLInputElement;

describe("folding keeps what is in an item", () => {
  for (const [field, text] of [["num", "12x"], ["raw", '{"a": 1, "b": [1,2'], ["tags", "not added yet"]] as const) {
    it(`keeps half-typed ${field}`, async () => {
      const h = host({ en: directoryFields(2, 1), nb: directoryFields(2, 1, "nb") });
      await open(h);
      const at = `sections[k:s0].${field}`;
      const pick = () => (field === "tags" ? (row(at).querySelector(".list-add input") as HTMLInputElement) : input(at));
      fireEvent.change(pick(), { target: { value: text } });
      expect(pick().value).toBe(text);
      fold(/^Collapse Link section: Section 0/);
      expect(pick().value).toBe(text);
      fold(/^Expand Link section: Section 0/);
      expect(pick().value).toBe(text);
    });
  }

  it("keeps half a point through Collapse all", async () => {
    const h = host({ en: directoryFields(2, 1), nb: directoryFields(2, 1, "nb") });
    await open(h);
    fireEvent.change(input("sections[k:s0].place"), { target: { value: "59.9" } });
    fold(/^Collapse all/);
    expect(input("sections[k:s0].place").value).toBe("59.9");
    fold(/^Expand all/);
    expect(input("sections[k:s0].place").value).toBe("59.9");
  });

  it("keeps the folds inside an item that is folded and opened", async () => {
    const h = host({ en: directoryFields(2, 3), nb: directoryFields(2, 3, "nb") });
    await open(h);
    fold(/^Collapse Item 1: Link 0/);
    const shown = () => [...document.querySelectorAll('[data-item-path^="sections[k:s0].links"] .item-toggle')].map((b) => b.getAttribute("aria-expanded"));
    expect(shown()).toEqual(["false", "true", "true"]);
    fold(/^Collapse Link section: Section 0/);
    fold(/^Expand Link section: Section 0/);
    expect(shown()).toEqual(["false", "true", "true"]);
  });

  it("saves text typed right before folding", async () => {
    const h = host();
    await open(h);
    const el = input("sections[k:s0].title");
    el.focus();
    fireEvent.change(el, { target: { value: "Typed" } });
    fold(/^Collapse Link section: Typed/);
    await waitFor(() => expect(patches(h)).toHaveLength(1), { timeout: 3000 });
    expect(JSON.stringify(patches(h)[0]!.body)).toContain("Typed");
    fold(/^Expand Link section: Typed/);
    expect(input("sections[k:s0].title").value).toBe("Typed");
  });

  it("sets the page back when a refused change in a folded item is discarded from the notice", async () => {
    const ORIGIN = "https://www.example.com";
    const h = host({
      update: () => ({ status: 422, body: { type: "about:blank", title: "Not valid", status: 422, code: "validation", reason: "fieldInvalid", detail: "x", errors: [{ pointer: "/set/sections[k:s0].title", code: "fieldInvalid", message: "No." }] } }),
    });
    keepDrawer();
    renderAt(`/admin/entries/${ID}?locale=en&mode=edit`, h.fake, { previewUrl: `${ORIGIN}/__aronia/preview?path=/#token={token}` });
    await screen.findByRole("textbox", { name: /^Heading/ });
    const iframe = await screen.findByTestId<HTMLIFrameElement>("preview-frame");
    const site = { postMessage: vi.fn() };
    Object.defineProperty(iframe, "contentWindow", { configurable: true, get: () => site });
    act(() => {
      window.dispatchEvent(new MessageEvent("message", { data: { version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", type: "aronia:ready", path: "/directory", features: ["stega", "patch", "edit"] }, origin: ORIGIN, source: site as unknown as Window }));
    });
    const el = input("sections[k:s0].title");
    fireEvent.change(el, { target: { value: "Refused" } });
    fireEvent.blur(el);
    const patched = () => site.postMessage.mock.calls.map((c) => c[0] as { type: string; value?: string }).filter((m) => m.type === "aronia:patch").map((m) => m.value);
    await waitFor(() => expect(patched()).toEqual(["Refused"]));
    await screen.findByTestId("field-refused");
    fold(/^Collapse Link section: Refused/);
    fireEvent.click(screen.getByRole("button", { name: "Discard these changes" }));
    await waitFor(() => expect(patched()).toEqual(["Refused", "Section 0"]));
  });
});

describe("a row that wasn't rendered again still shows what comes from elsewhere", () => {
  it("shows another writer's saved change when the form reads the draft again", async () => {
    const h = host();
    await open(h);
    // Type in summary: the heading row is not rendered again.
    resetRenders();
    const summary = screen.getByRole("textbox", { name: "Summary" });
    fireEvent.change(summary, { target: { value: "Mine" } });
    expect(renders.get("heading")).toBeUndefined();
    // Save it so the form isn't dirty when the periodic read runs.
    fireEvent.blur(summary);
    await waitFor(() => expect(patches(h)).toHaveLength(1));
    await waitFor(() => expect(screen.getByTestId("save-state").dataset["state"]).toBe("saved"));
    // Another writer saved a new heading.
    h.state.fields.en = { ...h.state.fields.en, heading: "Kari's heading" };
    h.state.revision++;
    await tick();
    await waitFor(() => expect(screen.getByRole("textbox", { name: "Heading" })).toHaveProperty("value", "Kari's heading"));
    expect(screen.getByRole("textbox", { name: "Summary" })).toHaveProperty("value", "Mine");
  });

  it("shows a conflict on the field it is about", async () => {
    let answer: (value: Answer) => void = () => undefined;
    const conflict: Answer = { status: 409, body: { type: "about:blank", title: "Conflict", status: 409, code: "conflict", reason: "fieldConflict", detail: "A field changed.", errors: [] } };
    const h = host({
      update: (_call, n, state) => {
        if (n > 1) return undefined;
        state.fields.en = { ...state.fields.en, heading: "Kari's heading" };
        state.revision = 9;
        return new Promise<Answer>((resolve) => (answer = resolve));
      },
    });
    const heading = await open(h);
    fireEvent.change(heading, { target: { value: "My heading" } });
    fireEvent.blur(heading);
    await waitFor(() => expect(patches(h)).toHaveLength(1));
    resetRenders();
    await act(async () => answer(conflict));
    const box = await screen.findByTestId("field-conflict");
    expect(within(box).getByText("Kari's heading")).toBeTruthy();
    expect(within(box).getByText("My heading")).toBeTruthy();
    expect(renders.get("heading")).toBeGreaterThanOrEqual(1);
    fireEvent.click(within(box).getByRole("button", { name: "Take theirs" }));
    await waitFor(() => expect(screen.queryByTestId("field-conflict")).toBeNull());
    expect(heading).toHaveProperty("value", "Kari's heading");
  });

  it("updates every row when a lease makes the form read-only, and again when it is taken back", async () => {
    const h = host({ lease: "other" });
    h.state.sys = { leases: [leaseOf(kari, "Kari Nordmann", "en")] };
    await open(h);
    const heading = screen.getByRole("textbox", { name: "Heading" });
    const label = screen.getAllByRole("textbox", { name: "Label" })[0]!;
    expect(heading).toHaveProperty("readOnly", true);
    expect(label).toHaveProperty("readOnly", true);
    const notice = await screen.findByTestId("lease-other");
    h.state.sys = {};
    fireEvent.click(within(notice).getByRole("button", { name: "Take over" }));
    await waitFor(() => expect(heading).toHaveProperty("readOnly", false));
    expect(label).toHaveProperty("readOnly", false);
    // Someone else takes it over while the person writes: the form asks about its field again and turns read-only.
    act(() => heading.focus());
    fireEvent.change(heading, { target: { value: "Mine" } });
    await waitFor(() => expect(patches(h)).toHaveLength(1), { timeout: 3000 });
    h.state.lease = "takenOver";
    act(() => {
      document.dispatchEvent(new Event("visibilitychange"));
    });
    await waitFor(() => expect(screen.getByTestId("lease-taken")).toBeTruthy());
    await waitFor(() => expect(label).toHaveProperty("readOnly", true));
    act(() => heading.blur());
    await waitFor(() => expect(heading).toHaveProperty("readOnly", true));
  });

  it("marks rows read-only when a field's permission goes and when the entry is outside the actor's limits", async () => {
    const h = host();
    const queries = testQueryClient();
    render(
      <FakeAdmin services={servicesFor(h.fake)} queries={queries}>
        <RouterProvider router={memoryRouter(`/admin/entries/${ID}?locale=en`)} />
      </FakeAdmin>,
    );
    await screen.findByRole("textbox", { name: /^Heading/ });
    expect(screen.getByRole("textbox", { name: "Summary" })).toHaveProperty("readOnly", false);
    // access.mine now says this actor can't change Summary.
    h.state.readOnlyFields = ["summary"];
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["access"] });
    });
    await waitFor(() => expect(screen.getByRole("textbox", { name: "Summary" })).toHaveProperty("readOnly", true));
    // A newer read says the actor is outside the entry's grant limits: the whole form turns read-only.
    h.state.sys = { rights: { variant: [], invariant: [] } };
    h.state.revision++;
    await tick();
    await waitFor(() => expect(screen.getByTestId("editor-outside-limits")).toBeTruthy());
    await waitFor(() => expect(screen.getByRole("textbox", { name: "Heading" })).toHaveProperty("readOnly", true));
    expect(screen.getAllByRole("textbox", { name: "Label" })[0]).toHaveProperty("readOnly", true);
  });

  it("shows a refused change and the core's warnings on rows that weren't rendered again", async () => {
    const h = host({
      update: (_call, n) => {
        if (n === 1) return { status: 422, body: { type: "about:blank", title: "Not valid", status: 422, code: "validation", reason: "fieldInvalid", detail: "A value isn't valid.", errors: [{ pointer: "/set/heading", code: "fieldInvalid", message: "At most 120 characters." }] } };
        h.state.warnings = [{ code: "fieldInvalid", path: "/fields/summary", message: "Summary is too short." }];
        return undefined;
      },
    });
    const heading = await open(h);
    fireEvent.change(heading, { target: { value: "Too long" } });
    fireEvent.blur(heading);
    const refused = await screen.findByTestId("field-refused");
    expect(within(refused).getByText("At most 120 characters.")).toBeTruthy();
    expect(heading).toHaveProperty("value", "Too long");
    fireEvent.click(within(refused).getByRole("button", { name: "Discard yours" }));
    await waitFor(() => expect(screen.queryByTestId("field-refused")).toBeNull());
    // A later save warns about Summary, which was not rendered while Heading changed.
    resetRenders();
    fireEvent.change(screen.getByRole("textbox", { name: "Heading" }), { target: { value: "Fine" } });
    expect(renders.get("summary")).toBeUndefined();
    fireEvent.blur(screen.getByRole("textbox", { name: "Heading" }));
    const summary = row("summary");
    await within(summary).findByText("Summary is too short.");
    expect(summary.classList.contains("form-field-invalid")).toBe(true);
    expect(renders.get("summary")).toBeGreaterThanOrEqual(1);
  });

  it("shows the other locale beside a memoised row in translation mode, and opens the other variant", async () => {
    const h = host();
    await open(h);
    resetRenders();
    fireEvent.change(screen.getByRole("textbox", { name: "Summary" }), { target: { value: "Mine" } });
    expect(renders.get("heading")).toBeUndefined();
    fireEvent.click(screen.getByRole("radio", { name: "Translate" }));
    await waitFor(() => expect(screen.getAllByTestId("translation-aside").length).toBeGreaterThan(0));
    const aside = document.querySelector('[data-testid="translation-aside"][data-path="heading"]') as HTMLElement;
    expect(await within(aside).findByText("Katalog")).toBeTruthy();
    expect(renders.get("heading")).toBeGreaterThanOrEqual(1);
    // Switching the entry's locale opens the other variant with its own values.
    fireEvent.click(screen.getByRole("button", { name: /^Language: English/ }));
    const menu = await screen.findByRole("menu");
    await act(async () => fireEvent.click(within(menu).getByRole("menuitem", { name: /Norwegian/ })));
    await waitFor(() => expect(screen.getByRole("textbox", { name: /^Heading/ })).toHaveProperty("value", "Katalog"));
  });

  it("shows labels in the UI language and keeps them when typing", async () => {
    const h = host();
    await open(h, `/admin/entries/${ID}?locale=en`, { browserLanguages: ["nb-NO"] });
    expect(screen.getByRole("textbox", { name: /^Overskrift/ })).toBeTruthy();
    expect(screen.getAllByRole("textbox", { name: "Etikett" }).length).toBeGreaterThan(0);
    resetRenders();
    fireEvent.change(screen.getByRole("textbox", { name: /^Overskrift/ }), { target: { value: "Katalog!" } });
    expect(renders.get("heading")).toBe(1);
    expect(screen.getAllByRole("textbox", { name: "Etikett" }).length).toBeGreaterThan(0);
  });

  it("follows the slug from the title and offers it again when the slug was edited by hand", async () => {
    const h = host();
    h.state.sys = { firstPublishedAt: null };
    await open(h);
    const heading = screen.getByRole("textbox", { name: "Heading" });
    const slug = screen.getByRole("textbox", { name: "Address name" }) as HTMLInputElement;
    // The slug follows the title while it is generated, without rendering the slug's own row for nothing.
    fireEvent.change(heading, { target: { value: "New Directory" } });
    expect(slug).toHaveProperty("value", "new-directory");
    // Typing in the slug stops it following; typing in the title then offers the title's slug again.
    fireEvent.change(slug, { target: { value: "hand-picked" } });
    fireEvent.change(heading, { target: { value: "Another Name" } });
    expect(slug).toHaveProperty("value", "hand-picked");
    await waitFor(() => expect(screen.getByRole("button", { name: "Make from the title" })).toBeTruthy());
    fireEvent.click(screen.getByRole("button", { name: "Make from the title" }));
    expect(slug).toHaveProperty("value", "another-name");
  });

  it("moves, adds and removes items from items that weren't rendered again, on the list as it is now", async () => {
    const h = host();
    await open(h);
    // Render only the first link's label; the second stays memoised.
    resetRenders();
    const labels = () => screen.getAllByRole("textbox", { name: "Label" }) as HTMLInputElement[];
    fireEvent.change(labels()[0]!, { target: { value: "First!" } });
    expect(renders.get("sections[k:s0].links[k:s0l0].label")).toBe(1);
    // Remove the second (never rendered again): it acts on its key, not a stale index.
    const firstSection = document.querySelector('[data-item-path="sections[k:s0]"]') as HTMLElement;
    fireEvent.click(within(firstSection).getByRole("button", { name: "Remove Item 2: Link 1" }));
    await waitFor(() => expect(labels()).toHaveLength(3));
    expect(labels().map((i) => i.value)).toEqual(["First!", "Link 0", "Link 1"]);
    // Add an item to the first section: it goes at the end of that list.
    fireEvent.click(within(firstSection).getByRole("button", { name: "Add an item" }));
    await waitFor(() => expect(labels()).toHaveLength(4));
    // Move the first item down: the order and the items' controls follow it.
    fireEvent.click(screen.getByRole("button", { name: "Move Item 1: First! down" }));
    await waitFor(() => expect(labels().map((i) => i.value).slice(0, 2)).toEqual(["", "First!"]));
    fireEvent.blur(screen.getByRole("textbox", { name: "Heading" }));
    await waitFor(() => expect(patches(h).flatMap((c) => (c.body as { ops?: ListOp[] }).ops ?? [])).toEqual([
      expect.objectContaining({ op: "remove", path: "sections[k:s0].links", key: "s0l1" }),
      expect.objectContaining({ op: "insert", path: "sections[k:s0].links" }),
      expect.objectContaining({ op: "move", path: "sections[k:s0].links", key: "s0l0", after: expect.any(String) }),
    ]));
  });
});
