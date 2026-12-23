#!/usr/bin/env node
// The local Aronia gate: selects steps by changed path (or --all/--only), runs them under a machine-wide queue,
// keeps passes per content tree in the git common directory, retries small example-test failures as flaky, and
// writes a summary and logs under artifacts/gate/<time>/.
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { spawn, spawnSync, execFileSync } from "node:child_process";
import { fileURLToPath, pathToFileURL } from "node:url";
import {
  STEPS,
  GATE_GLOBAL_ENV,
  selectSteps,
  stepDefinition,
  resultKey,
  planPortAssignment,
  parseTrx,
  failedTestsFromLog,
  summarize,
  formatSummaryTable,
} from "./gate-lib.mjs";

const LOCK_FD = 9;
const lockStdio = (fd) => [...Array(LOCK_FD).fill("ignore"), fd];
const DEFAULT_SLOTS = 3;
const DEFAULT_MIN_MEMORY = 16 * 1024 ** 3;
const DEFAULT_STOP_GRACE_MS = 60_000;

const SENSITIVE_ENV = [
  "ARONIA_TEST_STORAGE",
  "ARONIA_TEST_LOG",
  "ARONIA_PROPERTY_ITERATIONS",
  "ARONIA_PROPERTY_SEED",
  "ARONIA_UPDATE_SNAPSHOTS",
  "ARONIA_PERF",
  "ARONIA_PERF_ENTRIES",
  "ARONIA_PERF_SAMPLES",
  "ARONIA_PERF_OUT",
  "ARONIA_E2E_STORAGE",
  "ARONIA_E2E_TPL_ONLY",
  "ARONIA_E2E_TPL_HOLD",
  "ARONIA_E2E_UPDATE",
  "ARONIA_E2E_SKIP_TESTS",
  "ARONIA_E2E_AOT_ADMIN",
  "ARONIA_E2E_ADMIN_KEEP",
  "ARONIA_E2E_MCP_KEEP",
  "ARONIA_E2E_RAZOR_ONLY",
  "ARONIA_E2E_SQLITE_MOVE",
  "ARONIA_E2E_HOST_BINARY",
  "ARONIA_E2E_ASPIRE",
  "E2E_ONLY",
  "E2E_PHASE",
];

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

function git(root, args) {
  try {
    return execFileSync("git", args, { cwd: root, encoding: "utf8", maxBuffer: 64 * 1024 * 1024 });
  } catch (error) {
    const message = (error.stderr || error.message || "").toString().trim();
    throw new Error(`git ${args.join(" ")} failed in ${root}: ${message}`);
  }
}

function gitStatus(root) {
  return git(root, ["status", "--porcelain", "--untracked-files=all"]);
}

function parseArgs(argv) {
  const options = { base: "origin/main", all: false, nightly: false, plan: false, fresh: false, only: null, help: false };
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    const next = () => {
      if (i + 1 >= argv.length) throw new Error(`${arg} needs a value`);
      return argv[++i];
    };
    if (arg === "--all") options.all = true;
    else if (arg === "--nightly") options.nightly = true;
    else if (arg === "--plan") options.plan = true;
    else if (arg === "--fresh") options.fresh = true;
    else if (arg === "--help" || arg === "-h") options.help = true;
    else if (arg === "--base") options.base = next();
    else if (arg.startsWith("--base=")) options.base = arg.slice("--base=".length);
    else if (arg === "--only") options.only = next();
    else if (arg.startsWith("--only=")) options.only = arg.slice("--only=".length);
    else throw new Error(`unknown option '${arg}'`);
  }
  return options;
}

function usage() {
  return `Usage: scripts/gate.sh [options]

Runs the verification for the files changed against origin/main (the merge base).

  --all             run every step
  --nightly         run every step plus longer property runs and the stress/upgrade/crash scripts
  --only a,b        run the named steps (and what they need; --plan lists the names)
  --plan            print the selected steps, why, and which already passed; run nothing
  --base <ref>      compare against <ref> instead of origin/main
  --fresh           ignore previously kept passes
  -h, --help        show this help

Environment: ARONIA_GATE_SLOTS changes the machine-wide concurrent step limit (default 3).`;
}

function readSlots(options) {
  if (options.slots !== undefined) {
    if (!Number.isInteger(options.slots) || options.slots < 1) throw new Error("slots must be a positive integer");
    return options.slots;
  }
  const raw = process.env.ARONIA_GATE_SLOTS;
  if (raw === undefined || raw === "") return DEFAULT_SLOTS;
  const n = Number(raw);
  if (!Number.isInteger(n) || n < 1) throw new Error(`ARONIA_GATE_SLOTS is '${raw}': a positive integer is needed`);
  return n;
}

function readNodeVersion(options) {
  return options.versions?.node ?? process.version;
}

