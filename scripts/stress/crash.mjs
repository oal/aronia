// Crash and failure injection cases for scripts/stress/crash.sh (see its header). Node 22+, no dependencies.
import { spawn, execFileSync } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import { appendFileSync, chmodSync, closeSync, existsSync, mkdirSync, openSync, readdirSync, readFileSync, statSync, utimesSync, writeFileSync } from "node:fs";
import { createServer } from "node:http";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const ROOT = resolve(dirname(fileURLToPath(import.meta.url)), "../..");
const WORK = process.env.ARONIA_CRASH_WORK ?? join(ROOT, "artifacts/stress/crash");
const PG_PORT = process.env.ARONIA_CRASH_PG_PORT ?? "55460";
const CONTAINER = process.env.ARONIA_CRASH_CONTAINER ?? "aronia-crash-pg";
const CONTAINER_CLI = process.env.ARONIA_CRASH_CONTAINER_CLI ?? "podman";
const PORT_A = Number(process.env.ARONIA_CRASH_PORT_A ?? 5210);
const PORT_B = Number(process.env.ARONIA_CRASH_PORT_B ?? 5211);
const PORT_C = Number(process.env.ARONIA_CRASH_PORT_C ?? 5212);
const RECEIVER_PORT = Number(process.env.ARONIA_CRASH_RECEIVER_PORT ?? 5213);
const TOKEN = "aru_dev_local_example_token";
const DLL = join(ROOT, "samples/Example.Cms/bin/Debug/net10.0/Example.Cms.dll");
const NS = "8a1f6c0e-2b3d-4e5f-9a0b-c1d2e3f4a5b6";
mkdirSync(WORK, { recursive: true });

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const log = (...a) => console.log(...a);
const now = () => performance.now();

// ---------------------------------------------------------------------------------------------------------------------
// Postgres

function psql(db, query) {
  return execFileSync(CONTAINER_CLI, ["exec", "-i", "-e", "PGOPTIONS=-c search_path=aronia,public", CONTAINER, "psql", "-h", "127.0.0.1", "-p", PG_PORT, "-U", "postgres", "-d", db, "-v", "ON_ERROR_STOP=1", "-At", "-F", "\t", "-c", query],
    { encoding: "utf8", stdio: ["ignore", "pipe", "pipe"], env: { ...process.env } }).trim();
}
const scalar = (db, query) => psql(db, query).split("\n")[0];
const num = (db, query) => Number(scalar(db, query));
const rows = (db, query) => psql(db, query).split("\n").filter(Boolean).map((l) => l.split("\t"));

function createDatabase(name) {
  psql("postgres", `DROP DATABASE IF EXISTS ${name} WITH (FORCE)`);
  psql("postgres", `CREATE DATABASE ${name}`);
}

/** Locks nobody should hold once a host is idle: advisory locks, and transactions left open for more than a few seconds. */
function lockReport(db) {
  const advisory = rows(db, `SELECT l.pid, l.classid, l.objid, l.mode, a.state, left(coalesce(a.query, ''), 120)
    FROM pg_locks l LEFT JOIN pg_stat_activity a ON a.pid = l.pid WHERE l.locktype = 'advisory' AND l.database = (SELECT oid FROM pg_database WHERE datname = '${db}')`);
  const idle = rows(db, `SELECT pid, state, now() - xact_start, left(query, 120) FROM pg_stat_activity
    WHERE datname = '${db}' AND state IN ('idle in transaction', 'idle in transaction (aborted)') AND now() - xact_start > interval '5 seconds'`);
  const waiting = rows(db, `SELECT pid, wait_event_type, now() - query_start, left(query, 120) FROM pg_stat_activity
    WHERE datname = '${db}' AND wait_event_type = 'Lock' AND now() - query_start > interval '5 seconds'`);
  return { advisory, idle, waiting };
}

// ---------------------------------------------------------------------------------------------------------------------
// Hosts

const pidFile = join(WORK, "pids");
const started = new Set();

class Host {
  constructor(name, port, db, env = {}) {
    Object.assign(this, { name, port, db, env, proc: null });
    this.url = `http://127.0.0.1:${port}`;
    this.blobs = join(WORK, `blobs-${db}`);
    this.staging = join(WORK, `staging-${db}`);
    this.logPath = join(WORK, `${name}.log`);
  }

  async start({ wait = true } = {}) {
    const fd = openSync(this.logPath, "a");
    appendFileSync(this.logPath, `\n----- start ${new Date().toISOString()} -----\n`);
    this.proc = spawn("dotnet", [DLL, "--urls", this.url], {
      cwd: join(ROOT, "samples/Example.Cms"),
      env: {
        ...process.env,
        ASPNETCORE_ENVIRONMENT: "Development",
        ConnectionStrings__aronia: `Host=127.0.0.1;Port=${PG_PORT};Username=postgres;Password=postgres;Database=${this.db}`,
        Aronia__Authoring__DevelopmentToken: TOKEN,
        Blobs__Root: this.blobs,
        Aronia__Media__StagingDirectory: this.staging,
        Aronia__Roles: "web,worker",
        Aronia__EnvironmentName: this.name,
        ...this.env,
      },
      stdio: ["ignore", fd, fd],
    });
    closeSync(fd);
    started.add(this.proc.pid);
    appendFileSync(pidFile, `${this.proc.pid}\n`);
    this.proc.on("exit", () => started.delete(this.proc?.pid));
    this.startedAt = now();
    if (wait) {
      await this.ready();
    }
    return this;
  }

  async ready(timeoutMs = 90_000) {
    const until = now() + timeoutMs;
    while (now() < until) {
      if (this.proc?.exitCode !== null && this.proc?.exitCode !== undefined) {
        throw new Error(`${this.name} exited with ${this.proc.exitCode} (see ${this.logPath})`);
      }
      try {
        const r = await fetch(`${this.url}/health/ready`, { signal: AbortSignal.timeout(2000) });
        if (r.status === 200) {
          return;
        }
      } catch {
        // not yet
      }
      await sleep(250);
    }
    throw new Error(`${this.name} didn't become ready (see ${this.logPath})`);
  }

  kill9() {
    if (this.proc && this.proc.exitCode === null) {
      process.kill(this.proc.pid, "SIGKILL");
    }
    return this.exited();
  }

  async stop() {
    if (this.proc && this.proc.exitCode === null) {
      process.kill(this.proc.pid, "SIGTERM");
      const t = setTimeout(() => this.proc?.exitCode === null && process.kill(this.proc.pid, "SIGKILL"), 15_000);
      await this.exited();
      clearTimeout(t);
    }
  }

  exited() {
    const p = this.proc;
    if (!p || p.exitCode !== null || p.signalCode !== null) {
      return Promise.resolve();
    }
    return new Promise((r) => p.once("exit", r));
  }

  logText() {
    return existsSync(this.logPath) ? readFileSync(this.logPath, "utf8") : "";
  }

  /** CPU seconds the process has used (utime + stime from /proc). */
  cpuSeconds() {
    const stat = readFileSync(`/proc/${this.proc.pid}/stat`, "utf8");
    const fields = stat.slice(stat.lastIndexOf(")") + 2).split(" ");
    return (Number(fields[11]) + Number(fields[12])) / 100;
  }

  rssMb() {
    const status = readFileSync(`/proc/${this.proc.pid}/status`, "utf8");
    return Number(/VmRSS:\s+(\d+)/.exec(status)[1]) / 1024;
  }
}

process.on("exit", () => {
  for (const pid of started) {
    try {
      process.kill(pid, "SIGKILL");
    } catch {
      // gone
    }
  }
});
for (const signal of ["SIGINT", "SIGTERM"]) {
  process.on(signal, () => process.exit(130));
}

