// What a page tells the optional statistics module (docs/spec/07-frontend.md#statistics): a view of an entry, an address
// that is missing, a search somebody settled on. Browser code. Everything is posted to the site's own server
// (/__aronia/collect), never awaited and always silent: statistics never break or slow a page. No cookie, no storage, and
// nothing happens when the module is imported.

const COLLECT_PATH = "/__aronia/collect";

/** The longest strings the server takes (docs/spec/07-frontend.md#statistics). */
const MAX_PATH = 1024;
const MAX_TERM = 200;
const MAX_REFERRER = 253;
const MAX_SOURCE = 100;
const MAX_RESULTS = 1_000_000;

function post(event: Record<string, unknown>): void {
  try {
    fetch(COLLECT_PATH, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(event),
      keepalive: true,
      credentials: "same-origin",
    }).catch(() => {});
  } catch {
    // No fetch, or one that refuses: not counted.
  }
}

/** Runs something that must never throw into the page. */
function quietly(run: () => void): void {
  try {
    run();
  } catch {
    // Not counted.
  }
}

/** What the page showing now counts: again when the back button restores it whole (nothing else in it runs then). */
let shown: { count: () => void; path: string } | undefined;
/** What waits for the page to be seen. A later one takes its place: the first was never seen. */
let waiting: (() => void) | undefined;
let listening = false;

function whenSeen(): void {
  if (waiting === undefined) return;
  if ((document as { prerendering?: boolean }).prerendering === true) {
    document.addEventListener("prerenderingchange", whenSeen, { once: true });
  } else if (document.visibilityState === "hidden") {
    document.addEventListener("visibilitychange", whenSeen, { once: true });
  } else {
    const count = waiting;
    waiting = undefined;
    quietly(count);
  }
}

function show(count: () => void): void {
  shown = { count, path: location.pathname };
  if (!listening) {
    listening = true;
    window.addEventListener("pageshow", (event) => {
      if (event.persisted && shown?.path === location.pathname) wait(shown.count);
    });
  }
  wait(count);
}

function wait(count: () => void): void {
  waiting = count;
  whenSeen();
}

/** How the page load began, read by the first `countView`, used up by the first view sent. */
let landing: { entrance: boolean; referrer: string | null; source: string | null } | undefined;

const within = (value: string | null, max: number): string | null => (value !== null && value !== "" && value.length <= max ? value : null);

/** The page load: its address, and whether it was navigated to, reloaded or gone back to. */
const pageLoad = () => performance.getEntriesByType("navigation")[0] as { type?: string; name?: string } | undefined;

function readLanding(): { entrance: boolean; referrer: string | null; source: string | null } {
  let referrer: URL | null = null;
  try {
    referrer = new URL(document.referrer);
  } catch {
    // No referrer.
  }
  if (pageLoad()?.type !== "navigate" || referrer?.host === location.host) return { entrance: false, referrer: null, source: null };
  return {
    entrance: true,
    referrer: within(referrer?.hostname.toLowerCase() ?? null, MAX_REFERRER),
    source: within(new URLSearchParams(location.search).get("utm_source"), MAX_SOURCE),
  };
}

/** Counts a view of an entry. Waits until the page is visible and no longer prerendering. */
export function countView(page: { entry: string; locale: string }): void {
  quietly(() => {
    landing ??= readLanding();
    const { entry, locale } = page;
    show(() => {
      const from = landing ?? { entrance: false, referrer: null, source: null };
      landing = { entrance: false, referrer: null, source: null };
      post({ type: "view", entry, locale, ...from });
    });
  });
}

/** Counts the address the browser shows as missing. */
export function countMissing(): void {
  quietly(() => {
    const path = location.pathname;
    if (path.length > MAX_PATH) return;
    show(() => post({ type: "missing", path }));
  });
}

interface Search {
  key: string;
  term: string;
  locale: string;
  results: number;
  sent: boolean;
  clicked: boolean;
}

/**
 * The settled searches counted since the page load, by the history entry their results are at: going back to one within a
 * client-side router is the same search. A browser without the Navigation API has no such name for the entry, and counts it again.
 */
const settledAt = new Map<string, Search>();

const historyEntry = (): string | undefined => (window as { navigation?: { currentEntry?: { key?: string } | null } }).navigation?.currentEntry?.key;

let loaded = false;

/** How the page load brought back the first results shown at its address, if they were here before. */
function broughtBack(): "reload" | "back_forward" | undefined {
  if (loaded) return undefined;
  loaded = true;
  const load = pageLoad();
  const address = (url: string) => url.split("#")[0];
  if (address(load?.name ?? "") !== address(location.href)) return undefined;
  return load?.type === "reload" || load?.type === "back_forward" ? load.type : undefined;
}

/** Counts one search box's searches. */
export interface SearchCounter {
  /** Each time results are shown. `settled` for a search that was submitted (a page of results), rather than typed. */
  results(search: { term: string; locale: string; results: number; settled?: boolean }): void;
  /** When a result is opened. */
  clicked(entry: string): void;
}

/**
 * One per search box. A search counts when it settles: after `settleMs` (2 000) without another term, when it was
 * submitted, when a result is opened or when the page is left; so what somebody types on the way to a term never does.
 * It counts once until the term changes, with at most one click. A page of results (`settled`) that is reloaded or gone
 * back to was counted when it was navigated to, and isn't again.
 */
export function countSearches(options: { settleMs?: number } = {}): SearchCounter {
  const settleMs = options.settleMs ?? 2000;
  let search: Search | undefined;
  let timer: ReturnType<typeof setTimeout> | undefined;

  function rest(): void {
    clearTimeout(timer);
    window.removeEventListener("pagehide", onLeave);
  }

  function send(click: string | null): void {
    rest();
    if (search === undefined || search.sent) return;
    search.sent = true;
    search.clicked = click !== null;
    post({ type: "search", term: search.term, locale: search.locale, results: search.results, click });
  }

  /** The same search, counted at this history entry before. */
  function earlier(key: string, locale: string): Search | undefined {
    const known = settledAt.get(historyEntry() ?? "");
    return known?.key === key && known.locale === locale ? known : undefined;
  }

  const onLeave = (): void => quietly(() => send(null));

  return {
    results({ term, locale, results, settled }) {
      quietly(() => {
        const trimmed = term.trim();
        const key = trimmed.toLowerCase();
        const count = Math.min(MAX_RESULTS, Math.max(0, Math.floor(results) || 0));
        if (search?.key !== key || search.locale !== locale) {
          rest();
          search = undefined;
          if (key === "" || trimmed.length > MAX_TERM) return;
          search = settled ? earlier(key, locale) : undefined;
          if (search !== undefined) return;
          search = { key, term: trimmed, locale, results: count, sent: false, clicked: false };
          const at = settled ? historyEntry() : undefined;
          if (at !== undefined) settledAt.set(at, search);
          const back = settled ? broughtBack() : undefined;
          if (back !== undefined) {
            // From its results somebody mostly goes back after opening one, and a search has one click at most.
            search.sent = true;
            search.clicked = back === "back_forward";
            return;
          }
          timer = setTimeout(onLeave, settleMs);
          window.addEventListener("pagehide", onLeave);
        }
        search.results = count;
        if (settled) send(null);
      });
    },
    clicked(entry) {
      quietly(() => {
        if (search === undefined || search.clicked) return;
        if (!search.sent) return send(entry);
        search.clicked = true;
        post({ type: "searchClick", term: search.term, locale: search.locale, entry });
      });
    },
  };
}