function readDotnetVersion(options, root) {
  if (options.versions?.dotnet !== undefined) return options.versions.dotnet;
  try {
    return execFileSync("dotnet", ["--version"], { encoding: "utf8", cwd: root }).trim();
  } catch (error) {
    throw new Error(`could not run dotnet --version: ${error.message}`);
  }
}

function readMemoryAvailable(options) {
  if (options.availableMemoryBytes) return options.availableMemoryBytes();
  try {
    const text = fs.readFileSync("/proc/meminfo", "utf8");
    const match = /^MemAvailable:\s+(\d+)\s+kB$/m.exec(text);
    if (match) return Number(match[1]) * 1024;
  } catch {
    // not Linux or unreadable; fall through
  }
  return os.freemem();
}

function requireFlock() {
  const result = spawnSync("flock", ["--version"], { stdio: "ignore" });
  if (result.error || result.status !== 0) throw new Error("scripts/gate.sh needs util-linux's flock command on the PATH");
}

function createStop() {
  let stopped = false;
  const listeners = new Set();
  return {
    get stopped() {
      return stopped;
    },
    onStop(fn) {
      if (stopped) {
        fn();
        return () => {};
      }
      listeners.add(fn);
      return () => listeners.delete(fn);
    },
    stop() {
      if (stopped) return;
      stopped = true;
      for (const fn of [...listeners]) {
        listeners.delete(fn);
        try {
          fn();
        } catch {
          // ignore
        }
      }
    },
  };
}

function sleepCancelable(ms, stop) {
  return new Promise((resolve) => {
    if (stop.stopped) return resolve(false);
    let timer;
    let off = () => {};
    const done = (ok) => {
      clearTimeout(timer);
      off();
      resolve(ok);
    };
    timer = setTimeout(() => done(true), ms);
    off = stop.onStop(() => done(false));
  });
}

async function waitForMemory(options, stop) {
  const min = options.minMemoryBytes ?? DEFAULT_MIN_MEMORY;
  while (!stop.stopped) {
    if (min <= 0) return true;
    let available = 0;
    try {
      available = readMemoryAvailable(options);
    } catch {
      return true;
    }
    if (available >= min) return true;
    await sleepCancelable(1000, stop);
  }
  return false;
}

function openLock(file) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  return fs.openSync(file, "a+");
}

function tryFlockFd(fd) {
  const result = spawnSync("flock", ["-n", String(LOCK_FD)], { stdio: lockStdio(fd) });
  if (result.error) throw new Error(`flock failed: ${result.error.message}`);
  return result.status === 0;
}

function startFlockWait(fd, stop) {
  const child = spawn("flock", [String(LOCK_FD)], { stdio: lockStdio(fd) });
  let settled = false;
  const promise = new Promise((resolve) => {
    const off = stop.onStop(() => {
      try {
        child.kill("SIGTERM");
      } catch {
        // gone
      }
    });
    const done = (ok) => {
      if (settled) return;
      settled = true;
      off();
      resolve(ok && !stop.stopped);
    };
    child.on("error", () => done(false));
    child.on("close", (code) => done(code === 0));
  });
  return {
    promise,
    cancel() {
      if (settled) return;
      try {
        child.kill("SIGTERM");
      } catch {
        // gone
      }
    },
  };
}

async function acquireNamedLock(sharedDir, name, stop) {
  const file = path.join(sharedDir, "names", `${name}.lock`);
  const fd = openLock(file);
  const ok = await startFlockWait(fd, stop).promise;
  if (!ok) {
    try {
      fs.closeSync(fd);
    } catch {
      // ignore
    }
    return null;
  }
  return {
    release() {
      try {
        fs.closeSync(fd);
      } catch {
        // ignore
      }
    },
  };
}

async function reservePorts(sharedDir, families, stop, rng) {
  if (!families || families.length === 0) return { env: {}, ports: [], release() {} };
  const dir = path.join(sharedDir, "ports");
  let attempt = 0;
  while (!stop.stopped) {
    const shifted = attempt * 0.137;
    const assignment = planPortAssignment(families, () => (rng() + shifted) % 1);
    attempt++;
    const fds = [];
    let ok = true;
    for (const port of assignment.ports) {
      const fd = openLock(path.join(dir, `${port}.lock`));
      if (!tryFlockFd(fd)) {
        fs.closeSync(fd);
        ok = false;
        break;
      }
      fds.push(fd);
    }
    if (ok) {
      let released = false;
      return {
        env: assignment.env,
        ports: assignment.ports,
        release() {
          if (released) return;
          released = true;
          for (const fd of fds) {
            try {
              fs.closeSync(fd);
            } catch {
              // ignore
            }
          }
        },
      };
    }
    for (const fd of fds) {
      try {
        fs.closeSync(fd);
      } catch {
        // ignore
      }
    }
    if (!(await sleepCancelable(15, stop))) break;
  }
  return null;
}

