// Pure logic of scripts/gate.sh: the step table, path selection, result keys, ports and summaries.
// The process handling lives in scripts/gate.mjs, so this file can be tested without running anything.
import { createHash } from "node:crypto";

/** Environment every step runs with, matching .github/workflows/ci.yml. */
export const GATE_GLOBAL_ENV = {
  DOTNET_NOLOGO: "true",
  DOTNET_CLI_TELEMETRY_OPTOUT: "true",
  // MSBuild reads environment variables as properties: locked restores, deterministic builds, and a build error
  // (ARONIA) when a committed aronia.schema.json is stale.
  ContinuousIntegrationBuild: "true",
  MSBUILDDISABLENODEREUSE: "1",
  DOTNET_CLI_USE_MSBUILD_SERVER: "0",
};

const ALL = "ALL";
const port = (env, offsets = [0]) => ({ env, offsets });
const ports = (...envs) => envs.map((env) => port(env));
const templatePorts = [
  port("ARONIA_E2E_TPL_CMS_PORT", [0, 1]),
  port("ARONIA_E2E_TPL_WEB_PORT", [0]),
  port("ARONIA_E2E_TPL_ASTRO_PORT", [0, 1]),
  port("ARONIA_E2E_TPL_DASHBOARD_PORT", [0, 4000, 5000, 10252, 10253, 10254, 10255]),
];

const TEST_PROJECTS = [
  "Aronia.Cli.IntegrationTests",
  "Aronia.Cli.Tests",
  "Aronia.Core.Tests",
  "Aronia.Generators.Tests",
  "Aronia.IntegrationTests",
  "Aronia.PropertyTests",
  "Aronia.Razor.Tests",
  "Aronia.Sqlite.Tests",
];
const STORAGE_SUITES = [
  "Aronia.IntegrationTests",
  "Aronia.PropertyTests",
  "Aronia.Razor.Tests",
  "Aronia.Cli.IntegrationTests",
];
const TEST_ENV = { ARONIA_TEST_STORAGE: null, ARONIA_PROPERTY_ITERATIONS: null, ARONIA_PROPERTY_SEED: null };

function dotnetTestStep(project, { sqlite = false } = {}) {
  const step = {
    name: `dotnet-test-${project}${sqlite ? "-sqlite" : ""}`,
    command: `dotnet test tests/${project} --no-build`,
    deps: ["pnpm-build"],
    kind: "dotnet-test",
    project,
    property: project === "Aronia.PropertyTests",
    env: sqlite ? { ...TEST_ENV, ARONIA_TEST_STORAGE: "sqlite" } : { ...TEST_ENV },
    description: `tests/${project} (${sqlite ? "SQLite" : "Postgres"} storage)`,
  };
  return step;
}

const e2e = (name, script, extra = {}) => ({
  name: `e2e-${name}`,
  command: `scripts/${script}`,
  script: `scripts/${script}`,
  deps: ["pnpm-build"],
  kind: "e2e",
  exclusive: true,
  env: { ARONIA_E2E_STORAGE: null, ...(extra.env || {}) },
  ...extra,
});

const TEMPLATE_COMMAND =
  'mkdir -p artifacts/gate/tools/aspire && { [ -x artifacts/gate/tools/aspire/aspire ] || dotnet tool install Aspire.Cli --version 13.6.5 --tool-path artifacts/gate/tools/aspire; } && ARONIA_E2E_ASPIRE="$PWD/artifacts/gate/tools/aspire/aspire" scripts/e2e-template.sh';

