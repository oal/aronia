// Pure logic of scripts/gate.sh: the step table, selection, result keys, TRX checks and summaries.
import { createHash } from "node:crypto";
export const GATE_GLOBAL_ENV = {
  DOTNET_NOLOGO: "true", DOTNET_CLI_TELEMETRY_OPTOUT: "true", ContinuousIntegrationBuild: "true",
  MSBUILDDISABLENODEREUSE: "1", DOTNET_CLI_USE_MSBUILD_SERVER: "0",
};
// Caller variables allowed through to steps: Playwright caches and container names (not results).
export const ALLOWED_ENV = [
  "ARONIA_E2E_PLAYWRIGHT", "ARONIA_E2E_ADMIN_PLAYWRIGHT", "ARONIA_E2E_TESTING_PLAYWRIGHT",
  "ARONIA_E2E_RAZOR_PLAYWRIGHT", "ARONIA_ADMIN_DEMO_SHOTS_PLAYWRIGHT", "ARONIA_E2E_CONTAINER",
  "ARONIA_E2E_SYNC_CONTAINER", "ARONIA_E2E_TESTING_CONTAINER", "ARONIA_E2E_RAZOR_CONTAINER",
];
const ALLOWED_SET = new Set(ALLOWED_ENV);
const SCRUB = /^(ARONIA_|E2E_|STRESS_|UPGRADE_|CRASH_|LARGE_|SQLITE_|SECURITY_|REHEARSAL_|PERF_|GATE_|ASPIRE_|AGENT$|CLAUDE|CODEX|OPENCODE|T3_|HARNESS_)/;
const port = (env, offsets = [0]) => ({ env, offsets });
const templatePorts = [
  port("ARONIA_E2E_TPL_CMS_PORT", [0, 1]), port("ARONIA_E2E_TPL_WEB_PORT"),
  port("ARONIA_E2E_TPL_ASTRO_PORT", [0, 1]),
  port("ARONIA_E2E_TPL_DASHBOARD_PORT", [0, 4000, 5000, 10252, 10253, 10254, 10255]),
];
const TEMPLATE_COMMAND =
  'mkdir -p artifacts/gate/tools/aspire && { [ -x artifacts/gate/tools/aspire/aspire ] || dotnet tool install Aspire.Cli --version 13.6.5 --tool-path artifacts/gate/tools/aspire; } && ARONIA_E2E_ASPIRE="$PWD/artifacts/gate/tools/aspire/aspire" scripts/e2e-template.sh';
const TEST_PROJECTS = ["Aronia.Cli.IntegrationTests", "Aronia.Cli.Tests", "Aronia.Core.Tests", "Aronia.Generators.Tests",
  "Aronia.IntegrationTests", "Aronia.PropertyTests", "Aronia.Razor.Tests", "Aronia.Sqlite.Tests"];
const STORAGE_SUITES = ["Aronia.IntegrationTests", "Aronia.PropertyTests", "Aronia.Razor.Tests", "Aronia.Cli.IntegrationTests"];
const TEST_ENV = { ARONIA_TEST_STORAGE: null, ARONIA_PROPERTY_ITERATIONS: null, ARONIA_PROPERTY_SEED: null };

// One row helper: every step is a plain step depending on pnpm-build unless options say otherwise.
const row = (name, command, options = {}) => ({ name, command, deps: ["pnpm-build"], kind: "plain", env: {}, ...options });
const e2e = (name, script, portEnvs = [], extra = {}) => {
  const { env, ...rest } = extra;
  return row(`e2e-${name}`, `scripts/${script}`, {
    kind: "e2e", exclusive: true, script: `scripts/${script}`, ports: portEnvs.map((e) => (typeof e === "string" ? port(e) : e)),
    ...rest, env: { ARONIA_E2E_STORAGE: null, ...(env || {}) },
  });
};
const dotnetTest = (project, sqlite = false) =>
  row(`dotnet-test-${project}${sqlite ? "-sqlite" : ""}`, `dotnet test tests/${project} --no-build`, {
    kind: "dotnet-test", project, dotnetTest: true, propertySuite: project === "Aronia.PropertyTests",
    env: sqlite ? { ...TEST_ENV, ARONIA_TEST_STORAGE: "sqlite" } : { ...TEST_ENV },
  });

