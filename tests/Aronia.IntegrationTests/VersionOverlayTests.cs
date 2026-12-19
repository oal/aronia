using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Version overlays (M24-B, ADR 0037, docs/spec/06-api.md#comparing-a-changeset-m24): a preview token with <c>versions</c> reads a
/// published changeset's entries at the versions of one side over what is published now. While nothing else publishes, its
/// after side reads as published, and its before side as a read taken just before the changeset published (the spike's 15
/// reads: resolve, entries, listings, references one and two steps out, the tree, routes and full-text search).
/// </summary>
public sealed class VersionOverlayTests
{
    internal static async Task<string> TokenAsync(AroniaTestHost host, string changeset, string side, string site = "docs")
    {
        var body = new JsonObject { ["site"] = site, ["versions"] = new JsonObject { ["changeset"] = changeset, ["side"] = side } };
        return (string)(await host.Authoring.PostJson("preview-tokens", body)).Expect(HttpStatusCode.Created).Json["secret"]!;
    }

    private static string[] Reads(string x, string y, string z, string author) =>
    [
        "sites/docs/resolve?path=/en/x&select=heading,author{name}",
        "sites/docs/resolve?path=/en/y",
        "sites/docs/resolve?path=/en/z",
        $"entries/{x}?site=docs&select=heading,author{{name}}",
        $"entries/{y}?site=docs",
        $"entries/{z}?site=docs",
        $"entries/{author}?site=docs",
        "entries?site=docs&type=article&select=heading,author{name}",
        "entries?site=docs&type=article&where[author.name][eq]=Kari&select=heading",
        "entries?site=docs&type=author",
        "sites/docs/tree?depth=2&select=heading",
        "sites/docs/routes",
        $"entries/{x}?site=docs&select=heading,related{{heading,author{{name}}}}",
        "search?site=docs&q=edited&select=heading",
        "search?site=docs&q=heading&select=heading",
    ];

    internal static async Task<List<(HttpStatusCode Status, JsonNode? Body)>> SnapshotAsync(AroniaTestHost host, string[] reads, string? token)
    {
        await host.Services.GetRequiredService<Aronia.Search.SearchIndexer>().RunAsync(TestContext.Current.CancellationToken);
        var result = new List<(HttpStatusCode, JsonNode?)>();
        foreach (var read in reads)
        {
            var reply = await host.Query.GetJson(read, token is null ? null : PreviewTests.With(token));
            var json = reply.Json?.DeepClone();
            if (json is JsonObject o)
            {
                o.Remove("meta");
                o.Remove("traceId");
                if (reply.Status != HttpStatusCode.OK)
                {
                    // A page the changeset created answers 404 on its before side for a reason of its own (its route exists today).
                    o.Remove("reason");
                    o.Remove("detail");
                    o.Remove("title");
                }
            }
            result.Add((reply.Status, json));
        }
        return result;
    }

    internal static void Same(List<string> differences) => Assert.True(differences.Count == 0, string.Join("\n", differences));

    internal static List<string> Differences(string[] reads, List<(HttpStatusCode Status, JsonNode? Body)> expected, List<(HttpStatusCode Status, JsonNode? Body)> actual)
    {
        var differences = new List<string>();
        for (var i = 0; i < reads.Length; i++)
        {
            var found = new List<string>();
            if (expected[i].Status != actual[i].Status)
            {
                found.Add($"status {expected[i].Status} != {actual[i].Status}");
            }
            Walk("", expected[i].Body, actual[i].Body, found);
            if (found.Count > 0)
            {
                differences.Add($"{reads[i]}: {string.Join("; ", found.Take(6))}");
            }
        }
        return differences;
    }

    private static void Walk(string at, JsonNode? e, JsonNode? a, List<string> found)
    {
        if (e is JsonObject eo && a is JsonObject ao)
        {
            foreach (var key in eo.Select(p => p.Key).Union(ao.Select(p => p.Key)))
            {
                Walk(at + "/" + key, eo[key], ao[key], found);
            }
        }
        else if (e is JsonArray ea && a is JsonArray aa && ea.Count == aa.Count)
        {
            for (var i = 0; i < ea.Count; i++)
            {
                Walk(at + "/" + i, ea[i], aa[i], found);
            }
        }
        else if (!JsonNode.DeepEquals(e, a))
        {
            var es = e?.ToJsonString() ?? "null";
            var @as = a?.ToJsonString() ?? "null";
            found.Add($"{at}: {es[..Math.Min(es.Length, 160)]} -> {@as[..Math.Min(@as.Length, 160)]}");
        }
    }

    /// <summary>
    /// A changeset that edits a page (x) and the author its byline names, creates a page (z) and takes one down (y), with a
    /// reference two steps out (x → y → y's author), published over a site of four pages.
    /// </summary>
    internal static async Task<(string Changeset, string X, string Y, string Z, string Author, string[] Reads, List<(HttpStatusCode, JsonNode?)> Before,
        List<(HttpStatusCode, JsonNode?)> After)> PublishedChangesetAsync(AroniaTestHost host)
    {
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var other = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        var y = await Entries.CreateAndPublishAsync(host, Entries.Article("y", "Y heading", other, parent: root));
        var x = await Entries.CreateAndPublishAsync(host, Entries.Article("x", "X heading", author, parent: root, extra: new JsonObject { ["related"] = y }));
        host.Clock.Advance(TimeSpan.FromMinutes(5));

        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, x, cs, new JsonObject { ["heading"] = "X heading, edited" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, cs, new JsonObject { ["name"] = "Kari Nordmann" })).Expect(HttpStatusCode.OK);
        var create = Entries.Article("z", "Z new", author, parent: root);
        create["changeset"] = cs;
        var z = await Entries.CreateAsync(host, create);
        (await host.Authoring.PostJson($"entries/{y}/unpublish", new JsonObject { ["changeset"] = cs })).Expect(HttpStatusCode.OK);

        var reads = Reads(x, y, z, author);
        var before = await SnapshotAsync(host, reads, null);
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        var after = await SnapshotAsync(host, reads, null);
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        return (cs, x, y, z, author, reads, before, after);
    }

    [Fact]
    public async Task Before_reads_as_the_site_did_before_the_publish_and_after_as_it_does_now()
    {
        await using var host = await Hosts.StartAsync();
        var (cs, _, _, _, _, reads, before, after) = await PublishedChangesetAsync(host);

        var afterToken = await TokenAsync(host, cs, "after");
        Same(Differences(reads, after, await SnapshotAsync(host, reads, afterToken)));
        var beforeToken = await TokenAsync(host, cs, "before");
        Same(Differences(reads, before, await SnapshotAsync(host, reads, beforeToken)));
    }
}
