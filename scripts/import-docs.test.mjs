import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import http from "node:http";
import os from "node:os";
import path from "node:path";
import { spawn } from "node:child_process";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const importer = path.join(here, "import-docs.mjs");

function tempRoot(t) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "aronia-import-docs-"));
  t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
  fs.mkdirSync(path.join(dir, "scripts"), { recursive: true });
  fs.copyFileSync(importer, path.join(dir, "scripts", "import-docs.mjs"));
  const pagesDir = path.join(dir, "src", "Aronia.Cli", "Docs", "pages");
  fs.mkdirSync(pagesDir, { recursive: true });
  return { dir, script: path.join(dir, "scripts", "import-docs.mjs"), pagesDir };
}

async function serve(t, routes) {
  const server = http.createServer((req, res) => {
    const route = typeof routes === "function" ? routes(req.url) : routes[req.url];
    if (route === undefined) {
      res.writeHead(404);
      res.end("not found");
      return;
    }
    if (typeof route === "string") {
      res.writeHead(200, { "content-type": "text/markdown; charset=utf-8" });
      res.end(route);
      return;
    }
    res.writeHead(route.status ?? 200, route.headers ?? { "content-type": "text/markdown; charset=utf-8" });
    res.end(route.body ?? "");
  });
  await new Promise((resolve) => server.listen(0, "127.0.0.1", resolve));
  t.after(() => {
    server.closeAllConnections();
    return new Promise((resolve) => server.close(resolve));
  });
  return `http://127.0.0.1:${server.address().port}`;
}

function runProcess(command, args, options = {}) {
  return new Promise((resolve, reject) => {
    const child = spawn(command, args, {
      cwd: options.cwd,
      env: options.env ?? process.env,
      stdio: ["ignore", "pipe", "pipe"],
    });
    let stdout = "";
    let stderr = "";
    child.stdout.setEncoding("utf8").on("data", (chunk) => (stdout += chunk));
    child.stderr.setEncoding("utf8").on("data", (chunk) => (stderr += chunk));
    child.on("error", reject);
    child.on("close", (status) => resolve({ status, stdout, stderr }));
  });
}

function run(script, args, options) {
  return runProcess(process.execPath, [script, ...args], options);
}

function docsRoutes(overrides = {}) {
  return {
    "/llms.txt": [
      "# Aronia",
      "- [Documentation](https://getaronia.com/docs.md)",
      "- [Alpha](https://getaronia.com/docs/alpha.md)",
    ].join("\n"),
    "/docs.md": "# Documentation\n\nSee [Alpha](/docs/alpha.md).\n",
    "/docs/alpha.md": "# Alpha\n\nAlpha body.\n",
    ...overrides,
  };
}

test("the importer refuses to replace a snapshot with fewer than 80% of its pages unless allowed", async (t) => {
  const root = tempRoot(t);
  for (let i = 0; i < 8; i++) {
    fs.writeFileSync(path.join(root.pagesDir, `old-${i}.md`), `# Old ${i}\n`);
  }
  fs.writeFileSync(path.join(root.pagesDir, "index.md"), "# Old index\n");
  const base = await serve(t, docsRoutes());

  const refused = await run(root.script, [base]);
  assert.equal(refused.status, 1);
  assert.match(refused.stderr, /less than 80%/);
  assert.match(refused.stderr, /--allow-fewer-pages/);
  assert.equal(fs.readFileSync(path.join(root.pagesDir, "index.md"), "utf8"), "# Old index\n");
  assert.equal(fs.existsSync(path.join(root.pagesDir, "alpha.md")), false);
  assert.equal(fs.readdirSync(root.pagesDir).length, 9);

  const forced = await run(root.script, [base, "--allow-fewer-pages"]);
  assert.equal(forced.status, 0, forced.stderr);
  assert.match(forced.stdout, /2 docs page\(s\).*\(2 written\)/);
  assert.equal(fs.readFileSync(path.join(root.pagesDir, "alpha.md"), "utf8"), "# Alpha\n\nAlpha body.\n");
  assert.equal(fs.existsSync(path.join(root.pagesDir, "old-0.md")), false);
});

test("an empty target folder needs no flag and a second run makes no diff", async (t) => {
  const root = tempRoot(t);
  const base = await serve(t, docsRoutes());

  const first = await run(root.script, [base]);
  assert.equal(first.status, 0, first.stderr);
  assert.match(first.stdout, /2 docs page\(s\).*\(2 written\)/);
  assert.deepEqual(fs.readdirSync(root.pagesDir).sort(), ["alpha.md", "index.md"]);

  const second = await run(root.script, [base]);
  assert.equal(second.status, 0, second.stderr);
  assert.match(second.stdout, /2 docs page\(s\).*\(0 written\)/);
});

