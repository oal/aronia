// The cases of the stress harness for SQLite storage; scripts/stress/sqlite.sh starts it and says what each case does.
import { spawn, execFileSync, spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { appendFileSync, closeSync, copyFileSync, createReadStream, constants, existsSync, ftruncateSync, mkdirSync, openSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync, writeSync } from 'node:fs';
import http from 'node:http';
import { cpus, totalmem } from 'node:os';
import { join } from 'node:path';
import { createInterface } from 'node:readline';
import { DatabaseSync } from 'node:sqlite';
import { crc32, deflateSync } from 'node:zlib';

const env = process.env, work = env.SQLITE_WORK, app = env.SQLITE_HOST, port = +(env.SQLITE_PORT ?? 5216), base = `http://127.0.0.1:${port}`;
const ms = text => parseFloat(text) * ({ s: 1000, m: 60000, h: 3600000 })[text.at(-1)];
const pages = +(env.SQLITE_PAGES ?? 10000), rate = +(env.SQLITE_RATE ?? 200), duration = ms(env.SQLITE_DURATION ?? '3m'), barP95 = +(env.SQLITE_P95 ?? 50);
const sleep = t => new Promise(r => setTimeout(r, t));
const random = n => Math.floor(Math.random() * n);
const results = {}, problems = [];
let current = '';
const problem = text => { problems.push(`${current}: ${text}`); console.log(`  PROBLEM ${text}`); };
const note = text => console.log(`  ${text}`);

// --- the host ------------------------------------------------------------------------------------------------------
const tokens = new Map();
const settings = (dir, extra) => ({
  ASPNETCORE_ENVIRONMENT: 'Production', ConnectionStrings__aronia: `Data Source=${dir}/aronia.db`, Blobs__Root: `${dir}/blobs`, Aronia__Media__StagingDirectory: `${dir}/staging`,
  Aronia__Identity__Issuer: base, Aronia__RateLimits__Enabled: 'false', Aronia__Access__Grants__stress__User: 'stress@example.com', Aronia__Access__Grants__stress__Roles__0: 'admin',
  Logging__LogLevel__Default: 'Warning', DOTNET_hostBuilder__reloadConfigOnChange: 'false', ...extra });
let token = '';
/** A new folder with a database and a token for it, made by the host's own bootstrap. */
function prepare(name) {
  const dir = join(work, `data-${name}`);
  mkdirSync(dir, { recursive: true });
  const r = spawnSync('dotnet', ['Example.Cms.dll', 'bootstrap-token', 'stress@example.com', 'stress', 'admin', 'content:read', 'content:write', 'content:publish', 'content:delete'],
    { cwd: app, env: { ...env, ...settings(dir) }, encoding: 'utf8' });
  token = r.stdout.split('\n').findLast(l => l.startsWith('aru_'));
  if (!token) throw new Error(`no token: ${r.stdout}${r.stderr}`);
  tokens.set(dir, token);
  return dir;
}
async function ready(alive) {
  for (let i = 0; i < 400; i++) {
    if (!alive()) throw new Error('the host ended at its start');
    try { if ((await call('GET', '/health/ready', { raw: true })).status === 200) return; } catch { }
    await sleep(100);
  }
  throw new Error("the host didn't become ready");
}
/** Starts the host on a folder: { pid, exited, stop(signal) }. With trace, strace writes its file writes and syncs there. */
async function start(dir, { trace, extra } = {}) {
  token = tokens.get(dir);
  const log = openSync(join(work, `host-${current}.log`), 'a');
  const command = trace ? ['strace', '-f', '-qq', '-ttt', '-y', '-xx', '-s', '70000', '-e', 'trace=pwrite64,write,fdatasync,fsync,ftruncate', '-P', `${dir}/aronia.db`, '-P', `${dir}/aronia.db-wal`, '-o', trace, 'dotnet'] : ['dotnet'];
  const child = spawn(command[0], [...command.slice(1), 'Example.Cms.dll', '--urls', base], { cwd: app, env: { ...env, ...settings(dir, extra) }, stdio: ['ignore', log, log] });
  closeSync(log);
  const host = { exited: false, code: null };
  host.done = new Promise(r => child.on('exit', (code, signal) => { host.exited = true; host.code = signal ?? code; r(); }));
  await ready(() => !host.exited);
  host.pid = trace ? +readFileSync(`/proc/${child.pid}/task/${child.pid}/children`, 'utf8').trim().split(' ')[0] : child.pid;
  appendFileSync(join(work, 'pids'), `${host.pid}\n`);
  host.stop = async (signal = 'SIGTERM') => { if (!host.exited) try { process.kill(host.pid, signal); } catch { } await host.done; agent.destroy(); };
  return host;
}

// --- HTTP ----------------------------------------------------------------------------------------------------------
const agent = new http.Agent({ keepAlive: true, maxSockets: 64 });
function call(method, path, { body, headers = {}, raw } = {}) {
  return new Promise((done, failed) => {
    const data = body === undefined ? undefined : Buffer.isBuffer(body) ? body : JSON.stringify(body);
    const r = http.request(base + path, { method, agent, headers: { ...(path.startsWith('/api/authoring') ? { authorization: `Bearer ${token}` } : {}),
      ...(data ? { 'content-type': 'application/json', 'content-length': Buffer.byteLength(data) } : {}), ...headers } }, answer => {
      const chunks = [];
      answer.on('data', c => chunks.push(c)).on('error', failed).on('end', () => {
        const buffer = Buffer.concat(chunks);
        if (raw) return done({ status: answer.statusCode, buffer, type: answer.headers['content-type'] });
        if (answer.statusCode >= 300) return failed(Object.assign(new Error(`${method} ${path}: ${answer.statusCode} ${buffer.toString().slice(0, 300)}`), { status: answer.statusCode }));
        done(buffer.length ? JSON.parse(buffer) : null);
      });
    });
    r.on('error', failed);
    r.setTimeout(120000, () => r.destroy(new Error(`${method} ${path}: no answer in 120 s`)));
    r.end(data);
  });
}
const author = (method, path, body) => call(method, `/api/authoring/v1${path}`, { body });
const read = path => call('GET', `/api/query/v1${path}`);
async function upload(buffer, name) {
  const boundary = `----aronia${random(1e9)}`;
  const body = Buffer.concat([Buffer.from(`--${boundary}\r\nContent-Disposition: form-data; name="file"; filename="${name}"\r\nContent-Type: application/octet-stream\r\n\r\n`), buffer, Buffer.from(`\r\n--${boundary}--\r\n`)]);
  return call('POST', '/api/authoring/v1/uploads', { body, headers: { 'content-type': `multipart/form-data; boundary=${boundary}` } });
}
async function parallel(count, width, one) { let n = 0; await Promise.all(Array.from({ length: width }, async () => { while (n < count) await one(n++); })); }
const quantile = (times, q) => { const s = [...times].sort((a, b) => a - b); return s.length ? +s[Math.min(s.length - 1, Math.floor(s.length * q))].toFixed(1) : null; };

// --- content -------------------------------------------------------------------------------------------------------
const words = 'mountain river forest camera recipe garden window market signal harbour winter summer bicycle lantern paper copper'.split(' ');
const sentence = n => Array.from({ length: n }, () => words[random(words.length)]).join(' ');
const text = () => ({ type: 'doc', attrs: { schemaVersion: 1 }, content: Array.from({ length: 4 }, () => ({ type: 'paragraph', content: [{ type: 'text', text: sentence(40) }] })) });
const create = (type, fields, more = {}) => author('POST', '/entries', { type, site: 'main', fields, ...more }).then(r => r.entry.id);
/** The front page, the journal and its settings, then count articles in changesets of 200, each published whole. */
async function site(count) {
  const started = performance.now();
  const changeset = (await author('POST', '/changesets', { title: 'The site' })), id = changeset.id ?? changeset.changeset.id;
  const home = await create('landingPage', { slug: 'home', heading: 'Home' }, { changeset: id });
  const journal = await create('newsPage', { slug: 'journal', heading: 'Journal' }, { parent: home, changeset: id });
  await author('POST', '/entries', { type: 'siteSettings', site: 'main', fields: { newsPage: journal }, changeset: id });
  await author('POST', `/changesets/${id}/publish`, {});
  const articles = [];
  for (let from = 0; from < count; from += 200) {
    const c = await author('POST', '/changesets', { title: `Articles from ${from}` }), cs = c.id ?? c.changeset.id, size = Math.min(200, count - from);
    await parallel(size, 4, async i => {
      const n = from + i, slug = `article-${n}`;
      articles[n] = { id: await create('article', { slug, heading: `Article ${n} ${sentence(3)}`, summary: sentence(15), body: text(), publishedOn: `20${10 + n % 17}-0${1 + n % 9}-11` }, { changeset: cs }), path: `/journal/20${10 + n % 17}/${slug}` };
    });
    await author('POST', `/changesets/${cs}/publish`, {});
  }
  return { articles, seconds: (performance.now() - started) / 1000 };
}
/** A PNG of noise and gradients: it can't be shrunk while it is read, as a JPEG can. */
function png(width, height) {
  const raw = Buffer.alloc((width * 3 + 1) * height);
  for (let y = 0, o = 0; y < height; y++) { o++; for (let x = 0; x < width; x++) { raw[o++] = x * 255 / width; raw[o++] = y * 255 / height; raw[o++] = (x ^ y) & 255; } }
  const chunk = (type, data) => { const body = Buffer.concat([Buffer.from(type), data]), out = Buffer.alloc(8); out.writeUInt32BE(data.length, 0); out.writeUInt32BE(crc32(body), 4); return Buffer.concat([out.subarray(0, 4), body, out.subarray(4)]); };
  const head = Buffer.alloc(13); head.writeUInt32BE(width, 0); head.writeUInt32BE(height, 4); head.set([8, 2, 0, 0, 0], 8);
  return Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk('IHDR', head), chunk('IDAT', deflateSync(raw, { level: 1 })), chunk('IEND', Buffer.alloc(0))]);
}

