// Pure logic of scripts/gate.sh: step table, selection, environment, keys, TRX checks and summaries.
import { createHash } from "node:crypto";
export const GATE_GLOBAL_ENV = {
  DOTNET_NOLOGO: "true", DOTNET_CLI_TELEMETRY_OPTOUT: "true", ContinuousIntegrationBuild: "true",
  MSBUILDDISABLENODEREUSE: "1", DOTNET_CLI_USE_MSBUILD_SERVER: "0",
};
// Caller environment is an allow-list: tools need these; everything else (MSBuild properties, Aronia__*, test switches) is dropped.
const PLAYWRIGHT_ENV = ["ARONIA_E2E_PLAYWRIGHT", "ARONIA_E2E_ADMIN_PLAYWRIGHT", "ARONIA_E2E_TESTING_PLAYWRIGHT", "ARONIA_E2E_RAZOR_PLAYWRIGHT", "ARONIA_ADMIN_DEMO_SHOTS_PLAYWRIGHT"];
const CONTAINER_NAME_ENV = ["ARONIA_E2E_CONTAINER", "ARONIA_E2E_SYNC_CONTAINER", "ARONIA_E2E_TESTING_CONTAINER", "ARONIA_E2E_RAZOR_CONTAINER"];
const TEST_CONTAINER_ENV = ["ARONIA_TEST_POSTGRES", "ARONIA_TEST_POSTGRES_IMAGE", "ARONIA_TEST_PGVECTOR", "ARONIA_TEST_PGVECTOR_IMAGE", "ARONIA_TEST_HOST_NETWORK", "ARONIA_TEST_START_TIMEOUT", "ARONIA_TEST_MINIO_IMAGE", "ARONIA_TEST_AZURITE_IMAGE"];
const ALLOWED_ENV = new Set([
  "PATH", "HOME", "USER", "LOGNAME", "TERM", "TMPDIR", "DOTNET_ROOT", "NUGET_PACKAGES", "DOCKER_HOST",
  ...PLAYWRIGHT_ENV, ...CONTAINER_NAME_ENV, ...TEST_CONTAINER_ENV,
]);
const ALLOWED_PREFIX = [/^LANG$/, /^LC_/, /^XDG_/, /^DBUS_/, /^CONTAINER_/, /^TESTCONTAINERS_/, /^(https?|all|no)_proxy$/i];
const KEYED_ENV = new Set([...PLAYWRIGHT_ENV, ...TEST_CONTAINER_ENV, "DOTNET_ROOT", "NUGET_PACKAGES", "DOCKER_HOST"]);
const KEYED_PREFIX = [/^LANG$/, /^LC_/, /^CONTAINER_/, /^TESTCONTAINERS_/, /^ARONIA_TEST_/];
export const isAllowedEnv = (name) => ALLOWED_ENV.has(name) || ALLOWED_PREFIX.some((r) => r.test(name));
export const isKeyedEnv = (name) => KEYED_ENV.has(name) || KEYED_PREFIX.some((r) => r.test(name));

const port = (env, offsets = [0]) => ({ env, offsets });
const templatePorts = [
  port("ARONIA_E2E_TPL_CMS_PORT", [0, 1]), port("ARONIA_E2E_TPL_WEB_PORT"),
  port("ARONIA_E2E_TPL_ASTRO_PORT", [0, 1]),
  port("ARONIA_E2E_TPL_DASHBOARD_PORT", [0, 4000, 5000, 10252, 10253, 10254, 10255]),
];
// The packages the template's parts and the EF Core runs share. Its result is a folder in this worktree, so a pass kept from
// another one is no use: the step always runs, and packs unless the folder is this tree's (scripts/e2e-pack.sh --check).
const PACKED = "artifacts/e2e-pack", ASPIRE = "artifacts/gate/tools/aspire";
const PACK_COMMAND = `mkdir -p ${ASPIRE} && { [ -x ${ASPIRE}/aspire ] || dotnet tool install Aspire.Cli --version 13.6.5 --tool-path ${ASPIRE}; } `
  + `&& { scripts/e2e-pack.sh --check --npm ${PACKED} || scripts/e2e-pack.sh ${PACKED}; }`;
const TEMPLATE_COMMAND = `ARONIA_E2E_ASPIRE="$PWD/${ASPIRE}/aspire" ARONIA_E2E_PACKED="$PWD/${PACKED}" scripts/e2e-template.sh`;
/** The parts of e2e-template.sh (its PARTS; gate.test.mjs holds the two together) and their seconds. */
export const TEMPLATE_PARTS = { tanstack: 100, astro: 80, razor: 100, "blog-razor": 90, "blog-tanstack": 90, "blog-astro": 90, "blog-none": 40, package: 40 };
const TEMPLATE_STEPS = Object.keys(TEMPLATE_PARTS).map((part) => `e2e-template-${part}`);
const TEST_PROJECTS = ["Aronia.Cli.IntegrationTests", "Aronia.Cli.Tests", "Aronia.Core.Tests", "Aronia.Generators.Tests",
  "Aronia.IntegrationTests", "Aronia.PropertyTests", "Aronia.Razor.Tests", "Aronia.Sqlite.Tests"];
