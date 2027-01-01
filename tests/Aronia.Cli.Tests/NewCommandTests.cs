using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Cli.Commands;
using Aronia.Cli.Output;

namespace Aronia.Cli.Tests;

/// <summary>
/// <c>aronia new</c>: choices from options or prompts, template install in a private hive, child process calls,
/// validation before anything runs, the output contract and the success summary.
/// </summary>
public sealed class NewCommandTests : IDisposable
{
    private readonly CliHarness _cli = new();
    private readonly List<ProcessCommand> _calls = [];
    private readonly List<ProcessCommand> _inheritedCalls = [];
    private string _versionOutput = "10.0.116";
    private bool _createAgentsFile;
    private int _devExitCode;
    private int _keyReads;

    public NewCommandTests()
    {
        _cli.EnvironmentVariables["ARONIA_CONFIG_DIR"] = Path.Combine(_cli.Directory, "config");
        // A person at a terminal, whoever runs the tests (the machine may have TERM=dumb, NO_COLOR or CLAUDECODE).
        _cli.EnvironmentVariables["ARONIA_AGENT"] = "0";
        _cli.EnvironmentVariables["TERM"] = "xterm-256color";
        _cli.EnvironmentVariables["NO_COLOR"] = null;
    }

    public void Dispose() => _cli.Dispose();

    private string ConfigDirectory => Path.Combine(_cli.Directory, "config");

    private string HivePath => TemplateHive.HivePath(ConfigDirectory, CliOutput.Version);

    // ----- scripted dotnet and keys -----

    private void UseFakeDotNet(Func<ProcessCommand, ProcessResult?>? overrides = null)
    {
        _cli.RunProcess = async (command, cancellationToken) =>
        {
            lock (_calls)
            {
                _calls.Add(command);
            }
            if (overrides?.Invoke(command) is { } overridden)
            {
                return overridden;
            }
            if (command.Arguments is ["--version"])
            {
                return new ProcessResult(0, _versionOutput + "\n", "");
            }
            if (command.Arguments.Count >= 2 && command.Arguments[0] == "new" && command.Arguments[1] == "install")
            {
                return new ProcessResult(0, "Success: installed\n", "");
            }
            if (command.Arguments.Count >= 2 && command.Arguments[0] == "new" && command.Arguments[1] == "aronia")
            {
                if (ArgumentAfter(command.Arguments, "--output") is { } target)
                {
                    Directory.CreateDirectory(target);
                    await File.WriteAllTextAsync(Path.Combine(target, "aronia.json"), "{}", cancellationToken);
                    if (_createAgentsFile)
                    {
                        await File.WriteAllTextAsync(Path.Combine(target, "AGENTS.md"), "# Notes\n", cancellationToken);
                    }
                }
                return new ProcessResult(0, "The template \"Aronia project\" was created successfully.\n", "");
            }
            if (command.Arguments is ["tool", "restore"])
            {
                return new ProcessResult(0, "", "");
            }
            return new ProcessResult(2, "", $"unexpected command: {ProcessText.Display(command)}");
        };
        _cli.RunInheritedProcess = (command, _) =>
        {
            lock (_inheritedCalls)
            {
                _inheritedCalls.Add(command);
            }
            return Task.FromResult(_devExitCode);
        };
    }

    private void SetKeys(params KeyStroke[] keys) => SetKeys((IEnumerable<KeyStroke>)keys);

    private void SetKeys(IEnumerable<KeyStroke> keys)
    {
        var queue = new Queue<KeyStroke>(keys);
        _cli.ReadKey = _ =>
        {
            _keyReads++;
            return Task.FromResult<KeyStroke?>(queue.Count > 0 ? queue.Dequeue() : null);
        };
    }

    private static IEnumerable<KeyStroke> Type(string text) => text.Select(KeyStroke.Ch);

    private static KeyStroke Enter => KeyStroke.Of(PromptKey.Enter);

    private static KeyStroke Down => KeyStroke.Of(PromptKey.Down);

    private static KeyStroke Up => KeyStroke.Of(PromptKey.Up);

    private static KeyStroke Backspace => KeyStroke.Of(PromptKey.Backspace);

    private static KeyStroke ClearLine => KeyStroke.Of(PromptKey.ClearLine);

    private static KeyStroke DeleteWord => KeyStroke.Of(PromptKey.DeleteWord);

    private static KeyStroke Cancel => KeyStroke.Of(PromptKey.Cancel);

    private static KeyStroke[] Keys(params IEnumerable<KeyStroke>[] parts) => [.. parts.SelectMany(p => p)];

    private static string? ArgumentAfter(IReadOnlyList<string> arguments, string option)
    {
        for (var i = 0; i < arguments.Count - 1; i++)
        {
            if (arguments[i] == option)
            {
                return arguments[i + 1];
            }
        }
        return null;
    }

    private static string StripAnsi(string text) => Regex.Replace(text, "\x1b\\[[0-9;?]*[A-Za-z]", "");

