using System.CommandLine;
using System.Text.Json.Nodes;
using Aronia.Cli.Commands;
using Aronia.Cli.Config;
using Aronia.Cli.Host;
using Aronia.Cli.Output;

namespace Aronia.Cli.Skill;

/// <summary><c>aronia skill install|print</c> (docs/spec/08-agents.md#skills-and-agent-documentation).</summary>
internal static class SkillCommands
{
    public static Command Create(CliContext context, Func<CliOutput> output, Func<Command> root)
    {
        var user = new Option<bool>("--user") { Description = "Install into your user skills (~/.claude/skills/aronia), for every project, instead of .claude/skills/aronia beside aronia.json." };
        var repo = new Option<bool>("--repo") { Description = "Install beside aronia.json, as without it, but fail when there is none." };
        var outDir = new Option<string?>("--out", "-o") { Description = "Write SKILL.md and reference.md into this folder instead of .claude/skills/aronia beside aronia.json.", HelpName = "dir" };
        var force = new Option<bool>("--force") { Description = "Overwrite an installed copy that has local edits." };
        var install = new Command("install", "Write the agent skill (SKILL.md and reference.md, from the host's catalog and this project's schema) into the project's .claude/skills/aronia, beside aronia.json (without one, into your user skills). An installed copy with local edits is kept unless --force.")
        {
            user, repo, outDir, force,
        };
        install.Validators.Add(result =>
        {
            if (result.GetValue(user) && result.GetValue(repo))
            {
                result.AddError("--user and --repo name different folders: pass one of them.");
            }
            if (result.GetValue(outDir) is not null && (result.GetValue(user) || result.GetValue(repo)))
            {
                result.AddError("--out names the folder itself: pass it instead of --user or --repo.");
            }
            if (result.GetValue(outDir) is { } folder && string.IsNullOrWhiteSpace(folder))
            {
                result.AddError("--out needs a folder.");
            }
        });
        Verb.Connected(install, context, output, async (parse, connection, ct) =>
        {
            var skill = await GenerateAsync(connection, root(), ct).ConfigureAwait(false);
            var folder = parse.GetValue(outDir) is { Length: > 0 } outFolder ? context.ResolvePath(outFolder)
                : parse.GetValue(user) ? UserFolder(context)
                : ProjectFolder(connection) ?? (parse.GetValue(repo)
                    ? throw new CliProblemException(new CliProblem("usage", "noConfig", "--repo installs beside aronia.json, and there is none here or above."))
                    : UserFolder(context));
            var skillPath = Path.Combine(folder, "SKILL.md");
            var state = State(folder, skill);
            if (state == "edited" && !parse.GetValue(force))
            {
                var reinstall = parse.GetValue(user) ? " --user"
                    : parse.GetValue(outDir) is { Length: > 0 } requested ? $" --out {QuoteArgument(requested)}" : "";
                throw new CliProblemException(new CliProblem("conflict", "skillEdited", $"{context.Display(skillPath)} has local edits, so it wasn't overwritten.",
                    Hint: "Keep your edits elsewhere and reinstall, or overwrite them.", Fix: Invocation.Fix($"skill install{reinstall} --force")));
            }
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(skillPath, skill.SkillMd, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(folder, "reference.md"), skill.ReferenceMd, ct).ConfigureAwait(false);
            if (folder != UserFolder(context) && Overriding(context) is { } overriding)
            {
                output().Warnings.Add(overriding);
            }
            if (folder != UserFolder(context) && OutsideRepositoryRoot(context, connection.Config, folder) is { } outside)
            {
                output().Warnings.Add(outside);
            }
            return Exec.Print(output(), new JsonObject { ["path"] = context.Display(folder), ["hash"] = skill.Hash, ["previous"] = state },
                text: $"Installed the aronia skill in {context.Display(folder)} ({(state == "current" ? "it was current" : state == "missing" ? "new" : "updated")}).");
        });

        var print = new Command("print", "Print the agent skill (SKILL.md, then reference.md), for agents without skill support.");
        Verb.Connected(print, context, output, async (parse, connection, ct) =>
        {
            var skill = await GenerateAsync(connection, root(), ct).ConfigureAwait(false);
            return Exec.Print(output(), new JsonObject { ["skill"] = skill.SkillMd, ["reference"] = skill.ReferenceMd, ["hash"] = skill.Hash }, full: true,
                text: skill.SkillMd + "\n" + skill.ReferenceMd);
        });
        return new Command("skill", "The agent skill for coding agents: install or print it.") { install, print };
    }

