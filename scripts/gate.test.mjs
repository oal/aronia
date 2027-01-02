import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import net from "node:net";
import { execFileSync, spawn, spawnSync } from "node:child_process";
import { fileURLToPath, pathToFileURL } from "node:url";
import {
  STEPS, selectSteps, stepDefinition, resultKey, environmentForStep, parseTrx, verifyTrx, missingRequiredTests,
  looksSeededSource, looksSeededMessage, displayNameFilter, summarize, formatSummaryTable,
  SELECTION_ROWS, NIGHTLY_STEPS, NIGHTLY_JOBS, NOT_ON_ACTIONS, isEverythingPath, isAllowedEnv, isKeyedEnv, scrubEnvironment, NATIVE_CLI,
  testArguments, mayRunGate, TIMING_PACKAGES, PLAIN_SECONDS, effectiveStep, runsAlone, e2eRow, e2eSlotsFor, TEMPLATE_PARTS, ADMIN_PARTS, PLAYWRIGHT_VERSION,
} from "./gate-lib.mjs";
import {
  runGate, runCli, reservePorts, acquireSlot, readLastResult, resultFile, git, gitStatus, probePort, tailLog, executeStep, parseArgs, fullGateLock,
  groupAlive, signalGroup, findMemoryGroup, groupMemory, readGroup,
} from "./gate.mjs";

const here = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(here, "..");
const gateUrl = pathToFileURL(path.join(here, "gate.mjs")).href;
const versions = { dotnet: "test-dotnet", node: process.version };

function tempDir(t) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "aronia-gate-test-"));
  t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
  return dir;
}
// The template script's functions and setup, without its checks or main passes, for stub proofs.
function templatePrefix(aux) {
  const source = fs.readFileSync(path.join(repoRoot, "scripts/e2e-template.sh"), "utf8");
  const cut = source.indexOf('\nfor port in "$CMS_PORT"');
  assert.ok(cut > 0, "e2e-template.sh start checks not found");
  const root = path.join(aux, "root");
  fs.mkdirSync(path.join(root, "scripts"), { recursive: true });
  fs.mkdirSync(path.join(aux, "home"), { recursive: true });
  for (const name of ["build-retry.sh", "prebuilt.sh"]) fs.copyFileSync(path.join(repoRoot, "scripts", name), path.join(root, "scripts", name));
  const file = path.join(root, "scripts/prefix.sh");
  fs.writeFileSync(file, source.slice(0, cut));
  return { file, root, home: path.join(aux, "home") };
}
function fakePodman(aux, body) {
  const bin = path.join(aux, "bin"), fake = path.join(bin, "podman"), log = path.join(aux, "podman.log");
  fs.mkdirSync(bin, { recursive: true });
  fs.writeFileSync(fake, `#!/usr/bin/env bash\nprintf '%s\\n' "$*" >> "$PODMAN_LOG"\n${body}\n`);
  fs.chmodSync(fake, 0o755);
  return { bin, fake, log };
}
function makeRepo(t, name = "repo") {
  const base = tempDir(t);
  const dir = path.join(base, name);
  fs.mkdirSync(dir);
  const run = (args) => execFileSync("git", args, { cwd: dir, encoding: "utf8" });
  run(["init", "-q", "-b", "main"]);
  run(["config", "user.email", "gate@example.com"]);
  run(["config", "user.name", "Gate Test"]);
  fs.writeFileSync(path.join(dir, "tracked.txt"), "original\n");
  run(["add", "tracked.txt"]);
  run(["-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial"]);
  return dir;
}
function capture() {
  let text = "";
  return { stream: { write: (c) => (text += String(c)) }, get text() { return text; } };
}
const step = (name, command, extra = {}) => ({ name, command, deps: [], kind: "plain", env: {}, ...extra });
const selectedOf = (stepsOrItems) => stepsOrItems.map((s) => (s.step ? s : { step: s, reason: "test" }));

async function runFake(repo, steps, options = {}) {
  const aux = options.aux ?? tempDir(options.t);
  const logsDir = options.logsDir ?? fs.mkdtempSync(path.join(aux, "logs-"));
  const sharedDir = options.sharedDir ?? path.join(aux, "shared");
  const out = capture(), err = capture();
  const result = await runGate({
    root: repo, selected: selectedOf(steps), excluded: [], logsDir, sharedDir, minMemoryBytes: 0,
    versions, stdout: out.stream, stderr: err.stream, handleSignals: false, callerEnv: options.callerEnv ?? { PATH: process.env.PATH, HOME: process.env.HOME },
    ...options,
    selected: selectedOf(steps),
  });
  return { result, out: out.text, err: err.text, logsDir, sharedDir };
}

function writeFakeDotnet(aux) {
  const file = path.join(aux, "fake-dotnet.mjs");
  fs.writeFileSync(file, `import fs from "node:fs";
const mode = process.argv[2];
const args = process.argv.slice(3);
const countFile = process.env.FAKE_COUNT;
const n = fs.existsSync(countFile) ? Number(fs.readFileSync(countFile, "utf8")) : 0;
fs.writeFileSync(countFile, String(n + 1));
const arg = (f) => args.includes(f) ? args[args.indexOf(f) + 1] : undefined;
const logger = arg("--logger"), dir = arg("--results-directory"), filtered = args.includes("--filter");
const file = dir + "/" + logger.slice("trx;LogFileName=".length);
const esc = (s) => String(s).replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;").replaceAll('"', "&quot;");
function writeTrx(tests, outcome = "Completed", infos = []) {
  const results = tests.map((t, i) => \`<UnitTestResult testId="id\${i}" testName="\${esc(t.name)}" outcome="\${t.outcome}">\${t.message ? \`<Output><ErrorInfo><Message>\${esc(t.message)}</Message></ErrorInfo></Output>\` : ""}</UnitTestResult>\`).join("");
  const units = tests.map((t, i) => \`<UnitTest id="id\${i}" name="\${esc(t.name)}"><TestMethod className="\${esc(t.fqn.split(".").slice(0, -1).join("."))}" name="\${esc(t.fqn.split(".").pop())}" /></UnitTest>\`).join("");
  const allInfos = [...tests.filter((t) => t.outcome === "Failed").map((t) => ({ outcome: "Error", text: "[xUnit.net 00:00:00.00] " + t.name + " [FAIL]" })), ...infos];
  const info = allInfos.map((i) => \`<RunInfo outcome="\${i.outcome || "Error"}"><Text>\${esc(i.text)}</Text></RunInfo>\`).join("");
  const failed = tests.filter((t) => t.outcome === "Failed").length;
  const passed = tests.filter((t) => t.outcome === "Passed").length;
  fs.mkdirSync(dir, { recursive: true });
  fs.writeFileSync(file, \`<?xml version="1.0"?><TestRun><Results>\${results}</Results><TestDefinitions>\${units}</TestDefinitions><ResultSummary outcome="\${outcome}"><Counters total="\${tests.length}" executed="\${tests.length}" passed="\${passed}" failed="\${failed}" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" />\${info ? \`<RunInfos>\${info}</RunInfos>\` : ""}</ResultSummary></TestRun>\`);
}
const fail = (name, fqn, message = "") => writeTrx([{ name, fqn, outcome: "Failed", message }], "Failed");
const pass = (name, fqn) => writeTrx([{ name, fqn, outcome: "Passed" }], "Completed");
const A = ["Aronia.Core.Tests.FlakeTests.A", "Aronia.Core.Tests.FlakeTests.A"];
if (mode === "flaky") { if (filtered) { pass(...A); process.exit(0); } fail(...A); process.exit(1); }
if (mode === "many") { writeTrx([1, 2, 3, 4].map((i) => ({ name: \`Ns.Many\${i}\`, fqn: \`Ns.Many\${i}\`, outcome: "Failed" })), "Failed"); process.exit(1); }
if (mode === "persistent") { fail(...A); process.exit(1); }
if (mode === "property") { fail("Ns.Prop", "Ns.Prop"); process.exit(1); }
if (mode === "seed-message") { fail("Ns.Seeded", "Ns.Seeded", "Seed 42: bad"); process.exit(1); }
if (mode === "seed-source") { fail("Aronia.Core.Tests.SeedTests.Random_probe", "Aronia.Core.Tests.SeedTests.Random_probe"); process.exit(1); }
if (mode === "crash") { writeTrx([{ name: "Ns.Ok", fqn: "Ns.Ok", outcome: "Passed" }], "Failed", [{ outcome: "Error", text: "Catastrophic failure: Test process crashed with exit code 134." }]); process.exit(134); }
if (mode === "crash-passed") { writeTrx([{ name: "Ns.Ok", fqn: "Ns.Ok", outcome: "Passed" }], "Completed", [{ outcome: "Error", text: "FATAL ERROR" }]); process.exit(134); }
if (mode === "cleanup") { writeTrx([{ name: "Ns.Cleanup", fqn: "Ns.Cleanup", outcome: "Failed", message: "boom" }], "Failed", [{ outcome: "Error", text: "fixture cleanup threw" }]); process.exit(1); }
if (mode === "missing") process.exit(1);
if (mode === "no-tests") { writeTrx([], "Completed"); process.exit(0); }
if (mode === "skipped") { writeTrx([{ name: "Ns.Pass", fqn: "Ns.Pass", outcome: "Passed" }, { name: "Ns.CrashFixTests.Skip", fqn: "Ns.CrashFixTests.Skip", outcome: "NotExecuted" }], "Completed", [{ outcome: "Warning", text: "[xUnit.net 00:00:00.00] Ns.CrashFixTests.Skip [SKIP]" }]); process.exit(0); }
if (mode === "rerun-extra") { if (filtered) { writeTrx([{ name: "Ns.A", fqn: "Ns.A", outcome: "Passed" }, { name: "Ns.B", fqn: "Ns.B", outcome: "Passed" }], "Completed"); process.exit(0); } fail("Ns.A", "Ns.A"); process.exit(1); }
if (mode === "rerun-missing") { if (filtered) { pass("Ns.A", "Ns.A"); process.exit(0); } writeTrx([{ name: "Ns.A", fqn: "Ns.A", outcome: "Failed" }, { name: "Ns.B", fqn: "Ns.B", outcome: "Failed" }], "Failed"); process.exit(1); }
if (mode === "current-one") { pass("Ns.OpenApiTests.One", "Ns.OpenApiTests.One"); process.exit(0); }
if (mode === "current-both") { writeTrx([{ name: "Ns.OpenApiTests.One", fqn: "Ns.OpenApiTests.One", outcome: "Passed" }, { name: "Ns.OpenApiTests.Two", fqn: "Ns.OpenApiTests.Two", outcome: "Passed" }], "Completed"); process.exit(0); }
if (mode === "pass") { pass("Ns.Pass", "Ns.Pass"); process.exit(0); }
process.exit(9);
`);
  return file;
}
function dotnetStep(name, fake, mode, extra = {}) {
  return step(name, `node '${fake}' ${mode}`, { kind: "dotnet-test", dotnetTest: true, project: extra.project || "Aronia.Core.Tests", ...extra });
}

function spawnGateChild(options, aux, timeoutMs = 15000, inherited = []) {
  const runner = path.join(aux, "runner.mjs");
  if (!fs.existsSync(runner)) {
    fs.writeFileSync(runner, `import fs from "node:fs";\nimport { runGate } from ${JSON.stringify(gateUrl)};\nconst o = JSON.parse(fs.readFileSync(process.argv[2], "utf8"));\nconst r = await runGate(o);\nprocess.exitCode = r.exitCode;\n`);
  }
  const file = path.join(aux, `opts-${Math.random().toString(16).slice(2)}.json`);
  const childOptions = inherited.length ? { ...options, gateFds: inherited.map((_, i) => 3 + i) } : options;
  fs.writeFileSync(file, JSON.stringify(childOptions));
  const child = spawn(process.execPath, [runner, file], { stdio: ["ignore", "pipe", "pipe", ...inherited] });
  let out = "", err = "";
  child.stdout.on("data", (d) => (out += d));
  child.stderr.on("data", (d) => (err += d));
  return {
    child,
    done: new Promise((resolve, reject) => {
      const timer = setTimeout(() => { child.kill("SIGKILL"); reject(new Error(`gate child timed out\n${out}\n${err}`)); }, timeoutMs);
      child.on("exit", (code, signal) => { clearTimeout(timer); resolve({ code, signal, out, err }); });
      child.on("error", (e) => { clearTimeout(timer); reject(e); });
    }),
  };
}

async function waitFile(file, ms = 5000) {
  const end = Date.now() + ms;
  while (!fs.existsSync(file)) {
    if (Date.now() > end) throw new Error(`timed out waiting for ${file}`);
    await new Promise((r) => setTimeout(r, 20));
  }
}
function positivePid(value) {
  const n = Number(value);
  return Number.isInteger(n) && n > 0 ? n : null;
}
function readPid(file) {
  try { return positivePid(fs.readFileSync(file, "utf8").trim()); } catch { return null; }
}
function killIfPositive(pid, signal) {
  const n = positivePid(pid);
  if (n === null) return false;
  try { process.kill(n, signal); return true; } catch { return false; }
}
async function waitPidFile(file, ms = 5000) {
  const end = Date.now() + ms;
  for (;;) {
    const pid = readPid(file);
    if (pid !== null) return pid;
    if (Date.now() > end) throw new Error(`timed out waiting for a pid in ${file}`);
    await new Promise((r) => setTimeout(r, 20));
  }
}
function parseIntervals(text) {
  const starts = new Map(), intervals = [];
  for (const line of text.trim().split("\n").filter(Boolean)) {
    const r = JSON.parse(line);
    if (r.event === "start") starts.set(r.gate, r.t);
    else intervals.push({ gate: r.gate, start: starts.get(r.gate), end: r.t });
  }
  return intervals;
}
const maxOverlap = (intervals) => {
  const events = intervals.flatMap((i) => [[i.start, 1], [i.end, -1]]).sort((a, b) => a[0] - b[0] || a[1] - b[1]);
  let active = 0, max = 0;
  for (const [, d] of events) { active += d; max = Math.max(max, active); }
  return max;
};

test("table covers projects, src/packages folders and E2E scripts; native output is cleaned before every attempt", () => {
  const projects = fs.readdirSync(path.join(repoRoot, "tests"), { withFileTypes: true })
    .filter((e) => e.isDirectory() && e.name.endsWith("Tests")).map((e) => e.name);
  for (const p of projects) assert.ok(STEPS.some((s) => s.kind === "dotnet-test" && s.project === p), `missing tests/${p}`);
  for (const p of ["Aronia.IntegrationTests", "Aronia.PropertyTests", "Aronia.Razor.Tests", "Aronia.Cli.IntegrationTests"]) {
    assert.ok(STEPS.some((s) => s.kind === "dotnet-test" && s.project === p && s.env.ARONIA_TEST_STORAGE === "sqlite"), `missing sqlite ${p}`);
  }
  for (const folder of fs.readdirSync(path.join(repoRoot, "src"), { withFileTypes: true }).filter((e) => e.isDirectory())) {
    assert.ok(SELECTION_ROWS.some(([re]) => re.test(`src/${folder.name}/x`)), `no selection row for src/${folder.name}`);
  }
  for (const folder of fs.readdirSync(path.join(repoRoot, "packages"), { withFileTypes: true }).filter((e) => e.isDirectory())) {
    assert.ok(SELECTION_ROWS.some(([re]) => re.test(`packages/${folder.name}/x`)), `no selection row for packages/${folder.name}`);
  }
  const scripts = fs.readdirSync(path.join(repoRoot, "scripts")).filter((n) => /^e2e-.*\.sh$/.test(n));
  for (const name of scripts) {
    assert.ok(STEPS.some((s) => s.script === `scripts/${name}`), `missing scripts/${name}`);
    assert.ok(SELECTION_ROWS.some(([re]) => re.test(`scripts/${name}`)), `no selection row for scripts/${name}`);
  }
  for (const name of ["build", "pnpm-install", "pnpm-build"]) assert.equal(STEPS.find((s) => s.name === name).alwaysRun, true);
  assert.equal(STEPS.find((s) => s.name === "build").retryClr, true);
  assert.equal(STEPS.find((s) => s.name === "cli-aot-publish").retryClr, true);
  assert.match(STEPS.find((s) => s.name === "cli-aot-publish").command, new RegExp(`rm -rf ${NATIVE_CLI}`));
  // Each removes the native compiler's output where its publish puts it, so it compiles (and warns) again.
  for (const [file, native] of [["e2e-aot.sh", "samples/Example.Cms/obj/Release/net10.0/linux-x64/native"], ["e2e-cli-dist.sh", "src/Aronia.Cli/obj/Release/net10.0/linux-x64/native"]]) {
    const text = fs.readFileSync(path.join(repoRoot, "scripts", file), "utf8");
    assert.ok(text.includes(`NATIVE=${native}\n`) && text.includes("NATIVE=artifacts/e2e-build/") && text.includes('rm -rf "$1" && exec dotnet publish'), file);
  }
  assert.equal(STEPS.find((s) => s.name === "openapi-current").requiredTests.length, 2);
  assert.equal(STEPS.find((s) => s.name === "cli-reference-current").requiredTests.length, 2);
  const portNames = new Set(STEPS.flatMap((s) => (s.ports || []).map((p) => p.env)));
  for (const env of ["ARONIA_E2E_HOOK_PORT", "ARONIA_E2E_CACHE_PORT", "ARONIA_E2E_MCP_CMS_PORT", "ARONIA_E2E_ADMIN_WEB_PORT",
    "ARONIA_E2E_AOT_CMS_PORT", "ARONIA_E2E_TPL_DASHBOARD_PORT", "ARONIA_E2E_RAZOR_SITE_PORT"]) assert.ok(portNames.has(env), `missing port ${env}`);
});

