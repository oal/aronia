#!/usr/bin/env node
// The large-content harness's driver (scripts/stress/large.sh starts it; see that script for how to run it).
// Dependency-free Node. Every request is timed and kept (case, name, status, ms, bytes, whether it is a large write
// the 1 s bar exempts); the host's RSS is sampled every 200 ms. Writes results.json and summary.md, prints PASS/FAIL.
import { spawn } from 'node:child_process';
import { readFileSync, writeFileSync, existsSync, mkdirSync } from 'node:fs';
import http from 'node:http';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = dirname(fileURLToPath(import.meta.url));
const args = {};
for (let i = 2; i < process.argv.length; i++) {
  const k = process.argv[i].replace(/^--/, '');
  args[k] = process.argv[i + 1] && !process.argv[i + 1].startsWith('--') ? process.argv[++i] : '1';
}
const opt = {
  base: (args.base ?? 'http://127.0.0.1:5220').replace(/\/$/, ''),
  token: args.token,
  out: args.out ?? 'artifacts/large/run',
  hostPid: args['host-pid'] ? Number(args['host-pid']) : null,
  entries: Number(args.entries ?? 100000),
  sections: Number(args.sections ?? 10),
  changes: Number(args.changes ?? 5000),
  versions: Number(args.versions ?? 1500),
  stack: Number(args.stack ?? 300),
  richMb: Number(args['rich-mb'] ?? 25),
  cases: new Set(String(args.cases ?? '1,2,3,4,5,6').split(',').map(Number)),
};
const Q = `${opt.base}/api/query/v1`;
const A = `${opt.base}/api/authoring/v1`;
const AUTH = { authorization: `Bearer ${opt.token}` };
const log = (...m) => console.log(`[${new Date().toISOString().slice(11, 19)}]`, ...m);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
mkdirSync(opt.out, { recursive: true });

// ---------- recording ----------
const requests = []; // { case, name, method, status, ms, bytes, exempt }
const results = []; // { case, measure, value, unit, bar, pass, note }
const typedChecks = []; // { case, name, status, typed, reason, ms }
let currentCase = 'setup';
const r2 = (x) => (x == null ? null : Math.round(x * 100) / 100);
function pct(sorted, q) { return sorted.length ? sorted[Math.min(sorted.length - 1, Math.max(0, Math.ceil(q * sorted.length) - 1))] : null; }
function summarize(times) {
  const t = Float64Array.from(times).sort();
  return { n: t.length, p50: r2(pct(t, 0.5)), p95: r2(pct(t, 0.95)), max: r2(t[t.length - 1] ?? null) };
}
function result(measure, value, { unit = 'ms', bar = null, pass = null, note = '' } = {}) {
  const row = { case: currentCase, measure, value: typeof value === 'number' ? r2(value) : value, unit, bar, pass, note };
  results.push(row);
  console.log(`${pass === null ? '    ' : pass ? '\x1b[32mPASS\x1b[0m' : '\x1b[31mFAIL\x1b[0m'} [${currentCase}] ${measure}: ${row.value}${unit && typeof value === 'number' ? ` ${unit}` : ''}${bar ? ` (bar ${bar})` : ''}${note ? ` — ${note}` : ''}`);
  return row;
}

// ---------- memory ----------
const mem = { peak: 0, byCase: {}, window: 0 };
function rssMb() {
  if (!opt.hostPid) return null;
  try { const m = /VmRSS:\s+(\d+) kB/.exec(readFileSync(`/proc/${opt.hostPid}/status`, 'utf8')); return m ? Number(m[1]) / 1024 : null; } catch { return null; }
}
setInterval(() => {
  const v = rssMb();
  if (v == null) return;
  mem.peak = Math.max(mem.peak, v);
  mem.window = Math.max(mem.window, v);
  mem.byCase[currentCase] = Math.max(mem.byCase[currentCase] ?? 0, v);
}, 200).unref();

// ---------- HTTP ----------
const agent = new http.Agent({ keepAlive: true, maxSockets: 64 });
function send(method, url, { headers = {}, body, timeout = 300_000 } = {}) {
  return new Promise((resolve) => {
    const payload = body === undefined ? undefined : typeof body === 'string' || Buffer.isBuffer(body) ? body : JSON.stringify(body);
    const started = performance.now();
    const req = http.request(url, {
      method, agent,
      headers: { ...(payload !== undefined ? { 'content-type': 'application/json', 'content-length': Buffer.byteLength(payload) } : {}), ...headers },
    }, (res) => {
      const chunks = [];
      res.on('data', (d) => chunks.push(d));
      res.on('end', () => {
        const buf = Buffer.concat(chunks);
        const ms = performance.now() - started;
        let json;
        const ct = res.headers['content-type'] ?? '';
        if (/json/.test(ct) && buf.length < 200_000_000) { try { json = JSON.parse(buf.toString('utf8')); } catch { /* not JSON */ } }
        resolve({ status: res.statusCode, headers: res.headers, bytes: buf.length, json, text: buf.length < 100_000 ? buf.toString('utf8') : `<${buf.length} bytes>`, ms });
      });
      res.on('error', (e) => resolve({ status: 'error', error: e.message, ms: performance.now() - started, headers: {}, bytes: 0, text: '' }));
    });
    req.setTimeout(timeout, () => req.destroy(new Error('timeout')));
    req.on('error', (e) => resolve({ status: 'error', error: e.code ?? e.message, ms: performance.now() - started, headers: {}, bytes: 0, text: e.message }));
    req.end(payload);
  });
}
// A status the caller doesn't expect ends the harness (200 unless it says otherwise). `expect: null` is for a caller that
// checks the answer itself: one that expects a problem (`typed`), or whose row fails on another status.
async function call(name, method, url, { body, headers, expect = 200, exempt = false, auth = true } = {}) {
  mem.window = rssMb() ?? 0;
  const r = await send(method, url, { headers: { ...(auth ? AUTH : {}), ...(headers ?? {}) }, body });
  r.rssPeak = Math.round(Math.max(mem.window, rssMb() ?? 0));
  requests.push({ case: currentCase, name, method, status: r.status, ms: r2(r.ms), bytes: r.bytes, exempt, rssPeak: r.rssPeak });
  if (expect !== null && !(Array.isArray(expect) ? expect : [expect]).includes(r.status)) {
    throw new Error(`${name}: ${method} ${url.slice(0, 200)} → ${r.status} ${r.text.slice(0, 1500)}`);
  }
  return r;
}
const get = (name, url, o = {}) => call(name, 'GET', url, { auth: false, ...o });
async function sample(name, n, urlFn, o = {}) {
  for (let i = 0; i < Math.min(5, n); i++) await get(name + ' (warm-up)', urlFn(i), o);
  const times = [];
  let last;
  for (let i = 0; i < n; i++) {
    last = await get(name, urlFn(i), o);
    times.push(last.ms);
  }
  return { ...summarize(times), bytes: last.bytes, last };
}
async function pool(items, concurrency, fn) {
  let next = 0;
  await Promise.all(Array.from({ length: Math.min(concurrency, items.length) }, async () => {
    while (next < items.length) { const i = next++; await fn(items[i], i); }
  }));
}
function typed(name, r, { reason } = {}) {
  const ct = r.headers?.['content-type'] ?? '';
  const why = r.json?.reason ?? r.json?.errors?.[0]?.reason ?? r.json?.errors?.[0]?.code ?? null;
  const ok = typeof r.status === 'number' && r.status >= 400 && r.status < 500 && /problem\+json/.test(ct) && !!why && (!reason || JSON.stringify(r.json).includes(reason));
  typedChecks.push({ case: currentCase, name, status: r.status, typed: ok, reason: why, contentType: ct, ms: r2(r.ms) });
  result(`${name}: typed problem`, `${r.status} ${why ?? '-'} (${ct.split(';')[0] || 'no content type'}) in ${Math.round(r.ms)} ms`, { unit: '', bar: 'problem+json with a reason', pass: ok });
  return ok;
}
const cs = (r) => r.json?.changeset?.id ?? r.json?.id;
const entryId = (r) => r.json?.entry?.id ?? r.json?.id;

