import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { execFileSync, spawn } from "node:child_process";
import { fileURLToPath, pathToFileURL } from "node:url";
import {
  STEPS,
  selectSteps,
  stepDefinition,
  resultKey,
  planPortAssignment,
  parseTrx,
  summarize,
  formatSummaryTable,
} from "./gate-lib.mjs";
import { runGate, reservePorts, acquireSlot, git, gitStatus } from "./gate.mjs";

const here = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(here, "..");
const gateUrl = pathToFileURL(path.join(here, "gate.mjs")).href;

function tempDir(t, prefix = "aronia-gate-test-") {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), prefix));
  t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
  return dir;
}

function makeRepo(t) {
  const dir = tempDir(t);
  const gitRun = (args) => execFileSync("git", args, { cwd: dir, encoding: "utf8" });
  gitRun(["init", "-q"]);
  gitRun(["config", "user.email", "gate@example.com"]);
  gitRun(["config", "user.name", "Gate Test"]);
  fs.writeFileSync(path.join(dir, "tracked.txt"), "original\n");
  gitRun(["add", "tracked.txt"]);
  gitRun(["-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial"]);
  return dir;
}

function capture() {
  let text = "";
  return {
    stream: {
      write(chunk) {
        text += String(chunk);
      },
    },
    get text() {
      return text;
    },
  };
}

function fakeStep(name, command, extra = {}) {
  return { name, command, deps: [], kind: "plain", env: {}, ...extra };
}

function selected(steps) {
  return steps.map((step) => ({ step, reasons: ["test"] }));
}

const versions = { dotnet: "test-dotnet", node: process.version };

async function runFake(repo, steps, options = {}) {
  const aux = options.aux ?? tempDir(options.t);
  const logsDir = options.logsDir ?? fs.mkdtempSync(path.join(aux, "logs-"));
  const stdout = capture();
  const stderr = capture();
  const result = await runGate({
    root: repo,
    selected: selected(steps),
    minMemoryBytes: 0,
    slots: options.slots ?? 2,
    versions,
    logsDir,
    stdout: stdout.stream,
    stderr: stderr.stream,
    handleSignals: false,
    ...(options.sharedDir ? { sharedDir: options.sharedDir } : {}),
    ...(options.fresh ? { fresh: true } : {}),
    ...(options.quietTail ? { quietTail: true } : {}),
  });
  return { result, out: stdout.text, err: stderr.text, logsDir };
}

test("the step table covers every tests/*Tests project and every scripts/e2e-*.sh", () => {
  const testProjects = fs
    .readdirSync(path.join(repoRoot, "tests"), { withFileTypes: true })
    .filter((entry) => entry.isDirectory() && entry.name.endsWith("Tests"))
    .map((entry) => entry.name);
  assert.ok(testProjects.length > 0);
  for (const project of testProjects) {
    assert.ok(
      STEPS.some((step) => step.kind === "dotnet-test" && step.project === project),
      `no gate step for tests/${project}`,
    );
  }
  const sqliteSuites = ["Aronia.IntegrationTests", "Aronia.PropertyTests", "Aronia.Razor.Tests", "Aronia.Cli.IntegrationTests"];
  for (const project of sqliteSuites) {
    assert.ok(STEPS.some((step) => step.kind === "dotnet-test" && step.project === project && step.env.ARONIA_TEST_STORAGE === "sqlite"));
  }
  const e2eScripts = fs.readdirSync(path.join(repoRoot, "scripts")).filter((name) => /^e2e-.*\.sh$/.test(name));
  assert.ok(e2eScripts.length > 0);
  for (const script of e2eScripts) {
    assert.ok(
      STEPS.some((step) => step.script === `scripts/${script}`),
      `no gate step runs scripts/${script}`,
    );
  }
  for (const step of STEPS.filter((step) => step.script?.startsWith("scripts/e2e-"))) {
    assert.ok(fs.existsSync(path.join(repoRoot, step.script)), `${step.name} names missing ${step.script}`);
  }
});

