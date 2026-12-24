// A built site whose client alone knows where the CMS is: no ARONIA_URL, and no integration in its configuration.
import { spawn, type ChildProcess } from "node:child_process";
import { rmSync } from "node:fs";
import { createServer, type Server } from "node:http";
import type { AddressInfo } from "node:net";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { afterAll, beforeAll, describe, expect, it, vi } from "vitest";
import { ARONIA_URL_MISSING } from "@aronia-cms/client";

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, "fixture-server");
const token = "arp_abcdefghijklmnop";
const admin = "https://cms.example.com";

const asked: string[] = [];
let cms: Server;
const running: ChildProcess[] = [];

const portOf = (server: Server) => (server.address() as AddressInfo).port;
const listen = (server: Server) => new Promise<Server>((resolve) => server.listen(0, "127.0.0.1", () => resolve(server)));

/** Runs a script to its end, or until it is ready. */
function run(script: string[], env: Record<string, string>): { child: ChildProcess; output: () => string } {
  const { ARONIA_URL: _, NODE_ENV: __, VITEST: ___, ...own } = process.env;
  const child = spawn(process.execPath, script, { env: { ...own, ASTRO_TELEMETRY_DISABLED: "1", NODE_ENV: "production", ...env } });
  running.push(child);
  let output = "";
  child.stdout!.on("data", (d: Buffer) => (output += d.toString()));
  child.stderr!.on("data", (d: Buffer) => (output += d.toString()));
  return { child, output: () => output };
}

async function start(env: Record<string, string>) {
  const free = await listen(createServer());
  const port = portOf(free);
  await new Promise((resolve) => free.close(resolve));
  const { output } = run([join(root, "dist", "server", "entry.mjs")], { HOST: "127.0.0.1", PORT: String(port), ...env });
  const site = `http://127.0.0.1:${port}`;
  await vi.waitFor(async () => void (await fetch(`${site}/`)), { timeout: 15_000, interval: 100 });
  return { site, output };
}

describe("a built site without ARONIA_URL and without the integration", () => {
  beforeAll(async () => {
    cms = await listen(createServer((request, response) => {
      asked.push(`${request.method} ${request.url}`);
      const preview = request.url === "/api/query/v1/preview" && request.headers.authorization === `Bearer ${token}`;
      response.writeHead(preview ? 200 : 404, { "Content-Type": "application/json" });
      response.end(JSON.stringify(preview
        ? { kind: "preview", site: "main", changesets: [], shared: true, cursor: "1", expiresAt: null, adminOrigin: admin }
        : { code: "not_found", reason: "route", title: "Not found", status: 404 }));
    }));
    const { child, output } = run([join(here, "build-fixture.mjs"), root], {});
    const code = await new Promise((resolve) => child.on("close", resolve));
    if (code !== 0) throw new Error(`astro build failed:\n${output()}`);
  });
  afterAll(() => {
    for (const child of running) child.kill();
    cms?.close();
    for (const made of ["dist", "node_modules", ".astro"]) rmSync(join(root, made), { recursive: true, force: true });
  });

  it("answers its pages, checks a preview and sends its counts with the client's address", async () => {
    const { site, output } = await start({ CMS_ADDRESS: `http://127.0.0.1:${portOf(cms)}`, ARONIA_STATISTICS_TOKEN: "art_counts" });
    const page = await fetch(`${site}/`);
    expect([page.status, await page.text(), output()]).toEqual([200, expect.stringContaining("<h1>Home</h1>"), expect.not.stringContaining("ARONIA_URL")]);
    expect(page.headers.get("Content-Security-Policy")).toBe("frame-ancestors 'self' https://partner.example.com");

    const preview = await fetch(`${site}/`, { headers: { Cookie: `aronia_preview=${token}; aronia_preview_admin=${encodeURIComponent(admin)}` } });
    expect([preview.status, preview.headers.get("Content-Security-Policy")]).toEqual([200, `frame-ancestors 'self' https://partner.example.com ${admin}`]);
    expect(asked).toContain("GET /api/query/v1/preview");
    expect((await fetch(`${site}/__aronia/preview?path=/`)).status).toBe(200);

    // As many missing pages, asked for by a bot, as are sent without waiting for more.
    const bot = { "User-Agent": "Mozilla/5.0 (compatible; GPTBot/1.2; +https://openai.com/gptbot)" };
    await Promise.all(Array.from({ length: 100 }, () => fetch(`${site}/missing`, { headers: bot }).then((r) => r.text())));
    await vi.waitFor(() => expect(asked).toContain("POST /api/authoring/v1/statistics/collect"), { timeout: 15_000, interval: 100 });
  });

  it("says what is missing when the client has no address either", async () => {
    const { site, output } = await start({});
    expect((await fetch(`${site}/`)).status).toBe(500);
    expect(output()).toContain(ARONIA_URL_MISSING);
  });
});