// ---------- psql ----------
function psql(sql, vars = {}) {
  const parts = args.psql.split(' ').filter(Boolean);
  const v = Object.entries(vars).flatMap(([k, val]) => ['-v', `${k}=${val}`]);
  return new Promise((resolve, reject) => {
    const p = spawn(parts[0], [...parts.slice(1), ...v], { stdio: ['pipe', 'pipe', 'pipe'] });
    let out = '', err = '';
    p.stdout.on('data', (d) => (out += d));
    p.stderr.on('data', (d) => (err += d));
    p.on('close', (code) => (code === 0 ? resolve(out.trim()) : reject(new Error(`psql: ${err.slice(0, 2000)}`))));
    p.stdin.end(sql);
  });
}
const sql1 = async (q) => (await psql(`SET search_path = aronia;\n${q}`)).split('\n').pop();

// ---------- helpers over the Authoring API ----------
async function createPage(name, fields, extra = {}) {
  return entryId(await call(name, 'POST', `${A}/entries`, { expect: 201, body: { type: 'landingPage', site: 'main', locale: 'en', fields, ...extra } }));
}
async function publishEntry(name, id) { return call(name, 'POST', `${A}/entries/${id}/publish`, { expect: 200, body: {} }); }
async function walk(name, firstUrl, { headers, maxPages = 10_000, collect = null } = {}) {
  const times = [];
  let url = firstUrl;
  let items = 0;
  let r;
  for (let page = 0; url && page < maxPages; page++) {
    r = await get(name, url, { headers });
    times.push(r.ms);
    items += r.json.items.length;
    if (collect) collect.push(...r.json.items);
    url = r.json.next ? `${firstUrl.replace(/&cursor=[^&]*/, '')}&cursor=${encodeURIComponent(r.json.next)}` : null;
  }
  return { times, items, pages: times.length };
}

// ---------- setup ----------
const state = {};
async function setup() {
  currentCase = 'setup';
  log(`setup: the root page, then ${opt.entries} pages under ${opt.sections} sections in bulk`);
  state.root = await createPage('setup: create', { slug: 'home', heading: 'Home', summary: 'The front page.' });
  await publishEntry('setup: publish', state.root);
  const started = performance.now();
  const out = await psql(readFileSync(join(HERE, 'seed.sql'), 'utf8'), { root: state.root, sections: opt.sections, size: opt.entries });
  state.sections = out.split('\n').map((l) => l.trim()).filter((l) => /^[0-9a-f-]{36}$/.test(l));
  if (state.sections.length !== opt.sections) throw new Error(`seed printed ${state.sections.length} section ids`);
  // seed.sql's sort keys ('b00000010') may end in '0', which FractionalIndex never makes and refuses to place a page
  // next to: extend those with a '1' (the order stays the same), so pages can move among the seeded ones.
  await psql("SET search_path = aronia; UPDATE placements SET sort_key = sort_key || '1' WHERE sort_key LIKE '%0'; UPDATE published_documents SET sort_key = sort_key || '1' WHERE sort_key LIKE '%0';");
  await psql('SET search_path = aronia; ANALYZE;');
  result('bulk seed (SQL)', (performance.now() - started) / 1000, { unit: 's' });
}

// ---------- case 1: a section with many children ----------
async function case1() {
  currentCase = '1 children';
  const S = state.sections[0];
  const n = Math.round(opt.entries / opt.sections);
  log(`case 1: children of a section with ${n} children`);
  const bar = (x) => ({ bar: 'p95 < 100 ms', pass: x < 100 });
  let s = await sample('children: first page (sort=title, 50)', 100, () => `${Q}/entries?site=main&type=landingPage&where[parent]=${S}&sort=title&limit=50&select=heading`);
  result(`children listing, first page sorted by title (${n} children) p95`, s.p95, { ...bar(s.p95), note: `p50 ${s.p50}, max ${s.max}` });
  s = await sample('children: first page (newest, 50)', 100, () => `${Q}/entries?site=main&type=landingPage&where[parent]=${S}&limit=50&select=heading`);
  result('children listing, first page newest first p95', s.p95, { ...bar(s.p95), note: `p50 ${s.p50}, max ${s.max}` });
  let w = await walk('children: deep paging (sort=title, 50)', `${Q}/entries?site=main&type=landingPage&where[parent]=${S}&sort=title&limit=50&select=heading`);
  const deep = summarize(w.times.slice(-Math.min(50, w.times.length)));
  result(`children listing, deep pages sorted by title (pages ${w.pages - deep.n + 1}–${w.pages} of ${w.pages}) p95`, deep.p95, { ...bar(deep.p95), note: `${w.items} items walked; slowest page ${r2(Math.max(...w.times))} ms` });
  w = await walk('children: deep paging (newest, 50)', `${Q}/entries?site=main&type=landingPage&where[parent]=${S}&limit=50&select=heading`);
  const deepNew = summarize(w.times.slice(-Math.min(50, w.times.length)));
  result(`children listing, deep pages newest first (last ${deepNew.n} of ${w.pages}) p95`, deepNew.p95, { ...bar(deepNew.p95), note: `${w.items} items; slowest ${r2(Math.max(...w.times))} ms` });
  // The tree: pages of a depth-first walk (06, trees). Each page is one bounded statement, so its cost follows the
  // page, not the subtree: the bar is 15 ms (loopback, a Release host) for a page of the default 50 or of 500.
  const pageBar = (x) => ({ bar: 'p95 < 15 ms', pass: x < 15 });
  s = await sample('tree: section, depth 1, first page (50)', 50, () => `${Q}/sites/main/tree?root=${S}&depth=1&select=heading`);
  result(`tree from the section, depth 1, first page of 50 (${n} children) p95`, s.p95, { ...pageBar(s.p95), note: `${s.bytes} bytes; p50 ${s.p50}; treeVersion ${s.last.json?.meta?.treeVersion}` });
  s = await sample('tree: section, depth 1, first page (500)', 50, () => `${Q}/sites/main/tree?root=${S}&depth=1&limit=500&select=heading`);
  result('tree from the section, depth 1, first page of 500 p95', s.p95, { ...pageBar(s.p95), note: `${s.bytes} bytes; p50 ${s.p50}` });
  s = await sample('tree: section, depth 1, first page (50, whole documents)', 20, () => `${Q}/sites/main/tree?root=${S}&depth=1`);
  result('tree from the section, depth 1, first page of 50 with whole documents p95', s.p95, { ...pageBar(s.p95), note: `${s.bytes} bytes` });
  const section = [];
  w = await walk('tree: section, depth 1, every page (500)', `${Q}/sites/main/tree?root=${S}&depth=1&limit=500&select=heading`, { collect: section });
  const sectionPages = summarize(w.times);
  result(`tree from the section, depth 1, every page of 500 (${w.items} items over ${w.pages} pages) p95`, sectionPages.p95, { ...pageBar(sectionPages.p95), note: `p50 ${sectionPages.p50}, max ${sectionPages.max}` });
  const expected = (await psql(`SET search_path = aronia; SELECT entry_id FROM placements WHERE parent_id = '${S}' ORDER BY sort_key, entry_id;`)).split('\n').map((l) => l.trim()).filter((l) => /^[0-9a-f-]{36}$/.test(l));
  const walked = section.slice(1).map((i) => i.id);
  result('the section\'s walk lists its children once each, in sort-key order', `${walked.length} of ${expected.length}`, {
    unit: '', pass: section[0]?.id === S && walked.length === expected.length && walked.every((id, i) => expected[i] === id),
  });
  s = await sample('tree: root, depth 1', 50, () => `${Q}/sites/main/tree?depth=1&select=heading`);
  result(`tree from the root, depth 1 (${opt.sections} sections) p95`, s.p95, { ...pageBar(s.p95), note: `p50 ${s.p50}` });
  // The whole site: every page of the walk from the root at limit 500.
  const before = rssMb();
  const whole = [];
  const started = performance.now();
  w = await walk('tree: the whole site, every page (500)', `${Q}/sites/main/tree?limit=500&select=heading`, { collect: whole });
  const seconds = (performance.now() - started) / 1000;
  const wholePages = summarize(w.times);
  result(`the whole site's walk, every page of 500 (${w.items} items over ${w.pages} pages, ${r2(seconds)} s) p95`, wholePages.p95, { ...pageBar(wholePages.p95), note: `p50 ${wholePages.p50}, max ${wholePages.max}; RSS ${Math.round(before)} → peak ${Math.round(mem.byCase[currentCase] ?? 0)} MB` });
  const depthOf = new Map();
  let consistent = whole.length > 0 && whole[0].depth === 0;
  for (const item of whole) {
    if (depthOf.has(item.id)) consistent = false;
    if (item.depth > 0 && depthOf.get(item.sys?.parent) !== item.depth - 1) consistent = false;
    depthOf.set(item.id, item.depth);
  }
  result('the whole site\'s walk holds every page once, each after its parent', `${depthOf.size} of ${opt.entries + opt.sections + 1}`, {
    unit: '', pass: consistent && depthOf.size === opt.entries + opt.sections + 1,
  });
  // The routes listing: a sitemap feed by locale and entry id, one index range per page (finding 19).
  const routes = [];
  w = await walk('routes: every page (limit 500)', `${Q}/sites/main/routes?locale=en&limit=500`, { collect: routes });
  const routePages = summarize(w.times);
  result(`routes listing, every page at limit 500 (${w.items} routes over ${w.pages} pages) p95`, routePages.p95, { ...pageBar(routePages.p95), note: `p50 ${routePages.p50}, max ${routePages.max}` });
  const ids = routes.map((r) => r.id);
  result('the routes listing holds every page once, by entry id', `${new Set(ids).size} of ${opt.entries + opt.sections + 1}`, {
    unit: '', pass: new Set(ids).size === opt.entries + opt.sections + 1 && ids.every((id, i) => i === 0 || ids[i - 1] < id),
  });

  log('case 1: moving a child among the section\'s children, then to another section');
  const kids = [];
  for (let i = 0; i < 3; i++) {
    const id = await createPage('children: create', { slug: `real-${i}`, heading: `A real child ${i}`, summary: 'Made over the Authoring API among bulk-seeded siblings.' }, { parent: S });
    await publishEntry('children: publish', id);
    kids.push(id);
  }
  const sibling = await sql1(`SELECT entry_id FROM placements WHERE parent_id = '${S}' ORDER BY sort_key OFFSET ${Math.floor(n / 2)} LIMIT 1;`);
  // A published page's move in the shared draft is confirmed: the dry run's token goes with the real call (M14-A2).
  const confirmed = async (name, body) => {
    const dry = await call(`${name} (dry run)`, 'POST', `${A}/entries/${kids[0]}/move?dryRun=true`, { expect: 200, body });
    const token = dry.headers?.['aronia-confirm-token'];
    return call(name, 'POST', `${A}/entries/${kids[0]}/move`, { expect: 200, body, headers: token ? { 'Aronia-Confirm-Token': token } : {} });
  };
  let r = await confirmed('children: move among siblings', { parent: S, after: sibling });
  result(`move a child after its ${Math.floor(n / 2)}th sibling (draft)`, r.ms, { bar: '< 1000 ms', pass: r.ms < 1000 });
  r = await publishEntry('children: publish the move', kids[0]);
  result('publish the reorder', r.ms, { bar: '< 1000 ms', pass: r.ms < 1000 });
  const S2 = state.sections[1];
  r = await confirmed('children: move to another section', { parent: S2 });
  result('move a child to another section (draft)', r.ms, { bar: '< 1000 ms', pass: r.ms < 1000 });
  r = await publishEntry('children: publish the move', kids[0]);
  result('publish the move (route /s1/real-0 → /s2/real-0, a redirect)', r.ms, { bar: '< 1000 ms', pass: r.ms < 1000 });
  const moved = await get('children: resolve moved', `${Q}/sites/main/resolve?path=/s2/real-0`);
  const old = await get('children: resolve old path', `${Q}/sites/main/resolve?path=/s1/real-0`);
  result('the moved child resolves at its new path and redirects from the old', `${moved.status} / ${old.json?.kind} → ${old.json?.location}`, { unit: '', pass: moved.status === 200 && old.json?.location === '/s2/real-0' });
}

