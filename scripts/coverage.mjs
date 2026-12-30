// scripts/coverage.sh: which .NET code no test runs. Runs the gate's .NET suites under dotnet-coverage, through the gate's own queue,
// and writes a ranked list for agents (artifacts/coverage/report.md) and, on request, a page per class (artifacts/coverage/html).
import fs from "node:fs";
import path from "node:path";
import readline from "node:readline";
import { spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import { selectSteps, STEPS } from "./gate-lib.mjs";
import { git, runGate } from "./gate.mjs";

const OUT = "artifacts/coverage", TOOLS = `${OUT}/tools`, DATA = `${OUT}/data`, HTML = `${OUT}/html`, REPORT = `${OUT}/report.md`;
const COLLECTOR = "18.12.0", GENERATOR = "5.6.5";
const SUITES = STEPS.filter((s) => s.kind === "dotnet-test" && !s.timing);
const short = (step) => step.name.replace("dotnet-test-", "");
export const SUITE_NAMES = SUITES.map(short);
// The suites that run on both storages, so that a line only one of them reaches says something about the storage.
const COMPARED = SUITE_NAMES.filter((n) => n.endsWith("-sqlite")).map((n) => n.slice(0, -"-sqlite".length));
// Where an untested refusal or path costs most: listed first. Operations holds the publishers.
const FIRST = [/^src\/Aronia\.Core\/(Operations|Query)\//, /^src\/Aronia\.(Postgres|Sqlite)\//];
const STORAGE_ONLY = /^src\/Aronia\.(EntityFrameworkCore\.)?(Postgres|Sqlite)\//;

const USAGE = `Usage: scripts/coverage.sh [--only <suite,…>] [--report] [--html] [--area <path>]

Runs the .NET suites on Postgres and SQLite under coverage and writes ${REPORT}.
It needs a clean worktree, and its suites wait in the gate's queue (ARONIA_GATE_SLOTS).
  --only a,b     run only these suites: ${SUITE_NAMES.join(", ")}
  --report       write the report again from the last run; run no tests
  --html         also write ${HTML}/index.html and a page per class (about 600 MB)
  --area <path>  with the last run's data, print every gap under a path, such as src/Aronia.Core/Query; run no tests
  -h, --help     show this help`;

export function parseArgs(argv) {
  const args = { only: null, report: false, html: false, area: null, help: false };
  const value = (i, flag) => {
    if (argv[i] === undefined || argv[i].startsWith("--")) throw new Error(`${flag} needs a value`);
    return argv[i];
  };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === "--only") args.only = value(++i, a).split(",").map((s) => s.trim()).filter(Boolean);
    else if (a === "--area") args.area = value(++i, a).replace(/^\.\//, "").replace(/\/+$/, "");
    else if (a === "--report") args.report = true;
    else if (a === "--html") args.html = true;
    else if (a === "-h" || a === "--help") args.help = true;
    else throw new Error(`unknown option '${a}'`);
  }
  if (args.only && (args.report || args.area)) throw new Error("--only runs tests; --report and --area read the last run");
  if (args.area && (args.report || args.html)) throw new Error("--area only prints; leave out --report and --html");
  if (args.only && !args.only.length) throw new Error("--only needs a suite");
  for (const name of args.only || []) if (!SUITE_NAMES.includes(name)) throw new Error(`unknown suite '${name}'; the suites are ${SUITE_NAMES.join(", ")}`);
  return args;
}

/** The gate's steps for these suites, each test command wrapped in the collector. Names of their own keep them out of the gate's results. */
export function coverageSteps(names = SUITE_NAMES) {
  const own = (name) => `coverage-${name}`;
  const install = (tool, version) => `{ ls ${TOOLS}/.store/${tool}/${version} >/dev/null 2>&1 || dotnet tool update ${tool} --version ${version} --allow-downgrade --tool-path ${TOOLS}; }`;
  const prepare = {
    name: own("tools"), deps: [], kind: "prelude", env: {}, alwaysRun: true,
    command: `rm -rf ${DATA} ${HTML} ${REPORT} && mkdir -p ${DATA} && git rev-parse HEAD > ${DATA}/commit && echo ${names.join(",")} > ${DATA}/suites && ${install("dotnet-coverage", COLLECTOR)} && ${install("dotnet-reportgenerator-globaltool", GENERATOR)}`,
  };
  const { selected } = selectSteps({ only: names.map((n) => `dotnet-test-${n}`).join(",") });
  return [{ step: prepare, reason: "coverage" }, ...selected.map((item) => {
    const deps = [...item.step.deps, "tools"].map(own);
    if (item.step.kind !== "dotnet-test") return { ...item, step: { ...item.step, name: own(item.step.name), deps } };
    const name = short(item.step);
    // A retry of a flaky test is a shell of its own, so $$ keeps the first attempt's file.
    return { ...item, step: { ...item.step, name: own(name), alwaysRun: true, deps,
      command: `node scripts/coverage.mjs __collect ${DATA}/${name}.$$.xml ${item.step.command}` } };
  })];
}

const unescape = (s) => s.replaceAll("&lt;", "<").replaceAll("&gt;", ">").replaceAll("&quot;", '"').replaceAll("&apos;", "'").replaceAll("&amp;", "&");
/** A handwritten source file under src/, relative to the root, or null. CI builds write the root as /_/. */
export function sourcePath(file, root) {
  const f = file.replaceAll("\\", "/");
  const rel = f.startsWith("/_/") ? f.slice(3) : f.startsWith(`${root}/`) ? f.slice(root.length + 1) : f;
  return rel.startsWith("src/") && !rel.includes("/obj/") && !rel.endsWith(".g.cs") ? rel : null;
}
/**
 * Adds one Cobertura file to `files`: path → line → { hit: the suites that ran it, conditions: key → best percentage }.
 * dotnet-coverage's own merge loses covered branches, so the runs are put together here. A condition whose two ways are taken by
 * different suites still counts as half covered: the format doesn't say which way a run took.
 * Returns how many lines of src/ the file has.
 */
export async function addCobertura(files, lines, suite, root) {
  let file = null, scope = "", current = null, read = 0;
  for await (const text of lines) {
    let m;
    if ((m = /<line number="(\d+)" hits="(\d+)"/.exec(text))) {
      if (!file) continue;
      read++;
      const n = Number(m[1]);
      current = file.get(n);
      if (!current) file.set(n, (current = { hit: new Set(), conditions: new Map() }));
      if (m[2] !== "0") current.hit.add(suite);
    } else if ((m = /<condition number="(\d+)"[^>]* coverage="([\d.]+)%"/.exec(text))) {
      if (!file || !current) continue;
      const key = `${scope}|${m[1]}`;
      current.conditions.set(key, Math.max(current.conditions.get(key) ?? 0, Number(m[2])));
    } else if (text.includes("<class ")) {
      const rel = sourcePath(unescape(/ filename="([^"]*)"/.exec(text)?.[1] ?? ""), root);
      scope = / name="([^"]*)"/.exec(text)?.[1] ?? "";
      current = null;
      if (!rel) file = null;
      else if (!(file = files.get(rel))) files.set(rel, (file = new Map()));
    }
  }
  return read;
}