test("selection: an unknown path selects everything", () => {
  const selection = selectSteps({ changedFiles: ["unclassified/new-file.xyz"] });
  const expected = STEPS.filter((step) => !step.nightlyOnly).map((step) => step.name);
  assert.deepEqual(selection.selected.map((item) => item.step.name).sort(), expected.sort());
  assert.ok(selection.selected.every((item) => item.reasons.some((reason) => reason.includes("unknown path"))));
});

test("selection: core, storage providers, shared tests, props and locks select all .NET suites on both storages", () => {
  const dotnetAll = STEPS.filter((step) => step.kind === "dotnet-test").map((step) => step.name);
  for (const file of [
    "src/Aronia.Core/Thing.cs",
    "src/Aronia.Postgres/Store.cs",
    "src/Aronia.Sqlite/Store.cs",
    "tests/Aronia.TestStorage/TestDb.cs",
    "tests/Aronia.TestModel/Model.cs",
    "Directory.Build.props",
    "Directory.Packages.props",
    "pnpm-lock.yaml",
    "scripts/gate.mjs",
  ]) {
    const names = selectSteps({ changedFiles: [file] }).selected.map((item) => item.step.name);
    for (const name of dotnetAll) assert.ok(names.includes(name), `${file} should select ${name}`);
  }
});

test("selection: packages/admin selects pnpm test, storybook, demo shots and e2e-admin", () => {
  const names = selectSteps({ changedFiles: ["packages/admin/src/App.tsx"] }).selected.map((item) => item.step.name);
  for (const name of ["pnpm-test", "storybook", "admin-demo-shots", "e2e-admin"]) {
    assert.ok(names.includes(name), `packages/admin should select ${name}`);
  }
  assert.ok(names.includes("build") && names.includes("pnpm-build"), "prerequisites are included");
});

test("selection: docs prose selects only docs-reading tests and their prerequisites", () => {
  const selection = selectSteps({ changedFiles: ["docs/spec/07-frontend.md"] });
  const names = selection.selected.map((item) => item.step.name);
  for (const name of [
    "dotnet-test-Aronia.Cli.IntegrationTests",
    "dotnet-test-Aronia.Razor.Tests",
    "dotnet-test-Aronia.Cli.IntegrationTests-sqlite",
    "dotnet-test-Aronia.Razor.Tests-sqlite",
    "build",
    "pnpm-build",
  ]) {
    assert.ok(names.includes(name), `docs prose should select ${name}`);
  }
  assert.ok(!names.includes("e2e-admin"));
  assert.ok(!names.includes("dotnet-test-Aronia.Core.Tests"));
  const other = selectSteps({ changedFiles: ["src/Aronia.Core/Thing.cs"] }).selected.map((item) => item.step.name);
  assert.ok(other.includes("e2e-admin"));
});

test("selection: scripts/e2e-m1.sh selects e2e-m1 and its prerequisites", () => {
  const names = selectSteps({ changedFiles: ["scripts/e2e-m1.sh"] }).selected.map((item) => item.step.name);
  assert.ok(names.includes("e2e-m1"));
  assert.ok(names.includes("pnpm-build"));
  assert.ok(!names.includes("e2e-mcp"));
});

test("selection: --all, --nightly and --only", () => {
  const all = selectSteps({ all: true }).selected.map((item) => item.step.name);
  const regular = STEPS.filter((step) => !step.nightlyOnly).map((step) => step.name);
  assert.deepEqual(all.sort(), regular.sort());
  assert.ok(!all.includes("stress-load"));

  const nightly = selectSteps({ nightly: true });
  const nightlyNames = nightly.selected.map((item) => item.step.name);
  for (const name of ["stress-load", "stress-upgrade", "stress-crash"]) assert.ok(nightlyNames.includes(name));
  for (const item of nightly.selected.filter((item) => item.step.kind === "dotnet-test")) {
    assert.equal(item.step.env.ARONIA_PROPERTY_ITERATIONS, "300");
  }
  const normal = selectSteps({ all: true }).selected.find((item) => item.step.name === "dotnet-test-Aronia.PropertyTests");
  assert.equal(normal.step.env.ARONIA_PROPERTY_ITERATIONS, null);

  const only = selectSteps({ only: "dotnet-test-Aronia.Core.Tests" });
  assert.deepEqual(
    only.selected.map((item) => item.step.name),
    ["build", "pnpm-install", "pnpm-build", "dotnet-test-Aronia.Core.Tests"],
  );
  assert.throws(() => selectSteps({ only: "no-such-step" }), /unknown step/);
});

