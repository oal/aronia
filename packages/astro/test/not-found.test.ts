// A real Astro 7 server build (the Node adapter, an on-demand catch-all, a layout that reads a menu):
// the site's 404 page (and a 410 page) carries every tag read to make it, and a failing 404 layout answers.
import { spawn, type ChildProcess } from "node:child_process";
import { rmSync } from "node:fs";
import { createServer } from "node:net";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { afterAll, beforeAll, describe, expect, it, vi } from "vitest";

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
  const port = await freePort();
  const { output } = run([join(root, "dist", built, "server", "entry.mjs")], { HOST: "127.0.0.1", PORT: String(port), ...env });
  const site = `http://127.0.0.1:${port}`;
  await vi.waitFor(async () => void (await fetch(`${site}/static`, { signal: AbortSignal.timeout(5_000) })), { timeout: 15_000, interval: 100 });
  return { site, output };
}

const get = (url: string, init: RequestInit = {}): Promise<Response> => fetch(url, { signal: AbortSignal.timeout(5_000), ...init });
const tagsOf = (response: Response): string[] => (response.headers.get("Cache-Tag") ?? "").split(",").filter(Boolean);
const wait = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

describe("a built Astro site's error pages", () => {
  beforeAll(async () => {
    await build();
    await build({ STREAM: "1" });
  });
  afterAll(() => {
    for (const child of running) child.kill();
    for (const made of ["dist", "node_modules", ".astro"]) rmSync(join(root, made), { recursive: true, force: true });
  });

  it("tags a 404 page with what the layout read, for that request only", async () => {
    const { site } = await start();
    const [first, second] = await Promise.all([get(`${site}/missing-a`), get(`${site}/missing-b`)]);
    expect(first.status).toBe(404);
    expect(second.status).toBe(404);
    expect(tagsOf(first)).toEqual(expect.arrayContaining(["r:main:en", "m:/missing-a"]));
    expect(tagsOf(first)).not.toContain("m:/missing-b");
    expect(tagsOf(second)).toEqual(expect.arrayContaining(["r:main:en", "m:/missing-b"]));
    expect(tagsOf(second)).not.toContain("m:/missing-a");
    expect(first.headers.get("Cache-Control")).toBe("public, max-age=0, s-maxage=31536000, stale-while-revalidate=60");
    expect(await first.text()).toContain('<header data-path="/missing-a">Menu for /missing-a</header>');
    expect(await second.text()).toContain('<header data-path="/missing-b">Menu for /missing-b</header>');
  });

  it("tags a 410 page with what its layout read, for that request only", async () => {
    const { site } = await start();
    const [first, second] = await Promise.all([get(`${site}/gone`), get(`${site}/gone-b`)]);
    expect(first.status).toBe(410);
    expect(second.status).toBe(410);
    expect(tagsOf(first)).toEqual(expect.arrayContaining(["r:main:en", "e:gone", "m:/gone"]));
    expect(tagsOf(first)).not.toContain("m:/gone-b");
    expect(tagsOf(second)).toEqual(expect.arrayContaining(["r:main:en", "e:gone-b", "m:/gone-b"]));
    expect(tagsOf(second)).not.toContain("m:/gone");
    expect(first.headers.get("Cache-Control")).toBe("public, max-age=0, s-maxage=31536000, stale-while-revalidate=60");
    expect(await first.text()).toContain('<header data-path="/gone">Menu for /gone</header>');
    expect(await second.text()).toContain('<header data-path="/gone-b">Menu for /gone-b</header>');
  });

  it("answers a failing layout on the 404 page with the site's 500 page, no-store, and keeps serving", async () => {
    const { site, output } = await start();
    const before = output().length;
    const broken = await get(`${site}/broken`);
    expect(broken.status).toBe(500);
    expect(broken.headers.get("Cache-Control")).toBe("no-store");
    expect(await broken.text()).toContain("The site's error page");
    // Astro logs a streaming page's error once in its stream and once in render(), as for a normal page
    // (/page-broken below): the middleware adds no log of its own. Check that and no unhandled rejection.
    await wait(100);
    const logs = output().slice(before);
    expect(logs).toContain("AroniaError: Unavailable");
    expect(logs).not.toContain("the 404 page failed");
    expect(logs).not.toContain("Unhandled rejection");
    const after = await get(`${site}/page`);
    expect(after.status).toBe(200);
    expect(await after.text()).toContain("<h1>A page</h1>");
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
    expect(tagsOf(page)).toEqual(expect.arrayContaining(["e:page", "p:/page", "m:/page"]));
    expect(await page.text()).toContain("A page");
  });

  it("keeps a 404 page's tags and its failing layout's answer with stream: true", async () => {
    const { site } = await start("stream");
    const page = await get(`${site}/page`);
    expect(page.status).toBe(200);
    expect(tagsOf(page)).toEqual(expect.arrayContaining(["e:page", "m:/page"]));
    expect(await page.text()).toContain("<h1>A page</h1>");
    const missing = await get(`${site}/missing-stream`);
    expect(missing.status).toBe(404);
    expect(tagsOf(missing)).toEqual(expect.arrayContaining(["r:main:en", "m:/missing-stream"]));
    expect(await missing.text()).toContain("Nothing here");
    const broken = await get(`${site}/broken`);
    expect(broken.status).toBe(500);
    expect(broken.headers.get("Cache-Control")).toBe("no-store");
    expect(await broken.text()).toContain("The site's error page");
  });

  it("keeps preview's private, no-store answers on pages and 404 pages", async () => {
    const { site } = await start();
    const headers = { Cookie: `aronia_preview=${token}` };
    const page = await get(`${site}/page`, { headers });
    expect(page.status).toBe(200);
    expect(page.headers.get("Cache-Control")).toBe("private, no-store");
    expect(tagsOf(page)).toContain("m:/page");
    expect(await page.text()).toContain("A page");
    const missing = await get(`${site}/missing-preview`, { headers });
    expect(missing.status).toBe(404);
    expect(missing.headers.get("Cache-Control")).toBe("private, no-store");
    expect(tagsOf(missing)).toEqual(expect.arrayContaining(["r:main:en", "m:/missing-preview"]));
    expect(await missing.text()).toContain("Nothing here");
  });
});