test("selection: branch base plus matching rows; docs prose stays its own rule; unknown/root paths run everything but nightly's", () => {
  const BASE = new Set(["build", "pnpm-install", "pnpm-build", ...STEPS.filter((s) => s.kind === "dotnet-test" && !NIGHTLY_STEPS.has(s.name)).map((s) => s.name),
    "openapi-current", "cli-reference-current", "codegen-check", "pnpm-test", "e2e-m1", "gate-tests", "playwright"]);
  const allNames = STEPS.filter((s) => !s.nightlyOnly && !NIGHTLY_STEPS.has(s.name)).map((s) => s.name).sort();
  const ADMIN = Object.keys(ADMIN_PARTS).map((part) => `e2e-admin-${part}`);
  const TEMPLATE = Object.keys(TEMPLATE_PARTS).map((part) => `e2e-template-${part}`);
  const expect = (file, steps = []) => {
    const extras = steps.some((s) => /^e2e-(template|efcore)/.test(s)) ? [...steps, "e2e-pack"] : steps; // what they test
    const got = selectSteps({ changedFiles: [file] }).selected.map((i) => i.step.name).sort();
    assert.deepEqual(got, [...new Set([...BASE, ...extras])].sort(), `selection for ${file}`);
  };
  expect("packages/admin/src/App.tsx", [...ADMIN, "storybook"]);
  expect("packages/admin-extensions/src/x.ts", [...ADMIN, "storybook"]);
  expect("packages/forms-admin/src/x.ts", [...ADMIN, "storybook"]);
  expect("packages/preview/src/x.ts", [...ADMIN, "e2e-razor", "e2e-testing", "storybook"]);
  expect("packages/client/src/y.ts", [...ADMIN, "e2e-razor", "e2e-testing", "storybook"]);
  expect("packages/react/src/x.ts", [...ADMIN, "e2e-razor", "e2e-testing", "storybook"]);
  expect("packages/richtext/src/x.ts", [...ADMIN, "e2e-razor", "e2e-testing", "storybook"]);
  expect("packages/tanstack-start/src/x.ts", [...ADMIN, "e2e-razor", "e2e-testing"]);
  expect("packages/forms/src/x.ts", ["e2e-razor", "e2e-testing"]);
  expect("packages/admin/demo/scenes.ts", [...ADMIN, "storybook", "admin-demo-shots"]);
  expect("src/Aronia.Admin.Demo/X.cs", [...ADMIN, "admin-demo-shots"]);
  expect("src/Aronia.Core/Content/X.cs", ["e2e-sqlite", "e2e-mcp"]);
  expect("src/Aronia.Core/Sync/SyncFiles.cs", ["e2e-sqlite", "e2e-mcp", "e2e-sync"]);
  expect("src/Aronia.Core/Hosting/EnvironmentState.cs", ["e2e-sqlite", "e2e-mcp", "e2e-sync"]);
  expect("src/Aronia.Core/Media/BlobStore.cs", ["e2e-sqlite", "e2e-mcp", "e2e-sync"]);
  expect("src/Aronia.AspNetCore/X.cs", ["e2e-sqlite", "e2e-mcp"]);
  expect("src/Aronia.Postgres/X.cs", ["e2e-sync", "dotnet-test-Aronia.PropertyTests"]);
  expect("src/Aronia.Sqlite/X.cs", ["e2e-sqlite"]);
  expect("src/Aronia.Identity/X.cs", ["e2e-mcp", ...ADMIN]);
  expect("src/Aronia.Mcp/X.cs", ["e2e-mcp", ...ADMIN]);
  expect("src/Aronia.Admin/X.cs", [...ADMIN]);
  expect("src/Aronia.Assistant/X.cs", [...ADMIN]);
  expect("packages/astro/src/x.ts", ["e2e-template-astro", "e2e-template-blog-astro"]);
  expect("templates/Aronia.Templates/content/x", [...TEMPLATE, "e2e-template-sqlite"]);
  expect("src/Aronia.Aspire.Hosting/X.cs", [...TEMPLATE, "e2e-template-sqlite"]);
  expect("packages/testing/src/x.ts", ["e2e-testing"]);
  expect("src/Aronia.Razor/SitePages.cs", ["e2e-razor"]);
  expect("src/Aronia.Razor.Analyzers/X.cs", ["e2e-razor"]);
  expect("packages/razor/src/x.ts", ["e2e-razor"]);
  expect("src/Aronia.EntityFrameworkCore/X.cs", ["e2e-efcore", "e2e-efcore-sqlite"]);
  expect("src/Aronia.EntityFrameworkCore.Postgres/X.cs", ["e2e-efcore"]);
  expect("src/Aronia.EntityFrameworkCore.Sqlite/X.cs", ["e2e-efcore-sqlite"]);
  expect("src/Aronia.Cli/CliContext.cs", ["cli-aot-publish", "e2e-mcp", "e2e-sync"]);
  expect("packages/aronia-cms/package.json", ["e2e-cli-dist"]);
  expect("packaging/homebrew/x", ["e2e-cli-dist"]);
  expect("samples/web/src/x.ts", [...ADMIN, "e2e-razor", "e2e-testing", "e2e-sqlite"]);
  expect("src/Aronia.Statistics/Aronia.Statistics.csproj");
  expect("src/Aronia.Forms/X.cs", [...ADMIN]);
  expect("src/Aronia.Forms.Razor/X.cs", ["e2e-razor"]);
  expect("src/Aronia.Core/packages.lock.json", ["e2e-sqlite", "e2e-mcp"]);
  expect("src/Aronia.Statistics/X.cs");
  expect("src/Aronia.Search.Vector/X.cs");
  expect("src/Aronia.Blobs.S3/X.cs");
  expect("src/Aronia.Media.NetVips/X.cs");
  expect("src/Aronia.Testing/X.cs");
  expect("src/Aronia/X.cs");
  expect("tests/Aronia.Core.Tests/X.cs");
  expect("tests/Aronia.PackageModel.Host/Program.cs", ["e2e-aot"]);
  expect("tests/Aronia.PackageModel/X.cs", ["e2e-aot"]);
  expect("tests/Aronia.PropertyTests/X.cs", ["dotnet-test-Aronia.PropertyTests"]);
  for (const file of ["docs/openapi/authoring.v1.json", "docs/reference/cli.md", "docs/perf/actions.json", ".claude/skills/benchy/SKILL.md",
    ".github/workflows/ci.yml", "deploy/kitchensink/cms.Dockerfile", "scripts/perf/perf.sh", "scripts/stress/crash.sh"]) expect(file);
  expect("scripts/e2e-m1.sh", ["e2e-m1"]);
  expect("scripts/e2e-mcp.sh", ["e2e-mcp", "e2e-aot"]);
  expect("scripts/e2e-admin.sh", [...ADMIN, "e2e-aot"]);
  expect("scripts/e2e-aot.sh", ["e2e-aot"]);
  expect("scripts/mcp-claude.mjs", ["e2e-mcp", ...ADMIN, "e2e-aot"]);
  expect("scripts/admin-shots.mjs", [...ADMIN, "e2e-aot"]);
  expect("scripts/razor-e2e.mjs", ["e2e-razor"]);
  expect("scripts/quiet.mjs", ["e2e-m1", ...ADMIN, "e2e-razor", ...TEMPLATE, "e2e-template-sqlite", "e2e-aot"]);
  expect("scripts/site-browser.mjs", ["e2e-razor", ...TEMPLATE, "e2e-template-sqlite"]);
  expect("scripts/pack-npm.mjs", ["e2e-cli-dist", ...TEMPLATE, "e2e-template-sqlite"]);
  expect("scripts/e2e-pack.sh", [...TEMPLATE, "e2e-template-sqlite", "e2e-efcore", "e2e-efcore-sqlite"]);
  expect("scripts/build-retry.sh", ["e2e-m1", "e2e-mcp", ...ADMIN, "e2e-sync", "e2e-testing", "e2e-razor", "e2e-cli-dist",
    "e2e-sqlite", "e2e-efcore", "e2e-efcore-sqlite", ...TEMPLATE, "e2e-template-sqlite", "e2e-aot"]);
  expect("scripts/e2e-efcore/Program.cs", ["e2e-efcore", "e2e-efcore-sqlite"]);
  expect("scripts/admin-demo-shots.sh", ["admin-demo-shots"]);
  for (const file of ["Directory.Build.props", "global.json", "nuget.config", "Aronia.slnx", "pnpm-lock.yaml", "pnpm-workspace.yaml",
    "package.json", "tsconfig.base.json", "src/EmbeddedUi.targets", "scripts/build-embedded-ui.mjs", "scripts/gate.mjs", "unclassified/new.xyz"]) {
    assert.deepEqual(selectSteps({ changedFiles: [file] }).selected.map((i) => i.step.name).sort(), allNames, `${file} runs everything but nightly's`);
  }
  const docs = selectSteps({ changedFiles: ["README.md", "docs/spec/07-frontend.md"] });
  const docNames = docs.selected.map((i) => i.step.name);
  for (const n of ["build", "pnpm-install", "pnpm-build", "dotnet-test-Aronia.Cli.IntegrationTests",
    "dotnet-test-Aronia.Razor.Tests", "dotnet-test-Aronia.Cli.IntegrationTests-sqlite", "dotnet-test-Aronia.Razor.Tests-sqlite"]) assert.ok(docNames.includes(n), `docs keeps ${n}`);
  assert.ok(!docNames.includes("e2e-admin-story") && !docNames.includes("pnpm-test") && !docNames.includes("storybook"));
  assert.ok(docs.excluded.length > 10 && docs.excluded.every((e) => /^left to (nightly|a release|a run by hand):/.test(e.reason)));
  const mixed = selectSteps({ changedFiles: ["README.md", "src/Aronia.Core/Content/X.cs"] }).selected.map((i) => i.step.name);
  assert.ok(mixed.includes("e2e-sqlite") && mixed.includes("e2e-mcp") && !mixed.includes("e2e-admin-story"));
});

test("selection: --all, --nightly, --only, dependency closure and refused combinations", () => {
  const all = selectSteps({ all: true }).selected.map((i) => i.step.name).sort();
  assert.deepEqual(all, STEPS.filter((s) => !s.nightlyOnly).map((s) => s.name).sort());
  const nightly = selectSteps({ nightly: true });
  assert.deepEqual(nightly.selected.map((i) => i.step.name).sort(), STEPS.map((s) => s.name).sort());
  for (const n of ["stress-load", "stress-upgrade", "stress-crash"]) assert.ok(nightly.selected.some((i) => i.step.name === n));
  for (const item of nightly.selected.filter((i) => i.step.kind === "dotnet-test")) assert.equal(item.step.env.ARONIA_PROPERTY_ITERATIONS, "300");
  assert.equal(selectSteps({ all: true }).selected.find((i) => i.step.name === "dotnet-test-Aronia.PropertyTests").step.env.ARONIA_PROPERTY_ITERATIONS, null);
  const only = selectSteps({ only: "dotnet-test-Aronia.Core.Tests" }).selected.map((i) => i.step.name);
  assert.deepEqual(only, ["build", "pnpm-install", "pnpm-build", "dotnet-test-Aronia.Core.Tests"]);
  assert.throws(() => selectSteps({ only: "no-such-step" }), /unknown step/);
  assert.throws(() => selectSteps({ only: "x,y" }), /unknown step 'x'/);
  assert.throws(() => selectSteps({ all: true, only: "gate-tests" }), /cannot be combined/);
  const part = selectSteps({ nightly: true, only: "dotnet-test-Aronia.PropertyTests" });
  assert.equal(part.mode, "only");
  assert.equal(part.selected.at(-1).step.env.ARONIA_PROPERTY_ITERATIONS, "300", "a part of nightly runs as nightly does");
});

test("nightly's jobs on GitHub run every step once, but those that hold something to a time", () => {
  const inJobs = Object.values(NIGHTLY_JOBS).flat(), prelude = ["build", "pnpm-install", "pnpm-build", "playwright", "e2e-pack"];
  assert.deepEqual([...inJobs, ...NOT_ON_ACTIONS, ...prelude].sort(), STEPS.map((s) => s.name).sort());
  const workflow = fs.readFileSync(path.join(repoRoot, ".github/workflows/ci.yml"), "utf8");
  assert.match(workflow, /NIGHTLY_JOBS/);
  assert.match(workflow, /scripts\/gate\.sh --nightly --only/);
});

test("the current-document checks only compare snapshots and never rewrite the worktree", () => {
  for (const name of ["openapi-current", "cli-reference-current"]) {
    const s = STEPS.find((x) => x.name === name);
    assert.ok(!s.command.includes("ARONIA_UPDATE_SNAPSHOTS"), `${name} rewrites snapshots during the run`);
    assert.match(s.after, /^git diff --exit-code -- /, `${name} keeps its diff check`);
  }
});

test("keys: tree, name, definition (command, after, environment) and tool versions matter; allowed env is in the key", () => {
  const base = { tree: "t1", name: "build", definition: stepDefinition(STEPS[0], {}), dotnet: "10", node: "v22" };
  const key = resultKey(base);
  assert.equal(key, resultKey({ ...base }));
  assert.match(key, /^[0-9a-f]{64}$/);
  for (const change of [{ tree: "t2" }, { name: "pnpm-build" }, { dotnet: "11" }, { node: "v23" },
    { definition: { ...base.definition, command: base.definition.command + " --x" } },
    { definition: { ...base.definition, after: "git diff --exit-code" } },
    { definition: { ...base.definition, env: { ...base.definition.env, ARONIA_TEST_STORAGE: "sqlite" } } },
    { definition: { ...base.definition, env: { ...base.definition.env, X: "1" } } }]) {
    assert.notEqual(key, resultKey({ ...base, ...change }));
  }
  const withAllowed1 = stepDefinition(STEPS[0], { ARONIA_E2E_ADMIN_PLAYWRIGHT: "/pw/one" });
  const withAllowed2 = stepDefinition(STEPS[0], { ARONIA_E2E_ADMIN_PLAYWRIGHT: "/pw/two" });
  assert.notDeepEqual(withAllowed1, withAllowed2, "allowed env that affects results is keyed");
  assert.deepEqual(stepDefinition(STEPS[0], { ARONIA_PROPERTY_SEED: "1", E2E_ONLY: "x" }), stepDefinition(STEPS[0], {}));
});

test("environment is an allow-list; sensitive variables are dropped and only keyed allowed ones change the key", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t);
  const outFile = path.join(aux, "env.json"), script = path.join(aux, "write-env.mjs");
  fs.writeFileSync(script, `import fs from "node:fs"; fs.writeFileSync(process.env.OUT, JSON.stringify(process.env));\n`);
  const allowed = {
    PATH: process.env.PATH, HOME: process.env.HOME, USER: "tester", LANG: "C.UTF-8", LC_ALL: "C.UTF-8", TERM: "xterm",
    TMPDIR: aux, XDG_RUNTIME_DIR: aux, DBUS_SESSION_BUS_ADDRESS: "unix:path=/tmp/dbus", DOCKER_HOST: "unix:///tmp/docker.sock",
    CONTAINER_HOST: "unix:///tmp/podman.sock", TESTCONTAINERS_RYUK_DISABLED: "true", HTTP_PROXY: "http://proxy:1", http_proxy: "http://proxy:1",
    DOTNET_ROOT: "/dotnet", NUGET_PACKAGES: "/nuget", ARONIA_E2E_ADMIN_PLAYWRIGHT: "/pw-cache", ARONIA_E2E_CONTAINER: "my-container",
    ARONIA_TEST_POSTGRES_IMAGE: "postgres:18", ARONIA_TEST_START_TIMEOUT: "600",
  };
  const dropped = {
    Aronia__Sites__main__Origin: "https://evil.example", ConnectionStrings__aronia: "Host=evil", ASPNETCORE_ENVIRONMENT: "Production",
    NoWarn: "CS1234", Configuration: "Release", BuildEmbeddedUi: "false", DOTNET_ENVIRONMENT: "Production",
    ARONIA_TEST_STORAGE: "sqlite", ARONIA_PROPERTY_SEED: "7", E2E_ONLY: "m22a", STRESS_DURATION: "1s", UPGRADE_SKIP_BUILD: "1",
    ARONIA_CRASH_NO_BUILD: "1", AGENT: "1", CLAUDECODE: "1", NODE_OPTIONS: "--max-old-space-size=1",
  };
  const callerEnv = { ...allowed, ...dropped };
  const s = step("env", `${process.execPath} '${script}'`, { env: { OUT: outFile } });
  await runFake(repo, [s], { t, aux, callerEnv });
  const env = JSON.parse(fs.readFileSync(outFile, "utf8"));
  for (const [k, v] of Object.entries(allowed)) assert.equal(env[k], v, `${k} should pass through`);
  for (const k of Object.keys(dropped)) assert.equal(env[k], undefined, `${k} should be dropped`);
  assert.equal(env.OUT, outFile);
  for (const k of ["Aronia__X", "ConnectionStrings__x", "NoWarn", "Configuration", "BuildEmbeddedUi", "ASPNETCORE_ENVIRONMENT"]) assert.equal(isAllowedEnv(k), false, k);
  for (const k of ["PATH", "LANG", "LC_ALL", "XDG_CACHE_HOME", "DBUS_SESSION_BUS_ADDRESS", "DOCKER_HOST", "CONTAINER_HOST", "TESTCONTAINERS_RYUK_DISABLED",
    "HTTP_PROXY", "http_proxy", "DOTNET_ROOT", "NUGET_PACKAGES", "ARONIA_E2E_ADMIN_PLAYWRIGHT", "ARONIA_E2E_CONTAINER", "ARONIA_TEST_POSTGRES_IMAGE", "ARONIA_TEST_START_TIMEOUT"]) {
    assert.equal(isAllowedEnv(k), true, k);
  }
  assert.equal(isKeyedEnv("PATH"), false);
  assert.equal(isKeyedEnv("ARONIA_E2E_ADMIN_PLAYWRIGHT"), true);
  assert.equal(isKeyedEnv("DOTNET_ROOT"), true);
  assert.equal(isKeyedEnv("LANG"), true);
  assert.equal(isKeyedEnv("ARONIA_TEST_POSTGRES_IMAGE"), true);
  assert.equal(isKeyedEnv("ARONIA_TEST_START_TIMEOUT"), true);
  assert.equal(environmentForStep(s, callerEnv).Aronia__Sites__main__Origin, undefined);
  assert.deepEqual(stepDefinition(s, { PATH: "/a", ARONIA_PROPERTY_SEED: "1" }), stepDefinition(s, { PATH: "/b" }));
  assert.notDeepEqual(stepDefinition(s, { ARONIA_E2E_ADMIN_PLAYWRIGHT: "/pw-one" }), stepDefinition(s, { ARONIA_E2E_ADMIN_PLAYWRIGHT: "/pw-two" }));
  assert.notDeepEqual(stepDefinition(s, { DOTNET_ROOT: "/one" }), stepDefinition(s, { DOTNET_ROOT: "/two" }));
  assert.deepEqual(scrubEnvironment({ PATH: "/bin", NoWarn: "x", ARONIA_TEST_STORAGE: "sqlite" }), { PATH: "/bin" });
});

test("reuse: only clean passes are reused; worktree-local prelude steps always rerun; fresh ignores passes", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared");
  const counter = path.join(aux, "runs.txt");
  const pass = step("pass-step", `printf 'x\\n' >> '${counter}'`);
  const first = await runFake(repo, [pass], { t, aux, shared });
  assert.equal(first.result.exitCode, 0);
  assert.equal(fs.readFileSync(counter, "utf8"), "x\n");
  const second = await runFake(repo, [pass], { t, aux, shared });
  assert.equal(second.result.exitCode, 0);
  assert.equal(second.result.rows[0].reused, true);
  assert.equal(fs.readFileSync(counter, "utf8"), "x\n");
  assert.match(second.out, /REUSED/);
  assert.match(second.out, /where=/);
  const fresh = await runFake(repo, [pass], { t, aux, shared, fresh: true });
  assert.equal(fresh.result.rows[0].reused, false);
  assert.equal(fs.readFileSync(counter, "utf8"), "x\nx\n");

  const local = step("local-build", `printf 'b\\n' >> '${counter}'`, { alwaysRun: true });
  await runFake(repo, [local], { t, aux, shared });
  const again = await runFake(repo, [local], { t, aux, shared });
  assert.equal(again.result.rows[0].reused, false, "build/pnpm steps must always run");
  assert.equal(fs.readFileSync(counter, "utf8"), "x\nx\nb\nb\n");

  const failing = step("fail-step", `printf 'f\\n' >> '${counter}'; exit 3`);
  await runFake(repo, [failing], { t, aux, shared });
  const failing2 = await runFake(repo, [failing], { t, aux, shared });
  assert.equal(failing2.result.rows[0].reused, false);
  assert.equal(fs.readFileSync(counter, "utf8"), "x\nx\nb\nb\nf\nf\n");
});

