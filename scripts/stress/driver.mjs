#!/usr/bin/env node
// The stress harness's load driver (scripts/stress/stress.sh starts it; see that script for how to run a load or a soak).
// Dependency-free Node: node:http, worker_threads and child_process.
//
//   1. Starts a webhook receiver (the host is configured with an events webhook to it, so the dispatcher has work).
//   2. Setup over the Authoring API: the site root, writer pages and publish pages created in one changeset and
//      published, and the GraphQL documents registered (trusted documents: the host may run outside development).
//   3. Seeds the read model in bulk (seed.sql through --psql), has the indexer rebuild the search documents, ANALYZE.
//   4. Runs an open-model mixed read load at --rate requests/s (Poisson arrivals: latency is measured per request from
//      its send on loopback; the scheduler's lateness is reported to show the client kept up), --writers shared-draft
//      writers, and a changeset of --publish-size edits published every --publish-every seconds.
//   5. Samples the host (RSS from /proc, dotnet-counters' CSV when given), Postgres (connections, lock waits, sizes,
//      consumer lag, webhook deliveries, job runs) and the receiver every --sample-every seconds into timeline.jsonl.
//   6. After the load stops, keeps sampling until the search indexer and webhooks catch up (or --catchup-max), then
//      writes results.json and summary.md and checks the bars (PASS/FAIL).
//
// Exit code: 0 when every bar passes, 1 when one fails, 2 when the harness itself failed.
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { appendFileSync, existsSync, readFileSync, writeFileSync } from 'node:fs';
import http, { createServer } from 'node:http';
import { monitorEventLoopDelay } from 'node:perf_hooks';
import { Worker, isMainThread, parentPort, workerData } from 'node:worker_threads';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = dirname(fileURLToPath(import.meta.url));

// ---------- options ----------
function parseArgs(argv) {
  const out = {};
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (!a.startsWith('--')) throw new Error(`unexpected argument ${a}`);
    const [k, v] = a.includes('=') ? a.slice(2).split(/=(.*)/s) : [a.slice(2), argv[++i]];
    out[k] = v;
  }
  return out;
}
function seconds(text) {
  const m = /^(\d+(?:\.\d+)?)(ms|s|m|h)?$/.exec(String(text));
  if (!m) throw new Error(`not a duration: ${text}`);
  return Number(m[1]) * { ms: 0.001, s: 1, m: 60, h: 3600 }[m[2] ?? 's'];
}
const args = parseArgs(process.argv.slice(2));
const mode = args.mode ?? 'load';
const soak = mode === 'soak';
const opt = {
  base: (args.base ?? 'http://127.0.0.1:5200').replace(/\/$/, ''),
  token: args.token ?? process.env.STRESS_TOKEN,
  out: args.out ?? 'artifacts/stress/run',
  psql: args.psql,
  hostPid: args['host-pid'] ? Number(args['host-pid']) : null,
  hostLog: args['host-log'],
  counters: args.counters,
  entries: Number(args.entries ?? (soak ? 10000 : 100000)),
  sections: Number(args.sections ?? 100),
  rate: Number(args.rate ?? (soak ? 50 : 200)),
  duration: seconds(args.duration ?? (soak ? '30m' : '10m')),
  warmup: seconds(args.warmup ?? '15s'),
  writers: Number(args.writers ?? (soak ? 10 : 15)),
  writerInterval: seconds(args['writer-interval'] ?? (soak ? '2s' : '500ms')),
  writerPublishEvery: Number(args['writer-publish-every'] ?? 10),
  writerPages: Number(args['writer-pages'] ?? 200),
  publishEvery: seconds(args['publish-every'] ?? (soak ? '120s' : '60s')),
  publishSize: Number(args['publish-size'] ?? 500),
  publishConcurrency: Number(args['publish-concurrency'] ?? 8),
  sampleEvery: seconds(args['sample-every'] ?? '10s'),
  catchupMax: seconds(args['catchup-max'] ?? '180s'),
  receiverPort: Number(args['receiver-port'] ?? 5201),
  timeout: seconds(args.timeout ?? '10s'),
  skipSetup: args['skip-setup'] === '1',
  baselineSamples: Number(args['baseline-samples'] ?? 300),
  probeGap: seconds(args['probe-gap'] ?? '20ms'),
};
if (!opt.token && !args.rescore) throw new Error('--token (or STRESS_TOKEN) is required');
const Q = `${opt.base}/api/query/v1`;
const A = `${opt.base}/api/authoring/v1`;
const AUTH = { authorization: `Bearer ${opt.token}` };
const log = (...m) => console.log(`[${new Date().toISOString().slice(11, 19)}]`, ...m);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

// v1's single-client numbers (docs/perf/v1.md, Read latency, p95 ms): listings must stay within 2x under load
// (or the baseline plus LISTING_FLOOR_MS, whichever is larger).
const V1 = { 'listing: newest 20': 1.17, 'listing: filtered and sorted': 1.65, 'listing: children of a section': 17.2 };
// The absolute floor under the 2x listing bar: a limit is never tighter than the baseline plus this.
const LISTING_FLOOR_MS = 2;

// ---------- recording ----------
const stats = new Map(); // scenario -> { times: [], window: [], statuses: {}, samples: [], timeouts, errors }
function rec(name) {
  let s = stats.get(name);
  if (!s) stats.set(name, (s = { times: [], window: [], statuses: {}, samples: [], timeouts: 0, errors: 0 }));
  return s;
}
let recording = false;
const warmup5xx = [];
let writes = 0; // successful writes (draft edits, entry publishes, changeset edits and publishes), for table growth per write
function record(name, ms, status, body) {
  if (!recording) {
    if (typeof status === 'number' && status >= 500 && warmup5xx.length < 20) warmup5xx.push({ name, status, at: new Date().toISOString(), body: String(body ?? '').slice(0, 2000) });
    return;
  }
  if (typeof status === 'number' && status < 300 && /^(write|publish):/.test(name)) writes++;
  const s = rec(name);
  s.times.push(ms);
  s.window.push(ms);
  s.statuses[status] = (s.statuses[status] ?? 0) + 1;
  const keep = typeof status === 'number' && (status >= 500 || (status >= 400 && s.samples.filter((x) => x.status === status).length < 3));
  if (keep && s.samples.length < 20) s.samples.push({ status, at: new Date().toISOString(), body: String(body ?? '').slice(0, 2000) });
}
function pct(sorted, q) {
  if (!sorted.length) return null;
  return sorted[Math.min(sorted.length - 1, Math.max(0, Math.ceil(q * sorted.length) - 1))];
}
function summarize(times) {
  const t = Float64Array.from(times).sort();
  const r = (x) => (x == null ? null : Math.round(x * 100) / 100);
  return { count: t.length, p50: r(pct(t, 0.5)), p95: r(pct(t, 0.95)), p99: r(pct(t, 0.99)), max: r(t[t.length - 1] ?? null), mean: r(t.length ? t.reduce((a, b) => a + b, 0) / t.length : null) };
}