// ---------- case 2: a changeset of many changes ----------
async function case2() {
  currentCase = '2 changeset';
  const N = opt.changes;
  log(`case 2: a changeset creating ${N} pages, then one editing all of them`);
  const P = await createPage('changeset: parent', { slug: 'bulk', heading: 'Bulk', summary: 'The changeset case\'s pages live here.' }, { parent: state.root });
  await publishEntry('changeset: publish parent', P);
  const c0 = cs(await call('changeset: create', 'POST', `${A}/changesets`, { expect: 201, body: { title: `${N} created pages` } }));
  const ids = new Array(N);
  let t = performance.now();
  await pool([...Array(N).keys()], 8, async (i) => {
    ids[i] = await createPage('changeset: create page in changeset', { slug: `b-${i}`, heading: `Bulk page ${i}`, summary: `Created in a changeset of ${N}.` }, { parent: P, changeset: c0 });
  });
  result(`fill: ${N} creates (8 concurrent)`, (performance.now() - t) / 1000, { unit: 's' });
  state.bulkIds = ids;
  state.bulkParent = P;
  await measureChangeset(c0, `${N} created pages`);
  const total = await get('changeset: count', `${Q}/entries?site=main&type=landingPage&where[parent]=${P}&limit=1&count=exact`);
  result('every created page is published', total.json?.total, { unit: 'pages', pass: total.json?.total === N });

  const c1 = cs(await call('changeset: create', 'POST', `${A}/changesets`, { expect: 201, body: { title: `${N} edits` } }));
  t = performance.now();
  await pool(ids, 8, async (id, i) => {
    await call('changeset: edit in changeset', 'PATCH', `${A}/entries/${id}`, { expect: 200, body: { locale: 'en', changeset: c1, set: { heading: `Bulk page ${i} (edited)`, summary: `Edited in a changeset of ${N}.` } } });
  });
  result(`fill: ${N} edits (8 concurrent)`, (performance.now() - t) / 1000, { unit: 's' });
  await measureChangeset(c1, `${N} edits`);
  const one = await get('changeset: read an edited page', `${Q}/entries/${ids[N - 1]}?site=main`);
  result('the last edit is published', one.json?.fields?.heading, { unit: '', pass: one.json?.fields?.heading === `Bulk page ${N - 1} (edited)` });
}
async function measureChangeset(id, label) {
  const peak0 = rssMb();
  let r = await call('changeset: get', 'GET', `${A}/changesets/${id}`, { expect: 200 });
  result(`${label}: changesets.get`, r.ms, { bar: '< 1000 ms', pass: r.ms < 1000, note: `${r.bytes} bytes` });
  r = await call('changeset: validate', 'POST', `${A}/changesets/${id}/validate`, { expect: 200, body: {}, exempt: true });
  result(`${label}: validate`, r.ms, { note: `valid: ${r.json?.valid ?? JSON.stringify(r.json).slice(0, 80)}` });
  // The diff is paged (finding 11): the first page (50), then every page of 500 to the end, each holding its entries once.
  r = await call('changeset: diff first page', 'GET', `${A}/changesets/${id}/diff`, { expect: 200 });
  const total = r.json?.total;
  result(`${label}: diff, first page (50 of ${total})`, r.ms, { bar: '< 1000 ms', pass: r.ms < 1000, note: `${(r.bytes / 1e3).toFixed(0)} kB, ${r.json?.entries?.length} entries` });
  const seen = new Set();
  const times = [];
  let bytes = 0;
  let cursor = null;
  const hashes = new Set();
  do {
    r = await call('changeset: diff page of 500', 'GET', `${A}/changesets/${id}/diff?limit=500${cursor ? `&cursor=${cursor}` : ''}`, { expect: 200 });
    times.push(r.ms);
    bytes += r.bytes;
    hashes.add(r.json?.contentHash);
    for (const e of r.json?.entries ?? []) seen.add(e.entry);
    cursor = r.json?.next ?? null;
  } while (cursor);
  times.sort((a, b) => a - b);
  const p95 = times[Math.min(times.length - 1, Math.ceil(times.length * 0.95) - 1)];
  result(`${label}: diff, every page of 500 (${times.length} pages) p95`, p95, {
    bar: '< 1000 ms', pass: p95 < 1000 && seen.size === total && hashes.size === 1,
    note: `p50 ${times[Math.floor(times.length / 2)]}, max ${times[times.length - 1]}; ${seen.size} distinct entries of ${total}; ${(bytes / 1e6).toFixed(1)} MB in all; one content hash: ${hashes.size === 1}`,
  });
  r = await call('changeset: publish dry run', 'POST', `${A}/changesets/${id}/publish?dryRun=true`, { expect: 200, body: {}, exempt: true });
  result(`${label}: publish dry run`, r.ms, { note: `${(r.bytes / 1e6).toFixed(2)} MB` });
  const before = rssMb();
  r = await call('changeset: publish', 'POST', `${A}/changesets/${id}/publish`, { expect: 200, body: {}, exempt: true });
  result(`${label}: publish`, r.ms, { note: `RSS ${Math.round(peak0)} → ${Math.round(before)} before, case peak ${Math.round(mem.byCase[currentCase] ?? 0)} MB` });
}

