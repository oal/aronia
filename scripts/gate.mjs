#!/usr/bin/env node
// The local Aronia gate. scripts/gate.sh is its thin wrapper.
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import net from "node:net";
import crypto from "node:crypto";
import { spawn, spawnSync, execFileSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import {
  effectiveStep, selectSteps, stepDefinition, resultKey, environmentForStep, verifyTrx,
  looksSeededSource, looksSeededMessage, displayNameFilter, missingRequiredTests, summarize, formatSummaryTable,
  testArguments, mayRunFullGate, runsAlone, e2eSlotsFor,
} from "./gate-lib.mjs";
const LOCK_FD = 9, DEFAULT_SLOTS = 3, DEFAULT_MIN_MEMORY = 16 * 1024 ** 3, DEFAULT_MIN_GROUP_MEMORY = 8 * 1024 ** 3, DEFAULT_STOP_GRACE_MS = 60_000;
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const closeQuietly = (fd) => { try { if (fd !== null && fd !== undefined) fs.closeSync(fd); } catch { /* closed */ } };
const lockStdio = (fd) => { const s = Array(LOCK_FD).fill("ignore"); s[2] = "pipe"; s[LOCK_FD] = fd; return s; };
function git(root, args) {
  try { return execFileSync("git", args, { cwd: root, encoding: "utf8", maxBuffer: 128 * 1024 * 1024, stdio: ["ignore", "pipe", "pipe"] }); }
  catch (e) { throw new Error(`git ${args.join(" ")} failed: ${(e.stderr || e.message || "").toString().trim()}`); }
}
const gitStatus = (root) => git(root, ["status", "--porcelain", "--untracked-files=all"]);
const requireFlock = () => {
  const r = spawnSync("flock", ["--version"], { stdio: "ignore" });
  if (r.error || r.status !== 0) throw new Error("scripts/gate.sh needs util-linux's flock command");
};
function parseArgs(argv) {
  const o = { base: "origin/main", quick: false, full: false, all: false, nightly: false, plan: false, fresh: false, only: null, help: false };
  const next = (arg, i) => { if (i + 1 >= argv.length) throw new Error(`${arg} needs a value`); return argv[i + 1]; };
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    if (arg === "--quick") o.quick = true;
    else if (arg === "--full") o.full = true;
    else if (arg === "--all") o.all = true;
    else if (arg === "--nightly") o.nightly = true;
    else if (arg === "--plan") o.plan = true;
    else if (arg === "--fresh") o.fresh = true;
    else if (arg === "--help" || arg === "-h") o.help = true;
    else if (arg === "--base") o.base = next(arg, i++);
    else if (arg.startsWith("--base=")) o.base = arg.slice(7);
    else if (arg === "--only") o.only = next(arg, i++);
    else if (arg.startsWith("--only=")) o.only = arg.slice(7);
    else throw new Error(`unknown option '${arg}'`);
  }
  const modes = ["quick", "full", "all", "nightly", "only"].filter((m) => o[m]);
  if (modes.length > 1) throw new Error(`--${modes[0]} cannot be combined with --${modes[1]}`);
  if (!modes.length) o.quick = true;
  return o;
}
const usage = `Usage: scripts/gate.sh [options]
Without an option it is the quick check, for a batch of approved branches after a fix. A branch before its review needs no gate.
  --quick           the quick check: build, unit tests, the suites on SQLite and pnpm test, by the files changed against
                    origin/main (the merge base); no E2E scripts and no timing tests
  --full            the full gate, once for approved branches merged together in a gate/<name> branch: every suite on both
                    storages, the timing tests one at a time, and the E2E scripts of the changed paths
  --all             the full gate with every step but the stress scripts (a release)
  --nightly         every step and the load, upgrade and crash scripts, with longer property runs
--full, --all and --nightly run on main, gate/* and release/* branches only, one at a time over all worktrees.
  --only a,b        run the named steps (and what they need); cannot combine with the modes above
  --plan            print selected and left-out steps, reasons, and each step's last result; run nothing
  --base <ref>      compare against <ref> instead of origin/main
  --fresh           ignore kept passes
  -h, --help        show this help
E2E steps run beside the suites, longest first, in a queue of their own; timing and stress steps run alone.
ARONIA_GATE_SLOTS changes the step queue limit (default 3), ARONIA_GATE_E2E_SLOTS the E2E one (default by CPU count).
The queues and kept results are shared by all worktrees of one clone under its git common directory.`;
function readCount(given, name, variable, fallback) {
  if (given !== undefined) {
    if (!Number.isInteger(given) || given < 1) throw new Error(`${name} must be a positive integer`);
    return given;
  }
  const raw = process.env[variable];
  if (raw === undefined || raw === "") return fallback;
  const n = Number(raw);
  if (!Number.isInteger(n) || n < 1) throw new Error(`${variable} '${raw}' is not a positive integer`);
  return n;
}
function createStop() {
  let stopped = false;
  const listeners = new Set();
  return {
    get stopped() { return stopped; },
    onStop(fn) { if (stopped) { fn(); return () => {}; } listeners.add(fn); return () => listeners.delete(fn); },
    stop() {
      if (stopped) return;
      stopped = true;
      for (const fn of [...listeners]) { listeners.delete(fn); try { fn(); } catch { /* ignore */ } }
    },
  };
}
const openLock = (file) => { fs.mkdirSync(path.dirname(file), { recursive: true }); return fs.openSync(file, "a+"); };
function tryFlock(fd, shared = false) {
  const r = spawnSync("flock", [...(shared ? ["-s"] : []), "-n", String(LOCK_FD)], { stdio: lockStdio(fd), encoding: "utf8" });
  if (r.error) throw new Error(`flock failed: ${r.error.message}`);
  if (r.status === 0) return true;
  if (r.status === 1 && !String(r.stderr || "").trim()) return false;
  throw new Error(`flock failed (exit ${r.status}): ${String(r.stderr || "").trim()}`);
}
function startFlockWait(fd, stop, shared = false) {
  const child = spawn("flock", [...(shared ? ["-s"] : []), String(LOCK_FD)], { stdio: lockStdio(fd) });
  let stderr = "", settled = false;
  child.stderr.on("data", (c) => (stderr += c));
  const promise = new Promise((resolve, reject) => {
    const off = stop.onStop(() => child.kill("SIGTERM"));
    const done = (ok, error) => {
      if (settled) return;
      settled = true; off();
      if (error) reject(error); else resolve(ok);
    };
    child.on("error", (e) => done(false, e));
    child.on("close", (code) => {
      if (stop.stopped) done(false);
      else if (code === 0) done(true);
      else done(false, new Error(`flock failed (exit ${code}): ${stderr.trim()}`));
    });
  });
  return { promise, cancel() { if (!settled) child.kill("SIGTERM"); } };
}
async function waitFlock(fd, stop, shared = false) {
  const wait = startFlockWait(fd, stop, shared);
  try { return await wait.promise; } catch (e) { if (stop.stopped) return false; throw e; }
}
function makeRelease(fd) {
  let closed = false;
  return () => { if (closed) return; closed = true; closeQuietly(fd); };
}
/** One full gate at a time over all worktrees; whoever waits is told who has it. */
async function fullGateLock(sharedDir, root, branch, stop, write) {
  const holder = path.join(sharedDir, "names", "full-gate.json");
  let who = "";
  try { const h = JSON.parse(fs.readFileSync(holder, "utf8")); who = ` (last taken by ${h.branch} in ${h.where} at ${h.since})`; } catch { /* none yet */ }
  const lock = await acquireNamedLock(sharedDir, "full-gate", stop, write, `the clone's one full gate${who}`);
  if (lock) writeAtomic(holder, `${JSON.stringify({ branch, where: root, since: new Date().toISOString() })}\n`);
  return lock;
}
async function acquireNamedLock(sharedDir, name, stop, write, label = name) {
  const fd = openLock(path.join(sharedDir, "names", `${name}.lock`));
  try {
    if (tryFlock(fd)) return { fd, release: makeRelease(fd) };
    if (write) write(`Waiting for another gate holding ${label}...\n`);
    if (await waitFlock(fd, stop)) return { fd, release: makeRelease(fd) };
    closeQuietly(fd);
    return null;
  } catch (e) { closeQuietly(fd); throw e; }
}
// A step takes one slot, never more: one that held a slot while it waited for the others kept every gate waiting for hours.
async function acquireSlot(sharedDir, count, stop, queue = "slots") {
  const waiters = [];
  let winner = null;
  try {
    for (let i = 0; i < count; i++) {
      const fd = openLock(path.join(sharedDir, queue, `slot-${i}.lock`));
      const waiter = { fd };
      waiters.push(waiter);
      Object.assign(waiter, startFlockWait(fd, stop));
    }
    winner = await new Promise((resolve, reject) => {
      let left = waiters.length, settled = false;
      for (const w of waiters) w.promise.then((ok) => {
        if (settled) return;
        if (ok) { settled = true; resolve(w); }
        else if (--left === 0) { settled = true; resolve(null); }
      }, (e) => { if (!settled) { settled = true; reject(e); } });
      if (stop.stopped) { settled = true; resolve(null); }
    });
  } finally {
    const pending = [];
    for (const w of waiters) if (w !== winner) {
      w.cancel?.();
      closeQuietly(w.fd);
      if (w.promise) pending.push(w.promise);
    }
    await Promise.allSettled(pending);
  }
  return winner ? { fd: winner.fd, release: makeRelease(winner.fd) } : null;
}
function probePortOn(port, host) {
  return new Promise((resolve) => {
    const server = net.createServer();
    server.once("error", (e) => resolve(e.code === "EADDRNOTAVAIL" || e.code === "EAFNOSUPPORT"));
    server.listen({ port, host, exclusive: true }, () => server.close(() => resolve(true)));
  });
}
const probePort = async (port) => (await probePortOn(port, "127.0.0.1")) && (await probePortOn(port, "::1"));
async function reservePorts(sharedDir, families, stop, options = {}) {
  if (!families?.length) return { env: {}, lockFds: [], release: () => {} };
  const rng = options.rng ?? Math.random, probe = options.probePort ?? probePort;
  const lo = options.range?.[0] ?? 10000, max = options.range?.[1] ?? 30000;
  const used = new Set(), fds = [], env = {};
  const releaseAll = () => { for (const fd of fds.splice(0)) closeQuietly(fd); };
  try {
    for (const family of families) {
      const offsets = family.offsets ?? [0], hi = Math.min(max, 32767 - Math.max(...offsets));
      if (hi < lo) throw new Error(`no port range for ${family.env}`);
      const range = hi - lo + 1, start = lo + Math.floor(rng() * range);
      let chosen = null;
      for (let k = 0; k < range && !chosen; k++) {
        if (stop.stopped) { releaseAll(); return null; }
        const base = lo + ((start - lo + k) % range);
        if (offsets.some((o) => used.has(base + o))) continue;
        const candidate = [];
        let ok = true;
        for (const o of offsets) {
          const fd = openLock(path.join(sharedDir, "ports", `${base + o}.lock`));
          if (!tryFlock(fd)) { closeQuietly(fd); ok = false; break; }
          candidate.push({ port: base + o, fd });
        }
        if (ok) for (const item of candidate) if (!(await probe(item.port))) { ok = false; break; }
        if (ok) chosen = { base, candidate };
        else for (const item of candidate) closeQuietly(item.fd);
      }
      if (!chosen) throw new Error(`no free ports for ${family.env} below 32768`);
      for (const item of chosen.candidate) { fds.push(item.fd); used.add(item.port); }
      env[family.env] = String(chosen.base);
    }
    let released = false;
    return { env, lockFds: [...fds], release() { if (!released) { released = true; releaseAll(); } } };
  } catch (e) { releaseAll(); throw e; }
}
function readMemory(options) {
  if (options.availableMemoryBytes) return options.availableMemoryBytes();
  try {
    const m = /^MemAvailable:\s+(\d+)\s+kB$/m.exec(fs.readFileSync("/proc/meminfo", "utf8"));
    if (m) return Number(m[1]) * 1024;
  } catch { /* not Linux */ }
  return os.freemem();
}
/**
 * The folder of this process's control group and the mount it is in, or null. In a container with a cgroup namespace of its own (toolbox, distrobox) the
 * path starts above the namespace's root ("/../../app.slice/…"), and so does the root of the host's mount: the levels between them are looked up.
 */