const STORAGE_SUITES = ["Aronia.IntegrationTests", "Aronia.PropertyTests", "Aronia.Razor.Tests", "Aronia.Cli.IntegrationTests"];
// Tests that hold something to a tight time bound carry [Trait("Timing", "true")]; a busy machine fails them for nothing.
// The suites leave them out, and a step of their own runs them one at a time, beside no other step of its gate.
const TIMING_SUITES = [["Aronia.Core.Tests"], ["Aronia.Cli.Tests"], ["Aronia.Sqlite.Tests"], ["Aronia.IntegrationTests"], ["Aronia.IntegrationTests", true]];
const hasTiming = (project) => TIMING_SUITES.some(([p]) => p === project);
const TEST_ENV = { ARONIA_TEST_STORAGE: null, ARONIA_PROPERTY_ITERATIONS: null, ARONIA_PROPERTY_SEED: null };

// About how long the plain steps take beside others, those of half a minute or more: the longest start first (seconds below).
export const PLAIN_SECONDS = {
  "dotnet-test-Aronia.IntegrationTests": 340, "dotnet-test-Aronia.PropertyTests": 230, "dotnet-test-Aronia.IntegrationTests-sqlite": 150,
  "dotnet-test-Aronia.Sqlite.Tests": 110, "dotnet-test-Aronia.Cli.IntegrationTests": 85, "dotnet-test-Aronia.PropertyTests-sqlite": 70, "pnpm-test": 70,
  "dotnet-test-Aronia.Cli.Tests": 45, "dotnet-test-Aronia.Core.Tests": 45, "dotnet-test-Aronia.Razor.Tests": 40, "admin-demo-shots": 30,
};
// One row helper: every step is a plain step depending on pnpm-build unless options say otherwise.
const row = (name, command, options = {}) => ({ name, command, deps: ["pnpm-build"], kind: "plain", env: {},
  ...(name in PLAIN_SECONDS ? { seconds: PLAIN_SECONDS[name] } : {}), ...options });
// An E2E step runs beside others (runsAlone below). One row is one line:
//   seconds  about how long it takes; the longest start first, a step others need counting theirs
//   browser  it drives headless Chromium: the `playwright` step installs that first
//   needs    other steps it needs (a packing step, say), beside the prelude
//   runs     the other scripts it runs, so that each of them is asked about ARONIA_E2E_PREBUILT too
export const e2eRow = (name, script, portEnvs = [], extra = {}) => {
  const { env, browser, needs = [], runs = [], ...rest } = extra;
  return row(`e2e-${name}`, `scripts/${script}`, {
    kind: "e2e", script: `scripts/${script}`, runs: [`scripts/${script}`, ...runs.map((r) => `scripts/${r}`)],
    ports: portEnvs.map((e) => (typeof e === "string" ? port(e) : e)), deps: ["pnpm-build", ...(browser ? ["playwright"] : []), ...needs],
    ...rest, env: { ARONIA_E2E_STORAGE: null, ARONIA_E2E_PREBUILT: "1", ...(env || {}) },
  });
};
const EFCORE_COMMAND = `ARONIA_E2E_PACKED="$PWD/${PACKED}" scripts/e2e-efcore.sh`;
const templateRow = (name, part, seconds, env = {}) => e2eRow(`template-${name}`, "e2e-template.sh", [],
  { seconds, browser: true, needs: ["e2e-pack"], command: TEMPLATE_COMMAND, ports: templatePorts, env: { ARONIA_E2E_TPL_ONLY: part, ...env } });
// The version every script that installs playwright-core pins (gate.test.mjs holds them to it).
export const PLAYWRIGHT_VERSION = "1.65.0";
const MCP_PORTS = ["ARONIA_E2E_MCP_PG_PORT", "ARONIA_E2E_MCP_CMS_PORT", "ARONIA_E2E_MCP_OIDC_PORT"];
const ADMIN_PORTS = ["ARONIA_E2E_ADMIN_PG_PORT", "ARONIA_E2E_ADMIN_CMS_PORT", "ARONIA_E2E_ADMIN_OIDC_PORT",
  "ARONIA_E2E_ADMIN_WEB_PORT", "ARONIA_E2E_ADMIN_MODEL_PORT"];
/**
 * The parts of e2e-admin.sh (E2E_PARTS in admin-shots.mjs; gate.test.mjs holds the two together) and their seconds. Nightly,
 * e2e-aot.sh runs the script whole, which writes the same screenshots (artifacts/admin-shots): it takes all their name locks.
 */
export const ADMIN_PARTS = { story: 180, article: 190, content: 180, people: 180, changesets: 180, fields: 190 };
const ADMIN_STEPS = Object.keys(ADMIN_PARTS).map((part) => `e2e-admin-${part}`);
const dotnetTest = (project, sqlite = false) =>
  row(`dotnet-test-${project}${sqlite ? "-sqlite" : ""}`, `dotnet test tests/${project} --no-build`, {
    kind: "dotnet-test", project, dotnetTest: true, propertySuite: project === "Aronia.PropertyTests",
    env: sqlite ? { ...TEST_ENV, ARONIA_TEST_STORAGE: "sqlite" } : { ...TEST_ENV },
    ...(hasTiming(project) ? { filter: "Timing!=true" } : {}),
  });
