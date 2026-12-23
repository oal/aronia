import { createHash } from "node:crypto";
import { describe, expect, it, vi } from "vitest";
import { hashScripts, routerNonce } from "../src/nonce.js";

vi.mock("@tanstack/react-start/server", () => ({}));
const development = vi.hoisted(() => ({ value: false }));
vi.mock("@aronia-cms/client", async (original) => ({ ...(await original<typeof import("@aronia-cms/client")>()), isDevelopment: () => development.value }));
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
      expect(asked).toEqual([]);
      const failed = await handler(preview("https://cms.example.com"), () => new Response("<h1>Failed</h1>", { status: 500, headers: { "Content-Type": "text/html" } }));
      expect(failed.headers.get("Content-Security-Policy")).toMatch(/frame-ancestors 'self' https:\/\/cms\.example\.com$/);
      const stranger = await handler(preview("https://evil.example.net"), () => new Response("<h1>Failed</h1>", { status: 500, headers: { "Content-Type": "text/html" } }));
      expect(stranger.headers.get("Content-Security-Policy")).toMatch(/frame-ancestors 'self'$/);
    } finally {
      vi.unstubAllGlobals();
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
