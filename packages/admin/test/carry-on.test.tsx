// A changeset that closes under a writer: what isn't saved goes on in the shared draft, in the same form.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { dropText, readText } from "../src/model/keptText.js";
import { accessOf, axeViolations, fakeHost, problem, renderAt, type Json } from "./harness.js";

const ID = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90";
const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
const BASE = "/api/authoring/v1";
const ME = "ola@example.com";
const manifest = {
  version: 1,
  types: [
    {
      key: "note",
      kind: "content",
      label: "Note",
      fields: [
        { key: "heading", kind: "text", label: "Heading", localized: true },
        { key: "summary", kind: "text", label: "Summary", localized: true, multiLine: true },
      ],
    },
  ],
  components: [],
  objects: [],
};

type Fields = { [key: string]: Json };

/** Another look at the changeset, as when the person comes back to the tab. */
const looks = () => act(() => void document.dispatchEvent(new Event("visibilitychange", { bubbles: true })));

/** A host where the entry is in a changeset, which `close` finishes and `takeOut` takes it out of. `paged`: it has a page, so there is Browse. */
function site({ created = false, named = false, paged = false } = {}) {
  const start: Fields = { heading: "Hello", summary: "Old summary" };
  const state = {
    shared: { fields: { ...start } as Fields, revision: 2, status: "published" },
    inside: { fields: { ...start, summary: "In the request" } as Fields, revision: 5 },
    changeset: "open",
    out: false,
    /** The person may write in the changeset only. */
    mayWriteShared: true,
    /** Someone else has the shared draft open, and the host refuses writes there until it is taken over. */
    held: false,
    /** Someone else has the entry open in the changeset. */
    heldInside: false,
    /** Who took the lease over in the changeset, the newest first. */
    takeovers: [] as string[],
    /** Anna asked for the shared draft a moment after it was read: only the answer to a claim names her. */
    unheard: false,
    /** It only warns about the lease, as a host does unless it is set to refuse. */
    warns: false,
    writes: [] as { changeset: string | null; set: Fields }[],
  };
  /** Anna's lease on the entry's part in a layer: its reads name it, as an answer to a claim does. */
  const annas = (layer: string | null): Json => ({ locale: "en", layer, field: null, actor: { kind: "user", id: "anna@example.com", client: null }, name: "Anna", since: "2026-11-29T09:58:00Z", expiresAt: "2099-11-29T10:03:00Z" });
  const body = (fields: Fields, revision: number, status: string): Json => ({
    id: ID,
    type: "note",
    locale: "en",
    sys: { site: "main", version: null, revision, status, title: String(fields["heading"]), url: null, locales: ["en"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: "2026-11-02T08:00:00Z", firstPublishedAt: null, parent: null, leases: status === "inside" ? (state.heldInside ? [annas(CS)] : []) : state.held && !state.unheard ? [annas(null)] : [], ...(state.mayWriteShared || status === "inside" ? {} : { rights: { variant: ["content.read"], invariant: ["content.read"] } }) },
    fields,
  });
  const read = (changeset: string | null) => (changeset && !state.out ? body(state.inside.fields, state.inside.revision, "inside") : body(state.shared.fields, state.shared.revision, state.shared.status));
  const fake = fakeHost((call) => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname;
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations: ["access.mine", "entries.get", "entries.update", "drafts.lease", "drafts.checkpoint", "changesets.get", "entries.versions", "changesets.list", "schema.get", "sites.list", ...(paged ? ["preview.createToken"] : [])] }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: paged ? { ...manifest, types: manifest.types.map((type) => ({ ...type, route: { pattern: "/notes/{slug}" } })) } : manifest } };
    if (path === `${BASE}/changesets/${CS}`) return { status: 200, body: { id: CS, kind: "manual", state: state.changeset, title: "Spring campaign", description: null, entries: named && state.changeset !== "published" ? [{ id: ID, type: "note", title: "Hello", parts: [{ locale: "en", action: "publish", revision: 5 }] }] : [], approvals: [], owner: null, publishAt: null } };
    if (path === `${BASE}/entries/${ID}/events`) return { status: 200, body: { items: state.out ? [{ id: "x", type: "changeset.entryRemoved", changeset: CS, actor: null, at: "2026-11-29T09:01:00Z", payload: { entry: ID, parts: [null, "en"], from: null } }] : state.takeovers.map((id, n) => ({ id: `t${n}`, type: "draft.leaseTakenOver", changeset: CS, actor: { kind: "user", id, client: null }, at: "2026-11-29T09:01:00Z", payload: { locale: "en", from: null, since: "2026-11-29T09:00:00Z" } })), next: null } };
    // A published changeset names no entries any more. What it published is in their history.
    if (path === `${BASE}/entries/${ID}/versions`)
      return { status: 200, body: { items: state.changeset === "published" && named ? [{ id: "v2", number: 2, locale: "en", kind: "published", reason: null, note: null, changeset: CS, actor: { kind: "user", id: ME, client: null, name: "Ola" }, createdAt: "2026-11-29T09:02:00Z", parents: [], current: true }] : [], next: null } };
    if (path === `${BASE}/entries/${ID}/checkpoints`) return { status: 201, body: { entry: ID, versions: [] } };
    if (path === `${BASE}/entries/${ID}/leases`) {
      const { changeset = null, takeOver = false } = call.body as { changeset?: string | null; takeOver?: boolean };
      if (takeOver && changeset === null) state.held = false;
      else if (takeOver) {
        state.heldInside = false;
        state.takeovers.unshift(ME);
      }
      const theirs = changeset === null ? state.held : state.heldInside;
      const actor = { kind: "user", id: theirs ? "anna@example.com" : ME, client: null };
      return { status: 200, body: { entry: ID, locale: "en", changeset, held: !theirs, lease: { locale: "en", layer: changeset, actor, name: theirs ? "Anna" : "Ola", since: "2026-11-29T09:58:00Z", expiresAt: "2099-11-29T10:03:00Z" }, takenOver: false, renewAfter: 30 } };
    }
    if (path === `${BASE}/entries/${ID}/leases/release`) return { status: 200, body: { released: true } };
    if (path !== `${BASE}/entries/${ID}`) return undefined;
    if (call.method === "GET") {
      const changeset = url.searchParams.get("changeset");
      return created && !changeset ? problem(404, "not_found", "entry", "There is no such entry.", "Check the id.") : { status: 200, body: read(changeset) };
    }
    const { changeset = null, set = {}, baseRevision } = call.body as { changeset?: string | null; set?: Fields; baseRevision: number };
    state.writes.push({ changeset, set });
    if (changeset && state.changeset !== "open") return problem(409, "conflict", "changesetNotOpen", "The request isn't open.", "Work in an open changeset.");
    if (!changeset && !state.mayWriteShared) return problem(403, "refused", "missingPermission", "You may not write here.", "Ask for the permission.");
    if (!changeset && state.held && !state.warns) return problem(409, "refused", "draftLeased", "Anna is editing it.", "Take it over.");
    const layer = changeset && !state.out ? state.inside : state.shared;
    if (baseRevision !== layer.revision) return problem(409, "conflict", "revisionMismatch", "Read in another view.", "Read it again.");
    layer.fields = { ...layer.fields, ...set };
    layer.revision++;
    if (!changeset) state.shared.status = "changed";
    // The write's answer warns of her, and the next read names her.
    const warned = !changeset && state.held;
    if (warned) state.unheard = false;
    return { status: 200, body: { entry: read(changeset), warnings: warned ? [{ code: "leasedBy", path: null, message: "Anna is editing this." }] : [] } };
  });
  return {
    state,
    fake,
    close(how: string) {
      state.changeset = how;
      if (how === "published") state.shared = { fields: { ...state.inside.fields }, revision: 9, status: "published" };
    },
  };
}

