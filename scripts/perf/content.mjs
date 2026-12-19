// A made-up site for scripts/perf/perf.mjs: about 100 plan steps, shaped as a small site with documentation is. Long Markdown texts
// that link to each other, sections, a menu naming most pages, two languages and two photographs. The same content every time.
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { crc32, deflateSync } from 'node:zlib';

const words = 'mountain river forest camera recipe garden window market signal harbour winter summer bicycle lantern paper copper'.split(' ');
let state = 1;
/** A small generator of its own (mulberry32), so a run's content doesn't depend on the last one's. */
const random = n => { state = (state + 0x6d2b79f5) | 0; let t = Math.imul(state ^ (state >>> 15), 1 | state); t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t; return Math.floor(((t ^ (t >>> 14)) >>> 0) / 2 ** 32 * n); };
export const reseed = n => { state = n; };
const word = () => words[random(words.length)];
export const sentence = n => Array.from({ length: n }, word).join(' ');

/** A PNG of noise and gradients: it can't be shrunk while it is read, as a JPEG can. mark makes it another file. */
export function png(width, height, mark = 0) {
  const raw = Buffer.alloc((width * 3 + 1) * height);
  for (let y = 0, o = 0; y < height; y++) { o++; for (let x = 0; x < width; x++) { raw[o++] = x * 255 / width; raw[o++] = y * 255 / height; raw[o++] = ((x ^ y) + mark) & 255; } }
  const chunk = (type, data) => { const body = Buffer.concat([Buffer.from(type), data]), out = Buffer.alloc(8); out.writeUInt32BE(data.length, 0); out.writeUInt32BE(crc32(body), 4); return Buffer.concat([out.subarray(0, 4), body, out.subarray(4)]); };
  const head = Buffer.alloc(13); head.writeUInt32BE(width, 0); head.writeUInt32BE(height, 4); head.set([8, 2, 0, 0, 0], 8);
  return Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk('IHDR', head), chunk('IDAT', deflateSync(raw, { level: 1 })), chunk('IEND', Buffer.alloc(0))]);
}

const articles = 60, pages = 12;
/** Markdown of about size characters, with headings, lists, a table, code and links to other articles of the plan. */
function markdown(size) {
  let text = `${sentence(40)}.\n`;
  while (text.length < size) {
    text += `\n## ${sentence(4)}\n\n${sentence(50)}, as [${sentence(3)}](aronia:$article-${random(articles)}) says. **${sentence(3)}** ${sentence(30)}.\n\n- ${sentence(9)}\n- ${sentence(7)} \`${word()}\`\n- ${sentence(11)}\n`;
    if (random(3) === 0) text += `\n| ${word()} | ${word()} | ${word()} |\n|---|---|---|\n${Array.from({ length: 6 }, () => `| ${sentence(2)} | ${sentence(5)} | \`${word()}\` |`).join('\n')}\n`;
    if (random(4) === 0) text += `\n\`\`\`sh\n${Array.from({ length: 5 }, () => sentence(5)).join('\n')}\n\`\`\`\n`;
  }
  return text;
}

