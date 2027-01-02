// M14-B, assets against the fake host: the media library (entries.find over the asset types in the tab's layer, its
// filters and search in the address, grid and list, cursor paging), uploads by button and by drag (each file's progress,
// the core's refusal on the file it refused), the focal point picker by keyboard (written through the form's patch),
// where used (entries.whereUsed in the form's layer, paged), and the asset picker's thumbnails and upload. The admin
// holds no rules: these check what it sends and how it shows what the host answers.
import { onlineManager } from "@tanstack/react-query";
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { accessOf, axeViolations, fakeHost, openDrawer, problem, renderAt, sizeWindow, type Answer, type Call, type Handler, type Json } from "./harness.js";
import { hasWords } from "../testing/fakeHost.js";

// The panel stands open beside the page.
beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const BASE = "/api/authoring/v1";
const CS = "0195f3b0-0000-7000-8000-00000000c502";
const IMG = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e10";
const ARTICLE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e11";
const [A1, A2, A3, A4, A9] = ["a1", "a2", "a3", "a4", "a9"].map((n) => `0195f3b0-0000-7000-8000-0000000000${n}`) as [string, string, string, string, string];
const made = (n: number) => `0195f3b0-0000-7000-8000-00000000f${String(n).padStart(3, "0")}`;
const url = (call: Call) => new URL(call.path, "https://cms.example.com");
const pathOf = (call: Call) => url(call).pathname;

const manifest: Json = {
  types: [
    {
      key: "article",
      kind: "entry",
      name: "Article",
      label: "Article",
      titleField: "heading",
      fields: [
        { key: "heading", kind: "text", label: "Heading", required: true },
        { key: "hero", kind: "asset", label: "Hero image", targets: ["image"], nullable: true },
        { key: "gallery", kind: "refs", label: "Gallery", targets: ["image"], default: [] },
      ],
    },
    {
      key: "image",
      kind: "asset",
      name: "Image",
      label: "Image",
      assetKind: "image",
      titleField: "alt",
      fields: [
        { key: "alt", kind: "text", label: "Alt text", nullable: true },
        // As the built-in Image's manifest has it: no label (the form names a file field itself).
        { key: "blob", kind: "blob", required: true },
      ],
    },
    {
      key: "document",
      kind: "asset",
      name: "Document",
      label: "Document",
      assetKind: "file",
      titleField: "title",
      fields: [
        { key: "title", kind: "text", label: "Title", nullable: true },
        { key: "blob", kind: "blob", label: "File", required: true },
      ],
    },
  ],
  objects: [],
  enums: [],
  labels: { nb: { image: "Bilde", document: "Dokument", article: "Artikkel" } },
};

const operations = [
  "access.mine",
  "schema.get",
  "sites.list",
  "entries.find",
  "entries.search",
  "entries.get",
  "entries.create",
  "entries.update",
  "entries.restore",
  "entries.whereUsed",
  "drafts.lease",
  "drafts.checkpoint",
  "uploads.create",
  "uploads.file",
  "uploads.link",
];

const file = (sha: string, name: string, mediaType: string, extra: { [key: string]: Json } = {}): Json => ({ sha256: sha, name, mediaType, size: 245_760, width: 1600, height: 1067, focalPoint: null, ...extra });

const row = (id: string, title: string | null, type: string, asset: Json, extra: { [key: string]: Json } = {}): Json => ({
  id,
  type,
  locale: null,
  title,
  status: "published",
  site: null,
  url: null,
  locales: [],
  parent: null,
  updatedAt: "2026-11-29T09:00:00Z",
  lastEdit: { by: { kind: "user", id: "kari@example.com", client: null, name: "Kari Nordmann" }, at: "2026-11-29T09:00:00Z" },
  asset,
  ...extra,
});

const libraryRows = (): Json[] => [
  row(A1, "A lake at dawn", "image", file("aa".repeat(32), "lake.jpg", "image/jpeg", { focalPoint: { x: 0.3, y: 0.6 } })),
  row(A2, null, "image", file("bb".repeat(32), "draft-photo.png", "image/png"), { status: "unpublished" }),
  row(A3, "Annual report", "document", file("cc".repeat(32), "report.pdf", "application/pdf", { width: null, height: null })),
];

