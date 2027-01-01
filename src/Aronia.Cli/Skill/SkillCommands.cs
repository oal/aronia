using System.CommandLine;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Commands;
using Aronia.Cli.Config;
using Aronia.Cli.Host;
using Aronia.Cli.Output;

namespace Aronia.Cli.Skill;

/// <summary><c>aronia skill install|print</c> (docs/spec/08-agents.md#skills-and-agent-documentation).</summary>
internal static class SkillCommands
{
    /// <summary>The two skill folders, relative to a project or a user's home: Claude Code's and the shared one.</summary>
    public static readonly IReadOnlyList<string> SkillFolders =
    [
        Path.Combine(".claude", "skills", "aronia"),
        Path.Combine(".agents", "skills", "aronia"),
    ];

    public static Command Create(CliContext context, Func<CliOutput> output, Func<Command> root)
    {
        var user = new Option<bool>("--user") { Description = "Install into your user folders (~/.claude/skills/aronia and ~/.agents/skills/aronia), for every project, and touch no AGENTS.md or CLAUDE.md." };
        var repo = new Option<bool>("--repo") { Description = "Install beside aronia.json, as without it, but fail when there is none." };
        var outDir = new Option<string?>("--out", "-o") { Description = "Write SKILL.md and reference.md into this folder only, instead of the project's skill folders and AGENTS.md.", HelpName = "dir" };
        var force = new Option<bool>("--force") { Description = "Overwrite an installed copy or AGENTS.md block that has local edits." };
        var install = new Command("install", "Write the agent skill (SKILL.md and reference.md, from the host's catalog and this project's schema) into .claude/skills/aronia and .agents/skills/aronia beside aronia.json, and its block into AGENTS.md there (creating CLAUDE.md with @AGENTS.md when there is none). Without aronia.json, writes the skill into your user folders. Local edits are kept unless --force.")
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
            var block = AgentsDocument.Generate();
            var forceWanted = parse.GetValue(force);
            var requested = parse.GetValue(outDir);

            var folders = new List<string>();
            bool projectMode = false, userMode = false;
            string? projectDirectory = connection.Config?.Directory;
            if (requested is { Length: > 0 })
            {
                folders.Add(context.ResolvePath(requested));
            }
            else if (parse.GetValue(user))
            {
                userMode = true;
                folders.AddRange(UserFolders(context));
            }
            else if (projectDirectory is not null)
            {
                projectMode = true;
                folders.AddRange(ProjectFolders(projectDirectory));
            }
            else if (parse.GetValue(repo))
            {
                throw new CliProblemException(new CliProblem("usage", "noConfig", "--repo installs beside aronia.json, and there is none here or above."));
            }
            else
            {
                userMode = true;
                folders.AddRange(UserFolders(context));
            }

            // Only project targets are held inside the project: --user and --out follow links as before.
            var projectRoot = projectMode ? SkillFrontEnds.GitRoot(projectDirectory!) ?? projectDirectory! : null;
            var writes = new List<(string Path, string Display, string Content, AgentFile? Original, JsonObject Result)>();
            var results = new JsonArray();
            var editedSkill = new List<string>();
            var editedBlock = false;
            var malformedBlock = false;
            AgentsBlockStatus? blockStatus = null;
            var agentsPath = projectMode ? Path.Combine(projectDirectory!, AgentsDocument.FileName) : null;
            var claudePath = projectMode ? Path.Combine(projectDirectory!, AgentsDocument.ClaudeFileName) : null;

            // Check every folder, target, marker and link before writing anything, so a refusal leaves nothing half done.
            foreach (var folder in folders)
            {
                var skillPath = Path.Combine(folder, "SKILL.md");
                var referencePath = Path.Combine(folder, "reference.md");
                if (projectMode)
                {
                    CheckInsideProject(context, projectRoot!, skillPath);
                    CheckInsideProject(context, projectRoot!, referencePath);
                }
                var skillFile = AgentFiles.Read(skillPath, context.Display(skillPath));
                var referenceFile = AgentFiles.Read(referencePath, context.Display(referencePath));
                var state = skillFile is null ? "missing" : StateOf(skillFile.Text, referenceFile?.Text ?? "", skill);
                var entry = new JsonObject
                {
                    ["kind"] = "skill",
                    ["path"] = context.Display(folder),
                    ["state"] = state,
                    ["written"] = false,
                };
                results.Add((JsonNode)entry);
                if (state == "edited" && !forceWanted)
                {
                    editedSkill.Add(skillPath);
                }
                else if (state != "current")
                {
                    AgentFiles.CheckWritable(skillFile, skillPath, context.Display(skillPath));
                    AgentFiles.CheckWritable(referenceFile, referencePath, context.Display(referencePath));
                    writes.Add((skillPath, context.Display(skillPath), skill.SkillMd, skillFile, entry));
                    writes.Add((referencePath, context.Display(referencePath), skill.ReferenceMd, referenceFile, entry));
                }
            }

            if (projectMode)
            {
                var agentsFile = agentsPath!;
                var claudeFile = claudePath!;
                CheckInsideProject(context, projectRoot!, agentsFile);

                var existingAgentsFile = AgentFiles.Read(agentsFile, context.Display(agentsFile));
                var existingAgents = existingAgentsFile?.Text;
                blockStatus = AgentsDocument.State(existingAgents, block);
                var agentsEntry = new JsonObject
                {
                    ["kind"] = "agents",
                    ["path"] = context.Display(agentsFile),
                    ["state"] = BlockStateName(blockStatus.State),
                    ["written"] = false,
                };
                results.Add((JsonNode)agentsEntry);
                if (blockStatus.State == AgentsBlockState.Malformed)
                {
                    malformedBlock = true;
                }
                else if (blockStatus.State == AgentsBlockState.Edited && !forceWanted)
                {
                    editedBlock = true;
                }
                else if (blockStatus.State != AgentsBlockState.Current)
                {
                    var desired = AgentsDocument.Apply(existingAgents, block);
                    AgentFiles.CheckWritable(existingAgentsFile, agentsFile, context.Display(agentsFile));
                    writes.Add((agentsFile, context.Display(agentsFile), desired, existingAgentsFile, agentsEntry));
                }

                var claudeEntry = new JsonObject
                {
                    ["kind"] = "claude",
                    ["path"] = context.Display(claudeFile),
                    ["state"] = "current",
                    ["written"] = false,
                };
                results.Add((JsonNode)claudeEntry);
                string resolvedClaude, resolvedAgents;
                try
                {
                    resolvedClaude = Path.TrimEndingDirectorySeparator(RealPath.Of(claudeFile));
                    resolvedAgents = Path.TrimEndingDirectorySeparator(RealPath.Of(agentsFile));
                }
                catch (IOException e)
                {
                    throw new CliProblemException(new CliProblem("conflict", "symlinkLoop", $"Can't resolve {context.Display(claudeFile)}: {e.Message}"));
                }
                if (string.Equals(resolvedClaude, resolvedAgents, StringComparison.Ordinal))
                {
                    // CLAUDE.md and AGENTS.md are the same file (one links to the other): nothing to import.
                    claudeEntry["state"] = "current";
                }
                else if (AgentFiles.DanglingLinkTarget(claudeFile) is { } danglingTarget)
                {
                    throw new CliProblemException(new CliProblem("conflict", "symlinkDangling",
                        $"{context.Display(claudeFile)} is a symbolic link to {danglingTarget}, which doesn't exist, so nothing was written.",
                        Hint: "Remove the link or point it at an existing file."));
                }
                else if (File.Exists(resolvedClaude))
                {
                    // An existing CLAUDE.md is only read, never written, so a link out of the project is fine.
                    var claudeText = File.ReadAllText(resolvedClaude);
                    var imports = AgentsDocument.ClaudeImports(claudeText);
                    claudeEntry["state"] = imports ? "current" : "notImporting";
                    if (!imports)
                    {
                        output().Warnings.Add($"{context.Display(claudeFile)} exists and doesn't import AGENTS.md. Add the line {AgentsDocument.ClaudeImport} to it so agents read the project's rules.");
                    }
                }
                else
                {
                    CheckInsideProject(context, projectRoot!, claudeFile);
                    AgentFiles.CheckWritable(null, claudeFile, context.Display(claudeFile));
                    claudeEntry["state"] = "missing";
                    writes.Add((claudeFile, context.Display(claudeFile), AgentsDocument.ClaudeImport + "\n", null, claudeEntry));
                }
            }

            if (editedSkill.Count > 0)
            {
                var skillPath = editedSkill[0];
                var reinstall = requested is { Length: > 0 } ? $" --out {QuoteArgument(requested)}"
                    : userMode ? " --user" : "";
                throw new CliProblemException(new CliProblem("conflict", "skillEdited", $"{context.Display(skillPath)} has local edits, so it wasn't overwritten.",
                    Hint: "Keep your edits elsewhere and reinstall, or overwrite them.", Fix: Invocation.Fix($"skill install{reinstall} --force")));
            }
            if (malformedBlock)
            {
                throw new CliProblemException(new CliProblem("conflict", blockStatus!.Reason!, $"{context.Display(agentsPath!)} {blockStatus.Message}",
                    Hint: "Fix the markers by hand, then run the command again."));
            }
            if (editedBlock)
            {
                throw new CliProblemException(new CliProblem("conflict", "agentsBlockEdited",
                    $"{context.Display(agentsPath!)} has local edits in its aronia block, so it wasn't overwritten.",
                    Hint: "Keep your edits elsewhere and reinstall, or overwrite them.", Fix: Invocation.Fix("skill install --force")));
            }

            foreach (var (path, display, content, original, result) in writes)
            {
                var outcome = await AgentFiles.WriteAsync(path, display, content, original).ConfigureAwait(false);
                if (outcome == AgentWriteOutcome.Written)
                {
                    result["written"] = true;
                }
                else if (outcome == AgentWriteOutcome.Changed)
                {
                    output().Warnings.Add($"{display} changed while it was being written, so it was left as it is.");
                }
            }

            if (!userMode && Overriding(context) is { } overriding)
            {
                output().Warnings.Add(overriding);
            }
            if (projectMode && OutsideRepositoryRoot(context, connection.Config, folders[0]) is { } outside)
            {
                output().Warnings.Add(outside);
            }

            var data = new JsonObject
            {
                ["hash"] = skill.Hash,
                ["blockHash"] = block.Hash,
                ["paths"] = results,
            };
            var text = new StringBuilder("Installed the aronia agent files:\n");
            foreach (var result in results)
            {
                var entry = result!.AsObject();
                text.Append($"  {entry["path"]}: {((bool?)entry["written"] == true ? "wrote" : "kept")} ({(string?)entry["state"]})\n");
            }
            return Exec.Print(output(), data, text: text.ToString().TrimEnd('\n'));
        });

        var agentsOnly = new Option<bool>("--agents") { Description = "Print only the AGENTS.md block." };
        var print = new Command("print", "Print the agent files (SKILL.md, reference.md, then the AGENTS.md block), for agents without skill support.") { agentsOnly };
        Verb.Connected(print, context, output, async (parse, connection, ct) =>
        {
            var block = AgentsDocument.Generate();
            if (parse.GetValue(agentsOnly))
            {
                return Exec.Print(output(), new JsonObject
                {
                    ["agents"] = block.Text,
                    ["hash"] = block.Hash,
                }, full: true, text: block.Text);
            }
            var skill = await GenerateAsync(connection, root(), ct).ConfigureAwait(false);
            return Exec.Print(output(), new JsonObject
            {
                ["skill"] = skill.SkillMd,
                ["reference"] = skill.ReferenceMd,
                ["agents"] = block.Text,
                ["hash"] = skill.Hash,
            }, full: true, text: skill.SkillMd + "\n" + skill.ReferenceMd + "\n" + block.Text);
        });
        return new Command("skill", "The agent skill and AGENTS.md block for coding agents: install or print them.") { install, print };
    }

    public static async Task<GeneratedSkill> GenerateAsync(Connection connection, Command root, CancellationToken ct)
    {
        await connection.SignInAsync(ct).ConfigureAwait(false);
        var catalog = await connection.CatalogAsync(ct).ConfigureAwait(false);
        var schema = await FieldValues.SchemaAsync(connection, ct).ConfigureAwait(false);
        return SkillGenerator.Generate(root, catalog.Operations, schema, connection.Config?.ModelDirectory is not null, SkillFrontEnds.Detect(connection.Config));
    }

    public static string BlockStateName(AgentsBlockState state) => state switch
    {
        AgentsBlockState.Missing => "missing",
        AgentsBlockState.Current => "current",
        AgentsBlockState.Stale => "stale",
        AgentsBlockState.Edited => "edited",
        _ => "malformed",
    };

    /// <summary>The git repository root above aronia.json when it is in a subfolder; null otherwise.</summary>
    public static string? GitRootOfProject(ProjectConfig? config)
    {
        if (config is null)
        {
            return null;
        }
        var root = SkillFrontEnds.GitRoot(config.Directory);
        return root is null || SkillFrontEnds.SamePath(root, config.Directory) ? null : root;
    }

    /// <summary>The skill folders at the git repository root above a project in a subfolder; empty otherwise.</summary>
    public static IReadOnlyList<string> GitRootSkillFolders(ProjectConfig? config) =>
        GitRootOfProject(config) is { } root ? [.. SkillFolders.Select(folder => Path.Combine(root, folder))] : [];

    /// <summary>The AGENTS.md at the git repository root above a project in a subfolder; null otherwise.</summary>
    public static string? GitRootAgentsFile(ProjectConfig? config) =>
        GitRootOfProject(config) is { } root ? Path.Combine(root, AgentsDocument.FileName) : null;

    /// <summary>
    /// When the agent files aren't all at the git repository root above aronia.json: the warning with the exact
    /// commands that would write the skill copies there and where the block goes. Never writes there itself.
    /// </summary>
    public static string? OutsideRepositoryRoot(CliContext context, ProjectConfig? config, string folder)
    {
        if (config is null || GitRootOfProject(config) is not { } root)
        {
            return null;
        }
        var rootFolders = SkillFolders.Select(skillFolder => Path.Combine(root, skillFolder)).ToList();
        var rootAgents = Path.Combine(root, AgentsDocument.FileName);
        var hasRootBlock = File.Exists(rootAgents)
            && AgentsDocument.State(File.ReadAllText(rootAgents), AgentsDocument.Generate()).State != AgentsBlockState.Missing;
        if (hasRootBlock && rootFolders.All(rootFolder => File.Exists(Path.Combine(rootFolder, "SKILL.md"))))
        {
            return null;
        }
        var commands = rootFolders.Select(rootFolder =>
            Invocation.Command($"skill install --out {QuoteArgument(Path.GetRelativePath(context.WorkingDirectory, rootFolder).Replace('\\', '/'))}"));
        var agentsRelative = Path.GetRelativePath(context.WorkingDirectory, rootAgents).Replace('\\', '/');
        return $"aronia.json is in {context.Display(config.Directory)}, a subfolder of the git repository at {context.Display(root)}: an agent started at the repository root won't find the agent files in {context.Display(folder)}. Write them at the root too with: {string.Join(" and ", commands)}, and add the aronia block to {agentsRelative}.";
    }

    internal static string QuoteArgument(string value) =>
        value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || "-_./".Contains(c, StringComparison.Ordinal))
            ? value
            : $"'{value.Replace("'", "'\\''", StringComparison.Ordinal)}'";

    /// <summary>The project's skill folders, beside aronia.json.</summary>
    public static IReadOnlyList<string> ProjectFolders(string projectDirectory) =>
        [.. SkillFolders.Select(folder => Path.Combine(projectDirectory, folder))];

    /// <summary>The user's two skill folders.</summary>
    public static IReadOnlyList<string> UserFolders(CliContext context) =>
        [.. SkillFolders.Select(folder => Path.Combine(UserHome(context), folder))];

    /// <summary>The user's home folder (HOME, USERPROFILE, else the platform's).</summary>
    public static string UserHome(CliContext context) =>
        context.GetEnvironmentVariable("HOME") ?? context.GetEnvironmentVariable("USERPROFILE") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>
    /// What to say beside a project's copy when the user's skills hold one too: agents prefer the user's copy of a skill
    /// over a project's of the same name, so they would read another project's model. Null without one.
    /// </summary>
    public static string? Overriding(CliContext context)
    {
        var existing = UserFolders(context).Where(folder => File.Exists(Path.Combine(folder, "SKILL.md"))).ToList();
        return existing.Count > 0
            ? $"{string.Join(" and ", existing.Select(context.Display))} {(existing.Count == 1 ? "holds" : "hold")} an aronia skill too, and agents read it instead of this project's. Remove {(existing.Count == 1 ? "that folder" : "those folders")} to use the project's."
            : null;
    }

    /// <summary>
    /// An installed copy's state against <paramref name="skill"/>: <c>missing</c>, <c>current</c>, <c>stale</c> (generated
    /// from another catalog, schema or CLI) or <c>edited</c> (its files aren't what its recorded hash was generated as).
    /// Line endings are normalized, so a checkout with CRLF isn't reported as edited.
    /// </summary>
    public static string State(string folder, GeneratedSkill? skill)
    {
        var skillPath = Path.Combine(folder, "SKILL.md");
        if (!File.Exists(skillPath))
        {
            return "missing";
        }
        var referencePath = Path.Combine(folder, "reference.md");
        return StateOf(File.ReadAllText(skillPath), File.Exists(referencePath) ? File.ReadAllText(referencePath) : "", skill);
    }

    /// <summary>The state of already-read skill files against <paramref name="skill"/>; line endings are normalized.</summary>
    public static string StateOf(string installed, string reference, GeneratedSkill? skill)
    {
        installed = NormalizeLineEndings(installed);
        reference = NormalizeLineEndings(reference);
        if (skill is not null && installed == NormalizeLineEndings(skill.SkillMd) && reference == NormalizeLineEndings(skill.ReferenceMd))
        {
            return "current";
        }
        var recorded = SkillGenerator.RecordedHash(installed);
        var body = installed.Split("\n---\n", 2) is { Length: 2 } parts ? parts[1].TrimStart('\n') : installed;
        var actual = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(body + "\n\u0000\n" + reference)))[..32];
        return recorded != actual ? "edited" : "stale";
    }

    private static string NormalizeLineEndings(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    /// <summary>Refuses a write whose path goes through a symbolic link that leaves <paramref name="root"/>.</summary>
    internal static void CheckInsideProject(CliContext context, string root, string path)
    {
        string full, resolved, resolvedRoot;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            resolved = Path.TrimEndingDirectorySeparator(RealPath.Of(path));
            resolvedRoot = Path.TrimEndingDirectorySeparator(RealPath.Of(root));
        }
        catch (IOException e)
        {
            throw new CliProblemException(new CliProblem("conflict", "symlinkLoop", $"Can't resolve {context.Display(path)}: {e.Message}"));
        }
        if (!string.Equals(full, resolved, StringComparison.Ordinal) && !SkillFrontEnds.Inside(resolvedRoot, resolved))
        {
            throw new CliProblemException(new CliProblem("conflict", "symlinkOutsideProject",
                $"{context.Display(path)} goes through a symbolic link to {resolved}, outside {context.Display(root)}, so nothing was written.",
                Hint: "Remove the link or point the agent files inside the project."));
        }
    }
}