// ---------------------------------------------------------------------------------------------------------------------
// HTTP

/** Every answer of 500 or more the harness saw, to check they are typed. */
const serverErrors = [];
let peakRss = 0;

async function call(host, method, path, body, { headers = {}, timeoutMs = 60_000, query = false, raw = null } = {}) {
  if (query) {
    headers = { ...headers };
    // The sample serves two sites: reads that aren't under /sites/{site} name the main one.
    if (/^\/(entries|search)/.test(path) && !/[?&]site=/.test(path)) path += `${path.includes("?") ? "&" : "?"}site=main`;
  }
  const url = `${host.url}${query ? "/api/query/v1" : "/api/authoring/v1"}${path}`;
  const t0 = now();
  let response;
  try {
    response = await fetch(url, {
      method,
      headers: { ...(query ? {} : { Authorization: `Bearer ${TOKEN}` }), ...(body !== undefined && !raw ? { "Content-Type": "application/json" } : {}), ...headers },
      body: raw ?? (body !== undefined ? JSON.stringify(body) : undefined),
      signal: AbortSignal.timeout(timeoutMs),
      duplex: raw ? "half" : undefined,
    });
  } catch (error) {
    return { status: 0, error: String(error?.cause?.code ?? error?.name ?? error), ms: now() - t0, json: null, type: "" };
  }
  const text = await response.text().catch(() => "");
  let json = null;
  try {
    json = text ? JSON.parse(text) : null;
  } catch {
    // not JSON
  }
  const result = { status: response.status, json, text, ms: now() - t0, type: response.headers.get("content-type") ?? "", headers: response.headers };
  if (response.status >= 500) {
    serverErrors.push({ host: host.name, method, path, status: response.status, type: result.type, code: json?.code, reason: json?.reason, at: new Date().toISOString() });
  }
  return result;
}

async function api(host, method, path, body, options) {
  const r = await call(host, method, path, body, options);
  if (r.status < 200 || r.status >= 300) {
    throw new Error(`${method} ${path} on ${host.name}: ${r.status || r.error} ${r.text?.slice(0, 600) ?? ""}`);
  }
  return r.json;
}

const typed = (r) => r.type.startsWith("application/problem+json") && r.json?.code && r.json.code !== "internal";

// ---------------------------------------------------------------------------------------------------------------------
// Content

function uuid5(key, namespace = NS) {
  const h = createHash("sha1").update(Buffer.concat([Buffer.from(namespace.replace(/-/g, ""), "hex"), Buffer.from(key)])).digest();
  h[6] = (h[6] & 15) | 80;
  h[8] = (h[8] & 63) | 128;
  const x = h.subarray(0, 16).toString("hex");
  return `${x.slice(0, 8)}-${x.slice(8, 12)}-${x.slice(12, 16)}-${x.slice(16, 20)}-${x.slice(20)}`;
}

async function applyPlan(host, steps, { title = "Plan", publish = true, extra = {} } = {}) {
  return api(host, "POST", "/plans/apply", { plan: { version: 1, namespace: NS, changeset: { title }, steps, publish }, ...extra }, { timeoutMs: 300_000 });
}

/** The site's tree (home, news, settings), published: articles mount under the news page. */
async function seedSite(host) {
  await applyPlan(host, [
    { create: "landingPage", key: "home", site: "main", locale: "en", fields: { slug: "home", heading: "Home" } },
    { create: "newsPage", key: "news", site: "main", parent: { $key: "home" }, locale: "en", fields: { slug: "news", heading: "News" } },
    { create: "siteSettings", key: "settings", site: "main", fields: { newsPage: { $key: "news" } } },
  ], { title: "Site" });
}

const articleKey = (i) => `article-${i}`;

/** Published articles, in plans of at most 500 steps (each one transaction, under the dry-run limit). */
async function seedArticles(host, count, { prefix = "a" } = {}) {
  for (let from = 0; from < count; from += 500) {
    const steps = [];
    for (let i = from; i < Math.min(count, from + 500); i++) {
      steps.push({ create: "article", key: articleKey(i), site: "main", locale: "en", fields: { slug: `${prefix}-${i}`, heading: `Article ${i}`, publishedOn: "2027-03-02" } });
    }
    await applyPlan(host, steps, { title: `Articles from ${from}` });
  }
}

/** A changeset (not published) that edits every article: heading and slug, so routes change too. */
async function editChangeset(host, count, label) {
  const steps = [];
  for (let i = 0; i < count; i++) {
    steps.push({ set: { $key: articleKey(i) }, locale: "en", fields: { heading: `${label} ${i}`, slug: `${label}-${i}` } });
  }
  const result = await applyPlan(host, steps, { title: `Edit ${label}`, publish: false });
  return result.changeset;
}

// ---------------------------------------------------------------------------------------------------------------------
// Cases

class Case {
  constructor(name) {
    Object.assign(this, { name, failures: [], notes: [] });
  }

  check(ok, message) {
    if (!ok) {
      this.failures.push(message);
      log(`  \x1b[31mFAIL\x1b[0m ${message}`);
    }
    return ok;
  }

  note(message) {
    this.notes.push(message);
    log(`  - ${message}`);
  }
}

/** Locks, idle transactions and a prompt write to the given entry: the bar after every restart. */
async function checkNoLocks(c, host, entryId, label) {
  await sleep(1500);
  const report = lockReport(host.db);
  c.check(report.advisory.length === 0, `${label}: advisory locks held while idle: ${JSON.stringify(report.advisory)}`);
  c.check(report.idle.length === 0, `${label}: transactions left idle: ${JSON.stringify(report.idle)}`);
  c.check(report.waiting.length === 0, `${label}: sessions waiting on locks: ${JSON.stringify(report.waiting)}`);
  if (entryId) {
    const t0 = now();
    const patch = await call(host, "PATCH", `/entries/${entryId}`, { target: "shared", locale: "en", set: { summary: `lock probe ${Date.now()}` } }, { timeoutMs: 10_000 });
    const publish = patch.status < 300 ? await call(host, "POST", `/entries/${entryId}/publish`, {}, { timeoutMs: 10_000 }) : patch;
    const ms = now() - t0;
    c.check(patch.status === 200 && publish.status === 200 && ms < 5000, `${label}: a write and publish of ${entryId} took ${Math.round(ms)} ms (${patch.status}/${publish.status}) ${publish.text?.slice(0, 300) ?? ""}`);
  }
}

function eventsSnapshot(db) {
  return Number(scalar(db, "SELECT count(*) FROM events"));
}

