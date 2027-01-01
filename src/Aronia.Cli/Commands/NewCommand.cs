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

    internal const string NameQuestion = "What is the project called?";
    internal const string FrontEndQuestion = "Which front end?";
    internal const string StorageQuestion = "Where is the content kept?";
    internal const string StarterQuestion = "What does the project start with?";
    internal const string SkillQuestion = "Add the Aronia skill for coding agents?";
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
        new("true", "yes", "Adds the Aronia skill for coding agents (.claude/skills/aronia), generated from this project's model."),
        new("false", "no", "Writes no skill files."),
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
            Description = "Add the Aronia skill for coding agents (.claude/skills/aronia): true or false. Default: true.",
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
        // Everything given is checked before a question or a process.
        var frontEndGiven = ValidateChoice(options.FrontEnd, "--frontend", FrontEnds);
        var storageGiven = ValidateChoice(options.Storage, "--storage", Storages);
        var starterGiven = ValidateChoice(options.Starter, "--starter", Starters);
        var skillGiven = ValidateSkill(options.Skill);
        var cmsPort = ValidatePort(options.CmsPort, "--cms-port") ?? DefaultCmsPort;
        var webPort = ValidatePort(options.WebPort, "--web-port") ?? DefaultWebPort;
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
                throw InvalidName(context, options, name, syntaxProblem,
                    frontEndGiven ?? DefaultFrontEnd, starterGiven ?? DefaultStarter,
                    frontEndGiven, storageGiven, starterGiven ?? DefaultStarter, skillGiven, cmsPort, webPort);
            }
            initialName = SuggestName(name, frontEndGiven ?? DefaultFrontEnd, starterGiven ?? DefaultStarter);
            nameError = $"'{name}' isn't a valid project name: {syntaxProblem}";
            name = null;
        }

        string frontEnd, storage, starter;
        bool skill;
        if (interactive)
        {
            var checkFrontEnd = frontEndGiven ?? DefaultFrontEnd;
            var checkStarter = starterGiven ?? DefaultStarter;
            string? ValidateName(string value) =>
                ValidateNameSyntax(value) ?? NameProblem(value, checkFrontEnd, checkStarter)?.Problem.Message;
            string? Suggest(string value) => SuggestName(value, checkFrontEnd, checkStarter);
            if (name is null)
            {
                name = await prompt.AskTextAsync(NameQuestion, initialName, ValidateName, cancellationToken, nameError, Suggest).ConfigureAwait(false);
            }
            frontEnd = frontEndGiven ?? (await prompt.AskChoiceAsync(FrontEndQuestion, PromptChoices(FrontEnds), IndexOf(FrontEnds, DefaultFrontEnd), cancellationToken).ConfigureAwait(false)).Value;
            storage = storageGiven ?? (await prompt.AskChoiceAsync(StorageQuestion, PromptChoices(Storages), IndexOf(Storages, DefaultStorage), cancellationToken).ConfigureAwait(false)).Value;
            starter = starterGiven ?? (await prompt.AskChoiceAsync(StarterQuestion, PromptChoices(Starters), IndexOf(Starters, DefaultStarter), cancellationToken).ConfigureAwait(false)).Value;
            skill = skillGiven ?? (await prompt.AskChoiceAsync(SkillQuestion, SkillPromptChoices, 0, cancellationToken).ConfigureAwait(false)).Value == "true";
        }
        else if (options.Yes)
        {
            if (name is null)
            {
                throw ChoicesNeeded(options, [NameSpec]);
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
                throw ChoicesNeeded(options, missing);
            }
            frontEnd = frontEndGiven!;
            storage = storageGiven!;
            starter = starterGiven ?? DefaultStarter;
            skill = skillGiven ?? DefaultSkill;
        }

        if (name is null)
        {
            throw new CliProblemException(new CliProblem("usage", "invalidName",
                "Enter a name, such as Example or Acme.Site.",
                Hint: "Use letters, digits, underscores and dots, such as Example or Acme.Site."));
        }
        if (NameProblem(name, frontEnd, starter) is { } nameProblem)
        {
            if (!interactive)
            {
                throw InvalidName(context, options, name, nameProblem.Problem.Message,
                    frontEnd, starter, frontEndGiven, storageGiven, starter, skill, cmsPort, webPort);
            }
            var chosenFrontEnd = frontEnd;
            var chosenStarter = starter;
            string? ValidateChosenName(string value) =>
                ValidateNameSyntax(value) ?? NameProblem(value, chosenFrontEnd, chosenStarter)?.Problem.Message;
            name = await prompt.AskTextAsync(NameQuestion, SuggestName(name, chosenFrontEnd, chosenStarter),
                ValidateChosenName, cancellationToken, nameProblem.Problem.Message,
                value => SuggestName(value, chosenFrontEnd, chosenStarter)).ConfigureAwait(false);
        }
        var choices = new NewChoices(name, frontEnd, storage, starter, skill, cmsPort, webPort);
        var target = Path.GetFullPath(options.Output is not null ? context.ResolvePath(options.Output) : Path.Combine(context.WorkingDirectory, name));
        CheckTarget(context, target);
        // Where the template comes from is checked before dotnet runs: a missing ARONIA_TEMPLATE_SOURCE fails at once.
        var templateSource = TemplateHive.ResolveSource(context, CliOutput.Version);

        await CheckDotNetAsync(context, cancellationToken).ConfigureAwait(false);
        var hive = await TemplateHive.EnsureAsync(context, output, templateSource, cancellationToken).ConfigureAwait(false);
        // Something may have appeared in the folder while the template installed.
        CheckTarget(context, target);

        var generate = GenerateCommand(context, choices, target, hive.HivePath);
        var generated = await TemplateHive.RunAsync(context, generate, cancellationToken).ConfigureAwait(false);
        if (generated.ExitCode != 0)
        {
            throw new CliProblemException(new CliProblem("internal", "projectCreationFailed",
                $"dotnet new aronia failed (exit code {generated.ExitCode}).",
                Hint: "Its output is in details.output. Whatever it wrote stays in the folder: aronia new never deletes files.",
                Details: TemplateHive.Details(generate, generated)));
        }

        var restore = new ProcessCommand("dotnet", ["tool", "restore"], target);
        var restored = await TemplateHive.RunAsync(context, restore, cancellationToken).ConfigureAwait(false);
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
        var start = await prompt.AskChoiceAsync(StartDevQuestion, StartDevPromptChoices, 0, cancellationToken).ConfigureAwait(false);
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
            ProcessText.Quote(choices.Name),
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
            parts.Add(ProcessText.Quote(outputOption));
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
            $"cd {ProcessText.Quote(context.Display(target))}",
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

    internal static ProcessCommand GenerateCommand(CliContext context, NewChoices choices, string target, string hive) =>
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
        ], context.WorkingDirectory);

    internal static async Task CheckDotNetAsync(CliContext context, CancellationToken cancellationToken)
    {
        var command = new ProcessCommand("dotnet", ["--version"], context.WorkingDirectory);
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
                Hint: DotNetInstallHint,
                Details: TemplateHive.Details(command, result)));
        }
        var first = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        if (!Version.TryParse(first.Split('-', '+')[0], out var version))
        {
            throw new CliProblemException(new CliProblem("usage", "dotnetTooOld",
                $"Couldn't read the .NET SDK version from dotnet --version ('{first}').",
                Hint: DotNetInstallHint,
                Details: TemplateHive.Details(command, result)));
        }
        if (version.Major < 10)
        {
            throw new CliProblemException(new CliProblem("usage", "dotnetTooOld",
                $"The .NET SDK is {first}; Aronia needs the .NET 10 SDK or later.",
                Hint: DotNetInstallHint));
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
                return $"'{part}' must start with a letter or an underscore.";
            }
            if (!part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                return $"'{part}' can use only letters, digits and underscores (and dots between parts).";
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
    /// type the template's generated code uses, so the project's namespace shadows the type. Null when it builds.
    /// </summary>
    internal static CliProblemException? NameProblem(string name, string frontEnd, string starter)
    {
        var parts = name.Split('.');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var used = ModelTypeNames.Contains(part)
                || (starter == "blog" && BlogTypeNames.Contains(part))
                || (i == 0 && part == ProgramName)
                || (frontEnd == "razor" && RazorAnyPartNames.Contains(part))
                || (frontEnd == "razor" && i == 0 && RazorFirstPartNames.Contains(part));
            if (used)
            {
                return new CliProblemException(new CliProblem("usage", "invalidName",
                    $"The name '{name}' includes '{part}', which is a name the template's code uses, so the project wouldn't build.",
                    Hint: "Choose another name, such as Example or Acme.Site."));
            }
        }
        if (frontEnd == "razor" && RazorFolderNames.Contains(parts[0]))
        {
            return new CliProblemException(new CliProblem("usage", "invalidName",
                $"The name '{name}' starts with '{parts[0]}', which is a folder of the Razor host, so the project wouldn't build.",
                Hint: "Choose another name, such as Example or Acme.Site."));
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

    private static CliProblemException InvalidName(CliContext context, NewOptions options, string name, string problem,
        string suggestFrontEnd, string suggestStarter, string? fixFrontEnd, string? fixStorage,
        string starter, bool? skill, int cmsPort, int webPort)
    {
        var suggestion = SuggestName(name, suggestFrontEnd, suggestStarter);
        string? fix = null;
        if (fixFrontEnd is not null && fixStorage is not null)
        {
            var choices = new NewChoices(suggestion, fixFrontEnd, fixStorage, starter,
                skill ?? DefaultSkill, cmsPort, webPort);
            fix = EquivalentCommand(context, choices, NonDefaultOutput(context, choices, options.Output));
        }
        return new CliProblemException(new CliProblem("usage", "invalidName",
            $"'{name}' isn't a valid project name: {problem}",
            Hint: $"Use letters, digits, underscores and dots, such as Example or Acme.Site. Did you mean '{suggestion}'?",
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

    private static CliProblemException ChoicesNeeded(NewOptions options, IReadOnlyList<NewQuestion> missing)
    {
        var list = new JsonArray();
        foreach (var item in missing)
        {
            var choices = new JsonArray();
            var descriptions = new JsonObject();
            foreach (var choice in item.Choices)
            {
                choices.Add((JsonNode)choice.Value);
                descriptions[choice.Value] = choice.Description;
            }
            list.Add((JsonNode)new JsonObject
            {
                ["option"] = item.Option,
                ["question"] = item.Question,
                ["choices"] = choices,
                ["descriptions"] = descriptions,
                ["default"] = item.Default is null ? null : JsonValue.Create(item.Default),
            });
        }
        var example = ChoicesExample(options);
        return new CliProblemException(new CliProblem("usage", "choicesNeeded",
            "The new project needs choices this command can't ask for here.",
            Hint: $"Ask the user for these choices, then pass them as options, for example: {example}. --yes takes the template's defaults for everything but the name.",
            Details: new JsonObject { ["missing"] = list, ["example"] = example }));
    }

    /// <summary>The shape of a complete command for a choicesNeeded hint: missing choices are placeholders, given ones stay.</summary>
    internal static string ChoicesExample(NewOptions options)
    {
        var parts = new List<string>
        {
            Invocation.Prefix,
            "new",
            options.Name ?? "<name>",
            "--frontend", options.FrontEnd ?? $"<{string.Join('|', FrontEnds.Select(c => c.Value))}>",
            "--storage", options.Storage ?? $"<{string.Join('|', Storages.Select(c => c.Value))}>",
        };
        if (options.Output is not null)
        {
            parts.Add("--output");
            parts.Add(ProcessText.Quote(options.Output));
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
