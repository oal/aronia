// The pinned benchmark site's content: the base seed, the large size's plans, and the unmeasured dress steps.
// Everything is deterministic: the same corpus and code give the same files, ids and hash, on any machine and in any folder.
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, relative, sep } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { crc32, deflateSync, gzipSync } from 'node:zlib';

const here = dirname(fileURLToPath(import.meta.url));
const corpusDir = join(here, 'corpus');
const siteDir = join(here, 'site');

/** The plan namespace: every entry's id is UUIDv5(namespace, key). */
export const namespace = '7a3f2c1d-9e4b-4a6f-8c2d-5b1e0f3a6c9d';
export const site = 'main';

export const paths = {
  front: '/',
  listing: '/articles',
  norwegianFront: '/nb',
};

const authors = 12;
const tags = 24;
const smallTree = 48;
const smallArticles = 150;
const extraTree = 800;
const extraArticles = 4000;
const largeTree = smallTree + extraTree;
const largeArticles = smallArticles + extraArticles;
const extraRedirects = 200;

// --- deterministic ids and random numbers ---------------------------------------------------------------------------

/** UUIDv5(namespace, key), as Aronia's DeterministicId.Create writes it. */
export function idOf(key) {
  const ns = Buffer.from(namespace.replaceAll('-', ''), 'hex');
  const name = Buffer.from(String(key), 'utf8');
  const hash = createHash('sha1').update(ns).update(name).digest();
  hash[6] = (hash[6] & 0x0f) | 0x50;
  hash[8] = (hash[8] & 0x3f) | 0x80;
  const hex = hash.subarray(0, 16).toString('hex');
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20, 32)}`;
}

function hashString(text) {
  let hash = 2166136261;
  for (let i = 0; i < text.length; i++) {
    hash ^= text.charCodeAt(i);
    hash = Math.imul(hash, 16777619);
  }
  return hash >>> 0;
}

/** A small generator of its own (mulberry32), so a run's content doesn't depend on the last one's. */
function makeRandom(seed) {
  let state = seed >>> 0;
  const next = () => {
    state = (state + 0x6d2b79f5) | 0;
    let t = Math.imul(state ^ (state >>> 15), 1 | state);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
  next.int = n => Math.floor(next() * n);
  next.pick = list => list[Math.floor(next() * list.length)];
  return next;
}

let state = 1;
/** Reseeds the small exported sentence generator, for `sentence`. */
export const reseed = n => { state = n >>> 0; };
function random(n) {
  state = (state + 0x6d2b79f5) | 0;
  let t = Math.imul(state ^ (state >>> 15), 1 | state);
  t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
  return Math.floor(((t ^ (t >>> 14)) >>> 0) / 4294967296 * n);
}

// --- the PNG helper the image actions still use ---------------------------------------------------------------------

/** A PNG of noise and gradients: it can't be shrunk while it is read, as a JPEG can. mark makes it another file. */
export function png(width, height, mark = 0) {
  const raw = Buffer.alloc((width * 3 + 1) * height);
  for (let y = 0, o = 0; y < height; y++) {
    o++;
    for (let x = 0; x < width; x++) {
      raw[o++] = x * 255 / width;
      raw[o++] = y * 255 / height;
      raw[o++] = ((x ^ y) + mark) & 255;
    }
  }
  const chunk = (type, data) => {
    const body = Buffer.concat([Buffer.from(type), data]), out = Buffer.alloc(8);
    out.writeUInt32BE(data.length, 0);
    out.writeUInt32BE(crc32(body), 4);
    return Buffer.concat([out.subarray(0, 4), body, out.subarray(4)]);
  };
  const head = Buffer.alloc(13);
  head.writeUInt32BE(width, 0);
  head.writeUInt32BE(height, 4);
  head.set([8, 2, 0, 0, 0], 8);
  return Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk('IHDR', head), chunk('IDAT', deflateSync(raw, { level: 1 })), chunk('IEND', Buffer.alloc(0))]);
}

// --- the corpus -----------------------------------------------------------------------------------------------------

let englishWorks = null, norwegianWorks = null;

function loadWorks(prefix) {
  return readdirSync(corpusDir).filter(name => name.startsWith(`${prefix}-`) && name.endsWith('.txt')).sort().map(file => ({
    file,
    paragraphs: readFileSync(join(corpusDir, file), 'utf8').split(/\n\s*\n/).map(p => p.replace(/\s+/g, ' ').trim()).filter(Boolean),
  }));
}

const english = () => englishWorks ??= loadWorks('en');
const norwegian = () => norwegianWorks ??= loadWorks('nb');

function copyWorks(works) {
  return works.map(work => ({ ...work, cursor: 0, remaining: work.paragraphs.reduce((n, p) => n + Buffer.byteLength(p) + 2, 0) }));
}

/** The next contiguous run of paragraphs, from the work with the most left, until the target size. */
function takePassage(works, target) {
  const work = works.reduce((best, w) => w.remaining > (best?.remaining ?? 0) ? w : best, null);
  if (!work || work.cursor >= work.paragraphs.length) return [];
  const paragraphs = [];
  let bytes = 0;
  while (work.cursor < work.paragraphs.length && bytes < target) {
    const p = work.paragraphs[work.cursor++];
    paragraphs.push(p);
    bytes += Buffer.byteLength(p) + 2;
    work.remaining -= Buffer.byteLength(p) + 2;
  }
  return paragraphs;
}

function allWords(text) {
  return text.match(/[A-Za-z]+(?:['’-][A-Za-z]+)*/g) ?? [];
}

function capitalize(text) {
  return text ? text[0].toUpperCase() + text.slice(1) : text;
}

function firstSentence(text) {
  const match = text.match(/^[\s\S]*?[.!?](?=\s|$)/);
  const sentence = (match ? match[0] : text).replace(/\s+/g, ' ').trim();
  return sentence.length > 300 ? `${sentence.slice(0, 299).trimEnd()}…` : sentence;
}

function headingFrom(text, rng) {
  const words = allWords(text).filter(w => w.length > 2);
  if (words.length === 0) return 'Notes';
  const start = rng.int(Math.max(1, words.length - 4));
  return capitalize(words.slice(start, start + 4).join(' ').slice(0, 120));
}

function phraseFrom(text, rng, count) {
  const words = allWords(text);
  if (words.length === 0) return '';
  const start = rng.int(words.length);
  return Array.from({ length: count }, (_, i) => words[(start + i) % words.length]).join(' ');
}

function plainText(markdown) {
  return markdown.replace(/\[([^\]]*)\]\([^)]*\)/g, '$1').replace(/[#*_`|>\-]/g, ' ').replace(/\s+/g, ' ');
}