export const STEPS = [
  row("build", "dotnet restore Aronia.slnx --locked-mode && dotnet build Aronia.slnx --no-restore", { deps: [], kind: "prelude", alwaysRun: true, retryClr: true }),
  row("pnpm-install", "pnpm install --frozen-lockfile", { deps: ["build"], kind: "prelude", alwaysRun: true }),
  row("pnpm-build", "pnpm build", { deps: ["pnpm-install"], kind: "prelude", alwaysRun: true }),
  ...TEST_PROJECTS.map((p) => dotnetTest(p)),
  ...STORAGE_SUITES.map((p) => dotnetTest(p, true)),
  row("openapi-current",
    'ARONIA_UPDATE_SNAPSHOTS=1 dotnet test tests/Aronia.IntegrationTests --no-build --filter "FullyQualifiedName~OpenApiTests.The_committed_openapi_document_is_current|FullyQualifiedName~OpenApiTests.The_committed_query_api_document_is_current"',
    { kind: "check", dotnetTest: true, after: "git diff --exit-code -- docs/openapi/", env: { ...TEST_ENV } }),
  row("cli-reference-current",
    'ARONIA_UPDATE_SNAPSHOTS=1 dotnet test tests/Aronia.Cli.IntegrationTests --no-build --filter "FullyQualifiedName~DocsTests.The_CLI_reference_is_current|FullyQualifiedName~DocsTests.The_samples_skill_is_current"',
    { kind: "check", dotnetTest: true, after: "git diff --exit-code -- docs/reference/ samples/.claude/", env: { ...TEST_ENV } }),
  row("cli-aot-publish", "dotnet publish src/Aronia.Cli -c Release -r linux-x64 -p:PublishAot=true -warnaserror", { retryClr: true }),
  row("codegen-check", "cd samples && dotnet run --no-build --project ../src/Aronia.Cli -- codegen --check --text"),
  row("pnpm-test", "pnpm test"),
  row("storybook", "pnpm --filter @aronia-cms/admin build-storybook"),
  row("admin-demo-shots", "pnpm --filter @aronia-cms/admin build:demo && scripts/admin-demo-shots.sh"),
  row("gate-tests", "node --test scripts/gate.test.mjs", { deps: [] }),
  e2e("m1", "e2e-m1.sh", ["ARONIA_E2E_PG_PORT", "ARONIA_E2E_CMS_PORT", "ARONIA_E2E_WEB_PORT", "ARONIA_E2E_PROD_PORT",
    "ARONIA_E2E_PROD_WEB_PORT", "ARONIA_E2E_HOOK_PORT", "ARONIA_E2E_CACHE_PORT"]),
  e2e("mcp", "e2e-mcp.sh", ["ARONIA_E2E_MCP_PG_PORT", "ARONIA_E2E_MCP_CMS_PORT", "ARONIA_E2E_MCP_OIDC_PORT"]),
  e2e("admin", "e2e-admin.sh", ["ARONIA_E2E_ADMIN_PG_PORT", "ARONIA_E2E_ADMIN_CMS_PORT", "ARONIA_E2E_ADMIN_OIDC_PORT",
    "ARONIA_E2E_ADMIN_WEB_PORT", "ARONIA_E2E_ADMIN_MODEL_PORT"]),
  e2e("sync", "e2e-sync.sh", ["ARONIA_E2E_SYNC_PG_PORT", "ARONIA_E2E_SYNC_PROD_PORT", "ARONIA_E2E_SYNC_DEV_PORT", "ARONIA_E2E_SYNC_STAGING_PORT"]),
  e2e("testing", "e2e-testing.sh", ["ARONIA_E2E_TESTING_PG_PORT", "ARONIA_E2E_TESTING_CMS_PORT", "ARONIA_E2E_TESTING_WEB_PORT"]),
  e2e("razor", "e2e-razor.sh", ["ARONIA_E2E_RAZOR_PG_PORT", "ARONIA_E2E_RAZOR_PORT", "ARONIA_E2E_RAZOR_SITE_PORT", "ARONIA_E2E_RAZOR_WEB_PORT"]),
  e2e("cli-dist", "e2e-cli-dist.sh"),
  e2e("sqlite", "e2e-sqlite.sh", ["ARONIA_E2E_SQLITE_CMS_PORT", "ARONIA_E2E_SQLITE_OTHER_PORT", "ARONIA_E2E_SQLITE_WEB_PORT",
    "ARONIA_E2E_SQLITE_HOOK_PORT", "ARONIA_E2E_SQLITE_PG_PORT"]),
  e2e("efcore", "e2e-efcore.sh", ["ARONIA_E2E_EF_PG_PORT", "ARONIA_E2E_EF_CMS_PORT"]),
  e2e("template", "e2e-template.sh", [], { command: TEMPLATE_COMMAND, ports: templatePorts, nameLocks: ["e2e-template"] }),
  e2e("template-sqlite", "e2e-template.sh", [], {
    command: TEMPLATE_COMMAND, env: { ARONIA_E2E_STORAGE: "sqlite", ARONIA_E2E_TPL_ONLY: "razor" },
    ports: templatePorts, nameLocks: ["e2e-template"],
  }),
  e2e("aot", "e2e-aot.sh", ["ARONIA_E2E_AOT_PG_PORT", "ARONIA_E2E_AOT_CMS_PORT", "ARONIA_E2E_MCP_PG_PORT", "ARONIA_E2E_MCP_CMS_PORT",
    "ARONIA_E2E_MCP_OIDC_PORT", "ARONIA_E2E_ADMIN_PG_PORT", "ARONIA_E2E_ADMIN_CMS_PORT", "ARONIA_E2E_ADMIN_OIDC_PORT",
    "ARONIA_E2E_ADMIN_WEB_PORT", "ARONIA_E2E_ADMIN_MODEL_PORT"]),
  row("stress-load", "scripts/stress/stress.sh load", { kind: "e2e", exclusive: true, nightlyOnly: true, script: "scripts/stress/stress.sh",
    ports: [port("STRESS_PG_PORT"), port("STRESS_CMS_PORT"), port("STRESS_RECEIVER_PORT")] }),
  row("stress-upgrade", "scripts/stress/upgrade.sh", { kind: "e2e", exclusive: true, nightlyOnly: true, script: "scripts/stress/upgrade.sh",
    ports: [port("UPGRADE_PG_PORT"), port("UPGRADE_PORT")] }),
  row("stress-crash", "scripts/stress/crash.sh", { kind: "e2e", exclusive: true, nightlyOnly: true, script: "scripts/stress/crash.sh",
    ports: [port("ARONIA_CRASH_PG_PORT"), port("ARONIA_CRASH_PORT_A"), port("ARONIA_CRASH_PORT_B"), port("ARONIA_CRASH_PORT_C"),
      port("ARONIA_CRASH_RECEIVER_PORT")] }),
];

