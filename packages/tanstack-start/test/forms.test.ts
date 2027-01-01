import { createHash } from "node:crypto";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { createTagCache } from "@aronia-cms/client";
import { FORM_ENDPOINT, SENT_COOKIE, VISITOR_ADDRESS_HEADER, VISITOR_GROUPS_HEADER } from "@aronia-cms/forms";
import { previewTokenOfRequest } from "@aronia-cms/preview";

const headers = new Map<string, string>();
const responseHeaders = new Map<string, string>();
let responseStatus = 200;
let rendering: Request | null = null;

vi.mock("@tanstack/react-start/server", () => ({
  getRequest: () => rendering ?? new Request("https://www.example.com/"),
  getRequestHeader: (name: string) => (rendering ?? new Request("https://www.example.com/")).headers.get(name) ?? undefined,
  getRequestUrl: () => new URL((rendering ?? new Request("https://www.example.com/")).url),
  getResponseHeader: (name: string) => responseHeaders.get(name),
  setResponseHeader: (name: string, value: string) => void responseHeaders.set(name, value),
  setResponseStatus: (code: number) => void (responseStatus = code),
}));

const { aroniaHandler, currentFormPost, formStateOf, bypassesPageCacheForForm } = await import("../src/server.js");

const FORM = "0195f0e0-0000-7000-8000-000000000001";
const SITE = "https://www.example.com";
const PREVIEW_TOKEN = "arp_abcdefghijklmnop";
const PREVIEW_SESSION = { kind: "preview", site: "docs", changesets: [], shared: true, expiresAt: null };

interface CmsCall {
  url: string;
  headers: Headers;
  body: Record<string, unknown> | null;
}

function cmsAnswer(answer: (call: CmsCall) => Response | Promise<Response>) {
  const calls: CmsCall[] = [];
  const fetchImpl: typeof fetch = async (input, init) => {
    const request = new Request(input, init);
    const text = request.method === "GET" ? "" : await request.text();
    const call = { url: request.url, headers: request.headers, body: text.length === 0 ? null : (JSON.parse(text) as Record<string, unknown>) };
    if (new URL(request.url).pathname === "/api/query/v1/preview") {
      return request.headers.get("authorization") === `Bearer ${PREVIEW_TOKEN}`
        ? Response.json(PREVIEW_SESSION)
        : Response.json({ code: "unauthenticated", reason: "invalidToken", title: "No", status: 401 }, { status: 401 });
    }
    calls.push(call);
    return answer(call);
  };
  return { fetchImpl, calls };
}

function post(path: string, body: string, contentType = "application/json", extra: Record<string, string> = {}): Request {
  return new Request(`${path.startsWith("http") ? path : SITE + path}`, { method: "POST", headers: { "Content-Type": contentType, ...extra }, body });
}

const jsonBody = (answers: Record<string, unknown> = { name: "Ada", email: "ada@example.com" }) =>
  JSON.stringify({ id: "0195f0e0-0000-7000-8000-000000000002", form: FORM, locale: "en", page: "/contact", instance: "0", answers, hidden: "" });

const plainBody = (fields: Record<string, string> = {}) => {
  const params = new URLSearchParams({ form: FORM, locale: "en", page: "/contact", instance: "0", "answers[name]": "Plain Ada", "answers[email]": "plain@example.com", hidden: "" });
  for (const [key, value] of Object.entries(fields)) params.set(key, value);
  return params.toString();
};

const sent = () => Response.json({ status: "sent", successMessage: "Thank you for your message.", successPage: null });
const problems = () => Response.json({ status: "problems", problems: { email: "Enter a valid email address." } }, { status: 422 });

beforeEach(() => {
  headers.clear();
  responseHeaders.clear();
  responseStatus = 200;
  rendering = null;
  delete process.env["ARONIA_FORMS_TOKEN"];
});

