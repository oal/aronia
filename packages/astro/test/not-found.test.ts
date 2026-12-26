// A real Astro 7 server build (the Node adapter, an on-demand catch-all, a layout that reads a menu):
// the site's 404 page (and a 410 page) carries every tag read to make it, and a failing 404 layout answers.
import { spawn, type ChildProcess } from "node:child_process";
import { randomUUID } from "node:crypto";
import { rmSync } from "node:fs";
import { createServer } from "node:net";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { afterAll, beforeAll, describe, expect, it } from "vitest";

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, "not-found-fixture");
const token = "arp_abcdefghijklmnop";
const running: ChildProcess[] = [];

function run(script: string[], env: Record<string, string>): { child: ChildProcess; output: () => string } {
  const { ARONIA_URL: _, NODE_ENV: __, ...own } = process.env;
  const child = spawn(process.execPath, script, { env: { ...own, ASTRO_TELEMETRY_DISABLED: "1", NODE_ENV: "production", ...env } });
  running.push(child);
  let output = "";
  child.stdout?.on("data", (d: Buffer) => (output += d.toString()));
  child.stderr?.on("data", (d: Buffer) => (output += d.toString()));
  return { child, output: () => output };
}

async function build(env: Record<string, string> = {}): Promise<void> {
  const { child, output } = run([join(here, "build-fixture.mjs"), root], env);
  const code = await new Promise((resolve) => child.on("close", resolve));
  if (code !== 0) throw new Error(`astro build failed:\n${output()}`);
}

function freePort(): Promise<number> {
  return new Promise((resolve, reject) => {
    const server = createServer();
    server.once("error", reject);
    server.listen(0, "127.0.0.1", () => {
      const port = (server.address() as { port: number }).port;
      server.close(() => resolve(port));
    });
  });
}

async function start(built = "plain", env: Record<string, string> = {}) {
  for (let attempt = 0; attempt < 5; attempt++) {
    const port = await freePort();
    // Each server answers with the instance that started it, so an answer from another process that took the port
    // between `freePort` closing and this server binding is not taken for its own.
    const instance = randomUUID();
    const { child, output } = run([join(root, "dist", built, "server", "entry.mjs")], {
      HOST: "127.0.0.1",
      PORT: String(port),
      FIXTURE_INSTANCE: instance,
      ...env,
    });
    const site = `http://127.0.0.1:${port}`;
    let exited = false;
    child.once("close", () => (exited = true));
    const until = Date.now() + 15_000;
    while (!exited && child.exitCode === null && Date.now() < until) {
      try {
        const response = await fetch(`${site}/`, { signal: AbortSignal.timeout(5_000) });
        await response.arrayBuffer();
        if (response.headers.get("x-fixture-instance") === instance) return { site, output };
      } catch {
        // Not listening yet, or another server answered on the port.
      }
      await new Promise((resolve) => setTimeout(resolve, 100));
    }
    if (exited || child.exitCode !== null) {
      // Another process bound the port first: try another one.
      if (/EADDRINUSE/.test(output())) continue;
      throw new Error(`the fixture server exited:\n${output()}`);
    }
    throw new Error(`the fixture server didn't start:\n${output()}`);
  }
  throw new Error("the fixture server couldn't bind a free port.");
}

const get = (url: string, init: RequestInit = {}): Promise<Response> => fetch(url, { signal: AbortSignal.timeout(5_000), ...init });
const tagsOf = (response: Response): string[] => (response.headers.get("Cache-Tag") ?? "").split(",").filter(Boolean);
const wait = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