test("keys: tree, name, definition (command and environment) and tool versions matter", () => {
  const base = {
    tree: "tree-1",
    name: "build",
    definition: stepDefinition(STEPS[0]),
    dotnet: "10.0.100",
    node: "v22.0.0",
  };
  const key = resultKey(base);
  assert.equal(key, resultKey({ ...base }));
  assert.match(key, /^[0-9a-f]{64}$/);
  assert.notEqual(key, resultKey({ ...base, tree: "tree-2" }));
  assert.notEqual(key, resultKey({ ...base, name: "pnpm-build" }));
  assert.notEqual(key, resultKey({ ...base, dotnet: "10.0.101" }));
  assert.notEqual(key, resultKey({ ...base, node: "v22.1.0" }));
  assert.notEqual(
    key,
    resultKey({ ...base, definition: { ...base.definition, command: base.definition.command + " --x" } }),
  );
  assert.notEqual(
    key,
    resultKey({ ...base, definition: { ...base.definition, env: { ...base.definition.env, ARONIA_TEST_STORAGE: "sqlite" } } }),
  );
  assert.notEqual(resultKey(base), resultKey({ ...base, definition: { ...base.definition, env: { ...base.definition.env, X: "1" } } }));
});

test("reuse: only clean passes are reused; --fresh ignores them", async (t) => {
  const repo = makeRepo(t);
  const aux = tempDir(t);
  const counter = path.join(aux, "runs.txt");
  const step = fakeStep("pass-step", `printf 'x\\n' >> '${counter}'`);
  const sharedDir = path.join(aux, "shared");

  const first = await runFake(repo, [step], { t, aux, sharedDir });
  assert.equal(first.result.exitCode, 0);
  assert.equal(fs.readFileSync(counter, "utf8"), "x\n");
  assert.equal(first.result.rows[0].result, "passed");

  const second = await runFake(repo, [step], { t, aux, sharedDir });
  assert.equal(second.result.exitCode, 0);
  assert.equal(second.result.rows[0].reused, true);
  assert.equal(fs.readFileSync(counter, "utf8"), "x\n", "a reused step must not run");
  assert.match(second.out, /REUSED/);
  assert.match(second.out, /where=/);

  const third = await runFake(repo, [step], { t, aux, sharedDir, fresh: true });
  assert.equal(third.result.rows[0].reused, false);
  assert.equal(fs.readFileSync(counter, "utf8"), "x\nx\n");

  const failing = fakeStep("fail-step", `printf 'y\\n' >> '${counter}'; exit 7`);
  const fail1 = await runFake(repo, [failing], { t, aux, sharedDir });
  assert.equal(fail1.result.exitCode, 1);
  assert.equal(fail1.result.rows[0].result, "failed");
  const fail2 = await runFake(repo, [failing], { t, aux, sharedDir });
  assert.equal(fail2.result.exitCode, 1);
  assert.equal(fail2.result.rows[0].reused, false, "failures are never reused");
  assert.equal(fs.readFileSync(counter, "utf8"), "x\nx\ny\ny\n");
});

test("dirty worktree is refused before anything runs", async (t) => {
  const repo = makeRepo(t);
  const aux = tempDir(t);
  const counter = path.join(aux, "runs.txt");
  const step = fakeStep("step", `printf 'x\\n' >> '${counter}'`);
  fs.writeFileSync(path.join(repo, "untracked.txt"), "dirty\n");
  const first = await runFake(repo, [step], { t, aux });
  assert.equal(first.result.exitCode, 2);
  assert.equal(first.result.refused, true);
  assert.match(first.err, /not clean/);
  assert.equal(fs.existsSync(counter), false, "no step may run on a dirty worktree");
  fs.rmSync(path.join(repo, "untracked.txt"));
  fs.writeFileSync(path.join(repo, "tracked.txt"), "modified\n");
  const second = await runFake(repo, [step], { t, aux });
  assert.equal(second.result.exitCode, 2);
  assert.equal(second.result.refused, true);
  assert.equal(fs.existsSync(counter), false);
});