function tokens(text) {
  return plainText(text).toLowerCase().match(/[a-z]{4,}/g) ?? [];
}

/**
 * Adds the structure a site has to a run of corpus paragraphs: headings from its words, lists, a table now and then,
 * a code block in some, and one link in half the paragraphs to an article of the small site.
 */
function buildMarkdown(key, paragraphs, { links = true, linkCount = smallArticles } = {}) {
  const rng = makeRandom(hashString(key));
  let out = '';
  for (let i = 0; i < paragraphs.length; i++) {
    let paragraph = paragraphs[i];
    if (i % 5 === 0) out += `\n\n## ${headingFrom(paragraph, rng)}`;
    if (links && rng() < 0.5) {
      const target = rng.int(linkCount);
      paragraph += ` [${phraseFrom(paragraph, rng, 2)}](aronia:$article-${target})`;
    }
    out += `\n\n${paragraph}`;
    if (i % 9 === 4) out += `\n\n- ${phraseFrom(paragraph, rng, 5)}\n- ${phraseFrom(paragraph, rng, 7)}\n- ${phraseFrom(paragraph, rng, 4)}`;
    if (i % 13 === 6) {
      const cell = () => phraseFrom(paragraph, rng, 3);
      out += `\n\n| ${cell()} | ${cell()} | ${cell()} |\n|---|---|---|\n| ${cell()} | ${cell()} | ${cell()} |`;
    }
    if (i % 17 === 11) out += `\n\n\`\`\`sh\n${phraseFrom(paragraph, rng, 4)}\n${phraseFrom(paragraph, rng, 5)}\n\`\`\``;
  }
  return out.trim() + '\n';
}

// --- sizes ---------------------------------------------------------------------------------------------------------

/**
 * Page sizes in bytes: the median is at `median`, the lower half is small and the upper half runs
 * geometrically up to `high`, with a few long outliers. The base site has 1.5 to 71 kB articles.
 */
function spread(count, median, low, high, outliers = []) {
  const lowerCount = Math.floor(count / 2);
  const upperCount = count - lowerCount - outliers.length;
  const sizes = [];
  for (let i = 0; i < lowerCount; i++) {
    const t = (i + 0.5) / lowerCount;
    sizes.push(Math.round(low * Math.pow((median * 0.55) / low, t)));
  }
  for (let i = 0; i < upperCount; i++) {
    const t = (i + 0.5) / upperCount;
    sizes.push(Math.round(median * Math.pow(high / median, t)));
  }
  sizes.push(...outliers);
  return sizes;
}

// The long outliers come first so a work still has enough left to hold them.
const articleSpread = spread(smallArticles, 10400, 1500, 17000, [35000, 50000, 71000]);
const articleSizes = articleSpread.map((_, i) => articleSpread[(i + smallArticles - 3) % smallArticles]);
const treeSizes = spread(smallTree, 4000, 1200, 6500);
const norwegianArticleSizes = spread(40, 4000, 1200, 6500);

// --- the base site -------------------------------------------------------------------------------------------------