// --- checks on the files -------------------------------------------------------------------------------------------
/** Checks a database nobody has open (opening it replays its log); says what is wrong. writable also runs FTS5's own check. */
function unsound(file) {
  let db;
  try {
    db = new DatabaseSync(file);
    const check = db.prepare('PRAGMA integrity_check').all().map(r => Object.values(r)[0]).join('; ');
    if (check !== 'ok') return check;
    if (db.prepare('PRAGMA foreign_key_check').all().length) return 'a foreign key points nowhere';
    if (db.prepare('SELECT count(*) AS n FROM deferred_checks').get().n) return 'rows that were never checked';
    for (const index of ['search_index', 'draft_search_index', 'search_title_index', 'draft_search_title_index']) db.exec(`INSERT INTO ${index} (${index}, rank) VALUES ('integrity-check', 1)`);
    return null;
  } catch (e) { return e.message; } finally { db?.close(); }
}
const published = file => { const db = new DatabaseSync(file, { readOnly: true }); try { return new Map(db.prepare("SELECT entry_id, doc FROM published_documents WHERE type = 'article'").all().map(r => [r.entry_id, JSON.parse(r.doc).fields])); } finally { db.close(); } };
/** Confirmed publishes are there, changesets whole: expected maps a group's name to { ids, value }, one value for all its pages. */
function lost(file, groups, at = Infinity) {
  const docs = published(file), wrong = [];
  for (const g of groups) {
    const values = g.ids.map(id => +docs.get(id)?.heading);
    if (new Set(values).size > 1) wrong.push(`a changeset published in part: ${[...new Set(values)]}`);
    const halves = g.ids.filter(id => docs.get(id) && docs.get(id).heading !== docs.get(id).summary);
    if (halves.length) wrong.push(`${halves.length} pages with one field of a publish and not the other`);
    const confirmed = g.confirmed.filter(c => c.at <= at).at(-1)?.value ?? 0;
    if (!(values[0] >= confirmed)) wrong.push(`a confirmed publish is gone (${values[0]} < ${confirmed})`);
  }
  return wrong;
}