test("a tree or HEAD change during the run fails and records nothing", async (t) => {
  for (const command of ["printf 'changed\\n' >> tracked.txt", "git -c commit.gpgsign=false commit --allow-empty -q -m changed"]) {
    const repo = makeRepo(t);
    const aux = tempDir(t);
    const sharedDir = path.join(aux, "shared");
    const step = fakeStep("mutating", command);
    const { result, out, err } = await runFake(repo, [step], { t, aux, sharedDir });
    assert.equal(result.exitCode, 1);
    assert.ok(result.worktreeChanged, "worktree/HEAD change is reported");
    assert.match(out, /FAILED/);
    assert.match(err, /Refusing to record results/);
    const resultsRoot = path.join(sharedDir, "results");
    assert.equal(fs.existsSync(resultsRoot), false, "no result is recorded when the tree changed");
  }
});

test("flaky classification: <=3 failed example tests retried alone 3 times, named loudly, exit 0, not reused", async (t) => {
  const repo = makeRepo(t);
  const aux = tempDir(t);
  const sharedDir = path.join(aux, "shared");
  const counter = path.join(aux, "count.txt");
  const fake = path.join(aux, "fake-dotnet-test.mjs");
  fs.writeFileSync(
    fake,
    `import fs from "node:fs";
const mode = process.argv[2];
const args = process.argv.slice(3);
const countFile = process.env.FAKE_COUNT;
let count = fs.existsSync(countFile) ? Number(fs.readFileSync(countFile, "utf8")) : 0;
fs.writeFileSync(countFile, String(count + 1));
const loggerIndex = args.indexOf("--logger");
const resultsIndex = args.indexOf("--results-directory");
const logger = args[loggerIndex + 1];
const dir = args[resultsIndex + 1];
const file = dir + "/" + logger.slice("trx;LogFileName=".length);
const filtered = args.includes("--filter");
function write(tests) {
  const defs = tests.map((t, i) => \`<UnitTest id="id\${i}" name="\${t.name.split(".").pop()}"><TestMethod className="\${t.name.split(".").slice(0, -1).join(".")}" name="\${t.name.split(".").pop()}" /></UnitTest>\`).join("");
  const results = tests.map((t, i) => \`<UnitTestResult testId="id\${i}" testName="\${t.name}" outcome="\${t.outcome}" />\`).join("");
  fs.mkdirSync(dir, { recursive: true });
  fs.writeFileSync(file, \`<?xml version="1.0" encoding="utf-8"?><TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>\${results}</Results><TestDefinitions>\${defs}</TestDefinitions></TestRun>\`);
}
if (mode === "flaky") {
  if (filtered) { write([{ name: "Ns.FlakeTest", outcome: "Passed" }]); process.exit(0); }
  write([{ name: "Ns.FlakeTest", outcome: "Failed" }]); process.exit(1);
}
if (mode === "many") {
  write([1, 2, 3, 4].map((n) => ({ name: \`Ns.Many\${n}\`, outcome: "Failed" }))); process.exit(1);
}
if (mode === "persistent") {
  write([{ name: "Ns.AlwaysFails", outcome: filtered ? "Failed" : "Failed" }]); process.exit(1);
}
if (mode === "property") {
  write([{ name: "Ns.PropertyFailure", outcome: "Failed" }]); process.exit(1);
}
`,
  );
  const dotnetStep = (name, mode, extra = {}) =>
    fakeStep(name, `node '${fake}' ${mode}`, {
      kind: "dotnet-test",
      property: extra.property ?? false,
      env: { FAKE_COUNT: counter, ...(extra.env || {}) },
    });

  const flaky = dotnetStep("dotnet-test-flaky", "flaky");
  const run = await runFake(repo, [flaky], { t, aux, sharedDir });
  assert.equal(run.result.exitCode, 0);
  assert.equal(run.result.rows[0].result, "flaky");
  assert.deepEqual(run.result.rows[0].flakyTests, ["Ns.FlakeTest"]);
  assert.equal(Number(fs.readFileSync(counter, "utf8")), 4, "initial run + 3 retries");
  assert.match(run.out, /FLAKY TESTS/);
  assert.match(run.out, /Ns\.FlakeTest/);
  assert.match(run.out, /PASSED with 1 flaky test\s*$/);
  const summary = JSON.parse(fs.readFileSync(run.result.summaryJsonPath, "utf8"));
  assert.deepEqual(summary.flakyTests.map((entry) => entry.test), ["Ns.FlakeTest"]);

  // A flaky result is not a clean pass and is not reused.
  const again = await runFake(repo, [flaky], { t, aux, sharedDir });
  assert.equal(again.result.rows[0].reused, false);
  assert.equal(Number(fs.readFileSync(counter, "utf8")), 8);

  fs.writeFileSync(counter, "0");
  const many = await runFake(repo, [dotnetStep("dotnet-test-many", "many")], { t, aux, sharedDir });
  assert.equal(many.result.rows[0].result, "failed");
  assert.equal(Number(fs.readFileSync(counter, "utf8")), 1, "more than 3 failed tests are not retried");

  fs.writeFileSync(counter, "0");
  const persistent = await runFake(repo, [dotnetStep("dotnet-test-persistent", "persistent")], { t, aux, sharedDir });
  assert.equal(persistent.result.rows[0].result, "failed");
  assert.equal(Number(fs.readFileSync(counter, "utf8")), 4, "initial run + 3 retries");
  assert.match(persistent.out, /FAILED\s*$/);

  fs.writeFileSync(counter, "0");
  const property = await runFake(repo, [dotnetStep("dotnet-test-property", "property", { property: true })], { t, aux, sharedDir });
  assert.equal(property.result.rows[0].result, "failed");
  assert.equal(Number(fs.readFileSync(counter, "utf8")), 1, "property failures are never retried");
  assert.match(property.out, /FAILED\s*$/);
});

