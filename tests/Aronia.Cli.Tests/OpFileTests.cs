using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;
using Aronia.Cli.Output;

namespace Aronia.Cli.Tests;

/// <summary>
/// <c>aronia op</c> for an operation whose answer is a file: saved with <c>--output</c>, streamed to a redirected
/// standard output, refused on a terminal or with an explicit format, and its result and problem shapes.
/// </summary>
public sealed class OpFileTests : IDisposable
{
    private readonly CliHarness _cli = new();
    private readonly List<(string Method, string Path, string? Bearer, string Accept)> _requests = [];
    private Func<HttpRequestMessage, HttpResponseMessage> _operation = _ => new HttpResponseMessage(HttpStatusCode.OK);
    private JsonObject _catalog = Catalog(
        Operation("files.get", "read", file: true, "files/{id}"),
        Operation("files.save", "publish", file: true, "files/{id}", method: "POST"),
        Operation("entries.get", "read", file: false, "entries/{id}"));

    public OpFileTests()
    {
        _cli.EnvironmentVariables["ARONIA_TOKEN"] = "aru_test_token";
        _cli.EnvironmentVariables["ARONIA_CONFIG_DIR"] = Path.Combine(_cli.Directory, "config");
        _cli.EnvironmentVariables["ARONIA_AGENT"] = "0";
        _cli.Http = request =>
        {
            var path = request.RequestUri!.PathAndQuery;
            _requests.Add((request.Method.Method, path, request.Headers.Authorization?.Parameter, request.Headers.Accept.ToString()));
            return path switch
            {
                "/api/authoring/v1/meta" => Json(Meta()),
                "/api/authoring/v1/operations" => Json(_catalog),
                _ => _operation(request),
            };
        };
    }

    public void Dispose() => _cli.Dispose();

    private const string HostUrl = "http://localhost:5999";

    private static JsonObject Meta() => new()
    {
        ["version"] = CliOutput.Version, ["environment"] = "development", ["catalogHash"] = "sha256:file-tests", ["schemaHash"] = "s",
        ["actor"] = new JsonObject { ["kind"] = "user", ["id"] = "dev", ["name"] = "Dev" },
        ["permissions"] = new JsonArray(), ["scopes"] = new JsonArray(), ["features"] = new JsonArray(),
    };

    private static JsonObject Catalog(params JsonObject[] items) => new() { ["items"] = new JsonArray([.. items.Select(i => (JsonNode)i)]) };