const created = (id: string, type: string, title: string | null): Json => ({
  entry: { id, type, locale: null, sys: { site: null, version: null, revision: 1, status: "unpublished", title, url: null, createdAt: "2026-11-29T10:00:00Z", updatedAt: "2026-11-29T10:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null }, fields: {} },
  target: { kind: "shared" },
  draft: null,
  changes: [],
  sideEffects: [],
  warnings: [],
  links: { preview: null, admin: null, live: null },
  undo: null,
  unchanged: false,
  dryRun: false,
});

const stored = (name: string, mediaType: string, sha: string): Json => ({ blob: { sha256: sha, size: 2048, mediaType, width: 800, height: 600, duration: null, name, createdAt: "2026-11-29T10:00:00Z" }, created: true });

function host(extra: Handler = () => undefined) {
  let count = 0;
  return fakeHost(async (call) => {
    const answer = await extra(call);
    if (answer) return answer;
    const path = pathOf(call);
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === `${BASE}/entries` && call.method === "GET") return { status: 200, body: { items: libraryRows(), next: null } };
    if (path === `${BASE}/entries` && call.method === "POST") {
      const body = call.body as { type: string; fields: { blob: { name: string } } };
      return { status: 201, body: created(made(++count), body.type, null) };
    }
    if (path.startsWith(`${BASE}/uploads/`) && path.endsWith("/file")) return { status: 200, body: "image" };
    if (path.startsWith(`${BASE}/uploads/`) && path.endsWith("/link")) {
      const sha = path.split("/")[5] ?? "";
      return { status: 200, body: { url: `${BASE}/uploads/${sha}/content?access=4102444800~test`, expiresAt: "2100-01-01T00:00:00Z" } };
    }
    return undefined;
  });
}

const finds = (h: ReturnType<typeof fakeHost>) => h.calls.filter((c) => pathOf(c) === `${BASE}/entries` && c.method === "GET");

async function openLibrary(h: ReturnType<typeof fakeHost>, path = "/admin/assets", languages?: string[]) {
  renderAt(path, h, languages ? { browserLanguages: languages } : {});
  return await screen.findByTestId("asset-grid");
}

describe("the media library", () => {
  it("is a section of its own, a grid of the asset types' entries in the tab's layer with thumbnails, status and facts", async () => {
    const h = host();
    const grid = await openLibrary(h);
    // The filters have the place of the site's pages, which are a press away.
    fireEvent.click(await screen.findByRole("button", { name: "Site pages" }));
    const nav = await screen.findByTestId("also-on-site");
    expect(within(nav).getByRole("link", { name: "Media" }).getAttribute("aria-current")).toBe("page");
    const find = url(finds(h)[0]!).searchParams;
    expect(find.getAll("type")).toEqual(["image", "document"]);
    expect(find.get("sort")).toBe("-updatedAt");
    expect(find.get("limit")).toBe("48");
    const cards = within(grid).getAllByTestId("asset-card");
    expect(cards.map((c) => c.querySelector(".asset-card-title")?.textContent)).toEqual(["A lake at dawn", "draft-photo.png", "Annual report"]);
    // An unpublished asset says so; a file that isn't an image shows its kind and extension.
    expect(within(cards[1]!).getByText("Not published")).toBeTruthy();
    expect(cards[2]!.querySelector(".asset-card-type")?.textContent).toBe("PDF");
    expect(cards[0]!.querySelector(".asset-card-type")?.textContent).toBe("JPEG");
    expect(within(cards[0]!).getByText(/1,600 × 1,067/)).toBeTruthy();
    expect(cards[0]!.getAttribute("href")).toBe(`/admin/entries/${A1}`);
    // Thumbnails come through the Authoring API (drafts' files too), cropped at the focal point.
    await waitFor(() => expect(h.calls.filter((c) => pathOf(c).endsWith("/file")).map((c) => url(c).searchParams.get("w"))).toEqual(["384", "384"]));
    await waitFor(() => expect(cards[0]!.querySelector("img")).toBeTruthy());
    const thumb = cards[0]!.querySelector<HTMLElement>(".asset-thumb")!;
    expect(thumb.style.getPropertyValue("--fx")).toBe("30%");
    expect(thumb.style.getPropertyValue("--fy")).toBe("60%");
    expect(await axeViolations()).toEqual([]);
  });

  it("shows a PDF by the picture the host makes of it, from its top, where the host makes them", async () => {
    const h = host();
    renderAt("/admin/assets", h, { thumbnails: ["application/pdf"] });
    const cards = within(await screen.findByTestId("asset-grid")).getAllByTestId("asset-card");
    const pdf = cards[2]!.querySelector<HTMLElement>(".asset-thumb")!;
    await waitFor(() => expect(pdf.querySelector("img")).toBeTruthy());
    expect(h.calls.some((c) => pathOf(c) === `${BASE}/uploads/${"cc".repeat(32)}/file` && url(c).searchParams.get("w") === "384")).toBe(true);
    expect(pdf.style.getPropertyValue("--fy")).toBe("0%");
    expect(pdf.querySelector(".asset-thumb-kind")).toBeTruthy();
    expect(cards[0]!.querySelector(".asset-thumb-kind")).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  it("keeps the icon of a file the host can't make a picture of", async () => {
    const h = host((call) => (pathOf(call) === `${BASE}/uploads/${"cc".repeat(32)}/file` ? problem(400, "usage", "badTransform", "There is no thumbnail of this application/pdf file.", "Serve the file itself.") : undefined));
    renderAt("/admin/assets", h, { thumbnails: ["application/pdf"] });
    const cards = within(await screen.findByTestId("asset-grid")).getAllByTestId("asset-card");
    await waitFor(() => expect(cards[2]!.querySelector(".asset-thumb-ext")?.textContent).toBe("PDF"));
    expect(cards[2]!.querySelector("img")).toBeNull();
  });

  it("filters and searches through the address, and lists in a table", async () => {
    const h = host();
    await openLibrary(h, "/admin/assets?media=image&status=draft&mine=1");
    const find = url(finds(h)[0]!).searchParams;
    expect(find.get("mediaType")).toBe("image/*");
    expect(find.get("status")).toBe("draft");
    expect(find.get("editedBy")).toBe("me");
    fireEvent.change(screen.getByRole("searchbox", { name: "Search media" }), { target: { value: " lake " } });
    await waitFor(() => expect(finds(h).some((c) => url(c).searchParams.get("q") === "lake")).toBe(true), { timeout: 2000 });
    fireEvent.click(screen.getByRole("radio", { name: "List" }));
    const table = await screen.findByTestId("asset-table");
    expect(within(table).getByRole("columnheader", { name: "Dimensions" })).toBeTruthy();
    expect(within(table).getByText("report.pdf")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });

  it("asks for deleted assets with the deleted filter and offers Restore", async () => {
    const h = host((call) =>
      pathOf(call) === `${BASE}/entries` && url(call).searchParams.get("deleted") === "true"
        ? { status: 200, body: { items: [row(A9, "Old banner", "image", file("dd".repeat(32), "banner.jpg", "image/jpeg"), { deleted: true, status: "unpublished" })], next: null } }
        : undefined,
    );
    await openLibrary(h, "/admin/assets?deleted=1");
    const card = await screen.findByText("Old banner");
    const cell = card.closest<HTMLElement>("[data-testid=asset-card]")!;
    expect(cell.tagName).toBe("DIV");
    expect(within(cell).getByRole("button", { name: "Restore" })).toBeTruthy();
  });

  it("pages with the cursor", async () => {
    const h = host((call) => {
      if (pathOf(call) !== `${BASE}/entries`) return undefined;
      const cursor = url(call).searchParams.get("cursor");
      if (cursor === "next-1") return { status: 200, body: { items: [row(A4, "A fourth", "image", file("ee".repeat(32), "four.jpg", "image/jpeg"))], next: null } };
      return { status: 200, body: { items: libraryRows(), next: "next-1" } };
    });
    const grid = await openLibrary(h);
    fireEvent.click(screen.getByRole("button", { name: "Show more" }));
    await waitFor(() => expect(within(grid).getAllByTestId("asset-card")).toHaveLength(4));
    expect(screen.queryByRole("button", { name: "Show more" })).toBeNull();
  });

  it("works in the changeset the tab works in", async () => {
    sessionStorage.setItem("aronia:working-in", CS);
    const h = host((call) => (pathOf(call) === `${BASE}/changesets/${CS}` ? { status: 200, body: { id: CS, title: "Spring", state: "open", kind: "named" } } : undefined));
    await openLibrary(h);
    expect(url(finds(h)[0]!).searchParams.get("changeset")).toBe(CS);
    expect(screen.getByText(/Media in the active request/)).toBeTruthy();
  });

  it("speaks Norwegian", async () => {
    const h = host();
    await openLibrary(h, "/admin/assets", ["nb-NO"]);
    expect(screen.getByRole("heading", { level: 1, name: "Filer" })).toBeTruthy();
    fireEvent.click(document.querySelector(".list-panel-back")!);
    expect(within(await screen.findByTestId("also-on-site")).getByRole("link", { name: "Filer" })).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });
});

describe("uploads", () => {
  /** A host whose uploads of `refuse` are refused as too large, and the rest stored. */
  function uploadHost(refuse: string, hold?: Promise<void>) {
    return host(async (call) => {
      if (pathOf(call) !== `${BASE}/uploads` || call.method !== "POST") return undefined;
      if (hold) await hold;
      if (call.file === refuse) return problem(413, "payload_too_large", "uploadTooLarge", "The file is larger than the host takes (25 MB).", "Make it smaller and upload it again.");
      return { status: 201, body: stored(call.file!, call.file!.endsWith(".pdf") ? "application/pdf" : "image/jpeg", "ff".repeat(32)) };
    });
  }

  it("uploads several files from the button, each into an asset of the type that fits, and shows a refusal on its file", async () => {
    let release = () => {};
    const hold = new Promise<void>((resolve) => (release = resolve));
    const h = uploadHost("huge.jpg", hold);
    await openLibrary(h);
    const files = [new File(["x"], "beach.jpg", { type: "image/jpeg" }), new File(["y"], "huge.jpg", { type: "image/jpeg" }), new File(["z"], "terms.pdf", { type: "application/pdf" })];
    fireEvent.change(screen.getByTestId("asset-file-input"), { target: { files } });
    const list = await screen.findByTestId("upload-list");
    // While they upload, each shows its progress.
    expect(within(list).getAllByRole("progressbar")).toHaveLength(3);
    expect(screen.getByTestId("upload-announcer").textContent).toBe("Uploading 3 files.");
    expect(await axeViolations()).toEqual([]);
    await act(async () => release());
    await waitFor(() => expect(within(list).getByText("2 of 3 files uploaded, 1 refused")).toBeTruthy());
    const items = within(list).getAllByTestId("upload-item");
    const refused = items.find((i) => i.dataset["state"] === "refused")!;
    expect(refused.textContent).toContain("huge.jpg");
    expect(refused.textContent).toContain("The file is larger than the host takes (25 MB).");
    expect(refused.textContent).toContain("Make it smaller and upload it again.");
    const creates = h.calls.filter((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST").map((c) => c.body as { type: string; target: string; fields: Json });
    expect(creates.map((c) => c.type).sort()).toEqual(["document", "image"]);
    expect(creates.find((c) => c.type === "image")).toEqual({ type: "image", locale: null, target: "shared", fields: { blob: { sha256: "ff".repeat(32), name: "beach.jpg" } } });
    expect(within(list).getAllByRole("link", { name: "Open" })).toHaveLength(2);
    // The library reads again with the new assets.
    await waitFor(() => expect(finds(h).length).toBeGreaterThan(1));
    expect(await axeViolations()).toEqual([]);
  });

  it("uploads files dropped on the page", async () => {
    const h = uploadHost("none");
    await openLibrary(h);
    const library = screen.getByTestId("asset-library");
    const dropped = [new File(["x"], "dropped.jpg", { type: "image/jpeg" })];
    const dataTransfer = { types: ["Files"], files: dropped, dropEffect: "none" };
    fireEvent.dragEnter(library, { dataTransfer });
    expect(await screen.findByText("Drop files to upload")).toBeTruthy();
    fireEvent.drop(library, { dataTransfer });
    expect(screen.queryByText("Drop files to upload")).toBeNull();
    await waitFor(() => expect(h.calls.find((c) => pathOf(c) === `${BASE}/uploads`)?.file).toBe("dropped.jpg"));
    await waitFor(() => expect(screen.getByTestId("upload-announcer").textContent).toBe("Uploaded dropped.jpg."));
  });

  it("cancels a file, or all of them, and makes no asset for a cancelled file even when its upload answers after", async () => {
    let release = () => {};
    const hold = new Promise<void>((resolve) => (release = resolve));
    const h = uploadHost("none", hold);
    await openLibrary(h);
    const names = ["one.jpg", "two.jpg", "three.jpg", "four.jpg"];
    fireEvent.change(screen.getByTestId("asset-file-input"), { target: { files: names.map((n) => new File(["x"], n, { type: "image/jpeg" })) } });
    const list = await screen.findByTestId("upload-list");
    // Three upload at once; the fourth waits. Each has its Cancel.
    await waitFor(() => expect(h.calls.filter((c) => pathOf(c) === `${BASE}/uploads`)).toHaveLength(3));
    expect(within(list).getAllByTestId("upload-cancel")).toHaveLength(4);
    fireEvent.click(within(list).getByRole("button", { name: "Cancel upload of one.jpg" }));
    const stateOf = (name: string) => within(list).getAllByTestId("upload-item").find((i) => i.textContent?.includes(name))!.dataset["state"];
    expect(stateOf("one.jpg")).toBe("cancelled");
    expect(screen.getByTestId("upload-announcer").textContent).toBe("Canceled 1 upload.");
    fireEvent.click(within(list).getByTestId("upload-cancel-all"));
    expect(names.map(stateOf)).toEqual(["cancelled", "cancelled", "cancelled", "cancelled"]);
    expect(within(list).queryByTestId("upload-cancel-all")).toBeNull();
    expect(within(list).getAllByText("Canceled")).toHaveLength(4);
    expect(await axeViolations()).toEqual([]);
    // The host answers the uploads it had (the fake doesn't stop on an abort): still no asset, and the fourth never went.
    await act(async () => release());
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(h.calls.filter((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")).toEqual([]);
    expect(h.calls.filter((c) => pathOf(c) === `${BASE}/uploads`).map((c) => c.file)).not.toContain("four.jpg");
    fireEvent.click(within(list).getByRole("button", { name: "Clear list" }));
    expect(screen.queryByTestId("upload-list")).toBeNull();
  });

  it("asks before leaving the library while files upload, and leaving cancels them", async () => {
    let release = () => {};
    const hold = new Promise<void>((resolve) => (release = resolve));
    const h = uploadHost("none", hold);
    await openLibrary(h);
    fireEvent.change(screen.getByTestId("asset-file-input"), { target: { files: [new File(["x"], "slow.jpg", { type: "image/jpeg" })] } });
    await waitFor(() => expect(h.calls.some((c) => pathOf(c) === `${BASE}/uploads`)).toBe(true));
    fireEvent.click(screen.getByRole("tab", { name: "Today" }));
    const all = await screen.findByRole("link", { name: "All requests" });
    fireEvent.click(all);
    const dialog = await screen.findByTestId("upload-leave-dialog");
    expect(within(dialog).getByText("Uploads in progress")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("upload-leave-stay"));
    await waitFor(() => expect(screen.queryByTestId("upload-leave-dialog")).toBeNull());
    expect(screen.getByTestId("asset-library")).toBeTruthy();
    fireEvent.click(all);
    fireEvent.click(within(await screen.findByTestId("upload-leave-dialog")).getByTestId("upload-leave-go"));
    await waitFor(() => expect(screen.queryByTestId("asset-library")).toBeNull());
    await act(async () => release());
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(h.calls.filter((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")).toEqual([]);
  });

  it("ignores a drag that carries no files", async () => {
    const h = uploadHost("none");
    await openLibrary(h);
    fireEvent.dragEnter(screen.getByTestId("asset-library"), { dataTransfer: { types: ["text/plain"], files: [] } });
    expect(screen.queryByText("Drop files to upload")).toBeNull();
  });
});

const kari = { kind: "user", id: "kari@example.com", client: null };

function imageEntry(fields: { [key: string]: Json }, revision: number): Json {
  return {
    id: IMG,
    type: "image",
    locale: null,
    sys: {
      site: null,
      version: 1,
      revision,
      status: "published",
      title: typeof fields["alt"] === "string" ? fields["alt"] : null,
      url: null,
      locales: [],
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

const use = (from: string, title: string, path: string, extra: { [key: string]: Json } = {}): Json => ({
  from: { id: from, type: "article", sys: { title, url: null } },
  to: { id: IMG, type: "image", sys: { title: "A lake at dawn", url: null } },
  locale: null,
  path,
  kind: "asset",
  required: false,
  published: true,
  draft: false,
  changeset: null,
  summary: row(from, title, "article", null, { status: "changed", url: null }),
  ...extra,
});

function editorHost(more: Handler = () => undefined) {
  let fields: { [key: string]: Json } = { alt: "A lake at dawn", blob: { sha256: "aa".repeat(32), name: "lake.jpg", mediaType: "image/jpeg", size: 245_760, width: 1600, height: 1067, focalPoint: null } };
  let revision = 2;
  return host(async (call) => {
    const answer = await more(call);
    if (answer) return answer;
    const path = pathOf(call);
    if (path === `${BASE}/entries/${IMG}` && call.method === "GET") return { status: 200, body: imageEntry(fields, revision) };
    if (path === `${BASE}/entries/${IMG}` && call.method === "PATCH") {
      const body = call.body as { set?: { [key: string]: Json } };
      fields = { ...fields, ...(body.set ?? {}) };
      revision++;
      return { status: 200, body: { entry: imageEntry(fields, revision), warnings: [] } };
    }
    if (path === `${BASE}/entries/${IMG}/leases`) return { status: 200, body: { entry: IMG, locale: null, changeset: null, held: true, lease: { locale: null, layer: null, actor: kari, name: "Ola", since: "2026-11-29T09:58:00Z", expiresAt: "2026-11-29T10:03:00Z" }, takenOver: false, renewAfter: 30 } };
    if (path === `${BASE}/entries/${IMG}/leases/release`) return { status: 200, body: { released: true } };
    if (path === `${BASE}/entries/${IMG}/events`) return { status: 200, body: { items: [], next: null } };
    if (path === `${BASE}/entries/${IMG}/references`) {
      const cursor = url(call).searchParams.get("cursor");
      if (cursor === "w-2") return { status: 200, body: { items: [use("x3", "Autumn walks", "hero")], next: null } };
      return { status: 200, body: { items: [use(ARTICLE, "Lakes of the north", "hero"), use(ARTICLE, "Lakes of the north", "gallery[k2]"), use("x2", "Spring hikes", "gallery[k1]")], next: "w-2" } };
    }
    return undefined;
  });
}

describe("an asset's form", () => {
  it("shows the image large and moves its focal point with the keyboard, written through the form's patch", async () => {
    const h = editorHost();
    renderAt(`/admin/entries/${IMG}`, h);
    const marker = await screen.findByRole("slider", { name: "Focal point" });
    expect(marker.getAttribute("aria-valuetext")).toBe("Center (default)");
    expect(screen.getByTestId("focal-text").textContent).toBe("Not set (crops center on the image).");
    expect(screen.getByTestId("blob-facts").textContent).toBe("image/jpeg · 1,600 × 1,067 · 240 KB");
    // The file field is labelled File, never by its key.
    expect(screen.getAllByText("File", { exact: true }).length).toBeGreaterThan(0);
    expect(screen.queryByText("Blob", { exact: true })).toBeNull();
    // The large preview is a bigger rendering, through the Authoring API.
    expect(h.calls.some((c) => pathOf(c).endsWith("/file") && url(c).searchParams.get("w") === "1080")).toBe(true);
    act(() => marker.focus());
    fireEvent.keyDown(marker, { key: "ArrowRight", shiftKey: true });
    await waitFor(() => expect(screen.getByTestId("focal-text").textContent).toBe("Focal point: 60% from left, 50% from top."));
    fireEvent.keyDown(screen.getByRole("slider", { name: "Focal point" }), { key: "ArrowUp" });
    await waitFor(() => expect(screen.getByRole("slider", { name: "Focal point" }).getAttribute("aria-valuetext")).toBe("60% from left, 49% from top"));
    fireEvent.blur(screen.getByRole("slider", { name: "Focal point" }));
    await waitFor(() => expect(h.calls.some((c) => c.method === "PATCH")).toBe(true));
    const patches = h.calls.filter((c) => c.method === "PATCH").map((c) => c.body as { set?: { [key: string]: Json } });
    expect(patches.at(-1)!.set!["blob"]).toEqual({ sha256: "aa".repeat(32), name: "lake.jpg", focalPoint: { x: 0.6, y: 0.49 } });
    const frame = screen.getByTestId("focal-frame");
    expect(frame.style.getPropertyValue("--fx")).toBe("60%");
    // Home puts it back in the centre; Clear removes it.
    fireEvent.keyDown(screen.getByRole("slider", { name: "Focal point" }), { key: "Home" });
    await waitFor(() => expect(screen.getByTestId("focal-text").textContent).toBe("Focal point: 50% from left, 50% from top."));
    fireEvent.click(screen.getByRole("button", { name: "Reset to center" }));
    await waitFor(() => expect(screen.getByTestId("focal-text").textContent).toBe("Not set (crops center on the image)."));
    expect(await axeViolations()).toEqual([]);
  });

  it("shows a video's file with the media player on the stage, while images keep the focal point picker", async () => {
    const video = { sha256: "ab".repeat(32), name: "reading-room.webm", mediaType: "video/webm", size: 4_000_000, width: 1280, height: 720, focalPoint: null };
    const h = editorHost((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/entries/${IMG}` && call.method === "GET") return { status: 200, body: imageEntry({ alt: "Reading room tour", blob: video }, 2) };
      return undefined;
    });
    renderAt(`/admin/entries/${IMG}`, h);
    const player = await screen.findByTestId("media-player-video");
    expect(screen.getByTestId("editor-stage").contains(player)).toBe(true);
    expect(player.getAttribute("aria-label")).toBe("Reading room tour");
    expect(screen.queryByRole("slider", { name: "Part to keep in view" })).toBeNull();
    await waitFor(() => expect(h.calls.some((c) => pathOf(c) === `${BASE}/uploads/${video.sha256}/link`)).toBe(true));
  });

  it("has the file on the stage and its fields open in the drawer", async () => {
    renderAt(`/admin/entries/${IMG}`, editorHost());
    const marker = await screen.findByRole("slider", { name: "Focal point" });
    expect(screen.getByTestId("editor-stage").contains(marker)).toBe(true);
    const drawer = screen.getByTestId("editor-drawer");
    await waitFor(() => expect(within(drawer).getByRole("textbox", { name: "Alt text" })).toBeTruthy());
    expect(within(drawer).getByRole("button", { name: "Replace…" })).toBeTruthy();
    expect(within(drawer).getByTestId("blob-facts")).toBeTruthy();
  });

  it("updates the image's alt text as the title is typed, through the memoised blob row", async () => {
    const h = editorHost();
    renderAt(`/admin/entries/${IMG}`, h);
    await screen.findByRole("slider", { name: "Focal point" });
    fireEvent.change(screen.getByRole("textbox", { name: "Alt text" }), { target: { value: "A lake at dusk" } });
    await waitFor(() => expect(document.querySelector(".focal-frame img")?.getAttribute("alt")).toBe("A lake at dusk"));
  });

  it("lists where it is used in the form's layer, each entry once with its fields, and pages with Show more", async () => {
    const h = editorHost();
    renderAt(`/admin/entries/${IMG}`, h);
    // Where used is on the drawer's Details tab.
    await screen.findByRole("textbox", { name: "Alt text" });
    await openDrawer("details");
    const panel = await screen.findByTestId("where-used");
    await within(panel).findByText("Lakes of the north");
    const call = h.calls.find((c) => pathOf(c) === `${BASE}/entries/${IMG}/references`)!;
    expect(url(call).searchParams.get("limit")).toBe("20");
    expect(url(call).searchParams.get("changeset")).toBeNull();
    const items = within(panel).getAllByRole("listitem");
    expect(items).toHaveLength(2);
    expect(items[0]!.textContent).toContain("In Hero image and Gallery");
    expect(within(items[0]!).getByRole("link", { name: "Lakes of the north" }).getAttribute("href")).toBe(`/admin/entries/${ARTICLE}`);
    expect(within(items[0]!).getByText("Changed")).toBeTruthy();
    fireEvent.click(within(panel).getByRole("button", { name: "Show more" }));
    await within(panel).findByText("Autumn walks");
    expect(url(h.calls.filter((c) => pathOf(c) === `${BASE}/entries/${IMG}/references`).at(-1)!).searchParams.get("cursor")).toBe("w-2");
    expect(within(panel).queryByRole("button", { name: "Show more" })).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  it("shows each entry as its row in the site's default locale for an asset without locales, else its invariant one, its fields from every row", async () => {
    // The core answers a row per referring part's locale, an entry's invariant row first.
    const inLocale = (id: string, locale: string | null, title: string, field: string, address: string): Json =>
      use(id, title, field, { locale, summary: row(id, title, "article", null, { locale, status: "published", url: address }) });
    const OTHER = "01980000-0000-7000-8000-0000000000f7";
    const h = editorHost((call) => {
      if (pathOf(call) === `${BASE}/entries/${IMG}/references`)
        return {
          status: 200,
          body: {
            items: [
              inLocale(ARTICLE, null, "Lakes", "hero", "/lakes"),
              inLocale(ARTICLE, "en", "Lakes of the north", "gallery[k2]", "/en/lakes"),
              inLocale(OTHER, null, "Walks", "hero", "/walks"),
              inLocale(OTHER, "nb", "Turer", "gallery[k2]", "/nb/turer"),
            ],
            next: null,
          },
        };
      return undefined;
    });
    renderAt(`/admin/entries/${IMG}`, h);
    await screen.findByRole("textbox", { name: "Alt text" });
    await openDrawer("details");
    const panel = await screen.findByTestId("where-used");
    const link = await within(panel).findByRole("link", { name: "Lakes of the north" });
    expect(link.getAttribute("href")).toBe(`/admin/entries/${ARTICLE}?locale=en`);
    const items = within(panel).getAllByRole("listitem");
    expect(items).toHaveLength(2);
    expect(items[0]!.textContent).toContain("/en/lakes");
    expect(items[0]!.textContent).toContain("In Hero image and Gallery");
    expect(items[1]!.textContent).toContain("/walks");
  });

  it("shows each entry as its row in the form's locale for a localized asset, not its invariant or first row", async () => {
    // A localized asset type, its form in nb; the core's order: the invariant row, then `en`, then `nb`.
    const localized = {
      ...(manifest as { [key: string]: Json }),
      types: [
        ...((manifest as { types: Json[] }).types),
        { key: "poster", kind: "asset", name: "Poster", label: "Poster", assetKind: "image", localized: true, titleField: "alt", fields: [{ key: "alt", kind: "text", label: "Alt text", nullable: true, localized: true }, { key: "blob", kind: "blob", required: true }] },
      ],
    };
    const inLocale = (locale: string | null, title: string, field: string, address: string): Json =>
      use(ARTICLE, title, field, { locale, summary: row(ARTICLE, title, "article", null, { locale, status: "published", url: address }) });
    const h = editorHost((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: localized } };
      if (path === `${BASE}/entries/${IMG}` && call.method === "GET") {
        const entry = imageEntry({ alt: "Innsjø ved daggry", blob: file("aa".repeat(32), "lake.jpg", "image/jpeg") }, 2) as { [key: string]: Json };
        return { status: 200, body: { ...entry, type: "poster", locale: "nb", sys: { ...(entry["sys"] as { [key: string]: Json }), locales: ["en", "nb"] } } };
      }
      if (path === `${BASE}/entries/${IMG}/references`)
        return {
          status: 200,
          body: { items: [inLocale(null, "Lakes", "hero", "/lakes"), inLocale("en", "Lakes of the north", "gallery[k2]", "/en/lakes"), inLocale("nb", "Innsjøer i nord", "gallery[k2]", "/nb/innsjoer")], next: null },
        };
      return undefined;
    });
    renderAt(`/admin/entries/${IMG}?locale=nb`, h);
    await screen.findByRole("textbox", { name: "Alt text" });
    await openDrawer("details");
    const panel = await screen.findByTestId("where-used");
    const link = await within(panel).findByRole("link", { name: "Innsjøer i nord" });
    expect(link.getAttribute("href")).toBe(`/admin/entries/${ARTICLE}?locale=nb`);
    const items = within(panel).getAllByRole("listitem");
    expect(items).toHaveLength(1);
    expect(items[0]!.textContent).toContain("/nb/innsjoer");
    expect(items[0]!.textContent).toContain("In Hero image and Gallery");
  });

  it("asks for where it is used in the changeset the tab works in", async () => {
    sessionStorage.setItem("aronia:working-in", CS);
    const h = editorHost((call) => {
      if (pathOf(call) === `${BASE}/changesets/${CS}`) return { status: 200, body: { id: CS, title: "Spring", state: "open", kind: "named" } };
      if (pathOf(call) === `${BASE}/entries/${IMG}/references`) return { status: 200, body: { items: [], next: null } };
      return undefined;
    });
    renderAt(`/admin/entries/${IMG}?changeset=${CS}`, h);
    const panel = await screen.findByTestId("where-used");
    await within(panel).findByText("Not used in published content or this request.");
    expect(url(h.calls.find((c) => pathOf(c) === `${BASE}/entries/${IMG}/references`)!).searchParams.get("changeset")).toBe(CS);
  });
});

function articleEntry(fields: { [key: string]: Json } = { heading: "Lakes", hero: null, gallery: [] }, revision = 1): Json {
  return {
    id: ARTICLE,
    type: "article",
    locale: null,
    sys: { site: null, version: null, revision, status: "unpublished", title: "Lakes", url: null, locales: [], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] },
    fields,
  };
}

function pickerHost(more: Handler = () => undefined) {
  const base = pickerBase();
  return host(async (call): Promise<Answer> => (await more(call)) ?? (await base(call)));
}

/** An article's editor, with an image field and a gallery. */
function pickerBase(): Handler {
  let fields: { [key: string]: Json } = { heading: "Lakes", hero: null, gallery: [] };
  let revision = 1;
  return async (call): Promise<Answer> => {
    const path = pathOf(call);
    if (path === `${BASE}/entries/${ARTICLE}` && call.method === "GET") return { status: 200, body: articleEntry(fields, revision) };
    if (path === `${BASE}/entries/${ARTICLE}` && call.method === "PATCH") {
      fields = { ...fields, ...((call.body as { set?: { [key: string]: Json } }).set ?? {}) };
      return { status: 200, body: { entry: articleEntry(fields, ++revision), warnings: [] } };
    }
    if (path === `${BASE}/entries/${ARTICLE}/leases`) return { status: 200, body: { entry: ARTICLE, locale: null, changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (path === `${BASE}/entries/${ARTICLE}/leases/release`) return { status: 200, body: { released: true } };
    if (path === `${BASE}/entries/${ARTICLE}/events`) return { status: 200, body: { items: [], next: null } };
    return undefined;
  };
}

describe("the asset picker", () => {
  it("is the library over the editor: an asset is chosen, then used, and the form behind it stays", async () => {
    const h = pickerHost();
    renderAt(`/admin/entries/${ARTICLE}`, h);
    const field = (await screen.findByText("Hero image")).closest<HTMLElement>("[data-path]")!;
    fireEvent.click(within(field).getByRole("button", { name: "Choose from Media…" }));
    const picker = await screen.findByTestId("entry-picker");
    const grid = await within(picker).findByTestId("asset-grid");
    const find = url(finds(h).at(-1)!).searchParams;
    expect(find.getAll("type")).toEqual(["image"]);
    const tiles = within(grid).getAllByRole("button");
    expect(tiles.map((b) => b.querySelector(".asset-card-title")?.textContent)).toEqual(["A lake at dawn", "draft-photo.png", "Annual report"]);
    expect(within(picker).getByTestId("asset-upload")).toBeTruthy();
    expect(within(picker).queryByTestId("picker-create")).toBeNull();
    expect(await axeViolations()).toEqual([]);
    // The bar says what is chosen; another choice takes its place, and nothing is written yet.
    const useIt = within(picker).getByTestId("picker-use");
    expect(useIt.textContent).toBe("Use image");
    expect(useIt.hasAttribute("disabled")).toBe(true);
    fireEvent.click(tiles[1]!);
    fireEvent.click(tiles[0]!);
    expect(tiles.map((b) => b.getAttribute("aria-pressed"))).toEqual(["true", "false", "false"]);
    expect(within(picker).getByTestId("picker-chosen").textContent).toBe("A lake at dawn");
    expect(field.isConnected).toBe(true);
    expect(h.calls.some((c) => c.method === "PATCH")).toBe(false);
    fireEvent.click(useIt);
    await waitFor(() => expect(screen.queryByTestId("entry-picker")).toBeNull());
    await waitFor(() => expect(field.querySelector(".ref-title")?.textContent).toBe("A lake at dawn"));
  });

  it("searches and filters beside the pictures, leaves the page's address and closes without a change", async () => {
    const h = pickerHost();
    renderAt(`/admin/entries/${ARTICLE}`, h);
    const field = (await screen.findByText("Hero image")).closest<HTMLElement>("[data-path]")!;
    const opener = within(field).getByRole("button", { name: "Choose from Media…" });
    act(() => opener.focus());
    fireEvent.click(opener);
    const picker = await screen.findByTestId("entry-picker");
    const search = await within(picker).findByRole("searchbox", { name: "Search media" });
    await waitFor(() => expect(document.activeElement).toBe(search));
    // Only pictures fit the field, and a deleted one can't be chosen: neither is asked about.
    expect(within(picker).queryByRole("radio", { name: "Images" })).toBeNull();
    expect(within(picker).queryByText("Site pages")).toBeNull();
    const address = window.location.href;
    fireEvent.change(search, { target: { value: "lake" } });
    await waitFor(() => expect(finds(h).some((c) => url(c).searchParams.get("q") === "lake")).toBe(true));
    expect(window.location.href).toBe(address);
    fireEvent.keyDown(search, { key: "Escape" });
    await waitFor(() => expect(screen.queryByTestId("entry-picker")).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(opener));
    expect(h.calls.some((c) => c.method === "PATCH")).toBe(false);
  });

  it("drops a pending search when Clear filters on the empty picker list is pressed at once", async () => {
    const h = pickerHost((call) =>
      pathOf(call) === `${BASE}/entries` && call.method === "GET" && url(call).searchParams.get("editedBy") === "me"
        ? { status: 200, body: { items: [], next: null } }
        : undefined,
    );
    renderAt(`/admin/entries/${ARTICLE}`, h);
    const field = (await screen.findByText("Hero image")).closest<HTMLElement>("[data-path]")!;
    fireEvent.click(within(field).getByRole("button", { name: "Choose from Media…" }));
    const picker = await screen.findByTestId("entry-picker");
    await within(picker).findByRole("searchbox", { name: "Search media" });
    fireEvent.click(within(picker).getByRole("checkbox", { name: "Edited by me" }));
    await within(picker).findByText("No media matches these filters.");
    const stage = within(picker.querySelector<HTMLElement>(".asset-picker-stage")!);
    const searchbox = within(picker).getByRole<HTMLInputElement>("searchbox", { name: "Search media" });
    fireEvent.change(searchbox, { target: { value: "cen" } });
    fireEvent.click(stage.getByRole("button", { name: "Clear filters" }));
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 350));
    });
    expect(within(picker).getByRole<HTMLInputElement>("searchbox", { name: "Search media" }).value).toBe("");
    expect(finds(h).some((call) => url(call).searchParams.get("q") === "cen")).toBe(false);
  });

  it("finds a picture by words of its title in any order", async () => {
    const found = (call: Call) => libraryRows().filter((r) => hasWords((r as { title: string | null }).title, url(call).searchParams.get("q") ?? ""));
    renderAt(`/admin/entries/${ARTICLE}`, pickerHost((call) => (pathOf(call) === `${BASE}/entries` && call.method === "GET" ? { status: 200, body: { items: found(call), next: null } } : undefined)));
    const field = (await screen.findByText("Hero image")).closest<HTMLElement>("[data-path]")!;
    fireEvent.click(within(field).getByRole("button", { name: "Choose from Media…" }));
    const picker = await screen.findByTestId("entry-picker");
    const grid = await within(picker).findByTestId("asset-grid");
    await within(grid).findByText("Annual report");
    fireEvent.change(await within(picker).findByRole("searchbox", { name: "Search media" }), { target: { value: "dawn LAKE" } });
    await waitFor(() => expect(within(picker).queryByText("Annual report")).toBeNull());
    expect(within(picker).getByText("A lake at dawn")).toBeTruthy();
  });

  it("shows the pictures first where the window is narrow, with the filters over them", async () => {
    sizeWindow(390, 844);
    const h = pickerHost();
    renderAt(`/admin/entries/${ARTICLE}?mode=edit`, h);
    const field = (await screen.findByText("Hero image")).closest<HTMLElement>("[data-path]")!;
    fireEvent.click(within(field).getByRole("button", { name: "Choose from Media…" }));
    const picker = await screen.findByTestId("entry-picker");
    await within(picker).findByTestId("asset-grid");
    expect(within(picker).queryByRole("searchbox")).toBeNull();
    fireEvent.click(within(picker).getByTestId("list-filters"));
    const search = await within(picker).findByRole("searchbox", { name: "Search media" });
    // Escape puts the filters away first, then the picker.
    fireEvent.keyDown(search, { key: "Escape" });
    await waitFor(() => expect(within(picker).queryByRole("searchbox")).toBeNull());
    expect(screen.getByTestId("entry-picker")).toBeTruthy();
  });

  it("uploads from within the picker into a new asset where the form writes, and picks it", async () => {
    const h = pickerHost((call) => (pathOf(call) === `${BASE}/uploads` && call.method === "POST" ? { status: 201, body: stored(call.file!, "image/jpeg", "11".repeat(32)) } : undefined));
    renderAt(`/admin/entries/${ARTICLE}`, h);
    const field = (await screen.findByText("Hero image")).closest<HTMLElement>("[data-path]")!;
    fireEvent.click(within(field).getByRole("button", { name: "Choose from Media…" }));
    const picker = await screen.findByTestId("entry-picker");
    await within(picker).findByTestId("asset-grid");
    fireEvent.change(within(picker).getByTestId("asset-file-input"), { target: { files: [new File(["x"], "pier.jpg", { type: "image/jpeg" })] } });
    await waitFor(() => expect(screen.queryByTestId("entry-picker")).toBeNull());
    const create = h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")!;
    expect(create.body).toEqual({ type: "image", locale: null, target: "shared", fields: { blob: { sha256: "11".repeat(32), name: "pier.jpg" } } });
    await waitFor(() => expect(h.calls.some((c) => c.method === "PATCH" && pathOf(c) === `${BASE}/entries/${ARTICLE}`)).toBe(true));
    const patch = h.calls.filter((c) => c.method === "PATCH").at(-1)!.body as { set: { [key: string]: Json } };
    expect(patch.set["hero"]).toEqual({ id: made(1), type: "image" });
  });
});

describe("a field whose picture is gone", () => {
  const goneHost = (deleted: boolean) => {
    const stub: Json = { id: A9, type: "image", sys: { title: null, url: null } };
    return pickerHost((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/entries/${ARTICLE}` && call.method === "GET") return { status: 200, body: articleEntry({ heading: "Lakes", hero: stub, gallery: [stub] }) };
      if (path === `${BASE}/entries/${A9}`) return problem(404, "not_found", "entry", "There is no entry.", "Check the id.");
      if (path === `${BASE}/entries/${A9}/events`)
        return deleted
          ? { status: 200, body: { items: [{ id: made(900), type: "entry.deleted", changeset: null, actor: { kind: "user", id: "kari@example.com", client: null, name: "Kari Nordmann" }, at: "2026-11-29T09:00:00Z", payload: {} }], next: null } }
          : problem(404, "not_found", "entry", "There is no entry.", "Check the id.");
      return undefined;
    });
  };

  it("says that the picture was deleted, and offers another", async () => {
    renderAt(`/admin/entries/${ARTICLE}`, goneHost(true));
    const gone = await screen.findByTestId("asset-gone");
    expect(gone.textContent).toBe("Image deletedChoose another or remove it.");
    const field = gone.closest<HTMLElement>("[data-path]")!;
    expect(field.textContent).not.toContain("Untitled");
    expect(field.textContent).not.toContain("No preview");
    // The same in a list of them.
    expect((await screen.findByTestId("ref-gone")).textContent).toContain("Deleted");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(field).getByRole("button", { name: "Choose from Media…" }));
    expect(await screen.findByTestId("entry-picker")).toBeTruthy();
  });

  it("goes back to Media once a picture is deleted", async () => {
    const h = editorHost((call) => {
      if (pathOf(call) === `${BASE}/access`) return { status: 200, body: accessOf({ operations: [...operations, "entries.delete"] }) };
      return pathOf(call) === `${BASE}/entries/${IMG}/delete` ? { status: 200, body: created(IMG, "image", "A lake at dawn") } : undefined;
    });
    const { router } = renderAt(`/admin/entries/${IMG}`, h);
    fireEvent.click(await screen.findByRole("button", { name: "More actions" }));
    fireEvent.click(await screen.findByRole("menuitem", { name: /Delete/ }));
    const confirm = await screen.findByTestId("entry-action-confirm");
    expect((await screen.findByTestId("uses")).textContent).toContain("Used in 3 entries");
    await waitFor(() => expect(confirm.hasAttribute("disabled")).toBe(false));
    fireEvent.click(confirm);
    await screen.findByTestId("asset-library");
    expect(router.state.location.pathname).toBe("/assets");
  });

  it("doesn't say it was deleted when the core doesn't", async () => {
    renderAt(`/admin/entries/${ARTICLE}`, goneHost(false), { browserLanguages: ["nb-NO"] });
    expect((await screen.findByTestId("asset-gone")).textContent).toContain("Den kan være slettet eller utenfor din tilgang.");
  });
});

describe("a model whose assets are pictures alone", () => {
  const pictures = { ...(manifest as { [key: string]: Json }), types: (manifest as { types: { key: string }[] }).types.filter((t) => t.key !== "document") } as unknown as Json;
  const picturesHost = (more: Handler = () => undefined) => host((call) => (pathOf(call) === `${BASE}/schema` ? { status: 200, body: { hash: "p", applied: true, appliedHash: "p", manifest: pictures } } : more(call)));
  const wrongKind: Handler = (call) => {
    if (pathOf(call) === `${BASE}/uploads` && call.method === "POST") return { status: 201, body: stored(call.file!, "application/pdf", "ee".repeat(32)) };
    if (pathOf(call) !== `${BASE}/entries` || call.method !== "POST") return undefined;
    return problem(422, "validation", "invalid", "'image' is an image asset, and the blob ee is 'application/pdf'.", "Upload a file of that kind.", { errors: [{ path: "blob", code: "badUpload", message: "application/pdf" }] });
  };

  it("says pictures alone, and has no filter for kinds there are none of", async () => {
    await openLibrary(host());
    expect(screen.getAllByText("File type").length).toBeGreaterThan(0);
    cleanup();
    await openLibrary(picturesHost());
    expect(screen.getByText("Images. Drop files anywhere to upload.")).toBeTruthy();
    expect(screen.queryByText("File type")).toBeNull();
  });

  it.each([
    ["en", "This file type isn't supported here. Allowed: images."],
    ["nb-NO", "Filtypen støttes ikke her. Tillatt: bilder."],
  ])("refuses another kind of file in its own words (%s)", async (language, words) => {
    await openLibrary(picturesHost(wrongKind), "/admin/assets", [language]);
    fireEvent.change(screen.getByTestId("asset-file-input"), { target: { files: [new File(["z"], "terms.pdf", { type: "application/pdf" })] } });
    const item = await screen.findByTestId("upload-item");
    await waitFor(() => expect(item.dataset["state"]).toBe("refused"));
    expect(item.textContent).toContain(words);
    expect(item.textContent).not.toContain("blob");
  });
});

describe("the asset picker, when something takes its time", () => {
  const heroes = (h: ReturnType<typeof fakeHost>) => h.calls.filter((c) => c.method === "PATCH").map((c) => (c.body as { set?: { hero?: { id: string } | null } }).set?.hero?.id);
  /** An answer that waits until it is let go. */
  const held = () => {
    let release = () => {};
    const gate = new Promise<void>((resolve) => (release = resolve));
    return { gate, release: async () => act(async () => { release(); await new Promise((r) => setTimeout(r, 50)); }) };
  };
  const open = async (h: ReturnType<typeof fakeHost>, search = "") => {
    const { router } = renderAt(`/admin/entries/${ARTICLE}${search}`, h);
    const field = (await screen.findByText("Hero image")).closest<HTMLElement>("[data-path]")!;
    fireEvent.click(within(field).getByRole("button", { name: "Choose from Media…" }));
    const picker = await screen.findByTestId("entry-picker");
    await within(picker).findByTestId("asset-grid");
    return { picker, field, router };
  };
  const tile = (picker: HTMLElement, name: RegExp) => within(within(picker).getByTestId("asset-grid")).getByRole("button", { name });
  const uploads = (gate?: Promise<void>, step: "upload" | "entry" = "upload"): Handler => async (call) => {
    if (pathOf(call) === `${BASE}/uploads` && call.method === "POST") {
      if (step === "upload") await gate;
      return { status: 201, body: stored(call.file!, "image/jpeg", "11".repeat(32)) };
    }
    if (step === "entry" && pathOf(call) === `${BASE}/entries` && call.method === "POST") await gate;
    return undefined;
  };
  const send = (picker: HTMLElement, ...names: string[]) => fireEvent.change(within(picker).getByTestId("asset-file-input"), { target: { files: names.map((n) => new File(["x"], n, { type: "image/jpeg" })) } });
  const closed = () => waitFor(() => expect(screen.queryByTestId("entry-picker")).toBeNull());

  it("keeps a choice pressed twice, and uses it at a double press or at Enter", async () => {
    const h = pickerHost();
    const { picker, field } = await open(h);
    const lake = tile(picker, /A lake at dawn/);
    fireEvent.click(lake);
    fireEvent.click(lake);
    expect(lake.getAttribute("aria-pressed")).toBe("true");
    // Held down, the Enter that chose it doesn't use it too.
    fireEvent.keyDown(lake, { key: "Enter", repeat: true });
    expect(screen.getByTestId("entry-picker")).toBeTruthy();
    fireEvent.keyDown(lake, { key: "Enter" });
    await closed();
    await waitFor(() => expect(field.querySelector(".ref-title")?.textContent).toBe("A lake at dawn"));

    fireEvent.click(within(field).getByRole("button", { name: "Choose from Media…" }));
    const again = await screen.findByTestId("entry-picker");
    await within(again).findByTestId("asset-grid");
    fireEvent.doubleClick(tile(again, /draft-photo\.png/));
    await closed();
    await waitFor(() => expect(heroes(h).at(-1)).toBe(A2));
  });

  for (const step of ["upload", "entry"] as const) {
    it(`writes nothing after Cancel, though the ${step === "upload" ? "file" : "file's entry"} is answered later`, async () => {
      const slow = held();
      const h = pickerHost(uploads(slow.gate, step));
      const { picker, field } = await open(h);
      send(picker, "pier.jpg");
      const on = step === "upload" ? `${BASE}/uploads` : `${BASE}/entries`;
      await waitFor(() => expect(h.calls.some((c) => c.method === "POST" && pathOf(c) === on)).toBe(true));
      fireEvent.click(within(picker).getByRole("button", { name: "Cancel" }));
      await closed();
      // Opened again, and another chosen: the late answer has nothing to do with this one either.
      fireEvent.click(within(field).getByRole("button", { name: "Choose from Media…" }));
      const again = await screen.findByTestId("entry-picker");
      await within(again).findByTestId("asset-grid");
      await slow.release();
      expect(screen.getByTestId("entry-picker")).toBeTruthy();
      expect(heroes(h)).toEqual([]);
    });
  }

  it("leaves a picture chosen while a file uploads, with the file in the list to choose", async () => {
    const slow = held();
    const h = pickerHost(uploads(slow.gate));
    const { picker } = await open(h);
    send(picker, "pier.jpg");
    fireEvent.click(tile(picker, /A lake at dawn/));
    await slow.release();
    const choose = await within(within(picker).getByTestId("upload-list")).findByRole("button", { name: "Choose" });
    expect(within(picker).getByTestId("picker-chosen").textContent).toBe("A lake at dawn");
    expect(heroes(h)).toEqual([]);
    fireEvent.click(choose);
    await closed();
    await waitFor(() => expect(heroes(h)).toEqual([made(1)]));
  });

  it("uses a file sent alone after others were sent together", async () => {
    const h = pickerHost(uploads());
    const { picker } = await open(h);
    send(picker, "one.jpg", "two.jpg");
    await waitFor(() => expect(within(picker).getAllByRole("button", { name: "Choose" })).toHaveLength(2));
    send(picker, "three.jpg");
    await closed();
    await waitFor(() => expect(heroes(h)).toEqual([made(3)]));
  });

  it("writes nothing after Cancel while a draft is added to the request", async () => {
    const slow = held();
    const h = pickerHost(async (call) => {
      if (pathOf(call) === `${BASE}/changesets/${CS}`) return { status: 200, body: { id: CS, title: "Spring", state: "open", kind: "named" } };
      if (pathOf(call) === `${BASE}/entries` && call.method === "GET") return { status: 200, body: { items: [row(A2, "The pier", "image", file("bb".repeat(32), "pier.png", "image/png"), { status: "unpublished", layer: "shared" })], next: null } };
      if (pathOf(call).startsWith(`${BASE}/changesets/${CS}/entries`)) {
        await slow.gate;
        return { status: 200, body: { entry: articleEntry(), warnings: [] } };
      }
      return undefined;
    });
    const { picker } = await open(h, `?changeset=${CS}`);
    fireEvent.click(tile(picker, /The pier/));
    fireEvent.click(within(picker).getByTestId("picker-use"));
    await waitFor(() => expect(h.calls.some((c) => pathOf(c).startsWith(`${BASE}/changesets/${CS}/entries`))).toBe(true));
    fireEvent.click(within(picker).getByRole("button", { name: "Cancel" }));
    await closed();
    await slow.release();
    expect(heroes(h)).toEqual([]);
  });

  it("says in its bar who took over editing, and keeps the choice without using it", async () => {
    let taken = false;
    const kari = { actor: { kind: "user", id: "kari@example.com", client: null }, name: "Kari Nordmann", locale: null, layer: null, field: "hero", since: "2026-11-29T10:00:00Z", expiresAt: "2099-11-29T10:02:00Z" };
    let claims: () => void = () => undefined;
    const claimed = new Promise<void>((resolve) => (claims = resolve));
    const h = pickerHost((call) => {
      if (pathOf(call) === `${BASE}/access`) return { status: 200, body: accessOf({ operations: [...operations, "live.stream"] }) };
      if (pathOf(call) === `${BASE}/live`) return { status: 200, events: [{ event: "ready", data: { changed: false } }, { wait: claimed }, { event: "claim", data: { entry: ARTICLE, locale: null, changeset: null, field: "hero" } }, { wait: new Promise(() => undefined) }] };
      return taken && pathOf(call) === `${BASE}/entries/${ARTICLE}` && call.method === "GET"
        ? { status: 200, body: { ...(articleEntry() as { [key: string]: Json }), sys: { ...((articleEntry() as { [key: string]: Json })["sys"] as { [key: string]: Json }), leases: [kari] } } }
        : undefined;
    });
    const { picker } = await open(h);
    const lake = tile(picker, /A lake at dawn/);
    fireEvent.click(lake);
    taken = true;
    claims();
    fireEvent(window, new Event("online"));
    await waitFor(() => expect(within(picker).getByTestId("picker-chosen").textContent).toBe("Kari Nordmann took over editing. No selectable items right now."));
    expect(within(picker).getByTestId("picker-use").hasAttribute("disabled")).toBe(true);
    fireEvent.doubleClick(lake);
    expect(screen.getByTestId("entry-picker")).toBeTruthy();
    expect(lake.getAttribute("aria-pressed")).toBe("true");
    expect(heroes(h)).toEqual([]);
  });

  it("says that the connection is gone in place of pictures the search didn't find, and searches again after", async () => {
    const h = pickerHost();
    const { picker } = await open(h);
    act(() => onlineManager.setOnline(false));
    try {
      fireEvent.change(within(picker).getByRole("searchbox"), { target: { value: "pier" } });
      expect((await within(picker).findByTestId("assets-offline")).textContent).toContain("Offline");
      expect(within(picker).queryByTestId("asset-grid")).toBeNull();
    } finally {
      act(() => onlineManager.setOnline(true));
    }
    await within(picker).findByTestId("asset-grid");
    expect(url(finds(h).at(-1)!).searchParams.get("q")).toBe("pier");
  });
});

// An asset type limited to some sites ([AllowedIn]) can't be shared, so its upload names one (#734): the only possible
// site, else the one the person is on, else the admin asks.
function sitedHost(allowed: string[], more: Handler = () => undefined, base: Handler = () => undefined) {
  const sited: Json = {
    ...(manifest as { [key: string]: Json }),
    types: (manifest as { types: { [key: string]: Json }[] }).types.map((t) => (t["key"] === "image" ? { ...t, allowedSites: allowed } : t)),
  };
  const sites: Json = ["main", "docs", "blog"].map((id) => ({ id, locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: id, labels: { en: id[0]!.toUpperCase() + id.slice(1) } }));
  const h = host(async (call): Promise<Answer> => {
    const answer = (await more(call)) ?? (await base(call));
    if (answer) return answer;
    const path = pathOf(call);
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations, sites: ["main", "docs", "blog"].map((site) => ({ site, types: [] })) }) };
    if (path === `${BASE}/sites`) return { status: 200, body: { items: sites } };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: sited } };
    if (path === `${BASE}/uploads` && call.method === "POST") return { status: 201, body: stored(call.file!, "image/jpeg", "11".repeat(32)) };
    return undefined;
  });
  return h;
}

const creates = (h: ReturnType<typeof fakeHost>) => h.calls.filter((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST").map((c) => (c.body as { site?: string }).site ?? null);

async function uploadTo(h: ReturnType<typeof fakeHost>, ...names: string[]) {
  renderAt("/admin/assets", h);
  await screen.findByTestId("asset-grid");
  fireEvent.change(screen.getByTestId("asset-file-input"), { target: { files: names.map((n) => new File(["x"], n, { type: "image/jpeg" })) } });
}

describe("uploads of an asset type limited to sites", () => {
  it("sends the type's only possible site from the media library", async () => {
    const h = sitedHost(["docs"]);
    await uploadTo(h, "a.jpg");
    await waitFor(() => expect(creates(h)).toEqual(["docs"]));
  });

  it("sends the switcher's site when it is one of several possible", async () => {
    sessionStorage.setItem("aronia:site", "docs");
    const h = sitedHost(["main", "docs"]);
    await uploadTo(h, "a.jpg");
    await waitFor(() => expect(creates(h)).toEqual(["docs"]));
  });

  it("asks under All sites, whichever site the switcher was on last", async () => {
    sessionStorage.setItem("aronia:site", "*");
    const h = sitedHost(["main", "docs"]);
    await uploadTo(h, "a.jpg");
    await screen.findByTestId("upload-site");
    expect(creates(h)).toEqual([]);
  });

  it("asks once for files that could go to several sites, and sends the answer for each", async () => {
    const h = sitedHost(["docs", "blog"]);
    await uploadTo(h, "a.jpg", "b.jpg");
    const question = await screen.findByTestId("upload-site");
    await waitFor(() => expect(within(question).getByRole("button", { name: "Add 2 files" })).toBeTruthy());
    expect(creates(h)).toEqual([]);
    fireEvent.click(within(question).getByRole("button", { name: /Site/ }));
    fireEvent.click(await screen.findByRole("option", { name: "Blog" }));
    fireEvent.click(within(question).getByRole("button", { name: "Add 2 files" }));
    await waitFor(() => expect(creates(h)).toEqual(["blog", "blog"]));
    expect(screen.queryByTestId("upload-site")).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  it("cancels a file that waits for its site, and makes no asset for it", async () => {
    const h = sitedHost(["docs", "blog"]);
    await uploadTo(h, "a.jpg");
    await screen.findByTestId("upload-site");
    fireEvent.click(screen.getByTestId("upload-cancel"));
    await waitFor(() => expect(screen.queryByTestId("upload-site")).toBeNull());
    expect(creates(h)).toEqual([]);
  });

  it("sends the only possible site for an upload in place on a shared entry", async () => {
    const h = sitedHost(["docs"], () => undefined, pickerBase());
    renderAt(`/admin/entries/${ARTICLE}`, h);
    const field = (await screen.findByText("Hero image")).closest<HTMLElement>("[data-path]")!;
    fireEvent.change(field.querySelector('input[type="file"]')!, { target: { files: [new File(["x"], "a.jpg", { type: "image/jpeg" })] } });
    await waitFor(() => expect(creates(h)).toEqual(["docs"]));
  });

  it("asks in place when several sites are possible on a shared entry", async () => {
    const h = sitedHost(["docs", "blog"], () => undefined, pickerBase());
    renderAt(`/admin/entries/${ARTICLE}`, h);
    const field = (await screen.findByText("Hero image")).closest<HTMLElement>("[data-path]")!;
    fireEvent.change(field.querySelector('input[type="file"]')!, { target: { files: [new File(["x"], "a.jpg", { type: "image/jpeg" })] } });
    const question = await within(field).findByTestId("upload-site");
    expect(creates(h)).toEqual([]);
    fireEvent.click(within(question).getByRole("button", { name: "Add 1 file" }));
    await waitFor(() => expect(creates(h)).toEqual(["docs"]));
  });
});

describe("an upload in an asset field that asks for its site", () => {
  const choose = async (field: HTMLElement, tile: RegExp) => {
    fireEvent.click(within(field).getByRole("button", { name: "Choose from Media…" }));
    const grid = await within(await screen.findByTestId("entry-picker")).findByTestId("asset-grid");
    fireEvent.click(within(grid).getByRole("button", { name: tile }));
    fireEvent.click(screen.getByTestId("picker-use"));
    await waitFor(() => expect(screen.queryByTestId("entry-picker")).toBeNull());
  };
  const pick = (field: HTMLElement) => fireEvent.change(field.querySelector('input[type="file"]')!, { target: { files: [new File(["x"], "face.jpg", { type: "image/jpeg" })] } });
  const heroes = (h: ReturnType<typeof fakeHost>) => h.calls.filter((c) => c.method === "PATCH").map((c) => (c.body as { set?: { hero?: { id: string } | null } }).set).filter((set) => set && "hero" in set).map((set) => set!.hero?.id ?? null);
  const open = async (more: Handler = () => undefined, base = pickerBase()) => {
    const h = sitedHost(["docs", "blog"], more, base);
    renderAt(`/admin/entries/${ARTICLE}`, h);
    const field = (await screen.findByText("Hero image")).closest<HTMLElement>("[data-path]")!;
    return { h, field };
  };

  it("names the file and can be cancelled, and keeps the focus in the field", async () => {
    const { h, field } = await open();
    pick(field);
    const question = await within(field).findByTestId("upload-site");
    expect(question.textContent).toContain("Choose a site for face.jpg.");
    fireEvent.click(within(question).getByRole("button", { name: "Cancel upload of face.jpg" }));
    expect(within(field).queryByTestId("upload-site")).toBeNull();
    expect(field.contains(document.activeElement)).toBe(true);
    expect(creates(h)).toEqual([]);
  });

  it("keeps the focus in the field after the answer", async () => {
    const { h, field } = await open();
    pick(field);
    fireEvent.click(within(await within(field).findByTestId("upload-site")).getByRole("button", { name: "Add 1 file" }));
    await waitFor(() => expect(creates(h)).toEqual(["docs"]));
    await waitFor(() => expect(heroes(h)).toEqual([made(1)]));
    expect(field.contains(document.activeElement)).toBe(true);
  });

  it("drops the waiting file when another is chosen from the library", async () => {
    const { h, field } = await open();
    pick(field);
    await within(field).findByTestId("upload-site");
    await choose(field, /A lake at dawn/);
    expect(within(field).queryByTestId("upload-site")).toBeNull();
    await waitFor(() => expect(heroes(h)).toEqual([A1]));
    expect(creates(h)).toEqual([]);
  });

  it("drops the waiting file when the field's picture is removed", async () => {
    const { h, field } = await open();
    await choose(field, /A lake at dawn/);
    pick(field);
    await within(field).findByTestId("upload-site");
    fireEvent.click(within(field).getByRole("button", { name: "Remove" }));
    expect(within(field).queryByTestId("upload-site")).toBeNull();
    expect(creates(h)).toEqual([]);
  });

  it("drops the waiting file when someone else's save changes the field", async () => {
    const theirs = articleEntry({ heading: "Lakes of the north", hero: { id: A3, type: "image" }, gallery: [] }, 3);
    const { h, field } = await open((call) =>
      call.method === "PATCH" && pathOf(call) === `${BASE}/entries/${ARTICLE}` ? { status: 200, body: { entry: theirs, warnings: [] } } : undefined,
    );
    pick(field);
    await within(field).findByTestId("upload-site");
    fireEvent.change(screen.getByRole("textbox", { name: /^Heading/ }), { target: { value: "Lakes of the north" } });
    fireEvent.blur(screen.getByRole("textbox", { name: /^Heading/ }));
    await waitFor(() => expect(within(field).queryByTestId("upload-site")).toBeNull(), { timeout: 3000 });
    expect(creates(h)).toEqual([]);
  });
});

describe("the library's site question", () => {
  it("moves the focus to the upload list after Cancel and after Add", async () => {
    const h = sitedHost(["docs", "blog"]);
    await uploadTo(h, "a.jpg");
    await screen.findByTestId("upload-site");
    fireEvent.click(screen.getByTestId("upload-cancel"));
    expect(document.activeElement).toBe(screen.getByTestId("upload-list"));
    (document.activeElement as HTMLElement).blur();
    fireEvent.change(screen.getByTestId("asset-file-input"), { target: { files: [new File(["x"], "b.jpg", { type: "image/jpeg" })] } });
    fireEvent.click(within(await screen.findByTestId("upload-site")).getByRole("button", { name: "Add 1 file" }));
    expect(document.activeElement).toBe(screen.getByTestId("upload-list"));
  });

  it("makes three asset entries at a time after one answer for many files", async () => {
    const answers: (() => void)[] = [];
    const h = sitedHost(["docs", "blog"], (call) =>
      pathOf(call) === `${BASE}/entries` && call.method === "POST"
        ? new Promise<Answer>((resolve) => answers.push(() => resolve({ status: 201, body: created(made(answers.length), "image", null) })))
        : undefined,
    );
    await uploadTo(h, "a.jpg", "b.jpg", "c.jpg", "d.jpg", "e.jpg");
    const add = await screen.findByRole("button", { name: "Add 5 files" });
    fireEvent.click(add);
    await waitFor(() => expect(creates(h)).toHaveLength(3));
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(creates(h)).toHaveLength(3);
    await act(async () => answers.splice(0).forEach((answer) => answer()));
    await waitFor(() => expect(creates(h)).toHaveLength(5));
    await act(async () => answers.splice(0).forEach((answer) => answer()));
  });
});