test("parseTrx and summary helpers classify failures, flaky entries and skipped steps", () => {
  const xml = `<TestRun><Results><UnitTestResult testId="a" testName="Ns.A" outcome="Failed"/><UnitTestResult testId="b" testName="Ns.B" outcome="Passed"/></Results><TestDefinitions><UnitTest id="a" name="A"><TestMethod className="Ns" name="A" /></UnitTest><UnitTest id="b" name="B"><TestMethod className="Ns" name="B" /></UnitTest></TestDefinitions></TestRun>`;
  assert.deepEqual(parseTrx(xml), { failed: ["Ns.A"], total: 2 });
  const rows = [
    { name: "a", result: "flaky", flakyTests: ["Ns.A"], log: "a.log" },
    { name: "b", result: "failed", failedTests: ["Ns.B"], log: "b.log" },
    { name: "c", result: "skipped", reason: "dependency failed: b", log: "c.log" },
  ];
  const summary = summarize(rows);
  assert.equal(summary.exitCode, 1);
  assert.equal(summary.lastLine, "FAILED");
  assert.deepEqual(summary.flakyTests, [{ step: "a", test: "Ns.A" }]);
  const table = formatSummaryTable([
    { name: "only", result: "flaky", flakyTests: ["Ns.A"], queueSeconds: 1, runSeconds: 2, log: "only.log" },
  ]);
  assert.match(table, /flaky: Ns\.A/);
  assert.match(table, /only\.log/);
  assert.equal(summarize([{ name: "x", result: "passed" }]).lastLine, "PASSED");
  assert.equal(summarize([{ name: "x", result: "flaky", flakyTests: ["T"] }]).lastLine, "PASSED with 1 flaky test");
});

