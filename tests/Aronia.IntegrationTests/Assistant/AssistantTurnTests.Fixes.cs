using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Assistant;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Plans;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests.Assistant;

/// <summary>
/// What a turn leaves behind when it goes wrong, who may run one and when, and what its tools may reach: failures with open
/// calls, rights read again at each step, one turn per person, estimates, confirmations answered twice and modules' tools.
/// </summary>
public sealed partial class AssistantTurnTests
{
    private static JsonObject Answer(string call, bool apply = true) => new() { ["toolCall"] = call, ["apply"] = apply };

    private static string Result(Turn turn, string call) => turn.Messages.Where(m => (string?)m!["role"] == "tool")
        .SelectMany(m => m!["content"]!.AsArray()).Where(b => (string?)b!["toolCall"] == call).Select(b => (string)b!["content"]!).Last();

    private static AssistantOptions Options(AroniaTestHost host) => host.Services.GetRequiredService<AssistantOptions>();

    private static Task RoleAsync(AroniaTestHost host, string user, string? role) => role is null
        ? Database.ExecuteAsync(host, "DELETE FROM aronia.grants WHERE user_id = $1", user)
        : Database.ExecuteAsync(host, "INSERT INTO aronia.grants (user_id, role, source, created_at) VALUES ($1, $2, 'assigned', now())", user, role);

    // B1

