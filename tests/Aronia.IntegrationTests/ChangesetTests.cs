using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>Helpers for changesets over the Authoring API.</summary>
internal static class Cs
{
    public static async Task<string> CreateAsync(AroniaTestHost host, string title = "Spring campaign")
    {
        var reply = (await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = title })).Expect(HttpStatusCode.Created);
        Assert.Equal($"/api/authoring/v1/changesets/{reply.Json["id"]}", reply.Header("Location"));
        return (string)reply.Json["id"]!;
    }

    public static Task<Reply> PatchAsync(AroniaTestHost host, string entry, string? changeset, JsonObject set, string? locale = null)
    {
        var body = new JsonObject { ["set"] = set };
        if (changeset is not null)
        {
            body["changeset"] = changeset;
        }
        if (locale is not null)
        {
            body["locale"] = locale;
        }
        return host.Authoring.PatchJson($"entries/{entry}", body);
    }

    public static async Task<JsonObject> GetAsync(AroniaTestHost host, string changeset) =>
        (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;

    public static async Task<JsonObject> EntryAsync(AroniaTestHost host, string entry, string? changeset = null, string? locale = null)
    {
        var query = new List<string>();
        if (changeset is not null)
        {
            query.Add("changeset=" + changeset);
        }
        if (locale is not null)
        {
            query.Add("locale=" + locale);
        }
        return (await host.Authoring.GetJson($"entries/{entry}" + (query.Count > 0 ? "?" + string.Join("&", query) : ""))).Expect(HttpStatusCode.OK).Json;
    }

    public static async Task<string?> PublishedHeadingAsync(AroniaTestHost host, string path)
    {
        var reply = await host.Query.GetJson("sites/main/resolve?path=" + path);
        return reply.Status == HttpStatusCode.OK ? (string?)reply.Json["entry"]!["fields"]!["heading"] : null;
    }

    /// <summary>A published root page and published children under it, in the main site.</summary>
    public static async Task<(string Root, string[] Children)> PagesAsync(AroniaTestHost host, params string[] slugs)
    {
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var children = new List<string>();
        foreach (var slug in slugs)
        {
            children.Add(await Entries.CreateAndPublishAsync(host, Entries.LandingPage(slug, "Heading " + slug, site: "main", parent: root)));
        }
        return (root, [.. children]);
    }
}