/** Every step the gate knows. Order is plan order (dependencies before dependants). */
export const STEPS = [
  {
    name: "build",
    command: "dotnet restore Aronia.slnx --locked-mode && dotnet build Aronia.slnx --no-restore",
    deps: [],
    kind: "build",
    env: {},
    description: "restore locked and build the .NET solution with zero warnings",
  },
  {
    name: "pnpm-install",
    command: "pnpm install --frozen-lockfile",
    deps: ["build"],
    kind: "pnpm",
    env: {},
    description: "install the npm packages from the lockfile",
  },
  {
    name: "pnpm-build",
    command: "pnpm build",
    deps: ["pnpm-install"],
    kind: "pnpm",
    env: {},
    description: "build the npm packages and the sample front end",
  },
  ...TEST_PROJECTS.map((project) => dotnetTestStep(project)),
  ...STORAGE_SUITES.map((project) => dotnetTestStep(project, { sqlite: true })),
  {
    name: "openapi-current",
    command:
      'ARONIA_UPDATE_SNAPSHOTS=1 dotnet test tests/Aronia.IntegrationTests --no-build --filter "FullyQualifiedName~OpenApiTests.The_committed_openapi_document_is_current|FullyQualifiedName~OpenApiTests.The_committed_query_api_document_is_current" && git diff --exit-code -- docs/openapi/',
    deps: ["pnpm-build"],
    kind: "plain",
    env: { ...TEST_ENV },
    description: "the committed OpenAPI documents are current",
  },
  {
    name: "cli-reference-current",
    command:
      'ARONIA_UPDATE_SNAPSHOTS=1 dotnet test tests/Aronia.Cli.IntegrationTests --no-build --filter "FullyQualifiedName~DocsTests.The_CLI_reference_is_current|FullyQualifiedName~DocsTests.The_samples_skill_is_current" && git diff --exit-code -- docs/reference/ samples/.claude/',
    deps: ["pnpm-build"],
    kind: "plain",
    env: { ...TEST_ENV },
    description: "the CLI reference and the sample's skill are current",
  },
  {
    name: "cli-aot-publish",
    command: "dotnet publish src/Aronia.Cli -c Release -r linux-x64 -p:PublishAot=true -warnaserror",
    deps: ["pnpm-build"],
    kind: "plain",
    env: {},
    description: "the CLI publishes as native AOT without warnings",
  },
  {
    name: "codegen-check",
    command: "cd samples && dotnet run --no-build --project ../src/Aronia.Cli -- codegen --check --text",
    deps: ["pnpm-build"],
    kind: "plain",
    env: {},
    description: "the sample's generated TS types are current",
  },
  {
    name: "pnpm-test",
    command: "pnpm test",
    deps: ["pnpm-build"],
    kind: "pnpm",
    env: {},
    description: "test the npm packages and the sample front end",
  },
  {
    name: "storybook",
    command: "pnpm --filter @aronia-cms/admin build-storybook",
    deps: ["pnpm-build"],
    kind: "pnpm",
    env: {},
    description: "build the admin's Storybook",
  },
  {
    name: "admin-demo-shots",
    command: "pnpm --filter @aronia-cms/admin build:demo && scripts/admin-demo-shots.sh",
    deps: ["pnpm-build"],
    kind: "pnpm",
    env: {},
    description: "build the admin demonstration and capture its docs screenshots",
  },
  {
    name: "gate-tests",
    command: "node --test scripts/gate.test.mjs",
    deps: [],
    kind: "plain",
    env: {},
    description: "the gate's own tests",
  },
  e2e("m1", "e2e-m1.sh", {
    ports: ports(
      "ARONIA_E2E_PG_PORT",
      "ARONIA_E2E_CMS_PORT",
      "ARONIA_E2E_WEB_PORT",
      "ARONIA_E2E_PROD_PORT",
      "ARONIA_E2E_PROD_WEB_PORT",
      "ARONIA_E2E_HOOK_PORT",
      "ARONIA_E2E_CACHE_PORT",
    ),
    uniqueContainers: { ARONIA_E2E_CONTAINER: "aronia-e2e-m1-pg" },
  }),
  e2e("mcp", "e2e-mcp.sh", {
    ports: ports("ARONIA_E2E_MCP_PG_PORT", "ARONIA_E2E_MCP_CMS_PORT", "ARONIA_E2E_MCP_OIDC_PORT"),
  }),
  e2e("admin", "e2e-admin.sh", {
    ports: ports(
      "ARONIA_E2E_ADMIN_PG_PORT",
      "ARONIA_E2E_ADMIN_CMS_PORT",
      "ARONIA_E2E_ADMIN_OIDC_PORT",
      "ARONIA_E2E_ADMIN_WEB_PORT",
      "ARONIA_E2E_ADMIN_MODEL_PORT",
    ),
  }),
  e2e("sync", "e2e-sync.sh", {
    ports: ports("ARONIA_E2E_SYNC_PG_PORT", "ARONIA_E2E_SYNC_PROD_PORT", "ARONIA_E2E_SYNC_DEV_PORT", "ARONIA_E2E_SYNC_STAGING_PORT"),
    uniqueContainers: { ARONIA_E2E_SYNC_CONTAINER: "aronia-e2e-sync-pg" },
  }),
  e2e("testing", "e2e-testing.sh", {
    ports: ports("ARONIA_E2E_TESTING_PG_PORT", "ARONIA_E2E_TESTING_CMS_PORT", "ARONIA_E2E_TESTING_WEB_PORT"),
    uniqueContainers: { ARONIA_E2E_TESTING_CONTAINER: "aronia-e2e-testing-pg" },
  }),
  e2e("razor", "e2e-razor.sh", {
    ports: ports("ARONIA_E2E_RAZOR_PG_PORT", "ARONIA_E2E_RAZOR_PORT", "ARONIA_E2E_RAZOR_SITE_PORT", "ARONIA_E2E_RAZOR_WEB_PORT"),
    uniqueContainers: { ARONIA_E2E_RAZOR_CONTAINER: "aronia-e2e-razor-pg" },
  }),
  e2e("cli-dist", "e2e-cli-dist.sh"),
  e2e("sqlite", "e2e-sqlite.sh", {
    ports: ports(
      "ARONIA_E2E_SQLITE_CMS_PORT",
      "ARONIA_E2E_SQLITE_OTHER_PORT",
      "ARONIA_E2E_SQLITE_WEB_PORT",
      "ARONIA_E2E_SQLITE_HOOK_PORT",
      "ARONIA_E2E_SQLITE_PG_PORT",
    ),
  }),
  e2e("efcore", "e2e-efcore.sh", {
    ports: ports("ARONIA_E2E_EF_PG_PORT", "ARONIA_E2E_EF_CMS_PORT"),
  }),
  e2e("template", "e2e-template.sh", {
    command: TEMPLATE_COMMAND,
    ports: templatePorts,
    nameLocks: ["e2e-template"],
  }),
  e2e("template-sqlite", "e2e-template.sh", {
    command: TEMPLATE_COMMAND,
    script: "scripts/e2e-template.sh",
    env: { ARONIA_E2E_STORAGE: "sqlite", ARONIA_E2E_TPL_ONLY: "razor" },
    ports: templatePorts,
    nameLocks: ["e2e-template"],
  }),
  e2e("aot", "e2e-aot.sh", {
    ports: ports(
      "ARONIA_E2E_AOT_PG_PORT",
      "ARONIA_E2E_AOT_CMS_PORT",
      "ARONIA_E2E_MCP_PG_PORT",
      "ARONIA_E2E_MCP_CMS_PORT",
      "ARONIA_E2E_MCP_OIDC_PORT",
      "ARONIA_E2E_ADMIN_PG_PORT",
      "ARONIA_E2E_ADMIN_CMS_PORT",
      "ARONIA_E2E_ADMIN_OIDC_PORT",
      "ARONIA_E2E_ADMIN_WEB_PORT",
      "ARONIA_E2E_ADMIN_MODEL_PORT",
    ),
  }),
  // Nightly-only checks: .../stress.sh [load], upgrade.sh and crash.sh (each finishes unattended).
  {
    name: "stress-load",
    command: "scripts/stress/stress.sh load",
    script: "scripts/stress/stress.sh",
    deps: ["pnpm-build"],
    kind: "e2e",
    exclusive: true,
    nightlyOnly: true,
    env: {},
    ports: ports("STRESS_PG_PORT", "STRESS_CMS_PORT", "STRESS_RECEIVER_PORT"),
    description: "the load stress harness",
  },
  {
    name: "stress-upgrade",
    command: "scripts/stress/upgrade.sh",
    script: "scripts/stress/upgrade.sh",
    deps: ["pnpm-build"],
    kind: "e2e",
    exclusive: true,
    nightlyOnly: true,
    env: {},
    ports: ports("UPGRADE_PG_PORT", "UPGRADE_PORT"),
    description: "the upgrade-path harness",
  },
  {
    name: "stress-crash",
    command: "scripts/stress/crash.sh",
    script: "scripts/stress/crash.sh",
    deps: ["pnpm-build"],
    kind: "e2e",
    exclusive: true,
    nightlyOnly: true,
    env: {},
    ports: ports(
      "ARONIA_CRASH_PG_PORT",
      "ARONIA_CRASH_PORT_A",
      "ARONIA_CRASH_PORT_B",
      "ARONIA_CRASH_PORT_C",
      "ARONIA_CRASH_RECEIVER_PORT",
    ),
    description: "the crash and failure-injection harness",
  },
];