test("plan shows selected/excluded reasons and last result for pass, flaky, failed and never-run steps", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared");
  const fake = writeFakeDotnet(aux);
  const pass = step("pass-step", "true"), fail = step("fail-step", "false");
  const flaky = dotnetStep("flaky-step", fake, "flaky", { env: { FAKE_COUNT: path.join(aux, "count") } });
  const never = step("never-step", "true");
  await runFake(repo, [pass], { t, aux, shared });
  await runFake(repo, [flaky], { t, aux, shared });
  await runFake(repo, [fail], { t, aux, shared });
  const out = capture(), err = capture();
  const plan = await runGate({
    root: repo, selected: selectedOf([pass, flaky, fail, never]), excluded: [{ name: "e2e-m1", reason: "test exclusion" }],
    plan: true, fresh: false, versions, sharedDir: shared, callerEnv: {}, stdout: out.stream, stderr: err.stream, minMemoryBytes: 0,
  });
  assert.equal(plan.exitCode, 0);
  assert.match(out.text, /pass-step: selected \(test\) — passed at .* \(reusable\)/);
  assert.match(out.text, /flaky-step: selected \(test\) — last flaky at .*FlakeTests\.A/);
  assert.match(out.text, /fail-step: selected \(test\) — last failed at /);
  assert.match(out.text, /never-step: selected \(test\) — never run/);
  assert.match(out.text, /e2e-m1: left out \(test exclusion\)/);
});

test("flaky: <=3 clean individual failures retried alone 3 times, named loudly, exit 0, not reused", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared");
  const fake = writeFakeDotnet(aux), count = path.join(aux, "count.txt");
  const flaky = dotnetStep("dt-flaky", fake, "flaky", { env: { FAKE_COUNT: count } });
  const run = await runFake(repo, [flaky], { t, aux, shared });
  assert.equal(run.result.exitCode, 0);
  assert.equal(run.result.rows[0].result, "flaky");
  assert.deepEqual(run.result.rows[0].flakyTests, ["Aronia.Core.Tests.FlakeTests.A"]);
  assert.equal(Number(fs.readFileSync(count, "utf8")), 4);
  assert.match(run.out, /FLAKY TESTS/);
  assert.match(run.out, /Aronia\.Core\.Tests\.FlakeTests\.A/);
  assert.match(run.out, /PASSED with 1 flaky test\s*$/);
  const summary = JSON.parse(fs.readFileSync(run.result.summaryJsonPath, "utf8"));
  assert.deepEqual(summary.flakyTests.map((f) => f.test), ["Aronia.Core.Tests.FlakeTests.A"]);
  const again = await runFake(repo, [flaky], { t, aux, shared });
  assert.equal(again.result.rows[0].reused, false, "a flaky result is never reused");
  assert.equal(Number(fs.readFileSync(count, "utf8")), 8);
});

test("timing-npm retries a missed bound once and passes as flaky; a real failure is not retried forever", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared"), count = path.join(aux, "count.txt");
  const script = path.join(aux, "npm-timing.mjs");
  fs.writeFileSync(script, `import fs from "node:fs";
const [file, mode] = process.argv.slice(2);
const n = fs.existsSync(file) ? Number(fs.readFileSync(file, "utf8")) : 0;
fs.writeFileSync(file, String(n + 1));
if (mode === "once" && n % 2 === 0) { console.error("AssertionError: a timing bound was missed"); process.exit(1); }
if (mode === "always") { console.error("AssertionError: a timing bound was missed"); process.exit(1); }
console.log("timing passed"); process.exit(0);
`);
  assert.equal(STEPS.find((s) => s.name === "timing-npm").retryFlaky, true);
  const s = (name, mode) => step(name, `node '${script}' '${count}' ${mode}`, { timing: true, exclusive: true, retryFlaky: true });
  fs.writeFileSync(count, "0");
  const once = await runFake(repo, [s("timing-npm", "once")], { t, aux, shared });
  assert.equal(once.result.exitCode, 0, once.out);
  assert.equal(once.result.rows[0].result, "flaky");
  assert.deepEqual(once.result.rows[0].flakyTests, ["timing-npm"]);
  assert.equal(Number(fs.readFileSync(count, "utf8")), 2);
  assert.match(once.out, /FLAKY .*timing-npm.*passed=1\/2-attempts/);
  assert.match(once.out, /PASSED with 1 flaky test\s*$/);
  const again = await runFake(repo, [s("timing-npm", "once")], { t, aux, shared });
  assert.equal(again.result.rows[0].reused, false, "a flaky timing step is never reused");
  assert.equal(Number(fs.readFileSync(count, "utf8")), 4);
  fs.writeFileSync(count, "0");
  const always = await runFake(repo, [s("timing-npm", "always")], { t, aux, shared });
  assert.equal(always.result.exitCode, 1);
  assert.equal(always.result.rows[0].result, "failed");
  assert.equal(Number(fs.readFileSync(count, "utf8")), 2, "only one retry");
  fs.writeFileSync(count, "0");
  const plain = await runFake(repo, [step("plain-fail", `node '${script}' '${count}' always`)], { t, aux, shared });
  assert.equal(plain.result.exitCode, 1);
  assert.equal(Number(fs.readFileSync(count, "utf8")), 1, "an ordinary step is never retried");
});

test("acquireSlot cancels all its waiters and closes their lock files when a later slot can't be opened (3 slots)", async (t) => {
  const aux = tempDir(t), shared = path.join(aux, "shared"), slots = path.join(shared, "slots");
  fs.mkdirSync(slots, { recursive: true });
  const stop = { stopped: false, onStop: () => () => {} };
  const held0 = await acquireSlot(shared, 1, stop);
  const held1 = await acquireSlot(shared, 2, stop);
  fs.mkdirSync(path.join(slots, "slot-2.lock"));
  await assert.rejects(() => acquireSlot(shared, 3, stop), /EISDIR|directory|illegal/i);
  held0.release();
  held1.release();
  const leaked = fs.readdirSync("/proc/self/fd").filter((fd) => {
    try {
      const target = fs.readlinkSync(`/proc/self/fd/${fd}`);
      return target.includes(path.join(slots, "slot-0.lock")) || target.includes(path.join(slots, "slot-1.lock"));
    } catch { return false; }
  });
  assert.deepEqual(leaked, [], "a slot waiter or fd was leaked");
  const next = await acquireSlot(shared, 1, stop);
  assert.ok(next, "slot 0 is still available after the failed acquisition");
  next.release();
});

test("strict TRX: crash, abort, run-level error, missing TRX, zero tests, missing reruns and seed failures are failures, never flaky", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared");
  const fake = writeFakeDotnet(aux);
  const count = path.join(aux, "count.txt");
  const scenario = (mode, extra = {}) => {
    fs.writeFileSync(count, "0");
    return dotnetStep(`dt-${mode}${extra.suffix || ""}`, fake, mode, { env: { FAKE_COUNT: count }, ...extra });
  };
  const expectFailed = async (s, expectedCalls, reasonPattern) => {
    const r = await runFake(repo, [s], { t, aux, shared });
    assert.equal(r.result.exitCode, 1, `${s.name} should fail: ${r.out}\n${r.err}`);
    assert.equal(r.result.rows[0].result, "failed", `${s.name}: ${JSON.stringify(r.result.rows[0])}`);
    if (expectedCalls !== undefined) assert.equal(Number(fs.readFileSync(count, "utf8")), expectedCalls, `${s.name} retry count`);
    if (reasonPattern) assert.match(r.result.rows[0].reason || "", reasonPattern, `${s.name} reason`);
    return r;
  };
  await expectFailed(scenario("many"), 1);
  await expectFailed(scenario("persistent"), 4);
  await expectFailed(scenario("property", { propertySuite: true }), 1, /seed\/property/);
  await expectFailed(scenario("seed-message"), 1, /seed\/property/);
  await expectFailed(scenario("crash"), 1, /run-level error|crash/);
  await expectFailed(scenario("crash-passed"), 1, /run-level error/);
  await expectFailed(scenario("cleanup"), 1, /run-level error/);
  await expectFailed(scenario("missing"), 1, /missing TRX/);
  await expectFailed(scenario("no-tests"), 1, /no executed tests/);
  await expectFailed(scenario("rerun-missing"), 4, /every failed test/);
  await expectFailed(scenario("persistent", { suffix: "-check", kind: "check" }), 1, /test failure/);
  fs.writeFileSync(count, "0");
  const oneNamed = step("required-one", `node '${fake}' current-one`, {
    kind: "check", dotnetTest: true, project: "Aronia.Core.Tests", requiredTests: ["OpenApiTests.One", "OpenApiTests.Two"], env: { FAKE_COUNT: count },
  });
  const oneRes = await runFake(repo, [oneNamed], { t, aux, shared });
  assert.equal(oneRes.result.exitCode, 1);
  assert.match(oneRes.result.rows[0].reason, /named test\(s\) did not run: OpenApiTests\.Two/);
  fs.writeFileSync(count, "0");
  const bothNamed = step("required-both", `node '${fake}' current-both`, {
    kind: "check", dotnetTest: true, project: "Aronia.Core.Tests", requiredTests: ["OpenApiTests.One", "OpenApiTests.Two"], env: { FAKE_COUNT: count },
  });
  const bothRes = await runFake(repo, [bothNamed], { t, aux, shared });
  assert.equal(bothRes.result.exitCode, 0, bothRes.out);
  fs.writeFileSync(count, "0");
  const skippedRun = await runFake(repo, [scenario("skipped")], { t, aux, shared });
  assert.equal(skippedRun.result.exitCode, 0, skippedRun.out);
  assert.equal(skippedRun.result.rows[0].result, "passed");
  assert.equal(Number(fs.readFileSync(count, "utf8")), 1);
  const emptyCheck = scenario("no-tests", { suffix: "-check", kind: "check" });
  await expectFailed(emptyCheck, 1, /no executed tests/);
  fs.writeFileSync(count, "0");
  const afterFail = step("after-fail", `node '${fake}' pass`, {
    kind: "check", dotnetTest: true, project: "Aronia.Core.Tests", after: "exit 5", env: { FAKE_COUNT: count },
  });
  const af = await runFake(repo, [afterFail], { t, aux, shared });
  assert.equal(af.result.exitCode, 1);
  assert.match(af.result.rows[0].reason, /after command exited 5/);

  // Seed source detection: a class using new Random / CsCheck / a seed env is never retried.
  const testDir = path.join(repo, "tests", "Aronia.Core.Tests");
  fs.mkdirSync(testDir, { recursive: true });
  fs.writeFileSync(path.join(testDir, "SeedTests.cs"), "public sealed class SeedTests { private static readonly Random R = new Random(1); }\n");
  execFileSync("git", ["add", "tests/Aronia.Core.Tests/SeedTests.cs"], { cwd: repo });
  execFileSync("git", ["-c", "commit.gpgsign=false", "commit", "-q", "-m", "seed test"], { cwd: repo });
  await expectFailed(scenario("seed-source"), 1, /seed\/property/);
  assert.equal(looksSeededSource("using CsCheck;"), true);
  assert.equal(looksSeededSource("new Random(3)"), true);
  assert.equal(looksSeededSource("ARONIA_PROPERTY_SEED"), true);
  assert.equal(looksSeededMessage("Seed 9 failed"), true);
  const filter = displayNameFilter([{ name: 'Aronia.Core.Tests.RichTextFixtureTests.Parses(name: "nodeLimitExact")', fqn: "Aronia.Core.Tests.RichTextFixtureTests.Parses" }]);
  assert.match(filter, /DisplayName~nodeLimitExact/);
  assert.match(filter, /DisplayName~Aronia\.Core\.Tests\.RichTextFixtureTests\.Parses/);
  assert.ok(!filter.includes("FullyQualifiedName"));
  assert.equal(verifyTrx("<TestRun></TestRun>", { exitCode: 0 }).ok, false);
  assert.equal(verifyTrx("", { exitCode: 0 }).ok, false);
});

test("skipped is not a pass; dependency failure skips dependants; zero steps never print PASSED", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t);
  const counter = path.join(aux, "ran.txt");
  const a = step("a", "false"), b = step("b", `echo x > '${counter}'`, { deps: ["a"] });
  const r = await runFake(repo, [a, b], { t, aux });
  assert.equal(r.result.exitCode, 1);
  assert.equal(r.result.rows.find((x) => x.name === "a").result, "failed");
  assert.equal(r.result.rows.find((x) => x.name === "b").result, "skipped");
  assert.equal(fs.existsSync(counter), false, "dependent step must not run");
  assert.match(r.out, /FAILED\s*$/);
  assert.ok(!/^PASSED/m.test(r.out));
  assert.equal(summarize([{ name: "x", result: "skipped" }]).exitCode, 1);
  assert.equal(summarize([{ name: "x", result: "skipped" }]).lastLine, "FAILED");
  const empty = await runFake(repo, [], { t, aux });
  assert.equal(empty.result.exitCode, 0);
  assert.ok(!/PASSED/.test(empty.out));
  assert.match(empty.out, /No steps selected/);
});

test("dirty worktree is refused before anything runs; clean no-commit branch says no steps apply; missing base is an error", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), count = path.join(aux, "runs.txt");
  const s = step("s", `echo x >> '${count}'`);
  fs.writeFileSync(path.join(repo, "untracked.txt"), "dirty\n");
  const out = capture(), err = capture();
  const dirty = await runCli(["--base", "HEAD"], { root: repo, env: {}, stdout: out.stream, stderr: err.stream, versions });
  assert.equal(dirty.exitCode, 2);
  assert.match(err.text, /not clean/);
  assert.ok(!/nothing to run|No files changed|PASSED/i.test(out.text));
  fs.rmSync(path.join(repo, "untracked.txt"));
  const cleanOut = capture(), cleanErr = capture();
  const clean = await runCli(["--base", "HEAD"], { root: repo, env: {}, stdout: cleanOut.stream, stderr: cleanErr.stream, versions });
  assert.equal(clean.exitCode, 0);
  assert.match(cleanOut.text, /no steps apply/);
  assert.ok(!/PASSED/.test(cleanOut.text));
  const missing = await runCli(["--base", "does-not-exist"], { root: repo, env: {}, stdout: capture().stream, stderr: capture().stream, versions });
  assert.equal(missing.exitCode, 2);
  fs.writeFileSync(path.join(repo, "tracked.txt"), "modified\n");
  const dirtyRun = await runFake(repo, [s], { t, aux });
  assert.equal(dirtyRun.result.exitCode, 2);
  assert.equal(fs.existsSync(count), false);
});

test("a tree or HEAD change during the run fails and records nothing", async (t) => {
  for (const command of ["printf 'changed\\n' >> tracked.txt", "git -c commit.gpgsign=false commit --allow-empty -q -m changed"]) {
    const repo = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared");
    const r = await runFake(repo, [step("mutating", command)], { t, aux, shared });
    assert.equal(r.result.exitCode, 1);
    assert.ok(r.result.worktreeChanged);
    assert.match(r.out, /FAILED/);
    assert.match(r.err, /Refusing to record results/);
    assert.equal(fs.existsSync(path.join(shared, "results")), false);
  }
});

test("the batch's gate is the default, and leaves nightly's steps out unless the change is to what they test", () => {
  assert.equal(parseArgs([]).full, true);
  for (const mode of ["--all", "--nightly", "--only=build"]) assert.equal(parseArgs([mode]).full, false);
  assert.throws(() => parseArgs(["--quick"]), /unknown option/);
  assert.throws(() => parseArgs(["--full", "--all"]), /cannot be combined/);
  for (const name of NIGHTLY_STEPS) assert.ok(STEPS.some((s) => s.name === name && !s.nightlyOnly), name);
  for (const file of ["src/Aronia.Core/X.cs", "src/Aronia.Sqlite/X.cs", "packages/client/src/x.ts", "Directory.Packages.props", "pnpm-lock.yaml", "samples/x"]) {
    const { selected, excluded } = selectSteps({ changedFiles: [file] });
    assert.deepEqual(selected.filter((i) => NIGHTLY_STEPS.has(i.step.name)).map((i) => i.step.name), [], file);
    for (const name of NIGHTLY_STEPS) assert.ok(excluded.some((e) => e.name === name && e.reason.startsWith(NOT_ON_ACTIONS.has(name) ? "left to a release" : "left to nightly")), `${file}: ${name}`);
  }
  // A root or unknown path, before or after it, hides no other file's rows.
  const names = (changedFiles, readFile) => selectSteps({ changedFiles, readFile }).selected.map((i) => i.step.name);
  for (const root of ["Directory.Packages.props", "pnpm-lock.yaml", "unclassified/new.xyz"]) {
    for (const files of [[root, "src/Aronia.EntityFrameworkCore/X.cs"], ["src/Aronia.EntityFrameworkCore/X.cs", root]]) {
      const got = names(files);
      for (const name of ["e2e-efcore", "e2e-efcore-sqlite", "e2e-pack", "e2e-razor"]) assert.ok(got.includes(name), `${files}: ${name}`);
      assert.ok(!got.includes("e2e-aot"), files.join());
    }
  }
  // A changed timing test runs, on each storage it has; another test of its project brings none in.
  const timing = (file, text) => names([file], () => text).filter((n) => n.startsWith("timing-"));
  assert.deepEqual(timing("tests/Aronia.IntegrationTests/X.cs", '[Trait("Timing", "true")]'), ["timing-Aronia.IntegrationTests", "timing-Aronia.IntegrationTests-sqlite"]);
  assert.deepEqual(timing("packages/client/test/x.test.ts", 'it("[timing] x")'), ["timing-npm"]);
  assert.deepEqual(timing("tests/Aronia.IntegrationTests/X.cs", "[Fact]"), []);
  // Every other one has a row that brings it in.
  const named = new Set(SELECTION_ROWS.flatMap(([, steps]) => steps));
  for (const name of NIGHTLY_STEPS) assert.ok(named.has(name) || name === "e2e-pack" || STEPS.find((s) => s.name === name).timing, name);
});

