// Every client the adapter hands out reads as a visitor who isn't signed in unless the app's hook names the visitor
// (docs/spec/07-frontend.md#members-only-content). A new export of index.ts or loader.ts joins `handsOut`.
import type { APIContext } from "astro";
import type { LoaderContext } from "astro/loaders";
import { beforeEach, describe, expect, it } from "vitest";
import { createClient, createTagCollector, type AroniaClient, type Entry, type Visitor } from "@aronia-cms/client";
import * as adapter from "../src/index.js";
import * as loader from "../src/loader.js";

interface Schema {
  types: { landingPage: Entry<"landingPage", { heading: string }> };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" }; docs: { locales: "en" } };
}
const schema = { hash: "sha256:abc", sites: { main: { locales: ["en"], defaultLocale: "en" }, docs: { locales: ["en"], defaultLocale: "en" } } } as const;

const previewToken = "arp_abcdefghijklmnop";
/** The reads of content: each one's token and visitor. */
const reads: { token: string | null; visitor: string | null }[] = [];
const cms: typeof fetch = async (input, init) => {
  const request = new Request(input, init);
  const path = new URL(request.url).pathname.replace(/^\/api\/query\/v1/, "");
  const site = (id: string) => ({ id, locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: `https://${id === "main" ? "www" : id}.example.com`, indexable: true, meta: { cacheTags: [] } });
  if (path === "/preview") return Response.json({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null });
  // Which sites there are is no content: the same for every visitor.
  if (path === "/sites") return Response.json({ items: [site("main"), site("docs")], meta: { cacheTags: [] } });
  if (/^\/sites\/\w+$/.test(path)) return Response.json(site(path.slice("/sites/".length)));
  reads.push({ token: request.headers.get("authorization"), visitor: request.headers.get("aronia-visitor-groups") });
  if (path === "/graphql") return Response.json({ data: {} });
  const items = path.endsWith("/routes") ? [{ id: "0195", type: "landingPage", locale: "en", path: "/" }] : [];
  return Response.json({ kind: "entry", entry: { id: "0195", type: "landingPage", locale: "en", sys: { url: "/" }, fields: {} }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [], items, next: path.endsWith("/feed") ? "1" : null, more: false, meta: { cacheTags: [] } });
};
const bare = createClient<Schema>({ baseUrl: "https://cms.example.com", schema, fetch: cms, token: "arr_server" });

type Context = APIContext & { locals: { aronia?: adapter.AroniaLocals<Schema> } };
function contextFor(prerendered: boolean, headers: Record<string, string> = {}): Context {
  const request = new Request("https://www.example.com/", { headers });
  return { request, url: new URL(request.url), locals: {}, isPrerendered: prerendered } as unknown as Context;
}

/** One read of each kind, also through the clients made from it. */
async function readAll(client: AroniaClient<Schema>): Promise<void> {
  await client.resolve("/");
  await client.entries("landingPage", { limit: 1 });
  await client.search("hello");
  await client.run(client.q.tree());
  await client.batch({ one: client.q.routes() });
  await client.graphql("{ __typename }", undefined, { trusted: false });
  await client.withTags(createTagCollector()).routes({ limit: 2 });
  await client.forSite("docs").routes();
}

/** A request through the middleware whose page reads with the client `take` gives it. */
async function through(context: Context, options: adapter.AroniaMiddlewareOptions, take: (context: Context) => Promise<AroniaClient<Schema>>): Promise<void> {
  const middleware = adapter.aroniaMiddleware(bare, { baseUrl: "https://cms.example.com", fetch: cms, cache: null, statistics: false, ...options });
  await middleware(context, async () => {
    await readAll(await take(context));
    return new Response("ok");
  });
}
const fromLocals = async (context: Context) => context.locals.aronia!.client;

const load = async (): Promise<void> => {
  const store = new Map<string, unknown>();
  await loader.aroniaLoader({ client: bare, site: "main" }).load({
    store: { set: (entry: { id: string }) => store.set(entry.id, entry), keys: () => [...store.keys()], entries: () => [...store.entries()], delete: (key: string) => store.delete(key) },
    meta: new Map(),
    logger: { info: () => undefined, warn: () => undefined },
    generateDigest: () => "digest",
  } as unknown as LoaderContext);
  expect(store.size).toBe(1);
};