const DOCS_PROSE = /^(README|CONTRIBUTING|AGENTS|GLOSSARY)\.md$|^docs\/.+\.md$/;
const NOT_PROSE = /^docs\/(reference|openapi)\//;
const DOC_STEPS = new Set(["build", "pnpm-install", "pnpm-build", "dotnet-test-Aronia.Cli.IntegrationTests",
  "dotnet-test-Aronia.Razor.Tests", "dotnet-test-Aronia.Cli.IntegrationTests-sqlite", "dotnet-test-Aronia.Razor.Tests-sqlite"]);
export const effectiveStep = (step, { nightly = false } = {}) =>
  nightly && step.kind === "dotnet-test" ? { ...step, env: { ...step.env, ARONIA_PROPERTY_ITERATIONS: "300" } } : step;
const sortDeep = (v) => Array.isArray(v) ? v.map(sortDeep)
  : v && typeof v === "object" ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, sortDeep(v[k])])) : v;
export function stepDefinition(step, callerEnv = {}) {
  const env = { ...GATE_GLOBAL_ENV, ...step.env };
  for (const name of ALLOWED_ENV) env[name] = callerEnv[name] ?? null;
  return { command: step.command, ...(step.after ? { after: step.after } : {}), env: sortDeep(env) };
}
export function resultKey({ tree, name, definition, dotnet, node }) {
  return createHash("sha256").update(JSON.stringify(sortDeep({ tree, name, definition, versions: { dotnet, node } }))).digest("hex");
}
export function scrubEnvironment(callerEnv) {
  const env = {};
  for (const [k, v] of Object.entries(callerEnv)) if (v !== undefined && (ALLOWED_SET.has(k) || !SCRUB.test(k))) env[k] = v;
  return env;
}
export function environmentForStep(step, callerEnv, dynamic = {}) {
  const env = scrubEnvironment(callerEnv);
  Object.assign(env, GATE_GLOBAL_ENV);
  for (const [k, v] of Object.entries({ ...step.env, ...dynamic })) {
    if (v === null || v === undefined) delete env[k]; else env[k] = String(v);
  }
  return env;
}

