using System.CommandLine;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Cli.Skill;
using Aronia.TestStorage;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// Docs as tested artifacts (docs/spec/11-dx-testing.md#docs-as-tested-artifacts), for the CLI and the skill:
/// generated documents are current, every command and option is named in the reference next to its command, every
/// command the skill mentions exists, and every operation has a reference entry.
/// </summary>
public sealed partial class DocsTests
{
    private static bool Update => Environment.GetEnvironmentVariable("ARONIA_UPDATE_SNAPSHOTS") == "1";

    private static Command Root() => AroniaCli.Build(new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = Repo.Root }, () => null!);

    private static void Current(string path, string generated)
    {
        var full = Repo.PathOf(path.Split('/'));
        if (Update)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, generated);
            return;
        }
        Assert.True(File.Exists(full) && File.ReadAllText(full).Replace("\r\n", "\n", StringComparison.Ordinal) == generated,
            $"{path} is out of date: run the tests with ARONIA_UPDATE_SNAPSHOTS=1 and commit it.");
    }

    [Fact]
    public void The_CLI_reference_is_current_and_names_every_command_and_option_next_to_its_command()
    {
        var root = Root();
        var reference = CliReference.Generate(root);
        Current("docs/reference/cli.md", reference);
        var sections = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var section in reference.Split("\n## ").Skip(1))
        {
            var head = section[1..section.IndexOf('`', 1)];
            sections[string.Join(' ', head.Split(' ').TakeWhile(w => !w.StartsWith('<') && !w.StartsWith('[')))] = section;
        }
        foreach (var (path, command) in CommandTree.Walk(root))
        {
            Assert.True(sections.TryGetValue(path, out var section), $"docs/reference/cli.md has no section for {path}.");
            Assert.False(string.IsNullOrWhiteSpace(command.Description), $"{path} has no description.");
            foreach (var option in command.Options.Where(o => !o.Recursive && o is not System.CommandLine.Help.HelpOption))
            {
                Assert.True(section!.Contains($"`{option.Name}`", StringComparison.Ordinal), $"{path}'s section doesn't name {option.Name}.");
                Assert.False(string.IsNullOrWhiteSpace(option.Description), $"{path} {option.Name} has no description.");
            }
        }
    }

    [Fact]
    public async Task The_samples_skill_is_current_and_every_command_it_mentions_exists()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        if (Update)
        {
            // The sample gets the agent files by running the command, like a project made from the template.
            (await cli.RunAsync("skill", "install")).Ok();
        }
        var printed = (await cli.RunAsync("skill", "print")).Ok().Data!;
        Current("samples/.claude/skills/aronia/SKILL.md", (string)printed["skill"]!);
        Current("samples/.claude/skills/aronia/reference.md", (string)printed["reference"]!);
        Current("samples/.agents/skills/aronia/SKILL.md", (string)printed["skill"]!);
        Current("samples/.agents/skills/aronia/reference.md", (string)printed["reference"]!);
        // Installed, both committed copies read as current; doctor agrees.
        var generated = new GeneratedSkill((string)printed["skill"]!, (string)printed["reference"]!, (string)printed["hash"]!);
        foreach (var folder in SkillCommands.ProjectFolders(Repo.PathOf("samples")))
        {
            Assert.Equal("current", SkillCommands.State(folder, generated));
        }
        var agentsText = File.ReadAllText(Repo.PathOf("samples", "AGENTS.md"));
        var block = AgentsDocument.Generate();
        Assert.Contains(block.Text, agentsText.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Equal(AgentsBlockState.Current, AgentsDocument.State(agentsText, block).State);
        Assert.Equal("@AGENTS.md\n", File.ReadAllText(Repo.PathOf("samples", "CLAUDE.md")).Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.Equal((string)printed["agents"]!, block.Text);

        var root = Root();
        foreach (var (source, text) in new[] { ("SKILL.md", (string)printed["skill"]!), ("reference.md", (string)printed["reference"]!) })
        {
            foreach (Match mention in Mention().Matches(text))
            {
                Resolve(root, mention.Groups[1].Value, source);
            }
        }

        // Options the skill names on their own (`--full`, `--select`) exist too.
        var options = CommandTree.Walk(root).SelectMany(c => c.Command.Options).Concat(root.Options).SelectMany(o => o.Aliases.Prepend(o.Name)).ToHashSet(StringComparer.Ordinal);
        foreach (Match option in Regex.Matches((string)printed["skill"]!, "`(--[a-z][a-z-]*)"))
        {
            Assert.Contains(option.Groups[1].Value, options);
        }

        // Every operation in the catalog has a reference entry, in the skill's reference.
        var operations = (await cli.RunAsync("ops")).Ok().Data!["items"]!.AsArray().Select(o => (string)o!["name"]!).ToList();
        Assert.NotEmpty(operations);
        foreach (var operation in operations)
        {
            Assert.Contains($"`{operation}`", (string)printed["reference"]!, StringComparison.Ordinal);
        }
    }

    /// <summary>A mentioned command line: its words name commands down the tree, and its options exist on that command or an ancestor.</summary>
    private static void Resolve(Command root, string line, string source)
    {
        var command = root;
        var chain = new List<Command> { root };
        foreach (var word in line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            if (word.StartsWith("--", StringComparison.Ordinal))
            {
                var name = word.Split('=')[0];
                Assert.True(chain.Any(c => c.Options.Any(o => o.Name == name || o.Aliases.Contains(name))), $"{source} mentions `{line}`, but {name} isn't an option of {string.Join(" ", chain.Select(c => c.Name))}.");
                continue;
            }
            if (command.Subcommands.FirstOrDefault(c => c.Name == word) is { } sub)
            {
                command = sub;
                chain.Add(sub);
                continue;
            }
            if (command.Subcommands.Count > 0 && command.Arguments.Count == 0 && Regex.IsMatch(word, "^[a-z]+$"))
            {
                Assert.Fail($"{source} mentions `{line}`, but {string.Join(" ", chain.Select(c => c.Name))} has no subcommand {word}.");
            }
        }
        Assert.True(command != root || line.Trim() == "aronia", $"{source} mentions `{line}`, which names no command.");
    }

    [GeneratedRegex("`(aronia(?: [^`]*)?)`")]
    private static partial Regex Mention();

    [Fact]
    public void The_rules_agents_are_given_are_the_ones_in_08()
    {
        var spec = File.ReadAllText(Repo.PathOf("docs", "spec", "08-agents.md"));
        var section = spec[(spec.IndexOf("## Rules agents are given", StringComparison.Ordinal))..];
        var rules = new List<string>();
        foreach (var line in section.Split('\n').Skip(1))
        {
            if (Regex.Match(line, @"^\d+\. (.*)$") is { Success: true } start)
            {
                rules.Add(start.Groups[1].Value.Trim());
            }
            else if (line.StartsWith("   ", StringComparison.Ordinal) && rules.Count > 0)
            {
                rules[^1] += " " + line.Trim();
            }
            else if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                break;
            }
        }
        Assert.Equal(rules, SkillGenerator.Rules);
    }

    [Fact]
    public async Task Doctor_reports_each_finding_with_a_severity_and_a_fix()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        // Signed out, on a development host over loopback: it signs in as the local developer by itself, as every command does.
        var signedOut = await cli.RunAsync("doctor", "--env", "local");
        Assert.Equal(0, signedOut.Exit);
        var signIn = signedOut.Data!["findings"]!.AsArray().Single(f => (string?)f!["check"] == "signedIn")!;
        Assert.Equal("ok", (string?)signIn["severity"]);
        Assert.Contains("Signed in to local as the local developer.", signedOut.Error);

        (await cli.RunAsync("seed")).Ok();
        var run = (await cli.RunAsync("doctor", "--env", "local")).Ok();
        var findings = run.Data!["findings"]!.AsArray().Select(f => f!.AsObject()).ToList();
        string Severity(string check) => (string)findings.First(f => (string?)f["check"] == check)["severity"]!;
        Assert.All(findings, f => Assert.Contains((string?)f["severity"], new[] { "ok", "info", "warning", "error" }));
        Assert.All(findings.Where(f => (string?)f["severity"] is "warning" or "error"), f => Assert.NotNull(f["fix"]));
        Assert.Equal("ok", Severity("signedIn"));
        Assert.Equal("ok", Severity("schema"));
        Assert.Equal("ok", Severity("manifest"));
        Assert.Equal("ok", Severity("codegen"));
        Assert.Equal("ok", Severity("skill"));
        Assert.Equal("ok", Severity("outbox"));
        Assert.Equal("ok", Severity("handlers"));
        // No site has an origin here; outside production that is information, not a warning.
        Assert.Equal("info", Severity("siteOrigin"));
        // The test host runs the web role only, so the scheduler is reported off, with what to change.
        Assert.Equal("warning", Severity("scheduler"));
        // The host stamped its database: it is this environment's (M10-B).
        Assert.Equal("ok", Severity("restored"));
        // The pools against the test server's max_connections (02). SQLite has none (the next test).
        if (!SqliteTestStorage.Selected)
        {
            Assert.Contains("connections for reads", (string?)findings.First(f => (string?)f["check"] == "connections")["message"], StringComparison.Ordinal);
        }
        Assert.Equal(0, (int)run.Data["errors"]!);
        // Nothing here shares a host name with the CMS.
        Assert.DoesNotContain(findings, f => (string?)f["check"] is "sharedHostName" or "reservedAddress");
    }

    /// <summary>The storage provider's findings (system.status' storage), each as one of doctor's own.</summary>
    [Fact]
    public async Task Doctor_passes_on_what_sqlite_storage_found()
    {
        Assert.SkipUnless(SqliteTestStorage.Selected, "SQLite storage's own findings.");
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        var findings = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray();
        var backup = findings.Single(f => (string?)f!["check"] == "backup")!;
        Assert.Equal("info", (string?)backup["severity"]);
        Assert.Contains("Backups are off in development.", (string?)backup["message"], StringComparison.Ordinal);
        Assert.Equal("ok", (string?)findings.Single(f => (string?)f!["check"] == "databaseFile")!["severity"]);
        // Nothing about a server's connections.
        Assert.DoesNotContain(findings, f => (string?)f!["check"] == "connections");
    }

    [Fact]
    public async Task Doctor_warns_of_a_database_a_newer_version_upgraded()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Writes Postgres' record of its migrations; SQLite's finding is in Aronia.Sqlite.Tests (MigrationTests).");
        await using var host = await SampleHost.StartAsync(module: false);
        await using (var connection = new Npgsql.NpgsqlConnection(host.ConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new Npgsql.NpgsqlCommand("INSERT INTO aronia.system_migrations (version, name) VALUES (9999, '9999_newer')", connection);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        var finding = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray().Single(f => (string?)f!["check"] == "systemSchema")!;
        Assert.Equal("warning", (string?)finding["severity"]);
        Assert.Contains("9999_newer", (string?)finding["message"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_lists_published_pages_at_an_address_the_cms_has_and_notes_the_shared_host_name()
    {
        var apart = await SampleHost.StartAsync(module: false, configuration: new Dictionary<string, string?>
        {
            ["Aronia:Sites:main:Origin"] = "https://www.example.com", ["Aronia:Admin:Origin"] = "https://cms.example.com",
        });
        var created = await apart.Authoring.PostAsync(new Uri("plans/apply", UriKind.Relative), new StringContent("""
            { "plan": { "version": 1, "namespace": "0b54c9f2-2c5e-4d0b-9f0b-6f3f6f1d9b6a", "publish": true, "steps": [
              { "create": "landingPage", "key": "home", "site": "main", "locale": "en", "fields": { "slug": "home", "heading": "Home" } },
              { "create": "landingPage", "key": "admin", "site": "main", "locale": "en", "parent": { "$key": "home" }, "fields": { "slug": "admin", "heading": "Admin" } } ] } }
            """, System.Text.Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        await using var host = await apart.RestartAsync(new Dictionary<string, string?> { ["Aronia:Admin:Origin"] = "https://www.example.com" });
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        var findings = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray();
        var shared = findings.Single(f => (string?)f!["check"] == "sharedHostName")!;
        Assert.Equal("info", (string?)shared["severity"]);
        Assert.Contains("www.example.com", (string?)shared["message"], StringComparison.Ordinal);
        var page = findings.Single(f => (string?)f!["check"] == "reservedAddress")!;
        Assert.Equal("warning", (string?)page["severity"]);
        Assert.Contains("is published at /admin in 'main' (en)", (string?)page["message"], StringComparison.Ordinal);
        Assert.NotNull(page["fix"]);
    }

    [Fact]
    public async Task Doctor_lists_published_redirects_whose_from_has_a_query_or_fragment()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        var redirects = new List<(Guid Entry, string From)>();
        foreach (var from in new[] { "/archive?page=1", "/old#top" })
        {
            var created = await host.ExecuteAsync(new Aronia.Operations.Entries.CreateEntry
            {
                Type = "redirect",
                Site = "main",
                Fields = new JsonObject
                {
                    ["from"] = from[..from.IndexOfAny('?', '#')],
                    ["to"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/archive" },
                },
            });
            await host.PublishAsync(created.Entry.Id);
            await using (var db = await TestDb.OpenAsync(host))
            {
                await db.ExecuteAsync("UPDATE aronia.versions SET data = jsonb_set(data, '{from}', to_jsonb($1::text)) WHERE entry_id = $2::uuid", from, created.Entry.Id);
                await db.ExecuteAsync("UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,from}', to_jsonb($1::text)) WHERE entry_id = $2::uuid", from, created.Entry.Id);
            }
            redirects.Add((created.Entry.Id, from));
        }

        using var response = await host.Authoring.GetAsync(new Uri("status", UriKind.Relative), TestContext.Current.CancellationToken);
        var listed = JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["redirects"]!.AsArray();
        Assert.Equal(redirects.Count, listed.Count);
        foreach (var (entry, from) in redirects)
        {
            var row = Assert.Single(listed, r => (string?)r!["entry"] == entry.ToString())!;
            Assert.Equal(("main", from), ((string?)row["site"], (string?)row["from"]));
        }

        using var cli = new CliSession(host, Repo.PathOf("samples"));
        var findings = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray();
        var found = findings.Where(f => (string?)f!["check"] == "redirectFrom").ToList();
        Assert.Equal(redirects.Count, found.Count);
        foreach (var (entry, from) in redirects)
        {
            var finding = found.Single(f => ((string?)f!["message"])!.Contains(entry.ToString(), StringComparison.Ordinal))!;
            Assert.Equal("warning", (string?)finding["severity"]);
            Assert.Contains($"'{from}'", (string?)finding["message"], StringComparison.Ordinal);
            Assert.Contains("'main'", (string?)finding["message"], StringComparison.Ordinal);
            Assert.NotNull(finding["fix"]);
        }
    }

    [Fact]
    public async Task Doctor_says_when_only_the_first_fifty_stored_redirects_are_shown()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        for (var i = 0; i < 51; i++)
        {
            var created = await host.ExecuteAsync(new Aronia.Operations.Entries.CreateEntry
            {
                Type = "redirect",
                Site = "main",
                Fields = new JsonObject
                {
                    ["from"] = $"/old-{i}",
                    ["to"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/" },
                },
            });
            await host.PublishAsync(created.Entry.Id);
        }
        await using (var db = await TestDb.OpenAsync(host))
        {
            await db.ExecuteAsync("UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,from}', to_jsonb((doc -> 'fields' ->> 'from') || '?x=1')) WHERE type = 'redirect'");
        }

        using (var response = await host.Authoring.GetAsync(new Uri("status", UriKind.Relative), TestContext.Current.CancellationToken))
        {
            var status = JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
            Assert.Equal(Aronia.Operations.SystemStatus.StoredRedirectLimit, status["redirects"]!.AsArray().Count);
            Assert.True((bool)status["redirectsTruncated"]!);
        }

        using var cli = new CliSession(host, Repo.PathOf("samples"));
        var findings = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray()
            .Where(f => (string?)f!["check"] == "redirectFrom").ToList();
        Assert.Equal(Aronia.Operations.SystemStatus.StoredRedirectLimit + 1, findings.Count);
        var limit = findings.Single(f => ((string?)f!["message"])!.Contains("Only the first 50", StringComparison.Ordinal))!;
        Assert.Equal("warning", (string?)limit["severity"]);
        Assert.NotNull(limit["fix"]);
    }
}