// node:http with a keep-alive agent, not fetch: Node's fetch (undici) took about 500 ms (and multiples) per request on
// this host whenever requests had small gaps between them, which node:http and curl don't (measured while building
// the harness), and added a few milliseconds even without gaps.
const agent = new http.Agent({ keepAlive: true, keepAliveMsecs: 10_000, maxSockets: Infinity, maxFreeSockets: 256 });
function send(method, url, headers, payload) {
  return new Promise((resolve, reject) => {
    const req = http.request(url, { method, agent, headers: { ...headers, ...(payload !== undefined ? { 'content-type': 'application/json', 'content-length': Buffer.byteLength(payload) } : {}) } }, (res) => {
      const chunks = [];
      res.on('data', (d) => chunks.push(d));
      res.on('end', () => resolve({ status: res.statusCode, text: Buffer.concat(chunks).toString('utf8') }));
      res.on('error', reject);
    });
    req.setTimeout(opt.timeout * 1000, () => { const e = new Error('timeout'); e.name = 'TimeoutError'; req.destroy(e); });
    req.on('error', reject);
    req.end(payload);
  });
}

async function call(name, method, url, { body, headers, expect } = {}) {
  const started = performance.now();
  let status = 'error';
  let text = '';
  try {
    ({ status, text } = await send(method, url, headers ?? {}, body !== undefined ? JSON.stringify(body) : undefined));
  } catch (e) {
    status = e?.name === 'TimeoutError' ? 'timeout' : 'error';
    text = String(e?.message ?? e);
  }
  const ms = performance.now() - started;
  if (name) {
    record(name, ms, status, text);
    if (recording && status === 'timeout') rec(name).timeouts++;
    if (recording && status === 'error') rec(name).errors++;
  }
  if (expect && status !== expect && !(expect === 2 && status >= 200 && status < 300)) {
    const err = new Error(`${method} ${url}: ${status} ${text.slice(0, 1000)}`);
    err.status = status;
    throw err;
  }
  return { status, text, ms, json: () => JSON.parse(text) };
}

async function pool(items, concurrency, fn) {
  let next = 0;
  await Promise.all(Array.from({ length: Math.min(concurrency, items.length) }, async () => {
    while (next < items.length) {
      const i = next++;
      await fn(items[i], i);
    }
  }));
}

// ---------- psql ----------
function psql(sql, vars = {}) {
  if (!opt.psql) return Promise.reject(new Error('--psql is not set'));
  const parts = opt.psql.split(' ').filter(Boolean);
  const v = Object.entries(vars).flatMap(([k, val]) => ['-v', `${k}=${val}`]);
  return new Promise((resolve, reject) => {
    const p = spawn(parts[0], [...parts.slice(1), ...v], { stdio: ['pipe', 'pipe', 'pipe'] });
    let out = '';
    let err = '';
    p.stdout.on('data', (d) => (out += d));
    p.stderr.on('data', (d) => (err += d));
    p.on('error', reject);
    p.on('close', (code) => (code === 0 ? resolve(out) : reject(new Error(`psql exited ${code}: ${err.slice(0, 2000)}`))));
    p.stdin.end(sql);
  });
}

// ---------- webhook receiver ----------
const receiver = { count: 0, bytes: 0, window: [], delays: [], firstAt: null, lastAt: null };
function startReceiver() {
  return new Promise((resolve) => {
    const server = createServer((req, res) => {
      let body = '';
      req.on('data', (d) => (body += d));
      req.on('end', () => {
        receiver.count++;
        receiver.bytes += body.length;
        receiver.lastAt = Date.now();
        receiver.firstAt ??= receiver.lastAt;
        try {
          const j = JSON.parse(body);
          const at = j?.timestamp ?? j?.data?.at;
          if (at) {
            const d = (Date.now() - Date.parse(at)) / 1000;
            receiver.window.push(d);
            if (recording) receiver.delays.push(d);
          }
        } catch { /* not JSON: counted only */ }
        res.writeHead(204).end();
      });
    });
    server.keepAliveTimeout = 30_000;
    server.listen(opt.receiverPort, '127.0.0.1', () => resolve(server));
  });
}

// ---------- setup ----------
const STATE = join(opt.out, 'state.json');
const DOCS = {
  page: 'query StressPage($path: String!) { resolve(site: "main", path: $path) { __typename ... on EntryRoute { entry { id ... on LandingPage { heading summary } } } } }',
  listing: 'query StressListing { landingPages(site: "main", first: 20, sort: [publishedAt_DESC]) { nodes { id heading } } }',
};
const docId = (text) => createHash('sha256').update(text, 'utf8').digest('hex');

