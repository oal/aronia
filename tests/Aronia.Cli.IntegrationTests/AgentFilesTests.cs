using System.Text.RegularExpressions;
using Aronia.Cli;
using Aronia.Cli.Commands;
using Aronia.Cli.Host;
using Aronia.Cli.Output;
using Aronia.Cli.Skill;
using Aronia.Testing;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// The agent files of a project (docs/spec/08-agents.md#skills-and-agent-documentation): both skill copies, the
/// AGENTS.md block and CLAUDE.md, through skill install, doctor and dev.
/// </summary>
public sealed class AgentFilesTests
{
    private const string Local = """
        { "environments": { "local": { "url": "http://localhost" } } }
        """;

    private static string Project(CliSession cli, string name, string? config = Local, params (string Path, string Text)[] files)
    {
        var directory = Directory.CreateDirectory(Path.Combine(cli.Home, name)).FullName;
        if (config is not null)
        {
            File.WriteAllText(Path.Combine(directory, "aronia.json"), config);
        }
        foreach (var (path, text) in files)
        {
            var full = Path.Combine(directory, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        return directory;
    }

    private static string SkillFile(string project, string folder, string file = "SKILL.md") =>
        Path.Combine(project, folder, "skills", "aronia", file);

    private static string StaleBlock(GeneratedBlock generated, string from, string to)
    {
        var lines = generated.Text.Split('\n');
        var body = string.Join("\n", lines.Skip(1).Take(lines.Length - 2)).Replace(from, to, StringComparison.Ordinal);
        return $"<!-- aronia:begin version={CliOutput.Version} hash={AgentsDocument.HashOf(body)} -->\n{body}\n<!-- aronia:end -->";
    }

    private static string WithStaleVersion(string skillMd) =>
        Regex.Replace(skillMd, "^aronia-skill-version: .*$", "aronia-skill-version: 0.0.0-older", RegexOptions.Multiline);

    [Fact]
    public async Task Install_writes_both_skill_folders_the_agents_block_and_the_claude_import()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Project(cli, "project");
        cli.WorkingDirectory = project;

        var installed = (await cli.RunAsync("skill", "install")).Ok();
        var block = AgentsDocument.Generate();
        foreach (var folder in new[] { ".claude", ".agents" })
        {
            Assert.True(File.Exists(SkillFile(project, folder)));
            Assert.True(File.Exists(SkillFile(project, folder, "reference.md")));
        }
        Assert.Equal(File.ReadAllText(SkillFile(project, ".claude")), File.ReadAllText(SkillFile(project, ".agents")));
        Assert.Equal(File.ReadAllText(SkillFile(project, ".claude", "reference.md")), File.ReadAllText(SkillFile(project, ".agents", "reference.md")));
        Assert.Equal(block.Text + "\n", File.ReadAllText(Path.Combine(project, "AGENTS.md")));
        Assert.Equal("@AGENTS.md\n", File.ReadAllText(Path.Combine(project, "CLAUDE.md")));

        var printed = (await cli.RunAsync("skill", "print")).Ok().Data!;
        Assert.Equal(block.Text, (string?)printed["agents"]);
        var paths = installed.Data!["paths"]!.AsArray();
        Assert.Equal(4, paths.Count);
        Assert.Contains(paths, p => (string?)p!["kind"] == "skill" && (string?)p!["state"] == "missing" && (bool?)p["written"] == true);
        Assert.Contains(paths, p => (string?)p!["kind"] == "agents" && (string?)p!["state"] == "missing" && (bool?)p["written"] == true);
        Assert.Contains(paths, p => (string?)p!["kind"] == "claude" && (string?)p!["state"] == "missing" && (bool?)p["written"] == true);

        // Running it again changes nothing.
        var before = Directory.EnumerateFiles(project, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText);
        var again = (await cli.RunAsync("skill", "install")).Ok();
        var secondPaths = again.Data!["paths"]!.AsArray();
        Assert.Equal(4, secondPaths.Count);
        Assert.All(secondPaths, p => Assert.False((bool?)p!["written"]));
        Assert.Contains(secondPaths, p => (string?)p!["kind"] == "skill" && (string?)p!["state"] == "current");
        Assert.Contains(secondPaths, p => (string?)p!["kind"] == "agents" && (string?)p!["state"] == "current");
        Assert.Contains(secondPaths, p => (string?)p!["kind"] == "claude" && (string?)p!["state"] == "current");
        foreach (var (file, text) in before)
        {
            Assert.Equal(text, File.ReadAllText(file));
        }

        var findings = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray();
        Assert.All(findings.Where(f => (string?)f!["check"] == "skill"), f => Assert.Equal("ok", (string?)f!["severity"]));
        Assert.Equal("ok", (string?)findings.Single(f => (string?)f!["check"] == "agentsMd")!["severity"]);
    }

    [Fact]
    public async Task Install_appends_its_block_to_an_existing_agents_file_and_keeps_the_rest()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Project(cli, "project", Local,
            ("AGENTS.md", "# Project notes\n\nStart here.\n"),
            ("CLAUDE.md", "# Our Claude notes\n"));
        cli.WorkingDirectory = project;

        var installed = (await cli.RunAsync("skill", "install")).Ok();
        var block = AgentsDocument.Generate();
        var agents = File.ReadAllText(Path.Combine(project, "AGENTS.md"));
        Assert.StartsWith("# Project notes\n\nStart here.\n\n", agents, StringComparison.Ordinal);
        Assert.Contains(block.Text, agents, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(agents, Regex.Escape("<!-- aronia:begin")).Cast<Match>());

        // A CLAUDE.md that exists without the import is left alone, with a warning.
        Assert.Equal("# Our Claude notes\n", File.ReadAllText(Path.Combine(project, "CLAUDE.md")));
        Assert.Contains("import AGENTS.md", installed.Envelope["meta"]!["warnings"]!.ToJsonString(), StringComparison.Ordinal);
        var claude = installed.Data!["paths"]!.AsArray().Single(p => (string?)p!["kind"] == "claude")!;
        Assert.Equal(("notImporting", false), ((string?)claude["state"], (bool?)claude["written"]));

        // A stale block is replaced in place, keeping text before and after it.
        var stale = StaleBlock(block, "Never publish unless the user asked.", "An older line.");
        var withStale = "# Project notes\n\nBefore.\n\n" + stale + "\n\nAfter the block.\n";
        File.WriteAllText(Path.Combine(project, "AGENTS.md"), withStale);
        var replaced = (await cli.RunAsync("skill", "install")).Ok();
        Assert.Equal("# Project notes\n\nBefore.\n\n" + block.Text + "\n\nAfter the block.\n", File.ReadAllText(Path.Combine(project, "AGENTS.md")));
        Assert.Contains(replaced.Data!["paths"]!.AsArray(), p => (string?)p!["kind"] == "agents" && (string?)p!["state"] == "stale" && (bool?)p["written"] == true);
    }

