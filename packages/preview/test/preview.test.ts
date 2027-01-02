import { describe, expect, expectTypeOf, it } from "vitest";
import { AroniaError } from "@aronia-cms/client";
import {
  PREVIEW_ADMIN_COOKIE,
  PREVIEW_COOKIE,
  PREVIEW_SLOT_COOKIE,
  slotAdminCookieName,
  slotCookieName,
  bootstrapScript,
  describeStack,
  editableAttributes,
  editableComponentAttributes,
  handlePreviewRequest,
  isProbeHost,
  localeOfRequest,
  parseEditableRef,
  previewSessionOf,
  previewSessionOfRequest,
  previewTokenFrom,
  requestedPreviewLocale,
  requestedPreviewSlot,
  resolveOfRequest,
  siteOfRequest,
  MAX_PREVIEW_SLOTS,
  safeRedirectPath,
  startPreviewBridge,
  type FieldPath,
} from "../src/index.js";

const token = "arp_abcdefghijklmnop";
const ADMIN = "https://cms.example.com";
const session = { kind: "preview", site: "main", changesets: ["0195-cs"], shared: true, expiresAt: "2030-01-01T12:00:00Z", adminOrigin: ADMIN };

/** A CMS that knows one preview token. */
function cms(calls: Request[] = []): typeof fetch {
  return async (input, init) => {
    const request = new Request(input, init);
    calls.push(request);
    const auth = request.headers.get("authorization");
    if (request.url.endsWith("/api/query/v1/preview/stream")) {
      return auth === `Bearer ${token}` ? new Response("event: ready\ndata: {}\n\n", { headers: { "Content-Type": "text/event-stream" } }) : new Response(null, { status: 401 });
    }
    if (auth !== `Bearer ${token}`) {
      return new Response(JSON.stringify({ code: "unauthenticated", reason: "tokenExpired", title: "Unauthenticated", status: 401, detail: "The token expired." }), { status: 401 });
    }
    return new Response(JSON.stringify(session), { headers: { "Content-Type": "application/json" } });
  };
}

const options = { baseUrl: "https://cms.example.com", fetch: cms() };

