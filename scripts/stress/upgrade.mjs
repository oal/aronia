#!/usr/bin/env node
// The upgrade-path harness's driver (scripts/stress/upgrade.sh runs it; see that script for how to run it).
// Dependency-free Node. Subcommands:
//   model --file <Article.cs> --version 2|3|4   rewrites a scratch copy of the sample model for phase 4
//   fill        (old host) fills the database with a real site's state and records before.json
//   check-dev   (HEAD, Development) compares the reads and checks drafts, tokens, changesets, redirect, asset, log
//   check-prod  (HEAD, Production) old local-developer tokens refused, reads unchanged, its scheduled changeset fails
//   snapshot --name <n>   records the published reads into snapshots/<n>.json
//   load --out <file>     a steady read load until SIGINT (statuses per second, connection errors as down time)
//   expand --version 2|3|4  after a restart on a scratch model: plan state, reads against the previous snapshot,
//                           the destructive apply (v4)
//   expand-load           judges the load file
//   summary               prints summary.md
// Every check prints PASS/FAIL and is appended to <work>/checks.jsonl; the exit code is 1 when one failed.
import { spawn, spawnSync } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { appendFileSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import http from 'node:http';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const [cmd, ...rest] = process.argv.slice(2);
const args = {};
for (let i = 0; i < rest.length; i++) {
  const k = rest[i].replace(/^--/, '');
  args[k] = rest[i + 1] && !rest[i + 1].startsWith('--') ? rest[++i] : '1';
}
const BASE = (args.base ?? 'http://127.0.0.1:5220').replace(/\/$/, '');
const Q = `${BASE}/api/query/v1`;
const A = `${BASE}/api/authoring/v1`;
const WORK = args.work ?? '.';
const DEV_TOKEN = 'aru_dev_local_example_token';
const log = (...m) => console.log(`[${new Date().toISOString().slice(11, 19)}]`, ...m);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
let failed = 0;

function check(name, ok, detail = '') {
  const line = { name, ok: !!ok, detail: typeof detail === 'string' ? detail : JSON.stringify(detail), phase: cmd, at: new Date().toISOString() };
  appendFileSync(join(WORK, 'checks.jsonl'), JSON.stringify(line) + '\n');
  console.log(`${ok ? '\x1b[32mPASS\x1b[0m' : '\x1b[31mFAIL\x1b[0m'} ${name}${line.detail ? ` — ${line.detail.slice(0, 600)}` : ''}`);
  if (!ok) failed++;
  return !!ok;
}
const note = (name, detail) => {
  appendFileSync(join(WORK, 'checks.jsonl'), JSON.stringify({ name, note: true, detail: typeof detail === 'string' ? detail : JSON.stringify(detail), phase: cmd, at: new Date().toISOString() }) + '\n');
  console.log(`NOTE ${name} — ${(typeof detail === 'string' ? detail : JSON.stringify(detail)).slice(0, 800)}`);
};

// ---------- HTTP ----------
const agent = new http.Agent({ keepAlive: true, maxSockets: 64 });
function send(method, url, { headers = {}, body, raw = false, timeout = 30000 } = {}) {
  return new Promise((resolve) => {
    const payload = body === undefined ? undefined : typeof body === 'string' || Buffer.isBuffer(body) ? body : JSON.stringify(body);
    const started = performance.now();
    const req = http.request(url, {
      method, agent,
      headers: { ...(payload !== undefined && !headers['content-type'] ? { 'content-type': 'application/json' } : {}), ...(payload !== undefined ? { 'content-length': Buffer.byteLength(payload) } : {}), ...headers },
    }, (res) => {
      const chunks = [];
      res.on('data', (d) => chunks.push(d));
      res.on('end', () => {
        const buf = Buffer.concat(chunks);
        const text = raw ? '' : buf.toString('utf8');
        let json;
        try { json = text ? JSON.parse(text) : undefined; } catch { json = undefined; }
        resolve({ status: res.statusCode, headers: res.headers, text, json, buf, ms: performance.now() - started });
      });
    });
    req.setTimeout(timeout, () => req.destroy(new Error('timeout')));
    req.on('error', (e) => resolve({ status: 'error', error: e.code ?? e.message, ms: performance.now() - started, headers: {}, text: '' }));
    req.end(payload);
  });
}
const bearer = (t) => (t ? { authorization: `Bearer ${t}` } : {});
async function api(method, path, token, body, extra = {}) {
  const r = await send(method, `${A}${path}`, { headers: { ...bearer(token), ...(extra.headers ?? {}) }, body });
  if (extra.expect && !(Array.isArray(extra.expect) ? extra.expect : [extra.expect]).includes(r.status)) {
    throw new Error(`${method} ${path}: ${r.status} ${r.text?.slice(0, 1500)}`);
  }
  return r;
}

// A write the version may ask to confirm (since M14-A2 a move of a published page in the shared draft answers 428 without
// its dry run's token): the dry run first, then the call with its confirm token when it gave one.
async function confirmed(method, path, token, body, extra = {}) {
  const dry = await api(method, `${path}${path.includes('?') ? '&' : '?'}dryRun=true`, token, body);
  const confirm = dry.status === 200 ? dry.headers['aronia-confirm-token'] : undefined;
  return api(method, path, token, body, { ...extra, headers: { ...(extra.headers ?? {}), ...(confirm ? { 'aronia-confirm-token': confirm } : {}) } });
}

// ---------- psql ----------
function psql(sql) {
  const parts = args.psql.split(' ').filter(Boolean);
  return new Promise((resolve, reject) => {
    const p = spawn(parts[0], parts.slice(1), { stdio: ['pipe', 'pipe', 'pipe'] });
    let out = '', err = '';
    p.stdout.on('data', (d) => (out += d));
    p.stderr.on('data', (d) => (err += d));
    p.on('close', (code) => (code === 0 ? resolve(out.trim()) : reject(new Error(`psql: ${err}`))));
    p.stdin.end(`SET search_path = aronia;\n${sql}`);
  });
}

// ---------- snapshots ----------
async function getJson(url, token) {
  const r = await send('GET', url, { headers: bearer(token) });
  return { status: r.status, body: r.json ?? r.text };
}
async function publishedSnapshot(extraPaths = [], previous = null) {
  const snap = {};
  const put = async (url, token) => { snap[url.replace(BASE, '')] = await getJson(url, token); return snap[url.replace(BASE, '')]; };
  const routes = [];
  let cursor = null;
  do {
    const r = await getJson(`${Q}/sites/main/routes?limit=500${cursor ? `&cursor=${encodeURIComponent(cursor)}` : ''}`);
    if (r.status !== 200) throw new Error(`routes: ${r.status} ${JSON.stringify(r.body).slice(0, 500)}`);
    routes.push(...r.body.items);
    cursor = r.body.next;
  } while (cursor);
  // Routes come by locale and entry id since the paged tree (by path before): compared in one order.
  routes.sort((x, y) => (x.locale < y.locale ? -1 : x.locale > y.locale ? 1 : x.path < y.path ? -1 : x.path > y.path ? 1 : 0));
  snap['/routes'] = { status: 200, body: routes };
  const paths = [...new Set([...routes.map((r) => r.path), ...extraPaths])].sort();
  for (const p of paths) await put(`${Q}/sites/main/resolve?path=${encodeURIComponent(p)}`);
  const schema = await getJson(`${Q}/schema`);
  const types = (schema.body?.types ?? []).map((t) => ({ key: t.key, kind: t.kind, localized: t.localized || (t.fields ?? []).some((f) => f.localized) }));
  const ids = new Set();
  for (const t of types) {
    if (t.kind === 'component' || t.kind === 'object') continue;
    for (const loc of t.localized ? ['en', 'nb'] : ['en']) {
      // The sample serves two sites since the help centre (docs); its own types aren't listed on the main site.
      const url = `${Q}/entries?site=main&type=${t.key}&locale=${loc}&limit=500`, r = await getJson(url);
      if (r.status === 400 && r.body?.reason === 'unknownType') continue;
      snap[url.replace(BASE, '')] = r;
      for (const it of r.body?.items ?? []) ids.add(it.id);
    }
  }
  for (const id of [...ids].sort()) for (const loc of ['en', 'nb']) await put(`${Q}/entries/${id}?site=main&locale=${loc}`);
  for (const loc of ['en', 'nb']) snap[`${Q}/sites/main/tree?depth=6&locale=${loc}`.replace(BASE, '')] = await treeSnapshot(`${Q}/sites/main/tree?depth=6&locale=${loc}`);
  for (const loc of ['en', 'nb']) await put(`${Q}/sites/main/singletons/siteSettings?locale=${loc}`);
  // The same reads as the snapshot compared against, even where the model no longer suggests them (a type that lost
  // its last localized field still answers ?locale=nb).
  for (const url of Object.keys(previous ?? {})) if (!(url in snap) && url.startsWith('/api/')) await put(`${BASE}${url}`);
  return snap;
}
// A tree as a list in depth-first pre-order, each page with its depth: the nested tree older versions answer
// ({ root: { …, children } }) flattened, or every page of the paged walk ({ items, next }) without hasChildren, which
// the nested form didn't have.
async function treeSnapshot(url) {
  const first = await getJson(url);
  if (first.status !== 200) return first;
  if (first.body?.root !== undefined) {
    const items = [];
    const flatten = (node, depth) => {
      const { children, moreChildren, ...entry } = node;
      void moreChildren;
      items.push({ ...entry, depth });
      for (const child of children ?? []) flatten(child, depth + 1);
    };
    if (first.body.root) flatten(first.body.root, 0);
    return { status: 200, body: { items } };
  }
  const items = [];
  for (let page = first; ; ) {
    if (page.status !== 200) return page;
    for (const { hasChildren, ...entry } of page.body.items) { void hasChildren; items.push(entry); }
    if (!page.body.next) break;
    page = await getJson(`${url}&cursor=${encodeURIComponent(page.body.next)}`);
  }
  return { status: 200, body: { items } };
}
async function authoringSnapshot(state, token) {
  const snap = {};
  const put = async (path) => { snap[path] = await getJson(`${A}${path}`, token); };
  for (const [id, locales] of Object.entries(state.drafted)) for (const loc of locales) await put(`/entries/${id}?locale=${loc}`);
  for (const [cs, ids] of Object.entries(state.changesetEntries)) {
    await put(`/changesets/${cs}`);
    await put(`/changesets/${cs}/diff`);
    for (const id of ids) await put(`/entries/${id}?locale=en&changeset=${cs}`);
  }
  await put(`/entries/${state.versioned}/versions?limit=50`);
  return snap;
}

// ---------- diff ----------
// `added` marks a key an object didn't have: the one difference a newer version may make without being named here. An
// extra list item isn't one.
function diff(a, b, path = '', out = []) {
  if (out.length > 5000) return out;
  if (a === b) return out;
  const ta = Array.isArray(a) ? 'array' : a === null ? 'null' : typeof a;
  const tb = Array.isArray(b) ? 'array' : b === null ? 'null' : typeof b;
  if (ta !== tb || (ta !== 'object' && ta !== 'array')) { out.push({ path, before: a, after: b }); return out; }
  if (/\/cacheTags$/.test(path) && ta === 'array') {
    // A set: a tag that went is a change at its place, one that came is at `+`.
    a.forEach((tag, i) => { if (!b.includes(tag)) out.push({ path: `${path}/${i}`, before: tag, after: undefined }); });
    for (const tag of b) if (!a.includes(tag)) out.push({ path: `${path}/+`, before: undefined, after: tag });
    return out;
  }
  if (ta === 'array') {
    for (let i = 0; i < Math.max(a.length, b.length); i++) {
      if (i >= a.length) out.push({ path: `${path}/${i}`, before: undefined, after: b[i] });
      else if (i >= b.length) out.push({ path: `${path}/${i}`, before: a[i], after: undefined });
      else diff(a[i], b[i], `${path}/${i}`, out);
    }
    return out;
  }
  for (const k of new Set([...Object.keys(a), ...Object.keys(b)])) {
    if (!(k in a)) out.push({ path: `${path}/${k}`, before: undefined, after: b[k], added: true });
    else if (!(k in b)) out.push({ path: `${path}/${k}`, before: a[k], after: undefined });
    else diff(a[k], b[k], `${path}/${k}`, out);
  }
  return out;
}
const shape = (p) => p.replace(/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/g, '{id}').replace(/\/\d+(?=\/|$)/g, '/{n}');
const urlShape = (u) => shape(u.replace(/path=[^&]*/, 'path={p}'));

// Compares two snapshots; `allow(url, d)` returns a reason for an expected difference or null (a read only one of them has
// is a difference at the path ''). Returns the unexplained.
const always = (d) => (/\/traceId$/.test(d.path) ? 'traceId is per request' : null);
function compare(label, before, after, allowOwn) {
  const allow = (url, d) => always(d) ?? allowOwn(url, d);
  const unexplained = [];
  const explained = new Map();
  for (const url of new Set([...Object.keys(before), ...Object.keys(after)])) {
    const a = before[url], b = after[url];
    for (const d of a && b ? diff(a, b) : [{ path: '', before: a, after: b }]) {
      const reason = allow(url, { ...d, old: a });
      if (reason) {
        const key = `${reason} [${urlShape(url)} ${shape(d.path)}]`;
        explained.set(key, (explained.get(key) ?? 0) + 1);
      } else unexplained.push({ url, ...d });
    }
  }
  for (const [k, n] of explained) note(`${label}: expected difference`, `${n}× ${k}`);
  const grouped = new Map();
  for (const u of unexplained) {
    const key = `${urlShape(u.url)} ${shape(u.path)}`;
    if (!grouped.has(key)) grouped.set(key, { n: 0, example: u });
    grouped.get(key).n++;
  }
  for (const [k, g] of grouped) note(`${label}: UNEXPLAINED difference`, `${g.n}× ${k}: ${JSON.stringify(g.example.before)?.slice(0, 300)} → ${JSON.stringify(g.example.after)?.slice(0, 300)} (e.g. ${g.example.url})`);
  return unexplained;
}

function logErrors(file, since = 0) {
  if (!file || !existsSync(file)) return { lines: [], text: '' };
  const text = readFileSync(file, 'utf8').slice(since);
  const lines = text.split('\n');
  const bad = [];
  for (let i = 0; i < lines.length; i++) {
    if (/^(fail|crit): /.test(lines[i]) || /Unhandled exception/.test(lines[i])) bad.push(lines.slice(i, i + 3).join(' | ').slice(0, 600));
  }
  return { lines: bad, text };
}
const save = (name, data) => { mkdirSync(join(WORK, 'snapshots'), { recursive: true }); writeFileSync(join(WORK, 'snapshots', `${name}.json`), JSON.stringify(data, null, 1)); };
const load = (name) => JSON.parse(readFileSync(join(WORK, 'snapshots', `${name}.json`), 'utf8'));
const loadState = () => JSON.parse(readFileSync(join(WORK, 'state.json'), 'utf8'));
const sha256 = (buf) => createHash('sha256').update(buf).digest('hex');

async function tokenChecks(state) {
  const out = {};
  out.personal = (await api('GET', '/changesets?limit=1', state.tokens.personal)).status;
  out.service = (await api('GET', '/changesets?limit=1', state.tokens.service)).status;
  out.read = (await send('GET', `${Q}/entries?site=main&type=article&limit=1`, { headers: bearer(state.tokens.read) })).status;
  out.preview = (await send('GET', `${Q}/sites/main/resolve?path=/fresh`, { headers: bearer(state.tokens.preview) })).status;
  out.cliSaved = state.tokens.cli ? (await api('GET', '/changesets?limit=1', state.tokens.cli)).status : null;
  return out;
}
async function tokenBodies(state) {
  const out = {};
  for (const [k, t] of Object.entries(state.tokens)) {
    if (!t) continue;
    const r = k === 'read' || k === 'preview'
      ? await send('GET', `${Q}/sites/main/resolve?path=${k === 'preview' ? '/fresh' : '/'}`, { headers: bearer(t) })
      : await api('GET', '/changesets?limit=1', t);
    out[k] = { status: r.status, reason: r.json?.reason ?? r.json?.errors?.[0]?.reason ?? null, type: r.json?.type ?? null };
  }
  return out;
}

// ---------- model (phase 4 scratch copies) ----------
function rewriteModel() {
  const v = Number(args.version);
  let src = readFileSync(args.file, 'utf8');
  const sub = (from, to) => { if (!src.includes(from)) throw new Error(`model: '${from.slice(0, 60)}' not found`); src = src.replace(from, to); };
  // v2: Article gains Kicker (a default), LandingPage.Summary becomes Teaser ([RenamedFrom("summary")]).
  sub('    public Components<ISection> Sections { get; init; } = [];\n',
    '    public Components<ISection> Sections { get; init; } = [];\n\n    /// <summary>A short label above the heading (added by the upgrade harness, with a default).</summary>\n    [MaxLength(40)]\n    public string Kicker { get; init; } = "News";\n');
  const landing = src.indexOf('public sealed partial record LandingPage');
  const summary = '    [MaxLength(300), Searchable(SearchWeight.C)]\n    public string? Summary { get; init; }';
  const at = src.indexOf(summary, landing);
  if (landing < 0 || at < 0) throw new Error('model: LandingPage.Summary not found');
  const renamed = `    [MaxLength(300), Searchable(SearchWeight.C)${v >= 3 ? '' : ', RenamedFrom("summary")'}]\n    public string? Teaser { get; init; }`;
  src = src.slice(0, at) + renamed + src.slice(at + summary.length);
  // v4: Author.Bio removed (a prune with stored values: destructive).
  if (v >= 4) sub('    [Localized, MaxLength(500)]\n    public string? Bio { get; init; }\n', '');
  writeFileSync(args.file, src);
  // The labels follow the fields (a key naming a field the model doesn't have is PD0031): summary's is teaser's from v2,
  // and bio's goes with it in v4.
  const labelsFile = join(dirname(args.file), 'Labels.nb.resx');
  if (existsSync(labelsFile)) {
    let labels = readFileSync(labelsFile, 'utf8');
    labels = labels.replace(/<data name="landingPage\.summary(:description)?"/g, '<data name="landingPage.teaser$1"');
    if (v >= 4) labels = labels.replace(/\s*<data name="author\.bio(:description)?" xml:space="preserve">\s*<value>[^<]*<\/value>\s*<\/data>/g, '');
    writeFileSync(labelsFile, labels);
  }
}

// ---------- fill (old host) ----------
async function fill() {
  const state = { from: args.from, drafted: {}, changesetEntries: {}, tokens: {}, paths: {} };
  const local = await send('POST', `${A}/auth/local`, { body: { client: 'upgrade-script' } });
  if (local.status !== 200 && local.status !== 201) throw new Error(`auth/local: ${local.status} ${local.text}`);
  const pat = local.json.secret ?? local.json.token;
  state.tokens.personal = pat;
  const ops = (await api('GET', '/operations', pat)).json;
  const opNames = new Set((ops?.operations ?? ops?.items ?? ops ?? []).map?.((o) => o.name ?? o.id) ?? []);
  // What the version's own model says, to tell a field the model gained since from one an answer gained.
  save('before-schema', (await getJson(`${Q}/schema`)).body);

  log('fill: content of its own, beside whatever the version seeds');
  const ids = state.ids = await ownContent(pat);

  log('fill: published versions of an article');
  for (let k = 1; k <= 3; k++) {
    await api('PATCH', `/entries/${ids.article}`, pat, { locale: 'en', set: { summary: `A first article, version ${k} before the upgrade.` } }, { expect: 200 });
    await api('POST', `/entries/${ids.article}/publish`, pat, {}, { expect: 200 });
  }
  state.versioned = ids.article;

  log('fill: a page that moves (its old path redirects)');
  const moving = (await api('POST', '/entries', pat, { type: 'landingPage', site: 'main', locale: 'en', parent: ids.home, fields: { slug: 'moving', heading: 'A page that moves', summary: 'Made under the front page, then moved under a section.' } }, { expect: 201 })).json.entry.id;
  await api('POST', `/entries/${moving}/publish`, pat, {}, { expect: 200 });
  await confirmed('POST', `/entries/${moving}/move`, pat, { parent: ids.section }, { expect: 200 });
  await api('POST', `/entries/${moving}/publish`, pat, {}, { expect: 200 });
  state.ids.moving = moving;
  state.paths.redirectFrom = '/moving';
  state.paths.redirectTo = '/upgrade-section/moving';

  log('fill: shared drafts and a checkpoint');
  await api('PATCH', `/entries/${ids.home}`, pat, { locale: 'en', set: { summary: 'A shared draft written before the upgrade.' } }, { expect: 200 });
  await api('POST', `/entries/${ids.home}/checkpoints`, pat, { locale: 'en', note: 'Saved before the upgrade' }, { expect: [200, 201] });
  await api('PATCH', `/entries/${ids.home}`, pat, { locale: 'en', set: { heading: 'Home (draft)' } }, { expect: 200 });
  await api('PATCH', `/entries/${ids.author}`, pat, { locale: 'nb', set: { bio: 'Et delt utkast skrevet før oppgraderingen.' } }, { expect: 200 });
  state.drafted[ids.home] = ['en', 'nb'];
  state.drafted[ids.author] = ['en', 'nb'];

  log('fill: an open changeset with edits and a created page');
  const open = (await api('POST', '/changesets', pat, { title: 'Open before the upgrade' }, { expect: 201 })).json;
  state.open = open.changeset?.id ?? open.id;
  await api('PATCH', `/entries/${ids.guide}`, pat, { locale: 'en', changeset: state.open, set: { heading: 'A guide (open changeset)' } }, { expect: 200 });
  const fresh = (await api('POST', '/entries', pat, { type: 'landingPage', site: 'main', locale: 'en', parent: ids.home, changeset: state.open, fields: { slug: 'fresh', heading: 'Made in an open changeset', summary: 'Published only after the upgrade.' } }, { expect: 201 })).json.entry.id;
  state.ids.fresh = fresh;
  state.changesetEntries[state.open] = [ids.guide, fresh];

  log('fill: a changeset scheduled soon, and one scheduled far ahead');
  const soon = (await api('POST', '/changesets', pat, { title: 'Scheduled soon, before the upgrade' }, { expect: 201 })).json;
  state.soon = soon.changeset?.id ?? soon.id;
  await api('PATCH', `/entries/${ids.section}`, pat, { locale: 'en', changeset: state.soon, set: { summary: 'Published by the schedule after the upgrade.' } }, { expect: 200 });
  state.soonAt = new Date(Date.now() + Number(args['schedule-delay'] ?? 150) * 1000).toISOString();
  await api('POST', `/changesets/${state.soon}/schedule`, pat, { publishAt: state.soonAt }, { expect: 200 });
  const far = (await api('POST', '/changesets', pat, { title: 'Scheduled far ahead, before the upgrade' }, { expect: 201 })).json;
  state.far = far.changeset?.id ?? far.id;
  await api('PATCH', `/entries/${ids.news}`, pat, { locale: 'en', changeset: state.far, set: { intro: 'Published by the far schedule.' } }, { expect: 200 });
  state.farAt = '2030-01-01T00:00:00.000Z';
  await api('POST', `/changesets/${state.far}/schedule`, pat, { publishAt: state.farAt }, { expect: 200 });
  state.changesetEntries[state.soon] = [ids.section];
  state.changesetEntries[state.far] = [ids.news];

  log('fill: tokens (personal, service, read, preview) and the CLI\'s saved token');
  const mk = async (body) => { const r = await api('POST', '/tokens', pat, body, { expect: [200, 201] }); return r.json.secret ?? r.json.token?.secret; };
  state.tokens.service = await mk({ kind: 'service', name: 'Upgrade service token', scopes: ['content:read', 'content:write'], roles: ['editor'] });
  state.tokens.read = await mk({ kind: 'read', name: 'Upgrade read token', site: 'main' });
  const preview = await api('POST', '/preview-tokens', pat, { site: 'main', changesets: [state.open], shared: true }, { expect: [200, 201] });
  state.tokens.preview = preview.json.secret ?? preview.json.token;
  try {
    const creds = readFileSync(join(WORK, 'aronia-config', 'credentials.json'), 'utf8');
    state.tokens.cli = (creds.match(/ar[a-z]_[A-Za-z0-9_\-]+/) ?? [])[0] ?? null;
  } catch { state.tokens.cli = null; }

  if (opNames.has('users.invite')) {
    log('fill: an invitation (users.invite)');
    const inv = await api('POST', '/users', pat, { email: 'editor@example.com', name: 'An Editor', roles: ['editor'] });
    state.invited = { status: inv.status, body: inv.json };
  }

  log('fill: the article\'s image');
  const article = await getJson(`${Q}/entries/${ids.article}?site=main&select=hero`);
  const heroUrl = article.body?.fields?.hero?.url ?? article.body?.hero?.url;
  if (heroUrl) {
    const r = await send('GET', heroUrl.startsWith('http') ? heroUrl : `${BASE}${heroUrl}`, { raw: true });
    state.asset = { url: heroUrl, status: r.status, sha256: sha256(r.buf), type: r.headers['content-type'] };
  }
  log('fill: two uploads nobody titled (one published, one only a shared draft)');
  state.untitled = await untitledUploads(pat);
  note('fill: old version', `${args.from}; operations ${opNames.size}`);
  state.tokenStatusesOld = await tokenChecks(state);
  note('fill: tokens on the old version', state.tokenStatusesOld);

  log('fill: recording the published reads and the drafts');
  const extra = [state.paths.redirectFrom, '/no-such-page'];
  writeFileSync(join(WORK, 'state.json'), JSON.stringify(state, null, 1));
  save('before-published', await publishedSnapshot(extra));
  save('before-authoring', await authoringSnapshot(state, pat));
  state.previewView = await getJson(`${Q}/sites/main/resolve?path=/fresh`, state.tokens.preview);
  writeFileSync(join(WORK, 'state.json'), JSON.stringify(state, null, 1));
  const errs = logErrors(args['host-log']);
  note('fill: old host log errors', `${errs.lines.length}${errs.lines.length ? `: ${errs.lines.slice(0, 5).join(' || ')}` : ''}`);
  log(`fill: done (${Object.keys(load('before-published')).length} published reads recorded)`);
}

// The entries the harness changes, so that it runs whatever the version's sample seeds. It makes its own (published in both
// locales where that matters) and only finds what a site has one of: the front page, the page articles are mounted under
// and an image big enough for a preset.
async function ownContent(token) {
  const found = async (what, url, pick) => {
    const r = await getJson(url);
    const id = r.status === 200 ? pick(r.body) : undefined;
    if (!id) throw new Error(`the old site has no ${what}: ${r.status} ${JSON.stringify(r.body).slice(0, 500)}`);
    return id;
  };
  const home = await found('front page', `${Q}/sites/main/resolve?path=/`, (b) => b.entry?.id);
  const news = await found('page its articles are mounted under', `${Q}/sites/main/singletons/siteSettings?locale=en`, (b) => (b.entry ?? b).fields?.newsPage?.id);
  const image = await found('published image', `${Q}/entries?site=main&type=image&locale=en&limit=1`, (b) => b.items?.[0]?.id);
  const make = async (body, nb) => {
    const id = (await api('POST', '/entries', token, body, { expect: 201 })).json.entry.id;
    if (nb) await api('PATCH', `/entries/${id}`, token, { locale: 'nb', set: nb }, { expect: 200 });
    await api('POST', `/entries/${id}/publish`, token, {}, { expect: 200 });
    return id;
  };
  const author = await make({ type: 'author', locale: 'en', fields: { name: 'Upgrade Author', bio: 'Writes before the upgrade.' } }, { bio: 'Skriver før oppgraderingen.' });
  const section = await make({ type: 'landingPage', site: 'main', locale: 'en', parent: home, fields: { slug: 'upgrade-section', heading: 'A section', summary: 'A page with a page under it.' } },
    { slug: 'oppgradering', heading: 'En seksjon' });
  const article = await make({ type: 'article', site: 'main', locale: 'en', fields: { slug: 'upgrade-article', heading: 'An article', summary: 'With an image and an author.', publishedOn: '2026-03-02', author, hero: image } },
    { slug: 'oppgraderingsartikkel', heading: 'En artikkel' });
  const guide = await make({ type: 'article', site: 'main', locale: 'en', fields: { slug: 'upgrade-guide', heading: 'A guide', publishedOn: '2026-04-02', author } });
  return { home, news, author, section, article, guide };
}

// Uploads a small PNG and makes two image entries of it with no alt text (the title field): one published, one left as
// a shared draft. An asset without a title goes by its file's name.
const PNG_1X1 = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64');
async function untitledUploads(token) {
  const boundary = `----upgrade${randomUUID().replace(/-/g, '')}`;
  const body = Buffer.concat([
    Buffer.from(`--${boundary}\r\nContent-Disposition: form-data; name="file"; filename="untitled-upload.png"\r\nContent-Type: image/png\r\n\r\n`),
    PNG_1X1,
    Buffer.from(`\r\n--${boundary}--\r\n`),
  ]);
  const up = await send('POST', `${A}/uploads`, { headers: { ...bearer(token), 'content-type': `multipart/form-data; boundary=${boundary}` }, body });
  if (up.status !== 200 && up.status !== 201) throw new Error(`uploads: ${up.status} ${up.text.slice(0, 500)}`);
  const sha256 = up.json.blob?.sha256 ?? up.json.sha256;
  const make = async (name) => (await api('POST', '/entries', token, { type: 'image', locale: 'en', fields: { blob: { sha256, name } } }, { expect: 201 })).json.entry.id;
  const published = await make('untitled-upload.png');
  await api('POST', `/entries/${published}/publish`, token, {}, { expect: 200 });
  const draft = await make('untitled-draft.png');
  return { published, draft, names: { [published]: 'untitled-upload.png', [draft]: 'untitled-draft.png' } };
}

// ---------- what may differ between the old version's answers and HEAD's ----------
// A value that changed or went is a failure unless CHANGED names it, with the commit that changed it on purpose: only a
// version without that commit may differ so. A key an answer gained is a failure unless ADDED names it, with the value it
// must have: a key can be data (a locale in sys.alternates) or a case (route.canonical), so a new one is looked at first.
// A field of an entry is content: only one the version's own model didn't have may appear, empty or with its default.
const CHANGED = [
  { commit: '83d39b0b', url: /^\/changesets\/[^/]+(\/diff)?$/, path: /^\/body\/contentHash$/, is: (d) => /^sha256:/.test(d.before) && /^sha256:/.test(d.after),
    why: 'the content hash also covers the shared state a publish reads (03: an approval from before must be given again)' },
  { commit: 'f8e24be8', url: /\/singletons\//, path: /\/cacheTags\/\+$/, is: (d) => /^l:main:siteSettings:(en|nb)$/.test(d.after), why: "a singleton's read also carries its type's listing tag" },
];
const localeOrNull = (v) => v === null || v === 'en' || v === 'nb';
const same = (value) => (v) => JSON.stringify(v) === JSON.stringify(value);
const ADDED = [
  { path: /\/sys\/locale$/, is: (v, sys) => localeOrNull(v) && (v === null) === ((sys?.url ?? null) === null), why: 'the locale a reference or breadcrumb is read in' },
  { path: /\/fields\/(.+\/)?[^/]+\/locale$/, is: localeOrNull, link: true, why: 'the locale an internal link goes to' },
  { path: /\/marks\/\d+\/attrs\/url$/, is: (v, link) => v === (link.ref?.sys?.url ?? null), link: true, why: "a rich-text internal link's address: its target's" },
  { url: /\/resolve\?/, path: /^\/body\/locale$/, is: localeOrNull, why: 'the locale a redirect goes to' },
  { url: /^\/entries\//, path: /^\/body\/sys\/visibility$/, is: same(['public']), why: "an entry's own visibility" },
  { url: /^\/entries\//, path: /^\/body\/sys\/effectiveVisibility$/, is: same([]), why: 'the visibility an entry gets from the tree: nothing asked' },
  { url: /^\/entries\//, path: /^\/body\/sys\/visibilityChanged$/, is: same(false), why: 'whether a draft changes the visibility' },
  { url: /^\/changesets\/[^/]+\/diff$/, path: /^\/body\/entries\/\d+\/visibility$/, is: same(null), why: "the change to an entry's visibility" },
  { url: /^\/entries\//, path: /^\/body\/sys\/publishUntil(Changed|Entry|Failed|Locale)?$/, is: same(null), why: "an entry's end time: none set" },
  { url: /^\/changesets\/[^/]+\/diff$/, path: /^\/body\/entries\/\d+\/publishUntil$/, is: same(null), why: "the change to an entry's end time" },
  { url: /^\/changesets\/[^/]+$/, path: /^\/body\/sites$/, is: same(['main']), why: 'the sites a changeset changes' },
  { url: /^\/changesets\/[^/]+$/, path: /^\/body\/mayRename$/, is: same(null), why: 'whether someone limited to some sites may rename the changeset: not asked for anyone else' },
  { url: /^\/entries\//, path: /^\/body\/sys\/address$/, is: (v, sys) => (sys.url === null ? v === null || v === '/fresh' : v === sys.url), why: "the entry's path in the layer read: the published one, or that of the page only the open changeset has" },
  { path: /\/fields\/(.+\/)?decorative$/, is: same(false), why: "whether an entry's picture is decorative: not marked" },
  { url: /^\/changesets\/[^/]+$/, path: /^\/body\/wantedPublishAt$/, is: same(null), why: 'the time asked for in a review: none' },
  { url: /^\/changesets\/[^/]+$/, path: /^\/body\/review\/approvers$/, is: same({ names: [], count: 0, you: true }), why: 'who may approve: only the reader' },
  { url: /^\/changesets\/[^/]+\/diff$/, path: /^\/body\/(entries\/\d+\/)?since$/, is: same(null), why: 'what changed since a review: none was given' },
];
let models = null; // { from, before, after }: the version compared with, and both versions' manifests (check-dev reads them)

const hasCommit = (from, commit) => {
  const r = spawnSync('git', ['-C', dirname(fileURLToPath(import.meta.url)), 'merge-base', '--is-ancestor', commit, from], { encoding: 'utf8' });
  if (r.status !== 0 && r.status !== 1) throw new Error(`git merge-base ${commit} ${from}: ${r.stderr}`);
  return r.status === 0;
};
const at = (root, path) => path.split('/').slice(1).reduce((o, k) => o?.[k], root);

function upgradeAllowance(url, d) {
  const changed = CHANGED.find((c) => c.url.test(url) && c.path.test(d.path));
  if (changed) return !hasCommit(models.from, changed.commit) && changed.is(d) ? `${changed.why} (${changed.commit})` : null;
  // The listing of a type the old model doesn't have: nothing to compare with, and nothing in it.
  const listed = d.path === '' && d.before === undefined ? url.match(/\/entries\?site=main&type=(\w+)&/)?.[1] : undefined;
  if (listed !== undefined) {
    const has = (model) => model.types.some((t) => t.key === listed);
    const empty = d.after?.status === 200 && same([])(d.after.body?.items);
    return !has(models.before) && has(models.after) && empty ? `the type ${listed} added by the sample's model, with no entries` : null;
  }
  if (!d.added) return null;
  const parent = at(d.old, d.path.replace(/\/[^/]+$/, ''));
  const named = ADDED.find((a) => (!a.url || a.url.test(url)) && a.path.test(d.path) && (!a.link || parent?.kind === 'internal'));
  if (named) return named.is(d.after, parent) ? `added: ${named.why}` : null;
  // Content: the entry or component holding `fields` says its type.
  const [, holder, key] = d.path.match(/^(.*)\/fields\/([^/]+)$/) ?? [];
  const type = key && at(d.old, holder)?.type;
  const field = (model) => model.types.find((t) => t.key === type)?.fields.find((f) => f.key === key);
  const now = type && !field(models.before) && field(models.after);
  if (!now) return null;
  const empty = d.after === null || same([])(d.after) || same(now.default ?? null)(d.after);
  return empty ? `${type}.${key} added by the sample's model, empty here` : null;
}

// The untitled uploads read by their file's name everywhere HEAD names entries: the published document's sys.title,
// entries.find (shared view), and entries.search over the draft search documents (the indexer trails, so it is polled).
async function untitledChecks(state) {
  const { published, draft, names } = state.untitled;
  const pub = await getJson(`${Q}/entries/${published}?site=main&locale=en`);
  check('an untitled published upload\'s sys.title is its file\'s name', pub.body?.sys?.title === names[published], JSON.stringify({ status: pub.status, title: pub.body?.sys?.title }));
  const found = (await api('GET', '/entries?type=image&locale=en&limit=100', DEV_TOKEN)).json;
  const titleOf = (id) => (found?.items ?? []).find((it) => (it.id ?? it.entry?.id) === id);
  const titles = [published, draft].map((id) => titleOf(id)?.title ?? titleOf(id)?.entry?.title ?? null);
  check('entries.find names both untitled uploads by their files', titles[0] === names[published] && titles[1] === names[draft], JSON.stringify(titles));
  let hit = null;
  for (let i = 0; i < 30 && !hit; i++) {
    const r = (await api('GET', `/entries/search?q=${encodeURIComponent(names[draft])}&locale=en`, DEV_TOKEN)).json;
    hit = (r?.items ?? []).find((it) => it.entry?.id === draft) ?? null;
    if (!hit) await sleep(1000);
  }
  check('entries.search finds the untitled draft upload by its file\'s name', hit?.entry?.title === names[draft], JSON.stringify(hit?.entry ?? null));
}

async function checkDev() {
  const state = loadState();
  const before = load('before-published');
  models = { from: state.from, before: load('before-schema'), after: (await getJson(`${Q}/schema`)).body };
  log('check-dev: the published reads');
  const after = await publishedSnapshot([state.paths.redirectFrom, '/no-such-page'], before);
  save('after-dev-published', after);
  const un = compare('published reads (old → HEAD dev)', before, after, upgradeAllowance);
  check('every recorded published read is identical (expected additions aside)', un.length === 0, `${un.length} unexplained difference(s) over ${Object.keys(before).length} reads`);

  const authBefore = load('before-authoring');
  const authAfter = await authoringSnapshot(state, DEV_TOKEN);
  save('after-dev-authoring', authAfter);
  const una = compare('drafts and changesets (old → HEAD dev)', authBefore, authAfter, upgradeAllowance);
  check('drafts, changesets and history read the same (expected additions aside)', una.length === 0, `${una.length} unexplained difference(s)`);
  const home = (await api('GET', `/entries/${state.ids.home}?locale=en`, DEV_TOKEN)).json;
  const homeFields = home?.fields ?? home?.entry?.fields ?? {};
  check('the shared draft is intact', homeFields.heading === 'Home (draft)' && homeFields.summary === 'A shared draft written before the upgrade.', JSON.stringify({ heading: homeFields.heading, summary: homeFields.summary }));

  const drafted = (await api('GET', `/entries/${state.ids.fresh}?locale=en&changeset=${state.open}`, DEV_TOKEN)).json;
  check('the page only the open changeset has is at its address there', drafted?.sys?.url === null && drafted?.sys?.address === '/fresh', JSON.stringify({ url: drafted?.sys?.url, address: drafted?.sys?.address }));

  const tokens = await tokenBodies(state);
  note('old tokens on HEAD (Development)', tokens);
  check('old tokens work in development (personal, service, read, preview: 200)', ['personal', 'service', 'read', 'preview'].every((k) => tokens[k]?.status === 200), JSON.stringify(tokens));
  const previewUrl = '/api/query/v1/sites/main/resolve?path=/fresh';
  const pv = await getJson(`${BASE}${previewUrl}`, state.tokens.preview);
  const pd = compare('the old preview (old → HEAD dev)', { [previewUrl]: state.previewView }, { [previewUrl]: pv }, upgradeAllowance);
  check('the old preview token shows the open changeset as before', pv.status === 200 && pd.length === 0, pd.slice(0, 3));

  const redirect = await getJson(`${Q}/sites/main/resolve?path=${encodeURIComponent(state.paths.redirectFrom)}`);
  check('the moved page\'s old path still redirects', JSON.stringify(redirect.body).includes(state.paths.redirectTo), JSON.stringify(redirect).slice(0, 300));

  if (state.asset) {
    const r = await send('GET', state.asset.url.startsWith('http') ? state.asset.url : `${BASE}${state.asset.url}`, { raw: true });
    check('the uploaded asset still serves the same bytes', r.status === 200 && sha256(r.buf) === state.asset.sha256, `${r.status} ${r.headers['content-type']}`);
    const preset = await getJson(`${Q}/entries/${state.ids.article}?site=main&select=hero:card`);
    const card = JSON.stringify(preset.body).match(/"(\/api\/query\/v1\/assets\/[^"]+)"/)?.[1];
    if (card) {
      const c = await send('GET', `${BASE}${card.replace(/\\u0026/g, '&')}`, { raw: true });
      check('a preset of the asset renders', c.status === 200 && /image\//.test(c.headers['content-type'] ?? ''), `${c.status} ${c.headers['content-type']}`);
    } else check('a preset of the asset renders', false, `no preset URL in the article's hero: ${JSON.stringify(preset).slice(0, 300)}`);
  } else check('the uploaded asset was recorded', false, 'no hero URL in the old read');

  if (state.untitled) await untitledChecks(state);

  const far = (await api('GET', `/changesets/${state.far}`, DEV_TOKEN)).json;
  const farCs = far?.changeset ?? far;
  check('the far changeset is still scheduled, at the same time', farCs?.state === 'scheduled' && Date.parse(farCs?.publishAt) === Date.parse(state.farAt), JSON.stringify({ state: farCs?.state, publishAt: farCs?.publishAt }));
  check('the far changeset names nobody to approve it', farCs?.id === state.far && (farCs.review?.approvers ?? null) === null, JSON.stringify(farCs?.review ?? null));

  log('check-dev: publishing the open changeset');
  const pub = await api('POST', `/changesets/${state.open}/publish`, DEV_TOKEN, {});
  check('the open changeset publishes', pub.status === 200, `${pub.status} ${pub.text.slice(0, 300)}`);
  const fresh = await getJson(`${Q}/sites/main/resolve?path=/fresh`);
  check('its created page is live', fresh.status === 200, String(fresh.status));
  const guide = await getJson(`${Q}/entries/${state.ids.guide}?site=main&locale=en`);
  check('its edit is published', JSON.stringify(guide.body).includes('A guide (open changeset)'));

  const due = Date.parse(state.soonAt);
  log(`check-dev: waiting for the changeset scheduled at ${state.soonAt} (${Math.max(0, Math.round((due - Date.now()) / 1000))} s)`);
  const soonState0 = ((await api('GET', `/changesets/${state.soon}`, DEV_TOKEN)).json);
  check('the soon changeset is still scheduled after the upgrade', (soonState0?.changeset ?? soonState0)?.state === 'scheduled' || Date.now() > due, (soonState0?.changeset ?? soonState0)?.state);
  let soonState;
  for (let i = 0; Date.now() < due + 90_000; i++) {
    const r = (await api('GET', `/changesets/${state.soon}`, DEV_TOKEN)).json;
    soonState = r?.changeset ?? r;
    if (soonState?.state !== 'scheduled') break;
    await sleep(2000);
  }
  const section = await getJson(`${Q}/entries/${state.ids.section}?site=main&locale=en`);
  check('HEAD\'s worker publishes the scheduled changeset when due', soonState?.state === 'published' && JSON.stringify(section.body).includes('Published by the schedule after the upgrade.'),
    `${soonState?.state} ${Math.round((Date.now() - due) / 1000)} s after due`);

  const errs = logErrors(args['host-log']);
  check('HEAD (Development) logged no errors', errs.lines.length === 0, errs.lines.slice(0, 8).join(' || '));
  note('HEAD (Development) log, startup', (errs.text.match(/(schema|migrat|plan|restored|environment)[^\n]{0,200}/gi) ?? []).slice(0, 12).join(' || '));
  if (state.invited) {
    const users = await api('GET', '/users', DEV_TOKEN);
    note('users after the upgrade (Development)', `${users.status} ${users.text.slice(0, 600)}`);
  }
  save('after-dev-final', await publishedSnapshot([state.paths.redirectFrom, '/no-such-page']));
}

async function checkProd() {
  const state = loadState();
  const token = args.token;
  const tokens = await tokenBodies(state);
  note('old tokens on HEAD (Production)', tokens);
  check('the local developer\'s old tokens are refused outside development (401 invalidToken)',
    ['personal', 'service', 'read', 'preview'].every((k) => tokens[k]?.status === 401), JSON.stringify(tokens));
  check('a granted user\'s token works', (await api('GET', '/changesets?limit=1', token)).status === 200);
  const before = load('after-dev-final');
  const after = await publishedSnapshot([state.paths.redirectFrom, '/no-such-page'], before);
  const un = compare('published reads (HEAD dev → HEAD prod)', before, after, () => null);
  check('published reads are the same in Production', un.length === 0, `${un.length} difference(s)`);

  log('check-prod: the far changeset (scheduled by the local developer) made due in SQL');
  await psql(`UPDATE changesets SET publish_at = now() WHERE id = '${state.far}';`);
  let cs;
  for (let i = 0; i < 45; i++) {
    const r = (await api('GET', `/changesets/${state.far}`, token)).json;
    cs = r?.changeset ?? r;
    if (cs?.state !== 'scheduled') break;
    await sleep(2000);
  }
  const ev = await psql(`SELECT type || ' ' || payload::text FROM events WHERE changeset_id = '${state.far}' ORDER BY position DESC LIMIT 3;`);
  check('a changeset the local developer scheduled fails when due outside development (09: changeset.failed, tokenRevoked)',
    cs?.state !== 'published' && /changeset\.failed/.test(ev), `state ${cs?.state}; events: ${ev.slice(0, 500)}`);
  const news = await getJson(`${Q}/entries/${state.ids.news}?site=main&locale=en`);
  check('its edit was not published', !JSON.stringify(news.body).includes('Published by the far schedule.'));
  const errs = logErrors(args['host-log']);
  check('HEAD (Production) logged no errors', errs.lines.length === 0, errs.lines.slice(0, 8).join(' || '));
  const warn = (errs.text.match(/^warn: [^\n]*\n[^\n]*/gm) ?? []).map((w) => w.replace(/\s+/g, ' ').slice(0, 300));
  note('HEAD (Production) warnings', warn.slice(0, 10).join(' || '));
  check('the Production host reports the development database as restored (restoredOutboundOn)', /restored/i.test(errs.text), '');
  if (state.invited) {
    const users = await api('GET', '/users', token);
    note('users in Production', `${users.status} ${users.text.slice(0, 600)}`);
  }
}

// ---------- phase 4 ----------
async function snapshot() { save(args.name, await publishedSnapshot(['/no-such-page'])); log(`snapshot ${args.name} saved`); }

async function loadRun() {
  const paths = (load('expand-v1')['/routes'].body).map((r) => r.path);
  const urls = [
    ...paths.map((p) => `${Q}/sites/main/resolve?path=${encodeURIComponent(p)}`),
    `${Q}/entries?site=main&type=landingPage&locale=en&limit=20&select=heading`,
    `${Q}/entries?site=main&type=article&locale=en&limit=20`,
    `${Q}/entries?site=main&type=author&limit=20`,
    `${Q}/sites/main/tree?depth=3`,
  ];
  const seconds = new Map();
  const bad = [];
  let stop = false;
  process.on('SIGINT', () => { stop = true; });
  process.on('SIGTERM', () => { stop = true; });
  const rate = Number(args.rate ?? 40);
  let inflight = 0;
  while (!stop) {
    await sleep(1000 / rate);
    if (inflight > 200) continue;
    const url = urls[Math.floor(Math.random() * urls.length)];
    inflight++;
    send('GET', url, { timeout: 10000 }).then((r) => {
      inflight--;
      const s = Math.floor(Date.now() / 1000);
      const b = seconds.get(s) ?? { ok: 0, down: 0, other: {} };
      if (r.status === 200) b.ok++;
      else if (r.status === 'error' && /ECONNREFUSED|ECONNRESET|EPIPE|socket hang up/.test(r.error)) b.down++;
      else { b.other[r.status] = (b.other[r.status] ?? 0) + 1; if (bad.length < 50) bad.push({ at: new Date().toISOString(), url, status: r.status, error: r.error, body: r.text?.slice(0, 500) }); }
      seconds.set(s, b);
    });
  }
  await sleep(1500);
  writeFileSync(args.out, JSON.stringify({ seconds: [...seconds.entries()], bad }, null, 1));
}

let after4 = () => null;
function expandAllowance(v) {
  return (url, d) => {
    if (v === 2) {
      if (/\/fields\/teaser$|\/teaser$/.test(d.path) && d.before === undefined) return 'LandingPage.teaser (renamed from summary) served beside the alias';
      if (/\/fields\/kicker$|\/kicker$/.test(d.path) && d.before === undefined && d.after === 'News') return 'Article.kicker added with its default';
    }
    if (v === 3 && /\/fields\/summary$|\/summary$/.test(d.path) && d.after === undefined && url.includes('landingPage') === false) {
      return 'the summary alias of LandingPage.teaser dropped (contract)';
    }
    if (v === 3 && /\/fields\/summary$|\/summary$/.test(d.path) && d.after === undefined) return 'the summary alias of LandingPage.teaser dropped (contract)';
    if (v === 4 && /\/fields\/bio$|\/bio$/.test(d.path) && d.after === undefined) return 'Author.bio pruned';
    // Author's only localized field went: it reads as one invariant part (its version is the invariant part's, and a
    // read in nb answers in nb instead of falling back to en).
    if (v === 4 && (/type=author&/.test(url) || after4(url)?.type === 'author') && /^\/body(\/items\/\d+)?\/(sys\/version|locale)$/.test(d.path)) return 'author is no longer localized after the prune (one invariant part)';
    // A schema action that projects documents again (rebuildDocuments, pruneField) writes them now: their JSON changed.
    // v2's rename projects LandingPage's documents again under the new key.
    if (v >= 2 && /\/sys\/updatedAt$|\/lastModified$/.test(d.path)) return 'documents projected again by the schema action (sys.updatedAt, routes lastModified)';
    return null;
  };
}

async function expand() {
  const v = Number(args.version);
  const plan = await api('GET', '/schema/plan', DEV_TOKEN);
  const steps = plan.json?.steps ?? plan.json?.plan?.steps ?? [];
  note(`v${v}: schema plan after the restart`, `${plan.status} ${steps.length} step(s): ${steps.map((s) => `${s.kind}${s.destructive ? '(destructive)' : ''} ${s.type ?? ''}.${s.field ?? ''}`).join(', ')}`);
  const prev = load(`expand-v${v - 1}`);
  if (v < 4) {
    check(`v${v}: the plan applied at startup (nothing pending)`, plan.status === 200 && steps.length === 0, JSON.stringify(steps).slice(0, 300));
  } else {
    check('v4: the prune waits (a destructive step is pending)', steps.some((s) => s.destructive), JSON.stringify(steps).slice(0, 300));
    const pendingReads = await publishedSnapshot(['/no-such-page'], prev);
    const unp = compare('v4 pending: reads against v3', prev, pendingReads, () => null);
    check('v4: while the schema is pending, reads are unchanged', unp.length === 0, `${unp.length} difference(s)`);
    const write = await api('PATCH', `/entries/${loadState().ids.home}`, DEV_TOKEN, { locale: 'en', set: { heading: 'Home (draft, pending)' } });
    check('v4: while the schema is pending, writes are refused (schemaPending)', write.status === 503 && /schemaPending/.test(write.text), `${write.status} ${write.text.slice(0, 200)}`);
    const expectedHash = plan.json?.to ?? plan.json?.codeHash ?? plan.json?.hash;
    const no = await api('POST', '/schema/apply', DEV_TOKEN, { expectedHash });
    check('v4: apply without allowDestructive is refused (428 needs_confirmation/destructiveSteps)', no.status === 428 && /destructiveSteps/.test(no.text), `${no.status} ${no.text.slice(0, 300)}`);
    // An agent client (the development token honours Aronia-Client/Aronia-Agent) confirms with its dry run's token.
    const agentHeaders = { 'aronia-client': 'upgrade-harness', 'aronia-agent': 'true' };
    const noToken = await api('POST', '/schema/apply', DEV_TOKEN, { expectedHash, allowDestructive: true }, { headers: agentHeaders });
    check('v4: an agent applying with allowDestructive but no confirm token is asked to confirm (428 confirmTokenRequired)', noToken.status === 428 && /confirmTokenRequired/.test(noToken.text), `${noToken.status} ${noToken.text.slice(0, 200)}`);
    const dry = await api('POST', '/schema/apply?dryRun=true', DEV_TOKEN, { expectedHash, allowDestructive: true }, { headers: agentHeaders });
    const confirm = dry.headers['aronia-confirm-token'];
    const after = (await api('GET', '/schema/plan', DEV_TOKEN)).json;
    const stillPending = (after?.steps ?? after?.plan?.steps ?? []).some((s) => s.destructive);
    check('v4: the dry run gives a confirm token and applies nothing', dry.status === 200 && !!confirm && stillPending, `${dry.status}, token ${confirm ? 'given' : 'absent'}, still pending ${stillPending}`);
    const started = performance.now();
    const yes = await api('POST', '/schema/apply', DEV_TOKEN, { expectedHash, allowDestructive: true }, { headers: { ...agentHeaders, ...(confirm ? { 'aronia-confirm-token': confirm } : {}) } });
    check('v4: apply with allowDestructive and the dry run\'s confirm token applies the prune', yes.status === 200, `${yes.status} in ${Math.round(performance.now() - started)} ms: ${yes.text.slice(0, 200)}`);
  }
  const now = await publishedSnapshot(['/no-such-page'], prev);
  save(`expand-v${v}`, now);
  after4 = (url) => now[url]?.body;
  const un = compare(`v${v}: published reads against v${v - 1}`, prev, now, expandAllowance(v));
  check(`v${v}: published values unchanged where the change doesn't touch them`, un.length === 0, `${un.length} unexplained difference(s)`);
  if (v === 2) {
    const lp = await getJson(`${Q}/entries/${loadState().ids.section}?site=main&locale=en`);
    const f = lp.body?.fields ?? {};
    check('v2: the renamed field is served under its new key and its alias', f.teaser !== undefined && f.teaser === f.summary, JSON.stringify({ teaser: f.teaser, summary: f.summary }));
  }
}

function expandLoad() {
  const { seconds, bad } = JSON.parse(readFileSync(join(WORK, 'load.json'), 'utf8'));
  let ok = 0, down = 0, other = 0, downSeconds = 0;
  for (const [, b] of seconds) { ok += b.ok; down += b.down; other += Object.values(b.other).reduce((a, x) => a + x, 0); if (b.down > 0 && b.ok === 0) downSeconds++; }
  note('phase 4 read load', { requests: ok + down + other, ok, refusedWhileDown: down, secondsFullyDown: downSeconds, other, examples: bad.slice(0, 5) });
  check('phase 4: no read failed other than while the host was down (no 5xx, no unexpected status)', other === 0, `${other} failed read(s): ${JSON.stringify(bad.slice(0, 3))}`);
  const errs = logErrors(args['host-log']);
  check('phase 4: the hosts logged no errors', errs.lines.length === 0, errs.lines.slice(0, 8).join(' || '));
}

function summary() {
  const lines = readFileSync(join(WORK, 'checks.jsonl'), 'utf8').trim().split('\n').map((l) => JSON.parse(l));
  const md = ['# Upgrade path', '', `Work folder: ${WORK}`, '', '| phase | check | result | detail |', '|---|---|---|---|'];
  for (const l of lines) md.push(`| ${l.phase} | ${l.name} | ${l.note ? 'note' : l.ok ? 'PASS' : '**FAIL**'} | ${(l.detail ?? '').replace(/\|/g, '\\|').replace(/\n/g, ' ').slice(0, 400)} |`);
  writeFileSync(join(WORK, 'summary.md'), md.join('\n') + '\n');
  const f = lines.filter((l) => !l.note && !l.ok);
  console.log(`\n${lines.filter((l) => !l.note).length} checks, ${f.length} failed${f.length ? `: ${f.map((x) => x.name).join('; ')}` : ''}`);
}

const commands = { model: rewriteModel, fill, 'check-dev': checkDev, 'check-prod': checkProd, snapshot, load: loadRun, expand, 'expand-load': expandLoad, summary };
if (!commands[cmd]) { console.error(`unknown command ${cmd}`); process.exit(2); }
try {
  await commands[cmd]();
} catch (e) {
  console.error(`\x1b[31m${cmd} failed: ${e.stack ?? e}\x1b[0m`);
  process.exit(2);
}
process.exit(failed ? 1 : 0);
void randomUUID;
