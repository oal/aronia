// Waits for a page's network to go quiet. The admin keeps its live stream open (/api/authoring/v1/live, server-sent
// events), and an admin preview keeps its preview stream open, so Playwright's networkidle never settles there; this
// ignores those requests and waits until every other request has been finished or failed for half a second.

const STREAMS = [
  /\/api\/authoring\/v1\/live$/,
  /\/api\/query\/v1\/preview\/stream$/,
  /\/__aronia\/preview\/stream$/,
];
const trackers = new WeakMap();

function isLive(url) {
  try {
    const pathname = new URL(url).pathname;
    return STREAMS.some((pattern) => pattern.test(pathname));
  } catch {
    return false;
  }
}

/** Starts watching a page's requests, or returns the watcher it already has. */
export function trackNetwork(page) {
  const known = trackers.get(page);
  if (known) return known;
  const pending = new Set();
  const recent = [];
  const remember = (line) => {
    recent.push(line);
    if (recent.length > 12) recent.shift();
  };
  let changed = Date.now();
  const start = (request) => {
    if (isLive(request.url())) return;
    pending.add(request);
    changed = Date.now();
    remember(`start ${request.url()}`);
  };
  const end = (request) => {
    if (pending.delete(request)) {
      changed = Date.now();
      remember(`end ${request.url()}`);
    }
  };
  page.on("request", start);
  page.on("requestfinished", end);
  page.on("requestfailed", end);
  const tracker = {
    /** Resolves once no request other than the live stream has been open for `idle` ms. */
    async quiet({ idle = 500, timeout = 30_000 } = {}) {
      const deadline = Date.now() + timeout;
      while (pending.size > 0 || Date.now() - changed < idle) {
        if (Date.now() >= deadline) {
          const open = [...pending].map((request) => request.url());
          throw new Error(`the network didn't settle within ${timeout} ms; still open: ${open.length > 0 ? open.join(", ") : "none"}; recent: ${recent.join(" | ")}`);
        }
        await new Promise((resolve) => setTimeout(resolve, 50));
      }
    },
  };
  trackers.set(page, tracker);
  return tracker;
}

/** Starts watching every page a context has or makes, before the page asks for anything. */
export function trackContext(context) {
  for (const page of context.pages()) trackNetwork(page);
  context.on("page", (page) => trackNetwork(page));
}

/** Waits for the page's network to go quiet, ignoring the admin's live stream. */
export async function quiet(page, options) {
  return trackNetwork(page).quiet(options);
}

/** Navigates and then waits for the page's network to go quiet, ignoring the admin's live stream. */
export async function gotoQuiet(page, url, options = {}) {
  const tracker = trackNetwork(page);
  const response = await page.goto(url, { ...options, waitUntil: "load" });
  await tracker.quiet();
  return response;
}

/**
 * The editor's tips (docs/spec/13-admin.md#tips) as seen by everyone, in every page of this browser: they come and go by what a person has
 * done before, and would be in the flows' pictures. `packages/admin/test/tips.test.tsx` has the tips themselves.
 */
export function withoutTips(browser) {
  const newContext = browser.newContext.bind(browser);
  browser.newContext = async (options) => {
    const context = await newContext(options);
    await context.addInitScript(() => {
      const getItem = Storage.prototype.getItem;
      Storage.prototype.getItem = function (key) {
        return String(key).startsWith("aronia:tips:") ? '["publish","request","edit"]' : getItem.call(this, key);
      };
    });
    return context;
  };
  return browser;
}
