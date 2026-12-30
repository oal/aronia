// A changeset that closes under a writer: what isn't saved goes on in the shared draft, in the same form.
import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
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

/** A host where the entry is in a changeset, which `close` finishes and `takeOut` takes it out of. */
function site({ created = false } = {}) {
  const start: Fields = { heading: "Hello", summary: "Old summary" };
  const state = {
    shared: { fields: { ...start } as Fields, revision: 2, status: "published" },
    inside: { fields: { ...start, summary: "In the request" } as Fields, revision: 5 },
    changeset: "open",
    out: false,
    writes: [] as { changeset: string | null; set: Fields }[],
  };
  const body = (fields: Fields, revision: number, status: string): Json => ({
    id: ID,
    type: "note",
    locale: "en",
    sys: { site: "main", version: null, revision, status, title: String(fields["heading"]), url: null, locales: ["en"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: "2026-11-02T08:00:00Z", firstPublishedAt: null, parent: null, leases: [] },
    fields,
  });
  const read = (changeset: string | null) => (changeset && !state.out ? body(state.inside.fields, state.inside.revision, "changed") : body(state.shared.fields, state.shared.revision, state.shared.status));
  const fake = fakeHost((call) => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname;
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations: ["access.mine", "entries.get", "entries.update", "drafts.lease", "drafts.checkpoint", "changesets.get", "changesets.list", "schema.get", "sites.list"] }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === `${BASE}/changesets/${CS}`) return { status: 200, body: { id: CS, kind: "manual", state: state.changeset, title: "Spring campaign", description: null, entries: [], approvals: [], owner: null, publishAt: null } };
    if (path === `${BASE}/entries/${ID}/events`) return { status: 200, body: { items: state.out ? [{ id: "x", type: "changeset.entryRemoved", changeset: CS, actor: null, at: "2026-11-29T09:01:00Z", payload: { entry: ID, parts: [null, "en"], from: null } }] : [], next: null } };
    if (path !== `${BASE}/entries/${ID}`) return undefined;
    if (call.method === "GET") {
      const changeset = url.searchParams.get("changeset");
      return created && !changeset ? problem(404, "not_found", "entry", "There is no such entry.", "Check the id.") : { status: 200, body: read(changeset) };
    }
    const { changeset = null, set = {}, baseRevision } = call.body as { changeset?: string | null; set?: Fields; baseRevision: number };
    state.writes.push({ changeset, set });
    if (changeset && state.changeset !== "open") return problem(409, "conflict", "changesetNotOpen", "The changeset isn't open.", "Work in an open changeset.");
    const layer = changeset && !state.out ? state.inside : state.shared;
    if (baseRevision !== layer.revision) return problem(409, "conflict", "revisionMismatch", "Read in another view.", "Read it again.");
    layer.fields = { ...layer.fields, ...set };
    layer.revision++;
    if (!changeset) state.shared.status = "changed";
    return { status: 200, body: { entry: read(changeset), warnings: [] } };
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

beforeEach(() => {
  sessionStorage.clear();
  localStorage.clear();
});
afterEach(cleanup);

describe("a changeset that closes while someone writes in it", () => {
  it.each([
    ["published", "“Spring campaign” was published without your last words"],
    ["scheduled", "“Spring campaign” was scheduled without your last words"],
    ["abandoned", "“Spring campaign” was discarded before your last words were saved"],
  ])("goes on in the shared draft when it is %s, in the same field", async (how, title) => {
    const s = site();
    if (how !== "published") s.state.inside.fields = { ...s.state.shared.fields };
    sessionStorage.setItem("aronia:working-in", CS);
    renderAt(`/admin/entries/${ID}?locale=en&changeset=${CS}`, s.fake);
    const summary = (await field("Summary")) as HTMLTextAreaElement;
    summary.focus();
    s.close(how);
    fireEvent.change(summary, { target: { value: "My last words" } });
    const note = await screen.findByTestId("editor-carried", {}, { timeout: 5000 });
    expect(note.textContent).toContain(title);
    await waitFor(() => expect(note.dataset["saved"]).toBe("true"), { timeout: 5000 });
    expect(note.textContent).toContain("They are now in a new draft here, which isn't on the site yet.");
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
    await waitFor(() => expect(inSaved(s.state).at(-1)).toEqual({ summary: "My last words, and more" }), { timeout: 5000 });
  });

  it("goes on there when the entry is taken out, without putting it back in the changeset", async () => {
    const s = site();
    const summary = await open(s);
    s.state.shared.fields = { ...s.state.inside.fields };
    s.state.out = true;
    fireEvent.change(summary, { target: { value: "My last words" } });
    const note = await screen.findByTestId("editor-carried", {}, { timeout: 5000 });
    expect(note.textContent).toContain("This was taken out of “Spring campaign” before your last words were saved");
    await waitFor(() => expect(inSaved(s.state)).toEqual([{ summary: "My last words" }]), { timeout: 5000 });
    expect(s.state.writes.filter((w) => w.changeset === CS)).toHaveLength(1);
  });

  it("asks which text to keep when the shared draft has another one, and keeps it in this browser until then", async () => {
    const s = site();
    const summary = await open(s);
    s.close("published");
    s.state.shared = { fields: { heading: "Hello", summary: "Anna's words" }, revision: 11, status: "changed" };
    fireEvent.change(summary, { target: { value: "My last words" } });
    const conflict = await screen.findByTestId("field-conflict", {}, { timeout: 5000 });
    expect(conflict.textContent).toContain("The shared draft has something else here.");
    expect(conflict.textContent).toContain("Anna's words");
    expect(conflict.textContent).toContain("My last words");
    const note = screen.getByTestId("editor-carried");
    expect(note.textContent).toContain("They aren't saved yet.");
    expect(inSaved(s.state)).toEqual([]);
    expect(readText(ME, ID, "en")).toMatchObject({ from: { title: "Spring campaign", by: "published" }, changes: [{ path: "summary", value: "My last words" }] });
    fireEvent.click(within(conflict).getByRole("button", { name: "Keep mine" }));
    await waitFor(() => expect(inSaved(s.state)).toEqual([{ summary: "My last words" }]), { timeout: 5000 });
    await waitFor(() => expect(readText(ME, ID, "en")).toBeNull());
  });

  it("has the text again after a reload, and saves it", async () => {
    const s = site();
    s.close("published");
    localStorage.setItem(`aronia:unsaved:${ME}:${ID}:en`, JSON.stringify({ changes: [{ kind: "set", path: "summary", value: "My last words", base: "In the request" }], from: { id: CS, title: "Spring campaign", by: "published" } }));
    renderAt(`/admin/entries/${ID}?locale=en`, s.fake);
    await waitFor(async () => expect(((await field("Summary")) as HTMLTextAreaElement).value).toBe("My last words"));
    expect((await screen.findByTestId("editor-carried")).textContent).toContain("Spring campaign");
    await waitFor(() => expect(inSaved(s.state)).toEqual([{ summary: "My last words" }]), { timeout: 5000 });
    await waitFor(() => expect(readText(ME, ID, "en")).toBeNull());
  });

  it("keeps the text on the screen and in this browser where there is no shared draft to go to", async () => {
    const s = site({ created: true });
    const summary = await open(s);
    s.close("abandoned");
    fireEvent.change(summary, { target: { value: "My last words" } });
    await screen.findByTestId("working-closed", {}, { timeout: 5000 });
    expect(summary.value).toBe("My last words");
    expect(screen.queryByTestId("editor-carried")).toBeNull();
    expect(readText(ME, ID, "en")?.changes).toMatchObject([{ path: "summary", value: "My last words" }]);
    dropText(ME, ID, "en");
  });
});
