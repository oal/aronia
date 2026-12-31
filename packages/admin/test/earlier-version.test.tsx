// An earlier version on the stage and two texts to decide between (docs/spec/13-admin.md#saving), against a small host that
// keeps a draft: a version's page or its text, bringing back all of it or one field, Undo, a draft that changed meanwhile;
// and a conflict opened at its field over the page, or in the drawer where the page doesn't show it, one after the other.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { RouterProvider } from "@tanstack/react-router";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { askForCaret } from "../src/editor/caret.js";
import { PREVIEW_SUPPORT } from "../src/editor/preview/support.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { memoryRouter } from "../src/router.js";
import { accessOf, axeViolations, fakeHost, fromMenu, openDrawer, servicesFor, sizeWindow, type Call, type Json } from "./harness.js";

const BASE = "/api/authoring/v1";
const ORIGIN = "https://preview.example.com";
const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
const CS = "0195f3b0-0000-7000-8000-00000000c501";
type Fields = { [field: string]: Json };
const url = (call: Call) => new URL(call.path, "https://cms.example.com");
const pathOf = (call: Call) => url(call).pathname;
const text = (key: string, label: string, more: { [key: string]: Json } = {}): Json => ({ key, kind: "text", label, localized: true, ...more });
const manifest: Json = {
  types: [{ key: "article", name: "Article", label: "Article", kind: "page", localized: true, titleField: "heading", route: { pattern: "/{slug}" }, fields: [text("heading", "Heading", { required: true }), text("summary", "Summary", { nullable: true }), text("intro", "Intro", { nullable: true }), { key: "story", kind: "richText", label: "Story", localized: true, nullable: true }, { key: "place", kind: "text", label: "Place", localized: false, nullable: true }] }],
  objects: [],
  enums: [],
  labels: {},
};
const kari = { kind: "user", id: "kari@example.com", client: null, name: "Kari Nordmann" };
const version = (id: string, number: number, more: { [key: string]: Json } = {}): Json => ({ id, number, locale: "en", kind: "published", reason: null, note: null, changeset: null, actor: kari, createdAt: `2026-11-0${number}T08:00:00Z`, parents: [], current: false, ...more });
const OLD: Fields = { heading: "Old heading", summary: "Old summary", intro: "An intro" };
const refused = (status: number, code: string, reason: string) => ({ status, body: { type: "about:blank", title: "No", status, code, reason, detail: "The host said no.", errors: [] } as Json });

/** The older version with the shared fields it was published with: two versions of one moment. */
const part = (id: string, number: number, locale: string | null, changedFields: string[], more: { [key: string]: Json } = {}): Json => ({ id, number, locale, current: false, made: true, first: false, changedFields, ...more });
const WHOLE = [part("v-2", 2, "en", ["heading", "summary"]), part("s-2", 2, null, ["place"])];