// 1. kill -9 during a 500-change changeset publish
async function casePublish(c) {
  const db = "crash_publish";
  createDatabase(db);
  const host = await new Host("publish", PORT_A, db).start();
  const N = 500;
  await seedSite(host);
  await seedArticles(host, N);
  const ids = Array.from({ length: N }, (_, i) => uuid5(articleKey(i)));
  const probe = ids[0];
  c.note(`seeded ${N} published articles`);

  let label = "v1";
  let changeset = await editChangeset(host, N, label);
  // Calibrate: a dry run really runs the publish in a transaction that is rolled back.
  const dry = await call(host, "POST", `/changesets/${changeset}/publish?dryRun=true`, {});
  c.check(dry.status === 200, `the dry run of the publish answered ${dry.status}`);
  c.note(`a dry-run publish of ${N} changes took ${Math.round(dry.ms)} ms`);
  const fractions = [0.05, 0.3, 0.6, 0.8, 0.9, 0.95, 1.0, 1.05, 1.1, 1.2];
  const outcomes = [];
  for (const fraction of fractions) {
    // Calibrate on this process (a restarted host is cold): a dry run really runs the publish, rolled back.
    const warm = await call(host, "POST", `/changesets/${changeset}/publish?dryRun=true`, {});
    const delay = Math.round(fraction * warm.ms);
    const eventsBefore = eventsSnapshot(db);
    const request = call(host, "POST", `/changesets/${changeset}/publish`, {}, { timeoutMs: 30_000 });
    await sleep(delay);
    await host.kill9();
    const answered = await request;
    await host.start();
    const state = (await api(host, "GET", `/changesets/${changeset}`)).state;
    const published = num(db, `SELECT count(*) FROM published_documents WHERE type = 'article' AND doc->'fields'->>'heading' LIKE '${label} %'`);
    const routes = num(db, `SELECT count(*) FROM routes WHERE kind = 'canonical' AND path LIKE '2027/${label}-%'`);
    const csEvents = num(db, `SELECT count(*) FROM events WHERE changeset_id = '${changeset}' AND type = 'changeset.published'`);
    const entryEvents = num(db, `SELECT count(*) FROM events WHERE changeset_id = '${changeset}' AND type = 'entry.published'`);
    const tags = num(db, `SELECT coalesce(max(cardinality(cache_tags)), 0) FROM events WHERE changeset_id = '${changeset}' AND type = 'changeset.published'`);
    const eventsAfter = eventsSnapshot(db);
    const outcome = state === "published" ? "after" : "before";
    outcomes.push(`${delay}ms:${outcome}${answered.status ? `(answered ${answered.status})` : ""}`);
    if (state === "published") {
      c.check(published === N && routes === N && csEvents === 1 && entryEvents === N && tags > 0,
        `kill at ${delay} ms: published changeset but ${published} documents, ${routes} routes, ${csEvents} changeset events, ${entryEvents} entry events, ${tags} tags`);
    } else {
      c.check(state === "open", `kill at ${delay} ms: changeset is ${state}`);
      c.check(published === 0 && routes === 0 && csEvents === 0 && entryEvents === 0 && eventsAfter === eventsBefore,
        `kill at ${delay} ms: open changeset but ${published} documents, ${routes} routes, ${csEvents}+${entryEvents} events (${eventsAfter - eventsBefore} new)`);
    }
    if (answered.status === 200) {
      c.check(state === "published", `kill at ${delay} ms: the publish answered 200 but the changeset is ${state}`);
    }
    await checkNoLocks(c, host, null, `kill at ${delay} ms`);
    if (state === "published") {
      label = `v${Number(label.slice(1)) + 1}`;
      changeset = await editChangeset(host, N, label);
    }
  }
  c.note(`outcomes: ${outcomes.join(", ")}`);
  // The last changeset (open or just created) must still publish, whole.
  const last = await call(host, "POST", `/changesets/${changeset}/publish`, {}, { timeoutMs: 60_000 });
  c.check(last.status === 200, `the changeset left after the kills doesn't publish: ${last.status} ${last.text?.slice(0, 300)}`);
  const final = num(db, `SELECT count(*) FROM published_documents WHERE type = 'article' AND doc->'fields'->>'heading' LIKE '${label} %'`);
  c.check(final === N, `after publishing the last changeset ${final} of ${N} articles carry its heading`);
  const query = await call(host, "GET", `/entries/${probe}?select=heading`, undefined, { query: true });
  c.check(query.json?.fields?.heading === `${label} 0`, `the Query API serves '${query.json?.fields?.heading}' for article 0, not '${label} 0': ${query.status} ${query.text?.slice(0, 300)}`);
  await checkNoLocks(c, host, probe, "after the last publish");
  await host.stop();
}

/** Polls fn until it returns a truthy value or the time is up; returns [value, ms]. */
async function until(fn, timeoutMs, everyMs = 250) {
  const t0 = now();
  while (now() - t0 < timeoutMs) {
    const value = await fn();
    if (value) {
      return [value, now() - t0];
    }
    await sleep(everyMs);
  }
  return [null, now() - t0];
}

// 2. kill -9 during a chunked run
async function caseRun(c) {
  const db = "crash_run";
  createDatabase(db);
  const host = await new Host("run", PORT_A, db).start();

  async function runPlan(n, prefix, killWhen, label) {
    const steps = Array.from({ length: n }, (_, i) => ({ create: "tag", key: `${prefix}-${i}`, locale: "en", fields: { label: `${prefix} ${i}` } }));
    const start = await call(host, "POST", "/plans/apply", { plan: { version: 1, namespace: NS, changeset: { title: `Run ${prefix}` }, steps, publish: true } }, { timeoutMs: 120_000 });
    if (!c.check(start.status === 202 && start.json?.run?.id, `${label}: plans.apply with ${n} steps answered ${start.status}, not 202 with a run: ${start.text?.slice(0, 300)}`)) {
      return;
    }
    const run = start.json.run.id;
    const changeset = start.json.changeset;
    const [seen] = await until(async () => {
      const r = await call(host, "GET", `/runs/${run}`);
      return r.json && killWhen(r.json) ? r.json : null;
    }, 180_000, 50);
    if (!c.check(seen, `${label}: the run never reached the point to kill at`)) {
      return;
    }
    await host.kill9();
    const attempts = num(db, `SELECT attempts FROM runs WHERE id = '${run}'`);
    const next = num(db, `SELECT (checkpoint->>'next')::int FROM runs WHERE id = '${run}'`);
    const lease = scalar(db, `SELECT round(extract(epoch FROM lease_until - now())) FROM runs WHERE id = '${run}'`);
    const inChangeset = num(db, `SELECT count(DISTINCT entry_id) FROM drafts WHERE changeset_id = '${changeset}'`);
    const csState = scalar(db, `SELECT state FROM changesets WHERE id = '${changeset}'`);
    const published = num(db, `SELECT count(*) FROM published_documents WHERE type = 'tag' AND doc->'fields'->>'label' LIKE '${prefix} %'`);
    c.note(`${label}: killed at progress ${seen.progress.done}/${n} (${seen.state}); committed checkpoint ${next}, ${inChangeset} entries in the changeset (${csState}), ${published} published, lease ${lease} s left`);
    if (csState === "published") {
      c.check(published === n, `${label}: the changeset is published but ${published} of ${n} tags are`);
    } else {
      c.check(inChangeset === next && published === 0, `${label}: checkpoint ${next} but ${inChangeset} entries in the changeset and ${published} published`);
    }
    await host.start();
    const ready = now();
    let resumedMs = null;
    const [done, ms] = await until(async () => {
      if (resumedMs === null && num(db, `SELECT attempts FROM runs WHERE id = '${run}'`) > attempts) {
        resumedMs = now() - ready;
      }
      const r = await call(host, "GET", `/runs/${run}`);
      return r.json && ["succeeded", "failed", "cancelled"].includes(r.json.state) ? r.json : null;
    }, 420_000, 1000);
    c.note(`${label}: after the restart the run was taken over in ${resumedMs === null ? "?" : Math.round(resumedMs / 1000)} s and ${done ? `${done.state} in ${Math.round(ms / 1000)} s` : "didn't finish in 420 s"}`);
    c.check(done?.state === "succeeded", `${label}: the run is ${done?.state ?? "still running"} after the restart ${done?.problem ? JSON.stringify(done.problem) : ""}`);
    // The bar is about 60 s: the takeover within the lease (a minute), then the rest of the run's own work.
    c.check(resumedMs !== null && resumedMs <= 60_000, `${label}: the run was taken over ${resumedMs === null ? "never" : `after ${Math.round(resumedMs / 1000)} s`} (bar: 60 s; its lease had ${lease} s left at the kill)`);
    c.check(done && ms <= 75_000, `${label}: the run took ${Math.round(ms / 1000)} s to finish after the restart (bar: about 60 s)`);
    if (done?.state === "succeeded") {
      // The stored progress counts each step's outcome: a chunk applied twice shows as more steps, or as unchanged ones.
      const p = JSON.parse(scalar(db, `SELECT progress FROM runs WHERE id = '${run}'`));
      c.check(p.done === n && (p.created ?? 0) === n && !p.unchanged && !p.updated, `${label}: stored progress ${JSON.stringify(p)}`);
      const final = num(db, `SELECT count(*) FROM published_documents WHERE type = 'tag' AND doc->'fields'->>'label' LIKE '${prefix} %'`);
      const events = num(db, `SELECT count(*) FROM events WHERE changeset_id = '${changeset}' AND type = 'changeset.published'`);
      const revisions = num(db, `SELECT coalesce(max(revision), 0) FROM drafts WHERE changeset_id = '${changeset}'`);
      c.check(final === n && events === 1, `${label}: ${final} of ${n} tags published, ${events} changeset.published events`);
      c.check(revisions <= 1, `${label}: a draft in the run's changeset has revision ${revisions} (written twice)`);
    }
    await checkNoLocks(c, host, null, label);
  }

  await runPlan(1500, "mid", (r) => r.state === "running" && r.progress.done >= 400, "kill between chunks");
  await runPlan(1200, "end", (r) => r.state === "running" && r.progress.done >= r.progress.total, "kill during the final publish");
  await host.stop();
}

