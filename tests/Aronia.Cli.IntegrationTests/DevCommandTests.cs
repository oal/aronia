using System.Security.Cryptography;
using System.Text;
using Aronia.Cli.Commands;
using Aronia.Cli.Host;
using Aronia.Cli.Output;
using Aronia.Cli.Skill;
using Aronia.Testing;

namespace Aronia.Cli.IntegrationTests;

/// <summary>The parts of <c>aronia dev</c> that talk to the host: the seed and keeping the repository's skill current.</summary>
public sealed class DevCommandTests
{
    [Fact]
    public async Task A_seed_that_fails_is_printed_and_dev_goes_on()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        var plan = Path.Combine(cli.Home, "plan.yaml");
        File.WriteAllText(plan, """
            version: 1
            namespace: 6f1c2a52-5d0e-4c55-9a43-1f0e7a2b9c11
            steps:
              - create: author
                key: ada
                fields: { name: Ada, noSuchField: 1 }
            """);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var context = cli.CreateContext(stdout, stderr);

        var applied = await DevCommand.SeedAsync(context, CliOutput.Log(context), "http://localhost", AroniaTestHost.DevelopmentToken, plan,
            TestContext.Current.CancellationToken);

        Assert.False(applied);
        Assert.Contains("Seed: plan.yaml failed: ", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("noSuchField", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("aronia seed", stderr.ToString(), StringComparison.Ordinal);
        Assert.Equal("", stdout.ToString());
    }

    [Fact]
    public async Task Dev_rewrites_a_stale_unedited_skill_and_only_warns_about_an_edited_one()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        (await cli.RunAsync("skill", "install")).Ok();
        var folder = Path.Combine(cli.Home, ".claude", "skills", "aronia");
        var skillPath = Path.Combine(folder, "SKILL.md");
        var referencePath = Path.Combine(folder, "reference.md");
        var current = File.ReadAllText(skillPath);

        // A skill generated from an older model: its files differ from today's, and its recorded hash still matches them.
        var oldReference = File.ReadAllText(referencePath) + "\n## article (removed since)\n";
        File.WriteAllText(referencePath, oldReference);
        File.WriteAllText(skillPath, WithHash(current, oldReference));
        Assert.Equal("stale", SkillCommands.State(folder, null));

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var context = cli.CreateContext(stdout, stderr);
        var log = CliOutput.Log(context);
        var root = AroniaCli.Build(context, () => log);
        var connection = Connection.Open(context, log, "http://localhost", agent: false);
        connection.Client.Token = AroniaTestHost.DevelopmentToken;

        Assert.Equal("stale", await DevCommand.RefreshSkillAsync(context, log, connection, folder, root, TestContext.Current.CancellationToken));
        Assert.Equal(current, File.ReadAllText(skillPath));
        Assert.Contains("was stale; rewrote it", stderr.ToString(), StringComparison.Ordinal);

        // Edited by hand: kept, with the command that would overwrite it.
        File.WriteAllText(skillPath, current + "\nMy own notes.\n");
        Assert.Equal("edited", await DevCommand.RefreshSkillAsync(context, log, connection, folder, root, TestContext.Current.CancellationToken));
        Assert.EndsWith("My own notes.\n", File.ReadAllText(skillPath), StringComparison.Ordinal);
        Assert.Contains("aronia skill install --force", stderr.ToString(), StringComparison.Ordinal);
        Assert.Equal("", stdout.ToString());
    }

    [Fact]
    public async Task Skill_install_writes_beside_aronia_json_and_to_the_users_skills_only_when_asked_or_without_a_project()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var project = Path.Combine(cli.Home, "project");
        var user = Path.Combine(cli.Home, "user");
        Directory.CreateDirectory(project);
        Directory.CreateDirectory(user);
        File.Move(Path.Combine(cli.Home, "aronia.json"), Path.Combine(project, "aronia.json"));
        cli.Variables["HOME"] = user;
        static string Skill(string root) => Path.Combine(root, ".claude", "skills", "aronia", "SKILL.md");

        cli.WorkingDirectory = project;
        (await cli.RunAsync("skill", "install")).Ok();
        Assert.True(File.Exists(Skill(project)));
        Assert.False(File.Exists(Skill(user)));

        File.AppendAllText(Skill(project), "\nMy own notes.\n");
        var edited = await cli.RunAsync("skill", "install");
        Assert.Equal(("skillEdited", "aronia skill install --force"), ((string?)edited.Problem["reason"], (string?)edited.Problem["fix"]!["command"]));
        (await cli.RunAsync("skill", "install", "--user")).Ok();
        Assert.True(File.Exists(Skill(user)));

        // Agents prefer the user's copy over the project's: installing and doctor say to remove it, never to refresh it.
        var both = await cli.RunAsync("skill", "install", "--force");
        Assert.Contains("agents read it instead", both.Ok().Envelope["meta"]!["warnings"]!.ToJsonString(), StringComparison.Ordinal);
        var doctor = await cli.RunAsync("doctor");
        Assert.Contains("agents read it instead", doctor.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("skill install --user", doctor.Out, StringComparison.Ordinal);
        Assert.Equal("usage", (string?)(await cli.RunAsync("skill", "install", "--user", "--repo")).Problem["code"]);

        // Without a project there is only the user's folder: --repo says so instead of writing there.
        cli.WorkingDirectory = user;
        File.Delete(Skill(user));
        Assert.Equal("noConfig", (string?)(await cli.RunAsync("skill", "install", "--repo", "--env", "http://localhost")).Problem["reason"]);
        (await cli.RunAsync("skill", "install", "--env", "http://localhost")).Ok();
        Assert.True(File.Exists(Skill(user)));
    }

    private static string WithHash(string skillMd, string reference)
    {
        var body = skillMd.Split("\n---\n", 2)[1].TrimStart('\n');
        var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body + "\n\u0000\n" + reference)))[..32];
        var recorded = SkillGenerator.RecordedHash(skillMd)!;
        return skillMd.Replace(recorded, hash, StringComparison.Ordinal);
    }
}
