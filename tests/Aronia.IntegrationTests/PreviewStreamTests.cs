using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>The preview bridge's feed (docs/spec/07-frontend.md#preview): server-sent events for a preview token.</summary>
public sealed class PreviewStreamTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_preview_stream_sends_ready_then_a_change_when_the_stacks_changeset_changes()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var cs = await Cs.CreateAsync(host);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, cs);
        (await host.Query.GetJson("preview/stream")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "missingToken");

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("preview/stream", UriKind.Relative));
        PreviewTests.With(token)(request);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await host.Query.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl!.NoStore);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));

        async Task<string> NextEventAsync()
        {
            string? name = null;
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                if (line.StartsWith("event: ", StringComparison.Ordinal))
                {
                    name = line["event: ".Length..];
                }
                else if (line.Length == 0 && name is not null)
                {
                    return name;
                }
            }
            throw new InvalidOperationException("The stream ended.");
        }

        Assert.Equal("ready", await NextEventAsync());
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["heading"] = "Drafted" })).Expect(HttpStatusCode.OK);
        // The change wakes the stream through LISTEN/NOTIFY; moving the clock on wakes it too, should a notification be missed.
        var next = NextEventAsync();
        while (!next.IsCompleted)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.WhenAny(next, Task.Delay(100, timeout.Token));
        }
        Assert.Equal("change", await next);
    }

    [Fact]
    public async Task The_stream_says_whether_a_stack_changed_since_the_check_the_page_was_rendered_with()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var (mine, other) = (await Cs.CreateAsync(host), await Cs.CreateAsync(host));
        var tokens = new Dictionary<string, string>
        {
            ["shared"] = await PreviewTests.PreviewTokenAsync(host, "main", shared: true),
            ["mine"] = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, mine),
            ["stack"] = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, mine, other),
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));

        async Task<Dictionary<string, string>> CheckAsync()
        {
            var cursors = new Dictionary<string, string>();
            foreach (var (name, token) in tokens)
            {
                cursors[name] = await CursorAsync(host, token);
            }
            return cursors;
        }

        async Task<string> ChangedAsync(Dictionary<string, string> cursors)
        {
            var changed = new List<string>();
            foreach (var (name, token) in tokens)
            {
                if ((await ReadyAsync(host, token, cursors[name], timeout.Token)).Changed)
                {
                    changed.Add(name);
                }
            }
            return string.Join(',', changed);
        }

        var before = await CheckAsync();
        Assert.Equal("", await ChangedAsync(before));
        // A draft in one changeset changes the stacks it is in, and not the others.
        (await Cs.PatchAsync(host, pages[0], other, new JsonObject { ["heading"] = "Theirs" })).Expect(HttpStatusCode.OK);
        Assert.Equal("stack", await ChangedAsync(before));
        var theirs = await CheckAsync();
        Assert.Equal("", await ChangedAsync(theirs));
        // A shared draft changes all of them.
        (await Cs.PatchAsync(host, pages[0], null, new JsonObject { ["heading"] = "Shared" })).Expect(HttpStatusCode.OK);
        Assert.Equal("shared,mine,stack", await ChangedAsync(theirs));
        // Without a cursor, or with one the storage didn't make, the stream starts now.
        foreach (var since in new[] { null, "", "nonsense", "1:x", "-1:", "1:2:3", "99999999999999999999999:" })
        {
            Assert.False((await ReadyAsync(host, tokens["shared"], since, timeout.Token)).Changed);
        }
        // Where a dropped stream left off goes before the page's cursor, which its address still has.
        Assert.False((await ReadyAsync(host, tokens["shared"], before["shared"], timeout.Token, lastEventId: await CursorAsync(host, tokens["shared"]))).Changed);
        Assert.True((await ReadyAsync(host, tokens["shared"], null, timeout.Token, lastEventId: before["shared"])).Changed);
    }

    /// <summary>
    /// Positions are given out when an event is written, not when it commits: a write can commit after another one with a higher
    /// position, before or after the page was read.
    /// </summary>
    [Fact]
    public async Task A_write_that_commits_after_a_later_numbered_one_is_a_change()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "With one writer, transactions commit in the order of their events.");
        await using var host = await Hosts.StartAsync();
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        await using var late = new NpgsqlConnection(host.ConnectionString);
        await late.OpenAsync(timeout.Token);
        await using var open = await late.BeginTransactionAsync(timeout.Token);
        await EventLogTests.InsertEventAsync(late, open, "test.late");
        // An unrelated transaction that stays open all along holds nothing back.
        await using var unrelated = new NpgsqlConnection(host.ConnectionString);
        await unrelated.OpenAsync(timeout.Token);
        await using var running = await unrelated.BeginTransactionAsync(timeout.Token);
        await using (var xid = new NpgsqlCommand("SELECT pg_current_xact_id()", unrelated, running))
        {
            await xid.ExecuteScalarAsync(timeout.Token);
        }

        // A page read while the write was open, a later-numbered one having committed.
        await CommitEventAsync(host, "test.before", timeout.Token);
        var page = await CursorAsync(host, token);
        Assert.False((await ReadyAsync(host, token, page, timeout.Token)).Changed);

        using var response = await OpenAsync(host, token, timeout.Token);
        using var stream = new Stream(response, new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token)), timeout.Token);
        Assert.Equal("ready", (await stream.NextAsync()).Name);
        await CommitEventAsync(host, "test.first", timeout.Token);
        Assert.Equal("change", (await SoonAsync(host, stream, timeout.Token)).Name);
        var refreshed = await CursorAsync(host, token);
        await open.CommitAsync(timeout.Token);
        Assert.Equal("change", (await SoonAsync(host, stream, timeout.Token)).Name);
        // The page's own cursor finds it too, and so does the reload's that came before the commit; one after it doesn't.
        Assert.True((await ReadyAsync(host, token, page, timeout.Token)).Changed);
        Assert.True((await ReadyAsync(host, token, refreshed, timeout.Token)).Changed);
        Assert.False((await ReadyAsync(host, token, await CursorAsync(host, token), timeout.Token)).Changed);
        // Each change's id is a cursor that has it.
        Assert.False((await ReadyAsync(host, token, null, timeout.Token, lastEventId: stream.Id)).Changed);
    }

    /// <summary>The cursor a page rendered now gets, from the preview check.</summary>
    private static async Task<string> CursorAsync(AroniaTestHost host, string token) =>
        (string)(await host.Query.GetJson("preview", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json["cursor"]!;

    /// <summary>What a stream opened now says it starts at.</summary>
    private static async Task<(long Position, bool Changed)> ReadyAsync(AroniaTestHost host, string token, string? since, CancellationToken ct, string? lastEventId = null)
    {
        var response = await OpenAsync(host, token, ct, since, lastEventId);
        using var stream = new Stream(response, new StreamReader(await response.Content.ReadAsStreamAsync(ct)), ct);
        var (name, data) = await stream.NextAsync();
        Assert.Equal("ready", name);
        var ready = JsonNode.Parse(data)!;
        return ((long)ready["position"]!, (bool)ready["changed"]!);
    }

    private static async Task CommitEventAsync(AroniaTestHost host, string type, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await EventLogTests.InsertEventAsync(connection, transaction, type);
        await transaction.CommitAsync(ct);
    }

    /// <summary>The stream's next event, the clock moved on for the fallback query (these events send no NOTIFY).</summary>
    private static async Task<(string Name, string Data)> SoonAsync(AroniaTestHost host, Stream stream, CancellationToken ct)
    {
        var next = stream.NextAsync();
        while (!next.IsCompleted)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.WhenAny(next, Task.Delay(50, ct));
        }
        return await next;
    }

    [Fact]
    public async Task A_shared_drafts_preview_stream_sends_a_change_for_a_draft_write_as_the_admins_pane_needs()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await OpenAsync(host, token, timeout.Token);
        using var stream = new Stream(response, new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token)), timeout.Token);
        Assert.Equal("ready", (await stream.NextAsync()).Name);
        // An autosave of the shared draft (no changeset): the pane's preview re-renders through this event.
        (await Cs.PatchAsync(host, pages[0], null, new JsonObject { ["heading"] = "Typed in the admin" })).Expect(HttpStatusCode.OK);
        var next = stream.NextAsync();
        while (!next.IsCompleted)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.WhenAny(next, Task.Delay(100, timeout.Token));
        }
        Assert.Equal("change", (await next).Name);
    }

    private sealed class Stream(HttpResponseMessage response, StreamReader reader, CancellationToken ct) : IDisposable
    {
        public HttpResponseMessage Response => response;

        /// <summary>The last id the stream sent, as a browser keeps it.</summary>
        public string? Id { get; private set; }

        public async Task<(string Name, string Data)> NextAsync()
        {
            string? name = null;
            var data = "";
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.StartsWith("event: ", StringComparison.Ordinal))
                {
                    name = line["event: ".Length..];
                }
                else if (line.StartsWith("id: ", StringComparison.Ordinal))
                {
                    Id = line["id: ".Length..];
                }
                else if (line.StartsWith("data: ", StringComparison.Ordinal))
                {
                    data = line["data: ".Length..];
                }
                else if (line.Length == 0 && name is not null)
                {
                    return (name, data);
                }
            }
            throw new InvalidOperationException("The stream ended.");
        }

        public void Dispose()
        {
            reader.Dispose();
            response.Dispose();
        }
    }

    private static async Task<HttpResponseMessage> OpenAsync(AroniaTestHost host, string token, CancellationToken ct, string? since = null, string? lastEventId = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("preview/stream" + (since is null ? "" : "?since=" + Uri.EscapeDataString(since)), UriKind.Relative));
        if (lastEventId is not null)
        {
            request.Headers.Add("Last-Event-ID", lastEventId);
        }
        PreviewTests.With(token)(request);
        return await host.Query.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    [Fact]
    public async Task A_revoked_preview_token_ends_its_stream_at_the_next_recheck()
    {
        await using var host = await Hosts.StartAsync();
        var cs = await Cs.CreateAsync(host);
        var created = (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = false, ["changesets"] = new JsonArray(cs) }))
            .Expect(HttpStatusCode.Created).Json;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var response = await OpenAsync(host, (string)created["secret"]!, timeout.Token);
        using var stream = new Stream(response, new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token)), timeout.Token);
        Assert.Equal("ready", (await stream.NextAsync()).Name);
        (await host.Authoring.PostJson($"tokens/{(string)created["token"]!["id"]!}/revoke", new JsonObject())).Expect(HttpStatusCode.OK);
        // The revocation is itself an event (a change); the stream ends at the re-check that follows.
        (string Name, string Data) received;
        do
        {
            var next = stream.NextAsync();
            while (!next.IsCompleted)
            {
                host.Clock.Advance(TimeSpan.FromSeconds(5));
                await Task.WhenAny(next, Task.Delay(100, timeout.Token));
            }
            received = await next;
        }
        while (received.Name == "change");
        var (name, data) = received;
        Assert.Equal("expired", name);
        Assert.Contains("tokenRevoked", data, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Preview_streams_are_capped_per_token()
    {
        await using var host = await Hosts.StartAsync();
        var cs = await Cs.CreateAsync(host);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, cs);
        var other = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, cs);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var open = new List<HttpResponseMessage>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                open.Add(await OpenAsync(host, token, timeout.Token));
                Assert.Equal(HttpStatusCode.OK, open[^1].StatusCode);
            }
            using var fifth = await OpenAsync(host, token, timeout.Token);
            Assert.Equal((HttpStatusCode)429, fifth.StatusCode);
            var problem = JsonNode.Parse(await fifth.Content.ReadAsStringAsync(timeout.Token))!;
            Assert.Equal("tooManyStreams", (string?)problem["reason"]);
            using var another = await OpenAsync(host, other, timeout.Token);
            Assert.Equal(HttpStatusCode.OK, another.StatusCode);
        }
        finally
        {
            foreach (var response in open)
            {
                response.Dispose();
            }
        }
        // Closed streams give their places back (once the server sees the client go).
        var limits = host.Services.GetRequiredService<Aronia.AspNetCore.PreviewStreamLimits>();
        for (var i = 0; i < 100 && limits.Open > 0; i++)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(50, timeout.Token);
        }
        Assert.Equal(0, limits.Open);
    }
}
