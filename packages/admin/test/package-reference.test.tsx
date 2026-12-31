// A reference whose target type isn't in the site's model (an optional field of a content package): hidden while it has
// no value, and an ordinary row with its stored value, warning and Remove (no Choose) while it has one. It goes once
// the removal is saved, stays while the removal waits and while the form's own Undo would bring the value back, and
// works in the form, write mode, a list item, the drawer and over the page; Problems can go to it.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { accessOf, fakeHost, invalidEntry, openDrawer, renderAt, type Answer, type Call, type Json } from "./harness.js";
import { applyAsPatch, getAt, type Change } from "../src/model/patch.js";
import type { JsonObject } from "../src/model/diff.js";
import type { Elsewhere } from "../src/editor/elsewhere.js";

/** What write mode gave its texts for the `/` menu, at each render of one. */
const given = vi.hoisted(() => [] as unknown[]);
vi.mock("../src/editor/elsewhere.js", async (original) => {
  const real = await original<typeof import("../src/editor/elsewhere.js")>();
  return {
    ...real,
    useElsewhere: () => {
      const value = real.useElsewhere();
      given.push(value);
      return value;
    },
  };
});

const BASE = "/api/authoring/v1";
const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
const PAGE_ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e88";
const FILE_ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e89";
const ASSET_ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e90";
const PREVIEW = "https://www.example.com/__aronia/preview?path=/#token={token}";
const ORIGIN = "https://www.example.com";
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;

const operations = [
  "access.mine",
  "entries.find",
  "entries.get",
  "entries.search",
  "entries.update",
  "entries.validate",
  "drafts.lease",
  "preview.createToken",
  "schema.get",
  "sites.list",
  "entries.publish",
];

const storedPage: Json = { id: PAGE_ID, type: "page", sys: { title: "Thank you" } };
const storedFile: Json = { id: FILE_ID, type: "file", sys: { title: "Invoice.pdf" } };
const storedAsset: Json = { id: ASSET_ID, type: "image", sys: { title: "Splash" } };

const manifest: Json = {
  types: [
    {
      key: "form",
      name: "Form",
      label: "Form",
      kind: "entry",
      localized: false,
      titleField: "title",
      fields: [
        { key: "title", kind: "text", label: "Title", required: true },
        { key: "successPage", kind: "ref", label: "Page after sending", nullable: true, targets: [] },
        { key: "attachments", kind: "refs", label: "Attachments", default: [], targets: [] },
        { key: "hero", kind: "asset", label: "Hero", nullable: true, targets: [] },
        { key: "blocks", kind: "components", label: "Blocks", components: ["panel"], default: [] },
      ],
    },
    {
      key: "panel",
      kind: "component",
      name: "Panel",
      label: "Panel",
      titleField: "heading",
      fields: [
        { key: "heading", kind: "text", label: "Heading", required: true },
        { key: "page", kind: "ref", label: "Page", nullable: true, targets: [] },
      ],
    },
    {
      key: "document",
      name: "Document",
      label: "Document",
      kind: "entry",
      localized: false,
      writeMode: true,
      titleField: "title",
      fields: [
        { key: "title", kind: "text", label: "Title", required: true },
        { key: "successPage", kind: "ref", label: "Page after sending", nullable: true, targets: [] },
        { key: "attachments", kind: "refs", label: "Attachments", group: "Details", default: [], targets: [] },
        { key: "hero", kind: "asset", label: "Hero", nullable: true, targets: [] },
        { key: "body", kind: "richText", label: "Body", nullable: true },
      ],
    },
    {
      key: "drawerPage",
      name: "Drawer page",
      label: "Drawer page",
      kind: "page",
      localized: false,
      titleField: "title",
      route: { pattern: "/thanks" },
      fields: [
        { key: "title", kind: "text", label: "Title", required: true },
        { key: "successPage", kind: "ref", label: "Page after sending", nullable: true, targets: [] },
        { key: "blocks", kind: "components", label: "Blocks", components: ["panel"], default: [] },
      ],
    },
  ],
  objects: [],
  enums: [],
  labels: {},
};