export function findMemoryGroup(mountinfo, cgroup) {
  const own = /^0::(\/.*)$/m.exec(cgroup)?.[1];
  if (!own) return null;
  const split = (p) => { const parts = p.split("/").filter(Boolean); const ups = parts.filter((x) => x === "..").length; return { ups, names: parts.slice(ups) }; };
  const { ups, names } = split(own);
  for (const line of mountinfo.split("\n")) {
    const [before, after] = line.split(" - ");
    if (!after?.startsWith("cgroup2 ")) continue;
    const fields = before.split(" "), mount = fields[4], root = split(fields[3]);
    // The mount holds the group when its root is above it: by as many names in common, or by levels whose names the namespace hides.
    if (root.ups === ups ? root.names.some((n, i) => names[i] !== n) : root.ups < ups || root.names.length > 0) continue;
    let folders = [mount];
    for (let level = ups; level < root.ups; level++) {
      folders = folders.flatMap((f) => { try { return fs.readdirSync(f, { withFileTypes: true }).filter((d) => d.isDirectory()).map((d) => path.join(f, d.name)); } catch { return []; } });
    }
    const rest = names.slice(root.names.length);
    const found = folders.map((f) => path.join(f, ...rest)).filter((f) => fs.existsSync(path.join(f, "cgroup.procs")));
    if (found.length === 1) return { mount, folder: found[0] };
  }
  return null;
}
/**
 * What is left before a limit on this process's control group, or on one above it, slows it down (memory.high) or ends it (memory.max), and how much a step
 * needs there: at the level that is shortest of it, or null without a limit. What the kernel can take back (files in its cache, reclaimable slab) doesn't
 * count as used. The computer can have plenty free meanwhile: a desktop's memory guard (systemd-oomd) then ends whole sessions, the gate's among them.
 */
