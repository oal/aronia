// Someone else takes over while a person types (docs/spec/13-admin.md#edit-leases), with two sessions on one simulated host:
// Ingrid in the admin or in a session of her own, and Anna. No word goes: what Ingrid types from then on is held, put in
// the history and shown as not saved, wherever she types it.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { StrictMode } from "react";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { RouterProvider } from "@tanstack/react-router";
import type { Editor } from "@tiptap/core";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { axeViolations, servicesFor, type Call } from "./harness.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { anna, BASE, ingrid, PAGE, pathOf, PICTURE, Shared } from "./sharedHost.js";
import { memoryRouter } from "../src/router.js";
import type { EditorSession, Entry } from "../src/editor/session.js";
import { SECOND_PRESS_MS } from "../src/editor/surface/secondPress.js";

const ORIGIN = "https://www.example.com";

/** As `useLeased` says it: someone else has the lease on the form's own part. */
const ownPart = (sys: Entry["sys"]) => (sys.leases ?? []).some((l) => l.locale === null && l.actor.id !== ingrid.id);

describe("a session whose lease someone else took", () => {
  it("holds what is typed in the field it goes on in, puts it in the history once, and sends none of it", async () => {
    const site = new Shared();
    const session = await site.session(ingrid);
    session.set("summary", "One. Two");
    await site.takeOver();
    session.setReadOnly(true, { at: "summary" });
    session.set("summary", "One. Two. Three.");
    session.set("heading", "Not here");
    session.leaveField();
    await vi.waitFor(() => expect(session.inHistory).toBe(true));
    session.set("summary", "Not after leaving it");
    await session.flush();
    await session.keep();
    expect([session.valueAt("summary"), session.valueAt("heading"), session.state]).toEqual(["One. Two. Three.", "Hello", "attention"]);
    expect(site.writes).toEqual([]);
    expect(site.history.at(-1)).toMatchObject({ by: "Ingrid Berg", set: { summary: "One. Two. Three." }, note: "Typed after" });
    expect(site.history.filter((h) => h.set["summary"] === "One. Two. Three.")).toHaveLength(1);
    session.dispose();
  });

  it("keeps the words in their field while the other person saves there, and asks which to keep once it is taken back", async () => {
    const site = new Shared();
    const session = await site.session(ingrid);
    const other = await site.session(anna);
    await site.takeOver();
    session.setReadOnly(true, { at: "summary" });
    session.set("summary", "Ingrid's.");
    await session.flush();
    other.set("summary", "Anna's.");
    await other.flush();
    await session.reread();
    expect([session.valueAt("summary"), session.conflictList()]).toEqual(["Ingrid's.", []]);
    session.setReadOnly(false);
    await session.reread();
    session.retryHeld();
    expect(session.conflictList()).toMatchObject([{ path: "summary", mine: "Ingrid's.", theirs: "Anna's." }]);
    expect(site.entries[PAGE]!.fields["summary"]).toBe("Anna's.");
    session.dispose();
    other.dispose();
  });

  it("says that the words are in the history only when they are", async () => {
    const site = new Shared();
    let gone = false;
    const session = await site.session(ingrid, { gone: () => gone });
    session.setReadOnly(true, { at: "summary" });
    gone = true;
    session.set("summary", "Offline.");
    session.leaveField();
    await session.flush();
    await session.keep();
    expect([session.inHistory, session.valueAt("summary")]).toEqual([false, "Offline."]);
    gone = false;
    // The next read tries again, once the first try has failed.
    await vi.waitFor(async () => {
      await session.reread();
      expect(session.inHistory).toBe(true);
    }, { timeout: 10_000 });
    session.dispose();
  });

  it("writes at the latest a while after the first key, however long the person goes on typing", async () => {
    const site = new Shared();
    const session = await site.session(ingrid, { delay: 60 });
    let text = "One.";
    const typing = setInterval(() => session.set("summary", (text += " more")), 20);
    await vi.waitFor(() => expect(site.writes.length).toBeGreaterThan(0), { timeout: 3000 });
    clearInterval(typing);
    session.dispose();
  });

  it("puts the words in the history as the tab closes, whether or not it knows that someone took over", async () => {
    const site = new Shared();
    site.blocking = true;
    const unaware = await site.session(ingrid);
    await site.takeOver();
    unaware.set("summary", "Just typed.");
    unaware.lastWords();
    void unaware.flushLeaving();
    await vi.waitFor(() => expect(site.history).toMatchObject([{ set: { summary: "Just typed." }, keepalive: true }]));
    unaware.dispose();
    const told = await site.session(ingrid);
    told.setReadOnly(true, { at: "summary" });
    told.set("summary", "Typed on.");
    told.lastWords();
    await told.flushLeaving();
    expect(site.history.slice(1)).toMatchObject([{ set: { summary: "Typed on." }, keepalive: true }]);
    told.dispose();
  });

  it("holds a batch no answer came for, unless a read shows that it landed", async () => {
    for (const lands of [false, true]) {
      const site = new Shared();
      let gone = true;
      const session = await site.session(ingrid);
      const { api } = session as unknown as { api: AuthoringClient };
      const call = api.call.bind(api) as (...args: unknown[]) => Promise<unknown>;
      vi.spyOn(api, "call").mockImplementation((async (...args: unknown[]) => {
        if (args[0] !== "entries.update" || !gone) return call(...args);
        if (lands) await call(...args);
        throw new TypeError("Failed to fetch");
      }) as never);
      session.othersHold = (sys) => (sys.leases ?? []).some((l) => l.actor.id !== ingrid.id);
      session.set("summary", "Typed offline.");
      await session.flush();
      gone = false;
      await site.takeOver();
      session.setReadOnly(true, { at: null });
      await session.flush();
      await vi.waitFor(() => expect(session.unsaved).toBe(!lands));
      await session.retry();
      expect(site.writes).toHaveLength(lands ? 1 : 0);
      expect(session.valueAt("summary")).toBe("Typed offline.");
      if (!lands) await vi.waitFor(() => expect(site.history).toMatchObject([{ set: { summary: "Typed offline." } }]));
      else expect(site.history).toEqual([]);
      session.dispose();
    }
  });

  it("goes on from what landed without an answer, so the person never chooses against their own words", async () => {
    const site = new Shared();
    const session = await site.session(ingrid);
    session.othersHold = (sys) => (sys.leases ?? []).some((l) => l.actor.id !== ingrid.id);
    const { api } = session as unknown as { api: AuthoringClient };
    const call = api.call.bind(api) as (...args: unknown[]) => Promise<unknown>;
    let silent = true;
    vi.spyOn(api, "call").mockImplementation((async (...args: unknown[]) => {
      const answer = await call(...args);
      if (args[0] === "entries.update" && silent) throw new TypeError("Failed to fetch");
      return answer;
    }) as never);
    session.set("summary", "Half.");
    await session.flush();
    silent = false;
    session.set("summary", "Half. And more.");
    await site.takeOver();
    session.setReadOnly(true, { at: "summary" });
    await session.flush();
    expect([session.valueAt("summary"), session.heldAt().length, site.writes.length]).toEqual(["Half. And more.", 1, 1]);
    await site.api(ingrid).call("drafts.lease", { entry: PAGE, locale: null, target: "shared", takeOver: true });
    session.setReadOnly(false);
    await session.reread();
    session.retryHeld();
    await session.flush();
    expect(session.conflictList()).toEqual([]);
    expect(site.entries[PAGE]!.fields["summary"]).toBe("Half. And more.");
    session.dispose();
  });

  it("puts both texts in the history where the person typed on over a conflict", async () => {
    const site = new Shared();
    const session = await site.session(ingrid);
    const other = await site.session(anna);
    other.set("summary", "Anna's.");
    await other.flush();
    session.set("summary", "first");
    await session.flush();
    expect(session.conflictList()).toHaveLength(1);
    session.set("summary", "second");
    await site.takeOver();
    site.refuses.add("summary");
    session.setReadOnly(true, { at: null });
    await session.keep();
    expect(session.inHistory).toBe(false);
    site.refuses.clear();
    session.setReadOnly(false);
    session.setReadOnly(true, { at: null });
    await vi.waitFor(() => expect(session.inHistory).toBe(true));
    expect(site.history.map((h) => h.set["summary"])).toEqual(["first", "second"]);
    session.dispose();
    other.dispose();
  });

  it("keeps every other text when the history refuses one, and says which", async () => {
    const site = new Shared();
    site.refuses.add("heading");
    const session = await site.session(ingrid);
    session.set("summary", "Kept.");
    session.set("heading", "Refused");
    await site.takeOver();
    session.setReadOnly(true, { at: null });
    await vi.waitFor(() => expect(session.notInHistory).toEqual(["heading"]));
    expect(session.inHistory).toBe(false);
    expect(site.history.map((h) => h.set)).toEqual([{ summary: "Kept." }]);
    session.dispose();
  });

  it("sends the words again as the tab closes while they are on their way to the history", async () => {
    const site = new Shared();
    const session = await site.session(ingrid);
    const { api } = session as unknown as { api: AuthoringClient };
    const sent: boolean[] = [];
    vi.spyOn(api, "call").mockImplementation(((operation: string, _input: unknown, options?: { keepalive?: boolean }) => {
      if (operation === "drafts.checkpoint") sent.push(options?.keepalive === true);
      return new Promise(() => undefined);
    }) as never);
    session.setReadOnly(true, { at: "summary" });
    session.set("summary", "On its way.");
    session.leaveField();
    await vi.waitFor(() => expect(sent).toEqual([false]));
    session.lastWords();
    session.lastWords();
    expect(sent).toEqual([false, true]);
    session.dispose();
  });
});