    [Fact]
    public async Task Edits_in_either_skill_copy_or_the_block_are_kept_unless_forced_and_a_refusal_writes_nothing()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Project(cli, "project");
        cli.WorkingDirectory = project;
        (await cli.RunAsync("skill", "install")).Ok();

        // Edit the .agents copy only.
        var agentsSkill = SkillFile(project, ".agents");
        File.AppendAllText(agentsSkill, "\nOur own notes.\n");
        var snapshot = Directory.EnumerateFiles(project, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText);
        var refused = await cli.RunAsync("skill", "install");
        Assert.Equal((5, "skillEdited"), (refused.Exit, (string?)refused.Problem["reason"]));
        Assert.Equal("aronia skill install --force", (string?)refused.Problem["fix"]!["command"]);
        foreach (var (file, text) in snapshot)
        {
            Assert.Equal(text, File.ReadAllText(file));
        }

        // Edit the block too; --force repairs both copies and the block.
        File.WriteAllText(agentsSkill, File.ReadAllText(SkillFile(project, ".claude")));
        var agentsPath = Path.Combine(project, "AGENTS.md");
        var block = AgentsDocument.Generate();
        File.WriteAllText(agentsPath, File.ReadAllText(agentsPath).Replace("## Rules", "## Rules\n\nOur own line.", StringComparison.Ordinal));
        var editedBlock = await cli.RunAsync("skill", "install");
        Assert.Equal((5, "agentsBlockEdited"), (editedBlock.Exit, (string?)editedBlock.Problem["reason"]));
        Assert.Equal("aronia skill install --force", (string?)editedBlock.Problem["fix"]!["command"]);
        Assert.Contains("Our own line.", File.ReadAllText(agentsPath), StringComparison.Ordinal);