/** Runs of lines for which `gap` holds; a line that holds no code doesn't end a run, a line that does ends it. */
export function ranges(file, gap) {
  const found = [];
  let open = null;
  for (const n of [...file.keys()].sort((a, b) => a - b)) {
    if (!gap(file.get(n))) open = null;
    else if (open) { open.to = n; open.lines++; }
    else found.push((open = { from: n, to: n, lines: 1 }));
  }
  return found;
}
const missed = (line) => line.hit.size === 0;
const half = (line) => line.hit.size > 0 && [...line.conditions.values()].some((c) => c < 100);
export function measure(file) {
  const m = { lines: file.size, missed: 0, half: 0 };
  for (const line of file.values()) { if (missed(line)) m.missed++; else if (half(line)) m.half++; }
  return m;
}
export function areaOf(file) {
  const [, project, folder, below, ...rest] = file.split("/");
  if (project !== "Aronia.Core" || below === undefined) return `src/${project}`;
  return folder === "Operations" && rest.length ? `src/${project}/${folder}/${below}` : `src/${project}/${folder}`;
}

const percent = (m) => (m.lines ? `${((100 * (m.lines - m.missed)) / m.lines).toFixed(1)}%` : "-");
function rangeText(list, most) {
  const kept = most < list.length ? [...list].sort((a, b) => b.lines - a.lines).slice(0, most).sort((a, b) => a.from - b.from) : list;
  return kept.map((r) => (r.from === r.to ? `${r.from}` : `${r.from}-${r.to}`)).join(", ") + (kept.length < list.length ? ` and ${list.length - kept.length} more` : "");
}
function fileLine(name, file, m, most) {
  const parts = [m.missed ? `never run: ${rangeText(ranges(file, missed), most)}` : "", m.half ? `one way only: ${rangeText(ranges(file, half), most)}` : ""];
  return `- \`${name}\` ${percent(m)}, ${m.missed} lines never run. ${parts.filter(Boolean).join("; ")}`;
}
const byGap = (a, b) => b.m.missed - a.m.missed || b.m.half - a.m.half || a.name.localeCompare(b.name);
const measured = (files) => [...files].map(([name, file]) => ({ name, file, m: measure(file) }));

