// @vitest-environment happy-dom
// Two admin tabs preview different layers of one site: one cookie jar, two frames (M14-A2,
// docs/spec/07-frontend.md#the-admin-preview-pane). Every request a frame makes names its slot, so however the frames'
// refreshes, claims and loads interleave, each reads its own layer; nothing depends on who wrote the selector last.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { Window } from "happy-dom";
import {
  PREVIEW_SLOT_COOKIE,
  PREVIEW_SLOT_WINDOW_NAME,
  readSlotState,
  installSlotTransport,
  PREVIEW_COOKIE,
  holdRefreshes,
  previewSessionOf,
  previewSessionOfRequest,
  previewTokenOfRequest,
  requestedPreviewSlot,
  reloadPreview,
  slotCookieName,
  startPreviewBridge,
  withoutSlotParam,
} from "../src/index.js";

const ORIGIN = "https://www.example.com";
const tokens: Record<string, string> = { arp_layerA_token_1234: "changeset-a", arp_layerB_token_5678: "changeset-b" };

/** The CMS: a preview token's stack. */
const cms: typeof fetch = async (input, init) => {
  const request = new Request(input, init);
  const changeset = tokens[(request.headers.get("authorization") ?? "").replace("Bearer ", "")];
  return changeset
    ? Response.json({ kind: "preview", site: "main", changesets: [changeset], shared: false, expiresAt: null, adminOrigin: null })
    : Response.json({ code: "unauthenticated", reason: "tokenExpired", title: "No", status: 401 }, { status: 401 });
};

/** The browser's one jar for the site: both slots' tokens, and the selector whichever frame claimed last. */
const jar = { selector: "SlotA1234" };
const cookieHeader = () =>
  `${slotCookieName("SlotA1234")}=arp_layerA_token_1234; ${slotCookieName("SlotB5678")}=arp_layerB_token_5678; ${PREVIEW_SLOT_COOKIE}=${jar.selector}`;

/** The site's server: what layer a request reads (as `previewSessionOfRequest` does, with the jar's cookies). */
async function server(request: Request): Promise<string> {
  const slot = requestedPreviewSlot(request);
  const session = await previewSessionOf(cookieHeader(), { baseUrl: "https://cms.example.com", fetch: cms, slot });
  return session?.session.changesets[0] ?? "published";
}

/** A frame in an admin tab: its own window, the slot its bootstrap left, and a network that goes to the server. */
function frame(slot: string, win: Window | typeof window) {
  const w = win as unknown as typeof window;
  w.sessionStorage.setItem("aronia:preview", JSON.stringify({ slot, secure: false }));
  w.fetch = (async (input: RequestInfo | URL, init?: RequestInit) => {
    const request = new Request(new URL(input instanceof Request ? input.url : String(input), w.location.href), init);
    return new Response(await server(request));
  }) as typeof fetch;
  const listeners = new Map<string, () => void>();
  class FakeSource {
    addEventListener(name: string, listener: () => void) {
      listeners.set(name, listener);
    }
    close() {}
  }
  const seen: string[] = [];
  let resolveRefresh: () => void = () => {};
  // A client-side router's refresh: its loaders call a server function (a fetch).
  const refresh = async () => {
    seen.push(await (await w.fetch("/_serverFn/loadPage")).text());
    resolveRefresh();
  };
  const stop = startPreviewBridge({ refresh, debounceMs: 0, document: w.document, EventSource: FakeSource as unknown as typeof EventSource });
  const change = () =>
    new Promise<void>((resolve) => {
      resolveRefresh = resolve;
      listeners.get("change")!();
    });
  return { seen, stop, change, window: w };
}

afterEach(() => {
  sessionStorage.clear();
  history.replaceState(null, "", "/");
});