async function acquireSlot(sharedDir, count, stop) {
  const dir = path.join(sharedDir, "slots");
  const waiters = [];
  for (let i = 0; i < count; i++) {
    const fd = openLock(path.join(dir, `slot-${i}.lock`));
    const wait = startFlockWait(fd, stop);
    waiters.push({ i, fd, ...wait });
  }
  const remaining = new Set(waiters.map((w) => w.i));
  let winner = -1;
  while (remaining.size > 0 && !stop.stopped) {
    const racing = [...remaining].map((i) => waiters[i].promise.then((ok) => ({ i, ok })));
    const result = await Promise.race(racing);
    remaining.delete(result.i);
    if (result.ok) {
      winner = result.i;
      break;
    }
  }
  for (const waiter of waiters) {
    if (waiter.i === winner) continue;
    waiter.cancel();
  }
  await Promise.all(waiters.map((w) => w.promise));
  for (const waiter of waiters) {
    if (waiter.i === winner) continue;
    try {
      fs.closeSync(waiter.fd);
    } catch {
      // ignore
    }
  }
  if (winner < 0) return null;
  return {
    release() {
      try {
        fs.closeSync(waiters[winner].fd);
      } catch {
        // ignore
      }
    },
  };
}

function buildEnvironment(step, dynamic) {
  const env = { ...process.env };
  for (const key of SENSITIVE_ENV) delete env[key];
  for (const key of Object.keys(env)) {
    if (/^ARONIA_E2E_[A-Z0-9_]*PORT$/.test(key)) delete env[key];
  }
  Object.assign(env, GATE_GLOBAL_ENV);
  for (const [key, value] of Object.entries(step.env || {})) {
    if (value === null || value === undefined) delete env[key];
    else env[key] = String(value);
  }
  for (const [key, value] of Object.entries(dynamic || {})) {
    if (value === null || value === undefined) delete env[key];
    else env[key] = String(value);
  }
  return env;
}

function shellQuote(value) {
  return `'${String(value).replaceAll("'", "'\\''")}'`;
}

function displayPath(root, file) {
  const relative = path.relative(root, file);
  return relative && !relative.startsWith("..") && !path.isAbsolute(relative) ? relative : file;
}

function writeJsonAtomic(file, data) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  const temporary = `${file}.${process.pid}.${Math.random().toString(16).slice(2)}.tmp`;
  fs.writeFileSync(temporary, `${JSON.stringify(data, null, 2)}\n`);
  fs.renameSync(temporary, file);
}

function writeTextAtomic(file, text) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  const temporary = `${file}.${process.pid}.${Math.random().toString(16).slice(2)}.tmp`;
  fs.writeFileSync(temporary, text);
  fs.renameSync(temporary, file);
}

function resultFile(sharedDir, tree, key) {
  return path.join(sharedDir, "results", tree, `${key}.json`);
}

function readKeptPass(sharedDir, tree, key) {
  try {
    const data = JSON.parse(fs.readFileSync(resultFile(sharedDir, tree, key), "utf8"));
    if (data && data.key === key && data.tree === tree && data.status === "passed") return data;
  } catch {
    // no kept pass
  }
  return null;
}

async function runShell(ctx, step, command, logPath, dynamicEnv) {
  fs.appendFileSync(logPath, `\n$ ${command}\n`);
  const before = fs.statSync(logPath).size;
  const fd = fs.openSync(logPath, "a");
  let child;
  try {
    child = spawn("bash", ["-e", "-u", "-o", "pipefail", "-c", command], {
      cwd: ctx.root,
      env: buildEnvironment(step, dynamicEnv),
      detached: true,
      stdio: ["ignore", fd, fd],
    });
  } finally {
    fs.closeSync(fd);
  }
  const entry = { child, name: step.name };
  ctx.active.add(entry);
  if (ctx.stop.stopped) {
    try {
      process.kill(-child.pid, "SIGTERM");
    } catch {
      // gone
    }
  }
  const result = await new Promise((resolve) => {
    let done = false;
    const finish = (value) => {
      if (done) return;
      done = true;
      ctx.active.delete(entry);
      resolve(value);
    };
    child.on("error", (error) => {
      fs.appendFileSync(logPath, `spawn error: ${error.message}\n`);
      finish({ code: null, signal: null, error });
    });
    child.on("close", (code, signal) => finish({ code, signal }));
  });
  return { ...result, before };
}

function readLogSlice(logPath, offset) {
  try {
    const buffer = fs.readFileSync(logPath);
    return buffer.subarray(offset).toString("utf8");
  } catch {
    return "";
  }
}

function dotnetCommand(baseCommand, trxDir, trxFile, filter) {
  let command = `${baseCommand} --logger ${shellQuote(`trx;LogFileName=${trxFile}`)} --results-directory ${shellQuote(trxDir)}`;
  if (filter) command += ` --filter ${shellQuote(filter)}`;
  return command;
}

