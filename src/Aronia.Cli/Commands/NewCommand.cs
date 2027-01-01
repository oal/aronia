using System.CommandLine;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Output;

namespace Aronia.Cli.Commands;

/// <summary>The options <c>aronia new</c> was given: null for a choice that wasn't given.</summary>
internal sealed record NewOptions(
    string? Name,
    string? FrontEnd,
    string? Storage,
    string? Starter,
    string? Skill,
    int? CmsPort,
    int? WebPort,
    string? Output,
    bool Yes);

/// <summary>The choices a new project is made with, as the template takes them.</summary>
internal sealed record NewChoices(
    string Name,
    string FrontEnd,
    string Storage,
    string Starter,
    bool Skill,
    int CmsPort,
    int WebPort);

/// <summary>One value of a choice, with the template's description of it.</summary>
internal sealed record NewChoiceValue(string Value, string Description);

/// <summary>A question and what it accepts, for the prompt and the <c>choicesNeeded</c> details.</summary>
internal sealed record NewQuestion(string Option, string Question, IReadOnlyList<NewChoiceValue> Choices, string? Default);

/// <summary>
/// <c>aronia new</c>: creates a project from Aronia.Templates (docs/spec/11-dx-testing.md#project-template),
/// without installing anything first: it puts the template in a private hive of its own under the config folder, runs
/// <c>dotnet new aronia</c> with every choice explicit, then restores the project's tools. On a terminal it asks for
/// the missing choices; elsewhere the name, <c>--frontend</c> and <c>--storage</c> must be passed (<c>--yes</c> takes
/// the template's defaults for everything but the name). It reads no aronia.json and talks to no host.
/// </summary>
internal static class NewCommand
{
    internal const string DefaultFrontEnd = "tanstack";
    internal const string DefaultStorage = "postgres";
    internal const string DefaultStarter = "minimal";
    internal const bool DefaultSkill = true;
    internal const int DefaultCmsPort = 5180;
    internal const int DefaultWebPort = 5181;

    internal const string DotNetInstallHint = "Install the .NET 10 SDK from https://dotnet.microsoft.com/download/dotnet/10.0, then run this command again.";

    internal const string DotNetVersionHint = "Check that the .NET 10 SDK is installed (https://dotnet.microsoft.com/download/dotnet/10.0) and that no global.json in this folder or a parent pins another SDK, then run this command again.";

    internal const string NameQuestion = "What is the project called?";
    internal const string FrontEndQuestion = "Which front end?";
    internal const string StorageQuestion = "Where is the content kept?";
    internal const string StarterQuestion = "What does the project start with?";
    internal const string SkillQuestion = "Add files for coding agents?";
    internal const string StartDevQuestion = "Start dotnet aronia dev now?";

    /// <summary>The template's front end choices and descriptions (templates/Aronia.Templates/content/aronia/.template.config/template.json).</summary>
    internal static readonly NewChoiceValue[] FrontEnds =
    [
        new("tanstack", "TanStack Start: the catch-all route, templates, preview and revalidation."),
        new("astro", "Astro: the catch-all page, templates, preview and revalidation, rendered on demand on Node."),
        new("razor", "Razor: the site rendered by the host itself, with a component per content type and preview. No Node."),
        new("none", "No front end: the host, the model and the tests."),
    ];

    /// <summary>The template's storage choices and descriptions.</summary>
    internal static readonly NewChoiceValue[] Storages =
    [
        new("postgres", "PostgreSQL, in a container while developing. For every kind of site."),
        new("sqlite", "A SQLite file beside the uploads, without a database server or container. New, and for small sites in one process."),
    ];

    /// <summary>The template's starter choices and descriptions.</summary>
    internal static readonly NewChoiceValue[] Starters =
    [
        new("minimal", "One page type, two pages and hardly any styling: a place to build from."),
        new("blog", "A finished blog: posts with photos, categories, tags, search, a feed and example content."),
    ];

    internal static readonly NewQuestion NameSpec = new("name", NameQuestion, [], null);
    internal static readonly NewQuestion FrontEndSpec = new("--frontend", FrontEndQuestion, FrontEnds, DefaultFrontEnd);
    internal static readonly NewQuestion StorageSpec = new("--storage", StorageQuestion, Storages, DefaultStorage);
    internal static readonly NewQuestion StarterSpec = new("--starter", StarterQuestion, Starters, DefaultStarter);

    private static readonly IReadOnlyList<PromptChoice> SkillPromptChoices =
    [
        new("true", "yes", "Adds AGENTS.md, CLAUDE.md and the Aronia skill (.claude/skills and .agents/skills)."),
        new("false", "no", "Writes none of these files."),
    ];