test("ports: assignments are below 32768, distinct and locked across reservations", async (t) => {
  const template = STEPS.find((step) => step.name === "e2e-template");
  const assignment = planPortAssignment(template.ports, () => 0.42);
  assert.ok(assignment.ports.length >= 10);
  assert.equal(new Set(assignment.ports).size, assignment.ports.length);
  for (const port of assignment.ports) {
    assert.ok(port >= 1024 && port < 32768, `port ${port} out of range`);
  }
  assert.equal(Object.keys(assignment.env).length, 4);
  const changed = planPortAssignment(template.ports, () => 0.7);
  assert.ok(changed.ports.every((port) => port < 32768));
  assert.notDeepEqual(assignment.ports, changed.ports);

  const aux = tempDir(t);
  const shared = path.join(aux, "shared");
  const stop = { stopped: false, onStop: () => () => {} };
  const families = [
    { env: "A", offsets: [0] },
    { env: "B", offsets: [0] },
  ];
  const first = await reservePorts(shared, families, stop, () => 0.5);
  const second = await reservePorts(shared, families, stop, () => 0.5);
  assert.ok(first && second);
  assert.equal(first.ports.filter((port) => second.ports.includes(port)).length, 0, "reserved ports don't overlap");
  const envFirst = new Set(Object.values(first.env));
  assert.ok(envFirst.size === 2);
  first.release();
  second.release();
  const third = await reservePorts(shared, families, stop, () => 0.5);
  assert.deepEqual(Object.values(third.env), Object.values(first.env), "released ports can be chosen again");
  third.release();
});

test("slots: two concurrent gates share one slot serialized, and SIGKILL frees the slot", async (t) => {
  const repo = makeRepo(t);
  const aux = tempDir(t);
  const sharedDir = path.join(aux, "shared");
  const events = path.join(aux, "events.jsonl");
  const agent = path.join(aux, "agent.mjs");
  fs.writeFileSync(
    agent,
    `import fs from "node:fs";
const start = Date.now();
fs.appendFileSync(process.env.EVENTS, JSON.stringify({ gate: process.env.GATE, event: "start", t: start }) + "\\n");
setTimeout(() => {
  fs.appendFileSync(process.env.EVENTS, JSON.stringify({ gate: process.env.GATE, event: "end", t: Date.now() }) + "\\n");
}, 350);
`,
  );
  const runner = path.join(aux, "runner.mjs");
  const optionsFile = path.join(aux, "options.json");
  fs.writeFileSync(
    runner,
    `import fs from "node:fs";
import { runGate } from ${JSON.stringify(gateUrl)};
const options = JSON.parse(fs.readFileSync(process.argv[2], "utf8"));
const result = await runGate(options);
process.exitCode = result.exitCode;
`,
  );
  const childOptions = (name, stepName, extra = {}) => ({
    root: repo,
    sharedDir,
    logsDir: path.join(aux, `logs-${name}`),
    minMemoryBytes: 0,
    slots: 1,
    versions,
    handleSignals: false,
    fresh: true,
    selected: [
      {
        step: fakeStep(stepName, `node '${agent}'`, {
          env: { EVENTS: events, GATE: name },
        }),
        reasons: ["test"],
      },
    ],
    ...extra,
  });
  const spawnChild = (options, timeoutMs = 10000) =>
    new Promise((resolve, reject) => {
      const file = path.join(aux, `options-${Math.random().toString(16).slice(2)}.json`);
      fs.writeFileSync(file, JSON.stringify(options));
      const child = spawn(process.execPath, [runner, file], { stdio: ["ignore", "pipe", "pipe"] });
      let out = "";
      let err = "";
      child.stdout.on("data", (d) => (out += d));
      child.stderr.on("data", (d) => (err += d));
      const timer = setTimeout(() => {
        child.kill("SIGKILL");
        reject(new Error(`gate child timed out\n${out}\n${err}`));
      }, timeoutMs);
      child.on("exit", (code, signal) => {
        clearTimeout(timer);
        resolve({ code, signal, out, err, child });
      });
      child.on("error", (error) => {
        clearTimeout(timer);
        reject(error);
      });
    });

  const a = spawnChild(childOptions("A", "step-a"));
  const b = spawnChild(childOptions("B", "step-b"));
  const [ra, rb] = await Promise.all([a, b]);
  assert.equal(ra.code, 0, ra.err);
  assert.equal(rb.code, 0, rb.err);
  const records = fs
    .readFileSync(events, "utf8")
    .trim()
    .split("\n")
    .map((line) => JSON.parse(line))
    .sort((x, y) => x.t - y.t);
  let active = 0;
  let maxActive = 0;
  for (const record of records) {
    if (record.event === "start") active++;
    else active--;
    maxActive = Math.max(maxActive, active);
  }
  assert.equal(maxActive, 1, `steps overlapped despite slots=1: ${JSON.stringify(records)}`);

  // SIGKILL: a gate holding the only slot dies; the lock is released by the kernel.
  const long = path.join(aux, "long.mjs");
  const pidFile = path.join(aux, "long.pid");
  const startedFile = path.join(aux, "long.started");
  fs.writeFileSync(
    long,
    `import fs from "node:fs";
fs.writeFileSync(${JSON.stringify(startedFile)}, "started");
fs.writeFileSync(${JSON.stringify(pidFile)}, String(process.pid));
setTimeout(() => {}, 30000);
`,
  );
  const killerOptions = {
    root: repo,
    sharedDir,
    logsDir: path.join(aux, "logs-kill"),
    minMemoryBytes: 0,
    slots: 1,
    versions,
    handleSignals: false,
    fresh: true,
    selected: [{ step: fakeStep("long-step", `node '${long}'`), reasons: ["test"] }],
  };
  const killerFile = path.join(aux, "killer-options.json");
  fs.writeFileSync(killerFile, JSON.stringify(killerOptions));
  const killer = spawn(process.execPath, [runner, killerFile], { stdio: "ignore" });
  const waitFor = async (file, ms = 5000) => {
    const end = Date.now() + ms;
    while (!fs.existsSync(file)) {
      if (Date.now() > end) throw new Error(`timed out waiting for ${file}`);
      await new Promise((r) => setTimeout(r, 20));
    }
  };
  await waitFor(startedFile);
  const killed = new Promise((resolve) => killer.on("exit", (code, signal) => resolve({ code, signal })));
  killer.kill("SIGKILL");
  const killResult = await killed;
  assert.equal(killResult.signal, "SIGKILL");
  const startedAt = Date.now();
  const quick = await runFake(repo, [fakeStep("quick", "true")], { t, aux, sharedDir, slots: 1, fresh: true });
  const elapsed = Date.now() - startedAt;
  assert.equal(quick.result.exitCode, 0);
  assert.ok(elapsed < 4000, `slot was not freed after SIGKILL (${elapsed} ms)`);
  const pid = Number(fs.readFileSync(pidFile, "utf8"));
  try {
    process.kill(pid, "SIGKILL");
  } catch {
    // already gone
  }
});