test("timing tests: every marked project has a step, and its suites leave them out", () => {
  const marked = new Set();
  for (const file of fs.globSync("tests/*/**/*.cs", { cwd: repoRoot })) {
    if (/\/(bin|obj)\//.test(file)) continue;
    if (fs.readFileSync(path.join(repoRoot, file), "utf8").includes('[Trait("Timing"')) marked.add(file.split("/")[1]);
  }
  const timed = STEPS.filter((s) => s.timing && s.dotnetTest);
  assert.deepEqual([...marked].sort(), [...new Set(timed.map((s) => s.project))].sort());
  for (const suite of STEPS.filter((s) => s.kind === "dotnet-test" && !s.timing)) {
    assert.equal(suite.filter, marked.has(suite.project) ? "Timing!=true" : undefined, suite.name);
  }
  for (const s of STEPS.filter((x) => x.timing)) assert.ok(s.exclusive, s.name);
  assert.deepEqual(testArguments(timed[0], "DisplayName~A|DisplayName~B"), { filter: "(Timing=true)&(DisplayName~A|DisplayName~B)", runSettings: "xUnit.MaxParallelThreads=1" });
  assert.notDeepEqual(stepDefinition(timed[0]), stepDefinition({ ...timed[0], filter: null }), "the filter is in the key");
  const npm = fs.globSync(["packages/*/test/**/*.test.{ts,tsx}", "samples/web/test/**/*.test.{ts,tsx}"], { cwd: repoRoot })
    .filter((f) => !f.includes("node_modules") && fs.readFileSync(path.join(repoRoot, f), "utf8").includes("[timing]"));
  const names = new Set(npm.map((f) => JSON.parse(fs.readFileSync(path.join(repoRoot, ...f.split("/").slice(0, 2), "package.json"), "utf8")).name));
  assert.deepEqual([...names].sort(), [...TIMING_PACKAGES].sort());
});

test("a gate is refused on a branch of its own, and one waits for another whatever its worktree", async (t) => {
  for (const b of ["main", "gate/security-batch", "release/preview.21"]) assert.ok(mayRunGate(b), b);
  for (const b of ["", undefined, "feat/x", "gate/", "mainly", "fix/gate/x"]) assert.ok(!mayRunGate(b), String(b));
  const repo = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared");
  const run = async (args, env = {}) => {
    const out = capture(), err = capture();
    const result = await runCli(args, { root: repo, env, stdout: out.stream, stderr: err.stream, versions, sharedDir: shared, logsDir: path.join(aux, "logs"), minMemoryBytes: 0 });
    return { result, out: out.text, err: err.text };
  };
  execFileSync("git", ["checkout", "-q", "-b", "feat/x"], { cwd: repo });
  for (const mode of [[], ["--full"], ["--all"], ["--nightly"], ["--only", "gate-tests"]]) {
    const refused = await run([...mode, "--base", "HEAD"]);
    assert.equal(refused.result.exitCode, 2);
    assert.match(refused.err, /Refusing to run the gate on 'feat\/x'/);
  }
  assert.equal((await run(["--plan", "--base", "HEAD"])).result.exitCode, 0);
  assert.equal((await run(["--base", "HEAD"], { GITHUB_ACTIONS: "true" })).result.exitCode, 0, "a runner of GitHub's takes any branch");
  execFileSync("git", ["checkout", "-q", "-b", "gate/batch"], { cwd: repo });
  assert.equal((await run(["--full", "--base", "HEAD"])).result.exitCode, 0);

  const makeStop = () => { const fns = new Set(); return { stopped: false, onStop(f) { fns.add(f); return () => fns.delete(f); }, stop() { this.stopped = true; for (const f of [...fns]) f(); } }; };
  const said = [], first = await fullGateLock(shared, "/one", "gate/a", makeStop(), (x) => said.push(x));
  let second = null;
  const waiting = fullGateLock(shared, "/two", "gate/b", makeStop(), (x) => said.push(x)).then((l) => (second = l));
  await new Promise((r) => setTimeout(r, 300));
  assert.equal(second, null);
  assert.match(said.join(""), /one full gate \(last taken by gate\/a in \/one/);
  // Named steps don't wait for it, nightly's or not (the step itself fails: this repository has no such file).
  for (const mode of [[], ["--nightly"]]) {
    const named = await run([...mode, "--only", "gate-tests"]);
    assert.equal(named.result.exitCode, 1, named.err);
    assert.match(named.out, /^FAIL   step=gate-tests/m);
  }
  first.release();
  await waiting;
  second.release();
});

test("a rerun that also finds another case of the theory is flaky when both pass", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), fake = writeFakeDotnet(aux);
  const s = dotnetStep("dt-extra", fake, "rerun-extra", { env: { FAKE_COUNT: path.join(aux, "count") } });
  const run = await runFake(repo, [s], { t, aux });
  assert.equal(run.result.exitCode, 0, run.out);
  assert.equal(run.result.rows[0].result, "flaky");
});

test("a step waiting for a slot holds none, so the others stay in use", async (t) => {
  const repo = makeRepo(t), repoB = makeRepo(t), repoC = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared"), go = path.join(aux, "go");
  const timing = (name, command) => step(name, command, { exclusive: true, timing: true });
  const hold = `touch '${path.join(aux, "held")}'; while [ ! -e '${go}' ]; do sleep 0.02; done`;
  const opts = { t, aux, sharedDir: shared, slots: 2 };
  const long = runFake(repo, [step("long", hold)], opts);
  while (!fs.existsSync(path.join(aux, "held"))) await new Promise((r) => setTimeout(r, 20));
  // With one of two slots taken for long, a timing step and another gate's steps still get through the other.
  const [a, b] = await Promise.all([runFake(repoB, [timing("t1", "sleep 0.1"), timing("t2", "true")], opts), runFake(repoC, [step("x", "true"), step("y", "true")], opts)]);
  assert.equal(a.result.exitCode, 0); assert.equal(b.result.exitCode, 0);
  fs.writeFileSync(go, "");
  assert.equal((await long).result.exitCode, 0);
});

test("exclusive steps never overlap; different worktrees' gates share the slot queue and honour it", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), events = path.join(aux, "events.jsonl");
  const agent = path.join(aux, "agent.mjs");
  fs.writeFileSync(agent, `import fs from "node:fs";
fs.appendFileSync(process.env.EVENTS, JSON.stringify({ gate: process.env.GATE, event: "start", t: Date.now() }) + "\\n");
setTimeout(() => fs.appendFileSync(process.env.EVENTS, JSON.stringify({ gate: process.env.GATE, event: "end", t: Date.now() }) + "\\n"), Number(process.argv[2]));
`);
  const mk = (name, gate, extra = {}) => step(name, `node '${agent}' 200`, { env: { EVENTS: events, GATE: gate }, ...extra });
  const ex = await runFake(repo, [mk("ex-a", "A", { exclusive: true }), mk("ex-b", "B", { exclusive: true }), step("normal", `node '${agent}' 50`, { env: { EVENTS: events, GATE: "N" } })], { t, aux, slots: 2 });
  assert.equal(ex.result.exitCode, 0);
  assert.equal(maxOverlap(parseIntervals(fs.readFileSync(events, "utf8"))), 1);

  // Two different worktrees of one clone with slots=1 serialize through the shared slot.
  fs.rmSync(events);
  const repoB = makeRepo(t), aux2 = tempDir(t), shared = path.join(aux2, "shared");
  const logs = (n) => path.join(aux2, `logs-${n}`);
  const opts = (root, gate, rootAux) => ({
    root, sharedDir: shared, logsDir: logs(gate), minMemoryBytes: 0, slots: 1, versions, handleSignals: false, fresh: true,
    selected: selectedOf([mk(`step-${gate}`, gate)]),
  });
  // sharedDir is outside the repos; the agent/events paths must be absolute (they are).
  // A .NET test step holds its slot as a plain one does (it has no TRX here, so it fails, after it ran).
  for (const [extra, code] of [[{}, 0], [{ kind: "dotnet-test", dotnetTest: true, project: "Aronia.Core.Tests" }, 1]]) {
    fs.rmSync(events, { force: true });
    const start = (root, gate) => spawnGateChild({ ...opts(root, gate, aux2), selected: selectedOf([
      { ...mk(`step-${gate}`, gate, extra), command: `node '${agent}' 200 #` }]) }, aux2);
    const [ra, rb] = await Promise.all([start(repo, "A").done, start(repoB, "B").done]);
    assert.equal(ra.code, code, ra.err); assert.equal(rb.code, code, rb.err);
    const ran = fs.readFileSync(events, "utf8");
    assert.equal(ran.trim().split("\n").length, 4, "both steps ran");
    assert.equal(maxOverlap(parseIntervals(ran)), 1);
  }
});

test("the worktree lock serializes two gates in one worktree and says that it waits; it is not inherited by grandchildren", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), events = path.join(aux, "events.jsonl"), shared = path.join(aux, "shared");
  const agent = path.join(aux, "agent.mjs");
  fs.writeFileSync(agent, `import fs from "node:fs";
fs.appendFileSync(process.env.EVENTS, JSON.stringify({ gate: process.env.GATE, event: "start", t: Date.now() }) + "\\n");
fs.writeFileSync(process.env.MARK, String(process.pid));
setTimeout(() => fs.appendFileSync(process.env.EVENTS, JSON.stringify({ gate: process.env.GATE, event: "end", t: Date.now() }) + "\\n"), Number(process.argv[2]));
`);
  const opts = (gate, ms) => ({
    root: repo, sharedDir: shared, logsDir: path.join(aux, `logs-${gate}`), minMemoryBytes: 0, slots: 2, versions,
    handleSignals: false, fresh: true,
    selected: selectedOf([step(`step-${gate}`, `node '${agent}' ${ms}`, { env: { EVENTS: events, GATE: gate, MARK: path.join(aux, `mark-${gate}`) } })]),
  });
  const a = spawnGateChild(opts("A", 350), aux);
  await waitFile(path.join(aux, "mark-A"));
  const b = spawnGateChild(opts("B", 30), aux);
  const [ra, rb] = await Promise.all([a.done, b.done]);
  assert.equal(ra.code, 0, ra.err); assert.equal(rb.code, 0, rb.err);
  assert.match(rb.out, /Waiting for another gate holding the gate in this worktree/);
  const intervals = parseIntervals(fs.readFileSync(events, "utf8"));
  assert.equal(intervals.length, 2);
  assert.ok(intervals.find((i) => i.gate === "B").start >= intervals.find((i) => i.gate === "A").end, "same worktree gates overlapped");

  // A long-lived grandchild must not inherit the slot lock fd.
  const detach = path.join(aux, "detach.mjs"), pidFile = path.join(aux, "grandchild.pid");
  fs.writeFileSync(detach, `import fs from "node:fs"; fs.writeFileSync(${JSON.stringify(pidFile)}, String(process.pid)); setTimeout(() => {}, 30000);\n`);
  const shared2 = path.join(aux, "shared2");
  const spawn = step("spawns-grandchild", `(node '${detach}' >/dev/null 2>&1 &)`);
  await runFake(repo, [spawn], { t, aux, shared: shared2, slots: 1 });
  const pid = await waitPidFile(pidFile);
  assert.equal(killIfPositive(pid, 0), true);
  const started = Date.now();
  const quick = await runFake(repo, [step("quick", "true")], { t, aux, shared: shared2, slots: 1, fresh: true });
  assert.equal(quick.result.exitCode, 0);
  assert.ok(Date.now() - started < 4000, "slot lock leaked to grandchild");
  const fds = fs.readdirSync(`/proc/${pid}/fd`).map((fd) => { try { return fs.readlinkSync(`/proc/${pid}/fd/${fd}`); } catch { return ""; } });
  assert.ok(fds.every((target) => !target.includes(shared2)), "grandchild holds a gate lock");
  killIfPositive(pid, "SIGKILL");
});

test("SIGKILL frees the slot; a name lock serializes template-like steps; the worktree/template locks wait", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared"), events = path.join(aux, "events");
  const long = path.join(aux, "long.mjs"), pidFile = path.join(aux, "long.pid"), startedFile = path.join(aux, "long.started");
  fs.writeFileSync(long, `import fs from "node:fs"; fs.writeFileSync(${JSON.stringify(startedFile)}, "1"); fs.writeFileSync(${JSON.stringify(pidFile)}, String(process.pid)); setTimeout(() => {}, 30000);\n`);
  const killer = spawnGateChild({
    root: repo, sharedDir: shared, logsDir: path.join(aux, "logs-kill"), minMemoryBytes: 0, slots: 1, versions,
    handleSignals: false, fresh: true, selected: selectedOf([step("long", `node '${long}'`)]),
  }, aux);
  await waitFile(startedFile);
  killer.child.kill("SIGKILL");
  const killed = await killer.done;
  assert.equal(killed.signal, "SIGKILL");
  const started = Date.now();
  const quick = await runFake(repo, [step("quick", "true")], { t, aux, shared, slots: 1, fresh: true });
  assert.equal(quick.result.exitCode, 0);
  assert.ok(Date.now() - started < 4000, "slot not freed after SIGKILL");
  const pid = await waitPidFile(pidFile);
  killIfPositive(pid, "SIGKILL");

  // Name lock: two gates on different roots, slots=2, both require the same named lock.
  const repo2 = makeRepo(t), shared2 = path.join(aux, "shared2");
  const agent = path.join(aux, "agent.mjs");
  fs.writeFileSync(agent, `import fs from "node:fs";
fs.appendFileSync(process.env.EVENTS, JSON.stringify({ gate: process.env.GATE, event: "start", t: Date.now() }) + "\\n");
setTimeout(() => fs.appendFileSync(process.env.EVENTS, JSON.stringify({ gate: process.env.GATE, event: "end", t: Date.now() }) + "\\n"), 200);
`);
  const mk = (gate) => ({
    root: gate === "A" ? repo : repo2, sharedDir: shared2, logsDir: path.join(aux, `logs-n-${gate}`), minMemoryBytes: 0, slots: 2,
    versions, handleSignals: false, fresh: true,
    selected: selectedOf([step(`named-${gate}`, `node '${agent}'`, { nameLocks: ["e2e-template"], env: { EVENTS: events, GATE: gate } })]),
  });
  const [na, nb] = await Promise.all([spawnGateChild(mk("A"), aux).done, spawnGateChild(mk("B"), aux).done]);
  assert.equal(na.code, 0, na.err); assert.equal(nb.code, 0, nb.err);
  assert.equal(maxOverlap(parseIntervals(fs.readFileSync(events, "utf8").trim().split("\n").map((l) => l).join("\n"))), 1);
});

test("a pid that isn't above 0 is never signalled", (t) => {
  for (const pid of [0, -1, 1, null, undefined, NaN]) assert.equal(groupAlive(pid), false, String(pid));
  const dir = tempDir(t), script = path.join(dir, "zero.mjs");
  fs.writeFileSync(script, `import { signalGroup, groupAlive } from ${JSON.stringify(gateUrl)};
for (const pid of [0, null, undefined, NaN]) {
  signalGroup(pid, "SIGTERM");
  if (groupAlive(pid)) process.exit(2);
}
`);
  const r = spawnSync(process.execPath, [script], { encoding: "utf8", timeout: 5000, detached: true });
  assert.equal(r.status, 0, r.stderr);
});

test("memory is awaited before a slot and rechecked after winning it (releasing the slot while waiting)", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared");
  const high = 10000, low = 1;
  let calls = 0;
  const seq = [high, high, low, low, high, high, high, high, high];
  const started = Date.now();
  let stepStart = 0;
  const s = step("memory", "true");
  const r = await runFake(repo, [s], {
    t, aux, shared, minMemoryBytes: 100, memoryPollMs: 30,
    availableMemoryBytes: () => seq[Math.min(calls++, seq.length - 1)],
  });
  assert.equal(r.result.exitCode, 0);
  assert.ok(calls >= 5, `expected memory recheck after slot, calls=${calls}`);
  assert.ok(Date.now() - started >= 20, "waited for memory after releasing the slot");
  assert.match(r.out, /Waiting for memory for memory:/);
  // A second, always-high check runs once and has no delay.
  calls = 0;
  const r2 = await runFake(repo, [step("memory-2", "true")], {
    t, aux, shared, minMemoryBytes: 100, memoryPollMs: 500, availableMemoryBytes: () => { calls++; return high; },
  });
  assert.equal(r2.result.exitCode, 0);
  assert.doesNotMatch(r2.out, /Waiting for memory/);
  assert.ok(calls >= 2, "memory is also checked before taking the slot");
});

test("ARONIA_GATE_MIN_MEMORY_GB sets the memory a step waits for", async (t) => {
  process.env.ARONIA_GATE_MIN_MEMORY_GB = "4";
  t.after(() => { delete process.env.ARONIA_GATE_MIN_MEMORY_GB; });
  const repo = makeRepo(t), aux = tempDir(t), gb = 1024 ** 3;
  let available = 3 * gb;
  setTimeout(() => { available = 5 * gb; }, 200);
  const r = await runFake(repo, [step("s", "true")], { t, aux, minMemoryBytes: undefined, availableMemoryBytes: () => available, memoryPollMs: 20 });
  assert.equal(r.result.exitCode, 0);
  assert.match(r.out, /3\.0 GB available, need 4\.0 GB/);
});

test("a step waits for a limit on the session's memory too, however much the computer has free", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared"), GB = 1024 ** 3;
  const run = async (name, seq) => {
    let calls = 0;
    const r = await runFake(repo, [step(name, "true")], {
      t, aux, shared, minMemoryBytes: 100, memoryPollMs: 10, availableMemoryBytes: () => 100 * GB,
      groupMemory: () => seq[Math.min(calls++, seq.length - 1)],
    });
    assert.equal(r.result.exitCode, 0);
    return r.out;
  };
  assert.match(await run("group-low", [{ available: 2 * GB, min: 8 * GB }, { available: 9 * GB, min: 8 * GB }]),
    /Waiting for memory for group-low: 2\.0 GB available within this session's memory limit, need 8\.0 GB/);
  assert.doesNotMatch(await run("group-none", [null]), /Waiting for memory/);
  assert.doesNotMatch(await run("group-enough", [{ available: 3 * GB, min: 2 * GB }]), /Waiting for memory/);
});

test("the session's memory limit is the tightest one above it, found from inside a container too", (t) => {
  const mount = tempDir(t), GB = 1024 ** 3;
  const group = (rel, files) => {
    const folder = path.join(mount, rel);
    fs.mkdirSync(folder, { recursive: true });
    for (const [name, text] of Object.entries({ "cgroup.procs": "", ...files })) fs.writeFileSync(path.join(folder, name), text);
  };
  group("user.slice/other", {});
  group("user.slice/me/app/agents", { "memory.high": "max\n", "memory.max": `${100 * GB}\n`, "memory.current": `${9 * GB}\n`, "memory.stat": `inactive_file ${GB}\n` });
  group("user.slice/me/app", { "memory.high": `${20 * GB}\n`, "memory.max": `${28 * GB}\n`, "memory.current": `${15 * GB}\n`, "memory.stat": `anon 5\ninactive_file ${GB / 4}\nactive_file ${GB / 2}\nslab_reclaimable ${GB / 4}\nshmem ${GB}\n` });
  group("user.slice/me/app/agents/leaf", { "memory.high": "max\n", "memory.max": "max\n" });
  const leaf = path.join(mount, "user.slice/me/app/agents/leaf");
  const mountinfo = (root) => `1 0 0:1 / /proc rw - proc proc rw\n2 0 0:2 / ${mount}-hidden rw - cgroup2 cgroup2 rw\n3 0 0:2 ${root} ${mount} rw shared:1 - cgroup2 cgroup2 rw\n`;

  assert.deepEqual(findMemoryGroup(mountinfo("/"), "0::/user.slice/me/app/agents/leaf\n"), { mount, folder: leaf });
  // A namespace whose root is user.slice/me/box: the group is one level up from it, the host's mount three.
  assert.deepEqual(findMemoryGroup(mountinfo("/../../.."), "0::/../app/agents/leaf\n"), { mount, folder: leaf });
  assert.equal(findMemoryGroup(mountinfo("/"), "0::/gone\n"), null);
  assert.equal(findMemoryGroup("", "1:name=systemd:/\n"), null);
  // A mount of another part of the tree, and hidden levels that two groups fit: no answer rather than a wrong one.
  assert.equal(findMemoryGroup(mountinfo("/system.slice"), "0::/mine.slice/user.slice/me/app/agents/leaf\n"), null);
  group("other.slice/me/app/agents/leaf", {});
  assert.equal(findMemoryGroup(mountinfo("/../../.."), "0::/../app/agents/leaf\n"), null);
  assert.deepEqual(groupMemory({ mount, folder: leaf }), { available: 6 * GB, min: 8 * GB });
  assert.equal(groupMemory({ mount, folder: path.join(mount, "user.slice/other") }), null);

  const files = { "/proc/self/mountinfo": mountinfo("/"), "/proc/self/cgroup": "0::/user.slice/me/app/agents/leaf\n" };
  assert.deepEqual(readGroup({}, (name) => files[name]), { available: 6 * GB, min: 8 * GB });
});