// --- writers for kill, copy and power ------------------------------------------------------------------------------
/** Groups of pages whose heading and summary are one number: four single pages, and two changesets of size pages. */
async function groups(size) {
  const { articles } = await site(4 + 2 * size), ids = articles.map(a => a.id);
  const all = [...ids.slice(0, 4).map(id => [id]), ids.slice(4, 4 + size), ids.slice(4 + size)].map(g => ({ ids: g, confirmed: [] }));
  for (const g of all) await publishGroup(g, 0);
  return all;
}
async function publishGroup(g, value) {
  const set = { heading: String(value), summary: String(value) };
  if (g.ids.length === 1) {
    await author('PATCH', `/entries/${g.ids[0]}`, { set });
    await author('POST', `/entries/${g.ids[0]}/publish`, {});
  } else {
    const c = await author('POST', '/changesets', { title: `Round ${value}` }), id = c.id ?? c.changeset.id;
    await parallel(g.ids.length, 8, i => author('PATCH', `/entries/${g.ids[i]}`, { changeset: id, set }));
    await author('POST', `/changesets/${id}/publish`, {});
  }
  g.confirmed.push({ value, at: Date.now() / 1000 });
}
let counter = 0;
/** Publishes to every group until stopped; an error before that is a problem. */
function writers(all) {
  const state = { stop: false };
  state.done = Promise.all(all.map(async g => {
    while (!state.stop) try { await publishGroup(g, ++counter); } catch (e) { if (!state.stop) { problem(e.message); return; } }
  }));
  return state;
}
const confirmed = all => all.reduce((n, g) => n + g.confirmed.length - 1, 0);