function failedInRun(step, logPath, result, trxPath) {
  try {
    const trx = parseTrx(fs.readFileSync(trxPath, "utf8"));
    if (trx.failed.length > 0 || trx.total > 0) return trx;
  } catch {
    // fall through to the console output
  }
  return { failed: failedTestsFromLog(readLogSlice(logPath, result.before)), total: 0 };
}

function countRetryFailure(trx, result, logPath) {
  if (result.code !== 0) return false;
  if (trx.total > 0) return trx.failed.length === 0;
  const text = readLogSlice(logPath, result.before);
  return !/No test matches|No test is available/i.test(text);
}

async function executeStep(ctx, state, onFinish) {
  const step = state.step;
  const logPath = ctx.logPath(step.name);
  const releases = [];
  try {
    if (!(await waitForMemory(ctx.options, ctx.stop))) return { aborted: true };
    for (const name of [...(step.nameLocks || [])].sort()) {
      const lock = await acquireNamedLock(ctx.sharedDir, name, ctx.stop);
      if (!lock) return { aborted: true };
      releases.push(() => lock.release());
    }
    const ports = await reservePorts(ctx.sharedDir, step.ports, ctx.stop, ctx.rng);
    if (!ports) return { aborted: true };
    releases.push(() => ports.release());
    if (!(await waitForMemory(ctx.options, ctx.stop))) return { aborted: true };
    const slot = await acquireSlot(ctx.sharedDir, ctx.slots, ctx.stop);
    if (!slot) return { aborted: true };
    releases.push(() => slot.release());
    if (ctx.stop.stopped) return { aborted: true };

    const dynamicEnv = { ...ports.env };
    for (const [envName, prefix] of Object.entries(step.uniqueContainers || {})) {
      dynamicEnv[envName] = `${prefix}-${ctx.runId}`;
    }
    if (step.ports?.length) dynamicEnv.GATE_PORTS = ports.ports.join(",");

    fs.mkdirSync(ctx.logsDir, { recursive: true });
    fs.writeFileSync(logPath, `step: ${step.name}\nqueued: ${Math.max(0, Date.now() - state.readyAt)} ms\n`);
    const queueSeconds = Math.max(0, (Date.now() - state.readyAt) / 1000);
    const startedAt = Date.now();

    const finish = (result, extra = {}) => {
      const runSeconds = Math.max(0, (Date.now() - startedAt) / 1000);
      return {
        row: {
          name: step.name,
          result,
          queueSeconds,
          runSeconds,
          failedTests: extra.failedTests || [],
          flakyTests: extra.flakyTests || [],
          log: displayPath(ctx.root, logPath),
          reused: false,
          reason: extra.reason || null,
        },
        aborted: false,
      };
    };

    if (step.kind === "dotnet-test") {
      const trxDir = path.join(ctx.logsDir, "trx");
      fs.mkdirSync(trxDir, { recursive: true });
      const initialTrx = path.join(trxDir, `${step.name}-0.trx`);
      const initialCommand = dotnetCommand(step.command, trxDir, path.basename(initialTrx));
      const first = await runShell(ctx, step, initialCommand, logPath, dynamicEnv);
      if (ctx.stop.stopped) return { aborted: true };
      if (first.code === 0) return finish("passed");

      const initial = failedInRun(step, logPath, first, initialTrx);
      if (!step.property && initial.failed.length > 0 && initial.failed.length <= 3) {
        const failedTests = [...initial.failed];
        const stillFailing = new Set();
        let allPassed = true;
        const filter = failedTests.map((name) => `FullyQualifiedName=${name}`).join("|");
        for (let attempt = 1; attempt <= 3; attempt++) {
          if (ctx.stop.stopped) return { aborted: true };
          const trxFile = path.join(trxDir, `${step.name}-retry-${attempt}.trx`);
          const command = dotnetCommand(step.command, trxDir, path.basename(trxFile), filter);
          const retry = await runShell(ctx, step, command, logPath, dynamicEnv);
          if (ctx.stop.stopped) return { aborted: true };
          const trx = failedInRun(step, logPath, retry, trxFile);
          if (!countRetryFailure(trx, retry, logPath)) {
            allPassed = false;
            for (const name of trx.failed) stillFailing.add(name);
          }
        }
        if (allPassed) return finish("flaky", { flakyTests: failedTests });
        return finish("failed", { failedTests: [...new Set([...failedTests, ...stillFailing])] });
      }
      return finish("failed", { failedTests: initial.failed });
    }

    const result = await runShell(ctx, step, step.command, logPath, dynamicEnv);
    if (ctx.stop.stopped) return { aborted: true };
    if (result.code === 0) return finish("passed");
    return finish("failed");
  } catch (error) {
    fs.mkdirSync(ctx.logsDir, { recursive: true });
    fs.appendFileSync(logPath, `gate error: ${error.stack || error.message || error}\n`);
    return {
      row: {
        name: step.name,
        result: "failed",
        queueSeconds: 0,
        runSeconds: 0,
        failedTests: [],
        flakyTests: [],
        log: displayPath(ctx.root, logPath),
        reused: false,
        reason: error.message,
      },
      aborted: false,
    };
  } finally {
    for (const release of releases.reverse()) {
      try {
        release();
      } catch {
        // ignore
      }
    }
  }
}

