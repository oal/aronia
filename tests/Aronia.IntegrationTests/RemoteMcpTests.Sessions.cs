using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Aronia.Mcp;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>MCP sessions (docs/spec/08-agents.md#sessions): how large a message may be, and how many sessions a person has and for how long.</summary>
public sealed partial class RemoteMcpTests
{
    private const int Envelope = 64 * 1024;

    /// <summary>One answer from <c>/mcp</c>: its status, session and text.</summary>
    private sealed record McpAnswer(HttpStatusCode Status, string? Session, string Text)
    {
        /// <summary>The JSON-RPC answer, from the stream's last event or as plain JSON: the protocol allows both.</summary>
        public JsonObject Message => JsonNode.Parse(Text.StartsWith('{') ? Text :
            Text.Split('\n').Last(l => l.StartsWith("data: {", StringComparison.Ordinal))["data: ".Length..])!.AsObject();
    }

    private static async Task<McpAnswer> McpAsync(Setup setup, string token, string? json, string? session = null, HttpMethod? method = null, bool chunked = false)
    {
        using var http = new HttpClient();
        using var response = await http.SendAsync(McpRequest(setup, token, json, session, method, chunked), Ct);
        return new McpAnswer(response.StatusCode, response.Headers.TryGetValues("Mcp-Session-Id", out var ids) ? ids.First() : null, await response.Content.ReadAsStringAsync(Ct));
    }

    private static HttpRequestMessage McpRequest(Setup setup, string token, string? json, string? session, HttpMethod? method = null, bool chunked = false)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Post, new Uri(setup.Host.Address!, "/mcp"));
        if (json is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            if (chunked)
            {
                request.Headers.TransferEncodingChunked = true;
            }
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (session is not null)
        {
            request.Headers.Add("Mcp-Session-Id", session);
        }
        return request;
    }

    private static string Initialize(string name = "t", string version = "1", string capabilities = "{}", string protocol = "2025-11-25", string more = "") =>
        $$$$$"""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"{{{{{protocol}}}}}","capabilities":{{{{{capabilities}}}}},"clientInfo":{"name":"{{{{{name}}}}}","version":"{{{{{version}}}}}"}{{{{{more}}}}}}}""";

    private const string Ping = """{"jsonrpc":"2.0","id":2,"method":"ping"}""";

    private static async Task<string> TokenOfAsync(Setup setup)
    {
        using var browser = new Browser();
        return (string)(await SignInAsync(setup, browser)).Tokens["access_token"]!;
    }

    private static async Task<string> SessionAsync(Setup setup, string token)
    {
        var started = await McpAsync(setup, token, Initialize());
        Assert.True(started.Status == HttpStatusCode.OK && started.Session is not null, started.Text);
        return started.Session!;
    }

    private static async Task<HttpStatusCode> PingAsync(Setup setup, string token, string session) => (await McpAsync(setup, token, Ping, session)).Status;

    private static async Task UntilAsync(Func<Task<bool>> done)
    {
        for (var tries = 0; !await done(); tries++)
        {
            Assert.True(tries < 200, "It didn't happen in time.");
            await Task.Delay(50, Ct);
        }
    }

    [Fact]
    public async Task Params_that_are_not_well_formed_are_invalid_params_whatever_the_method()
    {
        await using var setup = await StartAsync(configure: cms => cms.AddMcp(mcp => mcp.WithTools<GreetingTools>()));
        var token = await TokenOfAsync(setup);

        async Task InvalidAsync(string message, string problem, string? session = null)
        {
            var answer = await McpAsync(setup, token, message, session);
            Assert.True(answer.Status == HttpStatusCode.OK, $"{message}: {(int)answer.Status} {answer.Text}");
            Assert.Equal((message, -32602, problem), (message, (int?)answer.Message["error"]?["code"], (string?)answer.Message["error"]?["message"]));
        }
        await InvalidAsync(Initialize(more: ""","protocolVersion":"2025-06-18" """), "The object at '/params' has a property given twice.");
        await InvalidAsync(Initialize(capabilities: """{"roots":{},"roots":{}}"""), "The object at '/params/capabilities' has a property given twice.");
        await InvalidAsync(Initialize(name: "\\ud800"), "The text at '/params/clientInfo/name' holds half of a surrogate pair.");

        var session = await SessionAsync(setup, token);
        string Request(string method, string parameters) => $$$"""{"jsonrpc":"2.0","id":4,"method":"{{{method}}}","params":{{{parameters}}}}""";
        foreach (var (method, parameters, place) in new[]
        {
            ("tools/call", """{"name":"greet","name":"greet","arguments":{"name":"a"}}""", "/params"),
            ("tools/call", """{"name":"greet","arguments":{"name":"a"},"arguments":{"name":"b"}}""", "/params"),
            ("tools/call", """{"name":"greet","arguments":{"name":"a"},"_meta":{"a":1,"a":2}}""", "/params/_meta"),
            ("tools/list", """{"cursor":"a","cursor":"b"}""", "/params"),
            ("ping", """{"_meta":{"a":1,"a":2}}""", "/params/_meta"),
            ("nothing/known", """{"a":1,"a":2}""", "/params"),
        })
        {
            await InvalidAsync(Request(method, parameters), $"The object at '{place}' has a property given twice.", session);
        }

        // A notification has no answer, so the status says it wasn't taken. The session goes on after all of it.
        var notified = await McpAsync(setup, token, """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":9,"requestId":9}}""", session);
        Assert.Equal((HttpStatusCode.BadRequest, -32602), (notified.Status, (int?)JsonNode.Parse(notified.Text)!["error"]!["code"]));
        var greeted = await McpAsync(setup, token, Request("tools/call", """{"name":"greet","arguments":{"name":"a"}}"""), session);
        Assert.Equal("Hello, a", (string?)greeted.Message["result"]!["content"]![0]!["text"]);
        Assert.Equal(HttpStatusCode.OK, await PingAsync(setup, token, session));
    }

    [Fact]
    public async Task What_a_session_keeps_of_its_client_is_small_and_a_tool_calls_arguments_may_be_large()
    {
        await using var setup = await StartAsync(configure: cms => cms.AddMcp(mcp => mcp.WithTools<GreetingTools>()));
        var token = await TokenOfAsync(setup);
        var large = new string('x', Envelope);

        // Whichever part it is in, and with or without a length up front: refused, and no session starts.
        foreach (var message in new[]
        {
            Initialize(name: large), Initialize(capabilities: $$$$$"""{"experimental":{"a":{"b":"{{{{{large}}}}}"}}}"""), Initialize(protocol: large), Initialize(more: $$$$$""","_meta":{"a":"{{{{{large}}}}}"}"""),
        })
        {
            foreach (var chunked in new[] { false, true })
            {
                var refused = await McpAsync(setup, token, message, chunked: chunked);
                Assert.Equal((HttpStatusCode.BadRequest, null), (refused.Status, refused.Session));
                Assert.Equal("tooComplex", (string?)JsonNode.Parse(refused.Text)!["reason"]);
            }
        }

        // A client with an icon or two in it starts a session; one with a name nobody gives a client doesn't get on.
        var session = (await McpAsync(setup, token, Initialize(capabilities: $$$$$"""{"experimental":{"a":{"b":"{{{{{new string('x', 40_000)}}}}}"}}}"""))).Session!;
        Assert.Equal("clientInfo's name and version may have 200 characters each.", (string?)(await McpAsync(setup, token, Initialize(name: new string('n', 201)))).Message["error"]!["message"]);
        Assert.Equal("clientInfo's name and version may have 200 characters each.", (string?)(await McpAsync(setup, token, Initialize(version: new string('n', 201)))).Message["error"]!["message"]);

        // One who gives two names has given none.
        var twice = Initialize(name: new string('n', 201)).Replace("\"clientInfo\":{", "\"clientInfo\":{\"name\":\"a\",", StringComparison.Ordinal);
        Assert.Equal("The object at '/params/clientInfo' has a property given twice.", (string?)(await McpAsync(setup, token, twice)).Message["error"]!["message"]);

        // In the session too: a client may introduce itself again, and only the arguments of a call may be large.
        string Call(string arguments, string more = "", string after = "") =>
            $$$$$"""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"greet","arguments":{{{{{arguments}}}}}{{{{{more}}}}}}{{{{{after}}}}}}""";
        foreach (var message in new[]
        {
            Initialize(name: large), Initialize(more: $$$$$""","arguments":{"a":"{{{{{large}}}}}"}"""), Call("{\"name\":\"a\"}", $$$$$""","_meta":{"a":"{{{{{large}}}}}"}"""),
            Call($$$$$"""{"name":"{{{{{large}}}}}"}""", after: ""","method":"initialize" """), $$$$$"""{"jsonrpc":"2.0","method":"notifications/{{{{{large}}}}}"}""",
        })
        {
            foreach (var chunked in new[] { false, true })
            {
                var refused = await McpAsync(setup, token, message, session, chunked: chunked);
                Assert.Equal((HttpStatusCode.BadRequest, "tooComplex"), (refused.Status, (string?)JsonNode.Parse(refused.Text)!["reason"]));
            }
        }

        // An entry's content may have 16 MiB; the text comes back whole.
        var most = new string('y', (16 * 1024 * 1024) - 20);
        foreach (var chunked in new[] { false, true })
        {
            var greeted = await McpAsync(setup, token, Call($$$$$"""{"name":"{{{{{most}}}}}"}"""), session, chunked: chunked);
            Assert.Equal($"Hello, {most}".Length, ((string)greeted.Message["result"]!["content"]![0]!["text"]!).Length);
            Assert.Equal(HttpStatusCode.BadRequest, (await McpAsync(setup, token, Call($$$$$"""{"name":"{{{{{most}}}}}{{{{{large}}}}}{{{{{large}}}}}"}"""), session, chunked: chunked)).Status);
        }
        Assert.Equal(HttpStatusCode.OK, await PingAsync(setup, token, session));
    }

    [Fact]
    public async Task A_large_document_is_written_through_a_tool()
    {
        await using var setup = await StartAsync();
        var token = await TokenOfAsync(setup);
        var session = await SessionAsync(setup, token);
        var markdown = string.Join("\\n\\n", Enumerable.Range(0, 190).Select(i => $"Paragraph {i} {new string('t', 1_000)}"));
        var created = await McpAsync(setup, token,
            $$$$$$$"""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"create_entry","arguments":{"type":"landingPage","locale":"en","dryRun":true,"fields":{"heading":"Long","body":{"$markdown":"{{{{{{{markdown}}}}}}}"}}}}}""", session);
        Assert.False((bool?)created.Message["result"]!["isError"] ?? false, created.Text[..Math.Min(created.Text.Length, 2_000)]);
    }

    [Fact]
    public async Task One_session_too_many_ends_the_persons_own_that_was_idle_longest()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Mcp:MaxSessionsPerPerson"] = "2", ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "viewer" });
        var kari = await TokenOfAsync(setup);
        setup.Oidc.User = new FakeOidcUser("ola-0001", "ola@example.com", "Ola Nordmann");
        var ola = await TokenOfAsync(setup);
        var olas = await SessionAsync(setup, ola);

        var first = await SessionAsync(setup, kari);
        var second = await SessionAsync(setup, kari);
        // Used since, so the second is the one idle longest. Another person's use of an id, or a message that starts nothing, changes nothing.
        Assert.Equal(HttpStatusCode.OK, await PingAsync(setup, kari, first));
        Assert.Equal(HttpStatusCode.Forbidden, await PingAsync(setup, ola, second));
        Assert.Equal(HttpStatusCode.BadRequest, (await McpAsync(setup, kari, Ping)).Status);
        Assert.Equal(HttpStatusCode.OK, await PingAsync(setup, kari, second));
        Assert.Equal(HttpStatusCode.OK, await PingAsync(setup, kari, first));

        var third = await SessionAsync(setup, kari);
        // The protocol's answer for a session that is gone: the client starts a new one.
        Assert.Equal(HttpStatusCode.NotFound, await PingAsync(setup, kari, second));
        Assert.Equal(HttpStatusCode.OK, await PingAsync(setup, kari, first));
        Assert.Equal(HttpStatusCode.OK, await PingAsync(setup, kari, third));
        Assert.Equal(HttpStatusCode.OK, await PingAsync(setup, ola, olas));

        // One the client ends itself makes room, so nothing else ends.
        Assert.Equal(HttpStatusCode.OK, (await McpAsync(setup, kari, null, first, HttpMethod.Delete)).Status);
        var fourth = await SessionAsync(setup, kari);
        Assert.Equal(HttpStatusCode.OK, await PingAsync(setup, kari, third));
        Assert.Equal(HttpStatusCode.OK, await PingAsync(setup, kari, fourth));

        // Many at once: never more than two go on, and every one is either there or gone.
        var many = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => McpAsync(setup, kari, Initialize())));
        Assert.All(many, m => Assert.True(m.Status is HttpStatusCode.OK or HttpStatusCode.TooManyRequests, m.Text));
        var alive = 0;
        foreach (var session in many.Select(m => m.Session).OfType<string>())
        {
            var status = await PingAsync(setup, kari, session);
            Assert.True(status is HttpStatusCode.OK or HttpStatusCode.NotFound, status.ToString());
            alive += status == HttpStatusCode.OK ? 1 : 0;
        }
        Assert.InRange(alive, 1, 2);
        Assert.Equal(HttpStatusCode.OK, await PingAsync(setup, ola, olas));
    }

    [Fact]
    public async Task A_session_with_only_an_event_stream_open_makes_room_after_the_idle_ones()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Mcp:MaxSessionsPerPerson"] = "3" });
        var token = await TokenOfAsync(setup);
        var (first, second, idle) = (await SessionAsync(setup, token), await SessionAsync(setup, token), await SessionAsync(setup, token));
        using var http = new HttpClient();
        var listening = new List<HttpResponseMessage>();
        foreach (var session in new[] { first, second })
        {
            listening.Add(await http.SendAsync(McpRequest(setup, token, null, session, HttpMethod.Get), HttpCompletionOption.ResponseHeadersRead, Ct));
            Assert.Equal(HttpStatusCode.OK, listening[^1].StatusCode);
        }

        // The idle one first, though it was used last.
        Assert.Equal(HttpStatusCode.OK, await PingAsync(setup, token, idle));
        var third = await SessionAsync(setup, token);
        Assert.Equal(HttpStatusCode.NotFound, await PingAsync(setup, token, idle));
        listening.Add(await http.SendAsync(McpRequest(setup, token, null, third, HttpMethod.Get), HttpCompletionOption.ResponseHeadersRead, Ct));

        // Then the one with a stream that was used longest ago: its client may be long gone.
        Assert.Equal(HttpStatusCode.OK, await PingAsync(setup, token, first));
        var fourth = await SessionAsync(setup, token);
        Assert.Equal(HttpStatusCode.NotFound, await PingAsync(setup, token, second));
        foreach (var session in new[] { first, third, fourth })
        {
            Assert.Equal(HttpStatusCode.OK, await PingAsync(setup, token, session));
        }
        listening.ForEach(l => l.Dispose());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_session_that_waits_for_the_persons_answer_is_never_ended_for_another(bool dropped)
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Mcp:MaxSessionsPerPerson"] = "1" }, configure: cms => cms.AddMcp(mcp => mcp.WithTools<AskingTools>()));
        var token = await TokenOfAsync(setup);
        var session = (await McpAsync(setup, token, Initialize(capabilities: """{"elicitation":{"form":{}}}"""))).Session!;
        using var http = new HttpClient(new SocketsHttpHandler { ResponseDrainTimeout = TimeSpan.Zero });
        using var listening = await http.SendAsync(McpRequest(setup, token, null, session, HttpMethod.Get), HttpCompletionOption.ResponseHeadersRead, Ct);
        using var asking = await http.SendAsync(McpRequest(setup, token, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"ask","arguments":{}}}""", session), HttpCompletionOption.ResponseHeadersRead, Ct);
        using var reader = new StreamReader(await asking.Content.ReadAsStreamAsync(Ct));
        string? line;
        do
        {
            line = await reader.ReadLineAsync(Ct);
            Assert.NotNull(line);
        }
        while (!line.Contains("elicitation/create", StringComparison.Ordinal));
        if (dropped)
        {
            // The call's connection is lost; the call still waits for the answer, which comes in a message of its own.
            var sessions = setup.Host.Services.GetRequiredService<McpSessions>();
            Assert.Equal(2, sessions.RunningOf(session));
            asking.Dispose();
            await UntilAsync(() => Task.FromResult(sessions.RunningOf(session) == 1));
        }

        var refused = await McpAsync(setup, token, Initialize());
        Assert.Equal((HttpStatusCode.TooManyRequests, null), (refused.Status, refused.Session));
        Assert.Equal("tooManySessions", (string?)JsonNode.Parse(refused.Text)!["reason"]);

        var id = JsonNode.Parse(line["data: ".Length..])!["id"]!.ToJsonString();
        Assert.Equal(HttpStatusCode.Accepted, (await McpAsync(setup, token, $$$$$"""{"jsonrpc":"2.0","id":{{{{{id}}}}},"result":{"action":"decline"}}""", session)).Status);
        // Answered: nothing of it runs, so it makes room.
        await UntilAsync(async () => (await McpAsync(setup, token, Initialize())).Status == HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.NotFound, await PingAsync(setup, token, session));
    }

    [Fact]
    public async Task Only_the_callers_own_session_takes_a_large_message()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "viewer" });
        var kari = await TokenOfAsync(setup);
        setup.Oidc.User = new FakeOidcUser("ola-0001", "ola@example.com", "Ola Nordmann");
        var ola = await TokenOfAsync(setup);
        var (own, ended) = (await SessionAsync(setup, kari), await SessionAsync(setup, kari));
        Assert.Equal(HttpStatusCode.OK, (await McpAsync(setup, kari, null, ended, HttpMethod.Delete)).Status);

        // Answered by the length alone, before anything of the message arrives; with the 404 that has a client start a new session.
        Assert.StartsWith("HTTP/1.1 404", await AnnounceAsync(setup, kari, ended), StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 404", await AnnounceAsync(setup, kari, "made-up"), StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 404", await AnnounceAsync(setup, ola, own), StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 400", await AnnounceAsync(setup, kari, null), StringComparison.Ordinal);
        Assert.Null(await AnnounceAsync(setup, kari, own, seconds: 2));

        // Without a length, once it is over the small limit.
        var large = $$$$$"""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"whoami","arguments":{"a":"{{{{{new string('x', Envelope)}}}}}"}}}""";
        var gone = await McpAsync(setup, kari, large, ended, chunked: true);
        Assert.Equal((HttpStatusCode.NotFound, -32001), (gone.Status, (int?)JsonNode.Parse(gone.Text)!["error"]!["code"]));
        Assert.Equal(HttpStatusCode.OK, await PingAsync(setup, kari, own));
    }

    /// <summary>The status line that answers a message of which only the headers (16 MiB announced) and one byte are sent; null when there is none yet.</summary>
    private static async Task<string?> AnnounceAsync(Setup setup, string token, string? session, int seconds = 20)
    {
        var address = setup.Host.Address!;
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(address.Host, address.Port, Ct);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"POST /mcp HTTP/1.1\r\nHost: {address.Authority}\r\nAuthorization: Bearer {token}\r\nAccept: application/json, text/event-stream\r\nContent-Type: application/json\r\n" +
            (session is null ? "" : $"Mcp-Session-Id: {session}\r\n") + $"Content-Length: {16 * 1024 * 1024}\r\n\r\n{{"), Ct);
        using var reader = new StreamReader(stream);
        var line = reader.ReadLineAsync(Ct).AsTask();
        return await Task.WhenAny(line, Task.Delay(TimeSpan.FromSeconds(seconds), Ct)) == line ? await line : null;
    }

    [Fact]
    public async Task A_message_takes_the_memory_of_what_has_arrived_of_it()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Headers["Mcp-Session-Id"] = "own";
        context.Request.ContentLength = 16 * 1024 * 1024;
        var body = new OneByte();
        context.Request.Body = body;
        var before = GC.GetAllocatedBytesForCurrentThread();
        await Assert.ThrowsAsync<IOException>(() => McpMessages.CheckAsync(context, 32 * 1024 * 1024, own: true));
        Assert.InRange(body.Allocated - before, 0, 1024 * 1024);
    }

    /// <summary>A body whose client sends one byte and goes; notes what had been allocated by then.</summary>
    private sealed class OneByte : MemoryStream
    {
        private bool _sent;

        public long Allocated { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent)
            {
                Allocated = GC.GetAllocatedBytesForCurrentThread();
                throw new IOException("The client is gone.");
            }
            _sent = true;
            buffer.Span[0] = (byte)'{';
            return ValueTask.FromResult(1);
        }
    }

    [McpServerToolType]
    public sealed class AskingTools
    {
        [McpServerTool(Name = "ask")]
        public static async Task<string> AskAsync(McpServer server, CancellationToken cancellationToken) =>
            (await server.ElicitAsync(new ElicitRequestParams { Message = "Go on?", RequestedSchema = new ElicitRequestParams.RequestSchema() }, cancellationToken)).Action;
    }

    [Fact]
    public async Task An_idle_session_ends_after_its_timeout()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var setup = await StartAsync(extra: new() { ["Aronia:Mcp:SessionIdleTimeout"] = "00:10:00", ["Aronia:Mcp:MaxSessionsPerPerson"] = "1" }, configure: cms =>
        {
            cms.AddMcp();
            cms.Services.Configure<HttpServerTransportOptions>(transport => transport.TimeProvider = clock);
        });
        var token = await TokenOfAsync(setup);
        var session = await SessionAsync(setup, token);
        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(HttpStatusCode.OK, await PingAsync(setup, token, session));
        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(HttpStatusCode.OK, await PingAsync(setup, token, session));
        clock.Advance(TimeSpan.FromMinutes(11));
        await UntilAsync(async () => await PingAsync(setup, token, session) == HttpStatusCode.NotFound);
        await SessionAsync(setup, token);
        Assert.Equal((TimeSpan.FromMinutes(30), 50), (new AroniaMcpOptions().SessionIdleTimeout, new AroniaMcpOptions().MaxSessionsPerPerson));
    }
}
