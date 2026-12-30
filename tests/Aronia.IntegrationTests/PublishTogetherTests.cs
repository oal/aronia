using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>entries.publish</c> with <c>with</c> (docs/spec/06-api.md#publishing-entries-together): several entries from the shared draft in one
/// transaction, judged together, with one confirm token, and problems that say which entry each is about.
/// </summary>
public sealed class PublishTogetherTests
{
    private const string Token = "Aronia-Confirm-Token";

    private static JsonObject With(params string[] entries) => new() { ["with"] = new JsonArray([.. entries.Select(e => (JsonNode)e)]) };

    private static Task<Reply> PublishAsync(HttpClient client, string entry, params string[] with) => client.PostJson($"entries/{entry}/publish", With(with));

    private static List<(string? Entry, string? Code, string? Locale, string? Target)> Errors(JsonNode problem) =>
        [.. problem["errors"]!.AsArray().Select(e => ((string?)e!["entry"], (string?)e["code"], (string?)e["locale"], (string?)e["target"]))];

    private static async Task<bool> IsLiveAsync(AroniaTestHost host, string entry, string locale = "en") =>
        await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1 AND locale = $2", Guid.Parse(entry), locale) > 0;

    [Fact]
    public async Task New_pages_three_levels_deep_go_live_together_and_the_result_and_events_say_what_did()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var section = await Entries.CreateAsync(host, Entries.LandingPage("section", site: "main", parent: home));
        var below = await Entries.CreateAsync(host, Entries.LandingPage("below", site: "main", parent: section));
        var page = await Entries.CreateAsync(host, Entries.LandingPage("page", site: "main", parent: below));

        // One step at a time: each answer names the page above.
        var alone = (await host.Authoring.PostJson($"entries/{page}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "parentNotLive");
        Assert.Equal([(null, "parentNotLive", "en", below)], Errors(alone));
        var two = (await PublishAsync(host.Authoring, page, below)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "parentNotLive");
        Assert.Equal([(below, "parentNotLive", "en", section)], Errors(two));
        Assert.False(await IsLiveAsync(host, below));

        // In any order, and one named twice counts once.
        var result = (await PublishAsync(host.Authoring, page, below, home, section, below, page)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("/section/below/page", (string?)result["published"]!["routes"]![0]!["path"]);
        Assert.False((bool)result["unchanged"]!);
        Assert.Equal([(below, false), (home, true), (section, false)], result["with"]!.AsArray().Select(w => ((string)w!["entry"]!, (bool)w["unchanged"]!)));
        Assert.Equal("/section/below", (string?)result["with"]![0]!["published"]!["routes"]![0]!["path"]);
        Assert.Contains(result["with"]![0]!["changes"]!.AsArray(), c => (string?)c!["path"] == "heading");
        Assert.Null(result["with"]![1]!["published"]);
        foreach (var id in new[] { page, below, section })
        {
            Assert.True(await IsLiveAsync(host, id));
        }
        Assert.Equal(4, await Database.CountEventsAsync(host, "entry.published"));
    }

    [Fact]
    public async Task A_required_entry_goes_live_with_the_one_that_requires_it_and_the_error_names_it()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAsync(host, Entries.Article("home", "Home", author));
        var problem = (await host.Authoring.PostJson($"entries/{article}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredRefNotLive");
        Assert.Equal([(null, "requiredRefNotLive", "en", author)], Errors(problem));

        (await PublishAsync(host.Authoring, article, author)).Expect(HttpStatusCode.OK);
        Assert.True(await IsLiveAsync(host, article));
        // A published page can be named by its address.
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Nora" } })).Expect(HttpStatusCode.OK);
        var byPath = (await PublishAsync(host.Authoring, author, "docs:/en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(article, (string?)byPath["with"]![0]!["entry"]);
        Assert.Contains("badRef", (await PublishAsync(host.Authoring, author, "not a ref")).Body!.ToJsonString(), StringComparison.Ordinal);
        // An empty list is the entry alone, answered in the same way.
        var draft = await Entries.CreateAsync(host, Entries.Article("other", "Other", await Entries.CreateAsync(host, Entries.Author("Ola"))));
        var refused = (await PublishAsync(host.Authoring, draft)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredRefNotLive");
        Assert.Equal(draft, Assert.Single(Errors(refused)).Entry);
        Assert.Empty((await PublishAsync(host.Authoring, article)).Expect(HttpStatusCode.OK).Json["with"]!.AsArray());
        // A result without 'with' is as it was.
        Assert.False((await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK).Json.AsObject().ContainsKey("with"));
    }

    [Fact]
    public async Task A_parent_missing_in_one_language_is_named_with_it()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var child = await Entries.CreateAndPublishAsync(host, Entries.Article("child", "Child", author, parent: root));
        (await host.Authoring.PostJson($"entries/{child}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);

        // The parent has nothing to publish, so it doesn't help.
        var problem = (await PublishAsync(host.Authoring, child, root)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "parentNotLive");
        Assert.Equal([(child, "parentNotLive", "nb", root)], Errors(problem));

        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        (await PublishAsync(host.Authoring, child, root)).Expect(HttpStatusCode.OK);
        Assert.True(await IsLiveAsync(host, child, "nb"));
        Assert.True(await IsLiveAsync(host, root, "nb"));
    }

    [Fact]
    public async Task Locales_are_about_the_entry_and_the_others_publish_all_they_change()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var one = await Entries.CreateAsync(host, Entries.Article("one", "One", author, parent: root));
        var two = await Entries.CreateAsync(host, Entries.Article("two", "Two", author, parent: root));
        foreach (var id in new[] { root, one, two })
        {
            (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        }
        var body = With(root, two);
        body["locales"] = new JsonArray("en");
        (await host.Authoring.PostJson($"entries/{one}/publish", body)).Expect(HttpStatusCode.OK);
        Assert.Equal((true, false, true, true), (await IsLiveAsync(host, one), await IsLiveAsync(host, one, "nb"), await IsLiveAsync(host, two), await IsLiveAsync(host, two, "nb")));

        (await PublishAsync(host.Authoring, one, $"{two}:nb")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task Every_entrys_problems_are_collected_and_nothing_is_published()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var good = await Entries.CreateAsync(host, Entries.LandingPage("good", site: "main", parent: home));
        var empty = await Entries.CreateAsync(host, new JsonObject { ["type"] = "landingPage", ["site"] = "main", ["parent"] = home, ["fields"] = new JsonObject { ["slug"] = "empty", ["publishedOn"] = "2027-03-01" } });
        var wrong = await Entries.CreateAsync(host, Entries.LandingPage("Not A Slug", site: "main", parent: home));
        var gone = Guid.CreateVersion7().ToString();

        var problem = (await PublishAsync(host.Authoring, good, empty, wrong, gone)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
        Assert.Equal([(empty, "requiredMissing"), (wrong, "fieldInvalid"), (gone, "entry")], Errors(problem).Select(e => (e.Entry, e.Code)));
        Assert.False(await IsLiveAsync(host, good));

        // Paths too: two pages under two parents that aren't live, and one below them that says nothing of its own.
        var first = await Entries.CreateAsync(host, Entries.LandingPage("first", site: "main", parent: good));
        var second = await Entries.CreateAsync(host, Entries.LandingPage("second", site: "main", parent: empty));
        var under = await Entries.CreateAsync(host, Entries.LandingPage("under", site: "main", parent: first));
        problem = (await PublishAsync(host.Authoring, under, first, second)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "parentNotLive");
        Assert.Equal([(first, "parentNotLive", "en", good), (second, "parentNotLive", "en", empty)], Errors(problem));
    }

    [Fact]
    public async Task One_token_binds_to_every_entry()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var one = await Entries.CreateAsync(host, Entries.LandingPage("one", site: "main", parent: home));
        var two = await Entries.CreateAsync(host, Entries.LandingPage("two", site: "main", parent: home));

        async Task<string> TokenAsync() => (await host.Authoring.PostJson($"entries/{one}/publish?dryRun=true", With(two))).Expect(HttpStatusCode.OK).Response.Headers.GetValues(Token).Single();
        Task<Reply> ConfirmAsync(string token) => host.Authoring.PostJson($"entries/{one}/publish", With(two), r => r.Headers.Add(Token, token));

        var token = await TokenAsync();
        (await host.Authoring.PatchJson($"entries/{two}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Edited since" } })).Expect(HttpStatusCode.OK);
        (await ConfirmAsync(token)).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        Assert.False(await IsLiveAsync(host, one));
        (await ConfirmAsync(await TokenAsync())).Expect(HttpStatusCode.OK);
        Assert.True(await IsLiveAsync(host, two));
    }

    [Fact]
    public async Task The_token_binds_to_where_each_of_them_is_placed()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var beta = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("beta", site: "main", parent: home));
        var section = await Entries.CreateAsync(host, Entries.LandingPage("section", site: "main", parent: home));
        var page = await Entries.CreateAsync(host, Entries.LandingPage("page", site: "main", parent: section));
        var other = await Entries.CreateAsync(host, Entries.LandingPage("other", site: "main", parent: section));

        async Task<string> TokenAsync() => (await host.Authoring.PostJson($"entries/{page}/publish?dryRun=true", With(section))).Expect(HttpStatusCode.OK).Header(Token)!;
        Task<Reply> ConfirmAsync(string token) => host.Authoring.PostJson($"entries/{page}/publish", With(section), r => r.Headers.Add(Token, token));

        // The new section above the page moves: neither the page's revision nor the section's changes.
        var token = await TokenAsync();
        (await Routes.MoveAsync(host, section, new JsonObject { ["parent"] = beta })).Expect(HttpStatusCode.OK);
        (await ConfirmAsync(token)).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        // A page beside it, which isn't among them, may move.
        token = await TokenAsync();
        (await Routes.MoveAsync(host, other, new JsonObject { ["parent"] = home })).Expect(HttpStatusCode.OK);
        (await ConfirmAsync(token)).Expect(HttpStatusCode.OK);
        Assert.Equal(page, await Routes.EntryAtAsync(host, "/beta/section/page"));
    }

    [Fact]
    public async Task What_needs_an_approval_is_said_of_each_entry_with_its_problems()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Types:0"] = "landingPage" });
        var home = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        var page = await Entries.CreateAsync(host, Entries.LandingPage("Not A Slug", site: "main", parent: home));
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        var problem = (await PublishAsync(host.Authoring, author, home, page)).Problem(HttpStatusCode.Forbidden, "refused", "approvalRequired");
        Assert.Equal([(home, "approvalRequired"), (page, "approvalRequired"), (page, "fieldInvalid")], Errors(problem).Select(e => (e.Entry, e.Code)));
        Assert.False(await IsLiveAsync(host, author));
    }

    [Fact]
    public async Task What_would_break_a_scheduled_changeset_is_refused_together_as_alone()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Launch" })).Expect(HttpStatusCode.Created).Json["id"]!;
        var launch = Entries.LandingPage("launch", site: "main", parent: home);
        launch["changeset"] = changeset;
        await Entries.CreateAsync(host, launch);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);
        var other = await Entries.CreateAsync(host, Entries.LandingPage("other", site: "main", parent: home));
        var taken = await Entries.CreateAsync(host, Entries.LandingPage("launch", site: "main", parent: home));
        (await PublishAsync(host.Authoring, other, taken)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "breaksScheduled");
        Assert.False(await IsLiveAsync(host, other));
    }

    [Fact]
    public async Task A_move_into_a_changeset_notices_a_shared_draft_written_since_it_was_read()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        async Task<long> RevisionAsync() => (await host.Authoring.GetJson($"entries/{home}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
            .Where(d => d!["changeset"] is null).Max(d => (long)d!["revision"]!);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Launch" })).Expect(HttpStatusCode.Created).Json["id"]!;
        Task<Reply> MoveAsync(long read) => host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = home, ["move"] = true, ["baseRevision"] = read });

        var read = await RevisionAsync();
        (await host.Authoring.PatchJson($"entries/{home}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Edited since" } })).Expect(HttpStatusCode.OK);
        var problem = (await MoveAsync(read)).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        Assert.Equal("drafts.list", (string?)problem["fix"]!["operation"]);
        read = await RevisionAsync();
        (await MoveAsync(read)).Expect(HttpStatusCode.OK);
        // Again: it is there already, so nothing is taken from the shared draft.
        (await MoveAsync(read)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = home, ["baseRevision"] = read })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }
}