/**
 * Why the figures may be too low, or null: suites that weren't asked for, those that gave nothing, and steps that failed
 * (`failed` is null when the run didn't end).
 */
export function partial(suites, asked, failed = []) {
  const notRun = SUITE_NAMES.filter((s) => !asked.includes(s)), empty = asked.filter((s) => !suites.includes(s));
  const parts = [notRun.length ? `not run: ${notRun.join(", ")}` : "", empty.length ? `gave no data: ${empty.join(", ")}` : "",
    failed === null ? "the run didn't finish" : failed.length ? `failed or skipped: ${failed.join(", ")}` : ""].filter(Boolean);
  return parts.length ? `Partial, so the figures may be too low; ${parts.join("; ")}.` : null;
}
/** A warning when src/ has changed since the measured commit, or null. */
export function outdated(root, commit) {
  const changed = git(root, ["diff", "--name-only", commit, "--", "src"]) + git(root, ["ls-files", "--others", "--exclude-standard", "--", "src"]);
  return changed.trim() ? `src/ has changed since the run at ${commit.slice(0, 9)}, so line numbers may be off.` : null;
}
/** Every gap under one path, for the agent that works on it. */
export function areaReport(files, area) {
  const under = measured(files).filter((f) => f.name === area || f.name.startsWith(`${area}/`));
  if (!under.length) return null;
  const gaps = under.filter((f) => f.m.missed || f.m.half).sort(byGap);
  return `${gaps.map((f) => fileLine(f.name, f.file, f.m, Infinity)).join("\n") || "No gaps."}\n`;
}