/** Everything runs by default; only a complete docs-prose change omits steps that provably don't read docs. */
export function selectSteps({ changedFiles = [], all = false, nightly = false, only = null } = {}) {
  const byName = new Map(STEPS.map((s) => [s.name, s])), reasons = new Map();
  const add = (name, reason) => {
    if (!byName.has(name)) throw new Error(`unknown step '${name}'`);
    if (!reasons.has(name)) reasons.set(name, []);
    if (!reasons.get(name).includes(reason)) reasons.get(name).push(reason);
  };
  const addAll = (reason) => { for (const s of STEPS) if (!s.nightlyOnly || nightly) add(s.name, reason); };
  if (only) {
    for (const name of only.split(",").map((s) => s.trim()).filter(Boolean)) add(name, "--only");
    if (!reasons.size) throw new Error("--only needs at least one step name");
  } else if (nightly) addAll("--nightly");
  else if (all) addAll("--all");
  else if (!changedFiles.length) return { selected: [], excluded: [], mode: "none" };
  else {
    const files = changedFiles.map((f) => f.replaceAll("\\", "/"));
    const docsOnly = files.every((f) => DOCS_PROSE.test(f) && !NOT_PROSE.test(f));
    for (const s of STEPS) if (!s.nightlyOnly && (!docsOnly || DOC_STEPS.has(s.name))) {
      add(s.name, docsOnly ? "docs prose changed; this step reads docs or is its prerequisite" : "everything runs by default");
    }
  }
  let grew = true;
  while (grew) {
    grew = false;
    for (const name of [...reasons.keys()]) for (const dep of byName.get(name).deps) {
      if (!reasons.has(dep)) { add(dep, `needed by ${name}`); grew = true; }
    }
  }
  const order = new Map(STEPS.map((s, i) => [s.name, i]));
  const selected = [...reasons.keys()].sort((a, b) => order.get(a) - order.get(b))
    .map((name) => ({ step: effectiveStep(byName.get(name), { nightly }), reason: reasons.get(name).join("; ") }));
  const kept = new Set(selected.map((i) => i.step.name));
  const excluded = STEPS.filter((s) => !s.nightlyOnly && !kept.has(s.name))
    .map((s) => ({ name: s.name, reason: "docs prose only: this step does not read README/docs Markdown" }));
  return { selected, excluded, mode: only ? "only" : nightly ? "nightly" : all ? "all" : "changed" };
}