function dateOf(index) {
  const date = new Date(Date.UTC(2000, 0, 1) + index * 86400000);
  return date.toISOString().slice(0, 10);
}

function tagKeysFor(index) {
  const result = [];
  if (index % 5 < 2) result.push('tag-0');
  if (index % 10 === 2) result.push('tag-1');
  for (let k = 0; k < 2; k++) {
    const key = `tag-${2 + ((index * 3 + k * 7) % (tags - 2))}`;
    if (!result.includes(key)) result.push(key);
  }
  return result.slice(0, 5);
}

function relatedKeysFor(index, count) {
  const keys = [];
  for (let k = 0; k < 3 && keys.length < count; k++) {
    const key = `article-${(index + 1 + k * 17) % smallArticles}`;
    if (!keys.includes(key)) keys.push(key);
  }
  return keys;
}

const treeParent = index => index < 4 ? 'home'
  : index < 16 ? `page-${(index - 4) % 4}`
  : `page-${4 + ((index - 16) % 12)}`;

function baseSections(paragraph, rng) {
  return [
    { type: 'banner', key: 'banner', fields: {
      headline: headingFrom(paragraph, rng),
      text: firstSentence(paragraph),
      link: { kind: 'internal', ref: { $key: `article-${rng.int(smallArticles)}` } },
    } },
    { type: 'quote', key: 'quote', fields: {
      text: phraseFrom(paragraph, rng, 8),
      attribution: phraseFrom(paragraph, rng, 3),
    } },
  ];
}

let cachedBase = null;

function buildBase() {
  const enWorks = copyWorks(english()), nbWorks = copyWorks(norwegian());
  const texts = new Map();
  const files = new Map();
  for (let i = 0; i < 12; i++) files.set(`hero-${i}.png`, png(800, 600, i + 1));

  const page = (key, target, options) => {
    const paragraphs = takePassage(options.nb ? nbWorks : enWorks, target);
    const body = buildMarkdown(key, paragraphs, options);
    texts.set(`${key}.md`, body);
    const rng = makeRandom(hashString(`${key}:heading`));
    return {
      key,
      paragraphs,
      body,
      heading: headingFrom(paragraphs[0] ?? 'Bench site', rng),
      summary: firstSentence(paragraphs[0] ?? 'Bench site'),
    };
  };

  const home = page('home', 2000, { links: true });
  const listing = page('listing', 350, { links: false });
  const treePages = Array.from({ length: smallTree }, (_, i) => page(`page-${i}`, treeSizes[i], { links: true }));
  const articles = Array.from({ length: smallArticles }, (_, i) => {
    const made = page(`article-${i}`, Math.round(articleSizes[i] * 0.9), { links: true });
    const rng = makeRandom(hashString(`article-${i}:sections`));
    return { ...made, index: i, id: idOf(`article-${i}`), slug: `article-${i}`, path: `${paths.listing}/article-${i}`, sections: baseSections(made.paragraphs[0], rng),
      tags: tagKeysFor(i), author: `author-${i % authors}`, related: relatedKeysFor(i, 3), publishedOn: dateOf(i) };
  });

  const nb = {
    home: page('home.nb', 1800, { links: true, nb: true }),
    listing: page('listing.nb', 350, { links: false, nb: true }),
    articles: Array.from({ length: 40 }, (_, i) => page(`article-${i}.nb`, Math.round(norwegianArticleSizes[i] * 0.9), { links: true, nb: true })),
  };

  const steps = [];
  const create = (type, key, fields, more = {}) => steps.push({ create: type, key, ...more, fields });
  const set = (key, locale, fields) => steps.push({ set: { $key: key }, locale, fields });

  for (let i = 0; i < authors; i++) {
    create('author', `author-${i}`, { name: `Writer ${i + 1}`, bio: firstSentence(articles[i * 12].paragraphs[0]) });
  }
  for (let i = 0; i < tags; i++) {
    create('tag', `tag-${i}`, { label: `Topic ${i + 1}` }, { locale: 'en' });
  }

  create('landing', 'home', { slug: 'home', heading: home.heading, summary: home.summary, body: { $markdown: '@texts/home.md' } }, { site, locale: 'en' });
  set('home', 'nb', { slug: 'home', heading: nb.home.heading, summary: nb.home.summary, body: { $markdown: '@texts/home.nb.md' } });
  create('listing', 'listing', { slug: 'articles', heading: listing.heading, intro: listing.summary }, { site, locale: 'en', parent: { $key: 'home' } });
  set('listing', 'nb', { slug: 'articles', heading: nb.listing.heading, intro: nb.listing.summary });
  create('settings', 'settings', { listing: { $key: 'listing' } }, { site });
  for (let i = 0; i < smallTree; i++) {
    const p = treePages[i];
    create('landing', `page-${i}`, { slug: `page-${i}`, heading: p.heading, summary: p.summary, body: { $markdown: `@texts/page-${i}.md` } },
      { site, locale: 'en', parent: { $key: treeParent(i) } });
  }
  for (const a of articles) {
    const fields = {
      slug: a.slug,
      heading: a.heading,
      summary: a.summary,
      body: { $markdown: `@texts/${a.key}.md` },
      publishedOn: a.publishedOn,
      tags: a.tags.map(key => ({ $key: key })),
      author: { $key: a.author },
      related: a.related.map(key => ({ $key: key })),
      sections: a.sections,
    };
    if (a.index < 12) fields.hero = { $asset: `@files/hero-${a.index}.png`, alt: a.heading };
    create('article', a.key, fields, { site, locale: 'en' });
  }
  for (let i = 0; i < 40; i++) {
    const p = nb.articles[i];
    set(`article-${i}`, 'nb', { slug: `artikkel-${i}`, heading: p.heading, summary: p.summary, body: { $markdown: `@texts/article-${i}.nb.md` } });
  }

  const menuItem = (key, label, target) => ({ type: 'menuItem', key, fields: { label, link: { kind: 'internal', ref: { $key: target } } } });
  const mainItems = Array.from({ length: 6 }, (_, g) => ({
    type: 'menuItem', key: `group-${g}`, fields: {
      label: `Group ${g + 1}`,
      items: Array.from({ length: 8 }, (_, j) => menuItem(`link-${g * 8 + j}`, treePages[g * 8 + j].heading, `page-${g * 8 + j}`)),
    },
  }));
  create('menu', 'main-menu', { key: 'main', items: mainItems }, { site, locale: 'en' });
  set('main-menu', 'nb', { items: mainItems.map((g, n) => ({ type: 'menuItem', key: `group-${n}`, fields: { label: `Gruppe ${n + 1}`,
    items: g.fields.items.map((item, j) => ({ ...item, fields: { ...item.fields, label: `Side ${n * 8 + j + 1}` } })) } })) });
  const footerItems = ['home', 'listing', 'page-0', 'page-1'].map((key, i) => menuItem(`link-${i}`, key === 'home' ? 'Home' : key === 'listing' ? 'Articles' : treePages[i === 2 ? 0 : 1].heading, key));
  create('menu', 'footer-menu', { key: 'footer', items: footerItems }, { site, locale: 'en' });
  set('footer-menu', 'nb', { items: ['Home', 'Artikler', 'Side 1', 'Side 2'].map((label, i) => ({ type: 'menuItem', key: `link-${i}`, fields: { label, link: footerItems[i].fields.link } })) });

  for (let i = 0; i < 10; i++) {
    create('redirect', `redirect-${i}`, { from: `/old-${i}`, to: { kind: 'internal', ref: { $key: i % 2 ? 'home' : 'listing' } } }, { site });
  }

  const plan = { version: 1, namespace, changeset: { title: 'Seed the benchmark site' }, publish: true, steps };
  return { plan, texts, files, home, listing, treePages, articles, nb };
}

