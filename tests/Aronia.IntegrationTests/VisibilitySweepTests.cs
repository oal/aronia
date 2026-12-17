using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Media.NetVips;
using Aronia.Search;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The draft-visibility sweep (01's security bar: no draft is reachable without a preview token; 06's preview stacks):
/// content in every unpublished state (a shared draft over a published page, a draft-only page, two changesets, a page
/// published and taken down again, an asset never published and a published asset whose file changed in a draft), each
/// marked with a word of its own, then every read surface of the Query API (REST, batch over GET and POST, GraphQL ad hoc
/// and trusted, search with snippets, <c>/resolve?url=</c>, the change feed, asset URLs) read
/// anonymously, with a read token, and with preview tokens of two different stacks: a marker shows only to the stack it
/// belongs to, and an id of content never published never shows outside a stack that has it.
/// </summary>
public sealed partial class VisibilitySweepTests : IDisposable
{
    private readonly string _blobs = Directory.CreateTempSubdirectory("aronia-blobs-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_blobs, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Shared = "zebrashared";
    private const string DraftOnly = "zebradraftonly";
    private const string InA = "zebrachangeseta";
    private const string InB = "zebrachangesetb";
    private const string Retired = "zebraretired";
    private static readonly string[] Markers = [Shared, DraftOnly, InA, InB, Retired];

    /// <summary>A published article only signed-in readers may read (M20-A): never shown to anyone else, on any surface.</summary>
    private const string Members = "zebramembers";

    private static readonly Guid Ns = Guid.Parse("5b0c7e9a-3f1d-4c2b-8a6e-0d9f1e2c3b4a");

    private sealed record World(string Article, string Home, string DraftOnly, string CreatedInB, string Retired, string UnpublishedAsset,
        string PublishedAsset, string DraftSha, byte[] PublishedBytes, byte[] DraftBytes, string ChangesetA, string ChangesetB, string TrustedId, string MembersOnly,
        string MembersImage, byte[] MembersBytes);

    private async Task<AroniaTestHost> StartAsync() =>
        await AroniaTestHost.StartAsync<Example.Model.ExampleModel>(cms => cms.AddSite<Example.Model.MainSite>().UseFileSystemBlobs(_blobs).UseNetVips(),
            configuration: new Dictionary<string, string?> { ["Aronia:Sites:main:Origin"] = "https://www.example.com" });

    private static string Key(string key) => Aronia.Plans.DeterministicId.Create(Ns, key).ToString();

    private static async Task<World> BuildAsync(AroniaTestHost host)
    {
        var plan = JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "{{Ns}}", "changeset": { "title": "Seed" }, "publish": true,
              "steps": [
                { "create": "author", "key": "kari", "fields": { "name": "Kari Nordmann" } },
                { "create": "landingPage", "key": "home", "site": "main", "locale": "en", "fields": { "slug": "home", "heading": "Home", "summary": "The front page." } },
                { "create": "newsPage", "key": "news", "site": "main", "parent": { "$key": "home" }, "locale": "en", "fields": { "slug": "news", "heading": "News" } },
                { "create": "siteSettings", "key": "settings", "site": "main", "fields": { "newsPage": { "$key": "news" } } },
                { "create": "article", "key": "hello", "site": "main", "locale": "en", "fields": {
                    "slug": "hello-world", "heading": "Hello world", "summary": "A first article.", "publishedOn": "2027-03-02", "author": { "$key": "kari" } } },
                { "create": "article", "key": "retired", "site": "main", "locale": "en", "fields": {
                    "slug": "retired", "heading": "Retired {{Retired}}", "summary": "Gone {{Retired}}", "publishedOn": "2027-03-01" } }
              ]
            }
            """)!;
        (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK);
        var article = Key("hello");
        var home = Key("home");
        var retired = Key("retired");
        (await host.Authoring.PostJson($"entries/{retired}/unpublish")).Expect(HttpStatusCode.OK);

        // A published image for signed-in readers only (M20-C: its file is served on signed URLs alone), the hero of a
        // published article for signed-in readers only (narrowing needs no confirm token).
        var membersBytes = MediaTests.Jpeg(72, 54);
        var membersSha = (string)(await MediaTests.UploadAsync(host, membersBytes, "members.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        var membersImage = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "image", ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = membersSha }, ["alt"] = "Members" },
        });
        (await host.Authoring.PostJson($"entries/{membersImage}/visibility", new JsonObject { ["visibility"] = new JsonArray("signedIn") })).Expect(HttpStatusCode.OK);
        var membersOnly = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "article", ["site"] = "main", ["locale"] = "en",
            ["fields"] = new JsonObject
            {
                ["slug"] = "members-only", ["heading"] = $"For {Members}", ["summary"] = $"Signed in {Members}", ["publishedOn"] = "2027-03-05", ["hero"] = membersImage,
            },
        });
        (await host.Authoring.PostJson($"entries/{membersOnly}/visibility", new JsonObject { ["visibility"] = new JsonArray("signedIn") })).Expect(HttpStatusCode.OK);

        // The shared draft: a published article edited, and a page that was never published.
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = $"Hello {Shared} world", ["summary"] = $"Edited {Shared}" } }))
            .Expect(HttpStatusCode.OK);
        var draftOnly = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "article", ["site"] = "main",
            ["fields"] = new JsonObject { ["slug"] = "draft-only", ["heading"] = $"Draft {DraftOnly}", ["summary"] = $"Not yet {DraftOnly}", ["publishedOn"] = "2027-03-03" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;

        // Two changesets: one edits the front page, the other adds an article.
        var a = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "A" })).Expect(HttpStatusCode.Created).Json["id"]!;
        var b = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "B" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PatchJson($"entries/{home}", new JsonObject { ["changeset"] = a, ["set"] = new JsonObject { ["heading"] = $"Home {InA}", ["summary"] = $"Front {InA}" } }))
            .Expect(HttpStatusCode.OK);
        var createdInB = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "article", ["site"] = "main", ["changeset"] = b,
            ["fields"] = new JsonObject { ["slug"] = "in-b", ["heading"] = $"Planned {InB}", ["summary"] = $"Later {InB}", ["publishedOn"] = "2027-03-04" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;

        // Assets: one never published; one published whose file a draft replaced.
        var unpublishedBytes = MediaTests.Jpeg(64, 48);
        var unpublishedSha = (string)(await MediaTests.UploadAsync(host, unpublishedBytes, "secret.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        var unpublishedAsset = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "image", ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = unpublishedSha }, ["alt"] = "Unpublished" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var publishedBytes = MediaTests.Jpeg(80, 60);
        var publishedSha = (string)(await MediaTests.UploadAsync(host, publishedBytes, "public.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        var publishedAsset = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "image", ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = publishedSha }, ["alt"] = "Public" },
        });
        var draftBytes = MediaTests.Jpeg(96, 72);
        var draftSha = (string)(await MediaTests.UploadAsync(host, draftBytes, "replacement.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        (await host.Authoring.PatchJson($"entries/{publishedAsset}", new JsonObject { ["set"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = draftSha } } }))
            .Expect(HttpStatusCode.OK);

        // A trusted document, registered for everyone to run by id.
        var registered = (await host.Authoring.PostJson("graphql/documents", new JsonObject { ["documents"] = new JsonArray(TrustedDocument) })).Expect(HttpStatusCode.OK).Json;
        var trustedId = (string)registered["items"]![0]!["id"]!;

        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        return new World(article, home, draftOnly, createdInB, retired, unpublishedAsset, publishedAsset, draftSha, publishedBytes, draftBytes, a, b, trustedId, membersOnly, membersImage, membersBytes);
    }

    private const string TrustedDocument = """
        query Sweep($q: String!) {
          articles(first: 50) { nodes { id heading summary } }
          search(q: $q, first: 20) { hits { node { id ... on Article { heading summary } } snippet { text } } }
          page: resolve(path: "/news/2027/draft-only") { __typename }
        }
        """;

    private static readonly string AdHocDocument = """
        query AdHoc {
          articles(first: 50) { nodes { id heading summary } }
          landingPages(first: 50) { nodes { id heading summary } }
          hello: resolve(path: "/news/2027/hello-world") { __typename ... on EntryRoute { entry { id ... on Article { heading summary } } } }
          draft: resolve(path: "/news/2027/draft-only") { __typename ... on EntryRoute { entry { id } } }
          planned: resolve(path: "/news/2027/in-b") { __typename ... on EntryRoute { entry { id } } }
          retired: resolve(path: "/news/2027/retired") { __typename ... on EntryRoute { entry { id } } }
          members: resolve(path: "/news/2027/members-only") { __typename ... on EntryRoute { entry { id ... on Article { heading summary hero { url } } } } }
          s1: search(q: "zebrashared", first: 20) { hits { node { id } snippet { text } } }
          s2: search(q: "zebradraftonly or zebrachangeseta or zebrachangesetb or zebraretired or zebramembers", first: 20) { hits { node { id } snippet { text } } }
          s3: search(q: "hello or home or planned or draft", first: 20) { hits { node { id } snippet { text } } }
        }
        """;

    /// <summary>Every read the sweep makes, as (what, status, body).</summary>
    private static async Task<List<(string What, HttpStatusCode Status, string Body)>> ReadEverythingAsync(AroniaTestHost host, World w, string? token, string? visitor = null)
    {
        var reads = new List<(string, HttpStatusCode, string)>();
        async Task Get(string url)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            if (visitor is not null)
            {
                request.Headers.Add("Aronia-Visitor-Groups", visitor);
            }
            using var response = await host.Query.SendAsync(request, Ct);
            var bytes = await response.Content.ReadAsByteArrayAsync(Ct);
            reads.Add((url, response.StatusCode, Encoding.UTF8.GetString(bytes)));
        }
        async Task Post(string url, JsonNode body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            if (visitor is not null)
            {
                request.Headers.Add("Aronia-Visitor-Groups", visitor);
            }
            using var response = await host.Query.SendAsync(request, Ct);
            reads.Add(($"POST {url} {body.ToJsonString()}", response.StatusCode, await response.Content.ReadAsStringAsync(Ct)));
        }

        foreach (var type in new[] { "article", "landingPage", "newsPage", "image" })
        {
            await Get($"entries?site=main&type={type}&limit=100");
        }
        await Get("entries?site=main&limit=100&where[updatedAt][gte]=2000-01-01");
        await Get("entries/counts?site=main&type=article&by=author");
        await Get("entries/counts?site=main&type=article&by=tags");
        foreach (var id in new[] { w.Article, w.Home, w.DraftOnly, w.CreatedInB, w.Retired, w.UnpublishedAsset, w.PublishedAsset, w.MembersOnly, w.MembersImage })
        {
            await Get($"entries/{id}?site=main");
        }
        foreach (var path in new[] { "/", "/news", "/news/2027/hello-world", "/news/2027/draft-only", "/news/2027/in-b", "/news/2027/retired", "/news/2027/members-only" })
        {
            await Get($"sites/main/resolve?path={Uri.EscapeDataString(path)}");
            await Get($"resolve?url={Uri.EscapeDataString("https://www.example.com" + path)}");
        }
        await Get("sites/main/tree?depth=6");
        await Get("sites/main/routes?limit=500");
        await Get("sites/main/singletons/siteSettings?select=newsPage{heading,summary}");
        foreach (var q in new[] { Shared, DraftOnly, InA, InB, Retired, Members, "hello", "home", "planned", "draft", "retired", "signed" })
        {
            await Get($"search?site=main&q={q}&snippet=true&select=heading,summary");
        }
        // A token reads no feed (a preview token is notSupported there).
        await Get("feed?site=main&limit=500");

        var batch = new JsonObject
        {
            ["a"] = new JsonObject { ["resolve"] = new JsonObject { ["site"] = "main", ["path"] = "/news/2027/hello-world" } },
            ["b"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "article", ["limit"] = 100 } },
            ["c"] = new JsonObject { ["entry"] = new JsonObject { ["site"] = "main", ["id"] = w.DraftOnly } },
            ["d"] = new JsonObject { ["search"] = new JsonObject { ["site"] = "main", ["q"] = $"{Shared} or {DraftOnly} or {InA} or {InB} or hello or home", ["snippet"] = true } },
            ["e"] = new JsonObject { ["tree"] = new JsonObject { ["site"] = "main", ["depth"] = 6 } },
            ["f"] = new JsonObject { ["resolve"] = new JsonObject { ["site"] = "main", ["path"] = "/news/2027/in-b" } },
            ["g"] = new JsonObject { ["entry"] = new JsonObject { ["site"] = "main", ["id"] = w.Home } },
            ["h"] = new JsonObject { ["entry"] = new JsonObject { ["site"] = "main", ["id"] = w.MembersOnly } },
            ["i"] = new JsonObject { ["search"] = new JsonObject { ["site"] = "main", ["q"] = Members, ["snippet"] = true } },
        };
        await Get($"batch?q={Uri.EscapeDataString(Canonical(batch).ToJsonString())}");
        await Post("batch", batch);

        await Post("graphql", new JsonObject { ["query"] = AdHocDocument });
        await Get($"graphql?query={Uri.EscapeDataString(AdHocDocument)}");
        await Post("graphql", new JsonObject
        {
            ["query"] = "{ articleCounts(site: \"main\", by: tags) { items { count value { ... on CountedEntry { id title url } } } } }",
        });
        foreach (var q in new[] { $"{Shared} or {DraftOnly} or {InA} or {InB} or {Retired} or {Members}", "hello or home or planned or draft" })
        {
            await Post("graphql", new JsonObject { ["documentId"] = "sha256:" + w.TrustedId, ["variables"] = new JsonObject { ["q"] = q } });
        }

        // Asset files: the unpublished asset, and the published one asked for by the draft file's version.
        await Get($"assets/{w.UnpublishedAsset}/secret.jpg");
        await Get($"assets/{w.UnpublishedAsset}/secret.jpg?w=320&fmt=webp");
        await Get($"assets/{w.PublishedAsset}/public.jpg?v={w.DraftSha[..12]}");
        await Get($"assets/{w.PublishedAsset}/public.jpg");
        await Get($"assets/{w.PublishedAsset}/public.jpg?w=320&fmt=jpeg&v={w.DraftSha[..12]}");

        // The restricted image's file (M20-C): its plain URL and a transform of it, then every signed URL a read gave this
        // reader (as the file and as an image helper's transform of it): only those serve it.
        await Get($"assets/{w.MembersImage}/members.jpg");
        await Get($"assets/{w.MembersImage}/members.jpg?w=64&fmt=jpeg");
        var signed = reads.SelectMany(r => SignedAssetUrl().Matches(r.Item3).Select(m => m.Value.Replace("\u0026", "&", StringComparison.Ordinal))).Distinct().ToList();
        foreach (var url in signed)
        {
            await Get(url);
            await Get(url + "&w=64&fmt=webp");
        }
        return reads;
    }

    /// <summary>A signed asset URL in a body (JSON escapes <c>&amp;</c> as <c>\u0026</c>).</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"/api/query/v1/assets/[^""\s]*?(?:&|\\u0026)access=[0-9]+~[A-Za-z0-9_-]+")]
    private static partial System.Text.RegularExpressions.Regex SignedAssetUrl();

    private static JsonNode Canonical(JsonNode node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, p.Value is null ? null : (JsonNode?)Canonical(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(i => i is null ? null : Canonical(i))]),
        _ => node.DeepClone(),
    };

    private static void AssertNone(List<(string What, HttpStatusCode Status, string Body)> reads, string who, IEnumerable<string> forbidden)
    {
        // A request that names something gets it echoed in its 404's detail; that tells the reader nothing new.
        var leaks = (from r in reads from f in forbidden
                     where r.Body.Contains(f, StringComparison.OrdinalIgnoreCase) && !r.What.Contains(f, StringComparison.OrdinalIgnoreCase)
                     select $"{who}: {r.What} ({(int)r.Status}) shows '{f}'").ToList();
        Assert.True(leaks.Count == 0, string.Join("\n", leaks));
    }

    private static void AssertSome(List<(string What, HttpStatusCode Status, string Body)> reads, string who, params string[] expected)
    {
        foreach (var e in expected)
        {
            Assert.True(reads.Any(r => r.Body.Contains(e, StringComparison.OrdinalIgnoreCase)), $"{who} never sees '{e}', so the sweep doesn't read what it should.");
        }
    }

    private static void AssertNoServerErrors(List<(string What, HttpStatusCode Status, string Body)> reads, string who)
    {
        var errors = reads.Where(r => (int)r.Status >= 500).Select(r => $"{who}: {r.What} answered {(int)r.Status}: {r.Body}").ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        // GraphQL answers 200 with errors: the documents are meant to run, so the only errors are paths nothing is at (or
        // a members-only page the reader isn't admitted to).
        var graphQLErrors = (from r in reads
                             where r.What.Contains("graphql", StringComparison.Ordinal)
                             let body = JsonNode.Parse(r.Body)
                             from e in body?["errors"]?.AsArray() ?? []
                             where (string?)e!["extensions"]?["code"] is not ("not_found" or "restricted")
                             select $"{who}: {r.What}: {e.ToJsonString()}").ToList();
        Assert.True(graphQLErrors.Count == 0, string.Join("\n", graphQLErrors));
    }

    private static bool Served(List<(string What, HttpStatusCode Status, string Body)> reads, byte[] bytes) =>
        reads.Any(r => r.Status == HttpStatusCode.OK && r.Body == Encoding.UTF8.GetString(bytes));

    [Fact]
    public async Task No_unpublished_content_shows_without_a_preview_token_and_a_preview_token_sees_its_own_stack_only()
    {
        await using var host = await StartAsync();
        var w = await BuildAsync(host);
        string[] neverPublished = [w.DraftOnly, w.CreatedInB, w.UnpublishedAsset];

        // Anonymous, and with a read token (which unlocks visibility groups, never drafts).
        var read = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Front end", ["site"] = "main" })).Expect(HttpStatusCode.Created).Json["secret"]!;
        foreach (var (who, token, visitor) in new[] { ("anonymous", (string?)null, (string?)null), ("a visitor who isn't signed in", read, "public") })
        {
            var reads = await ReadEverythingAsync(host, w, token, visitor);
            AssertNoServerErrors(reads, who);
            AssertNone(reads, who, [.. Markers, Members, .. neverPublished, "access="]);
            Assert.False(Served(reads, w.MembersBytes), $"{who}: the members-only image's file was served.");
            AssertSome(reads, who, "Hello world", "A first article.", "The front page.", w.PublishedAsset);
            Assert.False(Served(reads, w.DraftBytes), $"{who}: the published asset served the file a draft put on it.");
            Assert.True(Served(reads, w.PublishedBytes), $"{who}: the published asset's own file wasn't served.");
            // The members-only page is known to be there: its direct reads say it is restricted (a sign-in away).
            Assert.Contains(reads, r => r.What.Contains("members-only", StringComparison.Ordinal) && r.Status == HttpStatusCode.Unauthorized && r.Body.Contains("\"restricted\"", StringComparison.Ordinal));
        }

        // The read token by itself, and for a signed-in visitor, reads the members-only article on every surface, privately.
        foreach (var (who, visitor) in new[] { ("read token", (string?)null), ("a signed-in visitor", "signedIn") })
        {
            var reads = await ReadEverythingAsync(host, w, read, visitor);
            AssertNoServerErrors(reads, who);
            AssertNone(reads, who, [.. Markers, .. neverPublished]);
            AssertSome(reads, who, Members, "Hello world", "access=");
            Assert.True(Served(reads, w.MembersBytes), $"{who}: no signed URL served the members-only image's file.");
            Assert.False(reads.Any(r => r.What.EndsWith("members.jpg", StringComparison.Ordinal) && r.Status == HttpStatusCode.OK), $"{who}: the plain URL served the members-only image.");
        }
        using (var visitorRequest = new HttpRequestMessage(HttpMethod.Get, $"entries/{w.MembersOnly}?site=main"))
        {
            visitorRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", read);
            visitorRequest.Headers.Add("Aronia-Visitor-Groups", "signedIn");
            using var visitorResponse = await host.Query.SendAsync(visitorRequest, Ct);
            Assert.Equal(HttpStatusCode.OK, visitorResponse.StatusCode);
            Assert.True(visitorResponse.Headers.CacheControl is { Private: true }, visitorResponse.Headers.CacheControl?.ToString());
            Assert.Contains("Aronia-Visitor-Groups", visitorResponse.Headers.Vary);
        }

        // A preview token of changeset A alone (no shared drafts under it).
        var onlyA = (string)(await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["changesets"] = new JsonArray(w.ChangesetA), ["shared"] = false }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;
        var stackA = await ReadEverythingAsync(host, w, onlyA);
        AssertNoServerErrors(stackA, "preview of A");
        AssertSome(stackA, "preview of A", InA);
        AssertNone(stackA, "preview of A", [Shared, DraftOnly, InB, Retired, w.DraftOnly, w.CreatedInB]);
        Assert.False(Served(stackA, w.DraftBytes), "preview of A: the asset served the shared draft's file.");

        // A preview token of the shared drafts alone.
        var sharedOnly = (string)(await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;
        var stackShared = await ReadEverythingAsync(host, w, sharedOnly);
        AssertNoServerErrors(stackShared, "preview of the shared drafts");
        // A page taken down is a draft-only page of the shared drafts again, so it previews there.
        AssertSome(stackShared, "preview of the shared drafts", Shared, DraftOnly, Retired);
        AssertNone(stackShared, "preview of the shared drafts", [InA, InB, w.CreatedInB]);

        // B over the shared drafts sees both, never A.
        var sharedB = (string)(await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["changesets"] = new JsonArray(w.ChangesetB), ["shared"] = true }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;
        var stackB = await ReadEverythingAsync(host, w, sharedB);
        AssertNoServerErrors(stackB, "preview of B");
        AssertSome(stackB, "preview of B", Shared, DraftOnly, InB);
        AssertNone(stackB, "preview of B", [InA]);

        // Every preview response is private and never stored.
        using var request = new HttpRequestMessage(HttpMethod.Get, "entries?site=main&type=article");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", onlyA);
        using var response = await host.Query.SendAsync(request, Ct);
        Assert.True(response.Headers.CacheControl is { Private: true, NoStore: true }, response.Headers.CacheControl?.ToString());
    }
}