    [Fact]
    public async Task A_failure_between_tool_calls_answers_the_open_ones_so_the_conversation_goes_on()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model);
        var article = await ArticleAsync(host);
        var (kari, _) = await SignInAsync(host, Kari);

        // The session check before the first call fails: neither ran, and that is said.
        model.Enqueue(new ScriptedReply
        {
            ToolCalls = [new ScriptedToolCall("a", "get_entry", $"{{\"entry\":\"{article}\"}}"), new ScriptedToolCall("b", "search", "{\"q\":\"harbour\"}")],
            Before = ct => Database.ExecuteAsync(host, "ALTER TABLE aronia.user_sessions RENAME TO user_sessions_away"),
        });
        var failed = await TurnAsync(kari, "Read it");
        await Database.ExecuteAsync(host, "ALTER TABLE aronia.user_sessions_away RENAME TO user_sessions");
        Assert.Equal("failed", failed.Stop);
        Assert.Contains("notRun", Result(failed, "a"), StringComparison.Ordinal);
        Assert.Contains("notRun", Result(failed, "b"), StringComparison.Ordinal);

        // It fails under a call: that one's outcome is unknown, never "nothing happened"; the next didn't run.
        model.Enqueue(new ScriptedReply
        {
            ToolCalls =
            [
                new ScriptedToolCall("c", "update_entry", $"{{\"entry\":\"{article}\",\"locale\":\"en\",\"set\":{{\"heading\":\"New\"}}}}"),
                new ScriptedToolCall("d", "get_entry", $"{{\"entry\":\"{article}\"}}"),
            ],
            Before = ct => Database.ExecuteAsync(host, "ALTER TABLE aronia.changesets RENAME TO changesets_away"),
        });
        var under = await TurnAsync(kari, "Rename it", failed.Messages);
        await Database.ExecuteAsync(host, "ALTER TABLE aronia.changesets_away RENAME TO changesets");
        Assert.Equal("failed", under.Stop);
        Assert.Contains("outcomeUnknown", Result(under, "c"), StringComparison.Ordinal);
        Assert.DoesNotContain("notRun", Result(under, "c"), StringComparison.Ordinal);
        Assert.Contains("notRun", Result(under, "d"), StringComparison.Ordinal);

        model.Enqueue(ScriptedReply.Say("Here again."));
        var after = await TurnAsync(kari, "Are you there?", under.Messages, under.Changeset);
        Assert.Equal("answered", after.Stop);
        Assert.Equal(["c", "d"], model.Requests[^1].Messages.Last(m => m.Role == ChatRole.Tool).Contents.OfType<FunctionResultContent>().Select(r => r.CallId));
    }

    [Fact]
    public async Task A_tool_that_breaks_while_writing_has_an_unknown_outcome_and_the_turn_goes_on()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model, module: true);
        var (kari, _) = await SignInAsync(host, Kari);
        model.Enqueue(ScriptedReply.Call("r", "remember_word", new { word = "x", @break = true }), ScriptedReply.Say("I'll check."));
        var turn = await TurnAsync(kari, "Remember x");
        Assert.Equal("answered", turn.Stop);
        Assert.Contains("outcomeUnknown", model.Requests[1].Results["r"], StringComparison.Ordinal);
        Assert.Equal("outcomeUnknown", (string?)turn.Of("tool").Last()["reason"]);
    }

    // B2

    [Fact]
    public async Task A_long_request_is_cut_between_characters_and_one_with_a_NUL_is_refused()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model);
        var article = await ArticleAsync(host);
        var (kari, _) = await SignInAsync(host, Kari);

        // The 500th character is the first half of an emoji.
        var request = "Rename " + new string('a', 492) + "🙂 and more";
        model.Enqueue(ScriptedReply.Call("u", "update_entry", new { entry = article, locale = "en", set = new { heading = "New" } }), ScriptedReply.Say("Done."));
        var turn = await TurnAsync(kari, request);
        Assert.Equal("answered", turn.Stop);
        var description = (await host.ExecuteAsync(new GetChangeset { Changeset = Guid.Parse(turn.Changeset!) })).Description;
        Assert.Equal(request[..499] + "…", description);

        (await TurnAsync(kari, "Hi\0there")).ExpectProblem(HttpStatusCode.BadRequest, "badInput");
        // Half a surrogate pair is no text anywhere in the request.
        foreach (var body in new[] { """{"message":"half \ud83d"}""", """{"message":"Hi","context":{"page":"\ud83d"}}""" })
        {
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var refused = await kari.PostAsync(new Uri("assistant/turns", UriKind.Relative), content, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }
        // Nor is a byte that isn't UTF-8 (ÿ in Latin-1).
        foreach (var body in new[] { """{"message":"Hi","ÿ":1}""", """{"message":"Hi","context":{"page":"ÿ"}}""" })
        {
            using var content = new ByteArrayContent(Encoding.Latin1.GetBytes(body));
            content.Headers.ContentType = new("application/json");
            using var refused = await kari.PostAsync(new Uri("assistant/turns", UriKind.Relative), content, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }
        // A NUL in a history from the browser doesn't break the changeset the conversation makes.
        var history = new JsonArray(
            new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Hel\0lo" }) },
            new JsonObject { ["role"] = "assistant", ["model"] = "default", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Hello" }) });
        model.Enqueue(ScriptedReply.Call("v", "update_entry", new { entry = article, locale = "en", set = new { heading = "Newer" } }), ScriptedReply.Say("Done."));
        var second = await TurnAsync(kari, "Rename it", history);
        Assert.Equal("Newer", await HeadingAsync(host, article, second.Changeset));
    }

    // B3

    [Fact]
    public async Task A_turns_write_results_and_confirmations_hold_no_personal_data()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model);
        var author = (await host.ExecuteAsync(new CreateEntry
        {
            Type = "author", Target = "shared", Fields = new JsonObject { ["name"] = "Kari Nordmann", ["email"] = "kari.private@example.com" },
        })).Entry.Id;
        await host.PublishAsync(author);
        var (kari, _) = await SignInAsync(host, Kari);

        model.Enqueue(
            ScriptedReply.Call("u", "update_entry", new { entry = author, set = new { email = "kari.new@example.com", name = "Kari N" } }),
            ScriptedReply.Say("ok"));
        await TurnAsync(kari, "Change the address");
        var result = model.Requests[1].Results["u"];
        Assert.DoesNotContain("kari.private", result, StringComparison.Ordinal);
        Assert.DoesNotContain("kari.new", result, StringComparison.Ordinal);
        Assert.Contains("\"withheld\":true", result, StringComparison.Ordinal);
        Assert.Contains("Kari Nordmann", result, StringComparison.Ordinal);
        // The person's card shows the entry by its title; the dry run behind it has no address either.
        model.Enqueue(ScriptedReply.Call("d", "delete_entry", new { entry = author }));
        var turn = await TurnAsync(kari, "Delete it");
        Assert.Equal("confirm", turn.Stop);
        var card = turn.Of("confirm").Single()["dryRun"]!;
        Assert.Equal("Kari Nordmann", (string?)card["entry"]!["sys"]!["title"]);
        Assert.DoesNotContain("kari.private", card.ToJsonString(), StringComparison.Ordinal);
    }

    // B4

    [Fact]
    public async Task Get_changeset_includes_its_diff_and_no_tool_is_described_as_taking_a_confirm_token()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model);
        var article = await ArticleAsync(host);
        var (kari, _) = await SignInAsync(host, Kari);
        model.Enqueue(ScriptedReply.Call("u", "update_entry", new { entry = article, locale = "en", set = new { heading = "Harbour at dusk" } }), ScriptedReply.Say("ok"));
        var first = await TurnAsync(kari, "Rename it");
        model.Enqueue(
            ScriptedReply.Call("g", "get_changeset", new { changeset = first.Changeset, diff = true }),
            ScriptedReply.Call("h", "get_changeset", new { changeset = first.Changeset }),
            ScriptedReply.Call("i", "get_changeset", new { changeset = first.Changeset, diff = "yes" }),
            ScriptedReply.Call("j", "get_changeset", new { changeset = first.Changeset, diffCursor = "nonsense" }),
            ScriptedReply.Say("ok"));
        var turn = await TurnAsync(kari, "What changed?", first.Messages, first.Changeset);
        Assert.Equal("answered", turn.Stop);
        var diff = JsonNode.Parse(Result(turn, "g"))!["diff"]!;
        Assert.Contains("Harbour at dusk", diff.ToJsonString(), StringComparison.Ordinal);
        Assert.Null(JsonNode.Parse(Result(turn, "h"))!["diff"]);
        Assert.Contains("badInput", Result(turn, "i"), StringComparison.Ordinal);
        Assert.Contains("\"error\"", Result(turn, "j"), StringComparison.Ordinal);

        var tools = model.Requests[0].Options!.Tools!.OfType<AIFunctionDeclaration>().ToList();
        Assert.True(tools.Single(t => t.Name == "get_changeset").JsonSchema.GetProperty("properties").TryGetProperty("diffCursor", out _));
        Assert.All(tools, t => Assert.DoesNotContain("confirmToken", t.Description + t.JsonSchema.GetRawText(), StringComparison.OrdinalIgnoreCase));
        Assert.Contains("answer Apply or Don't", tools.Single(t => t.Name == "delete_entry").Description, StringComparison.Ordinal);
    }

    // B5

    [Fact]
    public async Task Replicas_starting_together_make_the_tables_once()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Two hosts on one database; SQLite's tables are made by its own migrations, by one process.");
        await using var host = await StartAsync(new ScriptedChatClient());
        for (var round = 0; round < 5; round++)
        {
            await Database.ExecuteAsync(host, "DROP TABLE aronia.assistant_usage, aronia.assistant_turns");
            var storage = host.Services.GetRequiredService<Aronia.Postgres.PostgresStorageOptions>();
            var stores = Enumerable.Range(0, 6).Select(_ => new AssistantUsageStore(storage)).ToList();
            await Task.WhenAll(stores.Select(s => s.EnsureAsync(Ct)));
            foreach (var store in stores)
            {
                await store.DisposeAsync();
            }
        }
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.assistant_turns"));
    }

    // D1

    private static async Task<AroniaTestHost> StartStoredAsync(ScriptedChatClient model, IReadOnlyDictionary<string, string?>? extra = null)
    {
        // Kari's rights are stored grants here, so they can change under a turn.
        var configuration = new Dictionary<string, string?> { [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "viewer" };
        foreach (var (key, value) in extra ?? new Dictionary<string, string?>())
        {
            configuration[key] = value;
        }
        var host = await StartAsync(model, configuration);
        await SignInAsync(host, Kari);
        return host;
    }

    [Fact]
    public async Task A_role_taken_away_during_a_turn_counts_from_its_next_step()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartStoredAsync(model, new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:helper:0"] = "assistant.use",
            ["Aronia:Access:Roles:helper:1"] = "content.read",
        });
        var article = await ArticleAsync(host);
        await RoleAsync(host, Kari, "editor");
        var (kari, _) = await SignInAsync(host, Kari);
        static ScriptedToolCall Rename(string id, string article, string heading) => new(id, "update_entry", $"{{\"entry\":\"{article}\",\"locale\":\"en\",\"set\":{{\"heading\":\"{heading}\"}}}}");

        // From editor to a role that may only talk to the assistant: the write after it is refused, and the model hears it.
        model.Enqueue(
            new ScriptedReply { ToolCalls = [Rename("a", article, "One")] },
            new ScriptedReply
            {
                ToolCalls = [Rename("b", article, "Two")],
                Before = async ct =>
                {
                    await RoleAsync(host, Kari, null);
                    await RoleAsync(host, Kari, "helper");
                },
            },
            ScriptedReply.Say("You can't any more."));
        var turn = await TurnAsync(kari, "Rename it twice");
        Assert.Equal("answered", turn.Stop);
        Assert.Contains("missingPermission", Result(turn, "b"), StringComparison.Ordinal);
        Assert.Equal("One", await HeadingAsync(host, article, turn.Changeset));

        // assistant.use itself goes: the turn ends, says why, and the open calls are answered.
        await RoleAsync(host, Kari, "editor");
        model.Enqueue(new ScriptedReply { ToolCalls = [Rename("c", article, "Three"), Rename("d", article, "Four")], Before = ct => RoleAsync(host, Kari, null) });
        var ended = await TurnAsync(kari, "Again", turn.Messages, turn.Changeset);
        Assert.Equal("notPermitted", ended.Stop);
        var problem = ended.Of("done").Single()["problem"]!;
        Assert.Equal("missingPermission", (string?)problem["reason"]);
        Assert.Contains("may not use the assistant", (string)problem["message"]!, StringComparison.Ordinal);
        Assert.Contains("notRun", Result(ended, "c"), StringComparison.Ordinal);
        Assert.Contains("notRun", Result(ended, "d"), StringComparison.Ordinal);
        Assert.Equal("One", await HeadingAsync(host, article, turn.Changeset));

        // With the role back the conversation goes on.
        await RoleAsync(host, Kari, "editor");
        model.Enqueue(ScriptedReply.Say("Welcome back."));
        Assert.Equal("answered", (await TurnAsync(kari, "Back", ended.Messages, ended.Changeset)).Stop);
    }

    [Fact]
    public async Task A_user_disabled_or_a_token_revoked_during_a_turn_ends_it_before_the_next_model_call()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model);
        var article = await ArticleAsync(host);
        foreach (var (user, sql) in new[]
        {
            (Kari, "UPDATE aronia.users SET disabled_at = now() WHERE id = $1"),
            (Ola, "UPDATE aronia.api_tokens SET revoked_at = now() WHERE user_id = $1"),
        })
        {
            var (client, _) = await SignInAsync(host, user);
            model.Enqueue(new ScriptedReply
            {
                ToolCalls = [new ScriptedToolCall("a", "get_entry", $"{{\"entry\":\"{article}\"}}")],
                Before = ct => Database.ExecuteAsync(host, sql, user),
            });
            var turn = await TurnAsync(client, "Read it");
            Assert.Equal("sessionEnded", turn.Stop);
            Assert.Contains("notRun", Result(turn, "a"), StringComparison.Ordinal);
        }
        Assert.Equal(2, model.Requests.Count);
    }

    // D2

    [Fact]
    public async Task A_person_has_one_running_turn_across_sessions_and_replicas()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model);
        await using var replica = await host.StartReplicaAsync();
        Options(host).TurnWait = Options(replica).TurnWait = TimeSpan.FromMilliseconds(200);
        var (kari, _) = await SignInAsync(host, Kari);
        var (elsewhere, _) = await SignInAsync(replica, Kari);
        var (ola, _) = await SignInAsync(host, Ola);

        var running = new TaskCompletionSource();
        var go = new TaskCompletionSource();
        model.Enqueue(new ScriptedReply
        {
            Text = "First.",
            Before = async ct =>
            {
                running.SetResult();
                await go.Task.WaitAsync(ct);
            },
        });
        var first = TurnAsync(kari, "Take your time");
        await running.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        // No transaction or lock is held while the model answers.
        Assert.False(await TestDb.HoldsTransactionAsync(host));
        (await TurnAsync(kari, "And this")).ExpectProblem(HttpStatusCode.Conflict, "turnRunning");
        (await TurnAsync(elsewhere, "And this")).ExpectProblem(HttpStatusCode.Conflict, "turnRunning");
        // Another person isn't held up.
        model.Enqueue(ScriptedReply.Say("Hi Ola."));
        Assert.Equal("answered", (await TurnAsync(ola, "Hi")).Stop);

        go.SetResult();
        Assert.Equal("answered", (await first).Stop);
        model.Enqueue(ScriptedReply.Say("Second."));
        Assert.Equal("answered", (await TurnAsync(elsewhere, "Now?")).Stop);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.assistant_turns"));
    }

    [Fact]
    public async Task A_turn_is_released_when_it_fails_is_refused_or_is_stopped()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model);
        var (kari, _) = await SignInAsync(host, Kari);

        model.Enqueue(new ScriptedReply { Fail = new InvalidOperationException("broken") });
        Assert.Equal("failed", (await TurnAsync(kari, "Hi")).Stop);
        (await TurnAsync(kari, "Hi", changeset: Guid.NewGuid().ToString())).ExpectProblem(HttpStatusCode.NotFound, "changeset");
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.assistant_turns"));

        // Stopped: the next turn may come at once (it waits the moment the stopped one needs to end).
        model.Enqueue(new ScriptedReply { Text = "Thinking", Hang = true }, ScriptedReply.Say("Yes?"));
        await StopAfterAsync(kari, "Take your time", "event: text");
        Assert.Equal("answered", (await TurnAsync(kari, "Something else")).Stop);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.assistant_turns"));
    }

    /// <summary>Starts a turn and stops it (the request is aborted) once a line arrived.</summary>
    private static async Task StopAfterAsync(HttpClient client, string message, string until)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var body = new JsonObject { ["messages"] = new JsonArray(), ["message"] = message };
        using var request = new HttpRequestMessage(HttpMethod.Post, "assistant/turns") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(stop.Token));
        while (await reader.ReadLineAsync(stop.Token) is { } line && line != until)
        {
        }
        await stop.CancelAsync();
    }

    [Fact]
    public async Task A_dead_hosts_turn_blocks_the_person_only_until_its_lease_runs_out_and_a_lost_lease_ends_a_turn()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model);
        var article = await ArticleAsync(host);
        var (kari, _) = await SignInAsync(host, Kari);
        Options(host).TurnWait = TimeSpan.FromMilliseconds(200);

        await Database.ExecuteAsync(host, "INSERT INTO aronia.assistant_turns VALUES ($1, gen_random_uuid(), clock_timestamp() + interval '2 hours')", Kari);
        (await TurnAsync(kari, "Hi")).ExpectProblem(HttpStatusCode.Conflict, "turnRunning");
        await Database.ExecuteAsync(host, "UPDATE aronia.assistant_turns SET expires_at = clock_timestamp()");
        model.Enqueue(ScriptedReply.Say("Hi."));
        Assert.Equal("answered", (await TurnAsync(kari, "Hi")).Stop);

        // A running turn renews its lease while its provider thinks.
        Options(host).TurnLease = TimeSpan.FromSeconds(5);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.Enqueue(new ScriptedReply
        {
            Text = "Slow.",
            Before = async ct =>
            {
                started.SetResult();
                await release.Task.WaitAsync(ct);
            },
        });
        var slow = TurnAsync(kari, "Slowly");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var expiry = await Database.ScalarTextAsync(host, "SELECT expires_at::text FROM aronia.assistant_turns WHERE user_id = $1", Kari);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (await Database.ScalarTextAsync(host, "SELECT expires_at::text FROM aronia.assistant_turns WHERE user_id = $1", Kari) == expiry)
        {
            Assert.True(DateTime.UtcNow < deadline, "The running turn didn't renew its lease.");
            await Task.Delay(50, Ct);
        }
        (await TurnAsync(kari, "Hi")).ExpectProblem(HttpStatusCode.Conflict, "turnRunning");
        release.SetResult();
        Assert.Equal("answered", (await slow).Stop);

        // Another turn took it (this host couldn't reach the database for longer than the lease): no further step runs.
        Options(host).TurnLease = TimeSpan.FromSeconds(30);
        model.Enqueue(new ScriptedReply
        {
            ToolCalls = [new ScriptedToolCall("a", "update_entry", $"{{\"entry\":\"{article}\",\"locale\":\"en\",\"set\":{{\"heading\":\"Never\"}}}}")],
            Before = ct => Database.ExecuteAsync(host, "UPDATE aronia.assistant_turns SET turn = gen_random_uuid()"),
        });
        var lost = await TurnAsync(kari, "Rename it");
        Assert.Equal("failed", lost.Stop);
        Assert.Equal("turnRunning", (string?)lost.Of("done").Single()["problem"]!["reason"]);
        Assert.Null(lost.Changeset);
        // It left the other turn's lease alone.
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.assistant_turns"));
    }

    [Fact]
    public async Task A_call_whose_provider_reports_no_usage_is_charged_an_estimate()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model, new Dictionary<string, string?> { ["Aronia:Assistant:DailyBudget"] = "100000000" });
        var (kari, _) = await SignInAsync(host, Kari);

        // A server that never reports it: the event says the count is an estimate, with the system text and the tools in it.
        model.Enqueue(new ScriptedReply { Text = new string('x', 400), NoUsage = true });
        var turn = await TurnAsync(kari, "Hello");
        var usage = turn.Of("usage").Single();
        Assert.True((bool)usage["estimated"]!);
        Assert.Equal(100, (long)usage["output"]!);
        var prompt = host.Services.GetRequiredService<AssistantPrompt>();
        Assert.True((long)usage["input"]! > (prompt.Rules.Length + prompt.Schema.Length) / 4);
        var charged = await UsedAsync(kari);
        Assert.Equal((long)usage["input"]! + 500, charged);

        // One stopped before its usage arrived: charged too.
        model.Enqueue(new ScriptedReply { Text = new string('y', 80), NoUsage = true, Hang = true });
        await StopAfterAsync(kari, "Take your time", "event: text");
        var deadline = DateTime.UtcNow.AddSeconds(15);
        long after;
        while ((after = await UsedAsync(kari)) == charged && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, Ct);
        }
        Assert.True(after > charged + usage["input"]!.GetValue<long>() / 2);

        // One broken off after its input was reported, as Anthropic does: the text that arrived counts as output.
        model.Enqueue(new ScriptedReply { Text = new string('z', 4000), Input = 10, FailAfterText = new ModelProviderException("cut") });
        Assert.Equal("failed", (await TurnAsync(kari, "Write a lot")).Stop);
        Assert.Equal(after + 10 + 5 * 1000, await UsedAsync(kari));
        after += 10 + 5 * 1000;

        // One the provider refused is free, and reported usage isn't estimated.
        model.Enqueue(new ScriptedReply { Fail = new ModelProviderException("refused", HttpStatusCode.Unauthorized) }, new ScriptedReply { Text = "Hi.", Input = 7, Output = 1 });
        await TurnAsync(kari, "Hello");
        Assert.Equal(after, await UsedAsync(kari));
        var reported = await TurnAsync(kari, "Hello");
        Assert.Null(reported.Of("usage").Single()["estimated"]);
        Assert.Equal(after + 12, await UsedAsync(kari));
    }

    // F1, F2

    [Fact]
    public async Task Two_conversations_whose_calls_have_the_same_id_keep_their_own_confirmations()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model);
        var (author, root) = await Entries.DocsRootAsync(host);
        var one = await Entries.CreateAndPublishAsync(host, Entries.Article("one", "One", author, parent: root));
        var two = await Entries.CreateAndPublishAsync(host, Entries.Article("two", "Two", author, parent: root));
        var (kari, _) = await SignInAsync(host, Kari);
        model.Enqueue(ScriptedReply.Call("call_0", "delete_entry", new { entry = one }), ScriptedReply.Call("call_0", "delete_entry", new { entry = two }));
        var first = await TurnAsync(kari, "Delete one");
        var second = await TurnAsync(kari, "Delete two");

        model.Enqueue(ScriptedReply.Say("Deleted."), ScriptedReply.Say("Deleted."));
        Assert.Equal("answered", (await TurnAsync(kari, null, first.Messages, first.Changeset, Answer("call_0"))).Stop);
        Assert.Equal("answered", (await TurnAsync(kari, null, second.Messages, second.Changeset, Answer("call_0"))).Stop);
        Assert.Equal(one, Assert.Single((await host.ExecuteAsync(new GetChangeset { Changeset = Guid.Parse(first.Changeset!) })).Entries!).Id.ToString());
        Assert.Equal(two, Assert.Single((await host.ExecuteAsync(new GetChangeset { Changeset = Guid.Parse(second.Changeset!) })).Entries!).Id.ToString());

        // A conversation that names another changeset than it was asked in finds no confirmation there.
        model.Enqueue(ScriptedReply.Call("call_0", "delete_entry", new { entry = two }), ScriptedReply.Say("Expired."));
        var third = await TurnAsync(kari, "Delete two again");
        var crossed = await TurnAsync(kari, null, third.Messages, first.Changeset, Answer("call_0"));
        Assert.Contains("\"expired\":true", Result(crossed, "call_0"), StringComparison.Ordinal);
        Assert.Contains("may have", Result(crossed, "call_0"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_answer_sent_again_is_told_what_the_first_did_and_applies_nothing_twice()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model, module: true);
        var article = await ArticleAsync(host);
        var (kari, _) = await SignInAsync(host, Kari);
        var word = "word-" + Guid.NewGuid();
        model.Enqueue(new ScriptedReply
        {
            ToolCalls =
            [
                new ScriptedToolCall("a", "announce_word", $"{{\"word\":\"{word}\"}}"),
                new ScriptedToolCall("u", "update_entry", $"{{\"entry\":\"{article}\",\"locale\":\"en\",\"set\":{{\"heading\":\"Once\"}}}}"),
            ],
        });
        var asked = await TurnAsync(kari, "Announce it, then rename it");
        Assert.Equal("confirm", asked.Stop);
        Assert.Null(asked.Changeset);
        Assert.DoesNotContain(word, AnnounceHandler.Announced);

        // The answer's response is lost: the same request comes again, from the conversation before it.
        model.Enqueue(ScriptedReply.Say("Done."), ScriptedReply.Say("Done."), ScriptedReply.Say("Done."));
        var first = await TurnAsync(kari, null, asked.Messages, asked.Changeset, Answer("a"));
        var again = await TurnAsync(kari, null, asked.Messages, asked.Changeset, Answer("a"));
        Assert.NotNull(first.Changeset);
        foreach (var turn in new[] { first, again })
        {
            Assert.Equal("answered", turn.Stop);
            Assert.DoesNotContain("expired", Result(turn, "a"), StringComparison.Ordinal);
            Assert.Contains(word, Result(turn, "a"), StringComparison.Ordinal);
            Assert.DoesNotContain("\"error\"", Result(turn, "u"), StringComparison.Ordinal);
            Assert.Equal(first.Changeset, turn.Changeset);
        }
        Assert.Single(AnnounceHandler.Announced, w => w == word);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets"));

        // After the token's life, and with another answer: what was done is still what is told.
        host.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Contains(word, Result(await TurnAsync(kari, null, asked.Messages, asked.Changeset, Answer("a", apply: false)), "a"), StringComparison.Ordinal);
        Assert.Single(AnnounceHandler.Announced, w => w == word);

        // One that was never answered in time changed nothing, and says so (a new sign-in: the first one's token is nearly over).
        (kari, _) = await SignInAsync(host, Kari);
        model.Enqueue(ScriptedReply.Call("b", "delete_entry", new { entry = article }));
        var late = await TurnAsync(kari, "Delete it");
        host.Clock.Advance(TimeSpan.FromMinutes(11));
        model.Enqueue(ScriptedReply.Say("It expired."));
        var expired = await TurnAsync(kari, null, late.Messages, late.Changeset, Answer("b"));
        Assert.Contains("\"expired\":true", Result(expired, "b"), StringComparison.Ordinal);
        Assert.Contains("nothing changed", Result(expired, "b"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_apply_whose_browser_went_away_is_told_truthfully_when_it_is_sent_again()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model);
        var article = await ArticleAsync(host);
        var (kari, _) = await SignInAsync(host, Kari);
        model.Enqueue(ScriptedReply.Call("d", "delete_entry", new { entry = article }));
        var asked = await TurnAsync(kari, "Delete it");

        model.Enqueue(new ScriptedReply { Text = "Deleted", Hang = true }, ScriptedReply.Say("It was deleted."));
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var body = new JsonObject { ["messages"] = asked.Messages.DeepClone(), ["changeset"] = asked.Changeset, ["confirmation"] = Answer("d") };
            using var request = new HttpRequestMessage(HttpMethod.Post, "assistant/turns") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            using var response = await kari.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(stop.Token));
            while (await reader.ReadLineAsync(stop.Token) is { } line && line != "event: text")
            {
            }
            await stop.CancelAsync();
        }
        var again = await TurnAsync(kari, null, asked.Messages, asked.Changeset, Answer("d"));
        Assert.Equal("answered", again.Stop);
        Assert.DoesNotContain("expired", Result(again, "d"), StringComparison.Ordinal);
        Assert.DoesNotContain("\"error\"", Result(again, "d"), StringComparison.Ordinal);
        Assert.Contains((await host.ExecuteAsync(new GetChangeset { Changeset = Guid.Parse(asked.Changeset!) })).Entries!, e => e.Changes.Any(c => c.Kind == "delete"));
    }

    // F4

    [Fact]
    public async Task A_silent_turn_keeps_its_stream_alive()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model);
        Options(host).KeepAlive = TimeSpan.FromMilliseconds(100);
        var (kari, _) = await SignInAsync(host, Kari);
        var threeSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keepAlives = 0;
        model.Enqueue(new ScriptedReply
        {
            Text = "At last.",
            // Waits for the stream to send its comments instead of for a time that a busy machine can stretch.
            Before = ct => threeSent.Task.WaitAsync(TimeSpan.FromSeconds(30), ct),
        });
        using var content = new StringContent("""{"message":"Think"}""", Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "assistant/turns") { Content = content };
        using var response = await kari.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        var text = new StringBuilder();
        using (var reader = new StreamReader(await response.Content.ReadAsStreamAsync(Ct)))
        {
            while (await reader.ReadLineAsync(Ct) is { } line)
            {
                text.Append(line).Append('\n');
                if (line == ": keep-alive" && Interlocked.Increment(ref keepAlives) == 3)
                {
                    threeSent.TrySetResult();
                }
            }
        }
        var body = text.ToString();
        Assert.True(body.Split(": keep-alive\n\n").Length > 3, $"Expected at least three keep-alive comments.\n{body}");
        // Comments stand between events, never inside one.
        Assert.All(body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries), chunk => Assert.True(chunk == ": keep-alive" || chunk.StartsWith("event: ", StringComparison.Ordinal), chunk));
        Assert.Contains("event: done", body, StringComparison.Ordinal);
    }

    // F6

    [Fact]
    public async Task Tool_results_carry_text_as_it_is()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model);
        var article = await ArticleAsync(host);
        var (kari, _) = await SignInAsync(host, Kari);
        model.Enqueue(ScriptedReply.Call("u", "update_entry", new { entry = article, locale = "en", set = new { heading = "Blåbær \"på\" <øya> 日本" } }), ScriptedReply.Say("ok"));
        var turn = await TurnAsync(kari, "Rename it");
        var result = model.Requests[1].Results["u"];
        Assert.Contains("Blåbær \\\"på\\\" <øya> 日本", result, StringComparison.Ordinal);
        Assert.Equal(result, Result(turn, "u"));
        Assert.Contains("Blåbær \"på\" <øya> 日本", JsonNode.Parse(result)!["changes"]!.AsArray().Select(c => (string?)c!["after"]));
    }

    // F7

    [Fact]
    public async Task A_modules_tool_without_a_changeset_runs_but_writes_no_content_outside_the_conversations()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model, module: true);
        var article = await ArticleAsync(host);
        var other = (await host.ExecuteAsync(new CreateChangeset { Title = "Someone's" })).Id;
        var (kari, _) = await SignInAsync(host, Kari);

        model.Enqueue(
            ScriptedReply.Call("a", "remember_word", new { word = "hello" }),
            ScriptedReply.Call("b", "remember_word", new { word = "Shared", entry = article, into = "shared" }),
            ScriptedReply.Call("c", "remember_word", new { word = "Other", entry = article, into = other }),
            ScriptedReply.Call("d", "remember_word", new { word = "Own", entry = article }),
            ScriptedReply.Say("ok"));
        var turn = await TurnAsync(kari, "Remember hello");
        Assert.Equal("answered", turn.Stop);
        Assert.Contains("\"word\":\"hello\"", Result(turn, "a"), StringComparison.Ordinal);
        // No changeset was made for a tool that takes none.
        Assert.Null(turn.Changeset);
        Assert.All(new[] { "b", "c", "d" }, id => Assert.Contains("outsideChangeset", Result(turn, id), StringComparison.Ordinal));
        Assert.Equal("Harbour lights", await HeadingAsync(host, article, null));
        Assert.Equal("Harbour lights", await HeadingAsync(host, article, other.ToString()));

        // One that reaches outside asks the person first.
        var word = "word-" + Guid.NewGuid();
        model.Enqueue(ScriptedReply.Call("e", "announce_word", new { word }));
        var asked = await TurnAsync(kari, "Announce it", turn.Messages);
        Assert.Equal("confirm", asked.Stop);
        Assert.DoesNotContain(word, AnnounceHandler.Announced);
        model.Enqueue(ScriptedReply.Say("Announced."));
        await TurnAsync(kari, null, asked.Messages, null, Answer("e"));
        Assert.Contains(word, AnnounceHandler.Announced);
    }

    [Fact]
    public async Task An_actor_confined_to_a_changeset_publishes_nothing()
    {
        await using var host = await StartAsync(null);
        var article = await ArticleAsync(host);
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Mine" })).Id;
        await host.ExecuteAsync(new UpdateEntry { Entry = new EntryRef(Guid.Parse(article)), Locale = "en", Set = new JsonObject { ["heading"] = "Drafted" }, Changeset = changeset });
        await host.ExecuteAsync(new UpdateEntry { Entry = new EntryRef(Guid.Parse(article)), Locale = "en", Set = new JsonObject { ["summary"] = "Drafted" }, Target = "shared" });
        var confined = Actor.LocalDeveloper("test") with { ConfinedTo = changeset };
        var executor = host.Services.GetRequiredService<OperationExecutor>();
        async Task RefusedAsync<T>(IOperation<T> operation) =>
            Assert.Equal("outsideChangeset", (await Assert.ThrowsAsync<Aronia.Problems.ProblemException>(() => executor.ExecuteAsync(operation, new ExecutionOptions(confined), Ct))).Problem.Reason);
        await RefusedAsync(new PublishChangeset { Changeset = changeset });
        await RefusedAsync(new PublishEntry { Entry = Guid.Parse(article) });
        await RefusedAsync(new UnpublishEntry { Entry = new EntryRef(Guid.Parse(article)) });
        // Moving a shared draft into its changeset discards it there, and a run would go on as a stored, unconfined actor.
        var colleagues = (await host.ExecuteAsync(new CreateEntry { Type = "author", Fields = new JsonObject { ["name"] = "Drafted" } })).Entry.Id;
        await RefusedAsync(new AddChangesetEntry { Changeset = changeset, Entry = new EntryRef(colleagues), Move = true });
        await RefusedAsync(new AddChangesetEntry { Changeset = changeset, Entry = new EntryRef(colleagues), From = "shared", DiscardShared = true });
        await RefusedAsync(new ApplyPlan
        {
            Plan = new PlanDocument
            {
                Version = 1,
                Changeset = new PlanChangeset { Title = "Many" },
                Steps = [.. Enumerable.Range(0, 501).Select(i => new PlanStep { Create = "author", Key = $"o{i}", Fields = new JsonObject { ["name"] = $"Author {i}" } })],
            },
        });
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.runs"));
        Assert.Equal("Drafted", (string?)(await host.ExecuteAsync(new GetEntry { Entry = new EntryRef(colleagues) })).Fields["name"]);
        Assert.Equal("Harbour lights", await HeadingAsync(host, article, null));
    }

    [Fact]
    public async Task An_answer_to_a_confirmation_is_taken_when_its_question_spent_the_budget()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model, new Dictionary<string, string?> { ["Aronia:Assistant:DailyBudget"] = "1000" });
        var article = await ArticleAsync(host);
        var (kari, _) = await SignInAsync(host, Kari);
        model.Enqueue(ScriptedReply.Call("d", "delete_entry", new { entry = article }) with { Input = 2000 });
        var asked = await TurnAsync(kari, "Delete it");
        Assert.Equal("confirm", asked.Stop);
        var applied = await TurnAsync(kari, null, asked.Messages, asked.Changeset, Answer("d"));
        Assert.Equal("budget", applied.Stop);
        Assert.DoesNotContain("\"error\"", Result(applied, "d"), StringComparison.Ordinal);
        Assert.Single(model.Requests);
        (await TurnAsync(kari, "More", applied.Messages, applied.Changeset)).ExpectProblem(HttpStatusCode.TooManyRequests, "budgetSpent");
    }

    [Fact]
    public async Task An_answer_sent_again_that_ends_before_it_runs_still_tells_what_the_first_did()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model);
        var article = await ArticleAsync(host);
        var (kari, _) = await SignInAsync(host, Kari);
        model.Enqueue(ScriptedReply.Call("d", "delete_entry", new { entry = article }), ScriptedReply.Say("Deleted."));
        var asked = await TurnAsync(kari, "Delete it");
        var first = await TurnAsync(kari, null, asked.Messages, asked.Changeset, Answer("d"));
        Assert.DoesNotContain("notRun", Result(first, "d"), StringComparison.Ordinal);

        // The second answer's turn starts, and breaks as its rights are read again: run as the endpoint does, to break it in between.
        var turn = host.Services.GetRequiredService<AssistantTurn>();
        var actor = turn.ActorFor(await host.Services.GetRequiredService<Aronia.Operations.Tokens.TokenAuthenticator>().AuthenticateAsync(kari.DefaultRequestHeaders.Authorization!.Parameter!, Ct));
        var request = TurnRequest.Parse(new JsonObject { ["messages"] = asked.Messages.DeepClone(), ["changeset"] = asked.Changeset, ["confirmation"] = Answer("d") },
            host.Services.GetRequiredService<AssistantState>().Options);
        List<(string, JsonObject)> events = [];
        await using (var lease = await turn.TakeAsync(actor, Ct))
        {
            var pending = await turn.CheckAsync(request, actor, Ct);
            await Database.ExecuteAsync(host, "ALTER TABLE aronia.grants RENAME TO grants_away");
            await turn.RunAsync(request, actor, pending, lease, (name, data) =>
            {
                events.Add((name, data.DeepClone().AsObject()));
                return Task.CompletedTask;
            }, Ct);
        }
        await Database.ExecuteAsync(host, "ALTER TABLE aronia.grants_away RENAME TO grants");
        var again = new Turn(HttpStatusCode.OK, events, null);
        Assert.Equal("failed", again.Stop);
        Assert.Equal(Result(first, "d"), Result(again, "d"));
        Assert.Equal(first.Changeset, again.Changeset);
    }

    // Rights through a whole turn.

    [Fact]
    public async Task A_limited_grant_and_a_field_permission_hold_through_a_turn()
    {
        var model = new ScriptedChatClient();
        await using var host = await StartAsync(model, new Dictionary<string, string?> { [$"Aronia:Access:Grants:{Kari}:Types:0"] = "tag" });
        var article = await ArticleAsync(host);
        var (kari, _) = await SignInAsync(host, Kari);
        model.Enqueue(
            ScriptedReply.Call("a", "update_entry", new { entry = article, locale = "en", set = new { heading = "Not mine" } }),
            ScriptedReply.Call("t", "create_entry", new { type = "tag", locale = "en", fields = new { label = "Harbour" } }),
            ScriptedReply.Say("I could only make the tag."));
        var limited = await TurnAsync(kari, "Rename the article and make a tag");
        Assert.Equal("answered", limited.Stop);
        Assert.Contains("\"error\"", Result(limited, "a"), StringComparison.Ordinal);
        Assert.Contains("refused", Result(limited, "a"), StringComparison.Ordinal);
        Assert.DoesNotContain("\"error\"", Result(limited, "t"), StringComparison.Ordinal);
        Assert.Equal("Harbour lights", await HeadingAsync(host, article, limited.Changeset));

        // Ola is an editor without the permission the article's seo field asks for.
        var (ola, _) = await SignInAsync(host, Ola);
        model.Enqueue(
            ScriptedReply.Call("s", "update_entry", new { entry = article, locale = "en", set = new { seo = new { title = "For search" } } }),
            ScriptedReply.Call("h", "update_entry", new { entry = article, locale = "en", set = new { heading = "Mine" } }),
            ScriptedReply.Say("The heading, yes."));
        var denied = await TurnAsync(ola, "Set the search title and the heading");
        Assert.Contains("\"error\"", Result(denied, "s"), StringComparison.Ordinal);
        Assert.Contains("seo", Result(denied, "s"), StringComparison.Ordinal);
        Assert.Equal("Mine", await HeadingAsync(host, article, denied.Changeset));
        Assert.Null((string?)(await host.ExecuteAsync(new GetEntry { Entry = new EntryRef(Guid.Parse(article)), Locale = "en", Changeset = Guid.Parse(denied.Changeset!) })).Fields["seo"]?["title"]);
    }
}