class Receiver {
  constructor(port) {
    Object.assign(this, { port, received: [], delayMs: 0, server: null });
  }

  async start() {
    this.server = createServer((req, res) => {
      req.on("data", () => {});
      req.on("end", async () => {
        const item = { id: req.headers["webhook-id"], at: Date.now() };
        this.received.push(item);
        if (this.delayMs) {
          await sleep(this.delayMs);
        }
        res.writeHead(200, { "Content-Type": "text/plain" });
        res.end("ok");
      });
    });
    await new Promise((r) => this.server.listen(this.port, "127.0.0.1", r));
    return this;
  }

  async stop() {
    if (this.server) {
      this.server.closeAllConnections();
      await new Promise((r) => this.server.close(r));
      this.server = null;
    }
  }

  ids() {
    return new Set(this.received.map((r) => r.id));
  }
}

async function createWebhook(host, name) {
  return api(host, "POST", "/webhooks", { name, url: `http://127.0.0.1:${RECEIVER_PORT}/hook`, kind: "events", events: ["*"] });
}

/** A publish of article i with a new summary: one event (or more) for each webhook. */
async function touch(host, i, text) {
  const id = uuid5(articleKey(i));
  await api(host, "PATCH", `/entries/${id}`, { target: "shared", locale: "en", set: { summary: text } });
  await api(host, "POST", `/entries/${id}/publish`, {});
}

function deliveryStates(db, webhook) {
  return Object.fromEntries(rows(db, `SELECT state, count(*) FROM webhook_deliveries WHERE webhook_id = '${webhook}' GROUP BY state`).map(([s, n]) => [s, Number(n)]));
}

// 3. kill -9 during webhook delivery
async function caseWebhook(c) {
  const db = "crash_webhook";
  createDatabase(db);
  const receiver = await new Receiver(RECEIVER_PORT).start();
  const host = await new Host("webhook", PORT_A, db).start();
  try {
    await seedSite(host);
    await seedArticles(host, 5);
    await createWebhook(host, "crash");
    const webhookId = scalar(db, "SELECT id FROM webhooks WHERE name = 'crash'");
    receiver.delayMs = 8000; // under the 10 s timeout: the host waits on every delivery
    for (let i = 0; i < 5; i++) {
      await touch(host, i, `before the kill ${i}`);
    }
    const [inFlight] = await until(() => receiver.received.length >= 3, 30_000, 100);
    c.check(inFlight, `the receiver got ${receiver.received.length} deliveries before the kill`);
    await sleep(1000);
    const seenBeforeKill = receiver.received.length;
    await host.kill9();
    c.note(`killed with ${seenBeforeKill} deliveries waiting at the slow receiver; deliveries: ${JSON.stringify(deliveryStates(db, webhookId))}`);
    receiver.delayMs = 0;
    await host.start();
    const restarted = now();
    // A new event after the restart, so the delivery loop has fresh work beside the interrupted deliveries.
    await touch(host, 0, "after the restart");
    const [delivered] = await until(() => {
      const s = deliveryStates(db, webhookId);
      return Object.keys(s).every((k) => k === "succeeded") && s.succeeded > 0 ? s : null;
    }, 180_000, 1000);
    c.check(delivered, `deliveries didn't all succeed within 180 s: ${JSON.stringify(deliveryStates(db, webhookId))}`);
    const total = (now() - restarted) / 1000;
    c.note(`every delivery succeeded ${Math.round(total)} s after the restart`);
    c.check(total <= 60, `delivery took ${Math.round(total)} s after the restart (bar: 60 s)`);
    // Every event since the webhook's creation has a delivery, and each was received (duplicates allowed).
    const expected = rows(db, `SELECT 'msg_' || replace(e.id::text, '-', '') FROM events e, webhooks w
      WHERE w.id = '${webhookId}' AND e.at >= w.created_at ORDER BY e.position`).map((r) => r[0]);
    const deliveries = new Set(rows(db, `SELECT message_id FROM webhook_deliveries WHERE webhook_id = '${webhookId}'`).map((r) => r[0]));
    const got = receiver.ids();
    const noDelivery = expected.filter((m) => !deliveries.has(m));
    const missing = [...deliveries].filter((m) => !got.has(m));
    const duplicates = receiver.received.length - got.size;
    c.check(noDelivery.length === 0, `${noDelivery.length} of ${expected.length} events since the webhook was created have no delivery: ${noDelivery.slice(0, 3)}`);
    c.check(missing.length === 0, `${missing.length} deliveries were never received: ${missing.slice(0, 3)}`);
    c.note(`${expected.length} events, ${deliveries.size} deliveries, ${receiver.received.length} requests received (${duplicates} duplicates, expected after the kill)`);
    await checkNoLocks(c, host, uuid5(articleKey(1)), "after delivery");
    await host.stop();
  } finally {
    await receiver.stop();
  }
}

/** A multipart upload whose body streams in chunks; onProgress gets the share of the file handed over. */
function uploadBody(file, { chunk = 1 << 20, everyMs = 0, onProgress = () => {} } = {}) {
  const boundary = `----aronia-crash-${randomBytes(8).toString("hex")}`;
  const head = Buffer.from(`--${boundary}\r\nContent-Disposition: form-data; name="file"; filename="big.bin"\r\nContent-Type: application/octet-stream\r\n\r\n`);
  const tail = Buffer.from(`\r\n--${boundary}--\r\n`);
  let offset = 0;
  let sentHead = false;
  const stream = new ReadableStream({
    async pull(controller) {
      if (!sentHead) {
        sentHead = true;
        controller.enqueue(head);
        return;
      }
      if (offset >= file.length) {
        controller.enqueue(tail);
        controller.close();
        onProgress(1);
        return;
      }
      if (everyMs) {
        await sleep(everyMs);
      }
      const part = file.subarray(offset, offset + chunk);
      offset += part.length;
      controller.enqueue(part);
      if (offset < file.length) {
        onProgress(offset / file.length);
      }
    },
  });
  return { stream, type: `multipart/form-data; boundary=${boundary}` };
}