        (await cli.RunAsync("skill", "install", "--force")).Ok();
        Assert.Equal(block.Text + "\n", File.ReadAllText(agentsPath));
        Assert.Equal(File.ReadAllText(SkillFile(project, ".claude")), File.ReadAllText(SkillFile(project, ".agents")));
    }

    [Fact]
    public async Task Malformed_markers_are_refused_before_anything_is_written()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var block = AgentsDocument.Generate();
        var end = block.Text.IndexOf("<!-- aronia:end -->", StringComparison.Ordinal);
        var project = Project(cli, "project", Local, ("AGENTS.md", "# Notes\n\n" + block.Text[..end]));
        cli.WorkingDirectory = project;

        var unterminated = await cli.RunAsync("skill", "install");
        Assert.Equal((5, "agentsBlockUnterminated"), (unterminated.Exit, (string?)unterminated.Problem["reason"]));
        Assert.Contains("AGENTS.md", (string?)unterminated.Problem["message"], StringComparison.Ordinal);
        Assert.Contains("<!-- aronia:end -->", (string?)unterminated.Problem["message"], StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(project, ".claude")));
        Assert.False(Directory.Exists(Path.Combine(project, ".agents")));
        Assert.False(File.Exists(Path.Combine(project, "CLAUDE.md")));
        Assert.EndsWith(block.Text[..end], File.ReadAllText(Path.Combine(project, "AGENTS.md")), StringComparison.Ordinal);

        var doubled = block.Text + "\n\n" + block.Text + "\n";
        File.WriteAllText(Path.Combine(project, "AGENTS.md"), doubled);
        var two = await cli.RunAsync("skill", "install");
        Assert.Equal((5, "agentsBlockMultiple"), (two.Exit, (string?)two.Problem["reason"]));
        Assert.False(Directory.Exists(Path.Combine(project, ".claude")));
        Assert.False(Directory.Exists(Path.Combine(project, ".agents")));
        Assert.Equal(doubled, File.ReadAllText(Path.Combine(project, "AGENTS.md")));
    }

    [Fact]
    public async Task Install_handles_a_crlf_agents_file_and_keeps_its_line_endings()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Project(cli, "project", Local, ("AGENTS.md", "# Notes\r\n\r\nA line.\r\n"));
        cli.WorkingDirectory = project;

        (await cli.RunAsync("skill", "install")).Ok();
        var agents = File.ReadAllText(Path.Combine(project, "AGENTS.md"));
        Assert.StartsWith("# Notes\r\n\r\nA line.\r\n\r\n<!-- aronia:begin", agents, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", agents.Replace("\r\n", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Equal(AgentsBlockState.Current, AgentsDocument.State(agents, AgentsDocument.Generate()).State);

        var findings = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray();
        Assert.Equal("ok", (string?)findings.Single(f => (string?)f!["check"] == "agentsMd")!["severity"]);
    }

    [Fact]
    public async Task User_writes_both_user_folders_and_touches_no_agents_or_claude_and_out_writes_only_that_folder()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var home = Directory.CreateDirectory(Path.Combine(cli.Home, "home")).FullName;
        cli.Variables["HOME"] = home;
        var project = Project(cli, "project");
        cli.WorkingDirectory = project;

        var user = (await cli.RunAsync("skill", "install", "--user")).Ok();
        foreach (var folder in new[] { ".claude", ".agents" })
        {
            Assert.True(File.Exists(SkillFile(home, folder)));
            Assert.True(File.Exists(SkillFile(home, folder, "reference.md")));
            Assert.False(Directory.Exists(Path.Combine(project, folder)));
        }
        Assert.False(File.Exists(Path.Combine(project, "AGENTS.md")));
        Assert.False(File.Exists(Path.Combine(project, "CLAUDE.md")));
        Assert.Equal(2, user.Data!["paths"]!.AsArray().Count);

        var outFolder = Path.Combine(project, "custom-skill");
        var outRun = (await cli.RunAsync("skill", "install", "--out", outFolder)).Ok();
        Assert.True(File.Exists(Path.Combine(outFolder, "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(outFolder, "reference.md")));
        Assert.False(Directory.Exists(Path.Combine(project, ".claude")));
        Assert.False(Directory.Exists(Path.Combine(project, ".agents")));
        Assert.False(File.Exists(Path.Combine(project, "AGENTS.md")));
        Assert.False(File.Exists(Path.Combine(project, "CLAUDE.md")));
        Assert.Equal("skill", (string?)outRun.Data!["paths"]![0]!["kind"]);
        Assert.Equal("missing", (string?)outRun.Data!["paths"]![0]!["state"]);

        // Without a project, the default is the user's folders too.
        File.Delete(Path.Combine(cli.Home, "aronia.json"));
        cli.WorkingDirectory = home;
        Directory.Delete(Path.Combine(home, ".claude"), recursive: true);
        Directory.Delete(Path.Combine(home, ".agents"), recursive: true);
        (await cli.RunAsync("skill", "install", "--env", "http://localhost")).Ok();
        Assert.True(File.Exists(SkillFile(home, ".claude")));
        Assert.True(File.Exists(SkillFile(home, ".agents")));
    }

    [Fact]
    public async Task Install_refuses_to_write_through_a_symlink_that_leaves_the_project()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Project(cli, "project");
        var outside = Directory.CreateDirectory(Path.Combine(cli.Home, "outside")).FullName;
        cli.WorkingDirectory = project;

        // AGENTS.md is a file symlink to outside the project.
        var outsideAgents = Path.Combine(outside, "AGENTS.md");
        File.CreateSymbolicLink(Path.Combine(project, "AGENTS.md"), outsideAgents);
        var refused = await cli.RunAsync("skill", "install");
        Assert.Equal((5, "symlinkOutsideProject"), (refused.Exit, (string?)refused.Problem["reason"]));
        Assert.False(File.Exists(outsideAgents));
        Assert.False(Directory.Exists(Path.Combine(project, ".claude")));
        Assert.False(Directory.Exists(Path.Combine(project, ".agents")));
        File.Delete(Path.Combine(project, "AGENTS.md"));

        // The .agents skill folder goes through a directory symlink to outside the project.
        var outsideDirectory = Path.Combine(outside, ".agents");
        Directory.CreateDirectory(outsideDirectory);
        Directory.CreateSymbolicLink(Path.Combine(project, ".agents"), outsideDirectory);
        var refusedFolder = await cli.RunAsync("skill", "install");
        Assert.Equal((5, "symlinkOutsideProject"), (refusedFolder.Exit, (string?)refusedFolder.Problem["reason"]));
        Assert.Empty(Directory.EnumerateFileSystemEntries(outsideDirectory));
        Assert.False(Directory.Exists(Path.Combine(project, ".claude")));
        Assert.False(File.Exists(Path.Combine(project, "AGENTS.md")));
    }

    [Fact]
    public async Task Doctor_reports_both_copies_and_the_block_as_missing_stale_edited_or_current()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Project(cli, "project");
        cli.WorkingDirectory = project;

        var missing = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray();
        var missingSkills = missing.Where(f => (string?)f!["check"] == "skill").ToList();
        Assert.Equal(2, missingSkills.Count);
        Assert.All(missingSkills, f =>
        {
            Assert.Equal("warning", (string?)f!["severity"]);
            Assert.Contains("is missing", (string?)f["message"], StringComparison.Ordinal);
            Assert.NotNull(f["fix"]);
        });
        var missingBlock = missing.Single(f => (string?)f!["check"] == "agentsMd")!;
        Assert.Equal("warning", (string?)missingBlock["severity"]);
        Assert.Contains("is missing", (string?)missingBlock["message"], StringComparison.Ordinal);

        (await cli.RunAsync("skill", "install")).Ok();
        var current = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray();
        Assert.All(current.Where(f => (string?)f!["check"] == "skill"), f => Assert.Equal("ok", (string?)f!["severity"]));
        Assert.Equal("ok", (string?)current.Single(f => (string?)f!["check"] == "agentsMd")!["severity"]);

        // One copy edited, the other stale, the block missing.
        var claudeSkill = SkillFile(project, ".claude");
        var agentsSkill = SkillFile(project, ".agents");
        File.AppendAllText(claudeSkill, "\nLocal note.\n");
        File.WriteAllText(agentsSkill, WithStaleVersion(File.ReadAllText(agentsSkill)));
        File.Delete(Path.Combine(project, "AGENTS.md"));
        var mixed = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray();
        var skills = mixed.Where(f => (string?)f!["check"] == "skill").ToList();
        Assert.Contains(skills, f => (string?)f!["message"] == "The skill in .claude/skills/aronia is edited.");
        Assert.Contains(skills, f => (string?)f!["message"] == "The skill in .agents/skills/aronia is stale.");
        Assert.All(skills, f => Assert.Equal("warning", (string?)f!["severity"]));
        Assert.Contains("--force", (string?)skills.Single(f => ((string?)f!["message"])!.Contains("edited", StringComparison.Ordinal))!["fix"]!["command"], StringComparison.Ordinal);
        Assert.Contains("is missing", (string?)mixed.Single(f => (string?)f!["check"] == "agentsMd")!["message"], StringComparison.Ordinal);

        // An edited block.
        (await cli.RunAsync("skill", "install", "--force")).Ok();
        var agentsPath = Path.Combine(project, "AGENTS.md");
        File.WriteAllText(agentsPath, File.ReadAllText(agentsPath).Replace("## Rules", "## Rules\n\nLocal note.", StringComparison.Ordinal));
        var edited = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray();
        var editedBlock = edited.Single(f => (string?)f!["check"] == "agentsMd")!;
        Assert.Equal("warning", (string?)editedBlock["severity"]);
        Assert.Contains("is edited", (string?)editedBlock["message"], StringComparison.Ordinal);
        Assert.Contains("--force", (string?)editedBlock["fix"]!["command"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dev_keeps_existing_copies_and_the_block_current_creates_nothing_and_does_not_rewrite_current_files()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Project(cli, "project");
        cli.WorkingDirectory = project;
        var root = AroniaCli.Build(cli.CreateContext(TextWriter.Null, TextWriter.Null), () => null!);

        async Task<string> RefreshAsync()
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var context = cli.CreateContext(stdout, stderr);
            var log = CliOutput.Log(context);
            var connection = Connection.Open(context, log, "http://localhost", agent: false);
            connection.Client.Token = AroniaTestHost.DevelopmentToken;
            var state = await DevCommand.RefreshProjectAsync(context, log, connection, project, root, TestContext.Current.CancellationToken);
            return state + "\n" + stderr.ToString();
        }

        // Nothing exists: nothing is created.
        var nothing = await RefreshAsync();
        Assert.Contains("missing", nothing, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(project, ".claude")));
        Assert.False(Directory.Exists(Path.Combine(project, ".agents")));
        Assert.False(File.Exists(Path.Combine(project, "AGENTS.md")));
        Assert.False(File.Exists(Path.Combine(project, "CLAUDE.md")));

        // Only the .agents copy exists: dev updates it and creates no .claude copy or AGENTS.md.
        (await cli.RunAsync("skill", "install")).Ok();
        var claudeSaved = File.ReadAllText(SkillFile(project, ".claude"));
        var referenceSaved = File.ReadAllText(SkillFile(project, ".claude", "reference.md"));
        Directory.Delete(Path.Combine(project, ".claude"), recursive: true);
        File.Delete(Path.Combine(project, "AGENTS.md"));
        File.Delete(Path.Combine(project, "CLAUDE.md"));
        File.WriteAllText(SkillFile(project, ".agents"), WithStaleVersion(File.ReadAllText(SkillFile(project, ".agents"))));

        var refreshed = await RefreshAsync();
        Assert.Contains("was stale; rewrote it", refreshed, StringComparison.Ordinal);
        Assert.Equal(claudeSaved, File.ReadAllText(SkillFile(project, ".agents")));
        Assert.Equal(referenceSaved, File.ReadAllText(SkillFile(project, ".agents", "reference.md")));
        Assert.False(Directory.Exists(Path.Combine(project, ".claude")));
        Assert.False(File.Exists(Path.Combine(project, "AGENTS.md")));
        Assert.False(File.Exists(Path.Combine(project, "CLAUDE.md")));

        // Only an AGENTS.md block exists: dev updates the stale block and creates no skill folders.
        var block = AgentsDocument.Generate();
        var agentsPath = Path.Combine(project, "AGENTS.md");
        File.WriteAllText(agentsPath, "# Hand written\n\n" + StaleBlock(block, "Never publish unless the user asked.", "An older line.") + "\n");
        var blockRefreshed = await RefreshAsync();
        Assert.Contains("Agents:", blockRefreshed, StringComparison.Ordinal);
        Assert.Contains("was stale; rewrote its aronia block", blockRefreshed, StringComparison.Ordinal);
        Assert.Equal("# Hand written\n\n" + block.Text + "\n", File.ReadAllText(agentsPath));
        Assert.False(Directory.Exists(Path.Combine(project, ".claude")));
        Assert.False(Directory.Exists(Path.Combine(project, "CLAUDE.md")));

        // Both copies and the block are current: dev does not rewrite any of them.
        (await cli.RunAsync("skill", "install")).Ok();
        var files = new[] { SkillFile(project, ".claude"), SkillFile(project, ".claude", "reference.md"), SkillFile(project, ".agents"), SkillFile(project, ".agents", "reference.md"), agentsPath };
        var times = files.ToDictionary(file => file, file => File.GetLastWriteTimeUtc(file));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        var quiet = await RefreshAsync();
        Assert.DoesNotContain("was stale", quiet, StringComparison.Ordinal);
        foreach (var file in files)
        {
            Assert.Equal(times[file], File.GetLastWriteTimeUtc(file));
        }

        // Edited files are left alone, with the warning and the command that would overwrite them.
        File.AppendAllText(SkillFile(project, ".agents"), "\nLocal note.\n");
        File.WriteAllText(agentsPath, File.ReadAllText(agentsPath).Replace("## Rules", "## Rules\n\nLocal note.", StringComparison.Ordinal));
        var edited = await RefreshAsync();
        Assert.Contains("has local edits", edited, StringComparison.Ordinal);
        Assert.Contains("skill install --force", edited, StringComparison.Ordinal);
        Assert.EndsWith("\nLocal note.\n", File.ReadAllText(SkillFile(project, ".agents")), StringComparison.Ordinal);
        Assert.Contains("Local note.", File.ReadAllText(agentsPath), StringComparison.Ordinal);
    }
}