test("lock descriptors do not leak to long-lived grandchildren", async (t) => {
  const repo = makeRepo(t);
  const aux = tempDir(t);
  const sharedDir = path.join(aux, "shared");
  const detach = path.join(aux, "detach.mjs");
  const pidFile = path.join(aux, "grandchild.pid");
  fs.writeFileSync(detach, `import fs from "node:fs"; fs.writeFileSync(${JSON.stringify(pidFile)}, String(process.pid)); setTimeout(() => {}, 30000);\n`);
  const step = fakeStep("spawns-grandchild", `(node '${detach}' >/dev/null 2>&1 & echo $! > '${pidFile}')`);
  const first = await runFake(repo, [step], { t, aux, sharedDir, slots: 1, fresh: true });
  assert.equal(first.result.exitCode, 0);
  const pid = Number(fs.readFileSync(pidFile, "utf8"));
  assert.ok(pid > 0);
  // The grandchild is alive while a second gate takes the same single slot.
  assert.doesNotThrow(() => process.kill(pid, 0));
  const startedAt = Date.now();
  const second = await runFake(repo, [fakeStep("quick2", "true")], { t, aux, sharedDir, slots: 1, fresh: true });
  const elapsed = Date.now() - startedAt;
  assert.equal(second.result.exitCode, 0);
  assert.ok(elapsed < 4000, `slot lock leaked to grandchild (${elapsed} ms)`);
  const fds = fs.readdirSync(`/proc/${pid}/fd`).map((fd) => {
    try {
      return fs.readlinkSync(`/proc/${pid}/fd/${fd}`);
    } catch {
      return "";
    }
  });
  assert.ok(fds.every((target) => !target.includes(`${path.sep}shared${path.sep}`)), "grandchild holds a gate lock file");
  try {
    process.kill(pid, "SIGKILL");
  } catch {
    // gone
  }
});