async function upload(host, file, options = {}) {
  const { stream, type } = uploadBody(file, options);
  return call(host, "POST", "/uploads", undefined, { raw: stream, headers: { "Content-Type": type }, timeoutMs: options.timeoutMs ?? 120_000 });
}

function walk(dir) {
  if (!existsSync(dir)) {
    return [];
  }
  return readdirSync(dir, { withFileTypes: true }).flatMap((d) => (d.isDirectory() ? walk(join(dir, d.name)) : [join(dir, d.name)]));
}

function dirs(dir) {
  if (!existsSync(dir)) {
    return [];
  }
  return [dir, ...readdirSync(dir, { withFileTypes: true }).filter((d) => d.isDirectory()).flatMap((d) => dirs(join(dir, d.name)))];
}

/** Every blob row's file is there, whole (size and SHA-256). */
function checkBlobRows(c, host, label) {
  const blobRows = rows(host.db, "SELECT sha256, size, storage_key FROM blobs");
  for (const [sha, size, key] of blobRows) {
    const path = join(host.blobs, key);
    if (!c.check(existsSync(path), `${label}: blob row ${sha.slice(0, 12)} has no file at ${key}`)) {
      continue;
    }
    const st = statSync(path);
    c.check(st.size === Number(size), `${label}: blob ${sha.slice(0, 12)} is ${st.size} bytes on disk, ${size} in its row`);
    c.check(createHash("sha256").update(readFileSync(path)).digest("hex") === sha, `${label}: blob ${sha.slice(0, 12)}'s file doesn't hash to its name`);
  }
  return blobRows.length;
}

// 4. kill -9 during an upload
async function caseUpload(c) {
  const db = "crash_upload";
  createDatabase(db);
  const host = await new Host("upload", PORT_A, db).start();
  const file = randomBytes(80 * 1024 * 1024);
  const sha = createHash("sha256").update(file).digest("hex");
  // Kill while the body streams (25 %, 75 %), and just after its last byte (staged, then recorded and stored).
  const points = [["streaming 25%", 0.25, 0], ["streaming 75%", 0.75, 0], ["last byte +0 ms", 1, 0], ["last byte +60 ms", 1, 60], ["last byte +150 ms", 1, 150], ["last byte +300 ms", 1, 300]];
  for (const [label, at, after] of points) {
    let fire;
    const reached = new Promise((r) => (fire = r));
    const request = upload(host, file, { everyMs: 15, onProgress: (p) => p >= at && fire() });
    await reached;
    await sleep(after);
    await host.kill9();
    const answered = await request;
    await host.start();
    const n = checkBlobRows(c, host, label);
    const temps = walk(host.blobs).filter((f) => f.endsWith(".tmp"));
    const staged = walk(host.staging);
    c.note(`${label}: ${answered.status ? `answered ${answered.status}` : "no answer"}, ${n} blob rows, ${temps.length} temporary files in the blob store, ${staged.length} staged uploads on disk`);
    if (answered.status === 201) {
      c.check(n === 1, `${label}: the upload answered 201 but there are ${n} blob rows`);
    }
  }
  const retry = await upload(host, file, {});
  c.check(retry.status === 201 && retry.json?.blob?.sha256 === sha, `the retried upload answered ${retry.status}: ${retry.text?.slice(0, 300)}`);
  const get = await call(host, "GET", `/uploads/${sha}`);
  c.check(get.status === 200, `uploads.get of the retried upload answered ${get.status}`);
  checkBlobRows(c, host, "after the retry");
  const temps = walk(host.blobs).filter((f) => f.endsWith(".tmp"));
  const staged = walk(host.staging);
  if (temps.length || staged.length) {
    c.note(`left on disk after the kills: ${temps.length} blob-store .tmp files (${Math.round(temps.reduce((s, f) => s + statSync(f).size, 0) / 1048576)} MB), ${staged.length} staged uploads (${Math.round(staged.reduce((s, f) => s + statSync(f).size, 0) / 1048576)} MB)`);
  }
  await checkNoLocks(c, host, null, "after the uploads");
  await host.stop();
  if (staged.length) {
    // A start sweeps staged files nobody has written for an hour: age them, start again.
    const old = new Date(Date.now() - 2 * 3600 * 1000);
    for (const f of staged) utimesSync(f, old, old);
    await host.start();
    const left = walk(host.staging);
    c.check(left.length === 0, `the next start (files aged two hours) left ${left.length} staged uploads: ${left.join(", ")}`);
    await host.stop();
  }
}

