import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { createClient, isAroniaError, isRestrictedError, RestrictedError, visitorHeader, type Entry } from "../src/index.js";

// Members-only content (M20-A, docs/spec/07-frontend.md#members-only-content).
type Page = Entry<"page", { heading: string }>;
interface Schema {
  types: { page: Page };
  pageTypes: "page";
  sites: { main: { locales: "en" } };
  filters: { page: {} };
  sorts: { page: never };
  singletons: {};
  presets: never;
}
const schema = { hash: "sha256:abc", sites: { main: { locales: ["en"], defaultLocale: "en" } } } as const;

function fakeFetch(respond: () => Response) {
  const calls: Record<string, string>[] = [];
  const impl = (async (_input: RequestInfo | URL, init?: RequestInit) => {
    calls.push((init?.headers ?? {}) as Record<string, string>);
    return respond();
  }) as typeof fetch;
  return { impl, calls };
}

const problem = (status: number, code: string) =>
  new Response(
    JSON.stringify({ title: "The content is restricted", status, code, reason: "restricted", detail: "What is at '/members' in 'main' is restricted.", hint: null, fix: null, errors: [], visibility: [["members"]] }),
    { status, headers: { "content-type": "application/problem+json" } },
  );

describe("visitors and restricted reads", () => {
  it("sends the visitor's groups with the read token, per client or per call", async () => {
    const { impl, calls } = fakeFetch(() => problem(403, "refused"));
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, token: "arr_x", visitor: { groups: ["members", "staff"] } });
    await cms.resolve("/a").catch(() => undefined);
    await cms.resolve("/b", { visitor: { groups: [] } }).catch(() => undefined);
    await cms.withVisitor(undefined).resolve("/c").catch(() => undefined);
    // A visitor who isn't signed in reads public content only, though the token holds groups.
    await cms.withVisitor(null).resolve("/d").catch(() => undefined);
    expect(calls.map((h) => h["aronia-visitor-groups"])).toEqual(["members, staff", "signedIn", undefined, "public"]);
    expect(visitorHeader({ groups: [] })).toBe("signedIn");
  });

  it("names only groups a read token can hold", async () => {
    const { valid, invalid } = JSON.parse(readFileSync(new URL("../../../tests/fixtures/visibility/groups.json", import.meta.url), "utf8")) as { valid: string[]; invalid: string[] };
    expect(visitorHeader({ groups: valid })).toBe(valid.join(", "));
    for (const name of invalid) {
      expect(() => visitorHeader({ groups: ["members", name] }), JSON.stringify(name)).toThrow(TypeError);
      expect(() => visitorHeader({ groups: [name] })).toThrow(`${JSON.stringify(name)} can't be a visibility group's name`);
    }
    // What untyped code passes on: a claim that isn't there.
    expect(() => visitorHeader({ groups: [undefined as unknown as string] })).toThrow(TypeError);
    expect(visitorHeader({ groups: [] })).toBe("signedIn");
    expect(visitorHeader(null)).toBe("public");
    // Refused before anything is asked, wherever the visitor is named: by each read, so a page that reads nothing still renders.
    const { impl, calls } = fakeFetch(() => problem(403, "refused"));
    const options = { baseUrl: "http://cms.example.com", schema, fetch: impl, token: "arr_x" };
    const visitor = { groups: ["news, staff"] };
    const cms = createClient<Schema>(options);
    const missing = { groups: undefined } as unknown as { groups: string[] };
    for (const client of [createClient<Schema>({ ...options, visitor }), cms.withVisitor(visitor), cms.withVisitor(visitor).forSite("main"), cms.withVisitor(missing)]) {
      await expect(client.resolve("/a")).rejects.toThrow(TypeError);
      await expect(client.site()).rejects.toThrow(TypeError);
      await expect(client.graphql("{ x }", undefined, { trusted: false })).rejects.toThrow(TypeError);
    }
    await expect(cms.resolve("/a", { visitor })).rejects.toThrow(/"news, staff" can't be/);
    expect(calls).toEqual([]);
  });

  it("keeps the visitor out of a query's arguments, so one too long for a URL posts as it would without", async () => {
    const posted: { headers: Record<string, string>; body: unknown }[] = [];
    const impl = (async (_input: RequestInfo | URL, init?: RequestInit) => {
      posted.push({ headers: init?.headers as Record<string, string>, body: JSON.parse(init!.body as string) });
      return Response.json({ query: { items: [], next: null, meta: { cacheTags: [] } }, meta: { cacheTags: [] } });
    }) as typeof fetch;
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, token: "arr_x", batchGetLimit: 10 });
    const visitor = { groups: ["members"] };
    await cms.entries("page", { visitor, token: "arr_y", limit: 5 });
    await cms.search("hello", { visitor });
    await cms.routes({ visitor });
    await cms.tree({ visitor, pageSize: 50, maxNodes: 100 }).catch(() => undefined);
    expect(posted.map((p) => p.body)).toEqual([
      { query: { entries: { site: "main", type: "page", limit: 5 } } },
      { query: { search: { site: "main", q: "hello" } } },
      { query: { routes: { site: "main" } } },
      { query: { tree: { site: "main", limit: 50 } } },
    ]);
    expect(posted.map((p) => p.headers["aronia-visitor-groups"])).toEqual(["members", "members", "members", "members"]);
  });

  it("reads for the visitor with a token given as an Authorization header, which a token takes the place of", async () => {
    const { impl, calls } = fakeFetch(() => problem(403, "refused"));
    for (const name of ["Authorization", "authorization", "AUTHORIZATION"]) {
      calls.length = 0;
      const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, headers: { [name]: "Bearer arr_x", "X-Trace": "1" } });
      await cms.withVisitor(null).resolve("/a").catch(() => undefined);
      await cms.resolve("/b", { visitor: { groups: ["members"] } }).catch(() => undefined);
      await cms.withToken("arp_y").withVisitor(null).resolve("/c").catch(() => undefined);
      await cms.resolve("/d").catch(() => undefined);
      expect(calls.map(({ authorization, "aronia-visitor-groups": visitor }) => [authorization, visitor])).toEqual([
        ["Bearer arr_x", "public"], ["Bearer arr_x", "members"], ["Bearer arp_y", "public"], ["Bearer arr_x", undefined],
      ]);
      expect(calls.every((h) => h["x-trace"] === "1" && Object.keys(h).filter((k) => k.toLowerCase() === "authorization").length === 1)).toBe(true);
    }
  });

  it("sends no visitor header without a token (it would mean nothing)", async () => {
    const { impl, calls } = fakeFetch(() => problem(401, "unauthenticated"));
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, visitor: { groups: ["members"] } });
    await cms.resolve("/a").catch(() => undefined);
    expect(calls[0]!["aronia-visitor-groups"]).toBeUndefined();
  });

  it("throws RestrictedError with the visibility it needs, from REST and GraphQL alike", async () => {
    const anonymous = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: fakeFetch(() => problem(401, "unauthenticated")).impl });
    const error = await anonymous.resolve("/members").catch((e: unknown) => e);
    expect(isRestrictedError(error)).toBe(true);
    expect(isAroniaError(error, "unauthenticated")).toBe(true);
    const restricted = error as RestrictedError;
    expect(restricted.visibility).toEqual([["members"]]);
    expect(restricted.signedIn).toBe(false);

    const graphql = new Response(
      JSON.stringify({
        data: { entry: null },
        errors: [{ message: "Entry is restricted.", path: ["entry"], extensions: { code: "restricted", reason: "restricted", status: 403, visibility: [["members"]] } }],
      }),
      { status: 200, headers: { "content-type": "application/json" } },
    );
    const member = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: fakeFetch(() => graphql.clone()).impl, token: "arr_x" });
    const fromGraphQL = await member.graphql("{ entry(id: \"x\") { id } }", undefined, { trusted: false }).catch((e: unknown) => e);
    expect(fromGraphQL).toBeInstanceOf(RestrictedError);
    expect((fromGraphQL as RestrictedError).signedIn).toBe(true);
    expect((fromGraphQL as RestrictedError).code).toBe("refused");
    expect((fromGraphQL as RestrictedError).visibility).toEqual([["members"]]);
  });
});
