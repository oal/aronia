// The measurements of scripts/perf/perf.sh, which says how to run them; docs/perf/actions.md says what each action is.
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import { cpSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import http from 'node:http';
import net from 'node:net';
import { cpus, totalmem } from 'node:os';
import { basename, join } from 'node:path';
import { longDocuments, morePlans, png, reseed, sentence, writeProject } from './content.mjs';
import { row, save, table } from './report.mjs';

const env = process.env, work = env.PERF_WORK, cli = env.PERF_CONTAINER_CLI, root = env.PERF_ROOT;
const port = +(env.PERF_PORT ?? 5217), pgPort = port + 1, probePort = port + 2, base = `http://localhost:${port}`;
const image = env.PERF_IMAGE ?? 'mcr.microsoft.com/dotnet/aspnet:10.0', idleSeconds = +(env.PERF_IDLE ?? 10);
const profiles = {
  tiny: { storage: 'sqlite', cores: 1, host: 256, mayFail: true },
  small: { storage: 'sqlite', cores: 1, host: 384 },
  vps: { storage: 'postgres', cores: 2, host: 576, postgres: 448, connections: 16 },
  desktop: { storage: 'postgres' },
};

// --- arguments -----------------------------------------------------------------------------------------------------
const options = { rounds: '3', size: 'small' }, names = [];
for (let i = 2; i < process.argv.length; i++) {
  const a = process.argv[i];
  if (a.startsWith('--')) options[a.slice(2)] = process.argv[++i]; else names.push(a);
}
const stop = text => { console.error(text); process.exit(2); };
for (const o of Object.keys(options)) if (!['rounds', 'size', 'project', 'save', 'only'].includes(o)) stop(`There is no option --${o}.`);
if (!['small', 'large'].includes(options.size)) stop('--size is small or large.');
if (!(+options.rounds >= 1)) stop('--rounds is a number.');
if (names.length === 0) names.push(...Object.keys(profiles));
for (const n of names) if (!profiles[n.replace(/-slow$/, '')]) stop(`There is no profile ${n}: ${Object.keys(profiles).join(', ')}, each also with -slow.`);
const project = env.PERF_PROJECT || null, more = options.size === 'large' ? +(env.PERF_PAGES ?? 5000) : 0;
if (project && more) stop('--size large is for the sample site.');

// --- small things --------------------------------------------------------------------------------------------------
const sleep = t => new Promise(r => setTimeout(r, t));
const round = (n, digits = 1) => n === null || n === undefined || Number.isNaN(n) ? null : +n.toFixed(digits);
const quantile = (values, q) => { const s = [...values].sort((a, b) => a - b); return s.length ? s[Math.min(s.length - 1, Math.floor(s.length * q))] : null; };
const median = values => quantile(values.filter(v => v !== null && v !== undefined), 0.5);
const agent = new http.Agent({ keepAlive: true, maxSockets: 64 });
let token = '';
function call(method, path, { body, headers = {}, raw, look } = {}) {
  return new Promise((done, failed) => {
    const data = body === undefined ? undefined : Buffer.isBuffer(body) ? body : JSON.stringify(body);
    const r = http.request(base + path, { method, agent, headers: { ...(path.startsWith('/api/authoring') ? { authorization: `Bearer ${token}` } : {}),
      ...(data ? { 'content-type': 'application/json', 'content-length': Buffer.byteLength(data) } : {}), ...headers } }, answer => {
      const chunks = [];
      answer.on('data', c => chunks.push(c)).on('error', failed).on('end', () => {
        const buffer = Buffer.concat(chunks);
        if (answer.statusCode >= 300) return failed(new Error(`${method} ${path}: ${answer.statusCode} ${buffer.toString().slice(0, 400)}`));
        try { look?.(answer.headers); } catch (e) { return failed(e); }
        done(raw ? buffer : buffer.length ? JSON.parse(buffer) : null);
      });
    });
    r.on('error', failed);
    r.setTimeout(300000, () => r.destroy(new Error(`${method} ${path}: no answer in 5 minutes`)));
    r.end(data);
  });
}
const author = (method, path, body) => call(method, `/api/authoring/v1${path}`, { body });
const page = path => call('GET', path, { raw: true });
/** A page the host must answer from its page cache: a rendered one would pass for a slow hit. */
const kept = path => call('GET', path, { raw: true, look: h => { if (h['x-aronia-cache'] !== 'hit') throw new Error(`${path} was not answered from the page cache`); } });
function upload(buffer, name) {
  const boundary = '----aroniaperf';
  return call('POST', '/api/authoring/v1/uploads', { headers: { 'content-type': `multipart/form-data; boundary=${boundary}` }, body: Buffer.concat([
    Buffer.from(`--${boundary}\r\nContent-Disposition: form-data; name="file"; filename="${name}"\r\nContent-Type: application/octet-stream\r\n\r\n`), buffer, Buffer.from(`\r\n--${boundary}--\r\n`)]) });
}

// --- containers ----------------------------------------------------------------------------------------------------
const hostName = `${env.PERF_CONTAINER}-host`, pgName = `${env.PERF_CONTAINER}-pg`;
/** Runs a container on its share of the machine; the limits hold for everything in it. */
function container(name, { cores, share = 1, memory, mounts = [], set = {}, image: what, command = [], options: extra = [] }) {
  spawnSync(cli, ['rm', '-f', '-v', name]);
  execFileSync(cli, ['run', '-d', '--name', name, '--network', 'host', ...(memory ? ['--memory', `${memory}m`, '--memory-swap', `${memory}m`] : []),
    ...(cores ? ['--cpus', String(cores * share)] : []),
    ...mounts.flatMap(m => ['-v', m]), ...Object.entries(set).flatMap(([k, v]) => ['-e', `${k}=${v}`]), ...extra, what,
    // A quota alone leaves every core visible to what runs in it, which then starts threads and keeps memory for each. (Rootless
    // podman has no cpuset to give.)
    ...(cores ? ['taskset', '-c', `0-${cores - 1}`] : []), ...command], { stdio: ['ignore', 'ignore', 'pipe'] });
  return { name, ...cgroup(name) };
}
const inspect = name => JSON.parse(execFileSync(cli, ['inspect', name], { encoding: 'utf8' }))[0];
/** Where the kernel accounts for a container, read from outside so that measuring costs the container nothing. */
function cgroup(name) {
  const { Pid, StartedAt, CgroupPath } = inspect(name).State;
  const path = CgroupPath || readFileSync(`/proc/${Pid}/cgroup`, 'utf8').trim().split('\n').find(l => l.startsWith('0::')).slice(3);
  // In a toolbox the machine's own file system is under /run/host.
  const at = ['/sys/fs/cgroup', '/run/host/sys/fs/cgroup'].map(r => r + path).find(p => existsSync(`${p}/memory.stat`));
  if (!at) throw new Error(`no cgroup v2 accounting for the container at ${path}`);
  return { startedAt: Date.parse(StartedAt), path: at };
}
const stats = text => Object.fromEntries(text.trim().split('\n').map(l => { const [k, v] = l.split(' '); return [k, +v]; }));
/** Memory the kernel can't take back, in MB: the heaps, and the code .NET compiled or Postgres' buffers (shared memory). The rest is files. */
const needed = c => { const s = stats(readFileSync(`${c.path}/memory.stat`, 'utf8')); return (s.anon + s.shmem) / 1048576; };
const cpuMs = c => stats(readFileSync(`${c.path}/cpu.stat`, 'utf8')).usage_usec / 1000;

function probe(command = 'read') {
  return new Promise((done, failed) => {
    let text = '';
    const socket = net.connect(probePort, '127.0.0.1', () => socket.write(`${command}\n`));
    socket.on('data', d => { text += d; }).on('error', failed).on('close', () => { try { done(JSON.parse(text)); } catch (e) { failed(e); } });
  });
}
const sql = text => execFileSync(cli, ['exec', pgName, 'psql', '-h', '127.0.0.1', '-p', String(pgPort), '-U', 'postgres', 'aronia', '-Atc', text], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] }).trim();
/** Statements Postgres ran and the time it took, the harness's own left out. */
const statements = () => { const [n, t] = sql("SELECT coalesce(sum(calls), 0), coalesce(sum(total_exec_time + total_plan_time), 0) FROM pg_stat_statements WHERE query NOT LIKE '%pg_stat_statements%'").split('|'); return { n: +n, ms: +t }; };
/** Backends the host has open, plus the one psql is asking from. */
const backends = () => +sql("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND backend_type = 'client backend'");