describe("the preview handshake", () => {
  it("serves a bootstrap page that posts the fragment's token, with a CSP for exactly its script", async () => {
    const page = (await handlePreviewRequest(new Request("https://www.example.com/__aronia/preview?path=/en/news"), options))!;
    expect(page.status).toBe(200);
    expect(page.headers.get("cache-control")).toBe("private, no-store");
    expect(page.headers.get("content-security-policy")).toMatch(/script-src 'sha256-[A-Za-z0-9+/=]+'/);
    expect(await page.text()).toContain(bootstrapScript());
  });

  it("swaps a valid token for an HttpOnly cookie that expires with it, and redirects to the same-origin path", async () => {
    const calls: Request[] = [];
    const entered = (await handlePreviewRequest(
      new Request("https://www.example.com/__aronia/preview", { method: "POST", body: new URLSearchParams({ token, path: "/en/news/hello" }) }),
      { ...options, fetch: cms(calls) },
    ))!;
    expect(entered.status).toBe(303);
    expect(entered.headers.get("location")).toBe("/en/news/hello");
    const cookie = entered.headers.get("set-cookie")!;
    expect(cookie).toContain(`${PREVIEW_COOKIE}=${token}`);
    for (const flag of ["HttpOnly", "Secure", "SameSite=None", "Partitioned", "Path=/", "Expires=Tue, 01 Jan 2030 12:00:00 GMT"]) expect(cookie).toContain(flag);
    expect(calls[0]!.url).toBe("https://cms.example.com/api/query/v1/preview");

    const offsite = (await handlePreviewRequest(
      new Request("https://www.example.com/__aronia/preview", { method: "POST", body: new URLSearchParams({ token, path: "//evil.example.net/" }) }),
      options,
    ))!;
    expect(offsite.headers.get("location")).toBe("/");
  });

  it("refuses an invalid or missing token", async () => {
    const bad = (await handlePreviewRequest(
      new Request("https://www.example.com/__aronia/preview", { method: "POST", body: new URLSearchParams({ token: "arp_unknown-token-x", path: "/" }) }),
      options,
    ))!;
    expect(bad.status).toBe(401);
    expect(bad.headers.has("set-cookie")).toBe(false);
    const none = (await handlePreviewRequest(new Request("https://www.example.com/__aronia/preview", { method: "POST", body: "" }), options))!;
    expect(none.status).toBe(400);
    const emptyJson = (await handlePreviewRequest(
      new Request("https://www.example.com/__aronia/preview", { method: "POST", body: "", headers: { "Content-Type": "application/json" } }),
      options,
    ))!;
    expect(emptyJson.status).toBe(400);
  });

  it("refuses to enter preview from another site (login CSRF), and accepts its own origin", async () => {
    const post = (headers: Record<string, string>) =>
      handlePreviewRequest(new Request("https://www.example.com/__aronia/preview", { method: "POST", body: new URLSearchParams({ token, path: "/" }), headers }), options);
    expect((await post({ "Sec-Fetch-Site": "cross-site" }))!.status).toBe(403);
    expect((await post({ "Sec-Fetch-Site": "same-site" }))!.status).toBe(403);
    expect((await post({ Origin: "https://evil.example.net" }))!.status).toBe(403);
    expect((await post({ Origin: "null" }))!.status).toBe(403);
    expect((await post({ "Sec-Fetch-Site": "same-origin", Origin: "https://www.example.com" }))!.status).toBe(303);
    expect((await post({ Origin: "https://www.example.com" }))!.status).toBe(303);
    // The scheme is part of the origin, and an untrusted X-Forwarded-Host never makes another origin the site's own.
    expect((await post({ Origin: "http://www.example.com" }))!.status).toBe(403);
    expect((await post({ Origin: "https://evil.example.net", "X-Forwarded-Host": "evil.example.net" }))!.status).toBe(403);
    expect((await post({ Origin: "https://cms-front.example.com", "X-Forwarded-Host": "cms-front.example.com" }))!.status).toBe(403);
    // A configured public origin behind a proxy is the site's own.
    const proxied = await handlePreviewRequest(
      new Request("https://www.example.com/__aronia/preview", { method: "POST", body: new URLSearchParams({ token, path: "/" }), headers: { Origin: "https://cms-front.example.com" } }),
      { ...options, publicOrigins: ["https://cms-front.example.com"] },
    );
    expect(proxied!.status).toBe(303);
  });

  it("reads no more of an entering POST than a preview link needs", async () => {
    let sent = 0;
    const endless = new ReadableStream<Uint8Array>({
      pull(controller) {
        sent += 4096;
        controller.enqueue(new Uint8Array(4096).fill(97));
      },
    });
    const url = "https://www.example.com/__aronia/preview";
    const streamed = new Request(url, { method: "POST", body: endless, headers: { "Content-Type": "application/x-www-form-urlencoded" }, duplex: "half" } as RequestInit);
    expect((await handlePreviewRequest(streamed, options))!.status).toBe(413);
    expect(sent).toBeLessThan(64 * 1024);
    for (const type of ["application/json", "application/x-www-form-urlencoded"]) {
      const large = new Request(url, { method: "POST", body: "a".repeat(16 * 1024 + 1), headers: { "Content-Type": type } });
      expect((await handlePreviewRequest(large, options))!.status).toBe(413);
    }
    const fits = new Request(url, { method: "POST", body: new URLSearchParams({ token, path: `/${"a".repeat(16_000)}` }) });
    expect((await handlePreviewRequest(fits, options))!.status).toBe(303);
  });

  it("answers its other routes to GET only", async () => {
    for (const path of ["exit", "stream"]) {
      for (const method of ["POST", "HEAD", "DELETE"]) {
        const response = (await handlePreviewRequest(new Request(`https://www.example.com/__aronia/preview/${path}`, { method }), options))!;
        expect([response.status, response.headers.get("allow"), response.headers.getSetCookie()]).toEqual([405, "GET", []]);
      }
    }
  });

  it("gives up on a CMS that doesn't answer", async () => {
    const hangs: typeof fetch = (_, init) => new Promise((_resolve, reject) => init!.signal!.addEventListener("abort", () => reject(init!.signal!.reason as Error)));
    const away = { ...options, fetch: hangs, timeoutMs: 20 };
    const cookie = `${PREVIEW_COOKIE}=${token}`;
    await expect(previewSessionOf(cookie, away)).rejects.toMatchObject({ code: "unavailable", reason: "timeout" });
    const entering = new Request("https://www.example.com/__aronia/preview", { method: "POST", body: new URLSearchParams({ token, path: "/" }) });
    expect((await handlePreviewRequest(entering, away))!.status).toBe(503);
    expect((await handlePreviewRequest(new Request("https://www.example.com/__aronia/preview/stream", { headers: { cookie } }), away))!.status).toBe(502);
    // A stream that started stays open for as long as it lasts.
    let signal: AbortSignal | undefined;
    const answers: typeof fetch = (_, init) => {
      signal = init!.signal!;
      return Promise.resolve(new Response("event: ready\ndata: {}\n\n"));
    };
    await handlePreviewRequest(new Request("https://www.example.com/__aronia/preview/stream", { headers: { cookie } }), { ...away, fetch: answers });
    await new Promise((resolve) => setTimeout(resolve, 60));
    expect(signal!.aborted).toBe(false);
  });

  it("exits by clearing the cookie, proxies the stream with the cookie's token, and ignores other paths", async () => {
    const exit = (await handlePreviewRequest(new Request("https://www.example.com/__aronia/preview/exit?path=/en"), options))!;
    expect(exit.status).toBe(303);
    expect(exit.headers.get("location")).toBe("/en");
    expect(exit.headers.get("set-cookie")).toContain("Max-Age=0");
    const stream = (await handlePreviewRequest(new Request("https://www.example.com/__aronia/preview/stream", { headers: { cookie: `a=b; ${PREVIEW_COOKIE}=${token}` } }), options))!;
    expect(stream.headers.get("content-type")).toContain("text/event-stream");
    expect(await stream.text()).toContain("event: ready");
    expect((await handlePreviewRequest(new Request("https://www.example.com/__aronia/preview/stream"), options))!.status).toBe(401);
    expect(await handlePreviewRequest(new Request("https://www.example.com/en/news"), options)).toBeNull();
  });

  it("passes on where the page is and where a dropped stream left off", async () => {
    const calls: Request[] = [];
    const answer: typeof fetch = async (input, init) => {
      calls.push(new Request(input, init));
      return new Response("event: ready\ndata: {}\n\n");
    };
    const headers = { cookie: `${PREVIEW_COOKIE}=${token}` };
    const url = "https://www.example.com/__aronia/preview/stream";
    await handlePreviewRequest(new Request(`${url}?slot=SlotA1234&since=1240-5-2`, { headers }), { ...options, fetch: answer });
    await handlePreviewRequest(new Request(url, { headers: { ...headers, "Last-Event-ID": "1250" } }), { ...options, fetch: answer });
    expect(calls.map((c) => [c.url, c.headers.get("last-event-id")])).toEqual([
      ["https://cms.example.com/api/query/v1/preview/stream?since=1240-5-2", null],
      ["https://cms.example.com/api/query/v1/preview/stream", "1250"],
    ]);
  });

  it("answers the stream with 401 only when the CMS refuses the token, 400 when it can't read the cursor, and 502 for what may pass", async () => {
    const answer = async (upstream: () => Response) =>
      (await handlePreviewRequest(new Request("https://www.example.com/__aronia/preview/stream", { headers: { cookie: `${PREVIEW_COOKIE}=${token}` } }), {
        ...options,
        fetch: async () => upstream(),
      }))!.status;
    expect(await answer(() => new Response("", { status: 401 }))).toBe(401);
    expect(await answer(() => new Response("", { status: 400 }))).toBe(400);
    expect(await answer(() => new Response("", { status: 429 }))).toBe(502);
    expect(await answer(() => new Response("", { status: 503 }))).toBe(502);
    expect(await answer(() => { throw new TypeError("fetch failed"); })).toBe(502);
  });

  it("keeps the admin's origin the link named only when the CMS confirms it", async () => {
    const enter = async (admin: string) =>
      (await handlePreviewRequest(new Request("https://www.example.com/__aronia/preview", { method: "POST", body: new URLSearchParams({ token, admin, path: "/" }) }), options))!;
    const trusted = await enter(ADMIN);
    expect(trusted.status).toBe(303);
    const cookies = trusted.headers.getSetCookie();
    expect(cookies).toHaveLength(3);
    // Without a slot the selector is cleared: this tab reads the plain cookies.
    expect(cookies[2]).toMatch(/^aronia_preview_slot=; Path=\/; Secure; SameSite=None; Partitioned; Max-Age=0$/);
    expect(cookies[1]).toContain(`${PREVIEW_ADMIN_COOKIE}=${encodeURIComponent(ADMIN)}`);
    for (const flag of ["HttpOnly", "Secure", "SameSite=None", "Partitioned", "Expires=Tue, 01 Jan 2030 12:00:00 GMT"]) expect(cookies[1]).toContain(flag);
    for (const other of ["https://evil.example.net", "https://cms.example.com/admin", "javascript:alert(1)", ""]) {
      const refused = (await enter(other)).headers.getSetCookie();
      expect(refused[0]).toContain(`${PREVIEW_COOKIE}=${token}`);
      expect(refused[1]).toContain(`${PREVIEW_ADMIN_COOKIE}=;`);
      expect(refused[1]).toContain("Max-Age=0");
    }
    // The session names it while the cookie and the CMS agree.
    const both = `${PREVIEW_COOKIE}=${token}; ${PREVIEW_ADMIN_COOKIE}=${encodeURIComponent(ADMIN)}`;
    expect((await previewSessionOf(both, options))?.session.adminOrigin).toBe(ADMIN);
    const forged = `${PREVIEW_COOKIE}=${token}; ${PREVIEW_ADMIN_COOKIE}=${encodeURIComponent("https://evil.example.net")}`;
    expect((await previewSessionOf(forged, options))?.session.adminOrigin).toBeNull();
    // The bootstrap page posts the fragment's admin origin.
    expect(bootstrapScript()).toContain('["admin",o]');
  });

  it("reads the session from the cookie, and none when the token stopped working", async () => {
    expect(await previewSessionOf(`${PREVIEW_COOKIE}=${token}`, options)).toEqual({ token, session: { ...session, adminOrigin: null } });
    expect(await previewSessionOf(`${PREVIEW_COOKIE}=arp_revoked-token-1`, options)).toBeNull();
    expect(await previewSessionOf(null, options)).toBeNull();
    expect(previewTokenFrom(`${PREVIEW_COOKIE}=not-a-token`)).toBeNull();
  });

  it("only redirects to same-origin relative paths", () => {
    for (const unsafe of ["https://evil.example.net", "//evil.example.net", "/\\evil.example.net", "javascript:alert(1)", "", "news", "/a\nb"]) {
      expect(safeRedirectPath(unsafe)).toBe("/");
    }
    expect(safeRedirectPath("/en/news?x=1#y")).toBe("/en/news?x=1#y");
  });
});

