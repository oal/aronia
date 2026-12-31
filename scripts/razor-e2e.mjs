// The checks of scripts/e2e-razor.sh, which starts what they run against: the sample site in Razor (samples/Example.Razor, the
// CMS host and the site in one process) and in TanStack Start (samples/web) over the same host and content.
//
//   node scripts/razor-e2e.mjs compare        every page of both front ends, in both locales, compared, on both sites (the
//                                             main site and the help centre, E2E_DOCS, asked for by its host name)
//   node scripts/razor-e2e.mjs docs           the help centre previewed with a token of its own site, on both front ends
//   node scripts/razor-e2e.mjs look           the pages in a browser: axe, errors, and pictures of both sites (E2E_SHOTS)
//   node scripts/razor-e2e.mjs policy         the TanStack site's pages and its preview under the policy it sends in production
//   node scripts/razor-e2e.mjs preview        the admin's preview pane on the Razor site (E2E_ADMIN and E2E_SITE may differ)
//   node scripts/razor-e2e.mjs refused        a page at /admin, where the site and the CMS share a host name
//   node scripts/razor-e2e.mjs siteonly       a host that serves the site alone, beside the one with the CMS (E2E_ADMIN)
//   node scripts/razor-e2e.mjs forms          the sample's contact form on a cached page: with and without JavaScript, an error, preview, and a keyboard-only send
//   node scripts/razor-e2e.mjs forms-down     the contact form on a site-only host whose CMS is stopped: 503, try again, answers kept
//   node scripts/razor-e2e.mjs production     the Razor site outside development: what it says, what it doesn't, and its policy in a browser
//   node scripts/razor-e2e.mjs down           the same with its database gone
import { mkdirSync } from 'node:fs';
import { request } from 'node:http';
import { createRequire } from 'node:module';
import { isDeepStrictEqual } from 'node:util';
import { LAUNCH, checkSite } from './site-browser.mjs';

const env = (name, fallback) => process.env[name] ?? fallback;
const SITE = env('E2E_SITE', 'http://localhost:5197');
const ADMIN = env('E2E_ADMIN', SITE);
const WEB = env('E2E_WEB', 'http://127.0.0.1:3197');
// The second site (the help centre), on a host name of its own: both front ends answer it there, picking the site by the
// request's host name.
const DOCS = env('E2E_DOCS', 'http://docs.localhost:5197');
const SHOTS = env('E2E_SHOTS', 'artifacts/e2e-razor/shots');
const require = createRequire(env('E2E_PLAYWRIGHT', `${process.env.HOME}/.cache/aronia/playwright`) + '/node_modules/');
const { chromium } = require('playwright-core');
const { source: axeSource } = createRequire(new URL('../packages/admin/package.json', import.meta.url))('axe-core');

mkdirSync(SHOTS, { recursive: true });
const ok = (text) => console.log(`  ok: ${text}`);
const fail = (text) => {
  throw new Error(text);
};
const expect = (condition, text) => condition || fail(text);

const browser = await chromium.launch(LAUNCH);

// ---------------------------------------------------------------- comparing the sites

/** Fetches a path without following a redirect. */
async function get(base, path) {
  const response = await fetch(base + path, { redirect: 'manual' });
  return { status: response.status, headers: response.headers, body: await response.text() };
}

/** The host with the CMS, asked for the site's pages by the site's own host name, as a proxy in front of both would. */
const getByName = (base, name, path) =>
  new Promise((resolve, reject) => {
    const { hostname, port } = new URL(base);
    request({ hostname, port, path, headers: { host: new URL(name).host } }, async (response) => {
      let body = '';
      for await (const chunk of response.setEncoding('utf8')) body += chunk;
      resolve({ status: response.statusCode, headers: new Headers(Object.entries(response.headers).map(([k, v]) => [k, String(v)])), body });
    })
      .on('error', reject)
      .end();
  });

/** The Razor site takes the images from its own address, the TanStack one from the CMS's: the rest of the URL is the same. */
const imagesAside = (value) => (value === undefined ? value : JSON.parse(JSON.stringify(value).replaceAll('/__aronia/api/query/v1/assets/', '/api/query/v1/assets/')));

/** What a page says, read from its HTML by the browser's own parser. Runs in the browser. */
function readPage({ html, base }) {
  const doc = new DOMParser().parseFromString(html, 'text/html');
  const clean = (text) => text.replace(/\s+/g, ' ').trim();
  const meta = (name) => doc.querySelector(`meta[name="${name}"]`)?.getAttribute('content') ?? null;
  // An address on the site as its path, so the sites' own origins don't matter.
  const href = (value) => {
    const url = new URL(value, base);
    return url.origin === base ? url.pathname + url.search + url.hash : url.href;
  };
  const inline = new Set(['A', 'SPAN', 'STRONG', 'EM', 'CODE', 'TIME', 'B', 'I', 'S', 'U', 'BR', 'MARK', 'SUB', 'SUP']);
  const lines = [];
  let line = '';
  const close = () => {
    if (clean(line)) lines.push(clean(line));
    line = '';
  };
  const walk = (node) => {
    if (node.nodeType === Node.TEXT_NODE) line += node.data;
    if (node.nodeType !== Node.ELEMENT_NODE || ['SCRIPT', 'STYLE', 'NOSCRIPT', 'TEMPLATE'].includes(node.tagName)) return;
    const block = !inline.has(node.tagName);
    if (block) close();
    node.childNodes.forEach(walk);
    if (block) close();
  };
  walk(doc.body);
  const candidates = (srcset) => srcset.split(', ').map((c) => [href(c.split(' ')[0]), c.split(' ')[1]].join(' '));
  return {
    head: {
      lang: doc.documentElement.lang,
      title: doc.title,
      description: meta('description'),
      robots: meta('robots'),
      canonical: doc.querySelector('link[rel="canonical"]')?.getAttribute('href') ?? null,
      alternates: [...doc.querySelectorAll('link[rel="alternate"][hreflang]')].map((l) => `${l.getAttribute('hreflang')} ${l.getAttribute('href')}`).sort(),
      jsonLd: [...doc.querySelectorAll('script[type="application/ld+json"]')].map((s) => JSON.parse(s.textContent)),
    },
    lines,
    outline: [...doc.querySelectorAll('h1, h2, h3, h4, h5, h6')].map((h) => `${h.tagName} ${clean(h.textContent)}`),
    landmarks: [...doc.querySelectorAll('header, nav, main, aside, footer, section, article, blockquote, figure')].map((e) => e.tagName.toLowerCase()),
    links: [...doc.querySelectorAll('a[href]')].map((a) => `${clean(a.textContent)} -> ${href(a.getAttribute('href'))}${a.getAttribute('aria-current') ? ' (current)' : ''}`),
    images: [...doc.querySelectorAll('img')].map((img) => ({
      src: href(img.getAttribute('src')),
      alt: img.getAttribute('alt'),
      size: `${img.getAttribute('width')}x${img.getAttribute('height')}`,
      loading: img.getAttribute('loading'),
      sizes: img.getAttribute('sizes'),
      srcset: candidates(img.getAttribute('srcset') ?? img.getAttribute('src')),
      sources: [...(img.closest('picture')?.querySelectorAll('source') ?? [])].map((s) => ({ type: s.getAttribute('type'), srcset: candidates(s.getAttribute('srcset')) })),
    })),
  };
}

const tagsOf = (response) => new Set((response.headers.get('cache-tag') ?? '').split(',').map((t) => t.trim()).filter(Boolean));

/**
 * Compares what the two front ends answer at each path: status, Location, Cache-Control, whether it varies by host, cache tags (but those `onlyWeb`
 * says only the TanStack site reads), and a page's head, text, outline, landmarks, links and images, read against the
 * site's origin `base`. Collects the images' candidates.
 */