export function report(files, { commit, suites, asked = SUITE_NAMES, failed = [], projects = [], old = null }) {
  const all = measured(files), areas = new Map(), total = { lines: 0, missed: 0, half: 0 };
  for (const { name, m } of all) {
    const area = areas.get(areaOf(name)) ?? { lines: 0, missed: 0, half: 0 };
    for (const k of Object.keys(total)) { area[k] += m[k]; total[k] += m[k]; }
    areas.set(areaOf(name), area);
  }
  const gaps = all.filter((f) => f.m.missed || f.m.half).sort(byGap), first = (f) => FIRST.some((r) => r.test(f.name));
  const more = (n, most) => (n > most ? [`- And ${n - most} more files; \`--area <path>\` lists them.`] : []);
  const list = (items, most) => [...items.slice(0, most).map((f) => fileLine(f.name, f.file, f.m, 12)), ...more(items.length, most)].join("\n") || "None.";
  const left = partial(suites, asked, failed);
  const unloaded = projects.filter((p) => ![...files.keys()].some((f) => f.startsWith(`src/${p}/`)));
  const out = [
    "# .NET code no test runs", "",
    `Commit ${commit.slice(0, 9)}. ${percent(total)} of ${total.lines} handwritten lines ran; ${total.missed} never did. Of those that ran, ${total.half} took a condition only one way.`, "",
    `- Suites: ${suites.join(", ")}.${left ? ` **${left}**` : ""}`,
    ...(old ? [`- **${old}**`] : []),
    "- A line that ran isn't a line that was checked. Don't write a test to raise the number: write one for a behaviour that would break unnoticed, or delete the code if nothing needs it.",
    "- Timing tests, npm tests and E2E scripts aren't counted, so what only they reach is listed here.",
    "- \"One way only\" can be wrong where two suites each took one way.",
    ...(unloaded.length && !left ? [`- No suite loaded: ${unloaded.join(", ")}.`] : []),
    "", "## Areas", "", "| Area | Lines run | Never run | One way only |", "|---|---:|---:|---:|",
    ...[...areas].sort(([a, x], [b, y]) => y.missed - x.missed || a.localeCompare(b)).map(([a, m]) => `| ${a} | ${percent(m)} | ${m.missed} | ${m.half} |`),
    "", "## Look here first: operations, queries, publishing and storage", "", list(gaps.filter(first), 40),
    "", "## Elsewhere", "", list(gaps.filter((f) => !first(f)), 25), "",
  ];
  const both = COMPARED.filter((s) => suites.includes(s) && suites.includes(`${s}-sqlite`));
  if (both.length) {
    const sqlite = [...both.map((s) => `${s}-sqlite`), "Aronia.Sqlite.Tests"];
    const only = (on, off) => (line) => on.some((s) => line.hit.has(s)) && !off.some((s) => line.hit.has(s));
    out.push("## Shared code run on one storage only", "", `From ${both.join(", ")}, which run on both. What \`Aronia.Sqlite.Tests\` reaches counts as run on SQLite.`, "");
    for (const [title, gap] of [["Only on Postgres", only(both, sqlite)], ["Only on SQLite", only(sqlite, both)]]) {
      const found = all.filter((f) => !STORAGE_ONLY.test(f.name)).map((f) => ({ name: f.name, runs: ranges(f.file, gap) }))
        .map((f) => ({ ...f, lines: f.runs.reduce((n, r) => n + r.lines, 0) })).filter((f) => f.lines).sort((a, b) => b.lines - a.lines || a.name.localeCompare(b.name));
      out.push(`### ${title}`, "", [...found.slice(0, 20).map((f) => `- \`${f.name}\` ${f.lines} lines: ${rangeText(f.runs, 12)}`),
        ...(found.length > 20 ? [`- And ${found.length - 20} more files.`] : [])].join("\n") || "None.", "");
    }
  }
  return out.join("\n");
}

function dataFiles(root) {
  const dir = path.join(root, DATA);
  return fs.existsSync(dir) ? fs.readdirSync(dir).filter((f) => f.endsWith(".xml")).sort() : [];
}
export async function readData(root) {
  const dir = path.join(root, DATA), found = dataFiles(root);
  if (!found.length) throw new Error("no coverage data; run scripts/coverage.sh first");
  const files = new Map(), suites = new Set();
  for (const name of found) {
    const suite = name.replace(/\.\d+\.xml$/, "");
    const read = await addCobertura(files, readline.createInterface({ input: fs.createReadStream(path.join(dir, name)), crlfDelay: Infinity }), suite, root);
    // When its profiler didn't load, the collector succeeds and writes a file without a line.
    if (read) suites.add(suite);
  }
  const note = (name) => fs.readFileSync(path.join(dir, name), "utf8").trim();
  return { files, found, suites: SUITE_NAMES.filter((s) => suites.has(s)), asked: note("suites").split(","),
    failed: fs.existsSync(path.join(dir, "failed")) ? note("failed").split("\n").filter(Boolean) : null, commit: note("commit") };
}

