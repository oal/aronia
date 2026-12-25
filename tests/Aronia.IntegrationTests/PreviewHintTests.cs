using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.GraphQL;
using Aronia.Identity;
using Aronia.IntegrationTests.GraphQL;
using Aronia.Plans;
using Aronia.Reading;
using Aronia.Testing;
using Example.Model;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// Field hints in preview reads (docs/spec/06-api.md#field-hints): <c>sys.hints</c> carries the names and placeholders of
/// the empty selected fields, in the preview token's language, only on a preview read that asks with
/// <c>Aronia-Hints: 1</c>. Published reads, read and visitor tokens, previews that don't ask and GraphQL never carry them.
/// </summary>
public sealed class PreviewHintTests
{
    private static readonly Guid Ridge = SampleContent.Id("ridge-run");
    private const string Kari = "kari@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Action<HttpRequestMessage> Marked(string? token)
    {
        return r =>
        {
            if (token is not null)
            {
                PreviewTests.With(token)(r);
            }
            r.Headers.Add("Aronia-Hints", "1");
        };
    }

    private static async Task<string> TokenAsync(AroniaTestHost host, string? language = null, bool published = false)
    {
        var body = new JsonObject { ["site"] = "main" };
        if (published)
        {
            body["published"] = true;
        }
        else
        {
            body["shared"] = true;
        }
        if (language is not null)
        {
            body["language"] = language;
        }
        return (string)(await host.Authoring.PostJson("preview-tokens", body)).Expect(HttpStatusCode.Created).Json["secret"]!;
    }

    private static JsonObject Hints(JsonNode entry) =>
        entry["sys"]?["hints"]?.AsObject() ?? throw new Xunit.Sdk.XunitException($"No sys.hints on {entry.ToJsonString()}");

    private static void Hint(JsonObject hints, Guid entry, string path, string label, string placeholder, string kind)
    {
        var key = $"{entry}:{path}";
        var hint = hints[key]?.AsObject() ?? throw new Xunit.Sdk.XunitException($"No hint for {key}: {hints.ToJsonString()}");
        Assert.Equal((label, placeholder, kind), ((string?)hint["label"], (string?)hint["placeholder"], (string?)hint["kind"]));
    }

    [Fact]
    public async Task A_preview_read_that_asks_gets_the_hints_of_its_empty_fields_over_rest_batch_and_typed_reads()
    {
        await using var host = await SampleContent.StartAsync();
        var token = await TokenAsync(host);
        var path = $"entries/{Ridge}?site=main&locale=en";

        var reply = (await host.Query.GetJson(path, Marked(token))).Expect(HttpStatusCode.OK);
        Assert.Equal("on", reply.Header("Aronia-Hints"));
        Assert.Contains("Aronia-Hints", reply.Header("Vary")!, StringComparison.Ordinal);
        var fields = reply.Json["fields"]!;
        var hints = Hints(reply.Json);
        Assert.False(hints.ContainsKey($"{Ridge}:heading"));
        Hint(hints, Ridge, "summary", "Summary", "Say what it's about in a sentence or two", "text");
        Hint(hints, Ridge, "body", "Text", "Start writing, or type / for headings, lists and quotes", "richText");

        // A selection carries hints for the selected empty fields only.
        var selected = (await host.Query.GetJson($"{path}&select=summary", Marked(token))).Expect(HttpStatusCode.OK).Json;
        Hint(Hints(selected), Ridge, "summary", "Summary", "Say what it's about in a sentence or two", "text");
        Assert.Single(Hints(selected));

        // The same map in a batch's sub-queries (sayings from the source's own request header), and the response says so.
        var batch = new JsonObject
        {
            ["page"] = new JsonObject { ["resolve"] = new JsonObject { ["site"] = "main", ["path"] = "/journal/2027/a-long-day-on-the-ridge" } },
            ["list"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "article", ["select"] = "summary,body" } },
        };
        var batched = (await host.Query.PostJson("batch", batch, Marked(token))).Expect(HttpStatusCode.OK);
        Assert.Equal("on", batched.Header("Aronia-Hints"));
        Hint(Hints(batched.Json["page"]!["entry"]!), Ridge, "summary", "Summary", "Say what it's about in a sentence or two", "text");
        Assert.All(batched.Json["list"]!["items"]!.AsArray(), item =>
        {
            if ((string?)item!["id"] == Ridge.ToString())
            {
                Hint(Hints(item), Ridge, "summary", "Summary", "Say what it's about in a sentence or two", "text");
            }
        });