describe("a slot per request", () => {
  it("each frame's refresh reads its own layer, in any interleaving of the two tabs", async () => {
    history.replaceState(null, "", "/en");
    const other = new Window({ url: `${ORIGIN}/en` });
    // The main window stands at the same origin.
    expect(location.origin).toBe(new URL(location.href).origin);
    const a = frame("SlotA1234", window);
    const b = frame("SlotB5678", other);
    // Every order of two refreshes and the other tab claiming the selector between them.
    for (const order of [["a", "b"], ["b", "a"], ["a", "a", "b"], ["b", "b", "a", "a"]]) {
      for (const step of order) {
        jar.selector = step === "a" ? "SlotB5678" : "SlotA1234"; // the other frame claimed last
        await (step === "a" ? a : b).change();
      }
    }
    // Both at once: the selector flips while both requests are in flight.
    jar.selector = "SlotB5678";
    const both = Promise.all([a.change(), b.change()]);
    jar.selector = "SlotA1234";
    await both;
    expect(new Set(a.seen)).toEqual(new Set(["changeset-a"]));
    expect(new Set(b.seen)).toEqual(new Set(["changeset-b"]));
    a.stop();
    b.stop();
    // Stopped, the frame's fetch is its own again (no header): a request reads the selector, as any unnamed one does.
    jar.selector = "SlotB5678";
    expect(await (await window.fetch("/_serverFn/loadPage")).text()).toBe("changeset-b");
    await other.happyDOM.close();
  });

  it("a full-page navigation the page didn't handle names the slot; a router's, another site's and a jump within the page don't", () => {
    sessionStorage.setItem("aronia:preview", JSON.stringify({ slot: "SlotA1234", secure: false }));
    const assigned: string[] = [];
    const assign = vi.spyOn(window.location, "assign").mockImplementation((url: string | URL) => void assigned.push(String(url)));
    const origin = location.origin;
    const uninstall = installSlotTransport(document);
    // After ours: the test's window never really navigates.
    const stay = (e: Event) => e.preventDefault();
    window.addEventListener("click", stay);
    document.body.innerHTML = `
      <a id="plain" href="/en/about?x=1">About</a>
      <a id="routed" href="/en/news">News</a>
      <a id="away" href="https://elsewhere.example.org/">Away</a>
      <a id="jump" href="#top">Top</a>
      <a id="tab" href="/en/x" target="_blank">New tab</a>`;
    document.getElementById("routed")!.addEventListener("click", (e) => e.preventDefault());
    const click = (id: string) => document.getElementById(id)!.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true, button: 0 }));
    for (const id of ["plain", "routed", "away", "jump", "tab"]) click(id);
    expect(assigned).toEqual([`${origin}/en/about?x=1&aronia_slot=SlotA1234`]);
    // Installed twice (the overlay and the bridge), removed once: still on.
    const again = installSlotTransport(document);
    again();
    click("plain");
    expect(assigned).toHaveLength(2);
    uninstall();
    click("plain");
    expect(assigned).toHaveLength(2);
    window.removeEventListener("click", stay);
    assign.mockRestore();
  });

  it("with a locale (a site with a host per locale), fetches and full-page navigations name it beside the slot", async () => {
    sessionStorage.setItem("aronia:preview", JSON.stringify({ slot: "SlotA1234", secure: false, locale: "nb" }));
    const original = window.fetch;
    const seen: Headers[] = [];
    window.fetch = (async (_input: RequestInfo | URL, init?: RequestInit) => {
      seen.push(new Headers(init?.headers));
      return new Response("ok");
    }) as typeof fetch;
    const assigned: string[] = [];
    const assign = vi.spyOn(window.location, "assign").mockImplementation((url: string | URL) => void assigned.push(String(url)));
    const uninstall = installSlotTransport(document);
    await window.fetch("/_serverFn/loadPage");
    expect(seen[0]!.get("aronia-preview-slot")).toBe("SlotA1234");
    expect(seen[0]!.get("aronia-preview-locale")).toBe("nb");
    const stay = (e: Event) => e.preventDefault();
    window.addEventListener("click", stay);
    document.body.innerHTML = `<a id="plain" href="/veiledning">Guide</a>`;
    document.getElementById("plain")!.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true, button: 0 }));
    expect(assigned).toEqual([`${location.origin}/veiledning?aronia_slot=SlotA1234&aronia_locale=nb`]);
    uninstall();
    window.removeEventListener("click", stay);
    assign.mockRestore();
    window.fetch = original;
    sessionStorage.removeItem("aronia:preview");
  });

  it("forms carry the slot, a reload names it, and the admin never sees it", () => {
    sessionStorage.setItem("aronia:preview", JSON.stringify({ slot: "SlotA1234", secure: false }));
    const uninstall = installSlotTransport(document);
    document.body.innerHTML = `<form id="get" action="/search"><input name="q" value="x"></form><form id="post" method="post" action="/subscribe?list=1"></form>`;
    const submit = (id: string) => {
      const form = document.getElementById(id) as HTMLFormElement;
      form.addEventListener("submit", (e) => e.preventDefault(), { once: true }); // after ours: nothing navigates in the test
      window.dispatchEvent(new Event("submit")); // not a form: ignored
      form.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
      return form;
    };
    // The page's own handler ran first and prevented it: left alone.
    expect(submit("get").querySelector('input[name="aronia_slot"]')).toBeNull();
    uninstall();
    const reinstalled = installSlotTransport(document);
    const get = document.getElementById("get") as HTMLFormElement;
    get.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
    expect(get.querySelector<HTMLInputElement>('input[name="aronia_slot"]')!.value).toBe("SlotA1234");
    const post = document.getElementById("post") as HTMLFormElement;
    post.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
    expect(post.getAttribute("action")).toBe(`${location.origin}/subscribe?list=1&aronia_slot=SlotA1234`);
    reinstalled();

    const replaced: string[] = [];
    const replace = vi.spyOn(window.location, "replace").mockImplementation((url: string | URL) => void replaced.push(String(url)));
    history.replaceState(null, "", "/en/news?page=2#top");
    reloadPreview(document);
    expect(replaced).toEqual([`${location.origin}/en/news?page=2&aronia_slot=SlotA1234#top`]);
    replace.mockRestore();
    expect(withoutSlotParam("/en/news?page=2&aronia_slot=SlotA1234")).toBe("/en/news?page=2");
    expect(withoutSlotParam("/en?aronia_slot=SlotA1234")).toBe("/en");
    expect(withoutSlotParam("/en?a=1")).toBe("/en?a=1");
  });
});

