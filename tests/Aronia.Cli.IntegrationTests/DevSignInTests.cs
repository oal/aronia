using System.Text.Json.Nodes;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// Signing in by itself on a development host (docs/spec/08-agents.md#install-and-connect), against real hosts: a person's
/// first command after the host starts works, and a token from an earlier project on the same URL (another host's
/// database) is replaced, for the person and the agent. A host that isn't a development environment, or isn't reached
/// over loopback, keeps the old behaviour.
/// </summary>
public sealed class DevSignInTests
{
    private static string StoredToken(CliSession cli, bool agent) =>
        (string)JsonNode.Parse(File.ReadAllText(Path.Combine(cli.ConfigDirectory, "credentials.json")))!["hosts"]!.AsObject().First().Value![agent ? "agent" : "user"]!["token"]!;

    [Fact]
    public async Task A_persons_first_command_on_a_development_host_signs_in_as_the_local_developer()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        var created = (await cli.RunAsync("create", "landingPage", "slug=home", "heading=Home", "--site", "main", "--shared")).Ok();
        Assert.Contains("Signed in to local as the local developer.", created.Error);
        Assert.DoesNotContain("Signed in", created.Out);
        Assert.NotNull((string?)created.Data!["entry"]!["id"]);
        var whoami = (await cli.RunAsync("whoami")).Ok();
        Assert.Equal("aronia-cli", (string?)whoami.Data!["actor"]!["client"]);
        Assert.False((bool)whoami.Data["actor"]!["agent"]!);
        Assert.DoesNotContain("Signed in", whoami.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_token_from_an_earlier_project_on_the_same_url_is_replaced_and_the_command_goes_through(bool agent)
    {
        await using var earlier = await SampleHost.StartAsync();
        using var before = new CliSession(earlier);
        await before.LoginAsync(agent);
        var old = StoredToken(before, agent);

        // A new project on the same URL: another database, the same credentials.
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host) { Agent = agent };
        cli.Variables["ARONIA_CONFIG_DIR"] = before.ConfigDirectory;
        var created = (await cli.RunAsync("create", "landingPage", "slug=home", "heading=Home", "--site", "main", "--shared")).Ok();
        Assert.Contains("a token from an earlier project on the same URL", created.Error);
        Assert.NotEqual(old, StoredToken(cli, agent));
        Assert.Equal(agent, (bool)(await cli.RunAsync("whoami")).Ok().Data!["actor"]!["agent"]!);

        // aronia doctor says what happened.
        await using var next = await SampleHost.StartAsync();
        using var doctor = new CliSession(next) { Agent = agent };
        doctor.Variables["ARONIA_CONFIG_DIR"] = before.ConfigDirectory;
        var findings = (await doctor.RunAsync("doctor")).Data!["findings"]!.AsArray();
        Assert.Equal("info", (string?)findings.Single(f => (string?)f!["check"] == "signedInAgain")!["severity"]);
        Assert.Equal("ok", (string?)findings.Single(f => (string?)f!["check"] == "signedIn")!["severity"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_host_that_isnt_a_development_environment_keeps_the_stored_token_and_signs_nobody_in(bool agent)
    {
        await using var earlier = await SampleHost.StartAsync();
        using var before = new CliSession(earlier);
        await before.LoginAsync(agent);
        var old = StoredToken(before, agent);

        await using var staging = await SampleHost.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "staging", ["Aronia:Authoring:DevelopmentToken"] = null,
        });
        using var cli = new CliSession(staging) { Agent = agent };
        cli.Variables["ARONIA_CONFIG_DIR"] = before.ConfigDirectory;
        var refused = await cli.RunAsync("whoami");
        Assert.Equal(8, refused.Exit);
        Assert.Equal("invalidToken", (string?)refused.Problem["reason"]);
        Assert.Equal(old, StoredToken(cli, agent));
        Assert.DoesNotContain("signed in again", refused.Error);

        var finding = (await cli.RunAsync("doctor")).Data!["findings"]!.AsArray().Single(f => (string?)f!["check"] == "signedIn")!;
        Assert.Contains("a token from an earlier project on the same URL", (string?)finding["message"]);
        Assert.Equal("aronia login --env local", (string?)finding["fix"]!["command"]);

        // With nothing stored, a person is asked to sign in, as before.
        using var fresh = new CliSession(staging);
        var notSignedIn = await fresh.RunAsync("whoami");
        Assert.Equal(8, notSignedIn.Exit);
        Assert.Equal("notSignedIn", (string?)notSignedIn.Problem["reason"]);
        Assert.Equal("aronia login --env local", (string?)notSignedIn.Problem["fix"]!["command"]);
    }

    [Fact]
    public async Task A_development_host_that_isnt_reached_over_loopback_signs_nobody_in()
    {
        await using var earlier = await SampleHost.StartAsync();
        using var before = new CliSession(earlier);
        await before.LoginAsync();

        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        File.WriteAllText(Path.Combine(cli.Home, "aronia.json"), """{ "environments": { "local": { "url": "http://cms.example.com" } } }""");
        var notSignedIn = await cli.RunAsync("whoami");
        Assert.Equal(8, notSignedIn.Exit);
        Assert.Equal("notSignedIn", (string?)notSignedIn.Problem["reason"]);
        Assert.False(File.Exists(Path.Combine(cli.ConfigDirectory, "credentials.json")));

        // A token the host doesn't know, stored for that URL, stays.
        using (var signIn = new CliSession(earlier))
        {
            signIn.Variables["ARONIA_CONFIG_DIR"] = cli.ConfigDirectory;
            (await signIn.RunAsync("login", "--env", "http://cms.example.com", "--token", StoredToken(before, agent: false))).Ok();
        }
        var stored = StoredToken(cli, agent: false);
        var refused = await cli.RunAsync("whoami");
        Assert.Equal(8, refused.Exit);
        Assert.Equal("invalidToken", (string?)refused.Problem["reason"]);
        Assert.Equal(stored, StoredToken(cli, agent: false));
    }
}