const field = (name: string) => screen.findByRole("textbox", { name });
const inSaved = (state: ReturnType<typeof site>["state"]) => state.writes.filter((w) => w.changeset === null).map((w) => w.set);

async function open(s: ReturnType<typeof site>) {
  sessionStorage.setItem("aronia:working-in", CS);
  renderAt(`/admin/entries/${ID}?locale=en&changeset=${CS}`, s.fake);
  const summary = (await field("Summary")) as HTMLTextAreaElement;
  await waitFor(() => expect(summary.value).toBe("In the request"));
  return summary;
}

// The form saves a second after the typing, more than once here, and a busy machine takes its time.
vi.setConfig({ testTimeout: 30_000 });
beforeEach(() => {
  sessionStorage.clear();
  localStorage.clear();
});
afterEach(cleanup);

describe("a request that closes while someone writes in it", () => {
  it.each([
    ["published", "“Spring campaign” was published before your latest edits were saved"],
    ["scheduled", "“Spring campaign” was scheduled before your latest edits were saved"],
    ["abandoned", "“Spring campaign” was abandoned before your latest edits were saved"],
  ])("goes on in the draft when it is %s, in the same field", async (how, title) => {
    const s = site();
    if (how !== "published") s.state.inside.fields = { ...s.state.shared.fields };
    sessionStorage.setItem("aronia:working-in", CS);
    renderAt(`/admin/entries/${ID}?locale=en&changeset=${CS}`, s.fake);
    const summary = (await field("Summary")) as HTMLTextAreaElement;
    summary.focus();
    s.close(how);
    fireEvent.change(summary, { target: { value: "My last words" } });
    const note = await screen.findByTestId("editor-carried", {}, { timeout: 10_000 });
    expect(note.textContent).toContain(title);
    await waitFor(() => expect(note.dataset["saved"]).toBe("true"), { timeout: 10_000 });
    expect(note.textContent).toContain("Saved in a new draft here (not yet published).");
    expect(inSaved(s.state)).toEqual([{ summary: "My last words" }]);
    // The same field, with the caret still in it, and nobody was asked anything.
    expect(document.activeElement).toBe(summary);
    expect(summary.isConnected).toBe(true);
    expect(summary.value).toBe("My last words");
    expect(screen.queryByTestId("leave-dialog")).toBeNull();
    expect(screen.queryByTestId("working-closed")).toBeNull();
    await waitFor(() => expect(screen.getByTestId("working-in").dataset["layer"]).toBe("shared"));
    expect(sessionStorage.getItem("aronia:working-in")).toBeNull();
    expect(readText(ME, ID, "en")).toBeNull();
    expect(await axeViolations()).toEqual([]);
    // What is typed next goes there too.
    fireEvent.change(summary, { target: { value: "My last words, and more" } });
    await waitFor(() => expect(inSaved(s.state).at(-1)).toEqual({ summary: "My last words, and more" }), { timeout: 10_000 });
  });

  it("moves the form to the shared draft by itself when nothing is unsaved, and says that the entry is live", async () => {
    const s = site({ named: true });
    const summary = await open(s);
    s.close("publishing");
    looks();
    await waitFor(() => expect(s.fake.calls.filter((c) => c.path.includes(`/changesets/${CS}`)).length).toBeGreaterThan(1));
    s.close("published");
    const note = await screen.findByTestId("editor-carried", {}, { timeout: 10_000 });
    expect(note.textContent).toContain("“Hello” is live");
    expect(note.textContent).toContain("Further edits are saved as a draft and go live when published.");
    expect(note.dataset["tone"]).toBe("good");
    expect(screen.queryByRole("alert")).toBeNull();
    expect(screen.queryByTestId("working-closed")).toBeNull();
    await waitFor(() => expect(screen.getByTestId("working-in").dataset["layer"]).toBe("shared"));
    expect(summary.isConnected).toBe(true);
    expect(s.state.writes).toEqual([]);
    expect(await axeViolations()).toEqual([]);
    fireEvent.change(summary, { target: { value: "The next words" } });
    await waitFor(() => expect(inSaved(s.state)).toEqual([{ summary: "The next words" }]), { timeout: 10_000 });
  });

  it("claims the field the person writes in again in the shared draft, when the changeset is published", async () => {
    const s = site({ named: true });
    const summary = await open(s);
    const claims = (end: string) => s.fake.calls.filter((c) => c.path.endsWith(end)).map((c) => c.body);
    act(() => summary.focus());
    fireEvent.change(summary, { target: { value: "Words in the request" } });
    await waitFor(() => expect(claims("/leases")).toEqual([{ locale: "en", changeset: CS, field: "summary" }]));
    await waitFor(() => expect(s.state.inside.fields["summary"]).toBe("Words in the request"), { timeout: 10_000 });
    s.close("published");
    looks();
    await waitFor(() => expect(screen.getByTestId("working-in").dataset["layer"]).toBe("shared"), { timeout: 10_000 });
    await waitFor(() => expect(claims("/leases").at(-1)).toEqual({ locale: "en", target: "shared", field: "summary" }));
    expect(claims("/leases/release")).toEqual([{ locale: "en", changeset: CS, field: "summary" }]);
    expect(summary.readOnly).toBe(false);
  });

  it("leaves it with the other person when they took it back, also when this form hasn't heard of that", async () => {
    const s = site({ named: true });
    s.state.heldInside = true;
    const summary = await open(s);
    await waitFor(() => expect(summary.readOnly).toBe(true));
    fireEvent.click(await screen.findByRole("button", { name: "Take over" }));
    await waitFor(() => expect(summary.readOnly).toBe(false), { timeout: 10_000 });
    // Anna takes it back, and the changeset is published before this form asks again. Anna's form moves first, and gives
    // the lease in the changeset up.
    s.state.takeovers.unshift("anna@example.com");
    s.state.held = true;
    s.close("published");
    looks();
    await waitFor(() => expect(screen.getByTestId("working-in").dataset["layer"]).toBe("shared"), { timeout: 10_000 });
    await waitFor(() => expect(summary.readOnly).toBe(true), { timeout: 10_000 });
    await act(() => new Promise((r) => setTimeout(r, 500)));
    expect(s.state.held).toBe(true);
  });

  it("leaves it with the other person when this one stopped editing after taking over", async () => {
    const s = site({ named: true, paged: true });
    s.state.heldInside = true;
    sessionStorage.setItem("aronia:working-in", CS);
    renderAt(`/admin/entries/${ID}?locale=en&changeset=${CS}&mode=edit`, s.fake, { previewUrl: "https://www.example.com/__aronia/preview?path=/#token={token}" });
    fireEvent.click(await screen.findByRole("button", { name: "Take over" }));
    await waitFor(() => expect(s.state.heldInside).toBe(false));
    await waitFor(() => expect(screen.queryByRole("button", { name: "Take over" })).toBeNull(), { timeout: 10_000 });
    // That gives the lease up, and nobody took it over: Anna's form asks again, and has it in the shared draft later.
    fireEvent.click(screen.getByTestId("editor-mode-browse"));
    await act(() => new Promise((r) => setTimeout(r, 200)));
    s.state.held = true;
    s.close("published");
    looks();
    await waitFor(() => expect(screen.getByTestId("working-in").dataset["layer"]).toBe("shared"), { timeout: 10_000 });
    await act(() => new Promise((r) => setTimeout(r, 500)));
    fireEvent.click(screen.getByTestId("editor-mode-edit"));
    await screen.findByRole("button", { name: "Take over" }, { timeout: 10_000 });
    await act(() => new Promise((r) => setTimeout(r, 500)));
    expect(s.state.held).toBe(true);
  });

  it("leaves the lease with someone the person never took over from", async () => {
    const s = site({ named: true });
    const summary = await open(s);
    s.state.held = true;
    s.close("published");
    looks();
    await waitFor(() => expect(screen.getByTestId("working-in").dataset["layer"]).toBe("shared"), { timeout: 10_000 });
    await waitFor(() => expect(summary.readOnly).toBe(true), { timeout: 10_000 });
    await act(() => new Promise((r) => setTimeout(r, 500)));
    expect(s.state.held).toBe(true);
  });

  it("keeps the notice of its own for one that was closed without being published", async () => {
    const s = site({ named: true });
    await open(s);
    s.close("abandoned");
    looks();
    const closed = await screen.findByTestId("working-closed", {}, { timeout: 10_000 });
    expect(closed.textContent).toContain("is abandoned and no longer accepts edits.");
    expect(screen.queryByTestId("editor-carried")).toBeNull();
  });

  it("goes on there when the entry is taken out, without putting it back in the changeset", async () => {
    const s = site();
    const summary = await open(s);
    s.state.shared.fields = { ...s.state.inside.fields };
    s.state.out = true;
    fireEvent.change(summary, { target: { value: "My last words" } });
    const note = await screen.findByTestId("editor-carried", {}, { timeout: 10_000 });
    expect(note.textContent).toContain("Removed from “Spring campaign” before your latest edits were saved");
    await waitFor(() => expect(inSaved(s.state)).toEqual([{ summary: "My last words" }]), { timeout: 10_000 });
    expect(s.state.writes.filter((w) => w.changeset === CS)).toHaveLength(1);
  });

  it("asks which text to keep when the shared draft has another one, and keeps it in this browser until then", async () => {
    const s = site();
    const summary = await open(s);
    s.close("published");
    s.state.shared = { fields: { heading: "Hello", summary: "Anna's words" }, revision: 11, status: "changed" };
    fireEvent.change(summary, { target: { value: "My last words" } });
    const conflict = await screen.findByTestId("field-conflict", {}, { timeout: 10_000 });
    expect(conflict.textContent).toContain("The draft has a different value here.");
    expect(conflict.textContent).toContain("Anna's words");
    expect(conflict.textContent).toContain("My last words");
    const note = screen.getByTestId("editor-carried");
    expect(note.textContent).toContain("Not saved yet.");
    expect(inSaved(s.state)).toEqual([]);
    expect(readText(ME, ID, "en")).toMatchObject({ from: { title: "Spring campaign", by: "published" }, changes: [{ path: "summary", value: "My last words" }] });
    fireEvent.click(within(conflict).getByRole("button", { name: "Keep mine" }));
    await waitFor(() => expect(inSaved(s.state)).toEqual([{ summary: "My last words" }]), { timeout: 10_000 });
    await waitFor(() => expect(readText(ME, ID, "en")).toBeNull());
  });

  it.each([
    ["may not write there", "mayNotWrite", "You don't have write access here, so your changes can't replace the saved version. Copy your text or ask an editor to apply it."],
    ["finds someone else editing there", "held", "Someone else is editing this. Take over editing first, then resolve the conflict."],
  ])("says why the person's text can't be kept when the person %s", async (_, why, words) => {
    const s = site();
    const summary = await open(s);
    s.close("published");
    s.state.shared = { fields: { heading: "Hello", summary: "Anna's words" }, revision: 11, status: "changed" };
    if (why === "held") s.state.held = true;
    else s.state.mayWriteShared = false;
    fireEvent.change(summary, { target: { value: "My last words" } });
    const conflict = await screen.findByTestId("field-conflict", {}, { timeout: 10_000 });
    await waitFor(() => expect(conflict.textContent).toContain(words), { timeout: 10_000 });
    expect(conflict.textContent).toContain("My last words");
    expect(within(conflict).queryAllByRole("button").map((b) => b.textContent)).toEqual(why === "held" ? ["Use theirs"] : []);
    dropText(ME, ID, "en");
  });

  it("has the text again after a reload, and saves it", async () => {
    const s = site();
    s.close("published");
    localStorage.setItem(`aronia:unsaved:${ME}:${ID}:en`, JSON.stringify({ changes: [{ kind: "set", path: "summary", value: "My last words", base: "In the request" }], from: { id: CS, title: "Spring campaign", by: "published" } }));
    renderAt(`/admin/entries/${ID}?locale=en`, s.fake);
    await waitFor(async () => expect(((await field("Summary")) as HTMLTextAreaElement).value).toBe("My last words"));
    expect((await screen.findByTestId("editor-carried")).textContent).toContain("Spring campaign");
    await waitFor(() => expect(inSaved(s.state)).toEqual([{ summary: "My last words" }]), { timeout: 10_000 });
    await waitFor(() => expect(readText(ME, ID, "en")).toBeNull());
  });

  it("keeps the text on the screen and in this browser where there is no shared draft to go to", async () => {
    const s = site({ created: true });
    const summary = await open(s);
    s.close("abandoned");
    fireEvent.change(summary, { target: { value: "My last words" } });
    await screen.findByTestId("working-closed", {}, { timeout: 10_000 });
    expect(summary.value).toBe("My last words");
    expect(screen.queryByTestId("editor-carried")).toBeNull();
    expect(readText(ME, ID, "en")?.changes).toMatchObject([{ path: "summary", value: "My last words" }]);
    dropText(ME, ID, "en");
  });

  const stays = (summary: HTMLTextAreaElement) => {
    expect(summary.isConnected).toBe(true);
    expect(summary.value).toBe("My last words");
    expect(readText(ME, ID, "en")?.changes).toMatchObject([{ path: "summary", value: "My last words" }]);
  };

  it("keeps the text on the screen and in this browser when the person may not write the shared draft, and says what to do", async () => {
    const s = site();
    const summary = await open(s);
    s.close("published");
    s.state.mayWriteShared = false;
    fireEvent.change(summary, { target: { value: "My last words" } });
    const note = await screen.findByTestId("editor-carried", {}, { timeout: 10_000 });
    await waitFor(() => expect(note.textContent).toContain("You don't have permission to edit the draft, so your edits weren't saved. Copy them or ask an editor to apply them."), { timeout: 10_000 });
    stays(summary);
    expect(s.state.shared.fields["summary"]).toBe("In the request");
    // Nothing to try again: it would be refused again.
    expect(screen.queryByTestId("unsaved-changes")).toBeNull();
    dropText(ME, ID, "en");
  });

  it("keeps it there while someone else has the shared draft open, and saves it when the person takes over", async () => {
    const s = site();
    const summary = await open(s);
    s.close("published");
    s.state.held = true;
    fireEvent.change(summary, { target: { value: "My last words" } });
    const note = await screen.findByTestId("editor-carried", {}, { timeout: 10_000 });
    await waitFor(() => expect(note.textContent).toContain("Anna is editing the draft, so your edits weren't saved yet. Take over editing to save them."), { timeout: 10_000 });
    stays(summary);
    expect(s.state.shared.fields["summary"]).toBe("In the request");
    expect(screen.queryByTestId("unsaved-changes")).toBeNull();
    fireEvent.click(within(screen.getByTestId("lease-other")).getByRole("button", { name: "Take over" }));
    await waitFor(() => expect(s.state.shared.fields["summary"]).toBe("My last words"), { timeout: 10_000 });
    await waitFor(() => expect(readText(ME, ID, "en")).toBeNull());
    expect(summary.value).toBe("My last words");
  });

  it("saves it at once while someone else has the shared draft open, where the host only warns about that", async () => {
    const s = site();
    const summary = await open(s);
    s.close("published");
    Object.assign(s.state, { held: true, unheard: true, warns: true });
    fireEvent.change(summary, { target: { value: "My last words" } });
    await screen.findByTestId("lease-other", {}, { timeout: 10_000 });
    await waitFor(() => expect(s.state.shared.fields["summary"]).toBe("My last words"), { timeout: 10_000 });
    await waitFor(() => expect(screen.getByTestId("editor-carried").dataset["saved"]).toBe("true"), { timeout: 10_000 });
    expect(summary.value).toBe("My last words");
  });
});