// --- one profile's machine -----------------------------------------------------------------------------------------
async function machine(name, index, counting) {
  const slow = name.endsWith('-slow'), p = profiles[name.replace(/-slow$/, '')], share = slow ? 0.4 : 1, data = join(work, `data-${name}-${index}`);
  mkdirSync(join(data, 'blobs'), { recursive: true });
  const m = { name, p, share, data, postgres: null, host: null };
  if (p.storage === 'postgres') {
    m.postgres = container(pgName, { cores: p.cores, share, memory: counting ? null : p.postgres, image: 'docker.io/library/postgres:18', set: { POSTGRES_PASSWORD: 'postgres', POSTGRES_DB: 'aronia' },
      options: ['--entrypoint', ''],
      command: ['docker-entrypoint.sh', 'postgres', '-p', String(pgPort), '-c', 'listen_addresses=127.0.0.1', '-c', 'shared_preload_libraries=pg_stat_statements', ...(env.PERF_POSTGRES ?? '').split(' ').filter(Boolean).flatMap(o => ['-c', o])] });
    for (let i = 0; ; i++) { try { sql('CREATE EXTENSION IF NOT EXISTS pg_stat_statements'); break; } catch (e) { if (i > 150) throw e; await sleep(200); } }
  }
  const connections = env.PERF_CONNECTIONS ?? p.connections;
  const connection = folder => p.storage === 'postgres' ? `Host=127.0.0.1;Port=${pgPort};Database=aronia;Username=postgres;Password=postgres${connections ? `;Maximum Pool Size=${connections}` : ''}` : `Data Source=${folder}/aronia.db`;
  const settings = folder => ({ ASPNETCORE_ENVIRONMENT: 'Production', ConnectionStrings__aronia: connection(folder), Blobs__Root: `${folder}/blobs`, Aronia__Media__StagingDirectory: `${folder}/staging`,
    Aronia__Identity__Issuer: base, Aronia__Sites__main__Origin: base, Aronia__RateLimits__Enabled: 'false', Aronia__Access__Grants__perf__User: 'perf@example.com', Aronia__Access__Grants__perf__Roles__0: 'admin',
    Logging__LogLevel__Default: 'Warning', DOTNET_hostBuilder__reloadConfigOnChange: 'false' });
  const made = spawnSync('dotnet', [env.PERF_BOOTSTRAP_DLL, 'bootstrap-token', 'perf@example.com', 'perf', 'admin', 'content:read', 'content:write', 'content:publish', 'content:delete'],
    { cwd: env.PERF_BOOTSTRAP, env: { ...env, ...settings(data) }, encoding: 'utf8' });
  token = made.stdout.split('\n').findLast(l => l.startsWith('aru_'));
  if (!token) throw new Error(`no token: ${made.stdout}${made.stderr}`);

  // With more cores than one .NET changes how many heaps it has as it runs, and its count of what was allocated loses the heaps it
  // drops. The round that counts allocations keeps their number, which takes more memory: it has no limit, and only its allocations
  // are used.
  const tuning = Object.fromEntries((env.PERF_DOTNET ?? '').split(' ').filter(Boolean).map(s => s.split('=')));
  if (counting) tuning.DOTNET_GCDynamicAdaptationMode = '0';
  /** Starts the host anew on the same data; how long until it was ready, from when its process started. */
  m.start = async (more = {}) => {
    // container() removes the host before it; keep what that one logged.
    if (m.host) m.earlier = (m.earlier ?? '') + m.logs() + '\n--- the host started again ---\n';
    m.host = container(hostName, { cores: p.cores, share, memory: counting ? null : p.host, image, options: ['--user', '0', '-w', '/app'],
      mounts: [`${env.PERF_APP}:/app:ro,z`, `${env.PERF_PROBE}:/probe:ro,z`, `${data}:/data:z`],
      set: { ...settings('/data'), ASPNETCORE_URLS: base, DOTNET_STARTUP_HOOKS: '/probe/Aronia.Perf.Probe.dll', ARONIA_PERF_PROBE_PORT: probePort, ...tuning, ...more }, command: ['dotnet', env.PERF_DLL] });
    for (;;) {
      try { await call('GET', '/health/ready', { raw: true }); break; } catch { }
      if (!inspect(hostName).State.Running) throw Object.assign(new Error(`the host ended at its start: ${m.logs().slice(-600)}`), { action: true });
      await sleep(10);
    }
    return Date.now() - m.host.startedAt;
  };
  m.logs = (of = hostName) => { const r = spawnSync(cli, ['logs', of], { encoding: 'utf8' }); return (r.stdout ?? '') + (r.stderr ?? ''); };
  m.stop = () => { spawnSync(cli, ['stop', '-t', '30', hostName]); agent.destroy(); };
  // A child process the kernel ends (one of Postgres' connections) doesn't end its container.
  const oom = c => { try { return stats(readFileSync(`${c.path}/memory.events`, 'utf8')).oom_kill > 0; } catch { return false; } };
  m.watchdog = setInterval(() => { if (m.host && oom(m.host)) m.outOfMemory = 'the host'; else if (m.postgres && oom(m.postgres)) m.outOfMemory = 'Postgres'; }, 100);
  m.killed = () => { try { const s = inspect(hostName).State; if (s.OOMKilled || s.ExitCode === 137) m.outOfMemory ??= 'the host'; } catch { } return m.outOfMemory; };
  return m;
}