// ---------- case 3: one entry with thousands of versions ----------
async function case3() {
  currentCase = '3 versions';
  const N = opt.versions;
  log(`case 3: ${N} publish cycles of one entry (each: an edit, an edit that autosaves, a saved checkpoint, a publish)`);
  const E = await createPage('versions: create', { slug: 'history', heading: 'History 0', summary: 's0' }, { parent: state.root });
  await publishEntry('versions: publish', E);
  const pubTimes = [];
  const t = performance.now();
  for (let i = 1; i <= N; i++) {
    await call('versions: edit', 'PATCH', `${A}/entries/${E}`, { expect: 200, body: { locale: 'en', set: { summary: `s${i}` } } });
    await sleep(2);
    await call('versions: edit (autosaves)', 'PATCH', `${A}/entries/${E}`, { expect: 200, body: { locale: 'en', set: { heading: `History ${i}` } } });
    await call('versions: checkpoint', 'POST', `${A}/entries/${E}/checkpoints`, { expect: [200, 201], body: { locale: 'en', note: `save ${i}` } });
    pubTimes.push((await publishEntry('versions: publish', E)).ms);
    if (i % 250 === 0) log(`  ${i} cycles`);
  }
  result(`fill: ${N} cycles`, (performance.now() - t) / 1000, { unit: 's' });
  result('publish time, first 50 cycles p95', summarize(pubTimes.slice(0, 50)).p95, { bar: '< 1000 ms', pass: summarize(pubTimes.slice(0, 50)).p95 < 1000 });
  result('publish time, last 50 cycles p95', summarize(pubTimes.slice(-50)).p95, { bar: '< 1000 ms', pass: summarize(pubTimes.slice(-50)).p95 < 1000 });
  const counts = await sql1(`SELECT json_object_agg(kind, n) FROM (SELECT kind, count(*) n FROM versions WHERE entry_id = '${E}' GROUP BY kind) k;`);
  result('versions of the entry', counts, { unit: '' });

  let s = await sample('versions: history, first page', 50, () => `${A}/entries/${E}/versions?limit=20`, { headers: AUTH });
  result('history listing, first page (20) p95', s.p95, { bar: '< 1000 ms', pass: s.p95 < 1000, note: `p50 ${s.p50}` });
  const w = await walk('versions: history, every page', `${A}/entries/${E}/versions?limit=100`, { headers: AUTH });
  const deep = summarize(w.times.slice(-20));
  result(`history listing, deep pages (last 20 of ${w.pages}, 100 each) p95`, deep.p95, { bar: '< 1000 ms', pass: deep.p95 < 1000, note: `${w.items} versions listed; slowest ${r2(Math.max(...w.times))} ms` });
  // The en part's second published version ('History 1'): heading and summary are localized, so they live in that part.
  const oldest = await sql1(`SELECT id FROM versions WHERE entry_id = '${E}' AND locale = 'en' AND kind = 'published' ORDER BY number LIMIT 1 OFFSET 1;`);
  const oldestNumber = await sql1(`SELECT number FROM versions WHERE id = '${oldest}';`);
  s = await sample('versions: getVersion (an old one)', 50, () => `${A}/entries/${E}/versions/${oldest}`, { headers: AUTH });
  result(`read an old version (#${oldestNumber}, entries.getVersion) p95`, s.p95, { bar: '< 1000 ms', pass: s.p95 < 1000 });
  s = await sample('versions: entries.get id@version', 50, () => `${A}/entries/${E}@${oldest}?locale=en`, { headers: AUTH });
  result('read an old version (entries.get id@version) p95', s.p95, { bar: '< 1000 ms', pass: s.p95 < 1000, note: `heading ${s.last.json?.fields?.heading ?? s.last.json?.entry?.fields?.heading}` });
  let r = await call('versions: restore', 'POST', `${A}/entries/${E}/versions/${oldest}/restore`, { expect: 200, body: {} });
  result('restore an old version (into the shared draft)', r.ms, { bar: '< 1000 ms', pass: r.ms < 1000 });
  const draft = (await call('versions: read draft', 'GET', `${A}/entries/${E}?locale=en`, { expect: 200 })).json;
  const f = draft?.fields ?? draft?.entry?.fields ?? {};
  result('the restored draft holds the old version\'s values', `${f.heading} / ${f.summary}`, { unit: '', pass: f.heading === 'History 1' && f.summary === 's1' });

  log('case 3: versions.prune (checkpoints are kept 20 s on this host)');
  const keepSql = `
    SELECT count(*) FROM versions v WHERE v.entry_id = '${E}' AND v.kind = 'checkpoint' AND (
      EXISTS (SELECT 1 FROM versions p WHERE p.entry_id = v.entry_id AND p.kind = 'published' AND v.id = ANY (p.parent_version_ids))
      OR NOT EXISTS (SELECT 1 FROM versions n WHERE n.entry_id = v.entry_id AND n.locale = v.locale AND n.number > v.number)
      OR (EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = v.entry_id AND d.locale = v.locale AND d.changeset_id IS NOT DISTINCT FROM v.changeset_id)
          AND NOT EXISTS (SELECT 1 FROM versions c WHERE c.entry_id = v.entry_id AND c.locale = v.locale AND c.kind = 'checkpoint' AND c.changeset_id IS NOT DISTINCT FROM v.changeset_id AND c.number > v.number)));`;
  await sleep(21_000);
  const expectKept = Number(await sql1(keepSql));
  const before = Number(await sql1(`SELECT count(*) FROM versions WHERE entry_id = '${E}' AND kind = 'checkpoint';`));
  const pubBefore = Number(await sql1(`SELECT count(*) FROM versions WHERE entry_id = '${E}' AND kind = 'published';`));
  r = await call('versions: prune without allowDestructive', 'POST', `${A}/jobs/versions.prune/run`, { expect: null, body: {} });
  typed('versions.prune without allowDestructive', r, { reason: 'destructiveNotAllowed' });
  r = await call('versions: prune', 'POST', `${A}/jobs/versions.prune/run`, { expect: [200, 202], body: { allowDestructive: true } });
  const run = r.json?.id ?? r.json?.run?.id;
  const t0 = performance.now();
  let jr;
  for (let i = 0; i < 600; i++) {
    jr = (await call('versions: prune run', 'GET', `${A}/jobs/runs/${run}`, { expect: 200 })).json;
    if (!['queued', 'running', 'pending'].includes(jr?.state)) break;
    await sleep(250);
  }
  const after = Number(await sql1(`SELECT count(*) FROM versions WHERE entry_id = '${E}' AND kind = 'checkpoint';`));
  const pubAfter = Number(await sql1(`SELECT count(*) FROM versions WHERE entry_id = '${E}' AND kind = 'published';`));
  result('versions.prune run (queue to done, every checkpoint on the host)', (performance.now() - t0) / 1000, { unit: 's', note: `${jr?.state}, result ${JSON.stringify(jr?.result)}${jr?.error ? `, error ${jr.error}` : ''}` });
  result('versions.prune keeps exactly what 03 says (parents of published versions, the newest version, a layer\'s newest checkpoint while it has a draft)',
    `${before} → ${after} checkpoints (expected ${expectKept}); published ${pubBefore} → ${pubAfter}`, { unit: '', pass: after === expectKept && pubAfter === pubBefore && jr?.state === 'succeeded' });
  s = await sample('versions: history after prune', 20, () => `${A}/entries/${E}/versions?limit=20`, { headers: AUTH });
  result('history listing after the prune, first page p95', s.p95, { bar: '< 1000 ms', pass: s.p95 < 1000 });
  state.versioned = E;
}