/// <summary>Changesets: forked drafts published atomically, field-level merge, conflicts, and their lifecycle.</summary>
public sealed class ChangesetTests
{
    [Theory]
    [InlineData("open", true)]
    [InlineData("in_review", true)]
    [InlineData("approved", true)]
    [InlineData("scheduled", false)]
    [InlineData("failed", false)]
    [InlineData("published", false)]
    [InlineData("abandoned", false)]
    public async Task A_changeset_is_renamed_only_while_its_content_can_change(string state, bool renamed)
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>());
        var changeset = await Cs.CreateAsync(host);
        switch (state)
        {
            case "published":
                (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
                break;
            case "abandoned":
                (await host.Authoring.PostConfirmed($"changesets/{changeset}/abandon")).Expect(HttpStatusCode.OK);
                break;
            case "scheduled":
                (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(1).ToString("O") })).Expect(HttpStatusCode.OK);
                break;
            case not "open":
                await Database.ExecuteAsync(host, "UPDATE aronia.changesets SET state = $1 WHERE id = $2", state, Guid.Parse(changeset));
                break;
        }
        foreach (var body in new[] { new JsonObject { ["title"] = "Autumn campaign" }, new JsonObject { ["description"] = "Late" }, new JsonObject() })
        {
            var reply = await host.Authoring.PatchJson($"changesets/{changeset}", body);
            if (renamed)
            {
                reply.Expect(HttpStatusCode.OK);
            }
            else
            {
                reply.Problem(HttpStatusCode.Conflict, "conflict", "changesetNotOpen");
            }
        }
        Assert.Equal(renamed ? "Autumn campaign" : "Spring campaign", (string?)(await Cs.GetAsync(host, changeset))["title"]);
    }

    [Fact]
    public async Task A_changeset_publishes_several_entries_atomically_and_leaves_the_shared_drafts_alone()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b");
        var cs = await Cs.CreateAsync(host);

        var written = (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "Campaign A" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("changeset", (string?)written["target"]!["kind"]);
        Assert.Equal(cs, (string?)written["target"]!["changeset"]!["id"]);
        Assert.Equal(["heading"], JsonAssert.Strings(written["draft"]!["changedFields"]));
        (await Cs.PatchAsync(host, pages[1], cs, new JsonObject { ["heading"] = "Campaign B" })).Expect(HttpStatusCode.OK);

        // The shared view and published content don't see the changeset; reading through it does.
        Assert.Equal("Heading a", (string?)(await Cs.EntryAsync(host, pages[0]))["fields"]!["heading"]);
        Assert.Equal("published", (string?)(await Cs.EntryAsync(host, pages[0]))["sys"]!["status"]);
        Assert.Equal("Campaign A", (string?)(await Cs.EntryAsync(host, pages[0], cs))["fields"]!["heading"]);
        Assert.Equal("Heading a", await Cs.PublishedHeadingAsync(host, "/a"));

        var view = await Cs.GetAsync(host, cs);
        Assert.Equal("open", (string?)view["state"]);
        Assert.Equal(2, view["entries"]!.AsArray().Count);

        var published = (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)published["changeset"]!["state"]);
        Assert.Equal(2, published["entries"]!.AsArray().Count);
        Assert.Equal("Campaign A", await Cs.PublishedHeadingAsync(host, "/a"));
        Assert.Equal("Campaign B", await Cs.PublishedHeadingAsync(host, "/b"));

        // Its drafts are consumed, its versions name it, and the publish is in the event log.
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE changeset_id = $1", Guid.Parse(cs)));
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE changeset_id = $1", Guid.Parse(cs)));
        Assert.Equal(1, await Database.CountEventsAsync(host, "changeset.published"));
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'entry.published' AND changeset_id = $1", Guid.Parse(cs)));

        // A published changeset takes no more writes.
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "Late" })).Problem(HttpStatusCode.Conflict, "conflict", "changesetNotOpen");
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "changesetNotOpen");
    }

    [Fact]
    public async Task One_invalid_entry_fails_the_whole_publish_and_nothing_is_written()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b");
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "Valid" })).Expect(HttpStatusCode.OK);
        // Too long for [MaxLength(80)]: a warning while drafting, an error when publishing.
        (await Cs.PatchAsync(host, pages[1], cs, new JsonObject { ["heading"] = new string('x', 100) })).Expect(HttpStatusCode.OK);
        var versions = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions");

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("Heading a", await Cs.PublishedHeadingAsync(host, "/a"));
        Assert.Equal(versions, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions"));
        Assert.Equal("open", (string?)(await Cs.GetAsync(host, cs))["state"]);

        var validation = (await host.Authoring.PostJson($"changesets/{cs}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)validation["valid"]!);
        Assert.Equal("fieldInvalid", (string?)validation["problem"]!["reason"]);

        (await Cs.PatchAsync(host, pages[1], cs, new JsonObject { ["heading"] = "Fixed" })).Expect(HttpStatusCode.OK);
        Assert.True((bool)(await host.Authoring.PostJson($"changesets/{cs}/validate")).Json["valid"]!);
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("Valid", await Cs.PublishedHeadingAsync(host, "/a"));
        Assert.Equal("Fixed", await Cs.PublishedHeadingAsync(host, "/b"));
    }

    [Fact]
    public async Task Validation_lists_every_problem_by_entry_and_routes_in_a_second_phase()
    {
        await using var host = await Hosts.StartAsync();
        var (root, _) = await Cs.PagesAsync(host, "a", "b");
        var kari = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var docsRoot = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", kari));
        var unpublished = (await host.Authoring.PostJson("entries", new JsonObject { ["type"] = "author", ["target"] = "shared", ["fields"] = new JsonObject { ["name"] = "Not live" } }))
            .Expect(HttpStatusCode.Created).Json;
        var unpublishedId = (string)unpublished["entry"]!["id"]!;

        var cs = await Cs.CreateAsync(host);
        var missing = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main", ["parent"] = root, ["changeset"] = cs,
            ["fields"] = new JsonObject { ["slug"] = "missing", ["publishedOn"] = "2027-03-01" },
        })).Expect(HttpStatusCode.Created).Json;
        var missingId = (string)missing["entry"]!["id"]!;
        var duplicate = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "author", ["changeset"] = cs,
            ["fields"] = new JsonObject { ["name"] = "Kari" },
        })).Expect(HttpStatusCode.Created).Json;
        var duplicateId = (string)duplicate["entry"]!["id"]!;
        var article = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "article", ["site"] = "docs", ["parent"] = docsRoot, ["changeset"] = cs,
            ["fields"] = new JsonObject
            {
                ["slug"] = "needs-author", ["heading"] = "Needs author", ["publishedOn"] = "2027-03-01", ["author"] = unpublishedId,
            },
        })).Expect(HttpStatusCode.Created).Json;
        var articleId = (string)article["entry"]!["id"]!;

        // All three entries' problems, each with its entry, and Problem the first of them.
        var validation = (await host.Authoring.PostJson($"changesets/{cs}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)validation["valid"]!);
        Assert.Equal(3, (int)validation["problemCount"]!);
        var problems = validation["problems"]!.AsArray();
        Assert.Equal(3, problems.Count);
        Assert.True(JsonNode.DeepEquals(validation["problem"], problems[0]!["problem"]));
        var byEntry = problems.ToDictionary(p => Guid.Parse((string)p!["entry"]!), p => (string?)p!["problem"]!["reason"]);
        Assert.Equal("requiredMissing", byEntry[Guid.Parse(missingId)]);
        Assert.Equal("notUnique", byEntry[Guid.Parse(duplicateId)]);
        Assert.Equal("requiredRefNotLive", byEntry[Guid.Parse(articleId)]);

        // Fixed, two pages at taken addresses give two route problems.
        (await Cs.PatchAsync(host, missingId, cs, new JsonObject { ["heading"] = "Has heading" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, duplicateId, cs, new JsonObject { ["name"] = "Ola" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, articleId, cs, new JsonObject { ["author"] = kari })).Expect(HttpStatusCode.OK);
        var taken1 = (await host.Authoring.PostJson("entries", Entries.LandingPage("a", "Taken A", site: "main", parent: root).With("changeset", cs)))
            .Expect(HttpStatusCode.Created).Json;
        var taken2 = (await host.Authoring.PostJson("entries", Entries.LandingPage("b", "Taken B", site: "main", parent: root).With("changeset", cs)))
            .Expect(HttpStatusCode.Created).Json;
        var routes = (await host.Authoring.PostJson($"changesets/{cs}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)routes["valid"]!);
        Assert.Equal(2, (int)routes["problemCount"]!);
        var routeProblems = routes["problems"]!.AsArray();
        Assert.Equal(2, routeProblems.Count);
        Assert.Equal(
            new HashSet<Guid> { Guid.Parse((string)taken1["entry"]!["id"]!), Guid.Parse((string)taken2["entry"]!["id"]!) },
            routeProblems.Select(p => Guid.Parse((string)p!["entry"]!)).ToHashSet());
        Assert.All(routeProblems, p => Assert.Equal("routeTaken", (string?)p!["problem"]!["reason"]));
        Assert.True(JsonNode.DeepEquals(routes["problem"], routeProblems[0]!["problem"]));
    }

    [Fact]
    public async Task A_parent_that_cannot_publish_does_not_make_its_children_report()
    {
        await using var host = await Hosts.StartAsync();
        var (root, _) = await Cs.PagesAsync(host, "a");
        var cs = await Cs.CreateAsync(host);
        var parent = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main", ["parent"] = root, ["changeset"] = cs,
            ["fields"] = new JsonObject { ["slug"] = "parent", ["publishedOn"] = "2027-03-01" },
        })).Expect(HttpStatusCode.Created).Json;
        var parentId = (string)parent["entry"]!["id"]!;
        (await host.Authoring.PostJson("entries", Entries.LandingPage("child", "Child", site: "main", parent: parentId).With("changeset", cs)))
            .Expect(HttpStatusCode.Created);

        var validation = (await host.Authoring.PostJson($"changesets/{cs}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)validation["valid"]!);
        Assert.Equal(1, (int)validation["problemCount"]!);
        var problem = Assert.Single(validation["problems"]!.AsArray())!;
        Assert.Equal(Guid.Parse(parentId), Guid.Parse((string)problem["entry"]!));
    }

    [Fact]
    public async Task Validation_returns_at_most_hundred_problems_and_counts_the_rest()
    {
        await using var host = await Hosts.StartAsync();
        var cs = await Cs.CreateAsync(host);
        for (var i = 0; i < 101; i++)
        {
            (await host.Authoring.PostJson("entries", new JsonObject
            {
                ["type"] = "author", ["changeset"] = cs,
                ["fields"] = new JsonObject(),
            })).Expect(HttpStatusCode.Created);
        }
        var validation = (await host.Authoring.PostJson($"changesets/{cs}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)validation["valid"]!);
        Assert.Equal(101, (int)validation["problemCount"]!);
        Assert.Equal(100, validation["problems"]!.AsArray().Count);
        Assert.Equal(100, validation["problems"]!.AsArray().Select(p => (string?)p!["entry"]).Distinct().Count());
    }

    [Fact]
    public async Task A_publish_refusal_of_a_multi_entry_changeset_points_at_validation()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b");
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "Valid" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, pages[1], cs, new JsonObject { ["heading"] = new string('x', 100) })).Expect(HttpStatusCode.OK);

        var refused = (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Contains("changesets.validate lists every problem", (string?)refused["hint"], StringComparison.Ordinal);

        // A one-entry changeset keeps its ordinary hint.
        var single = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, pages[1], single, new JsonObject { ["heading"] = new string('x', 100) })).Expect(HttpStatusCode.OK);
        var one = (await host.Authoring.PostJson($"changesets/{single}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.DoesNotContain("changesets.validate lists every problem", (string?)one["hint"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Changes_published_elsewhere_merge_into_a_changeset_draft_by_field()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, page, cs, new JsonObject { ["heading"] = "Campaign" })).Expect(HttpStatusCode.OK);

        // Someone publishes another field through the shared draft.
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["summary"] = "Fixed typo" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);

        var through = await Cs.EntryAsync(host, page, cs);
        Assert.Equal("Campaign", (string?)through["fields"]!["heading"]);
        Assert.Equal("Fixed typo", (string?)through["fields"]!["summary"]);

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        var live = (await host.Query.GetJson("sites/main/resolve?path=/a")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!;
        Assert.Equal("Campaign", (string?)live["heading"]);
        Assert.Equal("Fixed typo", (string?)live["summary"]);
    }

    [Fact]
    public async Task A_field_changed_on_both_sides_gets_a_conflict_marker_that_blocks_publishing_until_resolved()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, page, cs, new JsonObject { ["heading"] = "Mine", ["summary"] = "Campaign summary" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["heading"] = "Theirs" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);

        var view = await Cs.GetAsync(host, cs);
        Assert.Equal(1, (int)view["conflicts"]!);
        var marker = view["entries"]![0]!["parts"]![0]!["conflicts"]![0]!;
        Assert.Equal("heading", (string?)marker["field"]);
        Assert.Equal("Theirs", (string?)marker["theirs"]);
        Assert.Equal("Mine", (string?)marker["mine"]);
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.draftRebased"));
        // entries.get in the changeset carries the markers (the admin's editor shows them on their fields); the shared
        // draft, published, has none.
        var read = (await Cs.EntryAsync(host, page, cs))["sys"]!["conflicts"]!.AsArray();
        Assert.Equal("heading", (string?)Assert.Single(read)!["field"]);
        Assert.Equal("Mine", (string?)read[0]!["mine"]);
        Assert.Equal("Theirs", (string?)read[0]!["theirs"]);
        JsonAssert.Empty((await Cs.EntryAsync(host, page))["sys"]!["conflicts"]);

        var problem = (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
        Assert.Equal("heading", (string?)problem["fields"]![0]!["field"]);
        Assert.Equal("Theirs", (string?)problem["fields"]![0]!["current"]);
        Assert.Equal("Mine", (string?)problem["fields"]![0]!["yours"]);

        var resolved = (await host.Authoring.PostJson($"entries/{page}/conflicts", new JsonObject
        {
            ["changeset"] = cs,
            ["resolutions"] = new JsonArray(new JsonObject { ["field"] = "heading", ["take"] = "mine" }),
        })).Expect(HttpStatusCode.OK).Json;
        JsonAssert.Empty(resolved["draft"]!["conflicts"]);
        Assert.Contains("heading", JsonAssert.Strings(resolved["draft"]!["changedFields"]));
        JsonAssert.Empty((await Cs.EntryAsync(host, page, cs))["sys"]!["conflicts"]);

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("Mine", await Cs.PublishedHeadingAsync(host, "/a"));
    }

    [Fact]
    public async Task Conflicts_resolve_by_taking_theirs_or_a_new_value()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, page, cs, new JsonObject { ["heading"] = "Mine", ["tagline"] = "My tagline" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["heading"] = "Theirs", ["tagline"] = "Their tagline" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(2, (int)(await Cs.GetAsync(host, cs))["conflicts"]!);

        (await host.Authoring.PostJson($"entries/{page}/conflicts", new JsonObject
        {
            ["changeset"] = cs,
            ["resolutions"] = new JsonArray(new JsonObject { ["field"] = "summary", ["take"] = "mine" }),
        })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");

        var resolved = (await host.Authoring.PostJson($"entries/{page}/conflicts", new JsonObject
        {
            ["changeset"] = cs,
            ["resolutions"] = new JsonArray(
                new JsonObject { ["field"] = "heading", ["take"] = "theirs" },
                new JsonObject { ["field"] = "tagline", ["take"] = "value", ["value"] = "Both of us" }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["tagline"], JsonAssert.Strings(resolved["draft"]!["changedFields"]));
        Assert.Equal("Theirs", (string?)resolved["entry"]!["fields"]!["heading"]);
        Assert.Equal("Both of us", (string?)resolved["entry"]!["fields"]!["tagline"]);

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        var live = (await host.Query.GetJson("sites/main/resolve?path=/a")).Json["entry"]!["fields"]!;
        Assert.Equal("Theirs", (string?)live["heading"]);
        Assert.Equal("Both of us", (string?)live["tagline"]);
    }

    [Fact]
    public async Task Identical_values_are_never_a_conflict()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        var cs = await Cs.CreateAsync(host);
        (await host.Authoring.PostJson($"changesets/{cs}/entries", new JsonObject { ["entry"] = page })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, page, cs, new JsonObject { ["heading"] = "Same" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["heading"] = "Same" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);

        var part = (await Cs.GetAsync(host, cs))["entries"]![0]!["parts"]![0]!;
        JsonAssert.Empty(part["changedFields"]);
        JsonAssert.Empty(part["conflicts"]);
    }

    [Fact]
    public async Task The_shared_draft_is_rebased_when_a_changeset_publishes_under_it()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        var before = (await Cs.PatchAsync(host, page, null, new JsonObject { ["summary"] = "Shared summary", ["tagline"] = "Shared tagline" })).Expect(HttpStatusCode.OK).Json;
        var seen = (long)before["entry"]!["sys"]!["revision"]!;

        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, page, cs, new JsonObject { ["heading"] = "Campaign", ["tagline"] = "Campaign tagline" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);

        // The shared view shows the newly published heading, keeps its own summary, and has a conflict on the tagline.
        var shared = (await host.Authoring.GetJson($"entries/{page}")).Json;
        Assert.Equal("Campaign", (string?)shared["fields"]!["heading"]);
        Assert.Equal("Shared summary", (string?)shared["fields"]!["summary"]);
        Assert.True((long)shared["sys"]!["revision"]! > seen);

        // The heading's view changed under the shared draft, so a stale patch to it is a conflict; to the summary it isn't.
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Stale" }, ["baseRevision"] = seen }))
            .Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Still fine" }, ["baseRevision"] = seen }))
            .Expect(HttpStatusCode.OK);

        // The shared draft's conflict blocks publishing it until resolved.
        var publish = (await host.Authoring.PostJson($"entries/{page}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
        Assert.Equal("tagline", (string?)publish["fields"]![0]!["field"]);
        var conflicts = (await Cs.PatchAsync(host, page, null, new JsonObject { ["summary"] = "Again" })).Json["draft"]!["conflicts"]!.AsArray();
        Assert.Equal("tagline", (string?)Assert.Single(conflicts)!["field"]);

        (await host.Authoring.PostJson($"entries/{page}/conflicts", new JsonObject
        {
            ["resolutions"] = new JsonArray(new JsonObject { ["field"] = "tagline", ["take"] = "theirs" }),
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        var live = (await host.Query.GetJson("sites/main/resolve?path=/a")).Json["entry"]!["fields"]!;
        Assert.Equal("Campaign tagline", (string?)live["tagline"]);
        Assert.Equal("Again", (string?)live["summary"]);
    }

    [Fact]
    public async Task Required_references_are_checked_across_the_changeset_and_outside_it()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var cs = await Cs.CreateAsync(host);

        // An author and an article that requires it, both created in the changeset: they go live together.
        var newAuthor = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "author", ["changeset"] = cs, ["fields"] = new JsonObject { ["name"] = "Ola" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var article = Entries.Article("guide", "Guide", newAuthor, parent: root);
        article["changeset"] = cs;
        var articleId = (string)(await host.Authoring.PostJson("entries", article)).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;

        // They exist only in the changeset until it publishes.
        (await host.Authoring.GetJson($"entries/{newAuthor}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        Assert.Equal("Ola", (string?)(await Cs.EntryAsync(host, newAuthor, cs))["fields"]!["name"]);
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["author"] = newAuthor } }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");

        // Leaving the author out of the changeset breaks the article's required reference.
        var pending = await Cs.CreateAsync(host, "Without its author");
        var orphan = Entries.Article("orphan", "Orphan", newAuthor, parent: root);
        orphan["changeset"] = pending;
        (await host.Authoring.PostJson("entries", orphan)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");

        var view = await Cs.GetAsync(host, cs);
        Assert.All(view["entries"]!.AsArray(), e => Assert.True((bool)e!["created"]!));
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("Ola", (string?)(await Cs.EntryAsync(host, newAuthor))["fields"]!["name"]);
        (await host.Query.GetJson("sites/docs/resolve?path=/en/guide")).Expect(HttpStatusCode.OK);

        // Unpublishing an author that published content requires is refused in a changeset too, unless the same changeset
        // points the referrers elsewhere.
        var expiry = await Cs.CreateAsync(host, "Retire Ola");
        (await host.Authoring.PostJson($"entries/{newAuthor}/unpublish", new JsonObject { ["changeset"] = expiry })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{expiry}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");
        (await Cs.PatchAsync(host, articleId, expiry, new JsonObject { ["author"] = author })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{expiry}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1", Guid.Parse(newAuthor)));
    }

    [Fact]
    public async Task Structural_changes_unpublish_delete_and_restore_when_the_changeset_publishes()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b");
        var cs = await Cs.CreateAsync(host, "Clean up");
        (await host.Authoring.PostJson($"entries/{pages[0]}/unpublish", new JsonObject { ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{pages[1]}/delete", new JsonObject { ["changeset"] = cs })).Expect(HttpStatusCode.OK);

        // A changeset can't draft what it takes down.
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "x" })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");

        // The tombstones are the changeset's draft documents.
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_documents WHERE layer_id = $1 AND tombstone", Guid.Parse(cs)));
        Assert.Equal("Heading a", await Cs.PublishedHeadingAsync(host, "/a"));

        var diff = (await host.Authoring.GetJson($"changesets/{cs}/diff")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(2, diff["entries"]!.AsArray().Count);
        Assert.Equal("unpublish", (string?)diff["entries"]!.AsArray().Single(e => (string?)e!["entry"] == pages[0])!["changes"]![0]!["kind"]);

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Null(await Cs.PublishedHeadingAsync(host, "/a"));
        Assert.Null(await Cs.PublishedHeadingAsync(host, "/b"));
        Assert.Equal("unpublished", (string?)(await Cs.EntryAsync(host, pages[0]))["sys"]!["status"]);
        (await host.Authoring.GetJson($"entries/{pages[1]}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_documents WHERE layer_id = $1", Guid.Parse(cs)));

        // Restoring in a changeset, with a draft that publishes it again.
        var back = await Cs.CreateAsync(host, "Bring it back");
        (await host.Authoring.PostJson($"entries/{pages[1]}/restore", new JsonObject { ["changeset"] = back })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{back}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("unpublished", (string?)(await Cs.EntryAsync(host, pages[1]))["sys"]!["status"]);
    }

    [Fact]
    public async Task Abandoning_discards_the_drafts_and_the_entries_created_in_the_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "a");
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "Never" })).Expect(HttpStatusCode.OK);
        var created = Entries.LandingPage("new", "New", site: "main", parent: root);
        created["changeset"] = cs;
        var createdId = (string)(await host.Authoring.PostJson("entries", created)).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_documents WHERE layer_id = $1", Guid.Parse(cs)) >= 2);

        // Nothing abandoned comes back, so everyone confirms, the local developer too: unconfirmed, nothing changes.
        (await host.Authoring.PostJson($"changesets/{cs}/abandon")).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", Guid.Parse(createdId)));
        // The token is bound to the content its dry run showed: an edit to the changeset since makes it stale.
        var dry = (await host.Authoring.PostJson($"changesets/{cs}/abandon?dryRun=true")).Expect(HttpStatusCode.OK);
        var stale = dry.Header("Aronia-Confirm-Token");
        Assert.NotNull(stale);
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "Never again" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/abandon", configure: r => r.Headers.Add("Aronia-Confirm-Token", stale)))
            .Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");

        var abandoned = (await host.Authoring.PostConfirmed($"changesets/{cs}/abandon")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("abandoned", (string?)abandoned["state"]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE changeset_id = $1", Guid.Parse(cs)));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", Guid.Parse(createdId)));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_documents WHERE layer_id = $1", Guid.Parse(cs)));
        Assert.Equal("Heading a", (string?)(await Cs.EntryAsync(host, pages[0]))["fields"]!["heading"]);
        Assert.Equal(1, await Database.CountEventsAsync(host, "changeset.abandoned"));
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "Late" })).Problem(HttpStatusCode.Conflict, "conflict", "changesetNotOpen");
    }

    [Fact]
    public async Task The_content_hash_follows_exactly_what_would_publish()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var cs = await Cs.CreateAsync(host);
        var empty = (string?)(await Cs.GetAsync(host, cs))["contentHash"];
        Assert.StartsWith("sha256:", empty, StringComparison.Ordinal);

        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "One" })).Expect(HttpStatusCode.OK);
        var one = (string?)(await Cs.GetAsync(host, cs))["contentHash"];
        Assert.NotEqual(empty, one);

        // The title isn't content.
        (await host.Authoring.PatchJson($"changesets/{cs}", new JsonObject { ["title"] = "Renamed" })).Expect(HttpStatusCode.OK);
        Assert.Equal(one, (string?)(await Cs.GetAsync(host, cs))["contentHash"]);

        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "Two" })).Expect(HttpStatusCode.OK);
        var two = (string?)(await Cs.GetAsync(host, cs))["contentHash"];
        Assert.NotEqual(one, two);
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "One" })).Expect(HttpStatusCode.OK);
        Assert.Equal(one, (string?)(await Cs.GetAsync(host, cs))["contentHash"]);

        // Publishing what you reviewed: a stale hash is refused.
        var stale = (await host.Authoring.PostJson($"changesets/{cs}/publish", new JsonObject { ["contentHash"] = two }))
            .Problem(HttpStatusCode.Conflict, "conflict", "contentChanged");
        Assert.Equal(one, (string?)stale["contentHash"]);
        var published = (await host.Authoring.PostJson($"changesets/{cs}/publish", new JsonObject { ["contentHash"] = one })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(one, (string?)published["changeset"]!["contentHash"]);
    }

    [Fact]
    public async Task Changeset_metadata_uses_optimistic_concurrency_on_its_row_version()
    {
        await using var host = await Hosts.StartAsync();
        var cs = await Cs.CreateAsync(host);
        Assert.Equal(1, (long)(await Cs.GetAsync(host, cs))["version"]!);

        var renamed = (await host.Authoring.PatchJson($"changesets/{cs}", new JsonObject { ["title"] = "Autumn", ["version"] = 1 })).Expect(HttpStatusCode.OK);
        Assert.Equal(2, (long)renamed.Json["version"]!);
        Assert.Equal("\"2\"", renamed.Header("ETag"));

        var stale = (await host.Authoring.PatchJson($"changesets/{cs}", new JsonObject { ["title"] = "Winter", ["version"] = 1 }))
            .Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        Assert.Equal(2, (long)stale["version"]!);
        (await host.Authoring.PostJson($"changesets/{cs}/abandon", new JsonObject { ["version"] = 1 })).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        Assert.Equal("Autumn", (string?)(await Cs.GetAsync(host, cs))["title"]);

        var listed = (await host.Authoring.GetJson("changesets?state=open")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(cs, (string?)Assert.Single(listed)!["id"]);
        (await host.Authoring.GetJson($"changesets/{Guid.CreateVersion7()}")).Problem(HttpStatusCode.NotFound, "not_found", "changeset");
    }

    [Fact]
    public async Task The_list_filters_by_whether_a_changeset_is_finished()
    {
        await using var host = await Hosts.StartAsync();
        var open = await Cs.CreateAsync(host, "Under way");
        var review = await Cs.CreateAsync(host, "In review");
        (await host.Authoring.PostJson($"changesets/{review}/request-review", new JsonObject())).Expect(HttpStatusCode.OK);
        var abandoned = await Cs.CreateAsync(host, "Abandoned");
        (await host.Authoring.PostConfirmed($"changesets/{abandoned}/abandon", new JsonObject())).Expect(HttpStatusCode.OK);
        var published = await Cs.CreateAsync(host, "Published");
        (await host.Authoring.PostJson($"changesets/{published}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

        // The test clock stands still, so the order among them is the ids'; compare the sets.
        async Task<IEnumerable<string?>> IdsAsync(string query) =>
            [.. (await host.Authoring.GetJson("changesets?" + query)).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string?)i!["id"]).Order(StringComparer.Ordinal)];
        IEnumerable<string?> Set(params string[] ids) => ids.Order(StringComparer.Ordinal);
        Assert.Equal(Set(open, review), await IdsAsync("finished=false"));
        Assert.Equal(Set(abandoned, published), await IdsAsync("finished=true"));
        Assert.Equal(Set(open, review, abandoned, published), await IdsAsync(""));
        (await host.Authoring.GetJson("changesets?finished=false&state=open")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.GetJson("changesets?finished=true&awaitingMyReview=true")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task Agent_clients_write_to_their_per_client_changeset_by_default()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        using var agent = host.CreateAuthoringClient();
        agent.DefaultRequestHeaders.Add("Aronia-Client", "Claude");
        agent.DefaultRequestHeaders.Add("Aronia-Agent", "true");

        var first = (await agent.PatchJson($"entries/{pages[0]}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Proposed" } })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("changeset", (string?)first["target"]!["kind"]);
        // An agent's changeset has no title: surfaces name it from its owner and client.
        Assert.Equal("", (string?)first["target"]!["changeset"]!["title"]);
        Assert.Equal("agent", (string?)first["target"]!["changeset"]!["kind"]);
        Assert.Equal("Claude", (string?)first["target"]!["changeset"]!["owner"]!["client"]);
        var changeset = (string)first["target"]!["changeset"]!["id"]!;

        var second = (await agent.PatchJson($"entries/{pages[0]}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Also" } })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(changeset, (string?)second["target"]!["changeset"]!["id"]);

        // The shared draft is untouched; naming it explicitly writes there.
        Assert.Equal("Heading a", (string?)(await Cs.EntryAsync(host, pages[0]))["fields"]!["heading"]);
        var shared = (await agent.PatchJson($"entries/{pages[0]}", new JsonObject { ["target"] = "shared", ["set"] = new JsonObject { ["tagline"] = "Direct" } }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("shared", (string?)shared["target"]!["kind"]);

        var agents = (await host.Authoring.GetJson("changesets?kind=agent")).Json["items"]!.AsArray();
        Assert.Equal("Claude", (string?)Assert.Single(agents)!["owner"]!["client"]);

        // A person's untargeted write goes to the shared draft.
        var person = (await host.Authoring.PatchJson($"entries/{pages[0]}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Person" } })).Json;
        Assert.Equal("shared", (string?)person["target"]!["kind"]);

        // Once published, the agent's next write opens a new per-client changeset.
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        var next = (await agent.PatchJson($"entries/{pages[0]}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Next" } })).Json;
        Assert.NotEqual(changeset, (string?)next["target"]!["changeset"]!["id"]);
    }

    [Fact]
    public async Task Scheduling_or_publishing_an_empty_changeset_is_allowed_with_a_warning()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var at = host.Clock.GetUtcNow().AddDays(1).ToString("O");
        static string? Warning(JsonNode result) => (string?)result["warnings"]!.AsArray().SingleOrDefault()?["code"];

        var empty = await Cs.CreateAsync(host, "Empty");
        var scheduled = (await host.Authoring.PostJson($"changesets/{empty}/schedule", new JsonObject { ["publishAt"] = at })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("scheduled", (string?)scheduled["changeset"]!["state"]);
        Assert.Equal("nothingToPublish", Warning(scheduled));
        (await host.Authoring.PostJson($"changesets/{empty}/unschedule")).Expect(HttpStatusCode.OK);
        var published = (await host.Authoring.PostJson($"changesets/{empty}/publish")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)published["changeset"]!["state"]);
        Assert.Equal("nothingToPublish", Warning(published));

        // One with a change says nothing.
        var full = await Cs.CreateAsync(host, "Full");
        (await Cs.PatchAsync(host, pages[0], full, new JsonObject { ["heading"] = "Changed" })).Expect(HttpStatusCode.OK);
        Assert.Null(Warning((await host.Authoring.PostJson($"changesets/{full}/schedule", new JsonObject { ["publishAt"] = at })).Expect(HttpStatusCode.OK).Json));
        (await host.Authoring.PostJson($"changesets/{full}/unschedule")).Expect(HttpStatusCode.OK);
        Assert.Null(Warning((await host.Authoring.PostJson($"changesets/{full}/publish")).Expect(HttpStatusCode.OK).Json));
    }

    [Fact]
    public async Task A_dry_run_that_opens_the_agents_changeset_reports_the_id_the_real_call_uses()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        using var agent = host.CreateAuthoringClient();
        agent.DefaultRequestHeaders.Add("Aronia-Client", "Claude");
        agent.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        var patch = new JsonObject { ["set"] = new JsonObject { ["heading"] = "Proposed" } };
        static string Changeset(JsonNode result) => (string)result["target"]!["changeset"]!["id"]!;

        var dry = Changeset((await agent.PatchJson($"entries/{pages[0]}?dryRun=true", patch)).Expect(HttpStatusCode.OK).Json);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets WHERE kind = 'agent'"));
        var real = Changeset((await agent.PatchJson($"entries/{pages[0]}", patch)).Expect(HttpStatusCode.OK).Json);
        Assert.Equal(dry, real);

        // The next changeset after this one is published gets a new id, and its dry run (an unpublish recorded in it) names it too.
        (await host.Authoring.PostJson($"changesets/{real}/publish")).Expect(HttpStatusCode.OK);
        var nextDry = Changeset((await agent.PostJson($"entries/{pages[0]}/unpublish?dryRun=true", new JsonObject())).Expect(HttpStatusCode.OK).Json);
        Assert.NotEqual(real, nextDry);
        Assert.Equal(nextDry, Changeset((await agent.PostJson($"entries/{pages[0]}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK).Json));

        // Another client of the same person has its own.
        using var other = host.CreateAuthoringClient();
        other.DefaultRequestHeaders.Add("Aronia-Client", "Cursor");
        other.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        var third = Changeset((await other.PatchJson($"entries/{pages[0]}", patch)).Expect(HttpStatusCode.OK).Json);
        Assert.NotEqual(nextDry, third);
        Assert.NotEqual(real, third);
    }

    [Fact]
    public async Task Forking_from_the_shared_draft_and_moving_it_into_a_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        (await Cs.PatchAsync(host, pages[0], null, new JsonObject { ["heading"] = "Work in progress" })).Expect(HttpStatusCode.OK);
        var cs = await Cs.CreateAsync(host);

        var added = (await host.Authoring.PostJson($"changesets/{cs}/entries", new JsonObject
        {
            ["entry"] = pages[0], ["from"] = "shared", ["discardShared"] = true,
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["heading"], JsonAssert.Strings(added["entries"]![0]!["parts"]![0]!["changedFields"]));
        Assert.Equal("Work in progress", (string?)(await Cs.EntryAsync(host, pages[0], cs))["fields"]!["heading"]);
        var shared = await Cs.EntryAsync(host, pages[0]);
        Assert.Equal("Heading a", (string?)shared["fields"]!["heading"]);
        Assert.Equal("published", (string?)shared["sys"]!["status"]);

        // Removing it from the changeset discards the fork.
        (await host.Authoring.PostJson($"changesets/{cs}/entries/{pages[0]}/remove")).Expect(HttpStatusCode.OK);
        JsonAssert.Empty((await Cs.GetAsync(host, cs))["entries"]);
    }

    [Fact]
    public async Task Draft_documents_are_written_per_layer_and_reprojected_on_publish()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = Guid.Parse(pages[0]);
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "Campaign" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, pages[0], null, new JsonObject { ["summary"] = "Shared" })).Expect(HttpStatusCode.OK);

        static string Doc(string layer) =>
            $"SELECT count(*) FROM aronia.draft_documents WHERE entry_id = $1 AND layer_id = '{layer}' AND NOT tombstone";
        Assert.Equal(1, await Database.ScalarAsync(host, Doc(cs), page));
        Assert.Equal(1, await Database.ScalarAsync(host, Doc(Guid.Empty.ToString()), page));
        Assert.Equal(1, await Database.ScalarAsync(host,
            $"SELECT count(*) FROM aronia.draft_documents WHERE entry_id = $1 AND layer_id = '{cs}' AND doc->'fields'->>'heading' = 'Campaign' AND doc->'sys'->>'url' = '/a'", page));
        Assert.Equal(1, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.draft_routes WHERE entry_id = $1 AND layer_id = '{cs}' AND path = '/a'", page));

        // Publishing the shared draft reprojects the changeset's document over the new published version.
        (await host.Authoring.PostJson($"entries/{pages[0]}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, Doc(Guid.Empty.ToString()), page));
        Assert.Equal(1, await Database.ScalarAsync(host,
            $"SELECT count(*) FROM aronia.draft_documents WHERE entry_id = $1 AND layer_id = '{cs}' AND doc->'fields'->>'summary' = 'Shared' AND doc->'fields'->>'heading' = 'Campaign'", page));

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_documents WHERE entry_id = $1", page));
    }

    [Fact]
    public async Task Variants_in_a_changeset_publish_with_the_invariant_part()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        var cs = await Cs.CreateAsync(host);

        // A new locale written in the changeset: it goes live with the changeset.
        (await Cs.PatchAsync(host, root, cs, new JsonObject { ["heading"] = "Hjem", ["slug"] = "hjem" }, locale: "nb")).Expect(HttpStatusCode.OK);
        Assert.Equal(["en"], JsonAssert.Strings((await Cs.EntryAsync(host, root))["sys"]!["locales"]));
        Assert.Equal(["en", "nb"], JsonAssert.Strings((await Cs.EntryAsync(host, root, cs, "nb"))["sys"]!["locales"]));
        (await host.Query.GetJson("sites/docs/resolve?path=/nb")).Expect(HttpStatusCode.NotFound);

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("Hjem", (string?)(await host.Query.GetJson("sites/docs/resolve?path=/nb")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["heading"]);
    }

    [Fact]
    public async Task Concurrent_draft_writes_and_publishes_dont_deadlock()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b", "c", "d");
        var cs = await Cs.CreateAsync(host);
        foreach (var page in pages)
        {
            (await Cs.PatchAsync(host, page, cs, new JsonObject { ["summary"] = "Forked" })).Expect(HttpStatusCode.OK);
        }

        var work = new List<Task<Reply>>();
        for (var i = 0; i < 12; i++)
        {
            var page = pages[i % pages.Length];
            work.Add(Cs.PatchAsync(host, page, cs, new JsonObject { ["tagline"] = "Changeset " + i }));
            work.Add(Cs.PatchAsync(host, page, null, new JsonObject { ["heading"] = "Shared " + i }));
            if (i % 4 == 0)
            {
                work.Add(host.Authoring.PostJson($"entries/{page}/publish"));
            }
            if (i == 6)
            {
                work.Add(host.Authoring.PostJson($"changesets/{cs}/publish"));
            }
        }
        var replies = await Task.WhenAll(work);

        // Writes that arrive after the changeset published are refused; nothing fails otherwise.
        Assert.All(replies, r => Assert.True(r.Status is HttpStatusCode.OK || (string?)r.Body?["reason"] == "changesetNotOpen",
            $"{(int)r.Status}: {r.Body?.ToJsonString()}"));
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, cs))["state"]);
        foreach (var page in pages)
        {
            var live = (await host.Query.GetJson($"sites/main/resolve?path=/{(string?)(await Cs.EntryAsync(host, page))["fields"]!["slug"]}")).Expect(HttpStatusCode.OK);
            Assert.Equal("Forked", (string?)live.Json["entry"]!["fields"]!["summary"]);
        }
    }

    [Fact]
    public async Task A_variant_in_a_changeset_needs_the_invariant_part_published_or_in_the_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAsync(host, Entries.Article("guide", "Guide", author, parent: root));
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, article, cs, new JsonObject { ["heading"] = "Veiledning", ["slug"] = "veiledning" }, locale: "nb")).Expect(HttpStatusCode.OK);

        // The parent isn't live in nb either; its nb variant in the same changeset gives the child a route.
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "invariantNotPublished");
        (await Cs.PatchAsync(host, root, cs, new JsonObject { ["heading"] = "Hjem", ["slug"] = "hjem" }, locale: "nb")).Expect(HttpStatusCode.OK);

        var problem = (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "invariantNotPublished");
        Assert.Equal("changesets.addEntry", (string?)problem["fix"]!["operation"]);
        var fix = problem["fix"]!["input"]!.AsObject();
        (await host.Authoring.PostJson($"changesets/{(string)fix["changeset"]!}/entries", new JsonObject
        {
            ["entry"] = fix["entry"]!.DeepClone(), ["parts"] = fix["parts"]!.DeepClone(), ["from"] = fix["from"]!.DeepClone(),
        })).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("Veiledning", (string?)(await host.Query.GetJson("sites/docs/resolve?path=/nb/veiledning")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["heading"]);
        // The en variant stays a shared draft: it wasn't in the changeset.
        (await host.Query.GetJson("sites/docs/resolve?path=/en/guide")).Expect(HttpStatusCode.NotFound);
        (await host.Authoring.GetJson($"entries/{article}?changeset={Guid.CreateVersion7()}")).Problem(HttpStatusCode.NotFound, "not_found", "changeset");
    }
}
