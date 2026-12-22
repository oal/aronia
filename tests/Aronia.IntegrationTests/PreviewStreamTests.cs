using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Testing;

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
    public async Task The_check_answers_the_position_the_stream_starts_at_for_each_stack()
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

        async Task<Dictionary<string, long>> PositionsAsync()
        {
            var positions = new Dictionary<string, long>();
            foreach (var (name, token) in tokens)
            {
                var position = (long)(await host.Query.GetJson("preview", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json["position"]!;
                var response = await OpenAsync(host, token, timeout.Token);
                using var stream = new Stream(response, new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token)), timeout.Token);
                var ready = await stream.NextAsync();
                Assert.Equal(("ready", position), (ready.Name, (long)JsonNode.Parse(ready.Data)!["position"]!));
                positions[name] = position;
            }
            return positions;
        }

        var before = await PositionsAsync();
        // A draft in one changeset is later for the stacks it is in, and nothing to the others.
        (await Cs.PatchAsync(host, pages[0], other, new JsonObject { ["heading"] = "Theirs" })).Expect(HttpStatusCode.OK);
        var theirs = await PositionsAsync();
        Assert.Equal((before["shared"], before["mine"]), (theirs["shared"], theirs["mine"]));
        Assert.True(theirs["stack"] > before["stack"]);
        // A shared draft is later for all of them.
        (await Cs.PatchAsync(host, pages[0], null, new JsonObject { ["heading"] = "Shared" })).Expect(HttpStatusCode.OK);
        Assert.All(await PositionsAsync(), p => Assert.True(p.Value > theirs[p.Key]));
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

    private static async Task<HttpResponseMessage> OpenAsync(AroniaTestHost host, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("preview/stream", UriKind.Relative));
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
