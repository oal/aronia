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