async function comparePages(parser, target) {
  const { base, paths, images, same, differ, onlyWeb } = target;
  for (const path of paths) {
    const [razor, web] = await Promise.all([target.razor(path), target.web(path)]);
    same(path, 'status', razor.status, web.status);
    const location = (r) => r.headers.get('location') && new URL(r.headers.get('location'), base + path).href.replace(WEB, base);
    same(path, 'location', location(razor), location(web));
    // The search page is the app's own rather than an entry: Razor keeps those out of caches until the app says otherwise.
    if (new URL(path, base).pathname === '/search') same(path, 'Cache-Control', razor.headers.get('cache-control'), 'no-store');
    else same(path, 'Cache-Control', razor.headers.get('cache-control'), web.headers.get('cache-control'));
    // Both serve two sites and pick one by the host name, so what is at a path depends on it.
    const variesByHost = (r) => (r.headers.get('vary') ?? '').toLowerCase().split(',').map((n) => n.trim()).includes('host');
    same(path, 'Vary: Host', variesByHost(razor), variesByHost(web));
    for (const header of ['x-content-type-options', 'referrer-policy']) same(path, header, razor.headers.get(header), web.headers.get(header));
    same(path, 'nosniff', razor.headers.get('x-content-type-options'), 'nosniff');
    // The Razor site runs in development here, whose policy is looser; both say who may frame a page.
    const framing = (r) => /frame-ancestors [^;]*/.exec(r.headers.get('content-security-policy') ?? '')?.[0];
    same(path, 'who may frame it', framing(razor), framing(web));
    if (razor.status < 300 || razor.status >= 400) {
      // A redirect's body isn't a page, and only the TanStack site reads the menus for one.
      const [razorTags, webTags] = [tagsOf(razor), tagsOf(web)];
      same(path, 'cache tags only Razor has', [...razorTags].filter((t) => !webTags.has(t) && !target.onlyRazor?.(path, t)), []);
      same(path, 'cache tags only TanStack has', [...webTags].filter((t) => !razorTags.has(t) && !onlyWeb(path, t)), []);
      same(path, 'a cache tag', razorTags.size > 0, true);
    }
    if (!(razor.headers.get('content-type') ?? '').startsWith('text/html') || !(web.headers.get('content-type') ?? '').startsWith('text/html')) {
      same(path, 'content type', razor.headers.get('content-type'), web.headers.get('content-type'));
      continue;
    }
    const a = await parser.evaluate(readPage, { html: razor.body, base });
    const b = await parser.evaluate(readPage, { html: web.body, base });
    for (const part of Object.keys(a.head)) same(path, part, a.head[part], b.head[part]);
    // A page that only one of the front ends can draw (the Razor contact form, until the npm package exists): its head is compared, its body is not.
    if (target.razorOnlyBody?.(path)) continue;
    for (const part of ['lines', 'outline', 'landmarks', 'links', 'images']) {
      if (a[part].length !== b[part].length) differ(path, `${part}: how many`, a[part], b[part]);
      else a[part].forEach((value, i) => same(path, `${part}[${i}]`, value, b[part][i]));
    }
    for (const image of a.images) [...image.srcset, ...image.sources.flatMap((s) => s.srcset)].forEach((c) => images.add(c.split(' ')[0]));
  }
}

async function compare() {
  const parser = await browser.newPage();
  const problems = [];
  const differ = (path, what, razor, web) => problems.push(`${path}: ${what}\n      razor: ${JSON.stringify(razor)}\n      web:   ${JSON.stringify(web)}`);
  const same = (path, what, razor, web) => isDeepStrictEqual(imagesAside(razor), imagesAside(web)) || differ(path, what, razor, web);

  // The sitemaps are the same, and list the pages to compare.
  const [sitemap, webSitemap] = await Promise.all([get(SITE, '/sitemap.xml'), get(WEB, '/sitemap.xml')]);
  const urls = (xml) => parser.evaluate((text) => [...new DOMParser().parseFromString(text, 'application/xml').querySelectorAll('url')].map((u) =>
    [...u.children].map((c) => (c.localName === 'link' ? `${c.getAttribute('hreflang')} ${c.getAttribute('href')}` : `${c.localName} ${c.textContent}`)).sort()), xml);
  const listed = await urls(sitemap.body);
  same('/sitemap.xml', 'pages', listed, await urls(webSitemap.body));
  const paths = listed.map((u) => new URL(u.find((c) => c.startsWith('loc ')).slice(4)).pathname);
  expect(paths.length > 15 && paths.includes('/') && paths.includes('/nb'), `the sitemap lists ${paths.join(', ')}`);
  ok(`the same sitemap (${paths.length} pages in two locales)`);

  const [robots, webRobots] = await Promise.all([get(SITE, '/robots.txt'), get(WEB, '/robots.txt')]);
  same('/robots.txt', 'text', robots.body.trim(), webRobots.body.trim());

  // Beyond them: a page that asks not to be found, nothing at all (per locale, deep, with odd characters), redirects (one page,
  // a whole section), other spellings of an address, queries, and what neither site may let through.
  const routes = await (await fetch(`${SITE}/api/query/v1/sites/main/routes?limit=500`)).json();
  const hidden = routes.items.map((r) => r.path).filter((p) => !paths.includes(p));
  expect(hidden.length > 0, 'no page is hidden from search engines, so nothing here checks one');
  const edges = [
    ...hidden,
    '/nope', '/nb/nope', '/about/nope/deeper', '/en', '/en/about', '/n%C3%B8pe', '/about%2Fworkshop', '/%3Cscript%3E', '/nb/about',
    '/about-us', '/nb/om-halvard', '/blog', '/blog/2026/layering-for-autumn-hikes', '/nb/blogg/2026/nope',
    '/search', '/search?q=layering', '/search?q=Workshop+', '/search?q=xyzzy', '/search?q=2027', '/search?q=%3Cscript%3E%22', `/search?q=${'a'.repeat(101)}`, '/search?q=%00',
    '/About', '/about?utm_source=x', '/?page=2', '/journal?page=2', '/favicon.ico', '/index.html',
  ];

  // What the TanStack site reads and the Razor one doesn't: the site's settings on every page (with the menus; a singleton
  // is tagged by its entry and by its type's list in the page's locale), ten articles for the front page's three, and each
  // article's tags as entries, where the Razor one shows their reference's title.
  const entriesOf = async (type) => (await (await fetch(`${SITE}/api/query/v1/entries?site=main&locale=en&type=${type}&limit=100`)).json()).items.map((e) => `e:${e.id}`);
  const settings = `e:${(await (await fetch(`${SITE}/api/query/v1/sites/main/singletons/siteSettings?locale=en`)).json()).id}`;
  const settingsTags = (path) => [settings, `l:main:siteSettings:${/^\/nb(\/|$)/.test(path) ? 'nb' : 'en'}`];
  const tagTags = new Set(await entriesOf('tag'));
  const articleTags = new Set(await entriesOf('article'));
  expect(tagTags.size > 0 && articleTags.size > 3, 'the seed has no tags or too few articles');
  const images = new Set();
  const formPage = (path) => path === '/contact' || path === '/nb/kontakt';
  await comparePages(parser, { base: SITE, razor: (path) => get(SITE, path), web: (path) => get(WEB, path), paths: [...paths, ...edges], images, same, differ,
    onlyWeb: (path, t) => settingsTags(path).includes(t) || tagTags.has(t) || ((new URL(path, SITE).pathname === '/' || path === '/nb') && articleTags.has(t)),
    razorOnlyBody: formPage, onlyRazor: (path) => formPage(path) });
  if (problems.length > 0) fail(`the sites differ:\n    ${problems.join('\n    ')}`);
  ok(`${paths.length + edges.length} addresses say the same on both front ends`);
  const contact = await get(SITE, '/contact');
  const contactWeb = await get(WEB, '/contact');
  expect(contact.status === 200 && contact.body.includes('data-aronia-form') && contact.body.includes(`action="/__aronia/form"`), 'the Razor contact page does not draw the form');
  expect(contactWeb.status === 200 && !contactWeb.body.includes('data-aronia-form'), 'the TanStack contact page has a form; its package is a later pull request');
  ok('the contact page is the same but for its form, which only the Razor site draws');

  // The help centre (the docs site): both front ends asked for its pages by its host name, as a proxy in front of them
  // would: every page of its own sitemap, an old address of its own, the main site's pages (not there) and nothing at all.
  const docsRazor = (path) => getByName(SITE, DOCS, path);
  const docsWeb = (path) => getByName(WEB, DOCS, path);
  const [docsMap, docsWebMap] = await Promise.all([docsRazor('/sitemap.xml'), docsWeb('/sitemap.xml')]);
  const docsListed = await urls(docsMap.body);
  same('docs /sitemap.xml', 'pages', docsListed, await urls(docsWebMap.body));
  const docsLocs = docsListed.map((u) => new URL(u.find((c) => c.startsWith('loc ')).slice(4)));
  const docsPaths = docsLocs.map((url) => url.pathname);
  expect(docsLocs.every((url) => url.origin === new URL(DOCS).origin) && ['/', '/nb', '/care', '/care/washing-shells', '/nb/stell/vask-skalljakker'].every((p) => docsPaths.includes(p)) && !docsPaths.some((p) => paths.includes(p) && p !== '/' && p !== '/nb'),
    `the help centre's sitemap lists ${docsLocs.join(', ')}`);
  const [docsRobots, docsWebRobots] = await Promise.all([docsRazor('/robots.txt'), docsWeb('/robots.txt')]);
  same('docs /robots.txt', 'text', docsRobots.body.trim(), docsWebRobots.body.trim());
  expect(docsRobots.body.includes(`${DOCS}/sitemap.xml`), `the help centre's robots.txt reads ${docsRobots.body}`);
  const docsEdges = ['/nope', '/nb/nope', '/care/nope', '/vask', '/journal', '/about', '/journal/2026/layering-for-autumn-hikes', '/en', '/Care',
    '/search', '/search?q=washing', '/search?q=layering'];
  await comparePages(parser, { base: DOCS, razor: docsRazor, web: docsWeb, paths: [...docsPaths, ...docsEdges], images, same, differ, onlyWeb: () => false });
  if (problems.length > 0) fail(`the help centre differs:\n    ${problems.join('\n    ')}`);
  const guide = await parser.evaluate(readPage, { html: (await docsRazor('/care/washing-shells')).body, base: DOCS });
  expect(guide.head.canonical === `${DOCS}/care/washing-shells` && guide.lines.includes('by Ingrid Haugland') && guide.lines.includes('Hiking') && guide.lines.includes('Halvard Help'),
    `the guide reads ${JSON.stringify({ head: guide.head, lines: guide.lines })}`);
  expect((await docsRazor('/journal')).status === 404 && (await get(SITE, '/care')).status === 404, 'a page of one site answers on the other\'s host name');
  ok(`the help centre: ${docsPaths.length + docsEdges.length} addresses say the same on both front ends, picked by the host name; its guides name the shared author and tags, and neither site answers the other's pages`);
  expect([...images].every((i) => i.startsWith('/__aronia/api/query/v1/assets/')), `an image isn't at the site's own address: ${[...images][0]}`);
  for (const image of images) {
    const response = await fetch(SITE + image);
    await response.arrayBuffer();
    expect(response.status === 200 && response.headers.get('content-type').startsWith('image/'), `${image} answers ${response.status}`);
  }
  ok(`every image candidate answers (${images.size})`);

  // Each front end's own habit: TanStack Router redirects an address with a slash at its end, the Razor site shows the page,
  // which names the address without one as its own.
  for (const path of ['/about/', '/nb/']) {
    const response = await get(SITE, path);
    const page = await parser.evaluate(readPage, { html: response.body, base: SITE });
    expect(response.status === 200 && page.head.canonical === SITE + path.slice(0, -1), `${path} answers ${response.status} with the canonical address ${page.head.canonical}`);
  }
  // The stylesheets are there under the names the pages give them, at any depth.
  const deep = await get(SITE, paths.find((p) => p.split('/').length > 3));
  const sheets = [...deep.body.matchAll(/<link rel="stylesheet" href="([^"]+)"/g)].map((m) => m[1]);
  expect(sheets.length === 2 && sheets.every((s) => /^\/[^/]+\.[a-z0-9]{10}\.(styles\.)?css$/.test(s)), `the stylesheets aren't fingerprinted: ${sheets.join(', ')}`);
  for (const sheet of sheets) expect((await get(SITE, sheet)).status === 200, `${sheet} isn't there`);
  ok('a slash at the end, and the stylesheets by their fingerprinted names');
}