describe("slots: a token per frame, not per cookie jar (M14-A)", () => {
  const other = "arp_qrstuvwxyz012345";
  const twoTokens: typeof fetch = async (input, init) => {
    const request = new Request(input, init);
    const auth = request.headers.get("authorization");
    if (request.url.endsWith("/preview/stream")) return new Response(`event: ready\ndata: ${JSON.stringify(auth)}\n\n`, { headers: { "Content-Type": "text/event-stream" } });
    if (auth === `Bearer ${token}`) return new Response(JSON.stringify(session), { headers: { "Content-Type": "application/json" } });
    if (auth === `Bearer ${other}`) return new Response(JSON.stringify({ ...session, changesets: ["0195-other"], shared: false }), { headers: { "Content-Type": "application/json" } });
    return new Response(JSON.stringify({ code: "unauthenticated", reason: "tokenExpired", title: "Unauthenticated", status: 401 }), { status: 401 });
  };
  const opts = { baseUrl: "https://cms.example.com", fetch: twoTokens };
  const enter = async (fields: Record<string, string>) =>
    (await handlePreviewRequest(new Request("https://www.example.com/__aronia/preview", { method: "POST", body: new URLSearchParams({ path: "/", ...fields }) }), opts))!;

  it("puts a pane's token and admin origin into its slot's cookies, names the slot, and leaves the plain cookies alone", async () => {
    const entered = await enter({ token, admin: ADMIN, slot: "SlotA1234" });
    const cookies = entered.headers.getSetCookie();
    expect(cookies).toHaveLength(3);
    expect(cookies[0]).toContain(`${slotCookieName("SlotA1234")}=${token}`);
    expect(cookies[0]).toContain("HttpOnly");
    expect(cookies[1]).toContain(`${slotAdminCookieName("SlotA1234")}=${encodeURIComponent(ADMIN)}`);
    // The selector is readable by the frame's script (it points it at its slot before its own requests).
    expect(cookies[2]).toMatch(/^aronia_preview_slot=SlotA1234; Path=\/; Secure; SameSite=None; Partitioned; Expires=/);
    expect(cookies[2]).not.toContain("HttpOnly");
    expect(cookies.some((c) => c.startsWith(`${PREVIEW_COOKIE}=`) || c.startsWith(`${PREVIEW_ADMIN_COOKIE}=`))).toBe(false);
    // A slot that isn't one is ignored: the plain cookies, as before.
    expect((await enter({ token, slot: "../x" })).headers.getSetCookie()[0]).toContain(`${PREVIEW_COOKIE}=${token}`);
  });

  it("reads the selected slot's token and admin origin, and the plain cookie's without a selector", async () => {
    // Two admin tabs on the same site: one jar, two slots, and a new tab's plain cookie.
    const jar = `${slotCookieName("SlotA1234")}=${token}; ${slotAdminCookieName("SlotA1234")}=${encodeURIComponent(ADMIN)}; ${slotCookieName("SlotB5678")}=${other}; ${PREVIEW_COOKIE}=${other}`;
    expect(previewTokenFrom(`${jar}; ${PREVIEW_SLOT_COOKIE}=SlotA1234`)).toBe(token);
    expect(previewTokenFrom(`${jar}; ${PREVIEW_SLOT_COOKIE}=SlotB5678`)).toBe(other);
    expect(previewTokenFrom(jar)).toBe(other);
    // A selector naming a slot without a token falls back to the plain cookie.
    expect(previewTokenFrom(`${jar}; ${PREVIEW_SLOT_COOKIE}=SlotC9999`)).toBe(other);
    const a = await previewSessionOf(`${jar}; ${PREVIEW_SLOT_COOKIE}=SlotA1234`, opts);
    expect(a?.token).toBe(token);
    expect(a?.session.adminOrigin).toBe(ADMIN);
    // Slot B was entered without the admin's origin: no focus link there, whatever slot A has.
    const b = await previewSessionOf(`${jar}; ${PREVIEW_SLOT_COOKIE}=SlotB5678`, opts);
    expect(b?.session.changesets).toEqual(["0195-other"]);
    expect(b?.session.adminOrigin).toBeNull();
  });

  it("opening in a new tab (no slot) never clears a pane's admin origin", async () => {
    const plain = (await enter({ token: other })).headers.getSetCookie();
    expect(plain.some((c) => c.includes("_s_"))).toBe(false);
    expect(plain[1]).toContain(`${PREVIEW_ADMIN_COOKIE}=;`);
  });

  it("streams the slot the bridge names, and exits a slot without touching the plain cookies", async () => {
    const jar = `${slotCookieName("SlotA1234")}=${token}; ${PREVIEW_COOKIE}=${other}; ${PREVIEW_SLOT_COOKIE}=SlotB5678`;
    const stream = (await handlePreviewRequest(new Request("https://www.example.com/__aronia/preview/stream?slot=SlotA1234", { headers: { cookie: jar } }), opts))!;
    expect(await stream.text()).toContain(`Bearer ${token}`);
    const exit = (await handlePreviewRequest(new Request("https://www.example.com/__aronia/preview/exit?path=/en&slot=SlotA1234"), opts))!;
    const cleared = exit.headers.getSetCookie();
    expect(cleared.map((c) => c.slice(0, c.indexOf("=")))).toEqual([slotCookieName("SlotA1234"), slotAdminCookieName("SlotA1234"), PREVIEW_SLOT_COOKIE]);
    expect(cleared.every((c) => c.includes("Max-Age=0"))).toBe(true);
  });

  it("a request reads the slot it names (header, then query parameter, then a same-origin referrer), whatever the selector says (M14-A2)", async () => {
    // Two frames on one jar: the selector names whichever claimed last (B), yet A's requests name A.
    const jar = `${slotCookieName("SlotA1234")}=${token}; ${slotAdminCookieName("SlotA1234")}=${encodeURIComponent(ADMIN)}; ${slotCookieName("SlotB5678")}=${other}; ${PREVIEW_SLOT_COOKIE}=SlotB5678`;
    const at = (url: string, headers: Record<string, string> = {}) => new Request(url, { headers: { cookie: jar, ...headers } });
    const fetchA = at("https://www.example.com/_serverFn/load", { "aronia-preview-slot": "SlotA1234" });
    expect(requestedPreviewSlot(fetchA)).toBe("SlotA1234");
    expect((await previewSessionOfRequest(fetchA, opts))?.session).toEqual(session);
    const loadA = at("https://www.example.com/en/news?aronia_slot=SlotA1234");
    expect((await previewSessionOfRequest(loadA, opts))?.token).toBe(token);
    // The header wins over the parameter; a referrer's parameter counts only from the same origin.
    expect(requestedPreviewSlot(at("https://www.example.com/x?aronia_slot=SlotB5678", { "aronia-preview-slot": "SlotA1234" }))).toBe("SlotA1234");
    expect(requestedPreviewSlot(at("https://www.example.com/_serverFn/x", { referer: "https://www.example.com/en?aronia_slot=SlotA1234" }))).toBe("SlotA1234");
    expect(requestedPreviewSlot(at("https://www.example.com/_serverFn/x", { referer: "https://evil.example.net/?aronia_slot=SlotA1234" }))).toBeNull();
    expect(requestedPreviewSlot(at("https://www.example.com/x", { "aronia-preview-slot": "../bad" }))).toBeNull();
    // Naming nothing, the selector is the fallback (B's layer).
    expect((await previewSessionOfRequest(at("https://www.example.com/en"), opts))?.token).toBe(other);
  });

  it("a link's locale (a site with a host per locale) goes along in the URL and its requests name it", async () => {
    const entered = await enter({ token, slot: "SlotA1234", path: "/veiledning", locale: "nb" });
    expect(entered.headers.get("location")).toBe("/veiledning?aronia_locale=nb&aronia_slot=SlotA1234");
    // A value that isn't a locale is dropped.
    expect((await enter({ token, slot: "SlotA1234", path: "/", locale: "../x" })).headers.get("location")).toBe("/?aronia_slot=SlotA1234");
    const at = (url: string, headers: Record<string, string> = {}) => new Request(url, { headers });
    expect(requestedPreviewLocale(at("https://www.example.com/_serverFn/x", { "aronia-preview-locale": "nb" }))).toBe("nb");
    expect(requestedPreviewLocale(at("https://www.example.com/x?aronia_locale=nb"))).toBe("nb");
    expect(requestedPreviewLocale(at("https://www.example.com/_serverFn/x", { referer: "https://www.example.com/x?aronia_locale=nb" }))).toBe("nb");
    expect(requestedPreviewLocale(at("https://www.example.com/_serverFn/x", { referer: "https://evil.example.net/?aronia_locale=nb" }))).toBeNull();
    expect(requestedPreviewLocale(at("https://www.example.com/x"))).toBeNull();
  });

  it("the pane's first load names its slot in the URL, and entering a slot expires the oldest slots beyond sixteen", async () => {
    const entered = await enter({ token, slot: "SlotA1234", path: "/en/news?page=2" });
    expect(entered.headers.get("location")).toBe("/en/news?page=2&aronia_slot=SlotA1234");
    expect(entered.headers.getSetCookie()).toHaveLength(3);
    // Seventeen other slots in the jar (oldest first, as browsers send them) and the one entered again: two go.
    const old = Array.from({ length: 17 }, (_, i) => `Slot${i}xxxxx`);
    const jar = [...old.map((name) => `${slotCookieName(name)}=${other}`), `${slotCookieName("SlotA1234")}=${token}`, `${PREVIEW_COOKIE}=${other}`].join("; ");
    const request = new Request("https://www.example.com/__aronia/preview", { method: "POST", headers: { cookie: jar }, body: new URLSearchParams({ path: "/", token, slot: "SlotA1234" }) });
    const cookies = (await handlePreviewRequest(request, opts))!.headers.getSetCookie();
    const expired = cookies.filter((c) => c.endsWith("Max-Age=0")).map((c) => c.slice(0, c.indexOf("=")));
    // (The entered slot's admin cookie is cleared too: this link named no admin origin.)
    expect(expired).toEqual([slotAdminCookieName("SlotA1234"), slotCookieName(old[0]!), slotAdminCookieName(old[0]!), slotCookieName(old[1]!), slotAdminCookieName(old[1]!)]);
    expect(MAX_PREVIEW_SLOTS).toBe(16);
    // At the cap, nothing goes.
    const few = old.slice(2).map((name) => `${slotCookieName(name)}=${other}`).join("; ");
    const again = new Request("https://www.example.com/__aronia/preview", { method: "POST", headers: { cookie: few }, body: new URLSearchParams({ path: "/", token, slot: "SlotA1234" }) });
    expect((await handlePreviewRequest(again, opts))!.headers.getSetCookie()).toHaveLength(3);
  });

  it("sixteen slots' cookies fit the Cookie header with room to spare", async () => {
    // What a browser sends back for each slot entered from the admin: the token and the admin origin, as entering sets them.
    const header = async (slotLength: number, admin: string) => {
      const real = `arp_${"x".repeat(32)}`;
      const parts: string[] = [];
      for (let i = 0; i < MAX_PREVIEW_SLOTS; i++) {
        const slot = `${i}`.padStart(slotLength, "S");
        const request = new Request("https://www.example.com/__aronia/preview", { method: "POST", body: new URLSearchParams({ path: "/", token: real, slot, admin }) });
        const confirms: typeof fetch = async () => new Response(JSON.stringify({ ...session, adminOrigin: admin }), { headers: { "Content-Type": "application/json" } });
        const set = (await handlePreviewRequest(request, { baseUrl: "https://cms.example.com", fetch: confirms }))!.headers.getSetCookie();
        expect(set[1]).not.toContain("Max-Age=0");
        parts.push(...set.filter((c) => !c.includes("Max-Age=0") && !c.startsWith("aronia_preview_slot=")).map((c) => c.slice(0, c.indexOf(";"))));
      }
      return new TextEncoder().encode(parts.join("; ")).length;
    };
    // An admin tab's slot and a letter (13 characters) and a short admin origin: about 2.2 KB.
    expect(await header(13, "https://cms.example.com")).toBeLessThan(2500);
    // The longest slots and a long origin: still about half of the 8 KB proxies commonly allow.
    expect(await header(32, `https://${"a".repeat(80)}.example.com`)).toBeLessThan(4500);
  });

  it("the bootstrap gives a link without a slot a random one of its own, so a new tab's preview is that tab's only", () => {
    const run = (hash: string, search = "?path=/en", name = "") => {
      const posted: Record<string, string>[] = [];
      const stored: string[] = [];
      const fields: { name: string; value: string }[] = [];
      const doc = {
        body: { textContent: "", appendChild: () => {} },
        createElement: (tag: string) => {
          if (tag === "form") return { appendChild: (i: { name: string; value: string }) => fields.push(i), submit: () => posted.push(Object.fromEntries(fields.map((f) => [f.name, f.value]))) };
          return {};
        },
      };
      const frame = { name };
      const fn = new Function("location", "history", "sessionStorage", "document", "crypto", "URLSearchParams", "window", bootstrapScript());
      fn({ hash, pathname: "/__aronia/preview", search }, { replaceState: () => {} }, { setItem: (_: string, v: string) => stored.push(v) }, doc, globalThis.crypto, URLSearchParams, frame);
      return { form: posted[0]!, stored: JSON.parse(stored[0]!) as { slot: string; locale: string | null; static?: boolean }, name: frame.name };
    };
    const named = run(`#token=${token}&slot=SlotA1234`);
    expect(named.form.slot).toBe("SlotA1234");
    expect(named.stored.slot).toBe("SlotA1234");
    const a = run(`#token=${token}`);
    const b = run(`#token=${token}`);
    expect(a.form.slot).toMatch(/^[A-Za-z0-9]{16}$/);
    expect(a.stored.slot).toBe(a.form.slot);
    expect(b.form.slot).not.toBe(a.form.slot);
    expect(a.form.path).toBe("/en");
    expect(a.form.locale).toBe("");
    expect(a.stored.locale).toBeNull();
    // A link's locale (a site with a host per locale) is posted and kept for the frame's later requests.
    const nb = run(`#token=${token}&slot=SlotA1234`, "?path=/veiledning&locale=nb");
    expect(nb.form.locale).toBe("nb");
    expect(nb.stored.locale).toBe("nb");
    expect(run(`#token=${token}`, "?path=/&locale=%3Cx%3E").form.locale).toBe("");
    // The frame's own copy (M24): two frames of one site in one tab share the sessionStorage, not the window's name.
    expect(named.name).toBe(`aronia:preview=${JSON.stringify({ slot: "SlotA1234", secure: true, locale: null })}`);
    expect(run(`#token=${token}&slot=SlotB1234`, "?path=/en", named.name).name).toContain('"slot":"SlotB1234"');
    // A name the site gave the frame is left alone (that frame reads the sessionStorage, as before).
    expect(run(`#token=${token}&slot=SlotB1234`, "?path=/en", "site-frame").name).toBe("site-frame");
    // A picture of the page (M24): static, kept with the slot.
    const still = run(`#token=${token}&slot=SlotA1234&static=1`);
    expect(still.stored.static).toBe(true);
    expect(still.form.slot).toBe("SlotA1234");
    expect(named.stored).not.toHaveProperty("static");
  });

  it("the bootstrap posts the fragment's slot and leaves it, with the cookie flavour, in the tab's storage", () => {
    expect(bootstrapScript()).toContain('["slot",id]');
    expect(bootstrapScript()).toContain('{slot:id,secure:true,locale:l||null}');
    expect(bootstrapScript()).toContain('sessionStorage.setItem("aronia:preview",st)');
    expect(bootstrapScript()).toContain('window.name="aronia:preview="+st');
    expect(bootstrapScript("/__aronia/preview", false)).toContain("secure:false");
  });
});