/** What each export gives an app to read with: how to read with it, or null for one that hands out no client. */
const handsOut: Record<string, ((options: adapter.AroniaMiddlewareOptions) => Promise<void>) | null> = {
  aroniaMiddleware: (options) => through(contextFor(false), options, fromLocals),
  aroniaOf: (options) => through(contextFor(false), options, async (context) => adapter.aroniaOf(context.locals).client),
  resolvePage: (options) =>
    through(contextFor(false), options, async (context) => {
      const result = await adapter.resolvePage(context);
      if (result.kind !== "page") throw new Error(result.kind);
      return result.client;
    }),
  aroniaLoader: load,
  ...Object.fromEntries(
    ["RestrictedError", "bypassesPageCacheForForm", "componentJsonLd", "createTagCache", "currentFormPost", "defineComponentView", "defineRichTextComponentView", "defineShell", "defineTemplates", "editableFor", "formStateOf", "isRestrictedError", "pageHead", "pageKey", "pageOf", "pictureOf", "readShell", "richTextComponentJsonLd", "richTextSegments", "seoHead", "stegaClean", "stegaDecode", "stegaEncode", "stegaSplit", "templateFor", "viewOf"]
      .map((name) => [name, null]),
  ),
};
const adapters = Object.entries(handsOut).flatMap(([name, read]) => (read === null ? [] : [[name, read] as const]));

const others = (visitor: string) => reads.filter((r) => r.visitor !== visitor || r.token !== "Bearer arr_server");

describe("the clients the adapter hands out", () => {
  beforeEach(() => {
    reads.length = 0;
  });

  it("are all here", () => {
    expect([...Object.keys(adapter), ...Object.keys(loader)].sort()).toEqual(Object.keys(handsOut).sort());
  });

  it.each(adapters)("%s reads as a visitor who isn't signed in", async (_name, read) => {
    await read({});
    expect(reads.length).toBeGreaterThan(0);
    expect(others("public")).toEqual([]);
  });

  it("read for the visitor the hook names", async () => {
    for (const [visitor, header] of [[null, "public"], [undefined, "public"], [{ groups: [] }, "signedIn"], [{ groups: ["members", "staff"] }, "members, staff"]] as [Visitor | null | undefined, string][]) {
      reads.length = 0;
      await through(contextFor(false), { visitor: () => visitor }, fromLocals);
      expect(reads.length).toBeGreaterThan(0);
      expect(others(header)).toEqual([]);
    }
  });

  it("fail at the first read when the hook names what can't be a group, so a page that reads nothing still answers", async () => {
    const visitor = () => ({ groups: ["news, staff"] });
    reads.length = 0;
    await expect(through(contextFor(false), { visitor }, fromLocals)).rejects.toThrow(/"news, staff" can't be/);
    expect(reads).toEqual([]);
    const middleware = adapter.aroniaMiddleware(bare, { baseUrl: "https://cms.example.com", fetch: cms, cache: null, visitor });
    const response = (await middleware(contextFor(false), async () => new Response("Signed out"))) as Response;
    expect(await response.text()).toBe("Signed out");
    expect(response.headers.get("Cache-Control")).toBe("private, max-age=0");
  });

  it("read as a visitor who isn't signed in on a prerendered page, with and without the site option", async () => {
    for (const options of [{ site: "main" }, { site: "main", visitor: () => ({ groups: ["members"] }) }]) await through(contextFor(true), options, fromLocals);
    // Without the option the client is the app's own, which names its site per read here.
    await through(contextFor(true), {}, async (context) => context.locals.aronia!.client.forSite("main") as AroniaClient<Schema>);
    expect(reads.length).toBeGreaterThan(0);
    expect(others("public")).toEqual([]);
  });

  it("read the preview's stack in preview, with its token", async () => {
    await through(contextFor(false, { cookie: `aronia_preview=${previewToken}` }), {}, fromLocals);
    expect(new Set(reads.map((r) => r.token))).toEqual(new Set([`Bearer ${previewToken}`]));
  });
});