// --- measuring -----------------------------------------------------------------------------------------------------
const snapshot = async m => ({ cpu: cpuMs(m.host), probe: await probe(), db: m.postgres ? { ...statements(), backends: backends() } : null });
/** Waits until what an action left behind (search documents, webhooks) is done, so it isn't counted as the next one's. */
async function quiet(m, calm = 300, atMost = 15000) {
  for (let waited = 0, still = 0; waited < atMost && still < calm; waited += 100) {
    const before = cpuMs(m.host);
    await sleep(100);
    still = cpuMs(m.host) - before < 5 ? still + 100 : 0;
  }
}
/** Runs one(i) n times, one after the other; pushes the times and what each call took of the host. ready(i) comes before it, unmeasured. */
async function measure(m, into, name, n, one, { before } = {}) {
  if (options.only && !name.includes(options.only) && !name.startsWith('seed')) return;
  const result = into[name] ??= { ms: [], cpuMs: [], allocatedMB: [], statements: [], dbMs: [], connections: [], compiled: [], compileMs: [], peakMB: [], postgresPeakMB: [] };
  const each = before !== undefined;
  m.doing = name;
  await quiet(m);
  let peak = 0, postgresPeak = 0;
  const look = () => { try { peak = Math.max(peak, needed(m.host)); if (m.postgres) postgresPeak = Math.max(postgresPeak, needed(m.postgres)); } catch { } };
  look();
  const watch = setInterval(look, 50);
  try {
    const totals = { cpu: 0, allocated: 0, n: 0, dbMs: 0, connections: 0, compiled: 0, compileMs: 0 };
    const add = (a, b) => {
      totals.cpu += b.cpu - a.cpu; totals.allocated += b.probe.allocated - a.probe.allocated;
      totals.compiled += b.probe.compiled - a.probe.compiled; totals.compileMs += b.probe.compileMs - a.probe.compileMs;
      if (a.db) { totals.n += b.db.n - a.db.n; totals.dbMs += b.db.ms - a.db.ms; totals.connections += b.db.backends - a.db.backends; }
    };
    let from = each ? null : await snapshot(m);
    for (let i = 0; i < n; i++) {
      const ours = async f => { try { return await f(); } catch (e) { e.action = true; throw e; } };
      const given = each ? await ours(() => before(i)) : undefined;
      // What the step before started (search documents, event consumers) belongs to it, not to the call measured.
      if (each) { await quiet(m); from = await snapshot(m); }
      const began = performance.now();
      await ours(() => one(i, given));
      result.ms.push((performance.now() - began));
      if (each) add(from, await snapshot(m));
    }
    if (!each) add(from, await snapshot(m));
    look();
    result.cpuMs.push(totals.cpu / n);
    result.allocatedMB.push(totals.allocated / n / 1048576);
    result.statements.push(m.postgres ? totals.n / n : null);
    result.dbMs.push(m.postgres ? totals.dbMs / n : null);
    result.connections.push(totals.connections / n);
    result.compiled.push(totals.compiled / n);
    result.compileMs.push(totals.compileMs / n);
    result.peakMB.push(peak);
    result.postgresPeakMB.push(m.postgres ? postgresPeak : null);
  } finally { clearInterval(watch); }
}
/** The host doing nothing: its memory, and what it uses a second. */
async function idle(m, into, name) {
  // Some work starts seconds later (renderings in the second format), and belongs to what came before.
  m.doing = name;
  await quiet(m, 5000, 60000);
  const from = await snapshot(m), began = performance.now();
  await sleep(idleSeconds * 1000);
  const to = await snapshot(m), seconds = (performance.now() - began) / 1000;
  (into[name] ??= []).push({ hostMB: needed(m.host), postgresMB: m.postgres ? needed(m.postgres) : null, cpuMsPerSecond: (to.cpu - from.cpu) / seconds, allocatedKBPerSecond: (to.probe.allocated - from.probe.allocated) / seconds / 1024,
    statementsPerSecond: m.postgres ? (to.db.n - from.db.n) / seconds : null, heapMB: (await probe('collect')).heap / 1048576 });
}

