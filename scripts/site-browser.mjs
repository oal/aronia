// A site's pages in headless Chromium, under the policy they are sent with (docs/spec/09-security.md#a-sites-pages): what
// e2e-template.sh and e2e-razor.sh ask of every front end. Any violation of the policy, or error in the console, fails.
//
//   node scripts/site-browser.mjs <playwright dir> '<JSON of checkSite's options>'
import { readFileSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { pathToFileURL } from 'node:url';
import { gotoQuiet, quiet as waitQuiet, trackNetwork } from './quiet.mjs';

const ok = (text) => console.log(`  ok: ${text}`);
const expect = (condition, text) => {
  if (!condition) throw new Error(text);
};
// Preview marks text with invisible characters.
const clean = (text) => (text ?? '').replace(/[\u200b-\u200d\u2060-\u2064\ufeff]/g, '').replace(/\s+/g, ' ').trim();

/** How a browser for checkSite is started: the page that frames the preview is made up here, and Chromium would keep such a page from asking for anything on this machine. */
export const LAUNCH = { args: ['--disable-features=LocalNetworkAccessChecks'] };

/**
 * @param browser Playwright's Chromium, launched with LAUNCH.
 * @param options.label What the site is called here.
 * @param options.site Its origin.
 * @param options.pages Paths and the text of each page's h1: `{ "/": "Welcome" }`. A page whose h1 is "Page not found" answers 404.
 * @param options.strict Whether the pages carry a full policy (production), or the looser one of development.
 * @param options.images Whether the images answer at the site: false where its CMS gives them addresses of its own host only.
 * @param options.react Whether React takes the pages over in the browser (TanStack Start).
 * @param options.click A link to follow, from the first page: `{ href, h1, soft }`; soft when the page's scripts do it without a new document.
 * @param options.pager A list with numbered pages (`"/"`): at 320px wide the page doesn't scroll sideways, and Next moves [aria-current=page] to page 2.
 * @param options.preview The preview pane: `{ cms, token, path, h1 }`, the CMS's origin, a preview token, and the draft's heading.
 * @param options.edit Hot reload: `{ file, from, to, selector }`, a change to a source file that must show in the open page.
 * @param options.move A move between two languages in the same document: `{ from, to, h1, before, expect }`; after history.pushState and popstate, waits for the h1 and checks the shell values.
 */
export async function checkSite(browser, { label, site, pages, strict = true, images = true, react = false, click, pager, preview, edit, move }) {
  const open = async (viewport = { width: 1280, height: 900 }) => {
    const context = await browser.newContext({ viewport });
    const errors = [];
    await context.exposeBinding('aroniaViolation', (_, text) => errors.push(`CSP: ${text}`));
    await context.addInitScript(() => document.addEventListener('securitypolicyviolation', (e) => window.aroniaViolation(`${e.violatedDirective} ${e.blockedURI} on ${location.href}`)));
    const page = await context.newPage();
    trackNetwork(page);
    page.on('console', (m) => m.type() === 'error' && errors.push(`${m.text()} (${m.location().url})`));
    page.on('pageerror', (e) => errors.push(String(e)));
    return { context, page, errors };
  };
  const quiet = (errors, where) => {
    // The missing page itself is logged as a failed load, and so is a favicon nobody made.
    const said = errors.filter((e) => !/status of 404/.test(e));
    expect(said.length === 0, `${label}, ${where}: ${said.join(' | ')}`);
  };

  const { context, page, errors } = await open();
  let shownImages = 0;
  for (const [path, h1] of Object.entries(pages)) {
    // Twice: the second may come from the page cache.
    for (let turn = 0; turn < 2; turn++) {
      const response = await page.goto(site + path, { waitUntil: 'load' });
      expect(response.status() === (h1 === 'Page not found' ? 404 : 200), `${label}: ${path} answers ${response.status()}`);
      expect(clean(await page.locator('h1').first().textContent()) === h1, `${label}: ${path} is headed "${clean(await page.locator('h1').first().textContent())}"`);
      const headers = response.headers();
      expect(headers['x-content-type-options'] === 'nosniff' && headers['referrer-policy'] === 'strict-origin-when-cross-origin', `${label}: ${path} is sent with ${JSON.stringify(headers)}`);
      const policy = headers['content-security-policy'] ?? '';
      expect(/(^|; ?)frame-ancestors 'self'(;|$)/.test(policy), `${label}: ${path}'s policy is ${policy}`);
      expect(!Object.keys(headers).some((h) => /^aronia-(scripts|preview-admin)$/.test(h)), `${label}: ${path} is sent with an internal header`);
      if (strict) {
        const scripts = /(?:^|; ?)script-src ([^;]*)/.exec(policy)?.[1] ?? '';
        expect(scripts.startsWith("'self'") && !/unsafe|nonce/.test(scripts), `${label}: ${path}'s script-src is "${scripts}"`);
        expect(!/\snonce=/.test(await response.text()), `${label}: ${path} has a nonce in its HTML`);
      }
      if (react) {
        await page.waitForFunction(() => Object.keys(document).some((key) => key.startsWith('__reactContainer')), undefined, { timeout: 15_000 })
          .catch(() => expect(false, `${label}: ${path} isn't hydrated (${errors.join(' | ')})`));
      }
      const shown = await page.evaluate(async () => {
        // Copies, so lazy images load too and the page stays as its scripts expect it.
        return Promise.all([...document.images].map((shown) => {
          const image = new Image();
          image.src = shown.currentSrc || shown.src;
          return image.decode().then(() => null, () => image.src || shown.outerHTML);
        }));
      });
      expect(!images || shown.every((broken) => broken === null), `${label}: ${path} doesn't show ${shown.filter(Boolean).join(' ')} (${errors.join(' | ')})`);
      shownImages += shown.length;
    }
  }
  await waitQuiet(page);
  quiet(errors, 'its pages');
  ok(`${label}: ${Object.keys(pages).length} pages in a browser, ${images ? `${shownImages / 2} images, ` : ''}nothing blocked${react ? ', hydrated' : ''}`);

  if (strict) {
    // The policy does hold, and this would have seen it: an inline script and a script from elsewhere don't run.
    await page.evaluate(() => {
      const inline = document.createElement('script');
      inline.textContent = 'window.strangerRan = true';
      const elsewhere = document.createElement('script');
      elsewhere.src = 'http://127.0.0.1:9/stranger.js';
      document.head.append(inline, elsewhere);
    });
    await page.waitForTimeout(300);
    expect(!(await page.evaluate(() => window.strangerRan)), `${label}: an inline script the site didn't write ran`);
    expect(['inline', 'http://127.0.0.1:9'].every((b) => errors.some((e) => e.startsWith('CSP: script-src') && e.includes(b))), `${label}: the browser reported ${errors.join(' | ')}`);
    errors.length = 0;
    ok(`${label}: a script nobody allowed is blocked, inline or from elsewhere`);
  }

  if (click) {
    await gotoQuiet(page, site + Object.keys(pages)[0]);
    await page.evaluate(() => (window.sameDocument = true));
    await page.locator(`a[href="${click.href}"]`).first().click();
    await page.locator('h1', { hasText: click.h1 }).waitFor({ timeout: 15_000 });
    const same = (await page.evaluate(() => window.sameDocument)) === true;
    expect(same === (click.soft ?? false), `${label}: following a link ${same ? 'kept the document' : 'loaded a new document, so the page\'s scripts didn\'t run'}`);
    await waitQuiet(page);
    quiet(errors, 'following a link');
    ok(`${label}: a link is followed${same ? ' by the page\'s own scripts' : ''}`);
  }

  if (pager) {
    const phone = await open({ width: 320, height: 800 });
    await gotoQuiet(phone.page, site + pager);
    const sideways = await phone.page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth);
    expect(!sideways, `${label}: ${pager} scrolls sideways at 320px`);
    const current = () => phone.page.locator('nav[aria-label="Pages"] span[aria-current="page"]').first().textContent().then((text) => clean(text));
    expect((await current()) === '1', `${label}: ${pager} starts on page ${await current()}, not 1`);
    await phone.page.locator('nav[aria-label="Pages"] a.next').first().click();
    await phone.page.locator('nav[aria-label="Pages"] span[aria-current="page"]', { hasText: '2' }).waitFor({ timeout: 15_000 });
    expect((await current()) === '2', `${label}: Next shows page ${await current()}, not 2`);
    expect(new URL(phone.page.url()).searchParams.get('page') === '2', `${label}: Next didn't address ?page=2 (${phone.page.url()})`);
    quiet(phone.errors, 'the pager at 320px');
    await phone.context.close();
    ok(`${label}: at 320px the pager doesn't scroll sideways, and Next moves to page 2`);
  }

  if (move) {
    const shell = () => page.evaluate(() => ({
      lang: document.documentElement.lang,
      brand: document.querySelector('header .brand')?.getAttribute('href') ?? null,
      search: [...document.querySelectorAll('header nav a')].at(-1)?.getAttribute('href') ?? null,
      feed: document.querySelector('footer a')?.getAttribute('href') ?? null,
      headFeed: document.querySelector('link[type="application/rss+xml"]')?.getAttribute('href') ?? null,
    }));
    await page.goto(site + move.from, { waitUntil: 'networkidle' });
    const before = await shell();
    expect(JSON.stringify(before) === JSON.stringify(move.before), `${label}: before the move the shell is ${JSON.stringify(before)}`);
    // The brand's link at the moment the new page shows: the shell must change with the page, not after it.
    await page.evaluate(({ to, h1 }) => {
      const seen = new MutationObserver(() => {
        if (document.querySelector('h1')?.textContent !== h1) return;
        seen.disconnect();
        window.brandAtMove = document.querySelector('header .brand')?.getAttribute('href') ?? null;
      });
      seen.observe(document, { childList: true, subtree: true, characterData: true });
      history.pushState({}, '', to);
      dispatchEvent(new PopStateEvent('popstate'));
    }, move);
    await page.waitForFunction(
      (expected) => {
        if ((document.querySelector('h1')?.textContent ?? '') !== expected.h1) return false;
        const state = {
          lang: document.documentElement.lang,
          brand: document.querySelector('header .brand')?.getAttribute('href') ?? null,
          search: [...document.querySelectorAll('header nav a')].at(-1)?.getAttribute('href') ?? null,
          feed: document.querySelector('footer a')?.getAttribute('href') ?? null,
          headFeed: document.querySelector('link[type="application/rss+xml"]')?.getAttribute('href') ?? null,
        };
        return Object.entries(expected.expect).every(([key, value]) => state[key] === value);
      },
      { h1: move.h1, expect: move.expect },
      { timeout: 15_000 },
    );
    const brandAtMove = await page.evaluate(() => window.brandAtMove);
    expect(brandAtMove === move.expect.brand, `${label}: when the page changed language the shell still linked to ${brandAtMove}`);
    quiet(errors, 'moving between languages');
    ok(`${label}: a client move to another language updates the page and the shell`);
  }

  if (edit) {
    const source = readFileSync(edit.file, 'utf8');
    expect(source.includes(edit.from), `${edit.file} doesn't have ${edit.from}`);
    await page.goto(site + Object.keys(pages)[0], { waitUntil: 'load' });
    await page.waitForTimeout(1500);
    try {
      writeFileSync(edit.file, source.replace(edit.from, edit.to));
      await page.locator(edit.selector).first().waitFor({ timeout: 30_000 });
      // Vite's watcher leaves out a change that comes within 50 ms of the last one.
      await page.waitForTimeout(1000);
    } finally {
      writeFileSync(edit.file, source);
    }
    await page.locator(edit.selector).first().waitFor({ state: 'detached', timeout: 30_000 });
    quiet(errors, 'hot reload');
    ok(`${label}: a change to a template shows in the open page`);
  }
  await context.close();

  if (preview) {
    // The admin's pane: a page at the admin's origin that frames the preview link, as the admin does (e2e-admin.sh and e2e-razor.sh have the admin itself).
    const framedBy = async (origin, slot) => {
      const tab = await open();
      const link = `${site}/__aronia/preview?path=${preview.path}#token=${preview.token}&admin=${encodeURIComponent(origin)}&slot=${slot}`;
      await tab.context.route(`${origin}/pane`, (route) =>
        route.fulfill({ contentType: 'text/html', body: `<!doctype html><title>Pane</title><script>window.said = []; addEventListener("message", (e) => said.push(e.data && e.data.type));</script><iframe src="${link.replaceAll('&', '&amp;')}" width="1000" height="800"></iframe>` }));
      await tab.page.goto(`${origin}/pane`, { waitUntil: 'load' });
      return { ...tab, frame: tab.page.frameLocator('iframe') };
    };
    const pane = await framedBy(preview.cms, 'browserchecka1');
    try {
      await pane.frame.locator('h1', { hasText: preview.h1 }).waitFor({ timeout: 30_000 });
      await pane.page.waitForFunction(() => window.said.includes('aronia:ready'), undefined, { timeout: 30_000 });
    } catch (error) {
      throw new Error(`${label}: the pane doesn't show the preview with its overlay: ${pane.errors.join(' | ')} (${error.message.split('\n')[0]})`);
    }
    await pane.page.waitForTimeout(500);
    quiet(pane.errors, 'the preview pane');
    await pane.context.close();
    ok(`${label}: the admin's pane shows the draft with its overlay, nothing blocked`);

    const stranger = await framedBy('http://stranger.localhost:9', 'browsercheckb2');
    const deadline = Date.now() + 15_000;
    while (!stranger.errors.some((e) => /frame-ancestors/.test(e)) && Date.now() < deadline) await stranger.page.waitForTimeout(100);
    expect(stranger.errors.some((e) => /frame-ancestors/.test(e)) && (await stranger.frame.locator('h1', { hasText: preview.h1 }).count()) === 0, `${label}: another origin frames the preview (${stranger.errors.join(' | ')})`);
    await stranger.context.close();
    ok(`${label}: no other origin frames it`);
  }
}

if (import.meta.url === pathToFileURL(process.argv[1]).href) {
  const [, , playwright, options] = process.argv;
  const { chromium } = createRequire(`${playwright}/node_modules/`)('playwright-core');
  const browser = await chromium.launch(LAUNCH);
  try {
    await checkSite(browser, JSON.parse(options));
  } catch (error) {
    console.error(`FAIL: ${error.message}`);
    process.exitCode = 1;
  } finally {
    await browser.close();
  }
}