describe("aroniaHandler with forms", () => {
  it("needs a visitorAddress function to mount forms, with no default", () => {
    expect(() => aroniaHandler({ baseUrl: "https://cms.example.com", forms: {} as never })).toThrow(TypeError);
    expect(() => aroniaHandler({ baseUrl: "https://cms.example.com" })).not.toThrow();
  });

  it("mounts POST /__aronia/form: same origin, JSON answer, visitor address and token from the environment", async () => {
    process.env["ARONIA_FORMS_TOKEN"] = "ars_env_token";
    const seen: string[] = [];
    const { fetchImpl, calls } = cmsAnswer(sent);
    const handler = aroniaHandler({
      baseUrl: "https://cms.example.com",
      fetch: fetchImpl,
      forms: {
        visitorAddress: (request) => {
          seen.push(request.url);
          return "203.0.113.50";
        },
      },
    });
    const app = async () => new Response("app");
    const answer = await handler(post(FORM_ENDPOINT, jsonBody()), app);
    expect(answer.status).toBe(200);
    expect(answer.headers.get("Cache-Control")).toBe("no-store");
    expect(await answer.json()).toEqual({ status: "sent", successMessage: "Thank you for your message.", successPage: null });
    expect(seen).toEqual([`${SITE}${FORM_ENDPOINT}`]);
    expect(calls).toHaveLength(1);
    expect(calls[0]!.url).toBe("https://cms.example.com/api/authoring/v1/forms/submit");
    expect(calls[0]!.headers.get("Authorization")).toBe("Bearer ars_env_token");
    expect(calls[0]!.headers.get(VISITOR_ADDRESS_HEADER)).toBe("203.0.113.50");
    expect(calls[0]!.body).toMatchObject({ form: FORM, site: "main", locale: "en", page: "/contact" });
  });

  it("passes publicOrigins to the form endpoint and the preview entry behind a proxy", async () => {
    const origin = "https://public.example.com";
    const other = "https://other.example.org";
    const internal = "http://internal.example";
    const formAt = (sentBy = origin) => post(`${internal}${FORM_ENDPOINT}`, jsonBody(), "application/json", { Origin: sentBy });
    const previewAt = (sentBy = origin) =>
      post(`${internal}/__aronia/preview`, new URLSearchParams({ token: PREVIEW_TOKEN, path: "/contact" }).toString(), "application/x-www-form-urlencoded", { Origin: sentBy });

    const { fetchImpl } = cmsAnswer(sent);
    const without = aroniaHandler({ baseUrl: "https://cms.example.com", fetch: fetchImpl, forms: { visitorAddress: () => null, token: "ars_token" } });
    expect((await without(formAt(), async () => new Response("app"))).status).toBe(403);
    expect((await without(previewAt(), async () => new Response("app"))).status).toBe(403);

    const withOrigins = aroniaHandler({ baseUrl: "https://cms.example.com", fetch: fetchImpl, forms: { visitorAddress: () => null, token: "ars_token" }, publicOrigins: [origin] });
    expect((await withOrigins(formAt(), async () => new Response("app"))).status).toBe(200);
    expect((await withOrigins(previewAt(), async () => new Response("app"))).status).toBe(303);
    expect((await withOrigins(formAt(other), async () => new Response("app"))).status).toBe(403);
    expect((await withOrigins(previewAt(other), async () => new Response("app"))).status).toBe(403);
  });

  it("sends the handler's site option, and forms.site wins over it", async () => {
    const { fetchImpl, calls } = cmsAnswer(sent);
    const fromHandler = aroniaHandler({ baseUrl: "https://cms.example.com", fetch: fetchImpl, site: "shop", forms: { visitorAddress: () => null, token: "ars_token" } });
    const answer = await fromHandler(post(FORM_ENDPOINT, jsonBody()), async () => new Response("app"));
    expect(answer.status).toBe(200);
    expect(calls[0]!.body!["site"]).toBe("shop");
    const { fetchImpl: fetch2, calls: calls2 } = cmsAnswer(sent);
    const fromForms = aroniaHandler({ baseUrl: "https://cms.example.com", fetch: fetch2, site: "shop", forms: { site: "docs", visitorAddress: () => null, token: "ars_token" } });
    await fromForms(post(FORM_ENDPOINT, jsonBody()), async () => new Response("app"));
    expect(calls2[0]!.body!["site"]).toBe("docs");
  });

  it("answers GET 405, another origin 403, a bad media type 415 and malformed JSON 400, all no-store", async () => {
    const { fetchImpl, calls } = cmsAnswer(sent);
    const handler = aroniaHandler({ baseUrl: "https://cms.example.com", fetch: fetchImpl, forms: { visitorAddress: () => null } });
    const app = async () => new Response("app");
    const get = await handler(new Request(`${SITE}${FORM_ENDPOINT}`), app);
    expect([get.status, get.headers.get("Allow"), get.headers.get("Cache-Control")]).toEqual([405, "POST", "no-store"]);
    const cross = await handler(post(FORM_ENDPOINT, jsonBody(), "application/json", { "Sec-Fetch-Site": "cross-site" }), app);
    expect([cross.status, await cross.json()]).toEqual([403, { status: "error" }]);
    const media = await handler(post(FORM_ENDPOINT, "x", "text/plain"), app);
    expect(media.status).toBe(415);
    const bad = await handler(post(FORM_ENDPOINT, "{"), app);
    expect([bad.status, await bad.json()]).toEqual([400, { status: "error" }]);
    expect(calls).toHaveLength(0);
    expect(get.headers.get("X-Content-Type-Options")).toBe("nosniff");
    expect(get.headers.get("Referrer-Policy")).toBe("strict-origin-when-cross-origin");
  });

  it("sends the visitor groups from the handler's visitor hook", async () => {
    const { fetchImpl, calls } = cmsAnswer(sent);
    const handler = aroniaHandler({
      baseUrl: "https://cms.example.com",
      fetch: fetchImpl,
      visitor: () => ({ groups: ["members", "staff"] }),
      forms: { visitorAddress: () => "203.0.113.51", token: "ars_token" },
    });
    const answer = await handler(post(FORM_ENDPOINT, jsonBody()), async () => new Response("app"));
    expect(answer.status).toBe(200);
    expect(calls[0]!.headers.get(VISITOR_GROUPS_HEADER)).toBe("members,staff");
  });

  it("passes a plain post's success on with 303, the sent cookie and a fresh query parameter", async () => {
    const { fetchImpl } = cmsAnswer(sent);
    const handler = aroniaHandler({ baseUrl: "https://cms.example.com", fetch: fetchImpl, forms: { visitorAddress: () => null, token: "ars_token" } });
    const answer = await handler(post(FORM_ENDPOINT, plainBody(), "application/x-www-form-urlencoded"), async () => new Response("app"));
    expect(answer.status).toBe(303);
    expect(answer.headers.get("Cache-Control")).toBe("no-store");
    expect(answer.headers.get("Location")).toMatch(/^\/contact\?aronia_form=[0-9a-f]{32}$/);
    expect(answer.headers.get("Set-Cookie")).toBe(`${SENT_COOKIE}=${FORM}:0; Max-Age=60; Path=/; HttpOnly; SameSite=Lax; Secure`);
  });

  it("draws the posted page again with 422 in the site's own render, with the answers and errors from the form post", async () => {
    const { fetchImpl } = cmsAnswer(problems);
    const handler = aroniaHandler({ baseUrl: "https://cms.example.com", fetch: fetchImpl, forms: { visitorAddress: () => null, token: "ars_token" } });
    const appCalls: Request[] = [];
    const app = async (request: Request) => {
      appCalls.push(request);
      const post = currentFormPost();
      const state = formStateOf(FORM, 0);
      const html = `<html lang="en"><body><form data-aronia-form=""><input name="answers[name]" value="${post?.answers["name"]?.[0] ?? ""}"/><p class="aronia-form-error">${post?.problems["email"] ?? ""}</p><p class="from-state">${state?.sent === false ? "post" : ""}</p></form></body></html>`;
      return new Response(html, { status: 200, headers: { "Content-Type": "text/html; charset=utf-8", "Cache-Tag": "e:form" } });
    };
    const answer = await handler(post(FORM_ENDPOINT, plainBody({ "answers[email]": "bad" }), "application/x-www-form-urlencoded", { Cookie: "theme=dark" }), app);
    expect(answer.status).toBe(422);
    expect(answer.headers.get("Cache-Control")).toBe("no-store");
    expect(answer.headers.get("Cache-Tag")).toBeNull();
    expect(answer.headers.get("X-Aronia-Cache")).toBeNull();
    const html = await answer.text();
    expect(html).toContain('value="Plain Ada"');
    expect(html).toContain("Enter a valid email address.");
    expect(html).toContain('<p class="from-state">post</p>');
    expect(appCalls).toHaveLength(1);
    expect(appCalls[0]!.method).toBe("GET");
    expect(appCalls[0]!.url).toBe("https://www.example.com/contact");
    expect(appCalls[0]!.headers.get("cookie")).toBe("theme=dark");
    expect(appCalls[0]!.headers.get("content-type")).toBeNull();
  });

  it("carries each request's app handler so two form posts at once each draw their own page", async () => {
    const { fetchImpl } = cmsAnswer(async (call) => {
      const name = (call.body?.["answers"] as Record<string, string> | undefined)?.["name"] ?? "";
      // The A request's CMS answer waits, so B mounts and finishes while A is still waiting.
      if (name === "UNIQUE-A-830") await new Promise((resolve) => setTimeout(resolve, 60));
      return problems();
    });
    const handler = aroniaHandler({ baseUrl: "https://cms.example.com", fetch: fetchImpl, forms: { visitorAddress: () => null, token: "ars_token" } });
    const nextForA = async () => new Response(`A page ${currentFormPost()?.answers["name"]?.[0] ?? ""}`, { status: 200, headers: { "Content-Type": "text/html; charset=utf-8" } });
    const nextForB = async () => new Response(`B page ${currentFormPost()?.answers["name"]?.[0] ?? ""}`, { status: 200, headers: { "Content-Type": "text/html; charset=utf-8" } });
    const [a, b] = await Promise.all([
      handler(post(FORM_ENDPOINT, plainBody({ "answers[name]": "UNIQUE-A-830" }), "application/x-www-form-urlencoded"), nextForA),
      handler(post(FORM_ENDPOINT, plainBody({ "answers[name]": "UNIQUE-B-830" }), "application/x-www-form-urlencoded"), nextForB),
    ]);
    expect(a.status).toBe(422);
    expect(await a.text()).toBe("A page UNIQUE-A-830");
    expect(b.status).toBe(422);
    expect(await b.text()).toBe("B page UNIQUE-B-830");
  });

  it("keeps the request's address, context and signal on the page drawn again", async () => {
    const { fetchImpl } = cmsAnswer(problems);
    const handler = aroniaHandler({ baseUrl: "https://cms.example.com", fetch: fetchImpl, forms: { visitorAddress: () => null, token: "ars_token" } });
    const controller = new AbortController();
    const original = new Request(`${SITE}${FORM_ENDPOINT}`, {
      method: "POST",
      headers: { "Content-Type": "application/x-www-form-urlencoded" },
      body: plainBody({ "answers[email]": "bad" }),
      signal: controller.signal,
    });
    const context = { clientAddress: "203.0.113.9" };
    Object.defineProperty(original, "ip", { value: "203.0.113.9", configurable: true });
    Object.defineProperty(original, "context", { value: context, configurable: true });
    let seen: (Request & { ip?: string; context?: unknown }) | null = null;
    const answer = await handler(original, async (request) => {
      seen = request as Request & { ip?: string; context?: unknown };
      return new Response("<html><body>ok</body></html>", { status: 200, headers: { "Content-Type": "text/html; charset=utf-8" } });
    });
    expect(answer.status).toBe(422);
    expect(seen).not.toBeNull();
    const drawn = seen!;
    expect(drawn.method).toBe("GET");
    expect(drawn.ip).toBe("203.0.113.9");
    expect(drawn.context).toBe(context);
    controller.abort();
    expect(drawn.signal.aborted).toBe(true);
  });

  it("removes the configured tag header from the page drawn again", async () => {
    const { fetchImpl } = cmsAnswer(problems);
    const handler = aroniaHandler({ baseUrl: "https://cms.example.com", fetch: fetchImpl, tagHeader: "Surrogate-Key", forms: { visitorAddress: () => null, token: "ars_token" } });
    const answer = await handler(post(FORM_ENDPOINT, plainBody({ "answers[email]": "bad" }), "application/x-www-form-urlencoded"), async () =>
      new Response("<html><body>ok</body></html>", { status: 200, headers: { "Content-Type": "text/html; charset=utf-8", "Surrogate-Key": "e:1", "Cache-Tag": "e:1" } }));
    expect(answer.status).toBe(422);
    expect(answer.headers.get("Surrogate-Key")).toBeNull();
    expect(answer.headers.get("Cache-Tag")).toBeNull();
    expect(answer.headers.get("X-Content-Type-Options")).toBe("nosniff");
    expect(answer.headers.get("Referrer-Policy")).toBe("strict-origin-when-cross-origin");
  });

  it("draws the posted page again with 503 and the notice when the CMS is down, and logs no answer", async () => {
    const warnings: string[] = [];
    vi.spyOn(console, "warn").mockImplementation((...args: unknown[]) => void warnings.push(args.map(String).join(" ")));
    const { fetchImpl } = cmsAnswer(() => Response.json({}, { status: 503 }));
    const handler = aroniaHandler({ baseUrl: "https://cms.example.com", fetch: fetchImpl, forms: { visitorAddress: () => null, token: "ars_token" } });
    const app = async () => {
      const post = currentFormPost();
      return new Response(`<html><body><p class="aronia-form-notice">Something went wrong. Your answers are still here. Please try again.</p><input name="answers[name]" value="${post?.answers["name"]?.[0] ?? ""}"/></body></html>`, {
        status: 200,
        headers: { "Content-Type": "text/html; charset=utf-8" },
      });
    };
    const answer = await handler(post(FORM_ENDPOINT, plainBody({ "answers[name]": "UNIQUE-ANSWER-830" }), "application/x-www-form-urlencoded"), app);
    expect(answer.status).toBe(503);
    expect(answer.headers.get("Cache-Control")).toBe("no-store");
    const html = await answer.text();
    expect(html).toContain("Please try again.");
    expect(html).toContain("UNIQUE-ANSWER-830");
    expect(warnings.join("\n")).not.toContain("UNIQUE-ANSWER-830");
  });

  it("uses the preview the site resolved for the post, with its site, and leaves the visitor's groups out", async () => {
    const { fetchImpl, calls } = cmsAnswer(sent);
    const handler = aroniaHandler({
      baseUrl: "https://cms.example.com",
      fetch: fetchImpl,
      visitor: () => ({ groups: ["members"] }),
      forms: { visitorAddress: () => null, token: "ars_token" },
    });
    const inPreview = post(FORM_ENDPOINT, jsonBody(), "application/json", { Cookie: `aronia_preview=${PREVIEW_TOKEN}` });
    const answer = await handler(inPreview, async () => new Response("app"));
    expect(answer.status).toBe(200);
    expect(calls).toHaveLength(1);
    expect(calls[0]!.body!["previewToken"]).toBe(PREVIEW_TOKEN);
    expect(calls[0]!.body!["site"]).toBe("docs");
    expect(calls[0]!.headers.get(VISITOR_GROUPS_HEADER)).toBeNull();

    // A stale preview cookie is ignored: the post goes through as published, with no preview token.
    const { fetchImpl: staleFetch, calls: staleCalls } = cmsAnswer(sent);
    const staleHandler = aroniaHandler({ baseUrl: "https://cms.example.com", fetch: staleFetch, forms: { visitorAddress: () => null, token: "ars_token" } });
    const stale = await staleHandler(post(FORM_ENDPOINT, jsonBody(), "application/json", { Cookie: "aronia_preview=arp_aaaaaaaaaaaaaaaa" }), async () => new Response("app"));
    expect(stale.status).toBe(200);
    expect(staleCalls).toHaveLength(1);
    expect(staleCalls[0]!.body!).not.toHaveProperty("previewToken");
  });

  it("draws a preview's plain post again with 422 and the preview cookie forwarded", async () => {
    const { fetchImpl } = cmsAnswer(problems);
    const handler = aroniaHandler({ baseUrl: "https://cms.example.com", fetch: fetchImpl, forms: { visitorAddress: () => null, token: "ars_token" } });
    let seenCookie: string | null = null;
    const app = async (request: Request) => {
      seenCookie = request.headers.get("cookie");
      return new Response(`<html><body><p class="aronia-form-preview">Preview: nothing is sent or stored.</p><p>${currentFormPost()?.problems["email"]}</p></body></html>`, {
        status: 200,
        headers: { "Content-Type": "text/html; charset=utf-8" },
      });
    };
    const answer = await handler(post(FORM_ENDPOINT, plainBody({ "answers[email]": "bad" }), "application/x-www-form-urlencoded", { Cookie: `aronia_preview=${PREVIEW_TOKEN}` }), app);
    expect(answer.status).toBe(422);
    expect(answer.headers.get("Cache-Control")).toBe("no-store");
    expect(seenCookie).toContain(`aronia_preview=${PREVIEW_TOKEN}`);
    const html = await answer.text();
    expect(html).toContain("aronia-form-preview");
    expect(html).toContain("Enter a valid email address.");
  });
});

