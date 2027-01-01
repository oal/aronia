// Every client the adapter hands out reads as a visitor who isn't signed in unless the caller names the visitor
// (docs/spec/07-frontend.md#members-only-content). A new export of server.ts or index.tsx joins `handsOut`, with a client or without.
import { beforeEach, describe, expect, it, vi } from "vitest";
import { createClient, createTagCollector, type AroniaClient, type Entry, type Visitor } from "@aronia-cms/client";

let cookie: string | undefined;
vi.mock("@tanstack/react-start/server", () => ({
  getRequest: () => new Request("https://www.example.com/"),
  getRequestHeader: (name: string) => (name === "cookie" ? cookie : undefined),
  getRequestUrl: () => new URL("https://www.example.com/"),
  getResponseHeader: () => undefined,
  setResponseHeader: () => undefined,
  setResponseStatus: () => undefined,
}));
const server = await import("../src/server.js");
const index = await import("../src/index.js");

interface Schema {
  types: { landingPage: Entry<"landingPage", { heading: string }> };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" }; docs: { locales: "en" } };
}
const schema = { hash: "sha256:abc", sites: { main: { locales: ["en"], defaultLocale: "en" }, docs: { locales: ["en"], defaultLocale: "en" } } } as const;

const previewToken = "arp_abcdefghijklmnop";
/** The reads of content: each one's token and visitor. */
const reads: { path: string; token: string | null; visitor: string | null }[] = [];
const cms: typeof fetch = async (input, init) => {
  const request = new Request(input, init);
  const path = new URL(request.url).pathname.replace(/^\/api\/query\/v1/, "");
  const site = (id: string) => ({ id, locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: `https://${id === "main" ? "www" : id}.example.com`, indexable: true, meta: { cacheTags: [] } });
  if (path === "/preview") return Response.json({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null });
  // Which sites there are is no content: the same for every visitor.
  if (path === "/sites") return Response.json({ items: [site("main"), site("docs")], meta: { cacheTags: [] } });
  if (/^\/sites\/\w+$/.test(path)) return Response.json(site(path.slice("/sites/".length)));
  reads.push({ path, token: request.headers.get("authorization"), visitor: request.headers.get("aronia-visitor-groups") });
  if (path === "/graphql") return Response.json({ data: {} });
  return Response.json({ kind: "entry", entry: { id: "0195", type: "landingPage", locale: "en", sys: {}, fields: {} }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [], items: [], next: null, meta: { cacheTags: [] } });
};
const bare = createClient<Schema>({ baseUrl: "https://cms.example.com", schema, fetch: cms, token: "arr_server" });
const options = { baseUrl: "https://cms.example.com", fetch: cms };

type Named = { visitor?: Visitor | null };
/** What each export gives an app to read with: a function that uses its client, or null for one that hands out none. */
const handsOut: Record<string, ((named: Named, use: (client: AroniaClient<Schema>) => Promise<unknown>) => Promise<unknown>) | null> = {
  aroniaHandler: null,
  bypassesPageCacheForForm: null,
  cacheAtMost: null,
  clientForRequest: async (named, use) => use(await server.clientForRequest(bare, new Request("https://www.example.com/sitemap.xml"), named)),
  createTagCache: null,
  currentFormPost: null,
  formStateOf: null,
  // It reads the page itself.
  loadPage: (named) => server.loadPage(bare, "/", { ...options, ...named }),
  pathInput: null,
  routerNonce: null,
  withRequest: (named, use) => server.withRequest(bare, use, { ...options, ...named }),
  // What a page renders with.
  ...Object.fromEntries(
    ["AroniaPreview", "AroniaStatistics", "ComponentItem", "ComponentList", "FieldHint", "Form", "Image", "PageProvider", "PageTemplate", "PreviewProvider", "RichText", "componentJsonLd", "defineComponentView", "defineRichTextComponentView", "defineTemplates", "pageHead", "richTextComponentJsonLd", "seoHead", "stegaClean", "stegaDecode", "stegaEncode", "stegaSplit", "useEditable", "usePage", "usePreview"]
      .map((name) => [name, null]),
  ),
};
const adapters = Object.entries(handsOut).flatMap(([name, read]) => (read === null ? [] : [[name, read] as const]));

/** One read of each kind, also through the clients made from it. */
async function readAll(client: AroniaClient<Schema>): Promise<void> {
  await client.resolve("/");
  await client.entries("landingPage", { limit: 1 });
  await client.search("hello");
  await client.run(client.q.tree());
  await client.batch({ one: client.q.routes() });
  await client.graphql("{ __typename }", undefined, { trusted: false });
  for await (const _ of client.pages(client.q.routes())) break;
  await client.withTags(createTagCollector()).routes({ limit: 2 });
  await client.forSite("docs").routes();
}

describe("the clients the adapter hands out", () => {
  beforeEach(() => {
    cookie = undefined;
    reads.length = 0;
  });

  it("are all here", () => {
    expect([...Object.keys(server), ...Object.keys(index)].sort()).toEqual(Object.keys(handsOut).sort());
  });

  it.each(adapters)("%s reads as a visitor who isn't signed in, or as the one it is given", async (_name, read) => {
    for (const [named, header] of [
      [{}, "public"],
      [{ visitor: undefined } as unknown as Named, "public"],
      [{ visitor: null }, "public"],
      [{ visitor: { groups: [] } }, "signedIn"],
      [{ visitor: { groups: ["members", "staff"] } }, "members, staff"],
    ] as const) {
      reads.length = 0;
      await read(named, readAll);
      expect(reads.length).toBeGreaterThan(0);
      expect(reads.filter((r) => r.visitor !== header || r.token !== "Bearer arr_server"), `${JSON.stringify(named)}`).toEqual([]);
    }
  });

  it("read with the token's own groups only when the caller asks", async () => {
    const client = await server.clientForRequest(bare, new Request("https://www.example.com/export"));
    await client.withVisitor(undefined).routes();
    expect(reads).toEqual([{ path: "/sites/main/routes", token: "Bearer arr_server", visitor: null }]);
  });

  it("read the preview's stack in preview, with its token", async () => {
    cookie = `aronia_preview=${previewToken}`;
    await server.withRequest(bare, readAll, options);
    expect(new Set(reads.map((r) => r.token))).toEqual(new Set([`Bearer ${previewToken}`]));
    expect(reads.every((r) => r.visitor === null)).toBe(true);
  });
});