test("links resolve against https://getaronia.com whatever the base URL is", async (t) => {
  const root = tempRoot(t);
  let routes;
  const base = await serve(t, (url) => routes[url]);
  routes = {
    "/llms.txt": [
      "- [Documentation](https://getaronia.com/docs.md)",
      "- [Alpha](https://getaronia.com/docs/alpha.md)",
      "- [Beta](https://getaronia.com/docs/beta.md)",
    ].join("\n"),
    "/docs.md": "# Documentation\n\nSee [Alpha](/docs/alpha.md).\n",
    "/docs/alpha.md": [
      "# Alpha",
      "",
      `See [Beta](/docs/beta.md), [Beta again](beta.md), [Local](${base}/docs/beta.md), [Release](/release-notes), [Other](https://example.com/docs/beta), and text ${base} and http://localhost:5180.`,
      "",
    ].join("\n"),
    "/docs/beta.md": "# Beta\n\nBeta body.\n",
  };

  const result = await run(root.script, [base]);
  assert.equal(result.status, 0, result.stderr);
  assert.equal(
    fs.readFileSync(path.join(root.pagesDir, "index.md"), "utf8"),
    "# Documentation\n\nSee [Alpha](/docs/alpha).\n",
  );
  const alpha = fs.readFileSync(path.join(root.pagesDir, "alpha.md"), "utf8");
  assert.match(alpha, /\[Beta\]\(\/docs\/beta\)/);
  assert.match(alpha, /\[Beta again\]\(\/docs\/beta\)/);
  assert.match(alpha, /\[Local\]\(\/docs\/beta\)/);
  assert.match(alpha, /\[Release\]\(https:\/\/getaronia\.com\/release-notes\)/);
  assert.match(alpha, /\[Other\]\(https:\/\/example\.com\/docs\/beta\)/);
  assert.match(alpha, /text http:\/\/127\.0\.0\.1:\d+ and http:\/\/localhost:5180/);
});

test("the website's note for agents without a CLI stays out of the snapshot", async (t) => {
  const root = tempRoot(t);
  const base = await serve(t, docsRoutes({
    "/docs.md": "# Documentation\n\nThe intro.\n\nFor agents: run `dnx Aronia.Cli@1.0.0 -y -- new`.\n\nSee [Alpha](/docs/alpha.md).\n",
  }));

  const result = await run(root.script, [base]);
  assert.equal(result.status, 0, result.stderr);
  assert.equal(
    fs.readFileSync(path.join(root.pagesDir, "index.md"), "utf8"),
    "# Documentation\n\nThe intro.\n\nSee [Alpha](/docs/alpha).\n",
  );
});

test("links to a local site that aren't in the import go to getaronia.com", async (t) => {
  const root = tempRoot(t);
  let routes;
  const base = await serve(t, (url) => routes[url]);
  const localhost = base.replace("127.0.0.1", "localhost");
  const otherPort = "http://localhost:1/docs/beta";
  routes = docsRoutes({
    "/docs/alpha.md": `# Alpha\n\n[A](${base}/docs/compare.md?x=1#y) [B](${localhost}/release-notes) [C](${localhost}/docs/alpha.md) [D](${otherPort})\n\nSource: ${localhost}/docs/alpha\n`,
  });

  const result = await run(root.script, [base]);
  assert.equal(result.status, 0, result.stderr);
  assert.equal(
    fs.readFileSync(path.join(root.pagesDir, "alpha.md"), "utf8"),
    `# Alpha\n\n[A](https://getaronia.com/docs/compare.md?x=1#y) [B](https://getaronia.com/release-notes) [C](/docs/alpha) [D](${otherPort})\n\nSource: https://getaronia.com/docs/alpha\n`,
  );
});

test("the importer refuses non-Markdown pages, pages not starting with # and control characters", async (t) => {
  const cases = [
    {
      name: "content type",
      override: { status: 200, headers: { "content-type": "text/html; charset=utf-8" }, body: "# Alpha\n" },
      error: /content type 'text\/html; charset=utf-8'.*not text\/markdown/,
    },
    {
      name: "heading",
      override: "## Alpha\n\nBody.\n",
      error: /must start with '# '/,
    },
    {
      name: "control character",
      override: "# Alpha\n\nBad \u001b[31mred\u001b[0m.\n",
      error: /control character \(U\+001B\)/,
    },
  ];
  for (const item of cases) {
    await t.test(item.name, async (t) => {
      const root = tempRoot(t);
      fs.writeFileSync(path.join(root.pagesDir, "old.md"), "# Old\n");
      const base = await serve(t, docsRoutes({ "/docs/alpha.md": item.override }));
      const result = await run(root.script, [base]);
      assert.equal(result.status, 1);
      assert.match(result.stderr, item.error);
      assert.deepEqual(fs.readdirSync(root.pagesDir), ["old.md"]);
    });
  }

  await t.test("tab and CRLF are accepted", async (t) => {
    const root = tempRoot(t);
    const base = await serve(t, docsRoutes({ "/docs/alpha.md": "# Alpha\r\n\r\ncol\tcol\r\n" }));
    const result = await run(root.script, [base]);
    assert.equal(result.status, 0, result.stderr);
    assert.equal(fs.readFileSync(path.join(root.pagesDir, "alpha.md"), "utf8"), "# Alpha\n\ncol\tcol\n");
  });
});