describe("the posted page in a browser with JavaScript", () => {
  const plain = "application/x-www-form-urlencoded";
  const page = () => new Response("<html><head><title>Contact</title></head><body>ok</body></html>", { headers: { "Content-Type": "text/html; charset=utf-8" } });

  it("gives the browser the page's own address before the router starts, with the script's hash in the policy", async () => {
    vi.stubEnv("DEV", false);
    try {
      const { fetchImpl } = cmsAnswer(problems);
      const handler = aroniaHandler({ baseUrl: "https://cms.example.com", fetch: fetchImpl, cache: null, contentSecurity: {}, forms: { visitorAddress: () => null, token: "ars_token" } });
      const answer = await handler(post(FORM_ENDPOINT, plainBody({ page: "/contact</script>" }), plain), async () => page());
      expect(answer.status).toBe(422);
      const html = await answer.text();
      const script = /<head><script>(.*?)<\/script>/.exec(html)?.[1] ?? "";
      expect(script).toBe('history.replaceState(null,"","/contact\\u003c/script>");document.currentScript.remove()');
      const hash = createHash("sha256").update(script).digest("base64");
      expect(answer.headers.get("Content-Security-Policy")).toContain(`'sha256-${hash}'`);
      const ordinary = await handler(new Request(`${SITE}/contact`), async () => page());
      expect(await ordinary.text()).not.toContain("replaceState");
    } finally {
      vi.unstubAllEnvs();
    }
  });

  it("keeps the page drawn again out of the page cache, and draws it in the preview the post was sent in", async () => {
    const { fetchImpl } = cmsAnswer(problems);
    const handler = aroniaHandler({ baseUrl: "https://cms.example.com", fetch: fetchImpl, cache: createTagCache(), forms: { visitorAddress: () => null, token: "ars_token" } });
    const app = async () => new Response(`page ${currentFormPost()?.answers["name"]?.[0] ?? "without answers"}`, { headers: { "Content-Type": "text/html", "Cache-Tag": "e:1" } });
    expect(await (await handler(post(FORM_ENDPOINT, plainBody(), plain), app)).text()).toBe("page Plain Ada");
    expect(await (await handler(new Request(`${SITE}/contact`), app)).text()).toBe("page without answers");

    let token: string | null = null;
    const inSlot = post(FORM_ENDPOINT, plainBody(), plain, { Referer: `${SITE}/contact?aronia_slot=slot12345`, "Sec-Fetch-Site": "same-origin", "Sec-Fetch-Dest": "document", Cookie: `aronia_preview_s_slot12345=${PREVIEW_TOKEN}` });
    await handler(inSlot, async (request) => {
      token = previewTokenOfRequest(request);
      return page();
    });
    expect(token).toBe(PREVIEW_TOKEN);
  });

  it("sends nothing when the preview's check fails", async () => {
    vi.spyOn(console, "warn").mockImplementation(() => {});
    let submits = 0;
    const fetchImpl: typeof fetch = async (input) => {
      if (String(input instanceof Request ? input.url : input).endsWith("/preview")) return Response.json({}, { status: 503 });
      submits++;
      return sent();
    };
    const handler = aroniaHandler({ baseUrl: "https://cms.example.com", fetch: fetchImpl, forms: { visitorAddress: () => null, token: "ars_token" } });
    const answer = await handler(post(FORM_ENDPOINT, jsonBody(), "application/json", { Cookie: `aronia_preview=${PREVIEW_TOKEN}` }), async () => page());
    expect([answer.status, submits]).toEqual([503, 0]);
  });
});

