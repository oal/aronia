import { createHash } from "node:crypto";
import { gzipSync } from "node:zlib";
import { describe, expect, it, vi } from "vitest";
import { ARONIA_URL_MISSING } from "@aronia-cms/client";
import { hashScripts, routerNonce } from "../src/nonce.js";

vi.mock("@tanstack/react-start/server", () => ({}));
const development = vi.hoisted(() => ({ value: false }));
/** Whether the server isn't told where its CMS is: a test counts as development, where `aroniaUrl` has a default. */
const untold = vi.hoisted(() => ({ value: false }));
vi.mock("@aronia-cms/client", async (original) => {
  const client = await original<typeof import("@aronia-cms/client")>();
  const aroniaUrl = (): string => {
    if (untold.value) throw new Error(client.ARONIA_URL_MISSING);
    return client.aroniaUrl();
  };
  return { ...client, isDevelopment: () => development.value, aroniaUrl };
});
const { aroniaHandler, createTagCache } = await import("../src/server.js");

const hashOf = (text: string) => `'sha256-${createHash("sha256").update(text).digest("base64")}'`;
const token = "arp_abcdefghijklmnop";
const page = (path: string, headers: Record<string, string> = {}) => new Request(`https://www.example.com${path}`, { headers });

/** A page as the router renders it, with a script of its own, and one that came with the content. */
function render(): Response {
  const nonce = routerNonce().nonce;
  const attribute = nonce === undefined ? "" : ` nonce="${nonce}"`;
  return new Response(
    `<html><head>${nonce === undefined ? "" : `<meta property="csp-nonce" content="${nonce}"/>`}<style${attribute}>a{}</style></head><body><script>stranger()</script><script${attribute} class="x">own("æ")</script><script${attribute} type="module" src="/a.js"></script></body></html>`,
    { headers: { "Content-Type": "text/html; charset=utf-8", "Cache-Control": "public, s-maxage=60", "Cache-Tag": "e:1", "Aronia-Site": "main" } },
  );
}