async function setup() {
  if (opt.skipSetup && existsSync(STATE)) return JSON.parse(readFileSync(STATE, 'utf8'));
  log('setup: the site root, writer and publish pages (one changeset), GraphQL documents');
  const create = (fields, extra = {}) => call(null, 'POST', `${A}/entries`, { headers: AUTH, expect: 201, body: { type: 'landingPage', site: 'main', locale: 'en', fields, ...extra } });
  const root = (await create({ slug: 'home', heading: 'Home', summary: 'The front page.' })).json().entry.id;
  await call(null, 'POST', `${A}/entries/${root}/publish`, { headers: AUTH, expect: 200, body: {} });
  const cs = (await call(null, 'POST', `${A}/changesets`, { headers: AUTH, expect: 201, body: { title: 'Stress setup' } })).json();
  const changeset = cs.changeset?.id ?? cs.id;
  const specs = [
    ...Array.from({ length: opt.writerPages }, (_, i) => ({ kind: 'writer', slug: `w-${i}`, heading: `Writer page ${i}` })),
    ...Array.from({ length: opt.publishSize }, (_, i) => ({ kind: 'publish', slug: `c-${i}`, heading: `Changeset page ${i}` })),
  ];
  const ids = new Array(specs.length);
  await pool(specs, 8, async (s, i) => {
    ids[i] = (await create({ slug: s.slug, heading: s.heading, summary: `Made for the stress run (${s.kind}).` }, { parent: root, changeset })).json().entry.id;
  });
  const started = performance.now();
  await call(null, 'POST', `${A}/changesets/${changeset}/publish`, { headers: AUTH, expect: 200, body: {} });
  const setupPublishMs = performance.now() - started;
  log(`setup: published ${specs.length} created pages in one changeset in ${setupPublishMs.toFixed(0)} ms`);
  await call(null, 'POST', `${A}/graphql/documents`, { headers: AUTH, expect: 2, body: { documents: Object.values(DOCS) } });

  log(`seed: ${opt.entries} pages under ${opt.sections} sections, in bulk`);
  const seedStarted = performance.now();
  const out = await psql(readFileSync(join(HERE, 'seed.sql'), 'utf8'), { root, sections: opt.sections, size: opt.entries });
  const sections = out.split('\n').map((l) => l.trim()).filter((l) => /^[0-9a-f-]{36}$/.test(l));
  if (sections.length !== opt.sections) throw new Error(`seed printed ${sections.length} section ids:\n${out.slice(0, 2000)}`);
  // The indexer rebuilds every search document when the text-search fingerprint differs (RebuildSearchIfConfigurationChangedAsync).
  await psql("SET search_path = aronia; DELETE FROM system_keys WHERE name = 'search.fts'; ANALYZE;");
  const expected = opt.entries + opt.sections + specs.length + 1;
  for (let i = 0; ; i++) {
    const n = Number((await psql('SET search_path = aronia; SELECT count(*) FROM search_documents;')).trim().split('\n').pop());
    if (n >= expected) break;
    if (i > 600) throw new Error(`the search indexer has ${n} of ${expected} documents after 10 minutes (does the host run the worker role?)`);
    await sleep(1000);
  }
  await psql('SET search_path = aronia; ANALYZE;');
  const seedSeconds = (performance.now() - seedStarted) / 1000;
  log(`seed: done in ${seedSeconds.toFixed(1)} s (search documents included)`);
  const state = {
    root, sections, seedSeconds, setupPublishMs,
    writerPages: ids.slice(0, opt.writerPages), publishPages: ids.slice(opt.writerPages),
    docs: Object.fromEntries(Object.entries(DOCS).map(([k, v]) => [k, docId(v)])),
  };
  writeFileSync(STATE, JSON.stringify(state, null, 1));
  return state;
}

// ---------- the read mix ----------
function readMix(state) {
  const rnd = (n) => Math.floor(Math.random() * n);
  // Page n sits under section (n % sections) + 1 (seed.sql).
  const page = () => { const n = 1 + rnd(opt.entries); return `/s${(n % opt.sections) + 1}/p${n}`; };
  const t0 = Date.now();
  const batchQ = (path) => encodeURIComponent(JSON.stringify({
    latest: { entries: { limit: 10, select: 'heading', site: 'main', sort: '-publishedAt', type: 'landingPage' } },
    page: { resolve: { path, site: 'main' } },
  }));
  return [
    { name: 'resolve', weight: 45, url: () => `${Q}/sites/main/resolve?path=${encodeURIComponent(page())}` },
    { name: 'listing: newest 20', weight: 8, url: () => `${Q}/entries?site=main&type=landingPage&limit=20&select=heading` },
    // The sample model has no [Filterable] landing page field, so this filters and sorts on publishedAt (a system field).
    { name: 'listing: filtered and sorted', weight: 8, url: () => `${Q}/entries?site=main&type=landingPage&where[publishedAt][lte]=${encodeURIComponent(new Date(t0 - 3600_000 - rnd(opt.entries) * 1000).toISOString())}&sort=-publishedAt&limit=20&select=heading` },
    { name: 'listing: children of a section', weight: 6, url: () => `${Q}/entries?site=main&type=landingPage&where[parent]=${state.sections[rnd(state.sections.length)]}&sort=title&limit=20&select=heading` },
    { name: 'batch: resolve + listing', weight: 10, url: () => `${Q}/batch?q=${batchQ(page())}` },
    { name: 'search', weight: 8, url: () => `${Q}/search?site=main&q=${encodeURIComponent(`page ${1 + rnd(opt.entries)}`)}&limit=10&select=heading` },
    { name: 'graphql: resolve', weight: 10, url: () => `${Q}/graphql?id=${state.docs.page}&variables=${encodeURIComponent(JSON.stringify({ path: page() }))}` },
    { name: 'graphql: listing', weight: 5, url: () => `${Q}/graphql?id=${state.docs.listing}` },
    // Navigation: a section expanded on click (the section and its first 50 children), and a sitemap feed's first page.
    { name: 'tree: a section, depth 1', weight: 4, url: () => `${Q}/sites/main/tree?root=${state.sections[rnd(state.sections.length)]}&depth=1&select=heading` },
    { name: 'routes: a page of 500', weight: 2, url: () => `${Q}/sites/main/routes?locale=en&limit=500` },
  ];
}

// ---------- the single client ----------
// One request at a time, from a worker thread with an event loop of its own (the load's responses and the webhook
// receiver keep the main thread busy, which adds client time to the open load's numbers): first unloaded (the
// baseline), then throughout the load (the probe), round-robin over the read scenarios with --probe-gap between
// requests. The listing bars compare the two: same machine, transport and client.
function singleClient(state, task) {
  return new Worker(fileURLToPath(import.meta.url), { argv: process.argv.slice(2), workerData: { state, task } });
}
async function probeMain() {
  const mix = readMix(workerData.state);
  if (workerData.task === 'baseline') {
    const out = {};
    for (const s of mix) {
      for (let i = 0; i < 30; i++) await call(null, 'GET', s.url());
      const times = [];
      for (let i = 0; i < opt.baselineSamples; i++) times.push((await call(null, 'GET', s.url())).ms);
      out[s.name] = summarize(times);
    }
    parentPort.postMessage(out);
    return;
  }
  let stop = false;
  parentPort.on('message', () => { stop = true; });
  const times = Object.fromEntries(mix.map((s) => [s.name, []]));
  for (let i = 0; !stop; i++) {
    const s = mix[i % mix.length];
    const r = await call(null, 'GET', s.url());
    if (r.status === 200) times[s.name].push(r.ms);
    await sleep(opt.probeGap * 1000);
  }
  parentPort.postMessage(Object.fromEntries(Object.entries(times).map(([k, v]) => [k, summarize(v)])));
  parentPort.close();
}
const fromWorker = (worker) => new Promise((resolve, reject) => { worker.once('message', resolve); worker.once('error', reject); });