// ---------- case 4: rich text at the limits ----------
function textDoc(paragraphs, chars) {
  const line = 'Lorem ipsum dolor sit amet, consectetur adipiscing elit. '.repeat(Math.ceil(chars / 57)).slice(0, chars);
  return { type: 'doc', attrs: { schemaVersion: 1 }, content: Array.from({ length: paragraphs }, () => ({ type: 'paragraph', content: [{ type: 'text', text: line }] })) };
}
function nestedDoc(levels) {
  // doc (1) > blockquote … > paragraph > text: a text node at level `levels`.
  let node = { type: 'paragraph', content: [{ type: 'text', text: 'deep' }] };
  for (let i = 0; i < levels - 3; i++) node = { type: 'blockquote', content: [node] };
  return { type: 'doc', attrs: { schemaVersion: 1 }, content: [node] };
}
async function case4() {
  currentCase = '4 rich text';
  log('case 4: rich text at its limits');
  const R = await createPage('richtext: create', { slug: 'rich', heading: 'Rich text at the limits', summary: 'Case 4.' }, { parent: state.root });
  await publishEntry('richtext: publish', R);
  // Each caller checks the status, or that the refusal is a typed problem.
  const patch = (name, body, o = {}) => call(name, 'PATCH', `${A}/entries/${R}${o.dry ? '?dryRun=true' : ''}`, { body: { locale: 'en', set: { body } }, expect: o.expect ?? null, exempt: o.exempt });

  // Nesting: 20 levels deep is the limit (RichTextValidator.MaxDepth).
  let r = await patch('richtext: nested 20 levels', nestedDoc(20));
  result('a document nested 20 levels (the limit) is accepted', `${r.status} in ${Math.round(r.ms)} ms`, { unit: '', pass: r.status === 200 });
  r = await patch('richtext: nested 21 levels', nestedDoc(21));
  typed('a document nested 21 levels', r, { reason: 'fieldInvalid' });
  r = await patch('richtext: nested 5000 levels', nestedDoc(5000));
  typed('a document nested 5 000 levels', r);
  result('… refused in', r.ms, { bar: '< 1000 ms', pass: r.ms < 1000 });

  // The node limit first, while the host is small, so its RSS shows what a refusal costs.
  // Node count: many tiny nodes, over Aronia:RichText:MaxNodes (50 000 by default); a document just at it.
  const tinyDoc = (paragraphs) => ({ type: 'doc', attrs: { schemaVersion: 1 }, content: Array.from({ length: paragraphs }, (_, i) => ({ type: 'paragraph', content: [{ type: 'text', text: `p${i}` }] })) });
  const tiny = tinyDoc(150_000);
  r = await patch('richtext: 300k nodes', tiny, { exempt: true });
  typed(`a document of 300 000 nodes (${(Buffer.byteLength(JSON.stringify(tiny)) / 1e6).toFixed(1)} MB, over the 50 000-node limit)`, r, { reason: 'fieldInvalid' });
  result('… refused in', r.ms, { bar: '< 1000 ms', pass: r.ms < 1000, note: `RSS ${r.rssPeak} MB during the write` });
  r = await patch('richtext: 50 000 nodes', tinyDoc(24_999), { exempt: true });
  result('write a document of 49 999 nodes (just under the limit)', r.ms, { bar: '< 1000 ms', pass: r.status === 200 && r.ms < 1000, note: `status ${r.status}; RSS ${r.rssPeak} MB during the write` });

  // 4 250 characters that would make a 6.7 MB document: refused at the node limit while converting.
  r = await patch('richtext: $markdown 4 250-character table', { $markdown: `${'|a'.repeat(1000)}|\n${'|-'.repeat(1000)}|\n${'|\n'.repeat(124)}` });
  typed('$markdown table of 4 250 characters (1 000 × 124 padded cells)', r, { reason: 'fieldInvalid' });
  result('… refused in', r.ms, { bar: '< 100 ms', pass: r.ms < 100, note: `RSS ${r.rssPeak} MB` });

  // Size: no byte limit of its own (25 MB of 1 000-character paragraphs stays under the node limit); the Authoring API's body is capped by Kestrel (30 000 000 bytes by default).
  for (const mb of [1, 5, opt.richMb]) {
    const paragraphs = Math.round((mb * 1e6) / 1060);
    const doc = textDoc(paragraphs, 1000);
    const bytes = Buffer.byteLength(JSON.stringify({ locale: 'en', set: { body: doc } }));
    const rss0 = rssMb();
    r = await patch(`richtext: ${mb} MB write`, doc, { exempt: true });
    result(`write a ${(bytes / 1e6).toFixed(1)} MB document (${paragraphs} paragraphs)`, r.ms, { note: `status ${r.status}${r.status !== 200 ? ` ${r.text.slice(0, 200)}` : ''}; RSS ${Math.round(rss0)} → ${r.rssPeak} MB during the write`, pass: r.status === 200 ? null : false });
    if (r.status !== 200) continue;
    let g = await call(`richtext: ${mb} MB read draft`, 'GET', `${A}/entries/${R}?locale=en`, { expect: 200, exempt: mb > 5 });
    result(`read the ${mb} MB draft back (Authoring API)`, g.ms, { note: `${(g.bytes / 1e6).toFixed(1)} MB, RSS ${g.rssPeak} MB`, ...(mb <= 5 ? { bar: '< 1000 ms', pass: g.ms < 1000 } : {}) });
    const p = await call(`richtext: ${mb} MB publish`, 'POST', `${A}/entries/${R}/publish`, { expect: 200, body: {}, exempt: true });
    result(`publish the ${mb} MB document`, p.ms, { note: `RSS ${p.rssPeak} MB during the publish` });
    g = await get(`richtext: ${mb} MB resolve`, `${Q}/sites/main/resolve?path=/rich`, { exempt: mb > 5 });
    const same = g.status === 200 && g.json?.entry?.fields?.body?.content?.length === paragraphs;
    result(`resolve the published ${mb} MB page (Query API)`, g.ms, { note: `${(g.bytes / 1e6).toFixed(1)} MB, read back whole: ${same}, RSS ${g.rssPeak} MB`, ...(mb <= 5 ? { bar: '< 1000 ms', pass: g.ms < 1000 && same } : { pass: same ? null : false }) });
  }
  // Just over the request cap: Kestrel refuses the body.
  const over = textDoc(Math.round(31e6 / 1060), 1000);
  r = await patch('richtext: 31 MB write', over, { exempt: true });
  typed(`a ${(Buffer.byteLength(JSON.stringify({ locale: 'en', set: { body: over } })) / 1e6).toFixed(1)} MB body (over Kestrel's 30 MB request limit)`, r);

  // $markdown: 200 000 UTF-16 units at most.
  const para = 'A paragraph of Markdown with **bold** and _emphasis_ and a [link](https://docs.example.org/).\n\n';
  const md = para.repeat(Math.ceil(200_000 / para.length)).slice(0, 200_000);
  r = await patch('richtext: $markdown at the limit', { $markdown: md });
  result('$markdown of 200 000 units (the limit) is accepted', r.ms, { bar: '< 1000 ms', pass: r.status === 200 && r.ms < 1000, note: `status ${r.status}` });
  r = await patch('richtext: $markdown over the limit', { $markdown: md + 'x' });
  typed('$markdown of 200 001 units', r, { reason: 'fieldInvalid' });
  // The conversion's output budget (4 000 000 units) and the node limit (50 000): a table padding empty cells.
  const table = (cols, rows) => `${'|a'.repeat(cols)}|\n${'|-'.repeat(cols)}|\n${'|\n'.repeat(rows)}`;
  r = await patch('richtext: $markdown table bomb', { $markdown: table(10_000, 79_000) });
  typed('$markdown that would convert past the output budget (10 000 columns × 79 000 rows: 790 million cells)', r, { reason: 'fieldInvalid' });
  result('… refused in', r.ms, { bar: '< 1000 ms', pass: r.ms < 1000 });
  // Just under the limit: the largest table of 1 000 columns that converts (a binary search over rows, dry runs).
  let lo = 1, hi = 4000, best = null;
  while (lo <= hi) {
    const mid = (lo + hi) >> 1;
    const t = await patch('richtext: $markdown table probe (dry run)', { $markdown: table(1000, mid) }, { dry: true, exempt: true });
    if (t.status === 200) { best = { rows: mid, ms: t.ms, rss: t.rssPeak }; lo = mid + 1; }
    else if (t.status === 422 && JSON.stringify(t.json ?? {}).includes('fieldInvalid')) hi = mid - 1;
    else throw new Error(`the table probe of 1 000 × ${mid} cells: ${t.status} ${t.text.slice(0, 500)}`);
  }
  if (best) {
    r = await patch('richtext: $markdown table under the budget', { $markdown: table(1000, best.rows) }, { exempt: true });
    result(`$markdown table just under the node limit (1 000 × ${best.rows} cells): dry run / write`, `${Math.round(best.ms)} ms / ${Math.round(r.ms)} ms`, { unit: '', bar: 'no long CPU spike (< 1 s)', pass: r.status === 200 && r.ms < 1000, note: `status ${r.status}; ${table(1000, best.rows).length} characters; RSS ${r.rssPeak} MB` });
    const g = await call('richtext: table read draft', 'GET', `${A}/entries/${R}?locale=en`, { expect: 200, exempt: true });
    result('… read back (Authoring API)', g.ms, { note: `${(g.bytes / 1e6).toFixed(1)} MB` });
    r = await patch('richtext: $markdown table over the budget', { $markdown: table(1000, best.rows + 1) });
    typed(`$markdown table one row over the node limit (1 000 × ${best.rows + 1})`, r, { reason: 'fieldInvalid' });
  } else {
    result('$markdown table just under the node limit', 'no table of 1 000 columns converts', { unit: '', pass: false });
  }
  // Markdown export through the CLI (rich text as Markdown in the plan's text).
  if (args.cli && existsSync(args.cli)) {
    await patch('richtext: markdown body', { $markdown: md }, { expect: 200 });
    await publishEntry('richtext: publish markdown', R);
    const dir = join(opt.out, 'export');
    const cfg = join(opt.out, 'cli-config');
    mkdirSync(cfg, { recursive: true });
    writeFileSync(join(opt.out, 'aronia.json'), JSON.stringify({ environments: { large: { url: opt.base } } }));
    const t = performance.now();
    const res = await new Promise((resolve) => {
      const p = spawn('dotnet', [args.cli, 'export', R, '--env', 'large', '--out', dir, '--json'], { cwd: opt.out, env: { ...process.env, ARONIA_CONFIG_DIR: cfg, ARONIA_AGENT: '0', ARONIA_TOKEN: opt.token } });
      let out = '';
      p.stdout.on('data', (d) => (out += d));
      p.stderr.on('data', (d) => (out += d));
      p.on('close', (code) => resolve({ code, out }));
    });
    const plan = existsSync(join(dir, 'plan.yaml')) ? readFileSync(join(dir, 'plan.yaml'), 'utf8') : '';
    result('CLI export of the 200 000-unit Markdown page', (performance.now() - t) / 1000, { unit: 's', pass: res.code === 0 && plan.length > 0 ? null : false, note: `exit ${res.code}, plan.yaml ${plan.length} chars${res.code ? `: ${res.out.slice(0, 300)}` : ''}` });
  }
}