// --- the cases -----------------------------------------------------------------------------------------------------
const cases = {
  async load() { results.load = await load('load', { rate, duration, host: await (async () => { const dir = prepare('load'); return { dir, ...await hosted(dir) }; })() }); },

  async small() {
    const cli = env.SQLITE_CONTAINER_CLI;
    if (!cli) return note('skipped: no podman or docker');
    const image = env.SQLITE_IMAGE ?? 'mcr.microsoft.com/dotnet/aspnet:10.0', memory = env.SQLITE_MEMORY ?? '256m', cores = env.SQLITE_CPUS ?? '1';
    // What .NET does by itself in the container, and settings that give the garbage collector less.
    const variants = { default: {}, workstation: { DOTNET_gcServer: '0' }, conserve: { DOTNET_gcServer: '0', DOTNET_GCConserveMemory: '9' }, lean: { DOTNET_gcServer: '0', DOTNET_GCConserveMemory: '9', DOTNET_TieredPGO: '0' },
      limit: { DOTNET_gcServer: '0', DOTNET_GCConserveMemory: '9', DOTNET_GCHeapHardLimit: (100 << 20).toString(16) } };
    results.small = {};
    for (const name of (env.SQLITE_SMALL ?? 'default,conserve').split(',')) {
      note(`${memory}, ${cores} CPU, ${name}: ${JSON.stringify(variants[name])}`);
      const dir = prepare(`small-${name}`);
      const set = settings('/data', { ...variants[name], ASPNETCORE_URLS: base });
      // The program's files leave the page cache first, so that reading them counts against the container, as on a fresh machine.
      for (const f of readdirSync(app, { recursive: true })) if (statSync(join(app, f)).isFile()) spawnSync('dd', [`if=${join(app, f)}`, 'iflag=nocache', 'count=0', 'status=none']);
      spawnSync(cli, ['rm', '-f', env.SQLITE_CONTAINER]);
      execFileSync(cli, ['run', '-d', '--name', env.SQLITE_CONTAINER, '--network', 'host', '--user', '0', '--memory', memory, '--memory-swap', memory, '--cpus', cores, '-v', `${app}:/app:ro,z`, '-v', `${dir}:/data:z`,
        ...Object.entries(set).flatMap(([k, v]) => ['-e', `${k}=${v}`]), // A quota alone (--cpus) leaves every core visible to the native allocator, which then keeps memory for each.
        '-w', '/app', image, 'taskset', '-c', `0-${Math.max(1, Math.ceil(+cores)) - 1}`, 'dotnet', 'Example.Cms.dll']);
      const state = () => JSON.parse(execFileSync(cli, ['inspect', env.SQLITE_CONTAINER], { encoding: 'utf8' }))[0].State;
      const inside = path => { const r = spawnSync(cli, ['exec', env.SQLITE_CONTAINER, 'cat', path], { encoding: 'utf8' }); return r.status === 0 ? r.stdout : ''; };
      token = tokens.get(dir);
      const host = { dir, name, alive: () => state().Running,
        memory: () => { const stat = Object.fromEntries(inside('/sys/fs/cgroup/memory.stat').split('\n').map(l => l.split(' '))); // What can't be dropped: the heaps, and the code .NET compiled (shared memory, as it is mapped twice). The rest is files.
          return { rss: Math.round((+stat.anon + +stat.shmem) / 1048576) }; },
        peak: () => ({ peakMB: Math.round(+inside('/sys/fs/cgroup/memory.peak') / 1048576) || null, pressure: /max (\d+)/.exec(inside('/sys/fs/cgroup/memory.events'))?.[1] }),
        stop: async () => { spawnSync(cli, ['stop', '-t', '40', env.SQLITE_CONTAINER]); agent.destroy(); } };
      try {
        await ready(host.alive);
        results.small[name] = await load(`small-${name}`, { rate: +(env.SQLITE_SMALL_RATE ?? 30), duration: Math.min(duration, 180000), host });
      } catch (e) {
        const s = state();
        results.small[name] = { failed: s.OOMKilled || s.ExitCode === 137 ? 'killed for memory' : e.message };
        (name === 'default' ? note : problem)(`${name}: ${results.small[name].failed}`);
      }
      writeFileSync(join(work, `host-small-${name}.log`), spawnSync(cli, ['logs', env.SQLITE_CONTAINER], { encoding: 'utf8' }).stdout ?? '');
      spawnSync(cli, ['rm', '-f', '-v', env.SQLITE_CONTAINER]);
    }
  },

  async kill() {
    const rounds = +(env.SQLITE_KILLS ?? 25), dir = prepare('kill'), file = join(dir, 'aronia.db');
    const extra = { Aronia__Storage__Sqlite__Backup__Keep: '3' };
    let host = await start(dir, { extra }), killedIn = { backup: 0, upload: 0 }, uploads = 0, backups = 0;
    const all = await groups(60);
    for (let round = 1; round <= rounds; round++) {
      const state = writers(all), busy = { backup: 0, upload: 0 };
      const uploader = (async () => { while (!state.stop) { const b = Buffer.alloc(8 << 20, random(256)); b.writeUInt32LE(random(2 ** 32), 0); b.write('%PDF-1.4\n', 0); b.writeUInt32LE(random(2 ** 32), 16); busy.upload++; try { await upload(b, `file-${round}.pdf`); uploads++; } catch (e) { if (!state.stop) problem(e.message); } busy.upload--; } })();
      const backup = (async () => { while (!state.stop) { busy.backup++; try { const r = (await author('POST', '/jobs/storage.backup/run', {})), id = r.run?.id ?? r.id; for (let s = ''; !state.stop && !['succeeded', 'failed'].includes(s);) { await sleep(20); const run = await author('GET', `/jobs/runs/${id}`); s = run.state ?? run.run?.state; if (s === 'failed') problem('a backup failed'); if (s === 'succeeded') backups++; } } catch (e) { if (!state.stop) problem(e.message); } busy.backup--; } })();
      await sleep(400 + random(2500));
      state.stop = true;
      for (const what in busy) if (busy[what]) killedIn[what]++;
      await host.stop('SIGKILL');
      await Promise.all([state.done, uploader, backup]);
      const copy = join(dir, 'checked.db');
      for (const s of ['', '-wal']) if (existsSync(file + s)) copyFileSync(file + s, copy + s, constants.COPYFILE_FICLONE);
      const wrong = unsound(copy) ?? lost(copy, all).join(', ');
      if (wrong) problem(`kill ${round}: ${wrong}`);
      const db = new DatabaseSync(copy, { readOnly: true });
      const missing = db.prepare('SELECT storage_key FROM blobs').all().filter(b => !existsSync(join(dir, 'blobs', b.storage_key)));
      db.close();
      if (missing.length) problem(`kill ${round}: ${missing.length} blobs without their file`);
      for (const s of ['', '-wal', '-shm']) rmSync(copy + s, { force: true });
      for (const b of existsSync(join(dir, 'backups')) ? readdirSync(join(dir, 'backups')).filter(f => f.endsWith('.db')) : []) {
        const bad = unsound(join(dir, 'backups', b));
        if (bad) problem(`kill ${round}: the backup ${b}: ${bad}`);
      }
      const began = performance.now();
      host = await start(dir, { extra });
      (results.restarts ??= []).push(performance.now() - began);
    }
    // After the last one everything goes on: a publish to each group, and a search finds it.
    for (const g of all) await publishGroup(g, ++counter);
    const last = all[0].confirmed.at(-1).value;
    for (let i = 0; ; i++) { if ((await read(`/search?q=${last}&site=main`)).items.some(x => x.id === all[0].ids[0])) break; if (i > 60) { problem("search doesn't follow after the kills"); break; } await sleep(500); }
    const leftovers = readdirSync(join(dir, 'backups')).filter(f => !f.endsWith('.db'));
    await host.stop();
    results.kill = { kills: rounds, publishes: confirmed(all), uploads, backups, duringUpload: killedIn.upload, duringBackup: killedIn.backup, restartMs: quantile(results.restarts, 0.5), slowestRestartMs: quantile(results.restarts, 1), leftovers };
    delete results.restarts;
  },

  async copy() {
    const count = +(env.SQLITE_COPIES ?? 40), dir = prepare('copy'), file = join(dir, 'aronia.db');
    const host = await start(dir), all = await groups(60), state = writers(all), stopped = [];
    let logs = 0;
    for (let i = 0; i < count; i++) {
      await sleep(50 + random(600));
      process.kill(host.pid, 'SIGSTOP');
      const began = performance.now(), at = Date.now() / 1000, copy = join(dir, 'copy.db');
      copyFileSync(file, copy, constants.COPYFILE_FICLONE);
      copyFileSync(`${file}-wal`, `${copy}-wal`, constants.COPYFILE_FICLONE);
      stopped.push(performance.now() - began);
      process.kill(host.pid, 'SIGCONT');
      if (statSync(`${copy}-wal`).size > 0) logs++;
      const wrong = unsound(copy) ?? lost(copy, all, at).join(', ');
      if (wrong) problem(`copy ${i + 1}: ${wrong}`);
      for (const s of ['', '-wal', '-shm']) rmSync(copy + s, { force: true });
    }
    state.stop = true;
    await state.done;
    await host.stop();
    results.copy = { copies: count, withLog: logs, publishes: confirmed(all), stoppedMs: quantile(stopped, 0.5) };
  },

  async power() {
    if (spawnSync('strace', ['-V']).status !== 0) return note('skipped: no strace');
    const cuts = +(env.SQLITE_CUTS ?? 300), dir = prepare('power'), file = join(dir, 'aronia.db'), trace = join(dir, 'trace');
    let host = await start(dir);
    const all = await groups(20);
    await host.stop();
    const before = join(dir, 'before.db');
    copyFileSync(file, before);
    if (existsSync(`${file}-wal`) && statSync(`${file}-wal`).size) throw new Error('a log was left by a host that stopped');
    host = await start(dir, { trace });
    const from = Date.now() / 1000, state = writers(all);
    await sleep(+(env.SQLITE_TRACE_SECONDS ?? 25) * 1000);
    state.stop = true;
    await state.done;
    const to = Date.now() / 1000;
    await host.stop();
    const ops = await operations(trace, file);
    const syncs = ops.filter(o => o.kind === 'sync').length;
    if (syncs < confirmed(all) / 6) problem(`only ${syncs} syncs for ${confirmed(all)} publishes`);
    let unsynced = 0;
    for (let i = 0; i < cuts; i++) {
      // Half the moments are just after a publish was confirmed.
      const acks = all.flatMap(g => g.confirmed).filter(c => c.at > from), at = i % 2 ? acks[random(acks.length)].at : from + Math.random() * (to - from);
      const copy = join(dir, 'cut.db');
      unsynced += rebuild(ops, before, copy, at) ? 1 : 0;
      const wrong = unsound(copy) ?? lost(copy, all, at).join(', ');
      if (wrong) problem(`a power cut at ${(at - from).toFixed(3)} s: ${wrong}`);
      for (const s of ['', '-wal', '-shm']) rmSync(copy + s, { force: true });
    }
    results.power = { cuts, withUnsyncedWrites: unsynced, publishes: confirmed(all), writes: ops.length - syncs, syncs };
  },
};

