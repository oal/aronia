using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Identity;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.IntegrationTests.Forms;

namespace Aronia.IntegrationTests;

/// <summary>The admin's live feed (docs/spec/13-admin.md#live-updates): server-sent event hints, filtered and bounded.</summary>
public sealed class LiveStreamTests
{
    private const string Kari = "kari@example.com";
    private const string Ola = "ola@example.com";
    private const string Limited = "limited@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(Dictionary<string, string?>? extra = null)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["Aronia:Identity:Issuer"] = "https://cms.example.com",
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Limited}:Roles:0"] = "viewer",
            [$"Aronia:Access:Grants:{Limited}:Site"] = "main",
        };
        foreach (var (key, value) in extra ?? [])
        {
            configuration[key] = value;
        }
        return AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity();
            cms.Services.AddSingleton<Aronia.Email.IEmailSender, ScriptedEmailSender>();
        }, configuration: configuration);
    }

    private static async Task<HttpClient> ClientAsync(AroniaTestHost host, string user) =>
        host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(user, user, ["content:read", "content:write"], Ct));

    private static async Task<string> ArticleAsync(AroniaTestHost host)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        return await Entries.CreateAndPublishAsync(host, Entries.Article("presence", "Presence", author, parent: root));
    }

    private sealed class Sse(StreamReader reader, Aronia.Live.LiveFeedFollower follower, CancellationToken ct)
    {
        /// <summary>
        /// The next line. Follows the log while it waits: another test's open transaction can hold an event back for a
        /// moment, and the host looks again only when its clock moves, which it doesn't here.
        /// </summary>
        private async Task<string?> ReadLineAsync()
        {
            var line = reader.ReadLineAsync(ct).AsTask();
            while (await Task.WhenAny(line, Task.Delay(TimeSpan.FromMilliseconds(100), ct)) != line)
            {
                ct.ThrowIfCancellationRequested();
                await follower.FollowAsync(ct);
            }
            return await line;
        }

        public async Task<(string? Id, string Event, string Data)> NextAsync()
        {
            string? id = null;
            string? name = null;
            var data = new StringBuilder();
            while (await ReadLineAsync() is { } line)
            {
                if (line.Length == 0)
                {
                    if (name is not null)
                    {
                        return (id, name, data.ToString());
                    }
                    continue;
                }
                if (line.StartsWith(':'))
                {
                    continue;
                }
                if (line.StartsWith("id: ", StringComparison.Ordinal))
                {
                    id = line[4..];
                }
                else if (line.StartsWith("event: ", StringComparison.Ordinal))
                {
                    name = line[7..];
                }
                else if (line.StartsWith("data: ", StringComparison.Ordinal))
                {
                    data.Append(line[6..]);
                }
            }
            throw new InvalidOperationException("The stream ended.");
        }
    }

    private static async Task<(HttpResponseMessage Response, Sse Sse)> OpenAsync(AroniaTestHost host, HttpClient client, CancellationToken ct, string path = "live", Action<HttpRequestMessage>? configure = null)
    {
        // What the test wrote so far is on the log's readable side, so the stream starts after it.
        await host.WaitForEventsAsync(ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Accept.ParseAdd("text/event-stream");
        configure?.Invoke(request);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        return (response, new Sse(new StreamReader(await response.Content.ReadAsStreamAsync(ct)), host.Services.GetRequiredService<Aronia.Live.LiveFeedFollower>(), ct));
    }

    [Fact]
    public async Task A_live_stream_sends_ready_then_hints_for_changes_without_content()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("live", "Live", author, parent: root));
        using var kari = await ClientAsync(host, Kari);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        var (response, sse) = await OpenAsync(host, kari, timeout.Token);
        using (response)
        {
            var ready = await sse.NextAsync();
            Assert.Equal("ready", ready.Event);
            Assert.NotNull(ready.Id);
            Assert.Equal("{\"changed\":false}", ready.Data);

            (await kari.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["summary"] = "Secret live value" } }))
                .Expect(HttpStatusCode.OK);

            JsonObject? hint = null;
            while (hint is null)
            {
                var next = await sse.NextAsync();
                if (next.Event != "change")
                {
                    continue;
                }
                var data = JsonNode.Parse(next.Data)!.AsObject();
                if ((string?)data["type"] == "entry.draftSaved" && (string?)data["entry"] == article)
                {
                    hint = data;
                }
            }
            Assert.Equal("en", (string?)hint["locale"]);
            Assert.Null(hint["changeset"]);
            Assert.Equal(Kari, (string?)hint["actor"]!["id"]);
            Assert.Contains("summary", hint["fields"]!.AsArray().Select(f => (string?)f));
            Assert.DoesNotContain("Secret live value", hint.ToJsonString(), StringComparison.Ordinal);
            Assert.Contains("entry.draftSaved", hint["type"]!.GetValue<string>(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_live_stream_is_capped_per_token()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Live:StreamsPerToken"] = "2" });
        using var kari = await ClientAsync(host, Kari);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var open = new List<HttpResponseMessage>();
        try
        {
            for (var i = 0; i < 2; i++)
            {
                var (response, _) = await OpenAsync(host, kari, timeout.Token);
                open.Add(response);
            }
            using var thirdRequest = new HttpRequestMessage(HttpMethod.Get, new Uri("live", UriKind.Relative));
            thirdRequest.Headers.Accept.ParseAdd("text/event-stream");
            using var third = await kari.SendAsync(thirdRequest, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            Assert.Equal((HttpStatusCode)429, third.StatusCode);
            var problem = JsonNode.Parse(await third.Content.ReadAsStringAsync(timeout.Token))!;
            Assert.Equal("tooManyStreams", (string?)problem["reason"]);
            var limits = host.Services.GetRequiredService<LiveStreamLimits>();
            Assert.True(limits.Open <= 2);
        }
        finally
        {
            foreach (var response in open)
            {
                response.Dispose();
            }
        }
    }

    [Fact]
    public async Task Live_streams_are_capped_per_person_over_all_their_tokens()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Live:StreamsPerToken"] = "2", ["Aronia:Live:StreamsPerPerson"] = "3" });
        using var first = await ClientAsync(host, Kari);
        using var second = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var open = new List<HttpResponseMessage>();
        try
        {
            foreach (var client in new[] { first, first, second })
            {
                open.Add((await OpenAsync(host, client, timeout.Token)).Response);
            }
            // The second token has room for one more, and the person doesn't.
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("live", UriKind.Relative));
            request.Headers.Accept.ParseAdd("text/event-stream");
            using var fourth = await second.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            Assert.Equal((HttpStatusCode)429, fourth.StatusCode);
            Assert.Equal("tooManyStreams", (string?)JsonNode.Parse(await fourth.Content.ReadAsStringAsync(timeout.Token))!["reason"]);
            Assert.Equal(3, host.Services.GetRequiredService<LiveStreamLimits>().Open);

            open.Add((await OpenAsync(host, ola, timeout.Token)).Response);
        }
        finally
        {
            foreach (var response in open)
            {
                response.Dispose();
            }
        }
    }

    [Fact]
    public void A_stream_counts_for_its_token_and_its_person_until_it_ends()
    {
        var limits = new StreamLimits(perToken: 2, perPerson: 3, total: 4);
        var (one, two) = (Guid.NewGuid(), Guid.NewGuid());
        IDisposable? Open(Guid token, string person, Aronia.Operations.ActorKind kind = Aronia.Operations.ActorKind.User) => limits.TryAcquire(token, kind, person);

        var first = Open(one, Kari);
        Assert.NotNull(first);
        Assert.NotNull(Open(one, Kari));
        Assert.Null(Open(one, Kari));
        Assert.NotNull(Open(two, Kari));
        Assert.Null(Open(two, Kari));
        // A service with the person's id isn't the person.
        var service = Open(Guid.NewGuid(), Kari, Aronia.Operations.ActorKind.Service);
        Assert.NotNull(service);
        Assert.Null(Open(Guid.NewGuid(), Ola));
        service.Dispose();
        // Ending one twice gives one place back, in both counts.
        first.Dispose();
        first.Dispose();
        Assert.Equal(2, limits.Open);
        Assert.NotNull(Open(one, Kari));
        Assert.Null(Open(two, Kari));
        Assert.NotNull(Open(Guid.NewGuid(), Ola));
    }

    [Fact]
    public async Task A_person_needs_room_for_at_least_one_live_stream()
    {
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(new Dictionary<string, string?> { ["Aronia:Live:StreamsPerPerson"] = "0" }));
        Assert.Contains("StreamsPerPerson (0)", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_quiet_live_stream_holds_one_wait_however_long_it_is_open()
    {
        const int Turns = 2_000;
        await using var host = await StartAsync();
        using var kari = await ClientAsync(host, Kari);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        await host.WaitForEventsAsync(timeout.Token);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("live", UriKind.Relative));
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await kari.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var subscriber = Assert.Single(host.Services.GetRequiredService<Aronia.Live.LiveFeed>().Subscribers());

        // Each keep-alive takes at least one turn of the stream's loop, in which its tick won over the wait.
        for (var turn = 0; turn < Turns; turn++)
        {
            string? line;
            do
            {
                var next = reader.ReadLineAsync(timeout.Token).AsTask();
                while (!next.IsCompleted)
                {
                    host.Clock.Advance(Aronia.AspNetCore.LiveStreamEndpoint.KeepAlive);
                    await Task.WhenAny(next, Task.Delay(20, timeout.Token));
                }
                line = await next;
                Assert.NotNull(line);
            }
            while (!line.StartsWith(':'));
            Assert.InRange(subscriber.Waiting, 0, 1);
        }
    }

    [Fact]
    public async Task A_live_stream_resumes_after_last_event_id_and_resets_on_a_bad_cursor()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        string cursor;
        var (first, firstSse) = await OpenAsync(host, kari, timeout.Token);
        using (first)
        {
            var ready = await firstSse.NextAsync();
            Assert.Equal("ready", ready.Event);
            cursor = ready.Id!;
        }
        (await kari.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["summary"] = "While away" } }))
            .Expect(HttpStatusCode.OK);

        var (resumed, resumedSse) = await OpenAsync(host, kari, timeout.Token, configure: r => r.Headers.TryAddWithoutValidation("Last-Event-ID", cursor));
        using (resumed)
        {
            var ready = await resumedSse.NextAsync();
            Assert.Equal("ready", ready.Event);
            Assert.Equal("{\"changed\":true}", ready.Data);
            await host.Services.GetRequiredService<Aronia.Live.LiveFeedFollower>().FollowAsync(timeout.Token);
            var hint = await resumedSse.NextAsync();
            Assert.Equal("change", hint.Event);
            Assert.Equal(article, (string?)JsonNode.Parse(hint.Data)!["entry"]);
        }

        // A cursor the host did not give out gets ready, then reset (which makes the admin read everything again).
        var (bad, badSse) = await OpenAsync(host, kari, timeout.Token, path: "live?since=not-a-cursor");
        using (bad)
        {
            Assert.Equal("ready", (await badSse.NextAsync()).Event);
            await host.Services.GetRequiredService<Aronia.Live.LiveFeedFollower>().FollowAsync(timeout.Token);
            Assert.Equal("reset", (await badSse.NextAsync()).Event);
        }
    }

    [Fact]
    public async Task A_live_stream_ends_with_expired_when_its_token_is_revoked()
    {
        await using var host = await StartAsync();
        var access = host.Services.GetRequiredService<Aronia.Operations.Access.AccessOptions>();
        var created = await host.Services.GetRequiredService<Aronia.Operations.OperationExecutor>().ExecuteAsync(
            new Aronia.Operations.Tokens.CreateToken { Name = "Kari", Client = "aronia-admin", Scopes = ["content:read"] },
            new Aronia.Operations.ExecutionOptions(Aronia.Operations.Actor.ForUser(Kari, access, ["content:read"])), Ct);
        using var client = host.CreateAuthoringClient(created.Secret);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        var (response, sse) = await OpenAsync(host, client, timeout.Token);
        using (response)
        {
            Assert.Equal("ready", (await sse.NextAsync()).Event);
            (await host.Authoring.PostJson($"tokens/{created.Token.Id}/revoke")).Expect(HttpStatusCode.OK);
            host.Clock.Advance(TimeSpan.FromSeconds(31));
            var next = await sse.NextAsync();
            Assert.Equal("expired", next.Event);
            Assert.Contains("tokenRevoked", next.Data, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_live_stream_ends_with_expired_when_the_actor_loses_content_read()
    {
        const string Watcher = "watcher@example.com";
        await using var host = await StartAsync();
        await host.ExecuteAsync(new Aronia.Operations.Users.InviteUser { Email = Watcher, Roles = ["editor"] });
        var access = host.Services.GetRequiredService<Aronia.Operations.Access.AccessOptions>();
        var created = await host.Services.GetRequiredService<Aronia.Operations.OperationExecutor>().ExecuteAsync(
            new Aronia.Operations.Tokens.CreateToken { Name = "Watcher", Scopes = ["content:read"] },
            new Aronia.Operations.ExecutionOptions(Aronia.Operations.Actor.ForUser(Watcher, access, ["content:read"]) with { Permissions = Aronia.Operations.Actor.LocalDeveloperPermissions }), Ct);
        using var client = host.CreateAuthoringClient(created.Secret);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var (response, sse) = await OpenAsync(host, client, timeout.Token);
        using (response)
        {
            Assert.Equal("ready", (await sse.NextAsync()).Event);
            // The token stays valid, but the role goes: the stream may no longer carry content hints.
            await host.ExecuteAsync(new Aronia.Operations.Users.SetUserRoles { User = Watcher, Roles = [] });
            host.Clock.Advance(TimeSpan.FromSeconds(31));
            var next = await sse.NextAsync();
            Assert.Equal("expired", next.Event);
            Assert.Contains("missingPermission", next.Data, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_live_stream_sends_presence_and_claim_hints_for_other_editors()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        var (response, sse) = await OpenAsync(host, kari, timeout.Token);
        using (response)
        {
            Assert.Equal("ready", (await sse.NextAsync()).Event);
            // Let the follower read the baseline of live holds before anything changes.
            await host.Services.GetRequiredService<Aronia.Live.LiveFeedFollower>().FollowAsync(timeout.Token);

            (await ola.PostJson($"entries/{article}/presence", new JsonObject { ["locale"] = "en" })).Expect(HttpStatusCode.OK);
            (await ola.PostJson($"entries/{article}/leases", new JsonObject { ["locale"] = "en", ["field"] = "heading" })).Expect(HttpStatusCode.OK);

            var sawPresence = false;
            var sawClaim = false;
            while (!sawPresence || !sawClaim)
            {
                var next = await sse.NextAsync();
                if (next.Event == "presence")
                {
                    var data = JsonNode.Parse(next.Data)!;
                    Assert.Equal(article, (string?)data["entry"]);
                    Assert.Equal("en", (string?)data["locale"]);
                    Assert.Null(data["field"]);
                    sawPresence = true;
                }
                else if (next.Event == "claim")
                {
                    var data = JsonNode.Parse(next.Data)!;
                    Assert.Equal(article, (string?)data["entry"]);
                    Assert.Equal("en", (string?)data["locale"]);
                    Assert.Equal("heading", (string?)data["field"]);
                    sawClaim = true;
                }
            }
        }
    }

    [Fact]
    public async Task A_live_stream_hides_hints_of_another_site_and_of_other_people()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("hidden", "Hidden", author, parent: root));
        using var kari = await ClientAsync(host, Kari);
        using var limited = await ClientAsync(host, Limited);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        var (response, sse) = await OpenAsync(host, limited, timeout.Token);
        using (response)
        {
            Assert.Equal("ready", (await sse.NextAsync()).Event);
            // Kari writes to a docs entry, which the main-only viewer cannot read.
            (await kari.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["summary"] = "For docs readers" } }))
                .Expect(HttpStatusCode.OK);
            // A change in the main site's shared draft is the next visible hint (the docs one must not arrive).
            var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("live-main", "Live", site: "main"));
            (await kari.PatchJson($"entries/{page}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Changed" } }))
                .Expect(HttpStatusCode.OK);
            while (true)
            {
                var next = await sse.NextAsync();
                if (next.Event != "change")
                {
                    continue;
                }
                var data = JsonNode.Parse(next.Data)!;
                Assert.NotEqual(article, (string?)data["entry"]);
                Assert.Equal(page, (string?)data["entry"]);
                break;
            }
        }
    }
}