// ---------- case 5: overlapping preview stacks ----------
async function case5() {
  currentCase = '5 preview stacks';
  const M = opt.stack;
  const span = 2 * M; // pages 0 … 2M-1; changeset k edits [k·M/3, k·M/3 + M)
  log(`case 5: four changesets of ${M} edits each over ${span} pages, stacked`);
  const P = await createPage('stack: parent', { slug: 'stack', heading: 'Stack', summary: 'Case 5.' }, { parent: state.root });
  await publishEntry('stack: publish parent', P);
  const c0 = cs(await call('stack: create', 'POST', `${A}/changesets`, { expect: 201, body: { title: 'Stack pages' } }));
  const ids = new Array(span);
  await pool([...Array(span).keys()], 8, async (i) => {
    ids[i] = await createPage('stack: create page', { slug: `st-${i}`, heading: `Stack page ${i}`, summary: `Base ${i}` }, { parent: P, changeset: c0 });
  });
  await call('stack: publish pages', 'POST', `${A}/changesets/${c0}/publish`, { expect: 200, body: {}, exempt: true });
  const third = Math.floor(M / 3);
  const layers = [
    { title: 'Stack layer 1: headings', from: 0, field: 'heading', value: (i) => `Layer 1 heading ${i}` },
    { title: 'Stack layer 2: summaries', from: third, field: 'summary', value: (i) => `Layer 2 summary ${i}` },
    { title: 'Stack layer 3: bodies', from: 2 * third, field: 'body', value: (i) => ({ $markdown: `Layer 3 body of page **${i}**.` }) },
    { title: 'Stack layer 4: headings again', from: M, field: 'heading', value: (i) => `Layer 4 heading ${i}` },
  ];
  for (const l of layers) {
    l.id = cs(await call('stack: create', 'POST', `${A}/changesets`, { expect: 201, body: { title: l.title } }));
    await pool([...Array(M).keys()].map((k) => l.from + k), 8, async (i) => {
      await call('stack: edit in layer', 'PATCH', `${A}/entries/${ids[i]}`, { expect: 200, body: { locale: 'en', changeset: l.id, set: { [l.field]: l.value(i) } } });
    });
  }
  const inLayer = (l, i) => i >= l.from && i < l.from + M;
  const overlap = ids.filter((_, i) => layers.filter((l) => inLayer(l, i)).length >= 2).length;
  const token = async (lays) => {
    const r = await call('stack: preview token', 'POST', `${A}/preview-tokens`, { expect: [200, 201], body: { site: 'main', changesets: lays.map((l) => l.id), shared: false } });
    return r.json.secret ?? r.json.token;
  };
  const stacks = [
    { name: `4 layers (${overlap} pages in 2+ layers)`, layers, token: await token(layers) },
    { name: '2 layers', layers: layers.slice(0, 2), token: await token(layers.slice(0, 2)) },
  ];
  const rnd = (n) => Math.floor(Math.random() * n);
  const seeded = () => { const n = 1 + rnd(opt.entries); return `/s${(n % opt.sections) + 1}/p${n}`; };
  for (const st of stacks) {
    const h = { authorization: `Bearer ${st.token}` };
    const merged = ids.filter((_, i) => st.layers.filter((l) => inLayer(l, i)).length >= 2);
    let s = await sample(`stack ${st.name}: resolve a merged page`, 100, () => `${Q}/sites/main/resolve?path=/stack/st-${ids.indexOf(merged[rnd(merged.length)])}`, { headers: h });
    const warn = s.last.headers['aronia-overlay'] ?? '';
    result(`stack ${st.name}: resolve a merged page p95`, s.p95, { bar: '< 1000 ms', pass: s.p95 < 1000, note: `p50 ${s.p50}${warn ? `; Aronia-Overlay: ${warn}` : ''}` });
    s = await sample(`stack ${st.name}: resolve a page outside the stack`, 100, () => `${Q}/sites/main/resolve?path=${seeded()}`, { headers: h });
    result(`stack ${st.name}: resolve a page outside the stack p95`, s.p95, { bar: '< 1000 ms', pass: s.p95 < 1000, note: `p50 ${s.p50}` });
    s = await sample(`stack ${st.name}: listing newest 20`, 50, () => `${Q}/entries?site=main&type=landingPage&limit=20&select=heading`, { headers: h });
    result(`stack ${st.name}: listing newest 20 p95`, s.p95, { bar: '< 1000 ms', pass: s.p95 < 1000, note: `p50 ${s.p50}` });
    s = await sample(`stack ${st.name}: listing filtered and sorted`, 50, () => `${Q}/entries?site=main&type=landingPage&where[publishedAt][lte]=${encodeURIComponent(new Date(Date.now() - 3600_000 - rnd(opt.entries) * 1000).toISOString())}&sort=-publishedAt&limit=20&select=heading`, { headers: h });
    result(`stack ${st.name}: listing filtered and sorted p95`, s.p95, { bar: '< 1000 ms', pass: s.p95 < 1000, note: `p50 ${s.p50}` });
    s = await sample(`stack ${st.name}: children of the stack page`, 50, () => `${Q}/entries?site=main&type=landingPage&where[parent]=${P}&sort=title&limit=50&select=heading,summary`, { headers: h });
    result(`stack ${st.name}: children of the edited pages' parent (sort=title) p95`, s.p95, { bar: '< 1000 ms', pass: s.p95 < 1000, note: `p50 ${s.p50}; warnings ${JSON.stringify(s.last.json?.meta?.warnings ?? [])}` });
  }
  // What publishing the layers in order gives: the last layer that sets a field wins (each field is set by layers that
  // don't overlap on it, so publishing them in order merges without conflicts).
  const expected = (lays, i) => {
    let heading = `Stack page ${i}`, summary = `Base ${i}`, body = null;
    for (const l of lays) {
      if (!inLayer(l, i)) continue;
      if (l.field === 'heading') heading = l.value(i);
      if (l.field === 'summary') summary = l.value(i);
      if (l.field === 'body') body = `Layer 3 body of page ${i}.`;
    }
    return { heading, summary, body };
  };
  const view = (doc) => ({ heading: doc?.fields?.heading, summary: doc?.fields?.summary, body: doc?.fields?.body?.content?.length ? JSON.stringify(doc.fields.body).replace(/.*"text":"Layer 3 body of page ".*?"text":"(\d+)".*?"text":"\.".*/s, 'Layer 3 body of page $1.') : null });
  const sampleIdx = [...new Set(Array.from({ length: 80 }, (_, k) => Math.floor((k * span) / 80)))];
  const views = {};
  for (const st of stacks) {
    let mismatch = 0, merged = 0, alone = 0;
    const examples = [];
    views[st.name] = {};
    // Above Aronia:Query:OverlayLimit (200) overlapping entries the rest read as their highest layer has them (06,
    // overlayLimited): the documented trade-off, so a page that reads exactly so is told apart from a mismatch.
    const probe = await get('stack: overlay header', `${Q}/entries/${ids[sampleIdx[0]]}?site=main`, { headers: { authorization: `Bearer ${st.token}` } });
    const limited = probe.headers['aronia-overlay'] ?? '';
    const overlapping = ids.filter((_, i) => st.layers.filter((l) => inLayer(l, i)).length >= 2).length;
    // Only the pages over the limit may be left out, or a stack that merges nothing would pass.
    const leftOut = Number(/left-out=(\d+)/.exec(limited)?.[1] ?? 0);
    const leftOutRight = leftOut === Math.max(0, overlapping - 200);
    for (const i of sampleIdx) {
      const r = await get('stack: view', `${Q}/entries/${ids[i]}?site=main`, { headers: { authorization: `Bearer ${st.token}` } });
      const v = view(r.json);
      views[st.name][i] = v;
      const e = expected(st.layers, i);
      const touching = st.layers.filter((l) => inLayer(l, i));
      if (touching.length >= 2) merged++;
      if (JSON.stringify(v) === JSON.stringify(e)) continue;
      if (limited.includes('limited') && overlapping > 200 && touching.length >= 2 && JSON.stringify(v) === JSON.stringify(expected(touching.slice(-1), i))) alone++;
      else { mismatch++; if (examples.length < 3) examples.push({ i, got: v, want: e }); }
    }
    result(`stack ${st.name}: the stack's view equals the layers merged in order (${sampleIdx.length} sampled pages, ${merged} merged)`, `${mismatch} mismatches`,
      { unit: '', pass: mismatch === 0 && leftOutRight, note: `${leftOutRight ? '' : `${leftOut} pages left out instead of ${Math.max(0, overlapping - 200)}; `}${limited ? `Aronia-Overlay: ${limited} (${overlapping} overlapping, limit 200), ${alone} of the sampled pages as their highest layer has them; ` : ''}${examples.length ? JSON.stringify(examples).slice(0, 400) : ''}` });
  }
  log('case 5: publishing the four layers in order');
  for (const l of layers) {
    const r = await call('stack: publish layer', 'POST', `${A}/changesets/${l.id}/publish`, { expect: null, body: {}, exempt: true });
    result(`publish ${l.title} (${M} changes)`, r.ms, { note: `status ${r.status}${r.status !== 200 ? ` ${r.text.slice(0, 300)}` : ''}`, pass: r.status === 200 ? null : false });
  }
  let mismatch = 0, stackDiffers = 0;
  const examples = [];
  for (const i of sampleIdx) {
    const r = await get('stack: published', `${Q}/entries/${ids[i]}?site=main`);
    const v = view(r.json);
    if (JSON.stringify(v) !== JSON.stringify(expected(layers, i))) { mismatch++; if (examples.length < 3) examples.push({ i, published: v, want: expected(layers, i) }); }
    if (JSON.stringify(v) !== JSON.stringify(views[stacks[0].name][i])) stackDiffers++;
  }
  result('publishing the 4 layers in order gives the layers merged in order (sampled pages)', `${mismatch} mismatches`, { unit: '', pass: mismatch === 0, note: `${stackDiffers} sampled pages differ from what the 4-layer stack showed; ${examples.length ? JSON.stringify(examples).slice(0, 500) : ''}` });
}

