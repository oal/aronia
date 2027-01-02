using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Identity;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Plans;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>What comments keep, show and cost (docs/spec/15-comments.md).</summary>
public sealed class CommentReviewTests
{
    private const string Auditor = "auditor@example.com";
    private const string Withholding = "withholding";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity();
            cms.Services.TransformActors(a => a.Client == Withholding ? a with { WithholdsPersonalData = true } : a);
        }, configuration: new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:auditor:0"] = "audit.read",
            ["Aronia:Access:Roles:auditor:1"] = "webhooks.manage",
            ["Aronia:Access:Grants:audit:User"] = Auditor,
            ["Aronia:Access:Grants:audit:Roles:0"] = "auditor",
            ["Aronia:Access:Grants:reads:User"] = Auditor,
            ["Aronia:Access:Grants:reads:Roles:0"] = "viewer",
            ["Aronia:Access:Grants:reads:Site"] = "main",
        });

    private static JsonObject Rich(string text) => new()
    {
        ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
        ["content"] = new JsonArray(new JsonObject { ["type"] = "paragraph", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) }),
    };

    [Fact]
    public async Task Whoever_reads_events_gets_no_id_of_a_changeset_they_dont_see()
    {
        await using var host = await StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        var main = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var webhook = (string)(await host.Authoring.PostJson("webhooks", new JsonObject { ["name"] = "Comments", ["url"] = "https://hooks.example.com/aronia", ["events"] = new JsonArray("comment.*") }))
            .Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        var ids = new List<string>();
        foreach (var end in new[] { "publish", "abandon" })
        {
            var changeset = await Cs.CreateAsync(host, "Docs only");
            ids.Add(changeset);
            (await Cs.PatchAsync(host, root, changeset, new JsonObject { ["heading"] = "New " + end }, "en")).Expect(HttpStatusCode.OK);
            await Comments.FixAsync(host, (string)(await Comments.CreateAsync(host, main))["id"]!, changeset);
            (await host.Authoring.PostConfirmed($"changesets/{changeset}/{end}")).Expect(HttpStatusCode.OK);
        }
        await host.WaitForEventsAsync(Ct);
        await host.Services.GetRequiredService<Webhooks.WebhookDispatcher>().RunAsync(Ct);

        using var auditor = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Auditor, Auditor, ["content:read", "admin"], Ct));
        foreach (var (type, count) in new[] { ("comment.fixed", 2), ("comment.resolved", 1), ("comment.reopened", 1) })
        {
            var all = (await host.Authoring.GetJson("events?type=" + type)).Expect(HttpStatusCode.OK).Json;
            Assert.Contains(ids, id => all.ToJsonString().Contains(id, StringComparison.Ordinal));
            var shown = (await auditor.GetJson("events?type=" + type)).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(count, shown["items"]!.AsArray().Count);
            Assert.All(ids, id => Assert.DoesNotContain(id, shown.ToJsonString(), StringComparison.Ordinal));
        }
        var history = (await auditor.GetJson($"entries/{main}/events?limit=100")).Expect(HttpStatusCode.OK).Json.ToJsonString();
        Assert.Contains("comment.fixed", history, StringComparison.Ordinal);
        Assert.All(ids, id => Assert.DoesNotContain(id, history, StringComparison.Ordinal));

        var sent = (await host.Authoring.GetJson($"webhooks/{webhook}/deliveries?payloads=true")).Expect(HttpStatusCode.OK).Json.ToJsonString();
        Assert.Contains(ids, id => sent.Contains(id, StringComparison.Ordinal));
        var deliveries = (await auditor.GetJson($"webhooks/{webhook}/deliveries?payloads=true")).Expect(HttpStatusCode.OK).Json.ToJsonString();
        Assert.Contains("comment.fixed", deliveries, StringComparison.Ordinal);
        Assert.All(ids, id => Assert.DoesNotContain(id, deliveries, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_repeated_call_reads_the_comment_again_and_nothing_of_its_text_is_kept()
    {
        await using var host = await StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, pages[0], changeset, new JsonObject { ["heading"] = "Heading there" })).Expect(HttpStatusCode.OK);
        static Action<HttpRequestMessage> Key(string key) => r => r.Headers.Add("Idempotency-Key", key);

        var input = new JsonObject { ["entry"] = pages[0], ["path"] = "heading", ["quote"] = "there", ["changeset"] = changeset, ["body"] = "Zebra one" };
        var created = (await host.Authoring.PostJson("comments", input.DeepClone(), Key("create"))).Expect(HttpStatusCode.Created).Json;
        Assert.False((bool)created["textChanged"]!);
        var comment = (string)created["id"]!;
        Assert.True((bool)(await Comments.GetAsync(host, comment))["textChanged"]!);
        var calls = new (string Key, string Path, JsonObject? Body)[]
        {
            ("reply", $"comments/{comment}/replies", new JsonObject { ["body"] = "Zebra two" }),
            ("fixed", $"comments/{comment}/fixed", new JsonObject { ["changeset"] = changeset, ["reply"] = "Zebra three" }),
            ("resolve", $"comments/{comment}/resolve", null),
            ("reopen", $"comments/{comment}/reopen", null),
        };
        string? reply = null;
        foreach (var (key, path, body) in calls)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            var answer = (await host.Authoring.PostJson(path, body?.DeepClone(), Key(key))).Expect(HttpStatusCode.OK).Json;
            reply ??= (string)answer["replies"]![0]!["id"]!;
        }
        async Task<string> KeptAsync() => await Database.ScalarTextAsync(host, $"SELECT {(SqliteTestStorage.Selected ? "group_concat(result)" : "string_agg(result::text, ',')")} FROM aronia.idempotency_keys") ?? "";
        var kept = await KeptAsync();
        Assert.Contains(comment, kept, StringComparison.Ordinal);
        Assert.DoesNotContain("Zebra", kept, StringComparison.Ordinal);
        Assert.DoesNotContain("Heading", kept, StringComparison.Ordinal);

        // A repeat does nothing again, and answers with the comment as it is now, compared with the drafts the call named.
        var again = (await host.Authoring.PostJson("comments", input.DeepClone(), Key("create"))).Expect(HttpStatusCode.Created).Json;
        Assert.Equal((comment, "Zebra one", 2, false), ((string?)again["id"], (string?)again["body"], again["replies"]!.AsArray().Count, (bool)again["textChanged"]!));
        Assert.Equal(1, (int)(await Comments.ListAsync(host, "?state=all"))["total"]!);

        // A reply that was deleted is in no answer, and a comment that was has none.
        (await host.Authoring.PostConfirmed($"comments/{comment}/delete", new JsonObject { ["reply"] = reply })).Expect(HttpStatusCode.OK);
        foreach (var (key, path, body) in calls)
        {
            Assert.DoesNotContain("Zebra two", (await host.Authoring.PostJson(path, body?.DeepClone(), Key(key))).Expect(HttpStatusCode.OK).Json.ToJsonString(), StringComparison.Ordinal);
        }
        (await host.Authoring.PostConfirmed($"comments/{comment}/delete")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson("comments", input.DeepClone(), Key("create"))).Problem(HttpStatusCode.NotFound, "not_found", "comment");
        foreach (var (key, path, body) in calls)
        {
            (await host.Authoring.PostJson(path, body?.DeepClone(), Key(key))).Problem(HttpStatusCode.NotFound, "not_found", "comment");
        }
        Assert.Equal(0, (int)(await Comments.ListAsync(host, "?state=all"))["total"]!);
        Assert.DoesNotContain("Zebra", await KeptAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nothing_a_comment_answers_depends_on_personal_data_the_reader_doesnt_get()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAsync(host, new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Kari", ["email"] = "kari@private.example" } });
        using var reader = host.CreateAuthoringClient();
        reader.DefaultRequestHeaders.Add("Aronia-Client", Withholding);
        async Task<string> AnswerAsync(string? quote, string query)
        {
            var body = (await reader.PostJson("comments" + query, new JsonObject { ["entry"] = author, ["path"] = "email", ["quote"] = quote, ["body"] = "Hm." })).Json;
            var comment = (body["data"] ?? body).AsObject();
            Assert.True(comment.ContainsKey("textChanged"));
            Assert.Null(comment["textChanged"]);
            comment["id"] = null;
            return comment.ToJsonString();
        }

        foreach (var query in new[] { "?dryRun=true", "" })
        {
            Assert.Equal(await AnswerAsync("kari", query), await AnswerAsync("nora", query));
            await AnswerAsync(null, query);
        }
        var items = (await Comments.ListAsync(host, client: reader))["items"]!.AsArray();
        Assert.Equal(3, items.Count);
        Assert.All(items, i => Assert.Null(i!["textChanged"]));
        foreach (var (action, body) in new[] { ("replies", new JsonObject { ["body"] = "Hm." }), ("fixed", new JsonObject { ["changeset"] = await Cs.CreateAsync(host) }), ("resolve", (JsonObject?)null), ("reopen", null) })
        {
            foreach (var item in items)
            {
                Assert.Null((await reader.PostJson($"comments/{item!["id"]}/{action}", body?.DeepClone())).Expect(HttpStatusCode.OK).Json["textChanged"]);
            }
        }
        // Whoever gets the value gets the answer.
        Assert.Equal(2, (await Comments.ListAsync(host))["items"]!.AsArray().Count(i => (bool?)i!["textChanged"] == false));
        Assert.False((bool)(await reader.PostJson("comments", new JsonObject { ["entry"] = author, ["path"] = "name", ["quote"] = "Kari", ["body"] = "Hm." })).Expect(HttpStatusCode.Created).Json["textChanged"]!);
    }

    [Fact]
    public async Task A_run_that_deletes_its_empty_changeset_opens_what_was_fixed_in_it()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "1", ["Aronia:Plans:ChunkSize"] = "1" });
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var step = new JsonObject { ["set"] = author, ["fields"] = new JsonObject { ["name"] = "Kari" } };
        var run = (await host.Authoring.PostJson("plans/apply", new JsonObject
        {
            ["plan"] = new JsonObject
            {
                ["version"] = 1, ["namespace"] = Guid.NewGuid().ToString(), ["changeset"] = new JsonObject { ["title"] = "Nothing to do", ["id"] = Guid.NewGuid().ToString() },
                ["steps"] = new JsonArray(step.DeepClone(), step.DeepClone()), ["publish"] = false,
            },
        })).Expect(HttpStatusCode.Accepted).Json;
        var changeset = (string)run["changeset"]!;
        var comment = await Comments.FixAsync(host, (string)(await Comments.CreateAsync(host, author))["id"]!, changeset);
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);

        (await host.Authoring.GetJson("changesets/" + changeset)).Problem(HttpStatusCode.NotFound, "not_found", "changeset");
        await OpenedAsync(host, comment, changeset);
    }

    /// <summary>The comment waits for nothing, nothing of the mark is left, and its receivers heard of it.</summary>
    internal static async Task OpenedAsync(AroniaTestHost host, string comment, string changeset)
    {
        var open = await Comments.GetAsync(host, comment);
        Assert.Equal(("open", null), ((string?)open["state"], open["fixedIn"]));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.comments WHERE fixed_in IS NULL AND fixed_by IS NULL AND fixed_at IS NULL"));
        var payload = JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT payload::text FROM aronia.events WHERE type = 'comment.reopened'"))!)!;
        Assert.Equal((comment, changeset), ((string?)payload["comment"], (string?)payload["changeset"]));
    }

    private static async Task<List<JsonObject>> PagesAsync(AroniaTestHost host, string query)
    {
        var pages = new List<JsonObject>();
        string? next = null;
        do
        {
            var page = await Comments.ListAsync(host, query + (next is null ? "" : "&cursor=" + Uri.EscapeDataString(next)));
            Assert.NotEmpty(page["items"]!.AsArray());
            pages.Add(page);
            next = (string?)page["next"];
        }
        while (next is not null);
        return pages;
    }

    [Fact]
    public async Task A_page_of_comments_ends_where_the_text_it_reads_or_answers_with_is_enough()
    {
        await using var host = await Hosts.StartAsync();
        var written = new List<string>();
        for (var i = 0; i < 7; i++)
        {
            var page = await Entries.CreateAsync(host, Entries.LandingPage("p" + i, site: "main", extra: new() { ["content"] = Rich(new string((char)('a' + i), 900_000) + " spring") }));
            written.Add((string)(await Comments.CreateAsync(host, page, anchor: new() { ["path"] = "content", ["quote"] = "spring" }))["id"]!);
            written.Add((string)(await Comments.CreateAsync(host, page, anchor: new() { ["path"] = "content", ["quote"] = "autumn" }))["id"]!);
            // Large fields nobody commented on cost a page nothing.
            (await host.Authoring.PostJson("comments", new JsonObject { ["entry"] = page, ["path"] = "heading", ["body"] = "Resolved" })).Expect(HttpStatusCode.Created);
        }
        foreach (var heading in (await PagesAsync(host, "?limit=100")).SelectMany(p => p["items"]!.AsArray()).Where(i => (string?)i!["anchor"]!["path"] == "heading"))
        {
            (await host.Authoring.PostJson($"comments/{heading!["id"]}/resolve")).Expect(HttpStatusCode.OK);
        }

        var pages = await PagesAsync(host, "?limit=100");
        Assert.InRange(pages.Count, 2, 3);
        Assert.All(pages, p => Assert.Equal(14, (int)p["total"]!));
        Assert.Equal(written.Order(), pages.SelectMany(Comments.Ids).Order());
        Assert.Equal(7, pages.SelectMany(p => p["items"]!.AsArray()).Count(i => (bool?)i!["textChanged"] == false));
        Assert.Single(await PagesAsync(host, "?limit=100&state=resolved"));

        // What the answer itself holds counts as well.
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        for (var i = 0; i < 12; i++)
        {
            var comment = (string)(await Comments.CreateAsync(host, author))["id"]!;
            await Database.ExecuteAsync(host, "INSERT INTO aronia.comment_replies (id, comment_id, body, author, agent, created_at) SELECT $1, id, $3, author, agent, created_at FROM aronia.comments WHERE id = $2",
                Guid.CreateVersion7(), Guid.Parse(comment), new string('x', 800_000));
        }
        var replies = await PagesAsync(host, "?entry=" + author);
        Assert.Equal(3, replies.Count);
        Assert.Equal(12, replies.SelectMany(Comments.Ids).Distinct().Count());
    }

    [Fact]
    public async Task A_text_too_large_to_compare_is_said_to_be_neither_changed_nor_the_same()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main", extra: new() { ["content"] = Rich(new string('a', 4_100_000) + " spring") }));
        var created = await Comments.CreateAsync(host, page, anchor: new() { ["path"] = "content", ["quote"] = "spring" });
        Assert.True(created.ContainsKey("textChanged"));
        Assert.Null(created["textChanged"]);
        var other = (string)(await Comments.CreateAsync(host, await Entries.CreateAsync(host, Entries.Author("Kari"))))["id"]!;
        var items = (await PagesAsync(host, "?limit=100")).SelectMany(p => p["items"]!.AsArray()).ToList();
        Assert.Equal(2, items.Count);
        var large = items.Single(i => (string?)i!["id"] == (string?)created["id"])!;
        Assert.Null(large["textChanged"]);
        Assert.Equal((string?)created["entry"]!["title"], (string?)large["entry"]!["title"]);
        Assert.False((bool)items.Single(i => (string?)i!["id"] == other)!["textChanged"]!);
        // Its heading is small, whatever else the entry holds.
        Assert.False((bool)(await Comments.CreateAsync(host, page, anchor: new() { ["path"] = "heading" }))["textChanged"]!);
    }

    [Theory]
    // The other one is no stand-in for the one that was edited, though what follows both is the same.
    [InlineData("Price: 10 kr. Tax: 10 kr.", "10", "Price: 10 kr. Tax: ", " kr.", "Price: 10 kr. Tax: 12 kr.", true)]
    [InlineData("Price: 10 kr. Tax: 10 kr.", "10", "Price: 10 kr. Tax: ", " kr.", "Cost: 10 kr. Price: 10 kr. Tax: 10 kr.", false)]
    // The only one, with the text right beside it edited.
    [InlineData("It is spring.", "spring", "It is ", ".", "Now spring.", false)]
    [InlineData("It is spring.", "spring", "It is ", ".", "Spring! Lovely spring!", false)]
    [InlineData("It is spring.", "spring", "It is ", ".", "It is summer.", true)]
    // One of two, with enough on one side to know it by.
    [InlineData("Open in spring at the harbor. Closed in spring.", "spring", "Open in ", " at the harbor.", "Closed this spring at the harbor. Closed in spring.", false)]
    public async Task A_quote_is_the_one_its_surroundings_say(string text, string quote, string before, string after, string edited, bool changed)
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main", extra: new() { ["summary"] = text }));
        var comment = await Comments.CreateAsync(host, page, anchor: new() { ["path"] = "summary", ["quote"] = quote, ["before"] = before, ["after"] = after });
        Assert.False((bool)comment["textChanged"]!);
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["summary"] = edited })).Expect(HttpStatusCode.OK);
        Assert.Equal(changed, (bool)(await Comments.GetAsync(host, (string)comment["id"]!))["textChanged"]!);
    }

    [Fact]
    public async Task Words_a_page_shows_for_a_value_that_isnt_text_are_quoted_and_not_compared()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAsync(host, Entries.Article("a", "Spring", author, parent: root, extra: new()
        {
            ["sections"] = new JsonArray(new JsonObject { ["key"] = "h1", ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "First" } }),
        }));
        async Task<JsonObject> OnAsync(string path, string quote) =>
            await Comments.CreateAsync(host, article, anchor: new() { ["locale"] = "en", ["path"] = path, ["quote"] = quote });
        var (date, component) = (await OnAsync("publishedOn", "5 March 2027"), await OnAsync("sections[k:h1]", "Read more about it"));
        // A template may join or format a text, so one the field never had is no change of it.
        var joined = await OnAsync("heading", "Spring | Example");
        foreach (var comment in new[] { date, component, joined })
        {
            Assert.NotNull(comment["anchor"]!["quote"]);
            Assert.True(comment.ContainsKey("textChanged"));
            Assert.Null(comment["textChanged"]);
        }
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Summer", ["sections"] = new JsonArray() }, "en")).Expect(HttpStatusCode.OK);
        Assert.Null((await Comments.GetAsync(host, (string)joined["id"]!))["textChanged"]);
        // What its path names is gone, which is known.
        Assert.True((bool)(await Comments.GetAsync(host, (string)component["id"]!))["textChanged"]!);

        // A component in a rich text has no words of its own either.
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main", extra: new()
        {
            ["content"] = new JsonObject
            {
                ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "component",
                    ["attrs"] = new JsonObject { ["key"] = "c1", ["componentType"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Hi" } },
                }),
            },
        }));
        Assert.Null((await Comments.CreateAsync(host, page, anchor: new() { ["path"] = "content[k:c1]", ["quote"] = "Read more" }))["textChanged"]);
    }

    [Theory]
    [InlineData("quote")]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("body")]
    public async Task Half_a_surrogate_pair_is_refused_by_name(string field)
    {
        await using var host = await StartAsync();
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        var sent = "{\"entry\":\"" + page + "\",\"path\":\"heading\"," + string.Join(",", new[] { "quote", "before", "after", "body" }.Select(f => $"\"{f}\":\"x{(f == field ? "\\ud83c" : "")}\"")) + "}";
        using var content = new StringContent(sent, System.Text.Encoding.UTF8, "application/json");
        using var response = await host.Authoring.PostAsync("comments", content, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("surrogate", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // The site's own code sends no JSON.
        string Text(string name) => name == field ? "x\ud83c" : "x";
        var refused = await Assert.ThrowsAsync<Problems.ProblemException>(() => host.ExecuteAsync(new Operations.Comments.CreateComment
        {
            Entry = new Content.EntryRef(Guid.Parse(page)), Path = "heading", Quote = Text("quote"), Before = Text("before"), After = Text("after"), Body = Text("body"),
        }));
        Assert.Equal("badInput", refused.Problem.Reason);
        Assert.Contains(refused.Problem.Errors!, e => e.Pointer == "/" + field);
    }

    [Fact]
    public async Task The_text_beside_a_quote_is_cut_between_characters()
    {
        await using var host = await Hosts.StartAsync();
        var flowers = string.Concat(Enumerable.Repeat("\ud83c\udf3c", 30));
        var text = "a" + flowers + "spring" + flowers + "b spring";
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main", extra: new() { ["summary"] = text }));
        foreach (var odd in new[] { "", "." })
        {
            var comment = await Comments.CreateAsync(host, page, anchor: new() { ["path"] = "summary", ["quote"] = "spring", ["before"] = odd + flowers, ["after"] = flowers + odd });
            Assert.False((bool)comment["textChanged"]!);
        }
        Assert.All(Enumerable.Range(1, 41), n =>
        {
            Assert.DoesNotContain('\ufffd', System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(Operations.Comments.CommentText.Last("a" + flowers[..(n / 2 * 2)]))));
            Assert.DoesNotContain('\ufffd', System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(Operations.Comments.CommentText.First(new string('a', n % 2) + flowers))));
        });
    }
}