// ---------- load ----------
const lateness = [];
let inFlight = 0;
let dropped = 0;
async function openLoad(mix, untilMs) {
  const total = mix.reduce((a, s) => a + s.weight, 0);
  const pick = () => { let r = Math.random() * total; for (const s of mix) { if ((r -= s.weight) < 0) return s; } return mix[0]; };
  let due = performance.now();
  while (Date.now() < untilMs && !stopping) {
    due += -Math.log(1 - Math.random()) * (1000 / opt.rate);
    const wait = due - performance.now();
    if (wait > 1) await sleep(wait);
    if (recording) lateness.push(Math.max(0, performance.now() - due));
    if (inFlight > 2000) { dropped++; continue; }
    const s = pick();
    inFlight++;
    call(s.name, 'GET', s.url()).finally(() => inFlight--);
  }
}

async function writer(w, state, untilMs) {
  let n = 0;
  while (Date.now() < untilMs && !stopping) {
    await sleep(-Math.log(1 - Math.random()) * opt.writerInterval * 1000);
    const id = state.writerPages[Math.floor(Math.random() * state.writerPages.length)];
    n++;
    await call('write: shared draft edit', 'PATCH', `${A}/entries/${id}`, { headers: AUTH, body: { locale: 'en', set: { summary: `Edit ${n} by writer ${w} at ${new Date().toISOString()}` } } });
    if (opt.writerPublishEvery > 0 && n % opt.writerPublishEvery === 0) {
      await call('write: publish the entry', 'POST', `${A}/entries/${id}/publish`, { headers: AUTH, body: {} });
    }
  }
}

const publishes = [];
async function publisher(state, untilMs) {
  let run = 0;
  let next = Date.now() + Math.min(20_000, opt.publishEvery * 500);
  while (!stopping) {
    while (Date.now() < next && Date.now() < untilMs && !stopping) await sleep(250);
    if (Date.now() >= untilMs || stopping) return;
    next = Date.now() + opt.publishEvery * 1000;
    run++;
    const entry = { run, at: new Date().toISOString(), size: opt.publishSize };
    try {
      const cycle = performance.now();
      const cs = (await call(null, 'POST', `${A}/changesets`, { headers: AUTH, expect: 201, body: { title: `Stress publish ${run}` } })).json();
      const id = cs.changeset?.id ?? cs.id;
      let failedEdits = 0;
      await pool(state.publishPages.slice(0, opt.publishSize), opt.publishConcurrency, async (page, i) => {
        const r = await call('publish: changeset edit', 'PATCH', `${A}/entries/${page}`, { headers: AUTH, body: { locale: 'en', changeset: id, set: { heading: `Changeset page ${i} (run ${run})`, summary: `Published in run ${run}` } } });
        if (r.status !== 200) failedEdits++;
      });
      entry.editSeconds = Math.round((performance.now() - cycle) / 10) / 100;
      entry.failedEdits = failedEdits;
      const r = await call('publish: changeset publish', 'POST', `${A}/changesets/${id}/publish`, { headers: AUTH, body: {} });
      entry.status = r.status;
      entry.ms = Math.round(r.ms);
      if (r.status !== 200) entry.body = r.text.slice(0, 2000);
    } catch (e) {
      entry.status = e.status ?? 'error';
      entry.body = String(e.message).slice(0, 2000);
    }
    publishes.push(entry);
    log(`publish ${run}: ${entry.status} in ${entry.ms ?? '?'} ms (${opt.publishSize} edits written in ${entry.editSeconds ?? '?'} s${entry.failedEdits ? `, ${entry.failedEdits} failed` : ''})`);
  }
}

// ---------- sampling ----------
const SAMPLE_SQL = `
SET search_path = aronia;
SELECT json_build_object(
  'connections', (SELECT coalesce(json_object_agg(coalesce(state, 'none'), n), '{}') FROM (SELECT state, count(*) n FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() GROUP BY state) s),
  'lockWaits', (SELECT count(*) FROM pg_locks WHERE NOT granted),
  'lockWaitingBackends', (SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock'),
  'longestTransactionSeconds', (SELECT coalesce(round(max(extract(epoch FROM now() - xact_start))::numeric, 2), 0) FROM pg_stat_activity WHERE datname = current_database() AND state <> 'idle' AND pid <> pg_backend_pid()),
  'consumers', (SELECT coalesce(json_object_agg(c.name, json_build_object(
        'pending', (SELECT count(*) FROM (SELECT 1 FROM events e WHERE (e.tx_id, e.position) > (c.tx_id, c.position) LIMIT 100000) p),
        'lagSeconds', coalesce((SELECT round(extract(epoch FROM now() - min(e.at))::numeric, 2) FROM (SELECT e.at FROM events e WHERE (e.tx_id, e.position) > (c.tx_id, c.position) ORDER BY e.tx_id, e.position LIMIT 1) e), 0))), '{}')
      FROM consumers c),
  'deliveries', (SELECT coalesce(json_object_agg(state, n), '{}') FROM (SELECT state, count(*) n FROM webhook_deliveries GROUP BY state) d),
  'deliveryLagSeconds', (SELECT coalesce(round(extract(epoch FROM now() - min(created_at))::numeric, 2), 0) FROM webhook_deliveries WHERE state IN ('pending', 'sending') AND attempts = 0),
  'deliveriesRetrying', (SELECT count(*) FROM webhook_deliveries WHERE state IN ('pending', 'sending') AND attempts > 0),
  'maxConnections', current_setting('max_connections')::int,
  'webhooks', (SELECT coalesce(json_agg(json_build_object('name', name, 'enabled', enabled, 'failures', failures)), '[]') FROM webhooks),
  'events', (SELECT coalesce(max(position), 0) FROM events),
  'dbBytes', pg_database_size(current_database()),
  'tables', (SELECT json_object_agg(relname, json_build_object('bytes', bytes, 'rows', rows, 'dead', dead)) FROM (
      SELECT c.relname, pg_total_relation_size(c.oid) bytes, s.n_live_tup rows, s.n_dead_tup dead
      FROM pg_class c JOIN pg_stat_user_tables s ON s.relid = c.oid
      WHERE c.relnamespace = 'aronia'::regnamespace AND c.relkind = 'r' ORDER BY pg_total_relation_size(c.oid) DESC LIMIT 20) t),
  'jobs', (SELECT coalesce(json_object_agg(job, json_build_object('succeeded', ok, 'failed', failed, 'last', last)), '{}') FROM (
      SELECT job, count(*) FILTER (WHERE state = 'succeeded') ok, count(*) FILTER (WHERE state = 'failed') failed, max(finished_at) last FROM job_runs GROUP BY job) j),
  'db', (SELECT json_build_object('commits', xact_commit, 'rollbacks', xact_rollback, 'deadlocks', deadlocks, 'tempBytes', temp_bytes, 'conflicts', conflicts) FROM pg_stat_database WHERE datname = current_database())
);`;

