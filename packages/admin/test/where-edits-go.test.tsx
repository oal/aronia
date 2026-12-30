// Where edits go once approval is asked for (docs/spec/13-admin.md#where-edits-go): the person is back in the shared draft, a
// page that wasn't sent never joins what was by being opened and typed in, and a page whose changes wait or are scheduled says so.
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { WorkingInSwitch } from "../src/components/WorkingIn.js";
import { readForm } from "../src/model/form.js";
import { readText } from "../src/model/keptText.js";
import { readRecent, rememberRecent } from "../src/model/recent.js";
import { NewEntryDialog } from "../src/pages/content/NewEntry.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { FakeAdmin, servicesFor, testQueryClient } from "../testing/fakeHost.js";
import { ADMIN_CLIENT, accessOf, axeViolations, fakeHost, renderAt, type Call, type Json } from "./harness.js";

const BASE = "/api/authoring/v1";
const SENT = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e10";
const INSIDE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
const OUTSIDE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e02";
const COPY = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e03";
const NAMES: { [id: string]: string } = { [INSIDE]: "Opening hours", [OUTSIDE]: "Careers", [COPY]: "A copy" };
const KEY = "aronia:working-in";
const operations = ["access.mine", "entries.find", "entries.get", "entries.update", "entries.create", "entries.duplicate", "drafts.lease", "drafts.list", "schema.get", "sites.list", "changesets.get", "changesets.list", "changesets.create", "changesets.addEntry", "changesets.requestReview"];
const manifest: Json = { types: [{ key: "note", name: "Note", label: "Note", kind: "entry", titleField: "heading", fields: [{ key: "heading", kind: "text", label: "Heading" }] }], objects: [], enums: [], labels: {} };

type State = "open" | "in_review" | "approved" | "scheduled" | "published";
interface Options {
  state?: State;
  returned?: boolean;
  live?: boolean;
  may?: string[];
  /** The page in the request was made there: the shared draft has nothing of it. */
  created?: boolean;
  /** It was moved there as approval was asked for: not marked as made there, with an empty shared draft left behind. */
  moved?: boolean;
  /** What the request records about the page without a draft of it. */
  change?: string;
  /** The languages the page has drafts in there. */
  drafts?: (string | null)[];
}