    public static async Task<GeneratedSkill> GenerateAsync(Connection connection, Command root, CancellationToken ct)
    {
        await connection.SignInAsync(ct).ConfigureAwait(false);
        var catalog = await connection.CatalogAsync(ct).ConfigureAwait(false);
        var schema = await FieldValues.SchemaAsync(connection, ct).ConfigureAwait(false);
        return SkillGenerator.Generate(root, catalog.Operations, schema, connection.Config?.ModelDirectory is not null, SkillFrontEnds.Detect(connection.Config));
    }

    /// <summary>The repository root's skill folder when aronia.json is in a subfolder of a git repository; null otherwise.</summary>
    public static string? GitRootSkillFolder(ProjectConfig? config)
    {
        if (config is null)
        {
            return null;
        }
        var root = SkillFrontEnds.GitRoot(config.Directory);
        return root is null || SkillFrontEnds.SamePath(root, config.Directory) ? null : Path.Combine(root, ".claude", "skills", "aronia");
    }

    /// <summary>When the skill isn't at a git repository root above aronia.json (and none is there already): the warning with the exact command that would write one there.</summary>
    public static string? OutsideRepositoryRoot(CliContext context, ProjectConfig? config, string folder)
    {
        if (config is null || GitRootSkillFolder(config) is not { } rootSkill)
        {
            return null;
        }
        if (SkillFrontEnds.SamePath(rootSkill, folder) || File.Exists(Path.Combine(rootSkill, "SKILL.md")))
        {
            return null;
        }
        var relative = Path.GetRelativePath(context.WorkingDirectory, rootSkill).Replace('\\', '/');
        var repository = Path.GetDirectoryName(Path.GetDirectoryName(rootSkill))!;
        return $"aronia.json is in {context.Display(config.Directory)}, a subfolder of the git repository at {context.Display(Path.GetDirectoryName(repository)!)}: an agent started at the repository root won't find the skill in {context.Display(folder)}. Write it at the root too with: {Invocation.Command($"skill install --out {QuoteArgument(relative)}")}";
    }

    internal static string QuoteArgument(string value) =>
        value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || "-_./".Contains(c, StringComparison.Ordinal))
            ? value
            : $"'{value.Replace("'", "'\\''", StringComparison.Ordinal)}'";

    /// <summary>The project's skill folder, beside aronia.json; null without one.</summary>
    public static string? ProjectFolder(Connection connection) =>
        connection.Config is { } config ? Path.Combine(config.Directory, ".claude", "skills", "aronia") : null;

    /// <summary>The user's skill folder, which every project's sessions read.</summary>
    public static string UserFolder(CliContext context)
    {
        var home = context.GetEnvironmentVariable("HOME") ?? context.GetEnvironmentVariable("USERPROFILE") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".claude", "skills", "aronia");
    }

    /// <summary>
    /// What to say beside a project's copy when the user's skills hold one too: agents prefer the user's copy of a skill
    /// over a project's of the same name, so they would read another project's model. Null without one.
    /// </summary>
    public static string? Overriding(CliContext context)
    {
        var folder = UserFolder(context);
        return File.Exists(Path.Combine(folder, "SKILL.md"))
            ? $"{context.Display(folder)} holds an aronia skill too, and agents read it instead of this project's. Remove that folder to use the project's."
            : null;
    }

    /// <summary>
    /// An installed copy's state against <paramref name="skill"/>: <c>missing</c>, <c>current</c>, <c>stale</c> (generated
    /// from another catalog, schema or CLI) or <c>edited</c> (its files aren't what its recorded hash was generated as).
    /// </summary>
    public static string State(string folder, GeneratedSkill? skill)
    {
        var skillPath = Path.Combine(folder, "SKILL.md");
        if (!File.Exists(skillPath))
        {
            return "missing";
        }
        var installed = File.ReadAllText(skillPath);
        var reference = File.Exists(Path.Combine(folder, "reference.md")) ? File.ReadAllText(Path.Combine(folder, "reference.md")) : "";
        if (skill is not null && installed == skill.SkillMd && reference == skill.ReferenceMd)
        {
            return "current";
        }
        var recorded = SkillGenerator.RecordedHash(installed);
        var body = installed.Split("\n---\n", 2) is { Length: 2 } parts ? parts[1].TrimStart('\n') : installed;
        var actual = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body + "\n\u0000\n" + reference)))[..32];
        return recorded != actual ? "edited" : "stale";
    }
}