// ---------------------------------------------------------------- the admin's preview pane on the Razor site

const TOKEN = env('E2E_TOKEN', 'aru_dev_local_example_token');

/** Calls the Authoring API as the local developer. */
async function author(method, path, body) {
  const response = await fetch(`${ADMIN}/api/authoring/v1/${path}`, {
    method,
    headers: { authorization: `Bearer ${TOKEN}`, ...(body ? { 'content-type': 'application/json' } : {}) },
    ...(body ? { body: JSON.stringify(body) } : {}),
  });
  const text = await response.text();
  expect(response.ok, `${method} ${path} answered ${response.status}: ${text.slice(0, 500)}`);
  return text ? JSON.parse(text) : null;
}

async function until(what, test, seconds = 20) {
  for (let i = 0; i < seconds * 5; i++) {
    if (await test()) return;
    await new Promise((r) => setTimeout(r, 200));
  }
  fail(typeof what === 'function' ? await what() : what);
}

/**
 * The admin looks for each site's favicon at its origin (/favicon.ico, then /favicon.svg; its mark is its letters without
 * one), and the sample's Razor site has none: those two 404s are the look, not an error. For pages of the admin only.
 */
const isFaviconLook = (error) => /status of 404 .*\/favicon\.(ico|svg)\)$/.test(error);

/** A browser page that collects its errors and CSP violations, its frames' too. */
async function open(options = {}) {
  const context = await browser.newContext({ viewport: { width: 1440, height: 900 }, colorScheme: 'light', locale: 'en-US', ...options });
  const errors = [];
  await context.exposeBinding('aroniaViolation', (_, text) => errors.push(`CSP: ${text}`));
  await context.addInitScript(() => document.addEventListener('securitypolicyviolation', (e) => window.aroniaViolation(`${e.violatedDirective} ${e.blockedURI} on ${location.pathname}`)));
  const page = await context.newPage();
  // Without a session yet, the admin's first call answers 401 and it goes to sign in.
  page.on('console', (m) => m.type() === 'error' && !/status of 401/.test(m.text()) && errors.push(`${m.text()} (${m.location().url})`));
  page.on('pageerror', (e) => errors.push(String(e)));
  return { context, page, errors };
}

async function axe(page, label) {
  const found = await page.evaluate(async (source) => {
    if (!window.axe) (0, eval)(source);
    const run = await window.axe.run(document, { iframes: false, resultTypes: ['violations'] });
    return run.violations.map((v) => `${v.impact} ${v.id}: ${v.help} (${v.nodes.slice(0, 4).map((n) => n.target.join(' ')).join(', ')})`);
  }, axeSource);
  const serious = found.filter((v) => /^(serious|critical) /.test(v));
  expect(serious.length === 0, `axe on ${label}: ${serious.join(' | ')}`);
  for (const note of found) console.log(`  note: axe on ${label}: ${note}`);
}

// A mark is invisible characters in the text: compare what is read.
const MARKS = /[\u200b-\u200d\u2060-\u2064\ufeff]/g;
const textOf = async (locator) => ((await locator.textContent()) ?? '').replace(MARKS, '').replace(/\s+/g, ' ').trim();