/** The writes, truncations and syncs of the database and its log that strace saw, in order of their end. */
async function operations(trace, file) {
  const open = new Map(), ops = [];
  for await (const line of createInterface({ input: createReadStream(trace) })) {
    let [, pid, time, rest] = /^(\d+)\s+([\d.]+) (.*)$/.exec(line) ?? [];
    if (!rest) continue;
    const resumed = /^<\.\.\. \w+ resumed>(.*)$/.exec(rest);
    let began = +time;
    if (resumed) { const first = open.get(pid); if (!first) continue; open.delete(pid); began = first.began; rest = first.rest + resumed[1]; }
    else if (rest.endsWith('<unfinished ...>')) { open.set(pid, { began, rest: rest.slice(0, -'<unfinished ...>'.length) }); continue; }
    const m = /^(\w+)\((\d+)<([^>]*)>(?:, )?(.*)\)\s*= (-?\d+)/.exec(rest);
    if (!m || +m[5] < 0) continue;
    const path = m[3].includes('\\x') ? Buffer.from(m[3].replaceAll('\\x', ''), 'hex').toString() : m[3];
    const log = path === `${file}-wal`;
    if (!log && path !== file) continue;
    const op = { log, began, at: +time };
    if (m[1] === 'pwrite64') {
      const w = /^"([^"]*)"(\.\.\.)?, (\d+), (\d+)/.exec(m[4]);
      if (!w || w[2]) throw new Error(`a write strace cut short: ${m[4].slice(0, 100)}`);
      ops.push({ ...op, kind: 'write', data: Buffer.from(w[1].replaceAll('\\x', ''), 'hex'), offset: +w[4] });
    } else if (m[1] === 'ftruncate') ops.push({ ...op, kind: 'truncate', size: +m[4] });
    else if (m[1] === 'write') throw new Error('a write without an offset');
    else ops.push({ ...op, kind: 'sync' });
  }
  return ops.sort((a, b) => a.at - b.at);
}
/** The files as a power cut at a moment could leave them: everything synced before it, and a random part of the rest. Whether there was a rest. */
function rebuild(ops, before, copy, at) {
  copyFileSync(before, copy, constants.COPYFILE_FICLONE);
  const files = { false: openSync(copy, 'r+'), true: openSync(`${copy}-wal`, 'w+') };
  const seen = ops.filter(o => o.began <= at), synced = {};
  for (const log of [false, true]) synced[log] = seen.filter(o => o.log === log && o.kind === 'sync' && o.at <= at).at(-1)?.began ?? 0;
  let rest = false;
  const keep = Math.random();
  for (const o of seen) {
    if (o.kind === 'sync') continue;
    if (o.at > synced[o.log]) { rest = true; if (Math.random() > keep) continue; }
    if (o.kind === 'truncate') ftruncateSync(files[o.log], o.size); else writeSync(files[o.log], o.data, 0, o.data.length, o.offset);
  }
  closeSync(files.false); closeSync(files.true);
  return rest;
}

