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

async function serve(t, pages) {
  const server = http.createServer((req, res) => {
    const body = pages[req.url];
    if (body === undefined) {
      res.writeHead(404);
      res.end("not found");
      return;
    }
    res.writeHead(200, { "content-type": "text/plain; charset=utf-8" });
    res.end(body);
  });
  await new Promise((resolve) => server.listen(0, "127.0.0.1", resolve));
  t.after(() => {
    server.closeAllConnections();
    return new Promise((resolve) => server.close(resolve));
  });
  return `http://127.0.0.1:${server.address().port}`;
}

function run(script, args) {
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [script, ...args], { stdio: ["ignore", "pipe", "pipe"] });
    let stdout = "";
    let stderr = "";
    child.stdout.setEncoding("utf8").on("data", (chunk) => (stdout += chunk));
    child.stderr.setEncoding("utf8").on("data", (chunk) => (stderr += chunk));
    child.on("error", reject);
    child.on("close", (status) => resolve({ status, stdout, stderr }));
  });
}

const pages = {
  "/llms.txt": [
    "# Aronia",
    "- [Documentation](https://getaronia.com/docs.md)",
    "- [Alpha](https://getaronia.com/docs/alpha.md)",
  ].join("\n"),
  "/docs.md": "# Documentation\n\nSee [Alpha](/docs/alpha.md).\n",
  "/docs/alpha.md": "# Alpha\n\nAlpha body.\n",
};

test("the importer refuses to replace a snapshot with fewer than 80% of its pages unless allowed", async (t) => {
  const root = tempRoot(t);
  for (let i = 0; i < 8; i++) {
    fs.writeFileSync(path.join(root.pagesDir, `old-${i}.md`), `# Old ${i}\n`);
  }
  fs.writeFileSync(path.join(root.pagesDir, "index.md"), "# Old index\n");
  const base = await serve(t, pages);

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
  const base = await serve(t, pages);

  const first = await run(root.script, [base]);
  assert.equal(first.status, 0, first.stderr);
  assert.match(first.stdout, /2 docs page\(s\).*\(2 written\)/);
  assert.deepEqual(fs.readdirSync(root.pagesDir).sort(), ["alpha.md", "index.md"]);

  const second = await run(root.script, [base]);
  assert.equal(second.status, 0, second.stderr);
  assert.match(second.stdout, /2 docs page\(s\).*\(0 written\)/);
});
