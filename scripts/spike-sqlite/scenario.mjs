// The SQLite spike's slice over HTTP (docs/plans/sqlite.md): reads, edits, publishes, a route swap, a moved anchor, changesets,
// unpublish, delete and restore against a seeded sample host. Writes a transcript with ids and times normalised, so the
// transcripts of a Postgres host and a SQLite host can be diffed.
//   node scenario.mjs http://localhost:5271 out.txt
import { writeFileSync } from 'node:fs';
const [base, out] = process.argv.slice(2);
const token = process.env.ARONIA_TOKEN ?? 'aru_dev_local_example_token';
const lines = [], ids = new Map();
const uuid = /[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/g;
const clean = s => s.replace(uuid, u => u[14] === '5' ? u : ids.get(u) ?? (ids.set(u, `#${ids.size + 1}`), ids.get(u)))
  .replace(/"traceId":"[^"]*"/g, '"traceId":"~"')
  .replace(/\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?(Z|\+00:00)/g, 'T')
  .replace(/"(cursor|next|contentHash|confirmToken|treeVersion|hash|etag|version_hash)":"[^"]*"/g, '"$1":"~"');
async function call(method, path, body, headers = {}) {
  const r = await fetch(base + path, { method, headers: { ...headers, ...(body ? { 'content-type': 'application/json' } : {}) }, body: body && JSON.stringify(body) });
  const text = await r.text();
  lines.push(`${method} ${clean(path)} ${body ? clean(JSON.stringify(body)) : ''}\n  ${r.status} ${clean(text)}`);
  let json = null; try { json = JSON.parse(text); } catch {}
  return { status: r.status, json, confirm: r.headers.get('aronia-confirm-token') };
}
const q = p => call('GET', '/api/query/v1' + p);
const a = (m, p, b, h) => call(m, '/api/authoring/v1' + p, b, { authorization: `Bearer ${token}`, ...h });
const ok = (r, what) => { if (r.status >= 300) throw new Error(`${what}: HTTP ${r.status} ${JSON.stringify(r.json)}`); return r.json; };
// What needs confirming runs dry first, then with the dry run's token.
const confirmed = async (p, b) => {
  const dry = await a('POST', `${p}?dryRun=true`, b), t = dry.confirm ?? dry.json?.confirmToken;
  return dry.status >= 300 ? dry : a('POST', p, b, t ? { 'Aronia-Confirm-Token': t } : {});
};
async function reads(label) {
  lines.push(`\n## ${label}`);
  for (const locale of ['en', 'nb']) {
    for (const t of ['article', 'author', 'tag', 'landingPage']) await q(`/entries?site=main&locale=${locale}&type=${t}&limit=50`);
    await q(`/sites/main/tree?locale=${locale}&limit=100`);
    await q(`/sites/main/routes?locale=${locale}&limit=100`);
  }
  await q('/entries?site=main&type=article&sort=-publishedOn&limit=3&select=heading,author{name}&count=exact');
  await q('/entries?site=main&type=article&sort=title&limit=50&select=heading');
  await q('/entries?site=main&type=article&where[publishedOn][gte]=2026-09-01&select=heading');
  await q('/entries?site=main&type=landingPage&where[parent][exists]=true&select=heading');
  await q('/entries?site=main&locale=nb&type=article&where[publishedOn][lt]=2026-10-01&sort=publishedOn&limit=2&select=heading');
  for (const p of ['/', '/journal', '/journal/2026/layering-for-autumn-hikes', '/about/workshop', '/no-such-page']) await q(`/sites/main/resolve?path=${p}`);
  await q('/sites/main/resolve?path=/nb');
  await q('/sites'); await q('/sites/main');
}
process.on('exit', () => writeFileSync(out, lines.join('\n') + '\n'));
await reads('seeded');
const resolved = async p => ok(await q(`/sites/main/resolve?path=${p}`), p).entry?.id;
const article = await resolved('/journal/2026/layering-for-autumn-hikes'), journal = await resolved('/journal');
// An edit stays a draft until it is published.
ok(await a('PATCH', `/entries/${article}`, { locale: 'en', set: { heading: 'An edited heading' } }), 'edit');
ok(await a('GET', `/entries/${article}`), 'get');
await q(`/entries/${article}`);
ok(await a('POST', `/entries/${article}/publish`, {}), 'publish');
// A new slug leaves a redirect; the anchor's new slug moves every article below it.
ok(await a('PATCH', `/entries/${article}`, { set: { slug: 'layers-for-autumn' } }), 'slug');
ok(await a('POST', `/entries/${article}/publish`, {}), 'publish slug');
ok(await a('PATCH', `/entries/${journal}`, { set: { slug: 'field-notes' } }), 'anchor slug');
ok(await a('POST', `/entries/${journal}/publish`, {}), 'publish anchor');
for (const p of ['/journal/2026/layering-for-autumn-hikes', '/journal/2026/layers-for-autumn', '/field-notes/2026/layers-for-autumn']) await q(`/sites/main/resolve?path=${p}`);
// Two articles swap addresses in one changeset.
const make = async (slug, heading) => { const r = ok(await a('POST', '/entries', { type: 'article', site: 'main', fields: { slug, heading, publishedOn: '2027-03-05' } }), 'create ' + slug); return r.entry.id; };
const one = await make('swap-one', 'Swap one'), two = await make('swap-two', 'Swap two');
for (const id of [one, two]) ok(await a('POST', `/entries/${id}/publish`, {}), 'publish ' + id);
const set = ok(await a('POST', '/changesets', { title: 'Swap' }), 'changeset'), cs = set.changeset?.id ?? set.id;
ok(await a('PATCH', `/entries/${one}`, { changeset: cs, set: { slug: 'swap-two' } }), 'swap 1');
ok(await a('PATCH', `/entries/${two}`, { changeset: cs, set: { slug: 'swap-one' } }), 'swap 2');
ok(await a('GET', `/changesets/${cs}/diff`), 'diff');
ok(await a('POST', `/changesets/${cs}/validate`, {}), 'validate');
ok(await confirmed(`/changesets/${cs}/publish`, {}), 'publish changeset');
for (const p of ['swap-one', 'swap-two']) await q(`/sites/main/resolve?path=/field-notes/2027/${p}`);
// Two pages change places in the tree, then a page is nested and brought back.
const tree = ok(await a('GET', '/sites/main/tree?limit=50'), 'tree'), top = (tree.items ?? []).filter(i => i.depth === 1).map(i => i.id ?? i.entry?.id);
if (top.length >= 2) {
  ok(await confirmed(`/entries/${top[1]}/move`, { before: top[0] }), 'move before');
  await q('/sites/main/tree?locale=en&limit=100');
  ok(await confirmed(`/entries/${top[0]}/move`, { before: top[1] }), 'move back');
}
// Down, up, deleted and restored.
ok(await confirmed(`/entries/${one}/unpublish`, {}), 'unpublish');
ok(await a('POST', `/entries/${one}/publish`, {}), 'republish');
ok(await confirmed(`/entries/${two}/delete`, {}), 'delete');
ok(await a('POST', `/entries/${two}/restore`, {}), 'restore');
// Refusals: a taken address, a bad path and a missing entry.
await a('PATCH', `/entries/${two}`, { set: { slug: 'swap-two' } }); await a('POST', `/entries/${two}/publish`, {});
await a('PATCH', `/entries/${one}`, { set: { nope: 1 } });
await a('GET', '/entries/0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01');
await a('GET', `/entries/${article}/versions`); await a('GET', '/entries?type=article&limit=20'); await a('GET', '/changesets');
await reads('after');
const failed = lines.filter(l => /\n  5\d\d /.test(l));
for (const l of failed) console.log(l.slice(0, 400));
console.log(`${lines.length} calls, ${failed.length} server errors`);