async function preview() {
  const where = env('E2E_LABEL', new URL(ADMIN).origin === new URL(SITE).origin ? 'same-origin' : 'cross-origin');
  const path = '/journal/2026/layering-for-autumn-hikes';
  const entry = (await (await fetch(`${ADMIN}/api/query/v1/sites/main/resolve?path=${path}`)).json()).entry.id;
  const draft = async () => (await author('GET', `entries/${entry}?locale=en`)).fields;
  const live = async () => (await get(SITE, path)).body;
  const original = await draft();

  const { context, page, errors } = await open();
  // An article opens as a document in Edit ([WriteMode]). This is about its page beside the form: the model read here
  // has no write mode.
  await context.route((url) => url.pathname === '/api/authoring/v1/schema', async (route) => {
    const response = await route.fetch().catch(() => null);
    if (response === null) return route.abort().catch(() => {});
    if (!response.ok()) return route.fulfill({ response });
    const body = await response.json();
    for (const type of body.manifest?.types ?? []) delete type.writeMode;
    await route.fulfill({ response, json: body });
  });
  await page.goto(`${ADMIN}/admin/entries/${entry}?locale=en&mode=edit`);
  await page.getByRole('button', { name: 'Continue as the local developer' }).click();
  await page.getByTestId('editor-drawer-toggle').click();
  const heading = page.locator('[data-path="heading"] input');
  const saved = () => page.locator('[data-testid="save-state"][data-state="saved"]').waitFor({ timeout: 15_000 });
  const ready = () => page.locator('[data-testid="preview-frame"][data-ready="true"]').waitFor({ timeout: 30_000 });
  await heading.waitFor({ timeout: 15_000 });
  await ready();
  const framed = new URL(await page.getByTestId('preview-frame').getAttribute('src'));
  expect(framed.origin === new URL(SITE).origin, `the pane frames ${framed.origin}`);
  const site = page.frameLocator('[data-testid="preview-frame"]');
  const h1 = site.locator('h1');
  expect((await textOf(h1)) === original.heading, `the pane's page is headed ${await textOf(h1)}`);
  expect((await site.locator('[data-aronia]').count()) > 10, 'the page has no editable regions');
  ok(`${where}: the admin frames the page, in preview`);

  // Typing shows on the page at once, and the host renders the saved draft.
  await heading.click();
  await heading.press('End');
  await heading.pressSequentially(' today', { delay: 30 });
  const typed = `${original.heading} today`;
  await until(async () => `the page doesn't follow what is typed: ${await textOf(h1)}`, async () => (await textOf(h1)) === typed, 5);
  await saved();
  await until(async () => `the host hasn't rendered the draft: the page's title is still ${await site.locator('title').textContent()}`,
    async () => (await textOf(site.locator('title'))) === (original.seo?.title ?? typed) && (await textOf(h1)) === typed);
  // A field no text on the page stands for, changed by someone else: only the host's rendering shows it.
  const eyebrow = site.locator('.article-header .eyebrow');
  expect((await textOf(eyebrow)) === 'Guide', `the kind reads ${await textOf(eyebrow)}`);
  await author('PATCH', `entries/${entry}`, { locale: 'en', set: { kind: 'opinion' } });
  await until(async () => `the host hasn't rendered the changed kind: ${await textOf(eyebrow)}`, async () => (await textOf(eyebrow)) === 'Opinion');
  expect(!(await live()).includes(typed), 'the draft shows to visitors');
  ok('the page follows the form as it is typed, and the host renders the draft; visitors see neither');
  await ready();

  // A click on the page's text opens its field: the article's, a component's in a list, one's inside the rich text.
  const focused = () => page.evaluate(() => document.activeElement?.closest('[data-path]')?.getAttribute('data-path') ?? null);
  for (const [what, region, field] of [
    ['the summary', site.locator('.article-header .summary'), /^summary$/],
    ['a listed component\'s headline', site.locator('section.hero h2').first(), /^sections\[k:[^\]]+\]\.headline$/],
    ['a listed quote', site.locator('.sections .quote p'), /^sections\[k:[^\]]+\]\.text$/],
    ['the fact box\'s title', site.locator('.fact-box h2'), /^factBox\.title$/],
    ['a quote inside the text', site.locator('.body .quote p'), /^body.*text$/],
  ]) {
    await region.click();
    await until(async () => `a click on ${what} focused ${await focused()}`, async () => field.test((await focused()) ?? ''), 10);
  }
  await page.screenshot({ path: `${SHOTS}/preview-${where}.png` });
  ok('a click on the page opens its field, also in a list of components and inside rich text');

  // A shared component's fields are its own entry's: a click on one opens that entry's form at the field.
  const lent = await author('POST', 'entries', { type: 'hero', fields: { headline: `A shared banner (${where})` } });
  const lentId = lent.entry.id;
  await author('POST', `entries/${lentId}/publish`);
  await author('PATCH', `entries/${entry}`, { locale: 'en', set: { sections: [...(await draft()).sections, { type: 'hero', sys: { ref: lentId } }] } });
  const lentRegion = site.locator('section.hero h2', { hasText: `A shared banner (${where})` });
  await until(async () => 'the pane doesn\'t show the shared banner', async () => (await lentRegion.count()) === 1);
  expect((await lentRegion.getAttribute('data-aronia')) === `${lentId}:en:headline`, `the shared banner is addressed ${await lentRegion.getAttribute('data-aronia')}`);
  await lentRegion.click();
  // It says first whose it is.
  await page.getByTestId('editor-edit-other').click({ timeout: 10_000 });
  await until(async () => `a click on the shared banner went to ${page.url()}, focusing ${await focused()}`,
    async () => page.url().includes(`/admin/entries/${lentId}`) && (await focused()) === 'headline', 15);
  ok('a click on a shared component opens its own entry at the field');
  await page.goto(`${ADMIN}/admin/entries/${entry}?locale=en&mode=edit`);
  await heading.waitFor({ timeout: 15_000 });
  await ready();

  // Editing in place: the form and the draft get it, and the page is rendered with it.
  const inPlace = async (region, text, key, reads) => {
    await region.dblclick();
    await site.locator('[data-aronia-editing]').waitFor({ timeout: 10_000 });
    await page.keyboard.press('Control+End');
    await page.keyboard.type(text, { delay: 30 });
    await page.keyboard.press(key);
    await until(async () => `the draft reads ${JSON.stringify(await reads())}`, async () => (await reads())?.endsWith(text));
    await until(async () => `the page reads ${await textOf(region)}`, async () => (await textOf(region)).endsWith(text.trim()) && (await site.locator('[data-aronia-editing]').count()) === 0);
    await saved();
    await page.waitForTimeout(1000);
    await ready();
    expect((await textOf(region)).endsWith(text.trim()), `rendered again, the page reads ${await textOf(region)}`);
  };
  // A reload under way when the heading is edited is stopped, and runs after the edit: the frame's document response is
  // held until two characters are typed (#999).
  let releaseDocument;
  const documentHeld = new Promise((resolve) => (releaseDocument = resolve));
  let heldDocument = null;
  let documentDone = false;
  const documentRoute = (url) => url.pathname === path;
  const holdDocument = async (route) => {
    const request = route.request();
    if (documentDone || heldDocument !== null || request.frame() === page.mainFrame() || !request.isNavigationRequest()) {
      await route.continue().catch(() => {});
      return;
    }
    heldDocument = route;
    releaseDocument(route);
  };
  await page.route(documentRoute, holdDocument);
  // A change in another field of the draft starts a reload; the heading stays as the page shows it.
  await author('PATCH', `entries/${entry}`, { locale: 'en', set: { kind: 'story' } });
  const held = await new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error('the preview frame made no document request to hold')), 30_000);
    documentHeld.then((route) => {
      clearTimeout(timer);
      resolve(route);
    });
  });
  await h1.dblclick();
  await site.locator('[data-aronia-editing]').waitFor({ timeout: 10_000 });
  await page.keyboard.press('Control+End');
  await page.keyboard.type(' (', { delay: 30 });
  documentDone = true;
  await held.continue().catch(() => {});
  await page.unroute(documentRoute, holdDocument);
  await page.waitForTimeout(500);
  await page.keyboard.type('on the page)', { delay: 30 });
  await page.keyboard.press('Enter');
  const raceHeading = `${typed} (on the page)`;
  await until(async () => `the heading edit during a reload didn't reach the draft: ${JSON.stringify((await draft()).heading)}`, async () => (await draft()).heading === raceHeading);
  await until(async () => `the heading edit during a reload didn't stay on the page: ${await textOf(h1)}`, async () => (await textOf(h1)) === raceHeading && (await site.locator('[data-aronia-editing]').count()) === 0);
  await saved();
  await page.waitForTimeout(1000);
  await ready();
  expect((await textOf(h1)) === raceHeading, `rendered again, the page reads ${await textOf(h1)}`);
  // The kind changed to start the reload is put back, as the publish below expects it.
  await author('PATCH', `entries/${entry}`, { locale: 'en', set: { kind: 'opinion' } });
  await until(async () => `the page didn't show the kind put back: ${await textOf(eyebrow)}`, async () => (await textOf(eyebrow)) === 'Opinion');
  await inPlace(site.locator('section.hero h2').first(), ' now', 'Enter', async () => (await draft()).sections.find((s) => s.type === 'hero').fields.headline);
  ok('editing in place, the heading (while a reload was under way) and a listed component\'s headline');
  // A click puts the caret where it was made, and a double-click selects the word, also when the typing starts at once.
  await page.getByTestId('editor-drawer-close').click();
  const paragraph = site.locator('.body p').first();
  for (const [what, clicks, gap, wait] of [['one click', 1, 0, 1200], ['one click, typed at once', 1, 0, 120], ['a slow double-click', 2, 250, 1200], ['a fast double-click', 2, 60, 80]]) {
    const { body } = await draft();
    await paragraph.scrollIntoViewIfNeeded();
    const word = await paragraph.evaluate((el) => {
      const walker = document.createTreeWalker(el, NodeFilter.SHOW_TEXT);
      while (walker.nextNode()) {
        const found = /(\w{2,} )(\w{4,})( \w{2,})/.exec(walker.currentNode.data.slice(3));
        if (!found) continue;
        const from = found.index + 3 + found[1].length;
        const range = document.createRange();
        range.setStart(walker.currentNode, from);
        range.setEnd(walker.currentNode, from + found[2].length);
        const box = range.getBoundingClientRect();
        return { x: box.left + box.width * 0.45, y: box.top + box.height / 2, width: innerWidth, before: found[1], length: found[2].length, after: found[3] };
      }
      return null;
    });
    expect(word !== null, 'the text has no words to press on');
    const frame = await page.getByTestId('preview-frame').boundingBox();
    const scale = frame.width / word.width;
    await page.mouse.move(frame.x + word.x * scale, frame.y + word.y * scale);
    for (let i = 1; i <= clicks; i++) {
      await page.mouse.down({ clickCount: i });
      await page.mouse.up({ clickCount: i });
      if (i < clicks) await page.waitForTimeout(gap);
    }
    await page.waitForTimeout(wait);
    await page.keyboard.type('Zq', { delay: 40 });
    const wanted = clicks === 2 ? new RegExp(`${word.before}Zq${word.after}`) : new RegExp(`${word.before}(?=\\w*Zq)\\w{${word.length + 2}}${word.after}`);
    await until(async () => `${what} on ${JSON.stringify(word)}: the draft reads ${JSON.stringify((await draft()).body).slice(0, 600)}`, async () => wanted.test(JSON.stringify((await draft()).body)));
    await saved();
    await page.keyboard.press('Escape');
    await page.waitForTimeout(400);
    await author('PATCH', `entries/${entry}`, { locale: 'en', set: { body } });
    await page.reload();
    await ready();
    await page.waitForTimeout(800);
  }
  ok('a click on the page put the caret where it was made and a double-click selected the word, slow and fast');
  await page.getByTestId('editor-drawer-toggle').click();
  await heading.waitFor({ timeout: 15_000 });
  // Inside the rich text the quote is edited in the form; the page follows.
  await site.locator('.body .quote footer').click();
  await until(async () => `a click on the quote's attribution focused ${await focused()}`, async () => /^body.*attribution$/.test((await focused()) ?? ''), 10);
  await page.keyboard.press('End');
  await page.keyboard.type(', designer', { delay: 30 });
  await until(async () => `the page's quote is by ${await textOf(site.locator('.body .quote footer'))}`, async () => (await textOf(site.locator('.body .quote footer'))).endsWith(', designer'));
  await saved();
  ok('a component inside the rich text, edited in the form, shows on the page');

  // Publishing from the editor: visitors get the page as it was drafted, marks and preview scripts aside.
  await page.getByTestId('editor-publish').click();
  await page.getByTestId('publish-confirm').click({ timeout: 15_000 });
  const heads = `${typed} (on the page)`;
  await until(async () => `the published page doesn't show the edits`, async () => (await live()).includes(`>${heads}</h1>`));
  const published = await get(SITE, path);
  expect(published.body.includes(', designer</footer>') && published.body.includes('>Opinion</p>'), 'the published page misses an edit');
  expect(published.body.replace(MARKS, '') === published.body && !published.body.includes('aronia-preview') && !published.body.includes('data-aronia'), 'the published page has preview markup');
  expect(/s-maxage=31536000/.test(published.headers.get('cache-control')) && tagsOf(published).has(`e:${entry}`), 'the published page isn\'t cacheable by its tags');
  ok('published from the editor, the live page shows it, without marks');
  const logged = errors.filter((e) => !isFaviconLook(e));
  expect(logged.length === 0, `the admin or its frame logged ${logged.join(' | ')}`);
  await context.close();

  // A preview of its own, from a link: the badge, the next page still in preview, and out again.
  await author('PATCH', `entries/${entry}`, { locale: 'en', set: { heading: 'Only in preview' } });
  const { secret } = await author('POST', 'preview-tokens', { site: 'main', shared: true });
  const tab = await open();
  await tab.page.goto(`${SITE}/__aronia/preview?path=/journal#token=${secret}`);
  await tab.page.waitForURL((url) => url.pathname === '/journal', { timeout: 15_000 });
  const badge = tab.page.locator('#aronia-preview-badge');
  await badge.waitFor({ timeout: 10_000 });
  await tab.page.getByRole('link', { name: 'Only in preview' }).click();
  await tab.page.waitForURL((url) => url.pathname === path);
  expect((await textOf(tab.page.locator('h1'))) === 'Only in preview', 'the next page isn\'t in preview');
  await badge.waitFor();
  await axe(tab.page, 'a page in preview');
  await badge.getByRole('link', { name: 'Exit' }).click();
  await tab.page.locator('h1', { hasText: heads }).waitFor({ timeout: 10_000 });
  expect(new URL(tab.page.url()).pathname === path && (await badge.count()) === 0, `leaving preview went to ${tab.page.url()}`);
  expect(tab.errors.length === 0, `the preview tab logged ${tab.errors.join(' | ')}`);
  await tab.context.close();
  ok('a preview link: the badge, from page to page, and Exit back to the live page');

  // As it was, for the next run.
  await author('PATCH', `entries/${entry}`, { locale: 'en', set: { heading: original.heading, kind: original.kind, body: original.body, sections: original.sections } });
  await author('POST', `entries/${entry}/publish`, {});
  await until('the article isn\'t as it was', async () => (await live()).includes(`>${original.heading}</h1>`));
}