function host({ state = "in_review", returned = false, live = true, may = operations, created = false, moved = false, change, drafts = change ? [] : [null] }: Options = {}) {
  const now = { fails: false, state, returned, entries: [INSIDE], asked: state !== "open" || returned };
  const me: Json = { kind: "user", id: "ola@example.com", client: ADMIN_CLIENT, name: "Ola Nordmann" };
  const kari: Json = { kind: "user", id: "kari@example.com", client: ADMIN_CLIENT, name: "Kari Nordmann" };
  const view = (): Json => ({
    id: SENT, title: "Summer news", description: null, kind: "standard", state: now.state, owner: me, publishAt: now.state === "scheduled" ? "2030-12-02T08:00:00Z" : null, version: 1, contentHash: "h",
    createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-12-01T09:00:00Z", publishedAt: null, reviewRequestedAt: now.asked ? "2026-12-01T09:00:00Z" : null, failure: null, conflicts: 0,
    entries: now.entries.map((id) => ({ id, type: "note", title: NAMES[id]!, created, parts: drafts.map((locale) => ({ locale, revision: 2, changedFields: ["heading"], conflicts: [] })), changes: change ? [{ kind: change, locale: null }] : [] })),
    review: { requested: now.asked ? { by: me, at: "2026-12-01T09:00:00Z", contentHash: "h", comment: null } : null, approvals: [], rejected: now.returned ? { by: kari, at: "2026-12-02T09:00:00Z", contentHash: "h", comment: "Shorter." } : null, approved: false, approvalStale: false, approvalPath: "", history: [], authors: [] },
  });
  const saved: { entry: string; layer: string | null }[] = [];
  const texts = new Map<string, string>();
  const entry = (id: string, layer: string | null): Json => {
    const nothing = (created || moved) && layer === null && id === INSIDE;
    return {
    id, type: "note", locale: null,
    sys: { site: "main", version: null, revision: 2, status: layer === null && live ? "published" : "changed", title: nothing ? null : (NAMES[id] ?? "New"), url: null, locales: [], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: live ? "2026-11-01T08:00:00Z" : null, firstPublishedAt: null, parent: null, leases: [] },
    fields: nothing ? {} : { heading: texts.get(`${id}|${layer}`) ?? NAMES[id] ?? "New" },
    };
  };
  const made: { path: string; changeset: string | null; parent: string | null }[] = [];
  const fake = fakeHost((call: Call) => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname.slice(BASE.length);
    if (path === "/access") return { status: 200, body: accessOf({ operations: may, approve: false, publishDirectly: false }) };
    if (path === "/schema") return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === `/changesets/${SENT}/request-review`) {
      Object.assign(now, { state: "in_review", returned: false, asked: true });
      return { status: 200, body: view() };
    }
    if (path === `/changesets/${SENT}` && now.fails) return { status: 503, body: { status: 503, code: "unavailable", title: "The host is busy.", detail: "Try again." } };
    if (path === "/changesets") {
      const asked = url.searchParams.get("state");
      return { status: 200, body: { items: asked === null || asked === now.state ? [view()] : [], next: null } };
    }
    if (path === `/changesets/${SENT}`) return { status: 200, body: view() };
    if ((path === "/entries" && call.method === "POST") || path.endsWith("/duplicate")) {
      const { changeset = null, parent = null } = call.body as { changeset?: string | null; parent?: string | null };
      const real = !call.path.includes("dryRun");
      if (real) made.push({ path, changeset, parent });
      return { status: 200, body: { entry: entry(COPY, changeset), changes: [], sideEffects: [], warnings: [] } };
    }
    const [, id = "", rest = ""] = /^\/entries\/([^/]+)(?:\/(.*))?$/.exec(path) ?? [];
    if (id === "" || NAMES[id] === undefined) return undefined;
    if (rest === "drafts") {
      const open = now.entries.includes(id) && now.state !== "published";
      return { status: 200, body: { entry: id, items: [...(moved ? [{ changeset: null, locale: null, revision: 3, changedFields: [], conflicts: 0, updatedBy: me, updatedAt: "2026-12-01T09:00:00Z" }] : []), ...(open ? drafts.map((locale) => ({ changeset: { id: SENT, title: "Summer news", kind: "standard", state: now.state, owner: me }, locale, revision: 2, changedFields: ["heading"], conflicts: 0, updatedBy: me, updatedAt: "2026-12-01T09:00:00Z" })) : [])] } };
    }
    if (rest === "leases") return { status: 200, body: { entry: id, locale: null, changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (rest !== "") return undefined;
    if (call.method === "PATCH") {
      const layer = (call.body as { changeset?: string }).changeset ?? null;
      saved.push({ entry: id, layer });
      texts.set(`${id}|${layer}`, (call.body as { set: { heading: string } }).set.heading);
      if (layer !== null && !now.entries.includes(id)) now.entries.push(id);
      return { status: 200, body: { entry: entry(id, layer), warnings: [] } };
    }
    return { status: 200, body: entry(id, url.searchParams.get("changeset")) };
  });
  return { fake, now, saved, made };
}

const heading = () => screen.findByRole<HTMLInputElement>("textbox", { name: /Heading/ });
const layerOf = (router: ReturnType<typeof renderAt>["router"]) => (router.state.location.search as { changeset?: string }).changeset;

beforeEach(() => {
  sessionStorage.clear();
  localStorage.clear();
});
afterEach(cleanup);

