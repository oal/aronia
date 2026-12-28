using System.Net;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;
using Aronia.Cli.Output;

namespace Aronia.Cli.Tests;

/// <summary>The CLI's version warning and doctor's version finding: semantic version order, build metadata and the fix that fits how the CLI runs.</summary>
public sealed class VersionWarningTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aronia-version-").FullName;
    private readonly Dictionary<string, string> _env = new(StringComparer.Ordinal);
    private string _serverVersion = CliOutput.Version;
    private bool _metaUnreachable;
    private TimeSpan _metaDelay = TimeSpan.Zero;
    private readonly List<string> _requestPaths = [];
    private string? _processPath = "/usr/local/bin/aronia";

    public VersionWarningTests()
    {
        _env["ARONIA_CONFIG_DIR"] = Path.Combine(_dir, "config");
        _env["ARONIA_TOKEN"] = "aru_test_token";
        _env["ARONIA_AGENT"] = "0";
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

    [Theory]
    [InlineData("0.1.0-preview.23", "0.1.0-preview.23", 0)]
    [InlineData("0.1.0-preview.9", "0.1.0-preview.23", -1)]
    [InlineData("0.1.0-preview.23", "0.1.0-preview.9", 1)]
    [InlineData("0.1.0", "0.1.1", -1)]
    [InlineData("0.1.1", "0.1.0", 1)]
    [InlineData("0.1.0-preview.24", "0.1.0", -1)]
    [InlineData("1.0.0", "1.0.0+build.5", 0)]
    [InlineData("0.1.0-preview.23+abc", "0.1.0-preview.23+def", 0)]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1", -1)]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha.beta", -1)]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.11", -1)]
    public void Versions_compare_by_semantic_version_order_without_build_metadata(string left, string right, int expected) =>
        Assert.Equal(expected, Math.Sign(VersionComparison.Compare(left, right)!.Value));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-version")]
    [InlineData("0.1")]
    [InlineData("0.1.0-")]
    [InlineData("0.1.0-preview.01")]
    public void An_unreadable_version_is_not_compared_and_never_fails_a_command(string? version)
    {
        Assert.Null(VersionComparison.Compare(version, "0.1.0"));
        Assert.Null(VersionComparison.Compare("0.1.0", version));
        Assert.Null(Connection.VersionWarning(version ?? ""));
    }

    [Fact]
    public void Equal_versions_and_build_metadata_do_not_warn()
    {
        Assert.Null(Connection.VersionWarning(CliOutput.Version));
        Assert.Null(Connection.VersionWarning(CliOutput.Version + "+abc123"));
    }

    [Fact]
    public void An_older_host_says_the_host_should_be_updated()
    {
        var warning = Connection.VersionWarning("0.0.0-0")!;
        Assert.Contains("The host is older", warning, StringComparison.Ordinal);
        Assert.Contains("update the host", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("update the CLI", warning, StringComparison.Ordinal);
        Assert.Contains("Commands still work", warning, StringComparison.Ordinal);
        Assert.DoesNotContain(':', warning);
    }

    [Fact]
    public void A_newer_host_says_this_cli_should_be_updated()
    {
        var warning = Connection.VersionWarning("999.999.999")!;
        Assert.Contains("This CLI is older", warning, StringComparison.Ordinal);
        Assert.Contains("update the CLI", warning, StringComparison.Ordinal);
        Assert.Contains("Commands still work", warning, StringComparison.Ordinal);
        Assert.DoesNotContain(':', warning);
    }

    [Theory]
    [InlineData("/usr/lib/dotnet/dotnet", null, "dotnet tool update --local aronia.cli --version 999.999.999")]
    [InlineData("/usr/local/bin/aronia", null, "dotnet tool update -g Aronia.Cli --version 999.999.999")]
    [InlineData("/home/kari/.dotnet/tools/aronia", null, "dotnet tool update -g Aronia.Cli --version 999.999.999")]
    [InlineData("/usr/local/bin/aronia", "npx aronia-cms", "npm install --save-exact aronia-cms@999.999.999")]
    [InlineData("/usr/local/bin/aronia", "dotnet aronia", "dotnet tool update --local aronia.cli --version 999.999.999")]
    [InlineData("/usr/local/bin/aronia", "pnpm exec aronia", "update the CLI to Aronia 999.999.999")]
    public async Task Doctor_fixes_a_newer_host_by_the_way_the_cli_runs(string processPath, string? command, string expected)
    {
        _processPath = processPath;
        _serverVersion = "999.999.999";
        if (command is not null)
        {
            _env["ARONIA_COMMAND"] = command;
        }
        var finding = await DoctorVersionFindingAsync();
        Assert.Equal("warning", (string?)finding["severity"]);
        Assert.Contains("This CLI is older", (string?)finding["message"], StringComparison.Ordinal);
        Assert.Equal(expected, (string?)finding["fix"]!["command"]);
    }

    [Fact]
    public async Task Doctor_says_to_update_the_host_when_the_host_is_older()
    {
        _serverVersion = "0.0.0-0";
        var finding = await DoctorVersionFindingAsync();
        Assert.Equal("warning", (string?)finding["severity"]);
        Assert.Contains("The host is older", (string?)finding["message"], StringComparison.Ordinal);
        Assert.Equal($"update the host's Aronia packages to {CliOutput.Version}", (string?)finding["fix"]!["command"]);
    }

    [Fact]
    public async Task Doctor_ignores_build_metadata_and_strips_it_from_the_update_command()
    {
        _serverVersion = "999.999.999+build.5";
        var finding = await DoctorVersionFindingAsync();
        Assert.Equal("warning", (string?)finding["severity"]);
        Assert.Equal("dotnet tool update -g Aronia.Cli --version 999.999.999", (string?)finding["fix"]!["command"]);

        _serverVersion = CliOutput.Version + "+build.5";
        finding = await DoctorVersionFindingAsync();
        Assert.Equal("ok", (string?)finding["severity"]);
    }

    [Theory]
    [InlineData("/usr/lib/dotnet/dotnet", null, "dotnet tool update --local aronia.cli")]
    [InlineData("/usr/local/bin/aronia", null, "dotnet tool update -g Aronia.Cli")]
    [InlineData("/usr/local/bin/aronia", "npx aronia-cms", "npm install --save-exact aronia-cms")]
    [InlineData("/usr/local/bin/aronia", "pnpm exec aronia", "update the CLI")]
    public async Task Codegen_fixes_an_unsupported_manifest_by_the_way_the_cli_runs(string processPath, string? command, string expected)
    {
        var problem = await CodegenProblemAsync("""{ "formatVersion": 2, "hash": "sha256:0" }""", processPath, command);
        Assert.Equal("unsupportedManifest", (string?)problem["reason"]);
        Assert.Equal(expected + (expected.StartsWith("dotnet tool", StringComparison.Ordinal) ? Prerelease : ""), (string?)problem["fix"]!["command"]);
    }

    [Theory]
    [InlineData("/usr/lib/dotnet/dotnet", null, "dotnet tool update --local aronia.cli")]
    [InlineData("/usr/local/bin/aronia", null, "dotnet tool update -g Aronia.Cli")]
    [InlineData("/usr/local/bin/aronia", "npx aronia-cms", "npm install --save-exact aronia-cms")]
    [InlineData("/usr/local/bin/aronia", "pnpm exec aronia", "update the CLI")]
    public async Task Codegen_fixes_an_unsupported_field_kind_by_the_way_the_cli_runs(string processPath, string? command, string expected)
    {
        var problem = await CodegenProblemAsync(
            """{ "formatVersion": 1, "hash": "sha256:0", "types": [ { "key": "page", "name": "Page", "kind": "page", "fields": [ { "key": "where", "kind": "vector" } ] } ] }""",
            processPath, command);
        Assert.Equal("unsupportedFieldKind", (string?)problem["reason"]);
        Assert.Equal(expected + (expected.StartsWith("dotnet tool", StringComparison.Ordinal) ? Prerelease : ""), (string?)problem["fix"]!["command"]);
    }

    // The CLI under test may be a release or a preview.
    private static string Prerelease => CliOutput.Version.Split('+')[0].Contains('-', StringComparison.Ordinal) ? " --prerelease" : "";

    [Theory]
    [InlineData("0.1.0-preview.24", " --prerelease")]
    [InlineData("0.1.0-preview.24+abc", " --prerelease")]
    [InlineData("1.0.0", "")]
    [InlineData("1.0.0+build-5", "")]
    public void A_preview_of_the_cli_is_updated_to_a_newer_preview(string current, string option)
    {
        Assert.Equal("dotnet tool update -g Aronia.Cli" + option, Invocation.UpdateCommand(current: current));
        Assert.Equal("dotnet tool update -g Aronia.Cli --version 1.2.3", Invocation.UpdateCommand("1.2.3", current));
    }

    [Theory]
    [InlineData("""{ "formatVersion": 2, "hash": "sha256:0" }""", true)]
    [InlineData("""{ "formatVersion": 1, "hash": "sha256:0", "types": [ { "key": "page", "name": "Page", "kind": "page", "fields": [ { "key": "where", "kind": "vector" } ] } ] }""", true)]
    [InlineData("not json", false)]
    public async Task Doctor_says_to_update_the_cli_for_a_manifest_it_is_too_old_to_read(string manifest, bool update)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "Model"));
        File.WriteAllText(Path.Combine(_dir, "aronia.json"), """{ "model": "Model" }""");
        File.WriteAllText(Path.Combine(_dir, "Model", "aronia.schema.json"), manifest);
        var finding = await DoctorFindingAsync("manifest");
        Assert.Equal("error", (string?)finding["severity"]);
        Assert.Equal(update ? "dotnet tool update -g Aronia.Cli" + Prerelease : "dotnet build Model", (string?)finding["fix"]!["command"]);
    }

    private async Task<JsonObject> CodegenProblemAsync(string manifest, string processPath, string? command)
    {
        _processPath = processPath;
        if (command is null)
        {
            _env.Remove("ARONIA_COMMAND");
        }
        else
        {
            _env["ARONIA_COMMAND"] = command;
        }
        var path = Path.Combine(_dir, "aronia.schema.json");
        File.WriteAllText(path, manifest);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await AroniaCli.RunAsync(["codegen", "--manifest", path], Context(output, error), TestContext.Current.CancellationToken);
        Assert.NotEqual(0, exit);
        var json = (JsonObject)JsonNode.Parse(output.ToString())!;
        return json["error"]!.AsObject();
    }

    [Fact]
    public async Task Doctor_reports_an_unreadable_host_version_as_information()
    {
        _serverVersion = "not-a-version";
        var finding = await DoctorVersionFindingAsync();
        Assert.Equal("info", (string?)finding["severity"]);
        Assert.Contains("can't be compared", (string?)finding["message"], StringComparison.Ordinal);
        Assert.Null(finding["fix"]);
    }

    [Fact]
    public async Task Mcp_initialize_puts_the_version_warning_in_its_instructions()
    {
        _serverVersion = "999.999.999";
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await AroniaCli.RunAsync(["mcp", "--env", "http://localhost:5999"], Context(output, error,
            input: """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""" + "\n"),
            TestContext.Current.CancellationToken);
        Assert.Equal(0, exit);
        var answer = JsonNode.Parse(output.ToString().Trim())!;
        Assert.True(answer["result"] is JsonObject, $"stdout: {output}\nstderr: {error}");
        var instructions = (string?)answer["result"]!["instructions"];
        Assert.Contains(Connection.VersionWarning("999.999.999")!, instructions, StringComparison.Ordinal);
        Assert.Equal("", error.ToString());
    }

    [Fact]
    public async Task Mcp_initialize_still_answers_when_the_host_cannot_say_its_version()
    {
        _metaUnreachable = true;
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await AroniaCli.RunAsync(["mcp", "--env", "http://localhost:5999"], Context(output, error,
            input: """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""" + "\n"),
            TestContext.Current.CancellationToken);
        Assert.Equal(0, exit);
        var answer = JsonNode.Parse(output.ToString().Trim())!;
        var instructions = (string?)answer["result"]!["instructions"];
        Assert.Contains("Not connected yet", instructions, StringComparison.Ordinal);
        Assert.DoesNotContain("The server runs Aronia", instructions, StringComparison.Ordinal);
        Assert.Equal("", error.ToString());
    }

    [Fact]
    public async Task Codegen_from_a_host_warns_on_stderr_when_the_versions_differ()
    {
        _serverVersion = "999.999.999";
        using var output = new StringWriter();
        using var error = new StringWriter();
        var target = Path.Combine(_dir, "aronia.gen.ts");
        var exit = await AroniaCli.RunAsync(["codegen", "--from", "http://localhost:5999", "-o", target], Context(output, error), TestContext.Current.CancellationToken);
        Assert.Equal(0, exit);
        Assert.True(File.Exists(target));
        Assert.Contains("warning: " + Connection.VersionWarning("999.999.999")!, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Codegen_from_a_host_still_works_when_the_host_does_not_answer_its_version()
    {
        _metaUnreachable = true;
        using var output = new StringWriter();
        using var error = new StringWriter();
        var target = Path.Combine(_dir, "aronia.gen.ts");
        var exit = await AroniaCli.RunAsync(["codegen", "--from", "http://localhost:5999", "-o", target], Context(output, error), TestContext.Current.CancellationToken);
        Assert.Equal(0, exit);
        Assert.True(File.Exists(target));
        Assert.DoesNotContain("warning:", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Codegen_without_a_token_only_reads_the_schema_and_meta_and_writes_no_credentials()
    {
        _env.Remove("ARONIA_TOKEN");
        _serverVersion = "999.999.999";
        using var output = new StringWriter();
        using var error = new StringWriter();
        var target = Path.Combine(_dir, "aronia.gen.ts");
        var exit = await AroniaCli.RunAsync(["codegen", "--from", "http://localhost:5999", "-o", target], Context(output, error), TestContext.Current.CancellationToken);
        Assert.Equal(0, exit);
        Assert.True(File.Exists(target));
        Assert.Contains("warning: " + Connection.VersionWarning("999.999.999")!, error.ToString(), StringComparison.Ordinal);
        Assert.Equal(
            ["GET /api/authoring/v1/meta", "GET /api/query/v1/schema"],
            _requestPaths.Order(StringComparer.Ordinal));
        Assert.False(File.Exists(Path.Combine(_dir, "config", "credentials.json")));
    }

    [Fact]
    public async Task Codegen_from_a_host_that_needs_no_token_still_warns_when_the_versions_differ()
    {
        _env.Remove("ARONIA_TOKEN");
        _serverVersion = "0.0.0-0";
        using var output = new StringWriter();
        using var error = new StringWriter();
        var target = Path.Combine(_dir, "aronia.gen.ts");
        var exit = await AroniaCli.RunAsync(["codegen", "--from", "http://localhost:5999", "-o", target], Context(output, error), TestContext.Current.CancellationToken);
        Assert.Equal(0, exit);
        Assert.Contains("warning: " + Connection.VersionWarning("0.0.0-0")!, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Codegen_watch_from_a_host_makes_no_request()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var target = Path.Combine(_dir, "aronia.gen.ts");
        var exit = await AroniaCli.RunAsync(["codegen", "--watch", "--from", "http://localhost:5999", "-o", target], Context(output, error), TestContext.Current.CancellationToken);
        Assert.NotEqual(0, exit);
        Assert.Contains("conflictingOptions", output.ToString(), StringComparison.Ordinal);
        Assert.Empty(_requestPaths);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task Codegen_from_a_host_does_not_wait_long_for_a_slow_meta_answer()
    {
        _serverVersion = "999.999.999";
        _metaDelay = TimeSpan.FromSeconds(30);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var target = Path.Combine(_dir, "aronia.gen.ts");
        var exit = await AroniaCli.RunAsync(["codegen", "--from", "http://localhost:5999", "-o", target], Context(output, error), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(0, exit);
        Assert.True(File.Exists(target));
        Assert.Empty(error.ToString());
    }

    private Task<JsonNode> DoctorVersionFindingAsync() => DoctorFindingAsync("version");

    // A manifest doctor can load but not generate types from has two findings: read, then not supported.
    private async Task<JsonNode> DoctorFindingAsync(string check)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await AroniaCli.RunAsync(["doctor", "--env", "http://localhost:5999"], Context(output, error), TestContext.Current.CancellationToken);
        // The fake host has no operations, so doctor's schema check is an error and its exit code is 5; the version finding is already there.
        Assert.True(exit is 0 or 5, $"exit {exit}\nstdout: {output}\nerror: {error}");
        var json = (JsonObject)JsonNode.Parse(output.ToString())!;
        return json["data"]!["findings"]!.AsArray().Last(f => (string?)f!["check"] == check)!;
    }

    private CliContext Context(TextWriter output, TextWriter error, string? input = null) => new()
    {
        Out = output,
        Error = error,
        In = input is null ? TextReader.Null : new StringReader(input),
        IsTerminal = false,
        WorkingDirectory = _dir,
        GetEnvironmentVariable = name => _env.GetValueOrDefault(name),
        CreateHttpHandler = () => new Handler(this),
        ProcessPath = _processPath,
        Delay = (_, _) => Task.CompletedTask,
    };

    private sealed class Handler(VersionWarningTests owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (owner._requestPaths)
            {
                owner._requestPaths.Add($"{request.Method.Method} {path}");
            }
            if (path == "/api/query/v1/health")
            {
                return Json(new JsonObject { ["status"] = "healthy" });
            }
            if (path == "/api/authoring/v1/meta")
            {
                if (owner._metaDelay > TimeSpan.Zero)
                {
                    await Task.Delay(owner._metaDelay, cancellationToken).ConfigureAwait(false);
                }
                if (owner._metaUnreachable)
                {
                    throw new HttpRequestException("The host didn't answer.");
                }
                return Json(new JsonObject
                {
                    ["version"] = owner._serverVersion,
                    ["environment"] = "development",
                    ["catalogHash"] = "",
                    ["schemaHash"] = "s",
                    ["actor"] = new JsonObject { ["kind"] = "user", ["id"] = "local", ["name"] = "Local developer" },
                    ["permissions"] = new JsonArray(),
                    ["scopes"] = new JsonArray(),
                    ["features"] = new JsonArray(),
                });
            }
            if (path == "/api/authoring/v1/operations")
            {
                return Json(new JsonObject { ["items"] = new JsonArray() });
            }
            if (path == "/api/query/v1/schema")
            {
                return Json((JsonNode)JsonNode.Parse(File.ReadAllText(Repo.PathOf("samples", "Example.Model", "aronia.schema.json")))!);
            }
            return Json(new JsonObject { ["code"] = "not_found", ["reason"] = "missing", ["detail"] = "Not here." }, HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(JsonNode body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json") };
    }
}