describe("contentSecurity", () => {
  it("allows the router's scripts by hash, not the content's, and sends no nonce", async () => {
    const answer = await aroniaHandler({ cache: null, contentSecurity: { scripts: ["https://js.example.com"] } })(page("/"), render);
    const html = await answer.text();
    expect(html).toBe(`<html><head><style>a{}</style></head><body><script>stranger()</script><script class="x">own("æ")</script><script type="module" src="/a.js"></script></body></html>`);
    const policy = answer.headers.get("Content-Security-Policy")!;
    expect(policy).toContain(`script-src 'self' ${hashOf('own("æ")')} https://js.example.com;`);
    expect(policy).toContain("frame-ancestors 'self'");
    expect(policy).not.toContain(hashOf("stranger()"));
    expect(policy).not.toContain("nonce");
    expect([answer.headers.get("X-Content-Type-Options"), answer.headers.get("Referrer-Policy")]).toEqual(["nosniff", "strict-origin-when-cross-origin"]);
    expect([...answer.headers.keys()].filter((k) => k.startsWith("aronia-"))).toEqual([]);
    expect(routerNonce()).toEqual({});
  });

  it("sends a kept page with the policy it was made with", async () => {
    const handler = aroniaHandler({ cache: createTagCache(), contentSecurity: {} });
    let renders = 0;
    const next = () => (renders++, render());
    const [first, second] = [await handler(page("/"), next), await handler(page("/"), next)];
    expect(renders).toBe(1);
    expect(second.headers.get("X-Aronia-Cache")).toBe("hit");
    expect(second.headers.get("Content-Security-Policy")).toBe(first.headers.get("Content-Security-Policy"));
    expect(second.headers.get("Content-Security-Policy")).toContain(hashOf('own("æ")'));
    expect(await second.text()).toBe(await first.text());
  });

  it("keeps a HEAD's answer, which has no scripts to list, from standing in for the page", async () => {
    const cache = createTagCache();
    const handler = aroniaHandler({ cache, contentSecurity: {} });
    const head = () => new Request("https://www.example.com/", { method: "HEAD" });
    const next = (request: Request) => (request.method === "HEAD" ? new Response(null, { headers: render().headers }) : render());
    const uncached = await handler(head(), next);
    expect([uncached.headers.get("Cache-Control"), uncached.headers.get("Content-Security-Policy"), uncached.headers.get("Aronia-Scripts")]).toEqual(["no-store", "frame-ancestors 'self'", null]);
    const whole = await handler(page("/"), next);
    const kept = await handler(head(), next);
    for (const name of ["Cache-Control", "Content-Security-Policy"]) expect(kept.headers.get(name)).toBe(whole.headers.get(name));
    expect([kept.headers.get("X-Aronia-Cache"), kept.headers.get("Content-Security-Policy")]).toEqual(["hit", expect.stringContaining(hashOf('own("æ")'))]);
    const plain = await aroniaHandler({ cache: null })(head(), next);
    expect(plain.headers.get("Cache-Control")).toBe("public, s-maxage=60");
  });

  it("only says who may frame a page without it, and allows any inline script in development", async () => {
    const plain = await aroniaHandler({ cache: null })(page("/"), render);
    expect(plain.headers.get("Content-Security-Policy")).toBe("frame-ancestors 'self'");
    development.value = true;
    try {
      const loose = await aroniaHandler({ cache: null, contentSecurity: {} })(page("/"), render);
      expect(loose.headers.get("Content-Security-Policy")).toContain("script-src 'self' 'unsafe-inline' 'unsafe-eval';");
    } finally {
      development.value = false;
    }
  });

  it("lets the admin's pane frame a preview, by what withRequest read, else by asking", async () => {
    const asked: string[] = [];
    vi.stubGlobal("fetch", async (input: string) => {
      asked.push(input);
      return Response.json({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null, adminOrigin: "https://cms.example.com" });
    });
    try {
      const handler = aroniaHandler({ cache: null, contentSecurity: {}, baseUrl: "https://cms.example.com" });
      const cookies = (admin: string) => ({ headers: { get: (name: string) => (name.toLowerCase() === "cookie" ? `aronia_preview=${token}; aronia_preview_admin=${encodeURIComponent(admin)}` : null) } });
      // Node's Request drops Cookie, which a browser's script may not set either.
      const preview = (admin: string) => new Proxy(page("/"), { get: (target, key) => (key === "headers" ? cookies(admin).headers : Reflect.get(target, key, target)) as unknown });
      const read = await handler(preview("https://cms.example.com"), () => {
        const answer = render();
        answer.headers.set("Aronia-Preview-Admin", "https://cms.example.com");
        return answer;
      });
      expect(read.headers.get("Content-Security-Policy")).toMatch(/frame-ancestors 'self' https:\/\/cms\.example\.com$/);
      // The handler checks the preview token once for the request (a server function uses its answer), never a second time here.
      expect(asked).toEqual(["https://cms.example.com/api/query/v1/preview"]);
      const failed = await handler(preview("https://cms.example.com"), () => new Response("<h1>Failed</h1>", { status: 500, headers: { "Content-Type": "text/html" } }));
      expect(failed.headers.get("Content-Security-Policy")).toMatch(/frame-ancestors 'self' https:\/\/cms\.example\.com$/);
      const stranger = await handler(preview("https://evil.example.net"), () => new Response("<h1>Failed</h1>", { status: 500, headers: { "Content-Type": "text/html" } }));
      expect(stranger.headers.get("Content-Security-Policy")).toMatch(/frame-ancestors 'self'$/);
      expect(asked).toHaveLength(3);
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it("passes a compressed page on as it is, without a policy that would block its scripts", async () => {
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    try {
      const bytes = gzipSync("<h1>Hi</h1>");
      const cache = createTagCache();
      const handler = aroniaHandler({ cache, contentSecurity: {}, frameAncestors: ["https://partner.example.com"] });
      const next = () => new Response(bytes, { headers: { "Content-Type": "text/html", "Content-Encoding": "gzip", "Content-Length": String(bytes.length), "Cache-Control": "public, s-maxage=60", "Cache-Tag": "e:1" } });
      for (const from of ["miss", "hit"]) {
        const answer = await handler(page("/"), next);
        expect([answer.headers.get("X-Aronia-Cache"), answer.headers.get("Content-Encoding"), answer.headers.get("Content-Length")]).toEqual([from, "gzip", String(bytes.length)]);
        expect(answer.headers.get("Content-Security-Policy")).toBe("frame-ancestors 'self' https://partner.example.com");
        expect(answer.headers.get("X-Content-Type-Options")).toBe("nosniff");
        expect(Buffer.from(await answer.arrayBuffer()).equals(bytes)).toBe(true);
      }
      expect(warn.mock.calls.flat().filter((text) => String(text).includes("Content-Encoding"))).toHaveLength(1);
      const own = await handler(page("/own"), () => new Response(bytes, { headers: { "Content-Type": "text/html", "Content-Encoding": "gzip", "Content-Security-Policy": "script-src 'none'" } }));
      expect(own.headers.get("Content-Security-Policy")).toBe("script-src 'none'; frame-ancestors 'self' https://partner.example.com");
    } finally {
      warn.mockRestore();
    }
  });

  it("lets others frame the site, with and without the full policy", async () => {
    const frameAncestors = ["https://partner.example.com"];
    expect((await aroniaHandler({ cache: null, frameAncestors })(page("/"), render)).headers.get("Content-Security-Policy")).toBe("frame-ancestors 'self' https://partner.example.com");
    const full = (await aroniaHandler({ cache: null, frameAncestors, contentSecurity: {} })(page("/"), render)).headers.get("Content-Security-Policy")!;
    expect(full).toContain("script-src 'self' 'sha256-");
    expect(full.endsWith("; frame-ancestors 'self' https://partner.example.com")).toBe(true);
    expect(() => aroniaHandler({ frameAncestors: ["https://a.example.com https://b.example.com"] })).toThrow(/isn't one source/);
  });

  it("starts without ARONIA_URL only when it is given the address, and says how", () => {
    untold.value = true;
    try {
      expect(() => aroniaHandler()).toThrow(ARONIA_URL_MISSING);
      expect(() => aroniaHandler()).toThrow(/aroniaHandler\(\{ baseUrl: cms\.baseUrl \}\)/);
      expect(aroniaHandler({ baseUrl: "https://cms.example.com" })).toBeTypeOf("function");
    } finally {
      untold.value = false;
    }
  });

  it("refuses a source that isn't one when the server starts", () => {
    expect(() => aroniaHandler({ contentSecurity: { scripts: ["https://a.example.com; script-src *"] } })).toThrow(/isn't one source/);
  });
});

describe("hashScripts", () => {
  it("leaves out a script that took another's nonce with an unclosed quote", async () => {
    const { hashes } = await hashScripts(`<script a='</p><script nonce="N">own()</script><p>'>stranger()</script>`, "N");
    expect(hashes.map((h) => `'${h}'`)).not.toContain(hashOf("stranger()"));
  });
  it("hashes the text as the browser reads it", async () => {
    const { hashes } = await hashScripts(`<script nonce="N">a\r\nb</script>`, "N");
    expect(hashes.map((h) => `'${h}'`)).toEqual([hashOf("a\nb")]);
  });
});
