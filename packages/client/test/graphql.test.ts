import { parse } from "@0no-co/graphql.web";
import { describe, expect, expectTypeOf, it, vi } from "vitest";
import {
  createClient,
  createTagCollector,
  documentId,
  documentText,
  isAroniaError,
  operationNameOf,
  resolveDocument,
  sameDocument,
  type DocumentDecoration,
  type DocumentNodeLike,
  type GraphQLResult,
  type TrustedDocuments,
} from "../src/index.js";

// A typed document as gql.tada's graphql() returns it: a parsed document carrying its result and variables types.
type ArticleResult = { entry: { __typename: "Article"; heading: string | null; tags: readonly { label: string | null }[] } | null };
type ArticleVariables = { id: string; locale?: string | null };
const ArticleDetails = {
  kind: "Document",
  definitions: [
    { kind: "OperationDefinition", name: { value: "ArticleDetails" } },
    { kind: "FragmentDefinition", name: { value: "TagFields" } },
  ],
} as DocumentNodeLike & DocumentDecoration<ArticleResult, ArticleVariables>;

const text = "query ArticleDetails($id: ID!, $locale: String) { entry(id: $id, locale: $locale) { __typename ... on Article { heading tags { ...TagFields } } } }\n\nfragment TagFields on Tag { label }";
const documents = {
  ArticleDetails: { id: "a".repeat(64), query: text },
} as const satisfies TrustedDocuments;

interface Call {
  url: string;
  method: string;
  body: string | undefined;
  headers: Record<string, string>;
}

function fakeFetch(respond: () => Response) {
  const calls: Call[] = [];
  const impl = (async (input: RequestInfo | URL, init?: RequestInit) => {
    calls.push({ url: String(input), method: init?.method ?? "GET", body: init?.body as string | undefined, headers: (init?.headers ?? {}) as Record<string, string> });
    return respond();
  }) as typeof fetch;
  return { impl, calls };
}

const ok = (body: object, tags = "e:1") =>
  new Response(JSON.stringify(body), { status: 200, headers: { "content-type": "application/graphql-response+json", "Cache-Tag": tags } });

const answer = {
  data: { entry: { __typename: "Article", heading: "Hello", tags: [{ label: "Guides" }] } },
  extensions: { cacheTags: ["e:1", "e:2"] },
};