function viewport(width: number, height = 900) {
  (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width, height });
}
beforeEach(() => viewport(1440));
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  sessionStorage.clear();
  localStorage.clear();
});

/** Ingrid (or `who`) has the page open in Edit, with a field open over it. */
async function open(site: Shared, path: string, gone?: (call: Call) => boolean, who = ingrid, strict = false) {
  const fake = site.host(who, gone);
  const tree = (
    <FakeAdmin services={servicesFor(fake, { previewUrl: `${ORIGIN}/__aronia/preview?path=/#token={token}` })} queries={testQueryClient()}>
      <RouterProvider router={memoryRouter(`/admin/entries/${PAGE}?mode=edit`)} />
    </FakeAdmin>
  );
  render(strict ? <StrictMode>{tree}</StrictMode> : tree);
  const iframe = await screen.findByTestId<HTMLIFrameElement>("preview-frame");
  const win = { postMessage: vi.fn() };
  Object.defineProperty(iframe, "contentWindow", { configurable: true, get: () => win });
  const say = (data: { type: string; [key: string]: unknown }) =>
    act(() => {
      if (data.type === "aronia:focus") iframe.focus();
      window.dispatchEvent(new MessageEvent("message", { data: { version: PREVIEW_PROTOCOL_VERSION, entry: PAGE, locale: "en", ...data }, origin: ORIGIN, source: win as unknown as Window }));
    });
  await screen.findByTestId("editor-drawer-toggle");
  say({ type: "aronia:ready", path: "/news/hello", features: ["stega", "patch", "edit", "point", "open"] });
  await waitFor(() => expect(win.postMessage.mock.calls.some(([m]) => m.type === "aronia:fields")).toBe(true));
  // The region fills the page, so its field opens in a dialog.
  say({ type: "aronia:focus", path, rect: { x: 0, y: 0, width: 4000, height: 4000 }, open: true });
  const surface = await screen.findByTestId("field-surface");
  return { fake, surface, say };
}

