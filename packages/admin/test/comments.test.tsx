// Comments in the admin (docs/spec/15-comments.md#in-the-admin) against the demonstration's host: the marks the page is told of, a thread from
// its marker, a comment on selected words, the walk from one to the next, and the panel's tab with what goes to an agent. The overlay's
// own side is tested in packages/preview; here its messages are played.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ids } from "../demo/content.js";
import { demoHost } from "../demo/host.js";
import { assistantConfig } from "../testing/assistantFixtures.js";
import { commentOf, commentsHost, readComments, type FakeComment } from "../testing/commentsHost.js";
import { COLLECT_MS, LISTS_MS } from "../src/live/LiveProvider.js";
import { problem, type Call, type Handler, type RenderOptions, type TurnStep } from "../testing/fakeHost.js";
import { axeViolations, fakeHost, renderAt, sizeWindow, type FakeHost, type Json } from "./harness.js";

const PAGE = `/admin/entries/${ids.article}?locale=en&changeset=${ids.springIssue}&mode=browse`;
const AUTHOR = `/admin/entries/${ids.ingrid}?changeset=${ids.springIssue}`;
const SITE = "https://www.example.com";
const PREVIEW = `${SITE}/__aronia/preview?path=/#token={token}`;
const idOf = (n: number) => `0195f3c0-0000-7000-8000-${n.toString(16).padStart(12, "0")}`;
const [SUMMARY, SHIPS, CAFE, PACK, GUIDES] = [1, 2, 3, 4, 5].map(idOf) as [string, string, string, string, string];

/** The demonstration's host as a person who may read comments and not write, or with the assistant. */
function hostWith({ readOnly = false, assistant = false, operations: more = [], answer }: { readOnly?: boolean; assistant?: boolean; operations?: string[]; answer?: Handler } = {}) {
  const demo = demoHost().handler;
  return fakeHost(async (call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    const own = await answer?.(call);
    if (own) return own;
    const given = await demo(call);
    // The frame is another origin than the admin, as a site's is.
    if (path.endsWith("/v1/sites") && given && "body" in given) return { ...given, body: { ...(given.body as object), items: (given.body as { items: object[] }).items.map((s) => ({ ...s, preview: PREVIEW })) } as unknown as Json };
    if (!path.endsWith("/v1/access") || !given || !("body" in given)) return given;
    const access = given.body as { operations: string[]; permissions: string[] };
    const operations = readOnly ? [...access.operations.filter((o) => !o.startsWith("comments.") && o !== "entries.update"), ...readComments] : access.operations;
    return { ...given, body: { ...access, operations: [...operations, ...more], permissions: [...access.permissions, ...(assistant ? ["assistant.use"] : [])] } as unknown as Json };
  });
}

interface SiteWindow {
  postMessage: ReturnType<typeof vi.fn>;
}

/** The page in the frame, played: what it is told, and what it says. */
class Page {
  private constructor(
    readonly frame: HTMLIFrameElement,
    private readonly site: SiteWindow,
  ) {}

  static async open(features: string[] = ["compare", "browse", "comments"]): Promise<Page> {
    const frame = await screen.findByTestId<HTMLIFrameElement>("preview-frame");
    const site: SiteWindow = { postMessage: vi.fn() };
    Object.defineProperty(frame, "contentWindow", { configurable: true, get: () => site });
    const page = new Page(frame, site);
    page.says({ type: "aronia:ready", path: "/journal/a-weekend-in-bergen", features }, false);
    return page;
  }

  says(message: { [key: string]: Json }, gesture = true) {
    act(() => {
      if (gesture) this.frame.focus();
      window.dispatchEvent(new MessageEvent("message", { data: { version: PREVIEW_PROTOCOL_VERSION, ...message }, origin: SITE, source: this.site as unknown as Window }));
    });
  }

  /** The last set of comments the page was given. */
  told() {
    return this.sets().at(-1);
  }

  sets() {
    return this.site.postMessage.mock.calls.map(([m]) => m as { type: string; marks: { id: string; tone: string; label?: string; name?: string; quote?: string }[]; chosen: string | null; select: boolean }).filter((m) => m.type === "aronia:comments");
  }

  marks(chosen: string | null = null, entries: string[] = [ids.article], found = [SUMMARY, SHIPS, CAFE, PACK]) {
    this.says({ type: "aronia:marks", found, entries, chosen: chosen === null ? null : { id: chosen, rect: { x: 100, y: 100, width: 200, height: 20 } } }, false);
  }

  selects(quote: string | null = "the whole harbor", write = false, { y = 300, gesture = true }: { y?: number; gesture?: boolean } = {}) {
    this.says({ type: "aronia:selection", selection: quote === null ? null : { entry: ids.article, locale: "en", path: "body", quote, before: "day you see ", after: "; on a wet", rect: { x: 100, y, width: 120, height: 20 } }, ...(write ? { write: true } : {}) }, gesture);
  }

  presses(id: string | null, marker = true) {
    this.says({ type: "aronia:chosen", id, ...(marker ? { marker: true } : {}) });
  }
}

async function open(host: FakeHost = hostWith(), path = PAGE, options: RenderOptions = {}) {
  const shown = renderAt(path, host, options);
  await screen.findByTestId("entry-editor");
  return shown;
}

/** On the article with its comments marked. */
async function onThePage(host: FakeHost = hostWith(), options: RenderOptions = {}) {
  const shown = await open(host, PAGE, options);
  const page = await Page.open();
  await waitFor(() => expect(page.told()?.marks.length).toBeGreaterThan(3));
  page.marks();
  return { ...shown, host, page };
}

/** Ctrl+Alt+M on the admin; whether the key was left to what it writes. (happy-dom takes Alt for AltGr by itself.) */
function keys(altGr: boolean): boolean {
  const event = new KeyboardEvent("keydown", { code: "KeyM", key: "µ", ctrlKey: true, altKey: true, bubbles: true, cancelable: true });
  event.getModifierState = (name) => altGr && name === "AltGraph";
  act(() => void document.body.dispatchEvent(event));
  return !event.defaultPrevented;
}