describe("a changeset that was sent for approval", () => {
  for (const [name, options] of [["waits", { state: "in_review" }], ["is approved", { state: "approved" }], ["is scheduled", { state: "scheduled" }], ["was sent back", { state: "open", returned: true }]] as const) {
    it(`never gets a page the person opens and types in while it ${name}`, async () => {
      sessionStorage.setItem(KEY, SENT);
      const { fake, saved, now } = host(options);
      const { router } = renderAt(`/admin/entries/${OUTSIDE}?mode=edit`, fake);
      const left = await screen.findByTestId("working-left");
      expect(within(left).getByRole("link").getAttribute("href")).toContain(`/changesets/${SENT}`);
      expect(left.textContent).toContain("What you write next goes to the shared draft");
      await waitFor(() => expect(layerOf(router)).toBeUndefined());
      expect((router.state.location.search as { mode?: string }).mode).toBe("edit");
      expect(sessionStorage.getItem(KEY)).toBeNull();
      fireEvent.change(await heading(), { target: { value: "Careers with us" } });
      await waitFor(() => expect(saved).toEqual([{ entry: OUTSIDE, layer: null }]), { timeout: 5000 });
      expect(now.entries).toEqual([INSIDE]);
      expect(await axeViolations()).toEqual([]);
    });
  }

  it("isn't joined by a page whose address names it either", async () => {
    const { fake } = host();
    const { router } = renderAt(`/admin/entries/${OUTSIDE}?changeset=${SENT}&mode=edit`, fake);
    await screen.findByTestId("working-left");
    await waitFor(() => expect(layerOf(router)).toBeUndefined());
  });

  it("takes corrections of a page that is in it", async () => {
    const { fake, saved } = host();
    const { router } = renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=edit`, fake);
    fireEvent.change(await heading(), { target: { value: "Opening hours in May" } });
    await waitFor(() => expect(saved).toEqual([{ entry: INSIDE, layer: SENT }]), { timeout: 5000 });
    expect(layerOf(router)).toBe(SENT);
    expect(screen.queryByTestId("working-left")).toBeNull();
  });

  it("gets another page as before while nobody was asked", async () => {
    sessionStorage.setItem(KEY, SENT);
    const { fake, saved } = host({ state: "open" });
    renderAt(`/admin/entries/${OUTSIDE}?mode=edit`, fake);
    fireEvent.change(await heading(), { target: { value: "Careers with us" } });
    await waitFor(() => expect(saved).toEqual([{ entry: OUTSIDE, layer: SENT }]), { timeout: 5000 });
  });
});

describe("asking for approval of the changeset one works in", () => {
  const ask = async () => {
    fireEvent.click(await screen.findByRole("button", { name: /^Ask for approval/ }));
    fireEvent.click(await screen.findByTestId("request-review-confirm"));
  };

  it("goes back to the shared draft, where the page says that its changes wait, with the way in", async () => {
    const { fake } = host({ state: "open" });
    const { router } = renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=edit`, fake);
    await heading();
    await ask();
    const note = await screen.findByTestId("sent-note");
    expect(note.textContent).toContain("Your changes to Opening hours are waiting for approval.");
    expect(layerOf(router)).toBeUndefined();
    expect(sessionStorage.getItem(KEY)).toBeNull();
    await waitFor(() => expect(screen.queryByTestId("working-left")).toBeNull());
    expect(within(note).getByRole("link", { name: "Summer news" }).getAttribute("href")).toContain(`/changesets/${SENT}`);
    fireEvent.click(within(note).getByTestId("sent-go-on"));
    await screen.findByTestId("approval-note");
    expect(layerOf(router)).toBe(SENT);
  });

  it("shows the changeset for a page that was never on the site", async () => {
    const { fake } = host({ state: "open", live: false });
    const { router } = renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=edit`, fake);
    await heading();
    await ask();
    await waitFor(() => expect(router.state.location.pathname).toContain(`/changesets/${SENT}`));
    expect((await screen.findByTestId("working-left")).textContent).toContain("Summer news is waiting for approval.");
    expect(sessionStorage.getItem(KEY)).toBeNull();
  });
});

describe("a page whose changes are in a changeset", () => {
  it("says when they go live, with the way to see them, and not that there is nothing", async () => {
    const { fake } = host({ state: "scheduled" });
    renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    const note = await screen.findByTestId("sent-note");
    await waitFor(() => expect(note.textContent).toMatch(/Changes to Opening hours go live .*2030/));
    expect(within(note).getByTestId("sent-see").getAttribute("href")).toContain(`/changesets/${SENT}`);
    expect(within(note).queryByTestId("sent-go-on")).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  it("says nothing on a page that isn't in one", async () => {
    const { fake } = host();
    renderAt(`/admin/entries/${OUTSIDE}?mode=edit`, fake);
    await heading();
    await waitFor(() => expect(fake.calls.some((c) => c.path.includes(`/entries/${OUTSIDE}/drafts`))).toBe(true));
    expect(screen.queryByTestId("sent-note")).toBeNull();
  });
});

/** The tab comes back into view, which reads the changeset again. */
const lookAgain = () => window.dispatchEvent(new Event("visibilitychange"));

describe("a request sent while a page that isn't in it is open there", () => {
  const openOutside = async (options: Options = { state: "open" }) => {
    sessionStorage.setItem(KEY, SENT);
    const all = host(options);
    const { router } = renderAt(`/admin/entries/${OUTSIDE}?changeset=${SENT}&mode=edit`, all.fake);
    return { ...all, router, field: await heading() };
  };

  it("takes nothing typed there, by the cached answer or not: it goes to the shared draft, in the same field", async () => {
    const { now, saved, router, field } = await openOutside();
    Object.assign(now, { state: "in_review", asked: true });
    field.focus();
    fireEvent.change(field, { target: { value: "Careers with us" } });
    const note = await screen.findByTestId("editor-carried", {}, { timeout: 5000 });
    expect(note.textContent).toContain("“Summer news” was sent for approval before your last words were saved");
    await waitFor(() => expect(saved).toEqual([{ entry: OUTSIDE, layer: null }]), { timeout: 5000 });
    expect(note.textContent).toContain("in a new draft here");
    expect(now.entries).toEqual([INSIDE]);
    expect(field.isConnected).toBe(true);
    expect(document.activeElement).toBe(field);
    expect(field.value).toBe("Careers with us");
    await waitFor(() => expect(layerOf(router)).toBeUndefined());
    expect((router.state.location.search as { mode?: string }).mode).toBe("edit");
    expect(sessionStorage.getItem(KEY)).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  it("lets the page go on in the shared draft once it is read again, with nothing typed", async () => {
    const { now, saved, router, field } = await openOutside();
    Object.assign(now, { state: "in_review", asked: true });
    lookAgain();
    expect((await screen.findByTestId("working-left")).textContent).toContain("Summer news is waiting for approval.");
    await waitFor(() => expect(layerOf(router)).toBeUndefined());
    expect(field.isConnected).toBe(true);
    fireEvent.change(field, { target: { value: "Careers with us" } });
    await waitFor(() => expect(saved).toEqual([{ entry: OUTSIDE, layer: null }]), { timeout: 5000 });
    expect(screen.queryByTestId("leave-dialog")).toBeNull();
  });

  it("asks nothing when the person leaves at once: what they typed is in the shared draft", async () => {
    const { now, saved, router, field } = await openOutside();
    Object.assign(now, { state: "in_review", asked: true });
    fireEvent.change(field, { target: { value: "Careers with us" } });
    void router.navigate({ to: "/changesets" });
    await waitFor(() => expect(router.state.location.pathname).toContain("/changesets"), { timeout: 5000 });
    expect(saved).toEqual([{ entry: OUTSIDE, layer: null }]);
    expect(screen.queryByTestId("leave-dialog")).toBeNull();
  });

  it("keeps a page that joined it before", async () => {
    const { now, saved, router, field } = await openOutside();
    fireEvent.change(field, { target: { value: "Careers with us" } });
    await waitFor(() => expect(saved).toHaveLength(1), { timeout: 5000 });
    Object.assign(now, { state: "in_review", asked: true });
    lookAgain();
    await screen.findByTestId("approval-note");
    fireEvent.change(field, { target: { value: "Careers with us, too" } });
    await waitFor(() => expect(saved).toEqual([{ entry: OUTSIDE, layer: SENT }, { entry: OUTSIDE, layer: SENT }]), { timeout: 5000 });
    expect(layerOf(router)).toBe(SENT);
  });

  it("gets nothing while it can't be read: the text stays, on the screen and in the browser, and is tried again", async () => {
    const { now, saved, field } = await openOutside();
    now.fails = true;
    Object.assign(now, { state: "in_review", asked: true });
    fireEvent.change(field, { target: { value: "Careers with us" } });
    await waitFor(() => expect(readText("ola@example.com", OUTSIDE, null)?.from.by).toBe("unread"), { timeout: 5000 });
    expect(saved).toEqual([]);
    expect(field.value).toBe("Careers with us");
    now.fails = false;
    window.dispatchEvent(new Event("online"));
    await waitFor(() => expect(saved).toEqual([{ entry: OUTSIDE, layer: null }]), { timeout: 5000 });
    expect(screen.getByTestId("editor-carried").textContent).toContain("was sent for approval");
    await waitFor(() => expect(readText("ola@example.com", OUTSIDE, null)).toBeNull());
  });

  it("brings the text back after a reload in the changeset, once that can be read", async () => {
    const first = await openOutside();
    first.now.fails = true;
    fireEvent.change(first.field, { target: { value: "Careers with us" } });
    await waitFor(() => expect(readText("ola@example.com", OUTSIDE, null)).not.toBeNull(), { timeout: 5000 });
    const kept = { ...localStorage };
    cleanup();
    for (const [key, value] of Object.entries(kept)) localStorage.setItem(key, value as string);
    const { saved, field } = await openOutside();
    expect(field.value).toBe("Careers with us");
    await waitFor(() => expect(saved).toEqual([{ entry: OUTSIDE, layer: SENT }]), { timeout: 5000 });
  });

  it("opens no page to write in while it can't be read", async () => {
    sessionStorage.setItem(KEY, SENT);
    const { fake, now, saved } = host();
    now.fails = true;
    const { router } = renderAt(`/admin/entries/${OUTSIDE}?changeset=${SENT}&mode=edit`, fake);
    const unread = await screen.findByTestId("layer-unread", {}, { timeout: 5000 });
    expect(screen.queryByRole("textbox", { name: /Heading/ })).toBeNull();
    expect(await axeViolations()).toEqual([]);
    now.fails = false;
    fireEvent.click(within(unread).getByRole("button", { name: "Try again" }));
    await heading();
    await waitFor(() => expect(layerOf(router)).toBeUndefined());
    expect(saved).toEqual([]);
  });

  it("takes a page the person chose it for after it was sent back", async () => {
    const { fake, saved } = host({ state: "open", returned: true });
    const { router } = renderAt(`/admin/entries/${OUTSIDE}?mode=edit`, fake);
    await heading();
    fireEvent.click(screen.getByTestId("working-in"));
    fireEvent.click(await screen.findByRole("menuitemradio", { name: /Summer news/ }));
    await waitFor(() => expect(layerOf(router)).toBe(SENT));
    fireEvent.change(await heading(), { target: { value: "Careers with us" } });
    await waitFor(() => expect(saved).toEqual([{ entry: OUTSIDE, layer: SENT }]), { timeout: 5000 });
  });
});

describe("a new page made while the tab works in a request that was sent", () => {
  const model = readForm(manifest as Parameters<typeof readForm>[0], "en");
  const newUnder = async (parent: string, options: Options = {}) => {
    sessionStorage.setItem(KEY, SENT);
    const all = host(options);
    render(
      <FakeAdmin services={servicesFor(all.fake)} queries={testQueryClient()}>
        <StoryRouter>
          <WorkingInSwitch />
          <NewEntryDialog isOpen onClose={() => undefined} types={[...model.types.values()]} scope={{ model, site: "main", changeset: SENT, locale: null }} parent={{ id: parent, label: NAMES[parent]! }} heading="New" />
        </StoryRouter>
      </FakeAdmin>,
    );
    const step = await screen.findByTestId("create-step");
    return { ...all, step, create: () => fireEvent.submit(step) };
  };

  it("goes to the shared draft under a live page of the request", async () => {
    const { made, step, create } = await newUnder(INSIDE);
    await waitFor(() => expect(step.textContent).toContain("It starts as a draft."));
    create();
    await waitFor(() => expect(made.map((m) => m.changeset)).toEqual([null]));
  });

  it.each([{ created: true }, { moved: true, live: false }])("goes into the request under a page that is only there, which the person is told first (%o)", async (options) => {
    const { made, create } = await newUnder(INSIDE, options);
    expect((await screen.findByTestId("joins-sent")).textContent).toContain("“Summer news” has been sent for approval. What you create here will be part of it.");
    expect(await axeViolations()).toEqual([]);
    create();
    await waitFor(() => expect(made.map((m) => m.changeset)).toEqual([SENT]));
  });

  it("isn't made before the person knows, when the request was sent with the dialog open", async () => {
    const { made, now, step, create } = await newUnder(INSIDE, { created: true, state: "open" });
    await waitFor(() => expect(step.textContent).toContain("in the changeset you work in"));
    Object.assign(now, { state: "in_review", asked: true });
    create();
    await screen.findByTestId("joins-sent");
    expect(made).toEqual([]);
    create();
    await waitFor(() => expect(made.map((m) => m.changeset)).toEqual([SENT]));
  });

  it("isn't made while the request can't be read", async () => {
    const { made, now, step, create } = await newUnder(INSIDE);
    now.fails = true;
    create();
    await waitFor(() => expect(step.querySelector('[role="alert"], .notice')).not.toBeNull(), { timeout: 5000 });
    expect(made).toEqual([]);
  });

  for (const [name, created, layer] of [["a live page goes to the shared draft", {}, null], ["a page made there goes into it, which the dialog says", { created: true }, SENT], ["a page moved there goes into it too", { moved: true, live: false }, SENT]] as const) {
    it(`as a copy of ${name}`, async () => {
      const { fake, made } = host(created);
      const { router } = renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=edit`, fake);
      await heading();
      fireEvent.click(screen.getByTestId("editor-more"));
      fireEvent.click(await screen.findByTestId("editor-menu-duplicate"));
      const confirm = await screen.findByTestId("entry-action-confirm");
      await waitFor(() => expect(confirm.hasAttribute("disabled")).toBe(false));
      expect(screen.queryByTestId("joins-sent") !== null).toBe(layer !== null);
      fireEvent.click(confirm);
      await waitFor(() => expect(made.map((m) => m.changeset)).toEqual([layer]));
      await waitFor(() => expect(router.state.location.pathname).toContain(COPY));
      expect(layerOf(router) ?? null).toBe(layer);
    });
  }
});

