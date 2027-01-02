// Comments in the admin (docs/spec/15-comments.md#in-the-admin) against the demonstration's host: the marks the page is told of, a thread from
// its marker, a comment on selected words, the walk from one to the next, and the panel's tab with what goes to an agent. The overlay's
// own side is tested in packages/preview; here its messages are played.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ids } from "../demo/content.js";
import { demoHost } from "../demo/host.js";
import { assistantConfig } from "../testing/assistantFixtures.js";
import { commentOf, commentsHost, readComments } from "../testing/commentsHost.js";
import { problem, type Handler, type RenderOptions } from "../testing/fakeHost.js";
import { axeViolations, fakeHost, renderAt, sizeWindow, type FakeHost, type Json } from "./harness.js";

const PAGE = `/admin/entries/${ids.article}?locale=en&changeset=${ids.springIssue}&mode=browse`;
const AUTHOR = `/admin/entries/${ids.ingrid}?changeset=${ids.springIssue}`;
const SITE = "https://www.example.com";
const PREVIEW = `${SITE}/__aronia/preview?path=/#token={token}`;
const idOf = (n: number) => `0195f3c0-0000-7000-8000-${n.toString(16).padStart(12, "0")}`;
const [SUMMARY, SHIPS, CAFE, PACK, GUIDES] = [1, 2, 3, 4, 5].map(idOf) as [string, string, string, string, string];

/** The demonstration's host as a person who may read comments and not write, or with the assistant. */
function hostWith({ readOnly = false, assistant = false, answer }: { readOnly?: boolean; assistant?: boolean; answer?: Handler } = {}) {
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
    return { ...given, body: { ...access, operations, permissions: [...access.permissions, ...(assistant ? ["assistant.use"] : [])] } as unknown as Json };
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
    const sets = this.site.postMessage.mock.calls.map(([m]) => m as { type: string; marks: { id: string; tone: string; label?: string; name?: string; quote?: string }[]; chosen: string | null; select: boolean }).filter((m) => m.type === "aronia:comments");
    return sets.at(-1);
  }

  marks(chosen: string | null = null) {
    this.says({ type: "aronia:marks", found: [SUMMARY, SHIPS, CAFE, PACK], chosen: chosen === null ? null : { id: chosen, rect: { x: 100, y: 100, width: 200, height: 20 } } }, false);
  }

  selects(quote: string | null = "the whole harbor", write = false) {
    this.says({ type: "aronia:selection", selection: quote === null ? null : { entry: ids.article, locale: "en", path: "body", quote, before: "day you see ", after: "; on a wet", rect: { x: 100, y: 300, width: 120, height: 20 } }, ...(write ? { write: true } : {}) });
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

const sent = (host: FakeHost, method: string, path: RegExp) => host.calls.filter((c) => c.method === method && path.test(new URL(c.path, "https://cms.example.com").pathname));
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
    expect(told.marks.find((m) => m.id === CAFE)).toMatchObject({ tone: "open", label: "NB · 2", name: "Comment from Nora Berg: The café is closed until June. Can we suggest the restaurant instead?" });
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

  it("starts with the keys from the admin and from the page, on the page where nothing is selected", async () => {
    const { page, host } = await onThePage();
    page.selects(null, true);
    expect(await screen.findByText("The whole page")).toBeTruthy();
    await press("comment-cancel");
    fireEvent.keyDown(document.body, { code: "KeyM", key: "µ", ctrlKey: true, altKey: true });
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
    await press("comments-copy");
    const text = writeText.mock.calls[0]![0];
    expect(text).toContain("journal");
    expect(text).toContain(`${SHIPS}, ${CAFE}`);
    for (const tool of ["list_comments", "mark_comment_fixed", "reply_to_comment"]) expect(text).toContain(tool);
    expect(text).not.toContain(SUMMARY);
    expect(text).not.toContain("summer schedule");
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
    await onThePage(hostWith({ assistant: true }), { assistant: assistantConfig });
    const today = screen.getByTestId("panel-tab-today");
    expect(today.title).toBe("Today");
    expect(screen.getByRole("tab", { name: /^Comments/ })).toBe(screen.getByTestId("panel-tab-comments"));
    await press("panel-tab-comments");
    expect(screen.getByTestId("panel-tab-comments").title).toBe("");
    expect(screen.getByTestId("panel-tab-site").title).toBe("Site");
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
    await open(hostWith({ answer: (call) => (down && /\/comments\?/.test(call.path) ? problem(503, "unavailable", "busy", "The host is busy.", "Try again.") : undefined) }));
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
