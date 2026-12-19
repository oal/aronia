using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.IntegrationTests.GraphQL;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Published-only preview tokens (M24-A1, docs/spec/06-api.md#comparing-a-changeset-m24): <c>published: true</c> reads what
/// is published now as a preview does (<c>private, no-store</c>, stega marks when asked, every visibility), through the
/// published source itself: the before side of an open changeset compared on its pages.
/// </summary>
public sealed class PublishedPreviewTests
{
    private const string ArticlePath = "/journal/2027/layering-for-autumn-hikes";
    private static readonly Guid Article = SampleContent.Id("autumn-layering");

    private static async Task<string> PublishedTokenAsync(AroniaTestHost host, string site = "main")
    {
        var created = (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = site, ["published"] = true })).Expect(HttpStatusCode.Created);
        return (string)created.Json["secret"]!;
    }

    private static Action<HttpRequestMessage> Marked(string token) => r =>
    {
        PreviewTests.With(token)(r);
        r.Headers.Add("Aronia-Stega", "1");
    };

    private static JsonNode? Clean(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Clean(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Clean)]),
        JsonValue v when v.TryGetValue<string>(out var s) => Stega.Clean(s),
        _ => node?.DeepClone(),
    };

    private static void Same(JsonNode? expected, JsonNode? actual, string what) =>
        Assert.True(JsonNode.DeepEquals(expected, actual), $"{what}: {string.Join("; ", Differences("", expected, actual).Take(5))}");

    private static IEnumerable<string> Differences(string at, JsonNode? a, JsonNode? b)
    {
        if (a is JsonObject x && b is JsonObject y)
        {
            return x.Select(p => p.Key).Union(y.Select(p => p.Key)).SelectMany(k => x.ContainsKey(k) != y.ContainsKey(k)
                ? [$"{at}.{k}: {(x.ContainsKey(k) ? "only expected" : "only actual")}"]
                : Differences($"{at}.{k}", x[k], y[k]));
        }
        if (a is JsonArray l && b is JsonArray r && l.Count == r.Count)
        {
            return l.Select((v, i) => (v, i)).SelectMany(p => Differences($"{at}[{p.i}]", p.v, r[p.i]));
        }
        return JsonNode.DeepEquals(a, b) ? [] : [$"{at}: {a?.ToJsonString()} != {b?.ToJsonString()}"];
    }

    [Fact]
    public async Task A_published_only_token_reads_exactly_what_is_published_while_drafts_and_changesets_differ()
    {
        await using var host = await SampleContent.StartAsync();
        // Drafts that a stack would show: the shared draft and a changeset both change the article, and the changeset
        // drafts a new page under the journal.
        (await Cs.PatchAsync(host, Article.ToString(), null, new JsonObject { ["heading"] = "Shared draft heading" })).Expect(HttpStatusCode.OK);
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, Article.ToString(), cs, new JsonObject { ["summary"] = "From the changeset" })).Expect(HttpStatusCode.OK);
        var stack = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, cs);
        var token = await PublishedTokenAsync(host);

        // The stack shows the drafts; the published-only token doesn't.
        Assert.Equal("Shared draft heading", (string?)(await host.Query.GetJson($"sites/main/resolve?path={ArticlePath}", PreviewTests.With(stack))).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["heading"]);

        // Every read answers as a stack of an empty changeset does (the same reader, admitted to every visibility, over what
        // is published: the slower way the spike measured), and as an anonymous one does where nothing is restricted; as a
        // preview, never stored.
        var empty = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, await Cs.CreateAsync(host, "Nothing yet"));
        string[] reads =
        [
            $"sites/main/resolve?path={ArticlePath}",
            $"entries/{Article}?site=main&select=heading,summary,author{{name,bio}},tags",
            "entries?site=main&type=article&sort=-publishedOn&select=heading,author",
            "sites/main/tree",
            "sites/main/routes",
        ];
        foreach (var read in reads)
        {
            var anonymous = (await host.Query.GetJson(read, PreviewTests.With(empty))).Expect(HttpStatusCode.OK);
            var preview = (await host.Query.GetJson(read, PreviewTests.With(token))).Expect(HttpStatusCode.OK);
            Assert.True(preview.Response.Headers.CacheControl!.Private, read);
            Assert.True(preview.Response.Headers.CacheControl.NoStore, read);
            // Lists are compared by their items: a cursor is bound to who reads.
            var (expected, actual) = anonymous.Json["items"] is JsonArray ? (anonymous.Json["items"], preview.Json["items"]) : (anonymous.Json, preview.Json);
            Same(expected, actual, read);
        }
        Assert.Equal("published", (string?)(await host.Query.GetJson($"sites/main/resolve?path={ArticlePath}", PreviewTests.With(token))).Json["entry"]!["sys"]!["status"]);
    }

    [Fact]
    public async Task A_published_only_read_carries_stega_marks_when_asked_and_cleans_to_the_plain_one()
    {
        await using var host = await SampleContent.StartAsync();
        var token = await PublishedTokenAsync(host);
        var path = $"sites/main/resolve?path={ArticlePath}";
        var marked = (await host.Query.GetJson(path, Marked(token))).Expect(HttpStatusCode.OK);
        Assert.Equal("on", marked.Header("Aronia-Stega"));
        Assert.Equal($"{Article}:en:heading", Stega.Decode((string)marked.Json["entry"]!["fields"]!["heading"]!));
        var plain = (await host.Query.GetJson(path, PreviewTests.With(token))).Expect(HttpStatusCode.OK);
        Assert.Null(plain.Header("Aronia-Stega"));
        Same(plain.Json, Clean(marked.Json), "cleaned");
        // A read without a preview token never carries marks, whatever it asks.
        var anonymous = (await host.Query.GetJson(path, r => r.Headers.Add("Aronia-Stega", "1"))).Expect(HttpStatusCode.OK);
        Assert.Null(anonymous.Header("Aronia-Stega"));
    }

    [Fact]
    public async Task The_handshake_says_published_and_the_token_refuses_a_stack_beside_it()
    {
        await using var host = await Hosts.StartAsync();
        var token = await PublishedTokenAsync(host);
        var session = (await host.Query.GetJson("preview", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)session["published"]!);
        Assert.False((bool)session["shared"]!);
        Assert.Empty(session["changesets"]!.AsArray());
        var stack = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        Assert.False((bool)(await host.Query.GetJson("preview", PreviewTests.With(stack))).Expect(HttpStatusCode.OK).Json["published"]!);

        var cs = await Cs.CreateAsync(host);
        foreach (var body in new[]
        {
            new JsonObject { ["site"] = "main", ["published"] = true, ["shared"] = true },
            new JsonObject { ["site"] = "main", ["published"] = true, ["changesets"] = new JsonArray(cs) },
        })
        {
            var refused = (await host.Authoring.PostJson("preview-tokens", body)).Expect(HttpStatusCode.BadRequest);
            Assert.Equal("usage", (string?)refused.Json["code"]);
            Assert.Equal("badInput", (string?)refused.Json["reason"]);
        }
        // published: false is a stack as before, and needs one.
        (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["published"] = false })).Expect(HttpStatusCode.BadRequest);
        // It has no feed, as no preview has.
        (await host.Query.GetJson("feed?site=main", PreviewTests.With(token))).Expect(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_published_only_read_sees_members_only_content_as_any_preview_does()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "members");
        // Narrowing a live page in the shared draft applies at once.
        (await host.Authoring.PostJson($"entries/{pages[0]}/visibility", new JsonObject { ["visibility"] = new JsonArray("signedIn") })).Expect(HttpStatusCode.OK);
        var token = await PublishedTokenAsync(host);
        Assert.NotEqual(HttpStatusCode.OK, (await host.Query.GetJson("sites/main/resolve?path=/members")).Response.StatusCode);
        (await host.Query.GetJson("sites/main/resolve?path=/members", PreviewTests.With(token))).Expect(HttpStatusCode.OK);
    }
}