const decode = (t) => t.replaceAll("&quot;", '"').replaceAll("&apos;", "'").replaceAll("&lt;", "<").replaceAll("&gt;", ">").replaceAll("&amp;", "&");
const stripTags = (t) => decode(t.replace(/<[^>]+>/g, " ")).replace(/\s+/g, " ").trim();
const attrs = (text) => {
  const out = {};
  for (const m of text.matchAll(/([A-Za-z_:][\w:.-]*)="([^"]*)"/g)) out[m[1]] = decode(m[2]);
  return out;
};
export function parseTrx(xml) {
  const methods = new Map();
  for (const m of xml.matchAll(/<UnitTest\b([^>]*)>([\s\S]*?)<\/UnitTest>/g)) {
    const unit = attrs(m[1]), method = /<TestMethod\b([^>]*)/.exec(m[2]);
    if (unit.id && method) {
      const a = attrs(method[1]);
      if (a.className && a.name) methods.set(unit.id, `${a.className}.${a.name}`);
    }
  }
  const results = [];
  for (const m of xml.matchAll(/<UnitTestResult\b([^>]*?)(?:\/>|>([\s\S]*?)<\/UnitTestResult>)/g)) {
    const a = attrs(m[1]), body = m[2] || "", msg = /<Message>([\s\S]*?)<\/Message>/.exec(body), stdout = /<StdOut>([\s\S]*?)<\/StdOut>/.exec(body);
    results.push({
      name: a.testName || methods.get(a.testId) || a.testId || "unknown",
      fqn: methods.get(a.testId) || a.testName || a.testId || "unknown",
      outcome: (a.outcome || "unknown").toLowerCase(),
      message: stripTags([msg?.[1] || "", stdout?.[1] || ""].join(" ")),
    });
  }
  const summary = /<ResultSummary\b([^>]*)>([\s\S]*?)<\/ResultSummary>/.exec(xml);
  const countersMatch = /<Counters\b([^>]*)\/?>/.exec(summary?.[2] || xml), counters = {};
  if (countersMatch) for (const [k, v] of Object.entries(attrs(countersMatch[1]))) counters[k] = Number(v);
  const runInfos = [];
  for (const m of xml.matchAll(/<RunInfo\b([^>]*)>([\s\S]*?)<\/RunInfo>/g))
    runInfos.push({ outcome: (attrs(m[1]).outcome || "").toLowerCase(), text: stripTags(m[2]) });
  const failed = results.filter((r) => r.outcome === "failed"), allowed = new Set(["passed", "failed", "notexecuted", "skipped"]);
  return {
    total: results.length, passed: results.filter((r) => r.outcome === "passed").length, failed, results, counters,
    runInfos, resultOutcome: summary ? attrs(summary[1]).outcome || "" : "",
    badOutcomes: results.filter((r) => !allowed.has(r.outcome)).map((r) => r.outcome),
  };
}

