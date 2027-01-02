#!/usr/bin/env node
// The website's docs figures, captured from the built admin demonstration (packages/admin/demo, `build:demo`): each
// shot opens a scene (demo/scenes.ts) in headless Chromium at a fixed time and size, saves a WebP, and finds its pins.
// A pin is a named element on the picture (the docs number it and say what it is), found by a Playwright selector when
// the shot is taken: a selector that doesn't find exactly one visible element fails the run, so a change to the admin that leaves a docs figure
// wrong stops the package's build rather than the docs going stale.
//
//   node scripts/admin-demo-shots.mjs <playwright dir> <demo dir>
//
// <playwright dir> holds playwright-core and its browsers (scripts/admin-demo-shots.sh installs them); <demo dir> is the
// demonstration build (artifacts/admin-demo). Writes <demo dir>/shots/<name>.webp, the same picture at each of WIDTHS
// as <name>-<width>w.webp, and <demo dir>/shots/shots.json:
//   { "version": 1, "shots": { "<name>": { "src": "shots/<name>.webp", "scene", "width", "height", "alt",
//     "sources": [{ "src": "shots/<name>-800w.webp", "width": 800 }, …, { "src": "shots/<name>.webp", "width": 2560 }],
//     "pins": { "<pin>": { "x", "y", "width", "height" } } } } }
// width and height are CSS pixels (the picture has twice as many); a pin is its element's box as fractions of them, so
// the docs choose where its number goes. sources are the picture's files by their width in pixels, the smallest first and
// src last, for the site's srcset. Every shot gets them: a new one needs only its entry in `shots`.
import { createReadStream, existsSync, mkdtempSync, renameSync, rmSync, writeFileSync } from "node:fs";
import { createServer } from "node:http";
import { extname, join, normalize, resolve, sep } from "node:path";
import { pathToFileURL } from "node:url";
import { quiet, trackNetwork } from "./quiet.mjs";

/** 2027-03-30, a Tuesday morning: the content's dates (April's talks, the March article) read as near. */
const NOW = new Date("2027-03-30T08:00:00Z");
const VIEWPORT = { width: 1280, height: 800 };
const SCALE = 2;
const QUALITY = 0.86;
/** The smaller files' widths in pixels: a phone's, the front page's at one pixel per CSS pixel, and the docs column's (up to 756px) at two. */
const WIDTHS = [800, 1280, 1600];

/**
 * Each shot: the scene it opens, an alt text, the pins (name → selector), and optionally a step before it's taken
 * (`click`, a selector) and an element to crop to (`clip`, a selector).
 */
