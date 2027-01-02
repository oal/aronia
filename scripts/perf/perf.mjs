// The measurements of scripts/perf/perf.sh, which says how to run them; docs/perf/actions.md says what each action is.
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import { cpSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import http from 'node:http';
import net from 'node:net';
import { cpus, totalmem } from 'node:os';
import { basename, join } from 'node:path';
import { allArticles, articlesWithTag, changedHeading, draftText, drafts, dress, frontPageFor, largePlans, listing, png, reseed, searchWordCounts, searchWords, sentence, siteHash, tagIds, workedPages, writeProject } from './content.mjs';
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

/** A profile name with its optional -large and -slow suffixes: the large site is the small site plus 4 800 pages, always one round. */
const parseProfile = name => {
  let rest = name, slow = false, large = false;
  if (rest.endsWith('-slow')) { slow = true; rest = rest.slice(0, -5); }
  if (rest.endsWith('-large')) { large = true; rest = rest.slice(0, -6); }
  return { slow, large, base: rest };
};
const largePages = 4800;

// --- arguments -----------------------------------------------------------------------------------------------------
const options = { rounds: '3' }, names = [];
for (let i = 2; i < process.argv.length; i++) {
  const a = process.argv[i];
  if (a.startsWith('--')) options[a.slice(2)] = process.argv[++i]; else names.push(a);
}
const stop = text => { console.error(text); process.exit(2); };
for (const o of Object.keys(options)) if (!['rounds', 'project', 'save', 'only'].includes(o)) stop(`There is no option --${o}.`);
if (!(+options.rounds >= 1)) stop('--rounds is a number.');
if (names.length === 0) names.push('tiny', 'small', 'vps', 'vps-large', 'desktop');
for (const n of names) if (!profiles[parseProfile(n).base]) stop(`There is no profile ${n}: ${Object.keys(profiles).join(', ')}, each also with -large and -slow.`);
const project = env.PERF_PROJECT || null;
if (project && names.some(n => parseProfile(n).large)) stop('-large is for the pinned site, not --project.');

const pinned = JSON.parse(readFileSync(join(root, 'scripts/perf/site/pinned.json'), 'utf8'));
if (!project) {
  const hash = siteHash();
  if (hash !== pinned.hash) stop(`The benchmark site has changed (its hash is ${hash}, scripts/perf/site/pinned.json has ${pinned.hash}).`);
}
const siteVersion = project ? 'project' : pinned.version;

// --- small things --------------------------------------------------------------------------------------------------
const sleep = t => new Promise(r => setTimeout(r, t));
const round = (n, digits = 1) => n === null || n === undefined || Number.isNaN(n) ? null : +n.toFixed(digits);
const quantile = (values, q) => { const s = [...values].sort((a, b) => a - b); return s.length ? s[Math.min(s.length - 1, Math.floor(s.length * q))] : null; };
const median = values => quantile(values.filter(v => v !== null && v !== undefined), 0.5);
const text = buffer => Buffer.isBuffer(buffer) ? buffer.toString('utf8') : String(buffer ?? '');
const decode = html => html.replaceAll('&amp;', '&').replaceAll('&quot;', '"').replaceAll('&#x27;', "'")
  .replaceAll('&#39;', "'").replaceAll('&lt;', '<').replaceAll('&gt;', '>');
const agent = new http.Agent({ keepAlive: true, maxSockets: 64 });
let token = '';

/** One request, whose status must be the one expected. An unexpected status is an error with the status and body kept. */
function call(method, path, { body, headers = {}, raw, look, status = 200 } = {}) {
  return new Promise((done, failed) => {
    const data = body === undefined ? undefined : Buffer.isBuffer(body) ? body : JSON.stringify(body);
    const r = http.request(base + path, { method, agent, headers: { ...(path.startsWith('/api/authoring') ? { authorization: `Bearer ${token}` } : {}),
      ...(data ? { 'content-type': 'application/json', 'content-length': Buffer.byteLength(data) } : {}), ...headers } }, answer => {
      const chunks = [];
      answer.on('data', c => chunks.push(c)).on('error', failed).on('end', () => {
        const buffer = Buffer.concat(chunks), bodyText = buffer.toString('utf8');
        if (answer.statusCode !== status) {
          const error = new Error(`${method} ${path}: ${answer.statusCode}, expected ${status}${bodyText ? ` ${bodyText.slice(0, 400)}` : ''}`);
          error.status = answer.statusCode;
          error.body = bodyText;
          return failed(error);
        }
        try { look?.(answer.headers, bodyText); } catch (e) { return failed(e); }
        if (raw) return done(buffer);
        if (!buffer.length) return done(null);
        try { done(JSON.parse(bodyText)); } catch (e) { failed(e); }
      });
    });
    r.on('error', failed);
    r.setTimeout(300000, () => r.destroy(new Error(`${method} ${path}: no answer in 5 minutes`)));
    r.end(data);
  });
}
const author = (method, path, body, options) => call(method, `/api/authoring/v1${path}`, { body, ...options });
const page = path => call('GET', path, { raw: true });
/** A page the host must answer from its page cache: a rendered one would pass for a slow hit. */
const kept = path => call('GET', path, { raw: true, look: h => { if (h['x-aronia-cache'] !== 'hit') throw new Error(`${path} was not answered from the page cache`); } });
function upload(buffer, name) {
  const boundary = '----aroniaperf';
  return call('POST', '/api/authoring/v1/uploads', { status: 201, headers: { 'content-type': `multipart/form-data; boundary=${boundary}` }, body: Buffer.concat([
    Buffer.from(`--${boundary}\r\nContent-Disposition: form-data; name="file"; filename="${name}"\r\nContent-Type: application/octet-stream\r\n\r\n`), buffer, Buffer.from(`\r\n--${boundary}--\r\n`)]) });
}

/** The cards of a listing page, as hrefs, and with their titles. */
const cardsHtml = html => {
  const match = /<ul class="cards">([\s\S]*?)<\/ul>/.exec(html);
  if (!match) throw new Error('the listing page has no cards');
  return match[1];
};
const cardLinks = html => [...cardsHtml(html).matchAll(/<a href="([^"]+)"/g)].map(m => decode(m[1]));
const cardTitles = html => [...cardsHtml(html).matchAll(/<a href="([^"]+)"[^>]*>([^<]*)<\/a>/g)].map(m => ({ href: decode(m[1]), title: decode(m[2]).trim() }));
const withSlot = (path, slot) => {
  const mark = path.indexOf('?'), query = new URLSearchParams(mark < 0 ? '' : path.slice(mark + 1));
  query.set('aronia_slot', slot);
  return `${mark < 0 ? path : path.slice(0, mark)}?${query}`;
};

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
  const { slow, large } = parseProfile(name), p = profiles[parseProfile(name).base], share = slow ? 0.4 : 1, data = join(work, `data-${name}-${index}`);
  mkdirSync(join(data, 'blobs'), { recursive: true });
  const m = { name, p, large, share, data, postgres: null, host: null };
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
async function measure(m, into, name, n, one, { before, warm = false } = {}) {
  if (options.only && !name.includes(options.only) && !name.startsWith('seed')) return;
  const result = into[name] ??= { ms: [], cpuMs: [], allocatedMB: [], statements: [], dbMs: [], connections: [], compiled: [], compileMs: [], peakMB: [], postgresPeakMB: [] };
  const each = before !== undefined;
  m.doing = name;
  const ours = async f => { try { return await f(); } catch (e) { e.action = true; throw e; } };
  // Reads are run until a batch of 20 compiles fewer than 5 methods, so what is measured isn't the JIT's first path.
  if (warm) {
    for (let batch = 0; batch < 15; batch++) {
      const from = await probe();
      for (let i = 0; i < 20; i++) await ours(() => one(i));
      const to = await probe();
      if (to.compiled - from.compiled < 5) break;
      if (batch < 14) await sleep(200);
    }
  }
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

const seedChanges = 3;

async function roundOf(m, into, memory, index, skipped) {
  const large = m.large, frontPage = frontPageFor(large ? 'large' : 'small');
  const leaveOut = (name, reason) => { if (skipped.has(name)) return; skipped.add(name); console.log(`  not in this run: "${name}" (${reason})`); };
  const run = async (name, n, one, { warm = false, before, verify, verifyAfter } = {}) => {
    if (options.only && !name.includes(options.only) && !name.startsWith('seed')) return;
    m.doing = name;
    if (verify) await verify();
    await measure(m, into, name, n, one, { before, warm });
    if (verifyAfter) await verifyAfter();
  };
  const some = async answer => { const r = await answer; if (!r?.items?.length) throw new Error('an empty answer was measured'); return r; };

  const dir = join(m.data, 'project');
  let seed = null;
  if (project) { cpSync(join(project, 'aronia.json'), join(dir, 'aronia.json')); cpSync(join(project, 'seed'), join(dir, 'seed'), { recursive: true }); } else seed = writeProject(dir, base);

  await m.start();
  await idle(m, memory, 'started, empty');

  // The seed, from the terminal. A person there also waits for the dry run the CLI shows before it asks.
  await run('seed, first', 1, () => aronia(dir, 'seed').then(r => {
    if (!r.steps?.every(s => s.outcome === 'created' || s.outcome === 'updated')) throw new Error('the first seed left a step unchanged');
    return r;
  }));
  if (large) {
    for (const name of ['seed, nothing changed, dry run', 'image: upload 12 megapixels', 'image: first rendering',
      'site: a page, cached', 'site: the front page, cached', 'site: 1 000 pages, 16 at once, cached']) leaveOut(name, 'the -large profile leaves it out');
    const plans = largePlans();
    await run('seed, 4 800 more pages', plans.length, i => author('POST', '/plans/apply', { plan: plans[i] }).then(r => {
      if (r.steps?.length !== plans[i].steps.length) throw new Error('the large plan did not apply every step');
      return r;
    }));
  }
  await run('seed, nothing changed', 5, () => aronia(dir, 'seed').then(r => {
    const outcomes = new Set(r.steps.map(s => s.outcome));
    if (outcomes.size !== 1 || !outcomes.has('unchanged')) throw new Error(`an unchanged seed did ${[...outcomes]}`);
    return r;
  }));
  if (!large) await run('seed, nothing changed, dry run', 3, () => aronia(dir, 'seed', '--dry-run'));
  if (seed) {
    await run('seed, one change', seedChanges, () => aronia(dir, 'seed').then(r => {
      if (!r.steps.some(s => s.outcome === 'updated')) throw new Error('the change was not seeded');
      return r;
    }), { before: i => seed.change(i + 1) });
  } else {
    leaveOut('seed, one change', 'a project has no pinned seed to change');
  }
  await run('export', large ? 1 : 2, i => aronia(dir, 'export', '--site', 'main', '--out', join(m.data, `export-${i}`)));

  // History, moved slugs, shared drafts and an open changeset: after the seed actions, so they find nothing changed.
  if (seed) {
    m.doing = 'dress';
    const dressed = dress(large ? 'large' : 'small');
    for (const plan of dressed.plans) await author('POST', '/plans/apply', { plan });
    for (const patch of dressed.patches) await author('PATCH', `/entries/${patch.id}`, { set: { summary: patch.set.summary } });
  }

  // Entries to work on: for the pinned site, articles 20 to 79 with the ids of the plan's namespace; for a project, what it has.
  let found = [];
  if (seed) {
    found = workedPages.map(p => ({ id: p.id, field: 'summary', path: p.path, heading: p.heading }));
  } else {
    for (let cursor = ''; found.length < 60;) {
      const r = await author('GET', `/entries?site=main&status=published&limit=100${cursor && `&cursor=${encodeURIComponent(cursor)}`}`);
      for (const e of r.items) {
        const entry = await author('GET', `/entries/${idOf(e)}`).then(x => x.entry ?? x);
        const field = ['summary', 'description', 'lead', 'heading', 'title'].find(f => typeof entry.fields?.[f] === 'string');
        if (field && entry.sys?.url && new URL(entry.sys.url, base).pathname !== '/') {
          found.push({ id: idOf(e), field, path: new URL(entry.sys.url, base).pathname,
            heading: entry.sys?.title ?? entry.fields?.[field] ?? entry.fields?.heading ?? '',
            text: typeof entry.fields?.[field] === 'string' ? entry.fields[field] : '' });
        }
        if (found.length >= 60) break;
      }
      cursor = r.next ?? r.nextCursor ?? r.page?.next ?? '';
      if (!cursor) break;
    }
    if (found.length < 3) throw new Error(`only ${found.length} pages to work on`);
  }
  const at = i => found[i % found.length], edit = (e, changeset) => author('PATCH', `/entries/${e.id}`, { ...(changeset ? { changeset } : {}), set: { [e.field]: sentence(8) } });
  reseed(100 + index);

  // Wait until the search documents follow the seed and dress, so neither their work nor missing answers are measured.
  // A project's search word comes from a searchable field of one of its entries, so its searches have snippets.
  const projectWord = project ? (/\p{L}{4,}/u.exec(found.map(e => e.text).join(' '))?.[0] ?? 'pages') : null;
  const searchList = project ? [{ word: projectWord, count: null }] : Object.values(searchWordCounts()).flat().map(w => ({ word: w.word, count: large ? w.large : w.small }));
  const exactCounts = !project && !env.PERF_EARLIER;
  m.doing = 'waiting for search documents';
  for (let attempt = 0; ; attempt++) {
    let ready = true;
    for (const { word, count } of searchList) {
      const r = await call('GET', `/api/query/v1/search?site=main${project ? '' : '&type=article&locale=en'}&limit=1&q=${encodeURIComponent(word)}${exactCounts ? '&count=exact' : ''}`);
      if (!r.items?.length) ready = false;
      else if (exactCounts && (r.total !== Math.min(count, 1000) || r.totalKind !== (count > 1000 ? 'moreThan' : 'exact'))) ready = false;
    }
    if (!(await author('GET', `/entries/search?q=${encodeURIComponent(searchList[0].word)}&limit=1`)).items?.length) ready = false;
    if (ready) break;
    if (attempt >= 599) throw new Error('the search documents did not catch up in five minutes');
    await sleep(500);
  }

  const adminWords = project ? [projectWord] : searchWords.medium;
  await run('admin: a list', 20, () => some(author('GET', '/entries?site=main&sort=-updatedAt&limit=50')), { warm: true });
  await run('admin: the tree', 20, () => some(author('GET', '/sites/main/tree?limit=100')), { warm: true });
  await run('admin: search', 20, i => some(author('GET', `/entries/search?q=${encodeURIComponent(adminWords[i % adminWords.length])}&limit=20`)), { warm: true });
  await run('editor: open', 20, async i => { await author('GET', `/entries/${at(i).id}`); await author('POST', `/entries/${at(i).id}/leases`, {}); });
  await run('editor: autosave', 40, i => edit(at(Math.floor(i / 10))));
  await run('editor: publish', 10, i => author('POST', `/entries/${at(i).id}/publish`, {}), { before: i => edit(at(i)) });
  await run('publish 50 pages', 3, (i, id) => author('POST', `/changesets/${id}/publish`, {}), { before: async i => {
    const id = changesetOf(await author('POST', '/changesets', { title: `Fifty, ${i}` }, { status: 201 }));
    for (const e of found.slice(0, 50)) await edit(e, id);
    return id;
  } });

  // The site's pages. First view is the first page rendered on this host and must stay so: nothing above renders one.
  // A release from before preview.4, and a project whose host has no Razor front end, can't render them; the current
  // checkout must.
  const noRazor = env.PERF_HEADLESS ? (project ? "the project's host has no Razor front end" : 'the Razor front end came in preview.4') : null;
  if (noRazor && !env.PERF_EARLIER && !project) throw Object.assign(new Error('the published host has no Aronia.Razor.dll; the current checkout must have the Razor front end'), { action: true });
  const siteAction = async (name, n, one, opts = {}) => {
    if (noRazor) { leaveOut(name, noRazor); return; }
    await run(name, n, one, opts);
  };
  const checkWorked = async () => {
    for (const e of found) {
      const html = text(await page(e.path));
      if (!html.includes(e.heading)) throw new Error(`${e.path} does not show its heading "${e.heading}"`);
    }
  };
  // The 60 pages once each, before any page has been rendered on this host, so each is a first render on a host still compiling.
  await siteAction('site: a page, first view', found.length, i => page(at(i).path), { verifyAfter: checkWorked });
  await siteAction('site: a page', 60, i => page(at(i).path), { warm: true, verify: checkWorked });
  await siteAction('site: the front page', 20, () => page('/'), { warm: true, verify: async () => {
    const html = text(await page('/'));
    if (seed) {
      if (!html.includes(frontPage.heading) || !frontPage.latest.every(a => html.includes(a.heading))) throw new Error('the front page does not show its heading and latest articles');
    } else if (!html.trim()) throw new Error('the front page is empty');
  } });
  if (seed) {
    const tagPath = `${listing.path}?tag=${tagIds['tag-0']}`;
    await siteAction('site: a listing by tag', 20, () => page(tagPath), { warm: true, verify: async () => {
      const html = text(await page(tagPath)), expected = articlesWithTag('tag-0', 20, large).map(a => a.path), shown = cardLinks(html);
      if (shown.length !== expected.length || shown.some((href, i) => href !== expected[i])) {
        throw new Error(`the tag listing showed ${shown.length} cards, not the 20 newest with tag-0`);
      }
    } });
    await siteAction('site: a listing by title', 20, () => page(`${listing.path}?sort=title`), { warm: true, verify: async () => {
      const shown = cardTitles(text(await page(`${listing.path}?sort=title`)));
      if (shown.length !== 20) throw new Error(`the title listing showed ${shown.length} cards, not 20`);
      const known = new Map(allArticles(large).map(a => [a.path, a.heading]));
      // The preceding seed action leaves article-7's heading changed.
      const edited = allArticles(large).find(a => a.key === 'article-7');
      known.set(edited.path, changedHeading(seedChanges));
      for (const card of shown) {
        if (known.get(card.href) !== card.title) throw new Error(`the title listing showed ${card.href} as "${card.title}", which is not that article's heading`);
      }
      // Aronia's sort keys order punctuation, spaces included, before letters (preview.21 and later); older releases sort
      // raw titles in the database, whose collation ignores punctuation. Either is sorted by title.
      const sorted = collator => shown.every((card, i) => i === 0 || collator.compare(shown[i - 1].title, card.title) <= 0);
      if (!sorted(new Intl.Collator('en')) && !sorted(new Intl.Collator('en', { ignorePunctuation: true }))) {
        throw new Error(`the title listing is not sorted: "${shown[0].title}" ... "${shown.at(-1).title}"`);
      }
    } });
    // Two pages ahead are asked for unmeasured; the address of the third is what is measured.
    if (noRazor) {
      leaveOut('site: a listing by tag, page 3', noRazor);
    } else if (!options.only || 'site: a listing by tag, page 3'.includes(options.only)) {
      let third = tagPath;
      for (let i = 0; i < 2; i++) {
        const html = text(await page(third)), next = /<a rel="next" href="([^"]*)"/.exec(html);
        if (!next) throw new Error(`no rel="next" on ${third}`);
        const url = new URL(decode(next[1]), base + third);
        third = url.pathname + url.search;
      }
      await run('site: a listing by tag, page 3', 20, () => page(third), { warm: true, verify: async () => {
        const shown = cardLinks(text(await page(third))), tagged = new Set(articlesWithTag('tag-0', 1000, large).map(a => a.path));
        if (shown.length !== 20) throw new Error(`page 3 of the tag listing showed ${shown.length} cards, not 20`);
        for (const href of shown) if (!tagged.has(href)) throw new Error(`page 3 of the tag listing showed ${href}, which has no tag-0`);
      } });
    }
  } else {
    for (const name of ['site: a listing by tag', 'site: a listing by title', 'site: a listing by tag, page 3']) leaveOut(name, 'a project has no pinned listing or tags');
  }

  // Previews: a short-lived token for the shared drafts, then a same-origin form post into a slot, then the page with its cookies.
  // Creating the token and entering the slot are not measured. Each answer must carry the preview's own markup, edit marks and
  // the drafted text.
  if (project && !noRazor) await author('PATCH', `/entries/${found[0].id}`, { set: { [found[0].field]: draftText } });
  let previewCookie = null;
  const previewPage = (path, cookie) => call('GET', withSlot(path, 'perfperfperfperf'), { raw: true, headers: { cookie, 'sec-fetch-dest': 'iframe' } });
  const previewAction = async (name, path, check) => {
    if (options.only && !name.includes(options.only)) return;
    if (noRazor) { leaveOut(name, noRazor); return; }
    if (!previewCookie) {
      const made = await author('POST', '/preview-tokens', { site: 'main', shared: true }, { status: 201 });
      if (!made?.secret) throw new Error('preview.createToken returned no secret');
      const form = Buffer.from(new URLSearchParams({ token: made.secret, path, admin: base, slot: 'perfperfperfperf' }).toString());
      let cookies = [];
      await call('POST', '/__aronia/preview', { body: form, raw: true, status: 303,
        headers: { 'content-type': 'application/x-www-form-urlencoded', 'sec-fetch-site': 'same-origin' },
        look: h => { cookies = h['set-cookie'] ?? []; } });
      if (!cookies.length) throw new Error('entering preview set no cookies');
      previewCookie = cookies.map(c => c.split(';')[0]).join('; ');
    }
    await run(name, 20, () => previewPage(path, previewCookie), { warm: true, verify: async () => check(text(await previewPage(path, previewCookie))) });
  };
  const draftPage = seed ? drafts(large ? 'large' : 'small')[0] : found[0];
  const checkPreview = (html, { marks }) => {
    if (!html.includes('<aronia-preview')) throw new Error('the preview answer has no <aronia-preview> element');
    if (!html.includes(draftText)) throw new Error('the preview answer does not show the drafted text');
    if (marks && !html.includes('data-aronia="')) throw new Error('the preview answer has no edit marks');
  };
  await previewAction('preview: a draft page', draftPage.path, html => checkPreview(html, { marks: !!seed }));
  if (seed) {
    await previewAction('preview: a draft listing', listing.path, html => {
      checkPreview(html, { marks: true });
      if (cardLinks(html).length !== 20) throw new Error('the preview listing does not show 20 cards');
    });
  } else {
    leaveOut('preview: a draft listing', 'a project has no pinned first page of drafts');
  }

  // The Query API, as a headless front end asks it.
  await run('api: resolve a page', 60, i => call('GET', `/api/query/v1/sites/main/resolve?path=${encodeURIComponent(at(i).path)}`).then(r => {
    if ((r.entry?.id ?? r.id) !== at(i).id) throw new Error(`resolve of ${at(i).path} gave another entry`);
    return r;
  }), { warm: true });
  const search = (i, more, words, check) => call('GET', `/api/query/v1/search?site=main&limit=${more}&q=${encodeURIComponent(words[i % words.length])}`).then(r => {
    if (!r.items?.length) throw new Error(`nothing found for "${words[i % words.length]}"`);
    check?.(r);
    return r;
  });
  if (seed) {
    for (const [kind, action] of [['rare', 'api: search, a rare word'], ['medium', 'api: search, a medium word'], ['common', 'api: search, a common word']]) {
      await run(action, 20, i => search(i, 20, searchWords[kind]), { warm: true });
    }
  } else {
    for (const action of ['api: search, a rare word', 'api: search, a medium word', 'api: search, a common word']) leaveOut(action, 'a project has no pinned corpus search words');
  }
  const typedWords = project ? [projectWord.slice(0, Math.max(4, projectWord.length - 3))] : searchWords.medium.map(w => w.slice(0, -3));
  const prefixOne = i => call('GET', `/api/query/v1/search?site=main&limit=8&prefix=true&q=${encodeURIComponent(typedWords[i % typedWords.length])}`).then(r => {
    if (!r.items?.length) throw new Error(`nothing found for "${typedWords[i % typedWords.length]}"`);
    return r;
  });
  let hasPrefix = true;
  if (env.PERF_EARLIER) {
    try { await prefixOne(0); } catch (e) {
      if (e.status === 400 && /'prefix' isn't a parameter/.test(e.body ?? '')) hasPrefix = false;
      else throw e;
    }
  }
  if (!hasPrefix) {
    leaveOut('api: search as you type', 'prefix search came in preview.6');
  } else {
    await run('api: search as you type', 20, prefixOne, { warm: true });
  }
  const snippetWords = project ? [projectWord] : searchWords.medium;
  await run('api: search with snippets', 20, i => {
    const word = snippetWords[i % snippetWords.length];
    return call('GET', `/api/query/v1/search?site=main&limit=8&snippet=true&q=${encodeURIComponent(word)}`).then(r => {
      if (!r.items?.length) throw new Error(`nothing found for "${word}"`);
      for (const item of r.items) if (!item.meta?.snippet?.text || !item.meta.snippet.matches?.length) throw new Error(`a search hit for "${word}" has no snippet`);
      return r;
    });
  }, { warm: true });

  await siteAction('site: 1 000 pages, 16 at once', 1, async () => {
    let n = 0;
    await Promise.all(Array.from({ length: 16 }, async () => { while (n < 1000) await page(at(n++).path); }));
  }, { verify: checkWorked });

  const photos = Array.from({ length: 2 }, (_, i) => png(4000, 3000, 10 * index + i + 3)), blobs = [];
  if (!large) {
    await run('image: upload 12 megapixels', photos.length, async i => {
      const u = await upload(photos[i], `photo-${i}.png`), sha = u?.sha256 ?? u?.blob?.sha256;
      if (!sha) throw new Error('the upload answer has no sha256');
      blobs.push(sha);
    });
    if (seed && blobs.length) {
      const hero = async blob => {
        const picture = (await author('POST', '/entries', { type: 'image', site: 'main', fields: { blob: { sha256: blob }, alt: 'A picture' } }, { status: 201 })).entry.id;
        await author('POST', `/entries/${picture}/publish`, {});
        const article = (await author('GET', '/entries?site=main&type=article&limit=1')).items.map(idOf)[0];
        await author('PATCH', `/entries/${article}`, { set: { hero: picture } });
        await author('POST', `/entries/${article}/publish`, {});
        return Object.values((await call('GET', `/api/query/v1/entries/${article}?site=main&select=hero:card`)).fields.hero.presets);
      };
      await run('image: first rendering', blobs.length, async (i, urls) => {
        const u = new URL(urls[0], base), bytes = await page(u.pathname + u.search);
        if (!bytes.length) throw new Error('an empty image was measured');
        return bytes;
      }, { before: i => hero(blobs[i]) });
    } else {
      leaveOut('image: first rendering', 'a project has no pinned article to attach an image to');
    }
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
  await siteAction('site: first page after a start', 1, async () => {
    const html = text(await page('/'));
    if (seed && (!html.includes(frontPage.heading) || !frontPage.latest.every(a => html.includes(a.heading)))) throw new Error('the first page after a start is not the front page');
    return html;
  });
  m.stop();

  // The same pages with the page cache on, which everything above is without. A host of its own, so nothing else is measured with it.
  const cached = ['site: a page, cached', 'site: the front page, cached', 'site: 1 000 pages, 16 at once, cached'];
  if (large) return;
  if (noRazor) {
    for (const name of cached) leaveOut(name, noRazor);
    return;
  }
  if (options.only && !cached.some(n => n.includes(options.only))) return;
  m.doing = 'filling the page cache';
  await m.start({ Aronia__PageCache__Megabytes: 32 });
  if (await fillPageCache(['/', ...new Set(found.map(e => e.path))])) {
    await run(cached[0], 60, i => kept(at(i).path), { verify: async () => {
      for (const e of found) {
        const html = text(await kept(e.path));
        if (!html.includes(e.heading)) throw new Error(`${e.path} from the page cache does not show its heading`);
      }
    } });
    await run(cached[1], 20, () => kept('/'), { verify: async () => {
      const html = text(await kept('/'));
      if (seed && (!html.includes(frontPage.heading) || !frontPage.latest.every(a => html.includes(a.heading)))) throw new Error('the cached front page does not show its heading and latest articles');
    } });
    await run(cached[2], 5, async () => { let n = 0; await Promise.all(Array.from({ length: 16 }, async () => { while (n < 1000) await kept(at(n++).path); })); }, { verify: async () => {
      await kept(found[0].path);
    } });
  } else {
    // A release from before the cache, or a project whose pages are each visitor's own.
    if (!env.PERF_EARLIER && !project) throw Object.assign(new Error('the page cache keeps no pages'), { action: true });
    for (const name of cached) leaveOut(name, 'no page cache in this release, before preview.19');
    console.log('  no page cache here: without the cached pages');
  }
  m.stop();
}

// --- run -----------------------------------------------------------------------------------------------------------
const git = (...a) => spawnSync('git', ['-C', root, ...a], { encoding: 'utf8' }).stdout.trim();
const dirty = git('status', '--porcelain', '--untracked-files=no', '--', 'src', 'Directory.Packages.props', 'scripts/perf/site', 'scripts/perf/corpus') !== '';
const about = { ...(env.PERF_RELEASE ? { release: env.PERF_RELEASE } : {}), commit: env.PERF_COMMIT ?? git('rev-parse', '--short=8', 'HEAD') + (dirty ? '+' : ''), time: new Date().toISOString().slice(0, 16) + 'Z', label: options.save ?? null,
  machine: `${cpus()[0].model.trim()}, ${cpus().length} threads, ${Math.round(totalmem() / 2 ** 30)} GB`, size: project ? `project ${basename(project)}` : 'small', site: siteVersion,
  dotnet: env.PERF_DOTNET || null, postgres: env.PERF_POSTGRES || null };
let failed = false, broken = false;
const written = [];
for (const name of names) {
  const into = {}, memory = {}, p = profiles[parseProfile(name).base], parsed = parseProfile(name), rounds = parsed.large ? 1 : +options.rounds;
  const failures = [], skipped = new Set();
  console.log(`\n== ${name}: ${p.storage}, ${p.cores ? `${p.cores} core(s)${parsed.slow ? ' at 40 %' : ''}, ${p.host} MB${p.postgres ? ` and ${p.postgres} MB for Postgres` : ''}` : 'no limits'}${parsed.large ? `, ${largePages} more pages` : ''}`);
  // One more round for the allocations where .NET may have more than one heap: a project's host, and desktop (machine() says why).
  // The pinned host runs with ServerGarbageCollection=false, one heap, so its small, vps and vps-large profiles count in the
  // measured rounds. The -large profiles are always one round.
  const counts = project || parsed.base === 'desktop' ? 1 : 0, counted = {};
  for (let i = 0; i < rounds + counts; i++) {
    const counting = i < counts;
    let m = null;
    try {
      m = await machine(name, i, counting);
      await roundOf(m, counting ? counted : into, counting ? {} : memory, i, skipped);
      if (m.outOfMemory) throw new Error('out of memory');
      console.log(`  ${counting ? 'the round for allocations' : `round ${i + 1 - counts} of ${rounds}`} done`);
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
  const result = { ...about, profile: name, size: project ? `project ${basename(project)}` : parsed.large ? 'large' : 'small', ...(parsed.large ? { pages: largePages } : {}),
    rounds, limits: { ...p, mayFail: undefined }, failures, ...(skipped.size ? { skipped: [...skipped] } : {}), actions, memory: settled };
  const file = join(work, `${name}.json`);
  writeFileSync(file, JSON.stringify(result, null, 1) + '\n');
  written.push(result);
  console.log(table(result));
}
writeFileSync(join(work, 'summary.md'), `# What everyday work takes\n\n${row(written[0] ?? about)}\n${written.map(r => `\n## ${r.profile}\n\n${table(r)}`).join('\n')}`);
if (options.save) console.log(`Saved ${save(written).join(', ')}`);
console.log(`\n${work}`);
process.exit(broken ? 2 : failed ? 1 : 0);