test("the importer checks file and folder path conflicts before changing the snapshot", async (t) => {
  const root = tempRoot(t);
  fs.writeFileSync(path.join(root.pagesDir, "old.md"), "# Old\n");
  const base = await serve(t, {
    "/llms.txt": [
      "- [Documentation](https://getaronia.com/docs.md)",
      "- [A](https://getaronia.com/docs/a.md)",
      "- [B](https://getaronia.com/docs/a.md/b.md)",
    ].join("\n"),
    "/docs.md": "# Documentation\n\nBody.\n",
    "/docs/a.md": "# A\n\nA body.\n",
    "/docs/a.md/b.md": "# B\n\nB body.\n",
  });

  const result = await run(root.script, [base]);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /path conflict/);
  assert.deepEqual(fs.readdirSync(root.pagesDir), ["old.md"]);
  assert.equal(fs.readFileSync(path.join(root.pagesDir, "old.md"), "utf8"), "# Old\n");
});

test("the importer keeps page name case and rewrites links to those pages", async (t) => {
  const root = tempRoot(t);
  const base = await serve(t, {
    "/llms.txt": [
      "- [Documentation](https://getaronia.com/docs.md)",
      "- [Foo](https://getaronia.com/docs/Foo/Bar.md)",
    ].join("\n"),
    "/docs.md": "# Documentation\n\nSee [Foo](/docs/Foo/Bar.md).\n",
    "/docs/Foo/Bar.md": "# Foo\n\nFoo body.\n",
  });

  const result = await run(root.script, [base]);
  assert.equal(result.status, 0, result.stderr);
  assert.equal(fs.readFileSync(path.join(root.pagesDir, "Foo", "Bar.md"), "utf8"), "# Foo\n\nFoo body.\n");
  assert.match(fs.readFileSync(path.join(root.pagesDir, "index.md"), "utf8"), /\[Foo\]\(\/docs\/Foo\/Bar\)/);
});

test("the release notes refresh the docs snapshot from a local docs branch before benchy", () => {
  const repoRoot = path.resolve(here, "..");
  for (const file of [".github/workflows/nuget.yml", ".github/workflows/release.yml", "CONTRIBUTING.md", ".claude/skills/benchy/SKILL.md"]) {
    const text = fs.readFileSync(path.join(repoRoot, file), "utf8");
    assert.match(text, /node scripts\/import-docs\.mjs http:\/\/localhost:<port>/, file);
    assert.match(text, /docs branch/i, file);
  }
  const benchy = fs.readFileSync(path.join(repoRoot, ".claude/skills/benchy/SKILL.md"), "utf8");
  assert.ok(
    benchy.indexOf("Refresh the CLI's bundled docs snapshot") < benchy.indexOf("2. On the commit to release"),
    "the docs snapshot refresh must come before the benchy measurement",
  );
});

test("the NuGet version check requires the exact docs snapshot version", async (t) => {
  const repoRoot = path.resolve(here, "..");
  const workflow = fs.readFileSync(path.join(repoRoot, ".github/workflows/nuget.yml"), "utf8");
  const step = workflow.slice(workflow.indexOf("      - name: Check the version"));
  const runStart = step.indexOf("        run: |\n") + "        run: |\n".length;
  const runEnd = step.indexOf("\n      - ", runStart);
  const script = step.slice(runStart, runEnd).split("\n").map((line) => line.replace(/^ {10}/, "")).join("\n");
  assert.match(script, /Docs\/pages\/index\.md/);

  const work = fs.mkdtempSync(path.join(os.tmpdir(), "aronia-version-check-"));
  t.after(() => fs.rmSync(work, { recursive: true, force: true }));
  fs.mkdirSync(path.join(work, "src", "Aronia.Cli", "Docs", "pages"), { recursive: true });
  const version = "0.1.0-preview.2";
  const index = path.join(work, "src", "Aronia.Cli", "Docs", "pages", "index.md");
  fs.writeFileSync(path.join(work, "README.md"), `dotnet new install Aronia.Templates@${version}\n`);
  fs.writeFileSync(index, "# Documentation\n\ndnx Aronia.Cli@0.1.0-preview.27 -y -- new\n");
  const env = { ...process.env, VERSION: version, WITHOUT_BENCHMARKS: "true" };

  const longer = await runProcess("bash", ["-eo", "pipefail", "-c", script], { cwd: work, env });
  assert.equal(longer.status, 1);
  const longerOutput = longer.stdout + longer.stderr;
  assert.match(longerOutput, /src\/Aronia\.Cli\/Docs\/pages\/index\.md doesn't name version/);
  assert.match(longerOutput, /node scripts\/import-docs\.mjs http:\/\/localhost:<port>/);

  fs.writeFileSync(index, `# Documentation\n\ndnx Aronia.Cli@${version} -y -- new\n`);
  const exact = await runProcess("bash", ["-eo", "pipefail", "-c", script], { cwd: work, env });
  assert.equal(exact.status, 0, exact.stderr);
});
