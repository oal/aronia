using System.Net;
using System.Text.Json.Nodes;

namespace Aronia.Cli.Tests;

/// <summary>The CLI's output contract and aronia.json, exercised through <c>aronia codegen</c> in process.</summary>
public sealed class CliTests : IDisposable
{
    private static readonly string SampleManifest = File.ReadAllText(Repo.PathOf("samples", "Example.Model", "aronia.schema.json"));

    private readonly CliHarness _cli = new();

    public void Dispose() => _cli.Dispose();

    private void WriteProject(string? environments = null)
    {
        _cli.Write("Example.Model/aronia.schema.json", SampleManifest);
        _cli.Write("aronia.json", $$"""
            {
              // Comments are allowed.
              "environments": {{environments ?? """{ "local": { "url": "http://localhost:5180" } }"""}},
              "model": "Example.Model",
              "codegen": { "output": "web/src/aronia.gen.ts" },
              "somethingNewer": true
            }
            """);
    }

    [Fact]
    public async Task Codegen_reads_aroniajson_and_writes_the_configured_output_with_a_json_envelope()
    {
        WriteProject();
        _cli.Write("web/src/routes/placeholder.txt", "");

        // Run from a subdirectory: aronia.json is found in a parent, like git finds its repository.
        var result = await RunIn("web/src/routes", "codegen");

        Assert.Equal(0, result.ExitCode);
        var envelope = result.Json;
        Assert.True((bool)envelope["ok"]!);
        // Paths inside the working directory are relative; others are absolute.
        Assert.Equal(Path.Combine(_cli.Directory, "web", "src", "aronia.gen.ts"), (string?)envelope["data"]!["output"]);
        Assert.True((bool)envelope["data"]!["changed"]!);
        Assert.Equal("file", (string?)envelope["data"]!["manifest"]!["kind"]);
        Assert.Equal(new JsonArray("article", "audio", "author", "checklist", "checklistItem", "docPage", "factBox", "form", "formCheckboxInput", "formChoiceInput", "formDateInput", "formEmailInput", "formLongTextInput", "formMultipleChoiceInput", "formNumberInput", "formOption", "formPhoneInput", "formRichTextInput", "formShortTextInput", "hero", "image", "landingPage", "menu", "menuItem", "newsPage", "quote", "redirect", "siteSettings", "tag", "video").ToJsonString(), envelope["data"]!["types"]!.ToJsonString());
        Assert.StartsWith("sha256:", (string?)envelope["data"]!["hash"], StringComparison.Ordinal);
        var meta = envelope["meta"]!.AsObject();
        Assert.Equal(["environment", "actor", "version", "next", "warnings", "changeset"], meta.Select(p => p.Key));
        Assert.Contains("export type Article = Aronia.Entry<\"article\", ArticleFields, Locale>;", _cli.Read("web/src/aronia.gen.ts"), StringComparison.Ordinal);

        var again = await _cli.RunAsync("codegen");
        Assert.False((bool)again.Json["data"]!["changed"]!);
    }

    [Fact]
    public async Task Output_is_one_line_of_json_when_piped_and_text_on_a_terminal()
    {
        WriteProject();

        var piped = await _cli.RunAsync("codegen");
        Assert.Single(piped.Out.TrimEnd('\n').Split('\n'));

        var terminal = await _cli.RunAsync(terminal: true, "codegen");
        Assert.StartsWith("Unchanged: web/src/aronia.gen.ts (30 types, manifest sha256:", terminal.Out, StringComparison.Ordinal);

        var forced = await _cli.RunAsync(terminal: true, "codegen", "--json");
        Assert.True((bool)forced.Json["ok"]!);
    }