/** The site's pages as visitors see them: pictures of both sites, axe, and nothing logged. */
async function look() {
  const paths = ['/', '/nb', '/about/workshop', '/journal', '/journal/2026/layering-for-autumn-hikes', '/search?q=layering', '/nope'];
  // The help centre in the browser at its own host name (*.localhost is the loopback): the Razor site only, since the
  // TanStack one answers it at another port.
  const docsPaths = ['/', '/care', '/care/washing-shells', '/nb/stell/vask-skalljakker'];
  const devices = { desktop: { viewport: { width: 1440, height: 900 } }, phone: { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true } };
  for (const [device, options] of Object.entries(devices)) {
    for (const colorScheme of ['light', 'dark']) {
      for (const [name, base, pages] of [['razor', SITE, paths], ['tanstack', WEB, paths], ['razor-docs', DOCS, docsPaths]]) {
        const { context, page, errors } = await open({ ...options, colorScheme });
        // The TanStack site's images are the CMS host's, which a proxy in front of both serves.
        await context.route(`${WEB}/api/query/**`, async (route) => route.fulfill({ response: await route.fetch({ url: route.request().url().replace(WEB, SITE) }) }));
        for (const path of pages) {
          await page.goto(base + path, { waitUntil: 'networkidle' });
          // Every lazy image, then back to the top for the picture.
          await page.evaluate(async () => {
            for (let y = 0; y < document.body.scrollHeight; y += 400) {
              window.scrollTo(0, y);
              await new Promise((r) => setTimeout(r, 20));
            }
            window.scrollTo(0, 0);
            await Promise.all([...document.images].map((i) => i.decode().catch(() => {})));
          });
          const label = `${path === '/' ? 'front' : path.split('/').pop()}-${device}-${colorScheme}`;
          await page.screenshot({ path: `${SHOTS}/${label}-${name}.png`, fullPage: true });
          if (name === 'tanstack') continue;
          await axe(page, `${path} (${device}, ${colorScheme})`);
          const wide = await page.evaluate(() => document.documentElement.scrollWidth - innerWidth);
          expect(wide <= 0, `${path} scrolls sideways by ${wide} px (${device})`);
          expect((await page.evaluate(() => [...document.images].filter((i) => i.naturalWidth === 0).length)) === 0, `${path} has a broken image`);
        }
        const logged = errors.filter((e) => !/status of 404 .*\/nope\)$/.test(e));
        if (name !== 'tanstack') expect(logged.length === 0, `the site logged ${logged.join(' | ')}`);
        await context.close();
      }
    }
  }
  ok(`${paths.length} pages and ${docsPaths.length} of the help centre on a desktop and a phone, light and dark: axe, no errors, no sideways scroll`);
}

// ---------------------------------------------------------------- the help centre in preview

/**
 * The help centre's draft, previewed with a token of its site: at the address the host builds for the docs site (its own
 * origin, on the Razor site) and through the TanStack site's preview route, where the token picks the site whatever the
 * host name. Visitors see the published guide, and a token of the main site doesn't show the help centre's pages.
 */