function procStatus(pid) {
  try {
    const text = readFileSync(`/proc/${pid}/status`, 'utf8');
    const kb = (k) => Number(new RegExp(`^${k}:\\s+(\\d+)`, 'm').exec(text)?.[1] ?? NaN);
    return { rssMb: Math.round(kb('VmRSS') / 1024), hwmMb: Math.round(kb('VmHWM') / 1024), threads: kb('Threads') };
  } catch { return null; }
}

// dotnet-counters' CSV (Timestamp,Provider,Counter Name,Counter Type,Mean/Increment): the last value of each counter.
let countersOffset = 0;
let serverWindow = {};
const counterValues = {};
function readCounters() {
  if (!opt.counters || !existsSync(opt.counters)) return null;
  const text = readFileSync(opt.counters, 'utf8');
  serverWindow = {};
  for (const line of text.slice(countersOffset).split('\n')) {
    const cols = line.split(',');
    if (cols.length < 5 || cols[0] === 'Timestamp') continue;
    const name = cols.slice(2, cols.length - 2).join(',');
    const value = Number(cols[cols.length - 1]);
    // ASP.NET Core's request duration histogram (Microsoft.AspNetCore.Hosting): server time per route, per window.
    const m = /^http\.server\.request\.duration \(s\)\[(.*)\]$/.exec(name);
    if (m) {
      const tags = Object.fromEntries(m[1].split(';').map((kv) => kv.split('=')));
      const key = `${tags['http.request.method']} ${tags['http.route'] ?? '?'} ${tags['http.response.status_code']}`;
      (serverWindow[key] ??= {})[`p${tags.Percentile}`] = Math.round(value * 1e5) / 100;
      continue;
    }
    counterValues[name] = value;
  }
  countersOffset = text.lastIndexOf('\n') + 1;
  const pick = (re) => Object.entries(counterValues).filter(([k]) => re.test(k)).reduce((a, [k, v]) => ({ ...a, [k]: v }), {});
  return pick(/gc|heap|memory|working.?set|thread.?pool|exception|lock.?contention|alloc/i);
}

const timeline = [];
const loop = monitorEventLoopDelay({ resolution: 10 });
loop.enable();
let phase = 'setup';
async function sample() {
  const at = new Date().toISOString();
  const row = { at, phase, elapsed: Math.round((Date.now() - runStart) / 1000), writes };
  if (opt.hostPid) row.host = procStatus(opt.hostPid);
  const c = readCounters();
  if (c) {
    row.counters = c;
    const sum = (re) => Object.entries(c).filter(([k]) => re.test(k)).reduce((a, [, v]) => a + v, 0);
    if (Object.keys(serverWindow).length) row.server = serverWindow;
    row.host = { ...row.host, gcHeapMb: Math.round(sum(/^dotnet\.gc\.last_collection\.heap\.size/) / 1048576), gcCommittedMb: Math.round(sum(/^dotnet\.gc\.last_collection\.memory\.committed_size/) / 1048576) };
  }
  try { row.db = JSON.parse((await psql(SAMPLE_SQL)).trim().split('\n').pop()); } catch (e) { row.dbError = String(e.message).slice(0, 500); }
  row.window = {};
  for (const [name, s] of stats) {
    if (!s.window.length) continue;
    const w = summarize(s.window);
    row.window[name] = { n: w.count, p50: w.p50, p95: w.p95, p99: w.p99, max: w.max };
    s.window = [];
  }
  row.receiver = { total: receiver.count, ...(receiver.window.length ? { delayP95: summarize(receiver.window).p95 } : {}) };
  receiver.window = [];
  row.client = { inFlight, dropped, loopDelayP99Ms: Math.round(loop.percentile(99) / 1e4) / 100 };
  loop.reset();
  timeline.push(row);
  appendFileSync(join(opt.out, 'timeline.jsonl'), JSON.stringify(row) + '\n');
  const cons = row.db?.consumers ?? {};
  const r = row.window.resolve;
  log(`sample ${phase} +${row.elapsed}s: rss ${row.host?.rssMb ?? '?'} MB, conns ${JSON.stringify(row.db?.connections ?? {})}, locks ${row.db?.lockWaits ?? '?'}, `
    + `lag search ${cons.search?.lagSeconds ?? '-'}s webhooks ${cons.webhooks?.lagSeconds ?? '-'}s deliveries ${row.db?.deliveryLagSeconds ?? '-'}s, `
    + `resolve p95 ${r?.p95 ?? '-'} ms (${r?.n ?? 0}), in flight ${inFlight}`);
  return row;
}

// ---------- host log ----------
function scanHostLog() {
  if (!opt.hostLog || !existsSync(opt.hostLog)) return null;
  const text = readFileSync(opt.hostLog, 'utf8');
  const count = (re) => (text.match(re) ?? []).length;
  const lines = text.split('\n');
  const firstOf = (re) => { const i = lines.findIndex((l) => re.test(l)); return i < 0 ? null : lines.slice(i, i + 12).join('\n').slice(0, 3000); };
  return {
    errors: count(/^\s*fail:/gm), warnings: count(/^\s*warn:/gm), crits: count(/^\s*crit:/gm),
    poolTimeouts: count(/connection pool has been exhausted|pool.*timeout|Timeout during connection attempt/gi),
    tooManyClients: count(/too many clients|53300/gi),
    deadlocks: count(/deadlock detected|40P01/gi),
    statementTimeouts: count(/canceling statement due to statement timeout|57014/gi),
    firstError: firstOf(/^\s*(fail|crit):/),
  };
}

// ---------- the bars ----------
// Server time per route over the load: the mean and the max of the 10-second windows' percentiles (dotnet-counters
// reports percentiles per window; with a steady rate the mean of the windows approximates the run's percentile).
function serverSummary(timeline) {
  const acc = {};
  for (const t of timeline.filter((x) => x.phase === 'load' && x.server)) {
    for (const [route, v] of Object.entries(t.server)) {
      const a = (acc[route] ??= { windows: 0, p50: [], p95: [], p99: [] });
      a.windows++;
      for (const q of ['p50', 'p95', 'p99']) if (Number.isFinite(v[q])) a[q].push(v[q]);
    }
  }
  const r = (x) => Math.round(x * 100) / 100;
  return Object.fromEntries(Object.entries(acc).map(([route, a]) => [route, {
    windows: a.windows,
    ...Object.fromEntries(['p50', 'p95', 'p99'].flatMap((q) => a[q].length ? [[q, r(a[q].reduce((x, y) => x + y, 0) / a[q].length)], [`${q}Max`, r(Math.max(...a[q]))]] : [])),
  }]));
}