test("of several memory limits the one that is shortest of what a step needs counts, not the one with the least left", (t) => {
  const mount = tempDir(t), GB = 1024 ** 3;
  const group = (rel, high, max, current) => {
    fs.mkdirSync(path.join(mount, rel), { recursive: true });
    for (const [name, value] of Object.entries({ "memory.high": high, "memory.max": max, "memory.current": current })) fs.writeFileSync(path.join(mount, rel, name), `${value}\n`);
    fs.writeFileSync(path.join(mount, rel, "memory.stat"), "anon 1\n");
  };
  group("outer", "max", 32 * GB, 27 * GB);
  group("outer/inner", 4 * GB, "max", GB);
  // The inner one has 3 of the 2 GB it needs, half of its small limit; the outer one, with only a hard limit, 5 of 8.
  assert.deepEqual(groupMemory({ mount, folder: path.join(mount, "outer/inner") }), { available: 5 * GB, min: 8 * GB });
  group("outer", "max", 32 * GB, 2 * GB);
  assert.deepEqual(groupMemory({ mount, folder: path.join(mount, "outer/inner") }), { available: 3 * GB, min: 2 * GB });
});

test("ports are chosen by locking in order, probed by listening, below 32768 and disjoint between reservations", async (t) => {
  const aux = tempDir(t), shared = path.join(aux, "shared");
  const stop = { stopped: false, onStop: () => () => {} };
  // Real probe listens on the port.
  const server = net.createServer();
  await new Promise((resolve) => server.listen({ port: 0, host: "127.0.0.1", exclusive: true }, resolve));
  const bound = server.address().port;
  assert.equal(await probePort(bound), false, "an occupied port is not free");
  await new Promise((resolve) => server.close(resolve));
  assert.equal(await probePort(bound), true, "a released port is free");

  // Injected probe: port 10000 is occupied, so try locks in order and use 10001.
  const occupied = 10000;
  const one = await reservePorts(shared, [{ env: "X", offsets: [0] }], stop, {
    range: [10000, 10004], rng: () => 0, probePort: async (p) => p !== occupied,
  });
  assert.equal(one.env.X, "10001");
  one.release();

  const fams = [{ env: "A", offsets: [0] }, { env: "B", offsets: [0] }];
  const p1 = reservePorts(shared, fams, stop, { range: [10000, 10020], rng: () => 0, probePort: async () => true });
  const p2 = reservePorts(shared, fams, stop, { range: [10000, 10020], rng: () => 0, probePort: async () => true });
  const [r1, r2] = await Promise.all([p1, p2]);
  const values = [...Object.values(r1.env), ...Object.values(r2.env)].map(Number);
  assert.equal(new Set(values).size, values.length, "concurrent reservations overlapped");
  for (const v of values) assert.ok(v < 32768 && v > 0);
  r1.release(); r2.release();
  const template = STEPS.find((s) => s.name === "e2e-template-tanstack");
  const tport = await reservePorts(shared, template.ports, stop, { rng: () => 0.3, probePort: async () => true });
  assert.ok(tport && Object.keys(tport.env).length === 4);
  const list = template.ports.flatMap((f) => f.offsets.map((o) => Number(tport.env[f.env]) + o));
  assert.equal(new Set(list).size, list.length);
  assert.ok(list.every((p) => p > 0 && p < 32768));
  tport.release();
});

test("SIGTERM forwards to process groups, waits for cleanup traps (also behind && true), and leaves no process", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared");
  const trap = path.join(aux, "trap.mjs"), started = path.join(aux, "started"), cleaned = path.join(aux, "cleaned"), pidFile = path.join(aux, "trap.pid");
  fs.writeFileSync(trap, `import fs from "node:fs";
fs.writeFileSync(${JSON.stringify(pidFile)}, String(process.pid));
process.on("SIGTERM", () => setTimeout(() => { fs.writeFileSync(${JSON.stringify(cleaned)}, "1"); process.exit(0); }, 250));
fs.writeFileSync(${JSON.stringify(started)}, "1");
setInterval(() => {}, 1000);
`);
  const gate = spawnGateChild({
    root: repo, sharedDir: shared, logsDir: path.join(aux, "logs"), minMemoryBytes: 0, slots: 1, versions, fresh: true,
    selected: selectedOf([step("trap-step", `node '${trap}' && true`)]),
  }, aux);
  await waitFile(started);
  const pid = await waitPidFile(pidFile);
  const signalAt = Date.now();
  gate.child.kill("SIGTERM");
  const done = await gate.done;
  assert.notEqual(done.code, 0);
  assert.ok(fs.existsSync(cleaned), "cleanup trap did not finish");
  assert.ok(Date.now() - signalAt >= 200, "gate returned before the cleanup trap finished");
  assert.equal(killIfPositive(pid, 0), false, "trap process survives the gate");
  assert.match(done.out, /INTERRUPTED/);
});

test("SIGTERM to the whole process tree, the supervisor too, frees no lock before the step's cleanup is done", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared");
  const script = path.join(aux, "trap.mjs"), started = path.join(aux, "started"), cleaned = path.join(aux, "cleaned");
  fs.writeFileSync(script, `import fs from "node:fs";
process.on("SIGTERM", () => setTimeout(() => { fs.writeFileSync(${JSON.stringify(cleaned)}, "1"); process.exit(0); }, 500));
fs.writeFileSync(${JSON.stringify(started)}, "1");
setInterval(() => {}, 1000);
`);
  const gate = spawnGateChild({
    root: repo, sharedDir: shared, logsDir: path.join(aux, "logs"), minMemoryBytes: 0, slots: 1, versions, fresh: true,
    selected: selectedOf([step("trap-step", `node '${script}' && true`, { nameLocks: ["e2e-template"] })]),
  }, aux);
  await waitFile(started);
  const parents = new Map(execFileSync("ps", ["-eo", "pid=,ppid="], { encoding: "utf8" }).trim().split("\n").map((l) => l.trim().split(/\s+/).map(Number)));
  const below = (pid) => { for (let p = pid; p > 1; p = parents.get(p) ?? 0) if (p === gate.child.pid) return true; return false; };
  const tree = [...parents.keys()].filter(below);
  assert.ok(tree.length >= 4, `gate, supervisor, shell and step: ${tree}`);
  for (const pid of tree) killIfPositive(pid, "SIGTERM");
  const done = await gate.done;
  assert.notEqual(done.code, 0);
  assert.ok(fs.existsSync(cleaned), "the gate let go of its locks while the step was still cleaning up");
});

test("a step stopped through its supervisor alone fails, even when it answers with exit code 0", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), started = path.join(aux, "started");
  const gate = spawnGateChild({
    root: repo, sharedDir: path.join(aux, "shared"), logsDir: path.join(aux, "logs"), minMemoryBytes: 0, slots: 1, versions, fresh: true,
    selected: selectedOf([step("trap-step", `trap 'exit 0' TERM; echo 1 > '${started}'; while :; do sleep 0.05 || true; done`)]),
  }, aux);
  await waitFile(started);
  const children = execFileSync("ps", ["-o", "pid=", "--ppid", String(gate.child.pid)], { encoding: "utf8" }).trim().split("\n").map(Number);
  assert.equal(children.length, 1, "the gate's only child is the supervisor");
  assert.equal(killIfPositive(children[0], "SIGTERM"), true);
  const done = await gate.done;
  assert.notEqual(done.code, 0);
  assert.match(done.out, /FAIL +step=trap-step/);
  assert.doesNotMatch(done.out, /PASS +step=trap-step/);
});

test("summary helpers and trx parser classify failures, flaky, skipped and malformed runs", () => {
  const xml = `<TestRun><Results><UnitTestResult testId="a" testName="Ns.A" outcome="Failed"><Output><ErrorInfo><Message>seed 5</Message></ErrorInfo></Output></UnitTestResult><UnitTestResult testId="b" testName="Ns.B" outcome="Passed"/></Results><TestDefinitions><UnitTest id="a" name="A"><TestMethod className="Ns" name="A" /></UnitTest><UnitTest id="b" name="B"><TestMethod className="Ns" name="B" /></UnitTest></TestDefinitions><ResultSummary outcome="Failed"><Counters total="2" executed="2" passed="1" failed="1" /></ResultSummary></TestRun>`;
  const t = parseTrx(xml);
  assert.equal(t.total, 2);
  assert.equal(t.failed.length, 1);
  assert.equal(t.failed[0].fqn, "Ns.A");
  assert.match(t.failed[0].message, /seed/);
  assert.equal(verifyTrx(xml, { exitCode: 1 }).ok, true);
  assert.equal(verifyTrx(xml, { exitCode: 0 }).ok, false);
  const table = formatSummaryTable([
    { name: "x", result: "flaky", flakyTests: ["Ns.A"], queueSeconds: 1, runSeconds: 2, log: "x.log" },
    { name: "y", result: "skipped", reason: "dependency failed: x" },
  ]);
  assert.match(table, /flaky: Ns\.A/);
  assert.match(table, /x\.log/);
  assert.equal(summarize([{ name: "x", result: "passed" }]).lastLine, "PASSED");
  assert.equal(summarize([{ name: "x", result: "flaky", flakyTests: ["T"] }]).lastLine, "PASSED with 1 flaky test");
  assert.equal(summarize([]).lastLine, "No steps selected; nothing to run.");
});

test("plan and reuse work in another checkout with the same tree, and a lock error fails instead of skipping", async (t) => {
  const repo = makeRepo(t), repo2 = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared");
  const counter = path.join(aux, "runs.txt"), s = step("pass-step", `printf 'x\\n' >> '${counter}'`);
  assert.equal(git(repo, ["rev-parse", "HEAD^{tree}"]).trim(), git(repo2, ["rev-parse", "HEAD^{tree}"]).trim());
  await runFake(repo, [s], { t, aux, shared });
  const out = capture(), err = capture();
  const plan = await runGate({ root: repo2, selected: selectedOf([s]), excluded: [], plan: true, versions, sharedDir: shared,
    callerEnv: {}, stdout: out.stream, stderr: err.stream, minMemoryBytes: 0 });
  assert.equal(plan.exitCode, 0);
  assert.match(out.text, /pass-step: selected \(test\) — passed at .* \(reusable\)/);
  const reused = await runFake(repo2, [s], { t, aux, shared });
  assert.equal(reused.result.exitCode, 0);
  assert.equal(reused.result.rows[0].reused, true);
  assert.equal(fs.readFileSync(counter, "utf8"), "x\n");

  const bogus = path.join(aux, "not-a-dir");
  fs.writeFileSync(bogus, "x");
  const stop = { stopped: false, onStop: () => () => {} };
  const ctx = { root: repo, sharedDir: bogus, logsDir: path.join(aux, "logs-lock"), options: { minMemoryBytes: 0 },
    callerEnv: {}, slots: 1, stop, active: new Set(), groups: new Set(), portOptions: {}, write: () => {}, sourceCache: new Map() };
  const res = await executeStep(ctx, { step: step("lock-error", "true"), readyAt: Date.now(), key: "k" });
  assert.ok(res.row, "a lock error must produce a row");
  assert.equal(res.row.result, "failed");
  assert.ok(!res.aborted, "a lock error must not be treated as skipped/aborted");
});