async function hosted(dir) {
  const host = await start(dir), status = () => readFileSync(`/proc/${host.pid}/status`, 'utf8');
  return { alive: () => !host.exited, stop: () => host.stop(), memory: () => ({ rss: Math.round(+/VmRSS:\s+(\d+)/.exec(status())[1] / 1024) }), peak: () => ({ peakMB: Math.round(+/VmHWM:\s+(\d+)/.exec(status())[1] / 1024) }) };
}
/** The site made, then reads at a rate beside editors, publishes, an upload, the admin and a backup; what it took. */
async function load(name, { rate, duration, host }) {
  const file = join(host.dir, 'aronia.db'), idle = host.memory().rss;
  const { articles, seconds } = await site(pages);
  for (let i = 0; ; i++) { if ((await read('/search?q=article&site=main&limit=1')).items.length && (await author('GET', '/entries/search?q=article&limit=1')).items.length) break; if (i > 240) throw new Error("search didn't catch up"); await sleep(500); }
  const seeded = host.memory().rss;
  note(`${pages} pages made and published in ${seconds.toFixed(0)} s; memory ${idle} MB at the start, ${seeded} MB after`);
  const times = {}, failures = {}, samples = [], at = () => articles[random(articles.length)];
  // The changesets take every other page and the editors the rest: a page changed by both would be a conflict, rightly.
  const half = odd => articles[2 * random(Math.floor(articles.length / 2)) + odd];
  const timed = async (what, one) => { const began = performance.now(); try { const r = await one(); (times[what] ??= []).push(performance.now() - began); return r; } catch (e) { (failures[what] ??= []).push(e.message); } };
  const mix = [[45, 'resolve', () => read(`/sites/main/resolve?path=${at().path}`)], [15, 'list', () => read('/entries?site=main&type=article&sort=-publishedOn&limit=20&select=heading,summary')],
    [10, 'tree', () => read('/sites/main/tree?limit=50')], [10, 'search', () => read(`/search?site=main&q=${words[random(words.length)]}+${words[random(words.length)]}`)], [10, 'entry', () => read(`/entries/${at().id}?site=main`)],
    [10, 'batch', () => read(`/batch?q=${encodeURIComponent(JSON.stringify({ page: { resolve: { site: 'main', path: at().path } }, latest: { entries: { site: 'main', type: 'article', sort: '-publishedOn', limit: 5, select: 'heading' } } }))}`)]];
  const pick = () => { let n = random(100); return mix.find(([share]) => (n -= share) < 0); };
  let stop = false;
  const loop = async (pause, one) => { while (!stop) { await sleep(pause * (0.5 + Math.random())); try { if (!stop) await one(); } catch (e) { (failures.other ??= []).push(e.message); } } };
  const publishChangeset = async () => {
    const c = await author('POST', '/changesets', { title: 'Two hundred' }), id = c.id ?? c.changeset.id, chosen = new Set(Array.from({ length: 200 }, () => half(0).id));
    for (const e of chosen) await timed('draft', () => author('PATCH', `/entries/${e}`, { changeset: id, set: { summary: sentence(15) } }));
    await timed('publish 200', () => author('POST', `/changesets/${id}/publish`, {}));
  };
  const photo = png(4000, 3000);
  const picture = async () => {
    const changed = Buffer.concat([photo, Buffer.from(String(Math.random()))]);
    const u = await timed('upload', () => upload(changed, 'photo.png'));
    if (!u) return;
    const id = await create('image', { blob: { sha256: u.sha256 ?? u.blob.sha256 }, alt: 'A picture' }).catch(e => { (failures.upload ??= []).push(e.message); });
    if (!id) return;
    await timed('publish', () => author('POST', `/entries/${id}/publish`, {}));
    const article = half(1).id;
    await author('PATCH', `/entries/${article}`, { set: { hero: id } }); await author('POST', `/entries/${article}/publish`, {});
    const hero = (await read(`/entries/${article}?site=main&select=hero:card`)).fields.hero;
    for (const url of Object.values(hero.presets)) await timed('rendering', async () => { const r = await call('GET', url, { raw: true }); if (r.status !== 200) throw new Error(`${r.status} for a rendering`); });
  };
  const admin = async () => {
    await timed('admin list', () => author('GET', '/entries?site=main&type=article&sort=-updatedAt&limit=50'));
    await timed('admin tree', () => author('GET', '/sites/main/tree?limit=100'));
    await timed('admin search', () => author('GET', `/entries/search?q=${words[random(words.length)]}&limit=20`));
    await timed('admin entry', () => author('GET', `/entries/${at().id}`));
  };
  const others = [...Array.from({ length: 3 }, () => loop(1500, async () => { const a = half(1); await timed('draft', () => author('PATCH', `/entries/${a.id}`, { set: { summary: sentence(15) } })); await timed('publish', () => author('POST', `/entries/${a.id}/publish`, {})); })),
    loop(20000, publishChangeset), loop(30000, picture), loop(3000, admin), loop(45000, () => timed('backup', () => author('POST', '/jobs/storage.backup/run', {}))),
    loop(1000, async () => samples.push({ ...host.memory(), log: existsSync(`${file}-wal`) ? Math.round(statSync(`${file}-wal`).size / 1048576) : 0 }))];
  const began = performance.now(), pending = new Set();
  let sent = 0, late = 0;
  while (performance.now() - began < duration) {
    const due = began + sent * 1000 / rate, wait = due - performance.now();
    if (wait > 1) await sleep(wait); else if (wait < -100) late++;
    const [, what, one] = pick();
    const p = timed(what, one).then(() => pending.delete(p)); pending.add(p); sent++;
    if (sent % 200 === 0 && !host.alive()) { stop = true; throw new Error('the host ended'); }
  }
  stop = true;
  await Promise.all([...pending, ...others]);
  if (!host.alive()) throw new Error('the host ended');
  const peak = host.peak();
  await host.stop();
  const reads = mix.flatMap(([, what]) => times[what] ?? []), wrong = unsound(file), third = Math.floor(samples.length / 3), mean = s => Math.round(s.reduce((n, x) => n + x.rss, 0) / (s.length || 1));
  const result = { pages, makeSeconds: Math.round(seconds), seconds: Math.round(duration / 1000), rate, sent, late, failed: Object.values(failures).flat().length, readP50: quantile(reads, 0.5), readP95: quantile(reads, 0.95), readP99: quantile(reads, 0.99),
    memory: { idle, seeded, highest: Math.max(...samples.map(s => s.rss)), firstThird: mean(samples.slice(0, third)), lastThird: mean(samples.slice(-third)), ...peak }, logMB: Math.max(0, ...samples.map(s => s.log)), databaseMB: Math.round(statSync(file).size / 1048576),
    calls: Object.fromEntries(Object.entries(times).map(([what, t]) => [what, { n: t.length, p50: quantile(t, 0.5), p95: quantile(t, 0.95), max: quantile(t, 1) }])) };
  if (wrong) problem(`${name}: ${wrong}`);
  if (result.failed) problem(`${name}: ${result.failed} failed calls, such as ${Object.entries(failures)[0][0]}: ${Object.values(failures)[0][0]}`);
  if (name === 'load') {
    if (result.readP95 > barP95) problem(`reads' p95 is ${result.readP95} ms, over ${barP95}`);
    if (result.logMB > 70) problem(`the log reached ${result.logMB} MB`);
  }
  note(`reads at ${rate}/s: p50 ${result.readP50}, p95 ${result.readP95}, p99 ${result.readP99} ms; memory ${result.memory.firstThird} then ${result.memory.lastThird} MB, at most ${result.memory.highest}, peak ${peak.peakMB} MB; log at most ${result.logMB} MB; ${result.failed} failed`);
  return result;
}