/** Ingrid starts to write in a text, which is hers from then on. Nothing is left to save. */
async function begins(site: Shared, field: HTMLTextAreaElement, name = "summary", entry = PAGE) {
  const was = field.value;
  fireEvent.change(field, { target: { value: `${was} ` } });
  fireEvent.change(field, { target: { value: was } });
  await waitFor(() => expect(site.claims[entry]?.[name]?.by).toBe(ingrid));
}

/** The person goes from the field to the notice's button. */
const leave = (notice: HTMLElement) => act(() => within(notice).getByRole("button", { name: /Take (back|over)/ }).focus());

describe("someone takes over while a field is open over the page", () => {
  it("goes on taking the words, says so in the dialog, and saves them once the person takes it back", { timeout: 15_000 }, async () => {
    const site = new Shared();
    const { surface } = await open(site, "summary");
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    act(() => field.focus());
    await begins(site, field);
    fireEvent.change(field, { target: { value: "One. Two." } });
    await waitFor(() => expect(site.writes).toHaveLength(1), { timeout: 4000 });
    await site.takeOver();
    // The stream says so: she needn't wait for the next renewal.
    const notice = await screen.findByTestId("field-surface-lease", {}, { timeout: 4000 });
    expect(surface.contains(notice)).toBe(true);
    expect(within(notice).getByText("Anna Dahl took over editing")).toBeTruthy();
    expect(field.readOnly).toBe(false);
    fireEvent.change(field, { target: { value: "One. Two. Three." } });
    expect(field.value).toBe("One. Two. Three.");
    expect(within(notice).getByText(/Your latest edits weren't saved/)).toBeTruthy();
    const copied = vi.fn((_text: string) => Promise.resolve());
    vi.spyOn(navigator.clipboard, "writeText").mockImplementation(copied);
    const copy = within(notice).getByRole("button", { name: "Copy unsaved changes" });
    act(() => copy.focus());
    fireEvent.click(copy);
    expect(copied).toHaveBeenCalledWith("Summary: One. Two. Three.");
    await within(notice).findByText(/saved (?:to|in) History/);
    expect([field.readOnly, field.value]).toEqual([true, "One. Two. Three."]);
    expect(site.history).toMatchObject([{ by: "Ingrid Berg", set: { summary: "One. Two. Three." } }]);
    expect(site.entries[PAGE]!.fields["summary"]).toBe("One. Two.");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(notice).getByRole("button", { name: "Take back" }));
    await waitFor(() => expect(site.entries[PAGE]!.fields["summary"]).toBe("One. Two. Three."));
    await waitFor(() => expect(screen.queryByTestId("field-surface-lease")).toBeNull());
  });

  it("doesn't change under a press on the notice, and discards what was typed last too", async () => {
    const site = new Shared();
    site.renewAfter = 0.1;
    const { surface } = await open(site, "summary");
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    act(() => field.focus());
    await begins(site, field);
    await site.takeOver();
    const notice = await screen.findByTestId("field-surface-lease");
    fireEvent.change(field, { target: { value: "Not wanted." } });
    const discard = within(notice).getByRole("button", { name: "Discard changes" });
    // A press this soon after the dialog opened may be a double press's second, which reaches nothing (secondPress.ts).
    await act(() => new Promise((r) => setTimeout(r, SECOND_PRESS_MS)));
    fireEvent.pointerDown(discard);
    act(() => discard.focus());
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(field.readOnly).toBe(false);
    fireEvent.pointerUp(discard);
    fireEvent.click(discard);
    await waitFor(() => expect([field.readOnly, field.value]).toEqual([true, site.entries[PAGE]!.fields["summary"]]));
    expect(within(notice).queryByRole("button", { name: "Discard changes" })).toBeNull();
    expect(site.writes).toEqual([]);
  });

  it("keeps formatted text the same way", async () => {
    const site = new Shared();
    site.renewAfter = 0.1;
    const { surface } = await open(site, "body");
    const dom = await waitFor(() => {
      const found = surface.querySelector<HTMLElement & { editor: Editor }>(".ProseMirror");
      expect(found).not.toBeNull();
      return found!;
    });
    act(() => dom.focus());
    act(() => void dom.editor.commands.insertContentAt(1, "x"));
    act(() => void dom.editor.commands.deleteRange({ from: 1, to: 2 }));
    await waitFor(() => expect(site.claims[PAGE]?.["body"]?.by).toBe(ingrid));
    await site.takeOver();
    await screen.findByTestId("field-surface-lease");
    expect(dom.getAttribute("contenteditable")).toBe("true");
    act(() => void dom.editor.commands.insertContentAt(1, "New words. "));
    leave(await screen.findByTestId("field-surface-lease"));
    await waitFor(() => expect(site.history.at(-1)?.set["body"]).toMatchObject({ content: [{ content: [{ text: "New words. Body text." }] }] }));
    await waitFor(() => expect(dom.getAttribute("contenteditable")).toBe("false"));
    expect(dom.textContent).toContain("New words. Body text.");
    expect(site.writes).toEqual([]);
  });

  it("keeps what was typed while there was no connection, when someone took over meanwhile", async () => {
    const site = new Shared();
    site.blocking = true;
    let gone = false;
    const { surface } = await open(site, "summary", () => gone);
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    act(() => field.focus());
    await begins(site, field);
    gone = true;
    fireEvent.change(field, { target: { value: "Typed offline." } });
    await screen.findByTestId("editor-offline", {}, { timeout: 4000 });
    await site.takeOver();
    const other = await site.session(anna);
    other.set("heading", "Anna's heading");
    await other.flush();
    other.dispose();
    gone = false;
    act(() => void window.dispatchEvent(new Event("online")));
    leave(await screen.findByTestId("field-surface-lease"));
    await waitFor(() => expect(site.history.at(-1)?.set).toEqual({ summary: "Typed offline." }));
    expect(field.value).toBe("Typed offline.");
    expect(site.entries[PAGE]!.fields).toMatchObject({ summary: "One.", heading: "Anna's heading" });
  });

  it("sends offline words to nobody's draft unasked, and Discard drops them for good", { timeout: 15_000 }, async () => {
    for (const discards of [false, true]) {
      const site = new Shared();
      let gone = false;
      const { surface } = await open(site, "summary", () => gone);
      const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
      act(() => field.focus());
      await begins(site, field);
      gone = true;
      fireEvent.change(field, { target: { value: "Typed offline." } });
      await screen.findByTestId("editor-offline", {}, { timeout: 4000 });
      await site.takeOver();
      gone = false;
      act(() => void window.dispatchEvent(new Event("online")));
      const notice = await screen.findByTestId("field-surface-lease");
      if (discards) {
        fireEvent.click(within(notice).getByRole("button", { name: "Discard changes" }));
        await waitFor(() => expect(field.value).toBe("One."));
        act(() => void window.dispatchEvent(new Event("online")));
      } else {
        leave(notice);
        await waitFor(() => expect(site.history.at(-1)?.set).toEqual({ summary: "Typed offline." }));
        expect(field.value).toBe("Typed offline.");
      }
      await act(() => new Promise((r) => setTimeout(r, 200)));
      expect(site.writes).toEqual([]);
      expect(site.entries[PAGE]!.fields["summary"]).toBe("One.");
      cleanup();
    }
  });

  it("drops a batch whose write failed on Discard, also when the lease went by a renewal", async () => {
    const site = new Shared();
    site.renewAfter = 0.1;
    let failing = false;
    const { surface } = await open(site, "summary", (call) => failing && call.method === "PATCH");
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    act(() => field.focus());
    await begins(site, field);
    failing = true;
    fireEvent.change(field, { target: { value: "Not wanted." } });
    await screen.findByTestId("editor-offline", {}, { timeout: 4000 });
    await site.takeOver();
    const notice = await screen.findByTestId("field-surface-lease");
    fireEvent.click(within(notice).getByRole("button", { name: "Discard changes" }));
    await waitFor(() => expect(field.value).toBe("One."));
    failing = false;
    act(() => void window.dispatchEvent(new Event("online")));
    await act(() => new Promise((r) => setTimeout(r, 300)));
    expect([site.writes, field.value]).toEqual([[], "One."]);
  });

  it("saves the words when the person takes it back while an earlier read is still out", async () => {
    const site = new Shared();
    let failing = false;
    const { fake, surface } = await open(site, "summary", (call) => failing && call.method === "PATCH");
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    act(() => field.focus());
    await begins(site, field);
    failing = true;
    fireEvent.change(field, { target: { value: "Mine." } });
    await screen.findByTestId("editor-offline", {}, { timeout: 4000 });
    await site.takeOver();
    failing = false;
    let answer = () => {};
    site.slow = new Promise((resolve) => (answer = resolve));
    const reads = () => fake.calls.filter((c) => c.method === "GET" && pathOf(c) === `${BASE}/entries/${PAGE}`).length;
    const before = reads();
    act(() => void window.dispatchEvent(new Event("online")));
    const notice = await screen.findByTestId("field-surface-lease");
    await waitFor(() => expect(reads()).toBeGreaterThan(before));
    fireEvent.click(within(notice).getByRole("button", { name: "Take back" }));
    await waitFor(() => expect(screen.queryByTestId("field-surface-lease")).toBeNull());
    site.slow = null;
    await act(async () => answer());
    await waitFor(() => expect(site.entries[PAGE]!.fields["summary"]).toBe("Mine."));
    await waitFor(() => expect(screen.queryByText(/Someone else is editing this/)).toBeNull());
    expect(field.value).toBe("Mine.");
  });

  it("sends nothing when the other person leaves, until the person takes it back, and is said aloud once", async () => {
    const site = new Shared();
    site.renewAfter = 0.1;
    const { surface } = await open(site, "summary");
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    act(() => field.focus());
    await begins(site, field);
    await site.takeOver();
    const notice = await screen.findByTestId("field-surface-lease");
    const aloud = within(notice).getByRole("alert").textContent;
    expect(aloud).toContain("Anna Dahl took over editing");
    fireEvent.change(field, { target: { value: "Mine." } });
    leave(notice);
    await within(notice).findByText(/saved (?:to|in) History/);
    expect(within(notice).getByRole("alert").textContent).toBe(aloud);
    await site.leaves();
    await within(notice).findByText("Anna Dahl finished editing");
    await act(() => new Promise((r) => setTimeout(r, 400)));
    expect([site.writes, field.value, field.readOnly]).toEqual([[], "Mine.", true]);
    for (const name of ["Copy unsaved changes", "Discard changes"]) expect(within(notice).getByRole("button", { name })).toBeTruthy();
    fireEvent.click(within(notice).getByRole("button", { name: "Take back" }));
    await waitFor(() => expect(site.entries[PAGE]!.fields["summary"]).toBe("Mine."));
    await waitFor(() => expect(field.readOnly).toBe(false));
  });

  it("names the field the history can't take", async () => {
    const site = new Shared();
    site.renewAfter = 0.1;
    site.refuses.add("heading");
    site.blocking = true;
    const { surface } = await open(site, "summary");
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    act(() => field.focus());
    await begins(site, field);
    fireEvent.click(screen.getByTestId("editor-drawer-toggle"));
    const heading = await waitFor(() => {
      const found = document.querySelector<HTMLInputElement>('#editor-drawer [data-path="heading"] input');
      expect(found).not.toBeNull();
      return found!;
    });
    fireEvent.change(heading, { target: { value: "Refused" } });
    const summary = document.querySelector<HTMLTextAreaElement>('#editor-drawer [data-path="summary"] textarea')!;
    fireEvent.change(summary, { target: { value: "Kept." } });
    await site.takeOver();
    leave(await screen.findByTestId("lease-taken"));
    await screen.findByText(/except Heading/);
  });

  it("keeps a picture's text, with the notice beside it", async () => {
    const site = new Shared();
    site.renewAfter = 0.1;
    const { fake, surface } = await open(site, "hero");
    const alt = await within(surface).findByRole<HTMLTextAreaElement>("textbox", { name: /image|screen readers/i });
    act(() => alt.focus());
    await begins(site, alt, "alt", PICTURE);
    await site.takeOver(PICTURE);
    const notice = await within(surface).findByTestId("picture-lease");
    // The form below stays mounted, but holds no lease on the picture while the surface is open: no notice of its own.
    const wholeAsked = (call: Call) => pathOf(call) === `${BASE}/entries/${PICTURE}/leases` && (call.body as { field?: string } | undefined)?.field === undefined;
    await waitFor(() => expect(fake.calls.filter(wholeAsked).length).toBeGreaterThanOrEqual(2));
    expect(screen.getAllByTestId("picture-lease")).toEqual([notice]);
    expect(alt.readOnly).toBe(false);
    fireEvent.change(alt, { target: { value: "A lake at dawn" } });
    leave(notice);
    await within(notice).findByText(/saved (?:to|in) History/);
    expect([alt.readOnly, alt.value]).toEqual([true, "A lake at dawn"]);
    expect(site.history.at(-1)).toMatchObject({ entry: PICTURE, set: { alt: "A lake at dawn" } });
    expect(site.entries[PICTURE]!.fields["alt"]).toBe("A lake");
  });
});

describe("the same picture shown in two rows of the form", () => {
  async function twoRows(site: Shared, strict = false) {
    site.entries[PAGE]!.fields["thumb"] = { id: PICTURE, type: "image" };
    const { surface, say } = await open(site, "hero", undefined, ingrid, strict);
    fireEvent.click(within(surface).getByTestId("field-surface-done"));
    await waitFor(() => expect(screen.queryByTestId("field-surface")).toBeNull());
    fireEvent.click(screen.getByTestId("editor-drawer-toggle"));
    const drawer = await screen.findByTestId("editor-drawer");
    const rows = await waitFor(() => {
      const found = within(drawer).getAllByTestId("picture-text");
      expect(found).toHaveLength(2);
      return found;
    });
    expect(rows.every((row) => row.closest("[hidden]") === null)).toBe(true);
    return { drawer, rows, say };
  }

  it("shares one lease and one notice between the rows, and takes it back in both", { timeout: 20_000 }, async () => {
    const site = new Shared();
    site.renewAfter = 30;
    const wholeAsks: Call[] = [];
    const answer = site.answer.bind(site);
    vi.spyOn(site, "answer").mockImplementation((call, who) => {
      if (who === ingrid && pathOf(call) === `${BASE}/entries/${PICTURE}/leases` && (call.body as { field?: string } | undefined)?.field === undefined) wholeAsks.push(call);
      return answer(call, who);
    });
    const { rows } = await twoRows(site);
    const boxes = rows.map((row) => within(row).getByRole<HTMLTextAreaElement>("textbox", { name: /image|screen readers/i }));
    act(() => boxes[0]!.focus());
    fireEvent.change(boxes[0]!, { target: { value: "A lake at dawn" } });
    expect(boxes.map((box) => box.value)).toEqual(["A lake at dawn", "A lake at dawn"]);
    act(() => boxes[1]!.focus());
    await waitFor(() => expect(site.claims[PICTURE]?.["alt"]?.by).toBe(ingrid));
    await site.takeOver(PICTURE);
    const notices = await waitFor(() => {
      const found = screen.getAllByTestId("picture-lease");
      expect(found).toHaveLength(2);
      return found;
    });
    for (const notice of notices) {
      expect(within(notice).getByText("Anna Dahl took over editing")).toBeTruthy();
      expect(within(notice).queryByText("Anna Dahl is editing this")).toBeNull();
    }
    // One hold: one whole-part lease asked for the picture, however many rows show it.
    expect(wholeAsks).toHaveLength(1);
    fireEvent.click(within(notices[0]!).getByRole("button", { name: "Take back" }));
    await waitFor(() => expect(screen.queryAllByTestId("picture-lease")).toHaveLength(0));
    expect(boxes.map((box) => box.readOnly)).toEqual([false, false]);
  });

  it.each([false, true])("keeps the focus, value and caret in the remaining row when the owner row goes (StrictMode: %s)", { timeout: 20_000 }, async (strict) => {
    const site = new Shared();
    site.renewAfter = 30;
    const { drawer, rows } = await twoRows(site, strict);
    const ownerRow = rows[0]!;
    const otherRow = rows[1]!;
    const box = within(otherRow).getByRole<HTMLTextAreaElement>("textbox", { name: /image|screen readers/i });
    act(() => box.focus());
    fireEvent.change(box, { target: { value: "A lake at dawn" } });
    box.setSelectionRange(5, 5);
    expect([document.activeElement, box.value, box.selectionStart, box.selectionEnd]).toEqual([box, "A lake at dawn", 5, 5]);
    // The picture moves out of the row that owns the hold: that row goes, and the other takes the hold.
    const entry = site.entries[PAGE]!;
    entry.fields["hero"] = null;
    entry.revision++;
    act(() => site.tell("change", { id: entry.revision, type: "entry.draftSaved", entry: PAGE, locale: null, fields: ["hero"], changeset: null, at: new Date().toISOString() }));
    await waitFor(() => expect(within(drawer).getAllByTestId("picture-text")).toHaveLength(1));
    await act(() => new Promise((r) => setTimeout(r, 100)));
    expect(ownerRow.isConnected).toBe(false);
    expect(box.isConnected).toBe(true);
    expect(document.activeElement).toBe(box);
    expect([box.value, box.selectionStart, box.selectionEnd]).toEqual(["A lake at dawn", 5, 5]);
  });

  it("keeps the picture in use and the publish action while another field's surface is open, and holds no lease under it", { timeout: 20_000 }, async () => {
    const site = new Shared();
    site.renewAfter = 30;
    site.publish = true;
    site.entries[PAGE]!.status = "published";
    const asks: Call[] = [];
    const answer = site.answer.bind(site);
    vi.spyOn(site, "answer").mockImplementation((call, who) => {
      if (who === ingrid && pathOf(call) === `${BASE}/entries/${PICTURE}/leases` && call.method === "POST") asks.push(call);
      return answer(call, who);
    });
    const { drawer, rows, say } = await twoRows(site);
    const boxes = rows.map((row) => within(row).getByRole<HTMLTextAreaElement>("textbox", { name: /image|screen readers/i }));
    act(() => boxes[0]!.focus());
    fireEvent.change(boxes[0]!, { target: { value: "A lake at dawn" } });
    await waitFor(() => expect(boxes.map((box) => box.value)).toEqual(["A lake at dawn", "A lake at dawn"]));
    await waitFor(() => expect(site.claims[PICTURE]?.["alt"]?.by).toBe(ingrid));
    await waitFor(() => expect(screen.getByTestId("editor-publish")).toBeTruthy());
    expect(screen.queryByTestId("editor-nothing")).toBeNull();
    // Close the drawer, so the next field opens over the page; the picture rows stay in the form.
    fireEvent.click(screen.getByTestId("editor-drawer-toggle"));
    await waitFor(() => expect(screen.getByTestId("editor-drawer").hidden).toBe(true));
    expect(screen.getAllByTestId("picture-text")).toHaveLength(2);
    // Another field's surface opens over the page: the form's picture rows are inert but keep their paths.
    say({ type: "aronia:focus", path: "summary", rect: { x: 0, y: 0, width: 4000, height: 4000 }, open: true });
    const surface = await screen.findByTestId("field-surface");
    expect(within(surface).getByRole("textbox", { name: /Summary/ })).toBeTruthy();
    expect(screen.queryAllByTestId("picture-text")).toHaveLength(0);
    // The picture under the surface holds no lease or claim of its own.
    await waitFor(() => expect(site.claims[PICTURE]?.["alt"]).toBeUndefined());
    expect(site.leases[PICTURE]).toBeUndefined();
    expect(screen.getByTestId("editor-publish")).toBeTruthy();
    expect(screen.queryByTestId("editor-nothing")).toBeNull();
    const askedBefore = asks.length;
    await act(() => new Promise((r) => setTimeout(r, 150)));
    expect(asks.length).toBe(askedBefore);
    // The picture's edits are still there when the surface closes.
    fireEvent.click(within(surface).getByTestId("field-surface-done"));
    await waitFor(() => expect(screen.queryByTestId("field-surface")).toBeNull());
    const shown = () => within(drawer).getAllByTestId("picture-text").map((row) => row.querySelector("textarea")?.value);
    expect(shown()).toEqual(["A lake at dawn", "A lake at dawn"]);
    expect(screen.getByTestId("editor-publish")).toBeTruthy();
    expect(screen.queryByTestId("editor-nothing")).toBeNull();
  });
});

describe("taking over while the other person's last words are on their way", () => {
  /** Ingrid has the lease and has saved something, and Anna has the same field open. */
  async function both(options: { gone?: () => boolean } = {}) {
    const site = new Shared();
    await site.api(ingrid).call("drafts.lease", { entry: PAGE, locale: null, target: "shared" });
    const writer = await site.session(ingrid, { delay: 1000, ...options });
    writer.othersHold = ownPart;
    writer.set("summary", "First.");
    await writer.flush();
    const { surface } = await open(site, "summary", undefined, anna);
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    const take = async () => {
      const notice = await screen.findByTestId("field-surface-lease");
      // A press this soon after the dialog opened may be a double press's second (secondPress.ts).
      await act(() => new Promise((r) => setTimeout(r, SECOND_PRESS_MS)));
      fireEvent.click(within(notice).getByRole("button", { name: "Take over" }));
      return Date.now();
    };
    const mayWrite = () => waitFor(() => expect(field.readOnly).toBe(false), { timeout: 9000 });
    const adds = (words: string) => fireEvent.change(field, { target: { value: `${field.value} ${words}` } });
    return { site, writer, surface, field, take, mayWrite, adds };
  }
  const inDraft = (site: Shared) => site.entries[PAGE]!.fields["summary"];

  it("waits for the words of someone who types as it happens, and has them before the person can write", { timeout: 25_000 }, async () => {
    const { site, writer, field, take, mayWrite, adds } = await both();
    let text = "First.";
    const typing = setInterval(() => writer.set("summary", (text += " more")), 50);
    await take();
    const note = await screen.findByTestId("field-surface-lease-arriving");
    expect(note.textContent).toContain("Ingrid Berg");
    expect(note.getAttribute("role")).toBe("status");
    expect(field.readOnly).toBe(true);
    await waitFor(() => expect(site.leases[PAGE]?.by).toBe(anna));
    await act(() => new Promise((r) => setTimeout(r, 200)));
    clearInterval(typing);
    expect(await axeViolations()).toEqual([]);
    await mayWrite();
    expect(field.value).toBe(text);
    expect(screen.queryByTestId("field-surface-lease-arriving")).toBeNull();
    adds("Anna adds this.");
    await waitFor(() => expect(inDraft(site)).toBe(`${text} Anna adds this.`), { timeout: 4000 });
    expect(screen.queryByTestId("field-conflict")).toBeNull();
    writer.dispose();
  });

  it.each([
    ["in a request, whose writes don't move the entry's time", { movesEntry: false, lag: 0 }],
    ["on a slow network, with writes back to back", { movesEntry: true, lag: 700 }],
  ])("waits until the other person's form says that it wrote its last: %s", { timeout: 25_000 }, async (_, { movesEntry, lag }) => {
    const { site, writer, field, take, mayWrite, adds } = await both();
    site.movesEntry = movesEntry;
    site.lag = lag;
    let text = "First.";
    // They go on typing, whoever has the lease: their own form hears of that later still.
    const typing = setInterval(() => writer.set("summary", (text += " more")), 50);
    await take();
    await screen.findByTestId("field-surface-lease-arriving");
    await mayWrite();
    clearInterval(typing);
    expect(site.versions.map((v) => v.by)).toEqual([ingrid]);
    // All that reached the draft is in the field, and no more comes while the person writes.
    const had = site.writes.length;
    expect(field.value).toBe(inDraft(site));
    expect(field.value).toContain("more");
    adds("Anna adds this.");
    await waitFor(() => expect(site.writes.at(-1)).toMatchObject({ by: "Anna Dahl" }), { timeout: 4000 });
    expect(site.writes).toHaveLength(had + 1);
    expect(screen.queryByTestId("field-conflict")).toBeNull();
    writer.dispose();
  });

  it("doesn't wait where the host refuses writes for the lease: nothing of theirs can come", { timeout: 25_000 }, async () => {
    const site = new Shared();
    // Without the stream she writes before she hears of it.
    site.live = false;
    site.blocking = true;
    const { surface } = await open(site, "summary");
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    await begins(site, field);
    await site.takeOver();
    // Her write is refused, which says how this host takes leases.
    act(() => field.focus());
    fireEvent.change(field, { target: { value: "One. Two." } });
    const notice = await screen.findByTestId("field-surface-lease", {}, { timeout: 4000 });
    let waited = false;
    const watch = new MutationObserver(() => (waited ||= screen.queryByTestId("field-surface-lease-arriving") !== null));
    watch.observe(document.body, { childList: true, subtree: true });
    await act(() => new Promise((r) => setTimeout(r, SECOND_PRESS_MS)));
    fireEvent.click(within(notice).getByRole("button", { name: "Take back" }));
    await waitFor(() => expect(site.entries[PAGE]!.fields["summary"]).toBe("One. Two."), { timeout: 4000 });
    watch.disconnect();
    expect(waited).toBe(false);
  });

  it("[timing] waits a moment only when the other person has paused", { timeout: 25_000 }, async () => {
    const { site, writer, take, mayWrite, adds } = await both();
    const entry = site.entries[PAGE]!;
    entry.updatedAt = entry.drafted!.at = new Date(Date.now() - 60_000).toISOString();
    const at = await take();
    await mayWrite();
    expect(Date.now() - at).toBeLessThan(3000);
    adds("Anna adds this.");
    await waitFor(() => expect(inDraft(site)).toBe("First. Anna adds this."), { timeout: 4000 });
    writer.dispose();
  });

  it("ends the wait when nothing answers the takeover, and offers it again", { timeout: 25_000 }, async () => {
    const site = new Shared();
    await site.api(ingrid).call("drafts.lease", { entry: PAGE, locale: null, target: "shared" });
    const answer = site.answer.bind(site);
    vi.spyOn(site, "answer").mockImplementation((call, who) =>
      (call.body as { takeOver?: boolean } | undefined)?.takeOver ? (new Promise(() => undefined) as never) : answer(call, who),
    );
    const { surface } = await open(site, "summary", undefined, anna);
    const notice = await screen.findByTestId("field-surface-lease");
    await act(() => new Promise((r) => setTimeout(r, SECOND_PRESS_MS)));
    fireEvent.click(within(notice).getByRole("button", { name: "Take over" }));
    await screen.findByTestId("field-surface-lease-arriving");
    await within(surface).findByRole("button", { name: "Take over" }, { timeout: 10_000 });
    expect(within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ }).readOnly).toBe(true);
  });

  it("lets the person write after a bounded time when the other one is offline, and loses nothing once they are back", { timeout: 25_000 }, async () => {
    let gone = false;
    const { site, writer, field, take, mayWrite, adds } = await both({ gone: () => gone });
    gone = true;
    writer.set("summary", "First. Ingrid offline.");
    await take();
    await screen.findByTestId("field-surface-lease-arriving");
    await mayWrite();
    adds("Anna adds this.");
    await waitFor(() => expect(inDraft(site)).toBe("First. Anna adds this."), { timeout: 4000 });
    gone = false;
    await writer.retry();
    await writer.flush();
    expect(inDraft(site)).toBe("First. Anna adds this.");
    expect(field.value).toBe("First. Anna adds this.");
    // Hers are still in her form, for her to choose.
    expect(writer.unsaved).toBe(true);
    expect(writer.conflictList()).toMatchObject([{ path: "summary", mine: "First. Ingrid offline.", theirs: "First. Anna adds this." }]);
    writer.dispose();
  });

  it("leaves what the person types in its field when words come later still, with the choice beside it", { timeout: 25_000 }, async () => {
    const { site, writer, surface, field, take, mayWrite, adds } = await both();
    await take();
    await mayWrite();
    act(() => field.focus());
    adds("Anna adds this.");
    writer.set("summary", "First. Ingrid was late.");
    await writer.flush();
    const conflict = await within(surface).findByTestId("field-conflict", {}, { timeout: 4000 });
    expect(conflict.dataset["beside"]).toBeDefined();
    expect(conflict.textContent).toContain("Ingrid was late.");
    expect(field.value).toBe("First. Anna adds this.");
    // What they go on typing is in their side of the choice.
    adds("And this.");
    expect(field.value).toBe("First. Anna adds this. And this.");
    await waitFor(() => expect(conflict.textContent).toContain("And this."));
    fireEvent.click(within(conflict).getByRole("button", { name: "Keep mine" }));
    await waitFor(() => expect(inDraft(site)).toBe("First. Anna adds this. And this."), { timeout: 4000 });
    writer.dispose();
  });
});