const shots = {
  home: {
    scene: "home",
    alt: "The admin as it opens: Today in the panel, with what waits for your review, what you were writing and the requests in progress, beside the site's first page.",
    pins: { sections: '[data-testid="panel"]', workingIn: "button:has-text('Edits go to')", search: '[data-testid="panel-tab-site"]' },
  },
  tree: {
    scene: "tree",
    alt: "The site's pages in the panel, and beside it the page tree to organise them in, with their languages, whether they're on the site and who has them open.",
    click: '[data-testid="content-tree"] [role="row"][aria-label="News"] .tree-chevron',
    pins: { types: '[data-testid="also-on-site"]', newPage: '[data-testid="new-page"]', drag: '[data-testid="content-tree"] [aria-label="Drag Home"]', actions: '[data-testid="content-tree"] [aria-label="Actions for Home"]' },
  },
  editor: {
    scene: "editor",
    alt: "The article “A weekend in Bergen” in the request Spring issue: the page on the stage, every field in the drawer beside it, and the bar with the modes, the request and Publish.",
    pins: { workingIn: "button:has-text('Edits go to')", modes: '[data-testid="editor-mode"]', preview: '[data-testid="editor-canvas"]', fields: '[role="tablist"][aria-label="Fields, problems, and details"]', history: '[data-testid="editor-inspector-tab-history"]', publish: '[data-testid="editor-publish"]' },
  },
  write: {
    scene: "write",
    alt: "The article “A weekend in Bergen” in write mode: its heading, summary and text as one document, its slug and author as chips under the heading, and Edit chosen in the bar.",
    pins: { title: '[data-testid="write-document"] .form-field-title', chips: '[data-testid="write-chips"]', modes: '[data-testid="editor-mode"]', details: '[data-testid="editor-drawer-toggle"]' },
  },
  comments: {
    scene: "comments",
    alt: "The Comments tab beside the article “A weekend in Bergen”: the site's open comments by page, ticked for an agent to fix, and the commented words marked on the page with who wrote each comment.",
    click: '[data-testid="comments-button"]',
    pins: { tab: '[data-testid="panel-tab-comments"]', scope: ".comments-scope", ticks: '[data-comment$="-000000000001"] .checkbox-box', fix: '[data-testid="comments-copy"]', bar: '[data-testid="comments-button"]' },
  },
  compare: {
    scene: "compare",
    alt: "A request compared on its pages: the changed text of the article leading, word by word with the current change marked, beside the page with the changes outlined and the entries to review in the panel.",
    pins: { rail: '[data-testid="compare-rail"]', diff: '[data-testid="compare-diff"]', after: '[data-testid="compare-frame-after"]', next: '[data-testid="compare-next-reviewed"]' },
  },
  changesets: {
    scene: "changesets",
    alt: "The list of requests, filtered by whose they are, their state and their kind.",
    pins: { newChangeset: "button:has-text('New request')", filters: 'main >> text="All requests"', list: "main table" },
  },
  review: {
    scene: "review",
    alt: "A request in review: its entries with their changes in the panel, what publishing changes on the stage, and Approve in the bar.",
    pins: { entries: '[data-testid="compare-rail"]', diff: '[data-testid="compare-diff"]', decision: '[data-testid="compare-approve"]', publish: '[data-testid="review-more"]' },
  },
  media: {
    scene: "media",
    alt: "The asset library as a grid of images and files, with the search and the filters in the panel and Upload in the bar.",
    pins: { upload: '[data-testid="asset-upload"]', filters: '[data-testid="list-panel"]', view: 'button[aria-label="List"]', status: "ul[aria-label='Media'] > li:first-child >> text=Published" },
  },
  "media-list": {
    scene: "media-list",
    alt: "The asset library as a list, with each file's dimensions, size, status and last edit.",
    pins: { list: "main table" },
  },
  asset: {
    scene: "asset",
    alt: "An image large on the stage with its focal point set on it, and its alt text in the drawer.",
    pins: { altText: "main input[type=text]", focal: '[aria-label="Focal point"]', publish: '[data-testid="editor-nothing"]' },
  },
  redirects: {
    scene: "redirects",
    alt: "The Redirects view with an address looked up: the two redirects on the way to the page it ends at, above the list of the site's redirects that match.",
    steps: [{ fill: '[data-testid="redirect-search"]', text: "/when-open" }, { wait: '[data-testid="address-trace"]' }],
    pins: { search: '[data-testid="redirect-search"]', trace: '[data-testid="address-trace"]', chain: '[data-testid="redirect-chain"]', add: "button:has-text('New redirect')", list: '[data-testid="redirect-list"]' },
  },
  people: {
    scene: "people",
    alt: "People: everyone who can sign in, with their state, roles, how they sign in and when they last did.",
    pins: { invite: "button:has-text('Invite')", roles: "main table th:has-text('Roles')", actions: '[data-testid="people-list"] a:has-text("Nora Berg")' },
  },
  forms: {
    scene: "forms",
    alt: "Forms: the site's forms, with how many submissions are not handled yet, and the way into each inbox and the form's editor.",
    pins: { list: '[data-testid="forms-list"]', count: '[data-testid="forms-list"] > li:first-child [data-testid="forms-unhandled"]', open: '[data-testid="forms-list"] > li:first-child [data-testid^="form-open-"]', edit: '[data-testid="forms-list"] > li:first-child [data-testid^="form-edit-"]' },
  },
  statistics: {
    scene: "statistics",
    alt: "Statistics › To do: what is worth a look on the site in the last 28 days, in groups, each finding with what to do about it, and the site's numbers beside them.",
    pins: { tabs: 'nav[aria-label="Statistics sections"]', findings: '[data-testid="finding"] >> nth=0', act: '[aria-label="Create page: interlibrary loan"]', dismiss: '[aria-label="Dismiss: interlibrary loan"]', numbers: "main aside.stats-side" },
  },
  "statistics-pages": {
    scene: "statistics-pages",
    alt: "Statistics › Pages: the site's pages by how much they are read, with their change and how often AI fetched them, and the first one's own numbers beside the list.",
    pins: { period: "[data-testid='list-panel'] button:has-text('28 days')", filters: "[data-testid='list-panel'] [role='radiogroup']", list: "main table >> nth=0", page: '[data-testid="stats-page-panel"]' },
  },
  handlers: {
    scene: "handlers",
    alt: "System › Event handlers: each handler's place in the event log, with its parked events to replay or skip.",
    pins: { tabs: 'nav[aria-label="System sections"]', parked: "text=2 parked events", replay: '[aria-label="Replay entry.published event for search.mirror"]' },
  },
  webhooks: {
    scene: "webhooks",
    alt: "System › Webhooks: where the site posts its events, and how the deliveries went.",
    pins: { newWebhook: "button:has-text('New webhook')", list: "main table" },
  },
  jobs: {
    scene: "jobs",
    alt: "System › Jobs: the background jobs, their schedules and last runs, each with Run now.",
    pins: { runNow: '[aria-label="Run now: versions.prune"]', list: "main table" },
  },
  assistant: {
    scene: "assistant",
    alt: "The assistant panel after a turn: the message sent, the steps it took, its answer, and the request created on its first write.",
    steps: [
      { click: '[data-testid="panel-tab-assistant"]' },
      { fill: '[data-testid="assistant-box"]', text: "Make the intro of the spring hours story shorter" },
      { click: '[data-testid="assistant-send"]' },
      { wait: '[data-testid="assistant-changeset"]' },
    ],
    pins: { panel: '[data-testid="assistant-panel"]', changeset: '[data-testid="assistant-changeset"]', log: '[data-testid="assistant-log"]', box: '[data-testid="assistant-box"]' },
  },
  preview: {
    scene: "preview",
    alt: "A page opened by its address: the site on the stage in Browse, with its links working, over the bar with the modes, the save state and what there is to publish.",
    pins: { page: '[data-testid="editor-canvas"]', modes: '[data-testid="editor-mode"]', view: '[data-testid="preview-view"]', panel: '[data-testid="panel-toggle"]' },
  },
};

