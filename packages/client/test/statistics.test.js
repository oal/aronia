// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
const a = { entry: "0195f0e0-0000-7000-8000-00000000000a", locale: "en" };
const b = { entry: "0195f0e0-0000-7000-8000-00000000000b", locale: "nb" };
const none = { entrance: false, referrer: null, source: null };
let sent;
let fetched;
let navigation;
let loadedAt;
let listeners;
/** A page load: the module fresh, as the browser shows the address. */
async function load(path, options = {}) {
    leave();
    vi.resetModules();
    document.body.innerHTML = "";
    history.replaceState(null, "", path);
    navigation = options.type ?? "navigate";
    loadedAt = location.href;
    set("referrer", options.referrer ?? "");
    set("visibilityState", options.visibility ?? "visible");
    set("prerendering", options.prerendering ?? false);
    return import("../src/statistics.js");
}
/** What the page's module listens for goes with the page. */
function leave() {
    for (const [target, type, listener] of listeners.splice(0))
        target.removeEventListener(type, listener);
}
const set = (name, value) => Object.defineProperty(document, name, { value, configurable: true });
const fire = (target, type, props = {}) => target.dispatchEvent(Object.assign(new Event(type), props));
beforeEach(() => {
    sent = [];
    listeners = [];
    fetched = vi.fn(async (_url, init) => {
        sent.push(JSON.parse(init.body));
        return new Response(null, { status: 204 });
    });
    vi.stubGlobal("fetch", fetched);
    vi.spyOn(performance, "getEntriesByType").mockImplementation(() => [{ type: navigation, name: loadedAt }]);
    for (const target of [window, document]) {
        const add = target.addEventListener.bind(target);
        vi.spyOn(target, "addEventListener").mockImplementation(((type, listener, options) => {
            listeners.push([target, type, listener]);
            add(type, listener, options);
        }));
    }
    window.happyDOM.setURL("https://www.example.com/");
});
afterEach(() => {
    leave();
    vi.useRealTimers();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
});
describe("countView", () => {
    it("does nothing when imported", async () => {
        await load("/");
        expect(listeners).toEqual([]);
        expect(sent).toEqual([]);
    });
    it("posts an entrance with the referrer's host and utm_source, and views after it", async () => {
        const { countView } = await load("/a?utm_source=chatgpt.com", { referrer: "https://WWW.Google.com/search?q=private" });
        countView(a);
        history.pushState(null, "", "/b");
        countView(b);
        expect(sent).toEqual([
            { type: "view", ...a, entrance: true, referrer: "www.google.com", source: "chatgpt.com" },
            { type: "view", ...b, ...none },
        ]);
        expect(fetched.mock.calls[0]).toEqual(["/__aronia/collect", expect.objectContaining({ method: "POST", keepalive: true, credentials: "same-origin", headers: { "Content-Type": "application/json" } })]);
    });
    it("is an entrance without a referrer, and not from the site itself, after a reload or the back button", async () => {
        for (const [options, expected] of [
            [{}, { entrance: true, referrer: null, source: null }],
            [{ referrer: "https://www.example.com/before" }, none],
            [{ referrer: "https://docs.example.com/" }, { entrance: true, referrer: "docs.example.com", source: null }],
            [{ type: "reload", referrer: "https://www.google.com/" }, none],
            [{ type: "back_forward", referrer: "https://www.google.com/" }, none],
        ]) {
            sent = [];
            (await load("/a", options)).countView(a);
            expect(sent).toEqual([{ type: "view", ...a, ...expected }]);
        }
    });
    it("waits through prerendering and a hidden tab, and never counts a page nobody saw", async () => {
        const { countView } = await load("/a", { prerendering: true, visibility: "hidden", referrer: "https://news.example.org/" });
        countView(a);
        fire(document, "visibilitychange");
        expect(sent).toEqual([]);
        set("prerendering", false);
        fire(document, "prerenderingchange");
        expect(sent).toEqual([]);
        // Another page before the tab is looked at: the first was never seen, and the second is the entrance.
        countView(b);
        expect(sent).toEqual([]);
        set("visibilityState", "visible");
        fire(document, "visibilitychange");
        fire(document, "visibilitychange");
        expect(sent).toEqual([{ type: "view", ...b, entrance: true, referrer: "news.example.org", source: null }]);
    });
    it("counts a page the back button restores whole, on its own address only", async () => {
        const { countView } = await load("/a");
        countView(a);
        fire(window, "pageshow", { persisted: false });
        expect(sent).toHaveLength(1);
        fire(window, "pageshow", { persisted: true });
        expect(sent.slice(1)).toEqual([{ type: "view", ...a, ...none }]);
        history.pushState(null, "", "/a-page-of-the-app");
        fire(window, "pageshow", { persisted: true });
        expect(sent).toHaveLength(2);
    });
    it("never throws, whatever fails", async () => {
        const { countView, countMissing, countSearches } = await load("/a");
        vi.stubGlobal("fetch", () => { throw new Error("blocked"); });
        countView(a);
        vi.stubGlobal("fetch", () => Promise.reject(new Error("offline")));
        countMissing();
        const searches = countSearches();
        searches.results({ term: null, locale: "en", results: 1 });
        searches.results({ term: "x", locale: "en", results: 1, settled: true });
        vi.mocked(performance.getEntriesByType).mockImplementation(() => { throw new Error("no"); });
        (await load("/a")).countView(a);
        await new Promise((resolve) => setTimeout(resolve));
    });
});
describe("countMissing", () => {
    it("posts the path alone", async () => {
        (await load("/old/address?token=secret#part")).countMissing();
        expect(sent).toEqual([{ type: "missing", path: "/old/address" }]);
    });
});
describe("countSearches", () => {
    const search = (term, results = 3) => ({ term, locale: "en", results });
    it("sends what somebody settled on, not what they typed on the way", async () => {
        const { countSearches } = await load("/");
        vi.useFakeTimers();
        const searches = countSearches();
        for (const term of ["a", "ar", "aron", "aronia"]) {
            searches.results(search(term));
            vi.advanceTimersByTime(1500);
        }
        // The same term again, with its results: the wait goes on.
        searches.results(search(" Aronia ", 7));
        vi.advanceTimersByTime(499);
        expect(sent).toEqual([]);
        vi.advanceTimersByTime(1);
        expect(sent).toEqual([{ type: "search", term: "aronia", locale: "en", results: 7, click: null }]);
        searches.results(search("aronia"));
        vi.advanceTimersByTime(5000);
        fire(window, "pagehide");
        expect(sent).toHaveLength(1);
        searches.results(search(""));
        searches.results(search("aronia"));
        vi.advanceTimersByTime(2000);
        expect(sent).toHaveLength(2);
    });
    it("sends a submitted search at once, with one click after it", async () => {
        const { countSearches } = await load("/");
        const searches = countSearches();
        searches.results({ ...search("leave", 0), settled: true });
        searches.clicked(a.entry);
        searches.clicked(b.entry);
        expect(sent).toEqual([
            { type: "search", term: "leave", locale: "en", results: 0, click: null },
            { type: "searchClick", term: "leave", locale: "en", entry: a.entry },
        ]);
    });
    it("counts a page of results when it was navigated to, not when it is reloaded or gone back to", async () => {
        const leave = { ...search("leave"), settled: true };
        const counted = { type: "search", term: "leave", locale: "en", results: 3, click: null };
        let searches = (await load("/search?q=leave", { type: "reload" })).countSearches();
        searches.results(leave);
        expect(sent).toEqual([]);
        searches.clicked(a.entry);
        expect(sent.splice(0)).toEqual([{ type: "searchClick", term: "leave", locale: "en", entry: a.entry }]);
        // Gone back to from the result that was opened: another one opened isn't a click of its own.
        searches = (await load("/search?q=leave", { type: "back_forward" })).countSearches();
        searches.results(leave);
        searches.clicked(b.entry);
        expect(sent).toEqual([]);
        // What is searched for from there is a search.
        history.pushState(null, "", "/search?q=pay");
        searches.results({ ...search("pay"), settled: true });
        history.pushState(null, "", "/search?q=leave");
        searches.results(leave);
        expect(sent.splice(0)).toEqual([{ ...counted, term: "pay" }, counted]);
        // The page that was loaded wasn't the results.
        searches = (await load("/", { type: "reload" })).countSearches();
        history.pushState(null, "", "/search?q=leave");
        searches.results(leave);
        expect(sent).toEqual([counted]);
    });
    it("counts results a client-side router goes back to once", async () => {
        const { countSearches } = await load("/search?q=leave");
        const entry = { key: "1" };
        window.navigation = { currentEntry: entry };
        try {
            countSearches().results({ ...search("leave"), settled: true });
            entry.key = "2";
            history.pushState(null, "", "/a");
            entry.key = "1";
            const back = countSearches();
            back.results({ ...search("leave"), settled: true });
            expect(sent).toHaveLength(1);
            back.clicked(a.entry);
            expect(sent.slice(1)).toEqual([{ type: "searchClick", term: "leave", locale: "en", entry: a.entry }]);
            back.results({ ...search("pay"), settled: true });
            expect(sent).toHaveLength(3);
        }
        finally {
            delete window.navigation;
        }
    });
    it("puts a click before it settled in the same event", async () => {
        const { countSearches } = await load("/");
        vi.useFakeTimers();
        const searches = countSearches({ settleMs: 100 });
        searches.results(search("leave"));
        searches.clicked(a.entry);
        searches.clicked(b.entry);
        vi.advanceTimersByTime(1000);
        expect(sent).toEqual([{ type: "search", term: "leave", locale: "en", results: 3, click: a.entry }]);
    });
    it("sends when the page is left, and nothing without a term", async () => {
        const { countSearches } = await load("/");
        const searches = countSearches();
        searches.clicked(a.entry);
        searches.results({ ...search("  "), settled: true });
        searches.results({ ...search("x".repeat(201)), settled: true });
        fire(window, "pagehide");
        expect(sent).toEqual([]);
        searches.results(search("half", Number.NaN));
        fire(window, "pagehide");
        fire(window, "pagehide");
        expect(sent).toEqual([{ type: "search", term: "half", locale: "en", results: 0, click: null }]);
    });
});
// One module for all of them: an element can only be defined once in a window.
describe("the elements", () => {
    /** Elements count once the address has moved: a task after they are connected. */
    const task = () => new Promise((resolve) => setTimeout(resolve));
    const html = async (markup) => {
        document.body.innerHTML = markup;
        await task();
    };
    const view = `<aronia-statistics entry="${a.entry}" locale="en"></aronia-statistics>`;
    const missing = "<aronia-statistics missing></aronia-statistics>";
    const results = (term) => `<aronia-search term="${term}" locale="en" results="2"><ul><li data-aronia-entry="${a.entry}"><a id="first" href="#a"><b>A</b></a> <i>text</i></li><li><a id="second" data-aronia-entry="${b.entry}" href="#b">B</a></li></ul><a id="other" href="#c">C</a></aronia-search>`;
    const click = (selector, type = "click", button = 0) => document.querySelector(selector).dispatchEvent(new MouseEvent(type, { bubbles: true, button }));
    it("count a view, a missing address, and a search with its click", async () => {
        await load("/a", { referrer: "https://www.google.com/" });
        document.body.innerHTML = view;
        await import("../src/statistics-element.js");
        vi.resetModules();
        await import("../src/statistics-element.js");
        await task();
        expect(sent).toEqual([{ type: "view", ...a, entrance: true, referrer: "www.google.com", source: null }]);
        // The same page connected again, with another query too, isn't another view.
        await html(view);
        history.pushState(null, "", "/a?page=2");
        await html(view);
        await html(view);
        expect(sent).toHaveLength(1);
        await html("<aronia-statistics></aronia-statistics>");
        expect(sent).toHaveLength(1);
        history.pushState(null, "", "/gone");
        await html(missing);
        expect(sent.slice(1)).toEqual([{ type: "missing", path: "/gone" }]);
        // By way of a page that counts nothing: coming back is a view.
        history.pushState(null, "", "/a");
        await html(view);
        await html("");
        await html(view);
        expect(sent.slice(2)).toEqual([{ type: "view", ...a, ...none }, { type: "view", ...a, ...none }]);
        sent = [];
        await html(results("Leave"));
        await html(results("Leave"));
        expect(sent).toEqual([{ type: "search", term: "Leave", locale: "en", results: 2, click: null }]);
        click("#other");
        click("i");
        click("#first b", "auxclick", 2);
        expect(sent).toHaveLength(1);
        click("#first b", "auxclick", 1);
        click("#second");
        expect(sent.slice(1)).toEqual([{ type: "searchClick", term: "Leave", locale: "en", entry: a.entry }]);
    });
    /** A client-side router that puts the new page in before it moves the address, as Astro's does: some microtasks later. */
    async function arrive(markup, path) {
        document.body.innerHTML = markup;
        await Promise.resolve();
        await Promise.resolve();
        history.pushState(null, "", path);
        await task();
    }
    it("count at the address a router moves to after it put the page in", async () => {
        // The elements are defined once for the document: by the first test's module.
        await load("/before");
        await import("../src/statistics-element.js");
        await html("");
        sent = [];
        await arrive(missing, "/gone/one");
        await arrive(missing, "/gone/two");
        expect(sent).toEqual([
            { type: "missing", path: "/gone/one" },
            { type: "missing", path: "/gone/two" },
        ]);
        sent = [];
        await arrive(view, "/a");
        await arrive(view, "/a/copy");
        expect(sent.map((event) => event.type)).toEqual(["view", "view"]);
    });
    it("count nothing for a page that was taken out again at once", async () => {
        await load("/before");
        await import("../src/statistics-element.js");
        await html("");
        sent = [];
        document.body.innerHTML = missing;
        document.body.innerHTML = "";
        await task();
        document.body.innerHTML = results("gone at once");
        document.body.innerHTML = "";
        await task();
        expect(sent).toEqual([]);
    });
    it("count a search a router goes to after a reload, and a click that comes at once", async () => {
        // Defined afresh: whether a load was a reload is read once.
        const registry = customElements;
        const fresh = new Map();
        vi.stubGlobal("customElements", { get: (name) => fresh.get(name), define: (name, element) => fresh.set(name, element) });
        await load("/before", { type: "reload" });
        await import("../src/statistics-element.js");
        registry.define("aronia-search-fresh", fresh.get("aronia-search"));
        const markup = results("after a reload").replaceAll("aronia-search ", "aronia-search-fresh ").replaceAll("/aronia-search>", "/aronia-search-fresh>");
        await arrive(markup, "/search?q=after+a+reload");
        expect(sent).toEqual([{ type: "search", term: "after a reload", locale: "en", results: 2, click: null }]);
        history.pushState(null, "", "/search?q=quick");
        document.body.innerHTML = markup.replaceAll("after a reload", "quick");
        click("#first b");
        await task();
        expect(sent.slice(1)).toEqual([{ type: "search", term: "quick", locale: "en", results: 2, click: null }, { type: "searchClick", term: "quick", locale: "en", entry: a.entry }]);
    });
});
//# sourceMappingURL=statistics.test.js.map