        // GraphQL leaves sys.hints out (no SDL change): the header is ignored there.
        var graphql = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = $$"""{ entry(id: "{{Ridge}}", site: "main", locale: "en") { ... on Article { heading summary sys { title } } } }""",
        }, Marked(token))).Expect(HttpStatusCode.OK);
        Assert.Null(graphql.Header("Aronia-Hints"));
        Assert.False(graphql.Json["data"]!["entry"]!["sys"]!.AsObject().ContainsKey("hints"));

        // Typed reads in process get the same map when the request asks.
        var readers = host.Services.GetRequiredService<SiteReaders>();
        var site = await readers.OpenAsync(new ReadRequest { Site = "main", Locale = "en", PreviewToken = token, Hints = true }, cancellationToken: Ct);
        var entry = await site.EntryAsync<Article>(Ridge, cancellationToken: Ct);
        Hint(Hints(entry!.Document), Ridge, "summary", "Summary", "Say what it's about in a sentence or two", "text");
        var plainSite = await readers.OpenAsync(new ReadRequest { Site = "main", Locale = "en", PreviewToken = token }, cancellationToken: Ct);
        var plainEntry = await plainSite.EntryAsync<Article>(Ridge, cancellationToken: Ct);
        Assert.Null(plainEntry!.Document["sys"]?["hints"]);
    }

    [Fact]
    public async Task GraphQL_never_carries_field_hints_even_when_its_request_asks()
    {
        await using var host = await SampleContent.StartAsync();
        var token = await TokenAsync(host);
        var scopes = new List<Aronia.Query.ReadScope>();
        host.Services.GetRequiredService<GraphQLExecutor>().ObserveReadScope = scopes.Add;
        var graphql = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = $$"""{ entry(id: "{{Ridge}}", site: "main", locale: "en") { ... on Article { heading summary sys { title } } } }""",
        }, Marked(token))).Expect(HttpStatusCode.OK);
        Assert.Null(graphql.Header("Aronia-Hints"));
        Assert.False(graphql.Json["data"]!["entry"]!["sys"]!.AsObject().ContainsKey("hints"));
        Assert.NotEmpty(scopes);
        Assert.All(scopes, scope => Assert.False(scope.Hints));

        // The same preview read through REST does ask for and get hints.
        var rest = (await host.Query.GetJson($"entries/{Ridge}?site=main&locale=en", Marked(token))).Expect(HttpStatusCode.OK);
        Assert.Equal("on", rest.Header("Aronia-Hints"));
        Assert.True(Hints(rest.Json).ContainsKey($"{Ridge}:summary"));
    }

    private static readonly Guid SeedNamespace = Guid.Parse("8a6d1f2c-3b4e-4a5d-9c7e-1f2b3c4d5e6f");

    private static async Task<AroniaTestHost> IdentityHostAsync()
    {
        var host = await AroniaTestHost.StartAsync<ExampleModel>(cms => cms.AddSite<MainSite>().AddIdentity(), configuration: new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
            ["Aronia:Identity:BuiltInUsers"] = "true",
        });
        var plan = JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "{{SeedNamespace}}", "changeset": { "title": "Seed" }, "publish": true,
              "steps": [
                { "create": "author", "key": "kari", "fields": { "name": "Kari" } },
                { "create": "landingPage", "key": "home", "site": "main", "locale": "en", "fields": { "slug": "home", "heading": "Home", "summary": "Summary" } },
                { "create": "newsPage", "key": "journal", "site": "main", "parent": { "$key": "home" }, "locale": "en", "fields": { "slug": "journal", "heading": "Journal" } },
                { "create": "siteSettings", "key": "settings", "site": "main", "fields": { "newsPage": { "$key": "journal" } } },
                { "create": "article", "key": "empty", "site": "main", "locale": "en", "fields": {
                  "slug": "empty", "heading": "A heading", "publishedOn": "2027-03-02", "kind": "story", "author": { "$key": "kari" }, "tags": [] } }
              ]
            }
            """)!;
        (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK);
        return host;
    }

    [Fact]
    public async Task Hints_speak_the_tokens_language_and_the_token_refuses_a_language_the_host_does_not_know()
    {
        await using var host = await IdentityHostAsync();
        var article = DeterministicId.Create(SeedNamespace, "empty");
        var path = $"entries/{article}?site=main&locale=en";
        var norwegian = await TokenAsync(host, "nb");
        var reply = (await host.Query.GetJson(path, Marked(norwegian))).Expect(HttpStatusCode.OK);
        Hint(Hints(reply.Json), article, "summary", "Sammendrag", "Si hva den handler om i en setning eller to", "text");
        Hint(Hints(reply.Json), article, "body", "Tekst", "Begynn å skrive, eller skriv / for overskrifter, lister og sitater", "richText");

        var english = await TokenAsync(host, "en");
        Hint(Hints((await host.Query.GetJson(path, Marked(english))).Expect(HttpStatusCode.OK).Json), article, "summary", "Summary", "Say what it's about in a sentence or two", "text");

        // The language defaults to the creator's stored preference, else the model's own.
        (await host.Authoring.PostConfirmed("users", new JsonObject { ["email"] = Kari, ["language"] = "nb", ["delivery"] = "link" })).Expect(HttpStatusCode.Created);
        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Kari, "Kari", ["content:read"], Ct));
        var chosen = (string)(await kari.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true })).Expect(HttpStatusCode.Created).Json["secret"]!;
        Hint(Hints((await host.Query.GetJson(path, Marked(chosen))).Expect(HttpStatusCode.OK).Json), article, "summary", "Sammendrag", "Si hva den handler om i en setning eller to", "text");
        var local = await TokenAsync(host);
        Hint(Hints((await host.Query.GetJson(path, Marked(local))).Expect(HttpStatusCode.OK).Json), article, "summary", "Summary", "Say what it's about in a sentence or two", "text");

        // An unknown language is a typed refusal like other inputs.
        var refused = (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true, ["language"] = "de" })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/language", (string?)Assert.Single(refused["errors"]!.AsArray())!["pointer"]);
    }

    [Fact]
    public async Task Without_the_header_or_outside_a_preview_the_answer_and_a_published_documents_etag_and_cache_tags_are_unchanged()
    {
        await using var host = await SampleContent.StartAsync();
        var path = $"entries/{Ridge}?site=main&locale=en";
        var preview = await TokenAsync(host);
        var plain = (await host.Query.GetJson(path, PreviewTests.With(preview))).Expect(HttpStatusCode.OK);
        Assert.Null(plain.Header("Aronia-Hints"));
        Assert.DoesNotContain("Aronia-Hints", plain.Header("Vary") ?? "", StringComparison.Ordinal);
        Assert.Null(plain.Json["sys"]?["hints"]);

        var asked = (await host.Query.GetJson(path, Marked(preview))).Expect(HttpStatusCode.OK);
        Assert.Equal(plain.Header("Cache-Tag"), asked.Header("Cache-Tag"));
        var withoutHints = JsonNode.Parse(asked.Json.ToJsonString())!.AsObject();
        withoutHints["sys"]!.AsObject().Remove("hints");
        Assert.True(JsonNode.DeepEquals(plain.Json, withoutHints), "Only sys.hints is added when asked.");

        // A header value other than 1 asks for nothing.
        var wrong = (await host.Query.GetJson(path, r => { PreviewTests.With(preview)(r); r.Headers.Add("Aronia-Hints", "yes"); })).Expect(HttpStatusCode.OK);
        Assert.Null(wrong.Header("Aronia-Hints"));
        Assert.Null(wrong.Json["sys"]?["hints"]);

        // Published reads are byte for byte the same with or without the header, ETag and cache tags included.
        var publishedPath = $"entries/{Ridge}?site=main&locale=en";
        var published = (await host.Query.GetJson(publishedPath)).Expect(HttpStatusCode.OK);
        var publishedAsking = (await host.Query.GetJson(publishedPath, r => r.Headers.Add("Aronia-Hints", "1"))).Expect(HttpStatusCode.OK);
        Assert.Null(publishedAsking.Header("Aronia-Hints"));
        Assert.DoesNotContain("Aronia-Hints", publishedAsking.Header("Vary") ?? "", StringComparison.Ordinal);
        Assert.Null(publishedAsking.Json["sys"]?["hints"]);
        Assert.Equal(published.Header("ETag"), publishedAsking.Header("ETag"));
        Assert.Equal(published.Header("Cache-Tag"), publishedAsking.Header("Cache-Tag"));
        Assert.True(JsonNode.DeepEquals(published.Json, publishedAsking.Json));

        // A read token and a visitor asking get none either.
        var read = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Front", ["site"] = "main" })).Expect(HttpStatusCode.Created).Json["secret"]!;
        var withRead = (await host.Query.GetJson(publishedPath, r => { PreviewTests.With(read)(r); r.Headers.Add("Aronia-Hints", "1"); })).Expect(HttpStatusCode.OK);
        Assert.Null(withRead.Header("Aronia-Hints"));
        Assert.Null(withRead.Json["sys"]?["hints"]);
        var visitor = (await host.Query.GetJson(publishedPath, Marked(null))).Expect(HttpStatusCode.OK);
        Assert.Null(visitor.Header("Aronia-Hints"));
        Assert.Null(visitor.Json["sys"]?["hints"]);
    }

    [Fact]
    public async Task A_published_only_preview_token_gets_hints_when_it_asks_as_any_preview_does()
    {
        await using var host = await SampleContent.StartAsync();
        var token = await TokenAsync(host, "en", published: true);
        var reply = (await host.Query.GetJson($"entries/{Ridge}?site=main&locale=en", Marked(token))).Expect(HttpStatusCode.OK);
        Assert.Equal("on", reply.Header("Aronia-Hints"));
        Hint(Hints(reply.Json), Ridge, "summary", "Summary", "Say what it's about in a sentence or two", "text");
    }
}