/** The TRX must show a completed run whose only failures are individual tests. */
export function verifyTrx(xml, { exitCode }) {
  if (typeof xml !== "string" || !xml.trim()) return { ok: false, reason: "missing TRX" };
  const trx = parseTrx(xml);
  if (trx.total === 0 || trx.passed + trx.failed.length === 0) return { ok: false, reason: "TRX has no executed tests", trx };
  const failNotices = trx.runInfos.filter((i) => /\[FAIL\]$/.test(i.text));
  const runError = trx.runInfos.find((i) => {
    if (/fatal error|catastrophic failure|test process crashed/i.test(i.text)) return true;
    if (i.outcome === "info") return false;
    if (i.outcome === "warning" && /\[SKIP\]$/.test(i.text)) return false;
    if (/\[FAIL\]$/.test(i.text) && trx.failed.some((f) => i.text.includes(f.name))) return false;
    return true;
  });
  if (runError) return { ok: false, reason: `run-level error: ${runError.text || runError.outcome}`, trx };
  if (failNotices.length > trx.failed.length) return { ok: false, reason: "TRX has more failure notices than failed tests", trx };
  if (trx.badOutcomes.length) return { ok: false, reason: `unexpected test outcome(s): ${[...new Set(trx.badOutcomes)].join(", ")}`, trx };
  for (const k of ["error", "timeout", "aborted", "inconclusive", "disconnected", "passedButRunAborted", "notRunnable"])
    if ((trx.counters[k] || 0) > 0) return { ok: false, reason: `TRX counters show ${k}=${trx.counters[k]}`, trx };
  if (!["completed", "failed"].includes(trx.resultOutcome.toLowerCase()))
    return { ok: false, reason: `TRX run did not complete (${trx.resultOutcome || "no summary"})`, trx };
  if (exitCode === null || exitCode < 0 || exitCode >= 128)
    return { ok: false, reason: `test process crashed or was terminated (exit ${exitCode})`, trx };
  if (!trx.failed.length) {
    if (exitCode !== 0) return { ok: false, reason: `test command exited ${exitCode} without failed tests`, trx };
    if (trx.resultOutcome.toLowerCase() !== "completed") return { ok: false, reason: "TRX outcome is failed without failed tests", trx };
    return { ok: true, trx };
  }
  if (trx.resultOutcome.toLowerCase() !== "failed") return { ok: false, reason: "TRX has failed tests but is not marked failed", trx };
  if (exitCode === 0) return { ok: false, reason: "TRX has failed tests but the command exited 0", trx };
  return { ok: true, trx };
}
export const looksSeededSource = (s) => /using\s+CsCheck\b/.test(s) || /\bARONIA_[A-Z0-9_]*SEED\b/.test(s) || /\bnew\s+Random\s*\(/.test(s);
export function displayNameFilter(failed) {
  return failed.map((f) => {
    let tokens = [...new Set(String(f.name || "").split(/[^A-Za-z0-9_.]+/).filter(Boolean))];
    if (!tokens.length) tokens = [String(f.fqn || "").replace(/[^A-Za-z0-9_.]/g, "") || "test"];
    return `(${tokens.map((t) => `DisplayName~${t}`).join("&")})`;
  }).join("|");
}
export const looksSeededMessage = (m) => /\bseed\b/i.test(m) || /\bCsCheck\b/i.test(m);
export function summarize(rows) {
  if (!rows.length) return { exitCode: 0, lastLine: "No steps selected; nothing to run.", badSteps: [], flakyTests: [] };
  const badSteps = rows.filter((r) => r.result !== "passed" && r.result !== "flaky"), flakyTests = [];
  for (const r of rows) if (r.result === "flaky") for (const test of r.flakyTests || []) flakyTests.push({ step: r.name, test });
  const exitCode = badSteps.length ? 1 : 0;
  const lastLine = exitCode ? "FAILED" : flakyTests.length ? `PASSED with ${flakyTests.length} flaky test${flakyTests.length === 1 ? "" : "s"}` : "PASSED";
  return { exitCode, lastLine, badSteps, flakyTests };
}
export function formatSummaryTable(rows) {
  const notes = (r) => {
    const parts = [];
    if (r.result === "flaky") parts.push(`flaky: ${(r.flakyTests || []).join(", ")}`);
    if (r.result === "failed") parts.push(`${(r.failedTests || []).length ? `failed: ${r.failedTests.join(", ")}` : "failed"}${r.reason ? ` — ${r.reason}` : ""}`);
    if (r.result === "skipped") parts.push(`skipped: ${r.reason || "skipped"}`);
    if (r.reused && r.reusedFrom) parts.push(`reused: passed ${r.reusedFrom.when} in ${r.reusedFrom.where}`);
    return parts.join("; ");
  };
  const header = ["Step", "Result", "Queue (s)", "Run (s)", "Tests / notes", "Log"];
  const data = rows.map((r) => [r.name, r.reused ? "passed (reused)" : r.result,
    r.result === "skipped" || r.reused ? "-" : (r.queueSeconds ?? 0).toFixed(1),
    r.result === "skipped" || r.reused ? "-" : (r.runSeconds ?? 0).toFixed(1), notes(r), r.log || ""]);
  const widths = header.map((h, i) => Math.max(h.length, ...data.map((r) => String(r[i]).length)));
  const line = (cells) => cells.map((c, i) => String(c).padEnd(widths[i])).join("  ").trimEnd();
  return [line(header), widths.map((w) => "-".repeat(w)).join("  "), ...data.map(line)].join("\n");
}