// 5. kill -9 of the target host during sync pull
async function caseSync(c) {
  const N = 650;
  createDatabase("crash_sync_src");
  createDatabase("crash_sync_dst");
  const source = await new Host("sync-source", PORT_B, "crash_sync_src").start();
  await seedSite(source);
  await seedArticles(source, N);
  const token = (await api(source, "POST", "/tokens", { name: "sync", scopes: ["content:read"] })).secret;
  c.check(token, "no token for the sync source");
  const target = await new Host("sync-target", PORT_C, "crash_sync_dst", { Aronia__Sync__Sources__src__Url: source.url, Aronia__Sync__Sources__src__Token: token }).start();
  // The source's feed trails its commits: wait until it lists the seed.
  await until(async () => (await call(source, "GET", "/sync/changes?limit=1")).json?.items?.length > 0, 30_000, 500);

  const times = [];
  const steps = [];
  let calls = 0;
  let kills = 0;
  // Kill during pages 2, 4, 6 and 8.
  const killOn = new Set([2, 4, 6, 8]);
  let last = null;
  for (let guard = 0; guard < 60; guard++) {
    calls++;
    const avg = times.length ? times.reduce((a, b) => a + b, 0) / times.length : 400;
    const request = call(target, "POST", "/sync/pull", { source: "src", scrub: true }, { timeoutMs: 120_000 });
    if (killOn.has(calls)) {
      await sleep(Math.round(avg * (0.3 + 0.15 * kills)));
      await target.kill9();
      kills++;
      const r = await request;
      steps.push(`kill(${r.status ? `${r.status} ${r.json?.step}` : "no answer"})`);
      await target.start();
      continue;
    }
    const r = await request;
    if (!c.check(r.status === 200, `sync.pull answered ${r.status}: ${r.text?.slice(0, 300)}`)) {
      break;
    }
    times.push(r.ms);
    last = r.json;
    steps.push(`${last.step}${last.more ? "+" : ""}`);
    if (!last.more && last.step === "upToDate") {
      break;
    }
  }
  c.note(`pull steps: ${steps.join(" ")}`);
  c.check(last?.step === "upToDate", `the pulls didn't end up to date: ${JSON.stringify(last)?.slice(0, 300)}`);
  const ids = (db) => new Set(rows(db, "SELECT entry_id FROM published_documents WHERE type = 'article'").map((r) => r[0]));
  const src = ids("crash_sync_src");
  const dst = ids("crash_sync_dst");
  const lost = [...src].filter((id) => !dst.has(id));
  const extra = [...dst].filter((id) => !src.has(id));
  c.check(src.size === N && lost.length === 0 && extra.length === 0, `source has ${src.size} articles, target ${dst.size}: ${lost.length} lost, ${extra.length} extra`);
  const dupRoutes = num("crash_sync_dst", "SELECT count(*) FROM (SELECT entry_id FROM routes WHERE kind = 'canonical' GROUP BY entry_id, locale HAVING count(*) > 1) d");
  c.check(dupRoutes === 0, `${dupRoutes} entries have two canonical routes on the target`);
  const entries = num("crash_sync_dst", "SELECT count(*) FROM entries WHERE type = 'article'");
  c.check(entries === N, `the target has ${entries} article entries, the source ${N}`);
  const stuck = rows("crash_sync_dst", "SELECT id, state FROM changesets WHERE kind = 'sync' AND state NOT IN ('published', 'abandoned')");
  c.check(stuck.length === 0, `sync changesets left unpublished on the target: ${JSON.stringify(stuck)}`);
  const sources = await api(target, "GET", "/sync/sources");
  const cursor = sources.items?.find((s) => s.name === "src")?.cursor ?? JSON.stringify(sources).slice(0, 200);
  const syncEntries = num("crash_sync_dst", "SELECT count(*) FROM sync_entries WHERE source = 'src'");
  const conflicts = num("crash_sync_dst", "SELECT count(*) FROM sync_entries WHERE source = 'src' AND conflict");
  c.check(conflicts === 0, `${conflicts} entries are recorded as conflicts`);
  c.note(`target cursor ${cursor}, ${syncEntries} sync_entries rows, ${kills} kills`);
  // Round 2: one page of changes on the source; the call after that page (the step that publishes the sync changeset) is killed.
  await applyPlan(source, Array.from({ length: 30 }, (_, i) => ({ set: { $key: articleKey(i) }, locale: "en", fields: { summary: "round two" } })), { title: "Round two" });
  const round2 = [];
  const [pulled] = await until(async () => {
    const r = await call(target, "POST", "/sync/pull", { source: "src", scrub: true }, { timeoutMs: 60_000 });
    round2.push(r.json?.step);
    return r.json?.step === "pulled" ? r : null;
  }, 30_000, 500);
  c.check(pulled, `round two never pulled a page: ${round2.join(" ")}`);
  const publishCall = call(target, "POST", "/sync/pull", { source: "src", scrub: true }, { timeoutMs: 60_000 });
  await sleep(Math.round((pulled?.ms ?? 300) * 0.5));
  await target.kill9();
  const killed = await publishCall;
  round2.push(`kill(${killed.status ? `${killed.status} ${killed.json?.step}` : "no answer"})`);
  await target.start();
  for (let i = 0; i < 20; i++) {
    const r = await call(target, "POST", "/sync/pull", { source: "src", scrub: true }, { timeoutMs: 60_000 });
    round2.push(r.json?.step ?? r.status);
    if (r.json?.step === "upToDate") {
      break;
    }
  }
  c.note(`round two: ${round2.join(" ")}`);
  const changed = num("crash_sync_dst", "SELECT count(*) FROM published_documents WHERE type = 'article' AND doc->'fields'->>'summary' = 'round two'");
  c.check(changed === 30, `round two: ${changed} of 30 changed articles came over`);
  const stuck2 = rows("crash_sync_dst", "SELECT id, state FROM changesets WHERE kind = 'sync' AND state NOT IN ('published', 'abandoned')");
  c.check(stuck2.length === 0, `round two: sync changesets left unpublished: ${JSON.stringify(stuck2)}`);
  const syncEvents = num("crash_sync_dst", "SELECT count(*) FROM events WHERE type = 'changeset.published' AND changeset_id IN (SELECT id FROM changesets WHERE kind = 'sync')");
  const syncChangesets = num("crash_sync_dst", "SELECT count(*) FROM changesets WHERE kind = 'sync' AND state = 'published'");
  c.check(syncEvents === syncChangesets, `${syncEvents} changeset.published events for ${syncChangesets} published sync changesets`);
  await checkNoLocks(c, target, uuid5(articleKey(3)), "the target after the pulls");
  await target.stop();
  await source.stop();
}

// 6. Postgres restarted under a light read/write load
async function casePostgres(c) {
  const db = "crash_pg";
  createDatabase(db);
  const host = await new Host("postgres", PORT_A, db).start();
  await seedSite(host);
  await seedArticles(host, 20);
  const samples = [];
  let running = true;
  const loop = async (kind, everyMs, fn) => {
    let i = 0;
    while (running) {
      const t = now();
      const r = await fn(i++);
      samples.push({ kind, t, status: r.status, code: r.json?.code, reason: r.json?.reason, type: r.type, ms: Math.round(r.ms), error: r.error });
      await sleep(Math.max(0, everyMs - (now() - t)));
    }
  };
  const health = async () => {
    const t0 = now();
    try {
      const r = await fetch(`${host.url}/health/ready`, { signal: AbortSignal.timeout(30_000) });
      return { status: r.status, type: r.headers.get("content-type") ?? "", ms: now() - t0, json: null };
    } catch (error) {
      return { status: 0, error: String(error?.name), ms: now() - t0, type: "" };
    }
  };
  const loops = [
    loop("read", 100, (i) => call(host, "GET", `/entries/${uuid5(articleKey(i % 20))}?select=heading`, undefined, { query: true, timeoutMs: 30_000 })),
    loop("route", 200, (i) => call(host, "GET", `/sites/main/resolve?path=${encodeURIComponent(`/news/2027/a-${i % 20}`)}`, undefined, { query: true, timeoutMs: 30_000 })),
    loop("write", 250, (i) => call(host, "PATCH", `/entries/${uuid5(articleKey(i % 20))}`, { target: "shared", locale: "en", set: { summary: `w${i}` } }, { timeoutMs: 30_000 })),
    loop("health", 500, health),
  ];
  const pgReady = () => until(() => {
    try {
      execFileSync(CONTAINER_CLI, ["exec", CONTAINER, "pg_isready", "-h", "127.0.0.1", "-p", PG_PORT, "-U", "postgres"], { stdio: "ignore" });
      return true;
    } catch {
      return false;
    }
  }, 60_000, 200);
  // A: podman restart (Postgres is back within a second or so: pooled connections break under the load).
  await sleep(3000);
  const restartAt = now();
  execFileSync(CONTAINER_CLI, ["restart", "-t", "5", CONTAINER], { stdio: "ignore" });
  await pgReady();
  c.note(`podman restart: Postgres was back in ${Math.round((now() - restartAt) / 100) / 10} s`);
  await sleep(15_000);
  // B: a longer outage (stop, 12 s down, start), where requests must get typed 503s and /health/ready must say so.
  execFileSync(CONTAINER_CLI, ["stop", "-t", "5", CONTAINER], { stdio: "ignore" });
  const stoppedAt = now();
  await sleep(12_000);
  execFileSync(CONTAINER_CLI, ["start", CONTAINER], { stdio: "ignore" });
  await pgReady();
  const upAt = now();
  c.note(`podman stop/start: Postgres was down for ${Math.round((upAt - stoppedAt) / 100) / 10} s`);
  await sleep(20_000);
  running = false;
  await Promise.all(loops);
  c.check(host.proc.exitCode === null, "the host exited while Postgres restarted");
  writeFileSync(join(WORK, "postgres-samples.json"), JSON.stringify(samples.map((s) => ({ ...s, t: Math.round(s.t - restartAt) }))));
  const aroundRestart = samples.filter((s) => s.t >= restartAt - 500 && s.t <= restartAt + 10_000);

  const during = samples.filter((s) => s.t >= stoppedAt + 1000 && s.t <= upAt - 1000);
  const after = samples.filter((s) => s.t >= upAt + 10_000);
  const key = (s) => `${s.kind}:${s.status}${s.code ? `/${s.code}/${s.reason}` : ""}`;
  const byStatus = (list) => list.reduce((m, s) => ((m[key(s)] = (m[key(s)] ?? 0) + 1), m), {});
  c.note(`around podman restart: ${JSON.stringify(byStatus(aroundRestart))}`);
  c.note(`while stopped: ${JSON.stringify(byStatus(during))}`);
  c.note(`10 s after: ${JSON.stringify(byStatus(after))}`);
  const slow = samples.filter((s) => s.ms > 15_000);
  c.check(slow.length === 0, `${slow.length} requests hung more than 15 s: ${JSON.stringify(slow.slice(0, 3))}`);
  const api5xx = samples.filter((s) => s.kind !== "health" && s.status >= 500);
  const untyped = api5xx.filter((s) => !(s.type.startsWith("application/problem+json") && s.code && s.code !== "internal"));
  c.check(untyped.length === 0, `${untyped.length} of ${api5xx.length} failed API requests weren't typed problems (e.g. ${JSON.stringify(untyped[0])})`);
  const not503 = api5xx.filter((s) => s.status !== 503);
  c.check(not503.length === 0, `${not503.length} failed API requests weren't 503 (e.g. ${JSON.stringify(not503[0])})`);
  const refused = samples.filter((s) => s.status === 0);
  c.check(refused.length === 0, `${refused.length} requests got no answer (e.g. ${JSON.stringify(refused[0])})`);
  c.check(during.some((s) => s.kind === "health" && s.status === 503), "/health/ready never answered 503 while Postgres was down");
  c.check(after.filter((s) => s.kind === "health").every((s) => s.status === 200), "/health/ready isn't 200 after Postgres came back");
  const afterFailures = after.filter((s) => s.status !== 200);
  c.check(afterFailures.length === 0, `${afterFailures.length} requests failed 10 s after Postgres came back (e.g. ${JSON.stringify(afterFailures[0])})`);
  await touch(host, 1, "after the restart");
  await checkNoLocks(c, host, uuid5(articleKey(2)), "after Postgres came back");
  const loopErrors = (host.logText().match(/loop failed|failed unexpectedly/g) ?? []).length;
  c.note(`${loopErrors} background-loop failures logged`);
  await host.stop();
}