const nora = { kind: "user", id: "nora@example.com", client: null, name: "Nora Berg" } as const;
const ola = { ...nora, id: "ola@example.com", name: "Ola Nordmann" } as const;
const article = { id: ids.article, type: "article", site: "journal", title: "A weekend in Bergen", address: null, changeset: null };
const author = { ...article, id: ids.ingrid, type: "author", title: "Ingrid Berg" };
const many = (count: number, entry: (i: number) => FakeComment["entry"]) => Array.from({ length: count }, (_, i) => commentOf(0x2000 + i, entry(i), `Number ${i + 1}`, nora, new Date().toISOString()));

/** The article with these comments, which somebody else changes too: `elsewhere` does, and the admin hears of it. */
async function shared(seed: FakeComment[], answer?: Handler) {
  const comments = commentsHost(seed, { me: nora });
  const host = hostWith({ answer: async (call) => (await answer?.(call)) ?? comments.handler(call) });
  const shown = await open(host);
  const page = await Page.open();
  await waitFor(() => expect(page.told()?.marks.length).toBeGreaterThan(0));
  const hear = () => act(async () => void (await shown.queries.invalidateQueries({ queryKey: ["comments"] })));
  const elsewhere = async (id: string, action: string) => {
    comments.handler({ method: "POST", path: `/api/authoring/v1/comments/${id}/${action}`, body: {} } as unknown as Call);
    await hear();
  };
  return { ...shown, host, page, hear, elsewhere };
}

const sent = (host: FakeHost, method: string, path: RegExp) => host.calls.filter((c) => c.method === method && path.test(new URL(c.path, "https://cms.example.com").pathname));
/** Whether a call reads comments, and what it asks for. */
const listing = (call: Call) => call.path.endsWith("/comments/list");
const asks = (call: Call) => (listing(call) ? (call.body as { [key: string]: Json }) : {});
const press = (testId: string) => act(async () => void fireEvent.click(screen.getByTestId(testId)));
const type = (testId: string, value: string) => fireEvent.change(screen.getByTestId(testId), { target: { value } });
const thread = () => screen.queryByTestId("comment-thread")?.dataset["comment"];
const rows = () => screen.getAllByTestId("comment-row");

beforeEach(() => sizeWindow(1440));
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
  vi.restoreAllMocks();
});