// --- run -----------------------------------------------------------------------------------------------------------
const chosen = process.argv.length > 2 ? process.argv.slice(2) : Object.keys(cases);
let failed = false;
for (const name of chosen) {
  if (!cases[name]) { console.error(`no case ${name}: ${Object.keys(cases).join(', ')}`); process.exit(2); }
  current = name; counter = 0;
  console.log(`\n== ${name}`);
  try { await cases[name](); } catch (e) { failed = true; console.error(`  FAILED ${e.stack}`); break; }
  if (!results[name]) continue;
  if (name !== 'load' && name !== 'small') note(JSON.stringify(results[name]));
}
const machine = `${cpus().length} CPUs (${cpus()[0].model.trim()}), ${Math.round(totalmem() / 2 ** 30)} GB`;
writeFileSync(join(work, 'results.json'), JSON.stringify({ machine, problems, ...results }, null, 2));
writeFileSync(join(work, 'summary.md'), `# SQLite storage under stress\n\n${machine}\n\n${problems.length ? problems.map(p => `- PROBLEM ${p}`).join('\n') : 'No problems.'}\n\n\`\`\`json\n${JSON.stringify(results, null, 2)}\n\`\`\`\n`);
console.log(`\n${problems.length} problems; ${join(work, 'summary.md')}`);
process.exit(failed ? 2 : problems.length ? 1 : 0);
