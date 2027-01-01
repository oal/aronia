using System.Net;
using System.Text;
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
        Assert.DoesNotContain(missing, f => (string?)f!["check"] is "skill" or "agentsMd");

        (await cli.RunAsync("skill", "install")).Ok();
        var current = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray();
        Assert.All(current.Where(f => (string?)f!["check"] == "skill"), f => Assert.Equal("ok", (string?)f!["severity"]));
        Assert.Equal("ok", (string?)current.Single(f => (string?)f!["check"] == "agentsMd")!["severity"]);

        // One copy edited, the other stale, the block missing: a partial set reports the missing block as info.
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
        var missingBlock = mixed.Single(f => (string?)f!["check"] == "agentsMd")!;
        Assert.Equal("info", (string?)missingBlock["severity"]);
        Assert.Contains("is missing", (string?)missingBlock["message"], StringComparison.Ordinal);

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
            await DevCommand.RefreshProjectAsync(context, log, connection, project, root, TestContext.Current.CancellationToken);
            return stderr.ToString();
        }

        // Nothing exists: nothing is created and nothing is said.
        var nothing = await RefreshAsync();
        Assert.Equal("", nothing);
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

    [Fact]
    public async Task Install_keeps_a_byte_order_mark_and_refuses_other_encodings_without_changing_bytes()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var block = AgentsDocument.Generate();

        // A UTF-8 byte order mark is kept.
        var bomProject = Project(cli, "bom");
        cli.WorkingDirectory = bomProject;
        var bomPath = Path.Combine(bomProject, "AGENTS.md");
        var bom = new byte[] { 0xEF, 0xBB, 0xBF };
        File.WriteAllBytes(bomPath, [.. bom, .. Encoding.UTF8.GetBytes("# Notes\n")]);
        (await cli.RunAsync("skill", "install")).Ok();
        Assert.Equal([.. bom, .. Encoding.UTF8.GetBytes("# Notes\n\n" + block.Text + "\n")], File.ReadAllBytes(bomPath));

        // Latin-1 and UTF-16 AGENTS.md files are refused before anything is written, and their bytes stay as they were.
        var nonUtf8 = new (string Name, byte[] Bytes)[]
        {
            ("latin1", Encoding.Latin1.GetBytes("# Caf\u00e9\n")),
            ("utf16", [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("# Notes\n")]),
        };
        foreach (var (name, bytes) in nonUtf8)
        {
            var project = Project(cli, name);
            cli.WorkingDirectory = project;
            var agentsPath = Path.Combine(project, "AGENTS.md");
            File.WriteAllBytes(agentsPath, bytes);
            var refused = await cli.RunAsync("skill", "install");
            Assert.Equal((5, "unsupportedEncoding"), (refused.Exit, (string?)refused.Problem["reason"]));
            Assert.Contains("not UTF-8", (string?)refused.Problem["message"], StringComparison.Ordinal);
            Assert.Equal(bytes, File.ReadAllBytes(agentsPath));
            Assert.False(Directory.Exists(Path.Combine(project, ".claude")));
            Assert.False(Directory.Exists(Path.Combine(project, ".agents")));
            Assert.False(File.Exists(Path.Combine(project, "CLAUDE.md")));
        }
    }

    [Fact]
    public async Task Install_refuses_a_non_utf8_skill_copy_before_writing_other_targets()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Project(cli, "project");
        cli.WorkingDirectory = project;
        var skillPath = SkillFile(project, ".claude");
        Directory.CreateDirectory(Path.GetDirectoryName(skillPath)!);
        var latin1 = Encoding.Latin1.GetBytes("# Caf\u00e9\n");
        File.WriteAllBytes(skillPath, latin1);

        var refused = await cli.RunAsync("skill", "install");
        Assert.Equal((5, "unsupportedEncoding"), (refused.Exit, (string?)refused.Problem["reason"]));
        Assert.Equal(latin1, File.ReadAllBytes(skillPath));
        Assert.False(File.Exists(SkillFile(project, ".claude", "reference.md")));
        Assert.False(Directory.Exists(Path.Combine(project, ".agents")));
        Assert.False(File.Exists(Path.Combine(project, "AGENTS.md")));
        Assert.False(File.Exists(Path.Combine(project, "CLAUDE.md")));
    }

    [Fact]
    public async Task Install_refuses_a_read_only_target_before_writing_anything()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Project(cli, "project", Local, ("AGENTS.md", "# Notes\n"));
        cli.WorkingDirectory = project;
        var agentsPath = Path.Combine(project, "AGENTS.md");
        var original = File.ReadAllBytes(agentsPath);
        File.SetUnixFileMode(agentsPath, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        var refused = await cli.RunAsync("skill", "install");
        Assert.Equal((5, "notWritable"), (refused.Exit, (string?)refused.Problem["reason"]));
        Assert.Equal(original, File.ReadAllBytes(agentsPath));
        Assert.False(Directory.Exists(Path.Combine(project, ".claude")));
        Assert.False(Directory.Exists(Path.Combine(project, ".agents")));
        Assert.False(File.Exists(Path.Combine(project, "CLAUDE.md")));
    }

    [Fact]
    public async Task Install_uses_fixed_commands_whatever_the_launcher_is()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Project(cli, "project");
        cli.WorkingDirectory = project;

        cli.Variables["ARONIA_COMMAND"] = "npx aronia-cms";
        (await cli.RunAsync("skill", "install")).Ok();
        var agents = File.ReadAllText(Path.Combine(project, "AGENTS.md"));
        var skill = File.ReadAllText(SkillFile(project, ".claude"));
        Assert.Contains("`dotnet aronia docs search <words> --text`", agents, StringComparison.Ordinal);
        Assert.Contains("`dotnet aronia dev`", agents, StringComparison.Ordinal);
        Assert.DoesNotContain("npx aronia-cms", agents, StringComparison.Ordinal);
        Assert.Contains("The commands here use `aronia`: `dotnet aronia` for the .NET tool, `npx aronia-cms` for the npm package.", skill, StringComparison.Ordinal);
        Assert.Contains("`aronia docs read topics/front-ends --text`", skill, StringComparison.Ordinal);
        Assert.DoesNotContain("npx aronia-cms docs", skill, StringComparison.Ordinal);

        var files = Directory.EnumerateFiles(project, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith("aronia.json", StringComparison.Ordinal)).ToDictionary(f => f, File.ReadAllBytes);
        cli.Variables["ARONIA_COMMAND"] = "aronia";
        var again = (await cli.RunAsync("skill", "install")).Ok();
        Assert.All(again.Data!["paths"]!.AsArray(), p => Assert.False((bool?)p!["written"]));
        foreach (var (file, bytes) in files)
        {
            Assert.Equal(bytes, File.ReadAllBytes(file));
        }
    }

    [Fact]
    public async Task Claude_links_and_imports_anywhere_are_current_and_a_dangling_link_is_refused_clearly()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var block = AgentsDocument.Generate();

        // CLAUDE.md is a symbolic link to AGENTS.md: the same file, so no import is needed.
        var linked = Project(cli, "linked");
        cli.WorkingDirectory = linked;
        var linkedAgents = Path.Combine(linked, "AGENTS.md");
        File.WriteAllText(linkedAgents, block.Text + "\n");
        File.CreateSymbolicLink(Path.Combine(linked, "CLAUDE.md"), linkedAgents);
        var linkedRun = (await cli.RunAsync("skill", "install")).Ok();
        Assert.Equal("current", (string?)linkedRun.Data!["paths"]!.AsArray().Single(p => (string?)p!["kind"] == "claude")!["state"]);
        Assert.Empty(linkedRun.Envelope["meta"]!["warnings"]!.AsArray());
        Assert.NotNull(new FileInfo(Path.Combine(linked, "CLAUDE.md")).LinkTarget);

        // AGENTS.md is a symbolic link to CLAUDE.md: also the same file.
        var reverse = Project(cli, "reverse");
        cli.WorkingDirectory = reverse;
        var reverseClaude = Path.Combine(reverse, "CLAUDE.md");
        File.WriteAllText(reverseClaude, "# Notes\n");
        File.CreateSymbolicLink(Path.Combine(reverse, "AGENTS.md"), reverseClaude);
        var reverseRun = (await cli.RunAsync("skill", "install")).Ok();
        Assert.Equal("current", (string?)reverseRun.Data!["paths"]!.AsArray().Single(p => (string?)p!["kind"] == "claude")!["state"]);
        var reverseAgentsEntry = reverseRun.Data!["paths"]!.AsArray().Single(p => (string?)p!["kind"] == "agents")!;
        Assert.Equal("missing", (string?)reverseAgentsEntry["state"]);
        Assert.True((bool?)reverseAgentsEntry["written"]);
        Assert.Equal("# Notes\n\n" + block.Text + "\n", File.ReadAllText(reverseClaude));
        Assert.Equal(AgentsBlockState.Current, AgentsDocument.State(File.ReadAllText(reverseClaude), block).State);

        // An import anywhere in the text, in either form, is enough.
        foreach (var (name, text) in new[] { ("plain", "See @AGENTS.md before editing.\n"), ("relative", "See @./AGENTS.md before editing.\n") })
        {
            var project = Project(cli, name, Local,
                ("AGENTS.md", block.Text + "\n"),
                ("CLAUDE.md", text));
            cli.WorkingDirectory = project;
            var run = (await cli.RunAsync("skill", "install")).Ok();
            Assert.Equal("current", (string?)run.Data!["paths"]!.AsArray().Single(p => (string?)p!["kind"] == "claude")!["state"]);
            Assert.Equal(text, File.ReadAllText(Path.Combine(project, "CLAUDE.md")));
        }

        // A dangling CLAUDE.md link is refused before any write, with a clear message.
        var dangling = Project(cli, "dangling");
        cli.WorkingDirectory = dangling;
        File.CreateSymbolicLink(Path.Combine(dangling, "CLAUDE.md"), Path.Combine(cli.Home, "missing.md"));
        var refused = await cli.RunAsync("skill", "install");
        Assert.Equal((5, "symlinkDangling"), (refused.Exit, (string?)refused.Problem["reason"]));
        Assert.Contains("missing.md", (string?)refused.Problem["message"], StringComparison.Ordinal);
        Assert.Contains("doesn't exist", (string?)refused.Problem["message"], StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(dangling, ".claude")));
        Assert.False(Directory.Exists(Path.Combine(dangling, ".agents")));
        Assert.False(File.Exists(Path.Combine(dangling, "AGENTS.md")));
    }

    [Fact]
    public async Task User_and_out_follow_symlinks_while_project_targets_stay_inside_the_project()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var home = Directory.CreateDirectory(Path.Combine(cli.Home, "home")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(cli.Home, "outside")).FullName;
        var project = Project(cli, "project");
        cli.WorkingDirectory = project;
        cli.Variables["HOME"] = home;

        // ~/.claude is a link outside the home folder: --user follows it.
        Directory.CreateSymbolicLink(Path.Combine(home, ".claude"), Path.Combine(outside, "claude"));
        (await cli.RunAsync("skill", "install", "--user")).Ok();
        Assert.True(File.Exists(Path.Combine(outside, "claude", "skills", "aronia", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(home, ".claude", "skills", "aronia", "SKILL.md")));

        // --out going through a link in the project follows it too.
        Directory.CreateSymbolicLink(Path.Combine(project, "linked"), outside);
        (await cli.RunAsync("skill", "install", "--out", Path.Combine(project, "linked", "custom"))).Ok();
        Assert.True(File.Exists(Path.Combine(outside, "custom", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(outside, "custom", "reference.md")));
    }

    [Fact]
    public async Task Install_ignores_an_example_block_inside_a_code_fence()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var block = AgentsDocument.Generate();
        var example = "```markdown\n" + StaleBlock(block, "Never publish unless the user asked.", "An example.") + "\n```\n";
        var project = Project(cli, "project", Local, ("AGENTS.md", "# Notes\n\n" + example));
        cli.WorkingDirectory = project;

        (await cli.RunAsync("skill", "install")).Ok();
        var text = File.ReadAllText(Path.Combine(project, "AGENTS.md"));
        Assert.Contains(example, text, StringComparison.Ordinal);
        Assert.Equal(AgentsBlockState.Current, AgentsDocument.State(text, block).State);
        var findings = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray();
        Assert.Equal("ok", (string?)findings.Single(f => (string?)f!["check"] == "agentsMd")!["severity"]);
    }

    [Fact]
    public async Task Crlf_skill_copies_are_current_and_not_rewritten()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Project(cli, "project");
        cli.WorkingDirectory = project;
        (await cli.RunAsync("skill", "install")).Ok();
        var files = new List<string>();
        foreach (var folder in new[] { ".claude", ".agents" })
        {
            foreach (var file in new[] { "SKILL.md", "reference.md" })
            {
                var path = SkillFile(project, folder, file);
                File.WriteAllText(path, File.ReadAllText(path).Replace("\n", "\r\n", StringComparison.Ordinal));
                files.Add(path);
            }
        }
        var before = files.ToDictionary(f => f, File.ReadAllBytes);

        var findings = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray();
        var skillFindings = findings.Where(f => (string?)f!["check"] == "skill").ToList();
        Assert.Equal(2, skillFindings.Count);
        Assert.All(skillFindings, f => Assert.Equal("ok", (string?)f!["severity"]));

        var again = (await cli.RunAsync("skill", "install")).Ok();
        Assert.All(again.Data!["paths"]!.AsArray().Where(p => (string?)p!["kind"] == "skill"), p => Assert.False((bool?)p!["written"]));
        foreach (var (file, bytes) in before)
        {
            Assert.Equal(bytes, File.ReadAllBytes(file));
        }
    }

    [Fact]
    public async Task Skill_print_agents_prints_only_the_block()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var block = AgentsDocument.Generate();

        var printed = (await cli.RunAsync("skill", "print", "--agents")).Ok().Data!;
        Assert.Equal(block.Text, (string?)printed["agents"]);
        Assert.Equal(block.Hash, (string?)printed["hash"]);
        Assert.Null(printed["skill"]);
        Assert.Null(printed["reference"]);
    }

    [Fact]
    public async Task Doctor_does_not_complain_about_project_files_when_only_user_copies_exist()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var home = Directory.CreateDirectory(Path.Combine(cli.Home, "home")).FullName;
        var project = Project(cli, "project");
        cli.WorkingDirectory = project;
        cli.Variables["HOME"] = home;
        (await cli.RunAsync("skill", "install", "--user")).Ok();

        var findings = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray();
        Assert.DoesNotContain(findings, f => (string?)f!["check"] == "agentsMd");
        var skills = findings.Where(f => (string?)f!["check"] == "skill").ToList();
        Assert.NotEmpty(skills);
        Assert.All(skills, f =>
        {
            Assert.Contains(home, (string?)f!["message"], StringComparison.Ordinal);
            Assert.Equal("ok", (string?)f!["severity"]);
        });
    }

    [Fact]
    public async Task Dev_logs_one_note_and_skips_on_a_symlink_out_of_the_project_or_a_non_utf8_file()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Project(cli, "project");
        var outside = Directory.CreateDirectory(Path.Combine(cli.Home, "outside")).FullName;
        var block = AgentsDocument.Generate();

        // AGENTS.md is a link outside the project: dev leaves the outside file alone and logs one note.
        var outsideAgents = Path.Combine(outside, "AGENTS.md");
        var stale = "# Hand written\n\n" + StaleBlock(block, "Never publish unless the user asked.", "An older line.") + "\n";
        File.WriteAllText(outsideAgents, stale);
        var before = File.ReadAllBytes(outsideAgents);
        File.CreateSymbolicLink(Path.Combine(project, "AGENTS.md"), outsideAgents);
        var (_, error) = await RefreshProjectAsync(cli, project);
        Assert.Equal(before, File.ReadAllBytes(outsideAgents));
        Assert.Single(error.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("Agents:", error, StringComparison.Ordinal);
        Assert.Contains("goes through a symbolic link", error, StringComparison.Ordinal);
        Assert.Contains("Skipped.", error, StringComparison.Ordinal);

        // A non-UTF-8 AGENTS.md is refused, logged once, and its bytes stay exactly as they were.
        File.Delete(Path.Combine(project, "AGENTS.md"));
        var agentsPath = Path.Combine(project, "AGENTS.md");
        var latin1 = Encoding.Latin1.GetBytes("# Caf\u00e9\n\n" + StaleBlock(block, "Never publish unless the user asked.", "An older line.") + "\n");
        File.WriteAllBytes(agentsPath, latin1);
        var (_, encodingError) = await RefreshProjectAsync(cli, project);
        Assert.Equal(latin1, File.ReadAllBytes(agentsPath));
        Assert.Single(encodingError.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("not UTF-8", encodingError, StringComparison.Ordinal);
        Assert.Contains("Skipped.", encodingError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Install_and_dev_skip_a_target_that_changed_while_it_was_being_written()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Project(cli, "project", Local, ("AGENTS.md", "# Notes\n"));
        cli.WorkingDirectory = project;
        var agentsPath = Path.Combine(project, "AGENTS.md");

        Func<string, Task> EditWhenRenamingAgents(Action<string> after) => temp =>
        {
            if (Path.GetFileName(temp).StartsWith(".AGENTS.md.", StringComparison.Ordinal))
            {
                after(temp);
            }
            return Task.CompletedTask;
        };

        try
        {
            AgentFiles.BeforeRenameHook.Value = EditWhenRenamingAgents(_ => File.WriteAllText(agentsPath, "# Edited meanwhile\n"));
            var installed = (await cli.RunAsync("skill", "install")).Ok();
            var agentsResult = installed.Data!["paths"]!.AsArray().Single(p => (string?)p!["kind"] == "agents")!;
            Assert.False((bool?)agentsResult["written"]);
            Assert.Equal("# Edited meanwhile\n", File.ReadAllText(agentsPath));
            Assert.Contains("AGENTS.md changed while it was being written", installed.Envelope["meta"]!["warnings"]!.ToJsonString(), StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFiles(project, "*.tmp", SearchOption.AllDirectories));
        }
        finally
        {
            AgentFiles.BeforeRenameHook.Value = null;
        }

        var block = AgentsDocument.Generate();
        File.WriteAllText(agentsPath, "# Notes\n\n" + StaleBlock(block, "Never publish unless the user asked.", "An older line.") + "\n");
        try
        {
            AgentFiles.BeforeRenameHook.Value = EditWhenRenamingAgents(_ => File.WriteAllText(agentsPath, "# Edited meanwhile\n"));
            var (_, error) = await RefreshProjectAsync(cli, project);
            Assert.Equal("# Edited meanwhile\n", File.ReadAllText(agentsPath));
            Assert.Single(error.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            Assert.Contains("changed while it was being written; left it as it is.", error, StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFiles(project, "*.tmp", SearchOption.AllDirectories));
        }
        finally
        {
            AgentFiles.BeforeRenameHook.Value = null;
        }
    }

    [Theory]
    [InlineData("```dotnet test``` runs tests.\n")]
    [InlineData("```sh\n")]
    public async Task Install_never_adds_a_second_block_when_agents_md_has_an_inline_or_unclosed_fence(string text)
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Project(cli, "project", Local, ("AGENTS.md", text));
        cli.WorkingDirectory = project;
        var block = AgentsDocument.Generate();

        for (var run = 0; run < 3; run++)
        {
            (await cli.RunAsync("skill", "install")).Ok();
            var agents = File.ReadAllText(Path.Combine(project, "AGENTS.md"));
            Assert.Single(Regex.Matches(agents, Regex.Escape("<!-- aronia:begin")));
            Assert.Equal(AgentsBlockState.Current, AgentsDocument.State(agents, block).State);
        }
    }

    [Fact]
    public async Task Install_refuses_folder_targets_a_file_parent_and_an_unwritable_folder_before_writing_anything()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();

        async Task Refused(string name, Action<string> setup, Action<string>? verify = null)
        {
            var project = Project(cli, name);
            setup(project);
            cli.WorkingDirectory = project;
            var refused = await cli.RunAsync("skill", "install");
            Assert.Equal((5, "notWritable"), (refused.Exit, (string?)refused.Problem["reason"]));
            Assert.False(Directory.Exists(Path.Combine(project, ".claude")));
            Assert.False(File.Exists(Path.Combine(project, "AGENTS.md")));
            Assert.False(File.Exists(Path.Combine(project, "CLAUDE.md")));
            verify?.Invoke(project);
        }

        await Refused("agents-is-file", project => File.WriteAllText(Path.Combine(project, ".agents"), "not a folder"),
            project => Assert.True(File.Exists(Path.Combine(project, ".agents"))));
        await Refused("skill-is-folder", project => Directory.CreateDirectory(Path.Combine(project, ".agents", "skills", "aronia", "SKILL.md")));
        await Refused("agents-is-folder", project => Directory.CreateDirectory(Path.Combine(project, "AGENTS.md")),
            project => Assert.True(Directory.Exists(Path.Combine(project, "AGENTS.md"))));

        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }
        var lockedProject = Project(cli, "locked");
        var locked = Directory.CreateDirectory(Path.Combine(lockedProject, ".agents")).FullName;
        // Owner may read and enter the folder, but not write it; another user's write bit must not count.
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        try
        {
            cli.WorkingDirectory = lockedProject;
            var refused = await cli.RunAsync("skill", "install");
            Assert.Equal((5, "notWritable"), (refused.Exit, (string?)refused.Problem["reason"]));
            Assert.False(Directory.Exists(Path.Combine(lockedProject, ".claude")));
            Assert.False(File.Exists(Path.Combine(lockedProject, "AGENTS.md")));
            Assert.False(File.Exists(Path.Combine(lockedProject, "CLAUDE.md")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(locked));
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task Install_reads_an_existing_claude_md_linked_outside_the_project_without_writing_it()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Project(cli, "project");
        var outside = Directory.CreateDirectory(Path.Combine(cli.Home, "outside")).FullName;
        var outsideClaude = Path.Combine(outside, "CLAUDE.md");
        File.WriteAllText(outsideClaude, "@AGENTS.md\n");
        File.CreateSymbolicLink(Path.Combine(project, "CLAUDE.md"), outsideClaude);
        cli.WorkingDirectory = project;

        var installed = (await cli.RunAsync("skill", "install")).Ok();
        var claude = installed.Data!["paths"]!.AsArray().Single(p => (string?)p!["kind"] == "claude")!;
        Assert.Equal(("current", false), ((string?)claude["state"], (bool?)claude["written"]));
        Assert.Equal("@AGENTS.md\n", File.ReadAllText(outsideClaude));
        Assert.True(File.Exists(Path.Combine(project, ".claude", "skills", "aronia", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(project, "AGENTS.md")));
    }

    [Fact]
    public async Task Dev_refresh_lets_a_host_failure_escape_for_retry_and_notes_file_failures()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Project(cli, "project");
        cli.WorkingDirectory = project;
        (await cli.RunAsync("skill", "install")).Ok();
        var skillPath = SkillFile(project, ".claude");
        var current = File.ReadAllText(skillPath);
        File.WriteAllText(skillPath, WithStaleVersion(current));

        cli.WrapHandler = HostFailures.Refusing("/meta", HttpStatusCode.ServiceUnavailable,
            "unavailable", "hostUnavailable", "The host is busy.");
        var failure = await Assert.ThrowsAsync<CliProblemException>(() => RefreshProjectAsync(cli, project));
        Assert.Equal("hostUnavailable", failure.Problem.Reason);
        Assert.Equal(WithStaleVersion(current), File.ReadAllText(skillPath));

        // With the host answering again the same refresh rewrites the stale copy.
        cli.WrapHandler = null;
        var (_, refreshedError) = await RefreshProjectAsync(cli, project);
        Assert.Equal(current, File.ReadAllText(skillPath));
        Assert.Contains("was stale; rewrote it", refreshedError, StringComparison.Ordinal);

        // A failure in the file work is noted and skipped instead of escaping.
        var agentsPath = Path.Combine(project, "AGENTS.md");
        File.WriteAllBytes(agentsPath, [0xE9, 0x0A]);
        var (_, fileError) = await RefreshProjectAsync(cli, project);
        Assert.Equal([0xE9, 0x0A], File.ReadAllBytes(agentsPath));
        Assert.Contains("not UTF-8", fileError, StringComparison.Ordinal);
        Assert.Contains("Skipped.", fileError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dev_survives_an_unreadable_agents_file()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Project(cli, "project", Local, ("AGENTS.md", "# Notes\n"));
        var agentsPath = Path.Combine(project, "AGENTS.md");
        File.SetUnixFileMode(agentsPath, UnixFileMode.None);
        try
        {
            Assert.False(DevCommand.HasAgentFiles(project));
            var (_, error) = await RefreshProjectAsync(cli, project);
            Assert.Single(error.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            Assert.Contains("could not be read", error, StringComparison.Ordinal);
            Assert.Contains("Skipped.", error, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(agentsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static async Task<(string Out, string Error)> RefreshProjectAsync(CliSession cli, string project)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var context = cli.CreateContext(stdout, stderr);
        var log = CliOutput.Log(context);
        var connection = Connection.Open(context, log, "http://localhost", agent: false);
        connection.Client.Token = AroniaTestHost.DevelopmentToken;
        var root = AroniaCli.Build(context, () => log);
        await DevCommand.RefreshProjectAsync(context, log, connection, project, root, TestContext.Current.CancellationToken);
        return (stdout.ToString(), stderr.ToString());
    }
}