describe("comments on the page", () => {
  it("tells the page which to mark, by who wrote them, those fixed apart", async () => {
    const { page } = await onThePage();
    const told = page.told()!;
    expect(told).toMatchObject({ chosen: null, select: true });
    expect(told.marks.find((m) => m.id === CAFE)).toMatchObject({ tone: "open", label: "NB · 2", name: "Comment from Nora Berg" });
    // The site's page learns who wrote, and nothing of what.
    expect(JSON.stringify(told)).not.toContain("closed until June");
    expect(told.marks.find((m) => m.id === PACK)).toMatchObject({ tone: "fixed", label: "Fixed · 2" });
    expect(screen.getByTestId("comments-button").getAttribute("aria-label")).toBe("Comments, 3 open on this page");
  });

  it("marks nothing in Edit, nor while the marks are hidden, and remembers that", async () => {
    const { page } = await onThePage();
    await press("comments-button");
    await act(async () => void fireEvent.click(screen.getByRole("checkbox", { name: "Show comments on the page" })));
    expect(page.told()?.marks).toEqual([]);
    expect(localStorage.getItem("aronia:comment-marks")).toBe("hidden");
    // The chosen one is marked all the same: its thread stands at it.
    page.presses(CAFE);
    await waitFor(() => expect(page.told()?.marks.map((m) => m.id)).toEqual([CAFE]));
  });

  it("opens a thread from its marker as a dialog with the focus, and gives the focus back to the page", async () => {
    const { page } = await onThePage();
    page.presses(CAFE);
    const dialog = await screen.findByRole("dialog", { name: "Comment, 3 of 4 on this page" });
    page.marks(CAFE);
    expect(document.activeElement).toBe(dialog);
    expect(page.told()).toMatchObject({ chosen: CAFE });
    expect(within(dialog).getByText("Yes, the restaurant is open all year.")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
    fireEvent.keyDown(dialog, { key: "Escape" });
    expect(screen.queryByTestId("comment-popover")).toBeNull();
    expect(page.told()).toMatchObject({ chosen: null });
    await waitFor(() => expect(document.activeElement).toBe(page.frame));
  });

  it("opens marked words after the time a double-click takes, and a press beside them closes the thread", async () => {
    const { page } = await onThePage();
    page.presses(SHIPS, false);
    expect(screen.queryByTestId("comment-popover")).toBeNull();
    await waitFor(() => expect(thread()).toBe(SHIPS));
    page.presses(null, false);
    expect(screen.queryByTestId("comment-popover")).toBeNull();
  });

  it("hears nothing the page says without the person in it", async () => {
    const { page } = await onThePage();
    page.says({ type: "aronia:chosen", id: CAFE, marker: true }, false);
    page.says({ type: "aronia:selection", selection: null, write: true }, false);
    await new Promise((r) => setTimeout(r, 30));
    expect(screen.queryByTestId("comment-popover")).toBeNull();
  });

  it("goes through the page's comments, keeping the focus on the button", async () => {
    const { page } = await onThePage();
    page.presses(PACK);
    await waitFor(() => expect(thread()).toBe(PACK));
    const next = screen.getByTestId("comment-next");
    next.focus();
    await press("comment-next");
    await waitFor(() => expect(thread()).toBe(SUMMARY));
    expect(document.activeElement).toBe(screen.getByTestId("comment-next"));
    await press("comment-previous");
    await waitFor(() => expect(thread()).toBe(PACK));
  });
});

describe("writing a comment", () => {
  it("comments on selected words, and opens the new thread", async () => {
    const { page, host } = await onThePage();
    page.selects();
    await press("comment-here");
    const box = screen.getByTestId("comment-new");
    expect(document.activeElement).toBe(box);
    expect(screen.getByTestId("comment-composer").textContent).toContain("the whole harbor");
    expect(page.told()?.marks[0]).toMatchObject({ id: "draft", tone: "draft", quote: "the whole harbor" });
    expect((screen.getByTestId("comment-send") as HTMLButtonElement).disabled).toBe(true);
    type("comment-new", "Which harbor? ");
    fireEvent.keyDown(box, { key: "Enter", ctrlKey: true });
    await waitFor(() => expect(screen.getByTestId("comment-thread").textContent).toContain("Which harbor?"));
    expect(sent(host, "POST", /\/comments$/)[0]!.body).toEqual({ entry: ids.article, locale: "en", path: "body", quote: "the whole harbor", before: "day you see ", after: "; on a wet", body: "Which harbor?", changeset: ids.springIssue });
  });

  it("keeps the editor's next tip until nothing is being written", async () => {
    await onThePage();
    const tip = () => screen.queryByTestId("editor-tip")?.getAttribute("data-tip-shown") ?? null;
    await waitFor(() => expect(tip()).toBe("request"));
    expect(keys(false)).toBe(false);
    await screen.findByTestId("comment-composer");
    expect(tip()).toBe("request");
    fireEvent.click(screen.getByRole("button", { name: "Got it" }));
    await act(() => new Promise((resolve) => setTimeout(resolve, 150)));
    expect(tip()).toBeNull();
    await press("comment-cancel");
    await waitFor(() => expect(tip()).toBe("edit"));
  });

  it("starts with the keys from the admin and from the page, on the page where nothing is selected", async () => {
    const { page, host } = await onThePage();
    page.selects(null, true);
    expect(await screen.findByText("The whole page")).toBeTruthy();
    await press("comment-cancel");
    // AltGr+M, which Windows reports as Ctrl and Alt, writes µ and starts nothing.
    expect(keys(true)).toBe(true);
    expect(screen.queryByTestId("comment-composer")).toBeNull();
    expect(keys(false)).toBe(false);
    type("comment-new", "Add a map.");
    await press("comment-send");
    await waitFor(() => expect(sent(host, "POST", /\/comments$/)).toHaveLength(1));
    expect(sent(host, "POST", /\/comments$/)[0]!.body).toEqual({ entry: ids.article, body: "Add a map.", changeset: ids.springIssue });
  });

  it("keeps what is typed through Escape, a press beside it and a refusal", async () => {
    const host = hostWith({ answer: (call) => (call.method === "POST" && /\/comments$/.test(call.path) ? problem(403, "forbidden", "permission", "You may not comment here.", "Ask an administrator.") : undefined) });
    const { page } = await onThePage(host);
    page.selects();
    await press("comment-here");
    type("comment-new", "Which harbor?");
    fireEvent.keyDown(screen.getByTestId("comment-new"), { key: "Escape" });
    page.presses(null, false);
    expect((screen.getByTestId("comment-new") as HTMLTextAreaElement).value).toBe("Which harbor?");
    await press("comment-send");
    expect(await screen.findByText(/You may not comment here/)).toBeTruthy();
    expect((screen.getByTestId("comment-new") as HTMLTextAreaElement).value).toBe("Which harbor?");
  });

  it("stands beside Edit this at a word double-clicked", async () => {
    const { page } = await onThePage();
    const word = { x: 100, y: 300, width: 40, height: 20 };
    page.says({ type: "aronia:offer", offer: { entry: ids.article, locale: "en", path: "heading", rect: word, word, caret: { text: "A weekend in Bergen", nth: 0, at: 4, from: 2, to: 9 } } });
    page.selects("weekend");
    await screen.findByTestId("edit-here");
    expect(screen.queryByTestId("comment-here")).toBeNull();
    await press("edit-here-comment");
    expect(screen.queryByTestId("edit-here")).toBeNull();
    expect(screen.getByTestId("comment-composer").textContent).toContain("weekend");
  });

  it("moves the button along with its words when the page scrolls under a focus that is elsewhere", async () => {
    const { page } = await onThePage();
    page.selects();
    const top = screen.getByTestId("comment-here").style.top;
    screen.getByTestId("comments-button").focus();
    page.selects("the whole harbor", false, { y: 120, gesture: false });
    expect(screen.getByTestId("comment-here").style.top).not.toBe(top);
    // Other words are the person's only when they are in the page.
    page.selects("funicular", false, { y: 120, gesture: false });
    await press("comment-here");
    expect(screen.getByTestId("comment-composer").textContent).toContain("the whole harbor");
  });

  it("offers nothing for words selected before Browse was left", async () => {
    const { page, router } = await onThePage();
    page.selects();
    const go = (mode: string) => act(async () => void (await router.navigate({ to: "/entries/$id", params: { id: ids.article }, search: { locale: "en", changeset: ids.springIssue, mode } as never })));
    await go("edit");
    page.selects(null);
    await go("browse");
    expect(screen.queryByTestId("comment-here")).toBeNull();
  });

  it("takes the button away when the selection goes", async () => {
    const { page } = await onThePage();
    page.selects();
    expect(screen.getByTestId("comment-here")).toBeTruthy();
    page.selects(null);
    expect(screen.queryByTestId("comment-here")).toBeNull();
  });
});

describe("a thread", () => {
  it("takes an answer", async () => {
    const { page, host } = await onThePage();
    page.presses(SHIPS);
    await screen.findByTestId("comment-thread");
    type("comment-reply", "On it.");
    screen.getByTestId("comment-reply-send").focus();
    await press("comment-reply-send");
    await waitFor(() => expect(screen.getByTestId("comment-thread").textContent).toContain("On it."));
    expect((screen.getByTestId("comment-reply") as HTMLTextAreaElement).value).toBe("");
    expect(document.activeElement).toBe(screen.getByTestId("comment-popover"));
    expect(sent(host, "POST", /\/replies$/)[0]!.body).toMatchObject({ body: "On it." });
  });

  it("goes on to the next comment when one is resolved while the list is open", async () => {
    const { page } = await onThePage();
    await press("comments-button");
    await act(async () => void fireEvent.click(within(rows()[0]!).getByRole("button")));
    await waitFor(() => expect(thread()).toBe(SUMMARY));
    page.marks(SUMMARY);
    await press("comment-resolve");
    await waitFor(() => expect(thread()).toBe(SHIPS));
    await waitFor(() => expect(rows().map((r) => r.dataset["comment"])).not.toContain(SUMMARY));
    expect(screen.getByText("Comment resolved")).toBeTruthy();
  });

  it("closes when the one opened from the page is resolved", async () => {
    const { page } = await onThePage();
    page.presses(CAFE);
    await screen.findByTestId("comment-thread");
    await press("comment-resolve");
    await waitFor(() => expect(screen.queryByTestId("comment-popover")).toBeNull());
    await waitFor(() => expect(page.told()?.marks.map((m) => m.id)).not.toContain(CAFE));
  });

  it("says which request it is fixed in, and can be reopened", async () => {
    const { page } = await onThePage();
    page.presses(PACK);
    const fixed = await screen.findByTestId("comment-fixed");
    expect(within(fixed).getByRole("link", { name: "Fixed in Spring issue" }).getAttribute("href")).toContain(ids.springIssue);
    expect(screen.queryByTestId("comment-reply")).toBeNull();
    await press("comment-reopen");
    await waitFor(() => expect(screen.getByTestId("comment-reply")).toBeTruthy());
  });

  it("says which words it was about when they have changed", async () => {
    const { page } = await onThePage();
    page.presses(SUMMARY);
    expect((await screen.findByTestId("comment-text-changed")).textContent).toContain("Three days in Bergen, in any weather.");
  });

  it("deletes the person's own after asking", async () => {
    const { page, host } = await onThePage();
    page.presses(SHIPS);
    fireEvent.click(await screen.findByRole("button", { name: "Delete comment" }));
    expect(sent(host, "POST", /\/delete$/)).toHaveLength(0);
    const ask = await screen.findByRole("alertdialog");
    await act(async () => void fireEvent.click(within(ask).getByRole("button", { name: "Delete comment" })));
    await waitFor(() => expect(screen.queryByTestId("comment-popover")).toBeNull());
    expect(sent(host, "POST", /\/delete$/)).toHaveLength(1);
  });
});

describe("a comment somebody else changes", () => {
  const two = () => [commentOf(1, article, "Shorter.", ola, new Date().toISOString(), { anchor: { locale: "en", path: "body", quote: "harbor" } }), commentOf(2, article, "Longer.", ola, new Date().toISOString())];
  const begin = async (answer?: Handler) => {
    const given = await shared(two(), answer);
    given.page.presses(idOf(1));
    await screen.findByTestId("comment-thread");
    given.page.marks(idOf(1));
    const box = screen.getByTestId("comment-reply");
    box.focus();
    return { ...given, box };
  };

  it("keeps half an answer and the focus when they resolve it, says who did, and takes the answer all the same", async () => {
    const { elsewhere, box, host, page } = await begin();
    type("comment-reply", "On it, but");
    await elsewhere(idOf(1), "resolve");
    await waitFor(() => expect(screen.getByTestId("comment-resolved").textContent).toBe("Resolved by Nora Berg"));
    expect(within(screen.getByTestId("comment-thread")).getByRole("status").textContent).toBe("Resolved by Nora Berg");
    expect(document.activeElement).toBe(box);
    expect((box as HTMLTextAreaElement).value).toBe("On it, but");
    expect(page.told()).toMatchObject({ chosen: idOf(1) });
    await press("comment-reply-send");
    await waitFor(() => expect(sent(host, "POST", /\/replies$/)).toHaveLength(1));
  });

  it("takes the focus itself when what had it goes", async () => {
    const { elsewhere } = await begin();
    await elsewhere(idOf(1), "resolve");
    await waitFor(() => expect(screen.queryByTestId("comment-reply")).toBeNull());
    expect(document.activeElement).toBe(screen.getByTestId("comment-popover"));
  });

  it("says so when they delete it, leaves the answer to copy, and tells the page of no comment that isn't there", async () => {
    const { elsewhere, page } = await begin();
    type("comment-reply", "On it, but");
    await elsewhere(idOf(1), "delete");
    const gone = await screen.findByTestId("comment-gone");
    expect(within(gone).getByRole("status").textContent).toBe("This comment has been deleted.");
    expect(document.activeElement).toBe(screen.getByTestId("comment-popover"));
    expect(page.told()).toMatchObject({ chosen: null });
    expect(page.told()!.marks.map((m) => m.id)).toEqual([idOf(2)]);
    expect((within(gone).getByRole("textbox", { name: "Your reply, which wasn't sent" }) as HTMLTextAreaElement).value).toBe("On it, but");
    const writeText = vi.spyOn(navigator.clipboard, "writeText").mockResolvedValue();
    await press("comment-copy-text");
    expect(writeText).toHaveBeenCalledWith("On it, but");
    expect(await axeViolations()).toEqual([]);
    // Escape doesn't throw the text away; closing does.
    fireEvent.keyDown(document.body, { key: "Escape" });
    expect(screen.getByTestId("comment-gone")).toBeTruthy();
    await press("comment-close");
    expect(screen.queryByTestId("comment-popover")).toBeNull();
  });

  it("stays as it was while it can't be read, with a way to read it again", async () => {
    let down = false;
    const { elsewhere, box } = await begin((call) => (down && asks(call)["ids"] !== undefined ? problem(503, "unavailable", "busy", "The host is busy.", "Try again.") : undefined));
    type("comment-reply", "On it, but");
    down = true;
    await elsewhere(idOf(1), "resolve");
    expect(await screen.findByText(/The host is busy/)).toBeTruthy();
    expect(document.activeElement).toBe(box);
    expect(screen.getByTestId("comment-thread").textContent).toContain("Shorter.");
    down = false;
    await press("comment-again");
    await waitFor(() => expect(screen.getByTestId("comment-resolved").textContent).toBe("Resolved by Nora Berg"));
    expect(screen.queryByText(/The host is busy/)).toBeNull();
  });

  it("stays open, with its answer and the focus, when the language or the layer changes", async () => {
    // (The demonstration has the article in English alone.)
    const demo = demoHost().handler;
    const { router, box } = await begin(async (call) => {
      if (call.method !== "GET" || !call.path.includes(`/entries/${ids.article}`) || !call.path.includes("locale=nb")) return undefined;
      const given = await demo({ ...call, path: call.path.replace("locale=nb", "locale=en") });
      return given && "body" in given ? { ...given, body: { ...(given.body as object), locale: "nb" } as unknown as Json } : given;
    });
    type("comment-reply", "On it, but");
    for (const search of [{ locale: "nb", changeset: ids.springIssue, mode: "browse" }, { locale: "nb", mode: "browse" }]) {
      await act(async () => void (await router.navigate({ to: "/entries/$id", params: { id: ids.article }, search: search as never })));
      await waitFor(() => expect(router.state.location.search).toMatchObject({ locale: "nb" }));
      await waitFor(() => expect(screen.getByTestId("entry-editor")).toBeTruthy());
      await act(async () => void (await new Promise((r) => setTimeout(r, 100))));
      expect(thread()).toBe(idOf(1));
      expect((screen.getByTestId("comment-reply") as HTMLTextAreaElement).value).toBe("On it, but");
      expect(document.activeElement).toBe(box);
    }
  });

  it("says nothing of changed text where the host didn't compare it", async () => {
    const { page } = await shared([commentOf(1, article, "Wrong link.", ola, new Date().toISOString(), { anchor: { locale: "en", path: "cta.link", quote: "Read more" }, textChanged: null })]);
    page.presses(idOf(1));
    await screen.findByTestId("comment-thread");
    expect(screen.queryByTestId("comment-text-changed")).toBeNull();
    expect(screen.getByTestId("comment-thread").textContent).toContain("Read more");
  });
});

describe("more comments than one read has", () => {
  it("marks those of every entry the page shows, however far down the site's list they are", async () => {
    const { page } = await shared([...many(130, () => ({ ...article, id: "0195f3c0-0000-7000-8000-00000000aaaa" })), commentOf(7, article, "Here.", nora, new Date().toISOString()), commentOf(8, author, "New portrait.", nora, new Date().toISOString())]);
    page.marks(null, [ids.article, ids.ingrid], [idOf(7)]);
    await waitFor(() => expect(page.told()!.marks.map((m) => m.id)).toEqual([idOf(7), idOf(8)]));
    page.marks(null, [ids.article, ids.ingrid], [idOf(7), idOf(8)]);
    await waitFor(() => expect(screen.getByTestId("comments-button").getAttribute("aria-label")).toBe("Comments, 2 open on this page"));
  });

  it("walks past the first hundred both ways, and counts all of them", async () => {
    const seed = many(142, () => article);
    const { page } = await shared(seed);
    page.marks(null, [ids.article], seed.map((c) => c.id));
    await press("comments-button");
    await act(async () => void fireEvent.click(within(rows()[99]!).getByRole("button")));
    const title = () => screen.getByTestId("comment-popover").querySelector("h2")!.textContent;
    expect(title()).toContain("100 of 142 on the site");
    await press("comment-next");
    await waitFor(() => expect(title()).toContain("101 of 142 on the site"));
    expect(thread()).toBe(seed[100]!.id);
  });

  it("goes back from the first to the very last", async () => {
    const seed = many(242, () => article);
    await shared(seed);
    await press("comments-button");
    await act(async () => void fireEvent.click(within(rows()[0]!).getByRole("button")));
    await press("comment-previous");
    await waitFor(() => expect(thread()).toBe(seed[241]!.id));
    expect(screen.getByTestId("comment-popover").textContent).toContain("242 of 242 on the site");
  });

  it("says so when the rest can't be read, and stays where it is", async () => {
    const seed = many(142, () => article);
    await shared(seed, (call) => (asks(call)["cursor"] !== undefined && asks(call)["entries"] === undefined ? problem(503, "unavailable", "busy", "The host is busy.", "Try again.") : undefined));
    await press("comments-button");
    await act(async () => void fireEvent.click(within(rows()[99]!).getByRole("button")));
    await press("comment-next");
    expect(await screen.findByText("The other comments couldn't be read. Try again.")).toBeTruthy();
    expect(thread()).toBe(seed[99]!.id);
  });
});

describe("what is read again", () => {
  const LAYER = ids.springIssue;
  const others = Array.from({ length: 199 }, (_, i) => `0195f3c0-0000-7000-9000-${i.toString(16).padStart(12, "0")}`);
  const entriesOf = (count: number) => [ids.article, ...others.slice(0, count - 1)];
  const hint = (type: string, entry: string | null = ids.article, changeset: string | null = LAYER) => ({ event: "change", data: { id: 5, type, entry, locale: "en", changeset, fields: [], actor: null, at: "2026-12-01T10:00:00Z" } });

  /** The article on a site with more open comments than a page of the list has, and a live stream that says what `tell` gives it. */
  async function live(count: number) {
    const comments = commentsHost([...many(150, (i) => ({ ...article, id: entriesOf(count)[i % count]! })), ...many(1, () => author).map((c) => ({ ...c, id: idOf(0x3000) }))], { me: nora });
    const steps: TurnStep[] = [{ event: "ready", id: "1", data: { changed: false } }];
    let wake: () => void = () => undefined;
    const wait = () => steps.push({ wait: new Promise<void>((resolve) => (wake = resolve)) });
    wait();
    const host = hostWith({
      answer: async (call) => {
        if (call.path.endsWith("/v1/live")) return { status: 200, events: steps };
        return comments.handler(call);
      },
      operations: ["live.stream"],
    });
    await open(host);
    const page = await Page.open();
    await waitFor(() => expect(page.told()?.marks.length).toBeGreaterThan(0));
    page.marks(null, entriesOf(count), []);
    const reads = () => host.calls.filter(listing);
    if (count > 1) await waitFor(() => expect(reads().some((c) => (asks(c)["entries"] as string[] | undefined)?.length === count)).toBe(true));
    await settled(() => reads().length);
    return {
      reads,
      tell: async (...hints: ReturnType<typeof hint>[]) => {
        const go = wake;
        steps.push(...(hints as TurnStep[]));
        wait();
        await act(async () => {
          go();
          await vi.advanceTimersByTimeAsync(COLLECT_MS + 20);
        });
      },
    };
  }

  /** Until a count has stood still for a while. */
  async function settled(count: () => number) {
    for (let before = -1; before !== count(); ) {
      before = count();
      await act(async () => void (await vi.advanceTimersByTimeAsync(200)));
    }
  }

  beforeEach(() => void vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "setTimeout", "clearTimeout", "Date"], shouldAdvanceTime: true }));
  afterEach(() => void vi.useRealTimers());

  it.each([2, 41, 200])("takes as few calls for %i entries as for one", async (count) => {
    const { reads, tell } = await live(count);
    const after = async (...hints: ReturnType<typeof hint>[]) => {
      const before = reads().length;
      await act(async () => void (await vi.advanceTimersByTimeAsync(LISTS_MS)));
      await tell(...hints);
      await settled(() => reads().length);
      return reads().slice(before);
    };
    // Somebody saves: only the page's, a hundred at a time. Two pages for its 150 comments, however many entries have them.
    const save = await after(hint("entry.draftSaved"));
    expect(save.map((c) => (asks(c)["entries"] as string[]).length)).toEqual([count, count]);
    // Somebody comments: the site's first page too.
    expect((await after(hint("comment.created"))).length).toBe(3);
    // What can't have changed a comment here reads nothing.
    expect(await after(hint("entry.draftSaved", ids.ingrid), hint("entry.published", ids.ingrid), hint("entry.draftSaved", ids.article, null), hint("changeset.approved", null))).toEqual([]);
  });

  it("is read at most every few seconds while somebody types for a minute", async () => {
    const { reads, tell } = await live(200);
    const before = reads().length;
    for (let second = 0; second < 60; second++) {
      await tell(hint("entry.draftSaved"), hint("comment.replied"));
      await act(async () => void (await vi.advanceTimersByTimeAsync(1000 - COLLECT_MS - 20)));
    }
    // 13 times at most, 3 calls each: far from the 1,200 a minute a person has.
    expect(reads().length - before).toBeGreaterThan(20);
    expect(reads().length - before).toBeLessThanOrEqual(39);
  });

  it("tells the page only of its own entry's comments until it says what else it shows", async () => {
    const seed = [commentOf(7, article, "Here.", nora, new Date().toISOString()), commentOf(8, author, "New portrait.", nora, new Date().toISOString(), { anchor: { path: "name", quote: "A secret draft" } })];
    const { page } = await shared(seed);
    await press("comments-button");
    await waitFor(() => expect(rows()).toHaveLength(2));
    expect(page.told()!.marks.map((m) => m.id)).toEqual([idOf(7)]);
    page.marks(null, [ids.article, ids.ingrid], [idOf(7)]);
    await waitFor(() => expect(page.told()!.marks.map((m) => m.id)).toEqual([idOf(7), idOf(8)]));
    page.marks(null, [ids.article], [idOf(7)]);
    await waitFor(() => expect(page.told()!.marks.map((m) => m.id)).toEqual([idOf(7)]));
    const before = page.sets().length;
    // Opened from the list, its thread goes to its own entry: while the article is the open one, its page isn't told of it.
    await act(async () => void fireEvent.click(within(rows()[1]!).getByRole("button")));
    await waitFor(() => expect(thread()).toBe(idOf(8)));
    expect(page.sets()[before]!.marks.map((m) => m.id)).toEqual([idOf(7)]);
  });

  it("leaves out what the page names that can't be an entry", async () => {
    const seed = [commentOf(7, article, "Here.", nora, new Date().toISOString()), commentOf(8, author, "New portrait.", nora, new Date().toISOString())];
    const { page, host } = await shared(seed);
    page.marks(null, [ids.article, "foo", "/nowhere", ids.ingrid], [idOf(7)]);
    await waitFor(() => expect(page.told()!.marks.map((m) => m.id)).toEqual([idOf(7), idOf(8)]));
    expect(host.calls.filter(listing).map((c) => asks(c)["entries"]).filter(Boolean).at(-1)).toEqual([ids.article, ids.ingrid]);
  });

  it("is read again for what happened during a first read", async () => {
    const comments = commentsHost(many(1, () => article), { me: nora });
    let go = () => {};
    const waits = new Promise<void>((resolve) => (go = resolve));
    const steps: TurnStep[] = [{ event: "ready", id: "1", data: { changed: false } }, hint("comment.created") as TurnStep, { wait: new Promise<void>(() => {}) }];
    const host = hostWith({
      answer: async (call) => {
        if (call.path.endsWith("/v1/live")) return { status: 200, events: steps };
        if (listing(call)) await waits;
        return comments.handler(call);
      },
      operations: ["live.stream"],
    });
    await open(host);
    const ofPage = () => host.calls.filter((c) => listing(c) && asks(c)["entries"] !== undefined).length;
    await settled(ofPage);
    expect(ofPage()).toBe(1);
    await act(async () => go());
    await waitFor(() => expect(ofPage()).toBe(2), { timeout: 4000 });
  });

  it("counts every open comment on the tab, before and after the last page is read", async () => {
    const fixedIn = { changeset: null, title: null, state: null, owner: null, by: nora, agent: false, at: new Date().toISOString() };
    const comments = commentsHost(many(5, () => article).map((c, i) => ({ ...c, fixedIn: i < 2 ? fixedIn : null })), { me: nora, pageSize: 3 });
    await open(hostWith({ answer: comments.handler }));
    await press("comments-button");
    const counted = () => screen.getByTestId("panel-tab-comments").textContent;
    await waitFor(() => expect(counted()).toContain("5"));
    await act(async () => void fireEvent.click(screen.getByRole("button", { name: "Show more comments" })));
    await waitFor(() => expect(rows()).toHaveLength(5));
    expect(counted()).toContain("5");
  });
});

