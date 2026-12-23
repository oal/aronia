using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// A changeset's first write to a part forks it (from the published version, or the shared draft of a part not published), and
/// a write is compared with what the changeset shows before anything is forked: the same values change nothing. A field the
/// write gives whole is as given; a list operation or a nested path starts from the shared draft's field. An author's name and
/// handle are in its invariant part, its bio in its variants.
/// </summary>
public sealed class ChangesetForkTests
{
    [Fact]
    public async Task A_published_part_is_forked_from_its_published_version_and_not_the_shared_draft()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = "Published" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = "Shared draft" })).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host);

        var same = (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = "Kari", ["handle"] = "Published" })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)same["unchanged"]!);
        Assert.Equal(0, await DraftsAsync(host, changeset));

        // The shared draft's handle is the same as the write's: against the published version it is a change.
        var shared = (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["handle"] = "Shared draft" })).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)shared["unchanged"]!);
        var renamed = (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = "Kari N." })).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)renamed["unchanged"]!);
        var fields = (await Cs.EntryAsync(host, author, changeset))["fields"]!;
        Assert.Equal("Kari N.", (string?)fields["name"]);
        Assert.Equal("Shared draft", (string?)fields["handle"]);
        Assert.Equal(1, await DraftsAsync(host, changeset));
    }

    [Fact]
    public async Task A_part_never_published_is_forked_from_its_shared_draft()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAsync(host, Entries.Author("Per"));
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = "Shared draft" })).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host);

        // The changeset shows the defaults until it writes the part.
        var same = (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = null, ["handle"] = null })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)same["unchanged"]!);
        Assert.Equal(0, await DraftsAsync(host, changeset));

        var renamed = (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = "Per N." })).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)renamed["unchanged"]!);
        var fields = (await Cs.EntryAsync(host, author, changeset))["fields"]!;
        Assert.Equal("Per N.", (string?)fields["name"]);
        // The fork took the shared draft's handle along.
        Assert.Equal("Shared draft", (string?)fields["handle"]);
        Assert.Equal(1, await DraftsAsync(host, changeset));
    }

    /// <summary>
    /// An article never published, in the shared draft with a heading and a summary, and a changeset that has written its
    /// invariant part only: the changeset shows the variant's defaults.
    /// </summary>
    private static async Task<(string Article, string Changeset)> InvariantWrittenAsync(AroniaTestHost host, JsonObject? extra = null)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAsync(host, Entries.Article("guide", "Shared heading", author, parent: root, extra: extra ?? new JsonObject { ["summary"] = "Shared summary" }));
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["publishedOn"] = "2027-04-01" })).Expect(HttpStatusCode.OK);
        var fields = (await Cs.EntryAsync(host, article, changeset))["fields"]!;
        Assert.Equal("2027-04-01", (string?)fields["publishedOn"]);
        Assert.Null(fields["heading"]);
        Assert.Null(fields["summary"]);
        Assert.Equal(1, await DraftsAsync(host, changeset));
        return (article, changeset);
    }

    [Fact]
    public async Task A_part_the_changeset_shows_as_defaults_takes_the_shared_drafts_value_as_a_change_and_publishes_it()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAsync(host, Entries.Author("Per", "Shared draft"));
        var changeset = await Cs.CreateAsync(host);
        // Also before the changeset has written anything of the entry.
        Assert.True((bool)(await Cs.PatchAsync(host, author, changeset, new JsonObject { ["bio"] = null })).Expect(HttpStatusCode.OK).Json["unchanged"]!);
        (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = "Per N." })).Expect(HttpStatusCode.OK);
        Assert.Null((await Cs.EntryAsync(host, author, changeset))["fields"]!["bio"]);

        var written = (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["bio"] = "Shared draft" })).Expect(HttpStatusCode.OK).Json;

        Assert.False((bool)written["unchanged"]!);
        var change = Assert.Single(written["changes"]!.AsArray())!;
        Assert.Equal("bio", (string?)change["path"]);
        Assert.Null(change["before"]);
        Assert.Equal("Shared draft", (string?)change["after"]);
        Assert.Equal(2, await DraftsAsync(host, changeset));
        Assert.Equal("Shared draft", (string?)(await Cs.EntryAsync(host, author, changeset))["fields"]!["bio"]);
        Assert.True((bool)(await Cs.PatchAsync(host, author, changeset, new JsonObject { ["bio"] = "Shared draft" })).Expect(HttpStatusCode.OK).Json["unchanged"]!);

        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        var published = (await host.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("Per N.", (string?)published["name"]);
        Assert.Equal("Shared draft", (string?)published["bio"]);
    }

    [Fact]
    public async Task A_write_of_what_the_changeset_shows_changes_nothing_whatever_the_shared_draft_has()
    {
        await using var host = await Hosts.StartAsync();
        var (article, changeset) = await InvariantWrittenAsync(host);

        foreach (var body in new[]
        {
            new JsonObject { ["set"] = new JsonObject { ["summary"] = null, ["publishedOn"] = "2027-04-01" }, ["changeset"] = changeset },
            new JsonObject { ["unset"] = new JsonArray("summary"), ["changeset"] = changeset },
        })
        {
            var same = (await host.Authoring.PatchJson($"entries/{article}", body)).Expect(HttpStatusCode.OK).Json;
            Assert.True((bool)same["unchanged"]!);
            Assert.Empty(same["changes"]!.AsArray());
        }
        Assert.Equal(1, await DraftsAsync(host, changeset));

        // A change to another part leaves the variant as the changeset shows it.
        var other = (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["summary"] = null, ["publishedOn"] = "2027-05-01" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["publishedOn"], other["changes"]!.AsArray().Select(c => (string?)c!["path"]));
        Assert.Null(other["entry"]!["fields"]!["heading"]);
        Assert.Equal(1, await DraftsAsync(host, changeset));
    }

    [Fact]
    public async Task The_fork_takes_the_shared_drafts_other_fields_and_keeps_every_field_the_write_names()
    {
        await using var host = await Hosts.StartAsync();
        var (article, changeset) = await InvariantWrittenAsync(host);
        var revision = (long)(await Cs.EntryAsync(host, article, changeset))["sys"]!["revision"]!;

        var body = new JsonObject { ["set"] = new JsonObject { ["heading"] = "In the changeset", ["summary"] = null }, ["changeset"] = changeset, ["baseRevision"] = revision };
        var dry = (await host.Authoring.PatchJson($"entries/{article}?dryRun=true", body.DeepClone().AsObject())).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(1, await DraftsAsync(host, changeset));
        var written = (await host.Authoring.PatchJson($"entries/{article}", body)).Expect(HttpStatusCode.OK).Json;
        dry["dryRun"] = false;
        Assert.Equal(dry.ToJsonString(), written.ToJsonString());

        // The summary is as it was shown, and the slug, which the write doesn't name, is the shared draft's.
        Assert.Equal(["heading"], written["changes"]!.AsArray().Select(c => (string?)c!["path"]));
        var fields = (await Cs.EntryAsync(host, article, changeset))["fields"]!;
        Assert.Equal("In the changeset", (string?)fields["heading"]);
        Assert.Null(fields["summary"]);
        Assert.Equal("guide", (string?)fields["slug"]);

        // The summary's view didn't change, so a patch from before the fork still applies to it; the slug's did.
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["slug"] = "other" }, ["changeset"] = changeset, ["baseRevision"] = revision }))
            .Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Late" }, ["changeset"] = changeset, ["baseRevision"] = revision }))
            .Expect(HttpStatusCode.OK);

        // The diff and a preview have what the changeset shows.
        var diff = (await host.Authoring.GetJson($"changesets/{changeset}/diff")).Expect(HttpStatusCode.OK).Json.ToJsonString();
        Assert.Contains("In the changeset", diff, StringComparison.Ordinal);
        Assert.Contains("Late", diff, StringComparison.Ordinal);
        Assert.DoesNotContain("Shared summary", diff, StringComparison.Ordinal);
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: false, changeset);
        var preview = (await host.Query.GetJson($"entries/{article}?site=docs&locale=en", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("In the changeset", (string?)preview["heading"]);
        Assert.Equal("Late", (string?)preview["summary"]);
        Assert.Equal("2027-04-01", (string?)preview["publishedOn"]);
    }

    [Fact]
    public async Task Restoring_a_version_and_a_plan_step_are_compared_with_what_the_changeset_shows()
    {
        await using var host = await Hosts.StartAsync();
        var (article, changeset) = await InvariantWrittenAsync(host);
        (await host.Authoring.PostJson($"entries/{article}/checkpoints", new JsonObject { ["note"] = "Saved" })).Expect(HttpStatusCode.Created);
        var version = (string)(await host.Authoring.GetJson($"entries/{article}/versions?locale=en")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
            .First(v => (string?)v!["locale"] == "en")!["id"]!;
        var restored = (await host.Authoring.PostJson($"entries/{article}/versions/{version}/restore", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)restored["unchanged"]!);
        Assert.Equal("Shared summary", (string?)(await Cs.EntryAsync(host, article, changeset))["fields"]!["summary"]);

        var author = await Entries.CreateAsync(host, Entries.Author("Per", "Shared draft"));
        JsonObject Step(JsonObject fields) => new() { ["set"] = author, ["locale"] = "en", ["fields"] = fields };
        var plan = new JsonObject
        {
            ["plan"] = new JsonObject
            {
                ["version"] = 1,
                ["changeset"] = new JsonObject { ["title"] = "Fill in the author" },
                ["steps"] = new JsonArray(Step(new JsonObject { ["name"] = "Per N." }), Step(new JsonObject { ["bio"] = null }), Step(new JsonObject { ["bio"] = "Shared draft" })),
            },
        };
        var applied = (await host.Authoring.PostJson("plans/apply", plan)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["updated", "unchanged", "updated"], applied["steps"]!.AsArray().Select(s => (string?)s!["outcome"]));
    }

    [Fact]
    public async Task An_unpublished_part_is_compared_with_the_version_it_was_last_published_as()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Per", "Published"));
        (await host.Authoring.PostJson($"entries/{author}/unpublish")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["bio"] = "Shared draft" })).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = "Per N." })).Expect(HttpStatusCode.OK);
        Assert.Equal("Published", (string?)(await Cs.EntryAsync(host, author, changeset))["fields"]!["bio"]);

        Assert.True((bool)(await Cs.PatchAsync(host, author, changeset, new JsonObject { ["bio"] = "Published" })).Expect(HttpStatusCode.OK).Json["unchanged"]!);
        var written = (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["bio"] = "Shared draft" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Published", (string?)Assert.Single(written["changes"]!.AsArray())!["before"]);

        // Undo puts back what the changeset showed.
        var undo = written["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        (await host.Authoring.PatchJson($"entries/{author}", undo)).Expect(HttpStatusCode.OK);
        Assert.Equal("Published", (string?)(await Cs.EntryAsync(host, author, changeset))["fields"]!["bio"]);
    }

    [Fact]
    public async Task The_write_still_meets_edit_leases_and_field_permissions()
    {
        const string Kari = "kari@example.com";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>(),
            configuration: new Dictionary<string, string?> { [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor", ["Aronia:Leases:Blocking"] = "true" });
        var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Kari, Kari, ["content:read", "content:write"], TestContext.Current.CancellationToken));
        var seo = new JsonObject { ["title"] = "Shared", ["noIndex"] = false };
        var (article, changeset) = await InvariantWrittenAsync(host, new JsonObject { ["summary"] = "Shared summary", ["seo"] = seo });
        JsonObject Body(JsonObject set) => new() { ["set"] = set, ["changeset"] = changeset };

        // The shared draft's own value of a field Kari may not change is a change here, so it is refused; what the changeset shows isn't.
        (await kari.PatchJson($"entries/{article}", Body(new JsonObject { ["seo"] = seo.DeepClone() }))).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        var shown = (await Cs.EntryAsync(host, article, changeset))["fields"]!["seo"]!.DeepClone();

        (await host.Authoring.PostJson($"entries/{article}/leases", new JsonObject { ["locale"] = "en", ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await kari.PatchJson($"entries/{article}", Body(new JsonObject { ["summary"] = "Shared summary" }))).Problem(HttpStatusCode.Forbidden, "refused", "draftLeased");
        Assert.Equal(1, await DraftsAsync(host, changeset));
        (await host.Authoring.PostJson($"entries/{article}/leases/release", new JsonObject { ["locale"] = "en", ["changeset"] = changeset })).Expect(HttpStatusCode.OK);

        (await kari.PatchJson($"entries/{article}", Body(new JsonObject { ["summary"] = "Shared summary", ["seo"] = shown.DeepClone() }))).Expect(HttpStatusCode.OK);
        var fields = (await Cs.EntryAsync(host, article, changeset))["fields"]!;
        Assert.Equal("Shared summary", (string?)fields["summary"]);
        Assert.True(JsonNode.DeepEquals(shown, fields["seo"]));
    }

    private static JsonObject Hero(string? key, string headline)
    {
        var hero = new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = headline } };
        if (key is not null)
        {
            hero["key"] = key;
        }
        return hero;
    }

    private static string Keys(JsonNode entry) => string.Join(",", entry["fields"]!["sections"]!.AsArray().Select(i => (string?)i!["key"]));

    /// <summary>An article never published, with two sections and a social object in the shared draft; the changeset has written its invariant part, or nothing.</summary>
    private static async Task<(string Article, string Changeset)> SectionsAsync(AroniaTestHost host, bool written)
    {
        var extra = new JsonObject { ["sections"] = new JsonArray(Hero("a", "A"), Hero("b", "B")), ["social"] = new JsonObject { ["title"] = "T", ["noIndex"] = false } };
        if (written)
        {
            return await InvariantWrittenAsync(host, extra);
        }
        var (author, root) = await Entries.DocsRootAsync(host);
        return (await Entries.CreateAsync(host, Entries.Article("guide", "Shared heading", author, parent: root, extra: extra)), await Cs.CreateAsync(host));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task The_first_write_of_the_shared_drafts_value_is_a_change_and_of_the_shown_one_is_not(bool published)
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        // An entry never published, or a published one whose translation is in the shared draft only.
        var article = published ? root : await Entries.CreateAsync(host, Entries.Article("guide", "Guide", author, parent: root));
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Hjem", ["summary"] = "Norsk", ["slug"] = "hjem" }, "nb")).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host);
        Assert.Null((await Cs.EntryAsync(host, article, changeset, "nb"))["fields"]!["summary"]);

        Assert.True((bool)(await Cs.PatchAsync(host, article, changeset, new JsonObject { ["summary"] = null }, "nb")).Expect(HttpStatusCode.OK).Json["unchanged"]!);
        Assert.Equal(0, await DraftsAsync(host, changeset));

        var written = (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["summary"] = "Norsk" }, "nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("summary", (string?)Assert.Single(written["changes"]!.AsArray())!["path"]);
        Assert.Equal("Hjem", (string?)(await Cs.EntryAsync(host, article, changeset, "nb"))["fields"]!["heading"]);
        Assert.Equal(1, await DraftsAsync(host, changeset));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_list_operation_or_a_nested_path_starts_from_the_shared_drafts_field(bool written)
    {
        await using var host = await Hosts.StartAsync();
        var (article, first) = await SectionsAsync(host, written);
        JsonObject Op(JsonObject op) => new() { ["ops"] = new JsonArray(op) };
        JsonObject Path(string path, JsonNode? value) => new() { ["set"] = new JsonObject { [path] = value } };
        foreach (var (body, field, keys, headline, social) in new[]
        {
            (Op(new JsonObject { ["op"] = "insert", ["path"] = "sections", ["value"] = Hero("c", "C") }), "sections", "a,b,c", "A", "T"),
            (Op(new JsonObject { ["op"] = "insert", ["path"] = "sections", ["after"] = "a", ["value"] = Hero("c", "C") }), "sections", "a,c,b", "A", "T"),
            (Op(new JsonObject { ["op"] = "remove", ["path"] = "sections", ["key"] = "a" }), "sections", "b", "B", "T"),
            (Path("sections[k:a].headline", "A2"), "sections", "a,b", "A2", "T"),
            // The shared draft's own value at the path is a change too: the changeset shows no sections.
            (Path("sections[k:a].headline", "A"), "sections", "a,b", "A", "T"),
            (Path("social.title", "T2"), "social", "a,b", "A", "T2"),
        })
        {
            var changeset = first;
            if (changeset == "")
            {
                changeset = await Cs.CreateAsync(host);
                if (written)
                {
                    (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["publishedOn"] = "2027-04-01" })).Expect(HttpStatusCode.OK);
                }
            }
            first = "";
            body["changeset"] = changeset;
            var dry = (await host.Authoring.PatchJson($"entries/{article}?dryRun=true", body.DeepClone())).Expect(HttpStatusCode.OK).Json;
            var result = (await host.Authoring.PatchJson($"entries/{article}", body)).Expect(HttpStatusCode.OK).Json;
            dry["dryRun"] = false;
            Assert.Equal(dry.ToJsonString(), result.ToJsonString());
            Assert.False((bool)result["unchanged"]!);
            Assert.All(result["changes"]!.AsArray(), c => Assert.StartsWith(field, (string?)c!["path"], StringComparison.Ordinal));
            var entry = await Cs.EntryAsync(host, article, changeset);
            Assert.Equal(keys, Keys(entry));
            Assert.Equal(headline, (string?)entry["fields"]!["sections"]![0]!["fields"]!["headline"]);
            Assert.Equal(social, (string?)entry["fields"]!["social"]!["title"]);

            // Undo puts back what the changeset showed.
            var undo = result["undo"]!["input"]!.DeepClone().AsObject();
            undo.Remove("entry");
            (await host.Authoring.PatchJson($"entries/{article}", undo)).Expect(HttpStatusCode.OK);
            var undone = (await Cs.EntryAsync(host, article, changeset))["fields"]!;
            Assert.True(field == "social" ? undone["social"] is null : undone["sections"]!.AsArray().Count == 0);
        }
    }

    /// <summary>#462: a component list (<c>promos</c>) and a list of plain objects (<c>links</c>), by an operation and set whole.</summary>
    [Theory, InlineData("promos", false), InlineData("promos", true), InlineData("links", false), InlineData("links", true)]
    public async Task Items_of_an_unpublished_page_are_moved_in_a_changeset(string field, bool whole)
    {
        await using var host = await Hosts.StartAsync();
        static JsonObject Promo(string key) => new() { ["key"] = key, ["type"] = "promo", ["fields"] = new JsonObject { ["text"] = key } };
        static JsonObject Link(string key) => new() { ["key"] = key, ["fields"] = new JsonObject { ["label"] = key } };
        JsonArray Items(string first, string second) => field == "links" ? new(Link(first), Link(second)) : new(Promo(first), Promo(second));
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("offers", site: "main", extra: new JsonObject { [field] = Items("a", "b") }));
        async Task<string> OrderAsync(string? changeset) =>
            string.Join(",", (await Cs.EntryAsync(host, page, changeset))["fields"]![field]!.AsArray().Select(i => (string?)i!["key"]));
        (await host.Authoring.PostConfirmed($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host);
        var body = whole
            ? new JsonObject { ["set"] = new JsonObject { [field] = Items("b", "a") } }
            : new JsonObject { ["ops"] = new JsonArray(new JsonObject { ["op"] = "move", ["path"] = field, ["key"] = "b", ["before"] = "a" }) };
        body["changeset"] = changeset;

        var moved = (await host.Authoring.PatchJson($"entries/{page}", body)).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)moved["unchanged"]!);
        Assert.Equal($"{field}#order", (string?)Assert.Single(moved["changes"]!.AsArray())!["path"]);
        Assert.Equal("b,a", await OrderAsync(changeset));
        Assert.Equal("a,b", await OrderAsync(null));
    }

    [Fact]
    public async Task A_list_operation_that_ends_at_what_the_changeset_shows_keeps_that_beside_another_change()
    {
        await using var host = await Hosts.StartAsync();
        var (article, changeset) = await SectionsAsync(host, written: false);
        var ops = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "sections", ["key"] = "a" }, new JsonObject { ["op"] = "remove", ["path"] = "sections", ["key"] = "b" });
        Assert.True((bool)(await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["ops"] = ops.DeepClone(), ["changeset"] = changeset })).Expect(HttpStatusCode.OK).Json["unchanged"]!);
        Assert.Equal(0, await DraftsAsync(host, changeset));

        var written = (await host.Authoring.PatchJson($"entries/{article}",
            new JsonObject { ["ops"] = ops, ["set"] = new JsonObject { ["summary"] = "New" }, ["changeset"] = changeset })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["summary"], written["changes"]!.AsArray().Select(c => (string?)c!["path"]));
        var entry = await Cs.EntryAsync(host, article, changeset);
        Assert.Equal("", Keys(entry));
        Assert.Equal("Shared heading", (string?)entry["fields"]!["heading"]);
    }

    [Theory, InlineData("update"), InlineData("part"), InlineData("plan"), InlineData("shown")]
    public async Task A_keyed_singletons_own_key_is_accepted(string how)
    {
        await using var host = await Hosts.StartAsync();
        JsonArray Items(string label) => new(new JsonObject { ["key"] = "i1", ["type"] = "menuItem", ["fields"] = new JsonObject { ["label"] = label } });
        var menu = await Entries.CreateAsync(host, new JsonObject { ["type"] = "menu", ["site"] = "main", ["fields"] = new JsonObject { ["key"] = "main", ["items"] = Items("Shared") } });
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, menu, changeset, new JsonObject { ["items"] = Items("One") })).Expect(HttpStatusCode.OK);
        var shown = await Cs.EntryAsync(host, menu, changeset);

        switch (how)
        {
            case "part":
                (await host.Authoring.PutJson($"entries/{menu}/parts/invariant",
                    new JsonObject { ["fields"] = new JsonObject { ["key"] = "main" }, ["changeset"] = changeset, ["baseRevision"] = shown["sys"]!["revision"]!.DeepClone() })).Expect(HttpStatusCode.OK);
                break;
            case "plan":
                (await host.Authoring.PostJson("plans/apply", new JsonObject
                {
                    ["plan"] = new JsonObject
                    {
                        ["version"] = 1, ["changeset"] = new JsonObject { ["id"] = changeset, ["title"] = "Menu" },
                        ["steps"] = new JsonArray(new JsonObject { ["set"] = menu, ["locale"] = "en", ["fields"] = new JsonObject { ["key"] = "main", ["items"] = Items("Two") } }),
                    },
                })).Expect(HttpStatusCode.OK);
                break;
            default:
                (await Cs.PatchAsync(host, menu, changeset,
                    new JsonObject { ["key"] = how == "shown" ? shown["fields"]!["key"]?.DeepClone() : "main", ["items"] = Items("Two") })).Expect(HttpStatusCode.OK);
                break;
        }
        if (how != "shown")
        {
            Assert.Equal("main", (string?)(await Cs.EntryAsync(host, menu, changeset))["fields"]!["key"]);
        }
        (await Cs.PatchAsync(host, menu, changeset, new JsonObject { ["key"] = "other" })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task Read_only_fields_come_from_the_shared_draft_and_may_be_sent_back()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAsync(host, Entries.Author("Per"));
        // Written before the field was retired.
        await Database.ExecuteAsync(host, TestDb.Either(
            """UPDATE aronia.drafts SET data = jsonb_set(data, '{nickname}', '"Pelle"'), changed_fields = ARRAY['name', 'nickname'] WHERE entry_id = $1::uuid AND locale = ''""",
            """UPDATE drafts SET data = json_set(data, '$.nickname', 'Pelle'), changed_fields = '["name","nickname"]' WHERE entry_id = $1 AND locale = ''"""), author);
        Assert.Equal("Pelle", (string?)(await Cs.EntryAsync(host, author))["fields"]!["nickname"]);
        (await host.Authoring.PostJson($"entries/{author}/checkpoints", new JsonObject { ["note"] = "Saved" })).Expect(HttpStatusCode.Created);
        var version = (string)(await host.Authoring.GetJson($"entries/{author}/versions")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
            .First(v => v!["locale"] is null || (string?)v["locale"] == "")!["id"]!;

        foreach (var write in new Func<string, Task<Reply>>[]
        {
            c => host.Authoring.PostJson($"entries/{author}/versions/{version}/restore", new JsonObject { ["changeset"] = c }),
            c => Cs.PatchAsync(host, author, c, new JsonObject { ["name"] = "Per N.", ["nickname"] = "Pelle" }),
            c => Cs.PatchAsync(host, author, c, new JsonObject { ["name"] = "Per N.", ["nickname"] = null }),
            c => host.Authoring.PutJson($"entries/{author}/parts/invariant",
                new JsonObject { ["fields"] = new JsonObject { ["name"] = "Per", ["nickname"] = "Pelle" }, ["changeset"] = c, ["baseRevision"] = 0 }),
            c => host.Authoring.PutJson($"entries/{author}/parts/invariant", new JsonObject { ["fields"] = new JsonObject { ["name"] = "Per" }, ["changeset"] = c, ["baseRevision"] = 0 }),
        })
        {
            var changeset = await Cs.CreateAsync(host);
            Assert.False((bool)(await write(changeset)).Expect(HttpStatusCode.OK).Json["unchanged"]!);
            Assert.Equal("Pelle", (string?)(await Cs.EntryAsync(host, author, changeset))["fields"]!["nickname"]);
            (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["nickname"] = "Other" })).Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        }
        var fresh = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, author, fresh, new JsonObject { ["nickname"] = "Other" })).Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        Assert.True((bool)(await Cs.PatchAsync(host, author, fresh, new JsonObject { ["nickname"] = null })).Expect(HttpStatusCode.OK).Json["unchanged"]!);
    }

    [Fact]
    public async Task A_whole_value_written_from_the_shared_draft_keeps_its_items_keys_and_their_read_only_fields()
    {
        await using var host = await Hosts.StartAsync();
        var (article, changeset) = await SectionsAsync(host, written: true);
        await Database.ExecuteAsync(host, """UPDATE aronia.drafts SET data = jsonb_set(data, '{sections,0,fields,kicker}', '"old"') WHERE entry_id = $1::uuid AND locale = 'en' AND changeset_id IS NULL""", article);

        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["sections"] = new JsonArray(Hero(null, "A2"), Hero(null, "B")) })).Expect(HttpStatusCode.OK);
        var entry = await Cs.EntryAsync(host, article, changeset);
        Assert.Equal("a,b", Keys(entry));
        Assert.Equal("old", (string?)entry["fields"]!["sections"]![0]!["fields"]!["kicker"]);

        // As read from the shared draft, the read-only field included; another value of it is refused.
        var other = await Cs.CreateAsync(host);
        var shared = (await Cs.EntryAsync(host, article))["fields"]!["sections"]!;
        var bad = shared.DeepClone();
        bad[0]!["fields"]!["kicker"] = "new";
        (await Cs.PatchAsync(host, article, other, new JsonObject { ["sections"] = bad })).Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        (await Cs.PatchAsync(host, article, other, new JsonObject { ["sections"] = shared.DeepClone() })).Expect(HttpStatusCode.OK);
        Assert.Equal("old", (string?)(await Cs.EntryAsync(host, article, other))["fields"]!["sections"]![0]!["fields"]!["kicker"]);
    }

    [Fact]
    public async Task A_patch_that_names_a_field_by_its_earlier_key_forks_the_part()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAsync(host, Entries.LandingPage("p", "Shared heading", site: "main", extra: new JsonObject { ["summary"] = "Shared summary" }));
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, page, changeset, new JsonObject { ["title"] = "New" })).Expect(HttpStatusCode.OK);
        var fields = (await Cs.EntryAsync(host, page, changeset))["fields"]!;
        Assert.Equal("New", (string?)fields["heading"]);
        Assert.Equal("Shared summary", (string?)fields["summary"]);
        Assert.Equal("p", (string?)fields["slug"]);
    }

    [Fact]
    public async Task A_patch_that_names_a_field_by_its_earlier_key_cant_draft_a_page_the_changeset_unpublishes()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("p", "Live", site: "main"));
        var changeset = await Cs.CreateAsync(host);
        (await host.Authoring.PostJson($"entries/{page}/unpublish", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, page, changeset, new JsonObject { ["title"] = "New" })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal(0, await DraftsAsync(host, changeset));
    }

    [Fact]
    public async Task Markdown_is_compared_with_what_the_changeset_shows()
    {
        await using var host = await Hosts.StartAsync();
        JsonObject Markdown(string text) => new() { ["body"] = new JsonObject { ["$markdown"] = text } };
        var (article, changeset) = await InvariantWrittenAsync(host, new JsonObject { ["summary"] = "S", ["body"] = new JsonObject { ["$markdown"] = "Shared *text*" } });
        var shared = (await Cs.EntryAsync(host, article))["fields"]!["body"]!;

        // Nothing is what the changeset shows, whatever the shared draft has.
        Assert.True((bool)(await Cs.PatchAsync(host, article, changeset, Markdown(""))).Expect(HttpStatusCode.OK).Json["unchanged"]!);
        Assert.False((bool)(await Cs.PatchAsync(host, article, changeset, Markdown("Shared *text*"))).Expect(HttpStatusCode.OK).Json["unchanged"]!);
        Assert.True(JsonNode.DeepEquals(shared, (await Cs.EntryAsync(host, article, changeset))["fields"]!["body"]));
        Assert.True((bool)(await Cs.PatchAsync(host, article, changeset, Markdown("Shared *text*"))).Expect(HttpStatusCode.OK).Json["unchanged"]!);
    }

    private static JsonObject Plan(JsonObject plan, params JsonNode[] steps)
    {
        plan["version"] = 1;
        plan["steps"] = new JsonArray([.. steps.Select(s => s.DeepClone())]);
        return new JsonObject { ["plan"] = plan };
    }

    [Fact]
    public async Task A_plan_that_only_repeats_the_shared_draft_leaves_no_changeset_of_its_own()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAsync(host, Entries.Author("Per", "Shared"));
        var other = await Entries.CreateAsync(host, Entries.Author("Kari", "Shared"));
        JsonObject Step(string entry, string name, string bio) => new() { ["set"] = entry, ["locale"] = "en", ["fields"] = new JsonObject { ["name"] = name, ["bio"] = bio } };
        var changesets = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets");
        var events = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events");
        for (var i = 0; i < 2; i++)
        {
            var again = (await host.Authoring.PostJson("plans/apply", Plan([], Step(author, "Per", "Shared"), Step(other, "Kari", "Shared")))).Expect(HttpStatusCode.OK).Json;
            Assert.Null(again["changeset"]);
            Assert.Equal(["unchanged", "unchanged"], again["steps"]!.AsArray().Select(s => (string?)s!["outcome"]));
        }
        Assert.Equal(changesets, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets"));
        Assert.Equal(events, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events"));
        foreach (var table in new[] { "drafts WHERE changeset_id IS NOT NULL", "draft_documents WHERE layer_id <> '00000000-0000-0000-0000-000000000000'" })
        {
            Assert.Equal(0, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.{table}"));
        }

        // With one other value, the changeset holds every value the plan gives, so publishing it publishes them.
        var mixed = (await host.Authoring.PostJson("plans/apply", Plan([], Step(author, "Per", "Shared"), Step(other, "Kari", "New")))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["updated", "updated"], mixed["steps"]!.AsArray().Select(s => (string?)s!["outcome"]));
        Assert.Equal(4, await DraftsAsync(host, (string)mixed["changeset"]!));

        // A changeset the plan names takes the values once.
        var named = Guid.CreateVersion7().ToString();
        foreach (var outcome in new[] { "updated", "unchanged" })
        {
            var applied = (await host.Authoring.PostJson("plans/apply", Plan(new JsonObject { ["changeset"] = new JsonObject { ["id"] = named, ["title"] = "Named" } }, Step(author, "Per", "Shared")))).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(named, (string?)applied["changeset"]);
            Assert.Equal(outcome, (string?)applied["steps"]![0]!["outcome"]);
        }
    }

    [Fact]
    public async Task A_plan_that_publishes_publishes_the_shared_drafts_values_it_repeats_once()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAsync(host, Entries.Author("Per", "Shared"));
        var plan = Plan(new JsonObject { ["publish"] = true }, new JsonObject { ["set"] = author, ["locale"] = "en", ["fields"] = new JsonObject { ["name"] = "Per", ["bio"] = "Shared" } });
        Assert.True((bool)(await host.Authoring.PostConfirmed("plans/apply", plan)).Expect(HttpStatusCode.OK).Json["published"]!);
        Assert.Equal("Shared", (string?)(await host.Query.GetJson($"entries/{author}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!["bio"]);
        Assert.Null((await host.Authoring.PostJson("plans/apply", plan)).Expect(HttpStatusCode.OK).Json["changeset"]);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task An_agent_that_read_the_shared_draft_changes_its_list_in_the_agents_changeset(bool published)
    {
        const string Kari = "kari@example.com";
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor" });
        var (article, _) = await SectionsAsync(host, written: false);
        if (published)
        {
            (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        }
        var access = host.Services.GetRequiredService<AccessOptions>();
        var token = await host.Executor.ExecuteAsync(new CreateToken { Name = "Claude", Client = "Claude", Agent = true, Scopes = ["content:read", "content:write"] },
            new ExecutionOptions(Actor.ForUser(Kari, access, ["content:read", "content:write"])), TestContext.Current.CancellationToken);
        using var agent = host.CreateAuthoringClient(token.Secret);

        var read = (await agent.GetJson($"entries/{article}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("a,b", Keys(read));
        JsonObject Insert(string key, string after) => new()
        {
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "sections", ["after"] = after, ["value"] = Hero(key, key) }),
        };
        var written = (await agent.PatchJson($"entries/{article}", Insert("c", "a"))).Expect(HttpStatusCode.OK).Json;
        var changeset = (string)written["target"]!["changeset"]!["id"]!;
        Assert.Equal("a,c,b", Keys(await Cs.EntryAsync(host, article, changeset)));
        (await agent.PatchJson($"entries/{article}", Insert("d", "c"))).Expect(HttpStatusCode.OK);
        Assert.Equal("a,c,d,b", Keys(await Cs.EntryAsync(host, article, changeset)));
        Assert.Equal("a,b", Keys(await Cs.EntryAsync(host, article)));
    }

    private static Task<long> DraftsAsync(AroniaTestHost host, string changeset) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE changeset_id = $1", Guid.Parse(changeset));
}