function emitRow(write, row) {
  const base = `step=${row.name} queue=${row.queueSeconds.toFixed(1)}s run=${row.runSeconds.toFixed(1)}s log=${row.log || "-"}`;
  if (row.reused) {
    const from = row.reusedFrom || {};
    write(`REUSED ${base} passed=${from.when || "?"} where=${from.where || "?"}${from.hostname ? ` (${from.hostname})` : ""}\n`);
  } else if (row.result === "passed") {
    write(`PASS   ${base}\n`);
  } else if (row.result === "flaky") {
    write(`FLAKY  ${base} failedTest=${row.flakyTests.join(", ")} passed=3/3-retries\n`);
  } else if (row.result === "failed") {
    write(`FAIL   ${base}${row.failedTests?.length ? ` failedTest=${row.failedTests.join(", ")}` : ""}${row.reason ? ` (${row.reason})` : ""}\n`);
  } else if (row.result === "skipped") {
    write(`SKIP   ${row.name} (${row.reason || "skipped"})${row.log ? ` log=${row.log}` : ""}\n`);
  } else {
    write(`INFO   ${row.name} ${row.result}\n`);
  }
}

function tailLog(root, logPath, lines = 40) {
  try {
    const full = path.isAbsolute(logPath) ? logPath : path.join(root, logPath);
    const content = fs.readFileSync(full, "utf8").trimEnd().split(/\r?\n/);
    return content.slice(-lines).join("\n");
  } catch {
    return "";
  }
}