/** Asks for the pages until each comes from the page cache, then as often as the host has compiled that path; false if they aren't kept. */
async function fillPageCache(paths) {
  for (const path of paths) {
    for (let i = 0, hit = false; !hit; i++) {
      if (i === 20) return false;
      if (i > 1) await sleep(50);
      await call('GET', path, { raw: true, look: h => { hit = h['x-aronia-cache'] === 'hit'; } });
    }
  }
  for (let i = 0; i < 500; i++) await page(paths[i % paths.length]);
  return true;
}

// --- the actions ---------------------------------------------------------------------------------------------------
function aronia(dir, ...args) {
  return new Promise((done, failed) => {
    let out = '', err = '';
    const child = spawn('dotnet', [join(env.PERF_CLI, 'aronia.dll'), '--env', base, '--json', ...args], { cwd: dir, env: { ...env, ARONIA_TOKEN: token, ARONIA_CONFIG_DIR: join(work, 'cli'), ARONIA_AGENT: '0', CLAUDECODE: '' } });
    child.stdout.on('data', d => { out += d; });
    child.stderr.on('data', d => { err += d; });
    child.on('error', failed).on('exit', code => {
      if (code) return failed(new Error(`aronia ${args.join(' ')}: ${(out + err).slice(-800)}`));
      done(JSON.parse(out).data);
    });
  });
}
const idOf = e => e.id ?? e.entry?.id ?? e.sys?.id;
const changesetOf = r => r.id ?? r.changeset.id;