const [pwDir, demoDir] = process.argv.slice(2);
if (!pwDir || !demoDir) fail("usage: node scripts/admin-demo-shots.mjs <playwright dir> <demo dir>");
const root = resolve(demoDir);
if (!existsSync(join(root, "index.html"))) fail(`${root} has no index.html: build the demonstration first (pnpm --filter @aronia-cms/admin build:demo)`);
process.env.PLAYWRIGHT_BROWSERS_PATH ??= join(resolve(pwDir), "browsers");
const { chromium } = await import(pathToFileURL(join(resolve(pwDir), "node_modules", "playwright-core", "index.mjs")).href);

// The demonstration's files over HTTP on a free port (module scripts and BroadcastChannel want an origin).
const types = { ".html": "text/html", ".js": "text/javascript", ".css": "text/css", ".svg": "image/svg+xml", ".woff2": "font/woff2", ".png": "image/png", ".jpg": "image/jpeg", ".json": "application/json" };
const server = createServer((req, res) => {
  const path = normalize(join(root, decodeURIComponent(new URL(req.url ?? "/", "http://x").pathname)));
  if (!path.startsWith(root + sep) || !existsSync(path)) return void res.writeHead(404).end();
  res.writeHead(200, { "content-type": types[extname(path)] ?? "application/octet-stream" });
  createReadStream(path).pipe(res);
});
await new Promise((ok) => server.listen(0, "127.0.0.1", ok));
const origin = `http://127.0.0.1:${server.address().port}`;

// Captured beside the demonstration and moved into it when every shot is done: the package ships whatever is in there,
// so a run that fails leaves no pictures rather than some of them.
const shotsDir = join(root, "shots");
rmSync(shotsDir, { recursive: true, force: true });
const out = mkdtempSync(`${root}-shots-`);
process.on("exit", () => rmSync(out, { recursive: true, force: true }));