export function groupMemory({ mount, folder }) {
  let shortest = null;
  for (let f = folder; f.startsWith(mount); f = path.dirname(f)) {
    try {
      const read = (name) => fs.readFileSync(path.join(f, name), "utf8").trim();
      const limit = Math.min(...["memory.high", "memory.max"].map((n) => (read(n) === "max" ? Infinity : Number(read(n)))));
      if (Number.isFinite(limit)) {
        const reclaimable = [...read("memory.stat").matchAll(/^(?:inactive_file|active_file|slab_reclaimable) (\d+)$/gm)].reduce((sum, m) => sum + Number(m[1]), 0);
        const available = limit - Math.max(0, Number(read("memory.current")) - reclaimable);
        // Half of a small limit: a step must be able to start where nothing else runs.
        const min = Math.min(DEFAULT_MIN_GROUP_MEMORY, limit / 2);
        if (!shortest || available - min < shortest.available - shortest.min) shortest = { available, min };
      }
    } catch { /* the root has no such files */ }
    if (f === mount) break;
  }
  return shortest;
}
let ownGroup;
export function readGroup(options = {}, read = (name) => fs.readFileSync(name, "utf8")) {
  if (options.groupMemory) return options.groupMemory();
  if (options.availableMemoryBytes) return null;
  if (ownGroup === undefined) {
    try { ownGroup = findMemoryGroup(read("/proc/self/mountinfo"), read("/proc/self/cgroup")); } catch { ownGroup = null; }
  }
  return ownGroup && groupMemory(ownGroup);
}
/** What a step waits for, or null when there is memory for it. */
function memoryShortage(options) {
  const min = options.minMemoryBytes ?? DEFAULT_MIN_MEMORY;
  if (min <= 0) return null;
  const available = readMemory(options);
  if (available < min) return { available, min, where: "" };
  const group = readGroup(options);
  return group && group.available < group.min ? { ...group, where: " within this session's memory limit" } : null;
}
const memoryOk = (ctx) => !memoryShortage(ctx.options);
async function waitForMemory(ctx, stepName) {
  let announced = false;
  while (!ctx.stop.stopped) {
    const shortage = memoryShortage(ctx.options);
    if (!shortage) return true;
    if (!announced) {
      announced = true;
      ctx.write(`Waiting for memory for ${stepName}: ${(shortage.available / 1024 ** 3).toFixed(1)} GB available${shortage.where}, need ${(shortage.min / 1024 ** 3).toFixed(1)} GB\n`);
    }
    await new Promise((resolve) => {
      let off = () => {};
      const timer = setTimeout(() => { off(); resolve(); }, ctx.options.memoryPollMs ?? 1000);
      off = ctx.stop.onStop(() => { clearTimeout(timer); resolve(); });
    });
  }
  return false;
}
const shellQuote = (v) => `'${String(v).replaceAll("'", "'\\''")}'`;
function displayPath(root, file) {
  const rel = path.relative(root, file);
  return rel && !rel.startsWith("..") && !path.isAbsolute(rel) ? rel : file;
}
function writeAtomic(file, text) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  const tmp = `${file}.${process.pid}.${Math.random().toString(16).slice(2)}.tmp`;
  fs.writeFileSync(tmp, text); fs.renameSync(tmp, file);
}
const resultFile = (sharedDir, tree, name) => path.join(sharedDir, "results", tree, `${name}.json`);
function readLastResult(sharedDir, tree, name) {
  try { return JSON.parse(fs.readFileSync(resultFile(sharedDir, tree, name), "utf8")); } catch { return null; }
}
const isPid = (pid) => Number.isInteger(pid) && pid > 1;
const groupAlive = (pgid) => { if (!isPid(pgid)) return false; try { process.kill(-pgid, 0); return true; } catch (e) { return e.code === "EPERM"; } };
const signalGroup = (pgid, sig) => { if (!isPid(pgid)) return; try { process.kill(-pgid, sig); } catch { /* gone */ } };
async function supervise(cfg) {
  const lockFd = openLock(cfg.activeLock);
  const stop = createStop();
  let gateGone = false, child = null, pgid = null, childResult = null, finished = false;
  process.stdin.resume();
  const halt = () => { gateGone = true; stop.stop(); };
  for (const event of ["end", "close", "error"]) process.stdin.on(event, halt);
  // Whoever stops a gate may signal its whole process tree. Dying here would free the locks while the step still cleans up.
  for (const signal of ["SIGTERM", "SIGINT", "SIGHUP"]) process.on(signal, halt);
  const finish = (code, signal) => {
    if (finished) return;
    finished = true;
    try { process.stdout.write(`${JSON.stringify({ code, signal })}\n`); } catch { /* gate gone */ }
    closeQuietly(lockFd);
    process.exit(0);
  };
  // A step that was stopped has not passed, whatever its cleanup exits with.
  const finishStopped = () => finish(childResult?.code || null, childResult?.signal ?? "SIGTERM");
  const killGroup = async () => {
    if (!pgid) return;
    signalGroup(pgid, "SIGTERM");
    const deadline = Date.now() + cfg.graceMs;
    while (Date.now() < deadline && groupAlive(pgid)) await sleep(100);
    if (groupAlive(pgid)) {
      signalGroup(pgid, "SIGKILL");
      const end = Date.now() + 5000;
      while (Date.now() < end && groupAlive(pgid)) await sleep(50);
    }
  };
  try {
    if (!tryFlock(lockFd, true) && !(await waitFlock(lockFd, stop, true))) { closeQuietly(lockFd); process.exit(0); }
  } catch (e) {
    closeQuietly(lockFd);
    process.stderr.write(`gate supervisor: ${e.message}\n`);
    process.exit(1);
  }
  stop.onStop(() => {
    if (!child) return;
    killGroup().then(finishStopped);
  });
  if (gateGone) { closeQuietly(lockFd); process.exit(0); }
  const logFd = fs.openSync(cfg.logPath, "a");
  try {
    child = spawn("bash", ["-e", "-u", "-o", "pipefail", "-c", cfg.command], {
      cwd: cfg.cwd, env: cfg.env, detached: true, stdio: ["ignore", logFd, logFd],
    });
  } finally { closeQuietly(logFd); }
  pgid = child.pid;
  child.on("error", () => { childResult = { code: null, signal: null }; if (!gateGone) finish(null, null); });
  child.on("close", (code, signal) => {
    childResult = { code, signal };
    if (signal) halt(); // The shell is gone, but what it ran may still be cleaning up.
    if (!gateGone) finish(code, signal);
  });
  if (gateGone) { await killGroup(); if (childResult) finishStopped(); }
}
function activeLockFile(sharedDir, root) {
  const hash = crypto.createHash("sha256").update(fs.realpathSync(root)).digest("hex").slice(0, 16);
  return path.join(sharedDir, "names", `worktree-${hash}.active.lock`);
}
async function waitForActiveSteps(sharedDir, root, stop, write) {
  const fd = openLock(activeLockFile(sharedDir, root));
  try {
    if (!tryFlock(fd)) {
      if (write) write(`Waiting for steps from a previous gate in this worktree (${root}) to finish...\n`);
      if (!(await waitFlock(fd, stop))) return false;
    }
    return true;
  } finally { closeQuietly(fd); }
}
async function runShell(ctx, step, command, logPath, dynamic, locks = []) {
  const start = fs.existsSync(logPath) ? fs.statSync(logPath).size : 0;
  fs.appendFileSync(logPath, `\n$ ${command}\n`);
  const config = {
    command, env: environmentForStep(step, ctx.callerEnv, dynamic), cwd: ctx.root, logPath, graceMs: ctx.stopGraceMs,
    activeLock: activeLockFile(ctx.sharedDir, ctx.root),
  };
  // The supervisor inherits the locks the step and gate hold, so a killed gate frees none before the step has stopped.
  const inherited = [...new Set([...(ctx.gateFds || []), ...locks])].filter((fd) => Number.isInteger(fd) && fd >= 0);
  const child = spawn(process.execPath, [fileURLToPath(import.meta.url), "__supervise", JSON.stringify(config)], {
    cwd: ctx.root, env: process.env, detached: true, stdio: ["pipe", "pipe", "pipe", ...inherited],
  });
  const entry = { child };
  ctx.active.add(entry);
  let out = "", err = "";
  child.stdout.on("data", (d) => (out += d));
  child.stderr.on("data", (d) => (err += d));
  if (ctx.stop.stopped) { try { child.stdin.end(); } catch { /* gone */ } }
  return new Promise((resolve) => {
    let done = false;
    const finish = (v) => { if (done) return; done = true; ctx.active.delete(entry); resolve({ ...v, start }); };
    child.on("error", (e) => { fs.appendFileSync(logPath, `spawn error: ${e.message}\n`); finish({ code: null, signal: null }); });
    child.on("close", (code, signal) => {
      let parsed = null;
      try { parsed = JSON.parse(out.trim().split("\n").pop()); } catch { /* no result */ }
      if (parsed && (parsed.code === null || typeof parsed.code === "number")) finish({ code: parsed.code, signal: parsed.signal });
      else {
        if (err) fs.appendFileSync(logPath, `supervisor: ${err}\n`);
        finish({ code: code === 0 ? 1 : code, signal });
      }
    });
  });
}
function readLogFrom(logPath, offset) {
  try { return fs.readFileSync(logPath).subarray(offset).toString("utf8"); } catch { return ""; }
}
function seededFailure(ctx, step, failed) {
  if (step.propertySuite) return true;
  const dir = path.join(ctx.root, "tests", step.project || "");
  if (!ctx.sourceCache.has(dir)) {
    const files = [];
    const walk = (d) => {
      let entries = [];
      try { entries = fs.readdirSync(d, { withFileTypes: true }); } catch { return; }
      for (const e of entries) {
        if (e.name === "bin" || e.name === "obj") continue;
        const full = path.join(d, e.name);
        if (e.isDirectory()) walk(full);
        else if (e.name.endsWith(".cs")) { try { files.push(fs.readFileSync(full, "utf8")); } catch { /* ignore */ } }
      }
    };
    walk(dir);
    ctx.sourceCache.set(dir, files);
  }
  return failed.some((test) => looksSeededMessage(test.message || "") ||
    ctx.sourceCache.get(dir).some((text) => looksSeededSource(text) && test.fqn.split(".").some((n) => new RegExp(`\\bclass\\s+${n}\\b`).test(text))));
}
async function executeDotnetStep(ctx, state, logPath, dynamic, finish, locks = []) {
  const step = state.step, trxDir = path.join(ctx.logsDir, "trx");
  fs.mkdirSync(trxDir, { recursive: true });
  let attempt = 0;
  const runAttempt = async (retryFilter) => {
    const { filter, runSettings } = testArguments(step, retryFilter);
    const tag = attempt++ === 0 ? "initial" : `retry-${attempt - 1}`, trxFile = `${step.name}-${tag}.trx`, trxPath = path.join(trxDir, trxFile);
    const args = ` --logger ${shellQuote(`trx;LogFileName=${trxFile}`)} --results-directory ${shellQuote(trxDir)}${filter ? ` --filter ${shellQuote(filter)}` : ""}${runSettings ? ` -- ${runSettings}` : ""}`;
    const run = await runShell(ctx, step, `${step.command}${args}`, logPath, dynamic, locks);
    let xml = null;
    try { xml = fs.readFileSync(trxPath, "utf8"); } catch { /* missing */ }
    return { run, xml };
  };
  const first = await runAttempt(null);
  if (ctx.stop.stopped) return { aborted: true };
  const verdict = verifyTrx(first.xml, { exitCode: first.run.code });
  if (first.run.code === 0 && verdict.ok && verdict.trx.failed.length === 0) {
    const missing = missingRequiredTests(verdict.trx, step.requiredTests);
    if (missing.length) return finish("failed", { reason: `named test(s) did not run: ${missing.join(", ")}` });
    if (step.after) {
      const after = await runShell(ctx, step, step.after, logPath, dynamic, locks);
      if (ctx.stop.stopped) return { aborted: true };
      if (after.code !== 0) return finish("failed", { reason: `after command exited ${after.code}` });
    }
    return finish("passed");
  }
  if (!verdict.ok) return finish("failed", { reason: verdict.reason, failedTests: verdict.trx ? verdict.trx.failed.map((f) => f.name) : [] });
  const failed = verdict.trx.failed;
  if (step.propertySuite) {
    return finish("failed", { failedTests: failed.map((f) => f.name), reason: "seed/property test failure is never retried" });
  }
  if (first.run.code === 0 || step.kind !== "dotnet-test" || failed.length === 0 || failed.length > 3) {
    return finish("failed", { failedTests: failed.map((f) => f.name), reason: failed.length ? "test failure" : "test command failed" });
  }
  if (seededFailure(ctx, step, failed)) {
    return finish("failed", { failedTests: failed.map((f) => f.name), reason: "seed/property test failure is never retried" });
  }
  const expected = new Set(failed.map((f) => f.name));
  const filter = displayNameFilter(failed);
  let allPassed = true, reason = null;
  const stillFailed = new Set();
  for (let i = 0; i < 3; i++) {
    const retry = await runAttempt(filter);
    if (ctx.stop.stopped) return { aborted: true };
    const v = verifyTrx(retry.xml, { exitCode: retry.run.code });
    if (!v.ok || retry.run.code !== 0 || v.trx.failed.length > 0) {
      allPassed = false; reason = v.reason || "retry failed";
      for (const item of v.trx?.failed || []) stillFailed.add(item.name);
      continue;
    }
    // The filter finds names that contain the failed one's words, so another case of the same theory can run with it: that one must pass too.
    const names = new Set(v.trx.results.map((r) => r.name));
    if (![...expected].every((n) => names.has(n)) || !v.trx.results.every((r) => r.outcome === "passed")) {
      allPassed = false; reason = "rerun did not run every failed test";
    }
  }
  if (allPassed) return finish("flaky", { flakyTests: failed.map((f) => f.name) });
  return finish("failed", { failedTests: [...new Set([...failed.map((f) => f.name), ...stillFailed])], reason });
}
const emptyRow = (name, result, extra = {}) => ({
  name, result, queueSeconds: 0, runSeconds: 0, failedTests: [], flakyTests: [], log: null, reused: false, reason: null, retries: 0, ...extra,
});
// E2E steps queue apart from the rest; a timing or stress step takes a plain slot.
const queueOf = (step) => (step.kind === "e2e" && !step.exclusive ? "e2e" : "plain");
async function executeStep(ctx, state) {
  const step = state.step, logPath = path.join(ctx.logsDir, `${step.name}.log`), releases = [], stepFds = [];
  try {
    if (!(await waitForMemory(ctx, step.name))) return { aborted: true };
    for (const name of [...(step.nameLocks || [])].sort()) {
      const lock = await acquireNamedLock(ctx.sharedDir, name, ctx.stop, ctx.write, name);
      if (!lock) return { aborted: true };
      releases.push(lock.release);
      stepFds.push(lock.fd);
    }
    const ports = await reservePorts(ctx.sharedDir, step.ports, ctx.stop, ctx.portOptions);
    if (!ports) return { aborted: true };
    releases.push(ports.release);
    stepFds.push(...(ports.lockFds || []));
    for (;;) {
      if (!(await waitForMemory(ctx, step.name))) return { aborted: true };
      const e2e = queueOf(step) === "e2e";
      const slot = await acquireSlot(ctx.sharedDir, e2e ? ctx.e2eSlots : ctx.slots, ctx.stop, e2e ? "e2e-slots" : "slots");
      if (!slot) return { aborted: true };
      if (memoryOk(ctx)) { releases.push(slot.release); stepFds.push(slot.fd); break; }
      slot.release();
    }
    if (ctx.stop.stopped) return { aborted: true };
    fs.mkdirSync(ctx.logsDir, { recursive: true });
    fs.writeFileSync(logPath, `step: ${step.name}\nqueued: ${Math.max(0, Date.now() - state.readyAt)} ms\n`);
    const queueSeconds = Math.max(0, (Date.now() - state.readyAt) / 1000), startedAt = Date.now();
    const finish = (result, extra = {}) => ({ row: emptyRow(step.name, result, {
      queueSeconds, runSeconds: Math.max(0, (Date.now() - startedAt) / 1000), log: displayPath(ctx.root, logPath), ...extra,
    }) });
    if (step.dotnetTest) return await executeDotnetStep(ctx, state, logPath, ports.env, finish, stepFds);
    let retries = 0, flakyRetry = false;
    const maxRetries = 3;
    for (;;) {
      const run = await runShell(ctx, step, step.command, logPath, ports.env, stepFds);
      if (ctx.stop.stopped) return { aborted: true };
      if (run.code === 0) {
        if (flakyRetry) return finish("flaky", { retries, flakyTests: [step.name] });
        return finish("passed", { retries });
      }
      const crash = step.retryClr && retries < maxRetries && (run.code === null || run.code >= 128) &&
        readLogFrom(logPath, run.start).includes("Internal CLR error");
      if (crash) {
        retries++;
        fs.appendFileSync(logPath, `\n(Internal CLR error; retrying build, retry ${retries} of ${maxRetries})\n`);
        continue;
      }
      if (step.retryFlaky && !flakyRetry) {
        flakyRetry = true;
        retries++;
        fs.appendFileSync(logPath, "\n(failed; retrying the timing step once alone)\n");
        continue;
      }
      return finish("failed", { reason: `exit ${run.code ?? run.signal}${retries ? ` after ${retries} retries` : ""}`, retries });
    }
  } catch (e) {
    fs.mkdirSync(ctx.logsDir, { recursive: true });
    fs.appendFileSync(logPath, `gate error: ${e.stack || e.message || e}\n`);
    return { row: emptyRow(step.name, "failed", { log: displayPath(ctx.root, logPath), reason: e.message || String(e) }) };
  } finally { for (const release of releases.reverse()) release(); }
}
function emitRow(write, row) {
  const base = `step=${row.name} queue=${(row.queueSeconds || 0).toFixed(1)}s run=${(row.runSeconds || 0).toFixed(1)}s${row.retries ? ` retries=${row.retries}` : ""} log=${row.log || "-"}`;
  if (row.reused) {
    const f = row.reusedFrom || {};
    write(`REUSED ${base} passed=${f.when || "?"} where=${f.where || "?"}${f.hostname ? ` (${f.hostname})` : ""}\n`);
  } else if (row.result === "passed") write(`PASS   ${base}\n`);
  else if (row.result === "flaky") write(`FLAKY  ${base} failedTest=${row.flakyTests.join(", ")}${row.retries ? ` passed=${row.retries}/${row.retries + 1}-attempts` : " passed=3/3-retries"}\n`);
  else if (row.result === "failed") write(`FAIL   ${base}${row.failedTests?.length ? ` failedTest=${row.failedTests.join(", ")}` : ""}${row.reason ? ` (${row.reason})` : ""}\n`);
  else if (row.result === "skipped") write(`SKIP   ${row.name} (${row.reason || "skipped"})${row.log ? ` log=${row.log}` : ""}\n`);
  else write(`INFO   ${row.name} ${row.result}\n`);
}
function tailLog(file, lines = 40) {
  try { return fs.readFileSync(file, "utf8").trimEnd().split(/\r?\n/).slice(-lines).join("\n"); } catch { return ""; }
}
function paths(root, options) {
  const raw = git(root, ["rev-parse", "--git-common-dir"]).trim();
  const common = path.isAbsolute(raw) ? raw : path.resolve(root, raw);
  const sharedDir = options.sharedDir ?? path.join(common, "aronia-gate");
  const time = options.timeName ?? `${new Date().toISOString().replace(/[-:]/g, "").replace(/\.\d+Z$/, "Z").replace("T", "-")}-${process.pid}`;
  return { sharedDir, logsDir: options.logsDir ?? path.join(root, "artifacts", "gate", time) };
}
function versionsOf(root, options) {
  if (options.versions) return { dotnet: options.versions.dotnet, node: options.versions.node ?? process.version };
  try { return { dotnet: execFileSync("dotnet", ["--version"], { cwd: root, encoding: "utf8" }).trim(), node: process.version }; }
  catch (e) { throw new Error(`could not run dotnet --version: ${e.message}`); }
}
function worktreeLock(sharedDir, root, stop, write) {
  const hash = crypto.createHash("sha256").update(fs.realpathSync(root)).digest("hex").slice(0, 16);
  return acquireNamedLock(sharedDir, `worktree-${hash}`, stop, write, `the gate in this worktree (${root})`);
}
const readIn = (root) => (file) => { try { return fs.readFileSync(path.join(root, file), "utf8"); } catch { return ""; } };
/** Nightly's share of the steps this run has, which the last line names beside the steps left to nightly. */
const partsLeft = (items) => items.map((i) => i.step.nightlyPart).filter(Boolean);
function planText(item, root, sharedDir, tree, versions, callerEnv, fresh) {
  const step = item.step, last = readLastResult(sharedDir, tree, step.name);
  const key = resultKey({ tree, name: step.name, definition: stepDefinition(step, callerEnv), dotnet: versions.dotnet, node: versions.node });
  let status = "never run";
  if (last) {
    if (last.status === "passed" && last.key === key && last.tree === tree && !fresh && !step.alwaysRun) {
      status = `passed at ${last.when} in ${last.where}${last.hostname ? ` (${last.hostname})` : ""} (reusable)`;
    } else if (last.status === "passed") {
      status = `last passed at ${last.when} in ${last.where}${last.retries ? ` after ${last.retries} retries` : ""} (not reused: ${step.alwaysRun ? "worktree-local step always reruns" : "definition or tool versions differ"})`;
    } else if (last.status === "flaky") {
      status = `last flaky at ${last.when} in ${last.where}${last.flakyTests?.length ? ` (${last.flakyTests.join(", ")})` : ""}`;
    } else if (last.status === "failed") {
      status = `last failed at ${last.when} in ${last.where}${last.failedTests?.length ? ` (${last.failedTests.join(", ")})` : ""}${last.reason ? ` — ${last.reason}` : ""}`;
    } else status = `last ${last.status} at ${last.when} in ${last.where}${last.reason ? ` (${last.reason})` : ""}`;
  }
  const alone = runsAlone(step, readIn(root));
  const note = alone && alone !== "exclusive" ? `; runs alone: ${alone}` : "";
  const left = step.nightlyPart ? `; left to nightly: ${step.nightlyPart}` : "";
  return `${step.name}: selected (${item.reason}) — ${status}${note}${left}\n`;
}
async function runGate(options) {
  const root = path.resolve(options.root ?? path.join(path.dirname(fileURLToPath(import.meta.url)), ".."));
  const out = options.stdout ?? process.stdout, err = options.stderr ?? process.stderr;
  const write = (t) => out.write(t), writeErr = (t) => err.write(t);
  const callerEnv = options.callerEnv ?? process.env, selected = options.selected || [], excluded = options.excluded || [];
  const fresh = Boolean(options.fresh), versions = versionsOf(root, options), { sharedDir, logsDir } = paths(root, options);
  if (options.plan) {
    if (!selected.length) { write("No steps selected; nothing to run.\n"); return { exitCode: 0, lastLine: "No steps selected; nothing to run." }; }
    const tree = git(root, ["rev-parse", "HEAD^{tree}"]).trim();
    for (const item of selected) write(planText(item, root, sharedDir, tree, versions, callerEnv, fresh));
    for (const item of excluded) write(`${item.name}: left out (${item.reason})\n`);
    return { exitCode: 0 };
  }
  if (!selected.length) { write("No steps selected; nothing to run.\n"); return { exitCode: 0, lastLine: "No steps selected; nothing to run." }; }
  requireFlock();
  const slots = readCount(options.slots, "slots", "ARONIA_GATE_SLOTS", DEFAULT_SLOTS), minMemoryBytes = options.minMemoryBytes ?? DEFAULT_MIN_MEMORY;
  const e2eSlots = readCount(options.e2eSlots, "e2eSlots", "ARONIA_GATE_E2E_SLOTS", e2eSlotsFor(os.availableParallelism()));
  const stopGraceMs = options.stopGraceMs ?? DEFAULT_STOP_GRACE_MS, stop = createStop();
  let lock = options.worktreeLock || null, ownLock = false;
  const clean = () => {
    const s = gitStatus(root);
    if (!s.trim()) return true;
    writeErr(`Refusing to run: the worktree is not clean (commit, stash or remove tracked and untracked changes first):\n${s}`);
    return false;
  };
  try {
    if (!options.skipCleanCheck && !clean()) return { exitCode: 2, refused: true };
    if (!lock) {
      lock = await worktreeLock(sharedDir, root, stop, write);
      if (!lock) return { exitCode: 2 };
      ownLock = true;
    }
    if (!(await waitForActiveSteps(sharedDir, root, stop, write))) return { exitCode: 2 };
    if (!clean()) return { exitCode: 2, refused: true };
    const head = git(root, ["rev-parse", "HEAD"]).trim(), tree = git(root, ["rev-parse", "HEAD^{tree}"]).trim();
    const startedAt = new Date();
    fs.mkdirSync(logsDir, { recursive: true });
    const ctx = {
      root, sharedDir, logsDir, options: { ...options, minMemoryBytes }, callerEnv, slots, e2eSlots, stop, active: new Set(),
      portOptions: options.portOptions || {}, write, sourceCache: new Map(), stopGraceMs, gateFds: options.gateFds || [],
    };
    let signalName = null, wakeResolve = null;
    const wake = () => { if (wakeResolve) { const r = wakeResolve; wakeResolve = null; r(); } };
    stop.onStop(() => wake());
    const onSignal = (signal) => {
      if (signalName) return;
      signalName = signal; stop.stop();
      for (const entry of ctx.active) { try { entry.child.stdin.end(); } catch { /* gone */ } }
      wake();
    };
    const onSigint = () => onSignal("SIGINT"), onSigterm = () => onSignal("SIGTERM"), onSighup = () => onSignal("SIGHUP");
    if (options.handleSignals !== false) {
      process.on("SIGINT", onSigint); process.on("SIGTERM", onSigterm); process.on("SIGHUP", onSighup);
    }
    const recorded = new Map();
    let changeDetected = false;
    const treeUnchanged = () => {
      try {
        return git(root, ["rev-parse", "HEAD"]).trim() === head && git(root, ["rev-parse", "HEAD^{tree}"]).trim() === tree && gitStatus(root).trim() === "";
      } catch { return false; }
    };
    const cleanupRecorded = () => {
      // Only what this run wrote goes, and nothing older comes back: an older pass may be what this run disproved.
      for (const [file, written] of recorded) {
        try { if (fs.readFileSync(file, "utf8") === written) fs.unlinkSync(file); } catch { /* already gone */ }
      }
      recorded.clear();
    };
    const recordResult = (state, row, finishedAt) => {
      if (!state || row.reused || row.name === "worktree-check" || row.result === "skipped") return;
      // Once changed, nothing more is kept, even if the change is undone: a step may have run on it.
      if (changeDetected || !treeUnchanged()) { changeDetected = true; cleanupRecorded(); return; }
      const file = resultFile(sharedDir, tree, row.name);
      const payload = {
        version: 2, key: state.key, tree, step: row.name, definition: stepDefinition(state.step, callerEnv), versions,
        status: row.result, when: finishedAt.toISOString(), where: root, hostname: os.hostname(),
        queueSeconds: Number((row.queueSeconds || 0).toFixed(3)), runSeconds: Number((row.runSeconds || 0).toFixed(3)),
        failedTests: row.failedTests || [], flakyTests: row.flakyTests || [], reason: row.reason || null, retries: row.retries || 0,
      };
      const text = `${JSON.stringify(payload, null, 2)}\n`;
      try { writeAtomic(file, text); recorded.set(file, text); }
      catch (e) { writeErr(`warning: could not keep result for ${row.name}: ${e.message}\n`); }
    };
    const waitChange = () => new Promise((r) => (wakeResolve = r));
    const states = selected.map((item) => {
      const step = effectiveStep(item.step, { nightly: options.nightly });
      return {
        step, reason: item.reason, status: "pending", row: null, readyAt: null, alone: runsAlone(step, readIn(root)),
        key: resultKey({ tree, name: step.name, definition: stepDefinition(step, callerEnv), dotnet: versions.dotnet, node: versions.node }),
      };
    });
    const byName = new Map(states.map((s) => [s.step.name, s])), rows = new Map();
    for (const state of states) {
      if (!fresh && !state.step.alwaysRun) {
        const last = readLastResult(sharedDir, tree, state.step.name);
        if (last && last.status === "passed" && last.key === state.key && last.tree === tree) {
          const logPath = path.join(logsDir, `${state.step.name}.log`);
          fs.writeFileSync(logPath, `Reused pass from ${last.when} in ${last.where}${last.hostname ? ` (${last.hostname})` : ""}; original queue ${last.queueSeconds ?? 0}s, run ${last.runSeconds ?? 0}s\n`);
          const row = emptyRow(state.step.name, "passed", {
            log: displayPath(root, logPath), reused: true,
            reusedFrom: { when: last.when, where: last.where, hostname: last.hostname },
          });
          state.status = "done"; state.row = row; rows.set(state.step.name, row);
          emitRow(write, row);
        }
      }
      if (state.status === "pending" && state.step.deps.length === 0) state.readyAt = Date.now();
    }
    // Longest first, and a step others wait for counts theirs (a packing step before its parts).
    const weights = new Map();
    const weight = (s) => {
      if (!weights.has(s)) {
        weights.set(s, 0);
        const after = states.filter((x) => x.step.deps.includes(s.step.name)).map(weight);
        weights.set(s, (s.step.seconds ?? 0) + Math.max(0, ...after));
      }
      return weights.get(s);
    };
    const startOrder = [...states].sort((a, b) => weight(b) - weight(a));
    let running = 0;
    const startState = (state) => {
      state.status = "running";
      if (state.readyAt === null) state.readyAt = Date.now();
      running++;
      executeStep(ctx, state).then((result) => {
        if (result.row) {
          state.row = result.row; rows.set(state.step.name, result.row);
          recordResult(state, result.row, new Date());
          emitRow(write, result.row);
          if (result.row.result === "failed") {
            const tail = tailLog(path.isAbsolute(result.row.log) ? result.row.log : path.join(root, result.row.log));
            if (tail) write(`--- last lines of ${result.row.log} ---\n${tail}\n---\n`);
          }
        } else if (result.aborted) {
          const row = emptyRow(state.step.name, "skipped", { reason: signalName ? `interrupted (${signalName})` : "interrupted" });
          state.row = row; rows.set(state.step.name, row); emitRow(write, row);
        }
        state.status = "done"; running--; wake();
      }).catch((e) => {
        running--;
        const row = emptyRow(state.step.name, "failed", { reason: e.message || String(e) });
        state.row = row; rows.set(state.step.name, row); state.status = "done";
        recordResult(state, row, new Date()); emitRow(write, row); wake();
      });
      wake();
    };
    const depsOk = (s) => s.step.deps.every((dep) => {
      const d = byName.get(dep);
      return d && d.status === "done" && d.row?.result !== "failed" && d.row?.result !== "skipped";
    });
    const badDep = (s) => s.step.deps.find((dep) => {
      const d = byName.get(dep); return d && d.status === "done" && (d.row?.result === "failed" || d.row?.result === "skipped");
    });
    const skipState = (state, reason) => {
      const logPath = path.join(logsDir, `${state.step.name}.log`);
      let log = null;
      try { fs.writeFileSync(logPath, `Skipped: ${reason}\n`); log = displayPath(root, logPath); } catch { /* ignore */ }
      const row = emptyRow(state.step.name, "skipped", { reason, log });
      state.status = "done"; state.row = row; rows.set(state.step.name, row); emitRow(write, row);
    };
    try {
      for (;;) {
        for (const s of states) {
          if (s.status !== "pending") continue;
          const bad = badDep(s);
          if (bad) skipState(s, `dependency failed: ${bad}`);
          else if (s.readyAt === null && depsOk(s)) s.readyAt = Date.now();
        }
        if (states.every((s) => s.status === "done")) break;
        if (stop.stopped) {
          for (const s of states) if (s.status === "pending") skipState(s, `interrupted (${signalName || "stop"})`);
          if (running === 0) break;
          await waitChange(); continue;
        }
        // Side by side: up to `slots` plain steps and `e2eSlots` E2E ones. A step that runs alone starts when nothing
        // runs and nothing else can start; nothing becomes ready while it runs.
        let started = false;
        const busy = () => states.filter((s) => s.status === "running");
        for (const s of startOrder) {
          if (s.status !== "pending" || s.alone || !depsOk(s)) continue;
          const queue = queueOf(s.step);
          if (busy().filter((x) => queueOf(x.step) === queue).length >= (queue === "e2e" ? e2eSlots : slots)) continue;
          // One that would only wait for another's name lock would hold a place for nothing.
          if (s.step.nameLocks?.some((name) => busy().some((x) => x.step.nameLocks?.includes(name)))) continue;
          startState(s); started = true;
        }
        if (running === 0) {
          const next = startOrder.find((s) => s.status === "pending" && s.alone && depsOk(s));
          if (next) { startState(next); started = true; }
        }
        if (states.every((s) => s.status === "done")) break;
        if (!started && running === 0 && !stop.stopped) {
          for (const s of states) if (s.status === "pending") skipState(s, "dependency cannot be satisfied");
          break;
        }
        await waitChange();
      }
    } finally {
      if (options.handleSignals !== false) {
        process.off("SIGINT", onSigint); process.off("SIGTERM", onSigterm); process.off("SIGHUP", onSighup);
      }
    }
    const headAfter = git(root, ["rev-parse", "HEAD"]).trim(), treeAfter = git(root, ["rev-parse", "HEAD^{tree}"]).trim();
    const statusAfter = gitStatus(root);
    const finalChanged = headAfter !== head || treeAfter !== tree || statusAfter.trim() !== "";
    const worktreeChanged = finalChanged || changeDetected
      ? (finalChanged ? { headBefore: head, headAfter, treeBefore: tree, treeAfter, status: statusAfter } : { duringRun: true }) : null;
    if (worktreeChanged) cleanupRecorded();
    const ordered = states.map((s) => {
      let row = s.row || rows.get(s.step.name);
      if (!row) {
        row = emptyRow(s.step.name, "skipped", { reason: signalName ? `interrupted (${signalName})` : "not run" });
        rows.set(s.step.name, row);
      }
      return row;
    });
    if (worktreeChanged) ordered.push(emptyRow("worktree-check", "failed", { reason: "worktree or HEAD changed during the run; no result was recorded" }));
    const mode = options.mode || "changed";
    const leftOut = [...excluded.map((e) => e.name), ...partsLeft(states)];
    const nightlyLeft = mode === "changed" || mode === "all" ? leftOut : partsLeft(states);
    const scopeSuffix = mode === "quick" ? "quick check only; the full gate runs on the batch" : [
      mode === "only" ? `only: ${selected.map((i) => i.step.name).join(", ")}` : "",
      nightlyLeft.length ? `left to nightly: ${nightlyLeft.join(", ")}` : "",
    ].filter(Boolean).join("; ");
    const overall = summarize(ordered, scopeSuffix);
    let exitCode = overall.exitCode, lastLine = overall.lastLine;
    if (stop.stopped) { exitCode = signalName === "SIGINT" ? 130 : 143; lastLine = `INTERRUPTED (${signalName})${scopeSuffix ? ` (${scopeSuffix})` : ""}`; }
    const table = formatSummaryTable(ordered);
    const summary = {
      version: 2, mode: options.mode || "selected", base: options.base ?? null, head, tree,
      startedAt: startedAt.toISOString(), finishedAt: new Date().toISOString(), versions, slots, e2eSlots,
      exitCode, lastLine, flakyTests: overall.flakyTests,
      failedSteps: ordered.filter((r) => r.result === "failed").map((r) => r.name), worktreeChanged,
      steps: ordered, excluded, leftOut,
    };
    const jsonPath = path.join(logsDir, "summary.json"), mdPath = path.join(logsDir, "summary.md");
    try {
      writeAtomic(jsonPath, `${JSON.stringify(summary, null, 2)}\n`);
      const flaky = overall.flakyTests.length
        ? ["", "*** FLAKY TESTS (passed on retry; never hidden) ***", ...overall.flakyTests.map((f) => `  - ${f.step}: ${f.test}`)] : [];
      const leftLine = summary.leftOut.length ? [`- left out: ${summary.leftOut.join(", ")}`] : [];
      writeAtomic(mdPath, ["# Gate summary", "", `- mode: ${summary.mode}`, `- head: ${head}`, `- tree: ${tree}`,
        `- started: ${summary.startedAt}`, `- finished: ${summary.finishedAt}`, `- result: ${lastLine}`, ...leftLine, "", "```", table, "```", ...flaky, ""].join("\n"));
    } catch (e) { writeErr(`warning: could not write summary: ${e.message}\n`); }
    write(`\n${table}\n`);
    if (summary.leftOut.length) write(`Left out: ${summary.leftOut.join(", ")}\n`);
    write(`\nLogs: ${displayPath(root, logsDir)}/\nSummary: ${displayPath(root, jsonPath)}\n`);
    if (worktreeChanged) writeErr(`Refusing to record results: the worktree or HEAD changed during the run.\n${statusAfter}`);
    if (overall.flakyTests.length) {
      write(`\n*** FLAKY TESTS (passed on retry; reported, never hidden) ***\n`);
      for (const f of overall.flakyTests) write(`  - ${f.step}: ${f.test}\n`);
      write("\n");
    }
    write(`${lastLine}\n`);
    return { exitCode, table, rows: ordered, summary, logsDir, summaryJsonPath: jsonPath, summaryMdPath: mdPath, worktreeChanged };
  } finally { if (ownLock && lock) lock.release(); }
}
async function runCli(argv, options = {}) {
  let args;
  try { args = parseArgs(argv); } catch (e) { (options.stderr ?? process.stderr).write(`${e.message}\n\n${usage}\n`); return { exitCode: 2 }; }
  const out = options.stdout ?? process.stdout, err = options.stderr ?? process.stderr;
  const write = (t) => out.write(t), writeErr = (t) => err.write(t);
  if (args.help) { write(`${usage}\n`); return { exitCode: 0 }; }
  const root = path.resolve(options.root ?? path.join(path.dirname(fileURLToPath(import.meta.url)), ".."));
  const env = options.env ?? process.env;
  let lock = null, fullLock = null;
  try {
    requireFlock();
    const branch = git(root, ["branch", "--show-current"]).trim();
    if ((args.full || args.all || args.nightly) && !args.plan && !mayRunFullGate(branch)) {
      writeErr(`Refusing to run the full gate on ${branch ? `'${branch}'` : "a detached HEAD"}: it is for approved branches together, not for one branch.\n` +
        "Run scripts/gate.sh (the quick check) here. Once approved, whoever coordinates merges the branches into gate/<name> and runs scripts/gate.sh --full there.\n");
      return { exitCode: 2, refused: true };
    }
    const { sharedDir } = paths(root, options);
    const stop = createStop();
    if (!args.plan) {
      const onSig = () => stop.stop();
      process.once("SIGINT", onSig); process.once("SIGTERM", onSig); process.once("SIGHUP", onSig);
      try { lock = await worktreeLock(sharedDir, root, stop, write); }
      finally { process.off("SIGINT", onSig); process.off("SIGTERM", onSig); process.off("SIGHUP", onSig); }
      if (!lock) return { exitCode: stop.stopped ? 143 : 2 };
      const onSig2 = () => stop.stop();
      process.once("SIGINT", onSig2); process.once("SIGTERM", onSig2); process.once("SIGHUP", onSig2);
      let activeOk;
      try { activeOk = await waitForActiveSteps(sharedDir, root, stop, write); }
      finally { process.off("SIGINT", onSig2); process.off("SIGTERM", onSig2); process.off("SIGHUP", onSig2); }
      if (!activeOk) { lock.release(); return { exitCode: stop.stopped ? 143 : 2 }; }
    }
    try {
      if (!args.plan && gitStatus(root).trim() !== "") {
        writeErr(`Refusing to run: the worktree is not clean (commit, stash or remove tracked and untracked changes first):\n${gitStatus(root)}`);
        return { exitCode: 2, refused: true };
      }
      let changedFiles = [];
      if (!args.all && !args.nightly && !args.only) {
        let mergeBase;
        try { mergeBase = git(root, ["merge-base", args.base, "HEAD"]).trim(); }
        catch { throw new Error(`base '${args.base}' is missing or shares no history with HEAD`); }
        if (!mergeBase) throw new Error(`base '${args.base}' shares no merge base with HEAD`);
        changedFiles = git(root, ["diff", "--no-renames", "--name-only", "-z", mergeBase, "HEAD"]).split("\0").filter(Boolean);
        if (!changedFiles.length) {
          const line = `No files changed against ${args.base}; no steps apply.`;
          write(`${line}\n`);
          return { exitCode: 0, lastLine: line };
        }
      }
      const selection = selectSteps({ changedFiles, quick: args.quick, readFile: (f) => { try { return fs.readFileSync(path.join(root, f), "utf8"); } catch { return ""; } }, all: args.all, nightly: args.nightly, only: args.only });
      if (!selection.selected.length) { write("No steps selected; nothing to run.\n"); return { exitCode: 0 }; }
      if (args.plan) {
        return await runGate({
          root, selected: selection.selected, excluded: selection.excluded, mode: selection.mode, base: args.base,
          plan: true, fresh: args.fresh, callerEnv: env, stdout: out, stderr: err, versions: options.versions, sharedDir: options.sharedDir,
        });
      }
      if (args.full || args.all || args.nightly) {
        const onSig = () => stop.stop();
        for (const s of ["SIGINT", "SIGTERM", "SIGHUP"]) process.once(s, onSig);
        try { fullLock = await fullGateLock(sharedDir, root, branch, stop, write); }
        finally { for (const s of ["SIGINT", "SIGTERM", "SIGHUP"]) process.off(s, onSig); }
        if (!fullLock) return { exitCode: stop.stopped ? 143 : 2 };
      }
      return await runGate({
        root, selected: selection.selected, excluded: selection.excluded, mode: selection.mode, base: args.base,
        fresh: args.fresh, nightly: args.nightly, callerEnv: env, stdout: out, stderr: err, worktreeLock: lock,
        gateFds: fullLock ? [fullLock.fd] : [],
        skipCleanCheck: true, slots: options.slots, e2eSlots: options.e2eSlots, minMemoryBytes: options.minMemoryBytes,
        availableMemoryBytes: options.availableMemoryBytes, memoryPollMs: options.memoryPollMs, stopGraceMs: options.stopGraceMs,
        logsDir: options.logsDir, sharedDir: options.sharedDir, versions: options.versions, portOptions: options.portOptions,
        handleSignals: options.handleSignals,
      });
    } finally { fullLock?.release(); lock?.release(); }
  } catch (e) { writeErr(`gate: ${e.message || e}\n`); return { exitCode: 2 }; }
}
async function main() {
  if (process.argv[2] === "__supervise") { await supervise(JSON.parse(process.argv[3])); return; }
  const result = await runCli(process.argv.slice(2));
  process.exitCode = result.exitCode;
}
const isMain = process.argv[1] && path.resolve(process.argv[1]) === path.resolve(fileURLToPath(import.meta.url));
if (isMain) await main();
export {
  runGate, runCli, parseArgs, reservePorts, acquireSlot, acquireNamedLock, worktreeLock, fullGateLock,
  readLastResult, resultFile, git, gitStatus, waitForMemory, executeStep, probePort, tailLog, groupAlive, signalGroup,
};