describe("the selector cookie is a frame's fallback only", () => {
  // The admin and the site share a site (ports and subdomains don't partition cookies), so the site opened in a tab of
  // its own sends the frames' cookies too.
  beforeEach(() => {
    jar.selector = "SlotA1234";
  });
  // A server's request (a browser's Request can't carry these headers here: they're forbidden to set).
  const serverRequest = (url: string, headers: Record<string, string>) =>
    ({ url, headers: { get: (name: string) => headers[name.toLowerCase()] ?? null } }) as unknown as Request;
  const read = async (headers: Record<string, string>, cookies = cookieHeader()) => {
    const request = serverRequest(`${ORIGIN}/blog/hello`, { cookie: cookies, ...headers });
    const session = await previewSessionOfRequest(request, { baseUrl: "https://cms.example.com", fetch: cms });
    return { layer: session?.session.changesets[0] ?? "published", token: previewTokenOfRequest(request) };
  };

  it("leaves a tab of its own on what's published, and its client-side fetches too", async () => {
    expect(await read({ "sec-fetch-dest": "document" })).toEqual({ layer: "published", token: null });
    expect(await read({ "sec-fetch-dest": "empty" })).toEqual({ layer: "published", token: null });
  });

  it("still serves a load into a frame (a redirect, a history entry), and a browser that doesn't say", async () => {
    expect((await read({ "sec-fetch-dest": "iframe" })).layer).toBe("changeset-a");
    expect((await read({})).layer).toBe("changeset-a");
  });

  it("serves a slot a tab names, and Open in a new tab's plain cookie", async () => {
    const named = serverRequest(`${ORIGIN}/blog/hello?aronia_slot=SlotB5678`, { cookie: cookieHeader(), "sec-fetch-dest": "document" });
    expect((await previewSessionOfRequest(named, { baseUrl: "https://cms.example.com", fetch: cms }))?.session.changesets).toEqual(["changeset-b"]);
    expect((await read({ "sec-fetch-dest": "document" }, `${cookieHeader()}; ${PREVIEW_COOKIE}=arp_layerB_token_5678`)).layer).toBe("changeset-b");
  });
});

