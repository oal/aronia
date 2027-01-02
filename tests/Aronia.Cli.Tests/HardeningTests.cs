using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Aronia.Cli.Host;
using Aronia.Cli.Mcp;
using Aronia.Cli.Output;
using Aronia.Cli.Plans;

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

    public HardeningTests()
    {
        _env["ARONIA_CONFIG_DIR"] = Path.Combine(_dir, "config");
        _env["ARONIA_DEV_LOCK_DIR"] = Path.Combine(_dir, "dev-locks");
    }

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

    [Fact]
    public async Task Published_files_are_downloaded_over_one_client()
    {
        _respond = (request, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(request.RequestUri!.AbsolutePath) });
        var handlers = 0;
        var context = Context(TextWriter.Null, TextWriter.Null, handlerMade: () => handlers++);
        using var connection = Connection.Open(context, new CliOutput(context, OutputFormat.Json), "http://cms.example.com");
        var before = handlers;
        foreach (var name in (string[])["a.bin", "b.bin", "c.bin"])
        {
            var path = Path.Combine(_dir, "files", name);
            Assert.True(await PlanExport.DownloadAsync(connection, "x", name, new string('0', 64), path, TestContext.Current.CancellationToken));
            Assert.Equal("/api/query/v1/assets/x/" + name, File.ReadAllText(path));
        }
        Assert.Equal(1, handlers - before);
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

    private CliContext Context(TextWriter output, TextWriter error, TextReader? input = null, TimeSpan? idle = null, Action? handlerMade = null) => new()
    {
        Out = output,
        Error = error,
        In = input ?? TextReader.Null,
        IsTerminal = false,
        WorkingDirectory = _dir,
        GetEnvironmentVariable = name => _env.GetValueOrDefault(name),
        CreateHttpHandler = () =>
        {
            handlerMade?.Invoke();
            return new Handler(this);
        },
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
        ["permissions"] = new JsonArray(), ["scopes"] = new JsonArray(), ["features"] = new JsonArray(),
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

    private static JsonObject SchemaCatalog() => new()
    {
        ["items"] = new JsonArray(
            new JsonObject
            {
                ["name"] = "schema.get", ["effect"] = "read", ["scope"] = "content:read", ["summary"] = "Gets the schema.",
                ["http"] = new JsonObject { ["method"] = "GET", ["path"] = "/api/authoring/v1/schema", ["successStatus"] = 200 },
                ["input"] = new JsonObject { ["type"] = "object" },
            },
            new JsonObject
            {
                ["name"] = "schema.plan", ["effect"] = "read", ["scope"] = "content:read", ["summary"] = "Plans the schema.",
                ["http"] = new JsonObject { ["method"] = "GET", ["path"] = "/api/authoring/v1/schema/plan", ["successStatus"] = 200 },
                ["input"] = new JsonObject { ["type"] = "object" },
            }),
    };

    private static JsonObject SchemaResult(string warning) => new()
    {
        ["hash"] = "sha256:abc",
        ["applied"] = true,
        ["appliedHash"] = "sha256:abc",
        ["viewport"] = null,
        ["manifest"] = new JsonObject { ["types"] = new JsonArray() },
        ["upToDate"] = true,
        ["plan"] = new JsonObject { ["steps"] = new JsonArray() },
        ["warnings"] = new JsonArray(new JsonObject { ["code"] = "testWarning", ["message"] = warning }),
    };

    private async Task<(int Exit, JsonObject Out)> RunAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await AroniaCli.RunAsync(args, Context(output, error), TestContext.Current.CancellationToken);
        return (exit, (JsonObject)JsonNode.Parse(output.ToString())!);
    }

    [Theory]
    [InlineData("a\u001b]52;c;eA==\u0007b", @"a\u001b]52;c;eA==\u0007b")]
    [InlineData("a\u009b2Jb\u0008", @"a\u009b2Jb\u0008")]
    [InlineData("first\rsecond", @"first\u000dsecond")]
    [InlineData("a\u202eb\u2066c", @"a\u202eb\u2066c")]
    [InlineData("tab\there\r\nand a line\n", "tab\there\r\nand a line\n")]
    [InlineData("blåbær 👩\u200d🚀 \u200fשלום", "blåbær 👩\u200d🚀 \u200fשלום")]
    public void Text_for_a_terminal_writes_out_what_a_terminal_would_act_on(string text, string shown) =>
        Assert.Equal(shown, TerminalText.Safe(text));

    [Fact]
    public void Results_warnings_problems_and_notes_are_written_safely_as_text_and_whole_as_json()
    {
        const string title = "\u001b[2JTitle";
        using var output = new StringWriter();
        using var error = new StringWriter();
        var context = Context(output, error);
        var text = new CliOutput(context, OutputFormat.Text) { Environment = new EnvironmentInfo(title, "production") };
        text.Warnings.Add(title);
        text.Warnings.Add(new JsonObject { ["message"] = title });
        text.Result(new JsonObject { ["title"] = title }, title);
        text.Problem(new CliProblem("usage", "badInput", title, Hint: title, Fix: CliProblem.Command(title)));
        text.Note(title);
        CliOutput.Log(context).Result(null, title);
        Assert.DoesNotContain('\u001b', output.ToString() + error);
        Assert.Contains(@"\u001b[2JTitle", output.ToString(), StringComparison.Ordinal);

        using var piped = new StringWriter();
        new CliOutput(Context(piped, error), OutputFormat.Json).Result(new JsonObject { ["title"] = title }, title);
        Assert.DoesNotContain('\u001b', piped.ToString());
        Assert.Equal(title, (string?)JsonNode.Parse(piped.ToString())!["data"]!["title"]);
    }

    [Theory]
    [InlineData("http://cms.example.com", true)]
    [InlineData("https://cms.example.com", false)]
    [InlineData("http://localhost:5180", false)]
    [InlineData("http://127.0.0.1:5180", false)]
    [InlineData("http://docs.localhost:5180", false)]
    public void Plain_http_to_another_machine_is_warned_about_once(string url, bool warned)
    {
        var context = Context(TextWriter.Null, TextWriter.Null);
        var output = new CliOutput(context, OutputFormat.Json);
        using var first = Connection.Open(context, output, url);
        using var second = Connection.Open(context, output, url);
        Assert.Equal(warned ? 1 : 0, output.Warnings.Count(w => ((string?)w)!.Contains("plain HTTP", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("hero.jpg", "hero.jpg")]
    [InlineData("../../hero.jpg", "..-..-hero.jpg")]
    [InlineData(@"a\b:c.jpg", "a-b-c.jpg")]
    [InlineData("", "file")]
    public void An_exported_files_name_is_one_part_of_a_path(string name, string local) =>
        Assert.Equal(local, Aronia.Cli.Plans.PlanExport.LocalName(name));

    [Fact]
    public void A_plans_files_stay_inside_their_folder_through_any_number_of_links()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Making symbolic links needs a privilege on Windows.");
        var outside = Directory.CreateDirectory(Path.Combine(_dir, "outside")).FullName;
        var plan = Directory.CreateDirectory(Path.Combine(_dir, "plan")).FullName;
        var texts = Directory.CreateDirectory(Path.Combine(plan, "texts")).FullName;
        File.WriteAllText(Path.Combine(outside, "a.md"), "outside");
        File.WriteAllText(Path.Combine(texts, "b.md"), "inside");
        Directory.CreateSymbolicLink(Path.Combine(plan, "inner"), outside);
        Directory.CreateSymbolicLink(Path.Combine(plan, "near"), "texts");
        // Through a link to a folder outside: a file, a relative target, a chain, and "..", which counts from where the link leads.
        File.CreateSymbolicLink(Path.Combine(plan, "one.md"), "inner/a.md");
        File.CreateSymbolicLink(Path.Combine(plan, "two.md"), "one.md");
        File.CreateSymbolicLink(Path.Combine(plan, "up.md"), "inner/../outside/a.md");
        File.CreateSymbolicLink(Path.Combine(plan, "kept.md"), "near/../near/b.md");
        File.CreateSymbolicLink(Path.Combine(plan, "loop.md"), "loop.md");
        foreach (var name in new[] { "inner/a.md", "one.md", "two.md", "up.md" })
        {
            Assert.Equal("badInput", Assert.Throws<CliProblemException>(() => PlanFile.ReadReference("@" + name, plan, "plan.yaml")).Problem.Reason);
            foreach (var key in new[] { "$asset", "$blob" })
            {
                File.WriteAllText(Path.Combine(_dir, "elsewhere.json"), new JsonObject { ["steps"] = new JsonObject { [key] = "@" + name } }.ToJsonString());
                File.Copy(Path.Combine(_dir, "elsewhere.json"), Path.Combine(plan, "plan.json"), overwrite: true);
                var context = Context(TextWriter.Null, TextWriter.Null);
                Assert.Equal("badInput", Assert.Throws<CliProblemException>(() => PlanFile.Read(context, Path.Combine(plan, "plan.json"))).Problem.Reason);
                Assert.Equal("badInput", Assert.Throws<CliProblemException>(() => PlanFile.Read(context, Path.Combine(_dir, "elsewhere.json"), plan)).Problem.Reason);
            }
        }
        Assert.Equal("inside", PlanFile.ReadReference("@kept.md", plan, "plan.yaml"));
        Assert.Equal("inside", PlanFile.ReadReference("@near/b.md", plan, "plan.yaml"));
        File.CreateSymbolicLink(Path.Combine(plan, "gone.md"), "texts/gone.md");
        foreach (var nowhere in new[] { "@loop.md", "@gone.md" })
        {
            Assert.Equal("fileNotFound", Assert.Throws<CliProblemException>(() => PlanFile.ReadReference(nowhere, plan, "plan.yaml")).Problem.Reason);
        }
        Assert.Throws<IOException>(() => RealPath.Of(Path.Combine(plan, "loop.md")));
        // The folder itself may be reached through a link.
        Directory.CreateSymbolicLink(Path.Combine(_dir, "linked-plan"), plan);
        Assert.Equal("inside", PlanFile.ReadReference("@kept.md", Path.Combine(_dir, "linked-plan"), "plan.yaml"));
    }

    [Fact]
    public async Task Aronia_dev_with_a_missing_container_cli_is_a_typed_usage_problem()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "Example.Cms"));
        var port = FreePort();
        File.WriteAllText(Path.Combine(_dir, "aronia.json"),
            $$"""{ "environments": { "local": { "url": "http://localhost:{{port}}" } }, "dev": { "host": "Example.Cms" } }""");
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

    [Theory]
    [InlineData("/admin/changesets/1", "https://cms.example.com/base/admin/changesets/1", "https://cms.example.com/admin/changesets/1")]
    [InlineData("admin/changesets/1", "https://cms.example.com/base/admin/changesets/1", "https://cms.example.com/base/admin/changesets/1")]
    [InlineData("https://www.example.org/preview?token=1", null, "https://www.example.org/preview?token=1")]
    [InlineData("http://cms.example.com/base/admin", null, "http://cms.example.com/base/admin")]
    [InlineData("https://cms.example.com@www.example.org/base/", null, "https://cms.example.com@www.example.org/base/")]
    [InlineData("/../elsewhere", null, "https://cms.example.com/elsewhere")]
    [InlineData("file:///srv/page.html", null, null)]
    [InlineData("tel:12345", null, null)]
    [InlineData("javascript:alert(1)", null, null)]
    [InlineData("http://", null, null)]
    [InlineData(null, null, null)]
    public void A_page_is_on_the_host_and_a_link_is_a_web_address(string? answer, string? page, string? link)
    {
        var host = new Uri("https://cms.example.com/base/");
        Assert.Equal(page, HostAddresses.Page(host, answer));
        Assert.Equal(link, HostAddresses.Link(host, answer));
    }

    [Theory]
    [InlineData("file:///nonexistent/aronia-test")]
    [InlineData("aronia-test:nothing")]
    [InlineData("/nonexistent/aronia-test")]
    [InlineData("nonexistent-aronia-test")]
    public void The_browser_is_opened_with_web_addresses_only(string address) => Assert.False(BrowserSignIn.OpenInBrowser(address));

    [Theory]
    [InlineData("/admin/changesets/1", "http://localhost:5999/admin/changesets/1", false)]
    [InlineData("/admin/changesets/1", "http://localhost:5999/admin/changesets/1", true)]
    [InlineData("https://www.example.org/approve", null, false)]
    [InlineData("https://www.example.org/approve", null, true)]
    [InlineData("file:///srv/approve.html", null, false)]
    [InlineData("file:///srv/approve.html", null, true)]
    public async Task The_mcp_server_asks_the_host_to_open_an_approval_page_on_the_cms_only(string path, string? opened, bool refused)
    {
        var ct = TestContext.Current.CancellationToken;
        _env["ARONIA_TOKEN"] = "aru_secret_token_value";
        var catalog = Catalog("/api/authoring/v1/reviews");
        var operation = catalog["items"]![0]!;
        operation["effect"] = "write";
        operation["http"]!["method"] = "POST";
        operation["mcpTool"] = new JsonObject { ["name"] = "request_review", ["description"] = "Ask for a review." };
        _respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/authoring/v1/meta" => Json(Meta()),
            "/api/authoring/v1/operations" => Json(catalog),
            _ when refused => Json(new JsonObject { ["code"] = "refused", ["reason"] = "approvalRequired", ["detail"] = "It needs an approval.", ["approvalPath"] = path }, HttpStatusCode.Forbidden),
            _ => Json(new JsonObject { ["id"] = "1", ["title"] = "Autumn", ["review"] = new JsonObject { ["approvalPath"] = path } }),
        });
        var input = Channel.CreateUnbounded<string?>();
        using var output = new StringWriter();
        var written = TextWriter.Synchronized(output);
        var context = Context(TextWriter.Null, TextWriter.Null);
        using var connection = Connection.Open(context, new CliOutput(context, OutputFormat.Json), "http://localhost:5999", agent: true);
        var run = new McpServer(connection, new ChannelReader(input.Reader), written, context, () => new System.CommandLine.RootCommand()).RunAsync(ct);
        string Written()
        {
            lock (written)
            {
                return output.ToString();
            }
        }
        async Task SendAsync(string message, string until)
        {
            await input.Writer.WriteAsync(message, ct);
            for (var i = 0; !Written().Contains(until, StringComparison.Ordinal); i++)
            {
                Assert.True(i < 500, $"no {until} in: {Written()}");
                await Task.Delay(20, ct);
            }
        }
        await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{"elicitation":{"url":{}}}}}""", "\"id\":1");
        await SendAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"request_review","arguments":{}}}""", opened is null ? "\"id\":2" : "elicitation/create");
        input.Writer.Complete();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(10), ct));
        var responses = Written().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
        var asked = responses.Where(r => (string?)r["method"] == "elicitation/create").Select(r => (string?)r["params"]!["url"]).ToList();
        if (opened is not null)
        {
            Assert.Equal([opened], asked);
            return;
        }
        Assert.Empty(asked);
        var result = JsonNode.Parse((string)responses.Single(r => r["id"]?.GetValueKind() == System.Text.Json.JsonValueKind.Number && (int)r["id"]! == 2)["result"]!["content"]![0]!["text"]!)!;
        Assert.Null((refused ? result["error"]! : result)["approvalUrl"]);
        Assert.Null((refused ? result["error"]! : result)["approval"]);
    }

    [Fact]
    public async Task A_question_asked_after_stdin_ends_is_refused_and_the_server_exits()
    {
        var ct = TestContext.Current.CancellationToken;
        _env["ARONIA_TOKEN"] = "aru_secret_token_value";
        var catalog = Catalog("/api/authoring/v1/reviews");
        var operation = catalog["items"]![0]!;
        operation["effect"] = "write";
        operation["http"]!["method"] = "POST";
        operation["mcpTool"] = new JsonObject { ["name"] = "request_review", ["description"] = "Ask for a review." };
        var answering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _respond = async (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/meta", StringComparison.Ordinal)) return Json(Meta());
            if (path.EndsWith("/operations", StringComparison.Ordinal)) return Json(catalog);
            answering.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return Json(new JsonObject { ["id"] = "1", ["title"] = "Autumn", ["review"] = new JsonObject { ["approvalPath"] = "/admin/changesets/1" } });
        };
        var input = Channel.CreateUnbounded<string?>();
        using var output = new StringWriter();
        var written = TextWriter.Synchronized(output);
        var context = Context(TextWriter.Null, TextWriter.Null);
        using var connection = Connection.Open(context, new CliOutput(context, OutputFormat.Json), "http://localhost:5999", agent: true);
        var server = new McpServer(connection, new ChannelReader(input.Reader), written, context, () => new System.CommandLine.RootCommand());
        var run = server.RunAsync(ct);
        string Written()
        {
            lock (written)
            {
                return output.ToString();
            }
        }
        async Task SendAsync(string message, string until)
        {
            await input.Writer.WriteAsync(message, ct);
            for (var i = 0; !Written().Contains(until, StringComparison.Ordinal); i++)
            {
                Assert.True(i < 500, $"no {until} in: {Written()}");
                await Task.Delay(20, ct);
            }
        }
        await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{"elicitation":{"url":{}}}}}""", "\"id\":1");
        await input.Writer.WriteAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"request_review","arguments":{}}}""", ct);
        await answering.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        input.Writer.Complete();
        // The order that used to hang: the server has seen stdin end before the call gets to its question.
        for (var i = 0; !server.InputEnded; i++)
        {
            Assert.True(i < 500, "the server never saw standard input end.");
            await Task.Delay(20, ct);
        }
        release.TrySetResult();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(10), ct));
        var responses = Written().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
        Assert.DoesNotContain(responses, r => (string?)r["method"] == "elicitation/create");
        var result = JsonNode.Parse((string)responses.Single(r => (int?)r["id"] == 2)!["result"]!["content"]![0]!["text"]!)!;
        Assert.Equal("http://localhost:5999/admin/changesets/1", (string?)result["approvalUrl"]);
        Assert.False((bool?)result["approval"]!["elicited"]);
    }

    [Fact]
    public async Task Many_mcp_tool_calls_at_once_each_keep_only_their_own_result()
    {
        var ct = TestContext.Current.CancellationToken;
        _env["ARONIA_TOKEN"] = "aru_secret_token_value";
        var catalog = SchemaCatalog();
        _respond = async (request, token) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path is "/api/authoring/v1/schema" or "/api/authoring/v1/schema/plan")
            {
                await Task.Delay(5, token).ConfigureAwait(false);
                return Json(SchemaResult("warning from schema"));
            }
            return path switch
            {
                "/api/authoring/v1/meta" => Json(Meta()),
                "/api/authoring/v1/operations" => Json(catalog),
                _ => Json(new JsonObject { ["code"] = "not_found", ["reason"] = "missing", ["detail"] = "Not here." }, HttpStatusCode.NotFound),
            };
        };
        var lines = new List<string>
        {
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{}}}""",
        };
        for (var i = 0; i < 40; i++)
        {
            lines.Add("""{"jsonrpc":"2.0","id":""" + (100 + i) + ""","method":"tools/call","params":{"name":"schema_status","arguments":{}}}""");
        }
        var (exit, responses) = await RunMcpAsync(string.Join('\n', lines) + "\n", ct);
        Assert.Equal(0, exit);
        var calls = responses.Where(r => (int?)r["id"] >= 100).ToList();
        Assert.Equal(40, calls.Count);
        foreach (var call in calls)
        {
            Assert.True(call["result"] is JsonObject, call.ToJsonString());
            var result = (JsonObject)call["result"]!;
            Assert.False((bool?)result["isError"] == true, result.ToJsonString());
            var text = (string)result["content"]![0]!["text"]!;
            var structured = JsonNode.Parse(text)!.AsObject();
            Assert.False(structured.ContainsKey("warnings"), text);
            Assert.Equal("sha256:abc", (string?)structured["hash"]);
        }
    }

    [Fact]
    public async Task A_repeated_initialize_does_not_pick_up_a_tool_calls_warnings()
    {
        var ct = TestContext.Current.CancellationToken;
        _env["ARONIA_TOKEN"] = "aru_secret_token_value";
        var catalog = SchemaCatalog();
        _respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/authoring/v1/meta" => Json(Meta()),
            "/api/authoring/v1/operations" => Json(catalog),
            "/api/authoring/v1/schema" => Json(SchemaResult("warning from schema")),
            "/api/authoring/v1/schema/plan" => Json(SchemaResult("warning from plan")),
            _ => Json(new JsonObject { ["code"] = "not_found", ["reason"] = "missing", ["detail"] = "Not here." }, HttpStatusCode.NotFound),
        });
        var input = Channel.CreateUnbounded<string?>();
        using var output = new StringWriter();
        var written = TextWriter.Synchronized(output);
        var context = Context(TextWriter.Null, TextWriter.Null);
        using var connection = Connection.Open(context, new CliOutput(context, OutputFormat.Json), "http://localhost:5999", agent: true);
        var run = new McpServer(connection, new ChannelReader(input.Reader), written, context, () => new System.CommandLine.RootCommand()).RunAsync(ct);
        string Written()
        {
            lock (written)
            {
                return output.ToString();
            }
        }
        async Task SendAsync(string message, string until)
        {
            await input.Writer.WriteAsync(message, ct);
            for (var i = 0; !Written().Contains(until, StringComparison.Ordinal); i++)
            {
                Assert.True(i < 500, $"no {until} in: {Written()}");
                await Task.Delay(20, ct);
            }
        }
        const string initialize = """{"jsonrpc":"2.0","id":%%,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{}}}""";
        await SendAsync(initialize.Replace("%%", "1", StringComparison.Ordinal), "\"id\":1");
        await SendAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"schema_status","arguments":{}}}""", "\"id\":2");
        await SendAsync(initialize.Replace("%%", "3", StringComparison.Ordinal), "\"id\":3");
        input.Writer.Complete();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(10), ct));
        var responses = Written().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
        string Instructions(int id) => responses.Single(r => (int?)r["id"] == id)!["result"]!["instructions"]!.GetValue<string>();
        var first = Instructions(1);
        var second = Instructions(3);
        Assert.Equal(first, second);
        Assert.DoesNotContain("warning from schema", second, StringComparison.Ordinal);
        Assert.DoesNotContain("warning from plan", second, StringComparison.Ordinal);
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
    public async Task Host_client_reads_answers_deeper_than_the_default_json_reader()
    {
        var ct = TestContext.Current.CancellationToken;
        JsonNode deep = "leaf";
        for (var i = 0; i < 80; i++)
        {
            deep = new JsonObject { ["a"] = deep };
        }
        var answer = new JsonObject { ["payload"] = deep };
        _respond = (_, _) => Task.FromResult(Json(answer));
        var context = Context(TextWriter.Null, TextWriter.Null);
        using var client = new HostClient(context, new Uri("https://cms.example.com"), token: null, client: "test", agent: false);
        var reply = await client.SendAsync(HttpMethod.Get, "api/authoring/v1/deep", null, null, ct);
        Assert.Equal(80, JsonDepth(reply.Json!["payload"]));
        var file = Path.Combine(_dir, "upload.json");
        await File.WriteAllTextAsync(file, deep.ToJsonString(), ct);
        var uploaded = await client.UploadAsync("api/authoring/v1/upload", file, ct);
        Assert.Equal(80, JsonDepth(uploaded.Json!["payload"]));
    }

    private static int JsonDepth(JsonNode? root)
    {
        var deepest = 0;
        var stack = new Stack<(JsonNode? Node, int Depth)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            var (node, depth) = stack.Pop();
            switch (node)
            {
                case JsonObject obj:
                    depth++;
                    foreach (var (_, child) in obj)
                    {
                        stack.Push((child, depth));
                    }
                    break;
                case JsonArray array:
                    depth++;
                    foreach (var child in array)
                    {
                        stack.Push((child, depth));
                    }
                    break;
            }
            deepest = Math.Max(deepest, depth);
        }
        return deepest;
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
    [Trait("Timing", "true")]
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

    /// <summary>
    /// A port below the ephemeral range other tests' outgoing sockets draw from, so something else doesn't take it before
    /// <c>aronia dev</c> checks it.
    /// </summary>
    private static int FreePort()
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var port = Random.Shared.Next(20_000, 30_000);
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
            }
        }
        throw new InvalidOperationException("No free port between 20000 and 29999 for a dev host.");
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