// 7. The blob directory made read-only
async function caseReadonly(c) {
  const db = "crash_readonly";
  createDatabase(db);
  const host = await new Host("readonly", PORT_A, db).start();
  const hero = readFileSync(join(ROOT, "samples/seed/files/autumn-fjord.jpg"));
  const up = await upload(host, hero, {});
  c.check(up.status === 201, `the first upload answered ${up.status}: ${up.text?.slice(0, 300)}`);
  const sha = up.json.blob.sha256;
  const asset = await api(host, "POST", "/entries", { type: "image", locale: "en", fields: { blob: { sha256: sha, name: "autumn-fjord.jpg" }, alt: "A fjord in autumn" } });
  const assetId = asset.entry.id;
  await api(host, "POST", `/entries/${assetId}/publish`, {});
  const read = await call(host, "GET", `/entries/${assetId}`, undefined, { query: true });
  const url = read.json?.fields?.blob?.url;
  c.check(url, `the published image has no URL: ${read.text?.slice(0, 200)}`);
  const stored = readFileSync(join(host.blobs, scalar(db, `SELECT storage_key FROM blobs WHERE sha256 = '${sha}'`)));
  const fetchAsset = async (suffix = "") => {
    const r = await fetch(`${host.url}${url}${suffix}`, { signal: AbortSignal.timeout(30_000) });
    const bytes = Buffer.from(await r.arrayBuffer());
    if (r.status >= 500) {
      serverErrors.push({ host: host.name, method: "GET", path: url + suffix, status: r.status, type: r.headers.get("content-type") ?? "" });
    }
    return { status: r.status, bytes, type: r.headers.get("content-type") ?? "" };
  };
  const before = await fetchAsset();
  c.check(before.status === 200 && before.bytes.equals(stored), `the asset answered ${before.status} before the chmod`);

  const all = dirs(host.blobs);
  for (const dir of all.reverse()) {
    chmodSync(dir, 0o555);
  }
  try {
    const other = randomBytes(256 * 1024);
    const refused = await upload(host, other, {});
    c.note(`an upload into the read-only blob store answered ${refused.status} ${refused.json?.code ?? ""}/${refused.json?.reason ?? ""}`);
    c.check(refused.status >= 400 && typed(refused), `an upload into the read-only blob store answered ${refused.status} ${refused.type}: ${refused.text?.slice(0, 300)}`);
    const otherSha = createHash("sha256").update(other).digest("hex");
    c.check(num(db, `SELECT count(*) FROM blobs WHERE sha256 = '${otherSha}'`) === 0, "the refused upload left a blob row");
    const during = await fetchAsset();
    c.check(during.status === 200 && during.bytes.equals(stored), `reading the existing asset answered ${during.status} while the store was read-only`);
    const transform = await fetchAsset("&w=64&fmt=webp");
    c.note(`a new transform of the existing image (its cache not writable) answered ${transform.status} ${transform.type}`);
    c.check(transform.status === 200 || (transform.status < 500 && transform.type.startsWith("application/problem+json")) || (transform.status >= 500 && transform.type.startsWith("application/problem+json") && !transform.bytes.toString().includes('"internal"')),
      `a transform while the store was read-only answered ${transform.status} ${transform.type} ${transform.bytes.toString().slice(0, 200)}`);
    const again = await upload(host, other, {});
    c.check(again.status === refused.status, `a second upload answered ${again.status}, the first ${refused.status}`);
  } finally {
    for (const dir of dirs(host.blobs)) {
      chmodSync(dir, 0o755);
    }
  }
  const other = randomBytes(256 * 1024);
  const works = await upload(host, other, {});
  c.check(works.status === 201, `an upload after the chmod back answered ${works.status}: ${works.text?.slice(0, 300)}`);
  checkBlobRows(c, host, "after the chmod back");
  await checkNoLocks(c, host, null, "after the read-only store");
  await host.stop();
}