// ---------- case 6: big listings and batch ----------
async function case6() {
  currentCase = '6 listings';
  log('case 6: the largest listings, deep cursors and batches');
  let s = await sample('listing: limit 500, select=heading', 30, () => `${Q}/entries?site=main&type=landingPage&limit=500&select=heading`);
  result('listing at the maximum limit (500), select=heading p95', s.p95, { bar: '< 1000 ms', pass: s.p95 < 1000, note: `${(s.bytes / 1e3).toFixed(0)} KB` });
  s = await sample('listing: limit 500, whole documents', 30, () => `${Q}/entries?site=main&type=landingPage&limit=500`);
  result('listing at the maximum limit (500), whole documents p95', s.p95, { bar: '< 1000 ms', pass: s.p95 < 1000, note: `${(s.bytes / 1e3).toFixed(0)} KB` });
  s = await sample('listing: count=exact', 20, () => `${Q}/entries?site=main&type=landingPage&limit=1&count=exact`);
  result(`listing with count=exact over every page (total ${s.last.json?.total}) p95`, s.p95, { bar: '< 1000 ms', pass: s.p95 < 1000 });
  let w = await walk('listing: every page, newest first (500)', `${Q}/entries?site=main&type=landingPage&limit=500&select=heading`);
  result(`cursor paging through every page, newest first (${w.pages} pages of 500, ${w.items} items): the deepest page`, w.times.at(-1), { bar: '< 1000 ms', pass: Math.max(...w.times) < 1000, note: `p95 ${summarize(w.times).p95}, slowest ${r2(Math.max(...w.times))}, total ${r2(w.times.reduce((a, b) => a + b, 0) / 1000)} s` });
  w = await walk('listing: every page, by title (500)', `${Q}/entries?site=main&type=landingPage&limit=500&sort=title&select=heading`);
  result(`cursor paging through every page, sorted by title (${w.pages} pages): the deepest page`, w.times.at(-1), { bar: '< 1000 ms', pass: Math.max(...w.times) < 1000, note: `p95 ${summarize(w.times).p95}, slowest ${r2(Math.max(...w.times))}, total ${r2(w.times.reduce((a, b) => a + b, 0) / 1000)} s` });
  w = await walk('listing: every page, publishedAt filter, 50', `${Q}/entries?site=main&type=landingPage&limit=50&sort=publishedAt&select=heading`, { maxPages: 400 });
  result(`cursor paging ascending by publishedAt, 50 a page (${w.pages} pages)`, w.times.at(-1), { bar: '< 1000 ms', pass: Math.max(...w.times) < 1000, note: `slowest ${r2(Math.max(...w.times))}` });
  const sub = Object.fromEntries(Array.from({ length: 10 }, (_, i) => [`q${i}`, { entries: { site: 'main', type: 'landingPage', limit: 500, sort: i % 2 ? '-publishedAt' : 'title' } }]));
  // A batch answers 200 with each sub-query's result or problem: every listing must be there, and full.
  const full = Math.min(500, opt.entries);
  const whole = (r) => Object.keys(sub).filter((k) => r.json?.[k]?.items?.length === full).length;
  const rss0 = rssMb();
  s = await sample('batch: 10 × 500 whole documents (GET)', 10, () => `${Q}/batch?q=${encodeURIComponent(JSON.stringify(sub))}`);
  result('batch at its maximum (10 listings of 500 whole documents) p95', s.p95, { bar: '< 1000 ms', pass: s.p95 < 1000 && whole(s.last) === 10, note: `${whole(s.last)} of 10 listings whole; ${(s.bytes / 1e6).toFixed(1)} MB; RSS ${Math.round(rss0)} → case peak ${Math.round(mem.byCase[currentCase] ?? 0)} MB` });
  const r = await call('batch: POST', 'POST', `${Q}/batch`, { body: sub, auth: false });
  result('the same batch as a POST', r.ms, { bar: '< 1000 ms', pass: whole(r) === 10 && r.ms < 1000, note: `${whole(r)} of 10 listings whole` });

  // Over each limit: a typed problem.
  typed('limit=501', await get('limit: 501', `${Q}/entries?site=main&type=landingPage&limit=501`, { expect: null }), { reason: 'badInput' });
  typed('a batch of 11 sub-queries', await get('limit: batch 11', `${Q}/batch?q=${encodeURIComponent(JSON.stringify({ ...sub, q10: sub.q0 }))}`, { expect: null }));
  const terms = { or: Array.from({ length: 1001 }, (_, i) => ({ publishedAt: { lte: new Date(Date.now() - i * 1000).toISOString() } })) };
  const wt = await call('limit: where terms', 'POST', `${Q}/batch`, { auth: false, body: { q: { entries: { site: 'main', type: 'landingPage', where: terms } } } });
  // A batch answers 200 with each sub-query's result or problem.
  const sub1 = wt.json?.q ?? {};
  typed('a where of 1 001 terms (a batch sub-query\'s problem)', { status: sub1.status ?? wt.status, headers: { 'content-type': sub1.status ? 'application/problem+json' : wt.headers['content-type'] }, json: sub1, ms: wt.ms }, { reason: 'tooComplex' });
  const big = { q: { entries: { site: 'main', type: 'landingPage', select: 'heading,' + 'x'.repeat(70_000) } } };
  typed('a POST batch over 64 KiB', await call('limit: body size', 'POST', `${Q}/batch`, { expect: null, auth: false, body: big }), { reason: 'tooComplex' });
  typed('tree depth 65', await get('limit: tree depth', `${Q}/sites/main/tree?depth=65`, { expect: null }), { reason: 'badInput' });
  typed('tree limit 501', await get('limit: tree limit', `${Q}/sites/main/tree?limit=501`, { expect: null }), { reason: 'badInput' });
  const treeCursor = (await get('limit: a tree cursor', `${Q}/sites/main/tree?limit=1`)).json.next;
  if (!treeCursor) throw new Error('limit: a tree cursor: the first page of one item has no next');
  typed('a tree cursor of another query', await get('limit: tree cursor', `${Q}/sites/main/tree?depth=2&cursor=${encodeURIComponent(treeCursor)}`, { expect: null }), { reason: 'badCursor' });
  typed('a bad cursor', await get('limit: cursor', `${Q}/entries?site=main&type=landingPage&cursor=not-a-cursor`, { expect: null }));
}