describe("resolveOfRequest on a site with a host per locale", () => {
  const site = {
    id: "hosts", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "hostPerLocale",
    origin: "https://www.example.com", origins: { en: "https://www.example.com", nb: "https://www.example.no" }, indexable: true,
  };
  type Result = { kind: string; route?: { site?: string; locale: string }; locale?: string; via: string };
  const asked: string[] = [];
  const resolvers = {
    byPath: async (locale: string | undefined): Promise<Result> => (asked.push(`path:${locale}`), { kind: "entry", route: { site: "hosts", locale: locale ?? "?" }, via: "path" }),
    byUrl: async (url: string): Promise<Result> => {
      asked.push(`url:${url}`);
      throw new AroniaError({ type: "urn:aronia:problem:not_found", title: "Not found", status: 404, code: "not_found", reason: "host", detail: null, hint: null, fix: null, errors: [] });
    },
  };
  const request = (url: string) => ({ url, headers: { get: () => null } });

  it("tells probe hosts (IP addresses, localhost) from a site's", () => {
    for (const host of ["10.0.0.7", "127.0.0.1", "[::1]", "[fd00::1]", "localhost", "LOCALHOST", "web.localhost"]) expect(isProbeHost(host)).toBe(true);
    for (const host of ["www.example.com", "example.no", "10.0.0.7.example.com", "localhost.example.com", "web.internal"]) expect(isProbeHost(host)).toBe(false);
  });

  it("serves a health check on an IP address or localhost the default locale, off the site's origins, on an indexable site", async () => {
    for (const url of ["http://10.1.2.3:3000/healthz", "http://localhost:3000/", "http://[::1]:3000/"]) {
      asked.length = 0;
      const { result, locale, offOrigin } = await resolveOfRequest(site, request(url), { path: new URL(url).pathname, preview: false }, resolvers);
      expect(result.route?.locale).toBe("en");
      expect(locale).toBe("en");
      expect(offOrigin).toBe(true);
      // Asked by URL first (an alias the host knows still redirects), then by path in the default locale.
      expect(asked).toEqual([`url:${url}`, "path:en"]);
    }
  });

  it("refuses another unknown host on an indexable site, and reads a locale's origin on it", async () => {
    await expect(resolveOfRequest(site, request("http://web.internal:3000/"), { path: "/", preview: false }, resolvers)).rejects.toMatchObject({ code: "not_found", reason: "host" });
    const staging = await resolveOfRequest({ ...site, indexable: false }, request("http://web.internal:3000/"), { path: "/", preview: false }, resolvers);
    expect(staging.offOrigin).toBe(true);
    const nb = await resolveOfRequest(site, request("https://www.example.no/"), { path: "/", preview: false }, resolvers);
    expect(nb).toMatchObject({ locale: "nb", offOrigin: false });
    // Preview reads the default locale on the pane's origin, never cached anyway.
    expect((await resolveOfRequest(site, request("http://localhost:3000/"), { path: "/", preview: true }, resolvers)).offOrigin).toBe(false);
  });
});