function bars(result) {
  const out = [];
  const add = (name, pass, value, bar) => out.push({ name, pass, value, bar });
  const sc = result.scenarios;
  const total5xx = Object.values(sc).reduce((a, s) => a + Object.entries(s.statuses).filter(([k]) => Number(k) >= 500).reduce((x, [, v]) => x + v, 0), 0);
  const timeouts = Object.values(sc).reduce((a, s) => a + s.timeouts + s.errors, 0);
  const hl = result.hostLog ?? {};
  add('zero 5xx', total5xx + result.warmup5xx.length === 0, `${total5xx} while measuring, ${result.warmup5xx.length} in setup and warm-up`, '0');
  // Nothing the harness sends should be refused: a scenario answered with problems would only measure those.
  // (Batch and GraphQL answer 200 with a problem inside, which this doesn't see.)
  const refused = Object.entries(sc).flatMap(([name, s]) => Object.entries(s.statuses).filter(([k]) => Number(k) >= 300 && Number(k) < 500).map(([k, v]) => `${name} ${k}: ${v}`));
  add('zero unexpected statuses (3xx, 4xx)', refused.length === 0, refused.join(', ') || '0', '0');
  add('no unhandled errors in the host log', (hl.errors ?? 0) + (hl.crits ?? 0) === 0, `${hl.errors ?? '?'} fail, ${hl.crits ?? '?'} crit`, '0');
  add('zero client timeouts or connection errors', timeouts === 0, `${timeouts}`, '0');
  add('zero connection-pool timeouts (host log)', (hl.poolTimeouts ?? 0) + (hl.tooManyClients ?? 0) === 0, `${hl.poolTimeouts ?? '?'} pool, ${hl.tooManyClients ?? '?'} too many clients`, '0');
  const pubs = result.publishes;
  const slow = pubs.filter((p) => p.status !== 200 || !(p.ms < 2000));
  add('every changeset publish under 2 s', pubs.length > 0 && slow.length === 0,
    pubs.length ? `${pubs.length} publishes, max ${Math.max(...pubs.map((p) => p.ms ?? Infinity))} ms, ${slow.length} slow or failed` : 'no publishes', '< 2000 ms each');
  if (!soak) {
    // The read latency bar is server time (docs/spec/01-vision-scope.md#quality-bars): ASP.NET Core's request duration
    // for the resolve route when dotnet-counters ran; else the single client's times under load (loopback, client-side).
    const srv = Object.entries(result.server ?? {}).find(([k]) => k.startsWith('GET /api/query/v1/sites/{site}/resolve 200'))?.[1];
    const probeResolve = result.probe?.resolve;
    if (srv) {
      add('resolve p95 (server time)', srv.p95 < 15, `${srv.p95} ms (worst 10 s window ${srv.p95Max})`, '< 15 ms');
      add('resolve p99 (server time)', srv.p99 < 50, `${srv.p99} ms (worst 10 s window ${srv.p99Max})`, '< 50 ms');
    } else {
      add('resolve p95 (single client under load, client-side)', probeResolve?.p95 != null && probeResolve.p95 < 15, `${probeResolve?.p95} ms`, '< 15 ms');
      add('resolve p99 (single client under load, client-side)', probeResolve?.p99 != null && probeResolve.p99 < 50, `${probeResolve?.p99} ms`, '< 50 ms');
    }
    // A tree page is one bounded statement (06, trees): server time when dotnet-counters ran, else the load's own times.
    for (const [route, name] of [['tree', 'tree: a section, depth 1'], ['routes', 'routes: a page of 500']]) {
      const served = Object.entries(result.server ?? {}).find(([k]) => k.startsWith(`GET /api/query/v1/sites/{site}/${route} 200`))?.[1];
      if (served) add(`${name} p95 (server time)`, served.p95 < 15, `${served.p95} ms (worst 10 s window ${served.p95Max})`, '< 15 ms');
      else add(`${name} p95 (under load, client-side)`, sc[name]?.p95 != null && sc[name].p95 < 15, `${sc[name]?.p95} ms`, '< 15 ms');
    }
    for (const [name, v1] of Object.entries(V1)) {
      const loaded = result.probe?.[name]?.p95;
      const single = result.baseline?.[name]?.p95;
      // 2x a ~1 ms baseline fails on a tenth of a millisecond of noise, so the limit is never under baseline + 2 ms.
      const limit = single != null ? Math.max(2 * single, single + LISTING_FLOOR_MS) : null;
      add(`${name} p95 within 2x single-client (at least +${LISTING_FLOOR_MS} ms)`, loaded != null && limit != null && loaded <= limit, `${loaded} ms under load`,
        single != null ? `<= ${limit.toFixed(2)} ms (2x or +${LISTING_FLOOR_MS} ms of ${single} unloaded; v1 in process: ${v1})` : `no single-client baseline (v1 in process: ${v1})`);
    }
  }
  const running = result.timeline.filter((t) => t.phase === 'load');
  const maxOf = (f) => Math.max(0, ...running.map(f).filter((x) => Number.isFinite(x)));
  const lag = {
    search: maxOf((t) => Number(t.db?.consumers?.search?.lagSeconds)),
    webhooks: maxOf((t) => Number(t.db?.consumers?.webhooks?.lagSeconds)),
    deliveries: maxOf((t) => Number(t.db?.deliveryLagSeconds)),
  };
  const sampled = running.filter((t) => t.db).length;
  add('search indexer lag while running', sampled > 0 && lag.search < 10, sampled ? `max ${lag.search} s` : 'no database samples', '< 10 s');
  add('webhook dispatcher lag while running', sampled > 0 && lag.webhooks < 10, sampled ? `max ${lag.webhooks} s` : 'no database samples', '< 10 s');
  add('webhook delivery lag while running', sampled > 0 && lag.deliveries < 10, sampled ? `max ${lag.deliveries} s` : 'no database samples', '< 10 s');
  add('caught up after the load stops', result.catchup.seconds != null && result.catchup.seconds <= 60, result.catchup.seconds == null ? `not within ${opt.catchupMax} s` : `${result.catchup.seconds} s`, '<= 60 s');
  if (soak) {
    // Memory: RSS from minute 5 (the median of the samples around it) to the end (the median of the last samples).
    const rows = running.filter((t) => t.host?.rssMb);
    const base = rows.filter((t) => t.elapsed >= 300).slice(0, 3);
    const last = rows.slice(-3);
    const med = (xs) => xs.map((t) => t.host.rssMb).sort((a, b) => a - b)[Math.floor(xs.length / 2)];
    if (base.length && last.length && last[0].elapsed > base[base.length - 1].elapsed) {
      const g = (med(last) - med(base)) / med(base);
      add('RSS growth from minute 5 to the end', g < 0.10, `${med(base)} -> ${med(last)} MB (${(g * 100).toFixed(1)} %)`, '< 10 %');
    } else {
      add('RSS growth from minute 5 to the end', false, 'run too short (needs samples well after minute 5)', '< 10 %');
    }
    // Tables: growth per write. From minute 5 (or a quarter of the run when shorter; vacuum reuses the setup's dead
    // tuples before that), each table's rows and bytes are fitted against the count of successful writes (least squares)
    // in each half of the run. Rows per write in the second half must be within 1.5x the first half's, bytes per write
    // within 2x (relations grow in steps), and dead tuples must not pile up: growth that tracks the writes is what the
    // content predicts; growth that outruns them is bloat or something not being pruned.
    const from = Math.min(300, opt.duration / 4);
    const dbRows = running.filter((t) => t.db?.tables && t.elapsed >= from);
    if (dbRows.length >= 6) {
      const half = Math.floor(dbRows.length / 2);
      const halves = [dbRows.slice(0, half + 1), dbRows.slice(half)];
      const slope = (rows, f) => {
        const xs = rows.map((r) => r.writes);
        const ys = rows.map(f);
        const mx = xs.reduce((a, b) => a + b, 0) / xs.length;
        const my = ys.reduce((a, b) => a + b, 0) / ys.length;
        const sxx = xs.reduce((a, x) => a + (x - mx) ** 2, 0);
        return sxx === 0 ? 0 : xs.reduce((a, x, i) => a + (x - mx) * (ys[i] - my), 0) / sxx;
      };
      const z = dbRows[dbRows.length - 1];
      const off = [];
      const per = [];
      for (const name of Object.keys(z.db.tables)) {
        const get = (k) => (r) => r.db.tables[name]?.[k] ?? 0;
        const [r1, r2] = halves.map((h) => slope(h, get('rows')));
        const [b1, b2] = halves.map((h) => slope(h, get('bytes')));
        const t0 = dbRows[0].db.tables[name] ?? { bytes: 0, rows: 0 };
        const t2 = z.db.tables[name];
        if (t2.bytes - t0.bytes > 1048576 || t2.rows - t0.rows > 1000) per.push(`${name}: ${r1.toFixed(2)} -> ${r2.toFixed(2)} rows/write, ${(b1 / 1024).toFixed(2)} -> ${(b2 / 1024).toFixed(2)} KB/write (now ${t2.rows} rows, ${(t2.bytes / 1048576).toFixed(1)} MB, ${t2.dead} dead)`);
        if (t2.rows > 10000 && r2 > 1.5 * Math.max(r1, 0.05)) off.push(`${name} rows`);
        if (t2.bytes > 8 * 1048576 && t2.bytes - t0.bytes > 4 * 1048576 && b2 > 2 * Math.max(b1, 512)) off.push(`${name} bytes`);
        if (t2.dead > 100000 && t2.dead > t2.rows) off.push(`${name} dead tuples ${t2.dead}`);
      }
      result.tableGrowth = per;
      add('table growth matches what the writes predict', off.length === 0, off.length ? off.join(', ') : `steady per write (${z.writes - dbRows[0].writes} writes from ${Math.round(from / 60)} min)`, 'second half per write: rows <= 1.5x, bytes <= 2x the first half');
    } else {
      add('table growth matches what the writes predict', false, 'too few database samples', 'second half per write: rows <= 1.5x, bytes <= 2x the first half');
    }
    const jobs = result.timeline.at(-1)?.db?.jobs ?? {};
    const failed = Object.entries(jobs).filter(([, j]) => j.failed > 0);
    add('scheduled jobs (pruning, retention) succeed', failed.length === 0 && Object.keys(jobs).length > 0,
      Object.keys(jobs).length ? Object.entries(jobs).map(([k, j]) => `${k}: ${j.succeeded} ok, ${j.failed} failed`).join('; ') : 'no job runs recorded', 'no failed runs');
  }
  return out;
}

