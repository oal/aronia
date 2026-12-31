using Aronia.AspNetCore;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Testing;
using Aronia.TestModel;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text.Json.Nodes;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>changesets.removeEntry</c> with <c>move</c> (docs/spec/03-content-model.md#changesets-planned-and-reviewable-changes): what a changeset has of an entry goes back into
/// the shared draft, merged with what is there, and nothing is lost on the way.
/// </summary>
public sealed partial class MoveOutOfChangesetTests
{
    private const string Kari = "kari@example.com";
    private const string Ola = "ola@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(bool blocking = false) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
            ["Aronia:Leases:Blocking"] = blocking ? "true" : "false",
        });

    private static async Task<HttpClient> ClientAsync(AroniaTestHost host, string user) =>
        host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(user, user, ["content:read", "content:write"], Ct));

    private static Task<Reply> MoveOutAsync(AroniaTestHost host, string changeset, string entry, bool dryRun = false, long? baseRevision = null, string[]? parts = null, HttpClient? client = null)
    {
        var body = new JsonObject { ["move"] = true };
        if (baseRevision is { } revision)
        {
            body["baseRevision"] = revision;
        }
        if (parts is not null)
        {
            body["parts"] = new JsonArray([.. parts.Select(p => (JsonNode)p)]);
        }
        return (client ?? host.Authoring).PostJson($"changesets/{changeset}/entries/{entry}/remove{(dryRun ? "?dryRun=true" : "")}", body);
    }

    private static List<(string? Code, string? Path)> Warnings(JsonNode answer) =>
        [.. answer["warnings"]!.AsArray().Select(w => ((string?)w!["code"], (string?)w["path"])).Where(w => w.Item1 != "leasedBy").Order()];

    private static async Task<string?> FieldAsync(AroniaTestHost host, string entry, string field, string? changeset = null, string? locale = null) =>
        (string?)(await Cs.EntryAsync(host, entry, changeset, locale))["fields"]![field];

    private static async Task<List<JsonNode>> DraftsAsync(AroniaTestHost host, string entry) =>
        [.. (await host.Authoring.GetJson($"entries/{entry}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(d => d!)];

    private static async Task<string> ArticleAsync(AroniaTestHost host)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" } })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("walk", "Walk", author, parent: root));
        (await host.Authoring.PostJson($"entries/{article}/locales",
            new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = "tur", ["heading"] = "Tur" } })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        return article;
    }

    private static async Task GoneAsync(AroniaTestHost host, string changeset, string entry) =>
        Assert.DoesNotContain(entry, (await Cs.GetAsync(host, changeset))["entries"]!.AsArray().Select(e => (string?)e!["id"]));

    [Fact]
    public async Task Every_part_moves_and_what_the_shared_draft_changed_elsewhere_stays()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "A long walk", ["publishedOn"] = "2027-04-01" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "En lang tur" }, "nb")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["summary"] = "Up at five" })).Expect(HttpStatusCode.OK);

        // The dry run answers as the call does and changes nothing.
        Assert.Empty(Warnings((await MoveOutAsync(host, changeset, article, dryRun: true)).Expect(HttpStatusCode.OK).Json));
        Assert.Equal("Walk", await FieldAsync(host, article, "heading"));
        Assert.Empty(Warnings((await MoveOutAsync(host, changeset, article)).Expect(HttpStatusCode.OK).Json));

        await GoneAsync(host, changeset, article);
        var shared = await Cs.EntryAsync(host, article);
        Assert.Equal(("A long walk", "Up at five", "2027-04-01"), ((string?)shared["fields"]!["heading"], (string?)shared["fields"]!["summary"], (string?)shared["fields"]!["publishedOn"]));
        Assert.Equal("En lang tur", await FieldAsync(host, article, "heading", locale: "nb"));
        Assert.Equal("Walk", await FieldAsync(host, article, "heading", changeset));
        Assert.True(shared["sys"]!["conflicts"] is null or JsonArray { Count: 0 });

        // The history keeps the changeset's drafts as they were, and the events name both layers.
        Assert.Equal(3, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid AND reason = 'discard' AND note LIKE '%' || $2", article, changeset));
        Assert.Equal(1, await Database.CountEventsAsync(host, "changeset.entryRemoved"));

        // And it publishes as one.
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task One_part_moves_alone()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "A long walk" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "En lang tur" }, "nb")).Expect(HttpStatusCode.OK);

        (await MoveOutAsync(host, changeset, article, parts: ["nb"])).Expect(HttpStatusCode.OK);

        Assert.Equal(("Walk", "En lang tur"), (await FieldAsync(host, article, "heading"), await FieldAsync(host, article, "heading", locale: "nb")));
        Assert.Equal(("A long walk", "Tur"), (await FieldAsync(host, article, "heading", changeset), await FieldAsync(host, article, "heading", changeset, "nb")));
    }

    [Fact]
    public async Task A_field_changed_on_both_sides_is_a_conflict_that_holds_the_changesets_value()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        var changeset = await Cs.CreateAsync(host);
        async Task BothAsync(string mine, string theirs)
        {
            (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = theirs, ["summary"] = "Same" })).Expect(HttpStatusCode.OK);
            (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = mine, ["summary"] = "Same" })).Expect(HttpStatusCode.OK);
        }
        await BothAsync("Shared", "Changeset");

        Assert.Equal([("fieldConflict", "/fields/heading")], Warnings((await MoveOutAsync(host, changeset, article, dryRun: true)).Expect(HttpStatusCode.OK).Json));
        Assert.Equal([("fieldConflict", "/fields/heading")], Warnings((await MoveOutAsync(host, changeset, article)).Expect(HttpStatusCode.OK).Json));

        await GoneAsync(host, changeset, article);
        var shared = await Cs.EntryAsync(host, article);
        Assert.Equal("Shared", (string?)shared["fields"]!["heading"]);
        var marker = Assert.Single(shared["sys"]!["conflicts"]!.AsArray())!;
        Assert.Equal(("heading", "Changeset", "Shared", changeset), ((string?)marker["field"], (string?)marker["theirs"], (string?)marker["mine"], (string?)marker["changeset"]));
        (await host.Authoring.PostJson($"entries/{article}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");

        // A second changeset's value finds the conflict unresolved: there is room for one, so nothing is moved.
        var second = await Cs.CreateAsync(host, "Second");
        (await Cs.PatchAsync(host, article, second, new JsonObject { ["heading"] = "Third" })).Expect(HttpStatusCode.OK);
        (await MoveOutAsync(host, second, article)).Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
        Assert.Equal("Third", await FieldAsync(host, article, "heading", second));

        // Theirs is the changeset's value, and stays in the draft.
        (await host.Authoring.PostJson($"entries/{article}/conflicts", new JsonObject { ["resolutions"] = new JsonArray(new JsonObject { ["field"] = "heading", ["take"] = "theirs" }) })).Expect(HttpStatusCode.OK);
        shared = await Cs.EntryAsync(host, article);
        Assert.Equal("Changeset", (string?)shared["fields"]!["heading"]);
        Assert.True(shared["sys"]!["conflicts"] is null or JsonArray { Count: 0 });

        // Mine keeps the shared draft's.
        (await MoveOutAsync(host, second, article)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/conflicts", new JsonObject { ["resolutions"] = new JsonArray(new JsonObject { ["field"] = "heading", ["take"] = "mine" }) })).Expect(HttpStatusCode.OK);
        Assert.Equal("Changeset", await FieldAsync(host, article, "heading"));
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task What_was_published_since_is_the_base_and_its_conflicts_come_along()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "Changeset", ["summary"] = "Kept" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Published since", ["editorNote"] = "Live" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);

        Assert.Empty(Warnings((await MoveOutAsync(host, changeset, article)).Expect(HttpStatusCode.OK).Json));

        var shared = await Cs.EntryAsync(host, article);
        Assert.Equal(("Changeset", "Kept", "Live"), ((string?)shared["fields"]!["heading"], (string?)shared["fields"]!["summary"], (string?)shared["fields"]!["editorNote"]));
        // The publish's own marker: its other side is what is published.
        var marker = Assert.Single(shared["sys"]!["conflicts"]!.AsArray())!;
        Assert.Equal(("heading", "Published since", null), ((string?)marker["field"], (string?)marker["theirs"], (string?)marker["changeset"]));
    }

    [Fact]
    public async Task Drafts_written_since_they_were_read_stay_where_they_are()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "One" })).Expect(HttpStatusCode.OK);
        var read = (await DraftsAsync(host, article)).Where(d => (string?)d["changeset"]?["id"] == changeset).Max(d => (long)d["revision"]!);
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "Two" })).Expect(HttpStatusCode.OK);

        (await MoveOutAsync(host, changeset, article, baseRevision: read)).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        Assert.Equal(("Two", "Walk"), (await FieldAsync(host, article, "heading", changeset), await FieldAsync(host, article, "heading")));
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{article}/remove", new JsonObject { ["baseRevision"] = read })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task An_entry_created_in_the_changeset_becomes_one_of_the_shared_draft_in_its_place()
    {
        await using var host = await StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "first", "last");
        var changeset = await Cs.CreateAsync(host);
        var page = await Entries.CreateAsync(host, Entries.LandingPage("between", "Between", "main", root).With("changeset", changeset).With("after", pages[0]));
        var child = await Entries.CreateAsync(host, Entries.LandingPage("child", "Child", "main", page).With("changeset", changeset));
        (await host.Authoring.PostJson($"entries/{page}/visibility", new JsonObject { ["visibility"] = new JsonArray("members"), ["changeset"] = changeset })).Expect(HttpStatusCode.OK);

        // What it needs has to be there first: the child can't be under a page only the changeset has.
        var refused = (await MoveOutAsync(host, changeset, child, dryRun: true)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "createdInChangeset");
        Assert.Equal([page], JsonAssert.Strings(refused["entries"]));

        // The page goes though the child is still under it in the changeset.
        Assert.Empty(Warnings((await MoveOutAsync(host, changeset, page)).Expect(HttpStatusCode.OK).Json));
        var shared = await Cs.EntryAsync(host, page);
        Assert.Equal(("Between", root), ((string?)shared["fields"]!["heading"], (string?)shared["sys"]!["parent"]));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1::uuid AND visibility LIKE '%members%' AND created_in IS NULL", page));
        var tree = (await host.Authoring.GetJson($"sites/main/tree?root={root}&depth=1&limit=50")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([pages[0], page, pages[1]], tree["items"]!.AsArray().Select(i => (string?)i!["id"]).Where(id => id != root));
        Assert.Equal(page, (string?)(await Cs.EntryAsync(host, child, changeset))["sys"]!["parent"]);

        // Then the child, and both publish from the shared draft.
        (await MoveOutAsync(host, changeset, child)).Expect(HttpStatusCode.OK);
        JsonAssert.Empty((await Cs.GetAsync(host, changeset))["entries"]);
        (await host.Authoring.PostJson($"entries/{page}/publish", new JsonObject { ["with"] = new JsonArray(child) })).Expect(HttpStatusCode.OK);
        Assert.Equal("published", (string?)(await Cs.EntryAsync(host, child))["sys"]!["status"]);
    }

    [Fact]
    public async Task A_reference_to_an_entry_only_the_changeset_has_is_named_and_one_from_there_may_stay()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        var changeset = await Cs.CreateAsync(host);
        var tag = await Entries.CreateAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Ridge" }, ["changeset"] = changeset });
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["tags"] = new JsonArray(tag) })).Expect(HttpStatusCode.OK);

        var refused = (await MoveOutAsync(host, changeset, article)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "createdInChangeset");
        Assert.Equal([tag], JsonAssert.Strings(refused["entries"]));
        Assert.Equal(("/fields/tags/0", tag), ((string?)refused["errors"]![0]!["pointer"], (string?)refused["errors"]![0]!["target"]));

        // Referred to from the changeset, the tag may go first, where throwing it away is refused.
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{tag}/remove")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");
        (await MoveOutAsync(host, changeset, tag)).Expect(HttpStatusCode.OK);
        (await MoveOutAsync(host, changeset, article)).Expect(HttpStatusCode.OK);
        Assert.Equal("Ridge", await FieldAsync(host, tag, "label"));
        (await host.Authoring.PostJson($"entries/{article}/publish", new JsonObject { ["with"] = new JsonArray(tag) })).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_published_pages_move_and_wider_visibility_are_left_out_and_an_unpublished_ones_go_along()
    {
        await using var host = await StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "first", "second");
        var draft = await Entries.CreateAsync(host, Entries.LandingPage("draft", "Draft", "main", root));
        var changeset = await Cs.CreateAsync(host);
        // The published page is for members, and the changeset opens it to everyone.
        (await host.Authoring.PostJson($"entries/{pages[0]}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        foreach (var (entry, visibility) in ((string, string)[])[(pages[0], "public"), (draft, "members")])
        {
            (await Routes.MoveAsync(host, entry, new JsonObject { ["parent"] = pages[1], ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostConfirmed($"entries/{entry}/visibility", new JsonObject { ["visibility"] = new JsonArray(visibility), ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
            (await Cs.PatchAsync(host, entry, changeset, new JsonObject { ["summary"] = "Edited" })).Expect(HttpStatusCode.OK);
        }

        Assert.Equal([("changeLeftOut", "/changes/move"), ("changeLeftOut", "/changes/visibility")],
            Warnings((await MoveOutAsync(host, changeset, pages[0], dryRun: true)).Expect(HttpStatusCode.OK).Json));
        Assert.Equal(2, Warnings((await MoveOutAsync(host, changeset, pages[0])).Expect(HttpStatusCode.OK).Json).Count);
        Assert.Empty(Warnings((await MoveOutAsync(host, changeset, draft)).Expect(HttpStatusCode.OK).Json));

        // The published page stays where it is, and the text is in the shared draft.
        Assert.Equal(("Edited", root), (await FieldAsync(host, pages[0], "summary"), (string?)(await Cs.EntryAsync(host, pages[0]))["sys"]!["parent"]));
        Assert.Equal(("Edited", pages[1]), (await FieldAsync(host, draft, "summary"), (string?)(await Cs.EntryAsync(host, draft))["sys"]!["parent"]));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1::uuid AND visibility LIKE '%members%'", draft));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1::uuid AND visibility LIKE '%members%'", pages[0]));
        JsonAssert.Empty((await Cs.GetAsync(host, changeset))["entries"]);
    }

    [Fact]
    public async Task The_work_stays_its_writers_and_another_changeset_with_the_entry_keeps_its_own()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        var (first, second) = (await Cs.CreateAsync(host), await Cs.CreateAsync(host, "Second"));
        var (kari, ola) = (await ClientAsync(host, Kari), await ClientAsync(host, Ola));
        (await kari.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Kari's" }, ["changeset"] = first })).Expect(HttpStatusCode.OK);
        (await ola.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Ola's" }, ["changeset"] = second })).Expect(HttpStatusCode.OK);

        (await MoveOutAsync(host, first, article, client: ola)).Expect(HttpStatusCode.OK);

        Assert.Equal(("Kari's", "Ola's"), (await FieldAsync(host, article, "heading"), await FieldAsync(host, article, "heading", second)));
        async Task<bool> EditsAsync(HttpClient client) => (await client.GetJson("entries?editedBy=me&status=changed&limit=50")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Any(i => (string?)i!["id"] == article);
        Assert.True(await EditsAsync(kari));
    }

    [Fact]
    public async Task Leases_count_in_both_layers()
    {
        await using var host = await StartAsync(blocking: true);
        var article = await ArticleAsync(host);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "Moved" })).Expect(HttpStatusCode.OK);
        var kari = await ClientAsync(host, Kari);
        foreach (var layer in (string?[])[changeset, null])
        {
            var lease = new JsonObject { ["locale"] = "en", ["changeset"] = layer };
            (await kari.PostJson($"entries/{article}/leases", lease.DeepClone())).Expect(HttpStatusCode.OK);
            (await MoveOutAsync(host, changeset, article)).Problem(HttpStatusCode.Forbidden, "refused", "draftLeased");
            (await kari.PostJson($"entries/{article}/leases/release", lease)).Expect(HttpStatusCode.OK);
        }
        (await MoveOutAsync(host, changeset, article)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_deleted_entry_and_part_of_a_created_one_are_refused()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "Changeset" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"entries/{article}/delete")).Expect(HttpStatusCode.OK);
        (await MoveOutAsync(host, changeset, article)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "entryDeleted");

        var author = await Entries.CreateAsync(host, Entries.Author("New", "Bio").With("changeset", changeset));
        (await MoveOutAsync(host, changeset, author, parts: ["en"])).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await MoveOutAsync(host, changeset, author, parts: ["invariant"])).Expect(HttpStatusCode.OK);
        Assert.Equal(("New", "Bio"), (await FieldAsync(host, author, "name"), await FieldAsync(host, author, "bio")));
    }

    [Fact]
    public async Task A_scheduled_changeset_refuses_until_it_is_unscheduled()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "Later" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(1).ToString("O") })).Expect(HttpStatusCode.OK);
        (await MoveOutAsync(host, changeset, article)).Problem(HttpStatusCode.Conflict, "conflict", "changesetNotOpen");
        (await host.Authoring.PostJson($"changesets/{changeset}/unschedule")).Expect(HttpStatusCode.OK);
        (await MoveOutAsync(host, changeset, article)).Expect(HttpStatusCode.OK);
        Assert.Equal("Later", await FieldAsync(host, article, "heading"));
    }
}