describe("a built Astro site's error pages", () => {
  beforeAll(async () => {
    await build();
    await build({ STREAM: "1" });
    await build({ NO_500: "1" });
  });
  afterAll(() => {
    for (const child of running) child.kill();
    for (const made of ["dist", "node_modules", ".astro"]) rmSync(join(root, made), { recursive: true, force: true });
  });

  it("tags a 404 page with what the layout and its shell read, for that request only", async () => {
    const { site } = await start();
    const [first, second] = await Promise.all([get(`${site}/missing-a`), get(`${site}/missing-b`)]);
    expect(first.status).toBe(404);
    expect(second.status).toBe(404);
    expect(tagsOf(first)).toEqual(expect.arrayContaining(["r:main:en", "m:main", "l:layout-/missing-a"]));
    expect(tagsOf(first)).not.toContain("l:layout-/missing-b");
    expect(tagsOf(second)).toEqual(expect.arrayContaining(["r:main:en", "m:main", "l:layout-/missing-b"]));
    expect(tagsOf(second)).not.toContain("l:layout-/missing-a");
    expect(first.headers.get("Cache-Control")).toBe("public, max-age=0, s-maxage=31536000, stale-while-revalidate=60");
    expect(await first.text()).toContain('<header data-path="/missing-a">Menu for main</header>');
    expect(await second.text()).toContain('<header data-path="/missing-b">Menu for main</header>');
  });

  it("uses the localized 404 page for a localized missing path", async () => {
    const { site } = await start();
    const response = await get(`${site}/nb/missing-nb`);
    expect(response.status).toBe(404);
    expect(tagsOf(response)).toEqual(expect.arrayContaining(["r:main:en", "m:main", "l:layout-/nb/missing-nb"]));
    expect(await response.text()).toContain("<h1>Ikke funnet</h1>");
  });

  it("tags a 410 page with what its layout read, for that request only", async () => {
    const { site } = await start();
    const [first, second] = await Promise.all([get(`${site}/gone`), get(`${site}/gone-b`)]);
    expect(first.status).toBe(410);
    expect(second.status).toBe(410);
    expect(tagsOf(first)).toEqual(expect.arrayContaining(["r:main:en", "e:gone", "m:main"]));
    expect(tagsOf(first)).not.toContain("e:gone-b");
    expect(tagsOf(second)).toEqual(expect.arrayContaining(["r:main:en", "e:gone-b", "m:main"]));
    expect(tagsOf(second)).not.toContain("e:gone");
    expect(first.headers.get("Cache-Control")).toBe("public, max-age=0, s-maxage=31536000, stale-while-revalidate=60");
    expect(await first.text()).toContain("Nothing here");
    expect(await second.text()).toContain("Nothing here");
  });

  it("keeps a page's own private, no-store empty 404 and its other headers", async () => {
    const { site } = await start();
    const response = await get(`${site}/private-404`);
    expect(response.status).toBe(404);
    expect(response.headers.get("Cache-Control")).toBe("private, no-store");
    expect(response.headers.get("X-Own")).toBe("page-404");
    expect(tagsOf(response)).toEqual(expect.arrayContaining(["m:main", "l:layout-/private-404"]));
    expect(await response.text()).toContain("Nothing here");
  });

  it("leaves an endpoint's explicit empty 404 and its headers alone, for GET and DELETE", async () => {
    const { site } = await start();
    for (const method of ["GET", "DELETE"]) {
      const response = await get(`${site}/endpoint-404`, { method });
      expect(response.status).toBe(404);
      expect(response.headers.get("Cache-Control")).toBe("public, max-age=60");
      expect(response.headers.get("X-Own")).toBe("endpoint-404");
      expect(response.headers.get("Cache-Tag")).toBeNull();
      expect(await response.text()).toBe("");
    }
    const visitor = await get(`${site}/endpoint-404`, { headers: { "x-visitor": "1" } });
    expect(visitor.headers.get("Cache-Control")).toBe("private, max-age=0");
    expect(visitor.headers.get("X-Own")).toBe("endpoint-404");
    expect(await visitor.text()).toBe("");
    const preview = await get(`${site}/endpoint-404`, { headers: { Cookie: `aronia_preview=${token}` } });
    expect(preview.headers.get("Cache-Control")).toBe("private, no-store");
    expect(await preview.text()).toBe("");
  });

  it("answers a page's empty 404 after its POST body was read", async () => {
    const { site } = await start();
    const response = await get(`${site}/post-404`, { method: "POST", body: "hello" });
    expect(response.status).toBe(404);
    expect(response.headers.get("Cache-Control")).toBe("private, no-store");
    expect(response.headers.get("X-Own")).toBe("post-404");
    expect(tagsOf(response)).toEqual(expect.arrayContaining(["m:main", "l:layout-/post-404"]));
    expect(await response.text()).toContain("Nothing here");
  });

  it("answers a failing layout on the 404 page with a plain 404, no-store, no tags, and keeps serving", async () => {
    const { site, output } = await start();
    const before = output().length;
    const broken = await get(`${site}/broken`);
    expect(broken.status).toBe(404);
    expect(broken.headers.get("Cache-Control")).toBe("no-store");
    expect(broken.headers.get("Cache-Tag")).toBeNull();
    expect(broken.headers.get("Content-Type")).toContain("text/plain");
    expect(await broken.text()).toBe("Not found");
    await wait(100);
    const logs = output().slice(before);
    expect(logs.match(/Aronia: the 404 page failed:/g)).toHaveLength(1);
    expect(logs).toContain("AroniaError: Unavailable");
    expect(logs).not.toContain("Unhandled rejection");
    const after = await get(`${site}/page`);
    expect(after.status).toBe(200);
    expect(await after.text()).toContain("<h1>A page</h1>");
  });

  it("answers a failing 404 layout the same way on a site with no 500.astro", async () => {
    const { site, output } = await start("no500");
    const before = output().length;
    const broken = await get(`${site}/broken`);
    expect(broken.status).toBe(404);
    expect(broken.headers.get("Cache-Control")).toBe("no-store");
    expect(broken.headers.get("Cache-Tag")).toBeNull();
    expect(await broken.text()).toBe("Not found");
    await wait(100);
    const logs = output().slice(before);
    expect(logs.match(/Aronia: the 404 page failed:/g)).toHaveLength(1);
    expect(logs).not.toContain("Unhandled rejection");
    expect((await get(`${site}/missing-a`)).status).toBe(404);
  });

  it("keeps a normal page's failing layout on Astro's 500 page and a prerendered page as before", async () => {
    const { site } = await start();
    const broken = await get(`${site}/page-broken`);
    expect(broken.status).toBe(500);
    expect(await broken.text()).toContain("The site's error page");
    const staticPage = await get(`${site}/static`);
    expect(staticPage.status).toBe(200);
    expect(await staticPage.text()).toContain("Static page");
    const page = await get(`${site}/page`);
    expect(page.status).toBe(200);
    expect(tagsOf(page)).toEqual(expect.arrayContaining(["e:page", "p:/page", "m:main", "l:layout-/page"]));
    expect(await page.text()).toContain("A page");
  });

  it("keeps a 404 page's tags and its failing layout's answer with stream: true", async () => {
    const { site } = await start("stream");
    const page = await get(`${site}/page`);
    expect(page.status).toBe(200);
    expect(tagsOf(page)).toEqual(expect.arrayContaining(["e:page", "m:main"]));
    expect(await page.text()).toContain("<h1>A page</h1>");
    const missing = await get(`${site}/missing-stream`);
    expect(missing.status).toBe(404);
    expect(tagsOf(missing)).toEqual(expect.arrayContaining(["r:main:en", "m:main", "l:layout-/missing-stream"]));
    expect(await missing.text()).toContain("Nothing here");
    const broken = await get(`${site}/broken`);
    expect(broken.status).toBe(404);
    expect(broken.headers.get("Cache-Control")).toBe("no-store");
    expect(broken.headers.get("Cache-Tag")).toBeNull();
    expect(await broken.text()).toBe("Not found");
  });

  it("keeps preview and signed-in visitors' 404 pages private", async () => {
    const { site } = await start();
    const previewHeaders = { Cookie: `aronia_preview=${token}` };
    const previewPage = await get(`${site}/page`, { headers: previewHeaders });
    expect(previewPage.status).toBe(200);
    expect(previewPage.headers.get("Cache-Control")).toBe("private, no-store");
    expect(tagsOf(previewPage)).toContain("m:main");
    expect(await previewPage.text()).toContain("A page");
    const previewMissing = await get(`${site}/missing-preview`, { headers: previewHeaders });
    expect(previewMissing.status).toBe(404);
    expect(previewMissing.headers.get("Cache-Control")).toBe("private, no-store");
    expect(tagsOf(previewMissing)).toEqual(expect.arrayContaining(["r:main:en", "m:main", "l:layout-/missing-preview"]));
    expect(await previewMissing.text()).toContain("Nothing here");

    const visitor = await get(`${site}/missing-visitor`, { headers: { "x-visitor": "1" } });
    expect(visitor.status).toBe(404);
    expect(visitor.headers.get("Cache-Control")).toBe("private, max-age=0");
    expect(tagsOf(visitor)).toEqual(expect.arrayContaining(["r:main:en", "m:main", "l:layout-/missing-visitor"]));
    expect(await visitor.text()).toContain("Nothing here");
  });
});