const timingTest = (project, sqlite = false) => {
  const suite = dotnetTest(project, sqlite);
  return { ...suite, name: suite.name.replace("dotnet-test-", "timing-"), filter: "Timing=true", timing: true,
    exclusive: true, runSettings: "xUnit.MaxParallelThreads=1" };
};
export const TIMING_PACKAGES = ["@aronia-cms/admin", "@aronia-cms/astro", "@aronia-cms/client", "@aronia-cms/preview", "@aronia-cms/richtext", "@aronia-cms/tanstack-start"];
// The AOT publish has folders of its own: its restore would rewrite files in src/ that steps beside it read.
const CLI_AOT = "artifacts/e2e-build/cli-aot";
const NATIVE_CLI = `${CLI_AOT}/obj/Aronia.Cli/release_linux-x64/native`;

export const STEPS = [
  row("build", "dotnet restore Aronia.slnx --locked-mode && dotnet build Aronia.slnx --no-restore", { deps: [], kind: "prelude", alwaysRun: true, retryClr: true }),
  row("pnpm-install", "pnpm install --frozen-lockfile", { deps: ["build"], kind: "prelude", alwaysRun: true }),
  row("pnpm-build", "pnpm build", { deps: ["pnpm-install"], kind: "prelude", alwaysRun: true }),
  // Once, before the steps that would otherwise install into the user's cache at the same time.
  row("playwright", `source scripts/prebuilt.sh && e2e_playwright "\${XDG_CACHE_HOME:-$HOME/.cache}/aronia/playwright" ${PLAYWRIGHT_VERSION}`,
    { kind: "prelude", alwaysRun: true }),
  ...TEST_PROJECTS.map((p) => dotnetTest(p)),
  ...STORAGE_SUITES.map((p) => dotnetTest(p, true)),
  row("openapi-current",
    'dotnet test tests/Aronia.IntegrationTests --no-build --filter "FullyQualifiedName~OpenApiTests.The_committed_openapi_document_is_current|FullyQualifiedName~OpenApiTests.The_committed_query_api_document_is_current"',
    { kind: "check", dotnetTest: true, requiredTests: ["OpenApiTests.The_committed_openapi_document_is_current", "OpenApiTests.The_committed_query_api_document_is_current"],
      after: "git diff --exit-code -- docs/openapi/", env: { ...TEST_ENV } }),
  row("cli-reference-current",
    'dotnet test tests/Aronia.Cli.IntegrationTests --no-build --filter "FullyQualifiedName~DocsTests.The_CLI_reference_is_current|FullyQualifiedName~DocsTests.The_samples_skill_is_current"',
    { kind: "check", dotnetTest: true, requiredTests: ["DocsTests.The_CLI_reference_is_current", "DocsTests.The_samples_skill_is_current"],
      after: "git diff --exit-code -- docs/reference/ samples/.claude/", env: { ...TEST_ENV } }),
  row("cli-aot-publish", `rm -rf ${NATIVE_CLI} && dotnet publish src/Aronia.Cli -c Release -r linux-x64 -p:PublishAot=true -warnaserror --artifacts-path ${CLI_AOT}`, { retryClr: true }),
  row("codegen-check", "cd samples && dotnet run --no-build --project ../src/Aronia.Cli -- codegen --check --text"),
  // Vitest's timing tests have [timing] in their names; pnpm hands the pattern to each project's vitest, and goes on past a project that fails.
  row("pnpm-test", "pnpm -r --no-bail test -t '^(?!.*\\[timing\\])'", { deps: ["pnpm-build", "playwright"] }),
  row("storybook", "pnpm --filter @aronia-cms/admin build-storybook"),
  row("admin-demo-shots", "pnpm --filter @aronia-cms/admin build:demo && scripts/admin-demo-shots.sh", { deps: ["pnpm-build", "playwright"] }),
  row("gate-tests", "node --test scripts/gate.test.mjs scripts/coverage.test.mjs scripts/import-docs.test.mjs", { deps: [] }),
  ...TIMING_SUITES.map(([p, sqlite]) => timingTest(p, sqlite)),
  // Only the files that have such a test: loading the others takes most of the time. No file at all is an error.
  row("timing-npm", TIMING_PACKAGES.map((p) => `(cd packages/${p.split("/")[1]} && files=$(grep -rlF '[timing]' test src --include='*.test.*') && pnpm exec vitest run --no-file-parallelism -t '\\[timing\\]' $files)`).join(" && "),
    { timing: true, exclusive: true, retryFlaky: true }),
  e2eRow("m1", "e2e-m1.sh", ["ARONIA_E2E_PG_PORT", "ARONIA_E2E_CMS_PORT", "ARONIA_E2E_WEB_PORT", "ARONIA_E2E_PROD_PORT",
    "ARONIA_E2E_PROD_WEB_PORT", "ARONIA_E2E_HOOK_PORT", "ARONIA_E2E_CACHE_PORT"], { seconds: 100, browser: true }),
  e2eRow("mcp", "e2e-mcp.sh", MCP_PORTS, { seconds: 30 }),
  ...Object.entries(ADMIN_PARTS).map(([part, seconds]) => e2eRow(`admin-${part}`, "e2e-admin.sh", ADMIN_PORTS,
    { seconds, browser: true, env: { ARONIA_E2E_ADMIN_SHARD: part }, nameLocks: [`e2e-admin-${part}`] })),
  e2eRow("sync", "e2e-sync.sh", ["ARONIA_E2E_SYNC_PG_PORT", "ARONIA_E2E_SYNC_PROD_PORT", "ARONIA_E2E_SYNC_DEV_PORT", "ARONIA_E2E_SYNC_STAGING_PORT"], { seconds: 90 }),
  e2eRow("testing", "e2e-testing.sh", ["ARONIA_E2E_TESTING_PG_PORT", "ARONIA_E2E_TESTING_CMS_PORT", "ARONIA_E2E_TESTING_WEB_PORT"], { seconds: 50, browser: true }),
  e2eRow("razor", "e2e-razor.sh", ["ARONIA_E2E_RAZOR_PG_PORT", "ARONIA_E2E_RAZOR_PORT", "ARONIA_E2E_RAZOR_SITE_PORT", "ARONIA_E2E_RAZOR_WEB_PORT"], { seconds: 200, browser: true }),
  e2eRow("cli-dist", "e2e-cli-dist.sh", [], { seconds: 45 }),
  e2eRow("sqlite", "e2e-sqlite.sh", ["ARONIA_E2E_SQLITE_CMS_PORT", "ARONIA_E2E_SQLITE_OTHER_PORT", "ARONIA_E2E_SQLITE_WEB_PORT",
    "ARONIA_E2E_SQLITE_HOOK_PORT", "ARONIA_E2E_SQLITE_PG_PORT"], { seconds: 100 }),
  e2eRow("pack", "e2e-pack.sh", [], { seconds: 40, command: PACK_COMMAND, alwaysRun: true, retryClr: true }),
  e2eRow("efcore", "e2e-efcore.sh", ["ARONIA_E2E_EF_PG_PORT", "ARONIA_E2E_EF_CMS_PORT"], { seconds: 110, needs: ["e2e-pack"], command: EFCORE_COMMAND }),
  e2eRow("efcore-sqlite", "e2e-efcore.sh", ["ARONIA_E2E_EF_SQLITE_CMS_PORT"],
    { seconds: 110, needs: ["e2e-pack"], command: EFCORE_COMMAND, env: { ARONIA_E2E_STORAGE: "sqlite" } }),
  ...Object.entries(TEMPLATE_PARTS).map(([part, seconds]) => templateRow(part, part, seconds)),
  templateRow("sqlite", "razor", 100, { ARONIA_E2E_STORAGE: "sqlite" }),
  // The admin's browser run on the native binary is nightly's (effectiveStep).
  e2eRow("aot", "e2e-aot.sh", ["ARONIA_E2E_AOT_PG_PORT", "ARONIA_E2E_AOT_CMS_PORT", "ARONIA_E2E_AOT_PACKAGE_PORT", ...MCP_PORTS, ...ADMIN_PORTS], {
    seconds: 250, browser: true, runs: ["e2e-mcp.sh"], env: { ARONIA_E2E_AOT_ADMIN: "0" },
    nightly: { env: { ARONIA_E2E_AOT_ADMIN: "1" }, runs: ["scripts/e2e-admin.sh"], nameLocks: ADMIN_STEPS },
    nightlyPart: "e2e-aot's admin browser run",
  }),
  row("stress-load", "scripts/stress/stress.sh load", { kind: "e2e", exclusive: true, nightlyOnly: true, script: "scripts/stress/stress.sh",
    ports: [port("STRESS_PG_PORT"), port("STRESS_CMS_PORT"), port("STRESS_RECEIVER_PORT")] }),
  row("stress-upgrade", "scripts/stress/upgrade.sh", { kind: "e2e", exclusive: true, nightlyOnly: true, script: "scripts/stress/upgrade.sh",
    ports: [port("UPGRADE_PG_PORT"), port("UPGRADE_PORT")] }),
  row("stress-crash", "scripts/stress/crash.sh", { kind: "e2e", exclusive: true, nightlyOnly: true, script: "scripts/stress/crash.sh",
    ports: [port("ARONIA_CRASH_PG_PORT"), port("ARONIA_CRASH_PORT_A"), port("ARONIA_CRASH_PORT_B"), port("ARONIA_CRASH_PORT_C"), port("ARONIA_CRASH_RECEIVER_PORT")] }),
];
export { NATIVE_CLI };

