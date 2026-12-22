using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Aronia.Cli.Host;
using Aronia.Cli.Mcp;
using Aronia.Cli.Output;

namespace Aronia.Cli.Tests;

/// <summary>
/// The CLI's boundaries: a catalog can't send the token to another host, cached catalogs are per host and checked,
/// sign-in mints one agent token with the person's token kept off agent requests, and the MCP server survives
/// malformed messages, honours cancellation and exits when stdin closes.
/// </summary>
public sealed class HardeningTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aronia-hard-").FullName;
    private readonly ConcurrentQueue<HttpRequestMessage> _requests = new();
    private Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond = (_, _) => throw new HttpRequestException("refused");
    private readonly Dictionary<string, string> _env = new(StringComparer.Ordinal);

    public HardeningTests() => _env["ARONIA_CONFIG_DIR"] = Path.Combine(_dir, "config");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_download_that_stops_coming_fails_and_a_slow_one_that_goes_on_doesnt(bool stalls)
    {
        // Eight bytes 100 ms apart take longer than the limit in all, but never go without a byte for that long.
        _respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new TricklingStream(8, stalls)) });
        using var writer = new StringWriter();
        var context = Context(writer, writer, idle: TimeSpan.FromMilliseconds(600));
        using var connection = Connection.Open(context, new CliOutput(context, OutputFormat.Json), "http://cms.example.com");
        // The file of an earlier export is there already.
        var path = Path.Combine(_dir, "files", "a.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "earlier");
        var download = Aronia.Cli.Plans.PlanExport.DownloadAsync(connection, "a", "a.bin", new string('0', 64), path, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        if (stalls)
        {
            var problem = (await Assert.ThrowsAsync<CliProblemException>(() => download)).Problem;
            Assert.Equal(("unavailable", "unreachable"), (problem.Code, problem.Reason));
            Assert.Equal("earlier", File.ReadAllText(path));
        }
        else
        {
            Assert.True(await download);
            Assert.Equal(8, new FileInfo(path).Length);
        }
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    /// <summary>A body that comes a byte at a time, then ends or goes silent.</summary>
    private sealed class TricklingStream(int bytes, bool stalls) : MemoryStream
    {
        private int _left = bytes;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(_left > 0 ? TimeSpan.FromMilliseconds(100) : stalls ? Timeout.InfiniteTimeSpan : TimeSpan.Zero, cancellationToken);
            return _left-- > 0 ? 1 : 0;
        }
    }

    private CliContext Context(TextWriter output, TextWriter error, TextReader? input = null, TimeSpan? idle = null) => new()
    {
        Out = output,
        Error = error,
        In = input ?? TextReader.Null,
        IsTerminal = false,
        WorkingDirectory = _dir,
        GetEnvironmentVariable = name => _env.GetValueOrDefault(name),
        CreateHttpHandler = () => new Handler(this),
        DownloadIdleTimeout = idle ?? TimeSpan.FromMinutes(1),
        Delay = (_, _) => Task.CompletedTask,
    };

    private sealed class Handler(HardeningTests owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            owner._requests.Enqueue(request);
            return owner._respond(request, cancellationToken);
        }
    }

    private static HttpResponseMessage Json(JsonNode body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json") };

    private static JsonObject Meta(string hash = "sha256:abc") => new()
    {
        ["version"] = CliOutput.Version, ["environment"] = "development", ["catalogHash"] = hash, ["schemaHash"] = "s",
        ["actor"] = new JsonObject { ["kind"] = "user", ["id"] = "dev", ["name"] = "Dev" },
    };

    private static JsonObject Catalog(string path) => new()
    {
        ["items"] = new JsonArray(new JsonObject
        {
            ["name"] = "things.get", ["effect"] = "read", ["scope"] = "content:read", ["summary"] = "Gets a thing.",
            ["http"] = new JsonObject { ["method"] = "GET", ["path"] = path, ["successStatus"] = 200 },
            ["input"] = new JsonObject { ["type"] = "object" },
        }),
    };

    private async Task<(int Exit, JsonObject Out)> RunAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await AroniaCli.RunAsync(args, Context(output, error), TestContext.Current.CancellationToken);
        return (exit, (JsonObject)JsonNode.Parse(output.ToString())!);
    }

    [Fact]
    public async Task Aronia_dev_with_a_missing_container_cli_is_a_typed_usage_problem()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "Example.Cms"));
        File.WriteAllText(Path.Combine(_dir, "aronia.json"),
            """{ "environments": { "local": { "url": "http://localhost:5999" } }, "dev": { "host": "Example.Cms" } }""");
        _env["ARONIA_CONTAINER_CLI"] = Path.Combine(_dir, "no-such-podman");
        var (exit, output) = await RunAsync("dev", "--no-web", "--no-seed");
        Assert.Equal(1, exit);
        Assert.Equal("usage", (string?)output["error"]?["code"]);
        Assert.Equal("noContainerRuntime", (string?)output["error"]?["reason"]);
    }

    [Theory]
    [InlineData("https://evil.example.com/steal")]
    [InlineData("//evil.example.com/steal")]
    [InlineData("/api/authoring/v1/../../steal")]
    [InlineData("\\\\evil.example.com\\steal")]
    [InlineData("/api/authoring/v1/things?x=1")]
    public async Task A_catalog_path_that_isnt_on_the_host_is_refused_and_no_token_leaves(string path)
    {
        _env["ARONIA_TOKEN"] = "aru_secret_token_value";
        _respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/authoring/v1/meta" => Json(Meta()),
            "/api/authoring/v1/operations" => Json(Catalog(path)),
            _ => new HttpResponseMessage(HttpStatusCode.OK),
        });
        var (exit, output) = await RunAsync("op", "things.get", "--env", "http://localhost:5999");
        Assert.NotEqual(0, exit);
        Assert.Equal("unsafeCatalogPath", (string?)output["error"]!["reason"]);
        Assert.All(_requests, r => Assert.Equal("localhost", r.RequestUri!.Host));
        Assert.DoesNotContain(_requests, r => r.RequestUri!.AbsolutePath.Contains("steal", StringComparison.Ordinal));
    }

    [Fact]
    public void Catalog_paths_on_the_host_pass_the_rule()
    {
        Assert.True(CatalogPaths.IsHostPath("/api/authoring/v1/entries/{entry}/publish"));
        Assert.True(CatalogPaths.IsHostPath("entries/{entry}"));
        Assert.False(CatalogPaths.IsHostPath("/"));
        Assert.False(CatalogPaths.IsHostPath("http:evil"));
        Assert.False(CatalogPaths.IsHostPath("/a//b"));
        Assert.False(CatalogPaths.IsHostPath("/a/./b"));
        Assert.True(CatalogPaths.IsOnHost(new Uri("http://h:5/base/"), new Uri("http://h:5/base/x")));
        Assert.False(CatalogPaths.IsOnHost(new Uri("http://h:5/base/"), new Uri("http://h:6/base/x")));
        Assert.False(CatalogPaths.IsOnHost(new Uri("http://h:5/base/"), new Uri("http://h:5/other")));
    }

    [Fact]
    public async Task A_cached_catalog_is_per_host_and_checked_against_its_hash()
    {
        _env["ARONIA_TOKEN"] = "aru_secret_token_value";
        var catalogs = new Dictionary<string, string>
        {
            ["a.localhost"] = "/api/authoring/v1/things",
            ["b.localhost"] = "/api/authoring/v1/other-things",
        };
        _respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/authoring/v1/meta" => Json(Meta("sha256:same")),
            "/api/authoring/v1/operations" => Json(Catalog(catalogs[request.RequestUri.Host])),
            _ => Json(new JsonObject { ["host"] = request.RequestUri.Host }),
        });
        Assert.Equal(0, (await RunAsync("op", "things.get", "--env", "http://a.localhost:5999")).Exit);
        // Host b claims the same catalog hash: host a's cached catalog isn't used for it.
        Assert.Equal(0, (await RunAsync("op", "things.get", "--env", "http://b.localhost:5999")).Exit);
        Assert.Contains(_requests, r => r.RequestUri!.Host == "b.localhost" && r.RequestUri.AbsolutePath == "/api/authoring/v1/operations");
        Assert.Contains(_requests, r => r.RequestUri!.Host == "b.localhost" && r.RequestUri.AbsolutePath == "/api/authoring/v1/other-things");

        // A cached catalog whose content was changed is read again from the host.
        var cacheDir = Path.Combine(_dir, "config", "cache");
        foreach (var file in Directory.GetFiles(cacheDir, "catalog-*.json"))
        {
            File.WriteAllText(file, File.ReadAllText(file).Replace("/api/authoring/v1/things", "/api/authoring/v1/tampered", StringComparison.Ordinal)
                .Replace("/api/authoring/v1/other-things", "/api/authoring/v1/tampered", StringComparison.Ordinal));
        }
        while (_requests.TryDequeue(out _))
        {
        }
        Assert.Equal(0, (await RunAsync("op", "things.get", "--env", "http://a.localhost:5999")).Exit);
        Assert.Contains(_requests, r => r.RequestUri!.AbsolutePath == "/api/authoring/v1/operations");
        Assert.DoesNotContain(_requests, r => r.RequestUri!.AbsolutePath.Contains("tampered", StringComparison.Ordinal));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Combine(_dir, "config")));
        }
    }

    [Fact]
    public async Task Concurrent_sign_ins_mint_one_agent_token_and_never_send_the_persons_token_as_the_agent()
    {
        var ct = TestContext.Current.CancellationToken;
        var baseUrl = new Uri("https://cms.example.com/");
        var context = Context(TextWriter.Null, TextWriter.Null);
        new CredentialStore(context).Save(baseUrl, agent: false, new StoredToken { Token = "aru_person_token", Agent = false });
        var minted = 0;
        _respond = async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/authoring/v1/tokens")
            {
                Interlocked.Increment(ref minted);
                await Task.Delay(50, token);
                return Json(new JsonObject { ["secret"] = "aru_agent_token", ["token"] = new JsonObject { ["id"] = Guid.NewGuid().ToString() } }, HttpStatusCode.Created);
            }
            return Json(Meta());
        };
        using var connection = Connection.Open(context, new CliOutput(context, OutputFormat.Json), baseUrl.ToString(), agent: true);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await connection.SignInAsync(ct);
            await connection.Client.SendAsync(HttpMethod.Get, "api/authoring/v1/meta", null, null, ct);
        }, ct)));
        Assert.Equal(1, minted);
        foreach (var request in _requests)
        {
            var bearer = request.Headers.Authorization?.Parameter;
            if (request.RequestUri!.AbsolutePath == "/api/authoring/v1/tokens")
            {
                Assert.Equal("aru_person_token", bearer);
                Assert.False(request.Headers.Contains("Aronia-Agent"));
            }
            else
            {
                Assert.Equal("aru_agent_token", bearer);
            }
        }
    }

    [Fact]
    public async Task Concurrent_credential_updates_lose_no_write()
    {
        // Separate stores, as separate CLI processes would have, each changing the file at the same time.
        await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() =>
        {
            var store = new CredentialStore(Context(TextWriter.Null, TextWriter.Null));
            store.Save(new Uri($"https://cms{i}.example.com/"), agent: false, new StoredToken { Token = $"aru_{i}" });
            store.SetTarget($"/work/site{i}/aronia.json", new Uri("https://cms.example.com/"), $"changeset-{i}");
        }, TestContext.Current.CancellationToken)));
        var file = new CredentialStore(Context(TextWriter.Null, TextWriter.Null)).Read();
        Assert.Equal(16, file.Hosts.Count);
        Assert.Equal(16, file.Targets.Count);
    }

    [Fact]
    public async Task A_refresh_waits_for_the_credentials_lock_and_uses_the_tokens_another_process_refreshed()
    {
        var ct = TestContext.Current.CancellationToken;
        var baseUrl = new Uri("https://cms.example.com/");
        var context = Context(TextWriter.Null, TextWriter.Null);
        var store = new CredentialStore(context);
        StoredToken SignIn(string access, string refresh, DateTimeOffset expires) => new()
        {
            Token = access, RefreshToken = refresh, ExpiresAt = expires, Client = "aronia-cli", Issuer = "https://cms.example.com",
            ClientId = "https://cms.example.com/oauth/clients/aronia-cli", Resource = "https://cms.example.com/api/authoring/v1",
            TokenEndpoint = "https://cms.example.com/oauth/token", RevocationEndpoint = "https://cms.example.com/oauth/revoke",
        };
        store.Save(baseUrl, agent: false, SignIn("aro_old", "aror_old", DateTimeOffset.UtcNow.AddMinutes(-1)));
        // A refresh with the old (rotated) refresh token would be reuse: the host would revoke the connection.
        _respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath == "/oauth/token"
            ? Json(new JsonObject { ["error"] = "invalid_grant", ["error_description"] = "The refresh token was used already; the connection is revoked." }, HttpStatusCode.BadRequest)
            : Json(Meta()));

        using var connection = Connection.Open(context, new CliOutput(context, OutputFormat.Json), baseUrl.ToString(), agent: false);
        Task signIn;
        using (var other = store.Lock(ct))
        {
            // Another process is refreshing: this one waits for it...
            signIn = Task.Run(() => connection.SignInAsync(ct), ct);
            await Task.Delay(300, ct);
            Assert.False(signIn.IsCompleted);
            // ...which saves its new tokens before letting go.
            other.Save(baseUrl, agent: false, SignIn("aro_new", "aror_new", DateTimeOffset.UtcNow.AddHours(1)));
        }
        await signIn;
        Assert.Equal("aro_new", connection.Client.Token);
        Assert.DoesNotContain(_requests, r => r.RequestUri!.AbsolutePath == "/oauth/token");
    }

    [Fact]
    public async Task Waiting_for_the_credentials_lock_asynchronously_blocks_no_thread()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new CredentialStore(Context(TextWriter.Null, TextWriter.Null));
        Task<CredentialStore.CredentialLock> waiting;
        using (store.Lock(ct))
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            waiting = store.LockAsync(ct);
            // It returned at once, still waiting: the poll is a Task.Delay, not a Thread.Sleep on the caller's thread.
            Assert.True(clock.Elapsed < TimeSpan.FromMilliseconds(500), $"LockAsync held its caller for {clock.Elapsed}.");
            await Task.Delay(200, ct);
            Assert.False(waiting.IsCompleted);
        }
        using var held = await waiting;
        held.Save(new Uri("https://cms.example.com/"), agent: false, new StoredToken { Token = "aru_after_the_wait" });
        Assert.Equal("aru_after_the_wait", store.Get(new Uri("https://cms.example.com/"), agent: false)?.Token);
    }

    [Fact]
    public async Task The_mcp_server_answers_malformed_messages_with_json_rpc_errors()
    {
        var ct = TestContext.Current.CancellationToken;
        var lines = new[]
        {
            "not json",
            "[1, 2]",
            """{"jsonrpc":"2.0","id":1,"method":5}""",
            """{"jsonrpc":"2.0","id":2}""",
            """{"jsonrpc":"2.0","id":3,"method":"nope"}""",
            """{"jsonrpc":"2.0","id":4,"method":"ping","params":[1]}""",
            """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":7}}""",
            """{"jsonrpc":"2.0","id":99,"result":{}}""",
            """{"jsonrpc":"2.0","method":"nope/notification"}""",
            """{"jsonrpc":"2.0","id":6,"method":"ping"}""",
        };
        var (exit, responses) = await RunMcpAsync(string.Join('\n', lines) + "\n", ct);
        Assert.Equal(0, exit);
        int Code(JsonNode? id) => (int)responses.Single(r => r["id"]?.ToJsonString() == id?.ToJsonString())["error"]!["code"]!;
        Assert.Equal(-32700, (int)responses[0]["error"]!["code"]!);
        Assert.Equal(-32600, (int)responses[1]["error"]!["code"]!);
        Assert.Equal(-32600, Code(1));
        Assert.Equal(-32600, Code(2));
        Assert.Equal(-32601, Code(3));
        Assert.Equal(-32602, Code(4));
        Assert.Equal(-32602, Code(5));
        Assert.NotNull(responses.Single(r => (int?)r["id"] == 6)["result"]);
        Assert.DoesNotContain(responses, r => (int?)r["id"] == 99);
        Assert.Equal(8, responses.Count);
    }

    [Fact]
    public async Task The_mcp_server_cancels_a_request_and_sends_no_response_for_it()
    {
        var ct = TestContext.Current.CancellationToken;
        _env["ARONIA_TOKEN"] = "aru_secret_token_value";
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _respond = async (_, token) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
            throw new InvalidOperationException("unreachable");
        };
        var input = Channel.CreateUnbounded<string?>();
        using var output = new StringWriter();
        var context = Context(TextWriter.Null, TextWriter.Null);
        using var connection = Connection.Open(context, new CliOutput(context, OutputFormat.Json), "http://localhost:5999", agent: true);
        var server = new McpServer(connection, new ChannelReader(input.Reader), TextWriter.Synchronized(output), context, () => new System.CommandLine.RootCommand());
        var run = server.RunAsync(ct);
        await input.Writer.WriteAsync("""{"jsonrpc":"2.0","id":"slow","method":"tools/list"}""", ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await input.Writer.WriteAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":"slow","reason":"user"}}""", ct);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await input.Writer.WriteAsync("""{"jsonrpc":"2.0","id":7,"method":"ping"}""", ct);
        input.Writer.Complete();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(10), ct));
        var responses = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
        Assert.Single(responses);
        Assert.Equal(7, (int?)responses[0]["id"]);
    }

    private async Task<(int Exit, List<JsonObject> Responses)> RunMcpAsync(string input, CancellationToken ct)
    {
        using var output = new StringWriter();
        var context = Context(TextWriter.Null, TextWriter.Null);
        using var connection = Connection.Open(context, new CliOutput(context, OutputFormat.Json), "http://localhost:5999", agent: true);
        var server = new McpServer(connection, new StringReader(input), TextWriter.Synchronized(output), context, () => new System.CommandLine.RootCommand());
        var exit = await server.RunAsync(ct).WaitAsync(TimeSpan.FromSeconds(20), ct);
        return (exit, [.. output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject())]);
    }

    /// <summary>Standard input fed line by line; completing the channel closes it.</summary>
    private sealed class ChannelReader(System.Threading.Channels.ChannelReader<string?> lines) : TextReader
    {
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await lines.ReadAsync(cancellationToken);
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }
    }
}
