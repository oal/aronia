// The editor's tips and the guide's links (docs/spec/13-admin.md#tips, #help): each tip at its moment, in the words for who may
// publish and who must ask, once per person; and the chapter for what is open.
import { act, cleanup, fireEvent, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { TIP_PAUSE_MS } from "../src/editor/EditorTip.js";
import { chapterFor, GUIDE } from "../src/model/guide.js";
import { readTips, TIPS, tipsKey, writeTips } from "../src/model/tips.js";
import { accessOf, axeViolations, fakeHost, renderAt, sizeWindow, type Call, type Json } from "./harness.js";

const BASE = "/api/authoring/v1";
const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
const OTHER = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e78";
/** An entry without a page, which no page uses. */
const AUTHOR = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e79";
const REQUEST = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e22";
const PREVIEW = "https://www.example.com/__aronia/preview?path=/#token={token}";
const ME = "ola@example.com";
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;

const manifest: Json = {
  types: [{ key: "page", name: "Page", label: "Page", kind: "page", titleField: "heading", route: { pattern: "/{slug}" }, fields: [{ key: "heading", kind: "text", label: "Heading", required: true }, { key: "intro", kind: "text", label: "Intro" }] }, { key: "author", name: "Author", label: "Author", kind: "page", titleField: "heading", fields: [{ key: "heading", kind: "text", label: "Heading", required: true }] }],
  objects: [],
  enums: [],
  labels: {},
};
const operations = ["access.mine", "entries.find", "entries.get", "entries.whereUsed", "entries.update", "drafts.lease", "preview.createToken", "schema.get", "sites.list", "changesets.get", "changesets.list", "changesets.create", "changesets.addEntry", "changesets.requestReview"];

function host({ write = true, direct = true }: { write?: boolean; direct?: boolean } = {}) {
  const fields: { [key: string]: Json } = { heading: "Hello", intro: "Some text." };
  let revision = 2;
  let status = "published";
  const entry = (id: string): Json => ({
    id, type: "page", locale: null, fields,
    sys: { site: "main", version: null, revision, status, title: "Hello", url: "/hello", address: "/hello", locales: [], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: "2026-11-02T08:00:00Z", firstPublishedAt: "2026-11-02T08:00:00Z", parent: null, leases: [] },
  });
  const me: Json = { kind: "user", id: ME, client: null };
  return fakeHost(async (call) => {
    const path = pathOf(call);
    if (path === `${BASE}/entries/${AUTHOR}/references`) {
      await new Promise((resolve) => setTimeout(resolve, 250));
      return { status: 200, body: { items: [], next: null } };
    }
    if (path === `${BASE}/entries/${AUTHOR}`) {
      const page = entry(AUTHOR) as { sys: { [key: string]: Json } };
      return { status: 200, body: { ...page, type: "author", fields: { heading: "Ola" }, sys: { ...page.sys, url: null, address: null } } };
    }
    if (path === `${BASE}/access`) {
      const permissions = ["content.read", ...(write ? ["content.write"] : []), "content.publish"];
      return {
        status: 200,
        body: accessOf({ operations: [...operations.filter((o) => write || o !== "entries.update"), "entries.publish", "changesets.publish"], sites: [{ site: "main", types: ["page", "author"].map((type) => ({ type, permissions, publishDirectly: direct, publishApproval: direct ? null : "needed", readOnlyFields: [] })) }] }),
      };
    }
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    for (const id of [ID, OTHER]) {
      if (path !== `${BASE}/entries/${id}`) continue;
      if (call.method === "GET") return { status: 200, body: entry(id) };
      Object.assign(fields, (call.body as { set?: { [key: string]: Json } }).set);
      revision++;
      status = "changed";
      return { status: 200, body: { entry: entry(id), warnings: [] } };
    }
    if (path === `${BASE}/changesets/${REQUEST}`)
      return {
        status: 200,
        body: { id: REQUEST, title: "Spring issue", description: null, kind: "standard", state: "open", owner: me, publishAt: null, version: 1, contentHash: "c", createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-12-01T09:00:00Z", publishedAt: null, reviewRequestedAt: null, failure: null, conflicts: 0, entries: [], approvals: [] },
      };
    if (path.endsWith("/leases")) return { status: 200, body: { entry: ID, locale: null, changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (path.endsWith("/leases/release")) return { status: 200, body: { released: true } };
    if (path === `${BASE}/preview-tokens`) return { status: 201, body: { token: { id: "t1", kind: "preview", name: "Preview", display: "arp_abc…", user: null, client: null, agent: false, scopes: [], roles: [], site: "main", createdAt: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T11:00:00Z" }, secret: "arp_abcdefghijklmnop" } };
    return undefined;
  });
}

const open = (fake = host(), search = "", languages?: string[]) => renderAt(`/admin/entries/${ID}${search}`, fake, { previewUrl: PREVIEW, ...(languages ? { browserLanguages: languages } : {}) });
const tip = () => screen.queryByTestId("editor-tip");
const shownTip = () => tip()?.getAttribute("data-tip-shown") ?? null;
const close = () => fireEvent.click(screen.getByRole("button", { name: "Got it" }));
const settled = () => act(() => new Promise((resolve) => setTimeout(resolve, 150)));

async function type(value: string) {
  const heading = await waitFor(() => {
    const input = document.querySelector<HTMLInputElement>('[data-path="heading"] input');
    expect(input).not.toBeNull();
    return input!;
  });
  fireEvent.change(heading, { target: { value } });
  await waitFor(() => expect(screen.getByTestId("save-state").getAttribute("data-state")).toBe("saved"), { timeout: 5000 });
}

beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
  document.documentElement.lang = "en";
});

describe("the editor's tips", () => {
  it("says how to change the page until the person presses Edit, and never again", async () => {
    open();
    await waitFor(() => expect(shownTip()).toBe("edit"));
    expect(tip()!.textContent).toContain("Choose Edit, then click the text you want to change.");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(screen.getByTestId("editor-mode-edit"));
    await waitFor(() => expect(tip()).toBeNull());
    expect(readTips(ME)).toEqual(["edit"]);
    fireEvent.click(screen.getByTestId("editor-mode-browse"));
    await waitFor(() => expect(screen.getByTestId("entry-editor").getAttribute("data-mode")).toBe("browse"));
    expect(tip()).toBeNull();
  });

  it("is closed for the next entry and the next load too, and gives the focus to the button it is about", async () => {
    const { router } = open();
    await waitFor(() => expect(shownTip()).toBe("edit"));
    screen.getByRole("button", { name: "Got it" }).focus();
    close();
    expect(tip()).toBeNull();
    expect(document.activeElement).toBe(screen.getByTestId("editor-mode-edit"));
    await act(() => router.navigate({ to: "/entries/$id", params: { id: OTHER }, search: {} }));
    await screen.findByTestId("editor-mode-edit");
    await settled();
    expect(tip()).toBeNull();
  });

  it("says nothing to someone who can only read", async () => {
    open(host({ write: false }));
    await screen.findByTestId("read-only-state");
    await settled();
    expect(tip()).toBeNull();
  });

  it("says that a saved change isn't live, once the person pauses, and not after they pressed Publish", async () => {
    writeTips(ME, ["edit"]);
    open(host(), "?mode=edit");
    await type("Hello again");
    expect(tip()).toBeNull();
    await waitFor(() => expect(shownTip()).toBe("publish"), { timeout: TIP_PAUSE_MS + 3000 });
    expect(tip()!.textContent).toContain("Visitors see your changes when you publish them.");
    // It stays while they write on.
    await type("Hello once more");
    expect(shownTip()).toBe("publish");
    fireEvent.click(screen.getByTestId("editor-publish"));
    await waitFor(() => expect(tip()).toBeNull());
    expect(readTips(ME)).toContain("publish");
  });

  it("tells someone whose changes need an approval to request it", async () => {
    writeTips(ME, ["edit"]);
    open(host({ direct: false }), "?mode=edit");
    await type("Hello again");
    await waitFor(() => expect(shownTip()).toBe("publish"), { timeout: TIP_PAUSE_MS + 3000 });
    expect(screen.getByTestId("editor-publish").textContent).toContain("Request approval");
    expect(tip()!.textContent).toContain("Request approval when you are done.");
  });

  it("explains a request first, then how to edit, one at a time", async () => {
    open(host(), `?changeset=${REQUEST}`);
    await waitFor(() => expect(shownTip()).toBe("request"));
    expect(tip()!.textContent).toContain("You are working in Spring issue");
    close();
    expect(shownTip()).toBe("edit");
  });

  it("says nothing of Edit to someone who used it before its tip came", async () => {
    open(host(), `?changeset=${REQUEST}`);
    await waitFor(() => expect(shownTip()).toBe("request"));
    fireEvent.click(screen.getByTestId("editor-mode-edit"));
    await waitFor(() => expect(screen.getByTestId("entry-editor").getAttribute("data-mode")).toBe("edit"));
    fireEvent.click(screen.getByTestId("editor-mode-browse"));
    await waitFor(() => expect(screen.getByTestId("entry-editor").getAttribute("data-mode")).toBe("browse"));
    close();
    expect(tip()).toBeNull();
  });

  it("says nothing of Edit for an entry without a page, and still does for the next page", async () => {
    const { router } = renderAt(`/admin/entries/${AUTHOR}`, host(), { previewUrl: PREVIEW });
    const shown: (string | null)[] = [];
    await waitFor(() => {
      shown.push(shownTip());
      expect(screen.getByTestId("entry-editor").getAttribute("data-stage")).toBe("form");
    });
    await settled();
    expect([...shown, shownTip()].filter((tip) => tip !== null)).toEqual([]);
    expect(readTips(ME)).toEqual([]);
    await act(() => router.navigate({ to: "/entries/$id", params: { id: ID }, search: {} }));
    await waitFor(() => expect(shownTip()).toBe("edit"));
  });

  it("waits while a dialog is open, and comes when it closes", async () => {
    writeTips(ME, ["edit"]);
    open(host(), "?mode=edit");
    await type("Hello again");
    fireEvent.click(screen.getByTestId("working-in"));
    fireEvent.click(await screen.findByRole("menuitem", { name: "New request…" }));
    await screen.findByRole("dialog", { name: "New request" });
    await act(() => new Promise((resolve) => setTimeout(resolve, TIP_PAUSE_MS + 300)));
    expect(tip()).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(shownTip()).toBe("publish"), { timeout: 3000 });
  });

  it("stays closed for the next entry where the browser keeps nothing", async () => {
    const setItem = vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => {
      throw new Error("no storage");
    });
    try {
      const { router } = open();
      await waitFor(() => expect(shownTip()).toBe("edit"));
      close();
      await act(() => router.navigate({ to: "/entries/$id", params: { id: OTHER }, search: {} }));
      await screen.findByTestId("editor-mode-edit");
      await settled();
      expect(tip()).toBeNull();
    } finally {
      setItem.mockRestore();
      writeTips(ME, []);
    }
  });

  it("follows another tab of the browser", async () => {
    open();
    await waitFor(() => expect(shownTip()).toBe("edit"));
    writeTips(ME, TIPS);
    act(() => void window.dispatchEvent(new StorageEvent("storage", { key: tipsKey(ME) })));
    expect(tip()).toBeNull();
  });

  it("speaks Norwegian", async () => {
    open(host(), "", ["nb-NO"]);
    await waitFor(() => expect(tip()?.textContent).toContain("Velg Rediger, og klikk på teksten du vil endre."));
  });
});

describe("what was kept of the tips", () => {
  it("is read per person, without what isn't a tip", () => {
    localStorage.setItem(tipsKey(ME), JSON.stringify(["request", "other", 3]));
    expect(readTips(ME)).toEqual(["request"]);
    expect(readTips("kari@example.com")).toEqual([]);
    localStorage.setItem(tipsKey(ME), "{");
    expect(readTips(ME)).toEqual([]);
  });
});

describe("the guide's chapter", () => {
  it.each([
    ["/admin/entries/1", "/editor"],
    ["/admin/content/types/article", "/content"],
    ["/assets", "/media"],
    ["/admin/changesets/1", "/review"],
    ["/admin/settings/passkeys", "#your-settings"],
  ])("for %s is %s", (path, page) => {
    expect(chapterFor(path)?.href).toBe(`${GUIDE}${page}`);
  });

  it.each(["/admin", "/admin/", "/", "/admin/forms", "/admin/contents"])("isn't there for %s", (path) => {
    expect(chapterFor(path)).toBeNull();
  });
});