const base = () => cachedBase ??= buildBase();

/** The heading `seed, one change` writes, for its n-th change. */
export const changedHeading = n => `A changed heading, revision ${n}`;

/** Writes the base project (aronia.json, seed/plan.json, texts and files) and returns its step count and its `change` function. */
export function writeProject(dir, url) {
  const { plan, texts, files } = base();
  const seed = join(dir, 'seed');
  for (const d of ['texts', 'files']) mkdirSync(join(seed, d), { recursive: true });
  for (const [name, text] of texts) writeFileSync(join(seed, 'texts', name), text);
  for (const [name, bytes] of files) writeFileSync(join(seed, 'files', name), bytes);
  const copy = structuredClone(plan);
  const write = () => writeFileSync(join(seed, 'plan.json'), JSON.stringify(copy, null, 1));
  write();
  writeFileSync(join(dir, 'aronia.json'), JSON.stringify({ environments: { local: { url } }, seed: 'seed/plan.json' }));
  return {
    steps: copy.steps.length,
    change: n => {
      const step = copy.steps.find(s => s.create === 'article' && s.key === 'article-7');
      if (!step) throw new Error('article-7 is not in the seed');
      step.fields.heading = changedHeading(n).slice(0, 120);
      write();
    },
  };
}

// --- the large site ------------------------------------------------------------------------------------------------

let cachedLarge = null;

function recombine(works, key, target) {
  const rng = makeRandom(hashString(`${key}:recombine`));
  const work = works[rng.int(works.length)];
  const windowSize = Math.min(26, work.paragraphs.length);
  const start = rng.int(Math.max(1, work.paragraphs.length - windowSize + 1));
  const pool = work.paragraphs.slice(start, start + windowSize);
  const paragraphs = [];
  let bytes = 0;
  while (bytes < target) {
    const p = pool[rng.int(pool.length)];
    paragraphs.push(p);
    bytes += Buffer.byteLength(p) + 2;
  }
  return paragraphs;
}

