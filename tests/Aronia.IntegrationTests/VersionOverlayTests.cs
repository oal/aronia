using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Testing;
using Aronia.TestStorage;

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
        // The indexer runs once, so it must see every event committed so far: under a parallel run another test's open
        // transaction holds the publish's events below the horizon, and search would read as it did before the publish.
        await host.WaitForEventsAsync(TestContext.Current.CancellationToken);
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
        // Ids are UUIDv7 of the fake clock: within one millisecond their order is random, and Home must come before the pages under it.
        host.Clock.Advance(TimeSpan.FromMilliseconds(1));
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

    [Fact]
    public async Task A_versions_token_made_with_a_token_records_it_and_is_revoked_with_it()
    {
        await using var host = await Hosts.StartAsync();
        var (cs, _, _, _, _, _, _, _) = await PublishedChangesetAsync(host);
        var created = (await host.Authoring.PostJson("tokens", new JsonObject { ["name"] = "Mine" })).Expect(HttpStatusCode.Created).Json;
        using var mine = host.CreateAuthoringClient((string)created["secret"]!);
        var body = new JsonObject { ["site"] = "docs", ["versions"] = new JsonObject { ["changeset"] = cs, ["side"] = "before" } };
        var made = (await mine.PostJson("preview-tokens", body)).Expect(HttpStatusCode.Created).Json;
        var preview = (string)made["secret"]!;
        // Its lineage (#235): the token that made it, as every preview token records.
        var details = await Database.ScalarTextAsync(host, "SELECT details::text FROM aronia.api_tokens WHERE id = $1", Guid.Parse((string)made["token"]!["id"]!));
        Assert.Equal((string)created["token"]!["id"]!, (string?)JsonNode.Parse(details!)!["parent"]);
        (await host.Query.GetJson("sites/docs/resolve?path=/en/x", r => r.Headers.Authorization = new("Bearer", preview))).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"tokens/{(string)created["token"]!["id"]!}/revoke")).Expect(HttpStatusCode.OK);
        (await host.Query.GetJson("sites/docs/resolve?path=/en/x", r => r.Headers.Authorization = new("Bearer", preview))).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "tokenRevoked");
    }

    private static async Task<JsonObject> CompareAsync(AroniaTestHost host, string changeset) =>
        (await host.Authoring.GetJson($"changesets/{changeset}/compare")).Expect(HttpStatusCode.OK).Json.AsObject();

    private static JsonObject Compared(JsonObject comparison, string entry) =>
        comparison["entries"]!.AsArray().Single(e => (string?)e!["entry"] == entry)!.AsObject();

    [Fact]
    public async Task A_moved_page_reads_its_old_content_at_todays_path_before_and_compare_names_the_path_it_had()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var q = await Entries.CreateAndPublishAsync(host, Entries.Article("q", "Q heading", author, parent: root));
        var p = await Entries.CreateAndPublishAsync(host, Entries.Article("p", "P heading", author, parent: root));
        host.Clock.Advance(TimeSpan.FromMinutes(5));

        var cs = await Cs.CreateAsync(host);
        (await Routes.MoveAsync(host, p, new JsonObject { ["parent"] = q, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, p, cs, new JsonObject { ["heading"] = "P heading, moved" })).Expect(HttpStatusCode.OK);
        string[] reads =
        [
            "sites/docs/resolve?path=/en/p&select=heading",
            "sites/docs/resolve?path=/en/q/p&select=heading",
            $"entries/{p}?site=docs&select=heading",
            "sites/docs/tree?depth=3&select=heading",
            "sites/docs/routes",
        ];
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        var after = await SnapshotAsync(host, reads, null);
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        Same(Differences(reads, after, await SnapshotAsync(host, reads, await TokenAsync(host, cs, "after"))));

        // The overlay is content on today's addresses (ADR 0037): before, the page holds what it held, where it is now.
        var before = await TokenAsync(host, cs, "before");
        var moved = (await host.Query.GetJson("sites/docs/resolve?path=/en/q/p&select=heading", PreviewTests.With(before))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("P heading", (string?)moved["entry"]!["fields"]!["heading"]);
        var old = (await host.Query.GetJson("sites/docs/resolve?path=/en/p", PreviewTests.With(before))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("redirect", (string?)old["kind"]);

        var compared = Compared(await CompareAsync(host, cs), p);
        Assert.Equal("moved", (string?)compared["kind"]);
        var page = compared["pages"]!.AsArray().Single()!;
        Assert.Equal("/en/q/p", (string?)page["path"]);
        Assert.Equal("/en/p", (string?)page["previousPath"]);
        Assert.NotNull((string?)page["key"]);
    }

    [Fact]
    public async Task Compare_names_each_entry_its_kind_and_its_versions()
    {
        await using var host = await Hosts.StartAsync();
        var (cs, x, y, z, author, _, _, _) = await PublishedChangesetAsync(host);

        var comparison = await CompareAsync(host, cs);
        Assert.Equal("published", (string?)comparison["state"]);
        Assert.Equal("current", (string?)comparison["visibility"]);
        Assert.NotNull((string?)comparison["publishedAt"]);
        // Who published it, by the name Aronia knows (the test host's actor is the local developer).
        Assert.Equal("Local developer", (string?)comparison["publishedBy"]!["name"]);
        Assert.Equal(4, (int)comparison["total"]!);
        Assert.Equal("changed", (string?)Compared(comparison, x)["kind"]);
        Assert.Equal("unpublished", (string?)Compared(comparison, y)["kind"]);
        Assert.Equal("created", (string?)Compared(comparison, z)["kind"]);
        Assert.Equal("changed", (string?)Compared(comparison, author)["kind"]);

        var part = Compared(comparison, x)["parts"]!.AsArray().Single(p => p!["after"] is not null)!;
        Assert.NotNull((string?)part["before"]);
        Assert.NotNull((string?)part["after"]);
        Assert.Equal((string?)part["after"], (string?)part["current"]);
        Assert.Null(Compared(comparison, x)["changedAgain"]);
        Assert.False((bool)Compared(comparison, x)["beforeMissing"]!);

        Assert.All(Compared(comparison, z)["parts"]!.AsArray(), created => Assert.Null((string?)created!["before"]));
        // A part it created compares from nothing (entries.diff's from: none): every field it has is new.
        var createdAfter = (string)Compared(comparison, z)["parts"]!.AsArray().First(p => p!["after"] is not null)!["after"]!;
        var fromNone = (await host.Authoring.GetJson($"entries/{z}/diff?from=none&to={createdAfter}")).Expect(HttpStatusCode.OK).Json;
        var createdDiff = fromNone["parts"]!.AsArray().Single()!;
        Assert.False((bool)createdDiff["before"]!);
        Assert.True((bool)createdDiff["after"]!);
        Assert.All(createdDiff["changes"]!.AsArray(), change => Assert.Null(change!["before"]));
        Assert.NotEmpty(createdDiff["changes"]!.AsArray());
        var down = Compared(comparison, y);
        Assert.All(down["parts"]!.AsArray(), part => Assert.Null((string?)part!["after"]));
        var downPage = down["pages"]!.AsArray().Single()!;
        Assert.Null((string?)downPage["path"]);
        Assert.Equal("/en/y", (string?)downPage["previousPath"]);

        // Paged in entry id order.
        var first = (await host.Authoring.GetJson($"changesets/{cs}/compare?limit=3")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(3, first["entries"]!.AsArray().Count);
        var second = (await host.Authoring.GetJson($"changesets/{cs}/compare?limit=3&cursor={Uri.EscapeDataString((string)first["next"]!)}")).Expect(HttpStatusCode.OK).Json;
        Assert.Single(second["entries"]!.AsArray());
        Assert.Null(second["next"]);
        string[] all = [x, y, z, author];
        Assert.Equal(all.Order(StringComparer.Ordinal),
            first["entries"]!.AsArray().Concat(second["entries"]!.AsArray()).Select(e => (string)e!["entry"]!).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_entry_without_a_page_names_the_first_published_page_that_shows_it()
    {
        await using var host = await Hosts.StartAsync();
        var (cs, x, _, _, author, _, _, _) = await PublishedChangesetAsync(host);

        // The author has no page: the first page whose published version references it (Home, made first) shows it, on both sides.
        var shown = Compared(await CompareAsync(host, cs), author)["shownOn"]!;
        Assert.Equal("Home", (string?)shown["title"]);
        Assert.Equal("docs", (string?)shown["site"]);
        Assert.Equal("en", (string?)shown["locale"]);
        Assert.StartsWith("/en", (string)shown["path"]!);
        var home = (await host.Authoring.GetJson($"entries/{shown["entry"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Home", (string?)home["sys"]!["title"]);
        // A page of its own needs none.
        Assert.Null(Compared(await CompareAsync(host, cs), x)["shownOn"]);

        // An open changeset's too, and an entry nothing published references has none.
        var open = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, author, open, new JsonObject { ["name"] = "Kari N." })).Expect(HttpStatusCode.OK);
        var lone = await Entries.CreateAndPublishAsync(host, Entries.Author("Nobody"));
        (await Cs.PatchAsync(host, lone, open, new JsonObject { ["name"] = "Still nobody" })).Expect(HttpStatusCode.OK);
        var comparison = await CompareAsync(host, open);
        Assert.Equal("Home", (string?)Compared(comparison, author)["shownOn"]!["title"]);
        Assert.Null(Compared(comparison, lone)["shownOn"]);
    }

    [Fact]
    public async Task An_entry_published_again_since_is_changed_again_and_the_after_side_keeps_the_changesets_version()
    {
        await using var host = await Hosts.StartAsync();
        var (cs, x, _, _, _, _, _, _) = await PublishedChangesetAsync(host);

        (await Cs.PatchAsync(host, x, null, new JsonObject { ["heading"] = "X heading, again" })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, x);

        var after = await TokenAsync(host, cs, "after");
        var read = (await host.Query.GetJson($"entries/{x}?site=docs&select=heading", PreviewTests.With(after))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("X heading, edited", (string?)read["fields"]!["heading"]);
        var before = await TokenAsync(host, cs, "before");
        read = (await host.Query.GetJson($"entries/{x}?site=docs&select=heading", PreviewTests.With(before))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("X heading", (string?)read["fields"]!["heading"]);

        var compared = Compared(await CompareAsync(host, cs), x);
        Assert.NotNull(compared["changedAgain"]);
        Assert.NotNull((string?)compared["changedAgain"]!["at"]);
        Assert.Equal("Local developer", (string?)compared["changedAgain"]!["by"]!["name"]);
        Assert.Contains(compared["parts"]!.AsArray(), part => (string?)part!["after"] is { } a && a != (string?)part["current"]);
    }

    [Fact]
    public async Task A_replaced_version_not_in_the_database_is_before_missing_and_reads_as_published()
    {
        await using var host = await Hosts.StartAsync();
        var (cs, _, _, _, author, _, _, _) = await PublishedChangesetAsync(host);

        // As after a sync that brought only the newest version: the author's versions before the changeset's are gone.
        await Database.ExecuteAsync(host, "DELETE FROM aronia.versions WHERE entry_id = $1::uuid AND id NOT IN (SELECT published_version_id FROM aronia.parts WHERE entry_id = $1::uuid AND published_version_id IS NOT NULL)", author);

        var compared = Compared(await CompareAsync(host, cs), author);
        Assert.True((bool)compared["beforeMissing"]!);
        Assert.Contains(compared["parts"]!.AsArray(), part => part!["after"] is not null && part["before"] is null);

        var before = await TokenAsync(host, cs, "before");
        var read = (await host.Query.GetJson($"entries/{author}?site=docs", PreviewTests.With(before))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Kari Nordmann", (string?)read["fields"]!["name"]);
    }

    [Fact]
    public async Task Tokens_and_compare_refuse_what_has_no_versions()
    {
        await using var host = await Hosts.StartAsync();
        var (cs, x, _, _, _, _, _, _) = await PublishedChangesetAsync(host);

        var open = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, x, open, new JsonObject { ["heading"] = "X heading, drafted" })).Expect(HttpStatusCode.OK);
        var versions = (string changeset, string side) => new JsonObject { ["changeset"] = changeset, ["side"] = side };
        (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "docs", ["versions"] = versions(open, "after") }))
            .Problem(HttpStatusCode.Conflict, "conflict", "changesetNotPublished");
        (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "docs", ["versions"] = versions(cs, "during") }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "docs", ["published"] = true, ["versions"] = versions(cs, "after") }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "docs", ["versions"] = versions(Guid.NewGuid().ToString(), "after") }))
            .Problem(HttpStatusCode.NotFound, "not_found", "changeset");

        // An open changeset compares its drafts against what is published.
        var comparison = await CompareAsync(host, open);
        Assert.Null(comparison["publishedAt"]);
        var part = Compared(comparison, x)["parts"]!.AsArray().Single(p => p!["revision"] is not null)!;
        Assert.Null((string?)part["after"]);
        Assert.Equal((string?)part["before"], (string?)part["current"]);

        var abandoned = await Cs.CreateAsync(host);
        (await host.Authoring.PostConfirmed($"changesets/{abandoned}/abandon")).Expect(HttpStatusCode.OK);
        (await host.Authoring.GetJson($"changesets/{abandoned}/compare")).Problem(HttpStatusCode.Conflict, "conflict", "changesetNotOpen");
    }

    [Fact]
    public async Task A_token_for_an_overlay_built_on_another_model_is_outdated()
    {
        await using var host = await Hosts.StartAsync();
        var (cs, x, _, _, _, _, _, _) = await PublishedChangesetAsync(host);

        var token = await TokenAsync(host, cs, "before");
        await Database.ExecuteAsync(host, TestDb.Either(
            "UPDATE aronia.api_tokens SET details = jsonb_set(details, '{versions,schemaHash}', '\"sha256:older\"') WHERE kind = 'preview'",
            "UPDATE api_tokens SET details = json_set(details, '$.versions.schemaHash', 'sha256:older') WHERE kind = 'preview'"));
        (await host.Query.GetJson($"entries/{x}?site=docs", PreviewTests.With(token))).Problem(HttpStatusCode.Conflict, "conflict", "previewOutdated");
    }

    [Fact]
    public async Task The_prune_job_removes_overlays_no_token_needs()
    {
        await using var host = await Hosts.StartAsync();
        var scheduler = host.Services.GetRequiredService<Aronia.Jobs.JobScheduler>();
        var (cs, _, _, _, _, _, _, _) = await PublishedChangesetAsync(host);
        var count = () => Database.ScalarAsync(host, "SELECT count(*) FROM aronia.version_overlays");
        async Task<int> PruneAsync()
        {
            var queued = (await host.Authoring.PostJson("jobs/previews.pruneOverlays/run")).Expect(HttpStatusCode.Accepted).Json;
            await scheduler.RunPendingAsync(TestContext.Current.CancellationToken);
            var run = (await host.Authoring.GetJson($"jobs/runs/{queued["id"]}")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal("succeeded", (string?)run["state"]);
            return (int)run["result"]!["overlays"]!;
        }

        var created = (await host.Authoring.PostJson("preview-tokens", new JsonObject
        {
            ["site"] = "docs", ["versions"] = new JsonObject { ["changeset"] = cs, ["side"] = "before" },
        })).Expect(HttpStatusCode.Created).Json;
        await TokenAsync(host, cs, "after");
        Assert.Equal(2, await count());
        Assert.Equal(0, await PruneAsync());

        // Built for a model no longer applied: kept while a live token names it, removed once none does.
        await Database.ExecuteAsync(host, "UPDATE aronia.version_overlays SET schema_hash = 'sha256:older'");
        Assert.Equal(0, await PruneAsync());
        (await host.Authoring.PostJson($"tokens/{created["token"]!["id"]}/revoke")).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await PruneAsync());
        Assert.Equal(1, await count());

        // None made for longer than the retention (seven days, more than a token lives).
        host.Clock.Advance(TimeSpan.FromDays(8));
        Assert.Equal(1, await PruneAsync());
        Assert.Equal(0, await count());
    }

    [Fact]
    public void The_retention_is_never_less_than_a_preview_token_lives()
    {
        Assert.Equal(TimeSpan.FromDays(7), new Aronia.Query.PreviewOptions().OverlayRetentionUsed);
        Assert.Equal(TimeSpan.FromHours(24), new Aronia.Query.PreviewOptions { OverlayRetention = TimeSpan.FromHours(1) }.OverlayRetentionUsed);
        Assert.Equal(TimeSpan.FromHours(30), new Aronia.Query.PreviewOptions { OverlayRetention = TimeSpan.FromHours(30) }.OverlayRetentionUsed);
    }

    [Fact]
    public async Task The_prune_skips_an_overlay_a_token_is_being_made_for()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres's row locks and snapshots; SQLite has one writer, so a build and its token commit wholly before or after the prune.");
        await using var host = await Hosts.StartAsync();
        var scheduler = host.Services.GetRequiredService<Aronia.Jobs.JobScheduler>();
        var ct = TestContext.Current.CancellationToken;
        var (cs, _, _, _, _, _, _, _) = await PublishedChangesetAsync(host);
        var created = (await host.Authoring.PostJson("preview-tokens", new JsonObject
        {
            ["site"] = "docs", ["versions"] = new JsonObject { ["changeset"] = cs, ["side"] = "before" },
        })).Expect(HttpStatusCode.Created).Json;
        var tokenId = (string)created["token"]!["id"]!;
        // An overlay built for an older model (a host still on it, in a rolling deploy) whose token went: the prune's to remove...
        (await host.Authoring.PostJson($"tokens/{tokenId}/revoke")).Expect(HttpStatusCode.OK);
        await Database.ExecuteAsync(host, "UPDATE aronia.version_overlays SET schema_hash = 'sha256:older'");

        // ...until preview.createToken on that host builds it again for a new token: its row and its token in one transaction,
        // here held open (the token's row is the revoked one brought back, as a new one would be).
        await using var builder = new NpgsqlConnection(host.ConnectionString);
        await builder.OpenAsync(ct);
        await using var transaction = await builder.BeginTransactionAsync(ct);
        await using (var command = new NpgsqlCommand($"UPDATE aronia.version_overlays SET last_used_at = last_used_at; UPDATE aronia.api_tokens SET revoked_at = NULL WHERE id = '{tokenId}'", builder, transaction))
        {
            await command.ExecuteNonQueryAsync(ct);
        }
        // The prune doesn't wait for the build (a DELETE waiting on the row would re-check it after the commit with a NOT EXISTS
        // that can't see the new token, and remove it): it skips the row.
        var queued = (await host.Authoring.PostJson("jobs/previews.pruneOverlays/run")).Expect(HttpStatusCode.Accepted).Json;
        await scheduler.RunPendingAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        var run = (await host.Authoring.GetJson($"jobs/runs/{queued["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)run["state"]);
        Assert.Equal(0, (int)run["result"]!["overlays"]!);
        await transaction.CommitAsync(ct);

        // The token reads its overlay, and the prune keeps it while the token lives.
        Assert.Equal(1L, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.version_overlays"));
        var again = (await host.Authoring.PostJson("jobs/previews.pruneOverlays/run")).Expect(HttpStatusCode.Accepted).Json;
        await scheduler.RunPendingAsync(ct);
        Assert.Equal(0, (int)(await host.Authoring.GetJson($"jobs/runs/{again["id"]}")).Expect(HttpStatusCode.OK).Json["result"]!["overlays"]!);
    }
}