describe("resolveOfRequest on a site whose paths name the locale", () => {
  const site = {
    id: "main", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault",
    origin: "https://www.example.com", origins: { en: "https://www.example.com", nb: "https://www.example.com" }, indexable: true,
  };
  type Result = { kind: string; location?: string; status?: number; via: string };
  const asked: string[] = [];
  const resolvers = {
    byPath: async (): Promise<Result> => (asked.push("path"), { kind: "entry", via: "path" }),
    byUrl: async (url: string): Promise<Result> => {
      asked.push(`url:${url}`);
      const target = new URL(url);
      if (target.host === "example.com") return { kind: "redirect", location: `https://www.example.com${target.pathname}${target.search}`, status: 308, via: "url" };
      // Another site's host: its own redirect, never this site's alias.
      if (target.host === "docs.example.org") return { kind: "redirect", location: "https://docs.example.org/start", status: 301, via: "url" };
      throw new AroniaError({ type: "urn:aronia:problem:not_found", title: "Not found", status: 404, code: "not_found", reason: "host", detail: null, hint: null, fix: null, errors: [] });
    },
  };
  const request = (url: string) => ({ url, headers: { get: () => null } });

  it("answers an alias with its redirect to the origin, keeping the query", async () => {
    asked.length = 0;
    const { result, offOrigin } = await resolveOfRequest(site, request("https://example.com/nb/hello?page=2"), { path: "/nb/hello", preview: false }, resolvers);
    expect(result).toMatchObject({ kind: "redirect", location: "https://www.example.com/nb/hello?page=2", status: 308 });
    expect(offOrigin).toBe(false);
    expect(asked).toEqual(["url:https://example.com/nb/hello?page=2"]);
  });

  it("keeps an alias's path and query as the request has them, whatever a router decoded of the path", async () => {
    for (const [sent, path] of [["/a%5Bb%5D", "/a[b]"], ["/bl%c3%a5", "/blå"], ["/a%7Eb%20c", "/a~b c"], ["/a%2541%3F%2f", "/a%2541%3F%2f"], ["/a%zz", "/a%zz"], ["//example.org/a", "//example.org/a"]] as const) {
      asked.length = 0;
      await resolveOfRequest(site, request(`https://example.com${sent}?q=%3F`), { path, preview: false }, resolvers);
      expect(asked).toEqual([`url:https://example.com${sent}?q=%3F`]);
    }
    // Another path than the request's (a rewrite) is that path alone.
    for (const [sent, path] of [["/a%3Fb", "/a"], ["/a%2541", "/aA"], ["/a%2Fb", "/a/b"]] as const) {
      asked.length = 0;
      await resolveOfRequest(site, request(`https://example.com${sent}?q=1`), { path, preview: false }, resolvers);
      expect(asked).toEqual([`url:https://example.com${path}`]);
    }
  });

  it("serves the path on the origin, a probe host, in preview, or without an origin, asking nothing by URL", async () => {
    asked.length = 0;
    await resolveOfRequest(site, request("https://www.example.com/"), { path: "/", preview: false }, resolvers);
    await resolveOfRequest(site, request("http://10.0.0.5:3000/"), { path: "/", preview: false }, resolvers);
    await resolveOfRequest(site, request("https://example.com/"), { path: "/", preview: true }, resolvers);
    await resolveOfRequest({ ...site, origin: null }, request("https://example.com/"), { path: "/", preview: false }, resolvers);
    await resolveOfRequest(null, request("https://example.com/"), { path: "/", preview: false }, resolvers);
    expect(asked).toEqual(["path", "path", "path", "path", "path"]);
  });

  it("serves the path on a host the CMS doesn't know or another site's, and asks about such a host once a minute", async () => {
    asked.length = 0;
    expect((await resolveOfRequest(site, request("http://web.internal:3000/a"), { path: "/a", preview: false }, resolvers)).result.kind).toBe("entry");
    expect((await resolveOfRequest(site, request("http://web.internal:3000/b"), { path: "/b", preview: false }, resolvers)).result.kind).toBe("entry");
    expect((await resolveOfRequest(site, request("https://docs.example.org/"), { path: "/", preview: false }, resolvers)).result.kind).toBe("entry");
    expect(asked).toEqual(["url:http://web.internal:3000/a", "path", "path", "url:https://docs.example.org/", "path"]);
  });
});

