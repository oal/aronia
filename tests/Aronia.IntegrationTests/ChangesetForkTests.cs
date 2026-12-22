using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// A changeset's first write to a part forks it (from the published version, or the shared draft of a part not published), and
/// a write is compared before anything is forked: with the shared draft while the changeset drafts no part of the entry, then
/// with what the changeset shows. The same values change nothing. An author's name and handle are in its invariant part, its
/// bio in its variants.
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

        var same = (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = "Per", ["handle"] = "Shared draft" })).Expect(HttpStatusCode.OK).Json;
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
        // While the changeset has written nothing, a write is compared with the shared draft.
        Assert.True((bool)(await Cs.PatchAsync(host, author, changeset, new JsonObject { ["bio"] = "Shared draft" })).Expect(HttpStatusCode.OK).Json["unchanged"]!);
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
                ["title"] = "Fill in the author",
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

    private static Task<long> DraftsAsync(AroniaTestHost host, string changeset) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE changeset_id = $1", Guid.Parse(changeset));
}