function largeContent() {
  if (cachedLarge) return cachedLarge;
  const enWorks = english(), nbWorks = norwegian();
  const steps = [];
  const articles = [];
  const seen = new Set([...base().texts.values()]);
  const tree = [];
  for (let i = smallTree; i < largeTree; i++) {
    let paragraphs = recombine(enWorks, `page-${i}`, 3300);
    let body = buildMarkdown(`page-${i}`, paragraphs, { links: true });
    while (seen.has(body)) {
      paragraphs = [...paragraphs, paragraphs[0]];
      body = buildMarkdown(`page-${i}`, paragraphs, { links: true });
    }
    seen.add(body);
    const rng = makeRandom(hashString(`page-${i}:heading`));
    const heading = headingFrom(paragraphs[0], rng), summary = firstSentence(paragraphs[0]);
    const parent = i < 88 ? 'home' : i < 208 ? `page-${48 + ((i - 88) % 40)}` : `page-${88 + ((i - 208) % 120)}`;
    tree.push({ index: i, heading, summary, body });
    steps.push({ create: 'landing', key: `page-${i}`, site, locale: 'en', parent: { $key: parent }, fields: {
      slug: `page-${i}`, heading, summary, body: { $markdown: body },
    } });
  }
  for (let i = smallArticles; i < largeArticles; i++) {
    let paragraphs = recombine(enWorks, `article-${i}`, 3200);
    let body = buildMarkdown(`article-${i}`, paragraphs, { links: true });
    while (seen.has(body)) {
      paragraphs = [...paragraphs, paragraphs[0]];
      body = buildMarkdown(`article-${i}`, paragraphs, { links: true });
    }
    seen.add(body);
    const rng = makeRandom(hashString(`article-${i}:heading`));
    const heading = headingFrom(paragraphs[0], rng), summary = firstSentence(paragraphs[0]);
    const made = { index: i, key: `article-${i}`, heading, summary, body };
    articles.push(made);
    steps.push({ create: 'article', key: `article-${i}`, site, locale: 'en', fields: {
      slug: `article-${i}`, heading, summary, body: { $markdown: body }, publishedOn: dateOf(i),
      tags: tagKeysFor(i).map(key => ({ $key: key })), author: { $key: `author-${i % authors}` }, related: relatedKeysFor(i, 3).map(key => ({ $key: key })),
      sections: baseSections(paragraphs[0], rng),
    } });
  }
  for (let i = smallTree; i < smallTree + 240; i++) {
    let paragraphs = recombine(nbWorks, `page-${i}.nb`, 2500);
    let body = buildMarkdown(`page-${i}.nb`, paragraphs, { links: true });
    while (seen.has(body)) {
      paragraphs = [...paragraphs, paragraphs[0]];
      body = buildMarkdown(`page-${i}.nb`, paragraphs, { links: true });
    }
    seen.add(body);
    const rng = makeRandom(hashString(`page-${i}:heading:nb`));
    steps.push({ set: { $key: `page-${i}` }, locale: 'nb', fields: {
      slug: `side-${i}`, heading: headingFrom(paragraphs[0], rng), summary: firstSentence(paragraphs[0]), body: { $markdown: body },
    } });
  }
  for (let i = 10; i < 10 + extraRedirects; i++) {
    steps.push({ create: 'redirect', key: `redirect-${i}`, site, fields: { from: `/old-${i}`, to: { kind: 'internal', ref: { $key: i % 2 ? 'home' : 'listing' } } } });
  }
  const plans = [];
  for (let from = 0; from < steps.length; from += 250) {
    const chunk = steps.slice(from, from + 250);
    plans.push({ version: 1, namespace, changeset: { title: `Bench pages ${from + 1}-${from + chunk.length}` }, publish: true, steps: chunk });
  }
  return cachedLarge = { plans, articles, tree };
}

/** The large site's added pages, in plans of 250 steps each. */
export function largePlans() {
  return largeContent().plans;
}

// --- search words --------------------------------------------------------------------------------------------------

// English's stop words, which a full-text search drops, plus common words a word list still carries.
const stopWords = new Set(('i me my myself we our ours ourselves you your yours yourself yourselves he him his himself '
  + 'she her hers herself it its itself they them their theirs themselves what which who whom this that these those am is '
  + 'are was were be been being have has had having do does did doing a an the and but if or because as until while of at '
  + 'by for with about against between into through during before after above below to from up down in out on off over '
  + 'under again further then once here there when where why how all any both each few more most other some such no nor '
  + 'not only own same so than too very s t can will just don should now could would might must shall may').split(' '));

// A small English stemmer is enough to avoid choosing a word whose inflected forms would add matches: the real
// search (Postgres' English configuration and SQLite's Snowball stemmer) is checked on a running host.
function stem(word) {
  if (word === 'having') return 'have';
  return word.replace(/(ational|ization|fulness|ousness|iveness|ements|ations|ingly|edly)$/, '')
    .replace(/(ement|ation|iness|ously|ness|ment|able|ible|ance|ence|ing|ers|ies|ied|ed|es|er|ly|s)$/, '')
    .replace(/e$/, '');
}