function markdown(result) {
  const lines = [];
  lines.push(`# Stress ${mode}: ${result.config.entries} pages, ${result.config.rate} reads/s, ${result.config.writers} writers, ${result.config.durationSeconds} s`, '');
  lines.push(`Started ${result.startedAt}. Milliseconds. The host sends no Server-Timing: server time comes from ASP.NET Core's request duration metric (dotnet-counters), client time is measured on loopback.`, '');
  lines.push('| Bar | Value | Target | Result |', '|---|---|---|---|');
  for (const b of result.bars) lines.push(`| ${b.name} | ${b.value} | ${b.bar} | ${b.pass ? 'PASS' : 'FAIL'} |`);
  lines.push('', 'Open load (client-side, loopback; includes the driver\'s own event loop time):', '');
  lines.push('| Scenario | count | p50 | p95 | p99 | max | single client unloaded p50 / p95 | single client under load p50 / p95 | statuses |', '|---|---|---|---|---|---|---|---|---|');
  for (const [name, s] of Object.entries(result.scenarios)) {
    const b = result.baseline?.[name];
    const q = result.probe?.[name];
    lines.push(`| ${name} | ${s.count} | ${s.p50} | ${s.p95} | ${s.p99} | ${s.max} | ${b ? `${b.p50} / ${b.p95}` : ''} | ${q ? `${q.p50} / ${q.p95} (${q.count})` : ''} | ${Object.entries(s.statuses).map(([k, v]) => `${k}: ${v}`).join(', ')} |`);
  }
  if (Object.keys(result.server ?? {}).length) {
    lines.push('', 'Server time (ASP.NET Core request duration per route; mean of the 10 s windows, worst window in brackets):', '');
    lines.push('| Route | p50 | p95 | p99 |', '|---|---|---|---|');
    for (const [route, v] of Object.entries(result.server).sort()) lines.push(`| ${route} | ${v.p50} (${v.p50Max}) | ${v.p95} (${v.p95Max}) | ${v.p99} (${v.p99Max}) |`);
  }
  if (result.publishes.length) {
    lines.push('', '| Publish | status | publish ms | edits written in s |', '|---|---|---|---|');
    for (const p of result.publishes) lines.push(`| ${p.run} | ${p.status} | ${p.ms ?? ''} | ${p.editSeconds ?? ''} |`);
  }
  const t = result.timeline;
  const rss = t.map((x) => x.host?.rssMb).filter(Boolean);
  const conns = t.map((x) => Object.values(x.db?.connections ?? {}).reduce((a, b) => a + Number(b), 0)).filter((x) => x > 0);
  const heap = t.map((x) => x.host?.gcHeapMb).filter((x) => x != null);
  lines.push('', `Postgres connections of the host: peak ${conns.length ? Math.max(...conns) : '?'} of max_connections ${t.find((x) => x.db)?.db?.maxConnections ?? '?'}. `
    + `GC heap after collections: first ${heap[0] ?? '?'} MB, peak ${heap.length ? Math.max(...heap) : '?'} MB, last ${heap.at(-1) ?? '?'} MB.`);
  lines.push('', `Host RSS: first ${rss[0] ?? '?'} MB, peak ${rss.length ? Math.max(...rss) : '?'} MB, last ${rss.at(-1) ?? '?'} MB. `
    + `Scheduler lateness p99 ${result.client.latenessP99} ms (max ${result.client.latenessMax}); dropped ${result.client.dropped}. `
    + `Webhook deliveries received: ${result.receiver.count} (delivery delay p95 ${result.receiver.delayP95 ?? '?'} s). `
    + `Catch-up after the load: ${result.catchup.seconds ?? 'not reached'} s.`);
  if (result.tableGrowth?.length) lines.push('', 'Table growth (first half -> second half):', '', ...result.tableGrowth.map((x) => `- ${x}`));
  if (result.warmup5xx.length) lines.push('', `5xx in setup and warm-up: ${result.warmup5xx.map((x) => `${x.name} ${x.status}`).join(', ')}`);
  if (result.hostLog) lines.push('', `Host log: ${result.hostLog.errors} fail, ${result.hostLog.crits} crit, ${result.hostLog.warnings} warn lines; ${result.hostLog.statementTimeouts} statement timeouts, ${result.hostLog.deadlocks} deadlocks.`);
  return lines.join('\n') + '\n';
}

