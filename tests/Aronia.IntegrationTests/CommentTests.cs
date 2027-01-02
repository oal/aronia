using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations.Changesets;
using Aronia.Operations;
using Aronia.TestStorage;
using Aronia.Operations.Comments;
using Aronia.Storage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

internal static class Comments
{
    public static async Task<JsonObject> CreateAsync(AroniaTestHost host, string entry, string body = "Shorter, please.", JsonObject? anchor = null, HttpClient? client = null)
    {
        var input = new JsonObject { ["entry"] = entry, ["body"] = body };
        foreach (var (key, value) in anchor ?? [])
        {
            input[key] = value?.DeepClone();
        }
        return (await (client ?? host.Authoring).PostJson("comments", input)).Expect(HttpStatusCode.Created).Json;
    }

    public static async Task<JsonObject> ListAsync(AroniaTestHost host, string query = "", HttpClient? client = null) =>
        (await AskAsync(host, query, client)).Expect(HttpStatusCode.OK).Json;

    /// <summary>comments.list with its input written as a query, a name repeated for each item of a list.</summary>
    public static Task<Reply> AskAsync(AroniaTestHost host, string query = "", HttpClient? client = null)
    {
        var input = new JsonObject();
        foreach (var (name, values) in Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query))
        {
            input[name] = name is "ids" or "entries" ? new JsonArray([.. values.Select(v => (JsonNode?)v)]) : name == "limit" ? int.Parse(values.ToString(), System.Globalization.CultureInfo.InvariantCulture) : values.ToString();
        }
        return (client ?? host.Authoring).PostJson("comments/list", input);
    }

    public static async Task<JsonObject> GetAsync(AroniaTestHost host, string id, string query = "") =>
        Assert.Single((await ListAsync(host, $"?state=all&ids={id}{query}"))["items"]!.AsArray())!.AsObject();

    public static List<string> Ids(JsonObject list) => [.. list["items"]!.AsArray().Select(i => (string)i!["id"]!)];

    public static async Task<string> FixAsync(AroniaTestHost host, string comment, string changeset)
    {
        (await host.Authoring.PostJson($"comments/{comment}/fixed", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        return comment;
    }

    public static HttpClient AgentOf(AroniaTestHost host, string client = "claude")
    {
        var agent = host.CreateAuthoringClient();
        agent.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        agent.DefaultRequestHeaders.Add("Aronia-Client", client);
        return agent;
    }
}

/// <summary>Comments on content (docs/spec/15-comments.md): what they are about, what publishing and abandoning do to them, and what they never touch.</summary>
public sealed class CommentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Hero(string key, string headline) => new() { ["type"] = "hero", ["key"] = key, ["fields"] = new JsonObject { ["headline"] = headline } };

    private static JsonObject Doc(params JsonNode[] blocks) => new() { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray(blocks) };

    private static JsonObject Paragraph(params string[] runs) =>
        new() { ["type"] = "paragraph", ["content"] = new JsonArray([.. runs.Select((r, i) => (JsonNode)(i % 2 == 0
            ? new JsonObject { ["type"] = "text", ["text"] = r }
            : new JsonObject { ["type"] = "text", ["text"] = r, ["marks"] = new JsonArray(new JsonObject { ["type"] = "bold" }) }))]) };

    private static JsonObject Embedded(string key, string headline) => new()
    {
        ["type"] = "component",
        ["attrs"] = new JsonObject { ["key"] = key, ["componentType"] = "hero", ["fields"] = new JsonObject { ["headline"] = headline } },
    };

    [Fact]
    public async Task A_comment_is_written_answered_resolved_and_opened_again()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");

        var created = await Comments.CreateAsync(host, pages[0], " It is summer now. ", new() { ["path"] = "heading", ["quote"] = "Heading", ["after"] = " a" });
        var id = (string)created["id"]!;
        Assert.Equal(("It is summer now.", "open", false, true, false), ((string)created["body"]!, (string)created["state"]!, (bool)created["textChanged"]!, (bool)created["mayDelete"]!, (bool)created["agent"]!));
        Assert.Equal((pages[0], "landingPage", "main", "Heading a", "/a"), ((string)created["entry"]!["id"]!, (string)created["entry"]!["type"]!, (string)created["entry"]!["site"]!,
            (string)created["entry"]!["title"]!, (string)created["entry"]!["address"]!));
        Assert.Equal(("heading", "Heading", " a"), ((string)created["anchor"]!["path"]!, (string)created["anchor"]!["quote"]!, (string)created["anchor"]!["after"]!));

        var answered = (await host.Authoring.PostJson($"comments/{id}/replies", new JsonObject { ["body"] = "Until when?" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Until when?", (string?)Assert.Single(answered["replies"]!.AsArray())!["body"]);
        var resolved = (await host.Authoring.PostJson($"comments/{id}/resolve")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("resolved", (string?)resolved["state"]);
        Assert.NotNull(resolved["resolvedBy"]);
        Assert.Empty(Comments.Ids(await Comments.ListAsync(host)));
        Assert.Equal([id], Comments.Ids(await Comments.ListAsync(host, "?state=resolved")));
        // Again changes nothing, and says nothing.
        Assert.Equal((string?)resolved["resolvedAt"], (string?)(await host.Authoring.PostJson($"comments/{id}/resolve")).Expect(HttpStatusCode.OK).Json["resolvedAt"]);
        Assert.Equal(1, await Database.CountEventsAsync(host, "comment.resolved"));
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        (await host.Authoring.PostJson($"comments/{id}/replies", new JsonObject { ["body"] = "Thanks." })).Expect(HttpStatusCode.OK);

        var reopened = (await host.Authoring.PostJson($"comments/{id}/reopen")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("open", null, null), ((string?)reopened["state"], reopened["resolvedBy"], reopened["resolvedAt"]));
        Assert.Equal(["Until when?", "Thanks."], reopened["replies"]!.AsArray().Select(r => (string?)r!["body"]));

        // No event has a word of it, and each says where the comment is.
        foreach (var type in new[] { "comment.created", "comment.replied", "comment.resolved", "comment.reopened" })
        {
            var payload = (await Database.ScalarTextAsync(host, "SELECT payload::text FROM aronia.events WHERE type = $1 LIMIT 1", type))!;
            Assert.Equal((id, "landingPage", "main", "heading"), ((string)JsonNode.Parse(payload)!["comment"]!, (string)JsonNode.Parse(payload)!["type"]!, (string)JsonNode.Parse(payload)!["site"]!,
                (string)JsonNode.Parse(payload)!["path"]!));
            Assert.All(new[] { "summer", "Until", "Thanks", "Heading" }, word => Assert.DoesNotContain(word, payload, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_list_keeps_an_entrys_comments_together_pages_through_them_and_narrows()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b");
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var written = new List<(string Entry, string Id)>();
        for (var i = 0; i < 3; i++)
        {
            foreach (var entry in new[] { pages[1], author, pages[0] })
            {
                written.Add((entry, (string)(await Comments.CreateAsync(host, entry, $"Comment {i}"))["id"]!));
                host.Clock.Advance(TimeSpan.FromSeconds(1));
            }
        }
        var expected = written.GroupBy(w => w.Entry).OrderBy(g => g.Key, StringComparer.Ordinal).SelectMany(g => g.Select(w => w.Id)).ToList();

        var all = new List<string>();
        string? next = null;
        do
        {
            var page = await Comments.ListAsync(host, "?limit=2" + (next is null ? "" : "&cursor=" + Uri.EscapeDataString(next)));
            Assert.Equal(9, (int)page["total"]!);
            all.AddRange(Comments.Ids(page));
            next = (string?)page["next"];
        }
        while (next is not null);
        Assert.Equal(expected, all);

        Assert.Equal(3, (int)(await Comments.ListAsync(host, "?entries=" + author))["total"]!);
        // A site's list has the shared entries its pages show.
        Assert.Equal(9, (int)(await Comments.ListAsync(host, "?site=main"))["total"]!);
        Assert.Equal(3, (int)(await Comments.ListAsync(host, "?site=docs"))["total"]!);
        Assert.Equal(written.Take(2).Select(w => w.Id).Order(), Comments.Ids(await Comments.ListAsync(host, $"?ids={written[0].Id}&ids={written[1].Id}&ids={Guid.CreateVersion7()}")).Order());
        (await Comments.AskAsync(host, "?site=nowhere")).Problem(HttpStatusCode.NotFound, "not_found", "site");
        (await Comments.AskAsync(host, "?cursor=x")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        (await Comments.AskAsync(host, "?state=closed")).Expect(HttpStatusCode.BadRequest);

        // However many entries a page is about, it takes as many statements.
        var one = await Database.StatementsAsync(host, () => Comments.ListAsync(host, "?entries=" + author));
        Assert.InRange(await Database.StatementsAsync(host, () => Comments.ListAsync(host)), 1, one + 1);
    }

    private static async Task<(string Fixed, string Waiting)> FixedAsync(AroniaTestHost host, string entry, string changeset)
    {
        var other = await Cs.CreateAsync(host, "Another");
        return (await Comments.FixAsync(host, (string)(await Comments.CreateAsync(host, entry))["id"]!, changeset),
            await Comments.FixAsync(host, (string)(await Comments.CreateAsync(host, entry))["id"]!, other));
    }

    [Theory]
    [InlineData("publish")]
    [InlineData("due")]
    [InlineData("together")]
    [InlineData("plan")]
    public async Task Publishing_a_changeset_resolves_what_is_fixed_in_it_whichever_way_it_is_published(string way)
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b", "c");
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, pages[0], changeset, new JsonObject { ["heading"] = "New" })).Expect(HttpStatusCode.OK);
        // The fix is in another entry than the comment's.
        var (done, waiting) = await FixedAsync(host, pages[1], changeset);
        Assert.Equal(changeset, (string?)(await Comments.GetAsync(host, done))["fixedIn"]!["changeset"]);

        switch (way)
        {
            case "publish":
                (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
                break;
            case "plan":
                var plan = JsonNode.Parse($$"""
                    { "version": 1, "namespace": "4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b31", "changeset": { "id": "{{changeset}}", "title": "An import" },
                      "steps": [ { "create": "author", "key": "ada", "fields": { "name": "Ada" } } ], "publish": true }
                    """);
                (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK);
                break;
            default:
                var at = host.Clock.GetUtcNow().AddHours(1).ToString("O");
                (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = at })).Expect(HttpStatusCode.OK);
                if (way == "together")
                {
                    // A page that ends at the moment the changeset is due: both are one transaction's.
                    (await host.Authoring.PostJson($"entries/{pages[2]}/publish-until", new JsonObject { ["publishUntil"] = at })).Expect(HttpStatusCode.OK);
                }
                host.Clock.Advance(TimeSpan.FromHours(1));
                await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct);
                break;
        }

        Assert.Equal("published", (string?)(await Cs.GetAsync(host, changeset))["state"]);
        var resolved = await Comments.GetAsync(host, done);
        Assert.Equal(("resolved", changeset, "published"), ((string?)resolved["state"], (string?)resolved["fixedIn"]!["changeset"], (string?)resolved["fixedIn"]!["state"]));
        Assert.NotNull(resolved["resolvedBy"]);
        Assert.Equal("open", (string?)(await Comments.GetAsync(host, waiting))["state"]);
        var payload = JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT payload::text FROM aronia.events WHERE type = 'comment.resolved'"))!)!;
        Assert.Equal((done, changeset), ((string?)payload["comment"], (string?)payload["changeset"]));
        // In the publish's own transaction.
        if (!SqliteTestStorage.Selected)
        {
            if (way == "together")
            {
                Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(DISTINCT tx_id) FROM aronia.events WHERE type IN ('comment.resolved', 'entry.unpublished')"));
            }
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(DISTINCT tx_id) FROM aronia.events WHERE type IN ('comment.resolved', 'changeset.published') AND (changeset_id IS NULL OR changeset_id = $1)",
                Guid.Parse(changeset)));
        }
        (await host.Authoring.PostJson($"comments/{waiting}/fixed", new JsonObject { ["changeset"] = changeset })).Problem(HttpStatusCode.Conflict, "conflict", "changesetNotOpen");
        (await host.Authoring.PostJson($"comments/{done}/fixed", new JsonObject { ["changeset"] = await Cs.CreateAsync(host) })).Problem(HttpStatusCode.Conflict, "conflict", "commentResolved");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_publish_that_fails_resolves_nothing(bool due)
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, pages[0], changeset, new JsonObject { ["heading"] = "Fine for now" })).Expect(HttpStatusCode.OK);
        var (done, _) = await FixedAsync(host, pages[0], changeset);
        if (due)
        {
            (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);
        }
        await Database.ExecuteAsync(host, "UPDATE aronia.drafts SET data = jsonb_set(data, '{heading}', to_jsonb(repeat('x', 100))) WHERE changeset_id = $1", Guid.Parse(changeset));
        if (due)
        {
            host.Clock.Advance(TimeSpan.FromHours(1));
            await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct);
            Assert.Equal("failed", (string?)(await Cs.GetAsync(host, changeset))["state"]);
        }
        else
        {
            Assert.NotEqual(HttpStatusCode.OK, (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Status);
        }
        var comment = await Comments.GetAsync(host, done);
        Assert.Equal(("open", changeset), ((string?)comment["state"], (string?)comment["fixedIn"]!["changeset"]));
        Assert.Equal(0, await Database.CountEventsAsync(host, "comment.resolved"));
    }

    [Fact]
    public async Task Abandoning_a_changeset_takes_its_marks_away_and_a_later_mark_replaces_an_earlier_one()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var (first, second) = (await Cs.CreateAsync(host, "First"), await Cs.CreateAsync(host, "Second"));
        (await Cs.PatchAsync(host, pages[0], first, new JsonObject { ["heading"] = "New" })).Expect(HttpStatusCode.OK);
        var (done, _) = await FixedAsync(host, pages[0], first);
        var moved = await Comments.FixAsync(host, await Comments.FixAsync(host, (string)(await Comments.CreateAsync(host, pages[0]))["id"]!, first), second);
        Assert.Equal([done], Comments.Ids(await Comments.ListAsync(host, "?fixedIn=" + first)));

        (await host.Authoring.PostConfirmed($"changesets/{first}/abandon")).Expect(HttpStatusCode.OK);
        var open = await Comments.GetAsync(host, done);
        Assert.Equal(("open", null), ((string?)open["state"], open["fixedIn"]));
        Assert.Equal(second, (string?)(await Comments.GetAsync(host, moved))["fixedIn"]!["changeset"]);

        // A person takes a mark away by reopening, and resolving leaves none.
        Assert.Null((await host.Authoring.PostJson($"comments/{moved}/reopen")).Expect(HttpStatusCode.OK).Json["fixedIn"]);
        await Comments.FixAsync(host, moved, second);
        Assert.Null((await host.Authoring.PostJson($"comments/{moved}/resolve")).Expect(HttpStatusCode.OK).Json["fixedIn"]);
    }

    /// <summary>Everything a comment leaves as it is: content, changesets and what is derived from them. Not the events, runs and idempotency keys.</summary>
    private static async Task<Dictionary<string, string>> ContentAsync(AroniaTestHost host)
    {
        var state = new Dictionary<string, string>();
        foreach (var table in new[] { "entries", "parts", "versions", "drafts", "draft_places", "draft_leases", "presence", "published_documents", "draft_documents", "placements", "routes", "draft_routes",
                     "changesets", "changes", "changeset_reviews", "changeset_authors", "search_documents", "draft_search_documents", "reference_index", "entry_find_keys", "sync_entries" })
        {
            var columns = SqliteTestStorage.Selected ? await ColumnsAsync(host, table) : "t::text";
            state[table] = await Database.ScalarTextAsync(host, $"SELECT string_agg(x, '|' ORDER BY x) FROM (SELECT {columns} AS x FROM aronia.{table} t) rows") ?? "";
        }
        return state;
    }

    private static async Task<string> ColumnsAsync(AroniaTestHost host, string table) =>
        (await Database.ScalarTextAsync(host, $"SELECT group_concat('coalesce(' || name || ', '''')', ' || '','' || ') FROM pragma_table_info('{table}')"))!;

    [Fact]
    public async Task Comments_change_nothing_of_the_content_and_stop_for_nobody()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, pages[0], changeset, new JsonObject { ["heading"] = "New" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, pages[0], null, new JsonObject { ["summary"] = "Drafted" })).Expect(HttpStatusCode.OK);
        // Approved: a write into it would drop that.
        await Database.ExecuteAsync(host, "UPDATE aronia.changesets SET state = 'approved' WHERE id = $1", Guid.Parse(changeset));
        using (var other = Comments.AgentOf(host, "somebody"))
        {
            (await other.PostJson($"entries/{pages[0]}/leases", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        }
        await host.Services.GetRequiredService<Search.SearchIndexer>().RunAsync(Ct);
        var before = await ContentAsync(host);
        Assert.NotEqual("", before["changesets"]);
        var hash = (string?)(await Cs.GetAsync(host, changeset))["contentHash"];
        var document = (await host.Query.GetJson("sites/main/resolve?path=/a")).Json.ToJsonString();

        var comment = (string)(await Comments.CreateAsync(host, pages[0], anchor: new() { ["path"] = "heading", ["quote"] = "Heading" }))["id"]!;
        (await host.Authoring.PostJson($"comments/{comment}/replies", new JsonObject { ["body"] = "Yes." })).Expect(HttpStatusCode.OK);
        await Comments.FixAsync(host, comment, changeset);
        (await host.Authoring.PostJson($"comments/{comment}/resolve")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"comments/{comment}/reopen")).Expect(HttpStatusCode.OK);
        await host.Services.GetRequiredService<Search.SearchIndexer>().RunAsync(Ct);

        var after = await ContentAsync(host);
        Assert.All(before.Keys, table => Assert.True(before[table] == after[table], table));
        Assert.Equal(hash, (string?)(await Cs.GetAsync(host, changeset))["contentHash"]);
        Assert.Equal(document, (await host.Query.GetJson("sites/main/resolve?path=/a")).Json.ToJsonString());
        Assert.Equal(0, await Database.ScalarAsync(host, SqliteTestStorage.Selected
            ? "SELECT count(*) FROM events WHERE type LIKE 'comment.%' AND json_array_length(cache_tags) > 0"
            : "SELECT count(*) FROM aronia.events WHERE type LIKE 'comment.%' AND cardinality(cache_tags) > 0"));
        (await host.Authoring.PostConfirmed($"comments/{comment}/delete")).Expect(HttpStatusCode.OK);
        after = await ContentAsync(host);
        Assert.All(before.Keys, table => Assert.True(before[table] == after[table], table));
    }

    [Fact]
    public async Task A_comment_makes_no_preview_read_its_page_again()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        await host.WaitForEventsAsync(Ct);
        var storage = host.Services.GetRequiredService<IStorage>();
        async Task<StackEvents> ReadAsync(string? since)
        {
            await using var session = await storage.BeginReadAsync(Ct);
            return await session.Platform.GetStackEventsAsync([], since, Ct);
        }

        var start = await ReadAsync(null);
        await Comments.CreateAsync(host, pages[0]);
        Assert.False((await ReadAsync(start.Cursor)).Changed);
        (await Cs.PatchAsync(host, pages[0], null, new JsonObject { ["heading"] = "New" })).Expect(HttpStatusCode.OK);
        Assert.True((await ReadAsync(start.Cursor)).Changed);
    }

    [Fact]
    public async Task A_comment_says_when_the_words_it_quotes_are_gone()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("a", "Welcome to spring", author, parent: root, extra: new()
        {
            ["summary"] = "one fish, two fish",
            ["body"] = Doc(Paragraph("Open in ", "spring", " only."), Paragraph("Closed in winter.")),
            ["sections"] = new JsonArray(Hero("h1", "First hero"), Hero("h2", "Second hero")),
        }));
        async Task<string> OnAsync(string path, string? quote, string? before = null, string? after = null) =>
            (string)(await Comments.CreateAsync(host, article, anchor: new() { ["locale"] = "en", ["path"] = path, ["quote"] = quote, ["before"] = before, ["after"] = after }))["id"]!;
        var heading = await OnAsync("heading", "spring");
        var second = await OnAsync("summary", "fish", "one fish, two ");
        // Across a mark and a paragraph, as a page's selection is.
        var rich = await OnAsync("body", "spring only.\nClosed");
        var component = await OnAsync("sections[k:h2].headline", "Second");
        var whole = await OnAsync("sections[k:h1]", null);
        var entry = (string)(await Comments.CreateAsync(host, article))["id"]!;

        async Task<List<string>> ChangedAsync(string? changeset = null)
        {
            var list = await Comments.ListAsync(host, $"?entries={article}" + (changeset is null ? "" : "&changeset=" + changeset));
            return [.. list["items"]!.AsArray().Where(i => (bool)i!["textChanged"]!).Select(i => (string)i!["id"]!)];
        }

        async Task EditAsync(JsonObject set, string? changeset = null) => (await Cs.PatchAsync(host, article, changeset, set, "en")).Expect(HttpStatusCode.OK);

        Assert.Empty(await ChangedAsync());
        // In a changeset alone: the shared drafts still have them.
        var changeset = await Cs.CreateAsync(host);
        await EditAsync(new() { ["heading"] = "Welcome to summer" }, changeset);
        Assert.Equal([heading], await ChangedAsync(changeset));
        Assert.Empty(await ChangedAsync());
        // The words moved and the text about them changed on one side.
        await EditAsync(new() { ["heading"] = "Goodbye to spring", ["summary"] = "one fish, two fish, red fish" });
        Assert.Empty(await ChangedAsync());
        await EditAsync(new() { ["summary"] = "one fish" });
        Assert.Equal([second], await ChangedAsync());
        await EditAsync(new() { ["body"] = Doc(Paragraph("Open in ", "summer", " only.")) });
        Assert.Equal(new[] { second, rich }.Order(), (await ChangedAsync()).Order());
        // Another order of the components is no change, and one that is gone is.
        await EditAsync(new() { ["sections"] = new JsonArray(Hero("h2", "Second hero"), Hero("h1", "First hero")) });
        Assert.Equal(new[] { second, rich }.Order(), (await ChangedAsync()).Order());
        await EditAsync(new() { ["sections"] = new JsonArray() });
        Assert.Equal(new[] { second, rich, component, whole }.Order(), (await ChangedAsync()).Order());
        Assert.DoesNotContain(entry, await ChangedAsync());
    }

    [Fact]
    public async Task A_comment_is_on_a_component_in_rich_text_and_in_a_language_the_entry_has()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main", extra: new() { ["content"] = Doc(Paragraph("Hi"), Embedded("c1", "Inline hero")), ["keywords"] = new JsonArray("red", "blue") }));
        var inline = (string)(await Comments.CreateAsync(host, page, anchor: new() { ["path"] = "content[k:c1].headline", ["quote"] = "Inline" }))["id"]!;
        await Comments.CreateAsync(host, page, anchor: new() { ["path"] = "keywords", ["quote"] = "blue" });
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["content"] = Doc(Paragraph("Hi")) })).Expect(HttpStatusCode.OK);
        Assert.Equal([inline], (await Comments.ListAsync(host))["items"]!.AsArray().Where(i => (bool)i!["textChanged"]!).Select(i => (string)i!["id"]!));

        async Task RefusedAsync(string entry, string reason, JsonObject anchor)
        {
            var input = new JsonObject { ["entry"] = entry, ["body"] = "No." };
            foreach (var (key, value) in anchor)
            {
                input[key] = value?.DeepClone();
            }
            (await host.Authoring.PostJson("comments", input)).Problem(HttpStatusCode.BadRequest, "usage", reason);
        }

        await RefusedAsync(page, "badPath", new() { ["path"] = "nothing" });
        await RefusedAsync(page, "badPath", new() { ["path"] = "content[k:c1].headline" });
        await RefusedAsync(page, "badPath", new() { ["path"] = "content[0]" });
        var (author, _) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAsync(host, Entries.Article("en-only", "English", author, parent: await Routes.EntryAtAsync(host, "/en", "docs")));
        await RefusedAsync(article, "badInput", new() { ["locale"] = "xx" });
        await RefusedAsync(article, "badPath", new() { ["locale"] = "nb", ["path"] = "heading" });
        // The default language, where the path's field is a language's own and none was named.
        Assert.Equal("en", (string?)(await Comments.CreateAsync(host, article, anchor: new() { ["path"] = "heading" }))["anchor"]!["locale"]);
    }

    [Fact]
    public async Task Comments_go_and_come_back_with_their_entry()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var changeset = await Cs.CreateAsync(host);
        var comment = await Comments.FixAsync(host, (string)(await Comments.CreateAsync(host, pages[0]))["id"]!, changeset);
        (await host.Authoring.PostConfirmed($"entries/{pages[0]}/delete", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal(0, (int)(await Comments.ListAsync(host, "?state=all"))["total"]!);
        (await host.Authoring.PostJson($"comments/{comment}/replies", new JsonObject { ["body"] = "Hello?" })).Problem(HttpStatusCode.NotFound, "not_found", "comment");
        (await host.Authoring.PostJson($"entries/{pages[0]}/restore", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal([comment], Comments.Ids(await Comments.ListAsync(host)));
    }

    [Fact]
    public async Task A_comment_on_an_entry_that_exists_only_in_a_changeset_shows_there()
    {
        await using var host = await Hosts.StartAsync();
        var changeset = await Cs.CreateAsync(host);
        var body = Entries.Author("Nora");
        body["changeset"] = changeset;
        var author = await Entries.CreateAsync(host, body);
        (await host.Authoring.PostJson("comments", new JsonObject { ["entry"] = author, ["body"] = "Who?" })).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        var created = await Comments.CreateAsync(host, author, anchor: new() { ["changeset"] = changeset, ["path"] = "name", ["quote"] = "Nora" });
        var comment = (string)created["id"]!;
        Assert.Equal(("Nora", changeset, false), ((string?)created["entry"]!["title"], (string?)created["entry"]!["changeset"], (bool)created["textChanged"]!));
        Assert.Equal(0, (int)(await Comments.ListAsync(host))["total"]!);
        Assert.Equal([comment], Comments.Ids(await Comments.ListAsync(host, "?changeset=" + changeset)));
        Assert.Equal("Nora", (string?)(await host.Authoring.PostJson($"comments/{comment}/replies", new JsonObject { ["body"] = "Our new writer." })).Expect(HttpStatusCode.OK).Json["entry"]!["title"]);
        // Its events are the changeset's, for whoever doesn't see that.
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type LIKE 'comment.%' AND changeset_id = $1", Guid.Parse(changeset)));

        (await host.Authoring.PostConfirmed($"changesets/{changeset}/abandon")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT (SELECT count(*) FROM aronia.comments) + (SELECT count(*) FROM aronia.comment_replies)"));
    }

    [Fact]
    public async Task What_a_comment_holds_is_bounded()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        static string Text(int length) => new('x', length);
        foreach (var (key, limit) in new[] { ("body", CommentLimits.Body), ("quote", CommentLimits.Quote), ("before", CommentLimits.Context), ("after", CommentLimits.Context), ("path", CommentLimits.Path) })
        {
            var input = new JsonObject { ["entry"] = pages[0], ["path"] = "heading", ["quote"] = "Heading", ["body"] = "Hm.", [key] = Text(limit + 1) };
            (await host.Authoring.PostJson("comments", input)).Expect(HttpStatusCode.BadRequest);
        }
        foreach (var body in new[] { "", " \n", "a\0b" })
        {
            (await host.Authoring.PostJson("comments", new JsonObject { ["entry"] = pages[0], ["body"] = body })).Expect(HttpStatusCode.BadRequest);
        }
        (await host.Authoring.PostJson("comments", new JsonObject { ["entry"] = pages[0], ["quote"] = "Heading", ["body"] = "Where?" })).Expect(HttpStatusCode.BadRequest);

        var comment = (string)(await Comments.CreateAsync(host, pages[0], Text(CommentLimits.Body), new() { ["path"] = "heading", ["quote"] = Text(CommentLimits.Quote) }))["id"]!;
        (await host.Authoring.PostJson($"comments/{comment}/replies", new JsonObject { ["body"] = Text(CommentLimits.Body + 1) })).Expect(HttpStatusCode.BadRequest);
        var changeset = await Cs.CreateAsync(host);
        (await host.Authoring.PostJson($"comments/{comment}/fixed", new JsonObject { ["changeset"] = changeset, ["reply"] = Text(CommentLimits.Body + 1) })).Expect(HttpStatusCode.BadRequest);

        for (var i = 0; i < CommentLimits.Replies; i++)
        {
            await Database.ExecuteAsync(host, "INSERT INTO aronia.comment_replies (id, comment_id, body, author, agent, created_at) SELECT $1, id, 'Yes', author, agent, created_at FROM aronia.comments WHERE id = $2",
                Guid.CreateVersion7(), Guid.Parse(comment));
        }
        (await host.Authoring.PostJson($"comments/{comment}/replies", new JsonObject { ["body"] = "One more" })).Problem(HttpStatusCode.Conflict, "conflict", "tooManyComments");
        (await host.Authoring.PostJson($"comments/{comment}/fixed", new JsonObject { ["changeset"] = changeset, ["reply"] = "One more" })).Problem(HttpStatusCode.Conflict, "conflict", "tooManyComments");
        Assert.Null((await Comments.GetAsync(host, comment))["fixedIn"]);

        (await host.Authoring.PostJson($"comments/{comment}/resolve")).Expect(HttpStatusCode.OK);
        for (var i = 0; i < CommentLimits.OpenPerEntry; i++)
        {
            await Database.ExecuteAsync(host, """
                INSERT INTO aronia.comments (id, entry_id, site_id, body, author, agent, created_at)
                SELECT $1, id, site_id, 'Filler', created_by, false, created_at FROM aronia.entries WHERE id = $2
                """, Guid.CreateVersion7(), Guid.Parse(pages[0]));
        }
        (await host.Authoring.PostJson("comments", new JsonObject { ["entry"] = pages[0], ["body"] = "One more" })).Problem(HttpStatusCode.Conflict, "conflict", "tooManyComments");
        (await host.Authoring.PostJson($"comments/{comment}/reopen")).Problem(HttpStatusCode.Conflict, "conflict", "tooManyComments");
    }
}
