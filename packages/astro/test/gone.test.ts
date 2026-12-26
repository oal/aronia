import { spawn, type ChildProcess } from "node:child_process";
import { rmSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { afterAll, describe, expect, it } from "vitest";
import { startBuiltServer } from "./built-server.js";

/**
 * A real Astro 7 build (output "static", the Node adapter, an on-demand catch-all) whose 404.astro is prerendered:
 * a gone path (410) has no site 404 page there, so the middleware answers a short plain HTML body with status 410,
 * the page's cache headers and tags, and logs no error for the request.
 */
describe("a static Astro build with a prerendered 404 page", () => {
  const root = join(dirname(fileURLToPath(import.meta.url)), "gone-fixture");
  const runner = join(dirname(fileURLToPath(import.meta.url)), "build-fixture.mjs");

  afterAll(() => {
    rmSync(join(root, "dist"), { recursive: true, force: true });
    rmSync(join(root, "node_modules"), { recursive: true, force: true });
    rmSync(join(root, ".astro"), { recursive: true, force: true });
  });

  const build = () =>
    new Promise<void>((resolve, reject) => {
      const child = spawn(process.execPath, [runner, root], { env: { ...process.env, ASTRO_TELEMETRY_DISABLED: "1" } });
      let output = "";
      child.stdout.on("data", (d: Buffer) => (output += d.toString()));
      child.stderr.on("data", (d: Buffer) => (output += d.toString()));
      child.on("close", (code) => (code === 0 ? resolve() : reject(new Error(`astro build failed:\n${output}`))));
    });

  const stop = (child: ChildProcess) =>
    new Promise<void>((resolve) => {
      if (child.exitCode !== null) {
        resolve();
        return;
      }
      child.once("close", () => resolve());
      child.kill();
    });

  it("answers 410 with a plain HTML body, its cache tags and no error logged for the request", async () => {
    await build();
    const { child, site, output } = await startBuiltServer(join(root, "dist", "server", "entry.mjs"));
    try {
      const before = output().length;
      for (let i = 0; i < 2; i++) {
        const response = await fetch(`${site}/gone`);
        expect(response.status).toBe(410);
        expect(response.headers.get("Content-Type")).toContain("text/html");
        expect(response.headers.get("Cache-Tag")?.split(",")).toEqual(expect.arrayContaining(["r:main:en", "e:gone"]));
        expect(response.headers.get("Cache-Control")).toContain("s-maxage");
        const body = await response.text();
        expect(body).toContain("<!doctype html>");
        expect(body).toContain("Gone");
        expect(body).not.toContain("Site not found");
      }
      await new Promise((resolve) => setTimeout(resolve, 50));
      const after = output().slice(before);
      expect(after).not.toContain("ERROR");
      expect(after).not.toContain("Unexpectedly unable");
      expect(after).not.toContain("Call rewriting");
      expect(after).not.toContain("the 404 page failed");

      const missing = await fetch(`${site}/missing`);
      expect(missing.status).toBe(404);
      expect(missing.headers.get("Cache-Tag")).toBeNull();
      expect(missing.headers.get("Cache-Control")).toBeNull();
      expect(await missing.text()).toContain("Site not found");
    } finally {
      await stop(child);
    }
  }, 120_000);
});