/** The text a search indexes for an article: its heading, summary and body. */
function searchableText(article) {
  return [article.heading, article.summary ?? '', article.body].join(' ');
}

let cachedSearch = null;

function searchWordData() {
  if (cachedSearch) return cachedSearch;
  const { articles } = base();
  // Both sizes: a word whose other form only turns up in the large site would still match in both.
  const allArticles = [...articles, ...largeContent().articles];
  const allTokens = allArticles.map(a => new Set(tokens(searchableText(a))));
  const articleTokens = allTokens.slice(0, articles.length);
  const counts = new Map();
  for (const set of articleTokens) for (const word of set) counts.set(word, (counts.get(word) ?? 0) + 1);
  const family = new Map();
  for (const set of allTokens) for (const word of set) {
    const key = stem(word);
    if (!family.has(key)) family.set(key, { words: [], articles: new Set() });
    const f = family.get(key);
    f.words.push(word);
    f.articles.add(set);
  }
  const everyWord = new Set(allTokens.flatMap(set => [...set]));
  const prefixCount = (word, length) => {
    const prefix = word.slice(0, length);
    const matched = new Set();
    for (const set of allTokens) for (const w of set) if (w.startsWith(prefix)) matched.add(set);
    return matched.size;
  };
  // The real full-text search stems, so a word beside a morphological relative (as "comprehensively" beside
  // "comprehension") can match more articles than it is in. Require no other word of the corpus to share its start.
  const hasRelative = word => {
    const prefix = word.length >= 5 ? word.slice(0, 5) : word;
    for (const other of everyWord) {
      if (other === word) continue;
      if (word.length >= 5 ? other.slice(0, 5) === prefix : other.startsWith(prefix)) return true;
    }
    return false;
  };
  const choose = (target, taken) => {
    const low = Math.max(1, Math.floor(target * 0.8)), high = Math.ceil(target * 1.2);
    const minimumLength = target < 20 ? 8 : 4;
    const candidates = [...counts].filter(([word, count]) => {
      if (count < low || count > high || word.length < minimumLength || stopWords.has(word)) return false;
      const inAll = allTokens.filter(set => set.has(word)).length;
      const f = family.get(stem(word));
      if (f.articles.size !== inAll) return false;
      if (prefixCount(word, Math.max(4, word.length - 3)) > inAll) return false;
      if (hasRelative(word)) return false;
      return !taken.some(other => other.slice(0, 4) === word.slice(0, 4) || stem(other) === stem(word));
    });
    candidates.sort((a, b) => Math.abs(a[1] - target) - Math.abs(b[1] - target) || b[0].length - a[0].length || (a[0] < b[0] ? -1 : a[0] > b[0] ? 1 : 0));
    if (candidates.length === 0) throw new Error(`no word near ${target} articles`);
    return candidates[0][0];
  };
  const picked = [];
  const chooseTwo = target => {
    const first = choose(target, picked);
    picked.push(first);
    const second = choose(target, picked);
    picked.push(second);
    return [first, second];
  };
  const rare = chooseTwo(2), medium = chooseTwo(15), common = chooseTwo(75);
  return cachedSearch = { words: { rare, medium, common }, counts };
}

/** Two real words each for rare (about 1 in 75 articles), medium (1 in 10) and common (1 in 2). */
export const searchWords = searchWordData().words;

/**
 * The article counts of each search word in both sizes. A search stems and prefix-matches, so the generator picks
 * words whose other forms and longer words with the same start are absent from the site; the count is then the exact
 * word in the searchable fields, checked against the running hosts' full-text search.
 */
export function searchWordCounts() {
  const { articles } = base();
  const added = largeContent().articles;
  const count = (list, word) => list.filter(a => tokens(searchableText(a)).includes(word)).length;
  const all = [...articles, ...added];
  const result = {};
  for (const [kind, words] of Object.entries(searchWords)) {
    result[kind] = words.map(word => ({ word, small: count(articles, word), large: count(all, word) }));
  }
  return result;
}

// --- ids and exports read by perf.mjs ------------------------------------------------------------------------------

// dress moves articles 112 to 131, and 400 to 649 on the large site, to moved-<n>.
const movedIndex = i => (i >= 112 && i < 132) || (i >= 400 && i < 650);
const finalPath = i => `${paths.listing}/${movedIndex(i) ? `moved-${i}` : `article-${i}`}`;

/** The 60 worked pages: articles 20 to 79, which dress never touches. */
export const workedPageKeys = Array.from({ length: 60 }, (_, i) => `article-${20 + i}`);
export const workedPages = workedPageKeys.map(key => {
  const article = base().articles[Number(key.slice('article-'.length))];
  return { key, id: article.id, path: finalPath(article.index), heading: article.heading };
});