/** Writes the project (aronia.json, seed/plan.json, its texts and files) and returns a function that writes the plan with one heading changed. */
export function writeProject(dir, url) {
  reseed(1);
  const seed = join(dir, 'seed');
  for (const d of ['texts', 'files']) mkdirSync(join(seed, d), { recursive: true });
  const text = (name, size) => { writeFileSync(join(seed, 'texts', name), markdown(size)); return { $markdown: `@texts/${name}` }; };
  writeFileSync(join(seed, 'files/one.png'), png(1200, 800, 1));
  writeFileSync(join(seed, 'files/two.png'), png(1200, 800, 2));
  const steps = [], create = (type, key, fields, more = {}) => steps.push({ create: type, key, ...more, fields });
  const site = { site: 'main', locale: 'en' };
  for (let i = 0; i < 4; i++) create('author', `author-${i}`, { name: `Author ${i}`, bio: sentence(20) });
  for (let i = 0; i < 8; i++) create('tag', `tag-${i}`, { label: `Tag ${i}` }, { locale: 'en' });
  create('landingPage', 'home', { slug: 'home', heading: 'Home', summary: sentence(20), body: text('home.md', 4000) }, site);
  create('newsPage', 'journal', { slug: 'journal', heading: 'Journal', intro: sentence(20) }, { ...site, parent: { $key: 'home' } });
  create('siteSettings', 'settings', { newsPage: { $key: 'journal' } }, { site: 'main' });
  for (let i = 0; i < pages; i++) create('landingPage', `page-${i}`, { slug: `page-${i}`, heading: `Page ${i}`, summary: sentence(20), body: text(`page-${i}.md`, 6000) }, { ...site, parent: { $key: i < 4 ? 'home' : `page-${i % 4}` } });
  for (let i = 0; i < articles; i++) create('article', `article-${i}`, {
    slug: `article-${i}`, heading: `Article ${i}`, summary: sentence(20), publishedOn: `202${i % 6}-0${1 + i % 9}-11`, author: { $key: `author-${i % 4}` }, tags: [{ $key: `tag-${i % 8}` }, { $key: `tag-${(i + 3) % 8}` }],
    // One in ten is a long reference page.
    body: text(`article-${i}.md`, i % 10 === 0 ? 60000 : 8000),
    ...(i < 2 ? { hero: { $asset: `@files/${i ? 'two' : 'one'}.png`, alt: 'A pattern' } } : {}),
    sections: [{ type: 'hero', key: 'next', fields: { headline: sentence(4), text: sentence(20), callToAction: null } }, { type: 'quote', key: 'quote', fields: { text: sentence(15), attribution: 'Author' } }],
  }, site);
  // Links to entries, in the shape the model's Link has.
  for (const s of steps) for (const section of s.fields.sections ?? []) if (section.type === 'hero') section.fields.callToAction = { kind: 'internal', ref: { $key: `article-${random(articles)}` } };
  for (let i = 0; i < 8; i++) steps.push({ set: { $key: `article-${i}` }, locale: 'nb', fields: { slug: `artikkel-${i}`, heading: `Artikkel ${i}`, body: text(`article-${i}.nb.md`, 8000) } });
  for (const key of ['journal', 'home']) steps.splice(steps.findIndex(s => s.key === 'journal') + 1, 0, { set: { $key: key }, locale: 'nb', fields: { slug: key, heading: key === 'home' ? 'Hjem' : 'Journalen' } });
  const item = key => ({ type: 'menuItem', key, fields: { label: key, link: { kind: 'internal', ref: { $key: key } } } });
  const groups = Array.from({ length: 6 }, (_, g) => ({ type: 'menuItem', key: `group-${g}`, fields: { label: `Group ${g}`, items: Array.from({ length: 8 }, (_, i) => item(`article-${g * 8 + i}`)) } }));
  create('menu', 'main-menu', { key: 'main', items: groups }, site);
  create('menu', 'footer-menu', { key: 'footer', items: Array.from({ length: 4 }, (_, i) => item(`page-${i}`)) }, site);
  const plan = { version: 1, namespace: 'c2b9a4c6-2f0f-4c7e-9f35-8f0a51d3c7e1', changeset: { title: 'Seed the site' }, publish: true, steps };
  const write = () => writeFileSync(join(seed, 'plan.json'), JSON.stringify(plan, null, 1));
  write();
  writeFileSync(join(dir, 'aronia.json'), JSON.stringify({ environments: { local: { url } }, seed: 'seed/plan.json' }));
  return { steps: steps.length, change: n => { steps.find(s => s.key === 'article-7').fields.heading = `Article 7, change ${n}`; write(); } };
}

/** Documentation as a site has it, for search: count articles of 10 000 to 100 000 characters with headings and code full of markup, a published changeset per plan of 10. */
export function longDocuments(count) {
  reseed(3);
  const tag = () => `${word()}-${word()}`;
  const text = size => {
    let t = `${sentence(40)}.\n`;
    while (t.length < size) {
      t += `\n## ${sentence(4)}\n\n${sentence(60)}, with \`List<${word()}>\` and \`<${tag()}>\`. ${sentence(40)}.\n\n### ${sentence(3)}\n\n${sentence(50)}.\n`;
      t += `\n\`\`\`html\n<div class="${word()}">\n  <${tag()} open data-${word()}="${word()}">${sentence(6)}</${tag()}>\n  <p>${sentence(8)} &lt; ${word()}</p>\n</div>\n\`\`\`\n`;
      if (random(2) === 0) t += `\n- ${sentence(9)}\n- \`<${word()}/>\` ${sentence(7)}\n- ${sentence(11)}\n`;
    }
    return t;
  };
  const plans = [];
  for (let from = 0; from < count; from += 10) {
    plans.push({ version: 1, namespace: 'c2b9a4c6-2f0f-4c7e-9f35-8f0a51d3c7e1', changeset: { title: `Manuals from ${from}` }, publish: true, steps: Array.from({ length: Math.min(10, count - from) }, (_, i) => ({
      create: 'article', key: `manual-${from + i}`, site: 'main', locale: 'en', fields: { slug: `manual-${from + i}`, heading: `Manual ${from + i}, ${sentence(3)}`, summary: sentence(20), publishedOn: `2025-0${1 + i % 9}-11`,
        body: { $markdown: text(10000 + 90000 * ((from + i) % 10) / 9) } } })) });
  }
  return plans;
}

/** More articles, for the large site: a published changeset per plan of 250. */
export function morePlans(count) {
  reseed(2);
  const plans = [];
  for (let from = 0; from < count; from += 250) {
    plans.push({ version: 1, namespace: 'c2b9a4c6-2f0f-4c7e-9f35-8f0a51d3c7e1', changeset: { title: `Articles from ${from}` }, publish: true, steps: Array.from({ length: Math.min(250, count - from) }, (_, i) => ({
      create: 'article', key: `more-${from + i}`, site: 'main', locale: 'en', fields: { slug: `more-${from + i}`, heading: `Story ${from + i} ${sentence(3)}`, summary: sentence(20), publishedOn: `20${10 + (from + i) % 17}-0${1 + i % 9}-11`, body: { $markdown: `${sentence(150)}\n\n## ${sentence(4)}\n\n${sentence(150)}` } } })) });
  }
  return plans;
}