test("e2e-template refuses every existing container and -pgdata volume before setting its cleanup trap and checks again before each flag", async (t) => {
  const aux = tempDir(t);
  const { bin, log } = fakePodman(aux, `if [[ "$1" == ps ]]; then exit 0; fi
if [[ "$1" == volume && "$2" == exists && "$EXISTING_KIND" == volume && "$3" == "$EXISTING_NAME" ]]; then exit 0; fi
if [[ "$1" == container && "$2" == exists && "$EXISTING_KIND" == container && "$3" == "$EXISTING_NAME" ]]; then exit 0; fi
exit 1`);
  const stop = { stopped: false, onStop: () => () => {} };
  const ports = await reservePorts(path.join(aux, "shared"), [
    { env: "ARONIA_E2E_TPL_CMS_PORT" }, { env: "ARONIA_E2E_TPL_WEB_PORT" },
    { env: "ARONIA_E2E_TPL_ASTRO_PORT" }, { env: "ARONIA_E2E_TPL_DASHBOARD_PORT", offsets: [0, 4000, 5000] },
  ], stop, { range: [10000, 30000] });
  const names = {
    ARONIA_E2E_TPL_VOLUME: "gate-test-apphost-volume",
    ARONIA_E2E_TPL_ASTRO_VOLUME: "gate-test-astro-volume",
    ARONIA_E2E_TPL_RAZOR_VOLUME: "gate-test-razor-volume",
    ARONIA_E2E_TPL_DEV_CONTAINER: "gate-test-dev-container",
    ARONIA_E2E_TPL_ASTRO_CONTAINER: "gate-test-astro-container",
    ARONIA_E2E_TPL_RAZOR_CONTAINER: "gate-test-razor-container",
    ARONIA_E2E_TPL_BLOG_CONTAINER: "gate-test-blog-container",
  };
  const script = path.join(repoRoot, "scripts/e2e-template.sh");
  const run = (kind, name) => {
    fs.writeFileSync(log, "");
    const r = spawnSync("bash", [script], {
      cwd: repoRoot, encoding: "utf8", timeout: 30000,
      env: {
        ...process.env, PATH: `${bin}:${process.env.PATH}`, PODMAN_LOG: log, EXISTING_KIND: kind, EXISTING_NAME: name,
        ARONIA_E2E_TPL_LOCK_DIR: path.join(aux, "locks"), ARONIA_E2E_TPL_ONLY: "razor", ...names, ...ports.env,
      },
    });
    const calls = fs.existsSync(log) ? fs.readFileSync(log, "utf8") : "";
    return { ...r, calls };
  };
  const volumes = [...new Set([names.ARONIA_E2E_TPL_VOLUME, names.ARONIA_E2E_TPL_ASTRO_VOLUME, names.ARONIA_E2E_TPL_RAZOR_VOLUME,
    `${names.ARONIA_E2E_TPL_DEV_CONTAINER}-pgdata`, `${names.ARONIA_E2E_TPL_ASTRO_CONTAINER}-pgdata`,
    `${names.ARONIA_E2E_TPL_RAZOR_CONTAINER}-pgdata`, `${names.ARONIA_E2E_TPL_BLOG_CONTAINER}-pgdata`])];
  for (const volume of volumes) {
    const r = run("volume", volume);
    assert.notEqual(r.status, 0, r.stdout);
    assert.ok(r.stderr.includes(`the volume ${volume} exists already`), `${volume}: ${r.stderr}`);
    assert.ok(!/volume rm|rm -f/.test(r.calls), `cleanup touched ${volume} before the checks: ${r.calls}`);
  }
  for (const container of [names.ARONIA_E2E_TPL_DEV_CONTAINER, names.ARONIA_E2E_TPL_ASTRO_CONTAINER,
    names.ARONIA_E2E_TPL_RAZOR_CONTAINER, names.ARONIA_E2E_TPL_BLOG_CONTAINER]) {
    const r = run("container", container);
    assert.notEqual(r.status, 0, r.stdout);
    assert.ok(r.stderr.includes(`the container ${container} exists already`), `${container}: ${r.stderr}`);
    assert.ok(!/volume rm|rm -f/.test(r.calls), `cleanup touched ${container} before the checks: ${r.calls}`);
  }
  ports.release();
  const text = fs.readFileSync(script, "utf8");
  const occurrences = (needle) => text.split(needle).length - 1;
  assert.equal(occurrences('require_free_container "$RAZOR_CONTAINER"\n  RAZOR_CONTAINER_MADE=1'), 2);
  assert.equal(occurrences('require_free_container "$BLOG_CONTAINER"\n  BLOG_CONTAINER_MADE=1'), 1);
  assert.match(text, /require_free_container "\$DEV_CONTAINER"\n\s*DEV_CONTAINER_MADE=1/);
  assert.match(text, /require_free_container "\$ASTRO_CONTAINER"\n\s*ASTRO_CONTAINER_MADE=1/);
  assert.match(text, /require_free_volume "\$VOLUME"\n\s*APPHOST_VOLUME="\$VOLUME"\n\s*VOLUME_MADE=1/);
  assert.match(text, /require_free_volume "\$ASTRO_VOLUME"\n\s*APPHOST_VOLUME="\$ASTRO_VOLUME"\n\s*ASTRO_VOLUME_MADE=1/);
  assert.match(text, /require_free_volume "\$RAZOR_VOLUME"\n\s*APPHOST_VOLUME="\$RAZOR_VOLUME"\n\s*RAZOR_VOLUME_MADE=1/);
  assert.ok(!/\ncontainers\(\) \{/.test(text), "AppHost containers are still selected by name");
  // The free checks return success when nothing exists (they are called as commands under set -e).
  const prefix = templatePrefix(aux), freeBin = fakePodman(path.join(aux, "free"), "exit 1");
  const free = spawnSync("bash", ["-c", `set -euo pipefail\nsource "$PREFIX"\nCONTAINER_CLI="$FAKE"\nrequire_free_container "$DEV_CONTAINER"\nrequire_free_volume "$VOLUME"\necho free-ok\n`],
    { env: { ...process.env, PATH: `${freeBin.bin}:${process.env.PATH}`, PODMAN_LOG: freeBin.log, PREFIX: prefix.file, FAKE: freeBin.fake,
      ARONIA_E2E_TPL_LOCK_DIR: path.join(aux, "locks"), HOME: prefix.home }, encoding: "utf8", timeout: 10000 });
  assert.equal(free.status, 0, free.stderr);
  assert.match(free.stdout, /free-ok/);
});

test("e2e-template refuses an existing production port on ::1 before touching anything", async (t) => {
  const aux = tempDir(t), { bin, log } = fakePodman(aux, `if [[ "$1" == ps ]]; then exit 0; fi
if [[ "$1" == volume && "$2" == exists ]]; then exit 0; fi
exit 1`);
  const server = net.createServer();
  await new Promise((resolve, reject) => { server.once("error", reject); server.listen({ port: 0, host: "::1", exclusive: true }, resolve); });
  const prodPort = server.address().port;
  t.after(() => new Promise((resolve) => server.close(resolve)));
  const stop = { stopped: false, onStop: () => () => {} };
  const ports = await reservePorts(path.join(aux, "shared"), [
    { env: "ARONIA_E2E_TPL_CMS_PORT" }, { env: "ARONIA_E2E_TPL_WEB_PORT" },
    { env: "ARONIA_E2E_TPL_DASHBOARD_PORT", offsets: [0, 4000, 5000] },
  ], stop, { range: [10000, 30000] });
  const r = spawnSync("bash", [path.join(repoRoot, "scripts/e2e-template.sh")], {
    cwd: repoRoot, encoding: "utf8", timeout: 30000,
    env: {
      ...process.env, PATH: `${bin}:${process.env.PATH}`, PODMAN_LOG: log,
      ARONIA_E2E_TPL_LOCK_DIR: path.join(aux, "locks"), ARONIA_E2E_TPL_ONLY: "razor", ARONIA_E2E_TPL_ASTRO_PORT: String(prodPort), ...ports.env,
    },
  });
  ports.release();
  assert.notEqual(r.status, 0, r.stdout);
  assert.match(r.stderr, new RegExp(`port ${prodPort} is in use`));
  const calls = fs.existsSync(log) ? fs.readFileSync(log, "utf8") : "";
  assert.ok(!/volume rm|rm -f/.test(calls), `touched resources before the port check: ${calls}`);
});

test("e2e-template holds a machine lock per part: the same part waits, another part and the same one on SQLite run, and a killed holder releases it", async (t) => {
  const aux = tempDir(t), prefix = templatePrefix(aux), lockDir = path.join(aux, "locks");
  const env = (only) => ({ ...process.env, PREFIX: prefix.file, ARONIA_E2E_TPL_LOCK_DIR: lockDir, ARONIA_E2E_TPL_ONLY: only, HOME: prefix.home });
  const waitFor = async (check, what) => {
    const until = Date.now() + 10000;
    while (!check()) {
      if (Date.now() > until) throw new Error(`timed out waiting for ${what}`);
      await new Promise((resolve) => setTimeout(resolve, 20));
    }
  };
  const holderStarted = path.join(aux, "holder-started"), holderRelease = path.join(aux, "holder-release");
  const waiterAcquired = path.join(aux, "waiter-acquired");
  const holder = spawn("bash", ["-c", 'source "$PREFIX"; touch "$HOLDER_STARTED"; while [[ ! -e "$HOLDER_RELEASE" ]]; do sleep 0.05; done'], {
    env: { ...env("razor"), HOLDER_STARTED: holderStarted, HOLDER_RELEASE: holderRelease }, stdio: "ignore",
  });
  t.after(() => holder.kill("SIGKILL"));
  await waitFor(() => fs.existsSync(holderStarted), "the razor holder to take its lock");
  const waiter = spawn("bash", ["-c", 'source "$PREFIX"; touch "$WAITER_ACQUIRED"'], {
    env: { ...env("razor"), WAITER_ACQUIRED: waiterAcquired }, stdio: ["ignore", "pipe", "ignore"],
  });
  let waiting = "";
  waiter.stdout.on("data", (data) => { waiting += data; });
  t.after(() => waiter.kill("SIGKILL"));
  await waitFor(() => waiting.includes("Waiting for another run of the razor part"), "the second razor run to wait");
  assert.equal(fs.existsSync(waiterAcquired), false, "a second run of the same part took the lock while the first held it");
  const other = spawnSync("bash", ["-c", 'source "$PREFIX"; echo other-ok'], {
    env: env("astro"), encoding: "utf8", timeout: 10000,
  });
  assert.equal(other.status, 0, other.stderr);
  assert.match(other.stdout, /other-ok/);
  const sqlite = spawnSync("bash", ["-c", 'source "$PREFIX"; echo sqlite-ok'], {
    env: { ...env("razor"), ARONIA_E2E_STORAGE: "sqlite" }, encoding: "utf8", timeout: 10000,
  });
  assert.equal(sqlite.status, 0, sqlite.stderr);
  assert.match(sqlite.stdout, /sqlite-ok/);
  holder.kill("SIGKILL");
  await waitFor(() => fs.existsSync(waiterAcquired), "the waiting run to take the lock after the holder was killed");
});

test("e2e-template's lock is released when a run ends, fails or is killed and leaves a child behind", async (t) => {
  const aux = tempDir(t), prefix = templatePrefix(aux), lockDir = path.join(aux, "locks");
  const env = (part, extra) => ({ ...process.env, PREFIX: prefix.file, ARONIA_E2E_TPL_LOCK_DIR: lockDir, ARONIA_E2E_TPL_ONLY: part, HOME: prefix.home, ...extra });
  const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
  const waitUntil = async (check, what) => {
    const until = Date.now() + 10000;
    while (!check()) {
      if (Date.now() > until) throw new Error(`timed out waiting for ${what}`);
      await sleep(20);
    }
  };
  const checkReleased = async (part, how) => {
    const childPidFile = path.join(aux, `child-${part}-${how}.pid`);
    const started = path.join(aux, `started-${part}-${how}`);
    const ending = how === "kill" ? "wait" : how === "fail" ? "exit 7" : "exit 0";
    const holder = spawn("bash", ["-c", `source "$PREFIX"; sleep 300 </dev/null >/dev/null 2>&1 & echo $! > "$CHILD_PID"; touch "$STARTED"; ${ending}`], {
      env: env(part, { CHILD_PID: childPidFile, STARTED: started }), stdio: "ignore",
    });
    const exited = new Promise((resolve) => holder.once("exit", resolve));
    t.after(() => holder.kill("SIGKILL"));
    await waitUntil(() => fs.existsSync(started) && fs.existsSync(childPidFile), `the ${how} holder of ${part} to start its child`);
    const leftover = Number(fs.readFileSync(childPidFile, "utf8").trim());
    t.after(() => { try { process.kill(leftover, "SIGKILL"); } catch { /* gone */ } });
    if (how === "kill") {
      holder.kill("SIGKILL");
    }
    await exited;
    assert.doesNotThrow(() => process.kill(leftover, 0), `the child of the ${how} ${part} run should still be alive`);
    const lockFile = path.join(lockDir, `${part}.lock`);
    const until = Date.now() + 5000;
    let free = false;
    while (Date.now() < until && !free) {
      free = spawnSync("flock", ["-n", lockFile, "true"]).status === 0;
      if (!free) await sleep(50);
    }
    assert.equal(free, true, `the lock of ${part} stayed held after the ${how} run, with its child ${leftover} left behind`);
  };
  await checkReleased("razor", "normal");
  await checkReleased("razor", "fail");
  await checkReleased("razor", "kill");
});

test("e2e-template's lock lasts until cleanup is done when the whole process group is stopped", async (t) => {
  const aux = tempDir(t), prefix = templatePrefix(aux), lockDir = path.join(aux, "locks");
  const waitUntil = async (check, what) => {
    const until = Date.now() + 15000;
    while (!check()) {
      if (Date.now() > until) throw new Error(`timed out waiting for ${what}`);
      await new Promise((resolve) => setTimeout(resolve, 20));
    }
  };
  await Promise.all(["SIGTERM", "SIGINT", "SIGHUP"].map(async (signal, i) => {
    const part = ["razor", "astro", "tanstack"][i], file = (name) => path.join(aux, `${name}-${part}`);
    const free = () => spawnSync("flock", ["-n", path.join(lockDir, `${part}.lock`), "true"]).status === 0;
    const run = spawn("bash", ["-c", `source "$PREFIX"
trap 'touch "$CLEANING"; while [[ ! -e "$FINISH" ]]; do sleep 0.05; done' EXIT
trap 'exit 1' HUP INT TERM
touch "$STARTED"; while :; do sleep 0.05; done`], {
      env: { ...process.env, PREFIX: prefix.file, ARONIA_E2E_TPL_LOCK_DIR: lockDir, ARONIA_E2E_TPL_ONLY: part, HOME: prefix.home,
        STARTED: file("started"), CLEANING: file("cleaning"), FINISH: file("finish") },
      stdio: "ignore", detached: true,
    });
    t.after(() => { try { process.kill(-run.pid, "SIGKILL"); } catch { /* gone */ } });
    await waitUntil(() => fs.existsSync(file("started")), `the ${part} run to start`);
    process.kill(-run.pid, signal);
    await waitUntil(() => fs.existsSync(file("cleaning")), `the ${part} run to clean up after ${signal}`);
    await new Promise((resolve) => setTimeout(resolve, 300));
    assert.equal(free(), false, `the lock of ${part} was free before cleanup was done after ${signal}`);
    fs.writeFileSync(file("finish"), "");
    await waitUntil(free, `the lock of ${part} after ${signal}`);
  }));
});

test("e2e-template: a whole run on SQLite waits for a whole run on Postgres, which has the same ports", async (t) => {
  const aux = tempDir(t), prefix = templatePrefix(aux), lockDir = path.join(aux, "locks");
  const lock = path.join(lockDir, "tanstack.lock");
  fs.mkdirSync(lockDir, { recursive: true });
  const held = spawnSync("flock", [lock, "bash", "-c", 'timeout 3 bash -c \'source "$PREFIX"\'; echo "status $?"'], {
    env: { ...process.env, PREFIX: prefix.file, ARONIA_E2E_TPL_LOCK_DIR: lockDir, ARONIA_E2E_TPL_ONLY: "", ARONIA_E2E_STORAGE: "sqlite", HOME: prefix.home },
    encoding: "utf8", timeout: 20000,
  });
  assert.match(held.stdout, /Waiting for another run of the tanstack part/);
  assert.match(held.stdout, /status 124/);
});

test("other E2E scripts refuse a busy port before setting their cleanup trap", async (t) => {
  const cases = [
    { script: "scripts/e2e-aot.sh", variable: "ARONIA_E2E_AOT_CMS_PORT" },
    { script: "scripts/e2e-efcore.sh", variable: "ARONIA_E2E_EF_CMS_PORT" },
    { script: "scripts/e2e-razor.sh", variable: "ARONIA_E2E_RAZOR_PORT" },
    { script: "scripts/e2e-sqlite.sh", variable: "ARONIA_E2E_SQLITE_CMS_PORT" },
    { script: "scripts/e2e-testing.sh", variable: "ARONIA_E2E_TESTING_CMS_PORT" },
  ];
  for (const { script, variable } of cases) {
    const aux = tempDir(t), { bin, log } = fakePodman(aux, "exit 0");
    const stop = { stopped: false, onStop: () => () => {} };
    const portEnvs = [...new Set(STEPS.filter((s) => s.script === script).flatMap((s) => (s.ports || []).map((p) => p.env)))];
    const server = net.createServer();
    await new Promise((resolve, reject) => { server.once("error", reject); server.listen({ port: 0, host: "127.0.0.1", exclusive: true }, resolve); });
    const port = server.address().port;
    let reserved = null, r;
    try {
      reserved = await reservePorts(path.join(aux, "shared"), portEnvs.map((env) => ({ env })), stop);
      r = spawnSync("bash", [path.join(repoRoot, script)], {
        cwd: repoRoot, encoding: "utf8", timeout: 15000,
        env: {
          ...process.env, PATH: `${bin}:${process.env.PATH}`, PODMAN_LOG: log, ...reserved.env, [variable]: String(port),
          ARONIA_E2E_SQLITE_MOVE: "1", HOME: path.join(aux, "home"),
        },
      });
    } finally {
      reserved?.release();
      await new Promise((resolve) => server.close(resolve));
    }
    assert.notEqual(r.status, 0, `${script}: ${r.stdout}`);
    assert.ok(r.stderr.includes(`port ${port} is in use`), `${script}: ${r.stderr}`);
    const calls = fs.existsSync(log) ? fs.readFileSync(log, "utf8") : "";
    assert.equal(calls, "", `${script} ran cleanup or another container command before its port check: ${calls}`);
  }
});

test("e2e-template cleanup removes only AppHost containers on its volume and marks a failed aspire start as owned", (t) => {
  const aux = tempDir(t), { bin, fake, log } = fakePodman(aux, `if [[ "$1" == ps ]]; then
  if [[ "$*" == *"--filter volume=$OWNED_VOLUME"* ]]; then
    n="$(cat "$COUNT_FILE" 2>/dev/null || echo 0)"
    echo $((n + 1)) > "$COUNT_FILE"
    if (( n >= 1 )); then echo "$OWNED_CONTAINER"; fi
  else
    echo cms-postgres-developer
  fi
  exit 0
fi
exit 0`);
  const prefix = templatePrefix(aux);
  const count = path.join(aux, "count.txt"), podmanLog = path.join(aux, "podman.log");
  const env = { ...process.env, PATH: `${bin}:${process.env.PATH}`, PODMAN_LOG: log, COUNT_FILE: count,
    OWNED_VOLUME: "our-volume", OWNED_CONTAINER: "cms-postgres-own", HOME: prefix.home, ARONIA_E2E_TPL_LOCK_DIR: path.join(aux, "locks") };
  const cleanupScript = `set -euo pipefail
source "$PREFIX"
CONTAINER_CLI="$FAKE"
APPHOST_STARTED=1
APPHOST_VOLUME=our-volume
true
cleanup
`;
  const r1 = spawnSync("bash", ["-c", cleanupScript], { env: { ...env, PREFIX: prefix.file, FAKE: fake }, encoding: "utf8", timeout: 10000 });
  assert.equal(r1.status, 0, r1.stderr);
  const calls1 = fs.readFileSync(podmanLog, "utf8");
  assert.match(calls1, /ps -a --filter volume=our-volume --format \{\{\.Names\}\}/);
  assert.match(calls1, /rm -f cms-postgres-own\n/);
  assert.ok(!calls1.includes("cms-postgres-developer"), `cleanup touched a developer's container: ${calls1}`);
  // A failed `aspire run --detach` still owns the container it may have started.
  const aspire = path.join(aux, "aspire");
  fs.writeFileSync(aspire, `#!/usr/bin/env bash\nprintf '%s\\n' "$*" >> "$ASPIRE_LOG"\nexit 1\n`);
  fs.chmodSync(aspire, 0o755);
  fs.writeFileSync(count, "0");
  fs.writeFileSync(podmanLog, "");
  env.PODMAN_LOG = podmanLog; env.OWNED_VOLUME = "test-volume"; env.OWNED_CONTAINER = "cms-postgres-failed";
  const failedStart = `set -euo pipefail
source "$PREFIX"
CONTAINER_CLI="$FAKE"
ASPIRE="$FAKE_ASPIRE"
APPHOST_PROJECT="$ROOT/project"
APPHOST_NAME=Example.AppHost
APPHOST_VOLUME=test-volume
mkdir -p "$WORK" "$APPHOST_PROJECT"
trap cleanup EXIT INT TERM
start_apphost
`;
  const r2 = spawnSync("bash", ["-c", failedStart], { env: { ...env, PREFIX: prefix.file, FAKE: fake, FAKE_ASPIRE: aspire,
    ASPIRE_LOG: path.join(aux, "aspire.log") }, encoding: "utf8", timeout: 10000 });
  assert.notEqual(r2.status, 0, r2.stdout);
  assert.match(r2.stderr, /aspire run failed \(Example\.AppHost\)/);
  const calls2 = fs.readFileSync(podmanLog, "utf8");
  assert.match(calls2, /ps -a --filter volume=test-volume/);
  assert.match(calls2, /rm -f cms-postgres-failed/);
});

test("e2e-template's stop helpers fail after killing a server that ignores SIGTERM, and cleanup still runs; free_after polls", (t) => {
  const aux = tempDir(t), { bin, fake, log } = fakePodman(aux, "exit 0");
  const prefix = templatePrefix(aux), podmanLog = path.join(aux, "podman.log");
  const env = { ...process.env, PATH: `${bin}:${process.env.PATH}`, PODMAN_LOG: log, HOME: prefix.home, ARONIA_E2E_TPL_LOCK_DIR: path.join(aux, "locks") };
  const spawnStubborn = (script) => {
    const pidFile = path.join(aux, `pid-${Math.random().toString(16).slice(2)}`), mark = path.join(aux, `mark-${Math.random().toString(16).slice(2)}`);
    const full = `set -euo pipefail
source "$PREFIX"
CONTAINER_CLI="$FAKE"
${script}`;
    const r = spawnSync("bash", ["-c", full], { env: { ...env, PREFIX: prefix.file, FAKE: fake, PID_FILE: pidFile, MARK: mark },
      encoding: "utf8", timeout: 10000 });
    const pid = readPid(pidFile);
    t.after(() => killIfPositive(pid, "SIGKILL"));
    return { ...r, pid, marked: fs.existsSync(mark) };
  };
  const startStubborn = `bash -c 'trap "" TERM; echo $$ > "$PID_FILE"; while :; do sleep 0.1; done' &
PID=$!
while [[ ! -s "$PID_FILE" ]]; do :; done
seq() { echo 1; }
sleep() { :; }
trap 'touch "$MARK"' EXIT
`;
  const stop = spawnStubborn(`${startStubborn}stop_pid "the test server" "$PID"
`);
  assert.notEqual(stop.status, 0, stop.stdout);
  assert.match(stop.stderr, /the test server didn't stop \(pid [1-9][0-9]*\)/);
  assert.equal(stop.marked, true, "the exit trap did not run after stop_pid failed");
  assert.equal(stop.pid === null ? true : killIfPositive(stop.pid, 0), false, "stop_pid left its stubborn server");
  const apphost = spawnStubborn(`${startStubborn}ASPIRE=""
APPHOST_PID="$PID"
stop_apphost_and_wait "the test AppHost"
`);
  assert.notEqual(apphost.status, 0, apphost.stdout);
  assert.match(apphost.stderr, /the test AppHost didn't stop/);
  assert.equal(apphost.marked, true, "the exit trap did not run after stop_apphost_and_wait failed");
  assert.equal(apphost.pid === null ? true : killIfPositive(apphost.pid, 0), false, "stop_apphost_and_wait left its stubborn AppHost");

  const pollScript = `set -euo pipefail
source "$PREFIX"
calls=0
listens() { calls=$((calls + 1)); [[ $calls -lt 3 ]]; }
sleep() { :; }
free_after "the polled server" 12345
echo "$calls" > "$COUNT_FILE"
`;
  const poll = spawnSync("bash", ["-c", pollScript], { env: { ...env, PREFIX: prefix.file, COUNT_FILE: path.join(aux, "calls.txt") },
    encoding: "utf8", timeout: 10000 });
  assert.equal(poll.status, 0, poll.stderr);
  assert.ok(Number(fs.readFileSync(path.join(aux, "calls.txt"), "utf8")) >= 3, "free_after checked the port only once");
  const busy = spawnSync("bash", ["-c", `set -euo pipefail
source "$PREFIX"
listens() { return 0; }
seq() { echo 1; }
sleep() { :; }
free_after "the busy server" 12345
`],
    { env: { ...env, PREFIX: prefix.file }, encoding: "utf8", timeout: 10000 });
  assert.notEqual(busy.status, 0);
  assert.match(busy.stderr, /the busy server still listens on port 12345 after it stopped/);
});

test("the shared shell build helper retries only the runtime's own crash, and every script that builds uses it", async (t) => {
  const aux = tempDir(t), helper = path.join(repoRoot, "scripts/build-retry.sh");
  const fake = path.join(aux, "fake-build.mjs"), count = path.join(aux, "count.txt");
  fs.writeFileSync(fake, `import fs from "node:fs";
const [file, mode] = process.argv.slice(2);
const n = fs.existsSync(file) ? Number(fs.readFileSync(file, "utf8")) : 0;
fs.writeFileSync(file, String(n + 1));
if (mode === "always" || (mode === "once" && n === 0)) { console.error("Fatal error. Internal CLR error. (0x80131506)"); process.exit(134); }
if (mode === "message-only") { console.error("Fatal error. Internal CLR error. (0x80131506)"); process.exit(1); }
if (mode === "real-fail") { console.error("ordinary build failure"); process.exit(1); }
console.log("build ok"); process.exit(0);
`);
  const run = (mode) => {
    const log = path.join(aux, `${mode}.log`);
    fs.writeFileSync(count, "0");
    const r = spawnSync("bash", ["-c", 'set -euo pipefail; source "$1"; build_retry "$2" "$3" node "$4" "$5" "$6"',
      "bash", helper, aux, log, fake, count, mode], { encoding: "utf8", timeout: 5000 });
    return { ...r, calls: Number(fs.readFileSync(count, "utf8")), log: fs.readFileSync(log, "utf8") };
  };
  const once = run("once");
  assert.equal(once.status, 0, once.stderr);
  assert.equal(once.calls, 2);
  assert.match(once.stderr, /internal CLR error/i);
  const always = run("always");
  assert.equal(always.status, 134);
  assert.equal(always.calls, 4, "initial attempt plus at most 3 retries");
  assert.match(always.log, /Internal CLR error/);
  const real = run("real-fail");
  assert.equal(real.status, 1);
  assert.equal(real.calls, 1, "a real failure is not retried");
  assert.match(real.log, /ordinary build failure/);
  const messageOnly = run("message-only");
  assert.equal(messageOnly.status, 1);
  assert.equal(messageOnly.calls, 1, "a non-crash exit is not retried for the message");
  const e2e = fs.readdirSync(path.join(repoRoot, "scripts")).filter((n) => /^e2e-.*\.sh$/.test(n));
  assert.ok(e2e.length >= 10);
  for (const name of e2e) {
    const text = fs.readFileSync(path.join(repoRoot, "scripts", name), "utf8");
    assert.match(text, /source "\$ROOT\/scripts\/build-retry\.sh"/, `${name} doesn't source the build helper`);
    assert.ok(!text.includes('grep -q "Internal CLR error"'), `${name} still has its own retry loop`);
  }
  for (const file of fs.globSync("scripts/**/*.sh", { cwd: repoRoot })) {
    const text = fs.readFileSync(path.join(repoRoot, file), "utf8");
    if (!/^\s*dotnet (build|publish|pack)\b/m.test(text)) continue;
    assert.match(text, /source "\$ROOT\/scripts\/build-retry\.sh"/, `${file} builds without the shared helper`);
  }
});

test("perf.sh starts in the benchy layout release.sh copies, with build-retry.sh beside scripts/perf", (t) => {
  const aux = tempDir(t), run = path.join(aux, "run"), bin = path.join(aux, "bin"), log = path.join(aux, "podman.log");
  fs.mkdirSync(path.join(run, "scripts"), { recursive: true });
  fs.mkdirSync(bin);
  // What release.sh rsyncs to benchy.
  fs.cpSync(path.join(repoRoot, "scripts/perf"), path.join(run, "scripts/perf"), { recursive: true });
  fs.copyFileSync(path.join(repoRoot, "scripts/build-retry.sh"), path.join(run, "scripts/build-retry.sh"));
  const marker = path.join(aux, "args.txt");
  fs.writeFileSync(path.join(run, "scripts/perf/perf.mjs"),
    `import fs from "node:fs"; fs.writeFileSync(${JSON.stringify(marker)}, process.argv.slice(2).join(" "));\n`);
  for (const d of ["probe", "cli", "host", "bootstrap"]) fs.mkdirSync(path.join(run, "artifacts/perf", d), { recursive: true });
  fs.writeFileSync(path.join(bin, "podman"), `#!/usr/bin/env bash\nprintf '%s\\n' "$*" >> "$PODMAN_LOG"\n`);
  fs.chmodSync(path.join(bin, "podman"), 0o755);
  const env = { ...process.env, PATH: `${bin}:${process.env.PATH}`, PODMAN_LOG: log, PERF_SKIP_BUILD: "1", PERF_KEEP: "1" };
  const perf = path.join(run, "scripts/perf/perf.sh");
  const ok = spawnSync("bash", [perf, "run", "small", "--rounds", "1"], { cwd: run, env, encoding: "utf8", timeout: 10000 });
  assert.equal(ok.status, 0, ok.stderr);
  assert.equal(fs.readFileSync(marker, "utf8"), "small --rounds 1");
  // PERF_SKIP_BUILD=1 still starts where benchy has no helper; a build without it says what is missing.
  fs.rmSync(path.join(run, "scripts/build-retry.sh"));
  fs.rmSync(marker);
  const skip = spawnSync("bash", [perf, "run", "small"], { cwd: run, env, encoding: "utf8", timeout: 10000 });
  assert.equal(skip.status, 0, skip.stderr);
  assert.equal(fs.readFileSync(marker, "utf8"), "small");
  const build = spawnSync("bash", [perf, "run", "small"], { cwd: run, env: { ...env, PERF_SKIP_BUILD: "0" }, encoding: "utf8", timeout: 10000 });
  assert.equal(build.status, 2);
  assert.match(build.stderr, /needs .*build-retry\.sh/);
  const release = fs.readFileSync(path.join(repoRoot, "scripts/perf/release.sh"), "utf8");
  assert.match(release, /rsync -a "\$ROOT\/scripts\/build-retry\.sh"/);
});

test("CLR retries look only at that attempt, require the crash itself, stop after 3 retries and note them", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared"), count = path.join(aux, "count.txt");
  const script = path.join(aux, "clr.mjs");
  fs.writeFileSync(script, `import fs from "node:fs"; const f = process.argv[2]; const mode = process.argv[3]; const n = fs.existsSync(f) ? Number(fs.readFileSync(f, "utf8")) : 0; fs.writeFileSync(f, String(n + 1));
if (mode === "once" && n === 0) { console.error("Fatal error. Internal CLR error. (0x80131506)"); process.exit(134); }
if (mode === "always") { console.error("Fatal error. Internal CLR error. (0x80131506)"); process.exit(134); }
if (mode === "then-fail" && n === 0) { console.error("Fatal error. Internal CLR error. (0x80131506)"); process.exit(134); }
if (mode === "then-fail") { console.error("ordinary build failure"); process.exit(1); }
if (mode === "other-crash") { if (n === 0) console.error("Fatal error. Internal CLR error. (0x80131506)"); else console.error("Segmentation fault"); process.exit(134); }
if (mode === "message-only" && n === 0) { console.error("Fatal error. Internal CLR error. (0x80131506)"); process.exit(1); }
if (mode === "message-only") { console.error("ordinary build failure"); process.exit(1); }
process.exit(0);\n`);
  const run = async (mode) => {
    fs.writeFileSync(count, "0");
    const r = await runFake(repo, [step(`build-${mode}`, `node '${script}' '${count}' ${mode}`, { retryClr: true })], { t, aux, shared });
    return { ...r, calls: Number(fs.readFileSync(count, "utf8")) };
  };
  const once = await run("once");
  assert.equal(once.result.exitCode, 0, once.out);
  assert.equal(once.result.rows[0].result, "passed");
  assert.equal(once.result.rows[0].retries, 1);
  assert.equal(once.calls, 2);
  assert.match(once.out, /retried 1 time\(s\) after Internal CLR error/);
  assert.match(fs.readFileSync(once.result.summaryJsonPath, "utf8"), /"retries": 1/);
  const always = await run("always");
  assert.equal(always.result.exitCode, 1);
  assert.equal(always.result.rows[0].retries, 3);
  assert.equal(always.calls, 4, "initial attempt plus at most 3 retries");
  assert.match(always.out, /retried 3 time\(s\)/);
  const thenFail = await run("then-fail");
  assert.equal(thenFail.result.exitCode, 1);
  assert.equal(thenFail.calls, 2, "an ordinary failure after a crash is not retried");
  assert.equal(thenFail.result.rows[0].retries, 1);
  const otherCrash = await run("other-crash");
  assert.equal(otherCrash.result.exitCode, 1);
  assert.equal(otherCrash.calls, 2, "a crash of another kind is not retried for an earlier attempt's message");
  const messageOnly = await run("message-only");
  assert.equal(messageOnly.result.exitCode, 1);
  assert.equal(messageOnly.calls, 1, "a non-crash exit is not retried even if the message appears");
  const noRetry = await runFake(repo, [step("plain-build", `node '${script}' '${count}' always`)], { t, aux, shared });
  assert.equal(noRetry.result.exitCode, 1);
});

test("--no-renames: a renamed source file still selects its old path's steps", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t);
  fs.mkdirSync(path.join(repo, "src/Aronia.Admin"), { recursive: true });
  fs.writeFileSync(path.join(repo, "src/Aronia.Admin/Admin.cs"), "class A {}\n");
  execFileSync("git", ["add", "src/Aronia.Admin/Admin.cs"], { cwd: repo });
  execFileSync("git", ["-c", "commit.gpgsign=false", "commit", "-q", "-m", "admin"], { cwd: repo });
  fs.mkdirSync(path.join(repo, "docs"), { recursive: true });
  execFileSync("git", ["mv", "src/Aronia.Admin/Admin.cs", "docs/guide.md"], { cwd: repo });
  execFileSync("git", ["-c", "commit.gpgsign=false", "commit", "-q", "-m", "rename"], { cwd: repo });
  const out = capture(), err = capture();
  const plan = await runCli(["--plan", "--full", "--base", "HEAD~1"], {
    root: repo, env: {}, stdout: out.stream, stderr: err.stream, versions, sharedDir: path.join(aux, "shared"),
  });
  assert.equal(plan.exitCode, 0, err.text);
  assert.match(out.text, /e2e-admin-story: selected/);
  assert.match(out.text, /e2e-sqlite: left out/);
});