async function docsPreview() {
  const path = '/pitching-skjold-2';
  const resolved = await (await fetch(`${ADMIN}/api/query/v1/sites/docs/resolve?path=${path}`)).json();
  const entry = resolved.entry.id;
  const original = resolved.entry.fields.heading;
  const drafted = `${original}, drafted`;
  await author('PATCH', `entries/${entry}`, { locale: 'en', set: { heading: drafted } });
  try {
    const token = await author('POST', 'preview-tokens', { site: 'docs', shared: true });
    expect(token.token.site === 'docs' && new URL(token.url).origin === new URL(DOCS).origin, `the help centre's preview address is ${token.url}`);
    const at = (url) => url.replace(/\?path=[^#]*#/, `?path=${encodeURIComponent(path)}#`);
    for (const [name, url] of [['razor', at(token.url)], ['tanstack', at(`${WEB}/__aronia/preview?path=/#token=${token.secret}`)]]) {
      const { context, page, errors } = await open();
      await page.goto(url);
      await page.waitForURL((u) => u.pathname === path, { timeout: 15_000 });
      await until(async () => `${name} doesn't show the help centre's draft: ${await textOf(page.locator('h1'))}`, async () => (await textOf(page.locator('h1'))) === drafted);
      expect((await textOf(page.locator('.site-header .wordmark-sub'))) === 'Help', `${name} previews the guide in the ${await textOf(page.locator('.site-header .wordmark-sub'))} site's frame`);
      await page.screenshot({ path: `${SHOTS}/docs-preview-${name}.png` });
      expect(errors.length === 0, `${name} logged ${errors.join(' | ')}`);
      await context.close();
    }
    const live = (await getByName(SITE, DOCS, path)).body;
    expect(live.includes(original) && !live.includes(drafted), 'the draft shows to visitors');
    // A token of the main site reads the main site, where the guide isn't.
    const other = await author('POST', 'preview-tokens', { site: 'main', shared: true });
    const { context, page } = await open();
    await page.goto(at(`${WEB}/__aronia/preview?path=/#token=${other.secret}`));
    await page.waitForURL((u) => u.pathname === path, { timeout: 15_000 });
    expect((await textOf(page.locator('h1'))) === 'Page not found', `a token of the main site shows ${await textOf(page.locator('h1'))} at ${path}`);
    await context.close();
    ok('the help centre previews with a token of its own site on both front ends (at its own origin on the Razor site); visitors and a main-site token see none of it');
  } finally {
    await author('PATCH', `entries/${entry}`, { locale: 'en', set: { heading: original } });
  }
}

// ---------------------------------------------------------------- the CMS's addresses, and a host that serves the site alone

/** Makes an unpublished page at /admin, or finds the one an earlier flow made. */
async function adminPage() {
  const routes = await (await fetch(`${ADMIN}/api/query/v1/sites/main/resolve?path=/`)).json();
  const found = await author('GET', 'entries?type=landingPage&site=main&q=An%20admin%20page');
  if (found.items.length > 0) return found.items[0].id;
  const created = await author('POST', 'entries', { type: 'landingPage', site: 'main', locale: 'en', parent: routes.entry.id, fields: { slug: 'admin', heading: 'An admin page' } });
  return created.entry.id;
}

const publish = (entry) =>
  fetch(`${ADMIN}/api/authoring/v1/entries/${entry}/publish`, { method: 'POST', headers: { authorization: `Bearer ${TOKEN}`, 'content-type': 'application/json' }, body: '{}' });

async function refused() {
  const entry = await adminPage();
  const response = await publish(entry);
  const problem = await response.json();
  expect(response.status === 422 && problem.reason === 'addressReserved' && problem.path === '/admin', `publishing a page at /admin answers ${response.status}: ${JSON.stringify(problem)}`);
  // The admin says so too, in its own words.
  const { context, page, errors } = await open();
  await page.goto(`${ADMIN}/admin/entries/${entry}?locale=en`);
  await page.getByRole('button', { name: 'Continue as the local developer' }).click();
  await page.getByTestId('editor-publish').click();
  const problems = page.getByTestId('publish-problems');
  await problems.waitFor({ timeout: 15_000 });
  expect(/This address belongs to the CMS or to the site itself/.test(await problems.textContent()), `the dialog says ${await problems.textContent()}`);
  await page.screenshot({ path: `${SHOTS}/address-reserved.png` });
  // The pane asks for the page at /admin, which is the CMS's own there and never framed: the browser says so, sooner or later.
  const logged = errors.filter((e) => !/status of 422/.test(e) && !/^Framing .*frame-ancestors 'none'/.test(e) && !isFaviconLook(e));
  expect(logged.length === 0, `the admin logged ${logged.join(' | ')}`);
  await context.close();
  ok('a page at /admin is refused where the site and the CMS share a host name, and the admin says why');
}

async function siteonly() {
  const listed = [...(await get(SITE, '/sitemap.xml')).body.matchAll(/<loc>([^<]+)<\/loc>/g)].map((m) => new URL(m[1]).pathname);
  expect(listed.length > 15, `the sitemap lists ${listed.join(', ')}`);
  const images = new Set();
  for (const path of [...listed, '/nope', '/nb/nope', '/about-us', '/blog', '/robots.txt', '/sitemap.xml']) {
    const [alone, cms] = await Promise.all([get(SITE, path), getByName(ADMIN, SITE, path)]);
    for (const header of ['location', 'cache-control', 'cache-tag', 'content-type']) {
      // Tags are in the order the page's reads finished.
      const value = (response) => response.headers.get(header)?.split(',').sort().join();
      expect(value(alone) === value(cms), `${path}: ${header} is ${value(alone)} here and ${value(cms)} from the host with the CMS`);
    }
    expect(alone.status === cms.status && alone.body === cms.body, `${path} isn't the page the host with the CMS serves (${alone.status}, ${cms.status})`);
    for (const [, set] of alone.body.matchAll(/srcset="([^"]+)"/g)) set.split(', ').forEach((c) => images.add(c.split(' ')[0].replaceAll('&amp;', '&')));
  }
  ok(`${listed.length + 6} addresses answer the same as from the host with the CMS`);
  expect(images.size > 10 && [...images].every((i) => i.startsWith('/__aronia/')), `images are at ${[...images].slice(0, 3).join(', ')}`);
  for (const image of images) {
    const response = await fetch(SITE + image);
    await response.arrayBuffer();
    expect(response.status === 200 && response.headers.get('content-type').startsWith('image/'), `${image} answers ${response.status}`);
  }
  ok(`images from /__aronia (${images.size})`);

  // Nothing of the CMS's is here: each address is the site's own 404 page.
  for (const path of ['/admin', '/api/authoring/v1/operations', '/api/query/v1/sites', '/auth/signin', '/oauth/token', '/mcp', '/health/ready', '/.well-known/oauth-authorization-server', '/llms.txt']) {
    const response = await get(SITE, path);
    expect(response.status === 404 && /<main/.test(response.body), `${path} answers ${response.status} on the site-only host`);
  }
  for (const path of ['/__aronia/health/live', '/__aronia/health/ready', '/__aronia/api/query/v1/sites']) expect((await get(SITE, path)).status === 200, `${path} isn't there`);
  // And nothing of the site's is where the CMS is.
  for (const path of ['/', '/about', '/__aronia/preview?path=/']) expect((await get(ADMIN, path)).status === 404, `${path} answers on the CMS's host name`);
  ok('no admin, sign-in, MCP server or Authoring API here, and no pages on the CMS\'s host name');

  // What the site counts reaches the CMS, by its database user that may only read: a browser's view, and a bot's fetch.
  const read = '/about/workshop';
  const id = (await (await fetch(`${ADMIN}/api/query/v1/sites/main/resolve?path=${read}`)).json()).entry.id;
  const visitor = await open();
  const posted = visitor.page.waitForResponse((r) => new URL(r.url()).pathname === '/__aronia/collect');
  await visitor.page.goto(SITE + read);
  expect((await posted).status() === 204, `the view was answered ${(await posted).status()}`);
  await visitor.page.waitForTimeout(500);
  expect(visitor.errors.length === 0, `the page logged ${visitor.errors.join(' | ')}`);
  await visitor.context.close();
  await fetch(SITE + read, { headers: { 'user-agent': 'Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; GPTBot/1.3; +https://openai.com/gptbot)' } });
  let counted;
  await until(() => `the CMS has counted ${JSON.stringify(counted)}`, async () => {
    const { views, fetches } = await author('GET', `statistics/entries/${id}`);
    counted = { views, fetches };
    return views === 1 && fetches === 1;
  }, 30);
  ok('a view and a bot\'s fetch are counted in the CMS, sent by a host whose database user may only read');

  // The page at /admin is the site's now.
  const entry = await adminPage();
  expect((await publish(entry)).status === 200, 'a page at /admin is refused on a host name the CMS doesn\'t have');
  await until('the page at /admin doesn\'t show', async () => /<h1[^>]*>An admin page/.test((await get(SITE, '/admin')).body));
  const admin = await get(ADMIN, '/admin/');
  expect(/aronia-config/.test(admin.body), `the admin isn't at its own address any more: ${admin.status} ${admin.headers.get('location')} ${admin.body.slice(0, 300)}`);
  await author('POST', `entries/${entry}/unpublish`, {});
  await until('the page at /admin is still there', async () => (await get(SITE, '/admin')).status === 404);
  ok('a page at /admin publishes and shows, published and taken down by the other host');
}

// ---------------------------------------------------------------- outside development, and without a database

/**
 * The site's pages under their policy in a browser, and an article's draft in a pane at the CMS's origin (scripts/site-browser.mjs).
 * The TanStack site is asked without images: the Razor host's are at its own address.
 */
async function policyHolds(label, site, { react, images }) {
  const path = '/journal/2026/layering-for-autumn-hikes';
  const { entry } = await (await fetch(`${ADMIN}/api/query/v1/sites/main/resolve?path=${path}`)).json();
  const heading = 'Drafted under the policy';
  await author('PATCH', `entries/${entry.id}`, { locale: 'en', set: { heading } });
  try {
    const { secret } = await author('POST', 'preview-tokens', { site: 'main', shared: true });
    const h1 = (page) => page.replace(/^.*?<h1[^>]*>(.*?)<\/h1>.*$/s, '$1').replace(/<[^>]*>/g, '');
    const headed = async (at) => h1((await get(site, at)).body);
    await checkSite(browser, {
      label, site, react, images, pages: { '/': await headed('/'), '/nb': await headed('/nb'), [path]: entry.fields.heading, '/search?q=layering': await headed('/search?q=layering'), '/nope': 'Page not found' },
      click: { href: '/about', h1: await headed('/about') }, preview: { cms: ADMIN, token: secret, path, h1: heading },
    });
  } finally {
    await author('PATCH', `entries/${entry.id}`, { locale: 'en', set: { heading: entry.fields.heading } });
  }
}

/** The sample's contact form: cached page, JavaScript errors and send, keyboard-only, without JavaScript, and preview. */
async function forms() {
  const label = env('E2E_LABEL', 'same-origin');
  const contact = '/contact';
  const pageOf = (path) => new URL(path, SITE).pathname;
  const fill = async (page, { name = 'Ada', email = 'ada@example.com', message = 'Hello from the browser.', groups = true } = {}) => {
    await page.locator('input[name="answers[name]"]').fill(name);
    await page.locator('input[name="answers[email]"]').fill(email);
    if (groups) {
      await page.getByLabel('An order').check();
      await page.getByLabel('Clothing').check();
    }
    await page.locator('textarea[name="answers[message]"]').fill(message);
    if (groups) await page.getByLabel('I agree that you may contact me by email.').check();
  };
  const first = await get(SITE, contact);
  expect(first.status === 200 && first.body.includes('data-aronia-form'), `${contact} has no form`);
  expect(!first.body.includes('aronia-form-errors') && !first.body.includes('aronia-form-sent'), 'the cached form page holds an answer or a message');
  const cached = await get(SITE, contact);
  expect(cached.headers.get('x-aronia-cache') === 'hit', `${contact} is not kept in the page cache (${cached.headers.get('x-aronia-cache')})`);
  ok(`${label}: the contact form's page is kept in the page cache, with no answers or message in it`);

  // With JavaScript: an error in place, then the message in place, and the cached page unchanged.
  const tab = await open();
  await tab.page.goto(SITE + contact, { waitUntil: 'networkidle' });
  await axe(tab.page, `${label} contact form`);
  await fill(tab.page, { email: 'not an email', groups: false });
  await tab.page.getByRole('button', { name: 'Send' }).click();
  const summary = tab.page.locator('.aronia-form-errors');
  await summary.waitFor({ timeout: 15_000 });
  expect(pageOf(tab.page.url()) === contact, `sending an invalid form navigated to ${tab.page.url()}`);
  expect((await textOf(summary)).includes('There are problems with your answers.'), `the summary says ${await textOf(summary)}`);
  expect((await tab.page.locator('input[name="answers[email]"]').inputValue()) === 'not an email', 'the invalid answer was lost');
  expect((await tab.page.locator('input[name="answers[email]"]').getAttribute('aria-invalid')) === 'true', 'the email field is not marked invalid');
  expect((await tab.page.locator('input[name="answers[name]"]').getAttribute('aria-invalid')) === null, 'the name field is marked invalid');
  expect((await tab.page.getByRole('radiogroup').getAttribute('aria-invalid')) === 'true', 'the one-choice group is not marked invalid');
  expect(await tab.page.evaluate(() => document.activeElement?.classList.contains('aronia-form-errors')), 'the error summary did not take focus');
  await axe(tab.page, `${label} contact form with errors`);
  await tab.page.screenshot({ path: `${SHOTS}/forms-error-${label}-desktop.png` });
  await tab.page.getByLabel('An order').check();
  await tab.page.getByLabel('Clothing').check();
  await tab.page.getByLabel('I agree that you may contact me by email.').check();
  await tab.page.locator('input[name="answers[email]"]').fill('ada@example.com');
  await tab.page.getByRole('button', { name: 'Send' }).click();
  const sent = tab.page.locator('.aronia-form-sent');
  await sent.waitFor({ timeout: 15_000 });
  expect((await textOf(sent)).includes('Thank you for your message.'), `the sent message says ${await textOf(sent)}`);
  expect(pageOf(tab.page.url()) === contact, `sending navigated to ${tab.page.url()}`);
  expect((await tab.page.locator('.aronia-form-errors').count()) === 0, 'the error summary stayed after sending');
  const after = await get(SITE, contact);
  expect(after.headers.get('x-aronia-cache') === 'hit' && !after.body.includes('aronia-form-sent') && !after.body.includes('Ada'), 'the sent message reached the cached page or another visitor');
  expect(tab.errors.filter((e) => !/status of 422/.test(e)).length === 0, `the page logged ${tab.errors.join(' | ')}`);
  ok(`${label}: with JavaScript the error shows in place and the form sends without loading the page again; the cached page is unchanged`);
  await tab.context.close();

  // A site's own markup, built the way FormView.ChildContent and FormContext.FieldAttributes make it, with the script running.
  const custom = await open();
  await custom.page.goto(SITE + contact, { waitUntil: 'networkidle' });
  await custom.page.evaluate(() => {
    const old = document.querySelector('form[data-aronia-form]');
    if (!old) throw new Error('no form');
    const formId = old.querySelector('input[name="form"]')?.value ?? '';
    const form = document.createElement('form');
    form.setAttribute('method', 'post');
    form.setAttribute('action', '/__aronia/form');
    form.setAttribute('novalidate', '');
    form.dataset.aroniaForm = '';
    form.dataset.aroniaEndpoint = '/__aronia/form';
    form.dataset.aroniaTryAgain = old.dataset.aroniaTryAgain ?? '';
    form.dataset.aroniaCannotSend = old.dataset.aroniaCannotSend ?? '';
    form.dataset.aroniaSummary = old.dataset.aroniaSummary ?? '';
    form.dataset.aroniaSummaryId = 'custom-e2e-summary';
    form.dataset.customForm = 'true';
    const hidden = (name, value) => {
      const input = document.createElement('input');
      input.type = 'hidden'; input.name = name; input.value = value; form.append(input);
    };
    hidden('form', formId); hidden('locale', 'en'); hidden('page', '/contact'); hidden('instance', '0');
    const field = (key, label, html) => {
      const div = document.createElement('div');
      div.dataset.aroniaInput = key; div.dataset.aroniaLabel = label; div.dataset.aroniaErrorId = `custom-${key}-error`;
      div.innerHTML = html;
      form.append(div);
    };
    field('name', 'Your name', '<label>Your name</label><input id="custom-name" name="answers[name]" value="Custom Ada" />');
    field('email', 'Email', '<label>Email</label><input id="custom-email" name="answers[email]" value="not an email" />');
    field('topic', 'Topic', '<label><input id="custom-topic" type="radio" name="answers[topic]" value="order" checked /> An order</label>');
    field('products', 'Products', '<label><input id="custom-products" type="checkbox" name="answers[products]" value="clothing" checked /> Clothing</label>');
    field('message', 'Message', '<label>Message</label><textarea id="custom-message" name="answers[message]">Custom markup.</textarea>');
    field('agree', 'I agree', '<label><input id="custom-agree" type="checkbox" name="answers[agree]" value="true" checked /> I agree</label>');
    const button = document.createElement('button');
    button.type = 'submit'; button.textContent = 'Send custom'; form.append(button);
    old.replaceWith(form);
  });
  await custom.page.getByRole('button', { name: 'Send custom' }).click();
  const customSummary = custom.page.locator('.aronia-form-errors');
  await customSummary.waitFor({ timeout: 15_000 });
  expect(await custom.page.evaluate(() => document.querySelector('form[data-aronia-form]')?.firstElementChild?.classList.contains('aronia-form-errors')),
    'the custom form error summary is not first in the form');
  expect((await textOf(customSummary)).includes('Email: Enter a valid email address.'), `the custom summary says ${await textOf(customSummary)}`);
  expect((await custom.page.locator('input[name="answers[email]"]').getAttribute('aria-invalid')) === 'true', 'the custom form did not mark its email field invalid');
  expect((await custom.page.locator('input[name="answers[name]"]').getAttribute('aria-invalid')) === null, 'the custom form marked its name field invalid');
  await custom.page.locator('input[name="answers[email]"]').fill('custom@example.com');
  await custom.page.getByRole('button', { name: 'Send custom' }).click();
  await custom.page.locator('.aronia-form-sent').waitFor({ timeout: 15_000 });
  expect((await textOf(custom.page.locator('.aronia-form-sent'))).includes('Thank you for your message.'), 'the custom form did not show the sent message');
  expect(custom.errors.filter((e) => !/status of 422/.test(e)).length === 0, `the custom form logged ${custom.errors.join(' | ')}`);
  ok(`${label}: a site's own form markup shows its 422 errors in place and sends with the script`);
  await custom.context.close();

  // Keyboard only: Tab to each field, type, Tab to the button, Enter.
  const keys = await open();
  await keys.page.goto(SITE + contact, { waitUntil: 'networkidle' });
  const focused = () => keys.page.evaluate(() => ({
    name: document.activeElement?.getAttribute('name') ?? null,
    tag: document.activeElement?.tagName ?? null,
    type: document.activeElement?.getAttribute('type') ?? null,
  }));
  const tabTo = async (test) => {
    for (let i = 0; i < 30; i++) {
      await keys.page.keyboard.press('Tab');
      const at = await focused();
      if (test(at)) return true;
    }
    return false;
  };
  expect(await tabTo((at) => at.name === 'answers[name]'), 'Tab never reached the name field');
  await keys.page.keyboard.type('Keyboard Ada');
  expect(await tabTo((at) => at.name === 'answers[email]'), 'Tab never reached the email field');
  await keys.page.keyboard.type('keyboard@example.com');
  expect(await tabTo((at) => at.name === 'answers[topic]'), 'Tab never reached the one-choice group');
  await keys.page.keyboard.press('Space');
  expect(await tabTo((at) => at.name === 'answers[products]'), 'Tab never reached the several-choices group');
  await keys.page.keyboard.press('Space');
  expect(await tabTo((at) => at.name === 'answers[message]'), 'Tab never reached the message field');
  await keys.page.keyboard.type('Typed with the keyboard.');
  expect(await tabTo((at) => at.name === 'answers[agree]'), 'Tab never reached the checkbox');
  await keys.page.keyboard.press('Space');
  expect(await tabTo((at) => at.tag === 'BUTTON' && at.type === 'submit'), 'Tab never reached the send button');
  await keys.page.keyboard.press('Enter');
  await keys.page.locator('.aronia-form-sent').waitFor({ timeout: 15_000 });
  expect((await textOf(keys.page.locator('.aronia-form-sent'))).includes('Thank you for your message.'), 'the keyboard-only send did not show the message');
  expect(keys.errors.filter((e) => !/status of 422/.test(e)).length === 0, `the keyboard pass logged ${keys.errors.join(' | ')}`);
  ok(`${label}: a keyboard-only pass reaches and sends the form`);
  await keys.context.close();

  // Without JavaScript: the error is the posted page again with 422, the answers and a summary; then the message after 303.
  const plain = await browser.newContext({ viewport: { width: 1440, height: 900 }, javaScriptEnabled: false });
  const plainPage = await plain.newPage();
  await plainPage.goto(SITE + contact);
  await fill(plainPage, { name: 'Plain Ada', email: 'not an email', message: 'Without JavaScript.', groups: false });
  await plainPage.getByRole('button', { name: 'Send' }).click();
  await plainPage.locator('.aronia-form-errors').waitFor({ timeout: 15_000 });
  expect((await textOf(plainPage.locator('h1'))) === 'Contact us' && (await plainPage.locator('form input[name="page"][value="/contact"]').count()) === 1,
    `a plain invalid post did not render the form's page: ${plainPage.url()}`);
  expect((await textOf(plainPage.locator('.aronia-form-errors'))).includes('There are problems with your answers.'), 'the plain form has no error summary');
  expect((await plainPage.locator('input[name="answers[name]"]').inputValue()) === 'Plain Ada', 'the plain form lost the name');
  expect((await plainPage.locator('input[name="answers[email]"]').inputValue()) === 'not an email', 'the plain form lost the invalid email');
  expect(await plainPage.evaluate(() => document.activeElement?.classList.contains('aronia-form-errors')), 'the summary did not take focus without JavaScript');
  await plainPage.screenshot({ path: `${SHOTS}/forms-error-${label}-no-js.png` });
  await plainPage.getByLabel('An order').check();
  await plainPage.getByLabel('Clothing').check();
  await plainPage.getByLabel('I agree that you may contact me by email.').check();
  await plainPage.locator('input[name="answers[email]"]').fill('plain@example.com');
  await plainPage.getByRole('button', { name: 'Send' }).click();
  await plainPage.locator('.aronia-form-sent').waitFor({ timeout: 15_000 });
  expect(pageOf(plainPage.url()) === contact, `a plain valid post went to ${plainPage.url()}`);
  expect((await textOf(plainPage.locator('.aronia-form-sent'))).includes('Thank you for your message.'), 'the plain form post did not show the message');
  ok(`${label}: without JavaScript the page comes back with 422, its errors and answers, and then the message`);
  await plain.close();

  // Preview: the form says it is a preview, and sending checks and shows the message without storing.
  const token = await author('POST', 'preview-tokens', { site: 'main', shared: true });
  const previewTab = await open();
  await previewTab.page.goto(`${SITE}/__aronia/preview?path=${encodeURIComponent(contact)}#token=${token.secret}`);
  await previewTab.page.waitForURL((url) => url.pathname === contact, { timeout: 15_000 });
  const note = previewTab.page.locator('.aronia-form-preview');
  await note.waitFor({ timeout: 15_000 });
  expect((await textOf(note)).includes('Preview: nothing is sent or stored.'), `the preview note says ${await textOf(note)}`);
  await axe(previewTab.page, `${label} contact form in preview`);
  await previewTab.page.screenshot({ path: `${SHOTS}/forms-preview-${label}-desktop.png` });
  await fill(previewTab.page, { name: 'Preview Ada', email: 'preview@example.com', message: 'In preview.' });
  await previewTab.page.getByRole('button', { name: 'Send' }).click();
  await previewTab.page.locator('.aronia-form-sent').waitFor({ timeout: 15_000 });
  expect((await textOf(previewTab.page.locator('.aronia-form-sent'))).includes('Thank you for your message.'), 'a preview send did not show the message');
  expect(previewTab.errors.filter((e) => !/status of 422/.test(e)).length === 0, `the preview page logged ${previewTab.errors.join(' | ')}`);
  ok(`${label}: in preview the form says so and a send shows the message`);
  await previewTab.context.close();
}

/** The contact form on a site-only host whose CMS host is stopped: 503 and the try-again message, with and without JavaScript. */
async function formsDown() {
  const contact = '/contact';
  const first = await get(SITE, contact);
  expect(first.status === 200 && first.body.includes('data-aronia-form'), `${contact} on the site-only host has no form`);
  const tab = await open();
  await tab.page.goto(SITE + contact, { waitUntil: 'networkidle' });
  for (const [selector, value] of [['input[name="answers[name]"]', 'Offline Ada'], ['input[name="answers[email]"]', 'offline@example.com'], ['textarea[name="answers[message]"]', 'The CMS is stopped.']]) {
    await tab.page.locator(selector).fill(value);
  }
  await tab.page.getByLabel('An order').check();
  await tab.page.getByLabel('Clothing').check();
  await tab.page.getByLabel('I agree that you may contact me by email.').check();
  await tab.page.getByRole('button', { name: 'Send' }).click();
  const notice = tab.page.locator('.aronia-form-notice');
  await notice.waitFor({ timeout: 20_000 });
  expect((await textOf(notice)).includes('Something went wrong. Your answers are still here. Please try again.'), `the notice says ${await textOf(notice)}`);
  expect((await tab.page.locator('input[name="answers[name]"]').inputValue()) === 'Offline Ada' && (await tab.page.locator('input[name="answers[email]"]').inputValue()) === 'offline@example.com',
    'the answers were not kept when the CMS was stopped');
  await tab.context.close();
  const plain = await browser.newContext({ viewport: { width: 1440, height: 900 }, javaScriptEnabled: false });
  const plainPage = await plain.newPage();
  await plainPage.goto(SITE + contact);
  for (const [selector, value] of [['input[name="answers[name]"]', 'Offline Plain Ada'], ['input[name="answers[email]"]', 'offline@example.com'], ['textarea[name="answers[message]"]', 'The CMS is stopped.']]) {
    await plainPage.locator(selector).fill(value);
  }
  await plainPage.getByLabel('An order').check();
  await plainPage.getByLabel('Clothing').check();
  await plainPage.getByLabel('I agree that you may contact me by email.').check();
  await Promise.all([plainPage.waitForNavigation(), plainPage.getByRole('button', { name: 'Send' }).click()]);
  expect((await textOf(plainPage.locator('.aronia-form-notice'))).includes('Something went wrong. Your answers are still here. Please try again.'), 'a plain post with the CMS stopped did not ask to try again');
  expect((await plainPage.locator('input[name="answers[name]"]').inputValue()) === 'Offline Plain Ada', 'a plain post with the CMS stopped lost its answers');
  ok('with the CMS stopped, the site-only host asks the visitor to try again and keeps the answers, with and without JavaScript');
  await plain.close();
}

async function production() {
  const article = '/journal/2026/layering-for-autumn-hikes';
  const parser = await browser.newPage();
  const read = async (response) => parser.evaluate(readPage, { html: response.body, base: SITE });
  for (const [path, status] of [['/', 200], ['/nb', 200], [article, 200], ['/nope', 404], ['/about-us', 301]]) {
    const response = await get(SITE, path);
    expect(response.status === status, `${path} answers ${response.status}`);
    expect(/s-maxage=\d+/.test(response.headers.get('cache-control')) && tagsOf(response).size > 0, `${path} isn't cacheable: ${response.headers.get('cache-control')}`);
  }
  const page = await get(SITE, article);
  const { head } = await read(page);
  expect(head.canonical === SITE + article && head.robots === null && head.jsonLd.length === 1, `the article's head reads ${JSON.stringify(head)}`);
  // A stylesheet's name changes with its content, so browsers keep it, and it is served compressed.
  for (const [, sheet] of page.body.matchAll(/<link rel="stylesheet" href="([^"]+)"/g)) {
    const response = await fetch(SITE + sheet, { headers: { 'accept-encoding': 'br' } });
    await response.arrayBuffer();
    expect(response.status === 200 && response.headers.get('cache-control').includes('immutable') && response.headers.get('content-encoding') === 'br',
      `${sheet} answers ${response.status}, ${response.headers.get('cache-control')}, ${response.headers.get('content-encoding')}`);
  }
  ok('the published site in Production: pages, a 404, a redirect, and stylesheets browsers keep');
  await policyHolds('the Razor site in Production', SITE, { react: false, images: true });
}

async function down() {
  const parser = await browser.newPage();
  for (const [path, heading] of [['/about', 'Something went wrong'], ['/nb/om-oss', 'Noe gikk galt']]) {
    const response = await get(SITE, path);
    expect(response.status === 503 && response.headers.get('retry-after') !== null, `${path} answers ${response.status} without its database`);
    expect(/no-store/.test(response.headers.get('cache-control')) && tagsOf(response).size === 0, `the error page could be cached: ${response.headers.get('cache-control')}`);
    const page = await parser.evaluate(readPage, { html: response.body, base: SITE });
    expect(page.outline[0] === `H1 ${heading}`, `the error page reads ${JSON.stringify(page.lines)}`);
    expect(/noindex/.test(page.head.robots ?? ''), `the error page's robots: ${page.head.robots}`);
    expect(!/Npgsql|Exception|127\.0\.0\.1/.test(response.body), 'the error page tells visitors what went wrong inside');
  }
  // Beside the pages: the same status and headers, in a line of text.
  const enter = await fetch(`${SITE}/__aronia/preview`, { method: 'POST', headers: { origin: new URL(SITE).origin }, body: new URLSearchParams({ token: `arp_${'a'.repeat(43)}`, path: '/' }) });
  for (const [path, response] of [['/sitemap.xml', await fetch(`${SITE}/sitemap.xml`)], ['entering a preview', enter]]) {
    const text = await response.text();
    expect(response.status === 503 && response.headers.get('retry-after') !== null && /no-store/.test(response.headers.get('cache-control')),
      `${path} answers ${response.status} (${response.headers.get('cache-control')}) without its database`);
    expect(text === 'Something went wrong', `${path} says ${text}`);
  }
  const tab = await open();
  await tab.page.goto(`${SITE}/about`, { waitUntil: 'networkidle' });
  await axe(tab.page, 'the error page');
  await tab.page.screenshot({ path: `${SHOTS}/error-page.png` });
  await tab.context.close();
  ok('without its database the site says so in its own words (503, in both locales), and says nothing more');
}

try {
  const flow =
    { compare, policy: () => policyHolds('the built TanStack site', WEB, { react: true, images: false }), docs: docsPreview, look, preview, refused, siteonly, forms, 'forms-down': formsDown, production, down }[process.argv[2]] ?? fail(`no flow ${process.argv[2]}`);
  await flow();
} catch (error) {
  console.error(`FAIL: ${error.stack ?? error}`);
  process.exitCode = 1;
} finally {
  await browser.close();
}