describe("graphql", () => {
  it("sends a trusted document by id in production, with sorted variables, and types the result", async () => {
    const { impl, calls } = fakeFetch(() => ok(answer));
    const tags = createTagCollector();
    const cms = createClient({ baseUrl: "https://cms.example.com", fetch: impl, documents, trustedDocuments: true }).withTags(tags);
    const result = await cms.graphql(ArticleDetails, { locale: "en", id: "0195" });
    expectTypeOf(result).toEqualTypeOf<GraphQLResult<ArticleResult>>();
    expect(result.data.entry?.heading).toBe("Hello");
    expect(result.errors).toEqual([]);
    expect(result.cacheTags).toEqual(["e:1", "e:2"]);
    expect(tags.tags).toEqual(["e:1", "e:2"]);
    const url = new URL(calls[0]!.url);
    expect(url.pathname).toBe("/api/query/v1/graphql");
    expect(url.searchParams.get("id")).toBe("a".repeat(64));
    expect(url.searchParams.get("query")).toBeNull();
    expect(url.searchParams.get("operationName")).toBe("ArticleDetails");
    expect(url.searchParams.get("variables")).toBe('{"id":"0195","locale":"en"}');
    expect(calls[0]!.headers["accept"]).toContain("application/graphql-response+json");
  });

  it("sends the text in development, and a missing required variable is a type error", async () => {
    const { impl, calls } = fakeFetch(() => ok(answer));
    const cms = createClient({ baseUrl: "https://cms.example.com", fetch: impl, documents, trustedDocuments: false });
    await cms.graphql(ArticleDetails, { id: "0195" });
    const url = new URL(calls[0]!.url);
    expect(url.searchParams.get("query")).toBe(text);
    expect(url.searchParams.get("id")).toBeNull();
    // @ts-expect-error id is required
    await cms.graphql(ArticleDetails, { locale: "en" });
    // @ts-expect-error the variables are required
    await cms.graphql(ArticleDetails);
  });

  it("hashes a string document it has no entry for, and takes an id a document carries", async () => {
    const { impl, calls } = fakeFetch(() => ok({ data: { authors: { nodes: [] } } }));
    const cms = createClient({ baseUrl: "https://cms.example.com", fetch: impl, trustedDocuments: true });
    const query = "query Authors { authors { nodes { name } } }";
    await cms.graphql(query as string & DocumentDecoration<{ authors: { nodes: { name: string | null }[] } | null }, {}>);
    expect(new URL(calls[0]!.url).searchParams.get("id")).toBe(await documentId(query));
    expect(await documentId("query A { __typename }")).toMatch(/^[0-9a-f]{64}$/);

    const persisted = { kind: "Document", definitions: [], documentId: "sha256:" + "b".repeat(64) } as DocumentNodeLike & { documentId: string } & DocumentDecoration<{ x: number }, {}>;
    await cms.graphql(persisted);
    expect(new URL(calls[1]!.url).searchParams.get("id")).toBe("sha256:" + "b".repeat(64));
  });

  it("returns field errors with data, and throws a request error as an AroniaError with the response's tags", async () => {
    const partial = { data: { entry: null }, errors: [{ message: "No entry.", path: ["entry"], extensions: { code: "not_found", reason: "entry", status: 404 } }], extensions: { cacheTags: [] } };
    const { impl } = fakeFetch(() => ok(partial, ""));
    const cms = createClient({ baseUrl: "https://cms.example.com", fetch: impl, documents, trustedDocuments: true });
    const result = await cms.graphql(ArticleDetails, { id: "0195" });
    expect(result.data.entry).toBeNull();
    expect(result.errors[0]?.extensions?.reason).toBe("entry");

    const refused = fakeFetch(
      () =>
        new Response(JSON.stringify({ errors: [{ message: "No trusted document is registered with the id.", extensions: { code: "not_found", reason: "trustedDocument", status: 404 } }] }), {
          status: 404,
          headers: { "content-type": "application/graphql-response+json", "Cache-Tag": "r:main:en" },
        }),
    );
    const failing = createClient({ baseUrl: "https://cms.example.com", fetch: refused.impl, documents, trustedDocuments: true });
    const error = await failing.graphql(ArticleDetails, { id: "0195" }).catch((e: unknown) => e);
    expect(isAroniaError(error, "not_found")).toBe(true);
    expect(isAroniaError(error) && error.reason).toBe("trustedDocument");
    expect(isAroniaError(error) && error.status).toBe(404);
  });

  it("sends the text once when the host doesn't know the id, and throws what the host then says", async () => {
    const unknown = () =>
      new Response(JSON.stringify({ errors: [{ message: "No trusted document.", extensions: { code: "not_found", reason: "trustedDocument", status: 404 } }] }), {
        status: 404,
        headers: { "content-type": "application/graphql-response+json" },
      });
    let n = 0;
    const { impl, calls } = fakeFetch(() => (n++ === 0 ? unknown() : ok(answer)));
    const cms = createClient({ baseUrl: "https://cms.example.com", fetch: impl, documents, trustedDocuments: true });
    const result = await cms.graphql(ArticleDetails, { id: "0195" });
    expect(result.data.entry?.heading).toBe("Hello");
    expect(new URL(calls[0]!.url).searchParams.get("id")).toBe("a".repeat(64));
    expect(new URL(calls[1]!.url).searchParams.get("query")).toBe(text);
    expect(new URL(calls[1]!.url).searchParams.get("id")).toBeNull();

    const refusedAdHoc = () =>
      new Response(JSON.stringify({ errors: [{ message: "Ad-hoc documents are off.", extensions: { code: "refused", reason: "adHocDocumentsOff", status: 403 } }] }), {
        status: 403,
        headers: { "content-type": "application/graphql-response+json" },
      });
    let m = 0;
    const production = fakeFetch(() => (m++ === 0 ? unknown() : refusedAdHoc()));
    const strict = createClient({ baseUrl: "https://cms.example.com", fetch: production.impl, documents, trustedDocuments: true });
    const error = await strict.graphql(ArticleDetails, { id: "0195" }).catch((e: unknown) => e);
    expect(isAroniaError(error, "refused") && error.reason).toBe("adHocDocumentsOff");
    expect(production.calls).toHaveLength(2);
  });

  it("falls back to a POST with documentId when the URL would be too long, and sends a preview token", async () => {
    const { impl, calls } = fakeFetch(() => ok(answer));
    const cms = createClient({ baseUrl: "https://cms.example.com", fetch: impl, documents, trustedDocuments: true, batchGetLimit: 100 });
    await cms.withToken("arp_preview").graphql(ArticleDetails, { id: "x".repeat(200) });
    expect(calls[0]!.method).toBe("POST");
    expect(JSON.parse(calls[0]!.body!)).toEqual({ documentId: "sha256:" + "a".repeat(64), operationName: "ArticleDetails", variables: { id: "x".repeat(200) } });
    expect(calls[0]!.headers["authorization"]).toBe("Bearer arp_preview");
  });

  it("refuses an operation that isn't among the trusted documents in development without its text", async () => {
    const { impl } = fakeFetch(() => ok(answer));
    const cms = createClient({ baseUrl: "https://cms.example.com", fetch: impl, trustedDocuments: false });
    await expect(cms.graphql(ArticleDetails, { id: "1" })).rejects.toThrow(/trusted documents/);
    expect(operationNameOf("query  Named($a: Int) { x }")).toBe("Named");
  });

  // A document as gql.tada builds it: the operation parsed (no loc: gql.tada keeps a source only for fragments) with
  // its fragments' definitions appended.
  const tada = (operation: string, ...fragments: string[]) =>
    ({
      kind: "Document",
      definitions: [...parse(operation).definitions, ...fragments.flatMap((f) => parse(f).definitions)],
    }) as unknown as DocumentNodeLike & DocumentDecoration<ArticleResult, ArticleVariables>;
  const operation = "query ArticleDetails($id: ID!, $locale: String) { entry(id: $id, locale: $locale) { __typename ... on Article { heading tags { ...TagFields } } } }";
  const fragment = "fragment TagFields on Tag { label }";

  it("sends a parsed document's own text in development, not the trusted documents' (M10-A)", async () => {
    // The front end changed the query after codegen ran: development runs what the code says, and says the module is stale.
    const changed = tada(operation.replace("heading", "heading summary"), fragment);
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    try {
      const { impl, calls } = fakeFetch(() => ok(answer));
      const cms = createClient({ baseUrl: "https://cms.example.com", fetch: impl, documents, trustedDocuments: false });
      await cms.graphql(changed, { id: "0195" });
      await cms.graphql(changed, { id: "0196" });
      const sent = new URL(calls[0]!.url).searchParams.get("query")!;
      expect(sent).toContain("heading summary");
      expect(sameDocument(sent, operation.replace("heading", "heading summary") + "\n" + fragment)).toBe(true);
      expect(warn).toHaveBeenCalledTimes(1);
      expect(String(warn.mock.calls[0]![0])).toMatch(/stale.*ArticleDetails.*aronia codegen/);
    } finally {
      warn.mockRestore();
    }

    // In production a stale entry is refused, never sent by an id that names another document.
    const production = fakeFetch(() => ok(answer));
    const strict = createClient({ baseUrl: "https://cms.example.com", fetch: production.impl, documents, trustedDocuments: true });
    await expect(strict.graphql(changed, { id: "0195" })).rejects.toThrow(/stale.*rerun aronia codegen/i);
    expect(production.calls).toHaveLength(0);
  });

  it("tells the same document apart from a changed one, whatever the layout and fragment order", async () => {
    // The trusted entry as codegen extracted it (its own layout), the parsed document printed: the same document, not stale.
    const same = tada(operation, fragment);
    const resolved = resolveDocument(same, documents);
    expect(resolved.stale).toBe(false);
    expect(resolved.id).toBe("a".repeat(64));
    expect(sameDocument(documentText(same)!, text)).toBe(true);
    expect(sameDocument("query A { x, y # comment\n }", "query   A{x y}")).toBe(true);
    expect(sameDocument("fragment F on T { a }\nquery A { ...F }", "query A { ...F } fragment F on T { a }")).toBe(true);
    expect(sameDocument('query A { x(s: "a\\u0041") }', 'query A { x(s: "aA") }')).toBe(true);
    expect(sameDocument("query A { x }", "query A { y }")).toBe(false);
    expect(sameDocument("query A { x(n: 1) }", "query A { x(n: 2) }")).toBe(false);
    // Every value kind prints back to the same document.
    const values = 'query V($a: [Int!]! = [1, 2], $b: In) @d(x: true) { f(a: $a, s: "q\\"", e: ENUM, n: null, o: {k: 1.5, l: [false]}) @include(if: true) { ... on T { g } ... @skip(if: false) { h } al: i } }';
    expect(sameDocument(documentText({ kind: "Document", definitions: parse(values).definitions } as unknown as DocumentNodeLike)!, values)).toBe(true);
    // A document that carries only names has no text of its own: the trusted documents' is sent, as before.
    expect(documentText(ArticleDetails)).toBeNull();
    expect(resolveDocument(ArticleDetails, documents)).toEqual({ operationName: "ArticleDetails", id: "a".repeat(64), query: text, stale: false });
    // An operation named as something every object has isn't among the trusted documents.
    for (const name of ["constructor", "toString", "__proto__"]) {
      const query = `query ${name} { x }`;
      expect(resolveDocument(query, documents)).toEqual({ operationName: name, id: null, query, stale: false });
    }
  });
  it("gives a client's bound site to a document that declares $site and wasn't given one", async () => {
    const { impl, calls } = fakeFetch(() => ok(answer));
    const cms = createClient({ baseUrl: "https://cms.example.com", fetch: impl, trustedDocuments: false });
    type Vars = { id: string; site?: string | null };
    const withSite = "query Entry($id: ID!, $site: String) { entry(id: $id, site: $site) { id } }" as string & DocumentDecoration<{ entry: { id: string } | null }, Vars>;
    const variablesOf = (i: number) => new URL(calls[i]!.url).searchParams.get("variables");

    await cms.forSite("docs").graphql(withSite, { id: "1" });
    expect(variablesOf(0)).toBe('{"id":"1","site":"docs"}');
    // What the caller gives stays, null included; a client bound to no site sends nothing more.
    await cms.forSite("docs").graphql(withSite, { id: "1", site: "main" });
    expect(variablesOf(1)).toBe('{"id":"1","site":"main"}');
    await cms.forSite("docs").graphql(withSite, { id: "1", site: null });
    expect(variablesOf(2)).toBe('{"id":"1","site":null}');
    await cms.graphql(withSite, { id: "1" });
    expect(variablesOf(3)).toBe('{"id":"1"}');
    // createClient's own site binds as forSite does, and a parsed document's variable definitions are read.
    const bound = createClient({ baseUrl: "https://cms.example.com", fetch: impl, trustedDocuments: false, site: "docs" });
    const parsed = parse("query Entry($id: ID!, $site: String) { entry(id: $id, site: $site) { id } }") as unknown as DocumentNodeLike & DocumentDecoration<{ entry: { id: string } | null }, Vars>;
    await bound.graphql(parsed, { id: "1" });
    expect(variablesOf(4)).toBe('{"id":"1","site":"docs"}');
    // A document without $site (an argument named site, a variable named otherwise, a shorthand query) is sent as it is.
    await bound.graphql("query Entry($id: ID!, $siteId: String) { entry(id: $id, site: $siteId) { id } }" as string & DocumentDecoration<unknown, { id: string }>, { id: "1" });
    expect(variablesOf(5)).toBe('{"id":"1"}');
    await bound.graphql('{ entry(id: "1", site: "main") { id } }' as string & DocumentDecoration<unknown, {}>);
    expect(variablesOf(6)).toBeNull();
    // Of several operations, the one named runs.
    await bound.graphql("query A($id: ID!) { entry(id: $id) { id } } query B($site: String) { menu(site: $site) { id } }" as string & DocumentDecoration<unknown, { id: string }>, { id: "1" });
    expect(variablesOf(7)).toBe('{"id":"1"}');
  });
});