describe("a page that only the request has", () => {
  it.each([{ created: true }, { moved: true }])("opens there from an address without it, never as an empty one (%o)", async (how) => {
    const { fake, saved } = host({ ...how, live: false });
    rememberRecent("ola@example.com", { id: INSIDE, title: "Opening hours", type: "note", locale: null, changeset: null });
    const { router } = renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    await screen.findByTestId("approval-note");
    expect(layerOf(router)).toBe(SENT);
    expect((await heading()).value).toBe("Opening hours");
    expect(readRecent("ola@example.com").map((r) => [r.title, r.changeset])).toEqual([["Opening hours", SENT]]);
    fireEvent.change(await heading(), { target: { value: "Opening hours in May" } });
    await waitFor(() => expect(saved).toEqual([{ entry: INSIDE, layer: SENT }]), { timeout: 5000 });
  });

  it("is there again by Back after asking for approval", async () => {
    const { fake } = host({ moved: true, live: false, state: "open" });
    const { router } = renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=edit`, fake);
    await heading();
    fireEvent.click(await screen.findByRole("button", { name: /^Ask for approval/ }));
    fireEvent.click(await screen.findByTestId("request-review-confirm"));
    await waitFor(() => expect(router.state.location.pathname).toContain(`/changesets/${SENT}`));
    router.history.back();
    await screen.findByTestId("approval-note");
    expect((await heading()).value).toBe("Opening hours");
    expect(layerOf(router)).toBe(SENT);
    expect(readRecent("ola@example.com").map((r) => r.title)).toEqual(["Opening hours"]);
  });
});

describe("what a page says of a request's other changes", () => {
  it("says when a scheduled one takes it off the site", async () => {
    const { fake } = host({ state: "scheduled", change: "unpublish" });
    renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    const note = await screen.findByTestId("sent-note");
    expect(note.textContent).toMatch(/Opening hours will be taken down .*2030/);
    expect(note.textContent).toContain("It stays on the site until then.");
    expect(note.textContent).not.toContain("without them");
  });

  it("says that another language's changes wait", async () => {
    const { fake } = host({ drafts: ["nb"] });
    renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    const note = await screen.findByTestId("sent-note");
    await waitFor(() => expect(note.textContent).toMatch(/Your changes to Opening hours in Norwegian.* are waiting for approval\. You asked for approval/));
  });
});