async function runGate(options) {
  const root = path.resolve(options.root ?? path.resolve(path.dirname(fileURLToPath(import.meta.url)), ".."));
  const out = options.stdout ?? process.stdout;
  const err = options.stderr ?? process.stderr;
  const write = (text) => out.write(text);
  const writeErr = (text) => err.write(text);
  const selected = options.selected;
  if (!Array.isArray(selected)) throw new Error("runGate needs selected steps");
  const plan = Boolean(options.plan);
  const fresh = Boolean(options.fresh);
  const slots = readSlots(options);
  const minMemoryBytes = options.minMemoryBytes ?? DEFAULT_MIN_MEMORY;
  const stopGraceMs = options.stopGraceMs ?? DEFAULT_STOP_GRACE_MS;
  const rng = options.rng ?? Math.random;

  const head = git(root, ["rev-parse", "HEAD"]).trim();
  const tree = git(root, ["rev-parse", "HEAD^{tree}"]).trim();
  const versions = { dotnet: readDotnetVersion(options, root), node: readNodeVersion(options) };
  const commonDirRaw = git(root, ["rev-parse", "--git-common-dir"]).trim();
  const commonDir = path.isAbsolute(commonDirRaw) ? commonDirRaw : path.resolve(root, commonDirRaw);
  const sharedDir = options.sharedDir ?? path.join(commonDir, "aronia-gate");
  const resultsDir = path.join(sharedDir, "results");
  const timeName = options.timeName ?? `${new Date().toISOString().replace(/[-:]/g, "").replace(/\.\d+Z$/, "Z").replace("T", "-")}-${process.pid}`;
  const logsDir = options.logsDir ?? path.join(root, "artifacts", "gate", timeName);
  const logPathFor = (name) => path.join(logsDir, `${name}.log`);

  if (plan) {
    for (const item of selected) {
      const step = item.step;
      const definition = stepDefinition(step);
      const key = resultKey({ tree, name: step.name, definition, dotnet: versions.dotnet, node: versions.node });
      const passed = fresh ? null : readKeptPass(sharedDir, tree, key);
      const state = passed
        ? `already passed ${passed.when} in ${passed.where}${passed.hostname ? ` (${passed.hostname})` : ""}`
        : "not passed";
      write(`${step.name}: ${item.reasons.join("; ")} [${state}]\n`);
    }
    if (selected.length === 0) write("No steps selected.\n");
    return { exitCode: 0, selected: selected.map((item) => item.step.name) };
  }

  const statusBefore = gitStatus(root);
  if (statusBefore.trim() !== "") {
    writeErr(
      `Refusing to run: the worktree is not clean (commit, stash or remove tracked and untracked changes first; ignored files don't matter):\n${statusBefore}`,
    );
    return { exitCode: 2, refused: true };
  }

  fs.mkdirSync(logsDir, { recursive: true });
  const startedAt = new Date();
  const stop = createStop();
  const runId = `${Date.now().toString(36)}-${process.pid.toString(36)}-${Math.floor(rng() * 0xffffffff).toString(16)}`;
  const ctx = {
    root,
    sharedDir,
    resultsDir,
    logsDir,
    options: { ...options, minMemoryBytes },
    slots,
    rng,
    stop,
    active: new Set(),
    runId,
    tree,
    versions,
    logPath: logPathFor,
  };

  let signalName = null;
  let killTimer = null;
  const sendSignalToActive = (sig) => {
    for (const entry of ctx.active) {
      try {
        process.kill(-entry.child.pid, sig);
      } catch {
        // gone
      }
    }
  };
  const onSignal = (signal) => {
    if (signalName) return;
    signalName = signal;
    stop.stop();
    sendSignalToActive("SIGTERM");
    killTimer = setTimeout(() => sendSignalToActive("SIGKILL"), stopGraceMs);
    wake();
  };
  const onSigint = () => onSignal("SIGINT");
  const onSigterm = () => onSignal("SIGTERM");
  if (options.handleSignals !== false) {
    process.on("SIGINT", onSigint);
    process.on("SIGTERM", onSigterm);
  }

  let wakeResolve = null;
  const wake = () => {
    if (wakeResolve) {
      const resolve = wakeResolve;
      wakeResolve = null;
      resolve();
    }
  };
  const waitChange = () => new Promise((resolve) => (wakeResolve = resolve));
  stop.onStop(() => wake());

  const states = selected.map((item) => ({
    step: item.step,
    reasons: item.reasons,
    status: "pending",
    row: null,
    readyAt: null,
    key: resultKey({ tree, name: item.step.name, definition: stepDefinition(item.step), dotnet: versions.dotnet, node: versions.node }),
  }));
  const byName = new Map(states.map((state) => [state.step.name, state]));
  for (const state of states) {
    for (const dep of state.step.deps || []) {
      if (!byName.has(dep)) throw new Error(`step ${state.step.name} needs ${dep}, which is not selected`);
    }
  }

  // Reused passes finish at once and need no dependency or queue.
  const rows = new Map();
  for (const state of states) {
    if (fresh) continue;
    const kept = readKeptPass(sharedDir, tree, state.key);
    if (!kept) continue;
    const logPath = logPathFor(state.step.name);
    fs.writeFileSync(
      logPath,
      `Reused pass from ${kept.when} in ${kept.where}${kept.hostname ? ` (${kept.hostname})` : ""}; original queue ${kept.queueSeconds ?? 0}s, run ${kept.runSeconds ?? 0}s\n`,
    );
    const row = {
      name: state.step.name,
      result: "passed",
      queueSeconds: 0,
      runSeconds: 0,
      failedTests: [],
      flakyTests: [],
      log: displayPath(root, logPath),
      reused: true,
      reusedFrom: { when: kept.when, where: kept.where, hostname: kept.hostname, queueSeconds: kept.queueSeconds, runSeconds: kept.runSeconds },
      reason: null,
    };
    state.status = "done";
    state.row = row;
    rows.set(state.step.name, row);
    emitRow(write, row);
  }

  let runningLocal = 0;
  const startState = (state) => {
    state.status = "running";
    if (state.readyAt === null) state.readyAt = Date.now();
    runningLocal++;
    executeStep(ctx, state).then((result) => {
      runningLocal--;
      if (result.row) {
        state.row = result.row;
        rows.set(state.step.name, result.row);
        emitRow(write, result.row);
        if (result.row.result === "failed" && result.row.log) {
          const tail = tailLog(root, result.row.log);
          if (tail) {
            write(`--- last lines of ${result.row.log} ---\n${tail}\n---\n`);
          }
        }
      } else if (result.aborted) {
        const row = {
          name: state.step.name,
          result: "skipped",
          queueSeconds: 0,
          runSeconds: 0,
          failedTests: [],
          flakyTests: [],
          log: null,
          reused: false,
          reason: signalName ? `interrupted (${signalName})` : "interrupted",
        };
        state.row = row;
        rows.set(state.step.name, row);
        emitRow(write, row);
      }
      state.status = "done";
      if (ctx.active.size === 0 && killTimer) {
        clearTimeout(killTimer);
        killTimer = null;
      }
      wake();
    }).catch((error) => {
      runningLocal--;
      const row = {
        name: state.step.name,
        result: "failed",
        queueSeconds: 0,
        runSeconds: 0,
        failedTests: [],
        flakyTests: [],
        log: null,
        reused: false,
        reason: error.message || String(error),
      };
      state.row = row;
      rows.set(state.step.name, row);
      state.status = "done";
      emitRow(write, row);
      wake();
    });
    wake();
  };

  const depsSatisfied = (state) => {
    for (const dep of state.step.deps || []) {
      const d = byName.get(dep);
      if (d.status !== "done" || d.row?.result === "failed" || d.row?.result === "skipped") return false;
    }
    return true;
  };
  const failedDep = (state) => {
    for (const dep of state.step.deps || []) {
      const d = byName.get(dep);
      if (d.status === "done" && (d.row?.result === "failed" || d.row?.result === "skipped")) return dep;
    }
    return null;
  };
  const skipState = (state, reason) => {
    const logPath = logPathFor(state.step.name);
    let log = null;
    try {
      fs.writeFileSync(logPath, `Skipped: ${reason}\n`);
      log = displayPath(root, logPath);
    } catch {
      // ignore
    }
    const row = {
      name: state.step.name,
      result: "skipped",
      queueSeconds: 0,
      runSeconds: 0,
      failedTests: [],
      flakyTests: [],
      log,
      reused: false,
      reason,
    };
    state.status = "done";
    state.row = row;
    rows.set(state.step.name, row);
    emitRow(write, row);
  };

  const startedMs = Date.now();
  for (const state of states) {
    if (state.status === "pending" && (state.step.deps || []).length === 0) state.readyAt = startedMs;
  }

  try {
    while (true) {
      // Propagate failures to dependants and mark ready times for those whose dependencies are done.
      for (const state of states) {
        if (state.status !== "pending") continue;
        const badDep = failedDep(state);
        if (badDep) {
          skipState(state, `dependency failed: ${badDep}`);
          continue;
        }
        if (state.readyAt === null && depsSatisfied(state)) state.readyAt = Date.now();
      }

      if (states.every((state) => state.status === "done")) break;
      if (stop.stopped) {
        for (const state of states) {
          if (state.status === "pending") skipState(state, signalName ? `interrupted (${signalName})` : "interrupted");
        }
        if (runningLocal === 0) break;
        await waitChange();
        continue;
      }

      let started = false;
      const normalPending = states.some((state) => state.status === "pending" && !state.step.exclusive);
      if (normalPending) {
        for (const state of states) {
          if (state.status !== "pending" || state.step.exclusive) continue;
          if (runningLocal >= slots) break;
          if (!depsSatisfied(state)) continue;
          startState(state);
          started = true;
        }
      } else if (runningLocal === 0) {
        // E2E scripts build into the same bin/obj/dist: one at a time per worktree, never beside other steps.
        const next = states.find((state) => state.status === "pending" && state.step.exclusive && depsSatisfied(state));
        if (next) {
          startState(next);
          started = true;
        }
      }

      if (states.every((state) => state.status === "done")) break;
      if (!started && runningLocal === 0 && !stop.stopped) {
        // A cycle or a missing dependency: fail what remains instead of hanging.
        for (const state of states) {
          if (state.status === "pending") skipState(state, "dependency cannot be satisfied");
        }
        break;
      }
      await waitChange();
    }
  } finally {
    if (killTimer) clearTimeout(killTimer);
    if (options.handleSignals !== false) {
      process.off("SIGINT", onSigint);
      process.off("SIGTERM", onSigterm);
    }
  }

  const finishedAt = new Date();
  const headAfter = git(root, ["rev-parse", "HEAD"]).trim();
  const treeAfter = git(root, ["rev-parse", "HEAD^{tree}"]).trim();
  const statusAfter = gitStatus(root);
  const worktreeChanged =
    headAfter !== head || treeAfter !== tree || statusAfter.trim() !== ""
      ? { headBefore: head, headAfter, treeBefore: tree, treeAfter, status: statusAfter }
      : null;

  const orderedRows = [];
  for (const state of states) {
    let row = state.row || rows.get(state.step.name);
    if (!row) {
      row = {
        name: state.step.name,
        result: "skipped",
        queueSeconds: 0,
        runSeconds: 0,
        failedTests: [],
        flakyTests: [],
        log: null,
        reused: false,
        reason: signalName ? `interrupted (${signalName})` : "not run",
      };
      rows.set(state.step.name, row);
    }
    orderedRows.push(row);
  }
  if (worktreeChanged) {
    const row = {
      name: "worktree-check",
      result: "failed",
      queueSeconds: 0,
      runSeconds: 0,
      failedTests: [],
      flakyTests: [],
      log: null,
      reused: false,
      reason: "worktree or HEAD changed during the run; no result was recorded",
    };
    orderedRows.push(row);
  }

  if (!worktreeChanged && !stop.stopped) {
    for (const row of orderedRows) {
      if (row.reused || row.result === "skipped" || row.name === "worktree-check") continue;
      const state = byName.get(row.name);
      if (!state) continue;
      const payload = {
        version: 1,
        key: state.key,
        tree,
        step: row.name,
        definition: stepDefinition(state.step),
        versions,
        status: row.result,
        when: new Date().toISOString(),
        where: root,
        hostname: os.hostname(),
        queueSeconds: Number(row.queueSeconds.toFixed(3)),
        runSeconds: Number(row.runSeconds.toFixed(3)),
        failedTests: row.failedTests,
        flakyTests: row.flakyTests,
      };
      try {
        writeJsonAtomic(resultFile(sharedDir, tree, state.key), payload);
      } catch (error) {
        writeErr(`warning: could not keep result for ${row.name}: ${error.message}\n`);
      }
    }
  }

  const overall = summarize(orderedRows);
  let exitCode = overall.exitCode;
  let lastLine = overall.lastLine;
  if (stop.stopped) {
    exitCode = signalName === "SIGINT" ? 130 : 143;
    lastLine = `INTERRUPTED (${signalName})`;
  }

  const table = formatSummaryTable(orderedRows);
  const summaryJson = {
    version: 1,
    mode: options.mode || "selected",
    base: options.base ?? null,
    head,
    tree,
    startedAt: startedAt.toISOString(),
    finishedAt: finishedAt.toISOString(),
    versions,
    slots,
    exitCode,
    lastLine,
    flakyTests: overall.flakyTests,
    failedSteps: orderedRows.filter((row) => row.result === "failed").map((row) => row.name),
    worktreeChanged,
    steps: orderedRows,
  };
  const summaryJsonPath = path.join(logsDir, "summary.json");
  const summaryMdPath = path.join(logsDir, "summary.md");
  try {
    writeJsonAtomic(summaryJsonPath, summaryJson);
    const flakyLines = overall.flakyTests.length
      ? ["", "*** FLAKY TESTS (passed on retry; never hidden) ***", ...overall.flakyTests.map((f) => `  - ${f.step}: ${f.test}`)]
      : [];
    const md = [
      `# Gate summary`,
      "",
      `- mode: ${summaryJson.mode}`,
      `- head: ${head}`,
      `- tree: ${tree}`,
      `- started: ${summaryJson.startedAt}`,
      `- finished: ${summaryJson.finishedAt}`,
      `- result: ${lastLine}`,
      "",
      "```",
      table,
      "```",
      ...flakyLines,
      "",
    ].join("\n");
    writeTextAtomic(summaryMdPath, md);
  } catch (error) {
    writeErr(`warning: could not write summary: ${error.message}\n`);
  }

  write(`\n${table}\n\n`);
  write(`Logs: ${displayPath(root, logsDir)}/\n`);
  write(`Summary: ${displayPath(root, summaryJsonPath)}\n`);
  if (worktreeChanged) {
    writeErr(
      `Refusing to record results: the worktree or HEAD changed during the run (head ${head} -> ${headAfter}, tree ${tree} -> ${treeAfter}).\n${statusAfter}`,
    );
  }
  if (overall.flakyTests.length > 0) {
    write(`\n*** FLAKY TESTS (passed on retry; reported, never hidden) ***\n`);
    for (const flaky of overall.flakyTests) write(`  - ${flaky.step}: ${flaky.test}\n`);
    write("\n");
  }
  write(`${lastLine}\n`);
  return {
    exitCode,
    table,
    rows: orderedRows,
    summary: summaryJson,
    logsDir,
    summaryJsonPath,
    summaryMdPath,
    worktreeChanged,
  };
}