    /// <summary>One choice line of the text result, such as <c>frontend</c> → <c>astro</c>.</summary>
    private static string ChoiceOf(CliHarness.Result result, string key)
    {
        var prefix = $"  {key}: ";
        var line = result.Out.Split('\n').FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal));
        Assert.True(line is not null, $"No '{key}' line in:\n{result.Out}\nstderr:\n{result.Error}");
        return line![prefix.Length..].Trim();
    }

    // ----- options and the output contract -----

    [Fact]
    public async Task Options_answer_every_choice_without_asking()
    {
        UseFakeDotNet();
        var result = await _cli.RunAsync("new", "Example", "--frontend", "astro", "--storage", "sqlite", "--starter", "blog",
            "--skill", "false", "--cms-port", "6100", "--web-port", "6101", "--output", "projects/Demo");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("", result.Error);
        Assert.Single(result.Out.TrimEnd('\n').Split('\n'));
        var envelope = result.Json;
        Assert.True((bool)envelope["ok"]!);
        var data = envelope["data"]!;
        var target = Path.Combine(_cli.Directory, "projects", "Demo");
        Assert.Equal(target, (string?)data["path"]);
        Assert.Equal("Example", (string?)data["name"]);
        var choices = data["choices"]!;
        Assert.Equal("astro", (string?)choices["frontend"]);
        Assert.Equal("sqlite", (string?)choices["storage"]);
        Assert.Equal("blog", (string?)choices["starter"]);
        Assert.False((bool)choices["skill"]!);
        Assert.Equal(6100, (int?)choices["cmsPort"]);
        Assert.Equal(6101, (int?)choices["webPort"]);
        Assert.Equal($"aronia new Example --frontend astro --storage sqlite --starter blog --skill false --cms-port 6100 --web-port 6101 --output projects/Demo",
            (string?)data["command"]);
        var steps = data["nextSteps"]!.AsArray().Select(s => (string?)s).ToList();
        Assert.Equal(new[] { "cd projects/Demo", "dotnet aronia dev",
            "CMS: http://localhost:6100 (admin: http://localhost:6100/admin)", "Front end: http://localhost:6101" }, steps);
        Assert.Empty(envelope["meta"]!["warnings"]!.AsArray());

        Assert.Equal(4, _calls.Count);
        Assert.Equal(new[] { "dotnet", "--version" }, Arguments(_calls[0]));
        Assert.Equal(new[] { "dotnet", "new", "install", $"Aronia.Templates@{CliOutput.Version}", "--debug:custom-hive", HivePath }, Arguments(_calls[1]));
        Assert.Equal(new[] { "dotnet", "new", "aronia", "-n", "Example", "--frontend", "astro", "--storage", "sqlite", "--starter", "blog",
            "--skill", "false", "--cms-port", "6100", "--web-port", "6101", "--output", target, "--debug:custom-hive", HivePath }, Arguments(_calls[2]));
        Assert.Equal(new[] { "dotnet", "tool", "restore" }, Arguments(_calls[3]));
        Assert.Equal(target, _calls[3].WorkingDirectory);
    }

    private static string[] Arguments(ProcessCommand command) => [command.FileName, .. command.Arguments];

    [Fact]
    public async Task Under_the_dotnet_host_the_command_printed_is_dnx_with_y_before_the_separator()
    {
        _cli.ProcessPath = "dotnet";
        UseFakeDotNet();
        var result = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(0, result.ExitCode);
        var command = (string?)result.Json["data"]!["command"];
        Assert.Equal($"dnx Aronia.Cli@{CliOutput.Version} -y -- new Example --frontend none --storage sqlite",
            command);
    }

    [Fact]
    public async Task Starter_and_skill_take_their_defaults_without_prompts_and_are_reported()
    {
        UseFakeDotNet();
        // Piped, no --yes: name, front end and storage are given, so starter and skill take their defaults.
        var result = await _cli.RunAsync("new", "Example", "--frontend", "tanstack", "--storage", "postgres");

        Assert.Equal(0, result.ExitCode);
        var choices = result.Json["data"]!["choices"]!;
        Assert.Equal("minimal", (string?)choices["starter"]);
        Assert.True((bool)choices["skill"]!);
        Assert.Equal(5180, (int?)choices["cmsPort"]);
        Assert.Equal(5181, (int?)choices["webPort"]);
        Assert.Equal("aronia new Example --frontend tanstack --storage postgres", (string?)result.Json["data"]!["command"]);
    }

    [Fact]
    public async Task Yes_takes_the_template_defaults_for_everything_but_the_name()
    {
        UseFakeDotNet();
        var result = await _cli.RunAsync("new", "Example", "--yes");

        Assert.Equal(0, result.ExitCode);
        var choices = result.Json["data"]!["choices"]!;
        Assert.Equal("tanstack", (string?)choices["frontend"]);
        Assert.Equal("postgres", (string?)choices["storage"]);
        Assert.Equal("minimal", (string?)choices["starter"]);
        Assert.True((bool)choices["skill"]!);
        Assert.Equal(4, _calls.Count);
    }

    [Fact]
    public async Task Yes_without_a_name_still_needs_the_name()
    {
        UseFakeDotNet();
        var result = await _cli.RunAsync("new", "--yes");

        Assert.Equal(1, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("usage", (string?)error["code"]);
        Assert.Equal("choicesNeeded", (string?)error["reason"]);
        Assert.Null(error["fix"]);
        Assert.Contains("aronia new <name> --frontend <tanstack|astro|razor|none> --storage <postgres|sqlite>",
            (string?)error["hint"], StringComparison.Ordinal);
        var missing = error["details"]!["missing"]!.AsArray();
        Assert.Equal("name", (string?)Assert.Single(missing)!["option"]);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task Text_output_names_the_folder_the_choices_the_next_steps_and_the_command()
    {
        UseFakeDotNet();
        var result = await _cli.RunAsync("new", "Example", "--frontend", "razor", "--storage", "sqlite", "--text");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains($"Created Example in {Path.Combine(_cli.Directory, "Example")}", result.Out, StringComparison.Ordinal);
        Assert.Contains("  frontend: razor", result.Out, StringComparison.Ordinal);
        Assert.Contains("  storage: sqlite", result.Out, StringComparison.Ordinal);
        Assert.Contains("  starter: minimal", result.Out, StringComparison.Ordinal);
        Assert.Contains("  skill: true", result.Out, StringComparison.Ordinal);
        Assert.Contains("Next steps:\n  cd Example\n  dotnet aronia dev\n", result.Out, StringComparison.Ordinal);
        Assert.Contains("CMS: http://localhost:5180 (admin: http://localhost:5180/admin)", result.Out, StringComparison.Ordinal);
        Assert.Contains("Site: http://localhost:5180 (rendered by the host)", result.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("Front end:", result.Out, StringComparison.Ordinal);
        Assert.Contains("The same command:\n  aronia new Example --frontend razor --storage sqlite",
            result.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("--starter", result.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("--skill", result.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("--cms-port", result.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("warning:", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_same_command_leaves_out_defaults_and_an_output_equal_to_the_name()
    {
        UseFakeDotNet();
        var defaults = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite", "--output", "Example");

        Assert.Equal(0, defaults.ExitCode);
        Assert.Equal("aronia new Example --frontend none --storage sqlite", (string?)defaults.Json["data"]!["command"]);

        var changed = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite", "--starter", "blog",
            "--skill", "false", "--cms-port", "6100", "--web-port", "6101", "--output", "Other");

        Assert.Equal(0, changed.ExitCode);
        Assert.Equal("aronia new Example --frontend none --storage sqlite --starter blog --skill false --cms-port 6100 --web-port 6101 --output Other",
            (string?)changed.Json["data"]!["command"]);
    }

    [Fact]
    public async Task An_agent_gets_the_read_AGENTS_md_step_only_when_the_project_has_that_file()
    {
        _createAgentsFile = true;
        _cli.EnvironmentVariables["ARONIA_AGENT"] = "1";
        UseFakeDotNet();
        var agent = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite", "--yes");
        Assert.Equal(0, agent.ExitCode);
        Assert.Equal("Read AGENTS.md in the new project before you continue.",
            (string?)agent.Json["data"]!["nextSteps"]!.AsArray()[^1]);

        _cli.EnvironmentVariables["ARONIA_AGENT"] = "0";
        var person = await _cli.RunAsync("new", "Second", "--frontend", "none", "--storage", "sqlite", "--yes");
        Assert.Equal(0, person.ExitCode);
        Assert.DoesNotContain(person.Json["data"]!["nextSteps"]!.AsArray(), s => ((string?)s ?? "").Contains("AGENTS.md", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("tanstack", "5181", null)]
    [InlineData("tanstack", null, "5180")]
    [InlineData("astro", "6000", "6000")]
    public async Task Equal_ports_are_refused_when_the_front_end_has_its_own_port(string frontEnd, string? cmsPort, string? webPort)
    {
        UseFakeDotNet();
        var args = new List<string> { "new", "Example", "--frontend", frontEnd, "--storage", "sqlite" };
        if (cmsPort is not null)
        {
            args.Add("--cms-port");
            args.Add(cmsPort);
        }
        if (webPort is not null)
        {
            args.Add("--web-port");
            args.Add(webPort);
        }
        var result = await _cli.RunAsync([.. args]);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("usage", (string?)result.Json["error"]!["code"]);
        Assert.Equal("badInput", (string?)result.Json["error"]!["reason"]);
        Assert.Contains("own port", (string?)result.Json["error"]!["message"], StringComparison.Ordinal);
        Assert.Empty(_calls);
    }

    [Theory]
    [InlineData("razor")]
    [InlineData("none")]
    public async Task Equal_ports_are_allowed_when_the_host_serves_the_site(string frontEnd)
    {
        UseFakeDotNet();
        var result = await _cli.RunAsync("new", "Example", "--frontend", frontEnd, "--storage", "sqlite", "--cms-port", "6000", "--web-port", "6000");

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Equal_ports_are_refused_with_yes_and_the_default_front_end()
    {
        UseFakeDotNet();
        var result = await _cli.RunAsync("new", "Example", "--yes", "--cms-port", "5181", "--web-port", "5181");

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("badInput", (string?)result.Json["error"]!["reason"]);
        Assert.Empty(_calls);
    }

    [Fact]
    public void Values_are_quoted_for_the_shell_a_printed_command_is_pasted_into()
    {
        Assert.Equal("Example", ShellText.Quote("Example"));
        Assert.Equal("'my site'", ShellText.Quote("my site", windows: false));
        Assert.Equal("\"my site\"", ShellText.Quote("my site", windows: true));
        Assert.Equal("-dash", ShellText.Quote("-dash", windows: false));
        Assert.Equal("-dash", ShellText.Quote("-dash", windows: true));
        Assert.Equal("--frontend", ShellText.Quote("--frontend", windows: false));
        Assert.Equal("'it'\\''s'", ShellText.Quote("it's", windows: false));
        Assert.Equal("\"it's\"", ShellText.Quote("it's", windows: true));
        // PowerShell expands $ and a backtick inside double quotes unless each is escaped with a backtick.
        Assert.Equal("\"`$HOME\"", ShellText.Quote("$HOME", windows: true));
        Assert.Equal("\"a``b\"", ShellText.Quote("a`b", windows: true));
        Assert.Equal("\"say `\"hi`\"\"", ShellText.Quote("say \"hi\"", windows: true));
        Assert.Equal("\"`$a``b`\"c\"", ShellText.Quote("$a`b\"c", windows: true));
    }

    [Fact]
    public async Task The_change_directory_step_quotes_a_folder_that_starts_with_a_dash()
    {
        UseFakeDotNet();
        var result = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite", "--output", "-dash");

        Assert.Equal(0, result.ExitCode);
        var step = (string?)result.Json["data"]!["nextSteps"]!.AsArray()[0];
        Assert.Equal(OperatingSystem.IsWindows() ? "cd -dash" : "cd -- -dash", step);
    }

    // ----- choices without a terminal -----

    [Fact]
    public async Task A_missing_choice_without_prompts_is_choicesNeeded_with_every_question()
    {
        UseFakeDotNet();
        var result = await _cli.RunAsync("new");

        Assert.Equal(1, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("usage", (string?)error["code"]);
        Assert.Equal("choicesNeeded", (string?)error["reason"]);
        Assert.Contains("Ask the user", (string?)error["hint"], StringComparison.Ordinal);
        Assert.Null(error["fix"]);
        const string example = "aronia new <name> --frontend <tanstack|astro|razor|none> --storage <postgres|sqlite>";
        Assert.Contains(example, (string?)error["hint"], StringComparison.Ordinal);
        Assert.Equal(example, (string?)error["details"]!["example"]);
        var missing = error["details"]!["missing"]!.AsArray();
        Assert.Equal(new[] { "name", "--frontend", "--storage" }, missing.Select(m => (string?)m!["option"]));
        foreach (var item in missing)
        {
            Assert.False(string.IsNullOrWhiteSpace((string?)item!["question"]));
            Assert.True(item["choices"] is JsonArray);
            Assert.True(item["descriptions"] is JsonObject);
            Assert.True(item.AsObject().ContainsKey("default"));
        }
        Assert.Equal($"{NewCommand.NameQuestion}", (string?)missing[0]!["question"]);
        Assert.Empty(missing[0]!["choices"]!.AsArray());
        Assert.Null(missing[0]!["default"]);
        Assert.Equal(new[] { "tanstack", "astro", "razor", "none" }, missing[1]!["choices"]!.AsArray().Select(c => (string?)c));
        Assert.Equal("TanStack Start: the catch-all route, templates, preview and revalidation.",
            (string?)missing[1]!["descriptions"]!["tanstack"]);
        Assert.Equal("tanstack", (string?)missing[1]!["default"]);
        Assert.Equal(new[] { "postgres", "sqlite" }, missing[2]!["choices"]!.AsArray().Select(c => (string?)c));
        Assert.Equal("postgres", (string?)missing[2]!["default"]);
        Assert.Contains("--yes", (string?)error["hint"], StringComparison.Ordinal);
        var optional = Assert.Single(error["details"]!["optional"]!.AsArray());
        Assert.Equal("--starter", (string?)optional!["option"]);
        Assert.Equal(new[] { "minimal", "blog" }, optional["choices"]!.AsArray().Select(c => (string?)c));
        Assert.Equal("minimal", (string?)optional["default"]);
        Assert.Equal(NewCommand.Starters[1].Description, (string?)optional["descriptions"]!["blog"]);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task Only_the_missing_required_choices_are_listed()
    {
        UseFakeDotNet();
        var result = await _cli.RunAsync("new", "Example", "--frontend", "tanstack");
        Assert.Equal(1, result.ExitCode);
        var error = result.Json["error"]!;
        var missing = error["details"]!["missing"]!.AsArray();
        Assert.Equal("--storage", (string?)Assert.Single(missing)!["option"]);
        Assert.Null(error["fix"]);
        const string example = "aronia new Example --frontend tanstack --storage <postgres|sqlite>";
        Assert.Contains(example, (string?)error["hint"], StringComparison.Ordinal);
        Assert.Equal(example, (string?)error["details"]!["example"]);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task ChoicesNeeded_keeps_the_options_given_and_uses_placeholders_for_the_rest()
    {
        UseFakeDotNet();
        var result = await _cli.RunAsync("new", "Example", "--frontend", "astro", "--output", "App");

        Assert.Equal(1, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("choicesNeeded", (string?)error["reason"]);
        Assert.Null(error["fix"]);
        const string example = "aronia new Example --frontend astro --storage <postgres|sqlite> --output App";
        Assert.Equal(example, (string?)error["details"]!["example"]);
        Assert.Contains(example, (string?)error["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain("--starter", (string?)error["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain("--cms-port", (string?)error["hint"], StringComparison.Ordinal);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task ChoicesNeeded_keeps_every_option_given()
    {
        UseFakeDotNet();
        var result = await _cli.RunAsync("new", "Example", "--starter", "blog", "--skill", "false", "--cms-port", "6000", "--web-port", "6001", "--output", "App");

        Assert.Equal(1, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("choicesNeeded", (string?)error["reason"]);
        const string example = "aronia new Example --frontend <tanstack|astro|razor|none> --storage <postgres|sqlite> --starter blog --skill false --cms-port 6000 --web-port 6001 --output App";
        Assert.Equal(example, (string?)error["details"]!["example"]);
        Assert.Contains(example, (string?)error["hint"], StringComparison.Ordinal);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task ChoicesNeeded_under_the_dotnet_host_uses_the_dnx_form()
    {
        _cli.ProcessPath = "dotnet";
        UseFakeDotNet();
        var result = await _cli.RunAsync("new", "Example", "--starter", "blog");

        Assert.Equal(1, result.ExitCode);
        var example = (string?)result.Json["error"]!["details"]!["example"];
        Assert.Equal($"dnx Aronia.Cli@{CliOutput.Version} -y -- new Example --frontend <tanstack|astro|razor|none> --storage <postgres|sqlite> --starter blog", example);
    }

    [Fact]
    public async Task An_agent_is_never_asked_and_gets_choicesNeeded()
    {
        _cli.EnvironmentVariables["ARONIA_AGENT"] = "1";
        UseFakeDotNet();
        SetKeys(Keys(Type("ShouldNotBeTyped"), [Enter, Enter, Enter, Enter, Enter]));
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("choicesNeeded", result.Error, StringComparison.Ordinal);
        Assert.Contains("Ask the user", result.Error, StringComparison.Ordinal);
        Assert.Contains("aronia new <name> --frontend <tanstack|astro|razor|none> --storage <postgres|sqlite>",
            result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("--yes", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("fix:", result.Error, StringComparison.Ordinal);
        Assert.Equal("", result.Out);
        Assert.Equal(0, _keyReads);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task Json_output_turns_prompts_off_even_on_a_terminal()
    {
        UseFakeDotNet();
        SetKeys(Keys(Type("ShouldNotBeTyped"), [Enter, Enter, Enter, Enter, Enter]));
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new", "--json");

        Assert.Equal(1, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("choicesNeeded", (string?)error["reason"]);
        Assert.Equal(0, _keyReads);
        Assert.Empty(_calls);
    }

    // ----- interactive prompts -----

    private KeyStroke[] AllAnswers(string name, char frontEndDigit = '1', char storageDigit = '1', char starterDigit = '1', char skillDigit = '1', char devDigit = '2') =>
        Keys(
            Type(name), [Enter],
            [KeyStroke.Ch(frontEndDigit), Enter],
            [KeyStroke.Ch(storageDigit), Enter],
            [KeyStroke.Ch(starterDigit), Enter],
            [KeyStroke.Ch(skillDigit), Enter],
            [KeyStroke.Ch(devDigit), Enter]);

    [Fact]
    public async Task Interactive_prompts_ask_every_question_and_collapse_each_to_one_line()
    {
        UseFakeDotNet();
        SetKeys(AllAnswers("Demo", frontEndDigit: '2', storageDigit: '2', starterDigit: '2', skillDigit: '2'));
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("Demo", ChoiceOf(result, "name"));
        Assert.Equal("astro", ChoiceOf(result, "frontend"));
        Assert.Equal("sqlite", ChoiceOf(result, "storage"));
        Assert.Equal("blog", ChoiceOf(result, "starter"));
        Assert.Equal("false", ChoiceOf(result, "skill"));
        foreach (var question in new[] { NewCommand.NameQuestion, NewCommand.FrontEndQuestion, NewCommand.StorageQuestion, NewCommand.StarterQuestion, NewCommand.SkillQuestion, NewCommand.StartDevQuestion })
        {
            Assert.Contains(question, result.Error, StringComparison.Ordinal);
        }
        var plain = StripAnsi(result.Error);
        Assert.Contains($"? {NewCommand.NameQuestion} Demo", plain, StringComparison.Ordinal);
        Assert.Contains($"? {NewCommand.FrontEndQuestion} astro", plain, StringComparison.Ordinal);
        Assert.Contains($"? {NewCommand.StorageQuestion} sqlite", plain, StringComparison.Ordinal);
        Assert.Contains($"? {NewCommand.StarterQuestion} blog", plain, StringComparison.Ordinal);
        Assert.Contains($"? {NewCommand.SkillQuestion} no", plain, StringComparison.Ordinal);
        Assert.Contains($"? {NewCommand.StartDevQuestion} no", plain, StringComparison.Ordinal);
        Assert.Empty(_inheritedCalls);
    }

    [Fact]
    public async Task Options_given_skip_their_questions()
    {
        UseFakeDotNet();
        SetKeys(Keys(
            Type("Demo"), [Enter],
            [Enter], // starter: default minimal
            [Enter], // skill: default yes
            [KeyStroke.Ch('2'), Enter])); // no dev
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new", "--frontend", "razor", "--storage", "postgres", "--output", "Demo");

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain(NewCommand.FrontEndQuestion, result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(NewCommand.StorageQuestion, result.Error, StringComparison.Ordinal);
        Assert.Contains(NewCommand.NameQuestion, result.Error, StringComparison.Ordinal);
        Assert.Contains(NewCommand.StarterQuestion, result.Error, StringComparison.Ordinal);
        Assert.Contains(NewCommand.SkillQuestion, result.Error, StringComparison.Ordinal);
        Assert.Equal("razor", ChoiceOf(result, "frontend"));
        Assert.Equal("postgres", ChoiceOf(result, "storage"));
        Assert.Equal("minimal", ChoiceOf(result, "starter"));
        Assert.Equal("true", ChoiceOf(result, "skill"));
    }

    [Fact]
    public async Task Arrow_keys_j_k_and_digits_move_the_selection_and_Enter_chooses()
    {
        UseFakeDotNet();
        SetKeys(Keys(
            Type("Demo"), [Enter],
            // tanstack -> Down(astro) -> Down(razor) -> Up(astro) -> k(tanstack) -> '4'(none) -> j(tanstack) -> Enter
            [Down, Down, Up, KeyStroke.Ch('k'), KeyStroke.Ch('4'), KeyStroke.Ch('j'), Enter],
            [Enter], [Enter], [Enter],
            [KeyStroke.Ch('2'), Enter]));
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("tanstack", ChoiceOf(result, "frontend"));
    }

    [Fact]
    public async Task Backspace_edits_the_name_and_Enter_accepts_it()
    {
        UseFakeDotNet();
        SetKeys(Keys(
            Type("Demx"), [Backspace, KeyStroke.Ch('o'), Enter],
            [Enter], [Enter], [Enter], [Enter],
            [KeyStroke.Ch('2'), Enter]));
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("Demo", ChoiceOf(result, "name"));
    }

    [Fact]
    public async Task An_invalid_name_while_typing_shows_why_and_prefills_a_valid_suggestion()
    {
        UseFakeDotNet();
        SetKeys(Keys(
            Type("my-site"), [Enter],
            [Enter], // accept the prefilled MySite
            [Enter], [Enter], [Enter], [Enter],
            [KeyStroke.Ch('2'), Enter]));
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("MySite", ChoiceOf(result, "name"));
        Assert.Contains("my-site", StripAnsi(result.Error), StringComparison.Ordinal);
        Assert.Contains("can use only the letters A to Z, digits and underscores", StripAnsi(result.Error), StringComparison.Ordinal);
        Assert.Contains($"? {NewCommand.NameQuestion} MySite", StripAnsi(result.Error), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ctrl_U_clears_the_name_and_Ctrl_W_deletes_the_last_word()
    {
        UseFakeDotNet();
        SetKeys(Keys(
            Type("Junk"), [ClearLine],
            Type("Demo Extra"), [DeleteWord, Backspace], [Enter],
            [Enter], [Enter], [Enter], [Enter],
            [KeyStroke.Ch('2'), Enter]));
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("Demo", ChoiceOf(result, "name"));
    }

    [Fact]
    public async Task Backspace_deletes_a_full_surrogate_pair()
    {
        UseFakeDotNet();
        SetKeys(Keys(
            Type("Demo😀"), [Backspace, Enter],
            [Enter, Enter, Enter, Enter],
            [KeyStroke.Ch('2'), Enter]));
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("Demo", ChoiceOf(result, "name"));
    }

    [Fact]
    public async Task Terminal_control_characters_in_a_given_name_are_written_out()
    {
        UseFakeDotNet();
        SetKeys(Keys(
            [Enter],
            [Enter, Enter],
            [KeyStroke.Ch('2'), Enter]));
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new", "Demo\x1b[2J", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("Demo2J", ChoiceOf(result, "name"));
        Assert.DoesNotContain("\x1b[2J", result.Error, StringComparison.Ordinal);
        Assert.Contains("\\u001b[2J", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_terminal_that_cannot_enter_key_mode_falls_back_to_the_numbered_list()
    {
        UseFakeDotNet();
        _cli.EnterKeyMode = () => null;
        SetKeys(Type("ShouldNotBeRead"));
        var result = await _cli.RunInteractiveAsync(new StringReader("Demo\n2\nsqlite\n\nno\nno\n"), "new");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("astro", ChoiceOf(result, "frontend"));
        Assert.Contains("1) tanstack", result.Error, StringComparison.Ordinal);
        Assert.Equal(0, _keyReads);
    }

    [Fact]
    public async Task An_existing_folder_is_refused_before_the_remaining_questions()
    {
        UseFakeDotNet();
        _cli.Write("Taken/keep.txt", "keep");

        var given = await _cli.RunInteractiveAsync(new StringReader(""), "new", "Taken");
        Assert.Equal(5, given.ExitCode);
        Assert.Contains("already exists and isn't empty", given.Error, StringComparison.Ordinal);
        Assert.Equal(0, _keyReads);

        SetKeys(Keys(Type("Taken"), [Enter]));
        var typed = await _cli.RunInteractiveAsync(new StringReader(""), "new");
        Assert.Equal(5, typed.ExitCode);
        Assert.Equal("Taken".Length + 1, _keyReads);
        Assert.DoesNotContain(NewCommand.FrontEndQuestion, StripAnsi(typed.Error), StringComparison.Ordinal);

        Assert.Equal("keep", _cli.Read("Taken/keep.txt"));
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task An_invalid_name_given_as_an_option_is_prefilled_on_a_terminal()
    {
        UseFakeDotNet();
        SetKeys(Keys(
            [Enter], // accept the prefilled MySite
            [Enter], // starter: default minimal
            [Enter], // skill: default yes
            [KeyStroke.Ch('2'), Enter])); // no dev
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new", "my-site", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("MySite", ChoiceOf(result, "name"));
        Assert.Contains("my-site", StripAnsi(result.Error), StringComparison.Ordinal);
        Assert.Contains($"? {NewCommand.NameQuestion} MySite", StripAnsi(result.Error), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_conditional_template_clash_is_reasked_with_a_suggestion_after_choices()
    {
        UseFakeDotNet();
        SetKeys(Keys(
            Type("Post"), [Enter],
            [KeyStroke.Ch('4'), Enter], // frontend none
            [KeyStroke.Ch('2'), Enter], // storage sqlite
            [KeyStroke.Ch('2'), Enter], // starter blog
            [Enter], // skill: default yes
            [Enter], // accept the prefilled PostSite
            [KeyStroke.Ch('2'), Enter])); // no dev
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("PostSite", ChoiceOf(result, "name"));
        Assert.Contains("Post", StripAnsi(result.Error), StringComparison.Ordinal);
        Assert.Contains($"? {NewCommand.NameQuestion} PostSite", StripAnsi(result.Error), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ctrl_C_restores_the_cursor_exits_130_and_creates_nothing()
    {
        UseFakeDotNet();
        SetKeys(Keys(Type("Demo"), [Enter], [Down, Cancel]));
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new");

        Assert.Equal(130, result.ExitCode);
        Assert.Equal("", result.Out);
        Assert.Contains("\x1b[?25l", result.Error, StringComparison.Ordinal);
        Assert.Contains("\x1b[?25h", result.Error, StringComparison.Ordinal);
        Assert.Contains("cancelled", result.Error, StringComparison.Ordinal);
        Assert.Empty(_calls);
        Assert.False(Directory.Exists(Path.Combine(_cli.Directory, "Demo")));
    }

    [Fact]
    public async Task Ctrl_C_while_typing_the_name_creates_nothing()
    {
        UseFakeDotNet();
        SetKeys(Keys(Type("De"), [Cancel]));
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new");

        Assert.Equal(130, result.ExitCode);
        Assert.Empty(_calls);
        Assert.Empty(Directory.EnumerateDirectories(_cli.Directory));
    }

    [Fact]
    public async Task Terminal_dumb_falls_back_to_a_numbered_list_and_a_typed_line()
    {
        _cli.EnvironmentVariables["TERM"] = "dumb";
        UseFakeDotNet();
        SetKeys(Type("unused"));
        var result = await _cli.RunInteractiveAsync(new StringReader("Demo\n2\nsqlite\n\nno\nno\n"), "new");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("astro", ChoiceOf(result, "frontend"));
        Assert.Equal("sqlite", ChoiceOf(result, "storage"));
        Assert.Equal("minimal", ChoiceOf(result, "starter"));
        Assert.Equal("false", ChoiceOf(result, "skill"));
        Assert.Contains("1) tanstack", result.Error, StringComparison.Ordinal);
        Assert.Contains("Choose 1-4", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("\x1b[?25l", result.Error, StringComparison.Ordinal);
        Assert.Equal(0, _keyReads);
    }

    [Fact]
    public async Task The_typed_line_fallback_asks_again_after_an_unknown_answer()
    {
        _cli.EnvironmentVariables["TERM"] = "dumb";
        UseFakeDotNet();
        var result = await _cli.RunInteractiveAsync(new StringReader("Demo\nwrong\n3\n1\n1\nyes\nno\n"), "new");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Please enter a number from 1 to 4", result.Error, StringComparison.Ordinal);
        Assert.Equal("razor", ChoiceOf(result, "frontend"));
        Assert.Equal("postgres", ChoiceOf(result, "storage"));
        Assert.Equal("minimal", ChoiceOf(result, "starter"));
        Assert.Equal("true", ChoiceOf(result, "skill"));
    }

    [Fact]
    public async Task No_color_turns_color_off_and_the_markers_still_show_the_selection()
    {
        UseFakeDotNet();
        _cli.EnvironmentVariables["NO_COLOR"] = "1";
        SetKeys(AllAnswers("Demo"));
        var plain = await _cli.RunInteractiveAsync(new StringReader(""), "new", "--output", "Plain");

        Assert.Equal(0, plain.ExitCode);
        Assert.DoesNotMatch("\x1b\\[[0-9;]*m", plain.Error);
        Assert.Contains("> 1) tanstack", StripAnsi(plain.Error), StringComparison.Ordinal);

        _cli.EnvironmentVariables["NO_COLOR"] = null;
        SetKeys(AllAnswers("Demo"));
        var colored = await _cli.RunInteractiveAsync(new StringReader(""), "new", "--output", "Colored");
        Assert.Equal(0, colored.ExitCode);
        Assert.Matches("\x1b\\[[0-9;]*m", colored.Error);
    }

    [Fact]
    public async Task A_narrow_terminal_wraps_prompt_lines_to_its_width()
    {
        UseFakeDotNet();
        // Install the template first so the install note isn't part of the prompt output.
        Assert.Equal(0, (await _cli.RunAsync("new", "First", "--frontend", "none", "--storage", "sqlite")).ExitCode);
        _cli.TerminalWidth = () => 24;
        SetKeys(AllAnswers("Demo"));
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new");

        Assert.Equal(0, result.ExitCode);
        var lines = StripAnsi(result.Error).Replace("\r", "", StringComparison.Ordinal).Split('\n').ToList();
        // One column short of the terminal width, so a full row never wraps on Windows.
        Assert.All(lines, line => Assert.True(line.Length <= 23, $"'{line}' is {line.Length} columns, not 23 or fewer."));
        Assert.Contains(lines, line => line.Contains("tanstack", StringComparison.Ordinal));
    }

    // ----- validation -----

    [Theory]
    [InlineData("my-site", "tanstack", "minimal", "MySite")]
    [InlineData("My Site", "tanstack", "minimal", "MySite")]
    [InlineData("acme.my-site", "tanstack", "minimal", "Acme.MySite")]
    [InlineData("123go", "tanstack", "minimal", "_123go")]
    [InlineData("Page", "tanstack", "minimal", "PageSite")]
    [InlineData("Acme.Page", "tanstack", "minimal", "Acme.PageSite")]
    [InlineData("Page.Acme", "tanstack", "minimal", "PageSite.Acme")]
    [InlineData("Post", "none", "blog", "PostSite")]
    [InlineData("App", "razor", "minimal", "AppSite")]
    [InlineData("App.Page", "razor", "minimal", "AppSite.PageSite")]
    [InlineData("Layouts", "razor", "minimal", "LayoutsSite")]
    [InlineData("Acme.Aronia", "razor", "minimal", "Acme.AroniaSite")]
    [InlineData("Acme.Microsoft", "razor", "minimal", "Acme.MicrosoftSite")]
    [InlineData("Acme.System", "razor", "blog", "Acme.SystemSite")]
    [InlineData("_", "razor", "minimal", "Example")]
    [InlineData("con", "tanstack", "minimal", "ConSite")]
    public void Suggested_names_are_derived_from_the_input_and_pass_validation(string input, string frontEnd, string starter, string expected)
    {
        var suggestion = NewCommand.SuggestName(input, frontEnd, starter);

        Assert.Equal(expected, suggestion);
        Assert.Null(NewCommand.ValidateNameSyntax(suggestion));
        Assert.Null(NewCommand.NameProblem(suggestion, frontEnd, starter));
    }

    [Fact]
    public void Every_suggested_name_passes_validation_for_every_front_end_and_starter()
    {
        var inputs = new[] { "my-site", "My Site", "acme.my-site", "123go", "Page", "Acme.Page", "Post", "App", "App.Page", "Layouts", "Acme.Aronia", "Acme.Microsoft", "Acme.System", "_", "con", "Ærø", "..." };
        foreach (var input in inputs)
        {
            foreach (var frontEnd in NewCommand.FrontEnds.Select(c => c.Value))
            {
                foreach (var starter in NewCommand.Starters.Select(c => c.Value))
                {
                    var suggestion = NewCommand.SuggestName(input, frontEnd, starter);
                    Assert.True(NewCommand.ValidateNameSyntax(suggestion) is null,
                        $"SuggestName('{input}', '{frontEnd}', '{starter}') gave '{suggestion}', which is not valid syntax.");
                    Assert.True(NewCommand.NameProblem(suggestion, frontEnd, starter) is null,
                        $"SuggestName('{input}', '{frontEnd}', '{starter}') gave '{suggestion}', which clashes with the template.");
                }
            }
        }
    }

    [Fact]
    public void Control_U_and_control_W_map_to_clear_line_and_delete_word()
    {
        var clear = new ConsoleKeyInfo('\u0015', ConsoleKey.U, false, false, true);
        var deleteWord = new ConsoleKeyInfo('\u0017', ConsoleKey.W, false, false, true);

        Assert.Equal(PromptKey.ClearLine, TerminalConfig.Convert(clear).Key);
        Assert.Equal(PromptKey.DeleteWord, TerminalConfig.Convert(deleteWord).Key);
    }

    [Fact]
    public async Task An_invalid_name_suggests_a_valid_name_and_gives_a_fix_when_choices_were_given()
    {
        UseFakeDotNet();
        var withOptions = await _cli.RunAsync("new", "my-site", "--frontend", "astro", "--storage", "sqlite");

        Assert.Equal(1, withOptions.ExitCode);
        var error = withOptions.Json["error"]!;
        Assert.Equal("invalidName", (string?)error["reason"]);
        Assert.Contains("MySite", (string?)error["hint"], StringComparison.Ordinal);
        Assert.Equal("aronia new MySite --frontend astro --storage sqlite", (string?)error["fix"]!["command"]);
        Assert.Empty(_calls);

        var withoutOptions = await _cli.RunAsync("new", "my-site");

        Assert.Equal(1, withoutOptions.ExitCode);
        var hintOnly = withoutOptions.Json["error"]!;
        Assert.Null(hintOnly["fix"]);
        Assert.Contains("MySite", (string?)hintOnly["hint"], StringComparison.Ordinal);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task A_name_with_letters_outside_A_to_Z_is_refused_with_that_reason()
    {
        UseFakeDotNet();
        var result = await _cli.RunAsync("new", "æøå site", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(1, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("invalidName", (string?)error["reason"]);
        Assert.Contains("only the letters A to Z work", (string?)error["message"], StringComparison.Ordinal);
        Assert.DoesNotContain("must start with a letter or an underscore", (string?)error["message"], StringComparison.Ordinal);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task A_template_name_clash_suggests_a_site_suffixed_name_and_gives_a_fix_when_choices_were_given()
    {
        UseFakeDotNet();
        var clash = await _cli.RunAsync("new", "Page", "--frontend", "tanstack", "--storage", "postgres");

        Assert.Equal(1, clash.ExitCode);
        var error = clash.Json["error"]!;
        Assert.Equal("invalidName", (string?)error["reason"]);
        Assert.Contains("PageSite", (string?)error["hint"], StringComparison.Ordinal);
        Assert.Equal("aronia new PageSite --frontend tanstack --storage postgres", (string?)error["fix"]!["command"]);
        Assert.DoesNotContain("The name 'Page' includes 'Page'", (string?)error["message"], StringComparison.Ordinal);
        Assert.Contains("it includes 'Page'", (string?)error["message"], StringComparison.Ordinal);

        var yes = await _cli.RunAsync("new", "Page", "--yes");

        Assert.Equal(1, yes.ExitCode);
        Assert.Null(yes.Json["error"]!["fix"]);
        Assert.Contains("PageSite", (string?)yes.Json["error"]!["hint"], StringComparison.Ordinal);
        Assert.Empty(_calls);
    }

    [Theory]
    [InlineData("My-App")]
    [InlineData("1App")]
    [InlineData("123")]
    [InlineData("my app")]
    [InlineData("class")]
    [InlineData("namespace")]
    [InlineData("Acme..Site")]
    [InlineData(".Example")]
    [InlineData("Example.")]
    [InlineData("Ærø")]
    [InlineData("Page")]
    [InlineData("Acme.Page")]
    [InlineData("MainSite")]
    [InlineData("StarterModel")]
    [InlineData("Program")]
    [InlineData("con")]
    public async Task A_name_that_would_not_build_is_refused_before_anything_runs(string name)
    {
        UseFakeDotNet();
        var result = await _cli.RunAsync("new", name, "--frontend", "tanstack", "--storage", "sqlite");

        Assert.Equal(1, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("usage", (string?)error["code"]);
        Assert.Equal("invalidName", (string?)error["reason"]);
        Assert.Contains(name, (string?)error["message"], StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace((string?)error["hint"]));
        Assert.Empty(_calls);
        Assert.False(Directory.Exists(Path.Combine(_cli.Directory, name)));
    }

    [Theory]
    [InlineData("Post")]
    [InlineData("Category")]
    [InlineData("FrontPage")]
    [InlineData("Tag")]
    public async Task Blog_model_names_are_refused_only_with_the_blog_starter(string name)
    {
        UseFakeDotNet();
        var minimal = await _cli.RunAsync("new", name, "--frontend", "none", "--storage", "sqlite", "--starter", "minimal");
        Assert.Equal(0, minimal.ExitCode);

        var blog = await _cli.RunAsync("new", name, "--frontend", "none", "--storage", "sqlite", "--starter", "blog", "--output", "blog-" + name);
        Assert.Equal(1, blog.ExitCode);
        Assert.Equal("invalidName", (string?)blog.Json["error"]!["reason"]);
    }

    [Theory]
    [InlineData("MainLayout")]
    [InlineData("NotFoundPage")]
    [InlineData("App")]
    [InlineData("Layouts")]
    [InlineData("Acme.App")]
    [InlineData("Acme.Aronia")]
    [InlineData("Acme.Microsoft")]
    [InlineData("_")]
    public async Task Razor_names_are_refused_only_with_the_razor_front_end(string name)
    {
        UseFakeDotNet();
        var tanstack = await _cli.RunAsync("new", name, "--frontend", "tanstack", "--storage", "sqlite");
        Assert.Equal(0, tanstack.ExitCode);

        var razor = await _cli.RunAsync("new", name, "--frontend", "razor", "--storage", "sqlite", "--output", "razor-" + name);
        Assert.Equal(1, razor.ExitCode);
        Assert.Equal("invalidName", (string?)razor.Json["error"]!["reason"]);
    }

    [Fact]
    public async Task System_after_the_first_part_is_refused_only_for_the_blog_with_razor()
    {
        UseFakeDotNet();
        var minimal = await _cli.RunAsync("new", "Acme.System", "--frontend", "razor", "--storage", "sqlite", "--starter", "minimal");
        Assert.Equal(0, minimal.ExitCode);

        var blog = await _cli.RunAsync("new", "Acme.System", "--frontend", "razor", "--storage", "sqlite", "--starter", "blog", "--output", "other");
        Assert.Equal(1, blog.ExitCode);
        Assert.Equal("invalidName", (string?)blog.Json["error"]!["reason"]);
        Assert.Contains("Acme.SystemSite", (string?)blog.Json["error"]!["hint"], StringComparison.Ordinal);

        var tanstack = await _cli.RunAsync("new", "Acme.System", "--frontend", "tanstack", "--storage", "sqlite", "--starter", "blog", "--output", "third");
        Assert.Equal(0, tanstack.ExitCode);
    }

    [Theory]
    [InlineData("Example")]
    [InlineData("Acme.Site")]
    [InlineData("My_Site")]
    [InlineData("Acme2")]
    [InlineData("_Example")]
    [InlineData("Aronia")]
    [InlineData("Aronia.Core")]
    [InlineData("System")]
    [InlineData("Microsoft")]
    [InlineData("page")]
    [InlineData("Acme.Program")]
    public async Task A_name_that_does_not_clash_is_accepted(string name)
    {
        UseFakeDotNet();
        var result = await _cli.RunAsync("new", name, "--frontend", "none", "--storage", "sqlite", "--output", "out/" + name.Replace('.', '_'));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(name, (string?)result.Json["data"]!["name"]);
    }

    [Fact]
    public async Task The_target_folder_must_be_missing_or_empty_and_never_loses_files()
    {
        UseFakeDotNet();
        _cli.Write("Example/keep.txt", "my notes");

        var nonEmpty = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite");
        Assert.Equal(5, nonEmpty.ExitCode);
        Assert.Equal("conflict", (string?)nonEmpty.Json["error"]!["code"]);
        Assert.Equal("targetNotEmpty", (string?)nonEmpty.Json["error"]!["reason"]);
        Assert.Equal("my notes", _cli.Read("Example/keep.txt"));
        Assert.Empty(_calls);

        _cli.Write("ExampleFile", "my file");
        var file = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite", "--output", "ExampleFile");
        Assert.Equal(5, file.ExitCode);
        Assert.Equal("targetExists", (string?)file.Json["error"]!["reason"]);
        Assert.Equal("my file", _cli.Read("ExampleFile"));
        Assert.Empty(_calls);

        Directory.CreateDirectory(Path.Combine(_cli.Directory, "Empty"));
        var empty = await _cli.RunAsync("new", "Empty", "--frontend", "none", "--storage", "sqlite");
        Assert.Equal(0, empty.ExitCode);
        Assert.Equal(Path.Combine(_cli.Directory, "Empty"), (string?)empty.Json["data"]!["path"]);
    }

    [Theory]
    [InlineData("--frontend", "svelte")]
    [InlineData("--storage", "mysql")]
    [InlineData("--starter", "docs")]
    [InlineData("--skill", "maybe")]
    [InlineData("--cms-port", "0")]
    [InlineData("--web-port", "70000")]
    public async Task An_unknown_option_value_is_a_usage_problem_before_anything_runs(string option, string value)
    {
        UseFakeDotNet();
        string[] args = option switch
        {
            "--frontend" => ["new", "Example", "--frontend", value, "--storage", "sqlite"],
            "--storage" => ["new", "Example", "--frontend", "tanstack", "--storage", value],
            _ => ["new", "Example", option, value, "--frontend", "tanstack", "--storage", "sqlite"],
        };
        var result = await _cli.RunAsync(args);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("badInput", (string?)result.Json["error"]!["reason"]);
        Assert.Empty(_calls);
    }

    // ----- child processes -----

    [Fact]
    public async Task Missing_dotnet_says_what_to_install()
    {
        UseFakeDotNet(command => command.Arguments is ["--version"]
            ? new ProcessResult(ChildProcess.NotFound, "", "dotnet: command not found")
            : null);
        var result = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(2, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("not_found", (string?)error["code"]);
        Assert.Equal("dotnetNotFound", (string?)error["reason"]);
        Assert.Contains("https://dotnet.microsoft.com/download/dotnet/10.0", (string?)error["hint"], StringComparison.Ordinal);
        Assert.Single(_calls);
    }

    [Fact]
    public async Task An_old_dotnet_says_what_to_install()
    {
        _versionOutput = "9.0.200";
        UseFakeDotNet();
        var result = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(1, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("usage", (string?)error["code"]);
        Assert.Equal("dotnetTooOld", (string?)error["reason"]);
        Assert.Contains("9.0.200", (string?)error["message"], StringComparison.Ordinal);
        Assert.Contains(".NET 10", (string?)error["message"], StringComparison.Ordinal);
        Assert.Contains("https://dotnet.microsoft.com/download/dotnet/10.0", (string?)error["hint"], StringComparison.Ordinal);
        Assert.Single(_calls);
    }

    [Fact]
    public async Task A_failed_template_install_is_unavailable_with_dotnets_message_in_details()
    {
        UseFakeDotNet(command => command.Arguments.Count >= 2 && command.Arguments[0] == "new" && command.Arguments[1] == "install"
            ? new ProcessResult(1, "", "Unable to find package Aronia.Templates with version (>= 0.1.0).\n")
            : null);
        var result = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(4, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("unavailable", (string?)error["code"]);
        Assert.Equal("templateInstallFailed", (string?)error["reason"]);
        Assert.Contains("Aronia.Templates", (string?)error["message"], StringComparison.Ordinal);
        Assert.Contains("Unable to find package Aronia.Templates", (string?)error["details"]!["output"], StringComparison.Ordinal);
        Assert.Equal(1, (int?)error["details"]!["exitCode"]);
        Assert.False(Directory.Exists(HivePath));
        Assert.Equal(2, _calls.Count);
        Assert.False(Directory.Exists(Path.Combine(_cli.Directory, "Example")));
    }

    [Fact]
    public async Task A_failed_generation_leaves_the_folder_and_reports_dotnets_output()
    {
        UseFakeDotNet(command =>
        {
            if (command.Arguments.Count >= 2 && command.Arguments[0] == "new" && command.Arguments[1] == "aronia")
            {
                var target = ArgumentAfter(command.Arguments, "--output")!;
                Directory.CreateDirectory(target);
                File.WriteAllText(Path.Combine(target, "partial.txt"), "written by the failed run");
                return new ProcessResult(1, "", "The template failed.\n");
            }
            return null;
        });
        var result = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(1, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("internal", (string?)error["code"]);
        Assert.Equal("projectCreationFailed", (string?)error["reason"]);
        Assert.Contains("The template failed.", (string?)error["details"]!["output"], StringComparison.Ordinal);
        Assert.Equal("written by the failed run", _cli.Read("Example/partial.txt"));
        Assert.True(Directory.Exists(HivePath), "The hive folder was removed while another run may use it.");
        Assert.False(File.Exists(Path.Combine(HivePath, TemplateHive.MarkerFileName)), "The completed marker stayed after the failed creation.");
        Assert.DoesNotContain(_calls, c => c.Arguments is ["tool", "restore"]);
    }

    [Fact]
    public async Task A_failed_tool_restore_is_a_warning_and_the_command_still_succeeds()
    {
        UseFakeDotNet(command => command.Arguments is ["tool", "restore"]
            ? new ProcessResult(1, "", "Unable to find tool manifest.\n")
            : null);
        var result = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite", "--text");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("warning: dotnet tool restore failed", result.Error, StringComparison.Ordinal);
        Assert.Contains("dotnet tool restore", result.Error, StringComparison.Ordinal);
        Assert.Contains("Unable to find tool manifest.", result.Error, StringComparison.Ordinal);
        Assert.Contains("Created Example in", result.Out, StringComparison.Ordinal);

        // In JSON it is meta.warnings.
        var second = await _cli.RunAsync("new", "Second", "--frontend", "none", "--storage", "sqlite");
        Assert.Equal(0, second.ExitCode);
        var warning = Assert.Single(second.Json["meta"]!["warnings"]!.AsArray());
        Assert.Contains("dotnet tool restore failed in", (string?)warning, StringComparison.Ordinal);
        Assert.Contains("Run `dotnet tool restore` there.", (string?)warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_old_dotnet_hint_names_global_json()
    {
        _versionOutput = "9.0.200";
        UseFakeDotNet();
        var result = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("global.json", (string?)result.Json["error"]!["hint"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_dotnet_version_check_hint_names_global_json_and_shows_the_output()
    {
        UseFakeDotNet(command => command.Arguments is ["--version"]
            ? new ProcessResult(1, "", "A compatible .NET SDK was not found. global.json pins 8.0.100.\n")
            : null);
        var result = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(1, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("dotnetUnavailable", (string?)error["reason"]);
        Assert.Contains("global.json", (string?)error["hint"], StringComparison.Ordinal);
        Assert.Contains("global.json pins 8.0.100", (string?)error["details"]!["output"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_sdk_check_the_template_install_and_dotnet_new_run_in_the_targets_nearest_existing_folder()
    {
        UseFakeDotNet();
        var pinned = Path.Combine(_cli.Directory, "pinned");
        Directory.CreateDirectory(pinned);

        var nested = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite", "--output", "pinned/missing/Site");
        Assert.Equal(0, nested.ExitCode);
        var nestedTarget = Path.Combine(pinned, "missing", "Site");
        Assert.Equal(pinned, _calls.Single(c => c.Arguments is ["--version"]).WorkingDirectory);
        Assert.Equal(pinned, _calls.Single(c => c.Arguments.Count >= 2 && c.Arguments[0] == "new" && c.Arguments[1] == "install").WorkingDirectory);
        Assert.Equal(pinned, _calls.Single(c => c.Arguments.Count >= 2 && c.Arguments[0] == "new" && c.Arguments[1] == "aronia").WorkingDirectory);
        Assert.Equal(nestedTarget, _calls.Single(c => c.Arguments is ["tool", "restore"]).WorkingDirectory);

        _calls.Clear();
        var empty = Path.Combine(_cli.Directory, "empty");
        Directory.CreateDirectory(empty);
        var existing = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite", "--output", "empty");
        Assert.Equal(0, existing.ExitCode);
        Assert.All(_calls, call => Assert.Equal(empty, call.WorkingDirectory));
    }

    [Fact]
    public async Task An_unsuitable_global_json_at_the_creation_folder_gives_the_hint_and_keeps_the_hive()
    {
        var pinned = Path.Combine(_cli.Directory, "pinned");
        Directory.CreateDirectory(pinned);
        UseFakeDotNet(command => command.Arguments is ["--version"] && command.WorkingDirectory == pinned
            ? new ProcessResult(1, "", "A compatible .NET SDK was not found. global.json pins 8.0.100.\n")
            : null);
        var first = await _cli.RunAsync("new", "Good", "--frontend", "none", "--storage", "sqlite");
        Assert.Equal(0, first.ExitCode);
        Assert.True(File.Exists(Path.Combine(HivePath, TemplateHive.MarkerFileName)));
        var installs = _calls.Count(c => c.Arguments.Count >= 2 && c.Arguments[0] == "new" && c.Arguments[1] == "install");

        var result = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite", "--output", "pinned/Site");

        Assert.Equal(1, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("dotnetUnavailable", (string?)error["reason"]);
        Assert.Contains("global.json", (string?)error["hint"], StringComparison.Ordinal);
        Assert.Contains("global.json pins 8.0.100", (string?)error["details"]!["output"], StringComparison.Ordinal);
        Assert.Equal(installs, _calls.Count(c => c.Arguments.Count >= 2 && c.Arguments[0] == "new" && c.Arguments[1] == "install"));
        Assert.True(File.Exists(Path.Combine(HivePath, TemplateHive.MarkerFileName)), "The hive was marked for reinstall by a global.json failure.");
        Assert.DoesNotContain(_calls, c => c.Arguments.Count >= 2 && c.Arguments[0] == "new" && c.Arguments[1] == "aronia" && c.WorkingDirectory == pinned);
    }

    [Fact]
    public async Task Ctrl_C_while_the_template_creates_the_project_says_the_folder_is_incomplete()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        UseFakeDotNet();
        _cli.RunProcess = async (command, cancellationToken) =>
        {
            lock (_calls)
            {
                _calls.Add(command);
            }
            if (command.Arguments.Count >= 2 && command.Arguments[0] == "new" && command.Arguments[1] == "aronia")
            {
                var target = ArgumentAfter(command.Arguments, "--output")!;
                Directory.CreateDirectory(target);
                await File.WriteAllTextAsync(Path.Combine(target, "partial.txt"), "half written", cancellationToken);
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            if (command.Arguments is ["--version"])
            {
                return new ProcessResult(0, "10.0.116\n", "");
            }
            if (command.Arguments.Count >= 2 && command.Arguments[0] == "new" && command.Arguments[1] == "install")
            {
                return new ProcessResult(0, "installed\n", "");
            }
            return new ProcessResult(0, "", "");
        };
        var run = _cli.RunAsync(stop.Token, "new", "Example", "--frontend", "none", "--storage", "sqlite");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        await stop.CancelAsync();

        var result = await run;
        Assert.Equal(130, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("cancelled", (string?)error["code"]);
        Assert.Contains("Example", (string?)error["message"], StringComparison.Ordinal);
        Assert.Contains("incomplete", (string?)error["message"], StringComparison.Ordinal);
        Assert.Equal("half written", _cli.Read("Example/partial.txt"));
        Assert.DoesNotContain(_calls, c => c.Arguments is ["tool", "restore"]);
    }

    [Theory]
    [InlineData(130)]
    [InlineData(143)]
    public async Task An_interrupted_dotnet_new_is_a_cancellation_and_keeps_the_folder_and_hive_marker(int exitCode)
    {
        UseFakeDotNet(command =>
        {
            if (command.Arguments.Count >= 2 && command.Arguments[0] == "new" && command.Arguments[1] == "aronia")
            {
                var target = ArgumentAfter(command.Arguments, "--output")!;
                Directory.CreateDirectory(target);
                File.WriteAllText(Path.Combine(target, "partial.txt"), "half written");
                return new ProcessResult(exitCode, "", "");
            }
            return null;
        });

        var result = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(130, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("cancelled", (string?)error["code"]);
        Assert.Equal("cancelled", (string?)error["reason"]);
        Assert.Contains("Example", (string?)error["message"], StringComparison.Ordinal);
        Assert.Contains("incomplete", (string?)error["message"], StringComparison.Ordinal);
        Assert.Equal("half written", _cli.Read("Example/partial.txt"));
        Assert.True(File.Exists(Path.Combine(HivePath, TemplateHive.MarkerFileName)), "The completed hive marker was removed on an interrupt.");
        Assert.DoesNotContain(_calls, c => c.Arguments is ["tool", "restore"]);
    }

    [Fact]
    public async Task An_interrupt_before_dotnet_new_wrote_anything_says_so()
    {
        UseFakeDotNet(command => command.Arguments is ["new", "aronia", ..] ? new ProcessResult(130, "", "") : null);

        var result = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(130, result.ExitCode);
        Assert.Contains("Nothing was written", (string?)result.Json["error"]!["message"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(130)]
    [InlineData(143)]
    [InlineData(unchecked((int)0xC000013A))]
    public async Task An_interrupted_tool_restore_is_a_cancellation_and_keeps_the_folder_and_hive_marker(int exitCode)
    {
        UseFakeDotNet(command => command.Arguments is ["tool", "restore"]
            ? new ProcessResult(exitCode, "", "")
            : null);

        var result = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(130, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("cancelled", (string?)error["code"]);
        Assert.Equal("cancelled", (string?)error["reason"]);
        Assert.Contains("Example", (string?)error["message"], StringComparison.Ordinal);
        Assert.Contains("incomplete", (string?)error["message"], StringComparison.Ordinal);
        Assert.Equal("{}", _cli.Read("Example/aronia.json"));
        Assert.True(File.Exists(Path.Combine(HivePath, TemplateHive.MarkerFileName)), "The completed hive marker was removed on an interrupt.");
        Assert.DoesNotContain("dotnet tool restore failed", result.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_interrupted_template_install_is_a_cancellation_not_an_install_failure()
    {
        UseFakeDotNet(command => command.Arguments.Count >= 2 && command.Arguments[0] == "new" && command.Arguments[1] == "install"
            ? new ProcessResult(130, "", "")
            : null);

        var result = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(130, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("cancelled", (string?)error["code"]);
        Assert.Equal("cancelled", (string?)error["reason"]);
        Assert.Contains("Nothing was written", (string?)error["message"], StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_cli.Directory, "Example")));
    }

    [Fact]
    public async Task Cancelling_the_token_at_a_key_prompt_ends_it_and_shows_the_cursor()
    {
        UseFakeDotNet();
        using var release = new ManualResetEventSlim(false);
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keys = new ConsoleKeyReader(() =>
        {
            readStarted.TrySetResult();
            release.Wait();
            return new ConsoleKeyInfo('a', ConsoleKey.A, false, false, false);
        });
        _cli.ReadKey = keys.ReadAsync;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var run = _cli.RunInteractiveAsync(cancel.Token, new StringReader(""), "new");

        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        var started = DateTime.UtcNow;
        await cancel.CancelAsync();
        release.Set();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        var elapsed = DateTime.UtcNow - started;

        Assert.Equal(130, result.ExitCode);
        Assert.True(elapsed < TimeSpan.FromSeconds(5), $"Cancelling took {elapsed.TotalSeconds:0.0} s.");
        Assert.Contains("\x1b[?25l", result.Error, StringComparison.Ordinal);
        Assert.True(result.Error.LastIndexOf("\x1b[?25h", StringComparison.Ordinal) > result.Error.LastIndexOf("\x1b[?25l", StringComparison.Ordinal),
            "The cursor was not shown again.");
        Assert.Empty(_calls);
    }

    // ----- the private hive -----

    [Fact]
    public async Task The_hive_is_installed_once_and_reused_when_its_install_completed()
    {
        UseFakeDotNet();
        Assert.Equal(0, (await _cli.RunAsync("new", "One", "--frontend", "none", "--storage", "sqlite")).ExitCode);
        Assert.True(File.Exists(Path.Combine(HivePath, TemplateHive.MarkerFileName)));
        Assert.Single(_calls, c => c.Arguments.Count >= 2 && c.Arguments[0] == "new" && c.Arguments[1] == "install");

        _calls.Clear();
        var second = await _cli.RunAsync("new", "Two", "--frontend", "none", "--storage", "sqlite");
        Assert.Equal(0, second.ExitCode);
        Assert.DoesNotContain(_calls, c => c.Arguments.Count >= 2 && c.Arguments[0] == "new" && c.Arguments[1] == "install");
        Assert.Equal(3, _calls.Count);
    }

    [Fact]
    public async Task An_incomplete_hive_without_its_marker_is_replaced()
    {
        UseFakeDotNet();
        Directory.CreateDirectory(HivePath);
        File.WriteAllText(Path.Combine(HivePath, "leftover.txt"), "from an interrupted install");

        var result = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(0, result.ExitCode);
        Assert.True(File.Exists(Path.Combine(HivePath, TemplateHive.MarkerFileName)));
        Assert.False(File.Exists(Path.Combine(HivePath, "leftover.txt")));
        Assert.Single(_calls, c => c.Arguments.Count >= 2 && c.Arguments[0] == "new" && c.Arguments[1] == "install");
    }

    [Fact]
    public async Task Two_runs_at_once_install_the_template_once()
    {
        var sharedConfig = Path.Combine(_cli.Directory, "shared-config");
        var installs = 0;
        var gate = new object();
        using var first = new CliHarness();
        using var second = new CliHarness();
        first.EnvironmentVariables["ARONIA_CONFIG_DIR"] = sharedConfig;
        second.EnvironmentVariables["ARONIA_CONFIG_DIR"] = sharedConfig;
        void Handle(CliHarness harness)
        {
            harness.RunProcess = async (command, cancellationToken) =>
            {
                if (command.Arguments is ["--version"])
                {
                    return new ProcessResult(0, "10.0.116\n", "");
                }
                if (command.Arguments.Count >= 2 && command.Arguments[0] == "new" && command.Arguments[1] == "install")
                {
                    lock (gate)
                    {
                        installs++;
                    }
                    await Task.Delay(200, cancellationToken);
                    return new ProcessResult(0, "Success\n", "");
                }
                if (command.Arguments.Count >= 2 && command.Arguments[0] == "new" && command.Arguments[1] == "aronia")
                {
                    if (ArgumentAfter(command.Arguments, "--output") is { } target)
                    {
                        Directory.CreateDirectory(target);
                        await File.WriteAllTextAsync(Path.Combine(target, "aronia.json"), "{}", cancellationToken);
                    }
                    return new ProcessResult(0, "Created\n", "");
                }
                return new ProcessResult(0, "", "");
            };
            harness.RunInheritedProcess = (_, _) => Task.FromResult(0);
        }
        Handle(first);
        Handle(second);

        var results = await Task.WhenAll(
            first.RunAsync("new", "One", "--frontend", "none", "--storage", "sqlite"),
            second.RunAsync("new", "Two", "--frontend", "none", "--storage", "sqlite"));

        Assert.All(results, r => Assert.Equal(0, r.ExitCode));
        Assert.Equal(1, installs);
        Assert.True(File.Exists(Path.Combine(TemplateHive.HivePath(sharedConfig, CliOutput.Version), TemplateHive.MarkerFileName)));
    }

    [Fact]
    public async Task A_local_template_folder_is_used_and_reinstalled_when_package_changes()
    {
        UseFakeDotNet();
        var folder = Path.Combine(_cli.Directory, "feed");
        Directory.CreateDirectory(folder);
        var package = Path.Combine(folder, $"Aronia.Templates.{CliOutput.Version}.nupkg");
        File.WriteAllText(package, "first package");
        _cli.EnvironmentVariables[TemplateHive.LocalSourceVariable] = folder;

        var first = await _cli.RunAsync("new", "One", "--frontend", "none", "--storage", "sqlite");
        Assert.Equal(0, first.ExitCode);
        var install = Assert.Single(_calls, c => c.Arguments.Count >= 2 && c.Arguments[0] == "new" && c.Arguments[1] == "install");
        Assert.Equal(new[] { "new", "install", package, "--debug:custom-hive", HivePath }, install.Arguments);

        _calls.Clear();
        var second = await _cli.RunAsync("new", "Two", "--frontend", "none", "--storage", "sqlite");
        Assert.Equal(0, second.ExitCode);
        Assert.DoesNotContain(_calls, c => c.Arguments.Count >= 2 && c.Arguments[0] == "new" && c.Arguments[1] == "install");

        // A rebuilt package at the same version has another size: installed again.
        File.WriteAllText(package, "first package, rebuilt with more files");
        _calls.Clear();
        var third = await _cli.RunAsync("new", "Three", "--frontend", "none", "--storage", "sqlite");
        Assert.Equal(0, third.ExitCode);
        Assert.Contains(_calls, c => c.Arguments.Count >= 2 && c.Arguments[0] == "new" && c.Arguments[1] == "install");
    }

    [Fact]
    public async Task A_local_template_folder_that_is_missing_is_a_usage_problem()
    {
        UseFakeDotNet();
        _cli.EnvironmentVariables[TemplateHive.LocalSourceVariable] = "no-such-feed";
        var result = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(1, result.ExitCode);
        var error = result.Json["error"]!;
        Assert.Equal("usage", (string?)error["code"]);
        Assert.Equal("templateSourceNotFound", (string?)error["reason"]);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task A_failed_generation_keeps_the_hive_and_the_next_run_reinstalls()
    {
        var fail = true;
        UseFakeDotNet(command =>
        {
            if (fail && command.Arguments.Count >= 2 && command.Arguments[0] == "new" && command.Arguments[1] == "aronia")
            {
                File.WriteAllText(Path.Combine(HivePath, "kept-by-another-run.txt"), "keep");
                return new ProcessResult(1, "", "The template failed.\n");
            }
            return null;
        });
        var failed = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(1, failed.ExitCode);
        Assert.False(File.Exists(Path.Combine(HivePath, TemplateHive.MarkerFileName)));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(HivePath, "kept-by-another-run.txt")));

        fail = false;
        _calls.Clear();
        var second = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(0, second.ExitCode);
        Assert.Contains(_calls, c => c.Arguments.Count >= 2 && c.Arguments[0] == "new" && c.Arguments[1] == "install");
        Assert.True(File.Exists(Path.Combine(HivePath, TemplateHive.MarkerFileName)));
    }

    [Theory]
    [InlineData("{\"version\":1}")]
    [InlineData("{\"version\":\"<version>\",\"source\":\"nuget:<version>\",\"size\":\"not a number\"}")]
    public async Task A_damaged_marker_is_an_incomplete_hive_and_is_reinstalled(string marker)
    {
        UseFakeDotNet();
        Directory.CreateDirectory(HivePath);
        File.WriteAllText(Path.Combine(HivePath, TemplateHive.MarkerFileName), marker.Replace("<version>", CliOutput.Version, StringComparison.Ordinal));

        var result = await _cli.RunAsync("new", "Example", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(0, result.ExitCode);
        Assert.Single(_calls, c => c.Arguments.Count >= 2 && c.Arguments[0] == "new" && c.Arguments[1] == "install");
        var installed = JsonNode.Parse(File.ReadAllText(Path.Combine(HivePath, TemplateHive.MarkerFileName)))!;
        Assert.Equal(CliOutput.Version, (string?)installed["version"]);
    }

    [Fact]
    public async Task A_hive_whose_package_list_was_left_empty_is_reinstalled()
    {
        UseFakeDotNet();
        await _cli.RunAsync("new", "First", "--frontend", "none", "--storage", "sqlite");
        File.WriteAllText(Path.Combine(HivePath, "packages.json"), "");

        var result = await _cli.RunAsync("new", "Second", "--frontend", "none", "--storage", "sqlite");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, _calls.Count(c => c.Arguments is ["new", "install", ..]));
    }

    // ----- starting aronia dev at the end -----

    [Fact]
    public async Task On_a_terminal_it_offers_to_start_aronia_dev_and_runs_it_in_the_new_folder()
    {
        UseFakeDotNet();
        _devExitCode = 7;
        SetKeys(Keys(
            Type("Demo"), [Enter],
            [Enter, Enter, Enter, Enter],
            [Enter])); // default yes
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new");

        Assert.Equal(7, result.ExitCode);
        var inherited = Assert.Single(_inheritedCalls);
        Assert.Equal("dotnet", inherited.FileName);
        Assert.Equal(new[] { "aronia", "dev" }, inherited.Arguments);
        Assert.Equal(Path.Combine(_cli.Directory, "Demo"), inherited.WorkingDirectory);
        Assert.Contains(NewCommand.StartDevQuestion, result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Answering_no_to_starting_dev_ends_with_zero()
    {
        UseFakeDotNet();
        _devExitCode = 7;
        _cli.ReadKey = null;
        var result = await _cli.RunInteractiveAsync(new StringReader("Demo\n\n\n\n\nno\n"), "new");

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(_inheritedCalls);
    }

    [Fact]
    public async Task Ctrl_C_at_the_start_dev_question_counts_as_no()
    {
        UseFakeDotNet();
        _devExitCode = 7;
        SetKeys(Keys(
            Type("Demo"), [Enter],
            [Enter, Enter, Enter, Enter],
            [Cancel]));
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new");

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("Canceled.", StripAnsi(result.Error), StringComparison.Ordinal);
        Assert.Empty(_inheritedCalls);
        Assert.True(Directory.Exists(Path.Combine(_cli.Directory, "Demo")));
    }

    [Fact]
    public async Task Ctrl_C_at_the_start_dev_question_in_the_numbered_list_counts_as_no()
    {
        _cli.EnvironmentVariables["TERM"] = "dumb";
        UseFakeDotNet();
        _devExitCode = 7;
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var input = new BlockingLastLineReader("Demo\n\n\n\n", reading, release);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var run = _cli.RunInteractiveAsync(cancel.Token, input, "new");

        await reading.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        await cancel.CancelAsync();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        release.Set();

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("Canceled.", StripAnsi(result.Error), StringComparison.Ordinal);
        Assert.Empty(_inheritedCalls);
        Assert.True(Directory.Exists(Path.Combine(_cli.Directory, "Demo")));
    }

    [Fact]
    public async Task Yes_asks_nothing_and_starts_no_dev()
    {
        UseFakeDotNet();
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new", "Demo", "--yes");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, _keyReads);
        Assert.Empty(_inheritedCalls);
    }

    [Fact]
    public async Task A_failed_tool_restore_skips_the_offer_to_start_dev()
    {
        UseFakeDotNet(command => command.Arguments is ["tool", "restore"]
            ? new ProcessResult(1, "", "no manifest")
            : null);
        SetKeys(Keys(
            Type("Demo"), [Enter],
            [Enter, Enter, Enter, Enter, Enter]));
        var result = await _cli.RunInteractiveAsync(new StringReader(""), "new");

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(_inheritedCalls);
        Assert.Contains("Not offering to start aronia dev", result.Error, StringComparison.Ordinal);
    }

    // ----- parity with the template -----

    [Fact]
    public void Choices_and_defaults_match_the_templates_template_json()
    {
        var templateJson = JsonNode.Parse(File.ReadAllText(Repo.PathOf(
            "templates", "Aronia.Templates", "content", "aronia", ".template.config", "template.json")))!["symbols"]!;

        static List<(string Value, string Description)> Choices(JsonNode symbol) =>
            symbol["choices"]!.AsArray().Select(c => ((string)c!["choice"]!, (string)c["description"]!)).ToList();

        var frontend = templateJson["frontend"]!;
        Assert.Equal(Choices(frontend), NewCommand.FrontEnds.Select(c => (c.Value, c.Description)).ToList());
        Assert.Equal(NewCommand.DefaultFrontEnd, (string?)frontend["defaultValue"]);

        var storage = templateJson["storage"]!;
        Assert.Equal(Choices(storage), NewCommand.Storages.Select(c => (c.Value, c.Description)).ToList());
        Assert.Equal(NewCommand.DefaultStorage, (string?)storage["defaultValue"]);

        var starter = templateJson["starter"]!;
        Assert.Equal(Choices(starter), NewCommand.Starters.Select(c => (c.Value, c.Description)).ToList());
        Assert.Equal(NewCommand.DefaultStarter, (string?)starter["defaultValue"]);

        Assert.Equal("5180", (string?)templateJson["cmsPort"]!["defaultValue"]);
        Assert.Equal(NewCommand.DefaultCmsPort, int.Parse((string)templateJson["cmsPort"]!["defaultValue"]!, CultureInfo.InvariantCulture));
        Assert.Equal(NewCommand.DefaultWebPort, int.Parse((string)templateJson["webPort"]!["defaultValue"]!, CultureInfo.InvariantCulture));

        Assert.Equal(NewCommand.DefaultSkill, bool.Parse((string)templateJson["skill"]!["defaultValue"]!));
    }

    /// <summary>Answers the given lines, then blocks in ReadLine until released (or the CLI cancels its read).</summary>
    private sealed class BlockingLastLineReader(string lines, TaskCompletionSource reading, ManualResetEventSlim release) : TextReader
    {
        private readonly Queue<string> _lines = new(lines.Split('\n'));

        public override string? ReadLine()
        {
            if (_lines.Count > 0)
            {
                return _lines.Dequeue();
            }
            reading.TrySetResult();
            release.Wait();
            return null;
        }
    }
}