// ---------- main ----------
let stopping = false;
let runStart = Date.now();
if (isMainThread) {
  process.on('SIGINT', () => { stopping = true; });
  process.on('SIGTERM', () => { stopping = true; });
}

async function main() {
  const server = await startReceiver();
  const startedAt = new Date().toISOString();
  const state = await setup();
  const mix = readMix(state);
  runStart = Date.now();
  writeFileSync(join(opt.out, 'timeline.jsonl'), '');

  phase = 'baseline';
  log(`single-client baseline: ${opt.baselineSamples} sequential requests per read scenario`);
  const single = opt.baselineSamples > 0 ? await fromWorker(singleClient(state, 'baseline')) : {};

  phase = 'warmup';
  log(`warm-up: ${opt.warmup} s at ${opt.rate} reads/s`);
  await openLoad(mix, Date.now() + opt.warmup * 1000);

  phase = 'load';
  recording = true;
  const until = Date.now() + opt.duration * 1000;
  log(`${mode}: ${opt.duration} s at ${opt.rate} reads/s, ${opt.writers} writers, ${opt.publishSize}-change publish every ${opt.publishEvery} s`);
  const prober = opt.baselineSamples > 0 ? singleClient(state, 'probe') : null;
  const probed = prober ? fromWorker(prober) : Promise.resolve({});
  const sampler = (async () => { while (!stopping && Date.now() < until) { await sample(); await sleep(Math.max(0, Math.min(opt.sampleEvery * 1000, until - Date.now()))); } })();
  await Promise.all([
    openLoad(mix, until),
    ...Array.from({ length: opt.writers }, (_, w) => writer(w, state, until)),
    publisher(state, until),
    sampler,
  ]);
  prober?.postMessage('stop');
  const probe = await probed;
  const deadline = Date.now() + 30_000;
  while (inFlight > 0 && Date.now() < deadline) await sleep(100);
  recording = false;

  phase = 'catchup';
  const stopAt = Date.now();
  let caught = null;
  log('load stopped: waiting for the search indexer and webhooks to catch up');
  while (Date.now() - stopAt < opt.catchupMax * 1000) {
    const row = await sample();
    const cons = row.db?.consumers ?? {};
    const pending = Object.values(cons).reduce((a, c) => a + Number(c.pending ?? 0), 0);
    const deliveries = Number(row.db?.deliveries?.pending ?? 0) + Number(row.db?.deliveries?.sending ?? 0);
    if (row.db && pending === 0 && deliveries === 0) { caught = Math.round((Date.now() - stopAt) / 100) / 10; break; }
    await sleep(2000);
  }

  const late = Float64Array.from(lateness).sort();
  const result = {
    mode, startedAt, finishedAt: new Date().toISOString(),
    config: { ...opt, token: undefined, durationSeconds: opt.duration },
    seed: { seconds: state.seedSeconds, setupPublishMs: state.setupPublishMs },
    scenarios: Object.fromEntries([...stats].map(([k, s]) => [k, { ...summarize(s.times), statuses: s.statuses, timeouts: s.timeouts, errors: s.errors, samples: s.samples }])),
    publishes,
    receiver: { count: receiver.count, delayP95: receiver.delays.length ? summarize(receiver.delays).p95 : null, delayMax: receiver.delays.length ? summarize(receiver.delays).max : null },
    client: { latenessP99: Math.round((pct(late, 0.99) ?? 0) * 100) / 100, latenessMax: Math.round((late[late.length - 1] ?? 0) * 100) / 100, dropped },
    catchup: { seconds: caught },
    baseline: single,
    probe,
    server: serverSummary(timeline),
    warmup5xx,
    hostLog: scanHostLog(),
    timeline,
  };
  result.bars = bars(result);
  writeFileSync(join(opt.out, 'results.json'), JSON.stringify(result, null, 1));
  const md = markdown(result);
  writeFileSync(join(opt.out, 'summary.md'), md);
  console.log('\n' + md);
  server.close();
  server.closeAllConnections?.();
  loop.disable();
  return result.bars.every((b) => b.pass) ? 0 : 1;
}

// --rescore <results.json> (with --mode and --token any): checks the bars again on a finished run's results.
async function rescore(file) {
  const result = JSON.parse(readFileSync(file, 'utf8'));
  opt.duration = result.config.durationSeconds;
  opt.catchupMax = result.config.catchupMax;
  result.warmup5xx ??= [];
  result.bars = bars(result);
  console.log(markdown(result));
  return result.bars.every((b) => b.pass) ? 0 : 1;
}

(!isMainThread ? probeMain().then(() => 0) : args.rescore ? rescore(args.rescore) : main()).then((code) => (isMainThread ? process.exit(code) : undefined), (e) => { console.error(e?.stack ?? e); process.exit(2); });
