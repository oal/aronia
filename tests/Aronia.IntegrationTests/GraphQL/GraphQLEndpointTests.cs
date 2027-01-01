using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Example.Model;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Testing;

namespace Aronia.IntegrationTests.GraphQL;

/// <summary>
/// <c>GET</c>/<c>POST /api/query/v1/graphql</c> (M9-B1): REST's caching headers (ETag and 304, Cache-Control, Vary, the
/// cache-tag header) beside <c>extensions.cacheTags</c>, read tokens and visibility as REST, preview tokens
/// (<c>private, no-store</c>), GraphQL-over-HTTP statuses and media types, ad-hoc documents only in development or with
/// a read token on a site that enables them, and introspection in development only.
/// </summary>
public sealed class GraphQLEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Listing = "{ articles(sort: [publishedOn_DESC], first: 2) { nodes { heading author { name } } } }";

    private static async Task<(HttpResponseMessage Response, JsonObject Body)> GetAsync(AroniaTestHost host, string query, Action<HttpRequestMessage>? configure = null,
        string? variables = null)
    {
        var url = "graphql?query=" + Uri.EscapeDataString(query) + (variables is null ? "" : "&variables=" + Uri.EscapeDataString(variables));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        configure?.Invoke(request);
        var response = await host.Query.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response, text.Length == 0 ? [] : JsonNode.Parse(text)!.AsObject());
    }

    private static async Task<(HttpResponseMessage Response, JsonObject Body)> PostAsync(AroniaTestHost host, JsonObject body, Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "graphql") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        configure?.Invoke(request);
        var response = await host.Query.SendAsync(request, Ct);
        return (response, JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject());
    }

    private static Action<HttpRequestMessage> Bearer(string token) => r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

    [Fact]
    public async Task A_GET_carries_RESTs_caching_contract()
    {
        await using var host = await SampleContent.StartAsync();
        var (response, body) = await GetAsync(host, Listing);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/graphql-response+json", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(["Layering for autumn hikes", "A long day on the ridge"], body["data"]!["articles"]!["nodes"]!.AsArray().Select(n => (string?)n!["heading"]));
        Assert.True(response.Headers.CacheControl!.Public);
        Assert.Equal(TimeSpan.FromSeconds(60), response.Headers.CacheControl.SharedMaxAge);
        Assert.Contains("Authorization", response.Headers.Vary);
        Assert.NotNull(response.Headers.ETag);
        Assert.True(response.Headers.Contains("Aronia-Schema"));
        var tags = string.Join(",", response.Headers.GetValues("Cache-Tag")).Split(',');
        Assert.Equal(body["extensions"]!["cacheTags"]!.AsArray().Select(t => (string?)t), tags);
        Assert.Contains("l:main:article:en", tags);

        // The same document again with its ETag: 304, as REST.
        var (again, _) = await GetAsync(host, Listing, r => r.Headers.TryAddWithoutValidation("If-None-Match", response.Headers.ETag!.Tag));
        Assert.Equal(HttpStatusCode.NotModified, again.StatusCode);

        // A POST runs the same, but shared caches don't store it.
        var (posted, postedBody) = await PostAsync(host, new JsonObject { ["query"] = Listing });
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        Assert.True(JsonNode.DeepEquals(body["data"], postedBody["data"]));
        Assert.False(posted.Headers.CacheControl!.Public);
    }

    [Fact]
    public async Task An_asset_stubs_duration_and_upload_time_are_read_over_GraphQL()
    {
        await using var host = await SampleContent.StartAsync();
        byte[] mp4 = [0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 0, 0];
        var uploaded = (await MediaTests.UploadAsync(host, mp4, "Tour.mp4", "application/octet-stream")).Expect(HttpStatusCode.Created).Json["blob"]!;
        var sha = (string)uploaded["sha256"]!;
        var uploadedAt = (string)uploaded["createdAt"]!;
        await Database.ExecuteAsync(host, "UPDATE aronia.blobs SET duration = $1 WHERE sha256 = $2", 42.5, sha);
        var video = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "video",
            ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["title"] = "Tour" },
        });
        var article = SampleContent.Id("autumn-layering");
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["video"] = video } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);

        var (response, body) = await GetAsync(host, $$"""{ entry(id: "{{article}}") { ... on Article { video { url mediaType duration createdAt } } } }""");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(body["errors"]);
        var stub = body["data"]!["entry"]!["video"]!;
        Assert.Equal(("video/mp4", 42.5, uploadedAt), ((string?)stub["mediaType"], (double?)stub["duration"], (string?)stub["createdAt"]));
        Assert.NotNull(stub["url"]);
    }

    [Fact]
    public async Task Errors_follow_GraphQL_over_HTTP()
    {
        await using var host = await SampleContent.StartAsync();
        // A document that runs nothing: 400 with application/graphql-response+json, errors only.
        var (invalid, invalidBody) = await GetAsync(host, "{ articles { nodes { nope } } }");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Null(invalidBody["data"]);
        Assert.Equal("badDocument", (string?)invalidBody["errors"]![0]!["extensions"]!["reason"]);
        Assert.True(invalid.Headers.CacheControl!.NoStore);
        // The same with only application/json accepted: 200.
        var (legacy, legacyBody) = await GetAsync(host, "{ articles { nodes { nope } } }", r => r.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json")));
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        Assert.Equal("application/json", legacy.Content.Headers.ContentType!.MediaType);
        Assert.Null(legacyBody["data"]);
        // Variables that don't coerce: 400, with the variable definition's location.
        var (badVariables, badVariablesBody) = await GetAsync(host, "query Q($n: Int!) { articles(first: $n) { nodes { heading } } }", variables: "{\"n\":\"many\"}");
        Assert.Equal(HttpStatusCode.BadRequest, badVariables.StatusCode);
        Assert.Equal("badVariables", (string?)badVariablesBody["errors"]![0]!["extensions"]!["reason"]);
        Assert.Equal(9, (int)badVariablesBody["errors"]![0]!["locations"]![0]!["column"]!);
        // A root field's problem is a field error: 200 with data and the error at its path.
        var (miss, missBody) = await GetAsync(host, "{ page: resolve(path: \"/nothing\") { __typename } articles(first: 1) { nodes { heading } } }");
        Assert.Equal(HttpStatusCode.OK, miss.StatusCode);
        Assert.Null(missBody["data"]!["page"]);
        Assert.NotNull(missBody["data"]!["articles"]);
        Assert.Equal("route", (string?)missBody["errors"]![0]!["extensions"]!["reason"]);
        // A token that isn't valid is refused as REST refuses it.
        var (unauthorized, unauthorizedBody) = await GetAsync(host, Listing, Bearer("arr_nope"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.Equal("invalidToken", (string?)unauthorizedBody["errors"]![0]!["extensions"]!["reason"]);
    }

    [Fact]
    public async Task Read_tokens_and_visibility_work_as_in_REST()
    {
        await using var host = await SampleContent.StartAsync();
        var hidden = SampleContent.Id("ridge-run");
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = $1::uuid", hidden.ToString());
        var members = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Members", ["site"] = "main", ["groups"] = new JsonArray("members") }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;

        var (anonymous, anonymousBody) = await GetAsync(host, Listing);
        Assert.DoesNotContain("A long day on the ridge", anonymousBody["data"]!["articles"]!["nodes"]!.AsArray().Select(n => (string?)n!["heading"]));
        var restAnonymous = (await host.Query.GetJson("entries?site=main&type=article&sort=-publishedOn&limit=2&select=heading")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(restAnonymous["items"]!.AsArray().Select(i => (string?)i!["fields"]!["heading"]), anonymousBody["data"]!["articles"]!["nodes"]!.AsArray().Select(n => (string?)n!["heading"]));
        Assert.True(anonymous.Headers.CacheControl!.Public);

        var (member, memberBody) = await GetAsync(host, Listing, Bearer(members));
        Assert.Contains("A long day on the ridge", memberBody["data"]!["articles"]!["nodes"]!.AsArray().Select(n => (string?)n!["heading"]));
        Assert.True(member.Headers.CacheControl!.Private);
        Assert.False(member.Headers.CacheControl.Public);
    }

    [Fact]
    public async Task A_preview_token_reads_its_stack_and_turns_caching_off()
    {
        await using var host = await SampleContent.StartAsync();
        var article = SampleContent.Id("autumn-layering");
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Rename" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["changeset"] = changeset, ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Layering, revised" } }))
            .Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", false, changeset);
        var query = $"{{ entry(id: \"{article}\") {{ ... on Article {{ heading }} }} }}";

        var (published, publishedBody) = await GetAsync(host, query);
        Assert.Equal("Layering for autumn hikes", (string?)publishedBody["data"]!["entry"]!["heading"]);
        var (preview, previewBody) = await GetAsync(host, query, Bearer(token));
        Assert.Equal("Layering, revised", (string?)previewBody["data"]!["entry"]!["heading"]);
        Assert.True(preview.Headers.CacheControl!.Private);
        Assert.True(preview.Headers.CacheControl.NoStore);
        Assert.True(published.Headers.CacheControl!.Public);
    }

    [Fact]
    public async Task Outside_development_ad_hoc_documents_need_a_read_token_on_a_site_that_enables_them_and_introspection_is_off()
    {
        await using var host = await AroniaTestHost.StartAsync<ExampleModel>(cms => cms.AddSite<MainSite>(), configuration: new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "test",
            ["Aronia:Authoring:DevelopmentToken"] = null,
            ["Aronia:GraphQL:Sites:main:AdHoc"] = "true",
            ["Aronia:Access:Grants:ops@example.com:Roles:0"] = "admin",
        });
        var (anonymous, anonymousBody) = await GetAsync(host, Listing);
        Assert.Equal(HttpStatusCode.Forbidden, anonymous.StatusCode);
        Assert.Equal("adHocDocumentsOff", (string?)anonymousBody["errors"]![0]!["extensions"]!["reason"]);

        // Made by a user of this environment (nothing the local developer made works outside development).
        var access = host.Services.GetRequiredService<Operations.Access.AccessOptions>();
        var read = (await host.Executor.ExecuteAsync(new Operations.Tokens.CreateToken { Kind = "read", Name = "Server", Site = "main" },
            new Operations.ExecutionOptions(Operations.Actor.ForUser("ops@example.com", access, ["admin"])), TestContext.Current.CancellationToken)).Secret!;
        var (allowed, allowedBody) = await GetAsync(host, Listing, Bearer(read));
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Empty(allowedBody["data"]!["articles"]!["nodes"]!.AsArray());

        var (introspection, introspectionBody) = await GetAsync(host, "{ __schema { types { name } } }", Bearer(read));
        Assert.Equal(HttpStatusCode.BadRequest, introspection.StatusCode);
        Assert.Equal("introspectionOff", (string?)introspectionBody["errors"]![0]!["extensions"]!["reason"]);
        Assert.Contains("aronia.graphql", (string?)introspectionBody["errors"]![0]!["extensions"]!["hint"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Development_can_turn_ad_hoc_documents_and_introspection_off()
    {
        await using var host = await AroniaTestHost.StartAsync<ExampleModel>(cms => cms.AddSite<MainSite>(), configuration: new Dictionary<string, string?>
        {
            ["Aronia:GraphQL:AdHoc"] = "false",
        });
        var (_, off) = await GetAsync(host, Listing);
        Assert.Equal("adHocDocumentsOff", (string?)off["errors"]![0]!["extensions"]!["reason"]);
        await using var other = await AroniaTestHost.StartAsync<ExampleModel>(cms => cms.AddSite<MainSite>(), configuration: new Dictionary<string, string?>
        {
            ["Aronia:GraphQL:Introspection"] = "false",
        });
        var (_, closed) = await GetAsync(other, "{ __schema { types { name } } }");
        Assert.Equal("introspectionOff", (string?)closed["errors"]![0]!["extensions"]!["reason"]);
        // And nothing turns them on elsewhere.
        await using var outside = await AroniaTestHost.StartAsync<ExampleModel>(cms => cms.AddSite<MainSite>(), configuration: new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "test",
            ["Aronia:Authoring:DevelopmentToken"] = null,
            ["Aronia:GraphQL:AdHoc"] = "true",
            ["Aronia:GraphQL:Introspection"] = "true",
        });
        var (_, still) = await GetAsync(outside, Listing);
        Assert.Equal("adHocDocumentsOff", (string?)still["errors"]![0]!["extensions"]!["reason"]);
    }

    [Fact]
    public async Task Introspection_is_answered_from_the_generated_schema_in_development()
    {
        await using var host = await SampleContent.StartAsync();
        const string introspection = """
            query IntrospectionQuery {
              __schema {
                queryType { name }
                mutationType { name }
                types { ...FullType }
                directives { name locations args { ...InputValue } }
              }
            }
            fragment FullType on __Type {
              kind name description
              fields(includeDeprecated: true) { name args { ...InputValue } type { ...TypeRef } isDeprecated deprecationReason }
              inputFields { ...InputValue }
              interfaces { ...TypeRef }
              enumValues(includeDeprecated: true) { name isDeprecated deprecationReason }
              possibleTypes { ...TypeRef }
            }
            fragment InputValue on __InputValue { name description type { ...TypeRef } defaultValue }
            fragment TypeRef on __Type { kind name ofType { kind name ofType { kind name ofType { kind name ofType { kind name } } } } }
            """;
        var (response, body) = await PostAsync(host, new JsonObject { ["query"] = introspection });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(body["errors"] is null, body.ToJsonString());
        var schema = body["data"]!["__schema"]!;
        Assert.Equal("Query", (string?)schema["queryType"]!["name"]);
        Assert.Null(schema["mutationType"]);
        var types = schema["types"]!.AsArray();
        var article = types.Single(t => (string?)t!["name"] == "Article")!;
        Assert.Equal("OBJECT", (string?)article["kind"]);
        Assert.Contains("Entry", article["interfaces"]!.AsArray().Select(i => (string?)i!["name"]));
        var tags = article["fields"]!.AsArray().Single(f => (string?)f!["name"] == "tags")!["type"]!;
        Assert.Equal("NON_NULL", (string?)tags["kind"]);
        Assert.Equal("LIST", (string?)tags["ofType"]!["kind"]);
        Assert.Equal("Tag", (string?)tags["ofType"]!["ofType"]!["ofType"]!["name"]);
        var section = types.Single(t => (string?)t!["name"] == "Section")!;
        Assert.Equal(["Hero", "Quote"], section["possibleTypes"]!.AsArray().Select(t => (string?)t!["name"]));
        Assert.Contains(types, t => (string?)t!["name"] == "String" && (string?)t["kind"] == "SCALAR");
        Assert.Contains(schema["directives"]!.AsArray(), d => (string?)d!["name"] == "skip");

        var (one, oneBody) = await GetAsync(host, "{ __type(name: \"ArticleSort\") { kind enumValues { name } } }");
        Assert.Equal(HttpStatusCode.OK, one.StatusCode);
        Assert.Contains("publishedOn_DESC", oneBody["data"]!["__type"]!["enumValues"]!.AsArray().Select(v => (string?)v!["name"]));
        Assert.False(one.Headers.CacheControl!.Public);
    }
}