describe("two frames of one site in one tab (M24)", () => {
  // The admin's compare route: two frames, one site, one tab. They share the site's sessionStorage; each has its own window.name.
  const storage = () => {
    const items = new Map<string, string>();
    return { getItem: (k: string) => items.get(k) ?? null, setItem: (k: string, v: string) => void items.set(k, v) } as unknown as Storage;
  };
  const state = (slot: string, extra: object = {}) => JSON.stringify({ slot, secure: false, locale: null, ...extra });

  it("each frame reads its own slot from its window's name, though the last bootstrap wrote the shared storage", () => {
    const shared = storage();
    shared.setItem("aronia:preview", state("SlotB5678"));
    const a = { name: `${PREVIEW_SLOT_WINDOW_NAME}${state("SlotA1234")}`, sessionStorage: shared } as unknown as typeof window;
    const b = { name: `${PREVIEW_SLOT_WINDOW_NAME}${state("SlotB5678")}`, sessionStorage: shared } as unknown as typeof window;
    expect(readSlotState(a)?.slot).toBe("SlotA1234");
    expect(readSlotState(b)?.slot).toBe("SlotB5678");
  });

  it("keeps one frame's behaviour: a name that isn't ours, or none, reads the tab's storage", () => {
    const shared = storage();
    shared.setItem("aronia:preview", state("SlotA1234", { locale: "nb" }));
    expect(readSlotState({ name: "", sessionStorage: shared } as unknown as typeof window)).toEqual({ slot: "SlotA1234", secure: false, locale: "nb" });
    expect(readSlotState({ name: "site-frame", sessionStorage: shared } as unknown as typeof window)?.slot).toBe("SlotA1234");
    // A broken name of ours falls back too.
    expect(readSlotState({ name: `${PREVIEW_SLOT_WINDOW_NAME}{oops`, sessionStorage: shared } as unknown as typeof window)?.slot).toBe("SlotA1234");
    expect(readSlotState({ name: "", sessionStorage: storage() } as unknown as typeof window)).toBeNull();
  });

  it("a static frame (a picture of the page) opens no stream, though its requests name its slot", async () => {
    sessionStorage.setItem("aronia:preview", state("SlotA1234", { static: true }));
    expect(readSlotState(window)?.static).toBe(true);
    let opened = 0;
    class Counting {
      constructor() {
        opened++;
      }
      addEventListener() {}
      close() {}
    }
    const seen: Headers[] = [];
    const original = window.fetch;
    window.fetch = (async (_input: RequestInfo | URL, init?: RequestInit) => {
      seen.push(new Headers(init?.headers));
      return new Response("");
    }) as typeof fetch;
    const stop = startPreviewBridge({ refresh: () => {}, document, EventSource: Counting as unknown as typeof EventSource });
    expect(opened).toBe(0);
    await window.fetch("/_serverFn/loadPage");
    expect(seen[0]?.get("aronia-preview-slot")).toBe("SlotA1234");
    stop();
    window.fetch = original;
    sessionStorage.setItem("aronia:preview", state("SlotA1234"));
    const live = startPreviewBridge({ refresh: () => {}, document, EventSource: Counting as unknown as typeof EventSource });
    expect(opened).toBe(1);
    live();
  });
});