describe("text on its way", () => {
  /** Holds what matches back until it is let go. */
  function held(match: RegExp) {
    let go = () => {};
    const waits = new Promise<void>((resolve) => (go = resolve));
    const answer: Handler = async (call) => void (call.method === "POST" && match.test(call.path) ? await waits : undefined);
    return { answer, go: () => act(async () => void go()) };
  }

  it("isn't there to be sent again when the composer was closed meanwhile", async () => {
    const { answer, go } = held(/\/comments$/);
    const { page, host } = await onThePage(hostWith({ answer }));
    page.selects();
    await press("comment-here");
    type("comment-new", "Which harbor?");
    await press("comment-send");
    await press("comment-close");
    page.selects();
    await press("comment-here");
    // Still on its way: shown, and neither changed nor sent once more.
    expect((screen.getByTestId("comment-new") as HTMLTextAreaElement).readOnly).toBe(true);
    await press("comment-send");
    await press("comment-close");
    await go();
    page.selects();
    await press("comment-here");
    await waitFor(() => expect((screen.getByTestId("comment-new") as HTMLTextAreaElement).value).toBe(""));
    expect(sent(host, "POST", /\/comments$/)).toHaveLength(1);
  });

  it("is the same for an answer, and a refusal nobody saw is said", async () => {
    const { answer, go } = held(/\/replies$/);
    const { page } = await onThePage(hostWith({ answer: async (call) => (await answer(call)) ?? (/\/replies$/.test(call.path) ? problem(403, "forbidden", "permission", "You may not answer here.", "") : undefined) }));
    page.presses(SHIPS);
    await screen.findByTestId("comment-thread");
    type("comment-reply", "On it.");
    await press("comment-reply-send");
    await press("comment-close");
    await go();
    expect(await screen.findByText("Not sent. Your text is kept where you wrote it.")).toBeTruthy();
    page.presses(SHIPS);
    await screen.findByTestId("comment-thread");
    expect((screen.getByTestId("comment-reply") as HTMLTextAreaElement).value).toBe("On it.");
    expect(screen.getByText(/You may not answer here/)).toBeTruthy();
  });

  it("belongs to its words: others start empty, and it is there when they are chosen again", async () => {
    const { page } = await onThePage();
    const write = async (quote: string) => {
      page.selects(quote);
      await press("comment-here");
      return screen.getByTestId("comment-new") as HTMLTextAreaElement;
    };
    await write("the whole harbor");
    type("comment-new", "Which harbor?");
    await press("comment-close");
    expect((await write("funicular")).value).toBe("");
    await press("comment-close");
    expect((await write("the whole harbor")).value).toBe("Which harbor?");
  });

  it("outlives a session that ends, for the person who wrote it", async () => {
    const { page, unmount } = await onThePage();
    page.presses(SHIPS);
    await screen.findByTestId("comment-thread");
    type("comment-reply", "On it, but");
    unmount();
    cleanup();
    const again = await onThePage();
    again.page.presses(SHIPS);
    await screen.findByTestId("comment-thread");
    expect((screen.getByTestId("comment-reply") as HTMLTextAreaElement).value).toBe("On it, but");
  });
});