const pass = (run) => { if (run.error) throw run.error; return run.status ?? 1; };
/**
 * Runs a command under the collector. The collector splits an argument with quotes and spaces, as a retry's filter has, so the
 * command goes past it in a variable and `__run` starts it.
 */
function collect([output, ...command]) {
  return pass(spawnSync(`${TOOLS}/dotnet-coverage`, ["collect", "-s", "scripts/coverage.xml", "-f", "cobertura", "-o", output, "--", "node", "scripts/coverage.mjs", "__run"],
    { stdio: "inherit", env: { ...process.env, ARONIA_COVERAGE_COMMAND: JSON.stringify(command) } }));
}
function runCollected() {
  const { ARONIA_COVERAGE_COMMAND, ...env } = process.env, [file, ...args] = JSON.parse(ARONIA_COVERAGE_COMMAND);
  return pass(spawnSync(file, args, { stdio: "inherit", env }));
}

async function main() {
  if (process.argv[2] === "__collect") return collect(process.argv.slice(3));
  if (process.argv[2] === "__run") return runCollected();
  const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
  const args = parseArgs(process.argv.slice(2));
  if (args.help) { console.log(USAGE); return 0; }
  let exitCode = 0;
  if (!args.report && !args.area) {
    const run = await runGate({ root, selected: coverageSteps(args.only ?? SUITE_NAMES), mode: "only" });
    exitCode = run.exitCode;
    // Refused or interrupted: what is there is another run's, or half of one.
    if (run.refused || exitCode >= 128 || exitCode === 2) return exitCode;
    if (!dataFiles(root).length) { console.error("coverage: the run gave no data; see the steps above."); return exitCode || 1; }
    const failed = run.rows.filter((row) => row.result === "failed" || row.result === "skipped").map((row) => row.name);
    fs.writeFileSync(path.join(root, DATA, "failed"), failed.join("\n"));
  }
  const { files, found, suites, asked, failed, commit } = await readData(root);
  const old = outdated(root, commit);
  if (args.area) {
    const text = areaReport(files, args.area);
    if (text === null) throw new Error(`no measured file under '${args.area}'`);
    for (const note of [partial(suites, asked, failed), old]) if (note) console.log(`Warning: ${note}`);
    process.stdout.write(text);
    return 0;
  }
  const projects = [...new Set(git(root, ["ls-files", "src/*/*.cs", "src/*/*.razor"]).trim().split("\n").map((f) => f.split("/")[1]))];
  const text = report(files, { commit, suites, asked, failed, projects, old });
  fs.writeFileSync(path.join(root, REPORT), text);
  console.log(`${text.split("\n")[2]}\n${REPORT}`);
  if (args.html) {
    const html = spawnSync(path.join(root, TOOLS, "reportgenerator"), [`-reports:${found.map((f) => path.join(root, DATA, f)).join(";")}`, `-targetdir:${path.join(root, HTML)}`,
      "-reporttypes:Html", "-filefilters:+*/src/*;-*/obj/*;-*.g.cs", "-verbosity:Error"], { cwd: root, stdio: "inherit" });
    if (html.status === 0) console.log(`${HTML}/index.html`);
    else { console.error("reportgenerator failed; the report above is complete without its pages."); exitCode ||= 1; }
  }
  if (failed === null || failed.length || asked.some((s) => !suites.includes(s))) exitCode ||= 1;
  if (exitCode) console.error("Not a clean run: see the steps above. The figures may be too low or belong to changed files.");
  return exitCode;
}
if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try { process.exitCode = await main(); } catch (e) { console.error(`coverage: ${e.message}`); process.exitCode = 2; }
}