    private static readonly IReadOnlyList<PromptChoice> StartDevPromptChoices =
    [
        new("true", "yes", "Run dotnet aronia dev in the new project now: the database, the host, the seed and the front end."),
        new("false", "no", "Print the next steps and stop."),
    ];

    /// <summary>C# reserved keywords: a namespace part with one of these doesn't compile.</summary>
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const",
        "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern",
        "false", "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface",
        "internal", "is", "lock", "long", "namespace", "new", "null", "object", "operator", "out", "override",
        "params", "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof",
        "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
    };

    /// <summary>Names Windows reserves for devices, which a project folder can't have.</summary>
    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "con", "prn", "aux", "nul",
        "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
        "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9",
    };

    /// <summary>
    /// Type names the template's generated code refers to, as any part of a name: the project's namespace then
    /// shadows the type and the project doesn't build. Found by building projects with each name.
    /// </summary>
    private static readonly HashSet<string> ModelTypeNames = new(StringComparer.Ordinal)
    {
        "StarterModel", "MainSite", "Page",
    };

    private static readonly HashSet<string> BlogTypeNames = new(StringComparer.Ordinal)
    {
        "FrontPage", "Category", "Post", "Tag",
    };

    /// <summary>
    /// Razor's <c>App</c> component breaks the project wherever it appears in the name; the other Razor types only as
    /// the first part (the root namespace), which breaks its <c>_Imports.razor</c>.
    /// </summary>
    private static readonly HashSet<string> RazorAnyPartNames = new(StringComparer.Ordinal) { "App" };

    private static readonly HashSet<string> RazorFirstPartNames = new(StringComparer.Ordinal)
    {
        "MainLayout", "PlainLayout", "NotFoundPage", "ErrorPage", "StandardPage", "PostTemplate",
        "FrontPageTemplate", "CategoryTemplate", "TagTemplate", "SearchPage", "BoxView", "PostDate", "PostList",
        "PostPages", "TagCloud", "Paging", "Words", "BlogEndpoints",
    };

    /// <summary>
    /// Namespaces the Razor host's <c>_Imports.razor</c> uses. After the first part, a project namespace with one of
    /// these names resolves <c>@using Aronia…</c> or <c>@using Microsoft…</c> to itself, so the project doesn't build.
    /// The blog's imports also use <c>System</c>.
    /// </summary>
    private static readonly HashSet<string> RazorNamespaceNames = new(StringComparer.Ordinal) { "Aronia", "Microsoft" };

    /// <summary>Folder names under the Razor host: as the first part of the name, a using resolves to the project's own namespace.</summary>
    private static readonly HashSet<string> RazorFolderNames = new(StringComparer.Ordinal)
    {
        "Layouts", "Templates", "Reactions", "Components",
    };

    /// <summary>The host's top-level <c>Program</c> class clashes with a root namespace of the same name.</summary>
    private const string ProgramName = "Program";

    public static Command Create(CliContext context, Func<CliOutput> output)
    {
        var name = new Argument<string?>("name")
        {
            Description = "The project's name, and the folder's unless --output names one. Letters, digits, underscores and dots, such as Example or Acme.Site.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var frontEnd = new Option<string?>("--frontend")
        {
            Description = $"The front end: {string.Join(", ", FrontEnds.Select(c => c.Value))}. Default: {DefaultFrontEnd}.",
            HelpName = "name",
        };
        var storage = new Option<string?>("--storage")
        {
            Description = $"Where the content is kept: {string.Join(", ", Storages.Select(c => c.Value))}. Default: {DefaultStorage}.",
            HelpName = "name",
        };
        var starter = new Option<string?>("--starter")
        {
            Description = $"What the project starts with: {string.Join(", ", Starters.Select(c => c.Value))}. Default: {DefaultStarter}.",
            HelpName = "name",
        };
        var skill = new Option<string?>("--skill")
        {
            Description = "Add files for coding agents (AGENTS.md, CLAUDE.md and the Aronia skill): true or false. Default: true.",
            HelpName = "true|false",
        };
        var cmsPort = new Option<int?>("--cms-port")
        {
            Description = $"The CMS host's local port, 1 to 65535. Default: {DefaultCmsPort}.",
            HelpName = "port",
        };
        var webPort = new Option<int?>("--web-port")
        {
            Description = $"The front end's local port, 1 to 65535. Default: {DefaultWebPort}. Unused with razor or none.",
            HelpName = "port",
        };
        var outputDirectory = new Option<string?>("--output", "-o")
        {
            Description = "The folder to create the project in. Default: a folder named after the project, in the working directory.",
            HelpName = "dir",
        };
        var yes = new Option<bool>("--yes", "-y")
        {
            Description = "Take the template's defaults for every choice but the name, and ask no questions.",
        };

        var command = new Command("new",
            "Create a new Aronia project from the template. Installs the template into a private folder of this CLI, runs dotnet new aronia with every choice explicit, and restores the project's tools. On a terminal it asks for the missing choices; elsewhere pass the name, --frontend and --storage, or --yes.")
        {
            name, frontEnd, storage, starter, skill, cmsPort, webPort, outputDirectory, yes,
        };
        command.SetAction((parse, cancellationToken) => CliRunner.RunAsync(output(), () => RunAsync(context, output(),
            new NewOptions(parse.GetValue(name), parse.GetValue(frontEnd), parse.GetValue(storage), parse.GetValue(starter), parse.GetValue(skill),
                parse.GetValue(cmsPort), parse.GetValue(webPort), parse.GetValue(outputDirectory), parse.GetValue(yes)),
            cancellationToken), cancellationToken));
        return command;
    }

    internal static async Task<int> RunAsync(CliContext context, CliOutput output, NewOptions options, CancellationToken cancellationToken)
    {
        // System.CommandLine installs its signal handler only after this action first yields, and handlers run
        // newest first: yielding here lets the prompt's cursor restore and the child's SIGTERM forwarding run before
        // System.CommandLine's handler waits for the command to finish.
        await Task.Yield();
        // Everything given is checked before a question or a process.
        var frontEndGiven = ValidateChoice(options.FrontEnd, "--frontend", FrontEnds);
        var storageGiven = ValidateChoice(options.Storage, "--storage", Storages);
        var starterGiven = ValidateChoice(options.Starter, "--starter", Starters);
        var skillGiven = ValidateSkill(options.Skill);
        var cmsPort = ValidatePort(options.CmsPort, "--cms-port") ?? DefaultCmsPort;
        var webPort = ValidatePort(options.WebPort, "--web-port") ?? DefaultWebPort;
        if (frontEndGiven is not null)
        {
            ValidatePorts(frontEndGiven, cmsPort, webPort);
        }
        if (options.Output is not null && string.IsNullOrWhiteSpace(options.Output))
        {
            throw new CliProblemException(new CliProblem("usage", "badInput", "--output needs a folder name.",
                Hint: "Pass --output with a folder, such as --output Example."));
        }

        var prompt = new Prompt(context);
        var interactive = context.IsInteractive && !context.IsAgent && !output.IsJson && !options.Yes;
        var name = options.Name;
        var initialName = "";
        string? nameError = null;
        if (name is not null && ValidateNameSyntax(name) is { } syntaxProblem)
        {
            if (!interactive)
            {
                var given = new NewChoices(name, frontEndGiven ?? DefaultFrontEnd, storageGiven ?? DefaultStorage,
                    starterGiven ?? DefaultStarter, skillGiven ?? DefaultSkill, cmsPort, webPort);
                throw InvalidName(context, options, name, syntaxProblem, given);
            }
            initialName = SuggestName(name, frontEndGiven ?? DefaultFrontEnd, starterGiven ?? DefaultStarter);
            nameError = $"'{name}' isn't a valid project name: {syntaxProblem}";
            name = null;
        }

        Task<string> AskNameAsync(string initial, string? error, string frontEnd, string starter) =>
            prompt.AskTextAsync(NameQuestion, initial,
                value => ValidateNameSyntax(value) ?? NameProblem(value, frontEnd, starter),
                cancellationToken, error, value => SuggestName(value, frontEnd, starter));

        string frontEnd, storage, starter;
        bool skill;
        if (interactive)
        {
            var checkFrontEnd = frontEndGiven ?? DefaultFrontEnd;
            var checkStarter = starterGiven ?? DefaultStarter;
            if (name is null)
            {
                name = await AskNameAsync(initialName, nameError, checkFrontEnd, checkStarter).ConfigureAwait(false);
            }
            // The folder is checked as soon as the name is known, before the remaining questions.
            CheckTarget(context, TargetPath(context, options, name));
            frontEnd = frontEndGiven ?? (await prompt.AskChoiceAsync(FrontEndQuestion, PromptChoices(FrontEnds), IndexOf(FrontEnds, DefaultFrontEnd), cancellationToken).ConfigureAwait(false)).Value;
            ValidatePorts(frontEnd, cmsPort, webPort);
            storage = storageGiven ?? (await prompt.AskChoiceAsync(StorageQuestion, PromptChoices(Storages), IndexOf(Storages, DefaultStorage), cancellationToken).ConfigureAwait(false)).Value;
            starter = starterGiven ?? (await prompt.AskChoiceAsync(StarterQuestion, PromptChoices(Starters), IndexOf(Starters, DefaultStarter), cancellationToken).ConfigureAwait(false)).Value;
            skill = skillGiven ?? (await prompt.AskChoiceAsync(SkillQuestion, SkillPromptChoices, 0, cancellationToken).ConfigureAwait(false)).Value == "true";
        }
        else if (options.Yes)
        {
            if (name is null)
            {
                throw ChoicesNeeded(options, [NameSpec], context.IsAgent);
            }
            frontEnd = frontEndGiven ?? DefaultFrontEnd;
            storage = storageGiven ?? DefaultStorage;
            starter = starterGiven ?? DefaultStarter;
            skill = skillGiven ?? DefaultSkill;
        }
        else
        {
            var missing = new List<NewQuestion>();
            if (name is null)
            {
                missing.Add(NameSpec);
            }
            if (frontEndGiven is null)
            {
                missing.Add(FrontEndSpec);
            }
            if (storageGiven is null)
            {
                missing.Add(StorageSpec);
            }
            if (missing.Count > 0)
            {
                throw ChoicesNeeded(options, missing, context.IsAgent);
            }
            frontEnd = frontEndGiven!;
            storage = storageGiven!;
            starter = starterGiven ?? DefaultStarter;
            skill = skillGiven ?? DefaultSkill;
        }

        var chosenName = name!;
        if (NameProblem(chosenName, frontEnd, starter) is { } nameProblem)
        {
            var problemChoices = new NewChoices(chosenName, frontEnd, storage, starter, skill, cmsPort, webPort);
            if (!interactive)
            {
                throw InvalidName(context, options, chosenName, nameProblem, problemChoices);
            }
            chosenName = await AskNameAsync(SuggestName(chosenName, frontEnd, starter), nameProblem, frontEnd, starter).ConfigureAwait(false);
        }
        var choices = new NewChoices(chosenName, frontEnd, storage, starter, skill, cmsPort, webPort);
        if (!interactive)
        {
            ValidatePorts(frontEnd, cmsPort, webPort);
        }
        var target = TargetPath(context, options, chosenName);
        CheckTarget(context, target);
        // Where the template comes from is checked before dotnet runs: a missing ARONIA_TEMPLATE_SOURCE fails at once.
        var templateSource = TemplateHive.ResolveSource(context, CliOutput.Version);

        // dotnet reads global.json from its working folder upward: the SDK check, the template install and
        // dotnet new aronia all run in the target's nearest existing folder, so they see the same global.json.
        var creationDirectory = NearestExistingDirectory(target);
        string hive;
        try
        {
            await CheckDotNetAsync(context, creationDirectory, cancellationToken).ConfigureAwait(false);
            hive = await TemplateHive.EnsureAsync(context, output, templateSource, creationDirectory, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw new CliProblemException(new CliProblem("cancelled", "cancelled",
                $"Canceled. aronia new was stopped before it created the project. Nothing was written to {context.Display(target)}."));
        }
        // Something may have appeared in the folder while the template installed.
        CheckTarget(context, target);

        var generate = GenerateCommand(choices, target, hive, creationDirectory);
        var generated = await RunCreatingAsync(context, target, () => TemplateHive.RunAsync(context, generate, cancellationToken)).ConfigureAwait(false);
        if (generated.ExitCode != 0)
        {
            TemplateHive.Invalidate(hive);
            throw new CliProblemException(new CliProblem("internal", "projectCreationFailed",
                $"dotnet new aronia failed (exit code {generated.ExitCode}).",
                Hint: "Its output is in details.output. Whatever it wrote stays in the folder: aronia new never deletes files.",
                Details: TemplateHive.Details(generate, generated)));
        }

        var restore = new ProcessCommand("dotnet", ["tool", "restore"], target);
        var restored = await RunCreatingAsync(context, target, () => TemplateHive.RunAsync(context, restore, cancellationToken)).ConfigureAwait(false);
        var restoreFailed = restored.ExitCode != 0;
        if (restoreFailed)
        {
            var detail = restored.Output.Trim();
            output.Warnings.Add(
                $"dotnet tool restore failed in {context.Display(target)} (exit code {restored.ExitCode}). Run `dotnet tool restore` there."
                + (detail.Length > 0 ? " " + detail : ""));
        }

        var commandLine = EquivalentCommand(context, choices, NonDefaultOutput(context, choices, options.Output));
        var nextSteps = NextSteps(context, choices, target);
        var steps = new JsonArray();
        foreach (var step in nextSteps)
        {
            steps.Add((JsonNode)step);
        }
        var data = new JsonObject
        {
            ["path"] = target,
            ["name"] = choices.Name,
            ["choices"] = new JsonObject
            {
                ["frontend"] = choices.FrontEnd,
                ["storage"] = choices.Storage,
                ["starter"] = choices.Starter,
                ["skill"] = choices.Skill,
                ["cmsPort"] = choices.CmsPort,
                ["webPort"] = choices.WebPort,
            },
            ["command"] = commandLine,
            ["nextSteps"] = steps,
        };
        output.Result(data, ResultText(choices, target, commandLine, nextSteps));

        if (!interactive)
        {
            return ExitCodes.Ok;
        }
        if (restoreFailed)
        {
            output.Note("Not offering to start aronia dev: dotnet tool restore failed.");
            return ExitCodes.Ok;
        }
        PromptChoice start;
        try
        {
            start = await prompt.AskChoiceAsync(StartDevQuestion, StartDevPromptChoices, 0, cancellationToken).ConfigureAwait(false);
        }
        catch (CliProblemException e) when (e.Problem is { Code: "cancelled", Reason: "cancelled" })
        {
            // The project is already created: Ctrl+C here means don't start dev.
            return ExitCodes.Ok;
        }
        if (start.Value != "true")
        {
            return ExitCodes.Ok;
        }
        return await context.RunInheritedProcess(new ProcessCommand("dotnet", ["aronia", "dev"], target), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The equivalent command line, for people and scripts to repeat the creation.</summary>
    internal static string EquivalentCommand(CliContext context, NewChoices choices, string? outputOption)
    {
        var parts = new List<string>
        {
            CommandPrefix(),
            "new",
            ShellText.Quote(choices.Name),
            "--frontend", choices.FrontEnd,
            "--storage", choices.Storage,
        };
        if (choices.Starter != DefaultStarter)
        {
            parts.Add("--starter");
            parts.Add(choices.Starter);
        }
        if (choices.Skill != DefaultSkill)
        {
            parts.Add("--skill");
            parts.Add(choices.Skill ? "true" : "false");
        }
        if (choices.CmsPort != DefaultCmsPort)
        {
            parts.Add("--cms-port");
            parts.Add(choices.CmsPort.ToString(CultureInfo.InvariantCulture));
        }
        if (choices.WebPort != DefaultWebPort)
        {
            parts.Add("--web-port");
            parts.Add(choices.WebPort.ToString(CultureInfo.InvariantCulture));
        }
        if (outputOption is not null)
        {
            parts.Add("--output");
            parts.Add(ShellText.Quote(outputOption));
        }
        return string.Join(' ', parts);
    }

    /// <summary>The output option to print: none when it names the same folder as the project's own name.</summary>
    private static string? NonDefaultOutput(CliContext context, NewChoices choices, string? outputOption)
    {
        if (outputOption is null)
        {
            return null;
        }
        var chosen = Path.GetFullPath(context.ResolvePath(outputOption));
        var byName = Path.GetFullPath(Path.Combine(context.WorkingDirectory, choices.Name));
        var same = string.Equals(chosen, byName, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        return same ? null : outputOption;
    }

    /// <summary>
    /// The command that starts the CLI's <c>new</c>, for a printed command line. <c>dotnet aronia</c> only exists
    /// inside a project (the local tool), so there it prints <c>dnx Aronia.Cli@&lt;version&gt; -y --</c> instead: dnx's
    /// <c>-y</c> goes before <c>--</c>, and everything after it is passed to the tool.
    /// </summary>
    internal static string CommandPrefix() =>
        Invocation.Prefix == "dotnet aronia" ? $"dnx Aronia.Cli@{CliOutput.Version} -y --" : Invocation.Prefix;

    internal static IReadOnlyList<string> NextSteps(CliContext context, NewChoices choices, string target)
    {
        var steps = new List<string>
        {
            ShellText.ChangeDirectory(context.Display(target)),
            "dotnet aronia dev",
            $"CMS: http://localhost:{choices.CmsPort} (admin: http://localhost:{choices.CmsPort}/admin)",
        };
        if (choices.FrontEnd is "tanstack" or "astro")
        {
            steps.Add($"Front end: http://localhost:{choices.WebPort}");
        }
        else if (choices.FrontEnd == "razor")
        {
            steps.Add($"Site: http://localhost:{choices.CmsPort} (rendered by the host)");
        }
        if (context.IsAgent && File.Exists(Path.Combine(target, "AGENTS.md")))
        {
            steps.Add("Read AGENTS.md in the new project before you continue.");
        }
        return steps;
    }

    internal static string ResultText(NewChoices choices, string target, string commandLine, IReadOnlyList<string> nextSteps)
    {
        var text = new StringBuilder();
        text.Append($"Created {choices.Name} in {target}\n");
        text.Append($"  name: {choices.Name}\n");
        text.Append($"  frontend: {choices.FrontEnd}\n");
        text.Append($"  storage: {choices.Storage}\n");
        text.Append($"  starter: {choices.Starter}\n");
        text.Append($"  skill: {(choices.Skill ? "true" : "false")}\n");
        text.Append($"  cms port: {choices.CmsPort}\n");
        text.Append($"  web port: {choices.WebPort}\n");
        text.Append("\nNext steps:\n");
        foreach (var step in nextSteps)
        {
            text.Append("  ").Append(step).Append('\n');
        }
        text.Append("\nThe same command:\n  ").Append(commandLine);
        return text.ToString();
    }

    internal static ProcessCommand GenerateCommand(NewChoices choices, string target, string hive, string workingDirectory) =>
        new("dotnet",
        [
            "new", "aronia",
            "-n", choices.Name,
            "--frontend", choices.FrontEnd,
            "--storage", choices.Storage,
            "--starter", choices.Starter,
            "--skill", choices.Skill ? "true" : "false",
            "--cms-port", choices.CmsPort.ToString(CultureInfo.InvariantCulture),
            "--web-port", choices.WebPort.ToString(CultureInfo.InvariantCulture),
            "--output", target,
            "--debug:custom-hive", hive,
        ], workingDirectory);

    /// <summary>The folder the project will live in, or its nearest existing parent when it isn't there yet.</summary>
    internal static string NearestExistingDirectory(string target)
    {
        var directory = target;
        while (!Directory.Exists(directory) && Path.GetDirectoryName(directory) is { } parent)
        {
            directory = parent;
        }
        return directory;
    }

    internal static async Task CheckDotNetAsync(CliContext context, string directory, CancellationToken cancellationToken)
    {
        var command = new ProcessCommand("dotnet", ["--version"], directory);
        var result = await TemplateHive.RunAsync(context, command, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode == ChildProcess.NotFound)
        {
            throw new CliProblemException(new CliProblem("not_found", "dotnetNotFound",
                "dotnet isn't installed or isn't on the PATH.",
                Hint: DotNetInstallHint));
        }
        if (result.ExitCode != 0)
        {
            throw new CliProblemException(new CliProblem("usage", "dotnetUnavailable",
                $"dotnet --version failed (exit code {result.ExitCode}).",
                Hint: DotNetVersionHint,
                Details: TemplateHive.Details(command, result)));
        }
        var first = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        if (!Version.TryParse(first.Split('-', '+')[0], out var version))
        {
            throw new CliProblemException(new CliProblem("usage", "dotnetTooOld",
                $"Couldn't read the .NET SDK version from dotnet --version ('{first}').",
                Hint: DotNetVersionHint,
                Details: TemplateHive.Details(command, result)));
        }
        if (version.Major < 10)
        {
            throw new CliProblemException(new CliProblem("usage", "dotnetTooOld",
                $"The .NET SDK is {first}; Aronia needs the .NET 10 SDK or later.",
                Hint: DotNetVersionHint));
        }
    }

    private static string TargetPath(CliContext context, NewOptions options, string name) =>
        Path.GetFullPath(options.Output is not null ? context.ResolvePath(options.Output) : Path.Combine(context.WorkingDirectory, name));

    private static async Task<ProcessResult> RunCreatingAsync(CliContext context, string target, Func<Task<ProcessResult>> run)
    {
        try
        {
            return await run().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw new CliProblemException(new CliProblem("cancelled", "cancelled", !Directory.Exists(target)
                ? $"Canceled. aronia new was stopped before it created the project. Nothing was written to {context.Display(target)}."
                : $"Canceled. The project folder {context.Display(target)} is incomplete: aronia new was stopped before it finished. Its files are kept; delete the folder yourself or choose another."));
        }
    }

    private static void ValidatePorts(string frontEnd, int cmsPort, int webPort)
    {
        if (frontEnd is "tanstack" or "astro" && cmsPort == webPort)
        {
            throw new CliProblemException(new CliProblem("usage", "badInput",
                $"--cms-port and --web-port are both {cmsPort}, but {frontEnd} runs the front end on its own port.",
                Hint: "Give the host and the front end different ports, or use --frontend razor or none."));
        }
    }

    /// <summary>
    /// Checks the name's syntax only: dot-separated C# identifiers, no C# keyword, no Windows device name.
    /// Null when it is fine; otherwise what is wrong, for the prompt or the problem.
    /// </summary>
    internal static string? ValidateNameSyntax(string name)
    {
        if (name.Length == 0)
        {
            return "Enter a name, such as Example or Acme.Site.";
        }
        foreach (var part in name.Split('.'))
        {
            if (part.Length == 0)
            {
                return "Each part between dots needs a name: no leading, trailing or double dots.";
            }
            if (!(char.IsAsciiLetter(part[0]) || part[0] == '_'))
            {
                return $"'{part}' must start with a letter A to Z or an underscore; only the letters A to Z work.";
            }
            if (!part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                return $"'{part}' can use only the letters A to Z, digits and underscores (and dots between parts).";
            }
            if (Keywords.Contains(part))
            {
                return $"'{part}' is a C# keyword.";
            }
            if (DeviceNames.Contains(part))
            {
                return $"'{part}' is a reserved device name on Windows.";
            }
        }
        return null;
    }

    /// <summary>
    /// Why a syntactically valid name would still make a project that doesn't build: a part of the name equals a
    /// type the template's generated code uses, so the project's namespace shadows the type, or a Razor namespace is
    /// hidden by the project's own. Null when it builds.
    /// </summary>
    internal static string? NameProblem(string name, string frontEnd, string starter)
    {
        var parts = name.Split('.');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (ModelTypeNames.Contains(part)
                || (starter == "blog" && BlogTypeNames.Contains(part))
                || (i == 0 && part == ProgramName)
                || (frontEnd == "razor" && RazorAnyPartNames.Contains(part))
                || (frontEnd == "razor" && i == 0 && RazorFirstPartNames.Contains(part)))
            {
                return $"it includes '{part}', which is a name the template's code uses, so the project wouldn't build.";
            }
            if (frontEnd == "razor" && i > 0
                && (RazorNamespaceNames.Contains(part) || (starter == "blog" && part == "System")))
            {
                return $"it includes '{part}' after the first part, which hides the {part} namespace the Razor host uses, so the project wouldn't build.";
            }
        }
        if (frontEnd == "razor" && RazorFolderNames.Contains(parts[0]))
        {
            return $"it starts with '{parts[0]}', which is a folder of the Razor host, so the project wouldn't build.";
        }
        if (frontEnd == "razor" && name == "_")
        {
            return "it is '_', which doesn't build with the Razor front end.";
        }
        return null;
    }

    /// <summary>
    /// A name-derived valid project name: invalid characters split words, each word is capitalized, dot-separated
    /// parts stay parts, a leading digit gets an underscore, and a part that would clash with a template name gets
    /// a "Site" suffix. The result always passes <see cref="ValidateNameSyntax"/> and <see cref="NameProblem"/>.
    /// </summary>
    internal static string SuggestName(string input, string frontEnd, string starter)
    {
        var segments = new List<string>();
        foreach (var raw in input.Split('.'))
        {
            var builder = new StringBuilder();
            var newWord = true;
            foreach (var c in raw)
            {
                if (char.IsAsciiLetterOrDigit(c))
                {
                    builder.Append(newWord ? char.ToUpperInvariant(c) : c);
                    newWord = false;
                }
                else
                {
                    newWord = true;
                }
            }
            if (builder.Length == 0)
            {
                continue;
            }
            var segment = builder.ToString();
            if (char.IsDigit(segment[0]))
            {
                segment = "_" + segment;
            }
            if (DeviceNames.Contains(segment))
            {
                segment += "Site";
            }
            segments.Add(segment);
        }
        if (segments.Count == 0)
        {
            return "Example";
        }
        var candidate = string.Join('.', segments);
        if (IsValidName(candidate, frontEnd, starter))
        {
            return candidate;
        }
        var parts = candidate.Split('.');
        for (var i = 0; i < parts.Length; i++)
        {
            var trial = parts.ToArray();
            trial[i] += "Site";
            var trialName = string.Join('.', trial);
            if (IsValidName(trialName, frontEnd, starter))
            {
                return trialName;
            }
        }
        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] += "Site";
        }
        var allFixed = string.Join('.', parts);
        return IsValidName(allFixed, frontEnd, starter) ? allFixed : "Example";
    }

    private static bool IsValidName(string name, string frontEnd, string starter) =>
        ValidateNameSyntax(name) is null && NameProblem(name, frontEnd, starter) is null;

    private static CliProblemException InvalidName(CliContext context, NewOptions options, string name, string problem, NewChoices choices)
    {
        var suggestion = SuggestName(name, choices.FrontEnd, choices.Starter);
        string? fix = null;
        if (options.FrontEnd is not null && options.Storage is not null)
        {
            var fixedChoices = choices with { Name = suggestion };
            fix = EquivalentCommand(context, fixedChoices, NonDefaultOutput(context, fixedChoices, options.Output));
        }
        return new CliProblemException(new CliProblem("usage", "invalidName",
            $"'{name}' isn't a valid project name: {problem}",
            Hint: $"Use letters A to Z, digits, underscores and dots, such as Example or Acme.Site. Did you mean '{suggestion}'?",
            Fix: fix is null ? null : CliProblem.Command(fix)));
    }

    private static string? ValidateChoice(string? value, string option, IReadOnlyList<NewChoiceValue> choices)
    {
        if (value is null)
        {
            return null;
        }
        if (choices.Any(c => c.Value == value))
        {
            return value;
        }
        var allowed = string.Join(", ", choices.Select(c => c.Value));
        throw new CliProblemException(new CliProblem("usage", "badInput",
            $"{option} '{value}' isn't one of: {allowed}.",
            Hint: $"Pass {option} with one of: {allowed}."));
    }

    private static bool? ValidateSkill(string? value)
    {
        if (value is null)
        {
            return null;
        }
        return value.ToLowerInvariant() switch
        {
            "true" => true,
            "false" => false,
            _ => throw new CliProblemException(new CliProblem("usage", "badInput",
                $"--skill '{value}' isn't true or false.",
                Hint: "Pass --skill true or --skill false.")),
        };
    }

    private static int? ValidatePort(int? value, string option)
    {
        if (value is null)
        {
            return null;
        }
        if (value is < 1 or > 65535)
        {
            throw new CliProblemException(new CliProblem("usage", "badInput",
                $"{option} {value} isn't a port.",
                Hint: "Use a port from 1 to 65535."));
        }
        return value;
    }

    private static void CheckTarget(CliContext context, string target)
    {
        if (File.Exists(target))
        {
            throw new CliProblemException(new CliProblem("conflict", "targetExists",
                $"{context.Display(target)} is a file, not a folder.",
                Hint: "Choose another name or --output. aronia new never deletes or overwrites files.",
                Details: new JsonObject { ["path"] = target }));
        }
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            throw new CliProblemException(new CliProblem("conflict", "targetNotEmpty",
                $"{context.Display(target)} already exists and isn't empty.",
                Hint: "Choose another name or --output, or empty that folder yourself. aronia new never deletes or overwrites files.",
                Details: new JsonObject { ["path"] = target }));
        }
    }

    private static CliProblemException ChoicesNeeded(NewOptions options, IReadOnlyList<NewQuestion> missing, bool isAgent)
    {
        var list = new JsonArray();
        foreach (var item in missing)
        {
            list.Add((JsonNode)QuestionJson(item));
        }
        var example = ChoicesExample(options);
        var hint = $"Ask the user for these choices, then pass them as options, for example: {example}.";
        if (!isAgent)
        {
            hint += " --yes takes the template's defaults for everything but the name.";
        }
        return new CliProblemException(new CliProblem("usage", "choicesNeeded",
            "The new project needs choices this command can't ask for here.",
            Hint: hint,
            Details: new JsonObject
            {
                ["missing"] = list,
                ["optional"] = new JsonArray((JsonNode)QuestionJson(StarterSpec)),
                ["example"] = example,
            }));
    }

    private static JsonObject QuestionJson(NewQuestion item)
    {
        var choices = new JsonArray();
        var descriptions = new JsonObject();
        foreach (var choice in item.Choices)
        {
            choices.Add((JsonNode)choice.Value);
            descriptions[choice.Value] = choice.Description;
        }
        return new JsonObject
        {
            ["option"] = item.Option,
            ["question"] = item.Question,
            ["choices"] = choices,
            ["descriptions"] = descriptions,
            ["default"] = item.Default is null ? null : JsonValue.Create(item.Default),
        };
    }

    /// <summary>
    /// The shape of a complete command for a choicesNeeded hint: missing required choices are placeholders, and
    /// every option that was given stays.
    /// </summary>
    internal static string ChoicesExample(NewOptions options)
    {
        var parts = new List<string>
        {
            CommandPrefix(),
            "new",
            options.Name ?? "<name>",
            "--frontend", options.FrontEnd ?? $"<{string.Join('|', FrontEnds.Select(c => c.Value))}>",
            "--storage", options.Storage ?? $"<{string.Join('|', Storages.Select(c => c.Value))}>",
        };
        if (options.Starter is not null)
        {
            parts.Add("--starter");
            parts.Add(options.Starter);
        }
        if (options.Skill is not null)
        {
            parts.Add("--skill");
            parts.Add(options.Skill);
        }
        if (options.CmsPort is not null)
        {
            parts.Add("--cms-port");
            parts.Add(options.CmsPort.Value.ToString(CultureInfo.InvariantCulture));
        }
        if (options.WebPort is not null)
        {
            parts.Add("--web-port");
            parts.Add(options.WebPort.Value.ToString(CultureInfo.InvariantCulture));
        }
        if (options.Output is not null)
        {
            parts.Add("--output");
            parts.Add(ShellText.Quote(options.Output));
        }
        return string.Join(' ', parts);
    }

    private static IReadOnlyList<PromptChoice> PromptChoices(IReadOnlyList<NewChoiceValue> choices) =>
        [.. choices.Select(c => new PromptChoice(c.Value, c.Value, c.Description))];

    private static int IndexOf(IReadOnlyList<NewChoiceValue> choices, string value)
    {
        for (var i = 0; i < choices.Count; i++)
        {
            if (choices[i].Value == value)
            {
                return i;
            }
        }
        return 0;
    }
}