const ALL_STEP_NAMES = STEPS.map((s) => s.name);
/** Nightly's steps: a batch runs one only when a path row names it, for a change to what the step tests. A release's --all runs them. */
export const NIGHTLY_STEPS = new Set([
  "dotnet-test-Aronia.PropertyTests", ...STEPS.filter((s) => s.timing).map((s) => s.name), "admin-demo-shots", "cli-aot-publish", "e2e-cli-dist",
  "e2e-pack", "e2e-efcore", "e2e-efcore-sqlite", ...TEMPLATE_STEPS, "e2e-template-sqlite", "e2e-aot",
]);
/** What nightly leaves out on GitHub's runners (.github/workflows/ci.yml), whose speed varies: these hold something to a time. */
export const NOT_ON_ACTIONS = new Set([...STEPS.filter((s) => s.timing).map((s) => s.name), "stress-load"]);
/** Where a step a gate leaves out runs next. */
export const leftTo = (name) => (!NOT_ON_ACTIONS.has(name) ? "nightly" : name === "stress-load" ? "a run by hand" : "a release");
/** Nightly's jobs there, each on a machine of its own. A step is in exactly one of them, or in NOT_ON_ACTIONS. */
export const NIGHTLY_JOBS = {
  postgres: ["dotnet-test-Aronia.IntegrationTests"],
  sqlite: ["dotnet-test-Aronia.IntegrationTests-sqlite"],
  properties: ["dotnet-test-Aronia.PropertyTests"],
  "properties-sqlite": ["dotnet-test-Aronia.PropertyTests-sqlite"],
  cli: ["dotnet-test-Aronia.Cli.IntegrationTests"],
  "cli-sqlite": ["dotnet-test-Aronia.Cli.IntegrationTests-sqlite"],
  units: ["dotnet-test-Aronia.Core.Tests", "dotnet-test-Aronia.Cli.Tests", "dotnet-test-Aronia.Generators.Tests", "dotnet-test-Aronia.Sqlite.Tests",
    "dotnet-test-Aronia.Razor.Tests", "dotnet-test-Aronia.Razor.Tests-sqlite", "openapi-current", "cli-reference-current", "codegen-check", "gate-tests"],
  npm: ["pnpm-test", "storybook", "admin-demo-shots", "cli-aot-publish", "e2e-cli-dist"],
  "admin-1": ["e2e-admin-story", "e2e-admin-article", "e2e-admin-content"],
  "admin-2": ["e2e-admin-people", "e2e-admin-changesets", "e2e-admin-fields"],
  sites: ["e2e-m1", "e2e-mcp", "e2e-sync", "e2e-testing", "e2e-razor"],
  storage: ["e2e-sqlite", "e2e-efcore", "e2e-efcore-sqlite"],
  template: ["e2e-template-tanstack", "e2e-template-astro", "e2e-template-razor", "e2e-template-package", "e2e-template-sqlite"],
  blog: ["e2e-template-blog-razor", "e2e-template-blog-tanstack", "e2e-template-blog-astro", "e2e-template-blog-none"],
  aot: ["e2e-aot"],
  stress: ["stress-upgrade", "stress-crash"],
};
const BASE_STEPS = [
  "build", "pnpm-install", "pnpm-build",
  ...STEPS.filter((s) => s.kind === "dotnet-test" && !NIGHTLY_STEPS.has(s.name)).map((s) => s.name),
  "openapi-current", "cli-reference-current", "codegen-check", "pnpm-test", "e2e-m1", "gate-tests",
];
// Path rows are data: each row is [path regex, extra steps, label]. The union of all matching rows is added to the base.
// A row names one of NIGHTLY_STEPS only when the path is what that step tests, not merely something it uses.
export const SELECTION_ROWS = [
  [/^src\/Aronia\.(Core|AspNetCore|Abstractions|Generators|GraphQL)\//, ["e2e-sqlite", "e2e-mcp"], "core/server changes"],
  [/^src\/Aronia\.Core\/Sync\//, ["e2e-sync"], "sync"],
  [/^src\/Aronia\.Core\/(Hosting\/EnvironmentState\.cs|Media\/BlobStore\.cs)$/, ["e2e-sync"], "environment state and blobs"],
  [/^src\/Aronia\.Postgres\//, ["e2e-sync", "dotnet-test-Aronia.PropertyTests"], "Postgres"],
  [/^src\/Aronia\.Sqlite\//, ["e2e-sqlite"], "SQLite"],
  [/^src\/Aronia\.(Identity|Mcp)\//, ["e2e-mcp", ...ADMIN_STEPS], "identity/MCP"],
  [/^src\/Aronia\.(Admin(?:\.Demo)?|Assistant)\//, [...ADMIN_STEPS], "admin/assistant"],
  [/^packages\/admin\//, [...ADMIN_STEPS], "admin package"],
  [/^packages\/admin-extensions\//, [...ADMIN_STEPS], "admin extensions package"],
  [/^packages\/forms-admin\//, [...ADMIN_STEPS], "Forms admin extension package"],
  [/^(packages\/admin\/demo|src\/Aronia\.Admin\.Demo)\//, ["admin-demo-shots"], "admin demonstration"],
  [/^packages\/(preview|client|react|richtext|tanstack-start)\//, [...ADMIN_STEPS, "e2e-razor", "e2e-testing"], "shared front-end packages"],
  [/^packages\/forms\//, ["e2e-razor", "e2e-testing"], "forms package"],
  [/^packages\/astro\//, ["e2e-template-astro", "e2e-template-blog-astro"], "Astro, which only the starters run"],
  [/^(templates\/|src\/Aronia\.Aspire\.Hosting\/)/, [...TEMPLATE_STEPS, "e2e-template-sqlite"], "template/Aspire"],
  [/^packages\/testing\//, ["e2e-testing"], "testing package"],
  [/^(src\/Aronia\.Razor[^/]*\/|packages\/razor\/)/, ["e2e-razor"], "Razor"],
  [/^src\/Aronia\.EntityFrameworkCore\//, ["e2e-efcore", "e2e-efcore-sqlite"], "EF Core"],
  [/^src\/Aronia\.EntityFrameworkCore\.Postgres\//, ["e2e-efcore"], "EF Core on Postgres"],
  [/^src\/Aronia\.EntityFrameworkCore\.Sqlite\//, ["e2e-efcore-sqlite"], "EF Core on SQLite"],
  [/^src\/Aronia\.Cli\//, ["cli-aot-publish", "e2e-mcp", "e2e-sync"], "CLI"],
  [/^(packages\/aronia-cms|packaging)\//, ["e2e-cli-dist"], "CLI packaging"],
  [/^samples\//, [...ADMIN_STEPS, "e2e-razor", "e2e-testing", "e2e-sqlite"], "samples"],
  [/^src\/Aronia\.Forms\//, [...ADMIN_STEPS], "forms package, with its section in the admin"],
  [/^src\/Aronia\.Forms\.Razor\//, ["e2e-razor"], "forms Razor package"],
  [/^src\/Aronia\.(Statistics|Search\.Vector|Blobs\.[^/]+|Media\.[^/]+|Testing)\//, [], "no extra E2E"],
  [/^src\/Aronia\//, [], "metapackage"],
  [/^tests\/Aronia\.PropertyTests\//, ["dotnet-test-Aronia.PropertyTests"], "property suite"],
  [/^tests\/Aronia\.PackageModel(\.Host)?\//, ["e2e-aot"], "the host e2e-aot publishes"],
  [/^tests\//, [], "tests"],
  [/^(docs|\.claude|\.github|deploy)\//, [], "docs, skills, workflows and deployment"],
  [/^scripts\/(perf|stress)\//, [], "measuring and stress scripts"],
  [/^scripts\/coverage\.(sh|xml|mjs|test\.mjs)$/, [], "coverage script"],
  [/^scripts\/e2e-m1\.sh$/, ["e2e-m1"], "e2e-m1"],
  [/^scripts\/e2e-mcp\.sh$/, ["e2e-mcp", "e2e-aot"], "e2e-mcp (used by e2e-aot)"],
  [/^scripts\/e2e-admin\.sh$/, [...ADMIN_STEPS, "e2e-aot"], "e2e-admin (used by e2e-aot)"],
  [/^scripts\/e2e-sync\.sh$/, ["e2e-sync"], "e2e-sync"],
  [/^scripts\/e2e-sqlite\.sh$/, ["e2e-sqlite"], "e2e-sqlite"],
  [/^scripts\/e2e-testing\.sh$/, ["e2e-testing"], "e2e-testing"],
  [/^scripts\/e2e-razor\.sh$/, ["e2e-razor"], "e2e-razor"],
  [/^scripts\/e2e-cli-dist\.sh$/, ["e2e-cli-dist"], "e2e-cli-dist"],
  [/^scripts\/e2e-efcore\.sh$|^scripts\/e2e-efcore\//, ["e2e-efcore", "e2e-efcore-sqlite"], "e2e-efcore"],
  [/^scripts\/e2e-template\.sh$/, [...TEMPLATE_STEPS, "e2e-template-sqlite"], "e2e-template"],
  [/^scripts\/e2e-aot\.sh$/, ["e2e-aot"], "e2e-aot"],
  [/^scripts\/mcp-claude\.mjs$/, ["e2e-mcp", ...ADMIN_STEPS, "e2e-aot"], "MCP helper"],
  [/^scripts\/(admin-e2e|admin-shots|assistant-model)\.mjs$/, [...ADMIN_STEPS, "e2e-aot"], "admin E2E helper"],
  [/^scripts\/m1-forms-e2e\.mjs$/, [], "e2e-m1 forms helper"],
  [/^scripts\/quiet\.mjs$/, ["e2e-m1", ...ADMIN_STEPS, "e2e-razor", ...TEMPLATE_STEPS, "e2e-template-sqlite", "e2e-aot"], "quiet network helper"],
  [/^scripts\/razor-e2e\.mjs$/, ["e2e-razor"], "Razor E2E helper"],
  [/^scripts\/site-browser\.mjs$/, ["e2e-razor", ...TEMPLATE_STEPS, "e2e-template-sqlite"], "site browser helper"],
  [/^scripts\/pack-cli-npm\.mjs$/, ["e2e-cli-dist"], "CLI packaging helper"],
  [/^scripts\/e2e-pack\.sh$/, [...TEMPLATE_STEPS, "e2e-template-sqlite", "e2e-efcore", "e2e-efcore-sqlite"], "E2E packing"],
  [/^scripts\/pack-npm\.mjs$/, ["e2e-cli-dist", ...TEMPLATE_STEPS, "e2e-template-sqlite"], "npm packaging helper"],
  [/^scripts\/packaging\.mjs$/, ["e2e-cli-dist"], "packaging helper"],
  [/^scripts\/(build-retry|prebuilt)\.sh$/, ["e2e-m1", "e2e-mcp", ...ADMIN_STEPS, "e2e-sync", "e2e-testing", "e2e-razor", "e2e-cli-dist",
    "e2e-sqlite", "e2e-efcore", "e2e-efcore-sqlite", ...TEMPLATE_STEPS, "e2e-template-sqlite", "e2e-aot"], "E2E shell helpers"],
  [/^scripts\/admin-demo-shots\.(sh|mjs)$/, ["admin-demo-shots"], "demo shots helper"],
];
export const isEverythingPath = (p) => /^(Directory\.[^/]+|global\.json|nuget\.config|[^/]+\.slnx|pnpm-lock\.yaml|pnpm-workspace\.yaml|package\.json|tsconfig\.base\.json|src\/EmbeddedUi\.targets|scripts\/build-embedded-ui\.mjs|scripts\/gate.*)$/i.test(p);
const DOCS_PROSE = /^(README|CONTRIBUTING|GLOSSARY)\.md$|(^|\/)AGENTS\.md$|^docs\/.+\.md$/;
const NOT_PROSE = /^docs\/(reference|openapi)\//;
const DOC_STEPS = new Set(["build", "pnpm-install", "pnpm-build", "dotnet-test-Aronia.Cli.IntegrationTests",
  "dotnet-test-Aronia.Razor.Tests", "dotnet-test-Aronia.Cli.IntegrationTests-sqlite", "dotnet-test-Aronia.Razor.Tests-sqlite"]);
const ADMIN_USES = /^packages\/(admin|admin-extensions|forms-admin|client|react|richtext|preview)\//;
/** What nightly adds to a step: longer property runs, and the parts a row keeps for it (`nightly`). Applying it twice gives the same. */
export function effectiveStep(step, { nightly = false } = {}) {
  if (!nightly) return step;
  if (step.kind === "dotnet-test") return { ...step, env: { ...step.env, ARONIA_PROPERTY_ITERATIONS: "300" } };
  if (!step.nightly) return step;
  const { env = {}, runs = [], nameLocks = [] } = step.nightly;
  const union = (a, b) => [...new Set([...(a || []), ...b])];
  return { ...step, env: { ...step.env, ...env }, runs: union(step.runs, runs), nameLocks: union(step.nameLocks, nameLocks), nightlyPart: null, nightly: null };
}
// A script shares the tree once it reads ARONIA_E2E_PREBUILT, itself or through scripts/prebuilt.sh.
const READS_PREBUILT = /\$\{?ARONIA_E2E_PREBUILT\b|^source "\$ROOT\/scripts\/prebuilt\.sh"/m;
/**
 * Why a step must not run beside another of its gate, or null: it times something (`exclusive`), or it is an E2E script that would
 * still build into the tree the others read.
 */
export function runsAlone(step, readFile) {
  if (step.exclusive) return "exclusive";
  if (step.kind !== "e2e") return null;
  const builds = (step.runs || []).find((file) => !READS_PREBUILT.test(readFile(file)));
  return builds ? `${builds} doesn't read ARONIA_E2E_PREBUILT, so it builds into the tree others read` : null;
}
/** How many E2E steps run at once: each keeps about 5 of 32 threads busy, beside three suites that take half of them. */
export const e2eSlotsFor = (cpus) => Math.max(1, Math.min(8, Math.floor(cpus / 5)));
const sortDeep = (v) => Array.isArray(v) ? v.map(sortDeep)
  : v && typeof v === "object" ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, sortDeep(v[k])])) : v;
/** The arguments a .NET test step adds: its own filter and a retry's together, and what goes to the runner itself last. */
export function testArguments(step, retryFilter = null) {
  const filters = [step.filter, retryFilter].filter(Boolean);
  const filter = filters.length > 1 ? filters.map((f) => `(${f})`).join("&") : filters[0];
  return { filter: filter ?? null, runSettings: step.runSettings ?? null };
}
export function stepDefinition(step, callerEnv = {}) {
  const env = { ...GATE_GLOBAL_ENV, ...step.env };
  for (const [k, v] of Object.entries(callerEnv)) if (v !== undefined && isKeyedEnv(k)) env[k] = v;
  const { filter, runSettings } = testArguments(step);
  return { command: step.command, ...(filter ? { filter } : {}), ...(runSettings ? { runSettings } : {}), ...(step.after ? { after: step.after } : {}), env: sortDeep(env) };
}
export function resultKey({ tree, name, definition, dotnet, node }) {
  return createHash("sha256").update(JSON.stringify(sortDeep({ tree, name, definition, versions: { dotnet, node } }))).digest("hex");
}
export function scrubEnvironment(callerEnv) {
  const env = {};
  for (const [k, v] of Object.entries(callerEnv)) if (v !== undefined && isAllowedEnv(k)) env[k] = v;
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

/** The timing steps that run a changed test file's own timing tests, which its suite leaves out. */
function timingSteps(file, readFile) {
  const project = /^tests\/([^/]+)\/.+\.cs$/.exec(file)?.[1];
  if (project) return readFile(file).includes('[Trait("Timing"') ? STEPS.filter((s) => s.timing && s.project === project).map((s) => s.name) : [];
  return /^packages\/.+\.test\.tsx?$/.test(file) && readFile(file).includes("[timing]") ? ["timing-npm"] : [];
}
/** A batch's gate: base steps plus the union of matching path rows; docs prose keeps its own rule; root and unknown paths run everything but nightly's. */
export function selectSteps({ changedFiles = [], all = false, nightly = false, only = null, readFile = () => "" } = {}) {
  const byName = new Map(STEPS.map((s) => [s.name, s])), reasons = new Map();
  const add = (name, reason) => {
    if (!byName.has(name)) throw new Error(`unknown step '${name}'`);
    if (!reasons.has(name)) reasons.set(name, []);
    if (!reasons.get(name).includes(reason)) reasons.get(name).push(reason);
  };
  const addAll = (reason) => { for (const s of STEPS) if (nightly || !s.nightlyOnly) add(s.name, reason); };
  if (only && all) throw new Error("--only cannot be combined with --all");
  if (only) {
    for (const name of only.split(",").map((s) => s.trim()).filter(Boolean)) add(name, "--only");
    if (!reasons.size) throw new Error("--only needs at least one step name");
  } else if (nightly || all) {
    addAll(nightly ? "--nightly" : "--all");
  } else if (!changedFiles.length) {
    return { selected: [], excluded: [], mode: "none" };
  } else {
    const files = changedFiles.map((f) => f.replaceAll("\\", "/"));
    const docsOnly = files.every((f) => DOCS_PROSE.test(f) && !NOT_PROSE.test(f));
    if (docsOnly) {
      for (const name of DOC_STEPS) add(name, "docs prose changed; reads docs or is its prerequisite");
    } else {
      for (const name of BASE_STEPS) add(name, "base");
      let everything = false;
      for (const file of files) {
        if (DOCS_PROSE.test(file) && !NOT_PROSE.test(file)) continue;
        if (isEverythingPath(file)) { everything = true; continue; }
        for (const name of timingSteps(file, readFile)) add(name, `has timing tests: ${file}`);
        let known = false;
        for (const [re, extra, label] of SELECTION_ROWS) {
          if (!re.test(file)) continue;
          known = true;
          for (const name of extra) add(name, `${label}: ${file}`);
        }
        if (!known) { everything = true; continue; }
        if (ADMIN_USES.test(file)) add("storybook", `admin dependency: ${file}`);
      }
      if (everything) for (const s of STEPS) if (!s.nightlyOnly && !NIGHTLY_STEPS.has(s.name)) add(s.name, "everything (root/config/unknown path)");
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
  const mode = only ? "only" : nightly ? "nightly" : all ? "all" : "changed";
  const excluded = STEPS.filter((s) => !kept.has(s.name)).map((s) => ({
    name: s.name, reason: mode === "only" ? "not selected by --only" : `left to ${leftTo(s.name)}: not selected by the path rows`,
  }));
  return { selected, excluded, mode };
}

/** A gate is for approved branches merged together, a release or main: one branch runs the tests of what it changed. */
export const mayRunGate = (branch) => /^(main$|(gate|release)\/.)/.test(branch || "");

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
export function missingRequiredTests(trx, required) {
  return (required || []).filter((name) => !trx.results.some((r) => r.outcome === "passed" && r.name.includes(name)));
}
export function displayNameFilter(failed) {
  return failed.map((f) => {
    let tokens = [...new Set(String(f.name || "").split(/[^A-Za-z0-9_.]+/).filter(Boolean))];
    if (!tokens.length) tokens = [String(f.fqn || "").replace(/[^A-Za-z0-9_.]/g, "") || "test"];
    return `(${tokens.map((t) => `DisplayName~${t}`).join("&")})`;
  }).join("|");
}
export const looksSeededSource = (s) => /using\s+CsCheck\b/.test(s) || /\bARONIA_[A-Z0-9_]*SEED\b/.test(s) || /\bnew\s+Random\s*\(/.test(s);
export const looksSeededMessage = (m) => /\bseed\b/i.test(m) || /\bCsCheck\b/i.test(m);
export function summarize(rows, scopeSuffix = "") {
  if (!rows.length) return { exitCode: 0, lastLine: "No steps selected; nothing to run.", badSteps: [], flakyTests: [] };
  const badSteps = rows.filter((r) => r.result !== "passed" && r.result !== "flaky"), flakyTests = [];
  for (const r of rows) if (r.result === "flaky") for (const test of r.flakyTests || []) flakyTests.push({ step: r.name, test });
  const exitCode = badSteps.length ? 1 : 0;
  const base = exitCode ? "FAILED" : flakyTests.length ? `PASSED with ${flakyTests.length} flaky test${flakyTests.length === 1 ? "" : "s"}` : "PASSED";
  return { exitCode, lastLine: `${base}${scopeSuffix ? ` (${scopeSuffix})` : ""}`, badSteps, flakyTests };
}
export function formatSummaryTable(rows) {
  const notes = (r) => {
    const parts = [];
    if (r.retries) parts.push(`retried ${r.retries} time(s) after Internal CLR error`);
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