/** The front page and what it lists, for checks. */
export function frontPageFor(size = 'small') {
  const site = base();
  const latest = size === 'large' ? largeContent().articles.slice(-3) : site.articles.slice(-3);
  return { heading: site.home.heading, latest: latest.map(a => ({ key: a.key, path: finalPath(a.index), heading: a.heading })) };
}

/** The listing page. */
export const listing = (() => {
  const site = base();
  return { path: paths.listing, heading: site.listing.heading };
})();

/** The ids of the tag entries, for a listing by tag. */
export const tagIds = Object.fromEntries(Array.from({ length: tags }, (_, i) => [`tag-${i}`, idOf(`tag-${i}`)]));

/** Every article of a size, with its final path, for checks. */
export function allArticles(large = false) {
  const articles = [...base().articles, ...(large ? largeContent().articles.map(a => ({ ...a, tags: tagKeysFor(a.index) })) : [])];
  return articles.map(a => ({ key: a.key, index: a.index, path: finalPath(a.index), heading: a.heading, tags: a.tags }));
}

/** The newest articles with a tag, as its first listing page shows them. */
export function articlesWithTag(tagKey, count = 20, large = false) {
  return allArticles(large).filter(a => a.tags.includes(tagKey)).sort((a, b) => b.index - a.index).slice(0, count)
    .map(a => ({ key: a.key, path: a.path, heading: a.heading }));
}

// Drafts are the newest articles: the 12 of the small site and 200 more of the large one. Their shared draft changes
// their summary to this text, which the preview shows.
const draftIndexes = size => [
  ...Array.from({ length: 12 }, (_, i) => smallArticles - 12 + i),
  ...(size === 'large' ? Array.from({ length: 200 }, (_, i) => largeArticles - 200 + i) : []),
];

function makeDraftText() {
  const source = base().articles.map(a => a.body).join(' ');
  const words = [...new Set(allWords(source).filter(w => w.length >= 4))];
  const rng = makeRandom(hashString('draft text'));
  const all = base().texts;
  for (let attempt = 0; attempt < 100; attempt++) {
    const picked = Array.from({ length: 10 }, () => words[rng.int(words.length)]);
    const text = capitalize(picked.join(' ')) + '.';
    if (text.length <= 300 && ![...all.values()].some(t => t.includes(text))) return text;
  }
  throw new Error('no draft text');
}

export const draftText = makeDraftText();

/** The drafted pages, with the text their shared draft holds. */
export function drafts(size = 'small') {
  return draftIndexes(size).map(i => ({ key: `article-${i}`, id: idOf(`article-${i}`), path: finalPath(i), text: draftText }));
}

function historySummary(article, round) {
  const entry = article < smallArticles ? base().articles[article] : largeContent().articles[article - smallArticles];
  const summary = entry.summary.replace(/\s+/g, ' ');
  return `${summary.slice(0, 270).trimEnd()} (revision ${round})`.slice(0, 300);
}

function dressPlan(title, steps, publish = true) {
  return { version: 1, namespace, changeset: { title }, publish, steps };
}

/**
 * The unmeasured dress steps: older versions and moved slugs as published plans of set steps, shared drafts as patches,
 * and one open changeset (publish: false). `size` is 'small' or 'large'.
 */
export function dress(size = 'small') {
  const large = size === 'large';
  const plans = [];
  const historyBatches = [];
  for (let round = 1; round <= 20; round++) {
    const targets = [];
    targets.push(0, 1);
    if (round <= 10) for (let i = 2; i <= 11; i++) targets.push(i);
    if (round <= 3) {
      for (let i = 12; i <= 19; i++) targets.push(i);
      for (let i = 80; i <= 111; i++) targets.push(i);
    }
    if (large && round <= 10) for (let i = 150; i <= 249; i++) targets.push(i);
    if (targets.length) historyBatches.push([round, targets]);
  }
  for (const [round, targets] of historyBatches) {
    plans.push(dressPlan(`History revision ${round}`, targets.map(i => ({ set: { $key: `article-${i}` }, locale: 'en', fields: { summary: historySummary(i, round) } }))));
  }
  const moved = [...Array.from({ length: 20 }, (_, i) => 112 + i), ...(large ? Array.from({ length: 250 }, (_, i) => 400 + i) : [])];
  for (let from = 0; from < moved.length; from += 50) {
    const chunk = moved.slice(from, from + 50);
    plans.push(dressPlan(`Moved articles ${from + 1}-${from + chunk.length}`, chunk.map(i => ({ set: { $key: `article-${i}` }, locale: 'en', fields: { slug: `moved-${i}` } }))));
  }
  const patches = draftIndexes(size).map(i => ({ key: `article-${i}`, id: idOf(`article-${i}`), set: { summary: draftText } }));
  const open = Array.from({ length: 20 }, (_, i) => ({ set: { $key: `page-${i}` }, locale: 'en', fields: { summary: `${base().treePages[i].summary.slice(0, 270).trimEnd()} (open changeset)` } }));
  plans.push(dressPlan('Open changeset', open, false));
  return { plans, patches, drafts: drafts(size) };
}