    private static JsonObject Operation(string name, string effect, bool file, string path, string method = "GET") => new()
    {
        ["name"] = name, ["effect"] = effect, ["scope"] = "content:read", ["summary"] = "An operation.",
        ["dryRun"] = effect != "read",
        ["file"] = file,
        ["http"] = new JsonObject { ["method"] = method, ["path"] = path, ["successStatus"] = 200 },
        ["input"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["id"] = new JsonObject { ["type"] = "string" } } },
        ["examples"] = new JsonArray(new JsonObject { ["summary"] = "The file", ["input"] = new JsonObject { ["id"] = "hero" } }),
    };

    private static HttpResponseMessage Json(JsonNode body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage File(byte[] bytes, string mediaType, HttpStatusCode status = HttpStatusCode.OK, string? fallback = null) =>
        File(new ByteArrayContent(bytes), mediaType, status, fallback);

    private static HttpResponseMessage File(Stream stream, string mediaType, HttpStatusCode status = HttpStatusCode.OK, string? fallback = null) =>
        File(new StreamContent(stream), mediaType, status, fallback);

    private static HttpResponseMessage File(HttpContent content, string mediaType, HttpStatusCode status, string? fallback)
    {
        var response = new HttpResponseMessage(status) { Content = content };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
        if (fallback is not null)
        {
            response.Headers.Add("Aronia-Transform-Fallback", fallback);
        }
        return response;
    }

    private bool Called(string path) => _requests.Any(r => r.Path == path);

    [Fact]
    public async Task Bytes_that_arent_utf8_are_saved_unchanged_with_json_and_text_results()
    {
        byte[] bytes = [0xFF, 0x00, 0xFE, 0x80, 0x41, 0x0A];
        _operation = _ => File(bytes, "image/jpeg");

        var json = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, "--output", "hero.jpg", "--json");
        Assert.True(json.ExitCode == 0, json.Out + json.Error);
        Assert.Equal(bytes, System.IO.File.ReadAllBytes(Path.Combine(_cli.Directory, "hero.jpg")));
        Assert.Equal("hero.jpg", (string?)json.Json["data"]!["path"]);
        Assert.Equal(bytes.Length, (long?)json.Json["data"]!["size"]);
        Assert.Equal("image/jpeg", (string?)json.Json["data"]!["mediaType"]);
        Assert.True((bool)json.Json["ok"]!);
        Assert.Contains(_requests, r => r.Path == "/files/hero" && r.Accept == "*/*");

        var text = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, "--output", "hero2.jpg", "--text");
        Assert.True(text.ExitCode == 0, text.Out + text.Error);
        Assert.Equal("Saved hero2.jpg (6 bytes, image/jpeg).", text.Out.Trim());
        Assert.Equal(bytes, System.IO.File.ReadAllBytes(Path.Combine(_cli.Directory, "hero2.jpg")));
    }

    [Fact]
    public async Task Saving_overwrites_an_existing_file_creates_missing_folders_and_leaves_no_part_file()
    {
        byte[] bytes = [1, 2, 3, 4];
        _operation = _ => File(bytes, "image/jpeg");
        _cli.Write("existing.jpg", "old");

        (await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, "--output", "existing.jpg", "--json")).Ok();
        Assert.Equal(bytes, System.IO.File.ReadAllBytes(Path.Combine(_cli.Directory, "existing.jpg")));

        var result = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, "--output", "nested/deeper/hero.jpg", "--json");
        Assert.True(result.ExitCode == 0, result.Out + result.Error);
        Assert.Equal(bytes, System.IO.File.ReadAllBytes(Path.Combine(_cli.Directory, "nested", "deeper", "hero.jpg")));
        Assert.Empty(System.IO.Directory.GetFiles(_cli.Directory, "*.part", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Redirected_stdout_gets_exactly_the_bytes_and_no_envelope(bool dashOutput)
    {
        byte[] bytes = [0xFF, 0x00, 0xFE, 0x80, 0x41, 0x0A];
        _operation = _ => File(bytes, "application/octet-stream");

        var result = await _cli.RunAsync(dashOutput
            ? ["op", "files.get", "id=hero", "--env", HostUrl, "--output", "-"]
            : ["op", "files.get", "id=hero", "--env", HostUrl]);

        Assert.True(result.ExitCode == 0, result.Out + result.Error);
        Assert.Equal("", result.Out);
        Assert.Equal("", result.Error);
        Assert.Equal(bytes, result.Raw);
        Assert.Contains(_requests, r => r.Path == "/files/hero" && r.Accept == "*/*");
    }

    [Fact]
    public async Task A_terminal_without_output_is_refused_before_calling_the_operation()
    {
        _operation = _ => File([1, 2], "image/jpeg");

        var refused = await _cli.RunAsync(terminal: true, "op", "files.get", "id=hero", "--env", HostUrl);
        Assert.Equal(1, refused.ExitCode);
        Assert.Equal("", refused.Out);
        Assert.Contains("'files.get' answers with a file, which isn't written to a terminal. Save it with --output <path>.", refused.Error, StringComparison.Ordinal);
        Assert.Contains("Or redirect standard output to a file or another program.", refused.Error, StringComparison.Ordinal);
        Assert.Contains("(usage/outputRequired)", refused.Error, StringComparison.Ordinal);
        Assert.False(Called("/files/hero"));

        var dash = await _cli.RunAsync(terminal: true, "op", "files.get", "id=hero", "--env", HostUrl, "--output", "-");
        Assert.Equal(1, dash.ExitCode);
        Assert.Contains("--output <path>", dash.Error, StringComparison.Ordinal);
        Assert.False(Called("/files/hero"));
    }

    [Theory]
    [InlineData("--json")]
    [InlineData("--jsonl")]
    [InlineData("--text")]
    public async Task An_explicit_format_without_output_is_refused_before_calling_the_operation(string format)
    {
        _operation = _ => File([1, 2], "image/jpeg");

        var refused = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, format);
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("'files.get' answers with a file, so --json, --jsonl and --text need --output <path>.", refused.Out + refused.Error, StringComparison.Ordinal);
        Assert.False(Called("/files/hero"));
    }

    [Fact]
    public async Task A_json_file_is_saved_as_is()
    {
        const string text = "{ \"a\" : 1 }\n";
        var bytes = Encoding.UTF8.GetBytes(text);
        _operation = _ => File(bytes, "application/json");

        var result = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, "--output", "data.json", "--json");
        Assert.True(result.ExitCode == 0, result.Out + result.Error);
        Assert.Equal(bytes, System.IO.File.ReadAllBytes(Path.Combine(_cli.Directory, "data.json")));
        Assert.Equal("application/json", (string?)result.Json["data"]!["mediaType"]);
        Assert.Equal(bytes.Length, (long?)result.Json["data"]!["size"]);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "not_found", "blob", 2)]
    [InlineData(HttpStatusCode.Forbidden, "refused", "signatureRequired", 3)]
    public async Task Server_problems_keep_their_reason_and_exit_code_and_leave_the_file_unchanged(HttpStatusCode status, string code, string reason, int exit)
    {
        _operation = _ => Json(new JsonObject { ["code"] = code, ["reason"] = reason, ["detail"] = "It didn't work." }, status);
        _cli.Write("hero.jpg", "old");

        var result = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, "--output", "hero.jpg", "--json");

        Assert.Equal(exit, result.ExitCode);
        Assert.Equal(code, (string?)result.Json["error"]!["code"]);
        Assert.Equal(reason, (string?)result.Json["error"]!["reason"]);
        Assert.Equal("old", System.IO.File.ReadAllText(Path.Combine(_cli.Directory, "hero.jpg")));
        Assert.Empty(System.IO.Directory.GetFiles(_cli.Directory, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Problems_before_the_first_byte_still_print_the_envelope_on_stdout()
    {
        _operation = _ => Json(new JsonObject { ["code"] = "not_found", ["reason"] = "blob", ["detail"] = "No blob." }, HttpStatusCode.NotFound);

        var result = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("blob", (string?)result.Json["error"]!["reason"]);
        Assert.Empty(result.Raw);
    }

    [Fact]
    public async Task A_stall_keeps_the_old_file_and_writes_a_problem_to_stderr_only_for_raw_output()
    {
        _cli.DownloadIdleTimeout = TimeSpan.FromMilliseconds(200);
        _cli.Write("hero.jpg", "old");
        _operation = _ => File(new StallingStream([1, 2, 3]), "image/jpeg");

        var saved = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, "--output", "hero.jpg", "--json");
        Assert.Equal(4, saved.ExitCode);
        Assert.Equal(("unavailable", "unreachable"), ((string?)saved.Json["error"]!["code"], (string?)saved.Json["error"]!["reason"]));
        Assert.Equal("old", System.IO.File.ReadAllText(Path.Combine(_cli.Directory, "hero.jpg")));
        Assert.Empty(System.IO.Directory.GetFiles(_cli.Directory, "*.part", SearchOption.AllDirectories));

        var raw = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl);
        Assert.Equal(4, raw.ExitCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, raw.Raw);
        Assert.Equal("", raw.Out);
        Assert.Contains("(unavailable/unreachable)", raw.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("\"ok\":", raw.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cut_body_stream_is_unreachable_in_both_modes()
    {
        _cli.Write("hero.jpg", "old");
        _operation = _ => File(new CutStream([1, 2, 3]), "image/jpeg");

        var saved = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, "--output", "hero.jpg", "--json");
        Assert.Equal(4, saved.ExitCode);
        Assert.Equal(("unavailable", "unreachable"), ((string?)saved.Json["error"]!["code"], (string?)saved.Json["error"]!["reason"]));
        Assert.Equal("old", System.IO.File.ReadAllText(Path.Combine(_cli.Directory, "hero.jpg")));
        Assert.Empty(System.IO.Directory.GetFiles(_cli.Directory, "*.part", SearchOption.AllDirectories));

        var raw = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl);
        Assert.Equal(4, raw.ExitCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, raw.Raw);
        Assert.Equal("", raw.Out);
        Assert.Contains("(unavailable/unreachable)", raw.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_body_stream_failure_before_the_first_byte_follows_the_pre_byte_envelope_contract()
    {
        _operation = _ => File(new CutStream([]), "image/jpeg");

        var raw = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl);
        Assert.Equal(4, raw.ExitCode);
        Assert.Empty(raw.Raw);
        Assert.Equal(("unavailable", "unreachable"), ((string?)raw.Json["error"]!["code"], (string?)raw.Json["error"]!["reason"]));
        Assert.Equal("", raw.Error);

        _cli.Write("hero.jpg", "old");
        var saved = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, "--output", "hero.jpg", "--json");
        Assert.Equal(4, saved.ExitCode);
        Assert.Equal(("unavailable", "unreachable"), ((string?)saved.Json["error"]!["code"], (string?)saved.Json["error"]!["reason"]));
        Assert.Equal("old", System.IO.File.ReadAllText(Path.Combine(_cli.Directory, "hero.jpg")));
        Assert.Empty(System.IO.Directory.GetFiles(_cli.Directory, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Cancelling_a_save_exits_130_and_leaves_no_partial_target()
    {
        using var cancel = new CancellationTokenSource();
        _operation = _ => File(new CancellingStream(cancel), "image/jpeg");

        var result = await _cli.RunAsync(cancel.Token, "op", "files.get", "id=hero", "--env", HostUrl, "--output", "hero.jpg", "--json");

        Assert.Equal(130, result.ExitCode);
        Assert.Equal(("cancelled", "cancelled"), ((string?)result.Json["error"]!["code"], (string?)result.Json["error"]!["reason"]));
        Assert.False(_cli.Exists("hero.jpg"));
        Assert.Empty(System.IO.Directory.GetFiles(_cli.Directory, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_local_write_failure_is_an_internal_file_system_problem()
    {
        _operation = _ => File([1, 2, 3], "image/jpeg");
        _cli.Write("blocked", "not a folder");

        var result = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, "--output", "blocked/hero.jpg", "--json");

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(("internal", "fileSystem"), ((string?)result.Json["error"]!["code"], (string?)result.Json["error"]!["reason"]));
        Assert.Equal("not a folder", _cli.Read("blocked"));
        Assert.Empty(System.IO.Directory.GetFiles(_cli.Directory, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Invalid_token_on_a_file_request_signs_in_once_and_retries()
    {
        var bearers = new List<string?>();
        _cli.Http = request =>
        {
            var bearer = request.Headers.Authorization?.Parameter;
            bearers.Add(bearer);
            if (bearer == "aru_old")
            {
                return Json(new JsonObject { ["code"] = "unauthenticated", ["reason"] = "invalidToken", ["detail"] = "Old token." }, HttpStatusCode.Unauthorized);
            }
            return File([9, 8, 7], "image/jpeg");
        };
        var context = _cli.Context(new StringWriter(), new StringWriter());
        using var client = new HostClient(context, new Uri("http://cms.example.com/"), "aru_old", "aronia-cli", agent: false);
        client.SignInAgain = (failed, _) =>
        {
            Assert.Equal("aru_old", failed);
            client.Token = "aru_new";
            return Task.FromResult(true);
        };

        using var response = await client.OpenFileAsync(HttpMethod.Get, "files/hero", null, null, TestContext.Current.CancellationToken);

        Assert.Equal(new byte[] { 9, 8, 7 }, await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal(["aru_old", "aru_new"], bearers);
    }

    [Fact]
    public async Task Output_is_refused_on_json_operations_folders_and_system_paths()
    {
        _operation = _ => File([1, 2], "image/jpeg");
        System.IO.Directory.CreateDirectory(Path.Combine(_cli.Directory, "folder"));

        var jsonOperation = await _cli.RunAsync("op", "entries.get", "id=hero", "--env", HostUrl, "--output", "out.json", "--json");
        Assert.Equal(1, jsonOperation.ExitCode);
        Assert.Equal(("usage", "badInput"), ((string?)jsonOperation.Json["error"]!["code"], (string?)jsonOperation.Json["error"]!["reason"]));
        Assert.False(Called("/entries/hero"));

        var folder = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, "--output", "folder", "--json");
        Assert.Equal(1, folder.ExitCode);
        Assert.Equal(("usage", "badInput"), ((string?)folder.Json["error"]!["code"], (string?)folder.Json["error"]!["reason"]));
        Assert.False(Called("/files/hero"));

        if (!OperatingSystem.IsWindows())
        {
            var dev = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, "--output", "/dev/null", "--json");
            Assert.Equal(1, dev.ExitCode);
            Assert.Equal(("usage", "badInput"), ((string?)dev.Json["error"]!["code"], (string?)dev.Json["error"]!["reason"]));
            System.IO.File.CreateSymbolicLink(Path.Combine(_cli.Directory, "link-to-null"), "/dev/null");
            var link = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, "--output", "link-to-null", "--json");
            Assert.Equal(1, link.ExitCode);
            Assert.Equal(("usage", "badInput"), ((string?)link.Json["error"]!["code"], (string?)link.Json["error"]!["reason"]));
            var proc = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, "--output", "/proc/version", "--json");
            Assert.Equal(1, proc.ExitCode);
            Assert.Equal(("usage", "badInput"), ((string?)proc.Json["error"]!["code"], (string?)proc.Json["error"]!["reason"]));
            Assert.False(Called("/files/hero"));
        }
    }

    [Fact]
    public async Task A_file_writes_dry_run_is_json_and_saves_nothing_and_a_confirm_saves_the_file()
    {
        byte[] bytes = [5, 4, 3, 2, 1];
        _operation = request =>
        {
            if (request.Headers.TryGetValues("Aronia-Dry-Run", out var dry) && dry.Contains("true"))
            {
                var response = Json(new JsonObject { ["dryRun"] = true });
                response.Headers.Add("Aronia-Confirm-Token", "token-1");
                return response;
            }
            Assert.True(request.Headers.TryGetValues("Aronia-Confirm-Token", out var confirm) && confirm.Contains("token-1"));
            return File(bytes, "image/jpeg");
        };

        var dryRun = await _cli.RunAsync("op", "files.save", "id=hero", "--env", HostUrl, "--dry-run", "--json");
        Assert.True(dryRun.ExitCode == 0, dryRun.Out + dryRun.Error);
        Assert.True((bool)dryRun.Json["data"]!["dryRun"]!);
        Assert.False(_cli.Exists("hero.jpg"));

        var withOutput = await _cli.RunAsync("op", "files.save", "id=hero", "--env", HostUrl, "--dry-run", "--output", "hero.jpg", "--json");
        Assert.Equal(1, withOutput.ExitCode);
        Assert.Equal("badInput", (string?)withOutput.Json["error"]!["reason"]);
        Assert.False(_cli.Exists("hero.jpg"));

        var saved = await _cli.RunAsync("op", "files.save", "id=hero", "--env", HostUrl, "--confirm", "token-1", "--output", "hero.jpg", "--json");
        Assert.True(saved.ExitCode == 0, saved.Out + saved.Error);
        Assert.Equal(bytes, System.IO.File.ReadAllBytes(Path.Combine(_cli.Directory, "hero.jpg")));
        Assert.Equal("hero.jpg", (string?)saved.Json["data"]!["path"]);
        Assert.Equal(bytes.Length, (long?)saved.Json["data"]!["size"]);
    }

    [Fact]
    public async Task A_read_file_operation_with_dry_run_behaves_as_a_normal_read()
    {
        byte[] bytes = [7, 8, 9];
        _operation = request =>
        {
            Assert.False(request.Headers.TryGetValues("Aronia-Dry-Run", out var dry) && dry.Contains("true"));
            return File(bytes, "image/jpeg");
        };

        var raw = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, "--dry-run");
        Assert.True(raw.ExitCode == 0, raw.Out + raw.Error);
        Assert.Equal(bytes, raw.Raw);
        Assert.Equal("", raw.Out);
        Assert.False(_cli.Exists("hero.jpg"));

        var saved = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, "--dry-run", "--output", "hero.jpg", "--json");
        Assert.True(saved.ExitCode == 0, saved.Out + saved.Error);
        Assert.Equal(bytes, System.IO.File.ReadAllBytes(Path.Combine(_cli.Directory, "hero.jpg")));
        Assert.Equal(bytes.Length, (long?)saved.Json["data"]!["size"]);
    }

    [Fact]
    public async Task OperationCaller_without_a_file_handler_gives_notSupported_and_sends_nothing()
    {
        var context = _cli.Context(new StringWriter(), new StringWriter());
        using var connection = Connection.Open(context, new CliOutput(context, OutputFormat.Json), HostUrl);
        var operation = new CatalogOperation
        {
            Name = "files.get",
            Effect = "read",
            File = true,
            Http = new CatalogHttp("GET", "files/{id}", 200),
        };

        var problem = (await Assert.ThrowsAsync<CliProblemException>(() =>
            OperationCaller.CallAsync(connection, operation, new JsonObject { ["id"] = "hero" }, new CallOptions(), TestContext.Current.CancellationToken))).Problem;

        Assert.Equal(("usage", "notSupported"), (problem.Code, problem.Reason));
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task A_transform_fallback_is_a_warning_in_meta_and_on_stderr_for_raw_output()
    {
        byte[] bytes = [1, 2, 3];
        _operation = _ => File(bytes, "image/webp", fallback: "webp");

        var saved = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl, "--output", "hero.webp", "--json");
        Assert.True(saved.ExitCode == 0, saved.Out + saved.Error);
        Assert.Contains(saved.Json["meta"]!["warnings"]!.AsArray(), w => ((string?)w)!.Contains("webp", StringComparison.Ordinal));

        var raw = await _cli.RunAsync("op", "files.get", "id=hero", "--env", HostUrl);
        Assert.True(raw.ExitCode == 0, raw.Out + raw.Error);
        Assert.Equal(bytes, raw.Raw);
        Assert.Equal("", raw.Out);
        Assert.Contains("webp", raw.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ops_shows_file_operations_with_output_in_their_description_and_examples()
    {
        var text = await _cli.RunAsync("ops", "files.get", "--env", HostUrl, "--text");
        Assert.True(text.ExitCode == 0, text.Out + text.Error);
        Assert.Contains("answers with a file: pass --output <path>", text.Out, StringComparison.Ordinal);
        Assert.Contains("--output <path>", text.Out, StringComparison.Ordinal);

        var json = await _cli.RunAsync("ops", "files.get", "--env", HostUrl, "--json");
        Assert.True(json.ExitCode == 0, json.Out + json.Error);
        Assert.True((bool)json.Json["data"]!["file"]!);
        var jsonOperation = await _cli.RunAsync("ops", "entries.get", "--env", HostUrl, "--json");
        Assert.False((bool)jsonOperation.Json["data"]!["file"]!);
    }

    /// <summary>A body that sends some bytes, then fails as a connection cut would.</summary>
    private sealed class CutStream(byte[] first) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < first.Length)
            {
                var take = Math.Min(buffer.Length, first.Length - _position);
                first.AsMemory(_position, take).CopyTo(buffer);
                _position += take;
                return ValueTask.FromResult(take);
            }
            throw new IOException("The response ended prematurely.");
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A body whose first read cancels the command.</summary>
    private sealed class CancellingStream(CancellationTokenSource cancel) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A body that starts with some bytes, then goes silent until cancelled.</summary>
    private sealed class StallingStream(byte[] first) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= first.Length)
            {
                throw new InvalidOperationException("The async read should have waited.");
            }
            var take = Math.Min(count, first.Length - _position);
            Array.Copy(first, _position, buffer, offset, take);
            _position += take;
            return take;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < first.Length)
            {
                var take = Math.Min(buffer.Length, first.Length - _position);
                first.AsMemory(_position, take).CopyTo(buffer);
                _position += take;
                return take;
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
