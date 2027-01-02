// The admin's seed and screenshot tour for scripts/e2e-admin.sh (M11-B). `seed` fills the host with realistic work for
// the shell's pages (published pages, drafts a person edited, changesets in different states by different people, an
// agent's open changeset); `tour` opens the start page, the changeset list, a review page, Settings and Passkeys in English and
// Norwegian, light and dark, at desktop and phone width, checks each page with axe-core (no serious or critical
// violations) and for CSP violations, and saves PNGs under artifacts/admin-shots/m16/ (m11-c before M16-B, which added the
// Content section's tree and type list). Since M12-A `editorFlow`
// drives the entry editor (autosave, components, an upload, conflicts, leases, problems; since M12-A2 a save of Kari's
// while a batch is out, a single component's nested list and a refused change) and saves its screenshots under
// artifacts/admin-shots/m12-a/.
//
// Standalone (against a host left running with ARONIA_E2E_ADMIN_KEEP=1, reusing the saved browser session):
//
//   E2E_HOST=http://localhost:5184 node scripts/admin-shots.mjs <playwright dir> <work dir>
import { existsSync, mkdirSync, readdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { createServer } from "node:http";
import { randomBytes, randomUUID } from "node:crypto";
import { deflateSync } from "node:zlib";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { quiet, trackContext, withoutTips } from "./quiet.mjs";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
// Read when first used: the table of parts below is imported (and printed) without the workspace being installed.
let axeText = null;
const axeSource = () => (axeText ??= readFileSync(join(root, "packages/admin/node_modules/axe-core/axe.min.js"), "utf8"));

/**
 * The browser run's flows and the parts it is split into (ARONIA_E2E_ADMIN_SHARD, scripts/e2e-admin.sh), as data in this
 * one place. A flow has the functions it runs, the run of admin-e2e.mjs it belongs to (`phase`: the main pass, or one
 * after e2e-admin.sh restarts the host) and what it needs from the entry editor's flow: its article and image (`article`;
 * a part without the `editor` flow of its own then runs it as set-up), or only the news page articles are published under
 * (`news`: `newsroom`, which that flow also starts with). `story` is the sign-in, approval, Settings and sign-out in
 * admin-e2e.mjs itself. `only` is what E2E_ONLY names the flow by, when that isn't the flow's own name; `always` flows run
 * whatever E2E_ONLY says.
 */
export const E2E_FLOWS = {
  story: { fns: [], always: true },
  m16: { fns: ["tour", "identityShots", "editorTour", "sectionsTour"], article: true },
  editor: { fns: ["editorFlow"], article: true, always: true },
  "first-click": { fns: ["firstClickFlow"], news: true },
  m12b: { fns: ["m12bFlow"], article: true },
  m12b2: { fns: ["m12b2Flow"], article: true },
  m13a: { fns: ["m13aFlow"], article: true, only: [] },
  m13b: { fns: ["m13bFlow"], article: true, only: [] },
  m14a: { fns: ["m14aFlow"], article: true },
  m14b: { fns: ["m14bFlow"], article: true, only: ["m14a", "m14b"] },
  m15a: { fns: ["m15aFlow"] },
  m15b: { fns: ["m15bFlow"], article: true },
  m17a: { fns: ["stegaFlow"], article: true },
  m17b: { fns: ["pageFollowsFlow"], article: true },
  m17c: { fns: ["pageEditFlow"], article: true },
  hints: { fns: ["hintsFlow"], article: true },
  m18c: { fns: ["m18cFlow"], news: true },
  m20d: { fns: ["m20dFlow"], article: true },
  m21b: { fns: ["m21bFlow"] },
  m22a: { fns: ["m22aFlow"], article: true },
  m23: { fns: ["m23Flow"], news: true },
  m24: { fns: ["m24Flow"], news: true },
  multisite: { fns: ["multisiteFlow"], article: true },
  writemode: { fns: ["writemodeFlow"], news: true },
  "review-again": { fns: ["reviewAgainFlow"], news: true },
  stage: { fns: ["stageFlow"], news: true },
  kept: { fns: ["keptFlow"] },
  matched: { fns: ["matchedFlow"] },
  "end-times": { fns: ["endTimesFlow"] },
  week: { fns: ["weekFlow"], news: true },
  statistics: { fns: ["statisticsFlow"] },
  forms: { fns: ["formsFlow"] },
  redirects: { fns: ["redirectsFlow"] },
  extensions: { fns: ["extensionsFlow"] },
  comments: { fns: ["commentsFlow"] },
  "cross-site": { fns: ["crossSiteFlow"], phase: "cross-site", only: ["m14a"] },
  "four-eyes": { fns: ["fourEyesFlow"], phase: "four-eyes", only: ["m15b"] },
  m22b: { fns: ["m22bFlow"], phase: "assistant", article: true },
  m22: { fns: ["m22Flow"], phase: "assistant", article: true },
  phone: { fns: ["phoneFlow"], phase: "assistant", article: true },
};

/**
 * Each flow is in exactly one part. A part runs its flows in admin-e2e.mjs's order, on a host and database of its own, so
 * what a flow needs from an earlier one must be in the same part, or the part runs it as set-up (`article`, `news`):
 * - cross-site reuses m14a's article and image; four-eyes m15b's people and passkeys.
 * - m21b limits a person to a section with pages under it, which there is only after m14a's moves, and edits it: m14b
 *   leaves the page it opened, so no edit lease is left there.
 * - m20d marks an image members-only, and says nothing when there is none: it needs the editor's.
 * - m18c expects to be asked to step up, so no flow that steps up precedes it.
 */
export const E2E_PARTS = {
  story: ["story", "m16", "editor", "first-click", "m22a"],
  article: ["m12b", "m12b2", "m13a", "m13b", "m17a", "m17b", "m17c", "hints", "m22b", "m22", "phone"],
  content: ["m14a", "m14b", "cross-site", "m20d", "m21b", "multisite"],
  people: ["m15b", "four-eyes", "redirects"],
  changesets: ["m15a", "m24", "writemode", "review-again", "stage", "kept", "end-times", "comments"],
  fields: ["m18c", "m23", "week", "statistics", "matched", "forms", "extensions"],
};

/** Whether a run takes a flow: all of them, a part's own, or those E2E_ONLY names. */
export function selected(flow, { shard = null, only = null }) {
  if (shard) return (E2E_PARTS[shard] ?? []).includes(flow);
  const { always = false, only: names = [flow] } = E2E_FLOWS[flow];
  return only === null || always || names.includes(only);
}

/** Exports that aren't flows: every other exported function belongs to a flow. */
const HELPERS = ["caller", "checkParts", "checkRan", "newsroom", "png", "seed", "selected", "sessionToken"];

/** Fails when a flow is in no part or in two, or when the flows' functions and this file's don't match (one would never run). */
export async function checkParts() {
  const placed = Object.values(E2E_PARTS).flat();
  for (const name of placed) if (!Object.hasOwn(E2E_FLOWS, name)) fail(`a part of the admin E2E names the unknown flow ${name}`);
  for (const name of Object.keys(E2E_FLOWS)) {
    const times = placed.filter((p) => p === name).length;
    if (times !== 1) fail(`the admin E2E's flow ${name} is in ${times} parts, not one`);
  }
  const listed = new Set(Object.values(E2E_FLOWS).flatMap((f) => f.fns));
  const exported = Object.entries(await import(import.meta.url)).filter(([, value]) => typeof value === "function").map(([name]) => name);
  for (const name of listed) if (!exported.includes(name)) fail(`E2E_FLOWS lists ${name}, which admin-shots.mjs doesn't export`);
  const declared = [...readFileSync(fileURLToPath(import.meta.url), "utf8").matchAll(/^(?:export )?(?:async )?function (\w+)/gm)].map((m) => m[1]);
  const flows = [...declared.filter((n) => /^tour$|(Flow|Tour|Shots)$/.test(n)), ...exported.filter((n) => !HELPERS.includes(n))];
  for (const name of flows) if (!listed.has(name)) fail(`${name} is in no flow of E2E_FLOWS, so no part would run it`);
}

/** Fails when a flow the run takes isn't in `file`, where each pass of admin-e2e.mjs writes the flows it ran. */
export function checkRan(file, { shard, only }) {
  const ran = new Set(existsSync(file) ? readFileSync(file, "utf8").split("\n") : []);
  const missing = Object.keys(E2E_FLOWS).filter((f) => selected(f, { shard, only }) && !ran.has(f));
  if (missing.length > 0) fail(`these flows never ran: ${missing.join(", ")}`);
}

class CheckFailed extends Error {}
const fail = (message) => {
  throw new CheckFailed(message);
};
const ok = (message) => console.error(`  ok: ${message}`);

/** An Authoring API caller with a token; throws on anything but 2xx. */
export function caller(host, token) {
  return async (method, path, body) => {
    const send = (url, confirmToken) =>
      fetch(url, {
        method,
        headers: { Authorization: `Bearer ${token}`, "Content-Type": "application/json", ...(confirmToken ? { "Aronia-Confirm-Token": confirmToken } : {}) },
        body: body === undefined ? undefined : JSON.stringify(body),
      });
    const url = `${host}/api/authoring/v1/${path}`;
    let res = await send(url);
    if (res.status === 428) {
      // A call everyone confirms (changesets.abandon): its dry run's token, as a person confirming would send.
      await res.text();
      const dry = await send(`${url}${url.includes("?") ? "&" : "?"}dryRun=true`);
      const dryText = await dry.text();
      if (!dry.ok) fail(`${method} ${path} (dry run) answered ${dry.status} ${dryText}`);
      res = await send(url, dry.headers.get("aronia-confirm-token") ?? undefined);
    }
    const text = await res.text();
    const json = text ? JSON.parse(text) : null;
    if (!res.ok) fail(`${method} ${path} answered ${res.status} ${text}`);
    return json;
  };
}

/** The browser session's own bearer token (what the admin itself calls the API with). */
export async function sessionToken(page) {
  return page.evaluate(async () => {
    const res = await fetch("/auth/session/token", { method: "POST", credentials: "same-origin", headers: { accept: "application/json" } });
    return (await res.json()).access_token;
  });
}

const md = (text) => ({ $markdown: text });

/**
 * Seeds the work Home and the changeset list show: Ola's pages and drafts, Kari's changeset in review (the review
 * shot), Kari's open one, Ola's open and scheduled ones, and a writing assistant's (an agent's) open changeset.
 * Returns the ids the tour needs.
 */
export async function seed({ host, ola, kari, dev }) {
  const asOla = caller(host, ola);
  const asKari = caller(host, kari);
  const asDev = caller(host, dev);
  const home = (await asDev("GET", "entries?type=landingPage&site=main&limit=1")).items[0]?.id ?? fail("no front page to put pages under");

  // Ola's pages, published, and her drafts.
  const page = async (slug, heading, summary, body) => {
    const created = await asOla("POST", "entries", { type: "landingPage", site: "main", parent: home, locale: "en", fields: { slug, heading, summary, body: md(body) } });
    await asOla("POST", `entries/${created.entry.id}/publish`, {});
    return created.entry.id;
  };
  const about = await page(
    "about",
    "About us",
    "Who we are and what we grow.",
    "We are a small nursery on the edge of town, growing perennials, herbs and fruit trees since 1998.\n\nEverything we sell is raised from seed or cutting in our own greenhouses.",
  );
  const hours = await page("opening-hours", "Opening hours", "When the nursery and the café are open.", "Monday to Friday: 9–18.\n\nSaturday: 10–16. Closed on Sundays.");
  const contact = await page("contact", "Contact", "How to reach us.", "Call us on 22 33 44 55 or write to hello@example.com.");
  await asOla("POST", "entries", { type: "tag", locale: "en", fields: { label: "Gardening" } });
  await asOla("POST", "entries", { type: "author", fields: { name: "Ingrid Berg", bio: "Head gardener." } });
  await asOla("POST", "entries", {
    type: "article",
    site: "main",
    locale: "en",
    fields: { slug: "kitchen-waste", heading: "Five ways to cut kitchen waste", summary: "Compost, plan, store well.", publishedOn: "2026-12-10", body: md("Start a compost bin. Plan your meals.") },
  });
  await asOla("POST", "entries", {
    type: "article",
    site: "main",
    locale: "en",
    fields: { slug: "spring-garden", heading: "Planning a spring garden", summary: "What to sow and when.", publishedOn: "2026-12-12", body: md("Order seeds in January.") },
  });
  await asOla("PATCH", `entries/${about}`, { locale: "en", set: { summary: "Who we are, what we grow, and where to find us." } });

  // Kari's changeset in review: an edited page and a new one (the review shot).
  const review = (await asKari("POST", "changesets", { title: "Autumn newsletter", description: "New copy for the about page, and a page for the open day." })).id;
  await asKari("PATCH", `entries/${about}`, {
    changeset: review,
    locale: "en",
    set: {
      heading: "About the nursery",
      body: md(
        "We are a small nursery on the edge of town, growing perennials, herbs and fruit trees since 1998.\n\nEverything we sell is raised from seed or cutting in our own greenhouses, **without peat**.\n\nCome and see us at the open day on 14 September.",
      ),
    },
  });
  await asKari("POST", "entries", {
    type: "landingPage",
    site: "main",
    parent: home,
    locale: "en",
    changeset: review,
    fields: { slug: "open-day", heading: "Open day", summary: "Tours, talks and plant swaps.", body: md("Join us on **14 September** for guided tours of the greenhouses.") },
  });
  await asKari("POST", `changesets/${review}/request-review`, { comment: "Ready for a look before the newsletter goes out." });

  // Kari's open changeset, Ola's open one and Ola's scheduled one.
  const kariOpen = (await asKari("POST", "changesets", { title: "Team page update" })).id;
  await asKari("PATCH", `entries/${contact}`, { changeset: kariOpen, locale: "en", set: { summary: "Phone, email and the way to the nursery." } });
  const olaOpen = (await asOla("POST", "changesets", { title: "Holiday opening hours", description: "Christmas and New Year." })).id;
  await asOla("PATCH", `entries/${hours}`, { changeset: olaOpen, locale: "en", set: { body: md("Open every day from 18 to 23 December, 10–18.\n\nClosed from 24 December to 1 January.") } });
  const scheduled = (await asOla("POST", "changesets", { title: "Winter sale" })).id;
  await asOla("POST", "entries", {
    type: "landingPage",
    site: "main",
    parent: home,
    locale: "en",
    changeset: scheduled,
    fields: { slug: "winter-sale", heading: "Winter sale", summary: "30% off fruit trees.", body: md("All bare-root fruit trees are 30% off until the end of January.") },
  });
  await asOla("POST", `changesets/${scheduled}/schedule`, { publishAt: new Date(Date.now() + 3 * 24 * 3600_000 + 2 * 3600_000).toISOString() });

  // A writing assistant (an agent's service token): its untargeted edit goes to its own changeset, left open.
  const assistant = await asDev("POST", "tokens", { kind: "service", name: "Writing assistant", client: "Writing assistant", agent: true, roles: ["editor"], scopes: ["content:read", "content:write"] });
  await caller(host, assistant.secret)("PATCH", `entries/${contact}`, { locale: "en", set: { summary: "Phone, email, opening hours and directions." } });
  ok("seeded pages, drafts, changesets in review, open and scheduled, and an agent's open changeset");
  return { review, about, open: olaOpen };
}

/** The page tree on the stage (/admin/content), and the panel's Site tab's: both can be on one page. */
const stageTree = (page) => page.getByTestId("content-tree");
const panelTree = (page) => page.getByTestId("panel-tree");
/** Opens a page's row. The tree opens its root itself, maybe a moment later: a press on the chevron then would close it. */
async function openRow(row) {
  const opened = () => row.and(row.page().locator('[aria-expanded="true"]')).waitFor({ timeout: 5_000 });
  await opened().catch(async () => {
    await row.locator(".tree-chevron").click();
    await opened();
  });
}
/** A page's row by its title: the row's name goes on with its marks ("Contact, Changed in the shared draft"). */
const named = (title) => new RegExp(`^${title.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}(,|$)`);
const treeRow = (page, title) => stageTree(page).getByRole("row", { name: named(title) });
const panelRow = (page, title) => panelTree(page).getByRole("row", { name: named(title) });

const VIEWPORTS = {
  desktop: { viewport: { width: 1440, height: 900 }, deviceScaleFactor: 1 },
  // Desktop width with room for a long diff in the history drawer.
  tall: { viewport: { width: 1440, height: 1600 }, deviceScaleFactor: 1 },
  // Between phone and wide: the editor's preview is a tab beside the form.
  tablet: { viewport: { width: 1024, height: 900 }, deviceScaleFactor: 1 },
  phone: { viewport: { width: 390, height: 844 }, deviceScaleFactor: 2, isMobile: true, hasTouch: true },
};

/** The admin's read of the model (schema.get). */
const SCHEMA_READ = (url) => url.pathname === "/api/authoring/v1/schema";

/** The model as it is, and the drawer as a person first has it: articles open in write mode in Edit. */
async function writeMode(context) {
  await context.unroute(SCHEMA_READ);
  await context.addInitScript(() => {
    if (sessionStorage.getItem("e2e:write") !== null) return;
    sessionStorage.setItem("e2e:write", "1");
    for (const key of Object.keys(localStorage)) if (key.startsWith("aronia:drawer:")) localStorage.removeItem(key);
  });
}

/** Waits for an entry's Heading in the form, opening the drawer where it is closed (a phone's always is at first). */
async function formReady(page) {
  const heading = page.locator('[data-path="heading"] input');
  // The entry before may still be on the stage, and be one whose form is there: asked again until the field shows.
  for (let i = 0; i < 5; i++) {
    await openDrawer(page);
    if (await heading.waitFor({ timeout: 3_000 }).then(() => true, () => false)) return;
  }
  await heading.waitFor({ timeout: 1_000 });
}

/** Waits for the bar of an entry that has opened. */
const barReady = (page) => page.getByTestId("editor-drawer-toggle").or(page.getByTestId("editor-more")).filter({ visible: true }).first().waitFor({ timeout: 15_000 });

/** Presses what the entry's bar offers. On a phone the "…" menu holds all but Edit and the main action. */
async function pressInBar(page, id) {
  const button = page.getByTestId(id);
  if (!(await button.isVisible())) await page.getByTestId("editor-more").click();
  await button.click();
}

/** Opens the entry's drawer at a tab (Fields: the form beside the page, or over it on a phone). */
async function openDrawer(page, tab = "fields") {
  await barReady(page);
  await page.locator('[data-testid="entry-editor"][data-stage]').waitFor({ timeout: 15_000 });
  // Who is signed in, and so whether they left the drawer open, is known a moment later.
  await page.locator('[data-testid="bar"] [data-testid="working-in"]').waitFor({ timeout: 15_000 }).catch(() => {});
  // Translating, or without a page or a file, the form itself has the stage.
  if (tab === "fields" && !["page", "file"].includes(await page.getByTestId("entry-editor").getAttribute("data-stage"))) return;
  if (!(await page.getByTestId("editor-drawer").isVisible())) await pressInBar(page, "editor-drawer-toggle");
  const chosen = page.getByTestId(`editor-inspector-tab-${tab}`);
  if ((await chosen.getAttribute("aria-selected")) !== "true") await chosen.click();
}

/** Presses an entry of the bar's menu for how the page is shown (its test id). */
async function viewMenu(page, item) {
  await pressInBar(page, "preview-view");
  await page.getByTestId(item).click();
}

/** What the view menu says the page is drawn at. */
async function shownAt(page) {
  await pressInBar(page, "preview-view");
  const said = (await page.getByTestId("preview-scale").textContent()) ?? "";
  await page.keyboard.press("Escape");
  await page.getByTestId("preview-scale").waitFor({ state: "detached" });
  return said;
}

/**
 * Watches a page for CSP violations and page errors (init scripts run outside the page's CSP). The sample serves two sites,
 * and All sites shows the sites to choose from in Content rather than a tree: a tab that opens Content without a choice
 * works in `site` (the flows written for one site; null is a tab with All sites chosen, as the multi-site flow wants).
 */
async function watch(context, { site = "main" } = {}) {
  trackContext(context);
  // Articles and guides open as a document in Edit ([WriteMode]). Most flows are about the page and the form beside it,
  // with the article that has every field: for them the model says the type has no write mode. `writeMode` undoes it.
  await context.route(SCHEMA_READ, async (route) => {
    const response = await route.fetch().catch(() => null);
    if (response === null) return route.abort().catch(() => {});
    if (!response.ok()) return route.fulfill({ response });
    // The tab may have closed meanwhile, and the answer with it.
    const body = await response.json().catch(() => null);
    if (body === null) return route.abort().catch(() => {});
    for (const type of body.manifest?.types ?? []) delete type.writeMode;
    await route.fulfill({ response, json: body }).catch(() => {});
  });
  await context.addInitScript((site) => {
    window.__cspViolations = [];
    document.addEventListener("securitypolicyviolation", (e) => window.__cspViolations.push(`${e.violatedDirective} ${e.blockedURI} ${e.sample ?? ""}`.trim()));
    try {
      if (sessionStorage.getItem("aronia:site") !== null || !location.pathname.startsWith("/admin")) return;
      if (site === null) sessionStorage.setItem("aronia:site", "*");
      else if (location.pathname.startsWith("/admin/content")) sessionStorage.setItem("aronia:site", site);
    } catch {
      // A page without storage (about:blank) has no choice to make.
    }
  }, site);
}

/**
 * axe-core on the page as it is (injected through the debugger, which the page's CSP doesn't govern). WCAG 2.2's target
 * size (off in axe by default) runs too: a note everywhere, a failure where `strict` (M15-B's sweep of the key pages).
 */
async function axeCheck(page, label, { strict = false, frames = false } = {}) {
  // Not into frames by default: the preview pane's frame is the site's page (the site's own checks cover it), and axe
  // waits for a frame it isn't loaded in. Callers checking a preview frame pass `frames: true`.
  for (const target of frames ? page.frames() : [page]) {
    const results = await target.evaluate(async (source) => {
      if (!window.axe) (0, eval)(source);
      // React Aria keeps a pending button's announcement for 7 seconds, also after the button is gone. Leave out only those
      // whose button is gone.
      for (const said of document.querySelectorAll('[data-live-announcer] [role="img"][aria-labelledby]'))
        if (!said.getAttribute("aria-labelledby").split(" ").some((id) => document.getElementById(id))) said.remove();
      const run = await window.axe.run(document, { iframes: false, resultTypes: ["violations"], rules: { "target-size": { enabled: true } } });
      return run.violations.map((v) => ({ id: v.id, impact: v.impact, help: v.help, nodes: v.nodes.slice(0, 5).map((n) => n.target.join(" ")) }));
    }, axeSource());
    const serious = results.filter((v) => (v.impact === "serious" || v.impact === "critical") && (strict || v.id !== "target-size"));
    for (const v of results.filter((r) => !serious.includes(r))) console.error(`  note: axe ${v.impact} ${v.id} on ${label}: ${v.help} (${v.nodes.join(", ")})`);
    if (serious.length > 0) fail(`axe found serious or critical violations on ${label}: ${JSON.stringify(serious, null, 1)}`);
  }
}

/**
 * A review shows the site's page, and moves its frame to another page when the entry or the changeset changes. A call the site
 * had in flight is cut off then, and the site's own error boundary logs it (issue #30). That says nothing about the admin.
 */
const siteCutOff = (message, host) => message.text().startsWith("TypeError: Failed to fetch") && !message.location().url.startsWith(`${new URL(host).origin}/`);

async function cspCheck(page, label, errors) {
  // The preview's frames too: the site's pages have a policy of their own. One that navigates meanwhile is asked the next time.
  const violations = (await Promise.all(page.frames().map((frame) => frame.evaluate(() => window.__cspViolations ?? []).catch(() => [])))).flat();
  if (violations.length > 0) fail(`CSP violations on ${label}: ${violations.join(" | ")}`);
  const relevant = errors.filter((e) => !e.startsWith("Failed to load resource"));
  if (relevant.length > 0) fail(`the page logged errors on ${label}: ${relevant.join(" | ")}`);
}

/**
 * The frame's working-in switch (M16-B, in place of the working-in banner): framed in a changeset (`id`), in any
 * changeset (`true`), or in the shared draft (`null`).
 */
function framed(page, id) {
  if (id === null) return page.locator('[data-testid="working-in"][data-layer="shared"]');
  return page.locator(id === true ? '[data-testid="working-in"][data-layer="changeset"]' : `[data-testid="working-in"][data-changeset="${id}"]`);
}

/** Back to the shared draft from the switch's menu (the banner's button before M16-B). */
async function backToShared(page) {
  await page.getByTestId("working-in").click();
  await page.getByRole("menuitemradio", { name: /^Draft/ }).click();
}

/**
 * Opens each page in each variant, checks it and saves a screenshot. `storageState` carries the signed-in session.
 * Returns the paths written.
 */
export async function tour({ browser, host, storageState, out, review, open }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  // The frame (panel, bar, the working-in switch in the changeset's colour) and the Content section's
  // tree and type list: `treecs` is the tree framed in Ola's open changeset (never a variant's first page: it sets the
  // tab's working-in on the page before).
  const variants = [
    { lang: "en", theme: "light", device: "desktop", pages: ["home", "changesets", "review", "settings", "passkeys", "tree", "treecs", "typelist"] },
    { lang: "nb", theme: "dark", device: "desktop", pages: ["home", "changesets", "review", "settings", "passkeys", "tree", "treecs", "typelist"] },
    // English in the browser: Settings switches the page to Norwegian at once, which then stays (the person's choice).
    { lang: "nb", theme: "light", device: "desktop", pages: ["settings", "home", "passkeys", "tree"], switchFrom: "en" },
    { lang: "en", theme: "dark", device: "desktop", pages: ["home", "review", "tree", "treecs"] },
    { lang: "en", theme: "light", device: "phone", pages: ["home", "review", "menu", "tree", "treecs"] },
    // The changeset list's filters fold behind a Filters button at phone width: folded, then open with one filter set.
    { lang: "nb", theme: "dark", device: "phone", pages: ["changesets", "filters", "home", "tree", "treecs"] },
  ];
  const paths = {
    home: "/admin/",
    changesets: "/admin/changesets",
    filters: "/admin/changesets?state=open",
    review: `/admin/changesets/${review}`,
    settings: "/admin/settings",
    passkeys: "/admin/settings/passkeys",
    menu: "/admin/",
    tree: "/admin/content",
    treecs: "/admin/content",
    typelist: "/admin/content/types/article",
  };
  const ready = {
    changesets: { en: "Autumn newsletter", nb: "Autumn newsletter" },
    filters: { en: "Team page update", nb: "Team page update" },
    settings: { en: "Browser default", nb: "Nettleserens språk" },
    passkeys: { en: "Add passkey", nb: "Legg til passnøkkel" },
    tree: { en: "Page tree", nb: "Sidetre" },
    treecs: { en: "Holiday opening hours", nb: "Holiday opening hours" },
    typelist: { en: "Planning a spring garden", nb: "Planning a spring garden" },
  };
  let olaToken = null;
  for (const variant of variants) {
    const browserLang = variant.switchFrom ?? variant.lang;
    const context = await browser.newContext({ ...VIEWPORTS[variant.device], colorScheme: variant.theme, locale: browserLang === "nb" ? "nb-NO" : "en-US", storageState });
    await watch(context);
    const page = await context.newPage();
    const errors = [];
    page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    olaToken ??= await (async () => {
      await page.goto(`${host}/admin/`);
      return sessionToken(page);
    })();
    // The language comes from the browser's (no preference), except where the Settings shot picks it.
    await caller(host, olaToken)("PUT", "users/me/preferences", { language: null });
    let lang = browserLang;
    for (const name of variant.pages) {
      const label = `${name} (${variant.lang}, ${variant.theme}, ${variant.device})`;
      if (name === "treecs") await page.evaluate((id) => sessionStorage.setItem("aronia:working-in", id), open);
      await page.goto(`${host}${paths[name]}`);
      // `/admin` goes on to the site's first page; the Today tab is chosen the first time.
      if (name === "home" || name === "menu") {
        await page.getByTestId("entry-editor").waitFor({ timeout: 15_000 });
        if (variant.device !== "phone") await page.getByTestId("today-section-waiting").waitFor({ timeout: 15_000 });
      } else if (name === "review") await page.getByTestId("review-panel").locator(".review-valid").or(page.getByTestId("review-open-panel")).filter({ visible: true }).first().waitFor({ timeout: 15_000 });
      // (The panel may have the same words in a tab that is hidden.)
      else await page.getByText(ready[name][lang], { exact: false }).filter({ visible: true }).first().waitFor({ timeout: 15_000 });
      if (name === "tree" || name === "treecs") {
        // The front page opened, so the shot shows its pages (the tree remembers nothing between visits).
        const root = stageTree(page).locator('[role="row"]').first();
        await root.waitFor({ timeout: 15_000 });
        await openRow(root);
        await stageTree(page).locator('[role="row"]').nth(1).waitFor({ timeout: 15_000 });
      }
      if (name === "treecs") {
        // The frame: the switch filled in the changeset colour, naming where edits go; the bar edged.
        const frame = await page.evaluate(() => ({ layer: document.querySelector(".app")?.getAttribute("data-layer"), switch: document.querySelector('[data-testid="working-in"]')?.getAttribute("data-changeset") }));
        if (frame.layer !== "changeset" || frame.switch !== open) fail(`the tree isn't framed in Ola's changeset: ${JSON.stringify(frame)}`);
      }
      if (name === "settings" && variant.switchFrom) {
        // Pick Norwegian explicitly: the page switches at once and saves it (users.setPreferences).
        await page.getByText("Norsk bokmål", { exact: true }).click();
        lang = "nb";
        await page.getByRole("heading", { level: 1, name: "Generelt" }).waitFor({ timeout: 15_000 });
        await page.getByText("Lagret").waitFor({ timeout: 15_000 });
        if ((await page.evaluate(() => document.documentElement.lang)) !== "nb") fail("<html lang> isn't nb after choosing Norwegian");
        ok("choosing Norsk bokmål in Settings switched the page at once and saved it");
      }
      if (name === "filters") {
        const toggle = page.getByRole("button", { name: lang === "nb" ? /Filtre/ : /Filters/ });
        if ((await toggle.getAttribute("aria-expanded")) !== "false") fail("the phone filters aren't folded at first");
        if (!(await toggle.textContent()).includes("1")) fail("the Filters button doesn't count the one active filter");
        await toggle.click();
        await page.locator("#changeset-filters[data-open]").waitFor({ timeout: 5_000 });
        ok("at phone width the changeset filters fold behind a Filters button with the active count, and open from it");
      }
      if (name === "menu") {
        // On a phone the panel is closed until its button opens it, over the page.
        if (await page.getByTestId("panel").isVisible()) fail("the panel is open at first on a phone");
        await page.getByTestId("panel-toggle").click();
        await page.getByTestId("panel").getByRole("link", { name: "People" }).waitFor({ timeout: 5_000 });
        await page.getByTestId("today-section-waiting").waitFor({ timeout: 15_000 });
        const [covered, bar] = await Promise.all([page.getByTestId("panel").boundingBox(), page.getByTestId("bar").boundingBox()]);
        if (Math.abs(covered.width - VIEWPORTS.phone.viewport.width) > 1 || Math.abs(covered.y + covered.height - bar.y) > 1) fail(`the panel doesn't cover the page down to the bar: ${JSON.stringify({ covered, bar })}`);
      }
      // Let fonts, queries and transitions settle before checking and shooting.
      await quiet(page);
      await page.waitForTimeout(250);
      await axeCheck(page, label);
      await cspCheck(page, label, errors);
      const file = join(out, `${name}-${variant.lang}-${variant.theme}-${variant.device}.png`);
      await page.screenshot({ path: file, fullPage: name !== "menu" });
      written.push(file);
      if (name === "treecs") await page.evaluate(() => sessionStorage.removeItem("aronia:working-in"));
    }
    await context.close();
  }
  await caller(host, olaToken)("PUT", "users/me/preferences", { language: null });
  ok(`axe and CSP clean on every page in both languages and themes; ${written.length} screenshots in ${out}`);
  return written;
}

/**
 * The entry editor in the m16 tour (M16-C): the page on the stage at desktop width in both languages and themes, alone and
 * with the drawer beside it (the page at 1280 px scaled to fit), the "…" menu, the drawer at 1024 px, a phone with the
 * page and with the drawer over it, and translation mode; axe and CSP clean. Returns the paths written.
 */
export async function editorTour({ browser, host, storageState, out, article }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const variants = [
    { lang: "en", theme: "light", device: "desktop", view: "fields" },
    { lang: "nb", theme: "dark", device: "desktop", view: "fields" },
    { lang: "en", theme: "dark", device: "desktop", view: "page" },
    { lang: "nb", theme: "light", device: "desktop", view: "page" },
    { lang: "en", theme: "light", device: "desktop", view: "menu" },
    { lang: "en", theme: "light", device: "tablet", view: "fields" },
    { lang: "en", theme: "light", device: "phone", view: "page" },
    { lang: "nb", theme: "dark", device: "phone", view: "fields" },
    { lang: "en", theme: "light", device: "desktop", view: "translation" },
  ];
  for (const v of variants) {
    const label = `editor ${v.view} (${v.lang}, ${v.theme}, ${v.device})`;
    const context = await browser.newContext({ ...VIEWPORTS[v.device], colorScheme: v.theme, locale: v.lang === "nb" ? "nb-NO" : "en-US", storageState });
    await watch(context);
    const page = await context.newPage();
    const errors = [];
    page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    if (v.view === "translation") await page.addInitScript(() => sessionStorage.setItem("aronia:translation", "nb"));
    await page.goto(`${host}/admin/entries/${article}?locale=en&mode=${v.view === "translation" ? "translate" : v.view === "page" ? "browse" : "edit"}`);
    await barReady(page);
    const stage = v.view === "translation" ? "form" : "page";
    await page.locator(`[data-testid="entry-editor"][data-stage="${stage}"]`).waitFor({ timeout: 10_000 }).catch(() => fail(`${label}: the stage doesn't show the ${stage}`));
    if (v.view === "fields") {
      await openDrawer(page);
      await page.locator('[data-path="heading"] input').waitFor({ timeout: 10_000 });
    } else if (v.view === "page" && (await page.getByTestId("editor-drawer").isVisible())) await page.getByTestId("editor-drawer-close").click();
    if (stage === "page") {
      // The page fills the window down to the bar, or to the strip of text tools over it, and nothing scrolls behind it.
      const fills = await page.evaluate(() => ({ top: document.querySelector('[data-testid="editor-stage"]').getBoundingClientRect().top, bottom: document.querySelector('[data-testid="editor-stage"]').getBoundingClientRect().bottom, bar: (document.querySelector('[data-testid="text-tools"]') ?? document.querySelector('[data-testid="bar"]')).getBoundingClientRect().top || document.querySelector('[data-testid="bar"]').getBoundingClientRect().top, scrolls: document.documentElement.scrollHeight - window.innerHeight }));
      if (Math.abs(fills.top) > 1 || Math.abs(fills.bottom - fills.bar) > 1 || fills.scrolls > 0) fail(`${label}: the page doesn't fill the window down to the bar: ${JSON.stringify(fills)}`);
      await page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(() => fail(`${label}: the preview didn't load`));
      if (v.device === "desktop" && v.view === "fields") {
        const said = await shownAt(page);
        if (!/^1[,\s\u00a0]280 px · \d+[\s\u00a0]?%$/.test(said)) fail(`${label}: the scale reads "${said}"`);
      }
    }
    if (v.view === "menu") {
      await page.getByTestId("editor-more").click();
      await page.getByRole("menu").getByRole("menuitem", { name: "Discard edits…" }).waitFor({ timeout: 5_000 }).catch(() => fail(`${label}: the "…" menu doesn't hold Discard`));
    }
    if (v.view === "translation") await page.getByTestId("translation-bar").waitFor({ timeout: 10_000 }).catch(() => fail(`${label}: translation mode isn't on`));
    await quiet(page);
    await page.mouse.move(2, 2);
    await page.waitForTimeout(400);
    await axeCheck(page, label);
    await cspCheck(page, label, errors);
    const file = join(out, `editor-${v.view}-${v.lang}-${v.theme}-${v.device}.png`);
    await page.screenshot({ path: file });
    written.push(file);
    await context.close();
  }
  ok(`the page, its drawer, its menu and translation are axe and CSP clean in both languages and themes; ${written.length} screenshots in ${out}`);
  return written;
}

/**
 * The rest of the admin in the m16 tour (M16-D): a changeset's Schedule and Publish dialogs, the schema plan page, the
 * media library with an upload, an asset's form with its focal point, the asset picker, People with the invitation
 * dialog, and Connections; English and Norwegian, light and dark, desktop and phone, axe and CSP clean. Returns the
 * paths written.
 */
export async function sectionsTour({ browser, host, storageState, out, dev, open, article }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const plan = (await asDev("GET", "schema/plan")).planHash ?? fail("schema.plan has no planHash");
  const image = (await asDev("GET", "entries?type=image&limit=1")).items[0]?.id ?? fail("no image to show the asset form with");
  const shots = [
    { name: "cs-schedule", path: `/admin/changesets/${open}`, act: "manage-schedule", dialog: true },
    { name: "cs-publish", path: `/admin/changesets/${open}`, act: "manage-publish", dialog: true },
    { name: "schema-plan", path: `/admin/schema/plans/${plan}`, ready: { en: "Content model changes", nb: "Endringer i innholdsmodellen" } },
    { name: "assets", path: "/admin/assets", ready: { en: "Media", nb: "Filer" } },
    { name: "uploads", path: "/admin/assets", ready: { en: "Media", nb: "Filer" }, upload: true },
    { name: "asset", path: `/admin/entries/${image}`, slider: true },
    { name: "picker", path: `/admin/entries/${article}?locale=en&mode=edit`, picker: { en: "Choose from Media…", nb: "Velg fra Filer …" } },
    { name: "people", path: "/admin/people", ready: { en: "People", nb: "Personer" } },
    { name: "people-invite", path: "/admin/people", button: { en: "Invite…", nb: "Inviter …" }, dialog: true },
    { name: "connections", path: "/admin/settings/connections", ready: { en: "Connections", nb: "Tilkoblinger" } },
  ];
  const variants = [
    { lang: "en", theme: "light", device: "desktop", names: shots.map((s) => s.name) },
    { lang: "nb", theme: "dark", device: "desktop", names: ["cs-schedule", "schema-plan", "assets", "asset", "picker", "people", "people-invite", "connections"] },
    { lang: "en", theme: "dark", device: "desktop", names: ["cs-publish", "assets", "people"] },
    { lang: "nb", theme: "light", device: "desktop", names: ["asset", "people", "connections"] },
    { lang: "en", theme: "light", device: "phone", names: ["cs-schedule", "assets", "asset", "people", "people-invite", "connections"] },
    { lang: "nb", theme: "dark", device: "phone", names: ["schema-plan", "assets", "picker", "people", "connections"] },
  ];
  for (const v of variants) {
    const context = await browser.newContext({ ...VIEWPORTS[v.device], colorScheme: v.theme, locale: v.lang === "nb" ? "nb-NO" : "en-US", storageState });
    await watch(context);
    const page = await context.newPage();
    const errors = [];
    page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    for (const name of v.names) {
      const shot = shots.find((s) => s.name === name);
      const label = `${name} (${v.lang}, ${v.theme}, ${v.device})`;
      await page.goto(`${host}${shot.path}`);
      if (shot.ready) await page.getByRole("heading", { level: shot.level ?? 1, name: shot.ready[v.lang] }).waitFor({ timeout: 15_000 }).catch(() => fail(`${label}: no heading "${shot.ready[v.lang]}"`));
      if (shot.button) {
        const button = page.getByRole("button", { name: shot.button[v.lang], exact: true }).first();
        await button.waitFor({ timeout: 15_000 }).catch(() => fail(`${label}: no "${shot.button[v.lang]}" button`));
        if (!(await button.isEnabled())) {
          if (!shot.optional) fail(`${label}: "${shot.button[v.lang]}" is disabled`);
          console.error(`  note: ${label}: "${shot.button[v.lang]}" is disabled here; no shot`);
          continue;
        }
        await button.click();
      }
      if (shot.act) await reviewAct(page, shot.act);
      if (shot.dialog) await page.getByRole("dialog").or(page.getByRole("alertdialog")).first().waitFor({ timeout: 15_000 }).catch(() => fail(`${label}: no dialog opened`));
      if (shot.slider) await page.getByRole("slider").first().waitFor({ timeout: 15_000 }).catch(() => fail(`${label}: the asset's form has no focal point picker`));
      if (shot.upload) {
        await page.getByTestId("asset-file-input").setInputFiles({ name: "seed-trays.png", mimeType: "image/png", buffer: orchard(640, 420, 2.3) });
        await page.getByTestId("upload-list").getByTestId("upload-item").and(page.locator('[data-state="done"]')).first().waitFor({ timeout: 30_000 }).catch(() => fail(`${label}: the upload didn't finish`));
      }
      if (shot.picker) {
        await formReady(page);
        await page.locator('[data-path="hero"]').getByRole("button", { name: shot.picker[v.lang] }).click();
        await page.getByTestId("entry-picker").getByTestId("asset-grid").waitFor({ timeout: 15_000 }).catch(() => fail(`${label}: the asset picker's grid didn't show`));
      }
      await quiet(page);
      await page.waitForTimeout(300);
      if (v.device === "phone" && (await page.evaluate(() => document.documentElement.scrollWidth > window.innerWidth + 1))) fail(`${label} scrolls sideways`);
      await axeCheck(page, label);
      await cspCheck(page, label, errors);
      const file = join(out, `${name}-${v.lang}-${v.theme}-${v.device}.png`);
      await page.screenshot({ path: file, fullPage: !shot.dialog && !shot.picker });
      written.push(file);
      if (shot.dialog || shot.picker) await page.keyboard.press("Escape");
    }
    await context.close();
  }
  ok(`changeset dialogs, the schema plan, assets, the picker, People and Connections are axe and CSP clean in both languages and themes; ${written.length} screenshots in ${out}`);
  return written;
}

/** The host's own pages and email in their languages (M11-D): the sign-in page, an invitation, the step-up page, and
 * the invitation email rendered as a page; since M16-D in the m16 tour (files named `host-…`), with the recovery and
 * device pages, dark themes and phone width. Returns the paths written. */
export async function identityShots({ browser, host, storageState, out, dev, mailDir }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const shoot = async ({ name, lang, theme, device = "desktop", browserLang = lang, path, ready, state, check }) => {
    const context = await browser.newContext({ ...VIEWPORTS[device], colorScheme: theme, locale: browserLang === "nb" ? "nb-NO" : "en-US", storageState: state });
    await watch(context);
    const page = await context.newPage();
    const errors = [];
    page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    await page.goto(`${host}${path}`);
    await page.getByText(ready, { exact: false }).first().waitFor({ timeout: 15_000 });
    const label = `${name} (${lang}, ${theme}, ${device})`;
    const htmlLang = await page.evaluate(() => document.documentElement.lang);
    if (htmlLang !== lang) fail(`<html lang> is "${htmlLang}" on ${label}`);
    // The admin's look (M12-B): the host's stylesheet, no inline styles, the product mark, a panel's 10 px corners (M16-A).
    const look = await page.evaluate(() => ({
      sheet: document.querySelector('link[rel="stylesheet"]')?.getAttribute("href") ?? null,
      inline: document.querySelectorAll("style, [style]").length,
      mark: document.querySelector(".brand .mark") !== null,
      radius: getComputedStyle(document.querySelector("main")).borderTopLeftRadius,
    }));
    if (!look.sheet?.includes("/auth/assets/pages.css") || look.inline > 0 || !look.mark || look.radius !== "10px") fail(`${label} doesn't have the admin's look: ${JSON.stringify(look)}`);
    await check?.(page);
    await quiet(page);
    await axeCheck(page, label);
    await cspCheck(page, label, errors);
    if (device === "phone" && (await page.evaluate(() => document.documentElement.scrollWidth > window.innerWidth))) fail(`${label} scrolls sideways`);
    const file = join(out, `host-${name}-${lang}-${theme}-${device}.png`);
    await page.screenshot({ path: file, fullPage: true });
    written.push(file);
    await context.close();
  };

  // The sign-in page for someone not signed in: the browser's language, light and dark.
  await shoot({ name: "signin", lang: "nb", theme: "light", path: "/auth/signin?return=%2Fadmin%2F", ready: "Logg inn" });
  await shoot({ name: "signin", lang: "en", theme: "dark", path: "/auth/signin?return=%2Fadmin%2F", ready: "Sign in" });
  await shoot({ name: "signin", lang: "en", theme: "light", device: "phone", path: "/auth/signin?return=%2Fadmin%2F", ready: "Sign in" });
  await shoot({ name: "signin", lang: "nb", theme: "dark", device: "phone", path: "/auth/signin?return=%2Fadmin%2F", ready: "Logg inn" });
  // M16-D: recovery (asking for a link) and the CLI's device page, signed in.
  await shoot({ name: "recover", lang: "en", theme: "light", path: "/auth/recover", ready: "Set up a new passkey" });
  await shoot({ name: "recover", lang: "nb", theme: "dark", device: "phone", path: "/auth/recover", ready: "Sett opp en ny passnøkkel" });
  await shoot({ name: "device", lang: "en", theme: "light", path: "/oauth/device", ready: "Sign in the Aronia CLI", state: storageState });
  await shoot({ name: "device", lang: "nb", theme: "dark", device: "phone", path: "/oauth/device", ready: "Logg inn i Aronia-CLI-en", state: storageState });

  // Ingrid invited in Norwegian: her invitation page is in Norwegian in an English browser (the invitation's language
  // wins), and so is the email.
  await caller(host, dev)("POST", "users", { email: "ingrid@example.com", name: "Ingrid Berg", roles: ["editor"], language: "nb" });
  let eml = null;
  for (let i = 0; i < 40 && !eml; i++) {
    for (const file of readdirSync(mailDir).filter((f) => f.endsWith(".eml")).sort().reverse()) {
      const text = readFileSync(join(mailDir, file), "utf8");
      if (/^To:.*ingrid@example\.com/im.test(text)) {
        eml = text;
        break;
      }
    }
    if (!eml) await new Promise((r) => setTimeout(r, 250));
  }
  if (!eml) fail(`no invitation email for ingrid@example.com in ${mailDir}`);
  const split = eml.indexOf("\r\n\r\n");
  const headers = Object.fromEntries(
    eml
      .slice(0, split)
      .split("\r\n")
      .map((line) => [line.slice(0, line.indexOf(":")).toLowerCase(), line.slice(line.indexOf(":") + 1).trim()]),
  );
  const body = eml.slice(split + 4);
  if (headers["content-language"] !== "nb") fail(`the invitation email's Content-Language is "${headers["content-language"]}", not nb`);
  if (!headers.subject?.startsWith("Du er invitert")) fail(`the invitation email's subject isn't Norwegian: ${headers.subject}`);
  const link = body.match(/https?:\/\/\S+\/auth\/invitation\?token=[A-Za-z0-9_-]+/)?.[0] ?? fail("no invitation link in the email");
  await shoot({ name: "invitation", lang: "nb", theme: "light", browserLang: "en", path: link.slice(link.indexOf("/auth/")), ready: "Registrer en passnøkkel" });
  await shoot({ name: "invitation", lang: "nb", theme: "dark", device: "phone", browserLang: "en", path: link.slice(link.indexOf("/auth/")), ready: "Registrer en passnøkkel" });
  ok("Ingrid's invitation page and email are in Norwegian, the language she was invited in");

  // The email as a page: its headers and its text as written (plain text, links made clickable).
  const escape = (text) => text.replace(/[&<>"]/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" })[c]);
  const html = `<!doctype html>
<html lang="nb"><head><meta charset="utf-8"><title>${escape(headers.subject)}</title>
<style>
body{font:15px/1.5 system-ui,sans-serif;margin:0;background:#f4f4f6;color:#1d1d20}
main{max-width:640px;margin:32px auto;background:#fff;border:1px solid #ddd;border-radius:8px;overflow:hidden}
dl{margin:0;padding:16px 24px;border-bottom:1px solid #ddd;display:grid;grid-template-columns:max-content 1fr;gap:4px 16px;font-size:14px}
dt{color:#555}dd{margin:0}
pre{margin:0;padding:24px;white-space:pre-wrap;word-break:break-word;font:inherit}
a{color:#2457c5}
</style></head><body><main>
<dl><dt>Til</dt><dd>${escape(headers.to ?? "")}</dd><dt>Emne</dt><dd>${escape(headers.subject)}</dd><dt>Språk</dt><dd>${escape(headers["content-language"])}</dd></dl>
<pre>${escape(body).replace(/https?:\/\/[^\s<]+/g, (url) => `<a href="${url}">${url}</a>`)}</pre>
</main></body></html>
`;
  const htmlFile = join(out, "host-invitation-email-nb.html");
  writeFileSync(htmlFile, html);
  const context = await browser.newContext({ viewport: { width: 760, height: 600 } });
  const page = await context.newPage();
  await page.goto(pathToFileURL(htmlFile).href);
  const emailShot = join(out, "host-invitation-email-nb.png");
  await page.screenshot({ path: emailShot, fullPage: true });
  await context.close();
  written.push(htmlFile, emailShot);

  // The step-up page for the signed-in person (no preference): the browser's language.
  await shoot({ name: "step-up", lang: "nb", theme: "light", path: "/auth/step-up?return=%2Fadmin%2F", ready: "Bekreft med passnøkkelen", state: storageState });
  await shoot({ name: "step-up", lang: "nb", theme: "dark", device: "phone", path: "/auth/step-up?return=%2Fadmin%2F", ready: "Bekreft med passnøkkelen", state: storageState });
  ok(`the sign-in, invitation and step-up pages have the admin's look and are axe and CSP clean in their languages; ${written.length} files in ${out}`);
  return written;
}

/** A PNG (RGB, no alpha) drawn by `pixel(x, y) → [r, g, b]`, encoded by hand (zlib for the image data). */
export function png(width, height, pixel) {
  const crcTable = Array.from({ length: 256 }, (_, n) => {
    let c = n;
    for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
    return c >>> 0;
  });
  const crc = (buf) => {
    let c = 0xffffffff;
    for (const b of buf) c = crcTable[(c ^ b) & 0xff] ^ (c >>> 8);
    return (c ^ 0xffffffff) >>> 0;
  };
  const chunk = (type, data) => {
    const len = Buffer.alloc(4);
    len.writeUInt32BE(data.length);
    const body = Buffer.concat([Buffer.from(type, "ascii"), data]);
    const sum = Buffer.alloc(4);
    sum.writeUInt32BE(crc(body));
    return Buffer.concat([len, body, sum]);
  };
  const header = Buffer.alloc(13);
  header.writeUInt32BE(width, 0);
  header.writeUInt32BE(height, 4);
  header[8] = 8;
  header[9] = 2;
  const raw = Buffer.alloc((width * 3 + 1) * height);
  for (let y = 0; y < height; y++) {
    raw[y * (width * 3 + 1)] = 0;
    for (let x = 0; x < width; x++) {
      const [r, g, b] = pixel(x, y);
      const at = y * (width * 3 + 1) + 1 + x * 3;
      // A Buffer keeps the low byte: a channel past 255 (green at a large hue) would wrap into a magenta band.
      raw[at] = channel(r);
      raw[at + 1] = channel(g);
      raw[at + 2] = channel(b);
    }
  }
  return Buffer.concat([Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), chunk("IHDR", header), chunk("IDAT", deflateSync(raw)), chunk("IEND", Buffer.alloc(0))]);
}

/** A colour channel as a byte: rounded and clamped to 0–255. */
function channel(value) {
  return Math.max(0, Math.min(255, Math.round(value)));
}

/** A 16-bit mono PCM WAV of `seconds` of a 440 Hz tone, sniffed as audio/wav. */
function wavBytes(seconds, sampleRate = 8000) {
  const samples = seconds * sampleRate;
  const dataSize = samples * 2;
  const bytes = Buffer.alloc(44 + dataSize);
  bytes.write("RIFF", 0, "ascii");
  bytes.writeUInt32LE(36 + dataSize, 4);
  bytes.write("WAVE", 8, "ascii");
  bytes.write("fmt ", 12, "ascii");
  bytes.writeUInt32LE(16, 16);
  bytes.writeUInt16LE(1, 20);
  bytes.writeUInt16LE(1, 22);
  bytes.writeUInt32LE(sampleRate, 24);
  bytes.writeUInt32LE(sampleRate * 2, 28);
  bytes.writeUInt16LE(2, 32);
  bytes.writeUInt16LE(16, 34);
  bytes.write("data", 36, "ascii");
  bytes.writeUInt32LE(dataSize, 40);
  for (let i = 0; i < samples; i++) bytes.writeInt16LE(Math.round(Math.sin((2 * Math.PI * 440 * i) / sampleRate) * 8000), 44 + i * 2);
  return bytes;
}

/** An AVI header and a little data: sniffed as video/x-msvideo, which no browser plays. */
function aviBytes(length = 4096) {
  const bytes = Buffer.alloc(length);
  bytes.write("RIFF", 0, "ascii");
  bytes.writeUInt32LE(length - 8, 4);
  bytes.write("AVI ", 8, "ascii");
  for (let i = 12; i < length; i++) bytes[i] = i % 251;
  return bytes;
}

/** Records about a second of moving colour on a canvas as WebM, in the page (Chromium plays WebM, not H.264). */
async function recordWebm(page) {
  const base64 = await page.evaluate(async () => {
    const canvas = document.createElement("canvas");
    canvas.width = 320;
    canvas.height = 180;
    const context = canvas.getContext("2d");
    if (!context) throw new Error("no 2d canvas context");
    let frame = 0;
    const draw = () => {
      context.fillStyle = `hsl(${(frame * 6) % 360} 70% 45%)`;
      context.fillRect(0, 0, canvas.width, canvas.height);
      context.fillStyle = "#ffffff";
      context.fillRect(20 + (frame % 160), 60, 60, 60);
      frame++;
    };
    draw();
    const timer = setInterval(draw, 33);
    const stream = canvas.captureStream(30);
    const mimeType = ["video/webm;codecs=vp8", "video/webm;codecs=vp9", "video/webm"].find((type) => MediaRecorder.isTypeSupported(type));
    if (!mimeType) {
      clearInterval(timer);
      throw new Error("MediaRecorder has no WebM type");
    }
    const recorder = new MediaRecorder(stream, { mimeType });
    const chunks = [];
    recorder.ondataavailable = (event) => {
      if (event.data.size > 0) chunks.push(event.data);
    };
    const stopped = new Promise((resolve) => {
      recorder.onstop = resolve;
    });
    recorder.start();
    await new Promise((resolve) => setTimeout(resolve, 1200));
    recorder.stop();
    await stopped;
    clearInterval(timer);
    const bytes = new Uint8Array(await new Blob(chunks, { type: "video/webm" }).arrayBuffer());
    let binary = "";
    const step = 0x8000;
    for (let i = 0; i < bytes.length; i += step) binary += String.fromCharCode(...bytes.subarray(i, i + step));
    return btoa(binary);
  });
  return Buffer.from(base64, "base64");
}

/** An orchard at dusk, roughly: a sky gradient, hills and a few trees (for the lead image and the upload). */
function orchard(width, height, hue = 0) {
  return png(width, height, (x, y) => {
    const t = y / height;
    const hill = height * (0.62 + 0.06 * Math.sin(x / 47 + hue) + 0.03 * Math.sin(x / 13));
    if (y > hill) return [34 + 20 * t, 92 + 30 * Math.sin(x / 90 + hue), 52];
    const tree = Math.abs(((x + hue * 40) % 120) - 60) < 14 && y > hill - 70 + 25 * Math.sin(x / 9);
    if (tree) return [28, 70, 40];
    return [Math.round(242 - 80 * t), Math.round(196 - 40 * t + 20 * hue), Math.round(140 + 90 * t)];
  });
}

async function upload(host, token, name, bytes, type = "image/png") {
  const form = new FormData();
  form.append("file", new Blob([bytes], { type }), name);
  const res = await fetch(`${host}/api/authoring/v1/uploads`, { method: "POST", headers: { Authorization: `Bearer ${token}` }, body: form });
  if (!res.ok) fail(`uploading ${name} answered ${res.status} ${await res.text()}`);
  return (await res.json()).blob;
}

/**
 * Articles live under the news page the site settings name: both made and published. (The settings' own menu is retired;
 * the site's menus are the built-in `menu` entries.)
 */
export async function newsroom({ host, dev }) {
  const asDev = caller(host, dev);
  const home = (await asDev("GET", "entries?type=landingPage&site=main&limit=1")).items[0]?.id ?? fail("no front page");
  const news = (await asDev("POST", "entries", { type: "newsPage", site: "main", parent: home, locale: "en", fields: { slug: "news", heading: "News", intro: "What's growing at the nursery." } })).entry.id;
  await asDev("POST", `entries/${news}/publish`, {});
  const settings = (await asDev("POST", "entries", { type: "siteSettings", site: "main", fields: { newsPage: news } })).entry.id;
  await asDev("POST", `entries/${settings}/publish`, {});
}

/**
 * The entry editor (M12-A) in the browser: an article with every kind the sample model has, edited as Ola (autosave of
 * a text field, a component added and moved, an image uploaded in place), a conflict between two of her browsers, a
 * conflict with Kari's change, Kari's lease taken over and Kari taking the article over, the problems panel, and the
 * screenshots into `out`, each page checked with axe and for CSP violations. Returns the paths written.
 */
export async function editorFlow({ browser, host, storageState, out, ola, kari, dev, work, about }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asOla = caller(host, ola);
  const asKari = caller(host, kari);
  const asDev = caller(host, dev);

  // An article with every kind the sample has: text, multi-line text, rich text, a date, an enum, a reference, a
  // reference list, an asset, components (a hero with a link, a quote) and an object; published, then a draft change,
  // and a Norwegian variant as a draft.
  await newsroom({ host, dev });
  const author = (await asDev("GET", "entries?type=author&limit=1")).items[0]?.id ?? fail("no author");
  const tag = (await asDev("GET", "entries?type=tag&limit=1")).items[0]?.id ?? fail("no tag");
  const blob = await upload(host, ola, "orchard.png", orchard(960, 540));
  const image = (await asOla("POST", "entries", { type: "image", locale: "en", fields: { blob: { sha256: blob.sha256, name: "orchard.png" }, alt: "An orchard at dusk" } })).entry.id;
  const article = (
    await asOla("POST", "entries", {
      type: "article",
      site: "main",
      locale: "en",
      fields: {
        slug: "winter-pruning",
        heading: "A guide to winter pruning",
        summary: "When and how to prune fruit trees while they rest.",
        body: md("Prune apple and pear trees between November and March, on a dry day.\n\nCut just above an outward-facing bud, at a slight angle.\n\nNever prune plums or cherries in winter."),
        publishedOn: "2026-12-14",
        kind: "guide",
        author,
        tags: [tag],
        hero: image,
        sections: [
          { type: "hero", fields: { headline: "Join a pruning course", text: "Two hours in the orchard with our head gardener.", callToAction: { kind: "internal", ref: about } } },
          { type: "quote", fields: { text: "The best time to prune is when the knife is sharp.", attribution: "An old gardener" } },
        ],
        seo: { title: "Winter pruning guide", description: "Prune fruit trees in winter, step by step.", noIndex: false },
      },
    })
  ).entry.id;
  await asOla("POST", `entries/${article}/publish`, {});
  await asOla("PATCH", `entries/${article}`, { locale: "en", set: { summary: "When and how to prune apple and pear trees while they rest." } });
  await asOla("POST", `entries/${article}/locales`, { locale: "nb", fields: { slug: "vinterbeskjaering", heading: "Slik beskjærer du frukttrær om vinteren", summary: "Når og hvordan du beskjærer epler og pærer." } });
  ok("seeded an article with every kind, published with a draft change and a Norwegian draft variant");

  const editorUrl = (id, locale = "en") => `${host}/admin/entries/${id}?locale=${locale}&mode=edit`;
  const open = async ({ lang = "en", theme = "light", device = "desktop" } = {}) => {
    const context = await browser.newContext({ ...VIEWPORTS[device], colorScheme: theme, locale: lang === "nb" ? "nb-NO" : "en-US", storageState });
    await watch(context);
    const page = await context.newPage();
    const errors = [];
    page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    return { context, page, errors };
  };
  const ready = async (page) => {
    await page.locator('[data-testid="entry-editor"]').waitFor({ timeout: 15_000 });
    await formReady(page);
    await quiet(page);
  };
  const saved = async (page, what) => {
    await page.locator('[data-testid="save-state"][data-state="saved"]').waitFor({ timeout: 15_000 }).catch(() => fail(`${what} wasn't saved`));
  };
  const check = async (page, errors, label) => {
    await page.waitForTimeout(200);
    await axeCheck(page, label);
    await cspCheck(page, label, errors);
  };
  // A dialog is shot in the viewport (a full-page shot scrolls the page under the modal's fixed backdrop).
  const shoot = async (page, name, locator, { fullPage = true } = {}) => {
    const file = join(out, `${name}.png`);
    if (locator) await locator.screenshot({ path: file });
    else await page.screenshot({ path: file, fullPage });
    written.push(file);
  };
  const read = async (id, locale = "en") => (await asDev("GET", `entries/${id}?locale=${locale}`)).fields;

  // 1. The editor in English, light: the many-kinds form.
  const a = await open();
  await a.page.goto(editorUrl(article));
  await ready(a.page);
  if ((await a.page.locator('[data-path="hero"] .thumb img').count()) === 0) await a.page.locator('[data-path="hero"] .thumb img').waitFor({ timeout: 15_000 });
  await check(a.page, a.errors, "editor (en, light, desktop)");
  await shoot(a.page, "editor-en-light-desktop");
  ok("the editor shows the article's form with every kind, its lead image's thumbnail, axe and CSP clean");

  // 2. Autosave of a text field: typed, written about a second later as a patch.
  const summary = a.page.locator('[data-path="summary"] textarea');
  await summary.fill("When and how to prune fruit trees in the dormant season.");
  await a.page.locator('[data-testid="save-state"][data-state="saving"]').waitFor({ timeout: 5_000 });
  await saved(a.page, "the summary");
  if ((await read(article)).summary !== "When and how to prune fruit trees in the dormant season.") fail("the autosaved summary isn't in the draft");
  ok("typing in a text field autosaved it as a patch");

  // 3. A component added and moved: a quote added at the end, moved up one place.
  await a.page.getByRole("button", { name: /^Add to / }).click();
  await a.page.getByRole("menuitem", { name: "Quote" }).click();
  const added = a.page.locator('[data-path="sections"] .item-card').last();
  await added.locator("textarea").first().fill("Prune for light and air.");
  await added.getByRole("button", { name: /up$/ }).click();
  await a.page.locator('[data-testid="announcer"]').filter({ hasText: /Moved .* to position 2 of 3/ }).waitFor({ timeout: 5_000 });
  await a.page.locator('[data-path="summary"] textarea').focus();
  await saved(a.page, "the new component");
  const sections = (await read(article)).sections;
  if (sections.length !== 3 || sections[1].type !== "quote" || sections[1].fields.text !== "Prune for light and air.") fail(`the sections aren't as edited: ${JSON.stringify(sections)}`);
  await a.page.locator('[data-path="sections"]').scrollIntoViewIfNeeded();
  await shoot(a.page, "components-en-light-desktop", a.page.locator('[data-path="sections"]'));
  ok("a component was added from the allowed types and moved up, written as list operations");

  // 4. An image uploaded in place: the asset entry made in the same layer, the reference set, its thumbnail shown.
  const file = join(work, "greenhouse.png");
  writeFileSync(file, orchard(800, 500, 1.3));
  await a.page.locator('[data-path="hero"] input[type=file]').setInputFiles(file);
  const uploaded = await Promise.race([
    a.page.locator('[data-path="hero"]').getByText("greenhouse.png", { exact: true }).first().waitFor({ timeout: 20_000 }).then(() => null),
    a.page.locator('[data-path="hero"] .field-local-error').first().waitFor({ timeout: 20_000 }).then(async () => await a.page.locator('[data-path="hero"] .field-local-error').first().textContent()),
  ]).catch((e) => `nothing happened (${e.message})`);
  if (uploaded !== null) {
    await a.page.screenshot({ path: join(work, "upload-failure.png"), fullPage: true });
    fail(`the upload didn't become the lead image: ${uploaded}; errors: ${a.errors.join(" | ")}`);
  }
  await a.page.locator('[data-path="summary"] textarea').focus();
  await saved(a.page, "the uploaded image");
  let hero = null;
  for (let i = 0; i < 40; i++) {
    hero = (await read(article)).hero;
    if (hero && hero.id !== image) break;
    await new Promise((r) => setTimeout(r, 250));
  }
  if (!hero || hero.id === image) fail(`the lead image didn't change to the uploaded one: ${JSON.stringify(hero)}`);
  await a.page.locator('[data-path="hero"] .thumb img').waitFor({ timeout: 15_000 });
  ok("an image uploaded in place became an asset entry and the lead image");

  // 5. The asset picker: the library of the field's asset types.
  await a.page.locator('[data-path="hero"]').getByRole("button", { name: "Choose from Media…" }).click();
  const picker = a.page.getByTestId("entry-picker");
  await picker.getByText("An orchard at dusk").waitFor({ timeout: 15_000 });
  await check(a.page, a.errors, "asset picker (en, light, desktop)");
  await shoot(a.page, "asset-picker-en-light-desktop", null, { fullPage: false });
  await a.page.keyboard.press("Escape");
  await picker.waitFor({ state: "detached", timeout: 5_000 });
  ok("the asset picker lists the library's images");

  // 6. A conflict between two of Ola's browsers: B saves the heading, then A (still on the old revision) changes it too.
  const b = await open();
  await b.page.goto(editorUrl(article));
  await ready(b.page);
  await b.page.locator('[data-path="heading"] input').fill("A guide to winter pruning, revised");
  await b.page.locator('[data-path="summary"] textarea').focus();
  await saved(b.page, "browser B's heading");
  await a.page.locator('[data-path="heading"] input').fill("Winter pruning, a guide");
  await a.page.locator('[data-path="summary"] textarea').focus();
  const conflictA = a.page.locator('[data-path="heading"] [data-testid="field-conflict"]');
  await conflictA.waitFor({ timeout: 15_000 });
  await conflictA.getByText("A guide to winter pruning, revised").waitFor({ timeout: 5_000 });
  await conflictA.getByRole("button", { name: "Keep mine" }).click();
  await a.page.locator('[data-path="summary"] textarea').focus();
  await saved(a.page, "the kept heading");
  if ((await read(article)).heading !== "Winter pruning, a guide") fail("Keep mine didn't write A's heading");
  await b.context.close();
  ok("two browsers changing one field: the second showed both values, and Keep mine wrote it");

  // 7. A conflict with Kari's change (the screenshot): Ola types while her save waits at the network, and Kari rewrites the summary.
  let releaseSummary = () => {};
  const summaryHeld = new Promise((resolve) => (releaseSummary = resolve));
  let holdingSummary = true;
  await a.page.route(`**/api/authoring/v1/entries/${article}*`, async (route) => {
    if (holdingSummary && route.request().method() === "PATCH") {
      holdingSummary = false;
      await summaryHeld;
    }
    await route.continue();
  });
  await a.page.locator('[data-path="summary"] textarea').fill("Ola's summary: prune while the trees rest.");
  await a.page.locator('[data-path="heading"] input').focus();
  await a.page.waitForFunction(() => document.querySelector('[data-testid="save-state"]')?.getAttribute("data-state") === "saving", null, { timeout: 5_000 });
  await asKari("PATCH", `entries/${article}`, { locale: "en", set: { summary: "Kari's summary: prune apples and pears from November to March." } });
  releaseSummary();
  const conflictSummary = a.page.locator('[data-path="summary"] [data-testid="field-conflict"]');
  await conflictSummary.waitFor({ timeout: 15_000 });
  await a.page.unroute(`**/api/authoring/v1/entries/${article}*`);
  await a.page.locator('[data-path="summary"]').scrollIntoViewIfNeeded();
  await check(a.page, a.errors, "conflict (en, light, desktop)");
  await shoot(a.page, "conflict-en-light-desktop", a.page.locator('[data-path="summary"]'));
  await conflictSummary.getByRole("button", { name: "Use theirs" }).click();
  await conflictSummary.waitFor({ state: "detached", timeout: 5_000 });
  ok("a field changed by Kari meanwhile showed both values; Take theirs kept hers");

  // 8. A problem on a field and the problems panel: the heading emptied (required to publish), then checked.
  await a.page.locator('[data-path="heading"] input').fill("");
  await a.page.locator('[data-path="summary"] textarea').focus();
  await saved(a.page, "the emptied heading");
  await a.page.locator('[data-path="heading"] .field-problem').waitFor({ timeout: 15_000 });
  // Check for problems is in the bar's "…" menu; it opens the drawer's Problems tab.
  await a.page.getByTestId("editor-more").click();
  await a.page.getByRole("menuitem", { name: "Check for problems" }).click();
  const panel = a.page.getByTestId("problems-panel");
  await panel.locator(".problem-item").first().waitFor({ timeout: 15_000 });
  await a.page.evaluate(() => window.scrollTo(0, 0));
  await check(a.page, a.errors, "problems (en, light, desktop)");
  await shoot(a.page, "problems-en-light-desktop");
  await panel.getByRole("button", { name: "Go to field" }).first().click();
  if ((await a.page.evaluate(() => document.activeElement?.closest("[data-path]")?.getAttribute("data-path"))) !== "heading") fail("Go to field didn't focus the heading");
  await a.page.locator('[data-path="heading"] input').fill("A guide to winter pruning");
  await a.page.locator('[data-path="summary"] textarea').focus();
  await saved(a.page, "the restored heading");
  ok("an emptied required field showed its problem; the problems panel listed it and went to the field");

  // 8a. Kari saves a field while Ola's batch is out (M12-A2): the batch is held at the network, Ola types the SEO title,
  // Kari saves the SEO title, then the batch goes through. Ola's title is a conflict, never written over hers.
  let releaseBatch = () => {};
  const held = new Promise((r) => (releaseBatch = r));
  let holding = true;
  await a.page.route(`**/api/authoring/v1/entries/${article}*`, async (route) => {
    if (holding && route.request().method() === "PATCH") {
      holding = false;
      await held;
    }
    await route.continue();
  });
  await a.page.locator('[data-path="heading"] input').fill("A guide to winter pruning, held");
  await a.page.locator('[data-path="summary"] textarea').focus();
  await a.page.waitForFunction(() => document.querySelector('[data-testid="save-state"]')?.getAttribute("data-state") === "saving", null, { timeout: 5_000 });
  await a.page.waitForTimeout(300);
  const seoTitle = a.page.locator('[data-path="seo.title"] input');
  await seoTitle.fill("Ola's title, typed while saving");
  await asKari("PATCH", `entries/${article}`, { locale: "en", set: { "seo.title": "Kari's title" } });
  releaseBatch();
  const conflictTitle = a.page.locator('[data-path="seo.title"] [data-testid="field-conflict"]');
  await conflictTitle.waitFor({ timeout: 15_000 }).catch(() => fail("Ola's title typed while a batch was out wasn't shown as a conflict with Kari's"));
  await conflictTitle.getByText("Kari's title").waitFor({ timeout: 5_000 });
  await a.page.waitForTimeout(1_500);
  const afterHeld = await read(article);
  if (afterHeld.seo.title !== "Kari's title") fail(`Kari's title was overwritten: ${afterHeld.seo.title}`);
  if (afterHeld.heading !== "A guide to winter pruning, held") fail("the held batch's heading wasn't saved");
  await a.page.unroute(`**/api/authoring/v1/entries/${article}*`);
  await a.page.locator('[data-path="seo.title"]').scrollIntoViewIfNeeded();
  await shoot(a.page, "conflict-while-saving-en-light-desktop", a.page.locator('[data-path="seo.title"]'));
  await conflictTitle.getByRole("button", { name: "Use theirs" }).click();
  await conflictTitle.waitFor({ state: "detached", timeout: 5_000 });
  if ((await seoTitle.inputValue()) !== "Kari's title") fail("Take theirs didn't show Kari's title");
  ok("a value typed while a batch was out, over Kari's save of the same field, became a conflict, not an overwrite");

  // 8b. The fact box, a single component: its title, a list of facts and a source, written by their paths.
  const patches = [];
  const onRequest = (request) => {
    if (request.method() === "PATCH" && request.url().includes(`/entries/${article}`)) patches.push(request.postDataJSON());
  };
  a.page.on("request", onRequest);
  await a.page.locator('[data-path="factBox"]').getByRole("button", { name: "Add Fact box" }).click();
  await a.page.locator('[data-path="factBox.title"] input').fill("Pruning at a glance");
  await a.page.locator('[data-path="summary"] textarea').focus();
  await saved(a.page, "the new fact box");
  await a.page.locator('[data-path="factBox.facts"]').getByRole("button", { name: "Add item" }).click();
  // The editor moves focus into the new item a moment later: typing before that would have it take the next field's text.
  await a.page.waitForFunction(() => [...document.querySelectorAll('[data-path="factBox.facts"] .item-card')].at(-1)?.contains(document.activeElement), null, { timeout: 5_000 });
  await a.page.locator('[data-path="factBox.facts"] .item-card').last().locator("input").first().fill("Apples and pears: November to March");
  await a.page.locator('[data-path="factBox.source.name"] input').fill("The head gardener");
  await a.page.locator('[data-path="factBox.title"] input').fill("Winter pruning at a glance");
  await a.page.locator('[data-path="summary"] textarea').focus();
  await saved(a.page, "the fact box's list and source");
  a.page.off("request", onRequest);
  const box = (await read(article)).factBox;
  if (box?.fields?.title !== "Winter pruning at a glance" || box.fields.facts?.[0]?.fields?.text !== "Apples and pears: November to March" || box.fields.source?.name !== "The head gardener")
    fail(`the fact box isn't as edited: ${JSON.stringify(box)}`);
  const later = patches.slice(1);
  const byPath = later.some((p) => (p.ops ?? []).some((o) => o.path === "factBox.facts")) && later.some((p) => p.set && "factBox.title" in p.set) && !later.some((p) => p.set && "factBox" in p.set);
  if (!byPath) fail(`the fact box's changes weren't written by their paths: ${JSON.stringify(patches)}`);
  await a.page.locator('[data-path="factBox"]').scrollIntoViewIfNeeded();
  await check(a.page, a.errors, "fact box (en, light, desktop)");
  await shoot(a.page, "single-component-en-light-desktop", a.page.locator('[data-path="factBox"]'));
  ok("a single component's title, list item and source were written as sets and list operations at their paths");

  // 8c. A refused change: Ola edits an article made in a changeset that is abandoned while the form is open. It is nowhere
  // else, so what he types next is refused for good: it stays in the form with what the core said, and nothing is lost or
  // retried on its own. (Where the entry is elsewhere too, the words go on there: m12b2Flow.)
  const changeset = (await asOla("POST", "changesets", { title: "Pruning tweaks" })).id;
  const tweak = (await asOla("POST", "entries", { type: "article", site: "main", locale: "en", changeset, fields: { slug: "pruning-tweaks", heading: "Pruning tweaks", publishedOn: "2026-12-14", kind: "guide", summary: "Small changes." } })).entry.id;
  const d = await open();
  await d.page.goto(`${editorUrl(tweak)}&changeset=${changeset}`);
  await ready(d.page);
  await d.page.locator('[data-path="summary"] textarea').fill("A summary in the changeset.");
  await d.page.locator('[data-path="heading"] input').focus();
  await saved(d.page, "the changeset's summary");
  await asOla("POST", `changesets/${changeset}/abandon`, {});
  await d.page.locator('[data-path="heading"] input').fill("Typed after the changeset closed");
  await d.page.locator('[data-path="summary"] textarea').focus();
  const unsaved = d.page.getByTestId("unsaved-changes");
  await unsaved.waitFor({ timeout: 15_000 }).catch(() => fail("a write refused for good wasn't shown"));
  await d.page.locator('[data-testid="save-state"][data-state="attention"]').waitFor({ timeout: 5_000 });
  if ((await d.page.locator('[data-path="heading"] input').inputValue()) !== "Typed after the changeset closed") fail("the refused value isn't in the form any more");
  await d.page.evaluate(() => window.scrollTo(0, 0));
  await check(d.page, d.errors, "refused (en, light, desktop)");
  await shoot(d.page, "refused-en-light-desktop", null, { fullPage: false });
  await unsaved.getByRole("button", { name: "Discard changes" }).click();
  await unsaved.waitFor({ state: "detached", timeout: 5_000 });
  await d.context.close();
  ok("a change the core refused for good stayed in the form with its reason; Discard dropped it");

  // 9. Someone else's lease: Kari has the about page open; Ola sees who, read-only, and takes over.
  await asKari("POST", `entries/${about}/leases`, { locale: "en" });
  const c = await open();
  await c.page.goto(editorUrl(about));
  await ready(c.page);
  const other = c.page.getByTestId("lease-other");
  await other.waitFor({ timeout: 15_000 });
  if (!(await c.page.locator('[data-path="heading"] input').evaluate((el) => el.readOnly))) fail("the form isn't read-only under Kari's lease");
  await check(c.page, c.errors, "lease (en, light, desktop)");
  await shoot(c.page, "lease-other-en-light-desktop");
  await other.getByRole("button", { name: "Take over" }).click();
  // Kari's last words are saved just after that: Ola's form waits for them, and has them before she can write.
  const arriving = c.page.getByTestId("lease-arriving");
  await arriving.waitFor({ timeout: 5_000 }).catch(() => fail("taking over doesn't say that Kari's last words are waited for"));
  const before = (await read(about)).summary ?? null;
  await asKari("PATCH", `entries/${about}`, { locale: "en", set: { summary: "Kari's last words." } });
  if (!(await c.page.locator('[data-path="heading"] input').evaluate((el) => el.readOnly))) fail("Ola could write before Kari's last words were there");
  await arriving.waitFor({ state: "detached", timeout: 10_000 }).catch(() => fail("the form went on waiting for Kari's last words"));
  if (await c.page.locator('[data-path="heading"] input').evaluate((el) => el.readOnly)) fail("taking over didn't make the form editable");
  if ((await c.page.locator('[data-path="summary"] :is(textarea, input)').first().inputValue({ timeout: 10_000 })) !== "Kari's last words.") fail("Kari's last words aren't in the form Ola writes in");
  await asOla("PATCH", `entries/${about}`, { locale: "en", ...(before === null ? { unset: ["summary"] } : { set: { summary: before } }) });
  // Once the takeover's last words are in and nothing is unsaved, the form gives the whole-part lease up and claims fields as they are edited.
  for (let i = 0; ; i++) {
    const lease = await asKari("POST", `entries/${about}/leases`, { locale: "en" });
    if (lease.held) {
      await asKari("POST", `entries/${about}/leases/release`, { locale: "en" });
      break;
    }
    if (i >= 100) fail("Ola's form never gave the whole-part lease up");
    await c.page.waitForTimeout(100);
  }
  // Leaving the page gives the lease up (closing the context doesn't), so the page isn't read-only in a later flow.
  await c.page.goto(`${host}/admin/settings`);
  await c.page.getByRole("heading", { level: 1 }).first().waitFor({ timeout: 15_000 });
  await c.context.close();
  ok("under Kari's lease the form was read-only with Take over; taking over made it editable and then claims fields");

  // 10. Kari takes the article over while Ola writes: Ola's form says so and turns read-only, but not under her words,
  // which stay and are saved when she takes it back.
  const writing = a.page.locator('[data-path="summary"] textarea');
  await writing.focus();
  await a.page.keyboard.press("Control+End");
  // Ola's edit claims the field, so Kari's whole-part takeover is aimed at her claim.
  await a.page.keyboard.type(" Ola's claim.", { delay: 15 });
  await saved(a.page, "Ola's edit before the takeover");
  await asKari("POST", `entries/${article}/leases`, { locale: "en", takeOver: true });
  await a.page.evaluate(() => document.dispatchEvent(new Event("visibilitychange")));
  const taken = a.page.getByTestId("lease-taken");
  await taken.waitFor({ timeout: 15_000 });
  if (!(await a.page.locator('[data-path="heading"] input').evaluate((el) => el.readOnly))) fail("the form isn't read-only after the takeover");
  await a.page.keyboard.type(" Written after the takeover.", { delay: 15 });
  if (!(await writing.inputValue()).endsWith(" Written after the takeover.")) fail("what Ola typed after the takeover isn't in the form");
  await taken.getByRole("button", { name: "Take back" }).click();
  await taken.waitFor({ state: "detached", timeout: 15_000 });
  await saved(a.page, "what Ola typed during the takeover");
  if (!(await read(article)).summary.endsWith(" Written after the takeover.")) fail("what Ola typed during the takeover wasn't saved when she took it back");
  await check(a.page, a.errors, "editor after taking back (en, light, desktop)");
  await a.context.close();
  ok("when Kari took the article over, Ola's form turned read-only until she took it back, and kept what she typed");

  // 11. Norwegian, dark; and at phone width.
  const nb = await open({ lang: "nb", theme: "dark" });
  await nb.page.goto(editorUrl(article));
  await ready(nb.page);
  await nb.page.getByText("Delt på tvers av språk").first().waitFor({ timeout: 15_000 });
  await check(nb.page, nb.errors, "editor (nb, dark, desktop)");
  await shoot(nb.page, "editor-nb-dark-desktop");
  await nb.context.close();
  const phone = await open({ device: "phone" });
  await phone.page.goto(editorUrl(article));
  await ready(phone.page);
  await check(phone.page, phone.errors, "editor (en, light, phone)");
  await shoot(phone.page, "editor-en-light-phone");
  await phone.context.close();
  ok(`the editor is axe and CSP clean in Norwegian (dark) and at phone width; ${written.length} screenshots in ${out}`);
  return Object.assign(written, { article });
}

/**
 * Issue #741: one real mouse click on a control in a field shared by all languages, on an entry open in a language
 * other than the default, must open it, at the button's centre and near its bottom edge. The short hint beside the
 * globe is in the field's head from the start (one line, over nothing), so nothing being pressed moves between press
 * and release. Checks the drawer's form (Choose…, and the Tags Add… below it) at a desktop's and a phone's width, and
 * write mode at both with and without a lead image, with a chip's Choose… and Done. Screenshots in
 * `out` (artifacts/admin-shots/first-click). Returns the paths written.
 */
export async function firstClickFlow({ browser, host, storageState, out, dev }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const blob = await upload(host, dev, "first-click.png", orchard(320, 180));
  const image = (
    await asDev("POST", "entries", {
      type: "image",
      locale: "en",
      fields: { blob: { sha256: blob.sha256, name: "first-click.png" }, alt: "A first-click picture" },
    })
  ).entry.id;
  const makeArticle = async (name, fields = {}, locale = "nb") =>
    (
      await asDev("POST", "entries", {
        type: "article",
        site: "main",
        locale,
        fields: { slug: `first-click-${name}-${randomUUID().slice(0, 8)}`, heading: "First click", publishedOn: "2026-12-14", body: md("One click."), ...fields },
      })
    ).entry.id;
  const entry = await makeArticle("plain");
  const entryWithImage = await makeArticle("image", { hero: image });
  const open = async ({ device = "desktop", viewport = null, write = false, id = entry, locale = "nb", changeset = null } = {}) => {
    const context = await browser.newContext({ ...VIEWPORTS[device], ...(viewport ? { viewport } : {}), locale: "en-US", storageState });
    await watch(context);
    const page = await context.newPage();
    const errors = [];
    page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    await page.goto(`${host}/admin/settings`);
    await quiet(page);
    if (write) await writeMode(context);
    await page.goto(`${host}/admin/entries/${id}?locale=${locale}&mode=edit${changeset ? `&changeset=${changeset}` : ""}`);
    await page.locator('[data-testid="entry-editor"]').waitFor({ timeout: 15_000 });
    if (!write) await openDrawer(page);
    await page.waitForTimeout(500);
    return { context, page, errors };
  };
  const shoot = async (page, name) => {
    const file = join(out, `${name}.png`);
    await page.screenshot({ path: file });
    written.push(file);
  };
  /** Presses and releases a real mouse on a box, at its centre or 4 px above its bottom edge, running `whileDown` between them. */
  const press = async (page, box, whileDown, where = "center") => {
    const at = { x: box.x + box.width / 2, y: where === "bottom" ? box.y + box.height - 4 : box.y + box.height / 2 };
    await page.mouse.move(at.x, at.y);
    await page.mouse.down();
    await page.waitForTimeout(60);
    const during = whileDown ? await whileDown() : undefined;
    await page.mouse.up();
    return during;
  };
  const moved = (a, b) => Math.abs(a.x - b.x) > 1 || Math.abs(a.y - b.y) > 1 || Math.abs(a.width - b.width) > 1 || Math.abs(a.height - b.height) > 1;
  /**
   * The shared mark in a field's head: whether its short words are on the head's line or the globe is alone (the words
   * then wrap under it, clipped), how tall the head is, and what text or control in the field the globe or the words
   * lie over.
   */
  const markState = (row) =>
    row.evaluate((el) => {
      const head = el.querySelector(":scope > .form-field-head");
      const mark = head?.querySelector(":scope > .field-shared");
      const text = mark?.querySelector(".field-shared-text");
      if (!mark || !text) return { missing: true };
      const box = mark.getBoundingClientRect();
      const words = text.getBoundingClientRect();
      const headBox = head.getBoundingClientRect();
      const shown = words.width > 0 && words.top < box.bottom - 1 && words.right <= box.right + 0.5;
      const painted = [mark.querySelector(".icon").getBoundingClientRect(), ...(shown ? [words] : [])];
      const hit = (r) => r.width > 0 && r.height > 0 && painted.some((p) => r.left < p.right && r.right > p.left && r.top < p.bottom && r.bottom > p.top);
      const overlaps = [];
      for (const node of el.querySelectorAll("*")) {
        if (mark.contains(node) || node.closest(".visually-hidden")) continue;
        const rects = node.matches("button, input, textarea, select, img") ? [node.getBoundingClientRect()] : [];
        for (const child of node.childNodes) {
          if (child.nodeType !== Node.TEXT_NODE || !child.textContent.trim()) continue;
          const range = document.createRange();
          range.selectNodeContents(child);
          rects.push(...range.getClientRects());
        }
        if (rects.some(hit)) overlaps.push(`${node.tagName}.${node.className}`);
      }
      return {
        text: text.textContent,
        shown,
        headHeight: headBox.height,
        withinHead: painted.every((p) => p.left >= headBox.left - 0.5 && p.right <= headBox.right + 0.5),
        overlaps,
      };
    });
  const checkMark = (state, label, words = true) => {
    if (state.missing) fail(`${label}: the shared field has no short hint beside the globe`);
    if (state.shown !== words) fail(`${label}: the shared field should show ${words ? "the short hint beside the globe" : "the globe alone"}`);
    if (state.text !== "Shared across languages") fail(`${label}: the shared field's short hint says ${JSON.stringify(state.text)}`);
    if (!state.withinHead || state.headHeight > 30) {
      fail(`${label}: the shared field's head wrapped or the mark overflowed it (head ${state.headHeight} px, within ${state.withinHead})`);
    }
    if (state.overlaps.length > 0) fail(`${label}: the shared mark lies over ${state.overlaps.join(", ")}`);
  };
  /**
   * One real click on a control inside a shared field, holding that the head is one line with the mark over nothing
   * (with its short words, unless `words` says the globe is alone), the pressed control doesn't move, and the picker
   * opens.
   */
  const clickShared = async (page, row, name, label, where = "center", words = true) => {
    const control = row.getByRole("button", { name });
    await control.scrollIntoViewIfNeeded();
    await page.waitForTimeout(200);
    const before = await control.boundingBox();
    if (before === null) fail(`${label}: no "${name}" button in the shared field`);
    const markBefore = await markState(row);
    checkMark(markBefore, `${label} before pressing "${name}"`, words);
    const during = await press(
      page,
      before,
      async () => ({ control: await control.boundingBox(), mark: await markState(row) }),
      where,
    );
    checkMark(during.mark, `${label} while pressing "${name}" at its ${where}`, words);
    if (Math.abs(during.mark.headHeight - markBefore.headHeight) > 0.5) {
      fail(`${label}: the field's head changed height on focus (${markBefore.headHeight} -> ${during.mark.headHeight})`);
    }
    if (during.control === null || moved(before, during.control)) {
      fail(`${label}: "${name}" moved between press and release at its ${where} (${JSON.stringify(before)} -> ${JSON.stringify(during.control)})`);
    }
    await page.locator('[data-testid="entry-picker"]').waitFor({ timeout: 2_000 }).catch(() => fail(`${label}: one mouse click on "${name}" at its ${where} didn't open the picker`));
    await page.getByRole("button", { name: "Cancel" }).click();
    await page.waitForTimeout(200);
  };

  // The drawer on a desktop: Choose…, the Tags Add… below it and the hero's library, at each button's centre and bottom edge.
  {
    const { context, page, errors } = await open();
    const author = page.locator('[data-path="author"]');
    for (const where of ["center", "bottom"]) {
      await clickShared(page, author, "Choose…", "desktop", where);
    }
    await shoot(page, "first-click-choose");
    for (const where of ["center", "bottom"]) {
      await clickShared(page, page.locator('[data-path="tags"]'), "Add…", "desktop", where);
    }
    await shoot(page, "first-click-add");
    // The rich-text field below the shared hero field stays where it is when the hero field takes focus: the gap
    // between their rows (their tops move together with the inspector's scroll, so the difference is the layout).
    const rowGap = () => page.evaluate(() => document.querySelector('[data-path="body"]').getBoundingClientRect().top - document.querySelector('[data-path="hero"]').getBoundingClientRect().top);
    const rowGapBefore = await rowGap();
    await clickShared(page, page.locator('[data-path="hero"]'), "Choose from Media…", "desktop hero");
    const rowGapAfter = await rowGap();
    if (Math.abs(rowGapBefore - rowGapAfter) > 1) {
      fail(`desktop: the rich-text field below the shared field moved when it took focus (${rowGapBefore} -> ${rowGapAfter})`);
    }
    await cspCheck(page, "the first click in a shared field (desktop)", errors);
    await context.close();
    ok("desktop: Choose…, the Tags Add… below it and the hero's library open on one mouse click at the centre and at the bottom edge; nothing moves and the hint lies over nothing");
  }

  // Phone width: the short hint stays on the head's one line.
  {
    const { context, page, errors } = await open({ device: "phone" });
    const author = page.locator('[data-path="author"]');
    for (const where of ["center", "bottom"]) {
      await clickShared(page, author, "Choose…", "phone", where);
    }
    await shoot(page, "first-click-choose-phone");
    await cspCheck(page, "the first click in a shared field (phone)", errors);
    await context.close();
    ok("phone: the short hint stays in a one-line head without overlapping anything, and one click on Choose… opens the picker at the centre and bottom edge");
  }

  // Write mode, on a desktop and a phone: the shared hero place without a picture and with one, then a chip's Choose…
  // and Done. In the empty picture place the globe is alone, since the box's own name is centred beside it.
  for (const [device, name, id] of ["desktop", "phone"].flatMap((d) => [[d, "without a picture", entry], [d, "with a picture", entryWithImage]])) {
    const { context, page, errors } = await open({ device, write: true, id });
    const at = `write mode ${name} (${device})`;
    await page.locator('[data-testid="write-document"]').waitFor({ timeout: 15_000 });
    await page.waitForTimeout(500);
    const hero = page.locator('[data-path="hero"]');
    for (const where of ["center", "bottom"]) {
      await clickShared(page, hero, "Choose from Media…", at, where, id !== entry);
    }
    await shoot(page, `first-click-write-${name.split(" ")[0]}${device === "phone" ? "-phone" : ""}`);
    await page.getByTestId("write-chip-author").click();
    const popover = page.getByTestId("write-chip-popover");
    await popover.waitFor({ timeout: 5_000 });
    await page.waitForTimeout(200);
    const chipField = popover.locator(".form-field").first();
    await clickShared(page, chipField, "Choose…", `${at} chip`);
    const done = popover.getByRole("button", { name: "Done" });
    const doneBefore = await done.boundingBox();
    if (doneBefore === null) fail("write mode: no Done button in the Author chip's popover");
    const during = await press(page, doneBefore, async () => ({ control: await done.boundingBox(), mark: await markState(chipField) }));
    checkMark(during.mark, `${at} while pressing Done`);
    if (during.control === null || moved(doneBefore, during.control)) fail(`${at}: a chip's Done moved between press and release`);
    await page.waitForTimeout(300);
    if ((await page.getByTestId("write-chip-popover").count()) !== 0) fail(`${at}: one mouse click on a chip's Done didn't close its popover`);
    await cspCheck(page, `the first click in a shared field (${at})`, errors);
    await context.close();
    ok(`${at}: the head stays one line with the mark over nothing, and one mouse click at the centre and bottom edge of the library button and on a chip's Choose… and Done works`);
  }

  // The empty picture place changed in a changeset: its badge and the globe share the corner, over no part of the box.
  {
    const changeset = (await asDev("POST", "changesets", { title: "Winter pictures" })).id;
    // Published, since the badge says what differs from the published version, and in English, where the articles'
    // page is published. The globe never has words there, as the cases above hold for this place in Norwegian.
    const published = await makeArticle("published", { hero: image }, "en");
    await asDev("POST", `entries/${image}/publish`, {});
    await asDev("POST", `entries/${published}/publish`, {});
    await asDev("PATCH", `entries/${published}`, { changeset, locale: "en", set: { hero: null } });
    const { context, page, errors } = await open({ write: true, id: published, locale: "en", changeset });
    const at = "write mode, the picture taken away in a changeset";
    const hero = page.locator('[data-path="hero"]');
    await hero.locator('[data-testid="field-changed"]').waitFor({ timeout: 5_000 }).catch(() => fail(`${at}: the field has no "changed in" badge`));
    const under = await hero.evaluate((el) => {
      const head = el.querySelector(":scope > .form-field-head").getBoundingClientRect();
      const hit = (r) => r.width > 0 && r.left < head.right && r.right > head.left && r.top < head.bottom && r.bottom > head.top;
      const found = [];
      const walker = document.createTreeWalker(el.querySelector(".asset-editor-empty"), NodeFilter.SHOW_TEXT);
      while (walker.nextNode()) {
        const node = walker.currentNode;
        if (!node.textContent.trim() || node.parentElement.closest(".visually-hidden")) continue;
        const range = document.createRange();
        range.selectNodeContents(node);
        if ([...range.getClientRects()].some(hit)) found.push(node.textContent);
      }
      return found;
    });
    if (under.length > 0) fail(`${at}: the badge and the globe lie over ${under.join(", ")}`);
    await shoot(page, "first-click-write-changeset");
    await cspCheck(page, at, errors);
    await context.close();
    ok(`${at}: the badge and the globe lie over nothing in the box`);
  }

  // Issue #757: the rich text's Markdown hint and the slug's error take their room before focus changes, so a control
  // below either stays where it is while it is pressed.
  const after = (page, path) =>
    page.evaluateHandle((path) => {
      const field = document.querySelector(`[data-path="${path}"]`);
      return [...document.querySelectorAll(".editor-form button, .editor-form input, .editor-form textarea")].find(
        (el) => !field.contains(el) && field.compareDocumentPosition(el) & Node.DOCUMENT_POSITION_FOLLOWING && el.offsetParent !== null,
      );
    }, path);
  for (const [name, viewport, write] of [
    ["desktop", null, false],
    ["320 px", { width: 320, height: 800 }, false],
    ["write mode", null, true],
  ]) {
    const { context, page, errors } = await open({ viewport, write, locale: "nb" });
    const body = page.locator('[data-path="body"] .ProseMirror');
    await body.waitFor({ timeout: 15_000 });
    const hint = page.locator('[data-path="body"] .rt-hint');
    const hintShown = () => hint.evaluate((el) => getComputedStyle(el).opacity !== "0" && el.getBoundingClientRect().height > 1);
    if (!write) {
      await body.click();
      if (!(await hintShown())) fail(`${name}: the rich text's hint doesn't show while it has focus`);
      await shoot(page, `first-click-hint-focused-${name.replace(" ", "")}`);
      const tags = page.locator('[data-path="tags"]').getByRole("button", { name: "Add…" });
      await tags.scrollIntoViewIfNeeded();
      await page.waitForTimeout(200);
      const before = await tags.boundingBox();
      await shoot(page, `first-click-hint-up-${name.replace(" ", "")}`);
      const during = await press(page, before, async () => {
        await shoot(page, `first-click-hint-pressed-${name.replace(" ", "")}`);
        return tags.boundingBox();
      });
      if (during === null || moved(before, during)) fail(`${name}: "Add…" below the rich text moved between press and release (${JSON.stringify(before)} -> ${JSON.stringify(during)})`);
      await page.locator('[data-testid="entry-picker"]').waitFor({ timeout: 2_000 }).catch(() => fail(`${name}: one click on "Add…" below the focused rich text didn't open the picker`));
      await page.getByRole("button", { name: "Cancel" }).click();
    } else {
      // Write mode: the document is as tall with the caret in the text as without it.
      const height = () => page.getByTestId("write-document").evaluate((el) => el.getBoundingClientRect().height);
      await page.locator('[data-testid="write-document"] textarea').first().click();
      const blurred = await height();
      await body.click();
      const focused = await height();
      if (Math.abs(blurred - focused) > 1) fail(`${name}: the document changed height when the text took focus (${blurred} -> ${focused})`);
      if (!(await hintShown())) fail(`${name}: the rich text's hint doesn't show while it has focus`);
    }

    // The slug: `my-page-` is no mistake while it is being typed, and is one once the field is left.
    if (!write) {
      const slug = page.locator('[data-path="slug"] .slug-input');
      const error = page.locator('[data-path="slug"]').getByRole("alert");
      await slug.scrollIntoViewIfNeeded();
      await slug.fill("first-click-page-");
      await page.waitForTimeout(200);
      if ((await error.count()) !== 0) fail(`${name}: the slug is marked while it is still being typed`);
      const control = await after(page, "slug");
      const place = () => control.evaluate((el) => {
        const r = el.getBoundingClientRect();
        const slug = document.querySelector('[data-path="slug"]').getBoundingClientRect();
        return { x: r.x, y: r.y - slug.y, width: r.width, height: r.height };
      });
      const before = await place();
      await shoot(page, `first-click-slug-typing-${name.replace(" ", "")}`);
      const during = await press(page, await control.asElement().boundingBox(), async () => {
        await shoot(page, `first-click-slug-pressed-${name.replace(" ", "")}`);
        return place();
      });
      if (moved(before, during)) fail(`${name}: the control below the slug moved between press and release (${JSON.stringify(before)} -> ${JSON.stringify(during)})`);
      await error.waitFor({ timeout: 2_000 }).catch(() => fail(`${name}: leaving an invalid slug didn't say what is wrong`));
      if (!(await error.isVisible())) fail(`${name}: the slug's error isn't visible`);
      await error.scrollIntoViewIfNeeded();
      await shoot(page, `first-click-slug-${name.replace(" ", "")}`);
    }
    await cspCheck(page, `the rich-text hint and slug error (${name})`, errors);
    await context.close();
    ok(`${name}: focus changes no height below the rich text or the slug`);
  }

  return written;
}

/**
 * M12-B in the entry editor: Add locale from the locale switcher, translation mode and Copy, the history with a diff
 * between two versions and Restore, Discard, a conflict marker resolved, working in a changeset from the bar, and the
 * picker's Create new while working there. Each step checks the stored result over the API, axe and CSP; screenshots in
 * `out` (artifacts/admin-shots/m12-b). Returns the paths written.
 */
export async function m12bFlow({ browser, host, storageState, out, ola, kari, dev, article, about, previewSite }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asOla = caller(host, ola);
  const asKari = caller(host, kari);
  const asDev = caller(host, dev);
  const editorUrl = (id, locale = "en", changeset = null) => `${host}/admin/entries/${id}?locale=${locale}&mode=edit${changeset ? `&changeset=${changeset}` : ""}`;
  const read = async (id, locale = "en", changeset = null) => (await asDev("GET", `entries/${id}?locale=${locale}${changeset ? `&changeset=${changeset}` : ""}`)).fields;
  const open = async ({ lang = "en", theme = "light", device = "desktop" } = {}) => {
    const context = await browser.newContext({ ...VIEWPORTS[device], colorScheme: theme, locale: lang === "nb" ? "nb-NO" : "en-US", storageState });
    await watch(context);
    const page = await context.newPage();
    const errors = [];
    // Where each console error came from, for the one step that lets the preview's own through.
    const logged = [];
    page.on("console", (m) => m.type() === "error" && (errors.push(m.text()), logged.push({ text: m.text(), url: m.location().url })));
    page.on("pageerror", (e) => errors.push(String(e)));
    return { context, page, errors, logged, refreshes: serverCalls(page) };
  };
  const ready = async (page) => {
    await page.locator('[data-testid="entry-editor"]').waitFor({ timeout: 15_000 });
    await formReady(page);
    await quiet(page);
  };
  const saved = async (page, what) => {
    await page.locator('[data-testid="save-state"][data-state="saved"]').waitFor({ timeout: 15_000 }).catch(() => fail(`${what} wasn't saved`));
  };
  const check = async (page, errors, label) => {
    await page.waitForTimeout(250);
    await axeCheck(page, label);
    await cspCheck(page, label, errors);
  };
  const shoot = async (page, name, { fullPage = false } = {}) => {
    const file = join(out, `${name}.png`);
    await page.screenshot({ path: file, fullPage });
    written.push(file);
  };
  const until = async (what, test) => {
    for (let i = 0; i < 60; i++) {
      if (await test()) return;
      await new Promise((r) => setTimeout(r, 250));
    }
    fail(what);
  };

  // 1. The locale switcher on the about page (English only): Norwegian is missing; Add locale copies English in.
  const a = await open();
  await a.page.goto(editorUrl(about));
  await ready(a.page);
  await a.page.getByTestId("locale-switcher").click();
  const localeMenu = a.page.getByRole("menu");
  await localeMenu.getByRole("menuitem", { name: /Add Norwegian/ }).waitFor({ timeout: 10_000 });
  await check(a.page, a.errors, "locale switcher (en, light, desktop)");
  await shoot(a.page, "locales-switcher-en-light-desktop");
  await localeMenu.getByRole("menuitem", { name: /Add Norwegian/ }).click();
  const addDialog = a.page.getByTestId("add-locale");
  await addDialog.waitFor({ timeout: 5_000 });
  await check(a.page, a.errors, "add locale (en, light, desktop)");
  await shoot(a.page, "locales-add-en-light-desktop");
  const before = { aborted: a.refreshes.aborted(), logged: a.logged.length };
  const previewFrame = await a.page.locator('[data-testid="preview-frame"]').elementHandle();
  const previewSrc = await previewFrame.getAttribute("src");
  await addDialog.getByRole("button", { name: /^Add Norwegian/ }).click();
  await a.page.waitForURL(/locale=nb/, { timeout: 15_000 });
  await ready(a.page);
  await until("the preview frame didn't go away or move after adding the locale", async () => {
    const connected = await previewFrame.evaluate((el) => el.isConnected).catch(() => false);
    return !connected || (await previewFrame.getAttribute("src").catch(() => null)) !== previewSrc;
  });
  await a.refreshes.settled("the preview after adding the locale");
  const english = await read(about, "en");
  await until("the Norwegian variant didn't start as a copy of English", async () => (await read(about, "nb").catch(() => ({}))).heading === english.heading);
  if ((await a.page.locator('[data-path="heading"] input').inputValue()) !== english.heading) fail("the editor didn't open the new Norwegian variant");
  // Add locale takes the pane away from the variant it showed. A frame still reading then has its call cut off and logs a
  // failed fetch, which says nothing about the page: only that console error, only from the preview site's scripts, and
  // only when a call was cut off by this step, is left out.
  if (a.refreshes.aborted() > before.aborted)
    for (const { text, url } of a.logged.slice(before.logged))
      if (text.startsWith("TypeError: Failed to fetch") && url.startsWith(`${new URL(previewSite).origin}/`)) a.errors.splice(a.errors.indexOf(text), 1);
  await cspCheck(a.page, "the added locale (en, light, desktop)", a.errors);
  ok("the locale switcher listed Norwegian as missing; Add locale copied English into a Norwegian draft and opened it");

  // 2. Translation mode (Norwegian UI, light): the English form with Norwegian beside each localized field; then the
  // Norwegian form with English beside, and Copy writes English's summary as a patch.
  const tr = await open({ lang: "nb" });
  await tr.page.goto(editorUrl(article));
  await ready(tr.page);
  await tr.page.getByTestId("editor-mode-translate").click();
  const asideSummary = tr.page.locator('[data-testid="translation-aside"][data-path="summary"]');
  await asideSummary.waitFor({ timeout: 10_000 });
  if ((await asideSummary.getAttribute("lang")) !== "nb") fail("the English form's translation mode doesn't show Norwegian beside it");
  if ((await tr.page.locator('[data-testid="translation-aside"][data-path="publishedOn"]').count()) !== 0) fail("a field shared by every language is repeated in translation mode");
  if ((await tr.page.locator('[data-testid="translation-aside"][data-path*="headline"]').count()) === 0) fail("translation mode doesn't show nested component fields");
  await quiet(tr.page);
  await check(tr.page, tr.errors, "translation mode (nb, light, desktop)");
  await shoot(tr.page, "translation-nb-light-desktop", { fullPage: true });
  await tr.refreshes.settled("the article's preview before leaving it");
  await tr.page.goto(editorUrl(article, "nb").replace("mode=edit", "mode=translate"));
  await ready(tr.page);
  const enAside = tr.page.locator('[data-testid="translation-aside"][data-path="summary"]');
  await enAside.waitFor({ timeout: 10_000 });
  if ((await enAside.getAttribute("lang")) !== "en") fail("the Norwegian form's translation mode doesn't show English (the site's default) beside it");
  const enSummary = (await read(article, "en")).summary;
  await enAside.getByRole("button", { name: /Kopier/ }).click();
  await saved(tr.page, "the copied summary");
  await until("Copy didn't write English's summary into the Norwegian draft", async () => (await read(article, "nb")).summary === enSummary);
  await tr.context.close();
  ok("translation mode showed the other locale beside localized fields only (nested ones too); Copy wrote a patch");

  // 3. History: versions and saved drafts with who and why, a diff between two versions with rich text rendered.
  // A shared field differs too, so that the version is of both the text and the shared fields.
  const sharedWas = (await read(article)).publishedOn;
  await asOla("PATCH", `entries/${article}`, { locale: "en", target: "shared", set: { publishedOn: "2027-02-14" } });
  await asOla("POST", `entries/${article}/checkpoints`, { locale: "en", target: "shared", note: "Before the spring rewrite" });
  const h = await open();
  await h.page.goto(editorUrl(article));
  await ready(h.page);
  await openDrawer(h.page, "history");
  const drawer = h.page.getByTestId("history");
  const versions = drawer.getByTestId("history-versions");
  await versions.locator("li").first().waitFor({ timeout: 15_000 });
  await drawer.getByText("Ola Nordmann").first().waitFor({ timeout: 5_000 });
  const oldest = versions.locator('li[data-kind="published"]').last();
  const together = await asDev("GET", `entries/${article}/versions?locale=en&together=true&limit=100`);
  const rows = await versions.locator("li[data-kind]").count();
  if (rows !== Math.min(20, together.items.length)) fail(`the history has ${rows} rows for ${together.items.length} saves and publishes`);
  if (new Set(together.items.filter((v) => v.kind === "published").map((v) => v.createdAt)).size !== together.items.filter((v) => v.kind === "published").length) fail("a publish is in the history more than once");
  await oldest.getByText(/^(Initial version|Changed )/).waitFor({ timeout: 5_000 }).catch(() => fail("a row of the history doesn't say what changed"));
  await oldest.getByTestId("history-pick").click();
  await h.page.getByTestId("version-stage").waitFor({ timeout: 15_000 });
  await h.page.getByTestId("version-note").getByText("Published").waitFor({ timeout: 5_000 });
  await h.page.getByTestId("version-bring-back").and(h.page.locator(":enabled")).waitFor({ timeout: 15_000 });
  const differs = oldest.getByTestId("history-differs");
  await differs.getByTestId("history-bring-back").first().waitFor({ timeout: 15_000 });
  await check(h.page, h.errors, "an earlier version (en, light, desktop)");
  await shoot(h.page, "earlier-version-en-light-desktop");
  ok("the history listed versions with names, and showed the first one on the stage with what differs from the draft");

  // 4. Bring back the published English version: one field with Undo, then all of it; the draft has its values and the form re-reads.
  const published = await asDev("GET", `entries/${article}/versions?limit=100`);
  const first = published.items.filter((v) => v.kind === "published" && v.locale === "en").at(-1) ?? fail("no published English version");
  const wanted = (await asDev("GET", `entries/${article}/versions/${first.id}`)).fields.summary;
  // One field first, undone, and then all of it.
  const draftSummary = (await read(article)).summary;
  if (draftSummary === wanted) fail("the draft's summary is the published version's already, so bringing it back shows nothing");
  await differs.getByRole("button", { name: "Restore Summary" }).click();
  await until("the summary alone wasn't brought back", async () => (await read(article)).summary === wanted);
  await h.page.getByRole("button", { name: "Undo", exact: true }).click();
  await until("undoing didn't put the draft's summary back", async () => (await read(article)).summary === draftSummary);
  await h.page.getByTestId("version-bring-back").and(h.page.locator(":enabled")).click();
  // The text and the shared fields differ, and the shared ones change Norwegian too: which, is asked. Both come back in one write.
  const parts = h.page.getByTestId("bring-back-dialog");
  await parts.getByText(/this also affects Norwegian/).waitFor({ timeout: 10_000 }).catch(() => fail("bringing back the shared fields doesn't say that Norwegian changes too"));
  await check(h.page, h.errors, "which parts to bring back (en, light, desktop)");
  await shoot(h.page, "bring-back-parts-en-light-desktop");
  const revision = (await asDev("GET", `entries/${article}?locale=en`)).sys.revision;
  await parts.getByTestId("bring-back-confirm").click();
  await until("the version's text and shared fields aren't both in the draft", async () => {
    const now = await read(article);
    return now.summary === wanted && now.publishedOn === sharedWas;
  });
  if ((await asDev("GET", `entries/${article}?locale=en`)).sys.revision !== revision + 1) fail("the text and the shared fields weren't brought back in one write");
  await h.page.getByTestId("version-stage").waitFor({ state: "detached", timeout: 15_000 });
  await h.page.frameLocator('[data-testid="preview-frame"]').getByText(wanted).first().waitFor({ timeout: 15_000 }).catch(() => fail("the page doesn't show what was brought back"));
  await shoot(h.page, "brought-back-en-light-desktop");
  await openDrawer(h.page);
  await until("the form didn't re-read after restoring", async () => (await h.page.locator('[data-path="summary"] textarea').inputValue()) === wanted);
  await h.context.close();
  ok("Bring back wrote one field into the draft, Undo put it back, and then the whole version came back; the form re-read it");

  // 5. Discard the about page's English draft: the dry run lists what goes; then the form shows what is published.
  await a.refreshes.settled("the about page's preview before opening it again");
  await a.page.goto(editorUrl(about));
  await ready(a.page);
  const aboutSummary = a.page.locator('[data-path="summary"] :is(textarea, input)');
  await aboutSummary.fill("A summary nobody wants.");
  await a.page.locator('[data-path="heading"] input').focus();
  await saved(a.page, "the about page's summary");
  await a.page.getByTestId("editor-more").click();
  await a.page.getByRole("menuitem", { name: "Discard edits…" }).click();
  const discard = a.page.getByTestId("discard-dialog");
  await discard.getByTestId("discard-parts").waitFor({ timeout: 15_000 });
  await check(a.page, a.errors, "discard (en, light, desktop)");
  await shoot(a.page, "discard-en-light-desktop");
  await discard.getByRole("button", { name: "Discard" }).click();
  await discard.waitFor({ state: "detached", timeout: 15_000 });
  await ready(a.page);
  const publishedAbout = "Who we are and what we grow.";
  await until("Discard didn't bring back the published summary", async () => (await read(about)).summary === publishedAbout);
  await until("the form doesn't show the published summary after Discard", async () => (await aboutSummary.inputValue()) === publishedAbout);
  if ((await read(about, "nb")).heading !== english.heading) fail("discarding English touched the Norwegian draft");
  await a.context.close();
  ok("Discard listed what would be lost, honoured the confirmation, and the form re-read the draft");

  // 6. A conflict marker: Ola's changeset changes the summary; Kari publishes another summary meanwhile. The changeset's
  // form shows base, published and this draft on the field; Take theirs resolves it.
  const markerSet = (await asOla("POST", "changesets", { title: "Summary rewrite" })).id;
  await asOla("PATCH", `entries/${article}`, { changeset: markerSet, locale: "en", set: { summary: "The changeset's summary." } });
  await asKari("PATCH", `entries/${article}`, { locale: "en", set: { summary: "Kari's published summary." } });
  await asDev("POST", `entries/${article}/publish`, { locales: ["en"] });
  const m = await open();
  await m.page.goto(editorUrl(article, "en", markerSet));
  await ready(m.page);
  const marker = m.page.locator('[data-path="summary"] [data-testid="field-marker"]');
  await marker.waitFor({ timeout: 15_000 }).catch(() => fail("no conflict marker on the summary after Kari's publish"));
  await marker.getByText("Kari's published summary.").waitFor({ timeout: 5_000 });
  await m.page.locator('[data-path="summary"]').scrollIntoViewIfNeeded();
  await check(m.page, m.errors, "conflict marker (en, light, desktop)");
  const markerShot = join(out, "marker-en-light-desktop.png");
  await m.page.locator('[data-path="summary"]').screenshot({ path: markerShot });
  written.push(markerShot);
  await marker.getByRole("button", { name: "Use published" }).click();
  await marker.waitFor({ state: "detached", timeout: 15_000 });
  await until("the resolved summary isn't the published one", async () => (await read(article, "en", markerSet)).summary === "Kari's published summary.");
  const conflicts = (await asDev("GET", `entries/${article}?locale=en&changeset=${markerSet}`)).sys.conflicts ?? [];
  if (conflicts.length !== 0) fail(`the marker is still there: ${JSON.stringify(conflicts)}`);
  await m.context.close();
  await asOla("POST", `changesets/${markerSet}/abandon`, {});
  ok("a conflict marker showed base, published and this draft on its field, and Take theirs resolved it");

  // 7. Working in a changeset from the bar: the switch open, a new changeset, the frame; the editor follows it.
  const w = await open();
  await w.page.goto(`${host}/admin/assets`);
  await quiet(w.page);
  await w.page.getByTestId("working-in").click();
  const workMenu = w.page.getByRole("menu");
  await workMenu.getByRole("menuitemradio").filter({ hasText: "Team page update" }).waitFor({ timeout: 10_000 }).catch(async () => fail(`the working-in switch doesn't list Kari's open changeset: ${await workMenu.innerText().catch((e) => e.message)}`));
  await check(w.page, w.errors, "working-in switch (en, light, desktop)");
  await shoot(w.page, "working-in-switch-en-light-desktop");
  await workMenu.getByRole("menuitem", { name: "New request…" }).click();
  const create = w.page.getByTestId("new-changeset");
  await create.getByLabel("Title").fill("Spring copy");
  await create.getByLabel(/^Description/).fill("New words for the pruning guide.");
  await create.getByRole("button", { name: "Create and switch" }).click();
  await framed(w.page, true).getByText("Spring copy").waitFor({ timeout: 10_000 });
  const spring = (await asOla("GET", "changesets?state=open&limit=50")).items.find((c) => c.title === "Spring copy")?.id ?? fail("the new changeset isn't open");
  await w.page.goto(editorUrl(article));
  await w.page.waitForURL(new RegExp(`changeset=${spring}`), { timeout: 15_000 });
  await ready(w.page);
  await w.page.locator('[data-path="summary"] textarea').fill("Spring's summary, in the changeset.");
  await w.page.locator('[data-path="heading"] input').focus();
  await saved(w.page, "the summary in the changeset");
  if ((await read(article, "en", spring)).summary !== "Spring's summary, in the changeset.") fail("the edit didn't go to the working changeset");
  if ((await read(article)).summary === "Spring's summary, in the changeset.") fail("the edit went to the shared draft too");
  await w.page.evaluate(() => window.scrollTo(0, 0));
  await check(w.page, w.errors, "working in a changeset (en, light, desktop)");
  await shoot(w.page, "working-in-frame-en-light-desktop");
  ok("the bar's switch created a changeset and worked in it: the frame named it, the editor followed (?changeset=)");

  // 8. Create new from the author field's picker while working in the changeset: made there, filled in, picked.
  await w.page.locator('[data-path="author"]').getByRole("button", { name: /^(Change|Choose)…/ }).click();
  const picker = w.page.getByTestId("entry-picker");
  await picker.getByRole("button", { name: "Create new…" }).click();
  await picker.getByTestId("create-step").getByLabel("Name").fill("Astrid Lie");
  await picker.getByTestId("create-step").getByRole("button", { name: "Create" }).click();
  const createdForm = picker.getByTestId("create-form");
  await createdForm.waitFor({ timeout: 15_000 });
  await createdForm.locator('[data-path="bio"] textarea, [data-path="bio"] input').first().fill("Writes about fruit trees.").catch(() => {});
  await check(w.page, w.errors, "create new (en, light, desktop)");
  await shoot(w.page, "picker-create-en-light-desktop");
  await createdForm.getByRole("button", { name: "Done" }).click();
  await picker.waitFor({ state: "detached", timeout: 15_000 });
  await w.page.locator('[data-path="author"]').getByText("Astrid Lie").first().waitFor({ timeout: 10_000 });
  await w.page.locator('[data-path="heading"] input').focus();
  await saved(w.page, "the new author reference");
  let authorId = null;
  await until("the article's author in the changeset isn't the new entry", async () => {
    authorId = (await read(article, "en", spring)).author?.id ?? null;
    return authorId !== null && (await asDev("GET", `entries/${authorId}?changeset=${spring}`)).fields?.name === "Astrid Lie";
  });
  const shared = await fetch(`${host}/api/authoring/v1/entries/${authorId}`, { headers: { Authorization: `Bearer ${dev}` } });
  if (shared.status === 200) fail("the author made while working in a changeset is in the shared draft too");
  ok("Create new made an author in the working changeset, filled it in with the editor's form and picked it");

  // Back to the shared draft from the switch: the frame goes neutral, the editor's address loses the changeset.
  await backToShared(w.page);
  await framed(w.page, null).waitFor({ timeout: 10_000 });
  await w.page.waitForURL((u) => !u.searchParams.has("changeset"), { timeout: 10_000 });
  await ready(w.page);
  await w.context.close();
  await asOla("POST", `changesets/${spring}/abandon`, {});
  ok(`back on the shared draft the frame went neutral and the editor followed; ${written.length} screenshots in ${out}`);
  return written;
}

/**
 * M12-B2 in the browser: the history's diff of a component and an object field by their labels (English and Norwegian),
 * the restore confirmation, the review page's diff of a component change, a value refused in a closed changeset and the
 * layer switch's dialog that lists it, and Create new's parent search. Each page checked with axe and for CSP
 * violations; screenshots into `out`. Returns the paths written.
 */
export async function m12b2Flow({ browser, host, storageState, out, ola, kari, dev, article }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asOla = caller(host, ola);
  const asKari = caller(host, kari);
  const asDev = caller(host, dev);
  const editorUrl = (id, locale = "en", changeset = null) => `${host}/admin/entries/${id}?locale=${locale}&mode=edit${changeset ? `&changeset=${changeset}` : ""}`;
  const read = async (id, locale = "en", changeset = null) => (await asDev("GET", `entries/${id}?locale=${locale}${changeset ? `&changeset=${changeset}` : ""}`)).fields;
  const open = async ({ lang = "en", theme = "light", device = "desktop" } = {}) => {
    const context = await browser.newContext({ ...VIEWPORTS[device], colorScheme: theme, locale: lang === "nb" ? "nb-NO" : "en-US", storageState });
    await watch(context);
    const page = await context.newPage();
    const errors = [];
    page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    return { context, page, errors };
  };
  const ready = async (page) => {
    await page.locator('[data-testid="entry-editor"]').waitFor({ timeout: 15_000 });
    await formReady(page);
    await quiet(page);
  };
  const check = async (page, errors, label) => {
    await page.waitForTimeout(250);
    await axeCheck(page, label);
    await cspCheck(page, label, errors);
  };
  const until = async (what, test) => {
    for (let n = 0; n < 60; n++) {
      if (await test()) return;
      await new Promise((r) => setTimeout(r, 250));
    }
    fail(what);
  };
  const shoot = async (target, name) => {
    const file = join(out, `${name}.png`);
    await target.screenshot({ path: file });
    written.push(file);
  };
  /** A diff shows labels, never item keys or raw paths (keys stay in tooltips). */
  const noKeys = async (locator, what) => {
    const text = await locator.innerText();
    const raw = text.match(/\bkey [A-Za-z0-9_-]{4,}|nøkkel [A-Za-z0-9_-]{4,}|\[k:|"type":|callToAction|noIndex/);
    if (raw) fail(`${what} shows a raw key or path (${raw[0]}): ${text.slice(0, 400)}`);
  };

  // The article as the history and review will show it: a saved version, then a banner's headline changed, a quote
  // inserted and the search engine fields set whole (an object), in the shared draft.
  const before = await read(article);
  const hero = (before.sections ?? []).find((s) => s.type === "hero")?.key ?? fail("the article has no banner");
  const note = "Before the course copy";
  await asOla("PATCH", `entries/${article}`, { locale: "en", set: { summary: "When and how to prune fruit trees in winter, while they rest." } });
  await asOla("POST", `entries/${article}/checkpoints`, { locale: "en", target: "shared", note });
  await asOla("PATCH", `entries/${article}`, {
    locale: "en",
    set: {
      [`sections[k:${hero}].headline`]: "Book a winter pruning course",
      seo: { title: "Winter pruning, step by step", description: "When and how to prune apple and pear trees.", noIndex: true },
    },
    ops: [{ op: "insert", path: "sections", value: { type: "quote", fields: { text: "Prune for light and air.", attribution: "Ingrid Berg" } } }],
  });

  // 1. What differs from that version, in English and in Norwegian (light): labelled, no keys.
  const labels = {
    en: { expect: ["Search engines", "Hide from search engines", "Banner", "Quote", "Book a winter pruning course"] },
    nb: { expect: ["Søkemotorer", "Skjul for søkemotorer", "Banner", "Sitat", "Book a winter pruning course"] },
  };
  for (const lang of ["en", "nb"]) {
    const h = await open({ lang, device: "tall" });
    await h.page.goto(editorUrl(article));
    await ready(h.page);
    await openDrawer(h.page, "history");
    const drawer = h.page.getByTestId("history");
    const row = drawer.getByTestId("history-versions").locator("li").filter({ hasText: note }).first();
    await row.waitFor({ timeout: 15_000 });
    await row.getByTestId("history-pick").click();
    // A saved draft has no page, so the stage shows its text.
    const diff = h.page.getByTestId("version-text");
    await diff.locator(".part").first().waitFor({ timeout: 15_000 });
    for (const text of labels[lang].expect) await diff.getByText(text, { exact: false }).first().waitFor({ timeout: 10_000 }).catch(() => fail(`the version's differences (${lang}) don't show "${text}"`));
    await noKeys(diff, `the version's differences (${lang})`);
    await noKeys(row.getByTestId("history-differs"), `the list of what differs (${lang})`);
    await diff.locator('[data-field="seo"]').first().scrollIntoViewIfNeeded();
    await check(h.page, h.errors, `history diff (${lang}, light, desktop)`);
    await shoot(h.page, `history-diff-components-${lang}-light-desktop`);

    // 2. The way back to the draft changes nothing.
    if (lang === "en") {
      await h.page.getByTestId("version-close").click();
      await h.page.getByTestId("version-stage").waitFor({ state: "detached", timeout: 10_000 });
      if ((await read(article)).seo?.title !== "Winter pruning, step by step") fail("looking at a version changed the draft");
    }
    await h.context.close();
  }
  ok("an earlier version's differences and their list named components, the object's fields and places by their labels, in English and Norwegian");

  // 3. The review page's diff of a component change: Kari's changeset changes the banner's text and headline.
  const course = (await asKari("POST", "changesets", { title: "Course banner", description: "A clearer banner for the pruning course." })).id;
  await asKari("PATCH", `entries/${article}`, {
    changeset: course,
    locale: "en",
    set: { [`sections[k:${hero}].text`]: "Two hours in the orchard, tools provided.", [`sections[k:${hero}].headline`]: "Pruning course: book now" },
  });
  await asKari("POST", `changesets/${course}/request-review`, { comment: "The banner for the course." });
  const r = await open({ device: "tall" });
  await r.page.goto(`${host}/admin/changesets/${course}`);
  const item = r.page.locator(`[data-item="sections[k:${hero}]"]`).first();
  await item.waitFor({ timeout: 15_000 }).catch(() => fail("the review page doesn't show the banner's change"));
  await item.getByText("Banner").first().waitFor({ timeout: 5_000 });
  await item.getByText("Pruning course: book now").first().waitFor({ timeout: 5_000 });
  const entryCard = r.page.locator('[data-testid="review-wording"], [data-testid="compare-diff"]').first();
  await noKeys(entryCard, "the review page's diff");
  await quiet(r.page);
  await check(r.page, r.errors, "review component diff (en, light, desktop)");
  await shoot(entryCard, "review-component-en-light-desktop");
  await r.context.close();
  await asKari("POST", `changesets/${course}/abandon`, {});
  ok("the review page showed the banner's change by its type, summary and field labels");

  // 4. A changeset that closes while someone writes in it: what they typed goes on in the shared draft, in the same field.
  const original = await read(article);
  const doomed = (await asOla("POST", "changesets", { title: "Short-lived copy" })).id;
  await asOla("PATCH", `entries/${article}`, { changeset: doomed, locale: "en", set: { heading: original.heading, summary: "A summary in a short-lived changeset." } });
  const d = await open();
  await d.page.goto(editorUrl(article, "en", doomed));
  await ready(d.page);
  await framed(d.page, doomed).getByText("Short-lived copy").waitFor({ timeout: 10_000 });
  await asOla("POST", `changesets/${doomed}/abandon`, {});
  const heading = d.page.locator('[data-path="heading"] input');
  await heading.click();
  await heading.fill("Typed after");
  // Typed on while the first words are refused and the form goes over: no key is lost.
  await heading.press("End");
  await heading.pressSequentially(" the changeset closed", { delay: 90 });
  const typed = "Typed after the changeset closed";
  const carried = d.page.getByTestId("editor-carried");
  await d.page.locator('[data-testid="editor-carried"][data-saved="true"]').waitFor({ timeout: 15_000 }).catch(async () => fail(`nothing says that the changeset closed and the words were saved elsewhere: ${JSON.stringify(await d.page.locator('.editor-note, [data-testid="unsaved-changes"], [data-testid="field-conflict"], [data-testid="working-closed"]').allInnerTexts())}`));
  if (!(await carried.innerText()).includes("“Short-lived copy” was abandoned before your latest edits were saved")) fail(`the notice reads ${JSON.stringify(await carried.innerText())}`);
  await d.page.waitForURL((u) => !u.searchParams.has("changeset"), { timeout: 10_000 });
  await framed(d.page, null).waitFor({ timeout: 10_000 });
  if (!(await heading.evaluate((el) => el === document.activeElement))) fail("the field being typed in lost the focus");
  await until("the words typed as the changeset closed aren't in the shared draft", async () => (await read(article)).heading === typed);
  if ((await d.page.getByTestId("leave-dialog").count()) !== 0) fail("going on in the shared draft asked something");
  await check(d.page, d.errors, "gone on in the shared draft (en, light, desktop)");
  await shoot(d.page, "changeset-closed-en-light-desktop");
  await d.context.close();
  ok("a changeset discarded under a writer: the words went on in the shared draft, in the same field, and a notice said so");

  // The same where the shared draft has another text: the ordinary choice, which a reload doesn't lose.
  const second = (await asOla("POST", "changesets", { title: "Another short-lived copy" })).id;
  await asOla("PATCH", `entries/${article}`, { changeset: second, locale: "en", set: { summary: "A summary in the changeset." } });
  const g = await open();
  await g.page.goto(editorUrl(article, "en", second));
  await ready(g.page);
  await asOla("POST", `changesets/${second}/entries/${article}/remove`, {});
  await g.page.locator('[data-path="summary"] textarea').fill("Typed as the page was taken out.");
  const choice = g.page.locator('[data-path="summary"] [data-testid="field-conflict"]');
  await choice.waitFor({ timeout: 15_000 }).catch(() => fail("the shared draft's other summary didn't ask for a choice"));
  if ((await read(article)).summary !== original.summary) fail("the summary was written over without a choice");
  g.page.on("dialog", (dialog) => void dialog.accept());
  await g.page.reload();
  await ready(g.page);
  await choice.getByText("Typed as the page was taken out.").waitFor({ timeout: 15_000 }).catch(() => fail("a reload lost the words that weren't saved"));
  await choice.getByRole("button", { name: "Keep mine" }).click();
  await until("Keep mine didn't write the words", async () => (await read(article)).summary === "Typed as the page was taken out.");
  if (((await asOla("GET", `changesets/${second}`)).entries ?? []).some((e) => (e.entry ?? e.id) === article)) fail("the page is in the changeset it was taken out of");
  await g.context.close();
  await asOla("PATCH", `entries/${article}`, { locale: "en", set: { heading: original.heading, summary: original.summary } });
  ok("a page taken out of a changeset under a writer: the choice against the shared draft's text, also after a reload");

  // A page that is only in a changeset, which someone else writes in at the same time: Keep mine keeps their words in History.
  const third = (await asOla("POST", "changesets", { title: "A page of its own" })).id;
  const fresh = (await asOla("POST", "entries", { type: "article", site: "main", locale: "en", changeset: third, fields: { slug: "grafting-apples", heading: "Grafting apples", publishedOn: "2026-12-14", kind: "guide", summary: "How to graft." } })).entry.id;
  const k = await open();
  await k.page.goto(editorUrl(fresh, "en", third));
  await ready(k.page);
  await k.page.locator('[data-path="summary"] textarea').fill("Ola's summary of grafting.");
  await asKari("PATCH", `entries/${fresh}`, { changeset: third, locale: "en", set: { summary: "Kari's summary of grafting." } });
  const both = k.page.locator('[data-path="summary"] [data-testid="field-conflict"]');
  await both.getByText("Kari's summary of grafting.").waitFor({ timeout: 15_000 }).catch(() => fail("two summaries in a changeset didn't ask for a choice"));
  await both.getByRole("button", { name: "Keep mine" }).click();
  await until("Keep mine didn't write the words in the changeset", async () => (await read(fresh, "en", third)).summary === "Ola's summary of grafting.");
  const kept = (await asOla("GET", `entries/${fresh}/versions?changeset=${third}`)).items.filter((v) => v.actor.id === "kari@example.com");
  if (kept.length !== 1) fail(`History has ${kept.length} versions by Kari of the page in the changeset`);
  const hers = await asOla("GET", `entries/${fresh}/versions/${kept[0].id}`);
  if (!JSON.stringify(hers).includes("Kari's summary of grafting.")) fail("Kari's version in History doesn't have her words");
  await k.context.close();
  await asOla("POST", `changesets/${third}/abandon`, {});
  ok("a page that is only in a changeset: Keep mine wrote the words, and History kept the other writer's in their name");

  // 5. Create new's parent search: from the banner's link, a new landing page, its parent found by searching.
  const c = await open();
  await c.page.goto(editorUrl(article));
  await ready(c.page);
  const cta = c.page.locator(`[data-path="sections[k:${hero}].callToAction"]`);
  await cta.scrollIntoViewIfNeeded();
  await cta.getByRole("button", { name: /^(Change|Choose)…/ }).click();
  const picker = c.page.getByTestId("entry-picker");
  await picker.getByRole("button", { name: "Create new…" }).click();
  const step = picker.getByTestId("create-step");
  await step.waitFor({ timeout: 10_000 });
  await step.locator(".select-field", { has: c.page.getByText("Type", { exact: true }) }).locator(".select-button").click();
  await c.page.getByRole("option", { name: "Landing page", exact: true }).click();
  await step.getByLabel("Heading").fill("Pruning course");
  await step.getByLabel("Find parent page").fill("About");
  const parents = step.getByTestId("create-parent");
  await parents.getByText("About us", { exact: false }).first().waitFor({ timeout: 15_000 }).catch(() => fail("the parent search didn't find the about page"));
  // The list follows the search once its answer is in (the first page of recent pages shows until then).
  for (let i = 0; (await parents.getByRole("radio").count()) > 2; i++) {
    if (i >= 40) fail(`the parent search for 'About' listed pages that don't match: ${await parents.innerText()}`);
    await c.page.waitForTimeout(250);
  }
  await check(c.page, c.errors, "create new parent search (en, light, desktop)");
  await shoot(c.page, "create-parent-search-en-light-desktop");
  await c.page.keyboard.press("Escape");
  await c.context.close();
  ok(`Create new found the parent page by search; ${written.length} screenshots in ${out}`);
  return written;
}

/**
 * M13-A: rich text in the entry editor. In the article's text: a heading typed with its input rule ("## "), bold typed
 * with its shortcut, a quote inserted from the Insert menu and filled with its form, an internal link added with Ctrl+K
 * and the entry picker, and Markdown pasted (a heading and a list); saved as the whole field and checked through the
 * API. Then the fact box's note (paragraphs, bold, italic and links only): its toolbar has only those, its input rules
 * and Markdown paste make nothing else. A conflict with Kari's save shows both sides rendered; Take theirs puts hers in
 * the editor. Translation mode shows English's text beside the Norwegian editor. Axe and CSP clean throughout;
 * screenshots under artifacts/admin-shots/m13-a.
 */
export async function m13aFlow({ browser, host, storageState, out, ola, kari, dev, article, about }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asKari = caller(host, kari);
  const asDev = caller(host, dev);
  const editorUrl = (id, locale = "en") => `${host}/admin/entries/${id}?locale=${locale}&mode=edit`;
  const read = async (id, locale = "en") => (await asDev("GET", `entries/${id}?locale=${locale}`)).fields;
  const open = async ({ lang = "en", theme = "light", device = "desktop" } = {}) => {
    const context = await browser.newContext({ ...VIEWPORTS[device], colorScheme: theme, locale: lang === "nb" ? "nb-NO" : "en-US", storageState });
    await watch(context);
    const page = await context.newPage();
    const errors = [];
    page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    return { context, page, errors };
  };
  const ready = async (page) => {
    await page.locator('[data-testid="entry-editor"]').waitFor({ timeout: 15_000 });
    await formReady(page);
    // The editor is its own chunk, loaded when a rich-text field shows.
    await page.locator('.rt[data-path="body"] .ProseMirror').waitFor({ timeout: 15_000 });
    await quiet(page);
  };
  const saved = async (page, what) => {
    await page.locator('[data-testid="save-state"][data-state="saved"]').waitFor({ timeout: 15_000 }).catch(() => fail(`${what} wasn't saved`));
  };
  const check = async (page, errors, label) => {
    await page.waitForTimeout(250);
    await axeCheck(page, label);
    await cspCheck(page, label, errors);
  };
  const shoot = async (target, name) => {
    const file = join(out, `${name}.png`);
    await target.screenshot({ path: file });
    written.push(file);
  };
  const until = async (what, test) => {
    for (let i = 0; i < 60; i++) {
      if (await test()) return;
      await new Promise((r) => setTimeout(r, 250));
    }
    fail(what);
  };
  /** Pastes text as the clipboard would (a paste event with a DataTransfer) into the focused editor. */
  const paste = (page, text) =>
    page.evaluate((value) => {
      const data = new DataTransfer();
      data.setData("text/plain", value);
      document.activeElement?.dispatchEvent(new ClipboardEvent("paste", { clipboardData: data, bubbles: true, cancelable: true }));
    }, text);
  const nodes = (doc, type) => {
    const out = [];
    const walk = (n) => {
      if (!n || typeof n !== "object") return;
      if (n.type === type) out.push(n);
      for (const c of n.content ?? []) walk(c);
    };
    walk(doc);
    return out;
  };
  const textOf = (n) => (n.text ?? "") + (n.content ?? []).map(textOf).join("");

  // 1. Writing in the article's text (English, light).
  const a = await open({ device: "tall" });
  await a.page.goto(editorUrl(article));
  await ready(a.page);
  const field = a.page.locator('[data-path="body"]').first();
  const body = a.page.locator('.rt[data-path="body"] .ProseMirror');
  if ((await body.getAttribute("aria-labelledby")) === null || (await body.getAttribute("role")) !== "textbox") fail("the text editor isn't a labelled textbox");
  const toolbar = a.page.getByRole("toolbar", { name: "Formatting for Text" });
  await body.click();
  await toolbar.waitFor({ timeout: 10_000 }).catch(() => fail("the text's tools aren't in the strip over the bar"));
  if ((await toolbar.locator('[tabindex="0"]').count()) !== 1) fail("the toolbar isn't one tab stop");
  await a.page.keyboard.press("Control+End");
  await a.page.keyboard.press("Enter");
  await a.page.keyboard.type("## Tools you need");
  await a.page.keyboard.press("Enter");
  await a.page.keyboard.type("Use ");
  await a.page.keyboard.press("Control+b");
  await a.page.keyboard.type("sharp");
  await a.page.keyboard.press("Control+b");
  await a.page.keyboard.type(" secateurs, and read about us first.");
  if ((await toolbar.getByRole("button", { name: "Bold" }).getAttribute("aria-pressed")) !== "false") fail("Bold says it is on after it was turned off");
  // An internal link on "about us": Ctrl+K, its options, the page found by its title.
  // Back over " first." (7 characters), then select "about us" (8).
  for (let i = 0; i < 7; i++) await a.page.keyboard.press("ArrowLeft");
  for (let i = 0; i < 8; i++) await a.page.keyboard.press("Shift+ArrowLeft");
  await a.page.keyboard.press("Control+k");
  const picker = a.page.getByTestId("link-picker");
  await picker.waitFor({ timeout: 10_000 }).catch(() => fail("Ctrl+K didn't open the link picker"));
  await picker.locator("summary").click();
  await picker.getByLabel("Title (optional)").fill("Who we are");
  await picker.getByRole("checkbox", { name: "Open in new tab" }).check();
  await picker.getByRole("combobox").fill("About");
  await picker.getByRole("option", { name: /About us/ }).first().waitFor({ timeout: 15_000 });
  await check(a.page, a.errors, "link picker (en, light, desktop)");
  await shoot(a.page, "link-picker-en-light-desktop");
  await picker.getByRole("option", { name: /About us/ }).first().click();
  await picker.waitFor({ state: "detached", timeout: 10_000 });
  await until("the text didn't get the focus back from the link picker", () => body.evaluate((el) => el === document.activeElement));
  // A quote from the Insert menu, after the paragraph, filled with its form.
  await a.page.keyboard.press("End");
  await toolbar.getByRole("button", { name: /^Insert/ }).click();
  const menu = a.page.getByTestId("rt-insert-menu");
  await menu.waitFor({ timeout: 10_000 });
  await check(a.page, a.errors, "insert menu (en, light, desktop)");
  await shoot(a.page, "insert-menu-en-light-desktop");
  await menu.getByRole("menuitem", { name: "Quote" }).click();
  const quote = body.locator('[data-component-type="quote"]').last();
  await quote.waitFor({ timeout: 10_000 });
  // Typed key by key (the caret must stay where it is while the node view is drawn again).
  await quote.getByLabel("Quotation").click();
  await a.page.keyboard.type("Cut to an outward-facing bud.");
  await quote.getByLabel("Attribution").fill("Ingrid Berg");
  // Markdown pasted at the end (the empty paragraph after the quote): a heading and a list.
  await body.locator(":scope > p").last().click();
  await paste(a.page, "## Aftercare\n\n- Clear away the cuttings\n- Feed with **compost** in spring");
  await a.page.locator('[data-path="heading"] input').focus();
  await saved(a.page, "the text");
  let lastBody = null;
  const wrote = async () => {
    const doc = (lastBody = (await read(article)).body);
    const headings = nodes(doc, "heading").map(textOf);
    const bold = nodes(doc, "text").some((t) => t.text === "sharp" && (t.marks ?? []).some((m) => m.type === "bold"));
    const link = nodes(doc, "text").find((t) => (t.marks ?? []).some((m) => m.type === "link"));
    const linkMark = link?.marks.find((m) => m.type === "link");
    const quoteNode = nodes(doc, "component").find((c) => c.attrs.componentType === "quote" && c.attrs.fields?.text === "Cut to an outward-facing bud.");
    const list = nodes(doc, "bulletList").some((l) => textOf(l).includes("Clear away the cuttings"));
    return (
      headings.includes("Tools you need") &&
      headings.includes("Aftercare") &&
      bold &&
      link?.text === "about us" &&
      linkMark?.attrs?.kind === "internal" &&
      linkMark?.attrs?.ref?.id === about &&
      linkMark?.attrs?.title === "Who we are" &&
      linkMark?.attrs?.newTab === true &&
      quoteNode?.attrs?.fields?.attribution === "Ingrid Berg" &&
      typeof quoteNode?.attrs?.key === "string" &&
      list
    );
  };
  for (let i = 0; i < 60 && !(await wrote()); i++) await new Promise((r) => setTimeout(r, 250));
  if (!(await wrote())) fail(`the stored text doesn't have what was written: ${JSON.stringify(lastBody)}`);
  ok("typed a heading (input rule) and bold (shortcut), linked an entry from the picker, inserted and filled a quote, pasted Markdown; the stored text has them all");
  await body.locator("h2").first().scrollIntoViewIfNeeded();
  await check(a.page, a.errors, "rich text (en, light, desktop)");
  await shoot(field, "rich-text-en-light-desktop");

  // A component moved with its keyboard control keeps its key.
  const keysOf = async () => nodes((await read(article)).body, "component").map((c) => c.attrs.key);
  const keysBefore = await keysOf();
  const moved = body.locator('[data-component-type="quote"]').last();
  await moved.getByRole("button", { name: /^Move .* up$/ }).click();
  await a.page.locator('[data-path="heading"] input').focus();
  await saved(a.page, "the moved quote");
  await until("moving a quote changed the keys or didn't move it", async () => {
    const after = await keysOf();
    return after.length === keysBefore.length && [...after].sort().join() === [...keysBefore].sort().join();
  });
  ok("a quote moved with Move up kept its key");
  // Dragged by its handle to the top of the text: still one quote, with the same key, now first.
  const dragKey = (await keysOf()).at(-1);
  await body.locator('[data-component-type="quote"] [data-drag-handle]').last().dragTo(body.locator(":scope > p").first(), { targetPosition: { x: 4, y: 2 } });
  await a.page.locator('[data-path="heading"] input').focus();
  await saved(a.page, "the dragged quote");
  await until("dragging the quote by its handle didn't move it to the top with its key", async () => {
    const doc = (await read(article)).body;
    const keys = nodes(doc, "component").map((c) => c.attrs.key);
    return keys.length === keysBefore.length && doc.content[0]?.type === "component" && doc.content[0].attrs.key === dragKey;
  });
  await cspCheck(a.page, "after a drag", a.errors);
  ok("a quote dragged by its handle moved to the top and kept its key");
  await a.context.close();

  // 2. The same text in Norwegian, dark.
  const nb = await open({ lang: "nb", theme: "dark", device: "tall" });
  await nb.page.goto(editorUrl(article));
  await ready(nb.page);
  await nb.page.locator('.rt[data-path="body"] .ProseMirror').focus();
  await nb.page.getByRole("toolbar", { name: "Formatering for Tekst" }).waitFor({ timeout: 10_000 }).catch(() => fail("the toolbar isn't named in Norwegian"));
  await nb.page.locator('.rt[data-path="body"] h2').first().scrollIntoViewIfNeeded();
  await check(nb.page, nb.errors, "rich text (nb, dark, desktop)");
  await shoot(nb.page.locator('[data-path="body"]').first(), "rich-text-nb-dark-desktop");
  await nb.context.close();

  // 3. The fact box's note: paragraphs, bold, italic and links only (the fact box set again: a restore earlier took the
  // article back to its published version, which had none).
  await caller(host, ola)("PATCH", `entries/${article}`, {
    locale: "en",
    set: { factBox: { type: "factBox", fields: { title: "Pruning at a glance", facts: [{ fields: { text: "Apples and pears: November to March" } }], source: { name: "The head gardener" } } } },
  });
  const f = await open();
  await f.page.goto(editorUrl(article));
  await ready(f.page);
  const noteRow = f.page.locator('[data-path="factBox.note"]').first();
  await noteRow.scrollIntoViewIfNeeded();
  const note = f.page.locator('.rt[data-path="factBox.note"] .ProseMirror');
  await note.click();
  const noteBar = f.page.getByRole("toolbar", { name: "Formatting for Note" });
  await noteBar.waitFor({ timeout: 10_000 }).catch(() => fail("the fact box's note has no toolbar"));
  const tools = await noteBar.getByRole("button").evaluateAll((els) => els.map((e) => e.getAttribute("aria-label")));
  if (tools.join() !== "Bold,Italic,Link,Undo,Redo") fail(`the note's toolbar offers ${tools.join(", ")}`);
  await f.page.keyboard.type("## Prune on a ");
  await f.page.keyboard.press("Control+i");
  await f.page.keyboard.type("dry");
  await f.page.keyboard.press("Control+i");
  await f.page.keyboard.type(" day.");
  await f.page.keyboard.press("Enter");
  await paste(f.page, "- Sharp tools\n- `Clean` cuts");
  await f.page.locator('[data-path="heading"] input').focus();
  await saved(f.page, "the note");
  await until("the note holds something its field doesn't allow", async () => {
    const doc = (await read(article)).factBox?.fields?.note;
    if (!doc) return false;
    const kinds = new Set();
    const marks = new Set();
    const walk = (n) => {
      kinds.add(n.type);
      for (const m of n.marks ?? []) marks.add(m.type);
      for (const c of n.content ?? []) walk(c);
    };
    walk(doc);
    return [...kinds].every((k) => ["doc", "paragraph", "text"].includes(k)) && [...marks].every((m) => m === "italic") && textOf(doc).includes("## Prune on a dry day.") && textOf(doc).includes("Sharp tools");
  });
  await noteRow.scrollIntoViewIfNeeded();
  await check(f.page, f.errors, "restricted toolbar (en, light, desktop)");
  await shoot(noteRow, "restricted-toolbar-en-light-desktop");
  await f.context.close();
  ok("the note's toolbar had bold, italic and link only; '## ' stayed text and a pasted list became paragraphs");

  // 4. A conflict with Kari: she saves the text while the form is open; what is typed then shows both sides rendered.
  const c = await open({ device: "tall" });
  await c.page.goto(editorUrl(article));
  await ready(c.page);
  // An open form that nobody has typed in takes Kari's save at once, so Ola types first and Ola's saves wait for hers.
  const whileOlaTypes = async (typing, karisSave) => {
    let release;
    const saved = new Promise((resolve) => (release = resolve));
    const held = async (route) => {
      if (route.request().method() === "PATCH") await saved;
      await route.continue();
    };
    await c.page.route("**/api/authoring/v1/entries/*", held);
    await typing();
    await karisSave();
    // The route stays: it lets everything through now, and taking it off races with a request that is still in it.
    release();
  };
  const theirs = (await read(article)).body;
  // Kari rewrites the first paragraph.
  const first = theirs.content.findIndex((n) => n.type === "paragraph");
  const kariParagraph = { type: "paragraph", content: [{ type: "text", text: "Kari's opening: prune on a " }, { type: "text", text: "dry", marks: [{ type: "bold" }] }, { type: "text", text: " day." }] };
  const kariBody = { ...theirs, content: theirs.content.map((n, i) => (i === first ? kariParagraph : n)) };
  const cBody = c.page.locator('.rt[data-path="body"] .ProseMirror');
  await whileOlaTypes(
    async () => {
      await cBody.locator(":scope > p").first().click({ position: { x: 1, y: 4 } });
      await c.page.keyboard.type("Mine: ");
    },
    () => asKari("PATCH", `entries/${article}`, { locale: "en", set: { body: kariBody } }),
  );
  await c.page.locator('[data-path="heading"] input').focus();
  const box = c.page.getByTestId("field-conflict");
  await box.waitFor({ timeout: 15_000 }).catch(() => fail("Kari's save of the text didn't show as a conflict"));
  await box.locator(".rich-text strong", { hasText: "dry" }).first().waitFor({ timeout: 10_000 }).catch(() => fail("the conflict doesn't render Kari's text"));
  await box.getByText("Mine: ", { exact: false }).first().waitFor({ timeout: 10_000 }).catch(async () => fail(`the conflict doesn't render yours: ${await box.innerText()}`));
  await box.scrollIntoViewIfNeeded();
  await check(c.page, c.errors, "rich-text conflict (en, light, desktop)");
  await shoot(c.page.locator('[data-path="body"]').first(), "rich-text-conflict-en-light-desktop");
  await box.getByRole("button", { name: "Use theirs" }).click();
  await box.waitFor({ state: "detached", timeout: 10_000 });
  await until("Take theirs didn't put Kari's text in the editor", async () => {
    const shown = await cBody.innerText();
    return shown.includes("Kari's opening") && !shown.includes("Mine:");
  });
  // What wasn't chosen is in the history, in the name of who wrote it.
  const inHistory = async (words) => {
    const { items } = await asKari("GET", `entries/${article}/versions?locale=en&kind=checkpoint`);
    for (const v of items.slice(0, 5)) if (textOf((await asKari("GET", `entries/${article}/versions/${v.id}`)).fields.body ?? {}).includes(words)) return v;
    return null;
  };
  const lost = await inHistory("Mine: ");
  if (lost?.actor?.id !== "ola@example.com") fail(`the text that wasn't chosen isn't in the history in Ola's name: ${JSON.stringify(lost)}`);
  ok("Kari's save showed as a conflict with both texts rendered; Take theirs put hers in the editor, and Ola's is in the history");

  // Two people in different paragraphs: both are kept, and nobody is asked.
  const paragraphs = (body) => body.content.flatMap((n) => (n.type === "paragraph" ? [textOf(n)] : []));
  const kariWrites = async (change) => {
    const now = (await read(article)).body;
    const at = now.content.map((n) => n.type).lastIndexOf("paragraph");
    await asKari("PATCH", `entries/${article}`, { locale: "en", set: { body: { ...now, content: change(now.content, at) } } });
  };
  await c.page.reload();
  await ready(c.page);
  await whileOlaTypes(
    async () => {
      await cBody.locator(":scope > p").first().click();
      await c.page.keyboard.press("Home");
      await c.page.keyboard.type("Ola first. ");
    },
    () => kariWrites((content, at) => content.map((n, i) => (i === at ? { type: "paragraph", content: [{ type: "text", text: "Kari's ending." }] } : n))),
  );
  await until("two people's paragraphs didn't join", async () => {
    const now = paragraphs((await read(article)).body);
    return now[0].startsWith("Ola first. Kari's opening") && now.at(-1) === "Kari's ending.";
  });
  if ((await box.count()) !== 0) fail("changes in different paragraphs asked for a choice");
  ok("Kari and Ola wrote in different paragraphs of the same text: both are in the draft, and nobody was asked");

  // The same paragraph: both texts, one after the other.
  await c.page.reload();
  await ready(c.page);
  await whileOlaTypes(
    async () => {
      // (By its words: a text that ends in a heading has an empty paragraph under it.)
      await cBody.locator(":scope > p", { hasText: "Kari's ending." }).last().click();
      await c.page.keyboard.press("End");
      await c.page.keyboard.type(" Ola ends it too.");
    },
    () => kariWrites((content, at) => content.map((n, i) => (i === at ? { type: "paragraph", content: [{ type: "text", text: "Kari's ending, with her last words." }] } : n))),
  );
  await box.waitFor({ timeout: 15_000 }).catch(() => fail("both wrote in the last paragraph, and nobody was asked"));
  if ((await box.innerText()).includes("Kari's opening")) fail("the choice shows more of the text than what both changed");
  await box.scrollIntoViewIfNeeded();
  await check(c.page, c.errors, "one paragraph two people changed (en, light, desktop)");
  await shoot(c.page.locator('[data-path="body"]').first(), "rich-text-keep-both-en-light-desktop");
  await box.getByRole("button", { name: "Keep both" }).click();
  await until("Keep both didn't keep both", async () => paragraphs((await read(article)).body).slice(-2).join("|") === "Kari's ending, with her last words.|Kari's ending. Ola ends it too.");

  // Her changes before and after the paragraph Ola writes in: the caret stays in Ola's words.
  const para = (text) => ({ type: "paragraph", content: [{ type: "text", text }] });
  await c.page.reload();
  await ready(c.page);
  await cBody.locator(":scope > p", { hasText: "Kari's ending, with her last words." }).click();
  await c.page.keyboard.press("End");
  await kariWrites((content, at) => content.map((n, i) => (i === at ? para("Kari's end.") : i === content.findIndex((b) => b.type === "paragraph") ? para("Kari's opening, once more.") : n)));
  await c.page.keyboard.type(" Ola");
  await cBody.getByText("Kari's end.").waitFor({ timeout: 15_000 }).catch(() => fail("Kari's paragraphs didn't come into the text"));
  await c.page.keyboard.type(" goes on.");
  await until("the caret left the paragraph Ola wrote in", async () => {
    const now = paragraphs((await read(article)).body);
    return now[0] === "Kari's opening, once more." && now.at(-2) === "Kari's ending, with her last words. Ola goes on." && now.at(-1) === "Kari's end.";
  });
  ok("Kari changed the paragraphs before and after the one Ola wrote in, and the caret stayed where it was");

  // Keep mine, long after she wrote: her words are in the history in her name.
  await c.page.reload();
  await ready(c.page);
  const { summary, body: beforeOla } = await read(article);
  // Ola types first, so her words are unsaved when Kari writes the same paragraph (the live stream shows Kari's save).
  await cBody.locator(":scope > p", { hasText: "Kari's end." }).last().click();
  await c.page.keyboard.press("End");
  await c.page.keyboard.type(" Ola's.");
  const at = beforeOla.content.map((n) => n.type).lastIndexOf("paragraph");
  await asKari("PATCH", `entries/${article}`, { locale: "en", set: { body: { ...beforeOla, content: beforeOla.content.map((n, i) => (i === at ? para("Kari's words, long ago.") : n)) } } });
  for (let i = 1; i <= 30; i++) await asKari("PATCH", `entries/${article}`, { locale: "en", set: { summary: `Kari's summary ${i}` } });
  await box.waitFor({ timeout: 15_000 }).catch(() => fail("both wrote in the last paragraph, and nobody was asked"));
  await box.getByRole("button", { name: "Keep mine" }).click();
  await until("Keep mine didn't write Ola's words", async () => paragraphs((await read(article)).body).at(-1) === "Kari's end. Ola's.");
  const hers = await inHistory("Kari's words, long ago.");
  if (!hers?.actor?.id?.startsWith("kari")) fail(`Kari's words aren't in the history in her name: ${JSON.stringify(hers)}`);
  await asKari("PATCH", `entries/${article}`, { locale: "en", set: { summary } });
  ok("Keep mine over words Kari wrote 30 saves ago: they are in the history, in her name");
  await c.context.close();
  ok("both wrote in the same paragraph: the choice showed that paragraph, and Keep both kept them one after the other");

  // 5. Translation mode: the Norwegian text (begun) with English's beside it, read-only, with Copy.
  await caller(host, ola)("PATCH", `entries/${article}`, {
    locale: "nb",
    set: { body: md("Beskjær epler og pærer mellom november og mars, på en **tørr** dag.\n\n## Dette trenger du\n\nBruk skarpe beskjæringssakser.") },
  });
  const t = await open({ lang: "nb", device: "tall" });
  await t.page.goto(editorUrl(article, "nb").replace("mode=edit", "mode=translate"));
  await ready(t.page);
  const aside = t.page.locator('[data-testid="translation-aside"][data-path="body"]');
  await aside.waitFor({ timeout: 10_000 }).catch(() => fail("translation mode shows nothing beside the text"));
  await aside.getByText("Kari's opening", { exact: false }).waitFor({ timeout: 10_000 }).catch(() => fail("the English text isn't beside the Norwegian editor"));
  if ((await aside.locator("[contenteditable]").count()) !== 0) fail("the other locale's text is editable");
  await aside.scrollIntoViewIfNeeded();
  await check(t.page, t.errors, "translation mode with rich text (nb, light, desktop)");
  await shoot(t.page.locator('[data-path="body"]').first(), "translation-rich-text-nb-light-desktop");
  await t.context.close();
  ok(`translation mode showed English's text read-only beside the Norwegian editor; ${written.length} screenshots in ${out}`);
  return written;
}

/**
 * The preview pane (M13-B) against the sample front end as the host's preview site: the article's page beside the form
 * (a shared-drafts token, the admin's origin in the link), a focused field outlined there, a region clicked there
 * focusing its field, an edit showing after autosave, the device widths, an author's "pages that use this", and the
 * pane as a tab at tablet width; none at phone width. Axe and CSP on each; screenshots in m13-b.
 */
export async function m13bFlow({ browser, host, storageState, out, dev, article, previewSite }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const editorUrl = (id, locale = "en") => `${host}/admin/entries/${id}?locale=${locale}&mode=edit`;
  const open = async ({ lang = "en", theme = "light", device = "desktop" } = {}) => {
    const context = await browser.newContext({ ...VIEWPORTS[device], colorScheme: theme, locale: lang === "nb" ? "nb-NO" : "en-US", storageState });
    await watch(context);
    const page = await context.newPage();
    const errors = [];
    page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    return { context, page, errors };
  };
  const check = async (page, errors, label) => {
    await page.waitForTimeout(250);
    await axeCheck(page, label);
    await cspCheck(page, label, errors);
  };
  const shoot = async (target, name) => {
    const file = join(out, `${name}.png`);
    await target.screenshot({ path: file });
    written.push(file);
  };
  const until = async (what, test, tries = 80) => {
    for (let i = 0; i < tries; i++) {
      if (await test()) return;
      await new Promise((r) => setTimeout(r, 250));
    }
    fail(what);
  };
  const frameReady = async (page, what) => {
    await page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(() => fail(`${what}: the preview didn't load`));
    return page.frameLocator('[data-testid="preview-frame"]');
  };
  const focusedPath = (page) => page.evaluate(() => document.activeElement?.closest("[data-path]")?.getAttribute("data-path") ?? null);

  const entry = await asDev("GET", `entries/${article}?locale=en`);
  const path = entry.sys.url ?? fail("the article has no address to preview");
  const heading = entry.fields.heading;

  // 1. The article's page beside its form (English, light): the token's link names the admin's origin; the page renders.
  const a = await open();
  await a.page.goto(editorUrl(article));
  await formReady(a.page);
  if ((await a.page.getByTestId("entry-editor").getAttribute("data-stage")) !== "page") fail("the article's page doesn't have the stage");
  const site = await frameReady(a.page, "the article");
  const src = new URL(await a.page.getByTestId("preview-frame").getAttribute("src"));
  if (src.origin !== new URL(previewSite).origin || src.searchParams.get("path") !== path) fail(`the preview opened at ${src.origin}${src.searchParams.get("path")}, not ${previewSite}${path}`);
  if (!src.hash.includes("token=arp_") || !src.hash.includes(`admin=${encodeURIComponent(host)}`)) fail(`the preview link doesn't carry the token and the admin's origin: ${src.hash.replace(/arp_[^&]+/, "arp_…")}`);
  await site.locator("h1", { hasText: heading }).waitFor({ timeout: 15_000 }).catch(() => fail("the preview doesn't show the article's heading"));
  await check(a.page, a.errors, "editor with preview (en, light, desktop)");
  await shoot(a.page, "preview-en-light-desktop");
  ok(`the article's page (${path}) shows beside its form through a preview token naming the admin's origin`);

  // 2. A field focused in the form outlines its region in the page.
  await a.page.locator('[data-path="summary"] textarea, [data-path="summary"] input').first().focus();
  await site.locator('[data-aronia$=":summary"].aronia-highlight').waitFor({ timeout: 10_000 }).catch(() => fail("focusing the summary didn't outline it in the preview"));
  if ((await site.locator(".aronia-highlight").count()) !== 1) fail("focusing the summary outlined more than its region");
  ok("focusing the summary outlined its region in the preview");

  // 3. A region clicked in the page focuses its field (a component's field, by the component's key).
  await site.locator("section.hero h2").first().click();
  await until("clicking the hero's headline in the preview didn't focus its field", async () => /^sections\[k:[^\]]+\]\.headline$/.test((await focusedPath(a.page)) ?? ""));
  await site.locator("section.hero h2.aronia-highlight").waitFor({ timeout: 10_000 }).catch(() => fail("the focused headline isn't outlined in the preview"));
  await check(a.page, a.errors, "a region clicked (en, light, desktop)");
  await shoot(a.page, "preview-field-focused-en-light-desktop");
  ok("clicking the hero's headline in the preview focused its field, and the field outlines it there");

  // 4. An edit shows in the page after autosave (the stream's change event; the shared draft).
  const changed = `${heading} (edited)`;
  const input = a.page.locator('[data-path="heading"] input');
  await input.fill(changed);
  await a.page.locator('[data-path="summary"] textarea, [data-path="summary"] input').first().focus();
  await a.page.locator('[data-testid="save-state"][data-state="saved"]').waitFor({ timeout: 15_000 }).catch(() => fail("the heading wasn't saved"));
  await site.locator("h1", { hasText: changed }).waitFor({ timeout: 20_000 }).catch(() => fail("the preview didn't show the edited heading after autosave"));
  // The shot shows the heading on both sides, focused and outlined, with the pointer off the page.
  await input.focus();
  await a.page.mouse.move(2, 2);
  await site.locator("h1").first().scrollIntoViewIfNeeded();
  await a.page.locator('[data-path="heading"]').first().scrollIntoViewIfNeeded();
  await site.locator("h1.aronia-highlight").waitFor({ timeout: 10_000 }).catch(() => fail("the focused heading isn't outlined in the preview"));
  await check(a.page, a.errors, "preview after an edit (en, light, desktop)");
  await shoot(a.page, "preview-after-edit-en-light-desktop");
  ok("the edited heading showed in the preview after autosave");

  // 5. The device widths (M16-C: the page drawn at a real width, scaled to fit the stage, the scale said): Desktop
  // at 1280 px shown smaller, then a phone's 390 px at full size.
  const said = await shownAt(a.page);
  const desktop = await a.page.evaluate((said) => {
    const frame = document.querySelector('[data-testid="preview-frame"]');
    return { layout: frame?.offsetWidth ?? 0, drawn: frame?.getBoundingClientRect().width ?? 0, said };
  }, said);
  if (desktop.layout !== 1280 || !(desktop.drawn < 1280) || !/^1,280 px · \d+%$/.test(desktop.said)) fail(`the desktop preview isn't 1280 px scaled to fit: ${JSON.stringify(desktop)}`);
  const percent = Number(/(\d+)%/.exec(desktop.said)?.[1]);
  if (Math.abs(desktop.drawn / 1280 - percent / 100) > 0.011) fail(`the preview says ${desktop.said} but is drawn ${desktop.drawn}px wide`);
  await viewMenu(a.page, "preview-device-phone");
  await a.page.locator('[data-testid="preview-viewport"][data-device="phone"]').waitFor({ timeout: 5_000 }).catch(() => fail("the phone width didn't apply"));
  const width = await a.page.getByTestId("preview-frame").evaluate((f) => f.getBoundingClientRect().width);
  if (Math.abs(width - 390) > 2) fail(`the preview at phone width is ${width}px wide`);
  await frameReady(a.page, "the phone width");
  await check(a.page, a.errors, "preview at phone width (en, light, desktop)");
  await shoot(a.page.getByTestId("preview-pane"), "preview-device-phone-en-light-desktop");
  await viewMenu(a.page, "preview-device-desktop");
  ok("the view menu showed the page at a phone's width");
  await asDev("PATCH", `entries/${article}`, { locale: "en", set: { heading } });
  await a.context.close();

  // 6. Norwegian, dark.
  const nb = await open({ lang: "nb", theme: "dark" });
  await nb.page.goto(editorUrl(article));
  await formReady(nb.page);
  const nbSite = await frameReady(nb.page, "the article in Norwegian");
  await nbSite.locator("h1", { hasText: heading }).waitFor({ timeout: 15_000 });
  if ((await nb.page.getByTestId("preview-frame").getAttribute("title")) !== `Forhåndsvisning av ${heading}`) fail("the preview's frame title isn't Norwegian");
  await check(nb.page, nb.errors, "editor with preview (nb, dark, desktop)");
  await shoot(nb.page, "preview-nb-dark-desktop");
  await nb.context.close();

  // 7. An entry without a page of its own: the pages that use it (the article uses the author).
  const ref = entry.fields.author;
  const author = (typeof ref === "string" ? ref : ref?.id) ?? fail(`the article has no author: ${JSON.stringify(ref)}`);
  const u = await open();
  await u.page.goto(editorUrl(author));
  // One page is opened at once; of several, the person chooses.
  const uses = u.page.getByTestId("preview-uses");
  const offered = uses.getByRole("button", { name: new RegExp(path.replace(/[.*+?^${}()|[\]\\/]/g, "\\$&")) });
  await offered.or(u.page.getByTestId("preview-frame")).first().waitFor({ timeout: 15_000 }).catch(async () => {
    await u.page.screenshot({ path: join(out, "failed-uses.png") });
    fail(`the author's preview doesn't offer the article that uses it (${path}): ${await u.page.getByTestId("preview-pane").innerText().catch(() => "no pane")}`);
  });
  if (await offered.isVisible()) {
    await check(u.page, u.errors, "pages that use this (en, light, desktop)");
    await shoot(u.page, "preview-uses-en-light-desktop");
    await offered.click();
  }
  const usedOn = await frameReady(u.page, "the page using the author");
  await usedOn.locator("h1", { hasText: heading }).waitFor({ timeout: 15_000 });
  await u.context.close();
  ok("an author showed the pages that use it, and opened the article's page");

  // 8. At 1024 px: a region clicked opens its field over the page, All fields goes on in the drawer, and Browse follows links instead.
  const tb = await open({ device: "tablet" });
  await tb.page.goto(editorUrl(article));
  const tbSite = await frameReady(tb.page, "the page at 1024 px");
  await openDrawer(tb.page);
  await tb.page.getByTestId("editor-drawer-close").click();
  await until("closing the drawer didn't put the focus on its button", async () => tb.page.evaluate(() => document.activeElement?.getAttribute("data-testid") === "editor-drawer-toggle"), 20);
  await tbSite.locator("h1").first().click();
  await tb.page.getByTestId("field-surface").waitFor({ timeout: 10_000 }).catch(() => fail("clicking the heading on the page didn't open its field over the page"));
  if ((await focusedPath(tb.page)) !== "heading") fail(`the field over the page has the focus in ${await focusedPath(tb.page)}`);
  await tb.page.getByTestId("field-surface-fields").click();
  await until("All fields didn't go on to the heading in the drawer", async () => (await tb.page.getByTestId("field-surface").count()) === 0 && (await focusedPath(tb.page)) === "heading", 20);
  await check(tb.page, tb.errors, "the page beside the drawer (en, light, tablet)");
  await shoot(tb.page, "preview-drawer-en-light-tablet");
  await tb.page.getByTestId("editor-drawer-close").click();
  await tb.page.getByTestId("editor-mode-browse").click();
  await tbSite.locator("html:not([data-aronia-regions])").first().waitFor({ timeout: 5_000 }).catch(() => {});
  await tbSite.locator("h1").first().click();
  await tb.page.waitForTimeout(600);
  if (await tb.page.getByTestId("editor-drawer").isVisible()) fail("clicking the heading while browsing opened a field");
  const link = tbSite.locator('nav.breadcrumbs a[href^="/"]').first();
  const from = tb.page.url();
  await link.click();
  await until("a link pressed while browsing didn't take the editor along", async () => new URL(tb.page.url()).pathname !== new URL(from).pathname, 60);
  await tb.context.close();
  ok("at 1024 px a region clicked in Edit opens the drawer at its field; in Browse the page's links lead on and no field opens");

  // 9. Phone width: the page first, the drawer over it, the bar and the panel within reach all along.
  const ph = await open({ device: "phone" });
  await ph.page.goto(editorUrl(article));
  await frameReady(ph.page, "the page on a phone");
  if (await ph.page.getByTestId("editor-drawer").isVisible()) fail("the drawer lies over the page on a phone before it was asked for");
  const wide = await ph.page.getByTestId("preview-frame").evaluate((f) => f.getBoundingClientRect().width);
  if (Math.abs(wide - 390) > 1) fail(`the page on a phone is drawn ${wide} px wide`);
  await check(ph.page, ph.errors, "the page on a phone (en, light)");
  await shoot(ph.page, "page-en-light-phone");
  await openDrawer(ph.page);
  const [over, barTop] = [await ph.page.getByTestId("editor-drawer").boundingBox(), (await ph.page.getByTestId("bar").boundingBox())?.y ?? 0];
  if (!over || Math.abs(over.width - 390) > 1 || Math.abs(over.y) > 1 || Math.abs(over.y + over.height - barTop) > 1) fail(`the drawer on a phone doesn't cover the page down to the bar: ${JSON.stringify({ over, barTop })}`);
  await check(ph.page, ph.errors, "the drawer on a phone (en, light)");
  await shoot(ph.page, "drawer-en-light-phone");
  await ph.page.getByTestId("panel-toggle").click();
  await ph.page.getByTestId("panel").waitFor({ timeout: 5_000 }).catch(() => fail("the panel can't be opened while the drawer is"));
  await ph.page.keyboard.press("Escape");
  await ph.page.getByTestId("editor-drawer-close").click();
  await ph.page.getByTestId("editor-drawer").waitFor({ state: "hidden", timeout: 5_000 });
  await ph.context.close();
  ok(`on a phone the page has the stage, the drawer covers it down to the bar, and the panel opens over both; ${written.length} screenshots in ${out}`);
  return written;
}

/**
 * M17-A in the browser: stega marks (docs/spec/07-frontend.md#stega). The pane's preview reads are marked, so text the
 * sample front end doesn't mark with `editable()` (the article's author card, from GraphQL) is still a region: hovered,
 * it is outlined; clicked, the author's form opens with Name focused; focusing Name on the author outlines it on the
 * article. The published site and a preview tab of its own carry no marks. Writes marked-response.txt (a resolve read
 * with and without `Aronia-Stega: 1`, the marks shown as ⟦address⟧). Returns the paths written.
 */
export async function stegaFlow({ browser, host, storageState, out, dev, article, previewSite }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const MARK = /⁤[​‌‍⁠]*⁤?/g;
  const editorUrl = (id, locale = "en") => `${host}/admin/entries/${id}?locale=${locale}&mode=edit`;
  const open = async () => {
    const context = await browser.newContext({ ...VIEWPORTS.desktop, colorScheme: "light", locale: "en-US", storageState });
    await watch(context);
    const page = await context.newPage();
    const errors = [];
    page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    return { context, page, errors };
  };
  const check = async (page, errors, label) => {
    await page.waitForTimeout(250);
    await axeCheck(page, label);
    await cspCheck(page, label, errors);
  };
  const shoot = async (page, name) => {
    const file = join(out, `${name}.png`);
    await page.screenshot({ path: file });
    written.push(file);
  };
  const until = async (what, test, tries = 80) => {
    for (let i = 0; i < tries; i++) {
      if (await test()) return;
      await new Promise((r) => setTimeout(r, 250));
    }
    fail(what);
  };
  const frameReady = async (page, what) => {
    await page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(() => fail(`${what}: the preview didn't load`));
    return page.frameLocator('[data-testid="preview-frame"]');
  };
  const focusedPath = (page) => page.evaluate(() => document.activeElement?.closest("[data-path]")?.getAttribute("data-path") ?? null);

  const entry = await asDev("GET", `entries/${article}?locale=en`);
  const path = entry.sys.url ?? fail("the article has no address to preview");
  const ref = entry.fields.author;
  const author = (typeof ref === "string" ? ref : ref?.id) ?? fail(`the article has no author: ${JSON.stringify(ref)}`);
  const authorName = (await asDev("GET", `entries/${author}?locale=en`)).fields.name;

  // 1. The article beside its form: the author card isn't marked with editable(), but its text carries a stega mark.
  const a = await open();
  await a.page.goto(editorUrl(article));
  await formReady(a.page);
  const site = await frameReady(a.page, "the article");
  const card = site.locator("aside.author-card h2").first();
  await card.waitFor({ timeout: 15_000 }).catch(() => fail("the preview doesn't show the author card"));
  const seen = await card.evaluate((h) => ({ attr: h.closest("[data-aronia]") !== null, text: h.textContent ?? "" }));
  if (seen.attr) fail("the author card is marked with editable(): it doesn't prove a region found from a stega mark");
  if (!seen.text.includes("⁤")) fail(`the author card's text carries no stega mark in the pane: ${JSON.stringify(seen.text)}`);
  if (seen.text.replace(MARK, "") !== `About ${authorName}`) fail(`the author card reads ${JSON.stringify(seen.text.replace(MARK, ""))} without its mark`);
  ok("the pane's author card (no editable()) carries the author's name's stega mark");

  // 2. Hovered, the region found from the mark is outlined (the overlay's own layer; the page's DOM untouched).
  await card.scrollIntoViewIfNeeded();
  await card.hover();
  await site.locator("#aronia-regions > .aronia-mark-hover[data-on]").waitFor({ timeout: 10_000 }).catch(() => fail("hovering the author card didn't outline it"));
  if (await card.evaluate((h) => h.hasAttribute("data-aronia") || h.className !== "")) fail("the overlay wrote to the author card's element");
  await a.page.waitForTimeout(300);
  await check(a.page, a.errors, "a stega region hovered (en, light, desktop)");
  await shoot(a.page, "stega-region-hover-en-light-desktop");
  ok("hovering the author card outlined the region its stega mark makes");

  // 3. Clicked, the bar says whose it is, and its button opens the author at Name.
  await card.click();
  await a.page.getByTestId("editor-edit-other").waitFor({ timeout: 10_000 }).catch(() => fail("clicking the author card showed no note"));
  await check(a.page, a.errors, "the note on another entry's region (en, light, desktop)");
  await shoot(a.page, "other-entry-en-light-desktop");
  await a.page.getByTestId("editor-edit-other").click({ timeout: 10_000 }).catch(() => fail("clicking the author card didn't say it belongs to the author"));
  await a.page.waitForURL((url) => url.pathname.endsWith(`/entries/${author}`), { timeout: 15_000 }).catch(() => fail(`clicking the author card didn't open the author (at ${a.page.url()})`));
  await until("clicking the author card didn't focus the author's Name", async () => (await focusedPath(a.page)) === "name");
  await a.page.mouse.move(2, 2);
  await check(a.page, a.errors, "the field a stega region points at (en, light, desktop)");
  await shoot(a.page, "stega-field-focused-en-light-desktop");
  ok("the author card said whose it is, and its Edit opened the author with Name focused");

  // 4. The author's pane stays on the article (a page that uses the author), and Name focused outlines the author card
  // there (and the byline, the author's name again).
  const usedOn = await frameReady(a.page, "the article from the author");
  await usedOn.locator("aside.author-card h2").first().waitFor({ timeout: 15_000 });
  // Name was focused by the click, as the new form mounted: the form outlines it without being focused again (M17-B's
  // fix of the M17-A verification: the form says so itself, and the pane sends it again once the overlay listens).
  if ((await focusedPath(a.page)) !== "name") fail("the author's Name lost the focus");
  await usedOn.locator("#aronia-regions > .aronia-mark-highlight").first().waitFor({ timeout: 10_000 }).catch(() => fail("the author's Name, focused from the page, didn't outline the author card on the article"));
  await usedOn.locator("aside.author-card h2").first().scrollIntoViewIfNeeded();
  await a.page.waitForTimeout(300);
  await check(a.page, a.errors, "a stega region highlighted from the form (en, light, desktop)");
  await shoot(a.page, "stega-field-outlined-en-light-desktop");
  ok("focusing the author's Name outlined the author card on the article that uses it");
  const src = await a.page.getByTestId("preview-frame").getAttribute("src");
  await a.context.close();

  // 5. No marks outside the pane: the published page, and the preview opened in a tab of its own (no admin origin).
  const plain = await browser.newContext({ ...VIEWPORTS.desktop });
  const tab = await plain.newPage();
  for (const p of ["/", path]) {
    await tab.goto(new URL(p, previewSite).href);
    if ((await tab.content()).includes("⁤")) fail(`the published page ${p} carries stega marks`);
  }
  const own = new URL(src);
  const hash = new URLSearchParams(own.hash.slice(1));
  const token = hash.get("token") ?? fail("the preview link has no token");
  hash.delete("admin");
  own.hash = hash.toString();
  await tab.goto(own.href);
  await tab.locator("h1").first().waitFor({ timeout: 15_000 });
  await tab.waitForTimeout(500);
  if ((await tab.content()).includes("⁤")) fail("the preview in a tab of its own (no admin origin) carries stega marks");
  await plain.close();
  ok("the published pages and a preview tab of its own carry no marks");

  // 6. A marked response next to the unmarked one (the preview token; the marks drawn as ⟦address⟧).
  const { stegaSplit } = await import(pathToFileURL(resolve(dirname(fileURLToPath(import.meta.url)), "../packages/preview/dist/stega.js")).href);
  const visible = (value) =>
    typeof value === "string"
      ? stegaSplit(value).map((s) => s.text + (s.address ? `⟦${s.address}⟧` : "")).join("")
      : Array.isArray(value)
        ? value.map(visible)
        : value && typeof value === "object"
          ? Object.fromEntries(Object.entries(value).map(([k, v]) => [k, visible(v)]))
          : value;
  const url = `${host}/api/query/v1/sites/main/resolve?path=${encodeURIComponent(path)}&select=${encodeURIComponent("heading,summary,body,author{name,bio},tags{label}")}`;
  const read = async (stega) => {
    const res = await fetch(url, { headers: { Authorization: `Bearer ${token}`, ...(stega ? { "Aronia-Stega": "1" } : {}) } });
    if (!res.ok) fail(`the resolve read answered ${res.status}: ${await res.text()}`);
    return { headers: { "aronia-stega": res.headers.get("aronia-stega"), vary: res.headers.get("vary") }, body: await res.json() };
  };
  const marked = await read(true);
  const unmarked = await read(false);
  if (marked.headers["aronia-stega"] !== "on" || unmarked.headers["aronia-stega"] !== null) fail(`Aronia-Stega answered ${JSON.stringify([marked.headers, unmarked.headers])}`);
  const clean = (value) => JSON.parse(JSON.stringify(value).replace(MARK, ""));
  if (JSON.stringify(clean(marked.body.entry)) !== JSON.stringify(unmarked.body.entry)) fail("the marked answer, cleaned, isn't the unmarked one");
  const excerpt = (body) => JSON.stringify(body.entry, null, 2);
  const report = [
    `GET /api/query/v1/sites/main/resolve?path=${path}&select=heading,summary,body,author{name,bio},tags{label}`,
    "Authorization: Bearer arp_… (the pane's preview token)",
    "",
    "== With Aronia-Stega: 1 (the marks drawn as ⟦entry:locale:path⟧; on the wire they are invisible characters) ==",
    `Aronia-Stega: ${marked.headers["aronia-stega"]}`,
    `Vary: ${marked.headers.vary}`,
    "",
    excerpt({ entry: visible(marked.body.entry) }),
    "",
    "== Without the header (the same read, unmarked) ==",
    `Aronia-Stega: ${unmarked.headers["aronia-stega"] ?? "(absent)"}`,
    `Vary: ${unmarked.headers.vary}`,
    "",
    excerpt(unmarked.body),
    "",
    `stegaClean(marked) equals unmarked: ${JSON.stringify(clean(marked.body.entry)) === JSON.stringify(unmarked.body.entry)}`,
    "",
  ].join("\n");
  const file = join(out, "marked-response.txt");
  writeFileSync(file, report);
  written.push(file);
  ok(`a marked resolve read cleans to the unmarked one; ${written.length} files in ${out}`);
  return written;
}

/**
 * Preview hints (issue #239) in the browser: an empty article shows the placeholders of its empty fields on the page;
 * clicking one focuses its field, double-click edits a plain-text field in place from empty (typing hides it and the
 * form follows; Escape restores it; Enter saves the typed value), clearing restores it, a rich-text hint focuses its
 * field; the same in Norwegian and dark and at a phone's width. A changeset compared on its pages and its static
 * pictures carry the hint markup but hide it, and published pages have none. Screenshots go to `out`.
 */
export async function hintsFlow({ browser, host, storageState, out, dev, article, previewSite }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const fresh = await browser.newContext({ ...VIEWPORTS.desktop, storageState });
  const freshPage = await fresh.newPage();
  await freshPage.goto(`${host}/admin/`);
  const asOla = caller(host, await sessionToken(freshPage));
  await fresh.close();
  const kit = flowKit({ browser, host, out, asDev, written });
  const { open, check, shoot, until } = kit;
  const MARK = /[\u2064\u200b\u200c\u200d\u2060]/g;
  const clean = (text) => (text ?? "").replace(MARK, "").trim();
  const editorUrl = (id) => `${host}/admin/entries/${id}?locale=en&mode=edit`;
  const frameReady = async (page, what) => {
    await page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(() => fail(`${what}: the preview didn't load`));
    return page.frameLocator('[data-testid="preview-frame"]');
  };
  const headingInput = (page) => page.locator('[data-path="heading"] input');
  const fieldOf = async (id) => (await asDev("GET", `entries/${id}?locale=en`)).fields;

  // A published article whose shared draft empties its text, summary and rich text: it has a page to preview, and its
  // empty fields declare placeholders.
  const stamp = Date.now();
  const made = await asDev("POST", "entries", {
    type: "article", site: "main", locale: "en",
    fields: {
      slug: `hints-${stamp}`, heading: "Hints page", summary: "Temporary summary.", publishedOn: "2026-12-10",
      body: md("Temporary text."), seo: { title: "Hints page", description: null, noIndex: false },
    },
  });
  const id = made.entry.id;
  await asDev("POST", `entries/${id}/publish`, {});
  const publishedPath = (await asDev("GET", `entries/${id}?locale=en`)).sys.url ?? fail("the hints article has no published address");
  await asDev("PATCH", `entries/${id}`, { locale: "en", set: { heading: "", summary: null, body: { type: "doc", attrs: { schemaVersion: 1 }, content: [] } } });
  ok("an article whose draft fields are empty is ready to show hints");

  // 1. English, light: the three places show their hints, with no inline style, and the page is axe and CSP clean.
  const a = await open({ storageState, lang: "en", theme: "light" });
  await a.context.addInitScript(() => {
    window.__aroniaMessages = [];
    window.addEventListener("message", (e) => {
      if (typeof e.data === "object" && e.data !== null && String(e.data.type ?? "").startsWith("aronia:")) window.__aroniaMessages.push(JSON.stringify(e.data).slice(0, 1500));
    });
  });
  await a.page.goto(editorUrl(id));
  await formReady(a.page);
  const site = await frameReady(a.page, "the empty article");
  const paneSrc = await a.page.locator('[data-testid="preview-frame"]').getAttribute("src");
  const hint = (path) => site.locator(`.aronia-hint[data-aronia="${id}:en:${path}"]`);
  for (const [path, text, kind, label] of [
    ["heading", "Give it a heading", "text", "Heading: Give it a heading"],
    ["summary", "Say what it's about in a sentence or two", "text", "Summary: Say what it's about in a sentence or two"],
    ["body", "Start writing, or type / for headings, lists and quotes", "richText", "Text: Start writing, or type / for headings, lists and quotes"],
  ]) {
    await hint(path).waitFor({ timeout: 15_000 }).catch(() => fail(`the ${path} hint didn't show`));
    const seen = await hint(path).evaluate((el) => ({ text: el.textContent, kind: el.getAttribute("data-kind"), aria: el.getAttribute("aria-label"), marker: el.hasAttribute("data-aronia-hint"), style: el.getAttribute("style") }));
    if (seen.text !== text || seen.kind !== kind || seen.aria !== label || !seen.marker || seen.style !== null) fail(`the ${path} hint is ${JSON.stringify(seen)}, not ${JSON.stringify({ text, kind, label })}`);
  }
  if ((await site.locator(".aronia-hint [style], .aronia-hint[style]").count()) !== 0) fail("a hint carries an inline style");
  const hintStyle = await hint("heading").evaluate((el) => {
    const s = getComputedStyle(el);
    return { color: s.color, parentColor: el.parentElement ? getComputedStyle(el.parentElement).color : null, fontStyle: s.fontStyle, line: s.textDecorationLine, lineStyle: s.textDecorationStyle, userSelect: s.userSelect };
  });
  if (hintStyle.fontStyle !== "italic" || !hintStyle.line.includes("underline") || hintStyle.lineStyle !== "dashed" || hintStyle.userSelect !== "none" || hintStyle.color !== hintStyle.parentColor) {
    fail(`a text hint isn't full-strength italic with a dashed underline and no selection: ${JSON.stringify(hintStyle)}`);
  }
  await until("the preview's overlay never heard the editable fields", async () => await site.locator("body").evaluate(() => (window.__aroniaMessages ?? []).some((m) => m.includes('"aronia:fields"'))), 40);
  await check(a.page, a.errors, "field hints in the editor (en, light, desktop)");
  await axeCheck(a.page, "field hints in the preview frame (en, light, desktop)", { frames: true });
  await shoot(a.page, "hints-empty-en-light-desktop", { fullPage: true });
  ok("the empty article's heading, summary and text show their placeholders; axe and CSP clean, in the preview frame too");

  // 2. A click focuses the field; a double-click edits the heading in place from empty, and Escape puts the hint back
  // without its text ever reaching the form or the draft.
  await hint("heading").click();
  await until("clicking the heading hint didn't focus its field", async () => await headingInput(a.page).evaluate((el) => el === document.activeElement), 40);
  const afterHeading = site.locator("h1 + *").first();
  const afterTop = await afterHeading.evaluate((el) => el.getBoundingClientRect().top);
  await hint("heading").dblclick();
  const editing = site.locator("[data-aronia-editing]");
  await editing.waitFor({ state: "attached", timeout: 10_000 }).catch(() => fail("double-clicking the heading hint didn't edit it in place"));
  if ((await editing.evaluate((el) => el.textContent)) !== "") fail("editing from a hint didn't start empty");
  const editingBox = await hint("heading").evaluate((el) => el.getBoundingClientRect().height);
  if (!(editingBox > 0)) fail(`the heading hint collapsed to ${editingBox}px while editing`);
  const afterEditingTop = await afterHeading.evaluate((el) => el.getBoundingClientRect().top);
  if (Math.abs(afterEditingTop - afterTop) > 0.5) fail(`the content after the heading moved from ${afterTop}px to ${afterEditingTop}px while editing`);
  await a.page.keyboard.type("Nope", { delay: 25 });
  await until("the form didn't follow the edit of the heading hint", async () => (await headingInput(a.page).inputValue()) === "Nope", 40);
  await a.page.keyboard.press("Escape");
  await until("Escape didn't restore the heading hint", async () => (await hint("heading").count()) === 1 && (await hint("heading").textContent()) === "Give it a heading", 40);
  const cancelled = await fieldOf(id);
  if (cancelled.heading === "Nope" || cancelled.heading === "Give it a heading") fail(`a cancelled edit changed the draft: ${JSON.stringify(cancelled.heading)}`);
  ok("a click focused Heading; a double-click edited it in place from empty, and Escape restored the hint untouched");

  // 3. Double-click, type and Enter: the form follows the typed value, the draft saves it and the hint leaves the page.
  await hint("heading").dblclick();
  await editing.waitFor({ state: "attached", timeout: 10_000 });
  if ((await editing.evaluate((el) => el.textContent)) !== "") fail("the heading hint didn't start empty the second time");
  const typed = "Hints work in preview";
  await a.page.keyboard.type(typed, { delay: 25 });
  await until("the form's Heading didn't follow the page edit", async () => (await headingInput(a.page).inputValue()) === typed, 40);
  const editingStyle = await hint("heading").evaluate((el) => {
    const s = getComputedStyle(el);
    return { editing: el.hasAttribute("data-aronia-editing"), fontStyle: s.fontStyle, line: s.textDecorationLine, userSelect: s.userSelect };
  });
  if (!editingStyle.editing || editingStyle.fontStyle === "italic" || editingStyle.line.includes("underline") || editingStyle.userSelect === "none") {
    fail(`the hint's style stayed on the text while editing: ${JSON.stringify(editingStyle)}`);
  }
  await shoot(a.page, "hints-edit-heading-en-light-desktop", { fullPage: true });
  await a.page.keyboard.press("Enter");
  await until("the typed heading never reached the draft", async () => (await fieldOf(id)).heading === typed, 60);
  await until("the page's heading didn't show the typed value and lose its hint", async () => clean(await site.locator("h1").first().textContent()) === typed && (await hint("heading").count()) === 0, 60);
  if ((await site.locator("h1").first().locator("[data-aronia-hint]").count()) !== 0) fail("the heading still carries hint markup after a value was typed");
  ok("typing on the hint hid it, the form followed, and Enter saved the heading");

  // 4. Clearing the form restores the hint (no hint text is stored).
  await headingInput(a.page).fill("");
  await until("clearing Heading didn't restore its hint", async () => (await hint("heading").count()) === 1 && (await hint("heading").textContent()) === "Give it a heading", 40);
  await until("clearing Heading didn't reach the draft", async () => (await fieldOf(id)).heading === "", 60);
  const cleared = await fieldOf(id);
  if (cleared.heading === "Give it a heading") fail("the hint text reached the draft");
  await shoot(a.page, "hints-restored-en-light-desktop", { fullPage: true });

  // 5. A rich-text hint focuses its field in the form (its text isn't editable as plain contenteditable).
  await hint("body").click();
  await until("clicking the rich-text hint didn't focus its field", async () => await a.page.locator('[data-testid="rich-text"][data-path="body"]').evaluate((el) => el.contains(document.activeElement)), 40);
  await a.page.mouse.move(2, 2);
  await check(a.page, a.errors, "field hints restored (en, light, desktop)");
  ok("clearing Heading restored its hint; clicking the text hint focused the rich-text field");
  await a.context.close();

  // 6. Norwegian and dark, and a phone.
  const b = await open({ storageState, lang: "nb", theme: "dark" });
  await b.page.goto(editorUrl(id));
  await formReady(b.page);
  const nbSite = await frameReady(b.page, "the empty article in Norwegian");
  const nbHint = nbSite.locator(`.aronia-hint[data-aronia="${id}:en:heading"]`);
  await nbHint.waitFor({ timeout: 15_000 }).catch(() => fail("the Norwegian heading hint didn't show"));
  if ((await nbHint.textContent()) !== "Gi den en overskrift") fail(`the Norwegian hint reads ${JSON.stringify(await nbHint.textContent())}`);
  await check(b.page, b.errors, "field hints (nb, dark, desktop)");
  await axeCheck(b.page, "field hints in the preview frame (nb, dark, desktop)", { frames: true });
  await shoot(b.page, "hints-empty-nb-dark-desktop", { fullPage: true });
  await b.context.close();

  const p = await open({ storageState, lang: "nb", theme: "dark", device: "phone" });
  await p.page.goto(editorUrl(id));
  const phoneSite = await frameReady(p.page, "the phone's empty article");
  const phoneHint = phoneSite.locator(`.aronia-hint[data-aronia="${id}:en:heading"]`);
  await phoneHint.waitFor({ timeout: 15_000 }).catch(() => fail("the phone's heading hint didn't show"));
  if ((await phoneHint.textContent()) !== "Gi den en overskrift") fail(`the phone's Norwegian hint reads ${JSON.stringify(await phoneHint.textContent())}`);
  await check(p.page, p.errors, "field hints (nb, dark, phone)");
  await axeCheck(p.page, "field hints in the preview frame (nb, dark, phone)", { frames: true });
  await shoot(p.page, "hints-empty-nb-dark-phone", { fullPage: true });
  await p.context.close();
  ok("the hints show in Norwegian and dark and at a phone's width, axe and CSP clean, in the preview frame too");

  // 6b. A preview opened in a tab of its own (no admin origin, and no slot in its link) shows hints too.
  const ownUrl = new URL(paneSrc ?? fail("the preview frame has no link"));
  const ownHash = new URLSearchParams(ownUrl.hash.slice(1));
  ownHash.delete("admin");
  ownHash.delete("slot");
  ownUrl.hash = ownHash.toString();
  const ownContext = await browser.newContext({ ...VIEWPORTS.desktop, colorScheme: "light", locale: "en-US" });
  await watch(ownContext);
  const ownPage = await ownContext.newPage();
  const ownErrors = [];
  ownPage.on("console", (m) => m.type() === "error" && !m.text().startsWith("Failed to load resource") && ownErrors.push(m.text()));
  ownPage.on("pageerror", (e) => ownErrors.push(String(e)));
  await ownPage.goto(ownUrl.href);
  const ownHint = ownPage.locator(`.aronia-hint[data-aronia="${id}:en:heading"]`);
  await ownHint.waitFor({ timeout: 30_000 }).catch(() => fail("the preview opened in its own tab didn't show hints"));
  if ((await ownHint.textContent()) !== "Give it a heading") fail(`the own-tab heading hint reads ${JSON.stringify(await ownHint.textContent())}`);
  if (await ownPage.locator("html").evaluate((html) => html.hasAttribute("data-aronia-compare"))) fail("the own-tab preview was treated as a comparison");
  await check(ownPage, ownErrors, "the preview in its own tab (en, light, desktop)");
  await axeCheck(ownPage, "the preview in its own tab (en, light, desktop)", { frames: true });
  await shoot(ownPage, "hints-own-tab-en-light-desktop", { fullPage: true });
  await ownContext.close();
  ok("a preview in a tab of its own shows hints too");

  // 7. A comparison frame hides the hint markup it carries; published pages carry none.
  const compareChangeset = (await asOla("POST", "changesets", { title: "Hints in compare" })).id;
  await asOla("PATCH", `entries/${article}`, { changeset: compareChangeset, locale: "en", set: { summary: "" } });
  const cmp = await open({ storageState, lang: "en", theme: "light" });
  await cmp.page.goto(`${host}/admin/changesets/${compareChangeset}`);
  await cmp.page.getByTestId("compare-view-pages").click({ timeout: 15_000 }).catch(() => {});
  await cmp.page.locator('[data-testid="compare-frame-after"] [data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(() => fail("the review's After frame didn't load"));
  const after = cmp.page.frameLocator('[data-testid="compare-frame-after"] [data-testid="preview-frame"]');
  const compareHint = after.locator(`.aronia-hint[data-aronia="${article}:en:summary"]`);
  await compareHint.waitFor({ state: "attached", timeout: 15_000 }).catch(() => fail("the comparison's After page didn't carry the empty summary's hint"));
  const compareSeen = await after.locator("html").evaluate((html) => ({ marked: html.hasAttribute("data-aronia-compare"), hidden: [...document.querySelectorAll(".aronia-hint")].map((el) => getComputedStyle(el).display) }));
  if (!compareSeen.marked || compareSeen.hidden.length === 0 || compareSeen.hidden.some((display) => display !== "none")) fail(`a comparison frame doesn't hide its hints: ${JSON.stringify(compareSeen)}`);
  await check(cmp.page, cmp.errors, "a review with hints hidden (en, light, desktop)");
  await shoot(cmp.page, "hints-compare-en-light-desktop", { fullPage: true });
  await cmp.context.close();
  await asOla("POST", `changesets/${compareChangeset}/abandon`, {});

  for (const path of ["/", publishedPath]) {
    const published = await (await fetch(`${previewSite}${path}`)).text();
    if (published.includes("aronia-hint") || published.includes("data-aronia-hint")) fail(`the published page ${path} carries hint markup`);
  }
  ok("comparison frames carry hints hidden by their overlay's sheet; published pages carry none");
  ok(`field hints work in the browser; ${written.length} screenshots in ${out}`);
  return written;
}

/**
 * M17-B in the browser: the page follows the form (docs/spec/07-frontend.md#editing-on-the-page). Typing in the
 * article's Heading changes the heading on the pane's page at once, while the autosave's write is held back (so before
 * any refresh could show it); released, the write lands and the refreshed page agrees. Then the same in Norwegian and
 * dark. The heading is put back over the API at the end. Returns the paths written.
 */
export async function pageFollowsFlow({ browser, host, storageState, out, dev, article }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const MARK = /⁤[​‌‍⁠]*⁤?/g;
  const original = (await asDev("GET", `entries/${article}?locale=en`)).fields.heading;
  const until = async (what, test, tries = 80) => {
    for (let i = 0; i < tries; i++) {
      if (await test()) return;
      await new Promise((r) => setTimeout(r, 250));
    }
    fail(what);
  };
  const shoot = async (page, name) => {
    const file = join(out, `${name}.png`);
    await page.screenshot({ path: file });
    written.push(file);
  };
  /** Opens the article's form, holding back the autosave's writes (entries.update) until `release`. */
  const open = async ({ device, theme, lang }) => {
    const context = await browser.newContext({ ...VIEWPORTS[device], colorScheme: theme, locale: lang === "nb" ? "nb-NO" : "en-US", storageState });
    await watch(context);
    // Every frame records the protocol's messages it receives, for the failure's report.
    await context.addInitScript(() => {
      window.__aroniaMessages = [];
      window.addEventListener("message", (e) => {
        if (typeof e.data === "object" && e.data !== null && String(e.data.type ?? "").startsWith("aronia:")) window.__aroniaMessages.push(JSON.stringify(e.data).slice(0, 400));
      });
    });
    const page = await context.newPage();
    const errors = [];
    page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    const held = [];
    let holding = true;
    await page.route(
      (url) => url.pathname === `/api/authoring/v1/entries/${article}`,
      (route) => {
        if (route.request().method() !== "PATCH" || !holding) return route.fallback();
        held.push(route);
      },
    );
    const release = async () => {
      holding = false;
      for (const route of held.splice(0)) await route.fallback();
    };
    await page.goto(`${host}/admin/entries/${article}?locale=en&mode=edit`);
    await formReady(page);
    return { context, page, errors, held, release };
  };
  const headingOnPage = (site) => site.locator("main h1, h1").first().evaluate((h) => h.textContent ?? "");

  // 1. Desktop, English, light: the pane beside the form.
  const a = await open({ device: "desktop", theme: "light", lang: "en" });
  await a.page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(() => fail("the article's preview didn't load"));
  const site = a.page.frameLocator('[data-testid="preview-frame"]');
  await site.locator("h1").first().waitFor({ timeout: 15_000 });
  const before = (await headingOnPage(site)).replace(MARK, "");
  if (before !== original) fail(`the page's heading reads ${JSON.stringify(before)}, not the draft's ${JSON.stringify(original)}`);
  const input = a.page.locator('[data-path="heading"] input');
  await input.click();
  await input.press("End");
  const typed = " – typed live";
  await input.pressSequentially(typed, { delay: 40 });
  const wanted = original + typed;
  // The page shows it while the autosave hasn't been written: no refresh could have.
  const followed = async () => (await headingOnPage(site)).replace(MARK, "") === wanted;
  for (let i = 0; i < 20 && !(await followed()); i++) await new Promise((r) => setTimeout(r, 250));
  if (!(await followed())) {
    const admin = await a.page.evaluate(() => window.__aroniaMessages);
    const inFrame = await site.locator("body").evaluate(() => ({ messages: window.__aroniaMessages, h1: JSON.stringify(document.querySelector("h1")?.innerHTML ?? null) }));
    fail(`the page's heading didn't follow the form (it reads ${JSON.stringify(await headingOnPage(site))}); the admin heard ${JSON.stringify(admin)}; the frame heard ${JSON.stringify(inFrame)}`);
  }
  // The autosave fires and is held: the page shows the typed heading while its write is out.
  await until("the autosave didn't try to write the heading", async () => a.held.length > 0, 40);
  if (!(await followed())) fail("the page's heading went back while the autosave was held");
  const raw = await headingOnPage(site);
  if (!raw.includes("⁤")) fail("the patched heading lost its stega mark");
  const stored = (await asDev("GET", `entries/${article}?locale=en`)).fields.heading;
  if (stored !== original) fail(`the draft changed before the held write was released: ${JSON.stringify(stored)}`);
  ok(`typing in Heading changed the page's heading at once, before the autosave was written (${a.held.length} write(s) held)`);
  await a.page.waitForTimeout(200);
  await shoot(a.page, "page-follows-form-en-light-desktop");
  // Released: the write lands, the stack's change refreshes the page, and it shows the saved value.
  await a.release();
  await until("the held autosave didn't reach the draft", async () => (await asDev("GET", `entries/${article}?locale=en`)).fields.heading === wanted);
  await a.page.waitForTimeout(1500);
  const after = (await headingOnPage(site)).replace(MARK, "");
  if (after !== wanted) fail(`after the refresh the page's heading reads ${JSON.stringify(after)}`);
  await axeCheck(a.page, "the page following the form (en, light, desktop)");
  await cspCheck(a.page, "the page following the form (en, light, desktop)", a.errors);
  ok("released, the autosave landed and the refreshed page agrees with the form");
  await a.context.close();

  // 2. Norwegian and dark (the page and the form side by side need a wide screen).
  const b = await open({ device: "desktop", theme: "dark", lang: "nb" });
  await b.page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(() => fail("the Norwegian preview didn't load"));
  const nbSite = b.page.frameLocator('[data-testid="preview-frame"]');
  await nbSite.locator("h1").first().waitFor({ timeout: 15_000 });
  const field = b.page.locator('[data-path="heading"] input');
  await field.click();
  await field.press("End");
  await field.pressSequentially(" igjen", { delay: 40 });
  await until("the page's heading didn't follow the Norwegian form", async () => (await headingOnPage(nbSite)).replace(MARK, "") === `${wanted} igjen`, 20);
  await b.page.waitForTimeout(200);
  await shoot(b.page, "page-follows-form-nb-dark-desktop");
  ok("in Norwegian and dark, the page's heading followed the form too");
  await b.release();
  await until("the Norwegian pass's autosave didn't reach the draft", async () => (await asDev("GET", `entries/${article}?locale=en`)).fields.heading === `${wanted} igjen`);
  await b.context.close();

  await asDev("PATCH", `entries/${article}`, { locale: "en", set: { heading: original } });
  if ((await asDev("GET", `entries/${article}?locale=en`)).fields.heading !== original) fail("the heading couldn't be put back");
  ok(`the page followed the form; ${written.length} screenshots in ${out}`);
  return written;
}

/**
 * M17-C in the browser: editing on the page. The article's heading is double-clicked in the pane's page and typed into
 * there: the form's Heading row is marked and shows the same text as it is typed; Enter commits, the draft and the
 * refreshed page agree with the form; the summary (multi-line) is edited and committed with Ctrl+Enter; Escape cancels
 * an edit and puts the heading back on the page and in the form; again in Norwegian and dark. Screenshots in `out`.
 */
/**
 * A word in the middle of a paragraph shown in the preview: where to press on it in the window, and the letters around it
 * (nothing a regular expression reads as more than itself).
 */
async function wordIn(page, region) {
  const at = await region.evaluate((el) => {
    const walker = document.createTreeWalker(el, NodeFilter.SHOW_TEXT);
    while (walker.nextNode()) {
      const found = /(\w{2,} )(\w{4,})( \w{2,})/.exec(walker.currentNode.data.slice(3));
      if (!found) continue;
      const from = found.index + 3 + found[1].length;
      const range = document.createRange();
      range.setStart(walker.currentNode, from);
      range.setEnd(walker.currentNode, from + found[2].length);
      const box = range.getBoundingClientRect();
      return { x: box.left + box.width * 0.45, y: box.top + box.height / 2, width: innerWidth, before: found[1], word: found[2], after: found[3] };
    }
    return null;
  });
  if (at === null) fail("the page has no words to press on");
  const frame = await page.getByTestId("preview-frame").boundingBox();
  const scale = frame.width / at.width;
  return { ...at, x: frame.x + at.x * scale, y: frame.y + at.y * scale };
}

export async function pageEditFlow({ browser, host, storageState, out, dev, article }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const MARK = /⁤[​‌‍⁠]*⁤?/g;
  const clean = (text) => (text ?? "").replace(MARK, "").trim();
  const draft = async () => (await asDev("GET", `entries/${article}?locale=en`)).fields;
  const originals = await draft();
  const until = async (what, test, tries = 80) => {
    for (let i = 0; i < tries; i++) {
      if (await test()) return;
      await new Promise((r) => setTimeout(r, 250));
    }
    fail(typeof what === "function" ? await what() : what);
  };
  const shoot = async (page, name) => {
    const file = join(out, `${name}.png`);
    await page.screenshot({ path: file });
    written.push(file);
  };
  const open = async ({ theme, lang }) => {
    const context = await browser.newContext({ ...VIEWPORTS.desktop, colorScheme: theme, locale: lang === "nb" ? "nb-NO" : "en-US", storageState });
    await watch(context);
    await context.addInitScript(() => {
      window.__aroniaMessages = [];
      window.addEventListener("message", (e) => {
        if (typeof e.data === "object" && e.data !== null && String(e.data.type ?? "").startsWith("aronia:")) window.__aroniaMessages.push(JSON.stringify(e.data).slice(0, 1500));
      });
    });
    const page = await context.newPage();
    const errors = [];
    page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    const refreshes = serverCalls(page);
    await page.goto(`${host}/admin/entries/${article}?locale=en&mode=edit`);
    await formReady(page);
    await page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(() => fail("the article's preview didn't load"));
    const site = page.frameLocator('[data-testid="preview-frame"]');
    await site.locator("h1").first().waitFor({ timeout: 15_000 });
    // The overlay heard which fields it may edit.
    await until("the overlay never heard aronia:fields", async () => (await site.locator("body").evaluate(() => window.__aroniaMessages.some((m) => m.includes('"aronia:fields"')))), 40);
    return { context, page, site, errors, refreshes };
  };
  const report = async (page, site) => {
    const admin = await page.evaluate(() => window.__aroniaMessages.slice(-12));
    const inFrame = await site.locator("body").evaluate(() => window.__aroniaMessages.slice(-12));
    return `; the admin heard ${JSON.stringify(admin)}; the frame heard ${JSON.stringify(inFrame)}`;
  };
  const headingInput = (page) => page.locator('[data-path="heading"] input');
  const summaryInput = (page) => page.locator('[data-path="summary"] textarea');
  /** Double-clicks a region of the page and waits for its editor in place. */
  const startEditing = async (page, site, region, what) => {
    await region.dblclick();
    await until(async () => `double-clicking ${what} didn't start an edit in place${await report(page, site)}`, async () => (await site.locator("[data-aronia-editing]").count()) === 1, 20);
    const editor = site.locator("[data-aronia-editing]");
    if ((await editor.getAttribute("role")) !== "textbox") fail(`${what} being edited isn't a textbox`);
    return editor;
  };

  // 1. English, light: the heading edited on the page.
  const a = await open({ theme: "light", lang: "en" });
  const h1 = a.site.locator("h1").first();
  if (clean(await h1.textContent()) !== originals.heading) fail(`the page's heading reads ${JSON.stringify(await h1.textContent())}, not the draft's`);
  const editor = await startEditing(a.page, a.site, h1, "the heading");
  if ((await editor.getAttribute("aria-label")) !== "Heading") fail(`the heading's editor is labelled ${JSON.stringify(await editor.getAttribute("aria-label"))}`);
  if ((await editor.textContent()).includes("⁤")) fail("the heading's mark is in the text being edited");
  await a.page.keyboard.press("Control+End");
  const typed = " – edited on the page";
  await a.page.keyboard.type(typed, { delay: 35 });
  const wanted = originals.heading + typed;
  await until(async () => `the form's Heading didn't follow the page (it reads ${JSON.stringify(await headingInput(a.page).inputValue())})${await report(a.page, a.site)}`, async () => (await headingInput(a.page).inputValue()) === wanted, 20);
  if ((await a.page.locator('[data-path="heading"][data-on-page]').count()) !== 1) fail("the Heading row isn't marked while the page edits it");
  ok("double-clicking the heading edits it in place; the form's Heading follows as it is typed and its row is marked");
  await a.page.waitForTimeout(150);
  await shoot(a.page, "edit-heading-in-place-en-light");
  await a.page.keyboard.press("Enter");
  await until("the page's edit never reached the draft", async () => (await draft()).heading === wanted);
  await until(async () => `after the commit the page's heading reads ${JSON.stringify(await h1.textContent())}`, async () => clean(await h1.textContent()) === wanted && (await a.site.locator("[data-aronia-editing]").count()) === 0);
  // The refresh after the commit: still the same text, and the mark back in it.
  await a.page.waitForTimeout(1500);
  if (clean(await h1.textContent()) !== wanted) fail(`after the refresh the page's heading reads ${JSON.stringify(await h1.textContent())}`);
  if (!(await h1.textContent()).includes("⁤")) fail("the heading lost its stega mark after the edit");
  if ((await headingInput(a.page).inputValue()) !== wanted) fail("the form's Heading doesn't agree with the page after the refresh");
  if ((await a.page.locator('[data-path="heading"][data-on-page]').count()) !== 0) fail("the Heading row stayed marked after the commit");
  ok("Enter committed: the draft, the refreshed page and the form agree");
  await shoot(a.page, "edit-heading-committed-en-light");

  // 2. The summary (multi-line): Enter is a new line there, Ctrl+Enter commits.
  const summary = a.site.locator("p.summary").first();
  await startEditing(a.page, a.site, summary, "the summary");
  await a.page.keyboard.press("Control+End");
  const more = " Edited on the page too.";
  await a.page.keyboard.type(more, { delay: 25 });
  const wantedSummary = `${originals.summary ?? ""}${more}`.trim();
  await until(async () => `the form's Summary didn't follow (it reads ${JSON.stringify(await summaryInput(a.page).inputValue())})`, async () => (await summaryInput(a.page).inputValue()).trim() === wantedSummary, 20);
  if ((await a.page.locator('[data-path="summary"][data-on-page]').count()) !== 1) fail("the Summary row isn't marked while the page edits it");
  await a.page.waitForTimeout(150);
  await shoot(a.page, "edit-summary-in-place-en-light");
  await a.page.keyboard.press("Control+Enter");
  await until("the summary's edit never reached the draft", async () => ((await draft()).summary ?? "").trim() === wantedSummary);
  await a.page.waitForTimeout(1500);
  if (clean(await summary.textContent()) !== wantedSummary) fail(`after the refresh the page's summary reads ${JSON.stringify(await summary.textContent())}`);
  ok("the summary was edited on the page and committed with Ctrl+Enter; the draft and the page agree");

  // A click puts the caret where it was made and a double-click selects the word, also when the typing starts at once.
  await asDev("PATCH", `entries/${article}`, { locale: "en", set: { body: md("Winter is a good time to prune.\n\nPrune the apple trees while they rest, and leave the cherries until summer.") } });
  await a.page.reload();
  await formReady(a.page);
  await a.page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 });
  await a.page.getByTestId("editor-drawer-close").click();
  for (const [what, path, clicks, gap, wait] of [
    ["one click in the text", "body", 1, 0, 1200],
    ["one click in the text, typed at once", "body", 1, 0, 120],
    ["a slow double-click in the text", "body", 2, 250, 1200],
    ["a fast double-click in the text", "body", 2, 60, 80],
    ["one click in the summary", "summary", 1, 0, 1200],
    ["a double-click in the summary", "summary", 2, 60, 80],
  ]) {
    const flat = (value) => (typeof value === "string" ? value : JSON.stringify(value));
    const was = flat((await draft())[path]);
    const region = path === "body" ? a.site.locator("p", { hasText: "leave the cherries until summer" }).first() : summary;
    await region.scrollIntoViewIfNeeded();
    const spot = await wordIn(a.page, region);
    await a.page.mouse.move(spot.x, spot.y);
    for (let i = 1; i <= clicks; i++) {
      await a.page.mouse.down({ clickCount: i });
      await a.page.mouse.up({ clickCount: i });
      if (i < clicks) await a.page.waitForTimeout(gap);
    }
    await a.page.waitForTimeout(wait);
    await a.page.keyboard.type("Zq", { delay: 40 });
    // One click puts it into the word that was clicked; a double-click puts it in the word's place.
    const wanted = clicks === 2 ? new RegExp(`${spot.before}Zq${spot.after}`) : new RegExp(`${spot.before}(?=\\w*Zq)[\\w]{${spot.word.length + 2}}${spot.after}`);
    await until(async () => `${what} on ${JSON.stringify(spot)}: the draft reads ${flat((await draft())[path]).slice(0, 600)}`, async () => wanted.test(flat((await draft())[path])), 40);
    await a.page.keyboard.press("Escape");
    await a.page.waitForTimeout(400);
    await asDev("PATCH", `entries/${article}`, { locale: "en", set: { [path]: path === "body" ? JSON.parse(was) : was } });
    await a.page.reload();
    await formReady(a.page);
    await a.page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 });
    await a.page.waitForTimeout(800);
  }
  ok("a click on the page put the caret where it was made and a double-click selected the word, slow and fast, in plain and rich text");
  if (!(await headingInput(a.page).isVisible())) await a.page.getByTestId("editor-drawer-toggle").click();
  await headingInput(a.page).waitFor({ timeout: 10_000 });

  // 3. Escape cancels: the page and the form go back to the heading as it was.
  await startEditing(a.page, a.site, h1, "the heading again");
  await a.page.keyboard.press("Control+End");
  await a.page.keyboard.type(" (not this)", { delay: 25 });
  await until(async () => `the form didn't follow the edit before Escape (it reads ${JSON.stringify(await headingInput(a.page).inputValue())})${await report(a.page, a.site)}`, async () => (await headingInput(a.page).inputValue()) === `${wanted} (not this)`, 20);
  await a.page.keyboard.press("Escape");
  await until(async () => `Escape didn't put the page's heading back (it reads ${JSON.stringify(await h1.textContent())})`, async () => clean(await h1.textContent()) === wanted, 20);
  await until("Escape didn't put the form's Heading back", async () => (await headingInput(a.page).inputValue()) === wanted, 20);
  await a.page.waitForTimeout(2000);
  if ((await draft()).heading !== wanted) fail(`after Escape the draft's heading is ${JSON.stringify((await draft()).heading)}`);
  ok("Escape cancelled the edit: the page, the form and the draft keep the heading as it was");

  // 3b. A refresh that lands while the heading is edited keeps what is typed (#999): a small edit is committed and the
  // refresh's /_serverFn response is held, then the next edit starts and types two characters, the response is
  // released, and the rest is typed. Done once appending to the heading and once with the text cleared first.
  const holdRefresh = async () => {
    const matcher = (url) => url.pathname.startsWith("/_serverFn");
    let releaseHeld;
    const held = new Promise((resolve) => (releaseHeld = resolve));
    let heldRoute = null;
    let done = false;
    const handler = async (route) => {
      const request = route.request();
      if (done || heldRoute !== null || request.frame() === a.page.mainFrame()) {
        await route.continue();
        return;
      }
      heldRoute = route;
      releaseHeld(route);
    };
    await a.page.route(matcher, handler);
    let waiting = null;
    const wait = () =>
      (waiting ??= new Promise((resolve, reject) => {
        const timer = setTimeout(() => reject(new Error("the preview frame made no /_serverFn request to hold")), 30_000);
        held.then((route) => {
          clearTimeout(timer);
          resolve(route);
        });
      }));
    const release = async () => {
      const route = await wait();
      done = true;
      const url = route.request().url();
      const response = a.page.waitForResponse((res) => res.url() === url && res.request().frame() !== a.page.mainFrame(), { timeout: 30_000 });
      await route.continue();
      await response;
      await a.page.unroute(matcher, handler);
      await a.refreshes.settled("the refresh released during the edit");
    };
    return { wait, release };
  };
  const editDuringRefresh = async (what, { clear, first, rest }) => {
    // A small committed edit whose refresh is held.
    await startEditing(a.page, a.site, h1, `${what}: the edit before`);
    await a.page.keyboard.press("Control+End");
    await a.page.keyboard.type("!", { delay: 25 });
    const beforeEdit = clean(await h1.textContent());
    const hold = await holdRefresh();
    await a.page.keyboard.press("Enter");
    await hold.wait();
    // The next edit starts while the refresh is under way, and types two characters before its render lands.
    await startEditing(a.page, a.site, h1, what);
    if (clear) {
      await a.page.keyboard.press("Control+A");
      await a.page.keyboard.press("Backspace");
    } else {
      await a.page.keyboard.press("Control+End");
    }
    await a.page.keyboard.type(first, { delay: 25 });
    await hold.release();
    await a.page.keyboard.type(rest, { delay: 25 });
    const expected = clear ? `${first}${rest}` : `${beforeEdit}${first}${rest}`;
    await until(async () => `${what}: typing during a refresh left the page's heading as ${JSON.stringify(await h1.textContent())}`, async () => clean(await h1.textContent()) === expected, 20);
    await a.page.keyboard.press("Enter");
    await until(async () => `${what}: the edit typed during a refresh never reached the draft (it has ${JSON.stringify((await draft()).heading)})`, async () => (await draft()).heading === expected, 40);
    await until(async () => `${what}: after the commit the page's heading reads ${JSON.stringify(await h1.textContent())}`, async () => clean(await h1.textContent()) === expected && (await a.site.locator("[data-aronia-editing]").count()) === 0, 40);
    await a.refreshes.settled(`${what}: the page after the edit typed during a refresh`);
    return expected;
  };
  await editDuringRefresh("typing the end of the heading during a refresh", { clear: false, first: ", ", rest: "then here" });
  await editDuringRefresh("typing a cleared heading during a refresh", { clear: true, first: "Ne", rest: "w title" });
  ok("a refresh that landed while the heading was edited kept the typed characters and the caret, after appending and after clearing it first");
  // Back to the heading the following steps expect, and let its refresh settle.
  await asDev("PATCH", `entries/${article}`, { locale: "en", set: { heading: wanted } });
  await until(async () => `the heading wasn't put back (it reads ${JSON.stringify(await h1.textContent())})`, async () => clean(await h1.textContent()) === wanted, 40);
  await a.refreshes.settled("the page after the heading was put back");

  // 4. Links in the pane (M17-C3): a plain click follows a link, as on the site, and the form follows the page; on a
  // link that holds a field a hint says how to reach it, and Alt-click opens its field without following the link.
  const framePath = () => a.page.getByTestId("preview-frame").getAttribute("data-showing");
  // A link to another page of the site (the breadcrumbs' or the header's).
  const articlePath = (await asDev("GET", `entries/${article}?locale=en`)).sys.url;
  const crumb = a.site.locator(`nav.breadcrumbs a[href^="/"]:not([href="${articlePath}"]), header a[href^="/"]:not([href="${articlePath}"])`).first();
  const crumbHref = await crumb.getAttribute("href");
  // The breadcrumb is a plain link (a full-page navigation): the refreshes after the edits above finish first (#30).
  await a.refreshes.settled("the page after the edits on it");
  await crumb.click();
  await until(async () => `a click on the breadcrumb (${crumbHref}) didn't follow it in the pane (the pane shows ${JSON.stringify(await framePath())})${await report(a.page, a.site)}`, async () => (await framePath())?.trim() === crumbHref, 40);
  await until(async () => `the form didn't follow the page to ${crumbHref} (the admin is at ${a.page.url()})`, async () => !a.page.url().includes(article), 40);
  ok(`a plain click on a breadcrumb in a region-filled page follows it (${crumbHref}), and the editor opens that page's form`);
  const listed = a.site.locator("ul.cards a[data-aronia]").first();
  await listed.waitFor({ timeout: 15_000 });
  const listedRef = await listed.getAttribute("data-aronia");
  const listedEntry = listedRef.split(":")[0];
  await listed.hover();
  const hint = a.site.locator("#aronia-regions > .aronia-link-hint[data-on]");
  await until("no hint showed beside a link that holds a field", async () => (await hint.count()) === 1, 20);
  if (!/click to open its field$/.test((await hint.textContent()) ?? "")) fail(`the link's hint reads ${JSON.stringify(await hint.textContent())}`);
  await a.page.waitForTimeout(300);
  await shoot(a.page, "link-hint-en-light");
  await listed.click({ modifiers: ["Alt"] });
  // It is another entry's: the bar says so, and its button goes there.
  await a.page.getByTestId("editor-edit-other").click({ timeout: 10_000 }).catch(async () => fail(`Alt-click on the listed article didn't say whose it is${await report(a.page, a.site)}`));
  await until(async () => `Edit on the listed article's note didn't open its form (the admin is at ${a.page.url()})${await report(a.page, a.site)}`, async () => a.page.url().includes(listedEntry), 40);
  await formReady(a.page);
  await until("Alt-click didn't focus the article's Heading", async () => await headingInput(a.page).evaluate((el) => el === document.activeElement), 20);
  // The form opened through aronia:focus for the article's Heading, not by following the link (the pane may then load
  // the article's own page, as opening any routed entry does).
  const heard = await a.page.evaluate(() => window.__aroniaMessages);
  if (!heard.some((m) => m.includes('"aronia:focus"') && m.includes(listedEntry) && m.includes('"heading"'))) fail(`Alt-click didn't send aronia:focus for the article's Heading; the admin heard ${JSON.stringify(heard.slice(-8))}`);
  ok("Alt-click on a link that holds another entry's field says whose it is through aronia:focus, not by following the link, and Edit opens the field there");
  await shoot(a.page, "link-alt-click-en-light");
  await axeCheck(a.page, "editing on the page (en, light)");
  await cspCheck(a.page, "editing on the page (en, light)", a.errors);
  await a.context.close();

  // 5. Norwegian and dark.
  const b = await open({ theme: "dark", lang: "nb" });
  const nbHeading = b.site.locator("h1").first();
  const nbEditor = await startEditing(b.page, b.site, nbHeading, "the heading (Norwegian)");
  const nbLabel = await nbEditor.getAttribute("aria-label");
  await b.page.keyboard.press("Control+End");
  await b.page.keyboard.type(" igjen", { delay: 35 });
  await until("the Norwegian form's Heading didn't follow the page", async () => (await headingInput(b.page).inputValue()) === `${wanted} igjen`, 20);
  const row = await b.page.locator('[data-path="heading"] [data-testid="field-on-page"]').textContent();
  if (row !== "Redigeres på siden") fail(`the Norwegian row says ${JSON.stringify(row)}`);
  await b.page.waitForTimeout(150);
  await shoot(b.page, "edit-heading-in-place-nb-dark");
  await b.page.keyboard.press("Enter");
  await until("the Norwegian pass's edit never reached the draft", async () => (await draft()).heading === `${wanted} igjen`);
  ok(`in Norwegian and dark the heading was edited on the page too (its editor labelled ${JSON.stringify(nbLabel)})`);
  await axeCheck(b.page, "editing on the page (nb, dark)");
  await cspCheck(b.page, "editing on the page (nb, dark)", b.errors);
  await b.context.close();

  await asDev("PATCH", `entries/${article}`, { locale: "en", set: { heading: originals.heading, summary: originals.summary ?? null, body: originals.body ?? null } });
  const back = await draft();
  if (back.heading !== originals.heading) fail("the heading couldn't be put back");
  ok(`editing on the page works; ${written.length} screenshots in ${out}`);
  return written;
}

/**
 * Follows the server-function calls (`/_serverFn`, the loaders a preview refresh re-runs through `router.invalidate()`)
 * that a page's preview frame makes. A full-page navigation or reload of the frame while one is in
 * flight aborts it, and the route's error boundary logs "Failed to fetch" (issue #30), so a test waits with
 * `settled` before one: until no call is in flight and none started for `quiet` ms (longer than the bridge's 150 ms
 * debounce), and with `after` (a `mark()` taken before an edit) until a call started after it has finished too, since
 * the stream's change event, and so the refresh, can come after the edit's patch has already shown in the page.
 */
function serverCalls(page) {
  const ours = (request) => request.frame() !== page.mainFrame() && new URL(request.url()).pathname.startsWith("/_serverFn");
  const pending = new Set();
  let seq = 0;
  let finished = 0;
  let lastActivity = 0;
  let aborted = 0;
  const started = new Map();
  page.on("request", (request) => {
    if (!ours(request)) return;
    pending.add(request);
    started.set(request, ++seq);
    lastActivity = Date.now();
  });
  const done = (request) => {
    if (!pending.delete(request)) return;
    finished = Math.max(finished, started.get(request));
    started.delete(request);
    lastActivity = Date.now();
  };
  page.on("requestfinished", done);
  page.on("requestfailed", done);
  page.on("requestfailed", (request) => ours(request) && request.failure()?.errorText === "net::ERR_ABORTED" && aborted++);
  return {
    mark: () => seq,
    /** How many of the frame's server calls were cut off, by the frame going away under them. */
    aborted: () => aborted,
    settled: async (what, { after = null, quiet = 500, timeout = 30_000 } = {}) => {
      const from = Date.now();
      for (;;) {
        const now = Date.now();
        const refreshed = after === null || finished > after;
        if (refreshed && pending.size === 0 && now - Math.max(lastActivity, from) >= quiet) return;
        if (now - from > timeout) fail(`${what}: the preview didn't settle (${pending.size} server call(s) in flight${refreshed ? "" : ", no refresh after the edit"})`);
        await new Promise((r) => setTimeout(r, 50));
      }
    },
  };
}

/**
 * M14-A in the browser: the Content section's page tree (en light and nb dark, with statuses and a lease), a keyboard
 * move and a drag move, Move to…, New child page with the allowed types, a type's list with filters, a delete and the
 * deleted filter with Restore, the tree in changeset mode and at phone width; then the preview carry-overs: an image
 * uploaded in place and never published showing in the preview (an asset URL bound to the preview token), the pane
 * hearing a client-side navigation, and two tabs on different layers keeping their own preview. Each page is checked
 * with axe and for CSP violations; every move and write is checked over the API. Returns the paths written.
 */
export async function m14aFlow({ browser, host, storageState, out, kari, dev, work, article, previewSite }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  // Ola's own token, fresh (the session's tokens last minutes; the flows before this one took a while).
  const fresh = await browser.newContext({ storageState });
  const freshPage = await fresh.newPage();
  await freshPage.goto(`${host}/admin/`);
  const asOla = caller(host, await sessionToken(freshPage));
  await fresh.close();
  const asKari = caller(host, kari);
  const open = async ({ lang = "en", theme = "light", device = "desktop", working = null } = {}) => {
    const context = await browser.newContext({ ...VIEWPORTS[device], colorScheme: theme, locale: lang === "nb" ? "nb-NO" : "en-US", storageState });
    await watch(context);
    if (working) await context.addInitScript((id) => sessionStorage.setItem("aronia:working-in", id), working);
    const page = await context.newPage();
    const errors = [];
    page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    return { context, page, errors };
  };
  const check = async (page, errors, label) => {
    await quiet(page);
    await page.waitForTimeout(250);
    await axeCheck(page, label);
    await cspCheck(page, label, errors);
  };
  const shoot = async (target, name, options = {}) => {
    const file = join(out, `${name}.png`);
    await target.screenshot({ path: file, ...options });
    written.push(file);
  };
  const until = async (what, test, tries = 80) => {
    for (let i = 0; i < tries; i++) {
      if (await test()) return;
      await new Promise((r) => setTimeout(r, 250));
    }
    fail(what);
  };
  const top = (await asDev("GET", "sites/main/tree?depth=0&limit=20")).items;
  const home = top.find((n) => n.title === "Welcome") ?? top[0] ?? fail("the site has no top-level page");
  const children = async (root, changeset = null) =>
    (await asDev("GET", `sites/main/tree?root=${root}&depth=1&limit=200${changeset ? `&changeset=${changeset}` : ""}`)).items.filter((n) => n.depth === 1);
  const byTitle = async (root, title, changeset = null) => (await children(root, changeset)).find((n) => n.title === title) ?? fail(`no page "${title}" under ${root}`);
  const about = await byTitle(home.id, "About us");
  const hours = await byTitle(home.id, "Opening hours");
  const contact = await byTitle(home.id, "Contact");

  // Statuses per locale and a lease: About us gets a Norwegian draft; Kari has Opening hours open in a form.
  await fetch(`${host}/api/authoring/v1/entries/${about.id}/locales`, {
    method: "POST",
    headers: { Authorization: `Bearer ${dev}`, "Content-Type": "application/json" },
    body: JSON.stringify({ locale: "nb", fields: { slug: "om-oss", heading: "Om oss" } }),
  });
  await asKari("POST", `entries/${hours.id}/leases`, { locale: "en" });

  const tree = stageTree;
  const row = treeRow;
  const openTree = async (page, lang = "en") => {
    await page.goto(`${host}/admin/content`);
    await tree(page).waitFor({ timeout: 15_000 });
    await row(page, home.title).waitFor({ timeout: 15_000 });
    if ((await row(page, home.title).getAttribute("aria-expanded")) !== "true") {
      await row(page, home.title).getByRole("button", { name: lang === "nb" ? /^Vis undersider/ : /^Expand child pages/ }).click();
    }
    await row(page, "About us").waitFor({ timeout: 15_000 });
  };

  // 1. The tree in English, light: types, each locale's status, Kari's lease.
  const a = await open();
  await openTree(a.page);
  const sections = [...(await a.page.getByRole("navigation", { name: "More sections" }).getByRole("link").allTextContents())];
  if (sections.join("|") !== "Forms|Opening hours|Statistics|People|System") fail(`the panel's sections aren't Forms, Opening hours, Statistics, People, System: ${sections.join(", ")}`);
  const also = (await a.page.getByTestId("also-on-site").locator(".nav-list").first().locator(".nav-link").allInnerTexts()).map((s) => s.trim());
  for (const name of ["Article", "Author", "Media", "Site settings"]) if (!also.includes(name)) fail(`Also on the site doesn't list ${name}: ${also.join(", ")}`);
  await row(a.page, "Opening hours").getByText("Being edited by Kari Nordmann").waitFor({ timeout: 10_000 }).catch(() => fail("Kari's lease doesn't show on Opening hours"));
  await row(a.page, "About us").getByText(/Norwegian Bokmål: Not published/).waitFor({ timeout: 10_000 }).catch(() => fail("About us doesn't show its Norwegian draft"));
  await check(a.page, a.errors, "page tree (en, light, desktop)");
  await shoot(a.page, "tree-en-light-desktop", { fullPage: true });
  ok("the page tree shows each page's type, each locale's status and Kari's lease");

  // A published page's move in the shared draft asks first, listing the addresses that change (M14-A2).
  const confirmMove = async (page, what, shot = null) => {
    const asked = page.getByTestId("move-confirmation");
    await asked.waitFor({ timeout: 10_000 }).catch(() => fail(`${what}: the move of a published page didn't ask first`));
    if (shot) {
      await check(page, a.errors, `${shot} (move confirmation)`);
      await shoot(page, shot);
    }
    await asked.getByTestId("move-confirm-routes").click();
    await asked.waitFor({ state: "detached", timeout: 15_000 });
  };

  // 2. A keyboard move: Contact up one place with Alt+Up (confirmed: it is published), focus staying on it.
  const before = (await children(home.id)).map((n) => n.id);
  const at = before.indexOf(contact.id);
  if (at < 1) fail(`Contact is first under ${home.title}: nothing to move it above`);
  await row(a.page, "Contact").focus();
  await a.page.keyboard.press("Alt+ArrowUp");
  await confirmMove(a.page, "Alt+Up on Contact", "move-confirm-en-light-desktop");
  await until("Alt+Up didn't move Contact up a place", async () => (await children(home.id)).map((n) => n.id).indexOf(contact.id) === at - 1);
  await a.page.getByTestId("tree-announcer").filter({ hasText: /^Contact: moved before/ }).waitFor({ timeout: 10_000 }).catch(() => fail("the move wasn't announced"));
  await until("focus didn't stay on Contact after the move", async () => (await a.page.evaluate(() => document.activeElement?.getAttribute("aria-label")))?.startsWith("Contact"));
  ok("Alt+Up moved Contact up among its siblings (entries.move with before), announced, focus kept");

  // 3. A drag move: Opening hours dropped on About us goes under it.
  const source = row(a.page, "Opening hours");
  const target = row(a.page, "About us");
  const from = await source.locator(".tree-drag").boundingBox();
  const to = await target.boundingBox();
  if (!from || !to) fail("the rows have no boxes to drag between");
  await a.page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
  await a.page.mouse.down();
  await a.page.mouse.move(from.x + 20, from.y + 10, { steps: 4 });
  await a.page.mouse.move(to.x + to.width / 2, to.y + to.height / 2, { steps: 12 });
  await a.page.waitForTimeout(300);
  await shoot(a.page, "tree-drag-en-light-desktop");
  await a.page.mouse.up();
  await confirmMove(a.page, "dragging Opening hours");
  await until("dropping Opening hours on About us didn't move it under About us", async () => (await children(about.id)).some((n) => n.id === hours.id));
  ok("dragging Opening hours onto About us moved it under About us");

  // 4. Move to…: Contact under About us, at the end.
  await row(a.page, "Contact").getByRole("button", { name: "Actions for Contact" }).click();
  await a.page.getByRole("menuitem", { name: "Move to…" }).click();
  const dialog = a.page.getByTestId("move-dialog");
  await dialog.locator("label.radio-card", { hasText: "About us · Landing page" }).click();
  await dialog.getByRole("button", { name: /At the end/ }).waitFor({ timeout: 10_000 });
  await check(a.page, a.errors, "Move to… (en, light, desktop)");
  await shoot(a.page, "move-to-en-light-desktop");
  await dialog.getByTestId("move-confirm").click();
  await confirmMove(a.page, "Move to… for Contact", "move-confirm-routes-en-light-desktop");
  await until("Move to… didn't put Contact under About us", async () => (await children(about.id)).some((n) => n.id === contact.id));
  ok("Move to… put Contact under About us");

  // 5. New child page under Welcome: the types the tree rules allow there, then the create step with the parent fixed.
  await row(a.page, home.title).getByRole("button", { name: `Actions for ${home.title}` }).click();
  await a.page.getByRole("menuitem", { name: "New child page…" }).click();
  const choice = a.page.getByTestId("new-entry-types");
  await choice.waitFor({ timeout: 10_000 });
  const offered = await choice.locator(".radio-label").allTextContents();
  if (offered.join("|") !== "Landing page|Journal") fail(`New child page offered ${offered.join(", ")}, not Landing page and Journal`);
  await check(a.page, a.errors, "New child page (en, light, desktop)");
  await shoot(a.page, "new-child-en-light-desktop");
  await choice.getByRole("button", { name: "Next" }).click();
  const step = a.page.getByTestId("create-step");
  await step.getByTestId("create-fixed-parent").filter({ hasText: home.title }).waitFor({ timeout: 10_000 });
  await step.getByRole("textbox", { name: /Heading/ }).fill("Plant swap");
  await step.getByRole("button", { name: "Create" }).click();
  await a.page.waitForURL(/\/admin\/entries\/[0-9a-f-]+/, { timeout: 15_000 });
  const swapId = new URL(a.page.url()).pathname.split("/").pop();
  const swap = await asDev("GET", `entries/${swapId}?locale=en`);
  if (swap.sys.parent !== home.id || swap.type !== "landingPage") fail(`the new page isn't a landing page under ${home.title}: ${JSON.stringify(swap.sys)}`);
  ok("New child page offered the allowed types, made the page under Welcome and opened it in the editor");

  // 6. A type's list with filters: articles with draft changes, by title.
  await a.page.goto(`${host}/admin/content/types/article?status=changed&sort=title`);
  await a.page.getByTestId("type-list").waitFor({ timeout: 15_000 });
  if ((await a.page.getByRole("columnheader", { name: /Title/ }).getAttribute("aria-sort")) !== "ascending") fail("the list isn't sorted by title");
  await a.page.locator("label.checkbox", { hasText: "Edited by me" }).click();
  await a.page.waitForURL(/mine=/, { timeout: 10_000 });
  await a.page.locator("label.checkbox", { hasText: "Edited by me" }).click();
  await a.page.getByTestId("type-list").waitFor({ timeout: 15_000 });
  await check(a.page, a.errors, "type list with filters (en, light, desktop)");
  await shoot(a.page, "type-list-filters-en-light-desktop", { fullPage: true });
  ok("the article list sorts by title and filters by status and who edited, in the address");

  // One section of the tree as a list: searched in the panel, with New page in the bar, and its order one link away.
  await a.page.goto(`${host}/admin/content?under=${home.id}&sort=title`);
  const sectionRows = a.page.getByTestId("section-list").locator("tbody tr");
  await sectionRows.first().waitFor({ timeout: 15_000 });
  const inSection = await sectionRows.count();
  await check(a.page, a.errors, "a section as a list (en, light, desktop)");
  await shoot(a.page, "section-list-en-light-desktop");
  await a.page.getByTestId("list-search").fill("Plant swap");
  await until("the section's search didn't leave Plant swap alone", async () => (await sectionRows.count()) === 1 && /Plant swap/.test(await sectionRows.first().innerText()));
  if (inSection < 2) fail(`${home.title} has ${inSection} pages in its list`);
  await a.page.reload();
  await until("the search isn't kept on a reload", async () => (await sectionRows.count()) === 1 && (await a.page.getByTestId("list-search").inputValue()) === "Plant swap");
  await a.page.getByRole("button", { name: "New page" }).click();
  await a.page.getByRole("dialog", { name: `New under ${home.title}` }).waitFor({ timeout: 10_000 });
  await a.page.keyboard.press("Escape");
  await a.page.getByRole("link", { name: "Reorder" }).click();
  await a.page.waitForURL(/order=/, { timeout: 10_000 });
  await a.page.goBack();
  await sectionRows.first().waitFor({ timeout: 15_000 });
  ok("a section lists its pages to search, sort and add to, in the address, and its order is one link away");

  // 7. Delete Plant swap after a dry run; it is listed under the deleted filter, and Restore brings it back.
  await openTree(a.page);
  await row(a.page, "Plant swap").getByRole("button", { name: "Actions for Plant swap" }).click();
  await a.page.getByRole("menuitem", { name: "Delete" }).click();
  const action = a.page.getByTestId("entry-action-dialog");
  await action.getByTestId("entry-action-confirm").and(a.page.locator(":not([disabled])")).waitFor({ timeout: 10_000 });
  await action.getByTestId("entry-action-confirm").click();
  await row(a.page, "Plant swap").waitFor({ state: "detached", timeout: 15_000 });
  await a.page.locator("label.checkbox", { hasText: "Show deleted pages" }).click();
  const deleted = a.page.getByTestId("deleted-pages");
  await deleted.getByText("Plant swap").waitFor({ timeout: 15_000 });
  await check(a.page, a.errors, "deleted pages (en, light, desktop)");
  await shoot(a.page, "deleted-en-light-desktop");
  await deleted.getByRole("row").filter({ hasText: "Plant swap" }).getByRole("button", { name: "Restore" }).click();
  await action.getByTestId("entry-action-confirm").and(a.page.locator(":not([disabled])")).waitFor({ timeout: 10_000 });
  await action.getByTestId("entry-action-confirm").click();
  await until("Restore didn't bring Plant swap back", async () => (await asDev("GET", `entries?type=landingPage&deleted=true&limit=100`)).items.every((i) => i.id !== swapId));
  ok("Delete (dry run, then confirmed) took Plant swap out; the deleted filter listed it; Restore brought it back");

  // 7b. An unpublished page moves at once (nothing on the site changes), among published siblings, and keeps that place
  // when it is published (M14-A2: draft sort keys).
  await openTree(a.page);
  const siblingsBefore = (await children(home.id)).map((n) => n.id);
  const swapAt = siblingsBefore.indexOf(swapId);
  if (swapAt < 1) fail(`Plant swap isn't below another page under ${home.title}: ${JSON.stringify(siblingsBefore)}`);
  await row(a.page, "Plant swap").focus();
  await a.page.keyboard.press("Alt+ArrowUp");
  await until("Alt+Up didn't move the unpublished Plant swap up a place", async () => (await children(home.id)).map((n) => n.id).indexOf(swapId) === swapAt - 1);
  if (await a.page.getByTestId("move-confirmation").count()) fail("moving an unpublished page asked for a confirmation");
  const placed = (await children(home.id)).map((n) => n.id);
  await asDev("POST", `entries/${swapId}/publish`, {});
  if ((await children(home.id)).map((n) => n.id).join() !== placed.join()) fail("publishing Plant swap didn't keep its draft place");
  ok("an unpublished page moved among published ones without asking, and kept its place when published");
  await a.context.close();

  // 8. The tree in Norwegian, dark.
  const nb = await open({ lang: "nb", theme: "dark" });
  await openTree(nb.page, "nb");
  await nb.page.getByRole("treegrid", { name: "Sidetre", exact: true }).waitFor({ timeout: 10_000 });
  await nb.page.getByRole("treegrid", { name: "Sider på nettstedet" }).waitFor({ timeout: 10_000 });
  await check(nb.page, nb.errors, "page tree (nb, dark, desktop)");
  await shoot(nb.page, "tree-nb-dark-desktop", { fullPage: true });
  await nb.context.close();

  // 9. Changeset mode: a move recorded in the changeset, the shared tree unchanged.
  const reorg = (await asOla("POST", "changesets", { title: "Spring reorganisation" })).id;
  const c = await open({ working: reorg });
  await openTree(c.page);
  const shared = (await children(home.id)).map((n) => n.id);
  const first = shared[0];
  const firstTitle = (await children(home.id)).find((n) => n.id === first).title;
  await row(c.page, firstTitle).focus();
  await c.page.keyboard.press("Alt+ArrowDown");
  await until("Alt+Down in changeset mode wasn't recorded in the changeset", async () => (await children(home.id, reorg)).map((n) => n.id).indexOf(first) === 1, 40).catch(async (error) => {
    await c.page.screenshot({ path: join(work, "changeset-move-failure.png"), fullPage: true });
    const seen = (await children(home.id, reorg)).map((n) => `${n.title}${n.moved ? "*" : ""}`);
    fail(`${error.message}: shared ${JSON.stringify((await children(home.id)).map((n) => n.title))}, in the changeset ${JSON.stringify(seen)}; changes ${JSON.stringify((await asDev("GET", `changesets/${reorg}`)).entries ?? null)}`);
  });
  if ((await children(home.id)).map((n) => n.id).join() !== shared.join()) fail("the move in changeset mode changed the shared tree");
  await row(c.page, firstTitle).getByText("Moved in this request").waitFor({ timeout: 10_000 }).catch(() => fail("the moved page isn't marked as moved in the changeset"));
  await check(c.page, c.errors, "page tree in changeset mode (en, light, desktop)");
  await shoot(c.page, "tree-changeset-en-light-desktop", { fullPage: true });
  await c.context.close();
  ok("in changeset mode a keyboard move was recorded in the changeset and the shared tree stayed as it was");

  // 10. Phone width: no sideways scrolling, and the panel's tree in rows of 44 px or more; picking a page closes the panel.
  const ph = await open({ device: "phone" });
  await openTree(ph.page);
  await check(ph.page, ph.errors, "page tree (en, light, phone)");
  await shoot(ph.page, "tree-en-light-phone", { fullPage: true });
  const scrolls = () => ph.page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth);
  if (await scrolls()) fail("the page scrolls sideways on a phone");
  await ph.page.getByTestId("panel-toggle").click();
  const phoneTree = panelTree(ph.page);
  await phoneTree.getByRole("row").nth(1).waitFor({ timeout: 15_000 });
  const low = await phoneTree.getByRole("row").evaluateAll((rows) => rows.map((r) => r.getBoundingClientRect().height).filter((h) => h < 44));
  if (low.length > 0) fail(`${low.length} rows of the panel's tree are lower than 44 px on a phone: ${low.join(", ")}`);
  await check(ph.page, ph.errors, "the panel's Site tab (en, light, phone)");
  await shoot(ph.page, "site-tab-en-light-phone");
  await panelRow(ph.page, "About us").click();
  await ph.page.waitForURL(new RegExp(`/admin/entries/${about.id}`), { timeout: 15_000 });
  await ph.page.getByTestId("panel").waitFor({ state: "hidden", timeout: 10_000 }).catch(() => fail("the panel stays open after a page is picked on a phone"));
  await ph.page.getByTestId("preview-frame").waitFor({ timeout: 15_000 });
  await ph.page.goto(`${host}/admin/settings`);
  await ph.page.getByRole("heading", { level: 1 }).first().waitFor({ timeout: 15_000 });
  await ph.context.close();
  ok("at phone width neither tree scrolls sideways, the panel's rows are 44 px or more, and picking a page closes the panel");

  // 10b. The panel's tree at desktop width: the page on the stage is filled, whichever way it was opened.
  const beside = await open();
  // Content chooses the site (`watch`): under All sites the panel has no tree.
  await openTree(beside.page);
  await beside.page.goto(`${host}/admin/entries/${contact.id}?locale=en`);
  await panelRow(beside.page, "Contact").waitFor({ timeout: 15_000 }).catch(() => fail("the panel's tree doesn't open the pages above the page on the stage"));
  await until("the page on the stage isn't marked in the panel's tree", async () => (await panelRow(beside.page, "Contact").getAttribute("aria-current")) === "page", 40);
  await check(beside.page, beside.errors, "the panel's tree beside the page on the stage (en, light, desktop)");
  await shoot(beside.page, "site-tab-en-light-desktop");
  await panelRow(beside.page, "About us").click();
  await beside.page.waitForURL(new RegExp(`/admin/entries/${about.id}`), { timeout: 15_000 });
  await until("the mark didn't follow to About us", async () => (await panelTree(beside.page).locator('[aria-current="page"]').getAttribute("data-key")) === about.id, 40);
  await beside.page.locator('[data-path="heading"] :is(input, textarea)').first().waitFor({ timeout: 15_000 });
  await beside.page.goto(`${host}/admin/settings`);
  await beside.page.getByRole("heading", { level: 1 }).first().waitFor({ timeout: 15_000 });
  await beside.context.close();
  ok("the panel's tree opened the pages above Contact, marked it, and followed to About us when that was picked");

  // 11. The preview: an image uploaded in place, never published, shows through a URL bound to the preview token.
  const editorUrl = (id, extra = "") => `${host}/admin/entries/${id}?locale=en&mode=edit${extra}`;
  const frameReady = async (page, what) => {
    await page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(() => fail(`${what}: the preview didn't load`));
    return page.frameLocator('[data-testid="preview-frame"]');
  };
  const p = await open();
  await p.page.goto(editorUrl(article));
  await formReady(p.page);
  let site = await frameReady(p.page, "the article");
  const file = join(work, "seedlings.png");
  writeFileSync(file, orchard(800, 450, 2.1));
  await p.page.locator('[data-path="hero"] input[type=file]').setInputFiles(file);
  await p.page.locator('[data-path="hero"]').getByText("seedlings.png", { exact: true }).first().waitFor({ timeout: 20_000 }).catch(() => fail("the uploaded image didn't become the lead image"));
  await p.page.locator('[data-path="summary"] textarea, [data-path="summary"] input').first().focus();
  await p.page.locator('[data-testid="save-state"][data-state="saved"]').waitFor({ timeout: 15_000 }).catch(() => fail("the uploaded image wasn't saved"));
  let heroId = (await asDev("GET", `entries/${article}?locale=en`)).fields.hero?.id ?? null;
  if (!heroId) {
    // E2E_ONLY=m14b skips the flow that uploads it in place: an unpublished image of our own as the lead image.
    const blob = await upload(host, olaToken, "seedlings.png", orchard(800, 450, 2.1));
    heroId = (await asOla("POST", "entries", { type: "image", locale: "en", target: "shared", fields: { blob: { sha256: blob.sha256, name: "seedlings.png" } } })).entry.id;
    await asOla("PATCH", `entries/${article}`, { locale: "en", target: "shared", set: { hero: { id: heroId } } });
  }
  const heroAsset = await asDev("GET", `entries/${heroId}`);
  if (heroAsset.sys.status !== "unpublished") fail(`the uploaded image is ${heroAsset.sys.status}, not unpublished`);
  site = await frameReady(p.page, "the article after the upload");
  let imgUrl = "";
  await until("the preview doesn't show the unpublished image", async () => {
    imgUrl = await site.locator("img.hero-image").evaluate((img) => (img.complete && img.naturalWidth > 0 && img.currentSrc.includes("preview=") ? img.currentSrc : "")).catch(() => "");
    return imgUrl !== "";
  }).catch(async (error) => {
    await p.page.screenshot({ path: join(work, "preview-image-failure.png"), fullPage: true });
    const seen = await site.locator("img").evaluateAll((imgs) => imgs.map((img) => ({ cls: img.className, src: img.currentSrc || img.src, complete: img.complete, width: img.naturalWidth }))).catch((e) => String(e));
    fail(`${error.message}: images in the frame ${JSON.stringify(seen)}`);
  });
  const imgResponse = await fetch(imgUrl);
  if (!imgResponse.ok || !/private/.test(imgResponse.headers.get("cache-control") ?? "") || !/no-store/.test(imgResponse.headers.get("cache-control") ?? "")) fail(`the preview image answered ${imgResponse.status} with Cache-Control ${imgResponse.headers.get("cache-control")}`);
  const plain = new URL(imgUrl);
  plain.searchParams.delete("preview");
  if ((await fetch(plain)).status !== 404) fail("the unpublished image is served without the preview grant");
  await site.locator("img.hero-image").scrollIntoViewIfNeeded();
  await p.page.mouse.move(2, 2);
  await check(p.page, p.errors, "preview with an unpublished image (en, light, desktop)");
  await shoot(p.page, "preview-unpublished-image-en-light-desktop");
  ok("an image uploaded in place and never published shows in the preview, private and no-store, and not without the grant");

  // 12. A client-side navigation in the site tells the pane where it is.
  const frame = p.page.frames().find((f) => f.url().startsWith(new URL(previewSite).origin)) ?? fail("no preview frame");
  await frame.evaluate(() => history.pushState({}, "", `${location.pathname}?view=client`));
  await until("the pane didn't hear the client-side navigation", async () => ((await p.page.getByTestId("preview-frame").getAttribute("data-showing")) ?? "").endsWith("?view=client"));
  await p.context.close();
  ok("a client-side navigation in the preview posted aronia:ready with its path");

  // 13. Two tabs on different layers in one browser: each frame keeps its own token (its slot), across refreshes.
  const shared0 = (await asDev("GET", `entries/${article}?locale=en`)).fields.heading;
  const layer = (await asOla("POST", "changesets", { title: "Pruning copy" })).id;
  await asOla("PATCH", `entries/${article}`, { changeset: layer, locale: "en", set: { heading: "Pruning, as the changeset has it" } });
  const two = await open();
  const tabA = two.page;
  const tabB = await two.context.newPage();
  tabB.on("pageerror", (e) => two.errors.push(String(e)));
  const refreshesA = serverCalls(tabA);
  await tabA.goto(editorUrl(article));
  const siteA = await frameReady(tabA, "tab A (shared)");
  await tabB.goto(editorUrl(article, `&changeset=${layer}`));
  const siteB = await frameReady(tabB, "tab B (changeset)");
  // The pane's preview is marked (stega, M17-A): compare the heading without its marks.
  const h1 = async (s) => (await s.locator("h1").first().textContent())?.replace(/\u2064[\u200b\u200c\u200d\u2060]*\u2064?/g, "");
  await until("tab B's preview doesn't show the changeset's heading", async () => (await h1(siteB)) === "Pruning, as the changeset has it");
  // Tab A refreshes after an edit (the stream's change): it must still read the shared drafts, though tab B set its cookies last.
  await tabA.bringToFront();
  const editedA = `${shared0} (shared edit)`;
  const editA = refreshesA.mark();
  await tabA.locator('[data-path="heading"] input').fill(editedA);
  await tabA.locator('[data-path="summary"] textarea, [data-path="summary"] input').first().focus();
  await tabA.locator('[data-testid="save-state"][data-state="saved"]').waitFor({ timeout: 15_000 });
  await until("tab A's preview didn't show its own shared edit", async () => (await h1(siteA)) === editedA);
  // Then tab B refreshes after its own edit, and still reads its changeset.
  await tabB.bringToFront();
  const editedB = "Pruning, as the changeset has it now";
  await tabB.locator('[data-path="heading"] input').fill(editedB);
  await tabB.locator('[data-path="summary"] textarea, [data-path="summary"] input').first().focus();
  await tabB.locator('[data-testid="save-state"][data-state="saved"]').waitFor({ timeout: 15_000 });
  await until("tab B's preview didn't show its changeset edit", async () => (await h1(siteB)) === editedB);
  if ((await h1(siteA)) !== editedA) fail("tab A's preview changed to tab B's layer");
  // Each frame's loads name its own slot (M14-A2), so a cookie the other tab wrote last can't decide what it reads.
  const slotOf = (page) => {
    const f = page.frames().find((x) => x.url().startsWith(new URL(previewSite).origin));
    return f ? new URL(f.url()).searchParams.get("aronia_slot") : null;
  };
  const [slotA, slotB] = [slotOf(tabA), slotOf(tabB)];
  if (!slotA || !slotB || slotA === slotB) fail(`the frames don't name their own slots: ${slotA}, ${slotB}`);
  // A full-page navigation inside tab A's site (a plain link, not the router's) keeps tab A's slot and layer. The
  // heading above arrived by aronia:patch; the refresh after tab A's edit (its loaders) may still be running, and
  // leaving the page now would abort it, which the page logs as an error (issue #30): let it finish first.
  await refreshesA.settled("tab A's refresh after its edit", { after: editA });
  await tabA.bringToFront();
  const frameA = tabA.frames().find((f) => f.url().startsWith(new URL(previewSite).origin)) ?? fail("no frame in tab A");
  await frameA.evaluate(() => {
    const link = document.createElement("a");
    link.href = location.pathname;
    link.textContent = "again";
    document.body.appendChild(link);
    link.click();
  });
  await until("tab A's full-page navigation didn't keep its slot", async () => slotOf(tabA) === slotA && (await h1(tabA.frameLocator('[data-testid="preview-frame"]')).catch(() => null)) === editedA);
  // Tab A once more: a refresh after tab B's (once anything the navigated page asked for has finished, as above).
  await refreshesA.settled("tab A after its full-page navigation");
  await tabA.bringToFront();
  await viewMenu(tabA, "preview-reload");
  const reA = await frameReady(tabA, "tab A reloaded");
  await until("tab A's preview read tab B's layer after a reload", async () => (await h1(reA)) === editedA);
  await shoot(tabA, "preview-two-tabs-a-en-light-desktop");
  await shoot(tabB, "preview-two-tabs-b-en-light-desktop");
  await cspCheck(tabA, "two tabs on different layers", two.errors);
  await two.context.close();
  await asDev("PATCH", `entries/${article}`, { locale: "en", set: { heading: shared0 } });
  await asOla("POST", `changesets/${layer}/abandon`, {});
  // 13. A long section in the panel, scrolled: a move the core refuses says why where the person is, and choosing another
  // layer keeps the scroll. A page at the address a move would give stands in the way.
  const publishedPage = async (parent, slug, heading) => {
    const id = (await asDev("POST", "entries", { type: "landingPage", site: "main", parent, locale: "en", fields: { slug, heading } })).entry.id;
    await asDev("POST", `entries/${id}/publish`, {});
    return id;
  };
  const section = await publishedPage(home.id, "plant-stories", "Plant stories");
  for (let n = 1; n <= 30; n++) await publishedPage(section, `story-${n}`, `Story ${n}`);
  const archive = await publishedPage(home.id, "story-archive", "Story archive");
  await publishedPage(archive, "story-30", "An older story");
  const long = await open();
  await openTree(long.page);
  // An article isn't in the tree, so the panel keeps the tree and doesn't scroll to the page on the stage.
  await long.page.goto(editorUrl(article));
  await panelRow(long.page, "Plant stories").getByRole("button", { name: /^Expand child pages/ }).click();
  await panelRow(long.page, "Story 30").focus();
  await long.page.keyboard.press("Control+x");
  await panelRow(long.page, "Story archive").focus();
  await long.page.keyboard.press("Control+v");
  const refusal = long.page.getByTestId("tree-notice");
  await refusal.waitFor({ timeout: 15_000 }).catch(() => fail("a refused move says nothing in the panel"));
  const seen = await refusal.evaluate((el) => {
    const at = el.getBoundingClientRect();
    const panel = el.closest(".side-panel-body").getBoundingClientRect();
    const row = document.activeElement.getBoundingClientRect();
    const foot = el.closest(".tree-foot").getBoundingClientRect();
    return {
      scrolled: el.closest(".side-panel-body").scrollTop,
      within: at.top >= panel.top && at.bottom <= Math.min(panel.bottom, window.innerHeight),
      onTop: el.contains(document.elementFromPoint(at.left + at.width / 2, at.top + at.height / 2)),
      rowClear: row.bottom <= foot.top || row.top >= foot.bottom,
      row: [document.activeElement.getAttribute("aria-label"), document.activeElement.tagName, ...[row.top, row.bottom, foot.top, foot.bottom].map(Math.round)],
    };
  });
  if (seen.scrolled === 0) fail("the panel isn't scrolled, so this proves nothing about a refused move there");
  if (!seen.within || !seen.onTop) fail(`the refused move's notice isn't in view in the scrolled panel: ${JSON.stringify(seen)}`);
  if (!seen.rowClear) fail(`the refused move's notice covers the row with the focus: ${JSON.stringify(seen)}`);
  const why = (await refusal.locator(".notice p").allInnerTexts()).slice(1);
  const spoken = await long.page.getByTestId("panel-tree-announcer").textContent();
  if (!spoken.startsWith("Couldn't move Story 30") || !why[0] || !spoken.includes(why[0].replace(/[.\s]+$/, ""))) fail(`the live region doesn't say why the move was refused: "${spoken}", the notice says ${JSON.stringify(why)}`);
  await check(long.page, long.errors.filter((e) => !/status of 4\d\d/.test(e)), "a refused move in the scrolled panel (en, light, desktop)");
  await shoot(long.page, "tree-refused-panel-en-light-desktop");
  await refusal.getByRole("button", { name: "Close" }).click();
  await until("focus didn't go to the page the refusal was about", async () => (await long.page.evaluate(() => document.activeElement?.getAttribute("aria-label")))?.startsWith("Story 30"), 20);
  await long.page.keyboard.press("Escape");
  const topOf = () => panelRow(long.page, "Story 25").evaluate((el) => el.getBoundingClientRect().top);
  const was = await topOf();
  const another = (await asOla("POST", "changesets", { title: "Stories in order" })).id;
  await long.page.getByTestId("working-in").click();
  await long.page.getByRole("menuitemradio").filter({ hasText: "Stories in order" }).click();
  await framed(long.page, another).waitFor({ timeout: 15_000 });
  await panelRow(long.page, "Story 25").waitFor({ timeout: 15_000 });
  await until("another layer doesn't keep where the panel was scrolled to", async () => Math.abs((await topOf()) - was) < 40, 20);
  await long.context.close();
  await asOla("POST", `changesets/${another}/abandon`, {});
  ok("a refused move showed why at the edge of the scrolled panel and in the live region, and another layer kept the scroll");

  ok(`two tabs on different layers kept their own previews across refreshes; ${written.length} screenshots in ${out}`);
  return written;
}

/** A PNG whose header claims `width`×`height` with no image data: the core refuses it before decoding (ImageLimits). */
function claimingPng(width, height) {
  const real = png(1, 1, () => [0, 0, 0]);
  // The 1×1 PNG's IHDR with the claimed size and its CRC again.
  const out = Buffer.from(real);
  out.writeUInt32BE(width, 16);
  out.writeUInt32BE(height, 20);
  const crcTable = Array.from({ length: 256 }, (_, n) => {
    let c = n;
    for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
    return c >>> 0;
  });
  let c = 0xffffffff;
  for (const b of out.subarray(12, 29)) c = crcTable[(c ^ b) & 0xff] ^ (c >>> 8);
  out.writeUInt32BE((c ^ 0xffffffff) >>> 0, 29);
  return out;
}

/** Noise that doesn't compress: a PNG about `width`×`height`×3 bytes, big enough for an upload's progress to show. */
function noisePng(width, height) {
  const bytes = randomBytes(width * height * 3);
  return png(width, height, (x, y) => {
    const at = (y * width + x) * 3;
    return [bytes[at], bytes[at + 1], bytes[at + 2]];
  });
}

/**
 * M14-B: the media library (a grid with thumbnails in both languages and themes, an unpublished image among them, files
 * dropped on the page with their progress and the core's refusal of one), an asset's form (the focal point moved with
 * the keyboard and saved, the video and audio players with seeking and an unplayable format, where used), the asset
 * picker's thumbnails, global search (Ctrl-K, a search, a pasted path opening the page), a delete that hides
 * unpublished pages under it, and phone width; axe and CSP on each, screenshots in `out`. Returns the paths written.
 */
export async function m14bFlow({ browser, host, storageState, out, dev, work, article }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const fresh = await browser.newContext({ storageState });
  const freshPage = await fresh.newPage();
  await freshPage.goto(`${host}/admin/`);
  const olaToken = await sessionToken(freshPage);
  const asOla = caller(host, olaToken);
  await fresh.close();
  const open = async ({ lang = "en", theme = "light", device = "desktop", working = null, viewport = null } = {}) => {
    const context = await browser.newContext({ ...VIEWPORTS[device], ...(viewport ? { viewport } : {}), colorScheme: theme, locale: lang === "nb" ? "nb-NO" : "en-US", storageState });
    await watch(context);
    if (working) await context.addInitScript((id) => sessionStorage.setItem("aronia:working-in", id), working);
    const page = await context.newPage();
    const errors = [];
    page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    return { context, page, errors };
  };
  const check = async (page, errors, label) => {
    await quiet(page);
    await page.waitForTimeout(250);
    await axeCheck(page, label);
    await cspCheck(page, label, errors);
  };
  const shoot = async (target, name, options = {}) => {
    const file = join(out, `${name}.png`);
    await target.screenshot({ path: file, ...options });
    written.push(file);
  };
  const until = async (what, test, tries = 80) => {
    for (let i = 0; i < tries; i++) {
      if (await test()) return;
      await new Promise((r) => setTimeout(r, 250));
    }
    fail(what);
  };

  // A few images to look at: three published (one with its focal point low on the left), one only a draft.
  const pictures = [
    { name: "orchard-morning.png", alt: "The orchard in the morning", hue: 0.4, publish: true, focal: { x: 0.25, y: 0.7 } },
    { name: "apple-blossom.png", alt: "Apple blossom along the fence", hue: 1.3, publish: true },
    { name: "harvest-crates.png", alt: "Crates from the harvest", hue: 2.6, publish: true },
    { name: "new-greenhouse.png", alt: "The new greenhouse (not published yet)", hue: 3.4, publish: false },
  ];
  for (const picture of pictures) {
    const blob = await upload(host, olaToken, picture.name, orchard(960, 600, picture.hue));
    const made = (await asOla("POST", "entries", { type: "image", locale: "en", target: "shared", fields: { blob: { sha256: blob.sha256, name: picture.name, ...(picture.focal ? { focalPoint: picture.focal } : {}) }, alt: picture.alt } })).entry.id;
    if (picture.publish) await asDev("POST", `entries/${made}/publish`, {});
  }

  // `thumbs`: how many cards show an image at least. Since M15-A an entry that is only a shared draft lists from that
  // draft in a changeset's view too (marked "Shared draft only"), so every image has its thumbnail there as well.
  const library = async (page, lang = "en", thumbs = 4) => {
    await page.goto(`${host}/admin/assets`);
    await page.getByTestId("asset-grid").waitFor({ timeout: 15_000 }).catch(async () => {
      await page.screenshot({ path: join(work, "library-failure.png"), fullPage: true });
      fail(`the library didn't list the assets: ${(await page.locator("main").innerText().catch(() => "")).slice(0, 600)}`);
    });
    await page.getByRole("heading", { level: 1, name: lang === "nb" ? "Filer" : "Media" }).waitFor({ timeout: 10_000 });
    // Thumbnails come through the Authoring API as data URLs (the CSP allows data: images only).
    await until("the library's thumbnails didn't load", async () => (await page.locator(".asset-card img").count()) >= thumbs).catch(async (error) => {
      await page.screenshot({ path: join(work, "library-thumbs-failure.png"), fullPage: true });
      fail(`${error.message}: ${await page.locator(".asset-card img").count()} of ${await page.getByTestId("asset-card").count()} cards have one; ${(await page.locator("main").innerText().catch(() => "")).slice(0, 600)}`);
    });
    await page.waitForFunction(() => [...document.querySelectorAll(".asset-card img")].every((img) => img.complete && img.naturalWidth > 0), null, { timeout: 15_000 });
  };

  // 1. The library, English, light: the unpublished image among the published ones, a thumbnail cropped at its focal point.
  const a = await open();
  await library(a.page);
  // The library's filters have the place of the site's pages, where Media is marked.
  await a.page.getByRole("button", { name: "Site pages" }).click();
  const also = a.page.getByTestId("also-on-site");
  if ((await also.getByRole("link", { name: "Media" }).getAttribute("aria-current")) !== "page") fail("Media isn't marked in the panel in the library");
  await a.page.getByTestId("list-filters-back").click();
  const draftCard = a.page.getByTestId("asset-card").filter({ hasText: "The new greenhouse (not published yet)" });
  await draftCard.getByText("Not published", { exact: true }).waitFor({ timeout: 10_000 }).catch(() => fail("the unpublished image doesn't say it isn't published"));
  if (!(await draftCard.locator("img").getAttribute("src"))?.startsWith("data:image/")) fail("the unpublished image's thumbnail isn't a data URL");
  const fx = await a.page.getByTestId("asset-card").filter({ hasText: "The orchard in the morning" }).locator(".asset-thumb").evaluate((el) => getComputedStyle(el.querySelector("img")).objectPosition);
  if (fx !== "25% 70%") fail(`the thumbnail isn't cropped at the focal point: object-position ${fx}`);
  await check(a.page, a.errors, "media library (en, light, desktop)");
  await shoot(a.page, "library-en-light-desktop", { fullPage: true });
  // Search by alt text, then the list view.
  await a.page.getByTestId("asset-search").fill("blossom");
  await a.page.waitForURL(/q=blossom/, { timeout: 10_000 });
  await until("searching for blossom didn't narrow the library to the apple blossom", async () => (await a.page.getByTestId("asset-card").count()) === 1 && (await a.page.getByTestId("asset-card").first().textContent()).includes("Apple blossom"));
  await a.page.getByRole("radio", { name: "List" }).click();
  await a.page.getByTestId("asset-table").waitFor({ timeout: 10_000 });
  await check(a.page, a.errors, "media library list (en, light, desktop)");
  await shoot(a.page, "library-list-en-light-desktop");
  ok("the media library lists the images with thumbnails (a draft's too, cropped at the focal point), searches by alt text and lists");

  // 2. Files dropped on the page upload with their progress; the core refuses one, and says why on that file.
  await library(a.page);
  const cdp = await a.context.newCDPSession(a.page);
  await cdp.send("Network.enable");
  await cdp.send("Network.emulateNetworkConditions", { offline: false, latency: 20, downloadThroughput: -1, uploadThroughput: 96 * 1024 });
  const files = [
    { name: "field-survey.png", type: "image/png", bytes: noisePng(640, 480) },
    { name: "huge-scan.png", type: "image/png", bytes: claimingPng(100_000, 100_000) },
  ];
  const transfer = await a.page.evaluateHandle(
    (list) => {
      const dt = new DataTransfer();
      for (const f of list) dt.items.add(new File([Uint8Array.from(atob(f.b64), (ch) => ch.charCodeAt(0))], f.name, { type: f.type }));
      return dt;
    },
    files.map((f) => ({ name: f.name, type: f.type, b64: Buffer.from(f.bytes).toString("base64") })),
  );
  const zone = '[data-testid="asset-library"]';
  await a.page.dispatchEvent(zone, "dragenter", { dataTransfer: transfer });
  await a.page.dispatchEvent(zone, "dragover", { dataTransfer: transfer });
  await a.page.getByText("Drop files to upload").waitFor({ timeout: 5_000 }).catch(() => fail("dragging files over the library didn't show the drop target"));
  await shoot(a.page, "library-drop-en-light-desktop");
  await a.page.dispatchEvent(zone, "drop", { dataTransfer: transfer });
  const list = a.page.getByTestId("upload-list");
  const refused = list.getByTestId("upload-item").filter({ hasText: "huge-scan.png" });
  await refused.and(a.page.locator('[data-state="refused"]')).waitFor({ timeout: 20_000 }).catch(() => fail("the core's refusal of huge-scan.png doesn't show on it"));
  const reason = await refused.textContent({ timeout: 5_000 });
  if (!/100000×100000|100000/.test(reason)) fail(`the refusal doesn't give the core's reason: ${reason}`);
  const surveying = list.getByTestId("upload-item").filter({ hasText: "field-survey.png" });
  await until("field-survey.png didn't show its progress", async () => {
    if ((await surveying.getAttribute("data-state", { timeout: 1_000 }).catch(() => null)) === "refused") fail(`field-survey.png was refused: ${await surveying.textContent({ timeout: 1_000 })}`);
    return Number((await surveying.locator("progress").getAttribute("value", { timeout: 500 }).catch(() => "0")) ?? 0) > 0;
  }, 60).catch(async (error) => {
    await a.page.screenshot({ path: join(work, "upload-failure.png"), fullPage: true });
    throw error;
  });
  // Shot while it uploads (waiting for the network to go quiet would wait for the upload), then checked.
  await shoot(a.page, "upload-progress-en-light-desktop");
  await axeCheck(a.page, "uploads in progress (en, light, desktop)");
  await cspCheck(a.page, "uploads in progress (en, light, desktop)", a.errors);
  if ((await surveying.getAttribute("data-state", { timeout: 1_000 })) !== "uploading") fail("the upload finished before its progress was shot");
  await cdp.send("Network.emulateNetworkConditions", { offline: false, latency: 0, downloadThroughput: -1, uploadThroughput: -1 });
  await surveying.and(a.page.locator('[data-state="done"]')).waitFor({ timeout: 60_000 }).catch(() => fail("field-survey.png didn't finish uploading"));
  const survey = (await asDev("GET", "entries?type=image&sort=-updatedAt&limit=5")).items.find((i) => i.asset?.name === "field-survey.png") ?? fail("no asset entry for field-survey.png");
  if (survey.status !== "unpublished") fail(`the dropped file's asset is ${survey.status}`);
  await a.page.getByTestId("asset-card").filter({ hasText: "field-survey.png" }).waitFor({ timeout: 15_000 }).catch(() => fail("the new asset doesn't show in the library"));
  ok("files dropped on the library uploaded with their progress, one became an asset, and the core's refusal showed on the other");
  await a.context.close();

  // 2b. Working in a changeset: a file uploaded in the library becomes an asset there only; its form names it by its
  // file (no alt text yet) and labels the file field, and where used works for it (it 404ed before M14-B2), first
  // empty, then with the article the changeset points at it.
  const csId = (await asOla("POST", "changesets", { title: "Greenhouse photos" })).id;
  const c = await open({ working: csId });
  await library(c.page, "en", 3);
  await c.page.getByTestId("asset-file-input").setInputFiles({ name: "greenhouse-inside.png", mimeType: "image/png", buffer: orchard(720, 480, 1.9) });
  const csItem = c.page.getByTestId("upload-list").getByTestId("upload-item").filter({ hasText: "greenhouse-inside.png" });
  await csItem.and(c.page.locator('[data-state="done"]')).waitFor({ timeout: 30_000 }).catch(async () => fail(`the upload in the changeset didn't finish: ${await csItem.textContent().catch(() => "")}`));
  const csAsset = (await asDev("GET", `entries?type=image&changeset=${csId}&sort=-updatedAt&limit=5`)).items.find((i) => i.asset?.name === "greenhouse-inside.png") ?? fail("no asset entry in the changeset for greenhouse-inside.png");
  if (csAsset.title !== "greenhouse-inside.png") fail(`the new asset isn't named by its file: ${csAsset.title}`);
  if ((await asDev("GET", "entries?type=image&limit=50")).items.some((i) => i.id === csAsset.id)) fail("the asset made in the changeset shows in the shared draft");
  await csItem.getByRole("link", { name: "Open" }).click();
  await c.page.waitForURL(new RegExp(`/admin/entries/${csAsset.id}\\?.*changeset=${csId}`), { timeout: 15_000 }).catch(() => fail("Open didn't open the new asset in the changeset"));
  await c.page.getByRole("heading", { level: 1, name: "greenhouse-inside.png" }).waitFor({ timeout: 15_000 }).catch(() => fail("the asset's form isn't headed by its file's name"));
  if (!(await c.page.locator('[data-path="blob"]').textContent()).includes("File")) fail("the image's file field isn't labelled File");
  const csDetails = c.page.getByRole("tab", { name: "Details" });
  if (await csDetails.count()) await csDetails.click();
  const csUsed = c.page.getByTestId("where-used");
  await csUsed.getByText("Not used in published content or this request.").waitFor({ timeout: 15_000 }).catch(async () => fail(`where used for an asset made in the changeset doesn't load: ${await csUsed.textContent().catch(() => "")}`));
  if (await csUsed.locator(".notice-danger, [role=alert]").count()) fail(`where used shows an error: ${await csUsed.textContent()}`);
  // The changeset's view of the article: its title there is the published one (the shared draft's edits aren't in it).
  const csArticleTitle = (await asDev("GET", `entries/${article}?locale=en&changeset=${csId}`)).sys.title;
  await asOla("PATCH", `entries/${article}`, { locale: "en", changeset: csId, set: { hero: { id: csAsset.id } } });
  await c.page.reload();
  await c.page.getByRole("heading", { level: 1, name: "greenhouse-inside.png" }).waitFor({ timeout: 15_000 });
  if (await csDetails.count()) await csDetails.click();
  await csUsed.getByRole("link", { name: csArticleTitle }).waitFor({ timeout: 15_000 }).catch(async () => fail(`where used in the changeset doesn't list "${csArticleTitle}": ${await csUsed.textContent().catch(() => "")}`));
  await check(c.page, c.errors, "where used in a changeset (en, light, desktop)");
  await shoot(c.page, "where-used-changeset-en-light-desktop");
  await c.context.close();
  await asDev("POST", `changesets/${csId}/abandon`, {});
  ok("a file uploaded while working in a changeset became an asset there, named by its file, and where used listed the article the changeset points at it");

  // 3. The library in Norwegian, dark.
  const nb = await open({ lang: "nb", theme: "dark" });
  await library(nb.page, "nb");
  await check(nb.page, nb.errors, "media library (nb, dark, desktop)");
  await shoot(nb.page, "library-nb-dark-desktop", { fullPage: true });
  await nb.context.close();

  // 4. An asset's form: the lead image (uploaded in place and never published) large, its focal point moved with the
  // keyboard and saved through the form, and where it is used.
  let heroId = (await asDev("GET", `entries/${article}?locale=en`)).fields.hero?.id ?? null;
  if (!heroId) {
    // E2E_ONLY=m14b skips the flow that uploads it in place: an unpublished image of our own as the lead image.
    const blob = await upload(host, olaToken, "seedlings.png", orchard(800, 450, 2.1));
    heroId = (await asOla("POST", "entries", { type: "image", locale: "en", target: "shared", fields: { blob: { sha256: blob.sha256, name: "seedlings.png" } } })).entry.id;
    await asOla("PATCH", `entries/${article}`, { locale: "en", target: "shared", set: { hero: { id: heroId } } });
  }
  const articleTitle = (await asDev("GET", `entries/${article}?locale=en`)).sys.title;
  const f = await open();
  await f.page.goto(`${host}/admin/entries/${heroId}?locale=en&mode=edit`);
  const marker = f.page.getByRole("slider", { name: "Focal point" });
  await marker.waitFor({ timeout: 20_000 }).catch(() => fail("the image's form has no focal point picker"));
  await marker.focus();
  await f.page.keyboard.press("Shift+ArrowRight");
  await f.page.keyboard.press("Shift+ArrowRight");
  for (let i = 0; i < 3; i++) await f.page.keyboard.press("ArrowUp");
  await f.page.getByTestId("focal-text").filter({ hasText: "70% from left, 47% from top" }).waitFor({ timeout: 5_000 }).catch(() => fail("the arrow keys didn't move the focal point"));
  await f.page.keyboard.press("Tab");
  await f.page.locator('[data-testid="save-state"][data-state="saved"]').waitFor({ timeout: 15_000 }).catch(() => fail("the focal point wasn't saved"));
  await until("the focal point isn't stored as the keyboard set it", async () => {
    const point = (await asDev("GET", `entries/${heroId}?locale=en`)).fields.blob?.focalPoint;
    return point?.x === 0.7 && point?.y === 0.47;
  });
  await marker.focus();
  await f.page.mouse.move(2, 2);
  await check(f.page, f.errors, "focal point (en, light, desktop)");
  await shoot(f.page, "focal-en-light-desktop");
  ok("the focal point moved with Shift+Right and Up, and the form saved it as { x: 0.7, y: 0.47 }");
  const details = f.page.getByRole("tab", { name: "Details" });
  if (await details.count()) await details.click();
  const used = f.page.getByTestId("where-used");
  await used.getByRole("link", { name: articleTitle }).waitFor({ timeout: 15_000 }).catch(() => fail(`where used doesn't list ${articleTitle}`));
  if (!(await used.textContent()).includes("Lead image")) fail(`where used doesn't name the field: ${await used.textContent()}`);
  await check(f.page, f.errors, "where used (en, light, desktop)");
  await used.scrollIntoViewIfNeeded();
  await shoot(f.page, "where-used-en-light-desktop");
  await used.getByRole("link", { name: articleTitle }).click();
  await f.page.waitForURL(new RegExp(`/admin/entries/${article}`), { timeout: 15_000 });
  ok("where used lists the article that uses the image, by the field's label, and opens it");

  // 4b. Video and audio players (issue #1094): a generated WAV of several minutes plays through a signed, ranged
  // address without a bearer token; a WebM made in the page shows its video; an AVI says the browser can't play it.
  const wav = await upload(host, olaToken, "garden-notes.wav", wavBytes(180), "audio/wav");
  const audioId = (await asOla("POST", "entries", { type: "audio", locale: "en", target: "shared", fields: { blob: { sha256: wav.sha256, name: "garden-notes.wav" }, title: "Garden notes" } })).entry.id;
  const playerPage = await open();
  const ranged = [];
  const badMedia = [];
  playerPage.page.on("response", (response) => {
    const request = response.request();
    if (!request.url().includes(`/uploads/${wav.sha256}/content`)) return;
    const range = request.headers()["range"] ?? null;
    if (range) ranged.push({ range, status: response.status(), contentRange: response.headers()["content-range"] ?? null });
    if (response.status() >= 400) badMedia.push(`${response.status()} ${request.url()}`);
  });
  await playerPage.page.goto(`${host}/admin/entries/${audioId}?locale=en&mode=edit`);
  const audioElement = playerPage.page.locator('[data-testid="media-player-audio"]');
  await audioElement.waitFor({ timeout: 20_000 }).catch(() => fail("the audio asset's form has no audio player"));
  await playerPage.page.waitForFunction(() => {
    const el = document.querySelector('[data-testid="media-player-audio"]');
    return el instanceof HTMLMediaElement && Number.isFinite(el.duration) && el.duration > 0;
  }, null, { timeout: 20_000 }).catch(() => fail("the audio player didn't load its metadata"));
  const opened = await audioElement.evaluate((el) => ({ paused: el.paused, time: el.currentTime, duration: el.duration }));
  if (!opened.paused || opened.time !== 0) fail(`the audio player started by itself: ${JSON.stringify(opened)}`);
  if (opened.duration < 60) fail(`the audio duration is ${opened.duration}s, not several minutes`);
  await check(playerPage.page, playerPage.errors, "audio player (en, light, desktop)");
  await shoot(playerPage.page, "audio-player-en-light-desktop");
  // Seeking near the end goes through a Range request answered 206 from the signed address; then it plays from there.
  ranged.length = 0;
  const seeked = await audioElement.evaluate(async (el) => {
    const target = Math.max(0, el.duration - 5);
    el.currentTime = target;
    await new Promise((resolve) => {
      const done = () => {
        el.removeEventListener("seeked", done);
        resolve();
      };
      el.addEventListener("seeked", done);
      setTimeout(resolve, 5000);
    });
    return { currentTime: el.currentTime, target };
  });
  if (Math.abs(seeked.currentTime - seeked.target) > 2) fail(`seeking near the end landed at ${seeked.currentTime}s, not ${seeked.target}s`);
  await until("seeking didn't send a Range request answered 206", async () => ranged.some((r) => r.status === 206 && r.contentRange?.startsWith("bytes ") === true));
  await audioElement.evaluate(async (el) => {
    el.muted = true;
    await el.play();
  }).catch((error) => fail(`the audio didn't play: ${error}`));
  await playerPage.page.waitForFunction((target) => {
    const el = document.querySelector('[data-testid="media-player-audio"]');
    return el instanceof HTMLMediaElement && !el.paused && el.currentTime > target + 0.1;
  }, seeked.target, { timeout: 10_000 }).catch(() => fail("the audio player didn't start playing"));
  await audioElement.evaluate((el) => el.pause());
  if (badMedia.length > 0) fail(`the media address answered with errors: ${badMedia.join(", ")}`);
  await check(playerPage.page, playerPage.errors, "audio player after seeking (en, light, desktop)");
  ok("the audio player opened paused, sought near the end with a ranged 206 from its signed address, and played");
  await playerPage.context.close();

  // Norwegian, dark, at phone width: the audio player.
  const audioNb = await open({ lang: "nb", theme: "dark", device: "phone" });
  await audioNb.page.goto(`${host}/admin/entries/${audioId}?locale=en&mode=edit`);
  await audioNb.page.locator('[data-testid="media-player-audio"]').waitFor({ timeout: 20_000 }).catch(() => fail("the audio player is missing in Norwegian"));
  await check(audioNb.page, audioNb.errors, "audio player (nb, dark, phone)");
  await shoot(audioNb.page, "audio-player-nb-dark-phone");
  await audioNb.context.close();

  // A short WebM recorded in the page: the video element shows its first frame and plays.
  const webm = await recordWebm(f.page);
  const videoBlob = await upload(host, olaToken, "reading-room-tour.webm", webm, "video/webm");
  const videoId = (await asOla("POST", "entries", { type: "video", locale: "en", target: "shared", fields: { blob: { sha256: videoBlob.sha256, name: "reading-room-tour.webm" }, title: "Reading room tour" } })).entry.id;
  const videoPage = await open();
  await videoPage.page.goto(`${host}/admin/entries/${videoId}?locale=en&mode=edit`);
  const videoElement = videoPage.page.locator('[data-testid="media-player-video"]');
  await videoElement.waitFor({ timeout: 20_000 }).catch(() => fail("the video asset's form has no video player"));
  await videoPage.page.waitForFunction(() => {
    const el = document.querySelector('[data-testid="media-player-video"]');
    return el instanceof HTMLVideoElement && el.readyState >= 1 && el.videoWidth > 0;
  }, null, { timeout: 20_000 }).catch(() => fail("the video player didn't load a picture"));
  const videoOpened = await videoElement.evaluate((el) => ({ paused: el.paused, time: el.currentTime, width: el.videoWidth }));
  if (!videoOpened.paused || videoOpened.time !== 0) fail(`the video player started by itself: ${JSON.stringify(videoOpened)}`);
  await videoElement.evaluate(async (el) => {
    el.muted = true;
    await el.play();
  }).catch((error) => fail(`the video didn't play: ${error}`));
  await videoPage.page.waitForFunction(() => {
    const el = document.querySelector('[data-testid="media-player-video"]');
    return el instanceof HTMLVideoElement && !el.paused && el.currentTime > 0.1;
  }, null, { timeout: 10_000 }).catch(() => fail("the video player didn't start playing"));
  await videoElement.evaluate((el) => el.pause());
  await check(videoPage.page, videoPage.errors, "video player (en, light, desktop)");
  await shoot(videoPage.page, "video-player-en-light-desktop");
  ok("the video player showed the first frame, opened paused and played");
  await videoPage.context.close();

  // An AVI header: a browser can't play it, so the message and the download show.
  const avi = await upload(host, olaToken, "archive-clip.avi", aviBytes(), "video/x-msvideo");
  const aviId = (await asOla("POST", "entries", { type: "video", locale: "en", target: "shared", fields: { blob: { sha256: avi.sha256, name: "archive-clip.avi" }, title: "Archive clip" } })).entry.id;
  const unsupportedPage = await open();
  await unsupportedPage.page.goto(`${host}/admin/entries/${aviId}?locale=en&mode=edit`);
  await unsupportedPage.page.getByText("This browser can't play this file. Download it to check it.").waitFor({ timeout: 20_000 })
    .catch(() => fail("an unplayable AVI didn't say the browser can't play it"));
  if (await unsupportedPage.page.getByRole("button", { name: "Download" }).count() === 0) fail("an unplayable file offers no Download");
  await check(unsupportedPage.page, unsupportedPage.errors, "unplayable video (en, light, desktop)");
  await shoot(unsupportedPage.page, "unsupported-video-en-light-desktop");
  ok("the AVI said the browser can't play it and offered the download");
  await unsupportedPage.context.close();

  // 5. The asset picker: thumbnails, an upload button, no Create new.
  await formReady(f.page);
  await f.page.locator('[data-path="hero"]').getByRole("button", { name: "Choose from Media…" }).click();
  const picker = f.page.getByTestId("entry-picker");
  await picker.getByTestId("asset-grid").waitFor({ timeout: 15_000 });
  await until("the picker's thumbnails didn't load", async () => (await picker.locator(".asset-card img").count()) >= 4);
  await picker.locator(".asset-card img").first().evaluate((img) => img.decode().catch(() => {}));
  if (!(await picker.getByTestId("asset-upload").isVisible())) fail("the asset picker has no Upload");
  if (await picker.getByTestId("picker-create").count()) fail("the asset picker offers Create new");
  await check(f.page, f.errors, "asset picker (en, light, desktop)");
  // Use picture waits for a choice, and the bar says what is chosen. The form behind keeps what it has.
  const usePicture = picker.getByRole("button", { name: "Use image" });
  if (await usePicture.isEnabled()) fail("Use picture can be pressed with nothing chosen");
  await picker.getByTestId("asset-search").fill("blossom");
  await until("searching in the picker didn't narrow it to the apple blossom", async () => (await picker.getByTestId("asset-card").count()) === 1);
  await picker.getByTestId("asset-card").first().click();
  await picker.getByTestId("picker-chosen").filter({ hasText: "Apple blossom" }).waitFor({ timeout: 5_000 }).catch(() => fail("the bar doesn't say which picture is chosen"));
  await check(f.page, f.errors, "asset picker with a choice (en, light, desktop)");
  await shoot(f.page, "picker-en-light-desktop");
  await usePicture.click();
  await picker.waitFor({ state: "detached", timeout: 5_000 });
  await f.page.locator('[data-path="hero"] .ref-title', { hasText: "Apple blossom" }).waitFor({ timeout: 10_000 }).catch(() => fail("Use picture didn't put the picture in the field"));
  await f.page.locator('[data-testid="save-state"][data-state="saved"]').waitFor({ timeout: 15_000 }).catch(() => fail("the chosen picture wasn't saved"));
  // A phone in Norwegian and dark: the pictures first, the filters over them, and the bar's buttons within the window.
  const small = await open({ lang: "nb", theme: "dark", viewport: { width: 320, height: 640 } });
  await small.page.goto(`${host}/admin/entries/${article}?locale=en&mode=edit`);
  await formReady(small.page);
  await small.page.locator('[data-path="hero"]').getByRole("button", { name: "Velg fra Filer …" }).click();
  await small.page.getByTestId("entry-picker").getByTestId("asset-card").first().waitFor({ timeout: 15_000 });
  await noSidewaysScroll(small.page, "the asset picker at 320 px");
  const rows = new Set(await small.page.locator(".asset-picker-bar button").evaluateAll((all) => all.map((el) => Math.round(el.getBoundingClientRect().top))));
  if (rows.size !== 1) fail(`the picker's buttons take ${rows.size} rows at 320 px`);
  await check(small.page, small.errors, "asset picker (nb, dark, 320 px)");
  await shoot(small.page, "picker-nb-dark-320");
  await small.page.getByTestId("list-filters").click();
  await small.page.getByTestId("asset-search").waitFor({ timeout: 5_000 });
  await check(small.page, small.errors, "asset picker's filters (nb, dark, 320 px)");
  await shoot(small.page, "picker-filters-nb-dark-320");
  await small.context.close();
  await f.context.close();
  ok("the asset picker is the library with Upload, searches, and Use picture puts the chosen one in the field");

  // 6. Global search: Ctrl-K, a search in the shared draft, then a pasted path that opens the page published there.
  const top = (await asDev("GET", "sites/main/tree?depth=0&limit=20")).items;
  const home = top.find((n) => n.title === "Welcome") ?? top[0] ?? fail("the site has no top-level page");
  const homeChildren = async () => (await asDev("GET", `sites/main/tree?root=${home.id}&depth=1&limit=200`)).items.filter((n) => n.depth === 1);
  const about = (await homeChildren()).find((n) => n.title === "About us") ?? fail("no About us page");
  const aboutUrl = (await asDev("GET", `entries/${about.id}?locale=en`)).sys.url ?? fail("About us has no address");
  const s = await open();
  await s.page.goto(`${host}/admin/settings`);
  await s.page.getByRole("heading", { level: 1 }).first().waitFor({ timeout: 15_000 });
  await s.page.keyboard.press("Control+k");
  const palette = s.page.getByTestId("palette");
  const field = s.page.getByTestId("palette-input");
  await palette.waitFor({ timeout: 5_000 }).catch(() => fail("Ctrl-K didn't open the palette"));
  await until("the palette's field isn't focused", async () => (await s.page.evaluate(() => document.activeElement?.getAttribute("role"))) === "combobox", 20);
  const word = articleTitle.split(/\s+/).find((w) => w.length >= 4) ?? articleTitle;
  await field.fill(word);
  const hit = palette.getByRole("option").filter({ hasText: articleTitle });
  await hit.first().waitFor({ timeout: 15_000 }).catch(() => fail(`searching for ${word} didn't find ${articleTitle}`));
  if (!(await hit.first().textContent()).includes("Article")) fail("the result doesn't show its type");
  await check(s.page, s.errors, "palette with results (en, light, desktop)");
  await shoot(s.page, "palette-results-en-light-desktop");
  await field.fill(aboutUrl);
  await palette.getByRole("group", { name: "Address" }).waitFor({ timeout: 5_000 }).catch(() => fail("a pasted address isn't offered to open"));
  await check(s.page, s.errors, "palette with an address (en, light, desktop)");
  await shoot(s.page, "palette-url-en-light-desktop");
  await s.page.keyboard.press("Enter");
  await s.page.waitForURL(new RegExp(`/admin/entries/${about.id}`), { timeout: 15_000 }).catch(() => fail(`Enter on ${aboutUrl} didn't open About us`));
  await formReady(s.page);
  // Recent: About us is the entry opened last.
  await s.page.keyboard.press("Control+k");
  await palette.getByRole("group", { name: "Recent" }).getByRole("option").first().filter({ hasText: "About us" }).waitFor({ timeout: 5_000 }).catch(() => fail("About us isn't first among the recent entries"));
  // Escape with nothing typed gives the panel back as it was.
  await s.page.keyboard.press("Escape");
  await palette.waitFor({ state: "detached", timeout: 5_000 }).catch(() => fail("Escape didn't close Find"));
  // Leaving the page releases its edit lease (closing the context doesn't), so it doesn't stand in a later flow's way.
  await s.page.goto(`${host}/admin/settings`);
  await s.page.getByRole("heading", { level: 1 }).first().waitFor({ timeout: 15_000 });
  await s.context.close();
  ok(`Ctrl-K searched the shared draft (${word}), and the pasted ${aboutUrl} opened About us`);

  // 7. A delete that hides pages under it: an unpublished section with two unpublished pages, deleted from the tree.
  const guides = (await asDev("POST", "entries", { type: "landingPage", site: "main", parent: home.id, locale: "en", target: "shared", fields: { slug: "seasonal-guides", heading: "Seasonal guides" } })).entry.id;
  for (const [slug, heading] of [
    ["spring", "Spring guide"],
    ["autumn", "Autumn guide"],
  ]) {
    await asDev("POST", "entries", { type: "landingPage", site: "main", parent: guides, locale: "en", target: "shared", fields: { slug, heading } });
  }
  const d = await open();
  await d.page.goto(`${host}/admin/content`);
  const row = (title) => treeRow(d.page, title);
  await row(home.title).waitFor({ timeout: 15_000 });
  await openRow(row(home.title));
  await row("Seasonal guides").waitFor({ timeout: 15_000 });
  await row("Seasonal guides").getByRole("button", { name: "Actions for Seasonal guides" }).click();
  await d.page.getByRole("menuitem", { name: "Delete" }).click();
  const action = d.page.getByTestId("entry-action-dialog");
  await action.getByRole("heading", { name: "Delete this page?" }).waitFor({ timeout: 10_000 }).catch(() => fail("the delete dialog doesn't call the page a page"));
  const warning = action.getByTestId("unplaced-children");
  await warning.waitFor({ timeout: 10_000 }).catch(() => fail("the delete dialog doesn't warn about the pages under Seasonal guides"));
  if (!(await warning.textContent()).includes("2 unpublished child pages")) fail(`the warning doesn't count the pages: ${await warning.textContent()}`);
  await check(d.page, d.errors, "delete warning (en, light, desktop)");
  await shoot(d.page, "delete-warning-en-light-desktop");
  await action.getByTestId("entry-action-confirm").and(d.page.locator(":not([disabled])")).waitFor({ timeout: 10_000 });
  await action.getByTestId("entry-action-confirm").click();
  await row("Seasonal guides").waitFor({ state: "detached", timeout: 15_000 });
  await d.page.locator("label.checkbox", { hasText: "Show deleted pages" }).click();
  const deleted = d.page.getByTestId("deleted-pages");
  await deleted.getByRole("row").filter({ hasText: "Seasonal guides" }).getByTestId("deleted-children").filter({ hasText: "2 child pages" }).waitFor({ timeout: 15_000 }).catch(() => fail("the deleted list doesn't say how many pages Seasonal guides hides"));
  await check(d.page, d.errors, "deleted pages with hidden children (en, light, desktop)");
  await shoot(d.page, "deleted-children-en-light-desktop");
  await d.context.close();
  ok("deleting a section with two unpublished pages under it warned with the count, and the deleted list says 2 pages under it");

  // 7b. A picture in use: the dialog says where before it is deleted, Media is where the page goes after, and the article says that it is gone.
  const crates = (await asDev("GET", "entries?type=image&limit=50")).items.find((i) => i.title === "Crates from the harvest")?.id ?? fail("no picture of the crates");
  const harvest = (await asDev("POST", "entries", { type: "article", site: "main", locale: "en", target: "shared", fields: { slug: "harvest-in-numbers", heading: "The harvest in numbers", publishedOn: "2026-11-02", hero: { id: crates } } })).entry.id;
  await asDev("POST", `entries/${harvest}/publish`, { locales: ["en"] });
  const askToDelete = async (page, item) => {
    await page.goto(`${host}/admin/entries/${crates}`);
    await page.getByTestId("editor-more").click({ timeout: 15_000 });
    await page.getByRole("menuitem", { name: item }).click();
    await page.getByTestId("uses").getByRole("link", { name: "The harvest in numbers" }).waitFor({ timeout: 15_000 }).catch(() => fail("the delete dialog doesn't link the article that uses the picture"));
  };
  const narrow = await open({ lang: "nb", theme: "dark", device: "phone", viewport: { width: 320, height: 700 } });
  await askToDelete(narrow.page, "Slett");
  if (!(await narrow.page.getByTestId("uses").textContent()).includes("Brukt på 1 side")) fail(`the dialog doesn't say it is used on one page: ${await narrow.page.getByTestId("uses").textContent()}`);
  if (await narrow.page.getByTestId("entry-action-dialog").evaluate((el) => el.scrollWidth > el.clientWidth)) fail("the delete dialog scrolls sideways at 320 px");
  await check(narrow.page, narrow.errors, "delete a picture in use (nb, dark, 320 px)");
  await shoot(narrow.page, "delete-in-use-nb-dark-320");
  await narrow.page.goto(`${host}/admin/settings`);
  await narrow.context.close();
  // A request that gives the article another picture first: nothing in it needs this one, and the dialog says so.
  const swapped = (await asOla("POST", "changesets", { title: "Another harvest picture" })).id;
  const blossom = (await asDev("GET", "entries?type=image&limit=50")).items.find((i) => i.title === "Apple blossom along the fence")?.id ?? fail("no picture of the blossom");
  await asOla("PATCH", `entries/${harvest}`, { locale: "en", changeset: swapped, set: { hero: { id: blossom } } });
  const inRequest = await open({ working: swapped });
  await inRequest.page.goto(`${host}/admin/entries/${crates}?changeset=${swapped}`);
  await inRequest.page.getByTestId("editor-more").click({ timeout: 15_000 });
  await inRequest.page.getByRole("menuitem", { name: "Delete" }).click();
  await inRequest.page.getByTestId("uses-none").filter({ hasText: "request content" }).waitFor({ timeout: 15_000 }).catch(async () => fail(`the dialog doesn't know that the request took the picture away: ${await inRequest.page.getByTestId("entry-action-dialog").textContent().catch(() => "")}`));
  await inRequest.page.goto(`${host}/admin/settings`);
  await inRequest.context.close();
  await asOla("POST", `changesets/${swapped}/abandon`, {});
  const gone = await open();
  await askToDelete(gone.page, "Delete");
  await check(gone.page, gone.errors, "delete a picture in use (en, light, desktop)");
  await shoot(gone.page, "delete-in-use-en-light-desktop");
  await gone.page.getByTestId("entry-action-confirm").and(gone.page.locator(":not([disabled])")).click({ timeout: 10_000 });
  await gone.page.waitForURL(/\/admin\/assets/, { timeout: 15_000 }).catch(() => fail(`deleting a picture went to ${gone.page.url()}, not to Media`));
  await gone.page.goto(`${host}/admin/entries/${harvest}?locale=en`);
  await formReady(gone.page);
  await gone.page.getByTestId("asset-gone").filter({ hasText: "Image deleted" }).waitFor({ timeout: 15_000 }).catch(() => fail("the article doesn't say that its picture was deleted"));
  await gone.page.getByTestId("asset-gone").scrollIntoViewIfNeeded();
  await shoot(gone.page, "picture-deleted-en-light-desktop");
  await gone.page.goto(`${host}/admin/settings`);
  await gone.page.getByRole("heading", { level: 1 }).first().waitFor({ timeout: 15_000 });
  await gone.context.close();
  ok("deleting a picture in use named the article first, went back to Media, and the article says that it was deleted");

  // 8. Phone width: the library (two columns, filters folded) and Find in the panel.
  const ph = await open({ device: "phone" });
  await library(ph.page);
  const wide = await ph.page.evaluate(() => {
    const limit = document.documentElement.clientWidth;
    if (document.documentElement.scrollWidth <= limit) return null;
    return [...document.querySelectorAll("body *")]
      .filter((el) => el.getBoundingClientRect().right > limit + 0.5)
      .slice(0, 8)
      .map((el) => `${el.tagName.toLowerCase()}.${[...el.classList].join(".")} (${Math.round(el.getBoundingClientRect().right)}px)`);
  });
  if (wide) {
    await ph.page.screenshot({ path: join(work, "library-phone-failure.png"), fullPage: true });
    fail(`the library scrolls sideways on a phone: ${wide.join(", ")}`);
  }
  await check(ph.page, ph.errors, "media library (en, light, phone)");
  await shoot(ph.page, "library-en-light-phone", { fullPage: true });
  await ph.page.getByTestId("panel-toggle").click();
  await ph.page.getByTestId("palette-input").click();
  await ph.page.getByTestId("palette-input").fill(word);
  await ph.page.getByTestId("palette").getByRole("option").filter({ hasText: articleTitle }).first().waitFor({ timeout: 15_000 });
  await check(ph.page, ph.errors, "palette (en, light, phone)");
  await shoot(ph.page, "palette-en-light-phone");
  // A phone has no Escape key: Find's own button.
  // It clears the text first, then leaves Find.
  await ph.page.getByTestId("palette-close").click();
  await ph.page.getByTestId("palette-close").click();
  await ph.page.getByTestId("palette").waitFor({ state: "detached", timeout: 5_000 }).catch(() => fail("the palette's close button didn't close it on a phone"));
  await ph.context.close();
  ok(`the library and the palette at phone width; ${written.length} screenshots in ${out}`);
  return written;
}

/**
 * Matched lists in the admin (#827): a checklist whose items are the same in every language. Adds an item in English
 * (carried to Norwegian with an empty text), moves it, asks before removing an item Norwegian has a text in, removes
 * it, types in another item, undoes the removal with the toast's Undo and sees both languages' texts back and the
 * later text kept, publishes only English from the publish dialog (Norwegian is named as left out), and opens
 * Norwegian to see the hint from English and the switcher's missing-text mark. English desktop, Norwegian, dark and
 * phone shots, including the removal toast in English light desktop and Norwegian dark phone.
 */
export async function matchedFlow({ browser, host, storageState, out, dev }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const item = (key, text, shortName) => ({ key, type: "checklistItem", fields: { text, shortName } });
  const created = await asDev("POST", "entries", {
    type: "checklist",
    site: "main",
    locale: "en",
    fields: { title: "Packing list", items: [item("i1", "Passport", "first"), item("i2", "Tickets", "second")] },
  });
  const id = created.entry.id;
  await asDev("POST", `entries/${id}/publish`, {});
  await asDev("POST", `entries/${id}/locales`, {
    locale: "nb",
    from: "en",
    fields: { title: "Pakkeliste", items: [item("i1", "Pass", "first"), item("i2", "Billetter", "second")] },
  });
  await asDev("POST", `entries/${id}/publish`, {});
  const read = async (locale) => asDev("GET", `entries/${id}?locale=${locale}`);
  const itemsOf = async (locale) => (await read(locale)).fields.items ?? [];
  const keysOf = async (locale) => (await itemsOf(locale)).map((item) => item.key);
  const until = async (what, test, tries = 80) => {
    for (let i = 0; i < tries; i++) {
      if (await test()) return;
      await new Promise((r) => setTimeout(r, 250));
    }
    fail(what);
  };
  const open = async ({ lang = "en", theme = "light", device = "desktop" } = {}) => {
    const context = await browser.newContext({ ...VIEWPORTS[device], colorScheme: theme, locale: lang === "nb" ? "nb-NO" : "en-US", storageState });
    await watch(context);
    const page = await context.newPage();
    const errors = [];
    page.on("console", (m) => m.type() === "error" && !m.text().startsWith("Failed to load resource") && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    return { context, page, errors };
  };
  const shoot = async (target, name, options = {}) => {
    const file = join(out, `${name}.png`);
    await target.screenshot({ path: file, ...options });
    written.push(file);
  };
  const waitSaved = (page) => page.locator('[data-testid="save-state"][data-state="saved"]').waitFor({ timeout: 15_000 });
  const hintIn = (page, text) => page.getByTestId("matched-hint").filter({ hasText: text }).first();
  ok(`made a checklist with a matched list in English and Norwegian: ${id}`);

  // 1. English, light, desktop: add an item, give it English text, move it and remove one with a question.
  const a = await open();
  await a.page.goto(`${host}/admin/entries/${id}?locale=en&mode=edit`);
  const list = a.page.locator('[data-path="items"]');
  await list.waitFor({ timeout: 15_000 });
  await list.getByRole("button", { name: "Add Item" }).click();
  const cards = list.locator(".item-card");
  await cards.nth(2).waitFor({ timeout: 10_000 });
  const newText = cards.nth(2).locator('[data-path$=".text"] input');
  await newText.fill("Insurance");
  await newText.press("Tab");
  let newKey = null;
  await until("the new item wasn't saved in English and carried to Norwegian with an empty text", async () => {
    const [en, nb] = [await itemsOf("en"), await itemsOf("nb")];
    const made = en.find((item) => item.fields.text === "Insurance");
    if (!made) return false;
    newKey = made.key;
    return en.length === 3 && nb.length === 3 && nb.some((item) => item.key === newKey && item.fields.text === null);
  });
  ok("adding an item saved it in English and carried it to Norwegian with an empty text, without asking");
  await waitSaved(a.page);
  const newCard = () => list.locator(".item-card").filter({ hasText: "Insurance" });
  await newCard().locator('button[data-move="up"]').click();
  await until("the moved item isn't in place in both languages", async () => (await keysOf("en")).join() === `i1,${newKey},i2` && (await keysOf("nb")).join() === `i1,${newKey},i2`);
  ok("moving an item carried its place to Norwegian, without asking");
  await waitSaved(a.page);
  const second = list.locator(".item-card").filter({ hasText: "Tickets" });
  await second.getByRole("button", { name: /^Remove / }).click();
  const question = a.page.getByRole("alertdialog");
  await question.waitFor({ timeout: 10_000 });
  const questionText = (await question.textContent()) ?? "";
  if (!questionText.includes("Norwegian Bokmål") || !questionText.includes("History")) fail(`the removal question doesn't name Norwegian and History: ${questionText}`);
  await axeCheck(a.page, "matched removal question (en, light, desktop)");
  await cspCheck(a.page, "matched removal question (en, light, desktop)", a.errors);
  await shoot(a.page, "remove-question-en-light-desktop");
  await question.getByRole("button", { name: "Remove from all languages" }).click();
  await until("the removed item is still in one language", async () => (await keysOf("en")).join() === `i1,${newKey}` && (await keysOf("nb")).join() === `i1,${newKey}`);
  await waitSaved(a.page);
  ok("removing an item Norwegian had text in asked first, naming Norwegian and History, and removed it in both");

  // 1b. The toast offers Undo. Type in another item first: that text must stay when the removal is undone.
  const undoToast = a.page.getByTestId("toast");
  await undoToast.getByRole("button", { name: "Undo" }).waitFor({ timeout: 10_000 });
  await axeCheck(a.page, "removal toast (en, light, desktop)");
  await cspCheck(a.page, "removal toast (en, light, desktop)", a.errors);
  await shoot(a.page, "remove-toast-en-light-desktop");
  const keptInput = list.locator(".item-card").filter({ hasText: "Passport" }).locator('[data-path$=".text"] input');
  await keptInput.fill("Passport updated");
  await keptInput.press("Tab");
  await until("text typed in another item after the removal wasn't saved", async () => (await itemsOf("en")).some((item) => item.key === "i1" && item.fields.text === "Passport updated"));
  await waitSaved(a.page);
  await undoToast.getByRole("button", { name: "Undo" }).click();
  await until("undoing the removal didn't bring the item back with both languages' texts", async () => {
    const [en, nb] = [await itemsOf("en"), await itemsOf("nb")];
    return en.some((item) => item.key === "i2" && item.fields.text === "Tickets") &&
      nb.some((item) => item.key === "i2" && item.fields.text === "Billetter");
  });
  await until("undoing the removal lost text typed later in another item", async () =>
    (await itemsOf("en")).some((item) => item.key === "i1" && item.fields.text === "Passport updated"));
  await a.page.waitForFunction(() => [...document.querySelectorAll('input')].some((input) => input.value === "Tickets"), null, { timeout: 10_000 });
  await waitSaved(a.page);
  ok("undoing the removal brought the item back with both languages' texts and kept later text, in one write");

  // 2. Publish only English: Norwegian is left out and named.
  await a.page.getByTestId("editor-publish").click();
  const dialog = a.page.getByTestId("publish-entry");
  await dialog.getByTestId("publish-languages").waitFor({ timeout: 15_000 });
  await until("the English language isn't ticked", async () => dialog.getByTestId("publish-language-en").locator("input").isChecked());
  if (await dialog.getByTestId("publish-language-nb").locator("input").isChecked()) fail("Norwegian was ticked to publish though its new item has no text");
  if (!(await dialog.getByTestId("publish-language-nb").locator("input").isDisabled())) fail("Norwegian is not disabled in the publish dialog");
  const leftOut = (await dialog.getByTestId("publish-language-left-out-nb").textContent()) ?? "";
  if (!leftOut.includes("1 missing text")) fail(`the publish dialog doesn't say why Norwegian is left out: ${leftOut}`);
  await axeCheck(a.page, "matched publish dialog (en, light, desktop)");
  await cspCheck(a.page, "matched publish dialog (en, light, desktop)", a.errors);
  await shoot(dialog, "publish-languages-en-light-desktop");
  // Asking for approval takes every language: its view shows no ticks and says so.
  await until("Ask for approval isn't offered", async () => !(await dialog.getByTestId("publish-ask").isDisabled()));
  await dialog.getByTestId("publish-ask").click();
  await dialog.getByTestId("publish-languages-all").waitFor({ timeout: 10_000 });
  await axeCheck(a.page, "matched publish ask view (en, light, desktop)");
  await cspCheck(a.page, "matched publish ask view (en, light, desktop)", a.errors);
  await shoot(dialog, "publish-ask-en-light-desktop");
  await dialog.getByTestId("publish-back").click();
  await dialog.getByTestId("publish-languages").waitFor({ timeout: 10_000 });
  await dialog.getByTestId("publish-confirm").click();
  await a.page.getByTestId("toast").waitFor({ timeout: 15_000 });
  await until("publishing English didn't publish it alone or changed Norwegian's published state", async () => {
    const [en, nb] = [await read("en"), await read("nb")];
    const items = en.fields.items ?? [];
    return en.sys.status === "published" && items.some((item) => item.fields.text === "Insurance") && nb.sys.status === "changed" && (nb.fields.items ?? []).some((item) => item.key === newKey && item.fields.text === null);
  });
  ok("the publish dialog ticked English, named Norwegian as left out, and published only English");
  await a.context.close();

  // 3. Norwegian in English UI, desktop light: the hint from English, and the switcher's mark.
  const b = await open();
  await b.page.goto(`${host}/admin/entries/${id}?locale=nb&mode=edit`);
  const hint = hintIn(b.page, "In English: Insurance");
  await hint.waitFor({ timeout: 15_000 });
  await b.page.waitForFunction(() => [...document.querySelectorAll('input')].some((input) => input.value === "Billetter"), null, { timeout: 10_000 });
  await axeCheck(b.page, "matched list with hint (en, light, desktop)");
  await cspCheck(b.page, "matched list with hint (en, light, desktop)", b.errors);
  await hint.scrollIntoViewIfNeeded();
  await b.page.waitForTimeout(200);
  await shoot(b.page, "list-hint-en-light-desktop");
  const switcher = b.page.getByTestId("locale-switcher");
  await until("the language switcher doesn't say Norwegian lacks text", async () => ((await switcher.getAttribute("aria-label")) ?? "").includes("1 missing text"));
  await switcher.click();
  await b.page.getByTestId("locale-missing-nb").waitFor({ timeout: 10_000 });
  if (!((await b.page.getByTestId("locale-missing-nb").textContent()) ?? "").includes("1 missing text")) fail("the language menu doesn't mark Norwegian's missing text");
  await axeCheck(b.page, "language switcher with missing text (en, light, desktop)");
  await cspCheck(b.page, "language switcher with missing text (en, light, desktop)", b.errors);
  await shoot(b.page, "locale-switcher-mark-en-light-desktop");
  await b.context.close();
  ok("Norwegian showed the English text as a hint and the language switcher marked Norwegian's missing text, also to a screen reader");

  // 4. Dark, Norwegian UI and phone width.
  const dark = await open({ theme: "dark" });
  await dark.page.goto(`${host}/admin/entries/${id}?locale=nb&mode=edit`);
  const darkHint = hintIn(dark.page, "In English: Insurance");
  await darkHint.waitFor({ timeout: 15_000 });
  await axeCheck(dark.page, "matched list with hint (en, dark, desktop)");
  await darkHint.scrollIntoViewIfNeeded();
  await dark.page.waitForTimeout(200);
  await shoot(dark.page, "list-hint-en-dark-desktop");
  await dark.context.close();

  const no = await open({ lang: "nb" });
  await no.page.goto(`${host}/admin/entries/${id}?locale=nb&mode=edit`);
  const noHint = hintIn(no.page, "Insurance");
  await noHint.waitFor({ timeout: 15_000 });
  await axeCheck(no.page, "matched list with hint (nb, light, desktop)");
  await noHint.scrollIntoViewIfNeeded();
  await no.page.waitForTimeout(200);
  await shoot(no.page, "list-hint-nb-light-desktop");
  await no.context.close();

  const phone = await open({ device: "phone" });
  await phone.page.goto(`${host}/admin/entries/${id}?locale=nb&mode=edit`);
  const phoneHint = hintIn(phone.page, "In English: Insurance");
  await phoneHint.waitFor({ timeout: 15_000 });
  const wide = await phone.page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth + 1);
  if (wide) fail("the matched list scrolls sideways at a phone's width");
  await axeCheck(phone.page, "matched list with hint (en, light, phone)");
  await phoneHint.scrollIntoViewIfNeeded();
  await phone.page.waitForTimeout(200);
  await shoot(phone.page, "list-hint-en-light-phone");
  await phone.context.close();

  // 4b. Dark Norwegian phone: removing an item offers Undo in the toast; Undo puts it back with both languages' texts.
  const phoneToast = await open({ lang: "nb", theme: "dark", device: "phone" });
  await phoneToast.page.goto(`${host}/admin/entries/${id}?locale=nb&mode=edit`);
  await phoneToast.page.locator('[data-path="items"]').waitFor({ timeout: 15_000 });
  await waitSaved(phoneToast.page);
  const phoneCard = phoneToast.page.locator(".item-card").filter({ hasText: "Billetter" }).first();
  await phoneCard.waitFor({ timeout: 10_000 });
  await phoneCard.getByRole("button", { name: /^Fjern / }).click();
  const phoneQuestion = phoneToast.page.getByRole("alertdialog");
  await phoneQuestion.waitFor({ timeout: 10_000 });
  await phoneQuestion.getByRole("button", { name: "Fjern fra alle språk" }).click();
  await until("the item removed in Norwegian is still in one language", async () => (await keysOf("nb")).join() === `i1,${newKey}`);
  const norwegianToast = phoneToast.page.getByTestId("toast");
  await norwegianToast.getByRole("button", { name: "Angre" }).waitFor({ timeout: 10_000 });
  await axeCheck(phoneToast.page, "removal toast (nb, dark, phone)");
  await cspCheck(phoneToast.page, "removal toast (nb, dark, phone)", phoneToast.errors);
  await shoot(phoneToast.page, "remove-toast-nb-dark-phone");
  await norwegianToast.getByRole("button", { name: "Angre" }).click();
  await until("the Norwegian toast's Undo didn't bring the item back", async () =>
    (await keysOf("nb")).join() === `i1,${newKey},i2` && (await itemsOf("nb")).some((item) => item.key === "i2" && item.fields.text === "Billetter"));
  await waitSaved(phoneToast.page);
  await phoneToast.context.close();
  ok("the dark Norwegian phone toast offered Angre, which put the item back in both languages");

  // 5. Two tabs of one browser: one adds an item while the other is typing its own language. The typing tab
  // hears the announcement, reads the other language in the background, and waits for its own save before reading
  // its entry (the same browser context, as real tabs share their BroadcastChannel).
  const multi = await browser.newContext({ ...VIEWPORTS.desktop, colorScheme: "light", locale: "en-US", storageState });
  await watch(multi);
  const tabA = { context: multi, page: await multi.newPage() };
  const tabB = { page: await multi.newPage() };
  await tabA.page.goto(`${host}/admin/entries/${id}?locale=en&mode=edit`);
  await tabB.page.goto(`${host}/admin/entries/${id}?locale=nb&mode=edit`);
  await tabA.page.locator('[data-path="items"]').waitFor({ timeout: 15_000 });
  await tabB.page.locator('[data-path="items"]').waitFor({ timeout: 15_000 });
  await waitSaved(tabA.page);
  await waitSaved(tabB.page);
  const heard = { en: 0, nb: 0 };
  tabB.page.on("request", (request) => {
    const url = new URL(request.url());
    if (request.method() !== "GET" || !url.pathname.endsWith(`/entries/${id}`)) return;
    const locale = url.searchParams.get("locale");
    if (locale === "en" || locale === "nb") heard[locale]++;
  });
  heard.en = heard.nb = 0;
  // Hold tab A's write until tab B is typing, then hold its answer so tab B is still typing when its announcement
  // arrives. The live stream's hint for tab A's write therefore finds tab B with unsaved words too.
  let sendWrite = () => {};
  const writeMayGo = new Promise((resolve) => {
    sendWrite = resolve;
  });
  let releaseAnswer = () => {};
  const answerHeld = new Promise((resolve) => {
    releaseAnswer = resolve;
  });
  await tabA.page.route("**/api/authoring/v1/entries/*", async (route) => {
    if (route.request().method() !== "PATCH") return route.continue();
    await writeMayGo;
    const response = await route.fetch();
    await answerHeld;
    await route.fulfill({ response }).catch(() => {});
  });
  await tabA.page.locator('[data-path="items"]').getByRole("button", { name: "Add Item" }).click();
  const addedCard = tabA.page.locator('[data-path="items"] .item-card').last();
  const addedText = addedCard.locator('[data-path$=".text"] input');
  await addedText.fill("Groceries");
  await addedText.press("Tab");
  let releaseTyped = () => {};
  const typedMaySave = new Promise((resolve) => {
    releaseTyped = resolve;
  });
  await tabB.page.route("**/api/authoring/v1/entries/*", async (route) => {
    if (route.request().method() !== "PATCH") return route.continue();
    await typedMaySave;
    return route.continue();
  });
  const typed = tabB.page.locator('[data-path$=".text"] input').first();
  const nbReadsBeforeTyping = heard.nb;
  await typed.fill("Typed while the announcement arrives");
  sendWrite();
  await until("the extra item wasn't saved in English", async () => (await itemsOf("en")).length === 4);
  const enRead = tabB.page.waitForRequest((request) => {
    const url = new URL(request.url());
    return request.method() === "GET" && url.pathname.endsWith(`/entries/${id}`) && url.searchParams.get("locale") === "en";
  });
  releaseAnswer();
  await enRead;
  if (heard.nb !== nbReadsBeforeTyping) fail(`the typing tab read its entry again before saving: ${heard.nb - nbReadsBeforeTyping} reads`);
  if ((await typed.inputValue()) !== "Typed while the announcement arrives") fail("the typing tab lost what was typed when the announcement arrived");
  releaseTyped();
  await typed.press("Tab");
  await waitSaved(tabB.page);
  await until("the typed text wasn't saved after the announcement", async () => ((await itemsOf("nb"))[0]?.fields.text) === "Typed while the announcement arrives");
  await multi.close();
  ok("another tab's carried write waited for the open edit to save, and the typed text stayed");

  ok(`matched lists: add, move, remove with a question, undo with every language's texts and later text kept, publish one language, hint and marks; ${written.length} screenshots in ${out}`);
  return written;
}

/**
 * The preview on another site than the admin (http://127.0.0.1 framed by http://localhost): the token's cookies are
 * third-party there (Secure, SameSite=None, Partitioned), and the page, its edits and an unpublished image still show.
 */
export async function crossSiteFlow({ browser, host, storageState, out, dev, article, previewSite }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const context = await browser.newContext({ ...VIEWPORTS.desktop, colorScheme: "light", locale: "en-US", storageState });
  await watch(context);
  const page = await context.newPage();
  const errors = [];
  page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
  page.on("pageerror", (e) => errors.push(String(e)));
  await page.goto(`${host}/admin/entries/${article}?locale=en&mode=edit`);
  await formReady(page);
  await page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(() => fail("the cross-site preview didn't load"));
  const src = new URL(await page.getByTestId("preview-frame").getAttribute("src"));
  if (src.origin !== new URL(previewSite).origin || new URL(host).hostname === src.hostname) fail(`the preview isn't on another site: ${src.origin}`);
  const site = page.frameLocator('[data-testid="preview-frame"]');
  const heading = (await asDev("GET", `entries/${article}?locale=en`)).fields.heading;
  await site.locator("h1", { hasText: heading }).waitFor({ timeout: 15_000 }).catch(() => fail("the cross-site preview doesn't show the article"));
  for (let i = 0; i < 60; i++) {
    if (await site.locator("img.hero-image").evaluate((img) => img.complete && img.naturalWidth > 0 && img.currentSrc.includes("preview=")).catch(() => false)) break;
    if (i === 59) fail("the cross-site preview doesn't show the unpublished image");
    await new Promise((r) => setTimeout(r, 250));
  }
  const edited = `${heading} (across sites)`;
  await page.locator('[data-path="heading"] input').fill(edited);
  await page.locator('[data-path="summary"] textarea, [data-path="summary"] input').first().focus();
  await page.locator('[data-testid="save-state"][data-state="saved"]').waitFor({ timeout: 15_000 });
  await site.locator("h1", { hasText: edited }).waitFor({ timeout: 20_000 }).catch(() => fail("the cross-site preview didn't follow the edit (its partitioned cookie or the stream)"));
  await page.mouse.move(2, 2);
  await axeCheck(page, "cross-site preview (en, light, desktop)");
  await cspCheck(page, "cross-site preview (en, light, desktop)", errors);
  const file = join(out, "preview-cross-site-en-light-desktop.png");
  await page.screenshot({ path: file });
  written.push(file);
  await asDev("PATCH", `entries/${article}`, { locale: "en", set: { heading } });
  await context.close();
  ok(`the preview on another site (${src.origin} in ${new URL(host).origin}) showed the article, an unpublished image and an edit`);
  return written;
}

// Standalone: tour a host left running, with the session the E2E saved; or print the parts (--parts) or one part's flows
// (--flows <part>), which checks the table first; or check that a run's flows all ran (--ran <file>).
const standalone = import.meta.url === pathToFileURL(process.argv[1] ?? "").href;
if (standalone && process.argv[2] === "--ran") {
  try {
    checkRan(process.argv[3], { shard: process.env.ARONIA_E2E_ADMIN_SHARD || null, only: process.env.E2E_ONLY || null });
  } catch (error) {
    console.error(`admin-shots: FAIL: ${error.message}`);
    process.exitCode = 1;
  }
} else if (standalone && (process.argv[2] === "--parts" || process.argv[2] === "--flows")) {
  // Not awaited at the top level: checkParts imports this module.
  checkParts().then(
    () => {
      const names = process.argv[2] === "--parts" ? Object.keys(E2E_PARTS) : E2E_PARTS[process.argv[3]];
      if (!names) {
        console.error(`admin-shots: FAIL: there is no part "${process.argv[3]}" (the parts: ${Object.keys(E2E_PARTS).join(", ")})`);
        process.exitCode = 1;
      } else console.log(names.join("\n"));
    },
    (error) => {
      console.error(`admin-shots: FAIL: ${error.message}`);
      process.exitCode = 1;
    },
  );
} else if (standalone) {
  const [pwDir, work] = process.argv.slice(2);
  const host = process.env.E2E_HOST ?? "http://localhost:5184";
  const { chromium } = await import(pathToFileURL(join(pwDir, "node_modules/playwright-core/index.mjs")).href);
  const browser = withoutTips(await chromium.launch({ headless: true, args: ["--font-render-hinting=none"] }));
  try {
    const saved = JSON.parse(readFileSync(join(work, "tour.json"), "utf8"));
    const files = await tour({ browser, host, storageState: join(work, "state.json"), out: join(root, "artifacts/admin-shots/m16"), review: saved.review, open: saved.open });
    writeFileSync(join(work, "shots.txt"), files.join("\n"));
  } catch (error) {
    console.error(`admin-shots: FAIL: ${error instanceof CheckFailed ? error.message : (error?.stack ?? error)}`);
    process.exitCode = 1;
  } finally {
    await browser.close();
  }
}

/**
 * M15-A: the Changesets section and publishing. A changeset created from the list (worked in at once), an entry added
 * from the shared view with the picker and another removed, scheduled in a named time zone (shown in the browser's too)
 * and unscheduled, then published after a dry run with its confirm token; an agent's changeset reviewed, worked in and
 * edited by Ola, approved (stepping up with her passkey), its approval dropped live by the agent's next edit, approved
 * again and published; Request review from the shared draft of an entry whose type needs approval (the host runs with
 * Aronia:Approvals:Types = tag), approved and published; entries that exist only as a shared draft marked in the library
 * and the tree while working in a changeset, and added to it there. Each step is checked over the API, every page with
 * axe and CSP; screenshots in artifacts/admin-shots/m15-a/. `passkeys` are Ola's credentials (for the step-up page).
 */
export async function m15aFlow({ browser, host, storageState, out, dev, passkeys }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const fresh = await browser.newContext({ storageState });
  const freshPage = await fresh.newPage();
  await freshPage.goto(`${host}/admin/`);
  const olaToken = await sessionToken(freshPage);
  const asOla = caller(host, olaToken);
  await fresh.close();
  const open = async ({ lang = "en", theme = "light", device = "desktop", working = null, authenticator = false } = {}) => {
    const context = await browser.newContext({ ...VIEWPORTS[device], colorScheme: theme, locale: lang === "nb" ? "nb-NO" : "en-US", timezoneId: "Europe/Oslo", storageState });
    await watch(context);
    if (working) await context.addInitScript((id) => sessionStorage.setItem("aronia:working-in", id), working);
    const page = await context.newPage();
    if (authenticator) {
      // Ola's passkey in this browser too, for the step-up page.
      const cdp = await context.newCDPSession(page);
      await cdp.send("WebAuthn.enable", { enableUI: false });
      const { authenticatorId } = await cdp.send("WebAuthn.addVirtualAuthenticator", {
        options: { protocol: "ctap2", ctap2Version: "ctap2_1", transport: "internal", hasResidentKey: true, hasUserVerification: true, isUserVerified: true, automaticPresenceSimulation: true },
      });
      for (const credential of passkeys) await cdp.send("WebAuthn.addCredential", { authenticatorId, credential });
      // The host checks each passkey's signature counter: what this browser counted goes back to the caller's copy, so
      // the next browser holding Ola's passkey (the sign-in again at the end of the run) counts on from it.
      const close = context.close.bind(context);
      context.close = async (...args) => {
        const { credentials } = await cdp.send("WebAuthn.getCredentials", { authenticatorId });
        for (const used of credentials) {
          const kept = passkeys.find((c) => c.credentialId === used.credentialId);
          if (kept) kept.signCount = used.signCount;
        }
        return close(...args);
      };
    }
    const errors = [];
    page.on("console", (m) => m.type() === "error" && !m.text().startsWith("Failed to load resource") && !siteCutOff(m, host) && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    return { context, page, errors };
  };
  const check = async (page, errors, label) => {
    await quiet(page);
    await page.waitForTimeout(250);
    await axeCheck(page, label);
    await cspCheck(page, label, errors);
  };
  const shoot = async (target, name, options = {}) => {
    const file = join(out, `${name}.png`);
    await target.screenshot({ path: file, ...options });
    written.push(file);
  };
  const until = async (what, test, tries = 80) => {
    for (let i = 0; i < tries; i++) {
      if (await test()) return;
      await new Promise((r) => setTimeout(r, 250));
    }
    fail(what);
  };
  const changesetOf = (id) => asDev("GET", `changesets/${id}`);
  const waitState = (id, state, what) => until(`${what}: the changeset isn't ${state}`, async () => (await changesetOf(id)).state === state);
  /** Approves on the changeset's page, through the step-up page when the host asks for it. */
  const approve = async (page, id) => {
    // Read afresh: no notice left from an earlier approval stands in for this one.
    await page.reload();
    await pressApprove(page);
    const outcome = await Promise.race([
      page.waitForURL(/\/auth\/step-up/, { timeout: 15_000 }).then(() => "step-up"),
      page.getByText("Approved. This request is ready to publish").waitFor({ timeout: 15_000 }).then(() => "approved"),
    ]);
    if (outcome === "step-up") {
      await page.getByRole("button", { name: "Confirm with your passkey" }).click();
      await page.waitForURL(new RegExp(`/admin/changesets/${id}`), { timeout: 15_000 });
      await page.getByText("Approved. This request is ready to publish").waitFor({ timeout: 15_000 });
    }
    await waitState(id, "approved", "after approving");
  };
  /** Publishes from the changeset's page: the dry run's dialog, then Publish with its confirm token. */
  const publish = async (page, id, shot = null) => {
    await reviewAct(page, "manage-publish");
    const dialog = page.getByTestId("publish-changeset");
    await dialog.getByTestId("publish-confirm").waitFor({ timeout: 15_000 }).catch(async () => fail(`the publish dialog didn't offer Publish: ${await dialog.innerText().catch(() => "")}`));
    if (shot) {
      await check(page, [], `${shot} dialog`);
      await shoot(page, shot);
    }
    await dialog.getByTestId("publish-confirm").click();
    await waitState(id, "published", "after publishing from the page");
    await page.getByText("Published.", { exact: true }).waitFor({ timeout: 15_000 });
  };

  const homeId = (await asDev("GET", "entries?type=landingPage&site=main&limit=50")).items.find((i) => i.url === "/")?.id ?? fail("no front page");
  const page = async (slug, heading, summary, { publish: live = false, as = asOla } = {}) => {
    const made = (await as("POST", "entries", { type: "landingPage", site: "main", parent: homeId, locale: "en", target: "shared", fields: { slug, heading, summary, body: md(summary) } })).entry.id;
    if (live) await asDev("POST", `entries/${made}/publish`, {});
    return made;
  };

  // 1. A changeset created from the list: worked in at once, its page opened.
  const a = await open();
  await a.page.goto(`${host}/admin/changesets`);
  await a.page.getByTestId("new-changeset-button").click();
  const create = a.page.getByTestId("new-changeset");
  await create.getByRole("textbox", { name: "Title" }).fill("Spring pages");
  await create.getByRole("textbox", { name: "Description (optional)" }).fill("New pages for the spring season, and the opening hours.");
  await check(a.page, a.errors, "new changeset dialog");
  await shoot(a.page, "create-changeset-en-light-desktop");
  await create.getByRole("button", { name: "Create and switch" }).click();
  await a.page.waitForURL(/\/admin\/changesets\/[0-9a-f-]{36}/, { timeout: 15_000 });
  const spring = a.page.url().match(/changesets\/([0-9a-f-]{36})/)[1];
  if ((await changesetOf(spring)).title !== "Spring pages") fail("the new changeset isn't titled Spring pages");
  await framed(a.page, spring).waitFor({ timeout: 15_000 }).catch(() => fail("the tab doesn't work in the new changeset"));
  await a.page.getByText("No entries yet").first().waitFor({ timeout: 15_000 });
  ok("a changeset created from the list opens on its page, and the tab works in it");

  // 2. An entry added from the shared view with the picker (from its shared draft), another added and removed.
  const walk = await page("orchard-walk", "A walk through the orchard", "Guided walks on Saturdays in April.");
  const hours = await page("spring-hours", "Spring opening hours", "Longer days from March.", { publish: true });
  await asOla("PATCH", `entries/${hours}`, { locale: "en", target: "shared", set: { summary: "Longer days from March: 9 to 19." } });
  await reviewAct(a.page, "add-entry");
  const add = a.page.getByTestId("add-entry-dialog");
  await add.getByTestId("add-entry-search").fill("orchard walk");
  await add.getByRole("button", { name: /A walk through the orchard/ }).click();
  await add.getByTestId("add-from-shared").waitFor({ timeout: 10_000 }).catch(() => fail("adding an entry never published doesn't offer its shared draft"));
  await check(a.page, a.errors, "add entry picker");
  await shoot(a.page, "add-entry-picker-en-light-desktop");
  await add.getByTestId("add-entry-confirm").click();
  await until("the walk isn't in the changeset", async () => (await changesetOf(spring)).entries.some((e) => e.id === walk));
  await a.page.getByTestId("compare-entry-pick").filter({ hasText: "A walk through the orchard" }).first().waitFor({ timeout: 15_000 });
  // The changed page, from its shared draft (the picker's second step offers all three ways).
  await reviewAct(a.page, "add-entry");
  await add.getByTestId("add-entry-search").fill("spring opening hours");
  await add.getByRole("button", { name: /Spring opening hours/ }).click();
  await add.getByTestId("add-from-published").waitFor({ timeout: 10_000 }).catch(() => fail("a changed page doesn't offer starting from what is published"));
  await add.getByTestId("add-from-published").click();
  await add.getByTestId("add-entry-confirm").click();
  await until("the opening hours aren't in the changeset", async () => (await changesetOf(spring)).entries.some((e) => e.id === hours));
  await a.page.getByTestId("compare-entry-pick").filter({ hasText: "Spring opening hours" }).click();
  await a.page.getByRole("button", { name: "Remove Spring opening hours from request" }).click();
  const remove = a.page.getByTestId("remove-entry");
  await remove.getByTestId("remove-entry-confirm").and(a.page.locator(":enabled")).waitFor({ timeout: 15_000 });
  await remove.getByTestId("remove-entry-confirm").click();
  await until("the opening hours are still in the changeset", async () => !(await changesetOf(spring)).entries.some((e) => e.id === hours));
  ok("the picker added a page from its shared draft and a changed one from what is published; Remove took that one out after its dry run");

  // 3. Scheduled in New York's time (shown in the browser's Oslo time too), then unscheduled.
  const when = new Date(Date.now() + 10 * 24 * 3600_000);
  const day = new Intl.DateTimeFormat("en-CA", { timeZone: "America/New_York", year: "numeric", month: "2-digit", day: "2-digit" }).format(when);
  await asOla("POST", `changesets/${spring}/entries`, { entry: hours, from: "published" });
  await asOla("PATCH", `entries/${hours}`, { changeset: spring, locale: "en", set: { heading: "Spring opening hours, extended" } });
  await a.page.reload();
  await reviewAct(a.page, "manage-schedule");
  const schedule = a.page.getByTestId("schedule-dialog");
  await schedule.getByTestId("schedule-zone").selectOption("America/New_York");
  await schedule.getByTestId("schedule-date").fill(day);
  await schedule.getByTestId("schedule-time").fill("09:00");
  await schedule.getByTestId("schedule-when-own").waitFor({ timeout: 10_000 }).catch(() => fail("the schedule dialog doesn't show the time in the browser's zone"));
  await schedule.getByTestId("schedule-confirm").and(a.page.locator(":enabled")).waitFor({ timeout: 15_000 }).catch(async () => fail(`the schedule's dry run didn't pass: ${await schedule.innerText()}`));
  await check(a.page, a.errors, "schedule dialog");
  await shoot(a.page, "schedule-time-zones-en-light-desktop");
  await schedule.getByTestId("schedule-confirm").click();
  await waitState(spring, "scheduled", "after scheduling");
  const at = (await changesetOf(spring)).publishAt;
  const inNewYork = new Intl.DateTimeFormat("en-CA", { timeZone: "America/New_York", year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hourCycle: "h23" }).format(new Date(at));
  if (inNewYork !== `${day}, 09:00`) fail(`the changeset is scheduled for ${at} (${inNewYork} in New York), not ${day} 09:00 there`);
  await a.page.getByTestId("publish-at").waitFor({ timeout: 15_000 });

  // One entry taken out while it is scheduled: what will happen first, then off the schedule, out, and scheduled for the same time.
  await a.page.getByTestId("compare-entry-pick").filter({ hasText: "Spring opening hours, extended" }).click();
  await a.page.getByRole("button", { name: "Remove Spring opening hours, extended from schedule" }).click();
  const takeOut = a.page.getByTestId("take-out-dialog");
  await takeOut.getByTestId("take-out-confirm").waitFor({ timeout: 15_000 }).catch(async () => fail(`the entry can't be taken out: ${await takeOut.innerText()}`));
  await check(a.page, a.errors, "take out of the schedule");
  await shoot(a.page, "take-out-en-light-desktop");
  // The answers to the first two steps are lost: the dialog reads what the changeset is, and goes on from there.
  const losing = (url) => /\/(unschedule|entries\/[^/]+\/remove)$/.test(url.pathname) && url.searchParams.get("dryRun") !== "true";
  const lost = new Set();
  await a.page.route(losing, async (route) => {
    const at = new URL(route.request().url()).pathname;
    if (lost.has(at)) return route.continue();
    lost.add(at);
    await route.fetch();
    await route.abort();
  });
  await takeOut.getByTestId("take-out-confirm").click();
  const stopped = takeOut.getByTestId("take-out-stopped");
  await stopped.getByText("is still included").waitFor({ timeout: 15_000 }).catch(async () => fail(`the dialog doesn't say what the changeset is after a lost answer: ${await takeOut.innerText()}`));
  await takeOut.getByTestId("take-out-go-on").click();
  await stopped.getByText("has been removed").waitFor({ timeout: 15_000 }).catch(async () => fail(`the dialog doesn't say that the entry is out after a lost answer: ${await takeOut.innerText()}`));
  await check(a.page, a.errors.filter((e) => !/Failed to load resource|ERR_FAILED/.test(String(e))), "take out, stopped");
  await shoot(a.page, "take-out-stopped-en-light-desktop");
  await takeOut.getByTestId("take-out-go-on").click();
  await takeOut.waitFor({ state: "detached", timeout: 15_000 }).catch(async () => fail(`taking the entry out stopped: ${await takeOut.innerText()}`));
  const after = await changesetOf(spring);
  if (after.state !== "scheduled" || after.publishAt !== at || after.entries.length === 0 || after.entries.some((e) => e.id === hours)) fail(`after taking the entry out, the changeset is ${after.state} for ${after.publishAt} with ${after.entries.length} entries`);
  await a.page.unroute(losing);
  a.errors.splice(0, a.errors.length, ...a.errors.filter((e) => !/Failed to load resource|ERR_FAILED/.test(String(e))));
  await a.page.getByTestId("compare-done").waitFor({ timeout: 10_000 });
  ok("one entry came out of the scheduled changeset, and the rest is scheduled for the same time");
  await reviewAct(a.page, "manage-unschedule");
  await waitState(spring, "open", "after unscheduling");
  ok(`scheduled for 09:00 in New York (${at}), shown in Oslo time too, then unscheduled`);

  // 4. Published after its dry run, with the confirm token; the Query API serves the page.
  await a.page.getByTestId("state").filter({ hasText: "Open" }).waitFor({ timeout: 15_000 });
  await check(a.page, a.errors, "changeset page (en, light, desktop)");
  await shoot(a.page, "changeset-page-en-light-desktop", { fullPage: true });
  await publish(a.page, spring, "publish-dry-run-en-light-desktop");
  await shoot(a.page, "published-en-light-desktop", { fullPage: true });
  const walkLive = await (await fetch(`${host}/api/query/v1/sites/main/resolve?path=/orchard-walk`)).json();
  if (walkLive.entry?.fields?.heading !== "A walk through the orchard") fail(`the Query API serves ${JSON.stringify(walkLive.entry?.fields?.heading)} at /orchard-walk`);
  ok("published after its dry run, with the confirm token; the page is live");
  await a.context.close();

  // 5. An agent's changeset: reviewed, worked in and edited by Ola, approved, dropped by the agent's next edit (live),
  // approved again and published.
  const visit = await page("visiting", "Visiting the nursery", "Directions and parking.", { publish: true });
  const agent = await asDev("POST", "tokens", { kind: "service", name: "Copy assistant", client: "Copy assistant", agent: true, roles: ["editor"], scopes: ["content:read", "content:write"] });
  const asAgent = caller(host, agent.secret);
  const agentEdit = await asAgent("PATCH", `entries/${visit}`, { locale: "en", set: { heading: "Visiting the nursery", summary: "Directions, parking and the bus from town." } });
  const agentCs = agentEdit.target?.changeset?.id ?? fail(`the agent's edit didn't go to its changeset: ${JSON.stringify(agentEdit.target)}`);
  await asAgent("POST", `changesets/${agentCs}/request-review`, { comment: "Updated the directions." });
  const b = await open({ authenticator: true });
  await b.page.goto(`${host}/admin/changesets/${agentCs}`);
  await b.page.getByRole("heading", { level: 1, name: /Copy assistant/ }).waitFor({ timeout: 15_000 });
  await reviewAct(b.page, "manage-work-in");
  await framed(b.page, agentCs).waitFor({ timeout: 15_000 });
  await b.page.getByRole("link", { name: "Edit Visiting the nursery", exact: true }).click();
  await b.page.waitForURL(new RegExp(`/admin/entries/${visit}\\?.*changeset=${agentCs}`), { timeout: 15_000 });
  const summary = b.page.getByRole("textbox", { name: "Summary" });
  await summary.fill("Directions, parking and the bus from town (line 31).");
  await b.page.locator('[data-testid="save-state"][data-state="saved"]').waitFor({ timeout: 15_000 });
  await until("Ola's edit isn't in the agent's changeset", async () => (await asDev("GET", `entries/${visit}?locale=en&changeset=${agentCs}`)).fields.summary.includes("line 31"));
  if (!(await changesetOf(agentCs)).review.authors?.some((x) => x.id === "ola@example.com")) fail("Ola isn't among the agent's changeset's authors after her edit");
  await b.page.goto(`${host}/admin/changesets/${agentCs}`);
  await b.page.getByTestId("compare-rail").waitFor({ timeout: 15_000 });
  await approve(b.page, agentCs);
  // The agent writes again: the page drops the approval on its next read (every 30 seconds), without a reload.
  await asAgent("PATCH", `entries/${visit}`, { locale: "en", set: { heading: "Visiting us" } });
  await b.page.locator(".badge-stale").waitFor({ timeout: 45_000 }).catch(() => fail("the page didn't show the dropped approval on its own"));
  await b.page.getByTestId("state").filter({ hasText: "In review" }).waitFor({ timeout: 15_000 });
  await check(b.page, b.errors, "an agent's changeset with its approval dropped");
  await shoot(b.page, "agent-changeset-dropped-en-light-desktop", { fullPage: true });
  await approve(b.page, agentCs);
  await publish(b.page, agentCs);
  const visitLive = await (await fetch(`${host}/api/query/v1/sites/main/resolve?path=/visiting`)).json();
  if (visitLive.entry?.fields?.heading !== "Visiting us" || !visitLive.entry?.fields?.summary?.includes("line 31")) fail(`the agent's and Ola's edits aren't live: ${JSON.stringify(visitLive.entry?.fields)}`);
  await check(b.page, b.errors, "an agent's changeset published");
  await shoot(b.page, "agent-changeset-published-en-light-desktop", { fullPage: true });
  ok("an agent's changeset was reviewed, worked in and edited, approved, dropped live by its next edit, approved again and published");
  await b.context.close();

  // 6. Ask for approval from the shared draft where the type needs one (tags here): the draft moves into a new changeset
  // that waits for approval, and the person stays on the tag there, which says that it waits.
  const tag = (await asOla("POST", "entries", { type: "tag", locale: "en", target: "shared", fields: { label: "Pruning" } })).entry.id;
  const directly = await fetch(`${host}/api/authoring/v1/entries/${tag}/publish?dryRun=true`, { method: "POST", headers: { Authorization: `Bearer ${olaToken}`, "Content-Type": "application/json" }, body: "{}" });
  if (directly.status !== 403 || (await directly.json()).reason !== "approvalRequired") fail(`publishing the tag directly isn't refused for approval (${directly.status})`);
  const c = await open({ authenticator: true });
  await c.page.goto(`${host}/admin/entries/${tag}?locale=en&mode=edit`);
  const request = c.page.getByTestId("editor-publish");
  await request.filter({ hasText: "Request approval" }).waitFor({ timeout: 15_000 }).catch(async () => fail(`the tag's editor doesn't offer Ask for approval: ${await request.textContent().catch(() => "none")}`));
  await request.click();
  const dialog = c.page.getByTestId("publish-entry");
  await dialog.getByTestId("publish-needs-approval").waitFor({ timeout: 10_000 });
  await check(c.page, c.errors, "ask for approval from the shared draft");
  await shoot(c.page, "ask-for-approval-en-light-desktop");
  await dialog.getByTestId("publish-request-confirm").click();
  await c.page.getByTestId("approval-note").filter({ hasText: "Sent for approval" }).waitFor({ timeout: 15_000 }).catch(() => fail("nothing says that the tag waits for approval"));
  const tagCs = new URL(c.page.url()).searchParams.get("changeset") ?? fail(`the tag isn't open in its changeset after asking: ${c.page.url()}`);
  await check(c.page, c.errors, "the tag after asking for approval");
  await shoot(c.page, "asked-for-approval-en-light-desktop");
  const requested = await changesetOf(tagCs);
  if (requested.state !== "in_review" || !requested.entries.some((e) => e.id === tag)) fail(`the tag's changeset is ${requested.state} with ${JSON.stringify(requested.entries.map((e) => e.id))}`);
  await c.page.getByTestId("approval-review").click();
  await approve(c.page, tagCs);
  await publish(c.page, tagCs);
  if ((await asDev("GET", `entries/${tag}?locale=en`)).sys.status !== "published") fail("the tag isn't published after its changeset");
  ok("asking for approval moved the tag's shared draft into a changeset in review and showed it; approved, it published");
  await c.context.close();

  // 6b. The publish dialog with several edits: a page with a problem stops the others until it is unticked, two pages go out
  // together in one publish, a page that is live as it is says so, and one is scheduled.
  const paths = await page("garden-paths", "Garden paths", "Which paths are open in winter.");
  const orchardPage = await page("orchard-in-winter", "The orchard in winter", "Forty trees and a bench.");
  // Its address is another live page's.
  const taken = await page("visiting", "Visiting in winter", "Shorter days, warmer gloves.");
  const states = async (...entries) => Promise.all(entries.map(async (e) => (await asDev("GET", `entries/${e}?locale=en`)).sys.status));
  const before = (await asDev("GET", "changesets?state=published&limit=100")).items.map((x) => x.id);
  const openDialog = async (p, entry) => {
    await p.goto(`${host}/admin/entries/${entry}?locale=en`);
    await p.getByTestId("editor-publish").click({ timeout: 15_000 });
    const shown = p.getByTestId("publish-entry");
    await shown.waitFor({ timeout: 10_000 });
    return shown;
  };
  const rowOf = (shown, entry) => shown.locator(`[data-testid="publish-row"][data-entry="${entry}"]`);
  const tick = async (shown, entry, state) => {
    await rowOf(shown, entry).locator("label").click({ timeout: 15_000 });
    await shown.locator(`[data-entry="${entry}"][data-state="${state}"]`).waitFor({ timeout: 15_000 }).catch(async () => fail(`the row is ${await rowOf(shown, entry).getAttribute("data-state")}, not ${state}: ${await rowOf(shown, entry).innerText()}`));
  };
  const e = await open();
  const several = await openDialog(e.page, paths);
  await several.locator(`[data-testid="publish-here"] [data-entry="${paths}"][data-state="ready"]`).waitFor({ timeout: 15_000 });
  await several.getByRole("button", { name: "Publish page", exact: true }).waitFor({ timeout: 5_000 }).catch(() => fail("the button doesn't say Publish this page"));
  await tick(several, orchardPage, "ready");
  await tick(several, taken, "stopped");
  if ((await rowOf(several, taken).getByTestId("publish-problems").getByRole("link").count()) === 0) fail("the refused page's problem has no link");
  if (!(await rowOf(several, taken).locator("input").isChecked())) fail("the dialog unticked a page by itself");
  await rowOf(several, taken).getByText("Uncheck to publish the rest.").waitFor({ timeout: 5_000 });
  if (await several.getByTestId("publish-confirm").isEnabled()) fail("the main button is on while a ticked page can't go out");
  await check(e.page, e.errors, "publish dialog, one page stops the rest");
  await shoot(e.page, "publish-stopped-en-light-desktop");
  await rowOf(several, taken).locator("label").click();
  await rowOf(several, orchardPage).and(several.locator('[data-state="ready"]')).waitFor({ timeout: 15_000 });
  if (/aronia-admin/.test(await several.innerText())) fail("the dialog names the admin as the client of an edit");
  await check(e.page, e.errors, "publish dialog with several pages");
  await shoot(e.page, "publish-several-en-light-desktop");
  await several.getByRole("button", { name: "Publish 2 pages", exact: true }).waitFor({ timeout: 5_000 }).catch(() => fail("the button doesn't say Publish 2 pages"));
  await e.page.keyboard.press("Control+Enter");
  await e.page.getByTestId("toast").filter({ hasText: "Published 2 pages." }).waitFor({ timeout: 20_000 }).catch(async () => fail(`the two pages weren't published: ${await several.innerText().catch(() => "")}`));
  if ((await states(paths, orchardPage, taken)).join() !== "published,published,unpublished") fail(`after publishing two pages: ${await states(paths, orchardPage, taken)}`);
  const together = (await asDev("GET", "changesets?state=published&limit=100")).items.filter((x) => !before.includes(x.id));
  if (together.length !== 0) fail(`the two pages went out through ${JSON.stringify(together.map((x) => x.title))}, not in one publish`);
  await shoot(e.page, "published-several-en-light-desktop");
  await e.page.goto(`${host}/admin/entries/${paths}?locale=en`);
  await e.page.getByTestId("editor-nothing").waitFor({ timeout: 15_000 }).catch(() => fail("the bar doesn't say that a page live as it is has nothing to publish"));
  if ((await e.page.getByTestId("editor-publish").count()) > 0) fail("the bar offers to publish a page that is live as it is");
  await check(e.page, e.errors, "a page with nothing to publish");
  await e.context.close();
  ok("two pages were published together with Ctrl+Enter, past one with a problem; a page live as it is says so");

  // A new page under a new section under a new section: each step names the next one, and all go out at once. A page whose draft goes to a changeset
  // while the dialog is open stops the publish, and isn't listed afterwards. A problem's link leads to its field.
  const section = await page("workshops", "Workshops", "Learn with the gardeners.");
  const course = (await asOla("POST", "entries", { type: "landingPage", site: "main", parent: section, locale: "en", target: "shared", fields: { slug: "winter", heading: "Winter workshops", summary: "January to March.", body: md("January to March.") } })).entry.id;
  const lesson = (await asOla("POST", "entries", { type: "landingPage", site: "main", parent: course, locale: "en", target: "shared", fields: { slug: "grafting", heading: "Grafting apple trees", summary: "One evening in March.", body: md("One evening in March.") } })).entry.id;
  const leaving = await page("frost-map", "The frost map", "Where the cold settles.");
  const g = await open();
  const pair = await openDialog(g.page, lesson);
  const needs = rowOf(pair, lesson).getByTestId("publish-needs");
  await needs.filter({ hasText: "Winter workshops" }).waitFor({ timeout: 15_000 });
  await check(g.page, g.errors, "publish dialog, a page that needs another");
  await shoot(g.page, "publish-needs-en-light-desktop");
  await needs.getByTestId("publish-tick-with").click();
  const above = rowOf(pair, course).getByTestId("publish-needs");
  await above.getByRole("link", { name: "Workshops", exact: true }).waitFor({ timeout: 15_000 }).catch(async () => fail(`the section doesn't say it needs the one above: ${await pair.innerText()}`));
  await above.getByTestId("publish-tick-with").click();
  await pair.locator(`[data-entry="${section}"][data-state="ready"]`).waitFor({ timeout: 15_000 });
  await tick(pair, leaving, "ready");
  const elsewhere = (await asOla("POST", "changesets", { title: "Frost" })).id;
  await asOla("POST", `changesets/${elsewhere}/entries`, { entry: leaving, move: true });
  await pair.getByRole("button", { name: "Publish 4 pages", exact: true }).click();
  await pair.getByTestId("publish-changed").filter({ hasText: /^The frost map changed/ }).waitFor({ timeout: 15_000 }).catch(async () => fail(`the draft that moved away didn't stop the publish: ${await pair.innerText().catch(() => "")}`));
  if ((await states(section, lesson, leaving)).join() !== "unpublished,unpublished,unpublished") fail(`something went live past the draft that moved away: ${await states(section, lesson, leaving)}`);
  await check(g.page, g.errors, "publish dialog, a page changed since it was ticked");
  await shoot(g.page, "publish-changed-en-light-desktop");
  await rowOf(pair, leaving).getByTestId("publish-away").getByRole("link", { name: "Frost", exact: true }).waitFor({ timeout: 5_000 });
  await rowOf(pair, leaving).locator("label").click();
  await pair.getByRole("button", { name: "Publish 3 pages", exact: true }).click();
  await g.page.getByTestId("toast").filter({ hasText: "Published 3 pages." }).waitFor({ timeout: 20_000 }).catch(async () => fail(`the page and its sections weren't published: ${await pair.innerText().catch(() => "")}`));
  if ((await states(section, course, lesson)).join() !== "published,published,published") fail(`the page and its sections are ${await states(section, course, lesson)}`);
  const linked = await openDialog(g.page, taken);
  await linked.getByTestId("publish-mine").or(linked.getByTestId("publish-others")).first().waitFor({ timeout: 15_000 });
  if ((await rowOf(linked, leaving).count()) > 0) fail("a page whose draft moved to a changeset is still listed");
  await rowOf(linked, taken).getByTestId("publish-problems").getByRole("link").first().click({ timeout: 15_000 });
  await linked.waitFor({ state: "hidden", timeout: 10_000 });
  await until("the problem's link didn't put the focus in a field of the form", () => g.page.evaluate(() => document.activeElement?.matches("input, textarea, [contenteditable=true]") === true && document.activeElement.closest("[role=dialog]") === null));
  await g.context.close();
  await asDev("POST", `changesets/${elsewhere}/abandon`, {});
  ok("a page went out with the two sections it needs, a draft that moved away stopped the publish, and a problem's link led to its field");

  // Settings that require a new journal page go out with it. Norwegian on a page whose parent is in English only says so and
  // offers nothing, since no edit would put the parent there. A section in a changeset is said to be there, by its name.
  const journal = (await asOla("POST", "entries", { type: "newsPage", site: "main", parent: homeId, locale: "en", target: "shared", fields: { slug: "garden-journal", heading: "The garden journal" } })).entry.id;
  const had = (await asDev("GET", "entries?type=siteSettings&site=main")).items[0]?.id ?? null;
  const oldJournal = had === null ? null : (await asDev("GET", `entries/${had}`)).fields.newsPage.id;
  const settings = had ?? (await asOla("POST", "entries", { type: "siteSettings", site: "main", target: "shared", fields: { newsPage: journal } })).entry.id;
  if (had !== null) await asOla("PATCH", `entries/${had}`, { target: "shared", set: { newsPage: journal } });
  const h = await open();
  const needy = await openDialog(h.page, settings);
  const wants = rowOf(needy, settings).getByTestId("publish-needs");
  await wants.filter({ hasText: "The garden journal" }).waitFor({ timeout: 15_000 }).catch(async () => fail(`the settings don't name the journal they need: ${await needy.innerText()}`));
  await wants.getByTestId("publish-tick-with").click();
  await needy.getByRole("button", { name: "Publish 2 entries", exact: true }).click({ timeout: 15_000 });
  await h.page.getByTestId("toast").filter({ hasText: "Published 2 entries." }).waitFor({ timeout: 20_000 }).catch(async () => fail(`the settings and the journal weren't published: ${await needy.innerText().catch(() => "")}`));
  if ((await states(settings, journal)).join() !== "published,published") fail(`the settings and the journal are ${await states(settings, journal)}`);

  const child = (await asOla("POST", "entries", { type: "landingPage", site: "main", parent: paths, locale: "en", target: "shared", fields: { slug: "gravel", heading: "Gravel paths", summary: "Dry in all weathers.", body: md("Dry in all weathers.") } })).entry.id;
  await asDev("POST", `entries/${child}/publish`, {});
  await asOla("POST", `entries/${child}/locales`, { locale: "nb", from: "en", target: "shared", fields: { heading: "Grusstier" } });
  const english = await openDialog(h.page, child);
  // Only the open language is ticked at first.
  await english.getByTestId("publish-language-nb").locator("label.checkbox").click({ timeout: 15_000 });
  const lacks = rowOf(english, child).getByTestId("publish-needs");
  await lacks.filter({ hasText: "Requires landing page Garden paths, which isn't published in Norwegian Bokmål yet. No unpublished edits would make it live." }).waitFor({ timeout: 15_000 }).catch(async () => fail(`the dialog doesn't say which language the parent lacks: ${await english.innerText()}`));
  if ((await lacks.getByRole("button").count()) > 0) fail("the dialog offers to tick a parent that has nothing in the language");
  await check(h.page, h.errors, "publish dialog, a parent in English only");
  await shoot(h.page, "publish-needs-language-en-light-desktop");

  const nursery = (await asOla("POST", "changesets", { title: "Nursery launch" })).id;
  const held = (await asOla("POST", "entries", { type: "landingPage", site: "main", parent: homeId, locale: "en", target: "shared", fields: { slug: "nursery", heading: "The nursery", summary: "Seedlings.", body: md("Seedlings.") } })).entry.id;
  const seedlings = (await asOla("POST", "entries", { type: "landingPage", site: "main", parent: held, locale: "en", target: "shared", fields: { slug: "seedlings", heading: "Seedlings for sale", summary: "From April.", body: md("From April.") } })).entry.id;
  await asOla("POST", `changesets/${nursery}/entries`, { entry: held, move: true });
  const waiting = await openDialog(h.page, seedlings);
  await rowOf(waiting, seedlings).getByTestId("publish-needs").filter({ hasText: /The nursery.*in request Nursery launch/ }).waitFor({ timeout: 15_000 }).catch(async () => fail(`the dialog doesn't say which changeset has the section: ${await waiting.innerText()}`));
  await shoot(h.page, "publish-needs-changeset-en-light-desktop");

  // An edit saved right before the press isn't published unseen: the dialog says so, and the next press takes it.
  const pond = await page("pond", "The pond", "Frogs from March.");
  const pressed = await openDialog(h.page, pond);
  await rowOf(pressed, pond).and(pressed.locator('[data-state="ready"]')).waitFor({ timeout: 15_000 });
  await asDev("PATCH", `entries/${pond}`, { target: "shared", locale: "en", set: { summary: "Frogs from April." } });
  await pressed.getByTestId("publish-confirm").click();
  await pressed.getByTestId("publish-changed").filter({ hasText: "The pond" }).waitFor({ timeout: 15_000 }).catch(async () => fail(`an edit saved right before the press didn't stop the publish: ${await pressed.innerText().catch(() => "")}`));
  if ((await states(pond)).join() !== "unpublished") fail(`the page went live with an edit nobody had seen: ${await states(pond)}`);
  await pressed.getByRole("button", { name: "Publish page", exact: true }).click();
  await until("the page wasn't published at the second press", async () => (await states(pond)).join() === "published");

  // Nor does a page go live at an address nobody saw: moved while the dialog is open, it is shown with its new one.
  const bench = await page("bench", "A bench in the shade", "Under the apple tree.");
  const moving = await openDialog(h.page, bench);
  await rowOf(moving, bench).filter({ hasText: "/bench" }).and(moving.locator('[data-state="ready"]')).waitFor({ timeout: 15_000 });
  await asDev("POST", `entries/${bench}/move`, { parent: pond, target: "shared" });
  await moving.getByTestId("publish-schedule").click();
  await moving.getByTestId("schedule-date").fill("2030-12-02");
  await moving.getByTestId("schedule-time").fill("09:00");
  await moving.getByTestId("publish-schedule-confirm").click();
  const movedNotice = (address) => moving.getByTestId("publish-changed").filter({ hasText: `A bench in the shade now has a different URL: ${address}. It or a parent page was moved or renamed.` });
  await movedNotice("/pond/bench").waitFor({ timeout: 15_000 }).catch(async () => fail(`a page moved before it was scheduled didn't stop that: ${await moving.innerText().catch(() => "")}`));
  await asDev("POST", `entries/${bench}/move`, { parent: homeId, target: "shared" });
  await moving.getByTestId("publish-confirm").click();
  await movedNotice("/bench").waitFor({ timeout: 15_000 }).catch(async () => fail(`a page moved right before the press didn't stop the publish: ${await moving.innerText().catch(() => "")}`));
  if ((await states(bench)).join() !== "unpublished") fail(`the page went live at an address nobody had seen: ${await states(bench)}`);
  await check(h.page, h.errors, "publish dialog, a page moved meanwhile");
  await shoot(h.page, "publish-moved-en-light-desktop");
  await moving.getByRole("button", { name: "Publish page", exact: true }).click();
  await until("the moved page wasn't published at the second press", async () => (await states(bench)).join() === "published");
  await h.context.close();
  // As they were, for the flows after this one.
  await asDev("POST", `changesets/${nursery}/abandon`, {});
  if (oldJournal !== null) {
    await asOla("PATCH", `entries/${settings}`, { target: "shared", set: { newsPage: oldJournal } });
    await asDev("POST", `entries/${settings}/publish`, {});
  } else await asDev("POST", `entries/${settings}/unpublish`, {});
  ok("settings went out with the journal they require, and what a page needs was named where it lacks a language or is in a changeset, and an edit or a move right before the press was shown first");

  const later = await page("winter-hours", "Winter hours", "Open ten to three.");
  const f = await open({ lang: "nb", theme: "dark", device: "phone" });
  const small = await openDialog(f.page, later);
  await small.locator(`[data-entry="${later}"][data-state="ready"]`).waitFor({ timeout: 15_000 });
  await check(f.page, f.errors, "publish dialog (nb, dark, phone)");
  await shoot(f.page, "publish-dialog-nb-dark-phone");
  await small.getByTestId("publish-schedule").click();
  await small.getByTestId("schedule-date").fill("2030-12-02");
  await small.getByTestId("schedule-time").fill("09:00");
  await small.getByTestId("schedule-weekday").filter({ hasText: "mandag" }).waitFor({ timeout: 5_000 }).catch(() => fail("the date doesn't name its weekday"));
  await check(f.page, f.errors, "publish dialog, schedule (nb, dark, phone)");
  await shoot(f.page, "publish-schedule-nb-dark-phone");
  await small.getByTestId("publish-schedule-confirm").click();
  // A page that was never on the site has nothing in the shared draft to go on from, so its scheduled changeset is shown.
  await f.page.waitForURL(/\/changesets\/[0-9a-f-]{36}/, { timeout: 15_000 });
  const laterCs = f.page.url().match(/changesets\/([0-9a-f-]{36})/)[1];
  const scheduled = await changesetOf(laterCs);
  if (scheduled.state !== "scheduled" || Date.parse(scheduled.publishAt) !== Date.parse("2030-12-02T08:00:00Z")) fail(`the page's changeset is ${scheduled.state} for ${scheduled.publishAt}`);
  await f.page.getByTestId("review-says").waitFor({ timeout: 10_000 });
  if ((await f.page.evaluate(() => sessionStorage.getItem("aronia:working-in"))) !== null) fail("the tab still works in the scheduled changeset, which takes no edits");
  await check(f.page, f.errors, "the page's scheduled changeset (nb, dark, phone)");
  await shoot(f.page, "scheduled-nb-dark-phone");
  await f.page.setViewportSize({ width: 320, height: 640 });
  const sideways = await f.page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  if (sideways > 1) fail(`the scheduled changeset scrolls sideways at 320 px (${sideways}px)`);
  await shoot(f.page, "scheduled-nb-dark-320");
  await f.context.close();
  await asDev("POST", `changesets/${laterCs}/unschedule`, {});
  await asDev("POST", `changesets/${laterCs}/abandon`, {});
  ok("a page was scheduled from the publish dialog on a phone, in Norwegian and dark, and its changeset was shown");

  // 7. Entries that exist only as a shared draft, seen from a changeset: marked in the library and the tree, and added
  // there.
  const picks = (await asOla("POST", "changesets", { title: "Photo picks" })).id;
  const blob = await upload(host, olaToken, "potting-shed.png", orchard(960, 600, 2.2));
  const shed = (await asOla("POST", "entries", { type: "image", locale: "en", target: "shared", fields: { blob: { sha256: blob.sha256, name: "potting-shed.png" }, alt: "The potting shed in the rain" } })).entry.id;
  const tours = await page("garden-tours", "Garden tours", "Book a tour of the gardens.");
  const d = await open({ working: picks });
  await d.page.goto(`${host}/admin/assets`);
  const shedCard = d.page.locator(".asset-card-stack").filter({ hasText: "The potting shed in the rain" });
  await shedCard.getByTestId("shared-only").waitFor({ timeout: 15_000 }).catch(async () => fail(`the library doesn't mark the image only in the shared draft: ${(await d.page.locator("main").innerText()).slice(0, 600)}`));
  await d.page.waitForFunction(() => [...document.querySelectorAll(".asset-card img")].every((img) => img.complete && img.naturalWidth > 0), null, { timeout: 15_000 });
  await check(d.page, d.errors, "library in a changeset with a shared-draft-only image");
  await shoot(d.page, "library-shared-only-en-light-desktop", { fullPage: true });
  await shedCard.getByTestId("add-to-changeset").click();
  await until("the image isn't in the changeset", async () => (await changesetOf(picks)).entries.some((e) => e.id === shed));
  await until("the image is still marked as only in the shared draft", async () => (await shedCard.count()) === 0);
  await d.page.goto(`${host}/admin/content`);
  const row = stageTree(d.page).locator(`[role="row"][data-key="${tours}"]`);
  const home = stageTree(d.page).locator(`[role="row"][data-key="${homeId}"]`);
  await home.waitFor({ timeout: 15_000 });
  await openRow(home);
  await row.getByTestId("shared-only").waitFor({ timeout: 15_000 }).catch(async () => fail(`the tree doesn't mark the page only in the shared draft: ${(await stageTree(d.page).innerText().catch(() => "")).slice(0, 600)}`));
  await check(d.page, d.errors, "tree in a changeset with a shared-draft-only page");
  await shoot(d.page, "tree-shared-only-en-light-desktop", { fullPage: true });
  await row.getByRole("button", { name: "Actions for Garden tours" }).click();
  await d.page.getByRole("menuitem", { name: "Add to request" }).click();
  await until("the page isn't in the changeset", async () => (await changesetOf(picks)).entries.some((e) => e.id === tours));
  await row.getByTestId("shared-only").waitFor({ state: "detached", timeout: 15_000 }).catch(() => fail("the tree still marks the page after it was added"));
  ok("the library and the tree marked entries only in the shared draft, and added them to the changeset");
  await d.context.close();

  // 8. The changeset's page in Norwegian (dark) and at phone width.
  const nb = await open({ lang: "nb", theme: "dark" });
  await nb.page.goto(`${host}/admin/changesets/${picks}`);
  await nb.page.getByTestId("compare-entry-pick").filter({ hasText: "Garden tours" }).first().waitFor({ timeout: 15_000 });
  await nb.page.locator(".bar").getByText("Publiser …").waitFor({ timeout: 15_000 });
  await check(nb.page, nb.errors, "changeset page (nb, dark, desktop)");
  await shoot(nb.page, "changeset-page-nb-dark-desktop", { fullPage: true });
  await nb.context.close();
  const phone = await open({ device: "phone" });
  await phone.page.goto(`${host}/admin/changesets/${picks}`);
  await phone.page.getByTestId("review-open-panel").waitFor({ timeout: 15_000 });
  await check(phone.page, phone.errors, "changeset page (en, light, phone)");
  await shoot(phone.page, "changeset-page-en-light-phone", { fullPage: true });
  await (await reviewPanel(phone.page)).getByTestId("compare-entry-pick").filter({ hasText: "Garden tours" }).first().waitFor({ timeout: 15_000 });
  await check(phone.page, phone.errors, "changeset page with its panel (en, light, phone)");
  await shoot(phone.page, "changeset-panel-en-light-phone");
  const overflow = await phone.page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  if (overflow > 1) fail(`the changeset page scrolls sideways at phone width (${overflow}px)`);
  await phone.context.close();
  await asDev("POST", `changesets/${picks}/abandon`, {});
  ok("the changeset's page in Norwegian and dark, and at phone width without sideways scrolling");
  return written;
}

/**
 * Does something a review offers: its button in the bar, or the item in the bar's "…" menu. Which of them leads follows what
 * the core answers (whether publishing needs an approval, say), so both places are looked in until one has it.
 */
async function reviewAct(page, testId) {
  const button = page.locator(`.bar button[data-testid="${testId}"]:enabled`);
  const item = page.locator(`[role="menuitem"][data-testid="${testId}"]:not([aria-disabled="true"])`);
  const clicked = (target) => target.click({ timeout: 2_000 }).then(() => true, () => false);
  await page.getByTestId("compare").waitFor({ timeout: 20_000 });
  await quiet(page);
  for (const deadline = Date.now() + 15_000; Date.now() < deadline; await page.waitForTimeout(250)) {
    // An answer that arrives now can move the action from the menu to the bar or back, so a click that finds nothing looks again.
    if (await button.count()) {
      if (await clicked(button)) return;
      continue;
    }
    if (!(await page.getByTestId("review-more").count())) continue;
    if (!(await clicked(page.getByTestId("review-more")))) continue;
    if ((await item.waitFor({ timeout: 1_000 }).then(() => true, () => false)) && (await clicked(item))) return;
    await page.keyboard.press("Escape");
  }
  fail(`the review doesn't offer ${testId}; its bar says: ${await page.locator(".bar").innerText().catch(() => "")}`);
}

/** Approve from the bar and its dialog. */
async function pressApprove(page, comment = null) {
  await reviewAct(page, "compare-approve");
  if (comment !== null) await page.getByRole("dialog").getByRole("textbox").fill(comment);
  await page.getByTestId("compare-approve-submit").and(page.locator(":enabled")).click({ timeout: 15_000 });
}

/** The panel of a review in sight: beside the page, or opened over it where it is closed. */
async function reviewPanel(page) {
  await page.getByTestId("compare").waitFor({ timeout: 20_000 });
  if (await page.getByTestId("review-open-panel").isVisible()) await page.getByTestId("review-open-panel").click();
  const panel = page.getByTestId("review-panel");
  await panel.waitFor({ timeout: 10_000 });
  return panel;
}

/**
 * What M15-B's flows share: browsers (a person's language, theme and width; their passkeys where they step up),
 * checks (axe, strict on target size where asked, and CSP), screenshots, waiting on the API, approving through the
 * step-up page and publishing from a changeset's page.
 */
function flowKit({ browser, host, out, asDev, written }) {
  const authenticate = async (context, page, passkeys) => {
    const cdp = await context.newCDPSession(page);
    await cdp.send("WebAuthn.enable", { enableUI: false });
    const { authenticatorId } = await cdp.send("WebAuthn.addVirtualAuthenticator", {
      options: { protocol: "ctap2", ctap2Version: "ctap2_1", transport: "internal", hasResidentKey: true, hasUserVerification: true, isUserVerified: true, automaticPresenceSimulation: true },
    });
    for (const credential of passkeys ?? []) await cdp.send("WebAuthn.addCredential", { authenticatorId, credential });
    // What this browser counted goes back to the caller's copy (the host checks each passkey's signature counter).
    const close = context.close.bind(context);
    context.close = async (...args) => {
      const { credentials } = await cdp.send("WebAuthn.getCredentials", { authenticatorId });
      for (const used of credentials) {
        const kept = passkeys?.find((c) => c.credentialId === used.credentialId);
        if (kept) kept.signCount = used.signCount;
        // One registered in this browser: the caller keeps it, for signing in again elsewhere.
        else passkeys?.push(used);
      }
      return close(...args);
    };
    return { cdp, authenticatorId };
  };
  const open = async ({ lang = "en", theme = "light", device = "desktop", viewport = null, storageState = undefined, passkeys = null, working = null, reducedMotion = "no-preference", touch = false, site = "main" } = {}) => {
    const size = viewport ? { viewport, deviceScaleFactor: 1, ...(touch ? { isMobile: true, hasTouch: true } : {}) } : VIEWPORTS[device];
    const context = await browser.newContext({ ...size, colorScheme: theme, reducedMotion, locale: { nb: "nb-NO", de: "de-DE" }[lang] ?? "en-US", timezoneId: "Europe/Oslo", ...(storageState ? { storageState } : {}) });
    await watch(context, { site });
    if (working) await context.addInitScript((id) => sessionStorage.setItem("aronia:working-in", id), working);
    const page = await context.newPage();
    const keys = passkeys ? await authenticate(context, page, passkeys) : null;
    const errors = [];
    page.on("console", (m) => m.type() === "error" && !m.text().startsWith("Failed to load resource") && !siteCutOff(m, host) && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    return { context, page, errors, keys };
  };
  const check = async (page, errors, label, { strict = false } = {}) => {
    await quiet(page);
    await page.waitForTimeout(250);
    await axeCheck(page, label, { strict });
    await cspCheck(page, label, errors);
  };
  const shoot = async (target, name, options = {}) => {
    const file = join(out, `${name}.png`);
    await target.screenshot({ path: file, ...options });
    written.push(file);
  };
  const until = async (what, test, tries = 80) => {
    for (let i = 0; i < tries; i++) {
      if (await test()) return;
      await new Promise((r) => setTimeout(r, 250));
    }
    fail(typeof what === "function" ? await what() : what);
  };
  const changesetOf = (id) => asDev("GET", `changesets/${id}`);
  const waitState = (id, state, what) => until(`${what}: the changeset isn't ${state}`, async () => (await changesetOf(id)).state === state);
  /** Approves on the changeset's page (`approved` is the page's words for it), through the step-up page when asked. */
  const approve = async (page, id, { approved = "Approved. This request is ready to publish", stepUp = "Confirm with your passkey" } = {}) => {
    await page.reload();
    await pressApprove(page);
    const outcome = await Promise.race([
      page.waitForURL(/\/auth\/step-up/, { timeout: 15_000 }).then(() => "step-up"),
      page.getByText(approved).waitFor({ timeout: 15_000 }).then(() => "approved"),
    ]);
    if (outcome === "step-up") {
      await page.getByRole("button", { name: stepUp }).click();
      await page.waitForURL(new RegExp(`/admin/changesets/${id}`), { timeout: 15_000 });
      await page.getByText(approved).waitFor({ timeout: 15_000 });
    }
    await waitState(id, "approved", "after approving");
  };
  /** Waits until a step-up made before now is older than the host's window, so the next one is asked for. */
  const stepUpLapses = () => new Promise((r) => setTimeout(r, (Number(process.env.E2E_STEP_UP_SECONDS ?? fail("E2E_STEP_UP_SECONDS isn't set")) + 1) * 1000));
  /**
   * Finishes a dialog in People with its `confirm` button. When the host asks for a step-up, the person confirms with their
   * passkey, comes back to the dialog as they left it (`kept` checks what they filled in; nothing is done yet, and the address
   * has lost its nonce) and finishes it there. `asked: true` fails when the host didn't ask.
   */
  const finishInPeople = async (page, dialogId, confirmId, { asked = false, kept = async () => {}, stepUp = "Confirm with your passkey" } = {}) => {
    const dialog = page.getByTestId(dialogId);
    await dialog.getByTestId(confirmId).and(page.locator(":enabled")).click({ timeout: 15_000 });
    const outcome = await Promise.race([
      page.waitForURL(/\/auth\/step-up/, { timeout: 15_000 }).then(() => "step-up"),
      dialog.waitFor({ state: "detached", timeout: 15_000 }).then(() => "done"),
    ]).catch(async () => fail(`${dialogId} neither finished nor asked for a step-up: ${await dialog.innerText().catch(() => "")}`));
    // Leaving for the step-up page takes the dialog away too.
    if (outcome === "done" && !page.url().includes("/auth/step-up")) {
      if (asked) fail(`${dialogId} went through in a session that hadn't stepped up recently`);
      return;
    }
    await page.getByRole("button", { name: stepUp }).click();
    await page.waitForURL(/\/admin\/people/, { timeout: 15_000 });
    await dialog.getByTestId("people-resumed").waitFor({ timeout: 15_000 });
    if (page.url().includes("resume=")) fail(`the resume nonce stayed in the address: ${page.url()}`);
    await kept(dialog);
    await dialog.getByTestId(confirmId).and(page.locator(":enabled")).click({ timeout: 15_000 });
    await dialog.waitFor({ state: "detached", timeout: 15_000 });
  };
  const publish = async (page, id) => {
    await reviewAct(page, "manage-publish");
    const dialog = page.getByTestId("publish-changeset");
    await dialog.getByTestId("publish-confirm").waitFor({ timeout: 15_000 }).catch(async () => fail(`the publish dialog didn't offer Publish: ${await dialog.innerText().catch(() => "")}`));
    await dialog.getByTestId("publish-confirm").click();
    await waitState(id, "published", "after publishing from the page");
  };
  /** The newest email to an address, its headers and body; waits for it. */
  const mailTo = async (mailDir, address) => {
    for (let i = 0; i < 60; i++) {
      for (const file of readdirSync(mailDir).filter((f) => f.endsWith(".eml")).sort().reverse()) {
        const text = readFileSync(join(mailDir, file), "utf8");
        if (new RegExp(`^To:.*${address.replace(/[.@]/g, "\\$&")}`, "im").test(text)) {
          const split = text.indexOf("\r\n\r\n");
          const headers = Object.fromEntries(
            text
              .slice(0, split)
              .split("\r\n")
              .map((line) => [line.slice(0, line.indexOf(":")).toLowerCase(), line.slice(line.indexOf(":") + 1).trim()]),
          );
          return { file, headers, body: text.slice(split + 4) };
        }
      }
      await new Promise((r) => setTimeout(r, 250));
    }
    fail(`no email to ${address} in ${mailDir}`);
  };
  const invitationLink = (mail) => mail.body.match(/https?:\/\/\S+\/auth\/invitation\?token=[A-Za-z0-9_-]+/)?.[0] ?? fail(`no invitation link in the email to ${mail.headers.to}`);
  return { open, check, shoot, until, changesetOf, waitState, approve, publish, stepUpLapses, finishInPeople, mailTo, invitationLink };
}

/**
 * Keyboard only: Tab from the top of a page, `steps` times, checking that each stop shows where focus is (an outline
 * or a ring) and is on screen; returns the stops as `tag "name"` for the caller to look through.
 */
async function tabStops(page, steps, label) {
  const stops = [];
  for (let i = 0; i < steps; i++) {
    await page.keyboard.press("Tab");
    // The frame's ring is drawn a moment after the focus went into its page.
    if (await page.evaluate(() => document.activeElement?.tagName === "IFRAME")) await page.waitForTimeout(100);
    const stop = await page.evaluate(() => {
      const el = document.activeElement;
      if (!el || el === document.body) return null;
      const style = getComputedStyle(el);
      const rect = el.getBoundingClientRect();
      // The preview's frame: its own outline is cut off by the viewport, which draws the ring over it (M15-B2).
      const viewport = el.tagName === "IFRAME" ? el.closest(".preview-viewport") : null;
      // The slug's input sits in a box with the page's place before it; the box draws the ring (M16-C).
      // Find's box does the same.
      const box = el.matches(".slug-input") ? el.closest(".slug-box") : el.matches(".find-field") ? el.closest(".find-box") : null;
      const boxStyle = box ? getComputedStyle(box) : null;
      const ring = boxStyle
        ? boxStyle.outlineStyle !== "none" && parseFloat(boxStyle.outlineWidth) > 0
        : viewport
        ? getComputedStyle(viewport, "::after").borderTopStyle === "solid" && parseFloat(getComputedStyle(viewport, "::after").borderTopWidth) > 0
        : (style.outlineStyle !== "none" && parseFloat(style.outlineWidth) > 0) || (style.boxShadow !== "none" && style.boxShadow !== "") || el.matches(".checkbox *, .radio-card *, .switch-input");
      const name = (el.getAttribute("aria-label") ?? el.textContent ?? el.getAttribute("placeholder") ?? "").trim().replace(/\s+/g, " ").slice(0, 40);
      return { name: `${el.tagName.toLowerCase()} "${name}"`, ring, visible: rect.width > 0 && rect.height > 0 };
    });
    if (stop === null) continue;
    if (!stop.ring) fail(`${label}: focus on ${stop.name} (Tab ${i + 1}) shows no outline or ring`);
    if (!stop.visible) fail(`${label}: focus went to ${stop.name} (Tab ${i + 1}), which isn't on screen`);
    stops.push(stop.name);
  }
  return stops;
}

/** Fails when the page scrolls sideways (content wider than the viewport): WCAG 1.4.10's reflow. */
async function noSidewaysScroll(page, label) {
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  if (overflow > 1) {
    const wide = await page.evaluate(() =>
      [...document.querySelectorAll("main *")]
        .filter((el) => el.getBoundingClientRect().right > document.documentElement.clientWidth + 1)
        .slice(0, 5)
        .map((el) => `${el.tagName.toLowerCase()}.${[...el.classList].join(".")}`),
    );
    fail(`${label} scrolls sideways by ${overflow}px (wider: ${wide.join(", ")})`);
  }
}

/**
 * M15-B: People (the list in both languages and themes and at phone width, an invitation in Norwegian with roles, roles
 * set with configuration's read-only, the core's refusal to take an administrator's own role management, a disable
 * after its dry run and an enable), then the whole way through in Norwegian as the person invited (her invitation, a
 * changeset, a page made in the tree and edited beside the preview, an upload, the diff with the file's details, review
 * requested), approved and published in English; the schedule dialog's zone names; and the accessibility sweep (a
 * keyboard-only pass with focus shown and returned, reflow at 320 px and at 200% zoom, reduced motion, target sizes).
 * Screenshots in artifacts/admin-shots/m15-b/.
 */
export async function m15bFlow({ browser, host, storageState, out, dev, mailDir, passkeys, article, work }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const kit = flowKit({ browser, host, out, asDev, written });
  const { open, check, shoot, until, changesetOf, waitState, approve, publish, stepUpLapses, finishInPeople, mailTo, invitationLink } = kit;
  const user = (id) => asDev("GET", `users/${encodeURIComponent(id)}`);
  const homeId = (await asDev("GET", "entries?type=landingPage&site=main&limit=50")).items.find((i) => i.url === "/")?.id ?? fail("no front page");

  // Someone's page, from the list (or back to it first).
  const openPerson = async (page, id) => {
    const row = page.getByTestId("people-list").locator(`tr[data-user="${id}"]`);
    if ((await row.count()) === 0) await page.getByTestId("breadcrumbs").getByRole("link").first().click();
    await row.getByRole("link").click();
    await page.getByTestId("person-facts").waitFor({ timeout: 15_000 });
  };

  // 1. People in English (light, desktop): Kari (an editor in configuration, signed in through the identity provider
  // as Claude's user) is listed with her configured role.
  const a = await open({ storageState, passkeys });
  await a.page.goto(`${host}/admin/people`);
  await a.page.getByRole("heading", { level: 1, name: "People" }).waitFor({ timeout: 15_000 });
  const list = a.page.getByTestId("people-list");
  const kariRow = list.locator('tr[data-user="kari@example.com"]');
  await kariRow.waitFor({ timeout: 15_000 });
  if (!(await kariRow.innerText()).includes("from configuration")) fail(`Kari's row doesn't say her editor role comes from configuration: ${await kariRow.innerText()}`);
  // M15-B2: she signs in through the provider, named by its configured display name (not its host).
  if (!(await kariRow.innerText()).includes("Example Login")) fail(`Kari's row doesn't name her identity provider by its display name: ${await kariRow.innerText()}`);
  await check(a.page, a.errors, "People (en, light, desktop)", { strict: true });
  await shoot(a.page, "people-en-light-desktop", { fullPage: true });
  ok("People lists who can sign in, with state, roles and where they come from, how they sign in and when they last did");

  // 2. Invite Nora in Norwegian, as an editor: the dialog's language, the email in Norwegian. The host asks Ola to confirm
  // it's her first; she comes back to the form as she filled it in, nothing sent, and sends it herself.
  await a.page.getByTestId("people-invite").click();
  const invite = a.page.getByTestId("invite-dialog");
  await invite.getByRole("textbox", { name: "Email" }).fill("nora@example.com");
  await invite.getByRole("textbox", { name: "Name (optional)" }).fill("Nora Berg");
  await invite.getByRole("button", { name: /Email language/ }).click();
  await a.page.getByRole("option", { name: "Norwegian Bokmål" }).click();
  await invite.locator('.role-choice[data-role="editor"] .checkbox').click();
  await check(a.page, a.errors, "Invite dialog", { strict: true });
  await shoot(a.page, "invite-language-en-light-desktop");
  // Further down, beside the button: that Ola may be asked to confirm it's her.
  await invite.getByTestId("people-step-up").scrollIntoViewIfNeeded();
  await shoot(a.page, "invite-step-up-note-en-light-desktop");
  await stepUpLapses();
  await finishInPeople(a.page, "invite-dialog", "invite-confirm", {
    asked: true,
    kept: async (dialog) => {
      const back = {
        email: await dialog.getByRole("textbox", { name: "Email" }).inputValue(),
        name: await dialog.getByRole("textbox", { name: "Name (optional)" }).inputValue(),
        language: await dialog.getByRole("button", { name: /Email language/ }).innerText(),
        editor: await dialog.locator('.role-choice[data-role="editor"] input[type="checkbox"]').isChecked(),
      };
      if (back.email !== "nora@example.com" || back.name !== "Nora Berg" || !back.language.includes("Norwegian Bokmål") || !back.editor) fail(`the invitation didn't come back as it was filled in: ${JSON.stringify(back)}`);
      if ((await asDev("GET", "users?q=nora@example.com")).items.length !== 0) fail("Nora was invited before Ola finished the form");
      await check(a.page, a.errors, "Invite dialog after confirming it's you", { strict: true });
      await shoot(a.page, "invite-resumed-en-light-desktop");
    },
  });
  await a.page.getByTestId("document-said").filter({ hasText: "nora@example.com" }).waitFor({ timeout: 15_000 });
  await shoot(a.page, "invited-en-light-desktop", { fullPage: true });
  const nora = await user("nora@example.com");
  if (nora.state !== "invited" || !nora.roles.some((r) => r.role === "editor" && r.source === "assigned") || nora.preferences?.language !== "nb") fail(`Nora isn't an invited editor with Norwegian: ${JSON.stringify(nora)}`);
  const noraMail = await mailTo(mailDir, "nora@example.com");
  if (noraMail.headers["content-language"] !== "nb") fail(`Nora's invitation isn't in Norwegian (${noraMail.headers["content-language"]})`);
  ok("Nora is invited as an editor in Norwegian, after Ola confirmed it's her and finished the form she came back to: her email is in Norwegian");

  // 3. Kari's roles: configuration's editor read-only beside the roles stored here; Author added.
  await openPerson(a.page, "kari@example.com");
  await check(a.page, a.errors, "A person's page (en, light, desktop)", { strict: true });
  await shoot(a.page, "person-en-light-desktop", { fullPage: true });
  await a.page.getByTestId("person-roles").click();
  const roles = a.page.getByTestId("roles-dialog");
  await roles.getByTestId("roles-fixed").filter({ hasText: "Editor (from configuration)" }).waitFor({ timeout: 10_000 });
  await roles.locator('.role-choice[data-role="editor"] [data-testid="role-held"]').waitFor({ timeout: 10_000 });
  // M15-B2: configuration's role is checked and read-only, never an empty box beside "from configuration".
  const configured = roles.locator('.role-choice[data-role="editor"] input[type="checkbox"]');
  if (!(await configured.isChecked()) || !(await configured.isDisabled())) fail("Kari's editor role from configuration isn't checked and read-only in Set roles");
  await roles.locator('.role-choice[data-role="author"] .checkbox').click();
  await check(a.page, a.errors, "Set roles with a configuration grant", { strict: true });
  await shoot(a.page, "set-roles-configuration-en-light-desktop");
  await finishInPeople(a.page, "roles-dialog", "roles-save", {
    kept: async (dialog) => {
      if (!(await dialog.locator('.role-choice[data-role="author"] input[type="checkbox"]').isChecked())) fail("Kari's roles didn't come back as they were chosen");
    },
  });
  await a.page.getByTestId("document-said").filter({ hasText: /Saved roles for/ }).waitFor({ timeout: 15_000 });
  const kari = await user("kari@example.com");
  if (!kari.roles.some((r) => r.role === "author" && r.source === "assigned") || !kari.roles.some((r) => r.role === "editor" && r.source === "configuration")) fail(`Kari's roles: ${JSON.stringify(kari.roles)}`);
  ok("Kari's roles: Author stored here, her editor role from configuration kept and shown read-only");

  // 4. Ola can't take roles.manage away from herself: the core refuses, the dialog shows it.
  await openPerson(a.page, "ola@example.com");
  await a.page.getByTestId("person-roles").click();
  await roles.locator('.role-choice[data-role="admin"] .checkbox').click();
  await roles.getByTestId("roles-save").click();
  await roles.getByText("You can't do that to your own account").waitFor({ timeout: 15_000 }).catch(async () => fail(`removing Ola's own administrator role wasn't refused: ${await roles.innerText()}`));
  // The admin's own words for it, not the core's English naming the permission.
  if ((await roles.innerText()).includes("roles.manage")) fail(`the own-role refusal names the permission instead of saying what it means: ${await roles.innerText()}`);
  await check(a.page, a.errors, "Own administrator role refused", { strict: true });
  await shoot(a.page, "refusal-own-admin-en-light-desktop");
  await roles.getByRole("button", { name: "Cancel" }).click();
  if (!(await user("ola@example.com")).roles.some((r) => r.role === "admin")) fail("Ola lost her administrator role");
  ok("taking her own role management away is refused by the core, and the dialog says so");

  // 5. Disable Kari after the dry run's count of what it revokes; enable her again.
  await openPerson(a.page, "kari@example.com");
  await a.page.getByTestId("person-disable").click();
  const disable = a.page.getByTestId("disable-dialog");
  await disable.getByTestId("disable-revokes").waitFor({ timeout: 15_000 });
  await check(a.page, a.errors, "Disable confirmation", { strict: true });
  await shoot(a.page, "disable-confirm-en-light-desktop");
  await disable.getByTestId("disable-confirm").click();
  await until("Kari isn't disabled", async () => (await user("kari@example.com")).state === "disabled");
  await a.page.getByTestId("person-enable").click();
  await stepUpLapses();
  await finishInPeople(a.page, "enable-dialog", "enable-confirm", {
    asked: true,
    kept: async () => {
      if ((await user("kari@example.com")).state !== "disabled") fail("Kari was enabled before Ola finished it");
      await a.page.emulateMedia({ colorScheme: "dark" });
      await check(a.page, a.errors, "Enable after confirming it's you (dark)", { strict: true });
      await shoot(a.page, "enable-resumed-en-dark-desktop");
      await a.page.emulateMedia({ colorScheme: "light" });
    },
  });
  await until("Kari is still disabled", async () => (await user("kari@example.com")).state !== "disabled");
  await a.page.getByTestId("breadcrumbs").getByRole("link", { name: "People" }).click();
  await a.page.getByTestId("people-search").fill("nora");
  await until("searching for nora doesn't narrow the list", async () => (await list.locator("tbody tr").count()) === 1);
  if (!a.page.url().endsWith("/admin/people?q=nora")) fail(`the search isn't in the address: ${a.page.url()}`);
  ok("Kari disabled at once after the dry run said what it revokes, then enabled after a step-up; the search narrows the list");
  await a.context.close();

  // 6. People in Norwegian (dark) and at phone width.
  const nbDark = await open({ storageState, lang: "nb", theme: "dark", passkeys });
  await nbDark.page.goto(`${host}/admin/people`);
  await nbDark.page.getByRole("heading", { level: 1, name: "Personer" }).waitFor({ timeout: 15_000 });
  await nbDark.page.getByTestId("people-list").getByText("Nora Berg").waitFor({ timeout: 15_000 });
  await check(nbDark.page, nbDark.errors, "People (nb, dark, desktop)", { strict: true });
  await shoot(nbDark.page, "people-nb-dark-desktop", { fullPage: true });
  // Nora's roles changed in Norwegian, through the step-up page and back, and then cancelled: nothing was saved.
  await stepUpLapses();
  await openPerson(nbDark.page, "nora@example.com");
  await check(nbDark.page, nbDark.errors, "A person's page (nb, dark)", { strict: true });
  await shoot(nbDark.page, "person-nb-dark-desktop", { fullPage: true });
  await nbDark.page.getByRole("button", { name: "Rediger roller …" }).click();
  const nbRoles = nbDark.page.getByTestId("roles-dialog");
  await nbRoles.locator('.role-choice[data-role="author"] .checkbox').click();
  await nbRoles.getByTestId("roles-save").click();
  await nbDark.page.waitForURL(/\/auth\/step-up/, { timeout: 15_000 });
  await nbDark.page.getByRole("button", { name: "Bekreft med passnøkkelen din" }).click();
  await nbRoles.getByTestId("people-resumed").filter({ hasText: "Ikke fullført ennå" }).waitFor({ timeout: 15_000 });
  if (!(await nbRoles.locator('.role-choice[data-role="author"] input[type="checkbox"]').isChecked())) fail("Nora's roles didn't come back as they were chosen (nb)");
  await check(nbDark.page, nbDark.errors, "Set roles after confirming it's you (nb, dark)", { strict: true });
  await shoot(nbDark.page, "set-roles-resumed-nb-dark-desktop");
  await nbRoles.getByRole("button", { name: "Avbryt" }).click();
  await nbRoles.waitFor({ state: "detached", timeout: 10_000 });
  if ((await user("nora@example.com")).roles.some((r) => r.role === "author")) fail("Nora's roles were saved though Ola cancelled");
  await nbDark.context.close();
  const phone = await open({ storageState, device: "phone" });
  await phone.page.goto(`${host}/admin/people`);
  await phone.page.getByTestId("people-list").getByText("Nora Berg").waitFor({ timeout: 15_000 });
  await check(phone.page, phone.errors, "People (en, light, phone)", { strict: true });
  await noSidewaysScroll(phone.page, "People at phone width");
  await shoot(phone.page, "people-en-light-phone", { fullPage: true });
  await phone.context.close();
  ok("People in Norwegian and dark, and at phone width without sideways scrolling");

  // 7. Nora, the whole way in Norwegian (her invitation's language, in an English browser): passkey from the
  // invitation, a changeset, a page made in the tree, edited beside the preview, an upload, review requested.
  const noraPasskeys = [];
  const n = await open({ passkeys: noraPasskeys });
  await n.page.goto(invitationLink(noraMail));
  await n.page.getByRole("button", { name: "Registrer en passnøkkel" }).click();
  await n.page.waitForURL(/\/auth\/done/, { timeout: 15_000 });
  await n.page.goto(`${host}/admin/`);
  await n.page.getByTestId("entry-editor").waitFor({ timeout: 15_000 });
  await n.page.getByTestId("today").waitFor({ timeout: 15_000 });
  if ((await n.page.evaluate(() => document.documentElement.lang)) !== "nb") fail("Nora's admin isn't in Norwegian");
  await check(n.page, n.errors, "Nora's first page and Today (nb)", { strict: true });
  await shoot(n.page, "nora-home-nb-light-desktop", { fullPage: true });
  await n.page.goto(`${host}/admin/changesets`);
  await n.page.getByTestId("new-changeset-button").click();
  const create = n.page.getByTestId("new-changeset");
  await create.getByRole("textbox", { name: "Tittel" }).fill("Hageprat i april");
  await create.getByRole("textbox", { name: "Beskrivelse (valgfri)" }).fill("En ny side og et bilde til vårens hageprat.");
  await create.getByRole("button", { name: "Opprett og bytt" }).click();
  await n.page.waitForURL(/\/admin\/changesets\/[0-9a-f-]{36}/, { timeout: 15_000 });
  const talk = n.page.url().match(/changesets\/([0-9a-f-]{36})/)[1];
  await framed(n.page, talk).waitFor({ timeout: 15_000 });
  await n.page.goto(`${host}/admin/content`);
  const homeRow = stageTree(n.page).locator(`[role="row"][data-key="${homeId}"]`);
  await homeRow.waitFor({ timeout: 15_000 });
  await homeRow.getByRole("button", { name: /^Handlinger for / }).click();
  await n.page.getByRole("menuitem", { name: "Ny underside …" }).click();
  const types = n.page.getByTestId("new-entry-types");
  await types.waitFor({ timeout: 10_000 });
  await types.locator("button[type=submit]").click();
  const step = n.page.getByTestId("create-step");
  await step.getByRole("textbox").first().fill("Hageprat i april");
  await step.locator("button[type=submit]").click();
  await n.page.waitForURL(/\/admin\/entries\/[0-9a-f-]+/, { timeout: 15_000 });
  const talkPage = new URL(n.page.url()).pathname.split("/").pop();
  await until("Nora's page isn't in her changeset", async () => (await changesetOf(talk)).entries.some((e) => e.id === talkPage));
  await openDrawer(n.page);
  const summary = n.page.locator('[data-path="summary"] textarea, [data-path="summary"] input').first();
  await summary.fill("Vi snakker om beskjæring, frø og vårløk. Ta med spørsmål!");
  await n.page.locator('[data-testid="save-state"][data-state="saved"]').waitFor({ timeout: 15_000 });
  await n.page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(async () => {
    await n.page.screenshot({ path: join(out, "nora-preview-failed.png") }).catch(() => {});
    const pane = await n.page.getByTestId("preview-pane").innerText().catch(() => "(no pane)");
    const src = await n.page.getByTestId("preview-frame").getAttribute("src", { timeout: 1000 }).catch(() => null);
    const layout = await n.page.getByTestId("entry-editor").getAttribute("data-stage", { timeout: 1000 }).catch(() => null);
    fail(`the preview didn't load beside Nora's page (layout ${layout}, frame ${src?.replace(/arp_[^&]+/, "arp_…")}): ${pane.slice(0, 400)}`);
  });
  await n.page
    .frameLocator('[data-testid="preview-frame"]')
    .getByText("Vi snakker om beskjæring")
    .first()
    .waitFor({ timeout: 30_000 })
    .catch(() => fail("the preview doesn't show Nora's summary after autosave"));
  await check(n.page, n.errors, "Nora's editor with the preview (nb)", { strict: true });
  await shoot(n.page, "nora-editor-preview-nb-light-desktop");
  await n.page.goto(`${host}/admin/assets`);
  await n.page.getByTestId("asset-file-input").setInputFiles({ name: "tulipaner.png", mimeType: "image/png", buffer: orchard(800, 500, 0.4) });
  await until("Nora's upload isn't in her changeset", async () => (await changesetOf(talk)).entries.some((e) => e.type === "image"));
  await n.page.goto(`${host}/admin/changesets/${talk}`);
  // The file is an entry of its own, without a page: its details are the text on the stage.
  await n.page.locator(`[data-testid="compare-entry"]:not([data-entry="${talkPage}"]) [data-testid="compare-entry-pick"]`).click({ timeout: 15_000 });
  const main = n.page.locator("main");
  await main.getByText("Filnavn").first().waitFor({ timeout: 15_000 }).catch(async () => fail(`the diff doesn't show the file's details in Norwegian: ${(await main.innerText()).slice(0, 800)}`));
  if (!(await main.innerText()).includes("tulipaner.png")) fail("the diff doesn't name the uploaded file");
  await check(n.page, n.errors, "Nora's changeset with a file (nb)", { strict: true });
  await shoot(n.page, "changeset-diff-file-nb-light-desktop", { fullPage: true });
  await reviewAct(n.page, "manage-request-review");
  await n.page.getByTestId("request-review").getByTestId("request-review-confirm").click();
  await waitState(talk, "in_review", "after Nora asked for review");
  await n.context.close();
  // Nora's passkey, for the four-eyes pass (she approves there).
  writeFileSync(join(work, "nora-passkeys.json"), JSON.stringify(noraPasskeys));
  ok("Nora, in Norwegian: invitation, a changeset, a page made in the tree and edited beside the preview, an upload whose diff shows the file's details, review requested");

  // 8. Ola reviews in English: the page after the clean-ups (one card per entry, the fingerprint in words), approves
  // with a step-up and publishes.
  const o = await open({ storageState, passkeys });
  await o.page.goto(`${host}/admin/changesets/${talk}`);
  await o.page.getByTestId("compare-entry-pick").filter({ hasText: "Hageprat i april" }).first().waitFor({ timeout: 15_000 });
  await check(o.page, o.errors, "changeset page after the clean-ups (en)", { strict: true });
  await shoot(o.page, "changeset-page-en-light-desktop", { fullPage: true });
  await o.page.getByTestId("content-hash").locator("summary").click();
  await o.page.getByTestId("content-hash").getByRole("button", { name: "Copy full fingerprint" }).waitFor({ timeout: 5_000 });
  await shoot(o.page.getByTestId("review-panel"), "changeset-fingerprint-en-light-desktop");
  await approve(o.page, talk);
  await publish(o.page, talk);
  const live = await (await fetch(`${host}/api/query/v1/sites/main/resolve?path=/hageprat-i-april`)).json();
  if (live.entry?.fields?.heading !== "Hageprat i april") fail(`Nora's page isn't live: ${JSON.stringify(live.entry?.fields?.heading ?? live)}`);
  await o.context.close();
  ok("Ola approved Nora's changeset after a step-up and published it; her page is live");

  // 9. The schedule dialog names zones by place and offset.
  const autumn = (await asDev("POST", "changesets", { title: "Autumn bulbs" })).id;
  const s = await open({ storageState });
  await s.page.goto(`${host}/admin/changesets/${autumn}`);
  await reviewAct(s.page, "manage-schedule");
  const schedule = s.page.getByTestId("schedule-dialog");
  const zone = schedule.getByTestId("schedule-zone");
  const optionText = await zone.locator('option[value="America/New_York"]').textContent();
  if (!/^New York \(GMT-[45]\)$/.test(optionText ?? "")) fail(`the zone option reads "${optionText}"`);
  await zone.selectOption("America/New_York");
  await schedule.getByTestId("schedule-when-own").waitFor({ timeout: 10_000 });
  const when = await schedule.getByTestId("schedule-when").innerText();
  if (!/In New York \(GMT-[45]\)/.test(when) || !/In your time zone \(Oslo \(GMT\+[12]\)\)/.test(when)) fail(`the schedule dialog says: ${when}`);
  await check(s.page, s.errors, "schedule zone names", { strict: true });
  await shoot(s.page, "schedule-zone-names-en-light-desktop");
  await s.context.close();
  await asDev("POST", `changesets/${autumn}/abandon`, {});
  ok("the schedule dialog names zones by place and offset (New York (GMT-5)), the IANA names kept as values");

  // 10. Keyboard only: the skip link, the sections, People's Invite dialog (focus in, Escape, focus back), the tree,
  // the editor's fields and a changeset's page, each Tab stop showing where focus is.
  const k = await open({ storageState });
  await k.page.goto(`${host}/admin/settings`);
  await k.page.getByRole("heading", { level: 1 }).waitFor({ timeout: 15_000 });
  await k.page.keyboard.press("Tab");
  if (!(await k.page.evaluate(() => document.activeElement?.classList.contains("skip-link")))) fail("the first Tab doesn't reach the skip link");
  await shoot(k.page, "keyboard-skip-link-en-light-desktop");
  await k.page.keyboard.press("Enter");
  if ((await k.page.evaluate(() => document.activeElement?.id)) !== "main") fail("the skip link doesn't move focus to the page");
  await k.page.goto(`${host}/admin/settings`);
  await k.page.getByRole("heading", { level: 1 }).waitFor({ timeout: 15_000 });
  // The sections the person's access adds come once it is read: tabbing before that would pass them by.
  await k.page.getByRole("link", { name: "People", exact: true }).waitFor({ timeout: 15_000 });
  const homeStops = await tabStops(k.page, 40, "Settings");
  if (!homeStops.some((x) => x.includes('"People"'))) fail(`Tab didn't reach People at the panel's foot: ${homeStops.join(" → ")}`);
  for (let i = 0; i < 50 && !(await k.page.evaluate(() => document.activeElement?.textContent?.trim() === "People")); i++) await k.page.keyboard.press("Shift+Tab");
  await k.page.keyboard.press("Enter");
  await k.page.waitForURL(/\/admin\/people/, { timeout: 15_000 });
  await k.page.getByTestId("people-list").waitFor({ timeout: 15_000 });
  await until("focus didn't go to People's heading", async () => (await k.page.evaluate(() => document.activeElement?.tagName)) === "H1");
  // Past the list, to the bar at the page's end.
  for (let i = 0; i < 40 && !(await k.page.evaluate(() => document.activeElement?.getAttribute("data-testid") === "people-invite")); i++) await k.page.keyboard.press("Tab");
  if (!(await k.page.evaluate(() => document.activeElement?.getAttribute("data-testid") === "people-invite"))) fail("Tab from People's heading doesn't reach Invite…");
  await shoot(k.page, "keyboard-focus-people-en-light-desktop");
  await k.page.keyboard.press("Enter");
  await k.page.getByTestId("invite-dialog").waitFor({ timeout: 10_000 });
  if (!(await k.page.evaluate(() => document.querySelector('[data-testid="invite-dialog"]')?.contains(document.activeElement)))) fail("focus isn't in the Invite dialog when it opens");
  await tabStops(k.page, 8, "Invite dialog");
  if (!(await k.page.evaluate(() => document.querySelector('[data-testid="invite-dialog"]')?.contains(document.activeElement)))) fail("Tab leaves the Invite dialog");
  await k.page.keyboard.press("Escape");
  await k.page.getByTestId("invite-dialog").waitFor({ state: "detached", timeout: 10_000 });
  await until("closing the Invite dialog doesn't return focus to Invite…", () => k.page.evaluate(() => document.activeElement?.getAttribute("data-testid") === "people-invite"), 20).catch(async (e) => {
    console.error(`  focus after Escape: ${await k.page.evaluate(() => document.activeElement?.outerHTML.slice(0, 200) ?? "none")}`);
    throw e;
  });
  await k.page.goto(`${host}/admin/content`);
  await stageTree(k.page).waitFor({ timeout: 15_000 });
  await tabStops(k.page, 16, "Content tree");
  for (let i = 0; i < 60 && !(await k.page.evaluate(() => document.activeElement?.getAttribute("role") === "row" && document.activeElement.closest('[data-testid="content-tree"]') !== null)); i++) await k.page.keyboard.press("Tab");
  if ((await k.page.evaluate(() => document.activeElement?.getAttribute("role"))) !== "row") fail("Tab doesn't reach the tree's rows");
  await k.page.keyboard.press("ArrowDown");
  await shoot(k.page, "keyboard-focus-tree-en-light-desktop");
  await k.page.goto(`${host}/admin/entries/${article}?locale=en&mode=edit`);
  await formReady(k.page);
  await tabStops(k.page, 24, "Entry editor");
  await k.page.locator('[data-path="heading"] input').focus();
  await k.page.keyboard.press("Tab");
  await shoot(k.page, "keyboard-focus-editor-en-light-desktop");
  // The preview's frame is a Tab stop: the ring is drawn on its viewport, over the frame (2.4.7).
  const frame = k.page.getByTestId("preview-frame");
  await frame.waitFor({ timeout: 15_000 }).catch(() => fail("the editor's preview frame didn't show for the keyboard pass"));
  await frame.focus();
  const ringed = await k.page.evaluate(() => {
    const viewport = document.querySelector(".preview-viewport");
    return viewport ? getComputedStyle(viewport, "::after").borderTopStyle : "none";
  });
  if (ringed !== "solid") fail(`the focused preview frame shows no ring (${ringed})`);
  await shoot(k.page, "keyboard-focus-preview-en-light-desktop");
  await k.page.goto(`${host}/admin/changesets/${talk}`);
  await k.page.getByTestId("compare-rail").waitFor({ timeout: 15_000 });
  await tabStops(k.page, 20, "Changeset page");
  await check(k.page, k.errors, "changeset page after the keyboard pass", { strict: true });
  await k.context.close();
  ok("keyboard only: skip link, sections, People's Invite dialog (focus in, kept in, returned), the tree, the editor and a changeset page; every stop shows its focus");

  // 11. Reflow at 320 px (400% zoom of a 1280 px window) and at 640 px (200%): no sideways scrolling, nothing cut off.
  for (const [width, label] of [
    [320, "320"],
    [640, "640"],
  ]) {
    const r = await open({ storageState, viewport: { width, height: 800 } });
    const visit = async (path, ready, name) => {
      await r.page.goto(`${host}${path}`);
      await ready(r.page);
      await quiet(r.page);
      await noSidewaysScroll(r.page, `${name} at ${width} px`);
      if (width === 320) {
        await check(r.page, r.errors, `${name} at 320 px`, { strict: true });
        await shoot(r.page, `reflow-320-${name}`, { fullPage: true });
      }
    };
    await visit(`/admin/entries/${article}?locale=en&mode=edit`, formReady, "editor");
    await visit("/admin/content", (p) => stageTree(p).locator('[role="row"]').first().waitFor({ timeout: 15_000 }), "tree");
    await visit("/admin/people", (p) => p.getByTestId("people-list").waitFor({ timeout: 15_000 }), "people");
    await visit("/admin/people/kari%40example.com", (p) => p.getByTestId("person-facts").waitFor({ timeout: 15_000 }), "person");
    await visit(`/admin/changesets/${talk}`, (p) => p.getByTestId("review-open-panel").waitFor({ timeout: 15_000 }), "changeset");
    await r.context.close();
    ok(`the editor, the tree, People and a changeset page reflow at ${label} px without sideways scrolling`);
  }

  // A phone widens the whole page to the widest line and centres dialogs on that: with a long line of code in the changes the
  // changeset's page keeps the phone's width, and Publish… opens in sight.
  const coded = (await asDev("POST", "changesets", { title: "A long command" })).id;
  await asDev("PATCH", `entries/${article}`, { locale: "en", changeset: coded, set: { body: { $markdown: `Run this:\n\n\`\`\`sh\n${"aronia entries list --type article ".repeat(12)}\n\`\`\`\n` } } });
  const handset = await open({ storageState, device: "phone" });
  await handset.page.goto(`${host}/admin/changesets/${coded}`);
  await handset.page.locator(".rich-diff pre").first().waitFor({ timeout: 15_000 });
  await noSidewaysScroll(handset.page, "a changeset with a long line of code on a phone");
  await reviewAct(handset.page, "manage-publish");
  await handset.page.getByTestId("publish-changeset").waitFor({ timeout: 15_000 });
  const box = await handset.page.getByTestId("publish-changeset").boundingBox();
  if (!box || box.x < 0 || box.y < 0 || box.x + box.width > 390 || box.y > 844) fail(`Publish… opens outside a phone's screen: ${JSON.stringify(box)}`);
  await shoot(handset.page, "publish-phone-en-light");
  await handset.context.close();
  await asDev("POST", `changesets/${coded}/abandon`, {});
  ok("a changeset with a long line of code keeps a phone's width, and its publish dialog opens in sight");

  // 12. Reduced motion: transitions and animations stop.
  const m = await open({ storageState, reducedMotion: "reduce" });
  await m.page.goto(`${host}/admin/people`);
  await m.page.getByTestId("people-invite").waitFor({ timeout: 15_000 });
  const motion = await m.page.evaluate(() => {
    const button = getComputedStyle(document.querySelector('[data-testid="people-invite"]'));
    return { transition: button.transitionDuration, animation: getComputedStyle(document.body).animationDuration };
  });
  if (motion.transition.split(",").some((d) => parseFloat(d) > 0.01)) fail(`a button still transitions with reduced motion: ${JSON.stringify(motion)}`);
  await m.context.close();
  ok("with reduced motion asked for, buttons don't transition");
  return written;
}

/**
 * M15-B: four-eyes (Aronia:Approvals:FourEyes, after the host's restart): Ola can't approve a changeset she wrote; Nora,
 * signed in with her passkey (in Norwegian), approves it and Ola publishes; an agent's changeset is approved by Ola (who
 * didn't write it) after a step-up and published. Screenshots in artifacts/admin-shots/m15-b/.
 */
export async function fourEyesFlow({ browser, host, storageState, out, dev, passkeys, noraPasskeys }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const kit = flowKit({ browser, host, out, asDev, written });
  const { open, check, shoot, until, changesetOf, approve, publish } = kit;
  const o = await open({ storageState, passkeys });
  await o.page.goto(`${host}/admin/`);
  const asOla = caller(host, await sessionToken(o.page));
  const homeId = (await asDev("GET", "entries?type=landingPage&site=main&limit=50")).items.find((i) => i.url === "/")?.id ?? fail("no front page");

  // 1. Ola writes a changeset and asks for review: she can't approve it herself.
  const summer = (await asOla("POST", "changesets", { title: "Summer opening hours" })).id;
  const hours = (await asOla("POST", "entries", { type: "landingPage", site: "main", parent: homeId, locale: "en", target: "shared", fields: { slug: "summer-hours", heading: "Summer opening hours", summary: "Open until 21 in June and July." } })).entry.id;
  await asOla("POST", `changesets/${summer}/entries`, { entry: hours, move: true });
  // Before she asks and while it waits she is told who can approve it: Nora, by name, and not herself, who wrote it.
  const names = async (at, what) => {
    const said = await at.filter({ hasText: "Nora Berg" }).waitFor({ timeout: 15_000 }).then(() => at.innerText(), async () => fail(`${what} doesn't name Nora: ${await at.innerText().catch(() => "it isn't there")}`));
    if (/@|\byou can approve|or you\b/.test(said)) fail(`${what} says more than who else can approve: ${said}`);
  };
  await o.page.goto(`${host}/admin/changesets/${summer}`);
  await reviewAct(o.page, "manage-request-review");
  await names(o.page.getByRole("dialog").getByTestId("approvers"), "the dialog for asking");
  await check(o.page, o.errors, "four-eyes: asking, with who can approve", { strict: true });
  await shoot(o.page, "four-eyes-who-can-approve-en-light-desktop");
  await o.page.getByTestId("request-review-confirm").click();
  await until("Ola's changeset isn't in review", async () => (await changesetOf(summer)).state === "in_review");
  await o.page.goto(`${host}/admin/entries/${hours}?locale=en&changeset=${summer}&mode=edit`);
  await names(o.page.getByTestId("approval-note"), "the note on the page");
  await check(o.page, o.errors, "four-eyes: waiting, with who can approve", { strict: true });
  await shoot(o.page, "four-eyes-waiting-for-nora-en-light-desktop");
  ok("four-eyes: asking for approval and the page that waits name Nora, who can approve it, and not Ola, who wrote it");
  if (!(await changesetOf(summer)).review.authors?.some((x) => x.id === "ola@example.com")) fail("Ola isn't an author of her changeset");
  await o.page.goto(`${host}/admin/changesets/${summer}`);
  await names(o.page.getByTestId("bar"), "the bar of the author's review");
  await o.page.getByTestId("review-more").click();
  await o.page.getByRole("menu").getByRole("menuitem").first().waitFor({ timeout: 10_000 });
  if (await o.page.getByTestId("compare-approve").count()) fail("the author is offered Approve under four-eyes");
  await o.page.keyboard.press("Escape");
  await check(o.page, o.errors, "four-eyes: the author can't approve", { strict: true });
  await shoot(o.page, "four-eyes-author-waits-en-light-desktop", { fullPage: true });
  ok("four-eyes: Ola isn't offered to approve the changeset she wrote; the bar names who can");

  // 2. Nora (an editor who didn't write it) signs in with her passkey and approves it; Ola publishes.
  const n = await open({ passkeys: noraPasskeys });
  await n.page.goto(`${host}/auth/signin?return=${encodeURIComponent(`/admin/changesets/${summer}`)}`);
  await n.page.locator("#passkey button[type=submit]").click();
  await n.page.waitForURL(new RegExp(`/admin/changesets/${summer}`), { timeout: 15_000 });
  await n.page.getByRole("heading", { level: 1, name: "Summer opening hours" }).waitFor({ timeout: 15_000 });
  // Her admin is in Norwegian: the page's words for approving.
  await approve(n.page, summer, { approved: /Godkjent\. Forespørselen er klar til publisering/, stepUp: "Bekreft med passnøkkelen din" });
  await check(n.page, n.errors, "four-eyes: Nora approved (nb)", { strict: true });
  await shoot(n.page, "four-eyes-nora-approved-nb-light-desktop", { fullPage: true });
  await n.context.close();
  await o.page.goto(`${host}/admin/changesets/${summer}`);
  await publish(o.page, summer);
  const live = await (await fetch(`${host}/api/query/v1/sites/main/resolve?path=/summer-hours`)).json();
  if (live.entry?.fields?.heading !== "Summer opening hours") fail(`the summer hours aren't live: ${JSON.stringify(live.entry?.fields ?? live)}`);
  ok("four-eyes: Nora (who didn't write it) approved after signing in with her passkey; Ola published it");

  // 3. An agent's changeset: Ola didn't write it, so her approval counts; published.
  const agent = await asDev("POST", "tokens", { kind: "service", name: "Proofreader", client: "Proofreader", agent: true, roles: ["editor"], scopes: ["content:read", "content:write"] });
  const asAgent = caller(host, agent.secret);
  const edit = await asAgent("PATCH", `entries/${hours}`, { locale: "en", set: { summary: "Open until 21 in June, July and August." } });
  const agentCs = edit.target?.changeset?.id ?? fail(`the agent's edit didn't go to its changeset: ${JSON.stringify(edit.target)}`);
  await asAgent("POST", `changesets/${agentCs}/request-review`, { comment: "August too." });
  await o.page.goto(`${host}/admin/changesets/${agentCs}`);
  await o.page.getByRole("heading", { level: 1, name: /Proofreader/ }).waitFor({ timeout: 15_000 });
  await approve(o.page, agentCs);
  await publish(o.page, agentCs);
  await until("the agent's edit isn't live", async () => ((await (await fetch(`${host}/api/query/v1/sites/main/resolve?path=/summer-hours`)).json()).entry?.fields?.summary ?? "").includes("August"));
  await check(o.page, o.errors, "four-eyes: the agent's changeset published", { strict: true });
  await shoot(o.page, "four-eyes-agent-published-en-light-desktop", { fullPage: true });
  await o.context.close();
  ok("four-eyes: the agent's changeset was approved by Ola, who didn't write it, and published");
  return written;
}

/**
 * M18-C: the System section. A receiver on loopback; a webhook made in the form with only entry events, its documents
 * filtered by where and narrowed by select (checked by the dry run: an unknown field is refused under the filter); an
 * article published, delivered with its document, redelivered from the deliveries list; a job with input (refused, then
 * run and its result shown); a destructive job after stepping up and coming back; a parked event of the demonstration
 * handler replayed; Norwegian and dark, phone width with reflow, a keyboard pass. Screenshots in
 * artifacts/admin-shots/m18-c/. The host runs the sample's demonstration reactions (Example__Reactions__Enabled) and its
 * handler fails while `flag` exists.
 */
export async function m18cFlow({ browser, host, storageState, out, dev, passkeys, flag }) {
  mkdirSync(out, { recursive: true });
  rmSync(flag, { force: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open, check, shoot, until } = flowKit({ browser, host, out, asDev, written });
  // The receiver: every request kept, answered 200.
  const received = [];
  const receiver = createServer((req, res) => {
    let body = "";
    req.on("data", (c) => (body += c));
    req.on("end", () => {
      received.push({ headers: req.headers, body: body ? JSON.parse(body) : null });
      res.writeHead(200, { "Content-Type": "application/json" }).end('{"ok":true}');
    });
  });
  await new Promise((r) => receiver.listen(0, "127.0.0.1", r));
  const hookUrl = `http://127.0.0.1:${receiver.address().port}/hooks/aronia`;
  try {
    // 1. System from the panel's foot: the first tab is Webhooks.
    const a = await open({ storageState, passkeys });
    await a.page.goto(`${host}/admin/`);
    await a.page.getByRole("link", { name: "System" }).first().click();
    await a.page.waitForURL(/\/admin\/system\/webhooks$/, { timeout: 15_000 });
    await a.page.getByRole("heading", { level: 1, name: "Webhooks" }).waitFor({ timeout: 15_000 });
    const tabs = a.page.getByRole("navigation", { name: "System sections" });
    if ((await tabs.getByRole("link").allInnerTexts()).map((t) => t.trim()).join("|") !== "Webhooks|Jobs|Event handlers|Events|Sites") fail(`the System tabs: ${await tabs.innerText()}`);
    ok("System opens from the panel on its first tab, with a tab for each permission, and Sites");

    // 2. A webhook made in the form: entry events only offer the document; the dry run refuses an unknown field.
    await a.page.getByTestId("webhook-new").click();
    const form = a.page.getByTestId("webhook-dialog");
    // A checkbox is its label (the input is drawn over by its box).
    const tick = (name) => form.locator(".checkbox", { hasText: name }).first().click();
    await form.getByRole("textbox", { name: "Name" }).fill("search-index");
    await form.getByRole("textbox", { name: "URL" }).fill(hookUrl);
    await tick(/Request created/);
    if ((await form.getByTestId("webhook-documents").count()) !== 0) fail("the form offers documents for a changeset event");
    await tick(/Request created/);
    await tick(/Entry published/);
    await form.getByText("Filters").click();
    await form.getByRole("textbox", { name: "Content types" }).fill("article");
    await tick(/Include entry document/);
    const where = form.getByRole("textbox", { name: /where/ });
    await where.fill('{"rating": {"gte": 3}}');
    await form.locator(".field-error").filter({ hasText: /rating/ }).waitFor({ timeout: 15_000 }).catch(async () => fail(`the dry run didn't refuse an unknown field under the filter: ${await form.innerText()}`));
    await check(a.page, a.errors, "Webhook form with a refused filter", { strict: true });
    await shoot(a.page, "webhook-form-refused-en-light-desktop");
    await where.fill('{"publishedOn": {"gte": "2020-01-01"}}');
    await form.getByRole("textbox", { name: /select/ }).fill("heading,summary");
    await until("the refusal under the filter stays after fixing it", async () => (await form.locator(".field-error").count()) === 0);
    await form.getByTestId("webhook-save").click();
    const secret = a.page.getByTestId("webhook-secret-value");
    await secret.waitFor({ timeout: 15_000 });
    if (!(await secret.inputValue()).startsWith("whsec_")) fail(`the secret shown: ${await secret.inputValue()}`);
    await check(a.page, a.errors, "The secret shown once", { strict: true });
    await shoot(a.page, "webhook-secret-en-light-desktop");
    await a.page.getByTestId("webhook-secret-done").click();
    await a.page.waitForURL(/\/admin\/system\/webhooks\/[0-9a-f-]+$/, { timeout: 15_000 });
    const hook = (await asDev("GET", "webhooks")).items.find((w) => w.name === "search-index") ?? fail("the webhook wasn't made");
    if (hook.include !== "document" || hook.select !== "heading,summary" || JSON.stringify(hook.where) !== '{"publishedOn":{"gte":"2020-01-01"}}' || hook.types.join() !== "article" || hook.events.join() !== "entry.published")
      fail(`the webhook as made: ${JSON.stringify(hook)}`);
    ok("a webhook with documents filtered by where and narrowed by select was made in the form; the dry run refused an unknown field");

    // 3. An article published: delivered with its document; then redelivered from the deliveries list.
    writeFileSync(flag, "fail");
    const made = await asDev("POST", "entries", { type: "article", site: "main", fields: { slug: "webhook-news", heading: "News for the receiver", summary: "Sent with its document.", publishedOn: "2026-12-11", body: { $markdown: "Hello." } } });
    await asDev("POST", `entries/${made.entry.id}/publish`, {});
    await until("the receiver got no entry.published with the document", async () => received.some((r) => r.body?.type === "entry.published" && r.body?.data?.document?.body?.fields?.heading === "News for the receiver"), 160);
    const first = received.find((r) => r.body?.data?.document?.body?.fields?.heading === "News for the receiver");
    if (first.body.data.document.body.fields.body !== undefined) fail(`select didn't narrow the document: ${JSON.stringify(first.body.data.document.body.fields)}`);
    await a.page.reload();
    const deliveries = a.page.getByTestId("delivery-list");
    await deliveries.locator('tr[data-state="succeeded"]').first().waitFor({ timeout: 30_000 });
    await check(a.page, a.errors, "A webhook's page with a delivery", { strict: true });
    await shoot(a.page, "webhook-deliveries-en-light-desktop", { fullPage: true });
    const before = received.length;
    await deliveries.locator('tr[data-state="succeeded"]').first().getByTestId("delivery-redeliver").click();
    await a.page.getByTestId("document-said").waitFor({ timeout: 15_000 });
    await until("the redelivery didn't reach the receiver", async () => received.length > before, 160);
    if (received.at(-1).headers["webhook-id"] !== first.headers["webhook-id"]) fail(`the redelivery's message id changed: ${received.at(-1).headers["webhook-id"]} vs ${first.headers["webhook-id"]}`);
    ok("the article's publish reached the receiver with its narrowed document, and was redelivered from the list with the same message id");

    // 4. A job with input: refused by the core, then run; its result on the job's page.
    await a.page.goto(`${host}/admin/system/jobs`);
    const report = a.page.getByTestId("job-list").locator('tr[data-job="demo.report"]');
    await report.waitFor({ timeout: 15_000 });
    await report.getByTestId("job-run").click();
    const run = a.page.getByTestId("job-dialog");
    const input = run.getByRole("textbox", { name: "Input" });
    await input.fill('{"count": 2}');
    await run.locator(".field-error").filter({ hasText: /title/i }).waitFor({ timeout: 15_000 }).catch(async () => fail(`the core didn't refuse input without a title: ${await run.innerText()}`));
    await check(a.page, a.errors, "Job input refused", { strict: true });
    await shoot(a.page, "job-input-refused-en-light-desktop");
    await input.fill('{"title": "Weekly", "count": 2}');
    await until("the refusal stays after fixing the input", async () => (await run.locator(".field-error").count()) === 0);
    await run.getByTestId("job-run-confirm").click();
    await a.page.getByTestId("job-queued").waitFor({ timeout: 15_000 });
    await a.page.getByTestId("job-queued").getByRole("link").click();
    await a.page.getByTestId("run-list").locator('tr[data-state="succeeded"]').first().waitFor({ timeout: 60_000 });
    if (!(await a.page.getByTestId("run-result").first().innerText()).includes('"title":"Weekly"')) fail(`the run's result: ${await a.page.getByTestId("run-list").innerText()}`);
    await check(a.page, a.errors, "A job's runs", { strict: true });
    await shoot(a.page, "job-runs-en-light-desktop", { fullPage: true });
    ok("a job with input ran after the core refused input without a title; its result shows on the job's page");

    // 5. A destructive job: confirmed, sent to step up, run on the way back (once).
    const runsBefore = (await asDev("GET", "jobs/versions.prune?limit=50")).runs.length;
    await a.page.goto(`${host}/admin/system/jobs`);
    await a.page.getByTestId("job-list").locator('tr[data-job="versions.prune"]').getByTestId("job-run").click();
    const destructive = a.page.getByTestId("job-dialog");
    await destructive.getByTestId("job-destructive").waitFor({ timeout: 10_000 });
    await check(a.page, a.errors, "A destructive job's dialog", { strict: true });
    await shoot(a.page, "job-destructive-en-light-desktop");
    await destructive.getByTestId("job-run-confirm").click();
    const outcome = await Promise.race([
      a.page.waitForURL(/\/auth\/step-up/, { timeout: 15_000 }).then(() => "step-up"),
      a.page.getByTestId("job-queued").waitFor({ timeout: 15_000 }).then(() => "queued"),
    ]);
    if (outcome !== "step-up") fail("a destructive run from a session that hadn't stepped up recently wasn't sent to step up");
    await a.page.getByRole("button", { name: "Confirm with your passkey" }).click();
    await a.page.waitForURL(/\/admin\/system\/jobs/, { timeout: 15_000 });
    await a.page.getByTestId("job-queued").filter({ hasText: "Identity verified" }).waitFor({ timeout: 15_000 });
    if (a.page.url().includes("resume=")) fail(`the resume nonce stayed in the address: ${a.page.url()}`);
    await until("the destructive run wasn't queued once", async () => (await asDev("GET", "jobs/versions.prune?limit=50")).runs.length === runsBefore + 1);
    await a.page.reload();
    await a.page.getByTestId("job-list").waitFor({ timeout: 15_000 });
    if ((await asDev("GET", "jobs/versions.prune?limit=50")).runs.length !== runsBefore + 1) fail("reloading after the step-up ran the job again");
    await shoot(a.page, "jobs-en-light-desktop", { fullPage: true });
    ok("a destructive job ran after confirming and stepping up, once, and the address lost its nonce");

    // 6. The demonstration handler parked the publish (the flag file was there); replayed after the cause is gone.
    await a.page.goto(`${host}/admin/system/handlers`);
    const card = a.page.getByTestId("handler-list").locator('[data-handler="demo.published"]');
    await until("the demonstration handler didn't park the publish", async () => {
      await a.page.reload();
      await card.waitFor({ timeout: 15_000 });
      return (await card.getByTestId("handler-replay").count()) > 0;
    }, 60);
    await check(a.page, a.errors, "Event handlers with a parked event", { strict: true });
    await shoot(a.page, "handlers-parked-en-light-desktop", { fullPage: true });
    rmSync(flag, { force: true });
    await card.getByTestId("handler-replay").first().click();
    await a.page.getByTestId("document-said").waitFor({ timeout: 15_000 });
    await until("the replayed event stayed parked", async () => {
      const failures = await asDev("GET", "handlers/failures?handler=demo.published");
      return failures.items.length === 0;
    }, 160);
    await a.page.reload();
    await card.waitFor({ timeout: 15_000 });
    if ((await card.getByTestId("handler-replay").count()) !== 0) fail("the handler still lists a parked event after its replay");
    ok("a parked event was replayed from the handler's card and handled");

    // 7. A keyboard pass over the jobs tab: every stop shows where focus is.
    await a.page.goto(`${host}/admin/system/jobs`);
    await a.page.getByTestId("job-list").waitFor({ timeout: 15_000 });
    await tabStops(a.page, 30, "Jobs (keyboard)");
    ok("the jobs tab's keyboard pass shows focus at every stop");
    await a.context.close();

    // 8. Norwegian and dark; phone width and reflow at 320 px on every tab.
    const nb = await open({ storageState, lang: "nb", theme: "dark" });
    for (const [tab, name] of [["webhooks", "webhooks"], [`webhooks/${hook.id}`, "webhook"], ["jobs", "jobs"], ["jobs/demo.report", "job"], ["handlers", "handlers"], ["events", "events"]]) {
      await nb.page.goto(`${host}/admin/system/${tab}`);
      await nb.page.locator(".document :is(table, ul, .card)").first().waitFor({ timeout: 15_000 });
      await check(nb.page, nb.errors, `System ${tab} (nb, dark)`, { strict: true });
      await shoot(nb.page, `system-${name}-nb-dark-desktop`, { fullPage: true });
    }
    await nb.context.close();
    const phone = await open({ storageState, device: "phone" });
    for (const tab of ["webhooks", "jobs", "handlers", "events"]) {
      await phone.page.goto(`${host}/admin/system/${tab}`);
      await phone.page.locator(".document :is(table, ul, .card)").first().waitFor({ timeout: 15_000 });
      await check(phone.page, phone.errors, `System ${tab} (phone)`, { strict: true });
      await noSidewaysScroll(phone.page, `System ${tab} at phone width`);
      await shoot(phone.page, `system-${tab}-en-light-phone`, { fullPage: true });
    }
    await phone.context.close();
    const narrow = await open({ storageState, viewport: { width: 320, height: 640 } });
    for (const tab of ["webhooks", `webhooks/${hook.id}`, "jobs", "handlers", "events"]) {
      await narrow.page.goto(`${host}/admin/system/${tab}`);
      await narrow.page.locator(".document :is(table, ul, .card)").first().waitFor({ timeout: 15_000 });
      await noSidewaysScroll(narrow.page, `System ${tab} at 320 px`);
    }
    await narrow.context.close();
    ok("System in Norwegian and dark, at phone width and reflowed at 320 px, axe and CSP clean");
  } finally {
    rmSync(flag, { force: true });
    await new Promise((r) => receiver.close(r));
  }
  return written;
}

/**
 * M20-D: who may read a page, in the admin. A published section with three pages under it is made members-only in a
 * changeset from the editor's Details tab (the dry run narrows, so it applies without asking), and marked there as
 * changed; the tree in the changeset shows the lock on the section and on the pages it covers; the changeset's page has
 * the change as its own row; published, the Query API refuses the pages to a visitor. Then a second changeset makes it
 * public again: the editor asks first, naming how many pages become readable by everyone, and the reviewer's page
 * highlights the widening. Norwegian and dark, and the media library's restricted mark; screenshots in m20-d.
 */
export async function m20dFlow({ browser, host, storageState, out, dev }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open, check, shoot, until, waitState, publish } = flowKit({ browser, host, out, asDev, written });
  const top = (await asDev("GET", "sites/main/tree?depth=0&limit=20")).items;
  const home = top.find((n) => n.title === "Welcome") ?? top[0] ?? fail("the site has no top-level page");
  const section = (await asDev("POST", "entries", { type: "landingPage", site: "main", parent: home.id, locale: "en", target: "shared", fields: { slug: "members-corner", heading: "Members' corner" } })).entry.id;
  await asDev("POST", `entries/${section}/publish`, {});
  const pages = [];
  for (const [slug, heading] of [
    ["reading-circle", "Reading circle"],
    ["seed-swap", "Seed swap"],
    ["pruning-class", "Pruning class"],
  ]) {
    const id = (await asDev("POST", "entries", { type: "landingPage", site: "main", parent: section, locale: "en", target: "shared", fields: { slug, heading } })).entry.id;
    await asDev("POST", `entries/${id}/publish`, {});
    pages.push(id);
  }
  const membersOnly = (await asDev("POST", "changesets", { title: "Members only" })).id;

  // 1. The editor's Details tab, in the changeset: Members' corner made members-only; the dry run narrows, so it applies.
  const a = await open({ storageState, working: membersOnly });
  const refreshes = serverCalls(a.page);
  await a.page.goto(`${host}/admin/entries/${section}?changeset=${membersOnly}&locale=en&mode=edit`);
  await formReady(a.page);
  await a.page.getByRole("tab", { name: "Details" }).click();
  const panel = a.page.getByTestId("visibility-panel");
  await panel.waitFor({ timeout: 15_000 });
  if ((await panel.getByTestId("visibility-own").innerText()).trim() !== "Everyone") fail(`the section's own visibility: ${await panel.innerText()}`);
  await panel.getByTestId("visibility-change").click();
  const dialog = a.page.getByTestId("visibility-dialog");
  await dialog.locator(".radio-card", { hasText: "Specific groups" }).click();
  await dialog.locator(".checkbox", { hasText: "Members" }).first().click();
  await check(a.page, a.errors, "visibility dialog (en, light, desktop)", { strict: true });
  await shoot(a.page, "visibility-dialog-en-light-desktop");
  await dialog.getByTestId("visibility-save").click();
  await dialog.waitFor({ state: "detached", timeout: 15_000 }).catch(async () => fail(`narrowing didn't apply at once: ${await dialog.innerText().catch(() => "")}`));
  await panel.getByTestId("visibility-changed").waitFor({ timeout: 15_000 }).catch(async () => fail(`the panel doesn't mark the change in the changeset: ${await panel.innerText()}`));
  if ((await panel.getByTestId("visibility-own").innerText()).trim() !== "Members") fail(`after the change: ${await panel.innerText()}`);
  await check(a.page, a.errors, "visibility panel changed in a changeset (en, light, desktop)");
  await shoot(a.page, "visibility-panel-changed-en-light-desktop");
  ok("Members' corner made members-only in the changeset from the editor, applied after a narrowing dry run, marked as changed there");

  // 2. The tree in the changeset: the section's lock and its "changed" chip, and the lock on each page it covers.
  // The preview beside the form refreshes after the change: that finishes before the editor goes away (#455).
  await refreshes.settled("the section's preview after the change");
  await a.page.goto(`${host}/admin/content`);
  const tree = stageTree(a.page);
  const row = (title) => treeRow(a.page, title);
  await row(home.title).waitFor({ timeout: 15_000 });
  await openRow(row(home.title));
  await row("Members' corner").waitFor({ timeout: 15_000 });
  await row("Members' corner").getByText("Visibility changed", { exact: true }).waitFor({ timeout: 15_000 }).catch(() => fail("the tree doesn't mark the section's drafted visibility change"));
  await row("Members' corner").getByTestId("tree-restricted").waitFor({ timeout: 15_000 }).catch(() => fail("the tree has no lock on the section"));
  await row("Members' corner").getByRole("button", { name: /^Expand child pages/ }).click();
  for (const title of ["Reading circle", "Seed swap", "Pruning class"]) {
    await row(title).getByTestId("tree-restricted").waitFor({ timeout: 15_000 }).catch(() => fail(`the tree has no lock on ${title}, under the members-only section`));
  }
  if ((await row(home.title).getByTestId("tree-restricted").count()) !== 0) fail("the tree locks the front page");
  const lockText = await row("Reading circle").getByTestId("tree-restricted").innerText();
  if (!lockText.includes("Visible to Members")) fail(`the lock's words: ${lockText}`);
  await check(a.page, a.errors, "tree with a members-only section (en, light, desktop)");
  await shoot(a.page, "tree-members-only-en-light-desktop");
  ok("the tree in the changeset locks the section and the three pages under it, and marks the section's change");

  // 3. The changeset's page: the change as its own row; published, a visitor can't read the pages.
  await a.page.goto(`${host}/admin/changesets/${membersOnly}`);
  // A pattern, which minds the case: the row shows the group's key until the model's labels are read.
  const narrowRow = a.page.getByTestId("review-visibility");
  await narrowRow.filter({ hasText: /Everyone → Members/ }).waitFor({ timeout: 15_000 }).catch(async () => fail(`the changeset's page has no visibility row naming the group: ${await narrowRow.innerText().catch(() => "")}`));
  const narrowText = await narrowRow.innerText();
  if (!narrowText.includes("Everyone → Members") || !narrowText.includes("Restricts 4 pages to Members")) fail(`the narrowing row: ${narrowText}`);
  if ((await narrowRow.getAttribute("data-widens")) !== null) fail("a narrowing is highlighted as a widening");
  await check(a.page, a.errors, "changeset with a narrowing (en, light, desktop)");
  await shoot(a.page, "changeset-narrowing-en-light-desktop", { fullPage: true });
  await publish(a.page, membersOnly);
  const childUrl = (await asDev("GET", `entries/${pages[0]}?locale=en`)).sys.url ?? fail("Reading circle has no address");
  const visitor = await fetch(`${host}/api/query/v1/sites/main/resolve?path=${encodeURIComponent(childUrl)}`);
  const visitorBody = await visitor.text();
  if (visitor.ok || !visitorBody.includes("restricted")) fail(`a visitor read ${childUrl} after the publish: ${visitor.status} ${visitorBody.slice(0, 200)}`);
  await a.context.close();
  ok(`published: a visitor asking for ${childUrl} gets restricted (${visitor.status})`);

  // 4. Public again in a second changeset: the editor asks first, naming the pages and who reads them.
  const reopen = (await asDev("POST", "changesets", { title: "Open the corner" })).id;
  const b = await open({ storageState, working: reopen });
  await b.page.goto(`${host}/admin/entries/${section}?changeset=${reopen}&locale=en&mode=edit`);
  await formReady(b.page);
  await b.page.getByRole("tab", { name: "Details" }).click();
  await b.page.getByTestId("visibility-change").click();
  const widen = b.page.getByTestId("visibility-dialog");
  await widen.locator(".radio-card", { hasText: "Everyone" }).click();
  await widen.getByTestId("visibility-save").click();
  const confirm = widen.getByTestId("visibility-confirm");
  await confirm.waitFor({ timeout: 15_000 }).catch(async () => fail(`making it public didn't ask first: ${await widen.innerText().catch(() => "")}`));
  const asked = await widen.innerText();
  if (!asked.includes("Makes 4 pages visible to everyone.")) fail(`the widening's question: ${asked}`);
  await check(b.page, b.errors, "widening confirmation (en, light, desktop)", { strict: true });
  await shoot(b.page, "visibility-widen-en-light-desktop");
  await confirm.click();
  await b.page.getByTestId("visibility-changed").waitFor({ timeout: 15_000 });
  await b.context.close();
  ok("making it public again asked first: This makes 4 pages readable by everyone");

  // 5. The reviewer sees the widening, highlighted, in English and in Norwegian (dark).
  const r = await open({ storageState });
  await r.page.goto(`${host}/admin/changesets/${reopen}`);
  const wideRow = r.page.getByTestId("review-visibility");
  await wideRow.filter({ hasText: "Members → Everyone" }).waitFor({ timeout: 15_000 }).catch(async () => fail(`the reviewer sees no visibility row: ${await wideRow.innerText().catch(() => "")}`));
  if ((await wideRow.getAttribute("data-widens")) === null) fail("the widening isn't highlighted");
  const wideText = await wideRow.innerText();
  if (!wideText.includes("Makes 4 pages visible to everyone")) fail(`the widening row: ${wideText}`);
  await check(r.page, r.errors, "changeset with a widening (en, light, desktop)");
  await shoot(r.page, "changeset-widening-en-light-desktop", { fullPage: true });
  await r.context.close();
  const nb = await open({ storageState, lang: "nb", theme: "dark" });
  await nb.page.goto(`${host}/admin/changesets/${reopen}`);
  await nb.page.getByTestId("review-visibility").filter({ hasText: "Medlemmer" }).waitFor({ timeout: 15_000 });
  await check(nb.page, nb.errors, "changeset with a widening (nb, dark, desktop)");
  await shoot(nb.page, "changeset-widening-nb-dark-desktop", { fullPage: true });
  await nb.page.goto(`${host}/admin/entries/${pages[1]}?locale=en&mode=edit`);
  await formReady(nb.page);
  await nb.page.getByRole("tab", { name: "Detaljer" }).click();
  await nb.page.getByTestId("visibility-inherits").filter({ hasText: "Medlemmer" }).waitFor({ timeout: 15_000 }).catch(async () => fail(`the page under the section doesn't say what it inherits: ${await nb.page.getByTestId("visibility-panel").innerText().catch(() => "")}`));
  await check(nb.page, nb.errors, "visibility panel inherited (nb, dark, desktop)");
  await shoot(nb.page, "visibility-panel-inherited-nb-dark-desktop");
  await nb.context.close();
  await asDev("POST", `changesets/${reopen}/abandon`, {});
  ok("the reviewer's page highlights the widening (Makes 4 pages readable by everyone), in English and Norwegian, dark");

  // 6. The media library: a members-only asset is marked, and its thumbnail still loads.
  const asset = (await asDev("GET", "entries?type=image&limit=1")).items[0] ?? fail("there is no image to make members-only");
  await asDev("POST", `entries/${asset.id}/visibility`, { visibility: ["members"], target: "shared" });
  const m = await open({ storageState });
  await m.page.goto(`${host}/admin/assets`);
  const card = m.page.getByTestId("asset-card").filter({ has: m.page.getByTestId("restricted-badge") }).first();
  await card.waitFor({ timeout: 15_000 }).catch(() => fail("the media library doesn't mark the members-only asset"));
  await until("the members-only asset's thumbnail didn't load", async () => card.locator("img").evaluate((img) => img.complete && img.naturalWidth > 0).catch(() => true));
  await check(m.page, m.errors, "media library with a restricted asset (en, light, desktop)");
  await shoot(m.page, "assets-restricted-en-light-desktop");
  await m.context.close();
  ok("the media library marks the members-only asset, and its thumbnail loads");
  // Public again for what runs after: a widening, so with the dry run's confirm token.
  const setPublic = (query, headers = {}) =>
    fetch(`${host}/api/authoring/v1/entries/${asset.id}/visibility${query}`, { method: "POST", headers: { Authorization: `Bearer ${dev}`, "Content-Type": "application/json", ...headers }, body: JSON.stringify({ visibility: ["public"], target: "shared" }) });
  const token = (await setPublic("?dryRun=true")).headers.get("aronia-confirm-token") ?? fail("no confirm token for making the asset public again");
  if (!(await setPublic("", { "Aronia-Confirm-Token": token })).ok) fail("making the asset public again failed");
  await waitState(membersOnly, "published", "at the end");
  return written;
}

/**
 * M21-B: grant limits in the admin. Ola invites Liv from People with a limited grant (an author under one section of
 * the site, chosen in the dialog from the site's tree); People shows the limit beside her role. Liv signs in from the
 * invitation: the page tree says why part of it is read-only, marks every page outside her section Read-only (no drag
 * handle, no move or delete in its menu) and leaves her section's pages hers; the editor opens a page outside it
 * read-only with the reason and takes no lease, and her own section's page editable. Dark too.
 * Screenshots in artifacts/admin-shots/m21-b/.
 */
export async function m21bFlow({ browser, host, storageState, out, dev, mailDir, passkeys }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open, check, shoot, until, stepUpLapses, finishInPeople, mailTo, invitationLink } = flowKit({ browser, host, out, asDev, written });
  const site = (await asDev("GET", "sites")).items[0]?.id ?? fail("no site");
  const top = (await asDev("GET", `sites/${site}/tree?depth=2&limit=200`)).items;
  const home = top.find((p) => p.depth === 0) ?? fail("the site has no front page");
  // Her section: a page under the front page, with pages of its own when there is one.
  const children = top.filter((p) => p.depth === 1 && p.parent === home.id);
  const section = children.find((p) => p.hasChildren) ?? children[0] ?? fail("the front page has no pages under it");
  const email = `liv.${Date.now()}@example.com`;

  // 1. Ola invites Liv: no role everywhere, an author grant under the section.
  const a = await open({ storageState, passkeys });
  await a.page.goto(`${host}/admin/people`);
  await a.page.getByRole("heading", { level: 1, name: "People" }).waitFor({ timeout: 15_000 });
  await a.page.getByTestId("people-invite").click();
  const invite = a.page.getByTestId("invite-dialog");
  await invite.getByRole("textbox", { name: "Email" }).fill(email);
  await invite.getByRole("textbox", { name: "Name (optional)" }).fill("Liv Dahl");
  const grants = invite.getByTestId("limited-grants");
  await grants.getByRole("button", { name: /\bRole\b/ }).click();
  await a.page.getByRole("option", { name: "Author", exact: true }).click();
  await grants.getByRole("button", { name: /\bSite\b/ }).click();
  await a.page.getByRole("option", { name: site, exact: true }).click();
  await grants.getByRole("button", { name: /Under page/ }).click();
  await a.page.getByRole("option", { name: new RegExp(`^\\s*${section.title.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}$`) }).click();
  await grants.getByTestId("grant-add").click();
  const item = grants.getByTestId("grant-item");
  await item.waitFor({ timeout: 10_000 });
  await until(`the grant to add doesn't say where it applies: ${await item.innerText()}`, async () => {
    const said = await item.innerText();
    return said.includes(`under ${section.title}`) && said.includes(`in ${site}`);
  });
  await check(a.page, a.errors, "Invite with a limited grant", { strict: true });
  await shoot(a.page, "invite-limited-grant-en-light-desktop");
  // The limited grant comes back from the step-up page with the rest of the form.
  await stepUpLapses();
  await finishInPeople(a.page, "invite-dialog", "invite-confirm", {
    asked: true,
    kept: async (dialog) => {
      await dialog.getByTestId("grant-item").filter({ hasText: `under ${section.title}` }).waitFor({ timeout: 15_000 }).catch(async () => fail(`the limited grant didn't come back: ${await dialog.innerText()}`));
    },
  });
  await a.page.getByTestId("document-said").filter({ hasText: email }).waitFor({ timeout: 15_000 });
  const liv = await asDev("GET", `users/${encodeURIComponent(email)}`);
  const held = liv.roles.find((r) => r.role === "author");
  if (!held || held.limits?.subtree !== section.id || held.limits?.site !== site || liv.roles.length !== 1) fail(`Liv's roles: ${JSON.stringify(liv.roles)}`);
  const livRow = a.page.getByTestId("people-list").locator(`tr[data-user="${email}"]`);
  await livRow.getByTestId("role-limits").filter({ hasText: `under ${section.title}` }).waitFor({ timeout: 15_000 });
  await shoot(a.page, "people-limited-en-light-desktop", { fullPage: true });
  ok(`People: Liv invited as an author under ${section.title} only, and the list says so`);
  await a.context.close();

  // 2. Liv signs in from her invitation and opens the page tree.
  const livPasskeys = [];
  const l = await open({ passkeys: livPasskeys });
  await l.page.goto(invitationLink(await mailTo(mailDir, email)));
  await l.page.getByRole("button", { name: "Register a passkey" }).click();
  await l.page.waitForURL(/\/auth\/done/, { timeout: 15_000 });
  await l.page.goto(`${host}/admin/content`);
  await l.page.getByTestId("tree-limited").waitFor({ timeout: 15_000 });
  const rowOf = (id) => stageTree(l.page).locator(`[role="row"][data-key="${id}"]`);
  await rowOf(home.id).waitFor({ timeout: 15_000 });
  if ((await rowOf(home.id).getByTestId("tree-readonly").count()) !== 1) fail("the front page, outside Liv's section, isn't marked read-only");
  if ((await rowOf(home.id).getByRole("button", { name: /Drag/ }).count()) !== 0) fail("the front page, outside Liv's section, can be dragged");
  await openRow(rowOf(home.id));
  await rowOf(section.id).waitFor({ timeout: 15_000 });
  if ((await rowOf(section.id).getByTestId("tree-readonly").count()) !== 0) fail(`${section.title}, Liv's section, is marked read-only`);
  const others = children.filter((p) => p.id !== section.id);
  for (const other of others.slice(0, 3)) {
    await rowOf(other.id).waitFor({ timeout: 15_000 });
    if ((await rowOf(other.id).getByTestId("tree-readonly").count()) !== 1) fail(`${other.title}, outside Liv's section, isn't marked read-only`);
  }
  // A read-only page's menu offers no move, new child page, copy, unpublish or delete.
  await rowOf(home.id).getByRole("button", { name: /^Actions for / }).click();
  const homeMenu = (await l.page.getByRole("menuitem").allInnerTexts()).map((s) => s.trim());
  if (homeMenu.some((m) => /^(Move|New child page|Duplicate|Unpublish|Delete|Cut)/.test(m))) fail(`the front page's menu offers changes outside Liv's section: ${homeMenu.join(", ")}`);
  await l.page.keyboard.press("Escape");
  await rowOf(section.id).getByRole("button", { name: /^Actions for / }).click();
  const sectionMenu = (await l.page.getByRole("menuitem").allInnerTexts()).map((s) => s.trim());
  if (!sectionMenu.some((m) => m.startsWith("New child page"))) fail(`${section.title}'s menu doesn't offer a new child page: ${sectionMenu.join(", ")}`);
  await l.page.keyboard.press("Escape");
  await check(l.page, l.errors, "The tree for a limited author", { strict: true });
  await shoot(l.page, "tree-limited-en-light-desktop", { fullPage: true });
  ok("the tree: the reason once, the pages outside Liv's section read-only (no handle, no changes in their menus), her section hers");

  // New puts a page under her own section, and nowhere else.
  await l.page.goto(`${host}/admin/entries/${home.id}`);
  await formReady(l.page);
  await l.page.getByTestId("new-page").click();
  const making = l.page.getByTestId("new-entry-dialog");
  await making.getByRole("radio").first().waitFor({ timeout: 15_000 });
  const under = making.getByRole("radiogroup", { name: "Parent page" });
  await making.getByRole("button", { name: "Next" }).click();
  await under.getByRole("radio").first().waitFor({ timeout: 15_000 });
  const places = (await under.locator(".radio-label").allInnerTexts()).map((s) => s.trim());
  if (!places[0].startsWith(section.title)) fail(`the first page to place a new one under isn't Liv's section: ${places.join(", ")}`);
  for (const outside of [home, ...others]) if (places.some((p) => p.startsWith(`${outside.title} ·`))) fail(`${outside.title}, outside Liv's section, is offered as a place: ${places.join(", ")}`);
  await check(l.page, l.errors, "New content for a limited author", { strict: true });
  await shoot(l.page, "new-in-section-en-light-desktop");
  await l.page.keyboard.press("Escape");
  await l.page.goto(`${host}/admin/content/types/author`);
  await l.page.getByTestId("type-list").waitFor({ timeout: 15_000 });
  await l.page.waitForTimeout(1000);
  if ((await l.page.getByRole("button", { name: "New author" }).count()) !== 0) fail("New author is offered to Liv, who can't make one");
  await shoot(l.page, "authors-without-new-en-light-desktop");
  ok(`New: Liv's own section first and nothing outside it to place a page under (${places.join(", ")}), and no New for authors`);

  // 3. The editor: a page outside her section read-only with the reason and no lease; her section's page editable.
  const leases = [];
  l.page.on("request", (r) => r.url().includes("/leases") && r.method() === "POST" && leases.push(r.url()));
  await l.page.goto(`${host}/admin/entries/${home.id}`);
  await formReady(l.page);
  await l.page.getByTestId("editor-outside-limits").waitFor({ timeout: 15_000 });
  const homeTitle = l.page.locator('[data-path="heading"] :is(input, textarea)').first();
  await homeTitle.waitFor({ timeout: 15_000 });
  if (!(await homeTitle.evaluate((el) => el.readOnly))) fail("the front page's title is editable for Liv");
  await l.page.waitForTimeout(1500);
  if (leases.some((u) => u.includes(home.id))) fail("the editor took a lease on a page Liv can't change");
  await check(l.page, l.errors, "The editor outside the actor's limits", { strict: true });
  await shoot(l.page, "editor-outside-limits-en-light-desktop");
  await l.page.goto(`${host}/admin/entries/${section.id}?mode=edit`);
  await formReady(l.page);
  const sectionTitle = l.page.locator('[data-path="heading"] :is(input, textarea)').first();
  await sectionTitle.waitFor({ timeout: 15_000 });
  await until(async () => `${section.title}'s title isn't editable for Liv: ${await l.page.locator(".editor-strip").innerText({ timeout: 1000 }).catch(() => "")}`, async () => !(await sectionTitle.evaluate((el) => el.readOnly)));
  if ((await l.page.getByTestId("editor-outside-limits").count()) !== 0) fail(`${section.title} says it's outside Liv's limits`);
  ok("the editor: the front page read-only with the reason and no lease taken; Liv's section editable");
  const livState = await l.context.storageState();
  await l.context.close();

  // 4. The same in dark (her session; the admin speaks her invitation's language, English, whatever the browser says).
  const nb = await open({ theme: "dark", storageState: livState });
  await nb.page.goto(`${host}/admin/content`);
  await nb.page.getByTestId("tree-limited").waitFor({ timeout: 15_000 });
  await check(nb.page, nb.errors, "The tree for a limited author (dark)", { strict: true });
  await shoot(nb.page, "tree-limited-en-dark-desktop", { fullPage: true });
  await nb.page.goto(`${host}/admin/entries/${home.id}`);
  await formReady(nb.page);
  await nb.page.getByTestId("editor-outside-limits").waitFor({ timeout: 15_000 });
  await check(nb.page, nb.errors, "The editor outside the actor's limits (dark)", { strict: true });
  await shoot(nb.page, "editor-outside-limits-en-dark-desktop");
  await nb.context.close();
  ok("the same in dark, axe and CSP clean");

  // 5. As an editor of this site, she opens a request that also changes a page of the docs site, which she can't read.
  await asDev("PUT", `users/${encodeURIComponent(email)}/roles`, { roles: [], grants: [{ role: "editor", site }] });
  const both = (await asDev("POST", "changesets", { title: "New opening hours on both sites" })).id;
  const away = (await asDev("POST", "entries", { type: "landingPage", site: "docs", locale: "en", changeset: both, fields: { slug: `shared-notice-${Date.now()}`, heading: "Notice for the docs" } })).entry.id;
  await asDev("PATCH", `entries/${section.id}`, { changeset: both, locale: "en", set: { summary: "Open every day from ten to six." } });
  await asDev("POST", `changesets/${both}/request-review`, {});
  const e = await open({ storageState: livState });
  const unread = [];
  e.page.on("request", (r) => r.url().includes(away) && unread.push(`${r.method()} ${r.url()}`));
  await e.page.goto(`${host}/admin/changesets/${both}`);
  await e.page.getByTestId("compare-entry").nth(1).waitFor({ timeout: 15_000 });
  const hidden = e.page.locator(`[data-testid="compare-entry"][data-entry="${away}"]`);
  await until(async () => `the page Liv can't read is said to be: ${await hidden.innerText()}`, async () => (await hidden.innerText()).includes("Hidden page"));
  if ((await hidden.getByRole("checkbox").count()) !== 0) fail("the page Liv can't read has a tick");
  if ((await e.page.getByTestId("compare-approve").count()) !== 0) fail("Approve is offered to someone who can't read all of the request");
  await until("the bar doesn't say who can approve", async () => /can approve this|No one has permission to approve|No one can approve/.test(await e.page.getByTestId("review-says").innerText()));
  await check(e.page, e.errors, "A request with a page she can't read", { strict: true });
  await e.page.waitForTimeout(1000);
  if (unread.length > 0) fail(`the review asks for the page Liv can't read: ${[...new Set(unread)].join(", ")}`);
  await shoot(e.page, "request-with-hidden-page-en-light-desktop");
  await e.page.goto(`${host}/admin`);
  await e.page.getByRole("tab", { name: /^Today/ }).click();
  await e.page.getByTestId("today").waitFor({ timeout: 15_000 });
  await e.page.waitForTimeout(1500);
  if ((await e.page.getByRole("region", { name: /^Waiting for you/ }).getByText("New opening hours on both sites").count()) !== 0) fail("the request is listed as waiting for Liv");
  await shoot(e.page, "today-without-it-en-light-desktop");
  await e.context.close();
  await asDev("POST", `changesets/${both}/abandon`, {}).catch(() => undefined);
  ok("a request with a page on a site she can't read: said so, without a tick or Approve, with who can approve it in the bar");
  return written;
}

/**
 * A page by its address (M22-A's links, `/admin/preview`) and the site walked on the stage. A changeset's Preview opens its
 * first page's entry in Browse, in the changeset. The person walks the site in the frame (a link followed, then Back to the
 * article), edits the heading on the page in Edit (the changeset's draft takes it, the shared draft doesn't), edits over a
 * change made elsewhere meanwhile, and has an edit refused: following a link asks, staying takes the page back with the
 * text on it, closing the tab asks, and Try again saves it. An address without an entry shows, the bar says so, and a link
 * from it leads on. Axe and CSP clean; an old full-screen link in Norwegian and dark at phone width. Screenshots in m22-a.
 */
export async function m22aFlow({ browser, host, storageState, out, dev, article }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const MARK = /⁤[​‌‍⁠]*⁤?/g;
  const clean = (text) => (text ?? "").replace(MARK, "").trim();
  const until = async (what, test, tries = 80) => {
    for (let i = 0; i < tries; i++) {
      if (await test()) return;
      await new Promise((r) => setTimeout(r, 250));
    }
    fail(typeof what === "function" ? await what() : what);
  };
  const shoot = async (page, name) => {
    const file = join(out, `${name}.png`);
    await page.screenshot({ path: file });
    written.push(file);
  };
  const shared = (await asDev("GET", `entries/${article}?locale=en`)).fields;
  const articlePath = (await asDev("GET", `entries/${article}?locale=en`)).sys.url;
  const cs = (await asDev("POST", "changesets", { title: "Preview walk" })).id;
  await asDev("POST", `changesets/${cs}/entries`, { entry: article });
  const inChangeset = async () => (await asDev("GET", `entries/${article}?locale=en&changeset=${cs}`)).fields;
  const before = await asDev("GET", `entries/${article}?locale=en&changeset=${cs}`);
  const title = before.sys.title;
  const heading = before.fields.heading;
  const open = async ({ theme, lang, viewport }) => {
    const context = await browser.newContext({ ...VIEWPORTS[viewport], colorScheme: theme, locale: lang === "nb" ? "nb-NO" : "en-US", storageState });
    await watch(context);
    await context.addInitScript(() => {
      window.__aroniaMessages = [];
      window.addEventListener("message", (e) => {
        if (typeof e.data === "object" && e.data !== null && String(e.data.type ?? "").startsWith("aronia:")) window.__aroniaMessages.push(JSON.stringify(e.data).slice(0, 1500));
      });
    });
    const page = await context.newPage();
    const errors = [];
    page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));
    return { context, page, errors, refreshes: serverCalls(page), site: page.frameLocator('[data-testid="preview-frame"]') };
  };
  const report = async (page, site) => {
    const admin = await page.evaluate(() => window.__aroniaMessages.slice(-10));
    const inFrame = await site.locator("body").evaluate(() => window.__aroniaMessages.slice(-10)).catch(() => []);
    return `; the admin heard ${JSON.stringify(admin)}; the frame heard ${JSON.stringify(inFrame)}`;
  };
  const ready = (page) => page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(() => fail(`the page on the stage didn't load (${page.url()})`));
  const showing = (page) => page.getByTestId("preview-frame").getAttribute("data-showing");
  const onArticle = (page) => new URL(page.url()).pathname === `/admin/entries/${article}`;
  const layerOf = (page) => new URL(page.url()).searchParams.get("changeset");

  // 1. From the changeset's page: Preview opens its first page's entry on the stage, in Browse, in the changeset.
  const a = await open({ theme: "light", lang: "en", viewport: "desktop" });
  await a.page.goto(`${host}/admin/changesets/${cs}`);
  await reviewAct(a.page, "changeset-preview");
  await a.page.waitForURL(new RegExp(`/admin/entries/${article}`), { timeout: 30_000 }).catch(() => fail(`Preview opened ${a.page.url()}, not the changeset's page`));
  if (layerOf(a.page) !== cs) fail(`Preview opened ${a.page.url()}, not in the changeset`);
  await ready(a.page);
  if ((await showing(a.page)) !== articlePath) fail(`the stage shows ${await showing(a.page)}, not ${articlePath}`);
  if ((await a.page.getByTestId("editor-mode-browse").getAttribute("aria-checked")) !== "true") fail("a page opened by its address isn't in Browse");
  ok(`Preview on the changeset's page opens ${articlePath} on the stage, in Browse and in the changeset`);
  await shoot(a.page, "address-changeset-en-light-desktop");
  await axeCheck(a.page, "a page opened by its address (en, light)");

  // 2. Walk the site: a link followed in the frame opens its page's entry, in the changeset, and Back returns.
  const crumb = a.site.locator(`nav.breadcrumbs a[href^="/"]:not([href="${articlePath}"]), header a[href^="/"]:not([href="${articlePath}"])`).first();
  const crumbHref = await crumb.getAttribute("href");
  await a.refreshes.settled("the page before leaving it");
  await crumb.click();
  await until(async () => `following ${crumbHref} in the frame didn't open its entry (${a.page.url()})${await report(a.page, a.site)}`, async () => !onArticle(a.page) && (await showing(a.page)) === crumbHref, 60);
  if (layerOf(a.page) !== cs) fail(`following a link left the changeset (${a.page.url()})`);
  await a.page.goBack();
  await until(async () => `Back didn't return to the article (${a.page.url()}, showing ${await showing(a.page)})`, async () => onArticle(a.page) && (await showing(a.page)) === articlePath, 60);
  await ready(a.page);
  ok(`a link followed in the frame (${crumbHref}) opens its page's entry in the changeset, and Back returns to the article`);

  // 3. The heading edited on the page: the changeset's draft takes it, the shared draft doesn't.
  await a.page.getByTestId("editor-mode-edit").click();
  const listens = (what) =>
    until(async () => `${what}: the page never heard which fields it may edit${await report(a.page, a.site)}`, async () => a.site.locator("body").evaluate((_, id) => window.__aroniaMessages.some((m) => m.includes('"aronia:fields"') && m.includes(id) && m.includes('"heading"')), article).catch(() => false), 60);
  await listens("in Edit");
  const h1 = a.site.locator("h1").first();
  const typeOnHeading = async (text) => {
    await h1.dblclick();
    await until(async () => `double-clicking the heading didn't start an edit in place${await report(a.page, a.site)}`, async () => (await a.site.locator("[data-aronia-editing]").count()) === 1, 20);
    await a.page.keyboard.press("Control+End");
    await a.page.keyboard.type(text, { delay: 25 });
    await a.page.keyboard.press("Enter");
  };
  await typeOnHeading(" – on the page");
  await until(async () => `the edit on the page never reached the changeset's draft (it has ${JSON.stringify((await inChangeset()).heading)})`, async () => (await inChangeset()).heading === `${heading} – on the page`);
  if ((await asDev("GET", `entries/${article}?locale=en`)).fields.heading !== shared.heading) fail("the edit on the page in a changeset changed the shared draft");
  await until(async () => `after the commit the page's heading reads ${JSON.stringify(await h1.textContent())}`, async () => clean(await h1.textContent()) === `${heading} – on the page`, 40);
  if ((await a.page.getByTestId("field-surface").count()) !== 0) fail("a heading edited in place opened over the page too");
  ok("the heading edited on the page went into the changeset's draft, not the shared one");

  // 4. Someone else saves meanwhile: the page follows, and an edit of what it shows is an ordinary one.
  const theirs = `${heading}, changed elsewhere`;
  await asDev("PATCH", `entries/${article}`, { changeset: cs, locale: "en", set: { heading: theirs } });
  await until(async () => `the page didn't follow the change made elsewhere (its heading reads ${JSON.stringify(await h1.textContent())})`, async () => clean(await h1.textContent()) === theirs, 60);
  await typeOnHeading(", then here");
  await until(async () => `an edit after a change made elsewhere never reached the draft (it has ${JSON.stringify((await inChangeset()).heading)})`, async () => (await inChangeset()).heading === `${theirs}, then here`, 40);
  ok("a heading changed elsewhere showed on the page, and an edit of it there was saved over it without a conflict");

  // 5. A refused edit (the refusal answered at the network, as the core words one): following a link asks, and staying takes
  // the page back with the text on it; closing the tab asks; Try again saves it once writes are taken again.
  const writes = `**/api/authoring/v1/entries/${article}*`;
  const refusal = { type: "urn:aronia:problem:validation", title: "Not valid", status: 422, code: "validation", reason: "fieldInvalid", detail: "The heading isn't valid.", errors: [{ pointer: "/set/heading", code: "fieldInvalid", message: "The heading isn't valid." }] };
  await a.page.route(writes, (route) => (route.request().method() === "PATCH" ? route.fulfill({ status: 422, contentType: "application/problem+json", body: JSON.stringify(refusal) }) : route.continue()));
  const refused = `${theirs}, then here, then refused`;
  await typeOnHeading(", then refused");
  await a.page.locator('[data-testid="save-state"][data-state="attention"]').waitFor({ timeout: 15_000 }).catch(async () => fail(`the bar doesn't say the refused edit needs attention (${await a.page.getByTestId("save-state").getAttribute("data-state")})`));
  await a.page.getByTestId("editor-mode-browse").click();
  await a.refreshes.settled("the page after the edits on it");
  await crumb.click();
  const leave = a.page.getByTestId("leave-dialog");
  await leave.waitFor({ timeout: 15_000 }).catch(() => fail("following a link with a refused edit didn't ask"));
  if (!clean(await leave.textContent()).includes("Heading")) fail("the leave check doesn't name the field that isn't saved");
  await shoot(a.page, "address-leave-en-light-desktop");
  await axeCheck(a.page, "the leave check over the page (en, light)");
  await leave.getByRole("button", { name: "Keep editing" }).click();
  await leave.waitFor({ state: "detached", timeout: 5_000 });
  await until(async () => `staying didn't take the page back (it shows ${await showing(a.page)})`, async () => (await showing(a.page)) === articlePath, 60);
  await until(async () => `back on the page its heading reads ${JSON.stringify(await h1.textContent())}, not what was typed`, async () => clean(await h1.textContent()) === refused, 60);
  const closing = a.page.waitForEvent("dialog", { timeout: 10_000 }).catch(() => fail("closing the tab with a refused edit didn't prompt"));
  await a.page.close({ runBeforeUnload: true });
  const prompt = await closing;
  if (prompt.type() !== "beforeunload") fail(`closing the tab showed a ${prompt.type()} dialog`);
  await prompt.dismiss();
  await a.page.unroute(writes);
  // The browser logs the refused writes' 422 itself.
  a.errors.splice(0, a.errors.length, ...a.errors.filter((e) => !/status of 422/.test(e)));
  await a.page.getByTestId("editor-mode-edit").click();
  const unsaved = a.page.getByTestId("unsaved-changes");
  await unsaved.waitFor({ timeout: 10_000 }).catch(() => fail("the form doesn't show the refused edit"));
  await unsaved.getByRole("button", { name: "Try again" }).first().click();
  await until(async () => `Try again didn't save the edit (the draft has ${JSON.stringify((await inChangeset()).heading)})`, async () => (await inChangeset()).heading === refused, 40);
  ok("a refused edit stopped the link followed and closing the tab; staying took the page back with its text, and Try again saved it");

  // 6. An address that has no entry: it shows, the bar says so, and a link from it leads on to an entry.
  await a.refreshes.settled("the editor's preview after the save");
  const site = before.sys.site ?? "main";
  await a.page.goto(`${host}/admin/preview?site=${encodeURIComponent(site)}&layer=${cs}&path=%2Fsearch&locale=en`);
  await a.page.getByTestId("no-entry").waitFor({ timeout: 30_000 }).catch(() => fail("an address without an entry isn't said to be one"));
  await ready(a.page);
  await shoot(a.page, "address-no-entry-en-light-desktop");
  await axeCheck(a.page, "an address without an entry (en, light)");
  await cspCheck(a.page, "an address without an entry (en, light)", a.errors);
  await a.site.locator('header a[href^="/"]').first().click();
  await a.page.waitForURL(/\/admin\/entries\//, { timeout: 30_000 }).catch(() => fail("a link from an address without an entry didn't lead to its entry"));
  if (layerOf(a.page) !== cs) fail(`the link from an address without an entry left the changeset (${a.page.url()})`);
  await ready(a.page);
  await cspCheck(a.page, "a page opened by its address (en, light)", a.errors);
  ok("an address without an entry shows with the bar saying so, and a link from it opens its page's entry in the changeset");
  await a.context.close();

  // 7. An old link to the full screen, in Norwegian and dark at phone width.
  const b = await open({ theme: "dark", lang: "nb", viewport: "phone" });
  await b.page.goto(`${host}/admin/preview?site=${encodeURIComponent(site)}&layer=${cs}&path=${encodeURIComponent(articlePath)}&locale=en&from=${encodeURIComponent(`/changesets/${cs}`)}`);
  await until(() => `an old full-screen link opened ${b.page.url()}`, async () => onArticle(b.page) && layerOf(b.page) === cs, 60);
  await ready(b.page);
  await shoot(b.page, "address-nb-dark-phone");
  await axeCheck(b.page, "a page opened by an old link (nb, dark, phone)");
  await cspCheck(b.page, "a page opened by an old link (nb, dark, phone)", b.errors);
  ok("an old link to the full screen opens the page's entry on the stage, in Norwegian and dark at phone width");
  await b.context.close();

  await asDev("POST", `changesets/${cs}/abandon`, {});
  return written;
}

/** Run in a page before it loads: `__keyboard(px, top)`, with the view moved down by `top`, is the on-screen keyboard as iOS gives it, where only the visual viewport gets smaller. */
function onScreenKeyboard() {
  const real = window.visualViewport;
  let under = 0;
  let down = 0;
  const fake = new EventTarget();
  for (const key of ["width", "offsetLeft", "pageLeft", "pageTop", "scale"]) Object.defineProperty(fake, key, { get: () => real[key] });
  Object.defineProperty(fake, "height", { get: () => real.height - under });
  Object.defineProperty(fake, "offsetTop", { get: () => real.offsetTop + down });
  real.addEventListener("resize", () => fake.dispatchEvent(new Event("resize")));
  Object.defineProperty(window, "visualViewport", { configurable: true, get: () => fake });
  window.__keyboard = (px, top = 0) => {
    under = px;
    down = top;
    fake.dispatchEvent(new Event("resize"));
  };
}

/** What is wrong with the link picker's sheet, or null: the words stand over it and clear of what sticks above them, and the box and two results are in view above the keyboard. */
const sheetHides = (page) =>
  page.evaluate(() => {
    const box = (el) => el?.getBoundingClientRect();
    const mark = document.querySelector(".rt-chosen");
    const words = box(mark);
    const place = document.querySelector(".link-picker-place");
    if (!words || !place) return "no words are marked, or there is no picker";
    const sheet = box(place);
    const floor = visualViewport.offsetTop + visualViewport.height;
    // What is drawn over the words at their middle, but for the picker's own cover.
    const over = document.elementsFromPoint((words.left + words.right) / 2, (words.top + words.bottom) / 2).filter((el) => !el.closest(".link-picker-overlay"))[0];
    const rest = box(place.querySelector(".link-picker-rest"));
    const results = [...place.querySelectorAll(".link-picker-choice")].map(box);
    const input = box(place.querySelector(".link-picker-find input"));
    const list = place.querySelector(".link-picker-list");
    // The list scrolls by itself where there is room for it.
    const end = Math.min(rest.bottom, floor, getComputedStyle(list).overflowY === "visible" ? Infinity : box(list).bottom);
    const seen = results.filter((r) => r.top >= rest.top - 1 && r.bottom <= end + 1).length;
    const wrong =
      words.bottom > sheet.top ? "the words are behind the sheet"
      : !over || !(mark.contains(over) || over.contains(mark)) ? `the words are behind ${over?.className}`
      : sheet.bottom > floor + 1 ? "the sheet is behind the keyboard"
      : input.top < sheet.top || input.bottom > rest.top + 1 ? "the box isn't in view"
      : seen < Math.min(2, results.length) || results.length === 0 ? `${seen} of ${results.length} results are in view`
      : null;
    return wrong && `${wrong} (${JSON.stringify({ words, sheet, rest, floor, results: results.slice(0, 2) })})`;
  });

/**
 * M23: the page's fields opened over the page on the stage, in Edit. On a desktop: the lead image double-clicked opens its field
 * beside it, its region outlined (the outline measured), following it as the page scrolls; another region on one click;
 * an Escape that closes a menu isn't the surface's; formatted text edited there and saved as the form would; a list item
 * widened to its list; Escape asking, Keep, Undo and going on; a region that fills the window in a dialog; someone else's
 * entry read-only; plain text still in place. On a phone (touch): a tap opens the field in a drawer of at
 * most half the height with the region in view above it, another field on one tap, a link selected before it is followed,
 * the handle tapped and dragged, a simulated keyboard, and a swipe down. Axe and CSP clean; a phone on its side;
 * Norwegian, dark and reduced motion. Screenshots in m23.
 */
export async function m23Flow({ browser, host, storageState, out, dev }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open, check, shoot } = flowKit({ browser, host, out, asDev, written });
  const until = async (what, test, tries = 60) => {
    for (let i = 0; i < tries; i++) {
      if (await test()) return;
      await new Promise((r) => setTimeout(r, 250));
    }
    fail(typeof what === "function" ? await what() : what);
  };

  // An article of its own, with a photo, formatted text and sections.
  const about = (await asDev("GET", "entries?type=landingPage&limit=20")).items.find((i) => i.sys?.title?.startsWith("About") || i.title?.startsWith("About"))?.id ?? (await asDev("GET", "entries?type=landingPage&site=main&limit=1")).items[0].id;
  const blob = await upload(host, dev, "autumn-fjord.jpg", readFileSync(join(root, "samples/seed/files/autumn-fjord.jpg")), "image/jpeg");
  const image = (await asDev("POST", "entries", { type: "image", locale: "en", fields: { blob: { sha256: blob.sha256, name: "autumn-fjord.jpg" }, alt: "Mountains reflected in a still fjord" } })).entry.id;
  await asDev("POST", `entries/${image}/publish`, {});
  const values = {
    slug: `layers-${Date.now().toString(36)}`,
    heading: "Layering for autumn hikes",
    summary: "Frost in the shade, sun on the summit and rain on the way down.",
    body: md("Autumn in the mountains gives you every season in one day.\n\n## Three layers, three jobs\n\nThe **base layer** moves moisture away from your skin. The mid layer keeps the warmth in. The shell stops wind and rain.\n\nStop for a minute before a long climb and take the mid layer off."),
    publishedOn: "2026-12-14",
    kind: "guide",
    hero: image,
    sections: [
      { key: "shop", type: "hero", fields: { headline: "Built in layers", text: "Every layer we make is designed to work with the others.", callToAction: { kind: "internal", ref: about } } },
      { key: "tester", type: "quote", fields: { text: "I stopped carrying a spare jacket the year I learned to layer.", attribution: "A reader from the west coast" } },
    ],
  };
  const article = (await asDev("POST", "entries", { type: "article", site: "main", locale: "en", fields: values })).entry.id;
  await asDev("POST", `entries/${article}/publish`, {});
  const read = async () => asDev("GET", `entries/${article}?locale=en`);
  const at = (await read()).sys.url;
  const plain = (doc) => JSON.stringify(doc).match(/"text":"[^"]*"/g)?.join(" ") ?? "";

  const start = async (options, keyboard = false) => {
    const a = await open({ storageState, ...options });
    // Marks a page whose overlay has the admin's fields (a timer: this listener is there before the overlay's own).
    await a.context.addInitScript(() =>
      window.addEventListener("message", (e) => {
        if (e.data?.type === "aronia:fields" && e.data.entry !== "-") setTimeout(() => document.documentElement.setAttribute("data-e2e-fields", ""), 0);
      }),
    );
    if (keyboard)
      await a.context.addInitScript(onScreenKeyboard);
    const refreshes = serverCalls(a.page);
    await a.page.goto(`${host}/admin/entries/${article}?locale=en&mode=edit`);
    await a.page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(() => fail("the page on the stage didn't load"));
    const site = a.page.frameLocator('[data-testid="preview-frame"]');
    await site.locator("html[data-aronia-overlay]").waitFor({ timeout: 15_000 }).catch(() => undefined);
    // Closed, whatever an earlier flow left: with the fields beside the page, a press goes to the field there.
    await barReady(a.page).catch(() => fail("the page's entry never opened"));
    if (await a.page.getByTestId("editor-drawer").isVisible()) await a.page.getByTestId("editor-drawer-close").click();
    const surface = a.page.getByTestId("field-surface");
    const named = async (name) => (await a.page.getByRole("dialog", { name }).count()) === 1;
    const kind = () => surface.getAttribute("data-surface");
    const gone = (what) => surface.waitFor({ state: "detached", timeout: 5_000 }).catch(() => fail(what));
    return { ...a, site, surface, named, kind, gone, refreshes };
  };
  /** The first thing done on a page just opened: once, as a person would, when the overlay has heard which fields there are. */
  const opens = async (v, what, act, opened) => {
    await v.site.locator("html[data-e2e-fields]").waitFor({ state: "attached", timeout: 20_000 }).catch(() => fail(`${what}: the admin never told the page its fields`));
    await act();
    await until(what, opened);
  };
  const open1 = (v) => async () => (await v.surface.count()) === 1;
  /** Waits until a box stops changing, and gives it. */
  const still = async (what, read) => {
    let last;
    await until(what, async () => {
      const now = JSON.stringify(await read());
      const same = now === last;
      last = now;
      return same;
    });
    return JSON.parse(last);
  };
  /** Both boxes in the window, and whether the surface leaves the region alone. */
  const overlap = (a, b) => Math.max(0, Math.min(a.x + a.width, b.x + b.width) - Math.max(a.x, b.x)) * Math.max(0, Math.min(a.y + a.height, b.y + b.height) - Math.max(a.y, b.y));
  const photo = (v) => v.site.locator("figure.lead-image");
  const body = (v) => v.site.locator(".article .body");
  const quote = (v) => v.site.locator("blockquote.quote p");

  // 1. Desktop: the photo's field beside it.
  const a = await start({});
  await opens(a, "double-clicking the lead image opened nothing", () => photo(a).dblclick({ position: { x: 60, y: 60 } }), open1(a));
  ok(`double-clicking the lead image opens its field (${await a.kind()})`);
  let outline;
  await until(
    () => `the open field's region has no outline to see: ${JSON.stringify(outline)}`,
    async () => {
      outline = await photo(a).evaluate((el) => ({ style: getComputedStyle(el).outlineStyle, color: getComputedStyle(el).outlineColor, width: getComputedStyle(el).outlineWidth }));
      return outline.style !== "none" && outline.width !== "0px" && !/^(transparent|rgba\(.*, 0\)|.*\/ 0\))$/.test(outline.color);
    },
  );
  await still("the surface over the lead image never came to rest", () => a.surface.boundingBox());
  await shoot(a.page, "image-en-light-desktop");
  ok(`its region is outlined (${outline.width} ${outline.style} ${outline.color})`);
  await check(a.page, a.errors, "the lead image's field over the page (en, light)", { strict: true });
  await a.page.getByTestId("field-surface-done").click();
  await a.gone("Done didn't close the field");
  await until("Done didn't give the page the focus back", () => a.page.getByTestId("preview-frame").evaluate((el) => el === document.activeElement), 12);

  // A section's link, beside it; the popover follows as the page scrolls.
  const link = a.site.locator(".sections a.button");
  await link.scrollIntoViewIfNeeded();
  await link.click({ modifiers: ["Alt"] });
  await until("Alt-click on the section's link opened no field", () => a.surface.count().then((n) => n === 1), 20);
  const boxes = async () => ({ surface: await a.surface.boundingBox(), region: await link.boundingBox() });
  let beside;
  await until(
    () => `the popover covers its region: ${JSON.stringify(beside)}`,
    async () => {
      beside = await still("the popover never came to rest", boxes);
      return overlap(beside.surface, beside.region) === 0;
    },
  );
  if ((await a.kind()) !== "popover") fail(`the section's link opened a ${await a.kind()}, not a popover`);
  await shoot(a.page, "link-en-light-desktop");
  // The popover stays on the stage, which ends at the strip of tools.
  const foot = (await a.page.getByTestId("text-tools").boundingBox()).y;
  await a.site.locator("html").evaluate(() => window.scrollBy(0, -120));
  let moved;
  await until(
    () => `the popover didn't follow its region as the page scrolled: ${JSON.stringify(moved)}`,
    async () => {
      const after = await still("the popover never came to rest after the scroll", boxes);
      moved = { region: Math.round(after.region.y - beside.region.y), surface: Math.round(after.surface.y - beside.surface.y) };
      return moved.region !== 0 && overlap(after.surface, after.region) === 0 && (Math.abs(moved.surface - moved.region) <= 4 || after.surface.y <= 20 || after.surface.y + after.surface.height >= foot - 14);
    },
  );
  ok(`the popover sits beside its region and follows it as the page scrolls (${JSON.stringify(moved)})`);

  // One click on the body: its formatted text, with the form's own editor.
  await body(a).scrollIntoViewIfNeeded();
  await body(a).locator("p").first().click();
  await until("one click on the formatted text didn't switch to its field", () => a.named("Text"), 20);
  const editor = a.surface.locator(".ProseMirror");
  await editor.waitFor({ timeout: 15_000 });
  await until("the formatted text's editor didn't get the focus", () => editor.evaluate((el) => el.contains(document.activeElement)), 20);
  await a.page.waitForTimeout(400);
  await shoot(a.page, "formatted-text-en-light-desktop");
  await check(a.page, a.errors, "formatted text over the page (en, light)", { strict: true });
  // Its tools are in the strip over the bar, under the popover and never behind it.
  const [strip, popover] = [await a.page.getByTestId("text-tools").getByRole("toolbar").boundingBox(), await a.surface.boundingBox()];
  if (strip === null || popover === null || popover.y + popover.height > strip.y) fail(`the field over the page reaches the strip of tools: ${JSON.stringify([popover, strip])}`);
  // One Escape closes only the open menu (the / and @ menus), not the field and not with its question: in a real
  // browser the menu's marker is gone before the surface's handler runs unless it reads it on the way down.
  for (const typed of [" /", " @"]) {
    await a.page.keyboard.type(typed, { delay: 15 });
    const menu = a.page.getByTestId("slash-menu");
    await menu.waitFor({ timeout: 10_000 }).catch(() => fail(`${typed.trim()} over the page didn't open its menu`));
    await a.page.keyboard.press("Escape");
    await menu.waitFor({ state: "detached", timeout: 5_000 }).catch(() => fail(`Escape didn't close the ${typed.trim()} menu over the page`));
    if ((await a.surface.count()) !== 1) fail(`Escape in the ${typed.trim()} menu closed the field over the page`);
    if ((await a.page.getByTestId("field-surface-question").count()) !== 0) fail(`Escape in the ${typed.trim()} menu asked about the field`);
  }
  ok("one Escape closes the / and @ menus in a field over the page without closing or asking");
  await a.page.keyboard.press("Control+End");
  await a.page.keyboard.type(" Put it back on at the top.", { delay: 15 });
  await until(async () => `the formatted text typed over the page was never saved: ${plain((await read()).fields.body)}`, async () => plain((await read()).fields.body).includes("Put it back on at the top."));
  await until("the page didn't show the formatted text saved", async () => (await body(a).textContent())?.includes("Put it back on at the top."), 60);
  const kindWhileTyping = await a.kind();
  await a.page.keyboard.press("Escape");
  const question = a.page.getByTestId("field-surface-question");
  await question.waitFor({ timeout: 5_000 }).catch(() => fail("Escape with changes didn't ask"));
  if (!(await a.page.getByTestId("field-surface-keep").evaluate((el) => el === document.activeElement))) fail("Keep changes isn't focused first");
  if ((await a.page.getByRole("dialog").count()) !== 1) fail("the question opened a second dialog");
  await shoot(a.page, "escape-asks-en-light-desktop");
  await check(a.page, a.errors, "Escape's question (en, light)", { strict: true });
  await a.page.keyboard.press("Escape");
  await question.waitFor({ state: "detached", timeout: 5_000 }).catch(() => fail("Escape again didn't go back to editing"));
  await until("going on didn't put the focus back in the text", () => editor.evaluate((el) => el.contains(document.activeElement)), 20);
  await a.page.keyboard.press("Escape");
  await a.page.getByTestId("field-surface-undo-close").click();
  await a.gone("Undo changes in the question didn't close the field");
  await until(async () => `Undo changes didn't take the typing back: ${plain((await read()).fields.body)}`, async () => !plain((await read()).fields.body).includes("Put it back on at the top."));
  ok(`formatted text is edited over the page (a ${kindWhileTyping}) and saved; Escape asks with Keep focused, Escape again goes on, Undo changes puts back what it held`);

  // Undo beside another writer: one field of an item each, then both the same one.
  const own = (await read()).fields.sections.find((s) => s.key === "tester").fields;
  const tester = async () => (await read()).fields.sections.find((s) => s.key === "tester")?.fields;
  const unsettled = () => a.surface.getByTestId("field-refused").count();
  await quote(a).scrollIntoViewIfNeeded();
  await quote(a).click({ modifiers: ["Alt"] });
  await until("Alt-click on the quote opened no field", () => a.surface.count().then((n) => n === 1), 20);
  await a.page.getByTestId("field-surface-widen").click();
  await until("the whole list didn't open", () => a.named("Sections"), 20);
  const spoken = a.surface.locator('[data-path="sections[k:tester].text"]').locator("textarea, input").first();
  if (!(await spoken.isVisible().catch(() => false))) await a.surface.locator('[data-item-path="sections[k:tester]"] button[aria-expanded="false"]').first().click();
  await spoken.fill("I stopped carrying a spare jacket.");
  await until("what was typed in the list was never saved", async () => (await tester())?.text === "I stopped carrying a spare jacket.");
  await asDev("PATCH", `entries/${article}`, { locale: "en", set: { "sections[k:tester].attribution": "A reader in the north" }, ops: [{ op: "remove", path: "sections", key: "shop" }] });
  await a.page.getByTestId("field-surface-undo").click();
  await until(async () => `Undo beside another writer left ${JSON.stringify(await tester())}`, async () => (await tester())?.text === own.text);
  const left = await read();
  if ((await tester()).attribution !== "A reader in the north" || left.fields.sections.some((s) => s.key === "shop")) fail(`Undo changed what someone else wrote: ${JSON.stringify(left.fields.sections)}`);
  if ((await unsettled()) !== 0) fail("Undo beside another writer was refused");
  await spoken.fill("Mine.");
  await until("what was typed after Undo was never saved", async () => (await tester())?.text === "Mine.");
  await a.page.getByTestId("field-surface-undo").waitFor({ timeout: 5_000 });
  await asDev("PATCH", `entries/${article}`, { locale: "en", set: { "sections[k:tester].text": "Theirs." } });
  // The open form reads the draft again every 30 seconds.
  await until("someone else's text never showed in the open field", async () => (await spoken.inputValue()) === "Theirs.", 180);
  if ((await a.page.getByTestId("field-surface-undo").count()) !== 0) fail("Undo is offered over someone else's text");
  await shoot(a.page, "second-writer-en-light-desktop");
  await a.page.keyboard.press("Escape");
  await a.gone("Escape asked about someone else's change");
  if ((await tester()).text !== "Theirs.") fail("closing the field changed someone else's text");
  await asDev("PATCH", `entries/${article}`, { locale: "en", set: { sections: values.sections } });
  ok("Undo takes back the person's own change in a list: what someone else wrote in the same item, and the one they removed, stay; over the same text it isn't offered");
  await a.page.reload();
  await a.page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 });
  await a.page.getByTestId("editor-drawer-toggle").waitFor({ timeout: 15_000 });

  // Something typed that isn't a value yet: Done asks, and nothing is lost unasked.
  const button = a.site.locator(".sections a.button");
  await button.scrollIntoViewIfNeeded();
  await opens(a, "Alt-click on the section's link opened no field", () => button.click({ modifiers: ["Alt"] }), open1(a));
  await a.surface.getByRole("radio").last().check();
  const href = a.surface.locator('input[type="url"]');
  await href.fill("javascript:");
  await a.page.getByTestId("field-surface-done").click();
  await question.waitFor({ timeout: 5_000 }).catch(() => fail("Done dropped what wasn't finished without asking"));
  await until("going on isn't the first answer", () => a.page.getByTestId("field-surface-go-on").evaluate((el) => el === document.activeElement), 12);
  await shoot(a.page, "unfinished-en-light-desktop");
  await question.getByTestId("field-surface-go-on").click();
  const held = await a.page.evaluate(() => !window.dispatchEvent(new Event("beforeunload", { cancelable: true })));
  if (!held) fail("closing the tab over what isn't finished asks nothing");
  // The browser asks there; going on to another mode, the admin does, once.
  await a.page.getByTestId("editor-mode-browse").click();
  const leaving = a.page.getByTestId("unfinished-dialog");
  await leaving.waitFor({ timeout: 5_000 }).catch(() => fail("another mode dropped what wasn't finished without asking"));
  if ((await question.count()) !== 0) fail("another mode over what isn't finished asks twice");
  await check(a.page, a.errors, "the question over what isn't finished (en, light)", { strict: true });
  await leaving.getByRole("button", { name: "Continue editing" }).click();
  await leaving.waitFor({ state: "detached", timeout: 5_000 });
  if ((await href.inputValue()) !== "javascript:") fail("going on lost what was typed");
  await a.page.getByTestId("field-surface-done").click();
  await a.page.getByTestId("field-surface-keep").click();
  await a.gone("Close without it didn't close the field");
  ok("Done asks before it drops something typed that isn't a value yet");

  // A list item through its type's fields, its whole list, and an Escape that only closes a menu.
  await quote(a).scrollIntoViewIfNeeded();
  await quote(a).click({ modifiers: ["Alt"] });
  await until("Alt-click on the quote opened no field", () => a.surface.count().then((n) => n === 1), 20);
  const widen = a.page.getByTestId("field-surface-widen");
  await widen.waitFor({ timeout: 5_000 });
  await a.page.waitForTimeout(300);
  await shoot(a.page, "list-item-en-light-desktop");
  await widen.click();
  await until("the whole list didn't open", () => a.named("Sections"), 20);
  await a.page.waitForTimeout(500);
  await shoot(a.page, "whole-list-en-light-desktop");
  await check(a.page, a.errors, "a whole list over the page (en, light)", { strict: true });
  const add = a.surface.getByRole("button", { name: /^Add/ }).last();
  await add.click();
  const menu = a.page.getByRole("menu");
  if (await menu.waitFor({ timeout: 3_000 }).then(() => true, () => false)) {
    await a.page.keyboard.press("Escape");
    await menu.waitFor({ state: "detached", timeout: 5_000 });
    if ((await a.surface.count()) !== 1 || (await question.count()) !== 0) fail("an Escape that closed a menu reached the surface");
    ok("an Escape that closes a menu inside leaves the field open and asks nothing");
  } else fail("the list's Add opened no menu");
  await until("closing the menu didn't give the focus back to the list", () => a.surface.evaluate((el) => el.contains(document.activeElement)), 20);
  await a.page.keyboard.press("Escape");
  await a.gone("Escape with nothing changed didn't close the field");

  // Plain text stays in place; a click elsewhere on the page closes what is open.
  const heading = a.site.locator("h1").first();
  await heading.scrollIntoViewIfNeeded();
  await heading.dblclick();
  await until("double-clicking the heading didn't start an edit in place", async () => (await a.site.locator("[data-aronia-editing]").count()) === 1, 20);
  if ((await a.surface.count()) !== 0) fail("plain text opened over the page on a desktop");
  await a.page.keyboard.press("Escape");
  await a.site.locator("[data-aronia-editing]").waitFor({ state: "detached", timeout: 5_000 });
  await photo(a).dblclick({ position: { x: 60, y: 60 } });
  await a.surface.waitFor({ timeout: 10_000 });
  if ((await a.kind()) === "popover") {
    await a.site.locator(".article-header .byline, header").first().click({ position: { x: 4, y: 4 } });
    await a.gone("a click elsewhere on the page didn't close the field");
  } else {
    // In a dialog over the photo, a press within half a second counts as the double press's second (secondPress.ts).
    await a.page.waitForTimeout(600);
    await a.page.getByTestId("field-surface-done").click();
    await a.gone("Done didn't close the photo's field");
  }
  ok("plain text is still edited in place; a click elsewhere on the page closes the field");
  // All fields from the open field: the drawer, at the same field, the page still there.
  const pageBefore = await a.page.getByTestId("preview-frame").evaluate((el) => ((el.__e2e = "same"), el.src));
  await quote(a).scrollIntoViewIfNeeded();
  await quote(a).click({ modifiers: ["Alt"] });
  await until("Alt-click on the quote opened no field", open1(a), 20);
  await a.page.getByTestId("field-surface-fields").click();
  await a.gone("All fields left the field open over the page");
  await until("All fields didn't take the focus to the field in the drawer", () => a.page.getByTestId("editor-drawer").evaluate((el) => el.contains(document.activeElement) && document.activeElement.closest('[data-path^="sections"], [data-item-path^="sections"]') !== null), 20);
  await a.page.waitForTimeout(300);
  await shoot(a.page, "all-fields-en-light-desktop");
  if ((await a.page.getByTestId("preview-frame").evaluate((el) => (el.__e2e === "same" ? el.src : null))) !== pageBefore) fail("a field opened over the page made the page's frame anew");
  await a.page.getByTestId("editor-drawer-close").click();
  ok("All fields goes on in the drawer at the same field, and the frame is the one it was throughout");
  await cspCheck(a.page, "the field over the page (en, light)", a.errors);
  await a.context.close();

  // 2. A window without room beside the photo: a dialog.
  const small = await start({ viewport: { width: 900, height: 620 } });
  await photo(small).scrollIntoViewIfNeeded();
  await opens(small, "double-clicking the lead image in a small window opened nothing", () => photo(small).dblclick({ position: { x: 60, y: 60 } }), open1(small));
  await until(async () => `a region that fills the window opened a ${await small.kind()}, not a dialog`, async () => (await small.kind()) === "dialog", 20);
  await small.page.waitForTimeout(500);
  await shoot(small.page, "dialog-en-light");
  await check(small.page, small.errors, "a field in a dialog over the page (en, light)", { strict: true });
  await small.page.keyboard.press("Escape");
  await small.gone("Escape didn't close the dialog");
  ok("a region that fills the window opens its field in a dialog");
  // A double press with a mouse: the first press draws the dialog, and the second lands on what is there by then.
  const words = body(small).locator("p").first();
  for (const between of [60, 120, 200]) {
    await words.scrollIntoViewIfNeeded();
    const line = await still("the text never came to rest", () => words.boundingBox());
    const [x, y] = [line.x + 30, line.y + line.height / 2];
    await small.page.mouse.click(x, y);
    await small.page.waitForTimeout(between);
    await small.page.mouse.click(x, y);
    await small.page.waitForTimeout(700);
    if ((await small.surface.count()) !== 1) fail(`the second press, ${between} ms after the first, closed the field it opened`);
    if ((await small.kind()) !== "dialog") fail(`the text opened in a ${await small.kind()}, not a dialog`);
    await small.page.mouse.click(4, 4);
    await small.gone("a press outside the dialog didn't close it");
    await small.page.waitForTimeout(600);
  }
  ok("a double press keeps the dialog it opened; a press outside later closes it");
  // Dragging over words opens nothing.
  const over = await still("the text never came to rest", () => words.boundingBox());
  await small.page.mouse.move(over.x + 4, over.y + over.height / 2);
  await small.page.mouse.down();
  for (let x = 14; x <= 94; x += 16) {
    await small.page.mouse.move(over.x + x, over.y + over.height / 2);
    await small.page.waitForTimeout(40);
  }
  await small.page.mouse.up();
  await small.page.waitForTimeout(700);
  if ((await small.surface.count()) !== 0) fail("dragging over the text to select it opened its field");
  ok("dragging over formatted text opens no field");
  await small.context.close();

  // 3. A phone, by touch.
  const p = await start({ device: "phone" }, true);
  const frame = p.page.getByTestId("preview-frame");
  await photo(p).scrollIntoViewIfNeeded();
  await opens(p, "a tap on the photo opened nothing", () => photo(p).tap(), open1(p));
  if ((await p.kind()) !== "drawer") fail(`a phone opened a ${await p.kind()}`);
  await until("the drawer itself doesn't have the focus on opening", () => p.surface.evaluate((el) => el === document.activeElement));
  const height = p.page.viewportSize().height;
  const drawer = async () => p.surface.boundingBox();
  // The page scrolls the region into view after the drawer is there, later on a busy machine: waited for, not slept for.
  const seen = async (locator, what) => {
    let wrong;
    let last;
    for (const deadline = Date.now() + 15_000; ; await new Promise((r) => setTimeout(r, 100))) {
      const [d, r] = [await drawer(), await locator.boundingBox()];
      const visible = Math.min(r.y + r.height, d.y) - Math.max(r.y, 0);
      wrong =
        d.height > height / 2 + 2 ? `${what}: the drawer is ${d.height} px of ${height}`
        : visible < Math.min(r.height, 60) - 2 ? `${what}: the region isn't in view above the drawer (${JSON.stringify({ d, r, frame: await locator.evaluate(() => ({ height: innerHeight, y: scrollY, page: document.documentElement.scrollHeight })) })})`
        : null;
      // Two good readings the same: not a box on its way through.
      const reading = wrong === null ? JSON.stringify([d, r]) : null;
      if (reading !== null && reading === last) return;
      last = reading;
      if (Date.now() > deadline) fail(wrong ?? `${what}: the drawer and the region never came to rest`);
    }
  };
  await seen(photo(p), "the photo's drawer");
  await shoot(p.page, "drawer-en-light-phone");
  await check(p.page, p.errors, "the drawer on a phone (en, light)", { strict: true });
  ok("on a phone a tap opens a drawer of at most half the height with the photo in view above it");

  // Plain text on one tap, its inputs large enough for iOS, and the keyboard.
  await p.site.locator("p.summary").tap();
  await until("one tap on the summary didn't switch the drawer to it", () => p.named("Summary"), 20);
  const input = p.surface.locator("textarea, input").first();
  const size = await input.evaluate((el) => parseFloat(getComputedStyle(el).fontSize));
  if (size < 16) fail(`the drawer's input is ${size} px: iOS zooms in on it`);
  await input.tap();
  await p.page.evaluate(() => window.__keyboard(320));
  let standing;
  await until(
    () => `the drawer doesn't stand on the keyboard in at most half of what is left: ${JSON.stringify(standing)} of ${height - 320}`,
    async () => {
      standing = await drawer();
      return Math.abs(standing.y + standing.height - (height - 320)) <= 2 && standing.height <= (height - 320) / 2 + 2;
    },
  );
  await shoot(p.page, "drawer-keyboard-text-en-light-phone");
  await input.fill("Three layers for every season in one day.");
  await until("what was typed in the drawer was never saved", async () => (await read()).fields.summary === "Three layers for every season in one day.");
  await until("the page doesn't show what was typed in the drawer", async () => (await p.site.locator("p.summary").textContent())?.includes("Three layers for every season"), 40);
  await p.page.keyboard.press("Escape");
  await p.page.getByTestId("field-surface-question").waitFor({ timeout: 5_000 });
  await p.page.waitForTimeout(300);
  await shoot(p.page, "escape-asks-en-light-phone");
  await p.page.getByTestId("field-surface-undo-close").tap();
  await p.gone("Undo changes didn't close the drawer");
  await until("Undo changes in the drawer didn't put the summary back", async () => (await read()).fields.summary === values.summary);
  await p.page.evaluate(() => window.__keyboard(0));
  await until("closing the drawer didn't give the page the focus back", () => frame.evaluate((el) => el === document.activeElement), 20);

  // Formatted text takes what the keyboard leaves.
  // The page's refresh after the change taken back puts it where it was scrolled: finished before it is scrolled here.
  await p.refreshes.settled("the page after Undo changes in the drawer");
  await body(p).scrollIntoViewIfNeeded();
  await body(p).locator("p").first().tap();
  await until("a tap on the formatted text didn't open it", () => p.named("Text"), 20);
  const text = p.surface.locator(".ProseMirror");
  await text.waitFor({ timeout: 15_000 });
  await p.page.waitForTimeout(600);
  await seen(body(p), "the formatted text's drawer");
  await shoot(p.page, "drawer-formatted-text-en-light-phone");
  await text.tap();
  await p.page.evaluate(() => window.__keyboard(320));
  let full;
  await until(
    () => `with the keyboard formatted text takes only ${full.height} px of ${height - 320}`,
    async () => {
      full = await drawer();
      return full.height >= (height - 320) * 0.9;
    },
  );
  await shoot(p.page, "drawer-keyboard-en-light-phone");
  await check(p.page, p.errors, "formatted text over the keyboard on a phone (en, light)", { strict: true });

  // The link picker's sheet over the drawer, with the keyboard and without: the words it links stand over it.
  await text.evaluate((root) => {
    const at = document.createTreeWalker(root.querySelector("p"), NodeFilter.SHOW_TEXT).nextNode();
    getSelection().setBaseAndExtent(at, 0, at, 6);
  });
  await p.page.waitForTimeout(80);
  await p.surface.getByRole("toolbar").getByRole("button", { name: "Link", exact: true }).tap();
  await p.page.getByTestId("link-picker").getByRole("option").first().waitFor({ timeout: 10_000 });
  for (const [keys, name] of [[320, "drawer-link-picker-keyboard-en-light-phone"], [0, "drawer-link-picker-en-light-phone"]]) {
    await p.page.evaluate((px) => window.__keyboard(px), keys);
    let hides;
    await until(() => `the link picker over a field's drawer, with ${keys} px of keyboard: ${hides}`, async () => (hides = await sheetHides(p.page)) === null, 20);
    await p.page.waitForTimeout(400);
    await shoot(p.page, name);
  }
  await p.page.getByTestId("link-picker").getByRole("button", { name: "Close" }).tap();
  await p.page.getByTestId("link-picker").waitFor({ state: "detached", timeout: 5_000 });
  await until("the drawer didn't come back down after the link picker", async () => { const d = await drawer(); return Math.abs(d.y + d.height - height) <= 2; }, 20);

  // The handle: tapped taller and smaller, dragged up, dragged down twice (smaller, closed).
  const handle = p.page.getByTestId("field-drawer-handle");
  const tall = async () => (await drawer()).height > height * 0.9;
  await handle.tap();
  await until("the handle didn't make the drawer taller", tall, 20);
  await shoot(p.page, "drawer-tall-en-light-phone");
  await handle.tap();
  await until("the handle didn't make the drawer smaller again", async () => !(await tall()), 20);
  const swipe = async (by) => {
    await still("the drawer never came to rest before a swipe", drawer);
    const box = await handle.boundingBox();
    const [x, y] = [box.x + box.width / 2, box.y + box.height / 2];
    const cdp = await p.context.newCDPSession(p.page);
    await cdp.send("Input.dispatchTouchEvent", { type: "touchStart", touchPoints: [{ x, y }] });
    for (let i = 1; i <= 6; i++) await cdp.send("Input.dispatchTouchEvent", { type: "touchMove", touchPoints: [{ x, y: y + (by * i) / 6 }] });
    // Held still before it lifts: a fling would swallow the next tap.
    await p.page.waitForTimeout(150);
    await cdp.send("Input.dispatchTouchEvent", { type: "touchMove", touchPoints: [{ x, y: y + by }] });
    await cdp.send("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
  };
  await swipe(-120);
  await until("dragging the handle up didn't make the drawer taller", tall);
  await swipe(150);
  await until("dragging the handle down didn't make the drawer smaller", async () => !(await tall()));
  await swipe(150);
  await p.gone("swiping down didn't close the drawer");
  ok("plain text and formatted text in the drawer, standing on the keyboard; the handle taps and drags it taller, smaller and closed");

  // A link is selected by the first tap and followed by the second.
  const cta = p.site.locator(".sections a.button");
  await cta.scrollIntoViewIfNeeded();
  await cta.tap();
  await until("a tap on a link opened no field", open1(p), 20);
  if ((await frame.getAttribute("data-showing")) !== at) fail("the first tap on a link followed it");
  await p.page.waitForTimeout(300);
  await shoot(p.page, "link-en-light-phone");
  await cta.tap();
  await until("the second tap on a link didn't follow it", async () => (await frame.getAttribute("data-showing")) !== at, 40);
  ok("a tap on a link selects its field, and the next one follows it");
  await cspCheck(p.page, "the drawer on a phone (en, light)", p.errors);
  await p.context.close();

  // 4. Norwegian and dark, with less motion, on both; a phone on its side.
  const nb = await start({ lang: "nb", theme: "dark", reducedMotion: "reduce" });
  await quote(nb).scrollIntoViewIfNeeded();
  await opens(nb, "Alt-click on the quote opened no field (nb, dark)", () => quote(nb).click({ modifiers: ["Alt"] }), open1(nb));
  await nb.page.getByTestId("field-surface-widen").click();
  await nb.page.waitForTimeout(500);
  await shoot(nb.page, "whole-list-nb-dark-desktop");
  await check(nb.page, nb.errors, "a list over the page (nb, dark)", { strict: true });
  await nb.context.close();
  for (const [name, options] of [["phone", { device: "phone" }], ["phone-side", { viewport: { width: 844, height: 390 } }]]) {
    const n = name === "phone" ? await start({ lang: "nb", theme: "dark", reducedMotion: "reduce", ...options }, true) : await start({ lang: "nb", theme: "dark", ...options, touch: true }, true);
    await photo(n).scrollIntoViewIfNeeded();
    await opens(n, `a tap opened nothing (${name}, nb, dark)`, () => photo(n).tap(), open1(n));
    if ((await n.kind()) !== "drawer") fail(`${name}: opened a ${await n.kind()}`);
    await n.page.waitForTimeout(700);
    await shoot(n.page, `drawer-nb-dark-${name}`);
    await check(n.page, n.errors, `the drawer (${name}, nb, dark)`, { strict: true });
    await n.context.close();
  }
  ok("in Norwegian and dark, with reduced motion, and on a phone on its side: axe and CSP clean");

  // 5. Two texts to decide between, at their places on the page: a changeset changed the heading, the summary and the kind,
  // and other values were published meanwhile. Then an earlier version on the stage, as its page was.
  const rewrite = (await asDev("POST", "changesets", { title: "Autumn rewrite" })).id;
  await asDev("PATCH", `entries/${article}`, { changeset: rewrite, locale: "en", set: { heading: "Dress in layers this autumn", summary: "Three layers, and when to take each one off." } });
  await asDev("PATCH", `entries/${article}`, { locale: "en", set: { heading: "Layers for a hike in autumn", summary: "What to wear when the day starts with frost." } });
  await asDev("POST", `entries/${article}/publish`, {});
  const inIt = async () => (await asDev("GET", `entries/${article}?locale=en&changeset=${rewrite}`)).fields;
  for (const [name, options] of [["desktop", { viewport: { width: 1440, height: 900 } }], ["small", { viewport: { width: 1024, height: 768 } }], ["phone", { device: "phone" }]]) {
    const d = await start({ ...options });
    await d.page.goto(`${host}/admin/entries/${article}?locale=en&changeset=${rewrite}&mode=browse`);
    await d.page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 });
    const decide = d.page.getByTestId("editor-decide");
    await decide.getByText("2 to resolve").first().waitFor({ timeout: 15_000 }).catch(() => fail(`the bar doesn't say that two fields wait to be decided (${name})`));
    await decide.click();
    const marker = d.surface.getByTestId("field-marker");
    await marker.waitFor({ timeout: 15_000 }).catch(() => fail(`the first field to decide didn't open over the page (${name})`));
    await marker.getByText("Layers for a hike in autumn").waitFor({ timeout: 5_000 });
    await d.page.waitForTimeout(700);
    await shoot(d.page, `decide-en-light-${name}`);
    await check(d.page, d.errors, `a decision over the page (${name}, en, light)`, { strict: true });
    if (name === "phone") {
      await marker.getByRole("button", { name: "Use published" }).click();
      await until("Take theirs didn't write the published heading", async () => (await inIt()).heading === "Layers for a hike in autumn");
      await marker.getByText("What to wear when the day starts with frost.").waitFor({ timeout: 15_000 }).catch(() => fail("the next field to decide didn't follow"));
      // A key decides nothing. A third text does, once it is Done.
      const summary = d.surface.getByRole("textbox", { name: /^Summary/ });
      await summary.fill("T");
      await until("what was typed isn't saved", async () => (await inIt()).summary === "T");
      if (!(await marker.isVisible()) || !(await decide.textContent()).includes("1")) fail(`one key decided between the two texts: the bar says "${await decide.textContent()}", the field "${await d.surface.innerText()}"`);
      if (!(await summary.evaluate((el) => el === document.activeElement))) fail("the focus left the field as it was typed in");
      await summary.fill("Two layers are enough in autumn.");
      await d.surface.getByRole("button", { name: "Done", exact: true }).click();
      await d.surface.waitFor({ state: "detached", timeout: 15_000 });
      if ((await inIt()).summary !== "Two layers are enough in autumn.") fail("Done didn't keep the third text");
      await until("the bar still asks for a decision", async () => (await decide.count()) === 0);
    }
    await d.context.close();
  }
  ok("the bar led to each field with two texts, over the page on a desktop, a small screen and a phone; Take theirs, then a third text and Done");
  const view = await asDev("GET", `changesets/${rewrite}`);
  await asDev("POST", `changesets/${rewrite}/publish`, { contentHash: view.contentHash });
  for (const [name, options] of [["desktop", { viewport: { width: 1440, height: 900 } }], ["phone", { device: "phone" }]]) {
    const v = await start({ ...options });
    await openDrawer(v.page, "history");
    // The version the changeset replaced: its page is the changeset's side before.
    await v.page.locator('[data-testid="history-versions"] li[data-kind="published"]').nth(1).getByTestId("history-pick").click();
    const stage = v.page.getByTestId("version-stage");
    const old = stage.frameLocator("iframe");
    await old.getByText("What to wear when the day starts with frost.").first().waitFor({ timeout: 30_000 }).catch(() => fail(`the earlier version's page isn't on the stage (${name})`));
    await until("what differs isn't marked on the version's page", async () => (await v.page.getByTestId("version-note").innerText()).includes("Differences from your current draft are highlighted."), 40);
    await v.page.waitForTimeout(700);
    await shoot(v.page, `version-page-en-light-${name}`);
    await check(v.page, v.errors, `an earlier version's page (${name}, en, light)`, { strict: true });
    await v.page.getByTestId("version-close").focus();
    await v.page.keyboard.press("Enter");
    await stage.waitFor({ state: "detached", timeout: 10_000 });
    await until("the keyboard's place was lost on the way back to the draft", () => v.page.evaluate(() => document.activeElement !== null && document.activeElement !== document.body), 20);
    await v.context.close();
  }
  ok("the version a changeset replaced showed on its page, with what differs marked");

  // 6. Someone else (the local developer; an earlier flow disables Kari) has the article open: its fields show read-only, with why.
  await asDev("POST", `entries/${article}/leases`, { locale: "en", takeOver: true });
  const h = await start({ theme: "dark" });
  await body(h).scrollIntoViewIfNeeded();
  await opens(h, "a held entry's field didn't open to be read", () => body(h).locator("p").first().dblclick(), open1(h));
  const lease = h.surface.getByTestId("field-surface-lease");
  await lease.waitFor({ timeout: 5_000 }).catch(() => fail("a held entry's field doesn't say who has it"));
  await h.page.waitForTimeout(400);
  await shoot(h.page, "held-en-dark-desktop");
  await check(h.page, h.errors, "a held entry's field (en, dark)", { strict: true });
  ok("an entry someone else is editing shows its field read-only, with who has it");

  // Taken over there, and taken back by the other while the person writes: no word goes, and the field says so itself.
  await lease.getByRole("button", { name: /^Take (over|back)$/ }).click();
  await lease.waitFor({ state: "detached", timeout: 15_000 }).catch(() => fail("taking over in the field didn't unlock it"));
  const typing = h.surface.locator('.ProseMirror[contenteditable="true"]');
  await typing.waitFor({ timeout: 15_000 });
  await typing.click();
  await h.page.keyboard.press("Control+End");
  await h.page.keyboard.type(" Pack it last.", { delay: 15 });
  await until("what was typed after taking over was never saved", async () => plain((await read()).fields.body).includes("Pack it last."));
  await asDev("POST", `entries/${article}/leases`, { locale: "en", takeOver: true });
  await h.page.evaluate(() => document.dispatchEvent(new Event("visibilitychange")));
  await h.page.keyboard.type(" It is the first thing you need.", { delay: 60 });
  await lease.waitFor({ timeout: 15_000 }).catch(() => fail("the open field doesn't say it was taken over"));
  await h.page.keyboard.type(" Rain comes fast.", { delay: 15 });
  const all = "It is the first thing you need. Rain comes fast.";
  if (!(await h.surface.locator(".ProseMirror").textContent()).includes(all)) fail("words typed around the takeover are gone from the field");
  await until("what was typed after the takeover isn't in the history", async () => {
    const { items } = await asDev("GET", `entries/${article}/versions?locale=en&kind=checkpoint`);
    for (const v of items) if (plain((await asDev("GET", `entries/${article}/versions/${v.id}`)).fields.body).includes(all)) return true;
    return false;
  });
  await lease.getByText("saved in History", { exact: false }).waitFor({ timeout: 5_000 }).catch(() => fail("the field doesn't say its words are in the history"));
  await lease.getByRole("button", { name: /^Copy/ }).waitFor({ timeout: 5_000 });
  await h.page.waitForTimeout(400);
  await shoot(h.page, "taken-over-en-dark-desktop");
  await check(h.page, h.errors, "a field taken over while it is written in (en, dark)", { strict: true });
  await h.context.close();
  ok("a field taken over while the person writes keeps every word, puts them in the history and says so");
  return written;
}

/**
 * M22-B: the admin assistant. On the scripted model (scripts/assistant-model.mjs, an OpenAI-compatible endpoint on
 * loopback): the panel's Assistant tab opened beside the editor, a request streamed with its tool rows, the changeset
 * its first write made (its card, the offer to work in it, the form following), a delete confirmed with Apply, the
 * conversation kept across a reload, the changeset's page from the card, Norwegian and dark, phone width, and New
 * conversation abandoning the changeset. With `live` (a real model, E2E_ASSISTANT_LIVE=1) the requests are a person's
 * and only what any model must do is checked. Screenshots in artifacts/admin-shots/m22-b/ (m22-b-live/).
 */
export async function m22bFlow({ browser, host, storageState, out, dev, article, live = false }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open, check, shoot } = flowKit({ browser, host, out, asDev, written });
  const until = async (what, test, tries = 80) => {
    for (let i = 0; i < tries; i++) {
      if (await test()) return;
      await new Promise((r) => setTimeout(r, 250));
    }
    fail(typeof what === "function" ? await what() : what);
  };
  // A real model takes its time; the scripted one answers at once.
  const turnTries = live ? 1600 : 160;
  // A published page for the assistant to delete (it asks first).
  const slug = `old-winter-exhibition-${Date.now().toString(36)}`;
  const home = (await asDev("GET", "entries?type=landingPage&site=main&limit=1")).items[0]?.id ?? fail("no front page");
  const old = (await asDev("POST", "entries", { type: "landingPage", site: "main", parent: home, locale: "en", target: "shared", fields: { slug, heading: "Old winter exhibition" } })).entry.id;
  await asDev("POST", `entries/${old}/publish`, {});
  const sharedSummary = (await asDev("GET", `entries/${article}?locale=en`)).fields.summary;
  const kept = (page) =>
    page.evaluate(() => {
      const out = [];
      for (let i = 0; i < sessionStorage.length; i++) {
        const key = sessionStorage.key(i);
        if (key?.startsWith("aronia:assistant:") || key === "aronia:working-in") out.push([key, sessionStorage.getItem(key)]);
      }
      return out;
    });
  const conversation = async (page) => {
    const entry = (await kept(page)).find(([key]) => key.startsWith("aronia:assistant:"));
    return entry ? JSON.parse(entry[1]) : null;
  };
  const turnEnded = (panel) => async () => (await panel.getByRole("log").getAttribute("aria-busy")) === "false" && (await panel.getByTestId("assistant-stop").count()) === 0;
  const describePanel = async (panel) => (await panel.innerText().catch(() => "")).slice(0, 1500);

  // 1. The editor on the article; the assistant's tab in the panel, focus in its box.
  const a = await open({ lang: "en", theme: "light", device: "desktop", storageState });
  a.page.setDefaultTimeout(live ? 300_000 : 30_000);
  await a.page.goto(live ? `${host}/admin/` : `${host}/admin/entries/${article}?locale=en&mode=edit`);
  const button = a.page.getByTestId("panel-tab-assistant");
  await button.waitFor({ timeout: 30_000 }).catch(() => fail("the panel has no Assistant tab (is the assistant on, and does Ola hold assistant.use?)"));
  await button.click();
  const panel = a.page.getByTestId("assistant-panel");
  await panel.waitFor();
  const box = panel.getByTestId("assistant-box");
  await until("opening the panel didn't put the focus in its box", () => box.evaluate((el) => el === document.activeElement), 20);
  await check(a.page, a.errors, "the assistant's panel (en, light)");
  await shoot(a.page, "empty-en-light-desktop");
  ok("the Assistant tab opens in the panel beside the page, focus in its box; axe and CSP clean");

  // 2. A request: streamed, its tool rows, then the answer; the first write made the conversation's changeset.
  await box.fill(live ? "Make the intro of the newest article shorter." : "Make the summary of this article shorter");
  await box.press("Enter");
  await panel.getByTestId("assistant-tool").first().waitFor({ timeout: live ? 300_000 : 30_000 }).catch(async () => fail(`no tool row while the turn ran: ${await describePanel(panel)}`));
  await shoot(a.page, "working-en-light-desktop");
  await until(async () => `the turn didn't end: ${await describePanel(panel)}`, turnEnded(panel), turnTries);
  if ((await panel.getByTestId("assistant-text").count()) === 0) fail(`the turn ended without an answer: ${await describePanel(panel)}`);
  const first = await conversation(a.page);
  const cs = first?.changeset?.id ?? null;
  if (!live) {
    if (cs === null) fail(`the first write made no changeset: ${await describePanel(panel)}`);
    const inChangeset = (await asDev("GET", `entries/${article}?locale=en&changeset=${cs}`)).fields.summary;
    if (inChangeset === sharedSummary) fail("the assistant's update didn't reach its changeset's draft");
    if ((await asDev("GET", `entries/${article}?locale=en`)).fields.summary !== sharedSummary) fail("the assistant's update changed the shared draft");
    const rows = await panel.getByTestId("assistant-tool").allInnerTexts();
    if (!rows.some((r) => r.includes("Updated"))) fail(`no Updated row: ${rows.join(" | ")}`);
    ok(`the request streamed (${rows.length} tool rows), the update went into the conversation's changeset ${cs}, the shared draft untouched`);
  } else {
    ok(`the model answered (${(await panel.getByTestId("assistant-tool").count())} tool rows; changeset ${cs ?? "none yet"})`);
  }
  if (cs !== null) {
    await panel.getByTestId("assistant-changeset").waitFor();
    await shoot(a.page, "answered-en-light-desktop");
    await check(a.page, a.errors, "the assistant after a turn (en, light)");
  }

  // 3. Work in it: the tab's edits go to the changeset, and the form shows the assistant's change.
  if (!live && cs !== null) {
    await panel.getByTestId("assistant-switch-yes").click();
    await until("the tab didn't switch to the assistant's changeset", async () => (await kept(a.page)).some(([key, value]) => key === "aronia:working-in" && value === cs), 40);
    const wanted = (await asDev("GET", `entries/${article}?locale=en&changeset=${cs}`)).fields.summary;
    const field = a.page.locator('[data-path="summary"] textarea, [data-path="summary"] input').first();
    await until(async () => `the form's summary reads ${JSON.stringify(await field.inputValue().catch(() => null))}, not the assistant's ${JSON.stringify(wanted)}`, async () => (await field.inputValue().catch(() => null)) === wanted, 60);
    ok("Work in it switched the tab to the assistant's changeset, and the form shows its change");
  }

  // 4. A delete: the host asks first; the card shows the dry run; Apply runs it in the changeset.
  // On the scripted model the person is elsewhere when it asks: the tab says so, then the bar's button with the panel closed.
  let go = () => {};
  if (!live) {
    const held = new Promise((ok) => (go = ok));
    await a.page.route("**/assistant/turns", async (route) => {
      await held;
      await route.continue();
    });
  }
  await box.fill(live ? "Delete the page “Old winter exhibition”; it is out of date." : `Delete the entry ${old}`);
  await box.press("Enter");
  if (!live) {
    const waits = "Waiting for your answer.";
    await a.page.getByTestId("panel-tab-site").click();
    go();
    await a.page.getByRole("tab", { name: `Assistant ${waits}`, exact: true }).waitFor().catch(() => fail("the Assistant tab doesn't say that a question waits"));
    if ((await a.page.getByTestId("assistant-waits").textContent()) !== waits) fail("the frame's live region doesn't say that a question waits");
    await shoot(a.page, "waits-tab-en-light-desktop");
    await check(a.page, a.errors, "a question waiting behind another tab (en, light)");
    await a.page.getByTestId("panel-toggle").click();
    await a.page.getByRole("button", { name: new RegExp(`^Panel\\..*${waits}$`) }).waitFor().catch(() => fail("the bar's panel button doesn't say that a question waits"));
    await shoot(a.page, "waits-bar-en-light-desktop");
    await a.page.getByTestId("panel-toggle").click();
    await button.click();
    await until("choosing the tab didn't go to the question", () => a.page.evaluate(() => document.activeElement?.closest('[data-testid="assistant-confirm"]') !== null && document.activeElement !== null), 20);
    if ((await a.page.getByTestId("waits-mark").count()) === 0) fail("the mark went before the question was answered");
    await a.page.unroute("**/assistant/turns");
    ok("a question that comes behind another tab marks the tab, and the bar's button while the panel is closed; choosing the tab goes to it");
  }
  const card = panel.getByTestId("assistant-confirm");
  const asked = await Promise.race([
    card.waitFor({ timeout: live ? 600_000 : 30_000 }).then(() => true),
    (async () => {
      for (let i = 0; i < turnTries; i++) {
        await new Promise((r) => setTimeout(r, 250));
        if ((await card.count()) > 0) return true;
        if (i > 8 && (await turnEnded(panel)())) return false;
      }
      return false;
    })(),
  ]);
  if (!asked) {
    if (!live) fail(`the delete didn't ask for confirmation: ${await describePanel(panel)}`);
    ok("the live model didn't call delete_entry (no confirmation to show)");
  } else {
    if (!(await panel.getByTestId("assistant-box").isDisabled())) fail("the box takes a message while a confirmation waits");
    await shoot(a.page, "confirm-en-light-desktop");
    await check(a.page, a.errors, "the confirmation card (en, light)");
    await card.getByTestId("assistant-apply").click();
    await until(async () => `the turn after Apply didn't end: ${await describePanel(panel)}`, turnEnded(panel), turnTries);
    if (!live) await until("the mark stays after the question was answered", async () => (await a.page.getByTestId("waits-mark").count()) === 0, 20);
    const now = (await conversation(a.page))?.changeset?.id ?? cs;
    if (!live) {
      const view = await asDev("GET", `changesets/${now}`);
      if (!view.entries.some((e) => e.id === old && e.changes.some((c) => c.kind === "delete"))) fail(`the applied delete isn't in the changeset: ${JSON.stringify(view.entries.map((e) => [e.id, e.changes]))}`);
    }
    await shoot(a.page, "applied-en-light-desktop");
    ok("the delete asked first (the card with the dry run), and Apply recorded it in the changeset");
  }

  // 5. Kept in the tab: a reload shows the same conversation.
  const before = await panel.getByTestId("assistant-person").count();
  // The panel remembers its tab too.
  await a.page.reload();
  await panel.waitFor();
  await until("the conversation wasn't kept across a reload", async () => (await panel.getByTestId("assistant-person").count()) === before, 40);
  ok(`a reload keeps the conversation (${before} messages from the person)`);

  // 6. The changeset's card opens its page; the panel stays open beside it.
  const csNow = (await conversation(a.page))?.changeset?.id ?? null;
  if (csNow !== null) {
    await panel.getByTestId("assistant-changeset-open").click();
    await a.page.waitForURL(new RegExp(`/admin/changesets/${csNow}`));
    await panel.waitFor();
    await a.page.waitForTimeout(400);
    await shoot(a.page, "changeset-page-en-light-desktop");
    await check(a.page, a.errors, "the changeset's page with the panel (en, light)");
    ok("Open on the card goes to the changeset's page, the panel beside it");
  }
  const state = await kept(a.page);
  await cspCheck(a.page, "the assistant (en, light)", a.errors);
  await a.context.close();

  // 7. The same conversation in Norwegian and dark, and at phone width.
  for (const [lang, theme, device] of [
    ["nb", "dark", "desktop"],
    ["en", "light", "phone"],
    ["nb", "dark", "phone"],
  ]) {
    const b = await open({ lang, theme, device, storageState });
    await b.context.addInitScript((entries) => {
      for (const [key, value] of entries) sessionStorage.setItem(key, value);
    }, state);
    await b.page.goto(live || csNow === null ? `${host}/admin/` : `${host}/admin/entries/${article}?locale=en&mode=edit`);
    if (device === "phone") await b.page.getByTestId("panel-toggle").click();
    await b.page.getByTestId("panel-tab-assistant").click();
    const p = b.page.getByTestId("assistant-panel");
    await p.waitFor();
    if (lang === "nb") await p.getByRole("log", { name: "Samtale" }).waitFor();
    await b.page.waitForTimeout(600);
    await shoot(b.page, `conversation-${lang}-${theme}-${device}`);
    await check(b.page, b.errors, `the assistant (${lang}, ${theme}, ${device})`);
    if (device === "phone") {
      const width = await b.page.getByTestId("panel").evaluate((el) => el.getBoundingClientRect().width);
      if (Math.abs(width - VIEWPORTS.phone.viewport.width) > 2) fail(`the panel is ${width} px wide on a ${VIEWPORTS.phone.viewport.width} px phone`);
      // Escape closes it, focus back on the bar's button.
      await p.getByTestId("assistant-box").focus().catch(() => {});
      await b.page.keyboard.press("Escape");
      await p.waitFor({ state: "hidden" });
      await until("Escape didn't give the focus back to the bar's button", () => b.page.getByTestId("panel-toggle").evaluate((el) => el === document.activeElement), 20);
    }
    await b.context.close();
  }
  ok("the conversation in Norwegian and dark, and over the page at phone width (Escape closes it): axe and CSP clean");

  // A low window (zoomed, or a phone on its side): the tab scrolls as one, the conversation whole in it and the box in reach.
  {
    const low = await open({ lang: "en", theme: "light", device: "desktop", storageState });
    await low.context.addInitScript((entries) => {
      for (const [key, value] of entries) sessionStorage.setItem(key, value);
    }, state);
    await low.page.goto(`${host}/admin/settings`);
    await low.page.getByTestId("panel-tab-assistant").click();
    const p = low.page.getByTestId("assistant-panel");
    await p.waitFor();
    for (const [width, height] of [[640, 400], [683, 384], [844, 390], [320, 256]]) {
      await low.page.setViewportSize({ width, height });
      // The panel closes as the window gets too narrow for it: seen once that is drawn.
      await low.page.waitForTimeout(150);
      if (!(await low.page.getByTestId("panel").isVisible())) await low.page.getByTestId("panel-toggle").click();
      await low.page.waitForTimeout(150);
      const seen = await low.page.evaluate(() => {
        const at = (selector) => document.querySelector(selector).getBoundingClientRect();
        const log = document.querySelector('[data-testid="assistant-log"]');
        const box = document.querySelector('[data-testid="assistant-box"]');
        box.scrollIntoView({ block: "nearest" });
        const boxAt = box.getBoundingClientRect();
        const top = at(".panel-tabs").bottom;
        const bottom = at('[data-testid="bar"]').top;
        return { room: Math.round(bottom - top), log: Math.round(log.clientHeight), cut: log.scrollHeight - log.clientHeight, box: boxAt.top >= top - 1 && boxAt.bottom <= bottom + 1 };
      });
      if (seen.room < 130 || seen.log < 120 || seen.cut > 1 || !seen.box) fail(`the assistant can't be used at ${width}x${height}: ${JSON.stringify(seen)}`);
      if (height === 390 || height === 256) await shoot(low.page, `low-${width}x${height}-en-light`);
    }
    // The bar with a page's modes, save state and main action in it, beside where edits go: the list of requests has none of
    // the three itself, so the widest ones are put there.
    await low.page.setViewportSize({ width: 1440, height: 900 });
    await low.page.goto(`${host}/admin/changesets`);
    await low.page.getByTestId("working-in").waitFor({ timeout: 15_000 });
    await low.page.evaluate(() => {
      const put = (slot, width, label) => {
        const el = document.createElement("button");
        el.textContent = label;
        el.className = "button";
        el.style.width = `${width}px`;
        document.querySelector(slot).append(el);
      };
      put(".bar-modes", 290, "Modes");
      put(".bar-save", 20, "S");
      put(".bar-action", 130, "Publish");
    });
    for (const width of [1440, 1024, 900, 390, 320]) {
      await low.page.setViewportSize({ width, height: 844 });
      // A phone has one button for the modes, and a shorter main action.
      await low.page.evaluate((phone) => {
        document.querySelector(".bar-modes .button").style.width = phone ? "60px" : "290px";
        document.querySelector(".bar-action .button").style.width = phone ? "90px" : "130px";
      }, width < 600);
      await low.page.waitForTimeout(150);
      const bar = await low.page.evaluate(() => {
        const parts = Object.fromEntries(Object.entries({ panel: ".bar-panel", name: ".crumb-current", modes: ".bar-modes", save: ".bar-save", layer: ".working-button", action: ".bar-action" }).map(([k, q]) => [k, document.querySelector(q).getBoundingClientRect().toJSON()]));
        const whole = document.querySelector(".bar").getBoundingClientRect();
        const list = Object.entries(parts);
        const over = list.flatMap(([a, x], i) => list.slice(i + 1).filter(([, y]) => x.left < y.right - 1 && y.left < x.right - 1 && x.top < y.bottom - 1 && y.top < x.bottom - 1).map(([b]) => `${a} over ${b}`));
        const out = list.filter(([, r]) => r.left < 0 || r.right > innerWidth || r.top < whole.top - 1 || r.bottom > whole.bottom + 1).map(([k]) => k);
        return { over, out, name: Math.round(parts.name.width), layer: Math.round(parts.layer.width), height: Math.round(whole.height), told: getComputedStyle(document.documentElement).getPropertyValue("--bar-height"), sideways: document.documentElement.scrollWidth - innerWidth };
      });
      if (bar.over.length > 0 || bar.out.length > 0 || bar.name < 30 || bar.layer < (width > 820 ? 120 : 40) || bar.sideways > 0 || bar.told !== `${bar.height}px`) fail(`the bar doesn't hold a page's parts at ${width} px: ${JSON.stringify(bar)}`);
    }
    await low.context.close();
    ok("in a low window (640x400, 683x384, 844x390, 320x256) the assistant's tab scrolls as one: the conversation whole, the box in reach");
  }

  // 8. New conversation: the changeset has changes, so it asks; Abandon abandons it after its dry run.
  if (!live && csNow !== null) {
    const c = await open({ lang: "en", theme: "light", device: "desktop", storageState });
    await c.context.addInitScript((entries) => {
      for (const [key, value] of entries) sessionStorage.setItem(key, value);
    }, state);
    await c.page.goto(`${host}/admin/`);
    await c.page.getByTestId("panel-tab-assistant").click();
    const p = c.page.getByTestId("assistant-panel");
    await p.getByTestId("assistant-new").click();
    const dialog = c.page.getByTestId("assistant-new-dialog");
    await dialog.waitFor();
    await shoot(c.page, "new-conversation-en-light-desktop");
    await dialog.getByTestId("assistant-abandon").click();
    await dialog.waitFor({ state: "detached" });
    await until("New conversation's Abandon didn't abandon the changeset", async () => (await asDev("GET", `changesets/${csNow}`)).state === "abandoned", 40);
    if ((await p.getByTestId("assistant-person").count()) !== 0) fail("the conversation wasn't cleared");
    ok("New conversation asked Keep or Abandon, and Abandon abandoned the changeset after its dry run");
    await c.context.close();
  }
  await asDev("POST", `entries/${old}/delete`, {}).catch(() => {});
  return written;
}

/**
 * M22-C: the assistant pointing at the page on the stage (08's and 12's proof). The editor opens the article (the shared
 * drafts) and the panel's Assistant tab, points at the page's heading (Point, the overlay outlining what is under the
 * pointer, the click), sees it as a chip, asks for it to be shorter, takes the panel's offer to work in the changeset the
 * first write made, and sees the heading on the page shortened, the shared draft untouched. Then the same in Norwegian and
 * dark, and at phone width (the panel down to one line while pointing). Axe and CSP clean. On the scripted model (scripts/assistant-model.mjs);
 * with `live` (a real model) only what any model must do is checked. Screenshots in artifacts/admin-shots/m22-c/
 * (m22-c-live/).
 */
export async function m22Flow({ browser, host, storageState, out, dev, article, live = false }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open, check, shoot } = flowKit({ browser, host, out, asDev, written });
  const MARK = /⁤[​‌‍⁠]*⁤?/g;
  const clean = (text) => (text ?? "").replace(MARK, "").trim();
  const until = async (what, test, tries = 80) => {
    for (let i = 0; i < tries; i++) {
      if (await test()) return;
      await new Promise((r) => setTimeout(r, 250));
    }
    fail(typeof what === "function" ? await what() : what);
  };
  const turnTries = live ? 1600 : 160;
  // A changeset starts from what is published, not from the shared drafts: the article's English draft (changed by
  // earlier flows) is published first, so the page in the shared drafts shows what the assistant's changeset starts from
  // and a shorter heading is a change there, whatever the model makes of it.
  await asDev("POST", `entries/${article}/publish`, { locales: ["en"] });
  const shared = await asDev("GET", `entries/${article}?locale=en`);
  const articlePath = shared.sys.url;
  const heading = shared.fields.heading;
  const address = (layer) => `${host}/admin/entries/${article}?locale=en&mode=edit${layer === "shared" ? "" : `&changeset=${layer}`}`;
  /** The panel's Assistant tab, opened first where the panel is closed. */
  const openAssistant = async (page) => {
    const tab = page.getByTestId("panel-tab-assistant");
    if (!(await tab.isVisible())) await page.getByTestId("panel-toggle").click();
    await tab.click();
    const panel = page.getByTestId("assistant-panel");
    await panel.waitFor({ timeout: 30_000 }).catch(() => fail("the panel has no Assistant tab (is the assistant on?)"));
    return panel;
  };
  const describePanel = async (panel) => (await panel.innerText().catch(() => "")).slice(0, 1500);
  const turnEnded = (panel) => async () => (await panel.getByRole("log").getAttribute("aria-busy")) === "false" && (await panel.getByTestId("assistant-stop").count()) === 0;
  const frameReady = (page) => page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 });
  const kept = (page) =>
    page.evaluate(() => {
      const out = [];
      for (let i = 0; i < sessionStorage.length; i++) {
        const key = sessionStorage.key(i);
        if (key?.startsWith("aronia:assistant:")) out.push([key, sessionStorage.getItem(key)]);
      }
      return out;
    });

  // 1. The article on the stage, in the shared drafts, and the assistant in the panel beside it.
  const a = await open({ lang: "en", theme: "light", device: "desktop", storageState });
  a.page.setDefaultTimeout(live ? 300_000 : 30_000);
  await a.page.goto(address("shared"));
  await frameReady(a.page).catch(() => fail("the page on the stage didn't load"));
  const panel = await openAssistant(a.page);
  const box = panel.getByTestId("assistant-box");
  await check(a.page, a.errors, "the assistant beside the page (en, light)");
  ok("the Assistant tab opens beside the page; axe and CSP clean");

  // 2. Point: the overlay outlines what is under the pointer; the heading clicked becomes the chip.
  const siteFrame = a.page.frameLocator('[data-testid="preview-frame"]');
  const h1 = siteFrame.locator("h1").first();
  await panel.getByTestId("assistant-point").click();
  await panel.getByTestId("assistant-pointing").waitFor();
  await until("the page isn't pointing (no data-aronia-pointing on its root)", async () => (await siteFrame.locator("html[data-aronia-pointing]").count()) === 1, 40);
  await h1.hover();
  await a.page.waitForTimeout(300);
  await shoot(a.page, "pointing-en-light-desktop");
  await h1.click();
  const chip = panel.getByTestId("assistant-pointed");
  await chip.waitFor({ timeout: 15_000 }).catch(async () => fail(`clicking the heading while pointing gave no chip: ${await describePanel(panel)}`));
  const chipText = clean(await chip.innerText());
  if (!/Heading/.test(chipText)) fail(`the chip reads ${JSON.stringify(chipText)}, not the heading`);
  // The click went to the assistant, not to the page: no link followed, no edit started.
  if ((await a.page.getByTestId("preview-frame").getAttribute("data-showing")) !== articlePath) fail("clicking while pointing followed a link");
  if ((await a.page.getByTestId("field-surface").count()) !== 0) fail("clicking while pointing opened a field");
  if ((await siteFrame.locator("[data-aronia-editing]").count()) !== 0) fail("clicking while pointing started an edit on the page");
  await until("the focus didn't come back to the box after pointing", () => box.evaluate((el) => el === document.activeElement), 20);
  await check(a.page, a.errors, "the pointed chip (en, light)");
  await shoot(a.page, "pointed-en-light-desktop");
  ok(`Point outlined the page and the heading clicked became the chip ("${chipText}"), focus back in the box`);

  // 3. Ask for it to be shorter; take the offer to work in the changeset made, and the page shows the change.
  await box.fill(live ? "Make this heading shorter, please." : "Make this heading shorter");
  await box.press("Enter");
  if ((await panel.getByTestId("assistant-pointed").count()) !== 0) fail("the chip stayed after sending");
  await panel.getByTestId("assistant-person-pointed").waitFor().catch(() => fail("the person's message doesn't say what it pointed at"));
  await panel.getByTestId("assistant-tool").first().waitFor({ timeout: live ? 300_000 : 30_000 }).catch(async () => fail(`no tool row while the turn ran: ${await describePanel(panel)}`));
  await shoot(a.page, "mid-turn-en-light-desktop");
  await until(async () => `the turn didn't end: ${await describePanel(panel)}`, turnEnded(panel), turnTries);
  const conversation = JSON.parse((await kept(a.page))[0]?.[1] ?? "null");
  const cs = conversation?.changeset?.id ?? null;
  if (!live && cs === null) fail(`the assistant's write made no changeset: ${await describePanel(panel)}`);
  if (cs !== null) {
    const offer = panel.getByTestId("assistant-switch");
    await offer.waitFor({ timeout: 10_000 }).catch(() => fail("the panel doesn't offer to work in the conversation's changeset"));
    await offer.getByRole("button").first().click();
    await until(async () => `the page didn't go to the changeset (the address says ${a.page.url()})`, async () => new URL(a.page.url()).searchParams.get("changeset") === cs, 60);
    await frameReady(a.page);
    const wanted = (await asDev("GET", `entries/${article}?locale=en&changeset=${cs}`)).fields.heading;
    if (!live && wanted === heading) fail("the assistant's update didn't reach its changeset's draft");
    const holds = (await asDev("GET", `changesets/${cs}`)).entries.length;
    if (holds === 0 && wanted !== heading) fail("the changeset shows a changed heading but holds no entry");
    if (holds === 0) ok("the live model's write changed nothing (the changeset holds no entry)");
    if ((await asDev("GET", `entries/${article}?locale=en`)).fields.heading !== heading) fail("the assistant's update changed the shared draft");
    await until(async () => `the page's heading reads ${JSON.stringify(clean(await h1.textContent()))}, not ${JSON.stringify(wanted)}`, async () => clean(await h1.textContent()) === clean(wanted), 80);
    if (!(await panel.isVisible())) fail("the panel went away when the page went to the changeset");
    // What the host sent the model for the point: read there, not taken from the browser.
    const sent = conversation?.messages?.[0]?.content?.[0]?.text ?? "";
    if (!/"pointed":\{[^}]*"layer":"shared"[^}]*"value":/.test(sent)) fail(`the turn's context doesn't hold the pointed value the host read: ${sent.slice(0, 400)}`);
    await a.page.waitForTimeout(400);
    await shoot(a.page, "after-en-light-desktop");
    await check(a.page, a.errors, "the page after the change (en, light)");
    ok(`the heading went from ${JSON.stringify(heading)} to ${JSON.stringify(clean(wanted))} in the conversation's changeset (the value read by the host); the page shows the change there, the shared draft untouched`);
  } else {
    ok("the live model answered without writing (no changeset to follow)");
  }

  await cspCheck(a.page, "the assistant beside the page (en, light)", a.errors);
  const state = await kept(a.page);
  const layer = cs ?? "shared";
  await a.context.close();

  // 4. Norwegian and dark, and phone width: the conversation as the tab kept it; pointing on a phone leaves the page free.
  for (const [lang, theme, device] of [
    ["nb", "dark", "desktop"],
    ["en", "light", "phone"],
    ["nb", "dark", "phone"],
    ["en", "dark", "desktop"],
    ["nb", "light", "phone"],
  ]) {
    const b = await open({ lang, theme, device, storageState });
    await b.context.addInitScript((entries) => {
      for (const [key, value] of entries) sessionStorage.setItem(key, value);
    }, state);
    await b.page.goto(address(layer));
    await frameReady(b.page).catch(() => fail(`the page on the stage didn't load (${lang}, ${theme}, ${device})`));
    const p = await openAssistant(b.page);
    if (lang === "nb") await p.getByRole("log", { name: "Samtale" }).waitFor();
    await b.page.waitForTimeout(500);
    await shoot(b.page, `conversation-${lang}-${theme}-${device}`);
    await check(b.page, b.errors, `the assistant over or beside the page (${lang}, ${theme}, ${device})`);
    if (device === "phone") {
      const width = await b.page.getByTestId("panel").evaluate((el) => el.getBoundingClientRect().width);
      if (Math.abs(width - VIEWPORTS.phone.viewport.width) > 2) fail(`the panel is ${width} px wide on a ${VIEWPORTS.phone.viewport.width} px phone`);
    }
    // Pointing: on a phone the panel shrinks to the pointing line, so the page shows and takes the press.
    await p.getByTestId("assistant-point").click();
    await p.getByTestId("assistant-pointing").waitFor();
    if (device === "phone") {
      const height = await b.page.getByTestId("panel").evaluate((el) => el.getBoundingClientRect().height);
      if (height > 160) fail(`the panel is ${height} px tall while pointing on a phone`);
    }
    await shoot(b.page, `pointing-${lang}-${theme}-${device}`);
    const h = b.page.frameLocator('[data-testid="preview-frame"]').locator("h1").first();
    await h.click();
    await p.getByTestId("assistant-pointed").waitFor({ timeout: 15_000 }).catch(() => fail(`pointing at the heading gave no chip (${lang}, ${theme}, ${device})`));
    await b.page.waitForTimeout(300);
    await shoot(b.page, `pointed-${lang}-${theme}-${device}`);
    await check(b.page, b.errors, `the pointed chip (${lang}, ${theme}, ${device})`);
    // Removed with its button: nothing pointed at.
    await p.getByTestId("assistant-pointed-clear").click();
    if ((await p.getByTestId("assistant-pointed").count()) !== 0) fail("the chip's remove button didn't remove it");
    await b.context.close();
  }
  ok("in Norwegian and dark, and at phone width (one line while pointing): the conversation, Point and the chip, axe and CSP clean");

  if (cs !== null && !live) await asDev("POST", `changesets/${cs}/abandon`, {}).catch(() => {});
  return written;
}

/**
 * M24-A2: comparing an open changeset on its pages. A changeset with a long article's heading and summary changed, four
 * paragraphs inserted in its second section, a table cell changed, and its author's bio changed, in review, opened from its
 * page's Compare on pages: Before (published now) and After (the changeset) side by side, both loaded with their overlays
 * comparing, the changed regions outlined in both (After solid, Before dashed), a wheel over After scrolling Before along,
 * wheels over either frame keeping the heading or paragraph both share nearest the reference line within 4 px, the author
 * picked in the rail bringing its card into view in both, a one-sided added block outlined current only in After, the table
 * row diffed by row with its current outline and scrolling inside its box at 320 px, the toolbar one row at 1440 and 1280 px
 * in English and Norwegian, the article ticked Reviewed (kept across a reload, cleared when it is edited in the changeset),
 * then approved from the bar (through the step-up page, which comes back to the review). On a phone in Norwegian and
 * dark: the entry and page selects above the frame, Phone by default, the author picked there; flip mode, one frame shown, F
 * flipping it. Axe and CSP clean; screenshots in m24.
 */
export async function m24Flow({ browser, host, storageState, out, dev, page: under, passkeys }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const kit = flowKit({ browser, host, out, asDev, written });
  const { open, check, shoot, until } = kit;
  // An article long enough to scroll, published: sections with headings and paragraphs, a quote after the text and its
  // author's card at the end; and its author, published.
  const author = (await asDev("POST", "entries", { type: "author", fields: { name: "Hedda Compare", bio: "Walks the nursery's paths with a notebook." } })).entry.id;
  await asDev("POST", `entries/${author}/publish`, {});
  const section = (k, from) => [`## Section ${k}`, ...[0, 1, 2, 3].map((i) => `Paragraph ${from + i} of the compare walk: the nursery's beds, paths and greenhouses, described at length so the page scrolls and wraps.`)];
  // A markdown table at the foot of the article: the after side changes one cell (row diffed, not the table whole).
  const table = (changed = false) =>
    ["| Bed | What it needs |", "| --- | --- |", `| Lavender | Full sun${changed ? " and free-draining soil" : ""} |`, "| Rosemary | Well-drained soil |"].join("\n");
  const blocks = (inserted = [], tableChanged = false) => {
    const out = ["The compare walk goes through the whole nursery, section by section."];
    for (let k = 1; k <= 6; k++) {
      out.push(...section(k, (k - 1) * 4 + 1));
      if (k === 2) out.push(...inserted);
    }
    out.push(table(tableChanged));
    return out;
  };
  // A lead image and a banner: tall stretches no text of the page's own marks.
  const blob = await upload(host, dev, "autumn-fjord.jpg", readFileSync(join(root, "samples/seed/files/autumn-fjord.jpg")), "image/jpeg");
  const image = (await asDev("POST", "entries", { type: "image", locale: "en", fields: { blob: { sha256: blob.sha256, name: "autumn-fjord.jpg" }, alt: "Mountains reflected in a still fjord" } })).entry.id;
  await asDev("POST", `entries/${image}/publish`, {});
  const factBox = (title) => ({
    key: "facts",
    type: "factBox",
    fields: {
      title,
      facts: [
        { key: "beds", fields: { text: "Every bed is planned with the ones around it." } },
        { key: "paths", fields: { text: "The paths between the beds are step-free." } },
      ],
      source: { name: "The nursery team" },
    },
  });
  const made = await asDev("POST", "entries", {
    type: "article",
    site: "main",
    locale: "en",
    fields: {
      slug: `compare-walk-${Date.now()}`,
      heading: "The compare walk",
      summary: "A long page.",
      body: md(blocks().join("\n\n")),
      publishedOn: "2026-12-12",
      author,
      hero: image,
      factBox: factBox("The compare walk at a glance"),
      sections: [
        { key: "shop", type: "hero", fields: { headline: "Built in beds", text: "Every bed we plant is planned with the ones around it.", callToAction: { kind: "internal", ref: under } } },
        { key: "said", type: "quote", fields: { text: "Every bed tells you what it needs, if you walk past it often enough.", attribution: "The head gardener" } },
      ],
    },
  });
  const article = made.entry.id;
  await asDev("POST", `entries/${article}/publish`, {});
  const cs = (await asDev("POST", "changesets", { title: "Compare walk" })).id;
  await asDev("POST", `changesets/${cs}/entries`, { entry: article });
  await asDev("POST", `changesets/${cs}/entries`, { entry: author });
  const shared = (await asDev("GET", `entries/${article}?locale=en`)).fields;
  // After has four paragraphs Before doesn't (in the second section), a longer summary and the author's new bio: the pages
  // differ in length, above and below content they share.
  const inserted = Array.from({ length: 4 }, (_, i) => `Inserted paragraph ${i + 1}, new in the changeset: a passage only After has, long enough to wrap onto a second line at a desktop's width.`);
  await asDev("PATCH", `entries/${article}`, {
    changeset: cs,
    locale: "en",
    set: { heading: `${shared.heading} (compared)`, summary: "A summary written for the compare walk, longer than the one published, so the text starts lower.", body: md(blocks(inserted, true).join("\n\n")), factBox: factBox("The compare walk at a glance (updated)") },
  });
  await asDev("PATCH", `entries/${author}`, { changeset: cs, set: { bio: "Walks the nursery's paths with a notebook, and writes down what each bed needs through the seasons." } });
  await asDev("POST", `changesets/${cs}/request-review`, { comment: "Please look at the pages." });
  const frameOf = (page, side) => page.getByTestId(`compare-frame-${side}`).locator('[data-testid="preview-frame"]');
  const siteOf = (page, side) => page.frameLocator(`[data-testid="compare-frame-${side}"] [data-testid="preview-frame"]`);
  const outlines = async (page, side) => siteOf(page, side).locator("#aronia-regions > .aronia-compare-outline").count().catch(() => 0);
  const scrollY = (page, side) => siteOf(page, side).locator("html").evaluate(() => window.scrollY).catch(() => -1);
  /** The bar's controls stand beside each other inside the window, on one row at 1440 px and at most two at 1280. */
  const checkToolbarRow = async (page, width, words) => {
    await page.setViewportSize({ width, height: 900 });
    await page.waitForTimeout(350);
    const info = await page.locator(".bar").evaluate((bar) => {
      const boxes = [...bar.querySelectorAll("button, a")].map((el) => ({ name: (el.getAttribute("aria-label") ?? el.textContent ?? "").trim(), box: el.getBoundingClientRect(), radio: el.getAttribute("role") === "radio" })).filter((x) => x.box.width > 0);
      const over = [];
      for (const [i, x] of boxes.entries()) {
        if (x.box.left < 0 || x.box.right > window.innerWidth + 1) over.push(`${x.name} leaves the window`);
        if (!x.radio && x.box.width < 24) over.push(`${x.name} is ${Math.round(x.box.width)} px wide`);
        for (const y of boxes.slice(i + 1)) if (x.box.left < y.box.right - 1 && y.box.left < x.box.right - 1 && x.box.top < y.box.bottom - 1 && y.box.top < x.box.bottom - 1) over.push(`${x.name} over ${y.name}`);
      }
      const working = bar.querySelector(".working-button");
      if (working && working.scrollWidth > working.clientWidth + 1) over.push(`the working-in switch is cut (${working.scrollWidth} > ${working.clientWidth})`);
      return { height: Math.round(bar.getBoundingClientRect().height), over, controls: boxes.length };
    });
    if (info.over.length > 0) fail(`the bar has no room at ${width} px (${words}): ${info.over.join("; ")}`);
    const most = width >= 1408 ? 66 : 126;
    if (info.height > most) fail(`the bar is ${info.height} px high at ${width} px (${words}), not at most ${most}`);
    ok(`the bar's ${info.controls} controls have room at ${width} px in ${words} (${info.height} px high)`);
  };
  /** At 320 and 360 px nothing around a review may scroll sideways, in either language or state. */
  const checkNarrowCompare = async (page, label, width) => {
    // The bar lays itself out from its own width in `data-size`, set by a ResizeObserver after the window narrows
    // (Bar.tsx, useBarHeight). Wait for the phone layout, so an old wide layout in that moment isn't measured as an
    // overflow; a real overflow still fails below.
    await page
      .waitForFunction(
        () => {
          const bar = document.querySelector(".bar");
          return bar === null || ["small", "phone", "narrow", "tight"].includes(bar.dataset.size ?? "");
        },
        null,
        { timeout: 10_000 },
      )
      .catch(() => {});
    const info = await page.evaluate(() => {
      const boxes = [".review-stage", ".review-strip", ".review-text", ".review-side", ".bar", ".bar-modes", ".bar-end"]
        .map((selector) => {
          const el = document.querySelector(selector);
          return el ? { selector, scroll: el.scrollWidth, client: el.clientWidth } : null;
        })
        .filter(Boolean);
      return {
        boxes,
        documentOverflow: document.documentElement.scrollWidth - document.documentElement.clientWidth,
      };
    });
    const wide = info.boxes.filter((box) => box.scroll > box.client + 1);
    if (wide.length > 0 || info.documentOverflow > 1)
      fail(`${label} scrolls sideways at ${width} px: ${wide.map((box) => `${box.selector} ${box.scroll}>${box.client}`).join(", ") || `document ${info.documentOverflow}px`}`);
    ok(`${label} fits at ${width} px without sideways scrolling (${info.boxes.length} boxes)`);
  };

  // 1. The changeset's page shows its entries' pages; an old link to the compare route leads there.
  const a = await open({ passkeys, storageState });
  const refreshesA = serverCalls(a.page);
  await a.page.goto(`${host}/admin/changesets/${cs}`);
  // The changeset page itself, at 320 and 360 px in English: its strip, its page and its text stay in the viewport.
  for (const width of [320, 360]) {
    await a.page.setViewportSize({ width, height: 844 });
    await a.page.waitForTimeout(300);
    await noSidewaysScroll(a.page, `the changeset page at ${width} px (English)`);
  }
  await a.page.setViewportSize({ width: 1440, height: 900 });
  await a.page.waitForTimeout(200);
  await a.page.goto(`${host}/admin/changesets/${cs}/compare?entry=${article}`);
  await a.page.waitForURL((url) => url.pathname === `/admin/changesets/${cs}` && url.searchParams.get("entry") === article, { timeout: 15_000 }).catch(() => fail(`an old compare link doesn't lead to the review: ${a.page.url()}`));
  // The article changed a component (its fact box) as well as text, so it opens on Pages; pick it explicitly (the first
  // entry may be the author, which changed text only and opens on Text and page).
  await a.page.getByTestId("compare-entry-pick").filter({ hasText: "The compare walk" }).click();
  await until("the article didn't open on Pages", async () => (await a.page.locator(".review-workspace").getAttribute("data-view")) === "pages");
  for (const side of ["before", "after"]) await frameOf(a.page, side).and(a.page.locator('[data-ready="true"]')).waitFor({ timeout: 30_000 }).catch(() => fail(`the ${side} frame didn't load`));
  const src = async (side) => new URL(await frameOf(a.page, side).getAttribute("src"));
  const [before, after] = [await src("before"), await src("after")];
  if (before.searchParams.get("path") !== after.searchParams.get("path")) fail(`the frames show different pages: ${before} and ${after}`);
  const slot = (u) => /slot=([A-Za-z0-9]+)/.exec(u.hash)?.[1] ?? "";
  if (slot(before) === slot(after) || slot(before).slice(0, -1) !== slot(after).slice(0, -1)) fail(`the frames' slots aren't the tab's with a letter each: ${slot(before)}, ${slot(after)}`);
  if ((await a.page.getByTestId("compare-unsynced").count()) !== 0) fail("the sample site's overlay doesn't compare");
  ok("the review opens both frames on the same page, each on the tab's slot with a letter, their overlays comparing");
  const heading = clean => (clean ?? "").replace(/⁤[​‌‍⁠]*⁤?/g, "").trim();
  await until("After doesn't show the changeset's heading", async () => heading(await siteOf(a.page, "after").locator("h1").first().textContent().catch(() => "")).endsWith("(compared)"));
  await until("Before doesn't show the published heading", async () => {
    const shown = heading(await siteOf(a.page, "before").locator("h1").first().textContent().catch(() => ""));
    return shown.length > 0 && !shown.endsWith("(compared)");
  });
  await until("the changed regions aren't outlined in both frames", async () => (await outlines(a.page, "after")) > 0 && (await outlines(a.page, "before")) > 0);
  const dashed = await siteOf(a.page, "before").locator("#aronia-regions > .aronia-compare-outline[data-style=dashed]").count();
  if (dashed === 0) fail("Before's outlines aren't dashed");
  ok(`After shows the changeset's heading and Before the published one; the changed regions are outlined in both (${dashed} dashed before)`);
  await checkToolbarRow(a.page, 1440, "English");
  await checkToolbarRow(a.page, 1280, "English");
  await a.page.setViewportSize({ width: 1440, height: 900 });
  await a.page.waitForTimeout(200);

  // 2. Scrolling together: a wheel over After scrolls Before along. (The rail lists the changeset's entries in its order:
  // picking the article by its title brings its heading into view.)
  const pick = (page, title) => page.getByTestId("compare-entry-pick").filter({ hasText: title });
  const tickOf = (page, title) => page.getByTestId("compare-entry").filter({ hasText: title }).locator("label.checkbox");
  // The changes made just before the route opened may still have the frames refreshing, and a pick that takes them to another
  // page then aborts its loaders, which the page logs as an error (#30, #455): let them finish first.
  // This pick is on the page showing, so it keeps both pages loaded (#458); the wait doesn't rely on that.
  await refreshesA.settled("the frames before the first pick");
  for (const side of ["before", "after"]) await siteOf(a.page, side).locator("html").evaluate(() => void (window.__keptByPick = true));
  await pick(a.page, "The compare walk").click();
  await until("picking the article didn't bring its heading into view", async () => (await scrollY(a.page, "after")) < 400 && (await scrollY(a.page, "before")) < 400);
  await a.page.waitForTimeout(500);
  for (const side of ["before", "after"]) {
    if (!(await siteOf(a.page, side).locator("html").evaluate(() => window.__keptByPick === true))) fail(`the first pick of the article, on the page showing, loaded ${side} again`);
  }
  ok("the first pick of an entry on the page showing kept both frames' pages");
  const startBefore = await scrollY(a.page, "before");
  const box = await frameOf(a.page, "after").boundingBox();
  await a.page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await a.page.mouse.wheel(0, 900);
  let scrolled = false;
  for (let i = 0; i < 40 && !scrolled; i++) {
    scrolled = (await scrollY(a.page, "after")) > 0 && (await scrollY(a.page, "before")) !== startBefore;
    if (!scrolled) await new Promise((r) => setTimeout(r, 250));
  }
  if (!scrolled) fail(`Before didn't scroll along (it is at ${await scrollY(a.page, "before")}, After at ${await scrollY(a.page, "after")})`);
  ok(`a wheel over After scrolled Before along (to ${await scrollY(a.page, "before")} px)`);

  // 2b. Alignment: after wheels over either frame, the heading or paragraph both pages share nearest the leading frame's
  // reference line (30 % down) sits at the same height in the other, within a few pixels, the lead image above the text
  // included. Beside the paragraphs only After has, the other frame holds or moves through them in proportion; that, and
  // the other frame at an end it can't scroll past, are said, not measured.
  const shown = async (side) =>
    siteOf(a.page, side)
      .locator("html")
      .evaluate(() => ({
        line: innerHeight * 0.3,
        top: scrollY <= 0,
        bottom: scrollY >= document.documentElement.scrollHeight - innerHeight - 1,
        items: [...document.querySelectorAll("p, h2")].flatMap((p) => {
          const n = /(Paragraph|Inserted paragraph|Section) (\d+)/.exec(p.textContent ?? "");
          if (!n) return [];
          const r = p.getBoundingClientRect();
          return [{ key: `${n[1] === "Paragraph" ? "p" : n[1] === "Section" ? "h" : "i"}${n[2]}`, top: r.top, bottom: r.bottom }];
        }),
      }))
      .catch(() => ({ line: 0, top: true, bottom: true, items: [] }));
  /** Both frames at rest: the same places three times running, since a busy machine can pause a scroll for a moment. */
  const settle = async () => {
    let [last, same] = ["", 0];
    for (let i = 0; i < 40 && same < 2; i++) {
      await new Promise((r) => setTimeout(r, 150));
      const now = `${await scrollY(a.page, "before")}/${await scrollY(a.page, "after")}`;
      same = now === last ? same + 1 : 0;
      last = now;
    }
  };
  const measured = [];
  /** What the frames show now: how far the other is from the leading one's block at the line, or why that says nothing. */
  const measure = async (side, dy) => {
    const lead = await shown(side);
    const follow = await shown(side === "after" ? "before" : "after");
    const line = lead.line;
    // The blocks around the line: the last whose top it has passed and the next.
    const order = lead.items.slice().sort((x, y) => x.top - y.top);
    const above = order.filter((p) => p.top <= line).at(-1);
    const below = order.find((p) => p.top > line);
    const near = [above, below].filter(Boolean).sort((x, y) => Math.abs(x.top - line) - Math.abs(y.top - line))[0];
    if (!near) return;
    if ([above, below].some((p) => p?.key.startsWith("i"))) return { side, dy, key: near.key, off: null, why: "beside a paragraph only After has" };
    if (follow.top || follow.bottom) return { side, dy, key: near.key, off: null, why: "the other is at an end" };
    // Between two blocks with a stretch only the other page has between them, the other moves through it in proportion.
    const keys = follow.items.slice().sort((x, y) => x.top - y.top).map((p) => p.key);
    if (above && below && keys.indexOf(below.key) - keys.indexOf(above.key) !== 1) return { side, dy, key: near.key, off: null, why: "beside a stretch only the other has" };
    const other = follow.items.find((p) => p.key === near.key);
    return { side, dy, key: near.key, off: other ? Math.round(other.top - near.top) : null, why: "not in the other" };
  };
  const wheel = async (side, dy) => {
    const other = side === "after" ? "before" : "after";
    const atEnd = (s) => (dy > 0 ? s.bottom : s.top);
    const [leadWas, followWas] = [await shown(side), await shown(other)];
    const [from, followFrom] = [await scrollY(a.page, side), await scrollY(a.page, other)];
    const at = await frameOf(a.page, side).boundingBox();
    await a.page.mouse.move(at.x + at.width / 2, at.y + at.height / 2);
    await a.page.mouse.wheel(0, dy);
    if (!atEnd(leadWas)) await until(`the ${side} frame didn't scroll with the wheel`, async () => (await scrollY(a.page, side)) !== from);
    // The other may start to follow much later on a busy machine, so that is waited for. Once it has moved and both are at
    // rest they are read a single time: one that comes to rest at a wrong place and corrects itself afterwards is off.
    const inPlace = async () => {
      const now = await measure(side, dy);
      return !now || (now.off !== null ? Math.abs(now.off) <= 4 : now.why !== "the other is at an end" || atEnd(followWas));
    };
    for (const deadline = Date.now() + 15_000; Date.now() < deadline; await new Promise((r) => setTimeout(r, 50))) {
      if ((await scrollY(a.page, other)) !== followFrom || (await inPlace())) break;
    }
    await settle();
    const reading = await measure(side, dy);
    if (reading) measured.push(reading);
  };
  await a.page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await a.page.mouse.wheel(0, -5000);
  await until("the frames didn't both get to the top", async () => (await scrollY(a.page, "before")) === 0 && (await scrollY(a.page, "after")) === 0);
  for (let i = 0; i < 8; i++) await wheel("after", 300);
  for (let i = 0; i < 4; i++) await wheel("before", -300);
  for (let i = 0; i < 3; i++) await wheel("before", 500);
  for (let i = 0; i < 3; i++) await wheel("after", -400);
  const said = measured.map((m) => `${m.side} ${m.dy > 0 ? "+" : ""}${m.dy}: ${m.key} ${m.off === null ? `(${m.why})` : `${m.off} px`}`).join("; ");
  console.error(`  alignment: ${said}`);
  const off = measured.filter((m) => m.off !== null);
  if (off.length < 5) fail(`too few shared paragraphs at the reference line to measure: ${said}`);
  const worst = Math.max(...off.map((m) => Math.abs(m.off)));
  // Each overlay's reference line is a share of its own frame's height: frames of different heights (a head that wraps
  // over a long address) would put shared content that far apart however well they scroll.
  const heights = await Promise.all(["before", "after"].map(async (side) => (await frameOf(a.page, side).boundingBox())?.height ?? -1));
  if (Math.abs(heights[0] - heights[1]) > 1) fail(`the frames aren't the same height (Before ${heights[0]} px, After ${heights[1]} px)`);
  if (worst > 4) fail(`the frames don't keep shared content aligned (worst ${worst} px): ${said}`);
  ok(`scrolling either frame keeps the paragraph both pages share at the reference line aligned (worst ${worst} px over ${off.length} measurements)`);
  await shoot(a.page, "compare-aligned-en-light-desktop");

  // 2c. Picking the author in the rail brings its card (its changed bio, far down the article) into view in both frames.
  const inView = (side) =>
    siteOf(a.page, side)
      .locator("html")
      .evaluate((html, id) => {
        const box = document.querySelector(`#aronia-regions > .aronia-compare-outline[data-entry="${id}"]`);
        if (!box) return null;
        // In view: a page that ends below it can't bring it higher than its end allows.
        const top = parseFloat(box.style.top) - scrollY;
        return top >= 0 && top + parseFloat(box.style.height) <= innerHeight ? Math.round(top) : -Math.round(top);
      }, author)
      .catch(() => null);
  await pick(a.page, "Hedda Compare").click();
  // The author changed text only: the entry opens on Text and page (the diff beside one frame, with a Before/After toggle).
  await until("a text-only entry didn't open on Text and page", async () => (await a.page.locator(".review-workspace").getAttribute("data-view")) === "both");
  if ((await a.page.getByTestId("compare-diff").count()) !== 1) fail("the text view has no diff");
  await a.page.getByTestId("compare-side-before").waitFor({ timeout: 10_000 }).catch(() => fail("Text and page shows no Before/After toggle"));
  if ((await a.page.getByTestId("compare-diff").locator("[data-change-current]").count()) !== 1) fail("the text view marks no current change");
  // The rail: no type/meta line, and the uses disclosure opens by itself for an entry without a page of its own; it collapses.
  const rail = a.page.getByTestId("compare-rail");
  const uses = rail.getByTestId("compare-uses-toggle");
  await uses.waitFor({ timeout: 10_000 }).catch(() => fail("the selected entry has no uses disclosure"));
  if ((await uses.getAttribute("aria-expanded")) !== "true") fail("the uses disclosure didn't open by itself for an entry without its own page");
  const useItem = rail.getByTestId("compare-page").first();
  const useText = await useItem.textContent();
  if (!useText?.startsWith("The compare walk")) fail(`the disclosure's item doesn't lead with the page's title: ${useText}`);
  await uses.click();
  if ((await uses.getAttribute("aria-expanded")) !== "false" || (await rail.getByTestId("compare-page").filter({ visible: true }).count()) !== 0) fail("the uses disclosure didn't collapse");
  await uses.click();
  ok("a text-only entry opened on Text and page with its change marked; its uses disclosure toggles");
  // Pages shows both frames (the frames stay loaded when the view changes); the pick brings the author's card into view in both.
  await a.page.getByTestId("compare-view-pages").click();
  await until("Pages didn't show both frames for the author", async () => (await a.page.locator(".review-workspace").getAttribute("data-view")) === "pages");
  await until(async () => `the author's card didn't come into view in both frames (${await inView("before")}, ${await inView("after")})`, async () => ((await inView("before")) ?? -1) >= 0 && ((await inView("after")) ?? -1) >= 0);
  ok(`picking the author brought its card into view in both frames (its outline ${await inView("before")} and ${await inView("after")} px from the top, the pages at ${await scrollY(a.page, "before")} and ${await scrollY(a.page, "after")} px)`);
  await shoot(a.page, "compare-author-card-en-light-desktop");
  const labels = await siteOf(a.page, "before").locator(".aronia-compare-label").allTextContents();
  if (labels.some((l) => l.endsWith("(compared)"))) fail(`Before labels an entry with the changeset's title: ${labels.join(", ")}`);
  await pick(a.page, "The compare walk").click();
  await until("the article didn't show its pages", async () => (await a.page.locator(".review-workspace").getAttribute("data-view")) === "pages");

  // 2d. Change by change: in Text and page the diff marks the current change, steps with the buttons and k/j, and the page
  // follows it. The article's first change is its summary; the next are the four added paragraphs (far down the page).
  await a.page.getByTestId("compare-view-both").click();
  await until("Text and page didn't show the diff beside one frame", async () => (await a.page.locator(".review-workspace").getAttribute("data-view")) === "both");
  if ((await a.page.getByTestId("compare-frame-after").getAttribute("data-hidden")) !== null) fail("Text and page shows After by default");
  await siteOf(a.page, "after").locator("html").evaluate(() => window.scrollTo(0, 0));
  const changeText = async () => (await a.page.getByTestId("compare-change-progress").textContent()) ?? "";
  const changeCount = Number(/of (\d+)/.exec(await changeText())?.[1] ?? "0");
  if (changeCount < 6 || (await changeText()) !== `Change 1 of ${changeCount}`) fail(`the article's changes aren't listed: ${await changeText()}`);
  const currentKey = () => a.page.getByTestId("compare-diff").locator("[data-change-current]").getAttribute("data-change-key");
  const firstKey = await currentKey();
  // Step on to the first changed block in the body (the heading and summary changes come before it).
  let bodyChange = "";
  for (let i = 0; i < 8; i++) {
    await a.page.getByTestId("compare-next-change").click();
    await until("stepping to the next change didn't mark it", async () => (await currentKey()) !== firstKey && !/^Change 1 of/.test(await changeText()));
    const key = (await currentKey()) ?? "";
    if (key.includes(":body:")) {
      bodyChange = await changeText();
      break;
    }
  }
  if (bodyChange === "") fail(`no changed body block among the article's ${changeCount} changes`);
  let afterMoved = false;
  for (let i = 0; i < 40 && !afterMoved; i++) {
    afterMoved = (await scrollY(a.page, "after")) > 20;
    if (!afterMoved) await a.page.waitForTimeout(150);
  }
  if (!afterMoved) fail(`the page didn't follow to the changed block (scroll ${await scrollY(a.page, "after")})`);
  await until("the changed block isn't outlined stronger on the page", async () => (await siteOf(a.page, "after").locator("#aronia-regions > .aronia-compare-outline[data-block][data-current]").count()) > 0);
  await a.page.keyboard.press("k");
  await until("k didn't go back a change", async () => (await changeText()) !== bodyChange && !(await currentKey())?.includes(":body:"));
  await a.page.keyboard.press("j");
  await until("j didn't go forward a change", async () => (await changeText()) === bodyChange);
  ok(`stepping changes moved the diff and the page (${bodyChange}, the page at ${await scrollY(a.page, "after")} px), k and j walked them`);

  // 2d-ii. A one-sided change in Pages: only After outlines the added block as current; Before scrolls to its kept neighbour
  // and marks nothing current.
  await a.page.getByTestId("compare-view-pages").click();
  await until("Pages didn't show both frames for the one-sided change", async () => (await a.page.locator(".review-workspace").getAttribute("data-view")) === "pages");
  await until("a one-sided added block wasn't marked current only in After", async () =>
    (await siteOf(a.page, "after").locator("#aronia-regions > .aronia-compare-outline[data-block][data-current]").count()) > 0 &&
    (await siteOf(a.page, "before").locator("#aronia-regions > .aronia-compare-outline[data-current]").count()) === 0);
  await shoot(a.page, "compare-onesided-en-light-desktop");
  ok("in Pages a one-sided added block is outlined current only in After, while Before marks nothing current and stays on its kept neighbour");
  await a.page.getByTestId("compare-view-both").click();
  await until("Text and page didn't return for the table change", async () => (await a.page.locator(".review-workspace").getAttribute("data-view")) === "both");

  // 2d-iii. The table change: step to the changed table row; the row is diffed cell by cell and outlined without losing its
  // colours, and the table scrolls inside its own box at 320 px instead of widening the page.
  let atTableRow = false;
  for (let i = 0; i < 24 && !atTableRow; i++) {
    const current = await a.page.getByTestId("compare-diff").locator("[data-change-current]").evaluate((el) => ({ tag: el.tagName, cls: typeof el.className === "string" ? el.className : "" })).catch(() => null);
    if (current && (current.tag === "TR" || current.cls.includes("diff-table"))) {
      atTableRow = true;
      break;
    }
    const beforeText = await changeText();
    await a.page.getByTestId("compare-next-change").click();
    await until("stepping to the table row didn't change the current change", async () => (await changeText()) !== beforeText);
  }
  if (!atTableRow) fail("no changed table row among the article's changes");
  await until("the changed table row isn't marked current", async () => (await a.page.getByTestId("compare-diff").locator(".diff-table-scroll tr[data-change-current]").count()) > 0);
  const tableVisible = await a.page.getByTestId("compare-diff").evaluate((pane) => {
    const row = pane.querySelector(".diff-table-scroll tr[data-change-current]");
    if (!row) return false;
    const box = pane.getBoundingClientRect();
    const rect = row.getBoundingClientRect();
    return rect.top >= box.top && rect.bottom <= box.bottom;
  });
  if (!tableVisible) await a.page.getByTestId("compare-diff").locator(".diff-table-scroll tr[data-change-current]").first().scrollIntoViewIfNeeded();
  await a.page.waitForTimeout(250);
  await shoot(a.page, "compare-table-en-light-desktop");
  await check(a.page, a.errors, "the review with a table change (en, light)");
  await a.page.setViewportSize({ width: 320, height: 844 });
  await until("the page scrolls sideways at 320 px with a table diff", async () =>
    a.page.evaluate(() => {
      const scroller = document.querySelector(".diff-table-scroll");
      return document.documentElement.scrollWidth <= document.documentElement.clientWidth + 1 && scroller !== null && scroller.scrollWidth > scroller.clientWidth;
    }));
  await checkNarrowCompare(a.page, "the English compare route with a table diff", 320);
  await shoot(a.page, "compare-table-320-en-light-phone");
  await a.page.setViewportSize({ width: 360, height: 844 });
  await a.page.waitForTimeout(250);
  await checkNarrowCompare(a.page, "the English compare route with a table diff", 360);
  ok("the table change is diffed by row (current row outlined, colours kept) and scrolls inside its own box at 320 px without widening the page (320 and 360 px fit)");
  await a.page.setViewportSize({ width: 1440, height: 900 });
  await a.page.waitForTimeout(250);

  // 2e. A sticky element's outline follows the page when it scrolls: the article's fact box sticks beside the text, and its
  // outlined heading stays inside it after a wheel scroll.
  const scrolledToBox = () => siteOf(a.page, "after")
    .locator("html")
    .evaluate(async () => {
      const box = document.querySelector(".fact-box");
      const title = box?.querySelector("h2");
      if (!box || !title) return { missing: true };
      window.scrollTo(0, 1600);
      await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)));
      const br = box.getBoundingClientRect();
      const tr = title.getBoundingClientRect();
      const hits = [...document.querySelectorAll("#aronia-regions > .aronia-compare-outline")].filter((o) => {
        const r = o.getBoundingClientRect();
        return r.top < tr.bottom + 8 && r.bottom > tr.top - 8 && r.left < tr.right + 8 && r.right > tr.left - 8;
      }).length;
      return { scrollY: window.scrollY, sticky: Math.round(br.top), title: Math.round(tr.top), hits };
    })
    .catch(() => ({ missing: true }));
  // At rest at the top first, with its outlines drawn; then one scroll and one reading two frames later, since the outline
  // must follow in the scroll's own frames, not catch up afterwards.
  let resting;
  await until("the article's outlines never came to rest at the top of the page", async () => {
    const now = await siteOf(a.page, "after").locator("html").evaluate(() => {
      if (window.scrollY !== 0) window.scrollTo(0, 0);
      const boxes = [...document.querySelectorAll("#aronia-regions > .aronia-compare-outline")].map((o) => o.getBoundingClientRect()).map((r) => [r.top, r.left, r.width, r.height]);
      return window.scrollY === 0 && boxes.length > 0 ? JSON.stringify(boxes) : null;
    }).catch(() => null);
    const same = now !== null && now === resting;
    resting = now;
    return same;
  });
  const sticky = await scrolledToBox();
  if (sticky.missing) fail("the article shows no fact box to outline");
  if (sticky.scrollY < 1000 || sticky.sticky > 120) fail(`the fact box isn't sticky after scrolling (top ${sticky.sticky}, scroll ${sticky.scrollY})`);
  if (sticky.hits === 0) fail(`the sticky fact box's heading lost its outline after scrolling (top ${sticky.title})`);
  ok(`the sticky fact box's outline followed the page scroll (box top ${sticky.sticky}, heading top ${sticky.title}, ${sticky.hits} outline box(es) over it at ${sticky.scrollY} px)`);
  await a.page.getByTestId("compare-view-pages").click();
  await until("Pages didn't show both frames again", async () => (await a.page.locator(".review-workspace").getAttribute("data-view")) === "pages");
  await shoot(a.page, "compare-en-light-desktop");
  await check(a.page, a.errors, "the review (en, light)");

  // 3. Reviewed: ticked, kept across a reload, cleared by an edit in the changeset.
  await tickOf(a.page, "The compare walk").click();
  await until("the progress didn't count the tick", async () => (await a.page.getByTestId("compare-progress").textContent()) === "Reviewed 1 of 2");
  await a.page.reload();
  await until("the tick wasn't kept across a reload", async () => (await a.page.getByTestId("compare-progress").textContent()) === "Reviewed 1 of 2");
  await asDev("PATCH", `entries/${article}`, { changeset: cs, locale: "en", set: { summary: "A summary changed again after the tick." } });
  await a.page.reload();
  await until("an edit in the changeset didn't clear the tick", async () => (await a.page.getByTestId("compare-progress").textContent()) === "Reviewed 0 of 2");
  await tickOf(a.page, "The compare walk").click();
  ok("the Reviewed tick is kept across a reload and cleared by an edit in the changeset");

  // 4. Approve from the bar (through the step-up page, back to the review).
  await a.page.getByTestId("compare-approve").and(a.page.locator(":enabled")).click({ timeout: 20_000 });
  const dialog = a.page.getByRole("dialog");
  await dialog.getByRole("textbox").fill("Checked on the pages.");
  await shoot(a.page, "compare-approve-dialog-en-light-desktop");
  await dialog.getByTestId("compare-approve-submit").click();
  const outcome = await Promise.race([
    a.page.waitForURL(/\/auth\/step-up/, { timeout: 15_000 }).then(() => "step-up"),
    a.page.getByTestId("compare-done").waitFor({ timeout: 15_000 }).then(() => "approved"),
  ]);
  if (outcome === "step-up") {
    await a.page.getByRole("button", { name: "Confirm with your passkey" }).click();
    await a.page.waitForURL(new RegExp(`/admin/changesets/${cs}`), { timeout: 15_000 });
    await a.page.getByTestId("compare-done").waitFor({ timeout: 15_000 });
  }
  await kit.waitState(cs, "approved", "after approving from the review");
  if (new URL(a.page.url()).searchParams.get("resume") !== null) fail("the resume nonce stayed in the address");
  const steps = (await asDev("GET", `changesets/${cs}`)).review.approvals;
  if (!steps.some((s) => s.comment === "Checked on the pages.")) fail(`the approval didn't carry the comment: ${JSON.stringify(steps)}`);
  ok(`approved from the review${outcome === "step-up" ? ", through the step-up page and back" : ""}, with the comment`);
  await shoot(a.page, "compare-approved-en-light-desktop");
  await a.context.close();

  // 5. A phone, Norwegian and dark: the page has the stage, one side at a time, F flips; the panel is one press away.
  const b = await open({ lang: "nb", theme: "dark", device: "phone", storageState });
  const refreshesB = serverCalls(b.page);
  await b.page.goto(`${host}/admin/changesets/${cs}`);
  await b.page.getByTestId("compare").waitFor({ timeout: 15_000 });
  if (await b.page.getByTestId("review-panel").isVisible()) fail("the panel is open at first on a phone");
  if (!/^\D+0 av 2$/.test((await b.page.getByTestId("review-open-panel").textContent()) ?? "")) fail(`the panel's button doesn't say how many are left: ${await b.page.getByTestId("review-open-panel").textContent()}`);
  if ((await b.page.getByTestId("compare-view-pages").count()) !== 0) fail("side by side is offered on a phone");
  // The article is first, whatever came into the changeset first. The author changed text only: on a phone it opens on the text alone.
  const picks = await reviewPanel(b.page);
  const firstPick = picks.getByTestId("compare-entry-pick").first();
  if (!/compared/.test(await firstPick.innerText()) || (await firstPick.getAttribute("aria-current")) !== "true") fail(`the review doesn't begin with the article: ${await firstPick.innerText()}`);
  await picks.getByTestId("compare-entry-pick").filter({ hasText: "Hedda Compare" }).click();
  await picks.waitFor({ state: "hidden", timeout: 5_000 }).catch(() => fail("picking the author doesn't close the panel over the page"));
  await until("a text-only entry didn't open on the text on a phone", async () => (await b.page.locator(".review-workspace").getAttribute("data-view")) === "text");
  if ((await b.page.getByTestId("compare-diff").count()) !== 1 || (await b.page.getByTestId("compare-frame-after").isVisible())) fail("the phone's text view isn't the text alone");
  await b.page.getByTestId("compare-side-after").click();
  await until("After didn't show the frame on a phone", async () => (await b.page.locator(".review-workspace").getAttribute("data-view")) === "page");
  await frameOf(b.page, "after").and(b.page.locator('[data-ready="true"]')).waitFor({ timeout: 30_000 }).catch(() => fail("the phone's After frame didn't load"));
  if ((await b.page.locator(".compare-frames").getAttribute("data-device")) !== "phone") fail("the frames aren't drawn at a phone's width on a phone");
  const frameTop = (await b.page.getByTestId("compare-frame-after").boundingBox()).y;
  const tall = b.page.viewportSize().height;
  if (frameTop > 130) fail(`the frame starts ${Math.round(frameTop)} px down a ${tall} px screen`);
  ok(`on a phone the panel is one press away, a text-only entry opens on the text, and the frame starts ${Math.round(frameTop)} px down (of ${tall}), drawn at a phone's width`);
  await refreshesB.settled("the phone's frame before the first pick");
  const phoneView = () =>
    siteOf(b.page, "after")
      .locator("html")
      .evaluate((html, id) => {
        const box = document.querySelector(`#aronia-regions > .aronia-compare-outline[data-entry="${id}"]`);
        const top = box ? parseFloat(box.style.top) - scrollY : -1;
        return top >= 0 && top + parseFloat(box.style.height) <= innerHeight;
      }, author)
      .catch(() => false);
  await until("picking the author on a phone didn't bring its card into view", phoneView);
  await shoot(b.page, "compare-nb-dark-phone-author");
  const phonePanel = await reviewPanel(b.page);
  await check(b.page, b.errors, "a review's panel (nb, dark, phone)");
  await shoot(b.page, "compare-nb-dark-phone-panel");
  await phonePanel.getByTestId("compare-entry-pick").filter({ hasText: "compared" }).click();
  await phonePanel.waitFor({ state: "hidden", timeout: 5_000 }).catch(() => fail("picking an entry doesn't close the panel over the page"));
  await frameOf(b.page, "after").and(b.page.locator('[data-ready="true"]')).waitFor({ timeout: 30_000 });
  const hidden = (side) => b.page.getByTestId(`compare-frame-${side}`).getAttribute("data-hidden");
  if ((await hidden("before")) !== "true" || (await hidden("after")) !== null) fail("a phone doesn't show After alone first");
  await shoot(b.page, "compare-nb-dark-phone-after");
  await b.page.locator("body").click({ position: { x: 5, y: 5 } }).catch(() => {});
  await b.page.keyboard.press("f");
  await until("F didn't flip to Before", async () => (await hidden("before")) === null && (await hidden("after")) === "true", 20);
  await b.page.getByTestId("compare-side-after").click();
  await until("the toggle didn't flip back to After", async () => (await hidden("after")) === null, 20);
  await b.page.keyboard.press("f");
  await until("F didn't flip to Before again", async () => (await hidden("before")) === null, 20);
  await shoot(b.page, "compare-nb-dark-phone-before");
  await check(b.page, b.errors, "the review (nb, dark, phone)");
  ok("at a phone's width in Norwegian and dark: After first, F and the toggle flip it; axe and CSP clean");
  await b.context.close();

  // 5b. As text: an edit inside a paragraph diffed inline, word by word, with no page loaded for it.
  await asDev("PATCH", `entries/${article}`, { changeset: cs, locale: "en", set: { body: md(blocks(inserted, true).join("\n\n").replace("The compare walk goes through", "The compare walk goes slowly through")) } });
  const e = await open({ passkeys, storageState });
  const streams = [];
  e.context.on("request", (r) => void (r.url().includes("/preview/stream") && streams.push(r.url())));
  // Approved above by the same person, so the review would open on this one edit: everything is asked for.
  await e.page.goto(`${host}/admin/changesets/${cs}?entry=${article}&view=text&show=all`);
  const body = e.page.locator('[data-field="body"] .rich-diff');
  await body.locator(".block-edited ins").first().waitFor({ timeout: 20_000 }).catch(() => fail("the edited paragraph isn't diffed inline"));
  const insertedWord = (await body.locator(".block-edited ins").first().textContent())?.trim();
  if (insertedWord !== "slowly") fail(`the inline diff inserts "${insertedWord}", not "slowly"`);
  if ((await body.locator(".block-edited del").count()) !== 0) fail("the inline diff deletes words nobody deleted");
  if ((await body.locator(".block-same > summary").count()) === 0) fail("the unchanged paragraphs aren't collapsed");
  if ((await body.locator(".block-added").count()) !== 4) fail(`the four inserted paragraphs aren't marked added: ${await body.locator(".block-added").count()}`);
  ok(`the body's edit is diffed inline ("slowly" inserted), unchanged paragraphs collapsed (${await body.locator(".block-same > summary").first().textContent()}), the inserted ones added whole`);
  await e.page.waitForTimeout(1000);
  if (streams.length > 0 || (await e.page.locator('[data-testid="preview-frame"]').count()) !== 0) fail("the text view loads the pages");
  await shoot(e.page, "review-text-en-light-desktop");
  await check(e.page, e.errors, "the inline diff as text (en, light)");
  await e.context.close();

  await asDev("POST", `changesets/${cs}/abandon`, {});

  // 6. A published changeset (M24-B2), as `aronia seed` leaves one: plans.apply puts its steps in a named changeset and
  // publishes it. It changes the article's heading and summary and the author's bio, creates an article and takes another
  // down; then the article's summary is edited and published again outside it (changed again since).
  const stamp = Date.now();
  const doomed = (await asDev("POST", "entries", { type: "article", site: "main", locale: "en", fields: { slug: `compare-gone-${stamp}`, heading: "A page the plan takes down", summary: "Here until the plan.", body: md("Short-lived."), publishedOn: "2026-12-01", author } })).entry.id;
  await asDev("POST", `entries/${doomed}/publish`, {});
  const applied = await asDev("POST", "plans/apply", {
    plan: {
      version: 1,
      namespace: randomUUID(),
      changeset: { title: "Compare walk, published" },
      publish: true,
      steps: [
        { set: article, locale: "en", fields: { heading: "The compare walk, as published", summary: "The summary this plan published." } },
        { set: author, fields: { bio: "Walks the nursery's paths with a notebook, published by a plan." } },
        { create: "article", key: "made", site: "main", locale: "en", fields: { slug: `compare-made-${stamp}`, heading: "A page the plan made", summary: "New with the plan.", body: md("Made by the plan."), publishedOn: "2026-12-13", author } },
        { unpublish: doomed },
      ],
    },
  });
  const pub = applied.changeset;
  if (!applied.published || !pub) fail(`the plan didn't publish its changeset: ${JSON.stringify(applied)}`);
  await asDev("PATCH", `entries/${article}`, { locale: "en", set: { summary: "Edited and published again after the plan." } });
  await asDev("POST", `entries/${article}/publish`, {});
  const compared = await asDev("GET", `changesets/${pub}/compare`);
  const kinds = Object.fromEntries(compared.entries.map((e) => [e.entry, e.kind]));
  if (kinds[article] !== "changed" || kinds[doomed] !== "unpublished" || !compared.entries.some((e) => e.kind === "created")) fail(`changesets.compare's kinds: ${JSON.stringify(kinds)}`);
  if (!compared.entries.find((e) => e.entry === article)?.changedAgain) fail("changesets.compare doesn't say the article was changed again since");
  ok(`plans.apply published "Compare walk, published" (${compared.entries.length} entries: changed, created, unpublished), and the article was published again since`);

  // Its review lists what it published.
  const c = await open({ passkeys, storageState });
  const refreshesC = serverCalls(c.page);
  await c.page.goto(`${host}/admin/changesets/${pub}`);
  await c.page.getByTestId("compare-rail").waitFor({ timeout: 15_000 }).catch(() => fail("a published changeset's page doesn't list its entries"));
  const listed = await c.page.getByTestId("compare-entry").count();
  if (listed !== compared.entries.length) fail(`the published changeset's page lists ${listed} entries, not ${compared.entries.length}`);
  await shoot(c.page, "compare-published-changeset-en-light-desktop");
  await check(c.page, c.errors, "a published changeset's page (en, light)");
  await until("the panel doesn't say when and by whom it was published", async () => /\S/.test((await c.page.getByTestId("compare-published").textContent().catch(() => "")) ?? ""));
  if ((await c.page.getByTestId("compare-approve").count()) !== 0) fail("a published changeset offers Approve");
  await refreshesC.settled("the published compare's frames before the first pick");
  await pick(c.page, "The compare walk, as published").click();
  // A published entry that changed text only opens on Text and page; Pages shows both frames at its versions.
  await until("a published text-only entry didn't open on Text and page", async () => (await c.page.locator(".review-workspace").getAttribute("data-view")) === "both");
  if ((await c.page.getByTestId("compare-diff").count()) !== 1) fail("the published text view has no diff");
  await c.page.getByTestId("compare-view-pages").click();
  await until("Pages didn't show both published frames", async () => (await c.page.locator(".review-workspace").getAttribute("data-view")) === "pages");
  for (const side of ["before", "after"]) await frameOf(c.page, side).and(c.page.locator('[data-ready="true"]')).waitFor({ timeout: 30_000 }).catch(() => fail(`the published compare's ${side} frame didn't load`));
  const tokens = await c.page.evaluate(() => performance.getEntriesByType("resource").filter((r) => r.name.includes("/preview-tokens")).length);
  if (tokens < 2) fail(`the published compare made ${tokens} preview tokens`);
  await until("Before this changeset doesn't show the heading it replaced", async () => heading(await siteOf(c.page, "before").locator("h1").first().textContent().catch(() => "")) === "The compare walk");
  await until("As it published it doesn't show the plan's heading", async () => heading(await siteOf(c.page, "after").locator("h1").first().textContent().catch(() => "")) === "The compare walk, as published");
  const afterText = await siteOf(c.page, "after").locator("body").textContent().catch(() => "");
  if (afterText.includes("Edited and published again after the plan.")) fail("As it published it shows today's summary, not the plan's");
  if (!afterText.includes("The summary this plan published.")) fail("As it published it doesn't show the summary the plan published");
  await until("the published compare's changed regions aren't outlined in both frames", async () => (await outlines(c.page, "after")) > 0 && (await outlines(c.page, "before")) > 0);
  await c.page.getByTestId("compare-note-again").waitFor({ timeout: 10_000 }).catch(() => fail("no note that the article was changed again since"));
  if (!/^Checked 0 of \d+$/.test((await c.page.getByTestId("compare-progress").textContent()) ?? "")) fail(`the published compare's progress: ${await c.page.getByTestId("compare-progress").textContent()}`);
  ok("the published compare: Before this changeset shows the heading it replaced, Published version the plan's (not today's summary), outlines in both, the changed-again note, Checked");
  await shoot(c.page, "compare-published-changed-again-en-light-desktop");
  await check(c.page, c.errors, "the published compare (en, light)");
  await tickOf(c.page, "The compare walk, as published").click();
  await until("Checked didn't count the tick", async () => /^Checked 1 of/.test((await c.page.getByTestId("compare-progress").textContent()) ?? ""));
  // The article it made: a placeholder Before; the one it took down: a placeholder After.
  await pick(c.page, "A page the plan made").click();
  await c.page.getByTestId("compare-placeholder-before").waitFor({ timeout: 15_000 }).catch(() => fail("no placeholder before for the article the plan made"));
  await frameOf(c.page, "after").and(c.page.locator('[data-ready="true"]')).waitFor({ timeout: 30_000 }).catch(() => fail("the made article's After didn't load"));
  await shoot(c.page, "compare-published-created-en-light-desktop");
  await pick(c.page, "A page the plan takes down").click();
  await c.page.getByTestId("compare-placeholder-after").waitFor({ timeout: 15_000 }).catch(() => fail("no placeholder after for the article the plan took down"));
  await frameOf(c.page, "before").and(c.page.locator('[data-ready="true"]')).waitFor({ timeout: 30_000 }).catch(() => fail("the taken-down article's Before didn't load at its last address"));
  await shoot(c.page, "compare-published-unpublished-en-light-desktop");
  ok("the article the plan made has a placeholder before, the one it took down a placeholder after and its last page before");
  // M24-C: Today's Published lately lists it, with Compare.
  await c.page.goto(`${host}/admin/`);
  const recent = c.page.locator('[data-testid="today-section-published"]');
  await recent.getByText("Compare walk, published").first().waitFor({ timeout: 15_000 }).catch(() => fail("Today's Published lately doesn't list the published changeset"));
  await shoot(c.page, "m24c-home-published-en-light-desktop");
  await check(c.page, c.errors, "Today with Published lately (en, light)");
  await recent.getByRole("link", { name: "Compare Compare walk, published on its pages" }).first().click();
  await c.page.waitForURL(new RegExp(`/admin/changesets/${pub}(\\?|$)`), { timeout: 15_000 }).catch(() => fail("Published lately's Compare doesn't open the review"));
  ok("Today's Published lately lists the published changeset, and its Compare opens the review");
  if ((await c.page.locator("#review-problems").count()) !== 0) fail("a published changeset's review says what stops it");
  await c.context.close();

  // In Norwegian and dark: the sides' own names, axe and CSP clean; its changeset page and compare route at 320 px.
  const d = await open({ lang: "nb", theme: "dark", storageState });
  await d.page.goto(`${host}/admin/changesets/${pub}`);
  await d.page.getByTestId("compare-rail").waitFor({ timeout: 15_000 }).catch(() => fail("the published changeset page didn't load in Norwegian"));
  for (const width of [320, 360]) {
    await d.page.setViewportSize({ width, height: 844 });
    await d.page.waitForTimeout(300);
    await noSidewaysScroll(d.page, `the published changeset's page at ${width} px (Norwegian)`);
  }
  await d.page.setViewportSize({ width: 1440, height: 900 });
  await d.page.waitForTimeout(200);
  await d.page.goto(`${host}/admin/changesets/${pub}?entry=${article}`);
  await frameOf(d.page, "after").and(d.page.locator('[data-ready="true"]')).waitFor({ timeout: 30_000 }).catch(() => fail("the published compare didn't load in Norwegian"));
  if (!((await d.page.getByTestId("compare-frame-before").textContent()) ?? "").includes("Før denne forespørselen")) fail("Before isn't named for a published changeset in Norwegian");
  await checkToolbarRow(d.page, 1440, "Norwegian");
  await checkToolbarRow(d.page, 1280, "Norwegian");
  await d.page.setViewportSize({ width: 1440, height: 900 });
  await d.page.waitForTimeout(200);
  await shoot(d.page, "compare-published-nb-dark-desktop");
  await check(d.page, d.errors, "the published compare (nb, dark)");
  await d.page.setViewportSize({ width: 320, height: 844 });
  await d.page.waitForTimeout(300);
  await checkNarrowCompare(d.page, "the Norwegian published compare", 320);
  await shoot(d.page, "compare-published-nb-dark-320-phone");
  await d.page.setViewportSize({ width: 360, height: 844 });
  await d.page.waitForTimeout(250);
  await checkNarrowCompare(d.page, "the Norwegian published compare", 360);
  ok("the published compare in Norwegian and dark: its sides named, its review fits at 320 and 360 px, axe and CSP clean");
  await d.context.close();
  return written;
}

/**
 * Several sites (docs/spec/13-admin.md#the-admin-follows-the-chosen-site): the sample's two, Example (main) and Docs, on the real host. Under
 * All sites Content shows no tree but a card per site (its root page, what waits for review) and an index of what belongs to
 * no site; Open on a card chooses the site for the whole admin. The
 * switcher lists All sites and both by their labels (Docs as Dokumentasjon in Norwegian); choosing one changes the page
 * tree; the panel's lists and the palette's New … offer a type only in the sites it is allowed in (`[AllowedIn]`: a guide
 * in Docs, an article in Example); a shared author is labelled Shared in the palette's results; the editor's preview pane
 * opens each site's page at that site's preview address (sites.list's `preview`); the Changesets list follows the chosen
 * site, with each changeset's sites; and a guide made in a changeset in Docs is published from the changeset's page. Each
 * site has its mark (its favicon from its origin when that serves one, else its letters) on its card, in the switcher and
 * in the changeset chips, with no CSP violation (the admin's img-src lists the sites' origins).
 * Screenshots in artifacts/admin-shots/multisite/.
 */
export async function multisiteFlow({ browser, host, storageState, out, dev, article, tag = "" }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open, check, shoot, until, waitState, publish } = flowKit({ browser, host, out, asDev, written });
  const sites = (await asDev("GET", "sites")).items;
  const main = sites.find((s) => s.id === "main") ?? fail("the host serves no site 'main'");
  const docs = sites.find((s) => s.id === "docs") ?? fail("the host serves no site 'docs'");
  if (main.label !== "Example" || docs.label !== "Docs") fail(`the sites' labels: ${main.label}, ${docs.label}`);
  if (!main.preview?.includes("{token}") || !docs.preview?.includes("{token}")) fail(`a site has no preview address: ${main.preview}, ${docs.preview}`);
  // Each site's preview address, the part before the token (an origin with the standard route).
  const previewBase = (site) => new URL(site.preview.replace("{token}", "x").split("#")[0]);
  const mainTop = (await asDev("GET", "sites/main/tree?depth=0&limit=20")).items;
  const mainHome = mainTop.find((n) => n.title === "Welcome") ?? mainTop[0] ?? fail("main has no top-level page");

  // The docs site's own content: its front page, published, and a changeset for the main site to tell the lists apart.
  // (`tag` tells a run against a kept host from the one before it.)
  const docsTop = (await asDev("GET", "sites/docs/tree?depth=0&limit=20")).items;
  const helpHome =
    docsTop.find((n) => n.title === "Help centre")?.id ??
    (await asDev("POST", "entries", { type: "landingPage", site: "docs", locale: "en", target: "shared", fields: { slug: "home", heading: "Help centre", summary: "How to look after your gear." } })).entry.id;
  await asDev("POST", `entries/${helpHome}/publish`, {});
  const journalTitle = `Journal edits${tag}`;
  const guidesTitle = `A guide to washing shells${tag}`;
  const slugTag = tag.replace(/[^a-z0-9]+/gi, "").toLowerCase();
  const slug = (base) => (slugTag ? `${base}-${slugTag}` : base);
  const author = (await asDev("GET", "entries?type=author&limit=20")).items.find((a) => a.title === "Ingrid Berg") ?? fail("no shared author Ingrid Berg");
  if (author.site !== null && author.site !== undefined) fail(`the author belongs to a site: ${author.site}`);
  const journalEdits = (await asDev("POST", "changesets", { title: journalTitle })).id;
  await asDev("POST", "entries", { type: "landingPage", site: "main", parent: mainHome.id, locale: "en", changeset: journalEdits, fields: { slug: slug("opening-hours"), heading: "Opening hours" } });
  const guides = (await asDev("POST", "changesets", { title: guidesTitle })).id;
  const guide = (
    await asDev("POST", "entries", {
      type: "docPage", site: "docs", parent: helpHome, locale: "en", changeset: guides,
      fields: { slug: slug("washing-shells"), heading: "Washing shell jackets", summary: "Wash it, then reproof it.", author: author.id },
    })
  ).entry.id;

  // 1. Content under All sites: no tree, a card per site, and an index of what belongs to no site.
  const a = await open({ storageState, viewport: { width: 1280, height: 800 }, site: null });
  await a.page.goto(`${host}/admin/content`);
  const switcher = a.page.getByTestId("site-switcher");
  const choose = async (page, name) => {
    await page.getByTestId("site-switcher").locator("button").first().click();
    await page.getByRole("option", { name, exact: true }).click();
    await page.getByTestId("site-switcher").locator(".site-switcher-value").filter({ hasText: name }).waitFor({ timeout: 15_000 });
  };
  // A site's mark (or All sites'): a favicon that rendered, else one or two capital letters, else All sites' neutral one.
  const markIn = async (scope, where) => {
    const mark = scope.locator(".site-mark").first();
    await mark.waitFor({ timeout: 15_000 }).catch(() => fail(`${where} shows no site mark`));
    const kind = await mark.getAttribute("data-mark");
    if (kind === "favicon") {
      if (!(await mark.locator("img").evaluate((img) => img.complete && img.naturalWidth > 0))) fail(`${where}'s favicon didn't render`);
    } else if (kind === "letters") {
      const letters = (await mark.innerText()).trim();
      if (!/^\p{Lu}{1,2}$/u.test(letters)) fail(`${where}'s mark shows ${JSON.stringify(letters)}`);
    } else if (kind !== "all") fail(`${where}'s mark is ${kind}`);
    return kind;
  };
  // The switcher's options and the chips by their names, without their marks' letters.
  const optionNames = (page) =>
    page.getByRole("listbox").getByRole("option").evaluateAll((els) => els.map((el) => (el.querySelector(".site-option > span:not(.site-mark)") ?? el).textContent.trim()));
  const chipNames = (chips) =>
    chips.evaluateAll((els) => els.map((el) => [...el.childNodes].filter((n) => !(n instanceof Element && n.classList.contains("site-mark"))).map((n) => n.textContent).join("").trim()));
  await a.page.getByRole("heading", { level: 1, name: "Choose a site" }).waitFor({ timeout: 15_000 }).catch(() => fail("under All sites Content doesn't show the sites to choose from"));
  if ((await a.page.getByRole("treegrid").count()) !== 0) fail("under All sites Content shows a page tree");
  const cardNames = (await a.page.locator(".site-card h2").allInnerTexts()).map((t) => t.trim());
  if (cardNames.join("|") !== "Example|Docs") fail(`the overview's cards are ${cardNames.join(", ")}`);
  const mainCard = a.page.getByTestId("site-card-main");
  await mainCard.getByTestId("site-card-root").filter({ hasText: mainHome.title }).waitFor({ timeout: 15_000 }).catch(() => fail(`Example's card doesn't name its root page ${mainHome.title}`));
  await a.page.getByTestId("site-card-docs").getByTestId("site-card-root").filter({ hasText: "Help centre" }).waitFor({ timeout: 15_000 }).catch(() => fail("Docs' card doesn't name its root page Help centre"));
  await mainCard.getByTestId("site-card-review").locator(".badge").waitFor({ timeout: 15_000 });
  const index = a.page.getByTestId("also-on-site");
  const indexed = async () => (await index.locator(".nav-link").allInnerTexts()).map((t) => t.trim());
  let types = await indexed();
  if (types[0] !== "Sites" || types.includes("Article") || types.includes("Guide") || types.includes("Site settings") || !types.includes("Author"))
    fail(`under All sites the panel lists ${types.join(", ")}`);
  if (!(await index.getByTestId("panel-sites-hint").isVisible())) fail("under All sites the panel doesn't say where pages, menus and settings went");
  const marks = [];
  for (const site of ["main", "docs"]) marks.push(`${site}: ${await markIn(a.page.getByTestId(`site-card-${site}`), `${site}'s card`)}`);
  if ((await markIn(switcher.locator(".site-switcher-mark"), "the switcher under All sites")) !== "all") fail("under All sites the switcher shows a site's mark");
  // Each site's favicon is looked for at its origin (sites.list's): let that settle, so a refused load would be a violation now.
  await quiet(a.page);
  await check(a.page, a.errors, "Content under All sites (en, light, desktop)");
  await shoot(a.page, "overview-en-light-desktop");
  // New content under All sites asks which site, and offers what goes there.
  await a.page.getByTestId("new-page").first().click();
  const which = a.page.getByTestId("new-which-site");
  await which.waitFor({ timeout: 10_000 }).catch(() => fail("under All sites New content doesn't ask for the site"));
  await check(a.page, a.errors, "New content asking for the site (en, light, desktop)", { strict: true });
  await shoot(a.page, "new-which-site-en-light-desktop");
  await which.getByRole("radio", { name: "Docs" }).check({ force: true });
  await which.getByRole("button", { name: "Next" }).click();
  await a.page.getByRole("heading", { name: "New content in Docs" }).waitFor({ timeout: 10_000 }).catch(() => fail("New content doesn't go on in Docs"));
  const forDocs = await a.page.getByTestId("new-entry-types").innerText();
  if (!/Guide/.test(forDocs) || /Article/.test(forDocs)) fail(`New content in Docs offers ${forDocs}`);
  await a.page.keyboard.press("Escape");
  await a.page.getByTestId("new-entry-types").waitFor({ state: "detached", timeout: 5_000 });
  ok("New content under All sites asks which site, then offers what Docs has");
  // A link to a site's own type under All sites goes to the sites to choose from.
  await a.page.goto(`${host}/admin/content/types/article`);
  await a.page.waitForURL(/\/admin\/content$/, { timeout: 15_000 }).catch(() => fail(`under All sites a link to the article list stays at ${a.page.url()}`));
  await a.page.getByRole("heading", { level: 1, name: "Choose a site" }).waitFor({ timeout: 15_000 });
  ok(`under All sites Content shows a card per site (its mark, root page, review; ${marks.join(", ")}) and the panel the shared types only; a site's own type goes to the overview`);

  // 2. Open on a card chooses the site for the whole admin; the switcher lists All sites, Example and Docs; choosing one changes the page tree.
  await mainCard.getByRole("button", { name: "Open Example" }).click();
  await switcher.locator(".site-switcher-value").filter({ hasText: "Example" }).waitFor({ timeout: 15_000 }).catch(() => fail("Open Example didn't choose Example in the switcher"));
  await a.page.waitForFunction(() => document.activeElement?.tagName === "H1" && document.activeElement.textContent === "Page tree", null, { timeout: 15_000 }).catch(() => fail("after Open focus isn't on the page tree's heading"));
  const tree = stageTree(a.page);
  const row = (title) => treeRow(a.page, title);
  await row(mainHome.title).waitFor({ timeout: 15_000 }).catch(() => fail(`Example's tree doesn't show ${mainHome.title}`));
  if ((await row("Help centre").count()) !== 0) fail("Example's tree shows the docs site's front page");
  await markIn(switcher.locator(".site-switcher-mark"), "the switcher with Example chosen");
  await switcher.locator("button").first().click();
  const options = await optionNames(a.page);
  if (options.join("|") !== "All sites|Example|Docs") fail(`the switcher offers ${options.join(", ")}`);
  for (const name of options) await markIn(a.page.getByRole("option", { name, exact: true }), `the switcher's ${name}`);
  await check(a.page, a.errors, "the site switcher open (en, light, desktop)");
  await shoot(a.page, "switcher-en-light-desktop");
  await a.page.keyboard.press("Escape");
  types = await indexed();
  if (!types.includes("Article") || !types.includes("Site settings") || types.includes("Guide")) fail(`Example's Also on the site lists ${types.join(", ")}`);
  await check(a.page, a.errors, "the page tree in Example (en, light, desktop)");
  await shoot(a.page, "tree-example-en-light-desktop");
  await choose(a.page, "Docs");
  await row("Help centre").waitFor({ timeout: 15_000 }).catch(() => fail("Docs' tree doesn't show Help centre"));
  if ((await row(mainHome.title).count()) !== 0) fail(`Docs' tree shows ${mainHome.title}, main's front page`);
  types = await indexed();
// The tree's own types have their lists beside the tree on the stage.
  const treeTypes = (await a.page.locator(".tree-types li").allInnerTexts()).map((t) => t.trim());
  if (!treeTypes.includes("Guide") || treeTypes.includes("Journal") || types.includes("Article") || types.includes("Site settings")) fail(`Docs lists ${treeTypes.join(", ")} beside its tree and ${types.join(", ")} in the panel`);
  await check(a.page, a.errors, "the page tree in Docs (en, light, desktop)");
  await shoot(a.page, "tree-docs-en-light-desktop");
  ok("the switcher lists All sites, Example and Docs; each site's tree and Also on the site are its own (a guide only in Docs, an article only in Example)");

  // 3. The palette: New … offers the site's types; the shared author is labelled Shared.
  const palette = async (text) => {
    await a.page.getByTestId("palette-input").click();
    await a.page.getByTestId("palette-input").fill(text);
    await a.page.waitForTimeout(600);
    return (await a.page.getByTestId("palette-list").getByRole("option").allInnerTexts()).map((o) => o.replace(/\s+/g, " ").trim());
  };
  const closePalette = async () => {
    // Escape clears the text first, then leaves Find.
    await a.page.keyboard.press("Escape");
    await a.page.keyboard.press("Escape");
    await a.page.getByTestId("palette").waitFor({ state: "detached", timeout: 10_000 });
  };
  let offered = await palette("New");
  if (!offered.some((o) => o.startsWith("New guide")) || offered.some((o) => o.startsWith("New article"))) fail(`in Docs the palette offers ${offered.join(" | ")}`);
  await closePalette();
  await palette("Ingrid");
  const hit = a.page.getByTestId("palette-list").getByRole("option", { name: /Ingrid Berg/ }).first();
  await hit.waitFor({ timeout: 15_000 }).catch(() => fail("the palette doesn't find the shared author"));
  const where = (await hit.getByTestId("palette-site").innerText().catch(() => "")).trim();
  if (where !== "Shared") fail(`the shared author's hit says ${where || "nothing"} about its site`);
  await check(a.page, a.errors, "the palette with a shared author (en, light, desktop)");
  await shoot(a.page, "palette-shared-author-en-light-desktop");
  await closePalette();
  await choose(a.page, "Example");
  offered = await palette("New");
  if (!offered.some((o) => o.startsWith("New article")) || offered.some((o) => o.startsWith("New guide"))) fail(`in Example the palette offers ${offered.join(" | ")}`);
  await closePalette();
  ok("the palette's New … offers a guide in Docs and an article in Example, and labels the shared author Shared");

  // 4. The preview pane opens each site's page at its own preview address.
  const previewOf = async (id, base, heading, changeset = null) => {
    await a.page.goto(`${host}/admin/entries/${id}?locale=en&mode=edit${changeset ? `&changeset=${changeset}` : ""}`);
    await formReady(a.page);
    await a.page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(() => fail(`the preview of ${heading} didn't load`));
    const src = new URL(await a.page.getByTestId("preview-frame").getAttribute("src"));
    if (src.origin !== base.origin || src.pathname !== base.pathname) fail(`${heading} previews at ${src.origin}${src.pathname}, not ${base.origin}${base.pathname}`);
    await a.page.frameLocator('[data-testid="preview-frame"]').locator("h1", { hasText: heading }).waitFor({ timeout: 20_000 }).catch(() => fail(`the preview doesn't show ${heading}`));
    return src;
  };
  const articleHeading = (await asDev("GET", `entries/${article}?locale=en`)).fields.heading;
  const mainSrc = await previewOf(article, previewBase(main), articleHeading);
  await check(a.page, a.errors, "an article previewed in Example (en, light, desktop)");
  await shoot(a.page, "preview-example-en-light-desktop");
  const docsSrc = await previewOf(guide, previewBase(docs), "Washing shell jackets", guides);
  await check(a.page, a.errors, "a guide previewed in Docs (en, light, desktop)");
  await shoot(a.page, "preview-docs-en-light-desktop");
  ok(`the editor previews the article at ${mainSrc.origin} and the guide at ${docsSrc.origin}, each site's own preview address`);

  // 5. The Changesets list follows the chosen site, and names each changeset's sites.
  await a.page.goto(`${host}/admin/changesets`);
  const listed = async (site) => {
    await choose(a.page, site);
    await a.page.locator("table, .empty-state").first().waitFor({ timeout: 15_000 });
    await quiet(a.page);
    return (await a.page.getByRole("link").allInnerTexts()).map((l) => l.trim()).filter((l) => l === journalTitle || l === guidesTitle);
  };
  let titles = await listed("Docs");
  if (titles.join("|") !== guidesTitle) fail(`in Docs the Changesets list shows ${titles.join(", ") || "neither"}`);
  await check(a.page, a.errors, "the Changesets list in Docs (en, light, desktop)");
  await shoot(a.page, "changesets-docs-en-light-desktop");
  titles = await listed("Example");
  if (titles.join("|") !== journalTitle) fail(`in Example the Changesets list shows ${titles.join(", ") || "neither"}`);
  titles = await listed("All sites");
  if (titles.length !== 2) fail(`under All sites the Changesets list shows ${titles.join(", ")}`);
  const guideChips = a.page.getByRole("row").filter({ hasText: guidesTitle }).getByTestId("changeset-sites").locator(".chip-site");
  const chips = (await chipNames(guideChips)).join(", ");
  if (chips !== "Docs") fail(`the guide's changeset names its sites as ${chips}`);
  await markIn(guideChips.first(), "the guide's changeset's Docs chip");
  await check(a.page, a.errors, "the Changesets list under All sites (en, light, desktop)");
  await shoot(a.page, "changesets-all-sites-en-light-desktop");
  ok("the Changesets list shows the guide's changeset in Docs, Journal edits in Example, and both, with their sites, under All sites");

  // 6. The guide published from its changeset's page; the docs site serves it, main doesn't.
  await a.page.goto(`${host}/admin/changesets/${guides}`);
  await a.page.getByText("Washing shell jackets").first().waitFor({ timeout: 15_000 });
  await shoot(a.page, "changeset-guide-en-light-desktop", { fullPage: true });
  await publish(a.page, guides);
  const path = (await asDev("GET", `entries/${guide}?locale=en`)).sys.url ?? fail("the published guide has no address");
  const read = async (site) => fetch(`${host}/api/query/v1/sites/${site}/resolve?path=${encodeURIComponent(path)}`);
  await until(`the docs site doesn't resolve ${path} after the publish`, async () => (await read("docs")).ok);
  if ((await read("main")).ok) fail(`the main site resolves the guide's path ${path}`);
  await a.context.close();
  ok(`the guide was published from its changeset's page and is live in Docs at ${path}, not in Example`);

  // 6. Norwegian and dark: the docs site by its Norwegian label.
  const nb = await open({ storageState, lang: "nb", theme: "dark", viewport: { width: 1280, height: 800 }, site: null });
  await nb.page.goto(`${host}/admin/content`);
  await nb.page.getByRole("heading", { level: 1, name: "Velg nettsted" }).waitFor({ timeout: 15_000 }).catch(() => fail("in Norwegian Content under All sites doesn't show the sites to choose from"));
  await nb.page.getByTestId("site-card-docs").getByTestId("site-card-root").filter({ hasText: "Help centre" }).waitFor({ timeout: 15_000 });
  await check(nb.page, nb.errors, "Content under All sites (nb, dark, desktop)");
  await shoot(nb.page, "overview-nb-dark-desktop");
  await nb.page.getByTestId("site-switcher").locator("button").first().click();
  const nbOptions = await optionNames(nb.page);
  if (!nbOptions.includes("Dokumentasjon") || !nbOptions.includes("Alle nettsteder")) fail(`in Norwegian the switcher offers ${nbOptions.join(", ")}`);
  await nb.page.getByRole("option", { name: "Dokumentasjon", exact: true }).click();
  await treeRow(nb.page, "Help centre").waitFor({ timeout: 15_000 });
  await check(nb.page, nb.errors, "the page tree in Docs (nb, dark, desktop)");
  await shoot(nb.page, "tree-docs-nb-dark-desktop");
  await nb.context.close();
  // At phone width: the cards one above the other.
  const phone = await open({ storageState, viewport: { width: 390, height: 844 }, touch: true, site: null });
  await phone.page.goto(`${host}/admin/content`);
  await phone.page.getByTestId("site-card-docs").getByTestId("site-card-root").filter({ hasText: "Help centre" }).waitFor({ timeout: 15_000 }).catch(() => fail("at phone width the overview doesn't show"));
  await check(phone.page, phone.errors, "Content under All sites (en, light, phone)");
  await shoot(phone.page, "overview-en-light-phone");
  await phone.context.close();
  await asDev("POST", `changesets/${journalEdits}/abandon`, {});
  await waitState(guides, "published", "at the end");
  ok("in Norwegian and dark the switcher names the docs site Dokumentasjon");
  return written;
}

/**
 * Write mode (`[WriteMode]`, docs/spec/13-admin.md#write-mode, and the `/` and `@` menus): a new article written as one
 * document. The heading, Enter to the summary, Enter to the text; `/` for a heading in the text; `/ban` adding a banner
 * to Sections from the text and Escape back to where the writing was; `@` linking an entry from the text; the Author
 * and Published on chips; published from the bar; Browse and Edit across a reload
 * and Back. Then the document and its `@` menu in Norwegian and dark, and at a phone's width in both. Axe and the CSP
 * on each. Screenshots in artifacts/admin-shots/writemode/.
 */
export async function writemodeFlow({ browser, host, storageState, out, dev }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open: openWith, check, shoot, until } = flowKit({ browser, host, out, asDev, written });
  // The real model, and the drawer as a person first has it.
  const open = async (options) => {
    const opened = await openWith({ storageState, ...options });
    await writeMode(opened.context);
    return opened;
  };
  const author = (await asDev("GET", "entries?type=author&limit=50")).items.find((a) => a.title === "Ingrid Berg") ?? fail("no author Ingrid Berg");
  const linked = (await asDev("GET", "entries?type=landingPage&limit=50")).items.find((e) => e.title === "Opening hours") ?? fail("no page Opening hours");
  const focused = (page) => page.evaluate(() => {
    const el = document.activeElement;
    return { path: el?.closest("[data-path]")?.getAttribute("data-path") ?? null, prose: el?.classList.contains("ProseMirror") ?? false, tag: el?.tagName ?? null };
  });
  const focusIn = async (page, path, what) =>
    until(async () => `${what}: focus is in ${JSON.stringify(await focused(page))}, not ${path}`, async () => (await focused(page)).path === path);

  // 1. A new article from the type's list, made without a heading: it opens in write mode.
  const a = await open({ viewport: { width: 1440, height: 900 } });
  await a.page.goto(`${host}/admin/content/types/article`);
  await a.page.getByTestId("type-list").waitFor({ timeout: 15_000 });
  await a.page.getByRole("button", { name: "New article" }).click();
  const types = a.page.getByTestId("new-entry-types");
  const step = a.page.getByTestId("create-step");
  await Promise.race([types.waitFor({ timeout: 10_000 }), step.waitFor({ timeout: 10_000 })]);
  if (await types.isVisible().catch(() => false)) await types.locator("button[type=submit]").click();
  await step.getByRole("button", { name: "Create" }).click();
  await a.page.waitForURL(/\/admin\/entries\/[0-9a-f-]+/, { timeout: 15_000 });
  const id = new URL(a.page.url()).pathname.split("/").pop();
  const doc = a.page.getByTestId("write-document");
  await doc.waitFor({ timeout: 15_000 }).catch(async () => fail(`a new article didn't open in write mode (stage ${await a.page.getByTestId("entry-editor").getAttribute("data-stage")})`));
  if (new URL(a.page.url()).searchParams.get("mode") !== "edit") fail(`a new article didn't open in Edit: ${a.page.url()}`);
  const heading = a.page.getByRole("textbox", { name: "Heading" });
  if ((await heading.getAttribute("placeholder")) !== "Give it a heading") fail(`the heading's placeholder is ${await heading.getAttribute("placeholder")}`);
  await a.page.locator('[data-path="body"] .ProseMirror').waitFor({ timeout: 15_000 });
  await check(a.page, a.errors, "write mode, a new article (en, light, desktop)");
  await shoot(a.page, "new-en-light-desktop");
  ok("a new article opened in write mode, its heading's placeholder from [Display(Placeholder)]");

  // 2. Heading, Enter, summary, Enter, text.
  await heading.click();
  await a.page.keyboard.type("Planting garlic in autumn");
  await a.page.keyboard.press("Enter");
  await focusIn(a.page, "summary", "Enter in the heading");
  await a.page.keyboard.type("Cloves in by October, a harvest in July.");
  await a.page.keyboard.press("Enter");
  await until(async () => `Enter in the summary: focus is in ${JSON.stringify(await focused(a.page))}`, async () => {
    const f = await focused(a.page);
    return f.path === "body" && f.prose;
  });
  await a.page.keyboard.type("Garlic wants a cold spell to split into cloves.");
  await a.page.keyboard.press("Enter");
  ok("Enter moved from the heading to the summary and from the summary into the text");

  // 3. `/` in the text: the menu, a heading from it.
  await a.page.keyboard.type("/");
  const menu = a.page.getByRole("listbox", { name: /Insert into Text/ });
  await menu.waitFor({ timeout: 10_000 }).catch(() => fail("/ in the text didn't open the menu"));
  await check(a.page, a.errors, "the / menu (en, light, desktop)");
  await shoot(a.page, "slash-en-light-desktop");
  // A space ends the menu's query, so a heading is found by its keyword (h2) or by "head".
  await a.page.keyboard.type("h2");
  const chosen = menu.getByRole("option", { selected: true });
  await chosen.filter({ hasText: "Heading 2" }).waitFor({ timeout: 5_000 }).catch(async () => fail(`/h2 didn't make Heading 2 the active option: ${await menu.innerText().catch(() => "")}`));
  await a.page.keyboard.press("Enter");
  await menu.waitFor({ state: "detached", timeout: 5_000 }).catch(() => fail("the / menu stayed open after Enter"));
  await a.page.keyboard.type("When to plant");
  await a.page.locator('[data-path="body"] .ProseMirror h2', { hasText: "When to plant" }).waitFor({ timeout: 5_000 }).catch(() => fail("/heading 2 didn't make a heading"));
  await a.page.keyboard.press("Enter");
  ok("/ opened the menu in the text, /h2 found Heading 2 and Enter made the heading");

  // 4. `/ban` in the text: a banner in Sections, written there, and Escape back into the text.
  await a.page.keyboard.type("/ban");
  const elsewhere = menu.getByRole("group", { name: "Other fields in this article" });
  await elsewhere.getByRole("option", { name: /Banner/ }).waitFor({ timeout: 5_000 }).catch(async () => fail(`/ban didn't offer a banner elsewhere: ${await menu.innerText().catch(() => "")}`));
  await shoot(a.page, "slash-elsewhere-en-light-desktop");
  await a.page.keyboard.press("Enter");
  await a.page.getByTestId("write-back").waitFor({ timeout: 10_000 }).catch(() => fail("going elsewhere showed no way back"));
  await until(async () => `the banner: focus is in ${JSON.stringify(await focused(a.page))}`, async () => (await focused(a.page)).path?.startsWith("sections") ?? false);
  await a.page.keyboard.type("Order garlic for autumn");
  await check(a.page, a.errors, "a banner added from the text (en, light, desktop)");
  await shoot(a.page, "elsewhere-en-light-desktop");
  await a.page.keyboard.press("Escape");
  await until(async () => `Escape: focus is in ${JSON.stringify(await focused(a.page))}`, async () => {
    const f = await focused(a.page);
    return f.path === "body" && f.prose;
  });
  await a.page.getByTestId("write-back").waitFor({ state: "detached", timeout: 5_000 }).catch(() => fail("the way back stayed after going back"));
  if ((await a.page.locator('[data-path="body"] .ProseMirror').innerText()).includes("/ban")) fail("/ban stayed in the text");
  ok("/ban added a banner to Sections from the text, and Escape went back into the text");

  // 4b. `@` in the text: the entries this field may link to, filtered with a space in the query, and Enter inserting an
  // ordinary internal link with the entry's title.
  await a.page.keyboard.type("@opening hours");
  const entryMenu = a.page.getByRole("listbox", { name: /Link to an entry in Text/ });
  await entryMenu.waitFor({ timeout: 10_000 }).catch(async () => fail(`@ in the text didn't open the entry menu: ${await a.page.getByTestId("slash-menu").innerText().catch(() => "(no menu)")}`));
  await entryMenu.getByRole("option", { name: /Opening hours/ }).first().waitFor({ timeout: 15_000 }).catch(async () => fail(`@opening hours didn't find Opening hours: ${await entryMenu.innerText().catch(() => "")}`));
  await check(a.page, a.errors, "the @ menu (en, light, desktop)");
  await shoot(a.page, "at-en-light-desktop");
  await a.page.keyboard.press("Enter");
  await entryMenu.waitFor({ state: "detached", timeout: 5_000 }).catch(() => fail("the @ menu stayed open after Enter"));
  await a.page.locator('[data-path="body"] .ProseMirror a.rt-link-internal', { hasText: "Opening hours" }).waitFor({ timeout: 5_000 }).catch(() => fail("@opening hours didn't insert an internal link with the entry's title"));
  ok("@ opened the entries menu, found Opening hours and Enter inserted an internal link");

  // 5. The chips: Author from the picker, Published on typed.
  const chips = a.page.getByRole("group", { name: "About this article" });
  await chips.getByRole("button", { name: "Add Author" }).click();
  const popover = a.page.getByTestId("write-chip-popover");
  await popover.waitFor({ timeout: 5_000 });
  await check(a.page, a.errors, "a chip open (en, light, desktop)");
  await shoot(a.page, "chip-en-light-desktop");
  await popover.getByRole("button", { name: /^(Change|Choose)…/ }).click();
  const picker = a.page.getByTestId("entry-picker");
  await picker.getByLabel("Search").fill("Ingrid");
  await picker.getByRole("button", { name: /Ingrid Berg/ }).first().click({ timeout: 15_000 });
  await picker.waitFor({ state: "detached", timeout: 10_000 });
  await popover.getByTestId("write-chip-done").click();
  await popover.waitFor({ state: "detached", timeout: 5_000 });
  await chips.getByRole("button", { name: /^Author\s*:\s*Ingrid Berg$/ }).waitFor({ timeout: 10_000 }).catch(() => fail("the Author chip doesn't show the author"));
  await chips.getByRole("button", { name: "Add Published on" }).click();
  await popover.locator('input[type="date"]').fill("2026-10-01");
  await a.page.keyboard.press("Escape");
  await popover.waitFor({ state: "detached", timeout: 5_000 });
  await chips.getByRole("button", { name: /^Published on\s*:/ }).waitFor({ timeout: 10_000 });
  await a.page.locator('[data-testid="save-state"][data-state="saved"]').waitFor({ timeout: 15_000 }).catch(() => fail("write mode's edits weren't saved"));
  const stored = await asDev("GET", `entries/${id}?locale=en`);
  const f = stored.fields;
  const blocks = (f.body?.content ?? []).map((n) => n.type);
  if (f.heading !== "Planting garlic in autumn" || f.summary !== "Cloves in by October, a harvest in July." || f.slug !== "planting-garlic-in-autumn") fail(`the stored heading, summary and slug: ${JSON.stringify([f.heading, f.summary, f.slug])}`);
  if (!blocks.includes("heading") || blocks.filter((b) => b === "paragraph").length < 1) fail(`the stored text's blocks: ${blocks.join(", ")}`);
  const storedLink = (f.body?.content ?? []).flatMap((n) => n.content ?? []).flatMap((n) => n.marks ?? []).find((m) => m.type === "link");
  if (storedLink?.attrs?.kind !== "internal" || storedLink.attrs.ref?.id !== linked.id) fail(`the stored @ link: ${JSON.stringify(storedLink ?? null)}`);
  if (f.sections?.length !== 1 || f.sections[0].type !== "hero" || f.sections[0].fields.headline !== "Order garlic for autumn") fail(`the stored sections: ${JSON.stringify(f.sections)}`);
  if (f.author?.id !== author.id || f.publishedOn !== "2026-10-01") fail(`the stored author and date: ${JSON.stringify([f.author, f.publishedOn])}`);
  ok("the Author and Published on chips set their fields; everything written was saved as the fields it belongs to");

  // 6. Published from the bar (a new article has its address once it is published).
  await a.page.getByTestId("editor-publish").click();
  const dialog = a.page.getByTestId("publish-entry");
  await dialog.getByTestId("publish-confirm").click({ timeout: 15_000 });
  await until("the article wasn't published from write mode", async () => (await asDev("GET", `entries/${id}?locale=en`)).sys.status === "published");
  ok("the article written in write mode was published");

  // 7. Browse shows the article's page, and Edit the document again; both in the address, so a reload and Back work.
  await a.page.getByTestId("editor-mode-browse").click();
  await doc.waitFor({ state: "hidden", timeout: 5_000 }).catch(() => fail("Browse kept the document on the stage"));
  await a.page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(async () => {
    await a.page.screenshot({ path: join(out, "preview-failed.png") }).catch(() => {});
    fail(`the article's page didn't load: ${(await a.page.getByTestId("preview-pane").innerText({ timeout: 1000 }).catch(() => "(no pane)")).slice(0, 400)}`);
  });
  await a.page.frameLocator('[data-testid="preview-frame"]').getByText("Planting garlic in autumn").first().waitFor({ timeout: 30_000 }).catch(() => fail("Browse doesn't show the article"));
  await check(a.page, a.errors, "the article's page in Browse (en, light, desktop)");
  await shoot(a.page, "browse-en-light-desktop");
  await a.page.reload();
  await a.page.locator('[data-testid="entry-editor"][data-mode="browse"]').waitFor({ timeout: 15_000 }).catch(() => fail("Browse didn't last a reload"));
  // The page's frame is part of the tab's history while it loads: Forward is only sure once it has.
  await a.page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(() => fail("the article's page didn't load after the reload"));
  await a.page.getByTestId("editor-mode-edit").click();
  await doc.waitFor({ timeout: 5_000 }).catch(() => fail("Edit didn't bring the document back"));
  await a.page.goBack();
  await a.page.locator('[data-testid="entry-editor"][data-mode="browse"]').waitFor({ timeout: 5_000 }).catch(() => fail("Back didn't go back to Browse"));
  await a.page.goForward();
  await doc.waitFor({ timeout: 5_000 }).catch(() => fail(`Forward didn't go to the document again (${a.page.url()})`));
  ok("Browse showed the article's page and lasted a reload; Edit brought the document back, and Back and Forward went between them");

  // 7a. In Browse a double-click on the heading selects its word and offers Edit this, which a scroll and Escape take away and
  // which opens the document with the caret where the click was. History is in the menu, and Insert says where a picture goes.
  await a.page.getByTestId("editor-mode-browse").click();
  const site = a.page.frameLocator('[data-testid="preview-frame"]');
  await a.page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 });
  const title = site.locator("h1", { hasText: "Planting garlic in autumn" }).first();
  await title.click();
  const here = a.page.getByTestId("edit-here");
  if (await here.isVisible()) fail("one click in Browse offered to edit");
  await title.dblclick();
  await here.waitFor({ timeout: 5_000 }).catch(() => fail("a double-click on the heading in Browse offered nothing"));
  if ((await title.evaluate(() => getSelection()?.toString().trim())) === "") fail("the double-click selected no word");
  await check(a.page, a.errors, "Edit this in Browse (en, light, desktop)");
  await shoot(a.page, "edit-here-en-light-desktop");
  await a.page.keyboard.press("Escape");
  await here.waitFor({ state: "detached", timeout: 5_000 }).catch(() => fail("Escape left Edit this standing"));
  await title.dblclick();
  await here.waitFor({ timeout: 5_000 });
  await title.evaluate(() => window.scrollBy(0, 60));
  await here.waitFor({ state: "detached", timeout: 5_000 }).catch(() => fail("a scroll left Edit this standing"));
  await title.evaluate(() => window.scrollTo(0, 0));
  await title.dblclick();
  await here.click({ timeout: 5_000 });
  await doc.waitFor({ timeout: 5_000 }).catch(() => fail("Edit this didn't open the document"));
  await focusIn(a.page, "heading", "Edit this");
  const at = await a.page.evaluate(() => [document.activeElement.selectionStart, document.activeElement.selectionEnd]);
  if (at[0] !== at[1] || at[0] === 0 || at[0] >= "Planting garlic in autumn".length) fail(`Edit this didn't put the caret where the click was: ${at}`);
  await a.page.getByTestId("editor-more").click();
  await a.page.getByTestId("editor-menu-history").waitFor({ timeout: 5_000 }).catch(() => fail("the menu has no History"));
  await shoot(a.page, "menu-en-light-desktop");
  await a.page.keyboard.press("Escape");
  await a.page.locator('[data-path="body"] .ProseMirror p').first().click();
  await a.page.getByRole("button", { name: /^Insert/ }).click();
  const picture = a.page.getByTestId("rt-insert-menu").getByRole("menuitem", { name: /^Image/ });
  await picture.waitFor({ timeout: 5_000 }).catch(() => fail("Insert doesn't say where a picture goes"));
  await check(a.page, a.errors, "Insert in write mode (en, light, desktop)");
  await shoot(a.page, "insert-en-light-desktop");
  await picture.click();
  await focusIn(a.page, "hero", "Picture in Insert");
  ok("a double-click in Browse offered Edit this, which put the caret there; the menu has History, and Insert leads to the picture's field");

  // 7b. Text that isn't a value yet (a web address with nothing in it): Back asks before the document goes, and so does the
  // browser before a reload. Going on keeps it.
  const external = doc.getByRole("radio", { name: "External URL" }).first();
  const banner = doc.locator('[data-item-path^="sections"]').first().locator("button[aria-expanded=false]").first();
  if (!(await external.isVisible())) await banner.click({ timeout: 5_000 }).catch(() => fail("the banner in the document didn't open"));
  await external.check({ timeout: 5_000 });
  const unfinished = a.page.getByTestId("unfinished-dialog");
  await a.page.goBack();
  await unfinished.waitFor({ timeout: 5_000 }).catch(() => fail("Back lost a value that wasn't finished without asking"));
  await check(a.page, a.errors, "the question before an unfinished value is left (en, light, desktop)");
  await shoot(a.page, "unfinished-en-light-desktop");
  await unfinished.getByRole("button", { name: "Continue editing" }).click();
  await unfinished.waitFor({ state: "detached", timeout: 5_000 });
  if (!(await external.isChecked()) || !(await doc.isVisible())) fail("Continue editing didn't keep the unfinished value");
  const asked = a.page.waitForEvent("dialog", { timeout: 10_000 }).then(async (d) => (await d.dismiss(), d.type()));
  await a.page.evaluate(() => void setTimeout(() => location.reload(), 0));
  if ((await asked.catch(() => null)) !== "beforeunload") fail("a reload lost a value that wasn't finished without asking");
  await a.page.goBack();
  await unfinished.getByRole("button", { name: "Discard and leave" }).click({ timeout: 5_000 });
  await a.page.locator('[data-testid="entry-editor"][data-mode="browse"]').waitFor({ timeout: 5_000 }).catch(() => fail("Discard and leave didn't go back to Browse"));
  ok("a value that wasn't finished was asked about before Back and before a reload, and Continue editing kept it");

  if (a.errors.length > 0) fail(`the page logged errors: ${a.errors.join(" | ")}`);
  await a.context.close();

  // 8. The document in Norwegian and dark, and at a phone's width in both.
  for (const v of [
    { lang: "nb", theme: "dark", device: "desktop" },
    { lang: "en", theme: "light", device: "phone" },
    { lang: "nb", theme: "dark", device: "phone" },
  ]) {
    const label = `${v.lang}-${v.theme}-${v.device}`;
    const b = await open({ lang: v.lang, theme: v.theme, device: v.device });
    await b.page.goto(`${host}/admin/entries/${id}?locale=en&mode=edit`);
    await b.page.getByTestId("write-document").waitFor({ timeout: 15_000 }).catch(() => fail(`${label}: the article didn't open in write mode`));
    await b.page.locator('[data-path="body"] .ProseMirror').waitFor({ timeout: 15_000 });
    if (v.device === "phone") await noSidewaysScroll(b.page, `write mode (${label})`);
    await check(b.page, b.errors, `write mode (${label})`);
    await shoot(b.page, `document-${label}`);
    const name = v.lang === "nb" ? /^Forfatter\s*:\s*Ingrid Berg$/ : /^Author\s*:\s*Ingrid Berg$/;
    await b.page.getByRole("button", { name }).click();
    await b.page.getByTestId("write-chip-popover").waitFor({ timeout: 5_000 });
    await check(b.page, b.errors, `a chip open (${label})`);
    await shoot(b.page, `chip-${label}`);
    await b.page.keyboard.press("Escape");
    if (v.device === "phone") {
      // A tap on the line after the sections opens their types, and the words don't ask for a `/`.
      const line = b.page.getByRole("combobox", { name: v.lang === "nb" ? /Legg til i (Seksjoner|Sections)/ : /Add to Sections/ });
      if ((await line.getAttribute("placeholder")).includes("/")) fail(`${label}: the line asks for a / on a phone: ${await line.getAttribute("placeholder")}`);
      await line.tap();
      await b.page.getByRole("option", { name: /Banner/ }).first().waitFor({ timeout: 5_000 }).catch(() => fail(`${label}: a tap on the line opened no list`));
      await check(b.page, b.errors, `the line tapped (${label})`);
      await shoot(b.page, `line-${label}`);
      await b.page.keyboard.press("Escape");
    }
    // The `@` menu in this language, theme and width: its entries, type and address, found by a query with a space.
    await b.page.locator('[data-path="body"] .ProseMirror p').first().click();
    await b.page.keyboard.press("End");
    await b.page.keyboard.type(" @opening hours");
    const menuLabel = v.lang === "nb" ? /Lenk til en oppføring i Tekst/ : /Link to an entry in Text/;
    const variantMenu = b.page.getByRole("listbox", { name: menuLabel });
    await variantMenu.waitFor({ timeout: 10_000 }).catch(async () => fail(`${label}: @ didn't open the entry menu: ${await b.page.getByTestId("slash-menu").innerText().catch(() => "(no menu)")}`));
    await variantMenu.getByRole("option", { name: /Opening hours/ }).first().waitFor({ timeout: 15_000 }).catch(async () => fail(`${label}: @opening hours didn't find the page: ${await variantMenu.innerText().catch(() => "")}`));
    await check(b.page, b.errors, `the @ menu (${label})`);
    await shoot(b.page, `at-${label}`);
    await b.page.keyboard.press("Escape");
    await variantMenu.waitFor({ state: "detached", timeout: 5_000 }).catch(() => fail(`${label}: the @ menu stayed open after Escape`));
    if (!(await b.page.locator('[data-path="body"] .ProseMirror').innerText()).includes("@opening hours")) fail(`${label}: Escape didn't leave what was typed`);
    await b.context.close();
  }
  ok(`write mode is axe and CSP clean in English and Norwegian, light and dark, desktop and phone; ${written.length} screenshots in ${out}`);
  // 9. Issue #763: a lead image with long names. In write mode's place its details go under the picture, and neither
  // there, in the form nor on the asset's own page does the page get wider than a phone.
  const longName = `IMG_20261226_snow_on_the_ridge_above_the_reading_room_final_for_print.png`;
  const longAlt = `Snøen_ligger_på_fjellryggen_over_lesesalen_i_romjulen`;
  const blob = await upload(host, dev, longName, orchard(960, 540, 1));
  const image = (await asDev("POST", "entries", { type: "image", locale: "en", fields: { blob: { sha256: blob.sha256, name: longName }, alt: longAlt } })).entry.id;
  const pictured = (
    await asDev("POST", "entries", { type: "article", site: "main", locale: "en", fields: { slug: `long-names-${randomUUID().slice(0, 8)}`, heading: "Long names", publishedOn: "2026-12-26", body: md("One picture."), hero: image } })
  ).entry.id;
  const inside = (page, label) =>
    page.locator('[data-path="hero"] .asset-editor, [data-testid="blob-editor"]').first().evaluate((el) => {
      const right = el.getBoundingClientRect().right;
      return [...el.querySelectorAll("*")]
        .filter((n) => !n.closest(".visually-hidden") && n.getBoundingClientRect().width > 0 && n.getBoundingClientRect().right > right + 1)
        .map((n) => `${n.tagName.toLowerCase()}.${n.classList[0] ?? ""}`)
        .slice(0, 5);
    }).then((wider) => wider.length > 0 && fail(`${label}: ${wider.join(", ")} goes outside the asset editor`));
  for (const [width, lang] of [[320, "en"], [390, "en"], [640, "en"], [320, "nb"], [390, "nb"], [640, "nb"]]) {
    const b = await open({ lang, viewport: { width, height: 800 } });
    const label = `write mode's lead image at ${width} px (${lang})`;
    await b.page.goto(`${host}/admin/entries/${pictured}?locale=en&mode=edit`);
    await b.page.getByTestId("write-document").waitFor({ timeout: 15_000 }).catch(() => fail(`${label}: the article didn't open in write mode`));
    const picture = b.page.locator('[data-path="hero"] .asset-chosen .thumb img');
    await picture.waitFor({ timeout: 15_000 });
    await b.page.locator('[data-path="hero"] .ref-title', { hasText: longAlt.slice(0, 20) }).waitFor({ timeout: 10_000 });
    await picture.scrollIntoViewIfNeeded();
    await shoot(b.page, `lead-image-${width}-${lang}`);
    await noSidewaysScroll(b.page, label);
    await inside(b.page, label);
    const [thumb, meta] = [await b.page.locator('[data-path="hero"] .thumb').boundingBox(), await b.page.locator('[data-path="hero"] .asset-meta').boundingBox()];
    if (meta.y < thumb.y + thumb.height - 1) fail(`${label}: the picture's details aren't under it (${JSON.stringify({ thumb, meta })})`);
    await check(b.page, b.errors, label);
    // The same field in the drawer, and the asset's own page.
    await b.page.goto(`${host}/admin/entries/${image}?locale=en&mode=edit`);
    await b.page.getByRole("slider").first().waitFor({ timeout: 15_000 });
    await noSidewaysScroll(b.page, `the image on the stage at ${width} px (${lang})`);
    await openDrawer(b.page);
    await b.page.getByTestId("blob-editor").locator(".blob-facts, [data-testid=blob-facts]").first().waitFor({ timeout: 15_000 });
    await noSidewaysScroll(b.page, `the image's own page at ${width} px (${lang})`);
    await inside(b.page, `the image's own page at ${width} px (${lang})`);
    await b.page.goto(`${host}/admin/entries/${pictured}?locale=en&mode=browse`);
    await openDrawer(b.page);
    await b.page.locator('[data-path="hero"] .asset-chosen').waitFor({ timeout: 15_000 });
    await noSidewaysScroll(b.page, `the lead image in the form at ${width} px (${lang})`);
    await inside(b.page, `the lead image in the form at ${width} px (${lang})`);
    await b.context.close();
  }
  ok("a lead image with long names fits at 320, 390 and 640 px in English and Norwegian, its details under it in write mode");

  return written;
}

/**
 * Statistics (13-admin.md#statistics) on a real host with the module on, its counts posted the way a site's server posts
 * them (a token that may only collect): what the section says before anything is counted; the findings in To do, one
 * dismissed and brought back; a redirect made from an address that leads nowhere, and off the list once it is published;
 * a page started from a search that finds nothing; Pages with a page's numbers and its chart by keyboard and as a table;
 * Searches opened to the pages chosen; people's and bots' missing pages; Sources; Today's findings; the editor's
 * numbers and what unpublishing says; All sites; terms and addresses strangers made long or put markup in; Norwegian and
 * dark, 320 px and phone. Counts are of today only: a finding that needs older ones (changed since AI search fetched it,
 * not updated in a year) is in the unit tests and the demonstration.
 */
export async function statisticsFlow({ browser, host, storageState, out, dev }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open: openWith, check, shoot, until } = flowKit({ browser, host, out, asDev, written });
  // The section is about one site: a tab here has chosen Example, as the switcher would.
  const open = async ({ chosen = "main", ...options } = {}) => {
    const opened = await openWith({ storageState, ...options });
    await opened.context.addInitScript((id) => sessionStorage.getItem("aronia:site") === null && sessionStorage.setItem("aronia:site", id), chosen ?? "*");
    return opened;
  };
  const site = "main";
  const home = (await asDev("GET", `sites/${site}/tree?limit=1`)).items[0]?.id ?? fail("the site has no front page");
  const make = async (slug, heading) => {
    const { id } = (await asDev("POST", "entries", { type: "landingPage", site, parent: home, locale: "en", target: "shared", fields: { slug, heading } })).entry;
    await asDev("POST", `entries/${id}/publish`, { locales: ["en"] });
    return id;
  };
  const sizes = await make("size-guide", "Find your size");
  const returns = await make("returns", "Returns and exchanges");
  const long = await make("vedlikehold-av-skalljakker", "Vedlikeholdsinstruksjoner for skalljakker, fjellstøvler og friluftslivsutstyr til vinterfjellet");

  // 1. Before anything is counted: what to do, in three lines.
  const a = await open();
  await a.page.goto(`${host}/admin/statistics`);
  await a.page.getByTestId("stats-setup").waitFor({ timeout: 15_000 }).catch(async () => fail(`before any count the section doesn't say how to begin: ${await a.page.locator("main").innerText()}`));
  await check(a.page, a.errors, "Statistics before anything is counted (en, light, desktop)", { strict: true });
  await shoot(a.page, "setup-en-light-desktop");
  ok("Statistics says how to begin before anything is counted");

  // 2. The counts, posted by a token that may only collect; an administrator's own is refused.
  const { secret } = await asDev("POST", "tokens", { kind: "service", name: "Website statistics", scopes: ["statistics:collect"], roles: ["viewer"] });
  const collect = (token, events) =>
    fetch(`${host}/api/authoring/v1/statistics/collect`, { method: "POST", headers: { Authorization: `Bearer ${token}`, "Content-Type": "application/json" }, body: JSON.stringify({ events }) });
  const times = (n, event) => Array.from({ length: n }, () => event);
  const at = { site, host: "example.com" };
  const view = (entry, entrance, referrer = null, source = null) => ({ type: "view", ...at, entry, locale: "en", entrance, referrer, source });
  const search = (term, results) => ({ type: "search", ...at, term, locale: "en", results, click: null });
  const GPT = "Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; GPTBot/1.4; +https://openai.com/gptbot)";
  const SEARCHBOT = "Mozilla/5.0 (Macintosh) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36; compatible; OAI-SearchBot/1.4; +https://openai.com/searchbot";
  const LONG_TERM = "arbeidsmarkedsintegreringstiltaksrefusjonsordning for friluftslivsorganisasjoner i kommunen";
  const LONG_PATH = `/arkiv/2019/${"en-svaert-lang-adresse-uten-mellomrom-".repeat(4)}slutt`;
  const events = [
    ...times(64, view(sizes, true, "www.google.com")), ...times(31, view(sizes, false)), ...times(9, view(sizes, true, "chatgpt.com", "chatgpt.com")),
    ...times(27, view(returns, true)), ...times(12, view(returns, false)), ...times(6, view(home, true)), ...times(4, view(long, true)),
    ...times(24, { type: "fetch", ...at, userAgent: GPT, entry: sizes, locale: "en" }), ...times(11, { type: "fetch", ...at, userAgent: SEARCHBOT, entry: sizes, locale: "en" }), ...times(7, { type: "fetch", ...at, userAgent: SEARCHBOT, entry: returns, locale: "en" }),
    ...times(41, search("gift card", 0)), ...times(26, search("size chart", 7)), ...times(8, search(LONG_TERM, 0)), ...times(5, search("<b>free</b> tent", 0)),
    ...times(2, { type: "searchClick", ...at, term: "size chart", locale: "en", entry: sizes }),
    ...times(22, { type: "missing", ...at, path: "/help/size-guide" }), ...times(9, { type: "missing", ...at, path: "/jobs" }), ...times(4, { type: "missing", ...at, path: LONG_PATH }),
    ...times(12, { type: "fetch", ...at, userAgent: GPT, path: "/catalogue/2024" }),
  ];
  const refused = await collect(dev, events.slice(0, 1));
  if (refused.status !== 403) fail(`a developer's token may collect: ${refused.status}`);
  for (let i = 0; i < events.length; i += 100) {
    const res = await collect(secret, events.slice(i, i + 100));
    if (res.status !== 204) fail(`the collect endpoint answered ${res.status}: ${await res.text()}`);
  }
  const findings = async () => (await asDev("GET", `statistics/findings?site=${site}`)).items;
  let counted = [];
  await until(() => `the findings after collecting are ${JSON.stringify(counted.map((f) => [f.kind, f.term ?? f.path]))}`, async () => {
    counted = await findings();
    return ["searchWithoutResults", "searchFewClicks", "missingPage", "missingForAi"].every((kind) => counted.some((f) => f.kind === kind)) && counted.find((f) => f.term === "gift card")?.count === 41;
  });
  ok("counts posted with a token that may only collect are counted, and the core makes findings of them");

  // 3. To do: every finding the core gives, in its groups, with the numbers beside them; Dismiss and Undo.
  await a.page.reload();
  const rows = a.page.getByTestId("finding");
  await rows.first().waitFor({ timeout: 15_000 });
  if ((await rows.count()) !== counted.length) fail(`To do lists ${await rows.count()} findings, the core has ${counted.length}`);
  for (const heading of ["Missing or hard to find", "AI may be out of date", "Views", "AI fetches", "Most viewed"]) await a.page.getByRole("heading", { name: heading, exact: true }).waitFor({ timeout: 10_000 });
  if ((await a.page.locator("main b, main script").count()) > 0) fail("a term somebody typed became markup");
  await check(a.page, a.errors, "Statistics, To do (en, light, desktop)", { strict: true });
  await shoot(a.page, "todo-en-light-desktop", { fullPage: true });
  await a.page.getByRole("button", { name: "Dismiss: gift card" }).click();
  const toast = a.page.getByTestId("toast");
  await toast.waitFor({ timeout: 10_000 });
  await until("the dismissed finding is still the core's", async () => !(await findings()).some((f) => f.term === "gift card"));
  await rows.filter({ hasText: "gift card" }).waitFor({ state: "detached", timeout: 10_000 });
  await check(a.page, a.errors, "a finding dismissed (en, light, desktop)", { strict: true });
  await shoot(a.page, "dismissed-en-light-desktop");
  await toast.getByRole("button", { name: "Undo" }).click();
  await until("Undo didn't bring the finding back", async () => (await findings()).some((f) => f.term === "gift card"));
  await rows.filter({ hasText: "gift card" }).waitFor({ timeout: 10_000 });
  ok("To do lists the core's findings; Dismiss takes one off for everyone and Undo brings it back");

  // 4. A page for a search that finds nothing: Content's own step, titled with the search.
  await a.page.getByRole("button", { name: "Create page: gift card" }).click();
  await a.page.getByTestId("new-entry-types").getByText("Landing page", { exact: true }).click();
  await a.page.getByTestId("new-entry-types").locator("button[type=submit]").click();
  const step = a.page.getByTestId("create-step");
  await until(async () => `the new page isn't titled with the search: ${await step.innerText()}`, async () => (await step.getByRole("textbox").first().inputValue().catch(() => "")) === "gift card");
  await check(a.page, a.errors, "a page from a search (en, light, desktop)", { strict: true });
  await shoot(a.page, "create-page-en-light-desktop");
  await a.page.keyboard.press("Escape");
  await step.waitFor({ state: "detached", timeout: 5_000 }).catch(async () => a.page.getByRole("button", { name: "Cancel" }).click());
  ok("Create a page opens Content's own step, titled with the search");

  // 5. Missing pages; then, from To do, a redirect to the page the core suggests: an ordinary draft to publish.
  await a.page.getByRole("navigation", { name: "Statistics sections" }).getByRole("link", { name: "Missing pages" }).click();
  await a.page.getByRole("button", { name: "Create redirect: /jobs" }).waitFor({ timeout: 15_000 });
  await check(a.page, a.errors, "Statistics, Missing pages (en, light, desktop)", { strict: true });
  await shoot(a.page, "missing-en-light-desktop", { fullPage: true });
  await a.page.getByRole("navigation", { name: "Statistics sections" }).getByRole("link", { name: "To do" }).click();
  await a.page.getByRole("button", { name: "Create redirect: /help/size-guide" }).click({ timeout: 15_000 });
  const dialog = a.page.getByTestId("redirect-dialog");
  await dialog.getByTestId("redirect-to").filter({ hasText: "Find your size" }).waitFor({ timeout: 10_000 });
  await check(a.page, a.errors, "the redirect dialog (en, light, desktop)", { strict: true });
  await shoot(a.page, "redirect-en-light-desktop");
  await dialog.getByRole("button", { name: "Create redirect" }).click();
  await a.page.waitForURL(/\/admin\/entries\/[0-9a-f-]+/, { timeout: 15_000 });
  const redirect = new URL(a.page.url()).pathname.split("/").pop();
  const made = await asDev("GET", `entries/${redirect}`);
  if (made.fields.from !== "/help/size-guide" || made.fields.to?.ref?.id !== sizes || made.sys.status !== "unpublished") fail(`the redirect made is ${JSON.stringify({ fields: made.fields, status: made.sys.status })}`);
  await asDev("POST", `entries/${redirect}/publish`, {});
  await until("the address is still a missing page after its redirect was published", async () => !(await asDev("GET", `statistics/missing?site=${site}`)).items.some((m) => m.path === "/help/size-guide"));
  ok("an address that leads nowhere became a redirect to the page the core suggests, and left the list once published");

  // 6. Pages: the list with a page's own numbers beside it; its chart a day at a time by keyboard, and as a table.
  await a.page.goto(`${host}/admin/statistics/pages`);
  const panel = a.page.getByTestId("stats-page-panel");
  await panel.getByRole("heading", { name: "Find your size" }).waitFor({ timeout: 15_000 });
  await check(a.page, a.errors, "Statistics, Pages (en, light, desktop)", { strict: true });
  await shoot(a.page, "pages-en-light-desktop", { fullPage: true });
  const chart = panel.getByTestId("chart").first();
  await chart.getByRole("application").focus();
  await a.page.keyboard.press("End");
  await until(async () => `the chart's last day reads “${await chart.getByRole("status").innerText()}”`, async () => /104 views/.test(await chart.getByRole("status").innerText()));
  await shoot(a.page, "chart-keyboard-en-light-desktop");
  await chart.getByRole("button", { name: "Show as table" }).click();
  await chart.getByRole("table").waitFor({ timeout: 5_000 });
  await check(a.page, a.errors, "a chart as a table (en, light, desktop)", { strict: true });
  await shoot(a.page, "chart-table-en-light-desktop");
  await a.page.getByTestId("list-panel").getByText("Never fetched by AI search").click();
  await a.page.waitForURL(/filter=neverFetchedByAiSearch/, { timeout: 5_000 });
  ok("Pages shows a page's own numbers beside the list, its chart by keyboard and as a table, and filters in the address");

  // 7. Searches, opened to the pages people chose; Sources, people and bots apart.
  await a.page.goto(`${host}/admin/statistics/searches?term=size+chart`);
  await a.page.getByTestId("stats-opened").getByText("Find your size").waitFor({ timeout: 15_000 });
  if ((await a.page.locator("main table b, main script").count()) > 0) fail("a term somebody typed became markup in Searches");
  await check(a.page, a.errors, "Statistics, Searches (en, light, desktop)", { strict: true });
  await shoot(a.page, "searches-en-light-desktop", { fullPage: true });
  await a.page.goto(`${host}/admin/statistics/sources`);
  await a.page.getByText("GPTBot").first().waitFor({ timeout: 15_000 });
  await check(a.page, a.errors, "Statistics, Sources (en, light, desktop)", { strict: true });
  await shoot(a.page, "sources-en-light-desktop", { fullPage: true });
  ok("Searches opens to the pages people chose, and Sources keeps people and bots apart");

  // 8. Today's findings, the editor's numbers, and what unpublishing says of the page's use.
  await a.page.goto(`${host}/admin/`);
  const look = a.page.getByTestId("today-findings");
  await look.waitFor({ timeout: 15_000 });
  if ((await look.getByRole("listitem").count()) !== 4) fail(`Today shows ${await look.getByRole("listitem").count()} findings, not the first four`);
  await check(a.page, a.errors, "Today with the findings (en, light, desktop)");
  await shoot(a.page, "home-en-light-desktop", { fullPage: true });
  await a.page.goto(`${host}/admin/entries/${sizes}?locale=en&mode=edit`);
  await a.page.getByRole("tab", { name: "Details" }).click({ timeout: 15_000 });
  const numbers = a.page.getByRole("region", { name: "Statistics" }).or(a.page.locator('section:has(#stats-entry), #stats-entry')).first();
  await numbers.getByText(/104/).first().waitFor({ timeout: 15_000 }).catch(async () => fail(`the editor's Details don't show the page's numbers: ${await a.page.locator("main").innerText()}`));
  await numbers.scrollIntoViewIfNeeded();
  await check(a.page, a.errors, "the editor's Details with the page's numbers (en, light, desktop)");
  await shoot(a.page, "editor-en-light-desktop");
  await a.page.goto(`${host}/admin/content`);
  const row = stageTree(a.page).locator(`[role="row"][data-key="${returns}"]`);
  await stageTree(a.page).locator(`[role="row"][data-key="${home}"]`).waitFor({ timeout: 15_000 });
  await openRow(stageTree(a.page).locator(`[role="row"][data-key="${home}"]`));
  await row.getByRole("button", { name: /^Actions for/ }).click({ timeout: 15_000 });
  await a.page.getByRole("menuitem", { name: /Unpublish/ }).click();
  const unpublish = a.page.getByRole("alertdialog");
  await unpublish.getByTestId("entry-action-use").filter({ hasText: "39 views and 7 fetches by AI" }).waitFor({ timeout: 10_000 }).catch(async () => fail(`unpublishing doesn't say how much the page is used: ${await unpublish.innerText()}`));
  await check(a.page, a.errors, "Unpublish with the page's use (en, light, desktop)");
  await shoot(a.page, "unpublish-en-light-desktop");
  await unpublish.getByRole("button", { name: "Cancel" }).click();
  await a.context.close();
  ok("Today says what is worth a look, the editor shows the page's numbers, and unpublishing says how much it is used");

  // 9. Under All sites the section asks which one, since a site's numbers are its own.
  const every = await open({ chosen: null });
  await every.page.goto(`${host}/admin/statistics`);
  await every.page.getByTestId("stats-sites").waitFor({ timeout: 15_000 });
  await check(every.page, every.errors, "Statistics under All sites (en, light, desktop)", { strict: true });
  await shoot(every.page, "all-sites-en-light-desktop");
  await every.page.getByTestId("stats-sites").getByRole("button").first().click();
  await every.page.getByTestId("finding").first().waitFor({ timeout: 15_000 });
  await every.context.close();
  ok("under All sites Statistics asks for a site, and goes on with the one chosen");

  // 10. Every tab in Norwegian and dark, at a phone's width and at 320 px: long terms, addresses and titles stay inside.
  const tabs = [["todo", "", '[data-testid="finding"]'], ["pages", "/pages", "main table"], ["searches", "/searches", "main table"], ["missing", "/missing", "main table"], ["sources", "/sources", "main section"]];
  for (const v of [
    { lang: "nb", theme: "dark", device: "desktop" },
    { lang: "en", theme: "light", device: "phone" },
    { lang: "nb", theme: "dark", device: "phone" },
    { lang: "nb", theme: "light", viewport: { width: 320, height: 720 }, label: "nb-light-320" },
  ]) {
    const label = v.label ?? `${v.lang}-${v.theme}-${v.device}`;
    const b = await open(v);
    for (const [name, path, ready] of tabs) {
      await b.page.goto(`${host}/admin/statistics${path}`);
      await b.page.locator(ready).first().waitFor({ timeout: 15_000 });
      await quiet(b.page);
      const cut = await b.page.locator('.tabs [aria-current="page"]').evaluate((el) => el.getBoundingClientRect().right - el.parentElement.getBoundingClientRect().right);
      if (cut > 1) fail(`Statistics, ${name} (${label}): its own tab is cut by ${Math.round(cut)}px`);
      await noSidewaysScroll(b.page, `Statistics, ${name} (${label})`);
      await check(b.page, b.errors, `Statistics, ${name} (${label})`, { strict: true });
      await shoot(b.page, `${name}-${label}`, { fullPage: true });
    }
    // Where there is no room beside the list, a page's numbers open over it.
    if (v.device !== "desktop") {
      await b.page.goto(`${host}/admin/statistics/pages?entry=${sizes}&locale=en`);
      await b.page.getByRole("dialog").getByTestId("stats-page-panel").waitFor({ timeout: 15_000 });
      await check(b.page, b.errors, `a page's numbers (${label})`, { strict: true });
      await shoot(b.page, `page-${label}`);
    }
    await b.context.close();
  }
  ok(`Statistics is axe and CSP clean in English and Norwegian, light and dark, from 320 px up; ${written.length} screenshots in ${out}`);
  return written;
}

/**
 * Forms (13-admin.md#forms) on a real host with the package on: a form made through the API and submissions posted
 * through the endpoint (two normal, one spam), then on a desktop and a phone: the list with counts, the inbox opened on
 * unhandled, one submission read (its answers as text and never as links), handled with Undo, the filters, the CSV
 * export as a file, spam moved out of the spam folder, one deleted through its dry run, and the counts after it.
 * Screenshots in artifacts/admin-shots/forms/.
 */
export async function formsFlow({ browser, host, storageState, out, dev }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open, check, shoot, until } = flowKit({ browser, host, out, asDev, written });
  const site = "main";
  const openAsOla = (options = {}) => open({ storageState, ...options });
  const textOf = (locator) => locator.evaluate((el) => el.textContent ?? "");
  const { secret: submitToken } = await asDev("POST", "tokens", { kind: "service", name: "Website forms", scopes: ["forms:submit"] });
  const makeForm = async (title) => {
    const made = await asDev("POST", "entries", {
      type: "form",
      site,
      locale: "en",
      target: "shared",
      fields: {
        title,
        submitText: "Send",
        successMessage: "Thank you for your message. We reply by email.",
        inputs: [
          { key: "name", type: "formShortTextInput", fields: { label: "Your name", required: true, name: "name" } },
          { key: "email", type: "formEmailInput", fields: { label: "Email", required: true, name: "email" } },
          { key: "message", type: "formLongTextInput", fields: { label: "Message", required: true, name: "message" } },
        ],
      },
    });
    const id = made.entry.id;
    await asDev("POST", `entries/${id}/publish`, { locales: ["en"] });
    return id;
  };
  const submit = async (form, name, email, message, spam = false) => {
    const id = randomUUID();
    const response = await fetch(`${host}/api/authoring/v1/forms/submit`, {
      method: "POST",
      headers: { Authorization: `Bearer ${submitToken}`, "Content-Type": "application/json" },
      body: JSON.stringify({
        id,
        form,
        site,
        locale: "en",
        page: "/contact",
        answers: { name, email, message },
        ...(spam ? { hidden: "a bot filled this in" } : {}),
      }),
    });
    const body = await response.json().catch(() => null);
    if (response.status !== 200 || body?.status !== "sent") fail(`a form submission answered ${response.status} ${JSON.stringify(body)}`);
    return id;
  };

  // ---- Desktop ----
  const title = "Contact us";
  const form = await makeForm(title);
  const firstId = await submit(form, "Ada Lovelace", "ada@example.com", "Hello! We would like to visit on Sunday.");
  const secondId = await submit(form, "Grace Hopper", "grace@example.com", "Hello <b>not HTML</b> at https://example.com/info");
  const thirdId = await submit(form, "Ola Nordmann", "ola@example.com", "Hei! Når er biblioteket åpent i påsken?");
  const fourthId = await submit(form, "Mina Sørensen", "mina@example.com", "Can you send the spring programme by post?");
  const fifthId = await submit(form, "Tobias Lind", "tobias@example.com", "Please call me back.\nI am free after 15:00.");
  const longLine = "This is a very long question about opening hours, group visits, the reading room and what the library offers on Sundays. ".repeat(5).trim();
  const sixthId = await submit(form, "Long Question", "long@example.com", `${longLine}\nAnd a second line of the message.`);
  const spamId = await submit(form, "Promo", "promo@example.com", "Buy cheap tickets now!", true);
  const a = await openAsOla({ device: "desktop" });
  await a.page.goto(`${host}/admin/forms`);
  const formRow = a.page.locator(`[data-testid="form-row"][data-form="${form}"]`);
  await formRow.waitFor({ timeout: 15_000 });
  if (!(await textOf(formRow.getByTestId("forms-unhandled"))).includes("6 unhandled")) fail(`the list doesn't show 6 unhandled: ${await formRow.innerText()}`);
  if (!(await textOf(formRow.getByTestId("forms-submissions"))).includes("6 submissions")) fail(`the list doesn't show 6 submissions: ${await formRow.innerText()}`);
  if (!(await textOf(formRow.getByTestId("forms-spam"))).includes("1 in spam")) fail(`the list doesn't show 1 in spam: ${await formRow.innerText()}`);
  if (!((await formRow.getByRole("link", { name: "Edit form: Contact us" }).getAttribute("href")) ?? "").endsWith(`/admin/entries/${form}`)) fail("the form has no link to the ordinary editor");
  await check(a.page, a.errors, "Forms, the list (en, light, desktop)", { strict: true });
  await shoot(a.page, "forms-en-light-desktop", { fullPage: true });
  ok("the Forms section lists the form with its counts and a link to the editor");

  await formRow.getByTestId(`form-open-${form}`).click();
  await a.page.getByTestId("forms-submission-list").waitFor({ timeout: 15_000 });
  await until("the inbox doesn't show the six unhandled submissions newest first", async () => {
    const rowIds = await a.page.getByTestId("submission-row").evaluateAll((rows) => rows.map((row) => row.getAttribute("data-submission")));
    return JSON.stringify(rowIds) === JSON.stringify([sixthId, fifthId, fourthId, thirdId, secondId, firstId]);
  });
  const longRowText = await a.page.getByTestId(`open-${sixthId}`).innerText();
  for (const expected of ["Long Question", "long@example.com", "This is a very long question about opening hours"]) if (!longRowText.includes(expected)) fail(`the long submission's row doesn't show "${expected}": ${longRowText}`);
  const cutStyle = await a.page.getByTestId(`open-${sixthId}`).getByTestId("row-rest").evaluate((el) => getComputedStyle(el).textOverflow);
  if (cutStyle !== "ellipsis") fail(`the long submission's row isn't cut with an ellipsis: ${cutStyle}`);
  const multiRowText = await a.page.getByTestId(`open-${fifthId}`).innerText();
  for (const expected of ["Tobias Lind", "tobias@example.com", "Please call me back."]) if (!multiRowText.includes(expected)) fail(`the multi-line submission's row doesn't show "${expected}": ${multiRowText}`);
  const graceRowText = await a.page.getByTestId(`open-${secondId}`).innerText();
  for (const expected of ["Grace Hopper", "grace@example.com", "Hello <b>not HTML</b> at https://example.com/info"]) if (!graceRowText.includes(expected)) fail(`the inbox row doesn't show "${expected}": ${graceRowText}`);
  await check(a.page, a.errors, "Forms, the inbox (en, light, desktop)", { strict: true });
  await shoot(a.page, "inbox-en-light-desktop", { fullPage: true });

  // Read one: its answers as text, never markup or a link; no answer in the address or storage.
  await a.page.getByTestId(`open-${secondId}`).click();
  const detail = a.page.getByTestId("submission-detail");
  await detail.waitFor({ timeout: 15_000 });
  await detail.getByTestId("submission-actions").waitFor({ timeout: 15_000 });
  const cutRow = await a.page.getByTestId(`open-${sixthId}`).getByTestId("row-rest").evaluate((el) => ({ over: el.scrollWidth > el.clientWidth, style: getComputedStyle(el).textOverflow }));
  if (!cutRow.over || cutRow.style !== "ellipsis") fail(`the long submission's row isn't cut with an ellipsis beside the submission: ${JSON.stringify(cutRow)}`);
  const detailText = await detail.innerText();
  for (const expected of ["Grace Hopper", "grace@example.com", "Hello <b>not HTML</b> at https://example.com/info"]) if (!detailText.includes(expected)) fail(`the submission doesn't show "${expected}": ${detailText}`);
  if ((await detail.locator('[data-testid="answer-value"] b, [data-testid="answer-value"] img, [data-testid="answer-value"] script').count()) > 0) fail("an answer became markup");
  if ((await detail.locator('[data-testid="answer-value"] a').count()) > 0) fail("an address in an answer became a link");
  const kept = await a.page.evaluate(() => [location.href, JSON.stringify(localStorage), JSON.stringify(sessionStorage)].join("\n"));
  for (const secret of ["grace@example.com", "Hello <b>not HTML</b>"]) if (kept.includes(secret)) fail(`the answer "${secret}" is in the address or browser storage`);
  const [listWidth, detailWidth] = await a.page.evaluate(() => [
    document.querySelector('[data-testid="forms-submission-list"]')?.getBoundingClientRect().width ?? 0,
    document.querySelector('[data-testid="submission-detail"]')?.getBoundingClientRect().width ?? 0,
  ]);
  if (Math.abs(listWidth - detailWidth) > 80) fail(`the list (${Math.round(listWidth)} px) and the submission (${Math.round(detailWidth)} px) aren't about equal width`);
  await check(a.page, a.errors, "Forms, one submission (en, light, desktop)", { strict: true });
  await shoot(a.page, "submission-en-light-desktop");
  // The multi-line one in full, reached with Previous, to check lines stay text.
  await detail.getByTestId("submission-previous").click();
  await until("the previous submission didn't open", async () => (await a.page.getByTestId("submission-detail").getByTestId("submission-answers").innerText().catch(() => "")).includes("Hei!"));
  await detail.getByTestId("submission-previous").click();
  await until("the second previous submission didn't open", async () => (await a.page.getByTestId("submission-detail").getByTestId("submission-answers").innerText().catch(() => "")).includes("Can you send the spring programme"));
  await detail.getByTestId("submission-previous").click();
  await until("the multi-line submission didn't open", async () => (await a.page.getByTestId("submission-detail").getByTestId("submission-answers").innerText().catch(() => "")).includes("I am free after 15:00."));
  await shoot(a.page, "submission-multiline-en-light-desktop");
  await a.page.getByTestId("submission-close").click();
  await a.page.getByTestId(`open-${secondId}`).click();
  await detail.getByTestId("submission-handle").waitFor({ timeout: 15_000 });

  // Mark as handled: the next unhandled opens, Undo brings the row back, then it is handled again.
  await detail.getByTestId("submission-handle").click();
  await a.page.getByTestId("toast").getByText("Marked as handled.").waitFor({ timeout: 10_000 });
  await until("the handled row stayed in the unhandled list", async () => (await a.page.getByTestId(`open-${secondId}`).count()) === 0);
  if ((await a.page.getByTestId("forms-tab-inbox-count").innerText()) !== "5") fail(`the inbox count after handling is ${await a.page.getByTestId("forms-tab-inbox-count").innerText()}`);
  await a.page.getByTestId("toast").getByRole("button", { name: "Undo" }).click();
  await a.page.getByTestId(`open-${secondId}`).waitFor({ timeout: 15_000 });
  await a.page.getByTestId(`open-${secondId}`).click();
  const again = a.page.getByTestId("submission-detail");
  await again.getByTestId("submission-handle").click();
  await until("the handled row stayed in the unhandled list after handling again", async () => (await a.page.getByTestId(`open-${secondId}`).count()) === 0);
  await a.page.getByTestId("submission-close").click();
  await a.page.getByTestId("forms-filter-all").click();
  const handledRow = a.page.locator(`[data-testid="submission-row"][data-submission="${secondId}"]`);
  await handledRow.waitFor({ timeout: 15_000 });
  if (!(await handledRow.innerText()).includes("Handled by Ola Nordmann")) fail(`the handled row doesn't say who handled it: ${await handledRow.innerText()}`);
  if ((await handledRow.getByTestId("row-dot").count()) !== 0) fail("a handled row has the unhandled dot");
  await a.page.getByTestId("forms-filter-unhandled").click();
  await a.page.getByTestId(`open-${firstId}`).waitFor({ timeout: 15_000 });
  ok("a submission was read as text, handled, undone and handled again, and the filter shows it as handled by Ola");

  // Export as CSV: a file of its own, with the answers, and no spam.
  const [download] = await Promise.all([a.page.waitForEvent("download"), a.page.getByTestId("forms-export").click()]);
  const csvPath = await download.path();
  const csv = readFileSync(csvPath, "utf8");
  for (const expected of ["\uFEFFreceived,locale,name,email,message", "Ada Lovelace", "Grace Hopper", "https://example.com/info", "Please call me back."]) if (!csv.includes(expected)) fail(`the CSV doesn't hold "${expected}": ${csv.slice(0, 400)}`);
  if (csv.includes("Buy cheap tickets now!")) fail("the CSV of the inbox includes spam");
  if (!download.suggestedFilename().endsWith(".csv")) fail(`the exported file isn't named .csv: ${download.suggestedFilename()}`);
  ok("the inbox exported as a CSV file with the answers and without spam");

  // The spam folder: one spam, moved out with Not spam, and back in the inbox.
  await a.page.getByTestId("forms-tab-spam").click();
  await a.page.getByTestId(`not-spam-${spamId}`).waitFor({ timeout: 15_000 });
  await check(a.page, a.errors, "Forms, spam (en, light, desktop)", { strict: true });
  await shoot(a.page, "spam-en-light-desktop", { fullPage: true });
  await a.page.getByTestId(`not-spam-${spamId}`).click();
  await a.page.getByText("Moved out of spam.").waitFor({ timeout: 10_000 });
  await until("the submission stayed in spam after Not spam", async () => (await a.page.getByTestId(`not-spam-${spamId}`).count()) === 0);
  if ((await a.page.getByTestId("forms-tab-spam-count").innerText()) !== "0") fail("the spam count didn't drop after Not spam");
  await a.page.getByTestId("forms-tab-inbox").click();
  await a.page.getByTestId(`open-${spamId}`).waitFor({ timeout: 15_000 });

  // Delete one from its opened submission: the dry run's count in the dialog, then the call with its confirm token.
  await a.page.getByTestId(`open-${firstId}`).click();
  const toDelete = a.page.getByTestId("submission-detail");
  await toDelete.getByTestId("submission-delete").waitFor({ timeout: 15_000 });
  await toDelete.getByTestId("submission-delete").click();
  const deleteDialog = a.page.getByTestId("delete-submission-dialog");
  await deleteDialog.getByText("Permanently deletes 1 submission. This can't be undone.").waitFor({ timeout: 15_000 });
  await deleteDialog.getByTestId("delete-submission-confirm").click();
  await a.page.getByText("Submission deleted.").waitFor({ timeout: 10_000 });
  await until("the deleted submission stayed in the inbox", async () => (await a.page.getByTestId(`open-${firstId}`).count()) === 0);
  ok("spam was moved back to the inbox and a submission was deleted through its dry run");

  // Recipients, in the same form page.
  await a.page.getByTestId("forms-tab-recipients").click();
  await a.page.getByRole("textbox", { name: "Email addresses" }).waitFor({ timeout: 15_000 });
  await check(a.page, a.errors, "Forms, recipients (en, light, desktop)", { strict: true });
  await shoot(a.page, "recipients-en-light-desktop", { fullPage: true });

  // Back to the list: the counts followed every change, without a reload.
  await a.page.getByRole("link", { name: "Forms" }).first().click();
  await formRow.waitFor({ timeout: 15_000 });
  if (!(await textOf(formRow.getByTestId("forms-unhandled"))).includes("5 unhandled")) fail(`the list's unhandled count isn't 5: ${await formRow.innerText()}`);
  await shoot(a.page, "forms-after-en-light-desktop", { fullPage: true });
  await a.context.close();

  // Norwegian and dark, inside the whole admin too.
  for (const variant of [
    { lang: "nb", theme: "dark", label: "nb-dark" },
    { lang: "nb", theme: "light", label: "nb-light" },
    { lang: "en", theme: "dark", label: "en-dark" },
  ]) {
    const other = await openAsOla({ lang: variant.lang, theme: variant.theme, device: "desktop" });
    await other.page.goto(`${host}/admin/forms`);
    await other.page.getByTestId("forms-list").waitFor({ timeout: 15_000 });
    await other.page.mouse.move(1, 1);
    await noSidewaysScroll(other.page, `Forms (${variant.label}, desktop)`);
    await check(other.page, other.errors, `Forms (${variant.label}, desktop)`, { strict: true });
    await shoot(other.page, `forms-${variant.label}-desktop`, { fullPage: true });
    await other.page.locator(`[data-testid="form-row"][data-form="${form}"]`).getByTestId(`form-open-${form}`).click();
    await other.page.getByTestId("forms-submission-list").waitFor({ timeout: 15_000 });
    await other.page.mouse.move(1, 1);
    await check(other.page, other.errors, `Forms, the inbox (${variant.label}, desktop)`, { strict: true });
    await shoot(other.page, `inbox-${variant.label}-desktop`, { fullPage: true });
    await other.context.close();
  }

  // ---- Phone ----
  const phoneTitle = "Support form";
  const phoneForm = await makeForm(phoneTitle);
  const phoneFirst = await submit(phoneForm, "Phone One", "phone.one@example.com", "A question from a phone.");
  const phoneSecond = await submit(phoneForm, "Phone Two", "phone.two@example.com", "Another question from a phone.");
  const phoneSpam = await submit(phoneForm, "Phone Spam", "phone.spam@example.com", "Phone spam!", true);
  const b = await openAsOla({ device: "phone" });
  await b.page.goto(`${host}/admin/forms`);
  const phoneRow = b.page.locator(`[data-testid="form-row"][data-form="${phoneForm}"]`);
  await phoneRow.waitFor({ timeout: 15_000 });
  await noSidewaysScroll(b.page, "Forms, the list (en, light, phone)");
  await check(b.page, b.errors, "Forms, the list (en, light, phone)", { strict: true });
  await shoot(b.page, "forms-en-light-phone", { fullPage: true });
  await phoneRow.getByTestId(`form-open-${phoneForm}`).click();
  await b.page.getByTestId("forms-submission-list").waitFor({ timeout: 15_000 });
  await noSidewaysScroll(b.page, "Forms, the inbox (en, light, phone)");
  await check(b.page, b.errors, "Forms, the inbox (en, light, phone)", { strict: true });
  await shoot(b.page, "inbox-en-light-phone", { fullPage: true });
  await b.page.getByTestId(`open-${phoneSecond}`).click();
  const phoneDialog = b.page.getByRole("dialog");
  const phoneDetail = phoneDialog.getByTestId("submission-detail");
  await phoneDetail.waitFor({ timeout: 15_000 });
  await phoneDetail.getByTestId("submission-actions").waitFor({ timeout: 15_000 });
  const phoneText = await phoneDetail.innerText();
  for (const expected of ["Phone Two", "phone.two@example.com", "Another question from a phone."]) if (!phoneText.includes(expected)) fail(`the phone's submission doesn't show "${expected}": ${phoneText}`);
  const phoneKept = await b.page.evaluate(() => [location.href, JSON.stringify(localStorage), JSON.stringify(sessionStorage)].join("\n"));
  for (const secret of ["phone.two@example.com", "Another question from a phone."]) if (phoneKept.includes(secret)) fail(`the answer "${secret}" is in the address or browser storage on the phone`);
  await check(b.page, b.errors, "Forms, one submission (en, light, phone)", { strict: true });
  await shoot(b.page, "submission-en-light-phone");
  await phoneDetail.getByTestId("submission-handle").click();
  await b.page.getByTestId("toast").getByText("Marked as handled.").waitFor({ timeout: 10_000 });
  await b.page.getByTestId("toast").getByRole("button", { name: "Undo" }).click();
  await until("the phone's handled row didn't come back on Undo", async () => (await b.page.getByTestId(`open-${phoneSecond}`).count()) > 0);
  await b.page.getByTestId("submission-close").click();
  await b.page.getByTestId(`open-${phoneSecond}`).click();
  const phoneAgain = b.page.getByRole("dialog").getByTestId("submission-detail");
  await phoneAgain.getByTestId("submission-handle").waitFor({ timeout: 15_000 });
  await phoneAgain.getByTestId("submission-handle").click();
  await until("the phone's handled row stayed in the unhandled list", async () => (await b.page.getByTestId(`open-${phoneSecond}`).count()) === 0);
  await b.page.getByTestId("submission-close").click();
  const [phoneDownload] = await Promise.all([b.page.waitForEvent("download"), b.page.getByTestId("forms-export").click()]);
  const phoneCsv = readFileSync(await phoneDownload.path(), "utf8");
  for (const expected of ["Phone One", "Phone Two"]) if (!phoneCsv.includes(expected)) fail(`the phone's CSV doesn't hold "${expected}"`);
  if (phoneCsv.includes("Phone Spam")) fail("the phone's CSV of the inbox includes spam");
  await b.page.getByTestId("forms-tab-spam").click();
  await b.page.getByTestId(`not-spam-${phoneSpam}`).waitFor({ timeout: 15_000 });
  await b.page.getByTestId(`not-spam-${phoneSpam}`).click();
  await b.page.getByText("Moved out of spam.").waitFor({ timeout: 10_000 });
  await b.page.getByTestId("forms-tab-inbox").click();
  await b.page.getByTestId(`open-${phoneSpam}`).waitFor({ timeout: 15_000 });
  await b.page.getByTestId(`open-${phoneFirst}`).click();
  const phoneToDelete = b.page.getByRole("dialog").getByTestId("submission-detail");
  await phoneToDelete.getByTestId("submission-delete").waitFor({ timeout: 15_000 });
  await phoneToDelete.getByTestId("submission-delete").click();
  const phoneDelete = b.page.getByTestId("delete-submission-dialog");
  await phoneDelete.getByText("Permanently deletes 1 submission. This can't be undone.").waitFor({ timeout: 15_000 });
  await phoneDelete.getByTestId("delete-submission-confirm").click();
  await b.page.getByText("Submission deleted.").waitFor({ timeout: 10_000 });
  await until("the phone's deleted submission stayed in the inbox", async () => (await b.page.getByTestId(`open-${phoneFirst}`).count()) === 0);
  await noSidewaysScroll(b.page, "Forms, the inbox after deleting (en, light, phone)");
  await b.context.close();

  // ---- The form itself, in two languages ----
  const inputs = (name, topic, choices) => [
    { key: "name", type: "formShortTextInput", fields: { label: name, required: true, name: "name" } },
    { key: "topic", type: "formChoiceInput", fields: { label: topic, required: true, name: "topic", options: choices.map((label, i) => ({ key: `o${i + 1}`, type: "formOption", fields: { label } })) } },
  ];
  const signUp = await asDev("POST", "entries", {
    type: "form",
    site,
    locale: "en",
    fields: { title: "Sign up", submitText: "Send", successMessage: "Thank you. We have your place.", inputs: inputs("Your name", "Which evening?", ["Tuesday", "Thursday"]) },
  });
  const twoLanguages = signUp.entry.id;
  await asDev("POST", `entries/${twoLanguages}/locales`, {
    locale: "nb",
    from: "en",
    fields: { title: "Meld deg på", submitText: "Send inn", successMessage: "Takk. Du har fått plass.", inputs: inputs("Navnet ditt", "Hvilken kveld?", ["Tirsdag", "Torsdag"]) },
  });
  await asDev("POST", `entries/${twoLanguages}/publish`, {});
  const inputsOf = async (locale) => (await asDev("GET", `entries/${twoLanguages}?locale=${locale}`)).fields.inputs;
  const c = await openAsOla({ device: "desktop" });
  await c.page.goto(`${host}/admin/entries/${twoLanguages}?locale=en&mode=edit`);
  const inputList = c.page.locator('[data-path="inputs"]');
  await inputList.waitFor({ timeout: 15_000 });
  await inputList.getByRole("button", { name: /^Add to / }).last().click();
  await c.page.getByRole("menuitem", { name: "Phone" }).click();
  // The last card: an input's options are cards of their own, inside its card.
  const added = inputList.locator(".item-card").last();
  await added.locator('[data-path^="inputs"][data-path$=".label"] input').waitFor({ timeout: 10_000 });
  await added.locator('[data-path$=".label"] input').fill("Phone number");
  await added.locator('[data-path$=".label"] input').press("Tab");
  await until("the new input isn't in both languages, with its label only in English", async () => {
    const [en, nb] = [await inputsOf("en"), await inputsOf("nb")];
    return en.length === 3 && nb.length === 3 && nb[2].key === en[2].key && en[2].fields.label === "Phone number" && !nb[2].fields.label && nb[0].fields.label === "Navnet ditt";
  });
  await check(c.page, c.errors, "A form in the editor (en, light, desktop)", { strict: true });
  await shoot(c.page, "form-editor-en-light-desktop");
  await c.page.goto(`${host}/admin/entries/${twoLanguages}?locale=nb&mode=edit`);
  const hint = c.page.getByTestId("matched-hint").filter({ hasText: "Phone number" }).first();
  await hint.waitFor({ timeout: 15_000 });
  await hint.scrollIntoViewIfNeeded();
  await check(c.page, c.errors, "A form's Norwegian texts in the editor (en, light, desktop)", { strict: true });
  await shoot(c.page, "form-editor-in-norwegian-en-light-desktop");
  const norwegian = c.page.locator('[data-path="inputs"] .item-card').last().locator('[data-path$=".label"] input');
  await norwegian.fill("Telefonnummer");
  await norwegian.press("Tab");
  await until("the Norwegian label wasn't saved, or changed the English one", async () => (await inputsOf("nb"))[2].fields.label === "Telefonnummer" && (await inputsOf("en"))[2].fields.label === "Phone number");
  await asDev("POST", `entries/${twoLanguages}/publish`, {});
  await c.context.close();
  ok("an input added in English came to the Norwegian form with the English label as a hint, and both were published");

  // ---- Creating a form from a page in two languages, writing its texts and publishing both ----
  const treeRoot = (await asDev("GET", "sites/main/tree?limit=1")).items[0]?.id;
  if (!treeRoot) fail("the main site has no front page to put a page under");
  const homeNow = await asDev("GET", `entries/${treeRoot}`);
  if (!(homeNow.sys?.locales ?? []).includes("nb")) {
    await asDev("POST", `entries/${treeRoot}/locales`, { locale: "nb", target: "shared", fields: { slug: "hjem", heading: "Velkommen" } });
    await asDev("POST", `entries/${treeRoot}/publish`, { locales: ["nb"] });
  }
  const fromPage = (
    await asDev("POST", "entries", {
      type: "landingPage",
      site,
      parent: treeRoot,
      locale: "en",
      target: "shared",
      fields: { slug: "from-a-page", heading: "Write to us" },
    })
  ).entry.id;
  await asDev("POST", `entries/${fromPage}/locales`, {
    locale: "nb",
    target: "shared",
    fields: { slug: "skriv-til-oss", heading: "Skriv til oss" },
  });
  const fromPageEditor = await openAsOla({ device: "desktop" });
  await fromPageEditor.page.goto(`${host}/admin/entries/${fromPage}?locale=en&mode=edit`);
  const formField = fromPageEditor.page.locator('[data-path="form"]');
  await formField.waitFor({ timeout: 15_000 });
  await formField.getByRole("button", { name: /Choose/ }).click();
  const fromPagePicker = fromPageEditor.page.getByTestId("entry-picker");
  await fromPagePicker.getByRole("button", { name: "Create new…" }).click();
  const fromPageStep = fromPagePicker.getByTestId("create-step");
  const namedLanguages = (await fromPageStep.getByTestId("create-languages").textContent()) ?? "";
  if (!namedLanguages.includes("English") || !namedLanguages.includes("Norwegian Bokmål")) {
    fail(`the create dialog doesn't name the new form's languages: ${namedLanguages}`);
  }
  await fromPageStep.getByRole("textbox", { name: "Title" }).fill("Contact us");
  await check(fromPageEditor.page, fromPageEditor.errors, "creating a form from a page (en, light, desktop)", { strict: true });
  await shoot(fromPageEditor.page, "form-from-page-create-en-light-desktop");
  await fromPageStep.getByRole("button", { name: "Create" }).click();
  const fromPageForm = fromPagePicker.getByTestId("create-form");
  await fromPageForm.locator('[data-path="title"] input').waitFor({ timeout: 15_000 });
  await fromPageForm.locator('[data-path="submitText"] input').fill("Send");
  await fromPageForm.locator('[data-path="successMessage"] input').fill("Thank you. We will reply soon.");
  await fromPageForm.getByRole("button", { name: /^Add to / }).click();
  await fromPageEditor.page.getByRole("menuitem", { name: "Short text" }).click();
  const fromPageInput = fromPageForm.locator('[data-path="inputs"] .item-card').last();
  await fromPageInput.locator('[data-path$=".label"] input').waitFor({ timeout: 10_000 });
  await fromPageInput.locator('[data-path$=".label"] input').fill("Your question");
  await fromPageInput.locator('[data-path$=".label"] input').press("Tab");
  await fromPageForm.getByRole("button", { name: "Done" }).click();
  await fromPagePicker.waitFor({ state: "detached", timeout: 15_000 });
  let fromPageFormId = null;
  await until("the page didn't save its new form", async () => {
    const read = await asDev("GET", `entries/${fromPage}?locale=en`);
    fromPageFormId = read.fields?.form?.id ?? null;
    return typeof fromPageFormId === "string";
  });
  await until("the form doesn't have both languages with the same question and an empty Norwegian text", async () => {
    const [en, nb] = await Promise.all([asDev("GET", `entries/${fromPageFormId}?locale=en`), asDev("GET", `entries/${fromPageFormId}?locale=nb`)]);
    const enInput = en.fields?.inputs?.[0];
    const nbInput = nb.fields?.inputs?.[0];
    return en.sys?.locales?.includes("nb") && enInput?.fields?.label === "Your question" && nbInput?.key === enInput.key && !nbInput?.fields?.label;
  });
  ok("creating a form from a two-language page gave it English and Norwegian, with the same question and an empty Norwegian text");

  await fromPageEditor.page.goto(`${host}/admin/entries/${fromPageFormId}?locale=nb&mode=edit`);
  const nbTitle = fromPageEditor.page.locator('[data-path="title"] input');
  await nbTitle.waitFor({ timeout: 15_000 });
  await nbTitle.fill("Kontakt oss");
  await fromPageEditor.page.locator('[data-path="submitText"] input').fill("Send inn");
  await fromPageEditor.page.locator('[data-path="successMessage"] input').fill("Takk. Vi svarer snart.");
  const nbQuestion = fromPageEditor.page.locator('[data-path="inputs"] .item-card').first().locator('[data-path$=".label"] input');
  await nbQuestion.waitFor({ timeout: 10_000 });
  await nbQuestion.fill("Spørsmålet ditt");
  await nbQuestion.press("Tab");
  await until("the Norwegian texts weren't saved or changed the English ones", async () => {
    const [en, nb] = await Promise.all([asDev("GET", `entries/${fromPageFormId}?locale=en`), asDev("GET", `entries/${fromPageFormId}?locale=nb`)]);
    return (
      nb.fields?.title === "Kontakt oss" &&
      nb.fields?.submitText === "Send inn" &&
      nb.fields?.successMessage === "Takk. Vi svarer snart." &&
      nb.fields?.inputs?.[0]?.fields?.label === "Spørsmålet ditt" &&
      en.fields?.inputs?.[0]?.fields?.label === "Your question"
    );
  });
  await check(fromPageEditor.page, fromPageEditor.errors, "the form created from a page, in Norwegian (en, light, desktop)", { strict: true });
  await shoot(fromPageEditor.page, "form-from-page-norwegian-en-light-desktop");
  await asDev("POST", `entries/${fromPageFormId}/publish`, { locales: ["en", "nb"] });
  await asDev("PATCH", `entries/${fromPage}`, { locale: "nb", target: "shared", set: { form: fromPageFormId } });
  await asDev("POST", `entries/${fromPage}/publish`, {});
  for (const locale of ["en", "nb"]) {
    const live = await (await fetch(`${host}/api/query/v1/entries/${fromPage}?site=main&locale=${locale}`)).json();
    if (live.fields?.form?.id !== fromPageFormId) fail(`the published page in ${locale} doesn't show the new form: ${JSON.stringify(live)}`);
  }
  await fromPageEditor.context.close();
  ok("the form created from a page was written in both languages and published, and the page is live in both with it");

  // ---- A publish refused for a missing language: add it from the refusal, keep the dialog open, and publish again ----
  const addMissingLanguage = async ({ lang, title, slug }) => {
    const missingForm = (
      await asDev("POST", "entries", {
        type: "form",
        site,
        locale: "en",
        target: "shared",
        fields: {
          title,
          submitText: "Send",
          successMessage: "Thank you.",
          inputs: [{ key: "name", type: "formShortTextInput", fields: { label: "Your name", name: "name" } }],
        },
      })
    ).entry.id;
    await asDev("POST", `entries/${missingForm}/publish`, { locales: ["en"] });
    const blockedPage = (
      await asDev("POST", "entries", {
        type: "landingPage",
        site,
        parent: treeRoot,
        locale: "en",
        target: "shared",
        fields: { slug, heading: `Ask a question (${lang})`, form: missingForm },
      })
    ).entry.id;
    await asDev("POST", `entries/${blockedPage}/locales`, {
      locale: "nb",
      target: "shared",
      fields: { slug: `${slug}-nb`, heading: "Still et spørsmål", form: missingForm },
    });
    const opened = await openAsOla({ device: "desktop", lang });
    await opened.page.goto(`${host}/admin/entries/${blockedPage}?locale=en&mode=edit`);
    await opened.page.getByTestId("editor-publish").click({ timeout: 20_000 });
    const dialog = opened.page.getByTestId("publish-entry");
    const addLanguage = dialog.getByTestId(`add-language-${missingForm}-nb`);
    await addLanguage.waitFor({ timeout: 15_000 }).catch(async () => fail(`the refusal has no button to add Norwegian: ${await dialog.innerText().catch(() => "")}`));
    await check(opened.page, opened.errors, `a publish refused for a missing form language (${lang}, light, desktop)`, { strict: true });
    if (lang === "en") await shoot(opened.page, "form-missing-language-refusal-en-light-desktop");
    await addLanguage.click();
    const addedNotice = dialog.getByTestId(`language-added-${missingForm}-nb`);
    await addedNotice.waitFor({ timeout: 15_000 });
    // The dialog rechecks itself: the missing-language refusal goes, the added notice stays, and publish is available without closing it.
    await until("the refusal is still shown after adding the form's language", async () => (await dialog.locator('[data-code="targetLanguageMissing"]').count()) === 0);
    await dialog.getByTestId("publish-confirm").and(opened.page.locator(":enabled")).waitFor({ timeout: 15_000 }).catch(async () => fail(`the page still can't be published after adding the form's language: ${await dialog.innerText().catch(() => "")}`));
    const openInLanguage = addedNotice.getByRole("button");
    await openInLanguage.waitFor({ timeout: 10_000 });
    if (!((await openInLanguage.textContent()) ?? "").includes(title)) fail(`the offer to open the form doesn't name it: ${await openInLanguage.textContent()}`);
    await check(opened.page, opened.errors, `the publish dialog right after adding the form's language (${lang}, light, desktop)`, { strict: true });
    await shoot(opened.page, `form-missing-language-added-${lang}-light-desktop`);
    return { opened, dialog, missingForm, blockedPage, openInLanguage };
  };

  const enMissing = await addMissingLanguage({ lang: "en", title: "Question form", slug: "ask-a-question" });
  await enMissing.dialog.getByTestId("publish-confirm").click();
  await enMissing.opened.page.getByTestId("toast").waitFor({ timeout: 15_000 });
  await until("the page with the form isn't live in both languages", async () => {
    for (const locale of ["en", "nb"]) {
      const response = await fetch(`${host}/api/query/v1/entries/${enMissing.blockedPage}?site=main&locale=${locale}`);
      if (!response.ok) return false;
      const live = await response.json();
      if (!live.fields?.heading) return false;
    }
    return true;
  });
  await enMissing.opened.context.close();
  ok("a refused publish offered Add Norwegian to the form, rechecked without closing the dialog, kept the added notice, and let the page publish");

  const nbMissing = await addMissingLanguage({ lang: "nb", title: "Spørsmålsskjema", slug: "still-et-sporsmal-ny" });
  await nbMissing.opened.context.close();
  ok("the same refusal and the notice after adding the language are shown in Norwegian");

  ok(`Forms works on a desktop and a phone; ${written.length} screenshots in ${out}`);
  return written;
}

/**
 * A field with an extension's editor (samples/Example.OpeningHoursEditor: the opening hours of a page of its own): edited by
 * keyboard, copied to other days, saved and read again; the core's problem at its day; undone over the page; read-only;
 * loading without moving the form; the built-in editor when the script is missing or throws; Norwegian, dark, a phone.
 * Then the extension's section at /admin/opening-hours: the panel, Find and the trail; two pages linked together and an
 * address with search; its loading and failure pages in English and German, light and dark, on a desktop and at 320 px.
 */
export async function extensionsFlow({ browser, host, storageState, out, dev }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open, check, shoot, until } = flowKit({ browser, host, out, asDev, written });
  const home = (await asDev("GET", "sites/main/tree?limit=1")).items[0]?.id ?? fail("the site has no front page");
  const entry = (await asDev("POST", "entries", { type: "landingPage", site: "main", parent: home, locale: "en", target: "shared", fields: { slug: "workshop-hours", heading: "The workshop", summary: "Repairs while you wait.", body: md("Bring what is torn or worn. We mend it at the counter.") } })).entry.id;
  await asDev("PATCH", `entries/${entry}`, { locale: "nb", target: "shared", set: { slug: "verkstedet", heading: "Verkstedet", body: md("Ta med det som er revnet eller slitt. Vi reparerer det over disk.") } });
  const hours = async () => (await asDev("GET", `entries/${entry}?locale=en`)).fields.openingHours;
  const script = "**/admin/static/ext/opening-hours/*.js";
  const field = (page) => page.getByTestId("editor-drawer").locator('[data-path="openingHours"]');
  const day = (page, key) => page.locator(`[data-day="${key}"]`);
  const show = async (v, locale = "en") => {
    await v.page.goto(`${host}/admin/entries/${entry}?locale=${locale}&mode=edit`);
    await openDrawer(v.page);
    await field(v.page).waitFor({ timeout: 15_000 });
    await field(v.page).evaluate((el) => el.scrollIntoView({ block: "center" }));
  };
  const fits = async (page, label) => {
    const over = await field(page).evaluate((el) => [el, ...el.querySelectorAll("*")].filter((e) => e.scrollWidth > e.clientWidth + 1 && getComputedStyle(e).overflowX !== "hidden" && e.clientWidth > 1).map((e) => e.className).slice(0, 5));
    if (over.length > 0) fail(`the opening hours are wider than their place (${label}): ${over.join(", ")}`);
  };

  // 1. From nothing to a week, by keyboard: Monday until 6:30 PM, copied to the other weekdays in two presses.
  const a = await open({ storageState });
  await a.context.addInitScript(() =>
    window.addEventListener("message", (e) => {
      if (e.data?.type === "aronia:fields" && e.data.entry !== "-") setTimeout(() => document.documentElement.setAttribute("data-e2e-fields", ""), 0);
    }),
  );
  await show(a);
  const add = field(a.page).getByRole("button", { name: "Add opening hours" });
  await add.waitFor({ timeout: 15_000 }).catch(async () => fail(`the extension's editor isn't there: ${await field(a.page).innerText()} ${a.errors.join(" | ")}`));
  await check(a.page, a.errors, "no opening hours (en, light)", { strict: true });
  await shoot(field(a.page), "empty-en-light");
  await add.press("Enter");
  await until("the focus didn't go to the first day", () => day(a.page, "monday").getByRole("checkbox").evaluate((el) => el === document.activeElement), 20);
  await a.page.keyboard.press("Tab");
  for (let i = 0; i < 3; i++) await a.page.keyboard.press("Tab");
  await a.page.keyboard.type("630p", { delay: 30 });
  await until(async () => `Monday's closing time typed isn't saved: ${JSON.stringify(await hours())}`, async () => (await hours())?.monday?.closes === "18:30:00");
  const copy = day(a.page, "monday").getByRole("button", { name: "Copy to other days, Monday" });
  await a.page.keyboard.press("Tab");
  if (!(await copy.evaluate((el) => el === document.activeElement))) fail("Copy to… isn't the next stop after the closing time");
  await a.page.keyboard.press("Enter");
  await day(a.page, "monday").getByRole("button", { name: "Copy", exact: true }).waitFor({ timeout: 5_000 });
  await field(a.page).evaluate((el) => el.scrollIntoView({ block: "start" }));
  await check(a.page, a.errors, "opening hours, copying (en, light)", { strict: true });
  await shoot(a.page, "copy-en-light-desktop");
  await day(a.page, "monday").getByRole("button", { name: "Copy", exact: true }).press("Enter");
  await until(async () => `Monday's hours weren't copied: ${JSON.stringify(await hours())}`, async () => {
    const week = await hours();
    return ["tuesday", "wednesday", "thursday", "friday"].every((d) => week?.[d]?.closes === "18:30:00") && week.saturday.opens === null;
  });
  await until("the focus didn't go back to Copy to…", () => copy.evaluate((el) => el === document.activeElement), 20);
  await a.page.reload();
  await openDrawer(a.page);
  await day(a.page, "friday").getByRole("group", { name: "Friday, closes" }).filter({ hasText: /6:30.*PM/ }).waitFor({ timeout: 15_000 });
  await field(a.page).evaluate((el) => el.scrollIntoView({ block: "center" }));
  await fits(a.page, "the drawer");
  await check(a.page, a.errors, "opening hours (en, light)", { strict: true });
  await shoot(a.page, "week-en-light-desktop");
  ok("a week's hours are set by keyboard, copied to the other weekdays, saved and there after a reload");

  // 2. The core's problem is at its day, and gone with it.
  const closes = day(a.page, "friday").getByRole("group", { name: "Friday, closes" });
  await closes.getByRole("spinbutton").first().click();
  await a.page.keyboard.type("700a", { delay: 30 });
  const problem = a.page.locator('[data-day="friday"] .field-problem');
  await a.page.locator('[data-testid="save-state"][data-state="saved"]').waitFor({ timeout: 15_000 });
  await a.page.getByTestId("editor-more").click();
  await a.page.getByRole("menuitem", { name: "Check for problems" }).click();
  await a.page.getByTestId("problems-panel").locator(".problem-item").first().waitFor({ timeout: 15_000 });
  await a.page.getByTestId("editor-inspector-tab-fields").click();
  await problem.waitFor({ timeout: 20_000 }).catch(async () => fail(`the core's problem isn't at Friday: ${await field(a.page).innerText()}`));
  if ((await field(a.page).locator(".field-problem").count()) !== 1) fail("the problem is shown more than once");
  await check(a.page, a.errors, "opening hours with a problem (en, light)", { strict: true });
  await shoot(field(a.page), "problem-en-light");
  await closes.getByRole("spinbutton").first().click();
  await a.page.keyboard.type("630p", { delay: 30 });
  await problem.waitFor({ state: "detached", timeout: 20_000 }).catch(() => fail("the problem stays after Friday was mended"));
  ok("a day that closes before it opens says so at that day");

  // 3. Over the page: closing a day there, and Undo.
  await a.page.getByTestId("editor-drawer-close").click();
  const site = a.page.frameLocator('[data-testid="preview-frame"]');
  await site.locator("html[data-e2e-fields]").waitFor({ state: "attached", timeout: 30_000 });
  const surface = a.page.getByTestId("field-surface");
  await site.locator(".hours dl").scrollIntoViewIfNeeded();
  await a.page.waitForTimeout(400);
  await site.locator(".hours dl").click();
  await surface.locator('[data-day="monday"]').waitFor({ timeout: 15_000 }).catch(() => fail("the hours on the page didn't open their editor"));
  await surface.locator('[data-day="monday"]').getByText("Monday", { exact: false }).first().click();
  await until("closing Monday over the page was never saved", async () => (await hours()).monday.opens === null);
  await shoot(a.page, "over-the-page-en-light-desktop");
  await a.page.getByTestId("field-surface-undo").click();
  await until(async () => `Undo didn't bring Monday back: ${JSON.stringify(await hours())}`, async () => (await hours()).monday.closes === "18:30:00");
  await check(a.page, a.errors, "opening hours over the page (en, light)", { strict: true });
  await a.page.getByTestId("field-surface-done").click();
  await a.context.close();
  ok("the hours are edited over the page, and Undo brings a day back");

  // 4. While it loads, what is below it stays where it will be; nothing shows but a quiet box.
  const b = await open({ storageState });
  await show(b);
  await day(b.page, "monday").waitFor({ timeout: 15_000 });
  const height = async () => Math.round((await field(b.page).boundingBox()).height);
  const full = await height();
  let release;
  const held = new Promise((resolve) => (release = resolve));
  await b.page.route(script, async (route) => {
    await held;
    await route.continue();
  });
  await b.page.reload();
  await openDrawer(b.page);
  await field(b.page).getByTestId("extension-loading").waitFor({ timeout: 15_000 });
  await field(b.page).evaluate((el) => el.scrollIntoView({ block: "center" }));
  await b.page.waitForTimeout(800);
  const loading = await height();
  // Not check(): it waits for the script this holds back.
  await axeCheck(b.page, "opening hours loading (en, light)", { strict: true });
  await cspCheck(b.page, "opening hours loading (en, light)", b.errors);
  await shoot(b.page, "loading-en-light-desktop");
  release();
  await day(b.page, "monday").waitFor({ timeout: 15_000 });
  const after = await height();
  if (Math.abs(loading - after) > 1 || Math.abs(full - after) > 1) fail(`the form moved as the editor loaded: ${full}, ${loading}, then ${after}`);
  await b.page.unroute(script);
  ok(`the form keeps its place while the editor loads (${loading} and ${after} px)`);

  // 5. The script is missing, then throws while drawing: the built-in editor, which saves as well.
  const broken = [
    ["missing", (route) => route.fulfill({ status: 404, contentType: "text/plain", body: "Not found" })],
    ["throws", (route) => route.fulfill({ status: 200, contentType: "text/javascript", body: 'export default { editors: { week: { labelling: "group", component() { throw new Error("broken on purpose"); } } } };' })],
  ];
  for (const [name, answer] of broken) {
    b.errors.length = 0;
    await b.page.route(script, answer);
    await b.page.reload();
    await openDrawer(b.page);
    await field(b.page).getByTestId("extension-fallback").waitFor({ timeout: 20_000 }).catch(async () => fail(`no built-in editor when the script is ${name}: ${await field(b.page).innerText()}`));
    if (!b.errors.some((e) => e.includes("Admin extension 'opening-hours'"))) fail(`the console doesn't say why (${name}): ${b.errors.join(" | ")}`);
    const others = b.errors.filter((e) => !e.includes("Admin extension 'opening-hours'") && !e.includes("broken on purpose"));
    await field(b.page).evaluate((el) => el.scrollIntoView({ block: "start" }));
    await check(b.page, others, `opening hours, script ${name} (en, light)`, { strict: true });
    await shoot(b.page, `fallback-${name}-en-light-desktop`);
    await b.page.unroute(script);
  }
  ok("with its script missing or throwing, the field has the built-in editor, and the console says why");
  await b.context.close();

  // 6. Norwegian and dark, then a phone and 320 px.
  const c = await open({ storageState, lang: "nb", theme: "dark" });
  await show(c, "nb");
  await day(c.page, "monday").getByRole("group", { name: "Mandag, stenger" }).filter({ hasText: "18:30" }).waitFor({ timeout: 15_000 });
  await check(c.page, c.errors, "opening hours (nb, dark)", { strict: true });
  await shoot(c.page, "week-nb-dark-desktop");
  await c.context.close();
  const d = await open({ storageState, device: "phone" });
  await show(d);
  await day(d.page, "monday").waitFor({ timeout: 15_000 });
  await day(d.page, "monday").getByRole("button", { name: /^Copy to/ }).tap();
  await field(d.page).evaluate((el) => el.scrollIntoView({ block: "start" }));
  await fits(d.page, "a phone");
  await check(d.page, d.errors, "opening hours (en, phone)", { strict: true });
  await shoot(d.page, "week-en-light-phone");
  await d.page.setViewportSize({ width: 320, height: 720 });
  await fits(d.page, "320 px");
  await shoot(d.page, "week-en-light-320");
  await d.context.close();

  // 7. Someone else has the page: the hours as text.
  await asDev("POST", `entries/${entry}/leases`, { locale: "en", takeOver: true });
  const e = await open({ storageState });
  await show(e);
  await day(e.page, "monday").getByText(/9:00\sAM to 6:30\sPM/).waitFor({ timeout: 15_000 }).catch(async () => fail(`the hours aren't read-only text: ${await field(e.page).innerText()}`));
  if ((await field(e.page).getByRole("checkbox").count()) + (await field(e.page).getByRole("spinbutton").count()) > 0) fail("the read-only hours have controls");
  await check(e.page, e.errors, "opening hours, read-only (en, light)", { strict: true });
  await shoot(field(e.page), "read-only-en-light");
  await e.context.close();
  await asDev("POST", `entries/${entry}/leases/release`, { locale: "en" });
  ok("the hours fit a phone, read in Norwegian and are plain text when someone else has the page");

  // 8. The extension's own section at /admin/opening-hours: the panel, Find and the trail name it; its tabs lead to its pages, and
  // an address by hand gives the section the same search as its own link.
  const s = await open({ storageState });
  const heading = (page, name) => page.getByTestId("section-root").getByRole("heading", { level: 1, name }).waitFor({ timeout: 15_000 });
  const headingFocused = (page, name) =>
    until(async () => `the heading "${name}" isn't focused: ${await page.evaluate(() => document.activeElement?.outerHTML.slice(0, 200))}`, () => page.evaluate((text) => document.activeElement?.tagName === "H1" && document.activeElement.textContent === text, name), 20);
  await s.page.goto(`${host}/admin/opening-hours`);
  await heading(s.page, "Opening hours");
  await headingFocused(s.page, "Opening hours");
  await s.page.getByTestId("breadcrumbs").getByText("Opening hours").waitFor({ timeout: 10_000 }).catch(async () => fail(`the trail doesn't name the section: ${await s.page.getByTestId("breadcrumbs").innerText()}`));
  const foot = s.page.getByRole("navigation", { name: "More sections" });
  await foot.getByRole("link", { name: "Opening hours" }).waitFor({ timeout: 10_000 });
  const footNames = await foot.getByRole("link").evaluateAll((links) => links.map((link) => link.textContent?.trim() ?? ""));
  const at = footNames.indexOf("Opening hours");
  const statistics = footNames.indexOf("Statistics");
  if (at === -1 || statistics === -1 || at > statistics) fail(`the extension's section isn't before Statistics in the panel's foot: ${footNames.join(", ")}`);
  await s.page.getByTestId("section-tabs").getByRole("link", { name: "The usual week" }).click();
  await heading(s.page, "The usual week");
  await headingFocused(s.page, "The usual week");
  if (!s.page.url().endsWith("/admin/opening-hours/week")) fail(`the link to the week went to ${s.page.url()}`);
  await s.page.getByRole("link", { name: "Show open days only" }).click();
  await s.page.getByRole("link", { name: "Show all days" }).waitFor({ timeout: 5_000 });
  if (!s.page.url().endsWith("/admin/opening-hours/week?open=true")) fail(`the link to the open days went to ${s.page.url()}`);
  await s.page.goto(`${host}/admin/opening-hours/week?open=true`);
  await heading(s.page, "The usual week");
  if ((await s.page.locator("main dt").count()) !== 5) fail("an address with ?open=true doesn't show the five open days");
  await s.page.goto(`${host}/admin/`);
  await s.page.getByTestId("panel").waitFor({ timeout: 15_000 });
  await s.page.keyboard.press("Control+k");
  const palette = s.page.getByTestId("palette");
  await palette.waitFor({ timeout: 10_000 });
  const goTo = palette.getByRole("option", { name: "Go to Opening hours" });
  await goTo.waitFor({ timeout: 15_000 }).catch(async () => fail(`Find doesn't offer the section: ${await palette.innerText()}`));
  await goTo.click();
  await heading(s.page, "Opening hours");
  await check(s.page, s.errors, "the opening hours section from Find", { strict: true });
  await s.context.close();
  ok("the extension's section is in the panel, Find and the trail, its pages link to each other, and an address keeps its search");

  // 9. The same looks for each: the title with the focus while the script is held, the extension's page with its heading in the same
  // place, its second page, and the failure pages: a script that is missing, and a section that throws on a page of its own.
  const phone = { width: 320, height: 640 };
  const looks = [
    { lang: "en", theme: "light", title: "Opening hours", week: "The usual week", reload: "Reload" },
    { lang: "de", theme: "dark", title: "Öffnungszeiten", week: "Übliche Woche", reload: "Neu laden" },
    { lang: "en", theme: "dark", viewport: phone, title: "Opening hours", week: "The usual week", reload: "Reload" },
    { lang: "de", theme: "light", viewport: phone, title: "Öffnungszeiten", week: "Übliche Woche", reload: "Neu laden" },
  ];
  const throwing = 'export default { section: { component() { throw new Error("broken on purpose"); } } };';
  for (const { title, week, reload, ...look } of looks) {
    const name = `${look.lang}-${look.theme}-${look.viewport ? "phone" : "desktop"}`;
    const v = await open({ storageState, ...look });
    const picture = async (shot, errors = v.errors) => {
      await axeCheck(v.page, `${shot} (${name})`, { strict: true });
      await cspCheck(v.page, `${shot} (${name})`, errors);
      await noSidewaysScroll(v.page, `${shot} (${name})`);
      await shoot(v.page, `${shot}-${name}`);
    };
    let release = () => {};
    const held = new Promise((resolve) => (release = resolve));
    await v.page.route(script, async (route) => {
      await held;
      await route.continue();
    });
    // The section host is a chunk of its own too: while both are held, the section's title is the loading page.
    let releaseHost = () => {};
    const hostHeld = new Promise((resolve) => (releaseHost = resolve));
    let askedHost = false;
    await v.page.route("**/admin/static/SectionHost-*.js", async (route) => {
      askedHost = true;
      await hostHeld;
      await route.continue();
    });
    await v.page.goto(`${host}/admin/opening-hours`);
    await until("the section host chunk wasn't asked", () => askedHost);
    const loading = v.page.getByTestId("section-loading");
    await loading.locator(".loading").waitFor({ timeout: 15_000 });
    await headingFocused(v.page, title);
    await picture("section-loading");
    const before = await loading.locator("h1").boundingBox();
    releaseHost();
    release();
    await heading(v.page, title);
    await headingFocused(v.page, title);
    const after = await v.page.getByTestId("section-root").locator("h1").boundingBox();
    if (before?.x !== after?.x || before?.y !== after?.y || before?.height !== after?.height) fail(`the heading moved when the section showed (${name}): ${JSON.stringify({ before, after })}`);
    await quiet(v.page);
    await picture("section");
    if (look.viewport) {
      await v.page.getByTestId("panel-toggle").click();
      const person = await v.page.locator(".side-panel-foot .person-button").boundingBox();
      for (const link of await v.page.locator(".panel-nav-foot .nav-link").all()) {
        const box = await link.boundingBox();
        if (box.x < 0 || box.x + box.width > person.x) fail(`"${await link.innerText()}" doesn't fit in the panel's foot (${name})`);
      }
      await picture("section-panel");
      await v.page.getByTestId("panel-close").click();
    }
    await v.page.goto(`${host}/admin/opening-hours/week`);
    await heading(v.page, week);
    await quiet(v.page);
    await picture("section-week");
    await v.page.unroute(script);

    for (const [kind, shot, path, answer] of [
      ["load", "section-failed", "", { status: 404, contentType: "text/plain", body: "Not found" }],
      ["render", "section-stopped", "/week", { status: 200, contentType: "text/javascript", body: throwing }],
    ]) {
      v.errors.length = 0;
      await v.page.route(script, (route) => route.fulfill(answer));
      await v.page.goto(`${host}/admin/opening-hours${path}`);
      const failed = v.page.getByTestId("section-failed");
      await failed.waitFor({ timeout: 20_000 });
      if ((await failed.getAttribute("data-kind")) !== kind) fail(`the section failed as ${await failed.getAttribute("data-kind")}, not ${kind}`);
      await headingFocused(v.page, title);
      await failed.getByRole("button", { name: reload }).waitFor();
      if ((await v.page.getByTestId("section-start").count()) !== (path === "" ? 0 : 1)) fail(`the way to the section's first page is wrong at "${path}"`);
      const why = kind === "load" ? "Admin extension 'opening-hours'" : "broken on purpose";
      if (!v.errors.some((error) => error.includes(why))) fail(`the console doesn't say why: ${v.errors.join(" | ")}`);
      if ((await failed.innerText()).includes("broken on purpose")) fail("the failure page shows the technical reason");
      await picture(shot, v.errors.filter((error) => !error.includes("opening-hours") && !error.includes("broken on purpose")));
      await v.page.unroute(script);
    }
    await v.context.close();
  }
  ok("the section's title stays in its place from loading to its own page, and a failure says what to do, in English and German, light and dark, and at 320 px");

  // 10. Staying in a section's leave question by keyboard keeps the focus on its link: 20 times with Escape and 20 with Enter.
  const unsavedScript = `
import { createElement as h, useState } from "react";
import { defineExtension, SectionLink, useLeaveQuestion } from "@aronia-cms/admin-extensions";
function Unsaved() {
  const [dirty, setDirty] = useState(true);
  useLeaveQuestion(dirty, { title: "Leave opening hours?", text: "Your changes are not saved.", stay: "Keep editing", leave: "Leave without saving" });
  return h("div", null,
    h("h1", null, "Unsaved opening hours"),
    h("button", { type: "button", onClick: () => setDirty(false) }, "Save"),
    h(SectionLink, { path: ["other"], className: "text-link", "data-testid": "unsaved-link" }, "Other page"),
  );
}
export default defineExtension({ section: { component: Unsaved } });
`;
  const k = await open({ storageState });
  await k.page.route(script, (route) => route.fulfill({ status: 200, contentType: "text/javascript", body: unsavedScript }));
  await k.page.goto(`${host}/admin/opening-hours`);
  await k.page.getByTestId("section-root").getByRole("heading", { level: 1, name: "Unsaved opening hours" }).waitFor({ timeout: 15_000 });
  const unsavedLink = k.page.getByTestId("unsaved-link");
  for (const key of ["Escape", "Enter"]) {
    for (let i = 0; i < 20; i++) {
      await unsavedLink.focus();
      await k.page.keyboard.press("Enter");
      const dialog = k.page.getByTestId("section-leave-dialog");
      await dialog.waitFor({ timeout: 10_000 });
      await until(`the stay button isn't focused (${key}, ${i + 1} of 20)`, () => k.page.evaluate(() => document.activeElement?.getAttribute("data-testid") === "section-leave-stay"), 20);
      await k.page.keyboard.press(key);
      await dialog.waitFor({ state: "detached", timeout: 10_000 });
      await until(
        async () => `after staying with ${key} (${i + 1} of 20), the focus is on ${JSON.stringify(await k.page.evaluate(() => ({ testid: document.activeElement?.getAttribute("data-testid"), body: document.activeElement === document.body })))}`,
        async () => k.page.evaluate(() => document.activeElement?.getAttribute("data-testid") === "unsaved-link"),
        20,
      );
    }
  }
  await k.context.close();
  ok("staying in a section's leave question with Escape or Enter gives the focus back to its link, 20 times each");

  // 10b. A drawer with unsaved text and a section link: staying in the leave question 20 times with Escape and 20 with Enter
  // keeps the focus in the drawer and Escape still closes it; another dialog over the drawer does the same.
  const drawerScript = `
import { createElement as h, useState } from "react";
import { defineExtension, Dialog, Drawer, SectionLink, useLeaveQuestion } from "@aronia-cms/admin-extensions";
function UnsavedDrawer() {
  const [open, setOpen] = useState(true);
  const [detail, setDetail] = useState(false);
  const [note, setNote] = useState("Unsaved text");
  useLeaveQuestion(open && note.length > 0, { title: "Leave opening hours?", text: "Your changes are not saved.", stay: "Keep editing", leave: "Leave without saving" });
  return h("div", null,
    h("h1", null, "Unsaved opening hours"),
    h("button", { type: "button", "data-testid": "open-drawer", onClick: () => setOpen(true) }, "Open drawer"),
    open ? h(Drawer, {
      title: "One submission",
      testId: "unsaved-drawer",
      onClose: () => setOpen(false),
      actions: h("button", { type: "button", "data-testid": "open-detail", onClick: () => setDetail(true) }, "Details"),
    },
      h("label", null, "Note ", h("textarea", { "data-testid": "unsaved-note", value: note, onChange: (event) => setNote(event.target.value) })),
      h(SectionLink, { path: ["other"], className: "text-link", "data-testid": "unsaved-link" }, "Other page"),
      detail ? h(Dialog, {
        title: "Details",
        testId: "unsaved-detail",
        onClose: () => setDetail(false),
        actions: h("button", { type: "button", onClick: () => setDetail(false) }, "Close"),
      }, h("p", null, "More about this submission.")) : null,
    ) : null,
  );
}
export default defineExtension({ section: { component: UnsavedDrawer } });
`;
  const dw = await open({ storageState });
  await dw.page.route(script, (route) => route.fulfill({ status: 200, contentType: "text/javascript", body: drawerScript }));
  await dw.page.goto(`${host}/admin/opening-hours`);
  await dw.page.getByTestId("section-root").getByRole("heading", { level: 1, name: "Unsaved opening hours" }).waitFor({ timeout: 15_000 });
  const openDrawerButton = dw.page.getByTestId("open-drawer");
  const drawer = dw.page.getByTestId("unsaved-drawer");
  const drawerLink = dw.page.getByTestId("unsaved-link");
  const inDrawer = () => dw.page.evaluate(() => document.activeElement !== null && document.activeElement !== document.body && document.querySelector('[data-testid="unsaved-drawer"]')?.contains(document.activeElement) === true);
  const openDrawerAgain = async () => {
    await openDrawerButton.focus();
    await dw.page.keyboard.press("Enter");
    await drawer.waitFor({ timeout: 10_000 });
  };
  const closeDrawer = async () => {
    await dw.page.keyboard.press("Escape");
    await drawer.waitFor({ state: "detached", timeout: 10_000 });
  };
  await drawer.waitFor({ timeout: 10_000 });
  if ((await dw.page.getByTestId("unsaved-note").inputValue()) !== "Unsaved text") fail("the drawer doesn't hold the unsaved text");
  for (const key of ["Escape", "Enter"]) {
    for (let i = 0; i < 20; i++) {
      await drawerLink.focus();
      await dw.page.keyboard.press("Enter");
      const question = dw.page.getByTestId("section-leave-dialog");
      await question.waitFor({ timeout: 10_000 });
      await until(`the stay button isn't focused in the drawer (${key}, ${i + 1} of 20)`, () => dw.page.evaluate(() => document.activeElement?.getAttribute("data-testid") === "section-leave-stay"), 20);
      await dw.page.keyboard.press(key);
      await question.waitFor({ state: "detached", timeout: 10_000 });
      await until(
        async () => `after staying in the drawer with ${key} (${i + 1} of 20), the focus is on ${JSON.stringify(await dw.page.evaluate(() => ({ tag: document.activeElement?.tagName, testid: document.activeElement?.getAttribute("data-testid"), body: document.activeElement === document.body })))}`,
        inDrawer,
        20,
      );
      await closeDrawer();
      await openDrawerAgain();
    }
  }
  for (let i = 0; i < 20; i++) {
    const detail = dw.page.getByTestId("open-detail");
    await detail.focus();
    await dw.page.keyboard.press("Enter");
    const dialog = dw.page.getByTestId("unsaved-detail");
    await dialog.waitFor({ timeout: 10_000 });
    await until("another dialog of the admin over the drawer doesn't take the focus", () => dw.page.evaluate(() => document.querySelector('[data-testid="unsaved-detail"]')?.contains(document.activeElement) === true), 20);
    await dw.page.keyboard.press("Escape");
    await dialog.waitFor({ state: "detached", timeout: 10_000 });
    await until(
      async () => `after another dialog closed over the drawer (${i + 1} of 20), the focus is on ${JSON.stringify(await dw.page.evaluate(() => ({ tag: document.activeElement?.tagName, testid: document.activeElement?.getAttribute("data-testid"), body: document.activeElement === document.body })))}`,
      inDrawer,
      20,
    );
    await closeDrawer();
    await openDrawerAgain();
  }
  await dw.context.close();
  ok("a drawer with unsaved text keeps the focus after its leave question and after another dialog, 20 times each, and Escape still closes it");

  // 11. At 320 px the panel's foot stays on one line in German and French without an extension, and wraps only with a fifth link.
  const footLayout = async (page, label) => {
    await page.locator(".panel-nav-foot .nav-list").waitFor({ timeout: 15_000 });
    const layout = await page.locator(".panel-nav-foot .nav-list").evaluate((list) => {
      const style = getComputedStyle(list);
      return {
        count: list.children.length,
        wrap: style.flexWrap,
        justify: style.justifyContent,
        tops: [...list.children].map((item) => Math.round(item.getBoundingClientRect().top)),
      };
    });
    const lines = new Set(layout.tops).size;
    const expectedWrap = layout.count >= 5 ? "wrap" : "nowrap";
    const expectedJustify = layout.count >= 5 ? ["flex-start", "flow-start"] : ["space-between"];
    if (layout.wrap !== expectedWrap) fail(`${label}: ${layout.count} links have flex-wrap ${layout.wrap}, expected ${expectedWrap}`);
    if (!expectedJustify.includes(layout.justify)) fail(`${label}: the foot has justify-content ${layout.justify}, expected ${expectedJustify.join(" or ")}`);
    if (layout.count < 5 && lines !== 1) fail(`${label}: the foot takes ${lines} lines without a fifth link: ${layout.tops.join(", ")}`);
    return layout;
  };
  for (const lang of ["de", "fr"]) {
    const v = await open({ storageState, lang, viewport: phone });
    await v.page.route(`${host}/admin/opening-hours`, async (route) => {
      const response = await route.fetch();
      const html = await response.text();
      const meta = /<meta name="aronia-config" content="([^"]*)" \/>/.exec(html);
      if (meta === null) fail("the admin page has no aronia-config meta");
      const decoded = meta[1].replace(/&quot;/g, '"').replace(/&#39;/g, "'").replace(/&lt;/g, "<").replace(/&gt;/g, ">").replace(/&amp;/g, "&");
      const config = JSON.parse(decoded);
      delete config.extensions;
      const encoded = JSON.stringify(config).replace(/&/g, "&amp;").replace(/"/g, "&quot;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
      await route.fulfill({ response, body: html.replace(meta[0], `<meta name="aronia-config" content="${encoded}" />`) });
    });
    await v.page.goto(`${host}/admin/opening-hours`);
    await v.page.getByTestId("panel-toggle").click();
    const without = await footLayout(v.page, `${lang} at 320 px without an extension`);
    if (without.count >= 5) fail(`${lang} at 320 px without an extension has ${without.count} links`);
    await v.context.close();

    const w = await open({ storageState, lang, viewport: phone });
    await w.page.goto(`${host}/admin/opening-hours`);
    await w.page.getByTestId("panel-toggle").click();
    const withExtension = await footLayout(w.page, `${lang} at 320 px with an extension`);
    if (withExtension.count < 5) fail(`${lang} at 320 px with an extension has only ${withExtension.count} links`);
    await w.context.close();
  }
  ok("at 320 px the panel's foot is one line in German and French without an extension, and wraps with its fifth link");

  // 12. The change count in an open section rises when an entry is published through the Authoring API, proving the
  // real import map serves useChangeCount.
  const countScript = `
import { createElement as h } from "react";
import { defineExtension, useChangeCount } from "@aronia-cms/admin-extensions";
function Changes() {
  const count = useChangeCount();
  return h("div", null,
    h("h1", null, "Changes"),
    h("output", { "data-testid": "change-count" }, String(count)),
  );
}
export default defineExtension({ section: { component: Changes } });
`;
  const count = await open({ storageState });
  await count.page.route(script, (route) => route.fulfill({ status: 200, contentType: "text/javascript", body: countScript }));
  await count.page.goto(`${host}/admin/opening-hours`);
  await count.page.getByTestId("section-root").getByRole("heading", { level: 1, name: "Changes" }).waitFor({ timeout: 15_000 });
  const changeCount = count.page.getByTestId("change-count");
  const before = Number(await changeCount.textContent());
  await asDev("POST", `entries/${entry}/publish`, { locales: ["en"] });
  await until(`the change count stayed at ${before} after an entry was published`, async () => Number(await changeCount.textContent()) > before, 50);
  await count.context.close();
  ok("publishing an entry raises the change count in an open section");

  // 13. An extension's list page: filters and search in the panel, kept in the address across a reload and Back.
  // Pictures at 1440, at 1024 with the panel open, at 390 and in Norwegian, dark.
  const listScript = `
import { createElement as h } from "react";
import { defineExtension, FilterChoice, ListPage, NothingMatches, useMessages, useSectionNavigate } from "@aronia-cms/admin-extensions";

const messages = {
  en: {
    title: "Opening hours",
    description: "Where and when the library is open.",
    search: "Search",
    show: "Show",
    all: "All branches",
    open: "Open today",
    closed: "Closed today",
    branch: "Branch",
    today: "Today",
    openNow: "Open today",
    closedNow: "Closed today",
    empty: "No branches match",
    central: "Central library",
    harbor: "Harbor branch",
    uphill: "Uphill branch",
    west: "West branch",
  },
  nb: {
    title: "Åpningstider",
    description: "Hvor og når biblioteket er åpent.",
    search: "Søk",
    show: "Vis",
    all: "Alle avdelinger",
    open: "Åpent i dag",
    closed: "Stengt i dag",
    branch: "Avdeling",
    today: "I dag",
    openNow: "Åpent i dag",
    closedNow: "Stengt i dag",
    empty: "Ingen avdelinger passer",
    central: "Hovedbiblioteket",
    harbor: "Havneavdelingen",
    uphill: "Bakkegården",
    west: "Vestbyen",
  },
};

const branches = [
  { id: "central", name: "central", open: true },
  { id: "harbor", name: "harbor", open: true },
  { id: "uphill", name: "uphill", open: false },
  { id: "west", name: "west", open: false },
];

function LibraryHours({ search }) {
  const t = useMessages(messages);
  const go = useSectionNavigate();
  const q = search.q || "";
  const show = search.show === "open" || search.show === "closed" ? search.show : "all";
  const rows = branches.filter((branch) => (show === "all" || (show === "open") === branch.open) && t(branch.name).toLowerCase().includes(q.trim().toLowerCase()));
  const write = (nextQ, nextShow) => go([], { ...(nextQ ? { q: nextQ } : {}), ...(nextShow === "all" ? {} : { show: nextShow }) }, { replace: true });
  const active = show === "all" ? 0 : 1;
  const body = rows.length === 0
    ? h(NothingMatches, { icon: "search", title: t("empty") })
    : h("div", { className: "table-card" },
        h("table", { className: "list", "aria-label": t("title") },
          h("thead", null,
            h("tr", null,
              h("th", { scope: "col" }, t("branch")),
              h("th", { scope: "col" }, t("today")))),
          h("tbody", null,
            rows.map((branch) => h("tr", { key: branch.id },
              h("td", null, t(branch.name)),
              h("td", null, branch.open ? t("openNow") : t("closedNow")))))));
  return h(ListPage, {
    title: t("title"),
    description: t("description"),
    filters: {
      active,
      onClear: () => write("", "all"),
      count: { shown: rows.length },
      search: { label: t("search"), value: q, onChange: (next) => write(next, show), testId: "branch-search" },
      children: h(FilterChoice, {
        label: t("show"),
        value: show,
        onChange: (next) => write(q, next),
        options: [
          { id: "all", label: t("all"), count: branches.length },
          { id: "open", label: t("open"), count: branches.filter((branch) => branch.open).length },
          { id: "closed", label: t("closed"), count: branches.filter((branch) => !branch.open).length },
        ],
      }),
    },
  }, body);
}

export default defineExtension({ section: { component: LibraryHours } });
`;
  const serveList = (v) => v.page.route(script, (route) => route.fulfill({ status: 200, contentType: "text/javascript", body: listScript }));
  const listHeading = (v, name = "Opening hours") => v.page.getByTestId("section-root").getByRole("heading", { level: 1, name }).waitFor({ timeout: 15_000 });
  const list = await open({ storageState });
  await serveList(list);
  await list.page.goto(`${host}/admin/`);
  await list.page.waitForURL((url) => url.pathname !== "/admin/", { timeout: 15_000 });
  await list.page.getByTestId("panel").waitFor({ timeout: 15_000 });
  const listFrom = list.page.url();
  await list.page.getByRole("navigation", { name: "More sections" }).getByRole("link", { name: "Opening hours" }).click();
  await listHeading(list);
  const listPanel = list.page.getByTestId("list-panel");
  await listPanel.getByRole("heading", { level: 2, name: "Opening hours" }).waitFor({ timeout: 15_000 }).catch(async () => fail(`the list's filters aren't in the panel: ${await list.page.locator("#panel").innerText()}`));
  if ((await listPanel.getByTestId("list-count").textContent()) !== "4 items") fail(`the list count is ${await listPanel.getByTestId("list-count").textContent()}`);
  const listSteps = await list.page.evaluate(() => history.length);
  await listPanel.locator("label.nav-link", { hasText: "Closed today" }).click();
  await until(async () => `the address isn't show=closed: ${list.page.url()}`, async () => new URL(list.page.url()).searchParams.get("show") === "closed");
  if ((await list.page.evaluate(() => history.length)) !== listSteps) fail("choosing a filter added a step to history");
  await listPanel.getByText("1 active filter").waitFor({ timeout: 5_000 });
  if ((await listPanel.getByTestId("list-count").textContent()) !== "2 items") fail(`the closed list has ${await listPanel.getByTestId("list-count").textContent()}`);
  await listPanel.getByRole("searchbox", { name: "Search" }).fill("uphill");
  await until(async () => `the address has no q=uphill: ${list.page.url()}`, async () => new URL(list.page.url()).searchParams.get("q") === "uphill");
  if ((await list.page.evaluate(() => history.length)) !== listSteps) fail("searching added a step to history");
  await listPanel.getByText("2 active filters").waitFor({ timeout: 5_000 });
  await list.page.getByText("Uphill branch").waitFor({ timeout: 5_000 });
  await check(list.page, list.errors, "an extension's list page (en, light, 1440)", { strict: true });
  await shoot(list.page, "list-1440-en-light");
  await list.page.reload();
  await listHeading(list);
  await list.page.getByText("Uphill branch").waitFor({ timeout: 15_000 });
  if ((await listPanel.getByRole("searchbox", { name: "Search" }).inputValue()) !== "uphill") fail("the search isn't kept after a reload");
  if (!(await listPanel.getByRole("radio", { name: /Closed today/ }).isChecked())) fail("the filter isn't kept after a reload");
  await list.page.goBack();
  await list.page.getByTestId("panel").waitFor({ timeout: 15_000 });
  if (list.page.url() !== listFrom) fail(`Back went to ${list.page.url()}, not ${listFrom}`);
  await list.page.goForward();
  await listHeading(list);
  await list.page.getByText("Uphill branch").waitFor({ timeout: 15_000 });
  if ((await listPanel.getByRole("searchbox", { name: "Search" }).inputValue()) !== "uphill") fail("going back to the list lost its search");
  await list.context.close();
  ok("an extension's list page filters and searches in the panel, keeps them in the address across a reload, and Back leaves in one step");

  const mid = await open({ storageState, viewport: { width: 1024, height: 900 } });
  await serveList(mid);
  await mid.page.goto(`${host}/admin/opening-hours?show=open&q=central`);
  await listHeading(mid);
  await mid.page.getByTestId("list-filters").click();
  await mid.page.getByTestId("list-panel").getByRole("searchbox", { name: "Search" }).waitFor({ timeout: 15_000 });
  await check(mid.page, mid.errors, "an extension's list page with the panel open (en, light, 1024)", { strict: true });
  await shoot(mid.page, "list-1024-panel-en-light");
  await mid.context.close();

  const phoneList = await open({ storageState, device: "phone" });
  await serveList(phoneList);
  await phoneList.page.goto(`${host}/admin/opening-hours?show=open&q=central`);
  await listHeading(phoneList);
  await phoneList.page.getByTestId("list-filters").waitFor({ timeout: 15_000 });
  await phoneList.page.getByText("Central library").waitFor({ timeout: 15_000 });
  await check(phoneList.page, phoneList.errors, "an extension's list page (en, light, 390)", { strict: true });
  await shoot(phoneList.page, "list-390-en-light");
  await phoneList.context.close();

  const norwegian = await open({ storageState, lang: "nb", theme: "dark" });
  await serveList(norwegian);
  await norwegian.page.goto(`${host}/admin/opening-hours?show=open`);
  await listHeading(norwegian, "Åpningstider");
  await norwegian.page.getByTestId("list-panel").getByRole("heading", { level: 2, name: "Åpningstider" }).waitFor({ timeout: 15_000 });
  await check(norwegian.page, norwegian.errors, "an extension's list page (nb, dark, 1440)", { strict: true });
  await shoot(norwegian.page, "list-1440-nb-dark");
  await norwegian.context.close();
  ok("an extension's list page looks right at 1440, at 1024 with the panel open, at 390, and in Norwegian in dark mode");

  // 14. A section opens the admin's New entry and New redirect dialogs. A redirect's counted address is written encoded
  // as its from. A New entry shows the spinner on Create while it creates, keeps the focus on Create through the core's
  // refusal, and closes with Escape. A New redirect sends one create for a second press and Enter, keeps the focus on
  // its submit button through a refusal, and closes with Escape. Enter in a New entry title whose read fails puts the
  // focus back on Open, and Escape closes that too.
  const createScript = `
import { createElement as h } from "react";
import { defineExtension, DocumentPage, useNewEntry, useNewRedirect } from "@aronia-cms/admin-extensions";
const suggestion = { id: ${JSON.stringify(entry)}, type: "landingPage", title: "The workshop", note: "Closest page preselected." };
const missing = { id: "0195f3b0-0000-7000-8000-00000000dead", type: "landingPage", title: "Missing page" };
function CreateDialogs() {
  const newRedirect = useNewRedirect();
  const newEntry = useNewEntry(["article"]);
  const newPage = useNewEntry(["landingPage"]);
  return h(DocumentPage, { title: "Missing pages" },
    h("p", null, "Addresses people asked for that lead nowhere."),
    newRedirect === null ? null : h("button", {
      type: "button",
      "data-testid": "open-redirect",
      onClick: () => void newRedirect({ path: "/a?b%", locale: "en", suggestion }),
    }, "Create redirect"),
    newRedirect === null ? null : h("button", {
      type: "button",
      "data-testid": "open-refused-redirect",
      onClick: () => void newRedirect({ path: "/refused", locale: "en", suggestion: missing }),
    }, "Create refused redirect"),
    newEntry === null ? null : h("button", {
      type: "button",
      "data-testid": "open-refused-entry",
      onClick: () => void newEntry({ heading: "New article", title: "A story\\u0000without a date", locale: "en" }),
    }, "Create article"),
    newPage === null ? null : h("button", {
      type: "button",
      "data-testid": "open-failed-read-page",
      onClick: () => void newPage({ heading: "New page", title: "Focus check page", locale: "en" }),
    }, "Create page with failed read"),
  );
}
export default defineExtension({ section: { component: CreateDialogs } });
`;
  const creating = await open({ storageState });
  await creating.page.route(script, (route) => route.fulfill({ status: 200, contentType: "text/javascript", body: createScript }));
  await creating.page.goto(`${host}/admin/opening-hours`);
  await creating.page.getByTestId("section-root").getByRole("heading", { level: 1, name: "Missing pages" }).waitFor({ timeout: 15_000 });
  await creating.page.getByTestId("open-redirect").click();
  const redirectDialog = creating.page.getByTestId("redirect-dialog");
  await redirectDialog.waitFor({ timeout: 15_000 }).catch(async () => fail(`the New redirect dialog didn't open: ${await creating.page.locator("main").innerText().catch(() => "")}`));
  if ((await redirectDialog.getByTestId("redirect-from").textContent()) !== "/a?b%") fail(`the dialog shows ${await redirectDialog.getByTestId("redirect-from").textContent()} as from`);
  if (!((await redirectDialog.getByTestId("redirect-to").textContent()) ?? "").includes("The workshop")) fail(`the suggested page isn't shown: ${await redirectDialog.innerText()}`);
  await check(creating.page, creating.errors, "a new redirect from an extension's section (en, light, desktop)", { strict: true });
  await shoot(creating.page, "create-redirect-en-light-desktop");
  await redirectDialog.getByRole("button", { name: "Create redirect" }).click();
  await until("the New redirect dialog didn't open the made redirect", async () => /\/admin\/entries\/[^/?]+/.test(creating.page.url()), 80);
  const redirectId = new URL(creating.page.url()).pathname.split("/").pop();
  const madeRedirect = await asDev("GET", `entries/${redirectId}`);
  if (madeRedirect?.fields?.from !== "/a%3Fb%") fail(`the redirect's from is ${JSON.stringify(madeRedirect?.fields?.from)}, not /a%3Fb%`);
  await creating.page.goto(`${host}/admin/opening-hours`);
  await creating.page.getByTestId("section-root").getByRole("heading", { level: 1, name: "Missing pages" }).waitFor({ timeout: 15_000 });
  const posts = { article: 0, redirect: 0, landingPage: 0 };
  const heldPosts = [];
  const releasePosts = () => {
    for (const release of heldPosts.splice(0)) release();
  };
  await creating.page.route(
    (url) => url.pathname === "/api/authoring/v1/entries",
    async (route) => {
      if (route.request().method() !== "POST") return route.continue();
      const body = JSON.parse(route.request().postData() ?? "{}");
      if (Object.hasOwn(posts, body.type)) posts[body.type]++;
      await new Promise((resolve) => heldPosts.push(resolve));
      await route.continue();
    },
  );
  const entryDialog = creating.page.getByTestId("new-entry-dialog");
  const submitFocusOf = (dialog) =>
    creating.page.evaluate((id) => {
      const found = document.querySelector(`[data-testid="${id}"]`);
      const submit = found?.querySelector('button[type="submit"]');
      return {
        isSubmit: submit !== null && document.activeElement === submit,
        text: document.activeElement?.textContent?.replace(/\s+/g, " ").trim() ?? null,
        tag: document.activeElement?.tagName ?? null,
      };
    }, dialog);
  // A new article whose title holds a NUL, which the core refuses: its spinner shows, Create keeps the focus, and Escape closes.
  await creating.page.getByTestId("open-refused-entry").click();
  await entryDialog.waitFor({ timeout: 15_000 });
  const entrySubmit = entryDialog.getByRole("button", { name: "Create", exact: true });
  await entrySubmit.waitFor({ timeout: 15_000 });
  await entrySubmit.click();
  await until("the New entry dialog didn't show it is creating", async () => posts.article === 1 && (await entrySubmit.locator(".spinner").count()) > 0, 20);
  const entryPending = await entrySubmit.evaluate((el) => ({ disabled: el.disabled, focused: document.activeElement === el }));
  if (entryPending.disabled) fail("the New entry dialog disabled Create while creating");
  if (!entryPending.focused) fail(`the New entry dialog lost the focus from Create while creating: ${JSON.stringify(entryPending)}`);
  await shoot(creating.page, "create-pending-en-light");
  releasePosts();
  await entryDialog.getByRole("alert").waitFor({ timeout: 15_000 }).catch(async () => fail(`the refused entry showed no error: ${await entryDialog.innerText().catch(() => "")}`));
  if ((await entryDialog.getByRole("alert").innerText()).trim().length === 0) fail("the refused entry showed an empty error");
  if (posts.article !== 1) fail(`the refused entry sent ${posts.article} creates, not one`);
  const entryFocus = await submitFocusOf("new-entry-dialog");
  if (!entryFocus.isSubmit) fail(`after a refused entry the focus is not on its Create button: ${JSON.stringify(entryFocus)}`);
  await creating.page.keyboard.press("Escape");
  await entryDialog.waitFor({ state: "detached", timeout: 10_000 }).catch(() => fail("Escape didn't close the New entry dialog after a refusal"));
  // A redirect the core refuses (its target doesn't exist): a second press and Enter while it creates send no second create,
  // the dialog stays, the focus stays on its submit button, and Escape closes it.
  await creating.page.getByTestId("open-refused-redirect").click();
  await redirectDialog.waitFor({ timeout: 15_000 });
  const refusedSubmit = redirectDialog.getByRole("button", { name: "Create redirect" });
  await refusedSubmit.click();
  await until("the redirect dialog wasn't busy while creating", () => redirectDialog.getByRole("button", { name: "Cancel" }).isDisabled(), 20);
  await until("the redirect submit didn't show it is creating", async () => posts.redirect === 1 && (await refusedSubmit.locator(".spinner").count()) > 0, 20);
  const redirectPending = await refusedSubmit.evaluate((el) => ({ disabled: el.disabled, focused: document.activeElement === el }));
  if (redirectPending.disabled) fail("the New redirect dialog disabled its submit button while creating");
  if (!redirectPending.focused) fail(`the New redirect dialog lost the focus from its submit button while creating: ${JSON.stringify(redirectPending)}`);
  // The pending button is aria-disabled, so the second press is a forced mouse click: it still dispatches the click.
  await refusedSubmit.click({ force: true });
  await creating.page.keyboard.press("Enter");
  await creating.page.waitForTimeout(300);
  if (posts.redirect !== 1) fail(`a second press while creating sent ${posts.redirect} creates, not one`);
  releasePosts();
  await redirectDialog.getByRole("alert").waitFor({ timeout: 15_000 }).catch(async () => fail(`the refused redirect showed no error: ${await redirectDialog.innerText().catch(() => "")}`));
  if (posts.redirect !== 1) fail(`a second press while creating sent ${posts.redirect} creates, not one`);
  const redirectFocus = await submitFocusOf("redirect-dialog");
  if (!redirectFocus.isSubmit) fail(`after a refused redirect the focus is not on its submit button: ${JSON.stringify(redirectFocus)}`);
  await creating.page.keyboard.press("Escape");
  await redirectDialog.waitFor({ state: "detached", timeout: 10_000 }).catch(() => fail("Escape didn't close the redirect dialog after a refusal"));
  // Enter in the New page's title, then a failed read: the fieldset disables, the focus is lost, and Create (now Open)
  // gets it back, so Escape closes the dialog.
  let failedReads = 0;
  await creating.page.route(
    (url) => /^\/api\/authoring\/v1\/entries\/[^/]+$/.test(url.pathname),
    async (route) => {
      if (route.request().method() !== "GET") return route.continue();
      failedReads++;
      await route.fulfill({
        status: 500,
        contentType: "application/problem+json",
        body: JSON.stringify({ type: "about:blank", title: "Internal", status: 500, code: "internal", reason: "internal", detail: "The entry couldn't be read.", hint: "Try again." }),
      });
    },
  );
  await creating.page.getByTestId("open-failed-read-page").click();
  await entryDialog.waitFor({ timeout: 15_000 });
  const pageSubmit = entryDialog.getByRole("button", { name: "Create", exact: true });
  await until("the New page dialog never became ready to create", () => pageSubmit.isEnabled(), 40);
  const titleInput = entryDialog.getByRole("textbox", { name: "Heading" });
  await titleInput.focus();
  await titleInput.press("Enter");
  await until("the New page create was never sent", () => posts.landingPage === 1, 20);
  releasePosts();
  await entryDialog.getByText("The entry couldn't be read.").waitFor({ timeout: 15_000 }).catch(async () => fail(`the page with a failed read showed no error: ${await entryDialog.innerText().catch(() => "")}`));
  if (failedReads !== 1) fail(`the page with a failed read sent ${failedReads} reads, not one`);
  const readFocus = await submitFocusOf("new-entry-dialog");
  if (!readFocus.isSubmit || readFocus.text !== "Open") fail(`after a failed read the focus is not on Open: ${JSON.stringify(readFocus)}`);
  await creating.page.keyboard.press("Escape");
  await entryDialog.waitFor({ state: "detached", timeout: 10_000 }).catch(() => fail("Escape didn't close the New entry dialog after a failed read"));
  await creating.context.close();
  ok("an extension's section made a redirect through the admin's dialog, with the counted address written encoded as from; a refused entry shows the spinner and keeps the focus on Create until Escape; a refused redirect sends one create for a second press and Enter and keeps the focus on its submit button until Escape; and a failed read after Enter returns the focus to Open");

  return written;
}

/**
 * The Redirects view (13, Redirects) on the real host: a renamed page's old address, a redirect that leads to it (a chain)
 * and one to another site in the list; an address looked up step by step; one that leads nowhere given a redirect to a page
 * from the picker, published from there and followed on the site; the filters; one deleted; Norwegian and dark, phone and 320 px.
 */
export async function redirectsFlow({ browser, host, storageState, out, dev }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open: openWith, check, shoot, until } = flowKit({ browser, host, out, asDev, written });
  const open = async (options = {}) => {
    const opened = await openWith({ storageState, ...options });
    await opened.context.addInitScript(() => sessionStorage.getItem("aronia:site") === null && sessionStorage.setItem("aronia:site", "main"));
    return opened;
  };
  const site = "main";
  const home = (await asDev("GET", `sites/${site}/tree?limit=1`)).items[0]?.id ?? fail("the site has no front page");
  const publish = (id, body = {}) => asDev("POST", `entries/${id}/publish`, body);
  const page = (await asDev("POST", "entries", { type: "landingPage", site, parent: home, locale: "en", target: "shared", fields: { slug: "sizing", heading: "Which size fits you" } })).entry.id;
  await publish(page, { locales: ["en"] });
  await asDev("PATCH", `entries/${page}`, { locale: "en", target: "shared", set: { slug: "which-size" } });
  await publish(page, { locales: ["en"] });
  const redirect = async (from, href, status) => {
    const { id } = (await asDev("POST", "entries", { type: "redirect", site, target: "shared", fields: { from, to: { kind: "external", href }, ...(status ? { status } : {}) } })).entry;
    await publish(id);
    return id;
  };
  await redirect("/fitting", "/sizing");
  await redirect("/shop-map", "https://maps.example.org/shops", 302);
  const resolve = async (path) => (await fetch(`${host}/api/query/v1/sites/${site}/resolve?path=${encodeURIComponent(path)}`)).json();

  // 1. The list: both kinds, a moved page's read-only.
  const a = await open();
  await a.page.goto(`${host}/admin/content/types/redirect`);
  const list = a.page.getByTestId("redirect-list");
  const row = (from) => list.getByRole("row").filter({ has: a.page.locator("td:first-child code", { hasText: new RegExp(`^${from}$`) }) });
  await row("/sizing").waitFor({ timeout: 15_000 }).catch(async () => fail(`the moved page's old address isn't listed: ${await a.page.locator("main").innerText()}`));
  if (!/Which size fits you/.test(await row("/sizing").innerText()) || (await row("/sizing").getByRole("button").count()) > 0) fail(`the moved page's row reads ${await row("/sizing").innerText()}`);
  await check(a.page, a.errors, "Redirects (en, light, desktop)", { strict: true });
  await shoot(a.page, "list-en-light-desktop");
  ok("Redirects lists what people made and what a renamed page left");

  // 2. An address looked up: through the redirect and the page's old address to where the page is.
  const box = a.page.getByTestId("redirect-search");
  const trace = a.page.getByTestId("address-trace");
  const lookUp = async (address, outcome) => {
    await box.fill(address);
    await a.page.locator(`[data-testid="address-trace"][data-outcome="${outcome}"]`).filter({ hasText: address }).waitFor({ timeout: 15_000 }).catch(async () => fail(`${address} doesn't end as ${outcome}: ${await a.page.locator("main").innerText()}`));
  };
  await lookUp("/fitting", "page");
  await trace.getByRole("heading", { name: "Redirects to Which size fits you" }).waitFor({ timeout: 5_000 });
  if ((await trace.getByRole("listitem").count()) !== 3) fail(`the way from /fitting is ${await trace.innerText()}`);
  await trace.getByTestId("redirect-chain").waitFor({ timeout: 5_000 });
  await check(a.page, a.errors, "an address looked up, a chain (en, light, desktop)", { strict: true });
  await shoot(a.page, "chain-en-light-desktop");
  await lookUp("/shop-map", "elsewhere");
  await shoot(a.page, "elsewhere-en-light-desktop");
  ok("an address is followed step by step to the page it ends at, and a chain is pointed out");

  // 3. Nothing answers: a redirect to a page from the picker, made and published here, then followed on the site.
  await lookUp("/old-size-chart", "nothing");
  await check(a.page, a.errors, "an address nothing answers at (en, light, desktop)", { strict: true });
  await shoot(a.page, "nothing-en-light-desktop");
  await a.page.getByTestId("redirect-offer").click();
  const form = a.page.getByTestId("redirect-add");
  if ((await form.getByLabel("From", { exact: true }).inputValue()) !== "/old-size-chart") fail("the new redirect isn't from the address looked up");
  await form.getByTestId("redirect-pick").click();
  const picker = a.page.getByRole("dialog");
  await picker.getByRole("searchbox").or(picker.getByRole("textbox")).or(picker.getByRole("combobox")).first().fill("Which size");
  await picker.getByText("Which size fits you").first().click({ timeout: 15_000 });
  await form.getByTestId("redirect-page").filter({ hasText: "Which size fits you" }).waitFor({ timeout: 5_000 });
  await check(a.page, a.errors, "a new redirect (en, light, desktop)", { strict: true });
  await shoot(a.page, "add-en-light-desktop");
  await form.getByRole("button", { name: "Create redirect" }).click();
  await a.page.getByTestId("redirect-made").waitFor({ timeout: 15_000 }).catch(async () => fail(`the redirect wasn't made: ${await form.innerText()}`));
  await trace.getByTestId("redirect-waiting").waitFor({ timeout: 15_000 });
  await check(a.page, a.errors, "a redirect waiting to be published (en, light, desktop)", { strict: true });
  await shoot(a.page, "waiting-en-light-desktop");
  if ((await resolve("/old-size-chart")).kind === "redirect") fail("the redirect works before it is published");
  await trace.getByRole("button", { name: "Publish redirect from /old-size-chart" }).click();
  const dialog = a.page.getByRole("dialog");
  await dialog.getByTestId("publish-confirm").and(a.page.locator(":enabled")).click({ timeout: 15_000 });
  await a.page.locator('[data-testid="address-trace"][data-outcome="page"]').waitFor({ timeout: 15_000 });
  const answer = await resolve("/old-size-chart");
  if (answer.kind !== "redirect" || !answer.location.endsWith("/which-size")) fail(`the site answers ${JSON.stringify(answer)} at /old-size-chart`);
  ok("an address that leads nowhere got a redirect to a page, published from the view and followed by the site");

  // 4. The filters are in the address, and a redirect is deleted after what that does is shown.
  await a.page.goto(`${host}/admin/content/types/redirect?origin=moved`);
  await row("/sizing").waitFor({ timeout: 15_000 });
  if ((await row("/fitting").count()) > 0) fail("From moved pages lists one somebody made");
  await a.page.goto(`${host}/admin/content/types/redirect?origin=manual&q=map`);
  await row("/shop-map").getByRole("button", { name: "Delete redirect from /shop-map" }).click({ timeout: 15_000 });
  const confirm = a.page.getByRole("alertdialog");
  await confirm.getByRole("button", { name: /^Delete/ }).and(a.page.locator(":enabled")).click({ timeout: 15_000 });
  await row("/shop-map").waitFor({ state: "detached", timeout: 15_000 });
  await until("the site still follows a deleted redirect", async () => (await resolve("/shop-map")).kind !== "redirect");
  await a.page.goto(`${host}/admin/content/types/redirect?deleted=1`);
  await row("/shop-map").getByRole("button", { name: "Restore" }).waitFor({ timeout: 15_000 });
  await a.context.close();
  ok("the filters are in the address; a redirect is deleted, and can be restored");

  // 5. Norwegian and dark, a phone and 320 px: the list, a chain and the form stay inside.
  for (const v of [
    { lang: "en", theme: "dark", device: "desktop" },
    { lang: "nb", theme: "dark", device: "desktop" },
    { lang: "nb", theme: "light", device: "desktop" },
    { lang: "en", theme: "light", device: "phone" },
    { lang: "nb", theme: "dark", device: "phone" },
    { lang: "nb", theme: "light", viewport: { width: 320, height: 720 }, label: "nb-light-320" },
    { lang: "en", theme: "light", viewport: { width: 1024, height: 768 }, label: "en-light-1024" },
  ]) {
    const label = v.label ?? `${v.lang}-${v.theme}-${v.device}`;
    const b = await open(v);
    for (const [name, query, ready] of [["list", "", "redirect-list"], ["chain", "?q=/fitting", "redirect-chain"], ["add", "?q=/jobs", "redirect-offer"]]) {
      await b.page.goto(`${host}/admin/content/types/redirect${query}`);
      await b.page.getByTestId(ready).waitFor({ timeout: 15_000 });
      if (name === "add") {
        await b.page.getByTestId("redirect-offer").click();
        await b.page.getByTestId("redirect-add").waitFor({ timeout: 5_000 });
      }
      await noSidewaysScroll(b.page, `Redirects, ${name} (${label})`);
      await check(b.page, b.errors, `Redirects, ${name} (${label})`, { strict: true });
      await shoot(b.page, `${name}-${label}`, { fullPage: v.device !== "desktop" });
    }
    if (v.device !== "desktop") {
      // On a phone the list comes first; its filters are in the panel, which gives way to the list again.
      await b.page.goto(`${host}/admin/content/types/redirect`);
      await b.page.getByTestId("list-filters").click();
      await b.page.getByTestId("redirect-search").fill("/fitting");
      await b.page.getByTestId("address-verdict").filter({ hasText: "/fitting:" }).waitFor({ timeout: 15_000 });
      await noSidewaysScroll(b.page, `Redirects, the filters (${label})`);
      await check(b.page, b.errors, `Redirects, the filters (${label})`, { strict: true });
      await shoot(b.page, `filters-${label}`);
      await tabsInSight(b.page, `Redirects, the filters (${label})`);
      await b.page.getByTestId("redirect-search").press("Enter");
      await b.page.getByTestId("list-panel").waitFor({ state: "hidden", timeout: 5_000 });
      await b.page.getByTestId("address-trace").waitFor({ timeout: 5_000 });
    }
    await b.context.close();
  }
  ok(`Redirects is axe and CSP clean in English and Norwegian, light and dark, from 320 px up; ${written.length} screenshots in ${out}`);
  return written;
}

/** Tab, from a list's search to Show the list and back: what has the focus is never behind that button, which stays at the panel's foot (WCAG 2.4.11). */
async function tabsInSight(page, what) {
  await page.locator(".panel-search input").focus();
  for (const key of ["Tab", "Shift+Tab"]) {
    let steps = 0;
    for (; steps < 40; steps++) {
      const at = await page.evaluate(() => {
        const el = document.activeElement;
        const foot = document.querySelector(".list-panel-done");
        if (foot.contains(el)) return { foot: true };
        if (el.matches(".panel-search input")) return { search: true };
        const box = (el.closest("label") ?? el).getBoundingClientRect();
        return { name: (el.closest("label") ?? el).textContent.trim(), over: Math.round(box.bottom - foot.getBoundingClientRect().top) };
      });
      if (at.over > 0) fail(`${what}: ${key} put the focus on ${at.name}, ${at.over} px of it behind Show the list`);
      if (key === "Tab" ? at.foot : at.search && steps > 0) break;
      await page.keyboard.press(key);
    }
    if (steps < 2 || steps === 40) fail(`${what}: ${key} took ${steps} steps between the search and Show the list`);
  }
}

/**
 * A changeset reviewed twice (`review-again`): an article edited and one made in it. The new article shows on its page, with nothing before, its page
 * said to be new once and only the change the person is on outlined, and as text without a mark on every word. Sent back
 * from the review, one sentence is changed and one page untouched: the same person sees that sentence alone, from what they
 * read, then everything with it marked. On a desktop, a phone, at 320 px, and in Norwegian and dark; axe and the CSP on each.
 * Screenshots in artifacts/admin-shots/review-again/.
 */
export async function reviewAgainFlow({ browser, host, storageState, out, dev }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open, check, shoot, until } = flowKit({ browser, host, out, asDev, written });
  const suffix = randomUUID().slice(0, 8);
  const paragraphs = (third) => ["The greenhouse opens on the first Saturday in March, and the first seedlings are ready.", "Tomatoes and peppers want warmth from below, so ask for a tray with a heating mat.", third, "Everything we sell is grown here, without peat."];
  const text = (...lines) => md(lines.join("\n\n"));
  const make = async (fields, changeset) => (await asDev("POST", "entries", { type: "article", site: "main", locale: "en", ...(changeset ? { changeset } : {}), fields })).entry.id;
  const old = await make({ slug: `greenhouse-${suffix}`, heading: "The greenhouse in March", summary: "What is ready, and when.", body: text(...paragraphs("Bring a box for the plants.")), publishedOn: "2027-02-20" });
  await asDev("POST", `entries/${old}/publish`, {});
  const cs = (await asDev("POST", "changesets", { title: "Spring in the greenhouse" })).id;
  await asDev("PATCH", `entries/${old}`, { changeset: cs, locale: "en", set: { heading: "The greenhouse opens in March", body: text(...paragraphs("Bring a box for the plants, or buy one for 5 euros."), "Dogs are welcome on a lead.") } });
  const fresh = await make({ slug: `sowing-${suffix}`, heading: "What to sow in April", summary: "Four vegetables that manage a cold night.", body: text("Peas, spinach, radishes and broad beans can all go straight into the bed in April.", "Cover them with fleece when the forecast says frost."), publishedOn: "2027-03-20" }, cs);
  await asDev("POST", `changesets/${cs}/request-review`, { comment: "Ready for a look." });

  const at = (entry, more = "") => `${host}/admin/changesets/${cs}?entry=${entry}${more}`;
  const frame = (page, side) => page.getByTestId(`compare-frame-${side}`).locator('[data-testid="preview-frame"]');
  const site = (page, side) => page.frameLocator(`[data-testid="compare-frame-${side}"] [data-testid="preview-frame"]`);
  const outlined = (page, side) => site(page, side).locator("#aronia-regions > .aronia-compare-outline").count().catch(() => 0);
  const loaded = (page, side, what) => frame(page, side).and(page.locator('[data-ready="true"]')).waitFor({ timeout: 30_000 }).catch(() => fail(`${what}: the ${side} page didn't load`));

  // 1. The article made in the changeset, on its page and as text, on a desktop and a phone.
  const views = [["desktop", {}], ["phone", { device: "phone" }]];
  for (const [name, options] of views) {
    const n = await open({ storageState, ...options });
    await n.page.goto(at(fresh));
    await loaded(n.page, "after", `the new article (${name})`);
    await site(n.page, "after").getByRole("heading", { name: "What to sow in April" }).first().waitFor({ timeout: 15_000 }).catch(() => fail(`the new article isn't on its page (${name})`));
    await n.page.getByTestId("compare-new-page").waitFor({ timeout: 5_000 }).catch(() => fail(`the review doesn't say that the page is new (${name})`));
    if ((await outlined(n.page, "after")) !== 0) fail(`the new page is marked before anyone stepped to a change (${name})`);
    await shoot(n.page, `new-article-page-${name}`);
    // The address's part of the page has no place on it: the steps go on to the heading's.
    for (let step = 0; step < 4 && (await outlined(n.page, "after")) !== 1; step++) {
      await n.page.getByTestId("compare-next-change").filter({ visible: true }).first().click();
      await n.page.waitForTimeout(700);
    }
    if ((await outlined(n.page, "after")) !== 1) fail(`the change stepped to on a new page has ${await outlined(n.page, "after")} outlines, not one (${name})`);
    await shoot(n.page, `new-article-step-${name}`);
    await check(n.page, n.errors, `a new article's page in a review (${name})`);
    await n.page.getByTestId("compare-side-before").click();
    await n.page.getByTestId("compare-placeholder-before").waitFor({ timeout: 10_000 }).catch(() => fail(`nothing says that the new article has no page before (${name})`));
    await shoot(n.page, `new-article-before-${name}`);
    await n.page.getByTestId("compare-view-text").click();
    const diff = n.page.getByTestId("compare-diff");
    await diff.getByText("Cover them with fleece").waitFor({ timeout: 10_000 });
    if ((await diff.locator("ins, del, .block-added").count()) !== 0) fail(`a new article's text is marked word by word (${name})`);
    await shoot(n.page, `new-article-text-${name}`);
    await check(n.page, n.errors, `a new article's text in a review (${name})`);
    await n.context.close();
  }
  ok("a new article showed on its page, said to be new once, with nothing before, and as text without marks, on a desktop and a phone");

  // 2. Read and sent back, in the review.
  const r = await open({ storageState });
  await r.page.goto(at(old));
  await r.page.getByTestId("compare-rail").waitFor({ timeout: 15_000 });
  if ((await r.page.getByTestId("review-since").count()) !== 0) fail("a changeset nobody reviewed says what changed since a review");
  await r.page.getByRole("button", { name: "Send back…" }).first().click();
  const dialog = r.page.getByRole("dialog");
  await dialog.getByRole("textbox").fill("Say what a box costs with VAT.");
  await dialog.getByRole("button", { name: "Send back" }).click();
  await until("the changeset wasn't sent back", async () => (await asDev("GET", `changesets/${cs}`)).state === "open");
  await r.context.close();
  await asDev("PATCH", `entries/${old}`, { changeset: cs, locale: "en", set: { body: text(...paragraphs("Bring a box for the plants, or buy one for 6 euros with VAT."), "Dogs are welcome on a lead.") } });
  await asDev("POST", `changesets/${cs}/request-review`, { comment: "The price has VAT now, and I wrote that dogs are welcome on a lead. The new article is as it was. Please look before Friday, when the newsletter goes out." });

  // 3. Again: only the sentence, from what was read; then everything, with it marked.
  for (const [name, options] of [...views, ["phone-nb-dark", { device: "phone", lang: "nb", theme: "dark" }], ["320", { viewport: { width: 320, height: 640 }, touch: true }], ["landscape", { viewport: { width: 844, height: 390 }, touch: true }]]) {
    const s = await open({ storageState, ...options });
    await s.page.goto(`${host}/admin/changesets/${cs}`);
    const note = s.page.getByTestId("review-since").filter({ visible: true }).first();
    await note.waitFor({ timeout: 20_000 }).catch(() => fail(`a second review doesn't say what changed since the first (${name})`));
    const wide = name === "desktop";
    if (wide && (await s.page.getByTestId("compare-entry").count()) !== 1) fail("a second review lists more than the entry that changed");
    await s.page.waitForTimeout(600);
    await shoot(s.page, `since-${name}`);
    if (!wide) {
      // All of the note and its choice in view without scrolling, under a long comment too, and the choice a finger's size.
      const placed = await note.evaluate((el) => {
        const [box, own] = [(el.closest(".review-notices") ?? document.body).getBoundingClientRect(), el.getBoundingClientRect()];
        const buttons = [...el.querySelectorAll("button")].map((b) => b.getBoundingClientRect());
        return { inView: own.top >= box.top && own.bottom <= Math.min(box.bottom, innerHeight), least: Math.min(...buttons.map((b) => Math.min(b.height, b.width))), own: [own.top, own.bottom], box: [box.top, box.bottom] };
      });
      if (!placed.inView) fail(`what the second review leaves out isn't in view (${name}): ${JSON.stringify(placed)}`);
      if (placed.least < 44) fail(`the choice of what a second review shows is ${placed.least} px, not 44 (${name})`);
    }
    if (!wide) await s.page.getByTestId("compare-view-text").click();
    const diff = s.page.getByTestId("compare-diff");
    await diff.waitFor({ timeout: 15_000 });
    await until(`the text isn't the one change since the review (${name})`, async () => (await diff.locator("[data-change-key]").count()) === 1 && /6/.test((await diff.locator("ins").allTextContents()).join("")));
    await noSidewaysScroll(s.page, `a second review (${name})`);
    await check(s.page, s.errors, `a second review, only what changed (${name})`);
    await shoot(s.page, `since-text-${name}`);
    if (wide) {
      await loaded(s.page, "after", "a second review");
      await until("the page doesn't outline the changed paragraph alone", async () => (await outlined(s.page, "after")) === 1);
    }
    await note.getByTestId("since-all").click();
    await until(`everything doesn't mark the one new change (${name})`, async () => (await diff.locator("[data-change-since]").count()) === 1 && (await diff.locator("[data-change-key]").count()) === 3);
    if (wide && (await s.page.getByTestId("compare-entry").count()) !== 2) fail("Everything doesn't list both entries");
    await diff.locator("[data-change-since]").scrollIntoViewIfNeeded();
    await check(s.page, s.errors, `a second review, everything (${name})`);
    await shoot(s.page, `since-everything-${name}`);
    await s.context.close();
  }
  ok("sent back and changed, the review showed its reviewer the one new sentence, then everything with it marked");
  await asDev("POST", `changesets/${cs}/abandon`, {});
  return written;
}

/**
 * A first week in the admin: Ingrid, who writes and may not publish, and Anna, her editor, both from their invitations. Ingrid
 * goes from her passkey into the admin, makes an article under the page articles are listed at, checks it for problems and asks
 * for approval; Anna sends it back; Ingrid finds it in Today, writes again and asks again; Anna publishes it, sees it on the
 * site, schedules another page and writes on in the shared draft. Screenshots in artifacts/admin-shots/week/.
 */
export async function weekFlow({ browser, host, out, dev, mailDir }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open, check, shoot, until, waitState, approve, mailTo, invitationLink } = flowKit({ browser, host, out, asDev, written });
  const seen = (locator, what, timeout = 20_000) => locator.first().waitFor({ timeout }).catch(async () => fail(`${what}: ${(await locator.page().locator("body").innerText().catch(() => "")).slice(0, 900)}`));
  const saved = (page) => page.locator('[data-testid="save-state"][data-state="saved"]').waitFor({ timeout: 15_000 });
  /** From the invitation's email, with a new passkey, by the page's main button into the admin. */
  const arrive = async (email, name, role) => {
    await asDev("POST", "users", { email, name, roles: [role] });
    const link = invitationLink(await mailTo(mailDir, email));
    const at = await open({ passkeys: [] });
    await at.page.goto(link);
    await at.page.getByRole("button", { name: "Register a passkey" }).click();
    await at.page.waitForURL(/\/auth\/done/, { timeout: 15_000 });
    return at;
  };
  const [ingrid, anna] = await Promise.all([arrive("ingrid.week@example.com", "Ingrid Solberg", "author"), arrive("anna.week@example.com", "Anna Berg", "editor")]);
  const i = ingrid.page;
  const a = anna.page;

  // 1. The page after the passkey leads into the admin, signed in; what is for developers is folded away.
  const main = i.locator("a.button.primary");
  await seen(main, "the page after the first sign-in has no main button");
  if (await i.getByText("aronia login").isVisible()) fail("the page after the first sign-in shows the CLI to a writer");
  await check(i, ingrid.errors, "after the first sign-in", { strict: true });
  await shoot(i, "first-sign-in-en-light-desktop");
  await main.click();
  await i.waitForURL(/\/admin\//, { timeout: 15_000 });
  await seen(i.getByTestId("entry-editor"), "the main button doesn't open the admin signed in");
  await a.locator("a.button.primary").click();
  await seen(a.getByTestId("entry-editor"), "the main button doesn't open the admin signed in for Anna");
  ok("after the invitation and the passkey, the main button opens the admin, signed in");

  // 2. "+" under the page articles are listed at offers Article first; New has it too.
  const news = (await asDev("GET", "entries?type=newsPage&site=main&limit=50")).items.find((e) => e.url?.endsWith("/news")) ?? fail("no News page");
  await i.goto(`${host}/admin/entries/${news.id}?locale=en`);
  await i.getByTestId("panel-tab-site").click();
  // A person of two sites works in the opened page's site, with New content beside it, and so does her next tab.
  const siteIn = (page) => page.getByTestId("site-switcher").locator(".site-switcher-value");
  await seen(siteIn(i).filter({ hasText: "Example" }), "the site isn't the opened page's");
  await seen(i.getByTestId("new-page"), "New content isn't there with a page open");
  await shoot(i, "site-of-the-page-en-light-desktop");
  const next = await ingrid.context.newPage();
  await next.goto(`${host}/admin/changesets`);
  await next.getByTestId("panel-tab-site").click();
  await seen(siteIn(next).filter({ hasText: "Example" }), "a new tab doesn't begin in the site used last");
  await seen(next.getByTestId("new-page"), "New content isn't there in a new tab");
  await next.close();
  const row = i.locator(`[data-testid="panel"] [role="row"][data-key="${news.id}"]`);
  await seen(row, "News isn't in the panel");
  await i.getByTestId("new-page").click();
  const types = i.getByTestId("new-entry-types");
  await types.waitFor({ timeout: 10_000 });
  if (!/Article/.test(await types.innerText())) fail(`New doesn't offer Article: ${await types.innerText()}`);
  await i.keyboard.press("Escape");
  await types.waitFor({ state: "detached", timeout: 5_000 });
  await row.hover();
  await until("+ under News isn't offered", async () => (await row.getByRole("button", { name: /^New under/ }).count()) > 0);
  await row.getByRole("button", { name: /^New under/ }).click();
  await types.waitFor({ timeout: 10_000 });
  const first = await types.locator("label").first().innerText();
  if (!first.startsWith("Article")) fail(`+ under News offers ${JSON.stringify(first)} first, not Article`);
  await check(i, ingrid.errors, "+ under News", { strict: true });
  await shoot(i, "new-under-news-en-light-desktop");
  await types.locator("button[type=submit]").click();
  const step = i.getByTestId("create-step");
  await step.waitFor({ timeout: 10_000 });
  await until("the cursor isn't in the new article's first field", async () => i.evaluate(() => document.activeElement?.closest('[data-testid="create-step"]') !== null && document.activeElement?.tagName === "INPUT"));
  const heading = "Five knots worth knowing";
  await i.keyboard.type(heading);
  await step.locator("button[type=submit]").click();
  await i.waitForURL((u) => u.pathname.includes("/entries/") && !u.pathname.endsWith(news.id), { timeout: 15_000 });
  const article = new URL(i.url()).pathname.split("/").pop();
  await seen(i.getByTestId("editor-publish"), "the new article has no main action");
  ok("+ under the page articles are listed at offers Article first, New offers it too, and the cursor is in its first field");

  // 3. Check for problems: what stops the writing, not what Ingrid may not run.
  await i.getByTestId("editor-more").click();
  await i.getByTestId("editor-menu-check").click();
  const problems = i.getByTestId("problems-panel");
  await seen(problems, "the problems didn't open");
  await until("the check didn't finish", async () => /No problems|publish/i.test(await problems.innerText()));
  if (/permission|entries\.publish/.test(await problems.innerText())) fail(`Check for problems says ${await problems.innerText()}`);
  if (!/Published on/.test(await problems.innerText())) fail(`Check for problems doesn't name the missing date: ${await problems.innerText()}`);
  await check(i, ingrid.errors, "Check for problems as a writer", { strict: true });
  await shoot(i, "problems-as-a-writer-en-light-desktop");
  // Asking finds the same before anything is written, with the way to the field.
  const inReview = async () => (await asDev("GET", "changesets?limit=100")).items.length;
  const madeBefore = await inReview();
  await i.reload();
  await i.getByTestId("editor-publish").click();
  const refused = i.getByTestId("publish-entry");
  const missing = refused.getByTestId("publish-problems").getByRole("link").filter({ hasText: "Published on" }).first();
  await seen(missing, "asking for approval doesn't say which field is missing");
  await check(i, ingrid.errors, "asking for approval with a field missing", { strict: true });
  await shoot(i, "ask-stopped-en-light-desktop");
  if ((await inReview()) !== madeBefore) fail("a changeset was made for a request that can't go out");
  await refused.getByRole("button", { name: "Cancel" }).click();
  // Its address has the date in it: Browse says so, and she fills it in there, with one press for today.
  await i.getByTestId("editor-mode-browse").click();
  const needs = i.getByTestId("preview-needs");
  await seen(needs, "Browse doesn't let her fill in what the address needs");
  const drafted = async () => (await asDev("GET", `entries/${article}?locale=en`)).fields.publishedOn ?? null;
  if ((await drafted()) !== null) fail("a date was filled in that nobody chose");
  await check(i, ingrid.errors, "an article without an address, in Browse", { strict: true });
  await shoot(i, "address-needs-en-light-desktop");
  await i.setViewportSize({ width: 390, height: 844 });
  await i.waitForTimeout(200);
  await noSidewaysScroll(i, "an article without an address on a phone");
  await shoot(i, "address-needs-en-light-phone");
  await i.setViewportSize({ width: 1440, height: 900 });
  await needs.getByRole("button", { name: "Use today" }).click();
  await i.frameLocator('[data-testid="preview-frame"]:visible').getByRole("heading", { name: heading }).first().waitFor({ timeout: 20_000 }).catch(() => fail("the page doesn't show once the date is filled in"));
  const today = await i.evaluate(() => new Date().toLocaleDateString("sv"));
  if ((await drafted()) !== today) fail(`Use today wrote ${await drafted()}, not ${today}`);
  await shoot(i, "address-filled-in-en-light-desktop");
  await asDev("PATCH", `entries/${article}`, { target: "shared", locale: "en", set: { publishedOn: "2026-12-01", summary: "Two for the tent, three for the boat." } });
  await i.reload();
  await seen(i.getByTestId("editor-publish"), "the article didn't come back");
  await i.getByTestId("editor-more").click();
  await i.getByTestId("editor-menu-check").click();
  await until("the check still finds something", async () => /No problems/i.test(await problems.innerText().catch(() => "")));
  ok("Check for problems names what is missing in the writing, for someone who may not publish");

  // A picture pasted into the text: it takes none, and the picture field is a press away.
  await i.goto(`${host}/admin/entries/${article}?locale=en&mode=edit`);
  await openDrawer(i);
  const textField = i.locator('[data-path="body"] .ProseMirror').first();
  await textField.click();
  await textField.evaluate((el) => {
    const data = new DataTransfer();
    data.items.add(new File([new Uint8Array([137, 80, 78, 71])], "knot.png", { type: "image/png" }));
    el.dispatchEvent(new ClipboardEvent("paste", { clipboardData: data, bubbles: true, cancelable: true }));
  });
  const none = i.getByTestId("rt-no-pictures");
  await seen(none.filter({ hasText: "Images aren't allowed in this text field." }), "a pasted picture does nothing, without a word");
  await none.scrollIntoViewIfNeeded();
  await check(i, ingrid.errors, "a picture pasted into a text", { strict: true });
  await shoot(i, "pasted-picture-en-light-desktop");
  await none.getByTestId("rt-picture-field").click();
  await until("the way to the picture field doesn't lead there", async () => i.evaluate(() => document.activeElement?.closest('[data-path="hero"]') !== null));
  ok("a picture pasted into a text is answered, with the way to the picture field");

  // A new picture without a description goes along with the article: she is told, though she may not publish either.
  await i.locator('[data-path="hero"] input[type=file]').first().setInputFiles({ name: "knot.png", mimeType: "image/png", buffer: orchard(640, 420, 1.6) });
  await seen(i.getByTestId("picture-text"), "the picture she uploaded has no field for its description");
  await saved(i);
  await i.getByTestId("editor-publish").click();
  const reminder = i.getByTestId("publish-entry").getByTestId("without-text");
  await seen(reminder.filter({ hasText: heading }), "asking for approval says nothing of a new picture without a description");
  await check(i, ingrid.errors, "asking for approval with a new picture without a description", { strict: true });
  await shoot(i, "ask-picture-without-text-en-light-desktop");
  await i.getByTestId("publish-entry").getByRole("button", { name: /^(Cancel|Close)$/ }).first().click();
  ok("somebody who may not publish is told of a new picture without a description");
  await asDev("PATCH", `entries/${article}`, { target: "shared", locale: "en", set: { hero: null } });
  await i.reload();
  await seen(i.getByTestId("editor-publish"), "the article didn't come back");

  // 4. She asks for approval with a message; Anna sends it back with one.
  const say = "Is the last knot too hard for beginners?";
  await i.getByTestId("editor-publish").click();
  const dialog = i.getByTestId("publish-entry");
  await dialog.waitFor({ timeout: 10_000 });
  const ask = dialog.getByTestId("publish-ask").and(i.locator(":enabled"));
  const confirm = dialog.getByTestId("publish-request-confirm");
  await ask.or(confirm).first().waitFor({ timeout: 15_000 });
  if (await ask.isVisible()) await ask.click();
  await dialog.getByRole("textbox").last().fill(say);
  await confirm.and(i.locator(":enabled")).click({ timeout: 15_000 });
  await dialog.waitFor({ state: "detached", timeout: 15_000 }).catch(async () => fail(`asking for approval stopped: ${await dialog.innerText()}`));
  // She stays on the article, in its changeset, which says that it waits, with her message.
  const waiting = i.getByTestId("approval-note");
  await seen(waiting.filter({ hasText: /Sent for approval .*can approve this\. You can continue editing in the meantime/ }), "nothing says who can approve the article");
  if (/No one has permission to approve|No one can approve/.test(await waiting.innerText())) fail(`the article has nobody to approve it: ${await waiting.innerText()}`);
  await seen(waiting.getByTestId("approval-comment").filter({ hasText: say }), "her message isn't there");
  if (!new URL(i.url()).pathname.endsWith(article)) fail(`after asking, she isn't on the article: ${i.url()}`);
  const changeset = new URL(i.url()).searchParams.get("changeset") ?? fail(`after asking, the article isn't open in its changeset: ${i.url()}`);
  const worksIn = () => i.evaluate(() => sessionStorage.getItem("aronia:working-in"));
  if ((await asDev("GET", `changesets/${changeset}`)).title !== heading) fail("the changeset doesn't have the article's title");
  await seen(i.getByTestId("bar").getByText("Waiting for approval"), "the bar doesn't say that it waits");
  await i.waitForTimeout(500);
  await check(i, ingrid.errors, "an article sent for approval", { strict: true });
  await shoot(i, "asked-new-article-en-light-desktop");
  for (const width of [390, 320]) {
    await i.setViewportSize({ width, height: 800 });
    await i.waitForTimeout(200);
    await noSidewaysScroll(i, `an article sent for approval at ${width} px`);
    if (width === 390) await shoot(i, "asked-new-article-en-light-phone");
  }
  await i.setViewportSize({ width: 1440, height: 900 });
  // What was sent: the new page alone, and words about what she can do there.
  await waiting.getByRole("link", { name: "View submitted changes" }).click();
  await i.waitForURL(new RegExp(`/admin/changesets/${changeset}`), { timeout: 15_000 });
  await seen(i.locator('[data-testid="compare"][data-view="page"]'), "a page that was never on the site doesn't open on its new page");
  await seen(i.getByText("Waiting for an editor to approve.").first(), "the review doesn't say that it waits for an editor");
  if (/permission/.test(await i.locator("body").innerText())) fail("the review speaks of a permission");
  await check(i, ingrid.errors, "the review of her own request", { strict: true });
  await shoot(i, "review-own-request-en-light-desktop");
  // Back, an address without the changeset and Find's recent entries all lead to the article where it is, never to an empty one.
  const whereItIs = async (how) => {
    await seen(i.getByTestId("approval-note"), `${how}: nothing says that the article waits`);
    await i.waitForURL((u) => u.pathname.endsWith(article) && u.searchParams.get("changeset") === changeset, { timeout: 15_000 }).catch(() => fail(`${how}, the article opens at ${i.url()}`));
    await openDrawer(i);
    await until(`${how}, the article is empty`, async () => (await i.locator('[data-path="heading"] :is(input, textarea)').first().inputValue()) === heading);
  };
  await i.goBack();
  await whereItIs("by Back");
  await i.goto(`${host}/admin/entries/${article}?locale=en&mode=edit`);
  await whereItIs("from an address");
  await check(i, ingrid.errors, "an article only the request has, from an address without it", { strict: true });
  await shoot(i, "only-in-the-request-en-light-desktop");
  await i.keyboard.press("ControlOrMeta+k");
  const recent = i.getByTestId("palette").getByRole("option").filter({ hasText: heading });
  await seen(recent, "the article isn't among the recent entries by its title");
  if ((await recent.count()) !== 1) fail(`the recent entries have the article ${await recent.count()} times`);
  if ((await i.getByTestId("palette").innerText()).includes("Untitled")) fail("the recent entries have an Untitled one");
  await i.keyboard.press("Escape");
  // A copy of it can only be in the request: the dialog says so, and nothing is made until she says yes.
  await i.getByTestId("editor-more").click();
  await i.getByTestId("editor-menu-duplicate").click();
  const copying = i.getByTestId("entry-action-dialog");
  await seen(copying.getByTestId("joins-sent"), "Duplicate doesn't say that the copy joins what was sent");
  await check(i, ingrid.errors, "Duplicate in a request that was sent", { strict: true });
  await shoot(i, "duplicate-joins-the-request-en-light-desktop");
  await copying.getByRole("button", { name: "Cancel" }).click();
  if ((await asDev("GET", `changesets/${changeset}`)).entries.length !== 1) fail("the request got another page from a dialog that was cancelled");
  ok("an article only the request has opens there by Back, from an address and from the recent entries, and a copy of it says where it goes");
  // On a phone the message and Send back are over the page.
  await a.setViewportSize({ width: 390, height: 844 });
  await a.goto(`${host}/admin/changesets/${changeset}`);
  const message = a.getByTestId("review-message").filter({ visible: true });
  await seen(message.filter({ hasText: say }), "the writer's message isn't in sight on a phone");
  await noSidewaysScroll(a, "the review on a phone");
  await check(a, anna.errors, "a review on a phone", { strict: true });
  await shoot(a, "review-en-light-phone");
  await a.setViewportSize({ width: 320, height: 640 });
  await noSidewaysScroll(a, "the review at 320 px");
  await a.setViewportSize({ width: 390, height: 844 });
  await a.getByTestId("review-send-back").click();
  await until("the cursor isn't in Send back's field", async () => a.evaluate(() => document.activeElement?.tagName === "TEXTAREA"));
  const comment = "Leave out the last knot, and say when to use the first.";
  await a.keyboard.type(comment);
  await a.getByTestId("compare-reject-submit").click();
  await waitState(changeset, "open", "after Anna sent it back");
  ok("on a phone, the writer's message and Send back are in sight, and the cursor is in the comment");

  // 5. Sent back stands first in Today, opens where it is written, with the comment in sight and asking again as the main action.
  await i.goto(`${host}/admin/`);
  await i.getByTestId("panel-tab-today").click();
  const back = i.getByTestId("today-returned").filter({ hasText: comment });
  await seen(back, "Today doesn't have what was sent back");
  await shoot(i, "sent-back-today-en-light-desktop");
  await back.click();
  await seen(i.getByTestId("approval-comment").filter({ hasText: comment }), "the comment isn't in sight in the editor");
  if (new URL(i.url()).searchParams.get("mode") !== "edit") fail(`it opened in ${i.url()}, not in Edit`);
  await openDrawer(i);
  const summary = i.locator('[data-path="summary"] textarea').first();
  await summary.fill("The first is for the tent, the second for the boat.");
  await saved(i);
  const again = i.getByTestId("editor-publish").filter({ hasText: "Request approval again" });
  await seen(again, "the main action doesn't ask again");
  await check(i, ingrid.errors, "sent back, in the editor", { strict: true });
  await shoot(i, "sent-back-editor-en-light-desktop");
  for (const width of [390, 320]) {
    await i.setViewportSize({ width, height: 800 });
    await i.waitForTimeout(200);
    await noSidewaysScroll(i, `sent back, in the editor at ${width} px`);
    if (width === 390) await shoot(i, "sent-back-editor-en-light-phone");
  }
  await i.setViewportSize({ width: 1440, height: 900 });
  await i.emulateMedia({ colorScheme: "dark" });
  await check(i, ingrid.errors, "sent back, in the editor (dark)", { strict: true });
  await shoot(i, "sent-back-editor-en-dark-desktop");
  await i.emulateMedia({ colorScheme: "light" });
  await again.click();
  await i.getByTestId("request-review").getByTestId("request-review-confirm").click();
  await waitState(changeset, "in_review", "after asking again");
  await seen(waiting.filter({ hasText: "Sent for approval" }), "after asking again, the article doesn't say that it waits");
  ok("what was sent back stands first in Today, opens in Edit with the comment in sight, and is asked about again from the bar");

  // 5b. A live page she asks about, takes back and asks about again. Outside the request it says that its changes wait. The next page she
  // opens and writes on goes to its own shared draft, also when she had gone back into the request.
  const front = (await asDev("GET", "entries?type=landingPage&site=main&limit=50")).items.find((e) => e.url === "/").id;
  const livePage = async (slug, heading, summary) => {
    const id = (await asDev("POST", "entries", { type: "landingPage", site: "main", locale: "en", parent: front, fields: { slug, heading, summary } })).entry.id;
    await asDev("POST", `entries/${id}/publish`, {});
    return id;
  };
  const hours = await livePage("opening-hours-week", "When we are open", "Monday to Friday, 10 to 18.");
  const loan = await livePage("borrow-boots", "Borrow boots", "Boots in all sizes, for a week.");
  const summaryOf = async (id, layer = "") => (await asDev("GET", `entries/${id}?locale=en${layer}`)).fields.summary;
  const write = async (text) => {
    await openDrawer(i);
    await i.locator('[data-path="summary"] :is(input, textarea)').first().fill(text);
    await saved(i);
  };
  /** As a person does: the page is clicked in the panel's Site tab. */
  const openInSite = async (id, name) => {
    await i.getByTestId("panel-tab-site").click();
    const at = i.locator(`[data-testid="panel"] [role="row"][data-key="${id}"]`);
    await seen(at, "the page isn't in the panel");
    await at.getByText(name).first().click();
    await i.waitForURL((u) => u.pathname.endsWith(id), { timeout: 15_000 });
    await i.frameLocator('[data-testid="preview-frame"]:visible').getByRole("heading", { name }).first().waitFor({ timeout: 20_000 }).catch(() => fail(`${name} is open, and the stage shows another page`));
  };
  await i.goto(`${host}/admin/entries/${hours}?locale=en&mode=edit`);
  await write("Monday to Saturday, 10 to 18.");
  await i.getByTestId("editor-publish").click();
  await dialog.waitFor({ timeout: 10_000 });
  await ask.or(confirm).first().waitFor({ timeout: 15_000 });
  if (await ask.isVisible()) await ask.click();
  await confirm.and(i.locator(":enabled")).click({ timeout: 15_000 });
  const sent = i.getByTestId("sent-note");
  const askedIn = async () => {
    await seen(waiting.filter({ hasText: "Sent for approval" }), "the page doesn't say that it waits");
    return new URL(i.url()).searchParams.get("changeset") ?? fail(`she isn't in the request: ${i.url()}`);
  };
  // Taken back, its edits are in the shared draft again and nobody is asked. She asks again.
  const taken = await askedIn();
  await waiting.getByTestId("approval-take-back").click();
  const takeBack = i.getByTestId("take-back");
  await takeBack.getByTestId("take-back-confirm").and(i.locator(":enabled")).waitFor({ timeout: 15_000 }).catch(async () => fail(`taking it back is stopped: ${await takeBack.innerText()}`));
  await check(i, ingrid.errors, "taking a request back", { strict: true });
  await shoot(i, "take-back-en-light-desktop");
  await takeBack.getByTestId("take-back-confirm").click();
  await seen(i.getByTestId("toast").filter({ hasText: "moved back to the draft." }), "nothing says that it was taken back");
  if ((await summaryOf(hours)) !== "Monday to Saturday, 10 to 18.") fail("what was taken back isn't in the shared draft");
  if ((await asDev("GET", `changesets/${taken}`)).state !== "abandoned") fail("the empty request is still there");
  if (new URL(i.url()).searchParams.has("changeset") || (await worksIn()) !== null) fail(`she isn't in the shared draft: ${i.url()}`);
  await shoot(i, "taken-back-en-light-desktop");
  // History names the changeset it was in by its title.
  await openDrawer(i);
  await i.getByTestId("editor-drawer").getByRole("tab", { name: "History" }).click();
  const versions = i.getByTestId("history-versions");
  await seen(versions.getByText(/^Moved into /).first(), "History doesn't say that the page moved into the changeset");
  await seen(versions.getByTestId("history-changeset").filter({ hasText: "When we are open" }).first(), "History doesn't name the changeset with a link");
  if (/[0-9a-f]{8}-[0-9a-f]{4}/.test(await versions.innerText())) fail("History shows a changeset's code");
  await check(i, ingrid.errors, "History with a changeset", { strict: true });
  await shoot(i, "history-changeset-en-light-desktop");
  // On a phone the words before the changeset's name keep their space.
  const small = await open({ device: "phone", storageState: await ingrid.context.storageState() });
  await small.page.goto(i.url());
  await openDrawer(small.page);
  await small.page.getByTestId("editor-drawer").getByRole("tab", { name: "History" }).click();
  const named = small.page.getByTestId("history-changeset").first();
  await seen(named, "History names no changeset on a phone");
  const words = await named.evaluate((link) => link.parentElement.innerText);
  if (!/ When we are open/.test(words)) fail(`History on a phone runs the words and the changeset's name together: ${JSON.stringify(words)}`);
  await check(small.page, small.errors, "History with a changeset on a phone", { strict: true });
  await shoot(small.page, "history-changeset-en-light-phone");
  await small.context.close();
  await i.getByTestId("editor-drawer").getByRole("tab", { name: "Fields" }).click();
  await i.getByTestId("editor-publish").and(i.locator(":enabled")).click({ timeout: 15_000 });
  await dialog.waitFor({ timeout: 10_000 });
  await ask.or(confirm).first().waitFor({ timeout: 15_000 });
  if (await ask.isVisible()) await ask.click();
  await confirm.and(i.locator(":enabled")).click({ timeout: 15_000 });
  const request = await askedIn();
  // Back in the shared draft, the page says that its changes wait.
  await i.getByTestId("working-in").click();
  await i.getByRole("menuitemradio", { name: /^Draft/ }).click();
  await seen(sent.filter({ hasText: "Your changes to When we are open are waiting for approval." }), "the page doesn't say that its changes wait");
  if (new URL(i.url()).pathname !== `/admin/entries/${hours}` || new URL(i.url()).searchParams.has("changeset") || (await worksIn()) !== null) fail(`she isn't on the page outside the request: ${i.url()}`);
  await until("the line about the request is there twice", async () => (await i.getByTestId("working-left").count()) === 0);
  await i.waitForTimeout(500);
  await check(i, ingrid.errors, "a page whose changes wait, from outside", { strict: true });
  await shoot(i, "asked-live-page-en-light-desktop");
  for (const width of [390, 320]) {
    await i.setViewportSize({ width, height: 800 });
    await i.waitForTimeout(200);
    await noSidewaysScroll(i, `a page whose changes wait at ${width} px`);
    if (width === 390) await shoot(i, "asked-live-page-en-light-phone");
  }
  await i.setViewportSize({ width: 1440, height: 900 });
  await openInSite(loan, "Borrow boots");
  await write("Boots in all sizes, for two weeks.");
  if ((await summaryOf(loan)) !== "Boots in all sizes, for two weeks.") fail("what she wrote on another page isn't in its shared draft");
  const inRequest = async () => (await asDev("GET", `changesets/${request}`)).entries.map((e) => e.id);
  if ((await inRequest()).includes(loan)) fail("another page joined the request that waits by being typed in");
  // Back in, to correct what waits; then another page again.
  await openInSite(hours, "When we are open");
  await sent.getByTestId("sent-go-on").click();
  await seen(i.getByTestId("approval-note"), "the way back into the request doesn't lead there");
  await write("Monday to Saturday, 10 to 17.");
  if ((await summaryOf(hours, `&changeset=${request}`)) !== "Monday to Saturday, 10 to 17.") fail("a correction of what waits isn't in the request");
  // A page made under it, or as a copy of it, isn't part of what was sent.
  const madeAt = async (what) => {
    await i.waitForURL((u) => u.pathname.includes("/entries/") && !u.pathname.endsWith(hours), { timeout: 15_000 }).catch(() => fail(`${what} didn't open`));
    if (new URL(i.url()).searchParams.has("changeset")) fail(`${what} opened in the request`);
    const id = new URL(i.url()).pathname.split("/").pop();
    if ((await inRequest()).includes(id)) fail(`${what} joined the request that waits`);
    await seen(i.getByTestId("editor-publish"), `${what} has no main action`);
  };
  await i.getByTestId("panel-tab-site").click();
  const hoursRow = i.locator(`[data-testid="panel"] [role="row"][data-key="${hours}"]`);
  await hoursRow.hover();
  await hoursRow.getByRole("button", { name: /^New under/ }).click();
  const under = i.getByTestId("new-entry-dialog");
  await under.waitFor({ timeout: 10_000 });
  if (await types.isVisible()) {
    await types.getByText("Landing page", { exact: true }).first().click();
    await types.locator("button[type=submit]").click();
  }
  await seen(step.filter({ hasText: "Created as an unpublished draft." }), "New under a page of the request doesn't say that it goes to the shared draft");
  await step.locator("input").first().fill("Holidays");
  await step.locator("button[type=submit]").click();
  await madeAt("a page made under one of the request");
  await i.goto(`${host}/admin/entries/${hours}?locale=en&mode=edit&changeset=${request}`);
  await seen(i.getByTestId("approval-note"), "the page doesn't open in the request");
  await i.getByTestId("editor-more").click();
  await i.getByTestId("editor-menu-duplicate").click();
  await seen(copying.filter({ hasText: "Takes effect immediately, outside any request." }), "Duplicate doesn't say that the copy goes to the shared draft");
  await copying.getByTestId("entry-action-confirm").click({ timeout: 15_000 });
  await madeAt("a copy of a page of the request");
  await i.goto(`${host}/admin/entries/${hours}?locale=en&mode=edit&changeset=${request}`);
  await seen(i.getByTestId("approval-note"), "the page doesn't open in the request again");
  await openInSite(loan, "Borrow boots");
  const left = i.getByTestId("working-left");
  await seen(left.filter({ hasText: "is waiting for approval." }), "nothing says that another page opened outside the request");
  if (!(await left.locator("a").first().getAttribute("href")).includes(request)) fail("the line has no way to the request");
  await i.waitForTimeout(500);
  await check(i, ingrid.errors, "another page, opened from a request that waits", { strict: true });
  await shoot(i, "another-page-en-light-desktop");
  await write("Boots in all sizes, for three weeks.");
  if ((await summaryOf(loan)) !== "Boots in all sizes, for three weeks.") fail("what she wrote on another page after a correction isn't in its shared draft");
  if ((await inRequest()).join() !== hours) fail(`the request has ${await inRequest()}, not only the page she asked about`);
  // Another page is open in a changeset that is sent meanwhile, from another tab: what she types next goes to the shared draft.
  // (With another text in the shared draft she would be asked which to keep.)
  await asDev("POST", `entries/${loan}/drafts/discard`, { target: "shared" });
  const winter = (await asDev("POST", "changesets", { title: "Boots for the winter" })).id;
  await asDev("PATCH", `entries/${hours}`, { changeset: winter, locale: "en", set: { summary: "Monday to Friday, 10 to 16." } });
  await i.goto(`${host}/admin/entries/${loan}?locale=en&mode=edit&changeset=${winter}`);
  await seen(i.locator(`[data-testid="working-in"][data-changeset="${winter}"]`), "the page doesn't open in the open changeset");
  await openDrawer(i);
  const typing = i.locator('[data-path="summary"] :is(input, textarea)').first();
  await typing.waitFor({ timeout: 15_000 });
  await asDev("POST", `changesets/${winter}/request-review`, {});
  await typing.fill("Boots in all sizes, for a month.");
  const carried = i.locator('[data-testid="editor-carried"][data-saved="true"]');
  await seen(carried.filter({ hasText: "was sent for approval before your latest edits were saved" }), "nothing says where the text went");
  if ((await typing.inputValue()) !== "Boots in all sizes, for a month.") fail("the text is gone from the field");
  if ((await summaryOf(loan)) !== "Boots in all sizes, for a month.") fail("what she typed isn't in the shared draft");
  if ((await asDev("GET", `changesets/${winter}`)).entries.some((e) => e.id === loan)) fail("a page joined a request that was sent while it was open");
  if ((await worksIn()) !== null) fail("the tab still works in the request");
  await check(i, ingrid.errors, "a page open while its changeset is sent", { strict: true });
  await shoot(i, "sent-while-open-en-light-desktop");
  // The page is open in a changeset that is published: the form goes back to the shared draft and says that the page is live.
  await asDev("POST", `entries/${loan}/drafts/discard`, { target: "shared" });
  const rain = (await asDev("POST", "changesets", { title: "Boots in the rain" })).id;
  await asDev("PATCH", `entries/${loan}`, { changeset: rain, locale: "en", set: { summary: "Rubber boots in all sizes." } });
  await i.goto(`${host}/admin/entries/${loan}?locale=en&mode=edit&changeset=${rain}`);
  await seen(i.locator(`[data-testid="working-in"][data-changeset="${rain}"]`), "the page doesn't open in the changeset that is published next");
  await asDev("POST", `changesets/${rain}/publish`, {});
  await i.evaluate(() => document.dispatchEvent(new Event("visibilitychange", { bubbles: true })));
  const isLive = i.getByTestId("editor-carried").filter({ hasText: "“Borrow boots” is live" });
  await seen(isLive, "nothing says that the page is live once its changeset is published");
  if (!((await isLive.getByRole("link", { name: "View live" }).getAttribute("href")) ?? "").includes("boots")) fail("the page that is live has no link to it on the site");
  if ((await i.getByTestId("working-closed").count()) !== 0) fail("a published changeset shows as a warning");
  await i.waitForURL((u) => !u.searchParams.has("changeset"), { timeout: 10_000 });
  if ((await worksIn()) !== null) fail("the tab still works in the published changeset");
  await i.waitForTimeout(500);
  await check(i, ingrid.errors, "a page open while its changeset is published", { strict: true });
  await shoot(i, "live-while-open-en-light-desktop");
  ok("a page open while its changeset is published goes back to the shared draft and says that it is live, with a link");
  // Published while she types: every letter is in the field and in the shared draft.
  const typedOn = " while seven wizards box and judge my vow of quiet patience";
  for (const n of [1, 2, 3]) {
    const mud = (await asDev("POST", "changesets", { title: `Boots in the mud ${n}` })).id;
    await asDev("PATCH", `entries/${loan}`, { changeset: mud, locale: "en", set: { summary: `Boots ${n}` } });
    await i.goto(`${host}/admin/entries/${loan}?locale=en&mode=edit&changeset=${mud}`);
    await typing.waitFor({ timeout: 15_000 });
    await typing.click();
    await i.keyboard.press("Control+End");
    const keys = i.keyboard.type(typedOn, { delay: 45 });
    await i.waitForTimeout(600);
    await asDev("POST", `changesets/${mud}/publish`, {});
    await i.evaluate(() => document.dispatchEvent(new Event("visibilitychange", { bubbles: true })));
    await keys;
    await i.waitForURL((u) => !u.searchParams.has("changeset"), { timeout: 10_000 });
    await i.waitForTimeout(2000);
    if ((await typing.inputValue()) !== `Boots ${n}${typedOn}`) fail(`a letter typed while the changeset was published is gone: ${await typing.inputValue()}`);
    if ((await summaryOf(loan)) !== `Boots ${n}${typedOn}`) fail(`a letter typed while the changeset was published isn't saved: ${await summaryOf(loan)}`);
    await asDev("POST", `entries/${loan}/drafts/discard`, { target: "shared" });
  }
  ok("no letter is lost when the changeset is published while she types");
  // A page that will be taken off the site says when.
  const down = (await asDev("POST", "changesets", { title: "No more boots" })).id;
  await asDev("POST", `entries/${loan}/unpublish`, { changeset: down });
  await asDev("POST", `changesets/${down}/schedule`, { publishAt: "2031-03-01T08:00:00Z" });
  await i.goto(`${host}/admin/entries/${loan}?locale=en`);
  await seen(sent.filter({ hasText: /Borrow boots will be unpublished .*2031/ }), "nothing says when the page is taken off the site");
  await check(i, ingrid.errors, "a page that will be taken down", { strict: true });
  await shoot(i, "taken-down-later-en-light-desktop");
  await asDev("POST", `changesets/${down}/unschedule`, {});
  // A takedown that waits for approval says so over the page in the shared draft too.
  const askedDown = (await asDev("POST", "changesets", { title: "No more boots for now" })).id;
  await asDev("POST", `entries/${loan}/unpublish`, { changeset: askedDown });
  await asDev("POST", `changesets/${askedDown}/request-review`, {});
  await i.goto(`${host}/admin/entries/${loan}?locale=en&mode=edit`);
  await seen(sent.filter({ hasText: "A request to unpublish Borrow boots is waiting for approval." }), "nothing says that taking the page down waits for approval");
  await check(i, ingrid.errors, "a page whose takedown waits for approval", { strict: true });
  await shoot(i, "taken-down-waits-en-light-desktop");
  for (const id of [request, winter, down, askedDown]) await asDev("POST", `changesets/${id}/abandon`, {});
  ok("a page open while its changeset is sent goes on in the shared draft with what is typed, and one that will be taken down says when");
  // A page that was never on the site is open in the shared draft while it moves into a request: the form goes along, with what is typed.
  const newPage = async (slug, heading, layer = {}) =>
    (await asDev("POST", "entries", { type: "landingPage", site: "main", locale: "en", parent: front, fields: { slug, heading, summary: "Bring them on a Tuesday." }, ...layer })).entry.id;
  const repairs = await newPage("boot-repairs", "We mend boots");
  const mending = (await asDev("POST", "changesets", { title: "Mending week" })).id;
  await i.goto(`${host}/admin/entries/${repairs}?locale=en&mode=edit`);
  await openDrawer(i);
  await typing.waitFor({ timeout: 15_000 });
  await asDev("POST", `changesets/${mending}/entries`, { entry: repairs, move: true });
  await asDev("POST", `changesets/${mending}/request-review`, {});
  await typing.fill("Bring them on a Wednesday.");
  await seen(carried.filter({ hasText: "Moved to “Mending week” while you had it open" }), "nothing says that the page moved into the request");
  if ((await typing.inputValue()) !== "Bring them on a Wednesday.") fail("the text is gone from the field after the page moved");
  if ((await i.locator('[data-path="heading"] :is(input, textarea)').first().inputValue()) !== "We mend boots") fail("the page that moved is empty");
  if ((await summaryOf(repairs, `&changeset=${mending}`)) !== "Bring them on a Wednesday.") fail("what she typed isn't in the request the page moved into");
  if ((await summaryOf(repairs)) !== null) fail("what she typed went to what is left of the page in the shared draft");
  if ((await worksIn()) !== mending) fail("the tab didn't follow the page into the request");
  await check(i, ingrid.errors, "a page that moved into a request while it was open", { strict: true });
  await shoot(i, "moved-while-open-en-light-desktop");
  // Opened while the tab works in another changeset, such a page opens where it is: moved there, made there, or only in the shared draft.
  const other = (await asDev("POST", "changesets", { title: "Plans for the spring" })).id;
  // She types in a new page and closes the tab at once, saying yes to the browser's question: the words are there when she opens it again.
  const spring = (await asDev("POST", "changesets", { title: "New in the spring" })).id;
  for (const [where, layer] of [["the draft", null], ["a request", spring]]) {
    const id = await newPage(`boot-news-${layer === null ? "shared" : "changeset"}`, "News about boots", layer ? { changeset: layer } : {});
    const address = `${host}/admin/entries/${id}?locale=en&mode=edit${layer ? `&changeset=${layer}` : ""}`;
    for (const words of ["First words, and gone.", "More words, and gone again."]) {
      const tab = await i.context().newPage();
      await tab.goto(address);
      await openDrawer(tab);
      const field = tab.locator('[data-path="summary"] :is(input, textarea)').first();
      await field.waitFor({ timeout: 15_000 });
      await quiet(tab);
      tab.on("dialog", (d) => void d.accept());
      await field.fill(words);
      await Promise.all([tab.waitForEvent("close", { timeout: 10_000 }), tab.close({ runBeforeUnload: true })]);
      const again = await i.context().newPage();
      await again.goto(address);
      await openDrawer(again);
      const shows = again.locator('[data-path="summary"] :is(input, textarea)').first();
      await shows.waitFor({ timeout: 15_000 });
      if ((await shows.inputValue()) !== words) fail(`what she typed in a new page in ${where} as she closed the tab is gone: ${JSON.stringify(await shows.inputValue())}`);
      await again.close();
    }
  }
  await asDev("POST", `changesets/${spring}/abandon`, {});
  ok("what is typed in a new page as the tab is closed is there when it is opened again, in the shared draft and in a changeset");
  const workshop = await newPage("boot-workshop", "Learn to mend boots", { changeset: mending });
  const polish = await newPage("boot-polish", "Polish your boots");
  for (const [id, heading, layer, says] of [
    [repairs, "We mend boots", mending, "Only exists in “Mending week”"],
    [workshop, "Learn to mend boots", mending, "Only exists in “Mending week”"],
    [polish, "Polish your boots", null, "Only exists in the draft"],
  ]) {
    await i.goto(`${host}/admin/entries/${id}?locale=en&mode=edit&changeset=${other}`);
    await seen(carried.filter({ hasText: says }), `nothing says that ${heading} opened where it is`);
    await openDrawer(i);
    await until(`${heading} is empty`, async () => (await i.locator('[data-path="heading"] :is(input, textarea)').first().inputValue()) === heading);
    if ((await worksIn()) !== layer) fail(`the tab isn't where ${heading} is`);
    if (id === repairs) await shoot(i, "only-in-another-en-light-desktop");
  }
  await check(i, ingrid.errors, "pages that only another layer has", { strict: true });
  if ((await asDev("GET", `changesets/${other}`)).entries.length > 0) fail("a page joined a changeset by being opened from it");
  for (const id of [mending, other]) await asDev("POST", `changesets/${id}/abandon`, {});
  ok("a page that moves into a request while it is open is followed there with what is typed, and one only another layer has opens there");
  ok("after asking for approval she is outside the request; pages she opens and writes on don't join it, and the page that waits says so and leads back in");

  // 5c. A picture uploaded after asking goes back with the article, before it. While the dialog is open, Anna approves with her passkey:
  // nothing moves before Ingrid has read that.
  {
    const rope = (await asDev("POST", "entries", { type: "article", site: "main", locale: "en", fields: { slug: "splicing-rope", heading: "Splicing rope", summary: "Two ropes made one.", publishedOn: "2026-12-01" } })).entry.id;
    const inIt = async (id) => (await asDev("GET", `changesets/${id}`)).entries;
    await i.goto(`${host}/admin/entries/${rope}?locale=en&mode=edit`);
    await i.getByTestId("editor-publish").and(i.locator(":enabled")).click({ timeout: 15_000 });
    await dialog.waitFor({ timeout: 10_000 });
    await ask.or(confirm).first().waitFor({ timeout: 15_000 });
    if (await ask.isVisible()) await ask.click();
    await confirm.and(i.locator(":enabled")).click({ timeout: 15_000 });
    const sentIn = await askedIn();
    await i.goto(`${host}/admin/entries/${rope}?locale=en&mode=edit&changeset=${sentIn}`);
    await openDrawer(i);
    await i.locator('[data-path="hero"] input[type=file]').first().setInputFiles({ name: "splice.png", mimeType: "image/png", buffer: orchard(640, 420, 1.1) });
    await until("the picture isn't in the request", async () => (await inIt(sentIn)).some((e) => e.created && e.id !== rope), 80);
    await until("the article doesn't have the picture in the request", async () => (await asDev("GET", `entries/${rope}?locale=en&changeset=${sentIn}`)).fields.hero != null, 80);
    const picture = (await inIt(sentIn)).find((e) => e.id !== rope).id;
    await saved(i);
    await waiting.getByTestId("approval-take-back").click();
    const back = i.getByTestId("take-back");
    const go = back.getByTestId("take-back-confirm");
    await go.and(i.locator(":enabled")).waitFor({ timeout: 15_000 }).catch(async () => fail(`a picture uploaded after asking stops taking it back: ${await back.innerText()}`));
    if (!(await back.getByRole("checkbox").first().isChecked())) fail("the article's own picture isn't ticked");
    await check(i, ingrid.errors, "taking back an article with its picture", { strict: true });
    await shoot(i, "take-back-picture-en-light-desktop");
    await a.goto(`${host}/admin/changesets/${sentIn}`);
    await approve(a, sentIn);
    await go.click();
    await seen(back.getByTestId("take-back-changed").filter({ hasText: "This request was approved." }), "the dialog doesn't say that it was approved meanwhile");
    if ((await inIt(sentIn)).length !== 2) fail("something moved before she read that it was approved");
    await check(i, ingrid.errors, "taking back what was approved meanwhile", { strict: true });
    await shoot(i, "take-back-approved-en-light-desktop");
    await i.setViewportSize({ width: 390, height: 800 });
    await noSidewaysScroll(i, "taking back at 390 px");
    await shoot(i, "take-back-approved-en-light-phone");
    await i.setViewportSize({ width: 1440, height: 900 });
    await go.and(i.locator(":enabled")).click({ timeout: 15_000 });
    await seen(i.getByTestId("toast").filter({ hasText: "Splicing rope moved back to the draft." }), "nothing says that it was taken back");
    if ((await asDev("GET", `changesets/${sentIn}`)).state !== "abandoned") fail("the empty request is still there");
    if ((await asDev("GET", `entries/${rope}?locale=en`)).fields.hero == null) fail("the article lost its picture on the way");
    await asDev("GET", `entries/${picture}`);
    if (new URL(i.url()).searchParams.has("changeset")) fail(`she isn't in the shared draft: ${i.url()}`);

    // Two articles in one request, the second with a picture: it stays with the second. Someone edits hers meanwhile.
    const two = (await asDev("POST", "changesets", { title: "Two about rope" })).id;
    const other = (await asDev("POST", "entries", { type: "article", site: "main", locale: "en", changeset: two, fields: { slug: "coiling-rope", heading: "Coiling rope", summary: "So that it runs.", publishedOn: "2026-12-01" } })).entry.id;
    await asDev("POST", `changesets/${two}/entries`, { entry: rope, move: true });
    await asDev("POST", `changesets/${two}/entries`, { entry: picture, move: true });
    await asDev("PATCH", `entries/${rope}`, { changeset: two, locale: "en", set: { hero: null } });
    await asDev("PATCH", `entries/${other}`, { changeset: two, locale: "en", set: { hero: picture } });
    if (!(await inIt(two)).some((e) => e.id === picture)) fail("the picture isn't in the request of two");
    await i.goto(`${host}/admin/entries/${rope}?locale=en&mode=browse&changeset=${two}`);
    await i.getByTestId("editor-publish").and(i.locator(":enabled")).click({ timeout: 15_000 });
    await i.getByTestId("request-review-confirm").and(i.locator(":enabled")).click({ timeout: 15_000 });
    await waiting.getByTestId("approval-take-back").click();
    await go.and(i.locator(":enabled")).waitFor({ timeout: 15_000 }).catch(async () => fail(`taking back one of two is stopped: ${await back.innerText()}`));
    if ((await back.getByRole("checkbox").count()) !== 2) fail(`the other article and its picture aren't there to tick: ${await back.innerText()}`);
    for (const box of await back.getByRole("checkbox").all()) if (await box.isChecked()) fail("what only the other article uses is ticked");
    await asDev("PATCH", `entries/${rope}`, { changeset: two, locale: "en", set: { summary: "Two ropes made one, for good." } });
    await go.click();
    await seen(back.getByTestId("take-back-changed").filter({ hasText: "Edited in request: Splicing rope." }), "the dialog doesn't say that the article was edited meanwhile");
    await go.and(i.locator(":enabled")).click({ timeout: 15_000 });
    await seen(i.getByTestId("toast").filter({ hasText: "Splicing rope moved back to the draft." }), "nothing says that one of two was taken back");
    const rest = await asDev("GET", `changesets/${two}`);
    if (rest.entries.some((e) => e.id === rope) || !rest.entries.some((e) => e.id === other) || rest.state !== "in_review") fail(`the rest doesn't go on waiting: ${JSON.stringify([rest.state, rest.entries.map((e) => e.title)])}`);
    if ((await asDev("GET", `entries/${rope}?locale=en`)).fields.summary !== "Two ropes made one, for good.") fail("the last edit didn't go along");
    ok("a picture uploaded after asking goes back with its article; an approval with a passkey and a colleague's edit meanwhile are told before anything moves; what another article uses stays");
  }

  // 6. Anna approves and publishes: the way to the page on the site, there and in the entry's menu.
  await a.setViewportSize({ width: 1440, height: 900 });
  await a.goto(`${host}/admin/changesets/${changeset}`);
  // Edited while she has it open: Approve is off, and its dialog says why and how to go on.
  await a.getByTestId("compare").waitFor({ timeout: 20_000 });
  await quiet(a);
  await asDev("PATCH", `entries/${article}`, { changeset, locale: "en", set: { summary: "The first is for the tent, the second for the boat, the third for show." } });
  await until("the review never says that it was edited meanwhile", async () => {
    await a.evaluate(() => window.dispatchEvent(new Event("visibilitychange")));
    return (await a.getByText("Updated while you were viewing").count()) > 0;
  }, 120);
  await reviewAct(a, "compare-approve");
  const reviewed = a.getByTestId("approve-reviewed");
  await seen(reviewed, "the Approve dialog has no way to unlock Approve");
  await check(a, anna.errors, "Approve while it is off", { strict: true });
  await shoot(a, "approve-off-en-light-desktop");
  await reviewed.click();
  await until("Approve stayed off after she said that she has looked", async () => (await a.getByTestId("compare-approve-submit").isEnabled()));
  await a.keyboard.press("Escape");
  ok("Approve, off because of an edit meanwhile, says why in its dialog and is unlocked there");
  await approve(a, changeset);
  await reviewAct(a, "manage-publish");
  await a.getByTestId("publish-changeset").getByTestId("publish-confirm").click({ timeout: 15_000 });
  await waitState(changeset, "published", "after publishing");
  const live = a.getByTestId("review-on-site");
  await seen(live, "the published changeset has no link to the site");
  const address = await live.getAttribute("href");
  if (!/^https?:\/\/.+five-knots/.test(address ?? "") || (await live.getAttribute("target")) !== "_blank") fail(`"See it on the site" goes to ${address}`);
  await check(a, anna.errors, "published, with the way to the site", { strict: true });
  await shoot(a, "published-en-light-desktop");
  await i.goto(`${host}/admin/entries/${article}?locale=en`);
  await seen(i.getByTestId("editor-more"), "the published article doesn't open");
  await i.getByTestId("editor-more").click();
  const inMenu = i.getByRole("menuitem", { name: "View live" });
  await seen(inMenu, "the live article's menu has no way to the site");
  if ((await inMenu.getAttribute("href")) !== address) fail(`the menu goes to ${await inMenu.getAttribute("href")}, not ${address}`);
  await shoot(i, "live-menu-en-light-desktop");
  await i.keyboard.press("Escape");
  ok("published work links to its page on the site, after publishing and in its menu");

  // 7. A page Anna schedules: she is back in the shared draft, told so with a link, and what she writes next is saved.
  const root = (await asDev("GET", "entries?type=landingPage&site=main&limit=50")).items.find((e) => e.url === "/").id;
  const tours = (await asDev("POST", "entries", { type: "landingPage", site: "main", locale: "en", parent: root, fields: { slug: "winter-tours", heading: "Winter tours", summary: "On skis from January." } })).entry.id;
  await asDev("POST", `entries/${tours}/publish`, {});
  await asDev("PATCH", `entries/${tours}`, { target: "shared", locale: "en", set: { summary: "On skis from February." } });
  await a.goto(`${host}/admin/entries/${tours}?locale=en&mode=edit`);
  await a.getByTestId("editor-publish").click();
  const publishing = a.getByTestId("publish-entry");
  await publishing.getByTestId("publish-schedule").click({ timeout: 15_000 });
  await publishing.getByTestId("schedule-date").fill("2030-12-02");
  await publishing.getByTestId("schedule-time").fill("09:00");
  await publishing.getByTestId("publish-schedule-confirm").and(a.locator(":enabled")).click({ timeout: 15_000 });
  await publishing.waitFor({ state: "detached", timeout: 20_000 }).catch(async () => fail(`scheduling stopped: ${await publishing.innerText()}`));
  await seen(a.getByTestId("toast").filter({ hasText: /draft/ }), "nothing says where the next edits go");
  if ((await a.getByTestId("toast").getByRole("button", { name: "Open request" }).count()) !== 1) fail("the line has no way to the scheduled changeset");
  await until("the message about scheduling covers what the page says of its changes", async () => {
    const [toast, note] = await Promise.all([a.getByTestId("toast").boundingBox(), a.getByTestId("sent-note").boundingBox()]);
    return toast !== null && note !== null && toast.y + toast.height <= note.y;
  });
  await check(a, anna.errors, "scheduled, back in the shared draft", { strict: true });
  await shoot(a, "scheduled-en-light-desktop");
  await seen(a.getByTestId("sent-note").filter({ hasText: /Changes to Winter tours publish .*2030/ }), "the page doesn't say when its changes go live");
  await a.reload();
  await seen(a.getByTestId("sent-note").filter({ hasText: /Changes to Winter tours publish .*2030/ }), "opened again, the page doesn't say when its changes go live");
  if (/Nothing to publish/.test(await a.getByTestId("editor-nothing").innerText())) fail("a page with scheduled changes says that there is nothing to publish");
  await a.waitForTimeout(500);
  await check(a, anna.errors, "a page with scheduled changes", { strict: true });
  await shoot(a, "scheduled-opened-again-en-light-desktop");
  // Its changeset's bar has room for when it goes live, and for where edits go, down to where the bar folds.
  const planned = (await asDev("GET", `entries/${tours}/drafts`)).items.map((d) => d.changeset).find((c) => c?.state === "scheduled").id;
  await a.goto(`${host}/admin/changesets/${planned}`);
  await seen(a.getByTestId("review-says").filter({ visible: true }), "the scheduled changeset doesn't say when it goes live");
  await seen(a.getByTestId("compare-steps").or(a.getByTestId("bar").getByRole("radiogroup")).or(a.getByTestId("bar").locator(".review-bar")).first(), "the review's steps aren't in the bar");
  for (const width of [1920, 1600, 1440, 1410, 1280, 1140, 1024, 900]) {
    await a.setViewportSize({ width, height: 900 });
    await a.waitForTimeout(250);
    const wrong = await a.evaluate(() => {
      const bar = document.querySelector('[data-testid="bar"]');
      const shown = [...bar.querySelectorAll(".bar-panel, .crumb-current, .review-bar > *, .working-button, .review-says, .bar-action > button, .bar-action > .button")].map((el) => ({ name: el.className, box: el.getBoundingClientRect(), cut: [el, ...el.querySelectorAll("*")].some((x) => getComputedStyle(x).textOverflow === "ellipsis" && x.scrollWidth > x.clientWidth) })).filter(({ box }) => box.width > 1);
      const out = [];
      if (bar.scrollWidth > bar.clientWidth) out.push(`it is ${bar.scrollWidth} px in ${bar.clientWidth}`);
      for (const { name, box, cut } of shown) {
        if (box.right > innerWidth + 1) out.push(`${name} ends at ${box.right}`);
        // A short name (Draft) may make it narrower, as long as all of it shows.
        if (/working-button/.test(name) && box.width < 90 && cut) out.push(`the switch is ${box.width} px`);
      }
      for (const [n, x] of shown.entries()) for (const y of shown.slice(n + 1)) if (x.box.left < y.box.right - 1 && y.box.left < x.box.right - 1 && x.box.top < y.box.bottom - 1 && y.box.top < x.box.bottom - 1) out.push(`${x.name} is over ${y.name}`);
      return { size: bar.dataset.size, out };
    });
    if (width === 1440 || width === 1140 || width === 1024) await shoot(a, `scheduled-changeset-${width}-en-light`);
    if (wrong.out.length > 0) fail(`the scheduled changeset's bar (${wrong.size}) at ${width} px: ${wrong.out.join("; ")}`);
  }
  await a.setViewportSize({ width: 1440, height: 900 });
  await a.goto(`${host}/admin/entries/${tours}?locale=en&mode=edit`);
  await openDrawer(a);
  await a.locator('[data-path="summary"] :is(input, textarea)').first().fill("On skis from February, with a guide.");
  await until("what Anna wrote after scheduling isn't in the shared draft", async () => (await asDev("GET", `entries/${tours}?locale=en`)).fields.summary === "On skis from February, with a guide.");
  ok("after scheduling, the next edit is saved in the shared draft, and a line says so with the way to the changeset");
  await Promise.all([ingrid.context.close(), anna.context.close()]);
  return written;
}

/**
 * Comments on content (docs/spec/15-comments.md), in the sample site's own overlay: words selected on the page and commented on, the
 * thread answered, the comment marked fixed in a changeset through the API and seen so without a reload, and resolved when that is
 * published. The list and its walk, the keys, a double-click's two offers, a picture, and the sheet on a phone in Norwegian and dark.
 */
export async function commentsFlow({ browser, host, storageState, out, dev }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open, check, shoot, until } = flowKit({ browser, host, out, asDev, written });
  const serving = "Serve it with good bread and butter.";
  const article = (
    await asDev("POST", "entries", {
      type: "article",
      site: "main",
      locale: "en",
      fields: { slug: `soup-${randomUUID().slice(0, 8)}`, heading: "A soup for cold days", summary: "An hour on the stove, and dinner is ready.", publishedOn: "2026-12-14", kind: "guide", body: md(`Chop the onions and let them soften in butter.\n\n${serving}`), sections: [{ type: "hero", fields: { headline: "More soups", callToAction: { kind: "external", href: "https://example.com/soups" } } }] },
    })
  ).entry.id;
  await asDev("POST", `entries/${article}/publish`, {});
  const listed = async (query = {}) => (await asDev("POST", "comments/list", { entries: [article], ...query })).items;

  const start = async (options) => {
    const a = await open({ storageState, ...options });
    await a.page.goto(`${host}/admin/entries/${article}?locale=${options.locale ?? "en"}&mode=browse`);
    await a.page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(() => fail("the page on the stage didn't load"));
    const site = a.page.frameLocator('[data-testid="preview-frame"]');
    await site.locator("html[data-aronia-overlay]").waitFor({ state: "attached", timeout: 15_000 }).catch(() => fail("the page has no overlay"));
    return { ...a, site, thread: a.page.getByTestId("comment-thread"), popover: a.page.getByTestId("comment-popover"), marker: site.locator("#aronia-comments .marker") };
  };
  const shown = (locator, what) => locator.waitFor({ timeout: 10_000 }).catch(() => fail(what));
  const gone = (locator, what) => locator.waitFor({ state: "detached", timeout: 10_000 }).catch(() => fail(what));

  // 1. Words chosen with the mouse, commented on, and answered.
  const a = await start({ viewport: { width: 1360, height: 820 } });
  const words = a.site.locator("p", { hasText: serving });
  await words.scrollIntoViewIfNeeded();
  const line = (await words.boundingBox()) ?? fail("the text to comment on isn't on the page");
  await words.dragTo(words, { sourcePosition: { x: 3, y: Math.min(12, line.height / 2) }, targetPosition: { x: 160, y: Math.min(12, line.height / 2) } });
  const here = a.page.getByTestId("comment-here");
  await shown(here, "selecting words on the page offered no Comment");
  await shoot(a.page, "selected-en-light-desktop");
  await here.click();
  await until("the composer didn't take the focus", () => a.page.evaluate(() => document.activeElement?.getAttribute("data-testid") === "comment-new"));
  await a.page.keyboard.type("Which bread goes with it?");
  await check(a.page, a.errors, "a new comment (en, light, desktop)");
  await shoot(a.page, "composer-en-light-desktop");
  await a.page.keyboard.press("Control+Enter");
  await shown(a.thread, "the comment wasn't written");
  const [comment] = await listed();
  const { path, quote } = comment?.anchor ?? fail("the API lists no comment on the article");
  if (path !== "body" || !quote || !serving.includes(quote)) fail(`the comment is on ${path} at "${quote}", not on words of the article's text`);
  await shown(a.marker, "the page shows no marker for the comment");
  await a.page.getByTestId("comment-reply").fill("A sourdough. I'll write that.");
  await a.page.getByTestId("comment-reply-send").click();
  await until("the answer isn't in the comment", async () => (await listed())[0]?.replies?.length === 1);
  await shown(a.thread.getByText("A sourdough. I'll write that."), "the answer isn't in the thread");
  await check(a.page, a.errors, "a comment's thread (en, light, desktop)");
  await shoot(a.page, "thread-en-light-desktop");
  await a.page.keyboard.press("Escape");
  await gone(a.popover, "Escape left the thread open");
  // Under the site's own policy the browser tints the words, and the marker stands beside them in a page that zooms or moves its body.
  for (const [said, zoom, position, margin] of [["as it is", "", "", ""], ["with html{zoom:1.25}", "1.25", "", ""], ["with a positioned body", "", "relative", "24px"], ["with both", "1.25", "relative", "24px"]]) {
    await a.site.locator("html").evaluate((html, [zoom, position, margin]) => {
      html.style.zoom = zoom;
      html.ownerDocument.body.style.position = position;
      html.ownerDocument.body.style.margin = margin;
    }, [zoom, position, margin]);
    await a.site.locator("p", { hasText: serving }).scrollIntoViewIfNeeded();
    let off = [];
    await until(`the marks are off their words ${said}`, async () => {
      off = await a.site.locator("html").evaluate((html) => {
        const view = html.ownerDocument.defaultView;
        const words = [...view.CSS.highlights].filter(([name]) => name.startsWith("aronia-comment")).flatMap(([, tint]) => [...tint]).map((range) => range.getClientRects()[0]);
        const marker = html.ownerDocument.querySelector("#aronia-comments").shadowRoot.querySelector(".marker:not([hidden])")?.getBoundingClientRect();
        if (words.length !== 1 || marker === undefined) return [words.length, marker === undefined];
        return [Math.abs(marker.top + marker.height / 2 - (words[0].top + words[0].height / 2))];
      });
      return off.length === 1 && off[0] <= 2;
    }).catch((error) => fail(`${error.message} (${off.join(", ")})`));
    console.log(`  marks ${said}: ${off[0].toFixed(2)} px off`);
  }
  await a.site.locator("html").evaluate((html) => {
    html.style.zoom = "";
    html.ownerDocument.body.style.position = html.ownerDocument.body.style.margin = "";
  });
  await check(a.page, a.errors, "the highlighted words under the site's policy");
  // The site's elements are what they were without the marks, and React found them as the server rendered them.
  const rendered = () => a.site.locator("body").evaluate((body) => {
    const copy = body.cloneNode(true);
    for (const own of copy.querySelectorAll("[data-aronia-ui]")) own.remove();
    return copy.innerHTML;
  });
  const marked = await rendered();
  const marks = (on) => a.page.getByTestId("comments-tab").getByRole("checkbox", { name: "Show comments on the page" }).setChecked(on, { force: true });
  await a.page.getByTestId("comments-button").click();
  await marks(false);
  await gone(a.marker, "the marker stayed when the marks were hidden");
  if ((await rendered()) !== marked) fail("the marks changed the site's own elements");
  await marks(true);
  await shown(a.marker, "the marker didn't come back with the marks");
  await a.page.getByTestId("comments-button").click();
  const hydration = a.errors.filter((e) => /hydrat|React error #(418|421|423|425)/i.test(e));
  if (hydration.length > 0) fail(`the page with marks wasn't hydrated as rendered: ${hydration[0]}`);
  ok("words selected on the page were commented on and answered, and the page marks them without a change to its elements");

  // 2. What isn't text: a link's label is quoted too, and nobody says that it has changed. Dragging a link moves the link, so its
  // words are selected the way the browser's own Select all would, and the keys open the composer from inside the page.
  const button = a.site.locator("a.button", { hasText: "example.com/soups" });
  await button.scrollIntoViewIfNeeded();
  await button.evaluate((link) => {
    link.focus();
    link.ownerDocument.getSelection().selectAllChildren(link);
  });
  await shown(here, "selecting a link's label offered no Comment");
  await a.page.keyboard.press("Control+Alt+KeyM");
  await until("the keys didn't open the composer from the page", () => a.page.evaluate(() => document.activeElement?.getAttribute("data-testid") === "comment-new"));
  await a.page.keyboard.type("Does this page exist yet?");
  await a.page.keyboard.press("Control+Enter");
  await shown(a.thread.getByText("Does this page exist yet?"), "the comment on a link wasn't taken");
  const linked = (await listed()).find((c) => c.body === "Does this page exist yet?") ?? fail("the API doesn't list the comment on a link");
  if (!/^sections\[.+\]\.callToAction$/.test(linked.anchor.path ?? "") || linked.anchor.quote !== "https://example.com/soups" || linked.textChanged !== null)
    fail(`the comment on a link is ${JSON.stringify(linked.anchor)}, textChanged ${linked.textChanged}`);
  if (await a.page.getByTestId("comment-text-changed").count()) fail("the thread says that a link's label has changed, which nobody compared");

  // A session that ends while somebody writes: they sign in again, and find what they wrote.
  await a.page.getByTestId("comment-reply").fill("It does, since Monday");
  const replies = "**/api/authoring/v1/comments/*/replies";
  const cookies = await a.context.cookies();
  await a.context.clearCookies();
  await a.page.route(replies, (route) => route.fulfill({ status: 401, contentType: "application/json", body: "{}" }));
  const signIn = a.page.waitForURL(/\/oauth\/signin/, { timeout: 15_000 }).catch(() => fail(`an ended session didn't lead to the sign-in page, but to ${a.page.url()}`));
  await a.page.getByTestId("comment-reply-send").click();
  await signIn;
  await a.page.unroute(replies);
  await a.context.addCookies(cookies);
  await a.page.goto(`${host}/admin/entries/${article}?locale=en&mode=browse`);
  await a.page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(() => fail("the page didn't load after signing in"));
  await a.page.getByTestId("comments-button").click();
  const row = (id) => a.page.locator(`[data-testid="comment-row"][data-comment="${id}"]`);
  await row(linked.id).getByRole("button").click();
  await shown(a.thread, "the row didn't open its thread");
  if ((await a.page.getByTestId("comment-reply").inputValue()) !== "It does, since Monday") fail("what was being written is gone after signing in again");

  // Somebody else deletes the comment meanwhile: the thread says so and keeps the answer.
  await asDev("POST", `comments/${linked.id}/delete`, {});
  await shown(a.page.getByTestId("comment-gone"), "the thread doesn't say that its comment was deleted");
  await until("the focus was lost with the comment", () => a.page.evaluate(() => document.activeElement?.closest('[data-testid="comment-popover"]') !== null));
  await check(a.page, a.errors, "a thread whose comment was deleted (en, light, desktop)");
  await shoot(a.page, "deleted-en-light-desktop");
  await a.page.getByTestId("comment-close").click();
  await a.page.getByTestId("comments-button").click();
  ok("a link's label takes a comment, and a half-written answer outlives a session that ends and a comment that is deleted");

  // 3. The marker opens the thread; a double-click offers both ways to change a word; the keys comment on the whole page.
  await a.marker.first().click();
  await shown(a.thread, "the marker didn't open the thread");
  await until("the thread didn't take the focus", () => a.page.evaluate(() => document.activeElement?.closest('[data-testid="comment-popover"]') !== null));
  await a.page.getByTestId("comment-close").click();
  await gone(a.popover, "Close left the thread open");
  await a.site.locator("h1").first().dblclick();
  await shown(a.page.getByTestId("edit-here"), "a double-click offered no Edit this");
  await shown(a.page.getByTestId("edit-here-comment"), "a double-click offered no Comment beside Edit this");
  await shoot(a.page, "double-click-en-light-desktop");
  await a.page.keyboard.press("Escape");
  // Nothing selected any more: the keys are then about the whole page.
  await words.click({ position: { x: line.width - 4, y: line.height / 2 } });
  await until("a press beside the words left them selected", () => a.page.getByTestId("comment-here").count().then((n) => n === 0));
  await a.page.getByTestId("comments-button").focus();
  await a.page.keyboard.press("Control+Alt+KeyM");
  await shown(a.page.getByTestId("comment-composer"), "the keys started no comment");
  await a.page.keyboard.type("Add a photo of the pot.");
  await a.page.getByTestId("comment-send").click();
  await until("the comment on the whole page wasn't written", async () => (await listed()).some((c) => c.anchor.path === null));
  await a.page.getByTestId("comment-close").click();
  ok("the marker, a double-click and the keys each lead to a comment");

  // 4. Fixed in a changeset by the API: the page and the list say so without a reload.
  const changeset = (await asDev("POST", "changesets", { title: "Comment fixes" })).id;
  await asDev("PATCH", `entries/${article}`, { locale: "en", changeset, set: { body: md("Chop the onions and let them soften in butter.\n\nServe it with sourdough and butter.") } });
  await asDev("POST", `comments/${comment.id}/fixed`, { changeset, reply: "Named the bread." });
  await shown(a.site.locator("#aronia-comments .marker.fixed"), "the page never showed that the comment is fixed");
  await a.page.getByTestId("comments-button").click();
  await shown(row(comment.id).getByText("Fixed in Comment fixes"), "the list doesn't say which request the comment is fixed in");
  if (await row(comment.id).getByRole("checkbox").isChecked()) fail("a comment already fixed is ticked for an agent");
  // At 200% text a tab's number stays off the next tab, and nothing in the list runs out of the panel.
  const textAt = (size) => a.page.evaluate((size) => new Promise((resolve) => (document.documentElement.style.setProperty("font-size", size, "important"), requestAnimationFrame(() => requestAnimationFrame(resolve)))), size);
  await textAt("200%");
  await shoot(a.page, "text-200-en-light-desktop");
  const crowded = await a.page.evaluate(() => {
    const panel = document.getElementById("panel").getBoundingClientRect();
    return [
      ...[...document.querySelectorAll('#panel .panel-tabs [role="tab"]')].filter((tab) => (tab.querySelector(".tab-number")?.getBoundingClientRect().right ?? 0) > tab.getBoundingClientRect().right + 2).map((tab) => `${tab.id}'s number is over the next tab`),
      ...[...document.querySelectorAll('[data-testid="comments-tab"] :is(button, h2, label, p)')].filter((el) => el.scrollWidth > el.clientWidth + 1 || el.getBoundingClientRect().right > panel.right + 1).map((el) => `"${el.textContent}" runs out of the panel`),
    ];
  });
  if (crowded.length > 0) fail(`at 200% text ${crowded.join(", ")}`);
  await textAt("");
  await row(comment.id).getByRole("button").click();
  await shown(a.page.getByTestId("comment-fixed"), "the thread doesn't say that the comment is fixed");
  await check(a.page, a.errors, "the Comments tab and a fixed comment (en, light, desktop)");
  await shoot(a.page, "fixed-en-light-desktop");
  await a.page.getByTestId("comment-close").click();
  ok("marked fixed in a changeset by the API, the comment says so on the page, in the list and in its thread");

  // 5. Published: resolved, and off the page and the list.
  await asDev("POST", `changesets/${changeset}/publish`, {});
  const [after] = await listed({ state: "all" }).then((all) => all.filter((c) => c.id === comment.id));
  if (after?.state !== "resolved") fail(`after publishing the comment is ${after?.state}, not resolved`);
  await gone(row(comment.id), "the list still has the comment that publishing resolved");
  await gone(a.site.locator("#aronia-comments .marker.fixed"), "the page still marks the comment that publishing resolved");
  await shoot(a.page, "resolved-en-light-desktop");
  await a.context.close();
  ok("publishing the changeset resolved the comment, and it left the page and the list");

  // 6. On a phone, in Norwegian and dark: the list, then the thread as a sheet over the bar.
  await asDev("POST", "comments", { entry: article, locale: "en", path: "summary", quote: "An hour on the stove", body: "Is it an hour with a lid on?" });
  const p = await start({ viewport: { width: 390, height: 844 }, touch: true, lang: "nb", theme: "dark" });
  await p.page.getByTestId("panel-toggle").tap();
  await p.page.getByTestId("panel-tab-comments").tap();
  const phoneRow = p.page.getByTestId("comment-row").filter({ hasText: "with a lid on" });
  await shown(phoneRow, "the phone's list doesn't have the comment");
  await check(p.page, p.errors, "the Comments tab (nb, dark, phone)");
  await shoot(p.page, "list-nb-dark-phone");
  await phoneRow.getByRole("button").tap();
  await shown(p.thread, "the row didn't open the thread on a phone");
  const sheet = (await p.popover.boundingBox()) ?? fail("the thread isn't shown on a phone");
  if (sheet.x !== 0 || Math.round(sheet.width) !== 390) fail(`on a phone the thread is ${JSON.stringify(sheet)}, not a sheet across it`);
  for (const button of await p.popover.getByRole("button").all()) {
    const box = await button.boundingBox();
    if (box && (box.width < 43.5 || box.height < 43.5)) fail(`on a phone "${(await button.getAttribute("aria-label")) ?? (await button.innerText())}" is ${box.width} by ${box.height} px`);
  }
  await check(p.page, p.errors, "a comment's thread (nb, dark, phone)");
  await shoot(p.page, "thread-nb-dark-phone");
  await p.page.getByTestId("comment-resolve").tap();
  await until("resolving on the phone didn't reach the host", async () => !(await listed()).some((c) => c.body.includes("with a lid on")));
  await p.context.close();
  ok("on a phone the list opens the thread as a sheet, and a person resolves it there");
  return written;
}

/**
 * Writing with real mouse and keys (`stage`):
 * words chosen with the mouse are what the link picker links, and what is typed in the picker stays out of the text;
 * Bold on chosen words and with nothing chosen; a link that stays on its words through edits and undo; a paragraph split
 * in a draft and undone; four paragraphs pasted as plain text and as HTML; where a link leads, changed and removed, and
 * the caret back after every way of closing the picker. On a desktop with a mouse and at 390 × 844 with touch, then the
 * picker in Norwegian and dark on both. Yesterday's page opened from Today in a new session, and approval asked for from
 * the page. Axe and the CSP on each. Screenshots in artifacts/admin-shots/stage/.
 */
export async function stageFlow({ browser, host, storageState, out, dev }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open: openWith, check, shoot, until } = flowKit({ browser, host, out, asDev, written });
  const want = (holds, what) => {
    if (!holds) fail(what);
  };
  const link = (await asDev("GET", "entries?type=landingPage&limit=50")).items.find((e) => e.title === "Opening hours") ?? fail("no page Opening hours");
  const SERVE = "Serve it with good bread and butter.";
  const article = async (body) =>
    (await asDev("POST", "entries", { type: "article", site: "main", locale: "en", fields: { slug: `stage-${randomUUID().slice(0, 8)}`, heading: "A soup for cold days", body: md(body) } })).entry.id;
  const stored = async (id) => (await asDev("GET", `entries/${id}?locale=en`)).fields.body?.content ?? [];
  /** A block's runs as the editor shows them: each text with whether it is bold and where it links to. */
  const runs = (page, block) =>
    page.locator('.rt[data-path="body"] .ProseMirror').evaluate((root, n) => {
      const el = root.children[n];
      const list = [];
      const walk = document.createTreeWalker(el, NodeFilter.SHOW_TEXT);
      while (walk.nextNode()) {
        const node = walk.currentNode;
        const a = node.parentElement.closest("a");
        const run = { text: node.data, bold: node.parentElement.closest("strong") !== null, link: a === null ? null : (a.getAttribute("data-aronia-ref") ?? a.getAttribute("href")) };
        const last = list.at(-1);
        if (last && last.bold === run.bold && last.link === run.link) last.text += run.text;
        else list.push(run);
      }
      return list;
    }, block);
  const linked = async (page, block) => (await runs(page, block)).filter((r) => r.link !== null);
  const blocks = (page) => page.locator('.rt[data-path="body"] .ProseMirror').evaluate((root) => [...root.children].map((el) => el.textContent));
  const chosen = (page) => page.evaluate(() => getSelection()?.toString() ?? "");
  const inText = (page) => page.evaluate(() => document.activeElement?.matches('.rt[data-path="body"] .ProseMirror') ?? false);
  /** Where some words are drawn: the first and the last character's middle, scrolled to when they are near an edge or out of sight. */
  const at = (page, words) =>
    page.locator('.rt[data-path="body"] .ProseMirror').evaluate((root, text) => {
      const chars = [];
      const walk = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
      while (walk.nextNode()) for (let i = 0; i < walk.currentNode.data.length; i++) chars.push([walk.currentNode, i]);
      const from = chars.map(([n, i]) => n.data[i]).join("").indexOf(text);
      if (from < 0) return null;
      const box = ([node, i]) => {
        const range = document.createRange();
        range.setStart(node, i);
        range.setEnd(node, i + 1);
        return range.getBoundingClientRect();
      };
      const y = box(chars[from]).top;
      // Clear of the strip of tools and the bar.
      if (y < 200 || y > innerHeight - 240) chars[from][0].parentElement.scrollIntoView({ block: "center" });
      const first = box(chars[from]);
      const last = box(chars[from + text.length - 1]);
      return { x1: first.left + 0.5, y1: first.top + first.height / 2, x2: last.right - 0.5, y2: last.top + last.height / 2 };
    }, words);
  /** Chooses words by dragging the mouse over them. */
  const drag = async (page, words) => {
    const p = (await at(page, words)) ?? fail(`"${words}" isn't in the text`);
    await page.mouse.move(p.x1, p.y1);
    await page.mouse.down();
    await page.mouse.move((p.x1 + p.x2) / 2, (p.y1 + p.y2) / 2, { steps: 4 });
    await page.mouse.move(p.x2, p.y2, { steps: 4 });
    await page.mouse.up();
    await page.waitForTimeout(80);
    want((await chosen(page)) === words, `dragging over "${words}" chose "${await chosen(page)}"`);
  };
  /**
   * Chooses words with a finger: a real tap puts the caret there. A browser without a screen takes no word on a long press
   * and draws no handles, so the selection is then made as they make it.
   */
  const press = async (page, words) => {
    const p = (await at(page, words)) ?? fail(`"${words}" isn't in the text`);
    await page.touchscreen.tap(p.x1 + 6, p.y1);
    await page.locator('.rt[data-path="body"] .ProseMirror').evaluate((root, text) => {
      const chars = [];
      const walk = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
      while (walk.nextNode()) for (let i = 0; i < walk.currentNode.data.length; i++) chars.push([walk.currentNode, i]);
      const from = chars.map(([n, i]) => n.data[i]).join("").indexOf(text);
      const [a, ai] = chars[from];
      const [b, bi] = chars[from + text.length - 1];
      getSelection().setBaseAndExtent(a, ai, b, bi + 1);
    }, words);
    await page.waitForTimeout(80);
    want((await chosen(page)) === words, `choosing "${words}" by touch chose "${await chosen(page)}"`);
  };
  const open = async (id, options = {}) => {
    const opened = await openWith({ storageState, ...options });
    await opened.context.addInitScript(onScreenKeyboard);
    await writeMode(opened.context);
    await opened.page.goto(`${host}/admin/entries/${id}?locale=en&mode=edit`);
    await opened.page.locator('.rt[data-path="body"] .ProseMirror').waitFor({ timeout: 20_000 });
    await opened.page.waitForTimeout(400);
    return opened;
  };
  const picker = (page) => page.getByTestId("link-picker");
  const tool = (page, name) => page.getByTestId("text-tools").getByRole("toolbar").getByRole("button", { name, exact: true });

  for (const touch of [false, true]) {
    const where = touch ? "phone, touch" : "desktop";
    const name = touch ? "phone" : "desktop";
    const choose = touch ? press : drag;
    const hit = (locator) => (touch ? locator.tap() : locator.click());
    const id = await article(`Soup keeps well.\n\n${SERVE}\n\nIt freezes too.`);
    const { context, page, errors } = await open(id, touch ? { device: "phone" } : { viewport: { width: 1440, height: 900 } });
    const pickPage = async () => {
      await page.keyboard.type("opening");
      await hit(picker(page).getByRole("option", { name: /Opening hours/ }).first());
      await picker(page).waitFor({ state: "detached", timeout: 5_000 }).catch(() => fail(`${where}: choosing a page left the picker open`));
    };
    /** The picker is drawn, and nothing lies over it. */
    const onTop = async () => {
      await picker(page).waitFor({ timeout: 10_000 }).catch(() => fail(`${where}: Link didn't open the picker`));
      await until(`${where}: something lies over the picker`, () =>
        picker(page).evaluate((el) => {
          const b = el.getBoundingClientRect();
          const inside = b.left >= 0 && b.right <= innerWidth + 1 && b.top >= 0 && b.bottom <= innerHeight + 1;
          return inside && [[b.left + 20, b.top + 8], [b.right - 20, b.top + 8], [b.left + b.width / 2, b.bottom - 8]].every(([x, y]) => el.contains(document.elementFromPoint(x, y)));
        }));
      if (touch) want(await picker(page).evaluate((el) => { const b = el.getBoundingClientRect(); return b.left <= 0 && b.right >= innerWidth - 1 && Math.abs(b.bottom - innerHeight) <= 1; }), "the picker on a phone isn't a sheet from the bottom");
      if (touch) {
        const seen = () =>
          page.evaluate(() => {
            const words = document.querySelector(".rt-chosen")?.getBoundingClientRect();
            return { top: words?.top, bottom: words?.bottom, sheet: document.querySelector(".link-picker-place")?.getBoundingClientRect().top, scrolled: scrollY, room: document.documentElement.scrollHeight - innerHeight - scrollY };
          });
        await until(async () => `${where}: the sheet hides the words it links: ${JSON.stringify(await seen())}`, async () => {
          const at = await seen();
          return at.top >= 88 && at.bottom <= at.sheet;
        });
      }
    };

    // 1. Words chosen, Link, typing, a page: those words are the link and nothing was typed into the text.
    await choose(page, "good bread");
    await hit(tool(page, "Link"));
    await onTop();
    want(((await picker(page).getByRole("heading").textContent()) ?? "").includes("good bread"), `${where}: the picker's heading doesn't say which words it links`);
    want((await page.locator(".rt-chosen").allTextContents()).join("") === "good bread", `${where}: the chosen words aren't marked while the picker is open`);
    want(await picker(page).getByRole("combobox").evaluate((el) => el === document.activeElement), `${where}: the picker's box doesn't have the focus`);
    await check(page, errors, `the link picker (en, light, ${where})`, { strict: true });
    await shoot(page, `picker-en-light-${name}`);
    await pickPage();
    want((await blocks(page))[1] === SERVE, `${where}: the text became ${JSON.stringify((await blocks(page))[1])}`);
    want(JSON.stringify(await linked(page, 1)) === JSON.stringify([{ text: "good bread", bold: false, link: link.id }]), `${where}: the links are ${JSON.stringify(await linked(page, 1))}`);
    await until(async () => `${where}: after the picker the focus isn't in the text with the words still chosen ("${await chosen(page)}")`, async () => (await inText(page)) && (await chosen(page)) === "good bread");
    want((await tool(page, "Link").getAttribute("aria-pressed")) === "true", `${where}: Link isn't pressed with the caret in a link`);
    ok(`${where}: the chosen words, and only those, became the link; what was typed stayed in the picker`);

    // 2. Bold on chosen words; and with nothing chosen, for what is typed next.
    await choose(page, "butter");
    await hit(tool(page, "Bold"));
    await page.waitForTimeout(80);
    want((await runs(page, 1)).some((r) => r.bold && r.text === "butter") && (await chosen(page)) === "butter" && (await inText(page)), `${where}: Bold on "butter": ${JSON.stringify(await runs(page, 1))}, chosen "${await chosen(page)}"`);
    want((await tool(page, "Bold").getAttribute("aria-pressed")) === "true", `${where}: Bold isn't pressed on bold words`);
    const end = await at(page, "too.");
    if (touch) await page.touchscreen.tap(end.x2 + 20, end.y2);
    else await page.mouse.click(end.x2 + 20, end.y2);
    await page.keyboard.press("End");
    await page.keyboard.type(" Then ");
    await hit(tool(page, "Bold"));
    want((await tool(page, "Bold").getAttribute("aria-pressed")) === "true", `${where}: Bold isn't pressed after it was turned on with nothing chosen`);
    await page.keyboard.type("salt it");
    await hit(tool(page, "Bold"));
    await page.keyboard.type(" well");
    want(JSON.stringify(await runs(page, 2)) === JSON.stringify([{ text: "It freezes too. Then ", bold: false, link: null }, { text: "salt it", bold: true, link: null }, { text: " well", bold: false, link: null }]), `${where}: Bold as you type: ${JSON.stringify(await runs(page, 2))}`);
    ok(`${where}: Bold on chosen words keeps them chosen, and with nothing chosen makes the next words bold`);

    // 3. Words changed before and inside the link, and undone: the link stays on its words.
    await choose(page, "Serve");
    await page.keyboard.type("Enjoy");
    want((await linked(page, 1)).map((r) => r.text).join("|") === "good bread", `${where}: a change before the link moved it: ${JSON.stringify(await linked(page, 1))}`);
    await page.waitForTimeout(700);
    await choose(page, "ood brea");
    await page.keyboard.type("reen toas");
    want((await linked(page, 1)).map((r) => r.text).join("|") === "green toasd", `${where}: a change inside the link: ${JSON.stringify(await runs(page, 1))}`);
    await page.keyboard.press("Control+z");
    want((await linked(page, 1)).map((r) => r.text).join("|") === "good bread", `${where}: undo inside the link: ${JSON.stringify(await runs(page, 1))}`);
    await page.keyboard.press("Control+z");
    want((await linked(page, 1)).map((r) => r.text).join("|") === "good bread" && (await blocks(page))[1] === SERVE, `${where}: undo before the link: ${JSON.stringify(await runs(page, 1))}`);
    ok(`${where}: the link stayed on its words through changes before and inside it, and undo`);

    // 4. Enter in the middle of a paragraph of a draft, and undo.
    const middle = await at(page, "keeps");
    if (touch) await page.touchscreen.tap(middle.x1, middle.y1);
    else await page.mouse.click(middle.x1, middle.y1);
    await page.keyboard.press("Home");
    for (let i = 0; i < 5; i++) await page.keyboard.press("ArrowRight");
    await page.keyboard.press("Enter");
    want((await blocks(page)).slice(0, 2).join("|") === "Soup |keeps well.", `${where}: Enter made ${JSON.stringify(await blocks(page))}`);
    await until(async () => `${where}: the split was stored as ${JSON.stringify(await stored(id))}`, async () => (await stored(id)).length === 4);
    await page.waitForTimeout(500);
    want((await blocks(page)).slice(0, 2).join("|") === "Soup |keeps well.", `${where}: once saved, the split was ${JSON.stringify(await blocks(page))}`);
    await page.keyboard.press("Control+z");
    want((await blocks(page))[0] === "Soup keeps well." && (await blocks(page)).length === 3, `${where}: undoing the split gave ${JSON.stringify(await blocks(page))}`);
    await until(async () => `${where}: the split undone was stored as ${JSON.stringify(await stored(id))}`, async () => { const now = await stored(id); return now.length === 3 && JSON.stringify(now[0]).includes("Soup keeps well."); });
    ok(`${where}: a paragraph split with Enter kept both halves, saved too, and Undo joined it`);

    // 5. Four paragraphs pasted, as plain text and as HTML.
    const four = ["One.", "Two.", "Three.", "Four."];
    for (const [kind, data] of [["plain text", { "text/plain": four.join("\n\n") }], ["plain text with single line ends", { "text/plain": four.join("\n") }], ["HTML", { "text/plain": four.join("\n\n"), "text/html": `<meta charset="utf-8">${four.map((t) => `<p class="MsoNormal"><span style="font-size:12pt">${t}</span></p>`).join("")}` }], ["HTML from Google Docs", { "text/plain": four.join("\n\n"), "text/html": `<meta charset="utf-8"><b style="font-weight:normal" id="docs-internal-guid-1">${four.map((t) => `<p dir="ltr"><span style="font-weight:400">${t}</span></p>`).join("")}</b>` }]]) {
      const end = page.locator('.rt[data-path="body"] .ProseMirror > p').last();
      await end.evaluate((el) => el.scrollIntoView({ block: "center" }));
      const last = await end.boundingBox();
      if (touch) await page.touchscreen.tap(last.x + last.width - 4, last.y + last.height / 2);
      else await page.mouse.click(last.x + last.width - 4, last.y + last.height / 2);
      await page.keyboard.press("Control+End");
      await page.keyboard.press("Enter");
      const before = (await blocks(page)).length;
      // The browser's own copy and paste: the copy takes what another program would have put there.
      await page.evaluate((values) => {
        const copy = (event) => {
          event.preventDefault();
          event.stopImmediatePropagation();
          for (const [type, value] of Object.entries(values)) event.clipboardData.setData(type, value);
        };
        window.addEventListener("copy", copy, { capture: true, once: true });
      }, data);
      await page.keyboard.press("Control+c");
      await page.keyboard.press("Control+v");
      const now = await blocks(page);
      want(now.length === before + 3 && now.slice(-4).join("|") === four.join("|"), `${where}: four paragraphs pasted as ${kind} became ${JSON.stringify(now.slice(before - 1))}`);
      want((await runs(page, now.length - 1)).every((r) => !r.bold), `${where}: four plain paragraphs pasted as ${kind} came out bold`);
    }
    ok(`${where}: four paragraphs pasted as plain text and as HTML are four paragraphs`);

    // 6. The caret in a link: where it leads, options kept, the caret back after every way of closing, removing.
    const inside = await at(page, "bread and");
    if (touch) await page.touchscreen.tap(inside.x1 + 12, inside.y1);
    else await page.mouse.click(inside.x1 + 12, inside.y1);
    await page.waitForTimeout(400);
    await hit(tool(page, "Link"));
    await onTop();
    want(/good bread.*Opening hours/.test((await picker(page).getByRole("heading").textContent()) ?? ""), `${where}: the picker doesn't say where the link leads: ${await picker(page).getByRole("heading").textContent()}`);
    want((await page.locator(".rt-chosen").allTextContents()).join("") === "good bread", `${where}: the link isn't marked while the picker is open`);
    await check(page, errors, `the link picker in a link (en, light, ${where})`, { strict: true });
    await shoot(page, `picker-in-a-link-en-light-${name}`);
    const caret = () => page.evaluate(() => { const s = getSelection(); return s.isCollapsed ? `${s.anchorNode?.textContent}@${s.anchorOffset}` : "a selection"; });
    await page.keyboard.press("Escape");
    await picker(page).waitFor({ state: "detached", timeout: 5_000 });
    await until(`${where}: Escape didn't give the caret back`, async () => (await inText(page)) && (await page.locator(".rt-chosen").count()) === 0);
    const before = await caret();
    await hit(tool(page, "Link"));
    await onTop();
    if (touch) await page.touchscreen.tap(195, 60);
    else await page.mouse.click(1400, 880);
    await picker(page).waitFor({ state: "detached", timeout: 5_000 }).catch(() => fail(`${where}: a click outside didn't close the picker`));
    await until(async () => `${where}: a click outside left the caret at ${await caret()}, not ${before}`, async () => (await inText(page)) && (await caret()) === before);
    await hit(tool(page, "Link"));
    await hit(picker(page).getByRole("button", { name: "Close" }));
    await picker(page).waitFor({ state: "detached", timeout: 5_000 });
    await until(async () => `${where}: Close left the caret at ${await caret()}, not ${before}`, async () => (await inText(page)) && (await caret()) === before);
    await hit(tool(page, "Link"));
    await picker(page).getByRole("combobox").fill("https://example.com/bread");
    await page.keyboard.press("Enter");
    await until(async () => `${where}: an address typed in the box gave ${JSON.stringify(await linked(page, 1))}`, async () => JSON.stringify(await linked(page, 1)) === JSON.stringify([{ text: "good bread", bold: false, link: "https://example.com/bread" }]));
    // Without https:// it is still the address, before any entry that mentions it.
    await hit(tool(page, "Link"));
    await picker(page).getByRole("combobox").fill("example.com");
    want(/^Link to https:\/\/example\.com$/.test(((await picker(page).getByRole("option").first().textContent()) ?? "").trim()), `${where}: "example.com" isn't offered as an address first`);
    await page.keyboard.press("Enter");
    await until(async () => `${where}: example.com typed in the box gave ${JSON.stringify(await linked(page, 1))}`, async () => JSON.stringify(await linked(page, 1)) === JSON.stringify([{ text: "good bread", bold: false, link: "https://example.com" }]));
    await hit(tool(page, "Link"));
    await hit(picker(page).getByRole("button", { name: "Remove link" }));
    await until(async () => `${where}: removing the link gave ${JSON.stringify(await runs(page, 1))}`, async () => (await linked(page, 1)).length === 0 && (await blocks(page))[1] === SERVE);
    want(await inText(page), `${where}: removing the link left the focus out of the text`);
    ok(`${where}: the picker said where the link led, changed it to an address and removed it with its words kept; every way of closing gave the caret back`);

    // 7. The toolbar: targets, one tab stop, arrow keys.
    const small = await page.locator('[data-testid="text-tools"] .rt-toolbar [data-rt-item]').evaluateAll((els, least) => els.map((el) => [el.dataset.rtItem, el.getBoundingClientRect()]).filter(([, b]) => b.width < least || b.height < least).map(([n, b]) => `${n} ${b.width}x${b.height}`), touch ? 44 : 24);
    want(small.length === 0, `${where}: the toolbar has targets that are too small: ${small.join(", ")}`);
    want((await page.locator('[data-testid="text-tools"] .rt-toolbar [data-rt-item][tabindex="0"]').count()) + (await page.locator('[data-testid="text-tools"] .rt-toolbar button[data-rt-item]:not([tabindex])').count()) === 1, `${where}: the toolbar isn't one tab stop`);
    const wide = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    want(wide <= 0, `${where}: the page scrolls sideways by ${wide} px`);
    await page.locator('[data-path="heading"] :is(input, textarea)').first().focus();
    // (The desktop's text ends in a heading, so the phone writes in a block of its own under it.)
    await until(`${where}: the text wasn't saved`, async () => (await stored(id)).length === 19);
    await page.evaluate(() => scrollTo(0, 0));
    await check(page, errors, `the text after writing (en, light, ${where})`, { strict: true });
    await choose(page, "butter");
    await shoot(page, `toolbar-en-light-${name}`);
    if (errors.length > 0) fail(`${where}: the page logged errors: ${errors.join(" | ")}`);
    await context.close();
  }

  // 8. Norwegian and dark, on both.
  const id = await article(`Soup keeps well.\n\n${SERVE}`);
  for (const touch of [false, true]) {
    const name = touch ? "phone" : "desktop";
    const { context, page, errors } = await open(id, { lang: "nb", theme: "dark", ...(touch ? { device: "phone" } : { viewport: { width: 1440, height: 900 } }) });
    await (touch ? press : drag)(page, "good bread");
    await tool(page, "Lenke").click();
    await picker(page).getByRole("option").first().waitFor({ timeout: 15_000 });
    // On touch react-aria keeps a dialog hidden until the keyboard is there, or for a moment where none comes.
    await until(`the link picker (nb, dark, ${name}) stayed hidden`, () => page.locator(".link-picker-place").evaluate((el) => getComputedStyle(el).opacity === "1" && el.getAnimations().length === 0));
    await check(page, errors, `the link picker (nb, dark, ${name})`, { strict: true });
    await shoot(page, `picker-nb-dark-${name}`);
    await context.close();
  }
  ok("the picker and the toolbar in Norwegian and dark, on a desktop and a phone");

  // 9. Little room: a phone with its keyboard up, a small one, and a desktop at 200 %. The words stand over the sheet, for a link too.
  const words = await article(`Soup keeps well.\n\n${SERVE}\n\nIt freezes too.`);
  for (const [size, keys, touch] of [[{ width: 390, height: 844 }, 336, true], [{ width: 320, height: 568 }, 0, true], [{ width: 640, height: 400 }, 0, false]]) {
    const name = `${size.width}x${size.height}${keys ? "-keyboard" : ""}`;
    const { context, page, errors } = await open(words, touch ? { device: "phone" } : { viewport: size });
    if (touch) await page.setViewportSize(size);
    for (const linkIt of [false, true]) {
      if (linkIt) {
        await picker(page).getByRole("combobox").fill("https://example.com/bread");
        await page.keyboard.press("Enter");
        await picker(page).waitFor({ state: "detached", timeout: 5_000 });
      } else await (touch ? press : drag)(page, "good bread");
      await (touch ? tool(page, "Link").tap() : tool(page, "Link").click());
      await picker(page).getByRole("option").nth(1).waitFor({ timeout: 15_000 });
      await page.evaluate((px) => window.__keyboard(px), keys);
      let hides;
      await until(() => `the link picker at ${name}${linkIt ? ", in a link" : ""}: ${hides}`, async () => (hides = await sheetHides(page)) === null);
      await until(`the link picker at ${name} never came to rest`, () => page.locator(".link-picker-place").evaluate((el) => getComputedStyle(el).opacity === "1" && el.getAnimations().length === 0));
      await check(page, errors, `the link picker at ${name}`, { strict: true });
      await shoot(page, `picker-${linkIt ? "in-a-link-" : ""}${name}`);
    }
    await context.close();
  }
  ok("with the keyboard up at 390x844, at 320x568 and at 640x400 the words stand over the sheet, with the box and two results in view");

  // 10. The strip of tools: right over the bar, or over the keyboard on a phone, with the caret's line over it, and nothing moves.
  const long = await article(Array.from({ length: 24 }, (_, i) => `Paragraph ${i + 1} of a long text about soup.`).join("\n\n"));
  const measured = (page) =>
    page.evaluate(() => {
      const box = (el) => el?.getBoundingClientRect();
      const tools = box(document.querySelector('[data-testid="text-tools"]'));
      const selection = getSelection();
      // (A caret in an empty paragraph has no box of its own.)
      const at = selection.anchorNode;
      const line = selection.rangeCount > 0 ? (selection.getRangeAt(0).getClientRects()[0] ?? box(at?.nodeType === 1 ? at : at?.parentElement)) : undefined;
      return { tools: tools && tools.height > 0 ? { top: Math.round(tools.top), bottom: Math.round(tools.bottom) } : null, bar: Math.round(box(document.querySelector(".bar")).top), line: line && Math.round(line.bottom), lineTop: line && Math.round(line.top), first: Math.round(box(document.querySelector('.rt[data-path="body"] .ProseMirror > *')).top) };
    });
  for (const touch of [false, true]) {
    const where = touch ? "phone, touch" : "desktop";
    const { context, page, errors } = await open(long, touch ? { device: "phone" } : { viewport: { width: 1440, height: 900 } });
    // The fields above the text can fill a phone's screen; a tap on a paragraph out of view scrolls to it, which is no move.
    const first = page.locator('.rt[data-path="body"] .ProseMirror > *').first();
    await first.evaluate((el) => el.scrollIntoView({ block: "center" }));
    const before = await measured(page);
    want(touch ? before.tools === null : before.tools?.bottom === before.bar, `${where}: the strip of tools is at ${JSON.stringify(before)} before the caret is in a text`);
    await (touch ? first.tap() : first.click());
    await tool(page, "Bold").waitFor();
    const during = await measured(page);
    want(during.tools?.bottom === during.bar && during.first === before.first, `${where}: the caret in the text moved something: ${JSON.stringify({ before, during })}`);
    await page.keyboard.press("Control+End");
    if (touch) await page.evaluate(() => window.__keyboard(336));
    let now;
    await until(() => `${where}: the strip or the last line isn't where it should be: ${JSON.stringify(now)}`, async () => ((now = await measured(page)).tools?.bottom === now.bar && (!touch || now.bar < page.viewportSize().height - 336) && now.line <= now.tools.top));
    await check(page, errors, `the strip of tools (${where})`, { strict: true });
    await shoot(page, `strip-${touch ? "phone-keyboard" : "desktop"}`);
    // A narrow phone, and one on its side, where the tools have the bar's place while the keyboard is up.
    if (touch) {
      const upright = page.viewportSize();
      for (const [width, height, keys] of [[320, 568, 250], [660, 320, 150], [660, 320, 200]]) {
        const at = `${width}x${height} with ${keys} px of keyboard`;
        await page.evaluate(() => window.__keyboard(0));
        await page.setViewportSize({ width, height });
        await page.evaluate((px) => window.__keyboard(px), keys);
        await page.keyboard.press("Control+End");
        await until(() => `${at}: the strip or the line written isn't in sight: ${JSON.stringify(now)}`, async () => ((now = await measured(page)).tools?.bottom === height - keys && now.line <= now.tools.top && now.lineTop >= 0));
        await shoot(page, `strip-${width}x${height}-${keys}`);
        await page.evaluate(() => window.__keyboard(0));
        await until(`${at}: the bar didn't come back`, () => page.locator(".bar").evaluate((el) => getComputedStyle(el).visibility === "visible"));
      }
      await page.setViewportSize(upright);
      await page.evaluate(() => window.__keyboard(336));
    }
    // A menu of the strip gives the caret back.
    await page.keyboard.type(" The end.");
    await (touch ? tool(page, /^Text style/).tap() : tool(page, /^Text style/).click());
    await page.getByRole("menuitem", { name: "Heading 2" }).click();
    await until(`${where}: a menu of the strip didn't give the caret back`, () => inText(page));
    await page.keyboard.type(" And more.");
    await until(async () => `${where}: writing went on in the wrong place: ${JSON.stringify((await blocks(page)).slice(-2))}`, async () => (await blocks(page)).at(-1).endsWith("The end. And more."));
    await until(`${where}: the text wasn't saved`, async () => JSON.stringify(await stored(long)).split("And more.").length === (touch ? 3 : 2));
    await context.close();
  }
  ok("the tools stand right over the bar, over the keyboard too, on a narrow phone and one on its side, clear of the line being written, and nothing moves as they come");

  // With the bar's place taken, a save that doesn't arrive and a colleague's change bring the bar back, with what to do.
  {
    const low = await article("Soup keeps well.");
    const { context, page } = await open(low, { device: "phone" });
    await page.setViewportSize({ width: 660, height: 320 });
    await page.locator('.rt[data-path="body"] .ProseMirror > *').first().tap();
    let now;
    const barTells = async (id, keys, what) => {
      await until(() => `${what} isn't told over ${keys} px of keyboard: ${JSON.stringify(now)}`, async () => {
        now = await measured(page);
        const button = await page.getByTestId(id).boundingBox({ timeout: 1_000 }).catch(() => null);
        return button !== null && button.y >= now.bar - 1 && button.y + button.height <= 320 - keys + 1 && now.tools === null && now.lineTop >= 0 && now.line <= now.bar && (await page.locator(".bar").evaluate((el) => getComputedStyle(el).visibility === "visible"));
      });
      want(await inText(page), `${what} took the caret`);
    };
    const toolsBack = (keys) => until(() => `the tools didn't come back: ${JSON.stringify(now)}`, async () => (now = await measured(page)).tools?.bottom === 320 - keys);
    for (const keys of [150, 200]) {
      await page.evaluate((px) => window.__keyboard(px), keys);
      await toolsBack(keys);
      const down = (route) => (route.request().method() === "PATCH" ? route.abort() : route.fallback());
      await page.route("**/api/authoring/v1/entries/**", down);
      await page.keyboard.press("Control+End");
      await page.keyboard.type(` Kept ${keys}.`);
      await barTells("save-retry", keys, "a save that didn't arrive");
      await shoot(page, `low-not-saved-${keys}`);
      await page.unroute("**/api/authoring/v1/entries/**", down);
      await page.getByTestId("save-retry").tap();
      await toolsBack(keys);
    }
    await asDev("PATCH", `entries/${low}`, { locale: "en", set: { body: md("Soup keeps for a week.") } });
    await page.keyboard.type(" And mine.");
    await barTells("editor-decide", 200, "a colleague's change to the same text");
    await shoot(page, "low-to-decide");
    await context.close();
  }
  ok("on a phone on its side a save that didn't arrive and a colleague's change are told in the bar, over the keyboard, with the line in sight");

  // 11. The next day, in a new session: the unfinished entry is under Carry on writing in Today, and opens in Edit with the
  // caret at the end of its text and in sight.
  {
    const { context, page, errors } = await openWith({ storageState, viewport: { width: 1440, height: 900 } });
    await writeMode(context);
    await context.clock.setSystemTime(Date.now() + 24 * 3600_000);
    await page.goto(`${host}/admin`);
    await page.getByTestId("panel-tab-today").click();
    const row = page.getByTestId("today-section-writing").locator(`.today-link[href*="${long}"]`);
    want(/Not published.*(yesterday|1 day ago)/.test((await row.textContent()) ?? ""), `Today says of yesterday's page: ${await row.textContent()}`);
    await row.click();
    await until("Carry on writing didn't put the caret in the text", () => inText(page));
    await page.keyboard.type(" Again.");
    await until(async () => `Carry on writing put the caret elsewhere: ${JSON.stringify((await blocks(page)).slice(-2))}`, async () => (await blocks(page)).slice(-2).join("|").endsWith("And more.| Again."));
    const at = await measured(page);
    want(at.line > 0 && at.line <= at.tools.top, `the caret isn't in sight after Carry on writing: ${JSON.stringify(at)}`);
    await check(page, errors, "carry on writing", { strict: true });
    await shoot(page, "carry-on-writing");
    await context.close();
  }
  ok("Carry on writing opens the text with the caret at its end, in sight");

  // 12. Waiting for approval: who asked and the way to the review, over the bar; editing goes on.
  const changeset = (await asDev("POST", "changesets", { title: "Soup for the winter" })).id;
  const waits = (await asDev("POST", "entries", { type: "article", site: "main", locale: "en", changeset, fields: { slug: `waits-${randomUUID().slice(0, 8)}`, heading: "A soup for dark days", publishedOn: "2026-12-14", body: md("Soup keeps well.") } })).entry.id;
  // Asked from the browser: the host names the admin as the client, and the person is still "you".
  {
    const { context, page, errors } = await openWith({ storageState, viewport: { width: 1440, height: 900 } });
    await page.goto(`${host}/admin/settings`);
    const asOla = caller(host, await sessionToken(page));
    await asOla("POST", `changesets/${changeset}/request-review`, {});
    // The heading of a page whose slug still follows it, typed on the page with pauses longer than the autosave and the wait
    // for a changed address: the page stays, every word is saved, and it goes to its new address once the person is done.
    // Then the same with a field open over the page right after the heading.
    {
      const tag = randomUUID().slice(0, 8);
      const id = (await asOla("POST", "entries", { type: "article", site: "main", locale: "en", fields: { slug: `ladles-${tag}`, heading: `Ladles ${tag}`, publishedOn: "2026-12-14", body: md(Array.from({ length: 30 }, (_, i) => `Ladle ${i + 1} hangs by the stove.`).join("\n\n")) } })).entry.id;
      await page.goto(`${host}/admin/entries/${id}?locale=en&mode=edit`);
      const frame = page.locator('[data-testid="preview-frame"]:visible');
      const site = page.frameLocator('[data-testid="preview-frame"]:visible');
      const h1 = site.locator("h1").first();
      const path = async () => new URL(await frame.getAttribute("src"), host).searchParams.get("path");
      const read = async () => (await asDev("GET", `entries/${id}?locale=en`)).fields;
      const stays = async (what, was) => {
        await page.waitForTimeout(3_000);
        want((await path()) === was && (await h1.evaluate((el) => el.ownerDocument.defaultView.__same === true)), `${what}: the page loaded again: ${await path()}`);
      };
      const mark = () => h1.evaluate((el) => void (el.ownerDocument.defaultView.__same = true));
      const follows = (slug, what) => until(async () => `${what}: the page didn't go to its new address: ${await path()}`, async () => (await path())?.endsWith(`/${slug}`) === true && (await h1.textContent({ timeout: 1_000 }).catch(() => "")).includes("Ladles"));
      await h1.filter({ hasText: tag }).waitFor({ timeout: 20_000 });
      const was = await path();
      await mark();
      const startEdit = () => until("double-clicking the heading didn't start an edit in place", async () => {
        if ((await site.locator("[data-aronia-editing]").count()) === 1) return true;
        await h1.dblclick();
        return false;
      }, 20);
      await startEdit();
      await page.keyboard.press("Control+End");
      await page.keyboard.type(" one");
      await until("the first words weren't saved", async () => (await read()).slug === `ladles-${tag}-one`);
      await stays("a pause in the heading", was);
      await page.keyboard.type(" two");
      await until(async () => `words typed after a pause are gone: ${(await read()).heading}`, async () => (await read()).heading === `Ladles ${tag} one two`);
      // Somewhat down the page, with the wheel: it is there again once the page has moved.
      await page.keyboard.press("Enter");
      const scrolled = () => h1.evaluate((el) => Math.round(el.ownerDocument.defaultView.scrollY));
      // The wheel again when nothing came of it in two seconds; then the page has to stand still before its place is read.
      let [tries, before] = [0, -1];
      await until("the page didn't scroll", async () => {
        const at = await scrolled();
        if (at > 100 && at === before) return true;
        before = at;
        const box = await frame.boundingBox();
        if (at === 0 && box !== null && tries++ % 8 === 0) {
          await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
          await page.mouse.wheel(0, 250);
        }
        return false;
      });
      const down = await scrolled();
      await follows(`ladles-${tag}-one-two`, "done in the heading");
      let now;
      await until(() => `the page isn't where it was scrolled to: ${now}, not ${down}`, async () => Math.abs((now = await scrolled()) - down) <= 40);

      // With the drawer away a field opens over the page.
      if (await page.getByTestId("editor-drawer-close").isVisible()) await page.getByTestId("editor-drawer-close").click();
      await h1.scrollIntoViewIfNeeded();
      const next = await path();
      await mark();
      await startEdit();
      await page.keyboard.press("Control+End");
      await page.keyboard.type(" three");
      await page.keyboard.press("Enter");
      await site.getByText("Ladle 1 hangs by the stove.").first().dblclick();
      const over = page.getByTestId("field-surface");
      await over.waitFor({ timeout: 10_000 });
      const text = over.locator(".ProseMirror").first();
      await text.click();
      // Within 200 ms of its focus ProseMirror takes a caret at the start of the text for the browser's own reset, and puts it back.
      await page.waitForTimeout(250);
      await page.keyboard.press("Control+Home");
      await page.keyboard.type("Before. ");
      await stays("a pause in a field over the page", next);
      await shoot(page, "field-over-changed-address");
      await page.keyboard.type("After. ");
      await page.getByTestId("field-surface-done").click();
      let body;
      await until(() => `words typed over the page are gone: ${body}`, async () => (body = JSON.stringify((await read()).body)).includes("Before. After. Ladle 1"));
      await follows(`ladles-${tag}-one-two-three`, "done in a field over the page");
      await check(page, errors, "a heading typed on a page whose address follows it", { strict: true });
      await asDev("POST", `entries/${id}/delete`, {});
    }
    ok("a heading typed on the page with pauses keeps the page and every word, as a field over it does; the page goes to its new address after, scrolled as it was");
    // And from a page and an article the person made, which show before they are ever published, with the bar's dialog: the
    // page stays on the stage, Today has it under With an editor, and it isn't one more that waits for them, then and after
    // a reload.
    const home = (await asDev("GET", "entries?type=landingPage&site=main&limit=50")).items.find((e) => e.url === "/").id;
    const tail = randomUUID().slice(0, 8);
    for (const input of [
      { type: "landingPage", parent: home, fields: { slug: `kitchen-${tail}`, heading: "The soup kitchen", summary: "Open all winter." } },
      // Not in the tree: at its place under the page its type is mounted at.
      { type: "article", fields: { slug: `ladle-${tail}`, heading: "The long ladle", publishedOn: "2026-12-14", body: md("Soup keeps well.") } },
    ]) {
      const { heading } = input.fields;
      const made = (await asOla("POST", "entries", { site: "main", locale: "en", ...input })).entry.id;
      await page.goto(`${host}/admin/entries/${made}?locale=en&mode=edit`);
      const shows = (when) => page.frameLocator('[data-testid="preview-frame"]:visible').getByRole("heading", { name: heading }).first().waitFor({ timeout: 20_000 }).catch(() => fail(`${when}, the ${input.type} isn't on the stage: ${page.url()}`));
      const framed = () => page.locator('[data-testid="preview-frame"]:visible').getAttribute("src").then((src) => new URL(src, host).searchParams.get("path"));
      await shows("never published");
      await shoot(page, `never-published-${input.type}`);
      // Its page follows its slug, once saved.
      const slug = `renamed-${randomUUID().slice(0, 8)}`;
      if (!(await page.locator('[data-path="slug"] input').first().isVisible())) await page.getByTestId("editor-drawer-toggle").click();
      await page.locator('[data-path="slug"] input').first().fill(slug);
      await until(async () => `the ${input.type}'s page didn't follow its slug: ${await framed()}`, async () => (await framed())?.endsWith(`/${slug}`) === true);
      await shows("with another slug");
      await page.getByTestId("panel-tab-today").click();
      await page.getByTestId("today-section-writing").locator(`.today-link[href*="${made}"]`).waitFor({ timeout: 15_000 });
      const count = () => page.getByTestId("panel-waiting").textContent({ timeout: 15_000 });
      const before = await count();
      await page.getByTestId("editor-publish").click();
      const dialog = page.getByTestId("publish-entry");
      await dialog.getByTestId("publish-ask").and(page.locator(":enabled")).click({ timeout: 15_000 });
      await dialog.getByTestId("publish-request-confirm").and(page.locator(":enabled")).click({ timeout: 15_000 });
      await dialog.waitFor({ state: "detached", timeout: 15_000 }).catch(async () => fail(`asking for approval stopped: ${await dialog.innerText()}`));
      let asked;
      for (const when of ["once asked", "after a reload"]) {
        // It stays on the stage, in its changeset.
        await page.getByTestId("approval-note").filter({ hasText: "Sent for approval" }).waitFor({ timeout: 20_000 }).catch(() => fail(`${when}, nothing says that it waits for approval: ${page.url()}`));
        asked = new URL(page.url()).searchParams.get("changeset") ?? fail(`${when}, it isn't open in its changeset: ${page.url()}`);
        await shows(when);
        if (when === "once asked") {
          await check(page, errors, "approval asked for", { strict: true });
          await shoot(page, `asked-${input.type}-en-light-desktop`);
        }
        // The panel has the changeset while it is on the stage: Today is beside any other page.
        await page.goto(`${host}/admin/entries/${home}?locale=en`);
        await page.getByTestId("panel-tab-today").click();
        const row = page.locator(`.today-link[href*="${asked}"]`);
        await page.getByTestId("today-section-editor").locator(row).filter({ hasText: /Waiting for \S/ }).waitFor({ timeout: 15_000 }).catch(async () => fail(`${when}, Today doesn't say under With an editor who it waits for: ${await page.getByTestId("panel").innerText()}`));
        await quiet(page);
        want((await row.count()) === 1, `${when}, Today lists it more than once`);
        want((await count()) === before, `${when}, ${await count()} wait for the person, not ${before}`);
        if (when === "once asked") {
          await page.goto(`${host}/admin/entries/${made}?locale=en&changeset=${asked}`);
          await page.reload();
        }
      }
      await asDev("POST", `changesets/${asked}/abandon`, {});
      await page.evaluate(() => sessionStorage.removeItem("aronia:working-in"));
    }
    await context.close();
  }
  ok("a page and an article show before they are published and follow their slug; asked for approval, they stay on the stage, and Today has them under With an editor and not among what waits for the person");
  for (const [lang, theme, options, name] of [["en", "light", { viewport: { width: 1440, height: 900 } }, "desktop"], ["nb", "dark", { device: "phone" }, "phone"]]) {
    const { context, page, errors } = await openWith({ storageState, lang, theme, ...options });
    await writeMode(context);
    await page.goto(`${host}/admin/entries/${waits}?locale=en&changeset=${changeset}&mode=edit`);
    const note = page.getByTestId("approval-note");
    await note.waitFor({ timeout: 20_000 });
    want((await note.textContent()).includes(lang === "nb" ? "Sendt til godkjenning" : "Sent for approval"), `${name}: the note doesn't know who asked: ${await note.textContent()}`);
    want((await page.locator(`a[href*="/changesets/${changeset}"]:visible`).count()) > 0, `${name}: there is no way to the review`);
    await page.locator('[data-path="heading"] :is(input, textarea)').first().fill(`A soup for ${name} days`);
    await until(`${name}: an edit while it waits wasn't saved`, async () => (await asDev("GET", `entries/${waits}?locale=en&changeset=${changeset}`)).fields.heading === `A soup for ${name} days`);
    want((await note.getAttribute("data-state")) === "waiting", `${name}: an edit while it waits changed what the note says`);
    await check(page, errors, `waiting for approval (${lang}, ${theme}, ${name})`, { strict: true });
    await shoot(page, `waiting-${lang}-${theme}-${name}`);
    await context.close();
  }
  await asDev("POST", `changesets/${changeset}/abandon`, {});
  ok("an entry whose changeset waits for approval says who asked and since when, and takes edits");
  return written;
}

/**
 * When a page goes live and when it is taken off again (`end-times`). A page that was never published gets both times in the publish
 * dialog, which makes one scheduled request. The end time is taken out of it, the day it goes live is moved, and another end
 * time is set from the page's details. Then both times are brought near through the API, and the page is seen live and gone. On a live
 * page the end time is set, changed and cancelled, and refused with the page in the way by name; newer changes are taken into
 * what is scheduled. Norwegian and dark on a phone, 320 px. Axe and the CSP on each. Screenshots in artifacts/admin-shots/end-times/.
 */
export async function endTimesFlow({ browser, host, storageState, out, dev }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open, check, shoot, until, changesetOf, waitState } = flowKit({ browser, host, out, asDev, written });
  const tag = Date.now().toString(36);
  const front = (await asDev("GET", "entries?type=landingPage&site=main&limit=50")).items.find((e) => e.url === "/").id;
  const make = async (slug, heading, { parent = front, live = true } = {}) => {
    const id = (await asDev("POST", "entries", { type: "landingPage", site: "main", locale: "en", parent, target: "shared", fields: { slug: `${slug}-${tag}`, heading, summary: "Seedlings from noon to four." } })).entry.id;
    if (live) await asDev("POST", `entries/${id}/publish`, {});
    return id;
  };
  const sysOf = async (id, layer = "") => (await asDev("GET", `entries/${id}?locale=en${layer}`)).sys;
  const onSite = async (path) => (await fetch(`${host}/api/query/v1/sites/main/resolve?path=${path}`)).json().then((r) => r.entry?.fields?.heading ?? null, () => null);
  const at = (iso) => Date.parse(iso ?? "");
  const seen = (locator, what) => locator.first().waitFor({ timeout: 20_000 }).catch(() => fail(what));
  const settled = (locator, page) => locator.and(page.locator(":enabled"));
  const pick = async (dialog, id, date, time) => {
    await dialog.getByTestId(`${id}-date`).fill(date);
    await dialog.getByTestId(`${id}-time`).fill(time);
  };

  // 1. Never published: both times at once, in the publish dialog.
  const market = await make("plant-market", "Plant market", { live: false });
  const a = await open({ storageState });
  const { page } = a;
  await page.goto(`${host}/admin/entries/${market}?locale=en&mode=edit`);
  await page.getByTestId("editor-publish").click({ timeout: 20_000 });
  const dialog = page.getByTestId("publish-entry");
  await dialog.getByTestId("publish-schedule").click({ timeout: 20_000 });
  if ((await dialog.getByTestId("end-date").count()) !== 0) fail("an end time is asked for before anyone wants one");
  // 31 April: the browser keeps the text and gives the page an empty value, so the field has to say what to enter.
  const badDate = dialog.getByTestId("schedule-date");
  await badDate.fill("");
  await badDate.pressSequentially("04312031");
  await badDate.blur();
  await seen(dialog.getByTestId("schedule-date-unreadable"), "nothing says why 31 April isn't a date");
  await pick(dialog, "schedule", "2030-12-02", "09:00");
  if ((await dialog.getByTestId("schedule-date-unreadable").count()) !== 0) fail("the unreadable date's message stays after a date is picked");
  await dialog.getByTestId("end-fields").getByText("Unpublish automatically at a set time").click();
  await pick(dialog, "end", "2030-12-01", "17:00");
  await seen(dialog.getByTestId("end-problem").filter({ hasText: "publish time" }), "nothing says that the page would be taken off before it goes live");
  await pick(dialog, "end", "2030-12-20", "17:00");
  await dialog.getByTestId("end-problem").waitFor({ state: "detached", timeout: 5_000 });
  await settled(dialog.getByTestId("publish-schedule-confirm"), page).waitFor({ timeout: 15_000 });
  await check(page, a.errors, "both times in the publish dialog", { strict: true });
  await shoot(page, "both-times-en-light-desktop");
  await dialog.getByTestId("publish-schedule-confirm").click();
  await page.waitForURL(/\/changesets\/[0-9a-f-]{36}/, { timeout: 20_000 }).catch(async () => fail(`scheduling both times stopped: ${await dialog.innerText().catch(() => "")}`));
  const cs = page.url().match(/changesets\/([0-9a-f-]{36})/)[1];
  const planned = await changesetOf(cs);
  if (planned.state !== "scheduled" || at(planned.publishAt) !== at("2030-12-02T08:00:00Z")) fail(`the page's request is ${planned.state} for ${planned.publishAt}`);
  const endIn = async () => (await sysOf(market, `&changeset=${cs}`)).publishUntilEntry ?? null;
  if (at(await endIn()) !== at("2030-12-20T16:00:00Z")) fail(`the page's end time in the request is ${await endIn()}`);
  ok("a page that was never published got both its times in the publish dialog, as one scheduled request");

  // 2. The review says it in words. Off the schedule, the end time is taken out, and the day it goes live is moved.
  const text = async () => {
    await page.getByTestId("compare").waitFor({ timeout: 20_000 });
    const button = page.getByTestId("compare-view-text").filter({ visible: true });
    if (await button.count()) await button.first().click();
  };
  await text();
  const words = page.getByTestId("review-publish-until").filter({ visible: true });
  await seen(words.filter({ hasText: /Unpublishes .*2030/i }), "the review doesn't say when the page is taken off the site");
  if ((await words.getByTestId("end-take-out").count()) !== 0) fail("the end time can be taken out of a scheduled request, which takes no changes");
  await reviewAct(page, "manage-unschedule");
  await waitState(cs, "open", "after unscheduling");
  await text();
  await words.getByTestId("end-take-out").click({ timeout: 15_000 });
  await seen(page.getByRole("alertdialog").or(page.getByRole("dialog")).filter({ hasText: "until manually unpublished" }), "taking the end time out doesn't say what happens then");
  await check(page, a.errors, "taking the end time out of a request", { strict: true });
  await shoot(page, "take-out-of-request-en-light-desktop");
  await page.getByRole("button", { name: "Remove", exact: true }).click();
  await until("the end time is still in the request", async () => (await endIn()) === null);
  await words.waitFor({ state: "detached", timeout: 15_000 }).catch(() => fail("the review still shows the end time that was taken out"));
  await reviewAct(page, "manage-schedule");
  const schedule = page.getByTestId("schedule-dialog");
  await pick(schedule, "schedule", "2030-12-05", "10:00");
  await settled(schedule.getByTestId("schedule-confirm"), page).click({ timeout: 15_000 });
  await waitState(cs, "scheduled", "after another day was picked");
  if (at((await changesetOf(cs)).publishAt) !== at("2030-12-05T09:00:00Z")) fail(`moved, the page goes live ${(await changesetOf(cs)).publishAt}`);
  ok("the end time was cancelled in the request, and the day it goes live moved");

  // 3. An end time again, from the page's details in the request. Both times brought near: it goes live, and is gone.
  await reviewAct(page, "manage-unschedule");
  await waitState(cs, "open", "after unscheduling again");
  await page.goto(`${host}/admin/entries/${market}?locale=en&mode=edit&changeset=${cs}`);
  await openDrawer(page, "details");
  await page.getByTestId("end-set").click({ timeout: 15_000 });
  const ends = page.getByTestId("end-dialog");
  await pick(ends, "end", "2030-12-21", "12:00");
  await settled(ends.getByTestId("end-confirm"), page).click({ timeout: 15_000 });
  await ends.waitFor({ state: "detached", timeout: 15_000 }).catch(async () => fail(`setting the end time in the request stopped: ${await ends.innerText()}`));
  if (at(await endIn()) !== at("2030-12-21T11:00:00Z")) fail(`the end time set in the request is ${await endIn()}`);
  const starts = Date.now() + 4_000;
  const stops = Date.now() + 50_000;
  await asDev("POST", `entries/${market}/publish-until`, { publishUntil: new Date(stops).toISOString(), changeset: cs });
  await asDev("POST", `changesets/${cs}/schedule`, { publishAt: new Date(starts).toISOString() });
  const path = `/plant-market-${tag}`;
  await until("the page didn't go live at its time", async () => (await onSite(path)) === "Plant market", 160);
  if (Date.now() < starts) fail("the page was live before its time");
  await page.goto(`${host}/admin/entries/${market}?locale=en&mode=edit`);
  await openDrawer(page, "details");
  await seen(page.getByTestId("publish-until"), "the live page's details don't say when it is taken off the site");
  await until("the page is still on the site after its end time", async () => (await onSite(path)) === null, 360);
  if (Date.now() < stops) fail("the page was taken off the site before its time");
  const gone = await sysOf(market);
  if (gone.status !== "unpublished") fail(`after its end time the page is ${gone.status}`);
  await page.reload();
  await seen(page.getByTestId("editor-publish"), "a page that was taken off the site can't be published again");
  await check(page, a.errors, "a page after its end time", { strict: true });
  await shoot(page, "gone-en-light-desktop");
  ok("the page went live at its time and was taken off the site at its end time");

  // 4. A live page: set from its details, changed and cancelled; refused with the page in the way by name.
  const fair = await make("summer-fair", "Summer fair");
  const stalls = await make("stalls", "Book a stall", { parent: fair });
  await page.goto(`${host}/admin/entries/${fair}?locale=en&mode=edit`);
  await openDrawer(page, "details");
  await page.getByTestId("end-set").click({ timeout: 15_000 });
  await pick(ends, "end", "2031-03-03", "09:00");
  const refused = ends.getByTestId("end-refused");
  await seen(refused.getByRole("link", { name: "Book a stall" }), "the refusal doesn't name the page in the way with a link");
  if (await ends.getByTestId("end-confirm").isEnabled()) fail("a refused end time can be saved");
  await check(page, a.errors, "an end time that is refused", { strict: true });
  await shoot(page, "refused-en-light-desktop");
  await asDev("POST", `entries/${stalls}/publish-until`, { publishUntil: "2031-03-01T08:00:00Z", target: "shared" });
  await pick(ends, "end", "2031-03-03", "09:30");
  await settled(ends.getByTestId("end-confirm"), page).click({ timeout: 15_000 });
  const details = page.getByTestId("publish-until");
  await seen(details.filter({ hasText: /3 March 2031.*09:30/ }), "the details don't say when the page is taken off the site");
  await check(page, a.errors, "a live page with an end time", { strict: true });
  await shoot(page, "details-en-light-desktop");
  await details.getByTestId("end-change").click();
  await pick(ends, "end", "2031-03-10", "12:00");
  await settled(ends.getByTestId("end-confirm"), page).click({ timeout: 15_000 });
  await until("the end time wasn't changed", async () => at((await sysOf(fair)).publishUntilEntry) === at("2031-03-10T11:00:00Z"));
  await seen(details.filter({ hasText: /10 March 2031/ }), "the details don't say the changed end time");
  await details.getByTestId("end-cancel").click();
  await settled(ends.getByTestId("end-confirm"), page).waitFor({ timeout: 15_000 });
  await check(page, a.errors, "cancelling an end time", { strict: true });
  await shoot(page, "cancel-en-light-desktop");
  await ends.getByTestId("end-confirm").click();
  await until("the end time wasn't cancelled", async () => ((await sysOf(fair)).publishUntilEntry ?? null) === null);
  await seen(page.getByTestId("end-set"), "after cancelling, the details don't offer an end time");
  ok("a live page's end time was refused by name, set, changed and cancelled");

  // 5. What is scheduled is older than the draft: the page says so, and takes the newer text in.
  await asDev("PATCH", `entries/${fair}`, { target: "shared", locale: "en", set: { summary: "Forty stalls." } });
  const later = (await asDev("POST", "changesets", { title: "Summer fair in June" })).id;
  await asDev("POST", `changesets/${later}/entries`, { entry: fair, move: true });
  await asDev("POST", `changesets/${later}/schedule`, { publishAt: "2031-05-01T08:00:00Z" });
  await asDev("PATCH", `entries/${fair}`, { target: "shared", locale: "en", set: { summary: "Fifty stalls." } });
  await page.goto(`${host}/admin/entries/${fair}?locale=en&mode=edit`);
  await seen(page.getByTestId("sent-update"), "nothing says that the draft is newer than what is scheduled");
  await check(page, a.errors, "a draft newer than what is scheduled", { strict: true });
  await shoot(page, "newer-en-light-desktop");
  await page.getByTestId("sent-update").click();
  const update = page.getByTestId("update-scheduled-dialog");
  await settled(update.getByTestId("update-confirm"), page).waitFor({ timeout: 15_000 }).catch(async () => fail(`what is scheduled can't be updated: ${await update.innerText()}`));
  await seen(update.getByTestId("update-taken").filter({ hasText: "Summary" }), "the dialog doesn't say what is taken in");
  await check(page, a.errors, "updating what is scheduled", { strict: true });
  await shoot(page, "update-en-light-desktop");
  await update.getByTestId("update-confirm").click();
  await until("the scheduled request didn't get the newer text", async () => (await asDev("GET", `entries/${fair}?locale=en&changeset=${later}`)).fields.summary === "Fifty stalls.");
  const updated = await changesetOf(later);
  if (updated.state !== "scheduled" || at(updated.publishAt) !== at("2031-05-01T08:00:00Z")) fail(`updated, the request is ${updated.state} for ${updated.publishAt}`);
  await page.getByTestId("sent-update").waitFor({ state: "detached", timeout: 15_000 }).catch(() => fail("the page still offers the update that was made"));
  ok("newer changes were taken into what is scheduled, for the same time");
  await a.context.close();

  // 6. In Norwegian and dark on a phone, by touch, and at 320 px.
  const b = await open({ storageState, lang: "nb", theme: "dark", device: "phone" });
  const small = await make("host-marked", "Autumn market", { live: false });
  await b.page.goto(`${host}/admin/entries/${small}?locale=en&mode=edit`);
  await b.page.getByTestId("editor-publish").tap({ timeout: 20_000 });
  const low = b.page.getByTestId("publish-entry");
  await low.getByTestId("publish-schedule").tap({ timeout: 20_000 });
  await pick(low, "schedule", "2030-12-02", "09:00");
  await low.getByTestId("end-fields").getByText("Avpubliser automatisk").first().tap();
  await pick(low, "end", "2030-12-20", "17:00");
  await low.getByTestId("end-fields").scrollIntoViewIfNeeded();
  await check(b.page, b.errors, "both times (nb, dark, phone)", { strict: true });
  await shoot(b.page, "both-times-nb-dark-phone");
  await b.page.setViewportSize({ width: 320, height: 640 });
  await b.page.waitForTimeout(250);
  const wide = await low.evaluate((el) => [...el.querySelectorAll("*")].filter((x) => x.getBoundingClientRect().right > innerWidth + 1).map((x) => x.className));
  if (wide.length > 0) fail(`the dialog is wider than 320 px: ${wide.slice(0, 5).join(", ")}`);
  await low.getByTestId("end-fields").scrollIntoViewIfNeeded();
  await check(b.page, b.errors, "both times (nb, dark, 320 px)", { strict: true });
  await shoot(b.page, "both-times-nb-dark-320");
  await b.context.close();
  await asDev("POST", `changesets/${later}/unschedule`, {});
  await asDev("POST", `changesets/${later}/abandon`, {});
  ok("both times can be chosen in Norwegian on a phone, down to 320 px");
  return written;
}

/**
 * No work is left behind (`kept`), with a mouse on a desktop and with touch at 390 × 844: a published article gets another picture by
 * uploading a file, and Publish takes the picture along. Left out, the dialog names what will be missing. Asking for approval takes it
 * along too, and the review says so when it isn't there. An entry taken out of a schedule keeps its text and is under Carry on
 * writing. Axe and the CSP on each. Screenshots in artifacts/admin-shots/kept/.
 */
export async function keptFlow({ browser, host, storageState, out, dev }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open, check, shoot, until } = flowKit({ browser, host, out, asDev, written });
  const query = async (path) => (await fetch(`${host}/api/query/v1/${path}`)).json();
  const article = async (tag, heading = "A long day on the ridge") => {
    const blob = await upload(host, dev, `before-${tag}.png`, orchard(480, 320, 1));
    const hero = (await asDev("POST", "entries", { type: "image", locale: "en", fields: { blob: { sha256: blob.sha256, name: `before-${tag}.png` }, alt: "The ridge before" } })).entry.id;
    await asDev("POST", `entries/${hero}/publish`, {});
    const id = (await asDev("POST", "entries", { type: "article", site: "main", locale: "en", fields: { slug: `kept-${tag}`, heading, summary: "Up at five.", publishedOn: "2026-12-14", hero, body: md("We left before the sun was up.") } })).entry.id;
    await asDev("POST", `entries/${id}/publish`, {});
    return { id, hero, title: heading };
  };
  /** A picture nothing uses yet. */
  const newPicture = async (name) => {
    const blob = await upload(host, dev, name, orchard(640, 420, 4));
    return (await asDev("POST", "entries", { type: "image", locale: "en", fields: { blob: { sha256: blob.sha256, name }, alt: "A hut under a ridge" } })).entry.id;
  };
  const heroOf = async (id) => (await asDev("GET", `entries/${id}?locale=en`)).fields.hero?.id ?? null;
  const statusOf = async (id) => (await asDev("GET", `entries/${id}`)).sys.status;

  for (const device of ["desktop", "phone"]) {
    const tag = `${device}-${Date.now().toString(36)}`;
    const p = await open({ storageState, device });
    const { page } = p;
    const press = (locator) => (device === "phone" ? locator.tap() : locator.click());
    const a = await article(tag);
    const upload = async (name, seed) => {
      const before = await heroOf(a.id);
      await page.goto(`${host}/admin/entries/${a.id}?locale=en&mode=edit`);
      await formReady(page);
      await page.locator('form.editor-form [data-path="hero"] input[type=file]').setInputFiles({ name, mimeType: "image/png", buffer: orchard(640, 420, seed) });
      let hero = before;
      await until(`${name} didn't become the article's picture (${device})`, async () => (hero = await heroOf(a.id)) !== before);
      return hero;
    };
    const dialog = page.getByTestId("publish-entry");
    const box = (id) => dialog.locator(`[data-testid="publish-row"][data-entry="${id}"] > .checkbox`);
    const ticked = (id) => box(id).locator("input").isChecked();
    const settled = () => dialog.getByTestId("publish-confirm").and(page.locator(":enabled")).waitFor({ timeout: 20_000 });

    // 1. The new picture stands under the article, ticked, and goes live with it.
    const first = await upload(`ridge-${tag}.png`, 2);
    await page.reload();
    await formReady(page);
    await press(page.getByTestId("editor-publish"));
    await settled();
    await box(first).waitFor({ timeout: 10_000 }).catch(() => fail(`the new picture isn't in the publish dialog (${device})`));
    if (!(await ticked(first))) fail(`the new picture isn't ticked with its article (${device})`);
    if ((await dialog.locator(`[data-entry="${a.id}"] [data-entry="${first}"]`).count()) !== 1) fail(`the new picture doesn't stand under its article (${device})`);
    if (!(await dialog.locator(`[data-entry="${first}"]`).textContent()).includes(`Image in ${a.title}`)) fail(`the picture's row doesn't say whose it is (${device})`);
    await check(page, p.errors, `the publish dialog with a new picture (${device})`, { strict: true });
    await shoot(page, `publish-with-picture-${device}`);

    // 2. Left out, the dialog says what will be missing, over the button. Ticked again, it goes.
    await press(box(first));
    const missing = dialog.getByTestId("not-live");
    await missing.waitFor({ timeout: 15_000 }).catch(() => fail(`nothing says that the picture will be missing (${device})`));
    const [notice, button] = [await dialog.locator(".publish-missing").boundingBox(), await dialog.getByTestId("publish-confirm").boundingBox()];
    if (notice === null || button === null || notice.y + notice.height > button.y + 1) fail(`what will be missing isn't said before the button (${device}): ${JSON.stringify({ notice, button })}`);
    await check(page, p.errors, `the publish dialog without the picture (${device})`, { strict: true });
    await shoot(page, `publish-without-picture-${device}`);
    await press(box(first));
    await missing.waitFor({ state: "hidden", timeout: 15_000 });
    await settled();
    await press(dialog.getByTestId("publish-confirm"));
    await until(`the picture isn't live after publishing (${device})`, async () => (await statusOf(first)) === "published" && (await statusOf(a.id)) === "published");
    const live = await query(`entries/${a.id}?site=main&locale=en&select=heading,hero`);
    if (!JSON.stringify(live).includes(first)) fail(`the site has the article without its new picture (${device}): ${JSON.stringify(live).slice(0, 400)}`);
    ok(`a picture uploaded into a published article goes live with it (${device})`);

    // A description written beside the picture, which is on the site by now, goes out with the article too.
    await page.goto(`${host}/admin/entries/${a.id}?locale=en&mode=edit`);
    await formReady(page);
    await page.getByTestId("picture-text").getByRole("textbox").fill("Two people on a ridge at sunrise");
    await until(`the picture's description wasn't saved (${device})`, async () => (await asDev("GET", `entries/${first}`)).fields.alt === "Two people on a ridge at sunrise");
    await press(page.getByTestId("editor-publish"));
    await settled();
    await box(first).waitFor({ timeout: 10_000 }).catch(() => fail(`the described picture isn't in the publish dialog (${device})`));
    if (!(await ticked(first))) fail(`the described picture isn't ticked with its article (${device})`);
    await press(dialog.getByTestId("publish-confirm"));
    await until(`the picture's description isn't live after publishing (${device})`, async () => (await statusOf(first)) === "published");
    await page.getByTestId("editor-publish").waitFor({ state: "detached", timeout: 15_000 }).catch(() => fail(`the bar still offers to publish once the description is live (${device})`));
    ok(`a picture's description goes live with the article it was written in (${device})`);

    // 3. Asking for approval takes the next picture along. A changeset without it says so where it is reviewed.
    const second = await upload(`cairn-${tag}.png`, 3);
    const lone = (await asDev("POST", "changesets", { title: "The ridge, with a new picture" })).id;
    await asDev("POST", `changesets/${lone}/entries`, { entry: a.id, from: "shared" });
    await page.goto(`${host}/admin/changesets/${lone}`);
    if (device === "phone") await press(page.getByTestId("panel-toggle"));
    await page.getByTestId("not-live").waitFor({ timeout: 20_000 }).catch(() => fail(`the review doesn't say that the picture will be missing (${device})`));
    await page.getByTestId("not-live").getByText(`cairn-${tag}.png`).waitFor({ timeout: 10_000 }).catch(() => fail(`the review doesn't name the picture that will be missing (${device})`));
    await check(page, p.errors, `the review of an article without its picture (${device})`, { strict: true });
    await page.getByTestId("not-live").scrollIntoViewIfNeeded();
    await shoot(page, `review-without-picture-${device}`);
    await page.goto(`${host}/admin/entries/${a.id}?locale=en&mode=edit`);
    await formReady(page);
    await press(page.getByTestId("editor-publish"));
    await settled();
    await press(dialog.getByTestId("publish-ask"));
    await press(dialog.getByTestId("publish-request-confirm").and(page.locator(":enabled")));
    await until(`asking for approval left the picture behind (${device})`, async () => {
      for (const { id } of (await asDev("GET", "changesets?state=in_review&limit=50")).items) {
        const entries = (await asDev("GET", `changesets/${id}`)).entries.map((e) => e.id);
        if (entries.includes(a.id)) return entries.includes(second);
      }
      return false;
    });
    ok(`asking for approval takes the picture along, and a review without it says so (${device})`);

    // Its review opens on the article, whatever came into the changeset first, with the message in view. The count is of every
    // change, and the button goes through them all: the changed sentence, then the picture's own fields.
    const changed = await article(`sentence-${tag}`, "Four huts in four days");
    const third = await newPicture(`hut-${tag}.png`);
    const asked = (await asDev("POST", "changesets", { title: "A hut more" })).id;
    await asDev("POST", `changesets/${asked}/entries`, { entry: third, from: "shared" });
    await asDev("PATCH", `entries/${changed.id}`, { changeset: asked, locale: "en", set: { summary: "One hut more than planned.", hero: third } });
    await asDev("POST", `changesets/${asked}/request-review`, { comment: "Please read the summary first." });
    await page.goto(`${host}/admin/changesets/${asked}`);
    await page.getByTestId("compare").waitFor({ timeout: 20_000 });
    const progress = async () => (/(\d+) of (\d+)/.exec((await page.getByTestId("compare-change-progress").first().textContent().catch(() => "")) ?? "") ?? []).slice(1).map(Number);
    await until(`the review doesn't begin at the first change (${device})`, async () => (await progress())[0] === 1);
    await page.waitForTimeout(1500);
    const message = page.getByText("Please read the summary first.").filter({ visible: true }).first();
    const seenAt = await message.boundingBox();
    if (seenAt === null || seenAt.y < 0 || seenAt.y + seenAt.height > page.viewportSize().height) fail(`the message isn't in view when the review opens (${device}): ${JSON.stringify(seenAt)}`);
    await shoot(page, `review-opens-${device}`);
    const [, total] = await progress();
    const entriesSeen = [];
    for (let n = 1; n <= total; n++) {
      if (n > 1) {
        await press(page.getByTestId("compare-next-change").filter({ visible: true }).first());
        await until(`the next change isn't ${n} of ${total} (${device})`, async () => (await progress())[0] === n && (await progress())[1] === total);
      }
      const at = new URL(page.url()).searchParams.get("entry") ?? changed.id;
      if (entriesSeen.at(-1) !== at) entriesSeen.push(at);
    }
    if (total < 3 || entriesSeen.join() !== [changed.id, third].join()) fail(`the review went through ${total} changes in ${entriesSeen.join(", ")}, not the article ${changed.id} and then the picture ${third} (${device})`);
    if (!(await page.getByTestId("compare-next-change").filter({ visible: true }).first().isDisabled())) fail(`there is something after the last change (${device})`);
    await asDev("POST", `changesets/${asked}/abandon`, {});
    ok(`a review opens on the article with its message in view, and goes through all ${total} changes (${device})`);

    // 4. An entry taken out of a scheduled changeset keeps its text, in the shared draft and under Carry on writing: a correction of
    // a published article, and one made in the changeset. The rest is scheduled as it was.
    const asPerson = caller(host, await sessionToken(page));
    const [kept, rest] = [await article(`corrected-${tag}`), await article(`stays-${tag}`, "Three huts in three days")];
    const planned = (await asPerson("POST", "changesets", { title: "Next week" })).id;
    await asPerson("PATCH", `entries/${kept.id}`, { changeset: planned, locale: "en", set: { summary: "Up at four, not five." } });
    await asPerson("PATCH", `entries/${rest.id}`, { changeset: planned, locale: "en", set: { summary: "Home by dark." } });
    const night = "A night in the hut";
    const made = (await asPerson("POST", "entries", { type: "article", site: "main", locale: "en", changeset: planned, fields: { slug: `kept-made-${tag}`, heading: night, publishedOn: "2026-12-14", body: md("The stove was still warm.") } })).entry.id;
    const publishAt = new Date(Date.now() + 7 * 24 * 3600_000).toISOString();
    await asDev("POST", `changesets/${planned}/schedule`, { publishAt });
    const takeOut = page.getByTestId("take-out-dialog");
    for (const [entry, title] of [[kept.id, kept.title], [made, night]]) {
      await page.goto(`${host}/admin/changesets/${planned}`);
      await page.getByTestId("compare").waitFor({ timeout: 20_000 });
      if (device === "phone") await press(page.getByTestId("review-open-panel"));
      await press(page.getByTestId("compare-entry-pick").filter({ hasText: title }).first());
      if (device === "phone" && !(await page.getByTestId("review-take-out").first().isVisible())) await press(page.getByTestId("review-open-panel"));
      await press(page.getByRole("button", { name: `Remove ${title} from schedule` }));
      await takeOut.getByTestId("take-out-confirm").and(page.locator(":enabled")).waitFor({ timeout: 15_000 }).catch(async () => fail(`the entry can't be taken out (${device}): ${await takeOut.innerText()}`));
      if (!(await takeOut.getByTestId("edits-keep").locator("input").isChecked())) fail(`keeping the edits isn't what is chosen (${device})`);
      if (entry === kept.id) {
        await check(page, p.errors, `taking an entry out, its edits kept (${device})`, { strict: true });
        await shoot(page, `take-out-keep-${device}`);
        await press(takeOut.getByTestId("edits-discard"));
        await takeOut.getByTestId("take-out-confirm").filter({ hasText: "Remove and discard" }).waitFor({ timeout: 5_000 });
        await page.waitForTimeout(400);
        await shoot(page, `take-out-throw-away-${device}`);
        await press(takeOut.getByTestId("edits-keep"));
      }
      await press(takeOut.getByTestId("take-out-confirm"));
      await takeOut.waitFor({ state: "detached", timeout: 20_000 }).catch(async () => fail(`taking the entry out stopped (${device}): ${await takeOut.innerText()}`));
    }
    const left = await asDev("GET", `changesets/${planned}`);
    if (left.state !== "scheduled" || Date.parse(left.publishAt) !== Date.parse(publishAt) || left.entries.length !== 1 || left.entries[0].id !== rest.id) fail(`after taking two out the changeset is ${left.state} for ${left.publishAt} with ${left.entries.length} entries (${device})`);
    const [corrected, alone] = [await asDev("GET", `entries/${kept.id}?locale=en`), await asDev("GET", `entries/${made}?locale=en`)];
    if (corrected.fields.summary !== "Up at four, not five.") fail(`the correction is gone from the shared draft (${device}): ${corrected.fields.summary}`);
    if (alone.sys.status !== "unpublished" || alone.fields.heading !== night || !JSON.stringify(alone.fields.body).includes("The stove was still warm.")) fail(`the article made in the changeset lost its text (${device}): ${JSON.stringify(alone.fields).slice(0, 300)}`);
    await page.goto(`${host}/admin`);
    if (device === "phone" && !(await page.getByTestId("panel-tab-today").isVisible())) await press(page.getByTestId("panel-toggle"));
    await press(page.getByTestId("panel-tab-today"));
    for (const id of [kept.id, made]) await page.getByTestId("today-section-writing").locator(`.today-link[href*="${id}"]`).waitFor({ timeout: 15_000 }).catch(() => fail(`an entry taken out isn't under Carry on writing (${device})`));
    await shoot(page, `carry-on-writing-${device}`);
    ok(`an entry taken out of a schedule keeps its text and is under Carry on writing (${device})`);
    await p.context.close();
  }
  return written;
}

/**
 * The admin on a phone, by touch and with a simulated keyboard: a writer's jobs one after another (a page found in the
 * tree and with Find, its heading, picture and long text changed on the page, All fields kept while the phone is turned,
 * translated, published, sent for approval, a question of the assistant's answered, a changeset sent back and one read
 * side by side and approved, an image found in the library). At each stop the bar is one row at 390 px and at most two at
 * 320, nothing to press is lower or narrower than 44 px, and what is typed in is over the keyboard. At 320 px in
 * Norwegian and dark, and on its side, the same frame. Runs with the assistant's host. Screenshots in phone.
 */
export async function phoneFlow({ browser, host, storageState, out, dev, passkeys }) {
  mkdirSync(out, { recursive: true });
  const written = [];
  const asDev = caller(host, dev);
  const { open, check, shoot, until, changesetOf, waitState } = flowKit({ browser, host, out, asDev, written });
  const tag = Date.now().toString(36);
  const KEYS = 320;
  const picture = async (name, alt, seed) => {
    const blob = await upload(host, dev, name, orchard(480, 320, seed));
    const id = (await asDev("POST", "entries", { type: "image", locale: "en", fields: { blob: { sha256: blob.sha256, name }, alt } })).entry.id;
    await asDev("POST", `entries/${id}/publish`, {});
    return id;
  };
  const [morning, evening] = [await picture(`morning-${tag}.png`, `The orchard in the morning ${tag}`, 1), await picture(`evening-${tag}.png`, `The orchard in the evening ${tag}`, 2)];
  const title = `Planting bulbs ${tag}`;
  const article = (
    await asDev("POST", "entries", {
      type: "article",
      site: "main",
      locale: "en",
      fields: { slug: `bulbs-${tag}`, heading: title, summary: "Tulips before the frost.", publishedOn: "2026-12-14", hero: morning, body: md("Plant tulips in October or November.\n\nWater them once, then leave them until spring.") },
    })
  ).entry.id;
  await asDev("POST", `entries/${article}/publish`, {});
  const read = () => asDev("GET", `entries/${article}?locale=en`);
  const spare = (await asDev("POST", "entries", { type: "landingPage", site: "main", locale: "en", parent: (await asDev("GET", "entries?type=landingPage&site=main&limit=50")).items.find((i) => i.url === "/").id, fields: { slug: `old-${tag}`, heading: `Old page ${tag}`, summary: "Out of date." } })).entry.id;
  await asDev("POST", `entries/${spare}/publish`, {});

  const start = async (options = {}) => {
    const p = await open({ storageState, device: "phone", ...options });
    await p.context.addInitScript(onScreenKeyboard);
    return p;
  };
  const keyboard = (page, px) => page.evaluate((under) => window.__keyboard(under), px);
  /** Everything there is to press is at least 44 px each way, and in the window. */
  const thumbs = async (page, where) => {
    await page.waitForTimeout(350);
    const small = await page.evaluate(() =>
      [...document.querySelectorAll('a[href], button, input:not([type="hidden"]), select, textarea, [role="tab"], [role="menuitem"], [role="option"]')].flatMap((el) => {
        const box = el.getBoundingClientRect();
        if (box.width <= 2 || box.height <= 2 || box.bottom <= 0 || box.top >= innerHeight || el.closest('[inert], [hidden], .ProseMirror, [style*="clip"]')) return [];
        const middle = document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2);
        if (middle && !el.contains(middle) && !middle.contains(el)) return [];
        // Pressed through its label, through an area of its own around it, or a handle that is as wide as the screen.
        const label = el.matches('input[type="checkbox"], input[type="radio"]') ? (el.closest("label")?.getBoundingClientRect() ?? box) : box;
        const more = getComputedStyle(el, "::after");
        const around = more.position === "absolute" && more.content !== "none" ? [parseFloat(more.width), parseFloat(more.height)] : [0, 0];
        const [width, height] = [Math.max(label.width, around[0]), Math.max(label.height, around[1])];
        if (el.matches(".field-drawer-handle")) return [];
        return width < 43.5 || height < 43.5 ? [`${el.dataset.testid ?? el.className} "${(el.getAttribute("aria-label") ?? el.textContent ?? "").trim().slice(0, 30)}" ${Math.round(width)}x${Math.round(height)}`] : [];
      }),
    );
    if (small.length > 0) fail(`${where}: too small for a thumb: ${small.join("; ")}`);
    await noSidewaysScroll(page, where);
  };
  /** The bar in so many rows at most, whole in what can be seen, its name readable. */
  const barHolds = async (page, rows, where) => {
    const read = () => page.evaluate(() => {
      const el = document.querySelector('[data-testid="bar"]');
      const box = el.getBoundingClientRect();
      const out = [...el.querySelectorAll("button, a")].filter((b) => { const r = b.getBoundingClientRect(); return r.width > 2 && (r.left < -1 || r.right > innerWidth + 1); }).length;
      return { height: Math.round(box.height), bottom: Math.round(box.bottom), floor: Math.round(visualViewport.offsetTop + visualViewport.height), out, name: Math.round(el.querySelector(".crumb-current")?.getBoundingClientRect().width ?? 0) };
    });
    let bar;
    await until(() => `${where}: the bar doesn't hold its parts in ${rows} row${rows === 1 ? "" : "s"}: ${JSON.stringify(bar)}`, async () => {
      bar = await read();
      return bar.height <= (rows === 1 ? 62 : 104) && Math.abs(bar.bottom - bar.floor) <= 1 && bar.out === 0 && bar.name >= 40;
    }, 20);
  };
  /** Over the on-screen keyboard, whole. */
  const seen = async (page, locator, where) => {
    let box;
    await until(() => `${where}: it isn't in view: ${JSON.stringify(box)}`, async () => {
      box = await locator.evaluate((el) => { const r = el.getBoundingClientRect(); return { top: Math.round(r.top), bottom: Math.round(r.bottom), from: visualViewport.offsetTop, floor: visualViewport.offsetTop + visualViewport.height }; });
      return box.top >= box.from - 1 && box.bottom <= box.floor + 1;
    }, 20);
  };
  const frame = (page) => page.frameLocator('[data-testid="preview-frame"]');
  const ready = (page) => page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 }).catch(() => fail("the page on the phone didn't load"));
  const panel = async (page, tab) => {
    await page.getByTestId("panel-toggle").tap();
    await page.getByTestId("panel").waitFor({ timeout: 5_000 });
    await page.getByTestId(`panel-tab-${tab}`).tap();
  };
  const menu = async (page, item) => {
    await page.getByTestId("editor-more").tap();
    await page.getByTestId(item).tap();
  };
  const panelGone = (page, what) => page.getByTestId("panel").waitFor({ state: "hidden", timeout: 10_000 }).catch(() => fail(`the panel stayed over the page after ${what}`));

  const p = await start({ passkeys });
  const { page } = p;

  // 1. Finding a page: in the tree, then with Find over the keyboard.
  await page.goto(`${host}/admin/content`);
  await page.getByTestId("bar").waitFor({ timeout: 15_000 });
  await panel(page, "site");
  await panelRow(page, "About us").waitFor({ timeout: 15_000 });
  await thumbs(page, "the panel's Site tab");
  await panelRow(page, "About us").tap();
  await page.waitForURL(/\/admin\/entries\//, { timeout: 15_000 });
  await panelGone(page, "a page was picked in the tree");
  await ready(page);
  await barHolds(page, 1, "a page at 390 px");
  await thumbs(page, "a page being read");
  await panel(page, "site");
  await page.getByTestId("palette-input").tap();
  await keyboard(page, KEYS);
  await page.getByTestId("palette-input").fill(title);
  const hit = page.getByTestId("palette").getByRole("option").filter({ hasText: title }).first();
  await hit.waitFor({ timeout: 15_000 }).catch(() => fail("Find on a phone didn't find the article"));
  await seen(page, hit, "Find's first result over the keyboard");
  await shoot(page, "find-keyboard-en-light");
  await hit.tap();
  await page.waitForURL(new RegExp(article), { timeout: 15_000 });
  await panelGone(page, "a page was picked in Find");
  await keyboard(page, 0);
  await ready(page);
  ok("on a phone a page is found in the tree and with Find over the keyboard, and the panel gives way to it");

  // 2. The heading on the page.
  await page.goto(`${host}/admin/entries/${article}?locale=en&mode=browse`);
  await ready(page);
  await page.getByTestId("editor-mode-edit").tap();
  const site = frame(page);
  const surface = page.getByTestId("field-surface");
  await site.locator("html[data-aronia-overlay]").waitFor({ timeout: 15_000 }).catch(() => {});
  /** Taps a region until its field opens: the page hears which fields there are a moment after the mode changed. */
  const openField = async (region, name) => {
    await region.scrollIntoViewIfNeeded();
    await until(`a tap opened no field for ${name}`, async () => {
      if ((await page.getByRole("dialog", { name, exact: true }).count()) === 1) return true;
      await region.tap();
      return page.getByRole("dialog", { name, exact: true }).waitFor({ timeout: 1_500 }).then(() => true, () => false);
    }, 10);
  };
  await openField(site.locator("h1").first(), "Heading");
  const heading = surface.locator("input, textarea").first();
  await heading.tap();
  await keyboard(page, KEYS);
  await heading.fill(`${title} in autumn`);
  await seen(page, heading, "the heading being typed");
  await seen(page, page.getByTestId("field-surface-done"), "Done over the keyboard");
  await until("the heading's region isn't in view over its drawer", async () => {
    const [region, drawer] = [await site.locator("h1").first().boundingBox(), await surface.boundingBox()];
    return region.y >= -1 && region.y + Math.min(region.height, 40) <= drawer.y + 1;
  }, 20);
  await thumbs(page, "the heading's drawer");
  await shoot(page, "heading-keyboard-en-light");
  await until("the heading typed on the phone was never saved", async () => (await read()).fields.heading === `${title} in autumn`);
  await page.getByTestId("field-surface-done").tap();
  await surface.waitFor({ state: "detached", timeout: 5_000 });
  await keyboard(page, 0);
  await barHolds(page, 1, "after the keyboard");

  // 3. Its picture.
  await openField(site.locator("figure.lead-image"), "Lead image");
  await surface.getByRole("button", { name: /^(Change|Choose|Replace)/ }).first().tap();
  const picker = page.getByTestId("entry-picker");
  await picker.getByTestId("asset-grid").waitFor({ timeout: 15_000 });
  // Back closes the picker, and the field, the page and its address stay.
  const address = page.url();
  await page.evaluate(() => history.back());
  await picker.waitFor({ state: "detached", timeout: 5_000 }).catch(() => fail("Back didn't close the picker"));
  await until("Back in the picker left the page", () => page.url() === address, 20);
  await surface.getByRole("button", { name: /^(Change|Choose|Replace)/ }).first().tap();
  await picker.getByTestId("asset-grid").waitFor({ timeout: 15_000 });
  await picker.getByTestId("list-filters").tap();
  await picker.getByTestId("asset-search").tap();
  await keyboard(page, KEYS);
  await picker.getByTestId("asset-search").fill(`evening ${tag}`);
  await picker.getByTestId("asset-search").press("Enter");
  const choice = picker.getByTestId("asset-grid").getByRole("button", { name: new RegExp(`evening ${tag}`) }).first();
  await choice.waitFor({ timeout: 15_000 }).catch(() => fail("the picker on a phone didn't find the picture"));
  await until("the picker isn't over the keyboard", () => picker.evaluate((el) => el.getBoundingClientRect().bottom <= visualViewport.height + 1), 20);
  await thumbs(page, "the picture's picker");
  await shoot(page, "picture-keyboard-en-light");
  await choice.tap();
  await seen(page, picker.getByTestId("picker-use"), "Use picture over the keyboard");
  await picker.getByTestId("picker-use").tap();
  await keyboard(page, 0);
  await until("the picture chosen on the phone was never saved", async () => (await read()).fields.hero?.id === evening);
  await page.getByTestId("field-surface-done").tap();
  await surface.waitFor({ state: "detached", timeout: 5_000 });

  // 4. A long text.
  await openField(site.locator(".article .body p").first(), "Text");
  const text = surface.locator(".ProseMirror");
  await text.tap();
  await keyboard(page, KEYS);
  await page.keyboard.press("Control+End");
  await page.keyboard.type(" The smallest go in last, near the path.", { delay: 5 });
  await shoot(page, "text-keyboard-en-light");
  await until("the text typed on the phone was never saved", async () => JSON.stringify((await read()).fields.body).includes("near the path"));
  await page.getByTestId("field-surface-done").tap();
  await surface.waitFor({ state: "detached", timeout: 5_000 });
  await keyboard(page, 0);
  ok("the heading, the picture and the text are changed on the page, each over the keyboard with Done in view");

  // 5. All fields, turned on its side and back with something half typed: the same field, its text and the focus stay.
  await menu(page, "editor-drawer-toggle");
  const drawer = page.getByTestId("editor-drawer");
  await drawer.waitFor({ timeout: 5_000 });
  await barHolds(page, 1, "All fields");
  const summary = drawer.locator('[data-path="summary"]').locator("textarea, input").first();
  await summary.tap();
  await keyboard(page, KEYS);
  await seen(page, summary, "the summary being typed in All fields");
  await barHolds(page, 1, "All fields with the keyboard up");
  await shoot(page, "all-fields-keyboard-en-light");
  await summary.fill("Tulips and crocuses");
  await page.evaluate(() => { document.querySelector('[data-testid="editor-form"], form.editor-form').__same = true; document.querySelector('[data-testid="preview-frame"]').__same = true; });
  await keyboard(page, 0);
  for (const [width, height] of [[844, 390], [390, 844], [1100, 844], [390, 844]]) {
    await page.setViewportSize({ width, height });
    await page.waitForTimeout(400);
    const kept = await page.evaluate(() => ({ form: document.querySelector("form.editor-form")?.__same === true, frame: document.querySelector('[data-testid="preview-frame"]')?.__same === true, focus: document.activeElement?.closest("[data-path]")?.getAttribute("data-path") ?? null }));
    if (!kept.form || !kept.frame || kept.focus !== "summary" || !(await drawer.isVisible()) || (await summary.inputValue()) !== "Tulips and crocuses") fail(`turned to ${width}x${height}, the phone lost what was open: ${JSON.stringify(kept)}`);
    if (height === 390) {
      await barHolds(page, 1, "on its side");
      await shoot(page, "all-fields-side-en-light");
    }
  }
  await until("what was typed before the turn was never saved", async () => (await read()).fields.summary === "Tulips and crocuses");
  await page.getByTestId("editor-drawer-close").tap();
  await drawer.waitFor({ state: "hidden", timeout: 5_000 });
  await until("closing All fields left the focus nowhere", () => page.evaluate(() => document.activeElement !== null && document.activeElement !== document.body), 20);
  ok("All fields keeps its field, what is typed and the focus while the phone is turned and past the breakpoint");

  // 6. Translating a page. (An article in Norwegian couldn't go out: the news page it is under is in English only.)
  await page.goto(`${host}/admin/entries/${spare}?locale=en&mode=browse`);
  await page.getByTestId("editor-more").tap();
  await thumbs(page, "the bar's menu");
  await shoot(page, "menu-en-light");
  await page.getByTestId("locale-switcher").tap();
  await page.getByTestId("bar-menu-back").waitFor({ timeout: 5_000 });
  await page.getByRole("menuitem", { name: /Add Norwegian/ }).tap();
  await page.getByTestId("add-locale").getByRole("button", { name: /^Add Norwegian/ }).tap();
  await page.waitForURL(/locale=nb/, { timeout: 15_000 });
  await menu(page, "editor-menu-mode-translate");
  await page.getByTestId("translation-bar").waitFor({ timeout: 10_000 }).catch(() => fail("Translate in the menu didn't start translating"));
  await barHolds(page, 1, "translating");
  const norwegian = page.locator('form.editor-form [data-path="heading"]').locator("input, textarea").first();
  await norwegian.tap();
  await keyboard(page, KEYS);
  await norwegian.fill("Løk i jorda om høsten");
  await seen(page, norwegian, "the translation being typed");
  await barHolds(page, 1, "translating with the keyboard up");
  await shoot(page, "translate-keyboard-en-light");
  await until("the translation was never saved", async () => (await asDev("GET", `entries/${spare}?locale=nb`)).fields.heading === "Løk i jorda om høsten");
  await keyboard(page, 0);
  await page.getByTestId("editor-mode-translate").tap();
  await page.getByTestId("translation-bar").waitFor({ state: "hidden", timeout: 10_000 }).catch(() => fail("the lit mode's button didn't end translating"));
  ok("a page is translated from the bar's menu, and the mode's button goes back to the page");

  // 7. Publishing, then asking for approval of the next edit.
  await page.goto(`${host}/admin/entries/${article}?locale=en&mode=browse`);
  await page.getByTestId("editor-publish").tap({ timeout: 20_000 });
  const dialog = page.getByTestId("publish-entry");
  await dialog.getByTestId("publish-confirm").and(page.locator(":enabled")).waitFor({ timeout: 15_000 });
  await seen(page, dialog.getByTestId("publish-confirm"), "Publish in its dialog");
  await thumbs(page, "the publish dialog");
  await check(page, p.errors, "the publish dialog on a phone", { strict: true });
  await shoot(page, "publish-en-light");
  await dialog.getByTestId("publish-confirm").tap();
  await until("the article wasn't published from the phone", async () => (await read()).sys.status === "published");
  await asDev("PATCH", `entries/${article}`, { locale: "en", target: "shared", set: { summary: "Tulips, crocuses and patience." } });
  await page.reload();
  await page.getByTestId("editor-publish").tap({ timeout: 20_000 });
  await dialog.getByTestId("publish-ask").and(page.locator(":enabled")).tap({ timeout: 15_000 });
  const note = dialog.locator("textarea").first();
  if (await note.isVisible()) {
    await note.tap();
    await keyboard(page, KEYS);
    await note.fill("Please read the summary.");
    await seen(page, note, "the note to the reviewer");
    await seen(page, dialog.getByTestId("publish-request-confirm"), "the request's button over the keyboard");
    await shoot(page, "ask-keyboard-en-light");
    await keyboard(page, 0);
  }
  await dialog.getByTestId("publish-request-confirm").tap();
  let asked;
  await until("asking for approval made no changeset in review", async () => {
    asked = (await asDev("GET", "changesets?state=in_review&limit=50")).items.map((c) => c.id);
    for (const id of asked) if ((await changesetOf(id)).entries.some((e) => e.id === article)) return (asked = id);
    return false;
  });
  ok("the article is published from the phone, and the next edit is sent for approval");

  // 8. The assistant's question, seen on the panel's button.
  await page.goto(`${host}/admin/entries/${article}?locale=en&mode=browse`);
  await ready(page);
  await until("the panel's button doesn't say how many wait for the person", async () => /\d+ waiting for you/.test((await page.getByTestId("panel-toggle").getAttribute("aria-label")) ?? ""), 40);
  if (!(await page.getByTestId("panel-waiting").isVisible())) fail("the number of what waits doesn't show on the panel's button");
  await panel(page, "assistant");
  const box = page.getByTestId("assistant-box");
  await box.tap();
  await keyboard(page, KEYS);
  await box.fill(`Delete the entry ${spare}`);
  await seen(page, page.getByTestId("assistant-send"), "the assistant's Send over the keyboard");
  await shoot(page, "assistant-keyboard-en-light");
  await page.getByTestId("assistant-send").tap();
  await keyboard(page, 0);
  await page.getByTestId("panel-close").tap();
  await until("the panel's button doesn't say that the assistant waits", async () => ((await page.getByTestId("panel-toggle").getAttribute("aria-label")) ?? "").endsWith("Waiting for your answer."), 120);
  await shoot(page, "assistant-waits-en-light");
  await page.getByTestId("panel-toggle").tap();
  const decline = page.getByTestId("assistant-confirm").getByTestId("assistant-decline");
  await decline.waitFor({ timeout: 10_000 }).catch(() => fail("the panel didn't open at the tab it was left on, with the question"));
  await thumbs(page, "the assistant's question");
  await decline.tap();
  await until("the assistant's question stayed after its answer", async () => (await page.getByTestId("assistant-confirm").getByTestId("assistant-decline").count()) === 0, 80);
  await page.getByTestId("panel-close").tap();
  ok("the panel's button says what waits; the assistant is asked and answered with the keyboard up and down");

  // 9. A review: sides and steps under the thumb, sent back with a note.
  await page.goto(`${host}/admin/changesets/${asked}`);
  await page.getByTestId("compare").waitFor({ timeout: 20_000 });
  await barHolds(page, 1, "a review");
  await page.getByTestId("compare-next-change").waitFor({ timeout: 15_000 });
  await thumbs(page, "a review");
  await page.getByTestId("compare-side-before").tap();
  await until("Before didn't swap the side", async () => (await page.getByTestId("compare-frame-after").getAttribute("data-hidden")) === "true", 40);
  await page.getByTestId("compare-side-after").tap();
  await until("After didn't swap the side back", async () => (await page.getByTestId("compare-frame-before").getAttribute("data-hidden")) === "true", 40);
  const strip = await page.locator(".review-thumb").boundingBox();
  const barTop = (await page.getByTestId("bar").boundingBox()).y;
  if (Math.abs(strip.y + strip.height - barTop) > 1) fail(`the steps aren't right over the bar: ${JSON.stringify({ strip, barTop })}`);
  await check(page, p.errors, "a review on a phone", { strict: true });
  await shoot(page, "review-en-light");
  await reviewAct(page, "compare-reject");
  const back = page.getByRole("dialog").getByRole("textbox");
  await back.tap();
  await keyboard(page, KEYS);
  await back.fill("Say when to plant them.");
  await seen(page, back, "the note that sends it back");
  await seen(page, page.getByTestId("compare-reject-submit"), "Send back over the keyboard");
  await shoot(page, "send-back-keyboard-en-light");
  await page.getByTestId("compare-reject-submit").tap();
  await keyboard(page, 0);
  await waitState(asked, "open", "after sending it back from the phone");
  ok("a review swaps its sides with one press over the bar, and goes back with a note written over the keyboard");

  // 10. The same one asked again, read in the panel and approved.
  await asDev("POST", `changesets/${asked}/request-review`, {});
  await page.reload();
  await page.getByTestId("review-open-panel").tap({ timeout: 20_000 });
  await page.getByTestId("review-panel").waitFor({ timeout: 10_000 });
  await thumbs(page, "the review's panel");
  await shoot(page, "review-panel-en-light");
  await page.getByTestId("panel-close").tap();
  await until("the review's button didn't get the focus back", () => page.evaluate(() => ["review-open-panel", "panel-toggle"].includes(document.activeElement?.getAttribute("data-testid") ?? "")), 20);
  await pressApprove(page);
  const outcome = await Promise.race([page.waitForURL(/\/auth\/step-up/, { timeout: 15_000 }).then(() => "step-up"), page.getByTestId("compare-done").waitFor({ timeout: 15_000 }).then(() => "approved")]);
  if (outcome === "step-up") await page.getByRole("button", { name: "Confirm with your passkey" }).tap();
  await waitState(asked, "approved", "after approving on the phone");
  ok("the changeset is read in the panel and approved from the bar");

  // 11. An image in the library.
  await page.goto(`${host}/admin/`);
  await panel(page, "site");
  await page.getByTestId("panel").getByRole("link", { name: "Media" }).tap();
  await page.waitForURL(/\/admin\/assets/, { timeout: 15_000 });
  await panelGone(page, "Media was picked");
  await page.getByTestId("list-filters").tap();
  const search = page.getByTestId("asset-search");
  await search.tap();
  await keyboard(page, KEYS);
  await search.fill(`morning ${tag}`);
  await search.press("Enter");
  await panelGone(page, "Enter in the library's search");
  const card = page.getByTestId("asset-card").filter({ hasText: `morning ${tag}` }).first();
  await card.waitFor({ timeout: 15_000 });
  await keyboard(page, 0);
  await thumbs(page, "the library");
  await card.tap();
  await page.waitForURL(new RegExp(morning), { timeout: 15_000 });
  await page.getByTestId("bar").waitFor();
  await barHolds(page, 1, "an image");
  await check(page, p.errors, "an image on a phone", { strict: true });
  await p.context.close();
  ok("an image is found in the library and opened");

  // 12. The smallest phone, in Norwegian and dark, and a phone on its side.
  await asDev("PATCH", `entries/${article}`, { locale: "en", target: "shared", set: { summary: "Tulips in the ground before the frost." } }).catch(() => {});
  for (const [name, viewport, rows] of [["320", { width: 320, height: 640 }, 2], ["side", { width: 844, height: 390 }, 1]]) {
    const s = await start({ device: undefined, viewport, touch: true, lang: "nb", theme: "dark" });
    await s.page.goto(`${host}/admin/entries/${article}?locale=en&mode=edit`);
    await ready(s.page);
    await barHolds(s.page, rows, `a page (${name}, nb)`);
    await thumbs(s.page, `a page (${name}, nb)`);
    await check(s.page, s.errors, `a page (${name}, nb, dark)`, { strict: true });
    await shoot(s.page, `page-nb-dark-${name}`);
    await s.page.getByTestId("editor-more").tap();
    await thumbs(s.page, `the bar's menu (${name}, nb)`);
    await s.page.keyboard.press("Escape");
    await panel(s.page, "today");
    await thumbs(s.page, `the panel (${name}, nb)`);
    await shoot(s.page, `panel-nb-dark-${name}`);
    await s.page.goto(`${host}/admin/changesets/${asked}`);
    await s.page.getByTestId("compare").waitFor({ timeout: 20_000 });
    await barHolds(s.page, 1, `a review (${name}, nb)`);
    await thumbs(s.page, `a review (${name}, nb)`);
    await check(s.page, s.errors, `a review (${name}, nb, dark)`, { strict: true });
    await shoot(s.page, `review-nb-dark-${name}`);
    await s.context.close();
  }
  ok("at 320 px in Norwegian and dark the bar has at most two rows, one in a review, and one on a phone's side");

  // 13. Low windows, with the browser's own bars taken off a phone on its side: what is typed in is in sight over the
  // keyboard, and everything in the review's strip can be pressed.
  /** How many pixels of a control, down its left side, are drawn over everything else and over the keyboard. */
  const drawn = (locator) =>
    locator.evaluate((el) => {
      const box = el.getBoundingClientRect();
      let rows = 0;
      for (let y = Math.max(0, Math.ceil(box.top)); y < Math.min(box.bottom, visualViewport.offsetTop + visualViewport.height); y++) if (el.contains(document.elementFromPoint(box.left + 20, y))) rows++;
      return rows;
    });
  const LINE = 24;
  const inSight = async (locator, where) => {
    let rows;
    await until(() => `${where}: ${rows} px of what is typed in are in sight`, async () => (rows = await drawn(locator)) >= LINE, 12);
  };
  for (const [width, height] of [[660, 320], [568, 320], [844, 390]]) {
    const s = await start({ device: undefined, viewport: { width, height }, touch: true });
    const at = `${width}x${height}`;
    await s.page.goto(`${host}/admin/entries/${article}?locale=en&mode=edit`);
    await ready(s.page);
    await openDrawer(s.page);
    const typed = s.page.locator('.editor-drawer [data-path="heading"]').locator("input, textarea").first();
    for (const keys of [0, 150, 200]) {
      await keyboard(s.page, 0);
      await typed.tap();
      await keyboard(s.page, keys);
      await s.page.keyboard.press("End");
      await inSight(typed, `All fields at ${at} with ${keys} px of keyboard`);
      if (keys === 200) await shoot(s.page, `low-all-fields-${at}`);
    }
    await keyboard(s.page, 0);
    await s.page.getByTestId("editor-drawer-close").tap();
    const one = s.page.getByTestId("field-surface");
    const top = frame(s.page).locator("h1").first();
    await until(`a tap opened no field at ${at}`, async () => {
      await top.tap();
      return one.waitFor({ timeout: 1_500 }).then(() => true, () => false);
    }, 10);
    const single = one.locator("input, textarea").first();
    await single.tap();
    for (const keys of [150, 200]) {
      await keyboard(s.page, keys);
      await inSight(single, `the heading's drawer at ${at} with ${keys} px of keyboard`);
      if ((await drawn(s.page.getByTestId("field-surface-done"))) < 40) fail(`Done can't be pressed at ${at} with ${keys} px of keyboard`);
    }
    await shoot(s.page, `low-field-${at}`);
    await s.page.getByTestId("field-surface-done").tap();
    await keyboard(s.page, 0);
    await panel(s.page, "site");
    const find = s.page.getByTestId("palette-input");
    await find.tap();
    await keyboard(s.page, 200);
    await s.page.keyboard.type("bulbs", { delay: 30 });
    await s.page.getByTestId("palette").getByRole("option").first().waitFor({ state: "attached", timeout: 15_000 });
    await inSight(find, `Find at ${at}`);

    await s.page.goto(`${host}/admin/changesets/${asked}`);
    await s.page.getByTestId("review-thumb").waitFor({ timeout: 20_000 });
    const strip = async (where) => {
      const covered = await s.page.evaluate(() =>
        [...document.querySelectorAll(".review-thumb button")].flatMap((el) => {
          const box = el.getBoundingClientRect();
          const over = document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2);
          return el.contains(over) ? [] : [`${el.dataset.testid} under ${over?.className}`];
        }),
      );
      if (covered.length > 0) fail(`${where} at ${at}: the strip can't be pressed: ${covered.join("; ")}`);
    };
    for (const [button, value] of [["compare-side-before", "Before"], ["compare-side-after", "After"], ["compare-view-text", "Text"]]) {
      await s.page.getByTestId(button).tap({ timeout: 5_000 }).catch(() => fail(`${value} can't be pressed at ${at}`));
      await until(`${value} wasn't chosen at ${at}`, async () => (await s.page.getByTestId(button).getAttribute("aria-checked")) === "true", 20);
      await s.page.waitForTimeout(300);
      await strip(value);
      await keyboard(s.page, 150);
      await s.page.waitForTimeout(150);
      await strip(`${value} with a keyboard`);
      await keyboard(s.page, 0);
      if (button === "compare-side-after") await shoot(s.page, `low-review-${at}`);
    }
    await s.context.close();
  }
  ok("in windows 320 px low the field typed in is in sight over the keyboard, and the review's strip can be pressed");

  // 14. iOS moves its view down to an input: the bar stands on the keyboard there too.
  const moved = await start();
  await moved.page.goto(`${host}/admin/entries/${article}?locale=en&mode=edit`);
  await ready(moved.page);
  for (const top of [0, 210, 320]) {
    await moved.page.evaluate(([px, down]) => window.__keyboard(px, down), [KEYS, top]);
    await barHolds(moved.page, 1, `the view moved ${top} px down`);
  }
  await moved.context.close();

  // A window that only gets lower lays its bar out as one that opened that low.
  const lower = await start({ device: undefined, viewport: { width: 900, height: 800 }, touch: true });
  await lower.page.goto(`${host}/admin/changesets/${asked}`);
  await lower.page.getByTestId("review-thumb").or(lower.page.getByTestId("compare")).first().waitFor({ timeout: 20_000 });
  const barSizeOf = () => lower.page.getByTestId("bar").getAttribute("data-size");
  const roomy = await barSizeOf();
  await lower.page.setViewportSize({ width: 900, height: 450 });
  await until(`the bar kept its size (${roomy}) in a window that got lower`, async () => (await barSizeOf()) !== roomy, 20);
  await lower.context.close();

  // With text twice as large the review is no wider than the phone, and its main action is high enough for a thumb.
  for (const width of [390, 320]) {
    const large = await start({ device: undefined, viewport: { width, height: 844 }, touch: true });
    await large.page.goto(`${host}/admin/changesets/${asked}`);
    await large.page.getByTestId("review-thumb").waitFor({ timeout: 20_000 });
    await large.page.evaluate(() => document.documentElement.style.setProperty("font-size", "200%", "important"));
    // The bar measures itself when the window changes.
    await large.page.setViewportSize({ width, height: 843 });
    await until(`the review is wider than a ${width} px phone with text at 200 %`, () => large.page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), 20);
    const low = await large.page.evaluate(() => [...document.querySelectorAll(".bar-action > .button")].map((el) => Math.round(el.getBoundingClientRect().height)).filter((height) => height > 0 && height < 44));
    if (low.length > 0) fail(`the review's main action is ${low} px high on a ${width} px phone with text at 200 %`);
    await large.context.close();
  }

  // 15. A title in write mode holds one line, and the caret stays where a line break was put in.
  for (const [name, options] of [["desktop", { device: "desktop" }], ["phone", {}]]) {
    const w = await start(options);
    await writeMode(w.context);
    await w.page.goto(`${host}/admin/entries/${article}?locale=en&mode=edit`);
    const line = w.page.locator('[data-testid="write-document"] [data-path="heading"] textarea');
    await line.waitFor({ timeout: 20_000 }).catch(() => fail(`${name}: the article didn't open in write mode`));
    const was = await line.inputValue();
    const caret = "Planting bulbs".length;
    await line.focus();
    const put = () => line.evaluate((el, n) => el.setSelectionRange(n, n), caret);
    await put();
    await line.evaluate((el) => {
      const data = new DataTransfer();
      data.setData("text/plain", " at\nhome\n");
      // A script's paste puts nothing in by itself: what the browser would.
      if (el.dispatchEvent(new ClipboardEvent("paste", { clipboardData: data, bubbles: true, cancelable: true }))) document.execCommand("insertText", false, " at\nhome\n");
    });
    await w.page.keyboard.type(" now");
    await w.page.keyboard.press("Shift+Enter");
    await w.page.keyboard.type("!");
    const wanted = `${was.slice(0, caret)} at home now!${was.slice(caret)}`;
    if ((await line.inputValue()) !== wanted) fail(`${name}: after a line break in the title the typing went elsewhere: ${JSON.stringify(await line.inputValue())}, not ${JSON.stringify(wanted)}`);
    await until(`${name}: the title was never saved`, async () => (await read()).fields.heading === wanted);
    await line.fill(was);
    await until(`${name}: the title wasn't put back`, async () => (await read()).fields.heading === was);
    await w.context.close();
  }
  ok("the bar stands on the keyboard with the view moved down, and a line break in a title leaves the caret in its place");
  await asDev("POST", `changesets/${asked}/abandon`, {}).catch(() => {});
  await asDev("POST", `entries/${spare}/delete`, {}).catch(() => {});
  // 16. Two texts to decide between, an earlier version and an entry taken out of a schedule: each at three sizes, reached
  // from the bar and pressed with a thumb.
  const both = (await asDev("POST", "changesets", { title: `Later bulbs ${tag}` })).id;
  await asDev("PATCH", `entries/${article}`, { changeset: both, locale: "en", set: { heading: `Later bulbs ${tag}` } });
  await asDev("PATCH", `entries/${article}`, { locale: "en", target: "shared", set: { heading: `Early bulbs ${tag}` } });
  await asDev("POST", `entries/${article}/publish`, {});
  const later = (await asDev("POST", "changesets", { title: `Next month ${tag}` })).id;
  for (const slug of ["one", "two"]) {
    const added = (await asDev("POST", "entries", { type: "landingPage", site: "main", locale: "en", parent: (await asDev("GET", "entries?type=landingPage&site=main&limit=50")).items.find((e) => e.url === "/").id, changeset: later, fields: { slug: `${slug}-${tag}`, heading: `Page ${slug} ${tag}`, summary: "For next month." } })).entry.id;
    if (!added) fail("no page was made for the schedule");
  }
  await asDev("POST", `changesets/${later}/schedule`, { publishAt: new Date(Date.now() + 9 * 24 * 3600_000).toISOString() });
  const planned = (await changesetOf(later)).publishAt;
  for (const [name, viewport, rows, lang, theme] of [["390", { width: 390, height: 844 }, 1, "en", "light"], ["320", { width: 320, height: 640 }, 2, "nb", "dark"], ["side", { width: 844, height: 390 }, 1, "en", "light"]]) {
    const s = await start({ device: undefined, viewport, touch: true, lang, theme });
    // A decision, over the page.
    await s.page.goto(`${host}/admin/entries/${article}?locale=en&changeset=${both}&mode=browse`);
    await ready(s.page);
    await s.page.getByTestId("editor-decide").waitFor({ timeout: 15_000 }).catch(() => fail(`the bar has no way to the decision (${name})`));
    await barHolds(s.page, rows, `a decision in the bar (${name})`);
    await s.page.getByTestId("editor-decide").tap();
    // Over the page, or in the drawer where that stands beside it (a phone on its side).
    const marker = s.page.getByTestId("field-marker").filter({ visible: true }).first();
    await marker.waitFor({ timeout: 15_000 }).catch(() => fail(`the field to decide didn't open (${name})`));
    await thumbs(s.page, `a decision (${name})`);
    for (const choice of await marker.getByRole("button").all()) {
      await choice.scrollIntoViewIfNeeded();
      await seen(s.page, choice, `a decision's choice (${name})`);
      const high = (await choice.boundingBox()).height;
      if (high < 43.5) fail(`a decision's choice is ${high} px high (${name})`);
    }
    await check(s.page, s.errors, `a decision (${name})`, { strict: true });
    await shoot(s.page, `decide-${lang}-${theme}-${name}`);
    // An earlier version, from the menu.
    await s.page.goto(`${host}/admin/entries/${article}?locale=en&mode=browse`);
    await ready(s.page);
    await menu(s.page, "editor-menu-history");
    await s.page.getByTestId("history-pick").nth(2).waitFor({ timeout: 15_000 });
    await thumbs(s.page, `History (${name})`);
    await s.page.getByTestId("history-pick").nth(1).tap();
    const stage = s.page.getByTestId("version-stage");
    await stage.waitFor({ timeout: 15_000 });
    await s.page.getByTestId("version-bring-back").and(s.page.locator(":enabled")).waitFor({ timeout: 15_000 });
    await barHolds(s.page, rows, `an earlier version (${name})`);
    await thumbs(s.page, `an earlier version (${name})`);
    const next = s.page.getByTestId("review-thumb").getByTestId("compare-next-change");
    if ((await drawn(next)) < 40) fail(`the steps through an earlier version aren't in sight (${name})`);
    await check(s.page, s.errors, `an earlier version (${name})`, { strict: true });
    await shoot(s.page, `version-${lang}-${theme}-${name}`);
    await s.page.getByTestId("version-close").tap();
    await stage.waitFor({ state: "detached", timeout: 10_000 });
    // Out of a schedule.
    await s.page.goto(`${host}/admin/changesets/${later}`);
    await s.page.getByTestId("compare").waitFor({ timeout: 20_000 });
    await barHolds(s.page, 1, `a scheduled changeset (${name})`);
    await s.page.getByTestId("review-open-panel").tap();
    await s.page.getByTestId("review-take-out").first().tap();
    const takeOut = s.page.getByTestId("take-out-dialog");
    await takeOut.getByTestId("take-out-confirm").waitFor({ timeout: 15_000 });
    await seen(s.page, takeOut.getByTestId("take-out-confirm"), `the button that takes an entry out (${name})`);
    await thumbs(s.page, `taking an entry out (${name})`);
    await check(s.page, s.errors, `taking an entry out (${name})`, { strict: true });
    await shoot(s.page, `take-out-${lang}-${theme}-${name}`);
    if (name === "side") {
      await takeOut.getByTestId("take-out-confirm").tap();
      await takeOut.waitFor({ state: "detached", timeout: 20_000 }).catch(async () => fail(`the entry wasn't taken out on the phone: ${await takeOut.innerText()}`));
      const after = await changesetOf(later);
      if (after.state !== "scheduled" || after.publishAt !== planned || after.entries.length !== 1) fail(`after taking one out the changeset is ${after.state} for ${after.publishAt} with ${after.entries.length} entries`);
    }
    await s.context.close();
  }
  ok("at 390 and 320 px and on a phone's side a decision, an earlier version and taking an entry out of a schedule are reached and pressed");
  return written;
}