class Cms {
  /** Set: what each version is with the entry's shared fields, and the entry has Norwegian too. */
  whole = false;
  /** No version holds the shared fields of then. */
  unknown = false;
  /** Restoring the shared fields is refused. */
  sharedRefused = false;
  fields: Fields = { heading: "New heading", summary: "New summary", intro: "An intro" };
  revision = 3;
  markers: Json[] = [];
  /** The next save meets another person's. */
  late = false;
  /** Another person's save lands just before the next restore. */
  before: (() => void) | null = null;
  /** Another person's save lands just after the next restore, before the draft is read again. */
  after: (() => void) | null = null;
  restores: { fields: string[] | null; dry: boolean; base: number; versions?: string[] }[] = [];
  operations = ["access.mine", "entries.get", "entries.update", "entries.versions", "entries.getVersion", "entries.restoreVersion", "entries.diff", "entries.events", "drafts.lease", "drafts.resolveConflicts", "preview.createToken", "schema.get", "sites.list", "changesets.compare"];
  entry(): Json {
    return { id: ID, type: "article", locale: "en", sys: { site: "main", version: null, revision: this.revision, status: "changed", title: this.fields["heading"] ?? null, url: "/news/hello", locales: this.whole ? ["en", "nb"] : ["en"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: "2026-11-02T08:00:00Z", firstPublishedAt: "2026-11-02T08:00:00Z", parent: null, leases: [], conflicts: this.markers }, fields: { ...this.fields } };
  }
  save(more: Fields) {
    this.fields = { ...this.fields, ...more };
    this.revision++;
  }
  fake = fakeHost((call) => {
    const path = pathOf(call);
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations: this.operations }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === "/api/query/v1/sites/main/resolve")
      return { status: 200, body: { kind: "entry", entry: { id: ID, type: "article", locale: "en", sys: {}, fields: {} }, route: { site: "main", locale: "en", path: "/news/hello" }, breadcrumbs: [], meta: { cacheTags: [] } } };
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
      if (this.late) {
        this.late = false;
        return refused(409, "conflict", "fieldConflict");
      }
      this.save((call.body as { set?: Fields }).set ?? {});
      return { status: 200, body: { entry: this.entry(), warnings: [], draft: { conflicts: this.markers } } };
    }
    if (path === `${BASE}/entries/${ID}`) return { status: 200, body: this.entry() };
    if (path === `${BASE}/entries/${ID}/versions`) return { status: 200, body: { items: [version("v-4", 4, { kind: "checkpoint", reason: "autosave" }), version("v-3", 3, { changeset: CS, current: true }), version("v-2", 2, this.whole ? { whole: this.unknown ? WHOLE.slice(0, 1) : WHOLE, wholeKnown: !this.unknown } : {})], next: null } };
    if (path === `${BASE}/entries/${ID}/versions/v-9`) return { status: 200, body: { entry: ID, type: "article", version: version("v-9", 9), parent: null, fields: {} } };
    if (path.endsWith("/restore")) {
      const dry = url(call).searchParams.get("dryRun") === "true";
      const body = call.body as { fields?: string[]; with?: string; baseRevision: number };
      const versions = [path.split("/").at(-2)!, ...(body.with ? [body.with] : [])];
      this.restores.push({ fields: body.fields ?? null, dry, base: body.baseRevision, ...(this.whole ? { versions } : {}) });
      if (body.baseRevision !== this.revision) return refused(409, "conflict", "revisionMismatch");
      if (this.sharedRefused && versions.includes("s-2")) return refused(403, "refused", "missingPermission");
      const old: Fields = { ...(versions.some((v) => v.startsWith("v-")) ? OLD : {}), ...(versions.includes("s-2") ? { place: "The old barn" } : {}) };
      const changes = Object.keys(old).filter((f) => (body.fields ?? Object.keys(old)).includes(f) && old[f] !== this.fields[f]).map((f) => ({ path: f, before: this.fields[f] ?? null, after: old[f]! }));
      if (!dry) {
        if (call.confirmToken !== "ct") return refused(409, "conflict", "badConfirmToken");
        this.save(Object.fromEntries(changes.map((c) => [c.path, c.after])));
      }
      const answer = { status: 200, headers: dry ? { "aronia-confirm-token": "ct" } : {}, body: { entry: this.entry(), changes, unchanged: changes.length === 0, sideEffects: [], warnings: [] } };
      if (!dry) {
        this.after?.();
        this.after = null;
      }
      return answer;
    }
    if (path === `${BASE}/entries/${ID}/diff` && url(call).searchParams.get("to") === "s-2") return { status: 200, body: { entry: ID, type: "article", from: "draft", to: "s-2", parts: [{ locale: null, before: true, after: true, changes: [{ path: "place", before: this.fields["place"] ?? null, after: "The old barn" }] }] } };
    if (path === `${BASE}/entries/${ID}/diff`) return { status: 200, body: { entry: ID, type: "article", from: "draft", to: "v-2", parts: [{ locale: "en", before: true, after: true, changes: [{ path: "summary", before: this.fields["summary"] ?? null, after: "Old summary" }] }] } };
    if (path === `${BASE}/changesets/${CS}/compare`)
      return { status: 200, body: { changeset: CS, state: "published", entries: [{ entry: ID, type: "article", title: "Old heading", kind: "changed", parts: [{ locale: "en", before: "v-2", after: "v-3", current: "v-3" }], pages: [{ site: "main", locale: "en", path: "/news/hello", key: null, previousPath: null }], changedAgain: null, beforeMissing: false }], total: 1, next: null, publishedAt: "2026-11-03T08:00:00Z", publishedBy: kari, visibility: "current" } };
    if (path === `${BASE}/entries/${ID}/conflicts`) {
      const { resolutions } = call.body as { resolutions: { field: string; take: string }[] };
      for (const { field, take } of resolutions) {
        const marker = this.markers.find((m) => (m as { field: string }).field === field) as { theirs: Json } | undefined;
        if (take === "theirs" && marker) this.fields = { ...this.fields, [field]: marker.theirs };
        this.markers = this.markers.filter((m) => m !== marker);
      }
      this.revision++;
      return { status: 200, body: { entry: this.entry(), warnings: [] } };
    }
    if (path.endsWith("/leases")) return { status: 200, body: { entry: ID, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (path.endsWith("/leases/release")) return { status: 200, body: { released: true } };
    if (path.endsWith("/checkpoints")) return { status: 201, body: { entry: ID, versions: [] } };
    if (path.endsWith("/events") || path.endsWith("/references")) return { status: 200, body: { items: [], next: null } };
    if (path === `${BASE}/preview-tokens`) return { status: 201, body: { token: { id: "t1", kind: "preview", name: "Preview", display: "arp_abc…", user: null, client: null, agent: false, scopes: [], roles: [], site: "main", createdAt: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:15:00Z", lastUsedAt: null, revokedAt: null }, secret: `arp_${JSON.stringify(call.body).length}` } };
    return undefined;
  });
  tokens() {
    return this.fake.calls.filter((c) => pathOf(c) === `${BASE}/preview-tokens`).map((c) => c.body);
  }
}

beforeEach(() => sizeWindow(1440));
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  sessionStorage.clear();
  localStorage.clear();
  PREVIEW_SUPPORT.clear();
});

const FEATURES = ["fields", "open", "browse", "edit", "patch", "blocks", "compare"];

/** Speaks as the site in a frame. */
function siteIn(iframe: HTMLIFrameElement) {
  const post = vi.fn<(data: { type: string; [key: string]: unknown }, origin: string) => void>();
  const win = { postMessage: post };
  Object.defineProperty(iframe, "contentWindow", { configurable: true, get: () => win });
  const say = (data: { type: string; [key: string]: unknown }) =>
    act(() => void window.dispatchEvent(new MessageEvent("message", { data: { version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", ...data }, origin: ORIGIN, source: win as unknown as Window })));
  return { say, sent: (type: string) => post.mock.calls.map(([m]) => m).filter((m) => m.type === type) };
}

async function open(cms: Cms, search = "", features: string[] | null = FEATURES) {
  const router = memoryRouter(`/admin/entries/${ID}?locale=en${search}`);
  render(
    <FakeAdmin services={servicesFor(cms.fake, { previewUrl: `${ORIGIN}/__aronia/preview?path=/#token={token}` })} queries={testQueryClient()}>
      <RouterProvider router={router} />
    </FakeAdmin>,
  );
  const iframe = await screen.findByTestId<HTMLIFrameElement>("preview-frame");
  const site = siteIn(iframe);
  await screen.findByTestId("editor-more");
  if (features) site.say({ type: "aronia:ready", path: "/news/hello", features });
  return { router, iframe, ...site };
}

async function pick(index: number) {
  await openDrawer("history");
  await waitFor(() => expect(screen.getAllByTestId("history-pick")).toHaveLength(3));
  fireEvent.click(screen.getAllByTestId("history-pick")[index]!);
  return screen.findByTestId("version-stage");
}

describe("an earlier version on the stage", () => {
  it("shows its page as the changeset that replaced it had it before, marks what differs, and goes back to the draft", async () => {
    const cms = new Cms();
    const { iframe } = await open(cms);
    const stage = await pick(2);
    const frame = await within(stage).findByTestId<HTMLIFrameElement>("preview-frame");
    expect(cms.tokens().at(-1)).toMatchObject({ versions: { changeset: CS, side: "before" } });
    const site = siteIn(frame);
    site.say({ type: "aronia:ready", path: "/news/hello", features: FEATURES });
    await waitFor(() => expect(JSON.stringify(site.sent("aronia:outline").at(-1))).toContain("summary"));
    expect(screen.getByTestId("version-note").textContent).toContain("Kari Nordmann");
    expect(screen.queryByTestId("editor-mode")).toBeNull();
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(screen.getByTestId("version-close"));
    expect(screen.queryByTestId("version-stage")).toBeNull();
    // The entry's own page was never drawn again.
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
    expect(screen.getByTestId("editor-mode")).toBeTruthy();
    expect(cms.restores.every((r) => r.dry)).toBe(true);
  });

  it("has the place of the text tools, and the caret asked for doesn't come after it", async () => {
    await open(new Cms(), "&mode=edit");
    expect(screen.getByTestId("text-tools")).toBeTruthy();
    await pick(1);
    expect(screen.queryByTestId("text-tools")).toBeNull();
    act(() => askForCaret(ID, "end"));
    fireEvent.click(screen.getByTestId("version-close"));
    await screen.findByTestId("text-tools");
    const at = document.activeElement;
    await act(() => new Promise((r) => setTimeout(r, 300)));
    expect(document.activeElement).toBe(at);
  });

  it("shows what is published now by the published token, and a saved draft as text", async () => {
    const cms = new Cms();
    await open(cms);
    const stage = await pick(1);
    await within(stage).findByTestId("preview-frame");
    expect(cms.tokens().at(-1)).toMatchObject({ published: true });
    fireEvent.click(screen.getAllByTestId("history-pick")[0]!);
    expect(await screen.findByTestId("version-text")).toBeTruthy();
    expect(screen.getByTestId("version-note").textContent).toContain("Saved versions don't have a page preview");
  });

  it("loads no second frame for an older overlay, which would show the wrong page", async () => {
    const cms = new Cms();
    await open(cms, "", ["fields"]);
    const stage = await pick(2);
    await waitFor(() => expect(screen.getByTestId("version-note").textContent).toContain("too old to compare versions"));
    expect(within(stage).queryByTestId("preview-frame")).toBeNull();
  });

  it("brings back all of it after saving what was typed, and Undo keeps what was changed since", async () => {
    const cms = new Cms();
    await open(cms, "&mode=edit");
    await openDrawer("fields");
    const intro = screen.getByRole("textbox", { name: /^Intro/ });
    fireEvent.change(intro, { target: { value: "Typed just now" } });
    await pick(2);
    const back = await screen.findByTestId<HTMLButtonElement>("version-bring-back");
    await waitFor(() => expect(cms.fields["intro"]).toBe("Typed just now"));
    await waitFor(() => expect(back.disabled).toBe(false));
    fireEvent.click(back);
    await waitFor(() => expect(cms.fields).toEqual(OLD));
    const toast = await screen.findByTestId("toast");
    expect(screen.queryByTestId("version-stage")).toBeNull();
    // Changed again before Undo: that stays, the rest goes back.
    await openDrawer("fields");
    const heading = screen.getByRole("textbox", { name: /^Heading/ });
    expect(heading).toHaveProperty("value", "Old heading");
    fireEvent.change(heading, { target: { value: "A third heading" } });
    fireEvent.click(within(toast).getByRole("button", { name: "Undo" }));
    await waitFor(() => expect(cms.fields).toEqual({ heading: "A third heading", summary: "New summary", intro: "Typed just now" }));
  });

  it("brings back one field, and leaves the rest and the version on the stage", async () => {
    const cms = new Cms();
    await open(cms);
    await pick(2);
    fireEvent.click(await screen.findByRole("button", { name: "Restore Summary" }));
    await waitFor(() => expect(cms.fields).toMatchObject({ heading: "New heading", summary: "Old summary" }));
    expect(cms.restores.filter((r) => !r.dry)).toEqual([{ fields: ["summary"], dry: false, base: 3 }]);
    await waitFor(() => expect(screen.queryByRole("button", { name: "Restore Summary" })).toBeNull());
    expect(screen.getByTestId("version-stage")).toBeTruthy();
    fireEvent.click(within(screen.getByTestId("toast")).getByRole("button", { name: "Undo" }));
    await waitFor(() => expect(cms.fields["summary"]).toBe("New summary"));
  });

  /** The older version chosen, with its shared fields, and Bring back pressed: which parts, asked. */
  async function choosing(cms: Cms) {
    cms.whole = true;
    cms.fields["place"] = "The new hall";
    await open(cms);
    await pick(2);
    const back = await screen.findByTestId<HTMLButtonElement>("version-bring-back");
    await waitFor(() => expect(back.disabled).toBe(false));
    fireEvent.click(back);
    return screen.findByTestId("bring-back-dialog");
  }

  it("is one row for what was published together, and brings back the text and the shared fields in one write, saying which languages those change", async () => {
    const cms = new Cms();
    const dialog = await choosing(cms);
    expect(screen.getAllByTestId("history-pick")[2]!.textContent).toContain("Changed Heading, Summary, and Place");
    expect(within(screen.getByTestId("history-differs")).getByRole("button", { name: /^Place/ }).textContent).toContain("Shared across languages");
    expect(within(dialog).getByRole("checkbox", { name: "English content" })).toHaveProperty("checked", true);
    expect(within(dialog).getByRole("checkbox", { name: "Shared fields" })).toHaveProperty("checked", true);
    expect(dialog.textContent).toContain("this also affects Norwegian Bokmål");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("bring-back-confirm"));
    await waitFor(() => expect(cms.fields).toEqual({ ...OLD, place: "The old barn" }));
    expect(cms.restores.filter((r) => !r.dry)).toEqual([{ fields: null, dry: false, base: 3, versions: ["v-2", "s-2"] }]);
    fireEvent.click(within(await screen.findByTestId("toast")).getByRole("button", { name: "Undo" }));
    await waitFor(() => expect(cms.fields).toMatchObject({ heading: "New heading", summary: "New summary", place: "The new hall" }));
  });

  it("says when the shared fields of then aren't kept, and brings back the text alone", async () => {
    const cms = new Cms();
    cms.whole = cms.unknown = true;
    cms.fields["place"] = "The new hall";
    await open(cms);
    await pick(2);
    const back = await screen.findByTestId<HTMLButtonElement>("version-bring-back");
    await waitFor(() => expect(back.disabled).toBe(false));
    expect(screen.getByTestId("version-note").textContent).toContain("Shared field values weren't recorded for this version, so only localized text can be restored.");
    fireEvent.click(back);
    await waitFor(() => expect(cms.fields).toEqual({ ...OLD, place: "The new hall" }));
    expect(cms.restores.filter((r) => !r.dry)).toEqual([{ fields: null, dry: false, base: 3, versions: ["v-2"] }]);
  });

  it("brings back only the part chosen, and says so", async () => {
    const cms = new Cms();
    const dialog = await choosing(cms);
    fireEvent.click(within(dialog).getByRole("checkbox", { name: "Shared fields" }));
    fireEvent.click(within(dialog).getByTestId("bring-back-confirm"));
    await waitFor(() => expect(cms.fields).toEqual({ ...OLD, place: "The new hall" }));
    expect((await screen.findByTestId("toast")).textContent).toContain("Restored English content from");
  });

  it("brings back a shared field by its own part's version", async () => {
    const cms = new Cms();
    await choosing(cms);
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    fireEvent.click(await screen.findByRole("button", { name: "Restore Place" }));
    await waitFor(() => expect(cms.fields["place"]).toBe("The old barn"));
    expect(cms.restores.filter((r) => !r.dry)).toEqual([{ fields: ["place"], dry: false, base: 3, versions: ["s-2"] }]);
    expect(cms.fields["heading"]).toBe("New heading");
  });

  it("still offers the text where the shared fields are refused, and says why those are", async () => {
    const cms = new Cms();
    cms.sharedRefused = true;
    const dialog = await choosing(cms);
    expect(within(dialog).getByRole("checkbox", { name: "Shared fields" })).toHaveProperty("disabled", true);
    expect(dialog.textContent).toContain("You don't have permission to do this");
    fireEvent.click(within(dialog).getByTestId("bring-back-confirm"));
    await waitFor(() => expect(cms.fields).toEqual({ ...OLD, place: "The new hall" }));
    expect(cms.restores.filter((r) => !r.dry)).toMatchObject([{ versions: ["v-2"] }]);
  });

  it("writes nothing when someone saved meanwhile, says so, and shows what differs now", async () => {
    const cms = new Cms();
    await open(cms);
    await pick(2);
    const back = await screen.findByTestId<HTMLButtonElement>("version-bring-back");
    await waitFor(() => expect(back.disabled).toBe(false));
    act(() => cms.save({ summary: "Kari's summary" }));
    fireEvent.click(back);
    expect(await screen.findByTestId("version-moved")).toBeTruthy();
    expect(cms.fields["summary"]).toBe("Kari's summary");
    await waitFor(() => expect(cms.restores.at(-1)).toMatchObject({ dry: true, base: 4 }));
    await waitFor(() => expect(screen.getByTestId<HTMLButtonElement>("version-bring-back").disabled).toBe(false));
    fireEvent.click(screen.getByTestId("version-bring-back"));
    await waitFor(() => expect(cms.fields["summary"]).toBe("Old summary"));
  });

  it("keeps what someone saved right after it was brought back when that is undone", async () => {
    const cms = new Cms();
    await open(cms);
    await pick(2);
    const back = await screen.findByTestId<HTMLButtonElement>("version-bring-back");
    await waitFor(() => expect(back.disabled).toBe(false));
    cms.after = () => cms.save({ summary: "Kari's summary" });
    fireEvent.click(back);
    const toast = await screen.findByTestId("toast");
    fireEvent.click(within(toast).getByRole("button", { name: "Undo" }));
    await waitFor(() => expect(cms.fields["heading"]).toBe("New heading"));
    expect(cms.fields["summary"]).toBe("Kari's summary");
  });

  it("keeps the keyboard's place on the way back to the draft", async () => {
    const cms = new Cms();
    await open(cms);
    await pick(2);
    const close = screen.getByTestId("version-close");
    act(() => close.focus());
    fireEvent.click(close);
    expect(screen.queryByTestId("version-stage")).toBeNull();
    await waitFor(() => expect(document.activeElement).not.toBe(document.body));
    expect(document.activeElement).toBe(screen.getAllByTestId("history-pick")[2]);
  });

  it.each([390, 320])("is reached from the menu on a phone of %i px, with its steps over the bar, and gives the focus back to the menu", async (width) => {
    sizeWindow(width, 640);
    vi.spyOn(HTMLElement.prototype, "clientWidth", "get").mockImplementation(function (this: HTMLElement) {
      return this.classList.contains("bar") ? width : 0;
    });
    const cms = new Cms();
    await open(cms);
    await fromMenu("editor-more", "editor-menu-history");
    await waitFor(() => expect(screen.getAllByTestId("history-pick")).toHaveLength(3));
    fireEvent.click(screen.getAllByTestId("history-pick")[2]!);
    const stage = await screen.findByTestId("version-stage");
    const site = siteIn(await within(stage).findByTestId<HTMLIFrameElement>("preview-frame"));
    site.say({ type: "aronia:ready", path: "/news/hello", features: FEATURES });
    // The drawer gave way to the page, and the way through the changes is over the bar.
    await waitFor(() => expect(screen.getByTestId("editor-drawer").hidden).toBe(true));
    const strip = within(screen.getByTestId("review-thumb"));
    expect(strip.queryByTestId("compare-side-before")).toBeNull();
    fireEvent.click(strip.getByTestId("compare-view-text"));
    expect(await screen.findByTestId("version-text")).toBeTruthy();
    fireEvent.click(strip.getByTestId("compare-view-page"));
    await waitFor(() => expect(screen.queryByTestId("version-text")).toBeNull());
    // The mode's button is the draft's.
    expect(screen.queryByTestId("editor-mode-edit")).toBeNull();
    expect(screen.getByTestId("version-bring-back")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
    const close = screen.getByTestId("version-close");
    act(() => close.focus());
    fireEvent.click(close);
    await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId("editor-more")));
    expect(screen.getByTestId("editor-mode-edit")).toBeTruthy();
  });

  it("only shows the version to someone who may not restore", async () => {
    const cms = new Cms();
    cms.operations = cms.operations.filter((o) => o !== "entries.restoreVersion");
    await open(cms);
    await pick(2);
    expect((await screen.findByTestId("history-differs")).textContent).toContain("Summary");
    expect(screen.queryByTestId("version-bring-back")).toBeNull();
    expect(screen.queryByTestId("history-bring-back")).toBeNull();
    expect(cms.restores).toEqual([]);
  });
});

const marker = (field: string, theirs: string, mine: string): Json => ({ field, base: null, published: "v-9", theirs, mine, at: "2026-11-29T08:00:00Z", locale: "en" });
const rect = { x: 100, y: 100, width: 200, height: 40 };

describe("two texts to decide between", () => {
  it("leads from Browse to the first at its field over the page, then to the next, and leaves the last open", async () => {
    const cms = new Cms();
    cms.markers = [marker("summary", "Kari's summary", "New summary"), marker("heading", "Kari's heading", "New heading")];
    const { say, sent } = await open(cms);
    fireEvent.click(await screen.findByRole("button", { name: "2 to resolve" }));
    await waitFor(() => expect(sent("aronia:opened").at(-1)).toMatchObject({ ref: { path: "heading", locale: "en" } }));
    say({ type: "aronia:region", path: "heading", rect });
    const surface = await screen.findByTestId("field-surface");
    expect(await within(surface).findByText("Kari Nordmann published a newer version")).toBeTruthy();
    expect(within(surface).getByText("Kari's heading")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(surface).getByRole("button", { name: "Use published" }));
    await waitFor(() => expect(sent("aronia:opened").at(-1)).toMatchObject({ ref: { path: "summary" } }));
    say({ type: "aronia:region", path: "summary", rect });
    expect(screen.getByRole("button", { name: "1 to resolve" })).toBeTruthy();
    fireEvent.click(within(await screen.findByRole("dialog", { name: "Summary" })).getByRole("button", { name: "Keep mine" }));
    await waitFor(() => expect(screen.queryByTestId("editor-decide")).toBeNull());
    expect(screen.getByRole("dialog", { name: "Summary" })).toBeTruthy();
    expect(cms.fields).toMatchObject({ heading: "Kari's heading", summary: "New summary" });
  });

  it("opens in the drawer where the page has no region of it", async () => {
    const cms = new Cms();
    cms.markers = [marker("summary", "Kari's summary", "New summary")];
    const { say, sent } = await open(cms);
    fireEvent.click(await screen.findByTestId("editor-decide"));
    await waitFor(() => expect(sent("aronia:opened").at(-1)).toMatchObject({ ref: { path: "summary" } }));
    say({ type: "aronia:region", path: "summary", rect: null });
    await waitFor(() => expect(screen.queryByTestId("field-surface")).toBeNull());
    expect(screen.getByTestId("editor-drawer").hidden).toBe(false);
    expect(within(screen.getByTestId("editor-drawer")).getByTestId("field-marker")).toBeTruthy();
  });

  it("opens the field a review names over the page, once the page is there", async () => {
    const cms = new Cms();
    cms.markers = [marker("summary", "Kari's summary", "New summary")];
    const { say, sent } = await open(cms, "&mode=edit&field=summary", null);
    expect(sent("aronia:opened")).toEqual([]);
    expect(screen.getByTestId("editor-drawer").hidden).toBe(true);
    say({ type: "aronia:ready", path: "/news/hello", features: FEATURES });
    await waitFor(() => expect(sent("aronia:opened").at(-1)).toMatchObject({ ref: { path: "summary" } }));
  });

  /** Someone else saves the heading and the summary while the person's own are on their way: two conflicts. */
  async function conflicted(search = "&mode=edit") {
    const cms = new Cms();
    const site = await open(cms, search);
    await openDrawer("fields");
    act(() => cms.save({ heading: "Kari's heading", summary: "Kari's summary" }));
    cms.late = true;
    fireEvent.change(screen.getByRole("textbox", { name: /^Heading/ }), { target: { value: "My heading" } });
    fireEvent.change(screen.getByRole("textbox", { name: /^Summary/ }), { target: { value: "My summary" } });
    await screen.findByRole("button", { name: "2 to resolve" }, { timeout: 4000 });
    return { cms, ...site };
  }
  const drawerField = (name: RegExp) => within(screen.getByTestId("editor-drawer")).getByRole<HTMLInputElement>("textbox", { name });

  it("never takes a key for a decision over the page: the field stays, nothing is saved, and Done with a third text is one", async () => {
    const { cms, say, sent } = await conflicted();
    fireEvent.click(screen.getByTestId("editor-drawer-toggle"));
    fireEvent.click(screen.getByRole("button", { name: "2 to resolve" }));
    await waitFor(() => expect(sent("aronia:opened").at(-1)).toMatchObject({ ref: { path: "heading" } }));
    say({ type: "aronia:region", path: "heading", rect });
    const surface = await screen.findByRole("dialog", { name: "Heading" });
    const input = within(surface).getByRole<HTMLInputElement>("textbox", { name: /^Heading/ });
    act(() => input.focus());
    fireEvent.change(input, { target: { value: "K" } });
    fireEvent.blur(input);
    act(() => input.focus());
    await act(() => new Promise((resolve) => setTimeout(resolve, 1200)));
    expect(screen.getByRole("dialog", { name: "Heading" })).toBe(surface);
    expect(document.activeElement).toBe(input);
    expect(input.value).toBe("K");
    // Both texts are still there to choose between, and theirs is still the one saved.
    expect(within(surface).getByText("My heading")).toBeTruthy();
    expect(within(surface).getByText("Kari's heading")).toBeTruthy();
    expect(screen.getByRole("button", { name: "2 to resolve" })).toBeTruthy();
    expect(cms.fields["heading"]).toBe("Kari's heading");
    expect(await axeViolations()).toEqual([]);
    fireEvent.change(input, { target: { value: "A third heading" } });
    fireEvent.click(within(surface).getByRole("button", { name: "Done" }));
    await waitFor(() => expect(cms.fields).toMatchObject({ heading: "A third heading", summary: "Kari's summary" }));
    await waitFor(() => expect(sent("aronia:opened").at(-1)).toMatchObject({ ref: { path: "summary" } }));
    expect(screen.getByRole("button", { name: "1 to resolve" })).toBeTruthy();
  });

  it("never takes a key for a decision in the drawer either, where a button keeps the third text", async () => {
    const { cms } = await conflicted();
    fireEvent.click(screen.getByRole("button", { name: "2 to resolve" }));
    const heading = drawerField(/^Heading/);
    await waitFor(() => expect(document.activeElement).toBe(heading));
    fireEvent.change(heading, { target: { value: "K" } });
    await act(() => new Promise((resolve) => setTimeout(resolve, 1200)));
    expect(document.activeElement).toBe(heading);
    expect(screen.getByRole("button", { name: "2 to resolve" })).toBeTruthy();
    expect(cms.fields["heading"]).toBe("Kari's heading");
    fireEvent.click(screen.getByRole("button", { name: "Keep current value" }));
    await waitFor(() => expect(document.activeElement).toBe(drawerField(/^Summary/)));
    await waitFor(() => expect(cms.fields["heading"]).toBe("K"), { timeout: 4000 });
  });

  it("takes neither a key nor closing the field for a decision about what a publish changed, but Done with a third text", async () => {
    const cms = new Cms();
    cms.markers = [marker("heading", "Kari's heading", "New heading"), marker("summary", "Kari's summary", "New summary")];
    const { say, sent } = await open(cms, "&mode=edit");
    const lead = async () => {
      fireEvent.click(await screen.findByRole("button", { name: "2 to resolve" }));
      await waitFor(() => expect(sent("aronia:opened").at(-1)).toMatchObject({ ref: { path: "heading" } }));
      say({ type: "aronia:region", path: "heading", rect });
      return screen.findByRole("dialog", { name: "Heading" });
    };
    let surface = await lead();
    fireEvent.click(within(surface).getByRole("button", { name: "Done" }));
    await waitFor(() => expect(screen.queryByTestId("field-surface")).toBeNull());
    expect(cms.markers).toHaveLength(2);
    surface = await lead();
    const input = within(surface).getByRole<HTMLInputElement>("textbox", { name: /^Heading/ });
    act(() => input.focus());
    fireEvent.change(input, { target: { value: "A third" } });
    await waitFor(() => expect(cms.fields["heading"]).toBe("A third"), { timeout: 4000 });
    expect(document.activeElement).toBe(input);
    expect(cms.markers).toHaveLength(2);
    fireEvent.click(within(surface).getByRole("button", { name: "Done" }));
    await waitFor(() => expect(cms.markers).toHaveLength(1));
    await waitFor(() => expect(sent("aronia:opened").at(-1)).toMatchObject({ ref: { path: "summary" } }));
    expect(cms.fields["heading"]).toBe("A third");
  });
});