// The part of the table a path selection can name.
const STEP_NAMES = new Set(STEPS.map((step) => step.name));
const DOC_PROSE_STEPS = [
  "dotnet-test-Aronia.Cli.IntegrationTests",
  "dotnet-test-Aronia.Razor.Tests",
  "dotnet-test-Aronia.Cli.IntegrationTests-sqlite",
  "dotnet-test-Aronia.Razor.Tests-sqlite",
];

const PATH_RULES = [
  {
    name: "docs prose",
    match: (p) =>
      (/^docs\/.+\.md$/.test(p) && !p.startsWith("docs/reference/")) ||
      p === "README.md" ||
      p === "CONTRIBUTING.md" ||
      p === "AGENTS.md" ||
      p === "GLOSSARY.md",
    steps: DOC_PROSE_STEPS,
  },
  { name: "OpenAPI document", match: (p) => p.startsWith("docs/openapi/"), steps: ["openapi-current"] },
  {
    name: "CLI reference or sample skill",
    match: (p) => p.startsWith("docs/reference/") || p.startsWith("samples/.claude/"),
    steps: ["cli-reference-current"],
  },
  { name: "shared test project", match: (p) => /^tests\/(Aronia\.TestModel|Aronia\.TestStorage)\//.test(p), steps: ALL },
  { name: "shared fixture", match: (p) => p.startsWith("tests/fixtures/"), steps: ALL },
  ...TEST_PROJECTS.map((project) => ({
    name: `test project ${project}`,
    match: (p) => p.startsWith(`tests/${project}/`),
    steps: STEPS.filter((s) => s.kind === "dotnet-test" && s.project === project).map((s) => s.name),
  })),
  { name: "core, storage, build", match: (p) => p.startsWith("src/"), steps: ALL },
  { name: "sample", match: (p) => p.startsWith("samples/"), steps: ALL },
  { name: "template", match: (p) => p.startsWith("templates/"), steps: ["e2e-template", "e2e-template-sqlite"] },
  {
    name: "admin package",
    match: (p) => p.startsWith("packages/admin/"),
    steps: ["pnpm-test", "storybook", "admin-demo-shots", "e2e-admin", "e2e-aot"],
  },
  {
    name: "npm package",
    match: (p) => p.startsWith("packages/"),
    steps: [
      "pnpm-test",
      "e2e-m1",
      "e2e-admin",
      "e2e-testing",
      "e2e-razor",
      "e2e-sqlite",
      "e2e-aot",
      "e2e-template",
      "e2e-template-sqlite",
      "e2e-cli-dist",
    ],
  },
  { name: "gate", match: (p) => /^scripts\/gate(\.sh|\.mjs|-lib\.mjs|\.test\.mjs)$/.test(p), steps: ALL },
  { name: "embedded UI build", match: (p) => p === "scripts/build-embedded-ui.mjs", steps: ALL },
  { name: "workflow", match: (p) => p.startsWith(".github/"), steps: ALL },
  {
    name: "root build config",
    match: (p) =>
      /^Directory\.[^/]+$/.test(p) ||
      p === "global.json" ||
      p === "NuGet.config" ||
      p === "package.json" ||
      p === "pnpm-lock.yaml" ||
      p === "pnpm-workspace.yaml" ||
      /^tsconfig.*\.json$/.test(p) ||
      p === ".gitignore",
    steps: ALL,
  },
  {
    name: "e2e script",
    match: (p) => /^scripts\/e2e-[^/]+\.sh$/.test(p),
    stepsFor: (p) => STEPS.filter((s) => s.script === p).map((s) => s.name),
  },
  { name: "admin browser script", match: (p) => ["scripts/admin-e2e.mjs", "scripts/admin-shots.mjs", "scripts/assistant-model.mjs"].includes(p), steps: ["e2e-admin", "e2e-aot"] },
  { name: "admin demo shot script", match: (p) => /^scripts\/admin-demo-shots\.(sh|mjs)$/.test(p), steps: ["admin-demo-shots"] },
  { name: "MCP helper", match: (p) => p === "scripts/mcp-claude.mjs", steps: ["e2e-mcp", "e2e-admin", "e2e-aot"] },
  { name: "Razor E2E helper", match: (p) => p === "scripts/razor-e2e.mjs", steps: ["e2e-razor"] },
  { name: "EF Core E2E app", match: (p) => p.startsWith("scripts/e2e-efcore/"), steps: ["e2e-efcore"] },
  {
    name: "packaging script",
    match: (p) => /^scripts\/(pack|pack-cli-npm|pack-npm|packaging)\.mjs$/.test(p),
    steps: ["e2e-cli-dist", "e2e-template", "e2e-template-sqlite"],
  },
];

/** Step env for a run mode: nightly lengthens every .NET test suite's property rounds. */
export function effectiveStep(step, { nightly = false } = {}) {
  if (!nightly || step.kind !== "dotnet-test") return step;
  return { ...step, env: { ...step.env, ARONIA_PROPERTY_ITERATIONS: "300" } };
}

/** What a result is keyed by: the command and the environment that matter. */
export function stepDefinition(step) {
  const env = { ...GATE_GLOBAL_ENV, ...step.env };
  return { command: step.command, env: sortObject(env) };
}

function sortObject(value) {
  if (Array.isArray(value)) return value.map(sortObject);
  if (value && typeof value === "object") {
    return Object.fromEntries(Object.keys(value).sort().map((key) => [key, sortObject(value[key])]));
  }
  return value;
}

function stableStringify(value) {
  return JSON.stringify(sortObject(value));
}

/** Result key: content tree + step name + exact definition + the dotnet and node versions. */
export function resultKey({ tree, name, definition, dotnet, node }) {
  const text = stableStringify({ tree, name, definition, versions: { dotnet, node } });
  return createHash("sha256").update(text).digest("hex");
}

/** @returns {{selected: Array<{step: object, reasons: string[]}>, mode: string}} */
export function selectSteps({ changedFiles = [], all = false, nightly = false, only = null } = {}) {
  const byName = new Map(STEPS.map((step) => [step.name, step]));
  const reasons = new Map();
  const add = (name, reason) => {
    if (!byName.has(name)) throw new Error(`gate-lib: unknown step ${name}`);
    if (!reasons.has(name)) reasons.set(name, []);
    const list = reasons.get(name);
    if (!list.includes(reason)) list.push(reason);
  };
  const selectAll = (reason) => {
    for (const step of STEPS) if (!step.nightlyOnly) add(step.name, reason);
    if (nightly) for (const step of STEPS) if (step.nightlyOnly) add(step.name, reason);
  };

  let mode;
  if (only) {
    mode = "only";
    const names = only.split(",").map((s) => s.trim()).filter(Boolean);
    if (names.length === 0) throw new Error("--only needs at least one step name");
    for (const name of names) {
      if (!byName.has(name)) throw new Error(`unknown step '${name}' (try --plan, or one of: ${[...byName.keys()].join(", ")})`);
      add(name, "--only");
    }
  } else if (nightly) {
    mode = "nightly";
    selectAll("--nightly");
  } else if (all) {
    mode = "all";
    selectAll("--all");
  } else {
    mode = "changed";
    for (const file of changedFiles.map((f) => f.replaceAll("\\", "/"))) {
      const rule = PATH_RULES.find((r) => r.match(file));
      if (!rule) {
        selectAll(`unknown path ${file}`);
        continue;
      }
      const steps = rule.stepsFor ? rule.stepsFor(file) : rule.steps;
      if (steps === ALL) selectAll(`${rule.name}: ${file}`);
      else for (const name of steps) add(name, `${rule.name}: ${file}`);
    }
  }

  // Dependencies are always part of the run.
  let grew = true;
  while (grew) {
    grew = false;
    for (const name of [...reasons.keys()]) {
      for (const dep of byName.get(name).deps) {
        if (!reasons.has(dep)) {
          add(dep, `needed by ${name}`);
          grew = true;
        }
      }
    }
  }

  const order = new Map(STEPS.map((step, i) => [step.name, i]));
  const selected = [...reasons.keys()]
    .sort((a, b) => order.get(a) - order.get(b))
    .map((name) => ({ step: effectiveStep(byName.get(name), { nightly }), reasons: reasons.get(name) }));
  return { selected, mode };
}

/** All ports and their environment variables for a step, chosen below 32768 and distinct. */
export function planPortAssignment(families, rng = Math.random) {
  if (!families || families.length === 0) return { env: {}, ports: [] };
  for (let attempt = 0; attempt < 200; attempt++) {
    const used = new Set();
    const env = {};
    const chosen = [];
    let ok = true;
    for (const family of families) {
      const offsets = family.offsets ?? [0];
      const maxOffset = Math.max(...offsets);
      const lower = 10000;
      const upper = Math.min(32767 - maxOffset, 30000);
      if (upper < lower) throw new Error(`cannot choose port for ${family.env} with offsets ${offsets}`);
      const range = upper - lower + 1;
      let base = lower + Math.floor(rng() * range);
      let found = false;
      for (let step = 0; step < range; step++) {
        const candidate = lower + ((base - lower + step) % range);
        if (offsets.every((offset) => !used.has(candidate + offset))) {
          base = candidate;
          found = true;
          break;
        }
      }
      if (!found) {
        ok = false;
        break;
      }
      for (const offset of offsets) {
        const value = base + offset;
        if (value <= 0 || value >= 32768) {
          ok = false;
          break;
        }
        used.add(value);
        chosen.push(value);
      }
      if (!ok) break;
      env[family.env] = String(base);
    }
    if (ok) return { env, ports: chosen };
  }
  throw new Error("could not find a free set of ports below 32768");
}

function decodeXml(value) {
  return value
    .replaceAll("&quot;", '"')
    .replaceAll("&apos;", "'")
    .replaceAll("&lt;", "<")
    .replaceAll("&gt;", ">")
    .replaceAll("&amp;", "&");
}

function parseAttributes(text) {
  const attrs = {};
  for (const match of text.matchAll(/([A-Za-z_:][\w:.-]*)="([^"]*)"/g)) attrs[match[1]] = decodeXml(match[2]);
  return attrs;
}

/** Parse a VSTest TRX file: failed test names (fully qualified where available) and result count. */
export function parseTrx(xml) {
  const tests = new Map();
  for (const match of xml.matchAll(/<UnitTest\b([^>]*)>([\s\S]*?)<\/UnitTest>/g)) {
    const attrs = parseAttributes(match[1]);
    const method = /<TestMethod\b([^>]*)/.exec(match[2]);
    if (attrs.id && method) {
      const methodAttrs = parseAttributes(method[1]);
      if (methodAttrs.className && methodAttrs.name) {
        tests.set(attrs.id, `${methodAttrs.className}.${methodAttrs.name}`);
      }
    }
  }
  const failed = [];
  let total = 0;
  for (const match of xml.matchAll(/<UnitTestResult\b([^>]*?)\/?>/g)) {
    const attrs = parseAttributes(match[1]);
    total++;
    if ((attrs.outcome || "").toLowerCase() === "failed") {
      const name = (attrs.testId && tests.get(attrs.testId)) || attrs.testName || attrs.testId || "unknown";
      if (!failed.includes(name)) failed.push(name);
    }
  }
  return { failed, total };
}

/** Fallback for a run that failed before writing TRX: look for the runner's "Failed Name" lines. */
export function failedTestsFromLog(text) {
  const failed = [];
  for (const match of text.matchAll(/^\s+Failed\s+([^\s].*?)(?:\s+\[[^\]]*\])?\s*$/gm)) {
    const name = match[1].trim();
    if (name.startsWith("!")) continue;
    if (!failed.includes(name)) failed.push(name);
  }
  return failed;
}