test("a killed gate's slot stays held until its step has stopped", async (t) => {
  const repoA = makeRepo(t, "slot-a"), repoB = makeRepo(t, "slot-b"), aux = tempDir(t), shared = path.join(aux, "shared");
  const started = path.join(aux, "started"), cleaned = path.join(aux, "cleaned"), saw = path.join(aux, "saw");
  const trap = path.join(aux, "trap.mjs"), probe = path.join(aux, "probe.mjs");
  fs.writeFileSync(trap, `import fs from "node:fs";
process.on("SIGTERM", () => setTimeout(() => { fs.writeFileSync(${JSON.stringify(cleaned)}, "1"); process.exit(0); }, 900));
fs.writeFileSync(${JSON.stringify(started)}, "1");
setInterval(() => {}, 1000);
`);
  fs.writeFileSync(probe, `import fs from "node:fs";
fs.writeFileSync(${JSON.stringify(saw)}, fs.existsSync(${JSON.stringify(cleaned)}) ? "1" : "0");
`);
  const gate1 = spawnGateChild({
    root: repoA, sharedDir: shared, logsDir: path.join(aux, "logs-1"), minMemoryBytes: 0, slots: 1, versions,
    stopGraceMs: 5000, fresh: true, handleSignals: false, selected: selectedOf([step("long-step", `node '${trap}'`)]),
  }, aux);
  await waitFile(started);
  gate1.child.kill("SIGKILL");
  const killed = await gate1.done;
  assert.equal(killed.signal, "SIGKILL");
  const gate2 = spawnGateChild({
    root: repoB, sharedDir: shared, logsDir: path.join(aux, "logs-2"), minMemoryBytes: 0, slots: 1, versions,
    stopGraceMs: 5000, fresh: true, handleSignals: false, selected: selectedOf([step("quick-step", `node '${probe}'`)]),
  }, aux);
  const done2 = await gate2.done;
  assert.equal(done2.code, 0, done2.err);
  assert.equal(fs.readFileSync(saw, "utf8"), "1", "the next gate took the slot before the killed gate's step had stopped");
  assert.ok(fs.existsSync(cleaned), "the stopped step's cleanup didn't finish");
});

test("a killed gate keeps its inherited full-gate lock until the step has stopped", async (t) => {
  const aux = tempDir(t), shared = path.join(aux, "shared");
  const repoA = makeRepo(t, "full-a"), repoB = makeRepo(t, "full-b");
  const started = path.join(aux, "started"), cleaned = path.join(aux, "cleaned");
  const trap = path.join(aux, "trap.mjs");
  fs.writeFileSync(trap, `import fs from "node:fs";
process.on("SIGTERM", () => setTimeout(() => { fs.writeFileSync(${JSON.stringify(cleaned)}, "1"); process.exit(0); }, 900));
fs.writeFileSync(${JSON.stringify(started)}, "1");
setInterval(() => {}, 1000);
`);
  const makeStop = () => { const fns = new Set(); return { stopped: false, onStop(f) { fns.add(f); return () => fns.delete(f); }, stop() { this.stopped = true; for (const f of [...fns]) f(); } }; };
  const full = await fullGateLock(shared, repoA, "gate/a", makeStop(), () => {});
  assert.ok(Number.isInteger(full.fd), "the full-gate lock names its descriptor");
  const gate = spawnGateChild({
    root: repoA, sharedDir: shared, logsDir: path.join(aux, "logs"), minMemoryBytes: 0, slots: 1, versions,
    stopGraceMs: 5000, fresh: true, handleSignals: false, selected: selectedOf([step("long-step", `node '${trap}'`)]),
  }, aux, 15000, [full.fd]);
  await waitFile(started);
  full.release();
  gate.child.kill("SIGKILL");
  const killed = await gate.done;
  assert.equal(killed.signal, "SIGKILL");
  const second = await fullGateLock(shared, repoB, "gate/b", makeStop(), () => {});
  assert.ok(second, "the next full gate acquires the lock once the step has stopped");
  assert.ok(fs.existsSync(cleaned), "the next full gate took the lock before the killed gate's step had stopped");
  second.release();
});

test("SIGKILL or SIGHUP of the gate stops its step group and blocks the next gate in that worktree until gone", async (t) => {
  for (const signal of ["SIGKILL", "SIGHUP"]) {
    const repo = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared");
    const script = path.join(aux, `long-${signal}.mjs`), pidFile = path.join(aux, `pid-${signal}`), started = path.join(aux, `started-${signal}`);
    fs.writeFileSync(script, `import fs from "node:fs";
process.on("SIGTERM", () => {});
fs.writeFileSync(${JSON.stringify(pidFile)}, String(process.pid)); fs.writeFileSync(${JSON.stringify(started)}, "1"); setInterval(() => {}, 1000);\n`);
    const gate1 = spawnGateChild({
      root: repo, sharedDir: shared, logsDir: path.join(aux, `logs-${signal}-1`), minMemoryBytes: 0, slots: 1, versions,
      stopGraceMs: 350, fresh: true, handleSignals: false,
      selected: selectedOf([step("long-step", `node '${script}'`)]),
    }, aux);
    await waitFile(started);
    const pid = await waitPidFile(pidFile);
    const at = Date.now();
    gate1.child.kill(signal);
    const killed = await gate1.done;
    if (signal === "SIGKILL") assert.equal(killed.signal, "SIGKILL"); else assert.notEqual(killed.code, 0);
    const gate2 = spawnGateChild({
      root: repo, sharedDir: shared, logsDir: path.join(aux, `logs-${signal}-2`), minMemoryBytes: 0, slots: 1, versions,
      stopGraceMs: 350, fresh: true, handleSignals: false,
      selected: selectedOf([step("quick-step", "true")]),
    }, aux);
    const done2 = await gate2.done;
    assert.equal(done2.code, 0, done2.err);
    assert.ok(Date.now() - at >= 250, `${signal}: second gate started before the previous steps were killed`);
    if (signal === "SIGKILL") assert.match(done2.out, /Waiting for steps from a previous gate in this worktree/);
    assert.equal(killIfPositive(pid, 0), false, `${signal}: step process survived`);
  }
});

test("passes are recorded as each step finishes, survive interruption, and are removed if a later check sees a change", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared");
  const tree = git(repo, ["rev-parse", "HEAD^{tree}"]).trim();
  const passStep = step("early-pass", "true");
  const long = path.join(aux, "long.mjs"), started = path.join(aux, "long.started"), pidFile = path.join(aux, "long.pid");
  fs.writeFileSync(long, `import fs from "node:fs"; fs.writeFileSync(${JSON.stringify(pidFile)}, String(process.pid)); fs.writeFileSync(${JSON.stringify(started)}, "1"); setTimeout(() => {}, 30000);\n`);
  const gate = spawnGateChild({
    root: repo, sharedDir: shared, logsDir: path.join(aux, "logs-int"), minMemoryBytes: 0, slots: 1, versions,
    fresh: true, handleSignals: false, selected: selectedOf([passStep, step("long-step", `node '${long}'`)]),
  }, aux);
  await waitFile(started);
  const early = readLastResult(shared, tree, "early-pass");
  assert.ok(early && early.status === "passed" && early.when, "pass must be recorded before the gate ends");
  gate.child.kill("SIGKILL");
  await gate.done;
  assert.ok(readLastResult(shared, tree, "early-pass"), "interrupted run keeps its completed pass");
  const longPid = await waitPidFile(pidFile);
  const endWait = Date.now() + 3000;
  while (Date.now() < endWait && killIfPositive(longPid, 0)) await new Promise((r) => setTimeout(r, 20));
  assert.equal(killIfPositive(longPid, 0), false, "supervisor kills the step after gate SIGKILL");

  const repo2 = makeRepo(t), aux2 = tempDir(t), shared2 = path.join(aux2, "shared");
  const tree2 = git(repo2, ["rev-parse", "HEAD^{tree}"]).trim();
  const file = resultFile(shared2, tree2, "early-pass");
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, "{\"previous\":true}\n");
  const r = await runFake(repo2, [passStep, step("mutates", "printf 'x\\n' >> tracked.txt", { deps: ["early-pass"] })], { t, aux: aux2, shared: shared2 });
  assert.equal(r.result.exitCode, 1);
  assert.ok(r.result.worktreeChanged);
  assert.equal(fs.existsSync(file), false, "a later change removes what this run recorded and brings nothing older back");

  git(repo2, ["checkout", "--", "tracked.txt"]);
  // A change that is undone still ends what the run keeps.
  const undone = await runFake(repo2, [passStep, step("dirty", "printf 'x\\n' >> tracked.txt", { deps: ["early-pass"] }),
    step("undo", "git checkout -- tracked.txt", { deps: ["dirty"] }), step("late-pass", "true", { deps: ["undo"] }),
    step("witness", `test ! -e '${resultFile(shared2, tree2, "late-pass")}'`, { deps: ["late-pass"] })], { t, aux: aux2, shared: shared2 });
  assert.equal(undone.result.exitCode, 1);
  assert.equal(undone.result.rows.find((r) => r.name === "witness").result, "passed", "nothing is kept meanwhile either");
  for (const name of ["early-pass", "undo", "late-pass"]) assert.equal(fs.existsSync(resultFile(shared2, tree2, name)), false, name);

  // What another gate recorded meanwhile for the same tree stays.
  const other = await runFake(repo2, [passStep, step("mutates", `printf other > '${file}'; printf 'x\\n' >> tracked.txt`, { deps: ["early-pass"] })],
    { t, aux: aux2, shared: shared2 });
  assert.equal(other.result.exitCode, 1);
  assert.equal(fs.readFileSync(file, "utf8"), "other", "another gate's result is not this run's to remove");
});

test("partial runs name their scope and --only cannot be combined with --all", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared");
  const s = step("only-step", "true");
  const changed = await runFake(repo, [s], {
    t, aux, shared, mode: "changed", excluded: ["e2e-aot", "e2e-template", "timing-npm", "stress-load"].map((name) => ({ name, reason: "left" })),
  });
  assert.equal(changed.result.exitCode, 0);
  assert.match(changed.out, /PASSED \(left to nightly: e2e-aot, e2e-template; left to a release: timing-npm; left to a run by hand: stress-load\)\s*$/);
  assert.match(changed.out, /Left out: e2e-aot, e2e-template, timing-npm, stress-load/);
  const summary = JSON.parse(fs.readFileSync(changed.result.summaryJsonPath, "utf8"));
  assert.deepEqual(summary.leftOut, ["e2e-aot", "e2e-template", "timing-npm", "stress-load"]);
  assert.match(fs.readFileSync(changed.result.summaryMdPath, "utf8"), /left out: e2e-aot, e2e-template/);
  const only = await runFake(repo, [s], { t, aux, shared, mode: "only", excluded: [{ name: "other-step", reason: "not selected by --only" }] });
  assert.match(only.out, /PASSED \(only: only-step\)\s*$/);
  const part = await runFake(repo, [s], { t, aux, shared, mode: "only", nightly: true });
  assert.match(part.out, /PASSED \(nightly, only: only-step\)\s*$/);
  const full = await runFake(repo, [s], { t, aux, shared, mode: "all", excluded: [] });
  assert.match(full.out, /^PASSED\s*$/m);
  for (const args of [["--all", "--only", "gate-tests"], ["--all", "--nightly"]]) {
    const err = capture();
    const r = await runCli(args, { root: repo, env: {}, stdout: capture().stream, stderr: err.stream, versions });
    assert.equal(r.exitCode, 2);
    assert.match(err.text, /cannot be combined/);
  }
});