describe("when the form writes", () => {
  it("goes on saving beside a colleague in another language, and adds nothing to the history for them", async () => {
    const site = new Shared();
    site.inNorwegian = true;
    const session = await site.session(ingrid, { delay: 1000 });
    session.othersHold = ownPart;
    session.set("heading", "Shared");
    await session.flush();
    await new Promise((r) => setTimeout(r, 50));
    session.set("summary", "Typed after.");
    expect(await session.saved()).toBe(true);
    expect(site.writes.map((w) => w.set)).toEqual([{ heading: "Shared" }, { summary: "Typed after." }]);
    await new Promise((r) => setTimeout(r, 50));
    // Autosave isn't held back either.
    session.set("summary", "Typed later.");
    await vi.waitFor(() => expect(site.writes).toHaveLength(3), { timeout: 3000 });
    expect(site.versions).toEqual([]);
    session.dispose();
  });

  it.each([
    ["leaving a field", (s: EditorSession) => s.flush()],
    ["leaving the page", (s: EditorSession) => s.saved()],
    ["hiding the tab", (s: EditorSession) => s.flushLeaving()],
  ])("sends at once on %s, also while it leaves the draft to whoever took over", async (_, leave) => {
    const site = new Shared();
    await site.api(ingrid).call("drafts.lease", { entry: PAGE, locale: null, target: "shared" });
    const session = await site.session(ingrid, { delay: 1000 });
    session.othersHold = ownPart;
    await site.takeOver();
    session.set("heading", "Mine");
    await session.flush();
    await vi.waitFor(() => expect(site.versions).toHaveLength(1));
    session.set("summary", "Last.");
    await leave(session);
    expect(site.writes.at(-1)?.set).toEqual({ summary: "Last." });
    expect(session.unsaved).toBe(false);
    session.dispose();
  });

  it("[timing] sends the first words after a pause soon, and then no write for each key", async () => {
    const site = new Shared();
    const session = await site.session(ingrid, { delay: 200 });
    const start = Date.now();
    let first = 0;
    let text = "One.";
    while (Date.now() - start < 900) {
      session.set("summary", (text += " more"));
      await new Promise((r) => setTimeout(r, 20));
      if (first === 0 && site.writes.length > 0) first = Date.now() - start;
    }
    expect(first).toBeLessThan(200);
    // One at once, and one each 5 × 200 ms while the typing goes on.
    expect(site.writes).toHaveLength(1);
    await vi.waitFor(() => expect(site.entries[PAGE]!.fields["summary"]).toBe(text), { timeout: 3000 });
    session.dispose();
  });
});