async function roundOf(m, into, memory, index, skipped) {
  // An earlier release (scripts/perf/release.sh) is measured in what it has. For the code being worked on, a missing feature is a failure.
  const time = async (name, n, one, more) => {
    if (env.PERF_HEADLESS && name.startsWith('site:')) return;
    try { await measure(m, into, name, n, one, more); } catch (e) {
      if (!env.PERF_EARLIER || !/isn't a parameter|nothing found for/.test(e.message)) throw e;
      delete into[name];
      skipped.add(name);
      console.log(`  not in this release: "${name}"`);
    }
  };
  const dir = join(m.data, 'project');
  let site = null;
  if (project) { cpSync(join(project, 'aronia.json'), join(dir, 'aronia.json')); cpSync(join(project, 'seed'), join(dir, 'seed'), { recursive: true }); } else site = writeProject(dir, base);

  await m.start();
  await idle(m, memory, 'started, empty');

  // The seed, from the terminal. A person there also waits for the dry run the CLI shows before it asks.
  await time('seed, first', 1, () => aronia(dir, 'seed'));
  const outcomes = result => new Set(result.steps.map(s => s.outcome));
  if (more) {
    const plans = morePlans(more);
    await time('seed, 250 more pages', plans.length, i => author('POST', '/plans/apply', { plan: plans[i] }));
  }
  await time('seed, nothing changed', 5, async () => { const r = await aronia(dir, 'seed'); if (outcomes(r).size !== 1 || !outcomes(r).has('unchanged')) throw new Error(`an unchanged seed did ${[...outcomes(r)]}`); });
  await time('seed, nothing changed, dry run', 3, () => aronia(dir, 'seed', '--dry-run'));
  if (site) await time('seed, one change', 3, async () => { const r = await aronia(dir, 'seed'); if (!outcomes(r).has('updated')) throw new Error('the change was not seeded'); }, { before: i => site.change(i + 1) });
  await time('export', 2, i => aronia(dir, 'export', '--site', 'main', '--out', join(m.data, `export-${i}`)));

  // Entries to work on: pages with an address and a line of text to edit, whatever the model.
  const found = [];
  for (let cursor = ''; found.length < 60;) {
    const r = await author('GET', `/entries?site=main&status=published&limit=100${cursor && `&cursor=${encodeURIComponent(cursor)}`}`);
    for (const e of r.items) {
      const { entry } = await author('GET', `/entries/${idOf(e)}`).then(x => ({ entry: x.entry ?? x })), field = ['summary', 'description', 'lead', 'heading', 'title'].find(f => typeof entry.fields?.[f] === 'string');
      if (field && entry.sys?.url && new URL(entry.sys.url, base).pathname !== '/') found.push({ id: idOf(e), field, path: new URL(entry.sys.url, base).pathname });
      if (found.length >= 60) break;
    }
    cursor = r.next ?? r.nextCursor ?? r.page?.next ?? '';
    if (!cursor) break;
  }
  if (found.length < 3) throw new Error(`only ${found.length} pages to work on`);
  const at = i => found[i % found.length], edit = (e, changeset) => author('PATCH', `/entries/${e.id}`, { ...(changeset ? { changeset } : {}), set: { [e.field]: sentence(8) } });
  reseed(100 + index);

  // An answer with nothing in it would be quick and say nothing.
  const some = async answer => { const r = await answer; if (!r.items.length) throw new Error('an empty answer was measured'); };
  const titles = (await author('GET', '/entries?site=main&status=published&limit=50')).items.map(e => /\p{L}{4,}/u.exec(e.title ?? e.sys?.title ?? '')?.[0]).filter(Boolean);
  await time('admin: a list', 20, () => some(author('GET', '/entries?site=main&sort=-updatedAt&limit=50')));
  await time('admin: the tree', 20, () => some(author('GET', '/sites/main/tree?limit=100')));
  // The search documents follow what was written, behind it; after thousands of pages it takes them a while.
  for (let i = 0; !(await author('GET', `/entries/search?q=${encodeURIComponent(titles.at(-1))}&limit=1`)).items.length || !(await call('GET', `/api/query/v1/search?site=main&limit=1&q=${encodeURIComponent(titles.at(-1))}`)).items.length; i++) { if (i > 240) throw new Error("search didn't catch up"); await sleep(500); }
  await time('admin: search', 20, i => some(author('GET', `/entries/search?q=${encodeURIComponent(titles[i % titles.length])}&limit=20`)));
  await time('editor: open', 20, async i => { await author('GET', `/entries/${at(i).id}`); await author('POST', `/entries/${at(i).id}/leases`, {}); });
  await time('editor: autosave', 40, i => edit(at(Math.floor(i / 10))));
  await time('editor: publish', 10, i => author('POST', `/entries/${at(i).id}/publish`, {}), { before: i => edit(at(i)) });
  await time('publish 50 pages', 3, (i, id) => author('POST', `/changesets/${id}/publish`, {}), { before: async i => {
    const id = changesetOf(await author('POST', '/changesets', { title: `Fifty, ${i}` }));
    for (const e of found.slice(0, 50)) await edit(e, id);
    return id;
  } });

  await time('site: a page', 60, i => page(at(i).path));
  await time('site: the front page', 20, () => page('/'));
  await time('api: resolve a page', 60, i => call('GET', `/api/query/v1/sites/main/resolve?path=${encodeURIComponent(at(i).path)}`));
  await time('api: search', 20, i => some(call('GET', `/api/query/v1/search?site=main&limit=20&q=${encodeURIComponent(titles[i % titles.length])}`)));
  // Documentation: 40 long texts with code full of markup, searched as a visitor types (the last word a prefix), eight hits a time with
  // snippets, as a site's search box asks. Every word is in every article's text, so each search has more hits than it shows.
  if (site && (!options.only || 'api: search as you type, with snippets'.includes(options.only))) {
    for (const plan of longDocuments(40)) await author('POST', '/plans/apply', { plan });
    for (let i = 0; (await call('GET', '/api/query/v1/search?site=main&limit=50&q=manual')).items.length < 40; i++) { if (i > 240) throw new Error("search didn't catch up"); await sleep(500); }
    const typed = ['har', 'harbour lan', 'copper si', 'window mark', 'river forest ca', 'summer bicy', 'paper', 'winter garden wi'];
    const whole = ['harbour', 'copper', 'window', 'river forest', 'summer', 'paper', 'winter garden', 'harbour paper'];
    const search = (i, more, of = typed) => call('GET', `/api/query/v1/search?site=main&limit=8${more}&q=${encodeURIComponent(of[i % of.length])}`).then(r => { if (!r.items.length) throw new Error(`nothing found for "${of[i % of.length]}"`); });
    await time('api: search as you type', 20, i => search(i, '&prefix=true'));
    await time('api: search with snippets', 20, i => search(i, '&prefix=true&snippet=true'));
    await time('api: search with snippets, titles only', 20, i => search(i, '&prefix=true&snippet=true&select=sys'));
    await time('api: search with snippets, whole words', 20, i => search(i, '&snippet=true', whole));
  }
  await time('site: 1 000 pages, 16 at once', 1, async () => { let n = 0; await Promise.all(Array.from({ length: 16 }, async () => { while (n < 1000) await page(at(n++).path); })); });

  const photos = Array.from({ length: 2 }, (_, i) => png(4000, 3000, 10 * index + i + 3)), blobs = [];
  await time('image: upload 12 megapixels', photos.length, async i => { const u = await upload(photos[i], `photo-${i}.png`); blobs.push(u.sha256 ?? u.blob.sha256); });
  if (site && blobs.length) {
    const hero = async blob => {
      const picture = (await author('POST', '/entries', { type: 'image', site: 'main', fields: { blob: { sha256: blob }, alt: 'A picture' } })).entry.id;
      await author('POST', `/entries/${picture}/publish`, {});
      const article = (await author('GET', '/entries?site=main&type=article&limit=1')).items.map(idOf)[0];
      await author('PATCH', `/entries/${article}`, { set: { hero: picture } });
      await author('POST', `/entries/${article}/publish`, {});
      return Object.values((await call('GET', `/api/query/v1/entries/${article}?site=main&select=hero:card`)).fields.hero.presets);
    };
    await time('image: first rendering', blobs.length, async (i, urls) => { const u = new URL(urls[0], base); await page(u.pathname + u.search); }, { before: i => hero(blobs[i]) });
  }
  await idle(m, memory, 'after the work');
  m.stop();

  const started = into['start'] ??= { ms: [], cpuMs: [], allocatedMB: [], statements: [], dbMs: [], connections: [], compiled: [], compileMs: [], peakMB: [], postgresPeakMB: [] };
  const db = m.postgres ? { ...statements(), backends: backends() } : null;
  started.ms.push(await m.start());
  const after = await snapshot(m);
  started.cpuMs.push(after.cpu); started.allocatedMB.push(after.probe.allocated / 1048576); started.statements.push(db && after.db.n - db.n); started.dbMs.push(db && after.db.ms - db.ms);
  started.connections.push(db && after.db.backends - db.backends); started.compiled.push(after.probe.compiled); started.compileMs.push(after.probe.compileMs);
  started.peakMB.push(needed(m.host)); started.postgresPeakMB.push(m.postgres ? needed(m.postgres) : null);
  await time('site: first page after a start', 1, () => page('/'));
  m.stop();

  // The same pages with the page cache on, which everything above is without. A host of its own, so nothing else is measured with it.
  const cached = ['site: a page, cached', 'site: the front page, cached', 'site: 1 000 pages, 16 at once, cached'];
  if (env.PERF_HEADLESS || (options.only && !cached.some(n => n.includes(options.only)))) return;
  m.doing = 'filling the page cache';
  await m.start({ Aronia__PageCache__Megabytes: 32 });
  if (await fillPageCache(['/', ...new Set(found.map(e => e.path))])) {
    await time(cached[0], 60, i => kept(at(i).path));
    await time(cached[1], 20, () => kept('/'));
    await time(cached[2], 5, async () => { let n = 0; await Promise.all(Array.from({ length: 16 }, async () => { while (n < 1000) await kept(at(n++).path); })); });
  } else {
    // A release from before the cache, or a project whose pages are each visitor's own.
    if (!env.PERF_EARLIER && !project) throw Object.assign(new Error('the page cache keeps no pages'), { action: true });
    for (const n of cached) skipped.add(n);
    console.log('  no page cache here: without the cached pages');
  }
  m.stop();
}

// --- run -----------------------------------------------------------------------------------------------------------
const git = (...a) => spawnSync('git', ['-C', root, ...a], { encoding: 'utf8' }).stdout.trim();
const dirty = git('status', '--porcelain', '--untracked-files=no', '--', 'src', 'samples', 'Directory.Packages.props') !== '';
const about = { ...(env.PERF_RELEASE ? { release: env.PERF_RELEASE } : {}), commit: env.PERF_COMMIT ?? git('rev-parse', '--short=8', 'HEAD') + (dirty ? '+' : ''), time: new Date().toISOString().slice(0, 16) + 'Z', label: options.save ?? null,
  machine: `${cpus()[0].model.trim()}, ${cpus().length} threads, ${Math.round(totalmem() / 2 ** 30)} GB`, size: project ? `project ${basename(project)}` : options.size, ...(more ? { pages: more } : {}), rounds: +options.rounds, dotnet: env.PERF_DOTNET || null, postgres: env.PERF_POSTGRES || null };
let failed = false, broken = false;
const written = [];
for (const name of names) {
  const into = {}, memory = {}, p = profiles[name.replace(/-slow$/, '')];
  const failures = [], skipped = new Set();
  console.log(`\n== ${name}: ${p.storage}, ${p.cores ? `${p.cores} core(s)${name.endsWith('-slow') ? ' at 40 %' : ''}, ${p.host} MB${p.postgres ? ` and ${p.postgres} MB for Postgres` : ''}` : 'no limits'}`);
  // One more round for the allocations where .NET's own count needs one (machine() says why).
  const counts = p.cores === 1 ? 0 : 1, counted = {};
  for (let i = 0; i < +options.rounds + counts; i++) {
    const counting = i < counts;
    let m = null;
    try {
      m = await machine(name, i, counting);
      await roundOf(m, counting ? counted : into, counting ? {} : memory, i, skipped);
      if (m.outOfMemory) throw new Error('out of memory');
      console.log(`  ${counting ? 'the round for allocations' : `round ${i + 1 - counts} of ${options.rounds}`} done`);
    } catch (e) {
      const out = m?.killed();
      failures.push(`${counting ? 'the round for allocations' : `round ${i + 1 - counts}`}, at "${m?.doing ?? 'the start'}": ${out ? `${out} was killed for memory` : e.message.split('\n')[0].slice(0, 600)}`);
      console.log(`  ${p.mayFail ? 'failed' : 'FAILED'}, ${failures.at(-1)}`);
      // Only a call measured failing, or memory running out, says something about Aronia; anything else is the harness's.
      if (!out && !e.action) broken = true;
      else if (!p.mayFail) failed = true;
    }
    clearInterval(m?.watchdog);
    if (m?.host) writeFileSync(join(work, `host-${name}-${i}.log`), (m.earlier ?? '') + m.logs());
    if (m?.postgres) writeFileSync(join(work, `postgres-${name}-${i}.log`), m.logs(pgName));
    spawnSync(cli, ['rm', '-f', '-v', hostName, pgName]);
    agent.destroy();
  }
  if (counts) for (const [what, r] of Object.entries(into)) r.allocatedMB = counted[what]?.allocatedMB ?? [];
  // Times are of every round's calls together; the rest is the median of the rounds.
  const actions = Object.fromEntries(Object.entries(into).filter(([, r]) => r.ms.length).map(([what, r]) => [what, { n: r.ms.length, p50: round(quantile(r.ms, 0.5), 2), p95: r.ms.length >= 20 ? round(quantile(r.ms, 0.95), 2) : null,
    cpuMs: round(median(r.cpuMs), 2), allocatedMB: round(median(r.allocatedMB), 3), statements: round(median(r.statements)), dbMs: round(median(r.dbMs), 2),
    connections: round(median(r.connections)), compiled: round(median(r.compiled)), compileMs: round(median(r.compileMs), 2),
    peakMB: round(median(r.peakMB), 0), postgresPeakMB: round(median(r.postgresPeakMB), 0) }]));
  const settled = Object.fromEntries(Object.entries(memory).map(([what, rounds]) => [what, Object.fromEntries(Object.keys(rounds[0]).map(k => [k, round(median(rounds.map(r => r[k])))]))]));
  const result = { ...about, profile: name, limits: { ...p, mayFail: undefined }, failures, ...(skipped.size ? { skipped: [...skipped] } : {}), actions, memory: settled };
  const file = join(work, `${name}.json`);
  writeFileSync(file, JSON.stringify(result, null, 1) + '\n');
  written.push(result);
  console.log(table(result));
}
writeFileSync(join(work, 'summary.md'), `# What everyday work takes\n\n${row(about)}\n${written.map(r => `\n## ${r.profile}\n\n${table(r)}`).join('\n')}`);
if (options.save) console.log(`Saved ${save(written).join(', ')}`);
console.log(`\n${work}`);
process.exit(broken ? 2 : failed ? 1 : 0);