describe("siteOfRequest: the site a request is for", () => {
  const main = { id: "main", origin: "https://www.example.com", origins: { en: "https://www.example.com", nb: "https://www.example.no" }, indexable: true };
  const docs = { id: "docs", origin: "https://docs.example.org", origins: { en: "https://docs.example.org" }, indexable: true };
  const asked: string[] = [];
  const notFound = (reason: string) =>
    new AroniaError({ type: "urn:aronia:problem:not_found", title: "Not found", status: 404, code: "not_found", reason, detail: null, hint: null, fix: null, errors: [] });
  const client = (siteId: string | null, items = [main, docs]) => ({
    siteId,
    sites: async () => (asked.push("sites"), { items }),
    resolveUrl: async (url: string) => {
      asked.push(`url:${url}`);
      if (new URL(url).host === "docs.example.net") return { kind: "redirect", location: "https://docs.example.org/", status: 308 };
      if (new URL(url).host === "example.com") return { kind: "entry", route: { site: "main", locale: "en" } };
      throw notFound("host");
    },
  });
  const request = (url: string) => ({ url, headers: new Headers() });

  it("takes the explicit site, or the client's own, asking nothing", async () => {
    asked.length = 0;
    expect(await siteOfRequest(client(null), request("https://docs.example.org/"), { site: "main", preview: { site: "docs" } })).toEqual({ site: "main", perRequest: false });
    expect(await siteOfRequest(client("docs"), request("https://www.example.com/"))).toEqual({ site: "docs", perRequest: false });
    expect(asked).toEqual([]);
  });

  it("takes the host's only site, whatever the host", async () => {
    expect(await siteOfRequest(client(null, [docs]), request("https://www.example.com/"), { preview: { site: "main" } })).toEqual({ site: "docs", perRequest: false });
  });

  it("takes the preview token's site over the host's", async () => {
    expect(await siteOfRequest(client(null), request("https://www.example.com/"), { preview: { site: "docs" } })).toEqual({ site: "docs", perRequest: true });
  });

  it("picks the site by the request's host: any locale's origin, then an alias the CMS knows (asked once a minute)", async () => {
    asked.length = 0;
    expect((await siteOfRequest(client(null), request("https://docs.example.org/guide"))).site).toBe("docs");
    expect((await siteOfRequest(client(null), request("https://www.example.no/"))).site).toBe("main");
    expect(asked).toEqual(["sites", "sites"]);
    asked.length = 0;
    expect(await siteOfRequest(client(null), request("https://docs.example.net/a"))).toEqual({ site: "docs", perRequest: true });
    expect((await siteOfRequest(client(null), request("https://docs.example.net/b"))).site).toBe("docs");
    expect((await siteOfRequest(client(null), request("https://example.com/b"))).site).toBe("main");
    expect(asked).toEqual(["sites", "url:https://docs.example.net/", "sites", "sites", "url:https://example.com/"]);
  });

  it("serves a probe host or a site that isn't indexable the first site, and refuses another unknown host", async () => {
    expect((await siteOfRequest(client(null), request("http://localhost:3000/"))).site).toBe("main");
    expect((await siteOfRequest(client(null, [{ ...main, indexable: false }, docs]), request("http://web.internal:3000/"))).site).toBe("main");
    await expect(siteOfRequest(client(null), request("http://web.internal:3000/"))).rejects.toMatchObject({ code: "not_found", reason: "host" });
  });

  it("matches an origin without a port on any port for a probe host, for site and locale", async () => {
    const ported = {
      id: "docs", origin: "http://docs.localhost", origins: { en: "http://docs.localhost", nb: "http://nb.localhost" },
      urlStrategy: "hostPerLocale", locales: ["en", "nb"], defaultLocale: "en", indexable: true,
    };
    const other = { id: "main", origin: "https://www.example.com", origins: { en: "https://www.example.com" }, indexable: true };
    expect(await siteOfRequest(client(null, [other, ported]), request("http://docs.localhost:8080/"))).toEqual({ site: "docs", perRequest: true });
    expect(await siteOfRequest(client(null, [other, ported]), request("http://nb.localhost:8080/"))).toEqual({ site: "docs", perRequest: true });
    expect(localeOfRequest(ported, request("http://docs.localhost:8080/"), false)).toBe("en");
    expect(localeOfRequest(ported, request("http://nb.localhost:8080/"), false)).toBe("nb");
  });
});

