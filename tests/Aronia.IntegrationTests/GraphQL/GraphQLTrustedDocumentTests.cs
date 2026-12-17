using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Example.Model;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations.GraphQL;
using Aronia.Testing;

namespace Aronia.IntegrationTests.GraphQL;

/// <summary>
/// Trusted documents (M9-B2, docs/spec/06-api.md#graphql): <c>graphql.registerDocuments</c> checks documents against the
/// schema and stores them by the SHA-256 of their text; in production <c>GET /graphql?id=</c> (and a POST with
/// <c>documentId</c> or <c>extensions.persistedQuery.sha256Hash</c>) runs a registered one for anyone, with REST's caching,
/// while ad-hoc documents stay gated; an unregistered id is <c>not_found</c>/<c>trustedDocument</c>; one a schema change
/// broke is refused and flagged by <c>graphql.listDocuments</c>.
/// </summary>
public sealed class GraphQLTrustedDocumentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string ArticlePage = """
        query ArticlePage($path: String!) {
          resolve(path: $path) {
            __typename
            ... on EntryRoute { entry { ... on Article { heading author { name } } } }
          }
        }
        """;

    /// <summary>A host outside development (no ad-hoc documents, no introspection) with an author published.</summary>
    private static async Task<(AroniaTestHost Host, HttpClient Admin)> OutsideDevelopmentAsync()
    {
        var host = await AroniaTestHost.StartAsync<ExampleModel>(cms => cms.AddSite<MainSite>(), configuration: new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "test",
            ["Aronia:Authoring:DevelopmentToken"] = null,
            ["Aronia:Access:Grants:ops@example.com:Roles:0"] = "admin",
        });
        // Host code issues the first token as a user of this environment (the local developer's sign in only in development).
        var access = host.Services.GetRequiredService<Operations.Access.AccessOptions>();
        var token = (await host.Executor.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "Deploy", Scopes = ["admin"] },
            new Operations.ExecutionOptions(Operations.Actor.ForUser("ops@example.com", access, ["admin"])), Ct)).Secret;
        var admin = host.CreateAuthoringClient(token);
        var plan = JsonNode.Parse("""
            { "version": 1, "namespace": "3d7c1f0e-5b2a-4c8d-9e6f-a1b2c3d4e5f6", "changeset": { "title": "Seed" }, "publish": true,
              "steps": [ { "create": "author", "key": "ingrid", "fields": { "name": "Ingrid Haugland" } } ] }
            """)!;
        (await admin.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK);
        return (host, admin);
    }

    private static async Task<(HttpResponseMessage Response, JsonObject Body)> GetAsync(AroniaTestHost host, string url, Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        configure?.Invoke(request);
        var response = await host.Query.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response, text.Length == 0 ? [] : JsonNode.Parse(text)!.AsObject());
    }

    private static async Task<(HttpResponseMessage Response, JsonObject Body)> PostAsync(AroniaTestHost host, JsonObject body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "graphql") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        var response = await host.Query.SendAsync(request, Ct);
        return (response, JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject());
    }

    private static string? Reason(JsonObject body) => (string?)body["errors"]?[0]?["extensions"]?["reason"];

    [Fact]
    public async Task A_registered_document_runs_by_id_in_production_with_RESTs_caching_and_an_unregistered_one_is_refused()
    {
        await using var host = await SampleContent.StartAsync();
        var id = GraphQLDocumentIds.Of(ArticlePage);

        // Registering: a dry run says what it would store, the call stores it, and again it changes nothing.
        var dry = (await host.Authoring.PostJson("graphql/documents?dryRun=true", new JsonObject { ["documents"] = new JsonArray(ArticlePage, ArticlePage) })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(1, (int)dry["created"]!);
        var registered = (await host.Authoring.PostJson("graphql/documents", new JsonObject { ["documents"] = new JsonArray(ArticlePage) })).Expect(HttpStatusCode.OK).Json;
        var item = registered["items"]!.AsArray().Single()!;
        Assert.Equal(id, (string?)item["id"]);
        Assert.Equal(["ArticlePage"], item["operations"]!.AsArray().Select(o => (string?)o));
        Assert.True((bool)item["created"]!);
        var again = (await host.Authoring.PostJson("graphql/documents", new JsonObject { ["documents"] = new JsonArray(ArticlePage) })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(0, (int)again["created"]!);
        Assert.Equal(1, (int)again["unchanged"]!);
        Assert.Equal(1, await Database.CountEventsAsync(host, "graphql.documentsRegistered"));
        var listed = (await host.Authoring.GetJson("graphql/documents")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Single()!;
        Assert.True((bool)listed["valid"]!);
        Assert.Null(listed["document"]);

        // By id: the same data as the document itself, with REST's caching (public, ETag, 304, the cache tags).
        var variables = Uri.EscapeDataString("{\"path\":\"/journal/2027/layering-for-autumn-hikes\"}");
        var (byId, byIdBody) = await GetAsync(host, $"graphql?id={id}&variables={variables}");
        Assert.Equal(HttpStatusCode.OK, byId.StatusCode);
        Assert.True(byIdBody["errors"] is null, byIdBody.ToJsonString());
        Assert.Equal("Layering for autumn hikes", (string?)byIdBody["data"]!["resolve"]!["entry"]!["heading"]);
        var (adHoc, adHocBody) = await GetAsync(host, $"graphql?query={Uri.EscapeDataString(ArticlePage)}&variables={variables}");
        Assert.True(JsonNode.DeepEquals(adHocBody["data"], byIdBody["data"]));
        Assert.True(byId.Headers.CacheControl!.Public);
        Assert.Contains($"e:{SampleContent.Id("autumn-layering")}", string.Join(",", byId.Headers.GetValues("Cache-Tag")).Split(','));
        var (notModified, _) = await GetAsync(host, $"graphql?id=sha256:{id.ToUpperInvariant()}&variables={variables}",
            r => r.Headers.TryAddWithoutValidation("If-None-Match", byId.Headers.ETag!.Tag));
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        // POST with documentId (GraphQL over HTTP's persisted documents) and with Apollo's persistedQuery extension.
        var (posted, postedBody) = await PostAsync(host, new JsonObject { ["documentId"] = "sha256:" + id, ["variables"] = new JsonObject { ["path"] = "/journal/2027/layering-for-autumn-hikes" } });
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        Assert.True(JsonNode.DeepEquals(byIdBody["data"], postedBody["data"]));
        var (apollo, apolloBody) = await PostAsync(host, new JsonObject
        {
            ["extensions"] = new JsonObject { ["persistedQuery"] = new JsonObject { ["version"] = 1, ["sha256Hash"] = id } },
            ["variables"] = new JsonObject { ["path"] = "/journal/2027/layering-for-autumn-hikes" },
        });
        Assert.True(JsonNode.DeepEquals(byIdBody["data"], apolloBody["data"]), apolloBody.ToJsonString());

        // An unregistered id, an id that isn't one, and an id with a document.
        var (unknown, unknownBody) = await GetAsync(host, $"graphql?id={new string('a', 64)}");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("trustedDocument", Reason(unknownBody));
        Assert.True(unknown.Headers.CacheControl!.NoStore);
        var (malformed, malformedBody) = await GetAsync(host, "graphql?id=nope");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal("badInput", Reason(malformedBody));
        var (both, bothBody) = await GetAsync(host, $"graphql?id={id}&query={Uri.EscapeDataString(ArticlePage)}");
        Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);
        Assert.Equal("badInput", Reason(bothBody));
    }

    [Fact]
    public async Task In_production_trusted_documents_run_for_anyone_and_ad_hoc_ones_stay_gated()
    {
        var (host, deploy) = await OutsideDevelopmentAsync();
        await using var _ = host;
        using var __ = deploy;
        const string authors = "query Authors { authors(first: 5) { nodes { name } } }";
        (await deploy.PostJson("graphql/documents", new JsonObject { ["documents"] = new JsonArray(authors) })).Expect(HttpStatusCode.OK);

        var (trusted, trustedBody) = await GetAsync(host, $"graphql?id={GraphQLDocumentIds.Of(authors)}");
        Assert.Equal(HttpStatusCode.OK, trusted.StatusCode);
        Assert.Equal(["Ingrid Haugland"], trustedBody["data"]!["authors"]!["nodes"]!.AsArray().Select(n => (string?)n!["name"]));
        Assert.True(trusted.Headers.CacheControl!.Public);

        var (adHoc, adHocBody) = await GetAsync(host, $"graphql?query={Uri.EscapeDataString(authors)}");
        Assert.Equal(HttpStatusCode.Forbidden, adHoc.StatusCode);
        Assert.Equal("adHocDocumentsOff", Reason(adHocBody));
        // A document one character off is another document: unregistered.
        var (other, otherBody) = await GetAsync(host, $"graphql?id={GraphQLDocumentIds.Of(authors + " ")}");
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        Assert.Equal("trustedDocument", Reason(otherBody));
        // A bad token is still a 401 for a trusted document.
        var (unauthorized, _) = await GetAsync(host, $"graphql?id={GraphQLDocumentIds.Of(authors)}", r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "arr_nope"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        // Registering needs graphql.register (admin scope): a content token can't.
        var access = host.Services.GetRequiredService<Operations.Access.AccessOptions>();
        var content = host.CreateAuthoringClient((await host.Executor.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "Editor", Scopes = ["content:write"] },
            new Operations.ExecutionOptions(Operations.Actor.ForUser("ops@example.com", access, ["admin"])), Ct)).Secret);
        (await content.PostJson("graphql/documents", new JsonObject { ["documents"] = new JsonArray(authors) })).Problem(HttpStatusCode.Forbidden, "refused", "missingScope");
    }

    [Fact]
    public async Task Documents_that_dont_check_refuse_the_whole_registration()
    {
        await using var host = await SampleContent.StartAsync();
        var refused = (await host.Authoring.PostJson("graphql/documents", new JsonObject
        {
            ["documents"] = new JsonArray("query Fine { articles { nodes { heading } } }", "query Broken { articles { nodes { nope } } }", "mutation M { x }", "{ articles(", "fragment F on Article { heading }"),
        })).Problem(HttpStatusCode.BadRequest, "usage", "badDocument");
        var pointers = refused["errors"]!.AsArray().Select(e => (string?)e!["pointer"]).ToList();
        Assert.Equal(["/documents/1", "/documents/2", "/documents/3", "/documents/4"], pointers);
        Assert.Contains("nope", (string?)refused["errors"]![0]!["message"], StringComparison.Ordinal);
        Assert.Empty((await host.Authoring.GetJson("graphql/documents")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        (await host.Authoring.PostJson("graphql/documents", new JsonObject { ["documents"] = new JsonArray() })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task A_document_a_schema_change_broke_is_refused_and_flagged()
    {
        await using var host = await SampleContent.StartAsync();
        // As if registered before the schema lost the field: stored without a check.
        const string stale = "query Stale { articles { nodes { heading retiredField } } }";
        var id = GraphQLDocumentIds.Of(stale);
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.graphql_documents (id, document, operations, registered_at, registered_by, schema_hash)
            VALUES ($1, $2, ARRAY['Stale'], now(), '{"kind":"system","id":"system","client":null}', 'sha256:earlier')
            """, id, stale);
        var listed = (await host.Authoring.GetJson("graphql/documents?text=true")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Single()!;
        Assert.False((bool)listed["valid"]!);
        Assert.Contains("retiredField", (string?)listed["problem"], StringComparison.Ordinal);
        Assert.Equal(stale, (string?)listed["document"]);

        var (response, body) = await GetAsync(host, $"graphql?id={id}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("badDocument", Reason(body));
        Assert.Contains("isn't valid against the schema served now", (string?)body["errors"]![0]!["message"], StringComparison.Ordinal);
    }
}