const browser = await chromium.launch();
const manifest = { version: 1, shots: {} };
try {
  for (const [name, shot] of Object.entries(shots)) {
    // A context each: the panel remembers its tab, and a scene shows what a first visit does.
    const context = await browser.newContext({ viewport: VIEWPORT, deviceScaleFactor: SCALE, reducedMotion: "reduce", colorScheme: "light", locale: "en-GB", timezoneId: "Europe/Oslo" });
    const page = await context.newPage();
    trackNetwork(page);
    const errors = [];
    page.on("pageerror", (e) => errors.push(e.message));
    await page.clock.setFixedTime(NOW);
    await page.goto(`${origin}/index.html?scene=${shot.scene}`);
    await page.locator("main h1").first().waitFor({ state: "attached" });
    if (shot.click) await page.locator(shot.click).first().click();
    for (const step of shot.steps ?? []) {
      if (step.click) await page.locator(step.click).first().click();
      else if (step.fill) await page.locator(step.fill).first().fill(step.text);
      else if (step.wait) await page.locator(step.wait).first().waitFor();
    }
    // On a busy machine the last of a scene may be drawn after the requests are done. (`boxOf` says what never came.)
    for (const selector of [shot.clip, ...Object.values(shot.pins)]) if (selector) await page.locator(selector).filter({ visible: true }).first().waitFor({ timeout: 15_000 }).catch(() => {});
    await settle(page);
    if (errors.length > 0) fail(`${name}: the page threw: ${errors.join("; ")}`);

    const box = shot.clip ? await boxOf(page, name, shot.clip) : { x: 0, y: 0, ...VIEWPORT };
    const pins = {};
    for (const [pin, selector] of Object.entries(shot.pins)) {
      const b = await boxOf(page, `${name}.${pin}`, selector);
      // Cut to the picture; one that starts outside it would be numbered off the picture.
      const x = Math.max(b.x, box.x), y = Math.max(b.y, box.y);
      const right = Math.min(b.x + b.width, box.x + box.width), bottom = Math.min(b.y + b.height, box.y + box.height);
      if (b.x < box.x || b.y < box.y || right <= x || bottom <= y) fail(`${name}.${pin}: ${selector} starts outside the picture`);
      pins[pin] = { x: round((x - box.x) / box.width), y: round((y - box.y) / box.height), width: round((right - x) / box.width), height: round((bottom - y) / box.height) };
    }

    const png = await page.screenshot({ clip: box, animations: "disabled", caret: "hide" });
    const src = `shots/${name}.webp`;
    const sources = [];
    for (const { width, full, data } of await webps(page, png)) {
      const file = full ? `${name}.webp` : `${name}-${width}w.webp`;
      writeFileSync(join(out, file), data);
      sources.push({ src: `shots/${file}`, width });
    }
    manifest.shots[name] = { src, scene: shot.scene, width: Math.round(box.width), height: Math.round(box.height), alt: shot.alt, sources, pins };
    console.log(`  ${name}: ${Object.keys(pins).join(", ")}`);
    await context.close();
  }
} finally {
  await browser.close();
  server.close();
}
writeFileSync(join(out, "shots.json"), JSON.stringify(manifest, null, 2) + "\n");
rmSync(shotsDir, { recursive: true, force: true });
renameSync(out, shotsDir);
console.log(`${Object.keys(manifest.shots).length} shots in ${shotsDir}`);

/** Fonts loaded, images decoded, nothing fetching, and two frames drawn. */
async function settle(page) {
  await quiet(page);
  await page.evaluate(async () => {
    await document.fonts.ready;
    await Promise.all([...document.images].map((img) => (img.complete ? null : img.decode().catch(() => null))));
    await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)));
  });
}

/** The box of the one visible element, failing the run when the selector finds none, or more: the docs would point at nothing, or at a guess. */
async function boxOf(page, what, selector) {
  const elements = page.locator(selector).filter({ visible: true });
  const count = await elements.count();
  if (count !== 1) fail(`${what}: ${count === 0 ? "nothing visible matches" : `${count} visible elements match`} ${selector}`);
  return (await elements.boundingBox()) ?? fail(`${what}: ${selector} has no box`);
}

/**
 * The PNG as WebP files, encoded by the browser's own canvas (no image library to install): one for each of WIDTHS
 * narrower than the picture (a cropped one may be small), then its own size (`full`).
 */
async function webps(page, png) {
  const files = await page.evaluate(async ({ b64, quality, widths }) => {
    const bitmap = await createImageBitmap(await (await fetch(`data:image/png;base64,${b64}`)).blob());
    const encode = async (width) => {
      const canvas = new OffscreenCanvas(width, Math.round((bitmap.height * width) / bitmap.width));
      const context = canvas.getContext("2d");
      context.imageSmoothingQuality = "high";
      context.drawImage(bitmap, 0, 0, canvas.width, canvas.height);
      const blob = await canvas.convertToBlob({ type: "image/webp", quality });
      if (blob.type !== "image/webp") throw new Error(`the browser encoded ${blob.type}, not WebP`);
      const bytes = new Uint8Array(await blob.arrayBuffer());
      let s = "";
      for (let i = 0; i < bytes.length; i += 0x8000) s += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
      return { width, full: width === bitmap.width, data: btoa(s) };
    };
    const files = [];
    for (const width of [...widths.filter((w) => w < bitmap.width), bitmap.width]) files.push(await encode(width));
    return files;
  }, { b64: png.toString("base64"), quality: QUALITY, widths: WIDTHS });
  return files.map(({ data, ...file }) => ({ ...file, data: Buffer.from(data, "base64") }));
}

function round(n) {
  return Math.round(n * 1000) / 1000;
}

function fail(message) {
  console.error(`admin-demo-shots: ${message}`);
  process.exit(1);
}