describe("the Comments tab", () => {
  it("lists the site's by page, those fixed or waiting for an answer unticked", async () => {
    await onThePage();
    await press("comments-button");
    expect(screen.getByTestId("panel-tab-comments").getAttribute("aria-selected")).toBe("true");
    const tab = screen.getByTestId("comments-tab");
    expect(within(tab).getAllByRole("heading").map((h) => h.textContent)).toEqual(["A weekend in Bergen", "Ingrid Berg"]);
    expect(rows().map((r) => (within(r).getByRole("checkbox") as HTMLInputElement).checked)).toEqual([true, true, true, false, false]);
    expect(within(tab).getByText("Claude needs you")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
    await press("comments-scope-page");
    expect(rows().map((r) => r.dataset["comment"])).toEqual([SUMMARY, SHIPS, CAFE, PACK]);
  });

  it("copies a prompt that names the site and the ticked comments, and none of their text", async () => {
    await onThePage();
    const writeText = vi.spyOn(navigator.clipboard, "writeText").mockResolvedValue();
    await press("comments-button");
    await act(async () => void fireEvent.click(within(rows()[0]!).getByRole("checkbox")));
    expect(screen.queryByTestId("comments-ask-assistant")).toBeNull();
    expect(screen.getByTestId("comments-copy").textContent).toBe("Copy 2 for an agent");
    await press("comments-copy");
    const text = writeText.mock.calls[0]![0];
    expect(text).toContain("journal");
    expect(text).toContain(`${SHIPS}, ${CAFE}`);
    for (const tool of ["list_comments", "mark_comment_fixed", "reply_to_comment"]) expect(text).toContain(tool);
    expect(text).not.toContain(SUMMARY);
    expect(text).not.toContain("summer schedule");
  });

  it("names the changeset to an agent for content that is nowhere else", async () => {
    await shared([commentOf(1, article, "Shorter.", nora, new Date().toISOString()), commentOf(2, { ...author, changeset: ids.springIssue }, "New portrait.", nora, new Date().toISOString())]);
    const writeText = vi.spyOn(navigator.clipboard, "writeText").mockResolvedValue();
    await press("comments-button");
    await press("comments-copy");
    const [ask, more, ...rest] = writeText.mock.calls[0]![0].split("\n\n");
    expect(ask).toContain(`${idOf(1)}, ${idOf(2)}`);
    expect(more).toContain(ids.springIssue);
    expect(more).toContain(idOf(2));
    expect(more).not.toContain(idOf(1));
    expect(rest).toEqual([]);
  });

  it("shows the prompt where the browser won't copy, and asks to choose when none is ticked", async () => {
    await onThePage();
    vi.spyOn(navigator.clipboard, "writeText").mockRejectedValue(new Error("denied"));
    await press("comments-button");
    await press("comments-copy");
    expect((screen.getByRole("textbox", { name: /Copy/ }) as HTMLTextAreaElement).value).toContain(SHIPS);
    for (const row of rows().slice(0, 3)) await act(async () => void fireEvent.click(within(row).getByRole("checkbox")));
    expect(screen.getByTestId("comments-copy").textContent).toBe("Choose comments to fix");
    expect((screen.getByTestId("comments-copy") as HTMLButtonElement).disabled).toBe(true);
  });

  it("asks the assistant where there is one, in its conversation", async () => {
    const { host } = await onThePage(
      hostWith({ assistant: true, answer: (call) => (call.path.endsWith("/assistant/turns") ? { status: 200, events: [] } : undefined) }),
      { assistant: assistantConfig },
    );
    await press("comments-button");
    expect(screen.getByTestId("comments-ask-assistant").textContent).toBe("Ask the assistant to fix 3");
    expect(screen.getByTestId("comments-copy")).toBeTruthy();
    await press("comments-ask-assistant");
    await waitFor(() => expect(sent(host, "POST", /\/assistant\/turns$/)).toHaveLength(1));
    expect(JSON.stringify(sent(host, "POST", /\/assistant\/turns$/)[0]!.body)).toContain(SHIPS);
    expect(screen.getByTestId("panel-tab-assistant").getAttribute("aria-selected")).toBe("true");
  });

  it("leaves a crowded row of tabs its names for those who don't see it", async () => {
    // The words are wider than the row, as in large text or a long language.
    vi.spyOn(HTMLElement.prototype, "clientWidth", "get").mockReturnValue(270);
    const wide = vi.spyOn(HTMLElement.prototype, "offsetWidth", "get").mockReturnValue(271);
    await onThePage(hostWith({ assistant: true }), { assistant: assistantConfig });
    const today = screen.getByTestId("panel-tab-today");
    expect(today.title).toBe("Today");
    expect(screen.getByRole("tab", { name: /^Comments/ })).toBe(screen.getByTestId("panel-tab-comments"));
    await press("panel-tab-comments");
    expect(screen.getByTestId("panel-tab-comments").title).toBe("");
    expect(screen.getByTestId("panel-tab-site").title).toBe("Site");
    cleanup();
    wide.mockReturnValue(270);
    await onThePage(hostWith({ assistant: true }), { assistant: assistantConfig });
    expect(screen.getByTestId("panel-tab-today").title).toBe("");
  });

  it("opens a comment on another entry with its thread, which has no page to stand on", async () => {
    const { router, page } = await onThePage();
    await press("comments-button");
    await act(async () => void fireEvent.click(within(rows()[4]!).getByRole("button")));
    await waitFor(() => expect(router.state.location.pathname).toBe(`/entries/${ids.ingrid}`));
    await waitFor(() => expect(thread()).toBe(GUIDES));
    expect(screen.getByTestId("comment-popover").textContent).toContain("5 of 5 on the site");
    // The article's page says what it shows once more as it goes: none of it is on this entry.
    page.marks();
    expect(screen.getByTestId("comments-button").getAttribute("aria-label")).toBe("Comments, 1 open on this page");
  });

  it("gives the focus back to the row it was opened from", async () => {
    await onThePage();
    await press("comments-button");
    const row = within(rows()[1]!).getByRole("button");
    row.focus();
    await act(async () => void fireEvent.click(row));
    await waitFor(() => expect(thread()).toBe(SHIPS));
    await press("comment-close");
    await waitFor(() => expect(document.activeElement).toBe(row));
  });

  it("reads the site's a page at a time, and all of the open entry's", async () => {
    const article = { id: ids.article, type: "article", site: "journal", title: "A weekend in Bergen", address: null, changeset: null };
    const other = { ...article, id: ids.ingrid, title: "Ingrid Berg" };
    const nora = { kind: "user", id: "nora@example.com", client: null, name: "Nora Berg" } as const;
    const many = Array.from({ length: 250 }, (_, i) => commentOf(0x2000 + i, i < 130 ? article : other, `Number ${i + 1}`, nora, new Date().toISOString()));
    const comments = commentsHost(many, { me: nora });
    await open(hostWith({ answer: comments.handler }));
    await waitFor(() => expect(screen.getByTestId("comments-button").getAttribute("aria-label")).toBe("Comments, 130 open on this page"));
    await press("comments-button");
    expect(rows()).toHaveLength(100);
    expect(screen.getByTestId("panel-tab-comments").textContent).toContain("99+");
    await act(async () => void fireEvent.click(screen.getByRole("button", { name: "Show more comments" })));
    await waitFor(() => expect(rows()).toHaveLength(200));
  });

  it("says that a comment is fixed in a request the person can't open", async () => {
    const entry = { id: ids.article, type: "article", site: "journal", title: "A weekend in Bergen", address: null, changeset: null };
    const nora = { kind: "user", id: "nora@example.com", client: null, name: "Nora Berg" } as const;
    const comments = commentsHost([commentOf(9, entry, "Shorter.", nora, new Date().toISOString(), { fixedIn: { changeset: null, title: null, state: null, owner: null, by: nora, agent: false, at: new Date().toISOString() } })], { me: nora });
    const { page } = await open(hostWith({ answer: comments.handler })).then(async () => ({ page: await Page.open() }));
    await waitFor(() => expect(page.told()?.marks).toHaveLength(1));
    page.presses(idOf(9));
    const fixed = await screen.findByTestId("comment-fixed");
    expect(fixed.textContent).toContain("Fixed in a request you can't see");
    expect(within(fixed).queryByRole("link")).toBeNull();
  });

  it("says so when the host refuses the list, and reads it again", async () => {
    let down = true;
    await open(hostWith({ answer: (call) => (down && listing(call) ? problem(503, "unavailable", "busy", "The host is busy.", "Try again.") : undefined) }));
    await press("comments-button");
    expect(await screen.findByText(/The host is busy/)).toBeTruthy();
    down = false;
    await act(async () => void fireEvent.click(within(screen.getByTestId("comments-tab")).getByRole("button", { name: "Try again" })));
    await waitFor(() => expect(rows()).toHaveLength(5));
  });
});

describe("without all of it", () => {
  it("lets a person who can't write read, and no more", async () => {
    const { page } = await onThePage(hostWith({ readOnly: true }));
    expect(page.told()).toMatchObject({ select: false });
    await press("comments-button");
    const tab = screen.getByTestId("comments-tab");
    expect(within(tab).queryByTestId("comments-on-page")).toBeNull();
    expect(within(tab).queryByTestId("comments-copy")).toBeNull();
    expect(within(rows()[0]!).queryByRole("checkbox")).toBeNull();
    page.presses(CAFE);
    await waitFor(() => expect(thread()).toBe(CAFE));
    for (const id of ["comment-reply", "comment-resolve", "comment-copy"]) expect(screen.queryByTestId(id)).toBeNull();
    page.selects();
    expect(screen.queryByTestId("comment-here")).toBeNull();
  });

  it("opens the thread over a page whose overlay is older, and sends it no marks", async () => {
    await open();
    const page = await Page.open(["compare", "browse"]);
    await press("comments-button");
    await act(async () => void fireEvent.click(within(rows()[1]!).getByRole("button")));
    await waitFor(() => expect(thread()).toBe(SHIPS));
    // The page marks nothing, so the thread says the words.
    expect(screen.getByTestId("comment-thread").textContent).toContain("before the cruise ships");
    expect(page.told()).toBeUndefined();
  });

  it("comments on an entry without a page", async () => {
    const host = hostWith();
    await open(host, AUTHOR);
    await press("comments-button");
    await press("comments-on-page");
    expect(screen.getByTestId("comment-composer").textContent).toContain("The whole entry");
    type("comment-new", "Add a portrait.");
    await press("comment-send");
    await waitFor(() => expect(sent(host, "POST", /\/comments$/)[0]?.body).toEqual({ entry: ids.ingrid, body: "Add a portrait.", changeset: ids.springIssue }));
  });

  it("shows nothing of it to a person who may not read comments", async () => {
    const demo = demoHost().handler;
    const host = fakeHost(async (call) => {
      const given = await demo(call);
      if (!call.path.endsWith("/v1/access") || !given || !("body" in given)) return given;
      const access = given.body as { operations: string[] };
      return { ...given, body: { ...access, operations: access.operations.filter((o) => !o.startsWith("comments.")) } as unknown as Json };
    });
    await open(host);
    expect(screen.queryByTestId("comments-button")).toBeNull();
    expect(screen.queryByTestId("panel-tab-comments")).toBeNull();
    expect(sent(host, "GET", /\/comments$/)).toHaveLength(0);
  });
});
