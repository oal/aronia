import type { APIContext, AstroUserConfig, MiddlewareNext } from "astro";
import { describe, expect, it, vi } from "vitest";
import { ARONIA_URL_MISSING, createClient } from "@aronia-cms/client";
import { aroniaMiddleware } from "../src/index.js";
import { aronia, type AroniaIntegrationOptions } from "../src/integration.js";

interface Plugin {
  renderChunk(code: string, chunk: { isEntry: boolean; fileName: string }): { code: string } | null;
  applyToEnvironment(environment: { name: string }): boolean;
}

/** What the integration adds to the site's configuration. */
function configOf(options?: AroniaIntegrationOptions): AstroUserConfig {
  let added: AstroUserConfig = {};
  const setup = aronia(options).hooks["astro:config:setup"] as unknown as (context: { updateConfig: (config: AstroUserConfig) => void }) => void;
  setup({ updateConfig: (config) => (added = config) });
  return added;
}

describe("the integration (docs/spec/09-security.md#a-sites-pages)", () => {
  it("gives Astro the policy, with what the site allows, and leaves the page's own scripts to it", () => {
    const { csp } = configOf({ contentSecurity: { scripts: ["https://stats.example.org", "'sha256-abc='"], frames: ["https://video.example.org"] } }).security!;
    expect(csp).toEqual({
      algorithm: "SHA-256",
      directives: [
        "default-src 'self'", "img-src 'self' data: https:", "media-src 'self' https:", "font-src 'self' data:", "connect-src 'self'",
        "frame-src 'self' https://video.example.org", "object-src 'none'", "base-uri 'self'", "form-action 'self'",
      ],
      scriptDirective: { resources: ["'self'", "https://stats.example.org"], hashes: ["sha256-abc="] },
      styleDirective: { resources: ["'self'", "'unsafe-inline'"], hashes: [] },
    });
    expect(configOf().security).toBeUndefined();
  });

  it("asks for ARONIA_URL first in the built server's entry, and nowhere else", () => {
    const plugin = configOf().vite!.plugins![0] as unknown as Plugin;
    const entry = plugin.renderChunk("start();", { isEntry: true, fileName: "entry.mjs" })!.code;
    expect(entry).toContain(JSON.stringify(ARONIA_URL_MISSING).slice(0, -1));
    expect(entry.endsWith("start();")).toBe(true);
    expect(plugin.renderChunk("page();", { isEntry: false, fileName: "chunks/page.mjs" })).toBeNull();
    expect([plugin.applyToEnvironment({ name: "ssr" }), plugin.applyToEnvironment({ name: "client" })]).toEqual([true, false]);
    expect(configOf({ requireUrl: false }).vite).toBeUndefined();

    const exit = vi.fn();
    const error = vi.fn();
    const run = (env: Record<string, string>) => new Function("globalThis", "process", "console", "start", entry)({ process: {} }, { env, exit }, { error }, () => {});
    run({ ARONIA_URL: "https://cms.example.com" });
    expect(exit).not.toHaveBeenCalled();
    run({});
    expect([exit.mock.calls, error.mock.calls]).toEqual([[[1]], [[expect.stringContaining(ARONIA_URL_MISSING)]]]);
  });
});

describe("the middleware's protective headers", () => {
  const token = "arp_abcdefghijklmnop";
  const cms = (baseUrl: string) => {
    const fetching: typeof fetch = async (input, init) => {
      const { pathname } = new URL(new Request(input, init).url);
      return pathname === "/api/query/v1/preview"
        ? Response.json({ kind: "preview", site: "main", changesets: [], shared: true, cursor: "1", expiresAt: null, adminOrigin: "https://cms.example.com" })
        : Response.json({ code: "not_found", reason: "route", title: "Not found", status: 404 }, { status: 404 });
    };
    return aroniaMiddleware(createClient({ baseUrl, site: "main", fetch: fetching }), { baseUrl, fetch: fetching, cache: null, revalidateSecret: "" });
  };
  const answer = async (url: string, rendered: Response, baseUrl = "https://cms.example.com", headers: Record<string, string> = {}) => {
    const request = new Request(url, { headers });
    const context = { request, url: new URL(url), locals: {}, isPrerendered: false } as unknown as APIContext;
    return (await cms(baseUrl)(context, (async () => rendered) as MiddlewareNext)) as Response;
  };
  const html = (policy?: string, status = 200) => new Response("<h1>Hi</h1>", { status, headers: { "Content-Type": "text/html", ...(policy ? { "Content-Security-Policy": policy } : {}) } });

  it("says who may frame a page, beside the policy Astro wrote", async () => {
    for (const status of [200, 404, 500]) {
      const page = await answer("https://www.example.com/", html("script-src 'self' 'sha256-abc='", status));
      expect(page.headers.get("Content-Security-Policy")).toBe("script-src 'self' 'sha256-abc='; frame-ancestors 'self'");
      expect([page.headers.get("X-Content-Type-Options"), page.headers.get("Referrer-Policy")]).toEqual(["nosniff", "strict-origin-when-cross-origin"]);
    }
    expect((await answer("https://www.example.com/", html())).headers.get("Content-Security-Policy")).toBe("frame-ancestors 'self'");
    const feed = await answer("https://www.example.com/feed.xml", new Response("<rss/>", { headers: { "Content-Type": "application/rss+xml" } }));
    expect([feed.headers.get("X-Content-Type-Options"), feed.headers.get("Content-Security-Policy")]).toEqual(["nosniff", null]);
  });

  it("lets the admin the CMS confirms frame its preview, and nobody else", async () => {
    const framed = async (admin: string) => (await answer("https://www.example.com/", html(), "https://cms.example.com", { cookie: `aronia_preview=${token}; aronia_preview_admin=${encodeURIComponent(admin)}` })).headers.get("Content-Security-Policy");
    expect(await framed("https://cms.example.com")).toBe("frame-ancestors 'self' https://cms.example.com");
    expect(await framed("https://other.example.com")).toBe("frame-ancestors 'self'");
  });

  it("allows a CMS on this machine for its images only while the page is on this machine too", async () => {
    const policy = "img-src 'self' https:; media-src 'self'";
    expect((await answer("http://localhost:4321/", html(policy), "http://localhost:5180")).headers.get("Content-Security-Policy")).toContain("img-src http://localhost:5180 'self' https:;");
    expect((await answer("https://www.example.com/", html(policy), "http://localhost:5180")).headers.get("Content-Security-Policy")).not.toContain("5180");
  });
});
