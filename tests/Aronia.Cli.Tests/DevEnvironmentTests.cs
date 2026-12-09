using Aronia.Cli.Commands;

namespace Aronia.Cli.Tests;

/// <summary>The environment <c>aronia dev</c> starts the host in.</summary>
public sealed class DevEnvironmentTests
{
    [Fact]
    public void The_host_runs_without_dotnet_watchs_browser_refresh()
    {
        // The refresh script and its WebSocket would be refused by the CSP of the host's own pages (the admin, sign-in).
        var environment = DevCommand.HostEnvironment(55432, "aru_dev_token", "http://localhost:5180", "http://localhost:5181", "secret");

        Assert.Equal("1", environment["DOTNET_WATCH_SUPPRESS_BROWSER_REFRESH"]);
        Assert.Equal("Development", environment["ASPNETCORE_ENVIRONMENT"]);
    }

    [Fact]
    public void The_front_end_is_wired_only_when_there_is_one()
    {
        var withWeb = DevCommand.HostEnvironment(55432, "aru_dev_token", "http://localhost:5180", "http://localhost:5181", "secret");
        var withoutWeb = DevCommand.HostEnvironment(55432, "aru_dev_token", "http://localhost:5180", null, "secret");

        Assert.Equal("http://localhost:5181/__aronia/revalidate", withWeb["Aronia__Webhooks__Endpoints__web__Url"]);
        Assert.Equal("http://localhost:5181/__aronia/preview?path=/#token={token}", withWeb["Aronia__Mcp__PreviewUrl"]);
        Assert.DoesNotContain(withoutWeb.Keys, key => key.StartsWith("Aronia__Webhooks__", StringComparison.Ordinal) || key == "Aronia__Mcp__PreviewUrl");
        Assert.Equal("1", withoutWeb["DOTNET_WATCH_SUPPRESS_BROWSER_REFRESH"]);
    }
}
