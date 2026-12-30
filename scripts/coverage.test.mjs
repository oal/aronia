import test from "node:test";
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import { addCobertura, areaOf, areaReport, coverageSteps, measure, parseArgs, partial, ranges, report, sourcePath, SUITE_NAMES } from "./coverage.mjs";

const cobertura = (file, lines) => [`<class line-rate="1" name="A&lt;T&gt;" filename="${file}">`, ...lines.flatMap(([n, hits, ...conditions]) => [
  `<line number="${n}" hits="${hits}" branch="${conditions.length ? "True" : "False"}"${conditions.length ? ">" : " />"}`,
  ...conditions.map((c, i) => `<condition number="${i}" type="jump" coverage="${c}%" />`)]), "</class>"];
const FILE = "src/Aronia.Core/Query/A.cs";
async function sample() {
  const files = new Map();
  await addCobertura(files, cobertura(`/repo/${FILE}`, [[1, 1], [2, 0], [4, 0], [5, 1, 50], [6, 0]]), "Aronia.IntegrationTests", "/repo");
  await addCobertura(files, cobertura(`/_/${FILE}`, [[1, 1], [2, 0], [4, 0], [5, 1, 0], [6, 3]]), "Aronia.IntegrationTests-sqlite", "/repo");
  return files;
}

test("runs are united by line and condition, whichever way the build wrote the root", async () => {
  const files = await sample(), file = files.get(FILE);
  assert.deepEqual([...files.keys()], [FILE]);
  assert.deepEqual(measure(file), { lines: 5, missed: 2, half: 1 });
  assert.deepEqual([...file.get(5).conditions.values()], [50]);
  assert.deepEqual([...file.get(6).hit], ["Aronia.IntegrationTests-sqlite"]);
});
test("a run of missed lines passes over lines without code and ends at one that ran", async () => {
  assert.deepEqual(ranges((await sample()).get(FILE), (l) => l.hit.size === 0), [{ from: 2, to: 4, lines: 2 }]);
});
test("generated files and files outside src/ are left out", () => {
  for (const f of ["/_/src/Aronia.Core/obj/Debug/net10.0/generated/X.g.cs", "/_/src/Aronia.Core/X.g.cs", "/repo/tests/A.cs", "/elsewhere/src/A.cs", ""]) assert.equal(sourcePath(f, "/repo"), null);
});
test("areas are projects, the core's folders and its operations' folders", () => {
  assert.equal(areaOf("src/Aronia.Cli/Commands/A.cs"), "src/Aronia.Cli");
  assert.equal(areaOf("src/Aronia.Core/A.cs"), "src/Aronia.Core");
  assert.equal(areaOf("src/Aronia.Core/Query/Deep/A.cs"), "src/Aronia.Core/Query");
  assert.equal(areaOf("src/Aronia.Core/Operations/A.cs"), "src/Aronia.Core/Operations");
  assert.equal(areaOf("src/Aronia.Core/Operations/Entries/A.cs"), "src/Aronia.Core/Operations/Entries");
});
test("the report names the gaps, the storage difference, missing suites and unloaded projects", async () => {
  const text = report(await sample(), { commit: "0123456789abc", suites: ["Aronia.IntegrationTests", "Aronia.IntegrationTests-sqlite"], projects: ["Aronia.Core", "Aronia.Blobs.S3"] });
  assert.match(text, /60\.0% of 5 handwritten lines ran; 2 never did\. Of those that ran, 1 took/);
  assert.match(text, /Look here first[^#]+`src\/Aronia\.Core\/Query\/A\.cs` 60\.0%, 2 lines never run\. never run: 2-4; one way only: 5/);
  assert.match(text, /Only on Postgres\n\nNone\.[^]+Only on SQLite\n\n- `src\/Aronia\.Core\/Query\/A\.cs` 1 lines: 6/);
  assert.match(text, /Partial.*gave no data: .*Aronia\.Core\.Tests/);
  assert.match(text, /No suite loaded: Aronia\.Blobs\.S3\./);
});
test("suites that weren't asked for are told from those that gave nothing", () => {
  assert.equal(partial(SUITE_NAMES, SUITE_NAMES), null);
  const text = partial(["Aronia.Core.Tests"], ["Aronia.Core.Tests", "Aronia.Cli.Tests"]);
  assert.match(text, /not run: [^;]*Aronia\.Razor\.Tests[^;]*; gave no data: Aronia\.Cli\.Tests\./);
});
test("a list that is cut says how many files it leaves out", async () => {
  const files = new Map();
  for (let i = 0; i < 43; i++) await addCobertura(files, cobertura(`/_/src/Aronia.Core/Query/F${i}.cs`, [[1, 0]]), "Aronia.Core.Tests", "/repo");
  assert.match(report(files, { commit: "0123456789abc", suites: ["Aronia.Core.Tests"] }), /And 3 more files/);
});
test("an area lists its own files only", async () => {
  const files = await sample();
  assert.match(areaReport(files, "src/Aronia.Core/Query"), /never run: 2-4/);
  assert.equal(areaReport(files, "src/Aronia.Core/Que"), null);
});
test("each suite runs once under the collector, after the build, and never stands for a gate's result", () => {
  const steps = coverageSteps().map((i) => i.step), suites = steps.filter((s) => s.kind === "dotnet-test");
  assert.deepEqual(suites.map((s) => s.name).sort(), SUITE_NAMES.map((n) => `coverage-${n}`).sort());
  assert.equal(new Set(steps.map((s) => s.name)).size, steps.length);
  assert.ok(steps.every((s) => s.name.startsWith("coverage-")));
  for (const s of suites) {
    assert.match(s.command, /^node scripts\/coverage\.mjs __collect artifacts\/coverage\/data\/\S+\.\$\$\.xml dotnet test tests\/\S+ --no-build$/);
    assert.ok(s.alwaysRun);
    assert.ok(s.deps.every((d) => steps.some((x) => x.name === d)));
  }
  assert.equal(suites.find((s) => s.name === "coverage-Aronia.IntegrationTests-sqlite").env.ARONIA_TEST_STORAGE, "sqlite");
  assert.equal(suites.find((s) => s.name === "coverage-Aronia.IntegrationTests").filter, "Timing!=true");
});
test("a command reaches its process as it was given, and its exit code comes back", () => {
  const command = ["bash", "-c", 'printf "[%s]" "$@"; exit 7', "_", "--filter", '(A!=true)&(DisplayName~"a b"|X~c)', "--", "x=1"];
  const run = spawnSync("node", [fileURLToPath(new URL("coverage.mjs", import.meta.url)), "__run"], { encoding: "utf8", env: { ...process.env, ARONIA_COVERAGE_COMMAND: JSON.stringify(command) } });
  assert.equal(run.stdout, '[--filter][(A!=true)&(DisplayName~"a b"|X~c)][--][x=1]');
  assert.equal(run.status, 7);
});
test("arguments that don't fit are refused", () => {
  assert.throws(() => parseArgs(["--only", "Nope"]), /unknown suite/);
  assert.throws(() => parseArgs(["--only", "Aronia.Core.Tests", "--report"]), /--only runs tests/);
  assert.throws(() => parseArgs(["--area"]), /needs a value/);
  assert.throws(() => parseArgs(["--nope"]), /unknown option/);
  assert.equal(parseArgs(["--area", "./src/Aronia.Core/"]).area, "src/Aronia.Core");
});
