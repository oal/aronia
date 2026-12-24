using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Webhooks;

namespace Aronia.IntegrationTests;

/// <summary>
/// A receiver, or a proxy before it, that closes a kept-alive connection just as a delivery goes out on it (#316): the message is
/// sent once more on a new connection, in the same attempt, and only when nothing at all came back.
/// </summary>
public sealed class WebhookConnectionTests
{
    private static Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: configuration);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string NoContent = "HTTP/1.1 204 No Content\r\n\r\n";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_kept_alive_connection_the_receiver_closes_under_a_delivery_costs_no_attempt(bool reset)
    {
        await using var receiver = new RawReceiver(Reply.Send(NoContent), reset ? Reply.Reset : Reply.Close, Reply.Send(NoContent));
        await using var host = await StartAsync();
        var webhook = await CreateAsync(host, receiver);
        // The first delivery leaves its connection open; the receiver closes it once it has read the second one.
        Assert.Equal("succeeded", (string?)(await TestAsync(host, webhook.Id))["state"]);
        var second = await TestAsync(host, webhook.Id);

        Assert.Equal("succeeded", (string?)second["state"]);
        Assert.Equal(204, (int)second["lastStatus"]!);
        Assert.Null((string?)second["lastError"]);
        Assert.Equal(1, (int)second["attempts"]!);
        var requests = receiver.Requests.ToList();
        Assert.Equal([1, 1, 2], requests.Select(r => r.Connection));
        Assert.Equal(requests[1].Body, requests[2].Body);
        Assert.Equal(requests[1].Headers["webhook-id"], requests[2].Headers["webhook-id"]);
        Assert.NotEqual(requests[0].Headers["webhook-id"], requests[1].Headers["webhook-id"]);
        Assert.All(requests, r => Assert.True(WebhookSignature.Verify(webhook.Secret, r.Headers["webhook-id"], r.Headers["webhook-timestamp"],
            r.Headers["webhook-signature"], r.Body, host.Clock.GetUtcNow(), TimeSpan.FromMinutes(5))));
        // One delivery each, and no failure on the webhook.
        Assert.Equal(2, (await host.Authoring.GetJson($"webhooks/{webhook.Id}/deliveries")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Count);
        Assert.Equal(0, (int)(await host.Authoring.GetJson($"webhooks/{webhook.Id}")).Expect(HttpStatusCode.OK).Json["failures"]!);
    }

    [Fact]
    public async Task A_connection_closed_before_the_delivery_starts_is_left_for_a_new_one()
    {
        await using var receiver = new RawReceiver(Reply.SendAndClose(NoContent), Reply.Send(NoContent));
        await using var host = await StartAsync();
        var webhook = await CreateAsync(host, receiver);
        Assert.Equal("succeeded", (string?)(await TestAsync(host, webhook.Id))["state"]);
        await Task.Delay(200, Ct);
        Assert.Equal("succeeded", (string?)(await TestAsync(host, webhook.Id))["state"]);
        Assert.Equal([1, 2], receiver.Requests.Select(r => r.Connection));
    }

    [Fact]
    public async Task A_message_goes_out_twice_at_most_and_that_is_one_failed_attempt_retried_later()
    {
        await using var receiver = new RawReceiver(Reply.Send(NoContent), Reply.Close, Reply.Close, Reply.Send(NoContent));
        await using var host = await StartAsync();
        var webhook = await CreateAsync(host, receiver);
        Assert.Equal("succeeded", (string?)(await TestAsync(host, webhook.Id))["state"]);
        await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await DeliverAsync(host, () => receiver.Requests.Count >= 3);
        var sender = host.Services.GetRequiredService<WebhookSender>();
        Assert.Equal(0, await sender.RunAsync(Ct));

        var failed = await OnlyDeliveryAsync(host, webhook.Id);
        Assert.Equal(("pending", 1, null), ((string?)failed["state"], (int)failed["attempts"]!, (int?)failed["lastStatus"]));
        Assert.NotNull((string?)failed["lastError"]);
        Assert.Equal([1, 1, 2], receiver.Requests.Select(r => r.Connection));
        Assert.Equal(1, (int)(await host.Authoring.GetJson($"webhooks/{webhook.Id}")).Expect(HttpStatusCode.OK).Json["failures"]!);

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await sender.RunAsync(Ct));
        var delivered = await OnlyDeliveryAsync(host, webhook.Id);
        Assert.Equal(("succeeded", 2), ((string?)delivered["state"], (int)delivered["attempts"]!));
        Assert.Single(receiver.Requests.Skip(1).Select(r => r.Headers["webhook-id"]).Distinct());
    }

    [Fact]
    public async Task A_new_connection_that_ends_without_an_answer_is_a_failed_attempt_sent_once()
    {
        await using var receiver = new RawReceiver(Reply.Close, Reply.Send(NoContent));
        await using var host = await StartAsync();
        var failed = await TestAsync(host, (await CreateAsync(host, receiver)).Id);
        Assert.NotEqual("succeeded", (string?)failed["state"]);
        Assert.NotNull((string?)failed["lastError"]);
        Assert.Single(receiver.Requests);
    }

    [Fact]
    public async Task Any_part_of_an_answer_is_one_and_nothing_is_sent_again()
    {
        foreach (var (answer, status) in new (string, int?)[]
        {
            ("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", 503),
            ("HTTP/1.1 500 Internal Server Error\r\nContent-", null),
            ("H", null),
        })
        {
            // On a new connection and on a kept-alive one.
            await using var receiver = new RawReceiver(Reply.SendAndClose(answer), Reply.Send(NoContent), Reply.SendAndClose(answer));
            await using var host = await StartAsync();
            var webhook = await CreateAsync(host, receiver);
            var first = await TestAsync(host, webhook.Id);
            Assert.Equal((false, status), ((string?)first["state"] == "succeeded", (int?)first["lastStatus"]));
            Assert.Equal("succeeded", (string?)(await TestAsync(host, webhook.Id))["state"]);
            var third = await TestAsync(host, webhook.Id);
            Assert.Equal((false, status), ((string?)third["state"] == "succeeded", (int?)third["lastStatus"]));
            Assert.Equal([1, 2, 2], receiver.Requests.Select(r => r.Connection));
        }
    }

    [Fact]
    [Trait("Timing", "true")]
    public async Task A_timeout_is_not_sent_again_and_one_timeout_covers_both_sends()
    {
        var configuration = new Dictionary<string, string?> { ["Aronia:Webhooks:Timeout"] = "00:00:02" };
        await using (var silent = new RawReceiver(Reply.Nothing))
        {
            await using var host = await StartAsync(configuration);
            var result = await TestAsync(host, (await CreateAsync(host, silent)).Id);
            Assert.Equal("No response within 2 seconds.", (string?)result["lastError"]);
            Assert.Single(silent.Requests);
        }
        // Closed after most of the timeout, then silence: what is left of it is all the second send gets.
        await using (var slow = new RawReceiver(Reply.Send(NoContent), Reply.Close with { After = TimeSpan.FromSeconds(1.5) }, Reply.Nothing))
        {
            await using var host = await StartAsync(configuration);
            var webhook = await CreateAsync(host, slow);
            Assert.Equal("succeeded", (string?)(await TestAsync(host, webhook.Id))["state"]);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = await TestAsync(host, webhook.Id);
            Assert.Equal("No response within 2 seconds.", (string?)result["lastError"]);
            Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(1.9), TimeSpan.FromSeconds(3.4));
            Assert.Equal(3, slow.Requests.Count);
        }
    }

    [Theory]
    [InlineData(200, true, false)]
    [InlineData(200, true, true)]
    [InlineData(500, false, false)]
    public async Task A_body_that_never_finishes_ends_with_the_timeout_and_the_status_decides(int status, bool succeeds, bool closes)
    {
        await using var stalled = new RawReceiver(new Reply($"HTTP/1.1 {status} Status\r\nContent-Length: 1000\r\n\r\nstarted", closes));
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Webhooks:Timeout"] = "00:00:02" });
        var webhook = await CreateAsync(host, stalled);
        var result = await TestAsync(host, webhook.Id).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal((succeeds, status), ((string?)result["state"] == "succeeded", (int?)result["lastStatus"]));
        Assert.Equal(succeeds ? null : "HTTP 500", (string?)result["lastError"]);
        Assert.Single(stalled.Requests);
        Assert.Equal("started", (string?)result["lastResponse"]);
    }

    [Theory]
    // In the body, and in a status line that an exception's message quotes.
    [InlineData("HTTP/1.1 500 Status\r\nContent-Length: 3\r\n\r\na\0b", 500, "a\uFFFDb", "HTTP 500")]
    [InlineData("HTTP/1.1 200 Status\r\nContent-Length: 3\r\n\r\na\0b", 200, "a\uFFFDb", null)]
    [InlineData("HTTP/1.1 2\00 Status\r\n\r\n", null, null, "2\uFFFD0")]
    public async Task A_nul_in_an_answer_is_replaced_and_the_attempt_is_recorded(string answer, int? status, string? response, string? error)
    {
        await using var receiver = new RawReceiver(Reply.SendAndClose(answer), Reply.SendAndClose(answer));
        await using var host = await StartAsync();
        var webhook = await CreateAsync(host, receiver);
        await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await DeliverAsync(host, () => !receiver.Requests.IsEmpty);
        foreach (var delivery in new[] { await OnlyDeliveryAsync(host, webhook.Id), await TestAsync(host, webhook.Id) })
        {
            Assert.NotEqual("sending", (string?)delivery["state"]);
            Assert.Equal((status, response), ((int?)delivery["lastStatus"], (string?)delivery["lastResponse"]));
            if (error is null)
            {
                Assert.Null((string?)delivery["lastError"]);
            }
            else
            {
                Assert.Contains(error, (string?)delivery["lastError"], StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task The_second_send_checks_the_address_again()
    {
        await using var receiver = new RawReceiver(Reply.Send(NoContent), Reply.Close, Reply.Send(NoContent));
        await using var host = await StartAsync();
        var webhook = await CreateAsync(host, receiver);
        var options = new WebhookOptions { AllowPrivateTargets = false };
        // Private targets are refused on the first send's connection already, and that isn't tried again.
        using var guarded = new WebhookSender(host.Services.GetRequiredService<IStorage>(), options, host.Clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WebhookSender>.Instance);
        var delivery = WebhookDispatcher.NewDelivery(webhook, "msg_1", null, "webhook.test", [], host.Clock.GetUtcNow());
        Assert.Contains("private", (await guarded.SendAsync(webhook, delivery, Ct)).Error, StringComparison.Ordinal);
        Assert.Empty(receiver.Requests);

        // With the first send's connection let through, the one for the second is refused.
        using var connected = new SocketsHttpHandler();
        using var half = new WebhookSender(host.Services.GetRequiredService<IStorage>(), options, host.Clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WebhookSender>.Instance, handler: WebhookExchange.Watch(connected));
        Assert.True((await half.SendAsync(webhook, delivery, Ct)).Success);
        var refused = await half.SendAsync(webhook, delivery, Ct);
        Assert.False(refused.Success);
        Assert.Contains("private", refused.Error, StringComparison.Ordinal);
        Assert.Equal(2, receiver.Requests.Count);
    }

    [Fact]
    public async Task A_configured_webhook_may_target_a_private_address_by_itself()
    {
        await using var receiver = new RawReceiver(Reply.Send(NoContent), Reply.Send(NoContent));
        await using var host = await StartAsync();
        var created = await CreateAsync(host, receiver);
        var options = new WebhookOptions
        {
            AllowPrivateTargets = false,
            Endpoints = { ["web"] = new() { Url = receiver.Url, Secret = created.Secret, Kind = WebhookKinds.Revalidate, AllowPrivateTargets = true } },
        };
        var storage = host.Services.GetRequiredService<IStorage>();
        await new ConfiguredWebhookSync(storage, options, host.Clock).RunAsync(Ct);
        WebhookRow configured;
        await using (var session = await storage.BeginAsync(Ct))
        {
            configured = (await session.Platform.GetWebhookByNameAsync("web", Ct))!;
        }
        using var sender = new WebhookSender(storage, options, host.Clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<WebhookSender>.Instance);
        var delivery = WebhookDispatcher.NewDelivery(configured, "msg_1", null, "webhook.test", [], host.Clock.GetUtcNow());
        Assert.True((await sender.SendAsync(configured, delivery, Ct)).Success);
        // One made through the API doesn't get its right, whatever its name.
        foreach (var other in new[] { created, created with { Name = "web" } })
        {
            Assert.Contains("private", (await sender.SendAsync(other, delivery, Ct)).Error, StringComparison.Ordinal);
        }
        Assert.Single(receiver.Requests);

        options.Endpoints["web"].AllowPrivateTargets = false;
        var refused = await Assert.ThrowsAsync<Aronia.Problems.ProblemException>(() => new ConfiguredWebhookSync(storage, options, host.Clock).RunAsync(Ct));
        Assert.Equal("unsafeUrl", refused.Problem.Reason);
    }

    private static async Task<WebhookRow> CreateAsync(AroniaTestHost host, RawReceiver receiver)
    {
        var id = Guid.Parse((string)(await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "front-end", ["url"] = receiver.Url, ["events"] = new JsonArray("entry.published"),
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!);
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
        return (await session.Platform.GetWebhookAsync(id, Ct))!;
    }

    private static async Task<JsonNode> TestAsync(AroniaTestHost host, Guid webhook) =>
        (await host.Authoring.PostJson($"webhooks/{webhook}/test")).Expect(HttpStatusCode.OK).Json;

    private static async Task<JsonNode> OnlyDeliveryAsync(AroniaTestHost host, Guid webhook) =>
        Assert.Single((await host.Authoring.GetJson($"webhooks/{webhook}/deliveries")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray(), d => (string?)d!["type"] != "webhook.test")!;

    /// <summary>Dispatches and sends every event committed so far, after waiting for them to pass the event log's horizon.</summary>
    private static async Task DeliverAsync(AroniaTestHost host, Func<bool> done, [CallerArgumentExpression(nameof(done))] string waitedFor = "the delivery")
    {
        await host.WaitForEventsAsync(Ct);
        await host.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
        await host.Services.GetRequiredService<WebhookSender>().RunAsync(Ct);
        if (!done())
        {
            throw new InvalidOperationException($"The webhook didn't deliver {waitedFor}.");
        }
    }

    /// <summary>What the receiver does once it has read a request: writes this, then closes the connection, resets it or keeps it.</summary>
    private sealed record Reply(string Text, bool Closes, bool Resets = false)
    {
        public TimeSpan After { get; init; }

        public static Reply Nothing => new("", false);
        public static Reply Close => new("", true);
        public static Reply Reset => new("", true, true);
        public static Reply Send(string text) => new(text, false);
        public static Reply SendAndClose(string text) => new(text, true);
    }

    /// <summary>A receiver on a bare socket, which answers its n-th request (on whatever connection) with the n-th reply, and the ones after with nothing.</summary>
    private sealed class RawReceiver : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentBag<Task> _connections = [];
        private readonly Reply[] _replies;
        private readonly Task _accepting;
        private int _received;

        public RawReceiver(params Reply[] replies)
        {
            _replies = replies;
            _listener.Start();
            _accepting = AcceptAsync();
        }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/hook";

        public ConcurrentQueue<(int Connection, IReadOnlyDictionary<string, string> Headers, string Body)> Requests { get; } = new();

        private async Task AcceptAsync()
        {
            try
            {
                for (var number = 1; ; number++)
                {
                    _connections.Add(ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token), number));
                }
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                // Stopped while it was accepting: the listener is disposed and the socket ends with whatever exception that gives.
            }
        }

        private async Task ServeAsync(TcpClient client, int number)
        {
            using var _ = client;
            try
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.Latin1, leaveOpen: true);
                while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 })
                {
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } line)
                    {
                        headers[line[..line.IndexOf(':', StringComparison.Ordinal)]] = line[(line.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim();
                    }
                    var body = new char[int.Parse(headers["content-length"], System.Globalization.CultureInfo.InvariantCulture)];
                    await reader.ReadBlockAsync(body, _stop.Token);
                    Requests.Enqueue((number, headers, Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(body))));
                    var index = Interlocked.Increment(ref _received) - 1;
                    var reply = index < _replies.Length ? _replies[index] : Reply.Nothing;
                    await Task.Delay(reply.After, _stop.Token);
                    await stream.WriteAsync(Encoding.Latin1.GetBytes(reply.Text), _stop.Token);
                    if (reply.Closes)
                    {
                        if (reply.Resets)
                        {
                            client.LingerState = new LingerOption(true, 0);
                        }
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Dispose();
            await _accepting;
            await Task.WhenAll(_connections);
            _stop.Dispose();
        }
    }
}