const fullValues = (): JsonObject => ({
  title: "Survey",
  successPage: storedPage,
  attachments: [storedFile],
  hero: storedAsset,
  blocks: [
    { key: "b1", type: "panel", fields: { heading: "With a page", page: storedPage } },
    { key: "b2", type: "panel", fields: { heading: "Without a page", page: null } },
  ],
});

function entryOf(type: string, fields: JsonObject, revision: number): Json {
  return {
    id: ID,
    type,
    locale: "en",
    sys: {
      site: type === "drawerPage" ? "main" : "main",
      version: null,
      revision,
      status: "changed",
      title: typeof fields["title"] === "string" ? fields["title"] : "Survey",
      url: type === "drawerPage" ? "/thanks" : null,
      locales: ["en"],
      createdAt: "2026-11-01T08:00:00Z",
      updatedAt: "2026-11-29T09:00:00Z",
      publishedAt: "2026-11-02T08:00:00Z",
      firstPublishedAt: "2026-11-02T08:00:00Z",
      parent: null,
      leases: [],
    },
    fields,
  };
}

function host({
  type = "form",
  fields: initial = {},
  warnings = [],
  hold,
  model = manifest,
  validate,
  deleted = false,
}: {
  type?: string;
  fields?: JsonObject;
  warnings?: Json[];
  hold?: Promise<void>;
  model?: Json;
  validate?: () => Answer;
  /** The stored asset is deleted, as its entries are before a site can remove the type. */
  deleted?: boolean;
} = {}) {
  let fields: JsonObject = { title: "Survey", ...initial };
  let revision = 2;
  const fake = fakeHost(async (call) => {
    const path = pathOf(call);
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: model } };
    if (path === `${BASE}/entries/${ID}` && call.method === "GET") return { status: 200, body: entryOf(type, fields, revision) };
    if (deleted && path === `${BASE}/entries/${ASSET_ID}/events`) return { status: 200, body: { items: [{ type: "entry.deleted" }], next: null } };
    if (deleted && path === `${BASE}/entries/${ASSET_ID}`) return { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "entry", errors: [] } };
    if (path === `${BASE}/entries/${ASSET_ID}` && call.method === "GET") {
      return {
        status: 200,
        body: {
          id: ASSET_ID,
          type: "image",
          locale: "en",
          sys: { site: "main", version: null, revision: 1, status: "published", title: "Splash", url: null, locales: ["en"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: "2026-11-02T08:00:00Z", firstPublishedAt: "2026-11-02T08:00:00Z", parent: null, leases: [] },
          fields: { blob: { sha256: "abc", name: "splash.png", mediaType: "image/png", width: 640, height: 480, size: 1024, focalPoint: null } },
        },
      };
    }
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
      await hold;
      const patch = (call.body ?? {}) as { set?: { [at: string]: Json }; unset?: string[] };
      const changes: Change[] = [
        ...Object.entries(patch.set ?? {}).map(([at, value]): Change => ({ kind: "set", path: at, value, base: undefined })),
        ...(patch.unset ?? []).map((at): Change => ({ kind: "unset", path: at, value: null, base: undefined })),
      ];
      fields = applyAsPatch(fields, changes);
      revision++;
      return { status: 200, body: { entry: entryOf(type, fields, revision), warnings } };
    }
    if (path === `${BASE}/entries/${ID}/leases`) return { status: 200, body: { entry: ID, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (path === `${BASE}/entries/${ID}/leases/release`) return { status: 200, body: { released: true } };
    if (path === `${BASE}/entries/${ID}/events`) return { status: 200, body: { items: [], next: null } };
    if (path === `${BASE}/entries/${ID}/validate`) return validate ? validate() : { status: 200, body: { valid: true, problem: null, problems: [], warnings: [] } };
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
  return { fake, fields: () => fields };
}

/** Opens a field over the page, as a press on it there does. */
async function openOverPage(path: string) {
  const iframe = await screen.findByTestId<HTMLIFrameElement>("preview-frame");
  const siteWin = { postMessage: vi.fn() };
  Object.defineProperty(iframe, "contentWindow", { configurable: true, get: () => siteWin });
  await screen.findByTestId("editor-drawer-toggle");
  const say = (data: { type: string; [key: string]: unknown }) =>
    act(() => {
      if (data.type === "aronia:focus") iframe.focus();
      window.dispatchEvent(new MessageEvent("message", { data: { version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", ...data }, origin: ORIGIN, source: siteWin as unknown as Window }));
    });
  say({ type: "aronia:ready", path: "/thanks", features: ["stega", "patch", "edit", "point", "open"] });
  await waitFor(() => expect(siteWin.postMessage.mock.calls.some(([m]) => (m as { type?: string }).type === "aronia:fields")).toBe(true));
  say({ type: "aronia:focus", path, rect: { x: 100, y: 100, width: 200, height: 40 }, open: true });
  return screen.findByTestId("field-surface");
}

async function open(fake: ReturnType<typeof fakeHost>, type = "form", path?: string, preview = false) {
  renderAt(path ?? `/admin/entries/${ID}?locale=en&mode=edit`, fake, preview ? { previewUrl: PREVIEW } : {});
  await screen.findByTestId("entry-editor");
  return screen;
}

afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const rowOf = (path: string) => document.querySelector<HTMLElement>(`form.editor-form [data-path="${CSS.escape(path)}"]`);

describe("a reference whose target type isn't in the site's model", () => {
  it("is hidden in the form while empty, and shown with its stored value, warning and Remove (no Choose) when it has one", async () => {
    const warning = { code: "fieldInvalid", path: "/fields/successPage", message: "'successPage' can't have a value, since there is no type of content it can point to: remove the value" };
    const fake = host({ fields: fullValues(), warnings: [warning] });
    await open(fake.fake);
    const page = rowOf("successPage");
    expect(page).not.toBeNull();
    expect(within(page!).getByText("Thank you")).toBeTruthy();
    expect(within(page!).getByRole("button", { name: "Remove" })).toBeTruthy();
    expect(within(page!).queryByRole("button", { name: /Choose|Change/ })).toBeNull();
    const attachments = rowOf("attachments");
    expect(attachments).not.toBeNull();
    expect(within(attachments!).getByText("Invoice.pdf")).toBeTruthy();
    expect(within(attachments!).getByRole("button", { name: /Remove/ })).toBeTruthy();
    expect(within(attachments!).queryByRole("button", { name: /Add|Move up|Move down/ })).toBeNull();
    const hero = rowOf("hero");
    expect(hero).not.toBeNull();
    expect(within(hero!).getByText("Splash")).toBeTruthy();
    expect(within(hero!).getByRole("button", { name: "Remove" })).toBeTruthy();
    expect(within(hero!).queryByRole("button", { name: /Asset library|Upload|Choose|Change/ })).toBeNull();
    // Saving another field returns the core's warning on the stored reference, still shown.
    const title = screen.getByRole<HTMLInputElement>("textbox", { name: "Title" });
    title.focus();
    fireEvent.change(title, { target: { value: "Survey 2" } });
    fireEvent.blur(title);
    await waitFor(() => expect(screen.getByText(/no type of content it can point to/)).toBeTruthy());
    expect(rowOf("successPage")).not.toBeNull();
  });

  it("is hidden in the form and write mode while empty", async () => {
    const fake = host({ fields: { title: "Survey", successPage: null, attachments: [], hero: null, blocks: [] } });
    await open(fake.fake);
    expect(rowOf("successPage")).toBeNull();
    expect(rowOf("attachments")).toBeNull();
    expect(rowOf("hero")).toBeNull();
    cleanup();

    const write = host({ type: "document", fields: { title: "Survey", successPage: null, attachments: [], hero: null } });
    await open(write.fake, "document", `/admin/entries/${ID}?locale=en&mode=edit`);
    await screen.findByTestId("write-document");
    expect(rowOf("successPage")).toBeNull();
    expect(rowOf("attachments")).toBeNull();
    expect(rowOf("hero")).toBeNull();
  });

  it("stays until its removal is saved, then goes", async () => {
    let release: () => void = () => {};
    const hold = new Promise<void>((resolve) => (release = resolve));
    const site = host({ fields: fullValues(), hold });
    await open(site.fake);
    fireEvent.click(within(rowOf("successPage")!).getByRole("button", { name: "Remove" }));
    // The removal waits for the host: the row is still there (now empty) and cannot choose a new value.
    await waitFor(() => expect(within(rowOf("successPage")!).queryByText("Thank you")).toBeNull());
    expect(rowOf("successPage")).not.toBeNull();
    expect(within(rowOf("successPage")!).queryByRole("button", { name: /Choose|Change/ })).toBeNull();
    release();
    await waitFor(() => expect(rowOf("successPage")).toBeNull());
  });

  it("works in a component inside a list: an item with a value shows it, an item without one hides it", async () => {
    const site = host({ fields: fullValues() });
    await open(site.fake);
    const withPage = document.querySelector<HTMLElement>('[data-path="blocks[k:b1].page"]');
    expect(withPage).not.toBeNull();
    expect(within(withPage!).getByText("Thank you")).toBeTruthy();
    expect(within(withPage!).getByRole("button", { name: "Remove" })).toBeTruthy();
    expect(within(withPage!).queryByRole("button", { name: /Choose|Change/ })).toBeNull();
    expect(document.querySelector('[data-path="blocks[k:b2].page"]')).toBeNull();
    fireEvent.click(within(withPage!).getByRole("button", { name: "Remove" }));
    await waitFor(() => expect(document.querySelector('[data-path="blocks[k:b1].page"]')).toBeNull());
  });

  it("works in write mode: places and chips with a value show it and can remove it", async () => {
    const site = host({ type: "document", fields: { title: "Survey", successPage: storedPage, attachments: [storedFile], hero: storedAsset } });
    await open(site.fake, "document", `/admin/entries/${ID}?locale=en&mode=edit`);
    await screen.findByTestId("write-document");
    expect(rowOf("successPage")).not.toBeNull();
    expect(rowOf("hero")).not.toBeNull();
    // Attachments is grouped, so it is a chip.
    expect(screen.getByTestId("write-chip-attachments")).toBeTruthy();
    expect(within(rowOf("successPage")!).getByRole("button", { name: "Remove" })).toBeTruthy();
    expect(within(rowOf("successPage")!).queryByRole("button", { name: /Choose|Change/ })).toBeNull();
    expect(within(screen.getByTestId("write-chip-attachments")).queryByRole("button", { name: /Add/ })).toBeNull();
    // The chip's popover has the stored reference and Remove, without Add.
    fireEvent.click(screen.getByTestId("write-chip-attachments"));
    const popover = await screen.findByTestId("write-chip-popover");
    expect(within(popover).getByText("Invoice.pdf")).toBeTruthy();
    expect(within(popover).getByRole("button", { name: /Remove/ })).toBeTruthy();
    expect(within(popover).queryByRole("button", { name: /Add/ })).toBeNull();
  });

  it("works in the drawer All fields", async () => {
    const site = host({ type: "drawerPage", fields: { title: "Thanks page", successPage: storedPage } });
    await open(site.fake, "drawerPage", `/admin/entries/${ID}?locale=en&mode=edit`, true);
    await openDrawer("fields");
    const drawer = screen.getByTestId("editor-drawer");
    await waitFor(() => expect(within(drawer).getByText("Thank you")).toBeTruthy());
    const row = drawer.querySelector<HTMLElement>('[data-path="successPage"]');
    expect(row).not.toBeNull();
    expect(within(row!).getByRole("button", { name: "Remove" })).toBeTruthy();
    expect(within(row!).queryByRole("button", { name: /Choose|Change/ })).toBeNull();
  });

  it("stays over the page while the form's own Undo can bring it back, and Undo restores it", async () => {
    let release: () => void = () => {};
    const hold = new Promise<void>((resolve) => (release = resolve));
    const site = host({ type: "drawerPage", fields: { title: "Thanks page", successPage: storedPage }, hold });
    await open(site.fake, "drawerPage", `/admin/entries/${ID}?locale=en&mode=edit`, true);
    const surface = await openOverPage("successPage");
    await waitFor(() => expect(surface.textContent).toContain("Thank you"));
    const remove = within(surface).getByRole("button", { name: "Remove" });
    fireEvent.click(remove);
    // The removal is sent but not answered: the row stays.
    await waitFor(() => expect(within(surface).queryByText("Thank you")).toBeNull());
    expect(within(surface).getByRole("button", { name: "Undo changes" })).toBeTruthy();
    release();
    // Saved, the value is gone, yet Undo changes can still bring it back, so the row stays.
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(screen.getByTestId("field-surface")).toBeTruthy();
    expect(within(screen.getByTestId("field-surface")).getByRole("button", { name: "Undo changes" })).toBeTruthy();
    fireEvent.click(within(screen.getByTestId("field-surface")).getByRole("button", { name: "Undo changes" }));
    await waitFor(() => expect(within(screen.getByTestId("field-surface")).getByText("Thank you")).toBeTruthy());
  });

  it("goes from a list item once the field over the page is closed", async () => {
    const blocks = [{ key: "b1", type: "panel", fields: { heading: "With a page", page: storedPage } }];
    const site = host({ type: "drawerPage", fields: { title: "Thanks page", successPage: null, blocks } });
    await open(site.fake, "drawerPage", `/admin/entries/${ID}?locale=en&mode=edit`, true);
    const surface = await openOverPage("blocks[k:b1].page");
    fireEvent.click(await within(surface).findByRole("button", { name: "Remove" }));
    await waitFor(() => expect((getAt(site.fields(), "blocks[k:b1].page") ?? null)).toBeNull());
    expect(rowOf("blocks[k:b1].page")).not.toBeNull();
    fireEvent.click(within(surface).getByRole("button", { name: "Done" }));
    await waitFor(() => expect(screen.queryByTestId("field-surface")).toBeNull());
    await waitFor(() => expect(rowOf("blocks[k:b1].page")).toBeNull());
  });

  it("keeps write mode's layout while typing, and isn't offered in the / menu", async () => {
    const site = host({ type: "document", fields: { title: "Survey", successPage: storedPage, attachments: [storedFile], hero: storedAsset, body: null } });
    await open(site.fake, "document");
    await screen.findByTestId("write-document");
    await waitFor(() => expect(given.at(-1)).toBeTruthy());
    const first = given.at(-1);
    given.length = 0;
    const title = screen.getByRole<HTMLInputElement>("textbox", { name: "Title" });
    title.focus();
    fireEvent.change(title, { target: { value: "Survey 2" } });
    fireEvent.blur(title);
    await waitFor(() => expect(site.fields()["title"]).toBe("Survey 2"));
    // A key press in the title and its save leave the texts what they had, so none is drawn again for them.
    expect(given.every((value) => value === first)).toBe(true);
    // Removing the last reference of the group changes the layout; what is left is offered to nobody.
    fireEvent.click(within(rowOf("successPage")!).getByRole("button", { name: "Remove" }));
    await waitFor(() => expect(rowOf("successPage")).toBeNull());
    const last = given.at(-1) as Elsewhere;
    expect(last.items("body")).toEqual([]);
  });

  it("says a deleted asset can only be removed", async () => {
    const site = host({ fields: fullValues(), deleted: true });
    await open(site.fake);
    const gone = await within(rowOf("hero")!).findByTestId("asset-gone");
    expect(gone.textContent).toBe("File deleted");
    expect(within(rowOf("hero")!).getAllByRole("button").map((b) => b.textContent)).toEqual(["Remove"]);
  });

  it("lets Problems go to the targetless field that has a value", async () => {
    const validate = () => {
      const problem = {
        type: "about:blank",
        title: "Not valid",
        status: 422,
        code: "validation",
        reason: "invalidContent",
        errors: [{ pointer: "/fields/successPage", code: "fieldInvalid", message: "'successPage' can't have a value, since there is no type of content it can point to: remove the value", entry: ID, locale: "en" }],
      };
      return { ...invalidEntry(ID, problem), body: { ...(invalidEntry(ID, problem).body as JsonObject), warnings: [] } };
    };
    const site = host({ fields: fullValues(), validate });
    await open(site.fake);
    fireEvent.click(screen.getByRole("button", { name: "More actions" }));
    await act(async () => fireEvent.click(await screen.findByRole("menuitem", { name: "Check for problems" })));
    const panel = await screen.findByTestId("problems-panel");
    await within(panel).findByText(/no type of content it can point to/);
    fireEvent.click(within(panel).getByRole("button", { name: "Go to field" }));
    await waitFor(() => expect(document.querySelector('[data-path="successPage"]')?.hasAttribute("data-target")).toBe(true));
  });
});