async function main() {
  let options;
  try {
    options = parseArgs(process.argv.slice(2));
  } catch (error) {
    process.stderr.write(`${error.message}\n\n${usage()}\n`);
    process.exitCode = 2;
    return;
  }
  if (options.help) {
    process.stdout.write(`${usage()}\n`);
    return;
  }
  const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
  try {
    requireFlock();
    let changedFiles = [];
    if (!options.all && !options.nightly && !options.only) {
      const mergeBase = git(root, ["merge-base", options.base, "HEAD"]).trim();
      if (!mergeBase) throw new Error(`no merge base between ${options.base} and HEAD`);
      const raw = git(root, ["diff", "--name-only", "-z", mergeBase, "HEAD"]);
      changedFiles = raw.split("\0").filter(Boolean);
      if (changedFiles.length === 0) {
        if (options.plan) process.stdout.write(`No files changed against ${options.base}; no steps selected.\n`);
        else process.stdout.write(`No files changed against ${options.base}; nothing to run.\n`);
        return;
      }
    }
    const selection = selectSteps({
      changedFiles,
      all: options.all,
      nightly: options.nightly,
      only: options.only,
    });
    const result = await runGate({
      root,
      selected: selection.selected,
      mode: selection.mode,
      base: options.base,
      plan: options.plan,
      fresh: options.fresh,
    });
    process.exitCode = result.exitCode;
  } catch (error) {
    process.stderr.write(`gate: ${error.message || error}\n`);
    process.exitCode = 2;
  }
}

const isMain = process.argv[1] && path.resolve(process.argv[1]) === path.resolve(fileURLToPath(import.meta.url));
if (isMain) {
  await main();
}

export {
  runGate,
  parseArgs,
  reservePorts,
  acquireSlot,
  acquireNamedLock,
  readKeptPass,
  resultFile,
  git,
  gitStatus,
  waitForMemory,
  executeStep,
  DEFAULT_MIN_MEMORY,
};