// --- the hash of the site and its content ---------------------------------------------------------------------------

function hashFiles() {
  const hash = createHash('sha256');
  const add = (name, bytes) => {
    const data = Buffer.isBuffer(bytes) ? bytes : Buffer.from(bytes, 'utf8');
    hash.update(`${name.replaceAll('\\', '/')}\0${data.length}\0`);
    hash.update(data);
    hash.update('\0');
  };
  const list = dir => {
    const out = [];
    for (const item of readdirSync(dir, { withFileTypes: true })) {
      if (item.name === 'bin' || item.name === 'obj') continue;
      const full = join(dir, item.name);
      if (item.isDirectory()) out.push(...list(full));
      else out.push(full);
    }
    return out.sort();
  };
  // The site's source: the model, host, templates and project files.
  for (const file of list(siteDir)) {
    const name = relative(siteDir, file);
    if (name === 'pinned.json') continue;
    add(`site/${name}`, readFileSync(file));
  }
  // The corpus it is made from.
  for (const file of list(corpusDir)) {
    const name = relative(corpusDir, file);
    if (name.endsWith('.txt')) add(`corpus/${name}`, readFileSync(file));
  }
  // The generated content: the base seed's files, the large plans, the dress steps and the chosen search words.
  const { plan, texts, files } = base();
  add('generated/plan.json', JSON.stringify(plan));
  for (const [name, text] of [...texts].sort(([a], [b]) => a < b ? -1 : a > b ? 1 : 0)) add(`generated/texts/${name}`, text);
  for (const [name, bytes] of [...files].sort(([a], [b]) => a < b ? -1 : a > b ? 1 : 0)) add(`generated/files/${name}`, bytes);
  add('generated/large.json', JSON.stringify(largePlans()));
  add('generated/dress-small.json', JSON.stringify(dress('small')));
  add('generated/dress-large.json', JSON.stringify(dress('large')));
  add('generated/search.json', JSON.stringify({ searchWords, counts: searchWordCounts() }));
  return hash.digest('hex');
}

let cachedHash = null;

/** The SHA-256 of the site's source and its generated content. It doesn't depend on the machine, time or folder. */
export function siteHash() {
  return cachedHash ??= hashFiles();
}

// --- the small exported helper perf.mjs uses for text edits --------------------------------------------------------

/** A made-up-looking but real-word sentence from the corpus, for an edit's value. Reseeded by `reseed`. */
export function sentence(n) {
  const words = base().articles.flatMap(a => allWords(a.paragraphs[0])).filter(Boolean);
  return Array.from({ length: n }, () => words[random(words.length)]).join(' ');
}

// --- the command line -----------------------------------------------------------------------------------------------

/** What the base site's texts compress to and how many words they hold, against the targets. */
export function siteStats() {
  const { texts, articles } = base();
  const measure = list => {
    const ratios = list.map(t => Buffer.byteLength(t) / gzipSync(Buffer.from(t)).length);
    const sorted = [...ratios].sort((a, b) => a - b);
    const median = sorted[Math.floor(sorted.length / 2)];
    const distinct = new Set(list.flatMap(t => plainText(t).match(/[A-Za-z]{4,}/g) ?? []).map(w => w.toLowerCase()));
    return { texts: list.length, medianGzipRatio: +median.toFixed(3), distinctWords4Plus: distinct.size };
  };
  const englishTexts = [...texts].filter(([name]) => !name.includes('.nb.')).map(([, text]) => text);
  const allTexts = [...texts.values()];
  return {
    english: measure(englishTexts),
    all: measure(allTexts),
    articles: articles.length,
    seedSteps: base().plan.steps.length,
    largeSteps: largePlans().reduce((n, p) => n + p.steps.length, 0),
    searchWords,
    searchWordCounts: searchWordCounts(),
  };
}

const pinnedFile = join(siteDir, 'pinned.json');
if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const command = process.argv[2];
  if (command === 'pin') {
    const current = existsSync(pinnedFile) ? JSON.parse(readFileSync(pinnedFile, 'utf8')) : {};
    const version = process.argv[3] ? Number(process.argv[3]) : (current.version ?? 1);
    if (!Number.isInteger(version) || version < 1) {
      console.error('The version is a positive whole number.');
      process.exit(2);
    }
    const hash = siteHash();
    writeFileSync(pinnedFile, JSON.stringify({ version, hash }) + '\n');
    console.log(hash);
  } else if (command === 'stats') {
    console.log(JSON.stringify(siteStats(), null, 2));
  } else {
    console.error('usage: node scripts/perf/content.mjs pin [version] | stats');
    process.exit(2);
  }
}
