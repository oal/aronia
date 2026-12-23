using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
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
        return SkillGenerator.Generate(root, catalog.Operations, schema, connection.Config?.ModelDirectory is not null, FrontEnd(connection.Config));
    }

    /// <summary>The project's front end from its files: package.json dependencies as JSON and csproj reference items;
    /// more than one or a malformed package.json is Unknown rather than a guess.</summary>
    public static SkillFrontEnd FrontEnd(ProjectConfig? config)
    {
        if (config is null)
        {
            return SkillFrontEnd.Unknown;
        }
        var root = GitRootAbove(config.Directory) ?? config.Directory;
        var directories = new List<string>();
        void AddWithin(string path)
        {
            if (Within(root, path) && Directory.Exists(path) && !directories.Contains(path, StringComparer.Ordinal))
            {
                directories.Add(path);
            }
        }
        if (config.DevWeb is not null)
        {
            AddWithin(config.DevWeb);
        }
        AddWithin(Path.Combine(config.Directory, "web"));
        AddWithin(Path.Combine(config.Directory, "web-astro"));
        if (config.CodegenOutput is not null)
        {
            var start = new DirectoryInfo(Path.GetDirectoryName(config.CodegenOutput) ?? config.Directory);
            for (var dir = start; dir is not null; dir = dir.Parent)
            {
                AddWithin(dir.FullName);
                if (SamePath(dir.FullName, root))
                {
                    break;
                }
            }
        }
        var found = new HashSet<SkillFrontEnd>();
        var foundPackage = false;
        foreach (var directory in directories)
        {
            var package = Path.Combine(directory, "package.json");
            if (!File.Exists(package))
            {
                continue;
            }
            foundPackage = true;
            string text;
            try
            {
                text = File.ReadAllText(package);
            }
            catch (IOException)
            {
                return SkillFrontEnd.Unknown;
            }
            catch (UnauthorizedAccessException)
            {
                return SkillFrontEnd.Unknown;
            }
            try
            {
                using var document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return SkillFrontEnd.Unknown;
                }
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var section in new[] { "dependencies", "devDependencies", "peerDependencies", "optionalDependencies" })
                {
                    if (document.RootElement.TryGetProperty(section, out var dependencies) && dependencies.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var property in dependencies.EnumerateObject())
                        {
                            names.Add(property.Name);
                        }
                    }
                }
                if (names.Contains("@aronia-cms/astro"))
                {
                    found.Add(SkillFrontEnd.Astro);
                }
                if (names.Contains("@aronia-cms/tanstack-start") || names.Contains("@aronia-cms/react"))
                {
                    found.Add(SkillFrontEnd.TanStack);
                }
            }
            catch (JsonException)
            {
                return SkillFrontEnd.Unknown;
            }
        }
        if (HostIsRazor(config, root))
        {
            found.Add(SkillFrontEnd.Razor);
        }
        if (found.Count != 1)
        {
            if (found.Count > 1 || foundPackage || config.DevWeb is not null || config.CodegenOutput is not null)
            {
                return SkillFrontEnd.Unknown;
            }
            return SkillFrontEnd.None;
        }
        return found.First();
    }

    private static bool HostIsRazor(ProjectConfig config, string root)
    {
        var directories = new List<string>();
        void AddWithin(string path)
        {
            if (Within(root, path) && Directory.Exists(path) && !directories.Contains(path, StringComparer.Ordinal))
            {
                directories.Add(path);
            }
        }
        if (config.DevHost is not null)
        {
            AddWithin(config.DevHost);
        }
        else
        {
            AddWithin(config.Directory);
            try
            {
                if (Directory.Exists(config.Directory) && Within(root, config.Directory))
                {
                    foreach (var child in Directory.EnumerateDirectories(config.Directory))
                    {
                        if (Path.GetFileName(child) is not ("bin" or "obj" or "node_modules"))
                        {
                            AddWithin(child);
                        }
                    }
                }
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
        try
        {
            foreach (var directory in directories)
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*.csproj", SearchOption.TopDirectoryOnly))
                {
                    if (CsprojIsRazor(file))
                    {
                        return true;
                    }
                }
            }
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        return false;
    }

    private static bool CsprojIsRazor(string file)
    {
        try
        {
            var project = XDocument.Load(file);
            foreach (var element in project.Descendants())
            {
                if (element.Name.LocalName == "AroniaRazorProject" && string.Equals(element.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                if (element.Name.LocalName is not ("PackageReference" or "ProjectReference"))
                {
                    continue;
                }
                var include = ((string?)element.Attribute("Include") ?? (string?)element.Attribute("Update"))?.Trim();
                if (string.IsNullOrEmpty(include))
                {
                    continue;
                }
                if (element.Name.LocalName == "PackageReference" && string.Equals(include, "Aronia.Razor", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                if (element.Name.LocalName == "ProjectReference"
                    && (string.Equals(Path.GetFileNameWithoutExtension(include.Replace('\\', '/')), "Aronia.Razor", StringComparison.OrdinalIgnoreCase)
                        || include.Contains("Aronia.Razor", StringComparison.Ordinal)))
                {
                    return true;
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (System.Xml.XmlException)
        {
        }
        return false;
    }

    private static bool Within(string root, string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var boundary = TrimPath(root);
            var candidate = TrimPath(full);
            return string.Equals(candidate, boundary, StringComparison.Ordinal)
                || candidate.StartsWith(boundary + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || candidate.StartsWith(boundary + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(TrimPath(left), TrimPath(right), StringComparison.Ordinal);

    private static string TrimPath(string path)
    {
        var full = Path.GetFullPath(path);
        var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 ? full : trimmed;
    }

    /// <summary>The repository root's skill folder when aronia.json is in a subfolder of a git repository; null otherwise.</summary>
    public static string? GitRootSkillFolder(ProjectConfig? config)
    {
        if (config is null)
        {
            return null;
        }
        var root = GitRootAbove(config.Directory);
        return root is null || SamePath(root, config.Directory) ? null : Path.Combine(root, ".claude", "skills", "aronia");
    }

    /// <summary>When the skill isn't at a git repository root above aronia.json (and none is there already): the warning with the exact command that would write one there.</summary>
    public static string? OutsideRepositoryRoot(CliContext context, ProjectConfig? config, string folder)
    {
        if (config is null || GitRootSkillFolder(config) is not { } rootSkill)
        {
            return null;
        }
        if (SamePath(rootSkill, folder) || File.Exists(Path.Combine(rootSkill, "SKILL.md")))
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

    private static string? GitRootAbove(string directory)
    {
        try
        {
            for (var dir = new DirectoryInfo(directory); dir is not null; dir = dir.Parent)
            {
                var marker = Path.Combine(dir.FullName, ".git");
                if (Directory.Exists(marker) || File.Exists(marker))
                {
                    return dir.FullName;
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        return null;
    }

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