/** Overall result, last line and flaky test list. */
export function summarize(rows) {
  const failedSteps = rows.filter((row) => row.result === "failed");
  const flaky = [];
  for (const row of rows) {
    if (row.result === "flaky") {
      for (const test of row.flakyTests || []) flaky.push({ step: row.name, test });
    }
  }
  const exitCode = failedSteps.length > 0 ? 1 : 0;
  const lastLine =
    exitCode !== 0
      ? "FAILED"
      : flaky.length > 0
        ? `PASSED with ${flaky.length} flaky test${flaky.length === 1 ? "" : "s"}`
        : "PASSED";
  return { exitCode, lastLine, failedSteps, flakyTests: flaky };
}

function displayResult(row) {
  if (row.result === "skipped") return "skipped";
  if (row.result === "passed" && row.reused) return "passed (reused)";
  return row.result;
}

/** The readable summary: one row per selected step. */
export function formatSummaryTable(rows) {
  const notes = (row) => {
    const parts = [];
    if (row.result === "flaky") parts.push(`flaky: ${(row.flakyTests || []).join(", ")}`);
    if (row.result === "failed") {
      if ((row.failedTests || []).length) parts.push(`failed: ${row.failedTests.join(", ")}`);
      else parts.push("failed");
    }
    if (row.result === "skipped" && row.reason) parts.push(`skipped: ${row.reason}`);
    if (row.reused && row.reusedFrom) {
      parts.push(`reused: passed ${row.reusedFrom.when} in ${row.reusedFrom.where}`);
    }
    return parts.join("; ");
  };
  const header = ["Step", "Result", "Queue (s)", "Run (s)", "Tests / notes", "Log"];
  const data = rows.map((row) => [
    row.name,
    displayResult(row),
    row.result === "skipped" || row.reused ? "-" : (row.queueSeconds ?? 0).toFixed(1),
    row.result === "skipped" || row.reused ? "-" : (row.runSeconds ?? 0).toFixed(1),
    notes(row),
    row.log || "",
  ]);
  const widths = header.map((h, i) => Math.max(h.length, ...data.map((r) => String(r[i]).length)));
  const line = (cells) => cells.map((cell, i) => String(cell).padEnd(widths[i])).join("  ").trimEnd();
  const lines = [line(header), widths.map((w) => "-".repeat(w)).join("  "), ...data.map(line)];
  return lines.join("\n");
}