// The scheduling of E2E steps. A step "beside" another is proven by a barrier (each waits for the other to have started),
// one "alone" by counting overlaps in what ran.
const barrier = (aux, me, other) => `touch '${path.join(aux, me)}'; for i in $(seq 1 1500); do [ -e '${path.join(aux, other)}' ] && exit 0; sleep 0.01; done; exit 1`;
const fakeE2e = (name, command, extra = {}) => step(name, command, { kind: "e2e", runs: [], ...extra });
function recorder(t, aux) {
  const events = path.join(aux, "events.jsonl"), agent = path.join(aux, "agent.mjs");
  fs.writeFileSync(agent, `import fs from "node:fs";
const note = (event) => fs.appendFileSync(${JSON.stringify(events)}, JSON.stringify({ gate: process.argv[2], event, t: Date.now() }) + "\\n");
note("start"); setTimeout(() => note("end"), Number(process.argv[3]));
`);
  const read = () => parseIntervals(fs.readFileSync(events, "utf8"));
  return {
    run: (name, ms = 150) => `node '${agent}' ${name} ${ms}`,
    order: () => read().sort((a, b) => a.start - b.start).map((i) => i.gate),
    overlap: (...names) => maxOverlap(read().filter((i) => !names.length || names.includes(i.gate))),
    of: (name) => read().find((i) => i.gate === name),
  };
}
const overlaps = (a, b) => a.start < b.end && b.start < a.end;

test("E2E steps run beside the suites, in a queue of their own", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t);
  // With one plain slot, held by a suite, an E2E step still runs; neither ends until both have started.
  const r = await runFake(repo, [step("suite", barrier(aux, "suite", "e2e")), fakeE2e("e2e-a", barrier(aux, "e2e", "suite"))], { t, aux, slots: 1, e2eSlots: 1 });
  assert.equal(r.result.exitCode, 0, r.out);
});

test("no more E2E steps run at once than their queue has, over every worktree; longest start first", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), rec = recorder(t, aux);
  // Long enough to overlap on a busy machine, where a step's process may start much later than its neighbour's.
  const rows = ["a", "b", "c", "d"].map((n) => fakeE2e(n, rec.run(n, 1000)));
  assert.equal((await runFake(repo, rows, { t, aux, slots: 4, e2eSlots: 2 })).result.exitCode, 0);
  assert.equal(rec.overlap(), 2);

  // Longest first, a step counting what waits for it: pack (10 s) before long (300 s) because its part takes 400 s.
  const aux2 = tempDir(t), rec2 = recorder(t, aux2);
  const ordered = [
    fakeE2e("short", rec2.run("short", 30), { seconds: 20 }), fakeE2e("long", rec2.run("long", 30), { seconds: 300 }),
    fakeE2e("part", rec2.run("part", 30), { seconds: 400, deps: ["pack"] }), fakeE2e("pack", rec2.run("pack", 30), { seconds: 10 }),
  ];
  assert.equal((await runFake(repo, ordered, { t, aux: aux2, e2eSlots: 1 })).result.exitCode, 0);
  assert.deepEqual(rec2.order(), ["pack", "part", "long", "short"]);

  // Two worktrees of one clone share the queue.
  const aux3 = tempDir(t), rec3 = recorder(t, aux3), shared = path.join(aux3, "shared"), repoB = makeRepo(t);
  const run = (root, name) => runFake(root, [fakeE2e(name, rec3.run(name, 300))], { t, aux: aux3, sharedDir: shared, e2eSlots: 1 });
  const both = await Promise.all([run(repo, "A"), run(repoB, "B")]);
  assert.deepEqual(both.map((x) => x.result.exitCode), [0, 0]);
  assert.equal(rec3.overlap(), 1);
});

test("plain steps start longest first too, by a table that names real steps", async (t) => {
  const plain = STEPS.filter((s) => s.kind !== "e2e");
  for (const [name, seconds] of Object.entries(PLAIN_SECONDS)) assert.equal(plain.find((s) => s.name === name)?.seconds, seconds, name);
  const repo = makeRepo(t), aux = tempDir(t), rec = recorder(t, aux);
  const rows = [step("short", rec.run("short", 30)), step("long", rec.run("long", 30), { seconds: 300 }), step("middle", rec.run("middle", 30), { seconds: 40 })];
  assert.equal((await runFake(repo, rows, { t, aux, slots: 1 })).result.exitCode, 0);
  assert.deepEqual(rec.order(), ["long", "middle", "short"]);
});

test("a timing step runs beside nothing, E2E steps included, and after them", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), rec = recorder(t, aux);
  const rows = [step("timing", rec.run("timing"), { exclusive: true, timing: true }), fakeE2e("e2e-a", rec.run("e2e-a", 300)), step("suite", rec.run("suite"))];
  assert.equal((await runFake(repo, rows, { t, aux, slots: 3, e2eSlots: 2 })).result.exitCode, 0);
  assert.ok(overlaps(rec.of("e2e-a"), rec.of("suite")));
  assert.ok(!overlaps(rec.of("timing"), rec.of("e2e-a")) && !overlaps(rec.of("timing"), rec.of("suite")));
  assert.equal(rec.order()[2], "timing");
});

test("an E2E script that doesn't read ARONIA_E2E_PREBUILT, or runs one that doesn't, runs alone", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t), rec = recorder(t, aux);
  fs.mkdirSync(path.join(repo, "scripts"));
  const scripts = { "aware.sh": 'source "$ROOT/scripts/prebuilt.sh"\n', "asks.sh": '[[ "${ARONIA_E2E_PREBUILT:-}" == 1 ]] || dotnet build\n',
    "old.sh": "# Says ARONIA_E2E_PREBUILT in a comment only.\ndotnet build\n" };
  for (const [name, text] of Object.entries(scripts)) fs.writeFileSync(path.join(repo, "scripts", name), text);
  git(repo, ["add", "scripts"]); git(repo, ["-c", "commit.gpgsign=false", "commit", "-q", "-m", "scripts"]);
  const read = (file) => fs.readFileSync(path.join(repo, file), "utf8");
  assert.equal(runsAlone(fakeE2e("x", "", { runs: ["scripts/aware.sh", "scripts/asks.sh"] }), read), null);
  assert.match(runsAlone(fakeE2e("x", "", { runs: ["scripts/aware.sh", "scripts/old.sh"] }), read), /old\.sh/);
  const rows = [fakeE2e("old", rec.run("old"), { runs: ["scripts/old.sh"] }), fakeE2e("a", rec.run("a", 300), { runs: ["scripts/aware.sh"] }),
    fakeE2e("b", rec.run("b", 300), { runs: ["scripts/asks.sh"] })];
  assert.equal((await runFake(repo, rows, { t, aux, slots: 3, e2eSlots: 3 })).result.exitCode, 0);
  assert.ok(overlaps(rec.of("a"), rec.of("b")));
  assert.ok(!overlaps(rec.of("old"), rec.of("a")) && !overlaps(rec.of("old"), rec.of("b")));
});

test("a step waiting for another's name lock holds no place in the E2E queue", async (t) => {
  const repo = makeRepo(t), aux = tempDir(t);
  const rows = [fakeE2e("one", barrier(aux, "one", "other"), { nameLocks: ["x"], seconds: 3 }), fakeE2e("two", "true", { nameLocks: ["x"], seconds: 2 }),
    fakeE2e("other", barrier(aux, "other", "one"), { seconds: 1 })];
  const r = await runFake(repo, rows, { t, aux, e2eSlots: 2 });
  assert.equal(r.result.exitCode, 0, r.out);
});

test("the E2E queue's length follows the CPU count", () => {
  assert.deepEqual([4, 8, 16, 24, 32, 64].map(e2eSlotsFor), [1, 1, 3, 4, 6, 8]);
});

test("every E2E row is told the tree is built, and this branch's scripts skip their builds then", () => {
  const read = (file) => fs.readFileSync(path.join(repoRoot, file), "utf8");
  for (const s of STEPS.filter((x) => x.kind === "e2e" && !x.nightlyOnly)) {
    assert.equal(s.env.ARONIA_E2E_PREBUILT, "1", s.name);
    assert.ok(!s.exclusive, `${s.name} runs beside others once its script lets it`);
    assert.ok(s.seconds > 0, `${s.name} has no duration to order it by`);
  }
  for (const name of ["m1", "mcp", "sync", "testing", "razor", "sqlite", "cli-dist", "aot"]) {
    assert.equal(runsAlone(STEPS.find((s) => s.name === `e2e-${name}`), read), null, name);
  }
  assert.ok(STEPS.filter((s) => s.nightlyOnly).every((s) => s.exclusive), "stress steps run alone");
  for (const file of fs.globSync("scripts/*.{sh,mjs}", { cwd: repoRoot }).filter((f) => !f.endsWith(".test.mjs"))) {
    for (const [, version] of read(file).matchAll(/PLAYWRIGHT_VERSION\s*=\s*"([^"]+)"/g)) assert.equal(version, PLAYWRIGHT_VERSION, file);
  }
});

test("scripts that run beside others keep what they write apart", () => {
  const read = (file) => fs.readFileSync(path.join(repoRoot, "scripts", file), "utf8");
  for (const name of ["m1", "mcp", "sync", "testing", "razor", "sqlite", "cli-dist", "aot"]) {
    const lines = read(`e2e-${name}.sh`).split("\n").filter((l) => /\bdotnet publish (src|samples)\//.test(l));
    for (const line of lines) assert.match(line, /"\$\{PUBLISH_ARGS\[@\]\}"/, `e2e-${name}.sh publishes into the shared tree`);
    if (lines.length) assert.match(read(`e2e-${name}.sh`), new RegExp(`^publish_args ${name}$`, "m"), name);
  }
  assert.match(read("e2e-aot.sh"), /export ARONIA_E2E_MCP_WORK="\$WORK\/mcp"/, "e2e-aot and e2e-mcp each have a work folder");
  assert.match(read("e2e-cli-dist.sh"), /^node "\$PACK_ROOT\/scripts\/pack-npm\.mjs"/m, "the packing rewrites package.json, so it works on a copy");
});

test("a script told the tree is built refuses a dist that is missing or older than its sources", (t) => {
  const root = path.join(tempDir(t), "src/clone"); // a folder named src above the tree says nothing
  const write = (file, seconds) => {
    fs.mkdirSync(path.dirname(path.join(root, file)), { recursive: true });
    fs.writeFileSync(path.join(root, file), ""); fs.utimesSync(path.join(root, file), seconds, seconds);
  };
  for (const dir of ["packages/admin", "packages/admin-extensions", "packages/client", "samples/web", "samples/Example.OpeningHoursEditor/admin"]) { write(`${dir}/src/a.ts`, 100); write(`${dir}/dist/a.js`, 200); }
  for (const file of ["tsconfig.base.json", "pnpm-lock.yaml", "pnpm-workspace.yaml"]) write(file, 100);
  for (const file of ["packages/client/README.md", "packages/client/test/src/a.ts", "packages/client/src/a.stories.tsx"]) write(file, 300);
  const check = () => spawnSync("bash", ["-c", `set -euo pipefail; ROOT="$1"; source ${repoRoot}/scripts/prebuilt.sh; require_built packages/admin/dist/a.js`, "_", root], { encoding: "utf8" });
  assert.equal(check().status, 0, check().stderr);
  write("packages/client/src/a.ts", 300);
  assert.match(check().stderr, /packages\/admin\/dist is older than packages\/client\/src\/a\.ts/); // the admin bundles it
  write("packages/admin/dist/a.js", 400); write("packages/client/dist/a.js", 400);
  assert.match(check().stderr, /samples\/web\/dist is older/);
  write("samples/web/dist/a.js", 400);
  assert.match(check().stderr, /OpeningHoursEditor\/admin\/dist is older than packages\/client\/src\/a\.ts/);
  fs.rmSync(path.join(root, "samples/web/dist"), { recursive: true });
  assert.match(check().stderr, /samples\/web\/ has no dist/);
});

test("a Playwright that can't be installed stops the script, called with || too", (t) => {
  const dir = tempDir(t), bin = path.join(dir, "bin"), old = path.join(dir, "pw/node_modules/playwright-core");
  fs.mkdirSync(bin); fs.mkdirSync(old, { recursive: true });
  fs.writeFileSync(path.join(bin, "npm"), "#!/bin/sh\nexit 1\n", { mode: 0o755 });
  fs.writeFileSync(path.join(old, "package.json"), '{"version":"1.0.0"}'); fs.writeFileSync(path.join(old, "cli.js"), "");
  const script = `set -euo pipefail; ROOT=${repoRoot}; source "$ROOT/scripts/prebuilt.sh"; e2e_playwright "$1" 2.0.0 || { echo stopped; exit 3; }`;
  const r = spawnSync("bash", ["-c", script, "_", path.join(dir, "pw")], { env: { ...process.env, PATH: `${bin}:${process.env.PATH}` }, encoding: "utf8" });
  assert.equal(r.status, 3, r.stderr);
});

test("the gate runs every part of the template's script, once packed, each in ports and folders of its own", () => {
  const text = fs.readFileSync(path.join(repoRoot, "scripts/e2e-template.sh"), "utf8");
  const parts = [...text.slice(text.indexOf("\nPARTS=("), text.indexOf("\nSELECTED=(")).matchAll(/^  "(\S+) +\d+ pass_/gm)].map((m) => m[1]);
  assert.ok(parts.length > 3);
  assert.deepEqual(Object.keys(TEMPLATE_PARTS), parts);
  const read = (file) => fs.readFileSync(path.join(repoRoot, file), "utf8");
  for (const name of [...parts.map((part) => `template-${part}`), "template-sqlite", "efcore", "efcore-sqlite"]) {
    const step = STEPS.find((s) => s.name === `e2e-${name}`);
    assert.ok(step.deps.includes("e2e-pack"), `${name} has its packages`);
    assert.match(step.command, /ARONIA_E2E_PACKED="\$PWD\/artifacts\/e2e-pack"/);
    assert.equal(runsAlone(step, read), null, name);
  }
  for (const part of parts) assert.equal(STEPS.find((s) => s.name === `e2e-template-${part}`).env.ARONIA_E2E_TPL_ONLY, part);
  const pack = STEPS.find((s) => s.name === "e2e-pack");
  assert.ok(pack.alwaysRun, "its result is a folder of this worktree, which a pass kept from another one doesn't have");
  assert.match(pack.command, /--check --npm artifacts\/e2e-pack \|\| scripts\/e2e-pack\.sh artifacts\/e2e-pack/);
});

test("the gate runs every part of the admin's script", () => {
  const read = (file) => fs.readFileSync(path.join(repoRoot, file), "utf8"), text = read("scripts/admin-shots.mjs");
  const table = text.slice(text.indexOf("export const E2E_PARTS = {"), text.indexOf("};", text.indexOf("export const E2E_PARTS = {")));
  const parts = [...table.matchAll(/^  (\S+): \[/gm)].map((m) => m[1]);
  assert.ok(parts.length > 3);
  assert.deepEqual(Object.keys(ADMIN_PARTS), parts);
  for (const part of parts) {
    const step = STEPS.find((s) => s.name === `e2e-admin-${part}`);
    assert.equal(step.env.ARONIA_E2E_ADMIN_SHARD, part);
    assert.equal(runsAlone(step, read), null, part);
  }
});

test("a row for part of a script is one line, with what it needs before it", () => {
  const part = e2eRow("template-part", "e2e-template.sh", [], { needs: ["e2e-template-pack"], env: { ARONIA_E2E_TPL_ONLY: "razor" } });
  assert.deepEqual(part.deps, ["pnpm-build", "e2e-template-pack"]);
  assert.equal(part.env.ARONIA_E2E_PREBUILT, "1");
  assert.deepEqual(part.runs, ["scripts/e2e-template.sh"]);
});

test("e2e-aot's admin run is nightly's: named when left out, and a pass without it is never a nightly pass", async (t) => {
  const aot = STEPS.find((s) => s.name === "e2e-aot"), nightly = effectiveStep(aot, { nightly: true });
  assert.equal(aot.env.ARONIA_E2E_AOT_ADMIN, "0");
  assert.equal(nightly.env.ARONIA_E2E_AOT_ADMIN, "1");
  assert.ok(nightly.runs.includes("scripts/e2e-admin.sh") && !aot.runs.includes("scripts/e2e-admin.sh"));
  // The whole script writes the same screenshots as its parts.
  for (const part of Object.keys(ADMIN_PARTS)) {
    const [lock] = STEPS.find((s) => s.name === `e2e-admin-${part}`).nameLocks;
    assert.ok(lock && nightly.nameLocks.includes(lock), part);
  }
  assert.deepEqual(effectiveStep(nightly, { nightly: true }), nightly);
  for (const mode of [{ all: true }, { changedFiles: ["scripts/e2e-aot.sh"] }, { only: "e2e-aot" }]) {
    assert.equal(selectSteps(mode).selected.find((i) => i.step.name === "e2e-aot").step.env.ARONIA_E2E_AOT_ADMIN, "0", JSON.stringify(mode));
  }
  assert.equal(selectSteps({ nightly: true }).selected.find((i) => i.step.name === "e2e-aot").step.env.ARONIA_E2E_AOT_ADMIN, "1");
  const key = (s) => resultKey({ tree: "t", name: s.name, definition: stepDefinition(s, {}), dotnet: "d", node: "n" });
  assert.notEqual(key(aot), key(nightly));

  const repo = makeRepo(t), aux = tempDir(t), shared = path.join(aux, "shared");
  const fake = { ...aot, command: 'echo "admin=$ARONIA_E2E_AOT_ADMIN"', deps: [], ports: [], runs: [] };
  const full = await runFake(repo, [fake], { t, aux, sharedDir: shared, mode: "all" });
  assert.equal(full.result.summary.lastLine, "PASSED (left to nightly: e2e-aot's admin browser run)");
  assert.deepEqual(full.result.summary.leftOut, ["e2e-aot's admin browser run"]);
  assert.match(fs.readFileSync(full.result.summaryMdPath, "utf8"), /- left out: e2e-aot's admin browser run/);
  const only = await runFake(repo, [fake], { t, aux, sharedDir: shared, mode: "only", fresh: true });
  assert.equal(only.result.summary.lastLine, "PASSED (only: e2e-aot; left to nightly: e2e-aot's admin browser run)");
  const night = await runFake(repo, [fake], { t, aux, sharedDir: shared, mode: "nightly", nightly: true });
  assert.ok(!night.out.includes("REUSED"), night.out);
  assert.equal(night.result.summary.lastLine, "PASSED");
  assert.match(fs.readFileSync(path.join(night.logsDir, "e2e-aot.log"), "utf8"), /admin=1/);
  // And the other way round: a nightly pass is not what `--all` runs, so it runs its own.
  assert.match((await runFake(repo, [fake], { t, aux, sharedDir: shared, mode: "all" })).out, /^PASS   step=e2e-aot/m);
});