// 8. The webhook receiver gone, then back
async function caseReceiver(c) {
  const db = "crash_receiver";
  createDatabase(db);
  const host = await new Host("receiver", PORT_A, db).start();
  const receiver = new Receiver(RECEIVER_PORT);
  try {
    await seedSite(host);
    await seedArticles(host, 30);
    await createWebhook(host, "gone");
    const webhookId = scalar(db, "SELECT id FROM webhooks WHERE name = 'gone'");
    const cpu0 = host.cpuSeconds();
    const log0 = statSync(host.logPath).size;
    const t0 = now();
    for (let i = 0; i < 5; i++) {
      await touch(host, i, `while the receiver is gone ${i}`);
    }
    const outage = 50_000;
    await sleep(outage - (now() - t0));
    const cpu = host.cpuSeconds() - cpu0;
    const logBytes = statSync(host.logPath).size - log0;
    const attempts = rows(db, `SELECT max(attempts), sum(attempts), count(*) FROM webhook_deliveries WHERE webhook_id = '${webhookId}'`)[0].map(Number);
    const failures = num(db, `SELECT failures FROM webhooks WHERE id = '${webhookId}'`);
    c.note(`${outage / 1000} s with the receiver gone: ${cpu.toFixed(1)} CPU s (${((cpu / (outage / 1000)) * 100).toFixed(1)} %), ${Math.round(logBytes / 1024)} KB of log, ${attempts[2]} deliveries with ${attempts[1]} attempts (at most ${attempts[0]} each), webhook failures ${failures}`);
    c.check(cpu / (outage / 1000) < 0.1, `the host used ${((cpu / (outage / 1000)) * 100).toFixed(1)} % CPU while the receiver was gone`);
    c.check(logBytes < 200 * 1024, `the host logged ${Math.round(logBytes / 1024)} KB while the receiver was gone`);
    c.check(attempts[0] <= 3, `a delivery was attempted ${attempts[0]} times in ${outage / 1000} s (it should back off from 30 s)`);
    await receiver.start();
    const back = now();
    const [done] = await until(() => {
      const s = deliveryStates(db, webhookId);
      return Object.keys(s).every((k) => k === "succeeded") ? s : null;
    }, 240_000, 1000);
    const catchUp = Math.round((now() - back) / 1000);
    c.note(done ? `after the receiver came back every delivery succeeded in ${catchUp} s (the backoff's next attempt)` : `${catchUp} s after the receiver came back: ${JSON.stringify(deliveryStates(db, webhookId))}`);
    c.check(done, `deliveries didn't catch up within 240 s: ${JSON.stringify(deliveryStates(db, webhookId))}`);
    c.check(num(db, `SELECT count(*) FROM webhooks WHERE id = '${webhookId}' AND enabled`) === 1, "the webhook was disabled");

    // A busier outage: more queued deliveries than Aronia:Webhooks:FailureThreshold (20), each failing once.
    await receiver.stop();
    for (let i = 0; i < 25; i++) {
      await touch(host, i, `burst ${i}`);
    }
    await until(() => num(db, `SELECT count(*) FROM webhook_deliveries WHERE webhook_id = '${webhookId}' AND attempts >= 1 AND state = 'pending'`) >= 21, 60_000, 1000);
    const disabled = num(db, `SELECT count(*) FROM webhooks WHERE id = '${webhookId}' AND NOT enabled`) === 1;
    await receiver.start();
    const [caught] = await until(() => {
      const s = deliveryStates(db, webhookId);
      return Object.keys(s).every((k) => k === "succeeded") ? s : null;
    }, 150_000, 2000);
    c.note(`a burst of 25 publishes during a short outage: the webhook was ${disabled ? "DISABLED" : "still enabled"}; ${caught ? "caught up" : `not caught up after 150 s: ${JSON.stringify(deliveryStates(db, webhookId))}`}`);
    c.check(caught, `after a short outage with 25 queued deliveries the webhook ${disabled ? "was disabled" : "didn't catch up"} (failures count across deliveries: one failed attempt each reaches the threshold of 20)`);
    await checkNoLocks(c, host, null, "after the receiver came back");
  } finally {
    await receiver.stop();
    await host.stop();
  }
}

// 9. A scheduled changeset whose time passes while the host is down
async function caseScheduled(c) {
  const db = "crash_scheduled";
  createDatabase(db);
  const host = await new Host("scheduled", PORT_A, db).start();
  await seedSite(host);
  await seedArticles(host, 3);
  const changeset = (await api(host, "POST", "/changesets", { title: "Scheduled" })).id;
  for (let i = 0; i < 3; i++) {
    await api(host, "PATCH", `/entries/${uuid5(articleKey(i))}`, { changeset, locale: "en", set: { heading: `Scheduled ${i}` } });
  }
  const publishAt = new Date(Date.now() + 15_000).toISOString();
  const scheduled = await call(host, "POST", `/changesets/${changeset}/schedule`, { publishAt });
  c.check(scheduled.status === 200, `scheduling answered ${scheduled.status}: ${scheduled.text?.slice(0, 300)}`);
  await host.kill9();
  await sleep(Math.max(0, new Date(publishAt).getTime() + 10_000 - Date.now()));
  c.check(scalar(db, `SELECT state FROM changesets WHERE id = '${changeset}'`) === "scheduled", "the changeset isn't scheduled while the host is down");
  await host.start();
  const [published, ms] = await until(() => scalar(db, `SELECT state FROM changesets WHERE id = '${changeset}'`) === "published", 90_000, 250);
  c.note(`the changeset was published ${Math.round(ms / 100) / 10} s after the host became ready`);
  c.check(published, `the changeset is ${scalar(db, `SELECT state FROM changesets WHERE id = '${changeset}'`)} 90 s after the restart`);
  c.check(ms <= 60_000, `publishing took ${Math.round(ms / 1000)} s after the restart (bar: 60 s)`);
  await sleep(6000);
  const events = num(db, `SELECT count(*) FROM events WHERE changeset_id = '${changeset}' AND type = 'changeset.published'`);
  c.check(events === 1, `${events} changeset.published events for the scheduled changeset`);
  const headings = num(db, "SELECT count(*) FROM published_documents WHERE type = 'article' AND doc->'fields'->>'heading' LIKE 'Scheduled %'");
  c.check(headings === 3, `${headings} of 3 articles carry the scheduled headings`);
  await checkNoLocks(c, host, uuid5(articleKey(0)), "after the scheduled publish");
  await host.stop();
}

const cases = [
  ["publish", casePublish],
  ["run", caseRun],
  ["webhook", caseWebhook],
  ["upload", caseUpload],
  ["sync", caseSync],
  ["postgres", casePostgres],
  ["readonly", caseReadonly],
  ["receiver", caseReceiver],
  ["scheduled", caseScheduled],
];

// ---------------------------------------------------------------------------------------------------------------------

const wanted = process.argv.slice(2);
const selected = cases.filter(([name], i) => wanted.length === 0 || wanted.includes(name) || wanted.includes(String(i + 1)));
const results = [];
const memory = setInterval(() => {
  for (const pid of started) {
    try {
      const status = readFileSync(`/proc/${pid}/status`, "utf8");
      peakRss = Math.max(peakRss, Number(/VmRSS:\s+(\d+)/.exec(status)[1]) / 1024);
    } catch {
      // gone
    }
  }
}, 2000);
for (const [name, run] of selected) {
  const c = new Case(name);
  log(`\n\x1b[1m== ${cases.findIndex(([n]) => n === name) + 1}. ${name}\x1b[0m`);
  const errorsBefore = serverErrors.length;
  const t0 = now();
  try {
    await run(c);
  } catch (error) {
    c.failures.push(`the case stopped: ${error?.stack ?? error}`);
    log(`  \x1b[31mERROR\x1b[0m ${error?.stack ?? error}`);
  }
  for (const pid of [...started]) {
    try {
      process.kill(pid, "SIGKILL");
    } catch {
      // gone
    }
  }
  const untyped = serverErrors.slice(errorsBefore).filter((e) => !(e.type.startsWith("application/problem+json") && e.code && e.code !== "internal"));
  c.check(untyped.length === 0, `untyped server errors: ${JSON.stringify(untyped.slice(0, 5))}${untyped.length > 5 ? ` (+${untyped.length - 5})` : ""}`);
  results.push({ name, pass: c.failures.length === 0, seconds: Math.round((now() - t0) / 1000), failures: c.failures, notes: c.notes });
  log(c.failures.length === 0 ? `  \x1b[32mPASS\x1b[0m ${name}` : `  \x1b[31mFAIL\x1b[0m ${name} (${c.failures.length})`);
}
clearInterval(memory);
const summary = results.map((r) => `${r.pass ? "PASS" : "FAIL"}  ${r.name.padEnd(10)} ${String(r.seconds).padStart(4)} s${r.failures.map((f) => `\n        - ${f}`).join("")}`).join("\n")
  + `\npeak host RSS: ${Math.round(peakRss)} MB\n`;
writeFileSync(join(WORK, "summary.txt"), summary);
writeFileSync(join(WORK, "summary.json"), JSON.stringify({ results, serverErrors, peakRssMb: Math.round(peakRss) }, null, 2));
process.exit(results.every((r) => r.pass) ? 0 : 1);
