using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Forms;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Sqlite;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;
using Npgsql;

namespace Aronia.IntegrationTests.Forms;

/// <summary>
/// The forms package's operations (issue 829, pull request 4): listing forms and submissions, reading one, CSV export,
/// handling, spam, deletion and recipients, with grant limits, paging, expiry and privacy.
/// </summary>
public sealed class FormsOperationsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, string?> AccessConfig()
    {
        return new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:formsReader:0"] = "content.read",
            ["Aronia:Access:Roles:formsReader:1"] = "forms.readSubmissions",
            ["Aronia:Access:Roles:contentOnly:0"] = "content.read",
            // A reader limited to the main site.
            ["Aronia:Access:Grants:reader@example.com:Roles:0"] = "formsReader",
            ["Aronia:Access:Grants:reader@example.com:Site"] = "main",
            // A reader limited to the English submissions of the main site.
            ["Aronia:Access:Grants:locale@example.com:Roles:0"] = "formsReader",
            ["Aronia:Access:Grants:locale@example.com:Site"] = "main",
            ["Aronia:Access:Grants:locale@example.com:Locales:0"] = "en",
            // Readers the types and own-entries limits leave out of forms.
            ["Aronia:Access:Grants:type-limited@example.com:Roles:0"] = "formsReader",
            ["Aronia:Access:Grants:type-limited@example.com:Site"] = "main",
            ["Aronia:Access:Grants:type-limited@example.com:Types:0"] = "article",
            ["Aronia:Access:Grants:own-limited@example.com:Roles:0"] = "formsReader",
            ["Aronia:Access:Grants:own-limited@example.com:Site"] = "main",
            ["Aronia:Access:Grants:own-limited@example.com:OwnOnly"] = "true",
            // Two people who may read and change submissions everywhere.
            ["Aronia:Access:Grants:first@example.com:Roles:0"] = "formsReader",
            ["Aronia:Access:Grants:second@example.com:Roles:0"] = "formsReader",
            // Content in one site, without the submissions permission.
            ["Aronia:Access:Grants:content-only@example.com:Roles:0"] = "contentOnly",
            ["Aronia:Access:Grants:content-only@example.com:Site"] = "main",
            // Content everywhere, submissions in the main site only.
            ["Aronia:Access:Grants:contentAll:User"] = "mixed@example.com",
            ["Aronia:Access:Grants:contentAll:Roles:0"] = "contentOnly",
            ["Aronia:Access:Grants:formsMain:User"] = "mixed@example.com",
            ["Aronia:Access:Grants:formsMain:Roles:0"] = "formsReader",
            ["Aronia:Access:Grants:formsMain:Site"] = "main",
            // An administrator's * does not stand for forms.readSubmissions.
            ["Aronia:Access:Grants:admin@example.com:Roles:0"] = "admin",
        };
    }

    private static Task<AroniaTestHost> StartAsync(Dictionary<string, string?>? more = null) =>
        FormsSubmissions.StartAsync(more ?? AccessConfig());

    private static Task<string> UserTokenAsync(AroniaTestHost host, string user, params string[] scopes) =>
        host.Services.IssueUserTokenAsync(user, user, scopes, Ct);

    private static Task<string> FormAsync(AroniaTestHost host, JsonArray? inputs = null, int? retentionDays = null, bool publish = true,
        string site = "main", string title = "Contact us") =>
        FormsSubmissions.CreateFormAsync(host, inputs, retentionDays, publish, site, title: title);

    private static async Task<Guid> SendAsync(HttpClient root, string token, string form, JsonObject answers, bool spam = false, string site = "main", string locale = "en")
    {
        var id = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(id, form, answers, site: site, locale: locale, hidden: spam ? "bot" : null)));
        return id;
    }

    private static async Task<JsonObject> ListFormsAsync(HttpClient client)
    {
        return (await client.GetJson("forms")).Expect(HttpStatusCode.OK).Json;
    }

    private static JsonObject ItemOf(JsonObject list, string id)
    {
        return list["items"]!.AsArray().OfType<JsonObject>().Single(i => (string?)i["id"] == id);
    }

    private static async Task<JsonObject> ListSubmissionsAsync(HttpClient client, string form, string query = "")
    {
        return (await client.GetJson($"forms/{form}/submissions{query}")).Expect(HttpStatusCode.OK).Json;
    }

    private static async Task<(HttpResponseMessage Response, string Text)> ExportAsync(HttpClient client, string form, string query = "")
    {
        var response = await client.GetAsync($"forms/{form}/submissions/export{query}", Ct);
        var text = Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync(Ct));
        return (response, text);
    }

    private static List<List<string>> ParseCsv(string text, char separator = ',')
    {
        if (text.StartsWith('\uFEFF'))
        {
            text = text[1..];
        }
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    cell.Append(c);
                }
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == separator)
            {
                row.Add(cell.ToString());
                cell.Clear();
            }
            else if (c == '\n')
            {
                row.Add(cell.ToString());
                cell.Clear();
                rows.Add(row);
                row = [];
            }
            else if (c != '\r')
            {
                cell.Append(c);
            }
        }
        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            rows.Add(row);
        }
        return rows;
    }

    [Fact]
    public async Task Forms_list_shows_active_forms_with_counts_and_deleted_forms_with_submissions_under_their_title()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var main = await FormAsync(host, title: "Main form");
        var other = await FormAsync(host, site: "other", title: "Other form");
        var draft = await FormAsync(host, publish: false, title: "Draft form");
        await SendAsync(root, token, main, FormsSubmissions.GoodAnswers("Ada", "ada@example.com"));
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await SendAsync(root, token, main, FormsSubmissions.GoodAnswers("Ada", "ada@example.com"), spam: true);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await SendAsync(root, token, other, FormsSubmissions.GoodAnswers("Ada", "ada@example.com"), site: "other");

        var list = await ListFormsAsync(host.Authoring);
        Assert.Equal(3, list["items"]!.AsArray().Count);
        Assert.DoesNotContain("Ada", list.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("ada@example.com", list.ToJsonString(), StringComparison.Ordinal);
        var mainItem = ItemOf(list, main);
        Assert.Equal(("Main form", true, false), ((string?)mainItem["title"], (bool?)mainItem["live"], (bool?)mainItem["deleted"]));
        Assert.Equal((1L, 1L, 1L), ((long?)mainItem["submissions"], (long?)mainItem["unhandled"], (long?)mainItem["spam"]));
        var otherItem = ItemOf(list, other);
        Assert.Equal(("Other form", true, false), ((string?)otherItem["title"], (bool?)otherItem["live"], (bool?)otherItem["deleted"]));
        Assert.Equal((1L, 1L, 0L), ((long?)otherItem["submissions"], (long?)otherItem["unhandled"], (long?)otherItem["spam"]));
        var draftItem = ItemOf(list, draft);
        Assert.Equal(("Draft form", false, false), ((string?)draftItem["title"], (bool?)draftItem["live"], (bool?)draftItem["deleted"]));
        Assert.Equal((0L, 0L, 0L), ((long?)draftItem["submissions"], (long?)draftItem["unhandled"], (long?)draftItem["spam"]));

        // Deleting a form keeps it listed while it has submissions, under the title they kept.
        (await host.Authoring.PostJson($"entries/{other}/delete")).Expect(HttpStatusCode.OK);
        var deleted = await ListFormsAsync(host.Authoring);
        var gone = ItemOf(deleted, other);
        Assert.Equal(("Other form", false, true), ((string?)gone["title"], (bool?)gone["live"], (bool?)gone["deleted"]));
        Assert.Equal((1L, 1L, 0L), ((long?)gone["submissions"], (long?)gone["unhandled"], (long?)gone["spam"]));

        // A reader limited to main sees only main's forms; one with content everywhere and submissions in main sees the other's form without numbers.
        using var reader = host.CreateAuthoringClient(await UserTokenAsync(host, "reader@example.com", "content:read", "forms:read"));
        var readerList = await ListFormsAsync(reader);
        Assert.Equal(2, readerList["items"]!.AsArray().Count);
        Assert.Contains(readerList["items"]!.AsArray(), item => (string?)item!["id"] == main);
        Assert.DoesNotContain(readerList["items"]!.AsArray(), item => (string?)item!["id"] == other);
        Assert.Equal((1L, 1L, 1L), ((long?)ItemOf(readerList, main)["submissions"], (long?)ItemOf(readerList, main)["unhandled"], (long?)ItemOf(readerList, main)["spam"]));

        using var mixed = host.CreateAuthoringClient(await UserTokenAsync(host, "mixed@example.com", "content:read", "forms:read"));
        var mixedList = await ListFormsAsync(mixed);
        Assert.Equal(3, mixedList["items"]!.AsArray().Count);
        Assert.Equal(1L, (long?)ItemOf(mixedList, main)["unhandled"]);
        Assert.Null(ItemOf(mixedList, other)["submissions"]);
        Assert.Null(ItemOf(mixedList, other)["unhandled"]);
        Assert.Null(ItemOf(mixedList, other)["spam"]);

        // Without forms.readSubmissions, content.read alone still shows the numbers and the forms it reads.
        using var contentOnly = host.CreateAuthoringClient(await UserTokenAsync(host, "content-only@example.com", "content:read"));
        var contentList = await ListFormsAsync(contentOnly);
        Assert.Equal(2, contentList["items"]!.AsArray().Count);
        Assert.Equal((1L, 1L, 1L), ((long?)ItemOf(contentList, main)["submissions"], (long?)ItemOf(contentList, main)["unhandled"], (long?)ItemOf(contentList, main)["spam"]));

        // An administrator without the permission sees counts through content.read too.
        var adminToken = await UserTokenAsync(host, "admin@example.com", "content:read");
        using var admin = host.CreateAuthoringClient(adminToken);
        Assert.Equal(3, (await ListFormsAsync(admin))["items"]!.AsArray().Count);

        // Agents may run forms.list, which carries counts and no answers.
        var agent = (await host.ExecuteAsync(new CreateToken { Name = "Agent", Agent = true, Scopes = ["admin"] })).Secret!;
        using var agentClient = host.CreateAuthoringClient(agent);
        var agentList = await ListFormsAsync(agentClient);
        Assert.Equal(3, agentList["items"]!.AsArray().Count);
        Assert.All(agentList["items"]!.AsArray(), item => Assert.Equal("none", (string?)item!["access"]));
        Assert.DoesNotContain("Ada", agentList.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_submissions_orders_newest_pages_while_submissions_arrive_and_filters_spam_and_handled()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormAsync(host, retentionDays: 14);
        var first = await SendAsync(root, token, form, FormsSubmissions.GoodAnswers());
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var second = await SendAsync(root, token, form, FormsSubmissions.GoodAnswers());
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var third = await SendAsync(root, token, form, FormsSubmissions.GoodAnswers());
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var spam = await SendAsync(root, token, form, FormsSubmissions.GoodAnswers(), spam: true);

        var page1 = await ListSubmissionsAsync(host.Authoring, form, "?limit=2");
        Assert.Equal(new string?[] { spam.ToString(), third.ToString() }, page1["items"]!.AsArray().Select(i => (string?)i!["id"]));
        var next = (string?)page1["next"];
        Assert.NotNull(next);
        Assert.True((bool?)page1["items"]![0]!["spam"]);
        Assert.False((bool?)page1["items"]![0]!["handled"]);
        Assert.NotNull((string?)page1["items"]![0]!["deleteAt"]);

        // A submission arrives and another is handled between pages: the cursor still continues where it was.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var fourth = await SendAsync(root, token, form, FormsSubmissions.GoodAnswers());
        (await host.Authoring.PostJson($"forms/{form}/submissions/handled", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(second.ToString()), ["handled"] = true,
        })).Expect(HttpStatusCode.OK);
        var page2 = await ListSubmissionsAsync(host.Authoring, form, $"?limit=2&cursor={Uri.EscapeDataString(next!)}");
        Assert.Equal(new string?[] { second.ToString(), first.ToString() }, page2["items"]!.AsArray().Select(i => (string?)i!["id"]));
        Assert.Null(page2["next"]);

        // Newest first, whatever the handled state.
        var all = await ListSubmissionsAsync(host.Authoring, form, "?limit=10");
        Assert.Equal(new string?[] { fourth.ToString(), spam.ToString(), third.ToString(), second.ToString(), first.ToString() },
            all["items"]!.AsArray().Select(i => (string?)i!["id"]));

        // Filters for spam and handled, apart and together.
        Assert.Equal(new string?[] { spam.ToString() }, (await ListSubmissionsAsync(host.Authoring, form, "?spam=true"))
            ["items"]!.AsArray().Select(i => (string?)i!["id"]));
        Assert.Equal(new string?[] { fourth.ToString(), third.ToString(), second.ToString(), first.ToString() }, (await ListSubmissionsAsync(host.Authoring, form, "?spam=false&limit=10"))
            ["items"]!.AsArray().Select(i => (string?)i!["id"]));
        Assert.Equal(new string?[] { fourth.ToString(), spam.ToString(), third.ToString(), first.ToString() }, (await ListSubmissionsAsync(host.Authoring, form, "?handled=false&limit=10"))
            ["items"]!.AsArray().Select(i => (string?)i!["id"]));
        Assert.Equal(new string?[] { second.ToString() }, (await ListSubmissionsAsync(host.Authoring, form, "?handled=true"))
            ["items"]!.AsArray().Select(i => (string?)i!["id"]));
        Assert.Equal(new string?[] { second.ToString() }, (await ListSubmissionsAsync(host.Authoring, form, "?handled=true&spam=false"))
            ["items"]!.AsArray().Select(i => (string?)i!["id"]));

        // A cursor belongs to its filters.
        (await host.Authoring.PostJson($"forms/{form}/submissions/handled", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(third.ToString()), ["handled"] = true,
        })).Expect(HttpStatusCode.OK);
        var handledPage = await ListSubmissionsAsync(host.Authoring, form, "?handled=true&limit=1");
        var handledNext = (string?)handledPage["next"];
        Assert.NotNull(handledNext);
        (await host.Authoring.GetJson($"forms/{form}/submissions?handled=false&limit=1&cursor={Uri.EscapeDataString(handledNext!)}"))
            .Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        (await host.Authoring.GetJson($"forms/{form}/submissions?handled=true&spam=true&limit=1&cursor={Uri.EscapeDataString(handledNext!)}"))
            .Problem(HttpStatusCode.BadRequest, "usage", "badCursor");

        // A deleted form's submissions stay readable under the title kept.
        (await host.Authoring.PostJson($"entries/{form}/delete")).Expect(HttpStatusCode.OK);
        var deleted = await ListSubmissionsAsync(host.Authoring, form, "?limit=10");
        Assert.Equal(5, deleted["items"]!.AsArray().Count);
        Assert.All(deleted["items"]!.AsArray(), item => Assert.Equal("Contact us", (string?)item!["formTitle"]));

        // A bad cursor is a usage problem.
        (await host.Authoring.GetJson($"forms/{form}/submissions?cursor=not-a-cursor"))
            .Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
    }

    [Fact]
    public async Task Get_submission_returns_answers_and_a_submission_outside_a_grant_is_not_found()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var inputs = new JsonArray(
            FormsSubmissions.ShortText("Your name", required: true, name: "fullName"),
            FormsSubmissions.Choice("topic", "Topic", new JsonArray(FormsSubmissions.Option("topic-a", "General")), required: true, name: "topic"),
            FormsSubmissions.Checkbox("agree", "I agree", required: true, name: "agree"));
        var main = await FormAsync(host, inputs);
        var other = await FormAsync(host, inputs, site: "other");
        var mainId = await SendAsync(root, token, main, new JsonObject
        {
            ["name"] = "Ada",
            ["topic"] = "topic-a",
            ["agree"] = "on",
        });
        var otherId = await SendAsync(root, token, other, new JsonObject
        {
            ["name"] = "Ola",
            ["topic"] = "topic-a",
            ["agree"] = "on",
        }, site: "other");

        var read = (await host.Authoring.GetJson($"forms/{main}/submissions/{mainId}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal((main, "main", "en", "Contact us"), ((string?)read["form"], (string?)read["site"], (string?)read["locale"], (string?)read["formTitle"]));
        var answers = read["answers"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal(["name", "topic", "agree"], answers.Select(a => (string?)a["key"]));
        Assert.Equal(("Your name", "fullName", "Ada"), ((string?)answers[0]["label"], (string?)answers[0]["name"], (string?)answers[0]["values"]![0]));
        Assert.Equal(("General", "I agree"), ((string?)answers[1]["options"]![0]!["label"], (string?)answers[2]["agreedText"]));

        // A mismatch of form and submission is the same as none.
        (await host.Authoring.GetJson($"forms/{other}/submissions/{mainId}"))
            .Problem(HttpStatusCode.NotFound, "not_found", "submission");
        (await host.Authoring.GetJson($"forms/{main}/submissions/{Guid.CreateVersion7()}"))
            .Problem(HttpStatusCode.NotFound, "not_found", "submission");

        using var reader = host.CreateAuthoringClient(await UserTokenAsync(host, "reader@example.com", "content:read", "forms:read"));
        (await reader.GetJson($"forms/{main}/submissions/{mainId}")).Expect(HttpStatusCode.OK);
        var outside = (await reader.GetJson($"forms/{other}/submissions/{otherId}"))
            .Problem(HttpStatusCode.NotFound, "not_found", "submission");
        Assert.DoesNotContain("Ola", outside.ToJsonString(), StringComparison.Ordinal);
        (await reader.GetJson($"forms/{other}/submissions")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
    }

    [Fact]
    public async Task Set_handled_marks_and_takes_back_and_two_people_change_the_same_submission_once()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormAsync(host);
        const string Secret = "UNIQUE-HANDLED-ANSWER-829";
        var id = await SendAsync(root, token, form, FormsSubmissions.GoodAnswers(Secret, "ada@example.com"));
        using var first = host.CreateAuthoringClient(await UserTokenAsync(host, "first@example.com", "content:read", "forms:read"));
        using var second = host.CreateAuthoringClient(await UserTokenAsync(host, "second@example.com", "content:read", "forms:read"));
        JsonObject Body(bool handled) => new() { ["form"] = form, ["submissions"] = new JsonArray(id.ToString()), ["handled"] = handled };

        var marked = (await first.PostJson($"forms/{form}/submissions/handled", Body(true))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal((1L, id.ToString()), ((long?)marked["changed"], (string?)marked["submissions"]![0]));
        Assert.DoesNotContain(Secret, marked.ToJsonString(), StringComparison.Ordinal);

        // The second person handling it changes nothing and doesn't take it from the first.
        var again = (await second.PostJson($"forms/{form}/submissions/handled", Body(true))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal((0L, 0), ((long?)again["changed"], again["submissions"]!.AsArray().Count));
        var read = (await second.GetJson($"forms/{form}/submissions/{id}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal((true, "first@example.com", "first@example.com"),
            ((bool?)read["handled"], (string?)read["handledBy"]!["id"], (string?)read["handledBy"]!["name"]));
        Assert.NotNull((string?)read["handledAt"]);
        var listed = await ListSubmissionsAsync(second, form);
        Assert.Equal(("first@example.com", "first@example.com"),
            ((string?)listed["items"]![0]!["handledBy"]!["id"], (string?)listed["items"]![0]!["handledBy"]!["name"]));

        // Taking it back clears both who and when.
        var takenBack = (await second.PostJson($"forms/{form}/submissions/handled", Body(false))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal((1L, id.ToString()), ((long?)takenBack["changed"], (string?)takenBack["submissions"]![0]));
        var after = (await second.GetJson($"forms/{form}/submissions/{id}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal((false, (string?)null, (string?)null), ((bool?)after["handled"], (string?)after["handledBy"], (string?)after["handledAt"]));

        // Marking it handled again works, and marking an id outside the form's grant is not found.
        (await first.PostJson($"forms/{form}/submissions/handled", Body(true))).Expect(HttpStatusCode.OK);
        using var reader = host.CreateAuthoringClient(await UserTokenAsync(host, "reader@example.com", "content:read", "forms:read"));
        var other = await FormAsync(host, site: "other");
        var otherId = await SendAsync(root, token, other, FormsSubmissions.GoodAnswers(), site: "other");
        (await reader.PostJson($"forms/{other}/submissions/handled", new JsonObject
        {
            ["form"] = other, ["submissions"] = new JsonArray(otherId.ToString()), ["handled"] = true,
        })).Problem(HttpStatusCode.NotFound, "not_found", "submission");
    }

    [Fact]
    public async Task Set_spam_moves_both_ways_sets_the_delete_time_from_received_and_says_when_a_submission_left_spam()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormAsync(host, retentionDays: 14);
        var receivedAt = host.Clock.GetUtcNow();
        var id = await SendAsync(root, token, form, FormsSubmissions.GoodAnswers(), spam: true);
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var read = await storage.BeginReadAsync(Ct))
        {
            var row = await read.Forms.GetAsync(id, host.Clock.GetUtcNow(), Ct);
            Assert.True(row!.Spam);
            Assert.Equal(receivedAt.AddDays(7), row.DeleteAt);
        }

        // Days later, saying it isn't spam restores the form's 14-day retention counted from when it was received.
        host.Clock.Advance(TimeSpan.FromDays(2));
        var unspammed = (await host.Authoring.PostJson($"forms/{form}/submissions/spam", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(id.ToString()), ["spam"] = false,
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal((1L, id.ToString()), ((long?)unspammed["changed"], (string?)unspammed["submissions"]![0]));
        await using (var read = await storage.BeginReadAsync(Ct))
        {
            var row = await read.Forms.GetAsync(id, host.Clock.GetUtcNow(), Ct);
            Assert.False(row!.Spam);
            Assert.Equal(receivedAt.AddDays(14), row.DeleteAt);
        }

        // Saying it twice changes nothing the second time.
        var twice = (await host.Authoring.PostJson($"forms/{form}/submissions/spam", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(id.ToString()), ["spam"] = false,
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal((0L, 0), ((long?)twice["changed"], twice["submissions"]!.AsArray().Count));

        // The store says in the same transaction which submissions actually left spam.
        var spamId = await SendAsync(root, token, form, FormsSubmissions.GoodAnswers(), spam: true);
        await using (var write = await storage.BeginAsync(Ct))
        {
            var left = await write.Forms.MarkSpamAsync("main", Guid.Parse(form), [spamId], false, host.Clock.GetUtcNow(), Ct);
            Assert.Equal([spamId], left.LeftSpam);
            Assert.Equal([spamId], left.Changed);
            await write.CommitAsync(Ct);
        }
        await using (var write = await storage.BeginAsync(Ct))
        {
            var none = await write.Forms.MarkSpamAsync("main", Guid.Parse(form), [spamId], false, host.Clock.GetUtcNow(), Ct);
            Assert.Empty(none.LeftSpam);
            Assert.Empty(none.Changed);
            await write.CommitAsync(Ct);
        }

        // Moving a normal submission into spam shortens its time to 7 days from when it was received.
        var normalId = await SendAsync(root, token, form, FormsSubmissions.GoodAnswers());
        var normalReceived = host.Clock.GetUtcNow();
        (await host.Authoring.PostJson($"forms/{form}/submissions/spam", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(normalId.ToString()), ["spam"] = true,
        })).Expect(HttpStatusCode.OK);
        await using (var read = await storage.BeginReadAsync(Ct))
        {
            var row = await read.Forms.GetAsync(normalId, host.Clock.GetUtcNow(), Ct);
            Assert.True(row!.Spam);
            Assert.Equal(normalReceived.AddDays(7), row.DeleteAt);
        }
    }

    [Fact]
    public async Task Delete_submissions_dry_runs_first_and_removes_them()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormAsync(host);
        const string Secret = "UNIQUE-DELETE-ANSWER-829";
        var id = await SendAsync(root, token, form, FormsSubmissions.GoodAnswers(Secret, "ada@example.com"));
        var body = new JsonObject { ["form"] = form, ["submissions"] = new JsonArray(id.ToString()) };

        var described = (await host.Authoring.GetJson("operations/forms.deleteSubmissions")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("destructive", true, true), ((string?)described["effect"], (bool?)described["destructive"], (bool?)described["noAgents"]));

        var dry = await host.Authoring.PostJson($"forms/{form}/submissions/delete?dryRun=true", body.DeepClone());
        dry.Expect(HttpStatusCode.OK);
        Assert.Equal((1L, id.ToString()), ((long?)dry.Json["changed"], (string?)dry.Json["submissions"]![0]));
        Assert.DoesNotContain(Secret, dry.Body!.ToJsonString(), StringComparison.Ordinal);
        var confirm = dry.Header("Aronia-Confirm-Token");
        Assert.NotNull(confirm);
        // A dry run rolled back: it is still there.
        (await host.Authoring.GetJson($"forms/{form}/submissions/{id}")).Expect(HttpStatusCode.OK);

        var real = await host.Authoring.PostJson($"forms/{form}/submissions/delete", body.DeepClone(),
            r => r.Headers.Add("Aronia-Confirm-Token", confirm!));
        real.Expect(HttpStatusCode.OK);
        Assert.Equal((1L, id.ToString()), ((long?)real.Json["changed"], (string?)real.Json["submissions"]![0]));
        (await host.Authoring.GetJson($"forms/{form}/submissions/{id}"))
            .Problem(HttpStatusCode.NotFound, "not_found", "submission");
        var list = await ListFormsAsync(host.Authoring);
        Assert.Equal((0L, 0L, 0L), ((long?)ItemOf(list, form)["submissions"], (long?)ItemOf(list, form)["unhandled"], (long?)ItemOf(list, form)["spam"]));
    }

    [Fact]
    public async Task Submissions_past_their_time_are_left_out_of_every_operation_counts_and_export()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormAsync(host, retentionDays: 1);
        var id = await SendAsync(root, token, form, FormsSubmissions.GoodAnswers("UNIQUE-EXPIRED-OPERATION-829", "ada@example.com"));
        host.Clock.Advance(TimeSpan.FromDays(2));

        var list = await ListFormsAsync(host.Authoring);
        Assert.Equal((0L, 0L, 0L), ((long?)ItemOf(list, form)["submissions"], (long?)ItemOf(list, form)["unhandled"], (long?)ItemOf(list, form)["spam"]));
        var submissions = await ListSubmissionsAsync(host.Authoring, form);
        Assert.Empty(submissions["items"]!.AsArray());
        Assert.Null(submissions["next"]);
        (await host.Authoring.GetJson($"forms/{form}/submissions/{id}"))
            .Problem(HttpStatusCode.NotFound, "not_found", "submission");
        var (exportResponse, exportText) = await ExportAsync(host.Authoring, form);
        Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode);
        Assert.Equal("\uFEFFreceived,locale\n", exportText);

        var body = new JsonObject { ["form"] = form, ["submissions"] = new JsonArray(id.ToString()) };
        (await host.Authoring.PostJson($"forms/{form}/submissions/handled", body.DeepClone()))
            .Problem(HttpStatusCode.NotFound, "not_found", "submission");
        (await host.Authoring.PostJson($"forms/{form}/submissions/spam", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(id.ToString()), ["spam"] = true,
        })).Problem(HttpStatusCode.NotFound, "not_found", "submission");
        (await host.Authoring.PostJson($"forms/{form}/submissions/delete?dryRun=true", body.DeepClone()))
            .Problem(HttpStatusCode.NotFound, "not_found", "submission");
    }

    [Fact]
    public async Task Export_submissions_writes_columns_per_input_history_and_each_answer_kind()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var inputs = new JsonArray(
            FormsSubmissions.ShortText("Name", required: true, name: "fullName"),
            FormsSubmissions.Input("emailA", "formShortTextInput", new JsonObject { ["label"] = "Email" }),
            FormsSubmissions.Input("emailB", "formShortTextInput", new JsonObject { ["label"] = "Email" }),
            FormsSubmissions.Choice("topic", "Topic", new JsonArray(FormsSubmissions.Option("topic-a", "General"), FormsSubmissions.Option("topic-b", "Help")), name: "topic"),
            FormsSubmissions.MultipleChoice("topics", "Topics", new JsonArray(FormsSubmissions.Option("topics-a", "General"), FormsSubmissions.Option("topics-b", "Help"))),
            FormsSubmissions.Checkbox("agree", "I agree", name: "agree"),
            FormsSubmissions.LongText("Message", required: false, name: "message"),
            FormsSubmissions.Input("changed", "formShortTextInput", new JsonObject { ["label"] = "Old label" }),
            FormsSubmissions.Input("removed", "formShortTextInput", new JsonObject { ["label"] = "Removed input" }),
            FormsSubmissions.Input("receivedInput", "formShortTextInput", new JsonObject { ["label"] = "received" }),
            FormsSubmissions.Input("localeInput", "formShortTextInput", new JsonObject { ["label"] = "locale" }));
        var form = await FormAsync(host, inputs);
        await SendAsync(root, token, form, new JsonObject
        {
            ["name"] = "Ada",
            ["emailA"] = "ada@example.com",
            ["emailB"] = "second@example.com",
            ["topic"] = "topic-a",
            ["topics"] = new JsonArray("topics-a", "topics-b"),
            ["agree"] = "on",
            ["message"] = "=SUM(A1:A2)",
            ["changed"] = "first",
            ["removed"] = "gone",
            ["receivedInput"] = "from input 1",
            ["localeInput"] = "locale input 1",
        });

        // Change one input's label and remove another.
        (await host.Authoring.PatchJson($"entries/{form}", new JsonObject
        {
            ["locale"] = "en",
            ["target"] = "shared",
            ["set"] = new JsonObject { ["inputs[k:changed].label"] = "New label" },
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "removed" }),
        })).Expect(HttpStatusCode.OK);
        await FormsSubmissions.PublishFormAsync(host, form);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await SendAsync(root, token, form, new JsonObject
        {
            ["name"] = "Ola",
            ["changed"] = "second",
        });

        var (response, text) = await ExportAsync(host.Authoring, form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("text/csv", response.Content.Headers.ContentType?.MediaType, StringComparison.Ordinal);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Contains(".csv", response.Content.Headers.ContentDisposition?.FileName ?? "", StringComparison.Ordinal);
        Assert.StartsWith("\uFEFF", text);
        var rows = ParseCsv(text);
        Assert.Equal(3, rows.Count);
        Assert.Equal(["received", "locale", "fullName", "Email", "Email", "topic", "Topics", "agree", "message", "Old label", "Removed input", "received", "locale", "New label"], rows[0]);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{7}Z$", rows[1][0]);
        Assert.Equal(["en", "Ada", "ada@example.com", "second@example.com", "General", "General; Help", "I agree", "'=SUM(A1:A2)", "first", "gone", "from input 1", "locale input 1", ""], rows[1][1..]);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{7}Z$", rows[2][0]);
        Assert.Equal(["en", "Ola", "", "", "", "", "", "", "", "", "", "", "second"], rows[2][1..]);
    }

    [Fact]
    public async Task Export_makes_each_formula_cell_harmless_and_keeps_plain_numbers_and_phones()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var inputs = new JsonArray(FormsSubmissions.Input("message", "formLongTextInput", new JsonObject { ["label"] = "Message", ["name"] = "message" }));
        var form = await FormAsync(host, inputs);
        var values = new[]
        {
            "=1+1",
            "+1+1",
            "-1+1",
            "@SUM(A1:A2)",
            "\t=1+1",
            "\n=1+1",
            "-42",
            "+47 12 34 56 78",
            "＝1+1",
            "＋1+1",
            "－1+1",
            "＠SUM(A1:A2)",
            "Hei;=1+1",
            "Hei; =1+1",
            "Hei;\"=1+1\"",
            "Hei;\t=1+1",
            "Hei;\n=1+1",
            "Hei;＝1+1",
            "He said \"hi\", ok",
        };
        foreach (var value in values)
        {
            await SendAsync(root, token, form, new JsonObject { ["message"] = value });
            host.Clock.Advance(TimeSpan.FromMinutes(1));
        }
        var (_, text) = await ExportAsync(host.Authoring, form);
        Assert.StartsWith("\uFEFF", text);
        var rows = ParseCsv(text);
        Assert.Equal(1 + values.Length, rows.Count);
        Assert.Equal(["received", "locale", "message"], rows[0]);
        var expected = new[]
        {
            "'=1+1",
            "'+1+1",
            "'-1+1",
            "'@SUM(A1:A2)",
            "'\t'=1+1",
            "'\n'=1+1",
            "-42",
            "+47 12 34 56 78",
            "'＝1+1",
            "'＋1+1",
            "'－1+1",
            "'＠SUM(A1:A2)",
            "Hei;'=1+1",
            "Hei; '=1+1",
            "Hei;\"'=1+1\"",
            "Hei;\t'=1+1",
            "Hei;\n'=1+1",
            "Hei;'＝1+1",
            "He said \"hi\", ok",
        };
        for (var i = 0; i < values.Length; i++)
        {
            Assert.Equal(expected[i], rows[i + 1][2]);
        }
        // Parsing with ; as the separator, as a Norwegian spreadsheet does, no cell starts with a formula character.
        var bySemicolon = ParseCsv(text, ';');
        Assert.DoesNotContain(bySemicolon.SelectMany(r => r), c => "=+-@＝＋－＠".Contains(c.TrimStart(' ', '"').FirstOrDefault()));
        Assert.Contains(bySemicolon.SelectMany(r => r), c => c.TrimStart(' ', '"').StartsWith("'=1+1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Export_streams_more_rows_than_one_batch()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormAsync(host);
        var storage = host.Services.GetRequiredService<IStorage>();
        var formId = Guid.Parse(form);
        var start = host.Clock.GetUtcNow();
        var total = FormCsv.Batch + 5;
        await using (var write = await storage.BeginAsync(Ct))
        {
            for (var i = 0; i < total; i++)
            {
                var at = start.AddSeconds(i);
                var answers = new List<FormSubmissionAnswer>
                {
                    new("name", "Name", "name", [$"Visitor {i}"], [], null),
                };
                await write.Forms.StoreAsync(new FormSubmissionRow(Guid.CreateVersion7(at), "main", "en", formId, "Contact us", answers,
                    at, at.AddDays(30), at.AddDays(30), false, null, null, "Thank you.", null), Ct);
            }
            await write.CommitAsync(Ct);
        }
        var (response, text) = await ExportAsync(host.Authoring, form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rows = ParseCsv(text);
        Assert.Equal(total + 1, rows.Count);
        Assert.Equal(["received", "locale", "name"], rows[0]);
        Assert.Equal("Visitor 0", rows[1][2]);
        Assert.Equal($"Visitor {total - 1}", rows[total][2]);
    }

    [Fact]
    public async Task Recipients_are_checked_deduplicated_kept_in_their_own_table_and_audited_without_addresses()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormAsync(host);
        var reader = await UserTokenAsync(host, "reader@example.com", "content:read", "forms:read");
        using var client = host.CreateAuthoringClient(reader);

        var initially = (await client.GetJson($"forms/{form}/recipients")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal((form, "main"), ((string?)initially["form"], (string?)initially["site"]));
        Assert.Empty(initially["recipients"]!.AsArray());

        const string First = "owner@example.com";
        const string Second = "backup@example.com";
        var set = (await client.PutJson($"forms/{form}/recipients", new JsonObject
        {
            ["form"] = form, ["recipients"] = new JsonArray(" " + First + " ", Second),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal((form, 2L), ((string?)set["form"], (long?)set["count"]));
        Assert.DoesNotContain(First, set.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Second, set.ToJsonString(), StringComparison.Ordinal);

        var read = (await client.GetJson($"forms/{form}/recipients")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([First, Second], read["recipients"]!.AsArray().Select(r => (string?)r));

        // A change applies at once and the event log names who changed them, never the addresses.
        var payload = await Database.ScalarTextAsync(host, "SELECT payload::text FROM aronia.events WHERE type = 'form.recipientsChanged' ORDER BY position DESC LIMIT 1");
        var actor = await Database.ScalarTextAsync(host, "SELECT actor::text FROM aronia.events WHERE type = 'form.recipientsChanged' ORDER BY position DESC LIMIT 1");
        Assert.NotNull(payload);
        Assert.Contains("reader@example.com", actor!, StringComparison.Ordinal);
        var payloadJson = JsonNode.Parse(payload!)!.AsObject();
        Assert.Equal((form, "main", 2L), ((string?)payloadJson["form"], (string?)payloadJson["site"], (long?)payloadJson["count"]));
        Assert.DoesNotContain(First, payload!, StringComparison.Ordinal);
        Assert.DoesNotContain(Second, payload!, StringComparison.Ordinal);

        // Bad address: refused without repeating the address.
        const string Bad = "not-an-address-829@";
        var bad = (await client.PutJson($"forms/{form}/recipients", new JsonObject
        {
            ["form"] = form, ["recipients"] = new JsonArray(Bad),
        })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/recipients/0", (string?)bad["errors"]![0]!["pointer"]);
        Assert.DoesNotContain(Bad, bad.ToJsonString(), StringComparison.Ordinal);

        // The same address twice (also in another case) is refused without repeating it.
        var doubled = (await client.PutJson($"forms/{form}/recipients", new JsonObject
        {
            ["form"] = form, ["recipients"] = new JsonArray(First, First.ToUpperInvariant()),
        })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/recipients/1", (string?)doubled["errors"]![0]!["pointer"]);
        Assert.DoesNotContain(First, doubled.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal([First, Second], (await client.GetJson($"forms/{form}/recipients")).Expect(HttpStatusCode.OK).Json["recipients"]!.AsArray().Select(r => (string?)r));

        // More than 50 is refused.
        var tooMany = new JsonArray([.. Enumerable.Range(0, 51).Select(i => (JsonNode)$"person{i}@example.com")]);
        var refused = (await client.PutJson($"forms/{form}/recipients", new JsonObject
        {
            ["form"] = form, ["recipients"] = tooMany,
        })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/recipients", (string?)refused["errors"]![0]!["pointer"]);
        Assert.Equal(2, (await client.GetJson($"forms/{form}/recipients")).Expect(HttpStatusCode.OK).Json["recipients"]!.AsArray().Count);

        // Exactly 50 is kept, and an empty list clears them.
        var fifty = new JsonArray([.. Enumerable.Range(0, 50).Select(i => (JsonNode)$"person{i}@example.com")]);
        Assert.Equal(50L, (long?)(await client.PutJson($"forms/{form}/recipients", new JsonObject
        {
            ["form"] = form, ["recipients"] = fifty.DeepClone(),
        })).Expect(HttpStatusCode.OK).Json["count"]);
        var cleared = (await client.PutJson($"forms/{form}/recipients", new JsonObject
        {
            ["form"] = form, ["recipients"] = new JsonArray(),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(0L, (long?)cleared["count"]);
        Assert.Empty((await client.GetJson($"forms/{form}/recipients")).Expect(HttpStatusCode.OK).Json["recipients"]!.AsArray());

        // A form outside the grant is not found.
        var other = await FormAsync(host, site: "other");
        (await client.GetJson($"forms/{other}/recipients")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await client.PutJson($"forms/{other}/recipients", new JsonObject
        {
            ["form"] = other, ["recipients"] = new JsonArray(First),
        })).Problem(HttpStatusCode.NotFound, "not_found", "entry");

        // Recipients of a form whose entry is gone for good are removed.
        await using (var write = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await write.Forms.ReplaceRecipientsAsync("main", Guid.CreateVersion7(), [First], null, Ct);
            await write.CommitAsync(Ct);
        }
        await using (var write = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            Assert.True(await write.Forms.DeleteRecipientsWithoutFormAsync(Ct) >= 1);
            await write.CommitAsync(Ct);
        }
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.forms_recipients WHERE form_id NOT IN (SELECT id FROM aronia.entries)"));
    }
    [Fact]
    public async Task Set_recipients_with_expected_refuses_when_the_stored_list_changed_in_any_order()
    {
        await using var host = await StartAsync();
        var form = await FormAsync(host);
        using var client = host.CreateAuthoringClient(await UserTokenAsync(host, "reader@example.com", "content:read", "forms:read"));
        Task<Reply> Put(JsonArray recipients, JsonArray? expected = null)
        {
            var body = new JsonObject { ["form"] = form, ["recipients"] = recipients };
            if (expected is not null)
            {
                body["expected"] = expected;
            }
            return client.PutJson($"forms/{form}/recipients", body);
        }

        (await Put(new JsonArray("a@example.com", "b@example.com"), new JsonArray())).Expect(HttpStatusCode.OK);
        // The same addresses in another order are still the list the caller read.
        (await Put(new JsonArray("c@example.com"), new JsonArray("b@example.com", "a@example.com"))).Expect(HttpStatusCode.OK);
        var events = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'form.recipientsChanged'");
        (await Put(new JsonArray("d@example.com"), new JsonArray("a@example.com", "b@example.com")))
            .Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
        Assert.Equal(events, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'form.recipientsChanged'"));
        var stored = (await client.GetJson($"forms/{form}/recipients")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["c@example.com"], stored["recipients"]!.AsArray().Select(r => (string?)r));
    }

    [Fact]
    public async Task Forms_list_counts_with_the_same_number_of_queries_for_few_and_many_forms()
    {
        await using var host = await StartAsync();
        await FormAsync(host, title: "One");
        await FormAsync(host, title: "Two");
        // A first call warms what the host reads once.
        await ListFormsAsync(host.Authoring);
        var few = await StatementsAsync(host, () => ListFormsAsync(host.Authoring));
        for (var i = 0; i < 8; i++)
        {
            await FormAsync(host, title: $"Form {i}");
        }
        var many = await StatementsAsync(host, () => ListFormsAsync(host.Authoring));
        Assert.Equal(few, many);
    }

    [Fact]
    public async Task Delete_submissions_binds_its_confirm_token_to_ids_and_received_times_not_handled_or_spam()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormAsync(host);
        var storage = host.Services.GetRequiredService<IStorage>();
        var first = await SendAsync(root, token, form, FormsSubmissions.GoodAnswers());
        var body = new JsonObject { ["form"] = form, ["submissions"] = new JsonArray(first.ToString()) };

        // Handled and spam changes between the dry run and the real call do not make the token stale.
        var dry = await host.Authoring.PostJson($"forms/{form}/submissions/delete?dryRun=true", body.DeepClone());
        dry.Expect(HttpStatusCode.OK);
        var confirm = dry.Header("Aronia-Confirm-Token");
        Assert.NotNull(confirm);
        (await host.Authoring.PostJson($"forms/{form}/submissions/handled", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(first.ToString()), ["handled"] = true,
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"forms/{form}/submissions/spam", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(first.ToString()), ["spam"] = true,
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"forms/{form}/submissions/delete", body.DeepClone(),
            r => r.Headers.Add("Aronia-Confirm-Token", confirm!))).Expect(HttpStatusCode.OK);

        // A submission sent again with the same id (a new received time) after the dry run makes the old token stale.
        var second = await SendAsync(root, token, form, FormsSubmissions.GoodAnswers());
        var body2 = new JsonObject { ["form"] = form, ["submissions"] = new JsonArray(second.ToString()) };
        var dry2 = await host.Authoring.PostJson($"forms/{form}/submissions/delete?dryRun=true", body2.DeepClone());
        dry2.Expect(HttpStatusCode.OK);
        var confirm2 = dry2.Header("Aronia-Confirm-Token")!;
        var formId = Guid.Parse(form);
        var now = host.Clock.GetUtcNow();
        await using (var write = await storage.BeginAsync(Ct))
        {
            await write.Forms.DeleteAsync("main", formId, [second], now, Ct);
            var again = now.AddMinutes(5);
            await write.Forms.StoreAsync(new FormSubmissionRow(second, "main", "en", formId, "Contact us",
                [new FormSubmissionAnswer("name", "Name", "name", ["Again"], [], null)], again, again.AddDays(30), again.AddDays(30), false, null, null, "Thank you.", null), Ct);
            await write.CommitAsync(Ct);
        }
        (await host.Authoring.PostJson($"forms/{form}/submissions/delete", body2.DeepClone(),
            r => r.Headers.Add("Aronia-Confirm-Token", confirm2)))
            .Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        (await host.Authoring.GetJson($"forms/{form}/submissions/{second}")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Set_recipients_at_once_with_the_same_expected_lets_exactly_one_win()
    {
        await using var host = await StartAsync();
        var form = await FormAsync(host);
        using var first = host.CreateAuthoringClient(await UserTokenAsync(host, "first@example.com", "content:read", "forms:read"));
        using var second = host.CreateAuthoringClient(await UserTokenAsync(host, "second@example.com", "content:read", "forms:read"));
        var current = new List<string> { "base@example.com" };
        (await first.PutJson($"forms/{form}/recipients", new JsonObject
        {
            ["form"] = form,
            ["recipients"] = new JsonArray([.. current.Select(a => (JsonNode)a)]),
        })).Expect(HttpStatusCode.OK);

        JsonObject Body(string address) => new()
        {
            ["form"] = form,
            ["recipients"] = new JsonArray(address),
            ["expected"] = new JsonArray([.. current.Select(a => (JsonNode)a)]),
        };

        for (var round = 0; round < 3; round++)
        {
            var left = $"left-{round}@example.com";
            var right = $"right-{round}@example.com";
            async Task<(string Address, Reply Reply)> Save(HttpClient client, string address) =>
                (address, await client.PutJson($"forms/{form}/recipients", Body(address)));
            var outcomes = await Task.WhenAll(Task.Run(() => Save(first, left), Ct), Task.Run(() => Save(second, right), Ct));
            Assert.Equal(1, outcomes.Count(o => o.Reply.Status == HttpStatusCode.OK));
            Assert.Equal(1, outcomes.Count(o => o.Reply.Status == HttpStatusCode.Conflict));
            outcomes.Single(o => o.Reply.Status == HttpStatusCode.Conflict).Reply.Problem(HttpStatusCode.Conflict, "conflict", "concurrentChange");
            var winner = outcomes.Single(o => o.Reply.Status == HttpStatusCode.OK).Address;
            var stored = (await first.GetJson($"forms/{form}/recipients")).Expect(HttpStatusCode.OK).Json;
            current = stored["recipients"]!.AsArray().Select(r => (string)r!).ToList();
            Assert.Equal([winner], current);
        }
    }

    [Fact]
    public async Task Two_recipient_saves_at_once_both_succeed_and_the_last_stands_whole()
    {
        await using var host = await StartAsync();
        var form = await FormAsync(host);
        var formId = Guid.Parse(form);
        var storage = host.Services.GetRequiredService<IStorage>();
        for (var round = 0; round < 3; round++)
        {
            var first = new[] { $"{round}-a@example.com", $"{round}-b@example.com", $"{round}-c@example.com" };
            var second = new[] { $"{round}-x@example.com", $"{round}-y@example.com", $"{round}-z@example.com" };
            async Task Save(IReadOnlyList<string> list)
            {
                await using var session = await storage.BeginAsync(Ct);
                await session.Forms.ReplaceRecipientsAsync("main", formId, list, null, Ct);
                await session.CommitAsync(Ct);
            }
            await Task.WhenAll(Task.Run(() => Save(first), Ct), Task.Run(() => Save(second), Ct));
            await using var read = await storage.BeginReadAsync(Ct);
            var row = await read.Forms.GetRecipientsAsync(formId, Ct);
            Assert.NotNull(row);
            Assert.Equal(3, row!.Recipients.Count);
            Assert.True(row.Recipients.SequenceEqual(first) || row.Recipients.SequenceEqual(second),
                $"A save was mixed: {string.Join(", ", row.Recipients)}");
        }
    }

    [Fact]
    public async Task Changes_of_one_forms_submissions_in_opposite_id_orders_both_succeed()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormAsync(host);
        var formId = Guid.Parse(form);
        var ids = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            ids.Add(await SendAsync(root, token, form, FormsSubmissions.GoodAnswers()));
            host.Clock.Advance(TimeSpan.FromSeconds(1));
        }
        var ascending = ids.OrderBy(id => id.ToString("N"), StringComparer.Ordinal).ToList();
        var descending = ascending.AsEnumerable().Reverse().ToList();
        var storage = host.Services.GetRequiredService<IStorage>();
        for (var round = 0; round < 3; round++)
        {
            var handled = round % 2 == 0;
            var spam = round % 2 == 0;
            async Task ChangeHandled()
            {
                await using var session = await storage.BeginAsync(Ct);
                await session.Forms.MarkHandledAsync("main", formId, descending, handled, "first@example.com", host.Clock.GetUtcNow(), Ct);
                await session.CommitAsync(Ct);
            }
            async Task ChangeSpam()
            {
                await using var session = await storage.BeginAsync(Ct);
                await session.Forms.MarkSpamAsync("main", formId, ascending, spam, host.Clock.GetUtcNow(), Ct);
                await session.CommitAsync(Ct);
            }
            await Task.WhenAll(Task.Run(ChangeHandled, Ct), Task.Run(ChangeSpam, Ct));
        }
        await using var read = await storage.BeginReadAsync(Ct);
        Assert.Equal(6, (await read.Forms.GetManyAsync(ids, host.Clock.GetUtcNow(), Ct)).Count);
    }

    [Fact]
    public async Task Lists_and_export_use_the_forms_index_without_sorting()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormAsync(host);
        for (var i = 0; i < 5; i++)
        {
            await SendAsync(root, token, form, FormsSubmissions.GoodAnswers());
            host.Clock.Advance(TimeSpan.FromSeconds(1));
        }
        await using var db = await TestDb.OpenAsync(host);
        var formId = Guid.Parse(form);
        var now = host.Clock.GetUtcNow();
        string[] queries =
        [
            "SELECT id FROM aronia.forms_submissions WHERE site_id = $1 AND form_id = $2 AND delete_at > $3 ORDER BY received_at DESC, id DESC LIMIT 50",
            "SELECT id FROM aronia.forms_submissions WHERE site_id = $1 AND form_id = $2 AND delete_at > $3 ORDER BY received_at ASC, id ASC LIMIT 50",
        ];
        foreach (var query in queries)
        {
            var sql = db.Of("EXPLAIN " + query, "EXPLAIN QUERY PLAN " + query.Replace("aronia.", "", StringComparison.Ordinal));
            await using var command = db.Command(sql, "main", formId, now);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            var lines = new List<string>();
            while (await reader.ReadAsync(Ct))
            {
                lines.Add(db.IsSqlite ? reader.GetString(3) : reader.GetString(0));
            }
            Assert.NotEmpty(lines);
            Assert.DoesNotContain(lines, line => line.Contains("Sort", StringComparison.OrdinalIgnoreCase) || line.Contains("TEMP B-TREE", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task Publishing_a_form_without_a_site_is_refused_by_the_forms_check()
    {
        await using var host = await StartAsync();
        var created = await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = FormsSubmissions.FormFields(),
        });
        created.Expect(HttpStatusCode.Created);
        var form = (string)created.Json["entry"]!["id"]!;
        var refused = (await host.Authoring.PostJson($"entries/{form}/publish", new JsonObject { ["locales"] = new JsonArray("en") }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "checkFailed");
        Assert.Contains("Create the form in a site", refused.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains(refused["errors"]!.AsArray(), e => (string?)e!["pointer"] == "/entry");
    }

    [Fact]
    public async Task The_submission_endpoint_is_unavailable_for_a_shared_form_and_for_a_form_of_another_site()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var other = await FormAsync(host, site: "other");
        FormsSubmissions.ExpectUnavailable(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), other, FormsSubmissions.GoodAnswers(), site: "main")));

        var shared = await FormAsync(host);
        var id = Guid.Parse(shared);
        await Database.ExecuteAsync(host, TestDb.Either(
            "UPDATE aronia.entries SET site_id = NULL WHERE id = $1",
            "UPDATE entries SET site_id = NULL WHERE id = $1"), id);
        await Database.ExecuteAsync(host, TestDb.Either(
            "UPDATE aronia.published_documents SET site_id = NULL WHERE entry_id = $1",
            "UPDATE published_documents SET site_id = NULL WHERE entry_id = $1"), id);
        FormsSubmissions.ExpectUnavailable(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), shared, FormsSubmissions.GoodAnswers(), site: "main")));
    }

    [Fact]
    public async Task Forms_list_says_what_the_caller_may_open()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var main = await FormAsync(host, title: "Main form");
        var other = await FormAsync(host, site: "other", title: "Other form");
        (await host.Authoring.PostJson($"entries/{main}/locales", new JsonObject
        {
            ["locale"] = "nb", ["target"] = "shared", ["fields"] = FormsSubmissions.FormFields(title: "Hovedskjema"),
        })).Expect(HttpStatusCode.Created);
        await FormsSubmissions.PublishFormAsync(host, main, "en", "nb");
        var english = await SendAsync(root, token, main, FormsSubmissions.GoodAnswers("Ada", "ada@example.com"));
        const string NorwegianSecret = "HEMMELIG-NORSK-831";
        var norwegian = await SendAsync(root, token, main,
            FormsSubmissions.GoodAnswers(NorwegianSecret, "norsk@example.com"), locale: "nb");
        await SendAsync(root, token, other, FormsSubmissions.GoodAnswers(), site: "other");

        var everything = await ListFormsAsync(host.Authoring);
        Assert.Equal("whole", (string?)ItemOf(everything, main)["access"]);
        Assert.Equal("whole", (string?)ItemOf(everything, other)["access"]);

        using var reader = host.CreateAuthoringClient(await UserTokenAsync(host, "reader@example.com", "content:read", "forms:read"));
        var read = await ListFormsAsync(reader);
        Assert.Equal("whole", (string?)ItemOf(read, main)["access"]);
        Assert.DoesNotContain(read["items"]!.AsArray(), i => (string?)i!["id"] == other);

        using var mixed = host.CreateAuthoringClient(await UserTokenAsync(host, "mixed@example.com", "content:read", "forms:read"));
        var mixedList = await ListFormsAsync(mixed);
        Assert.Equal("whole", (string?)ItemOf(mixedList, main)["access"]);
        Assert.Equal("none", (string?)ItemOf(mixedList, other)["access"]);

        using var locale = host.CreateAuthoringClient(await UserTokenAsync(host, "locale@example.com", "content:read", "forms:read"));
        var localeList = await ListFormsAsync(locale);
        Assert.Equal("locales", (string?)ItemOf(localeList, main)["access"]);
        Assert.Null(ItemOf(localeList, main)["submissions"]);
        var localeSubmissions = await ListSubmissionsAsync(locale, main);
        var kept = Assert.Single(localeSubmissions["items"]!.AsArray());
        Assert.Equal(english.ToString(), (string?)kept!["id"]);
        Assert.Equal("Ada", (string?)kept["summary"]![0]!["text"]);
        Assert.DoesNotContain(NorwegianSecret, localeSubmissions.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("norsk@example.com", localeSubmissions.ToJsonString(), StringComparison.Ordinal);
        (await locale.GetJson($"forms/{main}/submissions/{norwegian}")).Problem(HttpStatusCode.NotFound, "not_found", "submission");
        (await locale.GetJson($"forms/{main}/submissions/export")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await locale.GetJson($"forms/{main}/recipients")).Problem(HttpStatusCode.NotFound, "not_found", "entry");

        using var contentOnly = host.CreateAuthoringClient(await UserTokenAsync(host, "content-only@example.com", "content:read"));
        var contentList = await ListFormsAsync(contentOnly);
        Assert.Equal("none", (string?)ItemOf(contentList, main)["access"]);
    }

    [Fact]
    public async Task A_form_without_a_site_is_listed_with_zero_counts_and_its_operations_are_not_found()
    {
        await using var host = await StartAsync();
        var created = await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = FormsSubmissions.FormFields(),
        });
        created.Expect(HttpStatusCode.Created);
        var form = (string)created.Json["entry"]!["id"]!;
        var formId = Guid.Parse(form);
        var at = host.Clock.GetUtcNow();
        var submissionId = Guid.CreateVersion7(at);
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var write = await storage.BeginAsync(Ct))
        {
            await write.Forms.StoreAsync(new FormSubmissionRow(submissionId, "main", "en", formId, "Contact us",
                [new FormSubmissionAnswer("name", "Name", "name", ["Hidden"], [], null)], at, at.AddDays(30), at.AddDays(30), false, null, null, "Thank you.", null), Ct);
            await write.CommitAsync(Ct);
        }

        var list = await ListFormsAsync(host.Authoring);
        var item = ItemOf(list, form);
        Assert.Equal((null, "Contact us", "none"), ((string?)item["site"], (string?)item["title"], (string?)item["access"]));
        Assert.Equal((0L, 0L, 0L), ((long?)item["submissions"], (long?)item["unhandled"], (long?)item["spam"]));

        using var reader = host.CreateAuthoringClient(await UserTokenAsync(host, "reader@example.com", "content:read", "forms:read"));
        var readerList = await ListFormsAsync(reader);
        Assert.DoesNotContain(readerList["items"]!.AsArray(), i => (string?)i!["id"] == form);

        (await host.Authoring.GetJson($"forms/{form}/submissions")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await host.Authoring.GetJson($"forms/{form}/submissions/{submissionId}")).Problem(HttpStatusCode.NotFound, "not_found", "submission");
        (await host.Authoring.PostJson($"forms/{form}/submissions/handled", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(submissionId.ToString()), ["handled"] = true,
        })).Problem(HttpStatusCode.NotFound, "not_found", "submission");
        (await host.Authoring.PostJson($"forms/{form}/submissions/spam", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(submissionId.ToString()), ["spam"] = true,
        })).Problem(HttpStatusCode.NotFound, "not_found", "submission");
        (await host.Authoring.PostJson($"forms/{form}/submissions/delete?dryRun=true", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(submissionId.ToString()),
        })).Problem(HttpStatusCode.NotFound, "not_found", "submission");
        (await host.Authoring.GetJson($"forms/{form}/submissions/export")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await host.Authoring.GetJson($"forms/{form}/recipients")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await host.Authoring.PutJson($"forms/{form}/recipients", new JsonObject
        {
            ["form"] = form, ["recipients"] = new JsonArray("owner@example.com"),
        })).Problem(HttpStatusCode.NotFound, "not_found", "entry");
    }

    [Fact]
    public async Task A_form_gone_for_good_takes_the_site_of_its_submissions()
    {
        await using var host = await StartAsync();
        var formId = Guid.CreateVersion7();
        var submissionId = Guid.CreateVersion7();
        var at = host.Clock.GetUtcNow();
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var write = await storage.BeginAsync(Ct))
        {
            await write.Forms.StoreAsync(new FormSubmissionRow(submissionId, "main", "en", formId, "Main form",
                [new FormSubmissionAnswer("name", "Name", "name", ["Main answer"], [], null)], at, at.AddDays(30), at.AddDays(30), false, null, null, "Thank you.", null), Ct);
            await write.CommitAsync(Ct);
        }

        var everything = await ListFormsAsync(host.Authoring);
        var item = Assert.Single(everything["items"]!.AsArray().OfType<JsonObject>(), i => (string?)i["id"] == formId.ToString());
        Assert.Equal(("main", 1L, "whole"), ((string?)item["site"], (long?)item["submissions"], (string?)item["access"]));

        using var reader = host.CreateAuthoringClient(await UserTokenAsync(host, "reader@example.com", "content:read", "forms:read"));
        var readerList = await ListFormsAsync(reader);
        var readerItem = Assert.Single(readerList["items"]!.AsArray().OfType<JsonObject>(), i => (string?)i["id"] == formId.ToString());
        Assert.Equal("main", (string?)readerItem["site"]);

        var listed = await ListSubmissionsAsync(reader, formId.ToString());
        Assert.Equal([submissionId.ToString()], listed["items"]!.AsArray().Select(i => (string?)i!["id"]));
        (await reader.GetJson($"forms/{formId}/submissions/{submissionId}")).Expect(HttpStatusCode.OK);
        (await reader.PostJson($"forms/{formId}/submissions/handled", new JsonObject
        {
            ["form"] = formId.ToString(), ["submissions"] = new JsonArray(submissionId.ToString()), ["handled"] = true,
        })).Expect(HttpStatusCode.OK);
        var (response, text) = await ExportAsync(host.Authoring, formId.ToString());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Main answer", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Slow_unread_exports_hold_no_operations_connection()
    {
        await using var host = await FormsSubmissions.StartAsync(AccessConfig(), configure: cms => cms.WithSmallestBudget());
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormAsync(host, new JsonArray(FormsSubmissions.Input("message", "formLongTextInput",
            new JsonObject { ["label"] = "Message", ["name"] = "message" })), title: "Export load");
        var formId = Guid.Parse(form);
        var start = host.Clock.GetUtcNow();
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var write = await storage.BeginAsync(Ct))
        {
            for (var i = 0; i < 300; i++)
            {
                var at = start.AddSeconds(i);
                var answers = new List<FormSubmissionAnswer>
                {
                    new("message", "Message", "message", [new string('x', 400) + i], [], null),
                };
                await write.Forms.StoreAsync(new FormSubmissionRow(Guid.CreateVersion7(at), "main", "en", formId, "Export load", answers,
                    at, at.AddDays(30), at.AddDays(30), false, null, null, "Thank you.", null), Ct);
            }
            await write.CommitAsync(Ct);
        }
        using var client = host.CreateAuthoringClient();
        var responses = new List<HttpResponseMessage>();
        try
        {
            for (var i = 0; i < 3; i++)
            {
                responses.Add(await client.GetAsync($"forms/{form}/submissions/export", HttpCompletionOption.ResponseHeadersRead, Ct)
                    .WaitAsync(TimeSpan.FromSeconds(20), Ct));
            }
            FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
                FormsSubmissions.Submission(Guid.CreateVersion7(), form, new JsonObject { ["message"] = "while exporting" })));
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    [Fact]
    public async Task An_export_without_submissions_has_the_mark_and_both_headers_and_a_new_etag()
    {
        await using var host = await StartAsync();
        var form = await FormAsync(host);
        var first = await host.Authoring.GetAsync($"forms/{form}/submissions/export", Ct);
        var second = await host.Authoring.GetAsync($"forms/{form}/submissions/export", Ct);
        using (first)
        using (second)
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
            Assert.Equal("\uFEFFreceived,locale\n", Encoding.UTF8.GetString(await first.Content.ReadAsByteArrayAsync(Ct)));
            Assert.NotEqual(first.Headers.ETag, second.Headers.ETag);
        }
    }

    [Fact]
    public async Task An_export_fixes_its_columns_and_upper_position_and_leaves_out_deleted_rows()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var inputs = new JsonArray(
            FormsSubmissions.Input("a", "formShortTextInput", new JsonObject { ["label"] = "First", ["name"] = "a" }),
            FormsSubmissions.Input("b", "formShortTextInput", new JsonObject { ["label"] = "Second", ["name"] = "b" }));
        var form = await FormAsync(host, inputs);
        var formId = Guid.Parse(form);
        var kept = await SendAsync(root, token, form, new JsonObject { ["a"] = "kept", ["b"] = "kept b" });
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var deleted = await SendAsync(root, token, form, new JsonObject { ["a"] = "deleted", ["b"] = "deleted b" });

        var storage = host.Services.GetRequiredService<IStorage>();
        var opened = await FormCsv.OpenAsync(storage, host.Clock, "main", formId, null, Ct);
        var first = new byte[8192];
        var read = await opened.Content.ReadAsync(first, Ct);
        var header = Encoding.UTF8.GetString(first, 0, read);
        Assert.Equal("\uFEFFreceived,locale,a,b\n", header);

        // After the first pass, one row is deleted and a newer row brings a new column: neither shows.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var later = host.Clock.GetUtcNow();
        await using (var write = await storage.BeginAsync(Ct))
        {
            await write.Forms.DeleteAsync("main", formId, [deleted], later, Ct);
            await write.Forms.StoreAsync(new FormSubmissionRow(Guid.CreateVersion7(later), "main", "en", formId, "Contact us",
                [new FormSubmissionAnswer("c", "Later column", "c", ["new answer"], [], null)], later, later.AddDays(30), later.AddDays(30),
                false, null, null, "Thank you.", null), Ct);
            await write.CommitAsync(Ct);
        }
        using var rest = new MemoryStream();
        await opened.Content.CopyToAsync(rest, Ct);
        var body = Encoding.UTF8.GetString(rest.ToArray());
        Assert.Contains("kept", body, StringComparison.Ordinal);
        Assert.DoesNotContain("deleted", body, StringComparison.Ordinal);
        Assert.DoesNotContain("new answer", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Later column", body, StringComparison.Ordinal);
        await opened.Content.DisposeAsync();
    }

    [Fact]
    public async Task List_and_changes_read_no_answers()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormAsync(host);
        var id = await SendAsync(root, token, form, FormsSubmissions.GoodAnswers());
        // Valid JSON that isn't a list of answers: reading the answers column would throw when it is decoded.
        await Database.ExecuteAsync(host, TestDb.Either(
            "UPDATE aronia.forms_submissions SET answers = '{}'::jsonb WHERE id = $1",
            "UPDATE forms_submissions SET answers = '{}' WHERE id = $1"), id);
        var storage = host.Services.GetRequiredService<IStorage>();
        var now = host.Clock.GetUtcNow();
        await using var read = await storage.BeginReadAsync(Ct);
        var list = await read.Forms.ListAsync("main", Guid.Parse(form), null, null, now, null, null, 10,
            FormSubmissionOrder.NewestFirst, includeAnswers: false, Ct);
        Assert.Single(list);
        Assert.Equal([("Name", "Ada"), ("Email", "ada@example.com")], list[0].Summary.Select(s => (s.Label, s.Text)));
        Assert.Equal([("Name", "Ada"), ("Email", "ada@example.com")], Assert.Single(await read.Forms.GetManyAsync([id], now, Ct)).Summary.Select(s => (s.Label, s.Text)));
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(async () => await read.Forms.GetAsync(id, now, Ct));
    }

    [Fact]
    public async Task Changing_submissions_with_an_empty_list_still_checks_the_grant()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var main = await FormAsync(host);
        await SendAsync(root, token, main, FormsSubmissions.GoodAnswers());
        var other = await FormAsync(host, site: "other");

        async Task<Reply> CallAsync(HttpClient client, string form, string operation)
        {
            return operation switch
            {
                "handled" => await client.PostJson($"forms/{form}/submissions/handled", new JsonObject
                {
                    ["form"] = form, ["submissions"] = new JsonArray(), ["handled"] = true,
                }),
                "spam" => await client.PostJson($"forms/{form}/submissions/spam", new JsonObject
                {
                    ["form"] = form, ["submissions"] = new JsonArray(), ["spam"] = true,
                }),
                _ => await client.PostJson($"forms/{form}/submissions/delete?dryRun=true", new JsonObject
                {
                    ["form"] = form, ["submissions"] = new JsonArray(),
                }),
            };
        }

        // A form of another site, and a form left out by the types or own-entries limit, is not found even with no ids.
        var otherReader = await UserTokenAsync(host, "reader@example.com", "content:read", "forms:read");
        using (var client = host.CreateAuthoringClient(otherReader))
        {
            foreach (var operation in new[] { "handled", "spam", "delete" })
            {
                (await CallAsync(client, other, operation)).Problem(HttpStatusCode.NotFound, "not_found", "submission");
            }
        }
        foreach (var user in new[] { "type-limited@example.com", "own-limited@example.com" })
        {
            using var client = host.CreateAuthoringClient(await UserTokenAsync(host, user, "content:read", "forms:read"));
            foreach (var operation in new[] { "handled", "spam", "delete" })
            {
                (await CallAsync(client, main, operation)).Problem(HttpStatusCode.NotFound, "not_found", "submission");
            }
        }
        // The same empty call on a form the actor reaches is an ordinary no-op.
        using (var client = host.CreateAuthoringClient(await UserTokenAsync(host, "reader@example.com", "content:read", "forms:read")))
        {
            foreach (var operation in new[] { "handled", "spam", "delete" })
            {
                var reply = await CallAsync(client, main, operation);
                reply.Expect(HttpStatusCode.OK);
                Assert.Equal(0L, (long?)reply.Json["changed"]);
            }
        }
    }

    [Fact]
    public async Task Export_protects_a_formula_after_a_semicolon_even_when_the_value_was_a_number()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var inputs = new JsonArray(
            FormsSubmissions.Input("a", "formShortTextInput", new JsonObject { ["label"] = "A", ["name"] = "a" }),
            FormsSubmissions.Input("b", "formShortTextInput", new JsonObject { ["label"] = "B", ["name"] = "b" }));
        var form = await FormAsync(host, inputs);
        await SendAsync(root, token, form, new JsonObject
        {
            ["a"] = "x;-5",
            ["b"] = "1+cmd|'/C calc'!A0",
        });
        var (_, text) = await ExportAsync(host.Authoring, form);
        Assert.Contains("x;'-5,1+cmd|'/C calc'!A0", text, StringComparison.Ordinal);
        // With ; as the separator, the second fake cell no longer starts with -5,1+cmd.
        var bySemicolon = ParseCsv(text, ';');
        Assert.All(bySemicolon.SelectMany(r => r), cell =>
            Assert.False("=+-@＝＋－＠".Contains(cell.TrimStart(' ', '"').FirstOrDefault())));
    }

    [Fact]
    public async Task Export_leaves_out_a_row_with_an_answer_that_has_no_column()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var inputs = new JsonArray(FormsSubmissions.Input("a", "formShortTextInput", new JsonObject { ["label"] = "A", ["name"] = "a" }));
        var form = await FormAsync(host, inputs);
        await SendAsync(root, token, form, new JsonObject { ["a"] = "kept" });
        var storage = host.Services.GetRequiredService<IStorage>();
        var formId = Guid.Parse(form);
        var opened = await FormCsv.OpenAsync(storage, host.Clock, "main", formId, null, Ct);
        var head = new byte[8192];
        var read = await opened.Content.ReadAsync(head, Ct);
        Assert.Equal("\uFEFFreceived,locale,a\n", Encoding.UTF8.GetString(head, 0, read));

        // A row from before the upper position with a new input: it has no column, so the whole row is left out.
        var at = host.Clock.GetUtcNow().AddSeconds(-1);
        await using (var write = await storage.BeginAsync(Ct))
        {
            await write.Forms.StoreAsync(new FormSubmissionRow(Guid.CreateVersion7(at), "main", "en", formId, "Contact us",
                [new FormSubmissionAnswer("b", "Later", "b", ["leak"], [], null)], at, at.AddDays(30), at.AddDays(30), false, null, null, "Thank you.", null), Ct);
            await write.CommitAsync(Ct);
        }
        using var rest = new MemoryStream();
        await opened.Content.CopyToAsync(rest, Ct);
        var text = Encoding.UTF8.GetString(rest.ToArray());
        Assert.Contains("kept", text, StringComparison.Ordinal);
        Assert.DoesNotContain("leak", text, StringComparison.Ordinal);
        Assert.Equal(2, ParseCsv("\uFEFFreceived,locale,a\n" + text).Count);
        await opened.Content.DisposeAsync();
    }

    [Fact]
    public async Task Sqlite_marks_one_submission_using_its_primary_key()
    {
        Assert.SkipWhen(!SqliteTestStorage.Selected, "SQLite's EXPLAIN QUERY PLAN; Postgres uses its own plan test.");
        await using var host = await StartAsync();
        var form = await FormAsync(host);
        var formId = Guid.Parse(form);
        var ids = new[] { Guid.CreateVersion7() };
        var now = host.Clock.GetUtcNow();
        await using var db = await TestDb.OpenAsync(host);
        (string Sql, object?[] Arguments)[] queries =
        [
            ("EXPLAIN QUERY PLAN SELECT id, normal_delete_at FROM forms_submissions WHERE +site_id = $1 AND +form_id = $2 AND id IN (SELECT value FROM json_each($3)) AND delete_at > $4 AND spam = 0 ORDER BY id",
                ["main", formId, ids, now]),
            ("EXPLAIN QUERY PLAN UPDATE forms_submissions SET spam = 1, delete_at = $1 WHERE +site_id = $2 AND +form_id = $3 AND id IN (SELECT value FROM json_each($4)) AND delete_at > $5 AND spam = 0",
                [now, "main", formId, ids, now]),
        ];
        foreach (var (query, arguments) in queries)
        {
            await using var command = db.Command(query, arguments);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            var lines = new List<string>();
            while (await reader.ReadAsync(Ct))
            {
                lines.Add(reader.GetString(3));
            }
            Assert.Contains(lines, line => line.Contains("USING PRIMARY KEY", StringComparison.Ordinal));
            Assert.DoesNotContain(lines, line => line.Contains("forms_submissions_form", StringComparison.Ordinal));
        }
    }

    /// <summary>How many SQL statements the host sent while <paramref name="act"/> ran (a Postgres batch counts once).</summary>
    private static async Task<long> StatementsAsync(AroniaTestHost host, Func<Task> act)
    {
        if (host.Services.GetRequiredService<IStorage>() is SqliteStorage sqlite)
        {
            var before = sqlite.StatementCount;
            await act();
            var ran = sqlite.StatementCount - before;
            Assert.True(ran > 0, "SQLite ran statements");
            return ran;
        }
        var database = new NpgsqlConnectionStringBuilder(host.ConnectionString).Database;
        long count = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if ((activity.GetTagItem("db.namespace") ?? activity.GetTagItem("db.name")) is string name && name.Split('|')[0] == database)
                {
                    Interlocked.Increment(ref count);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        await act();
        Assert.True(count > 0, "Npgsql names its database in its activities");
        return Interlocked.Read(ref count);
    }

}