// ---------- report ----------
function report(status) {
  currentCase = 'report';
  const errs = existsSync(args['host-log'] ?? '') ? readFileSync(args['host-log'], 'utf8').split('\n').filter((l) => /^(fail|crit): /.test(l)) : [];
  const slow = requests.filter((r) => !r.exempt && r.ms > 1000);
  const fivexx = requests.filter((r) => typeof r.status === 'number' && r.status >= 500);
  const errors = requests.filter((r) => r.status === 'error');
  result('requests over 1 s (large writes exempt)', slow.length, { unit: 'requests', bar: '0', pass: slow.length === 0, note: slow.slice(0, 8).map((r) => `${r.case}/${r.name} ${r.ms} ms`).join('; ') });
  result('5xx responses', fivexx.length, { unit: 'responses', bar: '0', pass: fivexx.length === 0, note: fivexx.slice(0, 5).map((r) => `${r.case}/${r.name} ${r.status}`).join('; ') });
  result('connection errors', errors.length, { unit: '', bar: '0', pass: errors.length === 0 });
  result('host log errors (fail/crit)', errs.length, { unit: 'lines', bar: '0', pass: errs.length === 0, note: errs.slice(0, 5).join(' || ').slice(0, 600) });
  result('every limit answered with a typed problem', `${typedChecks.filter((t) => t.typed).length}/${typedChecks.length}`, { unit: '', pass: typedChecks.every((t) => t.typed) });
  result('host RSS peak', mem.peak, { unit: 'MB', note: Object.entries(mem.byCase).map(([k, v]) => `${k} ${Math.round(v)}`).join(', ') });
  writeFileSync(join(opt.out, 'results.json'), JSON.stringify({ opt: { ...opt, token: undefined, cases: [...opt.cases] }, results, typedChecks, memory: mem, requests }, null, 1));
  const md = ['# Large content', '', `${opt.entries} pages, ${opt.sections} sections; ${new Date().toISOString()}`, '', '| case | measure | value | bar | result | note |', '|---|---|---|---|---|---|'];
  for (const r of results) md.push(`| ${r.case} | ${r.measure} | ${r.value}${typeof r.value === 'number' && r.unit ? ` ${r.unit}` : ''} | ${r.bar ?? ''} | ${r.pass === null ? '' : r.pass ? 'PASS' : '**FAIL**'} | ${String(r.note ?? '').replace(/\|/g, '\\|').slice(0, 400)} |`);
  md.push('', `Harness status: ${status}`);
  writeFileSync(join(opt.out, 'summary.md'), md.join('\n') + '\n');
  const failedRows = results.filter((r) => r.pass === false);
  console.log(`\n${results.filter((r) => r.pass !== null).length} bars, ${failedRows.length} failed${failedRows.length ? `: ${failedRows.map((r) => `[${r.case}] ${r.measure}`).join('; ')}` : ''}`);
  return failedRows.length ? 1 : 0;
}

let status = 'ok';
try {
  await setup();
  if (opt.cases.has(1)) await case1();
  if (opt.cases.has(2)) await case2();
  if (opt.cases.has(3)) await case3();
  if (opt.cases.has(4)) await case4();
  if (opt.cases.has(5)) await case5();
  if (opt.cases.has(6)) await case6();
} catch (e) {
  status = `failed in ${currentCase}: ${e.stack ?? e}`;
  console.error(`\x1b[31m${status}\x1b[0m`);
}
const code = report(status);
process.exit(status === 'ok' ? code : 2);