    [Fact]
    public async Task Check_fails_with_exit_code_5_when_the_module_is_stale()
    {
        WriteProject();
        _cli.Write("web/src/aronia.gen.ts", "// old\n");

        var result = await _cli.RunAsync("codegen", "--check");

        Assert.Equal(5, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("conflict", (string?)error["code"]);
        Assert.Equal("generatedStale", (string?)error["reason"]);
        Assert.Equal("aronia codegen", (string?)error["fix"]!["command"]);
        Assert.Equal("// old\n", _cli.Read("web/src/aronia.gen.ts"));

        await _cli.RunAsync("codegen");
        Assert.Equal(0, (await _cli.RunAsync("codegen", "--check")).ExitCode);
    }

    [Fact]
    public async Task A_missing_manifest_is_not_found_with_exit_code_2()
    {
        var result = await _cli.RunAsync("codegen", "--manifest", "nope/aronia.schema.json");

        Assert.Equal(2, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("not_found", (string?)error["code"]);
        Assert.Equal("manifestNotFound", (string?)error["reason"]);
        Assert.NotNull((string?)error["hint"]);
        Assert.False((bool)result.Json["ok"]!);
    }

    [Fact]
    public async Task Without_a_manifest_or_aroniajson_it_says_what_to_pass()
    {
        var result = await _cli.RunAsync("codegen");
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--manifest", (string?)result.Json["error"]!["hint"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Errors_on_a_terminal_go_to_stderr_with_the_hint_and_fix()
    {
        var result = await _cli.RunAsync(terminal: true, "codegen", "--manifest", "missing.json");
        Assert.Equal(2, result.ExitCode);
        Assert.Equal("", result.Out);
        Assert.Contains("error: There is no schema manifest at missing.json.", result.Error, StringComparison.Ordinal);
        Assert.Contains("  hint: ", result.Error, StringComparison.Ordinal);
        Assert.Contains("  fix:  dotnet build", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_at_argument_is_not_a_response_file()
    {
        _cli.Write("args.txt", "codegen");
        var result = await _cli.RunAsync("@args.txt");
        Assert.Equal(1, result.ExitCode);
        Assert.Equal("unknownCommand", (string?)result.Json["error"]!["reason"]);
        Assert.Contains("'@args.txt'", (string?)result.Json["error"]!["message"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_command_is_a_usage_error_with_a_suggestion_in_the_envelope()
    {
        var result = await _cli.RunAsync("codegn");

        Assert.Equal(1, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("usage", (string?)error["code"]);
        Assert.Equal("unknownCommand", (string?)error["reason"]);
        Assert.Equal("codegen", (string?)error["details"]!["suggestions"]![0]);
        Assert.Equal("aronia codegen", (string?)error["fix"]!["command"]);
    }

    [Theory]
    [InlineData("/usr/local/bin/aronia", null, "aronia")]
    [InlineData("/home/kari/.dotnet/tools/aronia", null, "aronia")]
    [InlineData("C:\\Users\\kari\\.dotnet\\tools\\aronia.exe", null, "aronia")]
    [InlineData("/usr/lib/dotnet/dotnet", null, "dotnet aronia")]
    [InlineData("C:\\Program Files\\dotnet\\dotnet.exe", null, "dotnet aronia")]
    [InlineData("/usr/lib/dotnet/dotnet", "npx aronia-cms", "npx aronia-cms")]
    [InlineData(null, "  ", "aronia")]
    public void The_printed_commands_start_the_way_the_cli_was_started(string? processPath, string? configured, string expected) =>
        Assert.Equal(expected, Invocation.Detect(name => name == "ARONIA_COMMAND" ? configured : null, processPath));

    [Fact]
    public async Task Run_by_the_dotnet_host_as_a_local_tool_its_fixes_and_hints_say_dotnet_aronia()
    {
        _cli.ProcessPath = "/usr/lib/dotnet/dotnet";
        WriteProject();
        _cli.Write("web/src/aronia.gen.ts", "// old\n");

        var stale = await _cli.RunAsync("codegen", "--check");
        Assert.Equal("dotnet aronia codegen", (string?)stale.Json["error"]!["fix"]!["command"]);
        Assert.Equal("Run dotnet aronia codegen and commit the result.", (string?)stale.Json["error"]!["hint"]);

        var typo = await _cli.RunAsync("codegn");
        Assert.Equal("dotnet aronia codegen", (string?)typo.Json["error"]!["fix"]!["command"]);
        Assert.Equal("Did you mean 'codegen'? See dotnet aronia --help.", (string?)typo.Json["error"]!["hint"]);
    }

    [Fact]
    public async Task An_unknown_option_gets_a_suggestion()
    {
        var result = await _cli.RunAsync("codegen", "--mainfest", "x.json");
        Assert.Equal(1, result.ExitCode);
        Assert.Equal("unknownOption", (string?)result.Json["error"]!["reason"]);
        Assert.Equal("--manifest", (string?)result.Json["error"]!["details"]!["suggestions"]![0]);
    }

    [Fact]
    public async Task From_an_environment_reads_the_manifest_from_the_hosts_query_api()
    {
        WriteProject();
        Uri? requested = null;
        _cli.Http = request =>
        {
            requested = request.RequestUri;
            return CliHarness.Json(HttpStatusCode.OK, SampleManifest);
        };

        var result = await _cli.RunAsync("codegen", "--from", "local", "--out", "out/aronia.gen.ts");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("http://localhost:5180/api/query/v1/schema", requested?.ToString());
        Assert.Equal("url", (string?)result.Json["data"]!["manifest"]!["kind"]);
        Assert.Equal("local", (string?)result.Json["meta"]!["environment"]!["name"]);

        // Generating from the host and from the file gives the same module.
        await _cli.RunAsync("codegen", "--out", "out/from-file.gen.ts");
        Assert.Equal(_cli.Read("out/from-file.gen.ts"), _cli.Read("out/aronia.gen.ts"));
    }

    [Fact]
    public async Task From_a_base_url_keeps_its_path()
    {
        Uri? requested = null;
        _cli.Http = request =>
        {
            requested = request.RequestUri;
            return CliHarness.Json(HttpStatusCode.OK, SampleManifest);
        };
        var result = await _cli.RunAsync("codegen", "--from", "https://cms.example.com/aronia", "-o", "x.gen.ts");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("https://cms.example.com/aronia/api/query/v1/schema", requested?.ToString());
    }

    [Fact]
    public async Task A_mistyped_environment_gets_a_suggestion()
    {
        WriteProject("""{ "local": { "url": "http://localhost:5180" }, "staging": { "url": "https://staging.example.com" } }""");
        var result = await _cli.RunAsync("codegen", "--from", "lcoal");
        Assert.Equal(1, result.ExitCode);
        Assert.Equal("unknownEnvironment", (string?)result.Json["error"]!["reason"]);
        Assert.Equal("aronia codegen --from local", (string?)result.Json["error"]!["fix"]!["command"]);
    }

    [Fact]
    public async Task A_problem_from_the_host_keeps_its_code_reason_and_hint()
    {
        _cli.Http = _ => CliHarness.Json(HttpStatusCode.Unauthorized,
            """{"type":"urn:aronia:problem:unauthenticated","title":"Sign in","status":401,"code":"unauthenticated","reason":"missingToken","detail":"The schema needs a read token.","hint":"Pass a token.","fix":null,"errors":[]}""",
            "application/problem+json");

        var result = await _cli.RunAsync("codegen", "--from", "http://localhost:5180", "-o", "x.gen.ts");

        Assert.Equal(8, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("unauthenticated", (string?)error["code"]);
        Assert.Equal("missingToken", (string?)error["reason"]);
        Assert.Equal("Pass a token.", (string?)error["hint"]);
        Assert.Equal(401, (int)error["details"]!["status"]!);
    }

    [Fact]
    public async Task An_unreachable_host_is_exit_code_4()
    {
        var result = await _cli.RunAsync("codegen", "--from", "http://localhost:5180", "-o", "x.gen.ts");
        Assert.Equal(4, result.ExitCode);
        Assert.Equal("unavailable", (string?)result.Json["error"]!["code"]);
        Assert.Equal("unreachable", (string?)result.Json["error"]!["reason"]);
        Assert.False(_cli.Exists("x.gen.ts"));
    }

    [Fact]
    public async Task A_bad_aroniajson_is_a_usage_error()
    {
        _cli.Write("aronia.json", """{ "environments": { "local": { "url": "not a url" } } }""");
        var result = await _cli.RunAsync("codegen");
        Assert.Equal(1, result.ExitCode);
        Assert.Equal("badConfig", (string?)result.Json["error"]!["reason"]);
    }

    [Fact]
    public async Task Watch_regenerates_when_the_manifest_changes_and_stops_with_exit_code_130()
    {
        WriteProject();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var output = new SyncWriter();
        using var error = new StringWriter();
        var run = AroniaCli.RunAsync(["codegen", "--watch", "--jsonl"], _cli.Context(output, error), cancel.Token);

        await WaitFor(() => output.Lines.Count >= 1);
        Assert.DoesNotContain("readingMinutes", _cli.Read("web/src/aronia.gen.ts"), StringComparison.Ordinal);

        var changed = SampleManifest.Replace("""
                    "key": "publishedOn",
            """, """
                    "key": "readingMinutes",
            """, StringComparison.Ordinal);
        Assert.NotEqual(SampleManifest, changed);
        _cli.Write("Example.Model/aronia.schema.json", changed);

        await WaitFor(() => _cli.Read("web/src/aronia.gen.ts").Contains("readingMinutes", StringComparison.Ordinal));
        await cancel.CancelAsync();
        Assert.Equal(130, await run);
        Assert.All(output.Lines, line => JsonNode.Parse(line));
    }

    [Fact]
    public async Task An_unexpected_failure_ends_in_the_envelope_with_internal_and_exit_code_1()
    {
        _cli.Http = _ => throw new InvalidOperationException("boom");

        var result = await _cli.RunAsync("codegen", "--from", "http://localhost:5180", "-o", "x.gen.ts");

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("", result.Error);
        var error = result.Json["error"]!;
        Assert.Equal("internal", (string?)error["code"]);
        Assert.Equal("unexpected", (string?)error["reason"]);
        Assert.Contains("boom", (string?)error["message"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Watching_a_manifest_in_a_missing_directory_is_not_found()
    {
        var result = await _cli.RunAsync("codegen", "--watch", "--manifest", "no/such/dir/aronia.schema.json", "-o", "x.gen.ts");
        Assert.Equal(2, result.ExitCode);
        Assert.Equal("manifestNotFound", (string?)result.Json["error"]!["reason"]);
    }

    [Fact]
    public async Task Two_output_formats_at_once_are_a_usage_error()
    {
        var result = await _cli.RunAsync("codegen", "--json", "--text");
        Assert.Equal(1, result.ExitCode);
        Assert.Equal("conflictingOptions", (string?)result.Json["error"]!["reason"]);
    }

    [Fact]
    public async Task Manifest_and_out_together_dont_read_aroniajson()
    {
        _cli.Write("aronia.json", "{ this isn't json");
        _cli.Write("m/aronia.schema.json", SampleManifest);

        var result = await _cli.RunAsync("codegen", "--manifest", "m/aronia.schema.json", "--out", "x.gen.ts");

        Assert.Equal(0, result.ExitCode);
        Assert.True(_cli.Exists("x.gen.ts"));
        Assert.Empty(System.IO.Directory.GetFiles(_cli.Directory, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Help_names_the_aronia_command()
    {
        var result = await _cli.RunAsync(terminal: true, "codegen", "--help");
        Assert.Contains("aronia codegen [options]", result.Out, StringComparison.Ordinal);
    }

    private async Task<CliHarness.Result> RunIn(string relativeDirectory, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var context = _cli.Context(output, error);
        context = new CliContext
        {
            Out = output,
            Error = error,
            IsTerminal = false,
            WorkingDirectory = Path.Combine(_cli.Directory, relativeDirectory),
            CreateHttpHandler = context.CreateHttpHandler,
        };
        var exit = await AroniaCli.RunAsync(args, context, TestContext.Current.CancellationToken);
        return new CliHarness.Result(exit, output.ToString(), error.ToString());
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the watch.");
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>A writer the watch can write to while the test reads it.</summary>
    private sealed class SyncWriter : StringWriter
    {
        private readonly Lock _lock = new();

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_lock)
                {
                    return [.. ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)];
                }
            }
        }

        public override void WriteLine(string? value)
        {
            lock (_lock)
            {
                base.WriteLine(value);
            }
        }
    }
}
