using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.Cli.IntegrationTests;

/// <summary>The CLI's confirmation flow end to end: the terminal asks and a decline changes nothing.</summary>
public sealed class ConfirmationFlowTests
{
    [Fact]
    public async Task On_a_terminal_a_declined_publish_changes_nothing_and_a_yes_publishes()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var home = (string)(await cli.RunAsync("create", "landingPage", "slug=home", "heading=Home", "--site", "main", "--shared")).Ok().Data!["entry"]!["id"]!;
        cli.Interactive = true;
        cli.Input = "n\n";
        var declined = await cli.RunAsync("publish", home);
        Assert.Equal(130, declined.Exit);
        Assert.Contains("Go ahead? [y/N]", declined.Error, StringComparison.Ordinal);
        Assert.Contains("cancelled/notConfirmed", declined.Error, StringComparison.Ordinal);
        var before = await host.Query.GetAsync("sites/main/resolve?path=/", TestContext.Current.CancellationToken);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, before.StatusCode);

        cli.Input = "y\n";
        (await cli.RunAsync("publish", home)).Ok();
        var published = JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/", TestContext.Current.CancellationToken))!;
        Assert.Equal(home, (string?)published["entry"]!["id"]);
    }
}