describe("the page cache and the message after a 303", () => {
  it("never answers a request with the sent cookie or the form's query parameter from the cache, and answers it no-store", async () => {
    let renders = 0;
    const app = async (request: Request) => {
      renders++;
      return new Response(`render ${renders} ${new URL(request.url).pathname}`, { headers: { "Cache-Tag": "e:1", "Content-Type": "text/html" } });
    };
    const cache = createTagCache();
    const handler = aroniaHandler({ baseUrl: "https://cms.example.com", cache, forms: { visitorAddress: () => null, token: "ars_token" } });
    const get = (path: string, cookie?: string) => handler(new Request(SITE + path, cookie ? { headers: { Cookie: cookie } } : {}), app);
    const first = await get("/contact");
    expect([first.headers.get("X-Aronia-Cache"), await first.text()]).toEqual(["miss", "render 1 /contact"]);
    const second = await get("/contact");
    expect([second.headers.get("X-Aronia-Cache"), await second.text()]).toEqual(["hit", "render 1 /contact"]);
    // Both the query parameter and the cookie bypass the cache and are never stored.
    const param = await get("/contact?aronia_form=abc123");
    expect(param.headers.get("X-Aronia-Cache")).toBeNull();
    expect(param.headers.get("Cache-Control")).toBe("no-store");
    expect(param.headers.get("Cache-Tag")).toBeNull();
    expect(await param.text()).toBe("render 2 /contact");
    const cookieOnly = await get("/contact", `${SENT_COOKIE}=${FORM}:0`);
    expect(cookieOnly.headers.get("X-Aronia-Cache")).toBeNull();
    expect(cookieOnly.headers.get("Cache-Control")).toBe("no-store");
    expect(cookieOnly.headers.get("Cache-Tag")).toBeNull();
    expect(await cookieOnly.text()).toBe("render 3 /contact");
    const sent = await get("/contact?aronia_form=abc123", `${SENT_COOKIE}=${FORM}:0`);
    expect(sent.headers.get("X-Aronia-Cache")).toBeNull();
    expect(sent.headers.get("Cache-Control")).toBe("no-store");
    expect(sent.headers.get("Cache-Tag")).toBeNull();
    expect(await sent.text()).toBe("render 4 /contact");
    // The cached plain page is untouched by either.
    const again = await get("/contact");
    expect([again.headers.get("X-Aronia-Cache"), await again.text()]).toEqual(["hit", "render 1 /contact"]);
  });

  it("bypasses the cache for a form's sent cookie or query parameter", () => {
    expect(bypassesPageCacheForForm(new Request(`${SITE}/contact`))).toBe(false);
    expect(bypassesPageCacheForForm(new Request(`${SITE}/contact`, { headers: { Cookie: `${SENT_COOKIE}=${FORM}:0` } }))).toBe(true);
    expect(bypassesPageCacheForForm(new Request(`${SITE}/contact?aronia_form=abc`))).toBe(true);
  });

  it("shows the sent message only with both the sent cookie of this form and the query parameter", () => {
    const read = (url: string, cookie?: string) => {
      rendering = new Request(url, cookie ? { headers: { Cookie: cookie } } : {});
      return formStateOf(FORM, 0);
    };
    const cookie = `${SENT_COOKIE}=${FORM}:0`;
    expect(read(`${SITE}/contact?aronia_form=abc`, cookie)).toEqual({ instance: "0", sent: true, answers: {}, problems: {}, notice: false });
    expect(read(`${SITE}/contact`, cookie)).toBeNull();
    expect(read(`${SITE}/contact?aronia_form=abc`)).toBeNull();
    expect(read(`${SITE}/contact?aronia_form=abc`, `${SENT_COOKIE}=other:0`)).toBeNull();
    expect(read(`${SITE}/contact?aronia_form=abc`, `${SENT_COOKIE}=${FORM}:1`)).toBeNull();
  });
});