describe("a preview reload under way when an edit starts", () => {
  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  const fakeSource = () => {
    const listeners = new Map<string, () => void>();
    class FakeSource {
      addEventListener(name: string, listener: () => void) {
        listeners.set(name, listener);
      }
      close() {}
    }
    return { listeners, FakeSource: FakeSource as unknown as typeof EventSource };
  };

  const reloadingFrame = () => {
    const w = new Window({ url: `${ORIGIN}/en` });
    w.sessionStorage.setItem("aronia:preview", JSON.stringify({ slot: "SlotA1234", secure: false }));
    const stops = vi.fn();
    (w as unknown as { stop: () => void }).stop = stops;
    const replaced: string[] = [];
    const replace = vi.spyOn(w.location, "replace").mockImplementation((url: string | URL) => void replaced.push(String(url)));
    return { w, doc: w.document as unknown as Document, stops, replaced, replace };
  };

  it("is stopped once by an edit, and the reload runs again after it", async () => {
    vi.useFakeTimers();
    const { w, doc, stops, replaced } = reloadingFrame();
    const { listeners, FakeSource } = fakeSource();
    let refreshes = 0;
    const stop = startPreviewBridge({
      refresh: () => {
        refreshes++;
        reloadPreview(doc);
      },
      debounceMs: 0,
      document: doc,
      EventSource: FakeSource,
    });
    // A change starts the refresh's reload before the person begins editing.
    listeners.get("change")!();
    await vi.advanceTimersByTimeAsync(0);
    expect(refreshes).toBe(1);
    expect(replaced).toHaveLength(1);
    // The edit starts while that reload is under way: it is stopped once, however many holds begin.
    const release = holdRefreshes(doc);
    expect(stops).toHaveBeenCalledTimes(1);
    const releaseAgain = holdRefreshes(doc);
    expect(stops).toHaveBeenCalledTimes(1);
    releaseAgain();
    expect(refreshes).toBe(1);
    // The reload follows the edit, once.
    release();
    await vi.advanceTimersByTimeAsync(1000);
    expect(refreshes).toBe(2);
    expect(replaced).toHaveLength(2);
    stop();
    await w.happyDOM.close();
  });

  it("keeps the reload marker when beforeunload doesn't cancel, so an edit still stops the reload", async () => {
    vi.useFakeTimers();
    const { w, doc, stops, replaced } = reloadingFrame();
    const { FakeSource } = fakeSource();
    let refreshes = 0;
    const stop = startPreviewBridge({
      refresh: () => {
        refreshes++;
        reloadPreview(doc);
      },
      debounceMs: 0,
      document: doc,
      EventSource: FakeSource,
    });
    reloadPreview(doc);
    expect(replaced).toHaveLength(1);
    // The browser fires beforeunload as the navigation starts, before the new document's response arrives: the old
    // page is still interactive and an edit starting now still has a reload to stop.
    w.dispatchEvent(new w.Event("beforeunload", { cancelable: true }));
    await Promise.resolve();
    const release = holdRefreshes(doc);
    expect(stops).toHaveBeenCalledTimes(1);
    release();
    await vi.advanceTimersByTimeAsync(1000);
    expect(refreshes).toBe(1);
    expect(replaced).toHaveLength(2);
    stop();
    await w.happyDOM.close();
  });

  it("keeps the reload marker for a plain Event whose boolean returnValue is true, as Chromium's Event is", async () => {
    vi.useFakeTimers();
    const { w, doc, stops, replaced } = reloadingFrame();
    const { FakeSource } = fakeSource();
    let refreshes = 0;
    const stop = startPreviewBridge({
      refresh: () => {
        refreshes++;
        reloadPreview(doc);
      },
      debounceMs: 0,
      document: doc,
      EventSource: FakeSource,
    });
    reloadPreview(doc);
    expect(replaced).toHaveLength(1);
    // A plain Event's returnValue is true when it wasn't cancelled; only a cancelled beforeunload means the page stays.
    const event = new w.Event("beforeunload");
    (event as { returnValue?: unknown }).returnValue = true;
    w.dispatchEvent(event);
    await Promise.resolve();
    const release = holdRefreshes(doc);
    expect(stops).toHaveBeenCalledTimes(1);
    release();
    await vi.advanceTimersByTimeAsync(1000);
    expect(refreshes).toBe(1);
    expect(replaced).toHaveLength(2);
    stop();
    await w.happyDOM.close();
  });

  it("clears a reload marker when beforeunload cancels the navigation", async () => {
    const cases: { name: string; early: boolean; cancel: (event: { readonly defaultPrevented: boolean; preventDefault(): void; returnValue?: unknown }) => void }[] = [
      { name: "preventDefault, before the bridge's listener", early: true, cancel: (event) => event.preventDefault() },
      { name: "preventDefault, after the bridge's listener", early: false, cancel: (event) => event.preventDefault() },
      { name: "returnValue", early: true, cancel: (event) => void (event.returnValue = "stay") },
    ];
    for (const { name, early, cancel } of cases) {
      vi.useFakeTimers();
      const { w, doc, stops, replaced } = reloadingFrame();
      const { FakeSource } = fakeSource();
      let refreshes = 0;
      const stop = startPreviewBridge({
        refresh: () => {
          refreshes++;
        },
        debounceMs: 0,
        document: doc,
        EventSource: FakeSource,
      });
      const listen = () => w.addEventListener("beforeunload", (event) => cancel(event));
      if (early) listen();
      reloadPreview(doc);
      expect(replaced, name).toHaveLength(1);
      if (!early) listen();
      // A handler cancelled the navigation: the page stays, so a later edit must not stop a reload that isn't there or
      // schedule a spurious refresh.
      w.dispatchEvent(new w.Event("beforeunload", { cancelable: true }));
      await Promise.resolve();
      const release = holdRefreshes(doc);
      expect(stops, name).not.toHaveBeenCalled();
      release();
      await vi.advanceTimersByTimeAsync(1000);
      expect(refreshes, name).toBe(0);
      // A reload that does start is still stopped by an edit.
      reloadPreview(doc);
      const releaseLater = holdRefreshes(doc);
      expect(stops, name).toHaveBeenCalledTimes(1);
      releaseLater();
      stop();
      await w.happyDOM.close();
      vi.useRealTimers();
    }
  });

  it("clears a reload marker when the navigation fails to start", async () => {
    vi.useFakeTimers();
    const { w, doc, stops, replace } = reloadingFrame();
    const { FakeSource } = fakeSource();
    let refreshes = 0;
    const stop = startPreviewBridge({
      refresh: () => {
        refreshes++;
      },
      debounceMs: 0,
      document: doc,
      EventSource: FakeSource,
    });
    const failure = new Error("no navigation");
    replace.mockImplementationOnce(() => {
      throw failure;
    });
    expect(() => reloadPreview(doc)).toThrow(failure);
    const release = holdRefreshes(doc);
    expect(stops).not.toHaveBeenCalled();
    release();
    await vi.advanceTimersByTimeAsync(1000);
    expect(refreshes).toBe(0);
    stop();
    await w.happyDOM.close();
  });

  it("an expired token's reload is never stopped by an edit", async () => {
    vi.useFakeTimers();
    const { w, doc, stops, replaced } = reloadingFrame();
    const { listeners, FakeSource } = fakeSource();
    let refreshes = 0;
    const stop = startPreviewBridge({
      refresh: () => {
        refreshes++;
      },
      debounceMs: 0,
      document: doc,
      EventSource: FakeSource,
    });
    listeners.get("expired")!();
    expect(replaced).toHaveLength(1);
    const release = holdRefreshes(doc);
    expect(stops).not.toHaveBeenCalled();
    release();
    await vi.advanceTimersByTimeAsync(1000);
    expect(refreshes).toBe(0);
    expect(replaced).toHaveLength(1);
    stop();
    await w.happyDOM.close();
  });
});