describe("editable attributes", () => {
  type Hero = { key: string; type: "hero"; sys: { ref: string | null }; fields: { headline: string } };
  type Quote = { key: string; type: "quote"; sys: { ref: string | null }; fields: { text: string } };
  const entry = {
    id: "0195-article",
    locale: "en",
    type: "article" as const,
    fields: { heading: "Hello", sections: [{ key: "7Hq2", type: "hero", sys: { ref: null }, fields: { headline: "Hi" } }] as (Hero | Quote)[] },
  };

  it("render only in preview, keyed by component key", () => {
    expect(editableAttributes(entry, "heading", true)).toEqual({ "data-aronia": "0195-article:en:heading" });
    expect(editableAttributes(entry, "heading", false)).toEqual({});
    const hero = entry.fields.sections[0] as Hero;
    expect(editableComponentAttributes(entry, "sections", hero, "headline", true)).toEqual({ "data-aronia": "0195-article:en:sections[k:7Hq2].headline" });
    expect(parseEditableRef("0195-article:en:sections[k:7Hq2].headline")).toEqual({ entry: "0195-article", locale: "en", path: "sections[k:7Hq2].headline" });
    expect(parseEditableRef("nope")).toBeNull();
  });

  it("address a shared component's fields in its own entry, in the locale its document was read in", () => {
    const fallback: Hero & { sys: { ref: string; locale?: string } } = { key: "Mx91", type: "hero", sys: { ref: "0195-hero", locale: "nb" }, fields: { headline: "Shared" } };
    expect(editableComponentAttributes(entry, "sections", fallback, "headline", true)).toEqual({ "data-aronia": "0195-hero:nb:headline" });
    const unsaid: Hero = { key: "Mx92", type: "hero", sys: { ref: "0195-hero" }, fields: { headline: "Shared" } };
    expect(editableComponentAttributes(entry, "sections", unsaid, "headline", true)).toEqual({ "data-aronia": "0195-hero:en:headline" });
    expect(editableComponentAttributes(entry, "sections", fallback, "headline", false)).toEqual({});
  });

  it("type the path by the entry or component passed in", () => {
    expectTypeOf<FieldPath<typeof entry>>().toEqualTypeOf<"heading" | "sections">();
    // @ts-expect-error a typo is a compile error
    editableAttributes(entry, "headng", true);
    // @ts-expect-error a field the component doesn't have
    editableComponentAttributes(entry, "sections", entry.fields.sections[0] as Hero, "text", true);
  });
});

describe("the bridge", () => {
  it("refreshes once per burst of changes and handles expiry", async () => {
    const listeners = new Map<string, () => void>();
    let closed = false;
    class FakeSource {
      constructor(readonly url: string) {}
      addEventListener(name: string, listener: () => void) {
        listeners.set(name, listener);
      }
      close() {
        closed = true;
      }
    }
    let refreshes = 0;
    let expired = false;
    const stop = startPreviewBridge({
      refresh: () => void refreshes++,
      onExpired: () => void (expired = true),
      debounceMs: 5,
      EventSource: FakeSource as unknown as typeof EventSource,
    });
    listeners.get("change")!();
    listeners.get("change")!();
    await new Promise((r) => setTimeout(r, 20));
    expect(refreshes).toBe(1);
    listeners.get("expired")!();
    expect(expired).toBe(true);
    expect(closed).toBe(true);
    stop();
  });

  it("describes the stack", () => {
    expect(describeStack({ shared: true, changesets: ["a", "b"] })).toBe("shared drafts + 2 changesets");
    expect(describeStack({ shared: false, changesets: ["a"] })).toBe("1 changeset");
  });
});
